# SPDX-License-Identifier: MIT
"""Bones of a mod's own on the player's skeleton (blocks/*.json "boneSets", docs/kiln/modding/models.md#own-bones). A set is read from one glTF
file made from `kiln skeleton player`: all 102 of the player's bones, and the mod's own hanging below any of them. The cook writes what a game
needs of it, <set>.kbones, and binds the models that name the set to it.

The own bones get joint numbers from 102, parents first, siblings in the file's order. Their rest is where the file has them in the character's
space, stored relative to the parent's rest: the game's for a bone of the player's, so a file whose player bones an editor turned or moved still
has the mod's bones where its author sees them.

A set whose own bones all swing by themselves needs no pose of its own: its models are cooked on the player's skeleton, their chains hang on the
player's bones, and they work in the game's own slots too. Any other set has a skeleton of its own, and its models are cooked on that. The game
binds a model only to a pose of the skeleton the model names, so this is one choice for the whole set.

<set>.kbones, little-endian (native/services/visuals/own_pose_core.h reads it):
  char[4] "KBN1"; u16 version 1; u16 game_joints 102; u16 own; u16 flags (1: every own bone swings); u8 skeleton[16] (the set's own);
  u8 cloth_collider[16] (0: none); u32 number;                                                                          48 bytes
  own x { u16 parent (joint number); u16 flags (1: swings); f32 rot[4] (x, y, z, w), pos[3], scale[3]; u32 name_offset (from the file's start) }
  the names, zero-terminated UTF-8.
"""
import hashlib
import math
import re
import struct
from dataclasses import dataclass, replace
from pathlib import Path

from anicook.gltfdoc import mat_to_quat
from anicook.graphgen import derive
from kfc import modjson as J
from kfc.animgraph import joint_name_hash
from kfc.blob import Decoder
from kfc.blobwrite import Encoder
from kfc.util import fnv1a32, guid_bytes

from . import bodybones as B, chains as CH, gltf, physics as PH, skin as SK, steps as S

GAME_JOINTS = B.JOINTS
MAX_OWN = 255 - GAME_JOINTS  # 153: chains and colliders hold joint numbers in a u8
HIERARCHY = "keen::ModelHierarchyResource"
MOVED_M = 0.002  # a bone of the player's further than this from where the game has it is said
NAME = re.compile(r"[A-Za-z0-9_]+", re.ASCII)
BODY = "reference_body"  # what `kiln skeleton player` names the game's body it puts in to model around
PLAYERS_NAMES = re.compile(r"j\d", re.ASCII)  # j and a digit: the player's bones


class BoneSetError(Exception):
    pass


def number(full):
    """The number a bone set or a clip goes by in the game: FNV-1a 32 of "mod:name" in UTF-8. 0 stands for none."""
    n = fnv1a32(full.encode("utf-8"))
    if not n:
        raise BoneSetError(f"the name {full} comes to the number 0, which stands for none: rename the block")
    return n


def player_bone(name):
    """The joint of the player's a node name stands for ("j17", "j17_Head", as Kiln.Blocks reads names too); None for any other."""
    if name in B.GROUPS or name in B.BOTH_SIDES or name == "Body":
        return None
    found = B.joints(name)
    return found[0] if found is not None and len(found) == 1 else None


@dataclass
class Bones:
    """A glTF file's nodes as bones: the player's and the mod's own. `world` is each node's rest in the game's space (x mirrored)."""
    file: str
    doc: dict
    buffers: list
    names: list
    above: list  # each node's nearest bone above it, or None
    player: dict  # joint -> node
    own: list  # nodes, parents first, siblings in the file's order
    world: list
    loose: list  # nodes that look like bones and hang on none of the player's
    bodies: list  # the nodes of the game's own body in the file


