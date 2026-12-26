//! What became of an update that waited for a start, and the ways back. A folder on this PC answers for itself (its
//! boot record, its mods' states, what waits in `kiln/staged`); a server elsewhere answers through Kiln.Admin.
//!
//! Going back is an update of its own: it has its own entry, its own copy of the settings of that moment, waits for a
//! start and can be taken back before it.

use super::host::{files_in, inside, lost, refused};
use super::installed::{self, Here, Installed};
use super::record::{self, Entry, File, Moved, Problem, State};
use super::{fail, put, reach, settings, trouble, Host, Reach};
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::server::add::{self, AddOptions};
use crate::server::manage::{self, ModTarget, RemoveOptions, SwitchOptions};
use crate::state::ManagedState;
use crate::task::Progress;
use crate::updates::apply::{Ctx, ReadyMod};
use crate::util::{io_at, parse_rfc3339};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::path::Path;

/// Which settings the server has after going back.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum SettingsChoice {
    /// Keep today's.
    Keep,
    /// The ones from before the update.
    Before,
}

/// Whether the settings from before can be put back now. A running server is never written under: a mod may write its
/// own settings at any moment, at the latest when it stops.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum SettingsBack {
    Now,
    /// Once the server is stopped.
    Stop,
    /// Not by Kiln: the server is on another computer, where Kiln never knows it to be stopped.
    ByHand,
}

/// What a way back would do.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Preview {
    pub entry: Entry,
    /// How it would get to the server as it is now.
    pub how: Reach,
    /// The settings from before the update are other ones than today's: the player is asked which to use.
    pub settings_differ: bool,
    pub settings_back: SettingsBack,
    /// The folder on this PC with the settings from before.
    pub settings_kept: String,
}

/// What one mod of a waiting update looks like now.
#[derive(Debug, PartialEq)]
enum Seen {
    /// The server says it runs.
    Loaded,
    /// It is there after a start, and the server says nothing about it: it is switched off, or another engine's.
    InPlace,
    NotYet,
    /// Not there, and no start tried it: it never arrived, or somebody took it back on the server.
    TakenBack,
    /// It did not load, and what the server says about it.
    Missing(String),
}

pub(super) fn unit(folder: &str) -> String {
    format!("mod.{folder}")
}

fn safe(folder: &str) -> bool {
    !folder.is_empty() && !folder.starts_with('.') && !folder.contains(['/', '\\'])
}

fn remove_file(path: &Path) -> Result<()> {
    match std::fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(io_at(path, "removing")(e)),
    }
}

/// Removes what waits for the next start of this unit on a stopped server, as Kiln's notes on staged updates describe.
fn drop_staged(server: &Path, folder: &str) -> Result<()> {
    if !safe(folder) {
        return Ok(());
    }
    let staged = inside(server, &format!("kiln/staged/mods/{folder}/staged.json"))?;
    crate::engine_mods::refuse_symlink_path(server, &staged)?;
    // (the description first: what is left of a unit without it is not a change)
    remove_file(&staged)?;
    if let Some(dir) = staged.parent().filter(|d| d.is_dir()) {
        std::fs::remove_dir_all(dir).map_err(io_at(dir, "removing"))?;
    }
    let rollback = inside(server, &format!("kiln/staged/rollback/{}.json", unit(folder)))?;
    crate::engine_mods::refuse_symlink_path(server, &rollback)?;
    remove_file(&rollback)
}

/// Before mod folders are written directly: nothing left in `kiln/staged` may undo it at the next start.
pub(super) fn clear_units<'a>(server: &Path, folders: impl Iterator<Item = &'a str>) -> Result<()> {
    let folders: Vec<&str> = folders.filter(|f| safe(f)).collect();
    if folders.iter().any(|f| server.join("kiln/staged/tx").join(unit(f)).join("journal.json").exists()) {
        return Err(fail(ErrorCode::Refused, trouble::REFUSED,
            "An earlier change to a mod is not finished. Start the server once so Kiln can finish it, stop it, then try again."));
    }
    for folder in folders {
        drop_staged(server, folder)?;
        for rel in [format!("kiln/staged/probation/{}.json", unit(folder)), format!("kiln/staged/attempts/{}", unit(folder))] {
            let path = inside(server, &rel)?;
            crate::engine_mods::refuse_symlink_path(server, &path)?;
            remove_file(&path)?;
        }
    }
    Ok(())
}

