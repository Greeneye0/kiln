//! "Remove old runtimes" on the launcher's Runtime page: what is in Kiln's own runtime folders, `<data>/runtime/` and
//! `<data>/runtime/replaced/`, which of it has to stay and why ([`plan`]), and removing what the player ticked
//! ([`remove`]). Nothing here runs by itself.
//!
//! What has to stay is what the automatic cleaning (`runtime_fetch::clean`) keeps too: the runtime that belongs to this
//! launcher, every version a game, a server or the launcher's copy of a rented server has ([`users`]), and one an install
//! uses now. The newest two for each side are kept only from the automatic cleaning: here the player decides, so they are
//! offered and not ticked.
//!
//! What a game or a server has cannot always be read. Then it is named, and no runtime that could be its is offered.
//!
//! Only plain files directly in the two folders count, and only Kiln runtimes by their own manifest. No link is followed,
//! and a folder that is one counts as empty. [`remove`] looks at all of it again before each file.

use crate::bundle;
use crate::game::{GameKind, InstallRecord};
use crate::manifest::RunSide;
use crate::paths::DataDirs;
use crate::runtime_notes::{self as notes, ASIDE, Ledger};
use crate::server::instance::{ServerInstance, validate_name};
use crate::Result;
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};

/// A game or server, by the name the player knows it by.
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct User {
    pub name: String,
    /// Its folder, or the launcher's file about it when that is what cannot be read.
    pub path: PathBuf,
}

/// A server and the folder its Kiln is in: its own, or the launcher's copy of a rented one.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Server {
    pub name: String,
    pub dir: PathBuf,
}

/// Who has which runtime ([`users`]).
#[derive(Debug, Clone, Default)]
pub struct Users {
    by_version: BTreeMap<String, Vec<User>>,
    /// What these have cannot be read, with the side they are when that is known.
    unread: Vec<(User, Option<RunSide>)>,
}

impl Users {
    /// Every version somebody has, or `None` when one of them cannot be read.
    pub fn versions(&self) -> Option<BTreeSet<String>> {
        self.unread.is_empty().then(|| self.by_version.keys().cloned().collect())
    }

    fn has(&mut self, version: String, user: &User) {
        let by = self.by_version.entry(version).or_default();
        if !by.iter().any(|u| same_folder(&u.path, &user.path)) {
            by.push(user.clone());
        }
    }

    fn look(&mut self, dir: &Path, user: &User, side: RunSide) {
        match crate::install::read_receipt(dir) {
            Ok(Some(r)) => self.has(r.runtime.version, user),
            Ok(None) => {}
            Err(_) => self.unread.push((user.clone(), Some(side))),
        }
    }

    /// The server records and kilnctl instances that cannot be read: whoever lists the servers leaves them out
    /// ([`crate::data_folder::known_servers`]), so their runtime is unknown here.
    pub fn add_unread_servers(&mut self, dirs: &DataDirs) {
        self.add_unread_records(dirs);
        #[cfg(feature = "server")]
        for n in crate::server::instance::names() {
            if crate::server::instance::load(&n).is_err() {
                let path = crate::server::instance::instance_file(&n);
                self.unread.push((User { name: n, path }, Some(RunSide::Server)));
            }
        }
    }

    fn add_unread_records(&mut self, dirs: &DataDirs) {
        let dir = dirs.root.join("servers");
        let files = match files_in(&dir) {
            Some(files) => files,
            None => return self.unread.push((User { name: "servers".into(), path: dir }, Some(RunSide::Server))),
        };
        for p in files.into_iter().filter(|p| p.extension().is_some_and(|x| x == "json")) {
            let Some(stem) = p.file_stem().and_then(|s| s.to_str()).filter(|s| validate_name(s).is_ok()) else { continue };
            match crate::util::read_json::<ServerInstance>(&p) {
                Ok(None) => {}
                Ok(Some(s)) if validate_name(&s.id).is_ok() => {}
                _ => {
                    // a record of a newer launcher is still JSON with the server's name in it
                    let name = loose(&p).and_then(|v| Some(v["name"].as_str()?.to_string()));
                    self.unread.push((User { name: name.unwrap_or_else(|| stem.to_string()), path: p.clone() }, Some(RunSide::Server)));
                }
            }
        }
    }

    /// Two games in folders of one name are told apart by the whole path. By name then: a folder has no order of its own.
    fn name_apart(&mut self) {
        let mut folders: BTreeMap<String, Vec<PathBuf>> = BTreeMap::new();
        for u in self.by_version.values().flatten().chain(self.unread.iter().map(|(u, _)| u)) {
            let f = folders.entry(u.name.clone()).or_default();
            if !f.iter().any(|p| same_folder(p, &u.path)) {
                f.push(u.path.clone());
            }
        }
        for u in self.by_version.values_mut().flatten().chain(self.unread.iter_mut().map(|(u, _)| u)) {
            if folders[&u.name].len() > 1 {
                u.name = u.path.display().to_string();
            }
        }
        self.by_version.values_mut().for_each(|by| by.sort());
        self.unread.sort_by(|(a, _), (b, _)| a.cmp(b));
    }
}

fn same_folder(a: &Path, b: &Path) -> bool {
    crate::steam::same_path(a, b) || crate::steam::same_path(&crate::steam::canon(a), &crate::steam::canon(b))
}

fn loose(p: &Path) -> Option<serde_json::Value> {
    crate::util::read_json(p).ok().flatten()
}

/// The paths in a folder; none when it is not there, `None` when it cannot be read.
fn files_in(dir: &Path) -> Option<Vec<PathBuf>> {
    match std::fs::read_dir(dir) {
        Ok(rd) => rd.map(|e| e.map(|e| e.path())).collect::<std::io::Result<_>>().ok(),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Some(Vec::new()),
        Err(_) => None,
    }
}

/// The server records and kilnctl instances that cannot be read ([`Users::add_unread_servers`]). While there is one, the
/// automatic cleaning removes nothing (`kiln_runtime_fetch::runtime_fetch::unread_server`).
pub fn unread_servers(dirs: &DataDirs) -> Vec<User> {
    let mut users = Users::default();
    users.add_unread_servers(dirs);
    users.unread.into_iter().map(|(u, _)| u).collect()
}

