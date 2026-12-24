# SPDX-License-Identifier: MIT
"""The "furniture" form of a graph step: a chest's lid or a door, from the clips of one closed pose and of each way it opens.

    { "op": "graph", "name": "gateSwing", "skeleton": "gateRig",
      "furniture": { "kind": "door", "closed": "shutPose", "leaf": "Hinge",
        "front": { "open": "push", "opened": "pushedPose", "close": "pullBack" },
        "back": { "open": "pull", "opened": "pulledPose", "close": "pushBack" } } }

The graph is the game's own for its chests and doors (tools/kfc's decode of both): Closed, then for each way Open, by itself Opened, its own
Close, by itself Closed. The game writes one state id into it: shut, or the way it opens. The ids are the ones every storage lid and every
door of the game uses, so a block that starts from one of them needs no state of its own. One difference: an opened pose leaves on every
state that is not its own, where the game's leaves on shut only. A shut that passes between two evaluations then leaves a server's door and
a client's in the same pose.

A door's solid leaf is an entity of its own that the game moves with a slot of this graph: "leaf" is the joint that slot follows.

Kiln.Blocks reads what is written to <name>.graph.json under "furniture" (World/FurnitureMotion.cs) before it shows the model."""
import hashlib
import json
import math

from cook.gltf import _load  # tools/modelcook
from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.animgraph import STATE_INPUT, fnv_guid

from . import graphgen as G
from .gltfdoc import compose

FORMAT = 1
DEFAULT_BLEND = 0.3  # the game's chests and doors
TESTED_MAX_BLEND = 60.0  # larger finite values warn and cook as asked
WAYS = {"lid": ("lid",), "door": ("front", "back")}
ROLES = ("open", "opened", "close")
LEAF_SLOT = "Chest"  # the slot the solid leaf of the game's single doors hangs on (FootL and FootR: the two of its double doors)
# keen::animationgraph::StateId GUIDs: ToggleAnimation and DirectionalInteraction of every storage chest and door of the game name these
STATES = {"shut": "48775f5b-13ed-442a-9c6e-cec65ae16342", "lid": "bcf39dc8-d81e-450a-a77d-3b626d4106c4",
          "front": "bcf39dc8-d81e-450a-a77d-3b626d4106c4", "back": "03deda2f-3d10-4127-96bb-12d438533e4f"}
NOT_WITH = ("states", "entry", "raw", "flightRoles", "feet")
MOVES_DEG, MOVES_M = 1.0, 0.01  # less than this is a leaf that stands still
JUMP_DEG, JUMP_M, JUMP_SCALE = 1.0, 0.005, 0.01  # more than this between two clips that follow each other is told


def _name(v):
    return isinstance(v, str) and bool(v.strip())