def read_bones(path):
    """The bones of a glTF file: every node below a bone of the player's that is no mesh, camera or light is a bone of the mod's own, the
    player's are told by their names. BoneSetError for what is not such a file; what a set or a clip needs of the bones is checked by its caller."""
    fname = Path(path).name
    try:
        doc, buffers = gltf._load(path)
        nodes = doc.get("nodes", [])
        names = [str(n.get("name") or "") for n in nodes]
        parent = [None] * len(nodes)
        for i, n in enumerate(nodes):
            for c in n.get("children", []):
                if not 0 <= c < len(nodes) or parent[c] is not None:
                    raise BoneSetError(f"{fname}: its nodes are not a tree (node {c})")
                parent[c] = i
        order = [i for i in range(len(nodes)) if parent[i] is None]
        for i in order:  # grows as it goes: every node below a root, once
            order.extend(nodes[i].get("children", []))
        if len(order) != len(nodes):
            raise BoneSetError(f"{fname}: its nodes are not a tree")
        world = [SK._mirror(m) for m in gltf.world_matrices(nodes)]
    except (OSError, ValueError, KeyError, IndexError, TypeError, AttributeError, struct.error, gltf.GltfError) as e:
        raise BoneSetError(f"{fname}: not a glTF file the cook can read ({e})") from e
    thing = [any(k in n for k in ("mesh", "camera")) or "KHR_lights_punctual" in (n.get("extensions") or {}) for n in nodes]
    joint = [player_bone(n) for n in names]
    player, own, bone, above = {}, [], [False] * len(nodes), [None] * len(nodes)
    stack = [(i, None, False) for i in reversed([i for i in range(len(nodes)) if parent[i] is None])]
    while stack:  # depth first, children in the file's order: parents come before what hangs on them
        i, nearest, below_player = stack.pop()
        above[i] = nearest
        if joint[i] is not None:
            if joint[i] in player:
                raise BoneSetError(f"{fname}: two bones stand for {B.name(joint[i])} ({names[player[joint[i]]]!r} and {names[i]!r}): the player has one of each")
            player[joint[i]] = i
            bone[i] = True
        elif below_player and names[i] and not thing[i]:
            own.append(i)
            bone[i] = True
        down = (i if bone[i] else nearest, below_player or joint[i] is not None)
        stack.extend((c, *down) for c in reversed(nodes[i].get("children", [])))
    for skin in doc.get("skins", []):
        for i in skin.get("joints", []):
            if isinstance(i, int) and 0 <= i < len(nodes) and not bone[i] and not thing[i]:
                if not names[i] and any(j is not None for j in joint):
                    raise BoneSetError(f"{fname}: a bone (node {i}) has no name: give it one of its own")
                raise BoneSetError(f"{fname}: bone {names[i]!r} hangs on no bone of the player's: parent it to one (or to one of yours that does)")
    # what holds no mesh, camera or bone of the player's and hangs on none of them: a second root of an armature, most likely
    holds = [thing[i] or joint[i] is not None for i in range(len(nodes))]
    for i in reversed(order):
        if holds[i] and parent[i] is not None:
            holds[parent[i]] = True
    held = set()
    for i in order:
        if joint[i] is not None or parent[i] in held:
            held.add(i)
    loose = [i for i in order if names[i] and not holds[i] and i not in held]
    bodies = [names[i] for i, n in enumerate(nodes) if "mesh" in n and names[i].startswith(BODY)]
    return Bones(fname, doc, buffers, names, above, player, own, world, loose, bodies)


def body_warning(fname, bodies):
    """The game's own body, left in a file that a package ships: [] or the one line that says so. kiln pack says it too (KILN048)."""
    if not bodies:
        return []
    return [f"{fname}: it still holds {', '.join(repr(b) for b in bodies[:3])}, the game's own body, and a mod's files ship with it: delete it from the file before "
            "you give the mod to anybody (`kiln skeleton player --body none` writes a skeleton without one)"]


