#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static no-reader scan for regmap/notread.json (0.2.0-dev.33.3 J1): reads one game exe, never runs it.

For each exe given, prints JSON with, per checked field, the member's offset from the exe's own reflection and the code
sites that read it, so a row of regmap/notread.json names an exe only when its own scan agrees with the recorded evidence:

- items.fuel.burnTime: keen::ItemInfo.fuelSetup.burnTime (a 64-bit Time). The method of docs/re/content.md section 11:
  every qword load at the member's displacement (`mov r64, [reg+disp]`, `movq/movsd xmm, [reg+disp]`); the isSet
  member's byte reads are the used control (an exe that never tests isSet would show the scan is blind).
- movement.slide.*: keen::ecs::Locomotion.slideConfig (five floats). The method of docs/re/players.md (the movement
  registry): functions that load four or more of the five offsets off one base register; the stepHeight/fallDamage
  members of PlayerLocomotion are not this scan's subject.

usage: notread_scan.py <exe> [<exe>...]   (needs python3-capstone; tools/kfc on the path for the reflection)
"""
import json
import struct
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "kfc"))
sys.path.insert(0, str(HERE.parent / "sigport"))


def members(types, qname):
    for t in types:
        if t.get("name") == qname:
            return {f["name"]: f for f in t.get("fields", []) or []}, t
    return {}, None


def offset_of(types, qname, path):
    """The byte offset of a dotted member path from qname, by the reflection's own records (None when one is missing)."""
    off, cur = 0, qname
    for part in path.split("."):
        fs, _ = members(types, cur)
        f = fs.get(part)
        if f is None:
            return None, None
        off += int(f["offset"])
        cur = f["type"]
    return off, cur


def pdata_functions(img):
    va, size = img.sections.get(".pdata", (0, 0))
    out = []
    for i in range(0, size - 11, 12):
        b, e, _ = struct.unpack_from("<III", img.img, va + i)
        if b and e > b:
            out.append((b, e))
    return sorted(set(out))


def scan(exe):
    from capstone import CS_ARCH_X86, CS_MODE_64, Cs  # noqa: E402
    from kfc import refl  # noqa: E402
    from peimg import Image  # noqa: E402

    dump = refl.extract(str(exe))
    types = dump["types"]
    img = Image(str(exe))
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    fuel, _ = offset_of(types, "keen::ItemInfo", "fuelSetup")
    burn, _ = offset_of(types, "keen::ItemInfo", "fuelSetup.burnTime")
    isset, _ = offset_of(types, "keen::ItemInfo", "fuelSetup.isSet")
    slide, _ = offset_of(types, "keen::ecs::Locomotion", "slideConfig")
    _, item_t = members(types, "keen::ItemInfo")
    _, loco_t = members(types, "keen::ecs::Locomotion")
    res = {"exe": str(exe), "side": "server" if "server" in Path(exe).name.lower() else "client",
           "itemInfo": {"size": item_t and item_t.get("size"), "fuelSetup": fuel, "burnTime": burn, "isSet": isset},
           "locomotion": {"size": loco_t and loco_t.get("size"), "slideConfig": slide}}
    burn_hex = f"+ 0x{burn:x}]" if burn is not None else None
    isset_hex = f"+ 0x{isset:x}]" if isset is not None else None
    slide_offs = {slide + 4 * i: i for i in range(5)} if slide is not None else {}
    slide_hex = {f"+ 0x{o:x}]": i for o, i in slide_offs.items()}
    burn_q, burn_other, isset_reads, slide_funcs = [], [], [], []
    for b, e in pdata_functions(img):
        code = img.img[b:e]
        per_base = {}
        for addr, _size, mnem, ops in md.disasm_lite(code, b):
            if burn_hex and burn_hex in ops:
                q = ("qword ptr" in ops and mnem in ("mov", "movq", "movsd", "cmp", "test", "add", "sub")) or (
                    mnem in ("movq", "movsd") and "[" in ops.split(",", 1)[-1])
                dst_is_mem = ops.split(",", 1)[0].strip().startswith(("qword ptr", "xmmword", "dword", "byte", "word"))
                (burn_q if q and not dst_is_mem else burn_other).append(f"0x{addr:x} {mnem} {ops}")
            if isset_hex and isset_hex in ops and "byte ptr" in ops:
                isset_reads.append(f"0x{addr:x} {mnem} {ops}")
            if slide_hex and mnem in ("movss", "vmovss", "mulss", "addss", "subss", "comiss", "ucomiss", "vmulss", "vaddss"):
                src = ops.split(",")[-1].strip()
                for h, i in slide_hex.items():
                    if src.endswith(h) and "dword ptr [" in src:
                        base = src[src.index("[") + 1:].split(" ")[0]
                        per_base.setdefault(base, set()).add(i)
        for base, seen in per_base.items():
            if len(seen) >= 4:
                slide_funcs.append(f"0x{b:x} base {base}: {sorted(seen)}")
    res["burnTime"] = {"qwordReads": burn_q, "otherAccesses": burn_other[:20], "otherAccessCount": len(burn_other),
                       "isSetByteAccesses": isset_reads[:20], "isSetByteAccessCount": len(isset_reads)}
    res["slideConfig"] = {"functionsReadingFourOfFive": slide_funcs}
    return res


def main(argv):
    if not argv:
        print(__doc__)
        return 2
    print(json.dumps([scan(Path(a)) for a in argv], indent=1))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
