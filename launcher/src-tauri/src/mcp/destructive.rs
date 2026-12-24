//! The destructive tools: each removes or overwrites something, so it runs only with `confirm: true` from the agent AND
//! the player's Yes in the launcher's popup ([`super::tools::call`]), which says what goes and where from (the question
//! fns here look it up first; something that is not there is refused before anyone is asked). Each then calls what its
//! button's Tauri command calls. Servers: this PC's only.

use super::change::{array, entry_of, game, kind_of, mod_targets};
use super::confirm::Question;
use super::read::local_server;
use super::tools::{Ask, Ctx, Kind, ToolDef, boolean, confirm_prop, obj, opt_bool, opt_str, shown, st, str_arg, task, to_value};
use crate::commands::{library, pack, profile, saves, server};
use kiln_manage::library::LibraryRef;
use kiln_manage::{Error, ErrorCode};
use serde_json::{Value, json};
use std::sync::Arc;

/// A destructive tool: `confirm` joins its arguments; `run` runs after the player's Yes to `question`'s question.
fn destructive(name: &'static str, title: &'static str, description: &'static str, mut props: Value, required: &[&str], gate: &'static str,
               (run, question): (super::tools::Run, Ask)) -> ToolDef {
    props["confirm"] = confirm_prop();
    let mut req = required.to_vec();
    req.push("confirm");
    ToolDef { name, title, description, schema: obj(props, &req), kind: Kind::Destructive, open_world: false, gate, run, question: Some(question) }
}

