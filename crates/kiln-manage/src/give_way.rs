//! Giving way: a background cook ([`crate::cook_ahead`]) never makes anybody wait and never gets anybody refused.
//! Whoever is about to take a game's lock, a mod folder's lock or to change the data folder says so with [`ask`]: the
//! background cooks there stop, put back what they had set aside and let go, and [`ask`] returns once they have. Until
//! the [`Asked`] is dropped none starts there again.
//!
//! Across threads and processes (the launcher, a second one, kilnctl): two lock files for each place in the system's
//! temp folder, beside the cook folder locks. `<place>.run` is held shared by the background cooks that work there,
//! `<place>.want` by those who ask. A cook takes `run` and then looks at `want`; whoever asks takes `want` and then
//! waits for `run`: whichever comes second sees the other.

use crate::util::LockedFile;
use std::cell::Cell;
use std::fs::{File, OpenOptions, TryLockError};
use std::marker::PhantomData;
use std::path::Path;
use std::time::{Duration, Instant};

/// How long [`ask`] waits for a background cook to let go. A cook looks every tenth of a second, then only stops its
/// tool and puts its folders back; the rest of this time is for a slow disk.
pub const WAIT: Duration = Duration::from_secs(20);

thread_local! {
    /// The [`Background`]s this thread holds: what it takes itself asks nobody.
    static BACKGROUND: Cell<u32> = const { Cell::new(0) };
}

fn file(place: &Path, ext: &str) -> Option<File> {
    use sha2::Digest;
    let real = std::fs::canonicalize(place).unwrap_or_else(|_| place.to_path_buf());
    let dir = std::env::temp_dir().join("kiln-cook-locks");
    std::fs::create_dir_all(&dir).ok()?;
    let key = crate::hash::hex(&sha2::Sha256::digest(real.to_string_lossy().as_bytes())[..12]);
    OpenOptions::new().create(true).truncate(false).read(true).write(true).open(dir.join(format!("{key}.{ext}"))).ok()
}

/// What [`ask`] holds: no background cook starts at its place while it lives.
#[derive(Debug)]
#[must_use]
pub struct Asked {
    _want: Option<LockedFile>,
}

/// Asks the background cooks at `place` (a game's folder, a mod's folder, the data folder) to stop, waits until they
/// have (at most [`WAIT`]) and holds them off until the answer is dropped. Never fails: where the lock files cannot be
/// made, no background cook runs either. On a background cook's own thread it asks nobody.
pub fn ask(place: &Path) -> Asked {
    let nobody = Asked { _want: None };
    if BACKGROUND.get() > 0 {
        return nobody;
    }
    let Some(want) = file(place, "want") else { return nobody };
    if want.lock_shared().is_err() {
        return nobody;
    }
    let want = LockedFile(want);
    if let Some(run) = file(place, "run") {
        let start = Instant::now();
        while matches!(run.try_lock(), Err(TryLockError::WouldBlock)) && start.elapsed() < WAIT {
            std::thread::sleep(Duration::from_millis(20));
        }
        let _ = run.unlock();
    }
    Asked { _want: Some(want) }
}

/// A background cook's hold on the places it works at; [`Background::wanted`] says when to let go. It stays on the
/// thread that made it: what that thread locks itself asks nobody.
#[derive(Debug)]
pub struct Background {
    places: Vec<(LockedFile, File)>,
    _this_thread: PhantomData<*const ()>,
}

fn is_wanted(want: &File) -> bool {
    match want.try_lock() {
        Ok(()) => {
            let _ = want.unlock();
            false
        }
        Err(TryLockError::WouldBlock) => true,
        Err(TryLockError::Error(_)) => false,
    }
}

/// Starts a background cook's work at `places`; None while someone asks for one of them (or the lock files cannot be
/// made).
pub fn background(places: &[&Path]) -> Option<Background> {
    BACKGROUND.set(BACKGROUND.get() + 1);
    let mut held = Background { places: Vec::new(), _this_thread: PhantomData };
    places.iter().all(|p| held.add(p)).then_some(held)
}

impl Background {
    /// Works at one more place; false while someone asks for it.
    pub fn add(&mut self, place: &Path) -> bool {
        let (Some(run), Some(want)) = (file(place, "run"), file(place, "want")) else { return false };
        if run.lock_shared().is_err() {
            return false;
        }
        let run = LockedFile(run);
        if is_wanted(&want) {
            return false;
        }
        self.places.push((run, want));
        true
    }

    /// Someone asks for one of the places: the cook stops and lets go.
    pub fn wanted(&self) -> bool {
        self.places.iter().any(|(_, want)| is_wanted(want))
    }
}

impl Drop for Background {
    fn drop(&mut self) {
        BACKGROUND.set(BACKGROUND.get().saturating_sub(1));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, Ordering};

    fn place(tag: &str) -> crate::library::TempDir {
        crate::library::TempDir::new(&std::env::temp_dir(), tag).unwrap()
    }

    #[test]
    fn asking_holds_a_background_cook_off_until_dropped() {
        let d = place("give-way-off");
        let asked = ask(d.path());
        // another thread: this one's background would not see its own ask any differently, the files say it
        assert!(background(&[d.path()]).is_none());
        drop(asked);
        let held = background(&[d.path()]).unwrap();
        assert!(!held.wanted());
    }

    #[test]
    fn asking_waits_until_the_background_cook_let_go() {
        let d = place("give-way-wait");
        let let_go = AtomicBool::new(false);
        let (up, ready) = std::sync::mpsc::channel();
        std::thread::scope(|s| {
            s.spawn(|| {
                let held = background(&[d.path()]).unwrap();
                up.send(()).unwrap();
                while !held.wanted() {
                    std::thread::sleep(Duration::from_millis(10));
                }
                std::thread::sleep(Duration::from_millis(150));
                let_go.store(true, Ordering::SeqCst);
            });
            ready.recv().unwrap();
            let _asked = ask(d.path());
            assert!(let_go.load(Ordering::SeqCst), "ask returned before the background cook let go");
        });
    }

    #[test]
    fn a_background_cook_does_not_ask_itself_and_another_place_is_not_disturbed() {
        let (a, b) = (place("give-way-own"), place("give-way-other"));
        let held = background(&[a.path()]).unwrap();
        let start = Instant::now();
        let _own = ask(a.path()); // its own thread: no wait, and nothing wanted
        assert!(start.elapsed() < Duration::from_secs(5) && !held.wanted());
        std::thread::scope(|s| {
            s.spawn(|| {
                let _other = ask(b.path());
            });
        });
        assert!(!held.wanted());
    }
}
