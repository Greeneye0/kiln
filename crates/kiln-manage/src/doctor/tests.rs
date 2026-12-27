//! Kiln Doctor on temp-dir fixtures (synthetic games, Steam libraries and depot manifests; no real install is read).

use super::*;
use crate::game::PathMode;
use crate::steam::{SteamFlavor, SteamRoot};

mod embervale;

const APP: u32 = crate::CLIENT_APP_ID;
const DEPOT: &str = "1203621";
const MANIFEST: &str = "5550001112223334445";

struct Fx {
    root: PathBuf,
    game: PathBuf,
    dirs: DataDirs,
    install: GameInstall,
    roots: Vec<SteamRoot>,
}

impl Drop for Fx {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

impl Fx {
    /// A Steam root holding one library with the game in it (`steamapps/common/Enshrouded`), its appmanifest and an
    /// empty depot cache.
    fn new(name: &str, platform: Platform) -> Fx {
        let root = std::env::temp_dir().join(format!("kiln-doctor-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let steam = root.join("steam");
        let game = steam.join("steamapps/common/Enshrouded");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        std::fs::create_dir_all(steam.join("depotcache")).unwrap();
        std::fs::write(
            steam.join(format!("steamapps/appmanifest_{APP}.acf")),
            format!(
                "\"AppState\"\n{{\n\t\"appid\"\t\t\"{APP}\"\n\t\"installdir\"\t\t\"Enshrouded\"\n\t\"StateFlags\"\t\t\"4\"\n\t\"buildid\"\t\t\"777\"\n\
                 \t\"InstalledDepots\"\n\t{{\n\t\t\"{DEPOT}\"\n\t\t{{\n\t\t\t\"manifest\"\t\t\"{MANIFEST}\"\n\t\t\t\"size\"\t\t\"100\"\n\t\t}}\n\t}}\n}}\n"
            ),
        )
        .unwrap();
        let install = GameInstall {
            id: format!("g-{name}"),
            kind: GameKind::Client,
            path: game.clone(),
            exe: "enshrouded.exe".into(),
            app_id: APP,
            library: Some(steam.clone()),
            platform,
            prefix: None,
            build_id: Some("777".into()),
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Native,
            source: "steam".into(),
        };
        let dirs = DataDirs::at(root.join("launcher"));
        let roots = vec![SteamRoot { path: steam.clone(), flavor: SteamFlavor::Native }];
        Fx { root, game, dirs, install, roots }
    }

    fn input(&self) -> ScanInput<'_> {
        ScanInput { dirs: &self.dirs, install: &self.install, roots: Some(&self.roots), install_state: None, steam_prefers_system32: None }
    }

    fn scan(&self) -> Scan {
        scan(&self.input())
    }

    fn finding(&self, id: &str) -> Option<DoctorFinding> {
        self.scan().findings.into_iter().find(|f| f.id == id)
    }

    fn write(&self, rel: &str, data: &[u8]) {
        let p = self.game.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    fn read(&self, rel: &str) -> String {
        std::fs::read_to_string(self.game.join(rel)).unwrap()
    }

    /// Steam's record of the game's data files: these bytes for enshrouded.kfc, `res_size` bytes for the resources.
    fn steam_lists(&self, kfc: &[u8], res_size: u64) {
        let m = depot::build_manifest(
            &[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", res_size, None), ("enshrouded.exe", 3, None)],
            false,
        );
        std::fs::write(self.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest")), m).unwrap();
    }

    fn profile_with_eml(&self) {
        self.write(
            crate::paths::game::PROFILE,
            br#"{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {"eml": [{"id": "some-eml-mod", "path": "lib/some-eml-mod", "enabled": true}]}}"#,
        );
    }
}

fn sha1_of(b: &[u8]) -> [u8; 20] {
    use sha1::{Digest, Sha1};
    let mut a = [0u8; 20];
    a.copy_from_slice(&Sha1::digest(b));
    a
}

fn no_open(uri: &str) -> Result<()> {
    panic!("nothing is opened here ({uri})")
}

fn token(f: &DoctorFinding) -> String {
    f.fix.as_ref().unwrap().token.clone()
}

// ---------------------------------------------------------------- depot manifests

#[test]
fn depot_manifest_round_trips_and_lists_files_by_key() {
    let sha = sha1_of(b"abc");
    let bytes = depot::build_manifest(&[("Enshrouded.KFC", 3, Some(sha)), ("sub\\Dir\\x.bin", 9, None)], false);
    let m = depot::parse(&bytes).unwrap();
    assert!(!m.encrypted);
    assert_eq!(m.files.get("enshrouded.kfc"), Some(&depot::Listed { size: 3, sha1: Some(sha) }));
    assert_eq!(m.files.get("sub/dir/x.bin").map(|l| l.size), Some(9));
    assert_eq!(depot::key("\\A\\B.dll"), "a/b.dll");
    let enc = depot::parse(&depot::build_manifest(&[("x", 1, None)], true)).unwrap();
    assert!(enc.encrypted);
    assert!(depot::parse(b"not a manifest").is_err());
    assert!(depot::parse(&[]).is_err());
    // a cut file is refused, never read past its end
    assert!(depot::parse(&bytes[..bytes.len() - 6]).is_err());
}

const CHIME: &str = include_str!("../../../../mods/samples/Community/Local/Chime/kiln.mod.json");

#[test]
fn library_installation_follows_the_active_profile_and_offers_read_only_advice() {
    let f = Fx::new("library-installation-advice", Platform::Proton);
    let check = || f.finding("community-libraries");
    assert!(check().is_none());
    f.write("kiln/mods/clock/kiln.mod.json", CHIME.as_bytes());
    f.write("kiln/mods/clock/Chime.dll", b"managed fixture");
    f.write("kiln/kiln.json", b"{}");
    assert_eq!(check().unwrap().args["reason"], "receipt");
    let off = r#"{"mods":{"community_libraries":false}}"#;
    f.write("kiln/kiln.json", off.as_bytes());
    let finding = check().expect("a selected drop-in needs the installed binding");
    assert_eq!(finding.args["mods"], "chime");
    assert_eq!(finding.args["reason"], "off");
    let fix = finding.fix.unwrap();
    assert_eq!(fix.kind, FixKind::Advice);
    assert!(fix.action.is_none() && !fix.undo && fix.changes.is_empty());
    assert!(fix.steps.iter().any(|s| s.contains("mods.community_libraries")));
    assert_eq!(f.read("kiln/kiln.json"), off);
    f.write("kiln/mods/clock/.disabled", b"");
    assert!(check().is_none());
    std::fs::remove_file(f.game.join("kiln/mods/clock/.disabled")).unwrap();
    f.profile_with_eml();
    assert!(check().is_none());
    let profile = |enabled: bool| f.write(crate::paths::game::PROFILE, serde_json::json!({
        "format":1,"id":"p","generation":2,"dropins":true,
        "mods":{"kiln":[{"id":"chime","path":"mods/clock","enabled":enabled}]}
    }).to_string().as_bytes());
    profile(false);
    assert!(check().is_none(), "disabled profile ids suppress matching drop-ins");
    profile(true);
    f.write("kiln/kiln.json", br#"{"mods":{"community_libraries":"yes"}}"#);
    assert_eq!(check().unwrap().args["reason"], "settings");
    f.write("kiln/kiln.json", br#"{"mods":{"community_libraries":true}}"#);
    let missing = check().unwrap();
    assert_eq!(missing.args["reason"], "receipt");
    assert!(!missing.text.contains(&f.game.display().to_string()));
    assert!(f.scan().history.is_empty());
}

#[cfg(feature = "zip")]
#[test]
fn library_installation_reads_real_packages_on_the_selected_side_only() {
    use std::io::Write;
    let mut f = Fx::new("library-archive", Platform::Proton);
    let dir = f.game.join("kiln/mods");
    std::fs::create_dir_all(&dir).unwrap();
    let mut zip = zip::ZipWriter::new(std::fs::File::create(dir.join("alarm.kiln")).unwrap());
    for (file, bytes) in [("kiln.mod.json", CHIME.as_bytes()), ("Chime.dll", &b"fixture"[..])] {
        zip.start_file(file, zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(bytes).unwrap();
    }
    drop(zip.finish().unwrap());
    assert_eq!(f.finding("community-libraries").unwrap().args["mods"], "chime");
    // Even a disabled folder reserves the package id in the host.
    f.write("kiln/mods/shadow/kiln.mod.json", CHIME.as_bytes());
    f.write("kiln/mods/shadow/Chime.dll", b"managed fixture");
    f.write("kiln/mods/shadow/.disabled", b"");
    assert!(f.finding("community-libraries").is_none());
    std::fs::remove_dir_all(dir.join("shadow")).unwrap();
    f.install.kind = GameKind::Server;
    assert!(f.finding("community-libraries").is_none());
    f.install.kind = GameKind::Client;
    f.write(crate::paths::game::PROFILE, br#"{"format":1,"id":"p","generation":1,"dropins":false,
        "mods":{"kiln":[{"id":"chime","path":"mods/alarm.kiln"}]}}"#);
    assert_eq!(f.finding("community-libraries").unwrap().args["mods"], "chime");
    f.write(crate::paths::game::PROFILE, b"{");
    assert!(f.finding("community-libraries").is_none(), "a broken profile cannot activate drop-ins");
}

#[test]
fn library_installation_distinguishes_a_hosted_client_from_a_dedicated_server_and_an_old_binding() {
    let mut f = Fx::new("library-role", Platform::Proton);
    let sky = include_str!("../../../../mods/samples/Community/Local/Skytime/kiln.mod.json");
    let map = include_bytes!("../../../../mods/samples/Community/Local/Skytime/gameFunctions.json");
    f.write("kiln/mods/sky/kiln.mod.json", sky.as_bytes());
    f.write("kiln/mods/sky/Skytime.dll", b"managed fixture");
    f.write("kiln/mods/sky/gameFunctions.json", map);
    assert_eq!(f.finding("community-libraries-dedicated").unwrap().args["reason"], "dedicated");
    f.write("kiln/kiln.json", br#"{"mods":{"hosted":false}}"#);
    assert!(f.finding("community-libraries-dedicated").is_none());
    f.install.kind = GameKind::Server;
    assert_eq!(f.finding("community-libraries").unwrap().args["reason"], "receipt");
    f.write("kiln/kiln.json", br#"{"mods":{"hosted":false,"community_libraries":false}}"#);
    assert_eq!(f.finding("community-libraries").unwrap().args["reason"], "off");
    f.install.kind = GameKind::Client;
    let fixture = CHIME.replace("0.2.63", "=0.2.63-libraries.1");
    f.write("kiln/mods/clock/kiln.mod.json", fixture.as_bytes());
    f.write("kiln/mods/clock/Chime.dll", b"managed fixture");
    let warning = f.finding("community-libraries-fixture").unwrap();
    assert_eq!(warning.args["mods"], "chime");
    assert_eq!(warning.args["reason"], "fixture");
    assert!(warning.fix.unwrap().changes.is_empty());
}

#[test]
fn library_doctor_treats_game_function_0264_as_local_not_fixture_or_dedicated() {
    let mut f = Fx::new("library-game-function", Platform::Proton);
    let orchard = include_str!("../../../../schema/fixtures/libraries/game-functions/orchard.json");
    let banner = include_str!("../../../../schema/fixtures/libraries/game-functions/banner.json");
    // Hosted client with server-side authority gameFunction: NOT dedicated-only and NOT fixture!
    f.write("kiln/mods/orchard/kiln.mod.json", orchard.as_bytes());
    f.write("kiln/mods/orchard/Orchard.dll", b"managed fixture");
    f.write("kiln/kiln.json", b"{}");
    assert!(f.finding("community-libraries-fixture").is_none());
    assert!(f.finding("community-libraries-dedicated").is_none());
    let finding = f.finding("community-libraries").expect("default-on 0.2.64 gameFunction checks the installation");
    assert_eq!(finding.args["mods"], "orchard");
    assert_eq!(finding.args["reason"], "receipt");
    f.write("kiln/kiln.json", br#"{"mods":{"community_libraries":false}}"#);
    assert_eq!(f.finding("community-libraries").unwrap().args["reason"], "off");

    // Client-side gameFunction on client: also local, never fixture/dedicated.
    std::fs::remove_dir_all(f.game.join("kiln/mods/orchard")).unwrap();
    f.write("kiln/mods/banner/kiln.mod.json", banner.as_bytes());
    f.write("kiln/mods/banner/OrchardClient.dll", b"managed fixture");
    assert!(f.finding("community-libraries-fixture").is_none());
    assert!(f.finding("community-libraries-dedicated").is_none());
    assert_eq!(f.finding("community-libraries").unwrap().args["mods"], "orchard");

    // Server install ignores client-side gameFunction.
    f.install.kind = GameKind::Server;
    assert!(f.finding("community-libraries").is_none());
}

#[test]
fn installed_depots_reads_the_appmanifest() {
    let acf = "\"AppState\"\n{\n\"appid\" \"1203620\"\n\"InstalledDepots\"\n{\n\"1203621\"\n{\n\"manifest\" \"42\"\n}\n\"1203622\"\n{\n\"manifest\" \"x9\"\n}\n}\n}\n";
    assert_eq!(depot::installed_depots(acf), vec![("1203621".to_string(), "42".to_string())]);
    assert!(depot::installed_depots("garbage {").is_empty());
}

// ---------------------------------------------------------------- game data

#[test]
fn game_data_compares_with_steams_record_and_its_clean_copy() {
    let fx = Fx::new("gamedata", Platform::Windows);
    let steam_kfc = b"steam's own header file";
    fx.steam_lists(steam_kfc, 64);
    // Steam's files in place: nothing to say
    fx.write("enshrouded.kfc", steam_kfc);
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    assert!(fx.finding("game-data-not-steam").is_none());
    // the live pair carries mods and the clean copy is Steam's: as it should be
    fx.write("enshrouded.kfc", b"modded header, longer than steam's own one");
    fx.write("enshrouded.kfc.bak", steam_kfc);
    fx.write("enshrouded.kfc_resources.bak", &[0u8; 64]);
    assert!(fx.finding("game-data-not-steam").is_none());
    // no clean copy, and the live file is not Steam's (other size)
    std::fs::remove_file(fx.game.join("enshrouded.kfc.bak")).unwrap();
    let f = fx.finding("game-data-not-steam").expect("a modded file without a clean copy");
    assert_eq!(f.level, Level::Problem);
    assert_eq!(f.args["reason"], "size");
    assert_eq!(f.args["file"], DATA_FILES[0]);
    assert_eq!(f.args["backupFile"], BACKUP_FILES[0]);
    assert!(!f.args.contains_key("what"));
    assert!(f.text.contains("enshrouded.kfc.bak is missing"), "{}", f.text);
    let fix = f.fix.as_ref().unwrap();
    assert_eq!((fix.kind, fix.action.as_deref(), fix.undo), (FixKind::Doctor, Some("steam-verify"), false));
    assert_eq!(fix.changes[0].op, ChangeOp::SteamVerify);
    assert!(fix.lines[0].contains(&format!("steam://validate/{APP}")));
    // the same size with other bytes: the SHA-1 tells
    fx.write("enshrouded.kfc", b"steam's own header filX");
    assert!(fx.finding("game-data-not-steam").is_some());
    // a clean copy that is not Steam's either
    fx.write("enshrouded.kfc.bak", b"another mod's header");
    let f = fx.finding("game-data-not-steam").unwrap();
    assert_eq!(f.args["reason"], "different");
    assert!(!f.args.contains_key("backupFile"));
    assert!(f.text.contains("is not Steam's either"), "{}", f.text);
    // a server is not compared (SteamCMD's record is not read)
    let mut server = fx.install.clone();
    server.kind = GameKind::Server;
    let input = ScanInput { install: &server, ..fx.input() };
    assert!(scan(&input).findings.iter().all(|f| f.check != Check::GameData));
}

#[test]
fn game_data_without_steams_record_says_so_and_offers_nothing() {
    let fx = Fx::new("gamedata-norecord", Platform::Windows);
    fx.write("enshrouded.kfc", b"x");
    let s = fx.scan();
    assert!(s.findings.iter().all(|f| f.check != Check::GameData));
    // an encrypted manifest (a beta branch) is no record either
    std::fs::write(fx.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest")), depot::build_manifest(&[("enshrouded.kfc", 9, None)], true))
        .unwrap();
    assert!(fx.finding("game-data-not-steam").is_none());
}

#[test]
fn steam_verify_opens_steam_waits_and_is_done_once_steams_files_are_back() {
    let fx = Fx::new("verify", Platform::Windows);
    let steam_kfc = b"steam header";
    fx.steam_lists(steam_kfc, 8);
    fx.write("enshrouded.kfc", b"modded header bytes");
    fx.write("enshrouded.kfc_resources", &[1u8; 8]);
    let f = fx.finding("game-data-not-steam").unwrap();
    // a stale token is refused before anything opens
    let err = repair(&fx.input(), &f.id, "stale", By::Launcher, &no_open).unwrap_err();
    assert_eq!(err.code, ErrorCode::Conflict);
    let opened = std::cell::RefCell::new(Vec::<String>::new());
    let open = |u: &str| -> Result<()> {
        opened.borrow_mut().push(u.to_string());
        Ok(())
    };
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &open).unwrap();
    assert_eq!(opened.borrow().as_slice(), [format!("steam://validate/{APP}")]);
    assert_eq!((rec.state, rec.action.as_str(), rec.by.as_str()), (RecordState::Waiting, "steam-verify", "launcher"));
    assert!(!rec.can_undo());
    let s = fx.scan();
    assert_eq!(s.history.len(), 1);
    assert_eq!(s.history[0].state, RecordState::Waiting, "the finding is still there");
    // Steam put its file back: the record reads as done, and nothing is written by the check
    fx.write("enshrouded.kfc", steam_kfc);
    let before = fx.read(HISTORY);
    let s = fx.scan();
    assert!(s.findings.iter().all(|f| f.id != "game-data-not-steam"));
    assert_eq!(s.history[0].state, RecordState::Done);
    assert_eq!(fx.read(HISTORY), before, "a check writes nothing");
    // the report's lines carry it
    let (_, lines) = report_history(&fx.game).unwrap();
    assert!(lines[0].contains("launcher steam-verify for game-data-not-steam (waiting)"), "{lines:?}");
}

#[test]
fn a_failed_open_is_recorded_as_failed() {
    let fx = Fx::new("verify-fail", Platform::Windows);
    fx.steam_lists(b"steam header", 8);
    fx.write("enshrouded.kfc", b"modded");
    let f = fx.finding("game-data-not-steam").unwrap();
    let fail = |_: &str| -> Result<()> { Err(Error::new(ErrorCode::Io, "no handler for steam://")) };
    assert!(repair(&fx.input(), &f.id, &token(&f), By::Mcp, &fail).is_err());
    let h = history(&fx.game);
    assert_eq!((h[0].state, h[0].by.as_str()), (RecordState::Failed, "mcp"));
    assert!(h[0].error.as_deref().unwrap().contains("no handler"));
}

#[test]
fn steam_updating_blocks_the_fix() {
    let fx = Fx::new("updating", Platform::Windows);
    fx.steam_lists(b"steam header", 8);
    fx.write("enshrouded.kfc", b"modded");
    let f = fx.finding("game-data-not-steam").unwrap();
    fx.write("kiln/chain.ini", b"gone.dll");
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap().replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"1026\"");
    std::fs::write(&acf, text).unwrap();
    let s = fx.scan();
    assert!(s.steam_updating);
    assert!(!s.findings.iter().any(|f| f.check == Check::GameData), "ignore a partial download");
    let fix = s.findings.iter().find(|f| f.check == Check::ChainMissing).unwrap().fix.as_ref().unwrap();
    assert!(fix.blocked.as_deref().unwrap().contains("Steam is updating"));
    let err = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap_err();
    assert_eq!(err.code, ErrorCode::SteamUpdating);
    assert!(history(&fx.game).is_empty());
}

// ---------------------------------------------------------------- chain.ini

#[test]
fn switch_off_lines_marks_only_matching_chain_and_late_lines() {
    let text = "\u{feff}; header\r\nchain\\gone.dll\r\n[chain]\r\nDLL = chain/Gone.dll\r\n;chain\\gone.dll\r\nchain\\kept.dll\r\n[profile]\r\nchain\\gone.dll\r\n[late]\r\nchain\\gone.dll\r\n[Other]\r\nchain\\gone.dll";
    let out = switch_off_lines(text, &["chain\\gone.dll".to_string()]);
    let lines: Vec<&str> = out.split("\r\n").collect();
    assert_eq!(lines[0], "\u{feff}; header");
    assert_eq!(lines[1], "; chain\\gone.dll", "lines before any section count as [chain]");
    assert_eq!(lines[3], "; DLL = chain/Gone.dll", "key = value, '/' and case");
    assert_eq!(lines[4], ";chain\\gone.dll", "already off");
    assert_eq!(lines[5], "chain\\kept.dll");
    assert_eq!(lines[7], "chain\\gone.dll", "[profile] is rewritten at activation: left alone");
    assert_eq!(lines[9], "; chain\\gone.dll");
    assert_eq!(lines[11], "chain\\gone.dll", "another tool's section");
    assert_eq!(switch_off_lines("[chain]\nchain\\a.dll\n", &[]), "[chain]\nchain\\a.dll\n");
}

#[test]
fn chain_off_switches_off_a_missing_dll_beside_the_game() {
    let fx = Fx::new("chain-beside", Platform::Windows);
    // Kiln's installer writes `..\x.dll` for a loader that was beside the game before it.
    let ini = "[chain]\r\n..\\xinput9_1_0.dll\r\n../winmm.dll\r\n[late]\r\n..\\version.dll\r\n..\\..\\outside.dll\r\n";
    fx.write("kiln/chain.ini", ini.as_bytes());
    fx.write("version.dll", b"MZ");
    let off = "[chain]\r\n; ..\\xinput9_1_0.dll\r\n; ../winmm.dll\r\n[late]\r\n..\\version.dll\r\n..\\..\\outside.dll\r\n";
    let f = fx.finding("chain-missing").expect("a [chain] line to a missing DLL beside the game");
    assert!(f.args["files"].contains("xinput9_1_0.dll") && f.args["files"].contains("winmm.dll"), "{:?}", f.args);
    assert!(!f.args["files"].contains("version.dll"), "the DLL is there: {:?}", f.args);
    assert!(!f.args["files"].contains("outside.dll"), "outside the game folder nothing is looked at: {:?}", f.args);
    let rec = repair(&fx.input(), "chain-missing", &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), off);
    assert!(fx.finding("chain-missing").is_none());
    undo(&fx.install, &rec.id, By::Launcher).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), ini);
}

#[test]
fn chain_off_switches_off_a_missing_dll_and_undo_puts_the_text_back() {
    let fx = Fx::new("chain", Platform::Windows);
    let ini = "[chain]\r\nchain\\chain-loader-dinput8.dll\r\nchain\\present.dll\r\n[profile]\r\nnative\\gone.dll\r\n";
    fx.write("kiln/chain.ini", ini.as_bytes());
    fx.write("kiln/chain/present.dll", b"MZ");
    let f = fx.finding("chain-missing").expect("a [chain] line to a missing DLL");
    assert_eq!(f.args["files"], "chain\\chain-loader-dinput8.dll", "only [chain]/[late] lines, only missing files");
    assert_eq!(f.level, Level::Warning);
    let rec = repair(&fx.input(), "chain-missing", &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(rec.state, RecordState::Done);
    assert!(rec.can_undo());
    assert_eq!(fx.read("kiln/chain.ini"), "[chain]\r\n; chain\\chain-loader-dinput8.dll\r\nchain\\present.dll\r\n[profile]\r\nnative\\gone.dll\r\n");
    assert!(fx.finding("chain-missing").is_none());
    // a second repair has nothing to do
    assert_eq!(repair(&fx.input(), "chain-missing", &token(&f), By::Launcher, &no_open).unwrap_err().code, ErrorCode::NotFound);
    let undone = undo(&fx.install, &rec.id, By::Launcher).unwrap();
    assert_eq!(undone.state, RecordState::Undone);
    assert!(undone.undone_at.is_some());
    assert_eq!(fx.read("kiln/chain.ini"), ini);
    assert_eq!(undo(&fx.install, &rec.id, By::Launcher).unwrap_err().code, ErrorCode::Refused, "undone once");
    assert_eq!(history(&fx.game)[0].state, RecordState::Undone);
}

#[test]
fn chain_off_undo_leaves_a_changed_chain_ini_alone() {
    let fx = Fx::new("chain-changed", Platform::Windows);
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    let f = fx.finding("chain-missing").unwrap();
    let rec = repair(&fx.input(), "chain-missing", &token(&f), By::Launcher, &no_open).unwrap();
    fx.write("kiln/chain.ini", b"[chain]\n; chain\\gone.dll\n[profile]\nnative\\new.dll\n");
    assert_eq!(undo(&fx.install, &rec.id, By::Launcher).unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(fx.read("kiln/chain.ini"), "[chain]\n; chain\\gone.dll\n[profile]\nnative\\new.dll\n", "nothing changed");
    assert_eq!(history(&fx.game)[0].state, RecordState::Done);
}

#[test]
fn chain_off_refuses_a_utf16_file() {
    let fx = Fx::new("chain-utf16", Platform::Windows);
    let mut b = vec![0xFF, 0xFE];
    for u in "[chain]\r\nchain\\gone.dll\r\n".encode_utf16() {
        b.extend_from_slice(&u.to_le_bytes());
    }
    fx.write("kiln/chain.ini", &b);
    let f = fx.finding("chain-missing").expect("chain.ini's reader decodes UTF-16");
    let err = repair(&fx.input(), "chain-missing", &token(&f), By::Launcher, &no_open).unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused);
    assert_eq!(std::fs::read(fx.game.join("kiln/chain.ini")).unwrap(), b);
    assert_eq!(history(&fx.game)[0].state, RecordState::Failed);
}

// ---------------------------------------------------------------- outside loaders

fn eml_loader() -> Vec<u8> {
    crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH")
}

#[test]
fn an_eml_loader_next_to_the_game_is_set_aside_and_put_back() {
    let fx = Fx::new("aside", Platform::Windows);
    fx.profile_with_eml();
    let dll = eml_loader();
    fx.write("dbghelp.dll", &dll);
    let f = fx.finding("outside-loader-eml").expect("EML's own loader with EML mods in the profile");
    let fix = f.fix.as_ref().unwrap();
    assert_eq!((fix.action.as_deref(), fix.undo), (Some("set-aside-loader"), true));
    assert_eq!(fix.changes[0].op, ChangeOp::Move);
    assert_eq!(fix.changes[0].path, "dbghelp.dll");
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    assert!(!fx.game.join("dbghelp.dll").exists());
    assert_eq!(rec.files.len(), 1);
    let kept = fx.game.join(&rec.files[0].backup);
    assert_eq!(std::fs::read(&kept).unwrap(), dll);
    assert!(rec.files[0].backup.starts_with(&format!("{BACKUPS}/{}/files/", rec.id)));
    assert!(fx.finding("outside-loader-eml").is_none());
    let back = undo(&fx.install, &rec.id, By::Mcp).unwrap();
    assert_eq!(back.state, RecordState::Undone);
    assert_eq!(std::fs::read(fx.game.join("dbghelp.dll")).unwrap(), dll);
    assert!(!kept.exists(), "the moved DLL was put back");
    assert!(fx.finding("outside-loader-eml").is_some());
}

#[test]
fn undo_never_overwrites_a_file_that_came_back() {
    let fx = Fx::new("aside-back", Platform::Windows);
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &eml_loader());
    let f = fx.finding("outside-loader-eml").unwrap();
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    fx.write("dbghelp.dll", b"a newer download");
    assert_eq!(undo(&fx.install, &rec.id, By::Launcher).unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(std::fs::read(fx.game.join("dbghelp.dll")).unwrap(), b"a newer download");
    assert!(fx.game.join(&rec.files[0].backup).is_file(), "the backup stays");
    // a backup that changed is not put back either
    std::fs::remove_file(fx.game.join("dbghelp.dll")).unwrap();
    std::fs::write(fx.game.join(&rec.files[0].backup), b"changed").unwrap();
    assert_eq!(undo(&fx.install, &rec.id, By::Launcher).unwrap_err().code, ErrorCode::Conflict);
    assert!(!fx.game.join("dbghelp.dll").exists());
}

#[test]
fn a_loader_changed_after_the_check_is_not_moved() {
    let fx = Fx::new("aside-changed", Platform::Windows);
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &eml_loader());
    let f = fx.finding("outside-loader-eml").unwrap();
    let mut other = eml_loader();
    other.extend_from_slice(b"newer");
    fx.write("dbghelp.dll", &other);
    assert_eq!(repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(std::fs::read(fx.game.join("dbghelp.dll")).unwrap(), other);
}

#[test]
fn an_outside_loader_is_left_alone_without_mods_of_its_kind_or_under_proton_when_it_never_ran() {
    let fx = Fx::new("aside-none", Platform::Windows);
    fx.write("dbghelp.dll", &eml_loader());
    fx.write(crate::paths::game::PROFILE, br#"{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {}}"#);
    assert!(fx.finding("outside-loader-eml").is_none(), "no EML mod in the profile: the loader runs its own folder on purpose");
    let px = Fx::new("aside-proton", Platform::Proton);
    px.profile_with_eml();
    px.write("dbghelp.dll", &eml_loader());
    assert!(px.finding("outside-loader-eml").is_none(), "Proton loads Windows' dbghelp.dll unless told otherwise");
}

#[test]
fn a_chained_outside_loader_line_is_switched_off_and_back_on() {
    let fx = Fx::new("aside-chain", Platform::Windows);
    fx.profile_with_eml();
    fx.write("kiln/chain/eml-dinput8.dll", &eml_loader());
    fx.write("kiln/chain.ini", b"[chain]\nchain\\eml-dinput8.dll\n");
    let f = fx.finding("outside-loader-eml").expect("EML's loader chained by Kiln");
    let fix = f.fix.as_ref().unwrap();
    assert_eq!(fix.changes[0].op, ChangeOp::SwitchOff);
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), "[chain]\n; chain\\eml-dinput8.dll\n");
    assert!(fx.game.join("kiln/chain/eml-dinput8.dll").is_file(), "a chained file stays where it is");
    undo(&fx.install, &rec.id, By::Launcher).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), "[chain]\nchain\\eml-dinput8.dll\n");
}

#[test]
fn a_line_to_an_outside_loader_beside_the_game_is_switched_off_and_back_on() {
    let fx = Fx::new("aside-beside", Platform::Windows);
    fx.profile_with_eml();
    fx.write("own-eml.dll", &eml_loader());
    fx.write("kiln/chain.ini", b"[chain]\n..\\own-eml.dll\n");
    let f = fx.finding("outside-loader-eml").expect("EML's loader beside the game, chained by Kiln");
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), "[chain]\n; ..\\own-eml.dll\n");
    assert!(fx.game.join("own-eml.dll").is_file(), "the file stays where it is");
    undo(&fx.install, &rec.id, By::Launcher).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), "[chain]\n..\\own-eml.dll\n");
}

// ---------------------------------------------------------------- the launcher's own repairs and advice

#[test]
fn launcher_repairs_are_pointed_at_not_run() {
    let fx = Fx::new("registered", Platform::Windows);
    let mut st = crate::install::status(&fx.dirs, &fx.install).unwrap();
    st.receipt = Some(
        serde_json::from_value(serde_json::json!({
            "format": 1, "installId": "i", "installed": "2026-12-12T00:00:00Z", "runtime": {"version": "0.2.0-dev.33.1"},
            "side": "client", "files": []
        }))
        .unwrap(),
    );
    st.missing_files = vec!["kiln/kiln-core.dll".into()];
    let input = ScanInput { install_state: Some(st.clone()), ..fx.input() };
    let s = scan(&input);
    let f = s.findings.iter().find(|f| f.id == "kiln-files").expect("a missing Kiln file");
    let fix = f.fix.as_ref().unwrap();
    assert_eq!((fix.kind, fix.version.as_deref()), (FixKind::RuntimeRepair, Some("0.2.0-dev.33.1")));
    assert_eq!(f.level, Level::Problem);
    let err = repair(&input, "kiln-files", &fix.token, By::Launcher, &no_open).unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused);
    // a blocked repair says why
    st.repair_blocked = Some("files only this install has".into());
    let input = ScanInput { install_state: Some(st), ..fx.input() };
    let f = scan(&input).findings.into_iter().find(|f| f.id == "kiln-files").unwrap();
    assert_eq!(f.fix.unwrap().blocked.as_deref(), Some("files only this install has"));
}

