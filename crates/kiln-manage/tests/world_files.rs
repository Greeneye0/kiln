// SPDX-License-Identifier: MIT
//! Integration tests for per-world files (`kiln.build/transient/<world>.bin/.log` and
//! `spawn/<world>.json`) traveling in save backups, server mods-off & new-build backups,
//! save archives, save transfers, and isolated profile save sets.

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::saves::{self, BackupReason, SaveDir, WithoutMods};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

const WORLD_A: &str = "6f1c2a3b-0000-4000-8000-00000000000a";
const WORLD_A_BYTES: [u8; 16] = [
    0x3b, 0x2a, 0x1c, 0x6f, 0x00, 0x00, 0x00, 0x40, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0a,
];
const WORLD_B: &str = "7a2d3b4c-0000-4000-8000-00000000000b";
const WORLD_B_BYTES: [u8; 16] = [
    0x4c, 0x3b, 0x2d, 0x7a, 0x00, 0x00, 0x00, 0x40, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0b,
];

fn sv2c_world(guid_bytes: [u8; 16], payload: &[u8]) -> Vec<u8> {
    let mut b = vec![0u8; 64 + payload.len()];
    b[..4].copy_from_slice(b"SV2C");
    b[12..28].copy_from_slice(&guid_bytes);
    b[28..32].copy_from_slice(&1u32.to_le_bytes());
    b[64..].copy_from_slice(payload);
    b
}

struct Fx {
    root: PathBuf,
    dirs: DataDirs,
    install: GameInstall,
    remote: PathBuf,
}

impl Fx {
    fn new(tag: &str) -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let root = std::env::temp_dir().join(format!(
            "kiln-wf-{tag}-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = std::fs::remove_dir_all(&root);
        let game = root.join("game");
        let remote = root.join("steam/userdata/12345/1203620/remote");
        std::fs::create_dir_all(game.join("kiln/data")).unwrap();
        std::fs::create_dir_all(&remote).unwrap();
        let install = GameInstall {
            id: format!("wf-{tag}"),
            kind: GameKind::Client,
            path: game,
            exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Copy,
            source: "manual".into(),
        };
        Self { dirs: DataDirs::at(root.join("data")), install, remote, root }
    }

    fn save_dirs(&self) -> Vec<SaveDir> {
        saves::with_kiln_world_dirs(&self.install, &self.raw_save_dirs())
    }

    fn raw_save_dirs(&self) -> Vec<SaveDir> {
        vec![SaveDir {
            label: "steam-12345".into(),
            path: self.remote.clone(),
            steam_id: Some("12345".into()),
            recursive: false,
        }]
    }

    fn transient(&self, name: &str) -> PathBuf {
        self.install.path.join("kiln/data/kiln.build/transient").join(name)
    }

    fn spawn(&self, name: &str) -> PathBuf {
        self.install.path.join("kiln/data/spawn").join(name)
    }

    fn put(&self, path: &Path, bytes: &[u8]) {
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(path, bytes).unwrap();
    }

    fn aside_files(&self, dir: &Path, name: &str) -> Vec<PathBuf> {
        let mut out: Vec<PathBuf> = std::fs::read_dir(dir)
            .into_iter()
            .flatten()
            .flatten()
            .map(|e| e.path())
            .filter(|p| {
                p.file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.starts_with(&format!("{name}.before-restore-")))
            })
            .collect();
        out.sort();
        out
    }
}

