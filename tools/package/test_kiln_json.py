"""tools/package/kiln_json.py: python3 -I -m unittest discover -s tools/package -p 'test_kiln_json.py'"""
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import kiln_json  # noqa: E402

COMMENTED = """{
  // a lab: bots and the lab-only mods
  "clr": true,
  "policy": "any", /* until the next test round */
  "log_level": "info",
}
"""


class KilnJsonTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.path = os.path.join(self.dir.name, "kiln.json")

    def tearDown(self):
        self.dir.cleanup()

    def write(self, text):
        with open(self.path, "w", encoding="utf-8") as f:
            f.write(text)

    def test_no_file_runs_with_ask_or_the_policy_given(self):
        self.assertEqual("ask", kiln_json.effective_policy(self.path, ""))
        self.assertEqual("any", kiln_json.effective_policy(self.path, "any"))

    def test_the_server_section_wins_over_the_top_level(self):
        self.write('{"policy": "any", "server": {"policy": "verified-only"}}')
        self.assertEqual("verified-only", kiln_json.effective_policy(self.path, ""))

    def test_verified_only_at_the_top_level_counts_as_ask(self):
        self.write('{"policy": "verified-only"}')
        self.assertEqual("ask", kiln_json.effective_policy(self.path, ""))

    def test_a_file_that_is_not_json_is_unreadable(self):
        self.write('{"policy": "any"')
        self.assertEqual("unreadable", kiln_json.effective_policy(self.path, ""))

    # Kiln reads kiln.json with // and /* */ comments and trailing commas (native/core config.cpp, common.h), so a lab's
    # commented kiln.json is a lab: its bots and lab-only mods stay.
    def test_a_commented_kiln_json_is_read_as_kiln_reads_it(self):
        self.write(COMMENTED)
        self.assertEqual("any", kiln_json.effective_policy(self.path, ""))

    def test_a_comment_like_text_inside_a_string_stays_text(self):
        self.write('{"motd": "see https://example.org/a,}", "policy": "any"}')
        self.assertEqual("any", kiln_json.effective_policy(self.path, ""))

    def test_setting_the_policy_of_a_commented_kiln_json_keeps_the_other_settings(self):
        self.write(COMMENTED)
        kiln_json.set_key(self.path, "policy", "ask")
        with open(self.path, encoding="utf-8") as f:
            cfg = json.load(f)
        self.assertEqual({"clr": True, "policy": "ask", "log_level": "info"}, cfg)

    def test_setting_cooked_of_a_commented_kiln_json_keeps_the_other_settings(self):
        self.write(COMMENTED)
        kiln_json.set_key(self.path, "cooked", "local")
        with open(self.path, encoding="utf-8") as f:
            cfg = json.load(f)
        self.assertEqual("local", cfg["cooked"])
        self.assertEqual("any", cfg["policy"])

    def test_verified_only_goes_into_the_server_section(self):
        self.write('{"policy": "ask"}')
        kiln_json.set_key(self.path, "policy", "verified-only")
        with open(self.path, encoding="utf-8") as f:
            cfg = json.load(f)
        self.assertEqual({"policy": "ask", "server": {"policy": "verified-only"}}, cfg)

    def test_an_unreadable_file_is_not_overwritten(self):
        self.write('{"policy": "any"')
        with self.assertRaises(SystemExit):
            kiln_json.set_key(self.path, "cooked", "local")
        with open(self.path, encoding="utf-8") as f:
            self.assertEqual('{"policy": "any"', f.read())


if __name__ == "__main__":
    unittest.main()
