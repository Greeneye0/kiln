//! (0.2.0-dev.32.37, Pawz) A server's Crucible pack for its players: "grab the pack code, it installs all mods, join the
//! server, get all settings". Made from what the server runs, so nobody has to connect first to learn what it needs:
//! - the server's mods the launcher put there (each a Library entry: its `.kiln-source.json`), on ones only; a mod put
//!   there by hand has no Library entry and is left out (the plan says so); Kiln's own (Kiln.Admin, the receipt's files)
//!   never travel;
//! - the mods only players need that the server owner picked for it (client-only mods: a dedicated server never runs
//!   them, so they are not in its folder): kept per server in `<data>/servers/players-pack/<id>.json` by kind and id,
//!   each taken from the Library's newest version at every share;
//! - every settings file of the server's `kiln/config` that belongs to a mod of the pack, client configs included
//!   (copied there with the Configs page's "Use my settings"), as the pack's overrides: players get them as their
//!   defaults whether the server locks them or not; `<mod>-server.json` files, the lock rules (`locked-settings.json`)
//!   and the files of a mod only the server runs go to servers only, the files of a mod picked for players to players
//!   only. The build's allowlist, size limits and secret scan apply: a file they refuse is left out with the reason,
//!   never the whole pack;
//! - the server's game settings (`enshrouded_server.json` `gameSettings`): only the settings the game has (the
//!   Server settings page's list, server::settings::game_settings) with values of their kind, never its name, ports,
//!   groups, passwords or bans (they are outside gameSettings and never read);
//! - a pack layer the server runs (`pack.<id>`, a pack put on it earlier) as this pack's layer.
//!
//! Privacy (docs/kiln/launcher/servers.md, "A pack code for players"; the privacy page's "no personal data in packs"):
//! the pack is public to anyone with its code, so what it carries is chosen by allow-list (the pack's mods' settings
//! files, the game's own settings) and then every value is checked against a deny-list ([`private_leaf`]): keys that
//! name secrets, addresses, ports, hosts, bans, admins, owners, players' ids or e-mail, and values shaped like a secret
//! (tokens, webhooks, Steam ids), an IP address or an e-mail address, whatever their key. Such a key is left out of
//! its file (the rest of the file travels); a file whose keys cannot be told apart is left out whole. The pack is named
//! "Server pack" unless its owner names it: never after the server.
//!
//! [`source`] is that pack as an unsaved profile plus a build request; `crucible::share_server` builds and shares it.
//! [`source_at`] reads the settings from another folder than the server's (a rented server: the copy the launcher
//! read over its connection, `crate::rented::ops::players_settings`).

use super::instance::ServerInstance;
use crate::library::LibraryRef;
use crate::manifest::{Clients, ModKind};
use crate::modpack::pack::{self, Env, Need, OverrideSpec, PartSide};
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};

/// The id prefix of a pack's layer (`pack.<id>`).
const LAYER_PREFIX: &str = "pack.";
/// Kiln's own file of lock rules ([server-locked-settings.md]): it travels to servers only.
const LOCK_RULES: &str = "locked-settings.json";

/// A mod picked by kind and id (its version: the Library's newest at every share).
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModPick {
    pub kind: ModKind,
    pub id: String,
}

/// What the server owner set up for the players' pack beyond what the server runs.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Setup {
    /// Mods only players need (client-only mods), by kind and id.
    #[serde(default)]
    pub client_mods: Vec<ModPick>,
    /// The pack's name as its owner gave it (None: [`DEFAULT_NAME`]; never the server's name by itself).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub title: Option<String>,
}

/// A pack name as typed: trimmed, at most 64 characters, no control characters; empty: None.
fn clean_title(t: Option<String>) -> Result<Option<String>> {
    let Some(t) = t.map(|t| t.trim().to_string()).filter(|t| !t.is_empty()) else { return Ok(None) };
    if t.chars().count() > 64 || t.chars().any(char::is_control) {
        return Err(Error::invalid("a pack name is one line of at most 64 characters"));
    }
    Ok(Some(t))
}

fn setup_path(dirs: &DataDirs, server_id: &str) -> Result<PathBuf> {
    super::instance::validate_name(server_id)?;
    Ok(dirs.root.join("servers").join("players-pack").join(format!("{server_id}.json")))
}

