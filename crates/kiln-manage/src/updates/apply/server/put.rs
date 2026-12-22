//! Putting an update in: the new versions downloaded into the Library once, then the way the server takes them. A group
//! goes in whole or not at all; what was staged for a group that fails is canceled again.

use super::host::{files_in, refused, Admin};
use super::installed::{self, Here};
use super::record::{self, Entry, Moved, State};
use super::{fail, reach, settings, trouble, Host, Reach};
use crate::library::{LibraryRef, TempDir};
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::semver::{ApiRequirement, SemVersion};
use crate::server::add::{self, AddOptions};
use crate::server::effects;
use crate::server::instance::{InstanceKind, ServerInstance, ServerRunner};
use crate::server::manage::{self, SwitchOptions};
use crate::task::Progress;
use crate::updates::apply::env::{self, Runtime};
use crate::updates::apply::{download, planning::canceled, Ctx, Failed, Fetched, Outcome, Plan, Ready, ReadyMod, Switched};
use crate::updates::choice;
use crate::{Error, ErrorCode, Result};
use serde_json::{json, Value};

/// [`crate::updates::apply::fetch`] for a server's plan: the groups downloaded, checked and in the Library, each with
/// what it needs there. Nothing on the server changes.
pub fn fetch(ctx: &Ctx, host: &dyn Host, plan: &Plan, groups: Option<&[String]>, progress: &mut dyn Progress) -> Result<Fetched> {
    let here = installed::read(ctx.dirs, host)?;
    if plan.profile != here.profile.id {
        return Err(Error::invalid("That plan is another server's."));
    }
    let games = here.runtime(ctx.dirs, host);
    let _alone = download::alone(ctx.dirs, progress)?;
    download::drop_old(ctx.dirs);
    let mut out = Fetched::default();
    let mut got = Vec::new();
    for group in plan.groups.iter().filter(|g| groups.is_none_or(|ids| ids.contains(&g.id))) {
        canceled(progress)?;
        progress.stage("download");
        match download::download_group(ctx, &here.profile, group, progress) {
            Ok(g) => got.push(g),
            Err(e) if e.code == ErrorCode::Canceled => return Err(e),
            Err(error) => out.failed.push(Failed {
                group: group.id.clone(),
                names: group.mods.iter().map(|m| m.name.clone()).collect(),
                mods: group.mods.iter().map(|m| choice::key(m.kind, &m.id)).collect(),
                error,
                api: None,
            }),
        }
    }
    for mut group in download::merged(ctx.dirs, got)? {
        canceled(progress)?;
        let own = Ready { profile: String::new(), created: String::new(), group: group.group.clone(), mods: group.mods.clone(), notes: Vec::new() };
        let done = download::complete(ctx.dirs, &here.profile, &mut group).map_err(|e| (e, None)).and_then(|()| {
            match obstacle(ctx.dirs, &here, &games, &group.mods) {
                Some(why) => Err(why),
                None => Ok(()),
            }
        });
        match done {
            Ok(()) => out.ready.push(Ready { profile: here.profile.id.clone(), created: String::new(), group: group.group, mods: group.mods, notes: group.notes }),
            Err((error, api)) => out.failed.push(Failed::of(&own, error, api)),
        }
    }
    Ok(out)
}

