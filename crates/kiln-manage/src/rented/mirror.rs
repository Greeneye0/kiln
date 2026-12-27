//! The mirror: what the Mods page's logic reads on a rented server, kept as a local server folder
//! (`<data>/servers/rented/<id>/mirror`). A pull brings it to the host's state; only files whose size or time changed
//! are fetched again (every file, on a host whose listing has no exact times).

use super::path::RPath;
use super::transport::{Entry, Kind, Session};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};

/// Tracked folders. Only the requested EMF switches are read (ops::emf_switches). Other trees are pulled whole:
/// Kiln's mods and native mods, EML's, the switched-off engine mods, the kept player files of
/// removed engine mods, EMF's mods and server ini switches, and the game folder's `mods` (ShroudForge, Enshwick, Flame,
/// Shroudtopia).
pub const TREES: [&str; 8] = ["kiln/mods", "kiln/native", "kiln/eml/mods", "kiln/disabled", "kiln/kept-mod-files", "kiln/config/emf", "emf/mods", "mods"];
/// Single files: Kiln's receipt, the launcher's receipt of synced engine mods, the last boot and mod states, kiln.json,
/// Kiln's loader (to tell whose it is), Kilnwarden's endpoint (its own address on the internet, when it has one), and
/// ShroudForge's state and modloader config (to know whether ShroudForge runs EML mods and where its mods folder is).
/// Read only: of these, only the engine receipt is ever written back.
pub const FILES: [&str; 9] = ["kiln/.install.json", "kiln/state/server-library.json", "kiln/state/boot.json", "kiln/state/mods.json", "kiln/kiln.json", "dinput8.dll",
    "kiln/data/kilnwarden/launcher-endpoint.json", "shroudforge/state.json", "shroudforge/config/modloader-config.json"];
/// Dot names the mod logic reads, which a host may leave out of its listings (vsftpd without `-a`).
pub const DOT_NAMES: [&str; 2] = [".kiln-source.json", ".disabled"];
/// Folders nested deeper than this are not followed (a mod is a few levels deep).
const MAX_DEPTH: usize = 24;

/// The launcher's receipt of synced engine mods. Its keys are the folders' paths on this PC (the mirror's), which
/// say nothing on the host and would show this PC's folders there: on the host they are kept under [`NEUTRAL`].
pub const ENGINE_RECEIPT: &str = "kiln/state/server-library.json";
/// What stands for the mirror's folder in the engine receipt on the host.
pub const NEUTRAL: &str = "<rented-server>/";

fn mirror_prefix(mirror: &Path) -> String {
    mirror.to_string_lossy().trim_end_matches(['/', '\\']).to_string()
}

/// The engine receipt as the host keeps it: this PC's mirror paths in its keys replaced by [`NEUTRAL`].
pub fn receipt_to_host(text: &[u8], mirror: &Path) -> Result<Vec<u8>> {
    let v: serde_json::Map<String, serde_json::Value> = serde_json::from_slice(text).map_err(|e| Error::new(ErrorCode::Parse, format!("{ENGINE_RECEIPT}: {e}")))?;
    let pre = mirror_prefix(mirror);
    let out: serde_json::Map<String, serde_json::Value> = v.into_iter().map(|(k, val)| {
        let key = match k.strip_prefix(&pre) {
            Some(rest) if rest.starts_with(['/', '\\']) => format!("{NEUTRAL}{}", rest.trim_start_matches(['/', '\\']).replace('\\', "/")),
            _ => k,
        };
        (key, val)
    }).collect();
    Ok(serde_json::to_vec_pretty(&out)?)
}

/// The engine receipt as the mod logic on this PC reads it: [`NEUTRAL`] keys as the mirror's folders.
pub fn receipt_from_host(text: &[u8], mirror: &Path) -> Result<Vec<u8>> {
    let v: serde_json::Map<String, serde_json::Value> = serde_json::from_slice(text).map_err(|e| Error::new(ErrorCode::Parse, format!("{ENGINE_RECEIPT}: {e}")))?;
    let out: serde_json::Map<String, serde_json::Value> = v.into_iter().map(|(k, val)| {
        let key = match k.strip_prefix(NEUTRAL) {
            Some(rest) => match RPath::new(rest) {
                Ok(p) => p.on(mirror).to_string_lossy().into_owned(),
                Err(_) => k,
            },
            None => k,
        };
        (key, val)
    }).collect();
    Ok(serde_json::to_vec_pretty(&out)?)
}

