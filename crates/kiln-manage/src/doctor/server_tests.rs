//! The Doctor's server check and SteamCMD repair on temp-dir fixtures: a synthetic server folder with SteamCMD's record
//! and a fake SteamCMD (no real server, SteamCMD or Steam is touched).

use super::*;
use crate::doctor::{By, depot};
use crate::task::NoProgress;
use std::time::Duration;

// the ids depot::build_manifest writes into its manifests (a real server's depot is 2278521)
const DEPOT: &str = "1203621";
const MANIFEST: &str = "5550001112223334445";

struct Fx {
    root: PathBuf,
    dir: PathBuf,
    dirs: DataDirs,
}

impl Drop for Fx {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

/// Steam's record of the fixture server: name, size.
const LISTED: &[(&str, u64)] = &[
    ("enshrouded_server.exe", 12),
    ("enshrouded_server.kfc", 20),
    ("enshrouded_server.kfc_resources", 40),
    ("Redist/steam_api64.dll", 8),
    ("Redist", 0),
];

impl Fx {
    fn new(name: &str, state_flags: u32) -> Fx {
        let root = std::env::temp_dir().join(format!("kiln-doctor-server-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let dir = root.join("servers/one");
        std::fs::create_dir_all(dir.join("steamapps/depotcache")).unwrap();
        std::fs::write(
            dir.join(format!("steamapps/appmanifest_{APP}.acf")),
            format!(
                "\"AppState\"\n{{\n\t\"appid\"\t\t\"{APP}\"\n\t\"StateFlags\"\t\t\"{state_flags}\"\n\t\"buildid\"\t\t\"900\"\n\
                 \t\"InstalledDepots\"\n\t{{\n\t\t\"{DEPOT}\"\n\t\t{{\n\t\t\t\"manifest\"\t\t\"{MANIFEST}\"\n\t\t}}\n\t}}\n}}\n"
            ),
        )
        .unwrap();
        let list: Vec<(&str, u64, Option<[u8; 20]>)> = LISTED.iter().map(|(n, s)| (*n, *s, None)).collect();
        std::fs::write(dir.join(format!("steamapps/depotcache/{DEPOT}_{MANIFEST}.manifest")), depot::build_manifest(&list, false)).unwrap();
        let fx = Fx { dirs: DataDirs::at(root.join("launcher")), root, dir };
        fx.put_steams_files();
        fx
    }

    /// Writes every listed file at Steam's size (what SteamCMD's validate leaves).
    fn put_steams_files(&self) {
        for (name, size) in LISTED {
            let p = self.dir.join(name);
            if *size == 0 {
                std::fs::create_dir_all(&p).unwrap();
            } else {
                std::fs::create_dir_all(p.parent().unwrap()).unwrap();
                std::fs::write(&p, vec![7u8; *size as usize]).unwrap();
            }
        }
    }

    fn check(&self, running: bool) -> ServerCheck {
        check(&self.dirs, "one", "One", &self.dir, running, &[])
    }

    fn write(&self, rel: &str, len: usize) {
        let p = self.dir.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, vec![1u8; len]).unwrap();
    }

    /// Kiln installed in the server: its proxy next to the program and a file in `kiln/`.
    fn kiln_installed(&self) {
        std::fs::write(self.dir.join("dinput8.dll"), b"kiln proxy").unwrap();
        std::fs::create_dir_all(self.dir.join("kiln")).unwrap();
        std::fs::write(self.dir.join("kiln/kiln-core.dll"), b"kiln core").unwrap();
        std::fs::write(self.dir.join("kiln/.install.json"),
            r#"{"format":1,"installId":"t","installed":"x","runtime":{"version":"0.2.0-dev.33.0"},"side":"server","files":[{"path":"dinput8.dll","sha256":"00"},{"path":"kiln/kiln-core.dll","sha256":"00"}]}"#).unwrap();
    }
}

fn repair_with(fx: &Fx, token: &str, running: bool, validate: &mut Validate<'_>) -> Result<ServerRepair> {
    repair(&fx.dirs, "one", "One", &fx.dir, token, By::Launcher, &[], &|| running, validate, &mut NoProgress)
}

#[test]
fn server_files_compare_with_steamcmds_record_by_size() {
    let fx = Fx::new("compare", 4);
    let c = fx.check(false);
    assert_eq!((c.state, c.count), (ServerFiles::Ok, 0), "{:?}", c.reason);
    // another size and a missing file, found whatever the case of the folder on disk
    fx.write("enshrouded_server.exe", 3);
    std::fs::remove_file(fx.dir.join("Redist/steam_api64.dll")).unwrap();
    let c = fx.check(false);
    assert_eq!((c.state, c.count), (ServerFiles::Differs, 2));
    assert_eq!(c.files.iter().map(|f| (f.path.as_str(), f.size, f.steam_size)).collect::<Vec<_>>(),
        [("enshrouded_server.exe", Some(3), 12), ("redist/steam_api64.dll", None, 8)]);
    assert_eq!(c.reason.as_deref(), Some("1 of the server's files is missing and 1 has other sizes than Steam's"));
    fx.put_steams_files();
    assert_eq!(fx.check(false).state, ServerFiles::Ok, "Redist/ found though Steam lists it in lower case");
    // the data files may carry mods while their clean copy is Steam's (EML on the server)
    fx.write("enshrouded_server.kfc", 33);
    assert_eq!(fx.check(false).state, ServerFiles::Differs);
    fx.write("enshrouded_server.kfc.bak", 20);
    fx.write("enshrouded_server.kfc_resources.bak", 40);
    let c = fx.check(false);
    assert_eq!((c.state, c.data_mods), (ServerFiles::Ok, true));
    // the token follows what differs
    let a = fx.check(false).token;
    fx.write("enshrouded_server.exe", 5);
    assert_ne!(fx.check(false).token, a);
}

#[test]
fn server_files_without_a_record_still_tell_a_missing_exe_or_an_unfinished_run() {
    let fx = Fx::new("unknown", 4);
    std::fs::remove_dir_all(fx.dir.join("steamapps/depotcache")).unwrap();
    let c = fx.check(false);
    assert_eq!(c.state, ServerFiles::Unknown);
    assert!(c.reason.as_deref().unwrap().starts_with("Kiln can't compare the files"), "{:?}", c.reason);
    std::fs::remove_file(fx.dir.join(EXE)).unwrap();
    assert_eq!(fx.check(false).state, ServerFiles::Differs);
    let fx = Fx::new("unfinished", 6);
    let c = fx.check(false);
    assert_eq!(c.state, ServerFiles::Differs, "SteamCMD's run did not finish");
    assert!(c.reason.unwrap().contains("StateFlags 6"));
}

#[test]
fn server_repair_is_refused_while_the_server_runs_or_after_a_change() {
    let fx = Fx::new("refused", 4);
    fx.write("enshrouded_server.exe", 3);
    let c = fx.check(true);
    assert!(c.running);
    let mut ran = 0;
    let mut never = |_: &Path, _: &mut dyn Progress| -> Result<Option<String>> {
        ran += 1;
        Ok(None)
    };
    assert_eq!(repair_with(&fx, &c.token, true, &mut never).unwrap_err().code, ErrorCode::Conflict);
    // a change since the preview
    fx.write("enshrouded_server.exe", 4);
    assert_eq!(repair_with(&fx, &c.token, false, &mut never).unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(ran, 0, "SteamCMD never ran");
    assert!(history(&fx.dirs, "one").is_empty());
}

#[test]
fn server_repair_runs_steamcmd_checks_again_and_records_it_outside_the_server_folder() {
    let fx = Fx::new("repair", 4);
    // Kiln is installed in the server: its proxy next to the program is copied first, its kiln/ folder is not Steam's
    fx.kiln_installed();
    std::fs::remove_file(fx.dir.join("enshrouded_server.kfc")).unwrap();
    let c = fx.check(false);
    assert_eq!(c.state, ServerFiles::Differs);
    assert_eq!(c.kept, ["dinput8.dll"]);
    let mut steamcmd = |dir: &Path, p: &mut dyn Progress| -> Result<Option<String>> {
        p.report(Some(0.5), "Update state (0x61) downloading, progress: 50.00");
        std::fs::write(dir.join("enshrouded_server.kfc"), vec![7u8; 20]).unwrap();
        Ok(Some("901".into()))
    };
    let r = repair_with(&fx, &c.token, false, &mut steamcmd).unwrap();
    assert_eq!(r.record.state, RecordState::Done);
    assert_eq!(r.after.state, ServerFiles::Ok);
    assert_eq!(r.build.as_deref(), Some("901"));
    assert!(!r.kiln_files_missing);
    assert_eq!(r.record.action, "steamcmd-validate");
    // the copy, checked: in the launcher's data folder, the same bytes
    assert_eq!(r.record.files.len(), 1);
    assert!(!r.record.can_undo(), "SteamCMD downloads cannot be undone");
    let kept = &r.record.files[0];
    assert_eq!((kept.from.as_str(), kept.size), ("dinput8.dll", 10));
    assert_eq!(kept.backup, format!("doctor/servers/one/{}/files/dinput8.dll", r.record.id));
    assert_eq!(std::fs::read(fx.dirs.root.join(&kept.backup)).unwrap(), b"kiln proxy");
    assert_eq!(kept.sha256, crate::hash::sha256_hex(b"kiln proxy"));
    let h = history(&fx.dirs, "one");
    assert_eq!(h[0], r.record);
    assert_eq!(fx.check(false).last.as_ref(), Some(&r.record));
    assert!(!fx.dir.join("kiln/doctor").exists(), "nothing of the Doctor's is written into the server folder");
    // a run that replaced and took Kiln's files: said, never reinstalled here
    fx.write("enshrouded_server.exe", 3);
    let c = fx.check(false);
    let mut takes_kiln = |dir: &Path, _: &mut dyn Progress| -> Result<Option<String>> {
        std::fs::write(dir.join(EXE), vec![7u8; 12]).unwrap();
        std::fs::write(dir.join("dinput8.dll"), b"steam's own dll").unwrap();
        std::fs::remove_file(dir.join("kiln/kiln-core.dll")).unwrap();
        Ok(None)
    };
    let r = repair_with(&fx, &c.token, false, &mut takes_kiln).unwrap();
    assert!(r.kiln_files_missing);
    assert_eq!(r.kiln_files, ["kiln/kiln-core.dll", "dinput8.dll"]);
    assert!(r.record.summary.contains("install Kiln again"), "{}", r.record.summary);
    assert_eq!(std::fs::read(fx.dirs.root.join(&r.record.files[0].backup)).unwrap(), b"kiln proxy", "the copy from before");
}

#[test]
fn server_repair_holds_the_locks_and_checks_the_server_is_stopped_under_them() {
    let fx = Fx::new("locks", 4);
    fx.kiln_installed();
    fx.write("enshrouded_server.exe", 3);
    let c = fx.check(false);
    let ran = std::cell::Cell::new(0);
    let mut count = |_: &Path, _: &mut dyn Progress| -> Result<Option<String>> {
        ran.set(ran.get() + 1);
        Ok(None)
    };
    // a start with Kiln (or Kiln's installer) holds the folder's lock: the repair waits, then says busy
    {
        let _held = crate::state::lock_game(&fx.dir, Duration::from_secs(1), &|| false).unwrap().unwrap();
        assert_eq!(repair_with(&fx, &c.token, false, &mut count).unwrap_err().code, ErrorCode::Busy);
    }
    // another Doctor repair of the same server
    {
        let _held = crate::state::lock_file(&lock_path(&fx.dirs, "one"), Duration::from_secs(1), &|| false, "x").unwrap();
        assert_eq!(repair_with(&fx, &c.token, false, &mut count).unwrap_err().code, ErrorCode::Busy);
    }
    assert!(history(&fx.dirs, "one").is_empty());
    // the server started after the preview, before SteamCMD: refused and recorded, SteamCMD never ran
    let calls = std::cell::Cell::new(0);
    let starts_late = || {
        calls.set(calls.get() + 1);
        calls.get() > 1
    };
    let e = repair(&fx.dirs, "one", "One", &fx.dir, &c.token, By::Launcher, &[], &starts_late, &mut count, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict);
    assert_eq!(ran.get(), 0, "SteamCMD never ran");
    let h = history(&fx.dirs, "one");
    assert_eq!(h[0].state, RecordState::Failed);
    assert!(h[0].files.is_empty());
    assert!(!fx.dirs.root.join("doctor/servers/one").join(&h[0].id).exists());
    assert!(h[0].summary.contains("SteamCMD did not run"), "{}", h[0].summary);
    // an unreadable history is not overwritten, and nothing runs
    std::fs::write(history_path(&fx.dirs, "one"), b"{ not json").unwrap();
    assert_eq!(repair_with(&fx, &c.token, false, &mut count).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(std::fs::read(history_path(&fx.dirs, "one")).unwrap(), b"{ not json");
    assert_eq!(ran.get(), 0);
}

#[test]
fn server_repair_is_done_only_on_a_positive_check_afterwards() {
    let fx = Fx::new("evidence", 4);
    fx.write("enshrouded_server.exe", 3);
    let c = fx.check(false);
    // SteamCMD said success, but its record is gone afterwards: Kiln could not compare, so the record waits
    let manifest = fx.dir.join(format!("steamapps/depotcache/{DEPOT}_{MANIFEST}.manifest"));
    let saved = std::fs::read(&manifest).unwrap();
    let mut loses_record = |dir: &Path, _: &mut dyn Progress| -> Result<Option<String>> {
        std::fs::write(dir.join(EXE), vec![7u8; 12]).unwrap();
        std::fs::remove_file(&manifest).unwrap();
        Ok(None)
    };
    let r = repair_with(&fx, &c.token, false, &mut loses_record).unwrap();
    assert_eq!((r.after.state, r.record.state), (ServerFiles::Unknown, RecordState::Waiting));
    assert_eq!(fx.check(false).last.unwrap().state, RecordState::Waiting);
    // a later check that matches Steam's record shows it done
    std::fs::write(&manifest, saved).unwrap();
    let later = fx.check(false);
    assert_eq!((later.state, later.last.unwrap().state), (ServerFiles::Ok, RecordState::Done));
    // nothing to repair: refused
    let mut nothing = |_: &Path, _: &mut dyn Progress| -> Result<Option<String>> { Ok(None) };
    assert_eq!(repair_with(&fx, &later.token, false, &mut nothing).unwrap_err().code, ErrorCode::Refused);
}

#[test]
fn server_repair_that_fails_is_recorded_as_failed() {
    let fx = Fx::new("fails", 4);
    fx.write("enshrouded_server.exe", 3);
    let c = fx.check(false);
    let mut offline = |_: &Path, _: &mut dyn Progress| -> Result<Option<String>> { Err(Error::new(ErrorCode::Network, "steamcmd did not report success")) };
    assert_eq!(repair_with(&fx, &c.token, false, &mut offline).unwrap_err().code, ErrorCode::Network);
    let h = history(&fx.dirs, "one");
    assert_eq!((h[0].state, h[0].error.as_deref()), (RecordState::Failed, Some("steamcmd did not report success")));
    // SteamCMD said success, yet the files still differ: failed, with why
    let c = fx.check(false);
    let mut nothing = |_: &Path, _: &mut dyn Progress| -> Result<Option<String>> { Ok(None) };
    let r = repair_with(&fx, &c.token, false, &mut nothing).unwrap();
    assert_eq!(r.record.state, RecordState::Failed);
    assert_eq!(r.after.state, ServerFiles::Differs);
}

#[test]
fn only_local_steamcmd_servers_are_eligible() {
    let base: ServerInstance = serde_json::from_value(serde_json::json!({
        "id": "s", "name": "S", "kind": "local", "dir": "/srv/one", "port": 15636, "queryPort": 15637, "policy": "manual",
        "source": "launcher", "runner": "kilnctl", "stopTimeoutS": 30
    }))
    .unwrap();
    assert!(eligible(&base));
    for (runner, ok) in [(ServerRunner::Windows, true), (ServerRunner::Steam, false), (ServerRunner::Remote, false), (ServerRunner::Rented, false)] {
        assert_eq!(eligible(&ServerInstance { runner, ..base.clone() }), ok, "{runner:?}");
    }
    assert!(!eligible(&ServerInstance { dir: None, ..base }));
    // SteamCMD's own folder is read for its depot manifests, before the Steam roots
    let (program, folder) = if cfg!(windows) { (r"C:\steamcmd\steamcmd.exe", r"C:\steamcmd") } else { ("/opt/steamcmd/steamcmd.sh", "/opt/steamcmd") };
    let roots = steamcmd_roots(Path::new(program), &[SteamRoot { path: "/home/x/.steam".into(), flavor: crate::steam::SteamFlavor::Native }]);
    assert_eq!(roots.iter().map(|r| r.path.clone()).collect::<Vec<_>>(), [PathBuf::from(folder), PathBuf::from("/home/x/.steam")]);
    assert!(steamcmd_roots(Path::new("steamcmd"), &[]).iter().all(|r| r.path.is_absolute()));
}

#[test]
fn repair_excludes_launcher_start_even_under_a_different_id_without_kiln() {
    let fx = Fx::new("no-kiln", 4);
    fx.write(EXE, 5);
    let inst: ServerInstance = serde_json::from_value(serde_json::json!({
        "id": "alias", "name": "Alias", "kind": "local", "dir": fx.dir, "port": 15636, "queryPort": 15637,
        "policy": "manual", "source": "launcher", "runner": "windows", "stopTimeoutS": 30
    })).unwrap();
    let mut validate = |_: &Path, _: &mut dyn Progress| {
        let err = crate::server::run::start_via(Some(&fx.dirs), &inst, &mut NoProgress,
            &mut |_, _, _, _| Err(Error::invalid("the spawn must not run"))).unwrap_err();
        assert_eq!(err.code, ErrorCode::Busy);
        fx.put_steams_files();
        Ok(None)
    };
    let result = repair_with(&fx, &fx.check(false).token, false, &mut validate).unwrap();
    assert_eq!(result.record.state, RecordState::Done);
    assert!(!fx.dir.join("kiln").exists());
}

#[test]
fn a_backup_never_masks_missing_live_data_or_a_partial_depot_list() {
    let fx = Fx::new("partial", 4);
    fx.write(BACKUP_FILES[0], 20);
    fx.write(BACKUP_FILES[1], 40);
    std::fs::remove_file(fx.dir.join(DATA_FILES[0])).unwrap();
    assert_eq!(fx.check(false).state, ServerFiles::Differs);
    fx.put_steams_files();
    let acf = fx.dir.join(format!("steamapps/appmanifest_{APP}.acf"));
    let original = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(&acf, original.replace(&format!("\"{DEPOT}\""), &format!("\"123\" {{ \"manifest\" \"456\" }} \"{DEPOT}\""))).unwrap();
    assert_eq!(fx.check(false).state, ServerFiles::Unknown);
    std::fs::write(&acf, original.replace("\"StateFlags\"", "\"other\"")).unwrap();
    assert_eq!(fx.check(false).state, ServerFiles::Unknown);
}

#[test]
fn receipt_and_same_size_kiln_changes_require_a_new_preview() {
    let fx = Fx::new("bind", 4);
    fx.kiln_installed();
    fx.write(EXE, 3);
    let plan = fx.check(false);
    fx.write("dinput8.dll", 10);
    assert_ne!(plan.token, fx.check(false).token);
    std::fs::write(fx.dir.join("kiln/.install.json"), b"{").unwrap();
    let now = fx.check(false);
    assert!(repair_with(&fx, &now.token, false, &mut |_, _| panic!("invalid receipt")).is_err());
}

#[test]
fn post_validation_needs_live_sizes_even_with_backups_and_a_success_message() {
    let fx = Fx::new("live-match", 4);
    fx.write(EXE, 3);
    fx.write(BACKUP_FILES[0], 20);
    fx.write(BACKUP_FILES[1], 40);
    fx.write(DATA_FILES[0], 33);
    let before = fx.check(false);
    assert!(before.data_mods);
    let r = repair_with(&fx, &before.token, false, &mut |_, _| {
        fx.write(EXE, 12);
        Ok(None)
    }).unwrap();
    assert_eq!(r.record.state, RecordState::Failed);
    assert_eq!(r.after.last.as_ref(), Some(&r.record));
    assert_eq!(r.after.files[0].path, DATA_FILES[0]);
}

#[test]
fn update_errors_and_external_starts_are_not_a_positive_match() {
    let fx = Fx::new("busy-after", 4);
    let acf = fx.dir.join(format!("steamapps/appmanifest_{APP}.acf"));
    let text = std::fs::read_to_string(&acf).unwrap();
    std::fs::write(&acf, text.replace("\"StateFlags\"", "\"UpdateResult\" \"5\" \"StateFlags\"")).unwrap();
    assert_eq!(fx.check(false).state, ServerFiles::Differs);
    std::fs::write(&acf, text).unwrap();
    fx.write(EXE, 3);
    let active = std::cell::Cell::new(false);
    let result = repair(&fx.dirs, "one", "One", &fx.dir, &fx.check(false).token, By::Launcher, &[], &|| active.get(),
        &mut |_, _| { fx.put_steams_files(); active.set(true); Ok(None) }, &mut NoProgress).unwrap();
    assert_eq!(result.record.state, RecordState::Waiting);
    assert_eq!(fx.check(true).last.unwrap().state, RecordState::Waiting);
    assert_eq!(fx.check(false).last.unwrap().state, RecordState::Done);
}

#[test]
fn backup_rejects_untrusted_receipt_names_and_oversize_receipts() {
    let fx = Fx::new("unsafe-receipt", 4);
    fx.kiln_installed();
    let path = fx.dir.join(crate::paths::game::RECEIPT);
    let receipt = std::fs::read_to_string(&path).unwrap();
    for bad in ["NUL.dll", "../x.dll", "x.dll:stream"] {
        std::fs::write(&path, receipt.replace("dinput8.dll", bad)).unwrap();
        assert!(fx.check(false).token.is_empty());
    }
    std::fs::write(&path, format!("{receipt}{}", " ".repeat(2 << 20))).unwrap();
    assert!(fx.check(false).token.is_empty());
}
