// SPDX-License-Identifier: MIT
//! Pack planar PNTCT and skin streams. Read them back against the source, using
//! the f32 scale and offset that the reflected RenderModel stores.
use std::collections::{BTreeSet, HashMap, HashSet};
use std::hash::{DefaultHasher, Hash, Hasher};

use super::geometry::{Largest, V, abs_key, bounds, complete, cross, dot, hypot3, mirror, points, sphere, sub};
use super::input::{Line, Model, Part};
use crate::cookclips::num::py_sum;

const Q: f64 = 2_097_151.;
const AWAY_THRESHOLD: f64 = 0.05;

fn doubles(out: &mut Vec<u8>, values: &[f64]) {
    for x in values {
        out.extend(x.to_le_bytes());
    }
}

fn position(v: V, off: V, scale: V) -> [u32; 2] {
    let [x, y, z] = std::array::from_fn(|i| {
        ((v[i] - off[i]) / scale[i] * Q).round_ties_even().clamp(0., Q) as u32
    });
    [(x << 11) | (y >> 10), z | ((y & 1023) << 21)]
}

fn normal([x, y, z]: V, positive: bool) -> Option<u32> {
    if ![x, y, z].iter().all(|v| v.is_finite()) {
        return None;
    }
    let bits = |x: f64| (x.clamp(-1., 1.) * 511.).round_ties_even() as i32 as u32 & 1023;
    Some(bits(-x) | bits(y) << 10 | bits(z) << 20 | (if positive { 1 } else { 3 }) << 30)
}

// Binary64 directly to binary16. A detour through f32 can round twice for normalized UVs.
fn half(v: f64) -> Option<u16> {
    let sign = if v.is_sign_negative() { 0x8000 } else { 0 };
    let x = v.abs();
    if !x.is_finite() || x >= 65520. {
        return None;
    }
    let exp = ((x.to_bits() >> 52) as i32 - 1023).max(-14);
    let step = f64::from_bits(((exp + 1023 - 10) as u64) << 52);
    Some(sign | (((exp + 14) as u16) * 1024 + (x / step).round_ties_even() as u16))
}

fn unpack_half(b: &[u8]) -> f64 {
    let h = u16::from_le_bytes([b[0], b[1]]);
    let e = (h >> 10) & 31;
    let scale = f64::from_bits((e.max(1) as u64 + 1023 - 25) << 52);
    let m = (h & 1023) + if e == 0 { 0 } else { 1024 };
    (if h & 32768 == 0 { scale } else { -scale }) * f64::from(m)
}

/// shapes: the ids of the model's blend shapes. A part without one of them has zeros for it.
fn streams(p: &Part, off: V, scale: V, slot_of: &[u8], shapes: &BTreeSet<usize>, out: &mut Vec<u8>) -> Option<()> {
    for &v in &p.pos {
        for word in position(mirror(v), off, scale) {
            out.extend(word.to_le_bytes());
        }
    }
    for &v in &p.normal {
        out.extend(normal(v, true)?.to_le_bytes());
    }
    for &[x, y, z, w] in &p.tangent {
        out.extend(normal([x, y, z], -w >= 0.)?.to_le_bytes());
    }
    for color in &p.color {
        out.extend(color.map(|x| (x * 255.).round_ties_even().clamp(0., 255.) as u8));
    }
    for uv in &p.uv {
        for &x in uv {
            out.extend(half(x)?.to_le_bytes());
        }
    }
    for row in &p.weights {
        let mut packed = [0; 8];
        for (i, &(j, w)) in row.iter().enumerate() {
            if w != 0 {
                packed[i] = slot_of[j as usize];
                packed[i + 4] = w;
            }
        }
        out.extend(packed);
    }
    for id in shapes {
        match p.shapes.iter().find(|s| s.id == *id) {
            Some(shape) => {
                for &d in &shape.deltas {
                    for x in mirror(d) {
                        out.extend(half(x)?.to_le_bytes());
                    }
                }
            }
            None => out.resize(out.len() + 6 * p.pos.len(), 0),
        }
    }
    for i in &p.indices {
        out.extend(i.to_le_bytes());
    }
    Some(())
}

fn u32_at(raw: &[u8], i: usize) -> u32 {
    u32::from_le_bytes(raw[i..i + 4].try_into().unwrap())
}