def check(step):
    """The shape of a step's "furniture", before anything is read. Raises GraphError with the field's path."""
    f = step["furniture"]

    def bad(path, msg):
        return G.GraphError(f"graph {step.get('name')}: furniture{path}: {msg}")

    both = [k for k in NOT_WITH if k in step]
    if both:
        raise bad("", f"makes the states itself: leave out {', '.join(both)}")
    for ls in step.get("layers") or []:
        if isinstance(ls, dict) and "states" in ls:
            raise bad("", f"layer {ls.get('name')!r} has \"states\", and a lid or a door has no states of your own to name: give the layer a clip or a blend")
    if not isinstance(f, dict):
        raise bad("", "expected an object")
    kind = f.get("kind")
    if kind not in WAYS:
        raise bad(".kind", f"{kind!r} is not \"lid\" or \"door\"")
    ways = WAYS[kind]
    known = {"kind", "closed", "blend", "comment", *ways} | ({"leaf"} if kind == "door" else set())
    unknown = sorted(set(f) - known)
    if unknown:
        raise bad(f".{unknown[0]}", f"not a field of a {kind} (known: {', '.join(sorted(known - {'comment'}))})")
    if not _name(f.get("closed")):
        raise bad(".closed", "missing: the clip of the closed pose")
    given = [w for w in ways if w in f]
    if not given:
        raise bad("." + ways[0], "missing: a lid opens one way" if kind == "lid" else "missing: a door opens to the front, to the back or both ways")
    for w in given:
        if not isinstance(f[w], dict):
            raise bad(f".{w}", "expected { \"open\": clip, \"opened\": clip, \"close\": clip }")
        unknown = sorted(set(f[w]) - {*ROLES, "comment"})
        if unknown:
            raise bad(f".{w}.{unknown[0]}", f"not a role (known: {', '.join(ROLES)})")
        for r in ROLES:
            if not _name(f[w].get(r)):
                raise bad(f".{w}.{r}", "missing: " + {"open": "the clip that opens it", "opened": "the clip it holds while open",
                                                      "close": "the clip that closes it again"}[r])
    b = f.get("blend", DEFAULT_BLEND)
    if isinstance(b, bool) or not isinstance(b, (int, float)) or G.game_float(b) is None or b < 0:
        raise bad(".blend", f"{b!r} is not a non-negative finite float32 number of seconds")
    if kind == "door":
        leaf = f.get("leaf")
        if isinstance(leaf, dict):
            if not leaf or not all(_name(j) for j in leaf.values()):
                raise bad(".leaf", "a slot and its joint for each leaf, as { \"FootL\": \"HingeL\", \"FootR\": \"HingeR\" }")
            for slot in leaf:
                if slot not in G.SLOTS:
                    raise bad(f".leaf.{slot}", f"not a slot (a single door's is {LEAF_SLOT}, a double door's are FootL and FootR)")
        elif not _name(leaf):
            raise bad(".leaf", "missing: the joint the door's solid part follows")


def leaves(f):
    """{slot: joint} of a checked "furniture"; a lid has none, its solid part stays where it is."""
    leaf = f.get("leaf")
    return {} if leaf is None else dict(leaf) if isinstance(leaf, dict) else {LEAF_SLOT: leaf}


def _turn(a, b):
    """Degrees between two rotations."""
    d = abs(sum(x * y for x, y in zip(a, b)))
    return math.degrees(2 * math.acos(min(1.0, d)))


def _apart(a, b):
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b)))


def joint_at(skeleton, pose, joint):
    """A joint of a sampled pose in the model's space: (position, rotation, scale)."""
    rots, positions, scales = pose
    chain = []
    while joint != 0xFFFF:
        chain.append(joint)
        joint = skeleton.parents[joint]
    out = ((0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), (1.0, 1.0, 1.0))
    for j in reversed(chain):
        out = compose(out, (tuple(positions[j]), tuple(rots[j]), tuple(scales[j])))
    return out


