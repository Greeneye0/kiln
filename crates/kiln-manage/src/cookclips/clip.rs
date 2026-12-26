// SPDX-License-Identifier: MIT
//! Sample, retarget, fit keys, encode `keen::JointAnimation`, and check errors against the source frames.
//!
//! Matches `tools/animcook/anicook/{clips,retarget}.py` and `tools/kfc/kfc/anim.py` to the last bit.
//! Any clip with an unsupported feature or error condition returns `None` so Python handles it and
//! reports the exact Python result or error.

use std::collections::{HashMap, HashSet};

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
const COUNT: [f64; SEG_FRAMES + 1] = {
    let mut x = [0.0; SEG_FRAMES + 1];
    let mut i = 0;
    while i <= SEG_FRAMES {
        x[i] = i as f64;
        i += 1;
    }
    x
};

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

/// A joint's rotation, position or scale over the whole clip.
struct Column {
    /// The value of every frame, if it never changes.
    still: Option<Quat>,
    /// Else a row of all frames per number.
    v: Vec<f64>,
}

impl Column {
    fn still(q: Quat) -> Column {
        Column { still: Some(q), v: Vec::new() }
    }

    fn moving(comps: usize, frames: usize) -> Column {
        Column { still: None, v: vec![0.0; comps * frames] }
    }

    fn at(&self, f: usize, frames: usize) -> Quat {
        self.still.unwrap_or_else(|| std::array::from_fn(|c| self.v.get(c * frames + f).copied().unwrap_or(0.0)))
    }

    #[inline(always)]
    fn rows(&self, frames: usize) -> [&[f64]; 4] {
        let mut rows = self.v.chunks_exact(frames);
        std::array::from_fn(|_| rows.next().unwrap_or(&[]))
    }

    #[inline(always)]
    fn put(&mut self, frames: usize, s: usize, rows: &[Row]) {
        let count = LANES.min(frames - s);
        for (own, new) in self.v.chunks_exact_mut(frames).zip(rows) {
            own[s..s + count].copy_from_slice(&new[..count]);
        }
    }

    /// Turn each rotation into the half of its two signs that the frame before it has.
    #[inline(always)]
    fn keep_sign(&mut self, frames: usize) {
        let [x, y, z, w] = self.rows(frames);
        let m = frames - 1;
        let mut dots = vec![0.0; m];
        let (x0, y0, z0, w0) = (&x[..m], &y[..m], &z[..m], &w[..m]);
        let (x1, y1, z1, w1) = (&x[1..][..m], &y[1..][..m], &z[1..][..m], &w[1..][..m]);
        for i in 0..m {
            dots[i] = dot4(&[x0[i], y0[i], z0[i], w0[i]], &[x1[i], y1[i], z1[i], w1[i]]);
        }
        if !dots.iter().fold(false, |any, d| any | (*d < 0.0)) {
            return;
        }
        // Changing the sign of a rotation changes the sign of its product with the next one and nothing else.
        let mut turned = false;
        for (i, d) in dots.into_iter().enumerate() {
            turned = if turned { d > 0.0 } else { d < 0.0 };
            if turned {
                for c in 0..4 {
                    let v = &mut self.v[c * frames + i + 1];
                    *v = -*v;
                }
            }
        }
    }
}

