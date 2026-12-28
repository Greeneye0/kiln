# SPDX-License-Identifier: MIT
"""`kiln skeleton glider`: a glTF to shape a glider's wing on, from the installed game. It holds the joints of a game glider in the middle of its flying loop, the player's body in its gliding
pose as reference_body and the glider's own wing as reference_wing, standing to each other as in the game, and the flying loop, the dive and the two leans as animations (reference_fly and so on). All of it named reference_* is the game's own: a cook
leaves the meshes out, and `kiln pack` warns of a file that still holds one of them.

Everything follows from the glider's item: its `equipment.placedEntity` is the template of the wing, which names the model and the animation graph, and the graph names the skeleton and the
clips. The body's clips are those of the player's own graph while it glides. No clip is named here, so another glider of the game works the same way.

The game hangs the wing on the player's root joint (slot Root, no offset), so both stand in that joint's space: the flyer's head is at -z, their right hand at +x (glTF). In that space
the wing's joints are written, and the body is brought into it.

The pose is the average of the whole flying loop, joint by joint: the wing moves by some centimetres around it, so a model shaped there is right in the middle of the motion. It is made of
places and turns alone, as a bone at rest in Blender holds nothing else. The body and the wing are drawn with the average of what the game would draw.
"""
import math

from kfc import mesh as M
from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.archive import ResourceKey
from kfc.blob import Decoder

from . import skin as SK, steps as S  # skin puts tools/animcook on the path

from anicook.gltfdoc import compose, qmul, qnorm, qrot  # noqa: E402
from anicook.playergraph import PLAYER_GRAPH  # noqa: E402
from kfc import anim  # noqa: E402

NONE = "00000000-0000-0000-0000-000000000000"
STARTER = "Tool_Glider_T1"  # the glider a glider block starts from (Kiln.Blocks: ToolClass.Glider)
GLIDING = "SM_Gliding"  # the player graph's state machine for it
# the two numbers the game gives both graphs in flight: how steeply the nose points down, and how far the flyer leans to a side
PITCH, LEAN = 0xE9046158, 0x31E304E7
THROUGH = {"PoseResult": "input", "StateMachineState": "poseResult", "OffsetBone": "inputPose"}  # graph nodes that hand on another's pose; the offset moves flyer and wing as one
UNCHANGED = (0.0, 0.0, 0.0, 1.0)


def _value(k, t, guid, kind, what):
    ty = t.get(kind)
    key = ResourceKey(guid, ty["hash"], 0)
    if not k.has(key):
        raise S.StepError(f"{what} {guid} is not in this game's files as a {kind}")
    raw = k.read(key)
    return raw, Decoder(t, max_array=1 << 26).decode(ty, raw)


def find(k, t, want=None):
    """A glider of the game by its item's name (any case) or GUID, the starter's when None: {"name", "model", "graph"}."""
    ty = t.get("keen::ItemInfo")
    dec = Decoder(t)
    have = {}
    for key in k.resources_of_type(ty["hash"]):
        v = dec.decode(ty["hash"], k.read(key))
        equipment = v.get("equipment") or {}
        if equipment.get("slot") == "Glider" and equipment.get("placedEntity", NONE) != NONE:
            have[v.get("debugName") or str(key.guid)] = str(key.guid), equipment["placedEntity"]
    asked = str(want or STARTER).lower()
    name = next((n for n, (guid, _) in sorted(have.items()) if asked in (n.lower(), guid.lower())), None)
    if name is None:
        raise S.StepError(f"--glider {want or STARTER}: this game has no glider of that name; it has {', '.join(sorted(have)) or 'none'}")
    _, template = _value(k, t, have[name][1], "keen::ecs::TemplateResource", f"{name}'s wing")
    parts = {c["$type"].rpartition("::")[2]: c["value"] for c in template["components"]}
    try:
        return {"name": name, "model": parts["ModelResource"]["model"], "graph": parts["AnimationGraphResourceComponent2"]["animationGraph"]}
    except KeyError as e:
        raise S.StepError(f"{name}'s wing ({have[name][1]}) has no {e.args[0]}: it can't be read this way") from e


