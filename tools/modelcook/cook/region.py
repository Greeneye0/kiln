# SPDX-License-Identifier: MIT
"""Regions of the game's own body that a mod hides (the "bodyRegions" blocks), since 0.2.0-dev.33.34. Not yet seen in a real game.

A region is described in the rest pose of `kiln skeleton player`'s glTF (metres, y up, +z forward): ellipsoids ("volumes", with
"mirror" for the other side), a closed mesh ("model") and a bone or group of bones ("bone": every vertex weighted at least half to it);
all of them together. The cook on the player's PC reads each model of the installed game that an item of the region's slot uses and
writes one small file per model: a clean patch of new vertices curved like the skin around the region, and one blend shape. With the
shape at 0 the patch is folded to a point and the model is the game's; at 1 the old vertices are folded away inside and the patch
comes out. No game data ships with a mod: the files are made from the game's data, so they stay in assets/cooked, which a package
leaves out. At boot Kiln joins the region files of all mods into one copy of each touched model (native/services/visuals).

The patch: every triangle with a picked vertex (of every LOD), with vertices of its own for all corners. The picked positions are
filled with the bi-Laplacian (welded by position at 0.01 mm, the border and three rings around it fixed), so they curve on like the skin.
Its folded position, and the place the old picked vertices move to, is a point well inside the model: the mean of the picked vertices of
one connected patch, moved onto the line of the bone they are mostly weighted to.

The file, <model guid>.<shape guid>.region, little-endian:

    char[4] "KRGN", u16 version 1, u16 lods, u8 model[16], u8 shape[16], u8 base_hash[16] (the renderData hash of the game's model)
    u32 group (vertexDataByteOffset of the source group), u32 patch_vertices, u32 moved
    patch_vertices x 24   the patch's vertices as a vertex group holds them: all P (8 B each), then all N, T, C and UV (4 B each), in the
                          model's own quantisation; positions folded
    patch_vertices x 8    the skin entries (the model's own palette numbers)
    patch_vertices x 6    the shape's deltas, 3 x f16
    moved x 12            u32 vertex in the group, 3 x f16 delta, u16 0
    per LOD: u32 count, then count x u16 indices into the patch

The shape's GUID follows from the region's content (shape_text), so equal regions of two mods are one shape.

Loose strips (hair, a beard: open pieces with much edge for their size) are not filled, the fill turns over on itself on them. A strip goes
as a whole when half of it or its root is inside the region, folded away to a point inside the head, and stays as it is otherwise. So a model
of strips gets no patch: patch_vertices 0, and only moved vertices. No slot is named for this, the triangles say it.

The same bytes on Python 3.10 to 3.14: no sum() on floats (3.12 changed it), sets are only read sorted, only the standard library."""
import hashlib
import heapq
import math
import struct
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent.parent / "kfc"))

from kfc.adding import sum  # noqa: E402  # match Python 3.14 float rounding across 3.10+
from kfc import mesh as M  # noqa: E402
from kfc.archive import ResourceKey  # noqa: E402
from kfc.blob import Decoder  # noqa: E402

from . import bodybones as BB, geometry as G, gltf, worn as W  # noqa: E402

# The game's BodyPart slots (items' equipment.slot is BodyPart_<name>), as Kiln.Visuals' BodyPartSlot names them.
SLOTS = ("Head", "Hair", "EyeBrow", "Beard", "Neck", "Collar", "Chest", "Waist", "Crotch", "UpperArms", "LowerArms", "Hands",
         "UpperLegs", "LowerLegs", "Feet")
SECTION = "bodyRegions"
MAGIC, VERSION = b"KRGN", 1
ZERO_GUID = "00000000-0000-0000-0000-000000000000"
WELD = 1e5  # vertices within 0.01 mm are one point of the surface
RINGS = 3  # rings around the region that the fill holds fixed
HALF = 128  # of the 255 the four weights of a vertex add to: "at least half"
# A connected piece is a loose strip with 3 open edges or more to 10 triangles: the game's hair cards have 5 to 20, a hair cap or a braid under 2
OPEN, PER = 3, 10
SKULL = 0.10  # the middle of the skull, up the head bone: of a strip's two ends the one nearer it is on the scalp (93 % of the game's hair strips, all of its beards')
ROOT = 0.005  # the vertices this much farther than a strip's nearest one are its root too
_HEAD = struct.Struct("<4sHH16s16s16s")
_COUNTS = struct.Struct("<III")
_MOVED = struct.Struct("<I3eH")


class RegionError(Exception):
    pass


class Region:
    """A region as the cook takes it: parse() of a block or a recipe step."""

    def __init__(self, name, slot, volumes, mesh_path, mesh_bytes, mesh, bone):
        self.name, self.slot, self.volumes = name, slot, volumes
        self.mesh_path, self.mesh_bytes, self.mesh, self.bone = mesh_path, mesh_bytes, mesh, bone

    def shape_text(self):
        return shape_text(self.slot, self.volumes, hashlib.sha256(self.mesh_bytes).hexdigest() if self.mesh_bytes is not None else "", self.bone or "")

    def shape_id(self):
        """The shape's GUID in the game's byte order: the first 16 bytes of the SHA-256 of shape_text()."""
        return hashlib.sha256(self.shape_text().encode("utf-8")).digest()[:16]


