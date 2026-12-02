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
               (0xd983d, 0xcf253, 0xc93a5, 0xcdbe7, 0xcdf6b), (0x2156a0, 0x215690)),
    "client": ("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d",
               (0x2eecbd, 0x2e46d3, 0x2de825, 0x2e3067, 0x2e33eb), (0x47f8a0, 0x47f890)),
}

def test(side, exe):
    digest, expected, (frame_writer, action_query) = BS[side]
    assert hashlib.sha256(exe.read_bytes()).hexdigest() == digest, side
    img = Image(exe)
    frame, move, hint, glider, dodge = expected
    spec = json.loads((ROOT / "sigdb/symbols/server.d/player-holds.json").read_text())
    symbols = spec["symbols"]
    measured = spec["features"]["players.action_hold_input"]["qualification"]["builds"]
    const = next(record["constants"] for record in measured if record["exe_sha256"] == digest)
    for name, rva in zip(("Frame", "Movement", "GliderHint", "GliderDeployQuery", "DodgeQuery"), expected):
        for find in symbols["playerHolds/" + name]["find"]:
            tokens = find["pattern"].split()
            pattern = " ".join("??" if token.startswith("{") else token for token in tokens)
            matches = img.find(pattern)
            assert matches == [rva - find["offset"]], (side, name)
            for offset, token in enumerate(tokens):
                if token.startswith("{"):
                    constant, encoding = token[1:-1].split(":")
                    assert encoding == "d8" and struct.unpack_from("<b", img.img, matches[0] + offset)[0] == const[constant]
    assert const["playerHolds/context.job"] == spec["constants"]["playerHolds/context.job"]["value"] == 0
    assert const["playerHolds/job.slice_storage"] == spec["constants"]["playerHolds/job.slice_storage"]["value"] == 0
    build = json.loads((ROOT / f"sigdb/builds/{side}/{digest}.json").read_text())
    iterator = int(build["symbols"]["world/IterNext"], 16)
    # The iterator reads [ctx+0] into r8. In its write iterator setup it follows [ctx+0] then [job+0].
    assert img.img[iterator + 6:iterator + 9] == bytes.fromhex("4c 8b 01")
    assert bytes.fromhex("49 8b 09 48 8b 11 48 81 c2") in img.img[iterator:iterator + 0x240]
    assert img.img[frame - 5] == 0xe8 and frame + struct.unpack_from("<i", img.img, frame - 4)[0] == frame_writer
    # r15=the ServerConsumedPlayerInput argument; r12 derives each raw bit. The consumer iterates exactly
    # to Count=57. It writes logicalStates before returning to the matched call above.
    writer = img.img[frame_writer:frame_writer + 0x280]
    assert bytes.fromhex("4c 8b f9") in writer
    assert bytes.fromhex("4c 23 a0 b0 03 00 00") in writer
    assert bytes.fromhex("48 83 fd 39") in writer
    assert img.img[move:move + 4] == bytes.fromhex("41 0f 14 c7")
    assert img.img[hint:hint + 5] == bytes.fromhex("48 8b 54 24 78")
    # The activation branch queries the already-derived logical states before marking the actor or starting its
    # sequence. The helper thunk jumps to a predicate that checks the logical and consumed masks, not the raw input.
    assert img.img[glider] == 0xe8 and glider + 5 + struct.unpack_from("<i", img.img, glider + 1)[0] == action_query
    # The common Evade branch uses the same derived-input predicate as Glider and jumps past all variants.
    assert img.img[dodge] == 0xe8 and dodge + 5 + struct.unpack_from("<i", img.img, dodge + 1)[0] == action_query
    assert img.img[dodge + 5:dodge + 13] == bytes.fromhex("84 c0 0f 84 db 09 00 00")
    assert img.img[action_query] == 0xe9
    query = action_query + 5 + struct.unpack_from("<i", img.img, action_query + 1)[0]
    predicate = bytes.fromhex(
        "4c 8b c1 b8 01 00 00 00 0f b6 ca 48 d3 e0 49 85 40 08 74 08 49 85 00 75 03"
    )
    assert img.img[query:query + len(predicate)] == predicate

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
    print(f"{side}: exact digest, five unique sites, frame writer, glider and dodge queries and reflected layout matched")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: action_holds_sigdb_test.py <server exe> <client exe>")
    for side, path in zip(BS, sys.argv[1:]):
        test(side, Path(path))
