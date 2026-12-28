//! Restoring a kilnctl tarball or a Kiln.Saves backup over a stopped server (backup.rs `restore_over`): nothing of the
//! server changes unless the whole backup is in place, and what it replaces is kept. Temporary folders only; the tar is
//! the system's.

use super::*;
use crate::server::instance::{InstanceKind, ServerRunner};
use std::cell::{Cell, RefCell};
use std::collections::BTreeMap;

#[derive(Clone, Copy, PartialEq, Eq)]
enum FaultKind {
    Io,
    DiskFull,
    PowerCut,
}

const POWER_CUT_MSG: &str = "SIMULATED_POWER_CUT";

thread_local! {
    /// The restore fails as it is about to place what ends with this.
    static FAIL_PLACING: RefCell<Option<PathBuf>> = const { RefCell::new(None) };
    static FAIL_PLACING_KIND: Cell<FaultKind> = const { Cell::new(FaultKind::Io) };
    /// The restore fails as it is about to move aside what ends with this.
    static FAIL_ASIDE: RefCell<Option<PathBuf>> = const { RefCell::new(None) };
    static FAIL_ASIDE_KIND: Cell<FaultKind> = const { Cell::new(FaultKind::Io) };
    /// A cross-disk file copy fails when copying to a destination ending with this.
    static FAIL_COPY_FILE: RefCell<Option<PathBuf>> = const { RefCell::new(None) };
    static FAIL_COPY_KIND: Cell<FaultKind> = const { Cell::new(FaultKind::DiskFull) };
    /// Overrides available disk space reported to `room()`.
    static FORCED_FREE: Cell<Option<u64>> = const { Cell::new(None) };
    /// Every rename is refused as one to another disk is.
    static CROSS_DISK: Cell<bool> = const { Cell::new(false) };
    /// After the failure of [`FAIL_PLACING`] no rename works any more.
    static THEN_STUCK: Cell<bool> = const { Cell::new(false) };
    static STUCK: Cell<bool> = const { Cell::new(false) };
    /// Runs after each tar of a backup, before what it read is looked at again.
    static AFTER_TAR: RefCell<Option<Box<dyn FnMut()>>> = const { RefCell::new(None) };
    /// The power goes at this step (the first is 1) of what a restore, or taking one back, does to the disk.
    static CUT_AT: Cell<u32> = const { Cell::new(0) };
    /// From the failure of [`FAIL_PLACING`] on another program has this file open.
    static THEN_IN_USE: RefCell<Option<InUse>> = const { RefCell::new(None) };
    static IN_USE: RefCell<Option<InUse>> = const { RefCell::new(None) };
}

/// A file another program has open, as on Windows: it cannot be deleted, and unless it was opened so that it may be,
/// nor can a folder above it be renamed.
#[derive(Clone)]
struct InUse {
    file: PathBuf,
    renames: bool,
}

/// `p` is about to be removed. With a file of it in use everything else in it goes, and then the removal fails.
pub(super) fn before_removing(p: &Path) -> std::io::Result<()> {
    fn rest(dir: &Path, held: &Path) {
        for e in std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path()).filter(|e| e != held) {
            if held.starts_with(&e) { rest(&e, held) } else { let _ = std::fs::remove_file(&e).or_else(|_| std::fs::remove_dir_all(&e)); }
        }
    }
    let Some(held) = IN_USE.with_borrow(|u| u.as_ref().map(|u| u.file.clone())).filter(|f| f.starts_with(p) && f.exists()) else {
        return Ok(());
    };
    if held != p {
        rest(p, &held);
    }
    Err(std::io::Error::other("injected: a file is in use"))
}

/// `p` is about to be renamed.
pub(super) fn before_any_rename(p: &Path) -> std::io::Result<()> {
    match IN_USE.with_borrow(|u| u.as_ref().is_some_and(|u| !u.renames && u.file.starts_with(p) && u.file.exists())) {
        true => Err(std::io::Error::other("injected: a file in it is in use")),
        false => Ok(()),
    }
}

/// One change on the disk is done. A panic is the power cut: nothing that Kiln would still do is done.
pub(super) fn step() {
    match CUT_AT.get() {
        0 => {}
        1 => {
            CUT_AT.set(0);
            std::panic::panic_any("the power goes");
        }
        n => CUT_AT.set(n - 1),
    }
}

/// Whether the power went at step `at` of `f`.
fn cut(at: u32, f: impl FnOnce()) -> bool {
    CUT_AT.set(at);
    let went = std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)).is_err();
    let reached = CUT_AT.replace(0) == 0;
    assert_eq!(went, reached, "something else failed at step {at}");
    went
}

pub(super) fn after_tar() {
    AFTER_TAR.with_borrow_mut(|f| if let Some(f) = f { f() });
}

fn fault_error(kind: FaultKind, what: &str) -> Error {
    match kind {
        FaultKind::Io => Error::new(ErrorCode::Io, format!("injected failure while {what}")),
        FaultKind::DiskFull => std::io::Error::from(std::io::ErrorKind::StorageFull).into(),
        FaultKind::PowerCut => Error::new(ErrorCode::Io, format!("{POWER_CUT_MSG} while {what}")),
    }
}

pub(super) fn forced_free_space() -> Option<u64> {
    FORCED_FREE.get()
}

pub(super) fn is_power_cut(e: &Error) -> bool {
    e.message.contains(POWER_CUT_MSG)
}

pub(super) fn before_aside(live: &Path) -> Result<()> {
    let hit = FAIL_ASIDE.with_borrow(|end| end.as_ref().is_some_and(|end| live.ends_with(end)));
    if hit {
        FAIL_ASIDE.set(None);
        Err(fault_error(FAIL_ASIDE_KIND.get(), "moving aside"))
    } else {
        Ok(())
    }
}

pub(super) fn before_placing(live: &Path) -> Result<()> {
    match FAIL_PLACING.with_borrow(|end| end.as_ref().is_some_and(|end| live.ends_with(end))) {
        true => {
            STUCK.set(THEN_STUCK.get());
            IN_USE.set(THEN_IN_USE.take());
            Err(fault_error(FAIL_PLACING_KIND.get(), "moving"))
        }
        false => Ok(()),
    }
}

pub(super) fn before_copy_file(to: &Path) -> Result<()> {
    // `move_entry` copies into `.<name>.kiln-partial` before renaming into place; unwrap any partial component so
    // tests can target the logical destination path (e.g. `savegame/3ad85aea`).
    let logical: PathBuf = to.components().map(|c| match c {
        std::path::Component::Normal(s) => {
            if let Some(name) = s.to_str().and_then(|n| n.strip_prefix('.')).and_then(|n| n.strip_suffix(PARTIAL)) {
                std::ffi::OsString::from(name)
            } else {
                s.to_os_string()
            }
        }
        other => other.as_os_str().to_os_string(),
    }).collect();
    let hit = FAIL_COPY_FILE.with_borrow(|end| end.as_ref().is_some_and(|end| to.ends_with(end) || logical.ends_with(end)));
    if hit {
        FAIL_COPY_FILE.set(None);
        Err(fault_error(FAIL_COPY_KIND.get(), "copying"))
    } else {
        Ok(())
    }
}

pub(super) fn before_rename() -> std::io::Result<()> {
    if STUCK.get() {
        return Err(std::io::Error::other("injected: renaming stopped working"));
    }
    match CROSS_DISK.get() {
        true => Err(std::io::ErrorKind::CrossesDevices.into()),
        false => Ok(()),
    }
}

#[derive(Default)]
struct Lines(Vec<String>);

impl Progress for Lines {
    fn report(&mut self, _: Option<f32>, line: &str) {
        self.0.push(line.to_owned());
    }
}

const SAVE: &str = "savegame/3ad85aea";
const WORLD: &str = "kiln/data/worlds/3ad85aea/7/world.json";
const ADMIN: &str = "kiln/data/kiln-admin/config.json";
const CHESTS: &str = "kiln/data/chestmod/chests.json";
const REGIONS: &str = "kiln/data/kiln.build/regions/3ad85aea.json";
const SPAWNED: &str = "kiln/data/spawn/3ad85aea.json";
/// A file in each folder that holds Kiln's records of the world.
const RECORDS: [&str; 6] = [WORLD, "kiln/data/worldtables/worlds/3ad85aea.json", REGIONS, "kiln/data/kiln.terrain/3ad85aea/mod.json",
    "kiln/data/kiln.build/transient/3ad85aea.log", SPAWNED];
/// Beside two of them, and not a record of the world.
const DEBUG: &str = "kiln/data/kiln.build/debug.json";

/// A stopped server with a world and mod data, in a folder of its own that goes with it.
struct Server {
    root: PathBuf,
    dir: PathBuf,
    instance: ServerInstance,
}

