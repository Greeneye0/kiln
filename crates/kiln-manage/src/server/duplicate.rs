//! (1.0.0) "Duplicate" on a server on this PC: a new server with the same game files, Kiln version, mods, their
//! settings and the server's settings, to try things on without touching the first.
//!
//! **Its own**: name, id, folder, ports, backup folder, Wine prefix (made at its first start), install id, server id and
//! control key, and new passwords for the player groups that had one.
//!
//! **Never copied**: what signs somebody in or names the first server. Kiln.Admin's, Kiln.Network's and the web panel's
//! data folders stay behind whole ([`PRIVATE_DATA`]); in settings files a value that is a token, key or password is left
//! empty ([`clean`]); the result names each. Settings that name a path inside the first server's folder name the copy's.
//!
//! **The world** only when asked. A running server's comes from its last whole save: the save files and Kiln's records are
//! copied between two looks that find nothing written, and every world file of the copy is checked to be whole.
//!
//! The first server is only read. The copy is built in a folder beside its place and moved there in one step; it is
//! listed last. Whatever stops it before that, everything made here is deleted again ([`Unfinished`]).

use super::instance::{self, InstanceKind, ServerInstance};
use crate::modpack::pack;
use crate::paths::{DataDirs, game as at};
use crate::task::Progress;
use crate::util::{io_at, with_suffix};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DuplicateSpec {
    /// The server to copy.
    pub from: String,
    pub id: String,
    pub name: String,
    /// A new or empty folder.
    pub dir: PathBuf,
    /// UDP query port.
    pub port: u16,
    #[serde(default)]
    pub with_world: bool,
}

/// What a copy of a server would take, and a free id, folder and port for it. Nothing changes.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DuplicatePlan {
    pub from: String,
    pub id: String,
    pub dir: PathBuf,
    pub port: u16,
    /// Game files, Kiln, mods and settings.
    pub bytes: u64,
    pub files: u64,
    /// The world, Kiln's records of it and what mods keep about it. 0: there is no world yet.
    pub world_bytes: u64,
    /// Free where `dir` would be. None: unknown.
    pub free: Option<u64>,
    pub running: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Duplicated {
    pub server: ServerInstance,
    pub bytes: u64,
    pub files: u64,
    /// The disk shares the unchanged files between both servers (btrfs, XFS): the copy takes almost no room.
    pub shared: bool,
    pub world: bool,
    /// What stayed behind because it signs somebody in: files, and `file key` for a value left empty.
    pub left_out: Vec<String>,
    /// The player groups with a new password.
    pub new_passwords: Vec<String>,
    pub warnings: Vec<String>,
}

/// Folders of `kiln/data` that hold logins, keys, tokens or a server's identity.
const PRIVATE_DATA: &[&str] = &["kiln-admin", "kiln-network", "kilnwarden", "kiln-webadmin"];
/// Of a running server: looks that must find the save untouched, and the time between two tries.
const TRIES: u32 = 10;
const PAUSE: Duration = if cfg!(test) { Duration::from_millis(40) } else { Duration::from_secs(2) };
/// A settings file or a mod's record larger than this is no text to look through.
const TEXT_MAX: u64 = 8 << 20;

// ------------------------------------------------------------------------------------------------ what is copied

struct Item {
    from: PathBuf,
    /// In the server folder.
    rel: PathBuf,
    bytes: u64,
}

#[derive(Default)]
struct Found {
    items: Vec<Item>,
    /// Empty folders too (`kiln/disabled`).
    dirs: Vec<PathBuf>,
}

impl Found {
    fn bytes(&self) -> u64 {
        self.items.iter().map(|i| i.bytes).sum()
    }
}

fn slashed(rel: &Path) -> String {
    rel.components().map(|c| c.as_os_str().to_string_lossy()).collect::<Vec<_>>().join("/")
}

/// Everything under `dir` that `skip` (a lower-case path with `/`, in the server folder) does not name. Links are
/// followed, so the copy is no link into the first server; a link to a folder above itself is passed over.
fn walk(dir: &Path, rel: &Path, skip: &dyn Fn(&str) -> bool, above: &mut Vec<PathBuf>, out: &mut Found) -> Result<()> {
    let real = std::fs::canonicalize(dir).map_err(io_at(dir, "reading"))?;
    if above.contains(&real) {
        return Ok(());
    }
    above.push(real);
    let mut entries: Vec<_> = std::fs::read_dir(dir).map_err(io_at(dir, "reading"))?.collect::<std::io::Result<_>>().map_err(io_at(dir, "reading"))?;
    entries.sort_by_key(std::fs::DirEntry::file_name);
    for e in entries {
        let (path, rel) = (e.path(), rel.join(e.file_name()));
        if skip(&slashed(&rel).to_lowercase()) {
            continue;
        }
        let meta = match std::fs::metadata(&path) {
            Ok(m) => m,
            // a link to nothing, or a file that went away since the folder was read
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
            Err(e) => return Err(io_at(&path, "reading")(e)),
        };
        if meta.is_dir() {
            out.dirs.push(rel.clone());
            walk(&path, &rel, skip, above, out)?;
        } else if meta.is_file() {
            out.items.push(Item { from: path, rel, bytes: meta.len() });
        }
    }
    above.pop();
    Ok(())
}