/// The biggest `f` of the numbers of two rows of the same length, or `least`.
#[inline(always)]
fn biggest(a: &[f64], b: &[f64], least: f64, f: impl Fn(f64, f64) -> f64) -> f64 {
    let ((a, a_rest), (b, b_rest)) = (a.as_chunks::<4>(), b.as_chunks::<4>());
    let mut m = [least; 4];
    for (a, b) in a.iter().zip(b) {
        for k in 0..4 {
            let x = f(a[k], b[k]);
            m[k] = if x > m[k] { x } else { m[k] };
        }
    }
    a_rest.iter().zip(b_rest).map(|(a, b)| f(*a, *b)).chain(m).fold(least, |a, x| if x > a { x } else { a })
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

/// Values and tangents of one joint in the frames of a segment, a row per number.
type SegRow = [f64; SEG_FRAMES + 1];

/// Split a span at its worst frame (first of equals) until each span fits. A split only
/// changes its own two children, so the order of visiting other spans cannot change the
/// keys. A segment covers at most 64 frames including its two endpoints.
#[inline(always)]
fn key_mask(v: &[&[f64]; 4], t: &[SegRow; 4], end: usize, comps: usize, tol: f64) -> u64 {
    let mut mask = 1 | (1u64 << end);
    let mut spans = [(0usize, end); SEG_FRAMES + 1];
    let mut open = 1;
    while open > 0 {
        open -= 1;
        let (a, b) = spans[open];
        let (dt, w) = ((b - a) as f64, (b - a - 1).min(SEG_FRAMES));
        let mut error: SegRow = [0.0; SEG_FRAMES + 1];
        let mut basis = [[0.0; SEG_FRAMES + 1]; 4];
        for i in 0..w {
            let h = hermite_basis(COUNT[i + 1] / dt);
            for k in 0..4 {
                basis[k][i] = h[k];
            }
        }
        for c in 0..comps {
            let (v0, t0, v1, t1) = (v[c][a], t[c][a] * dt, v[c][b], t[c][b] * dt);
            let x = &v[c][a + 1..][..w];
            for i in 0..w {
                let fitted = v0 * basis[0][i] + t0 * basis[1][i] + v1 * basis[2][i] + t1 * basis[3][i];
                let e = (fitted - x[i]).abs();
                error[i] = if e > error[i] { e } else { error[i] };
            }
        }
        let mut worst = tol;
        let mut split = None;
        for (i, &e) in error[..w].iter().enumerate() {
            if e > worst {
                worst = e;
                split = Some(a + 1 + i);
            }
        }
        if let Some(f) = split {
            mask |= 1 << f;
            spans[open] = (a, f);
            spans[open + 1] = (f, b);
            open += 2;
        }
    }
    mask
}

/// How a row of the clip changes per frame, over both neighbours of a frame or the one an end of the clip has.
#[inline(always)]
fn tangents(row: &[f64], start: usize, out: &mut [f64]) {
    let last = row.len() - 1;
    let end = start + out.len() - 1;
    let (a, b) = (start.max(1), end.min(last - 1));
    if a <= b {
        for ((t, l), h) in out[a - start..].iter_mut().zip(&row[a - 1..b]).zip(&row[a + 1..b + 2]) {
            *t = (h - l) / 2.0;
        }
    }
    if start == 0 {
        out[0] = row[1] - row[0];
    }
    if end == last {
        out[last - start] = row[last] - row[last - 1];
    }
}

struct Fit {
    comps: usize,
    tol: f64,
    value_scale: f64,
    tangent_scale: f64,
}

#[inline(always)]
fn fit_channel(cols: &[Column], dflt: &[Quat], fit: &Fit, start: usize, end: usize, frames: usize) -> Option<Chan> {
    let n = fit.comps;
    let near = |row: &[f64], x: f64| row.chunks(LANES).all(|c| c.iter().fold(true, |ok, v| ok & ((v - x).abs() <= fit.tol)));
    let mut kinds = Vec::with_capacity(cols.len());
    for (col, dv) in cols.iter().zip(dflt) {
        let first = col.at(start, frames);
        let sign = if n == 4 && dot4(&first, dv) < 0.0 { -1.0 } else { 1.0 };
        let all = col.rows(frames);
        let one: [[f64; 1]; 4] = first.map(|x| [x]);
        let rows: [&[f64]; 4] = std::array::from_fn(|c| match col.still {
            Some(_) => &one[c][..],
            None => all[c].get(start..=end).unwrap_or(&[]),
        });
        if (0..n).all(|c| near(rows[c], sign * dv[c])) {
            kinds.push(Kind::Default);
            continue;
        }
        if (0..n).all(|c| near(rows[c], first[c])) {
            let mut v = [0i16; 4];
            for c in 0..n {
                v[c] = clamp16(first[c] / fit.value_scale)?;
            }
            kinds.push(Kind::Constant(v));
            continue;
        }
        // Include the adjacent frames across segment boundaries, as the Python fitter does.
        let mut slopes = [[0.0; SEG_FRAMES + 1]; 4];
        for c in 0..n {
            tangents(all[c], start, &mut slopes[c][..=end - start]);
        }
        let mask = key_mask(&rows, &slopes, end - start, n, fit.tol);
        let mut keys = Vec::with_capacity(mask.count_ones() as usize);
        let mut remaining = mask;
        while remaining != 0 {
            let f = remaining.trailing_zeros() as usize;
            remaining &= remaining - 1;
            let mut kv = [0i16; 4];
            let mut kt = [0i16; 4];
            for c in 0..n {
                kv[c] = clamp16(rows[c][f] / fit.value_scale)?;
                kt[c] = clamp16(slopes[c][f] / fit.tangent_scale)?;
            }
            keys.push((kv, kt));
        }
        kinds.push(Kind::Animated(mask, keys));
    }
    Some(Chan { kinds })
}

/// Samples a written channel as the game does in `count` frames from `start` on: the clip's frames, and
/// `last` in place of the one after them when the clip ends there.
#[inline(always)]
fn play(mask: u64, keys: &[([i16; 4], [i16; 4])], fit: &Fit, start: usize, count: usize, last: Option<f64>, out: &mut [SegRow; 4]) {
    let mut ends = mask & (mask - 1);
    let mut a = 0;
    for pair in keys.windows(2) {
        let b = ends.trailing_zeros() as usize;
        ends &= ends - 1;
        let dt = b as f64 - a as f64;
        let k: [[f64; 4]; 4] = std::array::from_fn(|c| {
            let v = |x: i16| x as f64 * fit.value_scale;
            let t = |x: i16| x as f64 * fit.tangent_scale * dt;
            [v(pair[0].0[c]), t(pair[0].1[c]), v(pair[1].0[c]), t(pair[1].1[c])]
        });
        // The last frame of the clip lies just before its last key.
        let stop = if last.is_some() && b + 1 == count { count } else { b }.min(SEG_FRAMES + 1);
        for i in a..stop {
            let t = match last {
                Some(t) if i == b => t - (start + a) as f64,
                _ => COUNT[i - a],
            };
            let h = hermite_basis(t / dt);
            for c in 0..4 {
                out[c][i] = k[c][0] * h[0] + k[c][1] * h[1] + k[c][2] * h[2] + k[c][3] * h[3];
            }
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
            cols[part].push(if hold && !moving[part] { Column::still(still) } else { Column::moving(PARTS[part].len(), frames) });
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
        for (part, cols) in cols.iter_mut().enumerate() {
            for (col, b) in cols.iter_mut().zip(done) {
                if col.still.is_none() {
                    col.put(frames, s, &b[PARTS[part].clone()]);
                }
            }
        }
    }
    drop((grids, local, model, glob, fitted)); // big in a skeleton with thousands of joints, and the columns have it all
    let [poss, mut rots, scls] = cols;
    // qcos uses the absolute dot product, so the sign also preserves the source rotations for seam and error checks.
    rots.iter_mut().filter(|c| c.still.is_none()).for_each(|c| c.keep_sign(frames));

    let mut warnings = Vec::new();
    if job.is_loop {
        let mut w = 0.0f64;
        let mut wp = 0.0f64;
        for j in 0..joints {
            w = w.max(qdeg(&rots[j].at(0, frames), &rots[j].at(n, frames)));
            let (a, b) = (poss[j].at(0, frames), poss[j].at(n, frames));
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
    let (mut far, mut fast, mut large) = (0.0f64, 0.0f64, 0.0f64);
    for (cols, most) in [(&poss, &mut far), (&scls, &mut large)] {
        for col in cols {
            if let Some(v) = col.still {
                *most = v[..3].iter().fold(*most, |m, x| m.max(x.abs()));
            } else {
                *most = biggest(&col.v, &col.v, *most, |x, _| x.abs());
            }
        }
    }
    let mut slopes = vec![0.0; frames];
    for row in poss.iter().flat_map(|c| c.v.chunks_exact(frames)) {
        tangents(row, 0, &mut slopes);
        fast = biggest(&slopes, &slopes, fast, |x, _| x.abs());
    }
    let (pf, ptf, sf) = (or1(far) / 32767.0, or1(fast) / 32767.0, or1(large) / 32767.0);
    let dflt: [Vec<Quat>; 3] =
        [sk.rest.iter().map(|r| r.1).collect(), sk.rest.iter().map(|r| q4(&r.0)).collect(), sk.rest.iter().map(|r| q4(&r.2)).collect()];
    let cols = [&rots, &poss, &scls];
    let fit = |comps, tol, value_scale, tangent_scale| Fit { comps, tol, value_scale, tangent_scale };
    let fits = [
        fit(4, job.rot_tol, ORIENT_VALUE_SCALE, ORIENT_TANGENT_SCALE),
        fit(3, job.pos_tol, pf, ptf),
        fit(3, job.scale_tol, sf, ORIENT_TANGENT_SCALE),
    ];

    let mut segs = Vec::new();
    let mut start = 0usize;
    while start < n || segs.is_empty() {
        let end = (start + SEG_FRAMES).min(n);
        let ch = |i: usize| fit_channel(cols[i], &dflt[i], &fits[i], start, end, frames);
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
    let read = [&fits[0], &fit(3, 0.0, pf32 as f64, pt32 as f64), &fit(3, 0.0, sf32 as f64, ORIENT_TANGENT_SCALE)];
    for s in &segs {
        let end = (s.start + SEG_FRAMES).min(n);
        // The clip's last frame is read a little before its end.
        let last = (end == n).then_some(n as f64 - 1.0 + 0.999);
        let count = (end - s.start + usize::from(last.is_some())).min(SEG_FRAMES + 1);
        for (ci, ch) in s.ch.iter().enumerate() {
            let fit = read[ci];
            for (j, kind) in ch.kinds.iter().enumerate() {
                let mut got = [[0.0; SEG_FRAMES + 1]; 4];
                match kind {
                    Kind::Default => got = dflt[ci][j].map(|x| [x; SEG_FRAMES + 1]),
                    Kind::Constant(v) => got = v.map(|x| [x as f64 * fit.value_scale; SEG_FRAMES + 1]),
                    Kind::Animated(mask, kvs) => {
                        keys += kvs.len();
                        play(*mask, kvs, fit, s.start, count, last, &mut got);
                    }
                }
                let col = &cols[ci][j];
                let one = col.at(s.start, frames).map(|x| [x]);
                let all = col.rows(frames);
                let count = if col.still.is_some() { 1 } else { count };
                let want: [&[f64]; 4] = std::array::from_fn(|c| match col.still {
                    Some(_) => &one[c][..],
                    None => all[c].get(s.start..s.start + count).unwrap_or(&[]),
                });
                if ci != 0 {
                    for c in 0..3 {
                        most[ci] = biggest(&got[c][..count], want[c], most[ci], |got, want| (got - want).abs());
                    }
                    continue;
                }
                let (animated, mut cos) = (matches!(kind, Kind::Animated(..)), [1.0; SEG_FRAMES + 1]);
                let [x, y, z, w] = want.map(|row| &row[..count]);
                for i in 0..count {
                    let q = [got[0][i], got[1][i], got[2][i], got[3][i]];
                    let r = if animated { or1(dot4(&q, &q).sqrt()) } else { 1.0 };
                    cos[i] = qcos(&q.map(|x| x / r), &[x[i], y[i], z[i], w[i]]);
                }
                if cos.iter().fold(false, |any, c| any | (*c <= low + COS_STEP)) {
                    for &c in &cos[..count] {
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
