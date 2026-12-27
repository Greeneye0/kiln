//! Mods in the server folder through kiln-manage's local server code (control-port.md sections 8 and 9): the `server`
//! units of a Docker server and every unit of a kilnctl host. These are the launcher's own Mods page calls:
//! - removals go into the server-mods backups ([`crate::server::manage::remove`]), and `host.mods_put_back` is its undo;
//! - switches and adds keep the page's asks ([`Consent`]: copies put there by hand, mods that change skill costs or
//!   characters): without the caller's yes they answer `refused` with `detail.consent`.

use super::super::{OpError, OpResult};
use crate::control::proto::code;
use crate::paths::DataDirs;
use crate::server::{ServerMod, instance::ServerInstance, manage};
use crate::task::NoProgress;
use crate::{Error, ErrorCode};
use serde_json::{Map, Value, json};
use std::path::Path;

/// What the caller said yes to (the launcher's asks): `byHand`, `skillCosts`, `changesCharacters`.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Consent {
    pub by_hand: bool,
    pub skill_costs: bool,
    pub changes_characters: bool,
}

impl Consent {
    pub fn from_args(args: &Map<String, Value>) -> std::result::Result<Consent, OpError> {
        let b = |k: &str| match args.get(k) {
            None | Some(Value::Null) => Ok(false),
            Some(Value::Bool(v)) => Ok(*v),
            Some(_) => Err(OpError::new(code::INVALID_ARGUMENT, format!("{k} is true or false"))),
        };
        Ok(Consent { by_hand: b("byHand")?, skill_costs: b("skillCosts")?, changes_characters: b("changesCharacters")? })
    }
}

/// kiln-manage's error as an op error. A `consent_required` keeps its detail (ids, names and what the mod does; no
/// paths) under `detail.consent`, so a client can ask and call again with the yes.
pub fn op_err(e: Error) -> OpError {
    if e.code == ErrorCode::ConsentRequired {
        let mut oe = OpError::new(code::REFUSED, e.message);
        if let Some(d) = e.detail {
            oe = oe.with_detail(json!({"consent": d}));
        }
        return oe;
    }
    OpError::from(e)
}

/// A unit of `host.mods` from kiln-manage's list: its `path` in the server folder (`kiln/mods/night-owl`), else its
/// folder.
pub fn unit_of(m: &ServerMod) -> String {
    m.path.clone().unwrap_or_else(|| format!("kiln/mods/{}", m.folder))
}

/// A `host.mods` entry; `origin`, `changeable` and `why` come from the backend.
pub fn entry(server: &Path, m: &ServerMod, origin: &str, changeable: bool, why: Option<&str>) -> Value {
    let unit = unit_of(m);
    let p = server.join(&unit);
    let (bytes, sha256) = match std::fs::symlink_metadata(&p) {
        Ok(md) if md.is_file() => match crate::hash::sha256_file(&p) {
            Ok((h, n)) => (Some(n), Some(h)),
            Err(_) => (Some(md.len()), None),
        },
        Ok(md) if md.is_dir() => (Some(crate::control::jail::folder_bytes(&p)), None),
        _ => (None, None),
    };
    let mut e = json!({
        "unit": unit, "id": m.id, "name": m.name.clone().unwrap_or_else(|| m.id.clone()), "version": m.version,
        "kind": m.kind.map(|k| k.as_str()).unwrap_or("kiln"), "enabled": m.enabled,
        "origin": origin, "changeable": changeable, "sha256": sha256, "bytes": bytes,
    });
    if let Some(w) = why {
        e["why"] = json!(w);
    }
    e
}

/// The server's mods (blocking).
pub fn list(instance: &ServerInstance) -> std::result::Result<Vec<ServerMod>, OpError> {
    crate::server::control::mods(instance).map_err(op_err)
}

/// The mod a unit names (its path, or its folder).
pub fn find(instance: &ServerInstance, unit: &str) -> std::result::Result<ServerMod, OpError> {
    let all = list(instance)?;
    let mut hits = all.into_iter().filter(|m| unit_of(m) == unit || m.folder == unit);
    let m = hits.next().ok_or_else(|| OpError::new(code::NOT_FOUND, format!("no mod {unit:?} on this server")))?;
    if hits.next().is_some() {
        return Err(OpError::new(code::CONFLICT, format!("{unit:?} names more than one mod; use its unit")));
    }
    Ok(m)
}