impl Drop for Fx {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

#[test]
fn backup_and_restore_carry_transient_and_spawn_world_files_and_keep_replaced_aside() {
    let fx = Fx::new("carry");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T0-snap");
    fx.put(&fx.transient(&format!("{WORLD_A}.log")), b"T0-log");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"entities":[{"serial":1}]}"#);
    // Temp/broken/unknown files must NOT be backed up.
    fx.put(&fx.transient(&format!("{WORLD_A}.bin.tmp")), b"tmp");
    fx.put(&fx.transient(&format!("{WORLD_A}.bin.bad")), b"bad");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json.broken")), b"broken");
    fx.put(&fx.spawn("unknown-world.json"), br#"{"entities":[]}"#);

    let b = saves::backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, None, None).unwrap();
    let manifest_path = saves::backup_root(&fx.dirs, &fx.install, None).join(&b.id).join(saves::BACKUP_JSON);
    let m: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&manifest_path).unwrap()).unwrap();
    let wf = m.get("worldFiles").and_then(|v| v.as_array()).expect("backup.json must carry worldFiles");
    assert_eq!(wf.len(), 3, "expected .bin, .log, .json only: {wf:?}");
    // Regular entries[] must NOT contain kiln-transient or kiln-spawn (so 33.x stays compatible).
    let entries = m["entries"].as_array().unwrap();
    assert!(!entries.iter().any(|e| matches!(e["dir"].as_str(), Some("kiln-transient" | "kiln-spawn"))));

    // Advance to T1
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T1"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T1-snap");
    fx.put(&fx.transient(&format!("{WORLD_A}.log")), b"T1-log");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"entities":[]}"#);

    let out = saves::restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id).unwrap();
    assert!(!out.world_files_omitted);
    assert_eq!(out.world_files_aside.len(), 3, "{:?}", out.world_files_aside);
    assert!(out.world_files_aside.iter().all(|p| p.contains(".before-restore-")));
    assert_eq!(std::fs::read(fx.remote.join("world0.ksd")).unwrap(), sv2c_world(WORLD_A_BYTES, b"T0"));
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"T0-snap");
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.log"))).unwrap(), b"T0-log");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"entities":[{"serial":1}]}"#);

    // T1 live files were moved aside to `<name>.before-restore-<stamp>`, never deleted!
    let tr_dir = fx.install.path.join("kiln/data/kiln.build/transient");
    let sp_dir = fx.install.path.join("kiln/data/spawn");
    let tr_asides = fx.aside_files(&tr_dir, &format!("{WORLD_A}.bin"));
    let sp_asides = fx.aside_files(&sp_dir, &format!("{WORLD_A}.json"));
    assert_eq!(tr_asides.len(), 1);
    assert_eq!(std::fs::read(&tr_asides[0]).unwrap(), b"T1-snap");
    assert_eq!(sp_asides.len(), 1);
    assert_eq!(std::fs::read(&sp_asides[0]).unwrap(), br#"{"entities":[]}"#);

    // A second restore in the same second must NOT overwrite the first set-aside file.
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T2-snap");
    saves::restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id).unwrap();
    let tr_asides_after = fx.aside_files(&tr_dir, &format!("{WORLD_A}.bin"));
    assert_eq!(tr_asides_after.len(), 2, "{tr_asides_after:?}");
    let contents: Vec<Vec<u8>> = tr_asides_after.iter().map(|p| std::fs::read(p).unwrap()).collect();
    assert!(contents.contains(&b"T1-snap".to_vec()));
    assert!(contents.contains(&b"T2-snap".to_vec()));
}

#[test]
fn empty_world_files_sets_aside_t1_files_while_missing_field_leaves_them_alone() {
    let fx = Fx::new("empty-vs-older");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&fx.remote.join("world1.ksd"), &sv2c_world(WORLD_B_BYTES, b"B0"));

    // Backup at T0 with NO transient or spawn files -> manifest MUST contain `"worldFiles": []`.
    let b = saves::backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, None, None).unwrap();
    let manifest_path = saves::backup_root(&fx.dirs, &fx.install, None).join(&b.id).join(saves::BACKUP_JSON);
    let mut m: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&manifest_path).unwrap()).unwrap();
    assert_eq!(m.get("worldFiles").and_then(|v| v.as_array()).map(Vec::len), Some(0));

    // Also create a second backup and strip `"worldFiles"` to simulate an older 33.x backup.
    let b_old = saves::backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, Some("older"), None).unwrap();
    let old_manifest_path = saves::backup_root(&fx.dirs, &fx.install, None).join(&b_old.id).join(saves::BACKUP_JSON);
    m = serde_json::from_str(&std::fs::read_to_string(&old_manifest_path).unwrap()).unwrap();
    m.as_object_mut().unwrap().remove("worldFiles");
    std::fs::write(&old_manifest_path, serde_json::to_vec_pretty(&m).unwrap()).unwrap();

    // Advance to T1: both worlds gain transient + spawn files.
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T1"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T1-A-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"a":1}"#);
    fx.put(&fx.transient(&format!("{WORLD_B}.bin")), b"T1-B-bin");

    // 1. Restoring the older backup (no `worldFiles` field) leaves live transient/spawn untouched and sets `world_files_omitted`.
    let old_out = saves::restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b_old.id).unwrap();
    assert!(old_out.world_files_omitted);
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"T1-A-bin");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"a":1}"#);
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_B}.bin"))).unwrap(), b"T1-B-bin");

    // 2. Restoring the 1.0 backup (`"worldFiles": []`) sets live transient/spawn aside (never deletes them).
    let new_out = saves::restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id).unwrap();
    assert!(!new_out.world_files_omitted);
    assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists());
    assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists());
    assert!(!fx.transient(&format!("{WORLD_B}.bin")).exists());
    let tr_dir = fx.install.path.join("kiln/data/kiln.build/transient");
    let sp_dir = fx.install.path.join("kiln/data/spawn");
    assert_eq!(fx.aside_files(&tr_dir, &format!("{WORLD_A}.bin")).len(), 1);
    assert_eq!(fx.aside_files(&sp_dir, &format!("{WORLD_A}.json")).len(), 1);
    assert_eq!(fx.aside_files(&tr_dir, &format!("{WORLD_B}.bin")).len(), 1);
}

