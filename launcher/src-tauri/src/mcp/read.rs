//! The read-only tools. Each calls the function its Tauri command calls (crate::commands::*), so an agent sees what
//! the launcher's pages see, as it is (paths, names, Steam ids, addresses, URLs; [`super::tools::call`] blanks only
//! credentials). Servers: this PC's only (remote and rented servers stay in the launcher's own pages).

use super::tools::{Ctx, Kind, ToolDef, boolean, int, obj, opt_bool, opt_str, opt_u64, st, str_arg, to_value};
use crate::commands::logs::LogTarget;
use crate::commands::{app, game, library, logs, profile, saves, server, updates};
use kiln_manage::library::LibraryEntry;
use kiln_manage::manifest::ModKind;
use kiln_manage::server::instance::{ServerInstance, ServerRunner};
use kiln_manage::updates::ModUpdateStatus;
use kiln_manage::{Error, ErrorCode};
use serde_json::{Value, json};
use std::sync::Arc;

fn read(name: &'static str, title: &'static str, description: &'static str, schema: Value, gate: &'static str, run: super::tools::Run) -> ToolDef {
    ToolDef { name, title, description, schema, kind: Kind::Read, open_world: false, gate, run, question: None }
}

fn target_props() -> Value {
    json!({
        "game_id": st("A game's id (status lists them)."),
        "server_id": st("A server's id on this PC (servers_list)."),
    })
}