impl Drop for Server {
    fn drop(&mut self) {
        FAIL_PLACING.set(None);
        FAIL_PLACING_KIND.set(FaultKind::Io);
        FAIL_ASIDE.set(None);
        FAIL_ASIDE_KIND.set(FaultKind::Io);
        FAIL_COPY_FILE.set(None);
        FAIL_COPY_KIND.set(FaultKind::DiskFull);
        FORCED_FREE.set(None);
        CROSS_DISK.set(false);
        THEN_STUCK.set(false);
        STUCK.set(false);
        AFTER_TAR.set(None);
        CUT_AT.set(0);
        THEN_IN_USE.set(None);
        IN_USE.set(None);
        let _ = crate::util::make_tree_writable(&self.root);
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

/// Bytes gzip cannot shrink much, so that half an archive is half the world.
fn noise(seed: u64) -> Vec<u8> {
    let mut x = seed | 1;
    (0..64 * 1024).map(|_| {
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        (x >> 24) as u8
    }).collect()
}

impl Server {
    fn empty() -> Server {
        let root = std::env::temp_dir().join(format!("kiln-restore-test-{}", crate::util::uuid_v4().unwrap()));
        let dir = root.join("server");
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join(crate::server::game::EXE), []).unwrap();
        let instance = ServerInstance {
            id: "local".into(),
            name: "Fake server".into(),
            kind: InstanceKind::Local,
            dir: Some(dir.clone()),
            port: 15637,
            query_port: 15637,
            wine: None,
            policy: "any".into(),
            source: "launcher".into(),
            remote: None,
            runner: ServerRunner::Windows,
            prefix: None,
            backup_dir: None,
            kilnctl: None,
            stop_timeout_s: 90,
        };
        Server { root, dir, instance }
    }

    /// With a world, Kiln's records of it, the admin's settings and a mod's data.
    fn new() -> Server {
        let s = Server::empty();
        s.put(SAVE, &noise(1));
        s.put("savegame/3ad85aea-index", b"{\"latest\":0}");
        s.put(WORLD, b"records of the backup");
        s.put(ADMIN, b"admin settings of the backup");
        s.put(CHESTS, b"chests of the backup");
        s
    }

    fn put(&self, rel: &str, data: &[u8]) {
        let p = self.dir.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    fn get(&self, rel: &str) -> Vec<u8> {
        std::fs::read(self.dir.join(rel)).unwrap_or_else(|e| panic!("{rel}: {e}"))
    }

    /// A kilnctl tarball, as the launcher makes it of a stopped server.
    fn backup(&self) -> String {
        create(&self.instance, &mut crate::task::NoProgress).unwrap().name
    }

    fn backups(&self) -> PathBuf {
        self.instance.backups().unwrap()
    }

    fn restore(&self, name: &str) -> (Result<()>, String) {
        let mut lines = Lines::default();
        let r = restore(&self.instance, name, &mut lines);
        (r, lines.0.pop().unwrap_or_default())
    }

    /// Every folder, file and link of the server.
    fn everything(&self) -> BTreeMap<PathBuf, Vec<u8>> {
        fn walk(root: &Path, dir: &Path, out: &mut BTreeMap<PathBuf, Vec<u8>>) {
            for e in std::fs::read_dir(dir).unwrap() {
                let e = e.unwrap();
                let (p, t) = (e.path(), e.file_type().unwrap());
                let what = if t.is_symlink() {
                    format!("-> {}", std::fs::read_link(&p).unwrap().display()).into_bytes()
                } else if t.is_dir() {
                    walk(root, &p, out);
                    b"folder".to_vec()
                } else if p.strip_prefix(root).unwrap() == Path::new(crate::paths::game::NEW_BUILD_BACKUPS).join(".lock") {
                    Vec::new() // held by a restore: on Windows no other handle may read it (LockFileEx); taken out below
                } else {
                    std::fs::read(&p).unwrap()
                };
                out.insert(p.strip_prefix(root).unwrap().to_path_buf(), what);
            }
        }
        let mut out = BTreeMap::new();
        walk(&self.dir, &self.dir, &mut out);
        // the lock file of the core's own backups, which a restore holds (saves.rs `new_build_lock`), is none of the world
        let lock = Path::new(crate::paths::game::NEW_BUILD_BACKUPS).join(".lock");
        if out.remove(&lock).is_some() {
            for dir in lock.ancestors().skip(1).filter(|d| !d.as_os_str().is_empty()) {
                if !out.keys().any(|p| p != dir && p.starts_with(dir)) {
                    out.remove(dir);
                }
            }
        }
        out
    }

    fn kept(&self) -> Vec<PathBuf> {
        std::fs::read_dir(self.backups()).into_iter().flatten().map(|e| e.unwrap().path())
            .filter(|p| p.file_name().unwrap().to_string_lossy().starts_with("before-restore-"))
            .collect()
    }

    /// What the server did after the backup.
    fn play_on(&self) {
        self.put(SAVE, b"world of today");
        self.put("savegame/3ad85aea-1", b"a slot the backup lacks");
        self.put(WORLD, b"records of today");
        self.put("kiln/data/worlds/ffff0000/1/world.json", b"a world the backup lacks");
        self.put(ADMIN, b"admin settings of today");
        self.put("kiln/data/chestmod/today.json", b"a file the backup lacks");
    }

    /// After a restore of the backup taken before [`Server::play_on`].
    fn assert_restored(&self) {
        assert_eq!(self.get(SAVE), noise(1));
        assert_eq!(self.get(WORLD), b"records of the backup");
        assert_eq!(self.get(ADMIN), b"admin settings of the backup");
        assert_eq!(self.get(CHESTS), b"chests of the backup");
        // the save folder and Kiln's world records are replaced as a whole, the rest of kiln/data is not
        assert!(!self.dir.join("savegame/3ad85aea-1").exists());
        assert!(!self.dir.join("kiln/data/worlds/ffff0000").exists());
        assert_eq!(self.get("kiln/data/chestmod/today.json"), b"a file the backup lacks");
        let kept = self.kept();
        assert_eq!(kept.len(), 1, "{kept:?}");
        let kept = |rel: &str| std::fs::read(kept[0].join(rel)).unwrap_or_else(|e| panic!("{rel}: {e}"));
        assert_eq!(kept("savegame/3ad85aea"), b"world of today");
        assert_eq!(kept("savegame/3ad85aea-1"), b"a slot the backup lacks");
        assert_eq!(kept("kiln-data/worlds/3ad85aea/7/world.json"), b"records of today");
        assert_eq!(kept("kiln-data/worlds/ffff0000/1/world.json"), b"a world the backup lacks");
        assert_eq!(kept("kiln-data/kiln-admin/config.json"), b"admin settings of today");
        self.assert_no_staging();
    }

    fn assert_no_staging(&self) {
        let left: Vec<_> = std::fs::read_dir(&self.dir).unwrap().map(|e| e.unwrap().file_name())
            .filter(|n| n.to_string_lossy().starts_with(".kiln-restore-")).collect();
        assert!(left.is_empty(), "{left:?}");
    }

    /// The restore fails, says why, and leaves the server and the backup folder's `before-restore-` as they were.
    fn assert_refused(&self, name: &str, says: &[&str]) {
        let before = self.everything();
        let e = self.restore(name).0.expect_err("the restore reported success");
        for s in says {
            assert!(e.message.contains(s), "{s:?} not in {:?}", e.message);
        }
        assert_eq!(self.everything(), before, "{}", e.message);
        assert!(self.kept().is_empty(), "{:?}", self.kept());
    }
}

#[test]
fn a_tarball_restores_and_keeps_everything_it_replaces() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    // left by a restore that was killed: deleted by the next one
    s.put(".kiln-restore-killed/savegame/3ad85aea", b"half a world");
    let (r, last) = s.restore(&name);
    r.unwrap();
    assert!(last.starts_with(&format!("restored {name}; what it replaced is in ")), "{last}");
    s.assert_restored();
}

#[test]
fn a_damaged_archive_changes_nothing() {
    let s = Server::new();
    let name = s.backup();
    let file = s.backups().join(&name);
    let bytes = std::fs::read(&file).unwrap();
    std::fs::write(&file, &bytes[..bytes.len() / 2]).unwrap();
    s.play_on();
    s.assert_refused(&name, &["tar failed", "nothing was changed"]);
}

const LACKS: &str = "Kiln's records of the world that the backup lacks were put aside";

/// Restores `name`, a backup with a save and without Kiln's world records, over [`Server::play_on`]: today's records
/// leave with today's save, the admin's settings stay, and a failure while moving puts both back.
fn assert_records_put_aside(s: &Server, name: &str) {
    FAIL_PLACING.set(Some("savegame".into()));
    s.assert_refused(name, &["everything was put back"]);
    FAIL_PLACING.set(None);
    let (r, last) = s.restore(name);
    r.unwrap();
    assert!(last.contains(LACKS), "{last}");
    assert!(!s.dir.join("kiln/data/worlds").exists());
    assert_eq!(s.get(ADMIN), b"admin settings of today");
    let kept = s.kept();
    assert_eq!(kept.len(), 1, "{kept:?}");
    assert_eq!(std::fs::read(kept[0].join("kiln-data/worlds/3ad85aea/7/world.json")).unwrap(), b"records of today");
    assert_eq!(std::fs::read(kept[0].join("kiln-data/worlds/ffff0000/1/world.json")).unwrap(), b"a world the backup lacks");
    s.assert_no_staging();
}

#[test]
fn a_tarball_without_kiln_data_puts_todays_world_records_aside() {
    let s = Server::empty();
    s.put(SAVE, b"world of the backup");
    let name = s.backup();
    s.play_on();
    assert_records_put_aside(&s, &name);
    assert_eq!(s.get(SAVE), b"world of the backup");
}

/// Today has all of Kiln's records of the world, the backup two of the six folders: all six are exchanged with the save.
#[test]
fn a_tarball_exchanges_every_record_of_the_world_with_the_save() {
    let s = Server::empty();
    s.put(SAVE, b"world of the backup");
    s.put(CHESTS, b"chests of the backup");
    s.put(REGIONS, b"records of the backup");
    s.put(SPAWNED, b"records of the backup");
    let name = s.backup();
    s.play_on();
    for rel in RECORDS {
        s.put(rel, b"records of today");
    }
    s.put("kiln/data/spawn/ffff0000.json", b"a world the backup lacks");
    s.put(DEBUG, b"no record");
    s.put(CHESTS, b"chests of today");
    // all of today's records are out; the save is in; the first of the backup's records is in; all of them are
    for at in ["savegame", "kiln/data/kiln.build/regions", "kiln/data/spawn", CHESTS] {
        FAIL_PLACING.set(Some(at.into()));
        s.assert_refused(&name, &["everything was put back"]);
    }
    FAIL_PLACING.set(None);
    let (r, last) = s.restore(&name);
    r.unwrap();
    assert!(last.contains(LACKS), "{last}");
    assert_eq!(s.get(SAVE), b"world of the backup");
    assert_eq!(s.get(CHESTS), b"chests of the backup");
    assert_eq!(s.get(ADMIN), b"admin settings of today");
    assert_eq!(s.get(DEBUG), b"no record");
    assert!(!s.dir.join("kiln/data/spawn/ffff0000.json").exists());
    let kept = s.kept();
    assert_eq!(kept.len(), 1, "{kept:?}");
    for rel in RECORDS {
        if [REGIONS, SPAWNED].contains(&rel) {
            assert_eq!(s.get(rel), b"records of the backup", "{rel}");
        } else {
            assert!(!s.dir.join(rel).exists(), "{rel}");
        }
        let aside = kept[0].join("kiln-data").join(rel.strip_prefix("kiln/data/").unwrap());
        assert_eq!(std::fs::read(&aside).unwrap(), b"records of today", "{rel}");
    }
    s.assert_no_staging();
}

#[test]
fn a_restore_onto_a_server_without_a_world_brings_everything() {
    let s = Server::new();
    // one folder with a record of the world and something else
    s.put(REGIONS, b"records of the backup");
    s.put(DEBUG, b"no record");
    let name = s.backup();
    std::fs::remove_dir_all(s.dir.join("savegame")).unwrap();
    std::fs::remove_dir_all(s.dir.join("kiln")).unwrap();
    let (r, last) = s.restore(&name);
    r.unwrap();
    // nothing was replaced: no folder of replaced files is left
    assert_eq!(last, format!("restored {name}"));
    assert!(s.kept().is_empty());
    assert_eq!(s.get(REGIONS), b"records of the backup");
    assert_eq!(s.get(DEBUG), b"no record");
    assert_eq!(s.get(SAVE), noise(1));
    assert_eq!(s.get(WORLD), b"records of the backup");
    assert_eq!(s.get(ADMIN), b"admin settings of the backup");
}

#[test]
fn a_failure_while_moving_puts_everything_back() {
    let s = Server::new();
    s.put("kiln/data/removedmod/data.json", b"data of a mod removed since");
    let name = s.backup();
    std::fs::remove_dir_all(s.dir.join("kiln/data/removedmod")).unwrap();
    s.play_on();
    // the first move, the second, two in the middle and the last
    for at in ["savegame", "kiln/data/worlds", CHESTS, ADMIN, "kiln/data/removedmod"] {
        FAIL_PLACING.set(Some(at.into()));
        s.assert_refused(&name, &["injected failure while moving", "everything was put back"]);
        s.assert_no_staging();
    }
    FAIL_PLACING.set(None);
    s.restore(&name).0.unwrap();
    s.assert_restored();
    assert_eq!(s.get("kiln/data/removedmod/data.json"), b"data of a mod removed since");
}

#[test]
fn what_cannot_be_put_back_is_named_and_kept() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    FAIL_PLACING.set(Some(CHESTS.into()));
    THEN_STUCK.set(true);
    let e = s.restore(&name).0.expect_err("the restore reported success");
    let kept = s.kept();
    assert_eq!(kept.len(), 1, "{kept:?}");
    for says in ["NOT everything could be put back", "belongs in", &kept[0].display().to_string()] {
        assert!(e.message.contains(says), "{says:?} not in {:?}", e.message);
    }
    // nothing of today's is lost: what left its place is in before-restore
    let kept = |rel: &str| std::fs::read(kept[0].join(rel)).unwrap_or_else(|e| panic!("{rel}: {e}"));
    assert_eq!(kept("savegame/3ad85aea"), b"world of today");
    assert_eq!(kept("kiln-data/worlds/3ad85aea/7/world.json"), b"records of today");
    assert_eq!(kept("kiln-data/chestmod/chests.json"), b"chests of the backup");
    assert_eq!(s.get(ADMIN), b"admin settings of today");
    s.assert_no_staging();
    // and the next start puts it back
    STUCK.set(false);
    assert!(s.start().unwrap().unwrap().contains("cut short"));
    assert_eq!(s.get(SAVE), b"world of today");
    assert_eq!(s.get(WORLD), b"records of today");
    assert!(s.replaced().is_empty(), "{:?}", s.replaced());
}

#[test]
fn a_backup_folder_on_another_disk_is_copied_and_put_back() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    CROSS_DISK.set(true);
    for at in ["savegame", ADMIN] {
        FAIL_PLACING.set(Some(at.into()));
        s.assert_refused(&name, &["everything was put back"]);
    }
    FAIL_PLACING.set(None);
    s.restore(&name).0.unwrap();
    s.assert_restored();
}

/// A folder of kiln/data that cannot be written: the restore used to unpack the save, fail on kiln/data and report success.
#[cfg(unix)]
#[test]
fn kiln_data_that_cannot_be_written_is_an_error_and_changes_nothing() {
    use std::os::unix::fs::PermissionsExt;
    // root writes anywhere
    if unsafe { libc::geteuid() } == 0 {
        return;
    }
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    std::fs::set_permissions(s.dir.join("kiln/data/kiln-admin"), std::fs::Permissions::from_mode(0o500)).unwrap();
    s.assert_refused(&name, &["everything was put back"]);
    s.assert_no_staging();
}

/// Across disks the original is removed after its copy: a removal that stops halfway is filled up again.
#[cfg(unix)]
#[test]
fn a_removal_that_stops_halfway_is_filled_up_again() {
    use std::os::unix::fs::PermissionsExt;
    if unsafe { libc::geteuid() } == 0 {
        return;
    }
    let s = Server::new();
    s.put("savegame/kept/inside", b"cannot be removed");
    let name = s.backup();
    s.play_on();
    std::fs::set_permissions(s.dir.join("savegame/kept"), std::fs::Permissions::from_mode(0o500)).unwrap();
    CROSS_DISK.set(true);
    let before = s.everything();
    let e = s.restore(&name).0.expect_err("the restore reported success");
    assert!(e.message.contains("everything was put back"), "{}", e.message);
    assert_eq!(s.everything(), before, "{}", e.message);
}

#[test]
fn a_server_that_starts_during_the_unpacking_is_left_as_it_is() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let before = s.everything();
    let asked = Cell::new(0);
    let stopped = || {
        asked.set(asked.get() + 1);
        if asked.get() > 1 { Err(Error::new(ErrorCode::Conflict, "it runs again")) } else { Ok(()) }
    };
    let e = restore_over(&s.dir, &s.dir.join("savegame"), &s.backups(), "local", &Source::Tarball(s.backups().join(name)),
        &stopped, &mut crate::task::NoProgress).unwrap_err();
    assert_eq!((e.code, asked.get()), (ErrorCode::Conflict, 2), "{}", e.message);
    assert!(e.message.contains("nothing was changed"), "{}", e.message);
    assert_eq!(s.everything(), before);
    assert!(s.kept().is_empty());
}

#[test]
fn a_restore_is_refused_while_another_has_the_saves() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let held = crate::saves::server_lock(&s.backups(), "local").unwrap();
    s.assert_refused(&name, &["already in progress", "nothing was changed"]);
    drop(held);
    s.restore(&name).0.unwrap();
}

#[test]
fn a_tarball_made_before_the_save_folder_was_renamed_goes_into_the_new_one() {
    let s = Server::new();
    let name = s.backup();
    s.put(crate::server::game::CONFIG, br#"{"queryPort":15637,"saveDirectory":"./world2"}"#);
    s.put(SAVE, b"the old folder, not used any more");
    s.put("world2/3ad85aea", b"world of today");
    s.restore(&name).0.unwrap();
    assert_eq!(s.get("world2/3ad85aea"), noise(1));
    assert_eq!(s.get(SAVE), b"the old folder, not used any more");
}

/// With a config that cannot be read the save folder is not known: the old default is not taken for it.
#[test]
fn the_save_folder_is_not_guessed() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    s.put(crate::server::game::CONFIG, b"{");
    s.assert_refused(&name, &[crate::server::game::CONFIG, "nothing was changed"]);
}