/// When the server last started, from its boot record.
fn started(server: &Path) -> Option<i64> {
    crate::state::read_boot(server).ok().flatten().and_then(|b| b.started).and_then(|s| parse_rfc3339(&s))
}

fn since(time: Option<i64>, at: &str) -> bool {
    matches!((time, parse_rfc3339(at)), (Some(t), Some(at)) if t >= at)
}

fn text(v: &Value) -> Option<&str> {
    v.as_str().filter(|s| !s.is_empty())
}

pub(super) fn unit_of<'a>(list: &'a Value, folder: &str) -> &'a Value {
    let unit = unit(folder);
    list.get("units").and_then(Value::as_array).into_iter().flatten().find(|u| u["unit"] == unit.as_str()).unwrap_or(&Value::Null)
}

/// What waits for the next start of one unit.
enum Waits {
    Version(String),
    Removal,
    Rollback,
}

impl Waits {
    fn read(staged: &Value, rollback: bool) -> Option<Waits> {
        if rollback {
            Some(Waits::Rollback)
        } else if staged.is_null() {
            None
        } else if staged["removal"] == true || staged["remove"] == true {
            Some(Waits::Removal)
        } else {
            Some(Waits::Version(staged["version"].as_str().unwrap_or_default().to_string()))
        }
    }
}

/// One mod as the server has it.
struct Now {
    version: Option<String>,
    enabled: bool,
    waits: Option<Waits>,
    /// Why its last update failed, while that is still to be decided about.
    error: Option<String>,
}

/// What the server says of a mod it started with. `state` in small letters.
struct Row {
    id: String,
    version: Option<String>,
    state: String,
    why: Option<String>,
}

/// The server as a look finds it.
struct There {
    /// By the mod's folder.
    now: BTreeMap<String, Now>,
    /// What its starts did with staged changes.
    results: Vec<Value>,
    /// None: it has not said yet.
    rows: Option<Vec<Row>>,
    /// A folder on this PC: when it last started (None: never), and the other engines' mods that failed there.
    local: Option<(Option<i64>, Vec<crate::start_failures::StartFailure>)>,
}

fn json_at(path: &Path) -> Value {
    std::fs::read(path).ok().and_then(|b| serde_json::from_slice(&b).ok()).unwrap_or_default()
}

