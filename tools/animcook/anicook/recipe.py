# SPDX-License-Identifier: MIT
"""animcook's steps of a mod's assets/cook.json. Usage: docs/kiln/modding/animations.md; schema: schema/cook.schema.json.

    { "format": 1, "tool": "animcook", "out": "cooked", "mod": "my-mod",      // mod: default the id in the nearest kiln.mod.json
      "steps": [
        { "op": "skeleton", "name": "golem", "gltf": "src/golem.glb" },
        { "op": "clips", "skeleton": "golem", "gltf": "src/golem.glb",
          "clips": { "idle": { "animation": "Idle", "loop": true }, "slam": { "animation": "Slam", "rootMotion": true,
                     "events": [ { "at": 0.5, "noise": 8 }, { "at": 0.1, "foot": "left" } ] } } },
        { "op": "graph", "name": "golem", "skeleton": "golem", "slots": { "HandR": "hand_r" },
          "states": { "idle": { "engine": "Idle", "clip": "idle" }, "slam": { "clip": "slam", "blendIn": 0.1 } } }
      ] }

A graph step may instead take one of the game's graphs and add states to it (graphfrom.py; the graph is read from the game that cooks):

        { "op": "graph", "name": "brute", "skeleton": "@rig", "from": "@game",       // both inputs: the creature's skeleton and graph
          "add": { "throw": { "like": "Machine/State", "clip": "throw" } } }

Every GUID follows from <mod>:<kind>:<name> (the same rule as Kiln.Blocks), so a state's id is the same here and in C#. An input of
another tool's shape ("inputs": game resources by GUID) can name a game skeleton ("skeleton": "@id") or be overridden ("guid": "@id").

The cook needs no installed game unless a step names an input: new resources are the author's own. The outputs go to `out` (the mod's
assets/cooked folder or a folder in it; another place is refused: out_dir); next to each resource a JSON sidecar says what it holds
(`<name>.skeleton.json`, `<name>.graph.json`, `clips.json`). The report is written there too.
"""
import functools
import hashlib
import json
import math
import os
from pathlib import Path

from cook import pool  # tools/modelcook
from cook.gltf import external_buffers
from kfc import anim
from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.archive import ResourceKey
from kfc.blob import Decoder
from kfc.blobwrite import Encoder

from . import blocks as B, clipops as CO, clips as C, cookpaths as CP, feet as FT, furniture as F, graphgen as G, posestack as PS, retarget as RT, skeleton as K
from . import graphfrom as FR, playergraph as PG
from .gltfdoc import Doc

TOOL = "animcook"
OPS = ("skeleton", "clips", "graph")
KNOWN_TOOLS = ("modelcook", "soundcook", "animcook")
STEP_KEYS = {
    "skeleton": {"tool", "op", "comment", "name", "gltf", "skin", "root", "guid", "mode"},
    "clips": {"tool", "op", "comment", "skeleton", "gltf", "clips", "tolerance", "retarget"},  # gltf: needed by clips without "from"
    "graph": {"tool", "op", "comment", "name", "skeleton", "guid", "mode", "slots", "entry", "states", "layers", "raw", "flightRoles", "furniture", "feet",
              "from", "add"},
}
ADD_KEYS = {"like", "clip", "blendIn", "loop", "speed", "sync", "comment"}  # a state a graph step's "add" names
NOT_WITH_FROM = ("states", "layers", "entry", "slots", "raw", "flightRoles", "feet", "furniture")  # the game's graph has its own
CLIP_KEYS = {"animation", "loop", "rootMotion", "events", "guid", "mode", "tolerance", "comment"} | CO.KEYS
HIER = "keen::ModelHierarchyResource"
JOINT_ANIM = "keen::JointAnimation"
GRAPH = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"
ACTOR_SEQUENCE = "keen::actor::ActorSequenceResource"
USED_TYPES = (HIER, JOINT_ANIM, GRAPH, "keen::RootMotionAnimation", "keen::LveAnimation", "keen::AnimationSequenceContainer", "keen::SequenceResource",
              "keen::anim_graph::BoneMaskResource", FT.SETTINGS_TYPE)


class RecipeError(Exception):
    pass


def sha256(b):
    return hashlib.sha256(b).hexdigest()


def tool_of(doc, st):
    return st.get("tool", doc.get("tool", "modelcook"))


def made_source(name, raw, sk, rm, sequences):
    """A clip this recipe made, as the source of a later "from" and for the poses of a lid or a door (furniture.py). Its bytes are all that is kept until
    then: hundreds of decoded clips take a gigabyte."""
    return CO.Source(name, anim.parse(raw), sk, rm=CO.path_of(rm) if rm is not None else None, sequences=sequences)


def helpers_end(step):
    """For the clips step: whatever ends it, an error or Ctrl+C too, also ends the helper processes it started (self.farm)."""
    def run(self, st):
        self.farm = None
        try:
            return step(self, st)
        finally:
            if self.farm:
                self.farm.close()

    return run


def own_steps(doc):
    return [(i, st) for i, st in enumerate(doc.get("steps", [])) if tool_of(doc, st) == TOOL]


def other_tools(doc):
    return sorted({tool_of(doc, st) for st in doc.get("steps", [])} - {TOOL})


def report_name(doc):
    return "cook-report.json" if doc.get("tool", "modelcook") == TOOL else f"cook-report.{TOOL}.json"


def out_dir(recipe_path, doc, default="cooked"):
    """Where a recipe's cook writes: its "out", relative to the recipe. It is the mod's assets/cooked folder or a folder in it, by its spelling and
    with no link on the way (cookpaths, the same rule in every cook tool), or the recipe is refused. The cook asks this, not load."""
    try:
        return CP.out_dir(recipe_path, doc.get("out", default), default)
    except CP.Refused as e:
        raise RecipeError(f"{recipe_path}: {e}") from e