fn decoded(raw: &[u8], i: usize, n: usize, off: V, scale: V) -> (V, V, [f64; 2]) {
    let lo = u32_at(raw, i * 8);
    let hi = u32_at(raw, i * 8 + 4);
    let q = [lo >> 11, ((lo & 2047) << 10) | ((hi >> 21) & 1023), hi & 0x1fffff];
    let pos = std::array::from_fn(|k| (off[k] as f32 as f64) + f64::from(q[k]) / Q * (scale[k] as f32 as f64));
    let word = u32_at(raw, n * 8 + i * 4);
    let normal = [0, 10, 20].map(|shift| {
        let signed = ((word >> shift) << 22) as i32 >> 22;
        (f64::from(signed) / 511.).max(-1.)
    });
    let uv = &raw[20 * n + 4 * i..];
    (pos, normal, [unpack_half(uv), unpack_half(&uv[2..])])
}

#[derive(Clone, Copy, PartialEq, Eq, Hash)]
struct KeyV([u64; 3]);

fn norm_z(v: V) -> V {
    v.map(|x| if x == 0.0 { 0.0 } else { x })
}

fn key_v(v: V) -> KeyV {
    KeyV(v.map(|x| if x == 0.0 { 0 } else { x.to_bits() }))
}

fn cmp_v(a: V, b: V) -> std::cmp::Ordering {
    a[0].total_cmp(&b[0])
        .then_with(|| a[1].total_cmp(&b[1]))
        .then_with(|| a[2].total_cmp(&b[2]))
}

fn turned(a: V, b: V, c: V) -> [KeyV; 3] {
    let (a, b, c) = (norm_z(a), norm_z(b), norm_z(c));
    let best = [[a, b, c], [b, c, a], [c, a, b]]
        .into_iter()
        .min_by(|x, y| cmp_v(x[0], y[0]).then_with(|| cmp_v(x[1], y[1])).then_with(|| cmp_v(x[2], y[2])))
        .unwrap();
    [key_v(best[0]), key_v(best[1]), key_v(best[2])]
}

fn write_quantile_band(out: &mut Vec<u8>, deltas: &mut [(f64, V)], rank: usize) {
    let (_, &mut (piv, _), _) = deltas.select_nth_unstable_by(rank, |a, b| a.0.total_cmp(&b.0));
    let tol = piv * (8.0 * f64::EPSILON) + f64::MIN_POSITIVE;
    let lo = piv - tol;
    let hi = piv + tol;
    let mut below = 0usize;
    let mut counts: HashMap<[u64; 3], (u32, V)> = HashMap::new();
    for &(d, v) in deltas.iter() {
        if d < lo {
            below += 1;
        } else if d <= hi {
            counts.entry(abs_key(v)).and_modify(|e| e.0 += 1).or_insert((1, v));
        }
    }
    out.extend(((rank - below) as u32).to_le_bytes());
    out.extend((counts.len() as u32).to_le_bytes());
    for (_, (cnt, v)) in counts {
        out.extend(cnt.to_le_bytes());
        doubles(out, &v);
    }
}

struct Checks {
    pos: f64,
    normal: f64,
    uv: f64,
    shape: f64,
    total: u32,
    agree: u32,
    lod0: Vec<(Vec<V>, Vec<V>, Vec<u16>)>,
}

