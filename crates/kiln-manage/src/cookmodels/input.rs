// SPDX-License-Identifier: MIT
//! Decode glTF buffer views, with the scene traversal and small matrices supplied by Python.
use super::geometry::{self, Affine, V, Weights};
use super::pose::{Bone, Pose, Said, Solid};
use std::collections::{BTreeMap, BTreeSet};

const SHAPE_IDS: usize = 26; // kfc.mesh.BLEND_SHAPES, in order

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

    fn matrix<const N: usize>(&mut self) -> Option<[[f64; N]; 3]> {
        Some([self.vector()?, self.vector()?, self.vector()?])
    }

    /// A bone of a model shaped in a pose. The inner None: only Python can say what becomes of it.
    fn bone(&mut self) -> Option<Option<Bone>> {
        Some(match self.word()? {
            0 => Some(Bone::Flat),
            1 => Some(Bone::Solid(Box::new(Solid {
                to_rest: self.matrix()?,
                to_file: self.matrix()?,
                size: self.vector::<1>()?[0],
                stretch: match self.word()? {
                    0 => None,
                    1 => Some(None),
                    2 => Some(Some(self.matrix()?)),
                    _ => return None,
                },
            }))),
            2 => None,
            _ => return None,
        })
    }

    /// The model's swinging lines, each checked by chains.plan: a joint swings in one line and anchors none.
    fn lines(&mut self, joints: usize) -> Option<Vec<Line>> {
        let mut swinging = BTreeSet::new();
        let count = self.word()?;
        if count > joints {
            return None;
        }
        let lines = (0..count)
            .map(|_| {
                let of_set = self.word()? != 0;
                let anchor = self.word()?;
                let links = self.word()?;
                if anchor >= joints || !(1..=8).contains(&links) {
                    return None;
                }
                let joints = (0..links)
                    .map(|_| self.word().filter(|&j| j < joints && swinging.insert(j)).map(|j| j as u16))
                    .collect::<Option<_>>()?;
                Some(Line { of_set, anchor: anchor as u16, joints })
            })
            .collect::<Option<Vec<_>>>()?;
        lines.iter().all(|l| !swinging.contains(&(l.anchor as usize))).then_some(lines)
    }

    fn transform(&mut self) -> Option<Option<Transform>> {
        match self.word()? {
            0 => Some(None),
            flag @ (1 | 2) => Some(Some(Transform {
                flip: flag == 2,
                m: self.matrix()?,
                nm: self.matrix()?,
            })),
            _ => None,
        }
    }

    /// The blend shapes of a part, in the order of their ids. An accessor may be sparse: the numbers of a view
    /// (or zeros), and others for some of the vertices.
    fn shapes(&mut self, count: usize, ids: &mut BTreeSet<usize>, max_shapes: usize) -> Option<Vec<Shape>> {
        let mut shapes: Vec<Shape> = Vec::new();
        for _ in 0..self.word()? {
            let id = self.word()?;
            ids.insert(id);
            if id >= SHAPE_IDS || ids.len() > max_shapes || shapes.last().is_some_and(|s| s.id >= id) {
                return None;
            }
            let mut deltas = vec![[0.; 3]; count];
            if let Some(view) = self.view(count, &[3])? {
                for (i, d) in deltas.iter_mut().enumerate() {
                    *d = view.get(i)?;
                }
            }
            let changed = self.word()?;
            if changed > count {
                return None;
            }
            if changed > 0 {
                let (at, to) = (self.view(changed, &[1])??, self.view(changed, &[3])??);
                if at.norm || at.kind == 5126 {
                    return None;
                }
                for i in 0..changed {
                    *deltas.get_mut(at.get::<1>(i)?[0] as usize)? = to.get(i)?;
                }
            }
            shapes.push(Shape { id, deltas });
        }
        Some(shapes)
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
    m: Affine,
    nm: [V; 3],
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
    pub lines: Vec<Line>,
}

/// Swinging joints, root to tip. A bone set's line is on the models with weight on it, a model's own always.
pub(super) struct Line {
    pub of_set: bool,
    pub anchor: u16,
    pub joints: Vec<u16>,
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
    pub posed: Option<Said>,
    pub shapes: Vec<Shape>,
}