impl There {
    /// `rows`: whether what loaded is asked too.
    fn read(dirs: &DataDirs, host: &dyn Host, entries: &[Entry], rows: bool) -> Result<There> {
        let mods = entries.iter().flat_map(|e| &e.mods);
        let Ok(server) = host.instance().local_dir() else {
            let admin = host.admin()?;
            let list = admin.call("update_list", json!({})).map_err(refused)?;
            let said = if rows { admin.call("mods", json!({})).map_err(refused)? } else { Value::Null };
            let own = |v: &Value| text(v).map(str::to_string);
            let now = mods.map(|m| {
                let u = unit_of(&list, &m.folder);
                (m.folder.clone(), Now { version: own(&u["current"]["version"]), enabled: u["enabled"] != false,
                    waits: Waits::read(&u["staged"], !u["rollback"].is_null()), error: own(&u["probation"]["error"]) })
            }).collect();
            let rows = said.as_array().map(|all| all.iter().map(|r| Row { id: own(&r["id"]).unwrap_or_default(), version: own(&r["version"]),
                state: r["state"].as_str().unwrap_or_default().to_ascii_lowercase(), why: own(&r["error"]) }).collect());
            return Ok(There { now, results: list["results"].as_array().cloned().unwrap_or_default(), rows, local: None });
        };
        let here = installed::read(dirs, host)?;
        let staged = server.join("kiln/staged");
        let now = mods.map(|m| {
            let is = here.find(m.kind, &m.id);
            let file = |dir: &str| staged.join(dir).join(format!("{}.json", unit(&m.folder)));
            let waits = if safe(&m.folder) {
                Waits::read(&json_at(&staged.join("mods").join(&m.folder).join("staged.json")), file("rollback").is_file())
            } else {
                None
            };
            let error = safe(&m.folder).then(|| json_at(&file("probation"))).and_then(|p| text(&p["error"]).map(str::to_string));
            (m.folder.clone(), Now { version: is.map(|n| n.version.clone()), enabled: is.is_some_and(|n| n.enabled), waits, error })
        }).collect();
        let results = files_in(&staged.join("results"))?.into_iter().map(|(_, file)| json_at(&file)).filter(|r| !r.is_null()).collect();
        let started = started(server);
        let states = crate::state::read_mods(server).ok().flatten();
        let boot = crate::state::read_boot(server).ok().flatten();
        let game = here.runtime(dirs, host).remove(0).game;
        let failed = crate::start_failures::last_start(&game, boot.as_ref(), None, crate::state::read_native(server).ok().flatten().as_ref(), None);
        let rows = states.filter(|m| started.is_some() && parse_rfc3339(&m.written) >= started).map(|m| m.mods.into_iter().map(|r| Row {
            id: r.id, version: r.version, why: r.reason,
            state: match r.state {
                ManagedState::Pending => "pending",
                ManagedState::Loaded => "loaded",
                ManagedState::Failed => "failed",
                ManagedState::Skipped => "skipped",
                ManagedState::Disabled | ManagedState::Unloaded => "off",
            }.into(),
        }).collect());
        Ok(There { now, results, rows, local: Some((started, failed)) })
    }

    /// This very change still waits for a start.
    fn waits(&self, entry: &Entry, m: &Moved) -> bool {
        match self.now.get(&m.folder).and_then(|n| n.waits.as_ref()) {
            Some(Waits::Version(v)) => !m.removed && *v == m.to.version,
            Some(Waits::Removal) => m.removed,
            Some(Waits::Rollback) => entry.back_of.is_some() && !m.removed,
            None => false,
        }
    }

    /// The server has what the change was for.
    fn has(&self, m: &Moved) -> bool {
        let version = self.now.get(&m.folder).and_then(|n| n.version.as_deref());
        if m.removed { version.is_none() } else { version == Some(m.to.version.as_str()) }
    }

    /// The newest record of a change to the mod that a start made since this one was asked for.
    fn result(&self, entry: &Entry, m: &Moved) -> Option<&Value> {
        let (unit, at) = (unit(&m.folder), m.since.as_deref().unwrap_or(&entry.at));
        self.results.iter().filter(|r| r["unit"] == unit.as_str() && since(text(&r["finished"]).and_then(parse_rfc3339), at))
            .max_by_key(|r| text(&r["finished"]).and_then(parse_rfc3339))
    }

    /// A start has dealt with the change.
    fn began(&self, entry: &Entry, m: &Moved) -> bool {
        !self.waits(entry, m) && (self.result(entry, m).is_some() || (self.has(m) && !same_version(m)))
    }

