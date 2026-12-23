// SPDX-License-Identifier: MIT
//! Minimal binary glTF (.glb) animation reader for [`super`].
//!
//! Only plain `.glb` files with embedded BIN buffers, non-sparse accessors, and `LINEAR` samplers are decoded.
//! Anything else (`.gltf`, external/data URIs, sparse accessors, `CUBICSPLINE`, `STEP`, malformed chunks or
//! out-of-bounds views) returns `None` so Python's `anicook` handles that file or clip directly.

use std::collections::HashMap;
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

use serde_json::Value;

use super::num::{Quat, qnorm, slerp};

const MAX_JSON_CHUNK: usize = 128 * 1024 * 1024;
const MAX_EMPTY_ACCESSOR_VALS: usize = 1_000_000;

fn req_usize(v: &Value) -> Option<usize> {
    usize::try_from(v.as_u64()?).ok()
}

fn opt_usize(obj: &Value, key: &str) -> Option<usize> {
    match obj.get(key) {
        None | Some(Value::Null) => Some(0),
        Some(v) => req_usize(v),
    }
}

fn opt_bool(obj: &Value, key: &str) -> Option<bool> {
    match obj.get(key) {
        None | Some(Value::Null) => Some(false),
        Some(v) => v.as_bool(),
    }
}

pub struct Glb {
    pub doc: Value,
    pub bin: Vec<u8>,
}

pub struct Track {
    pub times: Vec<f64>,
    pub values: Vec<f64>,
    pub rot: bool,
}

impl Track {
    #[inline(always)]
    fn at(&self, i: usize) -> Quat {
        if self.rot {
            [self.values[4 * i], self.values[4 * i + 1], self.values[4 * i + 2], self.values[4 * i + 3]]
        } else {
            [self.values[3 * i], self.values[3 * i + 1], self.values[3 * i + 2], 0.0]
        }
    }

    pub fn eval(&self, t: f64) -> Quat {
        let ts = &self.times;
        let v = if t <= ts[0] {
            self.at(0)
        } else if t >= ts[ts.len() - 1] {
            self.at(ts.len() - 1)
        } else {
            let k = ts.partition_point(|x| *x <= t).saturating_sub(1);
            let k1 = (k + 1).min(ts.len() - 1);
            let d = ts[k1] - ts[k];
            let u = if d > 0.0 { (t - ts[k]) / d } else { 0.0 };
            let (a, b) = (self.at(k), self.at(k1));
            if self.rot {
                slerp(&a, &b, u)
            } else {
                [a[0] + (b[0] - a[0]) * u, a[1] + (b[1] - a[1]) * u, a[2] + (b[2] - a[2]) * u, 0.0]
            }
        };
        if self.rot { qnorm(&v) } else { v }
    }
}

impl Glb {
    /// Read a `.glb` file directly chunk-by-chunk (without double-buffering the BIN chunk).
    /// Returns `None` for non-`.glb`, missing JSON chunk, or truncated/invalid containers.
    pub fn read(path: &Path) -> Option<Glb> {
        let mut f = File::open(path).ok()?;
        let file_len = usize::try_from(f.metadata().ok()?.len()).ok()?;
        if file_len < 12 {
            return None;
        }
        let mut hdr = [0u8; 12];
        f.read_exact(&mut hdr).ok()?;
        if &hdr[0..4] != b"glTF" {
            return None;
        }
        let total = u32::from_le_bytes(hdr[8..12].try_into().ok()?) as usize;
        if total < 12 || total > file_len {
            return None;
        }
        let mut o = 12usize;
        let mut doc: Option<Value> = None;
        let mut bin: Option<Vec<u8>> = None;
        while o < total {
            if total - o < 8 {
                return None;
            }
            let mut ch = [0u8; 8];
            f.read_exact(&mut ch).ok()?;
            let clen = u32::from_le_bytes(ch[0..4].try_into().ok()?) as usize;
            let ctype = u32::from_le_bytes(ch[4..8].try_into().ok()?);
            let start = o.checked_add(8)?;
            let end = start.checked_add(clen)?;
            if end > total {
                return None;
            }
            if ctype == 0x4E4F534A {
                if clen > MAX_JSON_CHUNK {
                    return None;
                }
                let mut buf = vec![0u8; clen];
                f.read_exact(&mut buf).ok()?;
                doc = Some(serde_json::from_slice(&buf).ok()?);
            } else if ctype == 0x004E4942 && bin.is_none() {
                let mut buf = vec![0u8; clen];
                f.read_exact(&mut buf).ok()?;
                bin = Some(buf);
            } else {
                f.seek(SeekFrom::Current(i64::try_from(clen).ok()?)).ok()?;
            }
            o = end;
        }
        Some(Glb { doc: doc?, bin: bin.unwrap_or_default() })
    }

