//! What became of an update that waited for a start, and the ways back. A folder on this PC answers for itself (its
//! boot record, its mods' states, what waits in `kiln/staged`); a server elsewhere answers through Kiln.Admin.

use super::host::{files_in, inside};
use super::installed::{self, Here};
use super::record::{self, Entry, Moved, Problem, State};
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

/// What a way back would do.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Preview {
    pub entry: Entry,
    /// How it would get to the server as it is now.
    pub how: Reach,
    /// The settings from before the update say something else than today's: the player is asked which to use.
    pub settings_differ: bool,
}

/// What one mod of a waiting update looks like now.
enum Seen {
    Loaded,
    NotYet,
    /// Somebody took it back on the server before it started.
    TakenBack,
    /// It did not load, and what the server says about it.
    Missing(String),
}

fn unit(folder: &str) -> String {
    format!("mod.{folder}")
}

fn safe(folder: &str) -> bool {
    !folder.is_empty() && !folder.starts_with('.') && !folder.contains(['/', '\\'])
}

/// A staged change or a requested rollback of this unit is in the server's folder.
fn waits_on_disk(server: &Path, folder: &str) -> bool {
    safe(folder) && (server.join("kiln/staged/mods").join(folder).join("staged.json").is_file()
        || server.join("kiln/staged/rollback").join(format!("{}.json", unit(folder))).is_file())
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

/// Before a mod folder is written directly: nothing left in `kiln/staged` may undo it at the next start.
pub(super) fn clear_unit(server: &Path, folder: &str) -> Result<()> {
    if !safe(folder) {
        return Ok(());
    }
    if server.join("kiln/staged/tx").join(unit(folder)).join("journal.json").exists() {
        return Err(fail(ErrorCode::Refused, trouble::REFUSED,
            "An earlier change to a mod is not finished. Start the server once so Kiln can finish it, stop it, then try again."));
    }
    drop_staged(server, folder)?;
    for rel in [format!("kiln/staged/probation/{}.json", unit(folder)), format!("kiln/staged/attempts/{}", unit(folder))] {
        let path = inside(server, &rel)?;
        crate::engine_mods::refuse_symlink_path(server, &path)?;
        remove_file(&path)?;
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

/// The newest record of a change to the unit that a start made since `at`.
fn result_since<'a>(results: impl Iterator<Item = &'a Value>, unit: &str, at: &str) -> Option<&'a Value> {
    results.filter(|r| r["unit"] == unit && since(text(&r["finished"]).and_then(parse_rfc3339), at))
        .max_by_key(|r| text(&r["finished"]).and_then(parse_rfc3339))
}

/// A folder on this PC.
struct Local<'a> {
    server: &'a Path,
    here: Here,
    started: Option<i64>,
    /// The mod states of that start; None: it has not written them yet.
    states: Option<Vec<crate::state::ManagedMod>>,
    results: Vec<Value>,
}