    fn look(&self, entry: &Entry, m: &Moved) -> Seen {
        let staged = entry.how == Reach::Staged;
        if staged && self.waits(entry, m) {
            return Seen::NotYet;
        }
        match self.result(entry, m).filter(|_| staged) {
            // Kiln tried it and gave it up, or took it back after a start that failed over it (for a way back that is
            // just what it asked for)
            Some(r) if r["ok"] == false || (r["op"] == "auto-rollback" && !(entry.back_of.is_some() && self.has(m))) => {
                return Seen::Missing(text(&r["note"]).or_else(|| text(&r["error"])).unwrap_or_default().to_string());
            }
            Some(_) if self.has(m) => {}
            // (nothing says a start dealt with it: one of the same version can't be told from what was there)
            None if self.has(m) && !(staged && same_version(m)) => {}
            _ => return Seen::TakenBack,
        }
        if let Some((started, failed)) = &self.local {
            if !since(*started, &entry.at) {
                return Seen::NotYet;
            }
            if m.kind != ModKind::Kiln && !m.removed {
                return failed.iter().find(|f| f.source == m.kind.as_str() && f.id == m.id)
                    .map_or(Seen::InPlace, |f| Seen::Missing(f.reason.clone().unwrap_or_default()));
            }
        }
        if m.removed {
            return Seen::Loaded;
        }
        let Some(rows) = &self.rows else { return Seen::NotYet };
        let now = self.now.get(&m.folder);
        let row = rows.iter().find(|r| r.id == m.id);
        let ours = row.is_some_and(|r| r.version.as_deref() == Some(&m.to.version));
        match row.map(|r| r.state.as_str()) {
            Some("pending" | "loading") => Seen::NotYet,
            Some("loaded") if ours => Seen::Loaded,
            Some("off" | "disabled" | "unloaded") if ours => Seen::InPlace,
            None if now.is_some_and(|n| !n.enabled) => Seen::InPlace,
            _ => Seen::Missing(row.and_then(|r| r.why.clone()).or_else(|| now.and_then(|n| n.error.clone())).unwrap_or_default()),
        }
    }
}

/// The author uploaded the same version again: only a record tells the two apart.
fn same_version(m: &Moved) -> bool {
    !m.removed && m.from.as_ref().is_some_and(|f| f.version == m.to.version)
}

/// How long an update of which only a part arrived is waited for: a server may still finish what it was asked for
/// after the connection broke.
const LATE: i64 = 10 * 60;

/// Looks at the updates that wait for a start, after one. Returns those that are no longer waiting.
pub fn check(ctx: &Ctx, host: &dyn Host) -> Result<Vec<Entry>> {
    let instance = host.instance();
    let waiting = || -> Result<Vec<Entry>> {
        Ok(record::entries(ctx.dirs, instance)?.into_iter().rev().filter(|e| e.state == State::Waiting).collect())
    };
    if waiting()?.is_empty() {
        return Ok(Vec::new());
    }
    // (a change that is going on is left alone)
    let Ok(_one) = record::hold(ctx.dirs, instance) else { return Ok(Vec::new()) };
    let waiting = waiting()?;
    let there = There::read(ctx.dirs, host, &waiting, true)?;
    let mut changed = Vec::new();
    for mut entry in waiting {
        let seen: Vec<Seen> = entry.mods.iter().map(|m| there.look(&entry, m)).collect();
        let gone = seen.iter().filter(|s| **s == Seen::TakenBack).count();
        let late = entry.part && parse_rfc3339(&entry.at).is_some_and(|at| crate::util::now_unix() - at < LATE);
        if seen.contains(&Seen::NotYet) || (gone == seen.len() && late) {
            if entry.part != (gone > 0) {
                entry.part = gone > 0;
                changed.push(entry);
            }
            continue;
        }
        entry.part = false;
        if gone == seen.len() {
            (entry.state, entry.told) = (State::TakenBack, true);
        } else {
            for (m, s) in entry.mods.iter().zip(seen) {
                match s {
                    Seen::Missing(why) => entry.problems.push(Problem { name: m.name.clone(), why }),
                    Seen::TakenBack => entry.problems.push(Problem { name: m.name.clone(), why: String::new() }),
                    Seen::InPlace => entry.quiet.push(m.name.clone()),
                    Seen::Loaded | Seen::NotYet => {}
                }
            }
            entry.state = if entry.problems.is_empty() { State::Done } else { State::Half };
            if entry.how == Reach::Staged
                && let Ok(server) = instance.local_dir()
            {
                // the Mods page then knows a package the start put there for the launcher's
                for m in entry.mods.iter().filter(|m| m.kind == ModKind::Kiln && !m.removed) {
                    let _ = crate::server::control::record_package(ctx.dirs, server, &m.to);
                }
            }
        }
        changed.push(entry);
    }
    if !changed.is_empty() {
        record::change(ctx.dirs, instance, |f| changed.iter().for_each(|e| settle(f, e)))?;
    }
    changed.retain(|e| e.state != State::Waiting);
    Ok(changed)
}