pub fn tools() -> Vec<ToolDef> {
    vec![
        read("status", "Kiln Launcher status",
            "Start here. The launcher (version, data folder), each game it knows (id, folder, build, running, Kiln installed and its version, \
             the active profile, a Steam update), the servers on this PC and the launcher's running tasks. With game_id: that game's whole status \
             (Kiln's install state, files missing or changed, the last boot, newer mods, how it starts).",
            obj(json!({"game_id": st("One game's whole status (an id from status).")}), &[]), "game_list",
            |c, a| Box::pin(status(c, a))),
        read("profiles_list", "List mod profiles", "The mod profiles: id, name, game, how many mods, whether one is active.",
            obj(json!({}), &[]), "profile_list", |c, a| Box::pin(profiles_list(c, a))),
        read("profile_get", "Read a mod profile", "One profile: its mods in load order with versions and on/off, its settings.",
            obj(json!({"profile_id": st("The profile's id (profiles_list).")}), &["profile_id"]), "profile_get",
            |c, a| Box::pin(profile_get(c, a))),
        read("mods_list", "List the mod library",
            "Every mod in the launcher's library (all kinds, or one), one short entry each: kind, id, name, version, authors, folder, size, \
             where it came from, other versions kept, whether it is on in an active profile (enabled, profiles) and its remembered update \
             state (no request: updates_check asks the sources). full: the library's whole entries instead (every version with its manifest).",
            obj(json!({"kind": st("Only this kind: kiln, native, plugin, emf, eml, xhl, shroudforge, set, greeneye ..."),
                       "full": boolean("The whole library entries (every version, its manifest and import record) instead of the short ones: large.")}), &[]),
            "library_list", |c, a| Box::pin(mods_list(c, a))),
        read("logs_list", "List log files", "A game's or local server's log files (kiln.log, proxy.log, mod logs, crash reports, the game's own log) and launcher.log, with sizes.",
            obj(target_props(), &[]), "logs_list", |c, a| Box::pin(logs_list(c, a))),
        read("logs_read", "Read a log (tail)",
            "The end of one log file (a name from logs_list; launcher.log too), as it is on disk: at most max_bytes (default 32 KiB, at most 256 KiB; fewer whole lines, \
             with truncated, when the answer would pass its 200 KiB cap), \
             optionally only its last `lines` lines or the lines containing a text. `offset` reads from that byte on instead (paging: `next`).",
            obj({
                let mut p = target_props();
                p["file"] = st("The log's name as logs_list gives it (kiln/logs/kiln.log, launcher.log ...).");
                p["max_bytes"] = int("Bytes to read (default 32768).", 1, 262_144);
                p["offset"] = int("Read from this byte instead of the end.", 0, u64::MAX >> 1);
                p["lines"] = int("Only the last this many lines.", 1, 5000);
                p["contains"] = st("Only lines containing this text (case ignored).");
                p
            }, &["file"]), "logs_read", |c, a| Box::pin(logs_read(c, a))),
        read("crash_reports", "List crash reports", "Kiln's crash reports of a game or local server, newest first (read one with logs_read).",
            obj(target_props(), &[]), "logs_crash_reports", |c, a| Box::pin(crash_reports(c, a))),
        read("diagnose", "Diagnose (support report)",
            "What the launcher's support report finds, nothing written or sent: its short summary and findings (each with what to do) for a game, \
             a local server or (neither) the launcher and system, with the real paths and names (the report the player saves or sends is \
             redacted; this answer is not). full: also the whole summary.txt and the files a report would hold.",
            obj({
                let mut p = target_props();
                p["full"] = boolean("Also summary.txt and the report's file list.");
                p
            }, &[]), "report_summary", |c, a| Box::pin(diagnose(c, a))),
        read("doctor_scan", "Kiln Doctor check",
            "Kiln Doctor's check of a game, as the launcher's Doctor page shows it: the problems it finds (the game's data files are not \
             Steam's and there is no clean copy, another loader's own loader makes Kiln step aside, chain-load lines name missing DLLs, \
             Kiln's files are missing or changed, mods in the game folder the profile does not load, a mod needs a newer Kiln, Steam's \
             PreferSystem32, Windows compatibility settings such as \"Run as administrator\" on the game, ShroudForge or the \
             launcher: compat-layers for this account, compat-layers-all-users for all users, whose fix is the launcher's \
             Windows settings behind Windows' administrator prompt), each with its fix, and the repairs that ran (newest first). Reads only. A fix of kind \"doctor\" runs with \
             doctor_repair; the others are the launcher's own pages or steps for the player.",
            obj(json!({"game_id": st("The game (status).")}), &["game_id"]), "doctor_scan", |c, a| Box::pin(doctor_scan(c, a))),
        read("servers_list", "List servers", "The dedicated servers the launcher knows: id, name, runner, folder, port. Remote and rented ones are listed but managed in the launcher only.",
            obj(json!({}), &[]), "server_list", |c, a| Box::pin(servers_list(c, a))),
        read("server_status", "Server status",
            "A local server's state: running, pid, uptime, players, Kiln's version and boot, the game build, waiting new building or terrain \
             materials that need a restart (pendingMaterials: count and mods, when any wait), and its capability report \
             (what this run of Kiln can do): counts only by default (total, ok, pending, missing, failed, otherSide, notInVersion (not built in this version of Kiln), other, byReason). \
             capabilities: true (or \"all\") also lists every row (about 870 on a running server: large), \"not_ok\" every row not \
             available, \"missing\", \"failed\" (faulted) or \"pending\" only those; each row: name, state, reason, reasonText, source.",
            obj(json!({"server_id": st("The server's id (servers_list)."),
                       "capabilities": {
                           "description": "List the capability rows under capabilities.rows: true or \"all\" every row; \"not_ok\" every row \
                               not available; \"missing\" (unavailable: symbol, service, policy ...), \"failed\" (faulted) or \"pending\" \
                               only those. Left out or false: the counts only.",
                           "anyOf": [{"type": "boolean"}, {"type": "string", "enum": ["all", "not_ok", "missing", "failed", "pending"]}]
                       }}), &["server_id"]), "server_status",
            |c, a| Box::pin(server_status(c, a))),
        read("server_mods", "Server mods", "The mods in a local server's kiln/mods: id, version, on/off, where each came from.",
            obj(json!({"server_id": st("The server's id (servers_list).")}), &["server_id"]), "server_mods",
            |c, a| Box::pin(server_mods(c, a))),
        read("server_backups", "Server backups", "A local server's world backups: name, when, size.",
            obj(json!({"server_id": st("The server's id (servers_list).")}), &["server_id"]), "server_backups",
            |c, a| Box::pin(server_backups(c, a))),
        read("saves_list", "List save slots",
            "A game's current save files (characters, worlds, the game's settings) with their times and sizes, grouped by where they are: \
             each Steam account's userdata remote folder (steam-<id>, what Steam Cloud syncs), the game's local Saved Games folder (local; \
             under Proton inside the prefix) and Kiln's character records (kiln-characters). The game's own rotating copies \
             (<file>.backup-N in a backup folder) are only counted: include_backups lists them too. The old-format files the game moved \
             into a migrated folder are no save slots and the game doesn't load them; a location that has some says oldCopies \
             (folder, count of worlds and characters). Save backups the launcher made: saves_backups.",
            obj(json!({"game_id": st("The game's id (status)."),
                       "include_backups": boolean("Also list the game's own rotating copies (<file>.backup-0 ... -9) in each location.")}), &["game_id"]),
            "saves_list", |c, a| Box::pin(saves_list(c, a))),
        read("saves_backups", "List save backups",
            "A game's save backups (the launcher's, made before launches, packs and restores, and by hand; Kiln's before a new game build): \
             id, when, why (reason; withoutMods: the start ran without Kiln's mods), note, files, bytes. fingerprint: the kms1 id of the Kiln \
             mod set the start loaded (launch backups), not a hash of the files; null when none. saves_restore and saves_delete take the id.",
            obj(json!({"game_id": st("The game's id (status).")}), &["game_id"]), "saves_backups", |c, a| Box::pin(saves_backups(c, a))),
        {
            let mut u = read("updates_check", "Check for mod updates",
                "Looks for newer versions of the installed mods at their sources (GitHub, Nexus Mods), as the launcher's Check for updates: \
                 a notice and a link per mod, nothing downloaded or installed. offline: only what is remembered, no request.",
                obj(json!({"offline": boolean("Ask no source; answer from what is remembered."),
                           "refresh": boolean("Ask again although a recent answer is remembered.")}), &[]), "updates_check",
                |c, a| Box::pin(updates_check(c, a)));
            u.open_world = true;
            u
        },
        read("task_get", "A task's progress",
            "A launcher task (a long job another tool started): state (running, done, failed, canceled), progress, message, result or error. \
             wait_s: wait up to that many seconds for it to end. A server's Start, Stop or Restart answers with a summary of the server: \
             state, Kiln's version, boot errors, its mods' load states and the capability counts (server_status lists the rows).",
            obj(json!({"task_id": st("The task id a tool answered with."), "wait_s": int("Wait up to this many seconds (default 0).", 0, 60)}), &["task_id"]),
            "task_get", |c, a| Box::pin(task_get(c, a))),
    ]
}

