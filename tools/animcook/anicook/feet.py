# SPDX-License-Identifier: MIT
"""A graph's "feet": the game's own foot solver (GenericFeetIKSolver) under a creature, and the legs it needs.

    "feet": { "legs": [["thigh_L", "lower_leg_L", "hind_foot_L", "r_toe_L"], ...],   // from the joint the solver starts with down to the foot
              "along": { "r_hoof_L": "r_toe_L" },                  // joints that hang on a leg's joint and go where it goes
              "off": ["jump", "leap"],                             // states in which the solver rests
              "strength": "hooves",                                // a number of the mod's own: 0 no solver, 1 all of it
              "settings": { "raycastSettings": { "startOffset": 0.5 } } }  // the game's FeetIKSettings, field by field

The solver wants legs: joints that hang on each other, their bones along the joints' own x axes. A skeleton whose legs hang already stays as it is.
One whose joints all hang on the root (every clip says where each joint stands in the body, and so they mix) gets its legs from the cook: the skeleton
says what hangs on what, and the graph makes those joints after all mixing (CharacterToLocalPose). What the graph mixes in (defaultPose) and the
bind matrices stay places in the body. docs/kiln/modding/animations.md "Foot solvers"."""
import copy
import math

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.animgraph import STATE_INPUT
from kfc.util import fnv1a32


SETTINGS_TYPE = "keen::anim_graph::tool_graph::FeetIKSettings"
WORDS = ("legs", "along", "off", "strength", "settings", "solver")
ALONG_X = 1e-3  # how far, in metres, a leg's next joint may lie beside the x axis of the one above it
# The game copies the joints of all legs into a list of this size when it makes a creature's graph, and stops itself when they don't fit.
MOST_JOINTS = 256

# The numbers a solver has unless the mod says others: a four-legged creature's (the War Horse mod's, tried in the game). The keys are the game's
# own; updateRate is a count, everything else a float.
DEFAULTS = {
    "computeSettings": {
        "blendInTime": 0.3, "blendOutTime": 0.0, "blendPlaneVelocity": 0.4, "pelvisVerticalVelocity": 10.0, "floatGroundBlendingVelocity": 5.0,
        "reachTolerance": 0.01, "poleDistance": 0.4, "angleValidityThreshold": 45.0, "flatGroundMaxAngle": 10.0,
        "heightDifferenceSettings": {"maxFootHeightDifferenceAllowedStand": 1.0, "maxFootHeightDifferenceAllowedCrouch": 1.0},
        "disableIKFootMinDistance": 0.15, "disableIKFootMaxDistance": 0.35, "maxSpeedForPelvisMotionBlending": 5.0,
    },
    "raycastSettings": {"updateRate": 1, "startOffset": 0.7, "distanceThreshold": 0.01},
    "advancedFootPositionSettings": {"minFootAnkleAngle": 115.0, "maxFootAnkleAngle": 125.0, "horizontalHeelMaxOffset": 11.0,
                                     "verticalHeelMaxOffset": 10.0, "blendInVelocity": 10.0, "blendOutVelocity": 25.0},
}


class FeetError(ValueError):
    pass


def _name(v):
    return isinstance(v, str) and bool(v)


def _merge(into, given, at):
    if not isinstance(given, dict):
        raise FeetError(f"{at}: an object of the game's fields, not {given!r}")
    for k, v in given.items():
        here = f"{at}.{k}"
        if k not in into:
            raise FeetError(f"{here}: the game has no such setting (here: {', '.join(into)})")
        if isinstance(into[k], dict):
            _merge(into[k], v, here)
        elif isinstance(into[k], int):
            if isinstance(v, bool) or not isinstance(v, int) or not 0 <= v <= 255:
                raise FeetError(f"{here}: a whole number from 0 to 255, not {v!r}")
            into[k] = v
        else:
            if isinstance(v, bool) or not isinstance(v, (int, float)) or not math.isfinite(v) or abs(v) > 3.4e38:
                raise FeetError(f"{here}: a number the game can hold, not {v!r}")
            into[k] = float(v)


