// SPDX-License-Identifier: MIT
//! Decode glTF buffer views, with the scene traversal and small matrices supplied by Python.
use super::geometry::{self, V, Weights};
use super::{MAX_INDICES, MAX_VERTICES};
use std::collections::BTreeSet;

struct Reader<'a>(&'a [u8]);

impl<'a> Reader<'a> {
    fn bytes(&mut self, n: usize) -> Option<&'a [u8]> {
        self.0.split_off(..n)
    }

    fn word(&mut self) -> Option<usize> {
        Some(u32::from_le_bytes(self.bytes(4)?.try_into().ok()?) as usize)
    }

    fn vector<const N: usize>(&mut self) -> Option<[f64; N]> {
        let mut out = [0.; N];
        for x in &mut out {
            *x = f64::from_le_bytes(self.bytes(8)?.try_into().ok()?);
            if !x.is_finite() {
                return None;
            }
        }
        Some(out)
    }

    fn transform(&mut self) -> Option<Option<Transform>> {
        match self.word()? {
            0 => Some(None),
            flag @ (1 | 2) => Some(Some(Transform {
                flip: flag == 2,
                m: [self.vector()?, self.vector()?, self.vector()?],
                nm: [self.vector()?, self.vector()?, self.vector()?],
            })),
            _ => None,
        }
    }

    fn view(&mut self, count: usize, dims: &[usize]) -> Option<Option<View<'a>>> {
        let kind = self.word()?;
        let size = match kind {
            0 => return Some(None),
            5121 => 1,
            5123 => 2,
            5125 | 5126 => 4,
            _ => return None,
        };
        let n = self.word()?;
        let norm = self.word()? != 0;
        let stride = self.word()?;
        if !dims.contains(&n) || stride < n * size {
            return None;
        }
        let bytes = self.bytes((count - 1).checked_mul(stride)?.checked_add(n * size)?)?;
        Some(Some(View { bytes, stride, n, kind, norm }))
    }
}

struct Transform {
    flip: bool,
    m: [[f64; 4]; 3],
    nm: [V; 3],
}

impl Transform {
    fn direction(&self, v: V) -> V {
        self.m.map(|[x, y, z, _]| geometry::dot([x, y, z], v))
    }
}

struct View<'a> {
    bytes: &'a [u8],
    stride: usize,
    n: usize,
    kind: usize,
    norm: bool,
}

impl View<'_> {
    fn get<const N: usize>(&self, i: usize) -> Option<[f64; N]> {
        let mut row = &self.bytes[i * self.stride..];
        let mut values = [1.; N];
        for x in values.get_mut(..self.n)? {
            *x = match self.kind {
                5121 => f64::from(row.split_off(..1)?[0]) / if self.norm { 255. } else { 1. },
                5123 => f64::from(u16::from_le_bytes(row.split_off(..2)?.try_into().ok()?)) / if self.norm { 65535. } else { 1. },
                5125 => f64::from(u32::from_le_bytes(row.split_off(..4)?.try_into().ok()?)),
                _ => f64::from(f32::from_le_bytes(row.split_off(..4)?.try_into().ok()?)),
            };
            if !x.is_finite() {
                return None;
            }
        }
        Some(values)
    }
}

pub(super) struct Model {
    pub parts: Vec<Part>,
    pub joints: Vec<V>,
}

#[derive(Default)]
pub(super) struct Part {
    pub lod: usize,
    pub pos: Vec<V>,
    pub normal: Vec<V>,
    pub tangent: Vec<[f64; 4]>,
    pub color: Vec<[f64; 4]>,
    pub uv: Vec<[f64; 2]>,
    pub source_normals: bool,
    pub weights: Vec<Weights>,
    pub slots: BTreeSet<usize>,
    pub indices: Vec<u16>,
}