// ---------------------------------------------------------------- arguments

/// A game or a local server (logs, crash reports, diagnose).
fn target(a: &Value) -> Result<Option<LogTarget>, Error> {
    match (opt_str(a, "game_id")?, opt_str(a, "server_id")?) {
        (Some(g), None) => Ok(Some(LogTarget::Game(g))),
        (None, Some(s)) => Ok(Some(LogTarget::Server(s))),
        (None, None) => Ok(None),
        (Some(_), Some(_)) => Err(Error::invalid("Give \"game_id\" or \"server_id\", not both.")),
    }
}

fn no_target() -> Error {
    Error::invalid("Give \"game_id\" (status lists the games) or \"server_id\" (servers_list).")
}

fn remote(i: &ServerInstance) -> bool {
    matches!(i.runner, ServerRunner::Remote | ServerRunner::Rented | ServerRunner::Control)
}

/// A server on this PC: remote and rented ones are refused (they stay in the launcher's own pages in this version).
pub(super) async fn local_server(id: String) -> Result<String, Error> {
    let i = server::server_get(id.clone()).await?;
    if remote(&i) {
        return Err(Error::new(ErrorCode::Unsupported, format!("{} is a remote or rented server: the AI tools work with this PC's servers only.", i.name)));
    }
    Ok(id)
}

