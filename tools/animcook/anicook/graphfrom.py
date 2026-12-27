# SPDX-License-Identifier: MIT
"""A graph step's "from" and "add": one of the game's animation graphs, read on the machine that cooks, plus the mod's added states.

    states_of(value) -> what a "like" may name; add_states(value, types, mod, adds, facts) -> the report, `value` changed in place.

The states go in by playergraph's rules (its docstring, rules 1 to 12: clip, pose, state, entry, transitions, lists, selects, nesting).
Those rules were written for the player's graph, where a neighbour is one of a few machines' states and plays one clip. Here:

 a. any state of any machine may be a neighbour, when something asks for it, by a global transition or one from another state: the
    state input (a compare of an id, a list of them, "or"s of them, also beside another condition in an "and"), or else an overlay.
 b. a neighbour whose pose is one clip, or a layer of a clip over a saved pose, is copied as it is. Anything else (a blend by speed, a
    choice by gender or weapon, a machine of its own) gives the added state the mod's clip alone, on a plain clip node of the graph.
 c. a condition that holds more than the compare (an "and" with a bool) is copied, with the added state's own compare in its place; a
    way out that looks at the neighbour (its id, how far its clip is) looks at the added state instead.
 d. a machine inside a state is reached through that state. Where the state above asks for the neighbour's id and nothing adds the new
    one to it, a further way into it is written, on the added states' ids.
 e. a neighbour no global transition enters gives the added state its ways in from other states and nothing else: a global one would hold
    in every state, the added one's own next state included, and begin it again and again. It takes none of the machine's 34.
 f. an overlay's way out into its twin (the same event again) leads the added state back into itself: the game begins its clip again.
 g. a machine of ours (nesting) fades in as its first state says; the other added states in it get a warning.

Every node of the game's stays as it was, but for the lists, selects and machines that take the new states."""
import copy

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.animgraph import MAX_GLOBAL, STATE_INPUT, ZERO
from kfc.archive import ResourceKey
from kfc.blob import DecodeError, Decoder
from kfc.blobwrite import EncodeError, Encoder

from . import graphgen as G
from . import playergraph as PG
from . import playerstates as PS
from . import posestack
from . import villagergraph as VG

ADD_KEYS = ("like", "clip", "blendIn", "loop", "speed", "sync", "comment")
LIST_KIND = "IdParameterEqualsConstantList"
NAMED = 24  # how many names an unknown "like" is answered with
ORS = ("BoolOr", "BoolOrMultiple")


class FromError(G.GraphError):
    pass


def states(mod, adds):
    """The "add" of a step as playergraph's states. Raises FromError for what is not written as one."""
    if not isinstance(adds, dict) or not adds:
        raise FromError("add: the new states by name")
    out, problems = [], []
    for name, d in adds.items():
        said = []
        if not 1 <= len(name) <= PS.NAME_MAX or "/" in name:
            said.append(f"a state name has 1 to {PS.NAME_MAX} characters and no '/'")
        if not isinstance(d, dict):
            problems.append(f"state {name}: an object with \"like\" and \"clip\"")
            continue
        if set(d) - set(ADD_KEYS):
            said.append(f"unknown keys {', '.join(sorted(set(d) - set(ADD_KEYS)))} (known: {', '.join(ADD_KEYS)})")
        st = PS.State(mod, name)
        st.like, st.clip_ref = d.get("like"), d.get("clip")
        if not isinstance(st.like, str) or not st.like:
            said.append("like: a state of the graph, State or Machine/State")
        if not isinstance(st.clip_ref, str) or not st.clip_ref:
            said.append("clip: a clip of this recipe, or \"@input\"")
        for key in ("loop", "sync"):
            if key in d and not isinstance(d[key], bool):
                said.append(f"{key}: true or false")
        for key in ("blendIn", "speed"):
            if key in d:
                v = PS.game_float(d[key]) if PS._number(d[key]) else None
                if v is None or v < 0 or (key == "speed" and v == 0):
                    said.append(f"{key}: {'0 seconds or more' if key == 'blendIn' else 'a number above 0'} (a float32)")
        if said:
            problems.append(f"state {name}: {'; '.join(said)}")
            continue
        st.loop, st.sync = d.get("loop"), bool(d.get("sync", False))
        st.blend_in = PS.f32(d["blendIn"]) if "blendIn" in d else 0.0 if st.sync else None  # both stand still while they are faded
        if st.sync and st.blend_in > PS.game_float(PS.SYNC_FADE):
            st.warn(PS.STANDS_STILL.format(st.blend_in))
        st.speed = PS.f32(d["speed"]) if "speed" in d else None
        out.append(st)
    if problems:
        raise FromError("; ".join(problems))
    return out