/// The server's setup (empty when it has none yet).
pub fn setup(dirs: &DataDirs, server_id: &str) -> Result<Setup> {
    Ok(crate::util::read_json(&setup_path(dirs, server_id)?)?.unwrap_or_default())
}

/// Sets the mods only players need. Each must be in the Library; a mod twice is kept once. The pack's name stays.
pub fn set_client_mods(dirs: &DataDirs, server_id: &str, mods: Vec<ModPick>) -> Result<Setup> {
    let title = setup(dirs, server_id)?.title;
    set_setup(dirs, server_id, mods, title)
}

/// Sets the mods only players need and the pack's name (None or empty: [`DEFAULT_NAME`]).
pub fn set_setup(dirs: &DataDirs, server_id: &str, mods: Vec<ModPick>, title: Option<String>) -> Result<Setup> {
    let title = clean_title(title)?;
    let lib = crate::library::list(dirs, None)?;
    let mut seen = BTreeSet::new();
    let mut out = Vec::new();
    for m in mods {
        if !lib.iter().any(|e| e.kind == m.kind && e.id == m.id && !e.versions.is_empty()) {
            return Err(Error::not_found(format!("{} {} is not in the Library", m.kind.as_str(), m.id)));
        }
        if m.id.starts_with(LAYER_PREFIX) || m.id.starts_with("local.") {
            return Err(Error::invalid(format!("{} is a pack's own data, not a mod to pick", m.id)));
        }
        if seen.insert((m.kind, m.id.clone())) {
            out.push(m);
        }
    }
    let s = Setup { client_mods: out, title };
    let path = setup_path(dirs, server_id)?;
    if let Some(d) = path.parent() {
        std::fs::create_dir_all(d).map_err(crate::util::io_at(d, "creating"))?;
    }
    crate::util::write_json_atomic(&path, &s)?;
    Ok(s)
}

/// One mod of the pack.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PackPart {
    pub kind: ModKind,
    pub id: String,
    pub version: String,
    /// The Library entry's kdh1 (with kind, id and version: its icon).
    pub hash: String,
    pub name: Option<String>,
    /// "server": a mod the server runs; "players": one the owner picked for players only.
    pub from: String,
    /// Where it is needed: "both", "players" (clients only) or "server" (servers only: players don't need it).
    pub needs: String,
}

/// A mod of the server (or a pick) the pack leaves out, and why: `by-hand` (put there by hand: no Library entry to
/// share), `not-in-library` (the Library lost its entry), `layer` (a second pack layer: a pack has one).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LeftOut {
    pub kind: ModKind,
    pub id: String,
    pub name: Option<String>,
    pub why: String,
}

/// A settings file of the server that the pack carries.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsFile {
    /// Relative to `kiln/config`.
    pub path: String,
    #[serde(rename = "mod")]
    pub mod_id: Option<String>,
    pub side: PartSide,
}

/// A settings file (or one key of it) the pack leaves out, and why: `not-in-pack` (no mod of the pack owns it), `full`
/// (the overrides' 1 MiB), `private` (`key` looks private: `detail` says how), `unknown` (a game setting the game does
/// not have), or the build's message.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsLeftOut {
    pub path: String,
    /// The key left out (`a.b`, `section.key`, `gameSettings.x`); None: the whole file.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub key: Option<String>,
    pub why: String,
    /// What made it look private (English, for the tooltip).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

impl SettingsLeftOut {
    fn file(path: &str, why: impl Into<String>) -> SettingsLeftOut {
        SettingsLeftOut { path: path.into(), key: None, why: why.into(), detail: None }
    }
}

/// The pack's name when its owner gives none (never the server's name: the pack is public to anyone with its code).
pub const DEFAULT_NAME: &str = "Server pack";

/// What the players' pack of a server holds now: the page's list, nothing built.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Plan {
    pub name: String,
    pub mods: Vec<PackPart>,
    pub left_out: Vec<LeftOut>,
    pub settings: Vec<SettingsFile>,
    pub settings_left_out: Vec<SettingsLeftOut>,
    /// The server's game settings go with it.
    pub game_settings: bool,
    /// The pack layer the server runs (its id), carried as this pack's layer.
    pub layer: Option<String>,
    /// The server's setup (the picked client mods).
    pub setup: Setup,
}

