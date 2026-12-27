//! Server-side mod management on disk: list `kiln/mods` (and `kiln/native`), sync library mods in (each with a
//! `.kiln-source.json` marker), switch them with `.disabled`. Folders without the marker (put there by hand, by
//! deploy-server.sh or another tool) are never replaced or deleted. A running server is told through the admin ops
//! (mod_unload before a removal, mod_reload after a change, mod_load for a new folder).

use super::instance::ServerInstance;
use super::{ServerMod, SourceMarker};
use crate::library::LibraryRef;
use crate::manifest::{Clients, ModKind};
use crate::paths::DataDirs;
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

pub const MARKER: &str = ".kiln-source.json";
pub const DISABLED: &str = ".disabled";

// Ownership is recorded outside mod folders: a downloaded package can forge its own marker.
const ENGINE_RECEIPT: &str = "kiln/state/server-library.json";
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub(super) struct EngineCopy {
    library: LibraryRef,
    payload: String,
    /// The synced files (relative path to hash, as [`payload_files`]): the copy stays the launcher's while these are
    /// unchanged, whatever the mod adds next to them (its settings). Receipts written before this have none: their
    /// copy must match `payload` exactly.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    files: Option<BTreeMap<String, String>>,
}
pub(super) type EngineCopies = BTreeMap<PathBuf, EngineCopy>;

pub(super) fn engine_copies(server: &Path) -> Result<EngineCopies> {
    let file = server.join(ENGINE_RECEIPT);
    crate::engine_mods::refuse_symlink_path(server, &file)?;
    Ok(crate::util::read_json(&file)?.unwrap_or_default())
}

pub(super) fn save_engine_copies(server: &Path, copies: &EngineCopies) -> Result<()> {
    let file = server.join(ENGINE_RECEIPT);
    crate::engine_mods::refuse_symlink_path(server, &file)?;
    let parent = file.parent().expect("receipt parent");
    std::fs::create_dir_all(parent)?;
    let staging = crate::library::TempDir::new(parent, "server-receipt")?;
    let tmp = staging.path().join("receipt.json");
    crate::util::write_json_atomic(&tmp, copies)?;
    std::fs::rename(&tmp, &file).map_err(crate::util::io_at(&file, "saving receipt"))
}

pub(super) fn server_library_lock(server: &Path) -> Result<crate::util::LockedFile> {
    let path = server.join("kiln/state/server-library.lock");
    crate::engine_mods::refuse_symlink_path(server, &path)?;
    std::fs::create_dir_all(path.parent().expect("lock parent"))?;
    let file = std::fs::OpenOptions::new().create(true).truncate(false).read(true).write(true).open(path)?;
    file.lock()?;
    Ok(crate::util::LockedFile(file))
}

// Include hidden files and empty directories too. SF's (and ShroudForge-run EML's) mutable setting values and enabled switch are omitted.
fn normalized_sf_ext_hash(path: &Path) -> Result<String> {
    let mut v = crate::jsonc::parse(&crate::manifest::read_text(path)?)?;
    if let Some(o) = v.as_object_mut() {
        o.remove("enabled");
        if let Some(settings) = o.get_mut("settings").and_then(|s| s.as_object_mut()) {
            for value in settings.values_mut() {
                if let Some(o) = value.as_object_mut().filter(|o| o.contains_key("value")) { o.remove("value"); }
                else { *value = serde_json::Value::Null; }
            }
        }
    }
    Ok(crate::hash::sha256_hex(&serde_json::to_vec(&v)?))
}

fn payload(dir: &Path, kind: ModKind) -> Result<String> {
    Ok(crate::hash::sha256_hex(&serde_json::to_vec(&payload_files(dir, kind)?)?))
}

fn payload_files(dir: &Path, kind: ModKind) -> Result<BTreeMap<String, String>> {
    fn walk(root: &Path, dir: &Path, rel: &str, kind: ModKind, out: &mut BTreeMap<String, String>) -> Result<()> {
        crate::engine_mods::refuse_symlink_path(root, dir)?;
        for e in std::fs::read_dir(dir)? {
            let e = e?;
            let name = e.file_name().into_string().map_err(|_| Error::invalid("non-Unicode mod path"))?;
            if rel.is_empty() && name == MARKER { continue; }
            let path = e.path();
            crate::engine_mods::refuse_symlink_path(root, &path)?;
            let key = if rel.is_empty() { name.clone() } else { format!("{rel}/{name}") };
            let ft = e.file_type()?;
            if ft.is_dir() {
                out.insert(format!("{key}/"), String::new());
                walk(root, &path, &key, kind, out)?;
            } else if ft.is_file() {
                let hash = if matches!(kind, ModKind::ShroudForge | ModKind::Eml) && rel.is_empty() && name == "extended.mod.json" {
                    normalized_sf_ext_hash(&path)?
                } else { crate::hash::sha256_file(&path)?.0 };
                out.insert(key, hash);
            } else { return Err(Error::invalid(format!("{} is not a regular mod file", path.display()))); }
        }
        Ok(())
    }
    let mut files = BTreeMap::new();
    walk(dir, dir, "", kind, &mut files)?;
    Ok(files)
}

/// `server` is the managed root `dir` lies under.
pub(super) fn owned_engine(server: &Path, dir: &Path, kind: ModKind, copies: &EngineCopies) -> Result<bool> {
    Ok(engine_player_files(server, dir, kind, copies, None)?.is_some())
}

/// A copy the launcher synced (as [`owned_engine`]), with the files the mod wrote into it since: what it added and its
/// changed settings or runtime files (`engine_mods::is_settings_file`). None: not the launcher's copy, or a synced file changed.
/// A receipt from before the file list is read against its Library entry when `dirs` is given and that entry still
/// matches the receipt's payload.
pub(super) fn engine_player_files(server: &Path, dir: &Path, kind: ModKind, copies: &EngineCopies, dirs: Option<&DataDirs>)
                       -> Result<Option<Vec<String>>> {
    crate::engine_mods::refuse_symlink_path(server, dir)?;
    let Some(saved) = copies.get(dir) else { return Ok(None) };
    let Some(marker) = read_marker(dir) else { return Ok(None) };
    if !(marker.format == 1 && marker.library.kind == kind && marker.library == saved.library
        && dir.file_name().and_then(|n| n.to_str()) == Some(marker.library.id.as_str())) {
        return Ok(None);
    }
    let legacy = || -> Result<Option<BTreeMap<String, String>>> {
        let Some(dirs) = dirs else { return Ok(None) };
        let Ok(lib) = crate::library::path_of(dirs, &saved.library) else { return Ok(None) };
        if !lib.is_dir() { return Ok(None); }
        let files = payload_files(&lib, kind)?;
        Ok((crate::hash::sha256_hex(&serde_json::to_vec(&files)?) == saved.payload).then_some(files))
    };
    let files = match &saved.files {
        Some(files) => Some(files.clone()),
        None => legacy()?,
    };
    Ok(match files {
        Some(files) => crate::engine_mods::player_entries_of(payload_files(dir, kind)?, &files, kind),
        None => (payload(dir, kind)? == saved.payload).then(Vec::new),
    })
}

pub(super) fn refuse_running_engine(running: bool) -> Result<()> {
    if running { Err(Error::new(ErrorCode::GameRunning, "stop the server before changing engine mods")) } else { Ok(()) }
}

fn engine_running_with(mut find: impl FnMut(&str) -> Result<bool>) -> Result<bool> {
    for exe in ["enshrouded.exe", "enshrouded_server.exe"] {
        if find(exe)? { return Ok(true); }
    }
    Ok(false)
}

pub(super) fn engine_running(server: &Path) -> Result<bool> {
    engine_running_with(|exe| crate::proc::check_exe(server, exe).map(|p| p.is_some()))
}

pub(super) fn root(server: &Path, kind: ModKind) -> Result<PathBuf> {
    match kind {
        ModKind::Kiln => Ok(server.join("kiln/mods")),
        ModKind::Native => Ok(server.join("kiln/native")),
        ModKind::Xhl => Err(Error::new(ErrorCode::Unsupported,
            "XHL companions require original-folder receipt placement: import them into the Library and activate a profile for this server; install and enable XHL-Core separately. This legacy Mods-page direct sync cannot place them safely")),
        // other engines' mods go where that engine's plugin reads them on a server (engine_mods::server_root)
        k => crate::engine_mods::server_root(k, server)
            .ok_or_else(|| Error::new(ErrorCode::Unsupported, format!("{} mods are not synced to servers", kind.as_str()))),
    }
}

/// Every active on-disk root where `kind` mods may live on `server` (primary [`root`] first).
/// For EML this includes both `kiln/eml/mods` and ShroudForge's mods folder (`mods/` or configured).
pub(super) fn roots(server: &Path, kind: ModKind) -> Result<Vec<PathBuf>> {
    if kind == ModKind::Eml {
        return Ok(crate::engine_mods::server_roots(ModKind::Eml, server));
    }
    Ok(vec![root(server, kind)?])
}

// The loader lives beside several engines' mods. Neither a forged marker nor a manually constructed
// library reference grants permission to move, replace or remove it (including Win32 trailing-dot aliases).
pub(super) fn loader_folder(server: &Path, path: &Path) -> bool {
    path.parent() == Some(server.join("mods").as_path())
        && path.file_name().and_then(|n| n.to_str()).is_some_and(|n|
            n.trim_end_matches(['.', ' ']).eq_ignore_ascii_case(crate::engine_mods::ENSHWICK_LOADER_FOLDER))
}

/// Whether `kind` is managed on a server like an external engine kind: placed in its own folder under the server
/// (with `kiln/disabled/<kind>/` when off and ownership tracked in `kiln/state/server-library.json`), never
/// overwritten, moved or removed when placed by hand or changed on the server, and never changed while the server runs.
pub(crate) fn is_server_engine(kind: ModKind) -> bool {
    kind.is_engine() || kind == ModKind::Emf
}

