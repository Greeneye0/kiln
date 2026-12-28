// SPDX-License-Identifier: MIT
//! Binary model batches from modelcook/cook/native.py. One mesh per worker, in request order.
//! No file access. Python owns the recipe and can repeat any job, including a failed batch.

mod geometry;
mod input;
mod pack;
mod pose;

use std::ffi::OsString;
use std::io::{self, BufReader, BufWriter, Read, Write};
use std::thread;

use sha2::{Digest, Sha256};

const MAX_BATCH: usize = 16;
const MAX_INPUT: usize = 128 << 20;
const MAX_VERTICES: usize = 1_000_000;
const MAX_INDICES: usize = 6_000_000;
/// Vertices times blend shapes of one model.
const MAX_DELTAS: usize = 4_000_000;

pub fn is_cli_arg_os(args: &[OsString]) -> bool {
    matches!(args, [_, flag] if flag == "--cook-models")
}

pub fn run_stdio() -> i32 {
    #[cfg(unix)]
    if std::env::var_os("KILN_COOK_LOW").is_some_and(|v| v == "1") {
        crate::cook::lower_priority();
    }
    let stdin = io::stdin();
    let stdout = io::stdout();
    match batch(BufReader::new(stdin.lock()), BufWriter::new(stdout.lock())) {
        Ok(()) => 0,
        Err(_) => 1,
    }
}

fn word(r: &mut impl Read) -> io::Result<usize> {
    let mut b = [0; 4];
    r.read_exact(&mut b)?;
    Ok(u32::from_le_bytes(b) as usize)
}

