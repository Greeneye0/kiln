//! A mod's settings on a server, copied before its version changes: Kiln keeps the earlier version of a mod, never
//! the settings it had. `<data>/updates/servers/<id>.settings/<entry>/before/` is that copy. Going back is an entry of
//! its own, so the settings of that moment get a copy of their own first and neither set is lost. Only files of
//! `kiln/config` are read or written: a mod's own data, worlds and saves stay as they are.

use super::host::{files_in, inside, refused, MAX_CONFIG};
use super::{record, Host};
use crate::paths::DataDirs;
use crate::server::instance::ServerInstance;
use crate::util::io_at;
use crate::{ErrorCode, Result};
use std::path::PathBuf;

fn folder(dirs: &DataDirs, instance: &ServerInstance, entry: u64) -> Result<PathBuf> {
    Ok(record::path(dirs, instance, ".settings")?.join(entry.to_string()))
}

/// The files of `kiln/config` (by their path in it) that are one of `mods`' settings: `<id>.<ext>`,
/// `<id>-<anything>.<ext>`, the folder `<id>/`, an engine's `<kind>/<id>.<ext>`. The longest id that fits a name owns
/// it, among `others` too, so `lamp` never takes `lamp-post`'s. Schema snapshots are Kiln's to write.
pub(super) fn owned(files: Vec<String>, mods: &[String], others: &[String]) -> Vec<String> {
    let low = |s: &str| s.to_ascii_lowercase();
    let all: Vec<String> = mods.iter().chain(others).map(|s| low(s)).collect();
    let mine: Vec<String> = mods.iter().map(|s| low(s)).collect();
    files.into_iter().filter(|rel| {
        let mut parts = rel.split('/');
        let (first, second) = (parts.next().unwrap_or_default(), parts.next());
        if first.starts_with('.') {
            return false;
        }
        let stem = |name: &str| low(name.rsplit_once('.').map_or(name, |(stem, _)| stem));
        let name = match second {
            None => stem(first),
            Some(second) if ["shroudforge", "shroudtopia"].contains(&first) => stem(second),
            Some(_) => low(first),
        };
        all.iter().filter(|id| name == **id || name.strip_prefix(id.as_str()).is_some_and(|rest| rest.starts_with('-')))
            .max_by_key(|id| id.len())
            .is_some_and(|owner| mine.contains(owner))
    }).collect()
}

/// The ids besides `mods` that can own a settings file: `others` (the server's mods now), and the mods that are gone from
/// it but whose settings stay: the Library's, those this server's updates named, and those its schema snapshots name. A
/// removed `lamp-post` keeps `lamp-post.json` from `lamp`.
fn owners(dirs: &DataDirs, host: &dyn Host, files: &[String], others: &[String]) -> Vec<String> {
    let mut out: std::collections::BTreeSet<String> = others.iter().map(|s| s.to_ascii_lowercase()).collect();
    for kind in crate::manifest::ModKind::ALL {
        out.extend(crate::library::records(dirs, kind).into_iter().map(|(_, r)| r.id.to_ascii_lowercase()));
    }
    for entry in super::record::entries(dirs, host.instance()).unwrap_or_default() {
        out.extend(entry.mods.iter().map(|m| m.id.to_ascii_lowercase()));
    }
    for rel in files.iter().filter(|rel| rel.to_ascii_lowercase().starts_with(".schema/")) {
        let named = host.read_config(rel).ok().filter(|data| data.len() <= MAX_CONFIG)
            .and_then(|data| serde_json::from_str::<serde_json::Value>(&crate::manifest::decode_text(&data)).ok())
            .and_then(|v| v.get("mod")?.as_str().map(str::to_ascii_lowercase));
        out.extend(named.filter(|id| crate::manifest::is_mod_id(id)));
    }
    out.into_iter().collect()
}

/// Where the settings from before the update `entry` are.
pub(super) fn kept_in(dirs: &DataDirs, instance: &ServerInstance, entry: u64) -> Result<PathBuf> {
    Ok(folder(dirs, instance, entry)?.join("before"))
}

/// A settings file as it is now; None: there is none.
fn now(host: &dyn Host, rel: &str) -> Result<Option<Vec<u8>>> {
    match host.read_config(rel) {
        Ok(data) => Ok(Some(data)),
        Err(e) if e.code == ErrorCode::NotFound => Ok(None),
        Err(e) => Err(refused(e)),
    }
}