#[test]
fn single_world_backup_only_sets_aside_that_worlds_files() {
    let fx = Fx::new("single-world");
    // Put world A ONLY in a core new-build / missing-content style backup with empty worldFiles.
    let nb = saves::new_build_dir(&fx.install.path);
    let id = "20261224T120000Z-single";
    let w0 = sv2c_world(WORLD_A_BYTES, b"A-T0");
    let bdir = nb.join(id);
    fx.put(&bdir.join("steam-12345/world0.ksd"), &w0);
    let manifest = serde_json::json!({
        "format": 1,
        "gameId": "client",
        "id": id,
        "created": "2026-12-24T12:00:00Z",
        "reason": "launch",
        "profileId": null,
        "fingerprint": null,
        "note": null,
        "files": 1,
        "bytes": w0.len(),
        "entries": [{
            "dir": "steam-12345",
            "rel": "world0.ksd",
            "source": "x",
            "size": w0.len(),
            "sha256": kiln_manage::hash::sha256_hex(&w0)
        }],
        "worldFiles": []
    });
    fx.put(&bdir.join(saves::BACKUP_JSON), manifest.to_string().as_bytes());

    // Live has both world A and world B with transient & spawn files.
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"A-T1"));
    fx.put(&fx.remote.join("world1.ksd"), &sv2c_world(WORLD_B_BYTES, b"B-T1"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"A-T1-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"a":1}"#);
    fx.put(&fx.transient(&format!("{WORLD_B}.bin")), b"B-T1-bin");
    fx.put(&fx.spawn(&format!("{WORLD_B}.json")), br#"{"b":1}"#);

    saves::restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), id).unwrap();
    // World A's files were set aside; World B's files stay untouched!
    assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists());
    assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists());
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_B}.bin"))).unwrap(), b"B-T1-bin");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_B}.json"))).unwrap(), br#"{"b":1}"#);
}