impl<'a> Local<'a> {
    fn read(dirs: &DataDirs, host: &dyn Host, server: &'a Path) -> Result<Local<'a>> {
        let started = started(server);
        let states = crate::state::read_mods(server).ok().flatten()
            .filter(|m| started.is_some() && parse_rfc3339(&m.written) >= started).map(|m| m.mods);
        let results = files_in(&server.join("kiln/staged/results"))?.into_iter()
            .filter_map(|(_, file)| std::fs::read(file).ok().and_then(|b| serde_json::from_slice(&b).ok())).collect();
        Ok(Local { server, here: installed::read(dirs, host)?, started, states, results })
    }

    fn look(&self, entry: &Entry, m: &Moved) -> Seen {
        if entry.how == Reach::Staged && waits_on_disk(self.server, &m.folder) {
            return Seen::NotYet;
        }
        let now = self.here.find(m.kind, &m.id);
        let is_new = now.is_some_and(|n| n.version == m.to.version);
        let result = result_since(self.results.iter(), &unit(&m.folder), &entry.at);
        // (nothing waits, no start dealt with it and the folder has something else: it was taken away)
        if !is_new && (entry.how != Reach::Staged || result.is_none()) {
            return Seen::TakenBack;
        }
        if !since(self.started, &entry.at) {
            return Seen::NotYet;
        }
        if m.kind != ModKind::Kiln {
            return if is_new { Seen::Loaded } else { Seen::Missing(String::new()) };
        }
        let Some(states) = &self.states else { return Seen::NotYet };
        let row = states.iter().find(|s| s.id == m.id);
        match row {
            Some(r) if r.state == ManagedState::Pending => Seen::NotYet,
            Some(r) if is_new && r.version.as_deref() == Some(&m.to.version) && r.state != ManagedState::Failed && r.state != ManagedState::Skipped => Seen::Loaded,
            None if is_new && now.is_some_and(|n| !n.enabled) => Seen::Loaded,
            _ => {
                let probation = std::fs::read(self.server.join("kiln/staged/probation").join(format!("{}.json", unit(&m.folder)))).ok()
                    .and_then(|b| serde_json::from_slice::<Value>(&b).ok()).unwrap_or_default();
                let why = result.and_then(|r| text(&r["error"])).or_else(|| text(&probation["error"]))
                    .or_else(|| row.and_then(|r| r.reason.as_deref()));
                Seen::Missing(why.unwrap_or_default().to_string())
            }
        }
    }
}

fn units(list: &Value) -> impl Iterator<Item = &Value> {
    list.get("units").and_then(Value::as_array).into_iter().flatten()
}

fn unit_of<'a>(list: &'a Value, folder: &str) -> &'a Value {
    let unit = unit(folder);
    units(list).find(|u| u["unit"] == unit.as_str()).unwrap_or(&Value::Null)
}

/// A server elsewhere, by what Kiln.Admin says: `list` is `update_list`, `mods` the `mods` op.
fn look_remote(list: &Value, mods: &Value, entry: &Entry, m: &Moved) -> Seen {
    let u = unit_of(list, &m.folder);
    if !u["staged"].is_null() || !u["rollback"].is_null() {
        return Seen::NotYet;
    }
    let is_new = u["current"]["version"] == m.to.version.as_str();
    let results = list.get("results").and_then(Value::as_array).into_iter().flatten();
    let result = result_since(results, &unit(&m.folder), &entry.at);
    if !is_new && result.is_none() {
        return Seen::TakenBack;
    }
    let row = mods.as_array().into_iter().flatten().find(|r| r["id"] == m.id.as_str()).unwrap_or(&Value::Null);
    let state = row["state"].as_str().unwrap_or_default().to_ascii_lowercase();
    match state.as_str() {
        "pending" | "loading" => Seen::NotYet,
        "loaded" | "disabled" | "unloaded" if is_new && row["version"] == m.to.version.as_str() => Seen::Loaded,
        "" if is_new && u["enabled"] == false => Seen::Loaded,
        _ => {
            let why = result.and_then(|r| text(&r["error"])).or_else(|| text(&u["probation"]["error"])).or_else(|| text(&row["error"]));
            Seen::Missing(why.unwrap_or_default().to_string())
        }
    }
}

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
    let seen: Vec<Vec<Seen>> = match instance.local_dir() {
        Ok(server) => {
            let local = Local::read(ctx.dirs, host, server)?;
            waiting.iter().map(|e| e.mods.iter().map(|m| local.look(e, m)).collect()).collect()
        }
        Err(_) => {
            let admin = host.admin()?;
            let list = admin.call("update_list", json!({})).map_err(super::host::refused)?;
            let mods = admin.call("mods", json!({})).map_err(super::host::refused)?;
            waiting.iter().map(|e| e.mods.iter().map(|m| look_remote(&list, &mods, e, m)).collect()).collect()
        }
    };
    let mut done = Vec::new();
    for (mut entry, seen) in waiting.into_iter().zip(seen) {
        if seen.iter().any(|s| matches!(s, Seen::NotYet)) {
            continue;
        }
        if seen.iter().all(|s| matches!(s, Seen::TakenBack)) {
            (entry.state, entry.told) = (State::TakenBack, true);
        } else {
            entry.problems = entry.mods.iter().zip(seen).filter_map(|(m, s)| match s {
                Seen::Missing(why) => Some(Problem { name: m.name.clone(), why }),
                Seen::TakenBack => Some(Problem { name: m.name.clone(), why: String::new() }),
                _ => None,
            }).collect();
            entry.state = if entry.problems.is_empty() { State::Done } else { State::Half };
            if entry.how == Reach::Staged
                && let Ok(server) = instance.local_dir()
            {
                // the Mods page then knows a package the start put there for the launcher's
                for m in entry.mods.iter().filter(|m| m.kind == ModKind::Kiln) {
                    let _ = crate::server::control::record_package(ctx.dirs, server, &m.to);
                }
            }
        }
        done.push(entry);
    }
    record::change(ctx.dirs, instance, |f| {
        for e in &mut f.entries {
            if let Some(new) = done.iter().find(|d| d.id == e.id) {
                *e = new.clone();
            }
        }
    })?;
    Ok(done)
}

