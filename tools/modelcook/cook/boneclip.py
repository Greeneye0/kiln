# SPDX-License-Identifier: MIT
"""Clips for bones (blocks/*.json "boneClips", docs/kiln/modding/models.md#clips-for-bones): one animation of a glTF file made from
`kiln skeleton player`, for the player's bones, a bone set's own, or both. The cook writes <clip>.kbclip, which holds the author's own
motion and no game data.

Each bone's values are relative to its parent, in the game's space, 30 a second: what is laid over the game's pose on the player's
bones and over the rest on a set's own. They are what the file's bone does from where the file has it at rest, carried onto where the
game (or the set's file) has it. A bone gets a track when the animation takes it away from its rest; a bone "bones" names also when the
animation only holds it there.

<clip>.kbclip, little-endian (native/services/visuals/bone_clip_core.h reads it):
  char[4] "KBC1"; u16 version 1; u16 fps 30; u16 frames; u16 tracks; u16 keeps; u16 flags (1 loops, 2 moves player bones,
  4 moves own bones); f32 seconds; u8 set_skeleton[16] (all 0: no set)                                              36 bytes
  tracks x { u16 joint; u8 channels (1 turn, 2 place, 4 size); u8 0; f32 weight; u32 offset from the file's start }   12 bytes
  keeps x u16 joint; padding to 4
  per track: turn i16[4] (x, y, z, w) / 32767 for every frame, then place f32[3], then size f32[3]
"""
import math
import struct
from pathlib import Path

from anicook.gltfdoc import Doc, GltfError, mat_to_quat
from kfc import modjson as J
from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.util import guid_bytes

from . import bodybones as B, boneset as BS, chains as CH, skin as SK

FPS = 30
TURN, PLACE, SIZE = 1, 2, 4
LOOPS, PLAYERS, OWN = 1, 2, 4
MAX_FRAMES = 65535
MAX_BYTES = 32 << 20  # what Kiln reads of a clip file
TURNED = 1e-7  # 1 - |q . rest|: about 0.05 degrees
PLACED = 1e-4  # metres
SIZED = 1e-4


class BoneClipError(Exception):
    pass


def _named(name, s, other, where):
    """The joints a name in "bones" stands for: a bone or group of the player's, or a bone of the clip's set. other: the clip's set when it is
    another mod's."""
    found = B.joints(name)
    if found is not None:
        return found
    of, cut, bone = name.rpartition("/")
    if other is not None:
        raise BoneClipError(f"{where}: {name!r} is no bone or group of the player's, and {other!r} is another mod's set: the cook reads this mod's "
                            "files only, so a clip for it moves the player's bones only")
    if s is None:
        raise BoneClipError(f"{where}: {name!r} is no bone or group of the player's ({', '.join(B.GROUPS)}, j17): for a bone of a set, name the set under \"set\"")
    if cut and of not in (s.full, s.full.partition(":")[2]):
        raise BoneClipError(f"{where}: {name!r} is a bone of another set than the clip's ({s.full})")
    if bone not in s.names:
        raise BoneClipError(f"{where}: {s.full} has no bone {bone!r} (it has {', '.join(s.names[:8])}{' ...' if len(s.names) > 8 else ''})")
    return [BS.GAME_JOINTS + s.names.index(bone)]


def _weights(bones, s, other, where):
    """{joint: weight} of "bones", a list of names (each 1) or {name: weight}; a single bone's wins over a group's. None without it."""
    if bones is None:
        return None
    if isinstance(bones, list):
        bones = dict.fromkeys(bones, 1.0) if all(isinstance(x, str) for x in bones) else None
    if not isinstance(bones, dict):
        raise BoneClipError(f"{where}.bones: a list of bone names, or names with weights 0 to 1")
    found = []
    for name, w in bones.items():
        at = f"{where}.bones.{name}"
        if isinstance(w, bool) or not isinstance(w, int | float) or not 0 <= w <= 1:
            raise BoneClipError(f"{at}: a weight is a number from 0 to 1")
        joints = _named(name, s, other, at)
        if s is not None and len(joints) == 1 and joints[0] in s.swinging:
            raise BoneClipError(f"{at}: {name!r} swings by itself (the set's \"swing\"), so no clip moves it: take it out of one of the two")
        found.append((joints, float(w)))
    out = {}
    for joints, w in sorted(found, key=lambda x: len(x[0]) == 1):
        out.update(dict.fromkeys(joints, w))
    return out


def _keeps(names, where):
    """The joints of "keepsDirection", which are the player's."""
    if not isinstance(names, list | tuple) or not all(isinstance(x, str) for x in names):
        raise BoneClipError(f"{where}.keepsDirection: a list of bone names")
    out = set()
    for i, name in enumerate(names):
        joints = B.joints(name)
        if joints is None:
            raise BoneClipError(f"{where}.keepsDirection[{i}]: {name!r} is no bone or group of the player's: only those keep the direction the game gave them")
        out.update(joints)
    return sorted(out)