def flight(graph, machine=None, female=False):
    """What an AnimationGraphResource2_0 plays in level flight, and what it lays on top: (the loop's clip, [(input, the number it is for, clip that is added)]). It starts at the state machine
    of that name, or at the graph's root, and follows the changes that come by themselves (a start clip) to the state that stays."""
    nodes = {n["value"]["id"]["value"]: n["value"] for n in graph["nodeDefinitions"]}
    added = []

    def clip_of(v):
        other = v.get("animationGenderAlternative", NONE)
        return other if female and other != NONE else v["animation"]

    def on_top(i):
        v = nodes.get(i, {"type": None})
        if v["type"] in THROUGH:
            on_top(v[THROUGH[v["type"]]]["value"])
        elif v["type"] == "LayerBlend":
            on_top(v["base"]["value"])
            on_top(v["layer"]["value"])
        elif v["type"] == "BlendSpace_1D" and v.get("animationContentAdditive"):
            added.extend((v["parameterHash"]["value"] if isinstance(v["parameterHash"], dict) else v["parameterHash"], x["parameterValue"], clip_of(x))
                         for x in v["items"] if clip_of(x) != NONE)

    def stays(v):
        state, seen = v["entryState"]["value"], set()
        while state not in seen:
            seen.add(state)
            for c in (nodes[c["value"]] for c in v["transitions"]):
                if c.get("autoTransition") and c["fromState"]["value"] == state:
                    state = c["toState"]["value"]
                    break
        return state

    def base(i, above=()):
        v = nodes.get(i)
        if v is None or i in above:
            raise S.StepError("the animation graph of the flight leads nowhere: this game's differs from the ones known")
        above = (*above, i)
        if v["type"] in THROUGH:
            return base(v[THROUGH[v["type"]]]["value"], above)
        if v["type"] == "StateMachine":
            return base(stays(v), above)
        if v["type"] == "LayerBlend" and v["blendOptions"]["blendMode"] == "Additive":
            on_top(v["layer"]["value"])
            return base(v["base"]["value"], above)
        if v["type"] == "SampleAnimationClip":
            return clip_of(v)
        raise S.StepError(f"the animation graph of the flight has a {v['type']} where a clip is expected: this game's differs from the ones known")

    if machine is None:
        start = graph["rootNode"]["value"]
    else:
        start = next((i for i, v in nodes.items() if v["type"] == "StateMachine" and v.get("debugName") == machine), None)
        if start is None:
            raise S.StepError(f"the player's animation graph has no {machine}: this game's differs from the ones known")
    return base(start), added


class Rig:
    """A skeleton of the game and its clips, in the game's space."""

    def __init__(self, k, t, guid):
        self.k, self.t, self.guid = k, t, guid
        raw, self.value = _value(k, t, guid, "keen::ModelHierarchyResource", "skeleton")
        self.count = self.value["jointCount"]
        self.parents = [None if p == 0xFFFF else p for p in self.value["jointParentIndices"][:self.count]]
        self.rest = anim.parse_default_pose(raw)
        self.to_joint = [SK._matrix43(m) for m in self.value["skinToJointMatrices"][:self.count]]

    def clip(self, guid, added=False):
        """(frames a second, [[(place, turn, size) per joint] per frame]), each from its parent. A joint an added clip leaves out is not changed by it."""
        ty = self.t.get("keen::JointAnimation")
        key = ResourceKey(guid, ty["hash"], 0)
        if not self.k.has(key):
            raise S.StepError(f"clip {guid} is not in this game's files")
        c = anim.parse(self.k.read(key))
        if c.joint_count != self.count:
            raise S.StepError(f"clip {guid} moves {c.joint_count} joints and its skeleton {self.guid} has {self.count}")
        rest = ([UNCHANGED] * self.count, [(0.0,) * 3] * self.count, [(0.0,) * 3] * self.count) if added else self.rest
        out = []
        for f in range(c.frame_count + 1):
            turns, places, sizes = anim.sample_frame(c, max(0.0, min(float(f), c.frame_count - 1 + 0.999)), rest)
            out.append([(tuple(p), tuple(q), tuple(s)) for p, q, s in zip(places, turns, sizes)])
        return c.fps, out

    def world(self, pose):
        out = []
        for j, x in enumerate(pose):
            out.append(x if self.parents[j] is None else compose(out[self.parents[j]], x))
        return out

    def local(self, world):
        """Places and turns in the skeleton's space -> from each joint's parent."""
        out = []
        for j, (p, q) in enumerate(world):
            if self.parents[j] is not None:
                pp, pq = world[self.parents[j]]
                back = (-pq[0], -pq[1], -pq[2], pq[3])
                p, q = qrot(back, tuple(a - b for a, b in zip(p, pp))), qnorm(qmul(back, q))
            out.append((tuple(p), tuple(q)))
        return out