/// The kinds a server takes: Kiln's managed and native mods, then every engine kind (including EMF) with a server folder.
pub(super) fn server_kinds() -> impl Iterator<Item = ModKind> {
    // External-host companions are placed by profile activation, not this legacy plugin-root sync path.
    // Packages for Enshrouded ModLoader are made for the game client only (kiln-dllmod starts none on a server): no
    // server folder, not synced.
    ModKind::ALL.into_iter().filter(|k| matches!(k, ModKind::Kiln | ModKind::Native)
        || (is_server_engine(*k) && k.engine().is_some() && crate::engine_mods::server_root(*k, Path::new("")).is_some()))
}

/// The folders of `kind` in `dir` (a root several engines may share: each folder is checked for the kind).
pub(super) fn kind_dirs(server: &Path, dir: &Path, kind: ModKind) -> Vec<PathBuf> {
    let Ok(rd) = std::fs::read_dir(dir) else { return Vec::new() };
    let mut dirs: Vec<PathBuf> = rd
        .flatten()
        .map(|e| e.path())
        .filter(|p| p.is_dir() && !p.file_name().and_then(|n| n.to_str()).unwrap_or(".").starts_with('.'))
        .filter(|p| !loader_folder(server, p))
        .filter(|p| !is_server_engine(kind) || read_marker(p).is_some_and(|m| m.library.kind == kind) || crate::engine_mods::folder_is(kind, p))
        .collect();
    dirs.sort();
    dirs
}

pub(super) fn package_file(path: &Path) -> bool {
    crate::mod_package::is_package(path) && std::fs::symlink_metadata(path).is_ok_and(|m| m.is_file() && !crate::quick::import_is_link(&m))
}

/// Keep off packages outside discovery; never use a second copy as an update target.
pub(super) fn package_target(server: &Path, name: &str) -> Result<(PathBuf, bool)> {
    let on = root(server, ModKind::Kiln)?.join(name);
    let off = crate::engine_mods::server_disabled_root(ModKind::Kiln, server).join(name);
    for p in [&on, &off] { crate::engine_mods::refuse_symlink_path(server, p)?; }
    if off.exists() && on.exists() { return Err(Error::new(ErrorCode::Conflict, format!("both on and off copies of {name} exist"))); }
    Ok(if off.exists() { (off, false) } else { (on, true) })
}

// An admin reload/unload is addressed by id. Never send it for the losing package: it would act on the folder.
pub(super) fn folder_wins(server: &Path, id: &str) -> bool {
    kind_dirs(server, &server.join("kiln/mods"), ModKind::Kiln).iter()
        .any(|d| crate::manifest::read_kiln(d).is_ok_and(|m| m.id == id))
}

pub(super) fn package_owner<'a>(copies: &'a EngineCopies, path: &Path) -> Option<&'a LibraryRef> {
    let c = copies.get(path)?;
    (c.library.kind == ModKind::Kiln && package_file(path) && crate::hash::sha256_file(path).is_ok_and(|(h, _)| h == c.payload)).then_some(&c.library)
}

/// Records the package of `library` among the server's mods as the launcher's copy: a staged update put it there.
/// Nothing is recorded when the file there is not that package.
#[doc(hidden)]
pub fn record_package(dirs: &DataDirs, server: &Path, library: &LibraryRef) -> Result<()> {
    let rec = crate::library::record(dirs, library)?;
    let Some(name) = crate::mod_package::payload(&rec) else { return Ok(()) };
    let (target, _) = package_target(server, name)?;
    let payload = crate::hash::sha256_file(&crate::library::path_of(dirs, library)?.join(name))?.0;
    if !target.is_file() || crate::hash::sha256_file(&target)?.0 != payload {
        return Ok(());
    }
    let mut copies = engine_copies(server)?;
    copies.insert(target, EngineCopy { library: library.clone(), payload, files: None });
    save_engine_copies(server, &copies)
}

pub(super) fn read_marker(dir: &Path) -> Option<SourceMarker> {
    crate::util::read_json(&dir.join(MARKER)).ok().flatten()
}

/// Every copy the launcher put into the server folder and the Library entry it came from, by its markers and receipt
/// alone: also one whose files no longer match them (rented::mend looks for those).
#[cfg(feature = "rented")]
pub(crate) fn placed(server: &Path) -> Result<Vec<(PathBuf, LibraryRef)>> {
    let mut out: Vec<(PathBuf, LibraryRef)> = engine_copies(server)?.into_iter()
        .filter(|(p, c)| c.library.kind == ModKind::Kiln && package_file(p)).map(|(p, c)| (p, c.library)).collect();
    for kind in server_kinds() {
        // A marker alone cannot authorize repairing an owner's EMF folder.
        if kind == ModKind::Emf { continue; }
        let mut places = roots(server, kind)?;
        places.push(crate::engine_mods::server_disabled_root(kind, server));
        for d in places.iter().flat_map(|p| kind_dirs(server, p, kind)) {
            if let Some(m) = read_marker(&d).filter(|m| m.library.kind == kind && !out.iter().any(|(p, _)| *p == d)) {
                out.push((d, m.library));
            }
        }
    }
    Ok(out)
}

pub(super) fn folder_ok(f: &str) -> bool {
    !f.is_empty() && f.len() <= 80 && !f.starts_with('.') && f.bytes().all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b))
}

/// Standalone EMF discovers a manifest id regardless of the folder name, or a loose DLL by its stem.
/// Include disabled copies so a later switch or undo cannot introduce a duplicate.
pub(crate) fn emf_collision(server: &Path, id: &str, except: &Path) -> Result<Option<PathBuf>> {
    for root in [server.join("emf/mods"), server.join("kiln/disabled/emf")] {
        crate::emf_content::server_path(server, &root)?;
        let entries = match std::fs::read_dir(&root) {
            Ok(entries) => entries,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
            Err(e) => return Err(crate::util::io_at(&root, "listing")(e)),
        };
        for entry in entries {
            let entry = entry?;
            let dir = entry.path();
            crate::engine_mods::refuse_symlink_path(server, &dir)?;
            if dir == except { continue; }
            let name = entry.file_name();
            let name = name.to_string_lossy();
            if name.trim_end_matches(['.', ' ']).eq_ignore_ascii_case(id) { return Ok(Some(dir)); }
            if entry.file_type()?.is_dir() {
                crate::emf_content::server_path(server, &dir.join("mod.json"))?;
                if crate::engine_mods::manifest_id_raw(&dir).is_some_and(|s| s.eq_ignore_ascii_case(id)) {
                    return Ok(Some(dir));
                }
            } else if name.eq_ignore_ascii_case(&format!("{id}.dll")) {
                return Ok(Some(dir));
            }
        }
    }
    Ok(None)
}

pub(super) fn guard_emf(kind: ModKind, owned: bool, folder: &str) -> Result<()> {
    if kind == ModKind::Emf && !owned {
        return Err(Error::new(ErrorCode::Refused, format!("{folder} was placed by hand or changed on the server. Manage it there.")));
    }
    Ok(())
}

/// A rented undo replaces entire units. A copy changed since the backup, including new
/// player files, must not be discarded when putting the old folder back.
#[cfg(feature = "rented")]
pub(crate) fn check_emf_restore(server: &Path, path: &Path) -> Result<()> {
    if path.try_exists()? && !engine_player_files(server, path, ModKind::Emf, &engine_copies(server)?, None)?
        .is_some_and(|files| files.is_empty())
    {
        return Err(Error::new(ErrorCode::Conflict, format!("{} has files placed or changed on the server.", path.display())));
    }
    Ok(())
}

/// A folder a player placed by hand in an engine's folder may have any plain Windows name (EML's `Hoarders Helper`,
/// `antisocialian's tweaks`): one path component, no hidden, reserved or trailing-dot names.
pub(super) fn hand_placed_ok(f: &str) -> bool {
    !f.is_empty() && f.len() <= 255 && !f.starts_with('.') && !f.ends_with(['.', ' '])
        && !f.chars().any(|c| c.is_control() || "/\\:*?\"<>|".contains(c))
}

