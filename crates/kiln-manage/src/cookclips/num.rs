// SPDX-License-Identifier: MIT
//! Floating-point primitives for [`super`]: CPython 3.12+'s compensated `sum()`, round-half-to-even,
//! quaternion and TRS math matching `tools/animcook/anicook/{gltfdoc,clips}.py` and `tools/kfc/kfc/anim.py`,
//! using the `libm` crate for `acos` and `sin` so results do not depend on the host C math library.

pub type V3 = [f64; 3];
pub type Quat = [f64; 4];
pub type Trs = (V3, Quat, V3);

pub const FPS: f64 = 60.0;
pub const SEG_FRAMES: usize = 63;
pub const ORIENT_VALUE_SCALE: f64 = 1.0 / 32767.0;
pub const ORIENT_TANGENT_SCALE: f64 = 1.0 / 131072.0;

#[inline(always)]
pub fn acos(x: f64) -> f64 {
    libm::acos(x)
}

#[inline(always)]
pub fn sin(x: f64) -> f64 {
    libm::sin(x)
}

/// CPython 3.14 `sum()` (and `tools/kfc/kfc/adding.py` on Python 3.10-3.13) started from int `0`:
/// Neumaier compensated summation of floats and of whole numbers standing after a float.
#[inline(always)]
pub fn py_sum(xs: &[f64]) -> f64 {
    let Some((&first, rest)) = xs.split_first() else {
        return 0.0;
    };
    let mut hi = 0.0 + first;
    let mut lo = 0.0f64;
    for &x in rest {
        let t = hi + x;
        if hi.abs() >= x.abs() {
            lo += (hi - t) + x;
        } else {
            lo += (x - t) + hi;
        }
        hi = t;
    }
    if lo != 0.0 && lo.is_finite() { hi + lo } else { hi }
}

/// `py_sum` of the four products, without its branch: a loop over frames can then run several at once.
/// Knuth's two-sum gives the exact rounding error of an addition whichever number is the larger one,
/// and that is what the two cases of `py_sum` give.
#[inline(always)]
pub fn dot4(a: &Quat, b: &Quat) -> f64 {
    let mut hi = 0.0 + a[0] * b[0];
    let mut lo = 0.0f64;
    for k in 1..4 {
        let x = a[k] * b[k];
        let t = hi + x;
        let v = t - hi;
        lo += (hi - (t - v)) + (x - v);
        hi = t;
    }
    if lo.is_finite() { hi + lo } else { hi }
}

#[inline(always)]
pub fn or1(x: f64) -> f64 {
    if x == 0.0 { 1.0 } else { x }
}

#[inline(always)]
pub fn qmul(a: &Quat, b: &Quat) -> Quat {
    let ([ax, ay, az, aw], [bx, by, bz, bw]) = (*a, *b);
    [
        aw * bx + ax * bw + ay * bz - az * by,
        aw * by - ax * bz + ay * bw + az * bx,
        aw * bz + ax * by - ay * bx + az * bw,
        aw * bw - ax * bx - ay * by - az * bz,
    ]
}

#[inline(always)]
pub fn qnorm(q: &Quat) -> Quat {
    let m = or1(dot4(q, q).sqrt());
    [q[0] / m, q[1] / m, q[2] / m, q[3] / m]
}

#[inline(always)]
pub fn qinv(q: &Quat) -> Quat {
    [-q[0], -q[1], -q[2], q[3]]
}

#[inline(always)]
pub fn qrot(q: &Quat, v: &V3) -> V3 {
    let [x, y, z, w] = *q;
    let tx = 2.0 * (y * v[2] - z * v[1]);
    let ty = 2.0 * (z * v[0] - x * v[2]);
    let tz = 2.0 * (x * v[1] - y * v[0]);
    [
        v[0] + w * tx + y * tz - z * ty,
        v[1] + w * ty + z * tx - x * tz,
        v[2] + w * tz + x * ty - y * tx,
    ]
}

/// Above this cosine two rotations are so near that [`slerp`] goes in a straight line.
pub const NEAR: f64 = 0.9995;

#[inline(always)]
pub fn nlerp(a: &Quat, b: &Quat, u: f64) -> Quat {
    qnorm(&std::array::from_fn(|i| a[i] + (b[i] - a[i]) * u))
}

#[inline(always)]
pub fn slerp(a: &Quat, b: &Quat, u: f64) -> Quat {
    let (mut b, mut d) = (*b, dot4(a, b));
    if d < 0.0 {
        b = [-b[0], -b[1], -b[2], -b[3]];
        d = -d;
    }
    if d > NEAR {
        return nlerp(a, &b, u);
    }
    let th = acos(if d < 1.0 { d } else { 1.0 });
    let s = sin(th);
    let ka = sin((1.0 - u) * th) / s;
    let kb = sin(u * th) / s;
    qnorm(&std::array::from_fn(|i| a[i] * ka + b[i] * kb))
}

