# SPDX-License-Identifier: MIT
"""Offline validation of a cooked RenderModel: decode with tools/kfc and compare with the input and a vanilla model."""
import hashlib
import math
import struct
import sys

from kfc import mesh as kmesh
from kfc.archive import ResourceKey
from kfc.blob import Decoder
from kfc.blobwrite import Encoder
from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+

from . import chains as CH, rendermodel as RM, skin as S


# optional data a cooked model may not carry, where its vanilla base does: a model with physics carries cloth (and its collider), read by _check_cloth
LEFT_EMPTY = ("cloth.", "chain.", "collider.", "sdf.", "skinnedTree.", "blendShapes.", "sleeves.", "foliageAnimationShaderData.")


def _keys(v, prefix=""):
    """Set of dotted field paths (lists collapsed) to compare structure, not values."""
    out = set()
    if isinstance(v, dict):
        for k, x in v.items():
            out.add(prefix + k)
            out |= _keys(x, prefix + k + ".")
    elif isinstance(v, list) and v:
        out |= _keys(v[0], prefix + "[].")
    return out


def _check_skin(d, blob, target, checks, problems, report, palette=None, groups_decoded=None, packed=None):
    """The skin stream read back: the format's rules, and the bind pose the game would draw. A model with bone chains has its swinging joints'
    reserved slots after the sorted ones (skinningMap 0 there, cook/chains.py); palette: the skeleton joint of every slot, when the cook knows it."""
    groups = {}
    for ms in d["meshes"]:
        groups.setdefault(ms["vertexDataByteOffset"], ms)
    total = sum(ms["vertexCount"] for ms in groups.values())
    sd = d["skinningData"]
    checks["skin_stream_covers_every_vertex"] = sd["count"] == 8 * total
    offs = True
    n = 0
    for off in sorted(groups):
        offs = offs and groups[off]["skinVertexOffset"] == n
        n += groups[off]["vertexCount"]
    checks["skin_offsets_cumulative"] = offs
    smap = d["skinningMap"]
    nphys = len(CH.u8_list(d["chain"]["joints"])) if d["chain"] else 0
    ordinary = smap[:len(smap) - nphys]
    anchors = set(CH.u8_list(d["chain"]["anchorHierarchyJoints"])) if d["chain"] else set()
    checks["joint_map_consistent"] = (len(smap) == d["jointCount"] and bool(ordinary) and ordinary == sorted(set(ordinary)) and ordinary[-1] < d["hierarchyJointCount"]
                                      and all(x == 0 for x in smap[len(ordinary):]))
    pal = palette or smap
    stream = blob[sd["start"]:sd["start"] + sd["count"]]
    sums = descending = indexed = True
    used = set()
    empty_clean = True
    n_map = len(smap)
    if len(stream) % 8 == 0:
        for word in set(struct.unpack(f"<{len(stream) // 8}Q", stream)):  # equal vertices say the same about these rules
            w0, w1, w2, w3 = (word >> 32) & 0xFF, (word >> 40) & 0xFF, (word >> 48) & 0xFF, word >> 56
            if w0 + w1 + w2 + w3 != S.WEIGHT_SUM:
                sums = False
            if not (w0 >= w1 >= w2 >= w3):
                descending = False
            for i, x in ((word & 0xFF, w0), ((word >> 8) & 0xFF, w1), ((word >> 16) & 0xFF, w2), ((word >> 24) & 0xFF, w3)):
                if x:
                    if i >= n_map:
                        indexed = False
                    used.add(i)
                elif i != 0:
                    empty_clean = False
    else:
        for row in set(stream[v:v + 8] for v in range(0, len(stream), 8)):  # equal vertices say the same about these rules
            idx, w = row[:4], row[4:8]
            sums = sums and sum(w) == S.WEIGHT_SUM
            descending = descending and w[0] >= w[1] >= w[2] >= w[3]
            for i, x in zip(idx, w):
                if x:
                    indexed = indexed and i < n_map
                    used.add(i)
                else:
                    empty_clean = empty_clean and i == 0
    checks["weights_sum_255"] = sums
    checks["weights_descending"] = descending
    checks["joint_indices_in_map"] = indexed
    checks["unused_slots_zero"] = empty_clean
    checks["every_map_entry_carries_weight"] = {i for i, j in enumerate(ordinary) if j not in anchors} <= used  # an anchor and a swinging joint may carry none
    report["skin"] = {"joints": len(smap), "skeleton_joints": d["hierarchyJointCount"], "skeleton": d["hierarchy"], "vertices": total, "stream_bytes": sd["count"],
                      "globalScale": d["globalScale"]}
    if target is None:
        return
    checks["skeleton_matches"] = target.guid == d["hierarchy"] and target.joint_count == d["hierarchyJointCount"]
    if packed is not None:
        report["skin"]["heaviest_joint_distance_m"] = packed.distances(d["meshes"])
        return
    # Drawn at the skeleton's bind pose every joint's pose x inverse bind is the identity, so what the shader computes is the stored vertex. How far a vertex is from the joint that
    # moves it most tells a good binding from a scrambled one (docs/re/models.md 5). It is for reading: props and hair of the game's own have every vertex far from their one joint.
    m = kmesh.RenderModel(guid="cooked", desc=d, data=blob, groups=groups_decoded)
    influences = S.decode_stream(stream)
    dist = []
    for off in sorted(groups):
        ms = groups[off]
        g = kmesh.decode_group(m, ms)
        for i, q in enumerate(g["positions"]):
            j = pal[influences[ms["skinVertexOffset"] + i][0][0]]
            b = target.bind[j]
            dist.append(math.dist(q, (b[0][3], b[1][3], b[2][3])))
    dist.sort()
    report["skin"]["heaviest_joint_distance_m"] = {"median": dist[len(dist) // 2], "p95": dist[int(len(dist) * 0.95)], "max": dist[-1]}


def _check_morphs(d, blob, checks, report):
    """The blend shape data read back, as the vertex shader reads it: per group, shapes in order, 6 bytes per vertex."""
    names = [b["id"] for b in d["blendShapes"]]
    groups = {}
    for ms in d["meshes"]:
        groups.setdefault(ms["vertexDataByteOffset"], ms)
    bd = d["blendShapeData"]
    size = sum(ms["vertexCount"] * 6 * len(names) for ms in groups.values())
    checks["blend_range_covers_every_group"] = bd["count"] == size
    at = 0
    offsets = True
    for off in sorted(groups):
        offsets = offsets and groups[off]["blendShapeByteOffset"] == at
        at += groups[off]["vertexCount"] * 6 * len(names)
    checks["blend_offsets_cumulative"] = offsets
    checks["blend_mask_lists_every_shape"] = d["blendShapeMask"] == (1 << len(names)) - 1
    checks["blend_shapes_are_the_games"] = all(n in kmesh.BLEND_SHAPE_NAMES for n in names)
    checks["blend_follows_the_skin_stream"] = bd["start"] == d["skinningData"]["start"] + d["skinningData"]["count"] and d["indexData"]["start"] == (bd["start"] + bd["count"] + 3) & ~3
    report["morphs"] = {"shapes": [kmesh.BLEND_SHAPE_NAMES.get(n, n) for n in names], "bytes": bd["count"]}
    if d["skinningData"]["count"] == 0:
        checks["blend_needs_a_skin"] = False


def _check_cloth(d, checks, problems, report):
    """The cloth read back: the relations every one of the game's 320 cloth meshes keeps (docs/re/models.md section 9), its selectors and its colliders."""
    cl = d["cloth"]
    meshes = cl["meshes"]
    n = len(meshes)
    sel = [ms["clothMeshIndex"] for ms in d["meshes"]]
    checks["cloth_selectors_one_based"] = 1 <= n <= 255 and sorted(x for x in sel if x) == list(range(1, n + 1))
    relations = True
    lod0 = d["lods"][0]
    for ms in d["meshes"][lod0["meshOffset"]:lod0["meshOffset"] + lod0["meshCount"]]:
        if ms["clothMeshIndex"]:
            relations = relations and ms["vertexCount"] == len(meshes[ms["clothMeshIndex"] - 1]["data"]["renderPositions"])
    for i, m in enumerate(meshes):
        q, f = m["data"], m["data"]["fabric"]
        np_ = f["numParticles"]
        nr = len(q["renderPositions"])
        tri = [x for t in q["simulationTriangles"] for x in (t["x"], t["y"], t["z"])]
        ok = (len(q["simulationPositions"]) == np_ and len(q["simulationInvMasses"]) == np_ and len(q["simulationVertexWeights"]) == np_
              and len(q["simulationSkinningData"]) in (0, np_) and len(q["simulationStiffnesses"]) in (0, np_)
              and len(q["simulationBlendshapeDeltas"]) == 3 * np_ * len(d["blendShapes"])
              and len(q["renderUvs"]) == nr and len(q["renderSimulationVertexIndices"]) == nr and all(x < np_ for x in q["renderSimulationVertexIndices"])
              and all(t[k] < nr for t in q["renderTriangles"] for k in "xyz")
              and len(f["indices"]) == 2 * len(f["restValues"]) and bool(f["sets"]) and f["sets"][-1] == len(f["restValues"]) and f["sets"] == sorted(f["sets"])
              and f["phaseIndices"] == list(range(len(f["sets"]))) and len(f["anchors"]) == np_ and len(f["tetherLengths"]) == np_
              and all(x < np_ for x in f["indices"] + f["anchors"] + f["triangles"]) and tri == f["triangles"]
              and q["skinnedVertexIndices"] == [v for v, x in enumerate(q["simulationInvMasses"]) if x == 0]
              and all(j < d["hierarchyJointCount"] for s in q["simulationSkinningData"] for j, w in zip(s["jointIndices"], s["jointWeights"]) if w))
        if not ok:
            problems.append(f"cloth mesh {i}: its arrays do not agree")
        relations = relations and ok
    checks["cloth_arrays_agree"] = relations
    checks["cloth_totals"] = (cl["totalSimulationTriangleCount"] == sum(len(m["data"]["simulationTriangles"]) for m in meshes)
                              and cl["totalRenderVertexCount"] == sum(len(m["data"]["renderPositions"]) for m in meshes))
    co = d["collider"]
    checks["cloth_colliders_agree"] = all(
        all(x < len(co["spheres"]) for x in inst["sphereIndices"]) and all(x < len(co["capsules"]) for x in inst["capsuleIndices"]) for inst in co["instances"]) and (
        not co["instances"] or len(co["instances"]) == n)
    checks["no_sleeves"] = not d["sleeves"]
    report["cloth"] = {"meshes": n, "particles": [m["data"]["fabric"]["numParticles"] for m in meshes], "spheres": len(co["spheres"]),
                       "capsules": len(co["capsules"]), "skinned": cl["hasSkinning"]}


def _check_chains(d, checks, problems, report):
    """The bone chains read back (docs/re/models.md section 9): the lists the game's setup reads agree, every swinging joint has a reserved slot, and the packed
    rest shape is the stored matrices' canonical frame within one code step."""
    c = d["chain"]
    smap = d["skinningMap"]
    n = len(c["chains2"])
    joints = CH.u8_list(c["joints"])
    anchors = CH.u8_list(c["anchorHierarchyJoints"])
    nphys = len(joints)
    first_phys = len(smap) - nphys
    ok = (n >= 1 and not c["chains"] and not c["configs"] and not c["constraintJoints"] and not c["constraints"] and not c["restPosition"] and not c["anchorRestPosition"]
          and len(anchors) == n and len(c["anchorDefaultPose"]) == n
          and len(c["modelMatrices"]) == nphys and len(c["skinToJointMatrix"]) == nphys
          and sorted(joints) == list(range(first_phys, len(smap))) and first_phys >= 1 and all(smap[j] == 0 for j in joints))
    at, worst = 0, 0.0
    for i, ch in enumerate(c["chains2"]):
        cfg = ch["config"]
        ok = ok and ch["jointBeginIndex"] == at and ch["jointEndIndex"] - ch["jointBeginIndex"] == cfg["count"] and 2 <= cfg["count"] <= 8 \
            and len(cfg["restPosition"]) == cfg["count"] - 1 and cfg["extentRestPosition"] >= 1 and cfg["extentMaxAllowedDist"] >= 1 \
            and ch["colliderIndex"] < len(c["chainColliders"]) and anchors[i] < d["hierarchyJointCount"]
        at = ch["jointEndIndex"]
        try:
            got, want = CH.decoded_rest(c, i)
        except CH.ChainError:
            ok = False
            continue
        step = cfg["extentRestPosition"] / CH.DIVISOR
        worst = max([worst] + [abs(a - b) / step for g, w in zip(got, want) for a, b in zip(g, w)])
    ok = ok and at == nphys and all(not x["capsules"] and x["hasSkinning"] == bool(x["spheres"]) for x in c["chainColliders"])
    checks["chain_lists_agree"] = ok
    checks["chain_rest_within_a_code_step"] = worst <= 0.5 + 1e-3
    if not ok:
        problems.append("the chain lists do not agree")
    report["chains"] = {"chains": n, "joints": nphys, "worst_rest_error_codes": worst}


def _check_half(d, blob, checks, problems, report):
    """The P/8/none meshes of a model with a material on effect Grid, read back as that pipeline's vertex shader reads them: two u32 words per vertex at
    (vertexData.start + vertexDataByteOffset + 8 x vertex) / 4, low half x, high half y, then z, and a fourth half that is 1. Every mesh of a Grid material is one,
    and every mesh of another material keeps the game's PNTCT/24/x21y21z21 (docs/re/shaders.md 2)."""
    effects = [m["renderEffectId"] for m in d["materials"]]
    want = {i for i, e in enumerate(effects) if e in RM.HALF_EFFECTS}
    paired = True
    for i, ms in enumerate(d["meshes"]):
        half = (ms["vertexFormat"], ms["vertexStride"], ms["positionQuantization"]) == ("P", 8, "none")
        pbr = (ms["vertexFormat"], ms["vertexStride"], ms["positionQuantization"]) == ("PNTCT", 24, "x21y21z21_unorm")
        if (ms["materialIndex"] in want and not half) or (ms["materialIndex"] not in want and not pbr):
            paired = False
            problems.append(f"mesh {i}: material {ms['materialIndex']} ({effects[ms['materialIndex']]}) with vertices {ms['vertexFormat']}/{ms['vertexStride']}/{ms['positionQuantization']}")
    checks["grid_material_meshes_are_p8_half"] = paired
    finite = w_one = aligned = True
    n = 0
    for i, ms in enumerate(d["meshes"]):
        if ms["vertexFormat"] != "P":
            continue
        at = d["vertexData"]["start"] + ms["vertexDataByteOffset"]
        aligned = aligned and at % 8 == 0 and at + 8 * ms["vertexCount"] <= d["vertexData"]["start"] + d["vertexData"]["count"]
        for v in range(ms["vertexCount"]):
            lo, hi = struct.unpack_from("<II", blob, at + 8 * v)
            x, y, z, w = struct.unpack("<4e", struct.pack("<II", lo, hi))
            finite = finite and all(math.isfinite(c) for c in (x, y, z))
            w_one = w_one and w == 1.0
            n += 1
    checks["half_positions_finite"] = finite
    checks["half_positions_w_is_one"] = w_one
    checks["half_groups_aligned_8"] = aligned
    report["transparent"] = {"materials": sorted(want), "half_vertices": n}


# what differs between the looks of one mesh; everything else of a model has to be equal for one look's mesh checks to count for another
LOOK_FIELDS = ("materials", "debugName")


class Memo:
    """What validate() found about a mesh, for the next look of the same mesh. It counts only while the render data, every field of the model
    but its materials and name, the number of materials, the source documents, the skeleton and the palette are what they were."""

    def __init__(self):
        self.of = None  # (blob, model without its look's fields, number of materials, gltf_docs, target, palette, against)
        self.found = {}

    def fit(self, d, blob, gltf_docs, target, palette, against):
        of = (blob, {k: v for k, v in d.items() if k not in LOOK_FIELDS}, len(d["materials"]), gltf_docs, target, list(palette) if palette else palette, against)
        old = self.of
        if old is None or not (old[0] is blob or old[0] == blob) or old[1] != of[1] or old[2] != of[2] or old[3] is not gltf_docs or old[4] is not target \
                or old[5] != of[5] or old[6] != of[6]:
            self.found = {}
        self.of = of

    def once(self, name, work):
        got = self.found.get(name)
        if got is None:
            got = self.found[name] = work()
        return got


def _section(fn, *args):
    """(checks, problems, report) of one check that writes into the three it is given."""
    checks, problems, report = {}, [], {}
    fn(*args, checks, problems, report)
    return checks, problems, report


def _indices(d, m):
    problems = []
    ok_idx = True
    data = memoryview(m.data)
    id_start = d["indexData"]["start"]
    n_mats = len(d["materials"])
    little = sys.byteorder == "little"
    for i, ms in enumerate(d["meshes"]):
        cnt = ms["indexCount"]
        if cnt:
            st = id_start + 2 * ms["indexOffset"]
            end = st + 2 * cnt
            if little and st % 2 == 0 and end <= len(data):
                bad = max(data[st:end].cast("H")) >= ms["vertexCount"]
            else:
                idx = kmesh.indices_of(m, ms)
                bad = bool(idx) and max(idx) >= ms["vertexCount"]
        else:
            bad = False
        if cnt % 3 or bad:
            ok_idx = False
            problems.append(f"mesh {i}: bad indices")
        if ms["materialIndex"] >= n_mats:
            ok_idx = False
            problems.append(f"mesh {i}: material index out of range")
    return ok_idx, problems


AWAY = 0.05  # with more faces than this pointing away from their normals, the cook says so


def _lod0(m):
    tri = kmesh.triangles(m, 0)
    w = kmesh.winding_check(tri)
    away = w if w is None or w < AWAY else kmesh.faces_away(tri)  # backs lit like their fronts don't count
    return w, away, tri.vertex_count, tri.triangle_count


def _vanilla(kfc, types, against, th, dec):
    vk = ResourceKey(against, th, 0)
    vd = dec.decode(th, kfc.read(vk))
    vm = kmesh.load_render_model(kfc, types, against)
    return vk, vd, kmesh.triangles(vm, 0).vertex_count, kmesh.winding_check(kmesh.triangles(vm, 0))


def _packed_problems(d, blob, packed):
    """Follow the stored offsets back to the streams checked against each glTF primitive, including shared groups."""
    names = [guid for i, guid in enumerate(kmesh.BLEND_SHAPES.values()) if i in packed.shapes]
    if [shape["id"] for shape in d["blendShapes"]] != names:
        return ["blend shapes differ from the glTF"]
    if d["skinningMap"] != packed.smap:
        return ["the skinning map differs from the bound influences"]
    for key, expected in (("positionScale", packed.scale), ("positionOffset", packed.off)):
        if struct.pack("<3f", *(d[key][k] for k in "xyz")) != struct.pack("<3f", *expected):
            return [f"stored {key} differs from the one used to pack the vertices"]
    if len(d["lods"]) != len(packed.checked_streams):
        return ["levels differ from the glTF"]
    raw = memoryview(blob)
    for li, (lod, level) in enumerate(zip(d["lods"], packed.checked_streams)):
        meshes = d["meshes"][lod["meshOffset"]:lod["meshOffset"] + lod["meshCount"]]
        if len(meshes) != len(level):
            return [f"LOD {li}: meshes differ from the glTF"]
        for pi, (ms, (n, ni, expected)) in enumerate(zip(meshes, level)):
            digest = hashlib.sha256()
            for section, offset, size in (("vertexData", ms["vertexDataByteOffset"], 24 * n),
                                          ("skinningData", ms["skinVertexOffset"] * 8, 8 * n if packed.target else 0),
                                          ("blendShapeData", ms["blendShapeByteOffset"], 6 * n * len(names)),
                                          ("indexData", ms["indexOffset"] * 2, 2 * ni)):
                start = d[section]["start"] + offset
                digest.update(raw[start:start + size])
            if (ms["vertexCount"], ms["indexCount"]) != (n, ni) or digest.digest() != expected:
                return [f"LOD {li} primitive {pi}: stored streams differ from those checked against the glTF"]
    return []


def _roundtrip(d, blob, m, gltf_docs, palette, packed=None):
    """The cooked render data against the glTF it was made from: ({check: ok}, problems, what the report says)."""
    checks, problems = {}, []
    sc = d["positionScale"]
    step = max(sc["x"], sc["y"], sc["z"]) / ((1 << 21) - 1)
    worst_p, worst_n, worst_uv, worst_m = 0.0, 1.0, 0.0, 0.0
    if packed is not None:
        # The helper read back each stream with the stored f32 scale and offset.
        problems.extend(_packed_problems(d, blob, packed))
        worst_p, worst_n, worst_uv, worst_m = packed.errors
        gltf_docs = ()
    worst_h = 0.0  # P/8/none meshes: beyond what an f16 keeps (about 1 part in 2048)
    known = {n.lower(): n for n in kmesh.BLEND_SHAPES}
    for li, doc in enumerate(gltf_docs):
        rh = kmesh.to_rh(kmesh.triangles(m, li))
        if d["skinningData"]["count"]:
            lod = d["lods"][li]
            for got, ms in zip(rh.submeshes, d["meshes"][lod["meshOffset"]:lod["meshOffset"] + lod["meshCount"]]):
                st = d["skinningData"]["start"] + 8 * ms["skinVertexOffset"]
                got["raw_joints"] = [blob[st + 8 * v:st + 8 * v + 4] for v in range(ms["vertexCount"])]
                got["raw_weights"] = [blob[st + 8 * v + 4:st + 8 * v + 8] for v in range(ms["vertexCount"])]
        for src, got in zip(doc["primitives"], rh.submeshes):
            half = "normals" not in got  # format P: positions only
            if half:
                for a, b in zip(src["positions"], got["positions"]):
                    worst_h = max(worst_h, max(abs(a[i] - b[i]) - abs(a[i]) / 2048 - 2 ** -24 for i in range(3)))
            else:
                for a, b in zip(src["positions"], got["positions"]):
                    x, y, z = abs(a[0] - b[0]), abs(a[1] - b[1]), abs(a[2] - b[2])
                    x = y if y > x else x
                    x = z if z > x else x
                    if x > worst_p:
                        worst_p = x
            if src.get("normals") and not half:
                for a, b in zip(src["normals"], got["normals"]):
                    x, y, z = b[0], b[1], b[2]
                    ln = math.sqrt(sum((x * x, y * y, z * z))) or 1
                    dot = sum((a[0] * x, a[1] * y, a[2] * z)) / ln
                    if dot < worst_n:
                        worst_n = dot
            if src.get("uvs") and not half:
                for a, b in zip(src["uvs"], got["uvs"]):
                    x, y = abs(a[0] - b[0]), abs(a[1] - b[1])
                    if x > worst_uv:
                        worst_uv = x
                    if y > worst_uv:
                        worst_uv = y
            if src["indices"] != got["indices"]:
                problems.append("indices differ from the glTF")
            # a model without a skeleton leaves them out, and a warning says so (steps.model)
            for name, deltas in (src.get("morphs") or {}).items() if "influences" in src else ():
                back = got.get("morphs", {}).get(known.get(name.lower()))
                if known.get(name.lower()) is None:
                    continue
                if back is None:
                    problems.append(f"morph target {name} did not come back")
                    continue
                for a, b in zip(deltas, back):
                    # a 16-bit float keeps about 1 part in 2048, and steps of 2^-24 near 0
                    worst_m = max(worst_m, max(abs(a[i] - b[i]) - abs(a[i]) / 1024 for i in range(3)))
            if "influences" in src:
                pal = palette or d["skinningMap"]
                if [list(map(tuple, inf)) for inf in src["influences"]] != [[(pal[j], w) for j, w in zip(js, ws) if w] for js, ws in zip(got["raw_joints"], got["raw_weights"])]:
                    problems.append("the skin stream differs from the bound influences")
    checks["positions_within_quantization"] = worst_p <= 1.01 * step
    checks["normals_match"] = worst_n > 0.995
    checks["uvs_match_f16"] = worst_uv < 2e-3
    checks["morphs_match_f16"] = worst_m < 1e-6
    checks["half_positions_match_f16"] = worst_h <= 0
    report = {"max_position_error_m": worst_p, "quantization_step_m": step, "max_half_position_error_beyond_f16_m": worst_h,
              "min_normal_dot": worst_n, "max_uv_error": worst_uv, "max_morph_error_beyond_f16_m": worst_m}
    return checks, problems, report


def validate(kfc, types, data, blob, against=None, gltf_docs=None, target=None, own_materials=(), palette=None, memo=None, packed=None):
    """kfc may be None (no game files): the game-dependent checks (materials, vanilla comparison) are skipped.
    target: the skin.Target a skinned model was bound to, for the checks against its skeleton. own_materials: GUIDs the mod's MaterialBlocks make.
    palette: the skeleton joint of each skin slot of a model with bone chains (cook/chains.py). memo: a Memo shared by the looks of one mesh."""
    checks = {}
    problems = []
    th = types.get("keen::RenderModel")["hash"]
    dec = Decoder(types)
    d = dec.decode(th, data)
    checks["decodes"] = True
    checks["reencodes_byte_exact"] = Encoder(types).encode(th, d) == CH.without_marks(data)
    memo = memo or Memo()
    memo.fit(d, blob, gltf_docs, target, palette, against)
    h = d["renderData"]["hash"]
    checks["content_hash_matches_blob"] = (h["size"], h["hash0"], h["hash1"], h["hash2"]) == memo.once("content_hash", lambda: RM.content_hash(blob))
    in_blob = all(not d[x]["count"] or d[x]["start"] + d[x]["count"] <= len(blob) for x in
                  ("vertexData", "indexData", "meshletData", "skinningData", "blendShapeData"))
    checks["ranges_inside_blob"] = in_blob
    checks["has_lods_and_meshes"] = bool(d["lods"]) and bool(d["meshes"])
    m = kmesh.RenderModel(guid="cooked", desc=d, data=blob, groups=memo.once("groups", dict))
    ok_idx, found = memo.once("indices", lambda: _indices(d, m))
    problems += found
    checks["indices_valid"] = ok_idx
    if kfc is not None:
        mth = types.get("keen::RenderMaterialResource")["hash"]
        checks["materials_exist_in_game"] = all(x["material"] in own_materials or kfc.has(ResourceKey(x["material"], mth, 0)) for x in d["materials"])
    w, away, vertices, triangles = packed.lod0 if packed and packed.lod0 else memo.once("lod0", lambda: _lod0(m))
    # A transparent surface's meshes (vertex format "P") carry no normals to hold the winding to, and its pipeline culls nothing.
    lod0 = d["lods"][0] if d["lods"] else {"meshOffset": 0, "meshCount": len(d["meshes"])}
    all_half = all(ms["vertexFormat"] == "P" for ms in d["meshes"][lod0["meshOffset"]:lod0["meshOffset"] + lod0["meshCount"]])
    checks["has_normals"] = w is not None or all_half
    report = {"checks": checks, "problems": problems, "lods": len(d["lods"]), "meshes": len(d["meshes"]),
              "vertices_lod0": vertices, "triangles_lod0": triangles,
              "ccw_agree_game_space": w, "faces_away": away, "bounding_box": d["boundingBox"]}

    def add(section):
        more_checks, more_problems, more_report = section
        checks.update(more_checks)
        problems.extend(more_problems)
        report.update(more_report)
    effects = tuple(x["renderEffectId"] for x in d["materials"])
    if any(ms["vertexFormat"] == "P" for ms in d["meshes"]) or not RM.HALF_EFFECTS.isdisjoint(effects):
        add(memo.once(("half", effects), lambda: _section(_check_half, d, blob)))  # the only check that a look's materials decide with its mesh
    if d["skinningData"]["count"]:
        add(memo.once("skin", lambda: _section(lambda *out: _check_skin(d, blob, target, *out, palette=palette, groups_decoded=m.groups, packed=packed))))
    if d["chain"]:
        add(memo.once("chains", lambda: _section(_check_chains, d)))
    if d["blendShapes"]:
        add(memo.once("morphs", lambda: _section(lambda checks_, _, report_: _check_morphs(d, blob, checks_, report_))))
    if d["cloth"]:
        add(memo.once("cloth", lambda: _section(_check_cloth, d)))
    elif any(ms["clothMeshIndex"] for ms in d["meshes"]):
        checks["cloth_selectors_without_cloth"] = False
    if against and kfc is not None:
        vk, vd, vanilla_vertices, vanilla_winding = memo.once("vanilla", lambda: _vanilla(kfc, types, against, th, dec))
        same_fields = all(x.startswith(LEFT_EMPTY) or x in ("meshes.[]", "lods.[]") for x in _keys(vd) - _keys(d))
        checks["same_fields_as_vanilla"] = same_fields
        checks["same_vertex_format_as_vanilla"] = {(x["vertexFormat"], x["vertexStride"], x["positionQuantization"])
                                                   for x in d["meshes"]} <= {(x["vertexFormat"], x["vertexStride"], x["positionQuantization"])
                                                                              for x in vd["meshes"]}
        checks["same_render_data_category"] = vd["renderData"]["category"] == d["renderData"]["category"]
        report["vanilla"] = {"guid": vk.guid, "name": vd["debugName"], "lods": len(vd["lods"]),
                             "vertices_lod0": vanilla_vertices,
                             "ccw_agree_game_space": vanilla_winding,
                             "bounding_box": vd["boundingBox"]}
    if gltf_docs:
        more_checks, more_problems, said = memo.once("roundtrip", lambda: _roundtrip(d, blob, m, gltf_docs, palette, packed=packed))
        checks.update(more_checks)
        problems.extend(more_problems)
        report["roundtrip"] = said
    report["ok"] = all(checks.values()) and not problems
    return report
