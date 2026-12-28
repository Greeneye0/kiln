//! Tauri commands: config. Names and arguments: docs/kiln/launcher/contracts.md section 9.
//! Offline configs on kiln_manage::config (value-token edits, comments kept). Plus `config_kiln_*`:
//! Kiln's own `<game>/kiln/kiln.json`, edited the same way against a built-in schema snapshot.

use crate::state::{blocking, dirs};
use kiln_manage::config::{self, ConfigDocument, ConfigFileInfo, ConfigTarget, NativeUserState, SchemaSnapshot};
use kiln_manage::mod_settings::SettingsRemoval;
use kiln_manage::server::instance::{InstanceKind, ServerInstance, ServerRunner};
use kiln_manage::{Error, ErrorCode};
use std::path::PathBuf;

/// The folder a target names: a profile's `config/`, a game's `kiln/config`, a server's `kiln/config`.
/// A profile is named by its id, never by a path: `..`, a separator or an absolute path would leave `profiles/` (every
/// config command, and "Open config folder", resolves its folder here), so only a profile id is looked up.
pub fn config_dir(target: &ConfigTarget) -> Result<PathBuf, Error> {
    match target {
        ConfigTarget::Profile(id) => {
            let d = dirs()?;
            if !kiln_manage::profile::is_profile_id(id) || !d.profile(id).join("meta.json").is_file() {
                return Err(Error::not_found(format!("No profile '{id}'.")));
            }
            Ok(d.profile(id).join("config"))
        }
        ConfigTarget::Game(id) => Ok(crate::state::game(id)?.path.join(kiln_manage::paths::game::CONFIG)),
        ConfigTarget::Server(id) => server_config_dir(&kiln_manage::server::instance::get(id)?),
    }
}

/// A server's `kiln/config` on this PC. A server on another machine (over SSH, rented, behind a control port) has none
/// here, also when its record names a folder (that folder is the other machine's): its configs are its admin pages'.
fn server_config_dir(s: &ServerInstance) -> Result<PathBuf, Error> {
    let elsewhere = s.kind == InstanceKind::Remote || matches!(s.runner, ServerRunner::Remote | ServerRunner::Rented | ServerRunner::Control);
    match &s.dir {
        Some(dir) if !elsewhere => Ok(dir.join(kiln_manage::paths::game::CONFIG)),
        _ => Err(Error::new(ErrorCode::Unsupported, "Remote servers edit configs through the admin pages.")),
    }
}

/// A profile's list marks the files of mods that are not installed anywhere (`orphaned`: kiln_manage::config_orphans);
/// a server's and a game's list says nothing of that (it is false there).
#[tauri::command]
pub async fn config_list(target: ConfigTarget) -> Result<Vec<ConfigFileInfo>, Error> {
    blocking(move || {
        let dir = config_dir(&target)?;
        if !dir.is_dir() {
            return Ok(vec![]);
        }
        match &target {
            ConfigTarget::Profile(id) => kiln_manage::config_orphans::list_profile(&dirs()?, id),
            _ => config::list(&dir),
        }
    })
    .await
}

/// The Configs window's "Open config folder": the folder `config_list` lists, shown in the file manager as `app_open_path`
/// shows one (one that is not there yet: its nearest folder). The window says whose, never a path.
#[tauri::command]
pub async fn config_open_folder(target: ConfigTarget) -> Result<(), Error> {
    blocking(move || {
        let dir = config_dir(&target)?;
        crate::reveal::open(None, &dir.to_string_lossy(), crate::reveal::Ask::Show).map(|_| ())
    })
    .await
}

/// The Configs window's "Clear settings" (and "Clear all"): the files `config_list` marked `orphaned` go into
/// `<data>/backups/mod-settings/config-<profile>-<time>/` with their schema snapshots (kiln_manage::mod_settings::clear_orphans).
/// A profile's folder only. Refused whole (conflict) for a file whose mod is installed now, in the profile on or off, in the
/// Library or in a game folder, or whose mod is not known; `game_running` while a game runs.
#[tauri::command]
pub async fn config_clear_orphans(target: ConfigTarget, files: Vec<String>) -> Result<SettingsRemoval, Error> {
    blocking(move || {
        let ConfigTarget::Profile(id) = &target else {
            return Err(Error::new(ErrorCode::Unsupported, "Only a profile's configs can be cleared here."));
        };
        let r = kiln_manage::mod_settings::clear_orphans(&dirs()?, id, &files)?;
        if !r.removed.is_empty() {
            log_setting(&clear_line(&target, &files, r.backup.as_deref()));
        }
        for n in &r.notes {
            log_setting(n);
        }
        Ok(r)
    })
    .await
}

#[tauri::command]
pub async fn config_read(target: ConfigTarget, file: String) -> Result<ConfigDocument, Error> {
    blocking(move || config::read(&config_dir(&target)?, &file)).await
}

