//! Mod updates on a server (kiln_mod_updates::apply::server): a server stands where a profile does, as
//! `@server.<id>`, so the window and its words are the profile's. Kiln never starts or stops a server for an update.

use super::imp::{say_kiln, wanted};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::server::instance::{self, ServerInstance, ServerRunner};
use kiln_manage::task::{NoProgress, Progress};
use kiln_mod_updates::apply::server::{self, Entry, Host, Live, Reach, SettingsChoice, State};
use kiln_mod_updates::apply::{self, Ctx, Outcome, Plan, Ready};
use kiln_mod_updates::{auto, before, choice, history};
use kiln_manage::updates::ModUpdateStatus;
use kiln_manage::Error;
use serde_json::{json, Value};

fn live(server: &str) -> Result<Live, Error> {
    Ok(Live::new(instance::get(server)?))
}

fn value<T: serde::Serialize>(v: T) -> Result<Value, Error> {
    kiln_launcher_lib::commands::app::to_value(v)
}

/// Why the server cannot take updates as it is, for the interface's own sentence. `said`: the server's own words.
fn problem(e: &Error) -> Value {
    let of = |key: &str| e.detail.as_ref().map(|d| d[key].clone()).unwrap_or(Value::Null);
    json!({ "kind": of("server"), "message": e.message, "said": of("said") })
}

/// Versions that already wait for the server's next start.
fn pending(entries: &[Entry]) -> Vec<(ModKind, String, String)> {
    entries.iter().filter(|e| e.state == State::Waiting).flat_map(|e| &e.mods)
        .map(|m| (m.kind, m.id.clone(), m.to.version.clone())).collect()
}

/// The server's mod rows: what each may do, what waits for a start, what can be taken back. Also looks at what waited,
/// if the server has started since.
pub(super) fn rows(dirs: &DataDirs, ctx: &Ctx, server: &str, statuses: &[ModUpdateStatus]) -> Result<Value, Error> {
    let host = live(server)?;
    let instance = host.instance().clone();
    // (a server that cannot be reached is said below, by the same question)
    let _ = server::check(ctx, &host);
    let reach = server::reach(&host);
    let entries = server::entries(dirs, &instance).unwrap_or_default();
    let waits = pending(&entries);
    let (mut offered, blocked, trouble) = match server::offers(ctx, &host, statuses) {
        Ok(o) => (o.offered, o.blocked, reach.as_ref().err().map(problem)),
        Err(e) => (Vec::new(), Vec::new(), Some(problem(&e))),
    };
    offered.retain(|o| !waits.iter().any(|(kind, id, version)| *kind == o.kind && *id == o.id && *version == o.version));
    let mut blocked = value(blocked)?;
    say_kiln(&mut blocked);
    // the newest update that brought each version; the page shows it where that version is still installed
    let mut back: Vec<Value> = Vec::new();
    for e in entries.iter().filter(|e| matches!(e.state, State::Done | State::Half)) {
        for m in e.mods.iter().filter(|m| !m.removed) {
            let Some(from) = &m.from else { continue };
            if !back.iter().any(|b| b["kind"] == m.kind.as_str() && b["id"] == m.id.as_str()) {
                back.push(json!({ "kind": m.kind.as_str(), "id": m.id, "history": e.id, "version": from.version, "hash": from.hash, "to": m.to.version }));
            }
        }
    }
    let loaded = choice::load(dirs);
    let local = instance.dir.is_some() && !matches!(instance.runner, ServerRunner::Rented | ServerRunner::Control);
    Ok(json!({
        "offered": offered,
        "blocked": blocked,
        "packs": [],
        "goBack": back,
        "queued": [],
        "waiting": server::waiting_automatic(dirs, &instance).unwrap_or_default(),
        "choices": loaded.choices,
        "trouble": loaded.trouble,
        "updates": entries.len(),
        "news": [],
        "server": {
            "id": instance.id,
            "reach": reach.ok(),
            "problem": trouble,
            "canAuto": local,
            "auto": local && choice::load(dirs).choices.server_on(&instance.id),
            "pending": entries.iter().filter(|e| e.state == State::Waiting).collect::<Vec<_>>(),
            "report": entries.iter().filter(|e| !e.told && matches!(e.state, State::Done | State::Half)).collect::<Vec<_>>(),
        },
    }))
}

