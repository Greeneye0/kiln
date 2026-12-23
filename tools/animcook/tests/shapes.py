# SPDX-License-Identifier: MIT
"""Graphs of the sizes and kinds mods cook, so that a recipe without new keys keeps its bytes (test_animcook.py, Unchanged). The hashes there were made
with the animcook of 0.2.0-dev.33.27. This module imports no animcook: the caller hands in the modules, so an older copy can cook the same shapes."""
import hashlib

GRAPH = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"
SKELETON = "00000000-0000-0000-0000-00000000000a"
SLOTS = {"Head": "head", "Generic00": "spine", "Generic01": "hand_r"}


def _blend(clips, input="0x251ea4f4", **kw):
    return dict({"input": input, "clips": clips}, **kw)


def horse():
    """A ridden animal: thirty states, an eight way walk, gaits by speed, two chains, a hit flinch and a lean."""
    states = {
        "idle": {"engine": "Idle", "clip": "idle", "blendIn": 0.35},
        "idleCombat": {"engine": "IdleCombat", "clip": "alert", "blendIn": 0.35},
        "walk": {"engine": "Walk", "blendIn": 0.3, "blend": _blend({str(a): f"walk{a}" for a in (-180, -135, -90, -45, 0, 45, 90, 135)}, "moveDirection")},
        "run": {"engine": "Run", "blendIn": 0.2, "blend": _blend({"5.4": "canter_slow", "7.5": "canter", "9": "canter_fast"}, circular=False)},
        "sprint": {"engine": "Sprint", "blendIn": 0.3, "blend": _blend({"7.8": "gallop_slow", "12": "gallop"}, circular=False), "speed": 1.1},
        "fall": {"engine": "Fall", "clip": "fall", "loop": True, "blendIn": 0.2},
        "dead": {"engine": "Dead", "clip": "death", "blendIn": 0.1},
        "stagger": {"clip": "hit", "blendIn": 0.06},
        "trot": {"blendIn": 0.18, "blend": _blend({"2.8": "trot_slow", "6": "trot_fast"}, circular=False, smoothing=0.1)},
        "canter_off": {"blendIn": 0.2, "blend": _blend({"5.4": "canter_off_slow", "9": "canter_off_fast"}, circular=False)},
        "gallop_off": {"blendIn": 0.3, "blend": _blend({"7.8": "gallop_off_slow", "12": "gallop_off"}, "turn", circular=False, smoothing=-1)},
        "jump": {"clip": "jump", "blendIn": 0.12, "then": "jump_air"},
        "jump_air": {"clip": "fall", "blendIn": 0.2},
        "leap": {"clip": "leap", "blendIn": 0.12, "then": "leap_air", "thenBlend": 0.15},
        "leap_air": {"clip": "fall", "blendIn": 0.2},
    }
    for name, fade in (("turn_left", 0.25), ("turn_right", 0.25), ("rear", 0.12), ("kick", 0.08), ("land", 0.08), ("land_run", 0.1), ("land_run_off", 0.1),
                       ("stop", 0.14), ("stop_short", 0.14), ("rise", 0.05), ("alert", 0.35), ("idle_winded", 0.4), ("idle_look", 0.3), ("idle_graze", 0.3),
                       ("kneel", 0.5)):
        states[name] = {"clip": name, "blendIn": fade}
    layers = [{"name": "lean", "mode": "additive", "reference": "idle", "blend": _blend({"-1": "lean_left", "1": "lean_right"}, "leanYaw", circular=False)},
              {"name": "flinch", "overlay": "hit", "mode": "additive", "reference": "idle", "clip": "hit", "bones": ["spine", "head"]}]
    return {"states": states, "layers": layers, "slots": SLOTS}


def edge():
    """Thirty four looks, the most one machine holds: the horse and six more."""
    spec = horse()
    for i in range(6):
        spec["states"][f"more{i}"] = {"clip": "idle", "blendIn": 0.1 + 0.05 * i}
    return spec


def grouped_alike():
    """Above thirty four looks with one fade everywhere: nothing to give back."""
    states = {"idle": {"engine": "Idle", "clip": "idle"}}
    states.update({f"look{i}": {"clip": "alert"} for i in range(45)})
    return {"states": states, "entry": "idle"}


def grouped_by_fade():
    """Two groups, each of one fade, and the fades differ: nothing to give back either."""
    states = {"idle": {"engine": "Idle", "clip": "idle", "blendIn": 0.3}}
    states.update({f"look{i}": {"clip": "alert", "blendIn": 0.3 if i < 33 else 0.6} for i in range(45)})
    return {"states": states, "entry": "idle"}


def layered():
    """Every kind of layer a graph without "states" in a layer has: always, on an overlay, replacing and adding."""
    states = {"idle": {"engine": "Idle", "clip": "idle"}, "walk": {"engine": "Walk", "clip": "walk0"}, "jump": {"clip": "jump", "then": "jump_air"},
              "jump_air": {"clip": "fall"}}
    layers = [{"name": "tail", "mode": "override", "bones": ["spine"], "weight": 0.5, "loop": True,
               "blend": _blend({"-1": "lean_left", "1": "lean_right"}, "leanYaw", circular=False)},
              {"name": "flinch", "overlay": "hit", "mode": "override", "clip": "hit", "bones": ["arm_r"], "fadeIn": 0.1, "fadeOut": 0.2},
              {"name": "lean", "mode": "additive", "reference": "idle", "clip": "lean_left"}]
    return {"states": states, "layers": layers}


SHAPES = {"horse": horse, "edge": edge, "grouped_alike": grouped_alike, "grouped_by_fade": grouped_by_fade, "layered": layered}


def clips_of(G, spec):
    """Every clip a shape names, of lengths that differ and with the flags a clip can carry."""
    names = set()
    for st in list(spec["states"].values()) + list(spec.get("layers") or []):
        names.update([st["clip"]] if "clip" in st else st["blend"]["clips"].values())
        names.update([st["reference"]] if "reference" in st else [])
    return {n: {"guid": G.derive("m", "clip", n), "duration": 0.5 + (i % 5) * 0.25, "loop": i % 3 != 0, "rootMotion": i % 4 == 0, "events": i % 7 == 0,
                "rootRotation": i % 11 == 0} for i, n in enumerate(sorted(names))}


def cook(G, K, encoder, type_db, glb, name):
    """-> (the graph's bytes, its value, the cook's info)."""
    sk = K.from_gltf(glb)
    sk.guid = SKELETON
    spec = SHAPES[name]()
    value, info = G.Compiler("m", "g", spec, sk, clips_of(G, spec)).compile()
    return encoder(type_db).encode(type_db.get(GRAPH), value), value, info


def digest(raw):
    return hashlib.sha256(raw).hexdigest()