#[inline(always)]
pub fn compose(parent: &Trs, child: &Trs) -> Trs {
    let (pt, pq, ps) = parent;
    let (ct, cq, cs) = child;
    let r = qrot(pq, &[ct[0] * ps[0], ct[1] * ps[1], ct[2] * ps[2]]);
    (
        [r[0] + pt[0], r[1] + pt[1], r[2] + pt[2]],
        qnorm(&qmul(pq, cq)),
        [cs[0] * ps[0], cs[1] * ps[1], cs[2] * ps[2]],
    )
}

#[inline(always)]
pub fn to_game(x: &Trs) -> Trs {
    ([-x.0[0], x.0[1], x.0[2]], [x.1[0], -x.1[1], -x.1[2], x.1[3]], x.2)
}

#[inline(always)]
pub fn qdeg(a: &Quat, b: &Quat) -> f64 {
    cos_deg(qcos(a, b))
}

/// The cosine [`qdeg`] takes the angle of, at most 1.
#[inline(always)]
pub fn qcos(a: &Quat, b: &Quat) -> f64 {
    let na = or1(dot4(a, a).sqrt());
    let nb = or1(dot4(b, b).sqrt());
    let d = dot4(a, b).abs() / (na * nb);
    if d < 1.0 { d } else { 1.0 }
}

#[inline(always)]
pub fn cos_deg(c: f64) -> f64 {
    2.0 * (acos(c) * (180.0 / std::f64::consts::PI))
}

/// Python's `round(x)` clamped to `[-32767, 32767]`; returns `None` for non-finite inputs.
#[inline(always)]
pub fn clamp16(x: f64) -> Option<i16> {
    if !x.is_finite() {
        return None;
    }
    Some(x.round_ties_even().clamp(-32767.0, 32767.0) as i16)
}

