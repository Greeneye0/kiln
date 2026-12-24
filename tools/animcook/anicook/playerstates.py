# SPDX-License-Identifier: MIT
"""A mod's player-state definitions: <mod>/assets/player-states.json, format 1. Schema: schema/player-states.schema.json.

    { "format": 1,
      "states": {
        "cinder-slash-1": { "clip": "cinder_slash_1", "like": "Attack_Sword_Shield_01" },
        "cinder-guard":   { "clip": "cinder_guard", "like": "Block_FullBody", "loop": true, "blendIn": 0.12, "speed": 1.1 } } }

Strict JSON (no comments, no trailing commas, no NaN, no byte order mark); a key twice and an unknown key are errors. The mod id, and
the "side" and "clients" a mod with player states must state, come from the nearest kiln.mod.json above the file, or from arguments.
A wrong state is left out with its reason; the others stay. Whether `like` names a state that may be a neighbour, and whether the
clip is served and fits the player's skeleton, is decided by the merge (playergraph.py), which needs the game's graph.

A pose ("kind": "pose") plays one clip, or since 0.2.0-dev.33.28 a blend of clips by a number the mod sets while the pose runs, written as
a creature's graph writes one:

    "sway": { "kind": "pose", "like": "SM_Main/Parry_FullBody",
              "blend": { "input": "side", "clips": { "-1": "left", "0": { "blend": { "input": "ahead", "clips": { ... } } }, "1": "right" } } }

Since 0.2.0-dev.33.28 as well: a pose with "loop": false plays once and holds its last picture, and one with "timed": true loops from a start the
server sets. Both are placed by the server's clock: a number, start_id(), says at which moment of it the clip began, and the clip reads
another, progress_id(), the seconds since then, which Kiln writes right before the graph is evaluated.

Ids: the state's GUID is derive(mod, "state", name) (Kiln.Blocks' BlockIds rule); its id in the graph is FNV-1a-32 of the GUID's 16
bytes. A clip given by name is derive(mod, "clip", name), a clip written as a GUID is that GUID. A number of the mod's own is the FNV-1a-32 of
derive(mod, "input", name), as in a creature's graph.
"""
import json
import math
import re
import struct
from pathlib import Path

from kfc import modjson as J
from kfc.animgraph import fnv_guid

from .graphgen import ENGINE_FLOATS, derive, progress_id, start_id

FORMAT = 1
FILE_NAME = "player-states.json"
TOP_KEYS = ("format", "states")
STATE_KEYS = ("clip", "like", "blendIn", "loop", "speed", "kind", "blend", "timed")
BLEND_KEYS = ("input", "clips", "smoothing", "circular")
NAME_MAX = 64  # characters (Unicode code points)
BLEND_MAX = 5.0  # seconds known to work; longer blends warn, never refuse
SMOOTHING = 0.2  # a blend's default, as a creature's graph has it
BLEND_DEPTH = 4  # known-to-work nesting (the game's own graphs go three deep); deeper warns
# Deeper is refused. All mods share the player's graph, and the game stacks its poses in 131,072 bytes without looking at the end (posestack.py):
# 26 poses for the player's 102 joints. Counted on the game's graph (12-23), a pose in SM_Main has room for 13 of them even if each node nobody
# has read costs two more. A blend N deep takes N + 1, a nested machine two at most.
BLEND_DEPTH_MOST = 8
GAME_FLOATS = dict(ENGINE_FLOATS, groundSpeed=0x251EA4F4)  # the game's numbers by name, as Kiln.PlayerAnim's GraphInputId has them
POSE_NUMBERS = 2  # numbers of its own a pose reads: the places of the game's that the player's graph never reads (playergraph.SPARE_FLOATS)
BLEND_VALUE = re.compile(r"\s*[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?\s*", re.A)  # as a creature's graph writes a value
NEED_SIDE, NEED_CLIENTS = "both", "mod"
GUID_RE = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
_UNSET = object()
_SPACE = " \t\n\r\f\v"


class DefinitionError(Exception):
    """The file as a whole cannot be read: no state of it loads."""


def f32(x):
    """`x` rounded to float32, the way the graph stores it (round to nearest, ties to even)."""
    return struct.unpack("<f", struct.pack("<f", float(x)))[0]


def game_float(v):
    """`v` as the game's 32-bit float holds it, or None: no number, not finite, or too large for one."""
    try:
        v = f32(v)
    except (TypeError, ValueError, OverflowError):
        return None
    return v if math.isfinite(v) else None


def number_id(mod, name):
    """The id of a number of the mod's own in an animation graph."""
    return fnv_guid(derive(mod, "input", name))


def state_guid(mod, name):
    return derive(mod, "state", name)


