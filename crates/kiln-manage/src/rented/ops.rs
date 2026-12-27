//! What the launcher does with a rented server, one connection per call: read its Kiln and mods, plan a change (add,
//! remove, switch, restore a backup), write a confirmed plan, or drop it. The Mods page's own code does the work on the
//! mirror ([`crate::server::control`], [`crate::server::add`]); this module only moves files and keeps the backups.

use super::mend;
use super::mirror::{self, Layout, PullReport};
use super::path::RPath;
use super::plan::{self, Change, Plan};
use super::push;
use super::transport::Session;
use super::{RentedSpec, Secret};
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::server::instance::{InstanceKind, ServerInstance, ServerRunner};
use crate::server::ServerMod;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

/// Opens the connection a spec names.
pub fn open(spec: &RentedSpec, secret: &Secret) -> Result<Session> {
    spec.validate()?;
    let t: Box<dyn super::transport::Transport> = match spec.protocol {
        super::Protocol::Sftp => Box::new(super::sftp::Sftp::connect(spec, secret)?),
        _ => Box::new(super::ftp::Ftp::connect(spec, secret)?),
    };
    Ok(Session::new(t, spec.limit_kib))
}

/// The mirror as a server folder for the Mods page's code (nothing runs there: the rented runner has no process).
pub fn mirror_instance(id: &str, layout: &Layout) -> ServerInstance {
    let mut s = crate::server::rented::instance(id, id);
    s.kind = InstanceKind::Local;
    s.dir = Some(layout.mirror());
    s.runner = ServerRunner::Rented;
    s
}

/// Kiln on the server, from its receipt.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct KilnThere {
    pub version: String,
    pub components: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub installer: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub updated: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RentedStatus {
    pub id: String,
    /// `sftp://user@host:port/dir`
    pub connection: String,
    /// None: no receipt (no Kiln, or one unzipped by hand: see `loader`).
    pub kiln: Option<KilnThere>,
    /// Whose dinput8.dll the game folder has (`kiln`, `shroudforge`, ..., `none`).
    pub loader: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub loader_version: Option<String>,
    pub mods: Vec<ServerMod>,
    /// When Kiln last booted there (kiln/state/boot.json), and its version then.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_boot: Option<String>,
    /// Kilnwarden's version when it is installed (live control in a browser).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kilnwarden: Option<String>,
    /// Kilnwarden's own address on the internet (its launcher-endpoint.json `public`), when it has one: an https URL.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kilnwarden_url: Option<String>,
    pub pulled: PullReport,
    /// Parked files the host kept in use: deleted at the next change.
    #[serde(default)]
    pub leftovers: Vec<String>,
}

/// One server's state on this PC, the lock held.
struct Here {
    id: String,
    layout: Layout,
    _lock: crate::util::LockedFile,
}

impl Here {
    fn new(_dirs: &DataDirs, id: &str, layout: Layout) -> Result<Here> {
        let lock = layout.lock()?;
        Ok(Here { id: id.to_string(), layout, _lock: lock })
    }
    fn base(&self) -> PathBuf {
        self.layout.plan().join("base")
    }
    fn plan_file(&self) -> PathBuf {
        self.layout.plan().join("plan.json")
    }
    /// A plan nobody confirmed: the mirror goes back to the host's state.
    fn discard(&self) -> Result<()> {
        let base = self.base();
        if base.is_dir() {
            let m = self.layout.mirror();
            if m.exists() {
                std::fs::remove_dir_all(&m).map_err(crate::util::io_at(&m, "replacing"))?;
            }
            std::fs::rename(&base, &m).map_err(crate::util::io_at(&base, "restoring"))?;
        }
        let p = self.layout.plan();
        if p.exists() {
            std::fs::remove_dir_all(&p).map_err(crate::util::io_at(&p, "deleting"))?;
        }
        Ok(())
    }
    /// Connected and current: an interrupted push finished or put back, a waiting plan dropped, the mirror pulled.
    fn ready(&self, s: &mut Session, progress: &mut dyn Progress) -> Result<PullReport> {
        self.ready_listing(s, progress).map(|(r, _)| r)
    }
    fn ready_listing(&self, s: &mut Session, progress: &mut dyn Progress) -> Result<(PullReport, mirror::Listing)> {
        push::recover(s, &self.layout, progress)?;
        self.discard()?;
        mirror::pull_listing(s, &self.layout, &[], progress)
    }
    fn instance(&self) -> ServerInstance {
        mirror_instance(&self.id, &self.layout)
    }
}

fn leftovers(layout: &Layout) -> Vec<String> {
    crate::util::read_json::<push::Leftovers>(&layout.root.join("leftovers.json")).ok().flatten().map(|l| l.paths).unwrap_or_default()
}

/// The status from the mirror as it is now (after a pull).
pub(crate) fn status_after(id: &str, spec: &RentedSpec, layout: &Layout, pulled: PullReport) -> Result<RentedStatus> {
    status_of(id, spec, layout, pulled)
}

