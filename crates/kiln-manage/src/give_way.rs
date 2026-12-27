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
use std::path::{Path, PathBuf};
use std::sync::{Mutex, PoisonError};
use std::time::{Duration, Instant};

/// How long [`ask`] waits for a background cook to let go. A cook looks every tenth of a second, then only stops its
/// tool and puts its folders back; the rest of this time is for a slow disk.
pub const WAIT: Duration = Duration::from_secs(20);

thread_local! {
    /// The [`Background`]s this thread holds: what it takes itself asks nobody.
    static BACKGROUND: Cell<u32> = const { Cell::new(0) };
}

pub(crate) fn lock_dir() -> PathBuf {
    #[cfg(unix)]
    {
        // SAFETY: plain getuid(2).
        let uid = unsafe { libc::getuid() };
        std::env::temp_dir().join(format!("kiln-cook-locks{uid}"))
    }
    #[cfg(not(unix))]
    {
        std::env::temp_dir().join("kiln-cook-locks")
    }
}

fn prepare_lock_dir(dir: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(dir)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::{MetadataExt, PermissionsExt};
        let meta = std::fs::symlink_metadata(dir)?;
        // SAFETY: plain getuid(2).
        if meta.file_type().is_symlink() || !meta.is_dir() || meta.uid() != unsafe { libc::getuid() } {
            return Err(std::io::Error::new(std::io::ErrorKind::PermissionDenied, "lock directory is not owned by this user"));
        }
        let _ = std::fs::set_permissions(dir, std::fs::Permissions::from_mode(0o700));
    }
    #[cfg(not(unix))]
    {
        let meta = std::fs::symlink_metadata(dir)?;
        if meta.file_type().is_symlink() || !meta.is_dir() {
            return Err(std::io::Error::new(std::io::ErrorKind::PermissionDenied, "lock directory is not a plain folder"));
        }
    }
    Ok(())
}

