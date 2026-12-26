#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks of the client-only mixer anchors and the dedicated server boundary."""
from pathlib import Path
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[4] / "tools/sigport"))
from peimg import Image
from sides import compose
from sigdb_check import Resolver

doc = next(d for name, d, _ in compose("client") if name == "audio.json")
symbols, constants, features = Resolver(Image(sys.argv[1]), doc).run()
for name, result in symbols.items():
    if not result["ok"]:
        print(name, result)
# Check the nine anchors against the recorded build, including rel32 captures.
import json
records = Path(__file__).resolve().parents[4] / "sigdb/builds/client"
record = json.loads(next(records.glob("189a2b130a91*.json")).read_text())
for name in ("MixVoice", "QueueAudio", "UpdateLoads", "BusLookup", "SceneLookup", "CacheIndex",
             "SoundClock", "RetainSample", "ReleaseSample"):
    key = f"audio/{name}"
    assert symbols[key]["rva"] == int(record["symbols"][key], 16), key
assert features["audio.mixer"]
expected = dict(clip=8, cache=0x2bb8, capacity=0x2bc8, values=0x2bf8, status=4, bus=0x18, list=0x18,
                count=0x20, flags=4, started=0x1d0, command_voice=0x10, command_bus=0x14,
                head=0x2a300, instances=0x2a310, next=8, container=0x30, store=0x118, entries=0x60)
for name, offset in expected.items():
    assert constants["audio/mix." + name]["value"] == offset, name
assert not any("audio.mixer" in d.get("features", {}) for _, d, _ in compose("server"))
print(f"mixer sigdb: 9 anchors and {len(expected)} fields verified, no sound service on server")
