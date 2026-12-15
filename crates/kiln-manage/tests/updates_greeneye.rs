//! Greeneye `mod.json` update declarations: author-declared GitHub and Nexus sources,
//! package selection, update import retaining player files, source precedence,
//! changed-source confirmation, offline behavior, malformed/generated manifests,
//! and isolation from unrelated formats sharing `mod.json`.
#![cfg(feature = "zip")]

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::{ModKind, UpdateChannel, UpdatesSpec};
use kiln_manage::net::fake::{FakeTransport, Reply};
use kiln_manage::net::Method;
use kiln_manage::nexus::api::{AppId, Client, HttpRequest, HttpResponse, HttpStream, Transport as NexusTransport};
use kiln_manage::nexus::catalog::{self, Catalog};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::profile::{self, ProfileMod};
use kiln_manage::task::NoProgress;
use kiln_manage::updates::coordinator::{self, CheckOptions, CheckReport};
use kiln_manage::updates::github::{self, GithubProvider};
use kiln_manage::updates::nexus::NexusProvider;
use kiln_manage::updates::receipt;
use kiln_manage::updates::{ModUpdateStatus, Provider, SourceOrigin, UnknownReason, UpdateState};
use serde_json::{json, Value};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

const NOW: i64 = 1_800_000_000;
const HOUR: i64 = 3600;
const DAY: i64 = 86_400;
const WMM_REPO: &str = "Greeneye0/worst-map-mod-enshrouded";

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    static N: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let n = N.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
    let p = Path::new(env!("CARGO_TARGET_TMPDIR")).join(format!("updates-greeneye-{tag}-{}-{n}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p.canonicalize().unwrap_or(p))
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn zip_of(entries: &[(String, Vec<u8>)], out: &Path) {
    let mut w = zip::ZipWriter::new(std::fs::File::create(out).unwrap());
    for (name, data) in entries {
        w.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        w.write_all(data).unwrap();
    }
    w.finish().unwrap();
}

fn wmm_entries(prefix: &str, version: &str, extra_json: &str, with_linux_helper: bool) -> Vec<(String, Vec<u8>)> {
    let mod_json = format!(
        r#"{{
    "id": "unlock-map-markers",
    "name": "The Worst Map Mod",
    "version": "{version}",
    "dll": "unlock-map-markers.dll",
    "side": "client",
    "api": 2,
    "description": "In game map markers and a minimap.",
    "author": "GreeneyeDS"{extra_json}
}}"#
    );
    let mut v = vec![
        (format!("{prefix}dbgcore.dll"), build_test_dll(&["MiniDumpWriteDump"], b"Greeneye Loader 1.2.2")),
        (format!("{prefix}README.txt"), b"IN GAME MAP MARKERS AND MINI MAP - THE WORST MAP MOD".to_vec()),
        (format!("{prefix}greeneye/unlock-map-markers/mod.json"), mod_json.into_bytes()),
        (
            format!("{prefix}greeneye/unlock-map-markers/unlock-map-markers.dll"),
            build_test_dll(&["GreeneyeModHot", "GreeneyeModStart"], version.as_bytes()),
        ),
        (format!("{prefix}greeneye/unlock-map-markers/veins.bin"), format!("veins {version}").into_bytes()),
        (format!("{prefix}greeneye/unlock-map-markers/ground.bin"), format!("ground {version}").into_bytes()),
        (format!("{prefix}greeneye/unlock-map-markers/hd/mat_1.png"), b"png".to_vec()),
    ];
    if with_linux_helper {
        v.push((format!("{prefix}greeneye/linux/LINUX.txt"), b"Linux notes".to_vec()));
        v.push((format!("{prefix}greeneye/linux/dinput8-chain.ini.example"), b"[chain]\ndbgcore.dll\n".to_vec()));
    }
    v
}

fn greeneye_mod_entries(prefix: &str, id: &str, name: &str, version: &str, extra_json: &str) -> Vec<(String, Vec<u8>)> {
    let mod_json = format!(
        r#"{{
    "id": "{id}",
    "name": "{name}",
    "version": "{version}",
    "dll": "{id}.dll",
    "side": "client",
    "api": 2{extra_json}
}}"#
    );
    vec![
        (format!("{prefix}greeneye/{id}/mod.json"), mod_json.into_bytes()),
        (
            format!("{prefix}greeneye/{id}/{id}.dll"),
            build_test_dll(&["GreeneyeModStart"], format!("{id}-{version}").as_bytes()),
        ),
    ]
}

fn game_install(t: &Path) -> GameInstall {
    let game = t.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    #[cfg(unix)]
    {
        let pfx = t.join("pfx");
        std::fs::create_dir_all(pfx.join("dosdevices")).unwrap();
        std::os::unix::fs::symlink("/", pfx.join("dosdevices/z:")).unwrap();
        GameInstall {
            id: "g-ge-upd".into(),
            kind: GameKind::Client,
            path: game,
            exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: Some(pfx),
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Z,
            source: "manual".into(),
        }
    }
    #[cfg(windows)]
    {
        GameInstall {
            id: "g-ge-upd".into(),
            kind: GameKind::Client,
            path: game,
            exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID,
            library: None,
            platform: Platform::Windows,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Native,
            source: "manual".into(),
        }
    }
}

fn pm(r: &LibraryRef, enabled: bool) -> ProfileMod {
    ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled }
}

fn activate_greeneye(dirs: &DataDirs, g: &GameInstall, pid: &str, mods: Vec<ProfileMod>) {
    let mut p = profile::get(dirs, pid).unwrap();
    p.mods.greeneye = mods;
    profile::save(dirs, &p).unwrap();
    profile::activate(dirs, pid, g).unwrap();
}