/// The plan of what Update would do on the server, with `live`: how it would go in ("staged", "direct", "rented").
pub(super) fn plan(dirs: &DataDirs, ctx: &Ctx, server: &str, statuses: Vec<ModUpdateStatus>, mods: Option<&[String]>, confirmed: &[String])
                   -> Result<Value, Error> {
    let host = live(server)?;
    let waits = pending(&server::entries(dirs, host.instance()).unwrap_or_default());
    let statuses: Vec<ModUpdateStatus> = statuses.into_iter().filter(|s| {
        let r = &s.library_ref;
        let version = s.candidate_version.as_deref().unwrap_or(&r.version);
        !waits.iter().any(|(kind, id, v)| *kind == r.kind && *id == r.id && v == version)
    }).collect();
    let mut plan = value(server::plan(ctx, &host, &wanted(ctx, statuses, mods, confirmed), &mut NoProgress)?)?;
    say_kiln(&mut plan["blocked"]);
    plan["live"] = value(server::reach(&host)?)?;
    Ok(plan)
}

/// Downloads the plan's groups and puts in the ones that need no further yes; `asks` wait for one ([`switch`]). A rented
/// server: everything downloaded comes back in `handOver`, for its own page's plan.
pub(super) fn run(ctx: &Ctx, plan: &Plan, groups: Option<&[String]>, brought: impl Fn(&Ready) -> Vec<String>, progress: &mut dyn Progress)
                  -> Result<(Vec<Outcome>, Value), Error> {
    let host = live(server::server_of(&plan.profile).unwrap_or_default())?;
    let fetched = server::fetch(ctx, &host, plan, groups, progress)?;
    let how = server::reach(&host)?;
    let mut outcomes: Vec<Outcome> = fetched.failed.into_iter().map(Outcome::Failed).collect();
    let (mut asks, mut hand_over) = (Vec::new(), Vec::new());
    for ready in fetched.ready {
        if how == Reach::Rented {
            hand_over.push(ready);
            continue;
        }
        let brings = brought(&ready);
        let joins = server::consent(ctx, &host, &ready)?;
        if brings.is_empty() && joins.is_empty() {
            outcomes.push(server::put(ctx, &host, &ready, false, false, progress)?);
            continue;
        }
        let mut ask = value(&ready)?;
        ask["brings"] = value(brings)?;
        ask["joins"] = joins.into();
        asks.push(ask);
    }
    Ok((outcomes, json!({ "asks": asks, "handOver": hand_over, "live": how })))
}

/// The player said yes to an entry of `asks`.
pub(super) fn switch(ctx: &Ctx, ready: &Ready) -> Result<Outcome, Error> {
    let host = live(server::server_of(&ready.profile).unwrap_or_default())?;
    server::put(ctx, &host, ready, false, true, &mut NoProgress)
}

