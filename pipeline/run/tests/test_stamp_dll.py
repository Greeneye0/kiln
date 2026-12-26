# SPDX-License-Identifier: MIT
"""stamp-dll.py: the stamp goes into its one place and nowhere else, and one that does not fit stops the build."""
import os
import subprocess
import sys
import tempfile
import unittest

TOOL = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "stamp-dll.py")
PLACE = "0.0.0-place." + "0" * 20


class Stamp(unittest.TestCase):
    def stamp(self, data, text, place=PLACE):
        with tempfile.TemporaryDirectory() as tmp:
            with open(f"{tmp}/in", "wb") as f:
                f.write(data)
            r = subprocess.run([sys.executable, TOOL, f"{tmp}/in", f"{tmp}/out", place, text], capture_output=True, text=True)
            if r.returncode:
                self.assertFalse(os.path.exists(f"{tmp}/out"))
                return r.stderr
            with open(f"{tmp}/out", "rb") as f:
                return f.read()

    def test_in_its_place(self):
        place = PLACE.encode()
        for text in ("1.2.3+20260102.abcdef0", "x" * len(PLACE)):
            with self.subTest(text):
                self.assertEqual(b"MZ before" + text.encode() + bytes(len(PLACE) - len(text)) + b"\0behind", self.stamp(b"MZ before" + place + b"\0behind", text))

    def test_refused(self):
        place = PLACE.encode()
        for data, text, said in ((b"MZ", "1", "0 places"), (place + b"\0" + place + b"\0", "1", "2 places"), (place + b"more\0", "1", "0 places"),
                                 (place + b"\0", "x" * (len(PLACE) + 1), "1 to 32 characters"), (place + b"\0", "", "1 to 32 characters")):
            with self.subTest(said):
                self.assertIn(said, self.stamp(data, text))


if __name__ == "__main__":
    unittest.main()