/// The pack as an unsaved profile, its config folder and the build request (no version yet); the layer's folder is
/// removed when this is dropped.
pub struct Source {
    pub profile: Profile,
    pub config_dir: PathBuf,
    pub request: pack::BuildRequest,
    pub plan: Plan,
    /// The overrides' bytes as the build will capture them (path, side, sha256): what a share compares to see settings
    /// that changed since.
    pub captured: Vec<(String, PartSide, String)>,
    _layer: Option<crate::library::TempDir>,
}

fn profile_mod(r: &LibraryRef) -> ProfileMod {
    ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true }
}

fn library_there(dirs: &DataDirs, r: &LibraryRef) -> bool {
    crate::library::path_of(dirs, r).is_ok_and(|p| p.exists())
}

/// The mod id a settings file belongs to: its schema snapshot's, else the pack's mod whose id its name starts with
/// (`<id>.json`, `<id>-client.json`, `<id>-<name>.json`, `emf/<id>.ini`), the longest such id.
fn owner_of(info: &crate::config::ConfigFileInfo, ids: &BTreeSet<String>) -> Option<String> {
    if let Some(m) = &info.mod_id
        && ids.contains(m)
    {
        return Some(m.clone());
    }
    let stem = Path::new(&info.file).file_stem()?.to_string_lossy().into_owned();
    ids.iter().filter(|id| stem == **id || stem.starts_with(&format!("{id}-"))).max_by_key(|id| id.len()).cloned()
}

/// The players' pack of a server ([module docs](self)): a local one's from its folder; a rented one's mods from the
/// launcher's mirror of it and its settings as last read over its connection (`crate::rented::ops::players_settings`;
/// none read yet: no settings files and no game settings).
pub fn source(dirs: &DataDirs, instance: &ServerInstance) -> Result<Source> {
    if instance.runner == super::instance::ServerRunner::Rented {
        return rented_source(dirs, instance);
    }
    if matches!(instance.runner, super::instance::ServerRunner::Remote | super::instance::ServerRunner::Control) {
        return Err(Error::new(ErrorCode::Unsupported, "a remote server's players' pack is made on its own machine"));
    }
    let server = instance.local_dir()?.to_path_buf();
    source_at(dirs, instance, &server)
}

#[cfg(feature = "rented")]
fn rented_source(dirs: &DataDirs, instance: &ServerInstance) -> Result<Source> {
    let layout = crate::rented::mirror::Layout::of(&instance.id)?;
    let mirror = crate::rented::ops::mirror_instance(&instance.id, &layout);
    if !layout.mirror().is_dir() {
        return Err(Error::new(ErrorCode::NotFound, "open the server's page once first, so the launcher has read its mods"));
    }
    source_at(dirs, &mirror, &crate::rented::ops::players_settings_dir(&layout))
}

#[cfg(not(feature = "rented"))]
fn rented_source(_: &DataDirs, _: &ServerInstance) -> Result<Source> {
    Err(Error::new(ErrorCode::Unsupported, "kiln-manage was built without rented servers"))
}

/// [`source`] with the settings (`kiln/config/`, `enshrouded_server.json`) read under `settings` instead of the server's
/// folder: a rented server's mods are its mirror's, its settings the copy read over its connection.
pub fn source_at(dirs: &DataDirs, instance: &ServerInstance, settings: &Path) -> Result<Source> {
    crate::modpack::refuse_unqualified_peers(instance.local_dir()?)?;
    let source = assemble(dirs, instance, settings)?;
    crate::modpack::refuse_unqualified_peers(instance.local_dir()?)?;
    Ok(source)
}