/// One blend shape of a part: what it adds to each position. id: its place among the game's shapes.
pub(super) struct Shape {
    pub id: usize,
    pub deltas: Vec<V>,
}

pub(super) fn read(bytes: &[u8], mut vertices: usize, mut indices: usize) -> Option<Model> {
    let mut r = Reader(bytes);
    let nj = r.word()?;
    if nj > 65535 {
        return None;
    }
    let joints = (0..nj).map(|_| r.vector::<3>()).collect::<Option<Vec<_>>>()?;
    let shaped = r.word()? != 0;
    let lines = r.lines(nj)?;
    if shaped && nj == 0 {
        return None;
    }
    // Each shape is stored on every vertex, even when only the last part names it.
    let max_shapes = super::MAX_DELTAS.checked_div(vertices)?;
    let mut shape_ids = BTreeSet::new();
    let mut parts = Vec::new();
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
        let mut bones = BTreeMap::new();
        let transform = if slots == 0 {
            let transform = r.transform()??;
            if nj != 0 {
                let j = r.word()?;
                let b = joints.get(j)?;
                if r.word()? != 0 {
                    attach = Some(geometry::mirror(*b));
                }
                if shaped {
                    bones.insert(j as u16, r.bone()??);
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
                let j = r.word()?;
                mapping.push(if shaped { (j, None, r.bone()?) } else { (j, r.transform()?, None) });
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
            if shaped {
                for &slot in &p.slots {
                    let (j, _, bone) = &mut mapping[slot];
                    let bone = bone.take()?;
                    bones.entry(*j as u16).or_insert(bone);
                }
            }
            mapping.swap_remove(*p.slots.first()?).1
        };
        let mut pose = if shaped { Some(Pose::new(bones)?) } else { None };
        let mut turned = Vec::new();
        let pos = r.view(n, &[3])??;
        let normal = r.view(n, &[3])?;
        let tangent = r.view(n, &[4])?;
        let uv = r.view(n, &[2])?;
        let color = r.view(n, &[3, 4])?;
        let ix = r.view(ni, &[1])?;
        if ix.as_ref().is_some_and(|v| v.norm || v.kind == 5126) || (ix.is_none() && ni != n) {
            return None;
        }
        p.shapes = r.shapes(n, &mut shape_ids, max_shapes)?;
        if nj == 0 && !p.shapes.is_empty() {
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
                x = geometry::point(&t.m, x);
                for shape in &mut p.shapes {
                    shape.deltas[i] = geometry::direction(&t.m, shape.deltas[i]);
                }
            }
            if let Some(offset) = attach {
                x = geometry::add(x, offset);
            }
            let mut v = match &normal {
                Some(view) => Some(view.get(i)?),
                None => None,
            };
            if let Some(t) = &transform {
                v = v.map(|v| geometry::unit(t.nm.map(|row| geometry::dot(row, v))));
            } else if !shaped {
                v = v.map(geometry::unit);
            }
            let mut w = match &tangent {
                Some(view) => Some(view.get::<4>(i)?),
                None => None,
            };
            if let Some(t) = &transform {
                w = w.map(|[x, y, z, w]| {
                    let [x, y, z] = geometry::unit(geometry::direction(&t.m, [x, y, z]));
                    [x, y, z, if t.flip { -w } else { w }]
                });
            }
            if let Some(pose) = &mut pose {
                let turns;
                ((x, v, w), turns) = pose.place(&joints, &p.weights[i], (x, v, w), p.shapes.iter_mut().map(|s| &mut s.deltas[i]))?;
                turned.push(turns);
            }
            if !x.iter().all(|v| v.is_finite() && v.abs() <= f32::MAX as f64) {
                return None;
            }
            p.pos.push(x);
            p.normal.extend(v);
            p.tangent.extend(w);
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
        if let Some(pose) = pose {
            for tri in p.indices.chunks_exact_mut(3) {
                if turned[tri[0] as usize] {
                    tri.swap(1, 2);
                }
            }
            p.posed = Some(pose.said());
        }
        parts.push(p);
    }
    (vertices == 0 && indices == 0).then_some(Model { parts, joints, lines })
}
