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

// ---------------------------------------------------------------- game data (KR-PRC8's case)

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
    let lines = history_lines(&fx.game);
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
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap().replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"1026\"");
    std::fs::write(&acf, text).unwrap();
    let s = fx.scan();
    assert!(s.steam_updating);
    for f in &s.findings {
        if let Some(fix) = &f.fix
            && fix.game_closed
        {
            assert!(fix.blocked.as_deref().unwrap_or_default().contains("Steam is updating"), "{}", f.id);
        }
    }
}

// ---------------------------------------------------------------- chain.ini (KR-TPU9, KR-PMSU)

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
    assert!(!fx.game.join(BACKUPS).join(&rec.id).exists(), "the emptied backup folder goes");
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
        push_history(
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
                chain_before: None,
                chain_after: None,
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
