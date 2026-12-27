// SPDX-License-Identifier: MIT
//! Byte-for-byte comparison between `kiln_manage::cookclips` and the real Python clip cooker
//! (`tools/animcook/anicook/{clips,retarget,gltfdoc}.py` + `tools/kfc/kfc/anim.py`) on fixed clips,
//! retargeted clips, random clips across multiple segments, and clean fallback for unsupported cases.

use std::io::Cursor;
use std::path::{Path, PathBuf};
use std::process::Command;

use kiln_manage::cookclips::{RESP_MAGIC, STATUS_FALLBACK, STATUS_OK, run_request};

fn repo_root() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../..")
}

fn find_python() -> Option<(PathBuf, (u32, u32))> {
    let mut cands: Vec<PathBuf> = Vec::new();
    if let Some(p) = std::env::var_os("KILN_PYTHON").filter(|v| !v.is_empty()) {
        cands.push(PathBuf::from(p));
    }
    let names: &[&str] = if cfg!(windows) { &["python3.exe", "python.exe"] } else { &["python3", "python"] };
    if let Some(path) = std::env::var_os("PATH") {
        for dir in std::env::split_paths(&path) {
            for n in names {
                let p = dir.join(n);
                if p.is_file() && !cands.contains(&p) {
                    cands.push(p);
                }
            }
        }
    }
    for p in cands {
        let out = Command::new(&p)
            .args(["-I", "-c", "import sys; print(sys.version_info[0], sys.version_info[1])"])
            .output()
            .ok()?;
        if !out.status.success() {
            continue;
        }
        let s = String::from_utf8_lossy(&out.stdout);
        let mut it = s.split_whitespace();
        let (Some(maj), Some(min)) = (it.next().and_then(|x| x.parse().ok()), it.next().and_then(|x| x.parse().ok())) else {
            continue;
        };
        if (maj, min) >= (3, 10) {
            return Some((p, (maj, min)));
        }
    }
    None
}

#[derive(Debug, PartialEq)]
struct ParsedOut {
    raw: Vec<u8>,
    frames: u32,
    duration: f64,
    is_loop: bool,
    segments: u32,
    keys: u32,
    err_rot_deg: f64,
    err_pos: f64,
    err_scale: f64,
    warnings: Vec<String>,
}

fn parse_response(bytes: &[u8], expected_jobs: usize) -> Vec<Option<ParsedOut>> {
    assert!(bytes.len() >= 4 && &bytes[0..4] == RESP_MAGIC, "bad response magic");
    let mut o = 4usize;
    let u8_at = |o: &mut usize| -> u8 {
        let v = bytes[*o];
        *o += 1;
        v
    };
    let u32_at = |o: &mut usize| -> u32 {
        let v = u32::from_le_bytes(bytes[*o..*o + 4].try_into().unwrap());
        *o += 4;
        v
    };
    let f64_at = |o: &mut usize| -> f64 {
        let v = f64::from_le_bytes(bytes[*o..*o + 8].try_into().unwrap());
        *o += 8;
        v
    };
    let mut out = Vec::with_capacity(expected_jobs);
    for _ in 0..expected_jobs {
        let status = u8_at(&mut o);
        if status == STATUS_FALLBACK {
            out.push(None);
            continue;
        }
        assert_eq!(status, STATUS_OK);
        let raw_len = u32_at(&mut o) as usize;
        let raw = bytes[o..o + raw_len].to_vec();
        o += raw_len;
        let frames = u32_at(&mut o);
        let duration = f64_at(&mut o);
        let is_loop = u8_at(&mut o) != 0;
        let segments = u32_at(&mut o);
        let keys = u32_at(&mut o);
        let err_rot_deg = f64_at(&mut o);
        let err_pos = f64_at(&mut o);
        let err_scale = f64_at(&mut o);
        let wn = u32_at(&mut o) as usize;
        let mut warnings = Vec::with_capacity(wn);
        for _ in 0..wn {
            let len = u32_at(&mut o) as usize;
            warnings.push(String::from_utf8(bytes[o..o + len].to_vec()).unwrap());
            o += len;
        }
        out.push(Some(ParsedOut { raw, frames, duration, is_loop, segments, keys, err_rot_deg, err_pos, err_scale, warnings }));
    }
    assert_eq!(o, bytes.len(), "trailing bytes in response");
    out
}

/// Python fixture generator: creates fixed, random, retargeted, and unsupported glTF/GLB files,
/// packs `KCC1` requests, and cooks the same clips with Python's `anicook.clips.make_clip` as reference.
const PY_GEN: &str = r#"
import json, math, os, random, struct, sys
from pathlib import Path

repo = Path(sys.argv[1])
out_dir = Path(sys.argv[2])
sys.path[:0] = [
    str(repo / "tools/animcook"),
    str(repo / "tools/animcook/samples"),
    str(repo / "tools/kfc"),
    str(repo / "tools/modelcook"),
]
import make_golem
from anicook import clips as C, retarget as RT, skeleton as K
from anicook.gltfdoc import Doc, qnorm

def pack_str(s):
    b = s.encode("utf-8")
    return struct.pack("<I", len(b)) + b

def pack_trs(trs):
    t, q, s = trs
    return struct.pack("<10d", float(t[0]), float(t[1]), float(t[2]),
                       float(q[0]), float(q[1]), float(q[2]), float(q[3]),
                       float(s[0]), float(s[1]), float(s[2]))

def pack_skel(sk):
    parts = [struct.pack("<I", len(sk))]
    parts.append(struct.pack(f"<{len(sk)}H", *sk.parents))
    for r in sk.rest:
        parts.append(pack_trs(r))
    return b"".join(parts)

def build_req(glb_path, doc, sk, rt, jobs, threads=4):
    src = rt.src if rt else sk
    node_of = []
    for j, name in enumerate(src.names):
        node = doc.by_name.get(name)
        if node is None and src.source == "game":
            node = next((i for i in range(len(doc.nodes)) if doc.extras_joint(i) == j), None)
        node_of.append(node)
    above = [
        None if n is None or not (src.parents[j] == 0xFFFF or node_of[src.parents[j]] is None)
        else doc.world_of_parent(n)
        for j, n in enumerate(node_of)
    ]
    hh = getattr(sk, "game_hash", None) or sk.hierarchy_hash
    buf = [b"KCC1", struct.pack("<I", threads), pack_str(str(glb_path)), struct.pack("<Q", hh), pack_skel(src)]
    buf.append(struct.pack(f"<{len(node_of)}i", *(-1 if n is None else n for n in node_of)))
    for n in node_of:
        buf.append(pack_trs(doc.rest(n) if n is not None else ((0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), (1.0, 1.0, 1.0))))
    for ab in above:
        if ab is None:
            buf.append(b"\x00")
        else:
            buf.append(b"\x01" + pack_trs(ab))
    if rt is not None:
        buf.append(b"\x01")
        buf.append(pack_skel(sk))
        buf.append(struct.pack(f"<{len(sk)}i", *(rt.pairs.get(j, -1) for j in range(len(sk)))))
        buf.append(bytes(1 if j in rt.translate else 0 for j in range(len(sk))))
        buf.append(struct.pack("<d", float(rt.scale)))
        for r in rt.ref:
            buf.append(pack_trs(r))
        for r in rt.dst_rest:
            buf.append(pack_trs(r))
    else:
        buf.append(b"\x00")
    buf.append(struct.pack("<I", len(jobs)))
    for anim_name, loop, tol, supported in jobs:
        flags = (1 if loop else 0) | (2 if supported else 0)
        buf.append(pack_str(anim_name))
        buf.append(struct.pack("<B3d", flags, float(tol.get("rotation", 0.0005)), float(tol.get("position", 0.0002)), float(tol.get("scale", 0.0005))))
    return b"".join(buf)

def write_glb(path, doc, blob):
    js = json.dumps(doc).encode("utf-8")
    js += b" " * (-len(js) % 4)
    blob = bytes(blob) + b"\0" * (-len(blob) % 4)
    total = 12 + 8 + len(js) + 8 + len(blob)
    raw = struct.pack("<III", 0x46546C67, 2, total) + struct.pack("<II", len(js), 0x4E4F534A) + js + struct.pack("<II", len(blob), 0x004E4942) + blob
    Path(path).write_bytes(raw)

