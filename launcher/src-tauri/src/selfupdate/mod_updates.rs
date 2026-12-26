//! Tauri commands: installing mod updates (kiln_mod_updates::{apply, before, choice, auto, history}; contracts.md
//! section 9, catalog.md "Updating mods"). Direct builds only: a build without the self-update (Nexus Mods) has neither
//! this module nor its commands (lib.rs, `generate_handler!`).
//!
//! The launcher's part of the engine's contract:
//! - at its start [`startup`] finishes or takes back what a crash left, then what waited for a game goes in: the game
//!   may have closed while no launcher ran;
//! - first thing at Play (before the cook) the window asks `mod_updates_apply_queued`, and a game that closes
//!   runs [`after_close`]: what waited for it goes in, with no network;
//! - a game that runs *or is being started* counts as running for everything else, so nothing is written under a start;
//! - the automatic pass is a task of its own that Play cancels ([`stop_automatic`]).

use kiln_launcher_lib::commands::TaskId;
use kiln_manage::Error;
use serde_json::Value;
use tauri::AppHandle;

/// The task of the pass that updates by itself: Play cancels it, and it never counts as "Kiln is busy".
pub(crate) const AUTO_TASK: &str = "mod_updates_auto";

/// Tauri command names implemented by this module.
pub(crate) const COMMANDS: &[&str] = &[
    "mod_updates_rows",
    "mod_updates_plan",
    "mod_updates_update",
    "mod_updates_switch",
    "mod_updates_apply_queued",
    "mod_updates_cancel",
    "mod_updates_history",
    "mod_updates_undo_preview",
    "mod_updates_undo",
    "mod_updates_settings",
    "mod_updates_set",
    "mod_updates_told",
    "mod_updates_manage",
    "mod_updates_auto",
    "mod_updates_news",
    "mod_updates_server_told",
    "mod_updates_server_preview",
    "mod_updates_server_back",
    "mod_updates_server_written",
    "mod_updates_server_went_back",
];

/// Dispatches a Tauri invoke for one of [`COMMANDS`].
pub(crate) fn invoke(invoke: tauri::ipc::Invoke<tauri::Wry>) -> bool {
    fn call(handler: impl FnOnce(tauri::ipc::Invoke<tauri::Wry>) -> bool, invoke: tauri::ipc::Invoke<tauri::Wry>) -> bool {
        handler(invoke)
    }
    call(tauri::generate_handler![
        mod_updates_rows,
        mod_updates_plan,
        mod_updates_update,
        mod_updates_switch,
        mod_updates_apply_queued,
        mod_updates_cancel,
        mod_updates_history,
        mod_updates_undo_preview,
        mod_updates_undo,
        mod_updates_settings,
        mod_updates_set,
        mod_updates_told,
        mod_updates_manage,
        mod_updates_auto,
        mod_updates_news,
        mod_updates_server_told,
        mod_updates_server_preview,
        mod_updates_server_back,
        mod_updates_server_written,
        mod_updates_server_went_back,
    ], invoke)
}

mod servers;

mod imp {
    use super::*;
    use kiln_launcher_lib::commands::app::{launcher_log, spawn_task, to_value};
    use kiln_launcher_lib::state::{blocking, dirs, game};
    use kiln_mod_updates::apply::server::{server_of, SettingsChoice};
    use kiln_manage::crucible::Crucible;
    use kiln_manage::game::GameInstall;
    use kiln_manage::manifest::ModKind;
    use kiln_manage::modpack::pack;
    use kiln_manage::net::{self, Transport};
    use kiln_manage::paths::DataDirs;
    use kiln_manage::profile::Profile;
    use kiln_manage::semver::{ApiRequirement, SemVersion, VersionRange};
    use kiln_manage::task::{NoProgress, Progress};
    use kiln_mod_updates::apply::{self, Ctx, Outcome, Plan, Ready, Wanted};
    use kiln_mod_updates::choice::{self, Choice};
    use kiln_mod_updates::{auto, before, history};
    use kiln_manage::updates::ModUpdateStatus;
    use serde::{Deserialize, Serialize};
    use std::sync::Mutex;
    use tauri::Emitter;

    /// There is something in [`news`] for the window: it asks for it (`mod_updates_news`).
    const NEWS_EVENT: &str = "kiln://mod-updates-news";

    /// What nobody pressed a button for and the player has not been told yet. The window asks when it opens and at every
    /// event, so nothing is lost while it loads.
    #[derive(Debug, Default, Serialize)]
    pub(super) struct News {
        /// Sentences from the launcher's start.
        notes: Vec<String>,
        /// What waited for a game and went in, or could not, after it closed.
        applied: Vec<Outcome>,
    }

    static NEWS: Mutex<News> = Mutex::new(News { notes: Vec::new(), applied: Vec::new() });

    // Reading the update list or a plan grants no permission to change files.
    // An unknown state is checked again when putting the update in or undoing it.
    fn for_preview(g: &GameInstall) -> kiln_manage::Result<bool> {
        match kiln_manage::proc::find_game(g) {
            Err(e) if kiln_manage::proc::table_unavailable(&e) => Ok(true),
            result => Ok(result?.is_some() || kiln_launcher_lib::commands::launch::busy_starting(&g.id)),
        }
    }

