# SPDX-License-Identifier: MIT
"""Skin data of a keen::RenderModel: binds a glTF's skinned primitives to a skeleton and writes the stream the game's vertex skinning reads.

The format (docs/re/models.md 5): 8 bytes per vertex, 4 x u8 indices into `skinningMap`, then 4 x u8 weights in descending order that sum to 255, unused
slots 0. `skinningMap` holds a u16 skeleton joint per model joint, in ascending order, and lists the joints that carry weight. Vertices are stored in bind pose:
the client multiplies each by the joint's chained pose and the skeleton's `skinToJointMatrices` entry, so a joint's bind matrix is the inverse of that entry.
"""
import re
import struct
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent.parent / "kfc"))
sys.path.insert(0, str(HERE.parent.parent / "animcook"))

from kfc import mesh as kmesh  # noqa: E402
from kfc.adding import sum  # noqa: E402  # match Python 3.14 float rounding across 3.10+

from . import gltf  # noqa: E402

MAX_INFLUENCES = 4
WEIGHT_SUM = 255
MAX_MODEL_JOINTS = 256  # the stream's indices are u8
# What is known to work, never a limit: above these numbers the cook says so and writes the model all the same. A refusal is for what
# the format cannot hold or the file does not say.
SEEN_LODS = 8  # the most any of the game's 10,470 models has; nothing in the loader limits it
SEEN_MATERIALS = 12  # the same; the loader keeps a growing array, and the whole game has room for 4,096
# All the meshes of all LODs of a model without a skin. The game's path for fixed scenery keeps them in a list of 64 and ends
# the game on the 65th (client 27410447, 0xe0460). Skinned models do not go that way (nine of the game's have more), and not
# every model without a skin does: Flamebound Ledger, a placed block, has 122 and works. So this is said, never refused.
MAX_STATIC_MESHES = 64
BIND_TOLERANCE = 2e-3  # of a matrix element: metres for a position, about that many radians for a rotation
DROPPED_WEIGHT_SEEN = 0.10  # a vertex that loses more than this to the 4-influence limit visibly changes shape
DROPPED_WEIGHT_WARN = 0.01
ACTIVE_BLEND_SHAPES = 4  # the client applies at most this many at once to an instance, and none with more raised (client 0xf6de0)


_STREAM = struct.Struct("<8B")


class SkinError(Exception):
    pass


def _identity():
    return [[1.0, 0.0, 0.0, 0.0], [0.0, 1.0, 0.0, 0.0], [0.0, 0.0, 1.0, 0.0], [0.0, 0.0, 0.0, 1.0]]


def _mirror(m):
    """X M X with X the mirror on x: a transform between glTF space and the game's."""
    sign = (-1.0, 1.0, 1.0, 1.0)
    return [[m[r][c] * sign[r] * sign[c] for c in range(4)] for r in range(4)]


def _diff(a, b):
    a0, a1, a2, a3 = a
    b0, b1, b2, b3 = b
    return max(
        abs(a0[0] - b0[0]), abs(a0[1] - b0[1]), abs(a0[2] - b0[2]), abs(a0[3] - b0[3]),
        abs(a1[0] - b1[0]), abs(a1[1] - b1[1]), abs(a1[2] - b1[2]), abs(a1[3] - b1[3]),
        abs(a2[0] - b2[0]), abs(a2[1] - b2[1]), abs(a2[2] - b2[2]), abs(a2[3] - b2[3]),
        abs(a3[0] - b3[0]), abs(a3[1] - b3[1]), abs(a3[2] - b3[2]), abs(a3[3] - b3[3]),
    )


def _trs(t, q, s):
    r = kmesh._quat_mat(q)
    return [[r[i][j] * s[j] for j in range(3)] + [t[i]] for i in range(3)] + [[0.0, 0.0, 0.0, 1.0]]


def _matrix43(s):
    """A decoded keen::Matrix43: the columns x, y, z, then the translation."""
    rot, pos = s["rot"], s["pos"]
    return [[rot[c][a] for c in "xyz"] + [pos[a]] for a in "xyz"] + [[0.0, 0.0, 0.0, 1.0]]