pub fn tools() -> Vec<ToolDef> {
    vec![
        destructive("server_remove", "Remove a server",
            "Removes a server on this PC from the launcher, as its Remove: delete_files also deletes its folder with the world in it. \
             Needs confirm: true and the player's Yes in the launcher.",
            json!({"server_id": st("The server (servers_list)."), "delete_files": boolean("Also delete its folder (the world in it too).")}),
            &["server_id"], "server_remove", (|c, a| Box::pin(server_remove(c, a)), |a| Box::pin(ask_server_remove(a)))),
        destructive("server_backup_restore", "Restore a server backup",
            "Puts a backup's world back on a server on this PC, as its Backups page's Restore (a tarball backup: the server stopped first). \
             Needs confirm: true and the player's Yes in the launcher. A task (task_get).",
            json!({"server_id": st("The server (servers_list)."), "name": st("The backup's name (server_backups).")}),
            &["server_id", "name"], "server_backup_restore", (|c, a| Box::pin(server_backup_restore(c, a)), |a| Box::pin(ask_server_backup_restore(a)))),
        destructive("saves_restore", "Restore a save backup",
            "Puts a save backup's files back for a game, as the Saves page's Restore: the saves there now are replaced. Refused while the \
             game runs. Needs confirm: true and the player's Yes in the launcher.",
            json!({"game_id": st("The game (status)."), "backup_id": st("The backup's id (saves_backups).")}),
            &["game_id", "backup_id"], "saves_restore", (|c, a| Box::pin(saves_restore(c, a)), |a| Box::pin(ask_saves(a, "saves_restore")))),
        destructive("saves_delete", "Delete a save backup",
            "Deletes one of a game's save backups, as the Saves page's Delete. Needs confirm: true and the player's Yes in the launcher.",
            json!({"game_id": st("The game (status)."), "backup_id": st("The backup's id (saves_backups).")}),
            &["game_id", "backup_id"], "saves_delete", (|c, a| Box::pin(saves_delete(c, a)), |a| Box::pin(ask_saves(a, "saves_delete")))),
        destructive("profile_delete", "Delete a profile",
            "Deletes a mod profile, as its page's Delete (the mods stay in the Library). Refused for a profile a game has active. Needs \
             confirm: true and the player's Yes in the launcher.",
            json!({"profile_id": st("The profile (profiles_list).")}),
            &["profile_id"], "profile_delete", (|c, a| Box::pin(profile_delete(c, a)), |a| Box::pin(ask_profile_delete(a)))),
        destructive("library_remove", "Remove a mod from the Library",
            "Removes a mod version from the Library, as the Library's Remove: past the profiles the launcher's question names (they lose \
             it). settings: also its settings, when this was its last version. Refused while a game runs. Needs confirm: true and the \
             player's Yes in the launcher.",
            json!({
                "id": st("The mod's id (mods_list)."),
                "kind": st("Its kind, when two kinds share the id."),
                "version": st("The version (needed when the Library has more than one)."),
                "settings": boolean("Also remove its settings (a copy goes into the launcher's backups)."),
            }),
            &["id"], "library_remove", (|c, a| Box::pin(library_remove(c, a)), |a| Box::pin(ask_library_remove(a)))),
        destructive("pack_uninstall", "Uninstall a pack",
            "Uninstalls a Crucible pack's profile, as its Uninstall (the Library keeps the mods; the answer lists those nothing uses now). \
             Needs confirm: true and the player's Yes in the launcher.",
            json!({"profile_id": st("The pack's profile (profiles_list).")}),
            &["profile_id"], "pack_uninstall", (|c, a| Box::pin(pack_uninstall(c, a)), |a| Box::pin(ask_pack_uninstall(a)))),
        destructive("server_mods_remove", "Remove mods from a server",
            "Takes mods off a server on this PC, as its Mods page's Remove: they go into the launcher's backups (Undo there puts them back). \
             by_hand and skill_costs: the player's consent the list needs (the launcher's question names it). Needs confirm: true and the \
             player's Yes in the launcher. A task (task_get).",
            json!({
                "server_id": st("The server (servers_list)."),
                "mods": json!({"type": "array", "description": "The mods (server_mods' folder names).", "minItems": 1, "maxItems": 200,
                    "items": obj(json!({"folder": st("The mod's folder or package name on the server."), "kind": st("Its kind (server_mods).")}), &["folder"])}),
                "by_hand": boolean("Also mods someone put there by hand."),
                "skill_costs": boolean("Also mods that change skill costs (players' talent trees may be reset)."),
            }),
            &["server_id", "mods"], "server_mods_remove", (|c, a| Box::pin(server_mods_remove(c, a)), |a| Box::pin(ask_server_mods_remove(a)))),
        destructive("doctor_repair", "Run a Kiln Doctor repair",
            "Runs the repair Kiln Doctor offers for one finding of doctor_scan (a fix of kind \"doctor\"), as the Doctor page's Fix: \
             repair-eml restores one verified file and keeps its old copy, steam-verify asks Steam to check the game's files, set-aside-loader moves another loader's own loader into Kiln Doctor's \
             backups, chain-off switches off chain-load lines to missing DLLs, compat-layers clears breaking per-user Windows compatibility layers (HKCU). The launcher's question lists each change. Refused while \
             the game runs or Steam updates it. Undo: doctor_undo. Needs confirm: true and the player's Yes in the launcher.",
            json!({"game_id": st("The game (status)."), "finding_id": st("The finding's id (doctor_scan).")}),
            &["game_id", "finding_id"], "doctor_repair", (|c, a| Box::pin(doctor_repair(c, a)), |a| Box::pin(ask_doctor_repair(a)))),
        destructive("doctor_undo", "Undo a Kiln Doctor repair",
            "Puts back what one of Kiln Doctor's repairs changed (a record of doctor_scan's history that can be undone), as the Doctor \
             page's Undo: only while the files (or, for compat-layers, the Windows settings) are still as the repair left them. Needs confirm: true and the player's Yes in the launcher.",
            json!({"game_id": st("The game (status)."), "record_id": st("The repair's id (doctor_scan's history).")}),
            &["game_id", "record_id"], "doctor_undo", (|c, a| Box::pin(doctor_undo(c, a)), |a| Box::pin(ask_doctor_undo(a)))),
    ]
}

// ---------------------------------------------------------------- server_remove

async fn ask_server_remove(a: Value) -> Result<Question, Error> {
    let s = server::server_get(local_server(str_arg(&a, "server_id")?).await?).await?;
    let dir = s.dir.as_ref().map(|d| d.display().to_string()).unwrap_or_default();
    Ok(if opt_bool(&a, "delete_files")?.unwrap_or(false) {
        Question::new("server_remove_files", &[("server", &s.name)]).line("folder", &[("path", &dir)]).line("deletesFiles", &[]).line("gone", &[])
    } else {
        Question::new("server_remove", &[("server", &s.name)]).line("folder", &[("path", &dir)]).line("keepsFiles", &[])
    })
}

async fn server_remove(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let id = local_server(str_arg(&a, "server_id")?).await?;
    server::server_remove(id, opt_bool(&a, "delete_files")?.unwrap_or(false)).await?;
    Ok(json!({"removed": true}))
}

// ---------------------------------------------------------------- server_backup_restore

