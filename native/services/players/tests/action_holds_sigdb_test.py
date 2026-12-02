#!/usr/bin/env python3
"""Validate the action-hold site contracts using the two read-only verified game executables."""
import hashlib
import json
from pathlib import Path
import struct
import sys

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image

BS = {
    "server": ("d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605",
               (0xd983d, 0xcf253, 0xc93a5), 0x2156a0),
    "client": ("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d",
               (0x2eecbd, 0x2e46d3, 0x2de825), 0x47f8a0),
}

def test(side, exe):
    digest, expected, frame_writer = BS[side]
    assert hashlib.sha256(exe.read_bytes()).hexdigest() == digest, side
    img = Image(exe)
    frame, move, hint = expected
    symbols = json.loads((ROOT / "sigdb/symbols/server.d/player-holds.json").read_text())["symbols"]
    for name, rva in zip(("Frame", "Movement", "GliderHint"), expected):
        for find in symbols["playerHolds/" + name]["find"]:
            assert img.find(find["pattern"]) == [rva - find["offset"]], (side, name)
    assert img.img[frame - 5] == 0xe8 and frame + struct.unpack_from("<i", img.img, frame - 4)[0] == frame_writer
    # r15=the ServerConsumedPlayerInput argument; r12 derives each raw bit. The consumer iterates exactly
    # to Count=57. It writes logicalStates before returning to the matched call above.
    writer = img.img[frame_writer:frame_writer + 0x280]
    assert bytes.fromhex("4c 8b f9") in writer
    assert bytes.fromhex("4c 23 a0 b0 03 00 00") in writer
    assert bytes.fromhex("48 83 fd 39") in writer
    assert img.img[move:move + 4] == bytes.fromhex("41 0f 14 c7")
    assert img.img[hint:hint + 5] == bytes.fromhex("48 8b 54 24 78")

    types = {t["name"]: t for t in json.loads((ROOT / f"sigdb/types/{side}/{digest}.json").read_text())["types"]}
    def field(t, name):
        return next(f["offset"] for f in types[t]["fields"] if f["name"] == name)
    assert field("PlayerInput", "fromClient") + field("ClientPlayerInputData", "digitalInput") == 0x3b8
    assert field("BaseServerConsumedPlayerInput", "inputConsumer") + field("ServerInputConsumer", "logicalStates") == 8
    enum = {e["name"]: e["value"] for e in types["PlayerInputType"]["values"]}
    assert {n: enum[n] for n in ("Jump", "DiveAscend", "DiveDescend", "Glider", "Sprint", "Walk", "Sneak", "Evade", "Count")} == {
        "Jump": 32, "DiveAscend": 35, "DiveDescend": 36, "Glider": 37, "Sprint": 54, "Walk": 55, "Sneak": 56, "Evade": 31,
        "Count": 57,
    }
    print(f"{side}: exact digest, three unique sites, frame writer and reflected action layout matched")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: action_holds_sigdb_test.py <server exe> <client exe>")
    for side, path in zip(BS, sys.argv[1:]):
        test(side, Path(path))
