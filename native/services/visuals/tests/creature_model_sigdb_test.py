#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Real-binary qualification of kiln.visuals' creature model change (visuals.creature_model and
visuals.creature_model_loading) on every archived client build.

1. tools/sigport/sigdb_check.py --fptool: every symbol resolves, every captured field has the value read from the
   game's code, the second tap's site contract matches, and it sits exactly where attachment hiding does.
2. Breaking one pattern turns off only the feature that needs it: the loading fields only the wait for the load, the
   tap or the jump target only the model change (attachment hiding stays).
"""

from __future__ import annotations

import copy
import hashlib
import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[4]
KILN_OUT = Path(os.environ.get("KILN_OUT", ROOT / "native/build"))
TOOLS_SIGPORT = ROOT / "tools/sigport"
sys.path.insert(0, str(TOOLS_SIGPORT))
import sides as sigsides  # noqa: E402

BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
DEFS = ROOT / "sigdb/symbols/client.json"
# build: (sha256, the scene renderer's place in RenderScene: outline/scene.renderer)
BUILDS = {
    26430625: ("5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77", 0x98),
    27054636: ("9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c", 0xA0),
    27063612: ("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d", 0xA0),
    27093864: ("12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33", 0xA0),
    27234833: ("598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6", 0xA0),
    27410447: ("189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478", 0xA0),
}
CONSTANTS = {
    "visuals/drm.component": 0x78,
    "visuals/drm.scene": 0xE0,  # a signed byte: [rbp-0x20]
    "visuals/inst.model": 0x108,
    "visuals/model.guid": 0x18,
    "visuals/model.ready": 0x14,
    "visuals/scene.models": 0x18,
    "visuals/model.refs": 0x10,
    "visuals/model.mesh": 0x68,
    "visuals/models.meshes": 0x16448,
    "visuals/meshes.stride": 0xD0,
    "visuals/meshes.entries": 0x198,
    "visuals/meshes.generation": 0x12,
    "visuals/meshes.loads": 0x13,
    "visuals/meshes.waiting": 0x200,
    "visuals/meshes.error": 0x14,
}
FEATURES = ("visuals.creature_model", "visuals.creature_model_loading", "visuals.attachment_draw")


def ensure_fptool() -> Path:
    out = subprocess.check_output(
        ["bash", str(TOOLS_SIGPORT / "fptool/build.sh")], env={**os.environ, "KILN_OUT": str(KILN_OUT)}, text=True
    ).strip().splitlines()[-1]
    p = Path(out)
    assert p.is_file(), f"fptool not built: {p}"
    return p


def check(fptool: Path, defs: Path, exe: Path) -> dict:
    with tempfile.NamedTemporaryFile("w+", suffix=".json") as out:
        subprocess.run(
            ["python3", "-I", str(TOOLS_SIGPORT / "sigdb_check.py"), "--fptool", str(fptool), "--json", out.name,
             str(defs), str(exe)],
            check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        return json.loads(Path(out.name).read_text())


def broken(fptool: Path, exe: Path, symbol: str) -> dict:
    defs = copy.deepcopy(sigsides.merged(DEFS))
    find = defs["symbols"][symbol]["find"][0]
    find["pattern"] = "FF FF FF FF FF FF FF FF FF FF"
    find.pop("offset", None)
    with tempfile.NamedTemporaryFile("w", suffix=".json") as f:
        json.dump(defs, f)
        f.flush()
        return check(fptool, Path(f.name), exe)["features"]


def main() -> int:
    fptool = ensure_fptool()
    tested = 0
    for build, (sha, renderer) in BUILDS.items():
        exe = BIN / f"client-{build}/enshrouded.exe"
        if not exe.is_file():
            print(f"SKIP client {build}: binary not present")
            continue
        got_sha = hashlib.sha256(exe.read_bytes()).hexdigest()
        assert got_sha == sha, f"{exe}: sha256 {got_sha} != {sha}"
        report = check(fptool, DEFS, exe)
        for feature in ("visuals.creature_model", "visuals.creature_model_loading"):
            for symbol in sigsides.merged(DEFS)["features"][feature]["symbols"]:
                assert report["symbols"].get(symbol, {}).get("ok"), f"{build}: {symbol}: {report['symbols'].get(symbol)}"
        for name, want in {**CONSTANTS, "outline/scene.renderer": renderer}.items():
            got = report["constants"].get(name, {})
            assert got.get("ok") and got.get("value") == want, f"{build}: {name}: {got}, expected {want:#x}"
        for feature in FEATURES:
            assert report["features"].get(feature) is True, f"{build}: {feature} off"
        site = report["sites"].get("visuals/CreatureModelDraw", {})
        assert site.get("verdict") == "match", f"{build}: CreatureModelDraw site contract: {site}"
        at = report["symbols"]["visuals/CreatureModelDraw"]["rva"]
        assert at == report["symbols"]["visuals/AttachmentHideCall"]["rva"], f"{build}: the two taps are apart"
        jump = report["symbols"]["visuals/ModelChanged"]["rva"]
        assert 0 < at - jump < 0x100, f"{build}: ModelChanged {jump:#x} isn't just before the tap {at:#x}"
        tested += 1
        print(f"PASS client {build}: tap {at:#x}, jump {jump:#x}")
    assert tested, "no client binary on disk"

    latest = BIN / "client-27410447/enshrouded.exe"
    if latest.is_file():
        off = broken(fptool, latest, "visuals/MeshUpload")
        assert not off["visuals.creature_model_loading"] and off["visuals.creature_model"] and off["visuals.attachment_draw"]
        for symbol in ("visuals/CreatureModelDraw", "visuals/ModelChanged"):
            off = broken(fptool, latest, symbol)
            assert not off["visuals.creature_model"], f"breaking {symbol} left the model change on"
            assert off["visuals.attachment_draw"], f"breaking {symbol} turned attachment hiding off"
        print("PASS mutations")
    print(f"creature_model_sigdb_test: PASS ({tested} client builds)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