def read(spec):
    """The word as written -> {legs, along, off, strength, settings (all of them), solver}. No skeleton is looked at."""
    if not isinstance(spec, dict):
        raise FeetError(f"feet: an object with \"legs\", not {spec!r}")
    for k in spec:
        if k not in WORDS:
            raise FeetError(f"feet.{k}: not a word of \"feet\" (there are: {', '.join(w for w in WORDS if w != 'solver')})")
    legs = spec.get("legs")
    if not isinstance(legs, list) or not legs:
        raise FeetError("feet.legs: a list of legs, each the joints from the one the solver starts with down to the foot")
    top, below = {}, {}  # joint -> the leg it is the top of / hangs inside
    for i, leg in enumerate(legs):
        if not isinstance(leg, list) or len(leg) < 2 or not all(_name(j) for j in leg):
            raise FeetError(f"feet.legs[{i}]: two joint names or more, from the top of the leg down to the foot, not {leg!r}")
        for k, j in enumerate(leg):
            seen = below.get(j, top.get(j) if k else None)  # two legs may begin at one joint; below it each has its own
            if seen is not None or (k and j in leg[:k]):
                raise FeetError(f"feet.legs[{i}]: {j!r} is in feet.legs[{i if seen is None else seen}] already: below its top a joint belongs to one leg")
            (below if k else top)[j] = i
    if len(legs) > 255:
        # Class 1: numGenericFeetIKCount is u8.
        raise FeetError(f"feet.legs: {len(legs)} legs, the game counts them in a byte")
    in_leg = dict(top, **below)
    along = spec.get("along", {})
    if not isinstance(along, dict):
        raise FeetError("feet.along: { \"joint\": \"the leg's joint it hangs on\" }")
    for child, parent in along.items():
        if child in in_leg:
            raise FeetError(f"feet.along.{child}: a joint of feet.legs[{in_leg[child]}] already: it hangs on the joint above it there")
        if not _name(parent) or parent not in in_leg and parent not in along:
            raise FeetError(f"feet.along.{child}: {parent!r} is not a joint of a leg, or one that hangs along one")
        walk, passed = child, set()
        while walk in along:
            if walk in passed:
                raise FeetError(f"feet.along.{child}: leads back to itself")
            passed.add(walk)
            walk = along[walk]
    off = spec.get("off", [])
    if not isinstance(off, list) or not all(_name(x) for x in off):
        raise FeetError(f"feet.off: a list of state names, not {off!r}")
    for word in ("strength", "solver"):
        if spec.get(word) is not None and not _name(spec[word]):
            raise FeetError(f"feet.{word}: a name, not {spec[word]!r}")
    settings = copy.deepcopy(DEFAULTS)
    _merge(settings, spec.get("settings", {}), "feet.settings")
    return {"legs": [list(x) for x in legs], "along": dict(along), "off": list(off), "strength": spec.get("strength"), "settings": settings,
            "solver": spec.get("solver")}


def wanted(feet, sk):
    """{joint: the joint it must hang on}, by index, in the order the word names them."""
    want = {}
    for i, leg in enumerate(feet["legs"]):
        for j in leg:
            if j not in sk.index:
                raise FeetError(f"feet.legs[{i}]: the skeleton has no joint {j!r}")
        for above, under_ in zip(leg, leg[1:]):
            want[sk.index[under_]] = sk.index[above]
    for child, parent in feet["along"].items():
        for j in (child, parent):
            if j not in sk.index:
                raise FeetError(f"feet.along.{child}: the skeleton has no joint {j!r}")
        want[sk.index[child]] = sk.index[parent]
    return want


def _turned(q, v):
    from .gltfdoc import qmul  # in the functions: graphgen imports this module, and its other users have no tools/modelcook on their path

    x, y, z, _ = qmul(qmul(q, (*v, 0.0)), (-q[0], -q[1], -q[2], q[3]))
    return (x, y, z)


