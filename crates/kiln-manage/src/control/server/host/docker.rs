//! The Docker image's host (control-port.md section 8): its manager over `/data/state/manager.sock`, one JSON line
//! `{cmd, ...}` in and one `{ok, ...}` out (the PLAN's socket contract), and `manager-state.json` for the state.
//!
//! What the manager owns stays its own: starts and stops (the hold), updates, the image's backups and restores, and
//! every change to `/data/mods` and `/data/config` (`mods_change`), so its syncs stay the only writers of their
//! manifests. The daemon reads (backups, the mod list, logs) and writes what is not the manager's (`server` units, through
//! kiln-manage's local code; `kiln/config` through the jail).

use super::super::files::UploadFile;
use super::super::logs::LogFile;
use super::super::tasks::TaskEnd;
use super::super::{BoxFut, OpCtx, OpError, OpResult};
use super::{Backend, ConfigOwner, HostInfo, local};
use crate::control::jail;
use crate::control::proto::{Area, HostState, code};
use serde_json::{Value, json};
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt};

/// The longest answer line the manager may send.
pub const MAX_ANSWER: usize = 4 * 1024 * 1024;
/// An update the image held (section 11: an unverified game build; the server keeps running), and why. The manager
/// answers it as `action: "held"` with its `notes` (`updater.py`'s plan); `held: true` with a `message` counts too.
pub fn held_update(a: &Value) -> Option<String> {
    if a["held"].as_bool() != Some(true) && a["action"].as_str() != Some("held") {
        return None;
    }
    if let Some(m) = a["message"].as_str().filter(|m| !m.trim().is_empty()) {
        return Some(m.to_string());
    }
    let notes: Vec<&str> = a["notes"].as_array().map(|n| n.iter().filter_map(Value::as_str).collect()).unwrap_or_default();
    Some(if notes.is_empty() { "the update is held".to_string() } else { notes.join(" ") })
}

/// A quick command (`state`, `mods_owner` ...).
pub const QUICK: Duration = Duration::from_secs(10);
/// A command that runs the server or copies the world (start, stop, update, backup, restore).
pub const LONG: Duration = Duration::from_secs(2 * 60 * 60);
/// `mods_sync` before the mod list: the manager compares names and sizes only, unless `/data/mods` changed.
const MODS_SYNC: Duration = Duration::from_secs(5);
/// `manager-state.json` is small; a larger one is not read.
const MAX_STATE_FILE: u64 = 64 * 1024;

/// The image's folders (`common.py` `data_dirs`: `DATA_DIR`, `SERVER_DIR` ...).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DockerPaths {
    pub data: PathBuf,
    pub server: PathBuf,
    pub mods: PathBuf,
    pub config: PathBuf,
    pub backups: PathBuf,
    pub prefix: PathBuf,
    pub state: PathBuf,
}

impl DockerPaths {
    /// From the environment, as the image's scripts read it.
    pub fn from_env() -> DockerPaths {
        let get = |k: &str| std::env::var_os(k).filter(|v| !v.is_empty()).map(PathBuf::from);
        let root = get("DATA_DIR").unwrap_or_else(|| PathBuf::from("/data"));
        DockerPaths {
            server: get("SERVER_DIR").unwrap_or_else(|| root.join("server")),
            mods: get("MODS_DIR").unwrap_or_else(|| root.join("mods")),
            config: get("CONFIG_DIR").unwrap_or_else(|| root.join("config")),
            backups: get("BACKUP_DIR").unwrap_or_else(|| root.join("backups")),
            prefix: get("PREFIX_DIR").unwrap_or_else(|| root.join("prefix")),
            state: get("STATE_DIR").unwrap_or_else(|| root.join("state")),
            data: root,
        }
    }

    /// Everything below one folder (tests).
    pub fn under(root: &Path) -> DockerPaths {
        DockerPaths {
            data: root.to_path_buf(),
            server: root.join("server"),
            mods: root.join("mods"),
            config: root.join("config"),
            backups: root.join("backups"),
            prefix: root.join("prefix"),
            state: root.join("state"),
        }
    }

    pub fn socket(&self) -> PathBuf {
        self.state.join("manager.sock")
    }

    pub fn state_file(&self) -> PathBuf {
        self.state.join("manager-state.json")
    }

    /// kiln-manage's data folder for this server (the Library an add imports into, the server-mods backups of
    /// removals): in the state volume, outside the server folder and the image's backups.
    pub fn kiln_data(&self) -> PathBuf {
        self.state.join("kiln-data")
    }
}

/// Can this account write in `dir`? `access(W_OK)`: a read-only mount (`EROFS`) and a folder of another account
/// (`EACCES`) both say no, as the manager's own probe does; the mode bits alone miss a read-only mount.
pub fn writable(dir: &Path) -> bool {
    use std::os::unix::ffi::OsStrExt;
    let Ok(c) = std::ffi::CString::new(dir.as_os_str().as_bytes()) else { return false };
    // SAFETY: a NUL-terminated path that lives for the call; access() only reads it
    unsafe { libc::access(c.as_ptr(), libc::W_OK) == 0 }
}

/// The Docker backend.
pub struct Docker {
    pub paths: DockerPaths,
    instance: crate::server::instance::ServerInstance,
    /// `host.status.image`: `{tag, kiln}` from the image's environment.
    image: Value,
}

impl Docker {
    pub fn new(paths: DockerPaths) -> Docker {
        let mut instance = crate::server::instance::windows_instance("docker", "Docker server", &paths.server);
        instance.prefix = Some(paths.prefix.clone());
        instance.backup_dir = Some(paths.backups.clone());
        let env = |k: &str| std::env::var(k).ok().filter(|v| !v.is_empty());
        let image = json!({"tag": env("KILN_IMAGE_TAG"), "kiln": env("KILN_VERSION")});
        Docker { paths, instance, image }
    }