/// What would not load on the server after the change: a new version that needs a newer Kiln or a mod the server does
/// not have, and a mod on the server that the new version would no longer do for.
fn obstacle(dirs: &DataDirs, here: &Here, games: &[Runtime], mods: &[ReadyMod]) -> Option<(Error, Option<String>)> {
    let has_api = games.iter().filter_map(|g| g.kiln.as_ref()).find_map(|(_, api)| SemVersion::try_parse(api));
    for m in mods {
        let Some(manifest) = env::manifest(dirs, &m.to) else { continue };
        if let (Some(has), Ok(needs)) = (&has_api, ApiRequirement::try_parse(&manifest.api_version))
            && !needs.admits_here(has)
        {
            let api = manifest.api_version;
            let message = format!("{} {} needs a newer Kiln on this server (mod API {api}). Update Kiln there first.", m.name, m.to.version);
            return Some((Error::new(ErrorCode::Unsupported, message), Some(api)));
        }
        for (id, range) in env::needs(dirs, &m.to) {
            let have = mods.iter().find(|x| x.kind == m.kind && x.id == id).map(|x| x.to.version.as_str())
                .or_else(|| here.find(m.kind, &id).filter(|x| x.enabled || mods.iter().any(|g| g.id == id)).map(|x| x.version.as_str()))
                .or_else(|| here.kilns.iter().find(|(kind, own, _)| *kind == m.kind && *own == id).map(|(_, _, v)| v.as_str()));
            if !have.is_some_and(|v| download::satisfies(v, &range)) {
                let message = format!("{} {} needs {id} {range}, which this server doesn't have. It stays as it is.", m.name, m.to.version);
                return Some((Error::new(ErrorCode::Refused, message), None));
            }
        }
    }
    for other in here.mods.iter().filter(|o| o.enabled && !mods.iter().any(|m| m.kind == o.kind && m.id == o.id)) {
        for (id, range) in env::needs(dirs, &other.from) {
            if let Some(m) = mods.iter().find(|m| m.kind == other.kind && m.id == id)
                && !download::satisfies(&m.to.version, &range)
            {
                let name = env::name_of(dirs, &other.from);
                let message = format!("Updating {} would stop {name} from loading (it needs {id} {range}). It waits.", m.name);
                return Some((Error::new(ErrorCode::Refused, message).with_detail(json!({ "stops": name })), None));
            }
        }
    }
    None
}

/// Puts one downloaded group on the server: staged while it runs, written while it is stopped. `Ok(Outcome::Failed)`:
/// it stays as it was, with why. `automatic`: nobody pressed a button for it. `agreed`: the player said yes to mods
/// that change characters when players join; without it such a group fails with `consent_required`, as adding one does.
pub fn put(ctx: &Ctx, host: &dyn Host, ready: &Ready, automatic: bool, agreed: bool, progress: &mut dyn Progress) -> Result<Outcome> {
    match put_in(ctx, host, ready, automatic, agreed, progress) {
        Ok(done) => Ok(Outcome::Updated(done)),
        Err(e) if e.code == ErrorCode::Canceled => Err(e),
        Err(e) => Ok(Outcome::Failed(Failed::of(ready, e, None))),
    }
}

/// The group with what comes first in front: a mod is staged after the ones it needs.
fn ordered(dirs: &DataDirs, mods: &[ReadyMod]) -> Vec<ReadyMod> {
    let mut left: Vec<ReadyMod> = mods.to_vec();
    let mut out: Vec<ReadyMod> = Vec::new();
    while !left.is_empty() {
        let free = left.iter().position(|m| env::needs(dirs, &m.to).iter().all(|(id, _)| !left.iter().any(|x| &x.id == id)));
        out.push(left.remove(free.unwrap_or(0)));
    }
    out
}

fn moved(m: &ReadyMod, folder: String) -> Moved {
    Moved { kind: m.kind, id: m.id.clone(), name: m.name.clone(), folder, from: m.from.clone(), to: m.to.clone(), switched_on: m.switch_on }
}

/// What [`put`] would ask a yes to before it puts `ready` in: [`joins`] for the server as it is now.
pub fn consent(ctx: &Ctx, host: &dyn Host, ready: &Ready) -> Result<Vec<Value>> {
    Ok(joins(ctx.dirs, &installed::read(ctx.dirs, host)?, &ready.mods))
}

/// The mods of the group that change characters when players join, by the new version's words or the old one's.
pub(super) fn joins(dirs: &DataDirs, here: &Here, mods: &[ReadyMod]) -> Vec<Value> {
    mods.iter().filter_map(|m| {
        Some(effects::of_entry(dirs, &m.to)).filter(|fx| fx.changes_characters.is_some())
            .or_else(|| here.find(m.kind, &m.id).map(|n| n.effects.clone()))
            .and_then(|fx| fx.ask_item(&m.id, &m.name))
    }).collect()
}