def _seen_from(a, b):
    """The rest (t, q, s) of b, a place in the body as a's is, as seen from a."""
    from .gltfdoc import qmul

    back = (-a[1][0], -a[1][1], -a[1][2], a[1][3])
    q = qmul(back, b[1])
    n = math.sqrt(sum(c * c for c in q))
    return _turned(back, [m - k for m, k in zip(b[0], a[0])]), tuple(c / n for c in q), b[2]


def legs_of(feet, sk):
    """The skeleton with legs, when the cook has to make them: -> a Skeleton whose joints hang as the word says, or None when they do already."""
    want = wanted(feet, sk)
    loose = [(c, p) for c, p in want.items() if sk.parents[c] != p]
    hung = None
    if loose:
        root = sk.names[0]
        child, parent = loose[0]
        other = next((i for i, p in enumerate(sk.parents) if i and p != 0), None)
        if other is not None:
            raise FeetError(f"feet: {sk.names[child]!r} does not hang on {sk.names[parent]!r}, and {sk.names[other]!r} hangs on "
                            f"{sk.names[sk.parents[other]]!r}, not on the root {root!r}. The cook makes legs in a skeleton whose joints all hang on "
                            "the root (places in the body), or leaves alone one whose legs hang already: hang them all in the model, or none")
        t, q, _ = sk.rest[0]
        if max(map(abs, t)) > 1e-5 or max(abs(q[0]), abs(q[1]), abs(q[2])) > 1e-5 or abs(abs(q[3]) - 1) > 1e-5:
            raise FeetError(f"feet: the root {root!r} is moved or turned (at {tuple(round(x, 4) for x in t)}, turn {tuple(round(x, 4) for x in q)}): "
                            "the joints' places are read as places in the body only under a root that is neither. Apply the object's transform in the model")
        for c, p in want.items():
            if p > c:
                raise FeetError(f"feet: {sk.names[c]!r} must come after {sk.names[p]!r}, the joint it hangs on: in a rig whose joints all hang on "
                                "the root that order is the order of the root's children in the file. Order the bones so in the model")
        for p in dict.fromkeys(want.values()):
            if max(abs(x - 1) for x in sk.rest[p][2]) > 1e-4:
                # Class 5: _seen_from assumes unit-scale parent bones when re-parenting a flat-root skeleton.
                raise FeetError(f"feet: {sk.names[p]!r} has a scale of its own ({tuple(round(x, 4) for x in sk.rest[p][2])}): a joint that others "
                                "hang on has none. Apply the scale in the model")
        # every joint but the root is read from the one it hangs on; those that stay on the root keep their places
        parents = [want.get(i, p) for i, p in enumerate(sk.parents)]
        rest = [r if i == 0 else _seen_from(sk.rest[parents[i]], r) for i, r in enumerate(sk.rest)]
        from .skeleton import Skeleton

        hung = Skeleton(sk.names, parents, rest, sk.nodes, sk.guid, sk.source)
    return hung