fn status_of(id: &str, spec: &RentedSpec, layout: &Layout, pulled: PullReport) -> Result<RentedStatus> {
    let m = layout.mirror();
    let receipt = crate::install::read_receipt(&m).ok().flatten();
    let class = crate::pe::classify_proxy(&m.join(super::transport::PROXY))?;
    let mods = crate::server::control::mods(&mirror_instance(id, layout))?;
    let kilnwarden = mods.iter().find(|x| x.id == "kilnwarden" || x.folder == "kilnwarden").map(|x| x.version.clone().unwrap_or_default());
    let boot = crate::state::read_boot(&m).ok().flatten();
    // the host's file: only a plain https address is passed on, as a link the player opens
    let kilnwarden_url = crate::util::read_json::<serde_json::Value>(&m.join("kiln/data/kilnwarden/launcher-endpoint.json")).ok().flatten()
        .and_then(|v| v.get("public").and_then(|p| p.as_str()).map(String::from))
        .filter(|u| u.starts_with("https://") && u.len() < 512 && !u.chars().any(|c| c.is_whitespace() || c.is_control() || "<>\"'`".contains(c)))
        .filter(|_| kilnwarden.is_some());
    Ok(RentedStatus {
        id: id.into(),
        connection: spec.describe(),
        kiln: receipt.map(|r| KilnThere { version: r.runtime.version, components: r.runtime.components, installer: r.installer, updated: r.updated.or(Some(r.installed)) }),
        loader: serde_json::to_value(class.kind).ok().and_then(|v| v.as_str().map(String::from)).unwrap_or_else(|| "unknown".into()),
        loader_version: class.version,
        mods,
        last_boot: boot.map(|b| format!("{} (Kiln {})", b.written, b.kiln)),
        kilnwarden,
        kilnwarden_url,
        pulled,
        leftovers: leftovers(layout),
    })
}

/// The game folder proven by Kiln itself, for hosts whose login hides enshrouded_server.exe (G-Portal, 12-06): Kiln
/// running inside a game process writes `kiln/state/boot.json` beside that process's own .exe only
/// (native/core/src/common.cpp init_paths), with the side and the .exe's name. A server's start there proves the folder
/// as the .exe would; a receipt does not (a rented install writes one without checking the folder), nor a client's start.
fn server_started_here(s: &mut Session) -> Result<bool> {
    #[derive(Deserialize)]
    struct Exe {
        name: Option<String>,
    }
    #[derive(Deserialize)]
    struct Boot {
        side: crate::manifest::RunSide,
        exe: Option<Exe>,
    }
    let bytes = match s.read(&RPath::new(crate::paths::game::BOOT_JSON)?, 1 << 20) {
        Ok(Some(b)) => b,
        Ok(None) => return Ok(false),
        Err(e) if e.code == ErrorCode::Canceled => return Err(e),
        // Missing, unreadable, not a plain file, or too large: none proves this is the game folder.
        Err(_) => return Ok(false),
    };
    Ok(serde_json::from_slice::<Boot>(&bytes).is_ok_and(|b| {
        b.side == crate::manifest::RunSide::Server
            && b.exe.and_then(|e| e.name).is_none_or(|n| n.eq_ignore_ascii_case(crate::game::SERVER_EXE))
    }))
}

/// Reads the server's Kiln and mods (a pull of the mirror).
pub fn status(dirs: &DataDirs, id: &str, spec: &RentedSpec, secret: &Secret, progress: &mut dyn Progress) -> Result<RentedStatus> {
    status_at(dirs, id, spec, Layout::of(id)?, &mut open(spec, secret)?, progress)
}

pub fn status_at(dirs: &DataDirs, id: &str, spec: &RentedSpec, layout: Layout, s: &mut Session, progress: &mut dyn Progress) -> Result<RentedStatus> {
    let here = Here::new(dirs, id, layout)?;
    if spec.protocol.is_ftp() {
        // Before recovery or a pull can change the mirror, distinguish this required path
        // from the optional mod folders. Do not download the server executable.
        let folder = if spec.dir.is_empty() { "(login folder)" } else { &spec.dir };
        let entries = s.list(&RPath::root())?.ok_or_else(|| Error::not_found(format!("Game folder {folder} was not found on the server.")))?;
        let exe = entries.iter().any(|e| e.kind == super::transport::Kind::File && e.name.eq_ignore_ascii_case(crate::game::SERVER_EXE));
        if !exe && !server_started_here(s)? {
            return Err(Error::not_found(format!(
                "Game folder {folder} shows neither {} nor Kiln's record of a server start there ({}). Check the folder in your host's file manager.",
                crate::game::SERVER_EXE, crate::paths::game::BOOT_JSON)));
        }
    }
    let pulled = here.ready(s, progress)?;
    status_of(id, spec, &here.layout, pulled)
}

