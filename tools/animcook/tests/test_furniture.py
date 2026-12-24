# SPDX-License-Identifier: MIT
"""The "furniture" form of a graph step: the states, edges, slots and sidecar of a lid and of a door, played by a small evaluator of the
game's rules, and every refusal. No game files. `python3 -m unittest discover -s tools/animcook/tests -v`."""
import contextlib
import copy
import hashlib
import io
import json
import math
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from test_animcook import GRAPH, ROOT, TYPES
from anicook import clips as C, furniture as F, graphgen as G, recipe as R
from kfc.animgraph import STATE_INPUT, fnv_guid
from kfc.blob import Decoder

import make_furniture  # noqa: E402  (tests/test_animcook puts samples/ on the path)

SHUT, FRONT, BACK = (fnv_guid(F.STATES[k]) for k in ("shut", "front", "back"))
LID = {"kind": "lid", "closed": "shut", "lid": {"open": "lift", "opened": "lifted", "close": "lower"}}
DOOR = {"kind": "door", "closed": "shut", "leaf": "Hinge", "front": {"open": "push", "opened": "pushed", "close": "pullBack"},
        "back": {"open": "pull", "opened": "pulled", "close": "pushBack"}}
CLIPS = {"chest": {"shut": "Shut", "lift": "Lift", "lifted": "Lifted", "lower": "Lower"},
         "door": {"shut": "Shut", "push": "Push", "pushed": "Pushed", "pullBack": "PullBack", "pull": "Pull", "pulled": "Pulled", "pushBack": "PushBack"}}
CLIPS["gate"] = CLIPS["door"]


class Cooked:
    """A cooked lid or door: its graph value, its sidecar and the files."""

    def __init__(self, root):
        self.root = root / "assets"
        self.side = json.loads((self.root / "cooked/swing.graph.json").read_text())
        self.value = Decoder(TYPES).decode(TYPES.get(GRAPH), (self.root / "cooked/graph_swing.bin").read_bytes())
        self.nodes = {n["value"]["id"]["value"]: n["value"] for n in self.value["nodeDefinitions"]}
        self.machine = next(n for n in self.nodes.values() if n["type"] == "StateMachine")
        self.states = {i["value"]: self.nodes[i["value"]] for i in self.machine["states"]}
        self.edges = [self.nodes[i["value"]] for i in self.machine["transitions"]]
        self.entry = self.states[self.machine["entryState"]["value"]]

    def clip(self, state):
        return self.nodes[self.nodes[state["poseResult"]["value"]]["input"]["value"]]

    def holds(self, edge, value):
        c = self.nodes.get(edge["conditionNode"]["value"])
        if c is None:
            return False
        assert c["parameterHash"]["value"] == STATE_INPUT
        return value in ([v["value"] for v in c["values"]] if "values" in c else [c["value"]["value"]])

    def play(self, inputs):
        """The states passed through for [(seconds, state id)]: an edge is taken when its id is set, an automatic one when the clip ends."""
        at, left, trace = self.entry, 0.0, [self.entry["debugName"]]
        for seconds, value in inputs:
            left_in = seconds
            while True:
                edge = next((e for e in self.edges if self.states[e["fromState"]["value"]] is at and not e["autoTransition"] and self.holds(e, value)), None)
                auto = next((e for e in self.edges if self.states[e["fromState"]["value"]] is at and e["autoTransition"]), None)
                if edge is None and auto is not None and left <= left_in:
                    left_in -= left
                    edge = auto
                if edge is None:
                    left -= left_in
                    break
                at = self.states[edge["toState"]["value"]]
                left = self.clip(at)["animationDuration"]
                trace.append(at["debugName"])
        return trace