#[cfg(test)]
thread_local! {
    pub(crate) static NO_GAME_LOCKS: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

pub(crate) fn try_game_lock(file: &File) -> std::result::Result<(), std::fs::TryLockError> {
    #[cfg(test)]
    if NO_GAME_LOCKS.get() {
        return Err(std::fs::TryLockError::Error(std::io::ErrorKind::Unsupported.into()));
    }
    file.try_lock()
}

pub(crate) fn local_file(place: &Path, ext: &str) -> std::io::Result<File> {
    file(&lock_dir(), place, ext)
}

/// Only a missing locking facility permits a local fallback. Contention
/// and access errors on the game drive still stop the operation.
pub(crate) fn locking_unsupported(error: &std::io::Error) -> bool {
    if error.kind() == std::io::ErrorKind::Unsupported { return true; }
    #[cfg(unix)]
    if matches!(error.raw_os_error(), Some(libc::ENOSYS | libc::EOPNOTSUPP)) { return true; }
    #[cfg(windows)]
    {
        use windows_sys::Win32::Foundation::{ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED};
        if matches!(error.raw_os_error().map(|n| n as u32), Some(ERROR_INVALID_FUNCTION | ERROR_NOT_SUPPORTED)) {
            return true;
        }
    }
    false
}

fn file(dir: &Path, place: &Path, ext: &str) -> std::io::Result<File> {
    use sha2::Digest;
    // the same name for a folder that is made meanwhile (the data folder's first use, a package's folder)
    let mut real = crate::util::lasting_path(place).to_string_lossy().into_owned();
    if cfg!(windows) {
        real = real.to_lowercase(); // names ignore case there, also of a folder that is not made yet
    }
    prepare_lock_dir(dir)?;
    let key = crate::hash::hex(&sha2::Sha256::digest(real.as_bytes())[..12]);
    let mut opts = OpenOptions::new();
    opts.create(true).truncate(false).read(true).write(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        opts.mode(0o600).custom_flags(libc::O_NOFOLLOW);
    }
    opts.open(dir.join(format!("{key}.{ext}")))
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
    let dir = lock_dir();
    let Ok(want) = file(&dir, place, "want") else { return nobody };
    if want.lock_shared().is_err() {
        return nobody;
    }
    let want = LockedFile(want);
    if let Ok(run) = file(&dir, place, "run") {
        let start = Instant::now();
        while matches!(run.try_lock(), Err(TryLockError::WouldBlock)) && start.elapsed() < WAIT {
            std::thread::sleep(Duration::from_millis(20));
        }
        let _ = run.unlock();
    }
    Asked { _want: Some(want) }
}

/// A background cook's hold on the places it works at; [`Background::wanted`] says when to let go, and
/// [`Background::wanted_place`] names which held place was asked for. It stays on the thread that made it: what that
/// thread locks itself asks nobody.
#[derive(Debug)]
pub struct Background {
    dir: PathBuf,
    places: Vec<(PathBuf, LockedFile, File)>,
    _this_thread: PhantomData<*const ()>,
}

/// The looks of one process take turns, see [`is_wanted`].
static LOOK: Mutex<()> = Mutex::new(());

/// A look holds the file for a moment itself, and two background cooks (two games of one data folder, a second launcher)
/// look at the same one. In one process they take turns: on a Windows PC two cooks met there four times in a row and one
/// stopped although nobody asked (2026-12-23). For another process a file that is held is looked at again, a few
/// milliseconds apart, no two waits alike. Whoever asks holds it until the cook has let go.
fn is_wanted(want: &File) -> bool {
    for look in 0..4u64 {
        if look > 0 {
            std::thread::sleep(Duration::from_millis(4 + 3 * look + u64::from(std::process::id() / 4 % 5)));
        }
        let _turn = LOOK.lock().unwrap_or_else(PoisonError::into_inner);
        match want.try_lock() {
            Ok(()) => {
                let _ = want.unlock();
                return false;
            }
            Err(TryLockError::WouldBlock) => {}
            Err(TryLockError::Error(_)) => return false,
        }
    }
    true
}

/// Starts a background cook's work at `places`; None while someone asks for one of them. Err: the lock files cannot be
/// made (a temp folder that is read-only, full or another user's): nobody could ask it off, so none runs, and trying
/// again shortly helps nothing.
pub fn background(places: &[&Path]) -> std::io::Result<Option<Background>> {
    background_in(lock_dir(), places)
}

fn background_in(dir: PathBuf, places: &[&Path]) -> std::io::Result<Option<Background>> {
    BACKGROUND.set(BACKGROUND.get() + 1);
    let mut held = Background { dir, places: Vec::new(), _this_thread: PhantomData };
    for p in places {
        if !held.add(p)? {
            return Ok(None);
        }
    }
    Ok(Some(held))
}

impl Background {
    /// Works at one more place; false while someone asks for it. Err as [`background`].
    pub fn add(&mut self, place: &Path) -> std::io::Result<bool> {
        let (run, want) = (file(&self.dir, place, "run")?, file(&self.dir, place, "want")?);
        run.lock_shared()?;
        let run = LockedFile(run);
        if is_wanted(&want) {
            return Ok(false);
        }
        self.places.push((place.to_path_buf(), run, want));
        Ok(true)
    }

    /// The first held place someone is asking for (in the order added); None when nobody asks for any.
    pub fn wanted_place(&self) -> Option<&Path> {
        self.places.iter().find(|(_, _, want)| is_wanted(want)).map(|(p, _, _)| p.as_path())
    }

    /// Someone asks for one of the places: the cook stops and lets go.
    pub fn wanted(&self) -> bool {
        self.wanted_place().is_some()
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
        assert!(background(&[d.path()]).unwrap().is_none());
        drop(asked);
        let held = background(&[d.path()]).unwrap().unwrap();
        assert!(!held.wanted());
    }

    #[test]
    fn asking_waits_until_the_background_cook_let_go() {
        let d = place("give-way-wait");
        let let_go = AtomicBool::new(false);
        let (up, ready) = std::sync::mpsc::channel();
        std::thread::scope(|s| {
            s.spawn(|| {
                let held = background(&[d.path()]).unwrap().unwrap();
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
        let held = background(&[a.path()]).unwrap().unwrap();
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

    /// Two games of one data folder cook at the same time, or two launchers do: each looks whether somebody asks for the
    /// folder, and neither takes the other's look for that.
    #[test]
    fn two_background_cooks_do_not_take_each_others_look_for_an_ask() {
        let d = place("give-way-two");
        std::thread::scope(|s| {
            for _ in 0..2 {
                s.spawn(|| {
                    let held = background(&[d.path()]).unwrap().expect("nobody asks");
                    let until = Instant::now() + Duration::from_secs(2);
                    while Instant::now() < until {
                        assert!(!held.wanted(), "stopped although nobody asked");
                        std::thread::sleep(Duration::from_micros(500));
                    }
                });
            }
        });
    }

    /// The data folder is made by the first who uses it, a package's folder by its cook: who asks after that asks the
    /// cook that began before it. (Windows writes the real path of a folder another way than a path to nothing; elsewhere
    /// a link above it does the same.)
    #[test]
    fn a_folder_made_after_the_cook_began_is_the_same_place() {
        let d = place("give-way-new");
        #[cfg(unix)]
        let above = {
            std::fs::create_dir(d.path().join("real")).unwrap();
            std::os::unix::fs::symlink(d.path().join("real"), d.path().join("link")).unwrap();
            d.path().join("link")
        };
        #[cfg(not(unix))]
        let above = d.path().to_path_buf();
        let at = above.join("Data").join("mod");
        let held = background(&[&at]).unwrap().unwrap();
        assert!(!held.wanted());
        std::fs::create_dir_all(&at).unwrap();
        let mut spelled = vec![at.clone()];
        if cfg!(windows) {
            spelled.push(above.join("data").join("MOD"));
        }
        for at in spelled {
            let want = file(&lock_dir(), &at, "want").unwrap(); // as ask() does, which would wait here for this cook
            want.lock_shared().unwrap();
            assert!(held.wanted(), "{}", at.display());
            want.unlock().unwrap();
            assert!(!held.wanted());
        }
    }

    #[test]
    fn lock_files_that_cannot_be_made_are_an_error_not_somebody_asking() {
        let d = place("give-way-none");
        let file = d.path().join("a-file");
        std::fs::write(&file, b"").unwrap();
        assert!(background_in(file.join("locks"), &[d.path()]).is_err());
        assert_eq!(BACKGROUND.get(), 0);
    }

    #[test]
    fn wanted_place_names_only_the_place_asked_for() {
        let (data, game, mod_a, mod_b) = (place("gw-data"), place("gw-game"), place("gw-a"), place("gw-b"));
        let bg_a = background(&[data.path(), game.path(), mod_a.path()]).unwrap().unwrap();
        let bg_b = background(&[data.path(), game.path(), mod_b.path()]).unwrap().unwrap();
        assert_eq!(bg_a.wanted_place(), None);
        assert_eq!(bg_b.wanted_place(), None);
        // Asking for mod_a's folder notifies only bg_a, leaving bg_b undisturbed.
        let want_a = file(&lock_dir(), mod_a.path(), "want").unwrap();
        want_a.lock_shared().unwrap();
        assert_eq!(bg_a.wanted_place(), Some(mod_a.path()));
        assert_eq!(bg_b.wanted_place(), None);
        want_a.unlock().unwrap();
        // Asking for the data folder notifies both.
        let want_data = file(&lock_dir(), data.path(), "want").unwrap();
        want_data.lock_shared().unwrap();
        assert_eq!(bg_a.wanted_place(), Some(data.path()));
        assert_eq!(bg_b.wanted_place(), Some(data.path()));
        want_data.unlock().unwrap();
    }
}
