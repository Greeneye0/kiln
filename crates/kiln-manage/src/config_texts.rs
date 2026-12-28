//! A mod's own words for its settings (kiln#505): the `config.*` texts of its `locales/<language>.json`, for the launcher's
//! offline config editor. They are given per language as the files have them, and the launcher picks the text of its own
//! language (launcher/src/shell/settingsWords.ts, in the order of Kiln.Ui's SettingsWords.cs). Read as Kiln.Api's ModLocale
//! reads them: the `.json` files right in `locales/` (of a folder or a `.kiln`), each named by a language tag, at most 64,
//! each at most 1 MiB; JSON with comments and trailing commas; nested objects as dotted keys; numbers and booleans as texts.
//! Only `config.*` keys, and a blank text is left out (it counts as missing). The keys: docs/kiln/config.md "Settings in the
//! player's language".

use crate::config::{self, SnapshotSource};
use crate::paths::DataDirs;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

/// More files are not read (Locale.cs MaxFiles).
pub const MAX_FILES: usize = 64;
/// A larger file is not read (Locale.cs MaxFileBytes).
pub const MAX_FILE_BYTES: u64 = 1 << 20;
/// A file whose keys, written out with their dots, take more than this is not read: a long key around many short ones is
/// repeated for each of them, so 1 MiB of nested objects could stand for gigabytes.
const MAX_KEY_BYTES: usize = 4 << 20;
/// Of one mod no more than this is kept (keys and texts); a language that would go over it is left out.
const MAX_MOD_BYTES: usize = 16 << 20;

/// The texts by language tag ("de", "pt-br"), each a map of `config.*` keys to texts.
pub type Texts = BTreeMap<String, BTreeMap<String, String>>;

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfigTexts {
    /// The mod the texts are of; None when the config has no snapshot, is Kiln's own or EMF's, or its mod is not found.
    #[serde(rename = "mod")]
    pub mod_id: Option<String>,
    /// The config's name within its mod, as a key writes it before `/` (`config.server/enabled.name`): "" for the mod's
    /// main config (SettingsWords.FileOf).
    pub file: String,
    pub languages: Texts,
}

/// The config's name within its mod: "pickup-server" of mod "pickup" is "server", "pickup" itself is "", another id stays
/// as it is (SettingsWords.FileOf).
pub fn file_part(config_id: &str, mod_id: &str) -> String {
    let lower = config_id.to_ascii_lowercase();
    let own = mod_id.to_ascii_lowercase();
    if lower == own {
        String::new()
    } else if lower.starts_with(&format!("{own}-")) {
        config_id[mod_id.len() + 1..].to_string()
    } else {
        config_id.to_string()
    }
}

/// The `config.*` texts of the mod at `root`, its folder or its `.kiln`. Nothing that cannot be read is an error: the
/// editor then shows the code's words. A mod's files are a stranger's: a link in the mod's folder is not followed, and a
/// file that is too large, broken or made to grow costs only its own texts.
pub fn of_mod(root: &Path) -> Texts {
    let mut out = Texts::new();
    let mut kept = 0;
    let mut add = |name: &str, bytes: &[u8]| {
        let Some(tag) = tag_of(name) else { return };
        if out.contains_key(&tag) {
            return;
        }
        if let Some(texts) = config_keys(bytes) {
            let size: usize = texts.iter().map(|(k, v)| k.len() + v.len()).sum();
            if kept + size <= MAX_MOD_BYTES {
                kept += size;
                out.insert(tag, texts);
            }
        }
    };
    if root.is_dir() {
        let mut files: Vec<(String, PathBuf)> = std::fs::read_dir(root.join("locales")).into_iter().flatten().flatten()
            .map(|e| (e.file_name().to_string_lossy().into_owned(), e.path()))
            .filter(|(n, p)| tag_of(n).is_some() && crate::engine_mods::refuse_symlink_path(root, p).is_ok() && p.is_file())
            .collect();
        files.sort();
        for (name, path) in files.into_iter().take(MAX_FILES) {
            if let Some(bytes) = read_small(&path) {
                add(&name, &bytes);
            }
        }
    } else {
        of_package(root, &mut add);
    }
    out
}

#[cfg(feature = "zip")]
fn of_package(path: &Path, add: &mut dyn FnMut(&str, &[u8])) {
    let Ok(mut reader) = crate::mod_package::Reader::open(path, &|| false) else { return };
    let names: Vec<String> = reader.files().keys()
        .filter(|n| n.strip_prefix("locales/").is_some_and(|rest| tag_of(rest).is_some()))
        .take(MAX_FILES).cloned().collect();
    for name in names {
        if let Ok(bytes) = reader.read(&name, MAX_FILE_BYTES) {
            add(&name["locales/".len()..], &bytes);
        }
    }
}

#[cfg(not(feature = "zip"))]
fn of_package(_: &Path, _: &mut dyn FnMut(&str, &[u8])) {}

/// The file's bytes when it is at most [`MAX_FILE_BYTES`].
fn read_small(path: &Path) -> Option<Vec<u8>> {
    use std::io::Read;
    let mut bytes = Vec::new();
    std::fs::File::open(path).ok()?.take(MAX_FILE_BYTES + 1).read_to_end(&mut bytes).ok()?;
    (bytes.len() as u64 <= MAX_FILE_BYTES).then_some(bytes)
}