/// Copies the settings `mods` have now for the entry, before anything changes.
pub(super) fn keep(dirs: &DataDirs, host: &dyn Host, entry: u64, mods: &[String], others: &[String]) -> Result<()> {
    let to = kept_in(dirs, host.instance(), entry)?;
    std::fs::create_dir_all(&to).map_err(io_at(&to, "creating"))?;
    let files = host.config_files().map_err(refused)?;
    let others = owners(dirs, host, &files, others);
    for rel in owned(files, mods, &others) {
        // (one that went away since the list was read is none any more)
        let Some(data) = now(host, &rel)? else { continue };
        let file = inside(&to, &rel)?;
        if let Some(parent) = file.parent() {
            std::fs::create_dir_all(parent).map_err(io_at(parent, "creating"))?;
        }
        crate::util::write_atomic(&file, &data)?;
    }
    Ok(())
}

/// What has to be written, and what removed (None), for the settings from before the update `entry`. Nothing: they are
/// what the server has now, or no copy was made.
fn changes(dirs: &DataDirs, host: &dyn Host, entry: u64, mods: &[String], others: &[String]) -> Result<Vec<(String, Option<Vec<u8>>)>> {
    let from = kept_in(dirs, host.instance(), entry)?;
    if !from.is_dir() {
        return Ok(Vec::new());
    }
    let mut out = Vec::new();
    let before = files_in(&from)?;
    let files = host.config_files().map_err(refused)?;
    let others = owners(dirs, host, &files, others);
    // A longer mod id can have taken ownership since this copy was made.
    // Apply today's ownership rule to replacements as well as removals.
    let restore = owned(before.iter().map(|(rel, _)| rel.clone()).collect(), mods, &others);
    for (rel, file) in before.iter().filter(|(rel, _)| restore.contains(rel)) {
        let data = std::fs::read(file).map_err(io_at(file, "reading"))?;
        // (one that has grown too large to copy is left alone)
        if now(host, rel)?.is_none_or(|is| is != data && is.len() <= MAX_CONFIG) {
            out.push((rel.clone(), Some(data)));
        }
    }
    // a file the new version made
    out.extend(owned(files, mods, &others).into_iter()
        .filter(|rel| !before.iter().any(|(old, _)| old.eq_ignore_ascii_case(rel))).map(|rel| (rel, None)));
    Ok(out)
}

/// Whether the settings from before the update are other ones than the server's now.
pub(super) fn differs(dirs: &DataDirs, host: &dyn Host, entry: u64, mods: &[String], others: &[String]) -> Result<bool> {
    Ok(!changes(dirs, host, entry, mods, others)?.is_empty())
}

/// Puts the settings from before the update back on a stopped server, all or none.
pub(super) fn put_back(dirs: &DataDirs, host: &dyn Host, entry: u64, mods: &[String], others: &[String]) -> Result<()> {
    let mut done: Vec<(String, Option<Vec<u8>>)> = Vec::new();
    for (rel, data) in changes(dirs, host, entry, mods, others)? {
        let written = now(host, &rel).and_then(|is| {
            done.push((rel.clone(), is));
            host.write_config(&rel, data.as_deref())
        });
        if let Err(e) = written {
            for (rel, was) in &done {
                let _ = host.write_config(rel, was.as_deref());
            }
            return Err(refused(e));
        }
    }
    Ok(())
}

pub(super) fn forget(dirs: &DataDirs, instance: &ServerInstance, entry: u64) {
    if let Ok(dir) = folder(dirs, instance, entry) {
        let _ = std::fs::remove_dir_all(dir);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A mod's settings are its own names, and a longer id keeps its files.
    #[test]
    fn a_mod_takes_its_own_settings_and_no_longer_ids() {
        let files: Vec<String> = ["lamp.json", "lamp-server.json", "lamp-post.json", "Lamp/colors.json", ".schema/lamp.json",
            "shroudforge/lamp.json", "lamps.json", "other.json"].map(String::from).into();
        let got = owned(files, &["lamp".into()], &["lamp-post".into()]);
        assert_eq!(got, ["lamp.json", "lamp-server.json", "Lamp/colors.json", "shroudforge/lamp.json"]);
    }
}