    /// The game runs, or this launcher is starting it: its mods are read before its process can be seen.
    fn running_or_starting(g: &GameInstall) -> kiln_manage::Result<bool> {
        Ok(kiln_manage::proc::check_game(g)?.is_some() || kiln_launcher_lib::commands::launch::busy_starting(&g.id))
    }

    /// The process alone: Play's own first step, taken inside the start it belongs to.
    fn process_runs(g: &GameInstall) -> kiln_manage::Result<bool> {
        Ok(kiln_manage::proc::check_game(g)?.is_some())
    }

    /// Calls `f` with everything the engine cannot find out by itself. `game_id`: the game on screen.
    fn with_ctx<T>(dirs: &DataDirs, game_id: Option<&str>, running: &dyn Fn(&GameInstall) -> kiln_manage::Result<bool>,
                   f: impl FnOnce(&Ctx) -> Result<T, Error>) -> Result<T, Error> {
        let game = game_id.and_then(|id| game(id).ok());
        // (not the check's connection: that one has a deadline for the whole request, and a download takes longer)
        let github = net::UreqTransport::new();
        let catalog = kiln_launcher_lib::commands::nexus::the_catalog().ok();
        let service = kiln_launcher_lib::commands::crucible::service().ok();
        let version = kiln_launcher_lib::commands::crucible::launcher_version();
        let crucible = service.as_ref().map(|(endpoints, t)| Crucible::new(endpoints, t.as_ref() as &dyn Transport, &version));
        f(&Ctx { dirs, game: game.as_ref(), github: &github, nexus: catalog.as_deref(), crucible: crucible.as_ref(), running })
    }