/// Every mod folder of the server (managed and native), with its marker and, while it runs, its state.
pub fn mods(instance: &ServerInstance) -> Result<Vec<ServerMod>> {
    let server = instance.local_dir()?;
    let states = crate::state::read_mods(server).ok().flatten().map(|m| m.mods).unwrap_or_default();
    let copies = engine_copies(server)?;
    let mut out = Vec::new();
    for kind in server_kinds() {
        let r = root(server, kind)?;
        if is_server_engine(kind) {
            // engine mods: on in any of the engine's roots (EML: kiln/eml/mods + ShroudForge's folder), off in kiln/disabled/<kind>/
            let off = crate::engine_mods::server_disabled_root(kind, server);
            let mut on_dirs = Vec::new();
            for on_root in roots(server, kind)? {
                for d in kind_dirs(server, &on_root, kind) {
                    if !on_dirs.iter().any(|p: &PathBuf| crate::winpath::same_folder(p, &d)) {
                        on_dirs.push(d);
                    }
                }
            }
            for (d, enabled) in on_dirs.into_iter().map(|d| (d, true)).chain(kind_dirs(server, &off, kind).into_iter().map(|d| (d, false))) {
                let folder = d.file_name().and_then(|n| n.to_str()).unwrap_or("").to_string();
                let (id, version, name) = crate::engine_mods::identity(&d);
                let (side, clients) = crate::engine_mods::clients_of(kind, &d);
                let id_of = id.clone();
                out.push(ServerMod {
                    id,
                    version,
                    enabled,
                    source: if owned_engine(server, &d, kind, &copies)? { read_marker(&d).map(|m| m.library) } else { None },
                    clients: Some(clients),
                    state: None,
                    folder,
                    kind: Some(kind),
                    folder_conflict: false, steam_messages: false,
                    name, side: Some(side), effects: super::effects::ModEffects::built_in(&id_of),
                    path: Some(rel_of(server, &d)),
                });
            }
            continue;
        }
        let package_start = out.len();
        if kind == ModKind::Kiln {
            for (dir, enabled) in [(&r, true), (&crate::engine_mods::server_disabled_root(kind, server), false)] {
                crate::engine_mods::refuse_symlink_path(server, dir)?;
                for d in std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path()).filter(|p| package_file(p)) {
                    let folder = d.file_name().unwrap().to_string_lossy().into_owned();
                    let m = crate::mod_package::manifest(&d).ok();
                    let id = m.as_ref().map_or_else(|| folder.clone(), |m| m.id.clone());
                    let state = states.iter().find(|s| s.id == id).map(|s| s.state);
                    let effects = super::effects::of(kind, &id, &d);
                    out.push(ServerMod { id, folder, folder_conflict: false, kind: Some(kind), version: m.as_ref().map(|m| m.version.clone()), effects,
                        path: Some(rel_of(server, &d)),
                        clients: m.as_ref().map(|m| m.players_clients()), steam_messages: m.as_ref().is_some_and(|m| m.steam_messages),
                        name: m.as_ref().map(|m| m.name.clone()).filter(|n| !n.is_empty()), side: m.as_ref().map(|m| m.side),
                        source: package_owner(&copies, &d).cloned(), enabled, state });
                }
            }
        }
        let package_range = package_start..out.len();
        let mut folder_ids = std::collections::HashSet::new();
        for d in kind_dirs(server, &r, kind) {
            let folder = d.file_name().and_then(|n| n.to_str()).unwrap_or("").to_string();
            let (id, version, clients, steam_messages, name, side) = match kind {
                ModKind::Kiln => match crate::manifest::read_kiln(&d) {
                    Ok(m) => {
                        folder_ids.insert(m.id.clone());
                        let clients = m.players_clients();
                        let name = Some(m.name).filter(|n| !n.is_empty());
                        (m.id, Some(m.version), Some(clients), m.steam_messages, name, Some(m.side))
                    }
                    Err(_) => (folder.clone(), None, None, false, None, None),
                },
                _ => match crate::manifest::read_native(&d) {
                    Ok(m) => (m.id, Some(m.version), Some(m.clients.unwrap_or_else(|| Clients::default_for(m.side))), false, m.name.filter(|n| !n.is_empty()), Some(m.side)),
                    Err(_) => (folder.clone(), None, None, false, None, None),
                },
            };
            let state = if kind == ModKind::Kiln { states.iter().find(|s| s.id == id).map(|s| s.state) } else { None };
            let effects = super::effects::of(kind, &id, &d);
            out.push(ServerMod {
                effects, path: Some(rel_of(server, &d)),
                id,
                version,
                enabled: !d.join(DISABLED).exists(),
                source: read_marker(&d).map(|m| m.library),
                clients,
                state,
                folder,
                kind: Some(kind),
                folder_conflict: false, steam_messages,
                name, side,
            });
        }
        for package in &mut out[package_range] { package.folder_conflict = folder_ids.contains(&package.id); }
    }
    Ok(out)
}

/// `kiln/mods/night-owl` for a place in the server folder.
fn rel_of(server: &Path, p: &Path) -> String {
    p.strip_prefix(server).unwrap_or(p).components().map(|c| c.as_os_str().to_string_lossy()).collect::<Vec<_>>().join("/")
}

pub(super) fn admin(instance: &ServerInstance) -> Option<crate::admin::client::AdminClient> {
    if super::run::pid(instance).is_none() {
        return None;
    }
    crate::admin::client::AdminClient::connect_dir(instance.dir.as_deref()?, &instance.id, crate::admin::client::Transport::Auto).ok()
}

fn op(c: &Option<crate::admin::client::AdminClient>, name: &str, key: &str, value: &str, progress: &mut dyn Progress) {
    if let Some(c) = c {
        let mut a = serde_json::Map::new();
        a.insert(key.into(), serde_json::Value::String(value.into()));
        match c.call(name, a) {
            Ok(_) => progress.report(None, &format!("{name} {value}: ok")),
            Err(e) => progress.report(None, &format!("{name} {value}: {}", e.message)),
        }
    }
}

/// Makes `kiln/mods` + `kiln/native` hold exactly these library mods among the launcher-synced ones (folders with a
/// marker); hand-placed folders stay. A folder of the same id without a marker is a conflict (left alone, reported).
pub fn sync(dirs: &DataDirs, instance: &ServerInstance, mods: &[LibraryRef], progress: &mut dyn Progress) -> Result<Vec<ServerMod>> {
    sync_impl(dirs, instance, mods, true, &[], progress).map(|(mods, _)| mods)
}

/// Installs or updates exactly these library mods and leaves every other folder of the server as it is (the drop on
/// the server's Mods page, [`super::add`]): the same copy, checks, markers and live ops as [`sync`], without its
/// removals. True with the list when Kiln.Admin answered (a Kiln mod went in with `mod_load` or `mod_reload`).
pub fn sync_add(dirs: &DataDirs, instance: &ServerInstance, mods: &[LibraryRef], progress: &mut dyn Progress) -> Result<(Vec<ServerMod>, bool)> {
    sync_impl(dirs, instance, mods, false, &[], progress)
}

/// (0.2.0-dev.32.25) [`sync_add`], with the entries of `keep_off` placed switched off when nothing is at their place
/// (the copy they replace was put aside first, [`super::manage`], and was off: the new copy stays off, as an update of a
/// switched-off launcher copy does). A running server does not load those.
pub(super) fn sync_add_with(dirs: &DataDirs, instance: &ServerInstance, mods: &[LibraryRef], keep_off: &[LibraryRef], progress: &mut dyn Progress)
                            -> Result<(Vec<ServerMod>, bool)> {
    sync_impl(dirs, instance, mods, false, keep_off, progress)
}

/// `exact`: the list is the whole set of launcher-synced mods (synced folders not in it go); else only an addition.
fn sync_impl(dirs: &DataDirs, instance: &ServerInstance, mods: &[LibraryRef], exact: bool, keep_off: &[LibraryRef], progress: &mut dyn Progress) -> Result<(Vec<ServerMod>, bool)> {
    sync_impl_with(dirs, instance, mods, exact, keep_off, false, progress)
}