def _animation(doc, fname, name, where):
    """(its name, {node: {path: Channel}}) of the animation a clip takes."""
    have = [a.get("name") or f"animation{i}" for i, a in enumerate(doc.doc.get("animations", []))]
    if not have:
        raise BoneClipError(f"{where}.gltf: {fname} has no animation: export it with its animation")
    if name is None and len(have) > 1:
        raise BoneClipError(f"{where}.animation: {fname} has {len(have)} animations: say which ({', '.join(have)})")
    name = have[0] if name is None else name
    if have.count(name) != 1:
        raise BoneClipError(f"{where}.animation: {fname} has {'no animation' if name not in have else 'two animations named'} {name!r} (it has {', '.join(have)})")
    return name, dict(doc.animations()[name])


def _local(node, channels, t):
    """A node's transform relative to its parent node at time t, as a glTF matrix."""
    n = node
    if "matrix" in n and not channels:
        m = n["matrix"]
        return [[m[c * 4 + r] for c in range(4)] for r in range(4)]
    place = channels["translation"].eval(t) if "translation" in channels else n.get("translation", (0.0, 0.0, 0.0))
    turn = channels["rotation"].eval(t) if "rotation" in channels else n.get("rotation", (0.0, 0.0, 0.0, 1.0))
    size = channels["scale"].eval(t) if "scale" in channels else n.get("scale", (1.0, 1.0, 1.0))
    return SK._trs(place, turn, size)


def _parts(m, where):
    """(place, quaternion x y z w, size) of a 4x4 (rows) without shear."""
    cols = [[m[r][c] for r in range(3)] for c in range(3)]
    size = [math.sqrt(sum(x * x for x in col)) for col in cols]
    det = sum(cols[0][i] * (cols[1][(i + 1) % 3] * cols[2][(i + 2) % 3] - cols[1][(i + 2) % 3] * cols[2][(i + 1) % 3]) for i in range(3))
    if det < 0:
        size[0] = -size[0]
    if min(abs(s) for s in size) < 1e-6:
        raise BoneClipError(f"{where}: its size goes to nothing: a bone's size stays above 0")
    rows = [[cols[c][r] / size[c] for c in range(3)] for r in range(3)]
    return (m[0][3], m[1][3], m[2][3]), mat_to_quat(rows), tuple(size)