    /// One manager command. `{ok: false}` answers its `code` when the core knows it, else `op_failed`.
    pub async fn manager(&self, req: Value, within: Duration) -> OpResult {
        let cmd = req["cmd"].as_str().unwrap_or("").to_string();
        let socket = self.paths.socket();
        let run = async {
            let mut s = tokio::net::UnixStream::connect(&socket).await.map_err(|_| OpError::new(code::OP_FAILED, "the image's manager does not answer"))?;
            let mut line = serde_json::to_vec(&req).map_err(|e| OpError::new(code::INTERNAL, e.to_string()))?;
            line.push(b'\n');
            s.write_all(&line).await.map_err(|_| OpError::new(code::OP_FAILED, "the image's manager closed the connection"))?;
            let mut r = tokio::io::BufReader::new(s).take(MAX_ANSWER as u64 + 1);
            let mut buf = Vec::new();
            r.read_until(b'\n', &mut buf).await.map_err(|_| OpError::new(code::OP_FAILED, "the image's manager closed the connection"))?;
            if buf.len() > MAX_ANSWER {
                return Err(OpError::new(code::OP_FAILED, "the image's manager answered too much"));
            }
            serde_json::from_slice::<Value>(&buf).map_err(|_| OpError::new(code::OP_FAILED, "the image's manager answered something else than JSON"))
        };
        let ans = tokio::time::timeout(within, run).await.map_err(|_| OpError::new(code::TIMEOUT, format!("the image's manager did not answer {cmd} in time")))??;
        answer(&cmd, ans)
    }

    fn data_dirs(&self) -> crate::paths::DataDirs {
        crate::paths::DataDirs::at(self.paths.kiln_data())
    }

    /// `mods_owner {dest}`: the unit's origin, whether it can be changed (the socket's `writable`), why not, and
    /// whether it is a `folder` unit switched off (its source in `.kiln-disabled`, no copy in the server).
    async fn owner_of_mod(&self, unit: &str) -> std::result::Result<Owner, OpError> {
        let a = self.manager(json!({"cmd": "mods_owner", "dest": unit}), QUICK).await?;
        let origin = a["origin"].as_str().unwrap_or("server").to_string();
        let changeable = a["writable"].as_bool().unwrap_or(origin == "server");
        let why = a["why"].as_str().map(str::to_string);
        Ok(Owner { disabled: a["disabled"].as_bool().unwrap_or(false), origin, changeable, why })
    }

    /// One `mods_change`. `ok: true` is a success also with `changed: false` (a source already gone: the sync removed
    /// its copy); refusals are `ok: false` with a `why` ([`answer`]).
    async fn change(&self, req: Value) -> OpResult {
        self.manager(req, LONG).await
    }

    /// Before the mod list: the manager's `mods_sync`, so what the host changed in `/data/mods` by hand (while the
    /// server runs) shows now, not at the next start. Asked only of an idle manager (no task, not starting or
    /// stopping): a busy one would hold the list up. A failure (an image older than the command, no answer in time)
    /// leaves the list as the server folder has it.
    async fn sync_mods_folder(&self) {
        let file = self.paths.state_file();
        let idle = match blocking(move || read_small(&file)).await {
            Ok(Some(v)) => info_of(&v).is_some_and(|i| {
                i.task.is_none() && matches!(i.snapshot.state, HostState::Running | HostState::Stopped | HostState::Held)
            }),
            _ => false,
        };
        if idle {
            let _ = self.manager(json!({"cmd": "mods_sync"}), MODS_SYNC).await;
        }
    }
}

/// A manager answer as an op result. A refusal is `{ok: false, error, why, detail?}` (lane C's `why` codes: `invalid`,
/// `not-found`, `exists`, `disk-full`, `busy`, `io-error`, and the owners that refuse a change: `host-folder-read-only`,
/// `modpack`, `kilnwarden`, `kiln`, `server`).
pub fn answer(cmd: &str, a: Value) -> OpResult {
    if a["ok"].as_bool() == Some(true) {
        return Ok(a);
    }
    let msg = a["error"].as_str().unwrap_or("the image's manager refused").to_string();
    if msg.starts_with("unknown command") {
        return Err(OpError::new(code::OP_FAILED, format!("this image's manager does not know {cmd}; update the image")).with_detail(json!({"why": "manager-too-old"})));
    }
    let why = a["why"].as_str();
    let c = match why {
        Some("invalid") => code::INVALID_ARGUMENT,
        Some("not-found") => code::NOT_FOUND,
        Some("exists") => code::CONFLICT,
        Some("disk-full") => code::DISK_FULL,
        Some("busy") => code::BUSY,
        Some("io-error") => code::OP_FAILED,
        Some(_) => code::REFUSED,
        None => match a["code"].as_str() {
            Some(c @ (code::REFUSED | code::NOT_FOUND | code::CONFLICT | code::BUSY | code::INVALID_ARGUMENT | code::DISK_FULL | code::TIMEOUT)) => c,
            _ => code::OP_FAILED,
        },
    };
    let mut e = OpError::new(c, msg);
    if let Some(w) = why {
        let mut d = json!({"why": w});
        if w == "disk-full" {
            d["need"] = a["detail"]["need"].clone();
            d["free"] = a["detail"]["free"].clone();
        }
        e = e.with_detail(d);
    }
    Err(e)
}

/// The kind folders `/data/mods` may hold sources in (`mods_sync.py` `EXPLICIT_KIND_SUBDIRS`): a source is one name
/// at its top, or one in these.
pub const KIND_SUBDIRS: &[&str] = &["kiln", "native", "plugins", "eml", "emf", "shroudforge", "flame", "shroudtopia", "enshwick", "set", "greeneye", "shroudlink", "ember"];

/// The game folder's own mod folders a kind folder may hold, as a package laid out as the game folder has them
/// unpacked into `/data/mods` (`mods_sync.py` `NESTED_KIND_ROOTS`): a source in one is `<kind>/<folder>/<name>`.
const NESTED_KIND_SUBDIRS: &[&str] = &["kiln/mods", "kiln/native", "kiln/plugins", "emf/mods", "ember/mods"];