def left_behind(feet, sk):
    """{joint: the leg's joint next to it} of the joints that stand on a leg and stay on the root, in a rig whose legs the cook makes: when the solver
    moves the leg they stay where the clip has them, and the mesh stretches. `sk`: the skeleton as the model has it, places in the body.
    One in the very place of the foot, or of a joint that goes along with it, is a mark, there on purpose: it keeps the place the clip gives it."""
    want, tops, out = wanted(feet, sk), {sk.index[leg[0]] for leg in feet["legs"]}, {}
    ends = {sk.index[leg[-1]] for leg in feet["legs"]}
    ends |= {i for i, up in want.items() if up in ends}
    for i, name in enumerate(sk.names):
        if i == 0 or i in want or i in tops or any(math.dist(sk.rest[i][0], sk.rest[e][0]) < 1e-4 for e in ends):
            continue
        for leg in feet["legs"]:
            at = [sk.rest[sk.index[j]][0] for j in leg]
            long = sum(math.dist(a, b) for a, b in zip(at, at[1:]))
            near, down = [], 0.0  # each bone's: how far off it the joint is, how far down the leg, at which joint
            for k, (a, b) in enumerate(zip(at, at[1:])):
                bone = math.dist(a, b)
                part = sum((m - n) * (o - n) for m, n, o in zip(sk.rest[i][0], a, b)) / (bone * bone) if bone else 0.0
                part = min(1.0, max(0.0, part))
                spot = [n + (o - n) * part for n, o in zip(a, b)]
                near.append((math.dist(sk.rest[i][0], spot), down + bone * part, k + (part == 1.0)))
                down += bone
            off, down, k = min(near)
            # beside the top of a leg there is the body too; near the foot there is only what belongs to it
            if down > long / 10 and off < long / (4 if k == len(leg) - 1 else 10):
                out[name] = leg[k]
                break
    return out


def check_bones(feet, sk):
    """The solver turns a leg's joints by building them anew, x axis along the bone, as far from each other as they are.
    Returns warnings for scaled leg/ancestor bones or bones not lying along +x (cooked as asked, never refused)."""
    from .skeleton import ROOT_PARENT

    warns = []
    for i, leg in enumerate(feet["legs"]):
        line = [sk.index[j] for j in leg]
        while sk.parents[line[0]] != ROOT_PARENT:
            line.insert(0, sk.parents[line[0]])
        for j in line:  # from the skeleton's root down to the foot
            scale = sk.rest[j][2]
            if max(abs(x - 1) for x in scale) > 1e-4:
                warns.append(f"feet.legs[{i}]: {sk.names[j]!r}, {'of' if sk.names[j] in leg else 'above'} this leg, has a scale of its own "
                             f"({tuple(round(x, 4) for x in scale)}): cooked as asked, but the foot solver does not know of scale and puts the foot "
                             "where no ground is (known to work at scale 1). Apply the scale in the model")
        for above, under_ in zip(leg, leg[1:]):
            x, y, z = sk.rest[sk.index[under_]][0]
            if not (x > 0 and math.hypot(y, z) < ALONG_X):
                warns.append(f"feet: the bone {above} -> {under_} does not lie along {above!r}'s x axis ({under_!r} is at ({x:.3f}, {y:.3f}, {z:.3f}) "
                             f"as seen from it): cooked as asked, but the foot solver aims a leg by that axis (known to work within {ALONG_X:g} m). "
                             f"Turn {above!r} in the model so that its -x axis, as the glTF file has it, points at {under_!r} (the game mirrors x), "
                             "keep the mesh where it is (the joint's inverse bind matrix changes with it), and cook again. In Blender, in the armature's "
                             f"Edit Mode: the bone {above!r} stands across the leg, its head where it is, not connected, and turned until its -X points at "
                             f"the head of {under_!r} (\"Foot solvers\" in Kiln's animations.md)")
    return warns


def skeleton_value(sk, hung, guid):
    """The cooked skeleton of one with legs made: what hangs on what and how those stand to each other. The pose the graph mixes in (defaultPose)
    and the bind matrices are the unhung skeleton's, places in the body."""
    from .skeleton import ROOT_PARENT

    value = sk.value(guid)
    value["jointParentIndices"] = list(hung.parents)
    for joint, (t, q, _) in zip(value["defaultPoseJoints"], hung.rest):
        joint["position"] = dict(zip("xyz", map(float, t)))
        joint["orientation"] = dict(zip("xyzw", map(float, q)))
    assert all(p == ROOT_PARENT or p < i for i, p in enumerate(hung.parents))
    return value