def read_source(kfc, types, guid):
    """-> (the game's graph `guid` decoded, warnings). The villagers' graph is read with Kiln's own moves in it (villagergraph.merge), as the
    game serves it, so that a copy keeps them."""
    guid = str(guid).lower()
    t = types.get(PG.GRAPH_TYPE)
    key = ResourceKey(guid, t["hash"], 0)
    if not kfc.has(key):
        raise FromError(f"the game has no animation graph {guid}")
    raw, warnings = kfc.read(key), []
    if guid == VG.VILLAGER_GRAPH:
        player = ResourceKey(PG.PLAYER_GRAPH, t["hash"], 0)
        merged, report = VG.merge(raw, kfc.read(player) if kfc.has(player) else None, types)
        if merged is None:
            warnings.append(f"Kiln's own moves are not in this copy of the villagers' graph: {report['reason']}")
        else:
            raw = merged
    value = Decoder(types, max_array=PG.MAX_ARRAY).decode(t, raw)
    if Encoder(types).encode(t, value) != raw:
        raise FromError(f"the graph {guid} does not encode back to its own bytes with this game's types")
    return value, warnings


def _depth(value):
    """The poses a graph holds at once (posestack.py), or None where that cannot be counted."""
    try:
        return posestack.most(value)
    except (posestack.Unknown, KeyError, TypeError, AttributeError, RecursionError):
        return None


# ---- conditions ----

def _children(v):
    return [r for path in PG.REFS.get(v["type"], ()) for r in PG._get_path(v, path) if r]


def _compare(g, v, kind):
    """The ids a compare node of the kind's input holds, else None. The game writes a compare of the state input two ways: with the
    input in the node, or as IdEqualsConstant over an IDParameter node that reads it."""
    if kind == "state" and v["type"] == "IdEqualsConstant":
        read = g.by_id.get(v["a"]["value"])
        if read is not None and read["type"] == "IDParameter" and read["parameterHash"]["value"] == STATE_INPUT:
            return [v["comparatorValue"]["value"]]
        return None
    return PG.ENTRIES[kind].ids(v)


def _pure(g, nid, kind):
    """The ids of a condition made of compares and "or"s only, else None."""
    v = g.by_id.get(nid)
    if v is None:
        return None
    if v["type"] in ORS:
        out = []
        for child in _children(v):
            ids = _pure(g, child, kind)
            if ids is None:
                return None
            out += ids
        return out or None
    return _compare(g, v, kind)


def _asked(g, nid, kind):
    """-> (the ids a condition is true for, whether something else has to hold as well). No ids: it does not ask for a state."""
    pure = _pure(g, nid, kind)
    if pure is not None:
        return pure, False
    v = g.by_id.get(nid)
    if v is None or v["type"] not in ORS + ("BoolAnd",):
        return [], False
    ids, gated = [], v["type"] == "BoolAnd"
    for child in _children(v):
        more, deeper = _asked(g, child, kind)
        ids += more
        gated = gated or (bool(more) and deeper)
    return ids, gated and bool(ids)


def _words(g, nid):
    v = g.by_id.get(nid)
    if v is None:
        return "no condition"
    if v["type"].startswith("IdParameterEquals") and v["parameterHash"]["value"] != STATE_INPUT:
        return f"a compare of another number (0x{v['parameterHash']['value']:08x})"
    return v["type"]