#[test]
fn server_mods_off_backup_tracks_and_restores_world_files() {
    let fx = Fx::new("server-mods-off");
    let srv = fx.root.join("server");
    let savegame = srv.join("savegame");
    let backups = fx.root.join("backups");
    fx.put(&savegame.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"S-T0"));
    fx.put(&srv.join(format!("kiln/data/kiln.build/transient/{WORLD_A}.bin")), b"S-T0-bin");
    fx.put(&srv.join(format!("kiln/data/spawn/{WORLD_A}.json")), br#"{"s":0}"#);

    let dirs = saves::server_backup_dirs(&srv, &savegame);
    let r1 = saves::backup_server_before_start(&backups, "srv1", &dirs, WithoutMods::SafeIdle).unwrap().unwrap();
    assert!(r1.made);
    // Unchanged world + worldFiles -> dedup skips new copy.
    let r2 = saves::backup_server_before_start(&backups, "srv1", &dirs, WithoutMods::SafeIdle).unwrap().unwrap();
    assert!(!r2.made);

    // Changing ONLY spawn/<world>.json must invalidate unchanged_since_last and trigger a new backup!
    fx.put(&srv.join(format!("kiln/data/spawn/{WORLD_A}.json")), br#"{"s":1}"#);
    let r3 = saves::backup_server_before_start(&backups, "srv1", &dirs, WithoutMods::SafeIdle).unwrap().unwrap();
    assert!(r3.made);

    // Advance live and restore r1.
    fx.put(&savegame.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"S-T1"));
    fx.put(&srv.join(format!("kiln/data/kiln.build/transient/{WORLD_A}.bin")), b"S-T1-bin");
    fx.put(&srv.join(format!("kiln/data/spawn/{WORLD_A}.json")), br#"{"s":2}"#);
    let out = saves::restore_server_outcome(&backups, "srv1", &dirs, &r1.backup.id, &|| Ok(())).unwrap();
    assert!(!out.world_files_omitted);
    assert_eq!(std::fs::read(savegame.join("world0.ksd")).unwrap(), sv2c_world(WORLD_A_BYTES, b"S-T0"));
    assert_eq!(std::fs::read(srv.join(format!("kiln/data/kiln.build/transient/{WORLD_A}.bin"))).unwrap(), b"S-T0-bin");
    assert_eq!(std::fs::read(srv.join(format!("kiln/data/spawn/{WORLD_A}.json"))).unwrap(), br#"{"s":0}"#);
}

#[test]
fn world_archive_carries_remaps_sets_aside_and_handles_older_archives() {
    let fx = Fx::new("archive");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"A-T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"A-T0-bin");
    fx.put(&fx.transient(&format!("{WORLD_A}.log")), b"A-T0-log");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"a":0}"#);

    let slot_path = fx.remote.join("world0.ksd").display().to_string();
    let res = saves::archive::archive_slot_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &slot_path, "World A T0", None, false, &|| Ok(false),
    ).unwrap();
    let m = saves::archive::verify_archive(&fx.dirs, &fx.install, &res.archive.id).unwrap();
    assert_eq!(m.world_files.as_ref().map(Vec::len), Some(3));

    // Mutate to T1, restore archive -> T0 restored, T1 set aside.
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"A-T1"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"A-T1-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"a":1}"#);
    let r = saves::archive::restore_archive_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &res.archive.id, Some("world0"), true, &|| Ok(false),
    ).unwrap();
    assert!(!r.world_files_omitted);
    assert_eq!(r.world_files_aside.len(), 3, "{:?}", r.world_files_aside);
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"A-T0-bin");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"a":0}"#);
    assert_eq!(fx.aside_files(&fx.install.path.join("kiln/data/spawn"), &format!("{WORLD_A}.json")).len(), 1);

    // Strip worldFiles from archive.json to simulate older 33.x archive -> leaves live worldFiles alone & notes omission.
    let arch_json = saves::archive::archives_root(&fx.dirs, &fx.install).join(&res.archive.id).join("archive.json");
    let mut v: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&arch_json).unwrap()).unwrap();
    v.as_object_mut().unwrap().remove("worldFiles");
    v.as_object_mut().unwrap().remove("worldFilesSha256");
    std::fs::write(&arch_json, serde_json::to_vec_pretty(&v).unwrap()).unwrap();
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"a":99}"#);
    let r_old = saves::archive::restore_archive_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &res.archive.id, Some("world0"), true, &|| Ok(false),
    ).unwrap();
    assert!(r_old.world_files_omitted);
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"a":99}"#);

    // Legacy 8-hex world archive remaps `<old8>.bin/.log/.json` -> `<new8>.bin/.log/.json` when restored to another slot!
    let legacy_src = "3ad85aea";
    let legacy_dst = "3bd85c7d";
    fx.put(&fx.remote.join(legacy_src), b"legacy-world-bytes");
    fx.put(&fx.transient(&format!("{legacy_src}.bin")), b"leg-bin");
    fx.put(&fx.spawn(&format!("{legacy_src}.json")), br#"{"leg":1}"#);
    let leg_arch = saves::archive::archive_slot_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &fx.remote.join(legacy_src).display().to_string(),
        "Legacy", None, false, &|| Ok(false),
    ).unwrap();
    saves::archive::restore_archive_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &leg_arch.archive.id, Some(legacy_dst), true, &|| Ok(false),
    ).unwrap();
    assert_eq!(std::fs::read(fx.transient(&format!("{legacy_dst}.bin"))).unwrap(), b"leg-bin");
    assert_eq!(std::fs::read(fx.spawn(&format!("{legacy_dst}.json"))).unwrap(), br#"{"leg":1}"#);
}

