//! Kiln Doctor on temp-dir fixtures (synthetic games, Steam libraries and depot manifests; no real install is read).

use super::*;
use crate::game::PathMode;
use crate::steam::{SteamFlavor, SteamRoot};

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