/// What of a server folder is a run's, the first server's own, or the world's: never part of a copy without the world.
/// `profile`: a launcher profile is active there, and its files name the launcher's folders (the copy gets its own).
fn stays(rel: &str, profile: bool) -> bool {
    let first = rel.split('/').next().unwrap_or(rel);
    match rel.strip_prefix("kiln/") {
        Some(kiln) => {
            let first = kiln.split('/').next().unwrap_or(kiln);
            matches!(first, "state" | "logs" | "crash-reports" | "crashes" | "backups" | "staged" | "control" | "data" | "profiles"
                | "profile.json" | "profile.once.json" | "play-once.ini" | "unverified-start.json")
                || (profile && matches!(first, "chain" | "chain.ini"))
        }
        None => matches!(first, "savegame" | "logs" | "backup" | "backups" | "crash-reports" | "crashes" | "dumps")
            || rel == "steamapps/downloading" || rel == "steamapps/temp"
            || (!rel.contains('/') && [".log", ".dmp", ".mdmp"].iter().any(|x| rel.ends_with(x))),
    }
}

/// A file whose name says it signs somebody in.
fn private_name(rel: &str) -> bool {
    let name = rel.rsplit('/').next().unwrap_or(rel);
    let words = pack::key_words(name);
    pack::secret_key(name).is_some()
        || [".pem", ".key", ".pfx", ".p12"].iter().any(|x| name.ends_with(x))
        || words.iter().any(|w| matches!(w.as_str(), "session" | "sessions" | "login" | "logins" | "accounts"))
}

fn server_files(dir: &Path, save: &Path, profile: bool) -> Result<Found> {
    // a save folder of another name inside the server folder is the world too
    let save = save.strip_prefix(dir).ok().map(|p| slashed(p).to_lowercase()).filter(|p| !p.is_empty());
    let mut out = Found::default();
    walk(dir, Path::new(""), &|rel| stays(rel, profile) || save.as_deref() == Some(rel), &mut Vec::new(), &mut out)?;
    let supervisor = Path::new(at::ADMIN_DIR).join(super::supervise::CONFIG_FILE);
    if let Ok(m) = std::fs::metadata(dir.join(&supervisor)) {
        out.items.push(Item { from: dir.join(&supervisor), rel: supervisor, bytes: m.len() });
    }
    Ok(out)
}

/// The world: the save folder (into the copy's `savegame`), then all of `kiln/data` but what signs somebody in. The
/// names of what stays behind go to `left_out`.
fn world_files(dir: &Path, save: &Path, left_out: &mut Vec<String>) -> Result<Found> {
    let mut out = Found::default();
    if save.is_dir() {
        // what an interrupted write or restore left beside the world
        let half = |rel: &str| rel.rsplit('/').next().is_some_and(|n| n.contains(".tmp-") || n.contains(".before-restore-"));
        walk(save, Path::new("savegame"), &half, &mut Vec::new(), &mut out)?;
    }
    let data = dir.join(at::DATA);
    if data.is_dir() {
        let private = std::cell::RefCell::new(Vec::new());
        walk(&data, Path::new(at::DATA), &|rel| {
            let inside = rel.strip_prefix("kiln/data/").unwrap_or(rel);
            let hold = PRIVATE_DATA.contains(&inside.split('/').next().unwrap_or(inside)) || private_name(inside);
            if hold {
                private.borrow_mut().push(rel.to_string());
            }
            hold
        }, &mut Vec::new(), &mut out)?;
        left_out.extend(private.into_inner());
    }
    Ok(out)
}

// ------------------------------------------------------------------------------------------------ settings files

/// Replaces the first server's folder by the copy's where `text` names it (as this system and as Wine spell it).
struct Move(Vec<(String, String)>);

impl Move {
    fn new(from: &Path, to: &Path) -> Move {
        let (f, t) = (from.display().to_string(), to.display().to_string());
        let mut pairs = vec![(f.clone(), t.clone()), (f.replace('\\', "/"), t.replace('\\', "/"))];
        if let (Ok(zf), Ok(zt)) = (crate::winpath::unix_to_z(from), crate::winpath::unix_to_z(to)) {
            pairs.push((zf.replace('\\', "/"), zt.replace('\\', "/")));
            pairs.push((zf, zt));
        }
        pairs.dedup();
        Move(pairs)
    }