#[test]
fn review_file_restore_needs_a_separate_folder() {
    let s = Server::new();
    let dirs = crate::saves::server_backup_dirs(&s.dir, &s.dir.join("savegame"));
    let made = crate::saves::backup_server_before_start(&s.backups(), "local", &dirs, WithoutMods::SafeIdle).unwrap().unwrap();
    s.put(crate::server::game::CONFIG, br#"{"saveDirectory":"."}"#);
    assert!(s.restore(&format!("{MODS_OFF}{}", made.backup.id)).0.is_err());
    assert!(!s.dir.join("3ad85aea").exists());
}

#[test]
fn review_ambiguous_paths_never_reach_save_operations() {
    let s = Server::new();
    let name = s.backup();
    for bad in [r#"{"saveDirectory":""}"#, r#"{"SaveDirectory":"elsewhere"}"#,
                r#"{"saveDirectory":"x","saveDirectory":"savegame"}"#, r#"{"saveDirectory":"D:relative"}"#] {
        s.put(crate::server::game::CONFIG, bad.as_bytes());
        assert!(super::super::reset::world_save_dir(&s.instance).is_err(), "{bad}");
        assert!(s.restore(&name).0.is_err(), "{bad}");
    }
}

#[cfg(unix)]
#[test]
fn review_proton_drive_mapping_and_case() {
    let mut s = Server::new();
    let prefix = s.root.join("prefix");
    s.instance.prefix = Some(prefix.clone());
    let drives = prefix.join("dosdevices");
    std::fs::create_dir_all(&drives).unwrap();
    let live = s.root.join("disk/Worlds/Live");
    std::fs::create_dir_all(&live).unwrap();
    std::os::unix::fs::symlink(s.root.join("disk"), drives.join("d:")).unwrap();
    let config = crate::server::game::CONFIG;
    s.put(config, br#"{"saveDirectory":"D:\\worlds\\Live"}"#);
    std::fs::write(live.join("world"), b"actual").unwrap();
    let save = || super::super::reset::world_save_dir(&s.instance);
    assert_eq!(save().unwrap().canonicalize().unwrap(), live.canonicalize().unwrap());
    let name = s.backup();
    std::fs::write(live.join("world"), b"changed").unwrap();
    s.restore(&name).0.unwrap();
    assert_eq!(std::fs::read(live.join("world")).unwrap(), b"actual");
    for invalid in [r#"{"saveDirectory":"E:\\worlds"}"#, r#"{"saveDirectory":"\\\\nas\\worlds"}"#] {
        s.put(config, invalid.as_bytes());
        assert!(save().is_err());
    }
    s.put(config, br#"{"saveDirectory":".//worlds"}"#);
    assert_eq!(save().unwrap(), s.dir.join("worlds"));
}

#[test]
fn review_automatic_save_location_needs_no_port() {
    let s = Server::new();
    s.put(crate::server::game::CONFIG, b"\xef\xbb\xbf{/*server*/\"saveDirectory\":\"./other\",}");
    assert_eq!(super::super::run::save_dir(&s.instance).unwrap(), s.dir.join("other"));
    s.put(crate::server::game::CONFIG, b"{");
    assert!(super::super::run::save_dir(&s.instance).is_err());
}

#[test]
fn review_empty_world_is_no_backup() {
    let s = Server::new();
    s.put(crate::server::game::CONFIG, br#"{"saveDirectory":"./other"}"#);
    s.put("other/empty/progress.tmp-1", b"writing");
    assert!(create(&s.instance, &mut crate::task::NoProgress).is_err());
    assert!(list(&s.instance).unwrap().is_empty());
    // but it never stops the backup before a restore: with the world gone, that restore is what brings it back
    s.put("kiln/data/worlds/3ad85aea/state.json", b"{}");
    let safety = create_safety(&s.instance, &mut crate::task::NoProgress).unwrap();
    assert_eq!(list(&s.instance).unwrap()[0].name, safety.name);
}

/// A backup took the old default ./savegame for the save folder when the config could not be read, or lacked a queryPort:
/// it "succeeded" with another folder than the world's. It is refused now, and saveDirectory alone says where the world is.
#[test]
fn a_backup_takes_the_save_folder_from_the_config_or_refuses() {
    let s = Server::new();
    s.put(crate::server::game::CONFIG, b"{");
    let err = create(&s.instance, &mut crate::task::NoProgress).unwrap_err();
    assert!(err.message.contains(crate::server::game::CONFIG), "{}", err.message);
    s.put(crate::server::game::CONFIG, br#"{"saveDirectory":"./world2"}"#);
    s.put("world2/3ad85aea", b"world of today");
    let name = s.backup();
    s.put("world2/3ad85aea", b"played on");
    s.restore(&name).0.unwrap();
    assert_eq!(s.get("world2/3ad85aea"), b"world of today");
}

#[test]
fn the_server_folder_as_save_folder_is_never_moved() {
    let s = Server::new();
    let name = s.backup();
    s.put(crate::server::game::CONFIG, br#"{"queryPort":15637,"saveDirectory":"./"}"#);
    s.assert_refused(&name, &["not a folder of its own", "nothing was changed"]);
}

/// What `tar -tvzf` lists of the backup `name`, one line each.
#[cfg(unix)]
fn listing(s: &Server, name: &str) -> Vec<String> {
    let out = crate::hostenv::command("tar").arg("-tvzf").arg(s.backups().join(name)).output().unwrap();
    assert!(out.status.success());
    String::from_utf8_lossy(&out.stdout).lines().map(str::to_owned).collect()
}

/// Makes `rel` of the server a link to a new folder outside it, and returns that folder.
#[cfg(unix)]
fn linked(s: &Server, rel: &str) -> PathBuf {
    let elsewhere = s.root.join("elsewhere");
    std::fs::create_dir_all(&elsewhere).unwrap();
    std::fs::create_dir_all(s.dir.join(rel).parent().unwrap()).unwrap();
    std::os::unix::fs::symlink(&elsewhere, s.dir.join(rel)).unwrap();
    elsewhere
}

#[cfg(unix)]
#[test]
fn a_linked_save_folder_is_backed_up_whole_and_stays_a_link() {
    let s = Server::empty();
    let elsewhere = linked(&s, "savegame");
    s.put(SAVE, b"world of the backup");
    s.put(ADMIN, b"admin settings");
    let name = s.backup();
    assert!(listing(&s, &name).iter().any(|l| l.starts_with('-') && l.ends_with(SAVE)), "{:?}", listing(&s, &name));
    s.put(SAVE, b"world of today");
    s.put("savegame/3ad85aea-1", b"a slot the backup lacks");
    let today = |dir: &Path| {
        assert_eq!(std::fs::read(dir.join("3ad85aea")).unwrap(), b"world of today");
        assert_eq!(std::fs::read(dir.join("3ad85aea-1")).unwrap(), b"a slot the backup lacks");
    };
    // the second round, and the restore after it, as it mostly is with a linked folder: on another disk
    for cross_disk in [false, true] {
        CROSS_DISK.set(cross_disk);
        FAIL_PLACING.set(Some(SAVE.into()));
        s.assert_refused(&name, &["everything was put back"]);
        today(&elsewhere);
    }
    FAIL_PLACING.set(None);
    s.restore(&name).0.unwrap();
    assert_eq!(std::fs::read_link(s.dir.join("savegame")).unwrap(), elsewhere);
    assert_eq!(std::fs::read(elsewhere.join("3ad85aea")).unwrap(), b"world of the backup");
    assert!(!elsewhere.join("3ad85aea-1").exists());
    // the files themselves are kept, not the link to where the backup's now are
    let kept = s.kept();
    assert_eq!(kept.len(), 1, "{kept:?}");
    assert!(real_dir(&kept[0].join("savegame")));
    today(&kept[0].join("savegame"));
    s.assert_no_staging();
}

#[cfg(unix)]
#[test]
fn linked_kiln_folders_are_backed_up_whole_and_stay_links() {
    for link in ["kiln/data", "kiln"] {
        let s = Server::empty();
        let elsewhere = linked(&s, link);
        s.put(SAVE, b"world of the backup");
        s.put(WORLD, b"records of the backup");
        s.put(ADMIN, b"admin settings of the backup");
        let name = s.backup();
        assert!(listing(&s, &name).iter().any(|l| l.starts_with('-') && l.ends_with(WORLD)), "{:?}", listing(&s, &name));
        s.put(WORLD, b"records of today");
        s.put(ADMIN, b"admin settings of today");
        s.restore(&name).0.unwrap();
        assert_eq!(std::fs::read_link(s.dir.join(link)).unwrap(), elsewhere, "{link}");
        assert_eq!(s.get(WORLD), b"records of the backup");
        assert_eq!(s.get(ADMIN), b"admin settings of the backup");
        let kept = s.kept();
        assert_eq!(std::fs::read(kept[0].join("kiln-data/worlds/3ad85aea/7/world.json")).unwrap(), b"records of today");
    }
}

/// With no linked folder a backup is made as before: a link among its files stays a link.
#[cfg(unix)]
#[test]
fn links_are_only_followed_when_a_backed_up_folder_is_one() {
    let s = Server::new();
    std::os::unix::fs::symlink("chests.json", s.dir.join("kiln/data/chestmod/latest.json")).unwrap();
    let name = s.backup();
    assert!(listing(&s, &name).iter().any(|l| l.starts_with('l') && l.contains("latest.json")), "{:?}", listing(&s, &name));
}

/// Backups made of a linked save folder before links were followed hold the link, and no world.
#[cfg(unix)]
#[test]
fn a_tarball_that_holds_only_a_link_to_the_save_is_refused() {
    let s = Server::empty();
    linked(&s, "savegame");
    s.put(SAVE, b"world");
    s.put(ADMIN, b"admin settings");
    let name = "local-savegame-20261201-120000.tar.gz";
    std::fs::create_dir_all(s.backups()).unwrap();
    let made = crate::hostenv::command("tar").arg("-czf").arg(s.backups().join(name)).arg("-C").arg(&s.dir)
        .args(["savegame", "kiln/data"]).status().unwrap();
    assert!(made.success());
    s.assert_refused(name, &["only a link", "nothing was changed"]);
}

/// The disk of a linked save folder is not connected: no new folder takes the link's place, and a backup says why it failed.
#[cfg(unix)]
#[test]
fn a_link_that_leads_nowhere_is_an_error() {
    let s = Server::new();
    let name = s.backup();
    std::fs::remove_dir_all(s.dir.join("savegame")).unwrap();
    let elsewhere = linked(&s, "savegame");
    std::fs::remove_dir(&elsewhere).unwrap();
    s.assert_refused(&name, &["a link to a folder that is not there", "nothing was changed"]);
    std::fs::create_dir(&elsewhere).unwrap();
    s.put(SAVE, b"world");
    std::os::unix::fs::symlink("nowhere", elsewhere.join("latest")).unwrap();
    // GNU tar fails, bsdtar stores such a link
    if let Err(e) = create(&s.instance, &mut crate::task::NoProgress) {
        assert!(e.message.contains("savegame/latest") && e.message.contains("leads nowhere"), "{}", e.message);
    }
}

/// kiln/data/worlds as a link is stored as the link: the backup has no records, and today's do not stay beside its save.
#[cfg(unix)]
#[test]
fn a_tarball_that_holds_only_a_link_to_the_world_records_has_none() {
    let s = Server::empty();
    let elsewhere = linked(&s, "kiln/data/worlds");
    s.put(SAVE, b"world of the backup");
    let name = s.backup();
    s.put(SAVE, b"world of today");
    s.put(WORLD, b"records of today");
    let (r, last) = s.restore(&name);
    r.unwrap();
    assert!(last.contains(LACKS), "{last}");
    assert_eq!(s.get(SAVE), b"world of the backup");
    assert!(!is_link(&s.dir.join("kiln/data/worlds")));
    assert_eq!(std::fs::read(elsewhere.join("3ad85aea/7/world.json")).unwrap(), b"records of today");
}

/// An archive made by hand whose names lead out of the folder it is unpacked into.
#[cfg(unix)]
#[test]
fn an_archive_cannot_write_outside_the_staging_folder() {
    let s = Server::new();
    std::fs::write(s.root.join("outside.txt"), b"x").unwrap();
    std::fs::create_dir_all(s.backups()).unwrap();
    let name = "local-savegame-20261201-120000Z.tar.gz";
    let made = crate::hostenv::command("tar").arg("-czPf").arg(s.backups().join(name)).arg("-C").arg(&s.dir)
        .args(["savegame", "../outside.txt"]).status().unwrap();
    assert!(made.success());
    s.assert_refused(name, &["could not be unpacked", "nothing was changed"]);
}

/// A Kiln.Saves backup as the service writes it: the world file, its records, and backup.json with every file.
fn saves_backup(s: &Server, files: &[(&str, &[u8])]) -> String {
    let name = "20261201-120000-manual";
    let dir = s.dir.join("kiln/backups").join(name);
    let rows: Vec<_> = files.iter().map(|(rel, data)| {
        std::fs::create_dir_all(dir.join(rel).parent().unwrap()).unwrap();
        std::fs::write(dir.join(rel), data).unwrap();
        serde_json::json!({"path": rel, "size": data.len(), "sha256": crate::hash::sha256_hex(data)})
    }).collect();
    let meta = serde_json::json!({"format": 1, "name": "manual", "created": "2026-12-01T12:00:00Z", "files": rows});
    std::fs::write(dir.join("backup.json"), meta.to_string()).unwrap();
    name.to_owned()
}

const SAVES_WORLD: (&str, &[u8]) = ("savegame/world0.ksd", b"the world of the Kiln backup");
const SAVES_RECORDS: (&str, &[u8]) = ("worlds/3ad85aea/manifests/7.json", b"its records");

#[test]
fn a_kiln_backup_restores_and_keeps_everything_it_replaces() {
    let s = Server::new();
    let name = saves_backup(&s, &[SAVES_WORLD, SAVES_RECORDS]);
    s.play_on();
    for cross_disk in [false, true] {
        CROSS_DISK.set(cross_disk);
        for at in ["savegame", "kiln/data/worlds"] {
            FAIL_PLACING.set(Some(at.into()));
            s.assert_refused(&name, &["everything was put back"]);
        }
    }
    CROSS_DISK.set(false);
    FAIL_PLACING.set(None);
    s.restore(&name).0.unwrap();
    assert_eq!(s.get("savegame/world0.ksd"), SAVES_WORLD.1);
    assert!(!s.dir.join(SAVE).exists());
    assert_eq!(s.get("kiln/data/worlds/3ad85aea/manifests/7.json"), SAVES_RECORDS.1);
    assert!(!s.dir.join(WORLD).exists());
    assert_eq!(s.get(ADMIN), b"admin settings of today");
    let kept = s.kept();
    assert_eq!(kept.len(), 1, "{kept:?}");
    assert_eq!(std::fs::read(kept[0].join(SAVE)).unwrap(), b"world of today");
    assert_eq!(std::fs::read(kept[0].join("kiln-data/worlds/3ad85aea/7/world.json")).unwrap(), b"records of today");
    s.assert_no_staging();
}

#[test]
fn a_damaged_kiln_backup_changes_nothing() {
    let s = Server::new();
    let name = saves_backup(&s, &[SAVES_WORLD, SAVES_RECORDS]);
    s.play_on();
    let dir = s.dir.join("kiln/backups").join(&name);
    // cut in the middle
    std::fs::write(dir.join(SAVES_WORLD.0), &SAVES_WORLD.1[..10]).unwrap();
    s.assert_refused(&name, &["incomplete or damaged (savegame/world0.ksd)", "nothing was changed"]);
    std::fs::write(dir.join(SAVES_WORLD.0), SAVES_WORLD.1).unwrap();
    std::fs::remove_dir_all(dir.join("worlds")).unwrap();
    s.assert_refused(&name, &["incomplete or damaged (worlds/", "nothing was changed"]);
    std::fs::remove_dir_all(dir.join("savegame")).unwrap();
    s.assert_refused(&name, &["nothing was changed"]);
    std::fs::write(dir.join("backup.json"), br#"{"format":1,"name":"manual"}"#).unwrap();
    std::fs::create_dir(dir.join("savegame")).unwrap();
    s.assert_refused(&name, &["lists no files", "nothing was changed"]);
}

/// Of Kiln's records of the world a Kiln.Saves backup only ever holds `worlds`: the others stay.
#[test]
fn a_kiln_backup_without_world_records_puts_todays_aside() {
    let s = Server::new();
    let name = saves_backup(&s, &[SAVES_WORLD]);
    s.play_on();
    for rel in RECORDS {
        s.put(rel, b"records of today");
    }
    assert_records_put_aside(&s, &name);
    for rel in &RECORDS[1..] {
        assert_eq!(s.get(rel), b"records of today", "{rel}");
    }
    assert_eq!(s.get("savegame/world0.ksd"), SAVES_WORLD.1);
}

#[test]
fn the_sizes_in_both_tars_listings_are_read() {
    let gnu = b"drwxr-xr-x kiln/kiln        0 2026-12-23 12:00 savegame/\n\
                -rw-r--r-- kiln/kiln     1200 2026-12-23 12:00 savegame/3ad85aea\n\
                lrwxrwxrwx kiln/kiln        0 2026-12-23 12:00 savegame/link -> x\n\
                -rw-r--r-- kiln/kiln       34 2026-12-23 12:00 kiln/data/a name 7 May.json\n";
    assert_eq!(listed_bytes(gnu), Some(1234));
    // Windows' tar; an owner's name may have a space
    let bsd = b"drwxrwxrwx  0 0      0           0 Dec 23 12:00 savegame/\r\n\
                -rw-rw-rw-  0 Jo Smith 0      1200 Dec 23 12:00 savegame/3ad85aea\r\n\
                -rw-rw-rw-  0 0      0          34 May  1  2025 kiln/data/x.json\r\n";
    assert_eq!(listed_bytes(bsd), Some(1234));
    assert_eq!(listed_bytes(b"-rw-r--r-- something else\n"), None);
    assert_eq!(listed_bytes(b""), Some(0));
}

#[test]
fn disk_full_refuses_before_touching_live_files() {
    let s = Server::new();
    for rel in RECORDS {
        s.put(rel, b"records of the backup");
    }
    let tar_name = s.backup();
    let kiln_name = saves_backup(&s, &[SAVES_WORLD, SAVES_RECORDS]);
    s.play_on();
    for rel in RECORDS {
        s.put(rel, b"records of today");
    }
    FORCED_FREE.set(Some(8));
    s.assert_refused(&tar_name, &["not enough free space", "nothing was changed"]);
    s.assert_refused(&kiln_name, &["not enough free space", "nothing was changed"]);
    FORCED_FREE.set(None);
    s.restore(&tar_name).0.unwrap();
    assert_eq!(s.get(SAVE), noise(1));
    assert_eq!(s.get(SPAWNED), b"records of the backup");
}

#[test]
fn disk_full_during_cross_disk_moves_puts_everything_back() {
    let s = Server::new();
    for rel in RECORDS {
        s.put(rel, b"records of the backup");
    }
    let name = s.backup();
    s.play_on();
    for rel in RECORDS {
        s.put(rel, b"records of today");
    }
    CROSS_DISK.set(true);
    FAIL_COPY_KIND.set(FaultKind::DiskFull);
    // Disk full while moving live files to `before-restore-*` (aside) and while placing staged files into live.
    for at in [
        "kiln-data/kiln.build/transient/3ad85aea.log",
        "kiln-data/spawn/3ad85aea.json",
        "savegame/3ad85aea",
        "kiln/data/kiln.build/transient/3ad85aea.log",
        "kiln/data/spawn/3ad85aea.json",
        "kiln/data/worlds/3ad85aea/7/world.json",
        "kiln/data/kiln-admin/config.json",
    ] {
        FAIL_COPY_FILE.set(Some(at.into()));
        s.assert_refused(&name, &["everything was put back"]);
        s.assert_no_staging();
    }
    FAIL_COPY_FILE.set(None);
    CROSS_DISK.set(false);
    s.restore(&name).0.unwrap();
    for rel in RECORDS {
        assert_eq!(s.get(rel), b"records of the backup", "{rel}");
    }
}

#[test]
fn power_cut_at_every_move_preserves_replaced_files_and_retry_completes() {
    let s = Server::new();
    for rel in RECORDS {
        s.put(rel, b"records of the backup");
    }
    let name = s.backup();

    // 1. Power cut before moving each live record/save aside.
    for at in [
        "kiln/data/worlds",
        "kiln/data/kiln.build/transient",
        "kiln/data/spawn",
        "savegame",
        ADMIN,
    ] {
        s.play_on();
        for rel in RECORDS {
            s.put(rel, b"records of today");
        }
        FAIL_ASIDE_KIND.set(FaultKind::PowerCut);
        FAIL_ASIDE.set(Some(at.into()));
        let err = s.restore(&name).0.expect_err("expected power cut");
        assert!(err.message.contains(POWER_CUT_MSG), "{at}: {}", err.message);
        FAIL_ASIDE.set(None);
        // Never leave the restored save next to today's active transient/spawn records.
        if s.dir.join(SAVE).exists() && s.get(SAVE) == noise(1) {
            assert_ne!(s.dir.join("kiln/data/kiln.build/transient/3ad85aea.log").exists()
                .then(|| s.get("kiln/data/kiln.build/transient/3ad85aea.log")),
                Some(b"records of today".to_vec()), "{at}");
            assert_ne!(s.dir.join(SPAWNED).exists().then(|| s.get(SPAWNED)),
                Some(b"records of today".to_vec()), "{at}");
        }
        // Retry completes cleanly and removes any abandoned staging folder.
        s.restore(&name).0.unwrap();
        assert_eq!(s.get(SAVE), noise(1), "{at}");
        for rel in RECORDS {
            assert_eq!(s.get(rel), b"records of the backup", "{at} -> {rel}");
        }
        s.assert_no_staging();
    }

    // 2. Power cut right before placing each staged folder/file into live.
    for at in [
        "savegame",
        "kiln/data/worlds",
        "kiln/data/kiln.build/transient",
        "kiln/data/spawn",
        ADMIN,
    ] {
        s.play_on();
        for rel in RECORDS {
            s.put(rel, b"records of today");
        }
        let before_kept: std::collections::HashSet<PathBuf> = s.kept().into_iter().collect();
        FAIL_PLACING_KIND.set(FaultKind::PowerCut);
        FAIL_PLACING.set(Some(at.into()));
        let err = s.restore(&name).0.expect_err("expected power cut");
        assert!(err.message.contains(POWER_CUT_MSG), "{at}: {}", err.message);
        FAIL_PLACING.set(None);
        // Before placing savegame (and after), today's transient and spawn have ALREADY been moved to before-restore.
        let new_kept: Vec<PathBuf> = s.kept().into_iter().filter(|p| !before_kept.contains(p)).collect();
        assert_eq!(new_kept.len(), 1, "{at}: expected one new before-restore folder");
        let newest = &new_kept[0];
        assert_eq!(std::fs::read(newest.join("kiln-data/kiln.build/transient/3ad85aea.log")).unwrap(), b"records of today", "{at}");
        assert_eq!(std::fs::read(newest.join("kiln-data/spawn/3ad85aea.json")).unwrap(), b"records of today", "{at}");
        if s.dir.join(SAVE).exists() && s.get(SAVE) == noise(1) {
            assert!(
                !s.dir.join("kiln/data/kiln.build/transient/3ad85aea.log").exists()
                    || s.get("kiln/data/kiln.build/transient/3ad85aea.log") == b"records of the backup",
                "{at}: T0 save must never sit beside T1 transient"
            );
            assert!(
                !s.dir.join(SPAWNED).exists() || s.get(SPAWNED) == b"records of the backup",
                "{at}: T0 save must never sit beside T1 spawn"
            );
        }
        // Retry finishes restore cleanly.
        s.restore(&name).0.unwrap();
        assert_eq!(s.get(SAVE), noise(1), "{at}");
        for rel in RECORDS {
            assert_eq!(s.get(rel), b"records of the backup", "{at} -> {rel}");
        }
        s.assert_no_staging();
    }
}

#[test]
fn kiln_saves_restore_notes_omitted_world_files() {
    let s = Server::new();
    let name = saves_backup(&s, &[SAVES_WORLD, SAVES_RECORDS]);
    s.play_on();
    s.put("kiln/data/kiln.build/transient/3ad85aea.log", b"T1 transient");
    s.put(SPAWNED, b"T1 spawn");
    let (r, last) = s.restore(&name);
    r.unwrap();
    assert!(
        last.contains("does not include temporary blocks or spawned-entity lists"),
        "expected omitted worldFiles note, got: {last}"
    );
    assert_eq!(s.get("kiln/data/kiln.build/transient/3ad85aea.log"), b"T1 transient");
    assert_eq!(s.get(SPAWNED), b"T1 spawn");
}

#[test]
fn tarball_excludes_before_restore_world_files() {
    let s = Server::new();
    s.put("kiln/data/kiln.build/transient/3ad85aea.bin", b"live-bin");
    s.put("kiln/data/kiln.build/transient/3ad85aea.bin.before-restore-20261224T000000Z", b"aside-bin");
    s.put("kiln/data/spawn/3ad85aea.json", b"live-spawn");
    s.put("kiln/data/spawn/3ad85aea.json.before-restore-20261224T000000Z", b"aside-spawn");
    let name = s.backup();
    let out = crate::hostenv::command("tar")
        .arg("-tzf")
        .arg(s.backups().join(&name))
        .output()
        .unwrap();
    assert!(out.status.success());
    let listing = String::from_utf8_lossy(&out.stdout);
    assert!(listing.contains("3ad85aea.bin"), "{listing}");
    assert!(listing.contains("3ad85aea.json"), "{listing}");
    assert!(!listing.contains(".before-restore-"), "set-aside files piled into next tarball:\n{listing}");
}

#[test]
fn mods_off_restore_reports_where_aside_world_files_are() {
    let s = Server::new();
    s.put("kiln/data/kiln.build/transient/3ad85aea.bin", b"T0-bin");
    s.put("kiln/data/spawn/3ad85aea.json", b"T0-spawn");
    let dirs = crate::saves::server_backup_dirs(&s.dir, &s.dir.join("savegame"));
    let made = crate::saves::backup_server_before_start(
        &s.backups(),
        mods_off_id(&s.instance),
        &dirs,
        WithoutMods::SafeIdle,
    ).unwrap().unwrap();
    let name = format!("{MODS_OFF}{}", made.backup.id);

    s.play_on();
    s.put("kiln/data/kiln.build/transient/3ad85aea.bin", b"T1-bin");
    s.put("kiln/data/spawn/3ad85aea.json", b"T1-spawn");

    let (r, last) = s.restore(&name);
    r.unwrap();
    assert!(
        last.contains(".before-restore-"),
        "mods-off restore progress should tell player where aside world files are, got: {last}"
    );
}

#[test]
fn tarball_succeeds_with_statically_torn_transient_pair() {
    let s = Server::new();
    let fnv64 = |bytes: &[u8]| {
        let mut h: u64 = 1469598103934665603;
        for &b in bytes {
            h = (h ^ u64::from(b)).wrapping_mul(1099511628211);
        }
        h
    };
    let mut bin = Vec::new();
    bin.extend_from_slice(b"KLNTRJ02");
    bin.extend_from_slice(&2u32.to_le_bytes());
    bin.extend_from_slice(&0u32.to_le_bytes());
    bin.extend_from_slice(&1u64.to_le_bytes());
    bin.extend_from_slice(&fnv64(&bin).to_le_bytes());

    let mut log = Vec::new();
    log.extend_from_slice(b"KLNTRL02");
    log.extend_from_slice(&2u64.to_le_bytes());
    log.extend_from_slice(&fnv64(&log).to_le_bytes());

    s.put("kiln/data/kiln.build/transient/3ad85aea.bin", &bin);
    s.put("kiln/data/kiln.build/transient/3ad85aea.log", &log);
    // Statically torn pair on disk must not block scheduled server tarball backups or spin through 3 tar runs.
    let name = s.backup();
    assert!(s.backups().join(&name).is_file(), "tarball backup should succeed: {name}");
}

const JOURNAL: &str = "kiln/data/kiln.build/transient/3ad85aea.bin";

/// The journal of temporary blocks replaces its files by rename, which tar does not notice.
#[test]
fn a_backup_made_while_the_journal_is_rewritten_is_made_again() {
    let s = Server::new();
    s.put(JOURNAL, b"generation 1");
    let journal = s.dir.join(JOURNAL);
    let mut once = true;
    AFTER_TAR.set(Some(Box::new(move || if std::mem::take(&mut once) {
        std::fs::write(&journal, b"generation 2").unwrap();
    })));
    let mut lines = Lines::default();
    let made = create(&s.instance, &mut lines).unwrap();
    assert!(lines.0.iter().any(|l| l.contains("retrying")), "{:?}", lines.0);
    let out = crate::hostenv::command("tar").arg("-xzOf").arg(s.backups().join(&made.name)).arg(JOURNAL).output().unwrap();
    assert_eq!(out.stdout, b"generation 2");
}

/// The server reads a journal in two states (transient_journal.cpp), and a busy server needs its backup most.
#[test]
fn a_backup_is_kept_although_the_journal_is_rewritten_every_time() {
    let s = Server::new();
    s.put(JOURNAL, b"generation 1");
    let journal = s.dir.join(JOURNAL);
    let mut n = 1;
    AFTER_TAR.set(Some(Box::new(move || {
        n += 1;
        std::fs::write(&journal, format!("generation {n}")).unwrap();
    })));
    let mut lines = Lines::default();
    let made = create(&s.instance, &mut lines).unwrap();
    assert!(lines.0.iter().any(|l| l == crate::saves::TRANSIENT_KEPT_CHANGING), "{:?}", lines.0);
    AFTER_TAR.set(None);
    s.play_on();
    s.restore(&made.name).0.unwrap();
    s.assert_restored();
}

/// A busy server adds a record to the log all the time.
#[test]
fn a_backup_is_made_in_one_try_while_the_journals_log_grows() {
    let s = Server::new();
    let log = "kiln/data/kiln.build/transient/3ad85aea.log";
    s.put(log, b"KLNTRL02generatichecksum");
    let path = s.dir.join(log);
    AFTER_TAR.set(Some(Box::new(move || {
        let mut f = std::fs::OpenOptions::new().append(true).open(&path).unwrap();
        std::io::Write::write_all(&mut f, b"one more record").unwrap();
    })));
    let mut lines = Lines::default();
    let (made, events) = crate::durable::recording(|| create(&s.instance, &mut lines).unwrap());
    assert!(!lines.0.iter().any(|l| l.contains("journal")), "{:?}", lines.0);
    // and it is on the disk itself before anything counts on it
    use crate::durable::Event;
    let file = s.backups().join(&made.name);
    let flushed = events.iter().position(|e| *e == Event::File(file.clone())).unwrap_or_else(|| panic!("{events:?}"));
    assert!(events[flushed..].contains(&Event::Dir(s.backups())), "{events:?}");
}

impl Server {
    /// What a start of this server through Kiln does first, and what it says.
    fn start(&self) -> Result<Option<String>> {
        before_start(&self.dir, &super::super::run::save_dir(&self.instance).unwrap(), &self.backups(), "local")
    }

    /// The names in the Backups list of what restores put aside.
    fn replaced(&self) -> Vec<String> {
        list(&self.instance).unwrap().into_iter().filter(|b| b.source == "replaced").map(|b| b.name).collect()
    }

    /// Every file in the `before-restore-` folders.
    fn put_aside(&self) -> Vec<Vec<u8>> {
        fn walk(dir: &Path, out: &mut Vec<Vec<u8>>) {
            for e in std::fs::read_dir(dir).unwrap().flatten() {
                if e.path().is_dir() { walk(&e.path(), out) } else { out.push(std::fs::read(e.path()).unwrap()) }
            }
        }
        let mut out = Vec::new();
        self.kept().iter().for_each(|k| walk(k, &mut out));
        out
    }

    /// The server's exe runs without Kiln until `hours` from now and saves.
    fn played(&self, hours: u64) {
        self.put(SAVE, b"played since");
        self.put(WORLD, b"records of what was played since");
        for file in [SAVE, WORLD] {
            std::fs::File::options().write(true).open(self.dir.join(file)).unwrap()
                .set_modified(std::time::SystemTime::now() + Duration::from_secs(hours * 3600)).unwrap();
        }
    }
}

/// The world is moved out of its place before the backup's is moved in: a power cut in between, and the next start made a
/// new world. At every step, on one disk and across two.
#[test]
fn a_restore_cut_short_anywhere_is_taken_back_by_the_next_start() {
    for cross_disk in [false, true] {
        let mut cuts = 0;
        for at in 1.. {
            let s = Server::new();
            let name = s.backup();
            s.play_on();
            let today = s.everything();
            CROSS_DISK.set(cross_disk);
            if !cut(at, || s.restore(&name).0.unwrap()) {
                s.assert_restored();
                assert!(!s.dir.join(MARKER).exists());
                break;
            }
            cuts += 1;
            let world = s.dir.join(SAVE).exists();
            assert!(world || s.replaced().len() == 1, "step {at}: the world is nowhere to be found");
            let said = s.start().unwrap().expect("nothing was said");
            assert!(said.contains(&name) && said.contains("cut short"), "step {at}: {said}");
            assert_eq!(s.everything(), today, "step {at}, across disks: {cross_disk}");
            // settled once: the next start has nothing to say about it, and the backup can be restored
            assert!(!s.start().unwrap().unwrap_or_default().contains("cut short"));
            for k in s.kept() {
                std::fs::remove_dir_all(k).unwrap();
            }
            s.restore(&name).0.unwrap();
            s.assert_restored();
        }
        assert!(cuts > 8, "{cuts} cuts, across disks: {cross_disk}");
    }
}

/// The power goes again while the restore is taken back.
#[test]
fn a_take_back_cut_short_goes_on_at_the_next_start() {
    for (cross_disk, first) in [(false, 5), (false, 11), (true, 7), (true, 17)] {
        for at in 1.. {
            let s = Server::new();
            let name = s.backup();
            s.play_on();
            let today = s.everything();
            CROSS_DISK.set(cross_disk);
            assert!(cut(first, || s.restore(&name).0.unwrap()));
            let went = cut(at, || {
                s.start().unwrap();
            });
            if went {
                s.start().unwrap();
            }
            assert_eq!(s.everything(), today, "step {at} after {first}, across disks: {cross_disk}");
            if !went {
                assert!(at > 2, "{at}");
                break;
            }
        }
    }
}

/// The server's exe started by hand after the power cut finds no world and makes one. The old one comes back, the new one is
/// on the Backups list. In a linked save folder, which is exchanged file by file, Kiln cannot tell a new world from the old
/// one played on: there what is live stays, and the old one is on the list.
#[test]
fn a_world_made_after_a_cut_restore_is_kept_beside_the_old_one() {
    for linked in [false, cfg!(unix)] {
        let s = Server::new();
        #[cfg(unix)]
        if linked {
            std::fs::rename(s.dir.join("savegame"), s.root.join("elsewhere")).unwrap();
            std::os::unix::fs::symlink(s.root.join("elsewhere"), s.dir.join("savegame")).unwrap();
        }
        let name = s.backup();
        s.play_on();
        let today = s.everything();
        let save = std::fs::read(s.dir.join(SAVE)).unwrap();
        // the first step at which the world is gone
        let gone = (1..).find(|at| {
            assert!(cut(*at, || s.restore(&name).0.unwrap()), "the world was never gone");
            let gone = !s.dir.join(SAVE).exists();
            if !gone {
                s.start().unwrap();
            }
            gone
        });
        assert!(gone.is_some());
        s.put(SAVE, b"a new world");
        s.put("savegame/3ad85aea-2", b"a slot of the new world");
        let said = s.start().unwrap().expect("nothing was said");
        assert!(said.contains("cut short"), "linked: {linked}: {said}");
        if linked {
            assert!(said.contains("stays as it is now") && said.contains("Backups page"), "{said}");
            assert_eq!(s.get(SAVE), b"a new world");
            let old = s.replaced().into_iter().find(|n| s.backups().join(n).join(SAVE).exists()).unwrap();
            assert!(said.contains(&old), "{said}");
            s.restore(&old).0.unwrap();
            assert_eq!(std::fs::read(s.dir.join(SAVE)).unwrap(), save);
            continue;
        }
        assert_eq!(std::fs::read(s.dir.join(SAVE)).unwrap(), save, "{said}");
        assert!(!s.dir.join("savegame/3ad85aea-2").exists());
        assert_eq!(s.everything(), today);
        let aside = s.put_aside();
        assert!(aside.contains(&b"a new world".to_vec()) && aside.contains(&b"a slot of the new world".to_vec()));
        // and the list offers it
        let new = s.replaced().into_iter().find(|n| s.backups().join(n).join("savegame/3ad85aea-2").exists()).unwrap();
        s.restore(&new).0.unwrap();
        assert_eq!(s.get(SAVE), b"a new world");
    }
}

/// The save folder is new after the cut, but not all of it is a world the game made in its first minutes: somebody put a
/// copy of their own there, or the new world was played for an hour. It stays, and the old one is on the Backups list.
#[test]
fn a_new_save_folder_with_an_older_or_a_played_world_stays() {
    let now = std::time::SystemTime::now();
    for (case, at) in [("copied in by hand", now - Duration::from_secs(72 * 3600)), ("played for an hour", now + Duration::from_secs(3600))] {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
            s.start().unwrap();
            false
        })), "{case}");
        s.put(SAVE, b"their world");
        s.put("savegame/3ad85aea-index", b"their index");
        std::fs::File::options().write(true).open(s.dir.join(SAVE)).unwrap().set_modified(at).unwrap();
        let said = s.start().unwrap().expect("nothing was said");
        assert!(said.contains("stays as it is now") && said.contains("Backups page"), "{case}: {said}");
        assert_eq!(s.get(SAVE), b"their world", "{case}");
        assert!(s.put_aside().contains(&b"world of today".to_vec()), "{case}");
    }
}

/// Played on after a cut before the first move: nothing of that is taken away.
#[test]
fn a_restore_cut_before_its_first_move_changes_nothing() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    assert!(cut(1, || s.restore(&name).0.unwrap()));
    s.put(SAVE, b"played on");
    s.put(SPAWNED, b"spawned since");
    let said = s.start().unwrap().expect("nothing was said");
    assert!(said.contains("before anything was moved"), "{said}");
    assert_eq!((s.get(SAVE), s.get(SPAWNED)), (b"played on".to_vec(), b"spawned since".to_vec()));
    assert!(s.replaced().is_empty(), "{:?}", s.replaced());
}

/// What a restore replaced is on the list, and restoring it undoes that restore.
#[test]
fn what_a_restore_replaced_can_be_restored() {
    let s = Server::new();
    s.put(REGIONS, b"regions of the backup");
    let name = s.backup();
    s.play_on();
    std::fs::remove_dir_all(s.dir.join(REGIONS).parent().unwrap()).unwrap();
    s.restore(&name).0.unwrap();
    assert_eq!(s.get(REGIONS), b"regions of the backup");
    let replaced = s.replaced();
    assert_eq!(replaced.len(), 1, "{replaced:?}");
    s.restore(&replaced[0]).0.unwrap();
    assert_eq!(s.get(SAVE), b"world of today");
    assert_eq!(s.get("savegame/3ad85aea-1"), b"a slot the backup lacks");
    assert_eq!(s.get(WORLD), b"records of today");
    assert_eq!(s.get(ADMIN), b"admin settings of today");
    assert_eq!(s.get("kiln/data/chestmod/today.json"), b"a file the backup lacks");
    // today had none: the backup's do not stay beside today's world
    assert!(!s.dir.join(REGIONS).exists());
    assert_eq!(s.replaced().len(), 2);
}

/// Another restore, a backup and a world reset settle the one that was cut short first.
#[test]
fn nothing_works_on_a_half_restored_world() {
    let half = || {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        let gone = (1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
            s.start().unwrap();
            false
        }));
        assert!(gone);
        (s, name)
    };
    let (s, name) = half();
    // what was put aside is asked for: it is back in place, and nothing more is done
    let (done, said) = s.restore(&s.replaced()[0]);
    done.unwrap();
    assert!(said.contains(&name), "{said}");
    assert_eq!(s.get(SAVE), b"world of today");
    s.restore(&name).0.unwrap();
    s.start().unwrap();
    s.assert_restored();

    let (s, _) = half();
    let made = s.backup();
    s.put(SAVE, b"later");
    s.restore(&made).0.unwrap();
    assert_eq!(s.get(SAVE), b"world of today");

    let (s, _) = half();
    let reset = crate::server::reset::reset_world(&s.instance, &mut crate::task::NoProgress).unwrap();
    s.start().unwrap();
    assert!(!s.dir.join(SAVE).exists(), "the start brought the deleted world back");
    s.restore(&reset.backup.name).0.unwrap();
    assert_eq!(s.get(SAVE), b"world of today");
}