fn sync_impl_with(dirs: &DataDirs, instance: &ServerInstance, mods: &[LibraryRef], exact: bool, keep_off: &[LibraryRef], server_running: bool, progress: &mut dyn Progress) -> Result<(Vec<ServerMod>, bool)> {
    // Kiln entries an older Kiln recorded with their cook outputs in the hash move to their identity first; a caller
    // that still names one by its old hash means the entry it became, whichever call moved it (library::moved_to)
    crate::library::migrate_identities(dirs)?;
    let renamed: Vec<LibraryRef> = mods.iter().map(|r| crate::library::moved_to(dirs, r)).collect();
    let mods = renamed.as_slice();
    let keep_off: Vec<LibraryRef> = keep_off.iter().map(|r| crate::library::moved_to(dirs, r)).collect();
    let off_now = |r: &LibraryRef| keep_off.iter().any(|k| k.kind == r.kind && k.id == r.id);
    let server = instance.local_dir()?.to_path_buf();
    let is_rented = instance.runner == super::instance::ServerRunner::Rented;
    let _lock = server_library_lock(&server)?;
    let mut copies = engine_copies(&server)?;
    let engine_busy = server_running || super::run::pid_for_change(instance)?.is_some() || engine_running(&server)?;
    // Engine plugins read files directly and have no safe managed hot-reload protocol.
    if mods.iter().any(|r| is_server_engine(r.kind)) || (exact && copies.values().any(|c| is_server_engine(c.library.kind))) {
        refuse_running_engine(engine_busy)?;
    }
    for r in mods {
        if !folder_ok(&r.id) { return Err(Error::invalid(format!("mod id {:?} cannot be a folder name", r.id))); }
        let src = crate::library::path_of(dirs, r)?;
        if r.kind == ModKind::Emf {
            if !crate::emf_content::server_id(&r.id) {
                return Err(Error::invalid(format!("invalid EMF server id {:?}", r.id)));
            }
            // Direct and exact sync do not necessarily go through the add dialog. Check before removals.
            crate::engine_mods::refuse_symlink_path(&dirs.root, &src.join("mod.json"))?;
            if crate::engine_mods::manifest_side(&src).0 == Some(crate::manifest::Side::Client) {
                return Err(Error::new(ErrorCode::Refused, format!("{} is made for the game client only.", r.id)));
            }
            let off = crate::engine_mods::server_disabled_root(r.kind, &server).join(&r.id);
            let target = if off.exists() { off } else { root(&server, r.kind)?.join(&r.id) };
            if let Some(other) = emf_collision(&server, &r.id, &target)? {
                return Err(Error::new(ErrorCode::Conflict, format!("{} is already in {}", r.id, other.display())));
            }
        }
        if loader_folder(&server, &root(&server, r.kind)?.join(&r.id)) {
            return Err(Error::new(ErrorCode::Refused, "mods/enshwick is the loader's own folder"));
        }
    }
    let live = admin(instance);
    let mut conflicts = Vec::new();
    // 1. removals: synced folders no longer wanted (engine kinds: also their switched-off copies); an addition has none
    for kind in server_kinds().filter(|_| exact) {
        let mut places = roots(&server, kind)?;
        if is_server_engine(kind) || kind == ModKind::Kiln {
            places.push(crate::engine_mods::server_disabled_root(kind, &server));
        }
        for place in &places { crate::engine_mods::refuse_symlink_path(&server, place)?; }
        for e in places.iter().filter_map(|p| std::fs::read_dir(p).ok()).flat_map(|rd| rd.flatten()) {
            let d = e.path();
            if loader_folder(&server, &d) { continue; }
            if kind == ModKind::Kiln && package_file(&d) {
                if let Some(owner) = package_owner(&copies, &d).cloned() && !mods.iter().any(|r| r.kind == kind && r.id == owner.id) {
                    remove_one(&server, &d, kind, &owner.id, &[], &mut copies, &live, progress)?;
                }
                continue;
            }
            if kind == ModKind::Kiln && !d.starts_with(&places[0]) { continue; } // disabled root holds package files only
            let Some(m) = read_marker(&d) else { continue };
            if m.library.kind != kind {
                continue; // a root several engines share: another kind's synced folder
            }
            if mods.iter().any(|x| x.kind == kind && x.id == m.library.id) {
                continue;
            }
            let player = if is_server_engine(kind) {
                let Some(player) = engine_player_files(&server, &d, kind, &copies, Some(dirs))? else { continue };
                player
            } else { Vec::new() };
            progress.report(None, &format!("removing {} (synced {}, not in the list)", d.display(), m.library.version));
            remove_one(&server, &d, kind, &m.library.id, &player, &mut copies, &live, progress)?;
        }
    }
    // Reconcile any launcher-owned EML copies in kiln/eml/mods into ShroudForge's folder before step 2 so updates carry
    // over player files in place instead of creating a second copy. Never move engine folders while the server runs;
    // rented server plans run reconciliation themselves so plan notes and custom-folder guards stay in one place.
    if !engine_busy && !is_rented {
        reconcile_eml_locked(Some(dirs), &server, &mut copies, progress)?;
    }
    // 2. installs and updates
    for (i, r) in mods.iter().enumerate() {
        if progress.canceled() {
            return Err(Error::new(ErrorCode::Canceled, "canceled"));
        }
        progress.report(Some(i as f32 / mods.len().max(1) as f32), &format!("{} {}", r.id, r.version));
        let rec = crate::library::record(dirs, r)?;
        // an add-on (crate::addons) is no mod of its own: as its own folder the engine would find no mod in it
        if let Some(a) = &rec.addon_for {
            conflicts.push(format!("{}: an add-on for {} ({}), left out: Kiln puts an add-on's files into its mod's copy when it \
                activates a profile, and this sync does not. To use it here, copy its files into {} on the server by hand",
                r.id, a.name, a.id, a.folder));
            continue;
        }
        if let Some(name) = crate::mod_package::payload(&rec) {
            let (mut target, mut enabled) = package_target(&server, name)?;
            if off_now(r) && !target.exists() {
                let off = crate::engine_mods::server_disabled_root(ModKind::Kiln, &server);
                crate::engine_mods::refuse_symlink_path(&server, &off)?;
                std::fs::create_dir_all(&off).map_err(crate::util::io_at(&off, "creating"))?;
                (target, enabled) = (off.join(name), false);
            }
            let exists = target.exists();
            if exists && package_owner(&copies, &target).is_none_or(|old| old.id != r.id) {
                conflicts.push(format!("{}: {} is not an unchanged launcher copy", r.id, target.display()));
                continue;
            }
            let src = crate::library::path_of(dirs, r)?;
            crate::engine_mods::refuse_symlink_path(&dirs.root, &src.join(name))?;
            let (payload, changed) = {
                let _asked = crate::give_way::ask(&dirs.root);
                crate::mod_package::place(&src, &rec, &target)?
            };
            copies.insert(target, EngineCopy { library: r.clone(), payload, files: None });
            save_engine_copies(&server, &copies)?;
            if enabled && changed && live.is_some() && !folder_wins(&server, &r.id) {
                if exists { op(&live, "mod_reload", "id", &r.id, progress) } else { op(&live, "mod_load", "folder", name, progress) }
            }
            continue;
        }
        let mut dst_root = root(&server, r.kind)?;
        if is_server_engine(r.kind) {
            // a switched-off engine mod stays off: its new version goes to kiln/disabled/<kind>/
            let off = crate::engine_mods::server_disabled_root(r.kind, &server);
            let off_target = off.join(&r.id);
            crate::engine_mods::refuse_symlink_path(&server, &off_target)?;
            if off_target.exists() && !owned_engine(&server, &off_target, r.kind, &copies)? {
                conflicts.push(format!("{}: {} has player changes and was left disabled", r.id, off_target.display()));
                continue;
            }
            if off_target.exists() {
                dst_root = off;
            } else if r.kind == ModKind::Eml && !dst_root.join(&r.id).exists()
                && crate::engine_mods::server_sf_eml_folder(&server).is_none()
            {
                // without ShroudForge, kiln-eml runs both mods/ and kiln/eml/mods: update an existing copy in place
                for alt_root in roots(&server, ModKind::Eml)? {
                    let alt = alt_root.join(&r.id);
                    if alt.is_dir() && (read_marker(&alt).is_some_and(|m| m.library.kind == ModKind::Eml)
                        || crate::engine_mods::folder_is(ModKind::Eml, &alt))
                    {
                        dst_root = alt_root;
                        break;
                    }
                }
            }
        }
        crate::engine_mods::refuse_symlink_path(&server, &dst_root)?;
        std::fs::create_dir_all(&dst_root).map_err(crate::util::io_at(&dst_root, "creating"))?;
        if !folder_ok(&r.id) {
            return Err(Error::invalid(format!("mod id {:?} cannot be a folder name", r.id)));
        }
        let target = dst_root.join(&r.id);
        crate::engine_mods::refuse_symlink_path(&server, &target)?;
        let marker = read_marker(&target);
        let player = if is_server_engine(r.kind) && target.exists() { engine_player_files(&server, &target, r.kind, &copies, Some(dirs))? } else { None };
        if target.exists() && (marker.as_ref().is_none_or(|m| m.library.kind != r.kind || m.library.id != r.id)
            || (is_server_engine(r.kind) && player.is_none())) {
            conflicts.push(format!("{}: {} exists and was not put there by the launcher", r.id, target.display()));
            continue;
        }
        if marker.as_ref().is_some_and(|m| m.library == *r) {
            continue;  // unchanged
        }
        let src = crate::library::path_of(dirs, r)?;
        crate::engine_mods::refuse_symlink_path(&dirs.root, &src)?;
        let staging = crate::library::TempDir::new(&dst_root, "kiln-sync")?;
        let tmp = staging.path().join("new");
        let output = {
            // A background cook of this Library entry may move `assets/cooked` aside while running;
            // hold it off strictly over hashing and copying the Library folder.
            let _asked = crate::give_way::ask(&dirs.root);
            let output = crate::library::own_output(&src, &rec)?.unwrap_or_default();
            if !crate::library::matches_import(&src, &rec, &output)? {
                return Err(Error::new(ErrorCode::HashMismatch, format!("library entry {} {} changed on disk", r.id, r.version)));
            }
            // a Kiln mod without its cook outputs: the server's are made by a cook on the server (kiln cook --game <server>),
            // and kiln.assets there loads only what such a cook made (docs/kiln/modding/cooking.md)
            if r.kind == ModKind::Kiln { crate::library::copy_kiln_mod_tree(&src, &tmp)?; } else { crate::library::copy_mod_tree(&src, &tmp)?; }
            if !crate::library::matches_import(&tmp, &rec, &output)? {
                let _ = std::fs::remove_dir_all(&tmp);
                return Err(Error::new(ErrorCode::HashMismatch, "library mod changed while copying"));
            }
            output
        };
        if r.kind == ModKind::ShroudForge {
            if target.exists() {
                // settings the old copy cannot show are not thrown away: that copy stays, the others go on
                let old = match crate::shroudforge::read_mod(&target) {
                    Ok(m) => m,
                    Err(e) => {
                        conflicts.push(format!("{}: {} was left as it is: its ShroudForge settings cannot be read ({})", r.id, target.display(), e.message));
                        continue;
                    }
                };
                for setting in old.settings {
                    // Removed settings are allowed; a value the new version refuses keeps its default (as activation does)
                    let Some(default) = crate::shroudforge::read_mod(&tmp)?.settings.into_iter().find(|s| s.key == setting.key).map(|s| s.value) else { continue };
                    match crate::shroudforge::set_setting(&tmp, &setting.key, &setting.value) {
                        Ok(_) => {}
                        Err(e) if e.code == ErrorCode::InvalidArgument => progress.report(None, &format!(
                            "{}: the setting {} was {}, which version {} does not accept ({}); it starts with that version's default {default}",
                            r.id, setting.key, setting.value, r.version, e.message)),
                        Err(e) => return Err(e),
                    }
                }
            }
            let file = tmp.join("extended.mod.json");
            let text = crate::manifest::read_text(&file)?;
            let body = crate::jsonc::set_value(&text, &crate::jsonc::split_path("enabled"), &serde_json::json!(true))?;
            crate::util::write_atomic(&file, body.as_bytes())?;
        } else if r.kind == ModKind::Eml
            && crate::engine_mods::server_sf_eml_folder(&server).is_some_and(|sf| crate::winpath::same_folder(&dst_root, &sf))
        {
            // ShroudForge runs EML mods in its mods folder only when extended.mod.json says enabled: true.
            // Write it before computing the signature so the copy stays owned by the launcher.
            crate::shroudforge::set_enabled(&tmp, true)?;
        }
        let was_disabled = target.join(DISABLED).exists() || (!is_server_engine(r.kind) && !target.exists() && off_now(r));
        if was_disabled {
            std::fs::write(tmp.join(DISABLED), b"")?;
        }
        let m = SourceMarker { format: 1, library: r.clone(), synced: crate::util::now_rfc3339(), by: format!("kiln-launcher {}", crate::version()) };
        crate::util::write_json_atomic(&tmp.join(MARKER), &m)?;
        let signature = if is_server_engine(r.kind) {
            let mut files = payload_files(&tmp, r.kind)?;
            // Output copied from the Library stays the mod's output when it grows in this copy.
            files.retain(|rel, _| !output.contains(rel));
            Some(files)
        } else { None };
        // what the mod wrote into its old copy (or what was kept when it was removed) goes into the new one
        let kept_at = crate::engine_mods::kept_dir(&server, r.kind, &r.id);
        let carry = match player {
            Some(entries) => Some(crate::engine_mods::Carry { from: &target, entries, from_kept: false }),
            None if is_server_engine(r.kind) && !target.exists() => crate::engine_mods::kept_carry(&server, &kept_at, r.kind)?,
            None => None,
        };
        let done = match &carry {
            Some(c) => Some(crate::engine_mods::carry_in(&server, r.kind, &r.id, c, &tmp)?),
            None => None,
        };
        let existed = target.exists();
        let old = staging.path().join("old");
        if existed { std::fs::rename(&target, &old).map_err(crate::util::io_at(&target, "parking"))?; }
        if let Err(error) = std::fs::rename(&tmp, &target).map_err(crate::util::io_at(&target, "placing")) {
            if existed && let Err(e) = std::fs::rename(&old, &target) {
                return Err(crate::engine_mods::preserve_recovery(staging, crate::util::io_at(&target, "restoring old mod")(e)));
            }
            return Err(error);
        }
        if is_server_engine(r.kind) {
            let files = signature.expect("engine payload checked before publication");
            let payload = crate::hash::sha256_hex(&serde_json::to_vec(&files)?);
            copies.insert(target.clone(), EngineCopy { library: r.clone(), payload, files: Some(files) });
            // A failed switch write must roll the new folder back just like a failed receipt.
            let switch = if r.kind == ModKind::Emf && !crate::winpath::same_folder(&dst_root, &crate::engine_mods::server_disabled_root(ModKind::Emf, &server)) {
                crate::emf_content::ensure_server_enabled(&server, &target, &r.id)
            } else { Ok(None) };
            if let Ok(Some(said)) = &switch { progress.report(None, said); }
            if let Err(error) = switch.and_then(|_| save_engine_copies(&server, &copies)) {
                if let Err(e) = std::fs::rename(&target, &tmp) {
                    return Err(crate::engine_mods::preserve_recovery(staging, crate::util::io_at(&target, "rolling back new mod")(e)));
                }
                if existed && let Err(e) = std::fs::rename(&old, &target) {
                    return Err(crate::engine_mods::preserve_recovery(staging, crate::util::io_at(&target, "restoring old mod")(e)));
                }
                return Err(error);
            }
        }
        if let (Some(c), Some(done)) = (&carry, &done)
            && let Some(said) = crate::engine_mods::carried(&server, r.kind, &r.id, c, done, &target)? {
            progress.report(None, &said);
        }
        if r.kind == ModKind::Kiln && !was_disabled {
            if existed { op(&live, "mod_reload", "id", &r.id, progress) } else { op(&live, "mod_load", "folder", &r.id, progress) }
        }
    }
    // If step 2 installed or updated a ShroudForge mod, move any previously-synced EML mods from kiln/eml/mods into
    // ShroudForge's folder now so they load on the next start (only while the server is stopped; rented plans do it in ops).
    if !engine_busy && !is_rented {
        reconcile_eml_locked(Some(dirs), &server, &mut copies, progress)?;
    }
    let answered = live.is_some();
    if let Some(c) = live {
        c.shutdown();
    }
    if !conflicts.is_empty() {
        return Err(Error::new(ErrorCode::Conflict, format!("{} mod(s) were left alone: {}", conflicts.len(), conflicts.join("; "))).with_detail(serde_json::json!(conflicts)));
    }
    progress.report(Some(1.0), "synced");
    Ok((mods_of(instance)?, answered))
}