    fn apply(&self, text: &str) -> Option<String> {
        for (from, to) in &self.0 {
            let mut out = String::new();
            let mut rest = text;
            let mut hit = false;
            while let Some(i) = rest.find(from.as_str()) {
                let after = &rest[i + from.len()..];
                // "/srv/lab" is not in "/srv/lab-2"
                let whole = after.chars().next().is_none_or(|c| matches!(c, '/' | '\\' | '"' | '\'' | '\r' | '\n' | ';' | ','));
                out.push_str(&rest[..i]);
                out.push_str(if whole { to } else { from });
                hit |= whole;
                rest = after;
            }
            if hit {
                out.push_str(rest);
                return Some(out);
            }
        }
        None
    }
}

/// A text that is a secret, whatever key holds it. A Steam id is none here: both servers are the same player's, and an
/// admin list is a setting.
fn secret_text(s: &str) -> bool {
    pack::secret_shape(s).is_some_and(|what| what != "a Steam id")
}

fn secret_under(key: &str, value: &str) -> bool {
    pack::secret_key(key).is_some() && !pack::harmless(value.trim())
}

/// A settings file for the copy: the values that sign somebody in left empty (their keys into `emptied`), paths into the
/// first server's folder moved, every other byte as it was. None: nothing to change.
fn clean(json: bool, text: &str, paths: &Move, emptied: &mut Vec<String>) -> Option<String> {
    use crate::jsonc::{JValue, Node};
    fn collect(n: &Node, path: &mut Vec<String>, paths: &Move, edits: &mut Vec<(usize, usize, String)>, emptied: &mut Vec<String>) {
        match &n.value {
            JValue::Object(_) => {
                for m in n.members() {
                    path.push(m.key.clone());
                    collect(&m.value, path, paths, edits, emptied);
                    path.pop();
                }
            }
            JValue::Array(_) => n.elements().iter().for_each(|x| collect(&x.node, path, paths, edits, emptied)),
            _ => {
                let Some(s) = n.as_str() else { return };
                if secret_text(s) || path.last().is_some_and(|k| secret_under(k, s)) {
                    edits.push((n.span.start, n.span.end, "\"\"".into()));
                    emptied.push(path.join("."));
                } else if let Some(moved) = paths.apply(s) {
                    edits.push((n.span.start, n.span.end, crate::jsonc::quote(&moved)));
                }
            }
        }
    }
    if json {
        let body = text.trim_start_matches('\u{feff}');
        let lead = text.len() - body.len();
        if let Ok(tree) = crate::jsonc::parse_tree(body) {
            let mut edits = Vec::new();
            collect(&tree, &mut Vec::new(), paths, &mut edits, emptied);
            let mut out = text.to_string();
            for (a, b, new) in edits.iter().rev() {
                out.replace_range(a + lead..b + lead, new);
            }
            return (!edits.is_empty()).then_some(out);
        }
    }
    let mut changed = false;
    let out: String = text.split_inclusive('\n').map(|line| {
        let body = line.trim_end_matches(['\r', '\n']);
        let end = &line[body.len()..];
        let comment = body.trim_start().starts_with(['#', ';', '[']) || body.trim_start().starts_with("//");
        let pair = (!comment).then(|| body.find(['=', ':'])).flatten().map(|i| (&body[..i], &body[i + 1..]));
        let bare = |v: &str| v.trim().trim_end_matches(',').trim().trim_matches(['"', '\'']).trim().to_string();
        let key = pair.map(|(k, _)| k.trim().trim_matches(['"', '\'']).to_string());
        let secret = secret_text(body) || pair.is_some_and(|(_, v)| secret_under(key.as_deref().unwrap_or_default(), &bare(v)));
        if secret {
            changed = true;
            emptied.push(key.clone().unwrap_or_else(|| "a line".into()));
            return match pair {
                Some((k, v)) => format!("{k}{}{}{end}", &body[k.len()..=k.len()], if v.contains(['"', '\'']) { " \"\"" } else { "" }),
                None => end.to_string(),
            };
        }
        match paths.apply(body) {
            Some(moved) => {
                changed = true;
                format!("{moved}{end}")
            }
            None => line.to_string(),
        }
    }).collect();
    changed.then_some(out)
}

/// Cleans one file of the copy when it is a settings file ([`clean`]); `shown` names it in `left_out`. `network`: it is
/// Kiln.Network's, whose fixed `serverId` goes too (without the key the copy makes its own at its first start).
fn clean_file(file: &Path, bytes: u64, paths: &Move, shown: &str, network: bool, left_out: &mut Vec<String>) -> Result<()> {
    let ext = shown.rsplit('.').next().unwrap_or_default().to_ascii_lowercase();
    if bytes > TEXT_MAX || !matches!(ext.as_str(), "json" | "jsonc" | "ini" | "toml" | "cfg" | "conf" | "yaml" | "yml" | "env" | "properties" | "txt") {
        return Ok(());
    }
    let Ok(text) = std::fs::read_to_string(file) else { return Ok(()) };
    let mut emptied = Vec::new();
    let mut new = clean(ext.starts_with("json"), &text, paths, &mut emptied);
    if network {
        let now = new.as_deref().unwrap_or(&text);
        let had = crate::jsonc::parse_tree(now.trim_start_matches('\u{feff}')).is_ok_and(|t| t.get("serverId").is_some());
        if had {
            new = Some(crate::jsonc::remove_value(now, &[crate::jsonc::PathSeg::Key("serverId".into())])?);
            emptied.push("serverId".into());
        }
    }
    if let Some(new) = new {
        std::fs::write(file, new).map_err(io_at(file, "writing"))?;
    }
    left_out.extend(emptied.into_iter().map(|k| format!("{shown} {k}")));
    Ok(())
}