fn batch(mut r: impl Read, mut w: impl Write) -> io::Result<()> {
    let mut magic = [0; 4];
    r.read_exact(&mut magic)?;
    let count = word(&mut r)?;
    if &magic != b"KMM3" || !(1..=MAX_BATCH).contains(&count) {
        return Err(io::ErrorKind::InvalidData.into());
    }
    thread::scope(|scope| {
        let mut workers = Vec::new();
        let mut remaining = MAX_INPUT;
        let mut vertices = MAX_VERTICES;
        let mut indices = MAX_INDICES;
        for _ in 0..count {
            let len = word(&mut r)?;
            let nv = word(&mut r)?;
            let ni = word(&mut r)?;
            remaining = remaining.checked_sub(len).ok_or(io::ErrorKind::InvalidData)?;
            vertices = vertices.checked_sub(nv).ok_or(io::ErrorKind::InvalidData)?;
            indices = indices.checked_sub(ni).ok_or(io::ErrorKind::InvalidData)?;
            let mut frame = Vec::new();
            r.by_ref().take(len as u64).read_to_end(&mut frame)?;
            if frame.len() != len {
                return Err(io::ErrorKind::UnexpectedEof.into());
            }
            workers.push(thread::Builder::new().spawn_scoped(scope, move || {
                let model = input::read(&frame, nv, ni)?;
                drop(frame);
                pack::encode(model)
            })?);
        }
        w.write_all(b"KMR3")?;
        for worker in workers {
            if let Ok(Some(body)) = worker.join() {
                w.write_all(&(body.len() as u32).to_le_bytes())?;
                w.write_all(&Sha256::digest(&body))?;
                w.write_all(&body)?;
            } else {
                w.write_all(&0u32.to_le_bytes())?;
            }
        }
        w.flush()
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn framing() {
        assert!(is_cli_arg_os(&["kiln".into(), "--cook-models".into()]));
        assert!(!is_cli_arg_os(&["kiln".into(), "--cook-models".into(), "".into()]));
        for bad in [b"junk".as_slice(), b"KMM2\x01\0\0\0", b"KMM3\x11\0\0\0", b"KMM3\x01\0\0\0\xff\xff\xff\xff", b"KMM3\x01\0\0\0\x08\0\0\0abc"] {
            assert!(batch(bad, Vec::new()).is_err());
        }
        let mut out = Vec::new();
        let mut input = b"KMM3\x02\0\0\0".to_vec();
        input.extend([0; 24]);
        batch(&input[..], &mut out).unwrap();
        assert_eq!(out, b"KMR3\0\0\0\0\0\0\0\0");
        for (offset, cap) in [(8, MAX_INPUT), (12, MAX_VERTICES), (16, MAX_INDICES)] {
            let mut bad = input.clone();
            bad[offset..offset + 4].copy_from_slice(&(cap as u32).to_le_bytes());
            bad[offset + 12] = 1;
            assert!(batch(&bad[..], Vec::new()).is_err());
        }
    }

    fn words(out: &mut Vec<u8>, values: &[u32]) {
        out.extend(values.iter().flat_map(|v| v.to_le_bytes()));
    }

    fn floats(out: &mut Vec<u8>, values: impl IntoIterator<Item = f32>) {
        out.extend(values.into_iter().flat_map(f32::to_le_bytes));
    }

    fn doubles(out: &mut Vec<u8>, values: impl IntoIterator<Item = f64>) {
        out.extend(values.into_iter().flat_map(f64::to_le_bytes));
    }

    /// Two triangles between three bones, two of them a line, bent when `shaped`.
    fn frame(shaped: bool) -> Vec<u8> {
        let mut f = Vec::new();
        words(&mut f, &[4]);
        doubles(&mut f, (0..12).map(f64::from));
        words(&mut f, &[shaped as u32, 1, 1, 0, 2, 2, 3]);
        words(&mut f, &[0, 4, 6, 3]);
        for j in 1..4u32 {
            words(&mut f, &[j, 1]);
            let turned = [0., -1., 0., f64::from(j), 1., 0., 0., 0., 0., 0., 1., 0.5];
            doubles(&mut f, turned);
            if shaped {
                doubles(&mut f, [0., 1., 0., 0., -1., 0., 0., f64::from(j), 0., 0., 1., -0.5, 1.]);
                words(&mut f, &[2]);
            }
            doubles(&mut f, [1., 0., 0., 0., 1., 0., 0., 0., 1.]);
        }
        words(&mut f, &[5121, 4, 0, 4]);
        f.extend([0, 1, 0, 0, 1, 2, 0, 0, 2, 0, 1, 0, 0, 0, 0, 0]);
        words(&mut f, &[5126, 4, 0, 16]);
        floats(&mut f, [0.5, 0.5, 0., 0., 0.7, 0.3, 0., 0., 0.4, 0.3, 0.3, 0., 1., 0., 0., 0.]);
        for _ in 0..2 {
            words(&mut f, &[5126, 3, 0, 12]);
            floats(&mut f, [0., 0., 1., 1., 0., 0., 0., 1., 0., 1., 1., 1.]);
        }
        words(&mut f, &[0, 0, 0]);
        words(&mut f, &[5123, 1, 0, 2]);
        f.extend([0, 0, 1, 0, 2, 0, 2, 0, 1, 0, 3, 0]);
        words(&mut f, &[2, 0, 5126, 3, 0, 12]);
        floats(&mut f, [0.25; 12]);
        words(&mut f, &[0, 7, 0, 1, 5125, 1, 0, 4, 3, 5126, 3, 0, 12]);
        floats(&mut f, [0.5; 3]);
        f
    }

    #[test]
    fn sparse_indices_must_be_unsigned_and_unnormalized() {
        let mut f = frame(false);
        // The last shape has one sparse row: two view headers, one index and three floats.
        let at = f.len() - 48;
        for (kind, norm) in [(5126u32, 0u32), (5125, 1)] {
            f[at..at + 4].copy_from_slice(&kind.to_le_bytes());
            f[at + 8..at + 12].copy_from_slice(&norm.to_le_bytes());
            assert!(input::read(&f, 4, 6).is_none());
        }
    }

    #[test]
    fn zero_filled_shapes_count_towards_the_model_budget() {
        let mut f = Vec::new();
        words(&mut f, &[1]);
        doubles(&mut f, [0.; 3]);
        words(&mut f, &[0, 0]);
        // Only the last triangle has targets. Every earlier vertex still needs a row for each.
        for n in [65535, 65535, 65535, 3] {
            words(&mut f, &[0, n, 3, 0, 1]);
            doubles(&mut f, [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0.]);
            doubles(&mut f, [1., 0., 0., 0., 1., 0., 0., 0., 1.]);
            words(&mut f, &[0, 0, 5126, 3, 0, 12]);
            f.resize(f.len() + n as usize * 12, 0);
            words(&mut f, &[0, 0, 0, 0, 5121, 1, 0, 1]);
            f.extend([0, 1, 2]);
            words(&mut f, &[0]);
        }
        let last = f.len() - 4;
        for count in [20u32, 21] {
            f.truncate(last);
            words(&mut f, &[count]);
            for id in 0..count {
                words(&mut f, &[id, 0, 0]);
            }
            let vertices = 3 * 65535 + 3;
            assert_eq!(input::read(&f, vertices, 12).is_some(), vertices * count as usize <= MAX_DELTAS);
        }
    }

    /// A frame that says anything at all is declined or cooked, and never ends the helper.
    #[test]
    fn every_word_broken_in_turn() {
        let cook = |f: &[u8]| input::read(f, 4, 6).and_then(pack::encode);
        for shaped in [false, true] {
            let good = frame(shaped);
            assert!(cook(&good).is_some());
            let mut kept = 0;
            for at in (0..good.len()).step_by(4) {
                assert!(cook(&good[..at]).is_none());
                for word in [0, 1, 3, 9, 0xffff, 0x7f7f_ffff, 0x7ff0_0000, 0x7fef_ffff, 0x8000_0000, 0x7fff_ffff, u32::MAX] {
                    let mut bad = good.clone();
                    let end = good.len().min(at + 4);
                    bad[at..end].copy_from_slice(&word.to_le_bytes()[..end - at]);
                    kept += cook(&bad).is_some() as usize;
                }
            }
            assert!(kept > 0);
        }
    }
}
