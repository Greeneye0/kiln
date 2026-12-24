// SPDX-License-Identifier: MIT
//! Sample, retarget, fit keys, encode `keen::JointAnimation`, and check errors against the source frames.
//!
//! Matches `tools/animcook/anicook/{clips,retarget}.py` and `tools/kfc/kfc/anim.py` to the last bit.
//! Any clip with an unsupported feature or error condition returns `None` so Python handles it and
//! reports the exact Python result or error.

use std::collections::{HashMap, HashSet};

use super::glb::{Glb, Track};
use super::num::{
    FPS, ORIENT_TANGENT_SCALE, ORIENT_VALUE_SCALE, Quat, SEG_FRAMES, Trs, V3, clamp16, compose, dot4,
    hermite, hermite_basis, or1, qdeg, qinv, qmul, qnorm, qrot, to_game,
};

pub const ROOT: u16 = 0xFFFF;
/// Upper bound on `(frames + 1) * joints` cooked in parallel workers (prevents a tiny synthetic GLB with huge
/// timestamps from allocating gigabytes across threads; larger clips fall back cleanly to Python).
const MAX_JOINT_FRAMES: usize = 4_000_000;

pub struct Skel {
    pub parents: Vec<u16>,
    pub rest: Vec<Trs>,
    pub order: Vec<usize>,
}

impl Skel {
    /// Validate skeleton parents and compute parents-first DFS order matching `retarget.py:_order`.
    pub fn new(parents: Vec<u16>, rest: Vec<Trs>) -> Option<Skel> {
        let n = parents.len();
        if n == 0 || n != rest.len() || n > u16::MAX as usize {
            return None;
        }
        for (j, &p) in parents.iter().enumerate() {
            if p != ROOT && (p as usize >= n || p as usize == j) {
                return None;
            }
        }
        let order = if parents.iter().enumerate().all(|(j, &p)| p == ROOT || (p as usize) < j) {
            (0..n).collect()
        } else {
            let mut kids: HashMap<u16, Vec<usize>> = HashMap::new();
            for (j, &p) in parents.iter().enumerate() {
                kids.entry(p).or_default().push(j);
            }
            let mut out = Vec::with_capacity(n);
            let mut stack: Vec<usize> = kids.get(&ROOT).map(|v| v.iter().copied().rev().collect()).unwrap_or_default();
            while let Some(j) = stack.pop() {
                out.push(j);
                if let Some(ch) = kids.get(&(j as u16)) {
                    stack.extend(ch.iter().copied().rev());
                }
            }
            if out.len() != n {
                return None;
            }
            out
        };
        Some(Skel { parents, rest, order })
    }
}

pub struct RetargetPlan {
    pub dst: Skel,
    pub pairs: Vec<Option<usize>>,
    pub translate: Vec<bool>,
    pub scale: f64,
    pub ref_poses: Vec<Trs>,
    pub dst_rest: Vec<Trs>,
}

pub struct StepContext {
    pub glb: Glb,
    pub src: Skel,
    pub retarget: Option<RetargetPlan>,
    pub node_of: Vec<Option<usize>>,
    pub node_set: HashSet<usize>,
    pub rest: Vec<Trs>,
    pub above: Vec<Option<Trs>>,
    pub hierarchy_hash: u64,
}

pub struct ClipJob {
    pub animation: String,
    pub is_loop: bool,
    pub supported: bool,
    pub rot_tol: f64,
    pub pos_tol: f64,
    pub scale_tol: f64,
}

pub struct ClipOut {
    pub raw: Vec<u8>,
    pub frames: u32,
    pub duration: f64,
    pub is_loop: bool,
    pub segments: u32,
    pub keys: u32,
    pub err_rot_deg: f64,
    pub err_pos: f64,
    pub err_scale: f64,
    pub warnings: Vec<String>,
}

/// One frame per joint: `(rotation, position, scale)`.
type Frame = Vec<(Quat, V3, V3)>;

fn finite_v3(v: &V3) -> bool {
    v[0].is_finite() && v[1].is_finite() && v[2].is_finite()
}

fn finite_q(q: &Quat) -> bool {
    q[0].is_finite() && q[1].is_finite() && q[2].is_finite() && q[3].is_finite()
}