/// Cleans every settings file of the copy: Kiln's own (`kiln/*.json`), the mods' (`kiln/config`) and, with the world, the
/// records mods keep (`kiln/data`; Kiln's own worlds are no text).
fn clean_settings(copy: &Path, paths: &Move, left_out: &mut Vec<String>) -> Result<()> {
    let mut files = Found::default();
    let kiln = copy.join(at::KILN);
    if !kiln.is_dir() {
        return Ok(());
    }
    walk(&kiln, Path::new(at::KILN), &|rel| {
        let inside = rel.strip_prefix("kiln/").unwrap_or(rel);
        !(inside == "config" || inside == "data" || inside.starts_with("config/") || inside.starts_with("data/")
            || (!inside.contains('/') && inside.ends_with(".json") && !inside.starts_with('.')))
    }, &mut Vec::new(), &mut files)?;
    for i in files.items {
        let rel = slashed(&i.rel);
        clean_file(&i.from, i.bytes, paths, &rel, rel.eq_ignore_ascii_case("kiln/config/network.json"), left_out)?;
    }
    Ok(())
}

/// The copy's enshrouded_server.json: its name, port and own folders, and a new password for every group that had one.
fn server_config(dir: &Path, name: &str, port: u16) -> Result<Vec<String>> {
    use crate::jsonc::{PathSeg, set_value};
    let file = dir.join(super::game::CONFIG);
    let text = match std::fs::read_to_string(&file) {
        Ok(t) => t,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => super::game::default_config(name, port)?,
        Err(e) => return Err(io_at(&file, "reading")(e)),
    };
    let key = |k: &str| [PathSeg::Key(k.into())];
    let mut out = set_value(&text, &key("name"), &name.into())?;
    out = set_value(&out, &key("queryPort"), &port.into())?;
    // an absolute folder would be the first server's world
    out = set_value(&out, &key("saveDirectory"), &"./savegame".into())?;
    out = set_value(&out, &key("logDirectory"), &"./logs".into())?;
    let tree = crate::jsonc::parse_tree(out.trim_start_matches('\u{feff}')).map_err(|e| Error::new(ErrorCode::Parse, format!("{}: {e}", file.display())))?;
    let mut groups = Vec::new();
    for (i, g) in tree.get("userGroups").map(|g| g.elements()).unwrap_or_default().iter().enumerate() {
        if let Some(m) = g.node.members().iter().find(|m| m.key.eq_ignore_ascii_case("password"))
            && m.value.as_str().is_some_and(|p| !p.is_empty())
        {
            out = set_value(&out, &[PathSeg::Key("userGroups".into()), PathSeg::Index(i), PathSeg::Key(m.key.clone())], &super::game::password()?.into())?;
            groups.push(g.node.get_ci("name").and_then(|n| n.as_str()).unwrap_or_default().to_string());
        }
    }
    // read as the game's side of Kiln reads it, before anything is listed
    let read = super::game::parse_config(&out)?;
    if read.name != name || read.query_port != port || read.save_dir != "./savegame" {
        return Err(Error::new(ErrorCode::Schema, format!("{}: a key is there twice, so the copy's name, port and folder can't be set", super::game::CONFIG)));
    }
    std::fs::write(&file, out).map_err(io_at(&file, "writing"))?;
    Ok(groups)
}

/// The copy is an install of its own: the receipt (what Kiln put there) goes along with a new id.
fn own_install_id(copy: &Path, place: &Path) -> Result<()> {
    let file = copy.join(at::RECEIPT);
    let Some(mut receipt) = crate::util::read_json::<serde_json::Value>(&file)? else { return Ok(()) };
    if let Some(o) = receipt.as_object_mut() {
        o.insert("installId".into(), crate::game::path_install_id(place).into());
    }
    crate::util::write_json_atomic(&file, &receipt)
}

// ------------------------------------------------------------------------------------------------ copying

/// Shares `from`'s blocks with `to` (btrfs, XFS). False: this disk, or this pair of disks, cannot.
#[cfg(target_os = "linux")]
fn share(from: &std::fs::File, to: &std::fs::File) -> bool {
    use std::os::fd::AsRawFd;
    // SAFETY: both descriptors are open for the call; FICLONE takes the source's descriptor and writes only `to`.
    unsafe { libc::ioctl(to.as_raw_fd(), libc::FICLONE as _, from.as_raw_fd()) == 0 }
}

#[cfg(not(target_os = "linux"))]
fn share(_: &std::fs::File, _: &std::fs::File) -> bool {
    false
}