def load(path):
    p = Path(path)
    try:
        doc = json.loads(p.read_text())
    except (OSError, json.JSONDecodeError) as e:
        raise RecipeError(f"{p}: {e}") from e
    if doc.get("format") != 1:
        raise RecipeError(f"{p}: format {doc.get('format')!r}, expected 1")
    try:
        doc = B.add_to(doc, p)  # the animations and bodies of the mod's blocks/*.json
    except B.BlocksError as e:
        raise RecipeError(str(e)) from e
    for i, st in enumerate(doc.get("steps", [])):
        tl = tool_of(doc, st)
        if tl not in KNOWN_TOOLS and tl != "impact":
            raise RecipeError(f"step {i}: tool {tl!r} (known: {', '.join(KNOWN_TOOLS)})")
        if tl != TOOL:
            continue
        op = st.get("op")
        if op not in OPS:
            raise RecipeError(f"step {i}: op {op!r} (known: {', '.join(OPS)})")
        unknown = set(st) - STEP_KEYS[op]
        if unknown:
            raise RecipeError(f"step {i} ({op}): unknown keys {sorted(unknown)}")
        for k in {"skeleton": ("name", "gltf"), "clips": ("skeleton", "clips"), "graph": ("name", "skeleton")}[op]:
            if k not in st:
                raise RecipeError(f"step {i} ({op}): {k} missing")
        if op == "clips":
            if not isinstance(st["clips"], dict):
                raise RecipeError(f"step {i} (clips): clips is {{ name: clip }}")
            for nm, c in st["clips"].items():
                bad = set(c) - CLIP_KEYS
                if bad:
                    raise RecipeError(f"step {i}, clip {nm}: unknown keys {sorted(bad)}")
                try:
                    CO.check(nm, c)
                except CO.OpError as e:
                    raise RecipeError(f"step {i}, {e}") from e
            if "gltf" not in st and any("from" not in c for c in st["clips"].values()):
                raise RecipeError(f"step {i} (clips): gltf missing (only a step whose clips all have \"from\" needs none)")
        if op == "graph" and ("from" in st or "add" in st):
            check_from(i, st)
        elif op == "graph" and "furniture" in st:
            try:
                F.check(st)
            except G.GraphError as e:
                raise RecipeError(f"step {i} (graph): {e}") from e
        elif op == "graph" and not st.get("states") and "raw" not in st:
            raise RecipeError(f"step {i} (graph): states missing")
    return doc


def check_from(i, st):
    """A graph step's "from" and "add", as written."""
    where = f"step {i} (graph)"
    for k in ("from", "add"):
        if k not in st:
            raise RecipeError(f"{where}: {k} missing (\"from\" and \"add\" go together)")
    bad = [k for k in NOT_WITH_FROM if k in st]
    if bad:
        raise RecipeError(f"{where}: a graph \"from\" the game's takes no {', '.join(bad)}: it has its own")
    if not isinstance(st["from"], str) or not st["from"].startswith("@"):
        raise RecipeError(f"{where}: from: an input of the recipe, \"@name\"")
    if not isinstance(st["add"], dict) or not st["add"]:
        raise RecipeError(f"{where}: add is {{ name: state }}")
    for name, d in st["add"].items():
        if not isinstance(d, dict) or not all(isinstance(d.get(k), str) and d[k] for k in ("like", "clip")):
            raise RecipeError(f"{where}, state {name}: an object with \"like\" and \"clip\"")
        if set(d) - ADD_KEYS:
            raise RecipeError(f"{where}, state {name}: unknown keys {sorted(set(d) - ADD_KEYS)}")


def sources_of(doc, base):
    out = list(doc.get("blocksSources", []))
    for _, st in own_steps(doc):
        for k in ("gltf", "raw"):
            if k in st:
                out.append(str(st[k]))
        if "gltf" in st:  # and the .bin files its buffers are in
            out += external_buffers(base, str(st["gltf"]))
    return sorted(set(out))


def _only_materials(f):
    """A blocks/<stem>.materials.json as modelcook makes it from a glTF: no step of this tool comes from it."""
    try:
        return f.name.endswith(".materials.json") and not set(B.J.read(f)) - {"format", "comment", "materials"}
    except (OSError, ValueError, TypeError):
        return False


def needs_cook(path):
    p = Path(path)
    doc = load(p)
    out_dir(p, doc)
    if not own_steps(doc):
        return False
    rep = CP.fs_path(p.parent / doc.get("out", "cooked") / report_name(doc))
    if not rep.exists():
        return True
    try:
        r = json.loads(rep.read_text())
    except (OSError, ValueError):
        return True
    if not isinstance(r, dict) or r.get("recipe_sha256") != sha256(p.read_bytes()) or not r.get("ok"):
        return True
    if {i for i, _ in own_steps(doc)} - {st.get("step") for st in r.get("steps", []) if isinstance(st, dict)}:
        return True
    mod_dir = B.mod_dir_of(p) or p.parent.parent
    try:
        bodies = B.npc_bodies(mod_dir)
    except B.BlocksError:
        return True
    if bodies and not CP.fs_path(mod_dir / "assets/cooked/npc-bodies.v1.json").is_file():
        return True
    had = r.get("sources", {})
    if not isinstance(had, dict):
        return True
    # a file a cook reads now that the last one did not: a new blocks/*.json, a glTF's .bin. Not the material blocks modelcook made after that
    # cook's steps, but for an NPC body, whose rows count them (animcook.py cooks those again in the same run)
    had_norm = {k.replace("\\", "/"): h for k, h in had.items()}
    if any(s.replace("\\", "/") not in had_norm and (bodies or not _only_materials(p.parent / s)) for s in sources_of(doc, p.parent)):
        return True
    for src, h in had_norm.items():
        f = p.parent / src
        if not f.exists() or sha256(f.read_bytes()) != h:
            return True
    return any(not CP.matches(p.parent / o["file"], o["sha256"]) for o in r.get("outputs", []))