@dataclass
class OwnSet:
    full: str  # "mod:set"
    number: int
    guid: str  # the set's own skeleton
    names: list  # the own bones', in joint order (joint 102 + i)
    parents: list  # the joint each hangs on
    bind: list  # each one's rest in the character's space (the game's), 4x4 rows
    rest: list  # each one's rest relative to its parent: (position, quaternion x y z w)
    chains: tuple  # physics.Chain, the swinging lines
    swinging: set  # the joints that swing
    warnings: list
    where: str = ""  # the block or step that says it

    @property
    def swings_only(self):
        return len(self.swinging) == len(self.names)

    def file(self):
        """<set>.kbones."""
        out = bytearray(struct.pack("<4sHHHH16s16sI", b"KBN1", 1, GAME_JOINTS, len(self.names), 1 if self.swings_only else 0, guid_bytes(self.guid), bytes(16),
                                    self.number))
        at = len(out) + 48 * len(self.names)
        blob = bytearray()
        for i, (name, parent, (pos, rot)) in enumerate(zip(self.names, self.parents, self.rest)):
            out += struct.pack("<HH4f3f3fI", parent, 1 if GAME_JOINTS + i in self.swinging else 0, *rot, *pos, 1.0, 1.0, 1.0, at + len(blob))
            blob += name.encode("utf-8") + b"\0"
        return bytes(out + blob)

    def target(self, player):
        """What a model of the set is bound to. `player`: the player's skeleton (skin.Target with parents)."""
        if self.swings_only:
            t = player.with_own(self.names, self.bind, self.parents, player.guid, GAME_JOINTS, f"the player's skeleton and the bones of {self.full}")
        else:
            t = player.with_own(self.names, self.bind, self.parents, self.guid, GAME_JOINTS + len(self.names), f"the skeleton of {self.full}")
        t.bone_set = {"name": self.full, "number": self.number, "hash": hashlib.sha256(self.file()).hexdigest(), "swingsOnly": self.swings_only}
        if not self.swings_only:
            t.bone_set["notSwinging"] = [n for i, n in enumerate(self.names) if GAME_JOINTS + i not in self.swinging]
        return t


def skeleton(s, types, player):
    """<set>.skeleton, the skeleton of a set that does not only swing: the game's ModelHierarchyResource of the player with the set's bones after
    its 102 in every list that has an entry per joint, under the set's own GUID. It is made of the game's data, so it is made on the player's
    machine and ships with no mod."""
    value, n, m = player.hierarchy, GAME_JOINTS, len(s.names)
    aligned, was = (n + m + 3) & ~3, value["defaultPose"]["alignedJointCount"]
    pad = aligned - n - m

    def four(*v):
        return {"data": list(struct.pack("<4f", *v))}

    def v3(v):
        return dict(zip("xyz", map(float, v)))

    # the pose as the game keeps it: all rotations, then all places, then all sizes, each block to a multiple of four joints
    old = value["defaultPose"]["data"]
    pose = old[:n] + [four(*rot) for _, rot in s.rest] + [four(0, 0, 0, 1)] * pad
    pose += old[was:was + n] + [four(*pos, 0) for pos, _ in s.rest] + [four(0, 0, 0, 0)] * pad
    pose += old[2 * was:2 * was + n] + [four(1, 1, 1, 1)] * (m + pad)
    joints = value["defaultPoseJoints"][:n]
    joints += [{"orientation": dict(zip("xyzw", map(float, rot))), "position": v3(pos), "scale": v3((1, 1, 1))} for pos, rot in s.rest]
    joints += [{"orientation": dict(zip("xyzw", (0.0, 0.0, 0.0, 1.0))), "position": v3((0, 0, 0)), "scale": v3((1, 1, 1))} for _ in range(pad)]
    new = dict(value, hierarchyId=s.guid, jointNames=value["jointNames"][:n] + [joint_name_hash(x) for x in s.names],
               jointParentIndices=value["jointParentIndices"][:n] + s.parents,
               skinToJointMatrices=value["skinToJointMatrices"][:n] + [CH._matrix43(CH.f32m(CH.inv_rigid(b))) for b in s.bind],
               jointCount=n + m, defaultPose={"data": pose, "alignedJointCount": aligned}, defaultPoseJoints=joints)
    encoder, th = Encoder(types), types.get(HIERARCHY)
    data = encoder.encode(HIERARCHY, new)
    if encoder.encode(HIERARCHY, Decoder(types, max_array=1 << 26).decode(th, data)) != data:
        raise BoneSetError(f"{s.full}: this game's skeleton does not come out of its own reader as written: nothing of it is written. Report this as a bug of the cook")
    return data


