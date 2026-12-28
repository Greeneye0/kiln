#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The places in the game's save code that furniture with items rests on (saves.furniture_layout), on read-only game images."""

import argparse
import copy
import json
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

FEATURE = "saves.furniture_layout"
WINDOW = bytes.fromhex("49 8B 0E 48 89 54 24 48 48 8D 54 24 60 48 89 44 24 40")  # what the mid-hook replaces, before the call
EXPECTED = {
    "chest.full": 0x27,
    "block.family": 0x10, "record.last_family": 14,
    "piece.world": 0x8, "piece.parts": 0x28, "piece.id": 0x30, "piece.turn": 0x34, "piece.changed": 0x38,
    "build.pieces": 0x178, "pieces.room": 0x10, "pieces.records": 0x40,
    "record.place": 0x2, "record.turn": 0x4, "record.block": 0x8, "block.first": 0x30,
    "entity.template": 0x28, "template.place": 0x98, "parts.inventory_setup": 0x2E,
    "chest.size": 0x88, "chest.named": 0x40, "chest.name": 0x38, "chest.item": 0x48, "chest.item_set": 0x4C, "chest.template": 0x56, "chest.pages": 0x58,
    "page.next": 0x8, "page.stacks": 0x1D0, "load.templates": 0x50, "load.stacks": 0x60, "chest_read.template": 0x60,
    "stack.size": 0x38, "stack.slot": 0x4,
}


def resolve(image, doc):
    symbols, constants, _ = Resolver(image, doc).run()
    feature = doc["features"][FEATURE]
    missing = [n for n in feature["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in feature["constants"] if not constants.get(n, {}).get("ok")]
    return symbols, constants, missing


def call_target(image, at):
    assert image.img[at] == 0xE8, (hex(at), hex(image.img[at]))
    return at + 5 + struct.unpack_from("<i", image.img, at + 1)[0]


def writers(image, dispatcher):
    """The 14 writers by family, through the dispatcher's own table."""
    img = image.img
    base = dispatcher + 0x13 + 7 + struct.unpack_from("<i", img, dispatcher + 0x13 + 3)[0]
    assert base == 0, hex(base)
    table = struct.unpack_from("<I", img, dispatcher + 0x1E + 3)[0]
    rows = struct.unpack_from("<15I", img, table)
    out = {}
    for family, to in enumerate(rows):
        if img[to] == 0x48:  # mov rcx, rbx; call the writer
            out[family] = call_target(image, to + 3)
    return out


def check(path, side, doc):
    image = Image(path)
    symbols, constants, missing = resolve(image, doc)
    assert not missing, (path.name, missing)
    assert "saves/FurnitureWriteResult" in symbols, "a failed piece must stop the world file write"
    c = {n.removeprefix("saves/"): row["value"] for n, row in constants.items()}
    assert c == EXPECTED, (path.name, {n: (c.get(n), EXPECTED.get(n)) for n in c.keys() | EXPECTED.keys() if c.get(n) != EXPECTED.get(n)})
    rva = {n: row["rva"] for n, row in symbols.items() if row.get("ok") and "rva" in row}

    # The chests' writer is the one of family 3, and no family shares another's.
    by_family = writers(image, rva["saves/WritePiece"])
    assert by_family[3] == rva["saves/ChestWriter"] and len(set(by_family.values())) == len(by_family) == 14, by_family

    # The window is the 18 bytes before the call that makes the entity, and nothing jumps into it.
    site = rva["saves/ChestReaderCreate"]
    assert image.img[site : site + len(WINDOW)] == WINDOW, image.img[site : site + len(WINDOW)].hex(" ")
    assert call_target(image, site + len(WINDOW)) == rva["saves/CreatePlaced"]
    import capstone

    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    lands = [i for i in md.disasm(image.img[rva["saves/ChestReader"] : site + 0x190], rva["saves/ChestReader"])
             if i.mnemonic.startswith("j") and i.op_str.startswith("0x") and site < int(i.op_str, 16) < site + len(WINDOW) + 5]
    assert not lands, [hex(i.address) for i in lands]

    # Another build that has moved something is refused, not guessed.
    def broken(at, value, name):
        img = bytearray(image.img)
        assert img[at] != value
        img[at] = value
        other = copy.copy(image)
        other.img = bytes(img)
        gone = resolve(other, doc)[2]
        assert name in gone, (path.name, name, gone)

    reader = rva["saves/ChestReader"]
    broken(site + 2, 0x0F, "saves/ChestReaderCreate")                                             # another register for the world
    broken(image.img.find(bytes.fromhex("0F B7 43 56"), reader, reader + 64) + 3, 0x58, "saves/chest.template")  # writer and reader disagree
    broken(image.img.find(bytes.fromhex("40 38 73 4C"), reader, reader + 320) + 3, 0x4D, "saves/chest.item_set")
    writer = rva["saves/ChestWriter"]
    broken(image.img.find(bytes.fromhex("45 89 66 04"), writer, writer + 512) + 3, 0x0C, "saves/record.turn")
    broken(rva["saves/WritePiece"] + 12, 0x0F, "saves/WritePiece")                                # a 15th family

    # Every name belongs to this feature alone, and it needs each of them.
    merged = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    for name in list(doc["symbols"]) + list(doc["constants"]):
        users = {f for f, d in merged["features"].items() if name in d.get("symbols", []) + d.get("constants", [])}
        assert users == {FEATURE}, (side, name, users)
    # The places the code takes from the template table's own anchors.
    whole, table, _ = Resolver(image, merged).run()
    result = rva["saves/FurnitureWriteResult"]
    write = whole["saves/Save2WriteWorld"]["rva"]
    assert write < result < write + 256 and image.img[result + 2] == (0x47 if side == "server" else 0x46)
    serializer = call_target(image, result - 5)
    # The serializer hands the result pointer back in rax on both return paths.
    assert bytes.fromhex("41 C6 06 00 49 8B C6 48 83 C4 70") in image.img[serializer:serializer + 0x540]
    broken(result + 12, 0x98, "saves/FurnitureWriteResult")
    for name in ("gamedata/tinfo.world_data", "gamedata/tinfo.size", "gamedata/tarr.count"):
        assert table[name]["ok"], (side, name)
    print(f"{path.parent.name}: side={side} WritePiece={rva['saves/WritePiece']:#x} ChestWriter={writer:#x} ChestReaderCreate={site:#x} "
          f"WriteResult={result:#x} {len(c)} constants, 6 changes refused")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client", type=Path, action="append", default=[])
    parser.add_argument("--server", type=Path, action="append", default=[])
    args = parser.parse_args()
    if not args.client and not args.server:
        parser.error("supply at least one --client or --server image")
    doc = json.loads((ROOT / "sigdb/symbols/server.d/furniture-save.json").read_text())
    for p in args.client:
        check(p, "client", doc)
    for p in args.server:
        check(p, "server", doc)


if __name__ == "__main__":
    main()