/// The files that make a folder a mod of its own (`mods_sync.py` `MOD_MANIFESTS`): a kind folder with one is a source.
const MOD_MANIFESTS: &[&str] = &["kiln.mod.json", "kiln.native.json", "native.json", "pack.toml", "mod.json", "init.lua", "flame.json", "shroudtopia.json"];

fn has_mod_manifest(dir: &Path) -> bool {
    MOD_MANIFESTS.iter().any(|m| dir.join(m).is_file())
}

/// The sources below a folder of `/data/mods` (`.kiln-disabled`, `.kiln-removed/<stamp>`), as `srcRel`s (blocking).
pub fn sources_in(dir: &Path) -> Vec<String> {
    let mut out = Vec::new();
    let names = |d: &Path| -> Vec<(String, bool)> {
        let mut v: Vec<(String, bool)> = std::fs::read_dir(d)
            .into_iter()
            .flatten()
            .flatten()
            .filter_map(|e| {
                let n = e.file_name().into_string().ok()?;
                let t = e.file_type().ok()?;
                (!n.starts_with('.') && !t.is_symlink()).then_some((n, t.is_dir()))
            })
            .collect();
        v.sort();
        v
    };
    for (n, is_dir) in names(dir) {
        let kind = n.to_ascii_lowercase();
        if !(is_dir && KIND_SUBDIRS.contains(&kind.as_str()) && !has_mod_manifest(&dir.join(&n))) {
            out.push(n);
            continue;
        }
        for (m, sub_dir) in names(&dir.join(&n)) {
            let nested = format!("{kind}/{}", m.to_ascii_lowercase());
            if sub_dir && NESTED_KIND_SUBDIRS.contains(&nested.as_str()) && !has_mod_manifest(&dir.join(&n).join(&m)) {
                out.extend(names(&dir.join(&n).join(&m)).into_iter().map(|(leaf, _)| format!("{n}/{m}/{leaf}")));
            } else {
                out.push(format!("{n}/{m}"));
            }
        }
    }
    out
}

/// A unit's owner, from `mods_owner`.
struct Owner {
    origin: String,
    changeable: bool,
    why: Option<String>,
    disabled: bool,
}

/// The prefix of a switched-off `folder` unit in `host.mods` (it has no copy in the server folder):
/// `.kiln-disabled/<srcRel>`.
pub const DISABLED_UNIT: &str = ".kiln-disabled/";

/// A state name of `manager-state.json`.
pub fn parse_state(s: &str) -> Option<HostState> {
    Some(match s {
        "running" => HostState::Running,
        "stopped" => HostState::Stopped,
        "held" => HostState::Held,
        "starting" => HostState::Starting,
        "stopping" => HostState::Stopping,
        "updating" | "backing_up" | "restoring" => HostState::Updating,
        _ => return None,
    })
}

/// `manager-state.json` (or the `state` command's answer) as the host's state.
pub fn info_of(v: &Value) -> Option<HostInfo> {
    let mut state = parse_state(v["state"].as_str()?)?;
    let held = v["held"].as_bool().unwrap_or(state == HostState::Held);
    if held && state == HostState::Stopped {
        state = HostState::Held;
    }
    let mut i = HostInfo::new(state);
    i.snapshot.since = v["since"].as_str().map(str::to_string).or(i.snapshot.since);
    i.snapshot.held = held;
    i.snapshot.held_by = v["heldBy"].as_str().map(str::to_string);
    i.task = v["task"].as_str().map(str::to_string);
    i.stage = v["stage"].as_str().map(str::to_string);
    i.message = v["message"].as_str().map(str::to_string);
    i.last_exit = v.get("lastExit").cloned().unwrap_or(Value::Null);
    Some(i)
}

fn read_small(p: &Path) -> Option<Value> {
    use std::io::Read;
    let f = std::fs::File::open(p).ok()?;
    let mut buf = Vec::new();
    f.take(MAX_STATE_FILE + 1).read_to_end(&mut buf).ok()?;
    if buf.len() as u64 > MAX_STATE_FILE {
        return None;
    }
    serde_json::from_slice(&buf).ok()
}

/// Is `name` one of the image's backup archives (`enshrouded-kiln-<stamp>[-reason][.n].tar.(zst|gz)`)?
pub fn is_archive_name(name: &str) -> bool {
    super::check_name(name).is_ok()
        && name.starts_with("enshrouded-kiln-")
        && (name.ends_with(".tar.zst") || name.ends_with(".tar.gz"))
        && name.bytes().all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))
}

/// The image's backups, newest first (blocking).
pub fn list_backups(dir: &Path) -> Vec<Value> {
    let mut out = Vec::new();
    let Ok(rd) = std::fs::read_dir(dir) else { return out };
    for e in rd.flatten() {
        let Ok(name) = e.file_name().into_string() else { continue };
        if !is_archive_name(&name) || !e.file_type().is_ok_and(|t| t.is_file()) {
            continue;
        }
        let m = read_small(&dir.join(format!("{name}.manifest.json"))).unwrap_or(Value::Null);
        let bytes = m["sizeBytes"].as_u64().or_else(|| e.metadata().ok().map(|md| md.len()));
        // without a manifest: the stamp in the name
        let at = m["timestamp"].as_str().map(str::to_string).or_else(|| stamp_of(&name));
        out.push(json!({
            "name": name, "at": at, "reason": m["reason"], "gameBuild": m["gameBuild"], "kiln": m["kilnVersion"],
            "bytes": bytes, "sha256": m["sha256"],
        }));
    }
    out.sort_by(|a, b| b["at"].as_str().cmp(&a["at"].as_str()).then_with(|| b["name"].as_str().cmp(&a["name"].as_str())));
    out
}