/// The start is refused, with the ways out, while what was put aside is not there, or the marker cannot be read.
#[test]
fn a_restore_that_cannot_be_taken_back_refuses_the_start() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let today = s.everything();
    assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
        s.start().unwrap();
        false
    })));
    let (aside, unplugged) = (s.kept().remove(0), s.root.join("unplugged"));
    std::fs::rename(&aside, &unplugged).unwrap();
    let e = s.start().unwrap_err();
    for says in ["was not started", "is its disk connected", &aside.display().to_string(), MARKER] {
        assert!(e.message.contains(says), "{says:?} not in {:?}", e.message);
    }
    std::fs::rename(&unplugged, &aside).unwrap();
    let marker = std::fs::read(s.dir.join(MARKER)).unwrap();
    std::fs::write(s.dir.join(MARKER), b"{\"backup\":").unwrap();
    let e = s.start().unwrap_err();
    assert!(e.message.contains("before-restore") && e.message.contains("Backups page"), "{}", e.message);
    // said once, then the server starts
    s.start().unwrap();
    std::fs::write(s.dir.join(MARKER), marker).unwrap();
    s.start().unwrap();
    std::fs::remove_file(s.dir.join(".kiln-restore.json.bad")).unwrap();
    assert_eq!(s.everything(), today);
}

