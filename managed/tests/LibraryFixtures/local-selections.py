#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check each selection against a fresh offline profile, then remove the source from view."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import zipfile

def kiln(*args, expect=0):
    cli = "kiln.exe" if sys.platform == "win32" else "kiln"
    result = subprocess.run([TOOLS / cli, "library", "--json", *args],
                            capture_output=True, text=True, check=False)
    if result.returncode != expect:
        raise RuntimeError(f"{args} returned {result.returncode}\n{result.stdout}\n{result.stderr}")
    return json.loads(result.stdout)


def reject_broken_entry(path, target, owner, fault):
    # A changed approval digest alone cannot catch a badly built assembly.
    # Give the altered copy its own valid lock and ask for a fresh preview.
    alternate = TOOLS / f"{owner}-{fault}"
    alternate.mkdir()
    document = json.loads(path.read_bytes())
    args = ["install", *target, "--lock", alternate / path.name]
    for row in document["sources"]:
        args.extend(["--source", row["label"]])
        source, copy = path.parent / row["path"], alternate / row["path"]
        if row["id"] != owner:
            shutil.copyfile(source, copy)
            continue
        with zipfile.ZipFile(source) as old, zipfile.ZipFile(copy, "x") as new:
            entry = json.loads(old.read("kiln.mod.json"))["entryAssembly"]
            assert entry in old.namelist()
            for name in old.namelist():
                payload = old.read(name)
                if fault == "broken-code" and name == entry:
                    payload = b"broken code"
                if fault == "wrong-type" and name == "kiln.mod.json":
                    manifest = json.loads(payload)
                    manifest["entryType"] = "Community.MissingMod"
                    payload = json.dumps(manifest).encode("utf8")
                new.writestr(name, payload)
        row["sha256"] = hashlib.sha256(copy.read_bytes()).hexdigest()
    (alternate / path.name).write_text(json.dumps(document), encoding="utf8")
    plan = kiln(*args)
    assert not plan["imagesChecked"]
    refusal = kiln(*args, "--confirm", plan["confirmation"], expect=1)
    assert owner in refusal["error"]["message"].lower(), refusal
    if fault == "wrong-type":
        assert "entryType" in refusal["error"]["message"], refusal


def exercise(path, index):
    document = json.loads(path.read_bytes())
    sources = document["sources"]
    workspace = TOOLS / f"work-{index}"
    profile = kiln("init", "--workspace", workspace, "--name", f"Review {index}")["profile"]
    target = ["--workspace", workspace, "--profile", profile]
    selection = ["install", *target, "--lock", path]
    for row in sources:
        archive = path.parent / row["path"]
        assert hashlib.sha256(archive.read_bytes()).hexdigest() == row["sha256"]
        selection.extend(["--source", row["label"]])
    before = kiln(*selection)
    assert before["target"] == dict(api=kiln("checker", "--verify-bundle")["api"], format=1, binding=1)
    assert not any("Test binding" in message for message in before["warnings"])
    assert before["restartRequired"] and not before["runtimeVerified"] and not before["imagesChecked"]
    assert len(before["selection"]) == len(sources) == len(before["order"])
    assert set(before["order"]) == {s["id"] for s in sources}
    for row, pinned in zip(before["selection"], sorted(sources, key=lambda s: s["id"]), strict=True):
        assert row["id"] == pinned["id"] and row["version"] == pinned["version"]
        assert row["archiveSha256"] == pinned["sha256"] and row["previous"] is None
        assert row.get("registryInput") == pinned.get("registryInput")
        if "registryInput" in pinned:
            code = pinned["registryInput"]["kind"] == "contributor"
            assert any(("runs mod code" if code else "Data-only") in s for s in row["requiredBy"])
    bad = kiln(*selection, "--confirm", "wrong", expect=1)
    assert "confirmation" in bad["error"]["message"]
    if any(row["id"] == "rates" for row in sources):
        reject_broken_entry(path, target, "rates", "broken-code")
        reject_broken_entry(path, target, "rates", "wrong-type")
    if any(row["id"] == "ledger" for row in sources):
        reject_broken_entry(path, target, "market", "wrong-type")
        reject_broken_entry(path, target, "shop", "wrong-type")
    assert kiln(*selection) == before
    done = kiln(*selection, "--confirm", before["confirmation"])
    assert done["target"] == before["target"] and done["warnings"] == before["warnings"]
    assert done["imagesChecked"] and done["restartRequired"] and not done["runtimeVerified"]
    assert done["generation"] == before["generation"] + 1 and done["order"] == before["order"]
    repeat = kiln(*selection)
    assert not repeat["restartRequired"] and repeat["confirmation"] != before["confirmation"]
    assert "confirmation" in kiln(*selection, "--confirm", before["confirmation"], expect=1)["error"]["message"]
    same = kiln(*selection, "--confirm", repeat["confirmation"])
    assert not same["restartRequired"] and same["generation"] == done["generation"]
    hidden = path.parent.with_name(path.parent.name + "-detached")
    path.parent.rename(hidden)
    try:
        verified = kiln("verify", *target, "--mode", document["mode"])
        assert verified["target"] == before["target"] and verified["warnings"] == before["warnings"]
        assert verified["order"] == done["order"] and verified["generation"] == done["generation"]
        assert verified["imagesChecked"] and not verified["runtimeVerified"]
    finally:
        hidden.rename(path.parent)
    summary = dict(lock=str(path.relative_to(OUT)), mode=document["mode"], target=done["target"], order=done["order"],
                   generation=done["generation"], imagesChecked=True, runtimeVerified=False)
    print("PASS", summary, flush=True)
    return summary


if __name__ == "__main__":
    TOOLS, OUT = map(Path, sys.argv[1:])
    locks = sorted(OUT.rglob("*.lock.json"))
    assert len(locks) == 8, locks
    report = [exercise(lock, index) for index, lock in enumerate(locks)]
    (OUT / "verified.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf8")