def _check_players(bones, player):
    """All 102 of the player's bones, each hanging where the game has it. -> warnings."""
    f, names = bones.file, bones.names
    missing = [B.name(j) for j in range(GAME_JOINTS) if j not in bones.player]
    if missing:
        more = f" and {len(missing) - 6} more" if len(missing) > 6 else ""
        raise BoneSetError(f"{f}: the player's bones {', '.join(missing[:6])}{more} are missing: the file of a set has all {GAME_JOINTS}, as `kiln skeleton player` writes them")
    joint_of = {node: j for j, node in bones.player.items()}
    moved = []
    for j in range(GAME_JOINTS):
        node = bones.player[j]
        up = bones.above[node]
        want = player.parents[j]
        if up is not None and up not in joint_of:
            raise BoneSetError(f"{f}: the player's bone {names[node]!r} hangs on your bone {names[up]!r}: a bone of the player's never hangs on one of yours")
        if (None if up is None else joint_of[up]) != want:
            raise BoneSetError(f"{f}: the player's bone {names[node]!r} hangs on {'no bone' if up is None else repr(names[up])}; the game's hangs on "
                               f"{'no bone' if want is None else B.name(want)}: leave the player's bones as `kiln skeleton player` wrote them")
        if math.dist([bones.world[node][r][3] for r in range(3)], [player.bind[j][r][3] for r in range(3)]) > MOVED_M:
            moved.append(names[node])
    if not moved:
        return []
    return [f"{f}: {len(moved)} of the player's bones are more than 2 mm from where the game has them ({', '.join(moved[:5])}{' ...' if len(moved) > 5 else ''}): "
            "the game poses them from its own skeleton, so a mesh weighted around the moved places shifts by the difference. Don't move the player's bones"]


def _check_own(bones):
    f, names = bones.file, bones.names
    if not bones.own:
        raise BoneSetError(f"{f}: it has no bone of your own: hang your bones below the player's")
    seen = set()
    for node in bones.own:
        n = names[node]
        if not NAME.fullmatch(n) or PLAYERS_NAMES.match(n):
            raise BoneSetError(f"{f}: bone {n!r}: name a bone of yours with letters, digits and _ only, and not \"j\" with a digit after it (those are the player's). "
                               "A name ending in .001 is an editor's copy of a bone: rename it")
        if n in seen:
            raise BoneSetError(f"{f}: two bones are named {n!r}: every bone of yours has a name of its own")
        seen.add(n)
    if len(bones.own) > MAX_OWN:
        raise BoneSetError(f"{f}: {len(bones.own)} bones of your own: a set takes {MAX_OWN}. Delete bones that carry nothing, or split the set")


def _local(parent_bind, bind):
    """A rigid bind relative to its parent's: (position, quaternion)."""
    m = CH.mul(CH.inv_rigid(parent_bind), bind)
    return tuple(m[r][3] for r in range(3)), mat_to_quat([row[:3] for row in m[:3]])


