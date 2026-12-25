#!/usr/bin/env python3
"""Тесты генератора release notes без сети и обращения к GitHub."""

from __future__ import annotations

import unittest
from pathlib import Path
from unittest.mock import patch

from release_notes import ReleaseNotesError, build_release_notes


VERSION = "1.7.2"
TAG = "v1.7.2"
FINALIZED_HEADER = "# FluxRoute v1.7.2 — 25.12.2026"
NAVIGATION = (
    "[Все версии](CHANGELOG.md) · "
    "[PR #107](https://github.com/klondike0x/FluxRoute/pull/107)"
)
BODY = """## 🛡 Стабильность защиты

- **Перезапуск ждёт остановки старого движка.** Новый профиль не стартует раньше времени.

## 🔐 Запуск и автозапуск

- **Один экземпляр.** Повторный запуск активирует уже открытое окно.
"""


class ReleaseNotesTests(unittest.TestCase):
    def setUp(self) -> None:
        self.journal_text: str | None = None

    def store_journal(self, text: str) -> None:
        self.journal_text = text

    def write_finalized(self, header: str = FINALIZED_HEADER) -> None:
        self.store_journal(f"{header}\n\n{NAVIGATION}\n\n{BODY}")

    def build(self, release_date: str = "26.12.2026") -> str:
        if self.journal_text is None:
            return build_release_notes(Path("missing"), VERSION, TAG, release_date)
        with (
            patch.object(Path, "is_file", return_value=True),
            patch.object(Path, "read_text", return_value=self.journal_text),
        ):
            return build_release_notes(Path("changelog"), VERSION, TAG, release_date)

    def test_embeds_finalized_journal_with_actual_date_and_verification_footer(self) -> None:
        self.write_finalized()

        notes = self.build()

        self.assertTrue(notes.startswith("## FluxRoute v1.7.2 — 26.12.2026\n\n"))
        self.assertIn(BODY.rstrip(), notes)
        self.assertNotIn(NAVIGATION, notes)
        self.assertNotIn("в разработке", notes.casefold())
        self.assertIn("Официальный релиз FluxRoute v1.7.2.", notes)
        self.assertIn("## 📦 Артефакты и проверка", notes)
        self.assertIn("`FluxRoute-v1.7.2-portable.zip`", notes)
        self.assertIn("`FluxRoute-v1.7.2-installer.exe`", notes)
        self.assertIn("gpg --verify SHA256SUMS.txt.asc SHA256SUMS.txt", notes)
        self.assertIn("sha256sum -c SHA256SUMS.txt", notes)
        self.assertIn("gh release verify v1.7.2", notes)
        self.assertIn("4001 5491 B3A6 3D77 7855 FEC0 8DA8 2B54 BDED 31AE", notes)
        self.assertTrue(notes.endswith("Portable и SHA256SUMS.txt.\n"))

    def test_accepts_windows_line_endings_and_journal_without_navigation(self) -> None:
        self.store_journal(f"{FINALIZED_HEADER}\r\n\r\n{BODY}".replace("\n", "\r\n"))

        notes = self.build()

        self.assertIn(BODY.rstrip(), notes)
        self.assertNotIn("\r", notes)

    def test_rejects_journal_still_in_development(self) -> None:
        self.write_finalized("# FluxRoute v1.7.2 — в разработке")

        with self.assertRaisesRegex(ReleaseNotesError, "ещё не финализирован"):
            self.build()

    def test_rejects_in_development_marker_anywhere_in_journal(self) -> None:
        self.store_journal(
            f"{FINALIZED_HEADER}\n\n{NAVIGATION}\n\n{BODY}\nРаздел ещё В разработке.\n"
        )

        with self.assertRaisesRegex(ReleaseNotesError, "ещё не финализирован"):
            self.build()

    def test_rejects_missing_journal(self) -> None:
        with self.assertRaisesRegex(ReleaseNotesError, "Нет журнала версии 1.7.2"):
            self.build()

    def test_rejects_missing_sections(self) -> None:
        self.store_journal(f"{FINALIZED_HEADER}\n\n{NAVIGATION}\n\n")

        with self.assertRaisesRegex(ReleaseNotesError, "нет разделов изменений"):
            self.build()

    def test_rejects_version_mismatch_in_header(self) -> None:
        self.write_finalized("# FluxRoute v1.7.1 — 25.12.2026")

        with self.assertRaisesRegex(ReleaseNotesError, "относится к версии 1.7.1"):
            self.build()

    def test_rejects_tag_mismatch(self) -> None:
        with self.assertRaisesRegex(ReleaseNotesError, "не соответствует версии"):
            build_release_notes(Path("changelog"), VERSION, "v1.7.3", "26.12.2026")

    def test_rejects_invalid_source_or_release_date(self) -> None:
        cases = [
            ("# FluxRoute v1.7.2 — 31.02.2026", "26.12.2026", "некорректная дата"),
            ("# FluxRoute v1.7.2 — 25.12.26", "26.12.2026", "финализированного заголовка"),
            ("# FluxRoute 1.7.2 — 25.12.2026", "26.12.2026", "финализированного заголовка"),
            (FINALIZED_HEADER, "2026-12-26", "ожидается дата в формате"),
        ]
        for header, release_date, expected in cases:
            with self.subTest(header=header, release_date=release_date):
                self.write_finalized(header)
                with self.assertRaisesRegex(ReleaseNotesError, expected):
                    self.build(release_date)

    def test_rejects_non_semver_version(self) -> None:
        with self.assertRaisesRegex(ReleaseNotesError, "Некорректная версия"):
            build_release_notes(Path("changelog"), "1.7", "v1.7", "26.12.2026")


if __name__ == "__main__":
    unittest.main(verbosity=2)