class Nodes:
    """The copies of condition nodes written for the added states: (wrapped node, the id of the node it goes before)."""

    def __init__(self, g, taken):
        self.g, self.taken, self.made = g, taken, []

    def copy(self, nid, repoint, before, parts):
        w = copy.deepcopy(self.g.wrapped[self.g.pos[nid]])
        new = PG.node_id(*parts, len(self.made))
        if new in self.taken:
            raise FromError(f"the node id of a copied condition is taken ({'.'.join(map(str, parts))}): rename the state")
        self.taken.add(new)
        v = w["value"]
        v["id"] = {"value": new}
        for path in PG.REFS[v["type"]]:
            cur = [v]
            for seg in path.split("."):
                name = seg[:-2] if seg.endswith("[]") else seg
                nxt = [c[name] for c in cur if isinstance(c, dict) and name in c]
                cur = [x for c in nxt for x in c] if seg.endswith("[]") else nxt
            for leaf in cur:
                if leaf.get("value") in repoint:
                    leaf["value"] = repoint[leaf["value"]]
        self.made.append((w, before))
        return new

    def made_for(self, nid, kind, own, before, parts):
        """The condition that asks for the added state where `nid` asks for its neighbour; `own`: the new compare's node id."""
        if _pure(self.g, nid, kind) is not None:
            return own
        v = self.g.by_id[nid]
        asking = [c for c in _children(v) if _asked(self.g, c, kind)[0]]
        if v["type"] in ORS:  # whatever else it is true for stays the neighbour's way in alone
            return self.made_for(asking[0], kind, own, before, parts)
        repoint = {c: self.made_for(c, kind, own, before, parts) for c in asking}
        return self.copy(nid, repoint, before, parts)

    def looking_at(self, nid, kind, asked_by, listed, swap, own, before, parts):
        """`nid` with every compare of the id `asked_by` made `own` and the nodes in `swap` replaced; `nid` itself when nothing of it is.
        `listed`: the list nodes the added state's id goes into, which need no copy."""
        if nid in swap:
            return swap[nid]
        v = self.g.by_id.get(nid)
        if v is None or v["type"] in ("StateMachine", "StateMachineState"):
            return nid
        compared = _compare(self.g, v, kind)
        if compared is not None:
            return own if nid not in listed and asked_by in compared else nid
        repoint = {}
        for child in _children(v):
            new = self.looking_at(child, kind, asked_by, listed, swap, own, before, parts)
            if new != child:
                repoint[child] = new
        return self.copy(nid, repoint, before, parts) if repoint else nid


# ---- the neighbour ----

def _plain_clip(g, additive):
    """A clip node of the graph to write a plain state with: the first of the wanted kind that nothing else drives."""
    clips = [v for v in g.nodes if v["type"] == "SampleAnimationClip" and v["animation"] != ZERO]
    for wanted in (lambda v: (v["additiveType"] != "None") == additive and not v["progressionPin"]["value"] and not v["speedController"]["useInputId"],
                   lambda v: (v["additiveType"] != "None") == additive,
                   lambda v: True):
        for v in clips:
            if wanted(v):
                c = copy.deepcopy(v)
                c["speedController"]["useInputId"] = False
                c["speedController"]["rawValueController"].update(speedMultiplier=1.0, exposeAsPin=False, inputHash={"value": 0})
                if c["progressionPin"]["value"]:
                    c["progressionPin"], c["loopMode"] = {"value": 0}, "Auto"
                return c
    return None


