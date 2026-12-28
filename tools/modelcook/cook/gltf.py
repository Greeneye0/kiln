# SPDX-License-Identifier: MIT
"""Minimal glTF 2.0 reader (stdlib only): .gltf (embedded data URIs or external .bin) and .glb.

Returns the triangles of every mesh primitive reachable from the default scene, with node transforms applied:
positions, normals, tangents, uv0, colour0, indices and morph targets' position deltas. A primitive of a skinned node keeps
its mesh-space attributes, as glTF ignores that node's transform, and adds its influences; cook/skin.py binds it to a
skeleton. A mesh node named reference_* is left out: it is a body to model around, as `kiln skeleton player` writes.
"""
import base64
import json
import marshal
import math
import os
import struct
from pathlib import Path

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+

COMP = {5120: ("b", 1), 5121: ("B", 1), 5122: ("h", 2), 5123: ("H", 2), 5125: ("I", 4), 5126: ("f", 4)}
NCOMP = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT4": 16}
NORM_DIV = {5120: 127.0, 5121: 255.0, 5122: 32767.0, 5123: 65535.0}
REFERENCE = "reference_"


class GltfError(Exception):
    pass


def _load(path, *, sources=None):
    path = Path(path)
    raw = path.read_bytes()
    bins = []
    if raw[:4] == b"glTF":
        _, _, length = struct.unpack_from("<III", raw, 0)
        o = 12
        doc = None
        while o < length:
            clen, ctype = struct.unpack_from("<II", raw, o)
            chunk = raw[o + 8:o + 8 + clen]
            if ctype == 0x4E4F534A:
                doc = json.loads(chunk.decode())
            elif ctype == 0x004E4942:
                bins.append(chunk)
            o += 8 + clen
        if doc is None:
            raise GltfError("glb without JSON chunk")
    else:
        doc = json.loads(raw.decode())
    buffers = []
    for i, b in enumerate(doc.get("buffers", [])):
        uri = b.get("uri")
        if uri is None:
            buffers.append(bins[0] if bins else b"")
        elif uri.startswith("data:"):
            buffers.append(base64.b64decode(uri.split(",", 1)[1]))
        else:
            external = path.parent / uri
            buffers.append(external.read_bytes())
            if sources is not None:
                sources.add(external)
    return doc, buffers


def external_buffers(base, name):
    """The files beside a glTF that its buffers are in, named from `base` as the glTF is (a change in one means a new cook). None for a glTF that does
    not read, and not one that is not there: a server's cook skips a model without opening its buffers."""
    try:
        with open(Path(base) / name, "rb") as f:
            head = f.read(20)
            if head[:4] == b"glTF":
                if len(head) < 20:
                    return []
                # As with slicing the original file, never allocate past EOF on a bad length.
                length, = struct.unpack_from("<I", head, 12)
                raw = f.read(min(length, max(0, os.fstat(f.fileno()).st_size - len(head))))
            else:
                raw = head + f.read()
        uris = [b.get("uri") for b in json.loads(raw).get("buffers", [])]
        beside = [(Path(name).parent / u).as_posix() for u in uris if u and not u.startswith("data:")]
        return [f for f in beside if (Path(base) / f).is_file()]
    except (OSError, ValueError, TypeError, AttributeError, struct.error):
        return []


def _elements(doc, buffers, view, offset, comp, n, count, norm):
    fmt, size = COMP[comp]
    bv = doc["bufferViews"][view]
    data = buffers[bv["buffer"]]
    base = bv.get("byteOffset", 0) + offset
    stride = bv.get("byteStride") or size * n
    element = struct.Struct("<" + fmt * n)
    if stride == element.size and base >= 0 and base + count * stride <= len(data):  # packed: one pass over the run
        out = list(element.iter_unpack(memoryview(data)[base:base + count * stride]))
    else:  # interleaved, or a view that ends early (which fails as reading element by element does)
        out = [element.unpack_from(data, base + i * stride) for i in range(count)]
    if norm and comp in NORM_DIV:
        top = NORM_DIV[comp]
        out = [tuple(max(v / top, -1.0) for v in vals) for vals in out]
    return out


def _accessor(doc, buffers, idx):
    a = doc["accessors"][idx]
    n = NCOMP[a["type"]]
    count = a["count"]
    norm = a.get("normalized", False)
    if "bufferView" in a:
        out = _elements(doc, buffers, a["bufferView"], a.get("byteOffset", 0), a["componentType"], n, count, norm)
    else:
        out = [tuple([0] * n) for _ in range(count)]
    if "sparse" in a:  # Blender writes shape keys this way
        sp = a["sparse"]
        idxs = _elements(doc, buffers, sp["indices"]["bufferView"], sp["indices"].get("byteOffset", 0), sp["indices"]["componentType"], 1, sp["count"], False)
        vals = _elements(doc, buffers, sp["values"]["bufferView"], sp["values"].get("byteOffset", 0), a["componentType"], n, sp["count"], norm)
        for i, v in zip(idxs, vals):
            out[i[0]] = v
    return out


