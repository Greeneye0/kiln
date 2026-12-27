# SPDX-License-Identifier: MIT
"""steady-nupkg.py: the same files give the same package, whatever time, order and random name NuGet gave them."""
import importlib.util
import io
import os
import re
import unittest
import zipfile

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
spec = importlib.util.spec_from_file_location("steady_nupkg", f"{RUN}/steady-nupkg.py")
nupkg = importlib.util.module_from_spec(spec)
spec.loader.exec_module(nupkg)
WHEN = 1766635268


def package(random, when, turn=False, dll=b"code", leave=(), more=(), target="Target"):
    core = f"{nupkg.CORE}{random * 32}.psmdcp"
    kinds = ["rels", "psmdcp", "dll", "nuspec", "xml"]
    files = [(nupkg.RELS, f'<R>\n  <Relationship Type="m" Target="/X.nuspec" Id="RAB" />\n  <Relationship Type="c" {target}="/{core}" Id="R{random * 16}" />\n</R>'.encode()),
             ("X.nuspec", b"<package />"), ("lib/net10.0/X.dll", dll), ("lib/net10.0/X.xml", b"<doc />"), ("build/X.props", b"<Project />"),
             (nupkg.TYPES, b"<Types>\n" + b"".join(b'  <Default Extension="%s" />\n' % k.encode() for k in (kinds[::-1] if turn else kinds)) + b"</Types>"),
             (core, b"<coreProperties />"), *more]
    if turn:
        files[2:5] = files[4:1:-1]
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w") as z:
        for name, body in files:
            if name not in leave:
                i = zipfile.ZipInfo(name, (2026, 12, when, 1, 2, 4))
                i.external_attr = 0o100644 << 16
                z.writestr(i, body)
    return out.getvalue()


class Nupkg(unittest.TestCase):
    def test_one_package_for_the_same_files(self):
        a, b = package("a", 1), package("b", 2, turn=True)
        self.assertNotEqual(a, b)
        a = nupkg.steady(a, WHEN)
        self.assertEqual(a, nupkg.steady(b, WHEN))
        self.assertEqual(a, nupkg.steady(a, WHEN), "a second time changes nothing")
        self.assertNotEqual(a, nupkg.steady(package("a", 1, dll=b"other"), WHEN))
        self.assertNotEqual(a, nupkg.steady(package("a", 1), WHEN + 86400))

    def test_nothing_is_lost_and_its_own_files_fit_together(self):
        old, new = (zipfile.ZipFile(io.BytesIO(d)) for d in (package("a", 1), nupkg.steady(package("a", 1), WHEN)))
        own = lambda n: n in (nupkg.RELS, nupkg.TYPES) or n.startswith(nupkg.CORE)
        self.assertEqual({n: old.read(n) for n in old.namelist() if not own(n)}, {n: new.read(n) for n in new.namelist() if not own(n)})
        self.assertEqual(*(sorted(z.read(nupkg.TYPES).split(b"\n")) for z in (old, new)))
        self.assertEqual(new.namelist()[:2], [nupkg.RELS, "X.nuspec"])
        core = next(n for n in new.namelist() if n.startswith(nupkg.CORE))
        self.assertEqual(new.read(core), b"<coreProperties />")
        self.assertEqual(re.findall(rb'Target="/([^"]*)"', new.read(nupkg.RELS)), [b"X.nuspec", core.encode()])
        self.assertEqual({i.date_time for i in new.infolist()}, {(2025, 12, 25, 4, 1, 8)})

    def test_what_it_refuses(self):
        for said, data in (("not a package", package("a", 1, leave=(nupkg.RELS,))), ("not a package", package("a", 1, more=[(nupkg.CORE + "two.psmdcp", b"")])),
                           ("is signed", package("a", 1, more=[(".signature.p7s", b"s")])), ("0 times", package("a", 1, target="Elsewhere"))):
            with self.subTest(said), self.assertRaisesRegex(SystemExit, said):
                nupkg.steady(data, WHEN, "X.nupkg")


if __name__ == "__main__":
    unittest.main()