fn list_url(repo: &str) -> String {
    format!("https://api.github.com/repos/{repo}/releases?per_page=100&page=1")
}

fn opts(now: i64, offline: bool) -> CheckOptions {
    CheckOptions { offline, refresh: false, automatic: false, now, api_version: "0.2.62".into() }
}

fn status_of<'a>(r: &'a CheckReport, kind: ModKind, id: &str) -> &'a ModUpdateStatus {
    r.mods
        .iter()
        .find(|m| m.library_ref.kind == kind && m.library_ref.id == id)
        .unwrap_or_else(|| panic!("no status for {}/{id}: {:?}", kind.as_str(), r.mods))
}

fn github_release(id: u64, tag: &str, draft: bool, prerelease: bool, assets: &[Value]) -> Value {
    json!({
        "id": id,
        "tag_name": tag,
        "draft": draft,
        "prerelease": prerelease,
        "assets": assets,
    })
}

fn github_asset(id: u64, name: &str, path: &Path) -> Value {
    let (sha, size) = kiln_manage::hash::sha256_file(path).unwrap();
    json!({
        "id": id,
        "name": name,
        "size": size,
        "digest": format!("sha256:{sha}"),
    })
}

#[derive(Default)]
struct MockNexus {
    versions: Mutex<Value>,
    requests: Mutex<Vec<String>>,
}

impl NexusTransport for MockNexus {
    fn send(&self, req: &HttpRequest) -> kiln_manage::Result<HttpResponse> {
        self.requests.lock().unwrap().push(req.url.clone());
        let body = json!({ "data": { "versions": self.versions.lock().unwrap().clone() } });
        Ok(HttpResponse {
            status: 200,
            headers: vec![("content-type".into(), "application/json".into())],
            body: serde_json::to_vec(&body).unwrap(),
        })
    }
    fn open(&self, _: &str, _: &[(String, String)]) -> kiln_manage::Result<HttpStream> {
        panic!("an update check opened a download")
    }
}