# ---- the shape's identity (the C# side computes the same) ----

def tenth_mm(v):
    """A length in metres as whole tenths of a millimetre, rounded half away from zero."""
    a = abs(v * 10000.0)
    n = math.floor(a)
    if a - n >= 0.5:
        n += 1
    return int(n) if v >= 0 else -int(n)


def shape_text(slot, volumes, mesh_sha, bone):
    """volumes: [(center, radii, mirror)] in the order the author wrote them."""
    parts = [f"kiln-region-1|{slot}|"]
    for c, r, mirror in volumes:
        parts.append(",".join(str(tenth_mm(v)) for v in (*c, *r)) + f",{1 if mirror else 0};")
    parts.append(f"|{mesh_sha}|{bone}")
    return "".join(parts)


# ---- reading a block or a recipe step ----

def _number(v):
    return not isinstance(v, bool) and isinstance(v, (int, float)) and math.isfinite(v) and abs(v) < 1000.0


def _triple(v):
    return isinstance(v, list) and len(v) == 3 and all(_number(x) for x in v)


def slot_name(of):
    for s in SLOTS:
        if isinstance(of, str) and of.lower() == s.lower():
            return s
    raise RegionError(f"\"of\" is {of!r}: one of {', '.join(SLOTS)}")


def parse(spec, mod_dir, where=None):
    """A region from {"name", "of", "volumes", "model", "bone"} (a block or a recipe step), its mesh read. where: what messages call it."""
    where = where or f"region {spec.get('name')!r}"
    try:
        slot = slot_name(spec.get("of"))
        volumes = []
        given = spec.get("volumes")
        if given is not None:
            if not isinstance(given, list):
                raise RegionError("\"volumes\" is a list of {\"center\": [x, y, z], \"radii\": [x, y, z], \"mirror\": true}")
            for i, v in enumerate(given):
                c, r = (v.get("center"), v.get("radii")) if isinstance(v, dict) else (None, None)
                if not _triple(c) or not _triple(r) or not all(x > 0 for x in r) or not isinstance(v.get("mirror", False), bool):
                    raise RegionError(f"volumes[{i}]: \"center\" and \"radii\" are [x, y, z] in metres, the radii above 0, \"mirror\" true or false")
                volumes.append((tuple(float(x) for x in c), tuple(float(x) for x in r), v.get("mirror", False)))
        bone = spec.get("bone")
        if bone is not None and (not isinstance(bone, str) or BB.joints(bone) is None):
            raise RegionError(f"\"bone\" is {bone!r}: a bone of the player (j17 or j17_Head) or a group ({', '.join([*BB.GROUPS, *BB.BOTH_SIDES, 'Body'])})")
        path = spec.get("model")
        data = mesh = None
        if path is not None:
            if not isinstance(path, str) or not path.lower().endswith((".glb", ".gltf")) or not W._in_mod(mod_dir, path):
                raise RegionError(f"\"model\" is {path!r}: a .glb or .gltf file in the mod's folder")
            file = Path(mod_dir) / path
            data = file.read_bytes()
            try:
                mesh = ClosedMesh.from_gltf(gltf.read(file))
            except (gltf.GltfError, ValueError, KeyError, IndexError, TypeError, struct.error) as e:
                raise RegionError(f"{path}: {e}") from e
        if not volumes and mesh is None and bone is None:
            raise RegionError("it has no \"volumes\", \"model\" or \"bone\": nothing says which part of the body it is")
    except RegionError as e:
        raise RegionError(f"{where}: {e}") from e
    return Region(spec.get("name"), slot, volumes, path, data, mesh, bone)


def files_from_blocks(mod_dir):
    """{name: block} of the "bodyRegions" of a mod's blocks/*.json, in file and name order; a later definition of a name replaces an earlier one, as the
    block loader does (kiln lint says so)."""
    from kfc import modjson as J
    out = {}
    for f in J.files(Path(mod_dir) / "blocks"):
        try:
            doc = J.read(f)
        except ValueError:
            continue  # the block loader and kiln lint say what is wrong with it
        section = doc.get(SECTION) if isinstance(doc, dict) else None
        for name, block in (section if isinstance(section, dict) else {}).items():
            if isinstance(block, dict):
                out[name] = block
    return out


def steps_from_blocks(mod_dir, left_out=()):
    """The region steps of a mod's blocks, without the ones in left_out ({(kind, name)}: what a player's cook goes on without)."""
    return [{"tool": "modelcook", "op": "region", "name": name, "of": b.get("of"), **{k: b[k] for k in ("volumes", "model", "bone") if k in b},
             "fromBlocks": True} for name, b in files_from_blocks(mod_dir).items() if (SECTION, name) not in left_out]


# ---- what a closed mesh of the author's holds ----