def read(path, player, mod, name, swing=(), was=None, where=""):
    """The set `name` of mod `mod` from the glTF at `path`. player: the player's skeleton (skin.Target with parents); swing: the block's lines
    as physics.json writes a chain; was: the block's former name, which its skeleton's GUID stays with."""
    bones = read_bones(path)
    warnings = _check_players(bones, player)
    _check_own(bones)
    for node in [*bones.player.values(), *bones.own]:
        bad = CH.rigid_problem(bones.world[node])
        if bad:
            raise BoneSetError(f"{bones.file}: bone {bones.names[node]!r} is not at scale 1: {bad}. Apply the armature's transforms (in Blender: Ctrl+A, All Transforms)")
    joint = {node: j for j, node in bones.player.items()}
    joint.update((node, GAME_JOINTS + i) for i, node in enumerate(bones.own))
    parents = [joint[bones.above[node]] for node in bones.own]
    bind = [bones.world[node] for node in bones.own]
    rest = [_local(player.bind[p] if p < GAME_JOINTS else bind[p - GAME_JOINTS], b) for p, b in zip(parents, bind)]
    names = [bones.names[node] for node in bones.own]
    full = f"{mod}:{name}"
    if not isinstance(swing, list | tuple):
        raise BoneSetError(f"{where}.swing: a list of lines")
    try:
        chains = tuple(replace(PH.parse_chain(c, f"{where}.swing[{i}]"), from_set=True) for i, c in enumerate(swing))
    except PH.PhysicsError as e:
        raise BoneSetError(str(e)) from e
    for c in chains:
        for key, joint in (("rootJoint", c.root_joint), ("tipJoint", c.tip_joint)):
            if player_bone(joint) is not None:
                raise BoneSetError(f"{c.where}.{key}: {joint!r} is a bone of the player's, which the game's animations move, so it cannot swing: a line runs "
                                   "over bones of your own, and hangs on what its root hangs on")
            if joint not in names:
                raise BoneSetError(f"{c.where}.{key}: {joint!r} is no bone of your own in {bones.file} ({', '.join(names[:6])}{' ...' if len(names) > 6 else ''})")
    if bones.loose:
        said = [repr(bones.names[i]) for i in bones.loose]
        warnings.append(f"{bones.file}: {', '.join(said[:5])}{' ...' if len(said) > 5 else ''} {'hangs' if len(said) == 1 else 'hang'} on no bone of the player's, so "
                        f"{'it is no bone' if len(said) == 1 else 'they are no bones'} of the set: parent {'it' if len(said) == 1 else 'them'} to one if meant to be")
    warnings += body_warning(bones.file, bones.bodies)
    out = OwnSet(full, number(full), derive(mod, "bone-set", was or name), names, parents, bind, rest, chains, set(), warnings, where)
    if not chains:
        return out
    whole = player.with_own(names, bind, parents, out.guid, GAME_JOINTS + len(names), f"the player's skeleton and the bones of {full}")
    try:
        plan = CH.plan(PH.ModelPhysics(bones.file, chains=chains, where=where), whole, where)
    except CH.ChainError as e:
        raise BoneSetError(str(e)) from e
    out.warnings += [w for w in [*plan.warnings, *PH.warnings(PH.ModelPhysics(bones.file, chains=chains, where=where))] if w not in out.warnings]
    out.swinging = set(plan.simulated)
    for c in chains:
        for i, ball in enumerate(c.colliders):
            at = f"{c.where}.colliders[{i}].joint"
            j = None if ball.joint is None else S.joint_index(whole, ball.joint)
            if j is None:
                raise BoneSetError(f"{at}: {ball.joint!r} is no bone of the set ({bones.file}): name the bone the ball follows")
            if out.swings_only and j >= GAME_JOINTS:
                raise BoneSetError(f"{at}: {ball.joint!r} is a bone of your own, and every bone of this set swings: a ball follows the animated pose, "
                                   "so put it on a bone of the player's (j1_Pelvis, j15_Chest, ...)")
    return out


def steps_from_blocks(mod_dir, *, blocks=None):
    """The steps the "boneSets" of a mod's blocks/*.json ask for, each name once: a later definition of a name replaces an earlier one, as the block
    loader does (kiln lint says so). A file the block names that isn't there is the block loader's to say: the cook leaves the set out."""
    out = {}
    root = Path(mod_dir).resolve()
    for f, doc in J.block_documents(mod_dir) if blocks is None else blocks:
        sets = doc.get("boneSets")
        for name, b in (sets or {}).items() if isinstance(sets, dict) else ():
            model = b.get("model") if isinstance(b, dict) else None
            out.pop(name, None)
            if not isinstance(model, str) or not (root / model).resolve().is_relative_to(root) or not (root / model).is_file():
                continue
            st = {"op": "boneSet", "name": name, "model": model, "from": f"blocks/{f.name}: boneSets.{name}"}
            for k in ("swing", "was"):
                if b.get(k) is not None:
                    st[k] = b[k]
            out[name] = st
    return list(out.values())