pub(super) fn read(bytes: &[u8]) -> Option<Model> {
    let mut r = Reader(bytes);
    let nj = r.word()?;
    if nj > 65535 {
        return None;
    }
    let joints = (0..nj).map(|_| r.vector::<3>()).collect::<Option<Vec<_>>>()?;
    let mut parts = Vec::new();
    let (mut vertices, mut indices) = (MAX_VERTICES, MAX_INDICES);
    while !r.0.is_empty() {
        let mut p = Part { lod: r.word()?, ..Part::default() };
        let n = r.word()?;
        let ni = r.word()?;
        if !(1..=65535).contains(&n) || ni == 0 || ni % 3 != 0 || parts.len() >= 16384 {
            return None;
        }
        vertices = vertices.checked_sub(n)?;
        indices = indices.checked_sub(ni)?;
        let slots = r.word()?;
        let mut attach = None;
        let transform = if slots == 0 {
            let transform = r.transform()??;
            if nj != 0 {
                let j = r.word()?;
                let b = joints.get(j)?;
                if r.word()? != 0 {
                    attach = Some([-b[0], b[1], b[2]]);
                }
                p.weights = vec![[(j as u16, 255), (0, 0), (0, 0), (0, 0)]; n];
            }
            Some(transform)
        } else {
            if slots > 65535 || nj == 0 {
                return None;
            }
            let mut mapping = Vec::new();
            for _ in 0..slots {
                mapping.push((r.word()?, r.transform()?));
            }
            let js = r.view(n, &[4])??;
            let ws = r.view(n, &[4])??;
            if js.norm {
                return None;
            }
            for i in 0..n {
                let mut pairs = [(0u16, 0.); 4];
                let mut used = 0;
                for (s, w) in js.get::<4>(i)?.into_iter().zip(ws.get::<4>(i)?) {
                    if w > 0. {
                        let slot = s as usize;
                        let j = mapping.get(slot)?.0;
                        if j >= nj {
                            return None;
                        }
                        p.slots.insert(slot);
                        let at = pairs[..used].iter().position(|&(k, _)| k as usize == j).unwrap_or(used);
                        used = used.max(at + 1);
                        pairs[at].0 = j as u16;
                        pairs[at].1 += w;
                    }
                }
                p.weights.push(geometry::quantize(pairs)?);
            }
            mapping.swap_remove(*p.slots.first()?).1
        };
        let pos = r.view(n, &[3])??;
        let normal = r.view(n, &[3])?;
        let tangent = r.view(n, &[4])?;
        let uv = r.view(n, &[2])?;
        let color = r.view(n, &[3, 4])?;
        let ix = r.view(ni, &[1])?;
        if ix.as_ref().is_some_and(|v| v.norm || v.kind == 5126) || (ix.is_none() && ni != n) {
            return None;
        }
        p.source_normals = normal.is_some();
        p.pos.reserve(n);
        p.normal.reserve(n);
        p.tangent.reserve(n);
        p.color.reserve(n);
        p.uv.reserve(n);
        for i in 0..n {
            let mut x = pos.get::<3>(i)?;
            if let Some(t) = &transform {
                x = t.direction(x);
                for k in 0..3 {
                    x[k] += t.m[k][3];
                }
            }
            if let Some(offset) = attach {
                x = geometry::add(x, offset);
            }
            if !x.iter().all(|v| v.is_finite() && v.abs() <= f32::MAX as f64) {
                return None;
            }
            p.pos.push(x);
            if let Some(view) = &normal {
                let mut v = view.get(i)?;
                if let Some(t) = &transform {
                    v = t.nm.map(|row| geometry::dot(row, v));
                }
                p.normal.push(geometry::unit(v));
            }
            if let Some(view) = &tangent {
                let mut v = view.get(i)?;
                if let Some(t) = &transform {
                    let xyz = geometry::unit(t.direction([v[0], v[1], v[2]]));
                    v = [xyz[0], xyz[1], xyz[2], if t.flip { -v[3] } else { v[3] }];
                }
                p.tangent.push(v);
            }
            p.uv.push(if let Some(view) = &uv { view.get(i)? } else { [0.; 2] });
            p.color.push(if let Some(view) = &color { view.get(i)? } else { [1.; 4] });
        }
        p.indices.reserve(ni);
        for i in 0..ni {
            let j = if let Some(view) = &ix { view.get::<1>(i)?[0] as usize } else { i };
            if j >= n {
                return None;
            }
            p.indices.push(j as u16);
        }
        if transform.is_some_and(|t| t.flip) {
            for tri in p.indices.chunks_exact_mut(3) {
                tri.swap(1, 2);
            }
        }
        parts.push(p);
    }
    Some(Model { parts, joints })
}