/// "What changed" for a server, newest first, in the shape of a profile's list and `server` beside it.
pub(super) fn changes(dirs: &DataDirs, server: &str) -> Result<Value, Error> {
    let host = live(server)?;
    let profile = server::profile_id(server);
    let list = server::entries(dirs, host.instance())?.into_iter().map(|e| {
        // (`names` are the changes' own, in their order)
        let changed: Vec<_> = e.mods.iter().filter(|m| !m.removed).filter_map(|m| Some((m, m.from.clone()?))).collect();
        let entry = history::Entry {
            id: e.id,
            at: e.at.clone(),
            profile: profile.clone(),
            created: String::new(),
            names: changed.iter().map(|(m, _)| m.name.clone()).collect(),
            changes: changed.into_iter().map(|(m, from)| before::Change { kind: m.kind, id: m.id.clone(), from, to: m.to.clone() }).collect(),
            added: e.mods.iter().filter(|m| m.from.is_none()).map(|m| m.to.clone()).collect(),
            switched_on: Vec::new(),
            taken: Default::default(),
            notes: e.notes.clone(),
            undone: matches!(e.state, State::TakenBack | State::WentBack),
        };
        let mut entry = value(entry)?;
        entry["server"] = json!({ "state": e.state, "how": e.how, "problems": e.problems, "automatic": e.automatic, "backOf": e.back_of,
            "backup": e.backup, "part": e.part, "quiet": e.quiet,
            "removed": e.mods.iter().filter(|m| m.removed).map(|m| m.name.clone()).collect::<Vec<_>>() });
        Ok(entry)
    }).collect::<Result<Vec<_>, Error>>()?;
    Ok(list.into())
}

/// The automatic pass over every server on this PC whose switch is on. -> those where something went in.
pub(super) fn automatic(ctx: &Ctx, statuses: &[ModUpdateStatus], busy: &dyn Fn() -> bool, progress: &mut dyn Progress) -> Vec<Value> {
    let on = choice::load(ctx.dirs).choices;
    let mut out = Vec::new();
    for s in instance::list().unwrap_or_default().into_iter().filter(|s: &ServerInstance| s.dir.is_some() && on.server_on(&s.id)) {
        if progress.canceled() {
            break;
        }
        let (id, name) = (s.id.clone(), s.name.clone());
        let host = Live::new(s);
        let profile = server::profile_id(&id);
        let report = server::auto(ctx, &host, statuses, &auto::Pass { profile: &profile, busy, now: kiln_manage::util::now_unix() }, progress);
        if report.updated.is_empty() {
            continue;
        }
        for s in &report.updated {
            let mods: Vec<String> = s.mods.iter().map(|m| format!("{} {}", m.id, m.to.version)).collect();
            kiln_launcher_lib::commands::app::launcher_log("updates", &format!("{name}: updated by itself: {}", mods.join(", ")));
        }
        out.push(json!({ "id": id, "name": name, "count": report.updated.iter().map(|s| s.mods.len()).sum::<usize>() }));
    }
    out
}

pub(super) fn told(dirs: &DataDirs, server: &str, ids: &[u64]) -> Result<(), Error> {
    server::told(dirs, live(server)?.instance(), ids)
}

/// What going back from the update `history` would do; with `settingsDiffer` the player is asked which to keep.
pub(super) fn preview(ctx: &Ctx, server: &str, history: u64) -> Result<Value, Error> {
    value(server::preview(ctx, &live(server)?, history)?)
}

/// `settings` None: take back what still waits for a start. Else go back, with those settings.
pub(super) fn back(ctx: &Ctx, server: &str, history: u64, settings: Option<SettingsChoice>) -> Result<Value, Error> {
    let host = live(server)?;
    let entry = match settings {
        None => server::take_back(ctx, &host, history, &mut NoProgress)?,
        Some(choice) => server::go_back(ctx, &host, history, choice, &mut NoProgress)?,
    };
    kiln_launcher_lib::commands::app::launcher_log("updates", &format!("{}: went back: {}", host.instance().name,
        entry.mods.iter().map(|m| m.id.as_str()).collect::<Vec<_>>().join(", ")));
    value(entry)
}

/// A rented server got these through its own page's plan.
pub(super) fn written(dirs: &DataDirs, server: &str, ready: &[Ready], backup: Option<String>) -> Result<(), Error> {
    let mods: Vec<apply::ReadyMod> = ready.iter().flat_map(|r| r.mods.clone()).collect();
    server::record_written(dirs, &live(server)?, &mods, backup).map(|_| ())
}

pub(super) fn went_back(dirs: &DataDirs, server: &str, history: u64) -> Result<(), Error> {
    server::went_back_written(dirs, live(server)?.instance(), history)
}