#[cfg(feature = "zip")]
#[test]
fn save_transfer_carries_sets_aside_and_handles_older_transfers() {
    let fx = Fx::new("transfer");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T0-bin");
    fx.put(&fx.transient(&format!("{WORLD_A}.log")), b"T0-log");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":0}"#);

    let zip_populated = fx.root.join("populated.zip");
    saves::transfer::export_transfer_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_populated, saves::transfer::TransferScope::Full, &|| Ok(false),
    ).unwrap();

    // Advance to T1
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T1"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T1-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":1}"#);

    let inspect = saves::transfer::inspect_transfer_in(&fx.install, &fx.raw_save_dirs(), &zip_populated).unwrap();
    assert!(!inspect.overwrite_files.is_empty());
    let imported = saves::transfer::import_transfer_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_populated, true, &|| Ok(false),
    ).unwrap();
    assert!(!imported.world_files_omitted);
    assert_eq!(imported.world_files_aside.len(), 3, "{:?}", imported.world_files_aside);
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"T0-bin");
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.log"))).unwrap(), b"T0-log");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"t":0}"#);
    assert_eq!(fx.aside_files(&fx.install.path.join("kiln/data/spawn"), &format!("{WORLD_A}.json")).len(), 1);

    // Export with NO worldFiles -> importing sets aside T1 worldFiles.
    let _ = std::fs::remove_dir_all(fx.install.path.join("kiln/data/kiln.build"));
    let _ = std::fs::remove_dir_all(fx.install.path.join("kiln/data/spawn"));
    let zip_empty = fx.root.join("empty-wf.zip");
    saves::transfer::export_transfer_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_empty, saves::transfer::TransferScope::Full, &|| Ok(false),
    ).unwrap();
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T2-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":2}"#);
    let insp_empty = saves::transfer::inspect_transfer_in(&fx.install, &fx.raw_save_dirs(), &zip_empty).unwrap();
    assert!(insp_empty.overwrite_files.iter().any(|p| p.contains(&format!("{WORLD_A}.bin"))), "{:?}", insp_empty.overwrite_files);
    let imp_empty = saves::transfer::import_transfer_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_empty, true, &|| Ok(false),
    ).unwrap();
    assert!(!imp_empty.world_files_omitted);
    assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists());
    assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists());
    assert_eq!(fx.aside_files(&fx.install.path.join("kiln/data/spawn"), &format!("{WORLD_A}.json")).len(), 1);
}

#[test]
fn profile_saves_isolate_world_files_and_preserve_them_on_older_stashes() {
    let fx = Fx::new("profiles");
    let shared = saves::profile_saves::SaveOwner::Shared;
    let p1 = saves::profile_saves::SaveOwner::Profile { profile_id: "p1".into() };

    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"SHARED"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"SHARED-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"owner":"shared"}"#);

    // Swap Shared -> p1 (new empty profile): Shared's worldFiles are stashed and removed from live.
    let rep1 = saves::profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p1, &|| Ok(false)).unwrap();
    assert!(rep1.swapped);
    assert!(!rep1.world_files_omitted);
    assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists());
    assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists());

    // Populate p1 with world B + its worldFiles, then swap back to Shared.
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_B_BYTES, b"P1"));
    fx.put(&fx.transient(&format!("{WORLD_B}.bin")), b"P1-bin");
    fx.put(&fx.spawn(&format!("{WORLD_B}.json")), br#"{"owner":"p1"}"#);

    let rep2 = saves::profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &shared, &|| Ok(false)).unwrap();
    assert!(!rep2.world_files_omitted);
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"SHARED-bin");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"owner":"shared"}"#);
    assert!(!fx.transient(&format!("{WORLD_B}.bin")).exists());
    assert!(!fx.spawn(&format!("{WORLD_B}.json")).exists());

    // Strip worldFiles from p1's set.json to simulate an older 33.x stash (which holds World B).
    // Place World B's live worldFiles alongside Shared's World A (as 33.x left both worlds' files on disk):
    // swapping to p1 must keep World B's files, remove unrelated World A's files (already stashed in Shared),
    // and set world_files_omitted.
    let p1_set = saves::profile_saves::stash_dir(&fx.dirs, &fx.install.id, &p1).join("set.json");
    let mut v: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&p1_set).unwrap()).unwrap();
    v.as_object_mut().unwrap().remove("worldFiles");
    v.as_object_mut().unwrap().remove("worldFilesSha256");
    std::fs::write(&p1_set, serde_json::to_vec_pretty(&v).unwrap()).unwrap();
    fx.put(&fx.transient(&format!("{WORLD_B}.bin")), b"P1-33x-bin");
    fx.put(&fx.spawn(&format!("{WORLD_B}.json")), br#"{"owner":"p1-33x"}"#);

    let rep3 = saves::profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p1, &|| Ok(false)).unwrap();
    assert!(rep3.world_files_omitted);
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_B}.bin"))).unwrap(), b"P1-33x-bin");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_B}.json"))).unwrap(), br#"{"owner":"p1-33x"}"#);
    assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists());
    assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists());
}