/// Also used for a local qualification build. A public share always goes through source_at.
pub(crate) fn assemble(dirs: &DataDirs, instance: &ServerInstance, settings: &Path) -> Result<Source> {
    let server = instance.local_dir()?.to_path_buf();
    let lib = crate::library::list(dirs, None)?;
    let setup = setup(dirs, &instance.id)?;
    let mut mods = crate::profile::ProfileMods::default();
    let mut env: BTreeMap<String, Env> = BTreeMap::new();
    let mut parts = Vec::new();
    let mut left_out = Vec::new();
    let mut layer: Option<(String, PathBuf)> = None;
    let mut ids: BTreeSet<(ModKind, String)> = BTreeSet::new();
    for m in super::control::mods(instance)? {
        if !m.enabled {
            continue;
        }
        let kind = m.kind.unwrap_or(ModKind::Kiln);
        if let Some(rel) = &m.path
            && super::manage::kiln_owned(&server, kind, &m.id, &server.join(rel))?.is_some()
        {
            continue;
        }
        let Some(r) = m.source.clone() else {
            left_out.push(LeftOut { kind, id: m.id.clone(), name: m.name.clone(), why: "by-hand".into() });
            continue;
        };
        if !library_there(dirs, &r) {
            left_out.push(LeftOut { kind, id: m.id.clone(), name: m.name.clone(), why: "not-in-library".into() });
            continue;
        }
        if r.kind == ModKind::Kiln && r.id.starts_with(LAYER_PREFIX) {
            if layer.is_none() {
                layer = Some((r.id.clone(), crate::library::path_of(dirs, &r)?));
            } else {
                left_out.push(LeftOut { kind, id: m.id.clone(), name: m.name.clone(), why: "layer".into() });
            }
            continue;
        }
        if !ids.insert((r.kind, r.id.clone())) {
            continue;
        }
        // a side client mod on the server's list: the server never runs it, so it travels for players only (0.2.0-dev.33.17: its
        // clients, which players_clients makes none when it states nothing, must not make it a server-only part)
        let client_only = m.side == Some(crate::manifest::Side::Client);
        // players need it unless the mod says they don't: clients none (a server-only mod such as Kilnwarden) or kiln (players
        // need Kiln, not the mod)
        let players = if kind == ModKind::Emf {
            m.side != Some(crate::manifest::Side::Server) && m.clients == Some(Clients::Mod)
        } else {
            client_only || !matches!(m.clients, Some(Clients::None | Clients::Kiln))
        };
        if client_only {
            env.insert(r.id.clone(), Env { client: Need::Required, server: Need::Unsupported });
        } else if !players {
            env.insert(r.id.clone(), Env { client: Need::Unsupported, server: Need::Required });
        }
        mods.list_mut(r.kind).push(profile_mod(&r));
        parts.push(PackPart { kind: r.kind, id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), name: m.name.clone().or_else(|| lib_name(&lib, r.kind, &r.id)),
            from: "server".into(), needs: if client_only { "players" } else if players { "both" } else { "server" }.into() });
    }
    for pick in &setup.client_mods {
        if ids.contains(&(pick.kind, pick.id.clone())) {
            continue;  // the server runs it: it is in the pack already
        }
        let Some(entry) = lib.iter().find(|e| e.kind == pick.kind && e.id == pick.id) else {
            left_out.push(LeftOut { kind: pick.kind, id: pick.id.clone(), name: None, why: "not-in-library".into() });
            continue;
        };
        // the newest version that is not a kept earlier one (kept versions come last)
        let Some(v) = entry.versions.iter().find(|v| v.kept.is_none()).or_else(|| entry.versions.first()) else {
            left_out.push(LeftOut { kind: pick.kind, id: pick.id.clone(), name: Some(entry.name.clone()), why: "not-in-library".into() });
            continue;
        };
        let r = LibraryRef { kind: pick.kind, id: pick.id.clone(), version: v.version.clone(), hash: v.hash.clone() };
        ids.insert((r.kind, r.id.clone()));
        env.insert(r.id.clone(), Env { client: Need::Required, server: Need::Unsupported });
        mods.list_mut(r.kind).push(profile_mod(&r));
        parts.push(PackPart { kind: r.kind, id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), name: Some(entry.name.clone()).filter(|n| !n.is_empty()),
            from: "players".into(), needs: "players".into() });
    }
    // the settings: every file of a mod of the pack, client configs too
    let config_dir = settings.join("kiln").join("config");
    let mod_ids: BTreeSet<String> = ids.iter().map(|(_, id)| id.clone()).collect();
    let mut settings_files = Vec::new();
    let mut settings_left_out = Vec::new();
    let mut overrides = Vec::new();
    let mut captured = Vec::new();
    let mut total = 0u64;
    let files = if config_dir.is_dir() { crate::config::list(&config_dir)? } else { Vec::new() };
    for info in files {
        if info.modified.is_none() || !pack::override_path_ok(&info.file) {
            continue;  // a schema snapshot without its values file, native.json, .schema/ ...
        }
        let owner = owner_of(&info, &mod_ids);
        let need = owner.as_ref().and_then(|o| env.get(o));
        let side = if info.file == LOCK_RULES {
            PartSide::Server
        } else if owner.is_none() {
            settings_left_out.push(SettingsLeftOut::file(&info.file, "not-in-pack"));
            continue;
        } else if need.is_some_and(|e| e.client == Need::Unsupported)
            || Path::new(&info.file).file_stem().is_some_and(|s| s.to_string_lossy().ends_with("-server"))
        {
            // a mod only the server runs, or a server's own file: players never get it
            PartSide::Server
        } else if need.is_some_and(|e| e.server == Need::Unsupported) {
            PartSide::Client
        } else {
            PartSide::Both
        };
        // the keys that look private stay home; the rest of the file travels
        let keys = match private_keys(&config_dir, &info.file) {
            Ok((keys, out)) => {
                let all_out = keys.as_ref().is_some_and(Vec::is_empty);
                settings_left_out.extend(out);
                if all_out {
                    continue;
                }
                keys.unwrap_or_default()
            }
            Err(e) => {
                settings_left_out.push(e);
                continue;
            }
        };
        let spec = OverrideSpec { path: info.file.clone(), side, keys };
        let mut notes = Vec::new();
        match pack::capture(&config_dir, &spec, &mut notes) {
            Ok((_, bytes)) => {
                total += bytes.len() as u64;
                if total > pack::MAX_OVERRIDES {
                    total -= bytes.len() as u64;
                    settings_left_out.push(SettingsLeftOut::file(&info.file, "full"));
                    continue;
                }
                captured.push((info.file.clone(), side, crate::hash::sha256_hex(&bytes)));
                settings_files.push(SettingsFile { path: info.file.clone(), mod_id: owner.or_else(|| info.mod_id.clone()), side });
                overrides.push(spec);
            }
            Err(e) => settings_left_out.push(SettingsLeftOut::file(&info.file, e.message)),
        }
    }
    // the game settings: only the game's own, with values of their kind
    let game = read_game_settings(settings, &mut settings_left_out);
    // the layer: its content without its manifest (the build writes one for this pack's id)
    let layer_dir = match &layer {
        Some((_, at)) => {
            let tmp = crate::library::TempDir::new(&dirs.root.join("crucible"), "server-layer")?;
            for e in std::fs::read_dir(at).map_err(crate::util::io_at(at, "reading"))?.flatten() {
                let name = e.file_name();
                if name == crate::hash::MOD_MANIFEST || name.to_string_lossy().starts_with('.') {
                    continue;
                }
                let to = tmp.path().join(&name);
                if e.file_type().is_ok_and(|t| t.is_dir()) {
                    crate::util::copy_tree(&e.path(), &to)?;
                } else {
                    std::fs::copy(e.path(), &to).map_err(crate::util::io_at(&e.path(), "copying"))?;
                }
            }
            Some(tmp)
        }
        None => None,
    };
    let name = setup.title.clone().unwrap_or_else(|| DEFAULT_NAME.to_string());
    let profile: Profile = serde_json::from_value(serde_json::json!({
        "format": 1, "id": format!("server-{}", instance.id), "name": name, "created": "", "updated": "", "generation": 0,
        "mods": mods,
    }))?;
    let plan = Plan { name: name.clone(), mods: parts, left_out, settings: settings_files, settings_left_out, game_settings: game.is_some(),
        layer: layer.as_ref().map(|(id, _)| id.clone()), setup };
    let request = pack::BuildRequest {
        profile: profile.id.clone(),
        name: Some(name),
        env,
        layer: layer_dir.as_ref().map(|d| d.path().to_path_buf()),
        overrides,
        server_settings: game,
        description: Some("The mods and settings of a Kiln server: install it, then join the server.".into()),
        ..Default::default()
    };
    Ok(Source { profile, config_dir, request, plan, captured, _layer: layer_dir })
}