/// (0.2.0-dev.32.25) What [`sync`] would take off for `mods`, nothing changed: the launcher's copies (a folder with its
/// marker, a `.kiln` package its receipt lists, on or switched off, an engine copy the launcher owns) of ids the list
/// does not have; copies put there by hand and the loader's folder are not among them. Each: its path and kind.
/// [`super::manage::exact`] takes them off into the launcher's backups instead of deleting them.
pub(super) fn exact_removals(dirs: &DataDirs, server: &Path, mods: &[LibraryRef], copies: &EngineCopies) -> Result<Vec<(PathBuf, ModKind)>> {
    let mut out = Vec::new();
    for kind in server_kinds() {
        let mut places = roots(server, kind)?;
        if is_server_engine(kind) || kind == ModKind::Kiln {
            places.push(crate::engine_mods::server_disabled_root(kind, server));
        }
        for place in &places { crate::engine_mods::refuse_symlink_path(server, place)?; }
        let mut found: Vec<PathBuf> = places.iter().filter_map(|p| std::fs::read_dir(p).ok()).flat_map(|rd| rd.flatten()).map(|e| e.path()).collect();
        found.sort();
        for d in found {
            if loader_folder(server, &d) { continue; }
            if kind == ModKind::Kiln && package_file(&d) {
                if let Some(owner) = package_owner(copies, &d) && !mods.iter().any(|r| r.kind == kind && r.id == owner.id) {
                    out.push((d, kind));
                }
                continue;
            }
            if kind == ModKind::Kiln && !d.starts_with(&places[0]) { continue; } // disabled root holds package files only
            let Some(m) = read_marker(&d) else { continue };
            if m.library.kind != kind || mods.iter().any(|x| x.kind == kind && x.id == m.library.id) { continue; }
            if is_server_engine(kind) && engine_player_files(server, &d, kind, copies, Some(dirs))?.is_none() { continue; }
            if !out.iter().any(|(p, _)| crate::winpath::same_folder(p, &d)) {
                out.push((d, kind));
            }
        }
    }
    Ok(out)
}

/// Removes one mod folder `d` of `kind`: a synced engine copy's player files (`player`) are kept first
/// (engine_mods::keep_player_files) and its receipt entry goes with it; a running server unloads a Kiln mod first.
#[allow(clippy::too_many_arguments)]
fn remove_one(server: &Path, d: &Path, kind: ModKind, id: &str, player: &[String], copies: &mut EngineCopies,
              live: &Option<crate::admin::client::AdminClient>, progress: &mut dyn Progress) -> Result<()> {
    if kind == ModKind::Kiln && package_file(d) {
        if live.is_some() && d.parent() == Some(root(server, kind)?.as_path()) && !folder_wins(server, id) { op(live, "mod_unload", "id", id, progress); }
        std::fs::remove_file(d)?;
        copies.remove(d);
        return save_engine_copies(server, copies);
    }
    if let Some(said) = crate::engine_mods::keep_player_files(server, d, kind, id, player)? {
        progress.report(None, &said);
    }
    if kind == ModKind::Kiln {
        op(live, "mod_unload", "id", id, progress);
    }
    if is_server_engine(kind) {
        let parked = d.with_file_name(format!(".kiln-remove-{}", crate::hash::hex(&crate::util::random_bytes::<6>()?)));
        std::fs::rename(d, &parked).map_err(crate::util::io_at(d, "removing"))?;
        if copies.remove(d).is_some()
            && let Err(error) = save_engine_copies(server, copies)
        {
            let _ = std::fs::rename(&parked, d);
            return Err(error);
        }
        std::fs::remove_dir_all(&parked).map_err(crate::util::io_at(&parked, "deleting"))?;
    } else {
        std::fs::remove_dir_all(d).map_err(crate::util::io_at(d, "deleting"))?;
    }
    Ok(())
}

/// (0.2.0-dev.31.33, rented servers) Removes one mod folder, whoever put it there: `folder` under kiln/mods or
/// kiln/native, or in an engine's folder or its switched-off folder. A synced engine copy keeps its player files as
/// [`sync`]'s removal does. Refused: the Enshwick loader's folder, a folder Kiln's own receipt lists (it goes with
/// Kiln), and a running server's engine mods. The rented-server flow calls it on its mirror, after the backup is
/// planned: a folder put there by hand is removed only where a copy of it is kept.
pub fn remove_folder(dirs: &DataDirs, instance: &ServerInstance, folder: &str, progress: &mut dyn Progress) -> Result<Vec<ServerMod>> {
    if !folder_ok(folder) && !hand_placed_ok(folder) {
        return Err(Error::invalid(format!("{folder:?} is not a mod folder name")));
    }
    let server = instance.local_dir()?.to_path_buf();
    let _lock = server_library_lock(&server)?;
    let mut copies = engine_copies(&server)?;
    let mut found: Vec<(PathBuf, ModKind)> = Vec::new();
    for kind in server_kinds() {
        let mut places = roots(&server, kind)?;
        if is_server_engine(kind) || kind == ModKind::Kiln {
            places.push(crate::engine_mods::server_disabled_root(kind, &server));
        }
        for place in places {
            let d = place.join(folder);
            crate::engine_mods::refuse_symlink_path(&server, &d)?;
            if kind == ModKind::Kiln && package_file(&d) { found.push((d, kind)); continue; }
            if (kind == ModKind::Kiln && place != root(&server, kind)?) || !d.is_dir() || loader_folder(&server, &d) {
                continue;
            }
            let ours = !is_server_engine(kind) || read_marker(&d).is_some_and(|m| m.library.kind == kind) || crate::engine_mods::folder_is(kind, &d);
            if ours && !found.iter().any(|(p, _)| crate::winpath::same_folder(p, &d)) {
                found.push((d, kind));
            }
        }
    }
    if found.len() > 1 {
        return Err(Error::new(ErrorCode::Conflict, format!("more than one mod has the folder {folder}")));
    }
    let Some((d, kind)) = found.pop() else { return Err(Error::not_found(format!("no mod folder {folder}"))) };
    if loader_folder(&server, &d) {
        return Err(Error::new(ErrorCode::Refused, "mods/enshwick is the loader's own folder"));
    }
    let rel = d.strip_prefix(&server).unwrap_or(&d).components().map(|c| c.as_os_str().to_string_lossy()).collect::<Vec<_>>().join("/");
    if let Some(r) = crate::install::read_receipt(&server)?
        && r.files.iter().any(|f| f.path.eq_ignore_ascii_case(&rel) || f.path.to_ascii_lowercase().starts_with(&format!("{}/", rel.to_ascii_lowercase())))
    {
        return Err(Error::new(ErrorCode::Refused, format!("{rel} is part of Kiln: it is updated and removed with Kiln")));
    }
    if is_server_engine(kind) {
        refuse_running_engine(super::run::pid_for_change(instance)?.is_some() || engine_running(&server)?)?;
        if kind == ModKind::Emf { guard_emf(kind, owned_engine(&server, &d, kind, &copies)?, folder)?; }
    }
    let (id, player) = match read_marker(&d) {
        _ if kind == ModKind::Kiln && package_file(&d) => (crate::mod_package::manifest(&d).map(|m| m.id).unwrap_or_else(|_| folder.into()), Vec::new()),
        Some(m) if is_server_engine(kind) => (m.library.id.clone(), engine_player_files(&server, &d, kind, &copies, Some(dirs))?.unwrap_or_default()),
        Some(m) => (m.library.id.clone(), Vec::new()),
        None if kind == ModKind::Kiln => (crate::manifest::read_kiln(&d).map(|m| m.id).unwrap_or_else(|_| folder.to_string()), Vec::new()),
        None => (folder.to_string(), Vec::new()),
    };
    refuse_admin_mod(kind, &id, &d, false)?;
    let live = admin(instance);
    progress.report(None, &format!("removing {rel}"));
    let r = remove_one(&server, &d, kind, &id, &player, &mut copies, &live, progress);
    if let Some(c) = live {
        c.shutdown();
    }
    r?;
    mods(instance)
}