async fn ask_server_backup_restore(a: Value) -> Result<Question, Error> {
    let id = local_server(str_arg(&a, "server_id")?).await?;
    let name = str_arg(&a, "name")?;
    let s = server::server_get(id.clone()).await?;
    let b = server::server_backups(id).await?.into_iter().find(|b| b.name == name)
        .ok_or_else(|| Error::not_found(format!("{} has no backup {name} (server_backups lists them).", s.name)))?;
    let dir = s.dir.as_ref().map(|d| d.display().to_string()).unwrap_or_default();
    Ok(Question::new("server_backup_restore", &[("server", &s.name), ("backup", &format!("{} ({})", b.name, b.created))])
        .line("serverWorld", &[]).line("folder", &[("path", &dir)]))
}

async fn server_backup_restore(ctx: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let id = local_server(str_arg(&a, "server_id")?).await?;
    Ok(task(server::server_backup_restore_to(&ctx.sink(), id, str_arg(&a, "name")?)))
}

// ---------------------------------------------------------------- saves

async fn ask_saves(a: Value, tool: &str) -> Result<Question, Error> {
    let game_id = str_arg(&a, "game_id")?;
    let id = str_arg(&a, "backup_id")?;
    let g = game(&game_id).await?;
    let b = saves::saves_backups(game_id).await?.into_iter().find(|b| b.id == id)
        .ok_or_else(|| Error::not_found(format!("This game has no save backup {id} (saves_backups lists them).")))?;
    let q = Question::new(tool, &[("when", &b.created)]);
    let q = if tool == "saves_restore" { q.line("saves", &[]) } else { q };
    let q = q.line("game", &[("path", &g.path.display().to_string())]);
    let q = match b.note.as_deref().filter(|n| !n.trim().is_empty()) {
        Some(n) => q.line("note", &[("note", n)]),
        None => q,
    };
    Ok(if tool == "saves_delete" { q.line("gone", &[]) } else { q })
}

async fn saves_restore(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let res = saves::saves_restore(str_arg(&a, "game_id")?, str_arg(&a, "backup_id")?).await?;
    let mut out = serde_json::Map::new();
    out.insert("restored".into(), json!(true));
    if !res.world_files_aside.is_empty() {
        out.insert("worldFilesAside".into(), json!(res.world_files_aside));
    }
    if res.world_files_omitted {
        out.insert("note".into(), json!(kiln_manage::saves::WORLD_FILES_OMITTED_NOTE));
    }
    Ok(Value::Object(out))
}

async fn saves_delete(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    saves::saves_delete(str_arg(&a, "game_id")?, str_arg(&a, "backup_id")?).await?;
    Ok(json!({"deleted": true}))
}

// ---------------------------------------------------------------- profile_delete, pack_uninstall

async fn ask_profile_delete(a: Value) -> Result<Question, Error> {
    let p = profile::profile_get(str_arg(&a, "profile_id")?).await?;
    Ok(Question::new("profile_delete", &[("profile", &p.name)]).line("profileMods", &[]))
}

async fn profile_delete(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    profile::profile_delete(str_arg(&a, "profile_id")?).await?;
    Ok(json!({"deleted": true}))
}

async fn ask_pack_uninstall(a: Value) -> Result<Question, Error> {
    let pid = str_arg(&a, "profile_id")?;
    let i = pack::pack_instance(pid.clone()).await?.ok_or_else(|| Error::not_found(format!("Profile {pid} is no Crucible pack.")))?;
    Ok(Question::new("pack_uninstall", &[("profile", &format!("{} {}", i.name, i.version))]).line("packProfile", &[]))
}

async fn pack_uninstall(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    to_value(pack::pack_uninstall(str_arg(&a, "profile_id")?).await?)
}

// ---------------------------------------------------------------- library_remove

/// The Library version the arguments name: `version`, or the only one.
async fn library_target(a: &Value) -> Result<(String, LibraryRef), Error> {
    let id = str_arg(a, "id")?;
    let kind = opt_str(a, "kind")?.map(|k| kind_of(&k)).transpose()?;
    let e = entry_of(&library::library_list(None).await?, &id, kind)?;
    let v = match opt_str(a, "version")? {
        Some(want) => e.versions.iter().find(|v| v.version == want).ok_or_else(|| Error::not_found(format!("The Library has no {id} {want}.")))?,
        None if e.versions.len() == 1 => &e.versions[0],
        None => return Err(Error::invalid(format!("The Library has {id} {}: give \"version\".",
            e.versions.iter().map(|v| v.version.as_str()).collect::<Vec<_>>().join(", ")))),
    };
    Ok((e.name.clone(), LibraryRef { kind: e.kind, id: e.id.clone(), version: v.version.clone(), hash: v.hash.clone() }))
}

