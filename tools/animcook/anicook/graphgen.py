# SPDX-License-Identifier: MIT
"""A flat description of states, blends and layers -> keen::anim_graph::runtime_graph::AnimationGraphResource2_0.

The modder lists states. This module hides what the game's format wants: more than 34 states become nested machines, the way the
game's player graph does it (an outer transition on a list of inner state ids). Rules and evidence: docs/re/npc-internals.md 2.4, 2.5."""
import itertools
import math
import struct
import uuid

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.animgraph import CURVES, MAX_GLOBAL, STATE_INPUT, Nodes, graph_value, fnv_guid
from kfc.util import fnv1a32, guid_bytes

from . import feet as F

_ROOT_PARENT = 0xFFFF


def _compose_rest(parent, child):
    pt, pq, ps = parent
    ct, cq, cs = child
    st = (ct[0] * ps[0], ct[1] * ps[1], ct[2] * ps[2])
    qx, qy, qz, qw = pq
    tx, ty, tz = 2.0 * (qy * st[2] - qz * st[1]), 2.0 * (qz * st[0] - qx * st[2]), 2.0 * (qx * st[1] - qy * st[0])
    rt = (st[0] + qw * tx + qy * tz - qz * ty, st[1] + qw * ty + qz * tx - qx * tz, st[2] + qw * tz + qx * ty - qy * tx)
    bx, by, bz, bw = cq
    q = (qw * bx + qx * bw + qy * bz - qz * by, qw * by - qx * bz + qy * bw + qz * bx,
         qw * bz + qx * by - qy * bx + qz * bw, qw * bw - qx * bx - qy * by - qz * bz)
    m = math.sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]) or 1.0
    return (rt[0] + pt[0], rt[1] + pt[1], rt[2] + pt[2]), tuple(c / m for c in q), (cs[0] * ps[0], cs[1] * ps[1], cs[2] * ps[2])

BLOCK_NS = uuid.UUID("6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77")  # Kiln.Blocks' BlockIds: the same rule, so C# handles get the same ids


def derive(mod, kind, name):
    return str(uuid.uuid5(BLOCK_NS, f"{mod}:{kind}:{name}"))


def start_id(state):
    """The id of the number that says when a state placed by the server's clock began, from the state's own id: FNV-1a-32 carried on over "start".
    It travels; no graph reads it."""
    return fnv1a32("start", state)


def progress_id(state):
    """The id of the number a graph reads instead: the seconds since then, written by Kiln right before the graph is evaluated
    (native/services/playeranim/numbers.h says why)."""
    return fnv1a32("progress", state)


# The state ids the engine itself sets (locomotion_animation's table; `Dead`, `Stun` from the game's own sequences). docs/re/npc-internals.md 2.5
ENGINE_STATES = {"Idle": 0x1490BED7, "Walk": 0x1A8DBBBB, "Run": 0x28689701, "Sprint": 0x25369C6D, "IdleCombat": 0x5D8FED2B, "Fall": 0xDD657BE9,
                 "IdleSneak": 0x30387ABB, "Sneak": 0x230EE7D7, "Dead": 0x5E840C07, "Stun": 0xE5699BCD}
# GUIDs of those the game's sequences name; a sequence can only name a state by GUID
ENGINE_GUIDS = {"Idle": "2e701760-3fb1-4e08-b14a-4e012cac15d0", "Walk": "a26eaa64-1902-496c-bc67-070c87a32303",
                "IdleCombat": "3f4d9c3e-9ca3-45aa-8f84-7249920bc26b", "Fall": "979ffb20-6612-4c72-a443-b7d99cc25688",
                "Dead": "7e2728b2-32b2-4481-a470-5d5848409427", "Stun": "1477d689-8d8c-424c-bb5e-6f4cf42b2ac8"}
# Float inputs locomotion_animation writes (hash = FNV-1a of a GUID in the exe). Unknown names are the mod's own inputs.
ENGINE_FLOATS = {"moveDirection": 0x28BB2FF6, "hitDirection": 0x232A4502, "leanYaw": 0x399D81A5, "leanPitch": 0xA6A829B0, "lookYaw": 0x6728F981,
                 "lookPitch": 0x3C857884, "targetLookYaw": 0x8A0FF150, "targetLookPitch": 0xE8AAD2A8, "headYaw": 0x198E319E, "headPitch": 0x85218118,
                 "groundSpeed": 0x251EA4F4}  # smoothed, metres per second
OVERLAYS = {"hit": 0xC6B6F9D4}  # HitReactionConfig.hitReactionOverlay of the game's creatures
SLOTS = ["Root", "Head", "Chest", "Pelvis", "FootL", "FootR", "FootRL", "FootRR", "HandR", "HandL", "KneeR", "KneeL", "ArmL", "Block", "HandPalmR",
         "HandPalmL"] + [f"Generic{i:02d}" for i in range(20)]