fn stamp(m: &std::fs::Metadata) -> (u64, Option<SystemTime>) {
    (m.len(), m.modified().ok())
}

/// Copies the found files into `to`, each as one whole version (a file written meanwhile is copied again).
struct Copier<'a> {
    to: &'a Path,
    /// Files share blocks: until the first one can't. Once one did, a file that can't (a link to another disk) is copied
    /// whole and the next ones share again: the room was checked for that.
    shares: bool,
    shared: bool,
    done: u64,
    total: u64,
    what: &'a str,
}

impl Copier<'_> {
    fn all(&mut self, found: &Found, progress: &mut dyn Progress) -> Result<()> {
        for d in &found.dirs {
            let d = self.to.join(d);
            std::fs::create_dir_all(&d).map_err(io_at(&d, "creating"))?;
        }
        for i in &found.items {
            self.one(i, progress)?;
        }
        Ok(())
    }

    fn one(&mut self, i: &Item, progress: &mut dyn Progress) -> Result<()> {
        let to = self.to.join(&i.rel);
        if let Some(p) = to.parent() {
            std::fs::create_dir_all(p).map_err(io_at(p, "creating"))?;
        }
        let begun = self.done;
        for _ in 0..3 {
            self.done = begun;
            let mut from = std::fs::File::open(&i.from).map_err(io_at(&i.from, "reading"))?;
            let before = from.metadata().map_err(io_at(&i.from, "reading"))?;
            let mut out = std::fs::File::create(&to).map_err(io_at(&to, "writing"))?;
            let same = self.shares && before.len() > 0 && share(&from, &out);
            self.shared |= same;
            if before.len() > 0 && !same {
                self.shares = self.shared;
                self.bytes(&mut from, &mut out, (&i.from, &to), progress)?;
            }
            drop(out);
            let after = std::fs::metadata(&i.from).map_err(io_at(&i.from, "reading"))?;
            if stamp(&before) == stamp(&after) {
                self.done = begun + before.len();
                #[cfg(unix)]
                {
                    use std::os::unix::fs::PermissionsExt;
                    std::fs::set_permissions(&to, std::fs::Permissions::from_mode(before.permissions().mode() | 0o600)).map_err(io_at(&to, "writing"))?;
                }
                // Kiln remembers hashes by a file's time and size, and SteamCMD compares it: the first server's time
                if let Ok(t) = before.modified() {
                    let _ = std::fs::File::options().write(true).open(&to).and_then(|f| f.set_modified(t));
                }
                return self.say(progress);
            }
        }
        Err(Error::new(ErrorCode::Conflict, format!("{} was written again and again while it was copied; try again in a moment", i.from.display())))
    }

    fn bytes(&mut self, from: &mut std::fs::File, to: &mut std::fs::File, names: (&Path, &Path), progress: &mut dyn Progress) -> Result<()> {
        use std::io::{Read, Write};
        let mut buf = vec![0u8; 4 << 20];
        loop {
            let n = from.read(&mut buf).map_err(io_at(names.0, "reading"))?;
            if n == 0 {
                return Ok(());
            }
            to.write_all(&buf[..n]).map_err(io_at(names.1, "writing"))?;
            self.done += n as u64;
            self.say(progress)?;
        }
    }

    fn say(&self, progress: &mut dyn Progress) -> Result<()> {
        if progress.canceled() {
            return Err(Error::new(ErrorCode::Canceled, "canceled"));
        }
        let part = if self.total == 0 { 1.0 } else { (self.done as f64 / self.total as f64).min(1.0) as f32 };
        progress.report(Some(part), self.what);
        Ok(())
    }
}

/// Time and size of what makes up a world: the save folder and Kiln's records of it. Kiln's journal of temporary blocks
/// (`.log`) is left out: a busy server appends to it all the time, and its end is skipped when it is torn.
fn world_stamps(dir: &Path, save: &Path) -> Result<BTreeMap<PathBuf, (u64, Option<SystemTime>)>> {
    let mut found = Found::default();
    for d in crate::saves::server_backup_dirs(dir, save).into_iter().map(|d| d.path).chain([dir.join("kiln/data/kiln.build/transient")]) {
        if d.is_dir() {
            walk(&d, &d, &|rel| rel.ends_with(".log"), &mut Vec::new(), &mut found)?;
        }
    }
    Ok(found.items.into_iter().filter_map(|i| Some((i.from.clone(), stamp(&std::fs::metadata(&i.from).ok()?)))).collect())
}

/// Every world file of the copy is whole (`SV2C` files; the game writes them in place, from start to end).
fn whole_worlds(savegame: &Path) -> Result<bool> {
    let mut found = Found::default();
    if savegame.is_dir() {
        walk(savegame, Path::new(""), &|_| false, &mut Vec::new(), &mut found)?;
    }
    Ok(found.items.iter().all(|i| {
        let mut magic = [0u8; 4];
        let sv2c = std::fs::File::open(&i.from).and_then(|mut f| std::io::Read::read_exact(&mut f, &mut magic)).is_ok() && &magic == b"SV2C";
        !sv2c || super::save_proof::whole_world(&i.from).is_some()
    }))
}