class Target:
    """The skeleton a model is bound to. `bind[j]` is joint j's bind matrix in game space. `parents[j]` is its parent joint (None for a root),
    or `parents` is None when not known (what bone chains need, cook/chains.py)."""

    def __init__(self, guid, names, bind, source, parents=None):
        self.guid, self.names, self.bind, self.source = guid, list(names), bind, source
        self.parents = list(parents) if parents is not None else None
        self.index = {n: i for i, n in enumerate(self.names)}
        self.joint_count = len(self.names)  # what a model cooked on it says its skeleton has
        # these four are a bone set's (with_own): the joints that are the game's, the rest being the mod's own; the game's skeleton it starts
        # with; and what <stem>.model.json says of the set
        self.game_joints = self.game_guid = self.bone_set = None
        self.hierarchy = None  # the decoded resource, which a set's skeleton is a longer copy of (steps.player_target)

    def with_own(self, names, bind, parents, guid, joint_count, source):
        """This skeleton, whose parents are known, with a mod's own joints after its own (cook/boneset.py)."""
        t = Target(guid, self.names + list(names), list(self.bind) + list(bind), source, self.parents + list(parents))
        t.joint_count, t.game_joints, t.game_guid = joint_count, len(self.names), self.guid
        return t

    def __len__(self):
        return len(self.names)

    def joint_of(self, doc, node):
        """The skeleton joint a glTF node stands for: by name, or by the joint index tools/kfc's export keeps in the node's extras."""
        name = doc["node_names"][node]
        j = self.index.get(name)
        if j is not None:
            return j
        limit = len(self.names)
        if self.game_joints is not None:  # a bone set's: only a name of the player's stands for another, never a bone of the mod's own
            if not re.match(r"j\d", name):
                return None
            limit = self.game_joints
        j = doc["node_extras"][node].get("keen_joint")
        if j is None and (m := re.match(r"j(\d+)_", name)):  # `kiln skeleton player` names the joints it knows: j17_Head
            j = int(m[1])
        return j if isinstance(j, int) and 0 <= j < limit else None

    @classmethod
    def from_skeleton(cls, sk, guid):
        """A skeleton of tools/animcook: its compiled form's inverse binds are the inverse of the chained rest pose."""
        chain = []
        for i, (t, q, s) in enumerate(sk.rest):
            local = _trs(t, q, s)
            chain.append(local if sk.parents[i] == 0xFFFF else kmesh._mul4(chain[sk.parents[i]], local))
        return cls(guid, sk.names, chain, sk.source, [None if p == 0xFFFF else p for p in sk.parents])

    @classmethod
    def from_game(cls, value, guid):
        """A decoded keen::ModelHierarchyResource. Joints are named j<index>, as tools/kfc exports them: the game's own names are stripped. Its parents
        are left unknown: the game's animations move its joints, so none of them can swing in a chain."""
        n = value["jointCount"]
        return cls(guid, [f"j{i}" for i in range(n)], [kmesh._inv_affine(_matrix43(s)) for s in value["skinToJointMatrices"][:n]], "game")


def reduce_influences(pairs):
    """[(joint, weight)] -> (the at most 4 heaviest, summing to 1, heaviest first, the input's order among equals; the share of weight lost), None when nothing weighs."""
    merged = {}
    for j, w in pairs:
        merged[j] = merged.get(j, 0.0) + w
    total = sum(merged.values())
    if total <= 0:
        return None, 0.0
    items = sorted(merged.items(), key=lambda x: -x[1])
    kept = items[:MAX_INFLUENCES]
    kept_total = sum(w for _, w in kept)
    return [(j, w / kept_total) for j, w in kept], 1.0 - kept_total / total


def quantize(pairs):
    """[(joint, weight summing to 1)] -> [(joint, u8 weight summing to 255)], largest remainders round up, heaviest first, no zero weights."""
    scaled = [w * WEIGHT_SUM for _, w in pairs]
    out = [int(x) for x in scaled]
    for i in sorted(range(len(pairs)), key=lambda i: -(scaled[i] - out[i]))[:WEIGHT_SUM - sum(out)]:
        out[i] += 1
    return sorted(((pairs[i][0], out[i]) for i in range(len(pairs)) if out[i]), key=lambda x: -x[1])