/// Writes the entry down. A way back also says what becomes of the update it went back from.
fn settle(file: &mut File, entry: &Entry) {
    for e in &mut file.entries {
        if e.id == entry.id {
            *e = entry.clone();
        } else if Some(e.id) == entry.back_of {
            match (entry.state, e.state) {
                // the way back was taken back: what it went back from stands again
                (State::TakenBack, State::WentBack) => e.state = if e.problems.is_empty() { State::Done } else { State::Half },
                (State::TakenBack, _) => {}
                _ => (e.state, e.told) = (State::WentBack, true),
            }
        }
    }
}

fn has_started() -> Error {
    Error::new(ErrorCode::Conflict, "The server has started with this update already. Use Go back instead.")
}

fn taken_already() -> Error {
    Error::new(ErrorCode::Conflict, "This update was taken back already.")
}

fn changed(name: &str) -> Error {
    Error::new(ErrorCode::Conflict, format!("{name} changed on the server since. Change it on the server's Mods page."))
}

/// Cancels what waits on the server for a start: all of the entry, or an error. Nothing of it there is fine too.
pub(super) fn cancel(ctx: &Ctx, host: &dyn Host, entry: &Entry) -> Result<()> {
    crate::server::run::check_local(host.instance())?;
    let there = There::read(ctx.dirs, host, std::slice::from_ref(entry), false)?;
    if entry.mods.iter().any(|m| there.began(entry, m)) {
        return Err(has_started());
    }
    let waits: Vec<&Moved> = entry.mods.iter().filter(|m| there.waits(entry, m)).collect();
    if !host.running() {
        let server = host.instance().local_dir()?;
        return waits.iter().try_for_each(|m| drop_staged(server, &m.folder));
    }
    for (n, m) in waits.iter().enumerate() {
        let ask = || host.admin().and_then(|a| a.call("update_cancel", json!({ "unit": unit(&m.folder) }))).map(|_| ());
        // (asked again over a new connection when the first answer never came)
        match ask().or_else(|e| if lost(&e) { ask() } else { Err(e) }) {
            Err(e) if !put::nothing_waits(&e) => return Err(if n > 0 { put::only_part(ctx, host, entry.id, &e) } else { refused(e) }),
            _ => {}
        }
    }
    Ok(())
}

/// Takes a waiting update back, before the server has started with it.
pub fn take_back(ctx: &Ctx, host: &dyn Host, id: u64, progress: &mut dyn Progress) -> Result<Entry> {
    crate::server::run::check_local(host.instance())?;
    let instance = host.instance();
    let _one = record::hold_soon(ctx.dirs, instance, progress)?;
    let mut entry = record::get(ctx.dirs, instance, id)?;
    match entry.state {
        State::Waiting => {}
        State::Done | State::Half => return Err(has_started()),
        State::TakenBack | State::WentBack => return Err(taken_already()),
    }
    match entry.how {
        Reach::Staged => cancel(ctx, host, &entry)?,
        Reach::Direct => {
            if since(started(instance.local_dir()?), &entry.at) {
                return Err(has_started());
            }
            if host.running() {
                return Err(fail(ErrorCode::GameRunning, trouble::NEEDS_STOP, "Stop the server to take this back."));
            }
            revert(ctx, host, &entry, progress)?;
            if entry.settings_back {
                settings::put_back(ctx.dirs, host, id, &ids(&entry), &installed::read(ctx.dirs, host)?.ids())?;
            }
        }
        Reach::Rented => return Err(Error::invalid("A rented server goes back through its own backup.")),
    }
    (entry.state, entry.told, entry.part) = (State::TakenBack, true, false);
    record::change(ctx.dirs, instance, |f| settle(f, &entry))?;
    Ok(entry)
}