class ClosedMesh:
    """A triangle mesh in the glTF's space, asked whether a point is inside it (a ray along +x crosses it an odd number of times). Its triangles are
    sorted into a grid over (y, z), so a point is only compared with the few above and below it."""

    CELLS = 32

    def __init__(self, triangles, open_edges=0):
        self.triangles, self.open_edges = triangles, open_edges
        pts = [p for t in triangles for p in t]
        self.lo = tuple(min(p[i] for p in pts) for i in range(3))
        self.hi = tuple(max(p[i] for p in pts) for i in range(3))
        self.size = tuple(max((self.hi[i] - self.lo[i]) / self.CELLS, 1e-9) for i in range(3))
        self.grid = {}
        for n, t in enumerate(triangles):
            ys, zs = [p[1] for p in t], [p[2] for p in t]
            for gy in range(self._cell(1, min(ys)), self._cell(1, max(ys)) + 1):
                for gz in range(self._cell(2, min(zs)), self._cell(2, max(zs)) + 1):
                    self.grid.setdefault((gy, gz), []).append(n)

    def _cell(self, axis, v):
        return max(0, min(self.CELLS - 1, int((v - self.lo[axis]) / self.size[axis])))

    @classmethod
    def from_gltf(cls, doc):
        tris = []
        for p in doc["primitives"]:
            pos, idx = p["positions"], p["indices"]
            tris += [(pos[a], pos[b], pos[c]) for a, b, c in zip(idx[0::3], idx[1::3], idx[2::3])]
        if not tris:
            raise RegionError("the file has no triangles")
        ids, edges = {}, {}
        for t in tris:
            w = [ids.setdefault(_weld(p), len(ids)) for p in t]
            if len(set(w)) < 3:
                continue
            for a, b in ((w[0], w[1]), (w[1], w[2]), (w[2], w[0])):
                edges[(min(a, b), max(a, b))] = edges.get((min(a, b), max(a, b)), 0) + 1
        return cls(tris, len([1 for n in edges.values() if n % 2]))

    def inside(self, p):
        if any(p[i] < self.lo[i] or p[i] > self.hi[i] for i in range(3)):
            return False
        # a hair off the point, so the ray does not run through an edge two triangles share
        y, z = p[1] + 1.2345e-8, p[2] + 2.3456e-8
        crossed = 0
        for n in self.grid.get((self._cell(1, y), self._cell(2, z)), ()):
            a, b, c = self.triangles[n]
            d = (b[1] - a[1]) * (c[2] - a[2]) - (c[1] - a[1]) * (b[2] - a[2])
            if d == 0.0:
                continue
            u = ((y - a[1]) * (c[2] - a[2]) - (c[1] - a[1]) * (z - a[2])) / d
            v = ((b[1] - a[1]) * (z - a[2]) - (y - a[1]) * (b[2] - a[2])) / d
            if u >= 0.0 and v >= 0.0 and u + v <= 1.0 and a[0] + u * (b[0] - a[0]) + v * (c[0] - a[0]) > p[0]:
                crossed += 1
        return crossed % 2 == 1


def _weld(p):
    return (int(round(p[0] * WELD)), int(round(p[1] * WELD)), int(round(p[2] * WELD)))


# ---- the slot's models and the region's vertices in them ----

def slot_models(k, t, shared=None):
    """{slot: [(model GUID, the items' debug names)]} of the installed game: every model an item of that slot uses, its own and its variants."""
    def read():
        th, mh = t.get("keen::ItemInfo")["hash"], t.get("keen::RenderModel")["hash"]
        dec = Decoder(t)
        found = {}
        for key in k.resources_of_type(th):
            v = dec.decode(th, k.read(key))
            eq = v.get("equipment") or {}
            slot = str(eq.get("slot"))
            if not slot.startswith("BodyPart_"):
                continue
            for g in [eq.get("visualModel"), *[m.get("model") for m in eq.get("visualModels") or []]]:
                if g and str(g) != ZERO_GUID and k.has(ResourceKey(str(g), mh, 0)):
                    found.setdefault(slot[len("BodyPart_"):], {}).setdefault(str(g).lower(), set()).add(v.get("debugName") or "")
        return {s: [(g, sorted(names)) for g, names in sorted(m.items())] for s, m in found.items()}
    return shared.once(("slot-models",), read) if shared is not None else read()


class Group:
    """One vertex group of a model: the vertices the meshes of every LOD share."""

    def __init__(self, offset, mesh):
        self.offset, self.mesh = offset, mesh  # mesh: the first that uses it (its format, count and skin offset)
        self.count = 0
        self.lods = {}  # {lod: [indices]}
        self.cloth = False


def groups_of(m):
    out = {}
    for li, lod in enumerate(m.desc["lods"]):
        for x in m.desc["meshes"][lod["meshOffset"]:lod["meshOffset"] + lod["meshCount"]]:
            g = out.get(x["vertexDataByteOffset"])
            if g is None:
                g = out[x["vertexDataByteOffset"]] = Group(x["vertexDataByteOffset"], x)
            g.count = max(g.count, x["vertexCount"])
            g.lods.setdefault(li, []).extend(M.indices_of(m, x))
            g.cloth = g.cloth or bool(x.get("clothMeshIndex"))
    return [out[o] for o in sorted(out)]