impl Checks {
    fn check(
        &mut self,
        p: &Part,
        raw: &[u8],
        off: V,
        scale: V,
        palette: &[u16],
        joints: &[V],
        shapes: &BTreeSet<usize>,
        deltas_out: Option<&mut Vec<(f64, V)>>,
    ) -> Option<()> {
        let n = p.pos.len();
        let mut positions = if p.lod == 0 { Vec::with_capacity(n) } else { Vec::new() };
        let mut normals = if p.lod == 0 { Vec::with_capacity(n) } else { Vec::new() };
        let mut deltas_out = deltas_out;
        for i in 0..n {
            let (q, normal, uv) = decoded(raw, i, n, off, scale);
            for x in sub(p.pos[i], mirror(q)) {
                self.pos = self.pos.max(x.abs());
            }
            if p.source_normals {
                let [x, y, z] = mirror(normal);
                let [a, b, c] = p.normal[i];
                let len = py_sum(&[x * x, y * y, z * z]).sqrt();
                let d = py_sum(&[a * x, b * y, c * z]) / if len == 0. { 1. } else { len };
                if d < self.normal {
                    self.normal = d;
                }
            }
            for (a, b) in p.uv[i].iter().zip(uv) {
                self.uv = self.uv.max((a - b).abs());
            }
            if p.lod == 0 {
                positions.push(q);
                normals.push(normal);
            }
            if !joints.is_empty() {
                let row = &raw[n * 24 + i * 8..][..8];
                for (s, &(j, w)) in p.weights[i].iter().enumerate() {
                    if w != row[s + 4] || (w != 0 && j != *palette.get(row[s] as usize)?) {
                        return None;
                    }
                }
                if let Some(ds) = deltas_out.as_deref_mut() {
                    let delta = sub(q, joints[palette[row[0] as usize] as usize]);
                    let d = hypot3(delta);
                    if !d.is_finite() {
                        return None;
                    }
                    ds.push((d, delta));
                }
            }
        }
        for (at, id) in shapes.iter().enumerate() {
            for (i, d) in p.shapes.iter().filter(|s| s.id == *id).flat_map(|s| s.deltas.iter().enumerate()) {
                let row = &raw[(32 + 6 * at) * n + 6 * i..];
                let back = mirror([0, 2, 4].map(|k| unpack_half(&row[k..])));
                for k in 0..3 {
                    // A 16-bit float keeps about 1 part in 2048.
                    self.shape = self.shape.max((d[k] - back[k]).abs() - d[k].abs() / 1024.);
                }
            }
        }
        let indices = &raw[raw.len() - 2 * p.indices.len()..];
        if !indices.chunks_exact(2).map(|b| u16::from_le_bytes([b[0], b[1]])).eq(p.indices.iter().copied()) {
            return None;
        }
        if p.lod == 0 {
            for tri in p.indices.chunks_exact(3) {
                let [a, b, c] = points(&positions, tri);
                let face = cross(sub(b, a), sub(c, a));
                if face == [0.; 3] {
                    continue;
                }
                let [u, v, w] = points(&normals, tri);
                let ns = std::array::from_fn(|k| py_sum(&[u[k], v[k], w[k]]));
                self.total += 1;
                if dot(face, ns) > 0. {
                    self.agree += 1;
                }
            }
            self.lod0.push((positions, normals, p.indices.clone()));
        }
        Some(())
    }

    fn away_count(&self) -> u32 {
        if self.total == 0 || (f64::from(self.agree) / f64::from(self.total)) < AWAY_THRESHOLD {
            return self.agree;
        }
        let mut away = Vec::with_capacity(self.agree as usize);
        let mut front: HashSet<[KeyV; 3]> = HashSet::with_capacity((self.total - self.agree) as usize);
        for (positions, normals, indices) in &self.lod0 {
            for tri in indices.chunks_exact(3) {
                let [a, b, c] = points(positions, tri);
                let face = cross(sub(b, a), sub(c, a));
                if face == [0.; 3] {
                    continue;
                }
                let [u, v, w] = points(normals, tri);
                let ns = std::array::from_fn(|k| py_sum(&[u[k], v[k], w[k]]));
                if dot(face, ns) > 0. {
                    away.push(turned(a, c, b));
                } else {
                    front.insert(turned(a, b, c));
                }
            }
        }
        away.into_iter().filter(|f| !front.contains(f)).count() as u32
    }
}

/// The skeleton joint of every slot of the skin stream (chains.palette): the joints that carry weight and don't
/// swing, with the anchors, then the swinging ones in the order of their lines. Whether the model has any line.
fn palette(weighted: &BTreeSet<u16>, lines: &[Line]) -> (Vec<u16>, bool) {
    let mut plain = weighted.clone();
    let mut swinging = Vec::new();
    for line in lines.iter().filter(|l| !l.of_set || l.joints.iter().any(|j| weighted.contains(j))) {
        plain.insert(line.anchor);
        swinging.extend(&line.joints);
    }
    for j in &swinging {
        plain.remove(j);
    }
    (plain.into_iter().chain(swinging.iter().copied()).collect(), !swinging.is_empty())
}