def joint_map(lods):
    """`skinningMap`: the skeleton joints that carry weight anywhere in the model, ascending."""
    used = {j for lod in lods for p in lod for inf in p["influences"] for j, _ in inf}
    return sorted(used)


def encode_stream(influences, model_index):
    """One group's stream from [[(skeleton joint, u8 weight)], ...]. `model_index` maps a skeleton joint to its entry in `skinningMap`."""
    out = bytearray(8 * len(influences))
    for v, inf in enumerate(influences):
        for s, (j, w) in enumerate(inf):
            out[8 * v + s] = model_index[j]
            out[8 * v + 4 + s] = w
    return bytes(out)


def decode_stream(data):
    """The stream back to [[(model joint, u8 weight)], ...], weights above 0 only."""
    if len(data) % 8:  # cut short: fails on the last vertex, as ever
        return [[(data[v + s], data[v + 4 + s]) for s in range(MAX_INFLUENCES) if data[v + 4 + s]] for v in range(0, len(data), 8)]
    out = []
    for a, b, c, d, e, f, g, h in _STREAM.iter_unpack(data):
        v = []
        if e:
            v.append((a, e))
        if f:
            v.append((b, f))
        if g:
            v.append((c, g))
        if h:
            v.append((d, h))
        out.append(v)
    return out


def _used_slots(prim):
    return sorted({s for inf in prim["influences"] for s, _ in inf})


def _bind_matrix(doc, prim, where):
    """The one transform that takes this primitive's mesh space to bind pose. glTF's rule is pose x inverse bind per joint; for a mesh bound in its rest pose those
    agree on every joint. When they do not, the rest pose is not the pose the mesh was bound in, and a stored bind pose can't reproduce that blend."""
    skin = doc["skins"][prim["skin"]]
    slots = _used_slots(prim)
    if not slots:
        raise SkinError(f"{where}: no vertex has a weight")
    if slots[-1] >= len(skin["joints"]):
        raise SkinError(f"{where}: JOINTS_0 uses joint {slots[-1]}, the skin has {len(skin['joints'])}")
    ms = {}
    for s in slots:
        ibm = skin["ibm"][s] if skin["ibm"] else _identity()
        ms[s] = gltf._mat_mul(doc["world"][skin["joints"][s]], ibm)
    first = ms[slots[0]]
    worst = max(slots, key=lambda s: _diff(ms[s], first))
    d = _diff(ms[worst], first)
    if d > BIND_TOLERANCE:
        # keen::RenderModel has no inverse bind matrix per joint, so conflicting world[j] * ibm[j] does not say which single mesh transform to bake.
        raise SkinError(f"{where}: joints {doc['node_names'][skin['joints'][slots[0]]]!r} and {doc['node_names'][skin['joints'][worst]]!r} don't agree on the bind pose, by {d:.3f}: "
                        "the armature isn't at its rest pose in this file. Apply the pose as rest pose, or export at rest")
    return first


def _nearest_joint(doc, prim, target):
    for node in prim.get("ancestors", []):
        j = target.joint_of(doc, node)
        if j is not None:
            return j, node
    return None, None