def _skin_rows(m, g):
    """[(4 model joints, 4 weights)] of a group's skin stream, None for a model without one."""
    sd = m.desc.get("skinningData") or {}
    if not sd.get("count"):
        return None
    st = sd["start"] + 8 * g.mesh["skinVertexOffset"]
    raw = m.data[st:st + 8 * g.count]
    if len(raw) != 8 * g.count:
        return None
    return [(raw[8 * i:8 * i + 4], raw[8 * i + 4:8 * i + 8]) for i in range(g.count)]


def _skeleton_weights(rows, smap, i):
    """[(skeleton joint, weight 0..255)] of vertex i."""
    j, w = rows[i]
    return [(smap[j[n]] if j[n] < len(smap) else 0, w[n]) for n in range(4) if w[n]]


def pick(region, positions, used, rows, smap):
    """The vertices of a group (indices of `used`) inside the region. positions: the game's (x mirrored from the glTF's)."""
    bone = set(BB.joints(region.bone)) if region.bone is not None else None
    out = []
    for i in used:
        x, y, z = positions[i]
        p = (-x, y, z)  # the glTF's side of the mirror: what "volumes" and "model" are written in
        hit = False
        for (cx, cy, cz), (rx, ry, rz), mirror in region.volumes:
            for sx in (cx, -cx) if mirror else (cx,):
                dx, dy, dz = (p[0] - sx) / rx, (p[1] - cy) / ry, (p[2] - cz) / rz
                if dx * dx + dy * dy + dz * dz < 1.0:
                    hit = True
                    break
            if hit:
                break
        if not hit and region.mesh is not None:
            hit = region.mesh.inside(p)
        if not hit and bone is not None and rows is not None:
            total = 0
            for j, w in _skeleton_weights(rows, smap, i):
                if j in bone:
                    total += w
            hit = total >= HALF
        if hit:
            out.append(i)
    return out


# ---- the fill ----

def _neighbours(tris, wid):
    nb = {}
    for a, b, c in tris:
        a, b, c = wid[a], wid[b], wid[c]
        for x, y in ((a, b), (b, c), (c, a)):
            if x != y:
                nb.setdefault(x, set()).add(y)
                nb.setdefault(y, set()).add(x)
    return nb


def _components(nodes, nb):
    """The connected components of `nodes` in the surface, each sorted, in the order of their first member."""
    left, out = set(nodes), []
    for start in sorted(nodes):
        if start not in left:
            continue
        left.discard(start)
        comp, stack = [start], [start]
        while stack:
            for y in sorted(nb.get(stack.pop(), ())):
                if y in left:
                    left.discard(y)
                    comp.append(y)
                    stack.append(y)
        out.append(sorted(comp))
    return out


def fill(at, nb, free):
    """The positions of the welded points `free` (a set) that solve the bi-Laplacian with every other point of `at` fixed: {point: (x, y, z)}.
    The elimination takes the row with the fewest entries first (the lowest number among equals), so the order is the same on every machine."""
    near = set(free)
    for _ in range(RINGS):
        near |= {y for x in near for y in nb.get(x, ())}
    around = {i: sorted(nb.get(i, set()) & near) for i in sorted(near)}
    lap = {i: dict([(i, 1.0)] + [(j, -1.0 / max(1, len(around[i]))) for j in around[i]]) for i in around}
    rows = {}
    for i in sorted(free):
        r, rhs = {}, [0.0, 0.0, 0.0]
        for kk, a in lap[i].items():
            for j, b in lap[kk].items():
                if j in free:
                    r[j] = r.get(j, 0.0) + a * b
                else:
                    u = at[j]
                    v = a * b
                    rhs[0] -= v * u[0]
                    rhs[1] -= v * u[1]
                    rhs[2] -= v * u[2]
        r[i] = r.get(i, 0.0) + 1e-9
        rows[i] = (r, rhs)
    cols = {i: set() for i in rows}
    for i, (r, _) in rows.items():
        for j in r:
            cols[j].add(i)
    heap = [(len(r), i) for i, (r, _) in rows.items()]
    heapq.heapify(heap)
    left, order = set(rows), []
    while left:
        size, p = heapq.heappop(heap)
        if p not in left or len(rows[p][0]) != size:
            continue  # an entry of an earlier size
        left.discard(p)
        order.append(p)
        rp, bp = rows[p]
        d = rp[p]
        for i in sorted(cols[p]):
            if i not in left:
                continue
            r, b = rows[i]
            f = r.pop(p) / d
            for j, v in rp.items():
                if j != p:
                    if j not in r:
                        cols[j].add(i)
                    r[j] = r.get(j, 0.0) - f * v
            b[0] -= f * bp[0]
            b[1] -= f * bp[1]
            b[2] -= f * bp[2]
            heapq.heappush(heap, (len(r), i))
    out = {}
    for p in reversed(order):
        r, b = rows[p]
        s = [b[0], b[1], b[2]]
        for j, v in r.items():
            if j != p:
                q = out[j]
                s[0] -= v * q[0]
                s[1] -= v * q[1]
                s[2] -= v * q[2]
        out[p] = (s[0] / r[p], s[1] / r[p], s[2] / r[p])
    return out