/// The backup folder itself is on the disk that is not connected (a USB drive unplugged after the cut): the start is
/// refused, says that a restore was cut short and which folder is missing, and changes nothing. With the disk back, the
/// world from before is back (kiln#452).
#[test]
fn a_restore_whose_backup_folder_is_unplugged_refuses_the_start_and_names_the_folder() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let today = s.everything();
    assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
        s.start().unwrap();
        false
    })));
    let (backups, unplugged) = (s.backups(), s.root.join("unplugged"));
    std::fs::rename(&backups, &unplugged).unwrap();
    let before = s.everything();
    let e = s.start().unwrap_err();
    let record = s.dir.join(MARKER).display().to_string();  // the way out when the disk never comes back
    for says in ["was not started", "cut short", &name, &backups.display().to_string(), "is its disk connected", &record] {
        assert!(e.message.contains(says), "{says:?} not in {:?}", e.message);
    }
    assert_eq!(s.everything(), before, "{}", e.message);
    assert!(!backups.exists(), "the start made the backup folder again: {}", e.message);
    std::fs::rename(&unplugged, &backups).unwrap();
    assert!(s.start().unwrap().unwrap_or_default().contains("cut short"));
    assert_eq!(s.everything(), today);
}

/// A file of the save that cannot be read (on Windows another program has it open without sharing): the restore
/// changes nothing and names the file (kiln#452).
#[test]
fn a_save_file_that_cannot_be_read_is_named() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let file = SAVE.split('/').fold(s.dir.clone(), |p, part| p.join(part));
    #[cfg(windows)]
    let held = {
        use std::os::windows::fs::OpenOptionsExt;
        std::fs::File::options().read(true).share_mode(0).open(&file).unwrap()
    };
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&file, std::fs::Permissions::from_mode(0o000)).unwrap();
        if std::fs::File::open(&file).is_ok() {
            return; // root reads it all the same
        }
    }
    let e = s.restore(&name).0.expect_err("the restore reported success");
    for says in [&file.display().to_string(), "nothing was changed"] {
        assert!(e.message.contains(says), "{says:?} not in {:?}", e.message);
    }
    #[cfg(windows)]
    drop(held);
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&file, std::fs::Permissions::from_mode(0o644)).unwrap();
    }
    assert_eq!(s.get(SAVE), b"world of today");
    assert!(s.kept().is_empty(), "{:?}", s.kept());
    s.assert_no_staging();
}