async fn checked_target(a: &Value) -> Result<Option<LogTarget>, Error> {
    match target(a)? {
        Some(LogTarget::Server(id)) => Ok(Some(LogTarget::Server(local_server(id).await?))),
        t => Ok(t),
    }
}

// ---------------------------------------------------------------- tools

async fn status(ctx: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    if let Some(id) = opt_str(&a, "game_id")? {
        return to_value(game::game_status(id).await?);
    }
    let mut games = Vec::new();
    for g in game::game_list().await? {
        let s = game::game_status(g.id.clone()).await.and_then(to_value);
        let mut v = json!({"id": g.id, "kind": g.kind, "path": g.path, "exe": g.exe, "platform": g.platform, "buildId": g.build_id, "source": g.source});
        match s {
            Ok(s) => {
                v["running"] = s["running"].clone();
                v["kiln"] = json!({
                    "installed": s["runtime"]["installed"],
                    "runtime": s["runtime"]["receipt"]["runtime"],
                    "upgradeAvailable": s["runtime"]["upgradeAvailable"],
                    "missingFiles": s["runtime"]["missingFiles"].as_array().map_or(0, Vec::len),
                    "modifiedFiles": s["runtime"]["modified"].as_array().map_or(0, Vec::len),
                });
                v["activeProfile"] = s["activeProfile"].clone();
                v["steamUpdating"] = s["steamUpdating"].clone();
                v["build"] = s["build"].clone();
                v["newerMods"] = s["newerMods"].as_array().map_or(0, Vec::len).into();
            }
            Err(e) => v["statusError"] = e.message.into(),
        }
        games.push(v);
    }
    let servers: Vec<Value> = server::server_list().await.unwrap_or_default().into_iter()
        .map(|i| json!({"id": i.id, "name": i.name, "runner": i.runner, "dir": i.dir, "port": i.port, "thisPc": !remote(&i)}))
        .collect();
    let tasks: Vec<Value> = app::task_list().await.unwrap_or_default().into_iter()
        .filter(|t| matches!(t.state, app::TaskState::Queued | app::TaskState::Running))
        .map(|t| json!({"id": t.id, "kind": t.kind, "title": t.title, "progress": t.progress, "message": t.message}))
        .collect();
    let data = crate::folder::current().located().map(|l| l.dirs.root.display().to_string()).ok();
    Ok(json!({
        "launcher": {
            "version": ctx.host.version(), "kiln": kiln_manage::version(), "platform": std::env::consts::OS, "arch": std::env::consts::ARCH,
            "distribution": crate::distribution::current(), "dataFolder": data,
        },
        "games": games,
        "servers": servers,
        "runningTasks": tasks,
    }))
}

async fn profiles_list(_: Arc<Ctx>, _: Value) -> Result<Value, Error> {
    to_value(profile::profile_list().await?)
}

async fn profile_get(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    to_value(profile::profile_get(str_arg(&a, "profile_id")?).await?)
}

async fn mods_list(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let kind = match opt_str(&a, "kind")? {
        None => None,
        Some(k) => Some(serde_json::from_value(Value::String(k.to_ascii_lowercase())).map_err(|_| Error::invalid(format!("No mod kind \"{k}\".")))?),
    };
    let full = opt_bool(&a, "full")?.unwrap_or(false);
    let list = library::library_list(kind).await?;
    if full {
        return to_value(list);
    }
    let on = active_profile_mods().await;
    // what the last checks remember, no request (none while a check runs)
    let updates = updates::remembered().await.map(|r| r.mods).unwrap_or_default();
    Ok(list.iter().map(|e| compact_mod(e, &on, &updates)).collect::<Vec<_>>().into())
}

/// One profile active on a game, and a mod's place in it.
struct InProfile {
    profile: String,
    enabled: bool,
    version: String,
}

