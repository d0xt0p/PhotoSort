from __future__ import annotations

import csv
import io
import os
import struct
import subprocess
import unittest
import uuid
from datetime import datetime
from pathlib import Path

from PIL import Image


ROOT = Path(__file__).resolve().parent.parent
SCRIPT = ROOT / "PhotoSort.ps1"
PS = "powershell.exe"


def _align4(value: int) -> int:
    return (value + 3) & ~3


def make_tiff(
    *,
    original: str | None = None,
    digitized: str | None = None,
    modify: str | None = None,
    endian: str = "<",
    magic: int = 42,
) -> bytes:
    """Build a small TIFF with IFD0/ExifIFD date tags and no image payload."""
    order = b"II" if endian == "<" else b"MM"
    ifd0_raw: dict[int, bytes] = {}
    exif_raw: dict[int, bytes] = {}
    if modify:
        ifd0_raw[0x0132] = modify.encode("ascii") + b"\0"
    if original:
        exif_raw[0x9003] = original.encode("ascii") + b"\0"
    if digitized:
        exif_raw[0x9004] = digitized.encode("ascii") + b"\0"

    ifd0_count = len(ifd0_raw) + (1 if exif_raw else 0)
    ifd0_offset = 8
    ifd0_size = 2 + 12 * ifd0_count + 4
    exif_offset = _align4(ifd0_offset + ifd0_size) if exif_raw else None
    exif_size = 2 + 12 * len(exif_raw) + 4 if exif_raw else 0
    data_offset = _align4(
        (exif_offset + exif_size) if exif_raw else (ifd0_offset + ifd0_size)
    )

    next_offset = data_offset
    offsets: dict[tuple[str, int], int] = {}
    for tag in sorted(ifd0_raw):
        offsets[("ifd0", tag)] = next_offset
        next_offset = _align4(next_offset + len(ifd0_raw[tag]))
    for tag in sorted(exif_raw):
        offsets[("exif", tag)] = next_offset
        next_offset = _align4(next_offset + len(exif_raw[tag]))

    def encode_ifd(tags: dict[int, bytes], kind: str, pointer: int | None = None) -> bytes:
        entries: list[tuple[int, bytes]] = []
        for tag, raw in tags.items():
            if len(raw) <= 4:
                value = raw.ljust(4, b"\0")
            else:
                value = struct.pack(endian + "I", offsets[(kind, tag)])
            entries.append((tag, struct.pack(endian + "HHI", tag, 2, len(raw)) + value))
        if pointer is not None:
            entries.append(
                (0x8769, struct.pack(endian + "HHII", 0x8769, 4, 1, pointer))
            )
        entries.sort(key=lambda item: item[0])
        body = struct.pack(endian + "H", len(entries))
        body += b"".join(entry for _, entry in entries)
        body += struct.pack(endian + "I", 0)
        return body

    header = order + struct.pack(endian + "H", magic) + struct.pack(endian + "I", 8)
    result = bytearray(header)
    result += encode_ifd(ifd0_raw, "ifd0", exif_offset)
    if exif_raw and exif_offset is not None:
        result += b"\0" * (exif_offset - len(result))
        result += encode_ifd(exif_raw, "exif")
    result += b"\0" * (data_offset - len(result))
    for tag in sorted(ifd0_raw):
        if len(ifd0_raw[tag]) > 4:
            result += b"\0" * (offsets[("ifd0", tag)] - len(result))
            result += ifd0_raw[tag]
    for tag in sorted(exif_raw):
        if len(exif_raw[tag]) > 4:
            result += b"\0" * (offsets[("exif", tag)] - len(result))
            result += exif_raw[tag]
    return bytes(result)


def plain_jpeg(color: tuple[int, int, int] = (120, 60, 180)) -> bytes:
    buffer = io.BytesIO()
    Image.new("RGB", (24, 16), color).save(buffer, format="JPEG", quality=70)
    return buffer.getvalue()


def jpeg_with_exif(
    *,
    original: str | None = None,
    digitized: str | None = None,
    modify: str | None = None,
    color: tuple[int, int, int] = (120, 60, 180),
) -> bytes:
    base = plain_jpeg(color)
    tiff = make_tiff(original=original, digitized=digitized, modify=modify)
    payload = b"Exif\0\0" + tiff
    segment = b"\xff\xe1" + struct.pack(">H", len(payload) + 2) + payload
    return base[:2] + segment + base[2:]


def set_mtime(path: Path, value: str) -> None:
    timestamp = datetime.strptime(value, "%Y-%m-%d %H:%M:%S").timestamp()
    os.utime(path, (timestamp, timestamp))


