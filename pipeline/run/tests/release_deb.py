# SPDX-License-Identifier: MIT
"""steady-deb.py: the same files give the same deb, whatever time and order Tauri gave them."""
import importlib.util
import io
import os
import tarfile
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
spec = importlib.util.spec_from_file_location("steady_deb", f"{RUN}/steady-deb.py")
deb = importlib.util.module_from_spec(spec)
spec.loader.exec_module(deb)


def tar(files, when):
    out = io.BytesIO()
    with tarfile.open(fileobj=out, mode="w:gz") as t:
        for name, data in files:
            m = tarfile.TarInfo(name)
            m.mtime, m.mode = when, 0o755
            if data is None:
                m.type = tarfile.DIRTYPE
            else:
                m.size = len(data)
            t.addfile(m, io.BytesIO(data or b""))
    return out.getvalue()


def package(when, turn=False, names=("debian-binary", "control.tar.gz", "data.tar.gz")):
    files = [("usr", None), ("usr/lib", None), ("usr/lib/b", b"bb"), ("usr/lib/a", b"a"), ("usr/lib-x", b"x")]
    sums = [b"0  usr/lib/b\n", b"1  usr/lib/a\n", b"2  usr/lib-x\n"]
    parts = [b"2.0\n", tar([("control", b"Package: x\n"), ("md5sums", b"".join(sums[::-1] if turn else sums))], when), tar(files[:2] + files[:1:-1] if turn else files, when)]
    out = b"!<arch>\n"
    for name, body in zip(names, parts):
        out += b"%-16s%-12d%-6d%-6d%-8s%-10d`\n" % (name.encode(), when, 0, 0, b"100644", len(body)) + body + b"\n" * (len(body) % 2)
    return out


class Deb(unittest.TestCase):
    def test_one_deb_for_the_same_files(self):
        a, b = package(1000), package(2000, turn=True)
        self.assertNotEqual(a, b)
        self.assertEqual(deb.steady(a, 5), deb.steady(b, 5))

    def test_what_is_in_it_stays(self):
        (_, first), (_, control), (_, data) = deb.members(deb.steady(package(1000), 5))
        self.assertEqual(b"2.0\n", first)
        with tarfile.open(fileobj=io.BytesIO(control)) as t:
            self.assertEqual(["control", "md5sums"], t.getnames())
            self.assertEqual(b"Package: x\n", t.extractfile("control").read())
            self.assertEqual(b"2  usr/lib-x\n1  usr/lib/a\n0  usr/lib/b\n", t.extractfile("md5sums").read())
        with tarfile.open(fileobj=io.BytesIO(data)) as t:
            self.assertEqual(["usr", "usr/lib", "usr/lib/a", "usr/lib/b", "usr/lib-x"], t.getnames())
            self.assertEqual({(5, 0o755)}, {(m.mtime, m.mode) for m in t})
            self.assertEqual(b"bb", t.extractfile("usr/lib/b").read())

    def test_another_kind_of_deb(self):
        with self.assertRaisesRegex(SystemExit, "holds debian-binary, control.tar.xz, data.tar.gz, not what Tauri wrote so far"):
            deb.steady(package(1, names=("debian-binary", "control.tar.xz", "data.tar.gz")), 5)
        with self.assertRaisesRegex(SystemExit, "this is no deb"):
            deb.steady(b"MZ", 5)


if __name__ == "__main__":
    unittest.main()