fn has_started() -> Error {
    Error::new(ErrorCode::Conflict, "The server has started with this update already. Use Go back instead.")
}

fn changed(name: &str) -> Error {
    Error::new(ErrorCode::Conflict, format!("{name} changed on the server since. Change it on the server's Mods page."))
}

/// Cancels what waits on the server for a start.
fn cancel(host: &dyn Host, entry: &Entry) -> Result<()> {
    if host.running() {
        let admin = host.admin()?;
        let list = admin.call("update_list", json!({})).map_err(super::host::refused)?;
        let mut waits = Vec::new();
        for m in &entry.mods {
            let u = unit_of(&list, &m.folder);
            if !u["rollback"].is_null() || u["staged"]["removal"] == true || u["staged"]["version"] == m.to.version.as_str() {
                waits.push(unit(&m.folder));
            } else if u["current"]["version"] == m.to.version.as_str() {
                return Err(has_started());
            }
        }
        if waits.is_empty() {
            return Err(has_started());
        }
        for unit in waits {
            admin.call("update_cancel", json!({ "unit": unit })).map_err(super::host::refused)?;
        }
        return Ok(());
    }
    let server = host.instance().local_dir()?;
    let here = installed::read_folder(host)?;
    let started = entry.mods.iter().any(|m| !waits_on_disk(server, &m.folder)
        && here.iter().any(|(id, version)| id == &m.id && version == &m.to.version));
    if started || !entry.mods.iter().any(|m| waits_on_disk(server, &m.folder)) {
        return Err(has_started());
    }
    entry.mods.iter().try_for_each(|m| drop_staged(server, &m.folder))
}

/// Takes a waiting update back, before the server has started with it.
pub fn take_back(ctx: &Ctx, host: &dyn Host, id: u64, progress: &mut dyn Progress) -> Result<Entry> {
    let instance = host.instance();
    let _one = record::hold(ctx.dirs, instance)?;
    let mut entry = record::get(ctx.dirs, instance, id)?;
    if entry.state != State::Waiting {
        return Err(has_started());
    }
    match entry.how {
        Reach::Staged => cancel(host, &entry)?,
        Reach::Direct => {
            if host.running() {
                return Err(fail(ErrorCode::GameRunning, trouble::NEEDS_STOP, "Stop the server to take this back."));
            }
            if since(started(instance.local_dir()?), &entry.at) {
                return Err(has_started());
            }
            revert(ctx, host, &entry, progress)?;
        }
        Reach::Rented => return Err(Error::invalid("A rented server goes back through its own backup.")),
    }
    (entry.state, entry.told) = (State::TakenBack, true);
    record::change(ctx.dirs, instance, |f| {
        for e in &mut f.entries {
            if e.id == id {
                *e = entry.clone();
            } else if Some(e.id) == entry.back_of && e.state == State::WentBack {
                // the way back was taken back: what it went back from stands again
                e.state = State::Done;
            }
        }
    })?;
    Ok(entry)
}

