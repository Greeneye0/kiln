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