def write_case(case_name, glb_path, doc, sk, rt, jobs, threads=4):
    req = build_req(glb_path, doc, sk, rt, jobs, threads=threads)
    (out_dir / f"{case_name}.req").write_bytes(req)
    expected = []
    for i, (anim_name, loop, tol, supported) in enumerate(jobs):
        if not supported:
            expected.append({"expect": "fallback"})
            continue
        try:
            raw, info, _, _ = C.make_clip(doc, anim_name, sk, rt, loop=loop, tolerance=tol, root_motion=None)
        except Exception:
            expected.append({"expect": "fallback"})
            continue
        raw_file = f"{case_name}.{i}.bin"
        (out_dir / raw_file).write_bytes(raw)
        # Compare the exact binary64 value. A JSON number can round again on input (e.g. 64/60).
        info["duration_bits"] = struct.unpack("<Q", struct.pack("<d", info["duration"]))[0]
        expected.append({"expect": "ok", "raw": raw_file, "info": info})
    (out_dir / f"{case_name}.json").write_text(json.dumps(expected))

# 1. Fixed clips from make_golem (including loop seam warning on Step, custom tolerance, CUBICSPLINE/STEP, and rootMotion)
golem_glb = out_dir / "golem.glb"
make_golem.write(golem_glb)
gdoc = Doc(golem_glb)
gsk = K.from_gltf(gdoc)
fixed_jobs = [
    ("Idle", True, {}, True),
    ("WalkF", True, {}, True),
    ("WalkB", False, {}, True),
    ("WalkL", True, {"rotation": 0.002, "position": 0.001, "scale": 0.002}, True),
    ("WalkR", False, {"rotation": 0.0001}, True),
    ("Run", False, {}, True),
    ("Flinch", False, {}, True),
    ("Step", True, {}, True),   # LINEAR + looping with 2m displacement -> triggers seam warning
    ("WalkF", True, {}, False), # rootMotion marked unsupported -> must return fallback
]
write_case("fixed", golem_glb, gdoc, gsk, None, fixed_jobs, threads=4)

# 2. Fixed retargeted clips (with non-trivial scale and moved armature node)
doc_moved, blob_moved = make_golem.build()
doc_moved["nodes"][1]["translation"] = [0.25, -0.5, 0.75]
doc_moved["nodes"][1]["rotation"] = [0.0, math.sin(0.2), 0.0, math.cos(0.2)]
doc_moved["nodes"][1]["scale"] = [1.1, 1.1, 1.1]
moved_glb = out_dir / "golem_moved.glb"
write_glb(moved_glb, doc_moved, blob_moved)
mdoc = Doc(moved_glb)
msk = K.from_gltf(mdoc)
rt_plan = RT.Plan(msk, gsk, {"scale": 1.35})
write_case("retarget", moved_glb, mdoc, gsk, rt_plan, [
    ("Idle", True, {}, True),
    ("WalkF", False, {}, True),
    ("Step", False, {"rotation": 0.001}, True),
], threads=4)

# 3. Random clips (short, multi-segment, hemisphere flips, translation/rotation/scale, i16 normalized rotation, unnamed)
rng = random.Random(20261223)
rdoc, rblob_bytes = make_golem.build()
rblob = bytearray(rblob_bytes)
r_anims = []
r_jobs = []
joint_nodes = [i for i, n in enumerate(rdoc["nodes"]) if n.get("name") in gsk.index]

def add_acc(data, comp_type, acc_type, count, normalized=False):
    while len(rblob) % 4:
        rblob.append(0)
    off = len(rblob)
    rblob.extend(data)
    bv = len(rdoc["bufferViews"])
    rdoc["bufferViews"].append({"buffer": 0, "byteOffset": off, "byteLength": len(data)})
    acc = {"bufferView": bv, "componentType": comp_type, "count": count, "type": acc_type}
    if normalized:
        acc["normalized"] = True
    idx = len(rdoc["accessors"])
    rdoc["accessors"].append(acc)
    return idx

boundaries = [62, 63, 64, 126, 127]
for ci in range(20 + len(boundaries)):
    dur = rng.choice([0.02, 0.25, 0.9, 1.1, 2.35, 3.1])  # spans 1 frame, 1 seg, 2 segs, 3+ segs
    if ci >= 20:
        dur = boundaries[ci - 20] / 60  # shared segment endpoint, and the frames either side
    t_start = rng.choice([0.0, 0.15])
    nk = rng.randint(2, 18)
    ts = sorted([t_start] + [t_start + dur * rng.random() for _ in range(nk - 2)] + [t_start + dur])
    t_acc = add_acc(struct.pack(f"<{nk}f", *ts), 5126, "SCALAR", nk)
    samplers, channels = [], []
    picked = rng.sample(joint_nodes, rng.randint(1, min(5, len(joint_nodes))))
    for node in picked:
        # rotation (sometimes normalized i16, sometimes f32, with hemisphere sign flips)
        qs = []
        sign = 1.0
        for k in range(nk):
            q = qnorm((rng.gauss(0, 1), rng.gauss(0, 1), rng.gauss(0, 1), rng.gauss(0, 1)))
            if rng.random() < 0.4:
                sign = -sign
            qs.append(tuple(sign * x for x in q))
        if ci % 4 == 0:
            qdata = b"".join(struct.pack("<4h", *(max(-32767, min(32767, round(x * 32767))) for x in q)) for q in qs)
            q_acc = add_acc(qdata, 5122, "VEC4", nk, normalized=True)
        else:
            qdata = b"".join(struct.pack("<4f", *q) for q in qs)
            q_acc = add_acc(qdata, 5126, "VEC4", nk)
        samplers.append({"input": t_acc, "output": q_acc, "interpolation": "LINEAR"})
        channels.append({"sampler": len(samplers) - 1, "target": {"node": node, "path": "rotation"}})
        if rng.random() < 0.7:
            ps = [(rng.uniform(-1.5, 1.5), rng.uniform(-1.5, 1.5), rng.uniform(-1.5, 1.5)) for _ in range(nk)]
            p_acc = add_acc(b"".join(struct.pack("<3f", *p) for p in ps), 5126, "VEC3", nk)
            samplers.append({"input": t_acc, "output": p_acc, "interpolation": "LINEAR"})
            channels.append({"sampler": len(samplers) - 1, "target": {"node": node, "path": "translation"}})
        if rng.random() < 0.5:
            ss = [(rng.uniform(0.5, 1.8), rng.uniform(0.5, 1.8), rng.uniform(0.5, 1.8)) for _ in range(nk)]
            s_acc = add_acc(b"".join(struct.pack("<3f", *s) for s in ss), 5126, "VEC3", nk)
            samplers.append({"input": t_acc, "output": s_acc, "interpolation": "LINEAR"})
            channels.append({"sampler": len(samplers) - 1, "target": {"node": node, "path": "scale"}})
    anim_entry = {"samplers": samplers, "channels": channels}
    if ci == 0:
        # unnamed animation -> "animation0"
        anim_name = "animation0"
    else:
        anim_name = f"rand_{ci}"
        anim_entry["name"] = anim_name
    r_anims.append(anim_entry)
    tol = {"rotation": rng.choice([0.0005, 0.002]), "position": rng.choice([0.0002, 0.001]), "scale": 0.0005}
    r_jobs.append((anim_name, rng.choice([False, True]), tol, True))

rdoc["animations"] = r_anims
rdoc["buffers"][0]["byteLength"] = len(rblob)
rand_glb = out_dir / "random.glb"
write_glb(rand_glb, rdoc, rblob)
rand_doc = Doc(rand_glb)
rand_sk = K.from_gltf(rand_doc)
write_case("random", rand_glb, rand_doc, rand_sk, None, r_jobs, threads=4)

