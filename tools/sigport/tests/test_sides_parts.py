# SPDX-License-Identifier: MIT
"""sides.py parts: the list of a release's .d files has the same bytes whichever system wrote it."""
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import sides  # noqa: E402

REAL_WRITE = Path.write_text


def windows_write(self, data, encoding=None, errors=None, newline=None):
    """Path.write_text as Windows does it: text written without a line ending of its own gets \\r\\n."""
    return REAL_WRITE(self, data, encoding=encoding, errors=errors, newline="\r\n" if newline is None else newline)


class PartsList(unittest.TestCase):
    def test_the_list_has_unix_line_ends_on_windows_too(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp) / "server.d"
            folder.mkdir()
            for name in ("b.json", "a.json", "notes.txt"):
                (folder / name).write_bytes(b"{}\n")
            here = sides.write_parts(folder).read_bytes()
            with mock.patch.object(Path, "write_text", windows_write):
                there = sides.write_parts(folder).read_bytes()
            self.assertEqual(there, here)
            self.assertNotIn(b"\r", there)
            self.assertTrue(there.endswith(b"}\n"))
            self.assertEqual(json.loads(there), {"format": 1, "side": "server", "files": ["a.json", "b.json"]})


if __name__ == "__main__":
    unittest.main()