/// `20261214T120000Z` of an archive name as RFC 3339.
fn stamp_of(name: &str) -> Option<String> {
    let s = name.strip_prefix("enshrouded-kiln-")?.get(..16)?;
    let b = s.as_bytes();
    (b[8] == b'T' && b[15] == b'Z' && s[..8].bytes().chain(s[9..15].bytes()).all(|c| c.is_ascii_digit()))
        .then(|| format!("{}-{}-{}T{}:{}:{}Z", &s[0..4], &s[4..6], &s[6..8], &s[9..11], &s[11..13], &s[13..15]))
}

/// The compression of an archive from its first bytes: `gz` or `zst`.
pub fn compression(head: &[u8]) -> Option<&'static str> {
    if head.starts_with(&[0x1f, 0x8b]) {
        Some("gz")
    } else if head.starts_with(&[0x28, 0xb5, 0x2f, 0xfd]) {
        Some("zst")
    } else {
        None
    }
}

/// The most entries a backup may hold; an archive with more is refused at import (a compressed archive of millions
/// of empty files is small, its listing is not).
pub const MAX_ENTRIES: usize = 100_000;
/// The most listing text read from `tar`; past it the listing stops and the archive is refused, so its size never
/// reaches the daemon's memory.
pub const MAX_LISTING: usize = 32 * 1024 * 1024;

/// One member of an archive's listing.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Member {
    /// `-` (a file) or `d` (a folder): nothing else is taken.
    pub kind: char,
    /// The relative path, without `.` or empty parts (`./savegame//x/` is `savegame/x`).
    pub path: String,
    pub size: u64,
}

/// One line of `tar -tv --numeric-owner --quoting-style=escape`: `<mode> <uid>/<gid> <size> <date> <time> <name>`.
/// Every field before the name has a fixed shape: with numeric owners no user or group name is printed (tar prints
/// those raw, so a name holding a line break could forge a line of its own), and an escaped name holds no line break
/// either. The name is what follows the time after one space, as tar printed it (see [`unescape`]).
fn parse_line(line: &str) -> Option<(char, u64, &str)> {
    let mut rest = line;
    let mut f = [""; 5];
    for slot in f.iter_mut() {
        rest = rest.trim_start_matches(' ');
        let end = rest.find(' ')?;
        *slot = &rest[..end];
        rest = &rest[end..];
    }
    let name = rest.strip_prefix(' ')?;
    let [mode, owner, size, date, time] = f;
    let digits = |s: &str| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit());
    let shaped = |s: &str, sep: u8, parts: usize| s.split(sep as char).count() == parts && s.split(sep as char).all(digits);
    let ok = mode.chars().count() == 10
        && owner.split_once('/').is_some_and(|(u, g)| digits(u) && digits(g))
        && digits(size)
        && shaped(date, b'-', 3)
        && (shaped(time, b':', 2) || shaped(time, b':', 3))
        && !name.is_empty();
    if !ok {
        return None;
    }
    Some((mode.chars().next()?, size.parse().ok()?, name))
}

/// A name as `--quoting-style=escape` printed it, in the C locale: `\\`, C escapes and octal bytes (`\303\251`
/// for "é"). `None` when it does not decode to UTF-8, or names a control character or a backslash (no backup holds
/// one, and Wine reads a backslash as a folder).
fn unescape(name: &str) -> Option<String> {
    let b = name.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] != b'\\' {
            out.push(b[i]);
            i += 1;
            continue;
        }
        let c = *b.get(i + 1)?;
        i += 2;
        match c {
            b'0'..=b'7' => {
                let mut v = u32::from(c - b'0');
                for _ in 0..2 {
                    match b.get(i).copied() {
                        Some(d @ b'0'..=b'7') => {
                            v = v * 8 + u32::from(d - b'0');
                            i += 1;
                        }
                        _ => break,
                    }
                }
                out.push(u8::try_from(v).ok()?);
            }
            b'\\' => out.push(b'\\'),
            b' ' | b':' | b'?' | b'"' | b'\'' => out.push(c),
            // \n, \t, \a...: a control character
            _ => return None,
        }
    }
    let s = String::from_utf8(out).ok()?;
    (!s.chars().any(|c| c.is_control() || c == '\\')).then_some(s)
}

/// The members of a tar listing ([`tar_list`]): files and folders only, relative paths without `..`, each named once,
/// at most [`MAX_ENTRIES`]. The folder the archive unpacks into (`./`) is not a member it may name: tar would give that
/// folder (the server's) the entry's mode.
pub fn listing_members(listing: &str) -> std::result::Result<Vec<Member>, String> {
    let mut out: Vec<Member> = Vec::new();
    let mut seen = std::collections::HashSet::new();
    for line in listing.lines().filter(|l| !l.is_empty()) {
        if !matches!(line.chars().next(), Some('-' | 'd')) {
            return Err("the archive holds a link or a special file".into());
        }
        let (kind, size, printed) = parse_line(line).ok_or_else(|| "tar listed an entry this check cannot read".to_string())?;
        if out.len() >= MAX_ENTRIES {
            return Err(format!("the archive holds more than {MAX_ENTRIES} entries"));
        }
        let name = unescape(printed).ok_or_else(|| format!("the archive holds a name with a control character or a backslash ({printed})"))?;
        if name.starts_with('/') {
            return Err(format!("the archive holds a path outside its folder ({name})"));
        }
        let parts: Vec<&str> = name.split('/').filter(|p| !p.is_empty() && *p != ".").collect();
        if parts.contains(&"..") {
            return Err(format!("the archive holds a path outside its folder ({name})"));
        }
        if parts.is_empty() {
            return Err("the archive names the folder it unpacks into (./); a backup holds only its own folders".into());
        }
        let path = parts.join("/");
        if !seen.insert(path.clone()) {
            return Err(format!("the archive names {path} twice"));
        }
        out.push(Member { kind, path, size });
    }
    if out.is_empty() {
        return Err("the archive is empty".into());
    }
    Ok(out)
}