fn finite_trs(t: &Trs) -> bool {
    finite_v3(&t.0) && finite_q(&t.1) && finite_v3(&t.2)
}

fn model_space(s: &Skel, f: &Frame) -> Option<Vec<Trs>> {
    let n = s.rest.len();
    if f.len() != n {
        return None;
    }
    let mut out: Vec<Option<Trs>> = vec![None; n];
    for &j in &s.order {
        let (rq, pos, scl) = f[j];
        if !finite_q(&rq) || !finite_v3(&pos) || !finite_v3(&scl) {
            return None;
        }
        let norm = dot4(&rq, &rq);
        if !norm.is_finite() || norm < 1e-12 || scl.iter().any(|x| x.abs() < 1e-12) {
            return None;
        }
        let local = (pos, qnorm(&rq), scl);
        let p = s.parents[j];
        let g = if p == ROOT { local } else { compose(&out[p as usize]?, &local) };
        if !finite_trs(&g) || g.2.iter().any(|x| x.abs() < 1e-12) {
            return None;
        }
        out[j] = Some(g);
    }
    out.into_iter().collect()
}

fn retarget_frame(p: &RetargetPlan, src: &Skel, f: &Frame) -> Option<Frame> {
    let gs = model_space(src, f)?;
    let n = p.dst.rest.len();
    let mut glob: Vec<Option<Trs>> = vec![None; n];
    let mut out: Vec<Option<(Quat, V3, V3)>> = vec![None; n];
    for &j in &p.dst.order {
        let (rt, rq, rs) = p.dst.rest[j];
        let par = p.dst.parents[j];
        let (pt, pq, ps) = if par == ROOT {
            ([0.0; 3], [0.0, 0.0, 0.0, 1.0], [1.0; 3])
        } else {
            glob[par as usize]?
        };
        let lq = match p.pairs[j] {
            Some(s) => {
                let gq = qnorm(&qmul(&qmul(&gs[s].1, &qinv(&p.ref_poses[s].1)), &p.dst_rest[j].1));
                qnorm(&qmul(&qinv(&pq), &gq))
            }
            None => rq,
        };
        let lt = if p.translate[j] {
            let s = p.pairs[j]?;
            let (rp, sp, cur) = (p.dst_rest[j].0, p.ref_poses[s].0, gs[s].0);
            let want: V3 = [
                rp[0] + p.scale * (cur[0] - sp[0]),
                rp[1] + p.scale * (cur[1] - sp[1]),
                rp[2] + p.scale * (cur[2] - sp[2]),
            ];
            let d = qrot(&qinv(&pq), &[want[0] - pt[0], want[1] - pt[1], want[2] - pt[2]]);
            if ps.iter().any(|v| v.abs() < 1e-12) {
                return None;
            }
            [d[0] / ps[0], d[1] / ps[1], d[2] / ps[2]]
        } else {
            rt
        };
        let g = compose(&(pt, pq, ps), &(lt, lq, rs));
        if !finite_trs(&g) {
            return None;
        }
        glob[j] = Some(g);
        out[j] = Some((lq, lt, rs));
    }
    out.into_iter().collect()
}

enum Kind {
    Default,
    Constant([i16; 4]),
    Animated(u64, Vec<([i16; 4], [i16; 4])>),
}

struct Chan {
    kinds: Vec<Kind>,
}

struct Seg {
    start: usize,
    ch: [Chan; 3],
}

/// The frame of `(a, b)` that is farthest off its Hermite curve (first of equals); `None` if all are within `tol`.
fn worst_between(v: &[Quat], t: &[Quat], a: usize, b: usize, n: usize, tol: f64) -> Option<(f64, usize)> {
    let dt = (b - a) as f64;
    let mut e = tol;
    let mut at = None;
    for f in a + 1..b {
        let ba = hermite_basis((f - a) as f64 / dt);
        let mut w = 0.0f64;
        for c in 0..n {
            let x = (hermite(v[a][c], t[a][c], v[b][c], t[b][c], &ba, dt) - v[f][c]).abs();
            if x > w {
                w = x;
            }
        }
        if w > e {
            e = w;
            at = Some(f);
        }
    }
    at.map(|f| (e, f))
}

