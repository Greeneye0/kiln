//! The host ops on files every backend shares (control-port.md sections 2.2 and 8): `enshrouded_server.json`
//! (`host.settings_*`) and `kiln/config` (`host.config_*`). Reads and writes go through the jail ([`OpCtx::jail`], or a
//! [`Jail`] on the server folder for `enshrouded_server.json`), so a link swapped into either folder is refused.

use super::host::Backend;
use super::{Caller, OpCtx, OpError, OpResult};
use crate::control::jail::{self, Jail};
use crate::control::proto::{Area, Role, code};
use serde_json::{Map, Value, json};
use std::io::Read;

/// The longest file `host.config_get` answers in a frame (larger ones: the file download of the `config` area).
pub const MAX_CONFIG_TEXT: u64 = 4 * 1024 * 1024;
/// How many files `host.config_files` lists.
pub const MAX_CONFIG_FILES: usize = 2000;
/// How deep `host.config_files` looks below `kiln/config`.
const MAX_DEPTH: usize = 6;

fn blocking_err(_: tokio::task::JoinError) -> OpError {
    OpError::new(code::INTERNAL, "the operation stopped unexpectedly")
}

fn read_all(f: &mut std::fs::File, max: u64, what: &str) -> std::result::Result<Vec<u8>, OpError> {
    let len = f.metadata().map(|m| m.len()).unwrap_or(0);
    if len > max {
        return Err(OpError::new(code::TOO_LARGE, format!("{what} is {len} bytes; download it from its area instead")).with_detail(json!({"bytes": len, "max": max})));
    }
    let mut buf = Vec::with_capacity(len as usize);
    f.take(max + 1).read_to_end(&mut buf).map_err(|e| OpError::new(code::OP_FAILED, format!("reading {what}: {e}")))?;
    if buf.len() as u64 > max {
        return Err(OpError::new(code::TOO_LARGE, format!("{what} grew past {max} bytes while it was read")));
    }
    Ok(buf)
}

// ---------------------------------------------------------------------------------------------------------------
// enshrouded_server.json

/// The server's settings file in its folder, opened through a jail (no link followed).
fn server_jail<B: Backend + ?Sized>(b: &B) -> std::result::Result<Jail, OpError> {
    Jail::open(b.server_dir()).map(|j| j.named("server")).map_err(|_| OpError::new(code::NOT_FOUND, "the server folder cannot be opened"))
}

fn read_settings_text(j: &Jail) -> std::result::Result<String, OpError> {
    let mut f = j.open_file(crate::server::game::CONFIG).map_err(|e| {
        let mut oe = OpError::from(e);
        oe.message = format!("{} cannot be read", crate::server::game::CONFIG);
        oe
    })?;
    let bytes = read_all(&mut f, MAX_CONFIG_TEXT, crate::server::game::CONFIG)?;
    String::from_utf8(bytes).map_err(|_| OpError::new(code::OP_FAILED, format!("{} is not UTF-8", crate::server::game::CONFIG)))
}

/// Group passwords are shown to operators and owners (they set them); a viewer sees whether one is set.
pub fn redact_for(role: Role, mut values: Value) -> Value {
    if role >= Role::Operator {
        return values;
    }
    if let Some(groups) = values.get_mut("userGroups").and_then(Value::as_array_mut) {
        for g in groups.iter_mut().filter_map(Value::as_object_mut) {
            if let Some(pw) = g.get_mut("password") {
                let set = pw.as_str().is_some_and(|s| !s.is_empty());
                *pw = if set { json!("<secret>") } else { json!("") };
            }
        }
    }
    values
}

/// `host.settings_get`: `{settings, locked, mode, schema}`.
pub async fn settings_get<B: Backend>(b: &B, role: Role) -> OpResult {
    let (mode, locked) = b.settings_locks().await?;
    let j = server_jail(b)?;
    let text = tokio::task::spawn_blocking(move || read_settings_text(&j)).await.map_err(blocking_err)??;
    let values = crate::admin::parse_jsonc(&text).map_err(|e| OpError::new(code::OP_FAILED, format!("{}: {}", crate::server::game::CONFIG, e.message)))?;
    Ok(json!({
        "settings": redact_for(role, values),
        "locked": locked,
        "mode": mode,
        "schema": crate::server::settings::schema(),
    }))
}

