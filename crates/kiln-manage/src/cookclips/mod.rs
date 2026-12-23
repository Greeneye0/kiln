// SPDX-License-Identifier: MIT
//! Compiled skeletal clip cooker (`--cook-clips` hidden entry point for `kiln` and the Kiln Launcher).
//!
//! Reads one binary request (`KCC1`) for a single `animcook` clips step from stdin, cooks the step's
//! supported glTF clips in parallel across worker threads, and streams binary results (`KCR1`) to stdout
//! in the request's job order. Numbers cross the pipe as exact 8-byte little-endian IEEE-754 doubles.
//! Any clip that cannot be handled here (cubic/step interpolation, root motion, sparse accessors,
//! non-`.glb` files, invalid inputs) is answered with status `0` (`Fallback`) so Python makes it.

pub mod clip;
pub mod glb;
pub mod num;

use std::collections::HashSet;
use std::io::{self, BufReader, BufWriter, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Condvar, Mutex, OnceLock};

use clip::{ClipJob, ClipOut, RetargetPlan, Skel, StepContext, cook_one};
use glb::Glb;
use num::Trs;

/// Hidden first argument recognised by `kiln` and `kiln-launcher`.
pub const ARG: &str = "--cook-clips";
pub const REQ_MAGIC: &[u8; 4] = b"KCC1";
pub const RESP_MAGIC: &[u8; 4] = b"KCR1";

pub const STATUS_FALLBACK: u8 = 0;
pub const STATUS_OK: u8 = 1;

static HELPER: OnceLock<PathBuf> = OnceLock::new();

/// Registers the program (`kiln` or `kiln-launcher`) that handles [`ARG`], so [`crate::cooktools`] can
/// pass it to `animcook` via `KILN_COOK_CLIPS`.
pub fn set_helper(exe: PathBuf) {
    let _ = HELPER.set(exe);
}

/// The registered [`ARG`] helper executable, if the current process registered itself.
pub fn helper() -> Option<&'static Path> {
    HELPER.get().map(PathBuf::as_path)
}

const MAX_THREADS: usize = 64;
const MAX_JOINTS: usize = 65_535;
const MAX_JOBS: usize = 65_535;
const MAX_STRING_LEN: usize = 1024 * 1024;

/// Exact argument match (`<program> --cook-clips` and nothing else).
pub fn is_cli_arg(args: &[String]) -> bool {
    matches!(args, [_, flag] if flag == ARG)
}

/// Entry point for `<program> --cook-clips`: reads stdin, streams results to stdout, returns exit code.
pub fn run_stdio() -> i32 {
    let stdin = io::stdin();
    let stdout = io::stdout();
    match run_request(BufReader::new(stdin.lock()), BufWriter::new(stdout.lock())) {
        Ok(()) => 0,
        Err(_) => 1,
    }
}

struct BinReader<R> {
    r: R,
}

impl<R: Read> BinReader<R> {
    fn u8(&mut self) -> io::Result<u8> {
        let mut b = [0u8; 1];
        self.r.read_exact(&mut b)?;
        Ok(b[0])
    }

    fn u16(&mut self) -> io::Result<u16> {
        let mut b = [0u8; 2];
        self.r.read_exact(&mut b)?;
        Ok(u16::from_le_bytes(b))
    }

    fn u32(&mut self) -> io::Result<u32> {
        let mut b = [0u8; 4];
        self.r.read_exact(&mut b)?;
        Ok(u32::from_le_bytes(b))
    }

    fn i32(&mut self) -> io::Result<i32> {
        let mut b = [0u8; 4];
        self.r.read_exact(&mut b)?;
        Ok(i32::from_le_bytes(b))
    }

    fn u64(&mut self) -> io::Result<u64> {
        let mut b = [0u8; 8];
        self.r.read_exact(&mut b)?;
        Ok(u64::from_le_bytes(b))
    }

    fn f64(&mut self) -> io::Result<f64> {
        let mut b = [0u8; 8];
        self.r.read_exact(&mut b)?;
        Ok(f64::from_le_bytes(b))
    }