class Neighbour(PG.Neighbour):
    """What playergraph takes from a neighbour, read by rules a to c above."""

    def __init__(self, g, state, machine, kind):
        self.state, self.machine, self.kind = state, machine, kind
        self.error = self.note = None
        cond = PG.ENTRIES[kind]
        sid = state["id"]["value"]
        pose = g.by_id.get(state["poseResult"]["value"])
        if pose is None or pose["type"] != "PoseResult":
            self.error = "its pose is not a PoseResult"
            return
        self.pose = pose
        gts = [e for e in machine["globalTransitions"][:machine["numGlobalTransitions"]] if e["toState"]["value"] == sid]
        trans = g.machine_transitions(machine)
        into = [t for t in trans if t["toState"]["value"] == sid]
        asked_g = [e for e in gts if _asked(g, e["conditionNode"]["value"], kind)[0]]
        asked_l = [t for t in into if _asked(g, t["conditionNode"]["value"], kind)[0]]
        if not asked_g and not asked_l:
            if gts or any(t["conditionNode"]["value"] for t in into):
                how = sorted({_words(g, x["conditionNode"]["value"]) for x in gts + into if x["conditionNode"]["value"]})
                self.error = f"it is entered by {', '.join(how)}, not by a state a mod can ask for"
            elif into:
                came = sorted({g.by_id[t["fromState"]["value"]]["debugName"] for t in into})
                self.error = f"nothing asks for it: the graph goes on to it by itself (after {', '.join(came)}); name the state that is asked for"
            else:
                self.error = "nothing enters it (the first state of its machine): name a state that is asked for"
            return
        self.entry, self.entry_local = (asked_g[0], None) if asked_g else (None, asked_l[0])
        first = asked_g[0] if asked_g else asked_l[0]
        self.entry_condition = first["conditionNode"]["value"]
        self.entry_ids = list(dict.fromkeys(i for x in (asked_g or asked_l) for i in _asked(g, x["conditionNode"]["value"], kind)[0]))
        # the id the added state stands beside: what the graph does when the state is asked for by it, it does for the new one. The first
        # that a condition asks for by itself, else the first of a list.
        alone = [i for x in (asked_g or asked_l) for ids in [_compare(g, g.by_id[x["conditionNode"]["value"]], kind)] if ids and len(ids) == 1 for i in ids]
        self.asked_by = (alone or self.entry_ids)[0]
        self.gated = any(_asked(g, x["conditionNode"]["value"], kind)[1] for x in (asked_g or asked_l))
        self.layer = None
        top = g.by_id.get(pose["input"]["value"])
        clip = top if top is not None and top["type"] == "SampleAnimationClip" else None
        if top is not None and top["type"] == "LayerBlend":
            base = g.by_id.get(top["base"]["value"])
            if base is not None and base["type"] == "UseCachedPose":
                self.layer = top
                found = g.walk(pose["id"]["value"], stop_at_clip=True)
                clip = g.by_id[found] if found is not None else None
        if clip is not None:
            self.clip = copy.deepcopy(clip)
            if self.clip["progressionPin"]["value"]:  # its place is a number of the neighbour's own
                self.clip["progressionPin"], self.clip["loopMode"] = {"value": 0}, "Auto"
        else:
            found = g.walk(pose["id"]["value"], stop_at_clip=True)
            under = g.by_id[found] if found is not None else top
            additive = self.layer is None and (under or {}).get("additiveType", "None") != "None"
            self.clip = _plain_clip(g, additive)
            if self.clip is None:
                self.error = "the graph has no clip node to write a state with"
                return
            self.note = (f"the pose of {machine['debugName']}/{state['debugName']} is a {top['type'] if top else 'missing node'}, "
                         "not one clip: the added state plays your clip alone, without that")
        own = {e["conditionNode"]["value"] for e in gts} | {t["conditionNode"]["value"] for t in g.transitions if t["toState"]["value"] == sid}
        # a state that is entered from some states only goes in the same way: a way in from anywhere would take it back in after its end, for
        # as long as its id is held. An overlay is asked for in one update alone, so that one may come from anywhere.
        self.own_ways = kind == "state" and self.entry is None
        self.outs = [t for t in trans if t["fromState"]["value"] == sid]
        self.ins = [t for t in asked_l if self.asked_by in _asked(g, t["conditionNode"]["value"], kind)[0]]
        self.lists = [v for v in g.nodes if cond.is_list(v) and v["id"]["value"] not in own and self.asked_by in {x["value"] for x in v[cond.values]}]
        self.selects = []
        if cond.selects:
            mine = set(g.walk(pose["id"]["value"], stop_at_clip=False))
            for v in g.nodes:
                if v["type"] != "SelectPoseByParameterId" or v["parameterHash"]["value"] != STATE_INPUT or v["id"]["value"] in mine:
                    continue
                at = next((i for i, x in enumerate(v["values"]) if x["value"] == self.asked_by), None)
                if at is not None:
                    self.selects.append((v, v["inputPoses"][at]["value"]))