# 4. Unsupported cases that MUST return STATUS_FALLBACK cleanly:
# CUBICSPLINE, STEP, sparse accessor, unknown animation, non-joint animated node, and non-GLB (.gltf)
udoc, ublob_bytes = make_golem.build()
ublob = bytearray(ublob_bytes)

def u_acc(data, comp_type, acc_type, count, sparse=None):
    while len(ublob) % 4:
        ublob.append(0)
    off = len(ublob)
    ublob.extend(data)
    bv = len(udoc["bufferViews"])
    udoc["bufferViews"].append({"buffer": 0, "byteOffset": off, "byteLength": len(data)})
    acc = {"bufferView": bv, "componentType": comp_type, "count": count, "type": acc_type}
    if sparse:
        acc["sparse"] = sparse
    idx = len(udoc["accessors"])
    udoc["accessors"].append(acc)
    return idx

t2 = u_acc(struct.pack("<2f", 0.0, 0.5), 5126, "SCALAR", 2)
# CUBICSPLINE (3 values per key)
v_cubic = u_acc(struct.pack("<18f", *([0.0] * 18)), 5126, "VEC3", 6)
# STEP
v_step = u_acc(struct.pack("<6f", 0.0, 0.0, 0.0, 0.1, 0.2, 0.3), 5126, "VEC3", 2)
# Sparse
sp_idx_bv = len(udoc["bufferViews"])
ublob.extend(struct.pack("<H", 0) + b"\0\0")
udoc["bufferViews"].append({"buffer": 0, "byteOffset": len(ublob) - 4, "byteLength": 2})
sp_val_bv = len(udoc["bufferViews"])
ublob.extend(struct.pack("<3f", 0.1, 0.2, 0.3))
udoc["bufferViews"].append({"buffer": 0, "byteOffset": len(ublob) - 12, "byteLength": 12})
v_sparse = u_acc(struct.pack("<6f", *([0.0] * 6)), 5126, "VEC3", 2, sparse={
    "count": 1,
    "indices": {"bufferView": sp_idx_bv, "componentType": 5123},
    "values": {"bufferView": sp_val_bv},
})
# Extra non-joint node
extra_node = len(udoc["nodes"])
udoc["nodes"].append({"name": "not_a_joint"})
target_joint = joint_nodes[0]

udoc["animations"] = [
    {"name": "cubic", "samplers": [{"input": t2, "output": v_cubic, "interpolation": "CUBICSPLINE"}],
     "channels": [{"sampler": 0, "target": {"node": target_joint, "path": "translation"}}]},
    {"name": "step", "samplers": [{"input": t2, "output": v_step, "interpolation": "STEP"}],
     "channels": [{"sampler": 0, "target": {"node": target_joint, "path": "translation"}}]},
    {"name": "sparse", "samplers": [{"input": t2, "output": v_sparse, "interpolation": "LINEAR"}],
     "channels": [{"sampler": 0, "target": {"node": target_joint, "path": "translation"}}]},
    {"name": "bad_node", "samplers": [{"input": t2, "output": v_step, "interpolation": "LINEAR"}],
     "channels": [{"sampler": 0, "target": {"node": extra_node, "path": "translation"}}]},
    {"name": "good_linear", "samplers": [{"input": t2, "output": v_step, "interpolation": "LINEAR"}],
     "channels": [{"sampler": 0, "target": {"node": target_joint, "path": "translation"}}]},
]
udoc["buffers"][0]["byteLength"] = len(ublob)
unsup_glb = out_dir / "unsupported.glb"
write_glb(unsup_glb, udoc, ublob)
udoc_loaded = Doc(unsup_glb)
usk = K.from_gltf(udoc_loaded)
# Pack request directly (we know which must fallback and which one succeeds)
unsup_req = build_req(unsup_glb, udoc_loaded, usk, None, [
    ("cubic", False, {}, True),
    ("step", False, {}, True),
    ("sparse", False, {}, True),
    ("bad_node", False, {}, True),
    ("missing_anim", False, {}, True),
    ("good_linear", False, {}, False), # supported=False (rootMotion)
    ("good_linear", False, {}, True),  # supported=True -> must succeed alongside the fallbacks!
], threads=2)
(out_dir / "unsupported.req").write_bytes(unsup_req)
raw_good, info_good, _, _ = C.make_clip(udoc_loaded, "good_linear", usk, None, loop=False, tolerance={}, root_motion=None)
(out_dir / "unsupported.good.bin").write_bytes(raw_good)
(out_dir / "unsupported.good.json").write_text(json.dumps(info_good))

# Non-GLB (.gltf) must return all fallbacks cleanly
gltf_path = out_dir / "golem.gltf"
make_golem.write(gltf_path, as_gltf=True)
gltf_doc = Doc(gltf_path)
gltf_sk = K.from_gltf(gltf_doc)
gltf_req = build_req(gltf_path, gltf_doc, gltf_sk, None, [("Idle", True, {}, True)], threads=2)
(out_dir / "gltf_fallback.req").write_bytes(gltf_req)
"#;

fn run_case(dir: &Path, name: &str, py_ver: (u32, u32)) {
    let req = std::fs::read(dir.join(format!("{name}.req"))).unwrap();
    let expected: Vec<serde_json::Value> = serde_json::from_slice(&std::fs::read(dir.join(format!("{name}.json"))).unwrap()).unwrap();

    // Run with request's threads (4) and also with threads=1: both must be byte-identical.
    let mut out_multi = Vec::new();
    run_request(Cursor::new(&req), &mut out_multi).unwrap();

    let mut req1 = req.clone();
    req1[4..8].copy_from_slice(&1u32.to_le_bytes());
    let mut out_single = Vec::new();
    run_request(Cursor::new(&req1), &mut out_single).unwrap();
    assert_eq!(out_multi, out_single, "{name}: multi-threaded output must match single-threaded byte-for-byte");

    let got = parse_response(&out_multi, expected.len());
    // libm vs host libm on 3.12+ differs at most a few ULPs in report acos errors; on 3.10/3.11 plain sum() adds up to ~1e-8.
    let err_tol = if py_ver >= (3, 12) { 1e-12 } else { 1e-7 };

    for (i, (g, exp)) in got.iter().zip(expected.iter()).enumerate() {
        let mode = exp["expect"].as_str().unwrap();
        if mode == "fallback" {
            assert!(g.is_none(), "{name}[{i}]: expected fallback");
            continue;
        }
        let g = g.as_ref().unwrap_or_else(|| panic!("{name}[{i}]: expected ok, got fallback"));
        let py_raw = std::fs::read(dir.join(exp["raw"].as_str().unwrap())).unwrap();
        assert_eq!(g.raw, py_raw, "{name}[{i}]: compiled clip bytes differ from Python");
        let info = &exp["info"];
        assert_eq!(g.frames as u64, info["frames"].as_u64().unwrap(), "{name}[{i}] frames");
        assert_eq!(g.duration.to_bits(), info["duration_bits"].as_u64().unwrap(), "{name}[{i}] duration");
        assert_eq!(g.is_loop, info["loop"].as_bool().unwrap(), "{name}[{i}] loop");
        assert_eq!(g.raw.len() as u64, info["bytes"].as_u64().unwrap(), "{name}[{i}] bytes");
        assert_eq!(g.segments as u64, info["segments"].as_u64().unwrap(), "{name}[{i}] segments");
        assert_eq!(g.keys as u64, info["keys"].as_u64().unwrap(), "{name}[{i}] keys");
        let py_warns: Vec<String> = info["warnings"].as_array().unwrap().iter().map(|v| v.as_str().unwrap().to_string()).collect();
        assert_eq!(g.warnings, py_warns, "{name}[{i}] warnings");
        let e = &info["errors"];
        let rot = e["rotationDeg"].as_f64().unwrap();
        // In the clips around a segment's length the angle is near 0, where the last bit of its cosine (in which
        // the two math libraries differ) moves it by more than `err_tol`: there the cosines may differ by that bit.
        let half_cos = |deg: f64| (deg / 2.0).to_radians().cos();
        let last_bit = name == "random"
            && i >= 20
            && [g.err_rot_deg, rot].iter().all(|deg| (0.0..=180.0).contains(deg))
            && (half_cos(g.err_rot_deg) - half_cos(rot)).abs() <= f64::EPSILON / 2.0;
        assert!((g.err_rot_deg - rot).abs() <= err_tol || last_bit, "{name}[{i}] rotationDeg {} vs {rot}", g.err_rot_deg);
        assert!((g.err_pos - e["position"].as_f64().unwrap()).abs() <= err_tol, "{name}[{i}] position");
        assert!((g.err_scale - e["scale"].as_f64().unwrap()).abs() <= err_tol, "{name}[{i}] scale");
    }
}