class Compiler(G.Compiler):
    """graphgen's compiler with the machine of a lid or a door. `made`: the clipops.Source of a cooked clip by its name, sampled here."""

    def __init__(self, mod, name, spec, skeleton, clips, made):
        super().__init__(mod, name, spec, skeleton, clips)
        self.made = made

    def role(self, path, ref, once):
        c = self.clip(ref, f"furniture{path}")
        if c.get("rootMotion"):
            raise self.err(f"furniture{path}: clip {ref!r} has root motion, and furniture stands where it was placed: leave rootMotion out")
        if once and c["loop"]:
            raise self.err(f"furniture{path}: clip {ref!r} loops, so it never ends: leave \"loop\" out")
        return c

    def compile(self):
        check(self.spec)
        f, n = self.spec["furniture"], self.n
        self.warnings, self.overlays, self.ground = [], {}, set()
        blend = float(G.game_float(f.get("blend", DEFAULT_BLEND)))
        if blend > TESTED_MAX_BLEND:
            self.warnings.append(f"graph {self.name}: furniture.blend: {blend:g} s exceeds the tested {TESTED_MAX_BLEND:g} s; using as asked")
        ways = [w for w in WAYS[f["kind"]] if w in f]
        ids = {w: fnv_guid(STATES[w]) for w in ("shut", *ways)}
        self.state_ids = {w: (ids[w], STATES[w], None) for w in ("shut", *ways)}
        slots = self.leaf_slots(f)

        def state(key, path, ref, once=False):
            c = self.role(path, ref, once)
            src = n.clip(f"clip.{key}", c["guid"], c["duration"], loop=bool(c["loop"]), has_sequences=bool(c.get("events")))
            pose = n.pose(f"pose.{key}", src)
            return n.state(f"state.{key}", key, pose, "sm", retrigger=blend), c["duration"]

        closed, _ = state("closed", ".closed", f["closed"])
        states, trans = [closed], []
        for w in ways:
            open_, t_open = state(f"{w}.open", f".{w}.open", f[w]["open"], once=True)
            opened, _ = state(f"{w}.opened", f".{w}.opened", f[w]["opened"])
            close, t_close = state(f"{w}.close", f".{w}.close", f[w]["close"], once=True)
            for role, seconds in (("open", t_open), ("close", t_close)):
                if "blend" in f and blend > seconds:  # the way out of a clip that plays once starts within the clip
                    self.warnings.append(f"graph {self.name}: furniture.blend: {blend:g} s is longer than {w}.{role} ({f[w][role]}, {seconds:g} s): "
                                         f"the blend out of that clip takes {seconds:g} s, the others {blend:g} s")
            states += [open_, opened, close]
            others = [ids[x] for x in ("shut", *ways) if x != w]
            trans += [n.transition(f"open.{w}", closed, open_, blend, n.id_equals(f"cond.{w}", STATE_INPUT, ids[w])),
                      n.transition(f"opened.{w}", open_, opened, min(blend, t_open), auto=True),
                      n.transition(f"close.{w}", opened, close, blend, n.id_equals_any(f"cond.{w}.leaves", STATE_INPUT, others)),
                      n.transition(f"closed.{w}", close, closed, min(blend, t_close), auto=True)]
        top = n.machine("sm", self.name, states, closed, transitions=trans)
        top = self.with_layers(top)
        self.moving_leaves(f, ways)
        self.jumps(f, ways)
        return self.finish(top, "shut", False, slots)

    def leaf_slots(self, f):
        slots = dict(self.spec.get("slots") or {})
        for slot, joint in leaves(f).items():
            if joint not in self.skeleton.index:
                raise self.err(f"furniture.leaf: joint {joint!r} is not in the skeleton (it has {', '.join(self.skeleton.names[:12])})")
            if slots.get(slot, joint) != joint:
                raise self.err(f"furniture.leaf: slot {slot} is joint {slots[slot]!r} in \"slots\" and {joint!r} here: name it once")
            slots[slot] = joint
        return slots

    def at(self, ref, end=False):
        s = self.made(ref)
        return s.pose(s.n if end else 0)

    def moving_leaves(self, f, ways):
        """Warns when a door's solid leaf stays still while it looks open."""
        for w in ways:
            still = []
            for slot, joint in leaves(f).items():
                j = self.skeleton.index[joint]
                a, b = joint_at(self.skeleton, self.at(f["closed"]), j), joint_at(self.skeleton, self.at(f[w]["open"], end=True), j)
                if _turn(a[1], b[1]) < MOVES_DEG and _apart(a[0], b[0]) < MOVES_M:
                    still.append(joint)
            if still and len(still) == len(leaves(f)):
                self.warnings.append(
                    f"graph {self.name}: furniture.leaf: {', '.join(still)} stands still in {w}.open ({f[w]['open']}): the door's solid part follows it, "
                    "so it stays solid where it is while the door looks open; cooking as asked")
            else:
                for joint in still:
                    self.warnings.append(f"graph {self.name}: furniture.leaf: {joint} stands still in {w}.open: that leaf stays solid where it is")

    def jumps(self, f, ways):
        """Neighbouring clips whose poses do not meet: the blend hides a small difference and slides over a big one."""
        pairs = []
        for w in ways:
            c = f[w]
            pairs += [(f["closed"], c["open"]), (c["open"], c["opened"]), (c["opened"], c["close"]), (c["close"], f["closed"])]
        for a, b in pairs:
            (ra, pa, sa), (rb, pb, sb) = self.at(a, end=True), self.at(b)
            worst = max(range(len(self.skeleton)), key=lambda j: max(_turn(ra[j], rb[j]) / JUMP_DEG, _apart(pa[j], pb[j]) / JUMP_M,
                                                                     _apart(sa[j], sb[j]) / JUMP_SCALE))
            deg, dist, scale = _turn(ra[worst], rb[worst]), _apart(pa[worst], pb[worst]), _apart(sa[worst], sb[worst])
            if deg > JUMP_DEG or dist > JUMP_M or scale > JUMP_SCALE:
                text = f"graph {self.name}: {a} ends and {b} starts in another pose: joint {self.skeleton.names[worst]} is {deg:.1f} degrees and {dist:.3f} m apart"
                if text not in self.warnings:
                    self.warnings.append(text)