fn put_in(ctx: &Ctx, host: &dyn Host, ready: &Ready, automatic: bool, agreed: bool, progress: &mut dyn Progress) -> Result<Switched> {
    let instance = host.instance();
    let _one = record::hold(ctx.dirs, instance)?;
    let how = reach(host)?;
    if how == Reach::Rented {
        return Err(Error::invalid("A rented server is written through its own plan."));
    }
    let here = installed::read(ctx.dirs, host)?;
    if ready.profile != here.profile.id {
        return Err(Error::invalid("That update is another server's."));
    }
    for m in &ready.mods {
        let now = here.find(m.kind, &m.id);
        let same = match &m.from {
            Some(from) => now.is_some_and(|n| n.from.version == from.version && n.from.hash == from.hash),
            None => now.is_none(),
        };
        if !same {
            return Err(Error::new(ErrorCode::Conflict, format!("{} changed on the server meanwhile. Check for updates again.", m.name)));
        }
        if now.is_some_and(|n| n.by_hand) {
            return Err(Error::new(ErrorCode::Refused, super::by_hand(&m.name)));
        }
    }
    if how == Reach::Staged && ready.mods.iter().any(|m| m.kind != ModKind::Kiln || m.switch_on) {
        return Err(fail(ErrorCode::GameRunning, trouble::NEEDS_STOP, "This update can only go in while the server is stopped. Stop it, then update."));
    }
    let games = here.runtime(ctx.dirs, host);
    if let Some((error, _)) = obstacle(ctx.dirs, &here, &games, &ready.mods) {
        return Err(error);
    }
    let asks = if agreed { Vec::new() } else { joins(ctx.dirs, &here, &ready.mods) };
    if !asks.is_empty() {
        let said: Vec<String> = asks.iter().map(effects::said).collect();
        return Err(Error::new(ErrorCode::ConsentRequired, format!("Confirm first. {}.", said.join(". ")))
            .with_detail(json!({ "byHand": [], "changesCharacters": asks })));
    }
    progress.stage("switch");
    let planned = ready.mods.iter().map(|m| moved(m, here.find(m.kind, &m.id).map_or_else(|| m.id.clone(), |n| n.folder.clone()))).collect();
    let id = record::add(ctx.dirs, instance, Entry { id: 0, at: crate::util::now_rfc3339(), how, automatic, mods: planned, backup: None,
        state: State::Waiting, problems: Vec::new(), notes: ready.notes.clone(), told: false, back_of: None })?;
    let ids: Vec<String> = ready.mods.iter().map(|m| m.id.clone()).collect();
    let others: Vec<String> = here.mods.iter().map(|m| m.id.clone()).collect();
    // (part of a group staged on a server that stopped answering)
    let mut left = false;
    let done = settings::keep(ctx.dirs, host, id, "before", &ids, &others).and_then(|()| match how {
        Reach::Staged => stage(ctx, host, &here, &ready.mods, &mut left, progress).map(|mods| (mods, None)),
        _ => write(ctx, host, &here, &ready.mods, progress),
    });
    let (mods, backup) = match done {
        Ok(x) => x,
        // the entry stays: it can be taken back once the server answers, and is looked at after the next start
        Err(e) if left => {
            return Err(fail(e.code, trouble::SILENT, "The connection broke off in the middle, and part of this update may be waiting on the \
                server already. When the server answers again, take it back under this server's updates, or restart and look what loaded."));
        }
        Err(e) => {
            record::change(ctx.dirs, instance, |f| f.entries.retain(|x| x.id != id))?;
            settings::forget(ctx.dirs, instance, id);
            return Err(e);
        }
    };
    // an older version of these that still waited is replaced by this one
    record::change(ctx.dirs, instance, |f| {
        for e in f.entries.iter_mut().filter(|e| e.id != id && e.state == State::Waiting) {
            e.mods.retain(|old| !mods.iter().any(|m| m.kind == old.kind && m.id == old.id));
        }
        f.entries.retain(|e| !e.mods.is_empty());
        if let Some(e) = f.entries.iter_mut().find(|e| e.id == id) {
            e.mods = mods.clone();
            e.backup = backup.clone();
        }
    })?;
    Ok(Switched { profile: ready.profile.clone(), group: ready.group.clone(), mods: ready.mods.clone(), notes: ready.notes.clone(),
        activated: Vec::new(), not_activated: Vec::new(), history: id })
}

