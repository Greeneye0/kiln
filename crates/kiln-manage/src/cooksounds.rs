// SPDX-License-Identifier: MIT
//! Independent port of tools/kfc/kfc/sound.py::decode_qoa for soundcook's readback check.
//! KSC1, count, then (frames, channels, FramelessQOA, interleaved PCM16) per sound.
//! KSR1, then (SHA-256 of decoded PCM16, (signal, error) per channel) per sound,
//! followed by SHA-256 of the reply. Counts are u32 and sums u64, all little endian.

use std::ffi::OsString;
use std::io::{self, BufReader, Read, Write};

use sha2::{Digest, Sha256};

const MAX_INPUT: usize = 64 << 20;
const MAX_SOUNDS: usize = 4096;

pub fn is_cli_arg_os(args: &[OsString]) -> bool {
    matches!(args, [_, flag] if flag == "--cook-sounds")
}

pub fn run_stdio() -> i32 {
    #[cfg(unix)]
    if std::env::var_os("KILN_COOK_LOW").is_some_and(|v| v == "1") {
        crate::cook::lower_priority();
    }
    i32::from(batch(BufReader::new(io::stdin().lock()), io::stdout().lock()).is_err())
}

// round((index + 1) ** 2.75), then scale by ±(0.75, 2.5, 4.5, 7), ties away from zero.
const DEQUANT: [[i32; 8]; 16] = {
    let scale = [1, 7, 21, 45, 84, 138, 211, 304, 421, 562, 731, 928, 1157, 1419, 1715, 2048];
    let mut table = [[0; 8]; 16];
    let mut i = 0;
    while i < 16 {
        let mut j = 0;
        while j < 4 {
            let v = (scale[i] * [3, 10, 18, 28][j] + 2) / 4;
            table[i][2 * j] = v;
            table[i][2 * j + 1] = -v;
            j += 1;
        }
        i += 1;
    }
    table
};

fn check(qoa: &[u8], pcm: &mut [u8], channels: usize, reply: &mut Vec<u8>) {
    let mut sums = [(0u64, 0u64); 8];
    for (c, (signal, error)) in sums[..channels].iter_mut().enumerate() {
        let mut h = [0i32; 4];
        let mut w = [0i32, 0, -8192, 16384];
        let words = qoa.chunks_exact(8).skip(c).step_by(channels);
        let samples = pcm.chunks_mut(40 * channels);
        for (word, slice) in words.zip(samples) {
            let bits = u64::from_le_bytes(word.try_into().unwrap());
            let dq = &DEQUANT[(bits >> 60) as usize];
            for (i, pair) in slice.chunks_exact_mut(2).skip(c).step_by(channels).enumerate() {
                let residual = dq[((bits >> (57 - 3 * i)) & 7) as usize];
                // Only the low 32 bits of Python's dot product enter its arithmetic shift.
                // Keeping just those bits of the weights is equivalent even on hostile slices.
                let mut prediction = 0i32;
                let delta = residual >> 4;
                for j in 0..4 {
                    prediction = prediction.wrapping_add(h[j].wrapping_mul(w[j]));
                    w[j] = w[j].wrapping_add(if h[j] < 0 { -delta } else { delta });
                }
                let y = ((prediction >> 13) + residual).clamp(-32768, 32767);
                h = [h[1], h[2], h[3], y];
                let x = i64::from(i16::from_le_bytes([pair[0], pair[1]]));
                *signal += (x * x) as u64;
                *error += (x - i64::from(y)).pow(2) as u64;
                pair.copy_from_slice(&(y as i16).to_le_bytes());
            }
        }
    }
    reply.extend_from_slice(&Sha256::digest(pcm));
    for (signal, error) in &sums[..channels] {
        reply.extend(signal.to_le_bytes());
        reply.extend(error.to_le_bytes());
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
    if &magic != b"KSC1" || !(1..=MAX_SOUNDS).contains(&count) {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut remaining = MAX_INPUT;
    let mut reply = b"KSR1".to_vec();
    let mut data = Vec::new();
    for _ in 0..count {
        let frames = word(&mut r)?;
        let channels = word(&mut r)?;
        if !(1..=MAX_INPUT / 2).contains(&frames) || !matches!(channels, 1 | 2 | 4 | 6 | 8) {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let encoded = frames.div_ceil(20) * 8 * channels;
        let len = encoded + frames * channels * 2;
        remaining = remaining.checked_sub(len).ok_or(io::ErrorKind::InvalidData)?;
        data.clear();
        r.by_ref().take(len as u64).read_to_end(&mut data)?;
        if data.len() != len {
            return Err(io::ErrorKind::UnexpectedEof.into());
        }
        let (qoa, pcm) = data.split_at_mut(encoded);
        check(qoa, pcm, channels, &mut reply);
    }
    if r.read(&mut [0])? != 0 {
        return Err(io::ErrorKind::InvalidData.into());
    }
    w.write_all(&reply)?;
    w.write_all(&Sha256::digest(&reply))?;
    w.flush()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn one_frame_then_stereo_resets_prediction_and_ignores_padding() {
        let mut input = b"KSC1\x02\0\0\0".to_vec();
        for ch in [1u32, 2] {
            input.extend(1u32.to_le_bytes());
            input.extend(ch.to_le_bytes());
            input.extend([0; 8]);
            if ch == 2 {
                input.extend([255; 8]);
            }
            input.extend(3i16.to_le_bytes());
            if ch == 2 {
                input.extend(i16::MAX.to_le_bytes());
            }
        }
        let mut out = vec![];
        batch(&input[..], &mut out).unwrap();
        let mut want = b"KSR1".to_vec();
        for samples in [vec![1i16], vec![1i16, -14336]] {
            want.extend(Sha256::digest(samples.iter().flat_map(|v| v.to_le_bytes()).collect::<Vec<_>>()));
            want.extend(9u64.to_le_bytes());
            want.extend(4u64.to_le_bytes());
            if samples.len() == 2 {
                want.extend(32767u64.pow(2).to_le_bytes());
                want.extend(47103u64.pow(2).to_le_bytes());
            }
        }
        want.extend(Sha256::digest(&want));
        assert_eq!(out, want);
        for end in 0..input.len() {
            assert!(batch(&input[..end], Vec::new()).is_err());
        }
        input.push(0);
        assert!(batch(&input[..], Vec::new()).is_err());
    }

    #[test]
    fn refusal() {
        assert!(is_cli_arg_os(&["kiln".into(), "--cook-sounds".into()]));
        assert!(!is_cli_arg_os(&["kiln".into(), "--cook-sounds".into(), "".into()]));
        for (count, frames, channels) in [(0, 1, 1), (4097, 1, 1), (1, 0, 1), (1, 1, 0), (1, 1, 9), (1, u32::MAX, 8), (1, 1 << 24, 2)] {
            let mut input = b"KSC1".to_vec();
            for n in [count, frames, channels] {
                input.extend(n.to_le_bytes());
            }
            assert_eq!(batch(&input[..], Vec::new()).unwrap_err().kind(), io::ErrorKind::InvalidData);
        }
    }
}