/// A change the player asks for.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", tag = "kind")]
pub enum Request {
    /// Library entries to install or update (the Mods page's "Add" and a drop's confirmed entries).
    Add { entries: Vec<LibraryRef> },
    /// One mod folder off the server (a copy is kept in the backup).
    Remove { folder: String },
    /// (0.2.0-dev.32.25) `options`: the player's yes (server::manage::switch: off for a mod that changes skill costs, on
    /// for one that changes characters when players join).
    Enable {
        folder: String,
        enabled: bool,
        #[serde(default)]
        options: crate::server::manage::SwitchOptions,
    },
    /// A backup of an earlier change put back.
    Restore { backup: String },
    /// (0.2.0-dev.32.25) The Mods page's change of several mods at once (a multi-select removal, "Match a profile"):
    /// `remove` first, then `add` installed or updated. `replaceByHand`: the player said yes to replacing copies put
    /// there by hand (server::add::AddOptions). Every copy that goes is in the change's backup.
    Change {
        #[serde(default)]
        add: Vec<LibraryRef>,
        #[serde(default)]
        remove: Vec<crate::server::manage::ModTarget>,
        #[serde(default, rename = "replaceByHand")]
        replace_by_hand: bool,
        /// Remove copies put there by hand and mods that change skill costs; add mods that change characters when
        /// players join (server::manage::RemoveOptions, server::add::AddOptions: the player said yes).
        #[serde(default, rename = "removeOptions")]
        remove_options: crate::server::manage::RemoveOptions,
        #[serde(default, rename = "changesCharacters")]
        changes_characters: bool,
    },
}

/// Where a kind's mods sit on a server: refused for a rented one unless it is a tracked container inside kiln/, mods/ or emf/mods/.
fn rented_kind_ok(kind: ModKind, mirror: &Path) -> Result<()> {
    let root = match kind {
        ModKind::Kiln | ModKind::Native => return Ok(()),
        k if crate::server::control::is_server_engine(k) => crate::engine_mods::server_root(k, mirror),
        _ => None,
    };
    let ok = root.as_deref()
        .and_then(|r| RPath::of_local(mirror, r).ok())
        .is_some_and(|r| (r.as_str() == "emf/mods" || super::transport::may_write(&r, false))
            && plan::CONTAINERS.iter().any(|(c, _)| *c == r.as_str()));
    if ok {
        Ok(())
    } else {
        Err(Error::new(ErrorCode::Refused, format!("{} mods go outside kiln/, mods/ and emf/mods/, where the launcher does not write on a rented server: put them there by hand", kind.as_str())))
    }
}

fn title_of(req: &Request, dirs: &DataDirs) -> String {
    match req {
        Request::Add { entries } => {
            let names: Vec<String> = entries.iter().map(|r| {
                let n = crate::library::record(dirs, r).ok().and_then(|rec| rec.name).unwrap_or_else(|| r.id.clone());
                format!("{n} {}", r.version)
            }).collect();
            format!("Add {}", names.join(", "))
        }
        Request::Remove { folder } => format!("Remove {folder}"),
        Request::Enable { folder, enabled: true, .. } => format!("Switch {folder} on"),
        Request::Enable { folder, enabled: false, .. } => format!("Switch {folder} off"),
        Request::Restore { backup } => format!("Put back the backup {backup}"),
        Request::Change { add, remove, .. } => {
            let mut parts = Vec::new();
            if !add.is_empty() {
                parts.push(title_of(&Request::Add { entries: add.clone() }, dirs));
            }
            if !remove.is_empty() {
                parts.push(format!("Remove {}", remove.iter().map(|t| t.folder.as_str()).collect::<Vec<_>>().join(", ")));
            }
            if parts.is_empty() { "Change nothing".into() } else { parts.join("; ") }
        }
    }
}

/// Notes every plan for a rented server carries.
fn notes(changes: &[Change]) -> Vec<String> {
    let mut n = vec!["Restart the server from your host's panel afterwards: the server reads its mods when it starts.".to_string()];
    if changes.iter().any(|c| c.places().iter().any(|p| p.starts_with("kiln/native/") || p.starts_with("mods/") || p.starts_with("emf/mods/") || p.starts_with("kiln/disabled/"))) {
        n.push("Native and engine mods can't be replaced while the server runs on a Windows host: stop it in your host's panel first.".into());
    }
    n
}

fn reconcile_rented_eml(dirs: &DataDirs, m: &Path, req: &Request, reconcile_notes: &mut Vec<String>, progress: &mut dyn Progress) -> Result<()> {
    if matches!(req, Request::Restore { .. }) {
        return Ok(());
    }
    let Some(sf_mods) = crate::engine_mods::server_sf_eml_folder(m) else { return Ok(()) };
    if crate::winpath::same_folder(&sf_mods, &m.join("mods")) {
        for line in crate::server::control::reconcile_eml_for_shroudforge(Some(dirs), m)? {
            if !reconcile_notes.contains(&line) {
                progress.report(None, &line);
                reconcile_notes.push(line);
            }
        }
    } else if m.join("kiln/eml/mods").is_dir() {
        let shown = RPath::of_local(m, &sf_mods).map(|p| p.as_str().to_string()).unwrap_or_else(|_| sf_mods.display().to_string());
        let line = format!("ShroudForge is configured to read mods from {shown}, outside mods/: EML mods in kiln/eml/mods were left in place; move them by hand.");
        if !reconcile_notes.contains(&line) {
            progress.report(None, &line);
            reconcile_notes.push(line);
        }
    }
    Ok(())
}