/// The edit `host.settings_set` takes: `values` (an object of the settings editor's shape: `{gameSettings: {...},
/// name, ...}`), or `path` and `value` (`gameSettings.playerHealthFactor`, `name`; at most two parts).
pub fn edit_of(args: &Map<String, Value>) -> std::result::Result<Value, OpError> {
    if let Some(v) = args.get("values") {
        return match v {
            Value::Object(_) => Ok(v.clone()),
            _ => Err(OpError::new(code::INVALID_ARGUMENT, "values is an object")),
        };
    }
    let path = super::host::arg_str(args, "path")?;
    let value = args.get("value").cloned().ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "value is required"))?;
    let parts: Vec<&str> = path.split('.').collect();
    if parts.iter().any(|p| p.is_empty()) || parts.len() > 2 {
        return Err(OpError::new(code::INVALID_ARGUMENT, "path is a key (name) or a key in a section (gameSettings.playerHealthFactor)"));
    }
    Ok(match parts.as_slice() {
        [k] => json!({ *k: value }),
        [s, k] => json!({ *s: { *k: value } }),
        _ => unreachable!(),
    })
}

/// The paths an edit touches (`name`, `gameSettings.x`, `userGroups`).
pub fn edit_paths(edit: &Value) -> Vec<String> {
    let mut out = Vec::new();
    if let Some(o) = edit.as_object() {
        for (k, v) in o {
            match v.as_object() {
                Some(inner) if k == "gameSettings" => out.extend(inner.keys().map(|ik| format!("{k}.{ik}"))),
                _ => out.push(k.clone()),
            }
        }
    }
    out
}

/// Is `path` locked by an entry of `locked` (the same path, or a section it is in, or a key below it)?
pub fn is_locked(path: &str, locked: &[String]) -> bool {
    locked.iter().any(|l| l == path || path.starts_with(&format!("{l}.")) || l.starts_with(&format!("{path}.")))
}

/// What a lock covers: a lock on a key of one `userGroups` entry (`userGroups.1.password`) covers that whole entry,
/// so its group cannot be renamed, moved or dropped from under the host's value either; the other groups stay free.
/// Any other lock covers its own path.
pub fn lock_scope(lock: &str) -> String {
    let mut parts = lock.splitn(3, '.');
    match (parts.next(), parts.next()) {
        (Some("userGroups"), Some(i)) if !i.is_empty() && i.bytes().all(|b| b.is_ascii_digit()) => format!("userGroups.{i}"),
        _ => lock.to_string(),
    }
}

/// The dotted paths whose values differ between two settings documents, down to single keys and list entries
/// (`name`, `gameSettings.playerHealthFactor`, `userGroups.1.password`, `bannedAccounts.3`). A key that is missing
/// and one that is null are the same.
pub fn changed_paths(old: &Value, new: &Value) -> Vec<String> {
    fn walk(old: &Value, new: &Value, at: &str, out: &mut Vec<String>) {
        let join = |k: &str| if at.is_empty() { k.to_string() } else { format!("{at}.{k}") };
        match (old, new) {
            (Value::Object(a), Value::Object(b)) => {
                for k in a.keys().chain(b.keys().filter(|k| !a.contains_key(*k))) {
                    walk(a.get(k).unwrap_or(&Value::Null), b.get(k).unwrap_or(&Value::Null), &join(k), out);
                }
            }
            (Value::Array(a), Value::Array(b)) => {
                for i in 0..a.len().max(b.len()) {
                    walk(a.get(i).unwrap_or(&Value::Null), b.get(i).unwrap_or(&Value::Null), &join(&i.to_string()), out);
                }
            }
            _ if old != new => out.push(at.to_string()),
            _ => {}
        }
    }
    let mut out = Vec::new();
    walk(old, new, "", &mut out);
    out
}

/// The first change a lock refuses, as the op's error: it names the locked entry (and the group, for `userGroups`).
pub fn refuse_locked(changed: &[String], locked: &[String], current: &Value) -> std::result::Result<(), OpError> {
    for lock in locked {
        let scope = lock_scope(lock);
        if let Some(p) = changed.iter().find(|p| is_locked(p, std::slice::from_ref(&scope))) {
            let group = scope.strip_prefix("userGroups.").and_then(|i| i.parse::<usize>().ok()).and_then(|i| current["userGroups"][i]["name"].as_str());
            let what = match group {
                Some(g) => format!("{scope} (the {g:?} group)"),
                None => scope.clone(),
            };
            return Err(OpError::new(code::REFUSED, format!("{what} is set by the host at every start ({lock}); change the rest, or that one where the host sets it"))
                .with_detail(json!({"locked": lock, "entry": scope, "path": p})));
        }
    }
    Ok(())
}

