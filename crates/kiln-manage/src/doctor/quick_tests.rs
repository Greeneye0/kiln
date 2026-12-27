//! The quick check before Play on temp-dir fixtures (synthetic games and Steam records; no real install is read).

use super::*;
use super::super::loader_read::{self, MAX_LOADER_DLL, Unread, loader_class};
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
    fn new(name: &str) -> Fx {
        let root = std::env::temp_dir().join(format!("kiln-doctor-quick-{name}-{}", std::process::id()));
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
            id: format!("q-{name}"),
            kind: GameKind::Client,
            path: game.clone(),
            exe: "enshrouded.exe".into(),
            app_id: APP,
            library: Some(steam.clone()),
            platform: Platform::Windows,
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

    fn quick(&self) -> Quick {
        check(&self.input(), TEST_BUDGET)
    }

    fn write(&self, rel: &str, data: &[u8]) {
        let p = self.game.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    /// Steam's record: `files` (name, size, SHA-1 of `kfc` for enshrouded.kfc).
    fn steam_lists(&self, files: &[(&str, u64, Option<[u8; 20]>)]) {
        let m = depot::build_manifest(files, false);
        std::fs::write(self.root.join(format!("steam/depotcache/{DEPOT}_{MANIFEST}.manifest")), m).unwrap();
    }

    fn profile_with_eml(&self) {
        self.write(
            crate::paths::game::PROFILE,
            br#"{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {"eml": [{"id": "some-eml-mod", "path": "lib/some-eml-mod", "enabled": true}]}}"#,
        );
    }

    /// Kiln's install receipt listing `files` (all written unless named in `gone`), with Kiln's proxy as dinput8.dll.
    fn kiln_installed(&self, files: &[&str], gone: &[&str]) {
        let list: Vec<serde_json::Value> = files.iter().map(|f| serde_json::json!({"path": f, "sha256": "00"})).collect();
        let receipt = serde_json::json!({
            "format": 1, "installId": "t", "installed": "2026-12-12T00:00:00Z",
            "runtime": {"version": "0.2.0-dev.33.0"}, "side": "client", "files": list,
        });
        self.write(crate::paths::game::RECEIPT, serde_json::to_string(&receipt).unwrap().as_bytes());
        for f in files.iter().filter(|f| !gone.contains(f)) {
            let bytes = if *f == "dinput8.dll" { crate::pe::build_test_dll(&["DirectInput8Create", "KilnProxyInfo"], b"") } else { b"kiln file".to_vec() };
            self.write(f, &bytes);
        }
    }
}

fn sha1_of(b: &[u8]) -> [u8; 20] {
    use sha1::{Digest, Sha1};
    let mut a = [0u8; 20];
    a.copy_from_slice(&Sha1::digest(b));
    a
}

fn ids(q: &Quick) -> Vec<&str> {
    q.findings.iter().map(|f| f.id.as_str()).collect()
}

#[test]
fn quick_check_compares_the_data_files_by_size_and_never_hashes_them() {
    let fx = Fx::new("sizes");
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.write("enshrouded.kfc", kfc);
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    assert!(fx.quick().findings.is_empty());
    // another size, no clean copy: the same finding and fix as the Doctor page's
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one");
    let q = fx.quick();
    assert_eq!(ids(&q), ["game-data-not-steam"]);
    let mut page = scan(&fx.input()).findings.into_iter().find(|f| f.id == "game-data-not-steam").unwrap();
    assert!(!page.fix.as_ref().unwrap().token.is_empty());
    assert!(q.findings[0].fix.as_ref().unwrap().token.is_empty(), "no plan from before Play: the page checks again");
    page.fix.as_mut().unwrap().token.clear();
    // only the check before Play fingerprints its findings (Play anyway is remembered per fingerprint)
    assert!(page.fingerprint.is_none() && q.findings[0].fingerprint.is_some());
    page.fingerprint = q.findings[0].fingerprint.clone();
    assert_eq!(q.findings[0], page, "the quick check's finding is the page's");
    // the same size with other bytes: only the page's check (it hashes the header file) sees it
    fx.write("enshrouded.kfc", b"steam's own header filX");
    assert!(fx.quick().findings.is_empty(), "no hashing before Play");
    assert!(scan(&fx.input()).findings.iter().any(|f| f.id == "game-data-not-steam"));
}

#[test]
fn hotfix9_hosted_writer_with_three_mods_and_old_backups_requires_steam_before_play() {
    // Steam replaced only the header. A hosted writer left the resources and its receipts.
    // The two backup sizes still match the current depot. Only their header tag dates them.
    let mut fx = Fx::new("hosted-writer-old-pair");
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(acf, text.replace("777", "27410447")).unwrap();
    fx.install.build_id = Some("27410447".into());
    fx.write(crate::paths::game::PROFILE, br#"{
        "format":1, "id":"profile", "generation":1, "dropins":false, "mods":{
            "shroudforge":[
                {"id":"tweaks-one","path":"mods/one","enabled":true},
                {"id":"tweaks-two","path":"mods/two","enabled":true},
                {"id":"speed","path":"mods/three","enabled":true}
            ],
            "kiln":[{"id":"healthy-kiln","path":"mods/healthy","enabled":true}]
        }
    }"#);
    fx.write("kiln/plugins/kiln-shroudforge.dll", b"host");
    fx.write("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"runtime");
    let header = |tag: &[u8]| {
        let mut bytes = vec![0u8; 9_469_952];
        bytes[..4].copy_from_slice(b"KFC4");
        bytes[16..20].copy_from_slice(&8u32.to_le_bytes());
        bytes[20..24].copy_from_slice(&(tag.len() as u32).to_le_bytes());
        bytes[24..24 + tag.len()].copy_from_slice(tag);
        bytes
    };
    let new = header(b"1326332|release_1.0|2026-12-15");
    let old = header(b"1321983|release_1.0|2026-12-08");
    let clean = 217_018_368u64;
    let modified = 219_238_400u64;
    fx.steam_lists(&[(DATA_FILES[0], new.len() as u64, Some(sha1_of(&new))), (DATA_FILES[1], clean, None)]);
    fx.write(DATA_FILES[0], &new);
    fx.write(BACKUP_FILES[0], &old);
    std::fs::File::create(fx.game.join(DATA_FILES[1])).unwrap().set_len(modified).unwrap();
    std::fs::File::create(fx.game.join(BACKUP_FILES[1])).unwrap().set_len(clean).unwrap();
    fx.write("enshrouded.kfc.prepared.json", br#"{"scheme":"kiln-sf-prepared 3","target":"enshrouded","build":"27234833"}"#);
    fx.write("enshrouded.kfc.change-journal.json", br#"{"format":2,"dialect":"shroudforge"}"#);

    // The files alone should suffice, even before a fresh startup failure is logged.
    let quick = fx.quick();
    assert!(!quick.timed_out, "{} ms", quick.ms);
    for (findings, before_play) in [(quick.findings, true), (scan(&fx.input()).findings, false)] {
        let f = findings.iter().find(|f| f.id == "game-data-not-steam").expect("stale hosted pair");
        assert_eq!(f.args["mods"], "tweaks-one, tweaks-two, speed");
        assert_eq!(f.args["file"], DATA_FILES[1]);
        let fix = f.fix.as_ref().unwrap();
        assert_eq!(fix.action.as_deref(), Some("steam-verify"));
        assert_eq!(fix.token.is_empty(), before_play);
    }
    assert_eq!(std::fs::metadata(fx.game.join(DATA_FILES[1])).unwrap().len(), modified);
    assert_eq!(std::fs::read(fx.game.join(BACKUP_FILES[0])).unwrap(), old);
    // Steam repaired the pair. No standalone writer can put it back in this fixture.
    std::fs::OpenOptions::new().write(true).open(fx.game.join(DATA_FILES[1])).unwrap().set_len(clean).unwrap();
    let quick = fx.quick();
    assert!(!quick.timed_out && !ids(&quick).contains(&"game-data-not-steam"));
    assert!(!scan(&fx.input()).findings.iter().any(|f| f.id == "game-data-not-steam"));
}

/// A KFC4 header of `len` bytes carrying the build tag `tag` (`mixed::version` reads it).
fn kfc_header(tag: &[u8], len: usize) -> Vec<u8> {
    let mut bytes = vec![0u8; len];
    bytes[..4].copy_from_slice(b"KFC4");
    bytes[16..20].copy_from_slice(&8u32.to_le_bytes());
    bytes[20..24].copy_from_slice(&(tag.len() as u32).to_le_bytes());
    bytes[24..24 + tag.len()].copy_from_slice(tag);
    bytes
}

fn sized(fx: &Fx, rel: &str, len: u64) {
    std::fs::File::create(fx.game.join(rel)).unwrap().set_len(len).unwrap();
}

#[test]
fn quick_fingerprints_stay_while_the_files_stay_and_change_with_them() {
    let fx = Fx::new("fingerprint");
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one");
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    let fps = |q: &Quick| q.findings.iter().map(|f| f.fingerprint.clone().expect("every quick finding has one")).collect::<Vec<_>>();
    let first = fx.quick();
    assert_eq!(ids(&first), ["game-data-not-steam", "chain-missing"]);
    for fp in fps(&first) {
        assert!(fp.len() == 64 && fp.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b)), "SHA-256 hex: {fp}");
    }
    assert_ne!(fps(&first)[0], fps(&first)[1]);
    // the token stays private: the fingerprint is not the plan's token, and the cleared token is not what it hashes
    let page = scan(&fx.input());
    for f in &first.findings {
        assert!(f.fix.as_ref().unwrap().token.is_empty());
        assert!(page.findings.iter().all(|p| p.fix.as_ref().is_none_or(|x| x.token != *f.fingerprint.as_ref().unwrap())));
        assert_ne!(f.fingerprint, Some(fingerprint(&DoctorFinding { fingerprint: None, ..f.clone() })), "hashed before the token was cleared");
    }
    // the same files: the same fingerprints, check after check (a remembered Play anyway holds)
    assert_eq!(fps(&fx.quick()), fps(&first));
    assert_eq!(fps(&fx.quick()), fps(&first));
    // the live header's size changes: a new fingerprint for the data finding only
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one, and longer again");
    let second = fx.quick();
    assert_ne!(fps(&second)[0], fps(&first)[0]);
    assert_eq!(fps(&second)[1], fps(&first)[1]);
    // so does the live resources' size, and a backup that appears
    fx.write("enshrouded.kfc_resources", &[0u8; 65]);
    let third = fx.quick();
    assert_ne!(fps(&third)[0], fps(&second)[0]);
    fx.write("enshrouded.kfc.bak", b"another mod's header");
    assert_ne!(fps(&fx.quick())[0], fps(&third)[0]);
    // back to the first state: the first fingerprint again (the launcher forgets answers whose finding is gone)
    std::fs::remove_file(fx.game.join("enshrouded.kfc.bak")).unwrap();
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one");
    assert_eq!(fps(&fx.quick()), fps(&first));
}

#[test]
fn quick_check_agrees_with_the_page_when_the_backup_pair_is_steams_and_only_the_live_tag_differs() {
    let fx = Fx::new("bak-steam-live-tag");
    let steam = kfc_header(b"1326332|release_1.0|2026-12-15", 65_536);
    let live = kfc_header(b"1326332|release_1.0|2026-12-16", 65_536);
    let (clean, modified) = (4_096u64, 8_192u64);
    fx.steam_lists(&[(DATA_FILES[0], steam.len() as u64, Some(sha1_of(&steam))), (DATA_FILES[1], clean, None)]);
    fx.profile_with_eml();
    // the backup pair is exactly Steam's; the live header has Steam's size and another tag, the live resources grew
    fx.write(DATA_FILES[0], &live);
    fx.write(BACKUP_FILES[0], &steam);
    sized(&fx, DATA_FILES[1], modified);
    sized(&fx, BACKUP_FILES[1], clean);
    let page = scan(&fx.input());
    assert!(!page.findings.iter().any(|f| f.id == "game-data-not-steam"), "the page has nothing to fix");
    let q = fx.quick();
    assert!(!q.timed_out, "{} ms", q.ms);
    assert!(!ids(&q).contains(&"game-data-not-steam"), "the quick check agrees with the page: {:?}", ids(&q));
    // a backup header of another build (Steam's size, other bytes and tag): both still report it
    fx.write(BACKUP_FILES[0], &kfc_header(b"1321983|release_1.0|2026-12-08", 65_536));
    assert!(ids(&fx.quick()).contains(&"game-data-not-steam"));
    assert!(scan(&fx.input()).findings.iter().any(|f| f.id == "game-data-not-steam"));
}

/// `kiln/doctor/history.json` with one `steam-verify` record in `state`, asked for at `at` (unix seconds).
fn verify_record(fx: &Fx, state: &str, at: i64) {
    let history = serde_json::json!({"format": 1, "records": [{
        "id": format!("{}-steam-verify-0123456789abcdef", crate::util::ts_compact(at)), "action": "steam-verify",
        "finding": "game-data-not-steam", "at": crate::util::rfc3339(at), "by": "launcher", "state": state,
        "summary": "Asked Steam to check the game's files.", "changes": [{"op": "steam-verify", "path": ""}],
    }]});
    fx.write(HISTORY, serde_json::to_string(&history).unwrap().as_bytes());
}

#[test]
fn a_mismatch_back_after_steams_check_is_a_loop_with_steps_not_another_check() {
    let fx = Fx::new("verify-loop");
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.profile_with_eml();
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    // patched again at a start, no clean copy
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one");
    let data = |findings: Vec<DoctorFinding>| findings.into_iter().find(|f| f.id == "game-data-not-steam").expect("the data finding");
    let action = |f: &DoctorFinding| f.fix.as_ref().and_then(|x| x.action.clone());
    // no record yet: Steam's check, before Play and on the page
    assert_eq!(action(&data(fx.quick().findings)).as_deref(), Some("steam-verify"));
    let now = crate::util::now_unix();
    for state in ["waiting", "done"] {
        verify_record(&fx, state, now - 3600);
        let quick = fx.quick();
        assert!(!quick.timed_out, "{} ms", quick.ms);
        let quick_fp = data(quick.findings.clone()).fingerprint;
        let page = scan(&fx.input());
        for (f, before_play) in [(data(quick.findings), true), (data(page.findings.clone()), false)] {
            assert_eq!((f.level, f.check), (Level::Warning, Check::GameData), "{state}");
            assert_eq!(f.args["reason"], "verifyLoop");
            assert_eq!(f.args["mismatch"], "size");
            assert_eq!(f.args["file"], DATA_FILES[0]);
            assert_eq!(f.args["mods"], "some-eml-mod");
            assert_eq!(f.args["verifyState"], state);
            assert_eq!(f.args["verifyAt"], crate::util::rfc3339(now - 3600));
            // KR-2QZ6: a request still waiting is no proof that Steam's check ran. Its words say it was asked for
            // and not seen to finish; only a record Kiln saw finish says the check ran.
            if state == "done" {
                assert!(f.text.contains("although Steam's file check ran"), "{}", f.text);
                assert!(f.title.starts_with("Steam already checked"), "{}", f.title);
            } else {
                assert!(f.title.starts_with("Kiln asked Steam to check"), "{}", f.title);
                assert!(f.text.contains(&format!("Kiln asked Steam to check the game's files at {}", crate::util::rfc3339(now - 3600))), "{}", f.text);
                assert!(f.text.contains("has not seen that check finish"), "{}", f.text);
                assert!(!f.text.contains("check ran") && !f.title.contains("already checked"), "{} / {}", f.title, f.text);
            }
            let fix = f.fix.as_ref().unwrap();
            assert_eq!((fix.kind, fix.action.as_deref(), fix.game_closed, fix.undo), (FixKind::Advice, None, false, false));
            assert!(fix.changes.is_empty() && fix.blocked.is_none());
            assert_eq!(fix.steps.len(), 3);
            assert!(fix.steps.iter().all(|s| !s.contains("steam://")), "{:?}", fix.steps);
            assert_eq!(fix.token.is_empty(), before_play);
            assert_eq!(f.fingerprint.is_some(), before_play);
        }
        // the page's Fix cannot ask Steam again: Advice is the player's steps only
        let f = data(page.findings);
        let err = repair(&fx.input(), &f.id, &f.fix.as_ref().unwrap().token, By::Launcher, &|u| panic!("opened {u}")).unwrap_err();
        assert!(err.message.contains("Use "), "{}", err.message);
        assert_eq!(history(&fx.game).len(), 1, "nothing recorded");
        // another record (a new request) is another fingerprint before Play
        verify_record(&fx, state, now - 7200);
        assert_ne!(data(fx.quick().findings).fingerprint, quick_fp);
    }
    // a failed request never reached Steam: its check is offered again
    verify_record(&fx, "failed", now - 3600);
    assert_eq!(action(&data(fx.quick().findings)).as_deref(), Some("steam-verify"));
    // asked for, but the files were not written since (Steam has not started, or its check was called off)
    verify_record(&fx, "waiting", now + 3600);
    let quick = data(fx.quick().findings);
    assert_eq!((quick.level, action(&quick).as_deref()), (Level::Problem, Some("steam-verify")));
    assert_eq!(action(&data(scan(&fx.input()).findings)).as_deref(), Some("steam-verify"));
    // Steam's files are back: nothing to say, whatever the history holds
    verify_record(&fx, "waiting", now - 3600);
    fx.write("enshrouded.kfc", kfc);
    assert!(!ids(&fx.quick()).contains(&"game-data-not-steam"));
    assert_eq!(scan(&fx.input()).history[0].state, RecordState::Done);
}

/// Sets the modified time of a game file to `at` (unix seconds).
fn touch(fx: &Fx, rel: &str, at: i64) {
    let t = std::time::UNIX_EPOCH + Duration::from_secs(u64::try_from(at).unwrap());
    std::fs::File::options().write(true).open(fx.game.join(rel)).unwrap().set_modified(t).unwrap();
}

/// Kiln's own ShroudForge with its record of a pass in Kiln's last start: the start (`kiln/state/boot.json`) began at
/// `started`, Kiln's adapter hosted ShroudForge then (`kiln/state/shroudforge.json`), and ShroudForge's pass applied at `pass`.
fn hosted_sf_pass(fx: &Fx, started: i64, pass: i64) {
    let at = crate::util::rfc3339;
    fx.write("kiln/plugins/kiln-shroudforge.dll", b"x");
    fx.write("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"x");
    fx.write("kiln/plugins/shroudforge/version.json", br#"{"version":"1.8.5","build":"kiln.0000000","host":"kiln"}"#);
    fx.write("kiln/state/boot.json", serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.25", "pid": 412, "started": at(started), "written": at(started + 2), "side": "client",
    }).to_string().as_bytes());
    fx.write("kiln/state/shroudforge.json", serde_json::json!({
        "mode": "hosted", "source": "bundled", "pid": 412, "updated": started + 1, "startupPrepared": true,
        "bundled": {"version": "1.8.5", "build": "kiln.0000000"},
    }).to_string().as_bytes());
    fx.write("shroudforge/state.json", serde_json::json!({"schemaVersion": 1, "assets": {
        "schemaVersion": 1, "status": "applied", "phase": "startup", "target": "enshrouded", "completedAt": pass,
        "mods": [{"id": "sf-mod", "version": "1.0.0"}],
    }}).to_string().as_bytes());
}

#[test]
fn kilns_own_pass_after_steams_check_is_not_another_loader() {
    let fx = Fx::new("own-pass");
    let kfc = b"steam's own header file";
    let modded = b"a modded header, longer than steam's one";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.profile_with_eml();
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    fx.write("enshrouded.kfc", modded);
    let data = |findings: Vec<DoctorFinding>| findings.into_iter().find(|f| f.id == "game-data-not-steam").expect("the data finding");
    let reason = |f: &DoctorFinding| f.args.get("reason").cloned().unwrap_or_default();
    let both = |fx: &Fx| [data(fx.quick().findings), data(scan(&fx.input()).findings)];
    let now = crate::util::now_unix();
    verify_record(&fx, "waiting", now - 3600);
    for name in DATA_FILES {
        touch(&fx, name, now - 1210);
    }
    // a write after the request that no record of Kiln's explains: the loop's steps, as before
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop");
    }

    // Kiln's hosted ShroudForge wrote them in its pass of Kiln's last start, after the request: that is Kiln's own
    // work, not another loader, so Steam's check stays on offer
    hosted_sf_pass(&fx, now - 1300, now - 1200);
    for f in both(&fx) {
        assert_eq!((f.level, reason(&f).as_str()), (Level::Problem, "size"), "{}", f.text);
        assert_eq!(f.fix.as_ref().and_then(|x| x.action.as_deref()), Some("steam-verify"));
        assert!(!f.text.contains("Another mod loader"), "{}", f.text);
    }
    // a write after Kiln's pass ended is someone else's
    touch(&fx, DATA_FILES[0], now - 600);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop");
    }
    touch(&fx, DATA_FILES[0], now - 1210);
    // a pass that ended before the request did not write the files written after it
    hosted_sf_pass(&fx, now - 4100, now - 4000);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop");
    }
    // ShroudForge's own loader in the game folder: the record cannot tell its writes from Kiln's pass
    hosted_sf_pass(&fx, now - 1300, now - 1200);
    let sf_loader = crate::pe::build_test_dll(&["timeGetTime"], b"shroudforge/shroudforge-runtime.dll");
    fx.write("winmm.dll", &sf_loader);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop");
    }
    std::fs::remove_file(fx.game.join("winmm.dll")).unwrap();
    // nor with EML's own loader there (review): it rewrites the data files in the same start, within the pass's slack
    let eml_loader = crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH");
    fx.write("dbghelp.dll", &eml_loader);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop", "EML's own loader beside Kiln's pass");
    }
    std::fs::remove_file(fx.game.join("dbghelp.dll")).unwrap();
    // a record dated more than the slack ahead places no pass (review): else every later write would be Kiln's
    hosted_sf_pass(&fx, now - 1300, now + 4000);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop", "a future completedAt");
    }
    hosted_sf_pass(&fx, now - 1300, now - 1200);
    assert_eq!(reason(&fx.quick().findings.into_iter().find(|f| f.id == "game-data-not-steam").unwrap()), "size");
    std::fs::remove_file(fx.game.join("shroudforge/state.json")).unwrap();
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop", "no pass on record");
    }

    // kiln-eml's ownership receipt names the live pair as its own output
    let digest = |b: &[u8]| serde_json::json!({"size": b.len(), "sha256": crate::hash::sha256_hex(b)});
    let receipt = |header: &[u8]| serde_json::json!({
        "format": 1, "stem": "enshrouded",
        "files": {"enshrouded.kfc": digest(header), "enshrouded.kfc_resources": digest(&[0u8; 64])},
        "backups": {"enshrouded.kfc.bak": digest(kfc)},
    }).to_string();
    fx.write("kiln/eml/ownership/enshrouded.json", receipt(modded).as_bytes());
    for name in DATA_FILES {
        touch(&fx, name, now - 1210);
    }
    for f in both(&fx) {
        assert_eq!((f.level, reason(&f).as_str()), (Level::Problem, "size"), "{}", f.text);
    }
    // review: the receipt is kiln-eml's pass, and the pass must explain the writes as hosted ShroudForge's must
    const RECEIPT: &str = "kiln/eml/ownership/enshrouded.json";
    // a receipt written before the request: those bytes came back after it (a loader restoring kiln-eml's old output)
    touch(&fx, RECEIPT, now - 4000);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop", "a receipt from before the request");
    }
    touch(&fx, RECEIPT, now - 1300);
    assert_eq!(reason(&fx.quick().findings.into_iter().find(|f| f.id == "game-data-not-steam").unwrap()), "size");
    // a write after kiln-eml's pass ended
    touch(&fx, DATA_FILES[0], now - 600);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop", "a write after kiln-eml's pass");
    }
    touch(&fx, DATA_FILES[0], now - 1210);
    // ShroudForge's own loader beside kiln-eml: kiln-eml writing last does not make the loop Kiln's
    fx.write("winmm.dll", &sf_loader);
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop", "ShroudForge's own loader beside kiln-eml");
    }
    std::fs::remove_file(fx.game.join("winmm.dll")).unwrap();
    // the same size, other bytes: not what kiln-eml wrote
    let other: Vec<u8> = modded.iter().map(|b| b ^ 1).collect();
    fx.write("kiln/eml/ownership/enshrouded.json", receipt(&other).as_bytes());
    for f in both(&fx) {
        assert_eq!(reason(&f), "verifyLoop");
    }
}