/// A stand-in server folder, so a unit is laid out exactly as the Mods page's own add would write it.
fn scratch(at: &std::path::Path) -> ServerInstance {
    ServerInstance {
        id: "kiln-update-stage".into(),
        name: "kiln-update-stage".into(),
        kind: InstanceKind::Local,
        dir: Some(at.to_path_buf()),
        port: 0,
        query_port: 0,
        wine: None,
        policy: "any".into(),
        source: "launcher".into(),
        remote: None,
        // (no process is ever looked for, as with a rented server's copy)
        runner: ServerRunner::Rented,
        prefix: None,
        backup_dir: None,
        kilnctl: None,
        stop_timeout_s: 0,
    }
}

pub(super) fn by() -> String {
    format!("kiln-launcher {}", crate::VERSION)
}

/// Stages every mod of the group through Kiln.Admin. One that is refused takes the group's earlier ones back. `left`
/// is set when the server stopped answering and one could not be taken back.
pub(super) fn stage(ctx: &Ctx, host: &dyn Host, here: &Here, mods: &[ReadyMod], left: &mut bool, progress: &mut dyn Progress) -> Result<Vec<Moved>> {
    let admin = host.admin()?;
    // our own update of the same mod that still waits gives way to this one
    let waiting = super::entries(ctx.dirs, host.instance())?;
    let list = admin.call("update_list", json!({})).map_err(refused)?;
    for unit in list.get("units").and_then(Value::as_array).into_iter().flatten().filter(|u| !u["staged"].is_null()) {
        let ours = mods.iter().any(|m| unit["id"] == m.id.as_str() && waiting.iter().any(|e| {
            e.state == State::Waiting && e.mods.iter().any(|x| x.id == m.id && unit["staged"]["version"] == x.to.version.as_str())
        }));
        if ours {
            admin.call("update_cancel", json!({ "unit": unit["unit"] })).map_err(refused)?;
        }
    }
    let root = crate::updates::root_of(ctx.dirs);
    std::fs::create_dir_all(&root).map_err(crate::util::io_at(&root, "creating"))?;
    let scratch_dir = TempDir::new(&root, "stage")?;
    std::fs::create_dir_all(scratch_dir.path().join("kiln"))?;
    let refs: Vec<LibraryRef> = mods.iter().map(|m| m.to.clone()).collect();
    crate::server::control::sync_add(ctx.dirs, &scratch(scratch_dir.path()), &refs, progress)?;
    let mut units: Vec<String> = Vec::new();
    let mut out = Vec::new();
    for m in ordered(ctx.dirs, mods) {
        let one = canceled(progress).and_then(|()| {
            let unit = Unit::of(ctx, here, &m)?;
            stage_one(host, admin.as_ref(), scratch_dir.path(), &m, &unit).inspect_err(|e| {
                // (an answer that never came: it may be staged all the same)
                if lost(e) {
                    units.push(format!("mod.{}", unit.folder));
                }
            }).map(|()| unit)
        });
        match one {
            Ok(unit) => {
                units.push(format!("mod.{}", unit.folder));
                out.push(moved(&m, unit.folder));
            }
            Err(e) => {
                for unit in units {
                    if admin.call("update_cancel", json!({ "unit": unit })).is_err_and(|c| lost(&c)) {
                        *left = true;
                    }
                }
                return Err(if e.code == ErrorCode::Canceled { e } else { refused(e) });
            }
        }
    }
    Ok(out)
}

/// The connection, not the server's answer, is what failed.
fn lost(e: &Error) -> bool {
    matches!(e.code, ErrorCode::Network | ErrorCode::Timeout)
}

/// What a mod is staged as.
struct Unit {
    /// Its name under `kiln/mods` afterwards: a folder, or a package file.
    folder: String,
    package: bool,
}