    fn string(&mut self) -> io::Result<String> {
        let len = self.u32()? as usize;
        if len > MAX_STRING_LEN {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "string too large"));
        }
        let mut buf = vec![0u8; len];
        self.r.read_exact(&mut buf)?;
        String::from_utf8(buf).map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))
    }

    fn trs(&mut self) -> io::Result<Trs> {
        let t = [self.f64()?, self.f64()?, self.f64()?];
        let q = [self.f64()?, self.f64()?, self.f64()?, self.f64()?];
        let s = [self.f64()?, self.f64()?, self.f64()?];
        Ok((t, q, s))
    }

    fn skel(&mut self) -> io::Result<Option<Skel>> {
        let n = self.u32()? as usize;
        if n == 0 || n > MAX_JOINTS {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "invalid joint count"));
        }
        let mut parents = Vec::with_capacity(n);
        for _ in 0..n {
            parents.push(self.u16()?);
        }
        let mut rest = Vec::with_capacity(n);
        for _ in 0..n {
            rest.push(self.trs()?);
        }
        Ok(Skel::new(parents, rest))
    }
}

fn write_result<W: Write>(w: &mut W, res: Option<&ClipOut>) -> io::Result<()> {
    match res {
        None => {
            w.write_all(&[STATUS_FALLBACK])?;
        }
        Some(c) => {
            w.write_all(&[STATUS_OK])?;
            let raw_len = u32::try_from(c.raw.len()).map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "clip too large"))?;
            w.write_all(&raw_len.to_le_bytes())?;
            w.write_all(&c.raw)?;
            w.write_all(&c.frames.to_le_bytes())?;
            w.write_all(&c.duration.to_le_bytes())?;
            w.write_all(&[u8::from(c.is_loop)])?;
            w.write_all(&c.segments.to_le_bytes())?;
            w.write_all(&c.keys.to_le_bytes())?;
            w.write_all(&c.err_rot_deg.to_le_bytes())?;
            w.write_all(&c.err_pos.to_le_bytes())?;
            w.write_all(&c.err_scale.to_le_bytes())?;
            let wn = u32::try_from(c.warnings.len()).map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "too many warnings"))?;
            w.write_all(&wn.to_le_bytes())?;
            for msg in &c.warnings {
                let b = msg.as_bytes();
                let blen = u32::try_from(b.len()).map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "warning too long"))?;
                w.write_all(&blen.to_le_bytes())?;
                w.write_all(b)?;
            }
        }
    }
    w.flush()
}

struct ParsedRequest {
    threads: usize,
    ctx: Option<StepContext>,
    jobs: Vec<ClipJob>,
}

fn read_request<R: Read>(reader: R) -> io::Result<ParsedRequest> {
    let mut r = BinReader { r: reader };
    let mut magic = [0u8; 4];
    r.r.read_exact(&mut magic)?;
    if &magic != REQ_MAGIC {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "bad magic"));
    }
    let threads = (r.u32()? as usize).clamp(1, MAX_THREADS);
    let glb_path = PathBuf::from(r.string()?);
    let hierarchy_hash = r.u64()?;
    let src_opt = r.skel()?;
    let src_n = match &src_opt {
        Some(s) => s.rest.len(),
        None => return Err(io::Error::new(io::ErrorKind::InvalidData, "invalid source skeleton")),
    };

    let mut node_of = Vec::with_capacity(src_n);
    let mut node_set = HashSet::with_capacity(src_n);
    for _ in 0..src_n {
        let v = r.i32()?;
        if v < 0 {
            node_of.push(None);
        } else {
            let idx = v as usize;
            node_of.push(Some(idx));
            node_set.insert(idx);
        }
    }
    let mut rest = Vec::with_capacity(src_n);
    for _ in 0..src_n {
        rest.push(r.trs()?);
    }
    let mut above = Vec::with_capacity(src_n);
    for _ in 0..src_n {
        let has = r.u8()?;
        above.push(if has != 0 { Some(r.trs()?) } else { None });
    }

    let has_retarget = r.u8()? != 0;
    let mut retarget_valid = true;
    let mut retarget = None;
    if has_retarget {
        let dst_opt = r.skel()?;
        let dst = match dst_opt {
            Some(d) => d,
            None => return Err(io::Error::new(io::ErrorKind::InvalidData, "invalid target skeleton")),
        };
        let dst_n = dst.rest.len();
        let mut pairs = Vec::with_capacity(dst_n);
        for _ in 0..dst_n {
            let v = r.i32()?;
            if v < 0 {
                pairs.push(None);
            } else if (v as usize) < src_n {
                pairs.push(Some(v as usize));
            } else {
                retarget_valid = false;
                pairs.push(None);
            }
        }
        let mut translate = Vec::with_capacity(dst_n);
        for _ in 0..dst_n {
            translate.push(r.u8()? != 0);
        }
        let scale = r.f64()?;
        if !scale.is_finite() || scale <= 0.0 {
            retarget_valid = false;
        }
        let mut ref_poses = Vec::with_capacity(src_n);
        for _ in 0..src_n {
            ref_poses.push(r.trs()?);
        }
        let mut dst_rest = Vec::with_capacity(dst_n);
        for _ in 0..dst_n {
            dst_rest.push(r.trs()?);
        }
        retarget = Some(RetargetPlan { dst, pairs, translate, scale, ref_poses, dst_rest });
    }

    let job_count = r.u32()? as usize;
    if job_count > MAX_JOBS {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "too many jobs"));
    }
    let mut jobs = Vec::with_capacity(job_count);
    for _ in 0..job_count {
        let animation = r.string()?;
        let flags = r.u8()?;
        let rot_tol = r.f64()?;
        let pos_tol = r.f64()?;
        let scale_tol = r.f64()?;
        jobs.push(ClipJob {
            animation,
            is_loop: (flags & 1) != 0,
            supported: (flags & 2) != 0,
            rot_tol,
            pos_tol,
            scale_tol,
        });
    }

    let ctx = if retarget_valid {
        Glb::read(&glb_path).map(|glb| StepContext {
            glb,
            src: src_opt.unwrap(),
            retarget,
            node_of,
            node_set,
            rest,
            above,
            hierarchy_hash,
        })
    } else {
        None
    };

    Ok(ParsedRequest { threads, ctx, jobs })
}