/// An engine mod: moved between the engine's folder and `kiln/disabled/<kind>/` (a folder the launcher synced, or
/// one the engine's folder holds for that kind). For EML, switching off checks both `kiln/eml/mods` and ShroudForge's
/// folder; switching on places it into the current [`root`].
fn engine_switch_candidates(server: &Path, folder: &str, enabled: bool) -> Result<Vec<(PathBuf, PathBuf, ModKind)>> {
    let mut candidates: Vec<(PathBuf, PathBuf, ModKind)> = Vec::new();
    for kind in server_kinds().filter(|k| is_server_engine(*k)) {
        let off_root = crate::engine_mods::server_disabled_root(kind, server);
        let pairs: Vec<(PathBuf, PathBuf)> = if enabled {
            let Ok(on_root) = root(server, kind) else { continue };
            vec![(off_root.join(folder), on_root.join(folder))]
        } else {
            let Ok(on_roots) = roots(server, kind) else { continue };
            on_roots.into_iter().map(|r| (r.join(folder), off_root.join(folder))).collect()
        };
        for (from, to) in pairs {
            if loader_folder(server, &from) || loader_folder(server, &to) { continue; }
            crate::engine_mods::refuse_symlink_path(server, &from)?;
            crate::engine_mods::refuse_symlink_path(server, &to)?;
            if from.is_dir()
                && (read_marker(&from).is_some_and(|m| m.library.kind == kind) || crate::engine_mods::folder_is(kind, &from))
                && !candidates.iter().any(|(p, _, _)| crate::winpath::same_folder(p, &from))
            {
                candidates.push((from, to, kind));
            }
        }
    }
    Ok(candidates)
}

/// Ensures `extended.mod.json` in a launcher-owned EML copy `dir` says `"enabled": true` for ShroudForge, without
/// overwriting a player-added `extended.mod.json`. Returns `Ok(Some(prev))` when the file was created (`None`) or
/// modified (`Some(old_bytes)`) so the caller can roll back if saving `server-library.json` fails.
fn ensure_sf_eml_enabled_in_copy(dirs: Option<&DataDirs>, server: &Path, dir: &Path, saved: &mut EngineCopy)
    -> Result<Option<Option<Vec<u8>>>>
{
    let ext = dir.join("extended.mod.json");
    crate::engine_mods::refuse_symlink_path(server, &ext)?;
    // Reconstruct legacy receipt file list from Library when available so we don't mix player-added files into `files`.
    let files_map = match &saved.files {
        Some(f) => Some(f.clone()),
        None => dirs.and_then(|d| crate::library::path_of(d, &saved.library).ok())
            .filter(|lib| lib.is_dir())
            .and_then(|lib| payload_files(&lib, ModKind::Eml).ok())
            .filter(|f| serde_json::to_vec(f).ok().is_some_and(|b| crate::hash::sha256_hex(&b) == saved.payload)),
    };
    let ext_exists = ext.is_file();
    let player_added_ext = ext_exists && files_map.as_ref().is_some_and(|f| !f.contains_key("extended.mod.json"));
    if player_added_ext {
        return Ok(None);
    }
    if ext_exists && crate::shroudforge::read_mod(dir).is_ok_and(|m| m.enabled) {
        return Ok(None);
    }
    let prev = if ext_exists { Some(std::fs::read(&ext).map_err(crate::util::io_at(&ext, "reading"))?) } else { None };
    crate::shroudforge::set_enabled(dir, true)?;
    let ext_hash = normalized_sf_ext_hash(&ext)?;
    if let Some(mut files) = files_map {
        files.insert("extended.mod.json".into(), ext_hash);
        saved.payload = crate::hash::sha256_hex(&serde_json::to_vec(&files)?);
        saved.files = Some(files);
    } else {
        saved.payload = payload(dir, ModKind::Eml)?;
    }
    Ok(Some(prev))
}

fn rollback_ext(dir: &Path, prev: Option<Option<Vec<u8>>>) {
    let Some(prev) = prev else { return };
    let ext = dir.join("extended.mod.json");
    match prev {
        Some(bytes) => { let _ = crate::util::write_atomic(&ext, &bytes); }
        None => { let _ = std::fs::remove_file(&ext); }
    }
}

/// Moves a mod folder across filesystems if needed (same-device rename first; copy+flush+remove fallback).
fn move_dir_safe(from: &Path, to: &Path) -> Result<()> {
    if let Some(p) = to.parent() {
        std::fs::create_dir_all(p).map_err(crate::util::io_at(p, "creating"))?;
    }
    match std::fs::rename(from, to) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::CrossesDevices => {
            crate::util::copy_tree(from, to).and_then(|_| crate::durable::flush_contents(to)).inspect_err(|_| {
                let _ = std::fs::remove_dir_all(to);
            })?;
            if let Err(e) = std::fs::remove_dir_all(from) {
                let _ = std::fs::remove_dir_all(to);
                return Err(crate::util::io_at(from, "removing")(e));
            }
            Ok(())
        }
        Err(e) => Err(crate::util::io_at(from, "moving")(e)),
    }
}

/// Moves launcher-owned EML mods still sitting in `kiln/eml/mods/` into ShroudForge's mods folder when ShroudForge
/// runs EML mods on `server`, and ensures launcher-owned EML mods already in ShroudForge's folder are switched on.
/// Never moves a hand-placed or player-modified folder, and never overwrites an existing destination folder; per-folder
/// I/O errors roll back and report a note instead of aborting the caller.
pub(crate) fn reconcile_eml_for_shroudforge(dirs: Option<&DataDirs>, server: &Path) -> Result<Vec<String>> {
    let Some(sf_mods) = crate::engine_mods::server_sf_eml_folder(server) else { return Ok(Vec::new()) };
    let eml_dir = server.join("kiln/eml/mods");
    if !eml_dir.is_dir() && !sf_mods.is_dir() {
        return Ok(Vec::new());
    }
    let _lock = server_library_lock(server)?;
    let mut copies = engine_copies(server)?;
    let mut noop = crate::task::NoProgress;
    reconcile_eml_locked(dirs, server, &mut copies, &mut noop)
}