def write_photo(path: Path, data: bytes, mtime: str = "2010-01-01 12:00:00") -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    set_mtime(path, mtime)


def snapshot(root: Path) -> dict[str, tuple[int, int, str]]:
    result: dict[str, tuple[int, int, str]] = {}
    if not root.exists():
        return result
    for path in sorted(root.rglob("*")):
        if path.is_file():
            stat = path.stat()
            import hashlib

            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            result[str(path.relative_to(root))] = (
                stat.st_size,
                stat.st_mtime_ns,
                digest,
            )
    return result


def build_case(root: Path, *, with_destination: bool = True) -> tuple[Path, Path]:
    source = root / "found.001"
    destination = root / "Photo after Restore"
    source.mkdir(parents=True, exist_ok=True)

    # EXIF has priority even when the filename and filesystem date say otherwise.
    write_photo(
        source / "01_exif" / "exif_img.JPG",
        jpeg_with_exif(original="2023:05:06 07:08:09", color=(200, 30, 30)),
        "2010-01-01 12:00:00",
    )
    write_photo(
        source / "02_exif" / "digitized.jpg",
        jpeg_with_exif(digitized="2022:02:03 04:05:06", color=(20, 200, 30)),
    )
    write_photo(
        source / "03_exif" / "modified.jpeg",
        jpeg_with_exif(modify="2020:12:31 23:59:59", color=(30, 30, 200)),
    )
    write_photo(
        source / "10_name_vs_exif" / "IMG_20240101_000000.jpg",
        jpeg_with_exif(original="2023:12:31 23:59:59", color=(250, 250, 20)),
    )

    # Filename dates are used when there is no EXIF.
    write_photo(
        source / "04_names" / "IMG_2021-08-09_101112.jpg",
        plain_jpeg((90, 10, 10)),
    )
    write_photo(
        source / "04_names" / "PXL_20211231_235959123.jpg",
        plain_jpeg((10, 90, 10)),
    )
    write_photo(
        source / "04_names" / "Screenshot_2024-07-15-12-34-56.jpg",
        plain_jpeg((10, 10, 90)),
    )
    write_photo(
        source / "04_names" / "photo_10.08.2021.jpg",
        plain_jpeg((90, 90, 10)),
    )
    write_photo(
        source / "04_names" / "20220717183045.jpg",
        plain_jpeg((10, 90, 90)),
    )
    write_photo(
        source / "11_unicode" / "Фото из отпуска 2023-01-02.jpg",
        plain_jpeg((90, 10, 90)),
    )

    # Filesystem time is the final fallback.
    write_photo(
        source / "05_fallback" / "random_picture.jpg",
        plain_jpeg((55, 66, 77)),
        "2019-11-12 13:14:15",
    )
    write_photo(
        source / "05_fallback" / "broken.jpg",
        b"this is not actually a JPEG, but its extension is .jpg",
        "2014-05-06 07:08:09",
    )
    write_photo(
        source / "06_raw" / "mystery.raw",
        b"RAWDATA WITHOUT METADATA",
        "2011-10-11 12:13:14",
    )

    # Native TIFF parser, including both byte orders and alternate RAW magics.
    write_photo(
        source / "06_raw" / "raw_le.dng",
        make_tiff(original="2018:03:04 05:06:07"),
    )
    write_photo(
        source / "06_raw" / "raw_be.raw",
        make_tiff(original="2016:09:08 07:08:09", endian=">"),
    )
    write_photo(
        source / "06_raw" / "olympus.orf",
        make_tiff(modify="2015:04:03 01:02:03", magic=0x4F52),
    )
    write_photo(
        source / "06_raw" / "fuji.raf",
        b"FUJIFILMCCD-RAW TEST HEADER" + b"Exif\0\0"
        + make_tiff(original="2013:06:07 08:09:10") + b"TRAILER",
    )
    write_photo(
        source / "06_raw" / "canon.cr3",
        b"\0\0\0\x18ftypcrx TEST CONTAINER" + b"Exif\0\0"
        + make_tiff(original="2012:04:05 06:07:08") + b"TRAILER",
    )

    # Different content + same name/date => "(2)".
    write_photo(
        source / "07_collisions" / "a" / "same.jpg",
        plain_jpeg((255, 0, 0)),
        "2017-01-02 03:04:05",
    )
    write_photo(
        source / "07_collisions" / "b" / "same.jpg",
        plain_jpeg((0, 255, 0)),
        "2017-01-02 03:04:05",
    )

    # Identical content + same name/date => second copy is skipped.
    duplicate_jpeg = jpeg_with_exif(original="2017:03:04 05:06:07", color=(1, 2, 3))
    write_photo(
        source / "08_dupes" / "a" / "dup.jpg",
        duplicate_jpeg,
        "2010-01-01 12:00:00",
    )
    write_photo(
        source / "08_dupes" / "b" / "dup.jpg",
        duplicate_jpeg,
        "2010-01-01 12:00:00",
    )

    existing_bytes = plain_jpeg((44, 55, 66))
    already_bytes = jpeg_with_exif(original="2020:01:06 12:00:00", color=(77, 88, 99))
    write_photo(
        source / "09_existing" / "existing.jpg",
        existing_bytes,
        "2020-01-05 12:00:00",
    )
    write_photo(
        source / "09_existing" / "already.jpg",
        already_bytes,
        "2010-01-01 12:00:00",
    )
    (source / "notes.txt").write_text("not a photo", encoding="utf-8")

    if with_destination:
        (destination / "2020" / "01" / "05").mkdir(parents=True, exist_ok=True)
        (destination / "2020" / "01" / "06").mkdir(parents=True, exist_ok=True)
        (destination / "2020" / "01" / "05" / "existing.jpg").write_bytes(
            b"PRE-EXISTING DIFFERENT FILE"
        )
        (destination / "2020" / "01" / "06" / "already.jpg").write_bytes(already_bytes)
    return source, destination