impl Unit {
    fn of(ctx: &Ctx, here: &Here, m: &ReadyMod) -> Result<Unit> {
        let record = crate::library::record(ctx.dirs, &m.to)?;
        if let Some(file) = crate::mod_package::payload(&record) {
            return Ok(Unit { folder: file.to_string(), package: true });
        }
        // (its folder there, unless what is there now is a package)
        let folder = here.find(m.kind, &m.id).map(|n| n.folder.as_str()).filter(|f| !f.to_ascii_lowercase().ends_with(".kiln")).unwrap_or(&m.id);
        Ok(Unit { folder: folder.to_string(), package: false })
    }
}

fn stage_one(host: &dyn Host, admin: &dyn Admin, scratch: &std::path::Path, m: &ReadyMod, unit: &Unit) -> Result<()> {
    let local = scratch.join("kiln/mods").join(if unit.package { unit.folder.as_str() } else { m.id.as_str() });
    let nonce = crate::hash::hex(&crate::util::random_bytes::<6>()?);
    // (a package's source must be named `.kiln`)
    let name = format!("update-{nonce}-{}", if unit.package { unit.folder.as_str() } else { m.id.as_str() });
    let mut args = json!({ "kind": "mod", "id": m.id, "label": "update", "by": by() });
    if !unit.package {
        args["folder"] = unit.folder.as_str().into();
        let files = files_in(&local)?.into_iter()
            .map(|(path, file)| Ok(json!({ "path": path, "sha256": crate::hash::sha256_file(&file)?.0 })))
            .collect::<Result<Vec<Value>>>()?;
        args["files"] = files.into();
    }
    args["source"] = host.send(&local, &name)?.into();
    let answer = admin.call("update_stage", args);
    host.unsend(&name);
    answer.map(|_| ())
}

/// The Mods page's own add on a stopped server, with what it replaces kept in the server's mod backups.
fn write(ctx: &Ctx, host: &dyn Host, here: &Here, mods: &[ReadyMod], progress: &mut dyn Progress) -> Result<(Vec<Moved>, Option<String>)> {
    let instance = host.instance();
    let server = instance.local_dir()?;
    // an update staged while it ran and never started would undo this one at the next start
    for m in mods {
        if let Some(now) = here.find(m.kind, &m.id) {
            super::back::clear_unit(server, &now.folder)?;
        }
    }
    let refs: Vec<LibraryRef> = mods.iter().map(|m| m.to.clone()).collect();
    // (the player was asked above, with the same words the add would use)
    let added = add::add_with(ctx.dirs, instance, &refs, AddOptions { replace_by_hand: false, changes_characters: true }, progress)?;
    let mut out = Vec::new();
    for m in mods {
        let item = added.items.iter().find(|i| i.entry.kind == m.kind && i.entry.id == m.id);
        let folder = item.and_then(|i| i.to.as_deref()).and_then(|to| to.rsplit('/').next()).map(str::to_string)
            .or_else(|| here.find(m.kind, &m.id).map(|n| n.folder.clone())).unwrap_or_else(|| m.id.clone());
        if m.switch_on {
            manage::switch(instance, &folder, true, SwitchOptions::default())?;
        }
        out.push(moved(m, folder));
    }
    Ok((out, added.backup))
}

/// What a rented server got through its own plan, for its "What changed". `backup`: the plan's.
pub fn record_written(dirs: &DataDirs, host: &dyn Host, mods: &[ReadyMod], backup: Option<String>) -> Result<u64> {
    let here = installed::read(dirs, host)?;
    let mods = mods.iter().map(|m| moved(m, here.find(m.kind, &m.id).map_or_else(|| m.id.clone(), |n| n.folder.clone()))).collect();
    // (file access shows nothing of a start, so there is nothing to wait for)
    record::add(dirs, host.instance(), Entry { id: 0, at: crate::util::now_rfc3339(), how: Reach::Rented, automatic: false, mods, backup,
        state: State::Done, problems: Vec::new(), notes: Vec::new(), told: true, back_of: None })
}