/// The world as one moment has it: copied between two looks that find nothing written, whole files only.
fn copy_world(src: &ServerInstance, dir: &Path, save: &Path, copy: &Path, copier: &mut Copier, left_out: &mut Vec<String>, progress: &mut dyn Progress) -> Result<()> {
    let begun = copier.done;
    for _ in 0..TRIES {
        copier.done = begun;
        let mut private = Vec::new();
        let before = world_stamps(dir, save)?;
        let found = world_files(dir, save, &mut private)?;
        let copied = copier.all(&found, progress);
        match copied {
            Ok(()) if world_stamps(dir, save)? == before && whole_worlds(&copy.join("savegame"))? => {
                left_out.extend(private);
                return Ok(());
            }
            // a file that went away or changed under the copy: the server is saving
            Ok(()) => {}
            Err(e) if matches!(e.code, ErrorCode::NotFound | ErrorCode::Conflict) || (e.code == ErrorCode::Io && super::run::pid(src).is_some()) => {}
            Err(e) => return Err(e),
        }
        for d in ["savegame", at::DATA] {
            let d = copy.join(d);
            if d.is_dir() {
                std::fs::remove_dir_all(&d).map_err(io_at(&d, "deleting"))?;
            }
        }
        progress.report(None, "The world was saved meanwhile; copying it again");
        std::thread::sleep(PAUSE);
    }
    Err(Error::new(ErrorCode::Conflict, format!("{} was saving all the time, or its last save is not whole, so its world wasn't copied and no server was made. \
        Try again, or stop {0} first.", src.name)))
}

// ------------------------------------------------------------------------------------------------ the whole thing

/// What this run made. Dropped before [`keep`](Unfinished::keep), it deletes all of it.
struct Unfinished {
    trees: Vec<PathBuf>,
    /// Folders made on the way, the innermost first: each goes only when it is empty.
    way: Vec<PathBuf>,
}

impl Unfinished {
    fn keep(mut self) {
        self.trees.clear();
        self.way.clear();
    }
}

impl Drop for Unfinished {
    fn drop(&mut self) {
        for p in &self.trees {
            let _ = crate::util::make_tree_writable(p);
            let _ = std::fs::remove_dir_all(p);
        }
        for p in &self.way {
            let _ = std::fs::remove_dir(p);
        }
    }
}

fn local<'a>(src: &'a ServerInstance) -> Result<&'a Path> {
    let dir = src.local_dir()?;
    if src.kind != InstanceKind::Local || !dir.join(super::game::EXE).is_file() {
        return Err(Error::new(ErrorCode::Unsupported, format!("{} has no server files on this PC to copy", src.name)));
    }
    Ok(dir)
}

