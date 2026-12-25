#!/usr/bin/env python3
"""Собирает текст GitHub Release из финализированного журнала версии."""

from __future__ import annotations

import argparse
import re
import sys
from datetime import datetime
from pathlib import Path
from typing import Sequence


DATE_FORMAT = "%d.%m.%Y"
DATE_PATTERN = r"\d{2}\.\d{2}\.\d{4}"
GPG_FINGERPRINT = "4001 5491 B3A6 3D77 7855 FEC0 8DA8 2B54 BDED 31AE"

_VERSION_RE = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+$")
_DATE_RE = re.compile(rf"^{DATE_PATTERN}$")
_HEADER_RE = re.compile(
    rf"^# FluxRoute (?P<version>[0-9]+\.[0-9]+\.[0-9]+) — (?P<date>{DATE_PATTERN})$"
)
_NAVIGATION_PREFIX = "[Все версии](CHANGELOG.md)"


class ReleaseNotesError(ValueError):
    """Журнал нельзя использовать для публикации релиза."""


def _validate_date(value: str, description: str) -> None:
    if not _DATE_RE.fullmatch(value):
        raise ReleaseNotesError(
            f"{description}: ожидается дата в формате ДД.ММ.ГГГГ, получено {value!r}."
        )
    try:
        parsed = datetime.strptime(value, DATE_FORMAT)
    except ValueError as exc:
        raise ReleaseNotesError(f"{description}: некорректная дата {value!r}.") from exc
    if parsed.strftime(DATE_FORMAT) != value:
        raise ReleaseNotesError(f"{description}: некорректная дата {value!r}.")


def build_release_notes(
    changelog_dir: Path, version: str, tag: str, release_date: str
) -> str:
    """Проверяет changelog/<version>.md и возвращает готовые release notes."""
    if not _VERSION_RE.fullmatch(version):
        raise ReleaseNotesError(f"Некорректная версия релиза {version!r}.")
    if tag != f"v{version}":
        raise ReleaseNotesError(
            f"Тег {tag!r} не соответствует версии {version!r}: ожидается v{version}."
        )
    _validate_date(release_date, "Фактическая дата публикации")

    source = Path(changelog_dir) / f"{version}.md"
    if not source.is_file():
        raise ReleaseNotesError(
            f"Нет журнала версии {version}: ожидается файл {source} в тегированном коммите."
        )

    text = source.read_text(encoding="utf-8-sig")
    if "в разработке" in text.casefold():
        raise ReleaseNotesError(
            f"Журнал {source} ещё не финализирован: уберите «в разработке» и укажите "
            "дату выпуска до постановки тега."
        )

    lines = text.replace("\r\n", "\n").replace("\r", "\n").split("\n")
    if not lines or not lines[0].strip():
        raise ReleaseNotesError(f"Журнал {source} пуст: нет заголовка версии.")

    header = lines[0].rstrip()
    match = _HEADER_RE.fullmatch(header)
    if match is None:
        raise ReleaseNotesError(
            f"Журнал {source} должен начинаться с финализированного заголовка "
            f"«# FluxRoute {version} — ДД.ММ.ГГГГ»."
        )
    if match["version"] != version:
        raise ReleaseNotesError(
            f"Заголовок {source} относится к версии {match['version']}, "
            f"а собирается релиз {version}."
        )
    _validate_date(match["date"], f"Дата выпуска в заголовке {source}")

    # Первая непустая строка после H1 — служебная навигация по репозиторию.
    # В GitHub Release она не нужна; сам текст журнала сохраняем без переписывания.
    body_start = 1
    while body_start < len(lines) and not lines[body_start].strip():
        body_start += 1
    if body_start < len(lines) and lines[body_start].lstrip().startswith(
        _NAVIGATION_PREFIX
    ):
        body_start += 1
    while body_start < len(lines) and not lines[body_start].strip():
        body_start += 1

    body_lines = lines[body_start:]
    while body_lines and not body_lines[-1].strip():
        body_lines.pop()
    if not body_lines or not any(line.startswith("## ") for line in body_lines):
        raise ReleaseNotesError(
            f"Журнал {source} пуст: после заголовка нет разделов изменений."
        )
    body = "\n".join(body_lines)

    notes = [
        f"## FluxRoute {version} — {release_date}",
        "",
        body,
        "",
        "---",
        "",
        "## 📦 Артефакты и проверка",
        "",
        f"Официальный релиз FluxRoute {version}. Артефакты собраны из подписанного "
        "Git-тега и опубликованы как immutable release.",
        "",
        f"**Файлы:** `FluxRoute-{tag}-portable.zip`, `FluxRoute-{tag}-installer.exe`, "
        "`SHA256SUMS.txt`, `SHA256SUMS.txt.asc`, `GPG-by-klondike0x.asc`.",
        "",
        "**Проверка:**",
        "",
        "```sh",
        "gpg --verify SHA256SUMS.txt.asc SHA256SUMS.txt",
        "sha256sum -c SHA256SUMS.txt",
        f"gh release verify {tag}",
        "```",
        "",
        f"**GPG fingerprint:** `{GPG_FINGERPRINT}`.",
        "",
        "GitHub Actions provenance attestation опубликована для Installer, "
        "Portable и SHA256SUMS.txt.",
        "",
    ]
    return "\n".join(notes)


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Проверяет журнал версии и готовит заметки для GitHub Release."
    )
    parser.add_argument("--version", required=True, help="Версия из csproj, например 1.7.2.")
    parser.add_argument("--tag", required=True, help="Релизный тег, например v1.7.2.")
    parser.add_argument(
        "--release-date",
        required=True,
        help="Фактическая дата публикации в формате ДД.ММ.ГГГГ.",
    )
    parser.add_argument(
        "--changelog-dir",
        type=Path,
        default=Path("changelog"),
        help="Каталог с журналами версий (по умолчанию changelog).",
    )
    parser.add_argument(
        "--output",
        type=Path,
        help="Куда записать RELEASE_NOTES.md; без параметра текст выводится в stdout.",
    )
    args = parser.parse_args(argv)

    try:
        notes = build_release_notes(
            args.changelog_dir, args.version, args.tag, args.release_date
        )
    except ReleaseNotesError as exc:
        print(f"Ошибка подготовки release notes: {exc}", file=sys.stderr)
        return 1

    if args.output is None:
        sys.stdout.write(notes)
    else:
        args.output.write_text(notes, encoding="utf-8", newline="\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