def bind(doc, target):
    """Turns a read glTF into bind-pose primitives with influences on skeleton joints, in place. A mesh without a skin that hangs under a joint follows that joint.
    Returns warnings. Raises SkinError for what would draw wrong."""
    warnings = []
    fname = doc["file"]
    rest = {}  # skeleton joint -> the node standing for it
    for pi, p in enumerate(doc["primitives"]):
        where = f"{fname}, primitive {pi}"
        if "skin" in p:
            skin = doc["skins"][p["skin"]]
            m = _bind_matrix(doc, p, where)
            if _diff(m, _identity()) > 1e-7:
                pos, nrm, tan, det = gltf.transform_attributes(m, p["positions"], p["normals"], p["tangents"])
                p["positions"], p["normals"], p["tangents"] = pos, nrm, tan
                p["morphs"] = {k: [gltf._xf_dir(m, v) for v in deltas] for k, deltas in (p.get("morphs") or {}).items()}
                if det < 0:
                    idx = p["indices"]
                    for t in range(0, len(idx) - 2, 3):
                        idx[t + 1], idx[t + 2] = idx[t + 2], idx[t + 1]
            elif p["normals"]:
                p["normals"] = [gltf._norm(n) for n in p["normals"]]
            joints = {}
            for s in _used_slots(p):
                node = skin["joints"][s]
                j = target.joint_of(doc, node)
                if j is None and target.game_joints is not None:
                    own = target.names[target.game_joints:]
                    raise SkinError(f"{where}: joint {doc['node_names'][node]!r} has weights and is neither a bone of the player's nor one of the set's "
                                    f"({', '.join(own[:6])}{' ...' if len(own) > 6 else ''}): add the bone to the set's file, or take its weight off this mesh")
                if j is None:
                    raise SkinError(f"{where}: joint {doc['node_names'][node]!r} has weights and is not in the skeleton ({target.source}, {len(target)} joints: "
                                    f"{', '.join(target.names[:6])}{' ...' if len(target) > 6 else ''})")
                joints[s] = j
                rest.setdefault(j, node)
            weights = [[(joints[s], w) for s, w in inf] for inf in p["influences"]]
        else:
            j, node = _nearest_joint(doc, p, target)
            if j is None:
                raise SkinError(f"{where}: this mesh has no skin and no joint above it, so nothing would move it. Weight it, parent it to a bone, or say \"attach\" in its step")
            rest.setdefault(j, node)
            weights = [[(j, 1.0)]] * len(p["positions"])
        bad = None
        over, worst = 0, 0.0
        out = []
        seen = {}  # many vertices weigh alike (every one of a rigid part does): worked out once, the lists are read only
        for v, pairs in enumerate(weights):
            key = tuple(pairs)
            got = seen.get(key)
            if got is None:
                reduced, lost = reduce_influences(pairs)
                got = seen[key] = (None if reduced is None else quantize(reduced), lost)
            reduced, lost = got
            if reduced is None:
                bad = v
                break
            if lost > 0:
                over += 1
                worst = max(worst, lost)
            out.append(reduced)
        if bad is not None:
            raise SkinError(f"{where}: vertex {bad} has no weight, so it would collapse to the origin. Weight every vertex")
        if worst > DROPPED_WEIGHT_SEEN:
            warnings.append(f"{where}: {over} vertices have more than {MAX_INFLUENCES} influences, and keeping the heaviest {MAX_INFLUENCES} loses up to {worst:.0%} of a vertex's weight: "
                            f"they will move differently than in your tool. Limit them to {MAX_INFLUENCES} there (in Blender: Weights > Limit Total)")
        elif worst > DROPPED_WEIGHT_WARN:
            warnings.append(f"{where}: {over} vertices have more than {MAX_INFLUENCES} influences; keeping the heaviest {MAX_INFLUENCES} loses up to {worst:.1%} of a vertex's weight")
        p["influences"] = out
    warnings += _check_rest(doc, target, rest)
    return warnings


def attach(doc, target, joint):
    """A rigid model on one joint: every vertex follows `joint`, all weight on it. The file's origin is the joint and its axes are the character's: y up, facing +z. So the vertices move to where
    the joint is at bind pose, which the game stores, and no rotation is added. Works without an armature or a body in the file. Returns warnings."""
    if not 0 <= joint < len(target):
        raise SkinError(f"attach: joint {joint} is not in the skeleton ({target.source}, {len(target)} joints)")
    b = target.bind[joint]
    offset = (-b[0][3], b[1][3], b[2][3])  # glTF space
    for pi, p in enumerate(doc["primitives"]):
        if "skin" in p:
            raise SkinError(f"{doc['file']}, primitive {pi}: it is weighted, so its skin says what moves it: leave out \"attach\"")
        p["positions"] = [(v[0] + offset[0], v[1] + offset[1], v[2] + offset[2]) for v in p["positions"]]
        p["influences"] = [[(joint, WEIGHT_SUM)]] * len(p["positions"])
    return []


