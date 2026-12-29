# SPDX-License-Identifier: MIT
"""Reload the mod once the creature guards its waypoint, then ask the new instance about the same body."""
import json
import os


def interrupt(lab, who):
    mod = "move-along-lab"
    before = lab.do("command", who.name, line="walklab start", mod=mod, within_s=40)["START"]
    folder = lab.bench.folder / "kiln/control"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "walk.new").write_text(f"reload {mod}\n", encoding="utf-8")
    os.replace(folder / "walk.new", folder / "walk.cmd")
    answer = folder / "walk.result.json"
    lab.until("Kiln did not answer the reload", answer.is_file, 60)
    lab.settle(90)
    line = f"walklab check {before['body']} {before['serial']} {before['waypoint']}"
    after = lab.do("command", who.name, line=line, mod=mod, within_s=30)["CHECK"]
    return dict(before=before, after=after, ok=json.loads(answer.read_text(encoding="utf-8"))["ok"])
