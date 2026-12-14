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

/// `host.settings_set`: the edit validated with the settings editor's rules ([`crate::server::settings::apply_edit`]:
/// only the values that change are spliced in; `saveDirectory`, `logDirectory` and `ip` are not editable keys). Refused
/// on a locked path, and while the game runs except where the host's own source is written (Docker's `file` mode):
/// the game rewrites its file while it runs.
pub async fn settings_set<B: Backend>(b: &B, ctx: &OpCtx, args: &Map<String, Value>, running: bool) -> OpResult {
    let edit = edit_of(args)?;
    let (mode, locked) = b.settings_locks().await?;
    let paths = edit_paths(&edit);
    if paths.is_empty() {
        return Err(OpError::new(code::INVALID_ARGUMENT, "nothing to change"));
    }
    if let Some(p) = paths.iter().find(|p| is_locked(p, &locked)) {
        return Err(OpError::new(code::REFUSED, format!("{p} is set by the host's environment at every start")).with_detail(json!({"locked": p})));
    }
    let sources = b.settings_sources(&mode);
    if running && sources.is_empty() {
        return Err(OpError::new(code::REFUSED, "the server is running and rewrites this file: stop it first"));
    }
    let guard = ctx.disk_guard();
    let server = server_jail(b)?;
    let source_jails = sources
        .iter()
        .map(|d| Jail::open(d).map(|j| j.named("config")).map_err(|_| OpError::new(code::REFUSED, "the host's settings folder cannot be written").with_detail(json!({"why": "host-folder-read-only"}))))
        .collect::<std::result::Result<Vec<_>, _>>()?;
    tokio::task::spawn_blocking(move || -> OpResult {
        let mut written = Vec::new();
        // the host's source first (it wins at the next start), then the server's copy unless the game runs
        let mut targets: Vec<(&Jail, &str)> = source_jails.iter().map(|j| (j, "source")).collect();
        if !running {
            targets.push((&server, "server"));
        }
        for (j, what) in targets {
            let text = match read_settings_text(j) {
                Ok(t) => t,
                // a source folder without the file yet: start from the server's
                Err(e) if what == "source" && e.code == code::NOT_FOUND => read_settings_text(&server)?,
                Err(e) => return Err(e),
            };
            let out = crate::server::settings::apply_edit(&text, &edit).map_err(OpError::from)?;
            if out != text {
                j.write(crate::server::game::CONFIG, &mut out.as_bytes(), out.len() as u64, &guard, false).map_err(OpError::from)?;
                written.push(what);
            }
        }
        Ok(json!({"changed": paths, "written": written, "nextStart": running}))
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
