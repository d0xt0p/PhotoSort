#requires -Version 5.1
<#
.SYNOPSIS
    Сортирует фотографии JPG и RAW по папкам год\месяц\день.

.DESCRIPTION
    По умолчанию ищет фотографии JPG/JPEG и RAW и переносит их по папкам год\месяц\день.
    Исходная папка задаётся параметром -Source, итоговая — -Destination.
    Без ключа -Apply выполняется только пробный запуск: файлы не изменяются.
    Одинаковые имена не перезаписываются.

    Тяжёлая часть (обход папок, чтение EXIF, план, перенос и отчёт) реализована
    в PhotoSortEngine.cs. Она компилируется один раз при запуске и работает
    потоково, поэтому сотни тысяч фотографий не загружаются в память целиком.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Source = '',

    [Parameter(Position = 1)]
    [string]$Destination = '',

    [ValidateSet('Move', 'Copy')]
    [string]$Mode = 'Move',

    # Skip: одинаковый файл с тем же именем остаётся в источнике.
    # Rename: одинаковый файл тоже переносится/копируется, но с именем "файл (2).ext".
    [ValidateSet('Skip', 'Rename')]
    [string]$DuplicateMode = 'Rename',

    # Необязательное число потоков чтения метаданных (по умолчанию движок использует 32).
    [ValidateRange(1, 64)]
    [int]$Workers = 0,

    # Быстрый режим: не читать EXIF, брать дату из имени файла или времени изменения.
    [switch]$Fast,

    # Что искать: Photos (JPG + RAW), Images (все картинки), Video, Audio, Documents, All, Custom.
    [ValidateSet('Photos', 'Images', 'Video', 'Audio', 'Documents', 'All', 'Custom')]
    [string]$FileTypes = 'Photos',

    # Расширения для FileTypes Custom, например: jpg,png,mp4,docx
    [string]$Extensions = '',

    # Схема раскладки: Date (ГГГГ\ММ\ДД), Month, Year, Type, Extension, Flat.
    [ValidateSet('Date', 'Month', 'Year', 'Type', 'Extension', 'Flat')]
    [string]$GroupBy = 'Date',

    # Необязательный путь к файлу журнала сканирования (кешу).
    [string]$CachePath = '',

    # Начать сканирование заново, не используя сохранённый журнал.
    [switch]$ResetCache,

    # Без этого ключа скрипт только строит план и ничего не меняет на диске.
    [switch]$Apply,

    # Необязательный путь к CSV-отчёту.
    [string]$ReportPath = '',

    # Интерактивный мастер; используется файлом SortPhotos.cmd.
    [switch]$Wizard
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Resolve-FullPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    $expanded = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    return [System.IO.Path]::GetFullPath($expanded)
}