fn lib_name(lib: &[crate::library::LibraryEntry], kind: ModKind, id: &str) -> Option<String> {
    lib.iter().find(|e| e.kind == kind && e.id == id).map(|e| e.name.clone()).filter(|n| !n.is_empty() && n != id)
}

/// `{gameSettings: {...}}` of the server's settings file, when it has them: only the settings the game has
/// (server::settings::game_settings), each with a value of its kind (a number, a switch, one of its choices); anything
/// else is left out (`unknown`, or `private` when it looks private). Nothing outside gameSettings is read.
fn read_game_settings(dir: &Path, left_out: &mut Vec<SettingsLeftOut>) -> Option<serde_json::Value> {
    let text = std::fs::read_to_string(dir.join(super::game::CONFIG)).ok()?;
    let v = crate::admin::parse_jsonc(&text).ok()?;
    let g = v.get("gameSettings")?.as_object()?;
    let known = super::settings::game_settings();
    let mut out = serde_json::Map::new();
    for (k, value) in g {
        let path = super::game::CONFIG.to_string();
        let key = format!("gameSettings.{k}");
        let Some(def) = known.iter().find(|d| d["key"] == k.as_str()) else {
            let (why, detail) = match private_leaf(&["gameSettings".into(), k.clone()], value) {
                Some(d) => ("private", Some(d)),
                None => ("unknown", None),
            };
            left_out.push(SettingsLeftOut { path, key: Some(key), why: why.into(), detail });
            continue;
        };
        let ok = match def["kind"].as_str() {
            Some("bool") => value.is_boolean(),
            Some("enum") => value.as_str().is_some_and(|s| def["options"].as_array().is_some_and(|o| o.iter().any(|x| x == s))),
            _ => value.is_number(),
        };
        if ok {
            out.insert(k.clone(), value.clone());
        } else {
            left_out.push(SettingsLeftOut { path, key: Some(key), why: "unknown".into(), detail: None });
        }
    }
    (!out.is_empty()).then(|| serde_json::json!({ "gameSettings": out }))
}

