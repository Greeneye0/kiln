//! The server's mods as the planner reads a profile: what is there, in which version, and the Kiln that loads it.

use super::{profile_id, Host};
use crate::game::{GameInstall, GameKind, PathMode, Platform};
use crate::library::LibraryRef;
use crate::manifest::{Clients, ModKind, RunSide, Side};
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod, ProfileMods};
use crate::server::instance::ServerRunner;
use crate::server::manage::ADMIN_ID;
use crate::updates::apply::env::{self, Runtime};
use crate::Result;
use serde_json::Value;

/// One mod on the server.
#[derive(Debug, Clone)]
pub(super) struct Installed {
    pub kind: ModKind,
    pub id: String,
    /// Its folder or package file under the kind's mods folder.
    pub folder: String,
    pub enabled: bool,
    pub version: String,
    /// The Library entry it is. `hash` is empty when the Library has none of that version.
    pub from: LibraryRef,
    /// Somebody put it there; the launcher did not.
    pub by_hand: bool,
    /// Its own files there say that players need something for it too (never known for a server over SSH).
    pub players: bool,
    /// What it does to characters when players join, from its files there (empty for a server over SSH).
    pub effects: crate::server::effects::ModEffects,
}

/// What is on the server now.
pub(super) struct Here {
    /// The mods, as a profile the planner reads.
    pub profile: Profile,
    pub mods: Vec<Installed>,
    /// Kiln's own mods there: a dependency on one is met, and none is ever updated here.
    pub kilns: Vec<(ModKind, String, String)>,
}

impl Here {
    pub(super) fn find(&self, kind: ModKind, id: &str) -> Option<&Installed> {
        self.mods.iter().find(|m| m.kind == kind && m.id == id)
    }

    pub(super) fn ids(&self) -> Vec<String> {
        self.mods.iter().map(|m| m.id.clone()).collect()
    }

    /// The server as the game the fit is judged against: the Kiln on it, never the launcher's own or a player's.
    pub(super) fn runtime(&self, dirs: &DataDirs, host: &dyn Host) -> Vec<Runtime> {
        let instance = host.instance();
        let game = GameInstall {
            id: self.profile.id.clone(),
            kind: GameKind::Server,
            path: instance.local_dir().map(Into::into).unwrap_or_default(),
            exe: crate::game::SERVER_EXE.into(),
            app_id: crate::SERVER_APP_ID,
            library: None,
            platform: if cfg!(windows) { Platform::Windows } else { Platform::Wine },
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Native,
            source: "manual".into(),
        };
        // (a rented server's copy here holds the receipt, not the files it lists; one over SSH says its version)
        let version = match instance.runner {
            ServerRunner::Rented => crate::install::read_receipt(&game.path).ok().flatten().map(|r| r.runtime.version),
            _ if instance.local_dir().is_err() => host.admin().ok().and_then(|a| a.kiln()),
            _ => None,
        };
        let kiln = match version {
            Some(v) => crate::bundle::find(dirs, &v).ok().and_then(|b| crate::bundle::read(&b.file).ok()?.api).map(|api| (v, api)),
            None if instance.local_dir().is_ok() => env::installed_kiln(dirs, &game),
            None => None,
        };
        vec![Runtime { game, side: RunSide::Server, kiln }]
    }
}

/// The mods of the server that updates are about: not Kiln.Admin or anything else of Kiln's own, and not a copy that
/// does not load.
pub(super) fn read(dirs: &DataDirs, host: &dyn Host) -> Result<Here> {
    let library = crate::library::list(dirs, None)?;
    let known = |kind: ModKind, id: &str, version: &str| {
        let hash = library.iter().filter(|e| e.kind == kind && e.id == id).flat_map(|e| &e.versions)
            .find(|v| v.version == version).map(|v| v.hash.clone()).unwrap_or_default();
        LibraryRef { kind, id: id.to_string(), version: version.to_string(), hash }
    };
    let instance = host.instance();
    let mut mods: Vec<Installed> = Vec::new();
    let mut kilns = Vec::new();
    if let Ok(server) = instance.local_dir() {
        for m in crate::server::control::mods(instance)? {
            let kind = m.kind.unwrap_or(ModKind::Kiln);
            let path = m.path.as_ref().map(|p| server.join(p));
            if m.folder_conflict {
                continue;
            }
            let Some(version) = m.version.clone().or_else(|| m.source.as_ref().map(|s| s.version.clone())) else { continue };
            if (kind == ModKind::Kiln && m.id == ADMIN_ID)
                || path.is_some_and(|p| crate::server::manage::kiln_owned(server, kind, &m.id, &p).is_ok_and(|why| why.is_some()))
            {
                kilns.push((kind, m.id, version));
                continue;
            }
            let from = m.source.clone().unwrap_or_else(|| known(kind, &m.id, &version));
            let players = m.side != Some(Side::Client) && m.clients.is_some_and(|c| c != Clients::None);
            mods.push(Installed { kind, id: m.id, folder: m.folder, enabled: m.enabled, version, from, by_hand: m.source.is_none(), players, effects: m.effects });
        }
    } else {
        // over SSH only Kiln.Admin knows: its staged-update units are the mods it can change
        let list = host.admin()?.call("update_list", serde_json::json!({})).map_err(super::host::refused)?;
        for u in list.get("units").and_then(Value::as_array).into_iter().flatten() {
            let text = |v: &Value| v.as_str().filter(|s| !s.is_empty()).map(str::to_string);
            let (Some(id), Some(folder), Some(version)) = (text(&u["id"]), text(&u["folder"]), text(&u["current"]["version"])) else { continue };
            if u["kind"] != "mod" {
                continue;
            }
            if id == ADMIN_ID {
                kilns.push((ModKind::Kiln, id, version));
                continue;
            }
            let from = known(ModKind::Kiln, &id, &version);
            let enabled = u["enabled"] != Value::Bool(false);
            mods.push(Installed { kind: ModKind::Kiln, id, folder, enabled, version, from, by_hand: false, players: false, effects: Default::default() });
        }
    }
    // one entry per mod: the copy that is on
    mods.sort_by_key(|m| !m.enabled);
    let mut lists = ProfileMods::default();
    let mut kept: Vec<Installed> = Vec::new();
    for m in mods {
        if kept.iter().any(|k| k.kind == m.kind && k.id == m.id) {
            continue;
        }
        lists.list_mut(m.kind).push(ProfileMod { id: m.id.clone(), version: m.version.clone(), hash: m.from.hash.clone(), enabled: m.enabled });
        kept.push(m);
    }
    for (kind, id, version) in &kilns {
        lists.list_mut(*kind).push(ProfileMod { id: id.clone(), version: version.clone(), hash: String::new(), enabled: true });
    }
    let profile = Profile {
        format: 1,
        id: profile_id(&instance.id),
        name: instance.name.clone(),
        created: String::new(),
        updated: String::new(),
        generation: 0,
        notes: String::new(),
        mods: lists,
        dropins: Vec::new(),
        dropins_engines: false,
        data_dir: Default::default(),
        server: None,
        late: Vec::new(),
        mod_sets: Vec::new(),
        isolated_saves: false,
        companion_opt_outs: Vec::new(),
    };
    Ok(Here { profile, mods: kept, kilns })
}
