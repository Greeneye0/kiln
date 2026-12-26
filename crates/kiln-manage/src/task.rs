//! Progress reporting for long operations (install, import, modpack download, server start). The launcher turns
//! reports into `kiln://task` events; kilnctl prints them.

/// Receives progress from a long operation. `fraction` is 0..=1, or None when unknown.
pub trait Progress {
    fn report(&mut self, fraction: Option<f32>, message: &str);
    /// Marks a named stage independently of progress messages and fractions.
    fn stage(&mut self, _id: &str) {}
    /// Polled between steps; an operation that sees true stops and returns `ErrorCode::Canceled`.
    fn canceled(&self) -> bool {
        false
    }
}

/// Long, single-entry packages need progress and cancellation inside a file, too. Read at most one byte
/// past the expected size so even a false ZIP size cannot drive the write.
pub(crate) fn stream(mut input: impl std::io::Read, mut output: impl std::io::Write, size: u64,
    progress: &mut dyn Progress, action: &str) -> crate::Result<()> {
    let mut buf = vec![0u8; 256 << 10];
    let mut done = 0u64;
    loop {
        let want = (size - done).saturating_add(1).min(buf.len() as u64) as usize;
        let n = match input.read(&mut buf[..want]) {
            Ok(n) => n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e.into()),
        };
        if n == 0 && done == size { return Ok(()); }
        done += n as u64;
        if n == 0 || done > size {
            return Err(crate::Error::new(crate::ErrorCode::HashMismatch, "The file size changed while Kiln was reading it."));
        }
        bytes(progress, action, done, n)?;
        output.write_all(&buf[..n])?;
    }
}

pub(crate) fn bytes(progress: &mut dyn Progress, action: &str, done: u64, n: usize) -> crate::Result<()> {
    if done >> 22 != (done - n as u64) >> 22 {
        progress.report(None, &format!("{action} ({} MiB)", done >> 20));
    }
    if progress.canceled() { return Err(crate::Error::new(crate::ErrorCode::Canceled, "Canceled.")); }
    Ok(())
}

/// Ignores every report.
pub struct NoProgress;

impl Progress for NoProgress {
    fn report(&mut self, _fraction: Option<f32>, _message: &str) {}
}

/// One step of a longer operation: what it reports as 0..=1 is `from..=to` of the whole.
pub struct Share<'p> {
    inner: &'p mut dyn Progress,
    from: f32,
    to: f32,
}

impl<'p> Share<'p> {
    pub fn new(inner: &'p mut dyn Progress, from: f32, to: f32) -> Share<'p> {
        Share { inner, from, to }
    }
}

impl Progress for Share<'_> {
    fn report(&mut self, fraction: Option<f32>, message: &str) {
        self.inner.report(fraction.map(|f| self.from + f * (self.to - self.from)), message);
    }

    fn stage(&mut self, id: &str) {
        self.inner.stage(id);
    }

    fn canceled(&self) -> bool {
        self.inner.canceled()
    }
}

impl<F: FnMut(Option<f32>, &str)> Progress for F {
    fn report(&mut self, fraction: Option<f32>, message: &str) {
        self(fraction, message)
    }
}