// ------------------------------------------------------------------------------------------------- privacy (review)

/// Words of a key whose text names something private on a server (an address, a host, a ban or admin list, an owner, an
/// e-mail): a key made of one of these holds no text, list or object in the pack (numbers and switches are fine:
/// `maxAdmins: 3`, `banOnKick: true`).
const PRIVATE_WORDS: &[&str] = &["ip", "ips", "ipv4", "ipv6", "address", "addresses", "addr", "host", "hosts", "hostname",
    "ban", "bans", "banned", "banlist", "blacklist", "blocklist", "whitelist", "allowlist", "admin", "admins",
    "administrator", "administrators", "moderator", "moderators", "operator", "operators", "owner", "owners", "email",
    "emails", "mail", "phone", "password", "passwords", "motd"];
/// The same, squashed (letters and digits, lower case): ids of people and places, server names.
const PRIVATE_PARTS: &[&str] = &["steamid", "userid", "playerid", "accountid", "discordid", "ownerid", "memberid", "channelid",
    "guildid", "roleid", "ipaddress", "servername", "serverpassword", "adminpassword", "macaddress"];
/// A key whose number is private too: ports, numeric passwords and PINs, and the ids above (numbers otherwise are
/// settings).
const NUMBER_WORDS: &[&str] = &["port", "ports", "ip", "password", "passwd", "passphrase", "pwd", "pin"];

/// Why a value at `key` (its path) looks private: None when it does not. The deny-list of the [module docs](self).
pub(crate) fn private_leaf(key: &[String], v: &serde_json::Value) -> Option<String> {
    use serde_json::Value;
    let empty = match v {
        Value::Null | Value::Bool(_) => true,
        Value::String(s) => s.trim().is_empty(),
        Value::Array(a) => a.is_empty(),
        Value::Object(o) => o.is_empty(),
        Value::Number(_) => false,
    };
    if let Some(what) = private_shape(v) {
        return Some(what);
    }
    if empty {
        return None;
    }
    let squash = |k: &str| k.chars().filter(|c| c.is_alphanumeric()).flat_map(char::to_lowercase).collect::<String>();
    let last = key.last().map(String::as_str).unwrap_or_default();
    if let Value::Number(_) = v {
        let words = pack::key_words(last);
        let sq = squash(last);
        if words.iter().any(|w| NUMBER_WORDS.contains(&w.as_str())) || PRIVATE_PARTS.iter().any(|p| sq.contains(p)) {
            return Some(format!("{last}: a port, a password or an id"));
        }
        return None;
    }
    // text, a list or an object under a key (or a parent key) that names something private
    for k in key {
        if let Some(w) = pack::secret_key(k)
            && !v.as_str().is_some_and(|s| pack::harmless(s.trim()))
        {
            return Some(format!("{k}: looks like a secret ({w})"));
        }
        let sq = squash(k);
        if let Some(w) = pack::key_words(k).into_iter().find(|w| PRIVATE_WORDS.contains(&w.as_str())) {
            return Some(format!("{k}: names something private ({w})"));
        }
        if let Some(p) = PRIVATE_PARTS.iter().find(|p| sq.contains(*p)) {
            return Some(format!("{k}: names something private ({p})"));
        }
    }
    None
}