/// Removes a unit into the server-mods backups (blocking).
pub fn remove(dirs: &DataDirs, instance: &ServerInstance, unit: &str, c: Consent) -> OpResult {
    let m = find(instance, unit)?;
    let target = manage::ModTarget { kind: m.kind, folder: m.folder.clone() };
    let opts = manage::RemoveOptions { by_hand: c.by_hand, skill_costs: c.skill_costs };
    let r = manage::remove(dirs, instance, &[target], opts, &mut NoProgress).map_err(op_err)?;
    let removed: Vec<Value> = r.removed.iter().map(|m| json!({"unit": m.path, "id": m.id, "name": m.name, "version": m.version})).collect();
    Ok(json!({
        "removed": removed, "backup": r.backup, "unloaded": r.unloaded,
        "nextStart": r.next_start.iter().map(|s| json!({"unit": s.unit, "id": s.id, "name": s.name})).collect::<Vec<_>>(),
        "notes": r.notes,
    }))
}

/// Switches a unit on or off with the Mods page's asks (blocking).
pub fn set_enabled(instance: &ServerInstance, unit: &str, on: bool, c: Consent) -> OpResult {
    let m = find(instance, unit)?;
    let opts = manage::SwitchOptions { skill_costs: c.skill_costs, changes_characters: c.changes_characters };
    manage::switch(instance, &m.folder, on, opts).map_err(op_err)?;
    Ok(json!({"unit": unit, "enabled": on, "nextStart": true}))
}

/// The server-mods backups that can be put back, newest first: `{name, at, what, mods: [{unit, id, name, version}],
/// from: "server"}` (blocking).
pub fn removed_list(dirs: &DataDirs, instance: &ServerInstance) -> std::result::Result<Vec<Value>, OpError> {
    let mut out: Vec<Value> = manage::backups(dirs, &instance.id)
        .map_err(op_err)?
        .into_iter()
        .map(|b| {
            let mods: Vec<Value> = b.mods.iter().map(|m| json!({"unit": m.path, "id": m.id, "name": m.name, "version": m.version})).collect();
            json!({"name": b.name, "at": b.created, "what": b.what, "mods": mods, "from": "server"})
        })
        .collect();
    out.sort_by(|a, b| b["at"].as_str().cmp(&a["at"].as_str()));
    Ok(out)
}

/// Puts a server-mods backup back (blocking).
pub fn put_back(dirs: &DataDirs, instance: &ServerInstance, name: &str) -> OpResult {
    super::check_name(name)?;
    let r = manage::undo(dirs, instance, name, &mut NoProgress).map_err(op_err)?;
    let restored: Vec<Value> = r.restored.iter().map(|m| json!({"unit": m.path, "id": m.id, "name": m.name, "version": m.version})).collect();
    Ok(json!({"restored": restored, "canceled": r.canceled, "loaded": r.loaded, "notes": r.notes}))
}

/// The upload (`path`, under the name its owner gave it) into the Library and onto the server: the launcher's add
/// (blocking). Refused items say why.
pub fn add_path(dirs: &DataDirs, si: &ServerInstance, path: &Path, c: Consent) -> OpResult {
    use crate::server::add::{self, AddAction, AddOptions, PackSkip};
    let plan = add::plan_paths(dirs, si, &[path.to_path_buf()], &mut NoProgress).map_err(op_err)?;
    let mut refused: Vec<Value> = plan.items.iter().filter(|i| i.action == AddAction::Refused).map(|i| json!({"name": i.name, "why": i.reason})).collect();
    for s in &plan.skipped {
        let name = s.path.rsplit(['/', '\\']).find(|n| !n.is_empty()).unwrap_or("upload");
        refused.push(json!({"name": name, "why": s.reason}));
    }
    for s in &plan.pack_skipped {
        let why = s.reason.as_deref().unwrap_or(match s.why {
            PackSkip::Client => "For players only",
            PackSkip::Off => "Switched off in this pack",
            PackSkip::Absent => "Not included in this pack file",
            PackSkip::Refused => "Cannot go on this server",
        });
        refused.push(json!({"name": format!("{} ({})", s.name, s.pack), "why": why}));
    }
    let refs: Vec<_> = plan.items.iter().filter(|i| !matches!(i.action, AddAction::Refused | AddAction::Same)).map(|i| i.entry.clone()).collect();
    if refs.is_empty() {
        if let Some(r) = refused.first() {
            let msg = format!("{} cannot go on this server: {}", r["name"].as_str().unwrap_or("it"), r["why"].as_str().unwrap_or("refused"));
            return Err(OpError::new(code::REFUSED, msg).with_detail(json!({"refused": refused})));
        }
        return Ok(json!({"added": [], "same": true, "notes": plan.notes}));
    }
    let opts = AddOptions { replace_by_hand: c.by_hand, changes_characters: c.changes_characters };
    let r = add::add_with(dirs, si, &refs, opts, &mut NoProgress).map_err(op_err)?;
    let added: Vec<Value> = r.items.iter().map(|i| json!({"name": i.name, "to": i.to, "action": i.action})).collect();
    Ok(json!({"added": added, "refused": refused, "live": r.live, "nextStart": !r.live, "backup": r.backup, "notes": plan.notes}))
}

