// SPDX-License-Identifier: MIT
//! A model shaped in a pose, put into its skeleton's rest pose vertex by vertex, as cook/skin.py's
//! _to_rest does it. Python has worked out the matrices of every bone. What it must say of the result
//! goes back as counts, because it knows the names.
use std::collections::{BTreeMap, HashMap};

use super::geometry::{Affine, Largest, V, Weights, det, direction, hypot3, mirror, point, sub, unit};
use crate::cookclips::num::py_sum;

const SQUASHED: f64 = 0.05;
const FAR_FACTOR: f64 = 2.;
const FAR_BEYOND: f64 = 1.;

pub(super) enum Bone {
    /// Scaled to nothing in the file, so there is no way back from it.
    Flat,
    Solid(Box<Solid>),
}

pub(super) struct Solid {
    pub to_rest: Affine,
    pub to_file: Affine,
    pub size: f64,
    /// What turns the normals of a mesh stretched by its node first. The outer None: this bone can't say.
    pub stretch: Option<Option<[V; 3]>>,
}

#[derive(Clone, Copy)]
struct Solved {
    m: Affine,
    mirrors: bool,
    lead: u16,
    alone: bool,
}

/// Vertices, and how many of them hang on each joint.
#[derive(Default)]
struct Tally(u32, BTreeMap<u16, u32>);

impl Tally {
    fn add(&mut self, weights: &[(u16, u8)]) {
        self.0 += 1;
        for &(j, _) in weights {
            *self.1.entry(j).or_default() += 1;
        }
    }

    fn write(&self, out: &mut Vec<u8>) {
        out.extend(self.0.to_le_bytes());
        out.extend((self.1.len() as u32).to_le_bytes());
        for (&j, n) in &self.1 {
            out.extend(u32::from(j).to_le_bytes());
            out.extend(n.to_le_bytes());
        }
    }
}

pub(super) struct Pose {
    solid: BTreeMap<u16, Box<Solid>>,
    stretch: Option<[V; 3]>,
    solved: HashMap<Weights, Solved>,
    said: Said,
}

#[derive(Default)]
pub(super) struct Said {
    squashed: Tally,
    far: Tally,
    furthest: Largest,
}

impl Said {
    pub fn write(&self, out: &mut Vec<u8>) {
        self.squashed.write(out);
        self.far.write(out);
        self.furthest.write(out);
    }
}

/// One vertex on its way: position, normal, tangent.
pub(super) type Vertex = (V, Option<V>, Option<[f64; 4]>);

impl Pose {
    /// bones: every joint the primitive has weight on. None when all of them are flat.
    pub fn new(bones: BTreeMap<u16, Bone>) -> Option<Self> {
        let solid: BTreeMap<_, _> = bones
            .into_iter()
            .filter_map(|(j, bone)| match bone {
                Bone::Flat => None,
                Bone::Solid(s) => Some((j, s)),
            })
            .collect();
        let stretch = solid.values().find_map(|b| b.stretch).flatten();
        (!solid.is_empty()).then(|| Self { solid, stretch, solved: HashMap::new(), said: Said::default() })
    }

    pub fn said(self) -> Said {
        self.said
    }

    fn solve(&self, weights: &[(u16, u8)]) -> Option<Solved> {
        let alone = |j: u16, alone| {
            let m = self.solid[&j].to_rest;
            Solved { m, mirrors: det(&m) < 0., lead: j, alone }
        };
        let mut used: Vec<(f64, &Solid)> = Vec::with_capacity(4);
        let mut lead = None;
        for (j, w) in weights {
            if let Some(b) = self.solid.get(j) {
                lead.get_or_insert(*j);
                used.push((f64::from(*w), b));
            }
        }
        let Some(lead) = lead else {
            return Some(alone(*self.solid.first_key_value()?.0, false));
        };
        if used.len() == 1 {
            return Some(alone(lead, false));
        }
        let total: f64 = used.iter().map(|x| x.0).sum(); // whole numbers
        let mut blend = [[0.; 4]; 3];
        for (r, row) in blend.iter_mut().enumerate() {
            for (c, x) in row.iter_mut().enumerate() {
                let mut terms = [0.; 4];
                for (t, (w, b)) in terms.iter_mut().zip(&used) {
                    *t = w / total * b.to_file[r][c];
                }
                *x = fsum(&terms[..used.len()])?;
            }
        }
        let size = used[0].1.size;
        if size == 0. {
            return None;
        }
        Some(match undo(&blend) {
            Some(m) if norm(&m)? / size <= 1. / SQUASHED => Solved { m, mirrors: det(&m) < 0., lead, alone: false },
            _ => alone(lead, true),
        })
    }