fn ids(entry: &Entry) -> Vec<String> {
    entry.mods.iter().map(|m| m.id.clone()).collect()
}

fn want_done(entry: &Entry) -> Result<()> {
    match entry.state {
        State::Done | State::Half => Ok(()),
        State::Waiting => Err(Error::new(ErrorCode::Conflict, "The server hasn't started with this update yet. Take it back instead.")),
        State::TakenBack | State::WentBack => Err(taken_already()),
    }
}

fn settings_back(host: &dyn Host) -> SettingsBack {
    if host.instance().local_dir().is_err() {
        SettingsBack::ByHand
    } else if host.running() {
        SettingsBack::Stop
    } else {
        SettingsBack::Now
    }
}

/// What going back from the update `id` would do.
pub fn preview(ctx: &Ctx, host: &dyn Host, id: u64) -> Result<Preview> {
    let entry = record::get(ctx.dirs, host.instance(), id)?;
    want_done(&entry)?;
    let how = reach(host)?;
    let settings_differ = how != Reach::Rented && settings::differs(ctx.dirs, host, id, &ids(&entry), &installed::read(ctx.dirs, host)?.ids())?;
    let settings_kept = settings::kept_in(ctx.dirs, host.instance(), id)?.display().to_string();
    Ok(Preview { entry, how, settings_differ, settings_back: settings_back(host), settings_kept })
}

/// The Library still has the version from before.
fn earlier(dirs: &DataDirs, name: &str, from: &LibraryRef) -> Result<LibraryRef> {
    if from.hash.is_empty() || crate::library::record(dirs, from).is_err() {
        return Err(Error::not_found(format!("The Library doesn't have {name} {} any more, so it can't be put back.", from.version)));
    }
    Ok(from.clone())
}

/// What is there is `r`, as far as both are known: the same version uploaded again has other contents.
fn is(now: Option<&Installed>, r: &LibraryRef) -> bool {
    now.is_some_and(|n| n.version == r.version && (r.hash.is_empty() || n.from.hash.is_empty() || n.from.hash == r.hash))
}

/// The mods of the entry that are not yet back at what they were before it. An `Err` names one that is neither at that
/// nor at what the entry made of it: somebody changed it since.
fn to_undo<'a>(here: &Here, entry: &'a Entry) -> Result<Vec<&'a Moved>> {
    let mut out = Vec::new();
    for m in &entry.mods {
        let now = here.find(m.kind, &m.id);
        let after = if m.removed { now.is_none() } else { is(now, &m.to) };
        let before = m.from.as_ref().map_or(now.is_none(), |f| is(now, f));
        if after && !m.removed || m.removed && !before {
            out.push(m);
        } else if !before {
            return Err(changed(&m.name));
        }
    }
    Ok(out)
}

/// A stopped server's folder, back to what it had before the entry.
pub(super) fn revert(ctx: &Ctx, host: &dyn Host, entry: &Entry, progress: &mut dyn Progress) -> Result<()> {
    let instance = host.instance();
    let server = instance.local_dir()?;
    let undo = to_undo(&installed::read(ctx.dirs, host)?, entry)?;
    // (the Library is asked before anything changes)
    for (m, from) in undo.iter().filter_map(|m| Some((m, m.from.as_ref()?))).filter(|_| entry.backup.is_none()) {
        earlier(ctx.dirs, &m.name, from)?;
    }
    clear_units(server, entry.mods.iter().map(|m| m.folder.as_str()))?;
    if let Some(backup) = &entry.backup {
        match manage::undo(ctx.dirs, instance, backup, progress) {
            // (cleaned up since: the Library has them)
            Err(e) if e.code == ErrorCode::NotFound => {}
            done => {
                done?;
            }
        }
    }
    let here = installed::read(ctx.dirs, host)?;
    let (mut refs, mut added) = (Vec::new(), Vec::new());
    for m in to_undo(&here, entry)? {
        match (&m.from, here.find(m.kind, &m.id)) {
            (Some(from), now) if m.removed || !is(now, from) => refs.push(earlier(ctx.dirs, &m.name, from)?),
            (None, Some(now)) => added.push(ModTarget { kind: Some(m.kind), folder: now.folder.clone() }),
            _ => {}
        }
    }
    if !refs.is_empty() {
        // (going back to what the server had: its players saw this before)
        add::add_with(ctx.dirs, instance, &refs, AddOptions { replace_by_hand: false, changes_characters: true }, progress)?;
    }
    if !added.is_empty() {
        manage::remove(ctx.dirs, instance, &added, RemoveOptions { by_hand: false, skill_costs: true }, progress)?;
    }
    for m in entry.mods.iter().filter(|m| m.switched_on || m.switched_off) {
        manage::switch(instance, &m.folder, m.switched_off, SwitchOptions { skill_costs: true, changes_characters: true })?;
    }
    Ok(())
}