/// Never infer a missing settings file from a missing listing alone, or use a cached switch
/// based on its size and the host's (sometimes minute-precision) timestamp.
fn read_switch(s: &mut Session, p: &RPath) -> Result<Option<Vec<u8>>> {
    mirror::check_emf_path(s, p, super::transport::Kind::File)?;
    let bytes = s.read(p, crate::emf_content::MAX_BYTES)?;
    if bytes.as_ref().map(|b| b.len() as u64) != s.stat(p)?.map(|e| e.size) {
        return Err(Error::new(ErrorCode::Conflict, format!("{p} could not be read completely")));
    }
    Ok(bytes)
}

fn emf_switches(dirs: &DataDirs, m: &Path, s: &mut Session, req: &Request, listing: &mut mirror::Listing) -> Result<()> {
    let entries = match req {
        Request::Add { entries } | Request::Change { add: entries, .. } => entries.as_slice(),
        _ => &[],
    };
    let mut mods = Vec::new();
    for r in entries.iter().filter(|r| r.kind == ModKind::Emf) {
        mods.push((&r.id, crate::library::path_of(dirs, r)?));
    }
    if let Request::Enable { folder, enabled: true, .. } = req {
        mods.push((folder, m.join("kiln/disabled/emf").join(folder)));
    }
    for (id, src) in mods {
        if !crate::emf_content::server_id(id)
            || !crate::engine_mods::manifest_json(&src).is_some_and(|v| v["enabled"] == false) { continue; }
        for dir in ["kiln/config/emf", "emf/config"] {
            let p = RPath::new(&format!("{dir}/{id}.ini"))?;
            let file = p.on(m);
            let bytes = read_switch(s, &p)?;
            let l = mirror::list_path(s, &p)?;
            if !l.skipped.is_empty() || !l.dirs.is_empty() || l.files.contains_key(p.as_str()) != bytes.is_some() {
                return Err(Error::new(ErrorCode::Conflict, format!("{p}: incomplete settings listing")));
            }
            if let Some(bytes) = bytes {
                crate::util::write_atomic(&file, &bytes)?;
                listing.files.extend(l.files);
            } else if file.exists() {
                std::fs::remove_file(&file)?;
            }
        }
    }
    Ok(())
}

/// Makes the plan for `req` (nothing on the server changes). It waits for [`apply`] or [`discard`].
pub fn plan(dirs: &DataDirs, id: &str, spec: &RentedSpec, secret: &Secret, req: &Request, progress: &mut dyn Progress) -> Result<Plan> {
    plan_at(dirs, id, Layout::of(id)?, &mut open(spec, secret)?, req, progress)
}

pub fn plan_at(dirs: &DataDirs, id: &str, layout: Layout, s: &mut Session, req: &Request, progress: &mut dyn Progress) -> Result<Plan> {
    let here = Here::new(dirs, id, layout)?;
    let (_, mut listing) = here.ready_listing(s, progress)?;
    let m = here.layout.mirror();
    emf_switches(dirs, &m, s, req, &mut listing)?;
    plan::snapshot(&m, &here.base())?;
    let mut reconcile_notes: Vec<String> = Vec::new();
    let mut broken = Vec::new();
    let made = (|| -> Result<Vec<Change>> {
        let inst = here.instance();
        if !matches!(req, Request::Restore { .. }) {
            broken = mend::put_right(mend::mods(dirs, &m));
        }
        reconcile_rented_eml(dirs, &m, req, &mut reconcile_notes, progress)?;
        match req {
            Request::Add { entries } => {
                for r in entries {
                    rented_kind_ok(r.kind, &m)?;
                }
                crate::server::add::add(dirs, &inst, entries, progress)?;
            }
            Request::Remove { folder } => {
                crate::server::control::remove_folder(dirs, &inst, folder, progress)?;
            }
            Request::Enable { folder, enabled, options } => crate::server::manage::switch(&inst, folder, *enabled, *options)?,
            Request::Restore { backup } => restore_into(dirs, id, backup, &m)?,
            Request::Change { add, remove, replace_by_hand, remove_options, changes_characters } => {
                for r in add {
                    rented_kind_ok(r.kind, &m)?;
                }
                if !remove.is_empty() {
                    crate::server::manage::remove(dirs, &inst, remove, *remove_options, progress)?;
                }
                if !add.is_empty() {
                    let opts = crate::server::add::AddOptions { replace_by_hand: *replace_by_hand, changes_characters: *changes_characters };
                    crate::server::add::add_with(dirs, &inst, add, opts, progress)?;
                }
            }
        }
        reconcile_rented_eml(dirs, &m, req, &mut reconcile_notes, progress)?;
        let changes = plan::diff(&here.base(), &m)?;
        if changes.iter().any(|c| c.places().into_iter().any(mirror::is_emf_unit)) {
            mirror::check_emf_listing(&listing)?;
        }
        Ok(changes)
    })();
    let changes = match made {
        Ok(c) => c,
        Err(e) => {
            here.discard()?;
            return Err(e);
        }
    };
    let what = match req {
        Request::Add { .. } => "add",
        Request::Remove { .. } => "remove",
        Request::Enable { enabled: true, .. } => "enable",
        Request::Enable { enabled: false, .. } => "disable",
        Request::Restore { .. } => "restore",
        Request::Change { add, .. } if add.is_empty() => "remove",
        Request::Change { .. } => "change",
    };
    let mut plan_notes = if changes.is_empty() { vec!["Nothing changes: the server has this already.".into()] } else { notes(&changes) };
    plan_notes.extend(reconcile_notes);
    let mut units: Vec<&str> = broken.iter().filter_map(|b| b.unit.file_name()?.to_str()).collect();
    units.dedup();
    for u in units {
        if changes.iter().any(|c| c.upload_bytes() > 0 && c.places().iter().any(|p| p.rsplit('/').next() == Some(u))) {
            plan_notes.push(format!("{u} was damaged on the server by an upload that broke off: it is sent again."));
        }
    }
    let mut p = Plan {
        format: 1,
        id: push::token()?,
        server: id.into(),
        created: crate::util::now_rfc3339(),
        what: what.into(),
        title: title_of(req, dirs),
        upload_bytes: changes.iter().map(Change::upload_bytes).sum(),
        upload_files: changes.iter().map(|c| match c { Change::Add { files, .. } | Change::Replace { files, .. } => *files, _ => 0 }).sum(),
        notes: plan_notes,
        boot_old_kiln: boot_old_kiln(s, &m, &changes)?,
        changes,
        base: Default::default(),
    };
    // the host's state the plan (and its backup) was made from: the pull's own listing, not a later one
    p.base = mirror::fingerprint_of(&listing, &p.watched());
    crate::util::write_json_atomic(&here.plan_file(), &p)?;
    Ok(p)
}