async fn ask_library_remove(a: Value) -> Result<Question, Error> {
    let (name, r) = library_target(&a).await?;
    let users = library::library_users(r.clone()).await?;
    let q = Question::new("library_remove", &[("name", &name), ("version", &r.version)]);
    let q = if users.is_empty() { q } else { q.line("usedBy", &[("users", &users.join(", "))]) };
    Ok(q.line_if(opt_bool(&a, "settings")?.unwrap_or(false), "settings", &[]).line("gone", &[]).keep(json!(users)))
}

async fn library_remove(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let (_, r) = library_target(&a).await?;
    // past exactly the users the player was shown: one more since is a conflict, as in the Library's own dialog
    let users: Vec<String> = serde_json::from_value(shown(&a).clone())
        .map_err(|_| Error::new(ErrorCode::Internal, "library_remove ran without the question the player answered."))?;
    let settings = library::library_remove(r, false, Some(users), opt_bool(&a, "settings")?).await?;
    Ok(json!({"removed": true, "settings": to_value(settings)?}))
}

// ---------------------------------------------------------------- server_mods_remove

async fn ask_server_mods_remove(a: Value) -> Result<Question, Error> {
    let id = local_server(str_arg(&a, "server_id")?).await?;
    let s = server::server_get(id.clone()).await?;
    let targets = mod_targets(array(&a, "mods", true)?)?;
    let on = server::server_mods(id).await?;
    let mut names = Vec::new();
    for t in &targets {
        let m = on.iter().find(|m| m.folder == t.folder && t.kind.is_none_or(|k| m.kind.unwrap_or(kiln_manage::manifest::ModKind::Kiln) == k))
            .ok_or_else(|| Error::not_found(format!("{} has no mod {} (server_mods lists them).", s.name, t.folder)))?;
        names.push(match &m.version { Some(v) => format!("{} {v}", m.id), None => m.id.clone() });
    }
    Ok(Question::new("server_mods_remove", &[("server", &s.name)])
        .line("serverMods", &[("names", &names.join(", "))])
        .line("backedUp", &[])
        .line_if(opt_bool(&a, "by_hand")?.unwrap_or(false), "byHand", &[])
        .line_if(opt_bool(&a, "skill_costs")?.unwrap_or(false), "skillCosts", &[]))
}

async fn server_mods_remove(ctx: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let id = local_server(str_arg(&a, "server_id")?).await?;
    let mods = mod_targets(array(&a, "mods", true)?)?;
    let options = kiln_manage::server::manage::RemoveOptions {
        by_hand: opt_bool(&a, "by_hand")?.unwrap_or(false),
        skill_costs: opt_bool(&a, "skill_costs")?.unwrap_or(false),
    };
    Ok(task(server::server_mods_remove_to(&ctx.sink(), id, mods, Some(options))))
}

// ---------------------------------------------------------------- Kiln Doctor

/// A truncated name or list would let the player approve changes they cannot see.
fn doctor_name(value: &str) -> Result<&str, Error> {
    if super::confirm::clean(value) != value {
        return Err(Error::new(ErrorCode::Refused, "Review this repair on the Doctor page. The popup cannot show every name in full."));
    }
    Ok(value)
}