/// The way back from one mod's change.
fn reversed(m: &Moved) -> Moved {
    let (from, to, removed) = match &m.from {
        // (it was taken off: it comes again)
        Some(from) if m.removed => (None, from.clone(), false),
        Some(from) => (Some(m.to.clone()), from.clone(), false),
        None => (Some(m.to.clone()), m.to.clone(), true),
    };
    Moved { from, to, removed, switched_on: m.switched_off, switched_off: m.switched_on, since: None, ..m.clone() }
}

/// A running server: what goes back is asked of Kiln.Admin for the next start, all of it or nothing (`left` as in
/// [`put::stage`]). -> what waits there now.
fn stage_back(ctx: &Ctx, host: &dyn Host, mods: Vec<Moved>, left: &mut bool, progress: &mut dyn Progress) -> Result<Vec<Moved>> {
    if mods.iter().any(|m| m.kind != ModKind::Kiln || m.switched_on || m.switched_off) {
        return Err(fail(ErrorCode::GameRunning, trouble::NEEDS_STOP, "Going back from this update needs the server stopped."));
    }
    let admin = host.admin()?;
    if mods.iter().any(|m| m.removed) && !admin.has("update_remove") {
        return Err(fail(ErrorCode::Unsupported, trouble::TOO_OLD, "This server's Kiln can't take a mod off while it runs. Stop the server, then go back."));
    }
    let list = admin.call("update_list", json!({})).map_err(refused)?;
    // what Kiln kept there goes back by itself, the rest comes from the Library: asked before anything changes
    let kept = |m: &Moved| unit_of(&list, &m.folder)["previous"]["version"] == m.to.version.as_str();
    let mut older = Vec::new();
    for m in mods.iter().filter(|m| !m.removed && !kept(m)) {
        older.push(ReadyMod { kind: m.kind, id: m.id.clone(), name: m.name.clone(), from: m.from.clone(), to: earlier(ctx.dirs, &m.name, &m.to)?, switch_on: false });
    }
    let mut asked: Vec<String> = Vec::new();
    // what needs another goes first
    for m in mods.iter().rev().filter(|m| m.removed || kept(m)) {
        let (op, args) = if m.removed {
            ("update_remove", json!({ "folder": m.folder, "id": m.id, "by": put::by() }))
        } else {
            ("update_rollback", json!({ "unit": unit(&m.folder), "by": put::by() }))
        };
        let answer = host.admin().and_then(|a| a.call(op, args));
        asked.push(m.folder.clone());
        if let Err(e) = answer
            && !(lost(&e) && put::waits_since(host, &m.folder, |u| !u["staged"].is_null() || !u["rollback"].is_null()).is_some())
        {
            if !lost(&e) {
                asked.pop();
            }
            *left |= !put::unstage(host, &asked);
            return Err(refused(e));
        }
    }
    let staged = if older.is_empty() {
        Vec::new()
    } else {
        let here = installed::read(ctx.dirs, host)?;
        put::stage(ctx, host, &here, &older, left, progress).inspect_err(|_| *left |= !put::unstage(host, &asked))?
    };
    Ok(mods.into_iter().map(|m| {
        let new = staged.iter().find(|s| s.kind == m.kind && s.id == m.id);
        let folder = new.map_or(&m.folder, |s| &s.folder).clone();
        let since = new.and_then(|s| s.since.clone()).or_else(|| put::waits_since(host, &folder, |_| true)).filter(|s| !s.is_empty());
        Moved { folder, since, ..m }
    }).collect())
}