#[test]
fn prefer_system32_is_advice_on_windows_only() {
    let fx = Fx::new("ps32", Platform::Windows);
    let input = ScanInput { steam_prefers_system32: Some(true), ..fx.input() };
    let f = scan(&input).findings.into_iter().find(|f| f.id == "steam-prefers-system32").unwrap();
    let fix = f.fix.unwrap();
    assert_eq!(fix.kind, FixKind::Advice);
    assert!(fix.steps.iter().any(|s| s.contains("Exit")));
    let px = Fx::new("ps32-proton", Platform::Proton);
    let input = ScanInput { steam_prefers_system32: Some(true), ..px.input() };
    assert!(scan(&input).findings.iter().all(|f| f.id != "steam-prefers-system32"));
}

#[test]
fn history_keeps_the_newest_records() {
    let fx = Fx::new("history", Platform::Windows);
    for i in 0..(HISTORY_MAX + 5) {
        transaction::push_history(
            &fx.game,
            RepairRecord {
                id: format!("r{i:03}"),
                action: "chain-off".into(),
                finding: "chain-missing".into(),
                at: "2026-12-12T00:00:00Z".into(),
                by: "launcher".into(),
                state: RecordState::Done,
                summary: String::new(),
                changes: Vec::new(),
                files: Vec::new(),
                undone_at: None,
                error: None,
            },
        )
        .unwrap();
    }
    let h = history(&fx.game);
    assert_eq!(h.len(), HISTORY_MAX);
    assert_eq!(h[0].id, format!("r{:03}", HISTORY_MAX + 4), "newest first");
}

#[test]
fn report_findings_list_what_the_doctor_offers() {
    let fx = Fx::new("report", Platform::Windows);
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    let s = fx.scan();
    let r = report_finding(&s).unwrap();
    assert_eq!((r.id.as_str(), r.level), ("doctor-offers", Level::Info));
    assert!(r.text.contains("(chain-missing)"), "{}", r.text);
    assert!(report_game_data(&s).is_none());
    let clean = Fx::new("report-clean", Platform::Windows);
    assert!(report_finding(&clean.scan()).is_none());
}

#[test]
fn the_support_report_carries_the_history_and_names_the_repairs() {
    let fx = Fx::new("report-history", Platform::Windows);
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    let f = fx.finding("chain-missing").unwrap();
    repair(&fx.input(), "chain-missing", &token(&f), By::Launcher, &no_open).unwrap();
    let input = crate::report::ReportInput {
        game_dir: Some(fx.game.clone()),
        dirs: Some(DataDirs::at(fx.root.join("launcher"))),
        roots: Some(Vec::new()),
        redactor: Some(crate::report::Redactor::default()),
        ..Default::default()
    };
    let report = crate::report::build(&input);
    let named = report.findings.iter().find(|f| f.id == "doctor-repairs").expect("the repairs that ran");
    assert_eq!(named.level, Level::Info);
    assert!(named.text.contains("launcher chain-off for chain-missing (done)"), "{}", named.text);
    let file = report.files.iter().find(|(n, _)| n == "game/kiln/doctor/history.json").expect("history.json in the report");
    assert!(String::from_utf8_lossy(&file.1).contains("chain-off"));
    let listed = crate::report::contents(&report).files.into_iter().find(|f| f.path == "game/kiln/doctor/history.json").unwrap();
    assert_eq!((listed.group, listed.about.as_str(), listed.excludable), (crate::report::FileGroup::Settings, "doctor", false));
    // no history, no finding
    let clean = Fx::new("report-history-none", Platform::Windows);
    let input = crate::report::ReportInput { game_dir: Some(clean.game.clone()), ..input };
    assert!(crate::report::build(&input).findings.iter().all(|f| f.id != "doctor-repairs"));
}

#[test]
fn modified_chained_loader_and_namesakes_are_left_alone() {
    let fx = Fx::new("modified", Platform::Windows);
    fx.profile_with_eml();
    let modified = crate::pe::build_test_dll(&[], br"EML_LOG_FILE_PATH crates\mod-loader-runtime\src\native\holster.rs:376");
    assert!(crate::pe::classify_bytes(&modified).modified.is_some());
    fx.write("DINPUT8.DLL", &eml_loader());
    fx.write("dbghelp.dll", b"same name only");
    fx.write("winmm.dll", &modified);
    fx.write("kiln/chain/extra.dll", &modified);
    fx.write("kiln/chain.ini", b"[chain]\nchain/extra.dll\n");
    assert!(fx.finding("outside-loader-eml").is_none());
}

#[test]
fn a_different_chain_or_chained_dll_needs_another_yes() {
    let fx = Fx::new("reconfirm", Platform::Windows);
    fx.profile_with_eml();
    let ini = "[chain]\nchain/extra.dll\nchain/gone.dll\n";
    fx.write("kiln/chain/extra.dll", &eml_loader());
    fx.write("kiln/chain.ini", ini.as_bytes());
    let missing = fx.finding("chain-missing").unwrap();
    let loader = fx.finding("outside-loader-eml").unwrap();
    let mut replacement = eml_loader();
    replacement.push(1);
    fx.write("kiln/chain/extra.dll", &replacement);
    assert!(repair(&fx.input(), &loader.id, &token(&loader), By::Mcp, &no_open).is_err());
    let changed = format!("{ini}[late]\nchain/gone.dll\n");
    fx.write("kiln/chain.ini", changed.as_bytes());
    assert!(repair(&fx.input(), &missing.id, &token(&missing), By::Launcher, &no_open).is_err());
    assert_eq!(fx.read("kiln/chain.ini"), changed);
}

#[test]
fn protect_windows_names_and_bom() {
    let fx = Fx::new("case", Platform::Proton);
    fx.write("kiln/chain/MiXeD.dll", b"present");
    let ini = "\u{feff}gone.dll\r\n[chain]\r\nCHAIN/mixed.dll\r\n";
    fx.write("kiln/chain.ini", ini.as_bytes());
    let f = fx.finding("chain-missing").unwrap();
    assert_eq!(f.args["files"], "gone.dll");
    repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), "\u{feff}; gone.dll\r\n[chain]\r\nCHAIN/mixed.dll\r\n");
}

#[test]
fn undo_waits_for_steam_too() {
    let fx = Fx::new("busy-undo", Platform::Windows);
    fx.write("kiln/chain.ini", b"gone.dll");
    let f = fx.finding("chain-missing").unwrap();
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Mcp, &no_open).unwrap();
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap().replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"1026\"");
    std::fs::write(acf, text).unwrap();
    assert_eq!(undo(&fx.install, &rec.id, By::Mcp).unwrap_err().code, ErrorCode::SteamUpdating);
    assert_eq!(fx.read("kiln/chain.ini"), "; gone.dll");
}

#[test]
fn unreadable_history_does_not_destroy_undo_or_change_chain() {
    let fx = Fx::new("bad-history", Platform::Windows);
    fx.write("kiln/chain.ini", b"gone.dll");
    let f = fx.finding("chain-missing").unwrap();
    for h in ["{", r#"{"format":2,"records":[]}"#] {
        fx.write(HISTORY, h.as_bytes());
        assert!(repair(&fx.input(), &f.id, &token(&f), By::Mcp, &no_open).is_err());
        assert_eq!(fx.read(HISTORY), h);
        assert_eq!(fx.read("kiln/chain.ini"), "gone.dll");
    }
}

#[test]
fn steam_check_does_not_finish_when_the_record_disappears() {
    let fx = Fx::new("unknown", Platform::Proton);
    fx.steam_lists(b"real", 8);
    fx.write("enshrouded.kfc", b"other");
    let f = fx.finding("game-data-not-steam").unwrap();
    repair(&fx.input(), &f.id, &token(&f), By::Launcher, &|_| Ok(())).unwrap();
    std::fs::remove_dir_all(fx.root.join("steam/depotcache")).unwrap();
    let s = fx.scan();
    assert_eq!(s.history[0].state, RecordState::Waiting);
    assert!(!s.skipped.is_empty());
}

#[test]
fn history_failure_reverses_both_the_moves_and_the_chain_edit() {
    let fx = Fx::new("unwind", Platform::Windows);
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &eml_loader());
    fx.write("kiln/chain/a.dll", &eml_loader());
    fx.write("kiln/chain.ini", b"chain/a.dll");
    let f = fx.finding("outside-loader-eml").unwrap();
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    transaction::check_unwind(&fx.install, &rec);
    assert_eq!(fx.read("kiln/chain.ini"), "; chain/a.dll");
    assert!(!fx.game.join("dbghelp.dll").exists());
    assert_eq!(std::fs::read(fx.game.join(&rec.files[0].backup)).unwrap(), eml_loader());
    undo(&fx.install, &rec.id, By::Launcher).unwrap();
    assert_eq!(fx.read("kiln/chain.ini"), "chain/a.dll");
}