/// Keys only an owner may change through the port: `queryPort` is also the control port's own number unless the host
/// names another (`KILN_CONTROL_PORT`, kilnctl's `control_port`), so an operator could move the port under everyone.
pub const OWNER_KEYS: &[&str] = &["queryPort"];

/// May `host.settings_set` write at all, in this mode and state? `Ok(live)`: whether the server's own file is
/// written while the game runs (`merge`).
pub fn settings_gate(mode: &str, has_sources: bool, running: bool) -> std::result::Result<bool, OpError> {
    if mode == "env" {
        return Err(OpError::new(code::REFUSED, "the host's environment writes enshrouded_server.json at every start (SERVER_CONFIG_MODE=env): change the settings there")
            .with_detail(json!({"mode": mode})));
    }
    let live = mode == "merge";
    if running && !has_sources && !live {
        return Err(OpError::new(code::REFUSED, "the server is running: change its settings while it is stopped (it reads them at its start)"));
    }
    Ok(live)
}

/// The changes an edit makes, against the locks and the owner's keys.
pub fn check_changes(role: Role, changed: &[String], locked: &[String], current: &Value) -> std::result::Result<(), OpError> {
    refuse_locked(changed, locked, current)?;
    if role < Role::Owner
        && let Some(k) = OWNER_KEYS.iter().find(|k| changed.iter().any(|p| p == *k))
    {
        return Err(OpError::new(code::FORBIDDEN, format!("only an owner changes {k}: the control port listens on it unless the host names another port")));
    }
    Ok(())
}

/// `host.settings_set`: the edit validated with the settings editor's rules ([`crate::server::settings::validate`] and
/// [`crate::server::settings::apply_edit`]: only the values that change are spliced in; `saveDirectory`,
/// `logDirectory` and `ip` are not editable keys). Locks and owner keys are checked against what the edit really
/// changes, so a client may send back the whole document it read.
/// - Docker `env` mode: refused; the environment writes the whole file at every start.
/// - Docker `merge` mode: refused only on the locked paths (`settings_locks`; one `userGroups` entry's lock covers
///   that entry only). The server's file is written also while the game runs: the game reads it at its next start
///   and does not write it while it runs (docs/re/settings.md; an in-game ban may, not traced).
/// - Docker `file` mode: `/data/config` first (it wins at every start), then the server's copy unless the game runs.
/// - kilnctl: refused while the game runs (the launcher's own rule for a local server); `queryPort` is the instance
///   file's (kilnctl's preflight refuses a server file that differs).
pub async fn settings_set<B: Backend>(b: &B, ctx: &OpCtx, role: Role, args: &Map<String, Value>, running: bool) -> OpResult {
    let edit = edit_of(args)?;
    if edit_paths(&edit).is_empty() {
        return Err(OpError::new(code::INVALID_ARGUMENT, "nothing to change"));
    }
    let (mode, locked) = b.settings_locks().await?;
    let sources = b.settings_sources(&mode);
    let live = settings_gate(&mode, !sources.is_empty(), running)?;
    let guard = ctx.disk_guard();
    let server = server_jail(b)?;
    let source_jails = sources
        .iter()
        .map(|d| Jail::open(d).map(|j| j.named("config")).map_err(|_| OpError::new(code::REFUSED, "the host's settings folder cannot be written").with_detail(json!({"why": "host-folder-read-only"}))))
        .collect::<std::result::Result<Vec<_>, _>>()?;
    tokio::task::spawn_blocking(move || -> OpResult {
        let parse = |text: &str| crate::admin::parse_jsonc(text).map_err(|e| OpError::new(code::OP_FAILED, format!("{}: {}", crate::server::game::CONFIG, e.message)));
        // what the edit changes, against the file that wins at the next start (the host's source, else the server's)
        let server_text = read_settings_text(&server)?;
        let authoritative = match source_jails.first().map(read_settings_text) {
            Some(Ok(t)) => t,
            Some(Err(e)) if e.code != code::NOT_FOUND => return Err(e),
            _ => server_text.clone(),
        };
        let current = parse(&authoritative)?;
        let merged = crate::server::settings::validate(&edit, &current).map_err(OpError::from)?;
        let changed = changed_paths(&current, &merged);
        check_changes(role, &changed, &locked, &current)?;
        let mut written = Vec::new();
        // the host's source first (it wins at the next start), then the server's copy (not while the game runs,
        // except in merge mode, where the server's copy is the file)
        let mut targets: Vec<(&Jail, &str)> = source_jails.iter().map(|j| (j, "source")).collect();
        if !running || live {
            targets.push((&server, "server"));
        }
        for (j, what) in targets {
            let text = match read_settings_text(j) {
                Ok(t) => t,
                // a source folder without the file yet: start from the server's
                Err(e) if what == "source" && e.code == code::NOT_FOUND => server_text.clone(),
                Err(e) => return Err(e),
            };
            let out = crate::server::settings::apply_edit(&text, &edit).map_err(OpError::from)?;
            if out != text {
                j.write(crate::server::game::CONFIG, &mut out.as_bytes(), out.len() as u64, &guard, false).map_err(OpError::from)?;
                written.push(what);
            }
        }
        Ok(json!({"changed": changed, "written": written, "nextStart": running}))
    })
    .await
    .map_err(blocking_err)?
}

