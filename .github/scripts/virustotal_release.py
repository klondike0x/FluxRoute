#!/usr/bin/env python3
"""Scan the exact release files and write their VirusTotal reports as Markdown."""

import argparse
import hashlib
import json
import os
import re
import sys
import time
import uuid
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlsplit
from urllib.request import Request, urlopen


API_URL = "https://www.virustotal.com/api/v3"
REQUEST_INTERVAL = 17
SCAN_TIMEOUT = 15 * 60
LARGE_FILE_THRESHOLD = 32_000_000
CATEGORY_LABELS = {
    "malicious": "Вредоносные",
    "suspicious": "Подозрительные",
    "undetected": "Без срабатываний",
    "harmless": "Безопасные",
    "timeout": "Тайм-аут",
    "confirmed-timeout": "Подтверждённый тайм-аут",
    "failure": "Ошибка проверки",
    "type-unsupported": "Формат не поддержан",
}


class VirusTotal:
    def __init__(self, api_key):
        self.api_key = api_key
        self.next_request = time.monotonic()
        self.deadline = self.next_request + SCAN_TIMEOUT

    def request(self, url, *, data=None, headers=None):
        while True:
            now = time.monotonic()
            if max(now, self.next_request) >= self.deadline:
                raise RuntimeError("VirusTotal did not finish within the release scan timeout.")
            time.sleep(max(0, self.next_request - now))
            self.next_request = time.monotonic() + REQUEST_INTERVAL
            request = Request(url, data=data, headers=headers or {})
            request.add_unredirected_header("x-apikey", self.api_key)
            try:
                timeout = min(180, self.deadline - time.monotonic())
                if timeout <= 0:
                    raise RuntimeError("VirusTotal scan timed out.")
                with urlopen(request, timeout=timeout) as response:
                    return json.load(response)
            except HTTPError as error:
                if error.code == 429 and data is None:
                    delay = error.headers.get("Retry-After", "")
                    self.next_request = time.monotonic() + max(60, int(delay) if delay.isdigit() else 60)
                    continue
                raise RuntimeError(f"VirusTotal request failed (HTTP {error.code}).") from None
            except (URLError, TimeoutError):
                raise RuntimeError("VirusTotal request could not be completed.") from None

    def upload(self, path):
        size = path.stat().st_size
        url = f"{API_URL}/files"
        if size >= LARGE_FILE_THRESHOLD:
            url = self.request(f"{API_URL}/files/upload_url")["data"]
            address = urlsplit(url)
            # The authenticated VirusTotal API supplies a one-use endpoint,
            # which can be hosted separately from the API.
            if (address.scheme not in {"http", "https"} or not address.hostname
                    or address.username is not None or address.password is not None
                    or address.port not in {None, 443}):
                raise RuntimeError("VirusTotal returned an unexpected upload address.")
            url = address._replace(scheme="https").geturl()

        boundary = uuid.uuid4().hex
        prefix = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="{path.name}"\r\n'
            "Content-Type: application/octet-stream\r\n\r\n"
        ).encode("ascii")
        suffix = f"\r\n--{boundary}--\r\n".encode("ascii")

        def file_body():
            yield prefix
            with path.open("rb") as stream:
                while chunk := stream.read(1024 * 1024):
                    yield chunk
            yield suffix

        headers = {
            "Content-Type": f"multipart/form-data; boundary={boundary}",
            "Content-Length": str(len(prefix) + size + len(suffix)),
        }
        return self.request(url, data=file_body(), headers=headers)["data"]["id"]

    def completed_stats(self, analysis_id, sha256):
        analysis = self.request(f"{API_URL}/analyses/{quote(analysis_id, safe='')}")
        attributes = analysis["data"]["attributes"]
        if attributes["status"] in {"queued", "in-progress"}:
            return None
        if attributes["status"] != "completed" or not attributes["stats"]:
            raise RuntimeError("VirusTotal returned an incomplete report.")
        analyzed_hash = analysis.get("meta", {}).get("file_info", {}).get("sha256")
        if analyzed_hash and analyzed_hash != sha256:
            raise RuntimeError("VirusTotal report SHA-256 does not match the release file.")
        stats = attributes["stats"]
        if any(type(value) is not int or value < 0 for value in stats.values()):
            raise RuntimeError("VirusTotal returned invalid report counts.")
        return stats


def scan_release(client, paths):
    reports = []
    pending = []
    for path in paths:
        if not re.fullmatch(r"[A-Za-z0-9._-]+\.(?:exe|zip)", path.name):
            raise ValueError(f"Unexpected release filename: {path.name}")
        with path.open("rb") as stream:
            sha256 = hashlib.file_digest(stream, "sha256").hexdigest()
        print(f"Submitting {path.name} to VirusTotal (SHA-256 {sha256})", file=sys.stderr)
        pending.append((path.name, sha256, client.upload(path)))

    while pending:
        name, sha256, analysis_id = pending.pop(0)
        stats = client.completed_stats(analysis_id, sha256)
        if stats is None:
            pending.append((name, sha256, analysis_id))
        else:
            reports.append((name, sha256, stats))

    lines = ["", "## Проверка VirusTotal", ""]
    for name, sha256, stats in sorted(reports):
        lines.extend([
            f"### `{name}`", "",
            f"SHA-256: `{sha256}`", "",
            f"[Открыть отчёт VirusTotal](https://www.virustotal.com/gui/file/{sha256})", "",
            "| Результат | Количество |", "| --- | ---: |",
        ])
        for category, label in CATEGORY_LABELS.items():
            if category in stats:
                lines.append(f"| {label} (`{category}`) | {stats[category]} |")
        lines.append("")
    lines.append("Сопоставляйте отчёт с SHA-256 скачанного файла. Результаты отражают оценки отдельных антивирусов.")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("files", nargs="+", type=Path)
    args = parser.parse_args()
    api_key = os.environ.get("VT_API_KEY")
    if not api_key:
        parser.exit(1, "VT_API_KEY is missing from the release environment.\n")
    try:
        print(scan_release(VirusTotal(api_key), args.files))
    except (RuntimeError, ValueError, OSError, KeyError, TypeError) as error:
        parser.exit(1, f"VirusTotal release scan failed: {error}\n")


if __name__ == "__main__":
    main()
