// SPDX-License-Identifier: MIT
//! Sample, retarget, fit keys, encode `keen::JointAnimation`, and check errors against the source frames.
//!
//! Matches `tools/animcook/anicook/{clips,retarget}.py` and `tools/kfc/kfc/anim.py` to the last bit.
//! Any clip with an unsupported feature or error condition returns `None` so Python handles it and
//! reports the exact Python result or error.

use std::collections::{HashMap, HashSet};
use std::sync::LazyLock;

use super::glb::{Glb, Track};
use super::num::{
    FPS, NEAR, ORIENT_TANGENT_SCALE, ORIENT_VALUE_SCALE, Quat, SEG_FRAMES, Trs, V3, clamp16, compose, cos_deg,
    dot4, hermite_basis, nlerp, or1, qcos, qdeg, qinv, qmul, qnorm, qrot, slerp, to_game,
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

/// Frames worked out at once. The loops over them have no branches, so the compiler turns them into
/// vector instructions; each frame still gets the additions and products of one frame, in their order.
const LANES: usize = 16;
type Row = [f64; LANES];
/// One joint in [`LANES`] frames: position (3 rows), rotation (4), scale (3).
type Block = [Row; 10];
/// The rows of a joint's position, rotation and scale in a [`Block`], in the order of [`super::glb::Channels::nodes`].
const PARTS: [std::ops::Range<usize>; 3] = [0..3, 3..7, 7..10];
/// No clip has numbers this big: Python makes one that has them, or says what is wrong with it.
const FAR: f64 = 1e100;
/// Two cosines further apart than this never give the smaller angle to the smaller cosine: `acos` falls at
/// least as fast as its argument grows, and what [`super::num::acos`] gives is off by less than 3e-16.
const COS_STEP: f64 = 4e-15;
#[inline(always)]
fn at(b: &Block, i: usize) -> Trs {
    ([b[0][i], b[1][i], b[2][i]], [b[3][i], b[4][i], b[5][i], b[6][i]], [b[7][i], b[8][i], b[9][i]])
}

#[inline(always)]
fn each(f: impl Fn(usize) -> Trs) -> Block {
    let mut b = [[0.0; LANES]; 10];
    for i in 0..LANES {
        let (t, q, s) = f(i);
        for k in 0..3 {
            b[k][i] = t[k];
            b[7 + k][i] = s[k];
        }
        for k in 0..4 {
            b[3 + k][i] = q[k];
        }
    }
    b
}

#[inline(always)]
fn sane(xs: &[f64]) -> bool {
    xs.iter().fold(true, |ok, x| ok & (x.abs() < FAR))
}

#[inline(always)]
fn sane_trs(t: &Trs) -> bool {
    sane(&t.0) & sane(&t.1) & sane(&t.2)
}

#[inline(always)]
fn sane_block(b: &Block) -> bool {
    b.iter().fold(true, |ok, row| ok & sane(row))
}

#[inline(always)]
fn some_scale(b: &Block) -> bool {
    b[PARTS[2].clone()].iter().fold(true, |ok, row| row.iter().fold(ok, |ok, x| ok & (x.abs() >= 1e-12)))
}

/// Every joint of `s` in model space, or `None` for a pose that has none.
#[inline(always)]
fn model_space(s: &Skel, local: &[Block], out: &mut [Block]) -> Option<()> {
    for &j in &s.order {
        let l = &local[j];
        let mut ok = sane_block(l) & some_scale(l);
        for i in 0..LANES {
            let q = at(l, i).1;
            ok &= dot4(&q, &q) >= 1e-12;
        }
        let g = if s.parents[j] == ROOT {
            each(|i| {
                let (t, q, s) = at(l, i);
                (t, qnorm(&q), s)
            })
        } else {
            let p = out[s.parents[j] as usize];
            each(|i| {
                let (t, q, s) = at(l, i);
                compose(&at(&p, i), &(t, qnorm(&q), s))
            })
        };
        if !(ok & sane_block(&g) & some_scale(&g)) {
            return None;
        }
        out[j] = g;
    }
    Some(())
}

/// The target joints whose place in model space another joint's keys depend on.
fn parents_needed(p: &RetargetPlan) -> Vec<bool> {
    let mut need = vec![false; p.pairs.len()];
    for &j in p.dst.order.iter().rev() {
        if (need[j] || p.pairs[j].is_some()) && p.dst.parents[j] != ROOT {
            need[p.dst.parents[j] as usize] = true;
        }
    }
    need
}

/// The target joints that follow a source joint, for the frames in `gs`. The others keep their rest pose.
#[inline(always)]
fn retarget_block(p: &RetargetPlan, need: &[bool], gs: &[Block], glob: &mut [Block], out: &mut [Block]) -> Option<()> {
    let still = ([0.0; 3], [0.0, 0.0, 0.0, 1.0], [1.0; 3]);
    for &j in &p.dst.order {
        if p.pairs[j].is_none() && !need[j] {
            continue;
        }
        let (rt, rq, rs) = p.dst.rest[j];
        let par = if p.dst.parents[j] == ROOT { each(|_| still) } else { glob[p.dst.parents[j] as usize] };
        let local = match p.pairs[j] {
            None => each(|_| (rt, rq, rs)),
            Some(s) => {
                let g = &gs[s];
                let (back, own) = (qinv(&p.ref_poses[s].1), p.dst_rest[j].1);
                let mut l = each(|i| {
                    let gq = qnorm(&qmul(&qmul(&at(g, i).1, &back), &own));
                    (rt, qnorm(&qmul(&qinv(&at(&par, i).1), &gq)), rs)
                });
                if p.translate[j] {
                    if !some_scale(&par) {
                        return None;
                    }
                    let (rp, sp) = (p.dst_rest[j].0, p.ref_poses[s].0);
                    let t = each(|i| {
                        let (cur, (pt, pq, ps)) = (at(g, i).0, at(&par, i));
                        let want: V3 = std::array::from_fn(|k| rp[k] + p.scale * (cur[k] - sp[k]));
                        let d = qrot(&qinv(&pq), &[want[0] - pt[0], want[1] - pt[1], want[2] - pt[2]]);
                        ([d[0] / ps[0], d[1] / ps[1], d[2] / ps[2]], rq, rs)
                    });
                    l[..3].copy_from_slice(&t[..3]);
                }
                l
            }
        };
        let g = each(|i| compose(&at(&par, i), &at(&local, i)));
        if !(sane_block(&g) & sane_block(&local)) {
            return None;
        }
        glob[j] = g;
        out[j] = local;
    }
    Some(())
}

/// Where the frames of a clip lie between a track's keys.
struct Grid {
    from: Vec<u32>,
    to: Vec<u32>,
    u: Vec<f64>,
    /// Before the first key or after the last one: that key's own value.
    edge: Vec<bool>,
}

impl Grid {
    /// The keys around each of `frames` times that never go back.
    fn new(keys: &[f64], frames: usize, time: impl Fn(usize) -> f64) -> Grid {
        let last = keys.len() - 1;
        let room = || Vec::with_capacity(frames);
        let mut g = Grid { from: Vec::with_capacity(frames), to: Vec::with_capacity(frames), u: room(), edge: Vec::with_capacity(frames) };
        let mut k = 0;
        for f in 0..frames {
            let t = time(f);
            let (from, to, u, edge) = if t <= keys[0] {
                (0, 0, 0.0, true)
            } else if t >= keys[last] {
                (last, last, 0.0, true)
            } else {
                while keys[k + 1] <= t {
                    k += 1;
                }
                (k, k + 1, (t - keys[k]) / (keys[k + 1] - keys[k]), false)
            };
            g.from.push(from as u32);
            g.to.push(to as u32);
            g.u.push(u);
            g.edge.push(edge);
        }
        g
    }
}

/// The value a track has in every frame, if its keys are all the same.
fn track_still(values: &[f64], comps: usize) -> Option<Quat> {
    let (first, rest) = values.split_at(comps);
    if !rest.chunks_exact(comps).all(|k| k == first) {
        return None;
    }
    if comps == 3 {
        return Some([first[0], first[1], first[2], 0.0]);
    }
    // Between two keys a rotation is normalized twice, at a key once.
    let q: Quat = first.try_into().ok()?;
    let v = qnorm(&q);
    (rest.is_empty() || (dot4(&q, &q) > NEAR && qnorm(&v) == v)).then_some(v)
}

/// The keys around the frames from `s` on, a row per number.
#[inline(always)]
fn around<const C: usize>(values: &[f64], g: &Grid, s: usize) -> ([Row; C], [Row; C]) {
    let (mut a, mut b) = ([[0.0; LANES]; C], [[0.0; LANES]; C]);
    let keys = values.as_chunks::<C>().0;
    for i in 0..LANES {
        let (x, y) = (keys[g.from[s + i] as usize], keys[g.to[s + i] as usize]);
        for c in 0..C {
            a[c][i] = x[c];
            b[c][i] = y[c];
        }
    }
    (a, b)
}

#[inline(always)]
fn sample_vector(values: &[f64], g: &Grid, s: usize, out: &mut [Row]) {
    let (a, b) = around::<3>(values, g, s);
    let u = &g.u[s..][..LANES];
    for c in 0..3 {
        for i in 0..LANES {
            out[c][i] = a[c][i] + (b[c][i] - a[c][i]) * u[i];
        }
    }
}

#[inline(always)]
fn sample_rotation(values: &[f64], g: &Grid, s: usize, out: &mut [Row]) {
    let (a, b) = around::<4>(values, g, s);
    let (u, edge) = (&g.u[s..][..LANES], &g.edge[s..][..LANES]);
    let q = |x: &[Row; 4], i: usize| -> Quat { [x[0][i], x[1][i], x[2][i], x[3][i]] };
    let mut all_near = true;
    let mut near = [true; LANES];
    let mut r = [[0.0; LANES]; 4];
    for i in 0..LANES {
        let (x, y) = (q(&a, i), q(&b, i));
        let d = dot4(&x, &y);
        near[i] = edge[i] | (d.abs() > NEAR);
        all_near &= near[i];
        let y = y.map(|v| if d < 0.0 { -v } else { v });
        let v = nlerp(&x, &y, u[i]);
        let v = qnorm(&std::array::from_fn(|c| if edge[i] { x[c] } else { v[c] }));
        for c in 0..4 {
            r[c][i] = v[c];
        }
    }
    if !all_near {
        for i in (0..LANES).filter(|&i| !near[i]) {
            let v = qnorm(&slerp(&q(&a, i), &q(&b, i), u[i]));
            for c in 0..4 {
                r[c][i] = v[c];
            }
        }
    }
    out.copy_from_slice(&r);
}

/// A joint's rotation, position or scale over the whole clip. The fourth number of a position or scale is 0.
enum Column {
    /// The same in every frame.
    Still(Quat),
    Moving(Vec<Quat>),
}

impl Column {
    fn at(&self, f: usize) -> Quat {
        match self {
            Column::Still(q) => *q,
            Column::Moving(v) => v[f],
        }
    }

    /// The frames of a range that differ from each other: one, if it never moves.
    fn frames(&self, range: std::ops::Range<usize>) -> &[Quat] {
        match self {
            Column::Still(q) => std::slice::from_ref(q),
            Column::Moving(v) => &v[range],
        }
    }
}

/// Turn each rotation into the half of its two signs that the frame before it has.
#[inline(always)]
fn keep_sign(v: &mut [Quat]) {
    let dots: Vec<f64> = v.iter().zip(&v[1..]).map(|(a, b)| dot4(a, b)).collect();
    if !dots.iter().fold(false, |any, d| any | (*d < 0.0)) {
        return;
    }
    // Changing the sign of a rotation changes the sign of its product with the next one and nothing else.
    let mut turned = false;
    for (q, d) in v[1..].iter_mut().zip(dots) {
        turned = if turned { d > 0.0 } else { d < 0.0 };
        if turned {
            *q = q.map(|x| -x);
        }
    }
}

/// How the clip changes per frame at `i`: over both neighbours, or over the one an end of the clip has.
#[inline(always)]
fn slope(v: &[Quat], i: usize) -> Quat {
    let (l, h) = (i.saturating_sub(1), (i + 1).min(v.len() - 1));
    let d = if h - l == 2 { 2.0 } else { 1.0 };
    std::array::from_fn(|k| (v[h][k] - v[l][k]) / d)
}

/// The biggest number, without its sign, of `least` and all of `f`.
#[inline(always)]
fn biggest(least: f64, f: impl Iterator<Item = Quat>) -> f64 {
    let m = f.fold([least; 4], |m, q| std::array::from_fn(|k| larger(q[k].abs(), m[k])));
    larger(larger(m[0], m[1]), larger(m[2], m[3]))
}

#[inline(always)]
fn larger(a: f64, b: f64) -> f64 {
    if a > b { a } else { b }
}

#[inline(always)]
fn apart(a: &Quat, b: &Quat) -> Quat {
    std::array::from_fn(|k| a[k] - b[k])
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

/// The frames of a segment, its two end points included.
type SegFrames = [Quat; SEG_FRAMES + 1];

/// `hermite_basis` for each frame of a span, by the span's length.
static BASIS: LazyLock<Vec<SegFrames>> = LazyLock::new(|| {
    (0..=SEG_FRAMES).map(|len| std::array::from_fn(|i| hermite_basis(i as f64 / len.max(1) as f64))).collect()
});

/// The curve from a value and tangent (times the span's length) to the next, with the weights of one moment.
#[inline(always)]
fn curve(k: &[Quat; 4], h: &Quat) -> Quat {
    std::array::from_fn(|c| k[0][c] * h[0] + k[1][c] * h[1] + k[2][c] * h[2] + k[3][c] * h[3])
}

/// Split a span at its worst frame (first of equals) until each span fits. A split only
/// changes its own two children, so the order of visiting other spans cannot change the
/// keys. A segment covers at most 64 frames including its two endpoints.
#[inline(always)]
fn key_mask(v: &[Quat], t: &SegFrames, tol: f64, basis: &[SegFrames]) -> u64 {
    let end = v.len() - 1;
    let mut mask = 1 | (1u64 << end);
    let mut spans = [(0, end); SEG_FRAMES + 1];
    let mut open = 1;
    while open > 0 {
        open -= 1;
        let (a, b) = spans[open];
        let (dt, basis) = ((b - a) as f64, &basis[b - a]);
        let k = [v[a], t[a].map(|x| x * dt), v[b], t[b].map(|x| x * dt)];
        let (mut worst, mut split) = (tol, 0);
        for (i, (x, h)) in v[a..b].iter().zip(basis).enumerate().skip(1) {
            let e = apart(&curve(&k, h), x).map(f64::abs);
            let e = larger(larger(e[0], e[1]), larger(e[2], e[3]));
            if e > worst {
                worst = e;
                split = a + i;
            }
        }
        if split > 0 {
            mask |= 1 << split;
            for span in [(a, split), (split, b)] {
                if span.1 - span.0 > 1 {
                    spans[open] = span;
                    open += 1;
                }
            }
        }
    }
    mask
}

struct Fit {
    rotation: bool,
    tol: f64,
    value_scale: f64,
    tangent_scale: f64,
}

#[inline(always)]
fn quantize(q: &Quat, scale: f64) -> Option<[i16; 4]> {
    Some([clamp16(q[0] / scale)?, clamp16(q[1] / scale)?, clamp16(q[2] / scale)?, clamp16(q[3] / scale)?])
}

/// The keys of one channel (`dflt`: each joint's rest value) from frame `start` to `end`.
#[inline(always)]
fn fit_channel(cols: &[Column], dflt: &[Quat], fit: &Fit, start: usize, end: usize, basis: &[SegFrames]) -> Option<Chan> {
    let near = |v: &[Quat], x: &Quat| v.chunks(LANES).all(|v| biggest(0.0, v.iter().map(|v| apart(v, x))) <= fit.tol);
    let mut slopes = [[0.0; 4]; SEG_FRAMES + 1];
    let mut kinds = Vec::with_capacity(cols.len());
    for (col, rest) in cols.iter().zip(dflt) {
        let v = col.frames(start..end + 1);
        let rest = if fit.rotation && dot4(&v[0], rest) < 0.0 { rest.map(|x| -x) } else { *rest };
        if near(v, &rest) {
            kinds.push(Kind::Default);
            continue;
        }
        if near(v, &v[0]) {
            kinds.push(Kind::Constant(quantize(&v[0], fit.value_scale)?));
            continue;
        }
        let Column::Moving(all) = col else { return None };
        // Include the adjacent frames across segment boundaries, as the Python fitter does.
        for (i, slope_of) in slopes[..v.len()].iter_mut().enumerate() {
            *slope_of = slope(all, start + i);
        }
        let mask = key_mask(v, &slopes, fit.tol, basis);
        let mut keys = Vec::with_capacity(mask.count_ones() as usize);
        let mut remaining = mask;
        while remaining != 0 {
            let f = remaining.trailing_zeros() as usize;
            remaining &= remaining - 1;
            keys.push((quantize(&v[f], fit.value_scale)?, quantize(&slopes[f], fit.tangent_scale)?));
        }
        kinds.push(Kind::Animated(mask, keys));
    }
    Some(Chan { kinds })
}

/// Samples a written channel as the game does, from its first key on. The clip's last frame (`last`, counted
/// from there) is read a little before its end.
#[inline(always)]
fn play(mask: u64, keys: &[([i16; 4], [i16; 4])], fit: &Fit, basis: &[SegFrames], last: Option<(usize, f64)>, out: &mut SegFrames) {
    let mut ends = mask & (mask - 1);
    let mut a = 0;
    for pair in keys.windows(2) {
        let b = ends.trailing_zeros() as usize;
        ends &= ends - 1;
        let dt = (b - a) as f64;
        let v = |x: &[i16; 4]| x.map(|x| x as f64 * fit.value_scale);
        let t = |x: &[i16; 4]| x.map(|x| x as f64 * fit.tangent_scale * dt);
        let k = [v(&pair[0].0), t(&pair[0].1), v(&pair[1].0), t(&pair[1].1)];
        for (out, h) in out[a..b].iter_mut().zip(&basis[b - a]) {
            *out = curve(&k, h);
        }
        if let Some((_, tf)) = last.filter(|l| l.0 == b) {
            out[b] = curve(&k, &hermite_basis((tf - a as f64) / dt));
        }
        a = b;
    }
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
    #[cfg(target_arch = "x86_64")]
    if std::arch::is_x86_feature_detected!("avx2") {
        // SAFETY: `cook_avx2` needs a processor with AVX2 and nothing else, and this one was just asked.
        return unsafe { cook_avx2(ctx, job) };
    }
    cook(ctx, job)
}

/// [`cook`] with instructions for four numbers at once instead of two. AVX2 leaves out the ones that
/// multiply and add in one step (FMA), and the compiler never makes those by itself: same results.
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
fn cook_avx2(ctx: &StepContext, job: &ClipJob) -> Option<ClipOut> {
    cook(ctx, job)
}

#[inline(always)]
fn cook(ctx: &StepContext, job: &ClipJob) -> Option<ClipOut> {
    if !job.supported || !job.rot_tol.is_finite() || !job.pos_tol.is_finite() || !job.scale_tol.is_finite() {
        return None;
    }
    let chans = ctx.glb.animation_channels(&job.animation)?;
    // Every animated node must belong to the skeleton (otherwise Python raises ClipError).
    if chans.nodes.keys().any(|node| !ctx.node_set.contains(node)) {
        return None;
    }
    let mut t0 = f64::INFINITY;
    let mut t1 = f64::NEG_INFINITY;
    for arr in chans.nodes.values() {
        for tr in arr.iter().flatten() {
            let times = &chans.times[tr.times];
            let first = times[0];
            let last = *times.last()?;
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

    let frames = n + 1;
    let sk = ctx.retarget.as_ref().map_or(&ctx.src, |p| &p.dst);
    let joints = sk.rest.len();
    // With a tolerance below 0 not even a joint that never moves fits its own value.
    let hold = job.rot_tol >= 0.0 && job.pos_tol >= 0.0 && job.scale_tol >= 0.0;
    let time = |f: usize| t0 + (t1 - t0) * f.min(n) as f64 / n as f64;
    let mut grids: Vec<Option<Grid>> = chans.times.iter().map(|_| None).collect();

    // Per source joint its value in a frame, right for the parts that never change, and the tracks of the others.
    let mut poses: Vec<Trs> = Vec::with_capacity(ctx.node_of.len());
    let mut moves: Vec<[Option<&Track>; 3]> = Vec::with_capacity(ctx.node_of.len());
    for (j, node) in ctx.node_of.iter().enumerate() {
        let mut moving = [None; 3];
        let mut x = ctx.src.rest[j];
        if let Some(node) = node {
            x = ctx.rest[j];
            for (part, track) in chans.nodes.get(node).into_iter().flatten().enumerate() {
                let Some(track) = track else { continue };
                match track_still(&track.values, PARTS[part].len()) {
                    Some(v) if part == 1 => x.1 = v,
                    Some(v) if part == 0 => x.0 = [v[0], v[1], v[2]],
                    Some(v) => x.2 = [v[0], v[1], v[2]],
                    None => {
                        moving[part] = Some(track);
                        grids[track.times].get_or_insert_with(|| Grid::new(&chans.times[track.times], frames.next_multiple_of(LANES), time));
                    }
                }
            }
        }
        poses.push(x);
        moves.push(moving);
    }
    let game = |j: usize, x: &Trs| -> Trs {
        if ctx.node_of[j].is_none() {
            return *x;
        }
        to_game(&ctx.above[j].as_ref().map_or(*x, |above| compose(above, x)))
    };

    let q4 = |v: &V3| [v[0], v[1], v[2], 0.0];
    let mut cols: [Vec<Column>; 3] = std::array::from_fn(|_| Vec::with_capacity(joints));
    for j in 0..joints {
        let (rest, moving) = match &ctx.retarget {
            Some(p) => (p.dst.rest[j], [p.translate[j], p.pairs[j].is_some(), false]),
            None => (game(j, &poses[j]), moves[j].map(|t| t.is_some())),
        };
        for (part, still) in [q4(&rest.0), rest.1, q4(&rest.2)].into_iter().enumerate() {
            cols[part].push(if hold && !moving[part] { Column::Still(still) } else { Column::Moving(Vec::with_capacity(frames)) });
        }
    }
    let plan = match &ctx.retarget {
        Some(p) if (0..joints).any(|j| p.translate[j] && p.pairs[j].is_none()) || !p.dst.rest.iter().all(sane_trs) => return None,
        Some(p) => Some((p, parents_needed(p))),
        None => None,
    };
    let mut local: Vec<Block> = (0..poses.len()).map(|j| each(|_| game(j, &poses[j]))).collect();
    if !local.iter().zip(&moves).all(|(b, m)| m.iter().any(|t| t.is_some()) || sane_block(b)) {
        return None;
    }
    let (mut model, mut glob, mut fitted) = match &plan {
        Some((p, _)) => {
            let rest: Vec<Block> = p.dst.rest.iter().map(|r| each(|_| *r)).collect();
            (local.clone(), rest.clone(), rest)
        }
        None => Default::default(),
    };
    for s in (0..frames).step_by(LANES) {
        for (j, moving) in moves.iter().enumerate() {
            if moving.iter().all(|t| t.is_none()) {
                continue;
            }
            let mut x = each(|_| poses[j]);
            for (part, track) in moving.iter().enumerate() {
                if let Some(track) = track {
                    let (grid, rows) = (grids[track.times].as_ref()?, &mut x[PARTS[part].clone()]);
                    if part == 1 { sample_rotation(&track.values, grid, s, rows) } else { sample_vector(&track.values, grid, s, rows) }
                }
            }
            let b = match &ctx.above[j] {
                Some(above) => each(|i| to_game(&compose(above, &at(&x, i)))),
                None => each(|i| to_game(&at(&x, i))),
            };
            if !sane_block(&b) {
                return None;
            }
            local[j] = b;
        }
        let done = match &plan {
            Some((p, need)) => {
                model_space(&ctx.src, &local, &mut model)?;
                retarget_block(p, need, &model, &mut glob, &mut fitted)?;
                &fitted
            }
            None => &local,
        };
        let count = LANES.min(frames - s);
        for (part, cols) in cols.iter_mut().enumerate() {
            for (col, b) in cols.iter_mut().zip(done) {
                if let Column::Moving(v) = col {
                    let q: [Quat; LANES] = std::array::from_fn(|i| {
                        let (t, q, s) = at(b, i);
                        [q4(&t), q, q4(&s)][part]
                    });
                    v.extend_from_slice(&q[..count]);
                }
            }
        }
    }
    drop((grids, local, model, glob, fitted)); // big in a skeleton with thousands of joints, and the columns have it all
    let [poss, mut rots, scls] = cols;
    // qcos uses the absolute dot product, so the sign also preserves the source rotations for seam and error checks.
    for col in &mut rots {
        if let Column::Moving(v) = col {
            keep_sign(v);
        }
    }

    let mut warnings = Vec::new();
    if job.is_loop {
        let mut w = 0.0f64;
        let mut wp = 0.0f64;
        for j in 0..joints {
            w = w.max(qdeg(&rots[j].at(0), &rots[j].at(n)));
            let (a, b) = (poss[j].at(0), poss[j].at(n));
            for k in 0..3 {
                wp = wp.max((a[k] - b[k]).abs());
            }
        }
        if w > 2.0 || wp > 0.02 {
            warnings.push(format!(
                "loops, but its last frame differs from its first by {w:.1} deg / {wp:.3} m: it will pop at the seam"
            ));
        }
    }

    // The position tangent scale uses every sample, even those that fit a constant.
    let most = |cols: &[Column]| cols.iter().fold(0.0, |m, c| biggest(m, c.frames(0..frames).iter().copied()));
    let fast = poss.iter().fold(0.0, |m, c| match c {
        Column::Still(_) => m,
        Column::Moving(v) => biggest(m, (0..frames).map(|i| slope(v, i))),
    });
    let (pf, ptf, sf) = (or1(most(&poss)) / 32767.0, or1(fast) / 32767.0, or1(most(&scls)) / 32767.0);
    let dflt: [Vec<Quat>; 3] =
        [sk.rest.iter().map(|r| r.1).collect(), sk.rest.iter().map(|r| q4(&r.0)).collect(), sk.rest.iter().map(|r| q4(&r.2)).collect()];
    let cols = [&rots, &poss, &scls];
    let fits = [
        Fit { rotation: true, tol: job.rot_tol, value_scale: ORIENT_VALUE_SCALE, tangent_scale: ORIENT_TANGENT_SCALE },
        Fit { rotation: false, tol: job.pos_tol, value_scale: pf, tangent_scale: ptf },
        Fit { rotation: false, tol: job.scale_tol, value_scale: sf, tangent_scale: ORIENT_TANGENT_SCALE },
    ];
    let basis = &BASIS[..];

    let mut segs = Vec::new();
    let mut start = 0usize;
    while start < n || segs.is_empty() {
        let end = (start + SEG_FRAMES).min(n);
        let ch = |i: usize| fit_channel(cols[i], &dflt[i], &fits[i], start, end, basis);
        segs.push(Seg { start, ch: [ch(0)?, ch(1)?, ch(2)?] });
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
    // Only the biggest angle counts, so the angle is worked out for the smallest cosine and those next to it.
    let (mut ed, mut low, mut most, mut keys) = (0.0f64, 1.0f64, [0.0f64; 3], 0usize);
    let [turn, mut place, mut size] = fits;
    (place.value_scale, place.tangent_scale, size.value_scale) = (pf32 as f64, pt32 as f64, sf32 as f64);
    let fits = [turn, place, size]; // as the clip's header has them
    let mut played = [[0.0; 4]; SEG_FRAMES + 1];
    for s in &segs {
        let end = (s.start + SEG_FRAMES).min(n);
        let last = (end == n).then_some((n - s.start, n as f64 - 1.0 + 0.999 - s.start as f64));
        for (ci, ch) in s.ch.iter().enumerate() {
            for (j, kind) in ch.kinds.iter().enumerate() {
                let want = cols[ci][j].frames(s.start..end + usize::from(last.is_some()));
                let still = match kind {
                    Kind::Default => dflt[ci][j],
                    Kind::Constant(v) => v.map(|x| x as f64 * fits[ci].value_scale),
                    Kind::Animated(mask, kvs) => {
                        keys += kvs.len();
                        play(*mask, kvs, &fits[ci], basis, last, &mut played);
                        [0.0; 4]
                    }
                };
                let animated = matches!(kind, Kind::Animated(..));
                let got = played[..want.len()].iter().map(|q| if animated { *q } else { still });
                if ci != 0 {
                    most[ci] = biggest(most[ci], got.zip(want).map(|(got, want)| apart(&got, want)));
                    continue;
                }
                let mut cos = [1.0; SEG_FRAMES + 1];
                for ((cos, q), want) in cos.iter_mut().zip(got).zip(want) {
                    let r = if animated { or1(dot4(&q, &q).sqrt()) } else { 1.0 };
                    *cos = qcos(&q.map(|x| x / r), want);
                }
                if cos.iter().fold(false, |any, c| any | (*c <= low + COS_STEP)) {
                    for &c in &cos[..want.len()] {
                        if c <= low + COS_STEP {
                            low = low.min(c);
                            ed = ed.max(cos_deg(c));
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
        err_pos: most[1],
        err_scale: most[2],
        warnings,
    })
}