/// Goes back from the update `id`: every mod of it to the version it had, now or at the next start. The settings of
/// this moment are copied first, so neither set is lost; `choice` says which the server has afterwards. The ones from
/// before are only put into a stopped server's folder: `Err` with [`trouble::NEEDS_STOP`] on a running one, before
/// anything has changed. -> the way back's own entry.
pub fn go_back(ctx: &Ctx, host: &dyn Host, id: u64, choice: SettingsChoice, progress: &mut dyn Progress) -> Result<Entry> {
    crate::server::run::check_local(host.instance())?;
    let instance = host.instance();
    let _one = record::hold_soon(ctx.dirs, instance, progress)?;
    let entry = record::get(ctx.dirs, instance, id)?;
    want_done(&entry)?;
    let how = reach(host)?;
    if how == Reach::Rented || entry.how == Reach::Rented {
        return Err(Error::invalid("A rented server goes back through its own backup."));
    }
    if choice == SettingsChoice::Before && settings_back(host) != SettingsBack::Now {
        return Err(fail(ErrorCode::GameRunning, trouble::NEEDS_STOP, "The settings from before can only be put back while the server is stopped. \
            Stop it, then go back, or keep today's settings."));
    }
    let here = installed::read(ctx.dirs, host)?;
    let mut back: Vec<Moved> = to_undo(&here, &entry)?.into_iter().map(reversed).collect();
    // (Kiln took all of it back by itself after a failed start: there is only this to write down)
    let there_already = back.is_empty();
    if there_already {
        back = entry.mods.iter().map(reversed).collect();
    }
    progress.stage("switch");
    put::give_way(ctx, host, entry.mods.iter().map(|m| (m.kind, m.id.as_str())))?;
    let new = record::add(ctx.dirs, instance, Entry { back_of: Some(id), ..Entry::waiting(how, back.clone()) })?;
    let mut left = false;
    let done = settings::keep(ctx.dirs, host, new, &ids(&entry), &here.ids()).and_then(|()| match how {
        _ if there_already => Ok(back),
        Reach::Staged => stage_back(ctx, host, back, &mut left, progress),
        _ => revert(ctx, host, &entry, progress).map(|()| back),
    });
    let back = match done {
        Ok(back) => back,
        Err(e) if left => return Err(put::only_part(ctx, host, new, &e)),
        Err(e) => {
            record::take_out(ctx.dirs, instance, |x| x.id == new)?;
            return Err(e);
        }
    };
    let mut way = record::get(ctx.dirs, instance, new)?;
    way.mods = back;
    if there_already {
        (way.state, way.told) = (State::Done, true);
    }
    record::change(ctx.dirs, instance, |f| settle(f, &way))?;
    if choice == SettingsChoice::Before {
        // (it may have been started since the question above)
        let put = if host.running() { Err(Error::new(ErrorCode::GameRunning, "the server was started meanwhile")) }
            else { settings::put_back(ctx.dirs, host, id, &ids(&entry), &here.ids()) };
        put.map_err(|e| fail(e.code, trouble::REFUSED, format!("The mods went back, but the settings from before could not be written ({}). \
            They are kept in {}.", e.message, settings::kept_in(ctx.dirs, instance, id).unwrap_or_default().display())))?;
        way.settings_back = true;
        record::change(ctx.dirs, instance, |f| settle(f, &way))?;
    }
    Ok(way)
}

/// A rented server went back through its own backup.
pub fn went_back_written(dirs: &DataDirs, instance: &crate::server::instance::ServerInstance, id: u64) -> Result<()> {
    record::change(dirs, instance, |f| {
        for e in f.entries.iter_mut().filter(|e| e.id == id) {
            (e.state, e.told) = (State::WentBack, true);
        }
    })
}