fn empty_or_missing(dir: &Path) -> Result<bool> {
    match std::fs::read_dir(dir) {
        Ok(mut r) => Ok(r.next().is_none()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(true),
        Err(e) => Err(io_at(dir, "reading")(e)),
    }
}

/// The nearest folder that is there, for the free space of one that is not yet.
fn standing(dir: &Path) -> &Path {
    dir.ancestors().find(|p| p.is_dir()).unwrap_or(dir)
}

fn bound(port: u16) -> bool {
    std::net::UdpSocket::bind((std::net::Ipv4Addr::UNSPECIFIED, port)).is_err_and(|e| e.kind() == std::io::ErrorKind::AddrInUse)
}

/// The first server on this PC that has `port`.
fn port_user(port: u16, servers: &[ServerInstance]) -> Option<&ServerInstance> {
    servers.iter().filter(|s| s.kind == InstanceKind::Local).find(|s| s.port == port || s.query_port == port)
}

/// What a copy of `src` takes, and a free id, folder and port for it. Nothing changes.
pub fn plan(src: &ServerInstance, servers: &[ServerInstance]) -> Result<DuplicatePlan> {
    let dir = local(src)?;
    let save = super::reset::world_save_dir(src)?;
    let files = server_files(dir, &save, dir.join(at::PROFILE).is_file())?;
    let world = world_files(dir, &save, &mut Vec::new())?;
    let has_world = world.items.iter().any(|i| i.rel.starts_with("savegame"));
    // beside the first server; not in Steam's library, which Steam sees as its own
    let parent = if instance::in_steam_library(dir) { crate::util::home().join("enshrouded-servers") } else { dir.parent().unwrap_or(dir).to_path_buf() };
    let stem: String = src.id.chars().take(40).collect::<String>().trim_end_matches(['-', '_']).to_string();
    let (id, place) = (1..).map(|n| if n == 1 { format!("{stem}-copy") } else { format!("{stem}-copy-{n}") })
        .map(|id| (id.clone(), parent.join(id)))
        .find(|(id, place)| !servers.iter().any(|s| s.id == *id) && std::fs::symlink_metadata(place).is_err())
        .ok_or_else(|| Error::new(ErrorCode::Internal, "no free name"))?;
    let port = (15637..=u16::MAX).step_by(2).find(|p| port_user(*p, servers).is_none() && !bound(*p)).unwrap_or(15637);
    Ok(DuplicatePlan {
        from: src.id.clone(), id, port, bytes: files.bytes(), files: files.items.len() as u64,
        world_bytes: if has_world { world.bytes() } else { 0 },
        free: crate::data_folder::space_at(standing(&place)).map(|s| s.free), dir: place, running: super::run::pid(src).is_some(),
    })
}

fn check(spec: &DuplicateSpec, src_dir: &Path, servers: &[ServerInstance]) -> Result<()> {
    instance::validate_name(&spec.id)?;
    if spec.name.trim().is_empty() || spec.name.trim().len() > 64 {
        return Err(Error::invalid("server name: 1 to 64 characters"));
    }
    if spec.port < 1024 {
        return Err(Error::invalid(format!("port {} is below 1024", spec.port)));
    }
    if !spec.dir.is_absolute() {
        return Err(Error::invalid(format!("{} must be an absolute path", spec.dir.display())));
    }
    let exists = |what: String| Err(Error::new(ErrorCode::AlreadyExists, what));
    if servers.iter().any(|s| s.id == spec.id) {
        return exists(format!("a server '{}' exists", spec.id));
    }
    if let Some(s) = port_user(spec.port, servers) {
        return exists(format!("port {} is {}'s", spec.port, s.name));
    }
    if bound(spec.port) {
        return exists(format!("a program on this PC uses UDP port {} already", spec.port));
    }
    if !empty_or_missing(&spec.dir)? {
        return exists(format!("{} is not empty: choose a new folder", spec.dir.display()));
    }
    // neither inside a server's folder nor around one
    let real = |p: &Path| std::fs::canonicalize(p).unwrap_or_else(|_| {
        let there = standing(p);
        std::fs::canonicalize(there).map(|r| p.strip_prefix(there).map(|rest| r.join(rest)).unwrap_or(r)).unwrap_or_else(|_| crate::util::clean(p))
    });
    let place = real(&spec.dir);
    for other in servers.iter().filter_map(|s| s.dir.as_deref()).chain([src_dir]) {
        let other = real(other);
        if place.starts_with(&other) || other.starts_with(&place) {
            return Err(Error::invalid(format!("{} and the server folder {} overlap: choose a folder of its own", spec.dir.display(), other.display())));
        }
    }
    // the copy's own backups and Wine prefix go here (ServerInstance::backups, kilnctl's prefix)
    for suffix in [".backups", ".pfx"] {
        let p = with_suffix(&spec.dir, suffix);
        if !empty_or_missing(&p)? {
            return exists(format!("{} is there already, from another server: choose another folder name", p.display()));
        }
    }
    Ok(())
}

/// Makes the copy in its folder; `list` then puts it into the list of servers (its last step).
fn build(src: &ServerInstance, servers: &[ServerInstance], spec: &DuplicateSpec, list: &mut dyn FnMut() -> Result<ServerInstance>,
         progress: &mut dyn Progress) -> Result<Duplicated> {
    let dir = local(src)?;
    check(spec, dir, servers)?;
    let name = spec.name.trim();
    let save = super::reset::world_save_dir(src)?;
    if spec.with_world {
        super::reset::check_save_dir(dir, &save, &src.backups().unwrap_or_else(|| with_suffix(dir, ".backups")))?;
    }
    progress.report(Some(0.0), "Reading what to copy");
    let files = server_files(dir, &save, dir.join(at::PROFILE).is_file())?;
    let world = if spec.with_world { world_files(dir, &save, &mut Vec::new())? } else { Found::default() };
    if spec.with_world && !world.items.iter().any(|i| i.rel.starts_with("savegame")) {
        return Err(Error::not_found(format!("{} has no world yet: copy it without one", src.name)));
    }

    let parent = spec.dir.parent().ok_or_else(|| Error::invalid("the server folder can't be a drive's root"))?;
    // the folders made on the way to it go too when it fails
    let way: Vec<PathBuf> = parent.ancestors().take_while(|p| !p.exists()).map(Path::to_path_buf).collect();
    std::fs::create_dir_all(parent).map_err(io_at(parent, "creating"))?;
    let staging = with_suffix(&spec.dir, &format!(".copying-{}", &crate::util::uuid_v4()?[..8]));
    std::fs::create_dir(&staging).map_err(io_at(&staging, "creating"))?;
    let mut made = Unfinished { trees: vec![staging.clone()], way };

    let total = files.bytes() + world.bytes();
    let mut copier = Copier { to: &staging, shares: cfg!(target_os = "linux"), shared: false, done: 0, total, what: "Copying the game files, Kiln and the mods" };
    // the exe first: whether the disk shares blocks decides how much room the rest takes
    if let Some(exe) = files.items.iter().find(|i| i.rel == Path::new(super::game::EXE)) {
        copier.one(exe, progress)?;
        copier.done = 0;
    }
    let shared = copier.shared;
    if let Some(space) = crate::data_folder::space_at(&staging) {
        let count = (files.items.len() + world.items.len()) as u64;
        let need = crate::data_folder::needed_bytes(if shared { 0 } else { total }, count, space.unit);
        if space.free < need {
            return Err(Error::new(ErrorCode::Io, format!("not enough free space in {} ({} needed, {} free)", parent.display(),
                crate::util::human_size(need), crate::util::human_size(space.free))));
        }
    }
    copier.all(&files, progress)?;
    let mut left_out = Vec::new();
    if spec.with_world {
        copier.what = "Copying the world";
        copy_world(src, dir, &save, &staging, &mut copier, &mut left_out, progress)?;
    }
    progress.report(None, "Giving the copy its own name, port, ids and passwords");
    clean_settings(&staging, &Move::new(dir, &spec.dir), &mut left_out)?;
    let new_passwords = server_config(&staging, name, spec.port)?;
    own_install_id(&staging, &spec.dir)?;
    if progress.canceled() {
        return Err(Error::new(ErrorCode::Canceled, "canceled"));
    }

    // an empty folder the player made: only an empty one goes
    match std::fs::remove_dir(&spec.dir) {
        Ok(()) => {}
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
        Err(e) => return Err(io_at(&spec.dir, "replacing")(e)),
    }
    crate::durable::rename_dir(&staging, &spec.dir)?;
    made.trees = vec![spec.dir.clone()];
    let server = list()?;
    made.keep();
    Ok(Duplicated {
        server, bytes: total, files: (files.items.len() + world.items.len()) as u64, shared, world: spec.with_world,
        left_out, new_passwords, warnings: Vec::new(),
    })
}

/// Duplicates a server on this PC. The first server's start and update wait until the copy is done (they would change
/// its files under it); when it runs, it keeps running.
pub fn duplicate(dirs: &DataDirs, spec: &DuplicateSpec, progress: &mut dyn Progress) -> Result<Duplicated> {
    let src = instance::get(&spec.from)?;
    let servers = instance::list()?;
    let dir = local(&src)?.to_path_buf();
    let _operation = super::run::lock_operation(&dir)?;
    let mut done = build(&src, &servers, spec, &mut || instance::register_copy(&src, &spec.id, spec.name.trim(), &spec.dir, spec.port), progress)?;
    own_profile(dirs, &src, &mut done);
    progress.report(Some(1.0), &format!("{} is ready in {}", done.server.name, spec.dir.display()));
    Ok(done)
}

/// A server whose mods come from a launcher profile (`kiln/profile.json`): the copy gets a profile of its own with the same
/// mods and settings, so trying things on one server never changes the other. What its settings lose is named in
/// `left_out` (`profile config/<file> <key>`). A warning when that did not work out: the copy is whole, but without that
/// profile's mods.
fn own_profile(dirs: &DataDirs, src: &ServerInstance, done: &mut Duplicated) {
    use crate::profile::{self, GameProfileOwner};
    let copy = &done.server;
    let (Some(from), Some(to)) = (src.dir.as_deref(), copy.dir.as_deref()) else { return };
    let Some(file) = profile::read_game_profile(from).ok().flatten() else { return };
    let mut left_out = Vec::new();
    let made = (|| -> Result<()> {
        let install = crate::game::inspect(from)?;
        if !matches!(profile::game_profile_owner(dirs, &install)?, GameProfileOwner::Here { .. }) {
            return Err(Error::not_found("it is another launcher data folder's"));
        }
        let own = profile::create(dirs, &format!("{} ({})", file.name.as_deref().unwrap_or(&file.id), copy.id), Some(&file.id))?;
        let ready = (|| {
            let config = dirs.profile(&own.id).join("config");
            let mut files = Found::default();
            if config.is_dir() {
                walk(&config, Path::new(""), &|_| false, &mut Vec::new(), &mut files)?;
            }
            let paths = Move::new(from, to);
            for i in &files.items {
                let rel = slashed(&i.rel);
                clean_file(&i.from, i.bytes, &paths, &format!("profile config/{rel}"), rel.eq_ignore_ascii_case("network.json"), &mut left_out)?;
            }
            profile::activate(dirs, &own.id, &crate::game::inspect(to)?).map(|_| ())
        })();
        if ready.is_err() {
            let _ = profile::delete(dirs, &own.id);
            // what activating had put into the copy for it already (copy mode): the copy has no profiles of anyone else
            let _ = std::fs::remove_dir_all(to.join(at::COPY_PROFILES));
        }
        ready
    })();
    match made {
        Ok(()) => done.left_out.extend(left_out),
        Err(e) => done.warnings.push(format!("The mods of the profile {} are not on the copy: {}", file.name.as_deref().unwrap_or(&file.id), e.message)),
    }
}

#[cfg(test)]
#[path = "duplicate_tests.rs"]
mod tests;