class Rules:
    """playergraph._accept's three questions, answered for any graph."""

    def __init__(self, g):
        self.g = g
        self.kinds, self.read, self.picked = {}, {}, {}

    def support(self, state, machine):
        sid = state["id"]["value"]
        if sid not in self.kinds:
            gts = [e["conditionNode"]["value"] for e in machine["globalTransitions"][:machine["numGlobalTransitions"]] if e["toState"]["value"] == sid]
            into = [t["conditionNode"]["value"] for t in self.g.machine_transitions(machine) if t["toState"]["value"] == sid]
            state_asked = any(_asked(self.g, c, "state")[0] for c in gts + into)
            self.kinds[sid] = "state" if state_asked or not any(_asked(self.g, c, "overlay")[0] for c in gts + into) else "overlay"
        return self.kinds[sid], None

    def neighbour(self, g, state, machine, kind):
        sid = state["id"]["value"]
        if sid not in self.read:
            self.read[sid] = Neighbour(g, state, machine, kind)
        return self.read[sid]

    def can(self, state, machine):
        return self.neighbour(self.g, state, machine, self.support(state, machine)[0]).error is None

    def usable(self):
        """["Machine/State", ...] a "like" may name, in node order; a name several of them have takes "#1", "#2", ..."""
        found = [(f"{m['debugName']}/{v['debugName']}", v, m) for v in self.g.nodes if v["type"] == "StateMachineState"
                 for m in [self.g.machine_of(v)] if m is not None and m["type"] == "StateMachine"]
        out = []
        for name, v, m in found:
            if not self.can(v, m):
                continue
            same = [x for x, y, z in found if x == name and self.can(y, z)]
            out.append(name if len(same) == 1 else f"{name}#{1 + sum(1 for x in out if x.split('#')[0] == name)}")
        return out

    def resolve(self, g, like):
        name, _, number = like.partition("#")
        mname, sname = name.split("/", 1) if "/" in name else (None, name)
        found = g.states_named(sname, mname)
        if not found:
            names = self.usable()
            return None, (f"like {like!r}: no state of the graph has that name (a game update may have renamed or removed it). It has: "
                          f"{', '.join(names[:NAMED])}" + (f" and {len(names) - NAMED} more (animcook.py graph-states GUID lists them)" if len(names) > NAMED else ""))
        able = [(s, m) for s, m in found if self.can(s, m)]
        if number:
            if not number.isdigit() or not 1 <= int(number) <= len(able):
                return None, f"like {like!r}: {len(able)} state(s) of that name can be a neighbour"
            return able[int(number) - 1], None
        if len(able) > 1:
            names = [x for x in self.usable() if (x.split("#")[0] == name if mname else x.split("#")[0].split("/")[1] == sname)]
            return None, f"like {like!r}: several states have that name: write one of {', '.join(names)}"
        return (able or found)[0], None


def states_of(value):
    """[(name as "like" takes it)], [("Machine/State", why it can't be a neighbour)] of a decoded graph."""
    rules = Rules(PG.Graph(value))
    no = []
    for v in rules.g.nodes:
        m = rules.g.machine_of(v) if v["type"] == "StateMachineState" else None
        if m is not None and m["type"] == "StateMachine" and not rules.can(v, m):
            no.append((f"{m['debugName']}/{v['debugName']}", rules.read[v["id"]["value"]].error))
    return rules.usable(), no


# ---- the whole ----

def _templates(g, types):
    """The compare and the list of ids that new conditions are copied from; a graph with none gets one written from the reflection."""
    for kind in ("IdParameterEqualsConstant", LIST_KIND):
        name = PG.full_type(kind)
        t = types.get(name)
        if kind in g.first or t is None:  # no type: playergraph says that the graph has no such node
            continue
        blank = Decoder(types).decode(t, bytes(t["size"]))
        blank["type"] = kind
        g.first[kind] = {"$type": name, "value": blank}


def _above(g, machine):
    """(the state a machine sits in, that state's machine), upwards."""
    while machine["parentStateMachineStateId"]["value"]:
        w = g.by_id.get(machine["parentStateMachineStateId"]["value"])
        m = g.machine_of(w) if w is not None and w["type"] == "StateMachineState" else None
        if m is None:
            return
        yield w, m
        machine = m


def _game_transitions(g, machine):
    """The machine's own transitions: it may hold new ones by now, which `g` does not index."""
    return [g.by_id[t["value"]] for t in machine["transitions"] if t["value"] in g.by_id]


