//! A mod's settings on a server, copied before its version changes: Kiln keeps the earlier version of a mod, never
//! the settings it had. `<data>/updates/servers/<id>.settings/<entry>/before/` is that copy; going back copies the
//! settings of that moment to `.../today/` first, so neither set is lost. Only files of `kiln/config` are read or
//! written: a mod's own data, worlds and saves stay as they are.

use super::host::{files_in, inside};
use super::{record, Host};
use crate::paths::DataDirs;
use crate::server::instance::ServerInstance;
use crate::util::io_at;
use crate::Result;
use std::path::PathBuf;

/// A settings file is small; a larger one is left alone.
const MAX_FILE: usize = 4 * 1024 * 1024;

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

fn read(host: &dyn Host, mods: &[String], others: &[String]) -> Result<Vec<(String, Vec<u8>)>> {
    let mut out = Vec::new();
    for rel in owned(host.config_files()?, mods, others) {
        let data = host.read_config(&rel)?;
        if data.len() <= MAX_FILE {
            out.push((rel, data));
        }
    }
    Ok(out)
}

/// Copies the settings `mods` have now into the entry's `set` ("before" or "today").
pub(super) fn keep(dirs: &DataDirs, host: &dyn Host, entry: u64, set: &str, mods: &[String], others: &[String]) -> Result<()> {
    let to = folder(dirs, host.instance(), entry)?.join(set);
    for (rel, data) in read(host, mods, others)? {
        let file = inside(&to, &rel)?;
        if let Some(parent) = file.parent() {
            std::fs::create_dir_all(parent).map_err(io_at(parent, "creating"))?;
        }
        crate::util::write_atomic(&file, &data)?;
    }
    Ok(())
}

/// Whether the copy made before the update says something else than the server's settings do now.
pub(super) fn differs(dirs: &DataDirs, host: &dyn Host, entry: u64) -> Result<bool> {
    let from = folder(dirs, host.instance(), entry)?.join("before");
    for (rel, file) in files_in(&from)? {
        let before = std::fs::read(&file).map_err(io_at(&file, "reading"))?;
        if host.read_config(&rel).map_or(true, |now| now != before) {
            return Ok(true);
        }
    }
    Ok(false)
}

/// Writes the settings from before the update back.
pub(super) fn put_back(dirs: &DataDirs, host: &dyn Host, entry: u64) -> Result<()> {
    let from = folder(dirs, host.instance(), entry)?.join("before");
    for (rel, file) in files_in(&from)? {
        let data = std::fs::read(&file).map_err(io_at(&file, "reading"))?;
        host.write_config(&rel, &data)?;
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
