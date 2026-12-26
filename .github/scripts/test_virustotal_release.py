import hashlib
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from virustotal_release import API_URL, VirusTotal, scan_release


class VirusTotalReleaseTests(unittest.TestCase):
    def test_release_notes_include_both_files_after_their_analyses_finish(self):
        client = Mock()
        client.upload.side_effect = ["installer-id", "portable-id"]
        client.completed_stats.side_effect = [
            None,
            {"malicious": 1, "undetected": 60},
            {"malicious": 0, "undetected": 70},
        ]
        with tempfile.TemporaryDirectory() as temp_dir:
            installer = Path(temp_dir, "FluxRoute-v1.7.2-installer.exe")
            portable = Path(temp_dir, "FluxRoute-v1.7.2-portable.zip")
            installer.write_bytes(b"installer")
            portable.write_bytes(b"portable")
            notes = scan_release(client, [installer, portable])

        installer_hash = hashlib.sha256(b"installer").hexdigest()
        portable_hash = hashlib.sha256(b"portable").hexdigest()
        self.assertIn(f"https://www.virustotal.com/gui/file/{installer_hash}", notes)
        self.assertIn(f"https://www.virustotal.com/gui/file/{portable_hash}", notes)
        self.assertIn("Вредоносные (`malicious`) | 0", notes)
        self.assertIn("Вредоносные (`malicious`) | 1", notes)
        self.assertEqual(client.completed_stats.call_count, 3)

    def test_large_file_uses_upload_url_with_unchanged_file_bytes(self):
        client = VirusTotal("test-key")
        upload_url = "https://upload.example.com/_ah/upload/test"

        def request(url, *, data=None, headers=None):
            if url == f"{API_URL}/files/upload_url":
                return {"data": upload_url.replace("https:", "http:", 1)}
            self.assertEqual(url, upload_url)
            body = list(data)
            self.assertEqual(body[1:-1], [b"archive contents"])
            self.assertEqual(int(headers["Content-Length"]), sum(map(len, body)))
            return {"data": {"id": "test-analysis"}}

        with tempfile.TemporaryDirectory() as temp_dir:
            archive = Path(temp_dir, "FluxRoute-portable.zip")
            archive.write_bytes(b"archive contents")
            with patch("virustotal_release.LARGE_FILE_THRESHOLD", 1), patch.object(
                client, "request", side_effect=request
            ) as mocked_request:
                self.assertEqual(client.upload(archive), "test-analysis")
                self.assertEqual(mocked_request.call_count, 2)

    def test_large_file_rejects_an_upload_address_with_embedded_credentials(self):
        client = VirusTotal("test-key")
        with tempfile.TemporaryDirectory() as temp_dir:
            archive = Path(temp_dir, "FluxRoute-portable.zip")
            archive.write_bytes(b"archive contents")
            with patch("virustotal_release.LARGE_FILE_THRESHOLD", 1), patch.object(
                client, "request", return_value={"data": "https://user@upload.example.com/test"}
            ) as mocked_request:
                with self.assertRaisesRegex(RuntimeError, "unexpected upload address"):
                    client.upload(archive)
                self.assertEqual(mocked_request.call_count, 1)

    def test_rejects_a_completed_analysis_with_a_different_hash(self):
        client = VirusTotal("test-key")
        with patch.object(client, "request", return_value={
            "data": {"attributes": {"status": "completed", "stats": {"malicious": 0}}},
            "meta": {"file_info": {"sha256": "a" * 64}},
        }):
            with self.assertRaisesRegex(RuntimeError, "SHA-256"):
                client.completed_stats("test-id", "b" * 64)


if __name__ == "__main__":
    unittest.main()