#[test]
fn repeated_repairs_never_reuse_backups_and_undo_refuses_changed_history() {
    let fx = Fx::new("separate", Platform::Windows);
    fx.profile_with_eml();
    let first = eml_loader();
    fx.write("dbghelp.dll", &first);
    let f = fx.finding("outside-loader-eml").unwrap();
    let a = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    let mut second = first.clone();
    second.push(42);
    fx.write("DBGHELP.dll", &second);
    assert!(undo(&fx.install, &a.id, By::Launcher).is_err());
    let f = fx.finding("outside-loader-eml").unwrap();
    let b = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    assert_ne!(a.id, b.id);
    assert_eq!(history(&fx.game).len(), 2);
    assert_eq!(std::fs::read(fx.game.join(&a.files[0].backup)).unwrap(), first);
    let mut edited: serde_json::Value = serde_json::from_str(&fx.read(HISTORY)).unwrap();
    edited["records"][0]["files"][0]["from"] = "../moved.dll".into();
    fx.write(HISTORY, &serde_json::to_vec(&edited).unwrap());
    let scan = fx.scan();
    assert!(!scan.history.iter().any(|r| r.id == b.id && r.can_undo()), "never preview a forged Undo");
    assert!(scan.skipped.iter().any(|s| s.contains("backup record")));
    assert!(undo(&fx.install, &b.id, By::Mcp).is_err());
    assert!(!fx.game.parent().unwrap().join("moved.dll").exists());
    assert_eq!(std::fs::read(fx.game.join(&b.files[0].backup)).unwrap(), second);
}

#[test]
fn undo_does_not_enable_a_dll_added_after_the_repair() {
    let fx = Fx::new("arrived", Platform::Windows);
    fx.write("kiln/chain.ini", b"chain/missing.dll");
    let f = fx.finding("chain-missing").unwrap();
    let rec = repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    fx.write("kiln/chain/MISSING.dll", b"new");
    assert_eq!(undo(&fx.install, &rec.id, By::Launcher).unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(fx.read("kiln/chain.ini"), "; chain/missing.dll");
}

#[test]
fn chain_size_and_preexisting_temp_files_are_protected() {
    let fx = Fx::new("size", Platform::Windows);
    let ini = format!("gone.dll\n;{}", "x".repeat(crate::chain::MAX_BYTES - 10));
    fx.write("kiln/chain.ini", ini.as_bytes());
    fx.write("kiln/chain.ini.tmp", b"keep");
    fx.write("kiln/doctor/history.json.tmp", b"keep");
    let f = fx.finding("chain-missing").unwrap();
    assert!(repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).is_err());
    assert_eq!(fx.read("kiln/chain.ini"), ini);
    fx.write("kiln/chain.ini", b"gone.dll");
    let f = fx.finding("chain-missing").unwrap();
    repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(fx.read("kiln/chain.ini.tmp"), "keep");
    assert_eq!(fx.read("kiln/doctor/history.json.tmp"), "keep");
}

#[cfg(unix)]
#[test]
fn a_linked_backup_root_cannot_redirect_the_move() {
    let fx = Fx::new("redirect", Platform::Windows);
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &eml_loader());
    let outside = fx.root.join("elsewhere");
    std::fs::create_dir_all(&outside).unwrap();
    std::fs::create_dir_all(fx.game.join("kiln/doctor")).unwrap();
    std::os::unix::fs::symlink(&outside, fx.game.join(BACKUPS)).unwrap();
    let f = fx.finding("outside-loader-eml").unwrap();
    assert!(repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).is_err());
    assert!(fx.game.join("dbghelp.dll").is_file());
    assert_eq!(std::fs::read_dir(outside).unwrap().count(), 0);
}

#[cfg(windows)]
#[test]
fn a_file_in_use_rolls_back_earlier_moves() {
    use std::os::windows::fs::OpenOptionsExt;
    let fx = Fx::new("sharing", Platform::Windows);
    fx.profile_with_eml();
    for file in ["dbghelp.dll", "winmm.dll"] { fx.write(file, &eml_loader()); }
    let f = fx.finding("outside-loader-eml").unwrap();
    assert_eq!(f.fix.as_ref().unwrap().changes.len(), 2);
    let _held = std::fs::OpenOptions::new().read(true).share_mode(1).open(fx.game.join("winmm.dll")).unwrap();
    assert!(repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).is_err());
    assert_eq!(history(&fx.game)[0].state, RecordState::Failed);
    for file in ["dbghelp.dll", "winmm.dll"] { assert_eq!(std::fs::read(fx.game.join(file)).unwrap(), eml_loader()); }
}

#[test]
fn steam_wire_fixture_is_independent_of_the_writer() {
    // One mixed-case file, size 2^32, flags, both hashes, a nested chunk, depot 7, gid 42,
    // creation time, unencrypted names and a signature section. Literal little-endian framing.
    let wire = b"\xd0\x17\xf6\x71\x4d\0\0\0\x0a\x4b\x0a\x0eEnshrouded.KFC\x10\x80\x80\x80\x80\x10\x18\x00\
                 \x22\x14abcdefghijklmnopqrst\x2a\x1401234567890123456789\x32\x05\x10\xff\x01\x18\x00\
                 \xbe\x12\x48\x1f\x08\0\0\0\x08\x07\x10\x2a\x18\x7f\x20\x00\
                 \x17\xb8\x81\x1b\x03\0\0\0\x0a\x01x\xab\x15\xc4\x32";
    let m = depot::parse(wire).unwrap();
    let entry = &m.files["enshrouded.kfc"];
    assert_eq!(entry.size, 1 << 32);
    assert_eq!(entry.sha1, Some(*b"01234567890123456789"));
    for cut in 0..wire.len() { assert!(depot::parse(&wire[..cut]).is_err()); }
    let mut overflow = b"\xd0\x17\xf6\x71\x0b\0\0\0\x08".to_vec();
    overflow.extend_from_slice(&[0xff; 9]);
    overflow.push(2);
    overflow.extend_from_slice(&wire[85..]);
    assert!(depot::parse(&overflow).is_err());
    let mut extra = wire.to_vec();
    extra.push(0);
    assert!(depot::parse(&extra).is_err());
    let deep = format!("{}{}", "v { ".repeat(100), "}".repeat(100));
    assert!(depot::installed_depots(&deep).is_empty());
}

#[test]
fn depot_lookup_checks_identity_and_tries_the_next_library() {
    let mut fx = Fx::new("libraries", Platform::Proton);
    let name = format!("{DEPOT}_{MANIFEST}.manifest");
    let cache = fx.root.join("steam/depotcache");
    let other = fx.root.join("other");
    std::fs::create_dir_all(other.join("depotcache")).unwrap();
    std::fs::write(other.join("depotcache").join(&name), b"damaged cache").unwrap();
    fx.roots = vec![SteamRoot { path: other.clone(), flavor: SteamFlavor::Native }];
    fx.steam_lists(b"steam", 9);
    fx.write("ENSHROUDED.KFC", b"other");
    let f = fx.finding("game-data-not-steam").unwrap();
    fx.write("ENSHROUDED.KFC", b"still");
    assert_eq!(repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap_err().code, ErrorCode::Conflict);
    fx.write("ENSHROUDED.KFC.BAK", b"steam");
    fx.write("Enshrouded.KFC_RESOURCES.Bak", &[0; 9]);
    assert!(fx.finding("game-data-not-steam").is_none());
    std::fs::remove_file(fx.game.join("ENSHROUDED.KFC.BAK")).unwrap();
    std::fs::rename(cache.join(&name), other.join("depotcache").join("1203621_42.manifest")).unwrap();
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let original = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(&acf, original.replace(MANIFEST, "42")).unwrap();
    assert!(fx.finding("game-data-not-steam").is_none(), "the file name alone does not identify a depot");
    std::fs::write(&acf, original.replace("Enshrouded", "AnotherGame")).unwrap();
    assert!(fx.finding("game-data-not-steam").is_none());
    fx.install.app_id = crate::SERVER_APP_ID;
    assert!(fx.finding("game-data-not-steam").is_none());
}

#[test]
fn report_never_includes_free_text_or_undo_snapshots() {
    let fx = Fx::new("redact", Platform::Windows);
    fx.write("kiln/chain.ini", b"gone.dll\n[profile]\n; private notes");
    let f = fx.finding("chain-missing").unwrap();
    repair(&fx.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap();
    assert!(!fx.read(HISTORY).contains("private notes"));
    let mut h: serde_json::Value = serde_json::from_str(&fx.read(HISTORY)).unwrap();
    for k in ["summary", "error", "chainBefore", "finding", "by", "undoneAt", "id"] {
        h["records"][0][k] = r"C:\Users\TestPerson\private".into();
    }
    h["records"][0]["changes"][0]["line"] = "/mnt/private/TestPerson/missing.dll".into();
    fx.write(HISTORY, &serde_json::to_vec(&h).unwrap());
    let input = crate::report::ReportInput {
        game_dir: Some(fx.game.clone()), dirs: Some(DataDirs::at(fx.root.join("launcher"))), roots: Some(Vec::new()),
        redactor: Some(crate::report::Redactor::new(Some(r"C:\Users\TestPerson"), Some("TestPerson"), None)),
        ..Default::default()
    };
    let r = crate::report::build(&input);
    let line = &r.findings.iter().find(|f| f.id == "doctor-repairs").unwrap().text;
    let file = |name: &str| serde_json::from_slice::<serde_json::Value>(&r.files.iter().find(|f| f.0 == name).unwrap().1).unwrap();
    let attachment = file("game/kiln/doctor/history.json");
    assert_eq!(attachment["format"], 1);
    assert_eq!(attachment["records"][0]["action"], "chain-off");
    assert_eq!(file("report.json")["format"], 1);
    for text in [line.clone(), attachment.to_string()] {
        for private in ["TestPerson", "private", "Users", "/mnt", "chainBefore", "missing.dll"] {
            assert!(!text.contains(private), "{text}");
        }
    }
    assert!(r.files.iter().all(|(name, _)| !name.contains("doctor/backups")));
}

#[test]
fn preview_requires_the_game_lock_folder_and_bounded_records() {
    let fx = Fx::new("bounds", Platform::Windows);
    fx.steam_lists(b"steam", 9);
    std::fs::remove_dir(fx.game.join("kiln")).unwrap();
    let f = fx.finding("game-data-not-steam").unwrap();
    assert!(f.fix.unwrap().blocked.unwrap().contains("Runtime"));
    fx.write("kiln/chain.ini", b"missing.dll");
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    std::fs::OpenOptions::new().write(true).open(acf).unwrap().set_len(4 * 1024 * 1024 + 1).unwrap();
    assert!(fx.finding("chain-missing").unwrap().fix.unwrap().blocked.is_some());
    assert!(fx.finding("game-data-not-steam").is_none());
}

#[test]
fn only_a_client_clean_copy_failure_can_replace_an_unavailable_file_list() {
    let fx = Fx::new("no-list", Platform::Windows);
    fx.write("kiln/state/shroudforge.json", br#"{"mode":"failed","startupPrepared":false}"#);
    let record = |target: &str, error: &str, recovery: &str| {
        let state = serde_json::json!({"schemaVersion": 1, "assets": {
            "schemaVersion": 1, "phase": "startup", "status": "failed",
            "target": target, "error": error, "recovery": recovery, "completedAt": 1780000000
        }});
        fx.write("shroudforge/state.json", &serde_json::to_vec(&state).unwrap());
    };
    let missing = "enshrouded.kfc.bak is missing";
    record("enshrouded_server", missing, "failed");
    assert!(crate::sf_startup::failure(&fx.game, false).is_some());
    assert!(fx.finding("game-data-not-steam").is_none(), "server failure in a shared folder");
    record("enshrouded", "mod configuration error", "failed");
    assert!(fx.finding("game-data-not-steam").is_none());
    record("enshrouded", missing, "kept");
    assert!(fx.finding("game-data-not-steam").is_none());
    record("enshrouded", &format!("{} {missing}", "x".repeat(350)), "failed");
    let f = fx.finding("game-data-not-steam").expect("use the full recorded cause");
    assert_eq!(f.args["reason"], "startup");
    assert!(!f.args.contains_key("steamSize"));
    fx.write(BACKUP_FILES[0], b"header");
    fx.write(BACKUP_FILES[1], b"data");
    assert!(fx.finding("game-data-not-steam").is_none(), "an old failure cannot condemn today's backup");
}

#[test]
fn confirmation_is_local_to_the_install_and_the_game_lock_is_required() {
    let a = Fx::new("first-install", Platform::Windows);
    let b = Fx::new("other-install", Platform::Windows);
    for fx in [&a, &b] {
        fx.write("kiln/chain.ini", b"missing.dll");
    }
    let f = a.finding("chain-missing").unwrap();
    let wrong = repair(&b.input(), &f.id, &token(&f), By::Mcp, &no_open).unwrap_err();
    assert_eq!(wrong.code, ErrorCode::Conflict);
    let _guard = crate::state::lock_game(&a.game, std::time::Duration::ZERO, &|| false).unwrap().unwrap();
    let busy = repair(&a.input(), &f.id, &token(&f), By::Launcher, &no_open).unwrap_err();
    assert_eq!(busy.code, ErrorCode::Busy);
    for fx in [&a, &b] {
        assert_eq!(fx.read("kiln/chain.ini"), "missing.dll");
        assert!(!fx.game.join("kiln/doctor").exists());
    }
}

// Hotfix 9 replaced only the header. An old, same-sized header beside a clean
// resources backup was hiding the mixed pair from the pre-Play check (#306).
const MIXED_ID: &str = "game-data-not-steam";
const RECEIPT: &str = "kiln/eml/ownership/enshrouded.json";
const NEW_HEADER: &[u8] = b"27410447";
const OLD_HEADER: &[u8] = b"27234833";
const PATCHED: &[u8] = b"resources plus EML changes";
const CLEAN: &[u8] = b"resources";

fn mixed(name: &str) -> Fx {
    let mut fx = Fx::new(name, Platform::Windows);
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(acf, text.replace("777", "27410447")).unwrap();
    fx.install.build_id = Some("27410447".into());
    fx.profile_with_eml();
    fx.write(DATA_FILES[0], NEW_HEADER);
    fx.write(DATA_FILES[1], PATCHED);
    fx.write(BACKUP_FILES[0], OLD_HEADER);
    fx.write(BACKUP_FILES[1], CLEAN);
    fx.write(RECEIPT, &serde_json::to_vec(&serde_json::json!({
        "format": 1, "stem": "enshrouded", "files": {
            (DATA_FILES[0]): {"size": 8, "sha256": crate::hash::sha256_hex(b"modified")},
            (DATA_FILES[1]): {"size": PATCHED.len(), "sha256": crate::hash::sha256_hex(PATCHED)}
        }, "backups": {
            (BACKUP_FILES[0]): {"size": 8, "sha256": crate::hash::sha256_hex(OLD_HEADER)},
            (BACKUP_FILES[1]): {"size": CLEAN.len(), "sha256": crate::hash::sha256_hex(CLEAN)}
        }
    })).unwrap());
    list_pair(&fx, NEW_HEADER, CLEAN);
    fx
}

fn list_pair(fx: &Fx, header: &[u8], resources: &[u8]) {
    let manifest = depot::build_manifest(&[
        (DATA_FILES[0], header.len() as u64, Some(sha1_of(header))),
        (DATA_FILES[1], resources.len() as u64, Some(sha1_of(resources))),
    ], false);
    std::fs::write(fx.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest")), manifest).unwrap();
}

#[test]
fn hotfix9_quick_flags_a_stale_same_size_backup_before_play() {
    let fx = mixed("hotfix9-quick");
    let quick = quick::check(&fx.input(), std::time::Duration::from_secs(5));
    let f = quick.findings.iter().find(|f| f.id == MIXED_ID).expect("the stale backup does not count");
    assert!(f.fix.as_ref().unwrap().token.is_empty());
    assert!(f.text.contains("some-eml-mod"), "{}", f.text);
    fx.write(BACKUP_FILES[0], NEW_HEADER);
    assert!(!quick::check(&fx.input(), std::time::Duration::from_secs(5)).findings.iter().any(|f| f.id == MIXED_ID));
}

#[test]
fn hotfix9_restores_only_the_owned_member_and_keeps_the_original() {
    let fx = mixed("hotfix9");
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(f.fix.as_ref().unwrap().action.as_deref(), Some("repair-eml"));
    assert!(f.text.contains("some-eml-mod"));
    let rec = repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(rec.state, RecordState::Done);
    assert_eq!(rec.files.len(), 1);
    assert_eq!(rec.files[0].from, DATA_FILES[1]);
    assert_eq!(fx.read(&rec.files[0].backup).as_bytes(), PATCHED);
    assert_eq!(fx.read(DATA_FILES[0]).as_bytes(), NEW_HEADER);
    assert_eq!(fx.read(DATA_FILES[1]).as_bytes(), CLEAN);
    assert_eq!(fx.read(BACKUP_FILES[0]).as_bytes(), OLD_HEADER);
    assert_eq!(fx.read(BACKUP_FILES[1]).as_bytes(), CLEAN);
    assert!(fx.finding(MIXED_ID).is_none());
    assert!(report_history(&fx.game).unwrap().1[0].contains("repair-eml"));
}

#[test]
fn hotfix9_requires_steam_for_both_and_a_completed_receipt_for_the_displaced_file() {
    for case in ["absent", "previous", "unproven", "wrong-stem", "wrong-format", "missing-member",
        "wrong-size", "changed-live", "changed-backup", "changed-header", "no-sha", "pending-sf", "prepared-sf"]
    {
        let fx = mixed(&format!("hotfix9-{case}"));
        let mut r: serde_json::Value = serde_json::from_str(&fx.read(RECEIPT)).unwrap();
        match case {
            "absent" => std::fs::remove_file(fx.game.join(RECEIPT)).unwrap(),
            "changed-live" => fx.write(DATA_FILES[1], &vec![b'x'; PATCHED.len()]),
            "changed-backup" => fx.write(BACKUP_FILES[1], &vec![b'x'; CLEAN.len()]),
            "changed-header" => fx.write(DATA_FILES[0], b"unknown!"),
            "no-sha" => fx.steam_lists(NEW_HEADER, CLEAN.len() as u64),
            "pending-sf" => fx.write(".enshrouded.shroudforge-stage/pending.json", b"{}"),
            "prepared-sf" => fx.write("enshrouded.kfc.prepared.json", b"{}"),
            other => {
                match other {
                    "previous" => r["previous"] = r["files"].clone(),
                    "unproven" => r["unproven"] = serde_json::json!([DATA_FILES[1]]),
                    "wrong-stem" => r["stem"] = "enshrouded_server".into(),
                    "wrong-format" => r["format"] = 2.into(),
                    "missing-member" => { r["files"].as_object_mut().unwrap().remove(DATA_FILES[1]); }
                    "wrong-size" => r["files"][DATA_FILES[1]]["size"] = 100.into(),
                    _ => unreachable!(),
                }
                fx.write(RECEIPT, &serde_json::to_vec(&r).unwrap());
            }
        }
        let f = fx.finding(MIXED_ID).unwrap();
        assert_eq!(f.fix.unwrap().action.as_deref(), Some("steam-verify"), "{case}");
        assert!(!fx.game.join(BACKUPS).exists(), "{case}");
    }
}

#[test]
fn hotfix9_rechecks_consent_under_the_writer_lock() {
    let fx = mixed("hotfix9-consent");
    let f = fx.finding(MIXED_ID).unwrap();
    let ask = || repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open);
    let lock = std::fs::File::create(fx.game.join(".kiln-eml.lock")).unwrap();
    lock.lock().unwrap();
    assert!(ask().is_err());
    drop(lock);
    let original = fx.read(RECEIPT);
    fx.write(RECEIPT, format!("{original}\n").as_bytes());
    assert_eq!(ask().unwrap_err().code, ErrorCode::Conflict);
    fx.write(RECEIPT, original.as_bytes());
    fx.write(BACKUP_FILES[1], b"different");
    assert_eq!(ask().unwrap_err().code, ErrorCode::Conflict);
    fx.write(BACKUP_FILES[1], CLEAN);
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(acf, text.replace("27410447", "27410448")).unwrap();
    assert_eq!(ask().unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(fx.read(DATA_FILES[1]).as_bytes(), PATCHED);
    assert!(!fx.game.join(BACKUPS).exists());
}

// A minimal KFC4 version field and the corresponding producer key, independent of mixed::snapshot.
fn with_cook(fx: &Fx) -> String {
    let mut header = [0_u8; 32];
    header[..4].copy_from_slice(b"KFC4");
    header[16] = 8;
    header[20] = 8;
    header[24..].copy_from_slice(NEW_HEADER);
    fx.write(DATA_FILES[0], &header);
    list_pair(fx, &header, CLEAN);
    fx.write("enshrouded.exe", b"not a real executable");
    let exe = crate::hash::sha256_hex(b"not a real executable");
    let key = &crate::hash::sha256_hex(format!("{exe}\n27410447").as_bytes())[..32];
    let dir = format!("kiln/data/boot-gamedata/{key}");
    fx.write(&format!("{dir}/index.json"), &serde_json::to_vec(&serde_json::json!({"format": 1, "exeSha256":exe, "key":key})).unwrap());
    fx.write(&format!("{dir}/items.data"), b"possibly stale");
    fx.write("kiln/data/boot-gamedata/other-build/items.data", b"unrelated");
    dir
}

#[test]
fn hotfix9_sets_aside_only_the_previewed_cook_and_leaves_a_clean_install_alone() {
    let fx = mixed("hotfix9-cook");
    let dir = with_cook(&fx);
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(f.fix.as_ref().unwrap().changes[1].path, dir);
    let rec = repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).unwrap();
    assert!(!fx.game.join(&dir).exists());
    assert_eq!(fx.read(&format!("{BACKUPS}/{}/boot-gamedata/items.data", rec.id)), "possibly stale");
    assert_eq!(fx.read("kiln/data/boot-gamedata/other-build/items.data"), "unrelated");
    let clean = with_cook(&fx);
    assert!(fx.finding(MIXED_ID).is_none());
    assert!(fx.game.join(clean).is_dir());
    assert!(repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).is_err());
}

#[test]
fn hotfix9_postcheck_and_history_failures_roll_back_the_file_and_cook() {
    for case in ["header", "receipt", "history"] {
        let fx = mixed(&format!("hotfix9-unwind-{case}"));
        let dir = with_cook(&fx);
        let f = fx.finding(MIXED_ID).unwrap();
        mixed::AFTER_PUBLISH.with(|hook| hook.set(Some(match case {
            "header" => |g| std::fs::write(g.join(DATA_FILES[0]), [b'x'; 32]).unwrap(),
            "receipt" => |g| std::fs::write(g.join(RECEIPT), b"{}").unwrap(),
            _ => |g| std::fs::create_dir(g.join(HISTORY)).unwrap(),
        })));
        assert!(repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).is_err());
        assert!(mixed::AFTER_PUBLISH.with(|hook| hook.take().is_none()));
        assert_eq!(fx.read(DATA_FILES[1]).as_bytes(), PATCHED, "{case}");
        assert_eq!(fx.read(BACKUP_FILES[1]).as_bytes(), CLEAN);
        assert_eq!(fx.read(&format!("{dir}/items.data")), "possibly stale");
        assert_eq!(fx.read("kiln/data/boot-gamedata/other-build/items.data"), "unrelated");
    }
}