class Base(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def recipe(self, kind, furniture, where=None, clips=None, **more):
        root = where or self.root
        (root / "assets").mkdir(parents=True, exist_ok=True)
        (root / "kiln.mod.json").write_text('{"id": "furniture-test"}')
        make_furniture.write(root / "assets/model.glb", kind)
        doc = {"format": 1, "tool": "animcook", "steps": [
            {"op": "skeleton", "name": "rig", "gltf": "model.glb"},
            {"op": "clips", "skeleton": "rig", "gltf": "model.glb", "clips": clips or {k: {"animation": a} for k, a in CLIPS[kind].items()}},
            dict({"op": "graph", "name": "swing", "skeleton": "rig", "furniture": furniture}, **more)]}
        path = root / "assets/cook.json"
        path.write_text(json.dumps(doc))
        return path

    def cook(self, *a, where=None, **k):
        rep = R.Run(self.recipe(*a, where=where, **k), TYPES).run(update_manifest=True)
        self.assertTrue(rep["ok"], rep)
        return Cooked(where or self.root)

    def refused(self, kind, furniture, pattern, **k):
        with self.assertRaisesRegex(R.RecipeError, pattern):
            R.Run(self.recipe(kind, furniture, **k), TYPES).run()
        self.assertFalse((self.root / "assets/cooked/swing.graph.json").exists())


class Lid(Base):
    def test_opens_stays_open_and_closes(self):
        c = self.cook("chest", LID)
        self.assertEqual(["closed", "lid.open", "lid.opened", "lid.close", "closed"], c.play([(1, SHUT), (5, FRONT), (5, SHUT)]))
        self.assertEqual("closed", c.entry["debugName"])
        self.assertEqual({"shut", "lid"}, set(c.side["states"]))
        self.assertEqual({"lid": F.STATES["lid"]}, c.side["furniture"]["ways"])
        self.assertEqual({}, c.side["furniture"]["leaf"])

    def test_shut_in_the_middle_of_the_opening_ends_closed(self):
        c = self.cook("chest", LID)
        self.assertEqual(["closed", "lid.open", "lid.opened", "lid.close", "closed"], c.play([(0.2, FRONT), (9, SHUT)]))

    def test_the_games_quick_deposit_layer_goes_over_it(self):
        c = self.cook("chest", LID, layers=[{"name": "drop", "mode": "additive", "reference": "shut", "clip": "lower", "overlay": "0x33b60461"}])
        self.assertEqual({"drop": "0x33b60461"}, c.side["overlays"])


class Door(Base):
    def test_both_ways_with_their_own_close(self):
        c = self.cook("door", DOOR)
        self.assertEqual(["closed", "front.open", "front.opened", "front.close", "closed", "back.open", "back.opened", "back.close", "closed"],
                         c.play([(5, FRONT), (5, SHUT), (5, BACK), (5, SHUT)]))
        self.assertEqual({SHUT, FRONT, BACK}, {int(s["id"], 16) for s in c.side["states"].values()})
        self.assertEqual({SHUT, FRONT, BACK}, {x["value"] for x in c.value["usedInputIds"]["parameterIds"]})

    def test_a_shut_missed_between_two_evaluations_still_ends_at_the_side_the_game_names(self):
        c = self.cook("door", DOOR)
        self.assertEqual(["closed", "front.open", "front.opened", "front.close", "closed", "back.open", "back.opened"], c.play([(5, FRONT), (9, BACK)]))

    def test_one_way_only(self):
        one = {k: v for k, v in DOOR.items() if k != "back"}
        c = self.cook("door", one)
        self.assertEqual(["closed"], c.play([(5, BACK)]))
        self.assertEqual({"front": F.STATES["front"]}, c.side["furniture"]["ways"])

    def test_the_leaf_is_the_slot_the_game_moves_the_solid_part_with(self):
        c = self.cook("door", DOOR)
        self.assertEqual({"Chest": "Hinge"}, c.side["slotJoints"])
        self.assertEqual(1, c.value["slotBoneIndexMapping"][G.SLOTS.index("Chest")])
        leaf = c.side["furniture"]["leaf"]["Chest"]
        self.assertEqual([-0.75, 1.516, 0.0], leaf["position"])  # glTF (0.75, 1.516, 0): the game's x is mirrored
        self.assertEqual([0, 0, 0, 1], [abs(round(x, 4)) for x in leaf["rotation"]])

    def test_a_double_door_has_two_leaves(self):
        c = self.cook("gate", dict(DOOR, leaf={"FootL": "HingeL", "FootR": "HingeR"}))
        self.assertEqual({"FootL": "HingeL", "FootR": "HingeR"}, c.side["slotJoints"])
        self.assertEqual({"FootL", "FootR"}, set(c.side["furniture"]["leaf"]))

    def test_blends(self):
        c = self.cook("door", dict(DOOR, blend=2))
        self.assert_blends(c, 2.0)
        self.assertTrue(any("blend" in w and "longer than" in w for w in c.side["warnings"]), c.side["warnings"])
        # the default is held in a short clip as well, and nobody asked for it: no warning
        self.assertFalse(any("blend" in w for w in self.cook("door", DOOR, where=self.root / "default").side["warnings"]))

    def assert_blends(self, c, blend):
        """The ways a state starts take the blend; the way out of a clip that plays once takes at most the clip."""
        for e in c.edges:
            clip = c.clip(c.states[e["fromState"]["value"]])
            self.assertAlmostEqual(min(blend, clip["animationDuration"]) if e["autoTransition"] else blend, e["duration"], places=4)

    def test_long_blend_warns_instead_of_refusing(self):
        c = self.cook("door", dict(DOOR, blend=120), where=self.root / "long")
        self.assert_blends(c, 120.0)
        self.assertTrue(any("blend" in w and "60" in w for w in c.side["warnings"]), c.side["warnings"])
        for bad_blend in (-1, True, float("nan"), float("inf")):
            with self.subTest(blend=bad_blend):
                self.refused("door", dict(DOOR, blend=bad_blend), r"furniture\.blend:")

    def test_a_leaf_that_stands_still_warns_and_cooks(self):
        c = self.cook("door", dict(DOOR, leaf="Root"))
        self.assertEqual({"Chest": "Root"}, c.side["slotJoints"])
        self.assertTrue(any("Root stands still in front.open" in w and "stays solid" in w for w in c.side["warnings"]), c.side["warnings"])


class Sidecar(Base):
    def test_names_every_resource_with_its_hash(self):
        c = self.cook("door", DOOR)
        entries = {(e["type"], e["guid"]): e["file"] for e in json.loads((c.root / "assets.json").read_text())["entries"]}
        parts = c.side["furniture"]["resources"]
        self.assertEqual(["graph", "skeleton", "clip shut", "clip push", "clip pushed", "clip pullBack", "clip pull", "clip pulled", "clip pushBack"],
                         [p["role"] for p in parts])
        for p in parts:
            self.assertEqual(p["sha256"], hashlib.sha256((c.root / entries[p["type"], p["guid"]]).read_bytes()).hexdigest())

    def test_the_source_hash_is_of_the_authors_files_only(self):
        a = self.cook("door", DOOR).side["furniture"]["source"]
        other = self.root / "another folder"
        self.recipe("door", DOOR, where=other)
        path = other / "assets/cook.json"
        doc = json.loads(path.read_text())
        (other / "assets/src").mkdir()
        shutil.move(other / "assets/model.glb", other / "assets/src/door.glb")
        for st in doc["steps"]:
            st["comment"] = "no game sees this"
            if "gltf" in st:
                st["gltf"] = "src/door.glb"
        doc["inputs"] = {"wood": {"type": "keen::RenderTexture", "guid": "00000000-0000-0000-0000-00000000000a"}}
        path.write_text(json.dumps(doc))
        self.assertTrue(R.Run(path, TYPES).run(update_manifest=True)["ok"])
        self.assertEqual(a, Cooked(other).side["furniture"]["source"])

    def test_the_source_hash_follows_the_leaf_the_clips_and_the_file(self):
        seen = {self.cook("door", DOOR).side["furniture"]["source"]}
        cases = [dict(furniture=dict(DOOR, leaf="Handle")), dict(furniture=dict(DOOR, blend=0.1)),
                 dict(furniture=DOOR, clips=dict({k: {"animation": a} for k, a in CLIPS["door"].items()}, pushed={"animation": "Pulled"}))]
        for i, case in enumerate(cases):
            c = self.cook("door", case.pop("furniture"), where=self.root / str(i), **case)
            seen.add(c.side["furniture"]["source"])
        self.assertEqual(4, len(seen))

    def test_the_source_hash_is_not_of_line_ends_or_of_the_order_of_steps(self):
        def source(folder, newline, turn=lambda steps: steps):
            root = self.root / folder / "assets"
            root.mkdir(parents=True)
            (root.parent / "kiln.mod.json").write_text('{"id": "furniture-test"}')
            make_furniture.write(root / "door.gltf", "door", as_gltf=True)
            text = json.dumps(json.loads((root / "door.gltf").read_text()), indent=1)
            (root / "door.gltf").write_bytes(text.replace("\n", newline).encode())
            clips = [{"op": "clips", "skeleton": "rig", "gltf": "door.gltf", "clips": {k: {"animation": a}}} for k, a in CLIPS["door"].items()]
            steps = [{"op": "skeleton", "name": "rig", "gltf": "door.gltf"}, *turn(clips), {"op": "graph", "name": "swing", "skeleton": "rig", "furniture": DOOR}]
            (root / "cook.json").write_bytes(json.dumps({"format": 1, "tool": "animcook", "steps": steps}, indent=1).replace("\n", newline).encode())
            self.assertTrue(R.Run(root / "cook.json", TYPES).run(update_manifest=True)["ok"])
            return Cooked(root.parent).side["furniture"]["source"]
        unix = source("unix", "\n")
        self.assertEqual(unix, source("windows", "\r\n"))
        self.assertEqual(unix, source("another order", "\n", lambda steps: steps[::-1]))

    def test_every_clip_counts_whatever_its_name(self):
        def source(folder, animation):
            clips = dict({k: {"animation": a} for k, a in CLIPS["door"].items() if k != "push"}, comment={"animation": animation, "comment": folder})
            return self.cook("door", dict(DOOR, front=dict(DOOR["front"], open="comment")), where=self.root / folder, clips=clips).side["furniture"]["source"]
        self.assertEqual(source("a", "Push"), source("b", "Push"))
        self.assertNotEqual(source("c", "Push"), source("d", "Pull"))

    def test_poses_that_do_not_meet_are_told(self):
        clips = dict({k: {"animation": a} for k, a in CLIPS["door"].items()}, pushed={"animation": "Pulled"})
        c = self.cook("door", DOOR, clips=clips)
        self.assertTrue(any("push ends and pushed starts" in w and "Hinge is 180.0 degrees" in w for w in c.side["warnings"]), c.side["warnings"])
        self.assertEqual([], self.cook("door", DOOR, where=self.root / "good").side["warnings"])


class Fixture(Base):
    """What Kiln.Blocks' tests read (managed/tests/Kiln.Blocks.Tests/Fixtures/furniture) is what this cook writes today. Not compared byte for byte: the
    last bit of a sampled rotation may differ between machines, which is why a server and its players compare the source hash."""

    def test_the_committed_cook_is_todays(self):
        kept = ROOT.parents[1] / "managed/tests/Kiln.Blocks.Tests/Fixtures/furniture"
        make_furniture.write_mod(self.root)
        self.assertTrue(R.Run(self.root / "assets/cook.json", TYPES).run(update_manifest=True)["ok"])
        for rel in ("kiln.mod.json", "assets/cook.json"):
            self.assertEqual((self.root / rel).read_text(), (kept / rel).read_text().replace("\r\n", "\n"), rel)
        for name in ("chestLid", "doorSwing", "gateSwing"):
            mine, theirs = (json.loads((d / f"assets/cooked/{name}.graph.json").read_text()) for d in (self.root, kept))
            for side in (mine, theirs):
                for part in side["furniture"]["resources"]:
                    del part["sha256"]
            self.assertEqual(mine, theirs, name)


class Helpers(Base):
    def test_clips_made_by_helpers_give_the_same_lids_and_doors(self):
        """The clips come from helper processes or one after the other (test_clip_jobs.py); the graph and what it says of the poses are made of either."""
        got = []
        for jobs in ("1", "3"):
            shutil.rmtree(self.root / "assets", ignore_errors=True)
            make_furniture.write_mod(self.root)
            by_the_cook = mock.patch.object(C, "make_clip", **({"wraps": C.make_clip} if jobs == "1" else {"side_effect": AssertionError("made by the cook, not by a helper")}))
            with mock.patch.dict(os.environ, KILN_COOK_JOBS=jobs), by_the_cook, contextlib.redirect_stdout(io.StringIO()) as said:
                rep = R.Run(self.root / "assets/cook.json", TYPES).run(update_manifest=True)
            self.assertTrue(rep["ok"], rep)
            got.append((rep, said.getvalue(), {f.relative_to(self.root).as_posix(): f.read_bytes() for f in sorted(self.root.rglob("*")) if f.is_file()}))
        self.assertEqual(got[0], got[1])
        self.assertIn("assets/cooked/doorSwing.graph.json", got[0][2])


class Docs(Base):
    def test_the_recipe_of_the_guide_cooks_as_written(self):
        text = (ROOT.parents[1] / "docs/kiln/modding/world-blocks.md").read_text(encoding="utf-8").partition("### A lid and a door of your own")[2]
        doc = json.loads(text.partition("```json\n")[2].partition("```")[0])
        (self.root / "assets").mkdir()
        (self.root / "kiln.mod.json").write_text('{"id": "furniture-test"}')
        make_furniture.write(self.root / "assets/door.glb", "door")
        (self.root / "assets/cook.json").write_text(json.dumps(doc))
        self.assertTrue(R.Run(self.root / "assets/cook.json", TYPES).run(update_manifest=True)["ok"])
        side = json.loads((self.root / "assets/cooked/doorSwing.graph.json").read_text())
        self.assertEqual([], side["warnings"])
        # the place the guide names for the game's wooden door, in glTF's axes
        self.assertIn("**(0.75, 1.516, 0)**", text)
        self.assertEqual([-0.75, 1.516, 0.0], side["furniture"]["leaf"]["Chest"]["position"])
        lid = json.loads("{" + text.partition("A chest's graph step is shorter: `")[2].partition("`")[0] + "}")["furniture"]
        clips = {"box-shut": {"animation": "Shut"}, "box-lift": {"animation": "Lift"}, "box-up": {"animation": "Lifted"}, "box-drop": {"animation": "Lower"}}
        self.assertEqual("lid", self.cook("chest", lid, where=self.root / "chest", clips=clips).side["furniture"]["kind"])


class Refused(Base):
    def test_missing_parts_are_named(self):
        def without(spec, *path):
            spec = copy.deepcopy(spec)
            at = spec
            for k in path[:-1]:
                at = at[k]
            del at[path[-1]]
            return spec
        for kind, spec, pattern in [
                ("chest", without(LID, "closed"), r"furniture\.closed: missing"),
                ("chest", without(LID, "lid"), r"furniture\.lid: missing"),
                ("chest", without(LID, "lid", "close"), r"furniture\.lid\.close: missing: the clip that closes"),
                ("door", without(DOOR, "leaf"), r"furniture\.leaf: missing: the joint"),
                ("door", without(DOOR, "back", "opened"), r"furniture\.back\.opened: missing"),
                ("door", without(without(DOOR, "front"), "back"), r"furniture\.front: missing: a door opens"),
                ("door", without(DOOR, "kind"), r"furniture\.kind: None is not"),
                ("chest", dict(LID, leaf="Lid"), r"furniture\.leaf: not a field of a lid"),
                ("chest", dict(LID, front=LID["lid"]), r"furniture\.front: not a field of a lid"),
                ("door", dict(DOOR, front=dict(DOOR["front"], slam="push")), r"furniture\.front\.slam: not a role"),
                ("door", dict(DOOR, leaf={"Trunk": "Hinge"}), r"furniture\.leaf\.Trunk: not a slot"),
                ("door", dict(DOOR, leaf="Wing"), r"furniture\.leaf: joint 'Wing' is not in the skeleton \(it has Root, Hinge, Handle"),
                ("door", dict(DOOR, blend=True), r"furniture\.blend: True is not"),
                ("door", dict(DOOR, front=dict(DOOR["front"], open="shove")), r"furniture\.front\.open: no clip 'shove'")]:
            with self.subTest(pattern):
                self.refused(kind, spec, pattern)

    def test_clips_that_never_end_or_walk_away(self):
        clips = {k: {"animation": a} for k, a in CLIPS["door"].items()}
        self.refused("door", DOOR, r"front\.open: clip 'push' loops", clips=dict(clips, push={"animation": "Push", "loop": True}))
        self.refused("door", DOOR, r"back\.close: clip 'pushBack' has root motion", clips=dict(clips, pushBack={"animation": "PushBack", "rootMotion": True}))

    def test_one_way_to_say_the_states(self):
        for key, value in (("states", {"a": {"clip": "shut"}}), ("raw", "graph.json"), ("entry", "shut"), ("flightRoles", {}),
                           ("feet", {"legs": [["Root", "Lid"]]})):
            with self.subTest(key):
                self.refused("chest", LID, f"makes the states itself: leave out {key}", **{key: value})

    def test_a_layer_plays_always_or_with_an_overlay(self):
        self.refused("chest", LID, "layer 'drop' has \"states\", and a lid or a door has no states of your own",
                     layers=[{"name": "drop", "states": {"shut": {"clip": "lower"}}}])
        same = {"name": "drop", "mode": "additive", "reference": "shut", "clip": "lower", "overlay": "0x33b60461"}
        self.refused("chest", LID, "two layers are named 'drop'", layers=[same, same])
        self.refused("chest", LID, "a layer is an object with a \"name\", not 'drop'", layers=["drop"])


class Schema(Base):
    """schema/cook.schema.json, which editors and the launcher use, says the same."""

    def test_the_schema_has_the_fields_the_cook_reads(self):
        defs = json.loads((ROOT.parents[1] / "schema/cook.schema.json").read_text())["$defs"]
        f, way = defs["furniture"], defs["furnitureWay"]
        self.assertEqual({"comment", "kind", "closed", "leaf", "blend", *(w for ways in F.WAYS.values() for w in ways)}, set(f["properties"]))
        self.assertEqual(list(F.WAYS), f["properties"]["kind"]["enum"])
        self.assertEqual(F.DEFAULT_BLEND, f["properties"]["blend"]["default"])
        self.assertEqual({"comment", *F.ROLES}, set(way["properties"]))
        self.assertEqual(set(F.ROLES), set(way["required"]))


if __name__ == "__main__":
    unittest.main()
