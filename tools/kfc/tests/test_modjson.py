# SPDX-License-Identifier: MIT
"""A mod's hand-written JSON (kfc/modjson.py), which the sound, animation and model cooks share. No game files.

    python3 -m unittest discover -s tools/kfc/tests -p 'test_modjson.py' -v
"""
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from kfc import modjson as J  # noqa: E402


class ModJson(unittest.TestCase):
    def test_plain_text_skips_rewriting(self):
        for text in ('{"name": "a/b", "value": [1, 2]}', '["a", "b", "c"]'):
            self.assertIs(J._plain(text), text)
        self.assertEqual(J.loads(b"[1,2, \t\r\n]", finite=True), [1, 2])

    def test_what_the_game_reads(self):
        for text, value in (
            ('{"a": 1, // one, ] }\n "b": [1, 2, ], /* , } */ }', {"a": 1, "b": [1, 2]}),
            ('{"a": "x,] }", "b": "c // d", "e": "/* f */", "g": "\\",}"}', {"a": "x,] }", "b": "c // d", "e": "/* f */", "g": '",}'}),
            ('{"a": 1 , /* a comment between */ // and another\n }', {"a": 1}),
            ('{"a": 1, "b": 2, "a": 3}', {"a": 3, "b": 2}),
            ('[1/**/,2]// the end', [1, 2]),
            ('[[1,],]', [[1]]),
            ('{"u": "http://example.com/*x*/", "a": [1, ], }', {"u": "http://example.com/*x*/", "a": [1]}),
        ):
            with self.subTest(text=text):
                self.assertEqual(J.loads(text), value)

    def test_what_the_game_refuses(self):
        for text in ('{"a": 1} /* open', '{"a": 1,, }', '{"a" 1}', "{'a': 1}", '{"a": 1}}', "", '{"a": 1/* */2}'):
            with self.subTest(text=text), self.assertRaises(ValueError):
                J.loads(text)
        for text in ('{"a": NaN}', '{"a": -Infinity}', '{"a": 1e400}', '{"a": 1' + "0" * 320 + "}"):
            with self.subTest(text=text), self.assertRaises(ValueError):
                J.loads(text, finite=True)
            self.assertIn("a", J.loads(text))

    def test_a_file_is_utf8_with_or_without_a_mark(self):
        with tempfile.TemporaryDirectory() as t:
            f = Path(t) / "a.json"
            for mark in (b"", b"\xef\xbb\xbf"):
                f.write_bytes(mark + '{"name": "Glöckchen"}'.encode())
                self.assertEqual(J.read(f), {"name": "Glöckchen"})
            # A file saved in a Windows code page: Kiln.Blocks takes it all, the game's start unless the byte stands in a comment.
            f.write_bytes(b'// f\xfcr das Haus\n{"name": 1 /* \xe4 */ }')
            self.assertEqual((J.read(f), J.read(f, finite=True)), ({"name": 1}, {"name": 1}))
            f.write_bytes(b'{\n"name": "Gl\xf6ckchen"}')
            self.assertEqual(J.read(f), {"name": "Gl\ufffdckchen"})
            with self.assertRaisesRegex(ValueError, r"0xf6 is not UTF-8 \(line 2\)"):
                J.read(f, finite=True)
            # .NET has one U+FFFD for a sequence that was cut off, not one for each of its bytes: two names must not differ between the readers
            f.write_bytes(b'{"\xe5\xb8": "\xf0\x9f\x94 \xed\xa0\x80 \xc3"}')
            self.assertEqual(J.read(f), {"\ufffd": "\ufffd \ufffd\ufffd\ufffd \ufffd"})

    def test_the_files_of_a_folder(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            # Distinct names even on a case-insensitive drive. Ordinal Z still precedes a.
            for name in ("b.json", "Z.JsOn", "a.json", "\ue000.json", "\U00010000.json", "a.json.bak", "notes.txt"):
                (d / name).write_text("{}")
            (d / "folder.json").mkdir()
            self.assertEqual([f.name for f in J.files(d, [d / "aa.json"])], ["Z.JsOn", "a.json", "aa.json", "b.json", "\U00010000.json", "\ue000.json"])
            self.assertEqual(J.files(d / "none"), [])


if __name__ == "__main__":
    unittest.main()