/// The mods of every profile active on a game, by (kind, id).
async fn active_profile_mods() -> std::collections::HashMap<(ModKind, String), Vec<InProfile>> {
    let mut out: std::collections::HashMap<(ModKind, String), Vec<InProfile>> = Default::default();
    for s in profile::profile_list().await.unwrap_or_default().into_iter().filter(|s| !s.active.is_empty()) {
        let Ok(p) = profile::profile_get(s.id.clone()).await else { continue };
        for k in ModKind::ALL {
            for m in p.mods.list(k) {
                out.entry((k, m.id.clone())).or_default().push(InProfile { profile: p.name.clone(), enabled: m.enabled, version: m.version.clone() });
            }
        }
    }
    out
}

/// A library entry in short: what an assistant needs to talk about a mod, not its manifest (mods_list `full` has it).
fn compact_mod(e: &LibraryEntry, on: &std::collections::HashMap<(ModKind, String), Vec<InProfile>>, updates: &[ModUpdateStatus]) -> Value {
    let Some(v) = e.versions.first() else {
        return json!({"kind": e.kind, "id": e.id, "name": e.name});
    };
    let manifest = v.manifest.as_ref();
    let authors: Vec<String> = match manifest.and_then(|m| m.get("authors")) {
        Some(Value::Array(a)) => a.iter().filter_map(|x| x.as_str().map(str::to_string)).collect(),
        _ => manifest.and_then(|m| m.get("author")).and_then(Value::as_str).map(|a| vec![a.to_string()]).unwrap_or_default(),
    };
    let mut out = json!({
        "kind": e.kind, "id": e.id, "name": e.name, "version": v.version, "authors": authors,
        "description": manifest.and_then(|m| m.get("description")).and_then(Value::as_str),
        "folder": v.folder, "size": v.size, "side": v.side, "imported": v.imported,
        "source": v.source.as_ref().map(|s| json!({"type": s.kind, "from": s.from})),
    });
    if e.versions.len() > 1 {
        out["otherVersions"] = e.versions[1..].iter()
            .map(|o| if o.kept.is_some() { format!("{} (kept for a roll back)", o.version) } else { o.version.clone() })
            .collect::<Vec<_>>().into();
    }
    if v.changed {
        out["changedOnDisk"] = true.into();
    }
    let profiles = on.get(&(e.kind, e.id.clone())).map(Vec::as_slice).unwrap_or_default();
    // on in an active profile; null: in no active profile
    out["enabled"] = if profiles.is_empty() { Value::Null } else { profiles.iter().any(|p| p.enabled).into() };
    out["profiles"] = profiles.iter().map(|p| json!({"profile": p.profile, "enabled": p.enabled, "version": p.version})).collect::<Vec<_>>().into();
    if let Some(u) = updates.iter().find(|u| u.library_ref.kind == e.kind && u.library_ref.id == e.id && u.installed_version == v.version) {
        out["update"] = json!({
            "state": u.state, "latest": u.candidate_version, "pageUrl": u.page_url, "checkedAt": u.checked_at, "stale": u.stale,
            "source": u.source.as_ref().map(|s| json!({"provider": s.provider, "destination": s.destination})),
        });
    }
    out
}

async fn logs_list(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let t = checked_target(&a).await?.ok_or_else(no_target)?;
    to_value(logs::logs_list(t).await?)
}

/// The default and the most bytes `logs_read` reads.
pub const LOG_DEFAULT: u64 = 32 * 1024;
pub const LOG_MAX: u64 = 256 * 1024;