#[test]
fn hotfix9_same_length_resource_change_is_checked_on_the_full_page() {
    let fx = mixed("hotfix9-equal");
    let replacement = vec![b'v'; PATCHED.len()];
    fx.write(BACKUP_FILES[1], &replacement);
    list_pair(&fx, NEW_HEADER, &replacement);
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(f.fix.as_ref().unwrap().action.as_deref(), Some("repair-eml"));
    repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(fx.read(DATA_FILES[1]).as_bytes(), replacement);
}

#[test]
fn hotfix9_can_repair_the_header_only_when_the_live_resources_verify() {
    let fx = mixed("hotfix9-header");
    fx.write(DATA_FILES[0], b"modified");
    fx.write(DATA_FILES[1], CLEAN);
    fx.write(BACKUP_FILES[0], NEW_HEADER);
    fx.write(BACKUP_FILES[1], b"prior build");
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(f.fix.as_ref().unwrap().changes[0].path, DATA_FILES[0]);
    let rec = repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(fx.read(&rec.files[0].backup), "modified");
    assert_eq!(fx.read(DATA_FILES[0]).as_bytes(), NEW_HEADER);
    assert_eq!(fx.read(DATA_FILES[1]).as_bytes(), CLEAN);
}

#[test]
fn hotfix9_both_files_owned_or_no_manifest_are_not_permission_to_replace() {
    let fx = mixed("hotfix9-both");
    let mut r: serde_json::Value = serde_json::from_str(&fx.read(RECEIPT)).unwrap();
    r["files"][DATA_FILES[0]]["sha256"] = crate::hash::sha256_hex(NEW_HEADER).into();
    fx.write(RECEIPT, &serde_json::to_vec(&r).unwrap());
    assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("steam-verify"));
    std::fs::remove_file(fx.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest"))).unwrap();
    fx.write(crate::prestart::EML_JSON, br#"{"phase":"failed","error":"create_backup: the game's files are different. Verify the game files in Steam"}"#);
    let f = fx.finding(MIXED_ID).unwrap();
    assert!(f.text.contains("some-eml-mod"));
    assert_eq!(f.fix.unwrap().action.as_deref(), Some("steam-verify"));
    assert!(quick::check(&fx.input(), std::time::Duration::from_secs(5)).findings.iter().all(|f| f.id != MIXED_ID));
}

#[test]
fn hotfix9_a_new_arrival_is_never_clobbered_by_rollback() {
    let fx = mixed("hotfix9-collision");
    let f = fx.finding(MIXED_ID).unwrap();
    mixed::AFTER_PUBLISH.with(|hook| hook.set(Some(|g| std::fs::write(g.join(DATA_FILES[1]), b"another writer").unwrap())));
    let err = repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).unwrap_err();
    assert!(err.message.contains("Could not put every file back"));
    assert_eq!(fx.read(DATA_FILES[1]), "another writer");
    let failed = history(&fx.game).remove(0);
    assert_eq!(failed.state, RecordState::Failed);
    assert_eq!(fx.read(&failed.files[0].backup).as_bytes(), PATCHED);
}

#[test]
fn hotfix9_quick_check_at_the_reported_client_sizes() {
    let fx = mixed("hotfix9-size");
    let mut header = vec![0_u8; 9_469_952];
    header[..4].copy_from_slice(b"KFC4");
    header[16] = 8;
    header[20] = 8;
    header[24..32].copy_from_slice(NEW_HEADER);
    fx.write(DATA_FILES[0], &header);
    fx.steam_lists(&header, 217_018_368);
    header[24..32].copy_from_slice(OLD_HEADER);
    fx.write(BACKUP_FILES[0], &header);
    for (rel, bytes) in [(DATA_FILES[1], 217_948_160), (BACKUP_FILES[1], 217_018_368)] {
        std::fs::OpenOptions::new().write(true).open(fx.game.join(rel)).unwrap().set_len(bytes).unwrap();
    }
    let q = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q.timed_out, "{} ms", q.ms);
    eprintln!("Hotfix 9 mixed pair at reported sizes took {} ms", q.ms);
    // the check stays cheap at the reported sizes (a generous bound: loaded runners took 100-177 ms here)
    assert!(q.ms < quick::TEST_CHEAP_MS, "{} ms", q.ms);
    let found = q.findings.iter().find(|f| f.id == MIXED_ID).unwrap();
    assert_eq!(found.args["file"], DATA_FILES[1]);
    assert_eq!(found.args["size"], "217948160");
    assert_eq!(found.args["steamSize"], "217018368");
    // The bound alone would let a read or hash of these 208 MiB through on a fast machine (review). The same pair 48 GiB
    // larger (sparse files, unix) would not: the check reads the header prefixes and the resources' sizes only.
    #[cfg(unix)]
    {
        const MORE: u64 = 48 << 30;
        let mut listed = header.clone();
        listed[24..32].copy_from_slice(NEW_HEADER);
        let resize = |more: u64| {
            fx.steam_lists(&listed, 217_018_368 + more);
            for (rel, bytes) in [(DATA_FILES[1], 217_948_160 + more), (BACKUP_FILES[1], 217_018_368 + more)] {
                std::fs::OpenOptions::new().write(true).open(fx.game.join(rel)).unwrap().set_len(bytes).unwrap();
            }
        };
        resize(MORE);
        let big = quick::check(&fx.input(), quick::TEST_BUDGET);
        eprintln!("Hotfix 9 mixed pair, 48 GiB more resources, took {} ms", big.ms);
        assert!(big.ms < quick::TEST_CHEAP_MS, "{} ms", big.ms);
        assert_eq!(big.findings.iter().find(|f| f.id == MIXED_ID).unwrap().args["size"], (217_948_160 + MORE).to_string());
        resize(0);
    }
    // A normal modded pair of the same build needs only the header prefixes.
    header[24..32].copy_from_slice(NEW_HEADER);
    fx.write(BACKUP_FILES[0], &header);
    let normal = quick::check(&fx.input(), quick::TEST_BUDGET);
    eprintln!("Hotfix 9 same build took {} ms", normal.ms);
    assert!(!normal.timed_out && !normal.findings.iter().any(|f| f.id == MIXED_ID));
    assert!(normal.ms < quick::TEST_CHEAP_MS, "{} ms", normal.ms);
}

fn kfc4_header(size: usize, tag: &[u8]) -> Vec<u8> {
    let mut header = vec![0_u8; size];
    header[..4].copy_from_slice(b"KFC4");
    header[16..20].copy_from_slice(&8u32.to_le_bytes());
    header[20..24].copy_from_slice(&(tag.len() as u32).to_le_bytes());
    header[24..24 + tag.len()].copy_from_slice(tag);
    header
}

fn hex_sha1(bytes: &[u8]) -> String {
    sha1_of(bytes).iter().map(|b| format!("{b:02x}")).collect()
}

