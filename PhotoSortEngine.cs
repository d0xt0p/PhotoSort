using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PhotoSorting
{
    public sealed class PhotoSortOptions
    {
        public string SourcePath = "";
        public string DestinationPath = "";
        public bool MoveFiles = true;
        public bool RenameDuplicates = false;
        public bool SkipExif = false;
        public string FileTypes = "Photos";
        public string[] IncludeExtensions = new string[0];
        public string GroupBy = "Date";
        public string ReportPath = "";
        public string CachePath = "";
        public int WorkerCount = 32;
        public Action<long, long> OnPlanProgress;
        public Action<long, long> OnBuildPlanProgress;
        public Action<long, long, long> OnScanProgress;
        public Action<long, long> OnApplyProgress;
        public Action<string> OnWarning;
    }

    public sealed class PhotoSortSample
    {
        public string Source;
        public string Target;
        public string Origin;
    }

    public sealed class PhotoSortStats
    {
        public long Scanned;
        public long Jpeg;
        public long Raw;
        public long Other;
        public long FromExif;
        public long FromFileName;
        public long FromFileTime;
        public long Planned;
        public long Processed;
        public long Duplicates;
        public long Errors;
        public long EnumErrors;
        public long BytesPlanned;
        public long BytesProcessed;
        public long CacheHits;
        public string[] EnumErrorSamples = new string[0];
        public PhotoSortSample[] Samples = new PhotoSortSample[0];
        public string ReportPath;
        public string CachePath;

        public PhotoSortStats Clone()
        {
            PhotoSortStats copy = new PhotoSortStats();
            copy.Scanned = this.Scanned;
            copy.Jpeg = this.Jpeg;
            copy.Raw = this.Raw;
            copy.Other = this.Other;
            copy.FromExif = this.FromExif;
            copy.FromFileName = this.FromFileName;
            copy.FromFileTime = this.FromFileTime;
            copy.Planned = this.Planned;
            copy.Processed = this.Processed;
            copy.Duplicates = this.Duplicates;
            copy.Errors = this.Errors;
            copy.EnumErrors = this.EnumErrors;
            copy.BytesPlanned = this.BytesPlanned;
            copy.BytesProcessed = this.BytesProcessed;
            copy.CacheHits = this.CacheHits;
            copy.EnumErrorSamples = this.EnumErrorSamples;
            copy.Samples = this.Samples;
            copy.ReportPath = this.ReportPath;
            copy.CachePath = this.CachePath;
            return copy;
        }
    }

    public sealed class PhotoSortSession
    {
        private struct PlanEntry
        {
            public string SourcePath;
            public string TargetPath;
            public DateTime Date;
            public byte SourceCode;
            public bool Skip;
            public bool IsError;
            public string Error;
            public long Size;
        }

        private struct ExtractedFile
        {
            public bool IsError;
            public string Error;
            public DateTime Date;
            public byte SourceCode;
            public long Size;
            public bool Completed;
            public byte ErrorKind;
        }

        private sealed class ExtractionContext
        {
            public string[] Paths;
            public ExtractedFile[] Results;
            public int NextIndex;
            public int Completed;
            public bool SkipExif;
        }

        private const int JpegHeaderBytes = 16384;
        private const int RawHeaderBytes = 65536;
        private const int CacheHeaderBytes = 64;
        private const int CacheRecordBytes = 32;
        private const int MaxWarningSamples = 20;
        private static readonly byte[] ExifMarker = new byte[] { 0x45, 0x78, 0x69, 0x66, 0x00, 0x00 };
        private static readonly byte[] CacheMagic = new byte[] { 0x50, 0x53, 0x4F, 0x52, 0x54, 0x43, 0x30, 0x31 };
        private static readonly string[] DateLabels = new string[]
        {
            "EXIF: дата съёмки",
            "EXIF: дата оцифровки",
            "EXIF: дата изменения",
            "Имя файла",
            "Время изменения файла",
            "Время создания файла"
        };
        private static readonly Regex[] NamePatterns = new Regex[]
        {
            new Regex(@"(?<!\d)(?<year>(?:19|20)\d{2})[-_. ](?<month>0?[1-9]|1[0-2])[-_. ](?<day>0?[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
            new Regex(@"(?<!\d)(?<year>(?:19|20)\d{2})(?<month>0[1-9]|1[0-2])(?<day>0[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
            new Regex(@"(?<!\d)(?<year>(?:19|20)\d{2})(?<month>0[1-9]|1[0-2])(?<day>0[1-9]|[12]\d|3[01])(?:[01]\d|2[0-3])[0-5]\d[0-5]\d(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
            new Regex(@"(?<!\d)(?<day>0?[1-9]|[12]\d|3[01])[-_. ](?<month>0?[1-9]|1[0-2])[-_. ](?<year>(?:19|20)\d{2})(?!\d)", RegexOptions.Compiled | RegexOptions.CultureInvariant)
        };
        private static readonly HashSet<string> JpegExtensions = MakeSet(new string[]
        {
            ".jpg", ".jpeg", ".jpe", ".jfif"
        });
        private static readonly HashSet<string> RawExtensions = MakeSet(new string[]
        {
            ".3fr", ".ari", ".arw", ".bay", ".cr2", ".cr3", ".crw", ".dcr", ".dcs", ".dng",
            ".erf", ".fff", ".gpr", ".iiq", ".k25", ".kdc", ".mef", ".mos", ".mrw", ".nef",
            ".nrw", ".orf", ".pef", ".raf", ".raw", ".rw2", ".rwl", ".sr2", ".srf", ".srw",
            ".tif", ".tiff", ".x3f"
        });
        private static readonly HashSet<string> ImageExtraExtensions = MakeSet(new string[]
        {
            ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".avif", ".jxl", ".jp2", ".j2k",
            ".jpx", ".ico", ".tga", ".psd", ".svg", ".emf", ".wmf", ".hdr", ".exr", ".dds"
        });
        private static readonly HashSet<string> VideoExtensions = MakeSet(new string[]
        {
            ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".webm", ".wmv", ".flv", ".mpg", ".mpeg",
            ".mpe", ".mts", ".m2ts", ".ts", ".3gp", ".3g2", ".vob", ".ogv", ".rm", ".rmvb",
            ".asf", ".dv", ".mod", ".tod", ".insv"
        });
        private static readonly HashSet<string> AudioExtensions = MakeSet(new string[]
        {
            ".mp3", ".flac", ".wav", ".aac", ".ogg", ".oga", ".opus", ".m4a", ".wma", ".aiff",
            ".aif", ".ape", ".mid", ".midi", ".amr", ".dsf", ".dff", ".alac"
        });
        private static readonly HashSet<string> DocumentExtensions = MakeSet(new string[]
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".rtf", ".odt",
            ".ods", ".odp", ".csv", ".md", ".tex", ".epub", ".djvu", ".xps", ".oxps", ".pages",
            ".numbers", ".key"
        });

        private PhotoSortOptions _planOptions;
        private List<PlanEntry> _plan;
        private PhotoSortStats _planStats;

        private static HashSet<string> MakeSet(string[] values)
        {
            return new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
        }

        private static void NotifyPlan(PhotoSortOptions options, long done, long total)
        {
            if (options.OnPlanProgress != null)
            {
                try { options.OnPlanProgress(done, total); }
                catch { }
            }
        }

        private static void NotifyScan(PhotoSortOptions options, long directories, long files, long errors)
        {
            if (options.OnScanProgress != null)
            {
                try { options.OnScanProgress(directories, files, errors); }
                catch { }
            }
        }

        private static void NotifyBuildPlan(PhotoSortOptions options, long done, long total)
        {
            if (options.OnBuildPlanProgress != null)
            {
                try { options.OnBuildPlanProgress(done, total); }
                catch { }
            }
        }

        private static void NotifyApply(PhotoSortOptions options, long done, long total)
        {
            if (options.OnApplyProgress != null)
            {
                try { options.OnApplyProgress(done, total); }
                catch { }
            }
        }

        private static void Warn(PhotoSortOptions options, string message)
        {
            if (options.OnWarning != null)
            {
                try { options.OnWarning(message); }
                catch { }
            }
        }

        public PhotoSortStats Preview(PhotoSortOptions options)
        {
            BuildPlan(options);
            PhotoSortStats result = _planStats.Clone();
            if (!string.IsNullOrEmpty(options.ReportPath))
            {
                WritePlanReport(options, result);
            }
            return result;
        }

        public PhotoSortStats Apply(PhotoSortOptions options)
        {
            if (_plan == null)
            {
                BuildPlan(options);
            }

            PhotoSortOptions planOptions = _planOptions;
            PhotoSortStats stats = _planStats.Clone();
            stats.Processed = 0;
            stats.BytesProcessed = 0;
            stats.ReportPath = null;

            Directory.CreateDirectory(planOptions.DestinationPath);

            StreamWriter writer = null;
            if (!string.IsNullOrEmpty(options.ReportPath))
            {
                writer = OpenReport(options, stats);
            }

            string actionText = planOptions.MoveFiles ? "Перемещение" : "Копирование";
            HashSet<string> createdDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = _plan.Count;
            long stride = Math.Max(1, total / 1000);
            int warningBudget = MaxWarningSamples;
            NotifyApply(options, 0, total);

            for (int index = 0; index < _plan.Count; index++)
            {
                PlanEntry entry = _plan[index];
                string status;
                string errorText = "";

                if (entry.IsError)
                {
                    status = "Ошибка";
                    errorText = entry.Error ?? "";
                }
                else if (entry.Skip)
                {
                    status = "Пропущен: одинаковый файл уже есть";
                }
                else
                {
                    try
                    {
                        string targetDirectory = Path.GetDirectoryName(entry.TargetPath);
                        if (createdDirectories.Add(targetDirectory))
                        {
                            Directory.CreateDirectory(targetDirectory);
                        }
                        if (planOptions.MoveFiles)
                        {
                            MoveFile(entry.SourcePath, entry.TargetPath);
                        }
                        else
                        {
                            File.Copy(entry.SourcePath, entry.TargetPath, false);
                        }
                        stats.Processed++;
                        stats.BytesProcessed += entry.Size;
                        status = "Готово";
                    }
                    catch (Exception ex)
                    {
                        stats.Errors++;
                        status = "Ошибка";
                        errorText = ex.Message;
                        if (warningBudget > 0)
                        {
                            Warn(options, "  Ошибка: " + entry.SourcePath + " — " + ex.Message);
                            warningBudget--;
                        }
                    }
                }

                if (writer != null)
                {
                    try
                    {
                        WriteEntryRow(writer, entry, status, actionText, errorText);
                    }
                    catch (Exception ex)
                    {
                        stats.Errors++;
                        Warn(options, "Не удалось записать строку отчёта: " + ex.Message);
                        try { writer.Dispose(); }
                        catch { }
                        writer = null;
                        stats.ReportPath = null;
                    }
                }

                if ((index + 1) % stride == 0 || index == _plan.Count - 1)
                {
                    NotifyApply(options, index + 1, total);
                }
            }

            if (writer != null)
            {
                try
                {
                    writer.Dispose();
                }
                catch (Exception ex)
                {
                    stats.Errors++;
                    Warn(options, "Не удалось закрыть файл отчёта: " + ex.Message);
                    stats.ReportPath = null;
                }
            }

            _plan = null;
            _planOptions = null;
            _planStats = null;
            return stats;
        }

        private StreamWriter OpenReport(PhotoSortOptions options, PhotoSortStats stats)
        {
            try
            {
                string parent = Path.GetDirectoryName(options.ReportPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                StreamWriter writer = new StreamWriter(options.ReportPath, false, new UTF8Encoding(true));
                WriteCsvRow(writer, new string[]
                {
                    "Статус", "Действие", "Исходный файл", "Результат", "Дата", "Источник даты", "Ошибка"
                });
                stats.ReportPath = options.ReportPath;
                return writer;
            }
            catch (Exception ex)
            {
                stats.Errors++;
                Warn(options, "Не удалось открыть отчёт: " + ex.Message);
                return null;
            }
        }

        private void WritePlanReport(PhotoSortOptions options, PhotoSortStats stats)
        {
            StreamWriter writer = OpenReport(options, stats);
            if (writer == null) { return; }
            string actionText = options.MoveFiles ? "Перемещение" : "Копирование";
            try
            {
                for (int index = 0; index < _plan.Count; index++)
                {
                    PlanEntry entry = _plan[index];
                    string status;
                    string errorText = "";
                    string action = actionText;
                    if (entry.IsError)
                    {
                        status = "Ошибка";
                        errorText = entry.Error ?? "";
                    }
                    else if (entry.Skip)
                    {
                        status = "Пропущен: одинаковый файл уже есть";
                        action = "—";
                    }
                    else
                    {
                        status = "Запланировано";
                    }
                    WriteEntryRow(writer, entry, status, action, errorText);
                }
                writer.Dispose();
            }
            catch (Exception ex)
            {
                stats.Errors++;
                Warn(options, "Не удалось записать отчёт: " + ex.Message);
                try { writer.Dispose(); }
                catch { }
                stats.ReportPath = null;
            }
        }

        private static void WriteEntryRow(StreamWriter writer, PlanEntry entry, string status, string action, string errorText)
        {
            string dateText = "";
            string origin = "";
            if (!entry.IsError)
            {
                dateText = entry.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (entry.SourceCode >= 0 && entry.SourceCode < DateLabels.Length)
                {
                    origin = DateLabels[entry.SourceCode];
                }
            }
            WriteCsvRow(writer, new string[]
            {
                status, action, entry.SourcePath ?? "", entry.TargetPath ?? "", dateText, origin, errorText ?? ""
            });
        }

        private static void WriteCsvRow(TextWriter writer, string[] fields)
        {
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) { writer.Write(';'); }
                string value = fields[i] ?? "";
                writer.Write('"');
                writer.Write(value.Replace("\"", "\"\""));
                writer.Write('"');
            }
            writer.WriteLine();
        }

        private void BuildPlan(PhotoSortOptions options)
        {
            _planOptions = options;
            PhotoSortStats stats = new PhotoSortStats();
            _planStats = stats;
            _plan = new List<PlanEntry>();

            List<string> paths = new List<string>();
            List<string> enumErrorSamples = new List<string>();
            long enumErrors = 0;
            long directoriesVisited = 0;
            Stack<string> directories = new Stack<string>();
            directories.Push(options.SourcePath);
            HashSet<string> customExtensions = null;
            if (string.Equals(options.FileTypes, "Custom", StringComparison.OrdinalIgnoreCase))
            {
                customExtensions = new HashSet<string>(options.IncludeExtensions ?? new string[0], StringComparer.OrdinalIgnoreCase);
            }

            // Обходим каталоги по одному: недоступная папка не прерывает весь поиск.
            while (directories.Count > 0)
            {
                string directory = directories.Pop();
                directoriesVisited++;
                FileSystemInfo[] entries;
                try
                {
                    entries = new DirectoryInfo(directory).GetFileSystemInfos();
                }
                catch (Exception ex)
                {
                    enumErrors++;
                    if (enumErrorSamples.Count < 3) { enumErrorSamples.Add(ex.Message); }
                    if (directoriesVisited <= 5 || directoriesVisited % 50 == 0)
                    {
                        NotifyScan(options, directoriesVisited, paths.Count, enumErrors);
                    }
                    continue;
                }

                for (int i = 0; i < entries.Length; i++)
                {
                    FileSystemInfo entry = entries[i];
                    try
                    {
                        // Символические ссылки и точки монтирования не обходим — это защищает от циклов.
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { continue; }
                        DirectoryInfo childDirectory = entry as DirectoryInfo;
                        if (childDirectory != null)
                        {
                            directories.Push(childDirectory.FullName);
                        }
                        else if (IsIncludedExtension(entry.Extension, options.FileTypes, customExtensions))
                        {
                            paths.Add(entry.FullName);
                        }
                    }
                    catch (Exception ex)
                    {
                        enumErrors++;
                        if (enumErrorSamples.Count < 3) { enumErrorSamples.Add(ex.Message); }
                    }
                }

                if (directoriesVisited <= 5 || directoriesVisited % 50 == 0)
                {
                    NotifyScan(options, directoriesVisited, paths.Count, enumErrors);
                }
            }

            stats.EnumErrors = enumErrors;
            stats.EnumErrorSamples = enumErrorSamples.ToArray();
            NotifyScan(options, directoriesVisited, paths.Count, enumErrors);

            // Сортировка делает выбор исходного файла при совпадении имён предсказуемым.
            paths.Sort(StringComparer.OrdinalIgnoreCase);
            stats.Scanned = paths.Count;
            stats.Jpeg = 0;
            stats.Raw = 0;
            stats.Other = 0;
            ExtractedFile[] extractedFiles = ExtractFiles(paths, options, stats);

            bool destinationRootExists = Directory.Exists(options.DestinationPath);
            HashSet<string> reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> plannedPrimary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, byte[]> hashCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            List<PhotoSortSample> samples = new List<PhotoSortSample>();
            long stride = Math.Max(1, paths.Count / 1000);
            int warningBudget = MaxWarningSamples;
            NotifyBuildPlan(options, 0, paths.Count);

            for (int index = 0; index < paths.Count; index++)
            {
                string source = paths[index];
                string extension = Path.GetExtension(source);
                if (JpegExtensions.Contains(extension)) { stats.Jpeg++; }
                else if (RawExtensions.Contains(extension)) { stats.Raw++; }
                else { stats.Other++; }

                PlanEntry planEntry = new PlanEntry();
                planEntry.SourcePath = source;
                planEntry.Error = null;
                try
                {
                    ExtractedFile extracted = extractedFiles[index];
                    if (extracted.IsError)
                    {
                        throw new IOException(extracted.Error ?? "Не удалось прочитать файл");
                    }
                    long size = extracted.Size;
                    DateTime date = extracted.Date;
                    byte sourceCode = extracted.SourceCode;

                    planEntry.Date = date;
                    planEntry.SourceCode = sourceCode;
                    planEntry.Size = size;

                    string relativeDirectory = GetGroupFolder(options.GroupBy, date, extension);
                    string targetDirectory = relativeDirectory.Length == 0
                        ? options.DestinationPath
                        : Path.Combine(options.DestinationPath, relativeDirectory);
                    string fileName = Path.GetFileName(source);
                    string baseName = Path.GetFileNameWithoutExtension(source);
                    string finalPath = null;
                    bool duplicate = false;
                    int chosenAttempt = 0;

                    for (int attempt = 1; attempt <= 100000; attempt++)
                    {
                        string candidate;
                        if (attempt == 1)
                        {
                            candidate = Path.Combine(targetDirectory, fileName);
                        }
                        else
                        {
                            candidate = Path.Combine(targetDirectory, baseName + " (" + attempt.ToString(CultureInfo.InvariantCulture) + ")" + extension);
                        }

                        bool exists = destinationRootExists && File.Exists(candidate);
                        bool isReserved = reserved.Contains(candidate);

                        if (attempt == 1 && !options.RenameDuplicates)
                        {
                            if (exists)
                            {
                                if (IsSameContent(source, candidate, hashCache))
                                {
                                    duplicate = true;
                                    finalPath = candidate;
                                    break;
                                }
                            }
                            else if (isReserved)
                            {
                                string plannedSource;
                                if (plannedPrimary.TryGetValue(candidate, out plannedSource) &&
                                    File.Exists(plannedSource) && IsSameContent(source, plannedSource, hashCache))
                                {
                                    duplicate = true;
                                    finalPath = candidate;
                                    break;
                                }
                            }
                        }

                        if (isReserved) { continue; }
                        if (!exists)
                        {
                            finalPath = candidate;
                            chosenAttempt = attempt;
                            break;
                        }
                    }

                    if (finalPath == null)
                    {
                        throw new IOException("Не удалось подобрать свободное имя в папке: " + targetDirectory);
                    }

                    planEntry.TargetPath = finalPath;
                    planEntry.Skip = duplicate;

                    if (duplicate)
                    {
                        stats.Duplicates++;
                    }
                    else
                    {
                        reserved.Add(finalPath);
                        if (chosenAttempt == 1) { plannedPrimary[finalPath] = source; }
                        stats.Planned++;
                        stats.BytesPlanned += size;
                        if (samples.Count < 12)
                        {
                            PhotoSortSample sample = new PhotoSortSample();
                            sample.Source = source;
                            sample.Target = (relativeDirectory.Length == 0 ? "" : relativeDirectory + "\\") + Path.GetFileName(finalPath);
                            sample.Origin = DateLabels[sourceCode];
                            samples.Add(sample);
                        }
                    }

                    if (sourceCode <= 2) { stats.FromExif++; }
                    else if (sourceCode == 3) { stats.FromFileName++; }
                    else { stats.FromFileTime++; }
                }
                catch (Exception ex)
                {
                    planEntry.IsError = true;
                    planEntry.Error = ex.Message;
                    stats.Errors++;
                    if (warningBudget > 0)
                    {
                        Warn(options, "  Ошибка: " + source + " — " + ex.Message);
                        warningBudget--;
                    }
                }

                _plan.Add(planEntry);

                if ((index + 1) % stride == 0 || index == paths.Count - 1)
                {
                    NotifyBuildPlan(options, index + 1, paths.Count);
                }
            }

            stats.Samples = samples.ToArray();
            _planStats = stats;
        }

        private static byte ClassifyReadError(Exception ex)
        {
            if (ex is UnauthorizedAccessException) { return 1; }
            if (ex is FileNotFoundException) { return 2; }
            if (ex is DirectoryNotFoundException) { return 3; }
            if (ex is PathTooLongException) { return 4; }
            if (ex is IOException) { return 5; }
            return 6;
        }

        private static string GetReadErrorMessage(byte kind)
        {
            switch (kind)
            {
                case 1: return "Отказано в доступе.";
                case 2: return "Файл не найден.";
                case 3: return "Папка не найдена.";
                case 4: return "Слишком длинный путь.";
                case 5: return "Ошибка ввода-вывода.";
                default: return "Не удалось прочитать файл.";
            }
        }

        private static ulong FingerprintPath(string path)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < path.Length; i++)
            {
                hash ^= path[i];
                hash *= 1099511628211UL;
            }
            hash ^= (ulong)path.Length;
            hash *= 1099511628211UL;
            return hash;
        }

        private static ulong FingerprintPathList(string[] paths, bool skipExif)
        {
            ulong hash = 14695981039346656037UL;
            hash ^= skipExif ? 1UL : 0UL;
            hash *= 1099511628211UL;
            hash ^= (ulong)paths.Length;
            hash *= 1099511628211UL;
            for (int i = 0; i < paths.Length; i++)
            {
                hash ^= FingerprintPath(paths[i]);
                hash *= 1099511628211UL;
            }
            return hash;
        }

        private static void WriteScanCacheHeader(FileStream stream, int totalCount, ulong pathListHash)
        {
            stream.SetLength(0);
            stream.Position = 0;
            BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, true);
            writer.Write(CacheMagic);
            writer.Write(1);
            writer.Write(CacheRecordBytes);
            writer.Write((long)totalCount);
            writer.Write(pathListHash);
            writer.Write(DateTime.UtcNow.Ticks);
            writer.Write(0L);
            writer.Write(new byte[16]);
            writer.Flush();
            stream.Flush(true);
        }

        private static bool TryLoadScanCache(FileStream stream, string[] paths, ulong expectedPathListHash, ExtractedFile[] results, out int validCount)
        {
            validCount = 0;
            if (stream.Length < CacheHeaderBytes) { return false; }
            stream.Position = 0;
            BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, true);
            byte[] magic = reader.ReadBytes(8);
            if (magic.Length != CacheMagic.Length) { return false; }
            for (int i = 0; i < CacheMagic.Length; i++)
            {
                if (magic[i] != CacheMagic[i]) { return false; }
            }

            int version = reader.ReadInt32();
            int recordBytes = reader.ReadInt32();
            long totalCount = reader.ReadInt64();
            ulong pathListHash = reader.ReadUInt64();
            reader.ReadInt64();
            reader.ReadInt64();
            byte[] padding = reader.ReadBytes(16);
            if (version != 1 || recordBytes != CacheRecordBytes || totalCount != paths.Length ||
                pathListHash != expectedPathListHash || padding.Length != 16)
            {
                return false;
            }

            while (validCount < paths.Length && stream.Position + CacheRecordBytes <= stream.Length)
            {
                int index = reader.ReadInt32();
                ulong fingerprint = reader.ReadUInt64();
                long dateTicks = reader.ReadInt64();
                long size = reader.ReadInt64();
                byte sourceCode = reader.ReadByte();
                byte errorKind = reader.ReadByte();
                reader.ReadUInt16();

                if (index != validCount || fingerprint != FingerprintPath(paths[validCount]) ||
                    errorKind > 6 || size < 0)
                {
                    break;
                }

                ExtractedFile item = new ExtractedFile();
                item.Completed = true;
                item.Size = size;
                item.ErrorKind = errorKind;
                item.IsError = errorKind != 0;
                if (errorKind == 0)
                {
                    if (sourceCode > 5) { break; }
                    try { item.Date = new DateTime(dateTicks); }
                    catch { break; }
                    item.SourceCode = sourceCode;
                }
                else
                {
                    item.Error = GetReadErrorMessage(errorKind);
                }

                results[validCount] = item;
                validCount++;
            }
            return true;
        }

        private static int AppendCompletedToCache(FileStream stream, ExtractedFile[] results, string[] paths, int startIndex)
        {
            int index = startIndex;
            using (MemoryStream buffer = new MemoryStream())
            using (BinaryWriter writer = new BinaryWriter(buffer, Encoding.UTF8, true))
            {
                while (index < results.Length && results[index].Completed)
                {
                    ExtractedFile item = results[index];
                    writer.Write(index);
                    writer.Write(FingerprintPath(paths[index]));
                    writer.Write(item.IsError ? 0L : item.Date.Ticks);
                    writer.Write(item.Size);
                    writer.Write(item.IsError ? (byte)0 : item.SourceCode);
                    writer.Write(item.ErrorKind);
                    writer.Write((ushort)0);
                    index++;
                }
                byte[] bytes = buffer.ToArray();
                if (bytes.Length > 0)
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
            }
            return index;
        }

        private ExtractedFile[] ExtractFiles(List<string> paths, PhotoSortOptions options, PhotoSortStats stats)
        {
            ExtractedFile[] results = new ExtractedFile[paths.Count];
            stats.CacheHits = 0;
            stats.CachePath = null;
            if (paths.Count == 0)
            {
                NotifyPlan(options, 0, 0);
                return results;
            }

            string[] pathArray = paths.ToArray();
            ulong pathListHash = FingerprintPathList(pathArray, options.SkipExif);
            FileStream cacheStream = null;
            int cachedCount = 0;

            if (!string.IsNullOrEmpty(options.CachePath))
            {
                try
                {
                    string cacheDirectory = Path.GetDirectoryName(options.CachePath);
                    if (!string.IsNullOrEmpty(cacheDirectory)) { Directory.CreateDirectory(cacheDirectory); }
                    cacheStream = new FileStream(options.CachePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.None);
                    int validCount;
                    bool headerValid = TryLoadScanCache(cacheStream, pathArray, pathListHash, results, out validCount);
                    if (headerValid)
                    {
                        cachedCount = validCount;
                        cacheStream.SetLength((long)CacheHeaderBytes + ((long)validCount * CacheRecordBytes));
                        cacheStream.Position = cacheStream.Length;
                    }
                    else
                    {
                        cachedCount = 0;
                        WriteScanCacheHeader(cacheStream, pathArray.Length, pathListHash);
                        cacheStream.Position = cacheStream.Length;
                    }
                    stats.CacheHits = cachedCount;
                    stats.CachePath = options.CachePath;
                }
                catch (Exception ex)
                {
                    Warn(options, "Не удалось открыть кеш сканирования: " + ex.Message);
                    if (cacheStream != null)
                    {
                        try { cacheStream.Dispose(); }
                        catch { }
                        cacheStream = null;
                    }
                    cachedCount = 0;
                    stats.CacheHits = 0;
                    stats.CachePath = null;
                }
            }

            if (cachedCount >= paths.Count)
            {
                if (cacheStream != null) { cacheStream.Dispose(); }
                NotifyPlan(options, paths.Count, paths.Count);
                return results;
            }

            int workerCount = options.WorkerCount;
            if (workerCount < 1) { workerCount = 1; }
            if (workerCount > paths.Count) { workerCount = paths.Count; }

            ExtractionContext context = new ExtractionContext();
            context.Paths = pathArray;
            context.Results = results;
            context.NextIndex = -1;
            context.Completed = cachedCount;
            context.SkipExif = options.SkipExif;

            Thread[] workers = new Thread[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                Thread worker = new Thread(RunExtractionWorker);
                worker.IsBackground = true;
                workers[i] = worker;
                worker.Start(context);
            }

            // Колбэк прогресса вызываем только из главного потока PowerShell.
            int lastReported = -1;
            int nextToSave = cachedCount;
            DateTime nextCacheFlush = DateTime.UtcNow.AddSeconds(1);
            while (true)
            {
                int completed = Volatile.Read(ref context.Completed);
                if (completed != lastReported)
                {
                    NotifyPlan(options, completed, paths.Count);
                    lastReported = completed;
                }
                if (completed >= paths.Count) { break; }

                if (cacheStream != null && DateTime.UtcNow >= nextCacheFlush)
                {
                    try
                    {
                        nextToSave = AppendCompletedToCache(cacheStream, results, pathArray, nextToSave);
                    }
                    catch (Exception ex)
                    {
                        Warn(options, "Не удалось сохранить кеш сканирования: " + ex.Message);
                        try { cacheStream.Dispose(); }
                        catch { }
                        cacheStream = null;
                        stats.CachePath = null;
                    }
                    nextCacheFlush = DateTime.UtcNow.AddSeconds(1);
                }
                Thread.Sleep(150);
            }
            for (int i = 0; i < workers.Length; i++) { workers[i].Join(); }

            if (cacheStream != null)
            {
                try
                {
                    nextToSave = AppendCompletedToCache(cacheStream, results, pathArray, nextToSave);
                    cacheStream.Dispose();
                }
                catch (Exception ex)
                {
                    Warn(options, "Не удалось сохранить кеш сканирования: " + ex.Message);
                    try { cacheStream.Dispose(); }
                    catch { }
                    stats.CachePath = null;
                }
            }

            NotifyPlan(options, paths.Count, paths.Count);
            return results;
        }

        private void RunExtractionWorker(object state)
        {
            ExtractionContext context = (ExtractionContext)state;
            byte[] jpegBuffer = new byte[JpegHeaderBytes];
            byte[] rawBuffer = new byte[RawHeaderBytes];
            ExifParser parser = new ExifParser();

            while (true)
            {
                int index = Interlocked.Increment(ref context.NextIndex);
                if (index >= context.Paths.Length) { break; }
                if (context.Results[index].Completed) { continue; }

                string path = context.Paths[index];
                ExtractedFile item = new ExtractedFile();
                try
                {
                    FileInfo fileInfo = new FileInfo(path);
                    item.Size = fileInfo.Length;
                    string extension = Path.GetExtension(path);
                    bool isJpeg = JpegExtensions.Contains(extension);
                    bool canHaveExif = isJpeg || RawExtensions.Contains(extension);
                    byte[] buffer = isJpeg ? jpegBuffer : rawBuffer;
                    DateTime date;
                    byte sourceCode;
                    GetDateInfo(path, fileInfo, buffer, buffer.Length, parser, context.SkipExif || !canHaveExif, out date, out sourceCode);
                    item.Date = date;
                    item.SourceCode = sourceCode;
                }
                catch (Exception ex)
                {
                    byte errorKind = ClassifyReadError(ex);
                    item.IsError = true;
                    item.ErrorKind = errorKind;
                    item.Error = GetReadErrorMessage(errorKind);
                }
                item.Completed = true;
                context.Results[index] = item;
                Interlocked.Increment(ref context.Completed);
            }
        }

        private static void GetDateInfo(string path, FileInfo fileInfo, byte[] header, int headerLimit, ExifParser parser, bool skipExif, out DateTime date, out byte sourceCode)
        {
            int length = 0;
            if (!skipExif)
            {
                try
                {
                    length = ReadHeader(path, header, headerLimit);
                }
                catch
                {
                    length = 0;
                }
            }

            if (!skipExif && length >= 8)
            {
                bool littleEndianHeader = header[0] == 0x49 && header[1] == 0x49;
                bool bigEndianHeader = header[0] == 0x4D && header[1] == 0x4D;
                if (littleEndianHeader || bigEndianHeader)
                {
                    if (parser.TryRead(header, length, 0, out date, out sourceCode))
                    {
                        return;
                    }
                }
                else
                {
                    int searchFrom = 0;
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        int markerIndex = IndexOfBytes(header, length, ExifMarker, searchFrom);
                        if (markerIndex < 0) { break; }
                        if (parser.TryRead(header, length, markerIndex + 6, out date, out sourceCode))
                        {
                            return;
                        }
                        searchFrom = markerIndex + 6;
                    }
                }
            }

            DateTime nameDate = GetDateFromFileName(Path.GetFileName(path));
            if (nameDate != DateTime.MinValue)
            {
                date = nameDate;
                sourceCode = 3;
                return;
            }

            DateTime modified = fileInfo.LastWriteTime.Date;
            if (modified.Year < 1900 || modified.Year > 2100)
            {
                DateTime created = fileInfo.CreationTime.Date;
                if (created.Year >= 1900 && created.Year <= 2100)
                {
                    date = created;
                    sourceCode = 5;
                    return;
                }
            }
            date = modified;
            sourceCode = 4;
        }

        private static int ReadHeader(string path, byte[] buffer, int maxBytes)
        {
            int limit = Math.Min(buffer.Length, maxBytes);
            int total = 0;
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan))
            {
                while (total < limit)
                {
                    int read = stream.Read(buffer, total, limit - total);
                    if (read <= 0) { break; }
                    total += read;
                }
            }
            return total;
        }

        private static bool IsIncludedExtension(string extension, string fileTypes, HashSet<string> customExtensions)
        {
            string category = (fileTypes ?? "Photos").ToLowerInvariant();
            switch (category)
            {
                case "all":
                    return true;
                case "images":
                    return JpegExtensions.Contains(extension) || RawExtensions.Contains(extension) || ImageExtraExtensions.Contains(extension);
                case "video":
                    return VideoExtensions.Contains(extension);
                case "audio":
                    return AudioExtensions.Contains(extension);
                case "documents":
                    return DocumentExtensions.Contains(extension);
                case "custom":
                    return customExtensions != null && customExtensions.Contains(extension);
                default:
                    return JpegExtensions.Contains(extension) || RawExtensions.Contains(extension);
            }
        }

        private static string GetGroupFolder(string groupBy, DateTime date, string extension)
        {
            string mode = (groupBy ?? "Date").ToLowerInvariant();
            if (mode == "year")
            {
                return date.ToString("yyyy", CultureInfo.InvariantCulture);
            }
            if (mode == "month")
            {
                return date.ToString("yyyy", CultureInfo.InvariantCulture) + "\\" + date.ToString("MM", CultureInfo.InvariantCulture);
            }
            if (mode == "type")
            {
                if (JpegExtensions.Contains(extension)) { return "JPG"; }
                if (RawExtensions.Contains(extension)) { return "RAW"; }
                if (ImageExtraExtensions.Contains(extension)) { return "IMAGE"; }
                if (VideoExtensions.Contains(extension)) { return "VIDEO"; }
                if (AudioExtensions.Contains(extension)) { return "AUDIO"; }
                if (DocumentExtensions.Contains(extension)) { return "DOCUMENTS"; }
                return "OTHER";
            }
            if (mode == "extension")
            {
                if (string.IsNullOrEmpty(extension)) { return "_NO_EXTENSION"; }
                return extension.TrimStart('.').ToUpperInvariant();
            }
            if (mode == "flat")
            {
                return "";
            }
            return date.ToString("yyyy", CultureInfo.InvariantCulture) + "\\" +
                date.ToString("MM", CultureInfo.InvariantCulture) + "\\" +
                date.ToString("dd", CultureInfo.InvariantCulture);
        }

        private static int IndexOfBytes(byte[] data, int length, byte[] pattern, int start)
        {
            int limit = length - pattern.Length;
            for (int i = start; i <= limit; i++)
            {
                if (data[i] != pattern[0]) { continue; }
                bool match = true;
                for (int j = 1; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) { return i; }
            }
            return -1;
        }

        private static DateTime GetDateFromFileName(string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            for (int p = 0; p < NamePatterns.Length; p++)
            {
                Match match = NamePatterns[p].Match(stem);
                if (!match.Success) { continue; }
                int year;
                int month;
                int day;
                if (!int.TryParse(match.Groups["year"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out year) ||
                    !int.TryParse(match.Groups["month"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out month) ||
                    !int.TryParse(match.Groups["day"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out day))
                {
                    continue;
                }
                DateTime date;
                if (TryMakeDate(year, month, day, out date)) { return date; }
            }
            return DateTime.MinValue;
        }

        private static bool TryMakeDate(int year, int month, int day, out DateTime date)
        {
            date = DateTime.MinValue;
            if (year < 1900 || year > 2100 || month < 1 || month > 12 || day < 1 || day > 31)
            {
                return false;
            }
            try
            {
                date = new DateTime(year, month, day);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSameContent(string leftPath, string rightPath, Dictionary<string, byte[]> hashCache)
        {
            FileInfo left = new FileInfo(leftPath);
            FileInfo right = new FileInfo(rightPath);
            if (left.Length != right.Length) { return false; }

            byte[] leftHash = GetCachedHash(leftPath, hashCache);
            byte[] rightHash = GetCachedHash(rightPath, hashCache);
            if (leftHash.Length != rightHash.Length) { return false; }
            for (int i = 0; i < leftHash.Length; i++)
            {
                if (leftHash[i] != rightHash[i]) { return false; }
            }
            return true;
        }

        private static byte[] GetCachedHash(string path, Dictionary<string, byte[]> hashCache)
        {
            byte[] cached;
            if (hashCache.TryGetValue(path, out cached)) { return cached; }
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                hashCache[path] = hash;
                return hash;
            }
        }

        private static void MoveFile(string sourcePath, string targetPath)
        {
            string sourceRoot = Path.GetPathRoot(sourcePath) ?? "";
            string targetRoot = Path.GetPathRoot(targetPath) ?? "";
            if (string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(sourcePath, targetPath);
            }
            else
            {
                File.Copy(sourcePath, targetPath, false);
                File.Delete(sourcePath);
            }
        }

        private sealed class ExifParser
        {
            private readonly long[] _visited = new long[8];
            private int _visitedCount;
            private bool _hasOriginal;
            private bool _hasDigitized;
            private bool _hasModified;
            private DateTime _original;
            private DateTime _digitized;
            private DateTime _modified;

            public bool TryRead(byte[] data, int length, int tiffStart, out DateTime date, out byte sourceCode)
            {
                date = DateTime.MinValue;
                sourceCode = 0;
                _visitedCount = 0;
                _hasOriginal = false;
                _hasDigitized = false;
                _hasModified = false;

                if (tiffStart < 0 || length < 8 || tiffStart + 8 > length) { return false; }
                bool littleEndian;
                if (data[tiffStart] == 0x49 && data[tiffStart + 1] == 0x49) { littleEndian = true; }
                else if (data[tiffStart] == 0x4D && data[tiffStart + 1] == 0x4D) { littleEndian = false; }
                else { return false; }

                uint firstIfd = ReadU32(data, tiffStart + 4, littleEndian);
                if (firstIfd < 8 || (long)tiffStart + firstIfd + 2 > length) { return false; }
                ReadIfd(data, length, tiffStart, (long)firstIfd, littleEndian, 0);

                if (_hasOriginal) { date = _original; sourceCode = 0; return true; }
                if (_hasDigitized) { date = _digitized; sourceCode = 1; return true; }
                if (_hasModified) { date = _modified; sourceCode = 2; return true; }
                return false;
            }

            private void ReadIfd(byte[] data, int length, int tiffStart, long offset, bool littleEndian, int depth)
            {
                if (depth > 2 || offset < 8 || _visitedCount >= _visited.Length) { return; }
                long absolute = (long)tiffStart + offset;
                if (absolute < 0 || absolute + 2 > length) { return; }
                for (int v = 0; v < _visitedCount; v++)
                {
                    if (_visited[v] == offset) { return; }
                }
                _visited[_visitedCount++] = offset;

                int count = ReadU16(data, (int)absolute, littleEndian);
                if (count <= 0 || count > 512) { return; }
                long entryStart = absolute + 2;

                for (int i = 0; i < count; i++)
                {
                    long entry = entryStart + 12L * i;
                    if (entry + 12 > length) { break; }
                    int tag = ReadU16(data, (int)entry, littleEndian);
                    if (tag == 0x8769)
                    {
                        uint pointer = ReadU32(data, (int)entry + 8, littleEndian);
                        ReadIfd(data, length, tiffStart, (long)pointer, littleEndian, depth + 1);
                        continue;
                    }
                    if (tag != 0x9003 && tag != 0x9004 && tag != 0x0132) { continue; }

                    int valueType = ReadU16(data, (int)entry + 2, littleEndian);
                    uint valueLength = ReadU32(data, (int)entry + 4, littleEndian);
                    if (valueType != 2 || valueLength < 8 || valueLength > 64) { continue; }

                    long valueOffset;
                    if (valueLength <= 4)
                    {
                        valueOffset = entry + 8;
                    }
                    else
                    {
                        valueOffset = (long)tiffStart + ReadU32(data, (int)entry + 8, littleEndian);
                    }
                    if (valueOffset < 0 || valueOffset + valueLength > length) { continue; }

                    string text = Encoding.ASCII.GetString(data, (int)valueOffset, (int)valueLength).TrimEnd('\0').Trim();
                    DateTime parsed;
                    if (!TryParseExifDate(text, out parsed)) { continue; }

                    if (tag == 0x9003 && !_hasOriginal)
                    {
                        _hasOriginal = true;
                        _original = parsed;
                    }
                    else if (tag == 0x9004 && !_hasDigitized)
                    {
                        _hasDigitized = true;
                        _digitized = parsed;
                    }
                    else if (tag == 0x0132 && !_hasModified)
                    {
                        _hasModified = true;
                        _modified = parsed;
                    }
                }
            }

            private static int ReadU16(byte[] data, int offset, bool littleEndian)
            {
                if (littleEndian)
                {
                    return data[offset] | (data[offset + 1] << 8);
                }
                return (data[offset] << 8) | data[offset + 1];
            }

            private static uint ReadU32(byte[] data, int offset, bool littleEndian)
            {
                if (littleEndian)
                {
                    return (uint)(data[offset] | (data[offset + 1] << 8) |
                                  (data[offset + 2] << 16) | (data[offset + 3] << 24));
                }
                return (uint)((data[offset] << 24) | (data[offset + 1] << 16) |
                              (data[offset + 2] << 8) | data[offset + 3]);
            }

            private static bool TryParseExifDate(string text, out DateTime date)
            {
                date = DateTime.MinValue;
                if (string.IsNullOrEmpty(text)) { return false; }
                string value = text.Trim();
                if (value.Length < 10) { return false; }
                if (value[4] != ':' && value[4] != '-' && value[4] != '/') { return false; }
                if (value[7] != ':' && value[7] != '-' && value[7] != '/') { return false; }

                int year = ParseDigits(value, 0, 4);
                int month = ParseDigits(value, 5, 2);
                int day = ParseDigits(value, 8, 2);
                if (year < 0 || month < 0 || day < 0) { return false; }
                return TryMakeDate(year, month, day, out date);
            }

            private static int ParseDigits(string value, int start, int count)
            {
                int result = 0;
                for (int i = 0; i < count; i++)
                {
                    char c = value[start + i];
                    if (c < '0' || c > '9') { return -1; }
                    result = result * 10 + (c - '0');
                }
                return result;
            }
        }
    }
}
