// SPDX-License-Identifier: MIT
//! Binary model batches from modelcook/cook/native.py. One mesh per worker, in request order.
//! No file access. Python owns the recipe and can repeat any job, including a failed batch.

mod geometry;
mod input;
mod pack;

use std::ffi::OsString;
use std::io::{self, BufReader, BufWriter, Read, Write};
use std::thread;

use sha2::{Digest, Sha256};

const MAX_BATCH: usize = 16;
const MAX_INPUT: usize = 128 << 20;
const MAX_VERTICES: usize = 1_000_000;
const MAX_INDICES: usize = 6_000_000;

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
    if &magic != b"KMM1" || !(1..=MAX_BATCH).contains(&count) {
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
        w.write_all(b"KMR1")?;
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
        for bad in [b"junk".as_slice(), b"KMM1\x11\0\0\0", b"KMM1\x01\0\0\0\xff\xff\xff\xff", b"KMM1\x01\0\0\0\x08\0\0\0abc"] {
            assert!(batch(bad, Vec::new()).is_err());
        }
        let mut out = Vec::new();
        let mut input = b"KMM1\x02\0\0\0".to_vec();
        input.extend([0; 24]);
        batch(&input[..], &mut out).unwrap();
        assert_eq!(out, b"KMR1\0\0\0\0\0\0\0\0");
        for (offset, cap) in [(8, MAX_INPUT), (12, MAX_VERTICES), (16, MAX_INDICES)] {
            let mut bad = input.clone();
            bad[offset..offset + 4].copy_from_slice(&(cap as u32).to_le_bytes());
            bad[offset + 12] = 1;
            assert!(batch(&bad[..], Vec::new()).is_err());
        }
    }
}
