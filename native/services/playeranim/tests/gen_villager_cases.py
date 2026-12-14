#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The Python side of kiln.playeranim's villager-merge host test (run.sh): runs the reference (tools/animcook/anicook/villagergraph.py)
on the inputs of its Python tests and writes the inputs and the reference's outputs for test_villager.cpp to compare with the C++ port,
byte for byte and report for report.

    python3 -I gen_villager_cases.py --out DIR [--villager FILE.bin --player FILE.bin [--types FILE.json]]

DIR gets villager-cases.json and the graphs and type dumps it names. --villager, --player: the game's two graphs (game data: read by path,
the copies and the merged graph stay in DIR), for the real-graph case; --types: a type dump of the game's exe (default: the bundled
layouts, tools/animcook/types/anim-types.json).
"""
import argparse
import copy
import json
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[3]
sys.path[:0] = [str(REPO / "tools" / "animcook"), str(REPO / "tools" / "animcook" / "tests"), str(REPO / "tools" / "kfc"), str(REPO / "tools" / "modelcook")]

import test_villagergraph as TV  # noqa: E402  (the synthetic villager and player graphs of the Python tests)
from anicook import villagergraph as VG  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

BUNDLED = REPO / "tools" / "animcook" / "types" / "anim-types.json"


class Out:
    def __init__(self, d):
        self.dir = d
        d.mkdir(parents=True, exist_ok=True)
        self.cases = []
        self.n = 0

    def file(self, name, data):
        if data is None:
            return None
        (self.dir / name).write_bytes(data)
        return name

    def case(self, name, villager, player, types=TV.TYPES, types_file=None):
        out, rep = VG.merge(villager, player, types)
        self.n += 1
        i = self.n
        self.cases.append({"name": name, "villager": self.file(f"v{i}.bin", villager), "player": self.file(f"p{i}.bin", player),
                           "types": types_file or str(BUNDLED), "merged": self.file(f"m{i}.bin", out), "report": rep,
                           "entered": VG.entry_ids(out, types) if out is not None else []})
        return rep


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True, type=Path)
    ap.add_argument("--villager", type=Path)
    ap.add_argument("--player", type=Path)
    ap.add_argument("--types", type=Path)
    a = ap.parse_args()
    o = Out(a.out)
    v, p = TV.Villager(), TV.Player()
    vraw, praw = v.raw(), p.raw()
    o.case("synthetic", vraw, praw)
    o.case("native sprint", TV.Villager(with_sprint=True).raw(), praw)
    o.case("game sprint on Run's entry", TV.Villager(run_takes_sprint=True).raw(), praw)
    o.case("one global transition left", TV.Villager(fill=TV.A.MAX_GLOBAL - 5).raw(), praw)
    o.case("Main full", TV.Villager(fill=TV.A.MAX_GLOBAL - 4).raw(), praw)
    w = TV.Villager()
    w.value_of(w.n.nid("s.Run"))["debugName"] = "Run_Gone"
    o.case("Run state missing", w.raw(), praw)
    w = TV.Villager()
    w.value_of(w.n.nid("sel.Run"))["selectA"] = {"value": w.female}
    o.case("Walk/Run gender mismatch", w.raw(), praw)
    w = TV.Villager()
    w.value_of(w.n.nid("p.Idle"))["input"] = {"value": w.n.nid("sel.Walk")}
    o.case("Walk selector shared", w.raw(), praw)
    w = TV.Villager()
    w.value_of(w.n.nid("p.Idle"))["input"] = {"value": w.n.nid("sel.Run")}
    o.case("Run selector shared", w.raw(), praw)
    w = TV.Villager()
    for nm in ("Walk", "Run"):
        w.value_of(w.n.nid(f"sel.{nm}"))["selectA"] = {"value": w.female}
    o.case("gender selector on the plain female bool", w.raw(), praw)
    q = TV.Player()
    q.value_of(q.n.nid("s.sprint"))["debugName"] = "Sprint_Gone"
    o.case("Sprint state missing", vraw, q.raw())
    q = TV.Player()
    q.value_of(q.n.nid("clip.sprint.unarmed"))["animationGenderAlternative"] = TV.ZERO
    o.case("Sprint clip lacks female", vraw, q.raw())
    w = TV.Villager()
    w.value_of(w.n.nid("c.Run"))["parameterHash"] = {"value": TV.FAMILY}
    o.case("Run entry not state input", w.raw(), praw)
    q = TV.Player()
    q.value_of(q.n.nid("s.stun"))["debugName"] = "Stun_Gone"
    o.case("a state not found", vraw, q.raw())
    o.case("a style not found", vraw, TV.Player(skip=("Attack_Hammer_FullBody",)).raw())
    q = TV.Player()
    q.value_of(q.n.nid("sm.ov"))["debugName"] = "SM_Other"
    o.case("no overlay machine", vraw, q.raw())
    o.case("another skeleton", TV.Villager(skeleton=TV.G.derive("game", "skeleton", "other")).raw(), praw)
    o.case("the villager enters on an id already", TV.Villager(extra_ids=("Hit",)).raw(), praw)
    q = TV.Player()
    q.value_of(q.n.nid("s.tools.mine"))["debugName"] = "Mine_Gone"
    o.case("the harvest state not found", vraw, q.raw())
    o.case("the villager's own Sleep beside the tools' Sleep", TV.Villager(extra_ids=("Sleep",)).raw(), praw)
    o.case("the villager enters on a harvest id already", TV.Villager(extra_ids=("MineOre",)).raw(), praw)
    w = TV.Villager()
    x = next(n for n in w.n.nodes if n["value"]["id"]["value"] == w.n.nid("lean"))
    x["value"]["id"] = {"value": TV.Player().n.nid("clip.hit.sword")}
    o.case("an id taken", w.raw(), praw)
    o.case("an entry not on the state input", vraw, TV.Player(entry_of_hit=lambda n: n.id_equals("c.hit", TV.FAMILY, TV.sid("Hit"))).raw())
    w = TV.Villager()
    w.value["usedInputIds"]["parameterIds"].append({"value": 1})
    o.case("usedInputIds not the rule", w.raw(), praw)
    q = TV.Player()
    q.value_of(q.n.nid("p.hit"))["input"] = {"value": 0x12345678}
    o.case("a dangling reference", vraw, q.raw())
    o.case("no sync pair outside", vraw, TV.Player(sync_outside=False).raw())
    o.case("not a graph", b"\x01\x02", praw)
    o.case("a player graph that is not one", vraw, b"\x00" * 7)
    o.case("no villager graph", None, praw)
    o.case("no player graph", vraw, None)
    t = copy.deepcopy(TV.TYPES)
    rec = t.get(VG.GRAPH_TYPE)
    rec["fields"] = [f for f in rec["fields"] if f["name"] != "idParameters"]
    tf = a.out / "types-no-idParameters.json"
    tf.write_text(json.dumps(t.dump))
    o.case("a field missing", vraw, praw, types=t, types_file=str(tf))
    real = ""
    if a.villager and a.player:
        types = TypeDb(json.loads(a.types.read_text())) if a.types else TV.TYPES
        rep = o.case("the game's graphs", a.villager.read_bytes(), a.player.read_bytes(), types=types, types_file=str(a.types) if a.types else None)
        real = f", the game's graphs: {rep['graph']}"
    (a.out / "villager-cases.json").write_text(json.dumps({"cases": o.cases}, indent=1))
    print(f"villager cases: {len(o.cases)}{real} -> {a.out}")


if __name__ == "__main__":
    main()