def clip_guid(mod, clip):
    """A clip of this mod's cook by name, or a GUID written out (36 characters, any case; returned lower case)."""
    return clip.lower() if GUID_RE.match(clip) else derive(mod, "clip", clip)


def manifest_reason(mod, side, clients):
    """Why a mod's player states cannot load at all, or None. The server evaluates the player's graph and every player's game draws
    it, so the mod has to load on both sides and Kiln.Network has to keep players without it out, which it does only for a
    "clients" written out in the manifest."""
    if side == NEED_SIDE and clients == NEED_CLIENTS:
        return None
    return (f"mod {mod}: player states have to be on the server and on every player's game: set \"side\": \"both\" and "
            f"\"clients\": \"mod\" in kiln.mod.json")


class Blend:
    """Clips, or blends again, by the value of one number. `items`: [(value, clip reference, clip GUID or Blend)] by rising value."""

    def __init__(self, name, number, own, smoothing, circular, items):
        self.name, self.number, self.own, self.smoothing, self.circular, self.items = name, number, own, smoothing, circular, items

    def blends(self):
        """This blend and those in it, from the outside in, by rising value."""
        out = [self]
        for _, _, what in self.items:
            if isinstance(what, Blend):
                out += what.blends()
        return out

    def clips(self):
        """[(reference, GUID)] of every clip, by rising value."""
        out = []
        for _, ref, what in self.items:
            out += what.clips() if isinstance(what, Blend) else [(ref, what)]
        return out


class State:
    """One definition. `status` is None while nothing has refused it, "refused" with `reason` after, "live" once merged."""

    def __init__(self, mod, name):
        self.mod, self.name = mod, name
        self.clip_ref = self.clip = self.like = None
        self.blend_in = self.loop = self.speed = None
        self.guid = state_guid(mod, name)
        self.id = fnv_guid(self.guid)
        self.kind = self.machine = None
        self.pose = self.timed = False
        self.blend = None
        self.status = self.reason = None
        self.warnings = []

    def warn(self, text):
        if text not in self.warnings:
            self.warnings.append(text)

    def clips(self):
        """[(reference, GUID)] of every clip the state plays."""
        return [(self.clip_ref, self.clip)] if self.blend is None else self.blend.clips()

    def numbers(self):
        """[(name, id)] of the numbers of the mod's own that the state reads, each once, in the order a server fills them."""
        found = {}
        for b in self.blend.blends() if self.blend is not None else ():
            if b.own:
                found.setdefault(b.number, b.name)
        return [(name, number) for number, name in found.items()]

    def refuse(self, why):
        """Refuse with `why` (the text after "mod <mod>, state <name>: "). A state refused once stays refused with its first reason."""
        if self.status != "refused":
            self.status, self.reason = "refused", f"mod {self.mod}, state {self.name}: {why}"

    def key(self):
        """Sort key of rule 11: mod id, then state name, as UTF-8 bytes."""
        return self.mod.encode(), self.name.encode()

    def entry(self):
        """The report's line for this state (the run-time status has the same fields)."""
        out = {"mod": self.mod, "name": self.name, "guid": self.guid, "id": f"0x{self.id:08x}", "kind": self.kind, "like": self.like,
               "machine": self.machine, "status": self.status, "reason": self.reason}
        if self.numbers():
            out["numbers"] = [{"name": name, "id": f"0x{number:08x}"} for name, number in self.numbers()]
        if self.timed:
            out["start"] = f"0x{start_id(self.id):08x}"
        if self.warnings:
            out["warnings"] = list(self.warnings)
        return out


class ModStates:
    def __init__(self, mod, side, clients, source, states):
        self.mod, self.side, self.clients, self.source, self.states = mod, side, clients, source, states


class _Pairs(list):
    """An object as its (key, value) pairs, so that a key given twice is seen."""


def _strict_json(text, where):
    def no_constant(name):
        raise DefinitionError(f"{where}: {name} is not JSON")
    try:
        return json.loads(text, object_pairs_hook=_Pairs, parse_constant=no_constant)
    except json.JSONDecodeError as e:
        raise DefinitionError(f"{where}: not strict JSON: {e}") from e


def _number(v):
    return isinstance(v, (int, float)) and not isinstance(v, bool)