/// The Kiln the server runs: its receipt's version, else what its dinput8.dll says.
fn server_kiln(mirror: &Path) -> Option<String> {
    if let Some(r) = crate::install::read_receipt(mirror).ok().flatten() {
        return Some(r.runtime.version);
    }
    let class = crate::pe::classify_proxy(&mirror.join(super::transport::PROXY)).ok()?;
    (class.kind == crate::pe::ProxyKind::Kiln).then_some(class.version).flatten()
}

/// The name of the mod at `unit` (a folder or a .kiln package in kiln/mods) when it runs in the boot phase on a server.
fn boot_mod_at(mirror: &Path, unit: &str) -> Option<String> {
    if !unit.to_ascii_lowercase().starts_with("kiln/mods/") {
        return None;
    }
    let p = RPath::new(unit).ok()?.on(mirror);
    let m = if p.is_file() && crate::mod_package::is_package(&p) {
        crate::mod_package::manifest(&p).ok()?
    } else if p.join(crate::paths::game::DISABLED_MARKER).exists() {
        return None;
    } else {
        crate::manifest::read_kiln(&p).ok()?
    };
    (m.boot && m.side != crate::manifest::Side::Client).then(|| if m.name.is_empty() { m.id } else { m.name })
}

/// The boot mods this change puts on the server (new, updated or switched on) when the server's Kiln cannot read the
/// game's own files and no boot snapshot is there.
fn boot_old_kiln(s: &mut Session, mirror: &Path, changes: &[Change]) -> Result<Option<plan::BootOldKiln>> {
    let needs = plan::OWN_FILES_SINCE;
    let Some(kiln) = server_kiln(mirror).filter(|v| crate::bundle::compare_versions(v, needs).is_lt()) else {
        return Ok(None);
    };
    let mut mods: Vec<String> = changes.iter()
        .filter_map(|c| match c {
            Change::Add { path, .. } | Change::Replace { path, .. } | Change::SwitchOn { path } => Some(path),
            Change::Move { to, .. } => Some(to),
            Change::Remove { .. } | Change::SwitchOff { .. } => None,
        })
        .filter_map(|p| boot_mod_at(mirror, p))
        .collect();
    mods.sort();
    mods.dedup();
    if mods.is_empty() {
        return Ok(None);
    }
    // a snapshot made for the server (by hand, or copied there) still serves them; a listing that fails tells nothing
    let snapshot = match s.list(&RPath::new("kiln/data/boot-gamedata")?) {
        Ok(entries) => entries.unwrap_or_default().iter()
            .any(|e| e.kind == super::transport::Kind::Dir && e.name.len() == 32 && e.name.bytes().all(|c| c.is_ascii_hexdigit())),
        Err(e) if e.code == ErrorCode::Canceled => return Err(e),
        Err(_) => false,
    };
    Ok((!snapshot).then(|| plan::BootOldKiln { mods, kiln, needs: needs.into() }))
}

/// The plan waiting for the player, if any.
pub fn pending(id: &str) -> Result<Option<Plan>> {
    crate::util::read_json(&Layout::of(id)?.plan().join("plan.json"))
}