# ---- loose strips ----

def _triangles(indices):
    return [tuple(indices[i:i + 3]) for i in range(0, len(indices) - 2, 3)]


def _welded(positions, used):
    """{vertex: welded point}: the vertices at one place are one point of the surface."""
    ids = {}
    return {i: ids.setdefault(_weld(positions[i]), len(ids)) for i in used}

def _strips(tris, wid):
    """The connected pieces of the surface that are loose strips, each as its welded points. A triangle drawn from both sides counts once."""
    nb = _neighbours(tris, wid)
    pieces = _components(nb, nb)
    piece = {p: n for n, points in enumerate(pieces) for p in points}
    size, edges, open_edges = [0] * len(pieces), {}, [0] * len(pieces)
    for a, b, c in sorted({tuple(sorted((wid[a], wid[b], wid[c]))) for a, b, c in tris}):
        if a == b or b == c:
            continue
        size[piece[a]] += 1
        for edge in ((a, b), (b, c), (a, c)):
            edges[edge] = edges.get(edge, 0) + 1
    for (a, _), n in edges.items():
        if n == 1:
            open_edges[piece[a]] += 1
    return [points for n, points in enumerate(pieces) if size[n] and open_edges[n] * PER >= size[n] * OPEN]


def _skull(picked, rows, smap, hierarchy):
    """The point a strip's root is the nearest end to, when what is picked hangs on the head or neck. None elsewhere: no root is judged."""
    joint = _main_joint(picked, rows, smap) if rows is not None and hierarchy is not None else None
    head = BB.GROUPS["Head"]
    if joint not in (*head, *BB.GROUPS["Neck"]) or head[0] >= len(hierarchy["skinToJointMatrices"]):
        return None
    at, d = _axis(hierarchy, head[0])
    return (at[0] + d[0] * SKULL, at[1] + d[1] * SKULL, at[2] + d[2] * SKULL)


def _rooted(strip, positions, picked, skull):
    """Whether most of the root of a strip is inside the region."""
    far = {}
    for i in strip:
        x, y, z = positions[i][0] - skull[0], positions[i][1] - skull[1], positions[i][2] - skull[2]
        far[i] = math.sqrt(x * x + y * y + z * z)
    near = min(far.values())
    root = [i for i in strip if far[i] <= near + ROOT]
    return 2 * len([i for i in root if i in picked]) > len(root)


# ---- the inner point ----

def _axis(hierarchy, joint):
    """(a point, a direction) of the line of a joint's bone: the joint, along the bone that ends at it (from its parent)."""
    s2j = hierarchy["skinToJointMatrices"]
    parents = hierarchy["jointParentIndices"]

    def position(j):
        bind = M._inv_affine(M._matrix43(s2j[j]))
        return (bind[0][3], bind[1][3], bind[2][3])

    at = position(joint)
    parent = parents[joint]
    if parent != 0xFFFF and parent < len(s2j):
        from_parent = position(parent)
        d = (at[0] - from_parent[0], at[1] - from_parent[1], at[2] - from_parent[2])
        length = math.sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2])
        if length > 1e-6:
            return at, (d[0] / length, d[1] / length, d[2] / length)
    return at, (0.0, 1.0, 0.0)


def _main_joint(vertices, rows, smap):
    """The joint these vertices are weighted to the most (the lowest number among equals)."""
    weight = {}
    for i in vertices:
        for j, w in _skeleton_weights(rows, smap, i):
            weight[j] = weight.get(j, 0) + w
    return max(sorted(weight), key=lambda j: weight[j]) if weight else None


def inner_point(picked, positions, rows, smap, hierarchy, fallback):
    """The mean of the picked vertices moved onto the line of the bone they are mostly weighted to: well inside the model. A model without a skin
    takes `fallback`, the middle of its vertices."""
    if rows is None or hierarchy is None:
        return fallback
    joint = _main_joint(picked, rows, smap)
    if joint is None or joint >= len(hierarchy["skinToJointMatrices"]):
        return fallback
    at, d = _axis(hierarchy, joint)
    mean = _mean([positions[i] for i in picked])
    t = (mean[0] - at[0]) * d[0] + (mean[1] - at[1]) * d[1] + (mean[2] - at[2]) * d[2]
    return (at[0] + d[0] * t, at[1] + d[1] * t, at[2] + d[2] * t)


def _mean(points):
    x = y = z = 0.0
    for p in points:
        x += p[0]
        y += p[1]
        z += p[2]
    return (x / len(points), y / len(points), z / len(points))


# ---- the patch of one model ----

class Patch:
    def __init__(self, **kw):
        self.__dict__.update(kw)