    /// The vertex at rest, and whether its triangles turn over; its blend shapes' deltas go along. joints: where
    /// each joint is at rest, in the game's space. None leaves the model to Python.
    pub fn place<'a>(
        &mut self,
        joints: &[V],
        weights: &Weights,
        (p, normal, tangent): Vertex,
        deltas: impl Iterator<Item = &'a mut V>,
    ) -> Option<(Vertex, bool)> {
        let n = weights.iter().take_while(|x| x.1 > 0).count();
        let mut key = [(0, 0); 4];
        key[..n].copy_from_slice(&weights[..n]);
        let s = match self.solved.get(&key) {
            Some(s) => *s,
            None => {
                let s = self.solve(&key[..n])?;
                self.solved.insert(key, s);
                s
            }
        };
        for d in deltas {
            *d = direction(&s.m, *d);
        }
        let q = point(&s.m, p);
        let normal = normal.map(|v| unit(direction(&s.m, self.stretch.map_or(v, |m| m.map(|row| super::geometry::dot(row, v))))));
        let tangent = tangent.map(|[x, y, z, w]| {
            let [x, y, z] = unit(direction(&s.m, [x, y, z]));
            [x, y, z, if s.mirrors { -w } else { w }]
        });
        if s.alone {
            self.said.squashed.add(&key[..n]);
        } else if n > 1 {
            let origin = mirror(*joints.get(s.lead as usize)?);
            let was = hypot3(sub(point(&self.solid[&s.lead].to_rest, p), origin));
            let delta = sub(q, origin);
            let now = hypot3(delta);
            let limit = FAR_FACTOR * was + FAR_BEYOND;
            // Python's math.dist may round otherwise in its last places, and only it decides so close a case.
            if !limit.is_finite() || !now.is_finite() || (now - limit).abs() <= 1e-12 * limit {
                return None;
            }
            if now > limit {
                self.said.far.add(&key[..n]);
                self.said.furthest.add(now, delta);
            }
        }
        Some(((q, normal, tangent), s.mirrors))
    }
}

/// CPython's math.fsum: the exact sum of at most nine numbers, rounded once. None for a sum that isn't a number.
fn fsum(xs: &[f64]) -> Option<f64> {
    let mut parts = [0f64; 9];
    let mut n = 0;
    for &x in xs {
        let mut x = x;
        let mut kept = 0;
        for i in 0..n {
            let mut y = parts[i];
            if x.abs() < y.abs() {
                std::mem::swap(&mut x, &mut y);
            }
            let hi = x + y;
            let lo = y - (hi - x);
            if lo != 0. {
                parts[kept] = lo;
                kept += 1;
            }
            x = hi;
        }
        n = kept;
        if !x.is_finite() {
            return None;
        }
        if x != 0. {
            *parts.get_mut(n)? = x;
            n += 1;
        }
    }
    let Some((&last, mut rest)) = parts[..n].split_last() else {
        return Some(0.);
    };
    let mut hi = last;
    while let Some((&y, below)) = rest.split_last() {
        let x = hi;
        hi = x + y;
        let lo = y - (hi - x);
        rest = below;
        if lo != 0. {
            // Half way between two numbers: what is left below decides, not the even one.
            if below.last().is_some_and(|&z| (lo < 0. && z < 0.) || (lo > 0. && z > 0.)) {
                let y = lo * 2.;
                let x = hi + y;
                if y == x - hi {
                    hi = x;
                }
            }
            break;
        }
    }
    hi.is_finite().then_some(hi)
}

/// skin._norm3
fn norm(m: &Affine) -> Option<f64> {
    let mut squares = [0.; 9];
    for (s, x) in squares.iter_mut().zip(m.iter().flat_map(|row| &row[..3])) {
        *s = x * x;
    }
    fsum(&squares).map(f64::sqrt)
}

/// skin._undo
fn undo(m: &Affine) -> Option<Affine> {
    let d = det(m);
    if d == 0. {
        return None;
    }
    let a = |r: usize, c: usize| m[r % 3][c % 3];
    let inv: [V; 3] = std::array::from_fn(|i| {
        std::array::from_fn(|j| (a(j + 1, i + 1) * a(j + 2, i + 2) - a(j + 1, i + 2) * a(j + 2, i + 1)) / d)
    });
    let out = inv.map(|[x, y, z]| [x, y, z, -py_sum(&[x * m[0][3], y * m[1][3], z * m[2][3]])]);
    (norm(m)? * norm(&out)? < 1e6 && out.iter().flatten().all(|x| x.is_finite())).then_some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exact_sums() {
        let tiny = 2f64.powi(-53);
        for (xs, sum) in [
            (&[][..], 0.),
            (&[-0.], 0.),
            (&[1e100, 1., -1e100, 1e-100], 1.),
            (&[1., tiny], 1.),
            (&[1., tiny, 1e-300], 1. + 2. * tiny),
            (&[1., tiny, -1e-300], 1.),
            (&[0.1; 9], 0.9),
            (&[0.1, 0.2, 0.3, -0.6], 2.7755575615628914e-17),
        ] {
            assert_eq!(fsum(xs), Some(sum), "{xs:?}");
        }
        assert_eq!(fsum(&[f64::MAX, f64::MAX]), None);
        assert_eq!(fsum(&[f64::NAN]), None);
        assert_eq!(fsum(&[f64::INFINITY]), None);
    }

    #[test]
    fn there_and_back() {
        let m = [[0., -2., 0., 5.], [2., 0., 0., -1.], [0., 0., 0.5, 3.]];
        assert_eq!(undo(&m), Some([[0., 0.5, 0., 0.5], [-0.5, 0., 0., 2.5], [0., 0., 2., -6.]]));
        for flat in [[[0.; 4]; 3], [[1., 0., 0., 0.], [0., 1., 0., 0.], [0., 0., 1e-8, 0.]], [[f64::MAX; 4]; 3]] {
            assert_eq!(undo(&flat), None);
        }
    }
}