/// The runtime every game the launcher knows has (also one whose folder is not there now, by the copy of its receipt in
/// the launcher's record), and every server in `servers`.
pub fn users(dirs: &DataDirs, servers: &[Server]) -> Users {
    let mut out = Users::default();
    let installs = dirs.installs();
    let records = files_in(&installs).unwrap_or_else(|| {
        out.unread.push((User { name: "installs".into(), path: installs.clone() }, None));
        Vec::new()
    });
    let user_at = |dir: &Path| {
        let name = servers.iter().find(|s| same_folder(&s.dir, dir)).map(|s| s.name.clone());
        let folder = || dir.file_name().map(|n| n.to_string_lossy().into_owned());
        User { name: name.or_else(folder).unwrap_or_else(|| dir.display().to_string()), path: dir.to_path_buf() }
    };
    for p in records.iter().filter(|p| crate::library::classify_install_json(p) == Some(crate::library::InstallJsonKind::Record)) {
        let Ok(Some(r)) = crate::util::read_json::<InstallRecord>(p) else {
            // a record of a newer launcher is still JSON with the game's folder in it
            let dir = loose(p).and_then(|v| Some(PathBuf::from(v["install"]["path"].as_str()?)));
            out.unread.push((user_at(dir.as_deref().unwrap_or(p)), None));
            continue;
        };
        let dir = r.install.path;
        let side = match r.install.kind {
            GameKind::Server => RunSide::Server,
            GameKind::Client => RunSide::Client,
        };
        let user = user_at(&dir);
        if let Some(v) = r.receipt.as_ref().and_then(|c| c["runtime"]["version"].as_str()) {
            out.has(v.to_string(), &user);
        }
        if dir.is_dir() {
            out.look(&dir, &user, side);
        }
    }
    for s in servers {
        let user = User { name: s.name.clone(), path: s.dir.clone() };
        if !s.dir.is_dir() {
            out.unread.push((user, Some(RunSide::Server)));
        } else if !out.unread.iter().any(|(u, _)| same_folder(&u.path, &s.dir)) {
            out.look(&s.dir, &user, RunSide::Server);
        }
    }
    out
}

/// What has to stay.
#[derive(Debug, Clone, Default)]
pub struct Keep {
    /// The runtime that belongs to this launcher.
    pub paired: Option<String>,
    /// The versions installs are using now.
    pub installing: Vec<String>,
    pub users: Users,
}

/// Why a runtime stays.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", tag = "why")]
pub enum Reason {
    Launcher,
    Used { by: Vec<User> },
    Installing,
    /// What these have cannot be read, and it could be this one.
    Unknown { by: Vec<User> },
}

/// A runtime in one of the two folders.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OldRuntime {
    /// Its path below `<data>/runtime/`, with `/`.
    pub file: String,
    /// Which file it was when it was listed: another one under its name is not it.
    pub stamp: String,
    pub version: String,
    /// When it was built (else the file's own time), RFC 3339.
    pub created: Option<String>,
    pub size: u64,
    /// In `replaced/`: another file took its place, and Kiln does not read it any more.
    pub set_aside: bool,
    /// Ticked as the dialog opens: it can be removed, and it is none of the newest two for a side.
    pub ticked: bool,
    /// Why it stays; `None`: the player can remove it.
    pub kept: Option<Reason>,
}

/// The file the player ticked, as it was listed ([`OldRuntime`]).
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Pick {
    pub file: String,
    pub stamp: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RemovedFile {
    pub file: String,
    pub version: String,
    pub size: u64,
}

/// A ticked file that was not removed, or not by this.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Stayed {
    pub file: String,
    #[serde(flatten)]
    pub why: Stay,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase", tag = "stayed")]
pub enum Stay {
    /// It was not there any more.
    Gone,
    /// It is not the file that was listed.
    Changed,
    /// It has to stay now.
    Kept { kept: Reason },
    /// The system did not let Kiln remove it; what it said.
    Failed { message: String },
}

/// What [`remove`] did.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Cleaned {
    pub removed: Vec<RemovedFile>,
    pub stayed: Vec<Stayed>,
    /// The bytes of the files that are gone.
    pub freed: u64,
}

/// The newest two versions for each side, of runtimes listed newest first: a second file of one version (a copy under
/// another name, the version in other capitals) is that version, not the next one.
#[doc(hidden)]
pub fn newest_two<'a>(list: impl Iterator<Item = (&'a str, &'a [RunSide])> + Clone) -> BTreeSet<&'a str> {
    let mut out = BTreeSet::new();
    for side in [RunSide::Client, RunSide::Server] {
        let mut two: Vec<&str> = Vec::new();
        for (v, _) in list.clone().filter(|(_, sides)| sides.contains(&side)) {
            let known = two.iter().any(|x| same(x, v));
            if !known && two.len() == 2 {
                continue;
            }
            if !known {
                two.push(v);
            }
            out.insert(v);
        }
    }
    out
}

struct Found {
    file: String,
    stamp: String,
    version: String,
    created: Option<String>,
    size: u64,
    set_aside: bool,
    sides: Vec<RunSide>,
}

/// The plain file at `p` as it is now, and its size.
fn stamp(p: &Path) -> Option<(String, u64)> {
    let m = std::fs::symlink_metadata(p).ok().filter(|m| m.is_file() && !crate::hash::is_reparse_point(m))?;
    Some((format!("{}-{}", m.len(), notes::modified(p).unwrap_or(0)), m.len()))
}