fn want_done(entry: &Entry) -> Result<()> {
    match entry.state {
        State::Done | State::Half => Ok(()),
        State::Waiting => Err(Error::new(ErrorCode::Conflict, "The server hasn't started with this update yet. Take it back instead.")),
        State::TakenBack | State::WentBack => Err(Error::new(ErrorCode::Conflict, "This update was taken back already.")),
    }
}

/// What going back from the update `id` would do.
pub fn preview(ctx: &Ctx, host: &dyn Host, id: u64) -> Result<Preview> {
    let entry = record::get(ctx.dirs, host.instance(), id)?;
    want_done(&entry)?;
    let how = reach(host)?;
    let settings_differ = how != Reach::Rented && settings::differs(ctx.dirs, host, id)?;
    Ok(Preview { entry, how, settings_differ })
}

/// The Library still has the version from before.
fn earlier(dirs: &DataDirs, name: &str, from: &LibraryRef) -> Result<LibraryRef> {
    if from.hash.is_empty() || crate::library::record(dirs, from).is_err() {
        return Err(Error::not_found(format!("The Library doesn't have {name} {} any more, so it can't be put back.", from.version)));
    }
    Ok(from.clone())
}

/// A stopped server's folder, back to what it had before the update.
fn revert(ctx: &Ctx, host: &dyn Host, entry: &Entry, progress: &mut dyn Progress) -> Result<()> {
    let instance = host.instance();
    let server = instance.local_dir()?;
    let here = installed::read(ctx.dirs, host)?;
    for m in &entry.mods {
        let now = here.find(m.kind, &m.id).map(|n| n.version.as_str());
        if now != Some(m.to.version.as_str()) && now != m.from.as_ref().map(|f| f.version.as_str()) {
            return Err(changed(&m.name));
        }
        // (the Library is asked before anything changes)
        if entry.backup.is_none()
            && let Some(from) = &m.from
        {
            earlier(ctx.dirs, &m.name, from)?;
        }
    }
    for m in &entry.mods {
        clear_unit(server, &m.folder)?;
    }
    if let Some(backup) = &entry.backup {
        manage::undo(ctx.dirs, instance, backup, progress)?;
    }
    let here = installed::read(ctx.dirs, host)?;
    let mut refs = Vec::new();
    let mut added = Vec::new();
    for m in &entry.mods {
        let Some(now) = here.find(m.kind, &m.id) else { continue };
        match &m.from {
            Some(from) if now.version != from.version => refs.push(earlier(ctx.dirs, &m.name, from)?),
            Some(_) => {}
            None => added.push(ModTarget { kind: Some(m.kind), folder: now.folder.clone() }),
        }
    }
    if !refs.is_empty() {
        // (going back to what the server had: its players saw this before)
        add::add_with(ctx.dirs, instance, &refs, AddOptions { replace_by_hand: false, changes_characters: true }, progress)?;
    }
    if !added.is_empty() {
        manage::remove(ctx.dirs, instance, &added, RemoveOptions { by_hand: false, skill_costs: true }, progress)?;
    }
    for m in entry.mods.iter().filter(|m| m.switched_on) {
        manage::switch(instance, &m.folder, false, SwitchOptions { skill_costs: true, changes_characters: true })?;
    }
    Ok(())
}