#[test]
fn quick_check_finds_shroudforges_own_loader_with_drop_in_only_mods() {
    let fx = Fx::new("sf-dropins");
    let profile = |dropins: &str| fx.write(crate::paths::game::PROFILE,
        format!(r#"{{"format": 1, "id": "p", "generation": 1, "dropins": {dropins}, "mods": {{}}}}"#).as_bytes());
    // Kiln's ShroudForge, a ShroudForge package in ShroudForge's mods folder, and ShroudForge's own loader (KR-2QZ6)
    fx.write("kiln/plugins/kiln-shroudforge.dll", b"x");
    fx.write("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"x");
    fx.write("mods/sf-pack/mod.json", br#"{"id": "sf-pack", "name": "SF pack", "version": "1.0.0", "capabilities": ["patch"]}"#);
    fx.write("mods/sf-pack/extended.mod.json", br#"{"schemaVersion": 1, "enabled": true, "targets": ["enshrouded"], "settings": {}}"#);
    fx.write("winmm.dll", &crate::pe::build_test_dll(&["timeGetTime"], b"shroudforge/shroudforge-runtime.dll"));
    let page = |fx: &Fx| scan(&fx.input()).findings.into_iter().map(|f| f.id).collect::<Vec<_>>();
    const ID: &str = "outside-loader-shroudforge";
    // drop-ins only: Kiln hosts ShroudForge for them, and ShroudForge's own loader takes its place
    for dropins in ["true", r#"["shroudforge"]"#] {
        profile(dropins);
        let q = fx.quick();
        assert!(ids(&q).contains(&ID), "{dropins}: {:?} {:?}", ids(&q), q.skipped);
        assert!(page(&fx).iter().any(|id| id == ID), "{dropins}: the page too");
    }
    let f = fx.quick().findings.into_iter().find(|f| f.id == ID).unwrap();
    assert_eq!(f.args["files"], "winmm.dll");
    // the page's plan: Kiln's hosted ShroudForge reads the same folder, so no drop-in stops running
    let page_finding = scan(&fx.input()).findings.into_iter().find(|f| f.id == ID).unwrap();
    assert_eq!(page_finding.args["onlyThere"], "");
    // drop-ins off and no ShroudForge mod: the loader runs its own folder on purpose
    profile("false");
    assert!(!ids(&fx.quick()).contains(&ID));
    assert!(!page(&fx).iter().any(|id| id == ID));
    // without Kiln's ShroudForge, Kiln hosts nothing for the drop-ins either
    profile("true");
    std::fs::remove_file(fx.game.join("kiln/plugins/kiln-shroudforge.dll")).unwrap();
    assert!(!ids(&fx.quick()).contains(&ID));
    assert!(!page(&fx).iter().any(|id| id == ID));
}

#[test]
fn quick_check_finds_outside_loaders_chain_lines_and_missing_kiln_files() {
    let fx = Fx::new("cheap");
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    fx.kiln_installed(&["dinput8.dll", "kiln/kiln-core.dll", "kiln/plugins/kiln-eml.dll"], &["kiln/plugins/kiln-eml.dll"]);
    let q = fx.quick();
    assert_eq!(ids(&q), ["outside-loader-eml", "kiln-files", "chain-missing"], "worst first");
    let kiln = q.findings.iter().find(|f| f.id == "kiln-files").unwrap();
    assert_eq!(kiln.args["missing"], "1");
    assert_eq!(kiln.fix.as_ref().unwrap().kind, FixKind::RuntimeRepair);
    assert!(!q.timed_out);
    // the page's check lists the same three (it hashes Kiln's files too, so its "changed" count may differ)
    let page: Vec<String> = scan(&fx.input()).findings.into_iter().map(|f| f.id).collect();
    for id in ids(&q) {
        assert!(page.iter().any(|p| p == id), "{id} on the page too");
    }
    // another loader at dinput8.dll is Kiln's files' finding as well
    fx.write("kiln/plugins/kiln-eml.dll", b"kiln file");
    fx.write("dinput8.dll", &crate::pe::build_test_dll(&["DirectInput8Create"], b"EML_LOG_FILE_PATH"));
    let q = fx.quick();
    let kiln = q.findings.iter().find(|f| f.id == "kiln-files").expect("a foreign dinput8.dll");
    assert_eq!(kiln.args["missing"], "0");
    assert!(kiln.args.contains_key("proxy"));
}

#[test]
fn quick_check_shows_only_a_mismatch_with_steams_list_now() {
    let mut fx = Fx::new("evidence");
    fx.write("enshrouded.kfc", b"a modded header");
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    // no depot manifest of the installed build: nothing to compare with, so nothing shown
    let q = fx.quick();
    assert!(q.findings.is_empty(), "{:?}", ids(&q));
    assert!(q.skipped.iter().any(|s| s.contains("Steam's file list is unavailable")), "{:?}", q.skipped);
    // Steam's record of the game missing (or for another folder): no evidence either
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    assert_eq!(ids(&fx.quick()), ["game-data-not-steam"]);
    std::fs::remove_file(fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"))).unwrap();
    let q = fx.quick();
    assert!(q.findings.is_empty(), "{:?}", ids(&q));
    assert!(q.skipped.iter().any(|s| s.starts_with("game data: Steam's record")), "{:?}", q.skipped);
    // under Proton another loader loads only with an override, which only the last start tells: not shown before Play
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    fx.install.platform = Platform::Windows;
    assert!(ids(&fx.quick()).contains(&"outside-loader-eml"));
    fx.install.platform = Platform::Proton;
    assert!(!ids(&fx.quick()).contains(&"outside-loader-eml"));
}

#[test]
fn quick_check_out_of_time_or_failing_never_stops_the_start() {
    let fx = Fx::new("late");
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    let q = check(&fx.input(), Duration::ZERO);
    assert!(q.timed_out);
    assert!(q.findings.is_empty());
    assert_eq!(q.skipped.len(), 4, "{:?}", q.skipped);
    assert!(log_line(&q).contains("out of time, the start went on"), "{}", log_line(&q));
    // nothing readable at all (no Steam record, no profile, no receipt, an unreadable chain.ini): no finding, no panic
    std::fs::write(fx.game.join("kiln/chain.ini"), [0xff, 0xfe, 0x00]).unwrap();
    let q = fx.quick();
    assert!(q.findings.is_empty(), "{:?}", ids(&q));
    assert!(!q.timed_out);
}

#[test]
fn quick_check_log_line_names_what_it_found() {
    let fx = Fx::new("log");
    let q = fx.quick();
    // the data files could not be compared: not "no problems"
    assert!(log_line(&q).starts_with(&format!("quick check before Play in {}: nothing found (", fx.install.id)), "{}", log_line(&q));
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.write("enshrouded.kfc", kfc);
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    let q = fx.quick();
    assert!(q.skipped.is_empty(), "{:?}", q.skipped);
    assert!(log_line(&q).starts_with(&format!("quick check before Play in {}: no problems (", fx.install.id)), "{}", log_line(&q));
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    let q = fx.quick();
    assert!(log_line(&q).contains(": chain-missing ("), "{}", log_line(&q));
}

/// The time on a game folder shaped like a real install: Steam's record of every file of the game (sizes; the
/// resources file at its real size, sparse where the file system allows), Kiln installed (receipt of 40 files), a
/// chain.ini, a profile of 25 mods with their folders, and EML's loader next to the game. Run with `--nocapture` for the
/// number (REPORT.md); the bound here only catches a check that turned heavy (the target is well under 100 ms).
#[test]
fn quick_check_time_on_a_full_sized_game() {
    let fx = Fx::new("timing");
    let kfc: Vec<u8> = (0..9_400_000u32).map(|i| (i % 251) as u8).collect();
    let res_size: u64 = if cfg!(unix) { 48 << 30 } else { 64 << 20 };
    let mut files: Vec<(String, u64, Option<[u8; 20]>)> = vec![
        ("enshrouded.kfc".into(), kfc.len() as u64, Some(sha1_of(&kfc))),
        ("enshrouded.kfc_resources".into(), res_size, None),
        ("enshrouded.exe".into(), 3, None),
    ];
    for i in 0..30 {
        files.push((format!("redist/file{i}.dll"), 10, None));
    }
    let refs: Vec<(&str, u64, Option<[u8; 20]>)> = files.iter().map(|(n, s, h)| (n.as_str(), *s, *h)).collect();
    fx.steam_lists(&refs);
    fx.write("enshrouded.kfc", &kfc);
    std::fs::File::create(fx.game.join("enshrouded.kfc_resources")).unwrap().set_len(res_size).unwrap();
    let kiln: Vec<String> = (0..39).map(|i| format!("kiln/plugins/part{i}.dll")).chain(["dinput8.dll".to_string()]).collect();
    let kiln_refs: Vec<&str> = kiln.iter().map(String::as_str).collect();
    fx.kiln_installed(&kiln_refs, &[]);
    fx.write("kiln/chain.ini", b"[chain]\nchain\\present.dll\n[late]\n");
    fx.write("kiln/chain/present.dll", b"MZ");
    let mods: Vec<String> = (0..25).map(|i| format!(r#"{{"id": "mod-{i}", "path": "lib/mod-{i}", "enabled": true}}"#)).collect();
    fx.write(crate::paths::game::PROFILE, format!(r#"{{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {{"eml": [{}]}}}}"#, mods.join(",")).as_bytes());
    for i in 0..25 {
        fx.write(&format!("kiln/mods/mod-{i}/mod.json"), b"{}");
    }
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    // the first run after the launcher starts, then later ones
    let first = fx.quick();
    let mut later: Vec<u64> = (0..5).map(|_| fx.quick().ms).collect();
    later.sort_unstable();
    eprintln!("quick check on a full-sized game: first {} ms, then median {} ms (max {} ms); found {:?}", first.ms, later[2], later[4], ids(&first));
    assert!(ids(&first).contains(&"outside-loader-eml"), "{:?}", ids(&first));
    assert!(!first.timed_out);
    assert!(first.ms < TEST_CHEAP_MS && later[4] < TEST_CHEAP_MS, "{} ms, then at most {} ms", first.ms, later[4]);
}

#[test]
fn quick_skips_oversize_proxies_and_transient_update_files() {
    let fx = Fx::new("large");
    fx.profile_with_eml();
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    sized(&fx, "dbghelp.dll", MAX_LOADER_DLL + 1);
    assert_eq!(loader_class(&fx.game.join("dbghelp.dll"), None), Err(Unread::TooLarge(MAX_LOADER_DLL + 1)));
    fx.write("kiln/chain.ini", b"[chain]\nmissing.dll\n");
    let acf = fx.root.join(format!("steam/steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(&acf, text.replace("\"4\"", "\"1024\"")).unwrap();
    let q = fx.quick();
    assert!(q.findings.is_empty());
    assert!(log_line(&q).contains("updating"));
}

#[test]
fn quick_check_budget_for_standalone_eml_and_ual_at_hotfix9_sizes() {
    let fx = Fx::new("kr-cdjj-budget");
    let mut clean_kfc = vec![0u8; 9_469_952];
    clean_kfc[..4].copy_from_slice(b"KFC4");
    clean_kfc[16..20].copy_from_slice(&8u32.to_le_bytes());
    let tag = b"1326332|release_1.0|2026-12-15";
    clean_kfc[20..24].copy_from_slice(&(tag.len() as u32).to_le_bytes());
    clean_kfc[24..24 + tag.len()].copy_from_slice(tag);
    let mut patched_kfc = clean_kfc.clone();
    patched_kfc.extend_from_slice(b"standalone-eml-patch");

    let steam_res_size = 217_018_368u64;
    let patched_res_size = 217_948_160u64;
    fx.steam_lists(&[
        ("enshrouded.kfc", clean_kfc.len() as u64, Some(sha1_of(&clean_kfc))),
        ("enshrouded.kfc_resources", steam_res_size, None),
        ("enshrouded.exe", 3, None),
    ]);
    fx.write("enshrouded.kfc", &patched_kfc);
    fx.write("enshrouded.kfc.bak", &clean_kfc);
    std::fs::File::create(fx.game.join("enshrouded.kfc_resources")).unwrap().set_len(patched_res_size).unwrap();
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"EML_LOG_FILE_PATH"));
    fx.write("xinput9_1_0.dll", &crate::pe::build_test_dll(&["XInputGetState", "IsUltimateASILoader"], b""));
    fx.write("plugins/MoveFullChests.asi", b"MZ");
    fx.write(
        "kiln/state/boot.json",
        br#"{"format":1,"kiln":"0.2.0-dev.33.6","pid":6100,"side":"client","chain":[{"path":"..\\xinput9_1_0.dll","status":"loaded"}]}"#,
    );
    fx.write(
        "kiln/state/progress.json",
        br#"{"format":1,"pid":6100,"started":"2026-12-15T12:00:00Z","side":"client","kiln":"0.2.0-dev.33.6","state":"loading","stage":"game"}"#,
    );
    fx.write("kiln/state/overlay-start.guard", b"5 1 2 0 0 0 0.2.0-dev.33.6 hash123\n");
    fx.write(
        crate::prestart::EML_JSON,
        br#"{"format":1,"pid":6100,"phase":"aside","aside":"C:\\Games\\Enshrouded\\dbghelp.dll is loaded: EML's own loader patched the game files this start","loaders":["C:\\Games\\Enshrouded\\dbghelp.dll"],"mods":[{"id":"quick-eml-mod","state":"aside"}]}"#,
    );

    let q = fx.quick();
    eprintln!("quick check standalone EML + UAL at Hotfix 9 sizes: {} ms; found {:?}", q.ms, ids(&q));
    assert!(!q.timed_out && q.ms < TEST_CHEAP_MS, "{} ms", q.ms);
    let gd = q.findings.iter().find(|f| f.id == "game-data-not-steam").expect("standaloneEml finding");
    assert_eq!(gd.args.get("reason").map(String::as_str), Some("standaloneEml"));
    assert_eq!(gd.args.get("writerFile").map(String::as_str), Some("dbghelp.dll"));
    assert_eq!(gd.fix.as_ref().unwrap().kind, FixKind::Advice);
    assert!(gd.fix.as_ref().unwrap().token.is_empty());
    assert!(q.findings.iter().all(|f| f.id != "startup-loader-ual"), "quick check stays non-blocking for UAL");

    // In-place same-size standalone EML patch must SHA-1 hash the 9.47 MiB header to distinguish it from a #306
    // Steam-updated header; allow a generous debug-build cap (like hotfix9_quick_catches_rollback_and_same_version_baseline_mismatch)
    // while still confirming standaloneEml attribution.
    let mut inplace_kfc = clean_kfc.clone();
    *inplace_kfc.last_mut().unwrap() ^= 0x55;
    fx.write("enshrouded.kfc", &inplace_kfc);
    let q_inplace = check(&fx.input(), Duration::from_secs(5));
    eprintln!("quick check in-place standalone EML at Hotfix 9 sizes: {} ms; found {:?}", q_inplace.ms, ids(&q_inplace));
    assert!(!q_inplace.timed_out, "{} ms", q_inplace.ms);
    let gd2 = q_inplace.findings.iter().find(|f| f.id == "game-data-not-steam").expect("in-place standaloneEml");
    assert_eq!(gd2.args.get("reason").map(String::as_str), Some("standaloneEml"));
}

#[test]
fn greeneye_advice_uses_only_enabled_mods_and_never_repairs_an_opt_out() {
    use crate::install::GREENEYE_DLL;
    let fx = Fx::new("greeneye");
    fx.kiln_installed(&[], &[]);
    assert!(fx.quick().findings.is_empty());
    fx.write(crate::paths::game::PROFILE, br#"{"format":1,"id":"p","generation":1,"dropins":false,"mods":{"greeneye":[
        {"id":"radiance","path":"lib/light"},{"id":"hidden","path":"lib/hidden","enabled":false}]}}"#);
    let quick = fx.quick();
    assert_eq!(ids(&quick), ["greeneye-support"]);
    assert_eq!(quick.findings[0].args["mods"], "radiance");
    assert!(quick.findings[0].fix.is_none());
    fx.kiln_installed(&[GREENEYE_DLL], &[GREENEYE_DLL]);
    let quick = fx.quick();
    assert_eq!(ids(&quick), ["kiln-files"]);
    assert_eq!(quick.findings[0].args["greeneye"], "radiance");
    assert!(quick.findings[0].text.contains("quarantined"));
    fx.write(GREENEYE_DLL, b"present");
    assert!(fx.quick().findings.is_empty());
}

// ---------------------------------------------------------------- loader DLLs at their real sizes (KR-6Q5G)

/// EML's own `dbghelp.dll` and ShroudForge's, as long as they are today.
const EML_LEN: u64 = 20_614_895;
const SF_LEN: u64 = 10_684_416;
const EML_TEXT: &[u8] = b"EML_LOG_FILE_PATH";
const SF_TEXT: &[u8] = b"shroudforge/shroudforge-runtime.dll";

/// A loader DLL of `len` bytes with `text` at `at` (None: its very last bytes).
fn big_loader(fx: &Fx, rel: &str, exports: &[&str], text: &[u8], len: u64, at: Option<u64>) {
    use std::io::{Seek, SeekFrom, Write};
    fx.write(rel, &crate::pe::build_test_dll(exports, b""));
    let mut file = std::fs::OpenOptions::new().write(true).open(fx.game.join(rel)).unwrap();
    file.set_len(len).unwrap();
    file.seek(SeekFrom::Start(at.unwrap_or(len - text.len() as u64))).unwrap();
    file.write_all(text).unwrap();
}

#[test]
fn quick_check_finds_emls_and_shroudforges_loaders_at_their_real_sizes() {
    let fx = Fx::new("real-sizes");
    fx.profile_with_eml();
    big_loader(&fx, "dbghelp.dll", &["MiniDumpWriteDump"], EML_TEXT, EML_LEN, None);
    big_loader(&fx, "winmm.dll", &["timeGetTime"], SF_TEXT, SF_LEN, None);
    let q = fx.quick();
    assert_eq!(ids(&q), ["outside-loader-eml", "outside-loader-shroudforge"], "{}", log_line(&q));
    assert!(!q.timed_out);
    // the page's findings for the same files
    let page = scan(&fx.input()).findings;
    for found in &q.findings {
        let same = page.iter().find(|f| f.id == found.id).expect("on the page too");
        assert_eq!((&found.level, &found.args["files"], &found.title), (&same.level, &same.args["files"], &same.title));
    }
    // and the same fingerprints while the files stay ("Play anyway")
    let prints = |q: &Quick| q.findings.iter().map(|f| f.fingerprint.clone().unwrap()).collect::<Vec<_>>();
    assert_eq!(prints(&fx.quick()), prints(&q));
}

#[test]
fn a_loader_up_to_the_cap_is_read_and_a_bigger_one_is_named_as_not_looked_at() {
    for (name, len, read) in [("under", MAX_LOADER_DLL - 1, true), ("at", MAX_LOADER_DLL, true), ("over", MAX_LOADER_DLL + 1, false)] {
        let fx = Fx::new(&format!("cap-{name}"));
        fx.profile_with_eml();
        big_loader(&fx, "dbghelp.dll", &[], EML_TEXT, len, None);
        let q = fx.quick();
        let line = log_line(&q);
        if read {
            assert_eq!(ids(&q), ["outside-loader-eml"], "{name}: {line}");
        } else {
            assert!(q.findings.is_empty() && !q.timed_out, "{name}: {line}");
            let skipped = format!("loaders: dbghelp.dll: {len} bytes, more than the 64 MiB Kiln reads here");
            assert!(q.skipped.contains(&skipped), "{:?}", q.skipped);
            assert!(line.contains(&skipped) && !line.contains("no problems"), "{line}");
            // the launcher read it on its own: then it is known, as on the page
            crate::pe::classify_proxy(&fx.game.join("dbghelp.dll")).unwrap();
            assert_eq!(ids(&fx.quick()), ["outside-loader-eml"], "{name}");
        }
    }
}

#[test]
fn a_marker_at_the_very_end_or_across_two_pieces_is_found() {
    let piece = loader_read::PIECE;
    let wide: Vec<u8> = EML_TEXT.iter().flat_map(|b| [*b, 0]).collect();
    let places = [("end", EML_TEXT, EML_LEN, None), ("border", EML_TEXT, 3 * piece, Some(piece - 5)),
        ("last-piece", EML_TEXT, 2 * piece + 7, Some(2 * piece - 3)), ("wide-border", &wide, 3 * piece, Some(piece - 5)), ("wide-end", &wide, 2 * piece + 7, None)];
    for (name, text, len, at) in places {
        let fx = Fx::new(&format!("marker-{name}"));
        big_loader(&fx, "dbghelp.dll", &[], text, len, at);
        let class = loader_class(&fx.game.join("dbghelp.dll"), None).unwrap().unwrap();
        assert_eq!(class.kind, crate::pe::ProxyKind::Eml, "{name}");
    }
}

/// Every marker of every engine (and Kiln's own, and what is no loader): the check reads a file as the same class
/// `classify_bytes` gives, whether it reads it or takes the launcher's, and so as the page's `loader_bytes`.
#[test]
fn the_class_of_a_loader_is_the_full_checks() {
    use crate::pe::{build_test_dll, classify_bytes, classify_proxy};
    let wide = |t: &str| t.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
    let mut fixtures: Vec<Vec<u8>> = Vec::new();
    for engine in crate::engines::ENGINES {
        for export in engine.exports {
            fixtures.push(build_test_dll(&["DirectInput8Create", export], b""));
        }
        for text in engine.texts {
            fixtures.push(build_test_dll(&["DirectInput8Create"], text.to_ascii_uppercase().as_bytes()));
            fixtures.push(build_test_dll(&[], &wide(text)));
        }
    }
    for (exports, extra) in [
        (&["KilnProxyInfo"][..], &b""[..]),
        (&["DirectInput8Create"], b"KilnProxy/2 0.2.0-dev\0"),
        (&["DirectInput8Create"], b"shroudforge/config/modloader-config.json and EML_LOG_FILE_PATH"),
        (&[], b"EML_LOG_FILE_PATH m182-holster isEnemy(values) m182_native.json"),
        (&[], b"EML_LOG_FILE_PATH mod-loader-runtime\\src\\native\\x.rs"),
        (&["DirectInput8Create"], b""),
        (&["SteamAPI_Init", "SteamAPI_RunCallbacks"], b"valve"),
    ] {
        fixtures.push(build_test_dll(exports, extra));
    }
    fixtures.push(build_test_dll(&["DirectInput8Create"], &wide("Z:\\x\\kiln\\kiln-core.dll")));
    let mut wine = build_test_dll(&[], b"reshade");
    wine[0x40..0x40 + crate::pe::WINE_BUILTIN_MARKER.len()].copy_from_slice(crate::pe::WINE_BUILTIN_MARKER.as_bytes());
    let mut x86 = build_test_dll(&[], EML_TEXT);
    x86[0x84..0x86].copy_from_slice(&0x14cu16.to_le_bytes());
    fixtures.extend([wine, x86, b"MZ and no more".to_vec(), Vec::new()]);

    let fx = Fx::new("classes");
    let mut hosted = 0;
    for (i, bytes) in fixtures.iter().enumerate() {
        let path = fx.game.join(format!("{i}.dll"));
        std::fs::write(&path, bytes).unwrap();
        let full = classify_bytes(bytes);
        let read = loader_class(&path, None).unwrap().unwrap();
        assert_eq!(read, crate::pe::ProxyClass { sha256: None, ..full.clone() }, "fixture {i}");
        // the launcher's own classification of the same file is taken as it is
        assert_eq!(classify_proxy(&path).unwrap(), full, "fixture {i}");
        assert_eq!(loader_class(&path, None).unwrap().unwrap(), full, "fixture {i}");
        let quick = crate::engines::Engine::of_proxy(read.kind).filter(|e| read.modified.is_none() && hosted_engine(*e));
        assert_eq!(super::super::loader_bytes(&path).map(|(e, _, size)| (e, size)), quick.map(|e| (e, bytes.len() as u64)), "fixture {i}");
        hosted += usize::from(quick.is_some());
    }
    assert!(hosted > 8, "{hosted} hosted loaders among {}", fixtures.len());
}

#[test]
fn time_running_out_in_the_middle_keeps_what_is_certain_and_names_the_rest() {
    let fx = Fx::new("slow-disk");
    fx.profile_with_eml();
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    fx.kiln_installed(&["dinput8.dll", "kiln/kiln-core.dll"], &["kiln/kiln-core.dll"]);
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&[], EML_TEXT));
    big_loader(&fx, "winmm.dll", &["timeGetTime"], SF_TEXT, 3 * loader_read::PIECE, None);
    fx.write("version.dll", &crate::pe::build_test_dll(&[], b"a small one"));
    // every piece after a file's first takes longer than the whole budget
    loader_read::SLOW_DISK.set(Duration::from_secs(3));
    let q = check(&fx.input(), Duration::from_secs(2));
    assert!(q.timed_out);
    assert_eq!(ids(&q), ["outside-loader-eml", "kiln-files", "chain-missing"], "{}", log_line(&q));
    for rest in ["loaders: winmm.dll: out of time", "loaders: version.dll: out of time"] {
        assert!(q.skipped.iter().any(|s| s == rest), "{rest}: {:?}", q.skipped);
    }
    assert!(q.findings.iter().all(|f| f.fingerprint.is_some() && f.fix.as_ref().unwrap().token.is_empty()));
    let line = log_line(&q);
    assert!(line.contains(": outside-loader-eml, kiln-files, chain-missing (") && line.ends_with("; out of time, not everything was checked"), "{line}");
    // with time to spare the rest is found, and what was certain is as it was
    loader_read::SLOW_DISK.set(Duration::ZERO);
    let later = fx.quick();
    assert_eq!(ids(&later), ["outside-loader-eml", "outside-loader-shroudforge", "kiln-files", "chain-missing"]);
    assert!(!later.timed_out);
    for f in &q.findings {
        assert!(later.findings.contains(f), "{} as before", f.id);
    }
}

#[test]
fn a_loader_is_read_once_while_it_stays_and_not_at_all_when_the_launcher_knows_it() {
    let fx = Fx::new("once");
    fx.profile_with_eml();
    big_loader(&fx, "dbghelp.dll", &[], EML_TEXT, 2 * loader_read::PIECE, None);
    big_loader(&fx, "winmm.dll", &["timeGetTime"], SF_TEXT, 2 * loader_read::PIECE, None);
    // as the launcher's status poll leaves it
    crate::pe::classify_proxy(&fx.game.join("winmm.dll")).unwrap();
    let reads = || loader_read::READ.with_borrow_mut(std::mem::take);
    reads();
    assert_eq!(ids(&fx.quick()), ["outside-loader-eml", "outside-loader-shroudforge"]);
    assert_eq!(reads(), [fx.game.join("dbghelp.dll")]);
    assert_eq!(ids(&fx.quick()), ["outside-loader-eml", "outside-loader-shroudforge"]);
    assert!(reads().is_empty(), "an unchanged file is not read again");
    // a changed file is read again
    big_loader(&fx, "dbghelp.dll", &[], b"no marker here", 2 * loader_read::PIECE + 1, None);
    assert_eq!(ids(&fx.quick()), ["outside-loader-shroudforge"]);
    assert_eq!(reads(), [fx.game.join("dbghelp.dll")]);
    // no mod any loader would take: nothing is read
    big_loader(&fx, "dbghelp.dll", &[], EML_TEXT, 3 * loader_read::PIECE, None);
    fx.write(crate::paths::game::PROFILE, br#"{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {}}"#);
    assert!(fx.quick().findings.is_empty());
    assert!(reads().is_empty());
}

#[test]
fn what_could_not_be_read_is_named_and_the_log_does_not_say_no_problems() {
    let fx = Fx::new("unread");
    fx.profile_with_eml();
    // a folder where the DLL would be
    std::fs::create_dir(fx.game.join("dbghelp.dll")).unwrap();
    let named = |q: &Quick, what: &str| q.skipped.iter().any(|s| s.starts_with(what));
    let q = fx.quick();
    assert!(named(&q, "loaders: dbghelp.dll: a link or special file"), "{:?}", q.skipped);
    #[cfg(unix)]
    {
        fx.write("elsewhere.dll", &crate::pe::build_test_dll(&[], EML_TEXT));
        std::os::unix::fs::symlink(fx.game.join("elsewhere.dll"), fx.game.join("winmm.dll")).unwrap();
        let q = fx.quick();
        assert!(q.findings.is_empty() && named(&q, "loaders: winmm.dll: "), "{} {:?}", q.findings.len(), q.skipped);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        fx.write("winmm.dll", &crate::pe::build_test_dll(&[], EML_TEXT));
        // held by another program with no sharing
        let _held = std::fs::OpenOptions::new().read(true).share_mode(0).open(fx.game.join("winmm.dll")).unwrap();
        let q = fx.quick();
        assert!(q.findings.is_empty() && named(&q, "loaders: winmm.dll: could not be read"), "{:?}", q.skipped);
    }
    // a profile, receipt or chain file that cannot be read says so too
    fx.write(crate::paths::game::PROFILE, &vec![b' '; (2 << 20) + 1]);
    fx.write(crate::paths::game::RECEIPT, b"{ not json");
    sized(&fx, "kiln/chain.ini", crate::chain::MAX_BYTES as u64 + 1);
    let q = fx.quick();
    for what in ["loaders: kiln/profile.json: ", "Kiln's files: kiln/.install.json: ", "chain.ini: "] {
        assert!(named(&q, what), "{what}: {:?}", q.skipped);
    }
    assert!(q.findings.is_empty() && !log_line(&q).contains("no problems"), "{}", log_line(&q));
}

#[test]
fn a_20_mb_loader_is_told_apart_by_every_check_that_asks() {
    let fx = Fx::new("big-everywhere");
    fx.profile_with_eml();
    // EML's fallback at dinput8.dll (it was over the old cap: Kiln's files said nothing)
    fx.kiln_installed(&["dinput8.dll"], &[]);
    big_loader(&fx, "dinput8.dll", &["DirectInput8Create"], EML_TEXT, EML_LEN, None);
    let q = fx.quick();
    let kiln = q.findings.iter().find(|f| f.id == "kiln-files").expect("a foreign dinput8.dll");
    assert_eq!(kiln.args["proxy"], crate::engines::Engine::Eml.name());
    let inventory = crate::mixed_inventory::inspect_game(&fx.game, None, Some((Instant::now(), TEST_BUDGET)));
    assert!(inventory.components.iter().any(|c| c.filename == "dinput8.dll"), "the quick inventory reads it too");
    // the data-file checks' own look at the loaders
    big_loader(&fx, "dbghelp.dll", &[], EML_TEXT, EML_LEN, None);
    big_loader(&fx, "winmm.dll", &["timeGetTime"], SF_TEXT, SF_LEN, None);
    let loaders = super::super::stale_backup::confirmed_loaders(&fx.input(), &fx.roots);
    let files: Vec<&str> = loaders.iter().map(|l| l.file.as_str()).collect();
    for file in ["dinput8.dll", "dbghelp.dll", "winmm.dll"] {
        assert!(files.contains(&file), "{file}: {files:?}");
    }
}

#[test]
fn past_the_time_no_other_file_is_opened_and_a_known_loader_still_counts() {
    let fx = Fx::new("late-known");
    fx.profile_with_eml();
    big_loader(&fx, "dbghelp.dll", &[], EML_TEXT, 3 * loader_read::PIECE, None);
    fx.write("version.dll", &crate::pe::build_test_dll(&[], b"a small one"));
    fx.write("winmm.dll", &crate::pe::build_test_dll(&["timeGetTime"], SF_TEXT));
    // the launcher read this one before; it comes after the slow file
    crate::pe::classify_proxy(&fx.game.join("winmm.dll")).unwrap();
    loader_read::READ.with_borrow_mut(Vec::clear);
    loader_read::SLOW_DISK.set(Duration::from_secs(3));
    let q = check(&fx.input(), Duration::from_secs(2));
    loader_read::SLOW_DISK.set(Duration::ZERO);
    assert_eq!(ids(&q), ["outside-loader-shroudforge"], "{}", log_line(&q));
    assert!(q.timed_out);
    for rest in ["loaders: dbghelp.dll: out of time", "loaders: version.dll: out of time"] {
        assert!(q.skipped.iter().any(|s| s == rest), "{rest}: {:?}", q.skipped);
    }
    assert_eq!(loader_read::READ.with_borrow_mut(std::mem::take), [fx.game.join("dbghelp.dll")], "nothing is opened past the time");
    // no time at all: not even the folder is looked into
    let late = outside_loaders(&fx.game, Instant::now(), Duration::ZERO);
    assert!(late.late && late.findings.is_empty());
    assert_eq!(late.missed, [OUT_OF_TIME]);
}

/// EML's own loader wrote the data files at the last start, and its 20 MB file comes from a slow disk: the advice depends
/// on that file, so no other advice is given, and the checks that need no such file are not held up by it.
#[test]
fn a_slow_writer_of_the_data_files_gives_no_wrong_advice_and_holds_up_no_other_check() {
    let fx = Fx::new("slow-writer");
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one");
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    fx.write(
        crate::prestart::EML_JSON,
        br#"{"format":1,"pid":6100,"phase":"aside","aside":"C:\\Games\\Enshrouded\\dbghelp.dll is loaded: EML's own loader patched the game files this start","loaders":["C:\\Games\\Enshrouded\\dbghelp.dll"]}"#,
    );
    big_loader(&fx, "dbghelp.dll", &["MiniDumpWriteDump"], EML_TEXT, 3 * loader_read::PIECE, None);
    fx.write("kiln/chain.ini", b"[chain]\nchain\\gone.dll\n");
    fx.kiln_installed(&["dinput8.dll", "kiln/kiln-core.dll"], &["kiln/kiln-core.dll"]);
    loader_read::SLOW_DISK.set(Duration::from_secs(3));
    let q = check(&fx.input(), Duration::from_secs(2));
    loader_read::SLOW_DISK.set(Duration::ZERO);
    assert_eq!(ids(&q), ["kiln-files", "chain-missing"], "{}", log_line(&q));
    assert!(q.timed_out && q.skipped.iter().any(|s| s == "game data: not checked (out of time)"), "{:?}", q.skipped);
    let q = fx.quick();
    let data = q.findings.iter().find(|f| f.id == "game-data-not-steam").expect("with time it is found");
    assert_eq!(data.args["reason"], "standaloneEml");
}

#[test]
fn a_replaced_dinput8_is_certain_while_the_other_dlls_come_from_a_slow_disk() {
    let fx = Fx::new("slow-inventory");
    fx.kiln_installed(&["dinput8.dll"], &[]);
    fx.write("dinput8.dll", &crate::pe::build_test_dll(&["DirectInput8Create"], b"an editor"));
    big_loader(&fx, "xinput1_4.dll", &["XInputGetState"], b"its pair", 3 * loader_read::PIECE, None);
    loader_read::SLOW_DISK.set(Duration::from_secs(3));
    let q = check(&fx.input(), Duration::from_secs(2));
    loader_read::SLOW_DISK.set(Duration::ZERO);
    assert_eq!(ids(&q), ["kiln-files"], "{}", log_line(&q));
    assert!(q.findings[0].args.contains_key("proxy") && !q.findings[0].args.contains_key("mixedPaired"));
    assert!(q.timed_out && q.skipped.iter().any(|s| s == "Kiln's files: mixed components: not checked (out of time)"), "{:?}", q.skipped);
}

#[test]
fn a_file_that_grows_while_it_is_read_is_named_and_read_no_further_than_its_first_size() {
    let fx = Fx::new("growing");
    fx.profile_with_eml();
    big_loader(&fx, "dbghelp.dll", &[], EML_TEXT, 3 * loader_read::PIECE, None);
    let path = fx.game.join("dbghelp.dll");
    let done = std::sync::atomic::AtomicBool::new(false);
    let read = std::thread::scope(|s| {
        s.spawn(|| {
            use std::io::Write;
            while !done.load(std::sync::atomic::Ordering::Relaxed) {
                // opened and closed each time: Windows then tells everyone the new size
                std::fs::OpenOptions::new().append(true).open(&path).unwrap().write_all(&[0; 4096]).unwrap();
                std::thread::sleep(Duration::from_millis(10));
            }
        });
        loader_read::SLOW_DISK.set(Duration::from_millis(500));
        let read = loader_class(&path, None);
        loader_read::SLOW_DISK.set(Duration::ZERO);
        done.store(true, std::sync::atomic::Ordering::Relaxed);
        read
    });
    assert_eq!(read, Err(Unread::Changed));
    // at rest it is what it is
    assert_eq!(loader_class(&path, None).unwrap().unwrap().kind, crate::pe::ProxyKind::Eml);
}

#[test]
fn chain_lines_the_check_does_not_follow_are_named() {
    let fx = Fx::new("chain-named");
    fx.write("kiln/chain.ini", b"[chain]\nZ:\\elsewhere\\a.dll\n");
    let named = |q: &Quick, what: &str| q.skipped.iter().any(|s| s.starts_with(what)) && !log_line(q).contains("no problems");
    let q = fx.quick();
    assert!(q.findings.is_empty() && named(&q, "chain.ini: 1 full path(s)"), "{:?}", q.skipped);
    let many: String = (0..=crate::chain::MAX_ENTRIES).map(|i| format!("chain\\{i}.dll\n")).collect();
    fx.write("kiln/chain.ini", format!("[chain]\n{many}").as_bytes());
    let q = fx.quick();
    assert!(q.findings.is_empty() && named(&q, "chain.ini: more lines than Kiln reads"), "{:?}", q.skipped);
}

/// The line Kiln writes for a loader that was next to the game before it (`install::chain_line`): the file is looked at, and nothing is
/// said about a name that cannot be checked. A name above the game folder is still refused.
#[test]
fn kilns_own_line_to_a_loader_beside_the_game_is_looked_at() {
    let fx = Fx::new("chain-beside");
    fx.profile_with_eml();
    fx.write("xinput9_1_0.dll", &crate::pe::build_test_dll(&["XInputGetState", "IsUltimateASILoader"], b""));
    fx.write("kiln/chain.ini", b"[chain]\n..\\xinput9_1_0.dll\n[late]\n..\\xinput9_1_0.dll\n");
    let q = fx.quick();
    assert!(q.findings.is_empty() && q.skipped.iter().all(|s| !s.contains("cannot check this file name")), "{:?}", q.skipped);
    // one that is a loader Kiln warns about is found, by the line and by the page too
    fx.write("own-eml.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    fx.write("kiln/chain.ini", b"[chain]\n../own-eml.dll\n");
    let q = fx.quick();
    assert_eq!(ids(&q), ["outside-loader-eml"], "{:?}", q.skipped);
    assert!(scan(&fx.input()).findings.iter().any(|f| f.id == "outside-loader-eml"), "the page finds it too");
    // the same file under a name that is looked at anyway is found once, as the file it is
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    fx.write("kiln/chain.ini", b"[chain]\n..\\dbghelp.dll\n");
    assert_eq!(ids(&fx.quick()), ["outside-loader-eml"]);
    fx.write("sub/a.txt", b"");
    fx.write("kiln/chain/a.txt", b"");
    fx.write("x.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    std::fs::remove_file(fx.game.join("dbghelp.dll")).unwrap();  // it is found without a line too
    for above in ["..\\..\\x.dll", "..\\sub\\..\\..\\x.dll", "chain\\..\\..\\x.dll", "..\\sub\\..\\x.dll", ".\\..\\x.dll", "../../x.dll",
        "..\\x.dll:s.dll", "..\\C:\\x.dll", "..\\NUL.dll", "..\\sub.\\x.dll"] {
        fx.write("kiln/chain.ini", format!("[chain]\n{above}\n").as_bytes());
        let q = fx.quick();
        assert!(q.findings.is_empty() && q.skipped.iter().any(|s| s.contains("cannot check this file name safely")), "{above}: {:?} {:?}", ids(&q), q.skipped);
    }
    #[cfg(unix)]
    {
        fx.write("kiln/away/x.dll", &crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
        std::os::unix::fs::symlink(fx.game.join("kiln/away"), fx.game.join("link")).unwrap();
        fx.write("kiln/chain.ini", b"[chain]\n..\\link\\x.dll\n");
        let q = fx.quick();
        assert!(q.findings.is_empty() && q.skipped.iter().any(|s| s.contains("symlinks are not allowed")), "{:?}", q.skipped);
    }
}

/// The time of a check that reads a 20 MB loader, and one at the cap, for the first time, and of the next one
/// (`--release --nocapture`; REPORT.md, REVIEW.md).
#[test]
fn quick_check_time_with_a_big_loader() {
    for len in [EML_LEN, MAX_LOADER_DLL] {
        let fx = Fx::new(&format!("timing-{len}"));
        fx.profile_with_eml();
        // bytes like a real DLL's, so the marker search has near misses to pass over
        let mut x = 0x2545_f491_4f6c_dd1du64;
        let mut dll = crate::pe::build_test_dll(&["MiniDumpWriteDump"], EML_TEXT);
        dll.extend((dll.len() as u64..len).map(|_| {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            (x >> 24) as u8
        }));
        fx.write("dbghelp.dll", &dll);
        let first = fx.quick();
        let again = fx.quick();
        eprintln!("quick check with a loader of {len} bytes: first {} ms, then {} ms", first.ms, again.ms);
        for q in [first, again] {
            assert_eq!(ids(&q), ["outside-loader-eml"]);
        }
    }
}

// ---------------------------------------------------------------- the other questions that read a loader (embervale-toolkit review)

/// The check of `fx` while every piece after a file's first takes longer than the whole budget.
fn slow_check(fx: &Fx) -> Quick {
    loader_read::SLOW_DISK.set(Duration::from_secs(3));
    let q = check(&fx.input(), Duration::from_secs(2));
    loader_read::SLOW_DISK.set(Duration::ZERO);
    q
}

fn data_reason(q: &Quick) -> Option<&str> {
    q.findings.iter().find(|f| f.id == "game-data-not-steam").map(|f| f.args["reason"].as_str())
}

/// The time ran out over the data files: no finding about them, and the check says so.
fn assert_not_compared(q: &Quick) {
    assert_eq!(data_reason(q), None, "{}", log_line(q));
    assert!(q.timed_out && q.skipped.iter().any(|s| s == "game data: not checked (out of time)"), "{:?}", q.skipped);
}

/// EML's own loader reported that it wrote the files. Whether ShroudForge owns them as well takes a look at every other
/// loader, and one of those comes from a slow disk: without that look the advice for EML alone could be wrong.
#[test]
fn whether_shroudforge_owns_the_data_files_is_asked_within_the_time() {
    let fx = Fx::new("slow-owner");
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one");
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    fx.write(
        crate::prestart::EML_JSON,
        br#"{"format":1,"pid":6100,"phase":"aside","aside":"C:\\Games\\Enshrouded\\dbghelp.dll is loaded: EML's own loader patched the game files this start","loaders":["C:\\Games\\Enshrouded\\dbghelp.dll"]}"#,
    );
    fx.write("dbghelp.dll", &crate::pe::build_test_dll(&["MiniDumpWriteDump"], EML_TEXT));
    big_loader(&fx, "winmm.dll", &["timeGetTime"], SF_TEXT, 3 * loader_read::PIECE, None);
    assert_not_compared(&slow_check(&fx));
    // with time: ShroudForge's own loader is there too, so it is not EML's alone, as on the page
    assert_eq!(data_reason(&fx.quick()), Some("size"));
    assert_eq!(scan(&fx.input()).findings.iter().find(|f| f.id == "game-data-not-steam").unwrap().args["reason"], "size");
    std::fs::remove_file(fx.game.join("winmm.dll")).unwrap();
    assert_eq!(data_reason(&fx.quick()), Some("standaloneEml"));
}

/// Whether Kiln's own pass or another loader changed the files after Steam's check: that looks at every loader too.
#[test]
fn whether_another_loader_rewrites_the_data_files_is_asked_within_the_time() {
    let fx = Fx::new("slow-loop");
    let kfc = b"steam's own header file";
    fx.steam_lists(&[("enshrouded.kfc", kfc.len() as u64, Some(sha1_of(kfc))), ("enshrouded.kfc_resources", 64, None)]);
    fx.write("enshrouded.kfc", b"a modded header, longer than steam's one");
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    let now = crate::util::now_unix();
    verify_record(&fx, "waiting", now - 3600);
    for name in DATA_FILES {
        touch(&fx, name, now - 1210);
    }
    hosted_sf_pass(&fx, now - 1300, now - 1200);
    big_loader(&fx, "winmm.dll", &["timeGetTime"], SF_TEXT, 3 * loader_read::PIECE, None);
    assert_not_compared(&slow_check(&fx));
    assert_eq!(data_reason(&fx.quick()), Some("verifyLoop"));
}

/// The header kiln-eml recorded as its own output is digested before Play when it is small enough: in pieces, in time.
#[test]
fn a_header_is_digested_within_the_time() {
    let fx = Fx::new("slow-header");
    let header = vec![7u8; 3 * loader_read::PIECE as usize];
    fx.steam_lists(&[("enshrouded.kfc", 23, Some(sha1_of(b"steam's own header file"))), ("enshrouded.kfc_resources", 64, None)]);
    fx.write("enshrouded.kfc", &header);
    fx.write("enshrouded.kfc_resources", &[0u8; 64]);
    let digest = |b: &[u8]| serde_json::json!({"size": b.len(), "sha256": crate::hash::sha256_hex(b)});
    fx.write("kiln/eml/ownership/enshrouded.json", serde_json::json!({
        "format": 1, "stem": "enshrouded",
        "files": {"enshrouded.kfc": digest(&header), "enshrouded.kfc_resources": digest(&[0u8; 64])},
        "backups": {"enshrouded.kfc.bak": digest(b"steam's own header file")},
    }).to_string().as_bytes());
    let now = crate::util::now_unix();
    verify_record(&fx, "waiting", now - 3600);
    for name in DATA_FILES.into_iter().chain(["kiln/eml/ownership/enshrouded.json"]) {
        touch(&fx, name, now - 1200);
    }
    assert_not_compared(&slow_check(&fx));
    assert_eq!(data_reason(&fx.quick()), Some("size"), "kiln-eml's own pass is no other loader's");
}

/// With kiln.json on Kiln's interpreter, who hosts the ShroudForge drop-ins depends on every file under a loader's name,
/// `steam_api64.dll` too, which the check itself does not look at.
#[cfg(feature = "sfi-scan")]
#[test]
fn who_hosts_the_shroudforge_dropins_is_asked_within_the_time() {
    let fx = Fx::new("slow-gate");
    fx.write(crate::paths::game::PROFILE, br#"{"format": 1, "id": "p", "generation": 1, "dropins": ["shroudforge"], "mods": {}}"#);
    fx.write("kiln/kiln.json", br#"{"preview": ["kiln-sfi.interpreter"], "shroudforge": {"backend": "kiln"}}"#);
    fx.write("winmm.dll", &crate::pe::build_test_dll(&["timeGetTime"], SF_TEXT));
    big_loader(&fx, "steam_api64.dll", &["SteamAPI_Init", "SteamAPI_RunCallbacks"], b"valve", 3 * loader_read::PIECE, None);
    let q = slow_check(&fx);
    assert!(q.findings.is_empty(), "{}", log_line(&q));
    assert!(q.timed_out && q.skipped.iter().any(|s| s == "loaders: winmm.dll: out of time"), "{:?}", q.skipped);
    assert!(!fx.quick().timed_out);
}

/// KR-2QZ6 (closed-game gap): the player's standalone `shroudforge.exe` installed ShroudForge 1.8.5 while the game
/// was closed (`dbghelp.dll` with 1.8.5's combined exports, plus `shroudforge/*` and `mods/README.md`). Before Play,
/// Doctor's quick check finds `outside-loader-shroudforge`, names `dbghelp.dll`, and Doctor's `set-aside-loader`
/// puts `dbghelp.dll` away (undoable) while leaving `shroudforge/` intact. If 1.8.5's upgrade also removed Kiln's
/// `dinput8.dll`, `kiln-files` is caught alongside it.
#[test]
fn quick_check_and_doctor_catch_shroudforge_185_installed_while_game_is_closed() {
    let fx = Fx::new("sf-185-closed-game");
    fx.kiln_installed(
        &["dinput8.dll", "kiln/kiln-core.dll", "kiln/plugins/kiln-shroudforge.dll", "kiln/plugins/shroudforge/shroudforge-runtime.dll"],
        &[],
    );
    fx.write(
        crate::paths::game::PROFILE,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {"shroudforge": [{"id": "sf-mod", "path": "lib/sf-mod", "enabled": true}]}}"#,
    );
    // Standalone ShroudForge 1.8.5 release layout (`package_release.ps1`): combined `dbghelp.dll` (no winmm.dll) + shroudforge/*
    big_loader(
        &fx,
        "dbghelp.dll",
        &["MiniDumpWriteDump", "ShroudforgeStop", "KfcRuntimeInitialize", "ShroudforgeSetDinput8Provider"],
        b"",
        SF_LEN,
        None,
    );
    fx.write("shroudforge/version.json", br#"{"version":"1.8.5","build":"49872768295","managedPaths":["dbghelp.dll","shroudforge/shroudforge.exe","shroudforge/shroudforge-updater.exe","shroudforge/version.json","mods/README.md"]}"#);
    fx.write("shroudforge/shroudforge.exe", b"MZ");
    fx.write("shroudforge/shroudforge-updater.exe", b"MZ");
    fx.write("shroudforge/config/modloader-config.json", br#"{"schemaVersion":1,"general":{"locale":"en-GB"}}"#);
    fx.write("mods/README.md", b"ShroudForge mods");

    // Pre-Play quick check finds `outside-loader-shroudforge` naming `dbghelp.dll`
    let q = fx.quick();
    assert!(!q.timed_out, "{} ms", q.ms);
    let qf = q.findings.iter().find(|f| f.id == "outside-loader-shroudforge").expect("quick check finds 1.8.5 dbghelp.dll");
    assert_eq!((qf.level, qf.args["files"].as_str()), (Level::Problem, "dbghelp.dll"));
    assert_eq!(qf.fix.as_ref().and_then(|x| x.action.as_deref()), Some("set-aside-loader"));
    assert!(qf.fingerprint.is_some());

    // Doctor's scan offers `set-aside-loader` and executes it cleanly, leaving `shroudforge/` untouched
    let page = scan(&fx.input());
    let pf = page.findings.iter().find(|f| f.id == "outside-loader-shroudforge").expect("Doctor page finds 1.8.5 dbghelp.dll");
    let fix = pf.fix.as_ref().unwrap();
    assert_eq!((fix.action.as_deref(), fix.undo), (Some("set-aside-loader"), true));
    assert_eq!(fix.changes.len(), 1);
    assert_eq!((fix.changes[0].op, fix.changes[0].path.as_str()), (ChangeOp::Move, "dbghelp.dll"));

    let rec = repair(&fx.input(), &pf.id, &fix.token, By::Launcher, &|u| panic!("opened {u}")).unwrap();
    assert!(!fx.game.join("dbghelp.dll").exists(), "dbghelp.dll was set aside");
    assert!(fx.game.join("shroudforge/version.json").is_file(), "shroudforge/ stays intact");
    assert!(!ids(&fx.quick()).contains(&"outside-loader-shroudforge"));
    assert!(!scan(&fx.input()).findings.iter().any(|f| f.id == "outside-loader-shroudforge"));

    // Undo puts dbghelp.dll back and both checks catch it again
    let undone = undo(&fx.install, &rec.id, By::Launcher).unwrap();
    assert_eq!(undone.state, RecordState::Undone);
    assert!(fx.game.join("dbghelp.dll").is_file());
    assert!(ids(&fx.quick()).contains(&"outside-loader-shroudforge"));

    // If 1.8.5's upgrade also moved Kiln's `dinput8.dll` away, both findings show before Play and on Doctor
    std::fs::remove_file(fx.game.join("dinput8.dll")).unwrap();
    let both = fx.quick();
    assert!(ids(&both).contains(&"outside-loader-shroudforge") && ids(&both).contains(&"kiln-files"), "{:?}", ids(&both));
    let both_page: Vec<String> = scan(&fx.input()).findings.into_iter().map(|f| f.id).collect();
    assert!(both_page.iter().any(|id| id == "outside-loader-shroudforge") && both_page.iter().any(|id| id == "kiln-files"), "{both_page:?}");
}

/// KR-2QZ6 review (gap 1): when ShroudForge's Updater moved Kiln's `dinput8.dll` to its recycle bin — either through
/// `migration.legacy-shroudforge-dlls` ("Removed legacy ShroudForge DLLs") or while removing obsolete managed paths
/// during a system upgrade ("System update") — both the check before Play and Doctor name ShroudForge's Updater instead
/// of blaming antivirus.
#[test]
fn quick_check_and_doctor_blame_shroudforge_updater_when_dinput8_was_recycled() {
    let core_sha = crate::hash::sha256_hex(b"kiln file");
    let proxy_sha = crate::hash::sha256_hex(b"kiln proxy");
    for (tag, reason) in [("legacy", crate::install::SF_LEGACY_DLLS_REASON), ("sysupdate", crate::install::SF_SYSTEM_UPDATE_REASON)] {
        let fx = Fx::new(&format!("sf-recycled-{tag}"));
        fx.write("kiln/kiln-core.dll", b"kiln file");
        let receipt = serde_json::json!({
            "format": 1, "installId": "t", "installed": "2026-12-12T00:00:00Z",
            "runtime": {"version": "0.2.0-dev.33.0"}, "side": "client",
            "files": [
                {"path": "dinput8.dll", "sha256": proxy_sha},
                {"path": "kiln/kiln-core.dll", "sha256": core_sha},
            ],
        });
        fx.write(crate::paths::game::RECEIPT, serde_json::to_string(&receipt).unwrap().as_bytes());
        fx.write(
            "shroudforge/recycle-bin/entry-1/manifest.json",
            serde_json::json!({
                "reason": reason,
                "createdAt": 1797200000u64,
                "files": [{"path": "dinput8.dll", "sha256": proxy_sha}]
            })
            .to_string()
            .as_bytes(),
        );
        let q = fx.quick();
        let qf = q.findings.iter().find(|f| f.id == "kiln-files").expect("quick check finds missing dinput8.dll");
        assert!(qf.text.contains("ShroudForge's Updater moved dinput8.dll"), "{tag} quick: {}", qf.text);
        let page = scan(&fx.input());
        let pf = page.findings.iter().find(|f| f.id == "kiln-files").expect("Doctor finds missing dinput8.dll");
        assert!(pf.text.contains("ShroudForge's Updater moved dinput8.dll"), "{tag} doctor: {}", pf.text);
    }
}

/// KR-2QZ6 review (gap 2): when a pre-1.8.5 standalone ShroudForge install has both `dbghelp.dll` and `winmm.dll` next
/// to the game, the check before Play names both files (matching Doctor's full scan).
#[test]
fn quick_check_names_both_dbghelp_and_winmm_from_pre_185_shroudforge() {
    let fx = Fx::new("sf-both-dlls");
    fx.kiln_installed(
        &["dinput8.dll", "kiln/kiln-core.dll", "kiln/plugins/kiln-shroudforge.dll", "kiln/plugins/shroudforge/shroudforge-runtime.dll"],
        &[],
    );
    fx.write(
        crate::paths::game::PROFILE,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": false, "mods": {"shroudforge": [{"id": "sf-mod", "path": "lib/sf-mod", "enabled": true}]}}"#,
    );
    big_loader(&fx, "dbghelp.dll", &["MiniDumpWriteDump", "ShroudforgeStop"], b"", SF_LEN, None);
    big_loader(&fx, "winmm.dll", &["timeGetTime"], SF_TEXT, SF_LEN, None);
    let q = fx.quick();
    let qf = q.findings.iter().find(|f| f.id == "outside-loader-shroudforge").expect("quick check finds SF loaders");
    assert_eq!(qf.args["files"], "dbghelp.dll, winmm.dll", "{:?}", qf.args);
}

/// KR-2QZ6 review (gap 3): with `shroudforge.backend: "kiln"` (Kiln's interpreter `kiln-sfi.dll`, without
/// `kiln-shroudforge.dll`) and ShroudForge drop-ins only, standalone ShroudForge's `dbghelp.dll` blocks the interpreter
/// and must be caught both before Play and on the Doctor page when an enabled drop-in is in `<game>/mods`.
#[cfg(feature = "sfi-scan")]
#[test]
fn quick_check_and_doctor_catch_dbghelp_for_interpreter_backend_with_dropins_only() {
    let fx = Fx::new("sf-interp-dropins");
    fx.kiln_installed(&["dinput8.dll", "kiln/kiln-core.dll", "kiln/plugins/kiln-sfi.dll"], &[]);
    fx.write(
        crate::paths::game::PROFILE,
        br#"{"format": 1, "id": "p", "generation": 1, "dropins": ["shroudforge"], "mods": {}}"#,
    );
    fx.write("kiln/kiln.json", br#"{"preview": ["kiln-sfi.interpreter"], "shroudforge": {"backend": "kiln"}}"#);
    fx.write("mods/alpha/mod.json", br#"{"id":"alpha","name":"Alpha","version":"1.0.0"}"#);
    fx.write("mods/alpha/extended.mod.json", br#"{"schemaVersion":1,"enabled":true}"#);
    big_loader(
        &fx,
        "dbghelp.dll",
        &["MiniDumpWriteDump", "ShroudforgeStop", "KfcRuntimeInitialize"],
        b"",
        SF_LEN,
        None,
    );
    let q = fx.quick();
    let qf = q.findings.iter().find(|f| f.id == "outside-loader-shroudforge").expect("quick check catches dbghelp.dll");
    assert_eq!(qf.args["files"], "dbghelp.dll");
    let page = scan(&fx.input());
    assert!(page.findings.iter().any(|f| f.id == "outside-loader-shroudforge"), "Doctor catches dbghelp.dll");

    // Disabled drop-in only: nothing for the interpreter to run, so dbghelp.dll is not flagged.
    fx.write("mods/alpha/extended.mod.json", br#"{"schemaVersion":1,"enabled":false}"#);
    assert!(!ids(&fx.quick()).contains(&"outside-loader-shroudforge"));
    assert!(!scan(&fx.input()).findings.iter().any(|f| f.id == "outside-loader-shroudforge"));
}
