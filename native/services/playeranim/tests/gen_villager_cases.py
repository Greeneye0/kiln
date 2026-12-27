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
from anicook import playergraph as PG, villagergraph as VG  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

BUNDLED = REPO / "tools" / "animcook" / "types" / "anim-types.json"


class Out:
    def __init__(self, d):
        self.dir = d
        d.mkdir(parents=True, exist_ok=True)
        self.cases = []
        self.states = []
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

    def state_case(self, name, graph, states, types=TV.TYPES, types_file=None):
        """Mods' states with "villagers" merged into `graph` (a combat merge's bytes) by the reference."""
        text, mod = TV.mod_states(states)
        out, rep = PG.merge(graph, types, [mod], TV.clip_facts, villagers=True)
        i = len(self.states) + 1
        self.states.append({"name": name, "graph": self.file(f"sg{i}.bin", graph), "types": types_file or str(BUNDLED), "text": text, "mod": "m",
                            "merged": self.file(f"sm{i}.bin", out), "report": rep,
                            "entered": VG.entry_ids(out, types) if out is not None else []})
        return rep


def state_cases(o, combat):
    """What test_villagergraph.py's States try, and more of the villagers' graph: nesting, poses in the stride, blends, the clock."""
    s, clips = TV.villager_state, {"1": "x", "-1": "y"}
    o.state_case("an attack", combat, {"swing": s("Attack_st1_01")})
    o.state_case("the block, by both names", combat, {"guard": s("Block_FullBody"), "guard2": s("SM_Main/Block_FullBody")})
    o.state_case("a pose like parry", combat, {"draw": s("Parry_FullBody", kind="pose"), "aim": s("SM_Main/Parry_FullBody", kind="pose")})
    o.state_case("neighbours of the player's graph only", combat,
                 {"a": s("Run"), "b": s("Stun_Start_FullBody"), "c": s("Nothing_At_All"), "d": s("Hit_FullBody"), "e": s("Attack_st1_01")})
    o.state_case("every state refused", combat, {"c": s("Nothing_At_All")})
    o.state_case("more states than the combat machine has global transitions for", combat,
                 {f"p{i:02d}": s("Parry_FullBody", kind="pose") for i in range(40)})
    o.state_case("an attack machine filled", combat, {f"q{i:02d}": s("Attack_st1_01") for i in range(40)})
    o.state_case("poses in the stride beside the others", combat,
                 {"a": s("Parry_FullBody", kind="pose", sync=True), "b": s("Parry_FullBody", kind="pose", sync=True),
                  "c": s("Parry_FullBody", kind="pose"), "d": s("Attack_st1_01")})
    o.state_case("a blend and a pose on the clock", combat,
                 {"sway": {"kind": "pose", "like": "Parry_FullBody", "villagers": True, "blend": {"input": "side", "clips": clips}},
                  "rise": s("Parry_FullBody", kind="pose", timed=True)})