/// Drops the waiting plan.
pub fn discard(dirs: &DataDirs, id: &str) -> Result<()> {
    Here::new(dirs, id, Layout::of(id)?)?.discard()
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Applied {
    pub plan: Plan,
    /// The backup of what it replaced or removed (`<data>/backups/rented/<id>/<name>`), None for a plan that removed
    /// and replaced nothing.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backup: Option<String>,
    pub status: RentedStatus,
}

/// One kept backup of a rented server's change.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RentedBackup {
    pub name: String,
    pub created: String,
    /// Orders backups made within one second.
    #[serde(default)]
    pub seq: u64,
    pub title: String,
    /// The places it holds, and whether each was there before the change.
    pub units: Vec<BackupUnit>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackupUnit {
    pub path: String,
    pub present: bool,
}

fn backup_root(dirs: &DataDirs, id: &str) -> Result<PathBuf> {
    crate::server::instance::validate_name(id)?;
    Ok(dirs.backups().join("rented").join(id))
}

/// Copies what the plan replaces or removes (the host's state, from the plan's base) to a new backup.
fn back_up(dirs: &DataDirs, id: &str, plan: &Plan, base: &Path) -> Result<Option<String>> {
    let units: Vec<String> = plan.changes.iter().flat_map(|c| c.places().into_iter().map(String::from)).collect();
    if units.is_empty() {
        return Ok(None);
    }
    let name = format!("{}-{}", crate::util::ts_compact(crate::util::now_unix()), plan.id);
    let dir = backup_root(dirs, id)?.join(&name);
    let mut kept = Vec::new();
    for u in units {
        // An EMF ini belongs to the owner for subsequent installs, even after undoing the first add.
        if u.starts_with("kiln/config/emf/") { continue; }
        let p = RPath::new(&u)?;
        let src = p.on(base);
        let present = src.exists();
        if present {
            let dst = p.on(&dir.join("files"));
            if src.is_dir() {
                crate::util::copy_tree(&src, &dst)?;
            } else {
                std::fs::create_dir_all(dst.parent().expect("parent")).map_err(crate::util::io_at(&dst, "creating"))?;
                std::fs::copy(&src, &dst).map_err(crate::util::io_at(&dst, "copying to"))?;
            }
        }
        kept.push(BackupUnit { path: u, present });
    }
    let seq = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos() as u64).unwrap_or(0);
    let b = RentedBackup { name: name.clone(), created: crate::util::now_rfc3339(), seq, title: plan.title.clone(), units: kept };
    crate::util::write_json_atomic(&dir.join("backup.json"), &b)?;
    Ok(Some(name))
}

/// The backups of a rented server's changes, newest first.
pub fn backups(dirs: &DataDirs, id: &str) -> Result<Vec<RentedBackup>> {
    let root = backup_root(dirs, id)?;
    let mut out: Vec<RentedBackup> = std::fs::read_dir(&root).into_iter().flatten().flatten()
        .filter_map(|e| crate::util::read_json::<RentedBackup>(&e.path().join("backup.json")).ok().flatten())
        .collect();
    out.sort_by(|a, b| b.seq.cmp(&a.seq).then(b.name.cmp(&a.name)));
    Ok(out)
}

/// A backup's places put into the mirror as they were before that change.
fn restore_into(dirs: &DataDirs, id: &str, backup: &str, mirror: &Path) -> Result<()> {
    if RPath::new(backup).map(|p| p.depth() != 1).unwrap_or(true) || backup.starts_with('.') {
        return Err(Error::invalid(format!("{backup:?} is not a backup name")));
    }
    let dir = backup_root(dirs, id)?.join(backup);
    let b: RentedBackup = crate::util::read_json(&dir.join("backup.json"))?.ok_or_else(|| Error::not_found(format!("no backup {backup}")))?;
    // Check against the current receipt, before any part of the backup replaces it.
    for u in b.units.iter().filter(|u| mirror::is_emf_unit(&u.path)) {
        let p = RPath::new(&u.path)?;
        crate::server::control::check_emf_restore(mirror, &p.on(mirror))?;
    }
    for u in &b.units {
        if u.path.starts_with("kiln/config/emf/") { continue; }
        let p = RPath::new(&u.path)?;
        if plan::unit_of(p.as_str()).as_deref() != Some(p.as_str()) {
            return Err(Error::new(ErrorCode::Refused, format!("{p} in the backup is not a mod folder")));
        }
        let here = p.on(mirror);
        if here.is_dir() {
            std::fs::remove_dir_all(&here).map_err(crate::util::io_at(&here, "replacing"))?;
        } else if here.exists() {
            std::fs::remove_file(&here).map_err(crate::util::io_at(&here, "replacing"))?;
        }
        if u.present {
            let src = p.on(&dir.join("files"));
            if src.is_dir() {
                crate::util::copy_tree(&src, &here)?;
            } else {
                std::fs::create_dir_all(here.parent().expect("parent")).map_err(crate::util::io_at(&here, "creating"))?;
                std::fs::copy(&src, &here).map_err(crate::util::io_at(&here, "copying to"))?;
            }
        }
    }
    for u in b.units.iter().filter(|u| u.present && mirror::is_emf_unit(&u.path)) {
        let p = RPath::new(&u.path)?;
        if let Some(other) = crate::server::control::emf_collision(mirror, p.name(), &p.on(mirror))? {
            return Err(Error::new(ErrorCode::Conflict, format!("{} already exists in {}", p.name(), other.display())));
        }
    }
    Ok(())
}

/// Writes the waiting plan `plan_id` (it must be the one the player saw): a backup first, then the push.
pub fn apply(dirs: &DataDirs, id: &str, spec: &RentedSpec, secret: &Secret, plan_id: &str, progress: &mut dyn Progress) -> Result<Applied> {
    apply_at(dirs, id, spec, Layout::of(id)?, &mut open(spec, secret)?, plan_id, progress)
}