    /// A Kiln that can be had: its version, and its mod API where that is known.
    struct Brought<'a> {
        version: &'a str,
        api: Option<&'a str>,
    }

    /// Where a Kiln new enough for the mod API `api` and the `kiln` range `range` can be had: "game" (this launcher
    /// brings it, `own`), "launcher" (a launcher update brings it, `newer`), or None: none is out.
    fn kiln_from(api: Option<&str>, range: Option<&str>, own: &Brought, newer: Option<&Brought>) -> Option<&'static str> {
        let api = api.map(ApiRequirement::try_parse).transpose().ok()?;
        let range = range.map(VersionRange::try_parse).transpose().ok()?;
        // (the range as the game's loader reads it)
        let enough = |k: &Brought| api.as_ref().is_none_or(|need| k.api.and_then(SemVersion::try_parse).is_some_and(|v| need.admits_here(&v)))
            && range.as_ref().is_none_or(|need| SemVersion::try_parse(k.version).is_some_and(|v| need.satisfies_kiln(&v)));
        if enough(own) {
            return Some("game");
        }
        newer.is_some_and(enough).then_some("launcher")
    }

    /// `kiln` beside every entry of `list` that needs a newer Kiln, by its mod API (`api`) or by its `kiln` range
    /// (`needsKiln`; of a group that failed: its error's detail): where that Kiln can be had (null: nowhere yet).
    pub(super) fn say_kiln(list: &mut Value) {
        let offered = crate::launcher().self_update.and_then(|u| u.offered());
        let newer = offered.as_ref().map(|a| Brought { version: &a.version, api: a.api.as_deref() });
        let own = Brought { version: kiln_manage::version(), api: Some(kiln_manage::profile::KILN_API) };
        for item in list.as_array_mut().into_iter().flatten() {
            let api = item.get("api").and_then(Value::as_str);
            let range = item.get("needsKiln").or_else(|| item.pointer("/error/detail/needsKiln")).and_then(Value::as_str);
            if api.is_none() && range.is_none() {
                continue;
            }
            let from = kiln_from(api, range, &own, newer.as_ref());
            item["kiln"] = from.map_or(Value::Null, Value::from);
        }
    }

    /// The statuses of the last check, without a request to any source.
    fn statuses() -> Result<Vec<ModUpdateStatus>, Error> {
        Ok(kiln_launcher_lib::commands::updates::last_report()?.mods)
    }

    fn log_outcomes(outcomes: &[Outcome]) {
        for o in outcomes {
            match o {
                Outcome::Updated(s) => {
                    let mods: Vec<String> = s.mods.iter().map(|m| format!("{} {}", m.id, m.to.version)).collect();
                    launcher_log("updates", &format!("{}: updated {}", s.profile, mods.join(", ")));
                }
                Outcome::Waiting(r) => launcher_log("updates", &format!("{}: {} waits for the game to close", r.profile, r.group)),
                Outcome::Failed(f) => launcher_log("updates", &format!("{} did not update: [{}] {}", f.group, f.error.code.as_str(), f.error.message)),
            }
        }
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct Pack {
        kind: ModKind,
        id: String,
        pack: String,
        /// The player takes care of it: the pack leaves it alone.
        managed: bool,
    }

    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct GoBack {
        kind: ModKind,
        id: String,
        history: u64,
        /// The version "Go back to" returns to, and its hash: the menu's own "Roll back" to the same one is left out.
        version: String,
        hash: String,
    }

    /// The mods of the profile a modpack brings, taken over or not.
    fn packs(dirs: &DataDirs, profile: &Profile) -> Vec<Pack> {
        let Ok(pins) = pack::Pins::of(dirs, &profile.id) else { return Vec::new() };
        ModKind::ALL.into_iter().flat_map(|kind| profile.mods.list(kind).iter().map(move |m| (kind, m.id.clone()))).filter_map(|(kind, id)| {
            let managed = pins.taken_over(kind, &id).is_some();
            let pack = pins.taken_over(kind, &id).or_else(|| pins.by(kind, &id))?.to_string();
            Some(Pack { kind, id, pack, managed })
        }).collect()
    }

    /// The mods whose installed version an update brought: "Go back to <version>".
    fn go_back(entries: &[history::Entry], profile: &Profile) -> Vec<GoBack> {
        let mut out: Vec<GoBack> = Vec::new();
        // newest first
        for e in entries.iter().filter(|e| !e.undone && e.profile == profile.id && e.created == profile.created) {
            for c in e.changes.iter().filter(|c| c.from != c.to) {
                let has = profile.mods.list(c.kind).iter().any(|m| m.id == c.id && m.version == c.to.version && m.hash == c.to.hash);
                if has && !out.iter().any(|g| g.kind == c.kind && g.id == c.id) {
                    out.push(GoBack { kind: c.kind, id: c.id.clone(), history: e.id, version: c.from.version.clone(), hash: c.from.hash.clone() });
                }
            }
        }
        out
    }

    /// Everything the mod list says about updates for one profile, from what is on disk and the last check.
    pub(super) fn rows(dirs: &DataDirs, ctx: &Ctx, profile: &str, statuses: &[ModUpdateStatus]) -> Result<Value, Error> {
        let p = kiln_manage::profile::get(dirs, profile)?;
        let offers = apply::offers(ctx, profile, statuses)?;
        // a list that cannot be read costs its own part of the answer, never the Update buttons
        let entries = history::list(dirs).unwrap_or_default();
        let mine: Vec<&history::Entry> = entries.iter().filter(|e| e.profile == p.id && e.created == p.created).collect();
        let queued: Vec<Ready> = apply::queued(dirs).unwrap_or_default().into_iter().filter(|r| r.profile == p.id && r.created == p.created).collect();
        let news: Vec<history::Entry> = auto::untold(dirs).unwrap_or_default().into_iter().filter(|e| e.profile == p.id && e.created == p.created).collect();
        let loaded = choice::load(dirs);
        let mut blocked = to_value(offers.blocked)?;
        say_kiln(&mut blocked);
        Ok(serde_json::json!({
            "offered": offers.offered,
            "blocked": blocked,
            "packs": packs(dirs, &p),
            "goBack": go_back(&entries, &p),
            "queued": queued,
            "waiting": auto::waiting(dirs, profile),
            "choices": loaded.choices,
            "trouble": loaded.trouble,
            "updates": mine.len(),
            "news": news,
        }))
    }

    pub(super) async fn read_rows(game_id: Option<String>, profile: String) -> Result<Value, Error> {
        blocking(move || {
            let dirs = dirs()?;
            let statuses = statuses()?;
            with_ctx(&dirs, game_id.as_deref(), &for_preview, |ctx| match server_of(&profile) {
                Some(server) => servers::rows(&dirs, ctx, server, &statuses),
                None => rows(&dirs, ctx, &profile, &statuses),
            })
        })
        .await
    }

    /// The statuses a plan takes: every mod of the check (a current one too: the Library may be newer than the
    /// profile), or `mods` and what belongs with them.
    pub(super) fn wanted(ctx: &Ctx, statuses: Vec<ModUpdateStatus>, mods: Option<&[String]>, confirmed: &[String]) -> Vec<Wanted> {
        let statuses: Vec<ModUpdateStatus> = statuses.into_iter().filter(|s| s.source.is_some()).collect();
        let statuses = match mods {
            Some(keys) => apply::together(ctx, &statuses, keys),
            None => statuses,
        };
        statuses.into_iter().map(|status| {
            let confirmed = confirmed.contains(&choice::key(status.library_ref.kind, &status.library_ref.id));
            Wanted { status, confirmed }
        }).collect()
    }

    pub(super) async fn plan(game_id: Option<String>, profile: String, mods: Option<Vec<String>>, confirmed: Vec<String>) -> Result<Value, Error> {
        blocking(move || {
            let dirs = dirs()?;
            let statuses = statuses()?;
            with_ctx(&dirs, game_id.as_deref(), &for_preview, |ctx| {
                if let Some(server) = server_of(&profile) {
                    return servers::plan(&dirs, ctx, server, statuses, mods.as_deref(), &confirmed);
                }
                let mut plan = to_value(apply::plan(ctx, &profile, &wanted(ctx, statuses, mods.as_deref(), &confirmed), &mut NoProgress)?)?;
                say_kiln(&mut plan["blocked"]);
                Ok(plan)
            })
        })
        .await
    }

    /// A downloaded group that waits for a yes: it would change a mod the player did not agree to.
    #[derive(Debug, Serialize)]
    #[serde(rename_all = "camelCase")]
    struct Ask {
        #[serde(flatten)]
        ready: Ready,
        /// `<kind>/<id>` of those mods: added, switched on, or updated along although the player left them out.
        brings: Vec<String>,
    }

    /// The downloads of the plan's groups go in, except a group that would change a mod beside the ones the player saw
    /// and chose: that one comes back in `asks`, and [`switch`] takes the answer.
    fn run(ctx: &Ctx, plan: &Plan, groups: Option<&[String]>, progress: &mut dyn Progress) -> Result<(Vec<Outcome>, Vec<Ask>), Error> {
        let fetched = apply::fetch(ctx, plan, groups, progress)?;
        let (mut agreed, mut asks) = (Vec::new(), Vec::new());
        for ready in fetched.ready {
            let brings = brought(plan, groups, &ready);
            if brings.is_empty() { agreed.push(ready) } else { asks.push(Ask { ready, brings }) }
        }
        let mut outcomes = apply::switch_each(ctx, &agreed, progress);
        outcomes.extend(fetched.failed.into_iter().map(Outcome::Failed));
        Ok((outcomes, asks))
    }

    /// The mods of `ready` that no chosen group of the plan shows. (Groups that turn out to need each other are one after
    /// the download: each of them was shown.)
    fn brought(plan: &Plan, groups: Option<&[String]>, ready: &Ready) -> Vec<String> {
        let chosen: Vec<_> = plan.groups.iter().filter(|g| groups.is_none_or(|ids| ids.contains(&g.id))).flat_map(|g| &g.mods).collect();
        ready.mods.iter().filter(|m| !chosen.iter().any(|p| p.kind == m.kind && p.id == m.id)).map(|m| choice::key(m.kind, &m.id)).collect()
    }

    pub(super) async fn update(app: AppHandle, game_id: Option<String>, plan: Value, groups: Option<Vec<String>>) -> Result<TaskId, Error> {
        let plan: Plan = serde_json::from_value(plan).map_err(|e| Error::invalid(format!("That is not an update plan: {e}")))?;
        let dirs = blocking(dirs).await?;
        let names: Vec<&str> = plan.groups.iter().filter(|g| groups.as_ref().is_none_or(|ids| ids.contains(&g.id)))
            .flat_map(|g| &g.mods).map(|m| m.name.as_str()).collect();
        let title = match names.as_slice() {
            [one] => format!("Updating {one}"),
            many => format!("Updating {} mods", many.len()),
        };
        Ok(spawn_task(&app, "mod_updates_update", title, move |p| {
            with_ctx(&dirs, game_id.as_deref(), &running_or_starting, |ctx| {
                // (a server's answer carries `asks` and what else its page needs)
                let (outcomes, mut answer) = match server_of(&plan.profile) {
                    Some(_) => servers::run(ctx, &plan, groups.as_deref(), |ready| brought(&plan, groups.as_deref(), ready), p)?,
                    None => {
                        let (outcomes, asks) = run(ctx, &plan, groups.as_deref(), p)?;
                        (outcomes, serde_json::json!({ "asks": asks }))
                    }
                };
                log_outcomes(&outcomes);
                answer["outcomes"] = to_value(outcomes)?;
                say_kiln(&mut answer["outcomes"]);
                Ok(answer)
            })
        }))
    }

    /// The player said yes to what a new version brings along (an entry of `asks`).
    pub(super) async fn switch(game_id: Option<String>, ready: Value) -> Result<Value, Error> {
        let ready: Ready = serde_json::from_value(ready).map_err(|e| Error::invalid(format!("That is not a waiting update: {e}")))?;
        blocking(move || {
            with_ctx(&dirs()?, game_id.as_deref(), &running_or_starting, |ctx| {
                let outcomes = [match server_of(&ready.profile) {
                    Some(_) => servers::switch(ctx, &ready)?,
                    None => apply::switch(ctx, &ready)?,
                }];
                log_outcomes(&outcomes);
                to_value(&outcomes[0])
            })
        })
        .await
    }

    /// What waits for a closed game goes in, for every profile. No network.
    fn apply_queued(dirs: &DataDirs, game_id: Option<&str>, running: &dyn Fn(&GameInstall) -> kiln_manage::Result<bool>) -> Result<Vec<Outcome>, Error> {
        if apply::queued(dirs)?.is_empty() {
            return Ok(Vec::new());
        }
        with_ctx(dirs, game_id, running, |ctx| {
            let outcomes = apply::apply_queued(ctx, None)?;
            log_outcomes(&outcomes);
            Ok(outcomes)
        })
    }

    pub(super) async fn apply_at_play(game_id: String) -> Result<Value, Error> {
        super::stop_automatic();
        blocking(move || to_value(apply_queued(&dirs()?, Some(&game_id), &process_runs)?)).await
    }

    pub(crate) fn after_close(app: AppHandle) {
        std::thread::spawn(move || {
            let _writing = kiln_launcher_lib::state::writing();
            match dirs().and_then(|d| apply_queued(&d, None, &running_or_starting)) {
                Ok(outcomes) => {
                    let ended: Vec<Outcome> = outcomes.into_iter().filter(|o| !matches!(o, Outcome::Waiting(_))).collect();
                    if !ended.is_empty() {
                        NEWS.lock().unwrap_or_else(|e| e.into_inner()).applied.extend(ended);
                        let _ = app.emit(NEWS_EVENT, ());
                    }
                }
                Err(e) => launcher_log("updates", &format!("what waited for the game did not go in: {}", e.message)),
            }
        });
    }

    pub(crate) fn startup(app: AppHandle, dirs: &DataDirs) {
        let mut notes = Vec::new();
        let switched = with_ctx(dirs, None, &running_or_starting, apply::recover);
        for part in [switched, before::recover(dirs, &running_or_starting)] {
            match part {
                Ok(lines) => notes.extend(lines),
                Err(e) => notes.push(e.message),
            }
        }
        for line in &notes {
            launcher_log("updates", line);
        }
        NEWS.lock().unwrap_or_else(|e| e.into_inner()).notes.extend(notes);
        // the game may have closed while no launcher ran
        if apply::queued(dirs).is_ok_and(|q| !q.is_empty()) {
            after_close(app);
        }
    }

    pub(super) fn news() -> News {
        std::mem::take(&mut NEWS.lock().unwrap_or_else(|e| e.into_inner()))
    }

    pub(super) async fn cancel(profile: String, group: String) -> Result<bool, Error> {
        blocking(move || apply::cancel(&dirs()?, &profile, &group)).await
    }

    pub(super) async fn history_of(profile: String) -> Result<Value, Error> {
        blocking(move || {
            let dirs = dirs()?;
            if let Some(server) = server_of(&profile) {
                return servers::changes(&dirs, server);
            }
            let p = kiln_manage::profile::get(&dirs, &profile)?;
            let entries: Vec<history::Entry> = history::list(&dirs)?.into_iter().filter(|e| e.profile == p.id && e.created == p.created)
                .take(history::KEEP).collect();
            to_value(entries)
        })
        .await
    }

    pub(super) async fn undo_preview(history: u64) -> Result<Value, Error> {
        blocking(move || to_value(before::preview(&dirs()?, history)?)).await
    }

    pub(super) async fn undo(game_id: Option<String>, history: u64, data_from_before: Vec<String>) -> Result<Value, Error> {
        blocking(move || {
            let dirs = dirs()?;
            let game = game_id.as_deref().and_then(|id| game(id).ok());
            let undone = before::undo(&dirs, game.as_ref(), &running_or_starting, history, &data_from_before)?;
            let mods: Vec<String> = undone.mods.iter().map(|m| format!("{} {}", m.id, m.version.as_deref().unwrap_or("removed"))).collect();
            launcher_log("updates", &format!("{}: went back: {}", undone.profile, mods.join(", ")));
            to_value(undone)
        })
        .await
    }

    #[derive(Deserialize)]
    #[serde(tag = "what", rename_all = "camelCase", rename_all_fields = "camelCase")]
    pub(super) enum Change {
        Automatic { on: bool },
        SharedToo { on: bool },
        Mod { kind: ModKind, id: String, choice: Choice },
        /// A server on this PC updates by itself.
        Server { id: String, on: bool },
    }

    pub(super) async fn settings() -> Result<Value, Error> {
        blocking(|| to_value(choice::load(&dirs()?))).await
    }

    pub(super) async fn set(change: Value) -> Result<Value, Error> {
        let change: Change = serde_json::from_value(change).map_err(|e| Error::invalid(e.to_string()))?;
        blocking(move || {
            let dirs = dirs()?;
            to_value(match change {
                Change::Automatic { on } => choice::set_automatic(&dirs, on)?,
                Change::SharedToo { on } => choice::set_shared_too(&dirs, on)?,
                Change::Mod { kind, id, choice } => choice::set_mod(&dirs, kind, &id, choice)?,
                Change::Server { id, on } => choice::set_server(&dirs, &id, on)?,
            })
        })
        .await
    }

    pub(super) async fn told(ids: Vec<u64>) -> Result<(), Error> {
        blocking(move || auto::told(&dirs()?, &ids)).await
    }

    pub(super) async fn manage(profile: String, kind: ModKind, id: String, on: bool) -> Result<(), Error> {
        blocking(move || pack::set_managed(&dirs()?, &profile, kind, &id, on)).await
    }

    pub(super) async fn automatic(app: AppHandle, game_id: Option<String>, profile: String) -> Result<TaskId, Error> {
        let dirs = blocking(dirs).await?;
        Ok(spawn_task(&app, AUTO_TASK, "Updating mods by themselves".into(), move |p| {
            let statuses = statuses()?;
            let game = game_id.as_deref().and_then(|id| kiln_launcher_lib::state::game(id).ok());
            let busy = || {
                kiln_launcher_lib::commands::app::busy_besides(AUTO_TASK)
                    || game.as_ref().is_some_and(|g| running_or_starting(g).unwrap_or(true))
            };
            with_ctx(&dirs, game_id.as_deref(), &running_or_starting, |ctx| {
                // (no profile is on screen: only the servers)
                let report = match profile.is_empty() {
                    false => auto::run(ctx, &statuses, &auto::Pass { profile: &profile, busy: &busy, now: kiln_manage::util::now_unix() }, p),
                    true => auto::Report::default(),
                };
                for s in &report.updated {
                    let mods: Vec<String> = s.mods.iter().map(|m| format!("{} {}", m.id, m.to.version)).collect();
                    launcher_log("updates", &format!("{}: updated by itself: {}", s.profile, mods.join(", ")));
                }
                let mut report = to_value(report)?;
                report["servers"] = servers::automatic(ctx, &statuses, &busy, p).into();
                Ok(report)
            })
        }))
    }

    pub(super) async fn server_told(server: String, ids: Vec<u64>) -> Result<(), Error> {
        blocking(move || servers::told(&dirs()?, &server, &ids)).await
    }

    pub(super) async fn server_preview(game_id: Option<String>, server: String, history: u64) -> Result<Value, Error> {
        blocking(move || with_ctx(&dirs()?, game_id.as_deref(), &for_preview, |ctx| servers::preview(ctx, &server, history))).await
    }

    pub(super) async fn server_back(game_id: Option<String>, server: String, history: u64, settings: Option<SettingsChoice>) -> Result<Value, Error> {
        super::stop_automatic();
        blocking(move || with_ctx(&dirs()?, game_id.as_deref(), &running_or_starting, |ctx| servers::back(ctx, &server, history, settings))).await
    }

    pub(super) async fn server_written(server: String, ready: Value, backup: Option<String>) -> Result<(), Error> {
        let ready: Vec<Ready> = serde_json::from_value(ready).map_err(|e| Error::invalid(format!("That is not a downloaded update: {e}")))?;
        blocking(move || servers::written(&dirs()?, &server, &ready, backup)).await
    }

    pub(super) async fn server_went_back(server: String, history: u64) -> Result<(), Error> {
        blocking(move || servers::went_back(&dirs()?, &server, history)).await
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        use kiln_manage::library::LibraryRef;
        use kiln_manage::profile::ProfileMod;

        /// "Update Kiln" is offered only when a Kiln new enough can be had: from this launcher, or from a newer one.
        #[test]
        fn a_newer_kiln_is_offered_only_where_one_can_be_had() {
            let bundled = SemVersion::try_parse(kiln_manage::profile::KILN_API).unwrap();
            let next = format!("{}.{}.{}", bundled.major, bundled.minor, bundled.patch + 1);
            let after = format!("{}.{}.{}", bundled.major, bundled.minor, bundled.patch + 2);
            let own = Brought { version: "1.0.0-beta.1", api: Some(kiln_manage::profile::KILN_API) };
            let newer = Brought { version: "1.0.0-beta.2", api: Some(&next) };
            let by_api = |api: &str, newer: Option<&Brought>| kiln_from(Some(api), None, &own, newer);
            assert_eq!(by_api(kiln_manage::profile::KILN_API, None), Some("game"));
            assert_eq!(by_api(&next, None), None);
            assert_eq!(by_api(&next, Some(&newer)), Some("launcher"));
            assert_eq!(by_api(&after, Some(&newer)), None);
            assert_eq!(by_api("not a version", Some(&newer)), None);
            // the same for the range in a mod's `dependencies`, with a beta before its release
            let by_range = |range: &str| kiln_from(None, Some(range), &own, Some(&newer));
            assert_eq!(by_range(">=0.2.0-dev.33.28"), Some("game"));
            assert_eq!(by_range(">=1.0.0-beta.1"), Some("game"));
            assert_eq!(by_range(">=1.0.0-beta.2"), Some("launcher"));
            assert_eq!(by_range(">=1.0.0-beta.3"), None);
            assert_eq!(by_range(">=1.0.1"), None);
            assert_eq!(by_range("not a range"), None);
            // a mod that asks for both gets a Kiln that has both
            assert_eq!(kiln_from(Some(&next), Some(">=1.0.0-beta.1"), &own, Some(&newer)), Some("launcher"));
            assert_eq!(kiln_from(Some(kiln_manage::profile::KILN_API), Some(">=1.0.0-beta.2"), &own, None), None);
            let old_feed = Brought { version: "1.0.0-beta.2", api: None };
            assert_eq!(kiln_from(Some(&next), None, &own, Some(&old_feed)), None);
        }

        /// A row, a plan's entry and a failed group say it in their own places; nothing else gets a `kiln`.
        #[test]
        fn a_range_is_found_in_a_row_and_in_a_failed_group() {
            let mut list = serde_json::json!([
                { "api": null, "needsKiln": ">=0.2.0-dev.1" },
                { "api": null, "error": { "code": "unsupported", "detail": { "needsKiln": ">=999" } } },
                { "api": null, "error": { "code": "refused", "detail": { "stops": "Lamp" } } },
            ]);
            say_kiln(&mut list);
            assert_eq!(list[0]["kiln"], "game");
            assert!(list[1].get("kiln").is_some_and(Value::is_null));
            assert!(list[2].get("kiln").is_none());
        }

        /// Only a mod the player did not see or left out is asked about. Groups of the plan that turn out to need each
        /// other are one after the download, and each of them was agreed to.
        #[test]
        fn a_question_is_about_what_the_player_did_not_choose() {
            let of = |id: &str| LibraryRef { kind: ModKind::Kiln, id: id.into(), version: "1.1.0".into(), hash: String::new() };
            let planned = |id: &str| apply::PlanMod {
                kind: ModKind::Kiln, id: id.into(), name: id.into(), from: of(id), version: "1.2.0".into(), source: apply::Source::Library { hash: String::new() },
                fit: kiln_manage::updates::status::Compatibility::Compatible, side: None, shared_with_server: false, published: None, notes: None, size: None,
                data_too_big: false, confirmed: false, page_url: None,
            };
            let plan = Plan {
                profile: "main".into(), blocked: Vec::new(), running: None, server_bound: false, keeps_none: false, download_bytes: 0,
                groups: ["tool", "lib"].map(|id| apply::Group { id: format!("kiln/{id}"), mods: vec![planned(id)] }).into(),
            };
            let ready = |ids: &[&str]| Ready { profile: "main".into(), created: String::new(), group: "kiln/tool".into(), notes: Vec::new(),
                mods: ids.iter().map(|id| apply::ReadyMod { kind: ModKind::Kiln, id: id.to_string(), name: id.to_string(), from: None, to: of(id), switch_on: false }).collect() };
            let none: [String; 0] = [];
            assert_eq!(brought(&plan, None, &ready(&["tool", "lib"])), none);
            assert_eq!(brought(&plan, None, &ready(&["tool", "lib", "extra"])), ["kiln/extra"]);
            // Update all with "lib" switched off
            assert_eq!(brought(&plan, Some(&["kiln/tool".to_string()]), &ready(&["tool", "lib"])), ["kiln/lib"]);
        }

        /// "Go back to X" is offered for the version the profile has now, from the newest update that brought it; not
        /// after an Undo, not once the player picked another version, and not for a deleted profile of the same id.
        #[test]
        fn go_back_names_the_version_before_the_newest_update_that_brought_this_one() {
            let at = |v: &str| LibraryRef { kind: ModKind::Kiln, id: "lamp".into(), version: v.into(), hash: format!("kdh1:{v}") };
            let entry = |id: u64, from: &str, to: &str, created: &str, undone: bool| history::Entry {
                id, at: String::new(), profile: "main".into(), created: created.into(), names: vec!["Lamp".into()],
                changes: vec![before::Change { kind: ModKind::Kiln, id: "lamp".into(), from: at(from), to: at(to) }],
                added: Vec::new(), switched_on: Vec::new(), taken: Default::default(), notes: Vec::new(), undone,
            };
            let root = std::env::temp_dir().join(format!("kiln-launcher-go-back-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&root);
            let mut p = kiln_manage::profile::create(&DataDirs::at(&root), "Main", None).unwrap();
            (p.id, p.created) = ("main".into(), "now".into());
            p.mods.kiln.push(ProfileMod { id: "lamp".into(), version: "1.2.0".into(), hash: "kdh1:1.2.0".into(), enabled: true });
            // newest first, as history::list gives them
            let entries = [entry(4, "1.1.5", "1.2.0", "then", false), entry(3, "1.1.1", "1.2.0", "now", true),
                entry(2, "1.1.0", "1.2.0", "now", false), entry(1, "1.0.0", "1.1.0", "now", false)];
            let back = |p: &Profile| go_back(&entries, p).iter().map(|g| (g.history, g.version.clone())).collect::<Vec<_>>();
            assert_eq!(back(&p), [(2, "1.1.0".to_string())]);
            assert_eq!(go_back(&entries, &p)[0].hash, "kdh1:1.1.0");
            p.mods.kiln[0] = ProfileMod { id: "lamp".into(), version: "1.1.0".into(), hash: "kdh1:1.1.0".into(), enabled: true };
            assert_eq!(back(&p), [(1, "1.0.0".to_string())]);
            p.mods.kiln[0] = ProfileMod { id: "lamp".into(), version: "0.9.0".into(), hash: "kdh1:0.9.0".into(), enabled: true };
            assert!(back(&p).is_empty());
            let _ = std::fs::remove_dir_all(&root);
        }
    }
}

pub(crate) use imp::{after_close, startup};

/// Play does not wait for the pass that updates by itself.
pub(crate) fn stop_automatic() {
    kiln_launcher_lib::commands::app::cancel_tasks(AUTO_TASK);
}

/// What the mod list says about updates for `profile`: what each row may do, what waits, what can be taken back.
#[tauri::command]
pub async fn mod_updates_rows(game_id: Option<String>, profile: String) -> Result<Value, Error> {
    imp::read_rows(game_id, profile).await
}

/// What Update would do (`apply::Plan`): every mod with a source, or `mods` (`<kind>/<id>`) and what belongs with them.
/// Asks each new version's source; writes nothing.
#[tauri::command]
pub async fn mod_updates_plan(game_id: Option<String>, profile: String, mods: Option<Vec<String>>, confirmed: Vec<String>) -> Result<Value, Error> {
    imp::plan(game_id, profile, mods, confirmed).await
}

/// Update and Update all (a task; result `{outcomes: apply::Outcome[], asks: (apply::Ready & {brings})[]}`: `asks` are
/// downloaded and wait for an answer, as they would change a mod the player did not choose, `brings`).
#[tauri::command]
pub async fn mod_updates_update(app: AppHandle, game_id: Option<String>, plan: Value, groups: Option<Vec<String>>) -> Result<TaskId, Error> {
    imp::update(app, game_id, plan, groups).await
}

/// Yes to an entry of `asks` (`apply::Outcome`).
#[tauri::command]
pub async fn mod_updates_switch(game_id: Option<String>, ready: Value) -> Result<Value, Error> {
    imp::switch(game_id, ready).await
}

/// Play's first step: what waited for the game goes in (`apply::Outcome[]`).
#[tauri::command]
pub async fn mod_updates_apply_queued(game_id: String) -> Result<Value, Error> {
    imp::apply_at_play(game_id).await
}

/// Cancel on a waiting update.
#[tauri::command]
pub async fn mod_updates_cancel(profile: String, group: String) -> Result<bool, Error> {
    imp::cancel(profile, group).await
}

/// "What changed": the profile's updates, newest first (`history::Entry[]`).
#[tauri::command]
pub async fn mod_updates_history(profile: String) -> Result<Value, Error> {
    imp::history_of(profile).await
}

#[tauri::command]
pub async fn mod_updates_undo_preview(history: u64) -> Result<Value, Error> {
    imp::undo_preview(history).await
}

/// Undo. `data_from_before`: the mods (`<kind>/<id>`) whose data goes back too.
#[tauri::command]
pub async fn mod_updates_undo(game_id: Option<String>, history: u64, data_from_before: Vec<String>) -> Result<Value, Error> {
    imp::undo(game_id, history, data_from_before).await
}

/// The automatic-update choices (`choice::Loaded`).
#[tauri::command]
pub async fn mod_updates_settings() -> Result<Value, Error> {
    imp::settings().await
}

/// One choice changed: `{what: "automatic" | "sharedToo", on}` or `{what: "mod", kind, id, choice}`.
#[tauri::command]
pub async fn mod_updates_set(change: Value) -> Result<Value, Error> {
    imp::set(change).await
}

/// The player saw "… mods were updated".
#[tauri::command]
pub async fn mod_updates_told(ids: Vec<u64>) -> Result<(), Error> {
    imp::told(ids).await
}

/// "Manage it myself" (`on`) and giving the mod back to its modpack.
#[tauri::command]
pub async fn mod_updates_manage(profile: String, kind: kiln_manage::manifest::ModKind, id: String, on: bool) -> Result<(), Error> {
    imp::manage(profile, kind, id, on).await
}

/// The pass after the daily check (a task; result `auto::Report`).
#[tauri::command]
pub async fn mod_updates_auto(app: AppHandle, game_id: Option<String>, profile: String) -> Result<TaskId, Error> {
    imp::automatic(app, game_id, profile).await
}

/// What happened without a click and was not told yet: `{notes: string[], applied: apply::Outcome[]}`, each once. Asked
/// when the window opens and at every `kiln://mod-updates-news`.
#[tauri::command]
pub async fn mod_updates_news() -> Result<Value, Error> {
    kiln_launcher_lib::commands::app::to_value(imp::news())
}

/// The player read how these updates of the server went.
#[tauri::command]
pub async fn mod_updates_server_told(server_id: String, ids: Vec<u64>) -> Result<(), Error> {
    imp::server_told(server_id, ids).await
}

/// What going back from a server's update would do (`apply::server::Preview`).
#[tauri::command]
pub async fn mod_updates_server_preview(game_id: Option<String>, server_id: String, history: u64) -> Result<Value, Error> {
    imp::server_preview(game_id, server_id, history).await
}

/// Takes a server's waiting update back (no `settings`), or goes back from one that started, with today's settings
/// (`"keep"`) or the ones from before (`"before"`).
#[tauri::command]
pub async fn mod_updates_server_back(game_id: Option<String>, server_id: String, history: u64,
                                     settings: Option<kiln_mod_updates::apply::server::SettingsChoice>) -> Result<Value, Error> {
    imp::server_back(game_id, server_id, history, settings).await
}

/// A rented server's own plan wrote what `mod_updates_update` handed over (`apply::Ready[]`), with its backup.
#[tauri::command]
pub async fn mod_updates_server_written(server_id: String, ready: Value, backup: Option<String>) -> Result<(), Error> {
    imp::server_written(server_id, ready, backup).await
}

/// A rented server went back through its own backup.
#[tauri::command]
pub async fn mod_updates_server_went_back(server_id: String, history: u64) -> Result<(), Error> {
    imp::server_went_back(server_id, history).await
}