def _face_normals(tris, wid, at):
    """{welded point: the area weighted normal of the triangles around it}, by the same winding every time."""
    out = {}
    for a, b, c in tris:
        pa, pb, pc = at[a], at[b], at[c]
        ux, uy, uz = pb[0] - pa[0], pb[1] - pa[1], pb[2] - pa[2]
        vx, vy, vz = pc[0] - pa[0], pc[1] - pa[1], pc[2] - pa[2]
        n = (uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx)
        for i in (a, b, c):
            s = out.setdefault(wid[i], [0.0, 0.0, 0.0])
            s[0] += n[0]
            s[1] += n[1]
            s[2] += n[2]
    return out


def _unit(v, fallback):
    length = math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])
    return (v[0] / length, v[1] / length, v[2] / length) if length > 1e-12 else fallback


def patch(m, region, hierarchy=None):
    """The patch of one model: a Patch, or a string saying why this model is left as it is."""
    groups = groups_of(m)
    smap = m.desc.get("skinningMap") or []
    found = []
    readable = [g for g in groups if g.mesh["vertexFormat"] == "PNTCT" and g.mesh["positionQuantization"] == "x21y21z21_unorm" and g.mesh["vertexStride"] == 24]
    if not readable:
        return "its vertices are in a format no patch can be made for"
    triangles = in_strips = 0
    for g in readable:
        mesh = g.mesh
        data = M.decode_group(m, dict(mesh, vertexCount=g.count))
        used = sorted({i for idx in g.lods.values() for i in idx})
        wid = _welded(data["positions"], used)
        tris = _triangles(g.lods.get(0, []))
        strips = _strips(tris, wid)
        loose = {p for points in strips for p in points}
        triangles += len(tris)
        in_strips += len([t for t in tris if wid[t[0]] in loose])
        rows = _skin_rows(m, g)
        picked = pick(region, data["positions"], used, rows, smap)
        if picked:
            found.append((g, data, rows, picked, used, wid, strips, loose))
    if not found:
        return "nothing of it is inside the region"
    plain = [f for f in found if not f[0].cloth]
    if not plain:
        return "its vertices inside the region move with cloth"
    # One part of the model is changed. Of a model made of strips (hair on a cap) it is the one whose strips reach into the region the most: what lies
    # under them stays. Of any other the one with the most vertices inside.
    hairy = 2 * in_strips > triangles
    loose_picked = {f[0].offset: len([i for i in f[3] if f[5][i] in f[7]]) for f in plain}
    stranded = [f for f in plain if loose_picked[f[0].offset]] if hairy else []
    chosen = max(stranded or plain, key=lambda f: (loose_picked[f[0].offset] if stranded else len(f[3]), -f[0].offset))
    g, data, rows, picked, used, wid, strips, loose = chosen
    other = sum(len([i for i in f[3] if not hairy or f[5][i] in f[7]]) for f in found if f is not chosen)

    positions = data["positions"]
    lod_tris = {li: _triangles(idx) for li, idx in g.lods.items()}
    at = {}
    for i in used:
        at.setdefault(wid[i], positions[i])
    # loose strips are taken whole or left; the rest of what is picked is skin, which gets the patch
    surface = [i for i in picked if wid[i] not in loose]
    members_of = {}
    for i in used:
        if wid[i] in loose:
            members_of.setdefault(wid[i], []).append(i)
    inside, gone, taken = set(picked), [], 0
    skull = _skull(picked, rows, smap, hierarchy)
    for points in strips:
        strip = [i for p in points for i in members_of[p]]
        n = len([i for i in strip if i in inside])
        if n and (2 * n >= len(strip) or skull is not None and _rooted(strip, positions, inside, skull)):
            gone += strip
            taken += 1
    if not surface and not gone:
        return "only ends of loose strips reach into the region: they stay as they are"
    hit = {wid[i] for i in surface}
    # the surface the fill runs on: LOD 0, plus what a coarser LOD alone draws of the region
    solve = list(lod_tris.get(0, []))
    seen = {i for tri in solve for i in tri}
    for li in sorted(lod_tris):
        if li:
            solve += [tri for tri in lod_tris[li] if any(wid[i] in hit and i not in seen for i in tri)]
    nb = _neighbours(solve, wid)
    # a part of the surface that is inside the region as a whole has nothing to curve on from: it is only folded away
    free, folded = set(), []
    for comp in _components(hit, {p: nb.get(p, set()) & hit for p in hit}):
        if any(y not in hit for p in comp for y in nb.get(p, ())):
            free.update(comp)
        else:
            folded.append(comp)
    solved = fill(at, nb, free) if free else {}
    new_at = {i: solved.get(wid[i], positions[i]) for i in used}

    patch_tris = {li: [tri for tri in tris if any(wid[i] in free for i in tri)] for li, tris in lod_tris.items()}
    verts = sorted({i for tris in patch_tris.values() for tri in tris for i in tri})
    local = {v: n for n, v in enumerate(verts)}

    # one inner point per connected patch, and per part that is only folded away
    union = {}

    def root(x):
        while union.setdefault(x, x) != x:
            union[x] = union[union[x]]
            x = union[x]
        return x

    for tris in patch_tris.values():
        for a, b, c in tris:
            union[root(wid[b])] = root(wid[a])
            union[root(wid[c])] = root(wid[a])
    for comp in folded:
        for p in comp:
            union[root(p)] = root(comp[0])
    members = {}
    for i in sorted(surface):
        members.setdefault(root(wid[i]), []).append(i)
    middle = _mean([positions[i] for i in used])
    sc, off = _scale(m), _offset(m)
    inner = {}
    for key in sorted(members):
        p = inner_point(members[key], positions, rows, smap, hierarchy, middle)
        inner[key] = M.unpack_pos21(*M.pack_pos21(p, sc, off), sc, off)  # as the game reads it back, so the deltas end up exactly

    # normals and tangents of the filled places; the orientation is the model's own
    normals = data["normals"]
    before, after = _face_normals(solve, wid, positions), _face_normals(solve, wid, new_at)
    agree = 0.0
    for i in used:
        n = before.get(wid[i])
        if n is not None:
            agree += n[0] * normals[i][0] + n[1] * normals[i][1] + n[2] * normals[i][2]
    side = 1.0 if agree >= 0 else -1.0
    fresh = {}
    for i in verts:
        if wid[i] in free:
            a = after.get(wid[i], [0.0, 0.0, 0.0])
            fresh[i] = _unit((side * a[0], side * a[1], side * a[2]), normals[i][:3])
    all_positions = [new_at.get(i, positions[i]) for i in range(g.count)]
    all_normals = [fresh.get(i, normals[i][:3]) for i in range(g.count)]
    tangents = G.compute_tangents(all_positions, all_normals, data["uvs"], [i for tri in lod_tris.get(0, []) for i in tri]) if fresh else None

    # the patch's vertices as a group holds them
    n = g.count
    base = m.desc["vertexData"]["start"] + g.offset
    raw = m.data[base:base + 24 * n]
    if len(raw) != 24 * n:
        return "its vertex data is cut short"
    vp, vn, vt, vc, vuv, skin, deltas = [bytearray() for _ in range(7)]
    skin_at = None
    if rows is not None:
        st = m.desc["skinningData"]["start"] + 8 * g.mesh["skinVertexOffset"]
        skin_at = m.data[st:st + 8 * n]
    for v in verts:
        folded_at = inner[root(wid[v])]
        vp += struct.pack("<II", *M.pack_pos21(folded_at, sc, off))
        if v in fresh:
            tx, ty, tz, _ = tangents[v]
            w = 1 if data["tangents"][v][3] >= 0 else -1
            vn += struct.pack("<I", M.pack_1010102(*fresh[v], 1))
            vt += struct.pack("<I", M.pack_1010102(tx, ty, tz, w))
        else:
            vn += raw[8 * n + 4 * v:8 * n + 4 * v + 4]
            vt += raw[12 * n + 4 * v:12 * n + 4 * v + 4]
        vc += raw[16 * n + 4 * v:16 * n + 4 * v + 4]
        vuv += raw[20 * n + 4 * v:20 * n + 4 * v + 4]
        skin += skin_at[8 * v:8 * v + 8] if skin_at is not None else bytes(8)
        q = new_at[v]
        deltas += struct.pack("<3e", q[0] - folded_at[0], q[1] - folded_at[1], q[2] - folded_at[2])
    # the strips that go are folded away to one point inside the head
    targets = {v: inner[root(wid[v])] for v in surface}
    if gone:
        away = inner_point(sorted(i for i in gone if i in inside), positions, rows, smap, hierarchy, middle)
        targets.update({v: away for v in gone})
    moved = []
    for v in sorted(targets):
        to, q = targets[v], positions[v]
        moved.append(_MOVED.pack(v, to[0] - q[0], to[1] - q[1], to[2] - q[2], 0))
    lods = []
    for li in range(len(m.desc["lods"])):
        idx = [local[i] for tri in patch_tris.get(li, []) for i in tri]
        lods.append(struct.pack(f"<I{len(idx)}H", len(idx), *idx))
    return Patch(group=g.offset, vertices=len(verts), stream=bytes(vp + vn + vt + vc + vuv), skin=bytes(skin), deltas=bytes(deltas),
                 moved=moved, lods=lods, picked=len(picked), strips=taken, other=other, folded=_folded(patch_tris.get(0, []), new_at, fresh, normals, side),
                 triangles=[len(patch_tris.get(li, [])) for li in range(len(m.desc["lods"]))])