/// Every runtime in the two folders, newest first.
fn found(dirs: &DataDirs) -> Vec<Found> {
    let runtime = dirs.runtime();
    let mut out = Vec::new();
    for set_aside in [false, true] {
        let dir = if set_aside { runtime.join(ASIDE) } else { runtime.clone() };
        if !notes::plain_folder(&dir).unwrap_or(false) {
            break;
        }
        for path in files_in(&dir).unwrap_or_default() {
            let Some(name) = path.file_name().and_then(|n| n.to_str()).filter(|_| path.extension().is_some_and(|x| x == "zip")) else { continue };
            let Some((stamp, size)) = stamp(&path) else { continue };
            let Ok(m) = bundle::read(&path) else { continue };
            let built = || Some(crate::util::rfc3339(i64::try_from(notes::modified(&path)? / 1_000_000_000).ok()?));
            out.push(Found {
                file: if set_aside { format!("{ASIDE}/{name}") } else { name.to_string() },
                stamp,
                sides: bundle::sides(&m),
                created: m.created.clone().or_else(built),
                version: m.version,
                size,
                set_aside,
            });
        }
    }
    out.sort_by(|a, b| bundle::compare_versions(&b.version, &a.version).then_with(|| b.created.cmp(&a.created)).then_with(|| a.file.cmp(&b.file)));
    out
}

/// Without regard to case: a version is a file name too, and Windows has one file for both.
fn same(a: &str, b: &str) -> bool {
    a.eq_ignore_ascii_case(b)
}

fn reason(f: &Found, keep: &Keep, in_place: &BTreeSet<&str>) -> Option<Reason> {
    let v = f.version.as_str();
    // nothing reads a file that was set aside: the one that took its place is the version's. Without that one it is the
    // only one there is.
    if f.set_aside && in_place.iter().any(|x| same(x, v)) {
        return None;
    }
    if !f.set_aside && keep.paired.as_deref().is_some_and(|p| same(p, v)) {
        return Some(Reason::Launcher);
    }
    let mut by: Vec<User> = keep.users.by_version.iter().filter(|(x, _)| same(x, v)).flat_map(|(_, u)| u.iter().cloned()).collect();
    if !by.is_empty() {
        by.sort();
        by.dedup();
        return Some(Reason::Used { by });
    }
    if keep.installing.iter().any(|x| same(x, v)) {
        return Some(Reason::Installing);
    }
    let by: Vec<User> = keep.users.unread.iter().filter(|(_, side)| side.is_none_or(|s| f.sides.contains(&s))).map(|(u, _)| u.clone()).collect();
    (!by.is_empty()).then_some(Reason::Unknown { by })
}

/// Every runtime in the two folders, newest first, with why it stays or that it can be removed.
pub fn plan(dirs: &DataDirs, keep: &Keep) -> Vec<OldRuntime> {
    let mut keep = keep.clone();
    keep.users.name_apart();
    let found = found(dirs);
    let in_place = || found.iter().filter(|f| !f.set_aside);
    let newest = newest_two(in_place().map(|f| (f.version.as_str(), f.sides.as_slice())));
    let there: BTreeSet<&str> = in_place().map(|f| f.version.as_str()).collect();
    found.iter().map(|f| {
        let kept = reason(f, &keep, &there);
        OldRuntime {
            file: f.file.clone(),
            stamp: f.stamp.clone(),
            version: f.version.clone(),
            created: f.created.clone(),
            size: f.size,
            set_aside: f.set_aside,
            ticked: kept.is_none() && (f.set_aside || !newest.contains(f.version.as_str())),
            kept,
        }
    }).collect()
}

/// Removes what the player ticked, as far as it may still go: `keep` is asked again before each file, and the file must be
/// the one that was listed. One that cannot be removed does not stop the others.
pub fn remove(dirs: &DataDirs, picks: &[Pick], keep: &dyn Fn() -> Keep) -> Result<Cleaned> {
    remove_with(dirs, picks, keep, &|p| std::fs::remove_file(p))
}

fn remove_with(dirs: &DataDirs, picks: &[Pick], keep: &dyn Fn() -> Keep, rm: &dyn Fn(&Path) -> std::io::Result<()>) -> Result<Cleaned> {
    // a download that ends now puts its file in place and writes its note first. A lock that cannot be had (its folder is
    // in the way, cannot be written) is no reason to stay: no download runs then, it works in that folder, and a note
    // that is not struck out names a file that is not there, which the next automatic cleaning drops
    let _notes = Ledger::lock_if_any(dirs).ok().flatten();
    let mut out = Cleaned::default();
    let mut seen = BTreeSet::new();
    for pick in picks.iter().filter(|p| seen.insert(p.file.as_str())) {
        match remove_one(dirs, pick, keep, rm) {
            Ok(gone) => {
                out.freed += gone.size;
                out.removed.push(gone);
            }
            Err(why) => out.stayed.push(Stayed { file: pick.file.clone(), why }),
        }
    }
    let mut ledger = Ledger::read(dirs);
    let before = ledger.files.len();
    ledger.files.retain(|e| !out.removed.iter().any(|g| g.file == bundle::file_name(&e.version)));
    if ledger.files.len() != before {
        // a note that cannot be struck out names a file that is not there: the next automatic cleaning drops it
        let _ = ledger.write(dirs);
    }
    if out.removed.iter().any(|g| g.file.starts_with(ASIDE)) {
        // only when it is empty now
        let _ = std::fs::remove_dir(dirs.runtime().join(ASIDE));
    }
    Ok(out)
}

fn remove_one(dirs: &DataDirs, pick: &Pick, keep: &dyn Fn() -> Keep, rm: &dyn Fn(&Path) -> std::io::Result<()>) -> std::result::Result<RemovedFile, Stay> {
    // only a name that is in the list is ever used as a path
    let Some(now) = plan(dirs, &keep()).into_iter().find(|f| f.file == pick.file) else { return Err(not_listed(dirs, &pick.file)) };
    if now.stamp != pick.stamp {
        return Err(Stay::Changed);
    }
    if let Some(kept) = now.kept {
        return Err(Stay::Kept { kept });
    }
    match rm(&path_of(dirs, &now.file)) {
        Ok(()) => Ok(RemovedFile { file: now.file, version: now.version, size: now.size }),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Err(Stay::Gone),
        Err(e) => Err(Stay::Failed { message: e.to_string() }),
    }
}

fn path_of(dirs: &DataDirs, file: &str) -> PathBuf {
    file.split('/').fold(dirs.runtime(), |p, part| p.join(part))
}