/// A backup's layout, the image's and kilnctl's own: the save folder (by its name: `saveDirectory`'s last part) and
/// `kiln/data`, each a folder. Both restores unpack into the save folder's parent, the server folder as a rule, so
/// anything else in an imported archive (`enshrouded_server.json`, `dinput8.dll`, `kiln/...`, the `kiln` folder's own
/// entry, whose mode tar would give the folder) would land on the server's own files.
pub fn check_layout(members: &[Member], save: &str) -> std::result::Result<(), String> {
    for m in members {
        let p = m.path.as_str();
        let in_save = p.split('/').next() == Some(save) && save != "kiln";
        if !(in_save || p == "kiln/data" || p.starts_with("kiln/data/")) {
            return Err(format!("the archive holds {p}: a backup holds only {save}/ (the save folder) and kiln/data/"));
        }
        if (p == save || p == "kiln/data") && m.kind != 'd' {
            return Err(format!("the archive holds {p} as a file; it is a folder"));
        }
    }
    Ok(())
}

/// The save folder's name (`saveDirectory`'s last part; `savegame` when the server has no settings file yet).
pub fn save_name(save_dir: Option<&Path>) -> String {
    save_dir.and_then(|p| p.file_name()).and_then(|n| n.to_str()).filter(|n| !n.is_empty()).unwrap_or("savegame").to_string()
}

/// Lists a tar archive with the system's `tar` (blocking; at most 10 minutes and [`MAX_LISTING`] of text). Numeric
/// owners and escaped names ([`parse_line`]), whatever `TAR_OPTIONS` says.
fn tar_list(path: &Path, comp: &str) -> std::result::Result<String, String> {
    let mut cmd = std::process::Command::new("tar");
    cmd.arg(if comp == "zst" { "--zstd" } else { "-z" }).args(["--numeric-owner", "--quoting-style=escape", "-tvf"]).arg(path);
    cmd.env_remove("TAR_OPTIONS").env("LC_ALL", "C");
    cmd.stdout(std::process::Stdio::piped()).stderr(std::process::Stdio::null()).stdin(std::process::Stdio::null());
    let (out, cut) = run_capped(cmd, Duration::from_secs(600), Some(MAX_LISTING)).map_err(|e| format!("tar cannot read it: {e}"))?;
    if cut {
        return Err(format!("its listing is over {} MiB: more entries than a backup holds", MAX_LISTING >> 20));
    }
    if !out.status.success() {
        return Err(format!("tar cannot read it (not a .tar.{comp} archive)"));
    }
    String::from_utf8(out.stdout).map_err(|_| "tar listed names that are not UTF-8".into())
}

/// What [`check_archive`] found.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Archive {
    /// The top-level names (the manifest's `paths`).
    pub top: Vec<String>,
    /// The bytes of its files: what a restore writes.
    pub unpacked: u64,
}

/// An archive a client uploaded as a backup, checked as a restore would unpack it (blocking): a tar (`comp`: `gz` or
/// `zst`) of files and folders only, in the save folder `save` and `kiln/data` ([`listing_members`],
/// [`check_layout`]).
pub fn check_archive(path: &Path, comp: &str, save: &str) -> std::result::Result<Archive, String> {
    let members = listing_members(&tar_list(path, comp)?)?;
    check_layout(&members, save)?;
    let mut top: Vec<String> = Vec::new();
    for m in &members {
        let first = m.path.split('/').next().unwrap_or("");
        if !top.iter().any(|t| t == first) {
            top.push(first.to_string());
        }
    }
    let unpacked = members.iter().filter(|m| m.kind == '-').fold(0u64, |n, m| n.saturating_add(m.size));
    Ok(Archive { top, unpacked })
}

/// Checks an upload as a backup of this server ([`check_archive`]) and that its files fit where a restore writes them
/// (`unpack_to`, the save folder's parent) under the disk guard (blocking).
pub fn check_backup_upload(ctx: &OpCtx, upload: &UploadFile, comp: &str, save: &str, unpack_to: &Path) -> std::result::Result<Archive, OpError> {
    let a = check_archive(&upload.path, comp, save).map_err(|e| OpError::new(code::INVALID_ARGUMENT, e))?;
    let dir = jail::open_dir_handle(unpack_to).map_err(|e| OpError::new(code::OP_FAILED, format!("the server folder cannot be opened: {}", e.kind())))?;
    ctx.disk_guard().check(&dir, a.unpacked).map_err(|e| {
        let mut oe = OpError::from(e);
        oe.message = format!("this backup unpacks to {} bytes, more than a restore could write: {}", a.unpacked, oe.message);
        oe
    })?;
    Ok(a)
}

/// Runs a program to its end, killed after `within` (blocking).
pub fn run_bounded(cmd: std::process::Command, within: Duration) -> std::io::Result<std::process::Output> {
    run_capped(cmd, within, None).map(|(o, _)| o)
}

/// [`run_bounded`], reading at most `max_out` bytes of what it prints: past that the pipe is closed (the program ends
/// on it) and the answer says `true`.
pub fn run_capped(mut cmd: std::process::Command, within: Duration, max_out: Option<usize>) -> std::io::Result<(std::process::Output, bool)> {
    // ETXTBSY: a program written a moment ago while another thread forked (it holds the write handle for an instant)
    let mut tries = 0;
    let mut child = loop {
        match cmd.spawn() {
            Err(e) if e.raw_os_error() == Some(26) && tries < 20 => {
                tries += 1;
                std::thread::sleep(Duration::from_millis(25));
            }
            r => break r?,
        }
    };
    let stdout = child.stdout.take();
    let reader = std::thread::spawn(move || {
        use std::io::Read;
        let mut buf = Vec::new();
        let mut cut = false;
        if let Some(mut s) = stdout {
            match max_out {
                Some(max) => {
                    let _ = (&mut s).take(max as u64 + 1).read_to_end(&mut buf);
                    if buf.len() > max {
                        buf.truncate(max);
                        cut = true;
                    }
                }
                None => {
                    let _ = s.read_to_end(&mut buf);
                }
            }
        }
        (buf, cut)
    });
    let end = std::time::Instant::now() + within;
    let status = loop {
        if let Some(st) = child.try_wait()? {
            break st;
        }
        if std::time::Instant::now() >= end {
            let _ = child.kill();
            let _ = child.wait();
            return Err(std::io::Error::new(std::io::ErrorKind::TimedOut, "it did not finish in time"));
        }
        std::thread::sleep(Duration::from_millis(50));
    };
    let (stdout, cut) = reader.join().unwrap_or_default();
    Ok((std::process::Output { status, stdout, stderr: Vec::new() }, cut))
}