async fn ask_doctor_repair(a: Value) -> Result<Question, Error> {
    use kiln_manage::doctor::{ChangeOp, FixKind};
    let game_id = str_arg(&a, "game_id")?;
    let finding_id = str_arg(&a, "finding_id")?;
    let g = game(&game_id).await?;
    let path = g.path.display().to_string();
    let scan = crate::state::blocking(move || crate::commands::doctor::scan_install(&g)).await?;
    let f = scan.findings.iter().find(|f| f.id == finding_id)
        .ok_or_else(|| Error::not_found(format!("Kiln Doctor finds no \"{finding_id}\" in this game now (doctor_scan lists what it finds).")))?;
    let fix = f.fix.as_ref().filter(|x| x.kind == FixKind::Doctor).ok_or_else(|| Error::new(ErrorCode::Refused,
        format!("\"{finding_id}\" is not one of Kiln Doctor's own repairs: its fix in doctor_scan says which launcher page or steps fix it.")))?;
    if let Some(why) = &fix.blocked {
        let code = if scan.game_running { ErrorCode::GameRunning } else if scan.steam_updating { ErrorCode::SteamUpdating } else { ErrorCode::Refused };
        return Err(Error::new(code, why.clone()));
    }
    let key = match fix.action.as_deref() {
        Some("steam-verify") => "doctor_steam_verify",
        Some("repair-eml") => "doctor_repair_eml",
        Some("set-aside-loader") => "doctor_set_aside",
        Some("compat-layers") => "doctor_compat_layers",
        _ => "doctor_chain_off",
    };
    let loader = f.args.get("loader").cloned().unwrap_or_default();
    let mut q = Question::new(key, &[("loader", &loader)]).line("game", &[("path", doctor_name(&path)?)]);
    for c in &fix.changes {
        q = match c.op {
            ChangeOp::RestoreEml => q.line("doctorRestoreEml", &[
                ("file", doctor_name(&c.path)?), ("backupFile", doctor_name(c.to.as_deref().unwrap_or_default())?),
            ]),
            ChangeOp::Move => q.line("doctorMove", &[("file", doctor_name(&c.path)?)]),
            ChangeOp::SwitchOff => q.line("doctorSwitchOff", &[("line", doctor_name(c.line.as_deref().unwrap_or_default())?)]),
            ChangeOp::SteamVerify => q.line("doctorSteam", &[]),
            ChangeOp::Install => q,
            ChangeOp::RegistryValue => match c.to.as_deref() {
                Some(to) => q.line("doctorRegChange", &[
                    ("name", doctor_name(&c.path)?),
                    ("from", doctor_name(c.line.as_deref().unwrap_or_default())?),
                    ("to", doctor_name(to)?),
                ]),
                None => q.line("doctorRegRemove", &[
                    ("name", doctor_name(&c.path)?),
                    ("value", doctor_name(c.line.as_deref().unwrap_or_default())?),
                ]),
            },
        };
    }
    if let Some(names) = f.args.get("onlyThere").filter(|n| !n.is_empty()) {
        q = q.line("doctorOnlyThere", &[("names", doctor_name(names)?)]);
    }
    // the repair runs only as the player saw it: the token of this plan
    Ok(q.line_if(fix.undo, "doctorUndo", &[]).keep(json!({"token": fix.token})))
}

async fn doctor_repair(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let game_id = str_arg(&a, "game_id")?;
    let finding_id = str_arg(&a, "finding_id")?;
    let token = shown(&a).get("token").and_then(|t| t.as_str()).unwrap_or_default().to_string();
    let rec = crate::state::blocking(move || crate::commands::doctor::repair_game(&game_id, &finding_id, &token, kiln_manage::doctor::By::Mcp)).await?;
    to_value(rec)
}

async fn ask_doctor_undo(a: Value) -> Result<Question, Error> {
    let game_id = str_arg(&a, "game_id")?;
    let record_id = str_arg(&a, "record_id")?;
    let g = game(&game_id).await?;
    let path = g.path.display().to_string();
    let scan = crate::state::blocking(move || crate::commands::doctor::scan_install(&g)).await?;
    if scan.game_running || scan.steam_updating {
        let code = if scan.game_running { ErrorCode::GameRunning } else { ErrorCode::SteamUpdating };
        return Err(Error::new(code, "Close the game and wait for Steam to finish before undoing a repair."));
    }
    let rec = scan.history.into_iter().find(|r| r.id == record_id)
        .ok_or_else(|| Error::not_found(format!("This game has no Kiln Doctor repair {record_id} (doctor_scan's history lists them).")))?;
    if !rec.can_undo() {
        return Err(Error::new(ErrorCode::Refused, format!("Kiln Doctor's repair {record_id} has nothing to undo (it was undone, failed, or changed no file).")));
    }
    let mut q = Question::new("doctor_undo", &[("when", &rec.at)]).line("game", &[("path", doctor_name(&path)?)]);
    for m in &rec.files {
        q = q.line("doctorPutBack", &[("file", doctor_name(&m.from)?)]);
    }
    for change in rec.changes.iter().filter(|c| c.op == kiln_manage::doctor::ChangeOp::SwitchOff) {
        q = q.line("doctorChainBack", &[("line", doctor_name(change.line.as_deref().unwrap_or_default())?)]);
    }
    for change in rec.changes.iter().filter(|c| c.op == kiln_manage::doctor::ChangeOp::RegistryValue) {
        q = q.line("doctorRegPutBack", &[
            ("name", doctor_name(&change.path)?),
            ("value", doctor_name(change.line.as_deref().unwrap_or_default())?),
        ]);
    }
    Ok(q)
}

async fn doctor_undo(_: Arc<Ctx>, a: Value) -> Result<Value, Error> {
    let game_id = str_arg(&a, "game_id")?;
    let record_id = str_arg(&a, "record_id")?;
    let rec = crate::state::blocking(move || crate::commands::doctor::undo_game(&game_id, &record_id, kiln_manage::doctor::By::Mcp)).await?;
    to_value(rec)
}