#[test]
fn hotfix9_hosted_shroudforge_mixed_pair_warns_names_all_mods_and_uses_steam_verify() {
    let mut fx = Fx::new("hotfix9-hosted-sf", Platform::Windows);
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(acf, text.replace("777", "27410447")).unwrap();
    fx.install.build_id = Some("27410447".into());
    // Hosted ShroudForge profile shape: 3 enabled EML + 1 EML routed to hosted ShroudForge (emlRuntime) + 2 ShroudForge mods.
    fx.write(
        crate::paths::game::PROFILE,
        br#"{
            "format": 1, "id": "my-mods", "generation": 69, "dropins": true,
            "emlRuntime": ["eml-routed-d"],
            "mods": {
                "eml": [
                    {"id": "eml-pack-a", "path": "lib/a", "enabled": true},
                    {"id": "eml-pack-b", "path": "lib/b", "enabled": true},
                    {"id": "eml-routed-d", "path": "mods/eml-routed-d", "enabled": false},
                    {"id": "eml-pack-c", "path": "lib/c", "enabled": true}
                ],
                "shroudforge": [
                    {"id": "sf-mod-a", "path": "mods/sf-mod-a", "enabled": true},
                    {"id": "sf-mod-b", "path": "mods/sf-mod-b", "enabled": true},
                    {"id": "eml-routed-d", "path": "mods/eml-routed-d", "enabled": true},
                    {"id": "disabled-sf-mod", "path": "mods/disabled-sf-mod", "enabled": false}
                ]
            }
        }"#,
    );
    fx.write("kiln/plugins/kiln-shroudforge.dll", b"plugin");
    fx.write("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"runtime");
    fx.write("kiln/state/eml.json", br#"{"format":1,"phase":"aside","pid":20180}"#);
    fx.write("kiln/state/boot.json", br#"{"pid":20180,"started":"2026-12-15T16:56:42Z"}"#);
    fx.write("kiln/state/shroudforge.json", br#"{"mode":"failed","startupPrepared":false,"pid":20180,"updated":1797353803}"#);
    fx.write("shroudforge/state.json", br#"{"schemaVersion":1,"assets":{"schemaVersion":1,"phase":"startup","status":"failed","target":"enshrouded","completedAt":1797353803,"error":"pregame phase failed: ShroudForge: the clean copy of the game data (enshrouded.kfc.bak, enshrouded.kfc_resources.bak) cannot be used: it is of game version 1321983, the game's files are of 1326332; and the game's current files are not the files Steam installed for build 27410447. Verify the game files in Steam, then start again"}}"#);

    let new_tag = b"1326332|^/game38/branches/release_1.0|2026-12-15T11:32:45.315061Z";
    let old_tag = b"1321983|^/game38/branches/release_1.0|2026-12-08T14:44:10.957942Z";
    let new_kfc = kfc4_header(9_469_952, new_tag);
    let old_kfc = kfc4_header(9_469_952, old_tag);
    fx.write(DATA_FILES[0], &new_kfc);
    fx.write(BACKUP_FILES[0], &old_kfc);
    fx.write(DATA_FILES[1], b"");
    fx.write(BACKUP_FILES[1], b"");
    for (rel, bytes) in [(DATA_FILES[1], 218_185_728u64), (BACKUP_FILES[1], 217_018_368u64)] {
        std::fs::OpenOptions::new().write(true).open(fx.game.join(rel)).unwrap().set_len(bytes).unwrap();
    }
    fx.write("enshrouded_056.dat", b"shroudforge-container");
    fx.write("enshrouded.kfc.prepared.json", &serde_json::to_vec(&serde_json::json!({
        "scheme": "kiln-sf-prepared 3", "target": "enshrouded", "build": "27234833",
        "files": {
            "kfc": {"size": 9_469_952, "modified": "1", "sha256": crate::hash::sha256_hex(b"old-sf-kfc")},
            "kfcResources": {"size": 218_185_728, "modified": "1", "sha256": crate::hash::sha256_hex(b"edge-only")},
            "kfcBackup": {"size": 9_469_952, "modified": "1"},
            "kfcResourcesBackup": {"size": 217_018_368, "modified": "1"}
        }
    })).unwrap());
    fx.write("enshrouded.kfc.baseline.json", &serde_json::to_vec(&serde_json::json!({
        "scheme": "kiln-sf-baseline 1", "target": "enshrouded", "madeAt": 1796814544,
        "files": {
            "header": {"size": 9_469_952, "modified": "1", "sha256": crate::hash::sha256_hex(&old_kfc), "sha1": hex_sha1(&old_kfc)},
            "resources": {"size": 217_018_368, "modified": "1", "sha256": crate::hash::sha256_hex(b"clean"), "sha1": "0".repeat(40)}
        }
    })).unwrap());
    fx.write("enshrouded.kfc.change-journal.json", br#"{"format":2,"dialect":"shroudforge"}"#);
    fx.write("enshrouded.exe", b"exe");
    let exe_sha = crate::hash::sha256_hex(b"exe");
    let key = &crate::hash::sha256_hex(&[exe_sha.as_bytes(), b"\n", new_tag].concat())[..32];
    let cook_dir = format!("kiln/data/boot-gamedata/{key}");
    fx.write(&format!("{cook_dir}/index.json"), &serde_json::to_vec(&serde_json::json!({"format":1,"exeSha256":exe_sha,"key":key})).unwrap());
    fx.steam_lists(&new_kfc, 217_018_368);

    let expected_mods = ["eml-pack-a", "eml-pack-b", "eml-pack-c", "sf-mod-a", "sf-mod-b", "eml-routed-d"];

    // 1. Pre-Play quick check catches the same-size changed header within budget and names all 6 mods.
    let q = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q.timed_out, "{} ms", q.ms);
    let qf = q.findings.iter().find(|f| f.id == MIXED_ID).expect("quick check must catch ShroudForge mixed pair");
    assert_eq!(qf.args["file"], DATA_FILES[1]);
    assert_eq!(qf.args["size"], "218185728");
    assert_eq!(qf.args["steamSize"], "217018368");
    assert!(qf.text.contains("Verify integrity of game files"), "{}", qf.text);
    assert!(!qf.text.contains("Affected EML mods"), "must cover ShroudForge mods too: {}", qf.text);
    for m in expected_mods {
        assert!(qf.args["mods"].contains(m), "missing {m} in {}", qf.args["mods"]);
        assert!(qf.text.contains(m), "missing {m} in {}", qf.text);
    }
    assert!(!qf.args["mods"].contains("disabled-sf-mod"));

    // 2. Full Doctor scan refuses repair-eml (no exact whole-file ownership proof for ShroudForge resources),
    // offers steam-verify, names all 6 mods, and modifies nothing.
    let sf = fx.finding(MIXED_ID).expect("full scan must catch ShroudForge mixed pair");
    assert_eq!(sf.fix.as_ref().unwrap().action.as_deref(), Some("steam-verify"));
    for m in expected_mods {
        assert!(sf.args["mods"].contains(m), "missing {m} in {}", sf.args["mods"]);
    }
    assert_eq!(fx.read("enshrouded_056.dat"), "shroudforge-container");
    assert!(fx.game.join(&cook_dir).is_dir());
    assert!(!fx.game.join(BACKUPS).exists());

    // 3. Even if Steam's depotcache manifest is unavailable after the failure, stale header + SF failure still warns.
    std::fs::remove_file(fx.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest"))).unwrap();
    let fallback = fx.finding(MIXED_ID).expect("no-manifest fallback must warn on stale ShroudForge mixed pair");
    assert_eq!(fallback.fix.as_ref().unwrap().action.as_deref(), Some("steam-verify"));
    for m in expected_mods {
        assert!(fallback.args["mods"].contains(m), "missing {m} in {}", fallback.args["mods"]);
    }
}

#[test]
fn hotfix9_proton_mixed_pair_and_case_variants_work_end_to_end() {
    let mut fx = Fx::new("hotfix9-proton", Platform::Proton);
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(acf, text.replace("777", "27410447")).unwrap();
    fx.install.build_id = Some("27410447".into());
    fx.profile_with_eml();

    let new_kfc = kfc4_header(64, b"1326332|release_1.0|2026-12-15");
    let old_kfc = kfc4_header(64, b"1321983|release_1.0|2026-12-08");
    fx.write("ENSHROUDED.KFC", &new_kfc);
    fx.write("ENSHROUDED.KFC_RESOURCES", PATCHED);
    fx.write("ENSHROUDED.KFC.BAK", &old_kfc);
    fx.write("Enshrouded.KFC_RESOURCES.Bak", CLEAN);
    fx.write("Enshrouded.exe", b"proton client exe");
    let exe_sha = crate::hash::sha256_hex(b"proton client exe");
    let key = &crate::hash::sha256_hex(format!("{exe_sha}\n1326332|release_1.0|2026-12-15").as_bytes())[..32];
    let cook_dir = format!("kiln/data/boot-gamedata/{key}");
    fx.write(&format!("{cook_dir}/index.json"), &serde_json::to_vec(&serde_json::json!({"format":1,"exeSha256":exe_sha,"key":key})).unwrap());
    fx.write(&format!("{cook_dir}/items.data"), b"stale-proton-cook");
    fx.write("kiln/data/boot-gamedata/other-build/items.data", b"keep-me");
    fx.write(RECEIPT, &serde_json::to_vec(&serde_json::json!({
        "format": 1, "stem": "enshrouded", "files": {
            (DATA_FILES[0]): {"size": 64, "sha256": crate::hash::sha256_hex(b"modified-proton-header")},
            (DATA_FILES[1]): {"size": PATCHED.len(), "sha256": crate::hash::sha256_hex(PATCHED)}
        }, "backups": {
            (BACKUP_FILES[0]): {"size": 64, "sha256": crate::hash::sha256_hex(&old_kfc)},
            (BACKUP_FILES[1]): {"size": CLEAN.len(), "sha256": crate::hash::sha256_hex(CLEAN)}
        }
    })).unwrap());
    list_pair(&fx, &new_kfc, CLEAN);

    let q = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q.timed_out);
    assert!(q.findings.iter().any(|f| f.id == MIXED_ID), "quick check must handle Proton case variants");

    let f = fx.finding(MIXED_ID).expect("full scan must offer repair-eml on Proton");
    assert_eq!(f.fix.as_ref().unwrap().action.as_deref(), Some("repair-eml"));
    assert_eq!(f.args.get("snapshot").map(String::as_str), Some(cook_dir.as_str()));

    let rec = repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).unwrap();
    assert_eq!(rec.state, RecordState::Done);
    assert_eq!(fx.read("ENSHROUDED.KFC_RESOURCES").as_bytes(), CLEAN);
    assert_eq!(fx.read(&rec.files[0].backup).as_bytes(), PATCHED);
    assert!(!fx.game.join(&cook_dir).exists());
    assert_eq!(fx.read(&format!("{BACKUPS}/{}/boot-gamedata/items.data", rec.id)), "stale-proton-cook");
    assert_eq!(fx.read("kiln/data/boot-gamedata/other-build/items.data"), "keep-me");
    assert!(fx.finding(MIXED_ID).is_none());
}

#[test]
fn hotfix9_quick_catches_rollback_and_same_version_baseline_mismatch() {
    let fx = mixed("hotfix9-rollback-and-samever");
    let older_kfc = kfc4_header(9_469_952, b"1321983|release_1.0|2026-12-08");
    let newer_kfc = kfc4_header(9_469_952, b"1326332|release_1.0|2026-12-15");
    fx.write(DATA_FILES[0], &older_kfc);
    fx.write(BACKUP_FILES[0], &newer_kfc);
    fx.steam_lists(&older_kfc, 217_018_368);
    for (rel, bytes) in [(DATA_FILES[1], 217_948_160u64), (BACKUP_FILES[1], 217_018_368u64)] {
        std::fs::OpenOptions::new().write(true).open(fx.game.join(rel)).unwrap().set_len(bytes).unwrap();
    }
    // Rollback (live revision < saved revision): caught quickly without hashing 9.47 MiB.
    let q = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q.timed_out && q.ms < quick::TEST_CHEAP_MS, "{} ms", q.ms);
    assert!(q.findings.iter().any(|f| f.id == MIXED_ID), "rollback must be flagged");

    // Same-version-tag, same-size update (dev.30.6 shape) with baseline.json recording the older SHA-1.
    let mut same_ver_new = older_kfc.clone();
    *same_ver_new.last_mut().unwrap() = 0x7f;
    fx.write(DATA_FILES[0], &same_ver_new);
    fx.write(BACKUP_FILES[0], &older_kfc);
    fx.steam_lists(&same_ver_new, 217_018_368);
    fx.write("enshrouded.kfc.baseline.json", &serde_json::to_vec(&serde_json::json!({
        "scheme": "kiln-sf-baseline 1", "target": "enshrouded", "madeAt": 1796814544,
        "files": {
            "header": {"size": 9_469_952, "modified": "1", "sha256": "a".repeat(64), "sha1": hex_sha1(&older_kfc)},
            "resources": {"size": 217_018_368, "modified": "1", "sha256": "b".repeat(64), "sha1": "0".repeat(40)}
        }
    })).unwrap());
    let q2 = quick::check(&fx.input(), std::time::Duration::from_secs(5));
    assert!(q2.findings.iter().any(|f| f.id == MIXED_ID), "same-version baseline mismatch must be flagged");

    // Matching backup and baseline stay clean and fast.
    fx.write(BACKUP_FILES[0], &same_ver_new);
    fx.write("enshrouded.kfc.baseline.json", &serde_json::to_vec(&serde_json::json!({
        "scheme": "kiln-sf-baseline 1", "target": "enshrouded", "madeAt": 1796814544,
        "files": {
            "header": {"size": 9_469_952, "modified": "1", "sha256": "a".repeat(64), "sha1": hex_sha1(&same_ver_new)},
            "resources": {"size": 217_018_368, "modified": "1", "sha256": "b".repeat(64), "sha1": "0".repeat(40)}
        }
    })).unwrap());
    let q3 = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q3.timed_out && !q3.findings.iter().any(|f| f.id == MIXED_ID));
}

#[test]
fn hotfix9_clean_rollback_cleans_staging_and_no_manifest_eml_sets_reason_and_respects_boot_pid() {
    let fx = mixed("hotfix9-clean-unwind");
    let f = fx.finding(MIXED_ID).unwrap();
    mixed::AFTER_PUBLISH.with(|hook| hook.set(Some(|g| {
        std::fs::write(g.join(RECEIPT), b"{}").unwrap();
    })));
    assert!(repair(&fx.input(), MIXED_ID, &token(&f), By::Launcher, &no_open).is_err());
    let failed = history(&fx.game).remove(0);
    assert_eq!(failed.state, RecordState::Failed);
    assert!(failed.files.is_empty(), "clean rollback must not point at a moved backup: {:?}", failed.files);
    assert!(!fx.game.join(format!("{BACKUPS}/{}", failed.id)).exists(), "clean rollback must remove staged copy and empty dir");

    // ShroudForge becoming active after publish must also abort and roll back cleanly.
    let fx2 = mixed("hotfix9-sf-race");
    let f2 = fx2.finding(MIXED_ID).unwrap();
    mixed::AFTER_PUBLISH.with(|hook| hook.set(Some(|g| {
        std::fs::create_dir_all(g.join("kiln/plugins/shroudforge")).unwrap();
        std::fs::write(g.join("kiln/plugins/kiln-shroudforge.dll"), b"p").unwrap();
        std::fs::write(g.join("kiln/plugins/shroudforge/shroudforge-runtime.dll"), b"r").unwrap();
        std::fs::write(g.join(crate::paths::game::PROFILE), br#"{"format":1,"id":"p","generation":2,"dropins":false,"mods":{"shroudforge":[{"id":"sf-a","path":"mods/sf-a","enabled":true}]}}"#).unwrap();
    })));
    assert!(repair(&fx2.input(), MIXED_ID, &token(&f2), By::Launcher, &no_open).is_err());
    assert_eq!(fx2.read(DATA_FILES[1]).as_bytes(), PATCHED);

    // No-manifest EML fallback uses a localized reason and ignores stale eml.json from an older boot pid.
    let fx3 = mixed("hotfix9-eml-fallback");
    std::fs::remove_file(fx3.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest"))).unwrap();
    fx3.write("kiln/state/boot.json", br#"{"pid": 200}"#);
    fx3.write(crate::prestart::EML_JSON, br#"{"pid": 100, "phase":"failed","error":"create_backup: the game's files are different. Verify the game files in Steam"}"#);
    assert!(fx3.finding(MIXED_ID).is_none(), "stale eml.json from an earlier pid must not fire");
    fx3.write(crate::prestart::EML_JSON, br#"{"pid": 200, "phase":"failed","error":"create_backup: the game's files are different. Verify the game files in Steam"}"#);
    let fb = fx3.finding(MIXED_ID).expect("current boot pid eml backup failure must fire");
    assert_eq!(fb.args.get("reason").map(String::as_str), Some("emlBackup"));
}

// ---------------------------------------------------------------- incomplete EMF mods

fn kiln_proxy_dll() -> Vec<u8> {
    crate::pe::build_test_dll(&["KilnProxyInfo", "DirectInput8Create"], b"")
}

fn emf_mod_dll() -> Vec<u8> {
    crate::pe::build_test_dll(&["emf_mod_load"], b"")
}

fn setup_kiln_with_profile(fx: &Fx, profile_json: &[u8]) {
    fx.write("dinput8.dll", &kiln_proxy_dll());
    fx.write(crate::paths::game::PROFILE, profile_json);
}

#[test]
fn incomplete_emf_missing_dll_is_diagnosed_in_full_scan_only() {
    let fx = Fx::new("incomplete-emf", Platform::Windows);
    setup_kiln_with_profile(
        &fx,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": ["emf"], "mods": {}}"#,
    );
    let mod_json = br#"{"id":"big_stacks","name":"Big Stacks","version":"1.0.0","emf":20}"#;
    fx.write("emf/mods/big_stacks/mod.json", mod_json);
    fx.write("emf/mods/big_stacks/big_stacks.cpp", b"// source only");

    let s = fx.scan();
    let f = s
        .findings
        .iter()
        .find(|f| f.id == "incomplete-emf-mods")
        .unwrap_or_else(|| panic!("expected incomplete-emf-mods finding, got: {s:#?}"));
    assert_eq!(f.check, Check::IncompleteEmfMods);
    assert_eq!(serde_json::to_value(f.check).unwrap(), "incomplete-emf-mods");
    assert_eq!(f.level, Level::Warning);
    assert!(f.title.contains("1 incomplete EMF mod"), "{}", f.title);
    assert!(f.text.contains("big_stacks"), "{}", f.text);
    assert!(f.text.contains("emf/mods/big_stacks"), "{}", f.text);
    assert!(f.text.contains("big_stacks.dll"), "{}", f.text);
    assert!(f.text.contains(r"game\emf\mods\big_stacks\"), "{}", f.text);
    assert_eq!(f.args.get("count").map(String::as_str), Some("1"));
    assert_eq!(f.args.get("mods").map(String::as_str), Some("big_stacks"));
    assert_eq!(f.args.get("paths").map(String::as_str), Some("emf/mods/big_stacks"));
    assert_eq!(
        f.args.get("details").map(String::as_str),
        Some("big_stacks (emf/mods/big_stacks: big_stacks.dll)")
    );
    assert_eq!(f.args.get("targets").map(String::as_str), Some(r"game\emf\mods\big_stacks\"));

    let fix = f.fix.as_ref().expect("advice fix");
    assert_eq!(fix.kind, FixKind::Advice);
    assert!(fix.action.is_none());
    assert!(fix.changes.is_empty());
    assert!(!fix.undo);
    assert!(!fix.game_closed);
    assert!(fix.blocked.is_none());
    let joined_steps = fix.steps.join("\n");
    assert!(joined_steps.contains(r"game\emf\mods\big_stacks\"), "{joined_steps}");
    assert!(joined_steps.contains("Library"), "{joined_steps}");
    assert!(joined_steps.contains("emf/mods/big_stacks"), "{joined_steps}");

    // Advice findings never trigger automatic deletion or repair, and do not appear in doctor-offers.
    let err = repair(&fx.input(), &f.id, &fix.token, By::Launcher, &no_open).unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused);
    assert_eq!(std::fs::read(fx.game.join("emf/mods/big_stacks/mod.json")).unwrap(), mod_json);
    assert!(fx.game.join("emf/mods/big_stacks/big_stacks.cpp").is_file());
    assert!(report_finding(&s).is_none());

    // Routine startup quick check stays light and never walks mod folders for incomplete EMF mods.
    let q = quick::check(&fx.input(), std::time::Duration::from_secs(5));
    assert!(
        q.findings.iter().all(|qf| qf.id != "incomplete-emf-mods"),
        "quick check must not add startup EMF directory scans: {q:#?}"
    );

    // Still diagnosed when EMF drop-ins are off, without duplicating into unlisted-mods.
    fx.write(
        crate::paths::game::PROFILE,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {}}"#,
    );
    let off_scan = fx.scan();
    assert!(off_scan.findings.iter().any(|x| x.id == "incomplete-emf-mods"));
    assert!(
        off_scan.findings.iter().all(|x| x.id != "unlisted-mods"),
        "incomplete EMF folder must not also trigger unlisted-mods: {off_scan:#?}"
    );

    // Coexists cleanly with a real unlisted complete mod: each finding lists only its own mod.
    fx.write(
        "emf/mods/working_mod/mod.json",
        br#"{"id":"working_mod","name":"Working Mod","version":"1.0.0","emf":20}"#,
    );
    fx.write("emf/mods/working_mod/working_mod.dll", &emf_mod_dll());
    let mixed = fx.scan();
    let inc = mixed.findings.iter().find(|x| x.id == "incomplete-emf-mods").unwrap();
    let unl = mixed.findings.iter().find(|x| x.id == "unlisted-mods").unwrap();
    assert_eq!(inc.args["mods"], "big_stacks");
    assert_eq!(unl.args["mods"], "Working Mod");

    // Multiple incomplete EMF mods (missing DLL + missing Lua main + custom DLL in mods/).
    fx.write(
        "emf/mods/missing_lua/mod.json",
        br#"{"id":"missing_lua","version":"1.0.0","main":"scripts/main.lua"}"#,
    );
    fx.write(
        "mods/custom_emf/mod.json",
        br#"{"id":"custom_emf","version":"1.0.0","emf":20,"dll":"custom.dll"}"#,
    );
    let multi = fx.finding("incomplete-emf-mods").expect("multiple incomplete EMF mods");
    assert_eq!(multi.args["count"], "3");
    for needle in [
        "big_stacks",
        "missing_lua",
        "custom_emf",
        "emf/mods/big_stacks",
        "emf/mods/missing_lua",
        "mods/custom_emf",
        "big_stacks.dll",
        "scripts/main.lua",
        "custom.dll",
    ] {
        assert!(multi.args["details"].contains(needle), "missing {needle} in {}", multi.args["details"]);
    }
    let multi_steps = multi.fix.as_ref().unwrap().steps.join("\n");
    assert!(multi_steps.contains(r"game\emf\mods\big_stacks\"), "{multi_steps}");
    assert!(multi_steps.contains(r"game\emf\mods\custom_emf\"), "{multi_steps}");
    assert!(multi_steps.contains(".lua"), "{multi_steps}");

    // Still diagnosed before any active profile file exists, without triggering unlisted-mods.
    std::fs::remove_file(fx.game.join(crate::paths::game::PROFILE)).unwrap();
    let no_profile = fx.scan();
    assert!(no_profile.findings.iter().any(|x| x.id == "incomplete-emf-mods"));
    assert!(no_profile.findings.iter().all(|x| x.id != "unlisted-mods"));

    // Coexists cleanly with an outside loader (shares the same found::scan result).
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &eml_loader());
    let with_loader = fx.scan();
    assert!(with_loader.findings.iter().any(|x| x.id == "outside-loader-eml"));
    assert!(with_loader.findings.iter().any(|x| x.id == "incomplete-emf-mods"));

    // Standalone incomplete EMF Lua mod (missing main .lua file) gives Lua-specific wording and steps.
    let lua_fx = Fx::new("incomplete-emf-lua", Platform::Windows);
    setup_kiln_with_profile(
        &lua_fx,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": ["emf"], "mods": {}}"#,
    );
    lua_fx.write(
        "emf/mods/my_lua/mod.json",
        br#"{"id":"my_lua","version":"1.0.0","main":"main.lua"}"#,
    );
    let lua_f = lua_fx.finding("incomplete-emf-mods").expect("incomplete EMF Lua mod");
    assert_eq!(lua_f.check, Check::IncompleteEmfMods);
    assert!(lua_f.text.contains("main.lua"), "{}", lua_f.text);
    assert!(!lua_f.args.contains_key("targets"));
    assert!(lua_f.fix.as_ref().unwrap().steps.join("\n").contains(".lua"));
}

#[test]
fn healthy_complete_emf_mods_report_no_incomplete_finding() {
    let fx = Fx::new("healthy-emf", Platform::Windows);
    setup_kiln_with_profile(
        &fx,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": ["emf"], "mods": {}}"#,
    );
    // Complete EMF DLL mod
    fx.write(
        "emf/mods/big_stacks/mod.json",
        br#"{"id":"big_stacks","name":"Big Stacks","version":"1.0.0","emf":20}"#,
    );
    fx.write("emf/mods/big_stacks/big_stacks.dll", &emf_mod_dll());
    // Complete EMF Lua mod + lua host
    fx.write(
        "emf/mods/lua/mod.json",
        br#"{"id":"lua","name":"EMF Lua","version":"1.33.0","emf":20}"#,
    );
    fx.write("emf/mods/lua/lua.dll", &emf_mod_dll());
    fx.write(
        "emf/mods/beastmaster/mod.json",
        br#"{"id":"beastmaster","name":"Beastmaster","version":"1.0.0","main":"main.lua"}"#,
    );
    fx.write("emf/mods/beastmaster/main.lua", b"return {}");
    // Bare EMF DLL and helper-only docs folder
    fx.write("emf/mods/bare_emf.dll", &emf_mod_dll());
    fx.write("emf/mods/docs/README.txt", b"Install guide");

    let s = fx.scan();
    assert!(
        s.findings.iter().all(|f| f.id != "incomplete-emf-mods" && f.id != "unlisted-mods"),
        "healthy EMF install must stay clean: {s:#?}"
    );
}

#[test]
fn unsupported_and_disabled_mods_do_not_trigger_incomplete_emf() {
    let fx = Fx::new("unsupported-disabled-emf", Platform::Windows);
    setup_kiln_with_profile(
        &fx,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": ["emf"], "mods": {"emf": [{"id": "disabled_in_profile", "path": "lib/disabled_in_profile", "enabled": false}]}}"#,
    );
    // Unsupported Ember mod (FoundState::CannotRun, ModKind::Ember)
    fx.write("ember/mods/chests/chests.dll", &crate::pe::build_test_dll(&["init"], b""));
    // Unsupported non-Lua EMF script mod (FoundState::CannotRun)
    fx.write(
        "emf/mods/py_script/mod.json",
        br#"{"id":"py_script","version":"1.0.0","main":"main.py"}"#,
    );
    fx.write("emf/mods/py_script/main.py", b"print('hi')");
    // Invalid EMF manifest (not a missing DLL / missing Lua main case)
    fx.write(
        "emf/mods/bad_id/mod.json",
        br#"{"id":"Bad Id!","version":"1.0.0","emf":20}"#,
    );
    // Non-EMF broken folder (FoundState::CannotRun)
    fx.write("mods/stuff/broken.lua", b"return {}");
    // Complete EMF mod disabled in the active profile (FoundState::InProfile)
    fx.write(
        "emf/mods/disabled_in_profile/mod.json",
        br#"{"id":"disabled_in_profile","name":"Disabled Mod","version":"1.0.0","emf":20}"#,
    );
    fx.write("emf/mods/disabled_in_profile/disabled_in_profile.dll", &emf_mod_dll());
    // Kiln-disabled folder marker (skipped by found::scan)
    fx.write(
        "emf/mods/kiln_disabled/mod.json",
        br#"{"id":"kiln_disabled","version":"1.0.0","emf":20}"#,
    );
    fx.write(&format!("emf/mods/kiln_disabled/{}", crate::paths::game::DISABLED_MARKER), b"");
    // Complete EMF Lua mod whose lua host is missing (FoundState::Off, not incomplete)
    fx.write(
        "emf/mods/no_host_lua/mod.json",
        br#"{"id":"no_host_lua","name":"No Host Lua","version":"1.0.0","main":"main.lua"}"#,
    );
    fx.write("emf/mods/no_host_lua/main.lua", b"return {}");
    #[cfg(unix)]
    std::os::unix::fs::symlink(
        fx.game.join("emf/mods/disabled_in_profile"),
        fx.game.join("emf/mods/linked_mod"),
    )
    .unwrap();

    let s = fx.scan();
    assert!(
        s.findings.iter().all(|f| f.id != "incomplete-emf-mods"),
        "unsupported or disabled mods must not trigger incomplete-emf-mods: {s:#?}"
    );
    // The complete Lua mod without its lua host still surfaces as unlisted-mods (FoundState::Off), not incomplete.
    let unlisted = s.findings.iter().find(|f| f.id == "unlisted-mods").expect("lua mod without host is Off");
    assert_eq!(unlisted.args["mods"], "No Host Lua");
}

#[test]
fn rejected_incomplete_emf_import_leaves_no_residue_for_doctor() {
    let fx = Fx::new("rejected-import-emf", Platform::Windows);
    fx.write("dinput8.dll", &kiln_proxy_dll());
    let p = crate::profile::create(&fx.dirs, "Main", None).unwrap();
    crate::profile::activate(&fx.dirs, &p.id, &fx.install).unwrap();

    let download = fx.root.join("downloads/mods/big_stacks");
    std::fs::create_dir_all(&download).unwrap();
    std::fs::write(
        download.join("mod.json"),
        br#"{"id":"big_stacks","name":"Big Stacks","version":"1.0.0","emf":20}"#,
    )
    .unwrap();

    let report = crate::quick::add(&fx.dirs, &fx.install, &[download], &mut crate::task::NoProgress).unwrap();
    assert!(report.import.imported.is_empty(), "{report:#?}");
    assert_eq!(report.import.skipped.len(), 1, "{report:#?}");
    assert!(report.import.skipped[0].reason.contains("big_stacks.dll"), "{report:#?}");
    assert!(!fx.game.join("emf/mods/big_stacks").exists(), "rejected import must leave no residue");

    let s = fx.scan();
    assert!(
        s.findings.iter().all(|f| f.id != "incomplete-emf-mods" && f.id != "unlisted-mods"),
        "rejected import must leave Doctor clean: {s:#?}"
    );
}

// ---------------------------------------------------------------- conditional startup loader diagnosis (UAL / KR-CDJJ)

fn ual_loader_dll() -> Vec<u8> {
    crate::pe::build_test_dll(&["XInputGetState", "IsUltimateASILoader"], b"")
}

fn generic_xinput_dll() -> Vec<u8> {
    crate::pe::build_test_dll(&["XInputGetState"], b"generic xinput wrapper")
}

fn modified_eml_loader_dll() -> Vec<u8> {
    crate::pe::build_test_dll(
        &["MiniDumpWriteDump"],
        b"EML_LOG_FILE_PATH crates\\mod-loader-runtime\\src\\lib.rs crates\\mod-loader-runtime\\src\\native\\holster.rs m182-holster m182_native.json",
    )
}

fn kr_cdjj_failed_ual_fixture(name: &str, platform: Platform) -> Fx {
    let fx = Fx::new(name, platform);
    fx.write("dinput8.dll", &kiln_proxy_dll());
    fx.write("xinput9_1_0.dll", &ual_loader_dll());
    fx.write("plugins/MoveFullChests.asi", b"MZ synthetic asi plugin");
    fx.write(
        "kiln/state/boot.json",
        br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","chain":[{"path":"..\\xinput9_1_0.dll","source":"chain","status":"loaded"}]}"#,
    );
    fx.write(
        "kiln/state/progress.json",
        br#"{"format":1,"pid":4200,"started":"2026-12-15T12:00:00Z","side":"client","kiln":"0.2.0-dev.33.6+20261215.test","state":"loading","stage":"game"}"#,
    );
    fx.write("kiln/state/overlay-start.guard", b"5 1 2 0 0 0 0.2.0-dev.33.6+20261215.test hash123\n");
    fx.write(
        "kiln/logs/kiln.log",
        b"[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
          [I 12:00:00.010] [kiln] side: client\r\n\
          [I 12:00:00.200] [kiln] boot complete; handing control to the game\r\n\
          [I 12:00:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n",
    );
    fx
}

#[test]
fn ual_failed_pre_device_startup_is_diagnosed_conditionally_as_non_blocking_advice() {
    let fx = kr_cdjj_failed_ual_fixture("ual-kr-cdjj-positive", Platform::Windows);
    let ual_before = std::fs::read(fx.game.join("xinput9_1_0.dll")).unwrap();
    let asi_before = std::fs::read(fx.game.join("plugins/MoveFullChests.asi")).unwrap();

    let s = fx.scan();
    let f = s.findings.iter().find(|f| f.id == "startup-loader-ual").expect("startup-loader-ual finding");
    assert_eq!(f.check, Check::StartupLoader);
    assert_eq!(serde_json::to_value(f.check).unwrap(), "startup-loader");
    assert_eq!(f.level, Level::Warning);
    assert_eq!(f.args.get("loader").map(String::as_str), Some("Ultimate ASI Loader"));
    assert_eq!(f.args.get("file").map(String::as_str), Some("xinput9_1_0.dll"));
    assert_eq!(f.args.get("stage").map(String::as_str), Some("after Vulkan instance creation"));
    assert_eq!(f.args.get("plugins").map(String::as_str), Some("MoveFullChests.asi"));
    assert!(f.text.contains("xinput9_1_0.dll"), "{}", f.text);
    assert!(f.text.contains("Ultimate ASI Loader"), "{}", f.text);
    assert!(f.text.contains(".asi"), "{}", f.text);
    assert!(f.text.contains("MoveFullChests.asi"), "{}", f.text);
    assert!(!f.text.contains("(before the game created its graphics device"), "no redundant stage text: {}", f.text);

    let fix = f.fix.as_ref().expect("advice fix");
    assert_eq!(fix.kind, FixKind::Advice);
    assert!(fix.action.is_none());
    assert!(fix.changes.is_empty());
    assert!(!fix.undo);
    assert!(!fix.game_closed);
    assert!(fix.steps.join("\n").contains("MoveFullChests.asi"));
    assert!(fix.steps.join("\n").contains("xinput9_1_0.dll"));
    assert!(fix.steps.join("\n").contains("moved aside to tell whether the loader or a plugin"));

    // Never auto-removes UAL or plugins; Doctor repair refuses Advice and report_finding omits it.
    let err = repair(&fx.input(), &f.id, &fix.token, By::Launcher, &no_open).unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused);
    assert_eq!(std::fs::read(fx.game.join("xinput9_1_0.dll")).unwrap(), ual_before);
    assert_eq!(std::fs::read(fx.game.join("plugins/MoveFullChests.asi")).unwrap(), asi_before);
    assert!(report_finding(&s).is_none());

    // Pre-Play quick check stays non-blocking and never surfaces startup-loader-ual.
    let q = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q.timed_out, "{} ms", q.ms);
    assert!(q.findings.iter().all(|qf| qf.id != "startup-loader-ual"), "{q:#?}");

    // Guarded second start after a pre-device crash still triggers.
    fx.write("kiln/state/overlay-start.guard", b"5 2 0 2 1 0 0.2.0-dev.33.6+20261215.test hash123\n");
    assert!(fx.finding("startup-loader-ual").is_some());

    // Complete guard without overlay-off stays silent even if progress stayed loading (never masks a healthy/late session).
    fx.write("kiln/state/overlay-start.guard", b"5 0 7 0 0 0 0.2.0-dev.33.6+20261215.test hash123\n");
    fx.write(
        "kiln/logs/kiln.log",
        b"[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
          [I 12:00:00.010] [kiln] side: client\r\n\
          [I 12:00:00.200] [kiln] boot complete; handing control to the game\r\n",
    );
    assert!(fx.finding("startup-loader-ual").is_none());

    // ui.overlay = "off" follow-up crash: prior complete guard does not mask a current unfinished loading start when overlay drawing was off.
    fx.write(
        "kiln/logs/kiln.log",
        b"[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
          [I 12:00:00.010] [kiln] side: client\r\n\
          [I 12:00:00.100] [service:kiln-ui.dll] ui: the overlay's drawing is off: turned off in Kiln's settings (kiln.json ui.overlay); key bindings still work\r\n\
          [I 12:00:00.200] [kiln] boot complete; handing control to the game\r\n",
    );
    let off_f = fx.finding("startup-loader-ual").expect("ui.overlay off follow-up crash");
    assert_eq!(off_f.args.get("stage").map(String::as_str), Some("during early game startup"));
    assert!(!off_f.text.contains("(before the game created its graphics device"), "{}", off_f.text);
}

#[test]
fn ual_diagnosis_stays_silent_on_healthy_runs_non_ual_dlls_and_unrelated_failures() {
    // 1. Fresh healthy UAL install (no prior launch evidence at all): silent.
    {
        let fx = Fx::new("ual-fresh-healthy", Platform::Windows);
        fx.write("dinput8.dll", &kiln_proxy_dll());
        fx.write("xinput9_1_0.dll", &ual_loader_dll());
        fx.write("plugins/MoveFullChests.asi", b"MZ");
        assert!(fx.finding("startup-loader-ual").is_none());
    }

    // 2. Healthy UAL install whose last start reached the device and main menu: silent.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-healthy-menu", Platform::Windows);
        fx.write(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":4200,"started":"2026-12-15T12:00:00Z","side":"client","kiln":"0.2.0-dev.33.6+20261215.test","state":"ready","stage":"menu"}"#,
        );
        fx.write("kiln/state/overlay-start.guard", b"5 0 7 0 0 0 0.2.0-dev.33.6+20261215.test hash123\n");
        fx.write(
            "kiln/logs/kiln.log",
            b"[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
              [I 12:00:00.200] [kiln] boot complete; handing control to the game\r\n\
              [I 12:00:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n\
              [I 12:00:01.200] [service:kiln-ui.dll] ui: game Vulkan device 000000000A0EDCB0 (3 queue families requested, functions ok; 1 live)\r\n\
              [I 12:00:03.000] [service:kiln-ui.dll] ui: main menu drew: told the start's progress (rc 0)\r\n",
        );
        assert!(fx.finding("startup-loader-ual").is_none());
    }

    // 3. Previously failed, then healthy retry: silent.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-retry-healthy", Platform::Windows);
        fx.write(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":4200,"started":"2026-12-15T12:00:00Z","side":"client","kiln":"0.2.0-dev.33.6+20261215.test","state":"ready","stage":"menu"}"#,
        );
        fx.write("kiln/state/overlay-start.guard", b"5 3 2 2 1 0 0.2.0-dev.33.6+20261215.test hash123\n");
        assert!(fx.finding("startup-loader-ual").is_none());
    }

    // 4. Filename-only xinput9_1_0.dll (not PE-classified as UAL): silent even on pre-device crash.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-filename-only", Platform::Windows);
        fx.write("xinput9_1_0.dll", &generic_xinput_dll());
        assert!(fx.finding("startup-loader-ual").is_none());
    }

    // 5. Unrelated stops/failures (deliberate exitCode, safe-idle, CLR error, EML failure, skipped chain, unchained kiln/chain DLL): silent.
    for case in ["exit-code", "safe-idle", "clr-failed", "eml-failed", "chain-skipped", "chain-unloaded"] {
        let fx = kr_cdjj_failed_ual_fixture(&format!("ual-neg-{case}"), Platform::Windows);
        match case {
            "exit-code" => fx.write(
                "kiln/state/boot.json",
                br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","boot":{"exitCode":19201},"chain":[{"path":"..\\xinput9_1_0.dll","status":"loaded"}]}"#,
            ),
            "safe-idle" => fx.write(
                "kiln/state/boot.json",
                br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","safeIdle":"build unverified","chain":[{"path":"..\\xinput9_1_0.dll","status":"loaded"}]}"#,
            ),
            "clr-failed" => fx.write(
                "kiln/state/boot.json",
                br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","clr":{"started":false,"error":"hostfxr missing"},"chain":[{"path":"..\\xinput9_1_0.dll","status":"loaded"}]}"#,
            ),
            "eml-failed" => fx.write(
                crate::prestart::EML_JSON,
                br#"{"format":1,"pid":4200,"phase":"failed","error":"patch failed"}"#,
            ),
            "chain-skipped" => fx.write(
                "kiln/state/boot.json",
                br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","chain":[{"path":"..\\xinput9_1_0.dll","status":"skipped"}]}"#,
            ),
            "chain-unloaded" => {
                std::fs::remove_file(fx.game.join("xinput9_1_0.dll")).unwrap();
                fx.write("kiln/chain.ini", b"[chain]\nchain\\ual_mod.dll\n");
                fx.write("kiln/chain/ual_mod.dll", &ual_loader_dll());
                fx.write(
                    "kiln/state/boot.json",
                    br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","chain":[]}"#,
                );
            }
            _ => unreachable!(),
        }
        assert!(fx.finding("startup-loader-ual").is_none(), "case {case} must stay silent");
    }

    // 6. Under Proton, requires positive chain load AND no Wine builtin swap in proxy.log.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-proton", Platform::Proton);
        assert!(fx.finding("startup-loader-ual").is_some(), "chained + unswapped UAL on Proton fires");
        fx.write(
            "kiln/logs/proxy.log",
            b"chain: chain: requested Z:\\game\\xinput9_1_0.dll but another file was loaded in its place: Wine's own xinput9_1_0\n",
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "Wine builtin swap suppresses UAL finding");
    }

    // 7. Later Vulkan device loss (KR-95K6: ~13 min into hosted co-op, vkWaitForFences timeout / device lost,
    //    overlay guard complete, even with UAL present and kiln.log > 256 KiB): NEVER gets early-start advice.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-kr-95k6-late-device-loss", Platform::Windows);
        fx.write(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":4200,"started":"2026-12-15T12:27:00Z","side":"client","kiln":"0.2.0-dev.33.6+20261215.test","state":"ready","worldMs":18500}"#,
        );
        fx.write("kiln/state/overlay-start.guard", b"5 0 7 0 0 0 0.2.0-dev.33.6+20261215.test hash123\n");
        let mut long_log = String::from(
            "[I 12:27:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
             [I 12:27:00.010] [kiln] side: client\r\n\
             [I 12:27:00.200] [kiln] boot complete; handing control to the game\r\n\
             [I 12:27:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n\
             [I 12:27:01.200] [service:kiln-ui.dll] ui: game Vulkan device 000000000A0EDCB0 (3 queue families requested, functions ok; 1 live)\r\n\
             [I 12:27:02.000] [service:kiln-ui.dll] ui: swapchain 2560x1440 format 44 colour space 0, 3+ images, window 0000000000020282\r\n\
             [I 12:27:04.000] [service:kiln-ui.dll] ui: main menu drew: told the start's progress (rc 0)\r\n\
             [I 12:27:18.500] [kiln] tick: server world 0x12340000 started (session 1, thread 400)\r\n",
        );
        for i in 0..4500 {
            long_log.push_str(&format!("[I 12:35:{:02}.000] [mod:auto-doors] tick heartbeat entry #{i:04} padding padding padding\r\n", i % 60));
        }
        assert!(long_log.len() > crate::logs::DEFAULT_MAX_BYTES as usize);
        fx.write("kiln/logs/kiln.log", long_log.as_bytes());
        fx.write(
            "enshrouded.log",
            b"[I 12:40:00,000] [graphics] vkWaitForFences timed out after 10 s\r\n[E 12:40:00,100] [graphics] Vulkan device lost (VK_ERROR_DEVICE_LOST)\r\n",
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "KR-95K6 late device loss must stay silent");
        // Even if progress.json and overlay-start.guard were missing/removed, truncated >256 KiB kiln.log head recovery still sees ui_device.
        std::fs::remove_file(fx.game.join("kiln/state/progress.json")).unwrap();
        std::fs::remove_file(fx.game.join("kiln/state/overlay-start.guard")).unwrap();
        assert!(fx.finding("startup-loader-ual").is_none(), "head recovery of >256 KiB kiln.log must suppress late device loss");
    }

    // 8. Earlier post-device Vulkan device loss (device created before menu draw, progress still loading;
    //    and subsequent guarded start whose failed_stage >= Device): NEVER gets pre-device UAL advice.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-post-device-before-menu", Platform::Windows);
        fx.write("kiln/state/overlay-start.guard", b"5 1 4 0 0 0 0.2.0-dev.33.6+20261215.test hash123\n");
        fx.write(
            "kiln/logs/kiln.log",
            b"[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
              [I 12:00:00.200] [kiln] boot complete; handing control to the game\r\n\
              [I 12:00:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n\
              [I 12:00:01.200] [service:kiln-ui.dll] ui: game Vulkan device 000000000A0EDCB0 (3 queue families requested, functions ok; 1 live)\r\n",
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "post-device crash before menu must stay silent");

        // Next start guarded after a post-device failure (drawing off, so kiln.log has no ui_device, progress still loading).
        fx.write("kiln/state/overlay-start.guard", b"5 2 0 5 1 0 0.2.0-dev.33.6+20261215.test hash123\n");
        fx.write(
            "kiln/logs/kiln.log",
            b"[I 12:05:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
              [I 12:05:00.200] [kiln] boot complete; handing control to the game\r\n",
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "guarded start after post-device failure must stay silent");
    }

    // 9. Real-player control: UAL removed (plugins still present on disk) stays silent even if old pre-device crash logs remain.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-removed-control", Platform::Windows);
        std::fs::remove_file(fx.game.join("xinput9_1_0.dll")).unwrap();
        assert!(fx.finding("startup-loader-ual").is_none());
    }

    // 10. Stale loading progress.json from an older PID never overrides a newer boot.json.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-stale-progress-pid", Platform::Windows);
        std::fs::remove_file(fx.game.join("kiln/logs/kiln.log")).unwrap();
        fx.write(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":4100,"started":"2026-12-15T11:00:00Z","side":"client","kiln":"0.2.0-dev.33.6+20261215.test","state":"loading"}"#,
        );
        fx.write(
            "kiln/state/boot.json",
            br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"bootStarted":"2026-12-15T12:00:00Z","written":"2026-12-15T12:00:01Z","side":"client","boot":{"exitCode":19201},"chain":[{"path":"..\\xinput9_1_0.dll","status":"loaded"}]}"#,
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "newer boot.json PID must win over stale loading progress.json");
    }

    // 11. Healthy start with ui.overlay = "off" (or Locked guard) that reaches the menu and exits normally
    //     without loading a world (progress.json stays "loading", kiln.log records normal exit): stays silent.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-overlay-off-clean-exit", Platform::Windows);
        fx.write("kiln/state/overlay-start.guard", b"5 0 7 0 0 0 0.2.0-dev.33.6+20261215.test hash123\n");
        fx.write(
            "kiln/logs/kiln.log",
            b"[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6+20261215.test starting (pid 4200)\r\n\
              [I 12:00:00.010] [kiln] side: client\r\n\
              [I 12:00:00.100] [service:kiln-ui.dll] ui: the overlay's drawing is off: turned off in Kiln's settings (kiln.json ui.overlay); key bindings still work\r\n\
              [I 12:00:00.200] [kiln] boot complete; handing control to the game\r\n\
              [I 12:02:00.000] [kiln] unload: the process is exiting (ntdll!RtlExitUserProcess, exit code 0, thread 1): Kiln's own exit steps\r\n\
              [I 12:02:00.040] [kiln] unload: done in 40 ms (0 faulted, 0 given up, 0 not called); the process exits\r\n",
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "clean exit with overlay off must stay silent");
        // Even with a Locked guard (which persists across normal exits), a clean exit suppresses the warning.
        fx.write("kiln/state/overlay-start.guard", b"5 4 0 2 2 0 0.2.0-dev.33.6+20261215.test hash123\n");
        assert!(fx.finding("startup-loader-ual").is_none(), "clean exit with locked guard must stay silent");
    }

    // 12. boot.json chain path resolution handles source="emf" (game-relative) and verbatim Windows paths without
    //     conflating root DLLs with kiln/chain/ entries of the same basename.
    {
        let fx = kr_cdjj_failed_ual_fixture("ual-boot-chain-paths", Platform::Proton);
        fx.write(
            "kiln/state/boot.json",
            br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","paths":{"game":"Z:\\Games\\Enshrouded"},"chain":[{"path":"xinput9_1_0.dll","source":"emf","status":"skipped"}]}"#,
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "skipped emf-chain entry matches root UAL");

        fx.write(
            "kiln/state/boot.json",
            br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","paths":{"game":"Z:\\Games\\Enshrouded"},"chain":[{"path":"xinput9_1_0.dll","source":"emf","status":"loaded"}]}"#,
        );
        let emf_loaded = fx.finding("startup-loader-ual").expect("loaded emf-chain entry matches root UAL under Proton");
        assert_eq!(emf_loaded.args.get("file").map(String::as_str), Some("xinput9_1_0.dll"));

        // A skipped verbatim path under kiln/chain/ must not falsely suppress root xinput9_1_0.dll on Windows,
        // and a loaded verbatim path under kiln/chain/ must not prove root xinput9_1_0.dll loaded under Proton.
        fx.write(
            "kiln/state/boot.json",
            br#"{"format":1,"kiln":"0.2.0-dev.33.6+20261215.test","pid":4200,"side":"client","paths":{"game":"Z:\\Games\\Enshrouded"},"chain":[{"path":"\\\\?\\Z:\\Games\\Enshrouded\\kiln\\chain\\xinput9_1_0.dll","source":"chain","status":"loaded"}]}"#,
        );
        assert!(fx.finding("startup-loader-ual").is_none(), "loaded kiln/chain/xinput9_1_0.dll must not prove root xinput9_1_0.dll loaded under Proton");
    }
}

// ---------------------------------------------------------------- standalone EML active writer (breaks Steam Verify loop)

fn standalone_eml_fixture(name: &str) -> Fx {
    let fx = Fx::new(name, Platform::Windows);
    let clean_kfc = kfc4_header(128, b"1326332|release_1.0|2026-12-15");
    let patched_kfc = kfc4_header(192, b"1326332|release_1.0|2026-12-15");
    fx.steam_lists(&clean_kfc, 64);
    fx.write(DATA_FILES[0], &patched_kfc);
    fx.write(DATA_FILES[1], &[7u8; 96]);
    // Upstream standalone EML keeps enshrouded.kfc.bak without enshrouded.kfc_resources.bak.
    fx.write(BACKUP_FILES[0], &clean_kfc);
    fx.write("dbghelp.dll", &eml_loader());
    fx.write("kiln/state/boot.json", br#"{"format":1,"pid":5100,"side":"client"}"#);
    fx.write(
        crate::prestart::EML_JSON,
        br#"{
            "format": 1,
            "pid": 5100,
            "phase": "aside",
            "aside": "C:\\Games\\Enshrouded\\dbghelp.dll is loaded: EML's own loader patched the game files this start",
            "loaders": ["C:\\Games\\Enshrouded\\dbghelp.dll"],
            "mods": [
                {"id": "better-gliders", "state": "aside"},
                {"id": "off-mod", "state": "disabled"}
            ]
        }"#,
    );
    fx
}

#[test]
fn standalone_eml_active_writer_names_writer_and_avoids_steam_verify_loop_in_full_and_quick() {
    let fx = standalone_eml_fixture("standalone-eml-positive");
    fx.profile_with_eml();
    let loader_before = std::fs::read(fx.game.join("dbghelp.dll")).unwrap();

    // 1. Full Doctor scan names dbghelp.dll, lists both profile + eml.json mods, uses Warning + Advice (no steam-verify).
    let s = fx.scan();
    let f = s.findings.iter().find(|f| f.id == MIXED_ID).expect("game-data-not-steam finding");
    assert_eq!(f.level, Level::Warning);
    assert_eq!(f.args.get("reason").map(String::as_str), Some("standaloneEml"));
    assert_eq!(f.args.get("writerFile").map(String::as_str), Some("dbghelp.dll"));
    assert!(f.args["writer"].contains("dbghelp.dll"), "{}", f.args["writer"]);
    assert!(f.args["mods"].contains("some-eml-mod"), "{}", f.args["mods"]);
    assert!(f.args["mods"].contains("better-gliders"), "{}", f.args["mods"]);
    assert!(!f.args["mods"].contains("off-mod"), "{}", f.args["mods"]);
    assert!(f.title.contains("dbghelp.dll"), "{}", f.title);
    assert!(f.text.contains("dbghelp.dll"), "{}", f.text);
    let fix = f.fix.as_ref().expect("advice fix");
    assert_eq!(fix.kind, FixKind::Advice);
    assert!(fix.action.is_none());
    assert!(fix.changes.is_empty());
    assert!(fix.steps.iter().any(|st| st.contains("dbghelp.dll")));

    // Never auto-edits the third-party loader; report_game_data names it; doctor-offers does not offer verify game files.
    let err = repair(&fx.input(), &f.id, &fix.token, By::Launcher, &no_open).unwrap_err();
    assert_eq!(err.code, ErrorCode::Refused);
    assert_eq!(std::fs::read(fx.game.join("dbghelp.dll")).unwrap(), loader_before);
    let rgd = report_game_data(&s).expect("report_game_data");
    assert_eq!(rgd.level, Level::Warning);
    assert!(rgd.text.contains("dbghelp.dll"), "{}", rgd.text);
    assert!(
        report_finding(&s).is_none_or(|rf| !rf.text.contains("verify game files")),
        "doctor-offers must not offer steam-verify for standaloneEml: {:?}",
        report_finding(&s)
    );

    // 2. Quick check matches the full scan finding (bar cleared token), and stays cheap.
    let q = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q.timed_out && q.ms < quick::TEST_CHEAP_MS, "{} ms", q.ms);
    let qf = q.findings.iter().find(|f| f.id == MIXED_ID).expect("quick standaloneEml");
    assert_eq!(qf.args.get("reason").map(String::as_str), Some("standaloneEml"));
    assert_eq!(qf.args.get("writerFile").map(String::as_str), Some("dbghelp.dll"));
    assert_eq!(qf.fix.as_ref().unwrap().kind, FixKind::Advice);
    assert!(qf.fix.as_ref().unwrap().token.is_empty());

    // 3. Same-size in-place patched header + resized resources: both full and quick diagnose standaloneEml.
    let mut in_place_kfc = kfc4_header(128, b"1326332|release_1.0|2026-12-15");
    *in_place_kfc.last_mut().unwrap() ^= 0x55;
    fx.write(DATA_FILES[0], &in_place_kfc);
    assert_eq!(fx.finding(MIXED_ID).unwrap().args.get("reason").map(String::as_str), Some("standaloneEml"));
    let q_inplace = quick::check(&fx.input(), quick::TEST_BUDGET);
    assert!(!q_inplace.timed_out, "{} ms", q_inplace.ms);
    assert_eq!(
        q_inplace.findings.iter().find(|f| f.id == MIXED_ID).unwrap().args.get("reason").map(String::as_str),
        Some("standaloneEml")
    );

    // 4. Modified EML loader (e.g. Holster Toggle) names its built-in feature and leaves it untouched.
    fx.write("dbghelp.dll", &modified_eml_loader_dll());
    let modified_f = fx.finding(MIXED_ID).expect("modified EML finding");
    assert_eq!(modified_f.args.get("reason").map(String::as_str), Some("standaloneEml"));
    assert!(modified_f.args.get("modified").is_some_and(|m| m.contains("holster")), "{:?}", modified_f.args);
    assert_eq!(modified_f.fix.as_ref().unwrap().kind, FixKind::Advice);
    assert!(modified_f.fix.as_ref().unwrap().steps.join("\n").contains("built-in feature"));

    // 5. Full scan kiln.log fallback when eml.json is absent.
    fx.write("dbghelp.dll", &eml_loader());
    std::fs::remove_file(fx.game.join(crate::prestart::EML_JSON)).unwrap();
    fx.write(
        "kiln/logs/kiln.log",
        b"[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6 starting (pid 5100)\r\n\
          [W 12:00:00.050] [kiln-eml] kiln-eml: standing aside: C:\\Games\\Enshrouded\\dbghelp.dll is loaded: EML's own loader patched the game files this start\r\n",
    );
    let log_f = fx.finding(MIXED_ID).expect("kiln.log fallback standaloneEml");
    assert_eq!(log_f.args.get("reason").map(String::as_str), Some("standaloneEml"));
    assert_eq!(log_f.args.get("writerFile").map(String::as_str), Some("dbghelp.dll"));
}

#[test]
fn standalone_eml_preserves_healthy_installs_ambiguous_ownership_and_306_recovery() {
    // 1. Healthy install with standalone EML (clean live files OR complete clean .bak pair): clean in both full and quick.
    {
        let fx = standalone_eml_fixture("standalone-eml-healthy");
        fx.write(BACKUP_FILES[1], &[0u8; 64]);
        assert!(fx.finding(MIXED_ID).is_none());
        assert!(quick::check(&fx.input(), quick::TEST_BUDGET).findings.iter().all(|f| f.id != MIXED_ID));
    }

    // 2. Filename-only dbghelp.dll (not PE-classified as EML): never attributed to standalone EML -> retains steam-verify.
    {
        let fx = standalone_eml_fixture("standalone-eml-non-pe");
        fx.write("dbghelp.dll", &crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"not eml"));
        let f = fx.finding(MIXED_ID).unwrap();
        assert_eq!(f.fix.unwrap().action.as_deref(), Some("steam-verify"));
        assert_ne!(f.args.get("reason").map(String::as_str), Some("standaloneEml"));
    }

    // 3. Stale/missing current-start evidence (absent eml.json, wrong PID, phase done): retains steam-verify.
    for case in ["missing-eml-json", "wrong-pid", "phase-done"] {
        let fx = standalone_eml_fixture(&format!("standalone-eml-stale-{case}"));
        match case {
            "missing-eml-json" => std::fs::remove_file(fx.game.join(crate::prestart::EML_JSON)).unwrap(),
            "wrong-pid" => fx.write(
                crate::prestart::EML_JSON,
                br#"{"format":1,"pid":9999,"phase":"aside","aside":"dbghelp.dll is loaded: EML's own loader patched the game files this start","loaders":["dbghelp.dll"]}"#,
            ),
            "phase-done" => fx.write(
                crate::prestart::EML_JSON,
                br#"{"format":1,"pid":5100,"phase":"done","loaders":["dbghelp.dll"]}"#,
            ),
            _ => unreachable!(),
        }
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("steam-verify"), "{case}");
    }

    // 4. #306 preservation even while standalone EML is present:
    //    (a) Steam-updated header + patched resources (mixed pair) -> steam-verify in both full and quick.
    {
        let fx = standalone_eml_fixture("standalone-eml-306-mixed");
        let clean_kfc = kfc4_header(128, b"1326332|release_1.0|2026-12-15");
        fx.write(DATA_FILES[0], &clean_kfc);
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("steam-verify"));
        let q = quick::check(&fx.input(), quick::TEST_BUDGET);
        assert_eq!(q.findings.iter().find(|f| f.id == MIXED_ID).unwrap().fix.as_ref().unwrap().action.as_deref(), Some("steam-verify"));
    }

    //    (b) Stale backup header from older build -> steam-verify.
    {
        let fx = standalone_eml_fixture("standalone-eml-306-stale-bak");
        fx.write(BACKUP_FILES[0], &kfc4_header(128, b"1321983|release_1.0|2026-12-08"));
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("steam-verify"));
    }

    //    (c) ShroudForge ownership marker present -> steam-verify.
    {
        let fx = standalone_eml_fixture("standalone-eml-306-sf-owner");
        fx.write("enshrouded.kfc.prepared.json", b"{}");
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("steam-verify"));
    }

    //    (d) Missing live data file -> steam-verify.
    {
        let fx = standalone_eml_fixture("standalone-eml-306-missing-live");
        std::fs::remove_file(fx.game.join(DATA_FILES[1])).unwrap();
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("steam-verify"));
    }

    //    (e) #306 receipt-owned single displaced member still offers repair-eml even if dbghelp.dll sits on disk.
    {
        let fx = mixed("standalone-eml-306-repair-eml");
        fx.write("dbghelp.dll", &eml_loader());
        fx.write("kiln/state/boot.json", br#"{"format":1,"pid":5100,"side":"client"}"#);
        fx.write(
            crate::prestart::EML_JSON,
            br#"{"format":1,"pid":5100,"phase":"aside","aside":"dbghelp.dll is loaded: EML's own loader patched the game files this start","loaders":["dbghelp.dll"]}"#,
        );
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("repair-eml"));
    }

    //    (f) Stale same-size backup from an older build (both live and .kfc.bak carry old build tag/SHA-1):
    //        full scan always detects it via SHA-1 and emits steam-verify; quick check stays light (no unconditional
    //        9.47 MiB hash when tags match) unless baseline.json or an unreadable header triggers the bounded SHA-1 check.
    {
        let fx = standalone_eml_fixture("standalone-eml-stale-same-size-quick");
        let old_clean = kfc4_header(128, b"1321983|release_1.0|2026-12-08");
        let old_patched = kfc4_header(192, b"1321983|release_1.0|2026-12-08");
        fx.write(DATA_FILES[0], &old_patched);
        fx.write(BACKUP_FILES[0], &old_clean);
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("steam-verify"));
        // With ShroudForge's baseline.json recording the older SHA-1, quick check also detects the stale same-size backup.
        fx.write("enshrouded.kfc.baseline.json", &serde_json::to_vec(&serde_json::json!({
            "scheme": "kiln-sf-baseline 1", "target": "enshrouded", "madeAt": 1796814544,
            "files": {
                "header": {"size": old_clean.len(), "modified": "1", "sha256": "a".repeat(64), "sha1": hex_sha1(&old_clean)},
                "resources": {"size": 64, "modified": "1", "sha256": "b".repeat(64), "sha1": "0".repeat(40)}
            }
        })).unwrap());
        let q = quick::check(&fx.input(), quick::TEST_BUDGET);
        assert!(!q.timed_out, "{} ms", q.ms);
        assert_eq!(
            q.findings.iter().find(|f| f.id == MIXED_ID).unwrap().fix.as_ref().unwrap().action.as_deref(),
            Some("steam-verify"),
            "quick check must match full scan on stale same-size .kfc.bak when baseline differs"
        );
    }

    //    (g) Quick/full parity with a stale same-size kiln-eml ownership receipt (different SHA-256 than standalone EML's live header):
    //        BOTH full and quick verify SHA-256 and attribute the active patch to standaloneEml.
    {
        let fx = standalone_eml_fixture("standalone-eml-stale-receipt-same-size");
        let patched_kfc = std::fs::read(fx.game.join(DATA_FILES[0])).unwrap();
        let receipt = serde_json::json!({
            "format": 1,
            "stem": "enshrouded",
            "files": {
                "enshrouded.kfc": {"size": patched_kfc.len(), "sha256": "a".repeat(64)},
                "enshrouded.kfc_resources": {"size": 96, "sha256": "b".repeat(64)}
            },
            "backups": {
                "enshrouded.kfc.bak": {"size": 128, "sha256": "c".repeat(64)}
            }
        });
        fx.write("kiln/eml/ownership/enshrouded.json", serde_json::to_string(&receipt).unwrap().as_bytes());
        assert_eq!(fx.finding(MIXED_ID).unwrap().args.get("reason").map(String::as_str), Some("standaloneEml"));
        let q = quick::check(&fx.input(), quick::TEST_BUDGET);
        assert!(!q.timed_out, "{} ms", q.ms);
        assert_eq!(
            q.findings.iter().find(|f| f.id == MIXED_ID).unwrap().args.get("reason").map(String::as_str),
            Some("standaloneEml"),
            "quick check must match full scan when an older kiln-eml receipt has the same header size but different SHA-256"
        );
    }

    //    (h) Nested chained standalone EML under kiln/chain/sub/dbghelp.dll is identified and gives chain.ini guidance.
    {
        let fx = standalone_eml_fixture("standalone-eml-nested-chain");
        std::fs::remove_file(fx.game.join("dbghelp.dll")).unwrap();
        fx.write("kiln/chain/sub/dbghelp.dll", &eml_loader());
        fx.write("kiln/chain.ini", b"[chain]\nchain\\sub\\dbghelp.dll\n");
        fx.write(
            crate::prestart::EML_JSON,
            br#"{"format":1,"pid":5100,"phase":"aside","aside":"C:\\Games\\Enshrouded\\kiln\\chain\\sub\\dbghelp.dll is loaded: EML's own loader patched the game files this start","loaders":["C:\\Games\\Enshrouded\\kiln\\chain\\sub\\dbghelp.dll"]}"#,
        );
        let f = fx.finding(MIXED_ID).expect("nested chained standaloneEml");
        assert_eq!(f.args.get("reason").map(String::as_str), Some("standaloneEml"));
        assert_eq!(f.args.get("writerFile").map(String::as_str), Some("kiln/chain/sub/dbghelp.dll"));
        assert!(f.fix.as_ref().unwrap().steps.join("\n").contains("kiln/chain.ini"));
    }

    //    (i) Full scan with a SHA-1-verified Steam .kfc.bak does not treat a modified KFC4 tag in live .kfc as a stale backup.
    {
        let fx = standalone_eml_fixture("standalone-eml-verified-bak-live-tag-diff");
        let modified_tag_live = kfc4_header(192, b"custom-modded-tag");
        fx.write(DATA_FILES[0], &modified_tag_live);
        let f = fx.finding(MIXED_ID).expect("standaloneEml when backup SHA-1 matches Steam");
        assert_eq!(f.args.get("reason").map(String::as_str), Some("standaloneEml"));
    }
}

