#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Can another loader walk the import tables of these DLLs without ending the game?

  python3 -I tools/package/import_tables.py <folder, .zip or .dll>...

Ultimate ASI Loader, which many players have beside the game, goes through the import table of every DLL that Windows loaded from
the game's folder and reads each entry as 8 bytes, as 64-bit DLLs have them. A .NET DLL for any processor is PE32, with entries of
4 bytes: the walk runs past the table's end into the start stub behind it, FF 25 and the address 0x10002000, and takes what it finds
for the addresses of names. Whether such an address lies in the hole between the DLL's header and its first section, where reading
ends the loader, depends on where the table lies, and that on the length of the PDB path in the DLL (managed/Directory.Build.props).
Windows 10 and 11 leave the stub of a .NET-only DLL as it is in the file, Wine changes the upper half of its address: every one is tried.
The walk ends at 8 zero bytes: when the stub is the last thing in its page and no section has the next one, it ends the loader too.

This is that walk. Exit 1 and a line per DLL that is not safe. .NET's own DLLs are not looked at: 30 small ones of .NET 10 are unsafe
and we cannot change them, but no DLL of the runtime refers to one, only a mod can bring it in. A mod's own DLL is named only:
Kiln.Host loads mods from memory, where no other loader sees them."""
import itertools
import pathlib
import struct
import sys
import zipfile

PAGE = 0x1000


def pages(n):
    return (n + PAGE - 1) // PAGE


def unsafe(data):
    """(an address in the loaded DLL that the walk can read and that is not there, at how many of the 65536 upper halves), or None."""
    if data[:2] != b"MZ":
        return None
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe:pe + 4] != b"PE\0\0":
        return None
    opt = pe + 24
    pe32 = struct.unpack_from("<H", data, opt)[0] == 0x10B
    count, table = struct.unpack_from("<H", data, pe + 6)[0], opt + struct.unpack_from("<H", data, pe + 20)[0]
    size, headers = struct.unpack_from("<II", data, opt + 56)
    start = struct.unpack_from("<I", data, opt + 16)[0]
    imports = struct.unpack_from("<I", data, opt + (96 if pe32 else 112) + 8)[0]
    memory, there = bytearray(pages(size) * PAGE), set(range(pages(headers)))
    memory[:headers] = data[:headers]
    for i in range(count):
        virtual, at, raw, where = struct.unpack_from("<IIII", data, table + 40 * i + 8)
        used = virtual or raw
        part = data[where:where + min(raw, pages(used) * PAGE)][:len(memory) - at]
        memory[at:at + len(part)] = part
        there.update(range(at // PAGE, pages(at + used)))
    # the upper half of the address in the start stub: another one wherever Wine loads the DLL
    moves = (start + 4, start + 5) if pe32 and memory[start:start + 2] == b"\xff\x25" else ()
    while imports and imports + 20 <= size:
        names, _, _, dll, slots = struct.unpack_from("<IIIII", memory, imports)
        if not dll:
            break
        entry = names
        while names and entry - names + max(names, slots) + 8 <= size:
            if entry // PAGE not in there or (entry + 7) // PAGE not in there:
                return entry, 65536
            value = struct.unpack_from("<Q", memory, entry)[0]
            free = [8 * (at - entry) for at in moves if entry <= at < entry + 8]
            for shift in free:
                value &= ~(0xFF << shift)
            if not value and not free:
                break
            # an ordinal, or an address outside the DLL, is passed over
            if value + 4 <= size:
                hits = [v for v in (value + sum(b << s for b, s in zip(halves, free)) for halves in itertools.product(range(256), repeat=len(free)))
                        if v and v + 4 <= size and (v + 2) // PAGE not in there]
                if hits:
                    return hits[0] + 2, len(hits) * 256 ** (2 - len(free))
            entry += 8
        imports += 20
    return None


def dlls(path):
    if path.is_dir():
        for f in sorted(path.rglob("*")):
            if f.is_file() and f.suffix.lower() == ".dll":
                yield f.relative_to(path).as_posix(), f.read_bytes()
    elif path.suffix.lower() == ".dll":
        yield path.name, path.read_bytes()
    else:
        with zipfile.ZipFile(path) as z:
            for name in sorted(z.namelist()):
                if name.lower().endswith(".dll"):
                    yield name, z.read(name)


def main(argv):
    if not argv or argv[0].startswith("-"):
        sys.exit(__doc__)
    seen = bad = 0
    for path in map(pathlib.Path, argv):
        for name, data in dlls(path):
            if "/dotnet/shared/" in f"/{name}":
                continue
            seen += 1
            found = unsafe(data)
            if not found:
                continue
            mod = "/kiln/mods/" in f"/{name}"
            bad += not mod
            print(f"{'note: ' if mod else ''}{name}: a loader that reads its imports as 64-bit ones can end at {found[0]:#x}, where nothing "
                  f"is mapped (at {found[1]} of 65536 places in memory){' (a mod: loaded from memory, seen by no loader)' if mod else ''}")
    if not seen:
        sys.exit("import_tables: no DLL there")
    print(f"import tables: {bad} of {seen} DLLs could end another loader's walk")
    if bad:
        print("What to do: a DLL of ours needs a PDB path whose length is a multiple of 4 (KilnOutName in managed/Directory.Build.props), and if it "
              "has one, 4 characters more; somebody else's has to be loaded from memory or left out")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