#[test]
fn greeneye_github_update_check_selects_newer_zip_and_import_preserves_player_files() {
    let t = tmp("wmm-flow");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_install(&t.0);

    let updates = format!(r#", "updates": {{"provider": "github", "repository": "{WMM_REPO}"}}"#);
    let zip71 = t.0.join("worst-map-mod-1.3.71.zip");
    zip_of(&wmm_entries("", "1.3.71", &updates, true), &zip71);
    let zip72 = t.0.join("worst-map-mod-1.3.72.zip");
    zip_of(&wmm_entries("", "1.3.72", &updates, true), &zip72);
    let (sha72, _) = kiln_manage::hash::sha256_file(&zip72).unwrap();

    // Import v1.3.71 (including greeneye/linux/ helper folder from f2b8680e0): only one Greeneye mod is imported.
    let rep71 = library::import(&dirs, std::slice::from_ref(&zip71), &mut NoProgress).unwrap();
    assert_eq!(rep71.imported.len(), 1, "{rep71:?}");
    assert!(rep71.skipped.is_empty(), "{rep71:?}");
    let r71 = rep71.imported[0].clone();
    assert_eq!((r71.kind, r71.id.as_str(), r71.version.as_str()), (ModKind::Greeneye, "unlock-map-markers", "1.3.71"));

    // Activate v1.3.71 and simulate player settings/logs written in <game>/greeneye/unlock-map-markers/.
    let pid = profile::create(&dirs, "Map", None).unwrap().id;
    activate_greeneye(&dirs, &g, &pid, vec![pm(&r71, true)]);
    let placed = g.path.join("greeneye/unlock-map-markers");
    put(&placed, "minimap_config.ini", b"[MinimapV2]\nZoom=4\n");
    put(&placed, "looted_chests.ini", b"[world]\nchest42=1\n");
    put(&placed, "unlock_map_markers.log", b"loaded 1.3.71\n");

    // Enumerate real update targets and check the authored source.
    let targets = coordinator::targets(&dirs).unwrap();
    assert_eq!(targets.len(), 1);
    let wmm_target = &targets[0];
    assert_eq!(wmm_target.library_ref, r71);
    assert_eq!(
        wmm_target.authored,
        Some(UpdatesSpec::Github {
            repository: WMM_REPO.into(),
            tag_pattern: "v{version}".into(),
            asset: None,
            channel: UpdateChannel::Stable,
        })
    );

    // Synthetic GitHub release list: draft and prerelease ignored; v1.3.72 with its ZIP selected.
    let releases = Value::Array(vec![
        github_release(100, "v1.4.0", true, false, &[github_asset(1001, "worst-map-mod-1.4.0.zip", &zip72)]),
        github_release(101, "v1.3.73-rc.1", false, true, &[github_asset(1011, "worst-map-mod-1.3.73-rc.1.zip", &zip72)]),
        github_release(
            102,
            "v1.3.72",
            false,
            false,
            &[
                json!({"id": 1020, "name": "SHA256SUMS.txt", "size": 128}),
                github_asset(1021, "worst-map-mod-1.3.72.zip", &zip72),
            ],
        ),
        github_release(103, "v1.3.71", false, false, &[github_asset(1031, "worst-map-mod-1.3.71.zip", &zip71)]),
    ])
    .to_string();
    let fake = FakeTransport::new();
    fake.reply(Method::Get, &list_url(WMM_REPO), Reply::json(200, &releases));
    let gh = GithubProvider::new(&dirs, &fake, &github::user_agent());

    let report = coordinator::check(&dirs, &[&gh], &opts(NOW, false), &mut NoProgress).unwrap();
    let s = status_of(&report, ModKind::Greeneye, "unlock-map-markers");
    assert_eq!((s.state, s.installed_version.as_str(), s.candidate_version.as_deref()), (UpdateState::Available, "1.3.71", Some("1.3.72")));
    let src = s.source.as_ref().expect("authored source present");
    assert_eq!((src.provider, src.destination.as_str(), src.origin), (Provider::Github, WMM_REPO, SourceOrigin::Manifest));
    let cid = s.candidate_identity.as_ref().expect("selected candidate asset");
    assert_eq!(cid.asset_name.as_deref(), Some("worst-map-mod-1.3.72.zip"));
    assert_eq!(cid.artifact_sha256.as_deref(), Some(sha72.as_str()));
    assert_eq!(s.page_url.as_deref(), Some("https://github.com/Greeneye0/worst-map-mod-enshrouded/releases/tag/v1.3.72"));
    assert!(fake.unexpected().is_empty() && fake.unused().is_empty());

    // The check must never import the ZIP by itself.
    let lib_before = library::list(&dirs, Some(ModKind::Greeneye)).unwrap();
    assert_eq!(lib_before[0].versions.len(), 1);

    // Import the selected v1.3.72 ZIP and verify identity, version, and retained player files.
    let rep72 = library::import(&dirs, std::slice::from_ref(&zip72), &mut NoProgress).unwrap();
    assert_eq!(rep72.imported.len(), 1, "{rep72:?}");
    let r72 = rep72.imported[0].clone();
    assert_eq!((r72.kind, r72.id.as_str(), r72.version.as_str()), (ModKind::Greeneye, "unlock-map-markers", "1.3.72"));
    assert_ne!(r72.hash, r71.hash);

    activate_greeneye(&dirs, &g, &pid, vec![pm(&r72, true)]);
    assert!(std::fs::read_to_string(placed.join("mod.json")).unwrap().contains("1.3.72"));
    assert_eq!(
        std::fs::read(placed.join("unlock-map-markers.dll")).unwrap(),
        std::fs::read(library::path_of(&dirs, &r72).unwrap().join("unlock-map-markers.dll")).unwrap()
    );
    assert_eq!(std::fs::read_to_string(placed.join("minimap_config.ini")).unwrap(), "[MinimapV2]\nZoom=4\n");
    assert_eq!(std::fs::read_to_string(placed.join("looted_chests.ini")).unwrap(), "[world]\nchest42=1\n");
    assert_eq!(std::fs::read_to_string(placed.join("unlock_map_markers.log")).unwrap(), "loaded 1.3.71\n");

    // Offline check after importing the matching v1.3.72 ZIP now reads Current with zero requests.
    let offline_report = coordinator::check(&dirs, &[&gh], &opts(NOW + 60, true), &mut NoProgress).unwrap();
    let s2 = status_of(&offline_report, ModKind::Greeneye, "unlock-map-markers");
    assert_eq!((s2.state, s2.installed_version.as_str(), s2.candidate_version.as_deref()), (UpdateState::Current, "1.3.72", Some("1.3.72")));
    assert_eq!(fake.requests().len(), 1);
}

#[test]
fn wrapped_zip_asset_template_and_neighboring_greeneye_mods_stay_independent() {
    let t = tmp("wrapped-neighbor");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game_install(&t.0);

    // Wrapped ZIP declaring explicit asset template (needed when a release ships multiple ZIPs, e.g. main + HD addon).
    let wmm_updates = format!(r#", "updates": {{"provider": "github", "repository": "{WMM_REPO}", "asset": "worst-map-{{version}}.zip"}}"#);
    let wmm71 = t.0.join("wrapped-wmm-1.3.71.zip");
    zip_of(&wmm_entries("The Worst Map Mod 1.3.71/", "1.3.71", &wmm_updates, false), &wmm71);
    let wmm72 = t.0.join("worst-map-1.3.72.zip");
    zip_of(&wmm_entries("The Worst Map Mod 1.3.72/", "1.3.72", &wmm_updates, false), &wmm72);
    let addon_zip = t.0.join("worst-map-hd-1.3.72.zip");
    zip_of(&[("greeneye/unlock-map-markers/hdworld.pak".into(), b"hd".to_vec())], &addon_zip);

    // Neighboring Greeneye mod with a different repository, tagPattern and prerelease channel.
    let find_repo = "Greeneye0/find-enshrouded";
    let find_updates = format!(
        r#", "updates": {{"provider": "github", "repository": "{find_repo}", "tagPattern": "find-v{{version}}", "channel": "prerelease"}}"#
    );
    let find_zip = t.0.join("find-1.4.0.zip");
    zip_of(&greeneye_mod_entries("Find 1.4.0/", "find", "Find", "1.4.0", &find_updates), &find_zip);

    // Third neighboring Greeneye mod with no updates declaration (only a homepage).
    let qd_zip = t.0.join("quick-deposit-1.2.0.zip");
    zip_of(
        &greeneye_mod_entries("", "quick-deposit", "Quick Deposit", "1.2.0", r#", "homepage": "https://github.com/Greeneye0/quick-deposit""#),
        &qd_zip,
    );

    let rep = library::import(&dirs, &[wmm71, find_zip, qd_zip], &mut NoProgress).unwrap();
    assert_eq!(rep.imported.len(), 3, "{rep:?}");
    let r_wmm71 = rep.imported.iter().find(|r| r.id == "unlock-map-markers").unwrap().clone();

    let pid = profile::create(&dirs, "Wrapped", None).unwrap().id;
    activate_greeneye(&dirs, &g, &pid, vec![pm(&r_wmm71, true)]);
    let placed = g.path.join("greeneye/unlock-map-markers");
    put(&placed, "minimap_config.ini", b"[MinimapV2]\nScale=2\n");

    let fake = FakeTransport::new();
    let wmm_releases = Value::Array(vec![github_release(
        201,
        "v1.3.72",
        false,
        false,
        &[
            github_asset(2011, "worst-map-1.3.72.zip", &wmm72),
            github_asset(2012, "worst-map-hd-1.3.72.zip", &addon_zip),
        ],
    )])
    .to_string();
    let find_releases = Value::Array(vec![github_release(
        301,
        "find-v1.5.0-rc.1",
        false,
        true,
        &[json!({"id": 3011, "name": "find-1.5.0-rc.1.zip", "size": 512})],
    )])
    .to_string();
    fake.reply(Method::Get, &list_url(WMM_REPO), Reply::json(200, &wmm_releases));
    fake.reply(Method::Get, &list_url(find_repo), Reply::json(200, &find_releases));
    let gh = GithubProvider::new(&dirs, &fake, &github::user_agent());

    let report = coordinator::check(&dirs, &[&gh], &opts(NOW, false), &mut NoProgress).unwrap();
    let s_wmm = status_of(&report, ModKind::Greeneye, "unlock-map-markers");
    assert_eq!((s_wmm.state, s_wmm.candidate_version.as_deref()), (UpdateState::Available, Some("1.3.72")));
    assert_eq!(s_wmm.candidate_identity.as_ref().unwrap().asset_name.as_deref(), Some("worst-map-1.3.72.zip"));
    assert_eq!(s_wmm.source.as_ref().unwrap().origin, SourceOrigin::Manifest);

    let s_find = status_of(&report, ModKind::Greeneye, "find");
    assert_eq!((s_find.state, s_find.candidate_version.as_deref()), (UpdateState::Available, Some("1.5.0-rc.1")));
    assert_eq!(s_find.source.as_ref().unwrap().destination, find_repo);
    assert_eq!(s_find.source.as_ref().unwrap().origin, SourceOrigin::Manifest);

    let s_qd = status_of(&report, ModKind::Greeneye, "quick-deposit");
    assert_eq!((s_qd.state, s_qd.source.as_ref()), (UpdateState::Unsupported, None));
    assert!(fake.unexpected().is_empty() && fake.unused().is_empty());

    // Import the wrapped v1.3.72 ZIP: identity/version/retained files preserved, offline check becomes Current.
    let rep72 = library::import(&dirs, std::slice::from_ref(&wmm72), &mut NoProgress).unwrap();
    let r_wmm72 = rep72.imported[0].clone();
    assert_eq!((r_wmm72.kind, r_wmm72.id.as_str(), r_wmm72.version.as_str()), (ModKind::Greeneye, "unlock-map-markers", "1.3.72"));
    activate_greeneye(&dirs, &g, &pid, vec![pm(&r_wmm72, true)]);
    assert_eq!(std::fs::read_to_string(placed.join("minimap_config.ini")).unwrap(), "[MinimapV2]\nScale=2\n");
    let after = coordinator::check(&dirs, &[&gh], &opts(NOW + 120, true), &mut NoProgress).unwrap();
    assert_eq!(status_of(&after, ModKind::Greeneye, "unlock-map-markers").state, UpdateState::Current);
}

#[test]
fn greeneye_nexus_declaration_resolves_and_checks_matching_catalog_install() {
    let t = tmp("nexus");
    let dirs = DataDirs::at(t.0.join("data"));
    let zip = t.0.join("wmm-nexus-1.3.71.zip");
    zip_of(
        &wmm_entries(
            "",
            "1.3.71",
            r#", "updates": {"provider": "nexus", "gameId": 5811, "modId": 220, "fileChainId": "90220"}"#,
            false,
        ),
        &zip,
    );
    let r = library::import(&dirs, &[zip], &mut NoProgress).unwrap().imported.remove(0);

    let targets = coordinator::targets(&dirs).unwrap();
    assert_eq!(
        targets[0].authored,
        Some(UpdatesSpec::Nexus { game_id: 5811, mod_id: 220, file_chain_id: "90220".into() })
    );

    let mock = Arc::new(MockNexus::default());
    let cat = Catalog::new(
        catalog::root_of(&dirs),
        Client::new(mock.clone(), Some("TOKEN".into()), AppId::kiln_launcher("0.0.0-test")),
    );
    let nx = NexusProvider::new(&dirs, Some(&cat));

    // Imported by hand (no Nexus catalog install record): Manifest origin, NotChecked, files page URL set.
    let rep_hand = coordinator::check(&dirs, &[&nx], &opts(NOW, true), &mut NoProgress).unwrap();
    let s_hand = status_of(&rep_hand, ModKind::Greeneye, "unlock-map-markers");
    let src = s_hand.source.as_ref().expect("nexus manifest source");
    assert_eq!((src.provider, src.destination.as_str(), src.origin), (Provider::Nexus, "enshrouded/220/90220", SourceOrigin::Manifest));
    assert_eq!((s_hand.state, s_hand.reason), (UpdateState::Unknown, Some(UnknownReason::NotChecked)));
    assert_eq!(s_hand.page_url.as_deref(), Some("https://www.nexusmods.com/enshrouded/mods/220?tab=files"));

    // With a matching catalog install record (without migrating receipts ahead of time, using check_targets to verify
    // NexusProvider against a Manifest-origin CheckItem too, then full coordinator::check where receipt wins).
    let nexus_dir = catalog::root_of(&dirs);
    std::fs::create_dir_all(&nexus_dir).unwrap();
    std::fs::write(
        nexus_dir.join("installs.json"),
        serde_json::to_vec(&json!({
            "format": 1,
            "mods": [{
                "modId": "220",
                "name": "The Worst Map Mod",
                "fileId": "90220",
                "fileName": "Main",
                "versionId": "801001",
                "versionGsid": "1001",
                "version": "1.3.71",
                "refs": [r],
                "installed": "2026-12-14T10:00:00Z",
                "source": "nxm"
            }]
        }))
        .unwrap(),
    )
    .unwrap();
    *mock.versions.lock().unwrap() = json!([
        {"id": "801001", "file": {"id": "90220", "name": "Main"}, "position": "1", "game_scoped_id": "1001",
         "name": "wmm-1.3.71.zip", "version": "1.3.71", "category": "main", "uploaded_at": "2026-12-14T00:00:00Z", "manifest_url": null},
        {"id": "801002", "file": {"id": "90220", "name": "Main"}, "position": "2", "game_scoped_id": "1002",
         "name": "wmm-1.3.72.zip", "version": "1.3.72", "category": "main", "uploaded_at": "2026-12-15T00:00:00Z", "manifest_url": null}
    ]);
    let now = kiln_manage::util::now_unix();
    let rep_nx = coordinator::check(&dirs, &[&nx], &opts(now, false), &mut NoProgress).unwrap();
    let s_nx = status_of(&rep_nx, ModKind::Greeneye, "unlock-map-markers");
    assert_eq!((s_nx.state, s_nx.candidate_version.as_deref()), (UpdateState::Available, Some("1.3.72")));
    assert_eq!(s_nx.source.as_ref().unwrap().origin, SourceOrigin::Receipt);
}

#[test]
fn malformed_missing_homepage_and_nested_greeneye_declarations_leave_mods_usable_without_requests() {
    let t = tmp("malformed");
    let dirs = DataDirs::at(t.0.join("data"));

    let cases: &[(&str, &str)] = &[
        ("no-updates", ""),
        ("null-updates", r#", "updates": null"#),
        (
            "homepage-only",
            r#", "homepage": "https://github.com/Greeneye0/worst-map-mod-enshrouded", "url": "https://github.com/Greeneye0/worst-map-mod-enshrouded", "repository": "Greeneye0/worst-map-mod-enshrouded""#,
        ),
        ("non-object", r#", "updates": "https://github.com/Greeneye0/worst-map-mod-enshrouded""#),
        ("missing-repo", r#", "updates": {"provider": "github"}"#),
        ("url-in-repo", r#", "updates": {"provider": "github", "repository": "https://github.com/Greeneye0/worst-map-mod-enshrouded"}"#),
        ("bad-tag-pattern", r#", "updates": {"provider": "github", "repository": "a/b", "tagPattern": "release"}"#),
        ("bad-asset-path", r#", "updates": {"provider": "github", "repository": "a/b", "asset": "sub/mod.zip"}"#),
        ("bad-channel", r#", "updates": {"provider": "github", "repository": "a/b", "channel": "nightly"}"#),
        ("unknown-prop", r#", "updates": {"provider": "github", "repository": "a/b", "url": "https://evil.example"}"#),
        ("unknown-provider", r#", "updates": {"provider": "gitlab", "project": "a/b"}"#),
        ("nexus-wrong-game", r#", "updates": {"provider": "nexus", "gameId": 1704, "modId": 220, "fileChainId": "90220"}"#),
        ("nexus-zero-mod", r#", "updates": {"provider": "nexus", "gameId": 5811, "modId": 0, "fileChainId": "90220"}"#),
        ("nexus-no-chain", r#", "updates": {"provider": "nexus", "gameId": 5811, "modId": 220}"#),
    ];

    let mut zips = Vec::new();
    for (id, extra) in cases {
        let zip = t.0.join(format!("{id}.zip"));
        zip_of(&greeneye_mod_entries("", id, id, "1.0.0", extra), &zip);
        zips.push(zip);
    }

    // Nested mod.json inside a subfolder must never be consulted for a root Greeneye mod without updates.
    let nested_zip = t.0.join("nested-only.zip");
    let mut nested = greeneye_mod_entries("", "nested-only", "Nested Only", "1.0.0", "");
    nested.push((
        "greeneye/nested-only/sub/mod.json".into(),
        br#"{"id":"nested-only","updates":{"provider":"github","repository":"Greeneye0/nested-only"}}"#.to_vec(),
    ));
    zip_of(&nested, &nested_zip);
    zips.push(nested_zip);

    let rep = library::import(&dirs, &zips, &mut NoProgress).unwrap();
    assert_eq!(rep.imported.len(), cases.len() + 1, "{rep:?}");
    assert!(rep.skipped.is_empty(), "{rep:?}");

    // Symlinked mod.json inside a library folder must fail closed (Unix).
    #[cfg(unix)]
    {
        let target_ref = rep.imported.iter().find(|r| r.id == "no-updates").unwrap();
        let lib_dir = library::path_of(&dirs, target_ref).unwrap();
        let outside = t.0.join("outside-mod.json");
        std::fs::write(
            &outside,
            r#"{"id":"no-updates","version":"1.0.0","updates":{"provider":"github","repository":"evil/leak"}}"#,
        )
        .unwrap();
        std::fs::remove_file(lib_dir.join("mod.json")).unwrap();
        std::os::unix::fs::symlink(&outside, lib_dir.join("mod.json")).unwrap();
    }

    let targets = coordinator::targets(&dirs).unwrap();
    assert_eq!(targets.len(), cases.len() + 1);
    for target in &targets {
        assert_eq!(target.authored, None, "unexpected authored source for {}", target.library_ref.id);
    }

    let fake = FakeTransport::offline();
    let gh = GithubProvider::new(&dirs, &fake, &github::user_agent());
    let report = coordinator::check(&dirs, &[&gh], &opts(NOW, false), &mut NoProgress).unwrap();
    for s in &report.mods {
        assert_eq!((s.state, s.source.as_ref()), (UpdateState::Unsupported, None), "{}", s.library_ref.id);
    }
    assert!(fake.requests().is_empty(), "invalid/missing declarations must make zero requests");
}

#[test]
fn generated_manifests_and_other_mod_json_formats_create_no_author_source() {
    let t = tmp("generated-and-other");
    let dirs = DataDirs::at(t.0.join("data"));

    // 1. Bare Greeneye DLL (Kiln generates mod.json with "Generated by Kiln from ...").
    let bare_dll = t.0.join("bare-greeneye.dll");
    std::fs::write(&bare_dll, build_test_dll(&["GreeneyeModStart"], b"bare")).unwrap();

    // 2. Folder with Greeneye DLL and no mod.json (Kiln generates mod.json).
    let folder_dll = t.0.join("folder-greeneye");
    put(&folder_dll, "folder-ge.dll", &build_test_dll(&["GreeneyeModStart"], b"folder"));

    // 3. Synthetic Greeneye mod.json carrying Kiln's generated description markers AND an updates block.
    let gen_with_updates = t.0.join("gen-with-updates");
    put(
        &gen_with_updates,
        "mod.json",
        br#"{
            "id": "gen-marked",
            "name": "gen-marked.dll",
            "version": "1.0.0",
            "dll": "gen-marked.dll",
            "side": "client",
            "description": "Generated by Kiln from gen-marked.dll",
            "updates": {"provider": "github", "repository": "example/gen-marked"}
        }"#,
    );
    put(&gen_with_updates, "gen-marked.dll", &build_test_dll(&["GreeneyeModStart"], b"gen"));

    let gen_colon = t.0.join("gen-colon");
    put(
        &gen_colon,
        "mod.json",
        br#"{
            "id": "gen-colon",
            "name": "gen-colon.dll",
            "version": "1.0.0",
            "dll": "gen-colon.dll",
            "side": "client",
            "description": "Generated by Kiln: synthesized package",
            "updates": {"provider": "github", "repository": "example/gen-colon"}
        }"#,
    );
    put(&gen_colon, "gen-colon.dll", &build_test_dll(&["GreeneyeModStart"], b"gencolon"));

    // 4. Unrelated formats sharing mod.json: EML, EMF, ShroudForge, SET, and Shroudtopia.
    let eml_dir = t.0.join("eml-mod");
    put(
        &eml_dir,
        "mod.json",
        br#"{
            "id": "eml-sample",
            "name": "EML Sample",
            "version": "1.0.0",
            "updates": {"provider": "github", "repository": "example/eml-sample"}
        }"#,
    );
    put(&eml_dir, "src/mod.lua", b"return {}");

    let emf_dir = t.0.join("emf-mod");
    put(
        &emf_dir,
        "mod.json",
        br#"{
            "id": "emf-sample",
            "name": "EMF Sample",
            "version": "1.0.0",
            "emf": 1,
            "dll": "emf-sample.dll",
            "updates": {"provider": "github", "repository": "example/emf-sample"}
        }"#,
    );
    put(&emf_dir, "emf-sample.dll", &build_test_dll(&["EmfInit"], b"emf"));

    let sf_dir = t.0.join("sf-mod");
    put(
        &sf_dir,
        "mod.json",
        br#"{
            "$schema": "https://bonsaibauer.github.io/shroudforge/schemas/mod.schema.json",
            "schemaVersion": 1,
            "id": "sf-sample",
            "name": "SF Sample",
            "version": "1.0.0",
            "capabilities": ["patch"],
            "updates": {"provider": "github", "repository": "example/sf-sample"}
        }"#,
    );
    put(&sf_dir, "extended.mod.json", br#"{"schemaVersion": 1, "enabled": true}"#);

    let set_dir = t.0.join("set-mod");
    put(
        &set_dir,
        "mod.json",
        br#"{
            "id": "set-sample",
            "name": "SET Sample",
            "version": "1.0.0",
            "updates": {"provider": "github", "repository": "example/set-sample"}
        }"#,
    );
    put(&set_dir, "init.lua", b"return {}");

    let st_dir = t.0.join("st-mod");
    put(
        &st_dir,
        "mod.json",
        br#"{
            "id": "st-sample",
            "name": "Shroudtopia Sample",
            "version": "1.0.0",
            "updates": {"provider": "github", "repository": "example/st-sample"}
        }"#,
    );
    put(&st_dir, "st-sample.dll", &build_test_dll(&["CreateModInstance"], b"st"));

    let rep = library::import(
        &dirs,
        &[bare_dll, folder_dll, gen_with_updates, gen_colon, eml_dir, emf_dir, sf_dir, set_dir, st_dir],
        &mut NoProgress,
    )
    .unwrap();
    assert_eq!(rep.imported.len(), 9, "{rep:?}");
    assert!(rep.skipped.is_empty(), "{rep:?}");

    // Verify all unrelated formats really imported under their own ModKinds.
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Eml && r.id == "eml-sample"));
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Emf && r.id == "emf-sample"));
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::ShroudForge && r.id == "sf-sample"));
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Set && r.id == "set-sample"));
    assert!(rep.imported.iter().any(|r| r.kind == ModKind::Shroudtopia && r.id == "st-sample"));

    let targets = coordinator::targets(&dirs).unwrap();
    assert_eq!(targets.len(), 9);
    for target in &targets {
        assert_eq!(
            target.authored, None,
            "{}/{} must not produce an authored update source",
            target.library_ref.kind.as_str(),
            target.library_ref.id
        );
    }

    let fake = FakeTransport::offline();
    let gh = GithubProvider::new(&dirs, &fake, &github::user_agent());
    let report = coordinator::check(&dirs, &[&gh], &opts(NOW, false), &mut NoProgress).unwrap();
    assert!(report.mods.iter().all(|m| m.state == UpdateState::Unsupported && m.source.is_none()));
    assert!(fake.requests().is_empty());
}

#[test]
fn precedence_manual_receipt_manifest_source_switch_confirmation_and_offline_behavior() {
    let t = tmp("precedence-conflict-offline");
    let dirs = DataDirs::at(t.0.join("data"));

    let make_zip = |id: &str, ver: &str, repo: &str| {
        let z = t.0.join(format!("{id}-{ver}.zip"));
        zip_of(
            &greeneye_mod_entries("", id, id, ver, &format!(r#", "updates": {{"provider": "github", "repository": "{repo}"}}"#)),
            &z,
        );
        z
    };
    let z_manifest = make_zip("ge-manifest", "1.0.0", "author/ge-manifest");
    let z_receipt = make_zip("ge-receipt", "1.0.0", "author/ge-receipt");
    let z_manual = make_zip("ge-manual", "1.0.0", "author/ge-manual");
    let rep = library::import(&dirs, &[z_manifest, z_receipt, z_manual], &mut NoProgress).unwrap();
    assert_eq!(rep.imported.len(), 3);
    let r_receipt = rep.imported.iter().find(|r| r.id == "ge-receipt").unwrap().clone();
    let r_manual = rep.imported.iter().find(|r| r.id == "ge-manual").unwrap().clone();

    let nexus_rec = |r: &LibraryRef, mod_id: &str, chain: &str| {
        serde_json::from_value(json!({
            "modId": mod_id, "name": r.id, "fileId": chain, "fileName": "Main",
            "versionId": "v1", "versionGsid": "1", "version": r.version, "refs": [r],
            "installed": "2026-12-14T00:00:00Z", "source": "nxm"
        }))
        .unwrap()
    };
    receipt::capture_nexus(&dirs, &nexus_rec(&r_receipt, "220", "90220")).unwrap();
    receipt::capture_nexus(&dirs, &nexus_rec(&r_manual, "221", "90221")).unwrap();
    receipt::set_manual_source(
        &dirs,
        ModKind::Greeneye,
        "ge-manual",
        &UpdatesSpec::Github {
            repository: "player/ge-manual-fork".into(),
            tag_pattern: "v{version}".into(),
            asset: None,
            channel: UpdateChannel::Stable,
        },
        false,
        NOW,
    )
    .unwrap();

    // First offline check: zero requests, exact precedence (Manual > Receipt > Manifest), NotChecked.
    let offline_net = FakeTransport::offline();
    let gh_off = GithubProvider::new(&dirs, &offline_net, &github::user_agent());
    let nx_cat = Catalog::new(
        catalog::root_of(&dirs),
        Client::new(Arc::new(MockNexus::default()), None, AppId::kiln_launcher("0.0.0-test")),
    );
    let nx = NexusProvider::new(&dirs, Some(&nx_cat));
    let r0 = coordinator::check(&dirs, &[&gh_off, &nx], &opts(NOW, true), &mut NoProgress).unwrap();
    let s_m = status_of(&r0, ModKind::Greeneye, "ge-manifest");
    assert_eq!(
        (s_m.state, s_m.reason, s_m.source.as_ref().unwrap().origin, s_m.source.as_ref().unwrap().destination.as_str()),
        (UpdateState::Unknown, Some(UnknownReason::NotChecked), SourceOrigin::Manifest, "author/ge-manifest")
    );
    let s_r = status_of(&r0, ModKind::Greeneye, "ge-receipt");
    assert_eq!(
        (s_r.source.as_ref().unwrap().provider, s_r.source.as_ref().unwrap().origin, s_r.source.as_ref().unwrap().destination.as_str()),
        (Provider::Nexus, SourceOrigin::Receipt, "enshrouded/220/90220")
    );
    let s_p = status_of(&r0, ModKind::Greeneye, "ge-manual");
    assert_eq!(
        (s_p.source.as_ref().unwrap().provider, s_p.source.as_ref().unwrap().origin, s_p.source.as_ref().unwrap().destination.as_str()),
        (Provider::Github, SourceOrigin::Manual, "player/ge-manual-fork")
    );
    assert!(offline_net.requests().is_empty());

    // Online check accepts ge-manifest's authored source (author/ge-manifest) and finds 1.1.0.
    let online = FakeTransport::new();
    online.reply(
        Method::Get,
        &list_url("author/ge-manifest"),
        Reply::json(200, &Value::Array(vec![github_release(1, "v1.1.0", false, false, &[])]).to_string()),
    );
    online.reply(
        Method::Get,
        &list_url("player/ge-manual-fork"),
        Reply::json(200, &Value::Array(vec![github_release(2, "v1.2.0", false, false, &[])]).to_string()),
    );
    let gh = GithubProvider::new(&dirs, &online, &github::user_agent());
    let r1 = coordinator::check(&dirs, &[&gh, &nx], &opts(NOW, false), &mut NoProgress).unwrap();
    assert_eq!((status_of(&r1, ModKind::Greeneye, "ge-manifest").state, status_of(&r1, ModKind::Greeneye, "ge-manifest").candidate_version.as_deref()), (UpdateState::Available, Some("1.1.0")));
    assert_eq!(status_of(&r1, ModKind::Greeneye, "ge-manual").candidate_version.as_deref(), Some("1.2.0"));

    // Offline within 24h keeps fresh Available; after 24h marks Available stale without network requests.
    let r_fresh = coordinator::check(&dirs, &[&gh_off, &nx], &opts(NOW + HOUR, true), &mut NoProgress).unwrap();
    assert_eq!((status_of(&r_fresh, ModKind::Greeneye, "ge-manifest").state, status_of(&r_fresh, ModKind::Greeneye, "ge-manifest").stale), (UpdateState::Available, false));
    let r_stale = coordinator::check(&dirs, &[&gh_off, &nx], &opts(NOW + 2 * DAY, true), &mut NoProgress).unwrap();
    assert_eq!((status_of(&r_stale, ModKind::Greeneye, "ge-manifest").state, status_of(&r_stale, ModKind::Greeneye, "ge-manifest").stale), (UpdateState::Available, true));
    assert!(offline_net.requests().is_empty());

    // Newer version of ge-manifest switches repository -> held as SourceConflict without contacting the new repo.
    let z_switch = make_zip("ge-manifest", "1.1.0", "other-owner/ge-manifest");
    library::import(&dirs, &[z_switch], &mut NoProgress).unwrap();
    let r_conflict = coordinator::check(&dirs, &[&gh, &nx], &opts(NOW + 200, false), &mut NoProgress).unwrap();
    let sc = status_of(&r_conflict, ModKind::Greeneye, "ge-manifest");
    assert_eq!((sc.state, sc.reason), (UpdateState::Unknown, Some(UnknownReason::SourceConflict)));
    assert_eq!(sc.source.as_ref().unwrap().destination, "other-owner/ge-manifest");
    assert!(online.requests().iter().all(|req| !req.url.contains("other-owner")), "unconfirmed repo must not be contacted");

    // Confirm the source switch: next check contacts other-owner/ge-manifest.
    let target = coordinator::targets(&dirs)
        .unwrap()
        .into_iter()
        .find(|x| x.library_ref.kind == ModKind::Greeneye && x.library_ref.id == "ge-manifest")
        .unwrap();
    assert_eq!(
        coordinator::confirm_source(&dirs, &target, NOW + 210).unwrap().unwrap().destination,
        "other-owner/ge-manifest"
    );
    online.reply(
        Method::Get,
        &list_url("other-owner/ge-manifest"),
        Reply::json(200, &Value::Array(vec![github_release(3, "v1.3.0", false, false, &[])]).to_string()),
    );
    let r_confirmed = coordinator::check(&dirs, &[&gh, &nx], &opts(NOW + 220, false), &mut NoProgress).unwrap();
    let s_ok = status_of(&r_confirmed, ModKind::Greeneye, "ge-manifest");
    assert_eq!((s_ok.state, s_ok.candidate_version.as_deref()), (UpdateState::Available, Some("1.3.0")));
    assert_eq!(s_ok.source.as_ref().unwrap().destination, "other-owner/ge-manifest");

    // Clearing a manual mapping that differed from the mod's receipt triggers SourceConflict until confirmed.
    assert!(receipt::clear_manual_source(&dirs, ModKind::Greeneye, "ge-manual").unwrap());
    let r_unmapped = coordinator::check(&dirs, &[&gh_off, &nx], &opts(NOW + 230, true), &mut NoProgress).unwrap();
    let s_unmapped = status_of(&r_unmapped, ModKind::Greeneye, "ge-manual");
    assert_eq!((s_unmapped.state, s_unmapped.reason), (UpdateState::Unknown, Some(UnknownReason::SourceConflict)));
    assert_eq!(
        (s_unmapped.source.as_ref().unwrap().origin, s_unmapped.source.as_ref().unwrap().destination.as_str()),
        (SourceOrigin::Receipt, "enshrouded/221/90221")
    );

    // Clearing a manual mapping that matches the mod's own mod.json source transitions smoothly to Manifest.
    let z_same = t.0.join("ge-same-1.0.0.zip");
    let mut bom_entries = greeneye_mod_entries("", "ge-same", "GE Same", "1.0.0", "");
    let bom_manifest = format!(
        "\u{feff}{{\n  \"id\": \"ge-same\",\n  \"name\": \"GE Same\",\n  \"version\": \"1.0.0\",\n  \"dll\": \"ge-same.dll\",\n  \"side\": \"client\",\n  \"api\": 2,\n  \"updates\": {{\"provider\": \"github\", \"repository\": \"author/ge-same\",}},\n}}"
    );
    bom_entries[0].1 = bom_manifest.into_bytes();
    zip_of(&bom_entries, &z_same);
    library::import(&dirs, &[z_same], &mut NoProgress).unwrap();
    receipt::set_manual_source(
        &dirs,
        ModKind::Greeneye,
        "ge-same",
        &UpdatesSpec::Github {
            repository: "Author/GE-Same".into(),
            tag_pattern: "v{version}".into(),
            asset: None,
            channel: UpdateChannel::Stable,
        },
        false,
        NOW + 235,
    )
    .unwrap();
    assert!(receipt::clear_manual_source(&dirs, ModKind::Greeneye, "ge-same").unwrap());
    online.reply(
        Method::Get,
        &list_url("author/ge-same"),
        Reply::json(200, &Value::Array(vec![github_release(4, "v0.9.0", false, false, &[])]).to_string()),
    );
    let r_same = coordinator::check(&dirs, &[&gh, &nx], &opts(NOW + 240, false), &mut NoProgress).unwrap();
    let s_same = status_of(&r_same, ModKind::Greeneye, "ge-same");
    assert_eq!((s_same.state, s_same.source.as_ref().unwrap().origin), (UpdateState::Current, SourceOrigin::Manifest));

    // A stale Current answer offline must become Unknown, never stale + Current.
    let r_same_stale = coordinator::check(&dirs, &[&gh_off, &nx], &opts(NOW + 240 + 2 * DAY, true), &mut NoProgress).unwrap();
    let s_same_stale = status_of(&r_same_stale, ModKind::Greeneye, "ge-same");
    assert_eq!((s_same_stale.state, s_same_stale.stale, s_same_stale.reason), (UpdateState::Unknown, true, Some(UnknownReason::Network)));
    assert!(online.unexpected().is_empty() && online.unused().is_empty());
}