def already_cases(o, vraw, praw, types=TV.TYPES, types_file=None, attack="Attack_st1_01", name=""):
    """Rule 8: a copy that holds Kiln's moves already, as it is, with states of its own, and with a part of the moves gone."""
    s = TV.villager_state
    combat = VG.merge(vraw, praw, types)[0]
    o.case(f"a copy that holds Kiln's moves{name}", combat, praw, types=types, types_file=types_file)
    theirs = PG.merge(combat, types, [TV.mod_states({"cut": s(attack), "hail": s("Parry_FullBody", kind="pose")}, "a")[1]], TV.clip_facts, villagers=True)[0]
    o.case(f"a copy that holds Kiln's moves and states of its own{name}", theirs, praw, types=types, types_file=types_file)
    if name:
        return o.state_case(f"into a copy that holds Kiln's moves and states of its own{name}", theirs, {"swing": s(attack), "guard": s("Block_FullBody")},
                            types=types, types_file=types_file)
    o.state_case("into a copy that holds Kiln's moves and states of its own", theirs, {"swing": s(attack), "guard": s("Block_FullBody")})
    sprint = VG.merge(TV.Villager(with_sprint=True).raw(), praw, types)[0]
    o.case("a copy that holds Kiln's moves, native sprint", sprint, praw)

    def broken(what, change):
        value = TV.decode(combat)
        change(value, {n["value"]["id"]["value"]: n["value"] for n in value["nodeDefinitions"]})
        value["usedInputIds"]["parameterIds"] = [{"value": x} for x in VG.used_rule([n["value"] for n in value["nodeDefinitions"]])]
        assert o.case(f"a copy that holds Kiln's moves, {what}", TV.encode(value), praw)["graph"] == "off", what

    def without(role):
        def change(value, by):
            value["nodeDefinitions"] = [n for n in value["nodeDefinitions"] if n["value"]["id"]["value"] != VG.node_id(role)]
        return change

    stun = lambda by: next(v for v in by.values() if v["type"] == "StateMachineState" and v["debugName"] == "Stun_FullBody")
    machine = lambda by: by[VG.node_id("machine")]
    for role in ("machine", "list", "layer"):
        broken(f"without {role}", without(role))
    broken("the wrapper out of Main", lambda value, by: next(v for v in by.values() if v["type"] == "StateMachine" and v["debugName"] == "Main")["states"].pop())
    broken("an id off the list", lambda value, by: by[VG.node_id("list")]["values"].pop())
    broken("the stun out of the machine", lambda value, by: machine(by)["states"].remove(stun(by)["id"]))
    broken("the layer over nothing", lambda value, by: by[VG.node_id("layer")].update(layer=copy.deepcopy(by[VG.node_id("layer")]["base"])))
    broken("the stun entered on another node", lambda value, by: next(e for e in machine(by)["globalTransitions"] if e["toState"] == stun(by)["id"]).update(
        conditionNode={"value": VG.node_id("list")}))
    changed = TV.decode(combat)  # its own walk: the combat moves are whole without Kiln's
    for n in changed["nodeDefinitions"]:
        if n["value"]["type"] == "SelectPoseByBool" and n["value"]["inputB"]["value"] == VG.node_id("walkrun.b"):
            n["value"]["inputB"] = copy.deepcopy(next(x["value"]["id"] for x in changed["nodeDefinitions"] if x["value"]["type"] == "SampleAnimationClip"))
    assert o.case("a copy that holds Kiln's moves and a walk of its own", TV.encode(changed), praw)["graph"] == "merged"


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
    cyclic = TV.Player()
    key = cyclic.n.nid("c.melee")
    cyclic.value_of(key)["entries"][0]["value"] = key
    assert o.case("cyclic entry", vraw, cyclic.raw())["graph"] == "off"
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
    state_cases(o, VG.merge(vraw, praw, TV.TYPES)[0])
    numbered = TV.Villager(number=True).raw()
    o.case("a number node of its own", numbered, praw)
    s = TV.villager_state
    o.state_case("poses on the clock", VG.merge(numbered, praw, TV.TYPES)[0],
                 {"rise": s("Parry_FullBody", kind="pose", timed=True), "fall": s("Parry_FullBody", kind="pose", loop=False), "swing": s("Attack_st1_01")})
    already_cases(o, vraw, praw)
    t = copy.deepcopy(TV.TYPES)
    rec = t.get(VG.GRAPH_TYPE)
    rec["fields"] = [f for f in rec["fields"] if f["name"] != "idParameters"]
    tf = a.out / "types-no-idParameters.json"
    tf.write_text(json.dumps(t.dump))
    o.case("a field missing", vraw, praw, types=t, types_file=str(tf))
    real = ""
    if a.villager and a.player:
        types = TypeDb(json.loads(a.types.read_text())) if a.types else TV.TYPES
        tf = str(a.types) if a.types else None
        rep = o.case("the game's graphs", a.villager.read_bytes(), a.player.read_bytes(), types=types, types_file=tf)
        real = f", the game's graphs: {rep['graph']}"
        combat = VG.merge(a.villager.read_bytes(), a.player.read_bytes(), types)[0]
        if combat is not None:
            s = TV.villager_state
            rep = o.state_case("the game's graphs", combat, {
                "swing": s("Attack_Sword_Shield_01"), "guard": s("Block_FullBody"), "draw": s("Parry_FullBody", kind="pose"),
                "ride": s("SM_Main/Parry_FullBody", kind="pose", sync=True), "rise": s("Parry_FullBody", kind="pose", timed=True),
                "sway": {"kind": "pose", "like": "Parry_FullBody", "villagers": True, "blend": {"input": "side", "clips": {"1": "x", "-1": "y"}}}},
                types=types, types_file=tf)
            already_cases(o, a.villager.read_bytes(), a.player.read_bytes(), types, tf, "Attack_Sword_Shield_01", ", the game's graphs")
            real += ", mods' states: " + ", ".join(f"{x['name']} {x['status']}" + (f" ({x['reason']})" if x["status"] != "live" else "")
                                                   for x in rep["states"])
    (a.out / "villager-cases.json").write_text(json.dumps({"cases": o.cases, "states": o.states}, indent=1))
    print(f"villager cases: {len(o.cases)}, {len(o.states)} with mods' states{real} -> {a.out}")


if __name__ == "__main__":
    main()