pub fn apply_at(dirs: &DataDirs, id: &str, spec: &RentedSpec, layout: Layout, s: &mut Session, plan_id: &str, progress: &mut dyn Progress) -> Result<Applied> {
    let here = Here::new(dirs, id, layout)?;
    let plan: Plan = crate::util::read_json(&here.plan_file())?
        .filter(|p: &Plan| p.id == plan_id)
        .ok_or_else(|| Error::new(ErrorCode::Conflict, "That plan is no longer waiting (another change, or the launcher restarted): review the change again."))?;
    if plan.what == "kiln" {
        return Err(Error::invalid("a Kiln install is written with kiln::apply"));
    }
    // Listings can round timestamps to the minute. Check the actual files a swap would
    // discard and the sibling manifests used to rule out another copy of the same id.
    let places = plan.places();
    if places.iter().any(|p| mirror::is_emf_unit(p.as_str())) {
        let tmp = here.layout.plan().join("emf-verify");
        for (rel, &(size, _)) in &plan.base {
            if !mirror::is_emf_unit(rel) || rel.ends_with('/') { continue; }
            let file = RPath::new(rel)?;
            if !places.iter().any(|p| file.within(p)) && !file.name().eq_ignore_ascii_case("mod.json") { continue; }
            progress.report(None, &format!("checking {file}"));
            if s.plain_file(&file)?.map(|e| e.size) != Some(size) {
                return Err(Error::new(ErrorCode::Conflict, format!("{file} changed since the plan was made")));
            }
            s.download(&file, &tmp, Some(size))?;
            if crate::hash::sha256_file(&tmp)? != crate::hash::sha256_file(&file.on(&here.base()))? {
                // Force the next preview to fetch the owner's edit even on a coarse FTP clock.
                let _ = std::fs::remove_file(here.layout.index());
                return Err(Error::new(ErrorCode::Conflict, format!("{file} changed since the plan was made")));
            }
        }
    }
    for p in places {
        if let Some(name) = p.as_str().strip_prefix("kiln/config/emf/") {
            let legacy = RPath::new(&format!("emf/config/{name}"))?;
            for (file, root) in [(&p, here.base()), (&legacy, here.layout.mirror())] {
                let prior = file.on(&root);
                let bytes = if prior.try_exists()? { Some(std::fs::read(prior)?) } else { None };
                if read_switch(s, file)? != bytes {
                    return Err(Error::new(ErrorCode::Conflict, format!("{file} changed since the plan was made")));
                }
            }
        }
    }
    let backup = back_up(dirs, id, &plan, &here.base())?;
    let r = push::push(s, &here.layout, &plan, &here.layout.mirror(), progress);
    // the mirror goes back to what the host has, whatever happened, then follows it (what the plan touched fetched again)
    here.discard()?;
    r?;
    let (pulled, _) = mirror::pull_listing(s, &here.layout, &plan.places(), progress)?;
    let status = status_of(id, spec, &here.layout, pulled)?;
    Ok(Applied { plan, backup, status })
}

/// A drop on a rented server's Mods page, step 1: the files go into the Library and the plan says, per mod, where it
/// would go there (as [`crate::server::add::plan_paths`] for a server on this PC). Kinds a rented server does not
/// take are refused with the reason.
pub fn plan_drop(dirs: &DataDirs, id: &str, spec: &RentedSpec, secret: &Secret, paths: &[PathBuf], progress: &mut dyn Progress)
                 -> Result<crate::server::add::ServerAddPlan> {
    plan_drop_at(dirs, id, Layout::of(id)?, &mut open(spec, secret)?, paths, progress)
}

pub fn plan_drop_at(dirs: &DataDirs, id: &str, layout: Layout, s: &mut Session, paths: &[PathBuf], progress: &mut dyn Progress)
                    -> Result<crate::server::add::ServerAddPlan> {
    let here = Here::new(dirs, id, layout)?;
    here.ready(s, progress)?;
    let m = here.layout.mirror();
    // read with the launcher's damaged copies put right, as [`plan_at`] will; the mirror itself stays the host's
    let mut broken = mend::mods(dirs, &m);
    if !broken.is_empty() {
        plan::snapshot(&m, &here.base())?;
        broken = mend::put_right(broken);
    }
    let made = crate::server::add::plan_paths_with(dirs, &m, paths, false, progress);
    here.discard()?;
    let mut p = made?;
    for item in &mut p.items {
        if item.action == crate::server::add::AddAction::Same && broken.iter().any(|b| b.library == item.entry) {
            item.action = crate::server::add::AddAction::Update;
        }
        if item.action != crate::server::add::AddAction::Refused
            && let Err(e) = rented_kind_ok(item.entry.kind, &m)
        {
            item.action = crate::server::add::AddAction::Refused;
            item.reason = Some(e.message);
        }
    }
    crate::server::add::fold_pack_refusals(&mut p);
    p.notes.push("A rented server reads new mods when it starts: restart it from your host's panel afterwards.".into());
    Ok(p)
}

// ------------------------------------------------------------------------------------------------- players' pack (0.2.0-dev.32.37)