/// After the cut a host starts the server's exe without Kiln and weeks are played, whatever world was there by then. The
/// next start through Kiln swaps none of it for the older world: it says where that one is, and one restore brings it back.
#[test]
fn a_world_played_on_after_a_cut_restore_stays() {
    for cross_disk in [false, true] {
        let mut offered = 0;
        for at in 1.. {
            let s = Server::new();
            let name = s.backup();
            s.play_on();
            CROSS_DISK.set(cross_disk);
            if !cut(at, || s.restore(&name).0.unwrap()) {
                break;
            }
            s.played(14 * 24);
            let said = s.start().unwrap().unwrap_or_else(|| panic!("step {at}: nothing was said"));
            let step = format!("step {at}, across disks: {cross_disk}: {said}");
            assert!(said.contains(&name) && said.contains("cut short"), "{step}");
            assert_eq!(s.get(SAVE), b"played since", "{step}");
            assert_eq!(s.get(WORLD), b"records of what was played since", "{step}");
            // settled once, and nothing half-copied is left
            assert!(!s.start().unwrap().unwrap_or_default().contains("cut short"), "{step}");
            s.assert_no_staging();
            assert!(!s.everything().keys().any(|p| p.to_string_lossy().ends_with(PARTIAL)), "{step}");
            let Some(old) = s.replaced().into_iter().find(|n| s.backups().join(n).join(SAVE).exists()) else { continue };
            offered += 1;
            assert!(said.contains(&old) && said.contains("Backups page"), "{step}");
            s.restore(&old).0.unwrap();
            assert_eq!(s.get(SAVE), b"world of today", "{step}");
            assert_eq!(s.get(WORLD), b"records of today", "{step}");
            assert!(s.put_aside().contains(&b"played since".to_vec()), "{step}");
        }
        assert!(offered > 2, "{offered}, across disks: {cross_disk}");
    }
}

/// Weeks later the folder of what was put aside may be gone. The world that is played starts all the same.
#[test]
fn a_played_world_starts_although_what_was_put_aside_is_gone() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    s.put(SPAWNED, b"spawned today");
    assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
        s.start().unwrap();
        false
    })));
    for k in s.kept() {
        std::fs::remove_dir_all(k).unwrap();
    }
    s.played(14 * 24);
    let said = s.start().unwrap().unwrap();
    assert!(said.contains("is not there now"), "{said}");
    assert_eq!(s.get(SAVE), b"played since");
}

/// A copy across disks made now of an old file must not look like something the game saved now.
#[test]
fn a_copy_to_another_disk_is_as_old_as_the_file() {
    let s = Server::new();
    let old = std::time::SystemTime::now() - Duration::from_secs(9 * 3600);
    std::fs::File::options().write(true).open(s.dir.join(SAVE)).unwrap().set_modified(old).unwrap();
    CROSS_DISK.set(true);
    move_entry(&s.dir.join("savegame"), &s.dir.join("moved")).map_err(|(e, _)| e).unwrap();
    let moved = s.dir.join("moved/3ad85aea").metadata().unwrap().modified().unwrap();
    assert_eq!(crate::util::unix(moved), crate::util::unix(old));
}

/// The backup's world was in place at the cut and then played on: for less than 10 minutes, with a clock that went back,
/// with a file from the future in the backup, or with a file from an old archive copied over it. None of them may let
/// `settle_restore` put the older world over it.
#[test]
fn a_world_changed_after_cut_stays_despite_clocks_short_play_or_old_archive_mtimes() {
    let now = std::time::SystemTime::now();
    for case in ["short_play", "backward_clock", "future_backup_mtime", "old_archive_mtime"] {
        let s = Server::new();
        if case == "future_backup_mtime" {
            std::fs::File::options().write(true).open(s.dir.join(SAVE)).unwrap()
                .set_modified(now + Duration::from_secs(48 * 3600)).unwrap();
        }
        let name = s.backup();
        s.play_on();
        let placed = (1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (std::fs::read(s.dir.join(SAVE)).is_ok_and(|b| b == noise(1)) || {
            s.start().unwrap();
            false
        }));
        assert!(placed, "{case}");
        if case == "backward_clock" {
            let mut m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
            m["began"] = serde_json::json!(crate::util::now_unix() + 7200);
            crate::util::write_json_atomic(&s.dir.join(MARKER), &m).unwrap();
        }
        s.put(SAVE, b"played after cut");
        s.put(WORLD, b"records after cut");
        let ts = match case {
            "short_play" => now + Duration::from_secs(5),
            "backward_clock" => now - Duration::from_secs(3600),
            "future_backup_mtime" => now,
            "old_archive_mtime" => now - Duration::from_secs(72 * 3600),
            _ => unreachable!(),
        };
        std::fs::File::options().write(true).open(s.dir.join(SAVE)).unwrap().set_modified(ts).unwrap();
        let said = s.start().unwrap().expect("nothing was said");
        assert!(said.contains("stays as it is now") && said.contains("Backups page"), "{case}: {said}");
        assert_eq!(s.get(SAVE), b"played after cut", "{case}");
        assert_eq!(s.get(WORLD), b"records after cut", "{case}");
        let old = s.replaced().into_iter().find(|n| s.backups().join(n).join(SAVE).exists()).unwrap();
        s.restore(&old).0.unwrap();
        assert_eq!(s.get(SAVE), b"world of today", "{case}");
        assert_eq!(s.get(WORLD), b"records of today", "{case}");
        assert!(s.put_aside().contains(&b"played after cut".to_vec()), "{case}");
    }
}

/// Kiln's records were put aside and the save was not when the power went: the save in its place is the server's own, so
/// those records are its. Played on without Kiln, with Kiln for a moment, or with Kiln for two hours, which made records
/// anew: only then the new ones stay, and the older are on the Backups list.
#[test]
fn a_cut_between_the_records_and_the_save_gives_the_played_world_its_records_back() {
    for (case, since) in [("without Kiln", None), ("a moment", Some(0)), ("two hours", Some(2 * 3600))] {
        let s = Server::new();
        s.put(REGIONS, b"regions of the backup");
        let name = s.backup();
        s.play_on();
        s.put(REGIONS, b"regions of today");
        // the first step at which every one of them is aside
        assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap())
            && ((!s.dir.join(WORLD).exists() && !s.dir.join(REGIONS).exists() && s.dir.join(SAVE).exists()) || {
                s.start().unwrap();
                false
            })), "{case}: never cut between the records and the save");
        s.put(SAVE, b"played since");
        if let Some(secs) = since {
            s.put(WORLD, b"records made anew");
            if secs > 0 {
                std::fs::File::options().write(true).open(s.dir.join(WORLD)).unwrap()
                    .set_modified(std::time::SystemTime::now() + Duration::from_secs(secs)).unwrap();
            }
        }
        let said = s.start().unwrap().expect("nothing was said");
        assert!(said.contains("cut short") && said.contains("the world stays as it is now"), "{case}: {said}");
        assert_eq!(s.get(SAVE), b"played since", "{case}");
        assert_eq!(s.get(REGIONS), b"regions of today", "{case}");
        let anew = case == "two hours";
        assert_eq!(s.get(WORLD), if anew { b"records made anew".to_vec() } else { b"records of today".to_vec() }, "{case}");
        assert_eq!(said.contains("the older ones are"), anew, "{case}: {said}");
        assert_eq!(said.contains("Backups page"), since.is_some(), "{case}: {said}");
        let aside = s.put_aside();
        assert_eq!(aside.contains(&b"records of today".to_vec()), anew, "{case}");
        assert_eq!(aside.contains(&b"records made anew".to_vec()), case == "a moment", "{case}");
        assert_eq!(s.replaced().len(), usize::from(since.is_some()), "{case}: {:?}", s.replaced());
        assert!(!s.start().unwrap().unwrap_or_default().contains("cut short"), "{case}");
    }
}

/// A legacy marker without `known_save_files` (e.g. from 0.2.0-dev.33.31) keeps both worlds when `began` is absent or
/// the clock jumped backward.
#[test]
fn a_legacy_marker_without_known_files_keeps_both_when_unsure() {
    for drop_began in [true, false] {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        let gone = (1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
            s.start().unwrap();
            false
        }));
        assert!(gone);
        let mut m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
        let obj = m.as_object_mut().unwrap();
        obj.remove("known_save_files");
        if drop_began {
            obj.remove("began");
        } else {
            obj.insert("began".into(), serde_json::json!(crate::util::now_unix() + 3600));
        }
        crate::util::write_json_atomic(&s.dir.join(MARKER), &m).unwrap();
        s.put(SAVE, b"played on legacy marker");
        let old = std::time::SystemTime::now() - Duration::from_secs(600);
        std::fs::File::options().write(true).open(s.dir.join(SAVE)).unwrap().set_modified(old).unwrap();
        let said = s.start().unwrap().expect("nothing was said");
        assert!(said.contains("stays as it is now"), "drop_began={drop_began}: {said}");
        assert_eq!(s.get(SAVE), b"played on legacy marker");
        assert!(s.put_aside().contains(&b"world of today".to_vec()));
    }
}

/// A record as 0.2.0-dev.33.31 wrote it has no file hashes. Cut at every step: a save that had not left its place keeps
/// its records, a missing one is put back, and the backup's copy that arrived stays with today's world on the Backups
/// page.
#[test]
fn a_restore_record_of_0_2_0_dev_33_31_is_settled_at_every_cut() {
    let (mut records_had_left, mut backup_stays) = (false, false);
    for at in 1.. {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        if !cut(at, || s.restore(&name).0.unwrap()) {
            break;
        }
        let path = s.dir.join(MARKER);
        if !path.exists() {
            continue;
        }
        let mut m: serde_json::Value = crate::util::read_json(&path).unwrap().unwrap();
        m.as_object_mut().unwrap().remove("known_save_files").unwrap();
        let fields: Vec<&str> = m.as_object().unwrap().keys().map(String::as_str).collect();
        assert_eq!(fields.len(), 5, "{fields:?}");
        assert!(m["began"].is_i64());
        crate::util::write_json_atomic(&path, &m).unwrap();
        records_had_left |= !s.dir.join(WORLD).exists() && std::fs::read(s.dir.join(SAVE)).is_ok_and(|b| b == b"world of today");

        let said = s.start().unwrap().expect("nothing was said");
        assert!(!path.exists(), "cut {at}: {said}");
        let save = s.get(SAVE);
        if save == b"world of today" {
            assert_eq!(s.get(WORLD), b"records of today", "cut {at}: {said}");
            assert_eq!(s.get("kiln/data/worlds/ffff0000/1/world.json"), b"a world the backup lacks", "cut {at}: {said}");
            assert_eq!(s.get("savegame/3ad85aea-1"), b"a slot the backup lacks", "cut {at}: {said}");
            assert_eq!(s.get(ADMIN), b"admin settings of today", "cut {at}: {said}");
            assert!(!said.contains("which changed since"), "cut {at}: {said}");
        } else {
            backup_stays = true;
            assert_eq!(save, noise(1), "cut {at}: {said}");
            assert!(said.contains("Backups page"), "cut {at}: {said}");
            assert!(s.put_aside().contains(&b"world of today".to_vec()), "cut {at}: {said}");
            assert!(s.put_aside().contains(&b"records of today".to_vec()), "cut {at}: {said}");
        }
    }
    assert!(records_had_left && backup_stays);
}

/// A symlink inside `kiln/data` is never followed out of the server folder during restore merge.
#[cfg(unix)]
#[test]
fn restore_merge_does_not_follow_a_symlink_inside_kiln_data() {
    let s = Server::new();
    s.put(REGIONS, b"regions of backup");
    let name = s.backup();
    s.play_on();
    let outside = s.root.join("outside");
    std::fs::create_dir_all(&outside).unwrap();
    std::fs::write(outside.join("secret.txt"), b"untouched").unwrap();
    // Replace kiln/data/chestmod with a symlink to `outside`: restore must replace the symlink itself, not write into `outside`.
    let chestmod = s.dir.join("kiln/data/chestmod");
    std::fs::remove_dir_all(&chestmod).unwrap();
    std::os::unix::fs::symlink(&outside, &chestmod).unwrap();
    s.restore(&name).0.unwrap();
    assert_eq!(std::fs::read(outside.join("secret.txt")).unwrap(), b"untouched");
    assert!(!outside.join("chests.json").exists(), "restore followed symlink out of kiln/data");
    assert!(!chestmod.symlink_metadata().unwrap().file_type().is_symlink());
    assert_eq!(s.get(CHESTS), b"chests of the backup");

    // A symlink in the parent of a world-record directory (`kiln/data/kiln.build`) is refused cleanly.
    let s2 = Server::new();
    s2.put(REGIONS, b"regions of backup");
    let name2 = s2.backup();
    let outside2 = s2.root.join("outside2");
    std::fs::create_dir_all(&outside2).unwrap();
    let kb = s2.dir.join("kiln/data/kiln.build");
    std::fs::remove_dir_all(&kb).unwrap();
    std::os::unix::fs::symlink(&outside2, &kb).unwrap();
    let err = s2.restore(&name2).0.unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused, "{}", err.message);
    assert!(!outside2.join("regions").exists());
}

/// An unreadable `.kiln-restore.json` still succeeds when `.kiln-restore.json.bad` already exists, and a symlinked
/// `.kiln-restore.json` is refused without following its target.
#[test]
fn settle_restore_handles_existing_bad_marker_and_refuses_symlink_marker() {
    let s = Server::new();
    std::fs::write(s.dir.join(".kiln-restore.json.bad"), b"previous bad").unwrap();
    std::fs::write(s.dir.join(MARKER), b"{broken").unwrap();
    let e = s.start().unwrap_err();
    assert!(e.message.contains("cannot be read"), "{}", e.message);
    assert_eq!(std::fs::read(s.dir.join(".kiln-restore.json.bad")).unwrap(), b"{broken");
    assert!(!s.dir.join(MARKER).exists());

    #[cfg(unix)]
    {
        let target = s.root.join("marker-target.json");
        std::fs::write(&target, b"{broken").unwrap();
        std::os::unix::fs::symlink(&target, s.dir.join(MARKER)).unwrap();
        let e = s.start().unwrap_err();
        assert_eq!(e.code, ErrorCode::Refused, "{}", e.message);
        assert!(target.exists(), "symlink target must not be touched");
    }
}

/// `settle_restore_checked` re-checks that the server is stopped after acquiring `server_lock` and `new_build_lock`.
#[test]
fn settle_restore_checked_rechecks_stopped_under_lock_and_respects_new_build_lock() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let today = s.everything();
    let gone = (1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
        s.start().unwrap();
        false
    }));
    assert!(gone);
    // Server started between caller's check and taking the lock: must refuse without moving anything.
    let e = settle_restore_checked(
        &s.dir, &s.backups(), "local",
        &|| Err(Error::new(ErrorCode::Conflict, "server started")),
    ).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{}", e.message);
    assert!(s.dir.join(MARKER).exists());

    // Holding new-build/.lock must block settle_restore too.
    let core_lock = crate::saves::new_build_lock(&s.dir).unwrap().expect("kiln dir exists");
    let e = settle_restore(&s.dir, &s.backups(), "local").unwrap_err();
    assert_eq!(e.code, ErrorCode::Busy, "{}", e.message);
    assert!(s.dir.join(MARKER).exists());
    drop(core_lock);

    s.start().unwrap();
    assert_eq!(s.everything(), today);
}