// ---------------------------------------------------------------------------------------------------------------
// kiln/config

fn list_files(j: &Jail, rel: &str, depth: usize, out: &mut Vec<String>) {
    if depth > MAX_DEPTH || out.len() >= MAX_CONFIG_FILES {
        return;
    }
    let Ok(dir) = (if rel.is_empty() { j.open_dir("") } else { j.open_dir(rel) }) else { return };
    let path = format!("/proc/self/fd/{}", std::os::fd::AsRawFd::as_raw_fd(&dir));
    let Ok(rd) = std::fs::read_dir(&path) else { return };
    let mut names: Vec<(String, bool)> = rd
        .flatten()
        .filter_map(|e| {
            let name = e.file_name().into_string().ok()?;
            let ft = e.file_type().ok()?;
            // links are never followed; dot names are the jail's temporary files and the image's own
            (!ft.is_symlink() && !name.starts_with('.') && jail::check_component(&name).is_ok()).then_some((name, ft.is_dir()))
        })
        .collect();
    names.sort();
    for (name, is_dir) in names {
        let p = if rel.is_empty() { name } else { format!("{rel}/{name}") };
        if is_dir {
            list_files(j, &p, depth + 1, out);
        } else {
            out.push(p);
        }
        if out.len() >= MAX_CONFIG_FILES {
            return;
        }
    }
}

/// `host.config_files`: `{files: [{file, bytes, origin, changeable, why?}]}`.
pub async fn config_files<B: Backend>(b: &B, ctx: &OpCtx) -> OpResult {
    let j = ctx.jail(Area::Config, None)?;
    let files = tokio::task::spawn_blocking(move || {
        let mut names = Vec::new();
        list_files(&j, "", 0, &mut names);
        names.into_iter().map(|n| {
            let bytes = j.open_file(&n).ok().and_then(|f| f.metadata().ok()).map(|m| m.len());
            (n, bytes)
        }).collect::<Vec<_>>()
    })
    .await
    .map_err(blocking_err)?;
    let mut out = Vec::with_capacity(files.len());
    for (file, bytes) in files {
        let o = b.config_owner(file.clone()).await?;
        let mut e = json!({"file": file, "bytes": bytes, "origin": o.origin, "changeable": o.changeable});
        if let Some(w) = o.why {
            e["why"] = json!(w);
        }
        out.push(e);
    }
    Ok(json!({"files": out}))
}

/// `host.config_get`: `{file, text, bytes, sha256}`.
pub async fn config_get(ctx: &OpCtx, file: &str) -> OpResult {
    jail::check_rel(file).map_err(OpError::from)?;
    let j = ctx.jail(Area::Config, None)?;
    let file = file.to_string();
    tokio::task::spawn_blocking(move || {
        let mut f = j.open_file(&file).map_err(OpError::from)?;
        let bytes = read_all(&mut f, MAX_CONFIG_TEXT, &file)?;
        let sha = crate::hash::sha256_hex(&bytes);
        let text = String::from_utf8(bytes).map_err(|_| OpError::new(code::INVALID_ARGUMENT, format!("{file} is not text; download it from the config area")))?;
        Ok(json!({"file": file, "bytes": text.len(), "sha256": sha, "text": text}))
    })
    .await
    .map_err(blocking_err)?
}