def read(path, player, mod, name, sets, animation=None, of=None, bones=None, keeps=(), loop=True, where=""):
    """The clip `name` of mod `mod` from the glTF at `path`. player: the player's skeleton (skin.Target with parents); sets: {block name:
    boneset.OwnSet} of the mod; of: the block's "set"; bones, keeps, loop: its "bones", "keepsDirection", "loop".
    -> (<clip>.kbclip, {"name", "tracks", "keeps", "frames", "seconds", "warnings"})."""
    fname = Path(path).name
    s, other = None, None
    if of is not None:
        owner, _, short = str(of).rpartition(":")
        if owner and owner != mod:
            other = str(of)
        elif short in sets:
            s = sets[short]
        else:
            have = f"it has {', '.join(sorted(sets))}" if sets else 'name it under "boneSets" in a blocks/*.json'
            raise BoneClipError(f"{where}.set: this mod has no bone set {of!r} ({have})")
    if not isinstance(loop, bool):
        raise BoneClipError(f"{where}.loop: true or false")
    weights = _weights(bones, s, other, where)
    kept = _keeps([] if keeps is None else keeps, where)
    shape = BS.read_bones(path)
    try:
        doc = Doc(path)
        chosen, channels = _animation(doc, fname, animation, where)
        times = [x for c in channels.values() for ch in c.values() for x in (ch.times[0], ch.times[-1])]
    except (OSError, ValueError, KeyError, IndexError, TypeError, AttributeError, struct.error, GltfError) as e:
        raise BoneClipError(f"{where}.gltf: {fname}: its animation can't be read ({e})") from e
    if not times:
        raise BoneClipError(f"{where}.animation: {chosen!r} of {fname} moves nothing")
    t0, t1 = min(times), max(times)
    steps = round((t1 - t0) * FPS)
    if not 0 <= steps < MAX_FRAMES:
        raise BoneClipError(f"{where}: {chosen!r} of {fname} is {t1 - t0:.0f} seconds long: a clip holds {MAX_FRAMES // FPS} at most")
    at = [t0 + (t1 - t0) * f / steps for f in range(steps + 1)] if steps else [t0]
    nodes, names = shape.doc.get("nodes", []), shape.names
    parent = [None] * len(nodes)
    for i, n in enumerate(nodes):
        for c in n.get("children", []):
            parent[c] = i
    joint = {node: j for j, node in shape.player.items()}
    if s is not None:
        joint.update((node, BS.GAME_JOINTS + s.names.index(names[node])) for node in shape.own if names[node] in s.names)
    own_nodes = set(shape.own)

    def moving(node):
        """Whether the animation takes a node away from where the file has it."""
        rest = _local(nodes[node], {}, t0)
        return any(abs(a - b) > 1e-4 for t in at for x, y in zip(_local(nodes[node], channels[node], t), rest) for a, b in zip(x, y))

    def file_to_game(node, j):
        """In glTF's axes: the fixed step from the bone as the file has it at rest to the bone as the game, or the set's file, has it."""
        game = player.bind[j] if j < BS.GAME_JOINTS else s.bind[j - BS.GAME_JOINTS]
        file = SK._mirror(shape.world[node])
        bad = CH.rigid_problem(file)
        if bad:
            raise BoneClipError(f"{where}: bone {names[node]!r} of {fname} is not at scale 1: {bad}. Apply the armature's transforms (in Blender: Ctrl+A, All Transforms)")
        fix = CH.mul(CH.inv_rigid(file), SK._mirror(game))
        return fix, math.dist([file[r][3] for r in range(3)], [SK._mirror(game)[r][3] for r in range(3)])

    warnings, no_bone, moved, tracks = [], [], [], []
    identity = SK._identity()
    for node in sorted(channels):
        j = joint.get(node)
        if j is None:
            if not moving(node):  # an editor keys everything: what stands still is nobody's
                continue
            if node not in own_nodes:
                no_bone.append(names[node])
            elif weights is None:  # with "bones", only what it names moves
                if other is not None:
                    raise BoneClipError(f"{where}.set: {fname} moves the bone {names[node]!r} of {other!r}, another mod's set: the cook reads this mod's "
                                        "files only, so a clip for it moves the player's bones only")
                if s is None:
                    raise BoneClipError(f"{where}.set: {fname} moves the bone {names[node]!r}, which isn't the player's: name its bone set under \"set\"")
                raise BoneClipError(f"{where}: {fname} moves the bone {names[node]!r}, which {s.full} doesn't have: add it to the set's file, or take its keys out")
            continue
        if weights is not None and not weights.get(j):
            continue
        if s is not None and j in s.swinging:  # an editor keys every bone: a swinging one is the game's, and left alone
            continue
        up = player.parents[j] if j < BS.GAME_JOINTS else s.parents[j - BS.GAME_JOINTS]
        above = shape.above[node]
        if (None if above is None else joint.get(above)) != up:
            want = "no bone" if up is None else B.name(up) if up < BS.GAME_JOINTS else s.names[up - BS.GAME_JOINTS]
            raise BoneClipError(f"{where}: bone {names[node]!r} of {fname} hangs on {'no bone' if above is None else repr(names[above])}, not on {want}: "
                                "animate the skeleton `kiln skeleton player` writes, with the set's bones where the set's file has them")
        # the nodes between the bone above (or the scene's root) and this one stand still
        chain, p = [], parent[node]
        while p is not None and p != above:
            chain.append(p)
            p = parent[p]
        over = identity
        for p in reversed(chain):
            over = CH.mul(over, _local(nodes[p], {}, t0))
        fix, off = file_to_game(node, j)
        unfix = identity
        if above is not None:
            unfix = CH.inv_rigid(file_to_game(above, up)[0])
        if off > BS.MOVED_M:
            moved.append(names[node])
        lead = CH.mul(unfix, over)
        values, last = [], None
        for t in at:
            v, q, size = _parts(SK._mirror(CH.mul(CH.mul(lead, _local(nodes[node], channels[node], t)), fix)), f"{where}: bone {names[node]!r}")
            if last is not None and sum(a * b for a, b in zip(q, last)) < 0:
                q = tuple(-x for x in q)  # the short way from frame to frame
            values.append((v, q, size))
            last = q
        if j < BS.GAME_JOINTS:
            bind = player.bind[j] if up is None else CH.mul(CH.inv_rigid(player.bind[up]), player.bind[j])
            rest_place, rest_turn = [bind[r][3] for r in range(3)], mat_to_quat([row[:3] for row in bind[:3]])
        else:
            rest_place, rest_turn = s.rest[j - BS.GAME_JOINTS]
        listed = weights is not None and "rotation" in channels[node]
        has = 0
        if listed or any(1 - abs(sum(a * b for a, b in zip(q, rest_turn))) > TURNED for _, q, _ in values):
            has |= TURN
        if any(math.dist(v, rest_place) > PLACED for v, _, _ in values):
            has |= PLACE
        if any(abs(x - 1) > SIZED for _, _, v in values for x in v):
            has |= SIZE
        if j == 0 and has and weights is None:
            warnings.append(f"{where}: {names[node]!r} carries the character's place, so the clip leaves it out: name it under \"bones\" to move it all the same")
            continue
        if has:
            tracks.append((j, has, 1.0 if weights is None else weights[j], values))
    if no_bone:
        warnings.append(f"{where}: {fname} also moves {', '.join(repr(n) for n in no_bone[:4])}, which {'is' if len(no_bone) == 1 else 'are'} no bone: "
                        "a clip moves bones only, so that motion is left out")
    if moved:
        warnings.append(f"{where}: {len(moved)} bones of {fname} are more than 2 mm from where the game, or the set's file, has them ({', '.join(moved[:5])}): "
                        "the clip is carried onto the bones as they are there")
    if not tracks and not kept:
        other_names = f": it moves {', '.join(repr(n) for n in no_bone[:4])}{' ...' if len(no_bone) > 4 else ''}, which {'is' if len(no_bone) == 1 else 'are'} no bone of " \
            "the player's. Animate the skeleton `kiln skeleton player` writes, whose bones are named j0, j1_Pelvis, ..., and leave their names" if no_bone else ""
        raise BoneClipError(f"{where}{'.bones' if weights is not None else ''}: {chosen!r} of {fname} moves none of the bones the clip may move{other_names}")
    warnings += BS.body_warning(fname, shape.bodies)
    tracks.sort(key=lambda x: x[0])
    return _file(tracks, kept, len(at), steps / FPS, loop, s), {"name": f"{mod}:{name}", "tracks": len(tracks), "keeps": len(kept), "frames": len(at),
                                                                "seconds": steps / FPS, "warnings": warnings}


