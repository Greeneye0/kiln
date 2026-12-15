// SPDX-License-Identifier: MIT
use super::*;
use crate::game::{GameInstall, GameKind, PathMode, Platform};
use crate::modpack::ModpackSource;
use crate::profile::Profile;
use crate::task::NoProgress;
use std::io::Write;

const SERVER: &str = include_str!("../../../../../schema/fixtures/libraries/peers/orchard.json");
const CLIENT: &str = include_str!("../../../../../schema/fixtures/libraries/peers/stall.json");
const HELPER: &str = include_str!("../../../../../schema/fixtures/libraries/peers/signs.json");

fn package(dir: &Path, manifest: &str, payload: &[u8]) -> PathBuf {
    let m = crate::manifest::parse_kiln(manifest).unwrap();
    let path = dir.join(format!("{}-{}.kiln", m.id, m.version));
    let mut zip = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
    for (name, data) in [("kiln.mod.json", manifest.as_bytes()), (m.entry_assembly.as_str(), payload)] {
        zip.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(data).unwrap();
    }
    zip.finish().unwrap();
    path
}

fn copy(from: &Path, dir: &Path) -> PathBuf {
    std::fs::create_dir_all(dir).unwrap();
    let file = dir.join(from.file_name().unwrap());
    std::fs::copy(from, &file).unwrap();
    file
}

fn instance(path: &Path) -> ServerInstance {
    serde_json::from_value(serde_json::json!({
        "id": "companion", "name": "Check", "kind": "local", "dir": path, "port": 1, "queryPort": 2,
        "policy": "ask", "source": "launcher", "runner": "windows"
    })).unwrap()
}

fn pick(dirs: &DataDirs, ids: &[&str]) {
    let picks = ids.iter().map(|id| players_pack::ModPick { id: id.to_string(), kind: ModKind::Kiln }).collect();
    players_pack::set_client_mods(dirs, "companion", picks).unwrap();
}