fn fit_channel(
    tracks: &[Vec<Quat>],
    tans: &[Vec<Quat>],
    dflt: &[Quat],
    tol: f64,
    vs: f64,
    ts: f64,
    n: usize,
    quat: bool,
    start: usize,
    end: usize,
) -> Option<Chan> {
    let mut kinds = Vec::with_capacity(tracks.len());
    for (j, v) in tracks.iter().enumerate() {
        let vals = &v[start..=end];
        let dv = dflt[j];
        let sign = if quat && dot4(&vals[0], &dv) < 0.0 { -1.0 } else { 1.0 };
        if vals.iter().all(|x| (0..n).all(|k| (x[k] - sign * dv[k]).abs() <= tol)) {
            kinds.push(Kind::Default);
            continue;
        }
        let first = vals[0];
        if vals.iter().all(|x| (0..n).all(|k| (x[k] - first[k]).abs() <= tol)) {
            let mut c = [0i16; 4];
            for k in 0..n {
                c[k] = clamp16(first[k] / vs)?;
            }
            kinds.push(Kind::Constant(c));
            continue;
        }
        let t = &tans[j];
        let mut spans = vec![(start, end, worst_between(v, t, start, end, n, tol))];
        loop {
            let mut best: Option<(usize, f64, usize)> = None;
            for (i, s) in spans.iter().enumerate() {
                if let Some((e, f)) = s.2 {
                    if best.is_none_or(|b| e > b.1) {
                        best = Some((i, e, f));
                    }
                }
            }
            let Some((i, _, f)) = best else { break };
            let (a, b, _) = spans[i];
            spans[i] = (a, f, worst_between(v, t, a, f, n, tol));
            spans.insert(i + 1, (f, b, worst_between(v, t, f, b, n, tol)));
        }
        let mut mask = 0u64;
        let mut keys = Vec::with_capacity(spans.len() + 1);
        for f in spans.iter().map(|s| s.0).chain([end]) {
            mask |= 1u64 << (f - start);
            let mut kv = [0i16; 4];
            let mut kt = [0i16; 4];
            for k in 0..n {
                kv[k] = clamp16(v[f][k] / vs)?;
                kt[k] = clamp16(t[f][k] / ts)?;
            }
            keys.push((kv, kt));
        }
        kinds.push(Kind::Animated(mask, keys));
    }
    Some(Chan { kinds })
}

fn write_channel(w: &mut Vec<u8>, ch: &Chan, n: usize) -> (u16, u16) {
    let (mut an, mut co) = (0u16, 0u16);
    for k in &ch.kinds {
        if let Kind::Animated(m, _) = k {
            w.extend_from_slice(&m.to_le_bytes());
            an += 1;
        }
    }
    let put = |w: &mut Vec<u8>, v: &[i16; 4]| {
        for x in &v[..n] {
            w.extend_from_slice(&x.to_le_bytes());
        }
    };
    for (j, k) in ch.kinds.iter().enumerate() {
        if let Kind::Animated(_, keys) = k {
            w.extend_from_slice(&(j as u16).to_le_bytes());
            for (v, t) in keys {
                put(w, v);
                put(w, t);
            }
        }
    }
    for (j, k) in ch.kinds.iter().enumerate() {
        if let Kind::Constant(v) = k {
            w.extend_from_slice(&(j as u16).to_le_bytes());
            put(w, v);
            co += 1;
        }
    }
    let defaults: Vec<u16> = ch
        .kinds
        .iter()
        .enumerate()
        .filter(|(_, k)| matches!(k, Kind::Default))
        .map(|(j, _)| j as u16)
        .collect();
    w.extend_from_slice(&(defaults.len() as u16).to_le_bytes());
    for j in defaults {
        w.extend_from_slice(&j.to_le_bytes());
    }
    while !w.len().is_multiple_of(8) {
        w.push(0);
    }
    (an + co, an)
}

