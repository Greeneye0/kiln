# SPDX-License-Identifier: MIT
"""sample-zip.py: a sample's output folder as a mod to install, the same bytes whenever it is made."""
import json
import os
import pathlib
import subprocess
import sys
import tempfile
import unittest
import zipfile

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MOD = '{\n  // a comment\n  "id": "bells",\n  "version": "1.2.3",\n  "built": "2020-01-01T00:00:00Z",\n}\n'


class Samples(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.dir = self.tmp.name

    def sample(self, name, *files, mod=MOD):
        folder = f"{self.dir}/art/bin/{name}/release"
        for f in files:
            os.makedirs(os.path.dirname(f"{folder}/{f}"), exist_ok=True)
            with open(f"{folder}/{f}", "w") as h:
                h.write(f)
        os.makedirs(folder, exist_ok=True)
        if mod:
            with open(f"{folder}/kiln.mod.json", "w") as h:
                h.write(mod)
        return folder + "/"

    def zip(self, *folders, to="out", red=False):
        os.makedirs(f"{self.dir}/{to}", exist_ok=True)
        r = subprocess.run([sys.executable, f"{RUN}/sample-zip.py", f"{self.dir}/{to}", *folders], capture_output=True, text=True, env={**os.environ, "SOURCE_DATE_EPOCH": "1700000000"})
        self.assertEqual(red, r.returncode != 0, r.stderr)
        return r.stderr if red else r.stdout

    def test_what_a_mod_brings(self):
        folder = self.sample("Bells", "Bells.dll", "Bells.pdb", "Kiln.Api.dll", "Kiln.Admin.dll", "Bells.deps.json", "Bells.runtimeconfig.json", "assets/a.png", "assets/cooked/a.kfc")
        said = self.zip(folder, self.sample("Bells.Lib", "Bells.Lib.dll", mod=None))
        self.assertIn("1 zips", said)
        self.assertIn("not zipped): Bells.Lib", said)
        self.assertEqual(["bells-1.2.3.zip"], os.listdir(f"{self.dir}/out"))
        with zipfile.ZipFile(f"{self.dir}/out/bells-1.2.3.zip") as z:
            self.assertEqual(["bells/Bells.dll", "bells/Bells.pdb", "bells/Kiln.Admin.dll", "bells/assets/a.png", "bells/kiln.mod.json"], sorted(z.namelist()))
            self.assertEqual({(2023, 11, 14, 22, 13, 20)}, {i.date_time for i in z.infolist()})
            self.assertIn(b'"built": "2023-11-14T22:13:20Z"', z.read("bells/kiln.mod.json"))

    def test_the_same_bytes_twice(self):
        folder = self.sample("Bells", "Bells.dll", "assets/a.png")
        self.zip(folder)
        os.utime(folder + "Bells.dll", (5, 5))
        self.sample("Bells", mod=MOD.replace("2020", "2021"))
        self.zip(folder, to="again")
        a, b = (pathlib.Path(self.dir, d, "bells-1.2.3.zip").read_bytes() for d in ("out", "again"))
        self.assertEqual(a, b)

    def test_what_is_wrong(self):
        self.assertIn("test assemblies in its output: xunit.core.dll", self.zip(self.sample("Tested", "Tested.dll", "xunit.core.dll"), red=True))
        self.assertIn("the sample was not built", self.zip(f"{self.dir}/art/bin/Nothing", red=True))
        self.assertIn("not one of these folders is a mod", self.zip(self.sample("Lib", "Lib.dll", mod=None), to="b", red=True))
        two = self.sample("Two", mod=json.dumps({"id": "bells", "version": "1.2.3"}))
        self.assertIn("bells-1.2.3.zip", self.zip(self.sample("Bells", "Bells.dll"), two, to="c", red=True))


if __name__ == "__main__":
    unittest.main()