def _scale(m):
    s = m.desc["positionScale"]
    return (s["x"], s["y"], s["z"])


def _offset(m):
    s = m.desc["positionOffset"]
    return (s["x"], s["y"], s["z"])


def _folded(tris, at, fresh, normals, side):
    """How many triangles of the patch point the other way than their corners' normals: a fill that turns over on itself."""
    out = 0
    for a, b, c in tris:
        pa, pb, pc = at[a], at[b], at[c]
        ux, uy, uz = pb[0] - pa[0], pb[1] - pa[1], pb[2] - pa[2]
        vx, vy, vz = pc[0] - pa[0], pc[1] - pa[1], pc[2] - pa[2]
        face = (side * (uy * vz - uz * vy), side * (uz * vx - ux * vz), side * (ux * vy - uy * vx))
        total = [0.0, 0.0, 0.0]
        for i in (a, b, c):
            n = fresh.get(i, normals[i])
            total[0] += n[0]
            total[1] += n[1]
            total[2] += n[2]
        if face[0] * total[0] + face[1] * total[1] + face[2] * total[2] < 0:
            out += 1
    return out


# ---- the file ----

def base_hash(m):
    h = m.desc["renderData"]["hash"]
    return struct.pack("<4I", h["size"], h["hash0"], h["hash1"], h["hash2"])


