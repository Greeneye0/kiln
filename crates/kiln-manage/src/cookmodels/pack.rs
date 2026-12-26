// SPDX-License-Identifier: MIT
//! Pack planar PNTCT and skin streams. Read them back against the source, using
//! the f32 scale and offset that the reflected RenderModel stores.
use std::collections::BTreeSet;

use super::geometry::{V, bounds, complete, cross, dot, points, sphere, sub};
use super::input::{Model, Part};
use crate::cookclips::num::py_sum;

const Q: f64 = 2_097_151.;

fn doubles(out: &mut Vec<u8>, values: &[f64]) {
    for x in values {
        out.extend(x.to_le_bytes());
    }
}

fn mirror([x, y, z]: V) -> V {
    [-x, y, z]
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
    if x >= 65520. {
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

fn streams(p: &Part, off: V, scale: V, palette: &[u16], out: &mut Vec<u8>) -> Option<()> {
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
                packed[i] = palette.binary_search(&j).ok()? as u8;
                packed[i + 4] = w;
            }
        }
        out.extend(packed);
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

struct Checks {
    pos: f64,
    normal: f64,
    uv: f64,
    total: u32,
    agree: u32,
}

impl Checks {
    fn check(&mut self, p: &Part, raw: &[u8], off: V, scale: V, palette: &[u16], joints: &[V]) -> Option<Vec<u8>> {
        let n = p.pos.len();
        let mut positions = Vec::new();
        let mut normals = Vec::new();
        let mut deltas = Vec::new();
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
                doubles(&mut deltas, &sub(q, joints[palette[row[0] as usize] as usize]));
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
        }
        Some(deltas)
    }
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
    let used: BTreeSet<_> = model.parts.iter().flat_map(|p| p.weights.iter().flatten()).filter(|x| x.1 > 0).map(|x| x.0).collect();
    if used.len() > 256 {
        return None;
    }
    let palette: Vec<_> = used.into_iter().collect();
    let mut out = Vec::new();
    for v in [lo, hi, off, scale, center] {
        doubles(&mut out, &v);
    }
    doubles(&mut out, &[radius]);
    out.extend((palette.len() as u32).to_le_bytes());
    for &j in &palette {
        out.extend(j.to_le_bytes());
    }
    let mut checks = Checks { pos: 0., normal: 1., uv: 0., total: 0, agree: 0 };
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
        let start = out.len();
        streams(&p, off, scale, &palette, &mut out)?;
        let deltas = checks.check(&p, &out[start..], off, scale, &palette, &model.joints)?;
        out.extend(deltas);
        // Python's ** and math.dist use host-specific rounding. Leave the two
        // scalar reductions there, even for meshes made by this program.
        for pos in vertices(&p) {
            doubles(&mut out, &pos);
        }
    }
    doubles(&mut out, &[checks.pos, checks.normal, checks.uv]);
    for v in [checks.total, checks.agree] {
        out.extend(v.to_le_bytes());
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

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
