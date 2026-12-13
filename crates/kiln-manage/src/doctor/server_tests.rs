//! The Doctor's server check and SteamCMD repair on temp-dir fixtures: a synthetic server folder with SteamCMD's record
//! and a fake SteamCMD (no real server, SteamCMD or Steam is touched).

use super::*;
use crate::doctor::{By, depot};
use crate::task::NoProgress;

const DEPOT: &str = "2278521";
const MANIFEST: &str = "8880001112223334445";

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
    ("enshrouded.kfc", 20),
    ("enshrouded.kfc_resources", 40),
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
    fx.write("enshrouded.kfc", 33);
    assert_eq!(fx.check(false).state, ServerFiles::Differs);
    fx.write("enshrouded.kfc.bak", 20);
    fx.write("enshrouded.kfc_resources.bak", 40);
    assert_eq!(fx.check(false).state, ServerFiles::Ok);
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
    // Kiln is installed in the server; SteamCMD leaves its files alone
    std::fs::write(fx.dir.join("dinput8.dll"), b"kiln").unwrap();
    std::fs::create_dir_all(fx.dir.join("kiln")).unwrap();
    std::fs::write(fx.dir.join("kiln/.install.json"),
        r#"{"format":1,"installId":"t","installed":"x","runtime":{"version":"0.2.0-dev.33.0"},"side":"server","files":[{"path":"dinput8.dll","sha256":"00"}]}"#).unwrap();
    std::fs::remove_file(fx.dir.join("enshrouded.kfc")).unwrap();
    let c = fx.check(false);
    assert_eq!(c.state, ServerFiles::Differs);
    let mut steamcmd = |dir: &Path, p: &mut dyn Progress| -> Result<Option<String>> {
        p.report(Some(0.5), "Update state (0x61) downloading, progress: 50.00");
        std::fs::write(dir.join("enshrouded.kfc"), vec![7u8; 20]).unwrap();
        Ok(Some("901".into()))
    };
    let r = repair_with(&fx, &c.token, false, &mut steamcmd).unwrap();
    assert_eq!(r.record.state, RecordState::Done);
    assert_eq!(r.after.state, ServerFiles::Ok);
    assert_eq!(r.build.as_deref(), Some("901"));
    assert!(!r.kiln_files_missing);
    assert_eq!(r.record.action, "steamcmd-validate");
    let h = history(&fx.dirs, "one");
    assert_eq!(h[0], r.record);
    assert_eq!(fx.check(false).last.as_ref(), Some(&r.record));
    assert!(!fx.dir.join("kiln/doctor").exists(), "nothing of the Doctor's is written into the server folder");
    // a run that took Kiln's file: said, never reinstalled here
    fx.write("enshrouded_server.exe", 3);
    let c = fx.check(false);
    let mut takes_kiln = |dir: &Path, _: &mut dyn Progress| -> Result<Option<String>> {
        std::fs::write(dir.join(EXE), vec![7u8; 12]).unwrap();
        std::fs::remove_file(dir.join("dinput8.dll")).unwrap();
        Ok(None)
    };
    let r = repair_with(&fx, &c.token, false, &mut takes_kiln).unwrap();
    assert!(r.kiln_files_missing);
    assert!(r.record.summary.contains("install Kiln again"), "{}", r.record.summary);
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
    let roots = steamcmd_roots(Path::new("/opt/steamcmd/steamcmd.sh"), &[SteamRoot { path: "/home/x/.steam".into(), flavor: crate::steam::SteamFlavor::Native }]);
    assert_eq!(roots.iter().map(|r| r.path.clone()).collect::<Vec<_>>(), [PathBuf::from("/opt/steamcmd"), PathBuf::from("/home/x/.steam")]);
    assert_eq!(steamcmd_roots(Path::new("steamcmd"), &[]).len(), 0, "steamcmd on PATH: no folder of its own");
}