def mod_id(doc, recipe_path):
    if doc.get("mod"):
        return doc["mod"]
    for d in Path(recipe_path).resolve().parents:
        m = d / "kiln.mod.json"
        if m.exists():
            try:
                return B._manifest_id(d)
            except B.BlocksError as error:
                raise RecipeError(str(error)) from error
    raise RecipeError(f"{recipe_path}: no \"mod\" and no kiln.mod.json above it: ids need the mod's id")


class Run:
    def __init__(self, path, types, kfc=None):
        self.p = Path(path).absolute()   # cookpaths puts a relative path on the recipe's folder
        self.doc = load(self.p)
        out_dir(self.p, self.doc)
        self.dir = self.p.parent
        self.out = self.doc.get("out", "cooked")
        self.t, self.k = types, kfc
        self.dec, self.enc = Decoder(types, max_array=1 << 26), Encoder(types)
        self.mod = mod_id(self.doc, self.p)
        self.files, self.entries, self.reports = {}, [], []
        self.sidecars = set()
        self.skeletons, self.clips, self.inputs = {}, {}, {}
        self.legs_made, self.feet_settings = set(), {}  # skeletons the cook gave legs; solver name -> its settings
        self.side = {"format": 1, "tool": TOOL, "mod": self.mod, "clips": {}}
        for iid, spec in self.doc.get("inputs", {}).items():
            self.inputs[iid] = spec

    def game(self, why):
        if self.k is None:
            raise RecipeError(f"{why} reads the installed game, and none was found (--game)")
        return self.k

    def input_guid(self, ref, want_type):
        iid = ref[1:]
        if iid not in self.inputs:
            raise RecipeError(f"{ref}: no such input")
        spec = self.inputs[iid]
        if spec.get("type") != want_type:
            raise RecipeError(f"{ref} is a {spec.get('type')}, needs {want_type}")
        return spec["guid"]

    def emit(self, stem, type_name, guid, raw, mode="new"):
        rel = f"{self.out}/{stem}.bin"
        self.files[rel] = raw
        self.entries.append({"kind": "resource", "guid": guid, "type": type_name, "part": 0, "file": rel, "mode": mode})
        return rel

    def encode(self, type_name, value):
        t = self.t.get(type_name)
        raw = self.enc.encode(t, value)
        if self.enc.encode(t, self.dec.decode(t, raw)) != raw:
            raise RecipeError(f"{type_name} does not re-encode byte-identical")
        return raw

    def skeleton_step(self, st):
        name = st["name"]
        doc = Doc(self.dir / st["gltf"], sources=self.sidecars)
        sk = K.from_gltf(doc, skin=st.get("skin"), root=st.get("root"))
        guid = st.get("guid") or G.derive(self.mod, "skeleton", name)
        sk.guid = guid
        hung = self.legs_for(name, sk)
        raw = self.encode(HIER, sk.value(guid) if hung is None else FT.skeleton_value(sk, hung, guid))
        self.emit(f"{name}.skeleton", HIER, guid, raw, st.get("mode", "new"))
        self.files[f"{self.out}/{name}.skeleton.json"] = json.dumps((hung or sk).to_json(guid), indent=1).encode() + b"\n"
        self.skeletons[name] = sk  # as the model has it: clips, layers and slots say where joints stand in the body
        return {"op": "skeleton", "name": name, "guid": guid, "joints": len(sk), "hierarchyHash": f"0x{sk.hierarchy_hash:016x}", "bytes": len(raw), "ok": True}

    def legs_for(self, name, sk):
        """The skeleton with legs, when a graph of it has "feet" and its joints don't hang that way yet (feet.py); else None. The skeleton is one
        for all its graphs, so then every one of them makes the same legs."""
        graphs = [st for _, st in own_steps(self.doc) if st["op"] == "graph" and st.get("skeleton") == name]
        hung = first = None
        for st in graphs:
            if st.get("feet") is None:
                continue
            try:
                made = FT.legs_of(FT.read(st["feet"]), sk)
            except FT.FeetError as e:
                raise RecipeError(f"graph {st['name']}: {e}") from e
            if made is not None:
                if hung is not None and (made.parents, made.rest) != (hung.parents, hung.rest):
                    raise RecipeError(f"graph {st['name']}: its \"feet\" hang skeleton {name!r} otherwise than graph {first}'s: one skeleton has one set of legs")
                hung, first = made, st["name"]
        if hung is None:
            return None
        for st in graphs:
            if "raw" in st or st.get("feet") is None or FT.legs_of(FT.read(st["feet"]), sk) is None:
                raise RecipeError(f"graph {st['name']}: graph {first}'s \"feet\" hang the joints of skeleton {name!r} on each other, so every graph of it "
                                  "needs the same \"feet\" (\"legs\" and \"along\"; \"off\" may differ)" +
                                  (": a raw graph has none" if "raw" in st else
                                   ": a lid or a door takes none, give it a skeleton of its own" if "furniture" in st else ""))
        self.legs_made.add(name)
        return hung

    def skeleton_ref(self, ref):
        if isinstance(ref, str) and ref.startswith("@"):
            guid = self.input_guid(ref, HIER)
            k = self.game(f"skeleton {ref}")
            t = self.t.get(HIER)
            key = ResourceKey(guid, t["hash"], 0)
            if not k.has(key):
                raise RecipeError(f"{ref}: the installed game has no skeleton {guid}")
            return K.from_game(self.dec.decode(t, k.read(key)), guid)
        if ref not in self.skeletons:
            raise RecipeError(f"skeleton {ref!r} is not made by an earlier step (has {', '.join(self.skeletons) or 'none'})")
        return self.skeletons[ref]

    @helpers_end
    def clips_step(self, st):
        sk = self.skeleton_ref(st["skeleton"])
        authored = any("from" not in c for c in st["clips"].values())
        doc = Doc(self.dir / st["gltf"], sources=self.sidecars) if authored else None
        rt = self.retarget_plan(st, doc, sk) if doc is not None and st.get("retarget") is not None and st.get("retarget") is not False else None
        if doc is not None and rt is None and sk.source != "game":
            hint = " (animations of a rig of their own play on it with \"retarget\")"
            try:
                problems = K.from_gltf(doc, skin=None, root=sk.names[0] if sk.names[0] != K.SYNTHETIC_ROOT else None).compare(sk) if st["gltf"] else []
            except K.SkeletonError as e:
                raise RecipeError(f"{st['gltf']} does not fit skeleton {st['skeleton']}: {e}{hint}") from e
            if problems:
                raise RecipeError(f"{st['gltf']} does not fit skeleton {st['skeleton']}: " + "; ".join(problems[:6]) + hint)
        sources = self.__dict__.setdefault("clip_sources", {})  # clips this recipe made, as sources of a later "from"
        results = []
        farm, at = self.side_by_side(st, doc, sk, rt)
        total = sum(len(s["clips"]) for _, s in own_steps(self.doc) if s["op"] == "clips")
        for name, c in st["clips"].items():
            if total > 1:
                self.said = getattr(self, "said", 0) + 1
                print(f"animcook: clip {self.said} of {total}", flush=True)
            rm_cfg = c.get("rootMotion")
            if rm_cfg is True:
                rm_cfg = {}
            tol = dict(st.get("tolerance") or {}, **(c.get("tolerance") or {}))
            seqs = None  # SequenceResource values that followed a reworked clip
            try:
                if "from" in c:
                    raw, info, rm, lv, seqs = self.reworked_clip(name, c, sk, tol, rm_cfg)
                else:
                    made = farm.result(at[name]) if farm else None
                    raw, info, rm, lv = made or C.make_clip(doc, c.get("animation", name), sk, rt, c.get("loop"), tol, rm_cfg)
            except (C.ClipError, RT.RetargetError, CO.OpError) as e:
                raise RecipeError(f"clip {name}: {e}") from e
            ref = c.get("guid")
            override = isinstance(ref, str) and ref.startswith("@")
            if override:
                guid = self.input_guid(ref, JOINT_ANIM)
                mode = c.get("mode", "override")
            else:
                guid = ref or G.derive(self.mod, "clip", name)
                mode = c.get("mode", "new")
            self.emit(f"clip_{name}", JOINT_ANIM, guid, raw, mode)
            if rm is not None:
                self.emit(f"clip_{name}.rootmotion", "keen::RootMotionAnimation", guid, self.encode("keen::RootMotionAnimation", rm), mode)
                self.emit(f"clip_{name}.lve", "keen::LveAnimation", guid, self.encode("keen::LveAnimation", lv), mode)
                info["rootMotionEnd"] = rm["positions"][-1]
            events = c.get("events") or []
            seq_values = []
            if events:
                seq_values = [C.event_sequence_value(self.t, self.dec, f"anim_{name}", events, info["duration"],
                                                     id_of=lambda i: G.derive(self.mod, "clip-event", f"{name}.{i}"))]
            elif seqs:
                seq_values = [dict(s, name=f"anim_{name}") for s in seqs]
            if seq_values:
                sgs = []
                for si, seq in enumerate(seq_values):
                    sg = G.derive(self.mod, "notify", name if si == 0 else f"{name}.{si}")
                    self.emit(f"clip_{name}.events" + (f".{si}" if si else ""), "keen::SequenceResource", sg, self.encode("keen::SequenceResource", seq))
                    sgs.append(sg)
                self.emit(f"clip_{name}.notify", "keen::AnimationSequenceContainer", guid, self.encode("keen::AnimationSequenceContainer", {"sequences": sgs}), mode)
                info["events"] = sum(len(s["events"]) for s in seq_values)
            if "from" in c and override:
                self.neutral_siblings(name, guid, mode, rm is not None, bool(seq_values), info)
            e = info["errors"]
            limit = {"rotationDeg": 2.0, "position": 0.01, "scale": 0.01}
            if not all(math.isfinite(e[k]) for k in limit):
                raise RecipeError(f"clip {name}: its animation holds a number that is not finite")
            over = [f"{k} {e[k]:.4g} > {limit[k]:g}" for k in limit if e[k] > limit[k]]
            if over:
                info.setdefault("warnings", []).append(
                    f"clip {name}: compression error above known-to-work bounds ({', '.join(over)}): cooked as asked, "
                    "but joints may visibly drift (lower \"tolerance\" if unintentional)")
            rot = bool(rm_cfg and rm_cfg.get("rotation")) or (rm is not None and "from" in c and
                                                                 any(abs(q["y"]) > 1e-4 for q in rm["orientations"]))
            self.clips[name] = {"guid": guid, "duration": info["duration"], "loop": info["loop"], "rootMotion": rm is not None,
                                "rootRotation": rot, "events": bool(seq_values), "skeleton": sk.guid}
            self.side["clips"][name] = dict(self.clips[name], frames=info["frames"], bytes=info["bytes"])
            if any("ground" in e for e in events):
                self.clips[name]["groundSlots"] = sorted({str(e.get("slot", "Root")) for e in events if "ground" in e})
            sources[name] = functools.partial(made_source, name, raw, sk, rm, seq_values)  # decoded if something reads it (made_clip)
            results.append(dict(info, name=name, guid=guid, mode=mode, ok=True))
        out = {"op": "clips", "gltf": st.get("gltf"), "skeleton": sk.guid, "clips": results, "ok": True}
        if rt is not None:
            out["retarget"] = rt.report()
        return out

    def side_by_side(self, st, doc, sk, rt):
        """The step's clips that come from its glTF don't know of each other: helpers may make them (modelcook's cook/pool.py; KILN_COOK_JOBS). A clip
        "from" another is made here, in its turn, when that one is there. -> (the pool.Farm or None, {clip name: its job})."""
        try:
            wanted = pool.setting()
        except ValueError as e:
            raise RecipeError(str(e)) from e
        jobs, at = [], {}
        if doc is None or wanted == 1:
            return None, at
        try:
            for name, c in st["clips"].items():
                if "from" not in c:
                    rm_cfg = c.get("rootMotion")
                    jobs.append((c.get("animation", name), c.get("loop"), dict(st.get("tolerance") or {}, **(c.get("tolerance") or {})),
                                 {} if rm_cfg is True else rm_cfg))
                    at[name] = len(jobs) - 1
        except (TypeError, ValueError, AttributeError):
            return None, {}  # a clip that is not written as one: said in its turn
        from . import native as N
        self.farm = N.start(self.dir / st["gltf"], doc, sk, rt, jobs, wanted)
        if self.farm is not None:
            return self.farm, at
        if not wanted and len(jobs) < 8:  # a few clips are made sooner than helpers start
            return None, {}
        size = sum(map(len, doc.buffers))
        self.farm = pool.start(C.helper_clips, (str(self.dir / st["gltf"]), sk, rt), jobs, wanted, size, tool=TOOL, each=pool.PER_HELPER + size)
        return self.farm, at

    def made_clip(self, name):
        """A clip this recipe made, decoded: once, when the first "from" or lid or door asks for it."""
        src = self.clip_sources[name]
        if callable(src):
            src = self.clip_sources[name] = src()
        return src

    def clip_source(self, ref, sk):
        """A clip a "from" or a blend's "with" names: "@input" (one of the game's clips, with its root motion and events) or a clip this
        recipe made earlier."""
        sources = self.__dict__.setdefault("clip_sources", {})
        if not isinstance(ref, str) or not ref:
            raise RecipeError(f"{ref!r}: a clip is \"@input\" or the key of an earlier clip")
        if not ref.startswith("@"):
            if ref not in sources:
                raise RecipeError(f"no clip {ref!r}: name an input \"@...\" of type {JOINT_ANIM} or a clip an earlier entry or step made "
                                  f"(made so far: {', '.join(s for s in sources if not s.startswith('@')) or 'none'})")
            return self.made_clip(ref)
        key_of_source = f"{ref} {sk.guid}"  # a game clip is read for the skeleton that asks: its default pose fills what it leaves out
        if key_of_source in sources:
            return sources[key_of_source]
        guid = self.input_guid(ref, JOINT_ANIM)
        k = self.game(f"clip {ref}")
        ja = self.t.get(JOINT_ANIM)
        key = ResourceKey(guid, ja["hash"], 0)
        if not k.has(key):
            raise RecipeError(f"{ref}: the installed game has no clip {guid}")
        clip = anim.parse(k.read(key))
        rm = None
        rmt = self.t.get("keen::RootMotionAnimation")
        if k.has(ResourceKey(guid, rmt["hash"], 0)):
            rm = CO.path_of(self.dec.decode(rmt, k.read(ResourceKey(guid, rmt["hash"], 0))))
        seqs = []
        asc, srt = self.t.get("keen::AnimationSequenceContainer"), self.t.get("keen::SequenceResource")
        if k.has(ResourceKey(guid, asc["hash"], 0)):
            for sg in self.dec.decode(asc, k.read(ResourceKey(guid, asc["hash"], 0))).get("sequences", []):
                if k.has(ResourceKey(sg, srt["hash"], 0)):
                    seqs.append(self.dec.decode(srt, k.read(ResourceKey(sg, srt["hash"], 0))))
        src = CO.Source(ref, clip, sk, rm=rm, sequences=seqs)
        sources[key_of_source] = src
        return src

    def rig_plan(self, name, c, src, dst):
        """"retarget" of a "from" clip: its own skeleton paired with the step's. Between two game skeletons, joints of the same name are those
        whose stored name hashes match: their j<index> names say nothing across skeletons."""
        cfg = dict(c["retarget"]) if isinstance(c.get("retarget"), dict) else {}
        a, b = getattr(src, "joint_hashes", None), getattr(dst, "joint_hashes", None)
        if a and b:
            user = cfg.get("map", "names")
            user = {} if user == "names" else user
            if isinstance(user, dict):
                auto = {}
                if cfg.get("byName", True):
                    at = {h: j for j, h in enumerate(b) if b.count(h) == 1}
                    auto = {src.names[i]: dst.names[at[h]] for i, h in enumerate(a)
                            if h in at and a.count(h) == 1 and src.names[i] not in user and dst.names[at[h]] not in user.values()}
                cfg.update(map={**auto, **user}, byName=False)
        try:
            return RT.Plan(src, dst, cfg)
        except RT.RetargetError as e:
            raise RecipeError(f"clip {name}: {e}") from e

    def reworked_clip(self, name, c, sk, tol, rm_cfg):
        """A clip with "from": the source's operations applied (anicook/clipops.py), moved onto the step's skeleton when the source is a clip
        of another one ("fromSkeleton"), encoded. -> (raw, info, rm, lve, sequences)."""
        rig = self.skeleton_ref(c["fromSkeleton"]) if "fromSkeleton" in c else sk
        src = self.clip_source(c["from"], rig)
        if "fromSkeleton" in c and not src.fits(rig):
            raise CO.OpError(f"{c['from']} is a clip of another skeleton than fromSkeleton {c['fromSkeleton']} "
                             f"({src.clip.joint_count} joints against {len(rig)})")
        try:
            slots = [v["name"] for v in self.t.get("keen::AttachmentSlot").get("values", [])]
        except (KeyError, AttributeError, TypeError):
            slots = None
        res = CO.rework(name, c, src, rig, lambda r: self.clip_source(r, rig), slots=slots)
        warn = list(res.report["warnings"])
        path, frames, plan = res.rm, res.frames, None
        if "fromSkeleton" in c:  # the operations ran on the source's skeleton: now its pose goes over
            plan = self.rig_plan(name, c, rig, sk)
            try:
                frames = [plan.frame(f) for f in frames]
            except RT.RetargetError as e:
                raise RecipeError(f"clip {name}: {e}") from e
            if path is not None:
                path = ([tuple(plan.scale * v for v in p) for p in path[0]], path[1])
        if rm_cfg is False and path is not None:
            warn.append(f"clip {name}: \"rootMotion\": false drops the root motion of {c['from']}")
            path = None
        if rm_cfg not in (None, False) and path is not None:
            raise CO.OpError(f"{c['from']} has root motion already, and it follows the operations: \"rootMotion\" would take it out of the "
                             "pose a second time (leave it out, or false to drop it)")
        loop = c["loop"] if "loop" in c else (src.loop and "trim" not in c)
        raw, info, rm, lv = C.finish_clip(frames, res.n, sk, name, loop=loop, tolerance=tol,
                                          root_motion=rm_cfg if rm_cfg not in (None, False) else None)
        if path is not None:
            rm, lv = C.root_motion_value(*path), C.lve_value(*path)
        seqs = res.sequences
        if "events" in c and seqs:
            warn.append(f"clip {name}: its own \"events\" replace the {sum(len(s['events']) for s in seqs)} event(s) of {c['from']}")
            seqs = []
        info.update({k: v for k, v in res.report.items() if k != "warnings"})
        if plan is not None:
            info["retarget"] = plan.report()
        info["warnings"] = info["warnings"] + warn
        return raw, info, rm, lv, seqs

    def neutral_siblings(self, name, guid, mode, has_rm, has_events, info):
        """A reworked clip that replaces one of the game's: a sibling the game has under that GUID and the result has not would stay and play
        with the new clip. It is replaced by an empty one."""
        k, n = self.k, info["frames"]
        if k is None:
            return
        rmt, asc = self.t.get("keen::RootMotionAnimation"), self.t.get("keen::AnimationSequenceContainer")
        if not has_rm and k.has(ResourceKey(guid, rmt["hash"], 0)):
            still = ([(0.0, 0.0, 0.0)] * (n + 1), [(0.0, 0.0, 0.0, 1.0)] * (n + 1))
            self.emit(f"clip_{name}.rootmotion", "keen::RootMotionAnimation", guid, self.encode("keen::RootMotionAnimation", C.root_motion_value(*still)), mode)
            self.emit(f"clip_{name}.lve", "keen::LveAnimation", guid, self.encode("keen::LveAnimation", C.lve_value(*still)), mode)
            info["warnings"].append(f"clip {name}: the game's root motion under {guid} is replaced by none (standing still)")
        if not has_events and k.has(ResourceKey(guid, asc["hash"], 0)):
            self.emit(f"clip_{name}.notify", "keen::AnimationSequenceContainer", guid, self.encode("keen::AnimationSequenceContainer", {"sequences": []}), mode)
            info["warnings"].append(f"clip {name}: the game's events under {guid} are replaced by none")

    def retarget_plan(self, st, doc, sk):
        """The step's "retarget": the clips' own rig (its armature, as a skeleton step reads one) paired with the target skeleton."""
        if not isinstance(st["retarget"], dict) and st["retarget"] is not True:
            raise RecipeError(f"{st['gltf']}: retarget: expected an object of settings or true")
        cfg = st["retarget"] if isinstance(st["retarget"], dict) else {}
        try:
            src = K.from_gltf(doc, skin=cfg.get("skin"), root=cfg.get("root"))
            if cfg.get("reference"):
                cfg = dict(cfg, referenceFrame=RT.reference_frame(doc, src, cfg["reference"], C.sample_animation))
            return RT.Plan(src, sk, cfg)
        except (K.SkeletonError, RT.RetargetError, C.ClipError) as e:
            raise RecipeError(f"{st['gltf']}: {e}") from e

    def clip_facts(self):
        """playergraph's clip_facts over the clips this cook made, then the game's."""
        game = PG.ClipFacts(self.t, (), self.k)
        made = {c["guid"]: c for c in self.clips.values()}

        def facts(guid):
            if guid not in made:
                return game(guid)
            mine = {e["type"]: self.files[e["file"]] for e in self.entries if e["guid"] == guid}
            if JOINT_ANIM not in mine:
                return None
            return dict(game._header(mine[JOINT_ANIM]), rootMotion=made[guid]["rootMotion"],
                        sequences="keen::AnimationSequenceContainer" in mine)

        return facts

    def from_graph(self, name, st, sk):
        """A graph step's "from" and "add" (graphfrom.py): the graph as the game that cooks has it, with the mod's states in it."""
        where = f"graph {name}"
        source = self.input_guid(st["from"], GRAPH)
        value, warnings = FR.read_source(self.game(f"{where}, from {st['from']}"), self.t, source)
        adds = FR.states(self.mod, st["add"])
        mine = {n: c for n, c in self.clips.items() if c["skeleton"] == sk.guid or sk.source == "game"}
        for s in adds:
            if s.clip_ref.startswith("@"):
                s.clip = self.input_guid(s.clip_ref, JOINT_ANIM).lower()
            elif s.clip_ref in mine:
                s.clip = mine[s.clip_ref]["guid"]
            else:
                raise RecipeError(f"{where}, state {s.name}: clip {s.clip_ref!r} is not made for its skeleton by an earlier step "
                                  f"(has {', '.join(mine) or 'none'})")
        info = FR.add_states(value, self.t, self.mod, adds, self.clip_facts(), len(sk.names))
        info["warnings"] = warnings + info["warnings"]
        info["from"] = source
        return value, info

    def graph_step(self, st):
        name = st["name"]
        sk = self.skeleton_ref(st["skeleton"])
        guid = st.get("guid") or G.derive(self.mod, "graph", name)
        if isinstance(guid, str) and guid.startswith("@"):
            guid = self.input_guid(guid, GRAPH)
        feet = None
        if st.get("feet") is not None:
            if "raw" in st:
                raise RecipeError(f"graph {name}: feet: a raw graph is written node by node, the solver with it")
            feet = FT.read(st["feet"])
            if FT.legs_of(feet, sk) is not None and st["skeleton"] not in self.legs_made:
                raise RecipeError(f"graph {name}: feet: the joints don't hang on each other, and {st['skeleton']!r} is not a skeleton this recipe makes")
        if "from" in st:
            value, info = self.from_graph(name, st, sk)
            masks = []
        elif "raw" in st:
            if st.get("flightRoles") is not None:
                raise RecipeError(f"graph {name}: flightRoles require declared, cooked states")
            value = json.loads((self.dir / st["raw"]).read_text())
            info = {"states": {}, "raw": st["raw"], "warnings": [], "nodes": len(value.get("nodeDefinitions", []))}
            masks = []
        else:
            clips = {n: c for n, c in self.clips.items() if c["skeleton"] == sk.guid or sk.source == "game"}
            comp = (F.Compiler(self.mod, name, st, sk, clips, self.made_clip) if "furniture" in st
                    else G.Compiler(self.mod, name, st, sk, clips, feet=feet, make_legs=st["skeleton"] in self.legs_made))
            if st.get("flightRoles") is not None:
                try:
                    B.check_flight_roles(st["flightRoles"], st["states"], comp.clips, f"graph {name}")
                except B.BlocksError as e:
                    raise RecipeError(str(e)) from e
            value, info = comp.compile()
            G.check_fields(self.t, value)
            masks = comp.masks
            if st.get("flightRoles") is not None:
                info["flightRoles"] = self.flight_roles(st, info["states"], comp.clips)
        info["poses"], said, refused = PS.check(value, len(sk.names), raw="raw" in st or "from" in st)  # the game's own nodes are not ours to refuse
        if refused:
            raise RecipeError(f"graph {name}: {said}")
        if said:
            info["warnings"].append(f"graph {name}: {said}")
        raw = self.encode(GRAPH, value)
        self.emit(f"graph_{name}", GRAPH, guid, raw, st.get("mode", "new"))
        for mname, mg, mv in masks:
            self.emit(f"mask_{mname}", "keen::anim_graph::BoneMaskResource", mg, self.encode("keen::anim_graph::BoneMaskResource", mv))
        if "furniture" in st:
            info["furniture"] = self.furniture(comp, st, sk, guid, raw)
        if feet:
            self.emit_feet_settings(name, feet, value["feetIKSettingsReference"])
        side = dict(info, format=1, tool=TOOL, guid=guid, skeleton=sk.guid, mod=self.mod)
        self.files[f"{self.out}/{name}.graph.json"] = json.dumps(side, indent=1).encode() + b"\n"
        return {"op": "graph", "name": name, "guid": guid, "bytes": len(raw), "ok": True, **{k: info[k] for k in ("nodes", "warnings", "poses") if k in info}, "states": len(info.get("states", {})), "nested": info.get("nested", False)}

    def furniture(self, comp, st, sk, guid, raw):
        """What Kiln.Blocks checks of a lid's or a door's graph (furniture.metadata): the bytes this cook made for it, and from what."""
        made = {(e["type"], e["guid"]): self.files[e["file"]] for e in self.entries}
        parts = [("graph", GRAPH, guid, raw)]
        for role, kind, g in [("skeleton", HIER, sk.guid)] + [(f"clip {c}", JOINT_ANIM, comp.clips[c]["guid"]) for c in F.clip_names(st["furniture"])]:
            if (kind, g) in made:  # a skeleton of the game is served by the game
                parts.append((role, kind, g, made[kind, g]))
        return F.metadata(comp, sk, parts, F.source_hash(self.mod, st, [s for _, s in own_steps(self.doc)], self.inputs, self.dir))

    def emit_feet_settings(self, graph, feet, guid):
        """The solver's numbers, once for each solver: graphs of one creature share it."""
        solver = feet["solver"] or graph
        if solver not in self.feet_settings:
            self.feet_settings[solver] = feet["settings"]
            self.emit(f"feet_{solver}", FT.SETTINGS_TYPE, guid, self.encode(FT.SETTINGS_TYPE, feet["settings"]))
        elif self.feet_settings[solver] != feet["settings"]:
            raise RecipeError(f"graph {graph}: feet.settings differ from another graph's of the solver {solver!r}: one solver has one set")

    def flight_roles(self, graph, states, clips):
        name, mapping = graph["name"], graph["flightRoles"]
        where = f"graph {name}"
        roles, pending = {}, []
        event_type = "keen::actor::SetAnimationEvent"
        for role, loop in B.FLIGHT_ROLES.items():
            state = mapping.get(role)
            if state is None:
                continue  # left out, which check_flight_roles allows where the mod picks the looks
            identity = states[state]
            if not identity["guid"] or identity["guid"] == "00000000-0000-0000-0000-000000000000":
                raise RecipeError(f"{where}, flightRoles.{role}: state {state!r} has no GUID for the native sequence")
            entry = {"state": state, "id": identity["id"], "guid": identity["guid"]}
            if role != "grounded":
                pose = graph["states"][state]
                clip = clips[pose["clip"]]
                speed = B.f32(pose.get("speed", 1))  # match the graph node's stored multiplier
                if not 0 < speed < float("inf") or clip["duration"] <= 0:
                    raise RecipeError(f"{where}, flightRoles.{role}: requires a positive clip duration and speed")
                seq = G.derive(self.mod, "flight-sequence", f"{name}.{role}")
                nanos = clip["duration"] / speed * 1e9
                if not 1 <= nanos < 2**63:
                    raise RecipeError(f"{where}, flightRoles.{role}: clip duration is outside native time range")
                duration = {"value": round(nanos)}
                if not self.t.get(ACTOR_SEQUENCE) or not self.t.get(event_type):
                    raise RecipeError(f"{where}, flightRoles.{role}: game actor sequence reflection is required")
                event = {"animationName": identity["guid"], "duration": duration, "retriggerAnimation": True,
                         "usePureLveLocomotion": bool(clip.get("rootMotion"))}
                data = {"resourceId": seq, "subSequences": [{"name": f"{name}.{role}", "length": duration,
                        "sourceSubSequenceId": seq, "majorDirection": "Invalid", "loop": loop,
                        "events": [{"$type": event_type, "value": event}]}]}
                pending.append((role, seq, data))
                entry["sequence"] = seq
            roles[role] = entry
        for role, seq, data in pending:
            self.emit(f"flight_{name}.{role}", ACTOR_SEQUENCE, seq, self.encode(ACTOR_SEQUENCE, data))
        return roles

    def run(self, update_manifest=False, game_info=None, types_info=None):
        deferred_files = set()
        body_specs = B.npc_bodies(B.mod_dir_of(self.p) or self.dir.parent)
        if body_specs:
            try:
                CP.npc_manifest(self.p)  # all paths checked before the first output is written
            except CP.Refused as e:
                raise RecipeError(str(e)) from e
        failed = []  # graphs of blocks a player's cook goes on without: none needs another, so all that fail are found in this pass
        for i, st in own_steps(self.doc):
            if failed and st["op"] != "graph":
                continue
            before = len(self.entries)
            fn = {"skeleton": self.skeleton_step, "clips": self.clips_step, "graph": self.graph_step}[st["op"]]
            try:
                deferred = B.body_step(self.p, st, body_specs)
                r = fn(st)
            except (RecipeError, B.BlocksError, K.SkeletonError, G.GraphError, ValueError) as e:
                error = e
                if not isinstance(e, RecipeError):
                    error = RecipeError(f"step {i} ({st['op']}): {e}")
                    error.__cause__ = e
                error.blocks = B.blame(self.doc, st, str(e))
                if st["op"] != "graph" or not error.blocks or not B.may_leave_out():
                    raise error
                failed.append(error)
                continue
            if deferred:
                deferred_files.update(e["file"] for e in self.entries[before:])
            r["step"] = i
            self.reports.append(r)
        if failed:
            raise B.all_failed(failed)
        out_dir = self.dir / self.out
        self.files[f"{self.out}/clips.json"] = json.dumps(self.side, indent=1).encode() + b"\n"
        # every file is checked before anything is made: a name with ".." or a "/" in it, or a link, would lead out of assets/cooked
        # (each is written to the path its check returned, never to the one it was given)
        try:
            outputs = {CP.cooked(self.p, self.dir / rel, f"the output {rel}"): data for rel, data in self.files.items()}
            mp = CP.manifest(self.p, self.dir / "assets.json")
            report_file = CP.cooked(self.p, out_dir / report_name(self.doc), "the cook's report")
            for f, data in outputs.items():
                CP.write(f, data)
        except CP.Refused as e:
            raise RecipeError(f"{self.p}: {e}") from e
        try:
            normal, body_missing, body_mismatched = B.body_manifest(self.p, self.entries, update_manifest, deferred_files, TOOL, body_specs)
        except B.BlocksError as e:
            raise RecipeError(str(e)) from e
        man = json.loads(mp.read_text()) if mp.exists() else {"format": 1, "entries": []}
        eager = [e for e in man.get("entries", []) if e.get("file") in deferred_files]
        if eager and update_manifest:
            man["entries"] = [e for e in man["entries"] if e.get("file") not in deferred_files]
        have = {(e.get("kind"), e.get("file")): e for e in man.get("entries", [])}
        missing = [e for e in normal if (e["kind"], e["file"]) not in have]
        mismatched = [e for e in normal if (e["kind"], e["file"]) in have and have[(e["kind"], e["file"])] != e]
        if update_manifest and (missing or mismatched or eager or deferred_files and not mp.exists()):
            man["entries"] = CP.placed(man.get("entries", []), normal)
            CP.write(mp, (json.dumps(man, indent=2) + "\n").encode())
            missing, mismatched = [], []
        missing += body_missing
        mismatched += body_mismatched + ([] if update_manifest else eager)
        ok = all(r.get("ok") for r in self.reports) and not missing and not mismatched
        all_sources = set(sources_of(self.doc, self.dir))
        all_sources.update(Path(os.path.relpath(f, self.dir)).as_posix() for f in self.sidecars)
        digest = CP.output_hasher()
        rep = {"recipe": CP.named(self.p), "recipe_sha256": sha256(self.p.read_bytes()), "ok": ok, "mod": self.mod, "game": game_info, "types": types_info,
               "sources": {s: sha256((self.dir / s).read_bytes()) for s in sorted(all_sources)},
               "outputs": [{"file": rel, "size": len(d), "sha256": digest(d)} for rel, d in self.files.items()],
               "manifest": {"missing": missing, "mismatched": mismatched}, "steps": self.reports}
        if v := CP.kiln_version():
            rep["kiln"] = v
        if tid := CP.tool_id():
            rep["tool_id"] = tid
        rep = CP.private(rep, self.p, CP.game_dir_of(getattr(self.k, "path", None)))  # it ships with a mod that ships its cooked files
        report_bytes = (json.dumps(rep, indent=2) + "\n").encode()
        try:
            CP.write(report_file, report_bytes)
            # what this cook wrote into assets/cooked, recorded in the game it read: what that game's kiln.assets loads (cookpaths.receipt)
            game_dir = CP.game_dir_of(getattr(self.k, "path", None))
            CP.receipt(game_dir, self.p, TOOL, {**outputs, report_file: report_bytes}, digest)
            if ok:
                B.body_receipt(self.p, game_dir)
        except (B.BlocksError, CP.Refused, OSError) as e:
            raise RecipeError(f"{self.p}: the cook's report or receipt could not be written: {e}") from e
        return rep