/// A running server: what goes back is asked of Kiln.Admin, for the next start.
fn stage_back(ctx: &Ctx, host: &dyn Host, entry: &Entry, progress: &mut dyn Progress) -> Result<()> {
    if entry.mods.iter().any(|m| m.kind != ModKind::Kiln || m.switched_on) {
        return Err(fail(ErrorCode::GameRunning, trouble::NEEDS_STOP, "Going back from this update needs the server stopped."));
    }
    let admin = host.admin()?;
    let list = admin.call("update_list", json!({})).map_err(super::host::refused)?;
    for m in &entry.mods {
        let now = &unit_of(&list, &m.folder)["current"]["version"];
        let before = m.from.as_ref().is_some_and(|f| *now == f.version.as_str());
        if *now != m.to.version.as_str() && !before {
            return Err(changed(&m.name));
        }
    }
    for m in &entry.mods {
        let u = unit_of(&list, &m.folder);
        if !u["staged"].is_null() || !u["rollback"].is_null() {
            admin.call("update_cancel", json!({ "unit": unit(&m.folder) })).map_err(super::host::refused)?;
        }
    }
    let mut asked: Vec<String> = Vec::new();
    let mut older = Vec::new();
    let done = (|| -> Result<()> {
        // what needs another goes first
        for m in entry.mods.iter().rev() {
            let u = unit_of(&list, &m.folder);
            match &m.from {
                None => {
                    admin.call("update_remove", json!({ "folder": m.folder, "id": m.id, "by": put::by() })).map_err(super::host::refused)?;
                    asked.push(unit(&m.folder));
                }
                Some(from) if u["current"]["version"] == from.version.as_str() => {}
                Some(from) if u["previous"]["version"] == from.version.as_str() => {
                    admin.call("update_rollback", json!({ "unit": unit(&m.folder) })).map_err(super::host::refused)?;
                    asked.push(unit(&m.folder));
                }
                Some(from) => older.push(ReadyMod { kind: m.kind, id: m.id.clone(), name: m.name.clone(), from: Some(m.to.clone()),
                    to: earlier(ctx.dirs, &m.name, from)?, switch_on: false }),
            }
        }
        if !older.is_empty() {
            let here = installed::read(ctx.dirs, host)?;
            put::stage(ctx, host, &here, &older, &mut false, progress)?;
        }
        Ok(())
    })();
    if done.is_err() {
        for unit in asked {
            let _ = admin.call("update_cancel", json!({ "unit": unit }));
        }
    }
    done
}

/// Goes back from the update `id`: every mod of it to the version it had. Today's settings are copied first, so
/// neither set is lost; `choice` says which the server has afterwards. -> the entry that now waits for a start.
pub fn go_back(ctx: &Ctx, host: &dyn Host, id: u64, choice: SettingsChoice, progress: &mut dyn Progress) -> Result<Entry> {
    let instance = host.instance();
    let _one = record::hold(ctx.dirs, instance)?;
    let mut entry = record::get(ctx.dirs, instance, id)?;
    want_done(&entry)?;
    let how = reach(host)?;
    if how == Reach::Rented || entry.how == Reach::Rented {
        return Err(Error::invalid("A rented server goes back through its own backup."));
    }
    let ids: Vec<String> = entry.mods.iter().map(|m| m.id.clone()).collect();
    let others: Vec<String> = installed::read(ctx.dirs, host)?.mods.iter().map(|m| m.id.clone()).collect();
    settings::keep(ctx.dirs, host, id, "today", &ids, &others)?;
    progress.stage("switch");
    match how {
        Reach::Staged => stage_back(ctx, host, &entry, progress)?,
        _ => revert(ctx, host, &entry, progress)?,
    }
    if choice == SettingsChoice::Before {
        settings::put_back(ctx.dirs, host, id)?;
    }
    (entry.state, entry.told) = (State::WentBack, true);
    record::change(ctx.dirs, instance, |f| {
        for e in &mut f.entries {
            if e.id == id {
                *e = entry.clone();
            }
        }
    })?;
    let back: Vec<Moved> = entry.mods.iter().filter_map(|m| {
        let from = m.from.clone()?;
        Some(Moved { from: Some(m.to.clone()), to: from, switched_on: false, ..m.clone() })
    }).collect();
    if back.is_empty() {
        return Ok(entry);
    }
    let new = record::add(ctx.dirs, instance, Entry { id: 0, at: crate::util::now_rfc3339(), how, automatic: false, mods: back, backup: None,
        state: State::Waiting, problems: Vec::new(), notes: Vec::new(), told: false, back_of: Some(id) })?;
    record::get(ctx.dirs, instance, new)
}

/// A rented server went back through its own backup.
pub fn went_back_written(dirs: &DataDirs, instance: &crate::server::instance::ServerInstance, id: u64) -> Result<()> {
    record::change(dirs, instance, |f| {
        for e in f.entries.iter_mut().filter(|e| e.id == id) {
            (e.state, e.told) = (State::WentBack, true);
        }
    })
}