/// `host.backup_import` for the image's layout: the archive is checked ([`check_backup_upload`]: gzip or zstd tar,
/// regular files and folders, relative paths, only the save folder `save` and `kiln/data`, room to unpack it in
/// `unpack_to`), then written beside the others with a manifest (blocking).
pub fn import_backup(ctx: &OpCtx, upload: &UploadFile, name: Option<&str>, existing: &[Value], save: &str, unpack_to: &Path) -> OpResult {
    let mut head = [0u8; 4];
    {
        use std::io::Read;
        let mut f = std::fs::File::open(&upload.path).map_err(|e| OpError::new(code::OP_FAILED, format!("the upload cannot be read: {e}")))?;
        let n = f.read(&mut head).unwrap_or(0);
        if n < 2 {
            return Err(OpError::new(code::INVALID_ARGUMENT, "the upload is not a backup archive"));
        }
    }
    let comp = compression(&head).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "the upload is not a .tar.gz or .tar.zst archive"))?;
    let top = check_backup_upload(ctx, upload, comp, save, unpack_to)?.top;
    let taken = |n: &str| existing.iter().any(|b| b["name"].as_str() == Some(n));
    let name = match name {
        Some(n) if is_archive_name(n) && n.ends_with(&format!(".tar.{comp}")) && !taken(n) => n.to_string(),
        Some(n) if taken(n) => return Err(OpError::new(code::CONFLICT, format!("a backup {n} is there already"))),
        _ => {
            let stamp = crate::util::ts_compact(crate::util::now_unix());
            let mut n = format!("enshrouded-kiln-{stamp}-import.tar.{comp}");
            let mut i = 1;
            while taken(&n) {
                i += 1;
                n = format!("enshrouded-kiln-{stamp}-import.{i}.tar.{comp}");
            }
            n
        }
    };
    let j = ctx.jail(Area::Backups, None)?;
    let guard = ctx.disk_guard();
    let mut f = std::fs::File::open(&upload.path).map_err(|e| OpError::new(code::OP_FAILED, format!("the upload cannot be read: {e}")))?;
    let w = j.write(&name, &mut f, upload.bytes, &guard, false).map_err(OpError::from)?;
    let manifest = json!({
        "format": 1, "timestamp": crate::util::now_rfc3339(), "reason": "import", "archive": name,
        "sizeBytes": w.bytes, "sha256": w.sha256, "gameBuild": null, "exeSha256": null, "kilnVersion": null, "paths": top,
        "imported": true,
    });
    let text = serde_json::to_vec_pretty(&manifest).map_err(|e| OpError::new(code::INTERNAL, e.to_string()))?;
    if let Err(e) = j.write(&format!("{name}.manifest.json"), &mut text.as_slice(), text.len() as u64, &guard, false) {
        let _ = std::fs::remove_file(j.root().join(&name));
        return Err(OpError::from(e));
    }
    Ok(json!({"backup": {"name": name, "bytes": w.bytes, "sha256": w.sha256, "paths": top}}))
}

/// Deletes a listed backup and its manifest (blocking).
pub fn delete_backup(dir: &Path, name: &str, listed: &[Value]) -> OpResult {
    if !listed.iter().any(|b| b["name"].as_str() == Some(name)) {
        return Err(OpError::new(code::NOT_FOUND, format!("no backup {name:?}")));
    }
    super::check_name(name)?;
    let p = dir.join(name);
    if !std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_file()) {
        return Err(OpError::new(code::NOT_FOUND, format!("no backup {name:?}")));
    }
    std::fs::remove_file(&p).map_err(|e| OpError::new(code::OP_FAILED, format!("deleting {name}: {e}")))?;
    let _ = std::fs::remove_file(dir.join(format!("{name}.manifest.json")));
    Ok(json!({"deleted": name}))
}

/// The game's log folder: `logDirectory` of `enshrouded_server.json` while it stays inside the server folder, else
/// `logs` (a viewer reads this area).
pub fn game_log_dir(server: &Path, prefix: Option<&Path>) -> PathBuf {
    let rel = crate::server::game::read_config(&server.join(crate::server::game::CONFIG)).map(|c| c.log_dir).unwrap_or_else(|_| "./logs".into());
    let pfx = prefix.map(Path::to_path_buf).unwrap_or_default();
    let p = crate::server::game::host_path(server, &pfx, &rel);
    let inside = match (p.canonicalize(), server.canonicalize()) {
        (Ok(a), Ok(b)) => a.starts_with(&b),
        _ => false,
    };
    if inside { p } else { server.join("logs") }
}

async fn blocking<T: Send + 'static>(f: impl FnOnce() -> T + Send + 'static) -> std::result::Result<T, OpError> {
    tokio::task::spawn_blocking(f).await.map_err(|_| OpError::new(code::INTERNAL, "the operation stopped unexpectedly"))
}