# AnimationGraphInputs holds 16 floats per entity. On a body with Locomotion the engine fills 12 of them by itself (lab: a standing Vukah), so a graph's own inputs get what is left.
ENGINE_FLOATS_IN_USE = {0x28BB2FF6, 0xE9046158, 0x31E304E7, 0x3C857884, 0xE8AAD2A8, 0x8A0FF150, 0x198E319E, 0x85218118, 0x251EA4F4, 0x399D81A5, 0xA6A829B0, 0xAC322F74}
LIMITS = {"floats": 16}
DEFAULT_BLEND = 0.2
LAYER_ENTRY = ("clip", "blend", "loop", "speed", "sync", "blendIn", "blendCurve", "comment")  # what a layer's "states" says about one state


class GraphError(Exception):
    pass


def game_float(v):
    """`v` as the game's 32-bit float holds it, or None: no number, not finite, or too large for one."""
    try:
        v = struct.unpack("<f", struct.pack("<f", float(v)))[0]
    except (TypeError, ValueError, OverflowError):
        return None
    return v if math.isfinite(v) else None


def _hash_of(v):
    return int(v, 16) if isinstance(v, str) and v.startswith("0x") else fnv1a32(guid_bytes(v))


class Compiler:
    def __init__(self, mod, name, spec, skeleton, clips, feet=None, make_legs=False):
        """`clips`: {name: {guid, duration, loop, rootMotion, rootRotation, events}}. `skeleton`: a Skeleton with .guid. `feet`: the step's "feet"
        as feet.read gave it; `make_legs`: its skeleton's joints were hung on each other by the cook, so the graph's pose has to be too."""
        self.mod, self.name, self.spec, self.skeleton, self.clips = mod, name, spec, skeleton, clips
        self.feet, self.make_legs = feet, make_legs
        self.n = Nodes(f"{mod}.{name}")
        self.floats = []
        self.starts = {}  # timed state -> its id: its start and the number its clip reads come from it
        self.state_ids = {}
        self.masks = []

    def err(self, msg):
        return GraphError(f"graph {self.name}: {msg}")

    def clip(self, ref, where):
        c = self.clips.get(ref)
        if c is None:
            raise self.err(f"{where}: no clip {ref!r} (this recipe has {', '.join(sorted(self.clips)) or 'none'})")
        self.ground.update(c.get("groundSlots") or ())
        return c

    def float_input(self, name, where):
        if not isinstance(name, str) or not name.strip():
            raise self.err(f"{where}: a float input is a name, not {name!r}")
        if name.startswith("0x"):
            try:
                h = int(name, 16)
            except ValueError:
                h = 0
            if not 0 < h <= 0xFFFFFFFF:
                raise self.err(f"{where}: float input {name!r} is not a 32-bit id above 0")
        elif name in ENGINE_FLOATS:
            h = ENGINE_FLOATS[name]
        else:
            # "other-mod:turn" is that mod's number, as ActorAnimations.GraphInputId reads it
            mod, colon, own = name.partition(":")
            if colon and not (mod and own):
                raise self.err(f"{where}: float input {name!r}: write \"name\" or \"mod-id:name\"")
            h = fnv_guid(derive(mod, "input", own) if colon else derive(self.mod, "input", name))
        if h not in self.floats:
            self.floats.append(h)
        return h

    def state_identity(self, name, st):
        """-> (state input value, GUID or None): the engine's member, a given id, or this mod's own."""
        if "engine" in st:
            e = st["engine"]
            if e not in ENGINE_STATES:
                raise self.err(f"state {name}: engine state {e!r} (known: {', '.join(ENGINE_STATES)})")
            return ENGINE_STATES[e], ENGINE_GUIDS.get(e)
        if "id" in st:
            v = st["id"]
            return _hash_of(v), None if v.startswith("0x") else v
        g = derive(self.mod, "state", name)
        return fnv_guid(g), g

    def pose_source(self, key, st, where, additive=None):
        """A clip node or a blend space for a state or layer. Returns (node id, duration)."""
        n = self.n
        speed = None
        if "speed" in st:
            from kfc.animgraph import _speed
            speed = _speed(float(st["speed"]))
        if "clip" in st and "blend" in st:
            raise self.err(f"{where}: clip or blend, not both")
        if "clip" in st:
            c = self.clip(st["clip"], where)
            loop = st.get("loop", c["loop"])
            return n.clip(f"clip.{key}", c["guid"], c["duration"], loop=loop, root_motion=bool(c.get("rootMotion")),
                          has_sequences=bool(c.get("events")), speed=speed, additive=additive,
                          root_rotation=bool(c.get("rootRotation"))), c["duration"]
        if "blend" in st:
            node, dur, *_ = self.blend_source(f"blend.{key}", st, st["blend"], where, additive, speed)
            return node, dur
        raise self.err(f"{where}: needs clip or blend")

    def blend_source(self, key, st, b, where, additive=None, speed=None):
        """A blend space whose items are clips or blend spaces again ({"blend": ...}), as deep as they are written. The engine takes the other node as
        an item (the player's own graph does; the game's graphs go three deep). -> (node id, duration, loop, every clip length under it)."""
        if not isinstance(b, dict) or "input" not in b or not isinstance(b.get("clips"), dict) or not b["clips"]:
            raise self.err(f"{where}: a blend needs input and clips")
        smoothing = b.get("smoothing", 0.2)
        if game_float(smoothing) is None:
            raise self.err(f"{where}: smoothing {smoothing!r} is not a number the game can hold")
        rows = []
        for k, ref in b["clips"].items():
            if game_float(k) is None:
                raise self.err(f"{where}: {k!r} is not a number the game can hold: the clips of a blend are keyed by the input's value")
            rows.append((float(k), k, ref))
        rows.sort(key=lambda r: r[0])
        for (v, k, _), (v2, k2, _) in zip(rows, rows[1:]):
            if game_float(v) == game_float(v2):
                self.warnings.append(f"{where}: {k!r} and {k2!r} are the same value: only one of the two can be seen")
        # where an additive layer blends blends, a clip beside them is sampled by a node of its own: every pose is made additive once, where it is sampled
        over_blends = any(isinstance(ref, dict) for _, _, ref in rows)
        items, found = [], {}
        for v, k, ref in rows:
            here = f"{where}: blend {k}"
            if isinstance(ref, str):
                c = self.clip(ref, here)
                dur, loop, lengths = c["duration"], c["loop"], {round(c["duration"], 4)}
                if additive and over_blends:
                    items.append((v, self.n.clip(f"{key}/{k}", c["guid"], dur, loop=st.get("loop", loop), root_motion=bool(c.get("rootMotion")),
                                                 has_sequences=bool(c.get("events")), additive=additive, root_rotation=bool(c.get("rootRotation")))))
                else:
                    items.append((v, c["guid"], dur, bool(c.get("events"))))
            elif isinstance(ref, dict) and set(ref) == {"blend"}:
                if isinstance(ref["blend"], dict) and isinstance(ref["blend"].get("clips"), dict) and len(ref["blend"]["clips"]) == 1:
                    raise self.err(f"{here}: a blend mixes two clips or more: for one, write its name")
                node, dur, loop, lengths = self.blend_source(f"{key}/{k}", st, ref["blend"], here, additive)
                items.append((v, node))
            else:
                raise self.err(f"{here}: a clip's name or {{\"blend\": ...}}, not {ref!r}")
            found[k] = (dur, loop, lengths)
        under = set().union(*(x[2] for x in found.values()))
        if len({frozenset(x[2]) for x in found.values()}) > 1:
            self.warnings.append(f"{where}: blended clips differ in length ({', '.join(str(d) for d in sorted(under))} s): feet may slide")
        h = self.float_input(b["input"], where)
        loop = found[next(iter(b["clips"]))][1]
        # a state's speed plays the whole blend, so only the outermost space carries it
        node = self.n.blend(key, h, items, loop=st.get("loop", loop), circular=bool(b.get("circular", True)),
                            smoothing=float(smoothing), additive=None if over_blends else additive, speed=speed)
        return node, found[rows[0][1]][0], loop, under

    def timed_clip(self, name, st, value, guid):
        """The clip of a state on the server's clock: its place is the number progress_id(value), the seconds since the state began, which Kiln
        writes while a sequence of ActorAnimations.DefineTimedSequence plays it (native/services/playeranim/numbers.h). Returns (node id, duration)."""
        where = f"state {name}: timed"
        if guid is None or "engine" in st:
            raise self.err(f"{where}: only a state of its own, which a sequence plays (ActorAnimations.DefineTimedSequence)")
        if "clip" not in st or "blend" in st:
            raise self.err(f"{where}: it needs one clip")
        for k in ("speed", "then", "sync"):
            if st.get(k):
                raise self.err(f"{where}: the clock says where in its clip it is: no \"{k}\"")
        before = next((k for k, x in self.spec["states"].items() if x.get("then") == name), None)
        if before is not None:
            raise self.err(f"{where}: {before} goes on to it by itself, without a start")
        c = self.clip(st["clip"], f"state {name}")
        if c.get("rootMotion") or c.get("rootRotation"):
            raise self.err(f"{where}: its clip cannot have root motion")
        self.starts[name] = value
        since = self.n.float_input(f"start.{name}", progress_id(value))
        return self.n.clip(f"clip.state.{name}", c["guid"], c["duration"], loop=st.get("loop", c["loop"]), has_sequences=bool(c.get("events")),
                           progression=since), c["duration"]

    def check_places(self):
        """Warn once when own float inputs (plus timed state starts) exceed the slots left beside locomotion on a moving creature."""
        own, starts = len(set(self.floats) - ENGINE_FLOATS_IN_USE), min(len(self.starts), 2)
        free = LIMITS["floats"] - len(ENGINE_FLOATS_IN_USE)
        if own + starts > free:
            what = (f"{own} float inputs of its own and {starts} for its timed states (one that begins while another fades)"
                    if starts else f"{own} float inputs of its own")
            self.warnings.append(f"{what}: cooked as asked, but an entity holds {LIMITS['floats']} and the engine fills "
                                 f"{len(ENGINE_FLOATS_IN_USE)} on a creature that moves, leaving {free} known to work (extra inputs may be dropped or read 0)")

    def leaf(self, name, st):
        """Writes one state's source, pose and condition. The state node itself follows when its machine is known."""
        value, guid = self.state_identity(name, st)
        if value in {x[0] for x in self.state_ids.values()}:
            other = next(k for k, x in self.state_ids.items() if x[0] == value)
            raise self.err(f"states {other} and {name} have the same state id {value:#x}")
        self.state_ids[name] = (value, guid, st.get("engine"))
        curve = st.get("blendCurve", "Linear")
        if curve not in CURVES:
            raise self.err(f"state {name}: blendCurve {curve!r} is not one of {', '.join(CURVES)}")
        timed = st.get("timed") or False
        if not isinstance(timed, bool):
            raise self.err(f"state {name}: timed is true or false")
        src, dur = self.timed_clip(name, st, value, guid) if timed else self.pose_source(f"state.{name}", st, f"state {name}")
        pose = self.n.pose(f"pose.{name}", src)
        cond = self.n.id_equals(f"cond.{name}", STATE_INPUT, value)
        return {"name": name, "pose": pose, "cond": cond, "value": value, "blend": float(st.get("blendIn", DEFAULT_BLEND)),
                "curve": curve, "restart": bool(st.get("restart", True)), "sync": bool(st.get("sync", False)), "then": st.get("then"), "thenBlend": float(st.get("thenBlend", st.get("blendIn", DEFAULT_BLEND))),
                "duration": dur}

    def chains(self, leaves):
        """Items of a machine, in the order given: a plain leaf, or a chain (a `then` sequence) as a list of leaves. A chain becomes its own
        machine: the state input stays on the first state's id while the chain moves on, and a global transition on that id would pull it
        straight back, so inside the chain the first state has none. The game's hit flinch and nested machines work the same way."""
        by_name = {lf["name"]: lf for lf in leaves}
        targets = {}
        for lf in leaves:
            t = lf["then"]
            if not t:
                continue
            if t not in by_name:
                raise self.err(f"state {lf['name']}: then {t!r} is not a state")
            if t in targets:
                raise self.err(f"states {targets[t]} and {lf['name']} both go on to {t}: a state has one way in")
            targets[t] = lf["name"]
        items, done = [], set()
        for lf in leaves:
            if lf["name"] in done:
                continue
            if lf["then"] is None and lf["name"] not in targets:
                items.append(lf)
                done.add(lf["name"])
                continue
            head = lf
            seen = {head["name"]}
            while head["name"] in targets and targets[head["name"]] not in seen:
                head = by_name[targets[head["name"]]]
                seen.add(head["name"])
            chain, cur = [], head
            while cur is not None and cur["name"] not in {x["name"] for x in chain}:
                chain.append(cur)
                cur = by_name.get(cur["then"]) if cur["then"] else None
            items.append(chain)
            done.update(x["name"] for x in chain)
        return items

    def chain_machine(self, chain, parent_state):
        n = self.n
        mname = f"sm.chain.{chain[0]['name']}"
        ids = {lf["name"]: n.state(f"state.{lf['name']}", lf["name"], lf["pose"], mname, retrigger=lf["blend"], restart=lf["restart"], sync=lf["sync"]) for lf in chain}
        curves = {lf["name"]: lf["curve"] for lf in chain}  # a fade into a state goes by that state's curve, a `then` too
        trans = [n.transition(f"then.{lf['name']}", ids[lf["name"]], ids[lf["then"]], lf["thenBlend"], auto=True, curve=curves[lf["then"]])
                 for lf in chain if lf["then"]]
        gt = [(ids[lf["name"]], lf["blend"], lf["cond"], lf["curve"]) for lf in chain[1:]]
        return n.machine(mname, chain[0]["name"], [ids[lf["name"]] for lf in chain], ids[chain[0]["name"]], parent_state=parent_state,
                         global_transitions=gt, transitions=trans)

    def machine(self, mname, debug, items, entry_name, parent_state=0):
        """One machine over at most MAX_GLOBAL items. Returns its id."""
        n = self.n
        states, gt, entry = [], [], None
        for it in items:
            if isinstance(it, list):
                outer = f"chain.{it[0]['name']}"
                inner = self.chain_machine(it, n.nid(outer))
                pose = n.pose(f"pose.{outer}", inner)
                s = n.state(outer, it[0]["name"], pose, mname, retrigger=it[0]["blend"], restart=True, sync=it[0]["sync"])
                cond = n.id_equals_any(f"cond.{outer}", STATE_INPUT, [lf["value"] for lf in it])
                gt.append((s, it[0]["blend"], cond, it[0]["curve"]))
                names = [lf["name"] for lf in it]
            else:
                s = n.state(f"state.{it['name']}", it["name"], it["pose"], mname, retrigger=it["blend"], restart=it["restart"], sync=it["sync"])
                gt.append((s, it["blend"], it["cond"], it["curve"]))
                names = [it["name"]]
            states.append(s)
            if entry_name in names:
                entry = s
        return n.machine(mname, debug, states, entry if entry is not None else states[0], parent_state=parent_state, global_transitions=gt)

    def base_machine(self, leaves, entry):
        n = self.n
        items = self.chains(leaves)
        if len(items) <= MAX_GLOBAL:
            return self.machine("sm", self.name, items, entry), False
        # A state entered from another group begins where its group's own "sync" says, for every state of the group (measured), so
        # the states with "sync" and those without are in groups of their own. Without the key the groups are the block's, in order.
        def synced(it):
            return (it[0] if isinstance(it, list) else it)["sync"]

        parts = ([it for it in items if not synced(it)], [it for it in items if synced(it)])
        groups = [part[i:i + MAX_GLOBAL] for part in parts for i in range(0, len(part), MAX_GLOBAL)]
        if len(groups) > MAX_GLOBAL:
            raise self.err(f"{len(leaves)} states: at most {MAX_GLOBAL * MAX_GLOBAL}")
        ways = self.ways_into(groups)
        # A group with more than one way in is another shape than one way per group, so its nodes have other names: a tool that
        # knows the one-way shape finds no "group.0" and leaves the graph alone.
        kind = "fades" if any(len(w) > 1 for w in ways) else "group"
        outer_states, gt, outer_entry = [], [], None
        for gi, group in enumerate(groups):
            flat = [x for it in group for x in (it if isinstance(it, list) else [it])]
            outer = f"{kind}.{gi}"
            inner = self.machine(f"sm.{gi}", f"group{gi}", group, entry, parent_state=n.nid(outer))
            pose = n.pose(f"pose.{outer}", inner)
            s = n.state(outer, f"group{gi}", pose, "sm", retrigger=DEFAULT_BLEND, restart=False, sync=synced(group[0]))
            outer_states.append(s)
            for i, (fade, curve, states) in enumerate(ways[gi]):
                gt.append((s, fade, n.id_equals_any(f"cond.{outer}" + (f".{i}" if i else ""), STATE_INPUT, states), curve))
            if entry in [lf["name"] for lf in flat]:
                outer_entry = s
        return n.machine("sm", self.name, outer_states, outer_entry, global_transitions=gt), True

    def ways_into(self, groups):
        """The ways into each group from another one -> per group [(seconds, curve, state ids)], by rising time. A change keeps the fade it
        has inside its group (a chain's is its first state's), so a group has one way for every fade among its states. The outer machine holds
        MAX_GLOBAL of them for all groups together: beyond that the two fades of a group that are closest share the longer one."""
        per = []  # per group {(seconds, curve): [(the state's own (seconds, curve), its leaf)]}
        for group in groups:
            fades = {}
            for it in group:
                chain = it if isinstance(it, list) else [it]
                fade = (chain[0]["blend"], CURVES.index(chain[0]["curve"]))
                fades.setdefault(fade, []).extend((fade, lf) for lf in chain)
            per.append(fades)
        while sum(len(t) for t in per) > MAX_GLOBAL:  # no more groups than ways, so some group has two
            # what a merge costs is how far the state furthest from its own time ends up: times don't creep up merge after merge
            _, _, gi, short, long = min((b[0] - min(own[0] for own, _ in t[a]), a[1] != b[1], gi, a, b)
                                        for gi, t in enumerate(per) for a, b in itertools.combinations(sorted(t), 2))
            per[gi][long] = per[gi].pop(short) + per[gi][long]
        for fades in per:
            for fade in sorted(fades):
                for own in sorted({own for own, _ in fades[fade]} - {fade}):
                    curve = f" ({CURVES[fade[1]]})" if own[1] != fade[1] else ""
                    self.warnings.append(f"state {', '.join(lf['name'] for o, lf in fades[fade] if o == own)}: from another group of states it fades in "
                                         f"over {fade[0]} s{curve}, not {own[0]} s: the game holds {MAX_GLOBAL} ways between groups")
        return [[(fade[0], CURVES[fade[1]], [lf["value"] for _, lf in t[fade]]) for fade in sorted(t)] for t in per]

    def bone_mask(self, layer_name, bones):
        """bones: {joint name: weight} or [joint names]. -> the mask's GUID; the resource value goes to self.masks."""
        items = bones.items() if isinstance(bones, dict) else [(b, 1.0) for b in bones]
        entries = []
        for b, w in items:
            if b not in self.skeleton.index:
                raise self.err(f"layer {layer_name}: joint {b!r} is not in the skeleton")
            entries.append({"boneIndex": self.skeleton.index[b], "weight": float(w)})
        g = derive(self.mod, "mask", f"{self.name}.{layer_name}")
        self.masks.append((f"{self.name}.{layer_name}", g, {"entries": entries}))
        return g

    def layer(self, base, spec):
        """Over `base`, one of: {clip|blend} playing always, {overlay, clip|blend} played when an overlay fires, as the game's
        hit flinch (rest, play, replay), or {states}: a clip or blend of its own per state."""
        n = self.n
        lname = spec.get("name")
        if not lname:
            raise self.err("a layer needs a name")
        where = f"layer {lname}"
        mode = spec.get("mode", "additive")
        if mode not in ("additive", "override"):
            raise self.err(f"{where}: mode {mode!r}")
        additive = mode == "additive"
        ref = None
        if additive:
            r = spec.get("reference")
            if r is None:
                raise self.err(f"{where}: an additive layer needs reference, the clip whose pose it is relative to")
            ref = self.clip(r, where)["guid"]
        if "states" in spec:
            base, top = self.state_layer(base, spec, lname, where, ref)
        else:
            src, _ = self.pose_source(f"layer.{lname}", spec, where, additive=ref)
            top = src
        if "overlay" in spec:
            ov = spec["overlay"]
            oh = OVERLAYS.get(ov) if ov in OVERLAYS else (int(ov, 16) if ov.startswith("0x") else fnv_guid(derive(self.mod, "overlay", ov)))
            sm = f"layer.{lname}.sm"
            rest = n.empty_additive(f"layer.{lname}.empty") if additive else n._add("EmptyOverridePose", f"layer.{lname}.empty")
            rest_pose = n.pose(f"layer.{lname}.rest.pose", rest)
            rest_state = n.state(f"layer.{lname}.rest", "rest", rest_pose, sm, retrigger=0.25)
            play_pose = n.pose(f"layer.{lname}.play.pose", src)
            play = n.state(f"layer.{lname}.play", "play", play_pose, sm, retrigger=0.3, restart=False)
            again_src, _ = self.pose_source(f"layer.{lname}.again", spec, where, additive=ref)
            again_pose = n.pose(f"layer.{lname}.again.pose", again_src)
            again = n.state(f"layer.{lname}.again", "again", again_pose, sm, retrigger=0.3, restart=False)
            fade = float(spec.get("fadeOut", 0.25))
            fade_in = float(spec.get("fadeIn", 0.05))
            tr = [n.transition(f"layer.{lname}.again.out", again, rest_state, fade, auto=True),
                  n.transition(f"layer.{lname}.again.play", again, play, fade_in, n.overlay_active(f"layer.{lname}.c1", oh)),
                  n.transition(f"layer.{lname}.play.out", play, rest_state, fade, auto=True),
                  n.transition(f"layer.{lname}.play.again", play, again, fade_in, n.overlay_active(f"layer.{lname}.c2", oh)),
                  n.transition(f"layer.{lname}.rest.play", rest_state, play, fade_in, n.overlay_active(f"layer.{lname}.c3", oh))]
            top = n.machine(sm, lname, [rest_state, play, again], rest_state, transitions=tr)
            self.overlays[lname] = oh
        mask = "00000000-0000-0000-0000-000000000000"
        if spec.get("bones"):
            mask = self.bone_mask(lname, spec["bones"])
        return n.layer(f"layer.{lname}", base, top, additive=additive, weight=float(spec.get("weight", 1.0)), bone_mask=mask)

    def state_layer(self, base, spec, lname, where, ref):
        """A layer with "states": a machine of its own over the same state input, so it changes when the body's does, over the same time and
        curve. A state it has no entry for shows the pose below. `ref`: an additive layer's reference clip. -> (the layer's base, its machine)."""
        n, entries = self.n, spec["states"]
        also = [k for k in ("clip", "blend", "overlay") if k in spec]
        if also:
            raise self.err(f"{where}: states and {' and '.join(also)}: a layer has states, or a clip or blend (with or without an overlay)")
        for k in ("loop", "speed"):
            if k in spec:
                raise self.err(f"{where}: with states, {k} goes in a state's entry")
        for k in ("fadeIn", "fadeOut"):
            if k in spec:
                raise self.err(f"{where}: with states there is no {k}: the layer changes over the graph's own time, a state's blendIn")
        if not isinstance(entries, dict) or not entries:
            raise self.err(f"{where}: states is a map of state names to what the layer plays in them")
        unknown = [k for k in entries if k not in self.leaves]
        if unknown:
            raise self.err(f"{where}: states: no state {', '.join(map(repr, unknown))}; the states are {', '.join(self.leaves)}")
        for name, e in entries.items():
            if not isinstance(e, dict):
                raise self.err(f"{where}, state {name}: {{\"clip\": ...}} or {{\"blend\": ...}}, not {e!r}")
            for k in e:
                if k in ("then", "thenBlend", "restart"):
                    raise self.err(f"{where}, state {name}: {k} is the graph's own: the layer follows the state of that name")
                if k not in LAYER_ENTRY:
                    raise self.err(f"{where}, state {name}: {k!r} (an entry has {', '.join(LAYER_ENTRY)})")
            if e.get("blendCurve", "Linear") not in CURVES:
                raise self.err(f"{where}, state {name}: blendCurve {e['blendCurve']!r} is not one of {', '.join(CURVES)}")

        # A chain ("then") is entered from outside over its first state's time, whichever of its states was asked for (machine() above), and
        # the state input keeps that name while the body goes on by itself.
        fades = {}
        for it in self.chains(list(self.leaves.values())):
            chain = it if isinstance(it, list) else [it]
            for lf in chain:
                fades[lf["name"]] = (chain[0]["blend"], chain[0]["curve"], chain[0]["restart"] if len(chain) == 1 else True)
            if len(chain) > 1 and any(entries.get(lf["name"]) != entries.get(chain[0]["name"]) for lf in chain[1:]):
                self.warnings.append(f"{where}: {', '.join(lf['name'] for lf in chain[1:])} follow {chain[0]['name']} by themselves (then): the layer "
                                     f"goes by the state that was set, so it keeps what it has for {chain[0]['name']} until another one is")

        sm = f"layer.{lname}.sm"
        states, ways, entry = [], [], None  # ways: (to, seconds, curve, state ids that ask for it)
        for name, lf in self.leaves.items():
            if name not in entries:
                continue
            fade, curve, restart = fades[name]
            into, how = float(entries[name].get("blendIn", fade)), entries[name].get("blendCurve", curve)  # the layer's own, if it says one
            src, _ = self.pose_source(f"layer.{lname}.state.{name}", entries[name], f"{where}, state {name}", additive=ref)
            state = n.state(f"layer.{lname}.state.{name}", name, n.pose(f"layer.{lname}.pose.{name}", src), sm, retrigger=fade,
                            restart=restart, sync=bool(entries[name].get("sync", False)))
            states.append(state)
            ways.append((state, into, how, [lf["value"]]))
            if name == self.entry:
                entry = state
        rest_of = {}  # (seconds, curve) -> the ids of the states the layer has nothing for
        for name, lf in self.leaves.items():
            if name not in entries:
                rest_of.setdefault(fades[name][:2], []).append(lf["value"])
        if rest_of:
            if ref:
                nothing = n.empty_additive(f"layer.{lname}.empty")
            else:
                # Not an EmptyOverridePose: when a fade with one is broken off, the game loses how far it was and shows the layer in full
                # for the rest of that fade (measured in the client's code). A saved copy of the pose below looks the same and stays smooth.
                base = n._add("SaveCachedPose", f"layer.{lname}.below", inputPose={"value": base}, debugName=f"below {lname}",
                              freezePoseAfterFirstEvaluation=False, silentEvaluateWhileFrozen=False, preventFromRest=False)
                nothing = n._add("UseCachedPose", f"layer.{lname}.empty", cachedPose={"value": base}, cachedPoseDebugName=f"below {lname}")
            rest = n.state(f"layer.{lname}.rest", "rest", n.pose(f"layer.{lname}.rest.pose", nothing), sm, retrigger=0.25, restart=False)
            states.insert(0, rest)
            ways += [(rest, fade, curve, ids) for (fade, curve), ids in sorted(rest_of.items(), key=lambda x: (x[0][0], CURVES.index(x[0][1])))]
            entry = rest if entry is None else entry

        def asks(i, ids):
            cond = f"layer.{lname}.cond{i}"
            return n.id_equals_any(cond, STATE_INPUT, ids) if len(ids) > 1 else n.id_equals(cond, STATE_INPUT, ids[0])

        ways = [(to, fade, curve, asks(i, ids)) for i, (to, fade, curve, ids) in enumerate(ways)]
        # A machine holds MAX_GLOBAL ways from anywhere. The others are written from each state to theirs: no time is moved.
        own = [n.transition(f"layer.{lname}.way{i}.{j}", at, to, fade, cond, curve=curve)
               for i, (to, fade, cond, curve) in enumerate((w[0], w[1], w[3], w[2]) for w in ways[MAX_GLOBAL:])
               for j, at in enumerate(states) if at != to]
        return base, n.machine(sm, lname, states, entry, global_transitions=[(to, fade, cond, curve) for to, fade, curve, cond in ways[:MAX_GLOBAL]],
                               transitions=own)

    def compile(self):
        spec = self.spec
        self.warnings = []
        self.overlays = {}
        self.ground = set()  # the slots the used clips' ground events look from
        states = spec.get("states") or {}
        if not states:
            raise self.err("no states")
        names = list(states)
        entry = spec.get("entry") or next((k for k, v in states.items() if v.get("engine") == "Idle"), names[0])
        if entry not in states:
            raise self.err(f"entry {entry!r} is not a state")
        leaves = [self.leaf(k, v) for k, v in states.items()]
        self.leaves, self.entry = {lf["name"]: lf for lf in leaves}, entry  # a layer with "states" reads them
        top, nested = self.base_machine(leaves, entry)
        seen = set()
        for ls in spec.get("layers") or []:
            if ls.get("name") in seen:
                raise self.err(f"two layers are named {ls['name']!r}: give each a name of its own (a block's \"hit\" makes the layer \"hit\")")
            seen.add(ls.get("name"))
            top = self.layer(top, ls)
        if self.make_legs:  # after everything is mixed: clips and layers say where each joint stands in the body
            top = self.n.character_to_local("legs.local", top)
        root = self.n.pose("pose.root", top)
        slots = {}
        for slot, joint in (spec.get("slots") or {}).items():
            if slot not in SLOTS:
                raise self.err(f"slot {slot!r} (known: {', '.join(SLOTS[:16])}, Generic00..19)")
            if joint not in self.skeleton.index:
                raise self.err(f"slot {slot}: joint {joint!r} is not in the skeleton")
            slots[SLOTS.index(slot)] = self.skeleton.index[joint]
        # the game reads the first joint as "not set", and a ground event from a slot that is not set plays nothing (a graph
        # without slots says nothing: a block's plain graph has none, its bodies' graphs have theirs)
        for slot in sorted(self.ground, key=str) if slots else ():
            if not (slot in SLOTS and slots.get(SLOTS.index(slot))):
                self.warnings.append(f"a clip's \"ground\" event looks from slot {slot}, which this graph's \"slots\" do not set "
                                     f"to a joint below the root: it plays nothing")
        used = [x[0] for x in self.state_ids.values()]
        strength = None
        if self.feet and self.feet["strength"] is not None:
            strength = self.float_input(self.feet["strength"], "feet.strength")
        self.check_places()
        value = graph_value(self.n, self.skeleton.guid, root, slots, floats=self.floats + [progress_id(v) for v in self.starts.values()], used=used)
        solver = F.add(self, value, self.feet, strength) if self.feet else None
        if solver:
            value["feetIKSettingsReference"] = derive(self.mod, "feet-settings", self.feet["solver"] or self.name)
        rest_pose = []
        if getattr(self.skeleton, "rest", None) and getattr(self.skeleton, "parents", None):
            for rest, parent in zip(self.skeleton.rest, self.skeleton.parents):
                rest_pose.append(rest if parent == _ROOT_PARENT else _compose_rest(rest_pose[parent], rest))
        info = {"states": {k: {"id": f"0x{v[0]:08x}", "guid": v[1], "engine": v[2]} for k, v in self.state_ids.items()},
                "entry": entry, "nested": nested, "nodes": len(self.n.nodes),
                "floatInputs": [f"0x{h:08x}" for h in self.floats], "overlays": {k: f"0x{v:08x}" for k, v in self.overlays.items()},
                "slots": {SLOTS[i]: j for i, j in slots.items()}, "jointCount": len(self.skeleton.names),
                "joints": list(self.skeleton.names),
                "slotJoints": {SLOTS[i]: self.skeleton.names[j] for i, j in slots.items()}, "warnings": self.warnings}
        if rest_pose:
            info["jointRest"] = [[list(t), list(q)] for t, q, _ in rest_pose]
        if self.starts:
            info["starts"] = {k: f"0x{start_id(v):08x}" for k, v in self.starts.items()}
        if solver:
            info["feet"] = solver
        return value, info


def check_fields(types, value):
    """Every node has exactly the reflection's fields, so a missing one cannot silently be zero."""
    for n in value["nodeDefinitions"]:
        t = types.get(n["$type"])
        if t is None:
            raise GraphError(f"unknown node type {n['$type']}")
        want = {f["name"] for f in types.all_fields(t)}
        have = set(n["value"])
        if want != have:
            raise GraphError(f"{n['$type']}: fields differ from the game's: {sorted(want ^ have)}")