/// A value shaped like something private whatever its key: a secret (pack's secret scan), an IP address (not a local
/// one), an e-mail address; lists and objects are looked into.
fn private_shape(v: &serde_json::Value) -> Option<String> {
    use serde_json::Value;
    match v {
        Value::String(s) => text_shape(s),
        Value::Number(n) => pack::secret_shape(&n.to_string()).map(str::to_string),
        Value::Array(a) => a.iter().find_map(private_shape),
        Value::Object(o) => o.values().find_map(private_shape),
        _ => None,
    }
}

fn text_shape(s: &str) -> Option<String> {
    if let Some(w) = pack::secret_shape(s) {
        return Some(w.to_string());
    }
    for t in s.split(|c: char| !(c.is_ascii_digit() || c == '.')) {
        if let Ok(ip) = t.trim_matches('.').parse::<std::net::Ipv4Addr>()
            && !(ip.is_loopback() || ip.is_unspecified() || ip.is_broadcast())
        {
            return Some("an IP address".into());
        }
    }
    for t in s.split(|c: char| c.is_whitespace() || matches!(c, '[' | ']' | '"' | '\'' | ',' | '/' | '(' | ')' | '<' | '>')) {
        if t.matches(':').count() >= 2
            && let Ok(ip) = t.parse::<std::net::Ipv6Addr>()
            && !(ip.is_loopback() || ip.is_unspecified())
        {
            return Some("an IP address".into());
        }
        if let Some((local, domain)) = t.split_once('@')
            && !local.is_empty() && local.chars().all(|c| c.is_alphanumeric() || "._%+-".contains(c))
            && domain.contains('.') && !domain.starts_with('.') && !domain.ends_with('.')
            && domain.chars().all(|c| c.is_alphanumeric() || c == '.' || c == '-')
        {
            return Some("an e-mail address".into());
        }
    }
    None
}

/// The keys of a settings file to carry when some look private: `(None, [])` when none does (the whole file travels),
/// `(Some(keys), left out)` when some do (the others' paths for the capture; empty: nothing is left to carry). Err: the
/// file is left out whole (its keys cannot be told apart: a key with a dot, a file that is not JSON or INI with
/// something private in it, a file that does not parse).
fn private_keys(config_dir: &Path, file: &str) -> std::result::Result<(Option<Vec<String>>, Vec<SettingsLeftOut>), SettingsLeftOut> {
    use crate::modpack::merge::{self, OverrideMode};
    let whole = |why: &str, detail: Option<String>| SettingsLeftOut { path: file.into(), key: None, why: why.into(), detail };
    let p = config_dir.join(file);
    let bytes = std::fs::read(&p).map_err(|e| whole(&format!("{}: {e}", p.display()), None))?;
    let text = crate::manifest::decode_text(&bytes);
    let mode = OverrideMode::for_path(file);
    if mode == OverrideMode::Replace {
        // a file of another kind travels whole or not at all
        let found = pack::secret_findings(file, &text).into_iter().next()
            .or_else(|| text.lines().find_map(text_shape));
        return match found {
            Some(d) => Err(whole("private", Some(d))),
            None => Ok((None, Vec::new())),
        };
    }
    let leaves = merge::leaves(mode, file, &text).map_err(|e| whole(&e.message, None))?;
    let mut keep = Vec::new();
    let mut out = Vec::new();
    for (key, value) in &leaves {
        let v = value.clone().unwrap_or(serde_json::Value::Null);
        match private_leaf(key, &v) {
            Some(d) => out.push(SettingsLeftOut { path: file.into(), key: Some(merge::key_text(key)), why: "private".into(), detail: Some(d) }),
            None => keep.push(key),
        }
    }
    if out.is_empty() {
        return Ok((None, Vec::new()));
    }
    if keep.iter().any(|k| k.iter().any(|s| s.contains('.') || s.is_empty())) {
        return Err(whole("private", out.first().and_then(|o| o.detail.clone())));
    }
    Ok((Some(keep.iter().map(|k| k.join(".")).collect()), out))
}