async fn logs_read(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let file = str_arg(&a, "file")?;
    let t = checked_target(&a).await?;
    // launcher.log needs no game or server: any target reads the same file (commands::logs::logs_read)
    let t = match t {
        Some(t) => t,
        None if file == logs::LAUNCHER_LOG => LogTarget::Game(String::new()),
        None => return Err(no_target()),
    };
    let max = opt_u64(&a, "max_bytes", LOG_MAX)?.unwrap_or(LOG_DEFAULT).clamp(1, LOG_MAX);
    let offset = opt_u64(&a, "offset", u64::MAX >> 1)?;
    let lines = opt_u64(&a, "lines", 5000)?;
    let contains = opt_str(&a, "contains")?.map(|c| c.to_lowercase());
    let filtered = contains.is_some() || lines.is_some();
    let mut chunk = logs::logs_read(t.clone(), file.clone(), offset, Some(max)).await?;
    // a chunk whose text takes more room in the answer than it has (max_bytes goes to 256 KiB, and quotes, backslashes and
    // line breaks take more in the MCP message): read fewer bytes, so offset, next and truncated stay the file's own
    if !filtered {
        let mut max = max;
        for _ in 0..4 {
            let wire = super::fit::nested_wire_len(&chunk.text);
            if wire <= LOG_TEXT_ROOM || max <= 1 {
                break;
            }
            max = ((max as u128 * LOG_TEXT_ROOM as u128 * 9 / 10 / wire as u128) as u64).max(1);
            chunk = logs::logs_read(t.clone(), file.clone(), offset, Some(max)).await?;
        }
    }
    // the log as it is on disk (0.2.0-dev.32.36: no redaction for the player's own assistant)
    let mut text = std::mem::take(&mut chunk.text);
    if let Some(c) = &contains {
        text = text.lines().filter(|l| l.to_lowercase().contains(c.as_str())).map(|l| format!("{l}\n")).collect();
    }
    if let Some(n) = lines {
        let all: Vec<&str> = text.lines().collect();
        let from = all.len().saturating_sub(n as usize);
        text = all[from..].iter().map(|l| format!("{l}\n")).collect();
    }
    chunk.text = text;
    fit_log(&mut chunk, offset.is_some(), filtered);
    to_value(chunk)
}

/// The room a log's text has in an answer (super::fit::TEXT_MAX less the chunk's other fields).
const LOG_TEXT_ROOM: usize = super::fit::TEXT_MAX - 2048;

/// A log chunk whose text still makes the answer longer than the cap (the lines a filter kept, or a read the smaller
/// reads did not bring within it): whole lines kept, the newest of a tail read, the first of a read from `offset` (as
/// super::fit would cut it, a tail would lose its newest lines), with `truncated`. A range as it is on disk (`filtered`
/// false) moves `offset` or `next` by the text's bytes (a CRLF log's text is shorter than its bytes on disk, so a read
/// from `next` may repeat a little of it, never skip any).
fn fit_log(chunk: &mut kiln_manage::logs::LogChunk, forward: bool, filtered: bool) {
    let keep = super::fit::lines_within(&chunk.text, LOG_TEXT_ROOM, !forward);
    if keep.len() == chunk.text.len() {
        return;
    }
    if !filtered {
        if forward {
            chunk.next = chunk.offset + keep.end as u64;
        } else {
            chunk.offset += keep.start as u64;
        }
    }
    chunk.text = chunk.text[keep].to_string();
    chunk.truncated = true;
}

async fn crash_reports(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let t = checked_target(&a).await?.ok_or_else(no_target)?;
    to_value(logs::logs_crash_reports(t).await?)
}

async fn doctor_scan(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    to_value(crate::commands::doctor::doctor_scan(str_arg(&a, "game_id")?).await?)
}

async fn diagnose(ctx: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let t = checked_target(&a).await?;
    let full = opt_bool(&a, "full")?.unwrap_or(false);
    let snap = logs::report_app_snap_of(ctx.host.version());
    // the report's findings with the real paths and names: built without redaction, for this answer only (it is never
    // saved or sent: commands::logs::build_report_unredacted)
    let r = crate::state::blocking(move || logs::build_report_unredacted(snap, t)).await?;
    let mut v = json!({"summary": r.short, "findings": r.findings, "errors": r.errors});
    if full {
        let c = kiln_manage::report::contents(&r);
        v["summaryTxt"] = r.summary.clone().into();
        v["files"] = c.files.iter().map(|f| json!({"path": f.path, "about": f.about, "size": f.size})).collect::<Vec<_>>().into();
        v["never"] = to_value(&c.never)?;
    }
    Ok(v)
}