/// `host.config_put`: `file` and `text` or `upload`. A file the host's own folder maps (Docker's `/data/config`) is
/// written there first, or the next start would copy the old one back; one the host keeps read-only is refused.
pub async fn config_put<B: Backend>(b: &B, ctx: &OpCtx, caller: &Caller, args: &Map<String, Value>) -> OpResult {
    let file = super::host::arg_str(args, "file")?.to_string();
    jail::check_rel(&file).map_err(OpError::from)?;
    enum Src {
        Text(String),
        Upload(super::files::UploadFile),
    }
    let src = match (args.get("text"), args.get("upload")) {
        (Some(Value::String(t)), None) => Src::Text(t.clone()),
        (None, Some(Value::String(id))) => Src::Upload(ctx.take_upload(caller, id)?),
        _ => return Err(OpError::new(code::INVALID_ARGUMENT, "text (a string) or upload is required, not both")),
    };
    let owner = b.config_owner(file.clone()).await?;
    if !owner.changeable {
        let why = owner.why.unwrap_or_else(|| "not-changeable".into());
        return Err(OpError::new(code::REFUSED, format!("{file} cannot be changed here ({why})")).with_detail(json!({"origin": owner.origin, "why": why})));
    }
    let server = ctx.jail(Area::Config, None)?;
    let source = match &owner.src {
        Some((root, rel)) => {
            jail::check_rel(rel).map_err(OpError::from)?;
            let j = Jail::open(root).map(|j| j.named("config")).map_err(|_| OpError::new(code::REFUSED, format!("{file} cannot be changed here (host-folder-read-only)")).with_detail(json!({"why": "host-folder-read-only"})))?;
            Some((j, rel.clone()))
        }
        None => None,
    };
    let guard = ctx.disk_guard();
    tokio::task::spawn_blocking(move || -> OpResult {
        let open = |src: &Src| -> std::result::Result<(Box<dyn Read>, u64), OpError> {
            Ok(match src {
                Src::Text(t) => (Box::new(std::io::Cursor::new(t.clone().into_bytes())), t.len() as u64),
                Src::Upload(u) => {
                    let f = std::fs::File::open(&u.path).map_err(|e| OpError::new(code::OP_FAILED, format!("the upload cannot be read: {e}")))?;
                    (Box::new(f), u.bytes)
                }
            })
        };
        let mut written = Vec::new();
        if let Some((j, rel)) = &source {
            let (mut r, n) = open(&src)?;
            j.write(rel, &mut r, n, &guard, true).map_err(OpError::from)?;
            written.push("source");
        }
        let (mut r, n) = open(&src)?;
        let w = server.write(&file, &mut r, n, &guard, true).map_err(OpError::from)?;
        written.push("server");
        Ok(json!({"file": file, "bytes": w.bytes, "sha256": w.sha256, "written": written}))
    })
    .await
    .map_err(blocking_err)?
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn edits_and_locks() {
        let a: Map<String, Value> = serde_json::from_value(json!({"path": "gameSettings.playerHealthFactor", "value": 2})).unwrap();
        let e = edit_of(&a).unwrap();
        assert_eq!(e, json!({"gameSettings": {"playerHealthFactor": 2}}));
        assert_eq!(edit_paths(&e), vec!["gameSettings.playerHealthFactor".to_string()]);
        let a: Map<String, Value> = serde_json::from_value(json!({"path": "a.b.c", "value": 1})).unwrap();
        assert_eq!(edit_of(&a).unwrap_err().code, code::INVALID_ARGUMENT);
        let locked = vec!["name".to_string(), "gameSettings".to_string()];
        assert!(is_locked("name", &locked));
        assert!(is_locked("gameSettings.playerHealthFactor", &locked));
        assert!(!is_locked("slotCount", &locked));
        assert!(is_locked("gameSettings", &["gameSettings.x".to_string()]));
        // one group's lock covers that group only
        assert_eq!(lock_scope("userGroups.1.password"), "userGroups.1");
        assert_eq!(lock_scope("userGroups"), "userGroups");
        assert_eq!(lock_scope("gameSettings.x"), "gameSettings.x");
    }

    #[test]
    fn changes_down_to_keys_and_entries() {
        let old = json!({"name": "A", "gameSettings": {"x": 1, "y": 2}, "userGroups": [{"name": "Admin", "password": "a"}, {"name": "Friend", "password": "f"}], "bannedAccounts": []});
        assert!(changed_paths(&old, &old).is_empty());
        let mut new = old.clone();
        new["gameSettings"]["y"] = json!(3);
        new["userGroups"][0]["password"] = json!("b");
        new["bannedAccounts"] = json!(["765"]);
        let mut c = changed_paths(&old, &new);
        c.sort();
        assert_eq!(c, vec!["bannedAccounts.0", "gameSettings.y", "userGroups.0.password"]);
        // a group dropped from the front moves the others: every moved entry changes
        let dropped = json!({"name": "A", "gameSettings": {"x": 1, "y": 2}, "userGroups": [{"name": "Friend", "password": "f"}], "bannedAccounts": []});
        assert_eq!(changed_paths(&old, &dropped), vec!["userGroups.0.name", "userGroups.0.password", "userGroups.1"]);
        // missing and null are the same
        assert!(changed_paths(&json!({"a": null}), &json!({})).is_empty());
    }

    #[test]
    fn a_groups_lock_refuses_only_that_group() {
        let cur = json!({"userGroups": [{"name": "Admin", "password": "a"}, {"name": "Friend", "password": "f"}]});
        let locked = vec!["userGroups.1.password".to_string(), "name".to_string()];
        // another group's edit passes
        assert!(refuse_locked(&["userGroups.0.password".into()], &locked, &cur).is_ok());
        // an edit of the locked group (its password, its other keys, its place) is refused, naming the entry
        for p in ["userGroups.1.password", "userGroups.1.canKickBan", "userGroups.1"] {
            let e = refuse_locked(&[p.into()], &locked, &cur).unwrap_err();
            assert_eq!(e.code, code::REFUSED);
            assert!(e.message.contains("userGroups.1") && e.message.contains("Friend"), "{}", e.message);
            assert_eq!((e.detail.as_ref().unwrap()["entry"].as_str(), e.detail.as_ref().unwrap()["locked"].as_str()), (Some("userGroups.1"), Some("userGroups.1.password")));
        }
        // a whole userGroups lock (USER_GROUPS) covers every group; other locks their own key
        assert!(refuse_locked(&["userGroups.0.name".into()], &["userGroups".into()], &cur).is_err());
        assert!(refuse_locked(&["name".into()], &locked, &cur).is_err());
        assert!(refuse_locked(&["slotCount".into()], &locked, &cur).is_ok());
    }

    #[test]
    fn where_settings_may_be_written() {
        // env: never, running or not
        for running in [false, true] {
            let e = settings_gate("env", false, running).unwrap_err();
            assert_eq!((e.code.as_str(), e.detail.unwrap()["mode"].as_str()), (code::REFUSED, Some("env")));
        }
        // merge: also while the game runs (the server's file is the one)
        assert!(settings_gate("merge", false, true).unwrap());
        // file with a source: the source while it runs; kilnctl (file, no source): only while stopped
        assert!(!settings_gate("file", true, true).unwrap());
        assert!(!settings_gate("file", false, false).unwrap());
        assert_eq!(settings_gate("file", false, true).unwrap_err().code, code::REFUSED);
    }

    #[test]
    fn the_query_port_is_an_owners() {
        let cur = json!({"queryPort": 15637});
        let changed = vec!["queryPort".to_string(), "slotCount".to_string()];
        assert_eq!(check_changes(Role::Operator, &changed, &[], &cur).unwrap_err().code, code::FORBIDDEN);
        assert!(check_changes(Role::Owner, &changed, &[], &cur).is_ok());
        assert!(check_changes(Role::Operator, &["slotCount".to_string()], &[], &cur).is_ok());
        // kilnctl locks it: the instance file owns it, so not even the owner
        let e = check_changes(Role::Owner, &changed, &["queryPort".to_string()], &cur).unwrap_err();
        assert_eq!(e.code, code::REFUSED);
    }

    #[test]
    fn viewers_never_see_group_passwords() {
        let v = json!({"userGroups": [{"name": "Admin", "password": "throwaway-1"}, {"name": "Guest", "password": ""}]});
        let r = redact_for(Role::Viewer, v.clone());
        assert_eq!(r["userGroups"][0]["password"], "<secret>");
        assert_eq!(r["userGroups"][1]["password"], "");
        assert_eq!(redact_for(Role::Operator, v.clone()), v);
    }
}
