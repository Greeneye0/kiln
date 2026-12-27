# SPDX-License-Identifier: MIT
"""embeds.py: an entry that forgot a file its code embeds or names is found, and nothing else is."""
import os
import tempfile
import unittest
from unittest import mock

import embeds

ENTRY = '''schema = 1

[check.lib]
run      = "pipeline/run/lib.sh"
src      = ["Cargo.toml", "crates/**"{more}]
{cargo}
tier     = "full"
class    = "pure"
owner    = "x"
protects = "x"
why      = "x"
'''
TEXT = 'const A: &str = include_str!("../../../data/a.txt");\n'


class Embeds(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.at = folder.name
        self.put("pipeline/run/lib.sh", "#!/bin/sh\n", 0o755)
        self.put("pipeline/steps.toml", "schema = 1\n")
        self.put("Cargo.toml", "")
        self.put("crates/lib/Cargo.toml", "")
        self.put("data/a.txt", "a")
        self.put("data/b.txt", "b")
        self.entry()
        patch = mock.patch.object(embeds, "EXCEPT", {})
        patch.start()
        self.addCleanup(patch.stop)

    def put(self, path, text, mode=0o644):
        file = os.path.join(self.at, path)
        os.makedirs(os.path.dirname(file), exist_ok=True)
        with open(file, "w", encoding="utf-8") as f:
            f.write(text)
        os.chmod(file, mode)

    def entry(self, more="", cargo='needs = ["cargo"]'):
        self.put("pipeline/checks/x.toml", ENTRY.format(more=more, cargo=cargo))

    def found(self):
        return [text for _, text in embeds.findings(self.at)[0]]

    def test_a_forgotten_file_is_found_with_its_place(self):
        self.put("crates/lib/src/lib.rs", "// first\n" + TEXT)
        self.assertEqual(["[lib] does not name data/a.txt in its src: crates/lib/src/lib.rs:2 is compiled with it"], self.found())
        self.entry(', "data/a.txt"')
        self.assertEqual([], self.found())

    def test_every_way_to_write_it(self):
        for text in ('include_bytes!("../../../data/a.txt")', 'include_str!(\n    "../../../data/a.txt")',
                     'include_str!(concat!(env!("CARGO_MANIFEST_DIR"), "/../../data/a.txt"))'):
            self.put("crates/lib/src/deep/x.rs" if text.count("concat") else "crates/lib/src/lib.rs", f"const A: &[u8] = {text};\n")
            self.assertEqual(1, len(self.found()), text)
            self.put("crates/lib/src/lib.rs", "")

    def test_what_is_no_finding(self):
        self.put("crates/lib/src/lib.rs", "// " + TEXT)
        self.assertEqual([], self.found(), "a comment")
        self.put("crates/lib/src/lib.rs", 'const A: &str = include_str!("../../../data/made.txt");\n')
        self.assertEqual([], self.found(), "a file that a build makes")
        self.put("crates/lib/src/lib.rs", TEXT)
        self.entry(cargo="")
        self.assertEqual([], self.found(), "an entry that only reads the sources")
        self.entry(cargo='cache = ["linux-build"]')
        self.assertEqual(1, len(self.found()), "cargo in the release's container")

    def test_an_exception_holds_for_its_folder_and_no_longer_than_it_is_needed(self):
        self.put("crates/lib/src/lib.rs", TEXT)
        self.put("crates/other/src/lib.rs", TEXT.replace("a.txt", "b.txt"))
        embeds.EXCEPT["lib"] = {"crates/lib/": "x"}
        self.assertEqual(["data/b.txt"], [t.split()[4] for t in self.found()])
        embeds.EXCEPT["lib"]["crates/gone/"] = "x"
        self.assertIn("EXCEPT: lib needs no exception for crates/gone/ any more: remove the line", self.found())

    def test_a_net_test_that_names_a_path(self):
        self.put("tests/One.Tests/One.Tests.csproj", "")
        self.put("tests/One.Tests/Generated/doc.cs", 'var x = "data/b.txt";\n')
        net = '\n[check.net]\ndiscover = ["tests/*/*.csproj"]\nrun = "pipeline/run/lib.sh {name}"\nsrc = ["Cargo.toml"%s]\ntier = "full"\n' \
              'class = "pure"\nowner = "x"\nprotects = "x"\nwhy = "x"\n'
        self.put("pipeline/checks/y.toml", "schema = 1\n" + net % "")
        self.put("tests/One.Tests/A.cs", '// "data/b.txt"\nvar d = Path.Combine(Root(), "data");\nvar no = "a/b";\n')
        self.assertEqual([], self.found())
        self.put("tests/One.Tests/A.cs", 'var x = Read("data/a.txt");\n')
        self.assertEqual(["[net/One.Tests] does not name data/a.txt in its src: tests/One.Tests/A.cs:1 names it"], self.found())
        self.put("data/deep/c.txt", "c")
        self.put("tests/One.Tests/A.cs", 'var x = Files("data/deep");\n')
        self.assertEqual(["[net/One.Tests] does not name data/deep in its src: tests/One.Tests/A.cs:1 names it"], self.found())
        self.put("pipeline/checks/y.toml", "schema = 1\n" + net % ', "data/deep/*"')
        self.assertEqual([], self.found())


if __name__ == "__main__":
    unittest.main()