def _ways_above(g, types, nodes, mod, added):
    """Rule d. -> the machines that got a way in."""
    wanted = {}  # (machine id, state id) -> [machine, state, the condition it asks with, [ids]]
    for st, nb in added:
        if nb.kind != "state":
            continue
        listed = {v["id"]["value"] for v in nb.lists}
        for w, m in _above(g, nb.machine):
            wid = w["id"]["value"]
            conds = [e["conditionNode"]["value"] for e in m["globalTransitions"][:m["numGlobalTransitions"]] if e["toState"]["value"] == wid]
            conds += [t["conditionNode"]["value"] for t in _game_transitions(g, m) if t["toState"]["value"] == wid and t["conditionNode"]["value"]]
            if any(_reaches(g, c, listed) for c in conds):
                continue
            asking = next((c for c in conds if nb.asked_by in _asked(g, c, "state")[0]), None)
            if asking is not None:
                wanted.setdefault((m["id"]["value"], wid), [m, w, asking, []])[3].append(st.id)
    touched = set()
    for (mid, wid), (m, w, asking, ids) in wanted.items():
        num = m["numGlobalTransitions"]
        if num >= MAX_GLOBAL:
            raise FromError(f"machine {m['debugName']} is full ({MAX_GLOBAL} global transitions): the states inside {w['debugName']} "
                            f"cannot be reached from outside it. Leave out one of yours like a state of {m['debugName']}, or those inside "
                            f"{w['debugName']}")
        listed = PG.ENTRIES["state"].new_list(g.first[LIST_KIND], PG.node_id("from", mod, "way", f"{mid:08x}", f"{wid:08x}"), ids)
        lid = listed["value"]["id"]["value"]
        if lid in nodes.taken:
            raise FromError(f"the node id of a way into {w['debugName']} is taken: rename a state")
        nodes.taken.add(lid)
        nodes.made.append((listed, mid))
        entry = next((e for e in m["globalTransitions"][:num] if e["toState"]["value"] == wid), None)
        if entry is None:
            t = next(t for t in _game_transitions(g, m) if t["toState"]["value"] == wid and t["conditionNode"]["value"] == asking)
            entry = {f: t[f] for f in PG.GT_FIELDS}
        entry = copy.deepcopy(entry)
        entry["toState"] = {"value": wid}
        entry["conditionNode"] = {"value": nodes.made_for(asking, "state", lid, mid, ("from", mod, "way", f"{wid:08x}"))}
        m["globalTransitions"][num] = entry
        m["numGlobalTransitions"] = num + 1
        touched.add(mid)
    return touched


def _reaches(g, nid, wanted):
    """A condition that holds one of the nodes `wanted`."""
    v = g.by_id.get(nid)
    return nid in wanted or v is not None and v["type"] in ORS + ("BoolAnd",) and any(_reaches(g, c, wanted) for c in _children(v))


def _made_over(g, nodes, merged, added):
    """Rule c, on the nodes playergraph wrote for each state."""
    for st, nb in added:
        sid, own = st.rids["state"], st.rids["cond"]
        parts, listed = (st.mod, st.name, "gate"), {v["id"]["value"] for v in nb.lists}
        swap = {nb.state["id"]["value"]: sid}
        for m in [n["value"] for n in merged if n["value"]["type"] == "StateMachine"]:
            for e in m["globalTransitions"][:m["numGlobalTransitions"]]:
                if e["toState"]["value"] != sid:
                    continue
                if nb.gated and m["id"]["value"] != nb.machine["id"]["value"]:
                    raise FromError(f"state {st.name}: machine {nb.machine['debugName']} is full, and a neighbour with a condition of its own "
                                    "cannot be followed into a nested machine")
                e["conditionNode"] = {"value": nodes.made_for(nb.entry_condition, nb.kind, own, m["id"]["value"], parts)}
        by_id = {n["value"]["id"]["value"]: n["value"] for n in merged}
        for i, t in enumerate(nb.outs):
            new = by_id.get(st.rids.get(f"out.{i}"))
            if new is not None and t["conditionNode"]["value"]:
                if nb.kind == "overlay" and nb.asked_by in _asked(g, t["conditionNode"]["value"], nb.kind)[0]:
                    new["toState"] = {"value": sid}  # asked for again while it plays: the game goes on to a twin of the neighbour, this begins again
                cond = nodes.looking_at(t["conditionNode"]["value"], nb.kind, nb.asked_by, listed, swap, own, new["id"]["value"], parts)
                new["conditionNode"] = {"value": cond}
        for i, t in enumerate(nb.ins):
            new = by_id.get(st.rids.get(f"in.{i}"))
            if new is not None:
                if st.blend_in is not None:
                    new["duration"] = st.blend_in
                cond = nodes.made_for(t["conditionNode"]["value"], nb.kind, st.rids[f"in.{i}.cond"], new["id"]["value"], parts)
                new["conditionNode"] = {"value": cond}
        clip = by_id.get(st.rids["clip"])
        if st.speed is not None and clip is not None:
            clip["speedController"]["useInputId"] = False  # the speed the mod says, not a number of the neighbour's