/// A mod's own words for one config's settings (kiln#505): its `config.*` texts per language, which the editor picks from in
/// the launcher's language (launcher/src/shell/settingsWords.ts). The mod is the version the profile lists (on or off), or
/// the one in the game's or the server's `kiln/mods` (a folder or a `.kiln`). Kept out of `config_read`'s answer, which
/// `config_set`, `config_write` and `config_reset` give again. No snapshot, no mod or no texts: empty, not an error.
#[tauri::command]
pub async fn config_texts(target: ConfigTarget, file: String) -> Result<kiln_manage::config_texts::ConfigTexts, Error> {
    blocking(move || {
        let dir = config_dir(&target)?;
        Ok(kiln_manage::config_texts::read(&dir, &file, |id| match &target {
            ConfigTarget::Profile(p) => kiln_manage::config_texts::in_profile(&dirs().ok()?, p, id),
            ConfigTarget::Game(_) | ConfigTarget::Server(_) => {
                // the folder whose `kiln/config` config_dir found (on this PC): its `kiln/mods`
                let root = dir.parent()?.parent()?;
                kiln_manage::config_texts::in_mods_dir(&root.join(kiln_manage::paths::game::DROPIN_KILN), id)
            }
        }))
    })
    .await
}

#[tauri::command]
pub async fn config_set(target: ConfigTarget, file: String, path: String, value: serde_json::Value) -> Result<ConfigDocument, Error> {
    blocking(move || {
        let doc = config::set(&config_dir(&target)?, &file, &path, &value)?;
        log_setting(&config_line(&target, &file, Some(&path), "changed"));
        Ok(doc)
    })
    .await
}

#[tauri::command]
pub async fn config_write(target: ConfigTarget, file: String, text: String) -> Result<ConfigDocument, Error> {
    blocking(move || {
        let doc = config::write(&config_dir(&target)?, &file, &text)?;
        log_setting(&config_line(&target, &file, None, "written as a whole (the file editor)"));
        Ok(doc)
    })
    .await
}

#[tauri::command]
pub async fn config_reset(target: ConfigTarget, file: String, path: Option<String>) -> Result<ConfigDocument, Error> {
    blocking(move || {
        let doc = config::reset(&config_dir(&target)?, &file, path.as_deref())?;
        log_setting(&config_line(&target, &file, path.as_deref(), "back to its default"));
        Ok(doc)
    })
    .await
}

/// "Use my settings" (the server's locked-settings page): one config's values file and its schema snapshot go from one
/// config folder to another (a profile's to a server's), each written atomically ([`config::copy`]). `conflict` when the
/// destination already has the values file and `overwrite` is not set; `not_found` when the source has neither the file
/// nor its snapshot; `invalid_argument` for anything but a profile's config to a server ([`check_copy`]). Answers with the
/// copy as `config_read` gives it.
#[tauri::command]
pub async fn config_copy(from: ConfigTarget, to: ConfigTarget, file: String, overwrite: bool) -> Result<ConfigDocument, Error> {
    blocking(move || {
        check_copy(&from, &to, &file)?;
        let doc = config::copy(&config_dir(&from)?, &config_dir(&to)?, &file, overwrite)?;
        log_setting(&copy_line(&from, &to, &file));
        Ok(doc)
    })
    .await
}

#[tauri::command]
pub async fn config_native_state(target: ConfigTarget) -> Result<NativeUserState, Error> {
    blocking(move || config::read_native_state(&config_dir(&target)?)).await
}

#[tauri::command]
pub async fn config_native_set(target: ConfigTarget, mod_id: String, enabled: Option<bool>) -> Result<NativeUserState, Error> {
    blocking(move || {
        let dir = config_dir(&target)?;
        let id = mod_id;
        let st = config::set_native_switch(&dirs()?, &dir, &id, enabled)?;
        log_setting(&format!("{}: native mod {} {}", target_name(&target), one_line(&id), match enabled {
            Some(true) => "switched on",
            Some(false) => "switched off",
            None => "back to the profile's switch",
        }));
        Ok(st)
    })
    .await
}

// ---------------------------------------------------------------- launcher.log lines for changed settings
//
// A player's report of 13 Nov 2026: "Use my installed ShroudForge" (kiln.json shroudforge.useInstalled) was off in one
// report and on in the next, and nothing in either said when it was switched or that the launcher did it. A changed
// setting now leaves a line. kiln.json's values are switches, numbers and fixed words (the schema snapshot has no free
// text), so its line carries the value; a mod's config file may hold a password or a token: its line names the key only.

fn log_setting(line: &str) {
    crate::commands::app::launcher_log("settings", line);
}

/// A name as one piece of a log line: a key of a config file without a schema, a file name and a mod's id are what
/// the caller sent, and a line break in one would start a line of its own in the log (review of 6a78171d). Control
/// characters become spaces, and a long name is cut.
fn one_line(s: &str) -> String {
    let mut out: String = s.chars().take(120).map(|c| if c.is_control() { ' ' } else { c }).collect();
    if s.chars().count() > 120 {
        out.push_str("...");
    }
    out
}