/// Tarball creation asks for `server_lock`, restores hold `new_build_lock`, and both restore and world reset refuse while
/// Kiln.Saves has an active staged restore marker (`kiln/backups/restore.active.json`).
#[test]
fn server_backup_restore_and_reset_respect_locks_and_native_active_marker() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let before = s.everything();

    // create() asks for server_lock
    let held = crate::saves::server_lock(&s.backups(), "local").unwrap();
    let e = create(&s.instance, &mut crate::task::NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Busy, "{}", e.message);
    drop(held);

    // restore() holds new_build_lock
    let core_lock = crate::saves::new_build_lock(&s.dir).unwrap().expect("kiln dir exists");
    let e = s.restore(&name).0.unwrap_err();
    assert_eq!(e.code, ErrorCode::Busy, "{}", e.message);
    assert_eq!(s.everything(), before);
    drop(core_lock);

    // Kiln.Saves restore.active.json blocks both restore() and reset_world()
    let active = s.dir.join("kiln/backups/restore.active.json");
    std::fs::create_dir_all(active.parent().unwrap()).unwrap();
    std::fs::write(&active, b"{}").unwrap();
    let e = s.restore(&name).0.unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{}", e.message);
    assert!(e.message.contains("restore.active.json"), "{}", e.message);
    let e = crate::server::reset::reset_world(&s.instance, &mut crate::task::NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{}", e.message);
    assert!(e.message.contains("restore.active.json"), "{}", e.message);
    assert_eq!(s.get(SAVE), b"world of today");
    std::fs::remove_file(&active).unwrap();

    s.restore(&name).0.unwrap();
    s.assert_restored();
}

/// Cut after placing the backup's world and records (before removing `.kiln-restore.json`): if the `before-restore-`
/// folder is missing (unplugged disk) or lost its `savegame`, `settle_restore` must refuse instead of deleting the marker
/// and claiming the pre-restore world is back (or mixing pre-restore records with the backup's save).
#[test]
fn unplugged_aside_after_placing_backup_refuses_instead_of_committing_backup_or_mixing_records() {
    for only_save_missing in [false, true] {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        let today = s.everything();
        let placed = (1..40).any(|at| cut(at, || s.restore(&name).0.unwrap())
            && ((std::fs::read(s.dir.join(SAVE)).is_ok_and(|b| b == noise(1))
                && std::fs::read(s.dir.join(WORLD)).is_ok_and(|b| b == b"records of the backup"))
                || { s.start().unwrap(); false }));
        assert!(placed, "only_save_missing={only_save_missing}");
        let m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
        let aside = PathBuf::from(m["aside"].as_str().unwrap());
        let unplugged = s.root.join("unplugged");
        if only_save_missing {
            std::fs::rename(aside.join("savegame"), &unplugged).unwrap();
        } else {
            std::fs::rename(&aside, &unplugged).unwrap();
        }
        let e = s.start().expect_err(&format!("only_save_missing={only_save_missing}: must refuse when pre-restore save is missing"));
        assert!(e.message.contains("is its disk connected") || e.message.contains("not there"), "only_save_missing={only_save_missing}: {}", e.message);
        assert!(s.dir.join(MARKER).exists(), "only_save_missing={only_save_missing}: marker must stay");
        assert_eq!(s.get(SAVE), noise(1), "only_save_missing={only_save_missing}");
        assert_eq!(s.get(WORLD), b"records of the backup", "only_save_missing={only_save_missing}: must not mix T1 records with T0 save");
        if only_save_missing {
            std::fs::rename(&unplugged, aside.join("savegame")).unwrap();
        } else {
            std::fs::rename(&unplugged, &aside).unwrap();
        }
        s.start().unwrap();
        assert_eq!(s.everything(), today, "only_save_missing={only_save_missing}");
    }
}

/// On a non-linked save folder (moved as a whole), deleting a file from `savegame` after a cut leaves a strict subset
/// of the recorded hashes; Kiln must treat that as changed and keep both instead of silently overwriting live.
#[test]
fn deleted_save_file_on_non_linked_save_counts_as_changed_and_keeps_both() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let placed = (1..30).any(|at| cut(at, || s.restore(&name).0.unwrap())
        && (std::fs::read(s.dir.join(SAVE)).is_ok_and(|b| b == noise(1)) || { s.start().unwrap(); false }));
    assert!(placed);
    std::fs::remove_file(s.dir.join("savegame/3ad85aea-index")).unwrap();
    let said = s.start().unwrap().expect("nothing was said");
    assert!(said.contains("stays as it is now") && said.contains("Backups page"), "{said}");
    assert_eq!(s.get(SAVE), noise(1));
    assert!(!s.dir.join("savegame/3ad85aea-index").exists());
    assert!(s.put_aside().contains(&b"world of today".to_vec()));
}

/// `just_made` must not treat a live save folder as an empty freshly-made world when the clock jumped backward since the
/// restore began, when a file's mtime is ahead of `now` (e.g. UTC+N ZIP/FAT copy onto a UTC server or backward clock jump),
/// or when the marker has no file hashes.
#[test]
fn just_made_does_not_overwrite_on_backward_clock_future_utc_mtime_or_legacy_marker() {
    let now = std::time::SystemTime::now();
    for case in ["backward_clock_began", "utc_ahead_mtime", "legacy_marker_no_hashes"] {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || {
            s.start().unwrap();
            false
        })), "{case}");
        if case == "backward_clock_began" {
            let mut m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
            m["began"] = serde_json::json!(crate::util::now_unix() + 3600);
            crate::util::write_json_atomic(&s.dir.join(MARKER), &m).unwrap();
        } else if case == "legacy_marker_no_hashes" {
            let mut m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
            m.as_object_mut().unwrap().remove("known_save_files");
            crate::util::write_json_atomic(&s.dir.join(MARKER), &m).unwrap();
        }
        s.put(SAVE, b"world to keep");
        if case == "utc_ahead_mtime" {
            // e.g. a 58-minute-old save zipped in UTC+1 and unzipped on a UTC server: lands 2 min ahead of now
            std::fs::File::options().write(true).open(s.dir.join(SAVE)).unwrap()
                .set_modified(now + Duration::from_secs(120)).unwrap();
        }
        let said = s.start().unwrap().expect("nothing was said");
        assert!(said.contains("stays as it is now") && said.contains("Backups page"), "{case}: {said}");
        assert_eq!(s.get(SAVE), b"world to keep", "{case}");
        assert!(s.put_aside().contains(&b"world of today".to_vec()), "{case}");
    }
}

/// `played_records` must keep live records when the backup had a future mtime (poisoning `marker.began`), when records
/// were hand-copied with older mtimes, or when a file's mtime is ahead of `now` (clock jump / UTC skew).
#[test]
fn played_records_keeps_new_records_on_future_backup_mtime_or_backward_clock_or_copied_records() {
    let now = std::time::SystemTime::now();
    for case in ["future_backup_mtime", "copied_older_records", "future_record_mtime"] {
        let s = Server::new();
        if case == "future_backup_mtime" {
            std::fs::File::options().write(true).open(s.dir.join(SAVE)).unwrap()
                .set_modified(now + Duration::from_secs(48 * 3600)).unwrap();
        }
        let name = s.backup();
        s.play_on();
        assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap())
            && ((!s.dir.join(WORLD).exists() && s.dir.join(SAVE).exists()) || { s.start().unwrap(); false })), "{case}");
        s.put(SAVE, b"played since");
        s.put(WORLD, b"records to keep");
        let ts = match case {
            "future_backup_mtime" => now + Duration::from_secs(2 * 3600),
            "copied_older_records" => now - Duration::from_secs(72 * 3600),
            "future_record_mtime" => now + Duration::from_secs(120),
            _ => unreachable!(),
        };
        std::fs::File::options().write(true).open(s.dir.join(WORLD)).unwrap().set_modified(ts).unwrap();
        let said = s.start().unwrap().expect("nothing was said");
        assert!(said.contains("stays as it is now") && said.contains("Backups page"), "{case}: {said}");
        assert_eq!(s.get(SAVE), b"played since", "{case}");
        assert_eq!(s.get(WORLD), b"records to keep", "{case}");
        assert!(s.put_aside().contains(&b"records of today".to_vec()), "{case}");
        // When ONLY `worlds` was aside and stayed new, no record was put back: do not falsely claim records are back.
        assert!(!said.contains("records of it are back"), "{case}: {said}");
    }
}

/// A legacy marker without `known_save_files` never guesses from timestamps even when `began` is in the past and the
/// save's mtime is older than `began`: it keeps both and says why. Unreadable save files also keep both and say why, and
/// an unreadable (non-parse-error) `.kiln-restore.json` is not renamed to `.bad`.
#[test]
fn legacy_marker_without_hashes_never_guesses_from_timestamps_and_says_why() {
    let now = std::time::SystemTime::now();
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let placed = (1..30).any(|at| cut(at, || s.restore(&name).0.unwrap())
        && (std::fs::read(s.dir.join(SAVE)).is_ok_and(|b| b == noise(1)) || { s.start().unwrap(); false }));
    assert!(placed);
    let mut m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
    let obj = m.as_object_mut().unwrap();
    obj.remove("known_save_files");
    obj.insert("began".into(), serde_json::json!(crate::util::now_unix() - 60));
    crate::util::write_json_atomic(&s.dir.join(MARKER), &m).unwrap();
    for rel in [SAVE, "savegame/3ad85aea-index"] {
        std::fs::File::options().write(true).open(s.dir.join(rel)).unwrap()
            .set_modified(now - Duration::from_secs(3600)).unwrap();
    }
    let said = s.start().unwrap().expect("nothing was said");
    assert!(said.contains("stays as it is now") && said.contains("Backups page"), "{said}");
    assert!(said.contains("no file hashes"), "should say why it was unsure: {said}");
    assert!(!said.contains("was played on since"), "must not falsely claim it was played on: {said}");
    assert_eq!(s.get(SAVE), noise(1));
    assert!(s.put_aside().contains(&b"world of today".to_vec()));

    #[cfg(unix)]
    if unsafe { libc::geteuid() } != 0 {
        use std::os::unix::fs::PermissionsExt;
        // Unreadable save file -> keep both and say why
        let s2 = Server::new();
        let name2 = s2.backup();
        s2.play_on();
        let placed2 = (1..30).any(|at| cut(at, || s2.restore(&name2).0.unwrap())
            && (std::fs::read(s2.dir.join(SAVE)).is_ok_and(|b| b == noise(1)) || { s2.start().unwrap(); false }));
        assert!(placed2);
        std::fs::set_permissions(s2.dir.join(SAVE), std::fs::Permissions::from_mode(0o000)).unwrap();
        let said2 = s2.start().unwrap().expect("nothing was said");
        std::fs::set_permissions(s2.dir.join(SAVE), std::fs::Permissions::from_mode(0o644)).unwrap();
        assert!(said2.contains("stays as it is now") && said2.contains("Backups page"), "{said2}");
        assert!(said2.contains("could not be read"), "{said2}");
        assert!(s2.put_aside().contains(&b"world of today".to_vec()));

        // Unreadable (I/O permission error) `.kiln-restore.json` must NOT be renamed to `.bad`
        let s3 = Server::new();
        let name3 = s3.backup();
        s3.play_on();
        assert!((1..30).any(|at| cut(at, || s3.restore(&name3).0.unwrap()) && (!s3.dir.join(SAVE).exists() || { s3.start().unwrap(); false })));
        std::fs::set_permissions(s3.dir.join(MARKER), std::fs::Permissions::from_mode(0o000)).unwrap();
        let err = s3.start().unwrap_err();
        std::fs::set_permissions(s3.dir.join(MARKER), std::fs::Permissions::from_mode(0o644)).unwrap();
        assert!(s3.dir.join(MARKER).exists(), "I/O error must not rename marker to .bad: {}", err.message);
        assert!(!s3.dir.join(".kiln-restore.json.bad").exists());
    }
}

/// When `take_back` moves a freshly-made world (or short-lived records) out of the way into a new `before-restore-`
/// folder, the message must name that folder on the server's Backups page too.
#[test]
fn take_back_names_moved_aside_copy_on_backups_page() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    assert!((1..30).any(|at| cut(at, || s.restore(&name).0.unwrap()) && (!s.dir.join(SAVE).exists() || { s.start().unwrap(); false })));
    s.put(SAVE, b"a freshly made world");
    let said = s.start().unwrap().expect("nothing was said");
    let new_aside = s.replaced().into_iter().find(|n| s.backups().join(n).join(SAVE).exists()).unwrap();
    assert!(said.contains(&new_aside) && said.contains("Backups page"), "{said}");
}

/// A tarball backup started while the server runs must block a concurrent restore or world reset if the server stops
/// mid-backup, without blocking a crashed server from starting again via `before_start`.
#[cfg(target_os = "linux")]
#[test]
fn running_backup_blocks_concurrent_restore_and_reset_without_blocking_server_start() {
    use std::os::unix::process::CommandExt;
    use std::sync::{Arc, Mutex};
    let mut s = Server::new();
    s.instance.runner = ServerRunner::Kilnctl;
    let name = s.backup();
    s.play_on();
    // Create the mods-off store folder so `note_server_start_with_mods` exercises `server_lock` during `before_start`.
    std::fs::create_dir_all(crate::saves::server_store_dir(&s.backups(), mods_off_id(&s.instance))).unwrap();
    let child = std::process::Command::new("sh")
        .arg0(crate::server::game::EXE)
        .args(["-c", "read x"])
        .current_dir(&s.dir)
        .stdin(std::process::Stdio::piped())
        .spawn()
        .unwrap();
    let child = Arc::new(Mutex::new(Some(child)));
    assert!(super::super::run::pid(&s.instance).is_some(), "dummy server process must be detected as running");

    let child_in = Arc::clone(&child);
    let inst_in = s.instance.clone();
    let dir_in = s.dir.clone();
    let backups_in = s.backups();
    let name_in = name.clone();
    let checked = Arc::new(Mutex::new(None::<(Result<()>, Result<()>, Result<Option<String>>)>));
    let checked_in = Arc::clone(&checked);
    AFTER_TAR.set(Some(Box::new(move || {
        if let Some(mut c) = child_in.lock().unwrap().take() {
            let _ = c.kill();
            let _ = c.wait();
            assert!(super::super::run::pid(&inst_in).is_none());
            // Run on a separate thread so nested `tarball()` inside `reset_world` cannot re-enter `AFTER_TAR`
            // and to exercise OS file locks across threads.
            let inst_t = inst_in.clone();
            let dir_t = dir_in.clone();
            let backups_t = backups_in.clone();
            let name_t = name_in.clone();
            let res = std::thread::spawn(move || {
                let r_restore = restore(&inst_t, &name_t, &mut crate::task::NoProgress);
                let r_reset = crate::server::reset::reset_world(&inst_t, &mut crate::task::NoProgress).map(|_| ());
                let r_start = before_start(&dir_t, &dir_t.join("savegame"), &backups_t, mods_off_id(&inst_t));
                (r_restore, r_reset, r_start)
            }).join().unwrap();
            *checked_in.lock().unwrap() = Some(res);
        }
    })));
    let made = create(&s.instance, &mut crate::task::NoProgress);
    AFTER_TAR.set(None);
    if let Some(mut c) = child.lock().unwrap().take() {
        let _ = c.kill();
        let _ = c.wait();
    }
    made.unwrap();
    let (r_restore, r_reset, r_start) = checked.lock().unwrap().take().expect("AFTER_TAR did not run");
    let e_restore = r_restore.expect_err("restore must be refused while running backup still holds world read lock");
    assert_eq!(e_restore.code, ErrorCode::Busy, "{}", e_restore.message);
    let e_reset = r_reset.expect_err("reset_world must be refused while running backup still holds world read lock");
    assert_eq!(e_reset.code, ErrorCode::Busy, "{}", e_reset.message);
    r_start.expect("crashed server restart (before_start) must not be blocked by a running-server backup");
    assert_eq!(s.get(SAVE), b"world of today");
}