def encode(model_guid, shape, m, p):
    """The region file of one model."""
    from kfc.util import guid_bytes
    out = bytearray(_HEAD.pack(MAGIC, VERSION, len(p.lods), guid_bytes(model_guid), shape, base_hash(m)))
    out += _COUNTS.pack(p.group, p.vertices, len(p.moved))
    out += p.stream + p.skin + p.deltas
    out += b"".join(p.moved)
    out += b"".join(p.lods)
    return bytes(out)


def decode(data):
    """A region file as a dict (for tests and for whoever wants to look): the streams as bytes, moved as [(vertex, (dx, dy, dz))], lods as index lists."""
    from kfc.util import guid_text
    magic, version, lods, model, shape, base = _HEAD.unpack_from(data, 0)
    if magic != MAGIC or version != VERSION:
        raise RegionError("not a region file of version 1")
    o = _HEAD.size
    group, pv, moved_n = _COUNTS.unpack_from(data, o)
    o += _COUNTS.size
    stream, o = data[o:o + 24 * pv], o + 24 * pv
    skin, o = data[o:o + 8 * pv], o + 8 * pv
    deltas, o = data[o:o + 6 * pv], o + 6 * pv
    moved = []
    for _ in range(moved_n):
        v, dx, dy, dz, _pad = _MOVED.unpack_from(data, o)
        moved.append((v, (dx, dy, dz)))
        o += _MOVED.size
    indices = []
    for _ in range(lods):
        (n,) = struct.unpack_from("<I", data, o)
        indices.append(list(struct.unpack_from(f"<{n}H", data, o + 4)))
        o += 4 + 2 * n
    if o != len(data):
        raise RegionError(f"{len(data) - o} bytes after the last LOD's indices")
    return {"model": guid_text(model), "shape": shape, "base_hash": base, "group": group, "patch_vertices": pv, "stream": stream, "skin": skin,
            "deltas": deltas, "moved": moved, "lods": indices}


# ---- one region, every model of its slot ----

def cook(k, t, region, shared=None, say=None):
    """(files {name: bytes}, report) of a region: a region file for every model of its slot that it hits. A region that hits none is an error that
    says so. say: takes a line of progress for each model (the launcher stops a tool that says nothing for a while)."""
    from kfc.util import guid_text
    where = f"region {region.name!r}"
    models = slot_models(k, t, shared).get(region.slot, [])
    if not models:
        raise RegionError(f"{where}: this game has no {region.slot} model")
    shape = region.shape_id()
    text = guid_text(shape)
    files, made, left = {}, [], []
    hierarchies = {}
    warnings = []
    if region.mesh is not None and region.mesh.open_edges:
        warnings.append(f"{where}: {region.mesh_path} is not a closed mesh ({region.mesh.open_edges} open edges): what is inside is judged by a ray along +x")
    for n, (guid, names) in enumerate(models):
        if say:
            say(f"modelcook: region {region.name}: model {n + 1} of {len(models)}")
        m = M.load_render_model(k, t, guid)
        h = m.desc.get("hierarchy")
        if h and str(h) != ZERO_GUID and h not in hierarchies:
            hierarchies[h] = M.load_hierarchy(k, t, h)
        p = patch(m, region, hierarchies.get(h))
        if isinstance(p, str):
            left.append({"model": m.guid, "items": names, "why": p})
            continue
        data = encode(m.guid, shape, m, p)
        files[f"{m.guid}.{text}.region"] = data
        made.append({"model": m.guid, "items": names, "vertices": p.picked, "strips": p.strips, "patchVertices": p.vertices, "moved": len(p.moved),
                     "triangles": p.triangles, "folded": p.folded, "bytes": len(data)})
        if p.other:
            warnings.append(f"{where}: {names[0] if names else m.guid} has {p.other} vertex(es) of the region in another part of its own (another "
                            "material): one region hides one part, so those stay")
    if not files:
        why = sorted({x["why"] for x in left})
        hint = " (volumes and model are in the rest pose of `kiln skeleton player`: metres, y up, +z forward)" if why == ["nothing of it is inside the region"] else ""
        raise RegionError(f"{where}: it hides nothing on any of the {len(models)} {region.slot} models of this game: {', '.join(why)}{hint}")
    over = [x for x in made if x["folded"]]
    if over:
        warnings.append(f"{where}: on {len(over)} of {len(made)} {region.slot} models the patch turns over on itself ({sum(x['folded'] for x in over)} triangles): "
                        "look at it in the game")
    report = {"op": "region", "name": region.name, "of": region.slot, "guid": text, "text": region.shape_text(), "models": made, "left": left,
              "warnings": warnings, "ok": True, "checks": {}}
    return files, report