def _mat_mul(a, b):
    b0, b1, b2, b3 = b
    b00, b01, b02, b03 = b0
    b10, b11, b12, b13 = b1
    b20, b21, b22, b23 = b2
    b30, b31, b32, b33 = b3
    return [
        [
            sum((r[0] * b00, r[1] * b10, r[2] * b20, r[3] * b30)),
            sum((r[0] * b01, r[1] * b11, r[2] * b21, r[3] * b31)),
            sum((r[0] * b02, r[1] * b12, r[2] * b22, r[3] * b32)),
            sum((r[0] * b03, r[1] * b13, r[2] * b23, r[3] * b33)),
        ]
        for r in a
    ]


def _node_matrix(node):
    if "matrix" in node:
        m = node["matrix"]  # column-major
        return [[m[c * 4 + r] for c in range(4)] for r in range(4)]
    t = node.get("translation", [0, 0, 0])
    q = node.get("rotation", [0, 0, 0, 1])
    s = node.get("scale", [1, 1, 1])
    x, y, z, w = q
    r = [[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
         [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
         [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]]
    return [[r[i][0] * s[0], r[i][1] * s[1], r[i][2] * s[2], t[i]] for i in range(3)] + [[0, 0, 0, 1]]


def _xf_point(m, p):
    a, b, c = m[0], m[1], m[2]
    x, y, z = p[0], p[1], p[2]
    return (a[0] * x + a[1] * y + a[2] * z + a[3], b[0] * x + b[1] * y + b[2] * z + b[3], c[0] * x + c[1] * y + c[2] * z + c[3])


def _xf_dir(m, d):
    a, b, c = m[0], m[1], m[2]
    x, y, z = d[0], d[1], d[2]
    return (a[0] * x + a[1] * y + a[2] * z, b[0] * x + b[1] * y + b[2] * z, c[0] * x + c[1] * y + c[2] * z)


def _normal_matrix(m):
    r0, r1, r2 = m[0], m[1], m[2]
    a00, a01, a02 = r0[0], r0[1], r0[2]
    a10, a11, a12 = r1[0], r1[1], r1[2]
    a20, a21, a22 = r2[0], r2[1], r2[2]
    c00 = a11 * a22 - a12 * a21
    c02 = a10 * a21 - a11 * a20
    det = a00 * c00 - a01 * (a10 * a22 - a12 * a20) + a02 * c02
    if abs(det) < 1e-20:
        raise GltfError("degenerate node transform")
    # transpose of the inverse
    return [
        [c00 / det, (a12 * a20 - a10 * a22) / det, c02 / det, 0],
        [(a21 * a02 - a22 * a01) / det, (a22 * a00 - a20 * a02) / det, (a20 * a01 - a21 * a00) / det, 0],
        [(a01 * a12 - a02 * a11) / det, (a02 * a10 - a00 * a12) / det, (a00 * a11 - a01 * a10) / det, 0],
        [0, 0, 0, 1],
    ], det


def _norm(v):
    if len(v) < 3:
        ln = math.sqrt(sum(c * c for c in v)) or 1.0
        return tuple(c / ln for c in v)
    x, y, z = v[0], v[1], v[2]
    ln = math.sqrt(sum((x * x, y * y, z * z))) or 1.0  # sum(), not x*x + y*y + z*z: the same rounding as ever
    return (x / ln, y / ln, z / ln)


def transform_attributes(m, positions, normals=None, tangents=None):
    """Positions, normals and tangents through a node-style matrix (rows). -> (positions, normals, tangents, determinant)."""
    nm, det = _normal_matrix(m)
    pos = [_xf_point(m, v) for v in positions]
    nrm = [_norm(_xf_dir(nm, v)) for v in normals] if normals else None
    tan = [_norm(_xf_dir(m, v)) + (v[3] if det > 0 else -v[3],) for v in tangents] if tangents else None
    return pos, nrm, tan, det


def _influences(doc, buffers, at, nv):
    """Per vertex: [(joint slot of the skin, weight)] over every JOINTS_n / WEIGHTS_n set, weights above 0 only."""
    out = [[] for _ in range(nv)]
    k = 0
    while f"JOINTS_{k}" in at:
        if f"WEIGHTS_{k}" not in at:
            raise GltfError(f"JOINTS_{k} without WEIGHTS_{k}")
        for o, js, ws in zip(out, _accessor(doc, buffers, at[f"JOINTS_{k}"]), _accessor(doc, buffers, at[f"WEIGHTS_{k}"])):
            for j, w in zip(js, ws):
                if w > 0:
                    o.append((int(j), float(w)))
        k += 1
    if not k:
        raise GltfError("a skinned primitive has no JOINTS_0")
    return out


def morph_accessors(mesh, prim):
    """Yield each target's name and accessor in file order, even for repeated names. The names are `extras.targetNames` of the mesh or the primitive, as Blender and other tools write them; a target with no position delta
    changes nothing this format can hold. Deltas of normals and tangents are dropped: the game moves positions only."""
    targets = prim.get("targets")
    if not targets:
        return
    names = (prim.get("extras") or {}).get("targetNames") or (mesh.get("extras") or {}).get("targetNames") or []
    for i, t in enumerate(targets):
        if "POSITION" not in t:
            continue
        name = names[i] if i < len(names) else f"target{i}"
        yield name, t["POSITION"]


def _morphs(doc, buffers, mesh, prim):
    """{target's name: [position delta per vertex]} (morph_accessors)."""
    return {name: [tuple(float(c) for c in v) for v in _accessor(doc, buffers, a)] for name, a in morph_accessors(mesh, prim)}


def node_parents(nodes):
    """Every node's parent, None for one at the top."""
    parent = [None] * len(nodes)
    for i, n in enumerate(nodes):
        for c in n.get("children", []):
            parent[c] = i
    return parent


def world_matrices(nodes):
    """Every node's rest transform from the scene root (rows)."""
    parent = node_parents(nodes)
    out = [None] * len(nodes)

    def world(i):
        chain = []
        while i is not None and out[i] is None:
            if len(chain) >= len(nodes):
                raise GltfError("cycle in the node parents")
            chain.append(i)
            i = parent[i]
        m = out[i] if i is not None else None
        for j in reversed(chain):
            local = _node_matrix(nodes[j])
            m = local if m is None else _mat_mul(m, local)
            out[j] = m

    for i in range(len(nodes)):
        world(i)
    return out


def kept(memo, key, work):
    """work()'s value, kept in `memo` for files that ask with an equal key: the levels of a model and the models of a bone set have one skeleton. The key's
    bytes tell 0.0 from -0.0 and 1 from 1.0. Only the last few are kept."""
    if memo is None:
        return work()
    key = marshal.dumps(key, 2)
    if key not in memo:
        if len(memo) >= 8:
            del memo[next(iter(memo))]
        memo[key] = work()
    return memo[key]


def _skins(doc, buffers):
    out = []
    for i, sk in enumerate(doc.get("skins", [])):
        ibm = None
        if "inverseBindMatrices" in sk:
            idx = sk["inverseBindMatrices"]
            count = doc["accessors"][idx]["count"]
            if count != len(sk["joints"]):
                raise GltfError(f"skin {i}: {count} inverse bind matrices for {len(sk['joints'])} joints")
            ibm = [[[m[c * 4 + r] for c in range(4)] for r in range(4)] for m in _accessor(doc, buffers, idx)]
        out.append({"name": sk.get("name") or f"skin{i}", "joints": list(sk["joints"]), "ibm": ibm})
    return out


def read(path, *, sources=None, layouts=None, worlds=None, check_vertices=None):
    """-> {"primitives": [{"material": index|None, "material_name", "positions", "normals"|None, "tangents"|None,
    "uvs"|None, "colors"|None, "indices", "ancestors", "morphs", "mesh", "primitive", "node"}], "materials": [names], "skins", "node_names", "node_extras", "node_parents", "world"}
    in glTF space (right-handed, y up, metres). `ancestors` lists the nodes above the primitive's node, nearest first. "mesh" and "primitive" are the
    file's own indices (a mesh used by two nodes gives two primitives with the same pair, "node" tells them apart). The vertices stay as the file
    has them, one per POSITION element in its order, which is what physics.json's particleIds count.
    A primitive of a skinned node has "skin" (index into "skins") and "influences", and its attributes (morphs too) stay in mesh space.
    With layouts, collect the accessor descriptions and transforms instead of expanding the vertex buffers. The compiled model maker
    reads those buffers directly. worlds: a dict in which the calls of one cook keep the world matrices of equal nodes.
    check_vertices: the destination format's count check, before a sparse accessor expands to the full vertex list."""
    doc, buffers = _load(path, sources=sources)
    scene = doc.get("scenes", [{}])[doc.get("scene", 0)] if doc.get("scenes") else {"nodes": list(range(len(doc.get("nodes", []))))}
    prims = []
    placed = layouts is None or any("mesh" in n and n.get("skin") is None for n in doc.get("nodes", []))  # a skinned mesh stands where its skin says

    def visit(ni, parent, above):
        node = doc["nodes"][ni]
        m = _mat_mul(parent, _node_matrix(node)) if placed else None
        if "mesh" in node and not str(node.get("name", "")).startswith(REFERENCE):
            skin = node.get("skin")
            mesh = doc["meshes"][node["mesh"]]
            for pi, p in enumerate(mesh["primitives"]):
                if p.get("mode", 4) != 4:
                    raise GltfError("only triangle lists are supported")
                at = p["attributes"]
                if layouts is not None:
                    mi = p.get("material")
                    mname = doc["materials"][mi].get("name", f"material{mi}") if mi is not None and doc.get("materials") else None
                    prims.append({"material": mi, "material_name": mname, "ancestors": above})
                    layouts.append((doc, buffers, mesh, p, m, skin))
                    continue
                if check_vertices is not None:
                    check_vertices(doc["accessors"][at["POSITION"]]["count"])
                raw_pos = _accessor(doc, buffers, at["POSITION"])
                raw_nrm = _accessor(doc, buffers, at["NORMAL"]) if "NORMAL" in at else None
                raw_tan = _accessor(doc, buffers, at["TANGENT"]) if "TANGENT" in at else None
                if skin is None:
                    pos, nrm, tan, det = transform_attributes(m, raw_pos, raw_nrm, raw_tan)
                else:  # bound later: the file's skin decides the bind pose, not the node
                    pos, nrm, tan, det = [tuple(v) for v in raw_pos], raw_nrm and [tuple(v) for v in raw_nrm], raw_tan and [tuple(v) for v in raw_tan], 1.0
                uv = [v[:2] for v in _accessor(doc, buffers, at["TEXCOORD_0"])] if "TEXCOORD_0" in at else None
                col = None
                if "COLOR_0" in at:
                    col = [tuple(v) + (1.0,) * (4 - len(v)) for v in _accessor(doc, buffers, at["COLOR_0"])]
                if "indices" in p:
                    idx = [v[0] for v in _accessor(doc, buffers, p["indices"])]
                else:
                    idx = list(range(len(pos)))
                if det < 0:  # mirrored node: keep the triangles facing outwards
                    for t in range(0, len(idx) - 2, 3):
                        idx[t + 1], idx[t + 2] = idx[t + 2], idx[t + 1]
                mi = p.get("material")
                mname = doc["materials"][mi].get("name", f"material{mi}") if mi is not None and doc.get("materials") else None
                morphs = _morphs(doc, buffers, mesh, p)
                if skin is None:
                    morphs = {k: [_xf_dir(m, v) for v in deltas] for k, deltas in morphs.items()}
                prim = {"material": mi, "material_name": mname, "positions": pos, "normals": nrm,
                        "tangents": tan, "uvs": uv, "colors": col, "indices": idx, "ancestors": above, "morphs": morphs,
                        "mesh": node["mesh"], "primitive": pi, "node": ni}
                # _morphs keeps position deltas only. A normal or tangent target still makes this a morphing primitive.
                if p.get("targets"):
                    prim["has_morph_targets"] = True
                if skin is not None:
                    prim["skin"] = skin
                    prim["influences"] = _influences(doc, buffers, at, len(pos))
                prims.append(prim)
        for c in node.get("children", []):
            visit(c, m, [ni] + above)

    ident = [[1, 0, 0, 0], [0, 1, 0, 0], [0, 0, 1, 0], [0, 0, 0, 1]]
    for ni in scene.get("nodes", []):
        visit(ni, ident, [])
    del visit  # Break the recursive closure's reference to the source buffers between models.
    if not prims:
        raise GltfError("no mesh primitives in the default scene")
    nodes = doc.get("nodes", [])
    # Missing fields select glTF defaults. An explicit null must still go through the reader.
    fields = ("children", "matrix", "translation", "rotation", "scale")
    key = [{k: n[k] for k in fields if k in n} for n in nodes] if worlds is not None else None
    world = kept(worlds, key, lambda: world_matrices(nodes))
    return {"primitives": prims, "materials": [m.get("name", "") for m in doc.get("materials", [])], "skins": _skins(doc, buffers),
            "node_names": [n.get("name") or f"node{i}" for i, n in enumerate(nodes)], "node_extras": [n.get("extras") or {} for n in nodes],
            "node_parents": node_parents(nodes), "world": world, "file": Path(path).name}