function Test-SameOrChildPath {
    param(
        [Parameter(Mandatory = $true)][string]$Candidate,
        [Parameter(Mandatory = $true)][string]$Parent
    )

    $candidateFull = [System.IO.Path]::GetFullPath($Candidate).TrimEnd('\', '/')
    $parentFull = [System.IO.Path]::GetFullPath($Parent).TrimEnd('\', '/')
    if ($candidateFull.Equals($parentFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    $prefix = $parentFull + [System.IO.Path]::DirectorySeparatorChar
    return $candidateFull.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
}

function Format-ByteSize {
    param([long]$Bytes)

    if ($Bytes -ge 1TB) { return ('{0:N2} ТБ' -f ($Bytes / 1TB)) }
    if ($Bytes -ge 1GB) { return ('{0:N2} ГБ' -f ($Bytes / 1GB)) }
    if ($Bytes -ge 1MB) { return ('{0:N1} МБ' -f ($Bytes / 1MB)) }
    if ($Bytes -ge 1KB) { return ('{0:N0} КБ' -f ($Bytes / 1KB)) }
    return ('{0} Б' -f $Bytes)
}

function Read-Answer {
    param([string]$Prompt)

    $value = Read-Host -Prompt $Prompt
    if ($null -eq $value) { return '' }
    return ([string]$value).Trim().Trim('"')
}

function Get-ValidatedPaths {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath
    )

    $sourceFull = Resolve-FullPath -Path $SourcePath.Trim('"')
    $destinationFull = Resolve-FullPath -Path $DestinationPath.Trim('"')

    if (-not (Test-Path -LiteralPath $sourceFull -PathType Container)) {
        throw "Исходная папка не найдена: $sourceFull"
    }
    if (Test-SameOrChildPath -Candidate $destinationFull -Parent $sourceFull) {
        throw "Папка результата должна находиться вне исходной папки: $destinationFull"
    }
    if (Test-SameOrChildPath -Candidate $sourceFull -Parent $destinationFull) {
        throw "Папка результата не должна совпадать с исходной папкой или быть её родителем: $destinationFull"
    }
    if (Test-Path -LiteralPath $destinationFull -PathType Leaf) {
        throw "Путь назначения занят файлом: $destinationFull"
    }

    return [pscustomobject]@{
        Source      = $sourceFull
        Destination = $destinationFull
    }
}

function Get-DefaultReportPath {
    param([Parameter(Mandatory = $true)][string]$DestinationRoot)

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $report = Join-Path -Path $DestinationRoot -ChildPath ("photo-sort-report-$stamp.csv")
    $number = 2
    while (Test-Path -LiteralPath $report) {
        $report = Join-Path -Path $DestinationRoot -ChildPath ("photo-sort-report-$stamp-$number.csv")
        $number++
    }
    return $report
}

function Get-DefaultCachePath {
    param([Parameter(Mandatory = $true)][string]$SourcePath)

    if (-not [string]::IsNullOrWhiteSpace($env:PHOTOSORT_CACHE_DIR)) {
        $cacheDirectory = $env:PHOTOSORT_CACHE_DIR
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $cacheDirectory = Join-Path -Path $env:LOCALAPPDATA -ChildPath 'PhotoSort\cache'
    }
    else {
        $cacheDirectory = Join-Path -Path ([System.IO.Path]::GetTempPath()) -ChildPath 'PhotoSort\cache'
    }

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($SourcePath.ToLowerInvariant()))
    }
    finally {
        $sha.Dispose()
    }
    $hex = [System.BitConverter]::ToString($hash).Replace('-', '').ToLowerInvariant()
    return (Join-Path -Path $cacheDirectory -ChildPath ("scan-" + $hex.Substring(0, 24) + ".bin"))
}

function Get-DefaultDestination {
    param([Parameter(Mandatory = $true)][string]$SourcePath)

    $full = Resolve-FullPath -Path $SourcePath
    $root = [System.IO.Path]::GetPathRoot($full)
    $trimmed = $full.TrimEnd('\', '/')
    if ($trimmed.Equals($root.TrimEnd('\', '/'), [System.StringComparison]::OrdinalIgnoreCase)) {
        return [System.IO.Path]::Combine($root, '_sorted_files')
    }
    $parent = [System.IO.Path]::GetDirectoryName($trimmed)
    $leaf = [System.IO.Path]::GetFileName($trimmed)
    return [System.IO.Path]::Combine($parent, ($leaf + '_sorted'))
}

function ConvertTo-ExtensionList {
    param([Parameter(Mandatory = $true)][string]$Text)

    $result = [System.Collections.Generic.List[string]]::new()
    foreach ($part in ($Text -split '[,;\s]+')) {
        $value = $part.Trim().ToLowerInvariant()
        if ([string]::IsNullOrWhiteSpace($value)) { continue }
        $value = $value -replace '^\*+', ''
        if (-not $value.StartsWith('.')) { $value = '.' + $value }
        if ($value -notmatch '^\.[a-z0-9][a-z0-9._-]*$') {
            throw "Некорректное расширение: $part"
        }
        if (-not $result.Contains($value)) { [void]$result.Add($value) }
    }
    if ($result.Count -eq 0) {
        throw 'Для режима Custom укажите расширения, например: -Extensions "jpg,png,mp4"'
    }
    return ,([string[]]$result.ToArray())
}

function Get-FileTypesLabel {
    param(
        [Parameter(Mandatory = $true)][string]$FileTypes,
        [string]$Extensions = ''
    )

    switch ($FileTypes) {
        'Images' { return 'все изображения (фото + PNG, GIF, BMP, WEBP, HEIC, AVIF, ...)' }
        'Video' { return 'видео' }
        'Audio' { return 'аудио' }
        'Documents' { return 'документы' }
        'All' { return 'все файлы, включая файлы без расширения' }
        'Custom' { return ('свои расширения: ' + $Extensions) }
        default { return 'фото (JPG/JPEG + RAW/TIFF)' }
    }
}

function Get-GroupByLabel {
    param([Parameter(Mandatory = $true)][string]$GroupBy)

    switch ($GroupBy) {
        'Month' { return 'по дате: ГГГГ\ММ' }
        'Year' { return 'по дате: ГГГГ' }
        'Type' { return 'по типу: JPG, RAW, IMAGE, VIDEO, AUDIO, DOCUMENTS, OTHER' }
        'Extension' { return 'по расширению: JPG, CR3, PNG, ...' }
        'Flat' { return 'без подпапок — прямо в корень назначения' }
        default { return 'по дате: ГГГГ\ММ\ДД' }
    }
}

function New-PhotoSortOptions {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath,
        [Parameter(Mandatory = $true)][ValidateSet('Move', 'Copy')][string]$Operation,
        [Parameter(Mandatory = $true)][ValidateSet('Skip', 'Rename')][string]$Duplicates,
        [int]$WorkerCount = 0,
        [bool]$FastDates = $false,
        [ValidateSet('Photos', 'Images', 'Video', 'Audio', 'Documents', 'All', 'Custom')][string]$FileTypes = 'Photos',
        [AllowNull()][string[]]$IncludeExtensions = @(),
        [ValidateSet('Date', 'Month', 'Year', 'Type', 'Extension', 'Flat')][string]$GroupByChoice = 'Date',
        [AllowNull()][string]$CacheFile,
        [AllowNull()][string]$ReportFile
    )

    $options = [PhotoSorting.PhotoSortOptions]::new()
    $options.SourcePath = $SourcePath
    $options.DestinationPath = $DestinationPath
    $options.MoveFiles = ($Operation -eq 'Move')
    $options.RenameDuplicates = ($Duplicates -eq 'Rename')
    $options.SkipExif = $FastDates
    $options.FileTypes = $FileTypes
    if ($null -eq $IncludeExtensions) { $IncludeExtensions = @() }
    $options.IncludeExtensions = $IncludeExtensions
    $options.GroupBy = $GroupByChoice
    if ($null -eq $CacheFile) { $CacheFile = '' }
    $options.CachePath = $CacheFile
    if ($WorkerCount -gt 0) { $options.WorkerCount = $WorkerCount }
    if ($null -eq $ReportFile) { $ReportFile = '' }
    $options.ReportPath = $ReportFile

    $options.OnScanProgress = [Action[long, long, long]] {
        param([long]$directoriesVisited, [long]$photosFound, [long]$accessErrors)
        Write-Progress -Activity 'PhotoSort: обход папок' -Status (
            'Папок: {0}; найдено файлов: {1}; ошибок доступа: {2}' -f $directoriesVisited, $photosFound, $accessErrors
        )
    }
    $options.OnPlanProgress = [Action[long, long]] {
        param([long]$done, [long]$total)
        if ($total -le 0) { return }
        $percent = [int][Math]::Min(100, [Math]::Floor(($done * 100.0) / $total))
        Write-Progress -Activity 'PhotoSort: определение дат' -Status ("$done из $total") -PercentComplete $percent
    }
    $options.OnBuildPlanProgress = [Action[long, long]] {
        param([long]$done, [long]$total)
        if ($total -le 0) { return }
        $percent = [int][Math]::Min(100, [Math]::Floor(($done * 100.0) / $total))
        Write-Progress -Activity 'PhotoSort: формирование плана' -Status ("$done из $total") -PercentComplete $percent
    }
    $options.OnApplyProgress = [Action[long, long]] {
        param([long]$done, [long]$total)
        if ($total -le 0) { return }
        $percent = [int][Math]::Min(100, [Math]::Floor(($done * 100.0) / $total))
        Write-Progress -Activity 'PhotoSort: обработка файлов' -Status ("$done из $total") -PercentComplete $percent
    }
    $options.OnWarning = [Action[string]] {
        param([string]$message)
        Write-Host $message -ForegroundColor Yellow
    }
    return $options
}

function Write-SortSettings {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath,
        [Parameter(Mandatory = $true)][ValidateSet('Move', 'Copy')][string]$Operation,
        [Parameter(Mandatory = $true)][ValidateSet('Skip', 'Rename')][string]$Duplicates,
        [Parameter(Mandatory = $true)][bool]$FastDates,
        [Parameter(Mandatory = $true)][string]$FileTypes,
        [string]$Extensions = '',
        [Parameter(Mandatory = $true)][string]$GroupBy,
        [AllowNull()][string]$CacheFile,
        [Parameter(Mandatory = $true)][bool]$Applied
    )

    Write-Host ''
    Write-Host '================ ФОТОСОРТИРОВКА ================'
    Write-Host ("Режим:        " + $(if ($Applied) { 'ВЫПОЛНЕНИЕ' } else { 'ПРОСМОТР (файлы не изменяются)' }))
    Write-Host ("Операция:     " + $(if ($Operation -eq 'Move') { 'перенос (оригиналы переносятся в новую папку)' } else { 'копирование (оригиналы остаются на месте)' }))
    Write-Host ("Источник:     " + $SourcePath)
    Write-Host ("Назначение:   " + $DestinationPath)
    Write-Host ("Что искать:   " + (Get-FileTypesLabel -FileTypes $FileTypes -Extensions $Extensions))
    Write-Host ("Раскладка:    " + (Get-GroupByLabel -GroupBy $GroupBy))
    Write-Host ("Даты:         " + $(if ($FastDates) { 'БЫСТРО — имя файла / время, без чтения EXIF' } else { 'EXIF, затем имя файла / время' }))
    if (-not [string]::IsNullOrWhiteSpace($CacheFile)) {
        Write-Host ("Кеш скана:    " + $CacheFile)
    }
    if ($Duplicates -eq 'Rename') {
        Write-Host 'Дубликаты:    одинаковые файлы тоже обрабатываются и получают имя вида "файл (2).jpg"'
    }
    else {
        Write-Host 'Дубликаты:    точные копии уже существующих файлов пропускаются и остаются в источнике'
    }
    Write-Host ''
}

function Write-EnumerationWarnings {
    param([Parameter(Mandatory = $true)]$Stats)

    if ($Stats.EnumErrors -le 0) { return }
    Write-Host ("ВНИМАНИЕ: при обходе папок не удалось прочитать объектов: " + $Stats.EnumErrors) -ForegroundColor Yellow
    foreach ($sample in $Stats.EnumErrorSamples) {
        Write-Host ("  " + $sample) -ForegroundColor Yellow
    }
    if ($Stats.EnumErrors -gt $Stats.EnumErrorSamples.Count) {
        Write-Host '  ... и другие ошибки доступа.' -ForegroundColor Yellow
    }
}

function Write-PreviewSamples {
    param(
        [Parameter(Mandatory = $true)]$Stats,
        [Parameter(Mandatory = $true)][ValidateSet('Move', 'Copy')][string]$Operation
    )

    if ($Stats.Samples.Count -le 0) { return }
    Write-Host ''
    Write-Host ("Первые " + $Stats.Samples.Count + " запланированных " + $(if ($Operation -eq 'Move') { 'переносов' } else { 'копирований' }) + ":")
    foreach ($sample in $Stats.Samples) {
        Write-Host ("  " + $sample.Source)
        Write-Host ("    -> " + $sample.Target + "  [" + $sample.Origin + "]")
    }
}

function Write-SortSummary {
    param(
        [Parameter(Mandatory = $true)]$Stats,
        [Parameter(Mandatory = $true)][ValidateSet('Move', 'Copy')][string]$Operation,
        [Parameter(Mandatory = $true)][bool]$Applied
    )

    Write-Host ''
    Write-Host '---------------- ИТОГИ ----------------'
    $categoryLine = " (JPG: " + $Stats.Jpeg + ", RAW/TIFF: " + $Stats.Raw
    if ($Stats.Other -gt 0) { $categoryLine += ", ДРУГИЕ: " + $Stats.Other }
    $categoryLine += ")"
    Write-Host ("Найдено файлов:            " + $Stats.Scanned + $categoryLine)
    Write-Host ("Дата из EXIF:              " + $Stats.FromExif)
    Write-Host ("Дата из имени файла:       " + $Stats.FromFileName)
    Write-Host ("Дата по времени файла:     " + $Stats.FromFileTime)
    if ($Applied) {
        Write-Host ("Успешно обработано:        " + $Stats.Processed + " (" + (Format-ByteSize $Stats.BytesProcessed) + ")")
    }
    else {
        Write-Host ("Будет обработано:          " + $Stats.Planned + " (" + (Format-ByteSize $Stats.BytesPlanned) + ")")
    }
    Write-Host ("Пропущено дубликатов:      " + $Stats.Duplicates)
    Write-Host ("Ошибок при обработке:      " + $Stats.Errors)
    if ($Stats.CacheHits -gt 0) {
        Write-Host ("Взято из кеша скана:       " + $Stats.CacheHits)
    }
    if ($Stats.EnumErrors -gt 0) {
        Write-Host ("Ошибок доступа при обходе: " + $Stats.EnumErrors)
    }
    if (-not [string]::IsNullOrWhiteSpace($Stats.ReportPath)) {
        Write-Host ("Отчёт CSV:                 " + $Stats.ReportPath)
    }
    Write-Host ''
    if ($Applied) {
        Write-Host ("Сортировка завершена (" + $(if ($Operation -eq 'Move') { 'перенос' } else { 'копирование' }) + ").")
    }
    else {
        Write-Host 'Это был пробный запуск: файлы не изменялись.'
    }
}

function Complete-SortProgress {
    Write-Progress -Activity 'PhotoSort: обход папок' -Completed
    Write-Progress -Activity 'PhotoSort: определение дат' -Completed
    Write-Progress -Activity 'PhotoSort: формирование плана' -Completed
    Write-Progress -Activity 'PhotoSort: обработка файлов' -Completed
}

try {
    $engineFile = Join-Path -Path $PSScriptRoot -ChildPath 'PhotoSortEngine.cs'
    if (-not (Test-Path -LiteralPath $engineFile -PathType Leaf)) {
        throw "Не найден файл движка PhotoSortEngine.cs рядом со скриптом: $engineFile"
    }
    if ($null -eq ('PhotoSorting.PhotoSortSession' -as [type])) {
        Add-Type -Path $engineFile -ErrorAction Stop
    }

    $session = [PhotoSorting.PhotoSortSession]::new()

    if ($Wizard) {
        Write-Host ''
        Write-Host '================ ФОТОСОРТИРОВКА ================'
        Write-Host 'Мастер запуска. Сначала будет показан план, затем нужно подтверждение.'
        Write-Host ''

        $sourcePrompt = if ([string]::IsNullOrWhiteSpace($Source)) { 'Исходная папка (например D:\Photos)' } else { "Исходная папка [$Source]" }
        $sourceAnswer = Read-Answer -Prompt $sourcePrompt
        if (-not [string]::IsNullOrWhiteSpace($sourceAnswer)) { $Source = $sourceAnswer }
        if ([string]::IsNullOrWhiteSpace($Source)) { throw 'Исходная папка не задана.' }

        $wizardDefaultDestination = Get-DefaultDestination -SourcePath $Source
        $destinationPrompt = if ([string]::IsNullOrWhiteSpace($Destination)) { "Папка для результата [$wizardDefaultDestination]" } else { "Папка для результата [$Destination]" }
        $destinationAnswer = Read-Answer -Prompt $destinationPrompt
        if (-not [string]::IsNullOrWhiteSpace($destinationAnswer)) { $Destination = $destinationAnswer }
        elseif ([string]::IsNullOrWhiteSpace($Destination)) { $Destination = $wizardDefaultDestination }

        Write-Host ''
        Write-Host 'Что делать с оригиналами?'
        Write-Host '  1 — перенести (по умолчанию)'
        Write-Host '  2 — скопировать, оставив оригиналы на месте'
        $modeAnswer = Read-Answer -Prompt 'Выбор [1]'
        if ($modeAnswer -eq '2') { $wizardMode = 'Copy' } else { $wizardMode = 'Move' }

        Write-Host ''
        Write-Host 'Что искать?'
        Write-Host '  1 — фото: JPG/JPEG + RAW/TIFF (по умолчанию)'
        Write-Host '  2 — все изображения: фото + PNG, GIF, BMP, WEBP, HEIC, AVIF и другие'
        Write-Host '  3 — видео'
        Write-Host '  4 — аудио'
        Write-Host '  5 — документы'
        Write-Host '  6 — все файлы, включая файлы без расширения'
        Write-Host '  7 — свои расширения'
        $typeAnswer = Read-Answer -Prompt 'Выбор [1]'
        switch ($typeAnswer) {
            '2' { $wizardTypes = 'Images' }
            '3' { $wizardTypes = 'Video' }
            '4' { $wizardTypes = 'Audio' }
            '5' { $wizardTypes = 'Documents' }
            '6' { $wizardTypes = 'All' }
            '7' { $wizardTypes = 'Custom' }
            default { $wizardTypes = 'Photos' }
        }
        $wizardExtensions = ''
        $wizardIncludeExtensions = @()
        if ($wizardTypes -eq 'Custom') {
            $wizardExtensions = Read-Answer -Prompt 'Расширения через запятую (например: jpg,png,mp4,docx)'
            $wizardIncludeExtensions = ConvertTo-ExtensionList -Text $wizardExtensions
            $wizardExtensions = $wizardIncludeExtensions -join ', '
        }

        Write-Host ''
        Write-Host 'Как раскладывать файлы?'
        Write-Host '  1 — по дате: ГГГГ\ММ\ДД (по умолчанию)'
        Write-Host '  2 — по дате: ГГГГ\ММ'
        Write-Host '  3 — по дате: ГГГГ'
        Write-Host '  4 — по типу: JPG, RAW, IMAGE, VIDEO, AUDIO, DOCUMENTS, OTHER'
        Write-Host '  5 — по расширению: JPG, CR3, PNG, ...'
        Write-Host '  6 — без подпапок, прямо в корень назначения'
        $groupAnswer = Read-Answer -Prompt 'Выбор [1]'
        switch ($groupAnswer) {
            '2' { $wizardGroupBy = 'Month' }
            '3' { $wizardGroupBy = 'Year' }
            '4' { $wizardGroupBy = 'Type' }
            '5' { $wizardGroupBy = 'Extension' }
            '6' { $wizardGroupBy = 'Flat' }
            default { $wizardGroupBy = 'Date' }
        }

        $wizardNeedsDate = $wizardGroupBy -in @('Date', 'Month', 'Year')
        $wizardMayHaveExif = $wizardTypes -in @('Photos', 'Images', 'All', 'Custom')
        $wizardFast = $true
        if ($wizardNeedsDate -and $wizardMayHaveExif) {
            Write-Host ''
            Write-Host 'Как определять даты?'
            Write-Host '  1 — по EXIF (точнее; на очень большом архиве чтение может занять часы)'
            Write-Host '  2 — быстро, без EXIF: по имени файла или времени изменения'
            $dateModeAnswer = Read-Answer -Prompt 'Выбор [1]'
            $wizardFast = ($dateModeAnswer -eq '2')
        }
        elseif (-not $wizardNeedsDate) {
            Write-Host ''
            Write-Host 'Для выбранной раскладки даты не требуются — EXIF читаться не будет.'
        }
        else {
            Write-Host ''
            Write-Host 'Для выбранных форматов EXIF не используется — дата берётся из имени или времени файла.'
        }

        $paths = Get-ValidatedPaths -SourcePath $Source -DestinationPath $Destination
        if (-not [string]::IsNullOrWhiteSpace($CachePath)) {
            $cacheFile = Resolve-FullPath -Path $CachePath.Trim('"')
        }
        else {
            $cacheFile = Get-DefaultCachePath -SourcePath $paths.Source
        }
        if ($ResetCache -and (Test-Path -LiteralPath $cacheFile -PathType Leaf)) {
            Remove-Item -LiteralPath $cacheFile -Force -ErrorAction SilentlyContinue
        }
        Write-SortSettings -SourcePath $paths.Source -DestinationPath $paths.Destination -Operation $wizardMode -Duplicates 'Rename' -FastDates $wizardFast -FileTypes $wizardTypes -Extensions $wizardExtensions -GroupBy $wizardGroupBy -CacheFile $cacheFile -Applied $false

        $previewOptions = New-PhotoSortOptions -SourcePath $paths.Source -DestinationPath $paths.Destination -Operation $wizardMode -Duplicates 'Rename' -WorkerCount $Workers -FastDates $wizardFast -FileTypes $wizardTypes -IncludeExtensions $wizardIncludeExtensions -GroupByChoice $wizardGroupBy -CacheFile $cacheFile -ReportFile ''
        $preview = $session.Preview($previewOptions)
        Complete-SortProgress

        Write-EnumerationWarnings -Stats $preview
        Write-PreviewSamples -Stats $preview -Operation $wizardMode
        Write-SortSummary -Stats $preview -Operation $wizardMode -Applied $false

        if ($preview.Scanned -eq 0) {
            Write-Host 'Подходящих файлов не найдено. Ничего не изменено.'
            exit $(if (($preview.Errors + $preview.EnumErrors) -gt 0) { 2 } else { 0 })
        }

        if (($preview.Errors + $preview.EnumErrors) -gt 0) {
            Write-Host 'Внимание: часть файлов или папок недоступна. Они не будут обработаны.' -ForegroundColor Yellow
        }

        Write-Host ''
        $verb = if ($wizardMode -eq 'Move') { 'перенести' } else { 'скопировать' }
        $confirm = Read-Answer -Prompt ("Выполнить: " + $verb + " файлы? Введите 'д' для подтверждения, Enter — отмена")
        if ($confirm -notmatch '^(д|да|y|yes)$') {
            Write-Host 'Отменено. Файлы не изменялись.'
            exit 0
        }

        $reportFile = Get-DefaultReportPath -DestinationRoot $paths.Destination
        $applyOptions = New-PhotoSortOptions -SourcePath $paths.Source -DestinationPath $paths.Destination -Operation $wizardMode -Duplicates 'Rename' -WorkerCount $Workers -FastDates $wizardFast -FileTypes $wizardTypes -IncludeExtensions $wizardIncludeExtensions -GroupByChoice $wizardGroupBy -CacheFile $cacheFile -ReportFile $reportFile
        $result = $session.Apply($applyOptions)
        Complete-SortProgress
        Write-SortSummary -Stats $result -Operation $wizardMode -Applied $true
        if (Test-Path -LiteralPath $cacheFile -PathType Leaf) {
            Remove-Item -LiteralPath $cacheFile -Force -ErrorAction SilentlyContinue
        }

        if (($result.Errors + $result.EnumErrors) -gt 0) { exit 2 }
        exit 0
    }

    if ([string]::IsNullOrWhiteSpace($Source)) {
        throw "Не задана исходная папка. Укажите -Source 'D:\Photos' или запустите SortPhotos.cmd."
    }
    if ([string]::IsNullOrWhiteSpace($Destination)) {
        $Destination = Get-DefaultDestination -SourcePath $Source
    }
    $paths = Get-ValidatedPaths -SourcePath $Source -DestinationPath $Destination
    if (-not [string]::IsNullOrWhiteSpace($Extensions) -and $FileTypes -ne 'Custom') {
        $FileTypes = 'Custom'
    }
    $includeExtList = @()
    if ($FileTypes -eq 'Custom') {
        $includeExtList = ConvertTo-ExtensionList -Text $Extensions
        $Extensions = $includeExtList -join ', '
    }
    $needsDate = $GroupBy -in @('Date', 'Month', 'Year')
    $mayHaveExif = $FileTypes -in @('Photos', 'Images', 'All', 'Custom')
    $effectiveFast = [bool]$Fast -or (-not $needsDate) -or (-not $mayHaveExif)

    if (-not [string]::IsNullOrWhiteSpace($CachePath)) {
        $cacheFile = Resolve-FullPath -Path $CachePath.Trim('"')
    }
    else {
        $cacheFile = Get-DefaultCachePath -SourcePath $paths.Source
    }
    if ($ResetCache -and (Test-Path -LiteralPath $cacheFile -PathType Leaf)) {
        Remove-Item -LiteralPath $cacheFile -Force -ErrorAction SilentlyContinue
    }
    Write-SortSettings -SourcePath $paths.Source -DestinationPath $paths.Destination -Operation $Mode -Duplicates $DuplicateMode -FastDates $effectiveFast -FileTypes $FileTypes -Extensions $Extensions -GroupBy $GroupBy -CacheFile $cacheFile -Applied ([bool]$Apply)

    if ($Apply) {
        if ([string]::IsNullOrWhiteSpace($ReportPath)) {
            $reportFile = Get-DefaultReportPath -DestinationRoot $paths.Destination
        }
        else {
            $reportFile = Resolve-FullPath -Path $ReportPath.Trim('"')
        }
        $options = New-PhotoSortOptions -SourcePath $paths.Source -DestinationPath $paths.Destination -Operation $Mode -Duplicates $DuplicateMode -WorkerCount $Workers -FastDates $effectiveFast -FileTypes $FileTypes -IncludeExtensions $includeExtList -GroupByChoice $GroupBy -CacheFile $cacheFile -ReportFile $reportFile
        $stats = $session.Apply($options)
        Complete-SortProgress
        Write-EnumerationWarnings -Stats $stats
        Write-SortSummary -Stats $stats -Operation $Mode -Applied $true
        if (Test-Path -LiteralPath $cacheFile -PathType Leaf) {
            Remove-Item -LiteralPath $cacheFile -Force -ErrorAction SilentlyContinue
        }
        if (($stats.Errors + $stats.EnumErrors) -gt 0) { exit 2 }
        exit 0
    }

    if ([string]::IsNullOrWhiteSpace($ReportPath)) {
        $reportFile = ''
    }
    else {
        $reportFile = Resolve-FullPath -Path $ReportPath.Trim('"')
    }
    $options = New-PhotoSortOptions -SourcePath $paths.Source -DestinationPath $paths.Destination -Operation $Mode -Duplicates $DuplicateMode -WorkerCount $Workers -FastDates $effectiveFast -FileTypes $FileTypes -IncludeExtensions $includeExtList -GroupByChoice $GroupBy -CacheFile $cacheFile -ReportFile $reportFile
    $stats = $session.Preview($options)
    Complete-SortProgress
    Write-EnumerationWarnings -Stats $stats
    Write-PreviewSamples -Stats $stats -Operation $Mode
    Write-SortSummary -Stats $stats -Operation $Mode -Applied $false
    if (($stats.Errors + $stats.EnumErrors) -gt 0) { exit 2 }
    exit 0
}
catch {
    Write-Host ''
    Write-Host ("ОШИБКА: " + $_.Exception.Message) -ForegroundColor Red
    if (-not [string]::IsNullOrWhiteSpace($_.ScriptStackTrace)) {
        Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray
    }
    exit 1
}