pub(super) fn encode(mut model: Model) -> Option<Vec<u8>> {
    fn vertices(p: &Part) -> impl Iterator<Item = V> + '_ {
        p.pos.iter().copied().map(mirror)
    }
    let (lo, hi) = bounds(model.parts.iter().flat_map(vertices))?;
    let half = sub(hi, lo).into_iter().fold(0., f64::max) / 2.;
    let margin = if half > 0. { 0.2 * half } else { 0.01 };
    let off = lo.map(|x| x - margin);
    let scale = sub(hi, lo).map(|x| x + 2. * margin);
    if scale.iter().chain(&off).any(|x| !(*x as f32).is_finite()) {
        return None;
    }
    let (center, radius) = sphere(lo, hi, model.parts.iter().flat_map(vertices));
    let weighted: BTreeSet<_> = model.parts.iter().flat_map(|p| p.weights.iter().flatten()).filter(|x| x.1 > 0).map(|x| x.0).collect();
    let (palette, swings) = palette(&weighted, &model.lines);
    if palette.len() > 256 {
        return None;
    }
    let mut slot_of = vec![0; model.joints.len()];
    for (slot, &j) in palette.iter().enumerate() {
        slot_of[j as usize] = slot as u8;
    }
    let mut out = Vec::new();
    for v in [lo, hi, off, scale, center] {
        doubles(&mut out, &v);
    }
    doubles(&mut out, &[radius]);
    let weighted: Vec<_> = weighted.into_iter().collect();
    for joints in [&weighted[..], if swings { &palette[..] } else { &[] }] {
        out.extend((joints.len() as u32).to_le_bytes());
        for j in joints {
            out.extend(j.to_le_bytes());
        }
    }
    let shapes: BTreeSet<_> = model.parts.iter().flat_map(|p| &p.shapes).map(|s| s.id).collect();
    out.extend((shapes.len() as u32).to_le_bytes());
    for &id in &shapes {
        out.extend((id as u32).to_le_bytes());
    }
    let mut checks = Checks { pos: 0., normal: 1., uv: 0., shape: 0., total: 0, agree: 0, lod0: Vec::new() };
    let mut seen_groups: HashMap<u64, Vec<(usize, usize)>> = HashMap::new();
    let mut all_deltas: Vec<(f64, V)> = Vec::new();
    let mut longest = Largest::default();
    for mut p in model.parts.drain(..) {
        complete(&mut p);
        let (lo, hi) = bounds(vertices(&p))?;
        let (center, radius) = sphere(lo, hi, vertices(&p));
        doubles(&mut out, &center);
        doubles(&mut out, &[radius]);
        out.extend((p.slots.len() as u32).to_le_bytes());
        for &s in &p.slots {
            out.extend((s as u32).to_le_bytes());
        }
        if let Some(said) = &p.posed {
            said.write(&mut out);
        }
        let start = out.len();
        streams(&p, off, scale, &slot_of, &shapes, &mut out)?;
        let mut new_group = false;
        if !model.joints.is_empty() {
            let group_len = (32 + 6 * shapes.len()) * p.pos.len();
            let group = &out[start..start + group_len];
            let mut hasher = DefaultHasher::new();
            group.hash(&mut hasher);
            let h = hasher.finish();
            let bucket = seen_groups.entry(h).or_default();
            if !bucket.iter().any(|&(s, l)| l == group_len && &out[s..s + l] == group) {
                bucket.push((start, group_len));
                new_group = true;
            }
        }
        checks.check(
            &p,
            &out[start..],
            off,
            scale,
            &palette,
            &model.joints,
            &shapes,
            new_group.then_some(&mut all_deltas),
        )?;
        for pos in vertices(&p) {
            let sq = (pos[0] * pos[0] + pos[1] * pos[1]) + pos[2] * pos[2];
            if !sq.is_finite() {
                return None;
            }
            longest.add(sq, pos);
        }
    }
    let away = checks.away_count();
    doubles(&mut out, &[checks.pos, checks.normal, checks.uv, checks.shape]);
    for v in [checks.total, checks.agree, away] {
        out.extend(v.to_le_bytes());
    }
    longest.write(&mut out);
    if !model.joints.is_empty() {
        let m = all_deltas.len();
        if m == 0 {
            return None;
        }
        for rank in [m / 2, (m as f64 * 0.95) as usize, m - 1] {
            write_quantile_band(&mut out, &mut all_deltas, rank);
        }
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn nonfinite_half_is_declined() {
        for x in [f64::NAN, -f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
            assert_eq!(half(x), None);
        }
    }

    #[test]
    fn half_precision_uvs() {
        for h in 0..=u16::MAX {
            if h & 0x7c00 != 0x7c00 {
                assert_eq!(half(unpack_half(&h.to_le_bytes())), Some(h));
            }
        }
        assert_eq!(half(-0.), Some(0x8000));
        assert_eq!(half(2f64.powi(-25)), Some(0));
        assert_eq!(half(3. * 2f64.powi(-25)), Some(2));
        assert_eq!(half(1. + 2f64.powi(-11)), Some(0x3c00));
        assert_eq!(half(1. + 2f64.powi(-11) + f64::EPSILON), Some(0x3c01));
        assert_eq!(half(65520.), None);
    }
}
