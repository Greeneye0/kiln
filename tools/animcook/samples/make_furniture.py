#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes small test furniture as glTF 2.0, no game data: a chest with a lid, a door with one leaf and a gate with two.

    python3 tools/animcook/samples/make_furniture.py chest|door|gate OUT.glb [--gltf]          (--gltf: .gltf with an embedded buffer)
    python3 tools/animcook/samples/make_furniture.py mod DIR                                    (a mod's folder with all three and their recipe)

Boxes on a few joints, facing +Z, y up, metres. The door is the size of the game's own wooden one and its Hinge is where that one's leaf hangs:
(0.75, 1.516, 0) with no rotation, the leaf towards -X. The gate's hinges are where
Prop_Door_Large_Steel_Crafted hangs its leaves: start from that one (visual.like). Animations: Shut, then for the chest Lift, Lifted, Lower, and for the
door and the gate Push, Pushed, PullBack (to the front) and Pull, Pulled, PushBack (to the back).

managed/tests/Kiln.Blocks.Tests/Fixtures/furniture is the folder "mod" writes, cooked by animcook (without the glTF files and the cook report): what Kiln.Blocks
reads of a cook is tested on a real one.
"""
import json
import struct
import sys
from pathlib import Path

import make_golem as M

LID_DEG, LEAF_DEG = -100.0, 90.0
OPEN_S, CLOSE_S, DOOR_S = 1.0, 0.5, 1.3

# joints: name, parent, translation; boxes: joint, centre, half size (metres, in the model's space); swings: joint, axis
CHEST = {"joints": [("Root", None, (0, 0, 0)), ("Lid", "Root", (0, 0.6, -0.35))],
         "boxes": [("Root", (0, 0.3, 0), (0.6, 0.3, 0.35)), ("Lid", (0, 0.7, 0), (0.6, 0.1, 0.35))],
         "swings": [("Lid", 0, 1.0)]}
DOOR = {"joints": [("Root", None, (0, 0, 0)), ("Hinge", "Root", (0.75, 1.516, 0)), ("Handle", "Hinge", (-1.5, -0.3, 0.1))],
        "boxes": [("Root", (0.95, 1.3, 0), (0.1, 1.3, 0.15)), ("Root", (-0.95, 1.3, 0), (0.1, 1.3, 0.15)),
                  ("Hinge", (0.02, 1.2885, 0), (0.85, 1.25, 0.08)), ("Handle", (-0.75, 1.216, 0.1), (0.04, 0.1, 0.04))],
        "swings": [("Hinge", 1, 1.0)]}
GATE = {"joints": [("Root", None, (0, 0, 0)), ("HingeL", "Root", (1.75, 1.75, 0)), ("HingeR", "Root", (-1.75, 1.75, 0))],
        "boxes": [("HingeL", (0.88, 1.6, 0), (0.85, 1.5, 0.1)), ("HingeR", (-0.88, 1.6, 0), (0.85, 1.5, 0.1))],
        "swings": [("HingeL", 1, 1.0), ("HingeR", 1, -1.0)]}
KINDS = {"chest": CHEST, "door": DOOR, "gate": GATE}


def build(kind):
    spec, w = KINDS[kind], M.Writer()
    names = [j[0] for j in spec["joints"]]
    node_of = {n: i + 1 for i, n in enumerate(names)}  # node 0: the mesh
    nodes, at = [{"name": kind, "mesh": 0, "skin": 0}], {}
    for n, parent, t in spec["joints"]:
        node = {"name": n, "translation": [float(x) for x in t]}
        kids = [node_of[c[0]] for c in spec["joints"] if c[1] == n]
        nodes.append(dict(node, children=kids) if kids else node)
        at[n] = tuple(a + b for a, b in zip(at[parent], t)) if parent else tuple(map(float, t))
    P, N, J, index = [], [], [], []
    for joint, c, h in spec["boxes"]:
        for nx, corners in M._box():
            base = len(P)
            P += [tuple(c[i] + s[i] * h[i] for i in range(3)) for s in corners]
            N += [nx] * 4
            J += [(names.index(joint), 0, 0, 0)] * 4
            index += [base, base + 1, base + 2, base, base + 2, base + 3]
    pack = lambda fmt, rows: b"".join(struct.pack(fmt, *r) for r in rows)  # noqa: E731
    attrs = {"POSITION": w.add(pack("<3f", P), 5126, "VEC3", len(P), 34962, [min(p[i] for p in P) for i in range(3)], [max(p[i] for p in P) for i in range(3)]),
             "NORMAL": w.add(pack("<3f", N), 5126, "VEC3", len(N), 34962), "JOINTS_0": w.add(pack("<4H", J), 5123, "VEC4", len(J), 34962),
             "WEIGHTS_0": w.add(pack("<4f", [(1.0, 0.0, 0.0, 0.0)] * len(P)), 5126, "VEC4", len(P), 34962)}
    tris = w.add(struct.pack(f"<{len(index)}H", *index), 5123, "SCALAR", len(index), 34963)
    binds = w.add(pack("<16f", [(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, *(-x for x in at[n]), 1) for n in names]), 5126, "MAT4", len(names))

    def anim(name, a, b, seconds):
        samplers, channels = [], []
        for joint, axis, sign in spec["swings"]:
            turn = lambda deg: M.euler(*(deg * sign if i == axis else 0.0 for i in range(3)))  # noqa: E731
            times = w.add(w.floats([0.0, seconds / 2, seconds]), 5126, "SCALAR", 3, None, [0.0], [seconds])
            samplers.append({"input": times, "output": w.add(w.floats(turn(a) + turn((a + b) / 2) + turn(b)), 5126, "VEC4", 3), "interpolation": "LINEAR"})
            channels.append({"sampler": len(samplers) - 1, "target": {"node": node_of[joint], "path": "rotation"}})
        return {"name": name, "samplers": samplers, "channels": channels}

    anims = [anim("Shut", 0, 0, 0.1)]
    if kind == "chest":
        anims += [anim("Lift", 0, LID_DEG, OPEN_S), anim("Lifted", LID_DEG, LID_DEG, 0.1), anim("Lower", LID_DEG, 0, CLOSE_S)]
    else:
        anims += [anim("Push", 0, LEAF_DEG, DOOR_S), anim("Pushed", LEAF_DEG, LEAF_DEG, 0.1), anim("PullBack", LEAF_DEG, 0, DOOR_S),
                  anim("Pull", 0, -LEAF_DEG, DOOR_S), anim("Pulled", -LEAF_DEG, -LEAF_DEG, 0.1), anim("PushBack", -LEAF_DEG, 0, DOOR_S)]
    doc = {"asset": {"version": "2.0", "generator": "kiln tools/animcook samples"}, "scene": 0, "scenes": [{"nodes": [0, node_of["Root"]]}], "nodes": nodes,
           "meshes": [{"name": kind, "primitives": [{"attributes": attrs, "indices": tris}]}],
           "skins": [{"joints": [node_of[n] for n in names], "inverseBindMatrices": binds, "skeleton": node_of["Root"]}],
           "animations": anims, "bufferViews": w.views, "accessors": w.accessors, "buffers": [{"byteLength": len(w.blob)}]}
    return doc, bytes(w.blob)


def write(path, kind, as_gltf=False):
    M.save(path, *build(kind), as_gltf)


WAYS = {"front": ("push", "pushed", "pullBack"), "back": ("pull", "pulled", "pushBack")}
LIDS = {"shut": "Shut", "lift": "Lift", "lifted": "Lifted", "lower": "Lower"}
SWINGS = {"shut": "Shut", "push": "Push", "pushed": "Pushed", "pullBack": "PullBack", "pull": "Pull", "pulled": "Pulled", "pushBack": "PushBack"}


def recipe():
    """The cook steps of the three: rigs chestRig, doorRig, gateRig and graphs chestLid, doorSwing, gateSwing."""
    steps = []
    for kind, leaf in (("chest", None), ("door", "Hinge"), ("gate", {"FootL": "HingeL", "FootR": "HingeR"})):
        rig, at = f"{kind}Rig", lambda c, kind=kind: f"{kind}-{c}"
        way = lambda c, at=at: {"open": at(c[0]), "opened": at(c[1]), "close": at(c[2])}  # noqa: E731
        f = {"kind": "lid", "closed": at("shut"), "lid": way(("lift", "lifted", "lower"))} if leaf is None else \
            {"kind": "door", "closed": at("shut"), "leaf": leaf, **{w: way(c) for w, c in WAYS.items()}}
        steps += [{"op": "skeleton", "name": rig, "gltf": f"{kind}.glb"},
                  {"op": "clips", "skeleton": rig, "gltf": f"{kind}.glb", "clips": {at(c): {"animation": a} for c, a in (LIDS if leaf is None else SWINGS).items()}},
                  {"op": "graph", "name": "chestLid" if leaf is None else f"{kind}Swing", "skeleton": rig, "furniture": f}]
    return {"format": 1, "tool": "animcook", "steps": steps}


def write_mod(folder, mod="furniture-fixture"):
    root = Path(folder)
    (root / "assets").mkdir(parents=True, exist_ok=True)
    (root / "kiln.mod.json").write_text(json.dumps({"id": mod, "version": "1.0.0", "side": "both", "clients": "mod"}, indent=2) + "\n")
    (root / "assets/cook.json").write_text(json.dumps(recipe(), indent=2) + "\n")
    for kind in KINDS:
        write(root / f"assets/{kind}.glb", kind)


if __name__ == "__main__":
    if sys.argv[1] == "mod":
        write_mod(sys.argv[2])
    else:
        write(sys.argv[2], sys.argv[1], "--gltf" in sys.argv)