fn installed(dirs: &DataDirs, profile: &Profile, out: Option<PathBuf>) -> Vec<PathBuf> {
    assert_eq!(profile.mods.kiln.len(), 2);
    profile.mods.kiln.iter().map(|m| {
        assert!(m.enabled && matches!(m.id.as_str(), "stall" | "signs"));
        let r = LibraryRef { kind: ModKind::Kiln, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
        let wrapper = crate::library::path_of(dirs, &r).unwrap();
        assert_eq!(crate::hash::mod_identity(&wrapper).unwrap(), m.hash);
        let file = wrapper.join(format!("{}.kiln", m.id));
        if let Some(out) = &out { copy(&file, out); }
        file
    }).collect()
}

fn round_trip(source: &Path, output: bool) {
    let stage = sandbox().unwrap();
    let root = stage.path();
    let server = [source.join("orchard-2.0.0.kiln")];
    let client = [source.join("stall-1.1.2.kiln"), source.join("signs-1.0.0.kiln")];
    let offer = Offer::read(&server, &client).unwrap();
    let folder = root.join("folder");
    for file in server.iter().chain(&client) { copy(file, &folder.join("kiln/mods")); }
    let local = root.join("crucible");
    copy(&server[0], &local.join("kiln/mods"));
    let instance = instance(&local);
    let library = DataDirs::at(root.join("library"));
    let result = crate::library::import(&library, &client, &mut NoProgress).unwrap();
    assert_eq!(result.imported.len(), 2, "{result:?}");
    pick(&library, &["stall", "signs"]);

    // Both ordinary publication routes must fail closed, even for perfect fixture inputs.
    let why = modpack::build(&folder, &root.join("out"), "Offer", "1.0", &mut NoProgress).unwrap_err().message;
    assert!(why.contains("stall") && why.contains("wire 1"), "{why}");
    assert!(!folder.join(modpack::BUILD_RECORD).exists());
    assert!(players_pack::source(&library, &instance).err().unwrap().message.contains("stall"));
    assert!(modpack::required(&folder).is_err());

    // The private qualification path must produce a pack accepted by each existing local installer.
    let manual = DataDirs::at(root.join("manual-client"));
    let crucible = DataDirs::at(root.join("crucible-client"));
    let game = GameInstall { id: "offline".into(), kind: GameKind::Client, path: root.join("empty"), exe: "absent".into(),
        app_id: crate::CLIENT_APP_ID, library: None, platform: Platform::Windows, prefix: None, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
    offer.folder(&folder, &mut NoProgress, |p| {
        let request = modpack::ModpackInstallRequest { source: ModpackSource::Path { path: p.file.clone(), sha256: Some(p.sha256.clone()) },
            consent: true, allow_http: false, activate: Some(false) };
        let installed_pack = modpack::install(&manual, &game, &request, &mut NoProgress)?;
        assert!(installed_pack.activation.is_none() && installed_pack.backup.is_none());
        offer.recheck(&server, &installed(&manual, &installed_pack.profile, output.then(|| source.join("installed-folder"))))
    }).unwrap();
    offer.players(&library, &instance, &mut NoProgress, |p| {
        let request = pack::InstallRequest { source: ModpackSource::Path { path: p.file.clone(), sha256: Some(p.sha256.clone()) },
            consent: true, allow_http: false, name: None, optional: BTreeMap::new(), activate: Some(false) };
        let installed_pack = pack::install(&crucible, None, &request, &mut NoProgress)?;
        assert!(installed_pack.activation.is_none() && installed_pack.backup.is_none());
        offer.recheck(&server, &installed(&crucible, &installed_pack.profile, output.then(|| source.join("installed-players"))))
    }).unwrap();
    assert!(!folder.join(modpack::BUILD_RECORD).exists());
    assert!(!game.path.exists());

    let helper = folder.join("kiln/mods/signs-1.0.0.kiln");
    std::fs::remove_file(&helper).unwrap();
    assert!(offer.check_folder(&folder, &mut NoProgress).unwrap_err().message.contains("signs"));
    copy(&client[1], &folder.join("kiln/mods"));
    pick(&library, &["stall"]);
    assert!(offer.check_players(&library, &instance, &mut NoProgress).unwrap_err().message.contains("signs"));
    pick(&library, &["stall", "signs"]);
    let mut replaced = false;
    let late = offer.check_folder(&folder, &mut |f, _: &str| {
        if f == Some(1.0) {
            replaced = true;
            package(&folder.join("kiln/mods"), SERVER, b"new authority bytes");
        }
    });
    assert!(replaced && late.is_err());
    copy(&server[0], &folder.join("kiln/mods"));
    assert_eq!(offer.check_folder(&folder, &mut NoProgress).unwrap().revision, offer.revision());
    let mut changed = false;
    let stale = offer.check_players(&library, &instance, &mut |f, _: &str| {
        if f == Some(1.0) { changed = true; pick(&library, &["stall"]); }
    });
    assert!(changed && stale.is_err());
    pick(&library, &["stall", "signs"]);
    let incompatible = package(root, &CLIENT.replace("1.1.2", "2.0.0"), b"newer");
    crate::library::import(&library, &[incompatible], &mut NoProgress).unwrap();
    let why = offer.check_players(&library, &instance, &mut NoProgress).unwrap_err().message;
    assert!(why.contains("stall"), "{why}");
    assert_eq!(offer.check_folder(&folder, &mut NoProgress).unwrap().revision, offer.revision());
}

#[test]
fn both_exporters_use_one_selection_and_install_exact_client_bytes() {
    let source = sandbox().unwrap();
    package(source.path(), SERVER, b"server");
    package(source.path(), CLIENT, b"client");
    package(source.path(), HELPER, b"helper");
    round_trip(source.path(), false);
}

#[test]
#[ignore = "requires real C# archives from companions.sh"]
fn both_installed_selections_for_managed_admission() {
    round_trip(&PathBuf::from(std::env::var_os("KILN_PEER_PACKAGES").unwrap()), true);
}