impl Backend for Docker {
    fn kind(&self) -> &'static str {
        "docker"
    }

    fn server_dir(&self) -> &Path {
        &self.paths.server
    }

    fn prefix(&self) -> Option<&Path> {
        Some(&self.paths.prefix)
    }

    fn log_file(&self, folder: &str) -> Option<LogFile> {
        let (root, file) = match folder {
            "game" => (game_log_dir(&self.paths.server, Some(&self.paths.prefix)), crate::server::game::LOG.to_string()),
            "kiln" => (self.paths.server.join("kiln").join("logs"), "kiln.log".to_string()),
            "manager" => (self.paths.state.join("logs"), "manager.log".to_string()),
            _ => return None,
        };
        Some(LogFile { root, file })
    }

    fn area_root(&self, area: Area, sub: Option<&str>) -> Option<PathBuf> {
        match area {
            Area::Mods => Some(self.paths.server.join("kiln").join("mods")),
            Area::Config => Some(self.paths.server.join("kiln").join("config")),
            Area::Saves => {
                let cfg = crate::server::game::read_config(&self.paths.server.join(crate::server::game::CONFIG)).ok()?;
                Some(crate::server::game::host_path(&self.paths.server, &self.paths.prefix, &cfg.save_dir))
            }
            Area::Backups => Some(self.paths.backups.clone()),
            Area::Logs => self.log_file(sub?).map(|l| l.root),
        }
    }

    fn poll(&self) -> BoxFut<'_, HostInfo> {
        Box::pin(async move {
            let file = self.paths.state_file();
            if let Ok(Some(v)) = blocking(move || read_small(&file)).await
                && let Some(i) = info_of(&v)
            {
                return i;
            }
            match self.manager(json!({"cmd": "state"}), Duration::from_secs(3)).await {
                Ok(v) => info_of(&v).unwrap_or_else(|| HostInfo::new(HostState::Stopped)),
                Err(_) => {
                    let mut i = HostInfo::new(HostState::Stopped);
                    i.message = Some("the image's manager does not answer".into());
                    i
                }
            }
        })
    }

    fn start(&self, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(self.manager(json!({"cmd": "start", "by": by}), LONG))
    }

    fn stop(&self, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(self.manager(json!({"cmd": "stop", "by": by, "hold": true}), LONG))
    }

    fn restart_down(&self, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(self.manager(json!({"cmd": "restart", "by": by}), LONG))
    }

    fn update(&self, dry_run: bool, by: String) -> BoxFut<'_, TaskEnd> {
        Box::pin(async move {
            match self.manager(json!({"cmd": "update", "dryRun": dry_run, "by": by}), LONG).await {
                Ok(a) => match held_update(&a) {
                    Some(why) => TaskEnd::Held(a, why),
                    None => TaskEnd::Done(a),
                },
                r => r.into(),
            }
        })
    }

    fn backups(&self) -> std::result::Result<Vec<Value>, OpError> {
        Ok(list_backups(&self.paths.backups))
    }

    fn backup_create(&self, reason: String, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(self.manager(json!({"cmd": "backup", "reason": reason, "by": by}), LONG))
    }

    fn backup_restore(&self, name: String, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(self.manager(json!({"cmd": "restore", "name": name, "by": by}), LONG))
    }

    fn backup_import(&self, ctx: OpCtx, upload: UploadFile, name: Option<String>) -> BoxFut<'_, OpResult> {
        let dir = self.paths.backups.clone();
        let save_dir = self.area_root(Area::Saves, None);
        let save = save_name(save_dir.as_deref());
        // a restore unpacks into the save folder's parent (the server folder as a rule) and the server folder
        let unpack_to = save_dir.as_deref().and_then(Path::parent).filter(|p| p.is_dir()).map(Path::to_path_buf).unwrap_or_else(|| self.paths.server.clone());
        blocking(move || {
            let existing = list_backups(&dir);
            import_backup(&ctx, &upload, name.as_deref(), &existing, &save, &unpack_to)
        }).map_flat()
    }

    fn backup_delete(&self, name: String) -> BoxFut<'_, OpResult> {
        let dir = self.paths.backups.clone();
        blocking(move || {
            let listed = list_backups(&dir);
            delete_backup(&dir, &name, &listed)
        }).map_flat()
    }

    fn mods(&self) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            self.sync_mods_folder().await;
            let inst = self.instance.clone();
            let list = blocking(move || local::list(&inst)).await??;
            let mut out = Vec::with_capacity(list.len());
            for m in &list {
                let unit = local::unit_of(m);
                let (origin, changeable, why) = match self.owner_of_mod(&unit).await {
                    Ok(o) => (o.origin, o.changeable, o.why),
                    Err(e) if e.detail.as_ref().is_some_and(|d| d["why"] == "manager-too-old") => ("server".into(), true, None),
                    Err(_) => ("unknown".into(), false, Some("manager-unavailable".into())),
                };
                let server = self.paths.server.clone();
                let m = m.clone();
                out.push(blocking(move || local::entry(&server, &m, &origin, changeable, why.as_deref())).await?);
            }
            // switched-off sources of /data/mods: no copy in the server folder, so listed from the source
            let disabled_dir = self.paths.mods.join(".kiln-disabled");
            let read_only = !writable(&self.paths.mods);
            let off = blocking(move || sources_in(&disabled_dir)).await?;
            for src in off {
                let name = src.rsplit('/').next().unwrap_or(&src).to_string();
                let mut e = json!({
                    "unit": format!("{DISABLED_UNIT}{src}"), "id": name, "name": name, "version": null, "kind": null, "enabled": false,
                    "origin": "folder", "changeable": !read_only, "sha256": null, "bytes": null,
                });
                if read_only {
                    e["why"] = json!("host-folder-read-only");
                }
                out.push(e);
            }
            Ok(json!({"mods": out}))
        })
    }

    fn mods_add(&self, _ctx: OpCtx, upload: UploadFile, name: String, consent: local::Consent, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            // the manager copies the upload into /data/mods (or refuses); the upload is ours, deleted after its answer
            let r = self.change(json!({"cmd": "mods_change", "action": "put", "upload": upload.path, "name": name, "by": by})).await;
            match r {
                // the unit is one placed in the server folder (origin `server`): replaced there, with the launcher's
                // local add (the old one goes to the server's mod backups); the manager never changes those
                Err(e) if e.detail.as_ref().is_some_and(|d| d["why"] == "server") => {
                    let dirs = self.data_dirs();
                    let si = self.instance.clone();
                    blocking(move || {
                        let named = local::named_upload(&upload, &name)?;
                        local::add_path(&dirs, &si, &named.path, consent)
                    })
                    .await?
                }
                r => {
                    drop(upload);
                    r.map(|mut a| {
                        a["nextStart"] = json!(true);
                        a
                    })
                }
            }
        })
    }

    fn mods_remove(&self, unit: String, consent: local::Consent, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            let Owner { origin, changeable, why, .. } = self.owner_of_mod(&unit).await?;
            match origin.as_str() {
                "folder" if changeable => self.change(json!({"cmd": "mods_change", "action": "remove", "dest": unit, "by": by})).await,
                "server" => {
                    let inst = self.instance.clone();
                    let dirs = self.data_dirs();
                    blocking(move || local::remove(&dirs, &inst, &unit, consent)).await?
                }
                _ => Err(refused(&unit, &origin, why)),
            }
        })
    }

    fn mods_set_enabled(&self, unit: String, on: bool, consent: local::Consent, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            // a switched-off source: on goes back through the manager
            if let Some(src) = unit.strip_prefix(DISABLED_UNIT) {
                jail::check_rel(src).map_err(OpError::from)?;
                if !on {
                    return Ok(json!({"unit": unit, "enabled": false, "changed": false}));
                }
                return self.change(json!({"cmd": "mods_change", "action": "enable", "src": src, "by": by})).await;
            }
            let Owner { origin, changeable, why, disabled } = self.owner_of_mod(&unit).await?;
            match origin.as_str() {
                "folder" if changeable => match (on, disabled) {
                    (true, true) => self.change(json!({"cmd": "mods_change", "action": "enable", "dest": unit, "by": by})).await,
                    (false, false) => self.change(json!({"cmd": "mods_change", "action": "disable", "dest": unit, "by": by})).await,
                    _ => Ok(json!({"unit": unit, "enabled": on, "changed": false})),
                },
                "server" => {
                    let inst = self.instance.clone();
                    blocking(move || local::set_enabled(&inst, &unit, on, consent)).await?
                }
                _ => Err(refused(&unit, &origin, why)),
            }
        })
    }

    fn mods_removed(&self) -> BoxFut<'_, OpResult> {
        let dirs = self.data_dirs();
        let inst = self.instance.clone();
        let kept = self.paths.mods.join(".kiln-removed");
        blocking(move || {
            let mut out = local::removed_list(&dirs, &inst)?;
            // the manager's: /data/mods/.kiln-removed/<stamp>/<srcRel>, put back by that name
            for s in std::fs::read_dir(&kept).into_iter().flatten().flatten() {
                let Ok(stamp) = s.file_name().into_string() else { continue };
                if stamp.starts_with('.') || !s.file_type().is_ok_and(|t| t.is_dir()) {
                    continue;
                }
                for src in sources_in(&s.path()) {
                    out.push(json!({"name": format!("{stamp}/{src}"), "unit": src, "at": stamp, "from": "folder"}));
                }
            }
            Ok(json!({"removed": out}))
        }).map_flat()
    }

    fn mods_put_back(&self, name: String, by: String) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            if name.contains('/') {
                return self.change(json!({"cmd": "mods_change", "action": "put_back", "name": name, "by": by})).await;
            }
            let dirs = self.data_dirs();
            let inst = self.instance.clone();
            blocking(move || local::put_back(&dirs, &inst, &name)).await?
        })
    }

    fn settings_locks(&self) -> BoxFut<'_, std::result::Result<(String, Vec<String>), OpError>> {
        Box::pin(async move {
            let a = self.manager(json!({"cmd": "settings_locks"}), QUICK).await?;
            let mode = a["mode"].as_str().unwrap_or("merge").to_string();
            let locked = a["locked"].as_array().map(|l| l.iter().filter_map(|v| v.as_str().map(str::to_string)).collect()).unwrap_or_default();
            Ok((mode, locked))
        })
    }

    fn settings_sources(&self, mode: &str) -> Vec<PathBuf> {
        if mode == "file" { vec![self.paths.config.clone()] } else { Vec::new() }
    }

    fn config_owner(&self, file: String) -> BoxFut<'_, std::result::Result<ConfigOwner, OpError>> {
        Box::pin(async move {
            // the manager names files relative to the server folder
            let a = self.manager(json!({"cmd": "config_owner", "file": format!("kiln/config/{file}")}), QUICK).await?;
            let origin = a["origin"].as_str().unwrap_or("server").to_string();
            let changeable = a["writable"].as_bool().unwrap_or(true);
            let src = match (origin.as_str(), a["srcRel"].as_str()) {
                // `src` is the same file as an absolute path; the jail opens it from /data/config
                ("config", Some(rel)) if jail::check_rel(rel).is_ok() => Some((self.paths.config.clone(), rel.to_string())),
                ("config", _) => return Err(OpError::new(code::OP_FAILED, format!("the image's manager named no source for {file}"))),
                _ => None,
            };
            let why = a["why"].as_str().map(str::to_string).or_else(|| (!changeable).then(|| "host-folder-read-only".into()));
            Ok(ConfigOwner { origin, changeable, why, src })
        })
    }

    fn image(&self) -> Value {
        self.image.clone()
    }
}

fn refused(unit: &str, origin: &str, why: Option<String>) -> OpError {
    let why = why.unwrap_or_else(|| match origin {
        "folder" => "host-folder-read-only".into(),
        // lane C's why codes name the owner: modpack, kilnwarden, kiln
        o => o.to_string(),
    });
    OpError::new(code::REFUSED, format!("{unit} cannot be changed here ({why})")).with_detail(json!({"origin": origin, "why": why}))
}

/// `Result<OpResult, OpError>` from a blocking call, flattened.
trait MapFlat {
    fn map_flat(self) -> BoxFut<'static, OpResult>;
}

impl<F: std::future::Future<Output = std::result::Result<OpResult, OpError>> + Send + 'static> MapFlat for F {
    fn map_flat(self) -> BoxFut<'static, OpResult> {
        Box::pin(async move { self.await? })
    }
}

#[cfg(test)]
mod tests;