def laid_on(pose, more):
    """A clip's pose with an added clip's at full strength on it: its turn comes after the joint's own, in the parent's space."""
    return [(tuple(a + b for a, b in zip(p, dp)), qnorm(qmul(dq, q)), tuple(a + b for a, b in zip(s, ds))) for (p, q, s), (dp, dq, ds) in zip(pose, more)]


def middle(worlds):
    """The average (place, turn) of each joint over the frames of a loop, whose last frame is its first again."""
    frames = worlds[:-1] or worlds
    out = []
    for j in range(len(frames[0])):
        first = frames[0][j][1]
        turn = [0.0] * 4
        for w in frames:
            q = w[j][1]
            sign = -1.0 if sum(a * b for a, b in zip(q, first)) < 0 else 1.0
            for i in range(4):
                turn[i] += sign * q[i]
        out.append((tuple(math.fsum(w[j][0][i] for w in frames) / len(frames) for i in range(3)), qnorm(turn)))
    return out


def average(worlds, to_joint, within=None):
    """Per joint the average of the matrices the game would draw a vertex with. within: a joint in whose space the outcome is."""
    frames = worlds[:-1] or worlds
    total = [[[0.0] * 4 for _ in range(4)] for _ in to_joint]
    for w in frames:
        back = M._inv_affine(SK._trs(*w[within])) if within is not None else None
        for j, bind in enumerate(to_joint):
            m = M._mul4(SK._trs(*w[j]), bind)
            m = m if back is None else M._mul4(back, m)
            for r in range(4):
                for c in range(4):
                    total[j][r][c] += m[r][c] / len(frames)
    return total


def posed(sub, mats, keep=()):
    """A submesh (kfc.mesh.triangles) with its vertices where the matrices put them."""
    seen = {}

    def of(js, ws):
        key = tuple(js), tuple(ws)
        if key not in seen:
            total = sum(ws) or 1.0
            seen[key] = [[sum(w / total * mats[j][r][c] for j, w in zip(js, ws) if w) for c in range(4)] for r in range(3)]
        return seen[key]
    skin = [of(js, ws) for js, ws in zip(sub["joints"], sub["weights"])]

    def turned(rows):
        out = []
        for m, v in zip(skin, rows):
            d = [m[r][0] * v[0] + m[r][1] * v[1] + m[r][2] * v[2] for r in range(3)]
            size = math.sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]) or 1.0
            out.append((d[0] / size, d[1] / size, d[2] / size, *v[3:]))
        return out
    out = {x: sub[x] for x in ("uvs", "colors", "indices", "material", "materialIndex", *keep) if x in sub}
    out["positions"] = [tuple(m[r][0] * p[0] + m[r][1] * p[1] + m[r][2] * p[2] + m[r][3] for r in range(3)) for m, p in zip(skin, sub["positions"])]
    for x in ("normals", "tangents"):
        if sub.get(x):
            out[x] = turned(sub[x])
    return out


def _tris(subs):
    out = M.Tris()
    out.submeshes = list(subs)
    return M.to_rh(out)


def _rh(p, q):
    return (-p[0], p[1], p[2]), (q[0], -q[1], -q[2], q[3])