async fn servers_list(_: Arc<Ctx>, _: Value) -> Result<Value, Error> {
    let list = server::server_list().await?;
    Ok(list.into_iter().map(|i| {
        let this_pc = !remote(&i);
        let mut v = to_value(&i).unwrap_or_default();
        v["thisPc"] = this_pc.into();
        v
    }).collect::<Vec<_>>().into())
}

async fn server_status(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let rows = super::summary::Rows::from_arg(a.get("capabilities"))?;
    let status = to_value(server::server_status(local_server(str_arg(&a, "server_id")?).await?).await?)?;
    Ok(super::summary::with_capabilities(status, rows))
}

async fn server_mods(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    to_value(server::server_mods(local_server(str_arg(&a, "server_id")?).await?).await?)
}

async fn server_backups(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    to_value(server::server_backups(local_server(str_arg(&a, "server_id")?).await?).await?)
}

async fn saves_list(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let id = str_arg(&a, "game_id")?;
    let with_backups = opt_bool(&a, "include_backups")?.unwrap_or(false);
    // the save folders and the listing the Saves page's command uses (commands::saves::saves_list), one folder at a time
    crate::state::blocking(move || {
        let g = crate::state::game(&id)?;
        let mut out = Vec::new();
        for d in kiln_manage::saves::save_dirs(&g)? {
            let (copies, current): (Vec<_>, Vec<_>) = kiln_manage::saves::list_in(std::slice::from_ref(&d))?.into_iter()
                .partition(|s| rotating_copy(&d.path, s));
            let slot = |s: &kiln_manage::saves::SaveSlot| json!({"kind": s.kind, "file": s.file, "path": s.path, "modified": s.modified, "size": s.size});
            let mut v = json!({
                "location": d.label, "what": location_says(&d), "folder": d.path, "steamId": d.steam_id,
                "slots": current.iter().map(slot).collect::<Vec<_>>(), "rotatingBackups": copies.len(),
            });
            if with_backups {
                v["rotatingBackupFiles"] = copies.iter().map(slot).collect::<Vec<_>>().into();
            }
            let old = kiln_manage::saves::archive::old_copies_in(std::slice::from_ref(&d))?;
            if !old.is_empty() {
                v["oldCopies"] = json!(old);
            }
            out.push(v);
        }
        Ok(Value::from(out))
    })
    .await
}

/// The game's own rotating copy of a save (`<file>.backup-N`, in a `backup` folder): not a current save slot.
fn rotating_copy(dir: &std::path::Path, s: &kiln_manage::saves::SaveSlot) -> bool {
    let p = std::path::Path::new(&s.path);
    let rel = p.strip_prefix(dir).unwrap_or(p);
    let in_backup = rel.parent().is_some_and(|f| f.components().any(|c| c.as_os_str().eq_ignore_ascii_case("backup")));
    let numbered = s.file.to_ascii_lowercase().rsplit_once(".backup-").is_some_and(|(_, n)| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()));
    in_backup || numbered
}

/// What a save folder is, in words.
fn location_says(d: &kiln_manage::saves::SaveDir) -> String {
    match (d.label.as_str(), &d.steam_id) {
        (_, Some(id)) => format!("Steam userdata of account {id} (remote: what Steam Cloud syncs)"),
        ("kiln-characters", _) => "Kiln's records of the characters (kiln/data/characters in the game folder)".into(),
        (l, _) if l.starts_with("local") => "the game's local Saved Games folder (keen games/Enshrouded)".into(),
        (l, _) => l.to_string(),
    }
}

async fn saves_backups(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    to_value(saves::saves_backups(str_arg(&a, "game_id")?).await?)
}