fn target_name(target: &ConfigTarget) -> String {
    match target {
        ConfigTarget::Profile(id) => format!("profile {}", one_line(id)),
        ConfigTarget::Game(id) => format!("game {}", one_line(id)),
        ConfigTarget::Server(id) => format!("server {}", one_line(id)),
    }
}

/// `profile test: mods/sky.json: weather.hold changed` (never the value).
pub fn config_line(target: &ConfigTarget, file: &str, key: Option<&str>, what: &str) -> String {
    match key {
        Some(k) => format!("{}: {}: {} {what}", target_name(target), one_line(file), one_line(k)),
        None => format!("{}: {}: every setting {what}", target_name(target), one_line(file)),
    }
}

/// What `config_copy` takes: a profile's config to a server's on this PC (the only copy "Use my settings" makes), and one
/// Kiln config file of the folder itself (`<id>.json`, no sub-folder): a window can never point it at a game folder, the
/// launcher's own files or a file that is no config.
pub fn check_copy(from: &ConfigTarget, to: &ConfigTarget, file: &str) -> Result<(), Error> {
    if !matches!(from, ConfigTarget::Profile(_)) || !matches!(to, ConfigTarget::Server(_)) {
        return Err(Error::invalid("A config is copied from a profile to a server only."));
    }
    let stem = file.strip_suffix(".json").unwrap_or("");
    let ok = !stem.is_empty() && stem.len() <= 64 && !stem.starts_with('.')
        && stem.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || matches!(b, b'_' | b'.' | b'-'));
    if !ok {
        return Err(Error::invalid(format!("'{}' is not a Kiln config file of the config folder.", one_line(file))));
    }
    Ok(())
}

/// `server lab: auto-loot-client.json: every setting copied from profile main` (never a value).
pub fn copy_line(from: &ConfigTarget, to: &ConfigTarget, file: &str) -> String {
    config_line(to, file, None, &format!("copied from {}", target_name(from)))
}

/// `profile work: cleared the settings of mods that are not installed: a.json, emf/b.ini (a copy is in <folder>)`: the
/// Configs window's Clear (never a value; the names go through [`one_line`]).
pub fn clear_line(target: &ConfigTarget, files: &[String], backup: Option<&str>) -> String {
    let names: Vec<String> = files.iter().map(|f| one_line(f)).collect();
    let copy = match backup {
        Some(b) => format!("a copy is in {}", one_line(b)),
        None => "there was nothing to copy".to_string(),
    };
    format!("{}: cleared the settings of mods that are not installed: {} ({copy})", target_name(target), names.join(", "))
}

/// `kiln.json of steam-client: shroudforge.useInstalled = true`. Called after the value passed the schema.
pub fn kiln_setting_line(game_id: &str, key: &str, value: Option<&serde_json::Value>) -> String {
    let v = match value {
        None => "back to its default".to_string(),
        Some(serde_json::Value::Bool(b)) => format!("= {b}"),
        Some(serde_json::Value::Number(n)) => format!("= {n}"),
        Some(serde_json::Value::String(s)) if s.len() <= 32 && s.chars().all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_') => format!("= {s}"),
        Some(_) => "changed".to_string(),
    };
    format!("kiln.json of {}: {} {v}", one_line(game_id), one_line(key))
}

// ---------------------------------------------------------------- kiln.json

const KILN_SNAPSHOT: &str = include_str!("../../../src/data/kiln-json.snapshot.json");

pub fn kiln_snapshot() -> SchemaSnapshot {
    serde_json::from_str(KILN_SNAPSHOT).expect("built-in kiln.json snapshot")
}

fn kiln_json_path(game_id: &str) -> Result<(PathBuf, &'static str), Error> {
    let g = crate::state::game(game_id)?;
    if !g.path.join(kiln_manage::paths::game::KILN).is_dir() {
        return Err(Error::not_found("Kiln is not installed in this game."));
    }
    let side = match g.kind {
        kiln_manage::game::GameKind::Client => "client",
        kiln_manage::game::GameKind::Server => "server",
    };
    Ok((g.path.join(kiln_manage::paths::game::KILN).join("kiln.json"), side))
}

fn kiln_doc(path: &std::path::Path, side: &str) -> Result<ConfigDocument, Error> {
    let text = match std::fs::read_to_string(path) {
        Ok(t) => t,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => String::new(),
        Err(e) => return Err(Error::from(e).with_detail(path.display().to_string())),
    };
    let mut values = if text.trim().is_empty() { serde_json::json!({}) } else {
        kiln_manage::jsonc::parse(text.trim_start_matches('\u{feff}'))?
    };
    if values.is_object() {
        values["policy"] = serde_json::json!(config::build_policy(&text, side));
    }
    let schema = kiln_snapshot();
    let errors = config::validate(&schema, &values);
    Ok(ConfigDocument { file: "kiln.json".into(), text, values, schema: Some(schema), errors })
}