def _named(t, table):
    """{joint: slot} from a graph's slotBoneIndexMapping, for the joints' names."""
    slots = [v["name"] for v in t.get("keen::AttachmentSlot")["values"]]
    out = {}
    for i, j in enumerate(table or []):
        if j and i < len(slots) and slots[i] != "Count" and not slots[i].startswith("Generic"):
            out.setdefault(j, slots[i])
    return out


def _moves(rig, loop, added, level):
    """The animations of the file: {name: (frames a second, poses)}. What an added clip is called follows from where it takes the wing."""
    fps, frames = loop
    out = {"reference_fly": loop}
    spots = [p for p, _ in level]
    for number, value, guid in sorted(added):
        _, more = rig.clip(guid, added=True)
        poses = [laid_on(pose, more[f % len(more)]) for f, pose in enumerate(frames)]
        there = middle([rig.world(p) for p in poses])
        if number == PITCH:
            name = "reference_dive" if value > 0 else "reference_climb"
        elif number == LEAN:  # the flyer's right is at the game's -x here: they lean to the side that goes down
            name = "reference_lean_right" if sum(-p[0] * (q[1] - p[1]) for p, (q, _) in zip(spots, there)) < 0 else "reference_lean_left"
        else:
            name = f"reference_{number:08x}"
        out[name if name not in out else f"{name}_{value:g}"] = fps, poses
    return out


def reference(k, t, out, want=None, body="male"):
    """Writes the glTF. body: "male", "female" or None. -> what it wrote."""
    which = find(k, t, want)
    _, graph = _value(k, t, which["graph"], S.GRAPH_TYPE, f"{which['name']}'s animation graph")
    rig = Rig(k, t, graph["hierarchy"])
    clip, added = flight(graph)
    loop = rig.clip(clip)
    worlds = [rig.world(p) for p in loop[1]]
    level = middle(worlds)
    slots = _named(t, graph.get("slotBoneIndexMapping"))
    names = {j: f"j{j}_{slots[j]}" if j in slots else f"j{j}" for j in range(rig.count)}

    skeleton = []
    for j, ((p, q), (lp, lq)) in enumerate(zip(level, rig.local(level))):
        (gp, gq), (lp, lq) = _rh(p, q), _rh(lp, lq)
        skeleton.append({"parent": rig.parents[j], "t": lp, "r": lq, "s": (1.0, 1.0, 1.0), "global": SK._trs(gp, gq, (1.0, 1.0, 1.0)), "name_hash": rig.value["jointNames"][j]})
    stand = [M._mul4(SK._trs(p, q, (1.0, 1.0, 1.0)), b) for (p, q), b in zip(level, rig.to_joint)]
    wing = _tris(posed(s, stand, keep=("joints", "weights")) for s in M.triangles(M.load_render_model(k, t, which["model"]), 0).submeshes)

    beside, parts = [], 0
    if body:
        _, player = _value(k, t, PLAYER_GRAPH, S.GRAPH_TYPE, "the player's animation graph")
        flyer = Rig(k, t, player["hierarchy"])
        clip, _ = flight(player, GLIDING, female=body == "female")
        mats = average([flyer.world(p) for p in flyer.clip(clip)[1]], flyer.to_joint, within=0)
        found = S.body_parts(k, t, body)
        parts = len(found)
        beside.append(("reference_body", _tris(posed(s, mats) for part in found for s in part.submeshes)))

    moves = _moves(rig, loop, added, level)
    animations = [(name, fps, [[(*_rh(p, q), s) for p, q, s in pose] for pose in poses]) for name, (fps, poses) in moves.items()]
    M.write_gltf(wing, out, name="reference_wing", skeleton=skeleton, joint_names=names, beside=beside, animations=animations)
    far = max(math.dist(w[j][0], level[j][0]) for w in worlds for j in range(rig.count))
    return {"glider": which["name"], "skeleton": rig.guid, "graph": which["graph"], "joints": rig.count, "named": {names[j]: s for j, s in slots.items()}, "body_parts": parts,
            "vertices": sum(x.vertex_count for _, x in beside), "animations": list(moves), "loop_frames": len(worlds) - 1, "loop_moves_joints_up_to_m": round(far, 3)}