/// The language a file right in `locales/` is for ("pt_BR.json": "pt-br"); None when it is not a locale file.
fn tag_of(name: &str) -> Option<String> {
    let (stem, _) = name.rsplit_once('.').filter(|(_, x)| x.eq_ignore_ascii_case("json"))?;
    let tag = stem.trim().to_lowercase().replace('_', "-");
    is_tag(&tag).then_some(tag)
}

/// A language tag as Locale.cs takes one: `^[a-z]{2,3}(-[a-z0-9]{2,8})*$`.
fn is_tag(tag: &str) -> bool {
    let mut parts = tag.split('-');
    let first = parts.next().unwrap_or("");
    (2..=3).contains(&first.len()) && first.bytes().all(|b| b.is_ascii_lowercase())
        && parts.all(|p| (2..=8).contains(&p.len()) && p.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit()))
}

/// A locale file's `config.*` texts; None when it is not one `{ ... }` object of JSON. In the file's order, as Locale.cs
/// reads it: of a key written twice (also once nested and once dotted) the later one counts. Decoded as .NET reads a text
/// file: a byte that is not UTF-8 costs that letter, not the file. None too when its keys pass [`MAX_KEY_BYTES`].
fn config_keys(bytes: &[u8]) -> Option<BTreeMap<String, String>> {
    use crate::jsonc::{JValue, Member};
    let node = crate::jsonc::parse_tree(&crate::manifest::decode_text(bytes)).ok()?;
    let JValue::Object(root) = node.value else { return None };
    fn flatten(members: Vec<Member>, prefix: &str, into: &mut BTreeMap<String, String>, left: &mut usize) -> Option<()> {
        for m in members {
            *left = left.checked_sub(prefix.len() + 1 + m.key.len())?;
            let key = if prefix.is_empty() { m.key } else { format!("{prefix}.{}", m.key) };
            let text = match m.value.value {
                JValue::Object(inner) => {
                    flatten(inner, &key, into, left)?;
                    continue;
                }
                JValue::String(s) | JValue::Number(s) => s,
                JValue::Bool(b) => if b { "True" } else { "False" }.to_string(),  // as JsonElement.ToString()
                JValue::Null | JValue::Array(_) => continue,
            };
            if key.starts_with("config.") && !text.trim().is_empty() {
                into.insert(key, text);
            } else {
                into.remove(&key);  // a later blank one hides an earlier text, as the later key wins in Kiln
            }
        }
        Some(())
    }
    let mut out = BTreeMap::new();
    flatten(root, "", &mut out, &mut { MAX_KEY_BYTES })?;
    Some(out)
}

/// The mod `id` in a game's or a server's `kiln/mods`: its folder (whatever the folder is called), else its package; a
/// folder wins over a package of the same id, as in Kiln.Host. Ids are compared without case. The package called after the
/// id is opened first: the Configs window asks this for every config, and each package it has to open costs a read.
pub fn in_mods_dir(mods: &Path, id: &str) -> Option<PathBuf> {
    let mut entries: Vec<PathBuf> = std::fs::read_dir(mods).ok()?.flatten().map(|e| e.path()).collect();
    entries.sort();
    let is = |p: &Path| crate::mod_package::id_of(p).is_some_and(|x| x.eq_ignore_ascii_case(id));
    if let Some(folder) = entries.iter().find(|p| p.is_dir() && is(p)) {
        return Some(folder.clone());
    }
    entries.retain(|p| p.is_file() && crate::mod_package::is_package(p));
    entries.sort_by_key(|p| !p.file_stem().is_some_and(|s| s.eq_ignore_ascii_case(id)));  // stable: the rest by name
    entries.into_iter().find(|p| is(p))
}

/// The mod `id` as the profile lists it, switched on or off: that version's folder in the Library, or the package it holds.
pub fn in_profile(dirs: &DataDirs, profile_id: &str, id: &str) -> Option<PathBuf> {
    let profile = crate::profile::get(dirs, profile_id).ok()?;
    let m = profile.mods.kiln.iter().find(|m| m.id.eq_ignore_ascii_case(id))?;
    let r = crate::library::LibraryRef { kind: crate::manifest::ModKind::Kiln, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    let dir = crate::library::path_of(dirs, &r).ok()?;
    // a version folder holds its mod's files, or the package its import record names (gameart's library_root)
    let package = crate::library::record(dirs, &r).ok().as_ref().and_then(crate::mod_package::payload).map(|name| dir.join(name));
    Some(package.filter(|p| p.is_file()).unwrap_or(dir))
}

/// The texts for the config `file` of `config_dir`, whose mod `find` locates by its id (one of the functions above).
/// Empty without a snapshot, for Kiln's own configs and EMF's, and when the mod is not found.
pub fn read(config_dir: &Path, file: &str, find: impl FnOnce(&str) -> Option<PathBuf>) -> ConfigTexts {
    // a file name that leaves the folder has no snapshot here either (read_snapshot refuses it)
    let Some(snap) = config::read_snapshot(config_dir, file).ok().flatten() else { return ConfigTexts::default() };
    if snap.source != SnapshotSource::Kiln || snap.mod_id.trim().is_empty() || snap.mod_id.eq_ignore_ascii_case("kiln") {
        return ConfigTexts::default();
    }
    let file = file_part(&snap.id, &snap.mod_id);
    match find(&snap.mod_id) {
        Some(root) => ConfigTexts { languages: of_mod(&root), mod_id: Some(snap.mod_id), file },
        None => ConfigTexts { mod_id: None, file, languages: Texts::new() },
    }
}

#[cfg(test)]
#[path = "config_texts_tests.rs"]
mod tests;