def _takes_alone(g, nid, kind, asked_by, listed):
    """A condition that asks for `asked_by` by a compare the added state's id does not go into."""
    v = g.by_id.get(nid)
    if v is None:
        return False
    ids = _compare(g, v, kind)
    if ids is not None:
        return nid not in listed and asked_by in ids
    return v["type"] in ORS + ("BoolAnd",) and any(_takes_alone(g, c, kind, asked_by, listed) for c in _children(v))


def _looks(g, nid, compares):
    """A condition that holds one of the compares, "not" of one included."""
    v = g.by_id.get(nid)
    return nid in compares or v is not None and v["type"] in ORS + ("BoolAnd", "BoolNegate") and any(_looks(g, c, compares) for c in _children(v))


def _some(names):
    names = sorted(names)
    return ", ".join(names[:3]) + (f" and {len(names) - 3} more" if len(names) > 3 else "")


def _left_out(g, st, nb, nested):
    """What the added state does not take from its neighbour, as warnings."""
    listed, out = {v["id"]["value"] for v in nb.lists}, []
    sid, home = nb.state["id"]["value"], nb.machine["id"]["value"]
    # compares of the neighbour's id that the new id does not go into
    compares = {v["id"]["value"] for v in g.nodes if v["id"]["value"] not in listed and nb.asked_by in (_compare(g, v, nb.kind) or ())}
    own = {sid} | {w["id"]["value"] for w, _ in _above(g, nb.machine)}
    takes, looks = set(), set()
    for m in g.machines:
        if m["id"]["value"] == home and nb.kind == "overlay":
            continue  # its machine's other states are for the same event: the added state is entered in their place
        for e in m["globalTransitions"][:m["numGlobalTransitions"]] + _game_transitions(g, m):
            to, cond = g.by_id.get(e["toState"]["value"]), e["conditionNode"]["value"]
            if to is None or e["toState"]["value"] in own or e.get("fromState", {}).get("value") == sid or not _looks(g, cond, compares):
                continue
            (takes if _takes_alone(g, cond, nb.kind, nb.asked_by, listed) else looks).add(f"{m['debugName']}/{to['debugName']}")
    if takes:
        out.append(f"state {st.name}: the graph also takes {_some(takes)} when its neighbour is asked for; the added state does not")
    if looks:
        out.append(f"state {st.name}: the graph's way to {_some(looks)} looks at whether its neighbour is asked for, and does not know the "
                   "added state: for that one it is as if something else was asked for")
    others = sorted({v["type"] for v in g.nodes if v["type"] not in ORS + ("BoolAnd", "BoolNegate", "StateMachine", "StateMachineTransition")
                     for c in _children(v) if _looks(g, c, compares)})
    if others:
        out.append(f"state {st.name}: another part of the graph ({', '.join(others)}) changes the pose when its neighbour is asked for; "
                   "for the added state it does not")
    if nb.own_ways:
        came = {t["fromState"]["value"] for t in nb.ins}
        if {x["value"] for x in nb.machine["states"]} - came - {sid}:
            out.append(f"state {st.name}: like its neighbour it is entered from {_some(g.by_id[x]['debugName'] for x in came)} only: "
                       f"asked for in another state of {nb.machine['debugName']}, it begins once the graph gets there")
    if nested and nb.outs:
        out.append(f"state {st.name}: machine {nb.machine['debugName']} is full, so it sits in a machine of its own, without the "
                   "neighbour's own ways out: it is left when another state is asked for")
    return out


def _nested_fades(plan, merged):
    """Changing over into a machine of ours takes the fade its way in has: that of its first state. -> warnings for the others in it."""
    out = []
    by_id = {n["value"]["id"]["value"]: n["value"] for n in merged}
    own = lambda st, nb: st.blend_in if st.blend_in is not None else nb.entry_fields()["duration"]  # noqa: E731
    for M, _, groups, outers in plan.values():
        begun = set()
        for _, group, nids, k in groups or ():
            first, nb = group[0]
            takes = min(st.blend_in for st, _ in group) if first.sync else own(first, nb)
            ways = [(M, nids[2])] if outers is None else [(by_id[outers[k][0]], nids[2])] + ([(M, outers[k][2])] if k not in begun else [])
            begun.add(k)
            for machine, wrapper in ways:
                by_id[wrapper]["retriggerBlendDuration"] = takes
                for e in machine["globalTransitions"][:machine["numGlobalTransitions"]]:
                    if e["toState"]["value"] == wrapper:
                        e["duration"] = takes
            for st, nb in group:
                if own(st, nb) != takes:
                    out.append(f"state {st.name}: machine {nb.machine['debugName']} is full, so it sits in a machine of its own: from the game's "
                               f"states it fades in over {takes:.3g} s, as the first there does, not over {own(st, nb):.3g} s")
    return out