/// A rented server's local folder.
#[derive(Debug, Clone)]
pub struct Layout {
    pub root: PathBuf,
}

impl Layout {
    pub fn new(root: PathBuf) -> Layout {
        Layout { root }
    }
    pub fn of(id: &str) -> Result<Layout> {
        Ok(Layout { root: crate::server::rented::folder(id)? })
    }
    pub fn mirror(&self) -> PathBuf {
        self.root.join("mirror")
    }
    pub fn index(&self) -> PathBuf {
        self.root.join("index.json")
    }
    /// The plan waiting for the player's yes (one at a time).
    pub fn plan(&self) -> PathBuf {
        self.root.join("plan")
    }
    pub fn journal(&self) -> PathBuf {
        self.root.join("journal.json")
    }
    /// One change at a time per server, also across launcher windows.
    pub(crate) fn lock(&self) -> Result<crate::util::LockedFile> {
        std::fs::create_dir_all(&self.root).map_err(crate::util::io_at(&self.root, "creating"))?;
        let path = self.root.join(".lock");
        let file = std::fs::OpenOptions::new().create(true).truncate(false).read(true).write(true).open(&path)
            .map_err(crate::util::io_at(&path, "locking"))?;
        match file.try_lock() {
            Ok(()) => Ok(crate::util::LockedFile(file)),
            Err(std::fs::TryLockError::WouldBlock) => Err(Error::new(ErrorCode::Busy, "Another change to this server is running. Try again when it is done.")),
            Err(std::fs::TryLockError::Error(e)) => Err(crate::util::io_at(&path, "locking")(e)),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct Seen {
    size: u64,
    #[serde(default)]
    mtime: Option<i64>,
}

#[derive(Debug, Default, Serialize, Deserialize)]
struct Index {
    format: u32,
    files: BTreeMap<String, Seen>,
}

/// What a pull did.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PullReport {
    /// Files the mirror holds now.
    pub files: u32,
    /// Fetched from the host this time.
    pub fetched: u32,
    pub bytes: u64,
    /// Gone from the host since the last pull.
    pub removed: u32,
    /// What was not followed (links, names a Windows host can't have), for the player.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub skipped: Vec<String>,
}

/// The host's side of the tracked files: files with their listing, and folders.
#[derive(Debug, Default, Clone)]
pub struct Listing {
    pub files: BTreeMap<String, Entry>,
    pub dirs: BTreeSet<String>,
    pub skipped: Vec<String>,
}

fn walk(s: &mut Session, dir: &RPath, depth: usize, out: &mut Listing) -> Result<()> {
    let Some(entries) = s.list(dir)? else {
        out.skipped.push(format!("{dir}: listed folder could not be read"));
        return Ok(());
    };
    out.dirs.insert(dir.as_str().to_string());
    let mut names: BTreeSet<String> = BTreeSet::new();
    for e in entries {
        if super::transport::is_temp_name(&e.name) || e.name == "." || e.name == ".." {
            if super::transport::is_temp_name(&e.name) && is_emf_unit(dir.as_str()) {
                out.skipped.push(format!("{dir}/{}: staged file inside a mod", e.name));
            }
            continue; // the launcher's own staged or parked trees
        }
        let p = match dir.child(&e.name) {
            Ok(p) => p,
            Err(_) => {
                out.skipped.push(format!("{}/{}: a name a Windows host can't have", dir, e.name));
                continue;
            }
        };
        names.insert(e.name.clone());
        match e.kind {
            Kind::File => {
                out.files.insert(p.as_str().to_string(), e);
            }
            Kind::Dir if depth < MAX_DEPTH => walk(s, &p, depth + 1, out)?,
            Kind::Dir => out.skipped.push(format!("{p}: nested too deep")),
            Kind::Link => out.skipped.push(format!("{p}: a link (not followed)")),
            Kind::Other => out.skipped.push(format!("{p}: not a file or folder")),
        }
    }
    if !s.lists_dotfiles() {
        for n in DOT_NAMES {
            if names.contains(n) {
                continue;
            }
            let p = dir.join(n)?;
            if let Some(e) = s.stat(&p)?.filter(|e| e.kind == Kind::File) {
                out.files.insert(p.as_str().to_string(), Entry { name: n.to_string(), mtime: None, ..e });
            }
        }
    }
    Ok(())
}

pub(super) fn is_emf_unit(rel: &str) -> bool {
    rel.starts_with("emf/mods/") || rel.starts_with("kiln/disabled/emf/")
}

/// A partial view cannot authorize replacing a whole mod, even with a matching receipt.
pub(super) fn check_emf_listing(listing: &Listing) -> Result<()> {
    if let Some(why) = listing.skipped.iter().find(|s| s.starts_with("emf/") || s.starts_with("kiln/disabled/emf")) {
        return Err(Error::new(ErrorCode::Conflict, format!("Incomplete EMF listing: {why}")));
    }
    Ok(())
}

/// What the folder above lists for `p` (the same kind of answer a walk gets, so a pull and the check before a write
/// compare alike: a host without exact times gives the listing's minute both times); a dot name a host's listing hides
/// is asked for by name, without a time, as a walk does. `cache`: listings already read.
fn entry_at(s: &mut Session, p: &RPath, cache: &mut BTreeMap<String, Option<Vec<Entry>>>) -> Result<Option<Entry>> {
    let Some(parent) = p.parent() else { return Ok(Some(Entry { name: String::new(), kind: Kind::Dir, size: 0, mtime: None })) };
    if !cache.contains_key(parent.as_str()) {
        let l = s.list(&parent)?;
        cache.insert(parent.as_str().to_string(), l);
    }
    let found = cache[parent.as_str()].as_ref().and_then(|l| l.iter().find(|e| e.name == p.name()).cloned());
    if found.is_none() && p.name().starts_with('.') && !s.lists_dotfiles() && cache[parent.as_str()].is_some() {
        return Ok(s.stat(p)?.filter(|e| e.kind == Kind::File).map(|e| Entry { name: p.name().to_string(), mtime: None, ..e }));
    }
    Ok(found)
}

/// Lists one tracked folder (or file) on the host, recursively.
pub fn list_path(s: &mut Session, p: &RPath) -> Result<Listing> {
    list_path_cached(s, p, &mut BTreeMap::new())
}

fn list_path_cached(s: &mut Session, p: &RPath, cache: &mut BTreeMap<String, Option<Vec<Entry>>>) -> Result<Listing> {
    let mut out = Listing::default();
    match entry_at(s, p, cache)? {
        Some(e) if e.kind == Kind::Dir => walk(s, p, p.depth(), &mut out)?,
        Some(e) if e.kind == Kind::File => {
            out.files.insert(p.as_str().to_string(), Entry { name: p.name().to_string(), ..e });
        }
        Some(e) if e.kind == Kind::Link => out.skipped.push(format!("{p}: a link (not followed)")),
        _ => {}
    }
    Ok(out)
}

/// Lists everything the mirror tracks on the host.
pub fn list_remote(s: &mut Session) -> Result<Listing> {
    let mut out = Listing::default();
    let mut cache = BTreeMap::new();
    for t in TREES.iter().chain(FILES.iter()) {
        if *t == "kiln/config/emf" { continue; }
        if *t == "emf/mods" {
            match s.plain_stat(&RPath::new("emf")?)? {
                Some(e) if e.kind == Kind::Dir => {}
                None => continue,
                _ => return Err(Error::new(ErrorCode::Refused, "emf is not a plain server folder")),
            }
        }
        let l = list_path_cached(s, &RPath::new(t)?, &mut cache)?;
        // a single file only as a file (FILES): a folder at such a name is not followed
        if FILES.contains(t) && !l.dirs.is_empty() {
            out.skipped.push(format!("{t}: a folder where a file was expected"));
            continue;
        }
        out.files.extend(l.files);
        out.dirs.extend(l.dirs);
        out.skipped.extend(l.skipped);
    }
    // Nothing at all of what the mirror tracks: a server without Kiln and mods, or a game folder that isn't there (its
    // own listing said so above), which must not read like one: an install would make the folders where the server
    // never looks.
    if out.files.is_empty() && out.dirs.is_empty() && matches!(cache.get(""), Some(None)) {
        return Err(no_game_folder(s));
    }
    Ok(out)
}

pub(super) fn no_game_folder(s: &Session) -> Error {
    Error::not_found(format!("Game folder was not found on the server ({}). Check the folder in your host's file manager.", s.describe()))
}

/// Every file and folder under the tracked places of a local server folder (folders end in `/`), with size and time.
pub fn scan_local(root: &Path) -> Result<BTreeMap<String, (u64, Option<std::time::SystemTime>)>> {
    fn rec(root: &Path, dir: &Path, out: &mut BTreeMap<String, (u64, Option<std::time::SystemTime>)>) -> Result<()> {
        let rd = match std::fs::read_dir(dir) {
            Ok(rd) => rd,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(e) => return Err(crate::util::io_at(dir, "reading")(e)),
        };
        for e in rd {
            let e = e?;
            let p = e.path();
            let rel = RPath::of_local(root, &p)?;
            let md = std::fs::symlink_metadata(&p)?;
            if md.file_type().is_symlink() {
                return Err(Error::new(ErrorCode::Refused, format!("{}: a link in the mirror", p.display())));
            }
            if md.is_dir() {
                out.insert(format!("{}/", rel.as_str()), (0, None));
                rec(root, &p, out)?;
            } else {
                out.insert(rel.as_str().to_string(), (md.len(), md.modified().ok()));
            }
        }
        Ok(())
    }
    let mut out = BTreeMap::new();
    for t in TREES {
        let d = RPath::new(t)?.on(root);
        if d.is_dir() {
            out.insert(format!("{t}/"), (0, None));
            rec(root, &d, &mut out)?;
        }
    }
    for f in FILES {
        let p = RPath::new(f)?.on(root);
        if let Ok(md) = std::fs::symlink_metadata(&p)
            && md.is_file()
        {
            out.insert(f.to_string(), (md.len(), md.modified().ok()));
        }
    }
    Ok(out)
}

/// Brings the mirror to the host's state.
pub fn pull(s: &mut Session, layout: &Layout, progress: &mut dyn Progress) -> Result<PullReport> {
    pull_listing(s, layout, &[], progress).map(|(r, _)| r)
}

/// [`pull`], fetching every file in `force` again whatever its listing says (what a write just changed: a host whose
/// listing has only minutes may show the same size and minute), and the listing it pulled from.
pub fn pull_listing(s: &mut Session, layout: &Layout, force: &[RPath], progress: &mut dyn Progress) -> Result<(PullReport, Listing)> {
    progress.report(None, &format!("reading the server's mods ({})", s.describe()));
    let listing = list_remote(s)?;
    let mirror = layout.mirror();
    std::fs::create_dir_all(&mirror).map_err(crate::util::io_at(&mirror, "creating"))?;
    let mut index: Index = crate::util::read_json(&layout.index())?.unwrap_or_default();
    index.format = 1;
    let mut report = PullReport { files: listing.files.len() as u32, skipped: listing.skipped.clone(), ..Default::default() };
    let total = listing.files.len().max(1);
    for (i, (rel, e)) in listing.files.iter().enumerate() {
        let p = RPath::new(rel)?;
        let local = p.on(&mirror);
        let want = Seen { size: e.size, mtime: e.mtime };
        // the size and the time the host listed last time (on a host without exact times, to the minute or the day);
        // the engine receipt's size differs here: its keys are this PC's paths
        let forced = force.iter().any(|f| p.within(f));
        let fresh = !forced && e.mtime.is_some() && index.files.get(rel) == Some(&want)
            && std::fs::metadata(&local).is_ok_and(|m| m.is_file() && (m.len() == e.size || rel == ENGINE_RECEIPT));
        if fresh {
            continue;
        }
        progress.report(Some(i as f32 / total as f32), &format!("fetching {rel}"));
        // a local folder where the host now has a file (or the other way round) goes first
        if local.is_dir() {
            std::fs::remove_dir_all(&local).map_err(crate::util::io_at(&local, "replacing"))?;
        }
        report.bytes += s.download(&p, &local, Some(e.size))?;
        report.fetched += 1;
        if rel == ENGINE_RECEIPT {
            let here = receipt_from_host(&std::fs::read(&local).map_err(crate::util::io_at(&local, "reading"))?, &mirror)?;
            crate::util::write_atomic(&local, &here)?;
        }
        index.files.insert(rel.clone(), want);
    }
    // what the host no longer has, and anything else in the mirror (a discarded plan's files)
    let local = scan_local(&mirror)?;
    let mut gone_dirs = Vec::new();
    for (rel, _) in local.iter().rev() {
        if let Some(d) = rel.strip_suffix('/') {
            if !listing.dirs.contains(d) {
                gone_dirs.push(d.to_string());
            }
        } else if !listing.files.contains_key(rel) {
            let p = RPath::new(rel)?.on(&mirror);
            std::fs::remove_file(&p).map_err(crate::util::io_at(&p, "deleting"))?;
            index.files.remove(rel);
            report.removed += 1;
        }
    }
    for d in gone_dirs {
        let p = RPath::new(&d)?.on(&mirror);
        let _ = std::fs::remove_dir_all(&p);
    }
    // folders the host has (empty ones too: an engine mod's identity counts them)
    for d in &listing.dirs {
        let p = RPath::new(d)?.on(&mirror);
        std::fs::create_dir_all(&p).map_err(crate::util::io_at(&p, "creating"))?;
    }
    index.files.retain(|k, _| listing.files.contains_key(k));
    crate::util::write_json_atomic(&layout.index(), &index)?;
    progress.report(Some(1.0), &format!("{} files on the server, {} fetched", report.files, report.fetched));
    Ok((report, listing))
}

/// What [`fingerprint`] answers for `places`, from a listing already made (the pull a plan was made from).
pub fn fingerprint_of(listing: &Listing, places: &[RPath]) -> BTreeMap<String, (u64, Option<i64>)> {
    let mut out = BTreeMap::new();
    for p in places {
        let under = format!("{}/", p.as_str());
        for (k, e) in &listing.files {
            if k == p.as_str() || k.starts_with(&under) {
                out.insert(k.clone(), (e.size, e.mtime));
            }
        }
        for d in &listing.dirs {
            if d == p.as_str() || d.starts_with(&format!("{}/", p.as_str())) {
                out.insert(format!("{d}/"), (0, None));
            }
        }
    }
    out
}

/// The host may distinguish case while the server running under Wine does not. A differently
/// spelled entry, a link, or disagreement between LIST and stat cannot establish an empty slot.
pub(super) fn check_emf_path(s: &mut Session, p: &RPath, leaf: Kind) -> Result<()> {
    let mut parent = RPath::root();
    for name in p.segments() {
        let path = parent.child(name)?;
        let entries = s.list(&parent)?.ok_or_else(|| Error::new(ErrorCode::Conflict, format!("Cannot list the folder containing {path}")))?;
        let mut matches = entries.iter().filter(|e| e.name.trim_end_matches(['.', ' ']).eq_ignore_ascii_case(name));
        let found = matches.next();
        let actual = s.plain_stat(&path)?;
        if found.is_none() && actual.is_none() { break; }
        let expected = if &path == p { leaf } else { Kind::Dir };
        if matches.next().is_some() || !found.is_some_and(|e| e.name == name && e.kind == expected)
            || !actual.is_some_and(|e| e.kind == expected) {
            return Err(Error::new(ErrorCode::Conflict, format!("Check the spelling and type of {path} on the server before changing EMF mods")));
        }
        parent = path;
    }
    Ok(())
}

/// The listing of the given places (for the check before a plan is written: did the host change since?).
pub fn fingerprint(s: &mut Session, places: &[RPath]) -> Result<BTreeMap<String, (u64, Option<i64>)>> {
    let mut out = BTreeMap::new();
    for p in places {
        if matches!(p.as_str(), "emf/mods" | "kiln/disabled/emf") {
            check_emf_path(s, p, Kind::Dir)?;
        }
        let l = list_path(s, p)?;
        check_emf_listing(&l)?;
        for (k, e) in l.files {
            out.insert(k, (e.size, e.mtime));
        }
        for d in l.dirs {
            out.insert(format!("{d}/"), (0, None));
        }
    }
    Ok(out)
}