def morph_names(lods):
    """The blend shapes a model has, in keen::BlendShapeFlags order, from its primitives' morph targets: (names, warnings). Names match the flags, whatever their case; the deltas are put
    under the exact name, in place. A target of any other name is left out: nothing in the game would ever raise it."""
    known = {n.lower(): n for n in kmesh.BLEND_SHAPES}
    used, unknown = set(), set()
    for lod in lods:
        for p in lod:
            have = p.get("morphs") or {}
            p["morphs"] = {}
            for name, deltas in have.items():
                exact = known.get(name.lower())
                if exact is None:
                    unknown.add(name)
                else:
                    p["morphs"][exact] = deltas
                    used.add(exact)
    names = [n for n in kmesh.BLEND_SHAPES if n in used]
    warnings = [f"morph target {n!r} is left out: the game raises only {', '.join(kmesh.BLEND_SHAPES)}" for n in sorted(unknown)]
    if len(names) > ACTIVE_BLEND_SHAPES:
        warnings.append(f"{len(names)} blend shapes: the client applies at most {ACTIVE_BLEND_SHAPES} at once")
    for li, lod in enumerate(lods):
        missing = [n for n in names if not any(n in (p.get("morphs") or {}) for p in lod)]
        if missing:
            warnings.append(f"LOD {li} has no morph target {', '.join(missing)}: seen from that far, it stays in its base shape")
    return names, warnings


def _check_rest(doc, target, rest):
    """The game poses a skinned mesh from the skeleton's bind pose, so a difference moves every vertex by it: warn, do not refuse."""
    off = []
    for j, node in rest.items():
        d = _diff(_mirror(doc["world"][node]), target.bind[j])
        if d > BIND_TOLERANCE:
            off.append((d, j, node))
    if not off:
        return []
    off.sort(reverse=True)
    names = ", ".join(f"{doc['node_names'][n]} ({d:.3f})" for d, _, n in off[:5])
    if target.game_joints is not None:
        return [f"{doc['file']}: {len(off)} bones are not where {target.source} has them (largest difference first: {names}): cooked as given, but the game "
                "poses the mesh from the bones as they are there, so vertices shift by the difference. Weight the mesh on the bones of the set's file, unmoved"]
    return [f"{doc['file']}: {len(off)} joints are not where skeleton {target.guid} ({target.source}) has them (largest difference first: {names}): "
            "cooked as given, but the game poses the mesh from that skeleton's bind pose, so vertices shift by the difference "
            f"(known to work within {BIND_TOLERANCE:g}). On one of the game's skeletons, start from an export of it (tools/kfc: model GUID --gltf F --skin)"]


def check_limits(lods, pixel_sizes, materials, skinned=False):
    """What a model has to say to be written at all is an error. What is only more than anybody has seen work is a warning. Returns the warnings."""
    said = []
    if len(lods) > SEEN_LODS:
        said.append(f"{len(lods)} LODs: cooked, but not known to work, no game model has more than {SEEN_LODS}")
    if pixel_sizes:
        if len(pixel_sizes) != len(lods):
            raise SkinError(f"{len(lods)} LODs and {len(pixel_sizes)} pixel sizes: give one per LOD, or none")
        if pixel_sizes[0] != 0:
            raise SkinError(f"LOD 0's pixel size is {pixel_sizes[0]}: it has to be 0, the level drawn at any size")
        if any(a >= b for a, b in zip(pixel_sizes, pixel_sizes[1:])):
            raise SkinError(f"pixel sizes {pixel_sizes}: each LOD's has to be larger than the one before")
    if not materials:
        raise SkinError("the model has no material: give \"material\" or \"materialMap\"")
    if len(materials) > SEEN_MATERIALS:
        said.append(f"{len(materials)} materials: cooked, but not known to work, no game model has more than {SEEN_MATERIALS}")
    meshes = sum(len(lod) for lod in lods)
    if not skinned and meshes > MAX_STATIC_MESHES:
        said.append(f"{meshes} meshes in {len(lods)} LODs: fine for a placed block, but as fixed scenery the game takes "
                    f"{MAX_STATIC_MESHES} in all LODs together and ends on more. Merging primitives that share a material also draws faster")
    return said