def _check_blend(st, value, at, depth):
    """-> (the Blend, None), or (None, the first thing wrong with it)."""
    if not isinstance(value, _Pairs):
        return None, f"{at}: an object with \"input\" and \"clips\""
    keys = [k for k, _ in value]
    twice = sorted({k for k in keys if keys.count(k) > 1})
    if twice:
        return None, f"{at}: key {', '.join(twice)} given twice"
    unknown = sorted(set(keys) - set(BLEND_KEYS))
    if unknown:
        return None, f"{at}: unknown keys {', '.join(unknown)} (known: {', '.join(BLEND_KEYS)})"
    d = dict(value)
    name = d.get("input")
    if not isinstance(name, str) or not 1 <= len(name) <= NAME_MAX or name.startswith("0x") or ":" in name:
        return None, f"{at}: input: a number of this mod's by name, or one of the game's ({', '.join(GAME_FLOATS)})"
    smoothing = d.get("smoothing", SMOOTHING)
    if not _number(smoothing) or game_float(smoothing) is None or smoothing < -1:
        return None, f"{at}: smoothing: -1 (none) or more, and finite at game precision"
    circular = d.get("circular", False)
    if not isinstance(circular, bool):
        return None, f"{at}: circular: true or false"
    clips = d.get("clips")
    if not isinstance(clips, _Pairs):
        return None, f"{at}: clips: an object of clips by the number's value"
    if len(clips) < 2:
        return None, f"{at}: a blend mixes two clips or more"
    items = []
    for text, what in clips:
        v = game_float(text) if BLEND_VALUE.fullmatch(text) else None
        if v is None:
            return None, f"{at}: {text!r} is not a number the game can hold: the clips of a blend are keyed by the number's value"
        if any(v == x[0] for x in items):
            return None, f"{at}: {text!r}: two clips at one value"
        here = f"{at} {text.strip(_SPACE)}"
        if isinstance(what, str) and what:
            items.append((v, what, clip_guid(st.mod, what)))
        elif isinstance(what, _Pairs) and [k for k, _ in what] == ["blend"]:
            if depth >= BLEND_DEPTH_MOST:
                return None, f"{here}: blends go {BLEND_DEPTH_MOST} deep at most: each one more takes room in the game's fixed pose stack, and the game does not check its end"
            if depth >= BLEND_DEPTH:
                st.warn(f"blend: nested more than {BLEND_DEPTH} deep (the game's own graphs go 3 deep; deeper blends stack more poses against the 131,072-byte pose stack)")
            inner, why = _check_blend(st, what[0][1], here, depth + 1)
            if why:
                return None, why
            items.append((v, None, inner))
        else:
            return None, f"{here}: a clip's name or GUID, or {{\"blend\": ...}}"
    items.sort(key=lambda x: x[0])
    own = name not in GAME_FLOATS
    return Blend(name, number_id(st.mod, name) if own else GAME_FLOATS[name], own, game_float(smoothing), circular, items), None


def _check_state(st, value):
    """Fills `st` from its object; returns the problems found, in a fixed order."""
    problems = []
    name = st.name
    if not 1 <= len(name) <= NAME_MAX or "/" in name:
        problems.append(f"a state name has 1 to {NAME_MAX} characters and no '/'")
    if not isinstance(value, _Pairs):
        return problems + ["a state is an object: {\"clip\": ..., \"like\": ...}"]
    keys = [k for k, _ in value]
    twice = sorted({k for k in keys if keys.count(k) > 1})
    if twice:
        problems.append(f"key {', '.join(twice)} given twice")
    unknown = sorted(set(keys) - set(STATE_KEYS))
    if unknown:
        problems.append(f"unknown keys {', '.join(unknown)} (known: {', '.join(STATE_KEYS)})")
    d = dict(value)
    clip, like = d.get("clip"), d.get("like")
    if "blend" in d:
        if "clip" in d:
            problems.append("clip or blend, not both")
        st.blend, why = _check_blend(st, d["blend"], "blend", 1)
        if why:
            problems.append(why)
        elif len(st.numbers()) > POSE_NUMBERS:
            problems.append(f"blend: {len(st.numbers())} numbers of its own ({', '.join(n for n, _ in st.numbers())}): a pose has {POSE_NUMBERS} at most")
    elif not isinstance(clip, str) or not clip:
        problems.append("clip: a clip name of this mod's cook or a GUID")
    else:
        st.clip_ref, st.clip = clip, clip_guid(st.mod, clip)
    if not isinstance(like, str) or not like:
        problems.append("like: a state of the player's graph, State or Machine/State")
    else:
        st.like = like
        parts = like.split("/")
        if len(parts) > 2 or not all(parts):
            problems.append(f"like {like!r}: State or Machine/State")
    if "blendIn" in d:
        v = d["blendIn"]
        fv = game_float(v) if _number(v) and v >= 0 else None
        if fv is None:
            problems.append("blendIn: 0 seconds or more (a float32)")
        else:
            st.blend_in = fv
            if fv > BLEND_MAX:
                st.warn(f"blendIn: above {BLEND_MAX:g} seconds (known to work from 0 to {BLEND_MAX:g}; longer blends are untested)")
    if "loop" in d:
        if not isinstance(d["loop"], bool):
            problems.append("loop: true or false")
        else:
            st.loop = d["loop"]
    if "kind" in d:
        if d["kind"] != "pose":
            problems.append("kind: pose")
        else:
            st.pose = True
            st.timed = st.loop is False  # it has to know when it began: a late or lost message must not play it again
            st.loop = st.loop is not False
    if "blend" in d and not st.pose:
        problems.append("blend: only a pose (\"kind\": \"pose\") blends its clips by a number")
    if "timed" in d:
        if not isinstance(d["timed"], bool):
            problems.append("timed: true or false")
        elif not st.pose:
            problems.append("timed: only a pose (\"kind\": \"pose\") is placed by the server's clock")
        elif st.timed and not d["timed"]:
            problems.append("timed: a pose that plays once is always placed by the server's clock")
        else:
            st.timed = d["timed"] or st.timed
    if st.timed and "speed" in d:
        problems.append("speed: a pose placed by the server's clock plays its clip as fast as it is cooked")
    if "speed" in d:
        v = d["speed"]
        ok = _number(v) and v > 0
        if ok:
            try:
                ok = 0 < f32(v) < float("inf")
            except OverflowError:
                ok = False
        if not ok:
            problems.append("speed: a number above 0 (a float32)")
        else:
            st.speed = f32(v)
    return problems