def read_report(path: Path) -> list[dict[str, str]]:
    with path.open("r", encoding="utf-8-sig", newline="") as handle:
        return list(csv.DictReader(handle, delimiter=";"))


def decode_console(data: bytes) -> str:
    for encoding in ("utf-8-sig", "cp1251", "cp866"):
        try:
            return data.decode(encoding)
        except UnicodeDecodeError:
            continue
    return data.decode("utf-8", errors="replace")


class PhotoSortTests(unittest.TestCase):
    maxDiff = None

    def setUp(self) -> None:
        # The DSH sandbox gives Python-created directories a narrower ACL than
        # PowerShell-created ones, so create the test root through PowerShell.
        self.temp = ROOT / ("photosort-test-" + uuid.uuid4().hex[:10])
        env = dict(os.environ)
        env["PHOTOSORT_TEST_ROOT"] = str(self.temp)
        subprocess.run(
            [
                PS,
                "-NoProfile",
                "-Command",
                "New-Item -ItemType Directory -Path $env:PHOTOSORT_TEST_ROOT | Out-Null",
            ],
            env=env,
            check=True,
        )

    def tearDown(self) -> None:
        env = dict(os.environ)
        env["PHOTOSORT_TEST_ROOT"] = str(self.temp)
        subprocess.run(
            [
                PS,
                "-NoProfile",
                "-Command",
                "Remove-Item -LiteralPath $env:PHOTOSORT_TEST_ROOT -Recurse -Force -ErrorAction SilentlyContinue",
            ],
            env=env,
            check=False,
        )

    def run_script(self, *arguments: object, stdin: str | None = None) -> subprocess.CompletedProcess:
        command = [
            PS,
            "-NoLogo",
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            str(SCRIPT),
            *[str(item) for item in arguments],
        ]
        env = dict(os.environ)
        env["PHOTOSORT_CACHE_DIR"] = str(self.temp / "cache")
        result = subprocess.run(
            command,
            input=(stdin.encode("ascii") if stdin is not None else None),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            cwd=str(self.temp),
            env=env,
            timeout=180,
        )
        result.stdout_text = decode_console(result.stdout)
        result.stderr_text = decode_console(result.stderr)
        return result

    def assert_ok(self, result: subprocess.CompletedProcess) -> None:
        if result.returncode != 0:
            self.fail(
                f"exit {result.returncode}\nSTDOUT:\n{result.stdout_text}\nSTDERR:\n{result.stderr_text}"
            )

    def test_script_defaults(self) -> None:
        text = SCRIPT.read_text(encoding="utf-8-sig")
        self.assertIn("[string]$Source = ''", text)
        self.assertIn("[string]$Destination = ''", text)
        self.assertIn("$Mode = 'Move'", text)
        self.assertIn("$DuplicateMode = 'Rename'", text)
        self.assertTrue((ROOT / "SortPhotos.cmd").is_file())
        self.assertTrue((ROOT / "PhotoSortEngine.cs").is_file())
        self.assertIn("-Wizard", (ROOT / "SortPhotos.cmd").read_text(encoding="ascii"))

        missing = self.run_script()
        self.assertEqual(missing.returncode, 1)
        self.assertIn("Не задана исходная папка", missing.stdout_text)

        source, _ = build_case(self.temp, with_destination=False)
        preview = self.run_script("-Source", source)
        self.assert_ok(preview)
        expected = self.temp / "found.001_sorted"
        self.assertIn(f"Назначение:   {expected}", preview.stdout_text)
        self.assertFalse(expected.exists())

    def test_preview_does_not_touch_anything(self) -> None:
        source, destination = build_case(self.temp)
        source_before = snapshot(source)
        destination_before = snapshot(destination)
        report = self.temp / "preview-report.csv"

        result = self.run_script(
            "-Source", source, "-Destination", destination, "-ReportPath", report
        )

        self.assert_ok(result)
        self.assertEqual(snapshot(source), source_before)
        self.assertEqual(snapshot(destination), destination_before)
        self.assertEqual(result.returncode, 0)
        out = result.stdout_text
        self.assertIn("ПРОСМОТР", out)
        self.assertIn("24 (JPG: 18, RAW/TIFF: 6)", out)
        self.assertIn("Будет обработано:          24", out)
        self.assertIn("Пропущено дубликатов:      0", out)
        rows = read_report(report)
        self.assertEqual(len(rows), 24)
        statuses = [row["Статус"] for row in rows]
        self.assertEqual(statuses.count("Запланировано"), 24)
        self.assertEqual(statuses.count("Пропущен: одинаковый файл уже есть"), 0)
        self.assertEqual(result.stderr_text.strip(), "")

    def test_preview_does_not_create_destination(self) -> None:
        source, destination = build_case(self.temp, with_destination=False)
        result = self.run_script("-Source", source, "-Destination", destination)
        self.assert_ok(result)
        self.assertFalse(destination.exists())
        self.assertIn("Будет обработано:          24", result.stdout_text)
        self.assertIn("Пропущено дубликатов:      0", result.stdout_text)

    def test_copy_mode_preserves_originals(self) -> None:
        source, destination = build_case(self.temp)
        source_before = snapshot(source)
        report = self.temp / "copy-report.csv"

        result = self.run_script(
            "-Source", source,
            "-Destination", destination,
            "-Mode", "Copy",
            "-ReportPath", report,
            "-Apply",
        )

        self.assert_ok(result)
        self.assertEqual(snapshot(source), source_before)
        out = result.stdout_text
        self.assertIn("копирование", out)
        self.assertIn("Успешно обработано:        24", out)
        self.assertIn("Пропущено дубликатов:      0", out)
        self.assertIn("Ошибок при обработке:      0", out)

        expected = {
            "2023/05/06/exif_img.JPG",
            "2022/02/03/digitized.jpg",
            "2020/12/31/modified.jpeg",
            "2023/12/31/IMG_20240101_000000.jpg",
            "2021/08/09/IMG_2021-08-09_101112.jpg",
            "2021/12/31/PXL_20211231_235959123.jpg",
            "2024/07/15/Screenshot_2024-07-15-12-34-56.jpg",
            "2021/08/10/photo_10.08.2021.jpg",
            "2022/07/17/20220717183045.jpg",
            "2023/01/02/Фото из отпуска 2023-01-02.jpg",
            "2019/11/12/random_picture.jpg",
            "2014/05/06/broken.jpg",
            "2011/10/11/mystery.raw",
            "2018/03/04/raw_le.dng",
            "2016/09/08/raw_be.raw",
            "2015/04/03/olympus.orf",
            "2013/06/07/fuji.raf",
            "2012/04/05/canon.cr3",
            "2017/01/02/same.jpg",
            "2017/01/02/same (2).jpg",
            "2017/03/04/dup.jpg",
            "2017/03/04/dup (2).jpg",
            "2020/01/05/existing (2).jpg",
            "2020/01/05/existing.jpg",
            "2020/01/06/already (2).jpg",
            "2020/01/06/already.jpg",
        }
        actual = {
            str(path.relative_to(destination)).replace("\\", "/")
            for path in destination.rglob("*")
            if path.is_file()
        }
        self.assertEqual(actual, expected)
        self.assertEqual(
            (destination / "2020/01/05/existing.jpg").read_bytes(),
            b"PRE-EXISTING DIFFERENT FILE",
        )

        rows = read_report(report)
        self.assertEqual(len(rows), 24)
        self.assertEqual([row["Статус"] for row in rows].count("Готово"), 24)
        self.assertEqual(
            [row["Статус"] for row in rows].count("Пропущен: одинаковый файл уже есть"),
            0,
        )
        self.assertTrue(all(row["Ошибка"] == "" for row in rows))
        origin_counts: dict[str, int] = {}
        for row in rows:
            origin_counts[row["Источник даты"]] = (
                origin_counts.get(row["Источник даты"], 0) + 1
            )
        self.assertEqual(origin_counts["EXIF: дата съёмки"], 9)
        self.assertEqual(origin_counts["EXIF: дата оцифровки"], 1)
        self.assertEqual(origin_counts["EXIF: дата изменения"], 2)
        self.assertEqual(origin_counts["Имя файла"], 6)
        self.assertEqual(origin_counts["Время изменения файла"], 6)

    def test_move_by_default_and_second_run(self) -> None:
        source, destination = build_case(self.temp)
        source_before = snapshot(source)

        result = self.run_script(
            "-Source", source, "-Destination", destination, "-Apply"
        )
        self.assert_ok(result)
        out = result.stdout_text
        self.assertIn("перенос", out)
        self.assertIn("Успешно обработано:        24", out)
        self.assertIn("Пропущено дубликатов:      0", out)
        self.assertIn("Ошибок при обработке:      0", out)

        reports = list(destination.glob("photo-sort-report-*.csv"))
        self.assertEqual(len(reports), 1)
        rows = read_report(reports[0])
        self.assertEqual(len(rows), 24)
        self.assertEqual([row["Статус"] for row in rows].count("Готово"), 24)
        self.assertEqual([row["Статус"] for row in rows].count("Пропущен: одинаковый файл уже есть"), 0)

        source_after = snapshot(source)
        self.assertEqual(set(source_after), {"notes.txt"})
        moved_dest = {
            str(path.relative_to(destination)).replace("\\", "/")
            for path in destination.rglob("*")
            if path.is_file() and not path.name.startswith("photo-sort-report-")
        }
        self.assertEqual(len(moved_dest), 26)
        self.assertIn("2017/03/04/dup.jpg", moved_dest)
        self.assertIn("2017/03/04/dup (2).jpg", moved_dest)
        self.assertIn("2020/01/06/already.jpg", moved_dest)
        self.assertIn("2020/01/06/already (2).jpg", moved_dest)
        self.assertIn("2017/01/02/same (2).jpg", moved_dest)
        self.assertEqual(len(source_before), 25)

        # После переноса в источнике остаётся только не-фото.
        before_rerun = snapshot(destination)
        rerun = self.run_script(
            "-Source", source, "-Destination", destination, "-Apply"
        )
        self.assert_ok(rerun)
        self.assertRegex(rerun.stdout_text, r"Найдено файлов:\s+0 \(JPG: 0, RAW/TIFF: 0\)")
        self.assertIn("Успешно обработано:        0", rerun.stdout_text)
        self.assertIn("Пропущено дубликатов:      0", rerun.stdout_text)
        self.assertEqual(snapshot(source), source_after)
        after_rerun = snapshot(destination)
        # The old report must stay intact; the rerun adds one new report.
        for rel, value in before_rerun.items():
            self.assertEqual(after_rerun[rel], value)
        self.assertEqual(len(after_rerun), len(before_rerun) + 1)
        self.assertEqual(
            {
                rel: value
                for rel, value in after_rerun.items()
                if not rel.startswith("photo-sort-report-")
            },
            {
                rel: value
                for rel, value in before_rerun.items()
                if not rel.startswith("photo-sort-report-")
            },
        )
        self.assertEqual(len(list(destination.glob("photo-sort-report-*.csv"))), 2)

    def test_duplicate_mode_skip_keeps_exact_copies(self) -> None:
        source, destination = build_case(self.temp)
        result = self.run_script(
            "-Source", source,
            "-Destination", destination,
            "-DuplicateMode", "Skip",
            "-Apply",
        )
        self.assert_ok(result)
        self.assertIn("Успешно обработано:        22", result.stdout_text)
        self.assertIn("Пропущено дубликатов:      2", result.stdout_text)
        self.assertTrue((source / "08_dupes" / "b" / "dup.jpg").is_file())
        self.assertTrue((source / "09_existing" / "already.jpg").is_file())
        self.assertEqual(
            set(snapshot(source)),
            {r"08_dupes\b\dup.jpg", r"09_existing\already.jpg", "notes.txt"},
        )
        self.assertTrue((destination / "2017" / "03" / "04" / "dup.jpg").is_file())
        self.assertFalse((destination / "2017" / "03" / "04" / "dup (2).jpg").exists())

    def test_duplicate_mode_rename_moves_every_photo(self) -> None:
        source, destination = build_case(self.temp, with_destination=False)
        result = self.run_script(
            "-Source", source,
            "-Destination", destination,
            "-DuplicateMode", "Rename",
            "-Apply",
        )
        self.assert_ok(result)
        self.assertIn("Успешно обработано:        24", result.stdout_text)
        self.assertIn("Пропущено дубликатов:      0", result.stdout_text)
        self.assertEqual(set(snapshot(source)), {"notes.txt"})
        self.assertTrue((destination / "2017" / "03" / "04" / "dup.jpg").is_file())
        self.assertTrue((destination / "2017" / "03" / "04" / "dup (2).jpg").is_file())
        self.assertTrue((destination / "2020" / "01" / "06" / "already.jpg").is_file())

    def test_wizard_cancel_and_confirm(self) -> None:
        source, destination = build_case(self.temp)
        source_before = snapshot(source)
        destination_before = snapshot(destination)
        answers = [str(source), str(destination), "", "", "", "", ""]
        cancelled = self.run_script("-Wizard", stdin="\n".join(answers) + "\n")
        self.assertEqual(cancelled.returncode, 0, cancelled.stdout_text + cancelled.stderr_text)
        self.assertIn("Отменено", cancelled.stdout_text)
        self.assertEqual(snapshot(source), source_before)
        self.assertEqual(snapshot(destination), destination_before)

        answers[-1] = "y"
        confirmed = self.run_script("-Wizard", stdin="\n".join(answers) + "\n")
        self.assert_ok(confirmed)
        self.assertIn("Сортировка завершена", confirmed.stdout_text)
        self.assertTrue(destination.exists())
        self.assertEqual(set(snapshot(source)), {"notes.txt"})
        final_photos = [
            path for path in destination.rglob("*")
            if path.is_file() and not path.name.startswith("photo-sort-report-")
        ]
        self.assertEqual(len(final_photos), 26)

    def test_scan_cache_resumes_after_truncation(self) -> None:
        source, destination = build_case(self.temp)
        cache_dir = self.temp / "cache"

        first = self.run_script("-Source", source, "-Destination", destination)
        self.assert_ok(first)
        cache_files = list(cache_dir.glob("scan-*.bin"))
        self.assertEqual(len(cache_files), 1)
        cache_file = cache_files[0]
        self.assertEqual(cache_file.stat().st_size, 64 + 32 * 24)
        self.assertNotIn("Взято из кеша скана:", first.stdout_text)

        # Обрываем журнал посреди четвёртой записи: годными остаются три.
        with cache_file.open("r+b") as handle:
            handle.truncate(64 + 32 * 3 + 7)

        resumed = self.run_script("-Source", source, "-Destination", destination)
        self.assert_ok(resumed)
        self.assertRegex(resumed.stdout_text, r"Взято из кеша скана:\s+3\b")
        self.assertIn("Будет обработано:          24", resumed.stdout_text)
        self.assertEqual(cache_file.stat().st_size, 64 + 32 * 24)

        # Быстрый и точный режимы не должны использовать даты друг друга.
        fast = self.run_script("-Source", source, "-Destination", destination, "-Fast")
        self.assert_ok(fast)
        self.assertNotIn("Взято из кеша скана:", fast.stdout_text)
        self.assertIn("Дата из EXIF:              0", fast.stdout_text)
        self.assertEqual(cache_file.stat().st_size, 64 + 32 * 24)

    def test_scan_cache_is_reset_when_file_list_changes(self) -> None:
        source, destination = build_case(self.temp)
        cache_dir = self.temp / "cache"
        first = self.run_script("-Source", source, "-Destination", destination)
        self.assert_ok(first)
        cache_file = next(cache_dir.glob("scan-*.bin"))
        self.assertEqual(cache_file.stat().st_size, 64 + 32 * 24)

        write_photo(
            source / "new_photo_2020-01-02.jpg",
            plain_jpeg((7, 8, 9)),
            "2020-01-02 03:04:05",
        )
        second = self.run_script("-Source", source, "-Destination", destination)
        self.assert_ok(second)
        self.assertNotIn("Взято из кеша скана:", second.stdout_text)
        self.assertIn("25 (JPG: 19, RAW/TIFF: 6)", second.stdout_text)
        self.assertEqual(cache_file.stat().st_size, 64 + 32 * 25)

    def test_file_types_and_grouping_modes(self) -> None:
        source = self.temp / "src"
        source.mkdir()
        write_photo(
            source / "photo.jpg",
            jpeg_with_exif(original="2023:05:06 07:08:09"),
            "2010-01-01 12:00:00",
        )
        write_photo(source / "image.png", b"PNGDATA", "2011-02-03 04:05:06")
        write_photo(source / "raw.cr2", b"RAWDATA", "2012-03-04 05:06:07")
        write_photo(source / "clip.mp4", b"MP4DATA", "2013-04-05 06:07:08")
        write_photo(source / "song.mp3", b"MP3DATA", "2014-05-06 07:08:09")
        write_photo(source / "doc.pdf", b"PDFDATA", "2015-06-07 08:09:10")

        by_type = self.temp / "by_type"
        result = self.run_script(
            "-Source", source, "-Destination", by_type,
            "-Mode", "Copy", "-FileTypes", "Images", "-GroupBy", "Type",
            "-Apply",
        )
        self.assert_ok(result)
        self.assertRegex(
            result.stdout_text,
            r"Найдено файлов:\s+3 \(JPG: 1, RAW/TIFF: 1, ДРУГИЕ: 1\)",
        )
        self.assertTrue((by_type / "JPG" / "photo.jpg").is_file())
        self.assertTrue((by_type / "RAW" / "raw.cr2").is_file())
        self.assertTrue((by_type / "IMAGE" / "image.png").is_file())
        self.assertFalse((by_type / "VIDEO").exists())

        # Пользовательский список расширений и группировка по расширению.
        by_extension = self.temp / "by_extension"
        result = self.run_script(
            "-Source", source, "-Destination", by_extension,
            "-Mode", "Copy", "-FileTypes", "Custom", "-Extensions", "mp4,pdf",
            "-GroupBy", "Extension", "-Apply",
        )
        self.assert_ok(result)
        self.assertTrue((by_extension / "MP4" / "clip.mp4").is_file())
        self.assertTrue((by_extension / "PDF" / "doc.pdf").is_file())
        self.assertEqual(
            len([
                p for p in by_extension.rglob("*")
                if p.is_file() and not p.name.startswith("photo-sort-report-")
            ]),
            2,
        )

        # Варианты группировки по дате и без подпапок.
        month = self.temp / "month"
        self.assert_ok(self.run_script(
            "-Source", source, "-Destination", month,
            "-Mode", "Copy", "-FileTypes", "Custom", "-Extensions", "jpg",
            "-GroupBy", "Month", "-Apply",
        ))
        self.assertTrue((month / "2023" / "05" / "photo.jpg").is_file())

        year = self.temp / "year"
        self.assert_ok(self.run_script(
            "-Source", source, "-Destination", year,
            "-Mode", "Copy", "-FileTypes", "Custom", "-Extensions", "jpg",
            "-GroupBy", "Year", "-Apply",
        ))
        self.assertTrue((year / "2023" / "photo.jpg").is_file())

        flat = self.temp / "flat"
        self.assert_ok(self.run_script(
            "-Source", source, "-Destination", flat,
            "-Mode", "Copy", "-FileTypes", "Custom", "-Extensions", "jpg",
            "-GroupBy", "Flat", "-Apply",
        ))
        self.assertTrue((flat / "photo.jpg").is_file())

    def test_wizard_selects_images_and_groups_by_type(self) -> None:
        source = self.temp / "src"
        source.mkdir()
        write_photo(source / "photo.jpg", plain_jpeg(), "2010-01-01 12:00:00")
        write_photo(source / "image.png", b"PNGDATA", "2011-02-03 04:05:06")
        write_photo(source / "clip.mp4", b"MP4DATA", "2013-04-05 06:07:08")
        destination = self.temp / "result"
        answers = [str(source), str(destination), "", "2", "4", "y"]

        result = self.run_script("-Wizard", stdin="\n".join(answers) + "\n")

        self.assert_ok(result)
        self.assertNotIn("Как определять даты?", result.stdout_text)
        self.assertIn("Для выбранной раскладки даты не требуются", result.stdout_text)
        self.assertTrue((destination / "JPG" / "photo.jpg").is_file())
        self.assertTrue((destination / "IMAGE" / "image.png").is_file())
        self.assertTrue((source / "clip.mp4").is_file())
        self.assertEqual(set(snapshot(source)), {"clip.mp4"})

    def test_rejects_destination_inside_source_and_missing_source(self) -> None:
        source, _ = build_case(self.temp, with_destination=False)
        before = snapshot(source)
        inside = self.run_script(
            "-Source", source, "-Destination", str(source / "sorted")
        )
        self.assertEqual(inside.returncode, 1)
        self.assertIn("вне исходной папки", inside.stdout_text)
        self.assertEqual(snapshot(source), before)

        parent = self.run_script(
            "-Source", source, "-Destination", str(source.parent)
        )
        self.assertEqual(parent.returncode, 1)
        self.assertIn("не должна совпадать с исходной папкой или быть её родителем", parent.stdout_text)
        self.assertEqual(snapshot(source), before)

        missing = self.run_script(
            "-Source", str(self.temp / "nope"), "-Destination", str(self.temp / "out")
        )
        self.assertEqual(missing.returncode, 1)
        self.assertIn("Исходная папка не найдена", missing.stdout_text)

    def test_unicode_paths_are_supported(self) -> None:
        source = self.temp / "Исходная папка"
        destination = self.temp / "Результат"
        source.mkdir()
        write_photo(
            source / "обычное имя.jpg",
            plain_jpeg((25, 50, 75)),
            "2010-02-03 04:05:06",
        )
        write_photo(
            source / "second.JPG",
            plain_jpeg((75, 50, 25)),
            "2010-02-03 04:05:06",
        )
        report = self.temp / "unicode-report.csv"
        result = self.run_script(
            "-Source", source,
            "-Destination", destination,
            "-Mode", "Copy",
            "-Apply",
            "-ReportPath", report,
        )
        self.assert_ok(result)
        self.assertRegex(result.stdout_text, r"Найдено файлов:\s+2 \(JPG: 2, RAW/TIFF: 0\)")
        self.assertIn("Дата по времени файла:     2", result.stdout_text)
        self.assertTrue((destination / "2010" / "02" / "03" / "обычное имя.jpg").is_file())
        self.assertTrue((destination / "2010" / "02" / "03" / "second.JPG").is_file())
        rows = read_report(report)
        self.assertEqual({row["Источник даты"] for row in rows}, {"Время изменения файла"})

    def test_fast_mode_skips_exif(self) -> None:
        source = self.temp / "found.001"
        destination = self.temp / "Photo after Restore"
        source.mkdir()
        write_photo(
            source / "exif_without_date_in_name.jpg",
            jpeg_with_exif(original="2023:05:06 07:08:09", color=(12, 34, 56)),
            "2010-02-03 04:05:06",
        )
        write_photo(
            source / "IMG_20210908_101112.jpg",
            plain_jpeg((65, 43, 21)),
            "2010-02-03 04:05:06",
        )

        result = self.run_script(
            "-Source", source,
            "-Destination", destination,
            "-Fast",
            "-Apply",
        )

        self.assert_ok(result)
        self.assertIn("БЫСТРО", result.stdout_text)
        self.assertIn("Дата из EXIF:              0", result.stdout_text)
        self.assertIn("Дата из имени файла:       1", result.stdout_text)
        self.assertIn("Дата по времени файла:     1", result.stdout_text)
        self.assertTrue(
            (destination / "2010" / "02" / "03" / "exif_without_date_in_name.jpg").is_file()
        )
        self.assertTrue(
            (destination / "2021" / "09" / "08" / "IMG_20210908_101112.jpg").is_file()
        )
        self.assertFalse((destination / "2023").exists())

    def test_many_files_are_moved_streaming(self) -> None:
        source = self.temp / "found.001"
        destination = self.temp / "Photo after Restore"
        source.mkdir()
        template = jpeg_with_exif(original="2016:12:11 10:00:00", color=(11, 22, 33))
        count = 1200
        for index in range(count):
            (source / ("IMG_{0:00000}.jpg".format(index))).write_bytes(template)

        result = self.run_script(
            "-Source", source,
            "-Destination", destination,
            "-Apply",
        )

        self.assert_ok(result)
        self.assertRegex(
            result.stdout_text,
            rf"Найдено файлов:\s+{count} \(JPG: {count}, RAW/TIFF: 0\)",
        )
        self.assertIn(f"Успешно обработано:        {count}", result.stdout_text)
        self.assertIn("Ошибок при обработке:      0", result.stdout_text)
        self.assertEqual(list(source.iterdir()), [])
        photos = [
            path for path in destination.rglob("*")
            if path.is_file() and not path.name.startswith("photo-sort-report-")
        ]
        self.assertEqual(len(photos), count)
        self.assertEqual(len(list((destination / "2016" / "12" / "11").glob("*.jpg"))), count)


if __name__ == "__main__":
    unittest.main(verbosity=2)