    pub fn from_bytes(raw: &[u8]) -> Option<Glb> {
        if raw.len() < 12 || &raw[0..4] != b"glTF" {
            return None;
        }
        let u = |o: usize| -> Option<usize> {
            let b: [u8; 4] = raw.get(o..o + 4)?.try_into().ok()?;
            Some(u32::from_le_bytes(b) as usize)
        };
        let total = u(8)?;
        if total < 12 || total > raw.len() {
            return None;
        }
        let mut o = 12usize;
        let mut doc: Option<Value> = None;
        let mut bin: Option<Vec<u8>> = None;
        while o < total {
            if total - o < 8 {
                return None;
            }
            let clen = u(o)?;
            let ctype = u(o + 4)?;
            let start = o.checked_add(8)?;
            let end = start.checked_add(clen)?;
            if end > total {
                return None;
            }
            if ctype == 0x4E4F534A {
                if clen > MAX_JSON_CHUNK {
                    return None;
                }
                doc = Some(serde_json::from_slice(&raw[start..end]).ok()?);
            } else if ctype == 0x004E4942 && bin.is_none() {
                bin = Some(raw[start..end].to_vec());
            }
            o = end;
        }
        Some(Glb { doc: doc?, bin: bin.unwrap_or_default() })
    }

    /// Decode an accessor's elements flat into `f64`, matching `tools/modelcook/cook/gltf.py:_accessor`.
    /// Returns `None` for sparse accessors, external/URI buffers, mismatched types, or out-of-bounds views.
    pub fn accessor(&self, index: usize, want_comps: usize) -> Option<Vec<f64>> {
        let a = self.doc.get("accessors")?.as_array()?.get(index)?;
        if a.get("sparse").is_some() {
            return None;
        }
        let n = match a.get("type")?.as_str()? {
            "SCALAR" => 1,
            "VEC2" => 2,
            "VEC3" => 3,
            "VEC4" => 4,
            "MAT4" => 16,
            _ => return None,
        };
        if n != want_comps {
            return None;
        }
        let count = req_usize(a.get("count")?)?;
        let total_vals = count.checked_mul(n)?;
        if total_vals > 64 * 1024 * 1024 {
            return None;
        }
        let Some(bv_idx_val) = a.get("bufferView") else {
            if total_vals > MAX_EMPTY_ACCESSOR_VALS {
                return None;
            }
            return Some(vec![0.0; total_vals]);
        };
        let bv_idx = req_usize(bv_idx_val)?;
        let bv = self.doc.get("bufferViews")?.as_array()?.get(bv_idx)?;
        let buf_idx = req_usize(bv.get("buffer")?)?;
        if buf_idx != 0 {
            return None;
        }
        // Buffer 0 must be the GLB's own BIN chunk (no external or data: URI).
        let buf0 = self.doc.get("buffers")?.as_array()?.first()?;
        if buf0.get("uri").is_some_and(|v| !v.is_null()) {
            return None;
        }
        let bv_off = opt_usize(bv, "byteOffset")?;
        let acc_off = opt_usize(a, "byteOffset")?;
        let base = bv_off.checked_add(acc_off)?;
        let norm = opt_bool(a, "normalized")?;
        let comp_type = a.get("componentType")?.as_u64()?;
        let (size, top): (usize, f64) = match comp_type {
            5120 => (1, 127.0),
            5121 => (1, 255.0),
            5122 => (2, 32767.0),
            5123 => (2, 65535.0),
            // 5125 (UNSIGNED_INT) stays Python int in cook/gltf.py and its squares can exceed f64's 53-bit exact range:
            // hand back to Python so exact integer sum() runs there.
            5126 => (4, 0.0),
            _ => return None,
        };
        let packed = size.checked_mul(n)?;
        let stride_raw = opt_usize(bv, "byteStride")?;
        let stride = if stride_raw == 0 { packed } else { stride_raw };
        if count > 0 {
            let last_end = base.checked_add(stride.checked_mul(count - 1)?)?.checked_add(packed)?;
            if last_end > self.bin.len() {
                return None;
            }
        }
        let mut out = Vec::with_capacity(total_vals);
        for e in 0..count {
            let eo = base + e * stride;
            for c in 0..n {
                let o = eo + c * size;
                let v = match comp_type {
                    5120 => (self.bin[o] as i8) as f64,
                    5121 => self.bin[o] as f64,
                    5122 => i16::from_le_bytes([self.bin[o], self.bin[o + 1]]) as f64,
                    5123 => u16::from_le_bytes([self.bin[o], self.bin[o + 1]]) as f64,
                    5126 => f32::from_le_bytes([self.bin[o], self.bin[o + 1], self.bin[o + 2], self.bin[o + 3]]) as f64,
                    _ => return None,
                };
                if norm && top > 0.0 {
                    let x = v / top;
                    out.push(if x > -1.0 { x } else { -1.0 });
                } else {
                    out.push(v);
                }
            }
        }
        Some(out)
    }