pub fn kiln_set(path: &std::path::Path, side: &str, key: &str, value: Option<&serde_json::Value>) -> Result<ConfigDocument, Error> {
    let schema = kiln_snapshot();
    let entry = schema.entries.iter().find(|e| e.path == key).ok_or_else(|| Error::invalid(format!("kiln.json has no setting {key}")))?;
    // only a missing file is an empty one: a file that is there and cannot be read (not UTF-8, held by another program)
    // is an error, never written over with this one setting (kiln_doc reads it the same way)
    let text = match std::fs::read_to_string(path) {
        Ok(t) => t,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => String::new(),
        Err(e) => return Err(Error::from(e).with_detail(path.display().to_string())),
    };
    let text = text.trim_start_matches('\u{feff}');
    let text = if text.trim().is_empty() { "{\n}\n" } else { text };
    let setting = if key == "policy" { format!("{side}.policy") } else { key.into() };
    let segs = kiln_manage::jsonc::split_path(&setting);
    let next = match value {
        Some(v) => {
            let v = config::check_value(entry, v).map_err(|m| Error::new(ErrorCode::Schema, format!("{key}: {m}")))?;
            kiln_manage::jsonc::set_value(text, &segs, &v)?
        }
        None => {
            let reset = kiln_manage::jsonc::remove_value(text, &segs)?;
            if key == "policy" && config::build_policy(&reset, side) == config::BuildPolicy::Any {
                kiln_manage::jsonc::set_value(&reset, &segs, &serde_json::json!("ask"))?
            } else {
                reset
            }
        }
    };
    kiln_manage::util::write_atomic(path, next.as_bytes())?;
    kiln_doc(path, side)
}

#[tauri::command]
pub async fn config_kiln_read(game_id: String) -> Result<ConfigDocument, Error> {
    blocking(move || {
        let (file, side) = kiln_json_path(&game_id)?;
        kiln_doc(&file, side)
    }).await
}

#[tauri::command]
pub async fn config_kiln_set(game_id: String, path: String, value: serde_json::Value) -> Result<ConfigDocument, Error> {
    blocking(move || {
        let (file, side) = kiln_json_path(&game_id)?;
        let doc = kiln_set(&file, side, &path, Some(&value))?;
        log_setting(&kiln_setting_line(&game_id, &path, Some(&value)));
        Ok(doc)
    })
    .await
}

#[tauri::command]
pub async fn config_kiln_reset(game_id: String, path: String) -> Result<ConfigDocument, Error> {
    blocking(move || {
        let (file, side) = kiln_json_path(&game_id)?;
        let doc = kiln_set(&file, side, &path, None)?;
        log_setting(&kiln_setting_line(&game_id, &path, None));
        Ok(doc)
    })
    .await
}