#[inline(always)]
pub fn hermite_basis(u: f64) -> [f64; 4] {
    let u2 = u * u;
    let u3 = u2 * u;
    [2.0 * u3 - 3.0 * u2 + 1.0, u3 - 2.0 * u2 + u, -2.0 * u3 + 3.0 * u2, u3 - u2]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn py_sum_uses_neumaier_compensation() {
        assert_eq!(py_sum(&[]), 0.0);
        assert_eq!(py_sum(&[42.5]), 42.5);
        // Plain left-to-right addition loses 1.0 against 1e16; Neumaier keeps it (CPython 3.12+).
        assert_eq!(py_sum(&[1e16, 1.0, -1e16]), 1.0);
        assert_eq!(py_sum(&[1.0, 1e16, -1e16]), 1.0);
        // Four-term dot-like sum where plain left-to-right and Neumaier differ by 1 ULP:
        // verified in CPython 3.14 (and adding.py): sum([1.0, 1e-16, 1e-16, 1e-16]) == 1.0000000000000002 (not 1.0)
        let got = py_sum(&[1.0, 1e-16, 1e-16, 1e-16]);
        assert_eq!(got.to_bits(), 1.0000000000000002f64.to_bits());
        // Whole numbers standing between floats (Python 3.12/3.13 left ints uncompensated here; 3.14 & adding.py compensate them):
        // verified in CPython 3.14: sum([1e-16, 1, 1e-16, -1]) == 2e-16 (3.12/3.13 gave 1e-16)
        assert_eq!(py_sum(&[1e-16, 1.0, 1e-16, -1.0]).to_bits(), 2e-16f64.to_bits());
        assert_eq!(py_sum(&[1.0, 0.0, 1e-16, 1e-16]).to_bits(), 1.0000000000000002f64.to_bits());
        assert_eq!(py_sum(&[0.0, 1.0, 1e-16, 1e-16]).to_bits(), 1.0000000000000002f64.to_bits());
        // Non-finite preservation
        assert_eq!(py_sum(&[f64::INFINITY, 1.0]), f64::INFINITY);
        assert_eq!(py_sum(&[f64::NEG_INFINITY, 1.0]), f64::NEG_INFINITY);
        assert!(py_sum(&[f64::INFINITY, f64::NEG_INFINITY]).is_nan());
        assert!(py_sum(&[1.0, f64::NAN]).is_nan());
        // Negative zero: `0.0 + (-0.0)` is `+0.0`, matching CPython `sum([-0.0])` started from int 0.
        assert_eq!(py_sum(&[-0.0]).to_bits(), 0.0f64.to_bits());
    }

    #[test]
    fn dot4_is_the_compensated_sum_of_the_products() {
        // xorshift: numbers of very different size and sign, so that sums cancel and either operand is the larger one
        let mut state = 0x9e37_79b9_7f4a_7c15u64;
        let mut next = || {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            let exp = (state % 80) as i32 - 40;
            ((state >> 12) as f64 / (1u64 << 51) as f64 - 1.0) * 2f64.powi(exp)
        };
        for round in 0..200_000 {
            let a: Quat = std::array::from_fn(|_| next());
            let mut b: Quat = std::array::from_fn(|_| next());
            if round % 3 == 0 {
                b[3] = -(a[0] * b[0] + a[1] * b[1] + a[2] * b[2]) / a[3];
            }
            let want = py_sum(&[a[0] * b[0], a[1] * b[1], a[2] * b[2], a[3] * b[3]]);
            assert_eq!(dot4(&a, &b).to_bits(), want.to_bits(), "{a:?} {b:?}");
        }
        let (one, zero) = ([1.0; 4], [0.0; 4]);
        for x in [f64::INFINITY, f64::NEG_INFINITY, 1e308, -1e308] {
            assert_eq!(dot4(&[x, x, 1.0, 1.0], &one).to_bits(), py_sum(&[x, x, 1.0, 1.0]).to_bits(), "{x}");
        }
        assert_eq!(dot4(&[-0.0; 4], &one).to_bits(), 0.0f64.to_bits());
        assert_eq!(dot4(&zero, &zero).to_bits(), 0.0f64.to_bits());
    }

    #[test]
    fn clamp16_rounds_half_to_even_and_clamps() {
        let cases = [
            (-3.5, -4),
            (-2.5, -2),
            (-1.5, -2),
            (-0.5, 0),
            (0.0, 0),
            (0.5, 0),
            (1.5, 2),
            (2.5, 2),
            (3.5, 4),
            (32766.5, 32766),
            (32767.4, 32767),
            (32767.5, 32767),
            (1e9, 32767),
            (-32766.5, -32766),
            (-32767.4, -32767),
            (-32768.0, -32767),
            (-1e9, -32767),
        ];
        for (x, want) in cases {
            assert_eq!(clamp16(x), Some(want), "clamp16({x})");
        }
        assert_eq!(clamp16(f64::NAN), None);
        assert_eq!(clamp16(f64::INFINITY), None);
        assert_eq!(clamp16(f64::NEG_INFINITY), None);
    }

    #[test]
    fn quaternion_operations_and_slerp() {
        let id = [0.0, 0.0, 0.0, 1.0];
        let half_pi = std::f64::consts::FRAC_PI_2;
        let qz90 = [0.0, 0.0, sin(half_pi / 2.0), libm::cos(half_pi / 2.0)];
        let qx90 = [sin(half_pi / 2.0), 0.0, 0.0, libm::cos(half_pi / 2.0)];

        // Identity & inverse
        assert_eq!(qmul(&id, &qz90), qz90);
        assert_eq!(qmul(&qz90, &id), qz90);
        let prod = qmul(&qz90, &qinv(&qz90));
        assert!(qdeg(&prod, &id) < 1e-12);

        // Zero quaternion norm stays finite (or1 avoids /0)
        assert_eq!(qnorm(&[0.0, 0.0, 0.0, 0.0]), [0.0, 0.0, 0.0, 0.0]);

        // Vector rotation: +X rotated +90 deg around Z -> +Y
        let v = qrot(&qz90, &[1.0, 0.0, 0.0]);
        assert!(v[0].abs() < 1e-15 && (v[1] - 1.0).abs() < 1e-15 && v[2].abs() < 1e-15, "{v:?}");

        // qdeg: sign invariance and 90-degree angle
        assert!(qdeg(&qz90, &[-qz90[0], -qz90[1], -qz90[2], -qz90[3]]) < 1e-12);
        assert!((qdeg(&id, &qz90) - 90.0).abs() < 1e-12);
        // Unnormalized constant-track quaternion still gives 0 degrees against normalized self
        assert!(qdeg(&[0.0, 0.0, 2.0 * qz90[2], 2.0 * qz90[3]], &qz90) < 1e-12);

        // slerp: shortest path across hemisphere flip (q vs -q_target)
        let neg_qz90 = [-qz90[0], -qz90[1], -qz90[2], -qz90[3]];
        let mid = slerp(&id, &neg_qz90, 0.5);
        assert!((qdeg(&id, &mid) - 45.0).abs() < 1e-12);
        assert!((qdeg(&mid, &qz90) - 45.0).abs() < 1e-12);

        // slerp: near-parallel linear path (d > 0.9995)
        let tiny = qnorm(&[0.0, 0.0, 1e-4, 1.0]);
        let half_tiny = slerp(&id, &tiny, 0.5);
        assert!((qdeg(&id, &half_tiny) - qdeg(&id, &tiny) / 2.0).abs() < 1e-9);

        // compose & to_game involution
        let p = ([1.0, 2.0, 3.0], qz90, [2.0, 2.0, 2.0]);
        let c = ([1.0, 0.0, 0.0], qx90, [0.5, 1.0, 1.5]);
        let w = compose(&p, &c);
        assert!((w.0[0] - 1.0).abs() < 1e-12 && (w.0[1] - 4.0).abs() < 1e-12 && (w.0[2] - 3.0).abs() < 1e-12);
        assert_eq!(w.2, [1.0, 2.0, 3.0]);
        assert_eq!(to_game(&to_game(&w)), w);
    }
}