fn reconcile_eml_locked(dirs: Option<&DataDirs>, server: &Path, copies: &mut EngineCopies, progress: &mut dyn Progress) -> Result<Vec<String>> {
    let Some(sf_mods) = crate::engine_mods::server_sf_eml_folder(server) else { return Ok(Vec::new()) };
    let eml_dir = server.join("kiln/eml/mods");
    let mut notes = Vec::new();
    let mut report_note = |line: String| {
        progress.report(None, &line);
        notes.push(line);
    };
    if !crate::winpath::same_folder(&eml_dir, &sf_mods) && eml_dir.is_dir() {
        if let Err(e) = crate::engine_mods::refuse_symlink_path(server, &eml_dir)
            .and_then(|_| crate::engine_mods::refuse_symlink_path(server, &sf_mods))
        {
            report_note(format!("Could not check EML mod folders for ShroudForge ({}).", e.message));
            return Ok(notes);
        }
        for from in kind_dirs(server, &eml_dir, ModKind::Eml) {
            let Some(folder) = from.file_name().and_then(|n| n.to_str()).map(str::to_owned) else { continue };
            let owned_player = match engine_player_files(server, &from, ModKind::Eml, copies, dirs) {
                Ok(p) => p,
                Err(e) => {
                    report_note(format!("{folder}: left in {} ({}).", rel_of(server, &from), e.message));
                    continue;
                }
            };
            if owned_player.is_none() {
                report_note(format!("{folder}: left in {} because it was placed by hand or changed on the server; while ShroudForge runs here, \
                    move it to {} and set \"enabled\": true in extended.mod.json so it loads.",
                    rel_of(server, &from), rel_of(server, &sf_mods.join(&folder))));
                continue;
            }
            let to = sf_mods.join(&folder);
            if let Err(e) = crate::engine_mods::refuse_symlink_path(server, &to) {
                report_note(format!("{folder}: left in {} ({}).", rel_of(server, &from), e.message));
                continue;
            }
            if loader_folder(server, &to) || to.exists() {
                report_note(format!("{folder}: left in {} because {} already exists; remove or move the duplicate so ShroudForge loads the right copy.",
                    rel_of(server, &from), rel_of(server, &to)));
                continue;
            }
            let Some(mut saved) = copies.remove(&from) else { continue };
            let orig = saved.clone();
            if let Err(e) = move_dir_safe(&from, &to) {
                copies.insert(from.clone(), orig);
                report_note(format!("{folder}: could not move from {} to {} ({}); left in {}.",
                    rel_of(server, &from), rel_of(server, &to), e.message, rel_of(server, &from)));
                continue;
            }
            let prev_ext = match ensure_sf_eml_enabled_in_copy(dirs, server, &to, &mut saved) {
                Ok(p) => p,
                Err(e) => {
                    let _ = move_dir_safe(&to, &from);
                    copies.insert(from.clone(), orig);
                    report_note(format!("{folder}: could not enable in {} ({}); left in {}.",
                        rel_of(server, &to), e.message, rel_of(server, &from)));
                    continue;
                }
            };
            copies.insert(to.clone(), saved);
            if let Err(error) = save_engine_copies(server, copies) {
                rollback_ext(&to, prev_ext);
                let _ = move_dir_safe(&to, &from);
                copies.remove(&to);
                copies.insert(from.clone(), orig);
                report_note(format!("{folder}: could not update server mod receipt after moving to {} ({}); left in {}.",
                    rel_of(server, &to), error.message, rel_of(server, &from)));
                continue;
            }
            let active = crate::shroudforge::read_mod(&to).is_ok_and(|m| m.enabled);
            let line = if active {
                format!("{folder}: moved from {} to {} so ShroudForge runs it.", rel_of(server, &from), rel_of(server, &to))
            } else {
                format!("{folder}: moved from {} to {}, but its extended.mod.json is switched off and was left as it is.",
                    rel_of(server, &from), rel_of(server, &to))
            };
            report_note(line);
        }
    }
    // Launcher-owned EML copies already in ShroudForge's mods folder (e.g. updated while ShroudForge was off):
    // ensure extended.mod.json says enabled: true when ShroudForge runs again.
    if sf_mods.is_dir() && crate::engine_mods::refuse_symlink_path(server, &sf_mods).is_ok() {
        for dir in kind_dirs(server, &sf_mods, ModKind::Eml) {
            let Some(folder) = dir.file_name().and_then(|n| n.to_str()).map(str::to_owned) else { continue };
            let Ok(Some(_)) = engine_player_files(server, &dir, ModKind::Eml, copies, dirs) else { continue };
            let Some(mut saved) = copies.get(&dir).cloned() else { continue };
            let orig = saved.clone();
            match ensure_sf_eml_enabled_in_copy(dirs, server, &dir, &mut saved) {
                Ok(Some(prev_ext)) => {
                    copies.insert(dir.clone(), saved);
                    if let Err(error) = save_engine_copies(server, copies) {
                        rollback_ext(&dir, Some(prev_ext));
                        copies.insert(dir.clone(), orig);
                        report_note(format!("{folder}: could not switch on in {} ({}).", rel_of(server, &dir), error.message));
                    } else {
                        report_note(format!("{folder}: switched on in {} so ShroudForge runs it.", rel_of(server, &dir)));
                    }
                }
                Ok(None) => {}
                Err(e) => report_note(format!("{folder}: could not switch on in {} ({}).", rel_of(server, &dir), e.message)),
            }
        }
    }
    Ok(notes)
}

fn set_engine_enabled(server: &Path, folder: &str, enabled: bool, running: bool, reconcile: bool) -> Result<()> {
    refuse_running_engine(running || engine_running(server)?)?;
    let _lock = server_library_lock(server)?;
    let mut copies = engine_copies(server)?;
    let mut candidates = engine_switch_candidates(server, folder, enabled)?;
    if candidates.len() > 1 {
        let same_kind = candidates.iter().all(|(_, _, k)| *k == candidates[0].2);
        let msg = if same_kind {
            let paths: Vec<String> = candidates.iter().map(|(from, _, _)| rel_of(server, from)).collect();
            format!("{folder} exists in more than one folder ({}); remove or move the duplicate copy first", paths.join(", "))
        } else {
            format!("more than one engine has a mod folder {folder}")
        };
        return Err(Error::new(ErrorCode::Conflict, msg));
    }
    let Some((from, to, kind)) = candidates.pop() else { return Err(Error::not_found(format!("no mod folder {folder} to switch"))); };
    if to.exists() { return Err(Error::new(ErrorCode::Conflict, format!("{} exists already", to.display()))); }
    let owned = owned_engine(server, &from, kind, &copies)?;
    guard_emf(kind, owned, folder)?;
    if enabled && kind == ModKind::Emf && let Some(other) = emf_collision(server, folder, &from)? {
        return Err(Error::new(ErrorCode::Conflict, format!("{folder} is already in {}", other.display())));
    }
    if enabled && kind == ModKind::Emf {
        let _ = crate::emf_content::ensure_server_enabled(server, &from, folder)?;
    }
    if let Some(p) = to.parent() { std::fs::create_dir_all(p).map_err(crate::util::io_at(p, "creating"))?; }
    std::fs::rename(&from, &to).map_err(crate::util::io_at(&from, "moving"))?;
    if owned {
        let mut saved = copies.remove(&from).expect("owned entry");
        let orig = saved.clone();
        let prev_ext = if enabled && kind == ModKind::Eml
            && crate::engine_mods::server_sf_eml_folder(server).is_some_and(|sf| to.parent().is_some_and(|p| crate::winpath::same_folder(p, &sf)))
        {
            match ensure_sf_eml_enabled_in_copy(None, server, &to, &mut saved) {
                Ok(p) => p,
                Err(error) => {
                    let _ = std::fs::rename(&to, &from);
                    copies.insert(from, orig);
                    return Err(error);
                }
            }
        } else { None };
        copies.insert(to.clone(), saved);
        if let Err(error) = save_engine_copies(server, &copies) {
            rollback_ext(&to, prev_ext);
            let _ = std::fs::rename(&to, &from);
            copies.remove(&to);
            copies.insert(from, orig);
            return Err(error);
        }
    }
    // Switching on a ShroudForge mod may make ShroudForge run EML mods on this server: move launcher-owned EML copies.
    if reconcile {
        let mut noop = crate::task::NoProgress;
        let _ = reconcile_eml_locked(None, server, &mut copies, &mut noop)?;
    }
    Ok(())
}

fn mods_of(instance: &ServerInstance) -> Result<Vec<ServerMod>> {
    mods(instance)
}

/// Kiln's own admin mod (`kiln-admin`): Kiln.Admin serves the launcher's live pages and the update ops; it comes and goes
/// with Kiln, never on its own (0.2.0-dev.32.25: refused here too, not only on the page). `enabled`: the switch.
pub(super) fn refuse_admin_mod(kind: ModKind, id: &str, path: &Path, switching: bool) -> Result<()> {
    let named = |n: &str| n.eq_ignore_ascii_case(super::manage::ADMIN_ID);
    let file = path.file_name().and_then(|n| n.to_str()).unwrap_or("");
    if kind == ModKind::Kiln && (named(id) || named(file) || named(file.trim_end_matches(".kiln"))) {
        let what = if switching { "switched off" } else { "removed" };
        return Err(Error::new(ErrorCode::Refused, format!(
            "Kiln.Admin can't be {what}: it is part of Kiln. It runs the launcher's live pages (players, console, configs) and Kiln's updates on \
             this server, and it is installed and updated with Kiln.")));
    }
    Ok(())
}