// ---------------------------------------------------------------- stale backup + separate loader repeat-Verify loop

fn shroudforge_loader() -> Vec<u8> {
    crate::pe::build_test_dll(&["ShroudforgeSetDinput8Provider"], b"")
}

fn set_loader() -> Vec<u8> {
    crate::pe::build_test_dll(&[], b"shrouded_engine_tweaks")
}

#[test]
fn stale_backup_with_separate_loaders_explains_repeat_verify_loop_and_preserves_guarantees() {
    let clean_kfc = kfc4_header(128, b"1326332|release_1.0|2026-12-15");
    let stale_kfc = kfc4_header(128, b"1321983|release_1.0|2026-12-08");
    let modded_kfc = kfc4_header(192, b"1321983|release_1.0|2026-12-08");

    // 1. State A (exact INTAKE stale-resource sizes: 218,697,728 stale .bak vs 217,018,368 Steam clean):
    //    live differs + stale .bak + confirmed ShroudForge winmm.dll + EML dbghelp.dll + unrelated SET powrprof.dll.
    {
        let fx = Fx::new("stale-bak-loop-state-a", Platform::Windows);
        fx.profile_with_eml();
        fx.write("mods/custom-sf-mod/mod.json", br#"{"id":"custom-sf-mod","name":"Custom SF","version":"1.0.0"}"#);
        fx.write("mods/off-sf-mod/mod.json", br#"{"id":"off-sf-mod","name":"Off SF","version":"1.0.0"}"#);
        fx.write("mods/off-sf-mod/extended.mod.json", br#"{"enabled":false}"#);
        fx.steam_lists(&clean_kfc, 217_018_368);
        fx.write(DATA_FILES[0], &modded_kfc);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write(DATA_FILES[1], b"");
        fx.write(BACKUP_FILES[1], b"");
        std::fs::OpenOptions::new().write(true).open(fx.game.join(DATA_FILES[1])).unwrap().set_len(218_697_728).unwrap();
        std::fs::OpenOptions::new().write(true).open(fx.game.join(BACKUP_FILES[1])).unwrap().set_len(218_697_728).unwrap();
        fx.write("winmm.dll", &shroudforge_loader());
        fx.write("dbghelp.dll", &eml_loader());
        fx.write("powrprof.dll", &set_loader());

        let s = fx.scan();
        let f = s.findings.iter().find(|f| f.id == MIXED_ID).expect("State A finding");
        assert_eq!(f.level, Level::Problem);
        let fix = f.fix.as_ref().expect("steam-verify fix");
        assert_eq!(fix.kind, FixKind::Doctor);
        assert_eq!(fix.action.as_deref(), Some("steam-verify"));
        assert!(f.title.contains("Steam Verify loop"), "{}", f.title);
        assert!(f.text.contains("winmm.dll (ShroudForge)"), "{}", f.text);
        assert!(f.text.contains("dbghelp.dll (EML)"), "{}", f.text);
        assert!(!f.text.contains("powrprof.dll"), "unrelated SET loader must not be named as data writer: {}", f.text);
        assert!(f.text.contains("enshrouded.kfc.bak") && f.text.contains("enshrouded.kfc_resources.bak"), "{}", f.text);
        assert!(f.text.contains("218697728") && f.text.contains("217018368"), "{}", f.text);
        assert!(f.text.contains("some-eml-mod") && f.text.contains("custom-sf-mod"), "{}", f.text);
        assert!(!f.text.contains("off-sf-mod"), "{}", f.text);
        assert!(f.text.contains("never deletes backups or third-party loaders"), "{}", f.text);
        assert!(f.args["staleBackupLoaders"].contains("winmm.dll (ShroudForge)"));
        assert!(f.args["staleBackupLoaders"].contains("dbghelp.dll (EML)"));
        assert!(f.args["staleBackupFiles"].contains("enshrouded.kfc_resources.bak"));

        // Pre-Play quick check stays light and does not run the full-scan loader/mods sweep.
        let q = quick::check(&fx.input(), quick::TEST_BUDGET);
        assert!(!q.timed_out && q.ms < quick::TEST_CHEAP_MS, "{} ms", q.ms);
        let qf = q.findings.iter().find(|f| f.id == MIXED_ID).expect("quick check still flags mismatch");
        assert_eq!(qf.fix.as_ref().unwrap().action.as_deref(), Some("steam-verify"));
        assert!(!qf.args.contains_key("staleBackupLoaders"));

        // Running steam-verify leaves .bak and all third-party loaders untouched and records Waiting.
        let opened = std::cell::RefCell::new(None);
        let rec = repair(&fx.input(), MIXED_ID, &token(f), By::Launcher, &|uri| {
            *opened.borrow_mut() = Some(uri.to_string());
            Ok(())
        }).unwrap();
        assert_eq!(rec.state, RecordState::Waiting);
        assert_eq!(opened.borrow().as_deref(), Some("steam://validate/1203620"));
        assert!(fx.game.join(BACKUP_FILES[0]).is_file() && fx.game.join(BACKUP_FILES[1]).is_file());
        assert!(fx.game.join("winmm.dll").is_file() && fx.game.join("dbghelp.dll").is_file());

        // Changing the stale backup invalidates the previous preview token.
        std::fs::remove_file(fx.game.join(BACKUP_FILES[1])).unwrap();
        let err = repair(&fx.input(), MIXED_ID, &token(f), By::Launcher, &no_open).unwrap_err();
        assert_eq!(err.code, ErrorCode::Conflict);
    }

    // 2. State B (right after Steam Verify restores clean live files, stale .bak + winmm.dll still on disk):
    //    Waiting steam-verify record flips to Done, full scan emits non-blocking Warning/Advice, quick check stays clean/light.
    {
        let fx = Fx::new("stale-bak-loop-state-b", Platform::Windows);
        fx.profile_with_eml();
        let clean_res = b"clean-steam-resources-build-27410447";
        let stale_res = b"stale-pre-update-resources-build-27234833-longer";
        list_pair(&fx, &clean_kfc, clean_res);
        // Start with mismatched live files to record a Waiting steam-verify history item.
        fx.write(DATA_FILES[0], &modded_kfc);
        fx.write(DATA_FILES[1], stale_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write(BACKUP_FILES[1], stale_res);
        fx.write("winmm.dll", &shroudforge_loader());
        fx.write("dbghelp.dll", &modified_eml_loader_dll());
        let pre = fx.finding(MIXED_ID).expect("pre-verify State A");
        assert!(pre.text.contains("built-in feature"), "modified EML note in State A: {}", pre.text);
        let rec = repair(&fx.input(), MIXED_ID, &token(&pre), By::Launcher, &|_| Ok(())).unwrap();
        assert_eq!(rec.state, RecordState::Waiting);

        // Simulate Steam Verify restoring the clean live files while leaving stale .bak and loaders behind.
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        let s = fx.scan();
        assert_eq!(s.history[0].state, RecordState::Done, "waiting steam-verify must still complete once live files match Steam");
        let f = s.findings.iter().find(|f| f.id == MIXED_ID).expect("State B post-verify warning");
        assert_eq!(f.level, Level::Warning);
        assert_eq!(f.args.get("reason").map(String::as_str), Some("staleBackupAfterVerify"));
        assert!(f.text.contains("winmm.dll (ShroudForge)") && f.text.contains("dbghelp.dll (modified EML:"), "{}", f.text);
        assert!(f.text.contains("built-in feature"), "{}", f.text);
        assert!(f.text.contains("enshrouded.kfc.bak") && f.text.contains("enshrouded.kfc_resources.bak"), "{}", f.text);
        let fix = f.fix.as_ref().expect("Advice fix");
        assert_eq!(fix.kind, FixKind::Advice);
        assert!(fix.action.is_none() && fix.changes.is_empty() && !fix.steps.is_empty());
        assert!(report_finding(&s).is_none_or(|rf| !rf.text.contains("verify game files")));
        assert!(report_game_data(&s).is_some_and(|rgd| rgd.level == Level::Warning && rgd.text.contains("winmm.dll")));
        // Files untouched by scan.
        assert!(fx.game.join(BACKUP_FILES[0]).is_file() && fx.game.join(BACKUP_FILES[1]).is_file());
        // Pre-Play quick check stays light and skips staleBackupAfterVerify.
        let q = quick::check(&fx.input(), quick::TEST_BUDGET);
        assert!(!q.timed_out && q.ms < quick::TEST_CHEAP_MS, "{} ms", q.ms);
        assert!(q.findings.iter().all(|x| x.id != MIXED_ID), "quick check must stay clean when live files match Steam: {:?}", q.findings);

        // State C (33.13): the next start reapplies the stale pair, so the files differ again after Steam's check. The
        // loop gives steps, never Verify again, and keeps each loader's own action and the modified EML note.
        fx.write(DATA_FILES[0], &modded_kfc);
        fx.write(DATA_FILES[1], stale_res);
        std::fs::File::options().write(true).open(fx.game.join(DATA_FILES[0])).unwrap()
            .set_modified(std::time::SystemTime::now() + std::time::Duration::from_secs(5)).unwrap();
        let f = fx.finding(MIXED_ID).expect("State C loop");
        assert_eq!((f.level, f.args.get("reason").map(String::as_str)), (Level::Warning, Some("verifyLoop")));
        let fix = f.fix.as_ref().expect("Advice fix");
        assert_eq!((fix.kind, fix.action.as_deref(), fix.steps.len()), (FixKind::Advice, None, 3));
        let step = &fix.steps[1];
        assert!(step.contains("enshrouded.kfc.bak") && step.contains("enshrouded.kfc_resources.bak"), "{step}");
        assert!(step.contains("out of the game folder") && step.contains("winmm.dll") && step.contains("dbghelp.dll"), "{step}");
        assert!(step.contains("built-in feature"), "the modified EML note stays: {step}");
        assert!(!step.contains("(ShroudForge) out of"), "a loader's label is not where it goes: {step}");
        // the record of the Fix above still waits (Kiln has not seen Steam's files since): asked for, not "ran" (KR-2QZ6)
        assert_eq!(f.args["verifyState"], "waiting");
        assert!(f.text.contains("has not seen that check finish") && f.text.contains("built-in feature"), "{}", f.text);
        assert!(f.args["staleBackupLoaders"].contains("winmm.dll (ShroudForge)"), "{:?}", f.args);
        // the launcher's own words for that step: each loader's action, and the modified EML loader
        let moved = &f.args["staleLoadersMove"];
        assert!(moved.contains("winmm.dll") && moved.contains("dbghelp.dll") && !moved.contains('('), "{:?}", f.args);
        assert!(!f.args.contains_key("staleLoadersRuntime") && !f.args.contains_key("staleLoadersChain"), "{:?}", f.args);
        assert!(f.args["modifiedEml"].starts_with("dbghelp.dll ("), "{:?}", f.args);
    }

    // 3. Healthy & negative controls:
    //    (a) Healthy standalone ShroudForge with clean live files and NO .bak -> clean.
    {
        let fx = Fx::new("stale-bak-healthy-no-bak", Platform::Windows);
        let clean_res = b"clean-steam-resources";
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        fx.write("winmm.dll", &shroudforge_loader());
        assert!(fx.finding(MIXED_ID).is_none());
    }
    //    (b) Healthy standalone ShroudForge with modded live files and clean Steam-matching .bak pair -> clean.
    {
        let fx = Fx::new("stale-bak-healthy-clean-bak", Platform::Windows);
        let clean_res = b"clean-steam-resources";
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &modded_kfc);
        fx.write(DATA_FILES[1], b"modded-live-resources-longer");
        fx.write(BACKUP_FILES[0], &clean_kfc);
        fx.write(BACKUP_FILES[1], clean_res);
        fx.write("winmm.dll", &shroudforge_loader());
        assert!(fx.finding(MIXED_ID).is_none());
    }
    //    (c) Filename-only non-PE winmm.dll / dbghelp.dll + stale .bak -> no loader attribution.
    {
        let fx = Fx::new("stale-bak-non-pe", Platform::Windows);
        let clean_res = b"clean-steam-resources";
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write(BACKUP_FILES[1], b"stale-res-diff-len");
        fx.write("winmm.dll", &crate::pe::build_test_dll(&["timeGetTime"], b"not shroudforge"));
        fx.write("dbghelp.dll", &crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"not eml"));
        assert!(fx.finding(MIXED_ID).is_none(), "non-PE lookalikes must not trigger staleBackupAfterVerify");
        fx.write(DATA_FILES[0], &modded_kfc);
        let f = fx.finding(MIXED_ID).expect("ordinary steam-verify");
        assert_eq!(f.fix.as_ref().unwrap().action.as_deref(), Some("steam-verify"));
        assert!(!f.args.contains_key("staleBackupLoaders"), "{:?}", f.args);
    }
    //    (d) Unrelated powrprof.dll (SET) alone + stale .bak -> no loader attribution.
    {
        let fx = Fx::new("stale-bak-set-only", Platform::Windows);
        let clean_res = b"clean-steam-resources";
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write("powrprof.dll", &set_loader());
        assert!(fx.finding(MIXED_ID).is_none());
    }
    //    (e) Proton: root winmm.dll without override/stood_aside is NOT attributed; WITH user.reg override IS attributed;
    //        chained kiln/chain/sf.dll IS attributed on Proton too.
    {
        let mut fx = Fx::new("stale-bak-proton", Platform::Proton);
        let clean_res = b"clean-steam-resources";
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write("winmm.dll", &shroudforge_loader());
        assert!(fx.finding(MIXED_ID).is_none(), "Proton without winmm override must not attribute root winmm.dll");

        let pfx = fx.root.join("pfx");
        std::fs::create_dir_all(&pfx).unwrap();
        std::fs::write(pfx.join("user.reg"), "[Software\\\\Wine\\\\DllOverrides]\n\"winmm\"=\"native,builtin\"\n").unwrap();
        fx.install.prefix = Some(pfx);
        let f = fx.finding(MIXED_ID).expect("Proton with winmm override warns");
        assert_eq!(f.args.get("reason").map(String::as_str), Some("staleBackupAfterVerify"));
        assert!(f.args["staleBackupLoaders"].contains("winmm.dll (ShroudForge)"));

        // Chained loader under kiln/chain/ works on Proton even without user.reg override.
        fx.install.prefix = None;
        std::fs::remove_file(fx.game.join("winmm.dll")).unwrap();
        fx.write("kiln/chain/sf-winmm.dll", &shroudforge_loader());
        fx.write("kiln/chain.ini", b"[chain]\nchain\\sf-winmm.dll\n");
        let fc = fx.finding(MIXED_ID).expect("chained ShroudForge warns on Proton");
        assert!(fc.text.contains("kiln/chain/sf-winmm.dll") && fc.text.contains("kiln/chain.ini"), "{}", fc.text);
    }
    //    (f) #306 ownership guarantees preserved:
    //        - with standalone EML dbghelp.dll beside a Kiln-receipt-owned mixed pair, repair-eml still takes precedence;
    //        - with standalone ShroudForge winmm.dll present, #306's shroudforge_writes guard declines repair-eml and
    //          falls through to steam-verify enriched with the stale-backup loop guidance.
    {
        let fx = mixed("stale-bak-preserves-306-eml");
        fx.write("dbghelp.dll", &eml_loader());
        assert_eq!(fx.finding(MIXED_ID).unwrap().fix.unwrap().action.as_deref(), Some("repair-eml"));
    }
    {
        let fx = mixed("stale-bak-preserves-306-sf-guard");
        fx.write("winmm.dll", &shroudforge_loader());
        let f = fx.finding(MIXED_ID).unwrap();
        assert_eq!(f.fix.as_ref().unwrap().action.as_deref(), Some("steam-verify"));
        assert!(f.args.get("staleBackupLoaders").is_some_and(|l| l.contains("winmm.dll (ShroudForge)")), "{:?}", f.args);
    }
}

#[test]
fn review_stale_backup_chain_precision_proton_case_dinput8_hint_and_mod_sanitization() {
    let clean_kfc = kfc4_header(128, b"1326332|release_1.0|2026-12-15");
    let stale_kfc = kfc4_header(128, b"1321983|release_1.0|2026-12-08");
    let clean_res = b"clean-steam-resources";

    // 1. A loader mentioned ONLY in kiln/chain.ini [late] (switched off in [chain]) is NOT loaded by Kiln's proxy
    //    and must NOT trigger staleBackupAfterVerify.
    {
        let fx = Fx::new("review-stale-bak-late-only", Platform::Windows);
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write("kiln/chain/sf-late.dll", &shroudforge_loader());
        fx.write("kiln/chain.ini", b"[chain]\n; chain\\sf-late.dll\n[late]\nchain\\sf-late.dll\n");
        assert!(fx.finding(MIXED_ID).is_none(), "[late]-only entry must not count as an active chained loader");
    }

    // 2. dinput8-chain.ini honors sections ([Chain]/[EMF] only, ignores [Disabled]), key="value" ; comment,
    //    and UTF-16LE encoding, and names dinput8-chain.ini specifically (not "kiln/chain.ini or dinput8-chain.ini").
    {
        let fx = Fx::new("review-stale-bak-emf-chain-sections", Platform::Windows);
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write("extra/sf-off.dll", &shroudforge_loader());
        fx.write("dinput8-chain.ini", b"[Disabled]\nextra\\sf-off.dll\n");
        assert!(fx.finding(MIXED_ID).is_none(), "unrelated section in dinput8-chain.ini must be ignored");

        fx.write("extra/sf-on.dll", &shroudforge_loader());
        let utf16_text = "[Chain]\r\nloader = \"extra\\sf-on.dll\" ; comment\r\n";
        let mut utf16 = vec![0xFFu8, 0xFEu8];
        for u in utf16_text.encode_utf16() {
            utf16.extend_from_slice(&u.to_le_bytes());
        }
        fx.write("dinput8-chain.ini", &utf16);
        let f = fx.finding(MIXED_ID).expect("UTF-16LE [Chain] key=\"val\" ; comment entry must be detected");
        assert!(f.text.contains("extra/sf-on.dll (ShroudForge)"), "{}", f.text);
        assert!(f.text.contains("dinput8-chain.ini") && !f.text.contains("kiln/chain.ini"), "must name exact chain file: {}", f.text);
        assert!(f.text.contains("a stale backup file remains"), "singular grammar for one stale backup: {}", f.text);
        assert!(f.args.contains_key("staleBackupDetails"), "{:?}", f.args);
    }

    // 3. Proton mixed-case WinMM.Dll matches user.reg "winmm"="native,builtin".
    {
        let mut fx = Fx::new("review-stale-bak-proton-mixed-case", Platform::Proton);
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &clean_kfc);
        fx.write(DATA_FILES[1], clean_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write("WinMM.Dll", &shroudforge_loader());
        let pfx = fx.root.join("pfx");
        std::fs::create_dir_all(&pfx).unwrap();
        std::fs::write(pfx.join("user.reg"), "[Software\\\\Wine\\\\DllOverrides]\n\"winmm\"=\"native,builtin\"\n").unwrap();
        fx.install.prefix = Some(pfx);
        let f = fx.finding(MIXED_ID).expect("mixed-case WinMM.Dll with user.reg override must be detected");
        assert!(f.args["staleBackupLoaders"].to_ascii_lowercase().contains("winmm.dll (shroudforge)"), "{:?}", f.args);
    }

    // 4. Standalone ShroudForge occupying dinput8.dll directs the player to Runtime (not just moving dinput8.dll out),
    //    and control characters in untrusted mod.json id are rejected; State A fix.lines includes stale-backup warning.
    {
        let fx = Fx::new("review-stale-bak-dinput8-and-mods", Platform::Windows);
        list_pair(&fx, &clean_kfc, clean_res);
        fx.write(DATA_FILES[0], &kfc4_header(192, b"1321983|release_1.0|2026-12-08"));
        fx.write(DATA_FILES[1], clean_res);
        fx.write(BACKUP_FILES[0], &stale_kfc);
        fx.write("dinput8.dll", &shroudforge_loader());
        fx.write("dbghelp.dll", &modified_eml_loader_dll());
        fx.write("mods/bad-id/mod.json", b"{\"id\":\"evil\\nnewline\",\"name\":\"Bad\",\"version\":\"1.0.0\"}");
        fx.write("mods/good-id/mod.json", br#"{"id":"good-sf-mod","name":"Good","version":"1.0.0"}"#);
        let f = fx.finding(MIXED_ID).expect("State A with dinput8.dll ShroudForge");
        assert!(f.text.contains("Runtime"), "dinput8.dll loader hint must point to Runtime: {}", f.text);
        assert!(f.text.contains("good-sf-mod"), "{}", f.text);
        assert!(!f.text.contains("evil\nnewline"), "control chars in mod id must not appear: {}", f.text);
        assert!(f.args.contains_key("modifiedEml"), "{:?}", f.args);
        assert!(f.args.contains_key("staleBackupDetails"), "{:?}", f.args);
        let fix = f.fix.as_ref().unwrap();
        assert!(fix.lines.iter().any(|l| l.contains("enshrouded.kfc.bak")), "fix.lines must warn about stale backup: {:?}", fix.lines);
    }
}

#[test]
fn kr_2sxv_shroudforge_switched_off_hand_eml_folders_point_to_ingame_menu_not_play() {
    let _sf_env = crate::own_loaders::test_shroudforge_env(None);

    // 1. Client with active ShroudForge mod + hand-placed EML folders (rusty_core, rusty_city) switched off by ShroudForge.
    {
        let fx = Fx::new("kr-2sxv-client", Platform::Windows);
        fx.write("dinput8.dll", &kiln_proxy_dll());
        fx.write("kiln/plugins/kiln-shroudforge.dll", b"x");
        fx.write("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"x");
        fx.write("mods/rusty_core/mod.json", br#"{"id":"rusty_core","name":"Rusty Core","version":"1.0.0"}"#);
        fx.write("mods/rusty_core/src/mod.lua", b"return {}");
        fx.write("mods/rusty_city/mod.json", br#"{"id":"rusty_city","name":"Rusty City","version":"1.0.0"}"#);
        fx.write("mods/rusty_city/src/mod.lua", b"return {}");
        fx.write(
            "kiln/profile.json",
            br#"{"format":1,"id":"my-mods","name":"My mods","generation":1,"dropins":true,"mods":{"shroudforge":[{"id":"unifiedemltweaks","version":"2.1.8","path":"mods/unifiedemltweaks"}]}}"#,
        );

        let s = fx.scan();
        let f = s.findings.iter().find(|f| f.id == "unlisted-mods").expect("unlisted-mods finding");
        assert_eq!(f.check, Check::UnlistedMods);
        assert_eq!(f.args.get("reason").map(String::as_str), Some("shroudforgeOff"));
        assert_eq!(f.args["count"], "2");
        assert!(f.args["mods"].contains("Rusty Core") && f.args["mods"].contains("Rusty City"), "{:?}", f.args);
        assert!(f.text.contains("MODS > Mods > ShroudForge"), "{}", f.text);
        assert!(f.text.contains("no Add button"), "{}", f.text);
        assert!(f.text.contains("remove the folders from mods/ and add the mods with Add mods"), "{}", f.text);
        assert!(!f.text.contains("each one has its own button to add it"), "{}", f.text);
        let fix = f.fix.as_ref().expect("advice fix");
        assert_eq!(fix.kind, FixKind::Advice, "must not offer bogus Open Play button: {fix:#?}");
        assert!(fix.steps.iter().any(|s| s.contains("MODS > Mods > ShroudForge")), "{:?}", fix.steps);
        assert!(fix.steps.iter().any(|s| s.contains("their hand-placed folders")), "{:?}", fix.steps);
        assert!(report_finding(&s).is_none(), "advice finding must not surface as a doctor-offers repair");
    }

    // 2. Dedicated server: no in-game menu, directs player to remove hand-placed folder and add with Add mods.
    {
        let mut fx = Fx::new("kr-2sxv-server", Platform::Windows);
        fx.install.kind = GameKind::Server;
        fx.install.exe = crate::game::SERVER_EXE.into();
        fx.write("dinput8.dll", &kiln_proxy_dll());
        fx.write("kiln/plugins/kiln-shroudforge.dll", b"x");
        fx.write("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"x");
        fx.write("mods/rusty_core/mod.json", br#"{"id":"rusty_core","name":"Rusty Core","version":"1.0.0"}"#);
        fx.write("mods/rusty_core/src/mod.lua", b"return {}");
        fx.write(
            "kiln/profile.json",
            br#"{"format":1,"id":"srv","name":"Server","generation":1,"dropins":true,"mods":{"shroudforge":[{"id":"unifiedemltweaks","version":"2.1.8","path":"mods/unifiedemltweaks"}]}}"#,
        );

        let s = fx.scan();
        let f = s.findings.iter().find(|f| f.id == "unlisted-mods").expect("unlisted-mods finding");
        assert_eq!(f.args.get("reason").map(String::as_str), Some("shroudforgeOffServer"));
        assert!(f.text.contains("no in-game menu"), "{}", f.text);
        assert_eq!(f.fix.as_ref().unwrap().kind, FixKind::Advice);
    }

    // 3. Mixed: both a ShroudForge-managed switched-off EML folder AND a regular unlisted Kiln mod.
    {
        let fx = Fx::new("kr-2sxv-mixed", Platform::Windows);
        fx.write("dinput8.dll", &kiln_proxy_dll());
        fx.write("kiln/plugins/kiln-shroudforge.dll", b"x");
        fx.write("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"x");
        fx.write("mods/rusty_core/mod.json", br#"{"id":"rusty_core","name":"Rusty Core","version":"1.0.0"}"#);
        fx.write("mods/rusty_core/src/mod.lua", b"return {}");
        fx.write(
            "kiln/mods/extra-mod/kiln.mod.json",
            br#"{"id":"extra-mod","name":"Extra Mod","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Extra.dll","side":"both"}"#,
        );
        fx.write(
            "kiln/profile.json",
            br#"{"format":1,"id":"my-mods","name":"My mods","generation":1,"dropins":false,"mods":{"shroudforge":[{"id":"unifiedemltweaks","version":"2.1.8","path":"mods/unifiedemltweaks"}]}}"#,
        );

        let s = fx.scan();
        let f = s.findings.iter().find(|f| f.id == "unlisted-mods").expect("unlisted-mods finding");
        assert_eq!(f.args.get("reason").map(String::as_str), Some("mixedShroudforgeOff"));
        assert_eq!(f.args["mods"], "Extra Mod");
        assert_eq!(f.args["sfMods"], "Rusty Core");
        assert_eq!(f.args["count"], "2");
        assert!(f.text.contains("MODS > Mods > ShroudForge"), "{}", f.text);
        assert_eq!(f.fix.as_ref().unwrap().kind, FixKind::Page, "Play page link stays for the regular unlisted mod");
    }
}

/// The one notion of a stale backup (gameart's `Kfc::unpatched` asks it too): Steam's list when there is one, else the
/// build tags.
#[test]
fn backup_stale_decides_as_the_game_data_page() {
    let fx = Fx::new("backup-stale", Platform::Proton);
    fx.write("enshrouded.exe", b"exe");
    let steam_header = kfc4_header(64, b"27410447");
    let resources = b"steam resources";
    // patched live pair, Steam's originals kept aside
    fx.write(DATA_FILES[0], &kfc4_header(96, b"27410447"));
    fx.write(DATA_FILES[1], b"patched resources, longer");
    fx.write(BACKUP_FILES[0], &steam_header);
    fx.write(BACKUP_FILES[1], resources);
    fx.steam_lists(&steam_header, resources.len() as u64);
    assert_eq!(backup_stale(&fx.game), Some(false));
    // a mod loader that rewrites the live build tag: the backup is still Steam's (the page's case (i))
    fx.write(DATA_FILES[0], &kfc4_header(96, b"custom-modded-tag"));
    assert_eq!(backup_stale(&fx.game), Some(false), "Steam's list decides, not the tags");
    // an update replaced the archive: Steam lists the new header, the backup is the old build's
    let updated = kfc4_header(64, b"27500000");
    fx.write(DATA_FILES[0], &updated);
    fx.steam_lists(&updated, resources.len() as u64);
    assert_eq!(backup_stale(&fx.game), Some(true));
    // same header, other resources size: stale too
    fx.steam_lists(&steam_header, resources.len() as u64 + 1);
    assert_eq!(backup_stale(&fx.game), Some(true));
    // no Steam list: the tags decide
    std::fs::remove_file(fx.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest"))).unwrap();
    assert_eq!(backup_stale(&fx.game), Some(true), "27500000 live, 27410447 kept");
    fx.write(DATA_FILES[0], &kfc4_header(96, b"27410447"));
    assert_eq!(backup_stale(&fx.game), Some(false));
    // half a pair: cannot tell
    std::fs::remove_file(fx.game.join(BACKUP_FILES[0])).unwrap();
    assert_eq!(backup_stale(&fx.game), None);
}