def off_values(feet, states, state_ids, warn):
    """The state ids the solver rests in, in the word's order. `states`: the block's states; `state_ids`: {name: (value, guid, engine)}. A state may be
    named by the engine's state it is (the blocks' "fall" is the graph's "Fall")."""
    out, names = [], []
    for given in feet["off"]:
        name = given if given in states else next((n for n, s in state_ids.items() if s[2] and s[2].lower() == given.lower()), None)
        if name is None:
            raise FeetError(f"feet.off: there is no state {given!r} (there are: {', '.join(states)})")
        names.append(name)
        if state_ids[name][0] not in out:
            out.append(state_ids[name][0])
    for name in names:
        before = next((n for n, s in states.items() if s.get("then") == name), None)
        if before is not None and before not in names:
            warn(f"feet.off has {name!r} and not {before!r}, which goes on to it by itself: the state stays {before!r}'s then, and the solver works on")
    return out


def add(comp, value, feet, strength):
    """The solver behind the finished graph. `value`: the graph without it; `strength`: the id of the number that sets it, or None.
    -> the sidecar's {solver, count}."""
    n, skeleton = comp.n, comp.skeleton
    total = sum(map(len, feet["legs"]))
    if total > MOST_JOINTS:
        comp.warnings.append(f"graph {comp.name}: feet.legs: the legs have {total} joints together, a joint at the top of several counted for each: "
                             f"cooked as asked, but known to work up to {MOST_JOINTS} (the game copies them into a {MOST_JOINTS}-slot list and stops itself on more)")
    if skeleton.source != "game":  # a game creature's bones are the game's
        bone_sk = (legs_of(feet, skeleton) or skeleton) if comp.make_legs else skeleton
        for w in check_bones(feet, bone_sk):
            comp.warnings.append(f"graph {comp.name}: {w}")
    for i, leg in enumerate(feet["legs"]):
        if len(leg) == 2:
            comp.warnings.append(f"graph {comp.name}: feet.legs[{i}]: a leg of two joints has no knee to bend: the solver leaves {leg[1]!r} where the clip "
                                 "has it")
    if feet["settings"]["computeSettings"]["blendPlaneVelocity"] >= 2:
        comp.warnings.append(f"graph {comp.name}: feet.settings.computeSettings.blendPlaneVelocity: a share of the way in each frame, 1 is all of it: "
                             "from 2 on a foot goes farther past its place each time, and the legs fly apart")
    stay = left_behind(feet, skeleton) if comp.make_legs else {}
    if stay:
        comp.warnings.append(f"graph {comp.name}: feet: on a leg, but in neither \"legs\" nor \"along\": "
                             + ", ".join(f"{j!r} (at {of!r})" for j, of in stay.items()) + ". Such a joint stays where the clip has it when the solver "
                             "moves the leg, and the mesh stretches. Name it in \"along\" with the leg's joint it goes with")
    base = f"{comp.mod}.{feet['solver'] or comp.name}.feet"
    solver = fnv1a32(base.encode())  # one name in every graph of the creature, its component names it too
    off = off_values(feet, comp.spec["states"], comp.state_ids, lambda m: comp.warnings.append(f"graph {comp.name}: {m}"))
    air = n.id_equals_any("feet.air", STATE_INPUT, off) if off else 0
    chains = [fnv1a32(f"{base}.{leg[-1]}".encode()) for leg in feet["legs"]]
    solved = n.foot_solver(solver, "feet.solver", chains, n.post_input("feet.in"), air)
    if strength is not None:  # between the pose before the solver and its own, by the mod's number
        solved = n.blend("feet.strength", strength, [(0.0, n.post_input("feet.before")), (1.0, solved)], circular=False)
    value["postProcessRootNode"] = {"value": n.pose("feet.out", solved)}
    value["genericFeetIkNodeId"] = {"value": solver}
    value["numGenericFeetIKCount"] = len(chains)
    value["ikChains"] = [{"hash": {"value": c}, "start": skeleton.index[leg[0]], "effector": skeleton.index[leg[-1]]}
                         for c, leg in zip(chains, feet["legs"])]
    return {"solver": f"0x{solver:08x}", "count": len(chains)}