/// Removes the `.add-<hex>` folders [`named_upload`] made that a previous run left behind (the daemon stopped in the
/// middle of an add). The plain files beside them are lane A's (`Uploads::open`).
pub fn sweep_named(uploads: &std::path::Path) {
    let Ok(rd) = std::fs::read_dir(uploads) else { return };
    for e in rd.flatten() {
        let name = e.file_name();
        if name.to_str().is_some_and(|n| n.starts_with(".add-")) && e.file_type().is_ok_and(|t| t.is_dir()) {
            let _ = std::fs::remove_dir_all(e.path());
        }
    }
}

/// An upload moved under the name its owner gave, in a private folder of its own: the folder (and the upload in it) is
/// deleted when this is dropped, on every way out of the add, a panic in it too.
#[derive(Debug)]
pub struct NamedUpload {
    dir: std::path::PathBuf,
    pub path: std::path::PathBuf,
}

impl Drop for NamedUpload {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

/// A private folder next to an upload (the same volume: the rename is free), and the upload moved into it under the
/// name its owner gave (blocking).
pub fn named_upload(upload: &super::super::files::UploadFile, name: &str) -> std::result::Result<NamedUpload, OpError> {
    super::check_name(name)?;
    let parent = upload.path.parent().ok_or_else(|| OpError::new(code::INTERNAL, "the upload has no folder"))?;
    let mut rnd = [0u8; 8];
    getrandom::fill(&mut rnd).map_err(|_| OpError::new(code::INTERNAL, "no randomness"))?;
    let dir = parent.join(format!(".add-{}", crate::hash::hex(&rnd)));
    std::fs::create_dir(&dir).map_err(|e| OpError::new(code::OP_FAILED, format!("preparing the add: {e}")))?;
    let named = NamedUpload { path: dir.join(name), dir };
    std::fs::rename(&upload.path, &named.path).map_err(|e| OpError::new(code::OP_FAILED, format!("the upload cannot be moved: {e}")))?;
    Ok(named)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn consent_and_errors() {
        let a: Map<String, Value> = serde_json::from_value(json!({"byHand": true, "skillCosts": false})).unwrap();
        assert_eq!(Consent::from_args(&a).unwrap(), Consent { by_hand: true, skill_costs: false, changes_characters: false });
        let a: Map<String, Value> = serde_json::from_value(json!({"byHand": "yes"})).unwrap();
        assert_eq!(Consent::from_args(&a).unwrap_err().code, code::INVALID_ARGUMENT);
        let e = Error { code: ErrorCode::ConsentRequired, message: "ask".into(), detail: Some(json!({"byHand": true})) };
        let oe = op_err(e);
        assert_eq!(oe.code, code::REFUSED);
        assert_eq!(oe.detail.unwrap()["consent"]["byHand"], true);
        // other errors drop their detail (it may hold host paths)
        let e = Error { code: ErrorCode::NotFound, message: "gone".into(), detail: Some(json!({"path": "/x"})) };
        assert_eq!(op_err(e).detail, None);
    }

    #[test]
    fn named_uploads_and_their_leftovers() {
        let dir = std::env::temp_dir().join(format!("km-ctl-named-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("u1");
        std::fs::write(&path, b"mod bytes").unwrap();
        let up = super::super::super::files::UploadFile { path: path.clone(), bytes: 9, sha256: String::new() };
        for bad in ["../x.pak", "a/b.pak", "..", ""] {
            assert_eq!(named_upload(&up, bad).unwrap_err().code, code::INVALID_ARGUMENT, "{bad:?}");
            assert!(super::super::check_name(bad).is_err(), "{bad:?}");
        }
        assert!(path.exists(), "a refused name leaves the upload where it was");
        let named = named_upload(&up, "Some Mod.pak").unwrap();
        assert_eq!(std::fs::read(&named.path).unwrap(), b"mod bytes");
        assert!(!path.exists());
        let folder = named.path.parent().unwrap().to_path_buf();
        // a run that stopped mid-add leaves the folder; the next start removes it and nothing else
        std::fs::write(dir.join("keep.txt"), b"x").unwrap();
        std::fs::create_dir(dir.join("not-ours")).unwrap();
        std::mem::forget(named);
        sweep_named(&dir);
        assert!(!folder.exists());
        assert!(dir.join("keep.txt").exists() && dir.join("not-ours").exists());
        // an add that panics still deletes its folder and the upload in it
        std::fs::write(&path, b"mod bytes").unwrap();
        let folder = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let named = named_upload(&up, "x.pak").unwrap();
            let f = named.path.parent().unwrap().to_path_buf();
            assert!(f.is_dir());
            std::panic::panic_any(f);
        }))
        .unwrap_err()
        .downcast::<std::path::PathBuf>()
        .unwrap();
        assert!(!folder.exists(), "the add's folder went with the panic");
        drop(up);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
