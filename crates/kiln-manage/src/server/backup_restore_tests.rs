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
            Err(fault_error(FAIL_PLACING_KIND.get(), "moving"))
        }
        false => Ok(()),
    }
}

pub(super) fn before_copy_file(to: &Path) -> Result<()> {
    let hit = FAIL_COPY_FILE.with_borrow(|end| end.as_ref().is_some_and(|end| to.ends_with(end)));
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
                } else {
                    std::fs::read(&p).unwrap()
                };
                out.insert(p.strip_prefix(root).unwrap().to_path_buf(), what);
            }
        }
        let mut out = BTreeMap::new();
        walk(&self.dir, &self.dir, &mut out);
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