/// Settings files read for a players' pack: each at most this big (a settings file the pack carries is at most 64 KiB;
/// schema snapshots may be bigger)...
pub const SETTINGS_FILE_MAX: u64 = 256 * 1024;
/// ...at most this many...
pub const SETTINGS_FILES_MAX: usize = 2000;
/// ...and this much in all.
pub const SETTINGS_TOTAL_MAX: u64 = 16 * 1024 * 1024;

/// What [`players_settings`] read.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsRead {
    /// The folder the players' pack reads (`kiln/config/`, an `enshrouded_server.json` with only `gameSettings`).
    pub dir: PathBuf,
    /// Files of `kiln/config` read.
    pub files: u32,
    /// The server's settings file had game settings.
    pub game_settings: bool,
    /// What was not read (too big, too many, a link), for the player.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub skipped: Vec<String>,
    /// When (RFC 3339).
    pub read: String,
}

/// The folder of a rented server's settings as last read for its players' pack.
pub fn players_settings_dir(layout: &Layout) -> PathBuf {
    layout.root.join("players-settings")
}

/// (0.2.0-dev.32.37) A rented server's settings for its players' pack (crate::server::players_pack::source_at), read over
/// its connection and never written there: every file of its `kiln/config` (bounded: [`SETTINGS_FILE_MAX`],
/// [`SETTINGS_FILES_MAX`], [`SETTINGS_TOTAL_MAX`]; links are not followed) and the `gameSettings` of its
/// `enshrouded_server.json`. Only `gameSettings` is kept on this PC: the server's name, password, groups and bans are not
/// written anywhere. The copy replaces the last one whole.
pub fn players_settings(id: &str, spec: &RentedSpec, secret: &Secret, progress: &mut dyn Progress) -> Result<SettingsRead> {
    players_settings_at(&Layout::of(id)?, &mut open(spec, secret)?, progress)
}

pub fn players_settings_at(layout: &Layout, s: &mut Session, progress: &mut dyn Progress) -> Result<SettingsRead> {
    let _lock = layout.lock()?;
    progress.report(Some(0.0), "reading the server's settings");
    let out = players_settings_dir(layout);
    let tmp = crate::library::TempDir::new(&layout.root, "players-settings")?;
    let config = RPath::new("kiln/config")?;
    let listing = mirror::list_path(s, &config)?;
    let mut read = SettingsRead { dir: out.clone(), skipped: listing.skipped.clone(), ..Default::default() };
    let mut total = 0u64;
    let n = listing.files.len().max(1);
    for (i, (path, e)) in listing.files.iter().enumerate() {
        if progress.canceled() {
            return Err(Error::new(ErrorCode::Canceled, "canceled"));
        }
        if read.files as usize >= SETTINGS_FILES_MAX {
            read.skipped.push(format!("{path}: more than {SETTINGS_FILES_MAX} files in kiln/config"));
            continue;
        }
        if e.size > SETTINGS_FILE_MAX || total + e.size > SETTINGS_TOTAL_MAX {
            read.skipped.push(format!("{path}: too big for a settings file"));
            continue;
        }
        let rp = RPath::new(path)?;
        let Some(bytes) = s.read(&rp, SETTINGS_FILE_MAX)? else { continue };
        total += bytes.len() as u64;
        let to = rp.on(tmp.path());
        if let Some(d) = to.parent() {
            std::fs::create_dir_all(d).map_err(crate::util::io_at(d, "creating"))?;
        }
        std::fs::write(&to, &bytes).map_err(crate::util::io_at(&to, "writing"))?;
        read.files += 1;
        progress.report(Some(0.9 * (i + 1) as f32 / n as f32), &format!("read {path}"));
    }
    // the game settings, and nothing else of that file
    let game_file = crate::server::game::CONFIG;
    if let Some(bytes) = s.read(&RPath::new(game_file)?, 1024 * 1024)?
        && let Ok(v) = crate::admin::parse_jsonc(&crate::manifest::decode_text(&bytes))
        && let Some(g) = v.get("gameSettings").filter(|g| g.is_object())
    {
        let p = tmp.path().join(game_file);
        crate::util::write_json_atomic(&p, &serde_json::json!({ "gameSettings": g }))?;
        read.game_settings = true;
    }
    // nothing read: a server without settings, or a game folder that isn't there, whose last copy stays
    if read.files == 0 && !read.game_settings && s.list(&RPath::root())?.is_none() {
        return Err(mirror::no_game_folder(s));
    }
    read.read = crate::util::now_rfc3339();
    crate::util::write_json_atomic(&tmp.path().join(".read.json"), &read)?;
    let _ = std::fs::remove_dir_all(&out);
    std::fs::rename(tmp.path(), &out).map_err(crate::util::io_at(&out, "replacing"))?;
    tmp.keep();
    progress.report(Some(1.0), &format!("read {} settings files of the server", read.files));
    Ok(read)
}

/// What the last [`players_settings`] read (None: never read on this PC).
pub fn players_settings_last(layout: &Layout) -> Option<SettingsRead> {
    crate::util::read_json(&players_settings_dir(layout).join(".read.json")).ok().flatten()
}
