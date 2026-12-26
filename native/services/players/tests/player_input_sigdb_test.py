#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check the dev.33 input-copy site and reflected fields against archived server and client executables."""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from defs import Tree  # noqa: E402
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURE = "players.input_capture"
SITE = "players/InputApplied"
CONTROL = "players.reflection"
PINNED = {
    "server": {
        "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": 0x604FEF,
        "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": 0x6050AF,
        "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": 0x604F8F,
    },
    "client": {
        "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 0x96C46F,
        "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": 0x96BF3F,
        "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 0x96C39F,
    },
}


def check(side, path):
    with path.open("rb") as stream:
        sha = hashlib.file_digest(stream, "sha256").hexdigest()
    assert sha in PINNED[side], (path, sha)
    rva = PINNED[side][sha]
    tree = Tree(ROOT / "sigdb" / "symbols" / (side + ".json"))
    assert not tree.problems, tree.problems
    image = Image(path)
    symbols, constants, features = Resolver(image, tree.doc).run()
    assert symbols[SITE]["ok"] and symbols[SITE]["rva"] == rva, symbols[SITE]
    assert features[FEATURE] and features[CONTROL], features
    for name, expected in (("packet_clock", 4), ("stack_destination", 0x30)):
        value = constants[f"players/input_applied.{name}"]
        assert value["ok"] and value["value"] == expected, value
    assert image.img[rva:rva + 7] == bytes.fromhex("8b 46 04 c6 46 20 01"), "mapped clock load and consumed store"

    # One missing observation site must leave established player reflection/cancellation capabilities usable.
    missing = copy.copy(image)
    missing.img = image.img[:rva] + b"\x90" + image.img[rva + 1:]
    _, _, features = Resolver(missing, tree.doc).run()
    assert not features[FEATURE] and features[CONTROL] and features["players.client_action_hold"], features

    info = json.loads((ROOT / "sigdb" / "types" / side / (sha + ".json")).read_text())
    types = {entry["qualifiedName"]: entry for entry in info["types"]}

    def fields(name):
        return {entry["name"]: entry["offset"] for entry in types["keen::ecs::" + name]["fields"]}

    base = fields("PlayerInput")["fromClient"]
    data = fields("ClientPlayerInputData")
    assert base + data["movementStick"] == 0x2C0
    assert base + data["camera"] + fields("ClientCamera")["orientation"] == 0x40
    assert base + data["digitalInput"] == 0x3B8
    buttons = {entry["name"]: entry["value"] for entry in types["keen::ecs::PlayerInputType"]["values"]}
    assert {button: buttons[button] for button in ("Jump", "Sprint", "Sneak")} == {"Jump": 32, "Sprint": 54, "Sneak": 56}
    print(f"{side} {sha[:8]}: accepted copy at {rva:#x}, verified frame slots and reflected buttons; missing copy disables input capture only")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--client", type=Path, required=True)
    args = parser.parse_args()
    check("server", args.server)
    check("client", args.client)