/// Cuts a restore of `name` at the first step after which `at_last` holds, and says which that is; the ones before are
/// taken back again.
fn cut_when(s: &Server, name: &str, at_last: impl Fn() -> bool) -> u32 {
    (1..60).find(|at| cut(*at, || s.restore(name).0.unwrap()) && (at_last() || {
        s.start().unwrap();
        false
    })).expect("no cut leaves the server so")
}

/// The folder of what the restore that was cut short had put aside.
fn aside_of(s: &Server) -> PathBuf {
    let m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
    m["aside"].as_str().unwrap().into()
}

/// The save folder, and what is in it, moved out of the server folder with a link in its place.
#[cfg(unix)]
fn link_save(s: &Server) {
    std::fs::rename(s.dir.join("savegame"), s.root.join("elsewhere")).unwrap();
    std::os::unix::fs::symlink(s.root.join("elsewhere"), s.dir.join("savegame")).unwrap();
}

/// The power went once the backup's files had arrived, and the disk of the backup folder is not there at the next start:
/// the world from before the restore is on it. Refused, with the record kept, whatever kind of folder the save is in and
/// whatever was there before; with the disk back the world is.
#[test]
fn nothing_is_settled_while_the_disk_with_the_old_world_is_gone() {
    for case in ["linked", "linked, every name there", "no world before", "a backup without a save", "a record of 33.31"] {
        if case.starts_with("linked") && !cfg!(unix) {
            continue;
        }
        let s = Server::new();
        #[cfg(unix)]
        if case.starts_with("linked") {
            link_save(&s);
            s.put("savegame/3ad85aea-z", b"the last file of the backup");
        }
        let mut name = s.backup();
        s.play_on();
        match case {
            // then none of today's names is missing once the backup's files are there
            "linked, every name there" => ["savegame/3ad85aea-1", "savegame/3ad85aea-z"].iter().for_each(|f| std::fs::remove_file(s.dir.join(f)).unwrap()),
            "no world before" => {
                std::fs::remove_dir_all(s.dir.join("savegame")).unwrap();
                std::fs::remove_dir_all(s.dir.join("kiln/data/worlds")).unwrap();
            }
            "a backup without a save" => {
                s.put(ADMIN, b"admin settings of the backup");
                name = "local-savegame-data-only.tar.gz".into();
                assert!(std::process::Command::new("tar").arg("-czf").arg(s.backups().join(&name)).arg("-C").arg(&s.dir)
                    .arg(ADMIN).status().unwrap().success());
                s.put(ADMIN, b"admin settings of today");
            }
            _ => {}
        }
        let today = s.everything();
        let there = |rel: &str, what: &[u8]| std::fs::read(s.dir.join(rel)).is_ok_and(|b| b == what);
        cut_when(&s, &name, || match case {
            "a backup without a save" => there(ADMIN, b"admin settings of the backup"),
            _ => there(SAVE, &noise(1)) && there(ADMIN, b"admin settings of the backup"),
        });
        if case == "a record of 33.31" {
            let mut m: serde_json::Value = crate::util::read_json(&s.dir.join(MARKER)).unwrap().unwrap();
            m.as_object_mut().unwrap().remove("known_save_files").unwrap();
            crate::util::write_json_atomic(&s.dir.join(MARKER), &m).unwrap();
        }
        let half = s.everything();
        let aside = aside_of(&s);
        std::fs::rename(&aside, s.root.join("unplugged")).unwrap();
        let e = s.start().expect_err(&format!("{case}: started although the old world is not there"));
        for says in ["was not started", "is its disk connected", &aside.display().to_string(), MARKER] {
            assert!(e.message.contains(says), "{case}: {says:?} not in {:?}", e.message);
        }
        assert_eq!(s.everything(), half, "{case}: {}", e.message);
        std::fs::rename(s.root.join("unplugged"), &aside).unwrap();
        let said = s.start().unwrap().unwrap();
        if case == "a record of 33.31" {
            // it cannot tell the backup's copy from a world played since: both are kept
            assert_eq!(s.get(SAVE), noise(1), "{said}");
            assert!(s.put_aside().contains(&b"world of today".to_vec()), "{said}");
        } else {
            assert_eq!(s.everything(), today, "{case}: {said}");
            assert!(case == "no world before" || s.get(SAVE) == b"world of today", "{case}: {said}");
        }
        assert_eq!(said.contains("no world before"), case == "no world before", "{case}: {said}");
    }
}

/// A server with mod data and no world: the backup's world arrives before anything leaves. Cut anywhere, it is taken back
/// as a whole; played on by then, it stays, and nobody is told that nothing had been moved.
#[test]
fn a_cut_restore_onto_a_server_without_a_world_is_settled() {
    for played in [false, true] {
        let mut came = 0;
        for at in 1.. {
            let s = Server::new();
            let name = s.backup();
            s.play_on();
            std::fs::remove_dir_all(s.dir.join("savegame")).unwrap();
            std::fs::remove_dir_all(s.dir.join("kiln/data/worlds")).unwrap();
            let today = s.everything();
            if !cut(at, || s.restore(&name).0.unwrap()) {
                break;
            }
            let there = s.dir.join(SAVE).exists();
            came += u32::from(there);
            if played && there {
                s.put(SAVE, b"played since");
            }
            let said = s.start().unwrap().unwrap();
            if played && there {
                assert_eq!(s.get(SAVE), b"played since", "step {at}: {said}");
                assert!(said.contains("the world changed since") && !said.contains("is not there now"), "step {at}: {said}");
            } else {
                assert_eq!(s.everything(), today, "step {at}: {said}");
                assert_eq!(said.contains("no world before"), there, "step {at}: {said}");
            }
        }
        assert!(came > 3, "{came}");
    }
}

/// The disk with the old world is gone, but the backup's world was played on by then: it starts, and nobody is told that
/// nothing had been moved.
#[test]
fn a_played_world_says_that_the_old_one_is_not_there() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    cut_when(&s, &name, || std::fs::read(s.dir.join(ADMIN)).is_ok_and(|b| b == b"admin settings of the backup"));
    let aside = aside_of(&s);
    std::fs::rename(&aside, s.root.join("unplugged")).unwrap();
    s.played(1);
    let said = s.start().unwrap().unwrap();
    assert!(!said.contains("before anything was moved"), "{said}");
    assert!(said.contains(&format!("{} and is not there now", aside.display())), "{said}");
    assert_eq!((s.get(SAVE), s.get(WORLD)), (b"played since".to_vec(), b"records of what was played since".to_vec()));
}

/// Kiln's records were aside and no file of the save was: they are the live world's, also when the save folder is a link,
/// or holds a link, so that its files cannot all be compared.
#[cfg(unix)]
#[test]
fn a_world_in_or_with_a_link_gets_its_records_back_too() {
    for case in ["the save folder is a link", "a link in the save folder"] {
        let s = Server::new();
        if case == "the save folder is a link" {
            link_save(&s);
        } else {
            std::os::unix::fs::symlink(s.root.join("elsewhere"), s.dir.join("savegame/copies")).unwrap();
        }
        let name = s.backup();
        s.play_on();
        cut_when(&s, &name, || !s.dir.join(WORLD).exists() && s.get(SAVE) == b"world of today");
        s.put(SAVE, b"played since");
        s.put("savegame/3ad85aea-2", b"a slot made since");
        let said = s.start().unwrap().unwrap();
        assert!(said.contains("the world stays as it is now, and Kiln's records of it are back"), "{case}: {said}");
        assert_eq!(s.get(SAVE), b"played since", "{case}: {said}");
        assert_eq!(s.get("savegame/3ad85aea-2"), b"a slot made since", "{case}: {said}");
        assert_eq!(s.get("savegame/3ad85aea-1"), b"a slot the backup lacks", "{case}: {said}");
        assert_eq!(s.get(WORLD), b"records of today", "{case}: {said}");
        assert!(s.replaced().is_empty(), "{case}: {:?}", s.replaced());
    }
}

/// A restore fails while another program has a file of the backup's save open. The copy leaves its place whole or not at
/// all: a half-deleted one would pass for a world that changed since, and keep the old one away.
#[test]
fn a_backup_copy_in_use_is_never_left_half_deleted() {
    for renames in [true, false] {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        let today = s.everything();
        FAIL_PLACING.set(Some(CHESTS.into()));
        THEN_IN_USE.set(Some(InUse { file: s.dir.join("savegame/3ad85aea-index"), renames }));
        let e = s.restore(&name).0.expect_err("the restore reported success");
        if renames {
            assert!(e.message.contains("everything was put back"), "{}", e.message);
        } else {
            assert!(e.message.contains("NOT everything could be put back"), "{}", e.message);
            assert_eq!(s.get(SAVE), noise(1), "half of the backup's copy is left: {}", e.message);
            assert!(!s.dir.join(WORLD).exists(), "today's records are beside the backup's save: {}", e.message);
        }
        IN_USE.set(None);
        FAIL_PLACING.set(None);
        s.start().unwrap();
        assert_eq!(s.everything(), today, "it may be renamed: {renames}");
    }
}

/// The power goes while a cut restore is taken back, and the server's exe runs without Kiln before the next start. At no
/// step is one world's save beside the other's records, and the old world is whole: in its place, or on the Backups list.
#[test]
fn a_second_cut_never_mixes_two_worlds() {
    let arrived = |s: &Server| std::fs::read(s.dir.join(ADMIN)).is_ok_and(|b| b == b"admin settings of the backup");
    let first = {
        let s = Server::new();
        let name = s.backup();
        s.play_on();
        cut_when(&s, &name, || arrived(&s))
    };
    for cross_disk in [false, true] {
        for at in 1.. {
            let s = Server::new();
            let name = s.backup();
            s.play_on();
            assert!(cut(first, || s.restore(&name).0.unwrap()) && arrived(&s));
            CROSS_DISK.set(cross_disk);
            if !cut(at, || { s.start().unwrap(); }) {
                assert!(at > 6, "{at}");
                break;
            }
            let step = format!("step {at}, across disks: {cross_disk}");
            let (save, world) = (std::fs::read(s.dir.join(SAVE)).ok(), std::fs::read(s.dir.join(WORLD)).ok());
            if let (Some(save), Some(world)) = (&save, &world) {
                assert_eq!(save == b"world of today", world == b"records of today", "{step}");
            }
            s.put(SAVE, b"played since");
            let said = s.start().unwrap().unwrap_or_default();
            let whole = |save: &Path, world: &Path| std::fs::read(world).is_ok_and(|b| b == b"records of today")
                && std::fs::read(save).is_ok_and(|b| b == b"world of today" || b == b"played since");
            assert!(whole(&s.dir.join(SAVE), &s.dir.join(WORLD))
                || s.kept().iter().any(|k| whole(&k.join(SAVE), &k.join("kiln-data/worlds/3ad85aea/7/world.json"))), "{step}: {said}");
        }
    }
}

/// A backup of a stopped server runs while the server comes back (a crash, and systemd starts it again 15 seconds later):
/// the start is not refused, for nobody would try it again. A restore and a reset are.
#[test]
fn a_backup_of_a_stopped_server_keeps_nobody_from_starting_it() {
    let s = Server::new();
    let name = s.backup();
    s.play_on();
    let said = std::rc::Rc::new(RefCell::new(None));
    let (told, instance, dir, backups) = (said.clone(), s.instance.clone(), s.dir.clone(), s.backups());
    AFTER_TAR.set(Some(Box::new(move || {
        let (instance, name, dir, backups) = (instance.clone(), name.clone(), dir.clone(), backups.clone());
        // (on a thread of its own the backup of the reset does not end up here)
        *told.borrow_mut() = Some(std::thread::spawn(move || (
            restore(&instance, &name, &mut crate::task::NoProgress),
            crate::server::reset::reset_world(&instance, &mut crate::task::NoProgress).map(|_| ()),
            before_start(&dir, &dir.join("savegame"), &backups, mods_off_id(&instance)),
        )).join().unwrap());
    })));
    create(&s.instance, &mut crate::task::NoProgress).unwrap();
    AFTER_TAR.set(None);
    let (restored, reset, started) = said.borrow_mut().take().unwrap();
    assert_eq!(restored.unwrap_err().code, ErrorCode::Busy);
    assert_eq!(reset.unwrap_err().code, ErrorCode::Busy);
    started.unwrap();
    assert_eq!(s.get(SAVE), b"world of today");
}

/// A backup folder where no lock file can be made (a share without locks, files of another user) gets its backup, as
/// before there were locks.
#[test]
fn a_backup_folder_without_locks_still_gets_the_backup() {
    let s = Server::new();
    std::fs::create_dir_all(s.backups()).unwrap();
    std::fs::write(crate::saves::server_store_dir(&s.backups(), "local"), b"a file where the locks go").unwrap();
    let name = s.backup();
    let made = std::fs::File::open(s.backups().join(name)).unwrap();
    // (the world is noise, which gzip does not make smaller)
    assert!(made.metadata().unwrap().len() > noise(1).len() as u64);
}