def parse(text, mod, side, clients, source=FILE_NAME):
    """`text` of a player-states.json of mod `mod`, whose manifest states `side` and `clients` (None: not written). -> ModStates.
    Raises DefinitionError when the file cannot be read at all."""
    where = f"mod {mod}: {source}"
    doc = _strict_json(text, where)
    if not isinstance(doc, _Pairs):
        raise DefinitionError(f"{where}: an object with \"format\" and \"states\"")
    keys = [k for k, _ in doc]
    twice = sorted({k for k in keys if keys.count(k) > 1})
    if twice:
        raise DefinitionError(f"{where}: key {', '.join(twice)} given twice")
    unknown = sorted(set(keys) - set(TOP_KEYS))
    if unknown:
        raise DefinitionError(f"{where}: unknown keys {', '.join(unknown)} (known: {', '.join(TOP_KEYS)})")
    d = dict(doc)
    if type(d.get("format")) is not int or d["format"] != FORMAT:
        raise DefinitionError(f"{where}: format {d.get('format')!r}, expected {FORMAT}")
    if not isinstance(d.get("states"), _Pairs):
        raise DefinitionError(f"{where}: \"states\": an object of states by name")
    pairs = d["states"]
    names = [k for k, _ in pairs]
    states, seen = [], {}
    for name, value in pairs:
        if name in seen:
            continue
        st = State(mod, name)
        seen[name] = st
        states.append(st)
        if names.count(name) > 1:
            st.refuse("defined twice in \"states\"")
            continue
        problems = _check_state(st, value)
        if problems:
            st.refuse("; ".join(problems))
    by_id = {}
    for st in states:
        by_id.setdefault(st.id, []).append(st)
    for same in by_id.values():
        if len(same) > 1:
            for st in same:
                others = ", ".join(o.name for o in same if o is not st)
                st.refuse(f"its state id 0x{st.id:08x} is the id of state {others} too: rename one")
    why = manifest_reason(mod, side, clients)
    if why:
        for st in states:
            st.status, st.reason = "refused", why + (f" (also {st.reason})" if st.reason else "")
    return ModStates(mod, side, clients, source, states)


def find_manifest(path):
    for d in Path(path).resolve().parents:
        m = d / "kiln.mod.json"
        if m.exists():
            return m
    return None


def load(path, mod=None, side=_UNSET, clients=_UNSET):
    """Read a player-states.json. Without `mod` the id, "side" and "clients" come from the nearest kiln.mod.json above it; with `mod`
    (tests, tools) `side` and `clients` must be given too (None: the key is not written)."""
    p = Path(path)
    if mod is None:
        m = find_manifest(p)
        if m is None:
            raise DefinitionError(f"{p}: no kiln.mod.json above it: player states need the mod's id")
        try:
            man = J.read(m)
        except (OSError, ValueError) as e:
            raise DefinitionError(f"{m}: {e}") from e
        mod = man.get("id")
        if not isinstance(mod, str) or not mod:
            raise DefinitionError(f"{m}: no \"id\"")
        side, clients = man.get("side"), man.get("clients")
    elif side is _UNSET or clients is _UNSET:
        raise TypeError("load(path, mod=...) needs side= and clients= as well (None when the manifest does not write the key)")
    try:
        raw = p.read_bytes()
    except OSError as e:
        raise DefinitionError(f"mod {mod}: {p}: {e}") from e
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as e:
        raise DefinitionError(f"mod {mod}: {p.name}: not UTF-8: {e}") from e
    if text.startswith("\ufeff"):
        raise DefinitionError(f"mod {mod}: {p.name}: starts with a byte order mark (strict JSON has none)")
    return parse(text, mod, side, clients, source=p.name)