def add_states(value, types, mod, added_states, facts, joints):
    """`value`: a decoded graph, changed in place. `added_states`: states(), their .clip the clip's GUID. `facts`: playergraph's clip_facts.
    `joints`: the skeleton's. -> {"states", "nodes", "nodesAdded", "nested", "warnings"}. Raises FromError with every state that does not
    go in."""
    enc, dec = Encoder(types), Decoder(types, max_array=PG.MAX_ARRAY)
    pristine = copy.deepcopy(value)
    before = _depth(value)
    try:
        PG.check_uses(types)
        g = PG.Graph(value)
    except PG.MergeOff as e:
        raise FromError(f"the graph cannot take new states: {e}") from e
    if not g.machines:
        raise FromError("the graph has no state machine: nothing picks a state in it, so none can be added")
    _templates(g, types)
    rules = Rules(g)
    report = PG._new_report()
    plan = PG._accept(g, types, added_states, facts, report, rules=(rules.resolve, rules.support, rules.neighbour))
    refused = [st for st in added_states if st.status == "refused"]
    if refused:
        said = [st.reason.replace("the player's graph", "the graph").replace("the player's is", "the graph's is") for st in refused]
        raise FromError("; ".join(said))
    added = [(st, nb) for M, items, _, _ in plan.values() for st, nb in items]
    nested = {st.name for _, _, groups, _ in plan.values() for _, group, _, _ in groups or () for st, _ in group}
    left = [w for st, nb in added for w in _left_out(g, st, nb, st.name in nested)]  # read before the graph changes
    new_ids, machines, lists, selects = PG._build(g, types, plan, report)
    merged = value["nodeDefinitions"]
    left += _nested_fades(plan, merged)
    taken = {n["value"]["id"]["value"] for n in merged} | g.ids
    nodes = Nodes(g, taken)
    _made_over(g, nodes, merged, added)
    for st, nb in added:
        own = st.rids["cond"]
        if nb.own_ways and not any(own in _children(n["value"]) for n in merged + [w for w, _ in nodes.made]):
            merged[:] = [n for n in merged if n["value"]["id"]["value"] != own]  # its ways in have compares of their own
            new_ids.discard(own)
    machines = machines | _ways_above(g, types, nodes, mod, added)
    for w, before in nodes.made:  # in the order made: what a node reads was made before it
        at = next(i for i, n in enumerate(merged) if n["value"]["id"]["value"] == before)
        merged.insert(at, w)
        new_ids.add(w["value"]["id"]["value"])
    try:
        PG.validate(types, pristine, value, machines, lists, selects, new_ids)
        raw = enc.encode(PG.GRAPH_TYPE, value)
        if dec.decode(PG.GRAPH_TYPE, raw) != value:
            raise FromError("the new graph does not decode to itself")
    except PG.MergeOff as e:
        raise FromError(f"the new graph does not check out: {e}") from e
    except (DecodeError, EncodeError) as e:
        raise FromError(f"{type(e).__name__}: {e}") from e
    after = _depth(value)
    if before is not None and after is not None and after > max(before, posestack.room(joints)):
        raise FromError(f"with the new states up to {after} poses are stacked at once, and {joints} joints have room for {posestack.room(joints)}: "
                        "add fewer states (past 34 they are put into machines of their own)")
    warnings = list(dict.fromkeys([nb.note for _, nb in added if nb.note] + left + [f"state {st.name}: {w}" for st, _ in added for w in st.warnings]))
    out = {}
    for st, nb in added:
        out[st.name] = {"id": f"0x{st.id:08x}", "guid": st.guid, "engine": None, "kind": nb.kind,
                        "like": f"{nb.machine['debugName']}/{nb.state['debugName']}"}
    return {"states": {st.name: out[st.name] for st in added_states}, "nodes": len(value["nodeDefinitions"]), "nodesAdded": len(new_ids),
            "nested": any(groups for _, _, groups, _ in plan.values()), "warnings": warnings}