#[test]
fn compiled_clips_match_python_byte_for_byte_and_refuse_unsupported() {
    let Some((py, py_ver)) = find_python() else {
        eprintln!("cook_clips: skipped (no Python >= 3.10 on PATH or KILN_PYTHON)");
        return;
    };
    let dir = std::env::temp_dir().join(format!("kiln-cook-clips-test-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    let status = Command::new(&py)
        .args(["-I", "-c", PY_GEN])
        .arg(repo_root())
        .arg(&dir)
        .output()
        .expect("run python fixture generator");
    assert!(
        status.status.success(),
        "python fixture generator failed:\n{}\n{}",
        String::from_utf8_lossy(&status.stdout),
        String::from_utf8_lossy(&status.stderr)
    );

    run_case(&dir, "fixed", py_ver);
    run_case(&dir, "retarget", py_ver);
    run_case(&dir, "random", py_ver);

    // Unsupported clips return STATUS_FALLBACK while a supported clip in the same step still succeeds byte-identical.
    let unsup_req = std::fs::read(dir.join("unsupported.req")).unwrap();
    let mut unsup_out = Vec::new();
    run_request(Cursor::new(&unsup_req), &mut unsup_out).unwrap();
    let unsup_parsed = parse_response(&unsup_out, 7);
    for i in 0..6 {
        assert!(unsup_parsed[i].is_none(), "unsupported[{i}] must return STATUS_FALLBACK");
    }
    let good = unsup_parsed[6].as_ref().expect("supported clip beside fallbacks must succeed");
    let py_good = std::fs::read(dir.join("unsupported.good.bin")).unwrap();
    assert_eq!(good.raw, py_good, "supported clip beside fallbacks must match Python byte-for-byte");

    // Non-GLB (.gltf) returns STATUS_FALLBACK cleanly.
    let gltf_req = std::fs::read(dir.join("gltf_fallback.req")).unwrap();
    let mut gltf_out = Vec::new();
    run_request(Cursor::new(&gltf_req), &mut gltf_out).unwrap();
    let gltf_parsed = parse_response(&gltf_out, 1);
    assert!(gltf_parsed[0].is_none(), ".gltf file must return STATUS_FALLBACK");

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn cooktools_passes_registered_helper_and_drops_it_when_replaced() {
    use kiln_manage::cookclips::{is_usable_helper_path, set_helper};
    use kiln_manage::cooktools::{CookTools, Python, Source};
    use std::collections::HashMap;

    let dir = std::env::temp_dir().join(format!("kiln-cook-clips-helper-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    let fake_exe = dir.join("kiln-launcher");
    std::fs::write(&fake_exe, b"bin").unwrap();

    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        // Non-executable file must not be treated as a runnable helper
        std::fs::set_permissions(&fake_exe, std::fs::Permissions::from_mode(0o644)).unwrap();
        assert!(!is_usable_helper_path(&fake_exe));
        std::fs::set_permissions(&fake_exe, std::fs::Permissions::from_mode(0o755)).unwrap();
    }
    assert!(is_usable_helper_path(&fake_exe));
    #[cfg(target_os = "linux")]
    {
        let deleted = dir.join("kiln-launcher (deleted)");
        std::fs::write(&deleted, b"bin").unwrap();
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&deleted, std::fs::Permissions::from_mode(0o755)).unwrap();
        assert!(!is_usable_helper_path(&deleted), "Linux ' (deleted)' path must be rejected");
    }

    set_helper(fake_exe.clone());
    let tools = CookTools {
        root: repo_root(),
        source: Source::Checkout,
        python: Python { program: PathBuf::from("/usr/bin/python3"), version: (3, 14), zstd: "stdlib".into(), given: false },
        sound_helper: None,
    };
    let cmd = tools.command("animcook").unwrap();
    let env: HashMap<_, _> = cmd.get_envs().map(|(k, v)| (k.to_string_lossy().into_owned(), v.map(|v| v.to_os_string()))).collect();
    assert_eq!(env.get("KILN_COOK_CLIPS"), Some(&Some(fake_exe.clone().into_os_string())));
    assert_eq!(env.get("KILN_COOK_MODELS"), Some(&Some(fake_exe.clone().into_os_string())));
    assert_eq!(env.get("KILN_COOK_SOUNDS"), Some(&Some(fake_exe.clone().into_os_string())));

    // Simulate launcher replacing itself on Linux: the registered executable path disappears.
    std::fs::remove_file(&fake_exe).unwrap();
    let cmd2 = tools.command("animcook").unwrap();
    let env2: HashMap<_, _> = cmd2.get_envs().map(|(k, v)| (k.to_string_lossy().into_owned(), v.map(|v| v.to_os_string()))).collect();
    assert_eq!(env2.get("KILN_COOK_CLIPS"), Some(&None), "deleted helper path must be removed from KILN_COOK_CLIPS");
    assert_eq!(env2.get("KILN_COOK_MODELS"), Some(&None));
    assert_eq!(env2.get("KILN_COOK_SOUNDS"), Some(&None));

    let _ = std::fs::remove_dir_all(&dir);
}

/// Nasty and edge-case glTF/GLB inputs: negative zero, single key, duplicate timestamps, very short and very long
/// clips (>60 segments), multiple buffers, normalized integers (i8/u8/i16/u16 including -128 and -32768 clamps),
/// odd byteStride, 4x4 node matrices (including negative-determinant mirror), non-uniform/negative scales, Unicode
/// names (spaces/umlauts/CJK), NaN/Inf, unsorted timestamps, malformed JSON fields (`byteOffset`/`byteStride`/`target.node`
/// negative), and Python ClipError refusals.
const PY_NASTY: &str = r#"
import base64, json, math, random, struct, sys
from pathlib import Path

repo = Path(sys.argv[1])
out_dir = Path(sys.argv[2])
sys.path[:0] = [
    str(repo / "tools/animcook"),
    str(repo / "tools/animcook/samples"),
    str(repo / "tools/kfc"),
    str(repo / "tools/modelcook"),
]
from anicook import clips as C, skeleton as K
from anicook.gltfdoc import Doc, qnorm

def pack_str(s):
    b = s.encode("utf-8")
    return struct.pack("<I", len(b)) + b

def pack_trs(trs):
    t, q, s = trs
    return struct.pack("<10d", float(t[0]), float(t[1]), float(t[2]),
                       float(q[0]), float(q[1]), float(q[2]), float(q[3]),
                       float(s[0]), float(s[1]), float(s[2]))

def pack_skel(sk):
    parts = [struct.pack("<I", len(sk))]
    parts.append(struct.pack(f"<{len(sk)}H", *sk.parents))
    for r in sk.rest:
        parts.append(pack_trs(r))
    return b"".join(parts)

def build_req(glb_path, doc, sk, rt, jobs, threads=4):
    src = rt.src if rt else sk
    node_of = []
    for j, name in enumerate(src.names):
        node = doc.by_name.get(name)
        if node is None and src.source == "game":
            node = next((i for i in range(len(doc.nodes)) if doc.extras_joint(i) == j), None)
        node_of.append(node)
    above = [
        None if n is None or not (src.parents[j] == 0xFFFF or node_of[src.parents[j]] is None)
        else doc.world_of_parent(n)
        for j, n in enumerate(node_of)
    ]
    hh = getattr(sk, "game_hash", None) or sk.hierarchy_hash
    buf = [b"KCC1", struct.pack("<I", threads), pack_str(str(glb_path)), struct.pack("<Q", hh), pack_skel(src)]
    buf.append(struct.pack(f"<{len(node_of)}i", *(-1 if n is None else n for n in node_of)))
    for n in node_of:
        buf.append(pack_trs(doc.rest(n) if n is not None else ((0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), (1.0, 1.0, 1.0))))
    for ab in above:
        buf.append(b"\x00" if ab is None else b"\x01" + pack_trs(ab))
    buf.append(b"\x00")
    buf.append(struct.pack("<I", len(jobs)))
    for anim_name, loop, tol, supported in jobs:
        flags = (1 if loop else 0) | (2 if supported else 0)
        buf.append(pack_str(anim_name))
        buf.append(struct.pack("<B3d", flags, float(tol.get("rotation", 0.0005)), float(tol.get("position", 0.0002)), float(tol.get("scale", 0.0005))))
    return b"".join(buf)

def write_glb(path, doc, blob):
    js = json.dumps(doc).encode("utf-8")
    js += b" " * (-len(js) % 4)
    blob = bytes(blob) + b"\0" * (-len(blob) % 4)
    total = 12 + 8 + len(js) + 8 + len(blob)
    raw = struct.pack("<III", 0x46546C67, 2, total) + struct.pack("<II", len(js), 0x4E4F534A) + js + struct.pack("<II", len(blob), 0x004E4942) + blob
    Path(path).write_bytes(raw)

doc = {
    "asset": {"version": "2.0"},
    "scene": 0,
    "scenes": [{"nodes": [0]}],
    "nodes": [
        # Node 0: armature parent with column-major 4x4 matrix (90 deg Y rot + non-uniform scale + translate)
        {"name": "Armature_Ü", "children": [1],
         "matrix": [0.0, 0.0, -1.2, 0.0,  0.0, 0.9, 0.0, 0.0,  1.1, 0.0, 0.0, 0.0,  0.25, -0.5, 0.75, 1.0]},
        # Node 1: root joint with mirrored negative-det matrix
        {"name": "Hüfte 左", "children": [2, 3],
         "matrix": [-1.0, 0.0, 0.0, 0.0,  0.0, 1.5, 0.0, 0.0,  0.0, 0.0, 0.8, 0.0,  0.0, 1.0, 0.0, 1.0]},
        # Node 2: child joint with non-uniform/negative scale and whole-number ints mixed with floats
        {"name": "Arm R (1)", "translation": [0, 0.4, 1], "rotation": [1, 1e-8, 1e-8, 0], "scale": [-1, 0.75, 2]},
        # Node 3: second child joint with whole-number translation/scale
        {"name": "Kopf_動作", "translation": [0, 1, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1]},
        # Node 4: non-joint node
        {"name": "Camera"},
    ],
    "skins": [{"joints": [1, 2, 3]}],
    "buffers": [{"byteLength": 0}],
    "bufferViews": [],
    "accessors": [],
    "animations": [],
}
blob = bytearray()

def add_acc(data, comp_type, acc_type, count, normalized=False, stride=None, buf_idx=0, acc_off=0, bv_off=None):
    if bv_off is None:
        while len(blob) % 4:
            blob.append(0)
        bv_off = len(blob)
        blob.extend(data)
    bv = {"buffer": buf_idx, "byteOffset": bv_off, "byteLength": len(data)}
    if stride is not None:
        bv["byteStride"] = stride
    bv_idx = len(doc["bufferViews"])
    doc["bufferViews"].append(bv)
    acc = {"bufferView": bv_idx, "componentType": comp_type, "count": count, "type": acc_type}
    if normalized:
        acc["normalized"] = True
    if acc_off:
        acc["byteOffset"] = acc_off
    idx = len(doc["accessors"])
    doc["accessors"].append(acc)
    return idx

buf1_bytes = struct.pack("<2f", 0.0, 0.5) + struct.pack("<6f", 0.0, 0.0, 0.0, 0.5, 0.25, -0.25)
doc["buffers"].append({"byteLength": len(buf1_bytes), "uri": "data:application/octet-stream;base64," + base64.b64encode(buf1_bytes).decode()})

def pack_strided(items, fmt, stride):
    el_sz = struct.calcsize(fmt)
    assert stride >= el_sz
    out = bytearray()
    for i, it in enumerate(items):
        out.extend(struct.pack(fmt, *it))
        if i + 1 < len(items):
            out.extend(b"\xaa" * (stride - el_sz))
    return bytes(out)

anims = []
jobs = []

# 1. Negative zero in times, translation, rotation, scale
t_nz = add_acc(struct.pack("<3f", -0.0, 0.25, 0.5), 5126, "SCALAR", 3)
p_nz = add_acc(struct.pack("<9f", -0.0, -0.0, 0.0, 0.1, -0.0, -0.2, -0.0, 0.3, -0.0), 5126, "VEC3", 3)
q_nz = add_acc(struct.pack("<12f", -0.0, 0.0, -0.0, 1.0, 0.0, -0.0, 0.1, 0.9949874, -0.0, -0.0, -0.0, -1.0), 5126, "VEC4", 3)
s_nz = add_acc(struct.pack("<9f", -1.0, 1.0, 1.0, -1.2, 0.8, 1.5, -1.0, 1.0, 1.0), 5126, "VEC3", 3)
anims.append({"name": "neg_zero", "samplers": [
    {"input": t_nz, "output": p_nz, "interpolation": "LINEAR"},
    {"input": t_nz, "output": q_nz, "interpolation": "LINEAR"},
    {"input": t_nz, "output": s_nz, "interpolation": "LINEAR"},
], "channels": [
    {"sampler": 0, "target": {"node": 1, "path": "translation"}},
    {"sampler": 1, "target": {"node": 2, "path": "rotation"}},
    {"sampler": 2, "target": {"node": 2, "path": "scale"}},
]})
jobs.append(("neg_zero", True, {}, True, "ok"))

# 2. Single-key clip (count == 1)
t_one = add_acc(struct.pack("<1f", 0.3), 5126, "SCALAR", 1)
p_one = add_acc(struct.pack("<3f", 0.2, -0.3, 0.4), 5126, "VEC3", 1)
q_one = add_acc(struct.pack("<4f", 0.1, 0.2, -0.3, 0.92736185), 5126, "VEC4", 1)
anims.append({"name": "single_key", "samplers": [
    {"input": t_one, "output": p_one, "interpolation": "LINEAR"},
    {"input": t_one, "output": q_one, "interpolation": "LINEAR"},
], "channels": [
    {"sampler": 0, "target": {"node": 1, "path": "translation"}},
    {"sampler": 1, "target": {"node": 3, "path": "rotation"}},
]})
jobs.append(("single_key", False, {}, True, "ok"))

# 3. Duplicate timestamps: interior, leading, trailing
for cname, ts_list in [
    ("dup_mid", [0.0, 0.5, 0.5, 1.0]),
    ("dup_lead", [0.5, 0.5, 1.0]),
    ("dup_trail", [0.0, 0.5, 0.5]),
]:
    nk = len(ts_list)
    ta = add_acc(struct.pack(f"<{nk}f", *ts_list), 5126, "SCALAR", nk)
    pa = add_acc(b"".join(struct.pack("<3f", 0.3 * i, -0.2 * i, 0.1 * i) for i in range(nk)), 5126, "VEC3", nk)
    qa = add_acc(b"".join(struct.pack("<4f", *qnorm((0.1 * i, -0.2 * i, 0.15 * i, 1.0))) for i in range(nk)), 5126, "VEC4", nk)
    anims.append({"name": cname, "samplers": [
        {"input": ta, "output": pa, "interpolation": "LINEAR"},
        {"input": ta, "output": qa, "interpolation": "LINEAR"},
    ], "channels": [
        {"sampler": 0, "target": {"node": 1, "path": "translation"}},
        {"sampler": 1, "target": {"node": 2, "path": "rotation"}},
    ]})
    jobs.append((cname, False, {}, True, "ok"))

# 4. Very short clip (0.001s -> 1 frame) and very long clip (65.0s -> 3900 frames, 62 segments)
t_short = add_acc(struct.pack("<2f", 0.0, 0.001), 5126, "SCALAR", 2)
p_short = add_acc(struct.pack("<6f", 0.0, 0.0, 0.0, 0.2, 0.3, -0.1), 5126, "VEC3", 2)
anims.append({"name": "very_short", "samplers": [{"input": t_short, "output": p_short, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
jobs.append(("very_short", False, {}, True, "ok"))

t_long = add_acc(struct.pack("<4f", 0.0, 20.0, 45.0, 65.0), 5126, "SCALAR", 4)
p_long = add_acc(struct.pack("<12f", 0.0, 0.0, 0.0, 1.5, -0.5, 0.25, -1.0, 0.75, -0.5, 0.0, 0.0, 0.0), 5126, "VEC3", 4)
q_long = add_acc(struct.pack("<16f", 0.0, 0.0, 0.0, 1.0, 0.0, 0.70710677, 0.0, 0.70710677, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0, -1.0), 5126, "VEC4", 4)
anims.append({"name": "very_long", "samplers": [
    {"input": t_long, "output": p_long, "interpolation": "LINEAR"},
    {"input": t_long, "output": q_long, "interpolation": "LINEAR"},
], "channels": [
    {"sampler": 0, "target": {"node": 1, "path": "translation"}},
    {"sampler": 1, "target": {"node": 3, "path": "rotation"}},
]})
jobs.append(("very_long", True, {}, True, "ok"))

# 5. Normalized integers (BYTE 5120 with -128 clamp, UBYTE 5121, SHORT 5122 with -32768 clamp, USHORT 5123) + odd byteStride
t_odd = add_acc(pack_strided([(0.0,), (0.4,), (0.8,)], "<f", 5), 5126, "SCALAR", 3, stride=5)
q_i8 = add_acc(pack_strided([(-128, 0, 0, 127), (0, 90, -90, 90), (127, -128, 0, 0)], "<4b", 5), 5120, "VEC4", 3, normalized=True, stride=5)
p_u8 = add_acc(pack_strided([(0, 128, 255), (64, 192, 32), (255, 0, 127)], "<3B", 5), 5121, "VEC3", 3, normalized=True, stride=5)
q_i16 = add_acc(pack_strided([(-32768, 0, 0, 32767), (10000, -20000, 15000, 20000), (0, -32768, 32767, 0)], "<4h", 17), 5122, "VEC4", 3, normalized=True, stride=17)
p_u16 = add_acc(pack_strided([(0, 32768, 65535), (12345, 54321, 11111), (65535, 0, 32767)], "<3H", 13), 5123, "VEC3", 3, normalized=True, stride=13)
s_odd = add_acc(pack_strided([(1.0, 1.0, 1.0), (0.5, 1.5, -1.2), (1.0, 1.0, 1.0)], "<3f", 13), 5126, "VEC3", 3, stride=13)
anims.append({"name": "Übung 動作 (norm+odd)", "samplers": [
    {"input": t_odd, "output": q_i8, "interpolation": "LINEAR"},
    {"input": t_odd, "output": p_u8, "interpolation": "LINEAR"},
    {"input": t_odd, "output": q_i16, "interpolation": "LINEAR"},
    {"input": t_odd, "output": p_u16, "interpolation": "LINEAR"},
    {"input": t_odd, "output": s_odd, "interpolation": "LINEAR"},
], "channels": [
    {"sampler": 0, "target": {"node": 1, "path": "rotation"}},
    {"sampler": 1, "target": {"node": 1, "path": "translation"}},
    {"sampler": 2, "target": {"node": 2, "path": "rotation"}},
    {"sampler": 3, "target": {"node": 2, "path": "translation"}},
    {"sampler": 4, "target": {"node": 3, "path": "scale"}},
]})
jobs.append(("Übung 動作 (norm+odd)", False, {}, True, "ok"))

# 6. Buffer 1 (data: URI) -> MUST fallback cleanly to Python
t_b1 = add_acc(b"", 5126, "SCALAR", 2, buf_idx=1, bv_off=0)
p_b1 = add_acc(b"", 5126, "VEC3", 2, buf_idx=1, bv_off=8)
anims.append({"name": "buf1_uri", "samplers": [{"input": t_b1, "output": p_b1, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
jobs.append(("buf1_uri", False, {}, True, "fallback"))

# 7. NaN and Infinity in times / values -> MUST fallback cleanly
t_nan = add_acc(struct.pack("<2f", 0.0, float("nan")), 5126, "SCALAR", 2)
t_inf = add_acc(struct.pack("<2f", 0.0, float("inf")), 5126, "SCALAR", 2)
p_nan = add_acc(struct.pack("<6f", 0.0, 0.0, 0.0, float("nan"), 0.0, 0.0), 5126, "VEC3", 2)
p_inf = add_acc(struct.pack("<6f", 0.0, 0.0, 0.0, float("-inf"), 0.0, 0.0), 5126, "VEC3", 2)
anims.append({"name": "nan_time", "samplers": [{"input": t_nan, "output": p_short, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
anims.append({"name": "inf_time", "samplers": [{"input": t_inf, "output": p_short, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
anims.append({"name": "nan_val", "samplers": [{"input": t_short, "output": p_nan, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
anims.append({"name": "inf_val", "samplers": [{"input": t_short, "output": p_inf, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
for nm in ("nan_time", "inf_time", "nan_val", "inf_val"):
    jobs.append((nm, False, {}, True, "fallback"))

# 8. Unsorted / reversed timestamps [1.0, 0.5, 0.0] -> MUST fallback cleanly
t_rev = add_acc(struct.pack("<3f", 1.0, 0.5, 0.0), 5126, "SCALAR", 3)
p_rev = add_acc(struct.pack("<9f", 0.0, 0.0, 0.0, 0.5, 0.2, 0.1, 1.0, -0.3, 0.4), 5126, "VEC3", 3)
anims.append({"name": "unsorted_times", "samplers": [{"input": t_rev, "output": p_rev, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
jobs.append(("unsorted_times", False, {}, True, "fallback"))

# 9. Malformed negative byteOffset / byteStride -> MUST fallback cleanly
t_bad_off = add_acc(struct.pack("<2f", 0.0, 0.5), 5126, "SCALAR", 2, acc_off=-4)
t_bad_stride = add_acc(struct.pack("<2f", 0.0, 0.5), 5126, "SCALAR", 2, stride=-4)
anims.append({"name": "neg_offset", "samplers": [{"input": t_bad_off, "output": p_short, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
anims.append({"name": "neg_stride", "samplers": [{"input": t_bad_stride, "output": p_short, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "translation"}}]})
jobs.append(("neg_offset", False, {}, True, "fallback"))
jobs.append(("neg_stride", False, {}, True, "fallback"))

# 10. Malformed target.node = -1 beside a valid channel -> MUST fallback cleanly
anims.append({"name": "neg_target_node", "samplers": [{"input": t_short, "output": p_short, "interpolation": "LINEAR"}],
              "channels": [
                  {"sampler": 0, "target": {"node": 1, "path": "translation"}},
                  {"sampler": 0, "target": {"node": -1, "path": "translation"}},
              ]})
jobs.append(("neg_target_node", False, {}, True, "fallback"))

# 11. Empty channels, non-joint animated node, and u32 (5125) rotation accessor -> MUST fallback cleanly
anims.append({"name": "empty_chans", "samplers": [], "channels": []})
anims.append({"name": "non_joint_cam", "samplers": [{"input": t_short, "output": p_short, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 4, "path": "translation"}}]})
q_u32 = add_acc(struct.pack("<8I", 3_000_000_000, 1, 1, 0, 0, 1, 1, 3_000_000_000), 5125, "VEC4", 2)
anims.append({"name": "u32_rot", "samplers": [{"input": t_short, "output": q_u32, "interpolation": "LINEAR"}],
              "channels": [{"sampler": 0, "target": {"node": 1, "path": "rotation"}}]})
# Whole-number tolerances (0, 1 without decimal point) mixed with floats must match Python byte-for-byte
jobs.append(("neg_zero", False, {"rotation": 0, "position": 0.0002, "scale": 1}, True, "ok"))
jobs.append(("empty_chans", False, {}, True, "fallback"))
jobs.append(("non_joint_cam", False, {}, True, "fallback"))
jobs.append(("u32_rot", False, {}, True, "fallback"))

doc["animations"] = anims
doc["buffers"][0]["byteLength"] = len(blob)
nasty_glb = out_dir / "nasty.glb"
write_glb(nasty_glb, doc, blob)
ndoc = Doc(nasty_glb)
nsk = K.from_gltf(ndoc)

req = build_req(nasty_glb, ndoc, nsk, None, [(n, l, t, s) for n, l, t, s, _ in jobs], threads=4)
(out_dir / "nasty.req").write_bytes(req)
expected = []
for i, (anim_name, loop, tol, supported, want) in enumerate(jobs):
    if want == "fallback":
        expected.append({"expect": "fallback", "name": anim_name})
        continue
    raw, info, _, _ = C.make_clip(ndoc, anim_name, nsk, None, loop=loop, tolerance=tol, root_motion=None)
    raw_file = f"nasty.{i}.bin"
    (out_dir / raw_file).write_bytes(raw)
    info["duration_bits"] = struct.unpack("<Q", struct.pack("<d", info["duration"]))[0]
    expected.append({"expect": "ok", "name": anim_name, "raw": raw_file, "info": info})
(out_dir / "nasty.json").write_text(json.dumps(expected))
"#;

#[test]
fn nasty_inputs_match_python_or_refuse_cleanly() {
    let Some((py, py_ver)) = find_python() else {
        eprintln!("cook_clips: skipped (no Python >= 3.10 on PATH or KILN_PYTHON)");
        return;
    };
    let dir = std::env::temp_dir().join(format!("kiln-cook-clips-nasty-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    let status = Command::new(&py)
        .args(["-I", "-c", PY_NASTY])
        .arg(repo_root())
        .arg(&dir)
        .output()
        .expect("run python nasty fixture generator");
    assert!(
        status.status.success(),
        "python nasty fixture generator failed:\n{}\n{}",
        String::from_utf8_lossy(&status.stdout),
        String::from_utf8_lossy(&status.stderr)
    );

    run_case(&dir, "nasty", py_ver);
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn untrusted_glb_and_huge_counts_never_panic_or_oom() {
    use kiln_manage::cookclips::glb::Glb;

    let dir = std::env::temp_dir().join(format!("kiln-cook-clips-sec-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    // 1. Forged GLB header total = 0xFFFF_FFFF on a 64-byte file
    let mut forged_total = Vec::new();
    forged_total.extend_from_slice(b"glTF");
    forged_total.extend_from_slice(&2u32.to_le_bytes());
    forged_total.extend_from_slice(&u32::MAX.to_le_bytes());
    forged_total.extend_from_slice(&[0u8; 52]);
    let p1 = dir.join("forged_total.glb");
    std::fs::write(&p1, &forged_total).unwrap();
    assert!(Glb::read(&p1).is_none());

    // 2. Forged JSON chunk length = 0xFFFF_FFFF
    let mut forged_chunk = Vec::new();
    forged_chunk.extend_from_slice(b"glTF");
    forged_chunk.extend_from_slice(&2u32.to_le_bytes());
    forged_chunk.extend_from_slice(&64u32.to_le_bytes());
    forged_chunk.extend_from_slice(&u32::MAX.to_le_bytes());
    forged_chunk.extend_from_slice(&0x4E4F534Au32.to_le_bytes());
    forged_chunk.extend_from_slice(&[0u8; 44]);
    let p2 = dir.join("forged_chunk.glb");
    std::fs::write(&p2, &forged_chunk).unwrap();
    assert!(Glb::read(&p2).is_none());

    // 3. BufferView-less accessor with huge count (10_000_000 VEC4 = 320 MB) must be refused without allocating!
    let json_doc = serde_json::json!({
        "asset": { "version": "2.0" },
        "accessors": [
            { "componentType": 5126, "count": 10_000_000, "type": "VEC4" }
        ]
    });
    let mut js = serde_json::to_vec(&json_doc).unwrap();
    while js.len() % 4 != 0 {
        js.push(b' ');
    }
    let total = (12 + 8 + js.len()) as u32;
    let mut sparse_bomb = Vec::new();
    sparse_bomb.extend_from_slice(b"glTF");
    sparse_bomb.extend_from_slice(&2u32.to_le_bytes());
    sparse_bomb.extend_from_slice(&total.to_le_bytes());
    sparse_bomb.extend_from_slice(&(js.len() as u32).to_le_bytes());
    sparse_bomb.extend_from_slice(&0x4E4F534Au32.to_le_bytes());
    sparse_bomb.extend_from_slice(&js);
    let g = Glb::from_bytes(&sparse_bomb).expect("valid minimal GLB header");
    assert!(g.accessor(0, 4).is_none(), "huge bufferView-less accessor must be refused without allocating 320 MB");

    // 4. Two channels that move the same part of the same joint, which glTF forbids: were both read, thousands of them
    // with their own times over one stretch of the file would all stay in memory. Python makes such a clip.
    let two = |second: &str| {
        let channel = |path: &str, sampler: u32| serde_json::json!({ "sampler": sampler, "target": { "node": 0, "path": path } });
        let doc = serde_json::json!({
            "asset": { "version": "2.0" },
            "buffers": [{ "byteLength": 32 }],
            "bufferViews": [{ "buffer": 0, "byteLength": 8 }, { "buffer": 0, "byteOffset": 8, "byteLength": 24 }],
            "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 2, "type": "SCALAR" },
                { "bufferView": 1, "componentType": 5126, "count": 2, "type": "VEC3" },
                { "bufferView": 0, "componentType": 5126, "count": 2, "type": "SCALAR" }
            ],
            "animations": [{ "name": "A", "samplers": [{ "input": 0, "output": 1 }, { "input": 2, "output": 1 }],
                             "channels": [channel("translation", 0), channel(second, 1)] }]
        });
        let mut js = serde_json::to_vec(&doc).unwrap();
        js.resize(js.len().next_multiple_of(4), b' ');
        let mut glb = b"glTF".to_vec();
        for n in [2, (12 + 8 + js.len() + 8 + 32) as u32, js.len() as u32, 0x4E4F534A] {
            glb.extend_from_slice(&n.to_le_bytes());
        }
        glb.extend_from_slice(&js);
        for n in [32u32, 0x004E4942] {
            glb.extend_from_slice(&n.to_le_bytes());
        }
        for x in [0.0f32, 1.0, 1.0, 2.0, 3.0, 4.0, 5.0, 6.0] {
            glb.extend_from_slice(&x.to_le_bytes());
        }
        Glb::from_bytes(&glb).expect("a valid file").animation_channels("A").is_some()
    };
    assert!(two("scale"));
    assert!(!two("translation"), "the same part of the same joint twice must be left to Python");

    // 5. Writer error (broken pipe mid-stream) cancels workers cleanly and returns Err without hanging.
    struct FailingWriter(usize);
    impl std::io::Write for FailingWriter {
        fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
            if self.0 == 0 {
                return Err(std::io::Error::new(std::io::ErrorKind::BrokenPipe, "closed"));
            }
            let take = buf.len().min(self.0);
            self.0 -= take;
            Ok(take)
        }
        fn flush(&mut self) -> std::io::Result<()> { Ok(()) }
    }
    let mut req = Vec::new();
    req.extend_from_slice(b"KCC1");
    req.extend_from_slice(&4u32.to_le_bytes());
    let ps = p1.to_str().unwrap().as_bytes();
    req.extend_from_slice(&(ps.len() as u32).to_le_bytes());
    req.extend_from_slice(ps);
    req.extend_from_slice(&1u64.to_le_bytes());
    req.extend_from_slice(&1u32.to_le_bytes());
    req.extend_from_slice(&0xFFFFu16.to_le_bytes());
    for v in [0.0f64, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 1.0, 1.0, 1.0] {
        req.extend_from_slice(&v.to_le_bytes());
    }
    req.extend_from_slice(&0i32.to_le_bytes());
    for v in [0.0f64, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 1.0, 1.0, 1.0] {
        req.extend_from_slice(&v.to_le_bytes());
    }
    req.push(0); // above = None
    req.push(0); // retarget = None
    req.extend_from_slice(&20u32.to_le_bytes());
    for _ in 0..20 {
        req.extend_from_slice(&1u32.to_le_bytes());
        req.extend_from_slice(b"A");
        req.push(2u8);
        req.extend_from_slice(&0.0005f64.to_le_bytes());
        req.extend_from_slice(&0.0002f64.to_le_bytes());
        req.extend_from_slice(&0.0005f64.to_le_bytes());
    }
    assert!(run_request(Cursor::new(&req), FailingWriter(4)).is_err());

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn fifty_mb_pipe_stream_succeeds_in_order() {
    let dir = std::env::temp_dir().join(format!("kiln-cook-clips-50mb-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    let n_joints = 20usize;
    let n_keys = 120usize;
    let mut bin = Vec::new();
    let mut bvs = Vec::new();
    let mut accs = Vec::new();
    let mut add_acc = |data: &[u8], comp_type: u32, ty: &str, count: usize| -> usize {
        while bin.len() % 4 != 0 {
            bin.push(0);
        }
        let off = bin.len();
        bin.extend_from_slice(data);
        let bv_i = bvs.len();
        bvs.push(serde_json::json!({"buffer": 0, "byteOffset": off, "byteLength": data.len()}));
        let a_i = accs.len();
        accs.push(serde_json::json!({"bufferView": bv_i, "componentType": comp_type, "count": count, "type": ty}));
        a_i
    };
    let mut times_b = Vec::with_capacity(n_keys * 4);
    for k in 0..n_keys {
        times_b.extend_from_slice(&((k as f32) * (20.0 / (n_keys - 1) as f32)).to_le_bytes());
    }
    let t_acc = add_acc(&times_b, 5126, "SCALAR", n_keys);
    let mut samplers = Vec::new();
    let mut channels = Vec::new();
    for j in 0..n_joints {
        let mut p_b = Vec::with_capacity(n_keys * 12);
        let mut q_b = Vec::with_capacity(n_keys * 16);
        for k in 0..n_keys {
            let ph = (k as f64) * 0.7 + (j as f64) * 0.3;
            p_b.extend_from_slice(&(ph.sin() as f32).to_le_bytes());
            p_b.extend_from_slice(&((ph * 1.3).cos() as f32).to_le_bytes());
            p_b.extend_from_slice(&((ph * 0.5).sin() as f32).to_le_bytes());
            let a = (ph * 0.5).sin() * 0.6;
            let q = [a.sin() as f32, 0.0f32, 0.0f32, a.cos() as f32];
            for c in q {
                q_b.extend_from_slice(&c.to_le_bytes());
            }
        }
        let p_acc = add_acc(&p_b, 5126, "VEC3", n_keys);
        let q_acc = add_acc(&q_b, 5126, "VEC4", n_keys);
        let sp = samplers.len();
        samplers.push(serde_json::json!({"input": t_acc, "output": p_acc, "interpolation": "LINEAR"}));
        channels.push(serde_json::json!({"sampler": sp, "target": {"node": j, "path": "translation"}}));
        let sq = samplers.len();
        samplers.push(serde_json::json!({"input": t_acc, "output": q_acc, "interpolation": "LINEAR"}));
        channels.push(serde_json::json!({"sampler": sq, "target": {"node": j, "path": "rotation"}}));
    }
    let nodes: Vec<_> = (0..n_joints)
        .map(|j| {
            if j + 1 < n_joints {
                serde_json::json!({"name": format!("j{j}"), "children": [j + 1]})
            } else {
                serde_json::json!({"name": format!("j{j}")})
            }
        })
        .collect();
    let doc = serde_json::json!({
        "asset": {"version": "2.0"},
        "nodes": nodes,
        "buffers": [{"byteLength": bin.len()}],
        "bufferViews": bvs,
        "accessors": accs,
        "animations": [{"name": "Big", "samplers": samplers, "channels": channels}],
    });
    let mut js = serde_json::to_vec(&doc).unwrap();
    while js.len() % 4 != 0 {
        js.push(b' ');
    }
    while bin.len() % 4 != 0 {
        bin.push(0);
    }
    let total = (12 + 8 + js.len() + 8 + bin.len()) as u32;
    let glb_path = dir.join("big.glb");
    let mut raw_glb = Vec::with_capacity(total as usize);
    raw_glb.extend_from_slice(b"glTF");
    raw_glb.extend_from_slice(&2u32.to_le_bytes());
    raw_glb.extend_from_slice(&total.to_le_bytes());
    raw_glb.extend_from_slice(&(js.len() as u32).to_le_bytes());
    raw_glb.extend_from_slice(&0x4E4F534Au32.to_le_bytes());
    raw_glb.extend_from_slice(&js);
    raw_glb.extend_from_slice(&(bin.len() as u32).to_le_bytes());
    raw_glb.extend_from_slice(&0x004E4942u32.to_le_bytes());
    raw_glb.extend_from_slice(&bin);
    std::fs::write(&glb_path, &raw_glb).unwrap();

    let build_req = |threads: u32, job_count: usize| -> Vec<u8> {
        let mut req = Vec::new();
        req.extend_from_slice(b"KCC1");
        req.extend_from_slice(&threads.to_le_bytes());
        let ps = glb_path.to_str().unwrap().as_bytes();
        req.extend_from_slice(&(ps.len() as u32).to_le_bytes());
        req.extend_from_slice(ps);
        req.extend_from_slice(&0x1234_5678_9abc_def0u64.to_le_bytes());
        req.extend_from_slice(&(n_joints as u32).to_le_bytes());
        for j in 0..n_joints {
            let par: u16 = if j == 0 { 0xFFFF } else { (j - 1) as u16 };
            req.extend_from_slice(&par.to_le_bytes());
        }
        let id_trs = [0.0f64, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 1.0, 1.0, 1.0];
        for _ in 0..n_joints {
            for v in id_trs {
                req.extend_from_slice(&v.to_le_bytes());
            }
        }
        for j in 0..n_joints {
            req.extend_from_slice(&(j as i32).to_le_bytes());
        }
        for _ in 0..n_joints {
            for v in id_trs {
                req.extend_from_slice(&v.to_le_bytes());
            }
        }
        for _ in 0..n_joints {
            req.push(0);
        }
        req.push(0);
        req.extend_from_slice(&(job_count as u32).to_le_bytes());
        for _ in 0..job_count {
            req.extend_from_slice(&3u32.to_le_bytes());
            req.extend_from_slice(b"Big");
            req.push(2u8);
            req.extend_from_slice(&0.0005f64.to_le_bytes());
            req.extend_from_slice(&0.0002f64.to_le_bytes());
            req.extend_from_slice(&0.0005f64.to_le_bytes());
        }
        req
    };

    let mut probe_out = Vec::new();
    run_request(Cursor::new(build_req(1, 1)), &mut probe_out).unwrap();
    let one_len = probe_out.len();
    assert!(one_len > 100_000, "expected large clip (>100 KB), got {one_len} B");
    let count = (52 * 1024 * 1024 / one_len) + 1;

    let mut out_big = Vec::new();
    run_request(Cursor::new(build_req(4, count)), &mut out_big).unwrap();
    assert!(out_big.len() > 50 * 1024 * 1024, "expected >50 MB stream, got {} B", out_big.len());
    let parsed = parse_response(&out_big, count);
    let first = parsed[0].as_ref().expect("clip 0 ok");
    for (i, item) in parsed.iter().enumerate() {
        assert_eq!(item.as_ref(), Some(first), "clip {i} in >50 MB stream differs");
    }

    let _ = std::fs::remove_dir_all(&dir);
}