/// Why a ticked file is not in the list any more. A file nobody can open now (an antivirus has it) has no readable
/// manifest either.
fn not_listed(dirs: &DataDirs, file: &str) -> Stay {
    let name = file.strip_prefix(ASIDE).and_then(|f| f.strip_prefix('/')).unwrap_or(file);
    if name.contains('/') || bundle::safe_rel_path(name).is_err() {
        return Stay::Changed;
    }
    let path = path_of(dirs, file);
    match std::fs::symlink_metadata(&path) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Stay::Gone,
        Err(e) => Stay::Failed { message: e.to_string() },
        Ok(_) if stamp(&path).is_none() => Stay::Changed,
        Ok(_) => match std::fs::File::open(&path) {
            Err(e) => Stay::Failed { message: e.to_string() },
            Ok(_) => Stay::Changed,
        },
    }
}

#[cfg(all(test, feature = "zip"))]
mod tests {
    use super::*;

    struct Lab {
        root: PathBuf,
        dirs: DataDirs,
    }

    impl Drop for Lab {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.root);
        }
    }

    impl Lab {
        fn new(tag: &str) -> Lab {
            let root = std::env::temp_dir().join(format!("kiln-cleanup-{tag}-{}", crate::hash::hex(&crate::util::random_bytes::<6>().unwrap())));
            let dirs = DataDirs::at(root.join("data"));
            std::fs::create_dir_all(dirs.runtime()).unwrap();
            Lab { root, dirs }
        }

        /// A runtime of 0.2.0-dev.90.`n`, the newer the larger `n`, for these sides; where it was made.
        fn make(&self, n: i64, sides: &str) -> PathBuf {
            let stage = self.root.join(format!("stage-{n}"));
            std::fs::create_dir_all(stage.join("core")).unwrap();
            std::fs::write(stage.join("core/dinput8.dll"), vec![n as u8; 500]).unwrap();
            std::fs::write(stage.join(bundle::MANIFEST), format!(r#"{{ "format": 1, "kiln": "0.2.0-dev.90.{n}", "abi": 1, "components": {{ "core": {{ "sides": {sides} }} }} }}"#)).unwrap();
            let o = bundle::CreateOptions { source_date_epoch: 1_790_000_000 + n * 86_400, git: "abcdef0".into() };
            bundle::create(&stage, &self.root.join("made"), &o).unwrap()
        }

        fn add_for(&self, n: i64, sides: &str) -> String {
            bundle::import(&self.dirs, &self.make(n, sides)).unwrap().version
        }

        fn add(&self, n: i64) -> String {
            self.add_for(n, r#"["client", "server"]"#)
        }

        /// The same in `replaced/`, as a download names what it sets aside.
        fn set_aside(&self, n: i64) -> String {
            let zip = self.make(n, r#"["client", "server"]"#);
            let aside = self.dirs.runtime().join(ASIDE);
            std::fs::create_dir_all(&aside).unwrap();
            let name = format!("{}-20261220T120000Z.zip", zip.file_stem().unwrap().to_str().unwrap());
            std::fs::copy(&zip, aside.join(&name)).unwrap();
            format!("{ASIDE}/{name}")
        }

        fn folder(&self, name: &str, version: Option<&str>) -> PathBuf {
            let dir = self.root.join(name);
            std::fs::create_dir_all(dir.join("kiln")).unwrap();
            if let Some(v) = version {
                std::fs::write(dir.join("kiln/.install.json"), serde_json::json!({ "format": 1, "installId": "x", "installed": "2026-12-20T00:00:00Z",
                    "runtime": { "version": v, "components": ["core"] }, "side": "client", "files": [], "replaced": [] }).to_string()).unwrap();
            }
            dir
        }

        fn game(&self, id: &str, dir: &Path, copy: Option<&str>) {
            std::fs::create_dir_all(self.dirs.installs()).unwrap();
            std::fs::write(self.dirs.installs().join(format!("{id}.json")), serde_json::json!({ "format": 1,
                "receipt": copy.map(|v| serde_json::json!({ "runtime": { "version": v } })), "install": { "id": id, "kind": "client", "path": dir,
                "exe": "enshrouded.exe", "appId": 1203620, "library": null, "platform": "windows", "prefix": null, "buildId": null,
                "exeSha256": null, "steamFlavor": null, "pathMode": "copy", "source": "manual" } }).to_string()).unwrap();
        }

        fn file(&self, f: &str) -> PathBuf {
            path_of(&self.dirs, f)
        }

        fn note(&self, versions: &[&String]) {
            let files: Vec<_> = versions.iter().map(|v| {
                let zip = self.file(&bundle::file_name(v));
                serde_json::json!({ "version": v, "sha256": crate::util::sha256(&zip).unwrap(), "size": notes::file_len(&zip), "fetched": "2026-12-01T00:00:00Z", "modified": notes::modified(&zip) })
            }).collect();
            std::fs::write(self.file("fetched.json"), serde_json::json!({ "format": 1, "files": files }).to_string()).unwrap();
        }

        fn noted(&self) -> Vec<String> {
            Ledger::read(&self.dirs).files.into_iter().map(|e| e.version).collect()
        }
    }

    fn server(name: &str, dir: PathBuf) -> Server {
        Server { name: name.into(), dir }
    }

    fn picks(list: &[OldRuntime], files: &[&str]) -> Vec<Pick> {
        files.iter().map(|f| list.iter().find(|o| o.file == *f).map(|o| Pick { file: o.file.clone(), stamp: o.stamp.clone() }).unwrap()).collect()
    }

    /// "x" ticked, "-" offered, else why it stays.
    fn say(list: &[OldRuntime]) -> Vec<(String, String)> {
        let names = |by: &[User]| by.iter().map(|u| u.name.as_str()).collect::<Vec<_>>().join(", ");
        list.iter().map(|o| {
            let n = o.version.split('+').next().unwrap().trim_start_matches("0.2.0-dev.90.").to_string();
            (if o.set_aside { format!("{n} aside") } else { n }, match &o.kept {
                None if o.ticked => "x".into(),
                None => "-".into(),
                Some(Reason::Launcher) => "launcher".into(),
                Some(Reason::Installing) => "installing".into(),
                Some(Reason::Used { by }) => format!("used by {}", names(by)),
                Some(Reason::Unknown { by }) => format!("unknown: {}", names(by)),
            })
        }).collect()
    }

    fn said(want: &[(&str, &str)]) -> Vec<(String, String)> {
        want.iter().map(|(a, b)| (a.to_string(), b.to_string())).collect()
    }

    #[test]
    fn each_runtime_stays_for_a_reason_or_is_offered_and_only_the_newest_are_not_ticked() {
        let lab = Lab::new("plan");
        assert!(plan(&lab.dirs, &Keep::default()).is_empty());
        let v: Vec<String> = (1..=8).map(|n| lab.add(n)).collect();
        lab.set_aside(8);
        lab.set_aside(1);
        let only_there = bundle::read(&lab.file(&lab.set_aside(9))).unwrap().version;
        lab.game("g-1", &lab.folder("Enshrouded", Some(&v[4])), None);
        // a drive that is not there: the launcher's copy of the receipt. And the game folder a server is in: one name
        lab.game("g-2", &lab.root.join("unplugged"), Some(&v[3]));
        let dir = lab.folder("EnshroudedServer", Some(&v[2]));
        lab.game("g-3", &dir, Some(&v[2]));
        let servers = [server("My server", dir), server("Rented", lab.folder("rented/mirror", Some(&only_there)))];
        let keep = Keep { paired: Some(v[7].clone()), installing: vec![v[1].clone()], users: users(&lab.dirs, &servers) };
        let list = plan(&lab.dirs, &keep);
        assert_eq!(say(&list), said(&[
            ("9 aside", "used by Rented"), // the only one there is of it
            ("8", "launcher"), ("8 aside", "x"), ("7", "-"), ("6", "x"), ("5", "used by Enshrouded"), ("4", "used by unplugged"),
            ("3", "used by My server"), ("2", "installing"), ("1", "x"), ("1 aside", "x"),
        ]));
        for o in &list {
            assert_eq!((o.size, o.file.starts_with("replaced/")), (std::fs::metadata(lab.file(&o.file)).unwrap().len(), o.set_aside));
            assert!(o.created.as_ref().is_some_and(|c| c.starts_with("2026-")), "{o:?}");
        }
        // no launcher's own: the newest two are offered, not ticked
        assert_eq!(say(&plan(&lab.dirs, &Keep::default()))[..4], said(&[("9 aside", "x"), ("8", "-"), ("8 aside", "x"), ("7", "-")]));
        // the automatic cleaning knows the same versions
        let mut known: Vec<_> = keep.users.versions().unwrap().into_iter().collect();
        known.sort();
        assert_eq!(known, [v[2].clone(), v[3].clone(), v[4].clone(), only_there]);
        // a version is a file name too, and Windows has one file for both cases
        lab.game("g-4", &lab.folder("Shouty", Some(&v[5].to_uppercase())), None);
        let keep = Keep { paired: Some(v[7].to_uppercase()), installing: vec![v[1].to_uppercase()], users: users(&lab.dirs, &servers) };
        let mut want = say(&list);
        assert_eq!(want[4], ("6".to_string(), "x".to_string()));
        want[4].1 = "used by Shouty".into();
        assert_eq!(say(&plan(&lab.dirs, &keep)), want);
    }

    #[test]
    fn the_newest_two_count_for_each_side() {
        let lab = Lab::new("sides");
        for (n, sides) in [(1, r#"["server"]"#), (2, r#"["server"]"#), (3, r#"["server"]"#), (4, r#"["client"]"#), (5, r#"["client"]"#), (6, r#"["client"]"#)] {
            lab.add_for(n, sides);
        }
        assert_eq!(say(&plan(&lab.dirs, &Keep::default())), said(&[("6", "-"), ("5", "-"), ("4", "x"), ("3", "-"), ("2", "-"), ("1", "x")]));
    }

    #[test]
    fn the_newest_two_are_two_versions_not_two_files() {
        let lab = Lab::new("copies");
        let v: Vec<String> = (1..=3).map(|n| lab.add(n)).collect();
        // a second file of the newest version, under another name
        std::fs::copy(lab.file(&bundle::file_name(&v[2])), lab.file("my copy.zip")).unwrap();
        assert_eq!(say(&plan(&lab.dirs, &Keep::default())), said(&[("3", "-"), ("3", "-"), ("2", "-"), ("1", "x")]));
        // the automatic cleaning asks the same, also when a version is written in other capitals
        let up = v[1].to_uppercase();
        let client: &[RunSide] = &[RunSide::Client];
        let list: Vec<(&str, &[RunSide])> = [v[2].as_str(), v[2].as_str(), up.as_str(), v[1].as_str(), v[0].as_str()].into_iter().map(|v| (v, client)).collect();
        assert_eq!(newest_two(list.iter().copied()), BTreeSet::from([v[2].as_str(), up.as_str(), v[1].as_str()]));
    }

    #[test]
    fn a_download_folder_that_is_in_the_way_does_not_stop_a_removal() {
        let lab = Lab::new("in-the-way");
        let f = bundle::file_name(&lab.add(1));
        lab.add(2);
        lab.add(3);
        // no download can run then: it works in that folder
        std::fs::write(lab.dirs.runtime().join(notes::WORK), b"not a folder").unwrap();
        let out = remove(&lab.dirs, &picks(&plan(&lab.dirs, &Keep::default()), &[&f]), &Keep::default).unwrap();
        assert_eq!((out.removed.len(), out.stayed.len()), (1, 0), "{out:?}");
        assert!(!lab.file(&f).exists());
    }

    /// A zip copied from a read-only place (a disc, a file set read-only by hand) keeps that: the player asked for it to go.
    #[test]
    fn a_read_only_runtime_goes_too() {
        let lab = Lab::new("read-only");
        let f = bundle::file_name(&lab.add(1));
        lab.add(2);
        lab.add(3);
        let mut perms = std::fs::metadata(lab.file(&f)).unwrap().permissions();
        perms.set_readonly(true);
        std::fs::set_permissions(lab.file(&f), perms).unwrap();
        let out = remove(&lab.dirs, &picks(&plan(&lab.dirs, &Keep::default()), &[&f]), &Keep::default).unwrap();
        assert_eq!((out.removed.len(), out.stayed.len()), (1, 0), "{out:?}");
        assert!(!lab.file(&f).exists());
    }

    /// Every file below `dir` with its bytes.
    fn tree(dir: &Path) -> Vec<(PathBuf, Vec<u8>)> {
        let mut out = Vec::new();
        for e in std::fs::read_dir(dir).unwrap().map(Result::unwrap) {
            if e.file_type().unwrap().is_dir() { out.extend(tree(&e.path())) } else { out.push((e.path(), std::fs::read(e.path()).unwrap())) }
        }
        out.sort();
        out
    }

    /// An install that stopped halfway (the launcher closed, or its undo could not put every file back) leaves its mark,
    /// `kiln/.install.changing`, and the receipt as it was: Repair installs that receipt's version again, so that one
    /// stays. A removal never writes a game or server folder: the mark, the receipt and the half of the other version
    /// are as they were, and the refusal of a start with Kiln goes on until an install goes through.
    #[test]
    fn a_half_installed_folder_keeps_the_runtime_its_repair_needs_and_its_mark() {
        let lab = Lab::new("half");
        let v: Vec<String> = (1..=5).map(|n| lab.add(n)).collect();
        let half = |name: &str, had: &str| {
            let dir = lab.folder(name, Some(had));
            let receipt = crate::util::sha256(&dir.join("kiln/.install.json")).unwrap();
            std::fs::write(dir.join("kiln/.install.changing"), serde_json::json!({ "receipt": receipt }).to_string()).unwrap();
            // a file of the version the install was putting in (3)
            std::fs::create_dir_all(dir.join("kiln/core")).unwrap();
            std::fs::write(dir.join("kiln/core/kiln-core.dll"), b"half of 0.2.0-dev.90.3").unwrap();
            dir
        };
        let game = half("Enshrouded", &v[1]);
        lab.game("g-1", &game, Some(&v[1]));
        let servers = [server("My server", half("EnshroudedServer", &v[0]))];
        let before = [tree(&game), tree(&servers[0].dir)];
        let keep = || Keep { paired: Some(v[4].clone()), installing: Vec::new(), users: users(&lab.dirs, &servers) };
        let list = plan(&lab.dirs, &keep());
        // the version the stopped install was putting in is an old runtime like any other: no Repair asks for it
        assert_eq!(say(&list), said(&[("5", "launcher"), ("4", "-"), ("3", "x"), ("2", "used by Enshrouded"), ("1", "used by My server")]));
        let all: Vec<&str> = list.iter().map(|o| o.file.as_str()).collect();
        let out = remove(&lab.dirs, &picks(&list, &all), &keep).unwrap();
        assert_eq!(out.removed.iter().map(|g| g.file.as_str()).collect::<Vec<_>>(), [bundle::file_name(&v[3]), bundle::file_name(&v[2])]);
        assert!(lab.file(&bundle::file_name(&v[1])).is_file() && lab.file(&bundle::file_name(&v[0])).is_file());
        assert_eq!([tree(&game), tree(&servers[0].dir)], before);
        // its receipt cannot be read now (damaged while it was changed): nothing of that side is offered, and the version
        // the launcher's copy of the receipt names is still said
        std::fs::write(game.join("kiln/.install.json"), "{").unwrap();
        lab.add(3);
        assert_eq!(say(&plan(&lab.dirs, &keep())), said(&[("5", "launcher"), ("3", "unknown: Enshrouded"), ("2", "used by Enshrouded"), ("1", "used by My server")]));
    }

    #[test]
    fn who_cannot_be_read_is_named_and_nothing_that_could_be_theirs_is_offered() {
        let lab = Lab::new("unread");
        lab.add_for(1, r#"["client"]"#);
        lab.add_for(2, r#"["server"]"#);
        let both = lab.add(3);
        let damaged = lab.folder("srv", None);
        std::fs::write(damaged.join("kiln/.install.json"), "{").unwrap();
        let keep = |servers: &[Server]| Keep { users: users(&lab.dirs, servers), ..Default::default() };
        let servers = [server("Damaged", damaged.clone()), server("Not there", lab.root.join("gone"))];
        let one = keep(&servers);
        assert_eq!(say(&plan(&lab.dirs, &one)), said(&[("3", "unknown: Damaged, Not there"), ("2", "unknown: Damaged, Not there"), ("1", "-")]));
        assert_eq!(one.users.versions(), None);
        // what is known for sure is still said
        lab.game("g-1", &lab.folder("Enshrouded", Some(&both)), None);
        assert_eq!(say(&plan(&lab.dirs, &keep(&servers)))[0].1, "used by Enshrouded");
        // a game whose record cannot be read may be any side's; a newer launcher's record still names it
        std::fs::write(lab.dirs.installs().join("g-2.json"), r#"{ "format": 9, "install": { "path": "/games/Other Game" } }"#).unwrap();
        std::fs::write(lab.dirs.installs().join("g-3.json"), "{").unwrap();
        assert_eq!(say(&plan(&lab.dirs, &keep(&[])))[1..], said(&[("2", "unknown: Other Game, g-3.json"), ("1", "unknown: Other Game, g-3.json")])[..]);
        // and neither is a server's whose record cannot be read
        let records = lab.dirs.root.join("servers");
        std::fs::create_dir_all(records.join("rented")).unwrap();
        std::fs::write(records.join("one.json"), "{").unwrap();
        std::fs::write(records.join("two.json"), r#"{ "id": "two", "name": "Second", "kind": "of-a-newer-launcher" }"#).unwrap();
        std::fs::write(records.join("Not A Record.json"), "{").unwrap();
        let mut u = Users::default();
        u.add_unread_records(&lab.dirs);
        let mut names: Vec<_> = u.unread.iter().map(|(u, side)| (u.name.as_str(), *side)).collect();
        names.sort_by_key(|(n, _)| *n);
        assert_eq!(names, [("Second", Some(RunSide::Server)), ("one", Some(RunSide::Server))]);
    }

    #[test]
    fn games_in_folders_of_one_name_are_told_apart_by_their_path() {
        let lab = Lab::new("names");
        let v = lab.add(1);
        let (a, b) = (lab.folder("a/Enshrouded", Some(&v)), lab.folder("b/Enshrouded", Some(&v)));
        lab.game("g-1", &a, Some(&v));
        lab.game("g-2", &b, None);
        let users = users(&lab.dirs, &[]);
        let Some(Reason::Used { by }) = plan(&lab.dirs, &Keep { users, ..Default::default() }).remove(0).kept else { panic!() };
        let names: Vec<_> = by.into_iter().map(|u| u.name).collect();
        assert_eq!(names, [a.display().to_string(), b.display().to_string()]);
    }

    #[test]
    fn only_plain_kiln_runtimes_directly_in_the_two_folders_are_listed() {
        let lab = Lab::new("plain");
        let zip = lab.make(1, r#"["client"]"#);
        let runtime = lab.dirs.runtime();
        std::fs::write(runtime.join("notes.txt"), b"mine").unwrap();
        std::fs::write(runtime.join("kiln-runtime-9.9.9.zip"), b"not a runtime").unwrap();
        std::fs::copy(&zip, runtime.join("runtime.zip.tmp")).unwrap();
        for below in [".download/0123456789abcdef", "other", "kiln-runtime-folder.zip", "replaced/below"] {
            std::fs::create_dir_all(runtime.join(below)).unwrap();
            std::fs::copy(&zip, runtime.join(below).join("kiln-runtime-x.zip")).unwrap();
        }
        assert!(plan(&lab.dirs, &Keep::default()).is_empty());
        // whatever is asked for, a file that is not listed is never touched
        std::fs::copy(&zip, lab.dirs.root.join("outside.zip")).unwrap();
        let asked = ["notes.txt", "kiln-runtime-9.9.9.zip", "other/kiln-runtime-x.zip", "../outside.zip", "replaced/../../outside.zip", "replaced/below/kiln-runtime-x.zip", "..", ""];
        let asked: Vec<Pick> = asked.iter().map(|f| Pick { file: f.to_string(), stamp: String::new() }).collect();
        let out = remove(&lab.dirs, &asked, &Keep::default).unwrap();
        assert!(out.removed.is_empty() && out.freed == 0 && out.stayed.iter().all(|s| s.why == Stay::Changed), "{out:?}");
        assert!(runtime.join("notes.txt").is_file() && runtime.join("other/kiln-runtime-x.zip").is_file() && lab.dirs.root.join("outside.zip").is_file());
        assert!(runtime.join("replaced/below/kiln-runtime-x.zip").is_file());
        // a file under another name is a runtime all the same
        std::fs::copy(&zip, runtime.join("my copy.zip")).unwrap();
        assert_eq!(plan(&lab.dirs, &Keep::default()).iter().map(|o| o.file.as_str()).collect::<Vec<_>>(), ["my copy.zip"]);
    }

    #[cfg(unix)]
    fn folder_link(link: &Path, target: &Path) {
        std::os::unix::fs::symlink(target, link).unwrap();
    }
    #[cfg(windows)]
    use crate::util::test_junction as folder_link;

    #[test]
    fn no_link_is_followed() {
        let lab = Lab::new("links");
        let zip = lab.make(1, r#"["client"]"#);
        let elsewhere = lab.root.join("elsewhere");
        std::fs::create_dir_all(&elsewhere).unwrap();
        std::fs::copy(&zip, elsewhere.join("kiln-runtime-x.zip")).unwrap();
        let runtime = lab.dirs.runtime();
        // the folder of the files set aside is a link
        folder_link(&runtime.join(ASIDE), &elsewhere);
        assert!(plan(&lab.dirs, &Keep::default()).is_empty());
        let ask = |f: &str| remove(&lab.dirs, &[Pick { file: f.into(), stamp: String::new() }], &Keep::default).unwrap();
        assert!(ask("replaced/kiln-runtime-x.zip").removed.is_empty());
        // a file that is a link (on Windows making one is a right not every account has)
        let linked = runtime.join("kiln-runtime-linked.zip");
        #[cfg(unix)]
        let made = std::os::unix::fs::symlink(elsewhere.join("kiln-runtime-x.zip"), &linked).is_ok();
        #[cfg(windows)]
        let made = std::os::windows::fs::symlink_file(elsewhere.join("kiln-runtime-x.zip"), &linked).is_ok();
        assert!(made || cfg!(windows));
        if made {
            assert!(plan(&lab.dirs, &Keep::default()).is_empty());
            assert!(ask("kiln-runtime-linked.zip").removed.is_empty());
        }
        // the runtime folder itself
        let other = DataDirs::at(lab.root.join("other"));
        std::fs::create_dir_all(&other.root).unwrap();
        folder_link(&other.runtime(), &elsewhere);
        assert!(plan(&other, &Keep::default()).is_empty());
        assert!(elsewhere.join("kiln-runtime-x.zip").is_file());
    }

    #[test]
    fn each_file_is_looked_at_again_before_it_goes() {
        let lab = Lab::new("again");
        let v: Vec<String> = (1..=7).map(|n| lab.add(n)).collect();
        let f: Vec<String> = v.iter().map(|v| bundle::file_name(v)).collect();
        let aside = lab.set_aside(7);
        lab.note(&[&v[0], &v[1], &v[6]]);
        let list = plan(&lab.dirs, &Keep::default());
        let size = |f: &str| std::fs::metadata(lab.file(f)).unwrap().len();
        let (one, five, set_aside) = (size(&f[0]), size(&f[4]), size(&aside));
        // since the dialog opened: 2 was installed into a game, 3 was replaced by another file, 4 was deleted, 6 is being installed
        lab.game("g-1", &lab.folder("Enshrouded", Some(&v[1])), None);
        std::fs::copy(lab.make(30, r#"["client"]"#), lab.file(&f[2])).unwrap();
        std::fs::remove_file(lab.file(&f[3])).unwrap();
        let asked = picks(&list, &[&f[0], &f[1], &f[2], &f[3], &f[4], &f[5], &aside, &f[0]]);
        let keep = || Keep { paired: Some(v[6].clone()), installing: vec![v[5].clone()], users: users(&lab.dirs, &[]) };
        let out = remove(&lab.dirs, &asked, &keep).unwrap();
        assert_eq!(out.removed.iter().map(|g| (g.file.as_str(), g.version.as_str(), g.size)).collect::<Vec<_>>(),
            [(f[0].as_str(), v[0].as_str(), one), (&f[4], &v[4], five), (&aside, &v[6], set_aside)]);
        assert_eq!(out.freed, one + five + set_aside);
        let used = User { name: "Enshrouded".into(), path: lab.root.join("Enshrouded") };
        assert_eq!(out.stayed.iter().map(|s| (s.file.as_str(), s.why.clone())).collect::<Vec<_>>(), [
            (f[1].as_str(), Stay::Kept { kept: Reason::Used { by: vec![used] } }), (&f[2], Stay::Changed), (&f[3], Stay::Gone),
            (&f[5], Stay::Kept { kept: Reason::Installing })]);
        // the notes and the list go with it, the empty folder too
        assert_eq!(lab.noted(), [v[1].clone(), v[6].clone()]);
        assert_eq!(bundle::list(&lab.dirs).unwrap().iter().map(|b| b.kiln.trim_start_matches("0.2.0-dev.90.").to_string()).collect::<Vec<_>>(), ["30", "7", "6", "2"]);
        assert!(!lab.dirs.runtime().join(ASIDE).exists());
        // the launcher's own is never removed, whatever is asked
        let own = picks(&list, &[&f[6]]);
        assert_eq!(remove(&lab.dirs, &own, &keep).unwrap().stayed[0].why, Stay::Kept { kept: Reason::Launcher });
        assert!(lab.file(&f[6]).is_file());
    }

    #[test]
    fn a_game_that_gets_a_runtime_during_the_removal_keeps_it() {
        let lab = Lab::new("between");
        let v: Vec<String> = (1..=2).map(|n| lab.add(n)).collect();
        let list = plan(&lab.dirs, &Keep::default());
        let asked = picks(&list, &[&bundle::file_name(&v[0]), &bundle::file_name(&v[1])]);
        let times = std::cell::Cell::new(0);
        let keep = || {
            times.set(times.get() + 1);
            Keep { paired: None, installing: if times.get() > 1 { vec![v[1].clone()] } else { Vec::new() }, users: Users::default() }
        };
        let out = remove(&lab.dirs, &asked, &keep).unwrap();
        assert_eq!((out.removed.len(), &out.stayed[0].why), (1, &Stay::Kept { kept: Reason::Installing }));
    }

    #[test]
    fn a_file_that_cannot_be_removed_is_named_and_the_others_go() {
        let lab = Lab::new("locked");
        let v: Vec<String> = (1..=4).map(|n| lab.add(n)).collect();
        let f: Vec<String> = v.iter().map(|v| bundle::file_name(v)).collect();
        lab.note(&[&v[0], &v[1]]);
        let list = plan(&lab.dirs, &Keep::default());
        let asked = picks(&list, &[&f[0], &f[1], &f[2]]);
        let sizes: Vec<u64> = f.iter().map(|f| std::fs::metadata(lab.file(f)).unwrap().len()).collect();
        let locked = lab.file(&f[1]);
        let rm = |p: &Path| if p == locked { Err(std::io::Error::other("another program has it")) } else { std::fs::remove_file(p) };
        let out = remove_with(&lab.dirs, &asked, &Keep::default, &rm).unwrap();
        assert_eq!(out.removed.iter().map(|g| g.file.clone()).collect::<Vec<_>>(), [f[0].clone(), f[2].clone()]);
        assert_eq!(out.freed, sizes[0] + sizes[2], "only what is gone");
        assert_eq!(out.stayed, [Stayed { file: f[1].clone(), why: Stay::Failed { message: "another program has it".into() } }]);
        assert!(locked.is_file());
        assert_eq!(lab.noted(), [v[1].clone()]);
        assert_eq!(serde_json::to_value(&out.stayed).unwrap(), serde_json::json!([{ "file": f[1], "stayed": "failed", "message": "another program has it" }]));
    }

    /// As an antivirus that reads a file holds it: nobody else can open or delete it.
    #[cfg(windows)]
    #[test]
    fn a_file_another_program_holds_is_named_and_goes_when_it_is_free() {
        use std::os::windows::fs::OpenOptionsExt;
        let lab = Lab::new("held");
        let v: Vec<String> = (1..=3).map(|n| lab.add(n)).collect();
        let f: Vec<String> = v.iter().map(|v| bundle::file_name(v)).collect();
        let asked = picks(&plan(&lab.dirs, &Keep::default()), &[&f[0], &f[1], &f[2]]);
        // the second was read before, the first is new to this process
        std::fs::copy(lab.root.join("made").join(&f[0]), lab.file(&f[0])).unwrap();
        let fresh = Pick { file: f[0].clone(), stamp: stamp(&lab.file(&f[0])).unwrap().0 };
        let hold = |f: &str| std::fs::OpenOptions::new().read(true).share_mode(0).open(lab.file(f)).unwrap();
        let held = (hold(&f[0]), hold(&f[1]));
        let asked = [fresh, asked[1].clone(), asked[2].clone()];
        let out = remove(&lab.dirs, &asked, &Keep::default).unwrap();
        assert_eq!(out.removed.iter().map(|g| g.file.clone()).collect::<Vec<_>>(), [f[2].clone()]);
        assert_eq!(out.stayed.iter().map(|s| s.file.clone()).collect::<Vec<_>>(), [f[0].clone(), f[1].clone()]);
        assert!(out.stayed.iter().all(|s| matches!(s.why, Stay::Failed { .. })), "{:?}", out.stayed);
        drop(held);
        assert_eq!(remove(&lab.dirs, &asked[..2], &Keep::default).unwrap().removed.len(), 2);
    }

    #[test]
    fn a_data_folder_without_downloads_gets_no_folder_of_theirs() {
        let lab = Lab::new("no-notes");
        let f = bundle::file_name(&lab.add(1));
        let asked = picks(&plan(&lab.dirs, &Keep::default()), &[&f]);
        assert_eq!(remove(&lab.dirs, &asked, &Keep::default).unwrap().removed.len(), 1);
        assert_eq!(std::fs::read_dir(lab.dirs.runtime()).unwrap().count(), 0);
    }
}