/// Process a binary request from `reader` and stream binary results to `writer`.
pub fn run_request<R: Read, W: Write>(reader: R, mut writer: W) -> io::Result<()> {
    let req = read_request(reader)?;
    writer.write_all(RESP_MAGIC)?;
    writer.flush()?;

    let Some(ctx) = req.ctx else {
        for _ in 0..req.jobs.len() {
            write_result(&mut writer, None)?;
        }
        return Ok(());
    };
    if req.jobs.is_empty() {
        return Ok(());
    }

    let workers = req.threads.min(req.jobs.len()).max(1);
    if workers == 1 {
        for job in &req.jobs {
            let res = cook_one(&ctx, job);
            write_result(&mut writer, res.as_ref())?;
        }
        return Ok(());
    }

    let next_job = AtomicUsize::new(0);
    let cancelled = AtomicBool::new(false);
    let slots: Mutex<Vec<Option<Option<ClipOut>>>> = Mutex::new((0..req.jobs.len()).map(|_| None).collect());
    let ready = Condvar::new();

    let mut write_err: Option<io::Error> = None;
    std::thread::scope(|scope| {
        for _ in 0..workers {
            scope.spawn(|| {
                loop {
                    if cancelled.load(Ordering::Relaxed) {
                        break;
                    }
                    let i = next_job.fetch_add(1, Ordering::Relaxed);
                    if i >= req.jobs.len() {
                        break;
                    }
                    let res = cook_one(&ctx, &req.jobs[i]);
                    let mut guard = slots.lock().unwrap();
                    guard[i] = Some(res);
                    ready.notify_one();
                }
            });
        }

        for i in 0..req.jobs.len() {
            let res = {
                let mut guard = slots.lock().unwrap();
                while guard[i].is_none() {
                    guard = ready.wait(guard).unwrap();
                }
                guard[i].take().unwrap()
            };
            if let Err(e) = write_result(&mut writer, res.as_ref()) {
                cancelled.store(true, Ordering::Relaxed);
                write_err = Some(e);
                break;
            }
        }
    });

    match write_err {
        Some(e) => Err(e),
        None => Ok(()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cli_arg_is_strict_single_flag() {
        let a = |xs: &[&str]| std::iter::once("kiln").chain(xs.iter().copied()).map(str::to_string).collect::<Vec<_>>();
        assert!(is_cli_arg(&a(&["--cook-clips"])));
        assert!(!is_cli_arg(&a(&[])));
        assert!(!is_cli_arg(&a(&["--cook-clips", "extra"])));
        assert!(!is_cli_arg(&a(&["--mcp", "--cook-clips"])));
    }

    #[test]
    fn bad_magic_is_rejected() {
        let mut out = Vec::new();
        assert!(run_request(&b"NOPE"[..], &mut out).is_err());
    }
}
