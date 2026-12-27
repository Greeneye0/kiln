#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check session anchors against read-only game binaries. No argument runs the catalog checks only."""
import json
import struct
import sys
from pathlib import Path

sys.dont_write_bytecode = True
root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / "tools/sigport"))
from peimg import Image
from sides import merged
from sigdb_check import Resolver

db = root / "sigdb/symbols"
part = json.loads((db / "client.d/menu-sessions.json").read_text())
client = merged(db / "client.json")
server = merged(db / "server.json")
assert "ui.menu_sessions" in client["features"] and "ui.menu_sessions" not in server["features"]
assert not part["symbols"].keys() & server["symbols"].keys()
print("menu sessions: client-only catalog passed")


def verify(path):
    image = Image(str(path))
    if "server" in path.parent.name.lower() or "server" in path.name.lower():
        assert not image.find(part["symbols"]["ui/PostListWorlds"]["find"][0]["pattern"])
        print(path.parent.name, "no client list poster")
        return
    names = set(part["symbols"])
    names.update(f["scope"]["symbol"] for s in part["symbols"].values() for f in s["find"] if "scope" in f)
    subset = dict(part, symbols={k: client["symbols"][k] for k in names if k in client["symbols"]})
    r = Resolver(image, subset)
    resolved, _, features = r.run()
    assert resolved["@menu/HostAccess"]["ok"] and features["ui.menu_save_access"], (path, features)
    settings = {k.split(".")[1]: next(iter({n for n, _ in r.const_votes[k]}))
                for k in part["constants"] if k.startswith("menu/settings.")}
    assert settings["first"] + settings["access"] < settings["count"]
    assert settings["access"] == 0x301
    commands = []
    for index in range(settings["limit"] + 1):
        variant = image.img[settings["indices"] + index]
        assert variant < (settings["indices"] - settings["targets"]) // 4
        dest, = struct.unpack_from("<I", image.img, settings["targets"] + 4 * variant)
        if dest == resolved["menu/SaveSettings.case"]["rva"]:
            commands.append(index + 256 - settings["bias"])
    assert commands == [image.img[resolved["menu/PostSaveSettings.id"]["rva"]]]
    assert commands == [0x1a if path.parent.name == "client-26430625" else 0x1e]
    print(path.parent.name, "Session Mode save switch and poster agree:", hex(commands[0]))
    missing = [k for k in part["symbols"] if not resolved[k]["ok"]]
    if missing:
        # A changed tile layout cannot enable even if one of the two offsets still matched.
        assert path.parent.name in {"client-27054636", "client-26430625"}, (path, missing)
        if "@menu/TileRow" in missing:
            assert not features["ui.play_tiles"]
        if set(missing) & set(part["features"]["ui.menu_sessions"]["symbols"]):
            assert not features["ui.menu_sessions"]
        print(path.parent.name, "unavailable:", ", ".join(missing), features)
        return
    assert features["ui.play_tiles"]
    assert features["ui.menu_sessions"]
    values = {k: {n for n, _ in r.const_votes[k]} for k in part["constants"]}
    assert all(len(v) == 1 for v in values.values()), values
    nums = {k: next(iter(v)) for k, v in values.items()}
    assert nums["menu/text.length"] == 1026
    assert len({v for k, v in nums.items() if "/cmd." in k}) == 5
    print(path.parent.name, len(part["symbols"]), "probes", len(nums), "captures")
    r = Resolver(image, client)
    for key in ("ui/PlaySelectTile.PictureCall", "ui/PlaySelectMenu.TileFocusCall", "ui/PlaySelectMenu.TileSizeCall", "ui/PlaySelectMenu.JoinTileSizeCall",
                "ui/PlaySelectMenu.SessionStarterTileCall", "ui/PregameMainMenu.PlayEntryCall", "ui/Image", "ui/PregameCommand"):
        assert r.resolve(key), (key, path)
    a = r.symbols["ui/PlaySelectTile.PictureCall"]["rva"]
    assert image.img[a] == 0xe8 and a + 5 + struct.unpack_from("<i", image.img, a + 1)[0] == r.symbols["ui/Image"]["rva"]
    if "27410447" in str(path):
        # Check both variant sizes against the consumer independently of the posters.
        at, = image.find("0F B6 02 48 8B F2 83 C0 FE 48 8B F9 3D 96 00 00 00")
        program = image.img[at:at + 160]
        i = program.index(bytes.fromhex("41 0f b6 84 02"))
        variants, = struct.unpack_from("<I", program, i + 5)
        offsets, = struct.unpack_from("<I", program, i + 13)

        def dispatch(name):
            index = image.img[variants + nums["menu/cmd." + name] - 2]
            dest, = struct.unpack_from("<I", image.img, offsets + 4 * index)
            return image.img[dest:dest + 48]

        assert bytes.fromhex("48 8d 42 02") in dispatch("password")
        assert bytes.fromhex("0f b7 80 00 04 00 00") in dispatch("password")
        assert bytes.fromhex("0f 10 42 01") in dispatch("join")
        assert bytes.fromhex("0f b7 42 21") in dispatch("join")
        print("menu sessions: target and password variants checked in pregame dispatch")


for arg in sys.argv[1:]:
    verify(Path(arg))