#[cfg(test)]
mod setting_line_tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn edited_legacy_config_stays_ask_until_explicitly_changed() {
        let dir = std::env::temp_dir().join(format!("kiln-launcher-build-policy-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("kiln.json");
        let legacy = "{\n  // support asked for debug logs\n  \"policy\": \"verified-only\",\n  \"log_level\": \"debug\"\n}\n";
        std::fs::write(&file, legacy).unwrap();
        assert_eq!(kiln_doc(&file, "client").unwrap().values["policy"], "ask");
        kiln_set(&file, "client", "clr", Some(&json!(false))).unwrap();
        let text = std::fs::read_to_string(&file).unwrap();
        assert_eq!(config::build_policy(&text, "client"), config::BuildPolicy::Ask);

        std::fs::write(&file, legacy).unwrap();
        kiln_set(&file, "client", "policy", Some(&json!("verified-only"))).unwrap();
        let text = std::fs::read_to_string(&file).unwrap();
        assert_eq!(config::build_policy(&text, "client"), config::BuildPolicy::VerifiedOnly);
        assert_eq!(config::build_policy(&text, "server"), config::BuildPolicy::Ask);
        assert_eq!(kiln_doc(&file, "client").unwrap().values["policy"], "verified-only");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// A kiln.json that is there but cannot be read (not UTF-8: saved as ANSI or UTF-16 with a letter past ASCII; held
    /// by another program) is an error, never an empty file the one setting is written into over everything it held.
    #[test]
    fn a_kiln_json_that_cannot_be_read_is_left_alone() {
        let dir = std::env::temp_dir().join(format!("kiln-launcher-unreadable-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("kiln.json");
        let ansi = b"{\n  // Spr\xe5k: svenska\n  \"log_level\": \"debug\"\n}\n".to_vec();
        std::fs::write(&file, &ansi).unwrap();
        assert!(kiln_set(&file, "client", "clr", Some(&json!(false))).is_err());
        assert!(kiln_set(&file, "client", "clr", None).is_err());
        assert_eq!(std::fs::read(&file).unwrap(), ansi, "the file is as it was");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn a_changed_setting_leaves_a_line_and_a_mods_value_is_never_in_it() {
        assert_eq!(kiln_setting_line("steam-client", "shroudforge.useInstalled", Some(&json!(true))),
            "kiln.json of steam-client: shroudforge.useInstalled = true");
        assert_eq!(kiln_setting_line("g", "mods.fault_window_s", Some(&json!(2.5))), "kiln.json of g: mods.fault_window_s = 2.5");
        assert_eq!(kiln_setting_line("g", "policy", Some(&json!("verified-only"))), "kiln.json of g: policy = verified-only");
        assert_eq!(kiln_setting_line("g", "policy", None), "kiln.json of g: policy back to its default");
        // not a fixed word: a line break or a path would let a value write its own log lines
        assert_eq!(kiln_setting_line("g", "x", Some(&json!("a\n2026 settings: forged"))), "kiln.json of g: x changed");
        assert_eq!(kiln_setting_line("g", "x", Some(&json!({"a": 1}))), "kiln.json of g: x changed");
        let t = ConfigTarget::Profile("test".into());
        assert_eq!(config_line(&t, "mods/sky.json", Some("server.password"), "changed"), "profile test: mods/sky.json: server.password changed");
        assert_eq!(config_line(&ConfigTarget::Game("g".into()), "a.json", None, "back to its default"), "game g: a.json: every setting back to its default");
        assert_eq!(copy_line(&ConfigTarget::Profile("main".into()), &ConfigTarget::Server("lab".into()), "auto-loot-client.json"),
            "server lab: auto-loot-client.json: every setting copied from profile main");
        // config_copy: profile -> server only, one `<id>.json` of the folder (review of server-locked-settings)
        let (p, sv, g) = (ConfigTarget::Profile("main".into()), ConfigTarget::Server("lab".into()), ConfigTarget::Game("g".into()));
        assert!(check_copy(&p, &sv, "kiln-auto-loot-client.json").is_ok());
        for (from, to) in [(&sv, &p), (&p, &g), (&g, &sv), (&p, &p), (&sv, &sv)] {
            assert!(check_copy(from, to, "a.json").is_err(), "{from:?} -> {to:?}");
        }
        for bad in ["../a.json", "emf/a.ini", "sub/a.json", ".schema/a.json", ".json", "a.txt", "A.json", "/etc/passwd", "a\\b.json", "a.json/"] {
            assert!(check_copy(&p, &sv, bad).is_err(), "{bad}");
        }
        // a key, a file name or an id with a line break stays on its line (review of 6a78171d)
        let forged = "x\n2026-11-13T00:00:00Z settings: forged";
        for line in [config_line(&ConfigTarget::Profile(forged.into()), forged, Some(forged), "changed"),
            config_line(&t, forged, None, "changed"), kiln_setting_line(forged, forged, Some(&json!(true)))] {
            assert!(!line.contains('\n') && line.contains("x 2026-11-13T00:00:00Z settings: forged"), "{line}");
        }
        assert_eq!(one_line(&"k".repeat(300)).chars().count(), 123);
    }

    #[test]
    fn clearing_the_settings_of_mods_that_are_gone_leaves_a_line_with_the_files_and_the_copy() {
        let t = ConfigTarget::Profile("work".into());
        let files = vec!["expeditions.json".to_string(), "emf/beastmaster.ini".to_string()];
        assert_eq!(clear_line(&t, &files, Some("/data/backups/mod-settings/config-work-20261128T180000Z")),
            "profile work: cleared the settings of mods that are not installed: expeditions.json, emf/beastmaster.ini (a copy is in /data/backups/mod-settings/config-work-20261128T180000Z)");
        assert_eq!(clear_line(&t, &files[..1], None), "profile work: cleared the settings of mods that are not installed: expeditions.json (there was nothing to copy)");
        // a name with a line break stays on its line
        let line = clear_line(&t, &["x\n2026-11-13T00:00:00Z settings: forged.json".to_string()], None);
        assert!(!line.contains('\n') && line.contains("x 2026-11-13T00:00:00Z settings: forged.json"), "{line}");
    }
}

#[cfg(test)]
mod kiln_graphics_tests {
    use super::*;
    use serde_json::json;

    /// (dev.29.18) kiln.json "graphics" (Settings, Graphics): the snapshot holds the keys the game reads, kiln_set
    /// writes them into a commented kiln.json and refuses values out of range.
    #[test]
    fn the_graphics_section_is_set_and_checked() {
        let schema = kiln_snapshot();
        let keys: Vec<&str> = schema.entries.iter().map(|e| e.path.as_str()).filter(|p| p.starts_with("graphics.")).collect();
        assert_eq!(keys, ["graphics.fpsCap", "graphics.dlssPreset", "graphics.dlssScale", "graphics.dlssRenderScale",
            "graphics.dlssQualityScale", "graphics.dlssBalancedScale", "graphics.dlssPerformanceScale",
            "graphics.dlssUltraPerformanceScale", "graphics.readout", "graphics.upscaler", "graphics.amdUpscaler"]);
        let dir = std::env::temp_dir().join(format!("kiln-launcher-graphics-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("kiln.json");
        std::fs::write(&path, "{\n  // keep me\n  \"policy\": \"verified-only\"\n}\n").unwrap();
        let doc = kiln_set(&path, "client", "graphics.fpsCap", Some(&json!(144))).unwrap();
        assert_eq!(doc.values["graphics"]["fpsCap"], 144);
        let doc = kiln_set(&path, "client", "graphics.dlssPreset", Some(&json!("K"))).unwrap();
        assert_eq!(doc.values["graphics"]["dlssPreset"], "K");
        let doc = kiln_set(&path, "client", "graphics.dlssScale", Some(&json!("perMode"))).unwrap();
        assert_eq!(doc.values["graphics"]["dlssScale"], "perMode");
        let doc = kiln_set(&path, "client", "graphics.dlssQualityScale", Some(&json!(0.75))).unwrap();
        assert_eq!(doc.values["graphics"]["dlssQualityScale"], 0.75);
        let doc = kiln_set(&path, "client", "graphics.upscaler", Some(&json!("amd"))).unwrap();
        assert_eq!(doc.values["graphics"]["upscaler"], "amd");
        let doc = kiln_set(&path, "client", "graphics.amdUpscaler", Some(&json!("fsr3"))).unwrap();
        assert_eq!(doc.values["graphics"]["amdUpscaler"], "fsr3");
        // (0.2.0-dev.29.20) "fsr4": FSR 4 as an explicit, experimental choice; "auto" runs FSR 3.1
        let doc = kiln_set(&path, "client", "graphics.amdUpscaler", Some(&json!("fsr4"))).unwrap();
        assert_eq!(doc.values["graphics"]["amdUpscaler"], "fsr4");
        let doc = kiln_set(&path, "client", "graphics.readout", Some(&json!(true))).unwrap();
        assert!(doc.errors.is_empty(), "{:?}", doc.errors);
        assert!(doc.text.contains("// keep me"));
        for (key, bad) in [("graphics.fpsCap", json!(501)), ("graphics.fpsCap", json!(1.5)), ("graphics.dlssPreset", json!("N")),
            ("graphics.dlssRenderScale", json!(0.2)), ("graphics.dlssRenderScale", json!(1.1)), ("graphics.readout", json!(1)),
            ("graphics.upscaler", json!("dlss")), ("graphics.upscaler", json!(7)), ("graphics.amdUpscaler", json!("fsr5"))] {
            assert!(kiln_set(&path, "client", key, Some(&bad)).is_err(), "{key} = {bad}");
        }
        let doc = kiln_set(&path, "client", "graphics.fpsCap", None).unwrap();
        assert!(doc.values["graphics"].get("fpsCap").is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// (dev.29.18) kiln.json "ui": {"overlay": "off"} (Settings, the kiln.json card): Kiln's overlay drawing off, as
    /// KILN_UI_OVERLAY=0 (native/services/ui/overlay_setting.h reads it); "auto" by default. (0.2.0-dev.31.25) "on": drawn
    /// anyway, as KILN_UI_OVERLAY=1 (Settings, Graphics and the Play page: "Draw Kiln's overlay anyway" writes it, and
    /// switching that off removes the key); nothing else is taken.
    #[test]
    fn the_overlay_switch_is_set_and_checked() {
        let schema = kiln_snapshot();
        let e = schema.entries.iter().find(|e| e.path == "ui.overlay").expect("ui.overlay in the snapshot");
        assert_eq!(e.default, json!("auto"));
        assert_eq!(serde_json::to_value(&e.options).unwrap(), json!(["auto", "off", "on"]));
        assert!(e.requires_restart, "kiln.ui reads it at the game's start");
        let dir = std::env::temp_dir().join(format!("kiln-launcher-overlay-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("kiln.json");
        std::fs::write(&path, "{\n  // keep me\n  \"ui\": {\"look\": \"game\"}\n}\n").unwrap();
        let doc = kiln_set(&path, "client", "ui.overlay", Some(&json!("off"))).unwrap();
        assert_eq!(doc.values["ui"]["overlay"], "off");
        assert_eq!(doc.values["ui"]["look"], "game");
        assert!(doc.errors.is_empty() && doc.text.contains("// keep me"), "{:?}", doc.errors);
        // (an enum also takes its option's index and any case, as Kiln.Api's ConfigSchema does: written as "off" then)
        for bad in [json!("yes"), json!(true), json!(false), json!(3)] {
            assert!(kiln_set(&path, "client", "ui.overlay", Some(&bad)).is_err(), "{bad}");
        }
        assert_eq!(kiln_set(&path, "client", "ui.overlay", Some(&json!("OFF"))).unwrap().values["ui"]["overlay"], "off");
        // "on", written exactly so: kiln.ui takes the value as it is ("ON" would be Kiln deciding)
        let doc = kiln_set(&path, "client", "ui.overlay", Some(&json!("on"))).unwrap();
        assert_eq!(doc.values["ui"]["overlay"], "on");
        assert!(doc.errors.is_empty() && doc.text.contains("// keep me") && doc.values["ui"]["look"] == "game", "{:?}", doc.errors);
        assert_eq!(kiln_set(&path, "client", "ui.overlay", Some(&json!("On"))).unwrap().values["ui"]["overlay"], "on");
        assert_eq!(kiln_set(&path, "client", "ui.overlay", Some(&json!(2))).unwrap().values["ui"]["overlay"], "on");
        assert_eq!(kiln_setting_line("g", "ui.overlay", Some(&json!("on"))), "kiln.json of g: ui.overlay = on");
        let doc = kiln_set(&path, "client", "ui.overlay", None).unwrap();
        assert!(doc.values["ui"].get("overlay").is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }
}

#[cfg(test)]
mod kiln_menus_and_notices_tests {
    use super::*;
    use serde_json::json;

    /// The player's setting "Show Kiln in the game's menus and notices" (Settings > Game & Kiln > Kiln in the game): kiln.json
    /// `ui.kilnMenusAndNotices`, on by default, read by Kiln.Ui while the game runs (off: Kiln's Mods entry, its footer line and
    /// its What's new window go; what the player has to act on still shows). The snapshot has it, kiln_set writes it into a
    /// commented kiln.json (the rest of the file as it was), refuses a value that is not a boolean, and a reset takes the key
    /// out again.
    #[test]
    fn the_menus_and_notices_switch_is_saved_to_kiln_json_and_read_back() {
        let schema = kiln_snapshot();
        let entry = schema.entries.iter().find(|e| e.path == "ui.kilnMenusAndNotices").expect("the snapshot has the switch");
        assert_eq!((entry.kind.as_str(), &entry.default, entry.requires_restart), ("bool", &json!(true), false));
        let dir = std::env::temp_dir().join(format!("kiln-launcher-menu-entry-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("kiln.json");
        std::fs::write(&path, "{\n  // keep me\n  \"log_level\": \"debug\",\n  \"ui\": { \"look\": \"kiln\" }\n}\n").unwrap();

        let doc = kiln_set(&path, "client", "ui.kilnMenusAndNotices", Some(&json!(false))).unwrap();
        assert_eq!(doc.values["ui"]["kilnMenusAndNotices"], json!(false));
        assert_eq!(doc.values["ui"]["look"], "kiln");
        assert!(doc.errors.is_empty(), "{:?}", doc.errors);
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(text.contains("// keep me") && text.contains("\"log_level\": \"debug\""), "{text}");
        assert!(text.contains("\"kilnMenusAndNotices\": false"), "{text}");
        // read again from the file, as the game's Kiln.Ui does: the key is false in the ui section
        assert_eq!(kiln_manage::jsonc::parse(&text).unwrap()["ui"]["kilnMenusAndNotices"], json!(false));

        // only true/false is the switch's value (Kiln's own text forms "on"/"off" are read as that, saved as a boolean), and a
        // refused value leaves the file alone
        assert!(kiln_set(&path, "client", "ui.kilnMenusAndNotices", Some(&json!("maybe"))).is_err());
        assert!(kiln_set(&path, "client", "ui.kilnMenusAndNotices", Some(&json!(["x"]))).is_err());
        assert_eq!(std::fs::read_to_string(&path).unwrap(), text);

        // on again, then back to the default: the key goes out (the game shows the entry without it)
        let doc = kiln_set(&path, "client", "ui.kilnMenusAndNotices", Some(&json!(true))).unwrap();
        assert_eq!(doc.values["ui"]["kilnMenusAndNotices"], json!(true));
        let doc = kiln_set(&path, "client", "ui.kilnMenusAndNotices", None).unwrap();
        assert!(doc.values["ui"].get("kilnMenusAndNotices").is_none(), "{:?}", doc.values);
        assert!(!std::fs::read_to_string(&path).unwrap().contains("kilnMenusAndNotices"));
        assert_eq!(doc.values["ui"]["look"], "kiln");

        // a kiln.json that has no ui section yet gets one
        std::fs::write(&path, "{\n}\n").unwrap();
        let doc = kiln_set(&path, "client", "ui.kilnMenusAndNotices", Some(&json!(false))).unwrap();
        assert_eq!(doc.values["ui"]["kilnMenusAndNotices"], json!(false));
        assert_eq!(kiln_setting_line("steam-client", "ui.kilnMenusAndNotices", Some(&json!(false))), "kiln.json of steam-client: ui.kilnMenusAndNotices = false");
        std::fs::remove_dir_all(&dir).unwrap();
    }
}

#[cfg(test)]
mod developer_debugging_tests {
    use super::*;
    use serde_json::json;

    /// (dev.31) Settings, the kiln.json card: "Developer debugging" writes kiln.json "developer_debugging" (the core reads it
    /// at the start: native/core/src/config.cpp read_debugging), off by default, a bool and nothing else.
    #[test]
    fn the_developer_debugging_switch_is_set_and_checked() {
        let schema = kiln_snapshot();
        let e = schema.entries.iter().find(|e| e.path == "developer_debugging").expect("developer_debugging in the snapshot");
        assert_eq!(e.default, json!(false));
        assert!(e.requires_restart, "the core reads it at the start");
        let dir = std::env::temp_dir().join(format!("kiln-launcher-debugging-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("kiln.json");
        std::fs::write(&path, "{\n  // keep me\n  \"policy\": \"verified-only\"\n}\n").unwrap();
        let doc = kiln_set(&path, "client", "developer_debugging", Some(&json!(true))).unwrap();
        assert_eq!(doc.values["developer_debugging"], true);
        assert!(doc.errors.is_empty() && doc.text.contains("// keep me"), "{:?}", doc.errors);
        // the schema's text forms ("on", "true") are written as a JSON bool, which is all the core reads
        assert_eq!(kiln_set(&path, "client", "developer_debugging", Some(&json!("on"))).unwrap().values["developer_debugging"], json!(true));
        for bad in [json!("maybe"), json!(1), json!(null), json!({"a": 1})] {
            assert!(kiln_set(&path, "client", "developer_debugging", Some(&bad)).is_err(), "{bad}");
        }
        assert_eq!(kiln_setting_line("g", "developer_debugging", Some(&json!(true))), "kiln.json of g: developer_debugging = true");
        let doc = kiln_set(&path, "client", "developer_debugging", None).unwrap();
        assert!(doc.values.get("developer_debugging").is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }
}

#[cfg(test)]
mod open_folder_tests {
    use super::*;

    /// "Open config folder" of a profile that is gone opens nothing (not the nearest folder above it).
    #[test]
    fn a_profile_that_is_not_there_is_refused() {
        let _serial = crate::folder::test_serial(); // the process's data folder: not while a data-folder test swaps it
        let e = tauri::async_runtime::block_on(config_open_folder(ConfigTarget::Profile("nobody".into()))).unwrap_err();
        assert_eq!(e.code, ErrorCode::NotFound, "{e:?}");
    }

    /// A profile is named by its id, never by a path (review of kiln#385): a folder outside `profiles/` that holds a
    /// `meta.json` is no profile, whether the window names it with `..` or by its absolute path, so neither "Open config
    /// folder" nor the other config commands reach it. Only the folder is resolved here: no file manager is started.
    #[test]
    fn a_path_in_place_of_a_profile_id_is_refused() {
        let _serial = crate::folder::test_serial();
        let d = dirs().unwrap();
        let name = format!("not-a-profile-{}", std::process::id());
        let outside = d.root.join(&name);
        std::fs::create_dir_all(outside.join("config")).unwrap();
        std::fs::write(outside.join("meta.json"), "{}").unwrap();
        let abs = outside.to_string_lossy().into_owned();
        for id in [format!("../{name}"), format!("..\\{name}"), abs] {
            let e = config_dir(&ConfigTarget::Profile(id.clone())).unwrap_err();
            assert_eq!(e.code, ErrorCode::NotFound, "{id:?}: {e:?}");
        }
        let _ = std::fs::remove_dir_all(&outside);
    }

    /// A server on another machine has no config folder here, also when its record names a folder (review of kiln#385):
    /// "Open config folder" would open that path's nearest folder on this PC, and config_list would list an empty one.
    /// Its Configs window says "Configs unavailable" instead, without the button.
    #[test]
    fn only_a_server_on_this_pc_has_a_config_folder() {
        let srv = |kind, runner, dir: Option<&str>| ServerInstance { id: "s".into(), name: "S".into(), kind, dir: dir.map(PathBuf::from),
            port: 15637, query_port: 15637, wine: None, policy: "any".into(), source: "launcher".into(), remote: None, runner,
            prefix: None, backup_dir: None, kilnctl: None, stop_timeout_s: 90 };
        for runner in [ServerRunner::Kilnctl, ServerRunner::Steam, ServerRunner::Windows] {
            assert_eq!(server_config_dir(&srv(InstanceKind::Local, runner, Some("/srv/s"))).unwrap(), PathBuf::from("/srv/s").join("kiln/config"));
        }
        for (kind, runner, dir) in [(InstanceKind::Local, ServerRunner::Remote, Some("/srv/enshrouded/frostwood")),
            (InstanceKind::Remote, ServerRunner::Kilnctl, Some("/srv/s")), (InstanceKind::Remote, ServerRunner::Rented, None),
            (InstanceKind::Remote, ServerRunner::Control, None), (InstanceKind::Local, ServerRunner::Kilnctl, None)] {
            let e = server_config_dir(&srv(kind, runner, dir)).unwrap_err();
            assert_eq!(e.code, ErrorCode::Unsupported, "{kind:?} {runner:?} {dir:?}: {e:?}");
        }
    }
}