/// The plan of a server's players' pack ([`source`] without keeping the layer copy).
pub fn plan(dirs: &DataDirs, instance: &ServerInstance) -> Result<Plan> {
    if instance.dir.is_none() && instance.runner != super::instance::ServerRunner::Rented {
        return Err(Error::new(ErrorCode::Unsupported, "only a server on this computer or a rented one can make its players' pack here"));
    }
    Ok(source(dirs, instance)?.plan)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn leaf(key: &str, v: serde_json::Value) -> Option<String> {
        private_leaf(&key.split('.').map(String::from).collect::<Vec<_>>(), &v)
    }

    /// The deny-list: by key word (text under them; numbers only for ports, passwords, PINs and ids) and by shape.
    #[test]
    fn what_looks_private() {
        for (k, v) in [("serverIp", json!("10.0.0.2")), ("host", json!("my.host")), ("bannedPlayers", json!(["a"])), ("admins", json!(["x"])),
                       ("discord.ownerId", json!(123456789)), ("rcon.port", json!(25575)), ("password", json!(1234)), ("pin", json!(42)),
                       ("contact", json!("a.b@example.org")), ("note", json!("ask 2001:db8::7 first")), ("list", json!([{ "who": "76561198000000001" }])),
                       ("token", json!("abc")), ("serverName", json!("Pawz")), ("x", json!("https://discord.com/api/webhooks/1/x"))] {
            assert!(leaf(k, v.clone()).is_some(), "{k}: {v}");
        }
        for (k, v) in [("range", json!(5)), ("maxAdmins", json!(3)), ("banOnKick", json!(true)), ("hostile", json!("yes")), ("bind", json!("0.0.0.0")),
                       ("loop", json!("127.0.0.1")), ("admins", json!([])), ("motd", json!("")), ("time", json!("12:30:00")), ("token", json!(false)),
                       ("speed", json!(1.5)), ("name", json!("Lantern"))] {
            assert_eq!(leaf(k, v.clone()), None, "{k}: {v}");
        }
    }

    /// A file's private keys are listed and the rest kept; one that is not JSON or INI goes whole or not at all; a key with
    /// a dot in its name cannot be told apart, so its file stays home.
    #[test]
    fn private_keys_leave_the_rest_of_the_file() {
        let t = crate::library::TempDir::new(&std::env::temp_dir(), "pp-keys").unwrap();
        let d = t.path();
        std::fs::write(d.join("a.json"), r#"{ "speed": 2, "ip": "203.0.113.1", "inner": { "a": 1, "owner": "me" } }"#).unwrap();
        let (keys, out) = private_keys(d, "a.json").unwrap();
        assert_eq!(keys, Some(vec!["inner.a".to_string(), "speed".to_string()]));
        assert_eq!(out.iter().map(|o| o.key.clone().unwrap()).collect::<Vec<_>>(), ["inner.owner", "ip"]);
        std::fs::write(d.join("b.json"), r#"{ "speed": 2 }"#).unwrap();
        assert_eq!(private_keys(d, "b.json").unwrap(), (None, Vec::new()));
        std::fs::write(d.join("c.json"), r#"{ "ip": "203.0.113.1" }"#).unwrap();
        assert_eq!(private_keys(d, "c.json").unwrap().0, Some(Vec::new()), "nothing left: the file stays home");
        std::fs::write(d.join("d.json"), r#"{ "a.b": 1, "host": "x.example" }"#).unwrap();
        assert_eq!(private_keys(d, "d.json").unwrap_err().why, "private");
        std::fs::write(d.join("e.cfg"), "addr 203.0.113.9\n").unwrap();
        assert_eq!(private_keys(d, "e.cfg").unwrap_err().why, "private");
        std::fs::write(d.join("f.cfg"), "speed 2\n").unwrap();
        assert_eq!(private_keys(d, "f.cfg").unwrap(), (None, Vec::new()));
    }
}
