// SPDX-License-Identifier: MIT
//! The operations of cook/{geometry,gltf,skin}.py in source order. In particular, a dot
//! product written out in Python is different from one computed with sum().
use std::collections::BTreeMap;

use super::input::Part;
use crate::cookclips::num::py_sum;

pub(super) type V = [f64; 3];
pub(super) type Affine = [[f64; 4]; 3];
pub(super) type Weights = [(u16, u8); 4];

pub(super) fn add(a: V, b: V) -> V {
    [a[0] + b[0], a[1] + b[1], a[2] + b[2]]
}

pub(super) fn sub(a: V, b: V) -> V {
    [a[0] - b[0], a[1] - b[1], a[2] - b[2]]
}

pub(super) fn dot(a: V, b: V) -> f64 {
    a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
}

pub(super) fn cross([x, y, z]: V, [a, b, c]: V) -> V {
    [y * c - z * b, z * a - x * c, x * b - y * a]
}

pub(super) fn mirror([x, y, z]: V) -> V {
    [-x, y, z]
}

pub(super) fn direction(m: &Affine, v: V) -> V {
    m.map(|[x, y, z, _]| dot([x, y, z], v))
}

pub(super) fn point(m: &Affine, v: V) -> V {
    let [x, y, z] = direction(m, v);
    [x + m[0][3], y + m[1][3], z + m[2][3]]
}

pub(super) fn det([a, b, c]: &Affine) -> f64 {
    a[0] * (b[1] * c[2] - b[2] * c[1]) - a[1] * (b[0] * c[2] - b[2] * c[0]) + a[2] * (b[0] * c[1] - b[1] * c[0])
}

/// The length of a vector, right to its last few places. Python's own differs there from version to version.
pub(super) fn hypot3(v: V) -> f64 {
    let v = v.map(f64::abs);
    let most = v[0].max(v[1]).max(v[2]);
    if most == 0. {
        return 0.;
    }
    most * py_sum(&v.map(|x| x / most * (x / most))).sqrt()
}

pub(super) fn abs_key(v: V) -> [u64; 3] {
    v.map(|x| x.abs().to_bits())
}

/// The vectors that may be the longest, for Python to measure in its own way.
#[derive(Default)]
pub(super) struct Largest(f64, Vec<(f64, V)>);

impl Largest {
    /// size: of v, or its square: only the order counts, to a few units in the last place.
    pub fn add(&mut self, size: f64, v: V) {
        let keep = |most: f64| most * (1. - 8. * f64::EPSILON);
        if size > self.0 {
            self.0 = size;
            self.1.retain(|x| x.0 >= keep(size));
        }
        if size >= keep(self.0) {
            self.1.push((size, v));
        }
    }

    pub fn write(&self, out: &mut Vec<u8>) {
        let once: BTreeMap<_, _> = self.1.iter().map(|&(_, v)| (abs_key(v), v)).collect();
        out.extend((once.len() as u32).to_le_bytes());
        for x in once.values().flatten() {
            out.extend(x.to_le_bytes());
        }
    }
}

pub(super) fn unit(v: V) -> V {
    let len = py_sum(&v.map(|x| x * x)).sqrt();
    if len == 0. { v } else { v.map(|x| x / len) }
}

fn norm(v: V, fallback: V) -> V {
    let len = dot(v, v).sqrt();
    if len > 1e-12 { v.map(|x| x / len) } else { fallback }
}

pub(super) fn quantize(mut pairs: [(u16, f64); 4]) -> Option<Weights> {
    // Stable order among equal weights and among equal remainders. Duplicates have
    // already been added in the glTF's order, before this first sort.
    pairs.sort_by(|a, b| b.1.total_cmp(&a.1));
    let total = py_sum(&pairs.map(|(_, w)| w));
    if total <= 0. {
        return None;
    }
    let scaled = pairs.map(|(_, w)| w / total * 255.);
    let mut out = std::array::from_fn(|i| (pairs[i].0, scaled[i] as u8));
    let missing = 255usize.checked_sub(out.iter().map(|&(_, w)| w as usize).sum())?;
    let mut order = [0usize, 1, 2, 3];
    let rem = scaled.map(f64::fract);
    order.sort_by(|&a, &b| rem[b].total_cmp(&rem[a]));
    for &i in order.get(..missing)? {
        out[i].1 = out[i].1.checked_add(1)?;
    }
    out.sort_by_key(|&(_, w)| std::cmp::Reverse(w));
    Some(out)
}

pub(super) fn complete(p: &mut Part) {
    let n = p.pos.len();
    if p.normal.is_empty() {
        p.normal.resize(n, [0.; 3]);
        for tri in p.indices.chunks_exact(3) {
            let [a, b, c] = points(&p.pos, tri);
            let face = cross(sub(b, a), sub(c, a));
            for &i in tri {
                let v = &mut p.normal[i as usize];
                *v = add(*v, face);
            }
        }
        for v in &mut p.normal {
            *v = norm(*v, [0., 1., 0.]);
        }
    }
    if !p.tangent.is_empty() {
        return;
    }
    let mut tan = vec![[0.; 3]; n];
    let mut bit = vec![[0.; 3]; n];
    for tri in p.indices.chunks_exact(3) {
        let [a, b, c] = points(&p.pos, tri);
        let (u, v) = (sub(b, a), sub(c, a));
        let [a, b, c] = points(&p.uv, tri);
        let (du1, dv1) = (b[0] - a[0], b[1] - a[1]);
        let (du2, dv2) = (c[0] - a[0], c[1] - a[1]);
        let det = du1 * dv2 - du2 * dv1;
        if det.abs() < 1e-20 {
            continue;
        }
        let r = 1. / det;
        let s = std::array::from_fn(|i| (u[i] * dv2 - v[i] * dv1) * r);
        let t = std::array::from_fn(|i| (v[i] * du1 - u[i] * du2) * r);
        for &i in tri {
            let i = i as usize;
            tan[i] = add(tan[i], s);
            bit[i] = add(bit[i], t);
        }
    }
    for ((&normal, t), b) in p.normal.iter().zip(tan).zip(bit) {
        let d = dot(normal, t);
        let mut x = sub(t, normal.map(|v| v * d));
        if dot(x, x) < 1e-20 {
            x = cross(normal, if normal[2].abs() < 0.9 { [0., 0., 1.] } else { [1., 0., 0.] });
        }
        let v = norm(x, [1., 0., 0.]);
        let w = if dot(cross(normal, v), b) < 0. { -1. } else { 1. };
        p.tangent.push([v[0], v[1], v[2], w]);
    }
}

pub(super) fn points<T: Copy>(values: &[T], indices: &[u16]) -> [T; 3] {
    std::array::from_fn(|i| values[indices[i] as usize])
}

pub(super) fn bounds(mut it: impl Iterator<Item = V>) -> Option<(V, V)> {
    let mut lo = it.next()?;
    let mut hi = lo;
    for p in it {
        for i in 0..3 {
            // Keep the first signed zero, like min and max.
            if p[i] < lo[i] {
                lo[i] = p[i];
            }
            if p[i] > hi[i] {
                hi[i] = p[i];
            }
        }
    }
    Some((lo, hi))
}

pub(super) fn sphere(lo: V, hi: V, it: impl Iterator<Item = V>) -> (V, f64) {
    let center = add(lo, hi).map(|x| x / 2.);
    let radius = it.map(|p| sub(p, center)).map(|v| dot(v, v)).fold(0., f64::max).sqrt();
    (center, radius)
}
