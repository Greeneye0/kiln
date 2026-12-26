#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""tools/package/import_tables.py on made-up DLLs, and that a release build gives every .NET DLL a table that is safe to walk."""
import io
import pathlib
import re
import struct
import subprocess
import sys
import tempfile
import unittest
import zipfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
TOOL = ROOT / "tools/package/import_tables.py"
sys.path.insert(0, str(TOOL.parent))
import import_tables  # noqa: E402

PROPS = ROOT / "managed/Directory.Build.props"


def dll(at, stub_address=0x10002000, after=b"", size=0x600):
    """A .NET DLL as the C# compiler writes it: PE32, one section at 0x2000, the import table's names at address `at`, the start stub behind."""
    text = bytearray(size)

    def put(address, data):
        text[address - 0x2000:address - 0x2000 + len(data)] = data

    hint = at + 12
    dll_name = hint + 2 + len(b"_CorDllMain\0")
    end = dll_name + len(b"mscoree.dll\0") + 2
    stub = (end + 3 & ~3) + 2
    put(0x2000, struct.pack("<II", hint, 0))
    put(at - 40, struct.pack("<IIIII", at, 0, 0, dll_name, 0x2000))
    put(at, struct.pack("<III", hint, 0, 0))
    put(hint, b"\0\0_CorDllMain\0mscoree.dll\0")
    put(stub, b"\xff\x25" + struct.pack("<I", stub_address))
    put(stub + 6, after)
    head = bytearray(0x200)
    head[:2] = b"MZ"
    struct.pack_into("<I", head, 0x3C, 0x80)
    head[0x80:0x84] = b"PE\0\0"
    struct.pack_into("<HH", head, 0x84, 0x14C, 1)
    struct.pack_into("<H", head, 0x94, 0xE0)
    opt = 0x98
    struct.pack_into("<H", head, opt, 0x10B)
    struct.pack_into("<I", head, opt + 16, stub)
    struct.pack_into("<II", head, opt + 56, 0x4000, 0x200)
    struct.pack_into("<II", head, opt + 104, at - 40, 0x4F)
    head[opt + 0xE0:opt + 0xE8] = b".text\0\0\0"
    struct.pack_into("<IIII", head, opt + 0xE8, len(text), 0x2000, len(text), 0x200)
    return bytes(head) + bytes(text)


def tool(*paths):
    r = subprocess.run([sys.executable, "-I", str(TOOL), *map(str, paths)], capture_output=True, text=True)
    return r.returncode, r.stdout


class Walk(unittest.TestCase):
    def test_a_table_two_bytes_off_ends_the_walk_in_the_hole_behind_the_header(self):
        found = import_tables.unsafe(dll(0x2102))
        self.assertIsNotNone(found)
        self.assertEqual(found[0], 0x1002)

    def test_a_table_at_a_multiple_of_4_is_safe_wherever_the_dll_is_loaded(self):
        for at in (0x2100, 0x2104, 0x2108, 0x210C):
            self.assertIsNone(import_tables.unsafe(dll(at)), hex(at))

    def test_the_address_windows_puts_into_the_stub_does_not_hide_a_bad_table(self):
        self.assertIsNotNone(import_tables.unsafe(dll(0x2102, 0x6A942000)))

    def test_a_start_stub_at_the_end_of_its_page_lets_the_walk_read_its_next_entry_from_the_hole(self):
        """The walk ends at 8 zero bytes. Behind this stub the page ends first, and the next one belongs to no section."""
        for at, safe in ((0x2FC8, True), (0x2FCC, False), (0x2FD0, False)):
            data = dll(at, size=0x1000)
            stub = struct.unpack_from("<I", data, 0x98 + 16)[0]
            self.assertLessEqual(stub + 6, 0x3000)
            self.assertEqual(import_tables.unsafe(data) is None, safe, f"{at:#x}: {0x3000 - stub - 6} bytes behind the stub")
        self.assertIsNone(import_tables.unsafe(dll(0x2FD0, size=0x1200)), "a second page of the section is there to read")

    def test_what_is_no_dll_and_what_has_no_import_table_are_safe(self):
        self.assertIsNone(import_tables.unsafe(b"text"))
        plain = bytearray(dll(0x2102))
        struct.pack_into("<II", plain, 0x98 + 104, 0, 0)
        self.assertIsNone(import_tables.unsafe(bytes(plain)))


class Tool(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.dir = pathlib.Path(tmp.name)

    def zip(self, files):
        path = self.dir / "runtime.zip"
        with zipfile.ZipFile(path, "w") as z:
            for name, data in files.items():
                z.writestr(name, data)
        return path

    def test_a_bad_dll_of_kiln_is_named_and_fails(self):
        code, out = tool(self.zip({"kiln/host/A.dll": dll(0x2100), "kiln/host/B.dll": dll(0x2102)}))
        self.assertEqual(code, 1)
        self.assertIn("kiln/host/B.dll", out)
        self.assertNotIn("kiln/host/A.dll", out)
        self.assertIn("1 of 2 DLLs", out)
        self.assertIn("What to do: ", out)
        self.assertNotIn("What to do: ", tool(self.zip({"kiln/host/A.dll": dll(0x2100)}))[1])

    def test_a_mod_is_noted_and_the_runtime_of_net_is_not_looked_at(self):
        bad = dll(0x2102)
        code, out = tool(self.zip({"kiln/host/A.dll": dll(0x2100), "kiln/mods/M/M.dll": bad, "kiln/dotnet/shared/x/mscorlib.dll": bad}))
        self.assertEqual(code, 0)
        self.assertIn("note: kiln/mods/M/M.dll", out)
        self.assertNotIn("mscorlib", out)

    def test_no_dll_at_all_is_no_pass(self):
        self.assertEqual(tool(self.zip({"readme.txt": b""}))[0], 1)

    def test_a_folder_is_read_like_a_zip(self):
        (self.dir / "host").mkdir()
        (self.dir / "host/B.dll").write_bytes(dll(0x2102))
        self.assertEqual(tool(self.dir)[0], 1)


class BuildPath(unittest.TestCase):
    """The table's address follows the length of the PDB path that managed/Directory.Build.props gives a release build. The finished DLLs
    are read by the release check; this says it before a build."""

    def out_name(self, project):
        found = re.findall(r"<KilnOutName(?: Condition=\"(.*?)\")?>(.*?)</KilnOutName>", PROPS.read_text("utf-8"))
        self.assertEqual([bool(c) for c, _ in found], [False, True])
        self.assertEqual(found[1][0], "$([MSBuild]::Modulo($(MSBuildProjectName.Length), 2)) == 1")
        return found[len(project) % 2][1]

    def test_the_pdb_path_of_every_project_has_a_length_that_is_a_multiple_of_4(self):
        for project in ("K" * n for n in range(1, 80)):
            path = f"{self.out_name(project)}obj/{project}/release/{project}.pdb"
            self.assertEqual(len(path) % 4, 0, path)

    def test_a_dll_that_kiln_starts_is_named_after_its_project(self):
        # what the rule above takes for granted: obj/<project>/release/<project>.pdb. The SDK's tools and the tests' own
        # projects never run beside the game.
        projects = [p for p in (ROOT / "managed").rglob("*.csproj") if not {"Kiln.Sdk", "tests"} & set(p.parts)]
        self.assertTrue(projects)
        for p in projects:
            for name in re.findall(r"<AssemblyName>(.*?)</AssemblyName>", p.read_text("utf-8")):
                self.assertEqual(name, p.stem)


if __name__ == "__main__":
    unittest.main()