async fn updates_check(ctx: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let request = updates::UpdatesRequest {
        offline: opt_bool(&a, "offline")?.unwrap_or(false),
        refresh: opt_bool(&a, "refresh")?.unwrap_or(false),
        ..Default::default()
    };
    let report = to_value(updates::check(request).await?)?;
    // the launcher's pages show the same result at once, as after their own check
    ctx.host.emit(updates::EVENT, report.clone());
    Ok(report)
}

async fn task_get(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let id = str_arg(&a, "task_id")?;
    let wait = opt_u64(&a, "wait_s", 60)?.unwrap_or(0);
    let until = std::time::Instant::now() + std::time::Duration::from_secs(wait);
    loop {
        let t = app::task_get(id.clone()).await?;
        let ended = !matches!(t.state, app::TaskState::Queued | app::TaskState::Running);
        if ended || std::time::Instant::now() >= until {
            return task_answer(t).await;
        }
        tokio::time::sleep(std::time::Duration::from_millis(250)).await;
    }
}

/// A task as `task_get` gives it: a server's Start, Stop or Restart result is the server's summary (super::summary::server:
/// counts of its capability rows, not the rows), with its mods' load states (server_mods' list, when it reads).
async fn task_answer(t: app::Task) -> Result<Value, Error> {
    let kind = t.kind.clone();
    let mut v = to_value(t)?;
    if let Some(result) = v.get("result").filter(|r| super::summary::is_server_status(&kind, r)) {
        let id = result["id"].as_str().unwrap_or_default().to_string();
        // this PC's servers only (a remote one's task started from the launcher's page is not read over SSH here)
        let mods = match local_server(id).await {
            Ok(id) => server::server_mods(id).await.ok().and_then(|m| to_value(m).ok()),
            Err(_) => None,
        };
        v["result"] = super::summary::server(result, mods.as_ref());
    }
    Ok(v)
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::logs::LogChunk;

    fn chunk(text: String) -> LogChunk {
        LogChunk { file: "kiln.log".into(), offset: 1000, next: 1000 + text.len() as u64, size: 1000 + text.len() as u64, text, truncated: false }
    }

    #[test]
    fn a_log_too_long_for_the_answer_keeps_whole_lines_newest_first_for_a_tail() {
        // Windows paths and quotes: about four times their bytes in the MCP message
        let line = |i: usize| format!("{i:06} [info] loaded \"C:\\Games\\Enshrouded\\kiln\\mods\\night-owl\\night_owl.dll\"\n");
        let text: String = (0..2000).map(line).collect();
        assert!(text.len() < LOG_TEXT_ROOM && super::super::fit::nested_wire_len(&text) > LOG_TEXT_ROOM);
        // a tail: the newest lines, offset moved to them
        let mut c = chunk(text.clone());
        fit_log(&mut c, false, false);
        assert!(c.truncated && c.text.ends_with(&line(1999)) && c.text.starts_with(|ch: char| ch.is_ascii_digit()), "{}", &c.text[..80]);
        assert!(super::super::fit::nested_wire_len(&c.text) <= LOG_TEXT_ROOM);
        assert_eq!(c.offset, 1000 + (text.len() - c.text.len()) as u64);
        assert_eq!(c.next, 1000 + text.len() as u64);
        // a read from an offset: the first lines, next moved to after them
        let mut c = chunk(text.clone());
        fit_log(&mut c, true, false);
        assert!(c.truncated && c.text.starts_with(&line(0)) && c.text.ends_with('\n'));
        assert_eq!((c.offset, c.next), (1000, 1000 + c.text.len() as u64));
        // filtered lines: offset and next stay the range read
        let mut c = chunk(text.clone());
        fit_log(&mut c, false, true);
        assert!(c.truncated && c.text.ends_with(&line(1999)));
        assert_eq!((c.offset, c.next), (1000, 1000 + text.len() as u64));
        // a log that fits is as it was
        let mut c = chunk(line(1));
        fit_log(&mut c, false, false);
        assert!(!c.truncated && c.text == line(1) && c.offset == 1000);
    }
}