/// Cook one clip of `ctx`. Returns `None` for any unsupported or invalid clip so Python makes it.
pub fn cook_one(ctx: &StepContext, job: &ClipJob) -> Option<ClipOut> {
    if !job.supported || !job.rot_tol.is_finite() || !job.pos_tol.is_finite() || !job.scale_tol.is_finite() {
        return None;
    }
    let chans = ctx.glb.animation_channels(&job.animation)?;
    // Every animated node must belong to the skeleton (otherwise Python raises ClipError).
    if chans.keys().any(|node| !ctx.node_set.contains(node)) {
        return None;
    }
    let mut t0 = f64::INFINITY;
    let mut t1 = f64::NEG_INFINITY;
    for arr in chans.values() {
        for tr in arr.iter().flatten() {
            let first = tr.times[0];
            let last = *tr.times.last()?;
            t0 = t0.min(first).min(last);
            t1 = t1.max(first).max(last);
        }
    }
    if !t0.is_finite() || !t1.is_finite() {
        return None;
    }
    let n_f = ((t1 - t0) * FPS).round_ties_even().max(1.0);
    // frame_count and segment end (start + SEG_FRAMES) are stored as u16 in keen::JointAnimation
    if !n_f.is_finite() || n_f > (u16::MAX as usize - SEG_FRAMES) as f64 {
        return None;
    }
    let n = n_f as usize;
    let max_joints = ctx.src.rest.len().max(ctx.retarget.as_ref().map_or(0, |p| p.dst.rest.len()));
    if n.checked_add(1)?.checked_mul(max_joints)? > MAX_JOINT_FRAMES {
        return None;
    }

    let tracks_of: Vec<Option<&[Option<Track>; 3]>> = ctx.node_of.iter().map(|x| x.and_then(|node| chans.get(&node))).collect();
    let mut frames = Vec::with_capacity(n + 1);
    for f in 0..=n {
        let t = t0 + (t1 - t0) * f as f64 / n as f64;
        let fr: Frame = ctx
            .node_of
            .iter()
            .enumerate()
            .map(|(j, node)| {
                if node.is_none() {
                    let r = &ctx.src.rest[j];
                    if !finite_trs(r) {
                        return None;
                    }
                    return Some((r.1, r.0, r.2));
                }
                let mut x = ctx.rest[j];
                if let Some(ch) = tracks_of[j] {
                    if let Some(tr) = &ch[0] {
                        let v = tr.eval(t);
                        x.0 = [v[0], v[1], v[2]];
                    }
                    if let Some(tr) = &ch[1] {
                        x.1 = tr.eval(t);
                    }
                    if let Some(tr) = &ch[2] {
                        let v = tr.eval(t);
                        x.2 = [v[0], v[1], v[2]];
                    }
                }
                if let Some(ab) = &ctx.above[j] {
                    x = compose(ab, &x);
                }
                let g = to_game(&x);
                if !finite_trs(&g) {
                    return None;
                }
                Some((g.1, g.0, g.2))
            })
            .collect::<Option<Frame>>()?;
        let fr = match &ctx.retarget {
            Some(plan) => retarget_frame(plan, &ctx.src, &fr)?,
            None => fr,
        };
        frames.push(fr);
    }

    let sk = ctx.retarget.as_ref().map_or(&ctx.src, |p| &p.dst);
    let joints = sk.rest.len();
    let mut warnings = Vec::new();
    if job.is_loop {
        let (a, b) = (&frames[0], &frames[n]);
        let mut w = 0.0f64;
        let mut wp = 0.0f64;
        for j in 0..joints {
            w = w.max(qdeg(&a[j].0, &b[j].0));
            for k in 0..3 {
                wp = wp.max((a[j].1[k] - b[j].1[k]).abs());
            }
        }
        if w > 2.0 || wp > 0.02 {
            warnings.push(format!(
                "loops, but its last frame differs from its first by {w:.1} deg / {wp:.3} m: it will pop at the seam"
            ));
        }
    }

    let q4 = |v: &V3| [v[0], v[1], v[2], 0.0];
    let mut rots: Vec<Vec<Quat>> = (0..joints).map(|j| frames.iter().map(|f| f[j].0).collect()).collect();
    for tr in &mut rots {
        for i in 1..tr.len() {
            if dot4(&tr[i - 1], &tr[i]) < 0.0 {
                tr[i] = tr[i].map(|x| -x);
            }
        }
    }
    let poss: Vec<Vec<Quat>> = (0..joints).map(|j| frames.iter().map(|f| q4(&f[j].1)).collect()).collect();
    let scls: Vec<Vec<Quat>> = (0..joints).map(|j| frames.iter().map(|f| q4(&f[j].2)).collect()).collect();

    let tangents = |v: &[Vec<Quat>]| -> Vec<Vec<Quat>> {
        v.iter()
            .map(|t| {
                (0..=n)
                    .map(|i| {
                        let (l, h) = (i.saturating_sub(1), (i + 1).min(n));
                        let d = (h - l).max(1) as f64;
                        std::array::from_fn(|k| (t[h][k] - t[l][k]) / d)
                    })
                    .collect()
            })
            .collect()
    };
    let (rt, pt, st) = (tangents(&rots), tangents(&poss), tangents(&scls));

    let maxabs = |v: &[Vec<Quat>]| -> Option<f64> {
        let mut m = 0.0f64;
        for t in v {
            for f in t {
                for &x in &f[..3] {
                    if !x.is_finite() {
                        return None;
                    }
                    let ax = x.abs();
                    if ax > m {
                        m = ax;
                    }
                }
            }
        }
        Some(or1(m) / 32767.0)
    };
    let (pf, ptf, sf) = (maxabs(&poss)?, maxabs(&pt)?, maxabs(&scls)?);
    let dq: Vec<Quat> = sk.rest.iter().map(|r| r.1).collect();
    let dp: Vec<Quat> = sk.rest.iter().map(|r| q4(&r.0)).collect();
    let ds: Vec<Quat> = sk.rest.iter().map(|r| q4(&r.2)).collect();

    let mut segs = Vec::new();
    let mut start = 0usize;
    while start < n || segs.is_empty() {
        let end = (start + SEG_FRAMES).min(n);
        segs.push(Seg {
            start,
            ch: [
                fit_channel(&rots, &rt, &dq, job.rot_tol, ORIENT_VALUE_SCALE, ORIENT_TANGENT_SCALE, 4, true, start, end)?,
                fit_channel(&poss, &pt, &dp, job.pos_tol, pf, ptf, 3, false, start, end)?,
                fit_channel(&scls, &st, &ds, job.scale_tol, sf, ORIENT_TANGENT_SCALE, 3, false, start, end)?,
            ],
        });
        start += SEG_FRAMES;
    }

    let mut hdr = Vec::with_capacity(segs.len() * 20);
    let mut data = Vec::new();
    for s in &segs {
        let off = u32::try_from(data.len()).ok()?;
        hdr.extend_from_slice(&off.to_le_bytes());
        hdr.extend_from_slice(&(s.start as u16).to_le_bytes());
        hdr.extend_from_slice(&((s.start + SEG_FRAMES) as u16).to_le_bytes());
        for (i, c) in s.ch.iter().enumerate() {
            let (u, a) = write_channel(&mut data, c, if i == 0 { 4 } else { 3 });
            hdr.extend_from_slice(&u.to_le_bytes());
            hdr.extend_from_slice(&a.to_le_bytes());
        }
    }
    data.resize((data.len() + 31) & !15, 0);

    let mut raw = vec![0u8; 48];
    raw[0..8].copy_from_slice(&ctx.hierarchy_hash.to_le_bytes());
    let (pf32, pt32, sf32) = (pf as f32, ptf as f32, sf as f32);
    if !pf32.is_finite() || !pt32.is_finite() || !sf32.is_finite() {
        return None;
    }
    raw[8..12].copy_from_slice(&pf32.to_le_bytes());
    raw[12..16].copy_from_slice(&pt32.to_le_bytes());
    raw[16..20].copy_from_slice(&sf32.to_le_bytes());
    let dat = (48 + hdr.len() + 15) & !15;
    let put_i32 = |buf: &mut [u8], o: usize, x: usize| -> Option<()> {
        let v = i32::try_from(x).ok()?;
        buf[o..o + 4].copy_from_slice(&v.to_le_bytes());
        Some(())
    };
    let put_u32 = |buf: &mut [u8], o: usize, x: usize| -> Option<()> {
        let v = u32::try_from(x).ok()?;
        buf[o..o + 4].copy_from_slice(&v.to_le_bytes());
        Some(())
    };
    put_i32(&mut raw, 0x14, 48 - 0x14)?;
    put_u32(&mut raw, 0x18, segs.len())?;
    put_i32(&mut raw, 0x1c, dat - 0x1c)?;
    put_u32(&mut raw, 0x20, data.len() / 16)?;
    for (o, x) in [(0x24, 60usize), (0x26, n), (0x28, joints), (0x2a, usize::from(job.is_loop))] {
        raw[o..o + 2].copy_from_slice(&(x as u16).to_le_bytes());
    }
    raw.extend_from_slice(&hdr);
    raw.resize(dat, 0);
    raw.extend_from_slice(&data);

    // check_clip: sample the quantized clip at every frame with the game's arithmetic against the source frames.
    let (mut ed, mut ep, mut es, mut keys) = (0.0f64, 0.0f64, 0.0f64, 0usize);
    let scales = [(ORIENT_VALUE_SCALE, ORIENT_TANGENT_SCALE), (pf32 as f64, pt32 as f64), (sf32 as f64, ORIENT_TANGENT_SCALE)];
    let masks: Vec<Vec<usize>> = segs
        .iter()
        .flat_map(|s| s.ch.iter())
        .flat_map(|c| c.kinds.iter())
        .map(|k| {
            if let Kind::Animated(m, _) = k {
                (0..64).filter(|i| (m >> i) & 1 == 1).collect()
            } else {
                Vec::new()
            }
        })
        .collect();
    for s in &segs {
        for c in &s.ch {
            for k in &c.kinds {
                if let Kind::Animated(_, x) = k {
                    keys += x.len();
                }
            }
        }
    }
    for (f, fr) in frames.iter().enumerate() {
        let tf = (f as f64).min(n as f64 - 1.0 + 0.999);
        let fi = tf as usize;
        let si = segs.iter().position(|s| fi < s.start + SEG_FRAMES).unwrap_or(segs.len() - 1);
        let s = &segs[si];
        for (ci, ch) in s.ch.iter().enumerate() {
            let (vs, ts) = scales[ci];
            let m = if ci == 0 { 4 } else { 3 };
            for (j, k) in ch.kinds.iter().enumerate() {
                let got: Quat = match k {
                    Kind::Default => [&dq, &dp, &ds][ci][j],
                    Kind::Constant(v) => std::array::from_fn(|c| v[c] as f64 * vs),
                    Kind::Animated(_, kvs) => {
                        let fs = &masks[(si * 3 + ci) * joints + j];
                        let lim = (fi - s.start + 1).min(63);
                        let lo = fs.partition_point(|x| *x < lim).saturating_sub(1);
                        let hi = (lo + 1).min(fs.len() - 1);
                        let (f0, f1) = (s.start + fs[lo], s.start + fs[hi]);
                        let dt = f1 as f64 - f0 as f64;
                        let u = if dt != 0.0 { (tf - f0 as f64) / dt } else { 0.0 };
                        let b = hermite_basis(u);
                        let q: Quat = std::array::from_fn(|c| {
                            if c < m {
                                hermite(kvs[lo].0[c] as f64 * vs, kvs[lo].1[c] as f64 * ts, kvs[hi].0[c] as f64 * vs, kvs[hi].1[c] as f64 * ts, &b, dt)
                            } else {
                                0.0
                            }
                        });
                        if ci == 0 {
                            let r = or1(dot4(&q, &q).sqrt());
                            q.map(|x| x / r)
                        } else {
                            q
                        }
                    }
                };
                match ci {
                    0 => {
                        let d = qdeg(&got, &fr[j].0);
                        if d > ed {
                            ed = d;
                        }
                    }
                    1 => {
                        for c in 0..3 {
                            let d = (got[c] - fr[j].1[c]).abs();
                            if d > ep {
                                ep = d;
                            }
                        }
                    }
                    _ => {
                        for c in 0..3 {
                            let d = (got[c] - fr[j].2[c]).abs();
                            if d > es {
                                es = d;
                            }
                        }
                    }
                }
            }
        }
    }

    Some(ClipOut {
        raw,
        frames: n as u32,
        duration: n as f64 / FPS,
        is_loop: job.is_loop,
        segments: segs.len() as u32,
        keys: keys as u32,
        err_rot_deg: ed,
        err_pos: ep,
        err_scale: es,
        warnings,
    })
}
