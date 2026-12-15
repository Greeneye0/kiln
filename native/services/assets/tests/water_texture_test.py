#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the water texture keys against matching archived client and KFC copies, reading both as files.

    python3 -I native/services/assets/tests/water_texture_test.py --exe <client.exe> --game <client directory>
"""
import argparse
import hashlib
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path[:0] = [str(ROOT / "tools/kfc"), str(ROOT / "tools/sigport")]
from kfc.archive import ContentHash, Kfc, ResourceKey  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.refl import K_ENUM, TypeDb  # noqa: E402
from kfc.vfx import expected_ranges, mip_sizes  # noqa: E402
from peimg import Image  # noqa: E402

# Client SHA-256 -> build, KFC index SHA-256, water lookup target. The request sites are unchanged.
CLIENTS = {
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6":
        (27234833, "4c77a2a2b682a48d28d4979504fd829efe1bb680243e2737abe649b408a6cbc5", 0x10A9120),
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478":
        (27410447, "a147ade4eb0ff2644b4f1935a8a7b6ac290704c04e58585f4fd932d337f3abe9", 0x10A91F0),
}
RESOURCES = "074174706d537846f302fa14747b53eb1dafea14b09740988f5914a711a1d288"
# RIP-relative load of the water GUID, followed by the texture type and part, then acquire.
SITES = (
    ("Caustics", 512, 0x1FC690, 0x1FC6BE),
    ("WaterwaveNormal", 1024, 0x1FC6DE, 0x1FC704),
    ("WaterflowNormal", 2048, 0x1FC724, 0x1FC74A),
    ("WaterflowMask", 2048, 0x1FC76A, 0x1FC790),
    ("WaterfallNormal", 2048, 0x1FC7B0, 0x1FC7D6),
    ("WaterfallMask", 2048, 0x1FC7EE, 0x1FC81C),
    ("ShorelineNormal", 1024, 0x1FC842, 0x1FC868),
    ("ShorelineMask", 1024, 0x1FC88E, 0x1FC8B4),
    ("ShorelineWave", 1024, 0x1FC8DA, 0x1FC900),
)


def check(condition, what):
    if not condition:
        raise AssertionError(what)


def verify_code(data, owner, texture, parts, lookup):
    def guid(at):
        check(data[at:at + 3] == b"\x0f\x10\x05", hex(at))
        address = at + 7 + struct.unpack_from("<i", data, at + 3)[0]
        check(data[address:address + 16] == owner[0], f"GUID at {at:x}")

    def call(at, target):
        check(data[at] == 0xE8 and at + 5 + struct.unpack_from("<i", data, at + 1)[0] == target,
              f"call at {at:x}")

    guid(0x1EEB14)
    check(data[0x1EEB1B:0x1EEB24] == b"\x48\xc7\x44\x24\x40" + struct.pack("<I", owner[1]), "water type")
    call(0x1EEB38, lookup)
    check(data[0x1EEB4E:0x1EEB51] == b"\x89\x4e\x60", "renderer water handle store")
    check(data[0x1FC5BE:0x1FC5C1] == b"\x8b\x59\x60", "renderer water handle load")
    for name, _, site, acquire in SITES:
        guid(site)
        check(data[site + 7:site + 14] == b"\xc7\x45\xe8" + struct.pack("<I", texture), f"{name} type")
        check(data[site + 14:site + 22] == b"\x48\xc7\x45\xec" + struct.pack("<I", parts[name]), f"{name} part")
        call(acquire, 0x18B020)


def sha256(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def verify(exe, game):
    client = CLIENTS.get(sha256(exe))
    check(client, "expected client 27234833 or 27410447")
    build, index, lookup = client
    check(sha256(game / "enshrouded.kfc") == index, f"wrong KFC index for client {build}")
    check(sha256(game / "enshrouded.kfc_resources") == RESOURCES, f"wrong resources for client {build}")
    db, archive = TypeDb.from_exe(exe, cache=False), Kfc(game / "enshrouded.kfc")
    decoder = Decoder(db)
    water = db.get("keen::RenderWaterResource")
    texture = db.get("keen::RenderTextureResource")["hash"]
    owner, = archive.resources_of_type(water["hash"])
    check(owner == ResourceKey("4ae2414d-c834-49b5-9321-0d45ae5a9b83", 0x3D429775), "unexpected water owner")
    root, = archive.resources_of_type(db.get("keen::RenderResources")["hash"])
    offset, = [f["offset"] for f in db.all_fields(db.get("keen::RenderResources")) if f["name"] == "water"]
    check(archive.read(root)[offset:offset + 16] == owner[0], "RenderResources.water")
    slots = db.get("keen::RenderWaterTexture")
    parts = {v["name"]: v["value"] for v in slots["values"]}
    check(slots["kind"] == K_ENUM and slots["size"] == 1 and len(slots["values"]) == len(parts), "slot reflection")
    check(parts == {site[0]: i for i, site in enumerate(SITES, 1)} and texture == 0x3002D39D, "texture keys")
    # image.cpp dispatches by pixel format number. A matching name alone would miss a changed encoder.
    formats = db.get("keen::PixelFormat")["values"]
    for name, value in (("BC4_unorm_block", 139), ("BC5_unorm_block", 141)):
        check([v["value"] for v in formats if v["name"] == name] == [value], name)
    data = bytearray(Image(exe).img)
    verify_code(data, owner, texture, parts, lookup)
    # Corrupt each kind of operand independently, without changing the file or relying on the hash guard.
    for address in (0x1EEB17, 0x1EEB20, 0x1EEB39, 0x1EEB50, 0x1FC69A, 0x1FC6A2, 0x1FC901):
        data[address] ^= 1
        try:
            verify_code(data, owner, texture, parts, lookup)
        except AssertionError:
            pass
        else:
            raise AssertionError(f"accepted changed operand at {address:x}")
        data[address] ^= 1

    hashes = set()
    water_data = decoder.decode("keen::RenderWaterResource", archive.read(owner))
    for name, side, _, _ in SITES:
        key = ResourceKey(owner[0], texture, parts[name])
        t = decoder.decode("keen::RenderTextureResource", archive.read(key))
        field = name[0].lower() + name[1:]
        check(t["debugName"] == field and not archive.by_guid(water_data[field]), f"{name} image reference")
        check(t["channelMapping"] == dict.fromkeys("xyzw", "Identity"), f"{name} channel mapping")
        check(t["type"] == "Texture2D" and not t["isTiled"] and not t["bindless"], name)
        check((t["width"], t["height"], t["depth"], t["layerCount"]) == (side, side, 1, 1), name)
        normal = name.endswith("Normal")
        check(t["format"] == ("BC5_unorm_block" if normal else "BC4_unorm_block"), name)
        check(t["levelCount"] == side.bit_length(), name)
        sizes = mip_sizes(side, side, t["levelCount"], 16 if normal else 8)
        blob = ContentHash(t["content"]["hash"])
        check(blob not in hashes and blob in archive.contents and sum(sizes) == blob.size, f"{name} content")
        check(t["mipChainContentRanges"] == expected_ranges(sizes), f"{name} mip ranges")
        hashes.add(blob)
        print(key, name, t["format"], side, blob.size)
    archive.close()
    print(f"PASS client {build} water renderer, nine reflected parts and distinct mip chains, seven operand mutations rejected")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--game", type=Path, required=True)
    args = parser.parse_args()
    verify(args.exe, args.game)