def _canonical(v):
    return json.dumps(v, sort_keys=True, separators=(",", ":"))


def _bare(v, names=False):
    """A recipe value without its comments. `names`: its keys are names the author chose, and a clip may be called "comment"."""
    if isinstance(v, dict):
        return {k: _bare(x, k == "clips" and not names) for k, x in v.items() if names or k != "comment"}
    return [_bare(x) for x in v] if isinstance(v, list) else v


def _step(st):
    """A step without what does not change a cook: its comments, which tool it names, and where its glTF lies."""
    return {k: v for k, v in _bare(st).items() if k not in ("tool", "gltf")}


def _inputs(v, inputs):
    """The game resources ("@id") a step names: {id: its input}."""
    if isinstance(v, str):
        return {v[1:]: inputs[v[1:]]} if v.startswith("@") and v[1:] in inputs else {}
    out = {}
    for x in v.values() if isinstance(v, dict) else v if isinstance(v, list) else ():
        out.update(_inputs(x, inputs))
    return out


def _files(path):
    """SHA-256 of what a glTF says and of the buffers it reads, in the glTF's order. What it says and not its bytes: a .gltf is text, and a
    checkout or an editor on another machine may have given it other line ends."""
    doc, buffers = _load(path)
    return [hashlib.sha256(b).hexdigest() for b in (_canonical(doc).encode(), *buffers)]


def source_hash(mod, step, steps, inputs, base):
    """A hash of what the author wrote for this graph: its step, the steps of its skeleton and clips, and what their glTF files hold.
    A client and a server each cook on their own machine, where the last bit of a sampled rotation may differ and the files of a folder may
    come in another order. What they cooked from does not differ, and no path, time, order or tool is in it (as an authored NPC body's closure)."""
    used = [st for st in steps if st.get("op") in ("skeleton", "clips") and step["skeleton"] in (st.get("name"), st.get("skeleton"))]
    doc = {"mod": mod, "graph": _step(step), "inputs": _bare(_inputs([step, *used], inputs), names=True),
           "steps": sorted(_canonical({"step": _step(st), "files": _files(base / st["gltf"]) if "gltf" in st else []}) for st in used)}
    return hashlib.sha256(_canonical(doc).encode()).hexdigest()


def metadata(comp, skeleton, resources, source):
    """What Kiln.Blocks checks before it shows the model. `resources`: [(role, type, guid, bytes)] of what this cook made for it."""
    f = comp.spec["furniture"]
    ways = [w for w in WAYS[f["kind"]] if w in f]
    closed = comp.at(f["closed"])
    leaf = {}
    for slot, joint in leaves(f).items():
        p, r, s = joint_at(skeleton, closed, skeleton.index[joint])
        leaf[slot] = {"joint": joint, "index": skeleton.index[joint], "position": [round(x, 5) for x in p],
                      "rotation": [round(x, 6) for x in r], "scale": [round(x, 5) for x in s]}
    return {"format": FORMAT, "kind": f["kind"], "shut": STATES["shut"], "ways": {w: STATES[w] for w in ways},
            "clips": {"closed": f["closed"], **{w: {r: f[w][r] for r in ROLES} for w in ways}}, "leaf": leaf,
            "resources": [{"role": role, "type": t, "guid": g, "sha256": hashlib.sha256(b).hexdigest()} for role, t, g, b in resources],
            "source": source}


def clip_names(f):
    """Every clip a checked "furniture" plays, once, in the order of its roles."""
    out = [f["closed"]]
    for w in WAYS[f["kind"]]:
        out += [f[w][r] for r in ROLES] if w in f else []
    return list(dict.fromkeys(out))