/// `.disabled` on (enabled false) or off. Works for any folder under kiln/mods or kiln/native (an empty marker file;
/// other tools toggle it the same way). The server sees it at its next start (or a mod_load/mod_unload). Kiln.Admin
/// can't be switched off ([`refuse_admin_mod`]).
pub fn set_enabled(instance: &ServerInstance, folder: &str, enabled: bool) -> Result<()> {
    if !folder_ok(folder) && !hand_placed_ok(folder) {
        return Err(Error::invalid(format!("{folder:?} is not a mod folder name")));
    }
    let server = instance.local_dir()?;
    if !enabled {
        let on = server.join("kiln/mods").join(folder);
        let id = if crate::mod_package::is_package(&on) { crate::mod_package::manifest(&on).ok().map(|m| m.id) }
            else { crate::manifest::read_kiln(&on).ok().map(|m| m.id) };
        if on.exists() { refuse_admin_mod(ModKind::Kiln, id.as_deref().unwrap_or(folder), &on, true)?; }
    }
    let mut core: Vec<_> = [server.join("kiln/mods").join(folder), server.join("kiln/native").join(folder)].into_iter().filter(|d| d.is_dir()).collect();
    if crate::mod_package::is_package(Path::new(folder)) {
        let _lock = server_library_lock(server)?;
        let (from, on) = package_target(server, folder)?;
        if package_file(&from) {
            if !core.is_empty() || !engine_switch_candidates(server, folder, enabled)?.is_empty() {
                return Err(Error::new(ErrorCode::Conflict, format!("more than one kind has a mod named {folder}")));
            }
            if on == enabled { return Ok(()); }
            let dir = if enabled { root(server, ModKind::Kiln)? } else { crate::engine_mods::server_disabled_root(ModKind::Kiln, server) };
            let to = dir.join(folder);
            let mut copies = engine_copies(server)?;
            std::fs::create_dir_all(dir)?;
            std::fs::rename(&from, &to)?;
            if let Some(c) = copies.remove(&from) {
                copies.insert(to.clone(), c);
                if let Err(e) = save_engine_copies(server, &copies) { std::fs::rename(to, from)?; return Err(e); }
            }
            return Ok(());
        }
    }
    if core.len() > 1 || (!core.is_empty() && !engine_switch_candidates(server, folder, enabled)?.is_empty()) {
        return Err(Error::new(ErrorCode::Conflict, format!("more than one kind has a mod folder {folder}")));
    }
    let Some(dir) = core.pop() else {
        return set_engine_enabled(
            server,
            folder,
            enabled,
            super::run::pid_for_change(instance)?.is_some(),
            instance.runner != super::instance::ServerRunner::Rented,
        );
    };
    let flag = dir.join(DISABLED);
    if enabled {
        if flag.exists() {
            std::fs::remove_file(&flag).map_err(crate::util::io_at(&flag, "deleting"))?;
        }
    } else {
        std::fs::write(&flag, b"").map_err(crate::util::io_at(&flag, "writing"))?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn enshwick_loader_is_protected_even_with_a_forged_source_marker_and_receipt() {
        let temp = crate::library::TempDir::new(&std::env::temp_dir(), "enshwick-loader-guard").unwrap();
        let server = temp.path().join("server");
        let dirs = DataDirs::at(temp.path().join("data"));
        let instance: ServerInstance = serde_json::from_value(serde_json::json!({
            "id": "t", "name": "t", "kind": "local", "dir": server,
            "port": 27140, "queryPort": 27140, "wine": null, "policy": "any",
            "source": "launcher", "remote": null
        })).unwrap();
        let mut copies = EngineCopies::new();
        for id in ["enshwick", "ENSHWICK", "enshwick."] {
            let dir = server.join("mods").join(id);
            std::fs::create_dir_all(&dir).unwrap();
            std::fs::write(dir.join("loader.dll"), b"loader: preserve me").unwrap();
            let reference = LibraryRef { kind: ModKind::Enshwick, id: id.into(), version: "1.0.0".into(), hash: format!("kdh1:{}", "a".repeat(64)) };
            crate::util::write_json_atomic(&dir.join(MARKER), &SourceMarker {
                format: 1, library: reference.clone(), synced: "now".into(), by: "forged".into()
            }).unwrap();
            copies.insert(dir.clone(), EngineCopy { library: reference, payload: payload(&dir, ModKind::Enshwick).unwrap(), files: None });
            assert!(engine_switch_candidates(&server, id, false).unwrap().is_empty());
            assert!(!mods(&instance).unwrap().iter().any(|m| m.folder == id));
        }
        save_engine_copies(&server, &copies).unwrap();
        // Even an authentic-looking old receipt must never authorize removal of the loader.
        sync(&dirs, &instance, &[], &mut crate::task::NoProgress).unwrap();
        for id in ["enshwick", "ENSHWICK", "enshwick."] {
            assert_eq!(std::fs::read(server.join("mods").join(id).join("loader.dll")).unwrap(), b"loader: preserve me");
        }
        // Import checks are not a trust boundary: callers can construct library references directly.
        for id in ["enshwick", "enshwick."] {
            let reference = LibraryRef { kind: ModKind::Enshwick, id: id.into(), version: "1.0.0".into(), hash: format!("kdh1:{}", "a".repeat(64)) };
            assert_eq!(sync(&dirs, &instance, &[reference], &mut crate::task::NoProgress).unwrap_err().code, ErrorCode::Refused);
        }
        // A different engine's isolated root is not the Enshwick loader.
        assert!(!loader_folder(&server, &server.join("ember/mods/enshwick")));
        assert!(!loader_folder(&server, &server.join("kiln/mods/enshwick")));
    }

    #[test]
    fn external_xhl_requires_receipt_based_profile_placement_not_legacy_direct_sync() {
        let err = root(Path::new("server"), ModKind::Xhl).unwrap_err();
        assert_eq!(err.code, ErrorCode::Unsupported);
        assert!(err.message.contains("activate a profile") && err.message.contains("XHL-Core separately"));
        assert!(!server_kinds().any(|k| k == ModKind::Xhl));
    }

    #[test]
    fn a_kiln_mods_steam_messages_opt_in_reaches_the_server_mod_list_and_is_written_only_when_true() {
        let temp = crate::library::TempDir::new(&std::env::temp_dir(), "server-mods-steam").unwrap();
        let server = temp.path().join("server");
        let instance: ServerInstance = serde_json::from_value(serde_json::json!({
            "id": "t", "name": "t", "kind": "local", "dir": server,
            "port": 27140, "queryPort": 27140, "wine": null, "policy": "any",
            "source": "launcher", "remote": null
        })).unwrap();
        for (folder, extra) in [("talker", ",\n  \"steamMessages\": true"), ("quiet", ",\n  \"steamMessages\": false"), ("plain", "")] {
            let dir = server.join("kiln/mods").join(folder);
            std::fs::create_dir_all(&dir).unwrap();
            std::fs::write(dir.join("kiln.mod.json"), format!(
                "{{\n  \"id\": \"{folder}\",\n  \"version\": \"1.0.0\",\n  \"apiVersion\": \"0.2\",\n  \"entryAssembly\": \"M.dll\"{extra}\n}}\n")).unwrap();
        }
        let listed = mods(&instance).unwrap();
        let of = |f: &str| listed.iter().find(|m| m.folder == f).unwrap_or_else(|| panic!("{f} listed: {listed:?}"));
        assert!(of("talker").steam_messages);
        assert!(!of("quiet").steam_messages && !of("plain").steam_messages);
        // additive JSON: the key is there only for the mod that opts in, so an older launcher reads the list as before
        assert_eq!(serde_json::to_value(of("talker")).unwrap()["steamMessages"], serde_json::json!(true));
        for f in ["quiet", "plain"] {
            assert!(serde_json::to_value(of(f)).unwrap().get("steamMessages").is_none(), "{f}");
        }
        // and a list written before the key existed still reads
        let old: ServerMod = serde_json::from_value(serde_json::json!({
            "id": "a", "version": null, "folder": "a", "enabled": true, "source": null, "clients": null, "state": null
        })).unwrap();
        assert!(!old.steam_messages);
    }

    #[test]
    fn engine_disk_changes_require_a_stopped_server() {
        assert_eq!(refuse_running_engine(true).unwrap_err().code, ErrorCode::GameRunning);
        refuse_running_engine(false).unwrap();
    }

    #[test]
    fn engine_disk_changes_also_guard_a_colocated_client() {
        for running_exe in ["enshrouded.exe", "enshrouded_server.exe"] {
            let running = engine_running_with(|exe| Ok(exe == running_exe)).unwrap();
            assert_eq!(refuse_running_engine(running).unwrap_err().code, ErrorCode::GameRunning);
        }
        assert!(engine_running_with(|_| Err(Error::invalid("query failed"))).is_err());
    }

    #[test]
    fn hot_adding_kiln_mod_while_server_runs_does_not_move_eml_mods() {
        let temp = crate::library::TempDir::new(&std::env::temp_dir(), "running-hot-add").unwrap();
        let dirs = DataDirs::at(temp.path().join("data"));
        let server = temp.path().join("server");
        std::fs::create_dir_all(server.join("kiln/plugins/shroudforge")).unwrap();
        std::fs::write(server.join("kiln/plugins/kiln-shroudforge.dll"), b"sf").unwrap();
        std::fs::write(server.join("kiln/plugins/shroudforge/shroudforge-runtime.dll"), b"rt").unwrap();
        let instance: ServerInstance = serde_json::from_value(serde_json::json!({
            "id": "t", "name": "t", "kind": "local", "dir": server,
            "port": 27140, "queryPort": 27140, "wine": null, "policy": "any",
            "source": "launcher", "remote": null
        })).unwrap();
        let eml_src = temp.path().join("src/stacks");
        std::fs::create_dir_all(eml_src.join("src")).unwrap();
        std::fs::write(eml_src.join("mod.json"), br#"{"id":"stacks","name":"Stacks","version":"1.0.0"}"#).unwrap();
        std::fs::write(eml_src.join("src/mod.lua"), b"return {}").unwrap();
        let eml = crate::library::import(&dirs, &[eml_src], &mut crate::task::NoProgress).unwrap().imported.pop().unwrap();
        sync_add(&dirs, &instance, &[eml], &mut crate::task::NoProgress).unwrap();
        assert!(server.join("kiln/eml/mods/stacks/mod.json").is_file());
        std::fs::create_dir_all(server.join("shroudforge")).unwrap();
        std::fs::write(server.join("shroudforge/state.json"), br#"{"assets":{"status":"applied"}}"#).unwrap();

        let kiln_src = temp.path().join("src/hot");
        std::fs::create_dir_all(&kiln_src).unwrap();
        std::fs::write(kiln_src.join("kiln.mod.json"), br#"{"id":"hot","name":"Hot","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Hot.dll"}"#).unwrap();
        std::fs::write(kiln_src.join("Hot.dll"), b"dll").unwrap();
        let kiln_mod = crate::library::import(&dirs, &[kiln_src], &mut crate::task::NoProgress).unwrap().imported.pop().unwrap();

        let (listed, _) = sync_impl_with(&dirs, &instance, &[kiln_mod], false, &[], true, &mut crate::task::NoProgress).unwrap();
        assert!(listed.iter().any(|m| m.id == "hot"), "{listed:?}");
        assert!(server.join("kiln/eml/mods/stacks/mod.json").is_file(), "EML mod must not move while server runs");
        assert!(!server.join("mods/stacks").exists());
    }
}

#[cfg(all(test, not(windows)))]
#[test]
fn process_table_unknown_stops_changes() {
    crate::proc::without_table(|g| {
        let error = engine_running(&g.path).err().expect("the game could still be running");
        assert_eq!(error.code, crate::ErrorCode::ConsentRequired);
    });
}