def _file(tracks, kept, frames, seconds, loop, s):
    flags = (LOOPS if loop else 0) | (PLAYERS if kept or any(j < BS.GAME_JOINTS for j, *_ in tracks) else 0) \
        | (OWN if any(j >= BS.GAME_JOINTS for j, *_ in tracks) else 0)
    tables = 36 + 12 * len(tracks) + 2 * len(kept)
    tables += -tables % 4
    sizes = [frames * ((8 if has & TURN else 0) + (12 if has & PLACE else 0) + (12 if has & SIZE else 0)) for _, has, _, _ in tracks]
    if tables + sum(sizes) > MAX_BYTES:
        raise BoneClipError(f"the clip comes to {(tables + sum(sizes)) / (1 << 20):.0f} MiB, and Kiln reads 32 at most: shorten it, or name fewer bones under \"bones\"")
    out = bytearray(struct.pack("<4s6Hf16s", b"KBC1", 1, FPS, frames, len(tracks), len(kept), flags, seconds, guid_bytes(s.guid) if s is not None else bytes(16)))
    offset = tables
    for (j, has, weight, _), size in zip(tracks, sizes):
        out += struct.pack("<HBBfI", j, has, 0, weight, offset)
        offset += size
    for j in kept:
        out += struct.pack("<H", j)
    out += bytes(tables - len(out))
    for _, has, _, values in tracks:
        if has & TURN:
            for _, q, _ in values:
                out += struct.pack("<4h", *(max(-32767, min(32767, CH.round_away(x * 32767))) for x in q))
        if has & PLACE:
            for v, _, _ in values:
                out += struct.pack("<3f", *v)
        if has & SIZE:
            for _, _, v in values:
                out += struct.pack("<3f", *v)
    return bytes(out)


def steps_from_blocks(mod_dir, *, blocks=None):
    """The steps the "boneClips" of a mod's blocks/*.json ask for, each name once, a later definition instead of an earlier one as in the block
    loader. A file the block names that isn't there is the loader's to say: the cook leaves the clip out."""
    out = {}
    root = Path(mod_dir).resolve()
    for f, doc in J.block_documents(mod_dir) if blocks is None else blocks:
        clips = doc.get("boneClips")
        for name, b in (clips or {}).items() if isinstance(clips, dict) else ():
            gltf = b.get("gltf") if isinstance(b, dict) else None
            out.pop(name, None)
            if not isinstance(gltf, str) or not (root / gltf).resolve().is_relative_to(root) or not (root / gltf).is_file():
                continue
            st = {"op": "boneClip", "name": name, "gltf": gltf, "from": f"blocks/{f.name}: boneClips.{name}"}
            for k in ("animation", "set", "bones", "keepsDirection", "loop"):
                if b.get(k) is not None:
                    st[k] = b[k]
            out[name] = st
    return list(out.values())