    /// Decode one animation's skeletal channels (`translation`, `rotation`, `scale`).
    /// Matches `gltfdoc.Doc.animations()`: unnamed animations are `animation<i>`, later duplicates win.
    /// Returns `None` if the animation does not exist, has no skeletal channels, uses non-`LINEAR`
    /// interpolation (`CUBICSPLINE`, `STEP`, ...), or has unsupported/invalid accessors.
    pub fn animation_channels(&self, anim_name: &str) -> Option<HashMap<usize, [Option<Track>; 3]>> {
        let anims = self.doc.get("animations")?.as_array()?;
        let mut found: Option<&Value> = None;
        for (ai, a) in anims.iter().enumerate() {
            let matched = match a.get("name") {
                None | Some(Value::Null) => anim_name == format!("animation{ai}"),
                Some(Value::String(s)) if s.is_empty() => anim_name == format!("animation{ai}"),
                Some(Value::String(s)) => s == anim_name,
                Some(_) => false,
            };
            if matched {
                found = Some(a);
            }
        }
        let a = found?;
        let channels = a.get("channels")?.as_array()?;
        let samplers = a.get("samplers")?.as_array()?;
        let mut out: HashMap<usize, [Option<Track>; 3]> = HashMap::new();
        for ch in channels {
            let Some(target) = ch.get("target") else { continue };
            let node_val = match target.get("node") {
                None | Some(Value::Null) => continue,
                Some(v) => v,
            };
            let Some(path) = target.get("path").and_then(Value::as_str) else { continue };
            let (which, comps, rot) = match path {
                "translation" => (0, 3, false),
                "rotation" => (1, 4, true),
                "scale" => (2, 3, false),
                _ => continue,
            };
            let node = req_usize(node_val)?;
            let s_idx = req_usize(ch.get("sampler")?)?;
            let s = samplers.get(s_idx)?;
            let interp = match s.get("interpolation") {
                None | Some(Value::Null) => "LINEAR",
                Some(v) => v.as_str()?,
            };
            if interp != "LINEAR" {
                return None;
            }
            let in_acc = req_usize(s.get("input")?)?;
            let out_acc = req_usize(s.get("output")?)?;
            let times = self.accessor(in_acc, 1)?;
            let values = self.accessor(out_acc, comps)?;
            if times.is_empty() || values.len() != times.len() * comps {
                return None;
            }
            if !times.iter().all(|x| x.is_finite()) || !values.iter().all(|x| x.is_finite()) {
                return None;
            }
            if !times.windows(2).all(|w| w[0] <= w[1]) {
                return None;
            }
            out.entry(node).or_default()[which] = Some(Track { times, values, rot });
        }
        if out.is_empty() {
            return None;
        }
        Some(out)
    }
}
