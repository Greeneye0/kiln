// SPDX-License-Identifier: MIT
//! Disk-full and power-cut fault-injection tests for every file-moving step that carries per-world files
//! (`kiln.build/transient/<world>.bin/.log` and `spawn/<world>.json`): save backups, restores, save archives,
//! save transfers, and isolated profile save swaps.

use super::tests::{RestoreFaultKind, RestoreStep, clear_restore_fault, set_restore_fault};
use super::*;
use crate::game::{GameInstall, GameKind, PathMode, Platform};
use crate::paths::DataDirs;
use std::collections::BTreeMap;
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
            "kiln-wf-unit-{tag}-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = std::fs::remove_dir_all(&root);
        let game = root.join("game");
        let remote = root.join("steam/userdata/12345/1203620/remote");
        std::fs::create_dir_all(game.join("kiln/data")).unwrap();
        std::fs::create_dir_all(&remote).unwrap();
        let install = GameInstall {
            id: format!("wfu-{tag}"),
            kind: GameKind::Client,
            path: game,
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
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
        with_kiln_world_dirs(
            &self.install,
            &[SaveDir {
                label: "steam-12345".into(),
                path: self.remote.clone(),
                steam_id: Some("12345".into()),
                recursive: false,
            }],
        )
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

    fn snapshot(&self, dir: &Path) -> BTreeMap<PathBuf, Vec<u8>> {
        fn walk(base: &Path, cur: &Path, out: &mut BTreeMap<PathBuf, Vec<u8>>) {
            let Ok(rd) = std::fs::read_dir(cur) else { return };
            for e in rd.flatten() {
                let p = e.path();
                let Ok(md) = std::fs::symlink_metadata(&p) else { continue };
                if md.is_dir() {
                    walk(base, &p, out);
                } else if md.is_file() {
                    out.insert(p.strip_prefix(base).unwrap().to_path_buf(), std::fs::read(&p).unwrap());
                }
            }
        }
        let mut out = BTreeMap::new();
        walk(dir, dir, &mut out);
        out
    }

    fn live_state(&self) -> (BTreeMap<PathBuf, Vec<u8>>, BTreeMap<PathBuf, Vec<u8>>) {
        (self.snapshot(&self.remote), self.snapshot(&self.install.path.join("kiln/data")))
    }

    fn set_aside_files(&self, dir: &Path, prefix: &str) -> Vec<PathBuf> {
        let mut out: Vec<PathBuf> = std::fs::read_dir(dir)
            .into_iter()
            .flatten()
            .flatten()
            .map(|e| e.path())
            .filter(|p| {
                p.file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.starts_with(&format!("{prefix}.before-restore-")))
            })
            .collect();
        out.sort();
        out
    }
}

impl Drop for Fx {
    fn drop(&mut self) {
        clear_restore_fault();
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

#[test]
fn backup_disk_full_and_power_cut_at_every_step_leave_no_corrupt_backup() {
    let fx = Fx::new("backup-faults");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T0-bin");
    fx.put(&fx.transient(&format!("{WORLD_A}.log")), b"T0-log");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"entities":[1]}"#);

    let steps = [
        RestoreStep::BackupWrite(0), // world0.ksd
        RestoreStep::BackupWrite(1), // .bin
        RestoreStep::BackupWrite(2), // .log
        RestoreStep::BackupWrite(3), // .json
        RestoreStep::BackupManifest,
        RestoreStep::BackupPublish,
    ];

    for kind in [RestoreFaultKind::DiskFull, RestoreFaultKind::PowerCut] {
        for step in steps {
            let live_before = fx.live_state();
            set_restore_fault(step, kind);
            let err = backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, None, None)
                .expect_err(&format!("expected failure for {kind:?} at {step:?}"));
            clear_restore_fault();
            if kind == RestoreFaultKind::DiskFull {
                // Partial folder must be cleaned up on disk full so room is freed immediately.
                let b_root = backup_root(&fx.dirs, &fx.install, None);
                let partials: Vec<_> = std::fs::read_dir(&b_root)
                    .into_iter()
                    .flatten()
                    .flatten()
                    .filter(|e| e.file_name().to_string_lossy().ends_with(".partial"))
                    .collect();
                assert!(partials.is_empty(), "{step:?}: leftover partial {partials:?}: {err}");
            }
            // Neither disk full nor power cut may ever expose a partial backup in backups().
            assert!(backups(&fx.dirs, &fx.install).unwrap().is_empty(), "{kind:?} {step:?}: partial listed!");
            assert_eq!(fx.live_state(), live_before, "{kind:?} {step:?}: live files changed");
        }
    }

    // After clearing faults, backup succeeds cleanly despite any leftover `.partial` from power cuts.
    let ok = backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, None, None).unwrap();
    assert_eq!(backups(&fx.dirs, &fx.install).unwrap().len(), 1);
    assert_eq!(ok.files, 4);
}

#[test]
fn restore_with_world_files_disk_full_rolls_back_and_power_cut_never_mixes_t0_and_t1() {
    let fx = Fx::new("restore-wf-faults");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T0-bin");
    fx.put(&fx.transient(&format!("{WORLD_A}.log")), b"T0-log");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":0}"#);
    let b = backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, None, None).unwrap();

    let reset_to_t1 = |fx: &Fx| {
        let _ = std::fs::remove_dir_all(&fx.remote);
        let _ = std::fs::remove_dir_all(fx.install.path.join("kiln/data"));
        fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T1"));
        fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T1-bin");
        fx.put(&fx.transient(&format!("{WORLD_A}.log")), b"T1-log");
        fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":1}"#);
    };

    let steps = [
        RestoreStep::StageWrite(0),
        RestoreStep::StageWrite(1),
        RestoreStep::StageWrite(2),
        RestoreStep::StageWrite(3),
        RestoreStep::StageFlush(0),
        RestoreStep::StageFlush(3),
        RestoreStep::AsideMove(0),
        RestoreStep::AsideMove(1),
        RestoreStep::AsideMove(2),
        RestoreStep::EntryMoveOrig(0),
        RestoreStep::EntryInstall(0),
        RestoreStep::WorldFileInstall(0),
        RestoreStep::WorldFileInstall(1),
        RestoreStep::WorldFileInstall(2),
    ];

    // 1. Disk full at every step must roll back every single file (including restoring T1 worldFiles from aside).
    for step in steps {
        reset_to_t1(&fx);
        let live_before = fx.live_state();
        set_restore_fault(step, RestoreFaultKind::DiskFull);
        let err = restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id)
            .expect_err(&format!("expected disk-full failure at {step:?}"));
        clear_restore_fault();
        assert!(err.message.contains("pre-restore backup:"), "{step:?}: {}", err.message);
        assert_eq!(fx.live_state(), live_before, "disk full at {step:?} did not roll back cleanly");
    }

    // 2. Power cut at every step: never leave T0 world beside active T1 worldFiles, never delete T1 worldFiles,
    //    and retrying the restore always lands cleanly on T0.
    for step in steps {
        reset_to_t1(&fx);
        set_restore_fault(step, RestoreFaultKind::PowerCut);
        let err = restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id)
            .expect_err(&format!("expected power cut at {step:?}"));
        clear_restore_fault();
        assert!(tests::is_power_cut(&err), "{step:?}: {}", err.message);

        // Invariant A: if world0.ksd is already T0, NO active T1 worldFile may exist at its live path.
        if let Ok(world_bytes) = std::fs::read(fx.remote.join("world0.ksd"))
            && world_bytes == sv2c_world(WORLD_A_BYTES, b"T0")
        {
            for (p, t1) in [
                (fx.transient(&format!("{WORLD_A}.bin")), b"T1-bin".as_slice()),
                (fx.transient(&format!("{WORLD_A}.log")), b"T1-log".as_slice()),
                (fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":1}"#.as_slice()),
            ] {
                assert_ne!(std::fs::read(&p).ok().as_deref(), Some(t1), "{step:?}: T0 world left next to T1 {}", p.display());
            }
        }

        // Invariant B: every T1 worldFile is still preserved on disk (either at live path or as `.before-restore-*`).
        for (dir, name, t1) in [
            (fx.install.path.join("kiln/data/kiln.build/transient"), format!("{WORLD_A}.bin"), b"T1-bin".as_slice()),
            (fx.install.path.join("kiln/data/kiln.build/transient"), format!("{WORLD_A}.log"), b"T1-log".as_slice()),
            (fx.install.path.join("kiln/data/spawn"), format!("{WORLD_A}.json"), br#"{"t":1}"#.as_slice()),
        ] {
            let live_has_t1 = std::fs::read(dir.join(&name)).ok().as_deref() == Some(t1);
            let aside_has_t1 = fx.set_aside_files(&dir, &name).iter().any(|p| std::fs::read(p).ok().as_deref() == Some(t1));
            assert!(live_has_t1 || aside_has_t1, "{step:?}: T1 {name} lost after power cut!");
        }

        // Retry completes cleanly to T0.
        let out = restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id).unwrap();
        assert!(!out.world_files_omitted);
        assert_eq!(std::fs::read(fx.remote.join("world0.ksd")).unwrap(), sv2c_world(WORLD_A_BYTES, b"T0"));
        assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"T0-bin");
        assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.log"))).unwrap(), b"T0-log");
        assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"t":0}"#);
    }
}

#[test]
fn restore_empty_world_files_sets_aside_live_files_safely_on_disk_full_and_power_cut() {
    let fx = Fx::new("restore-empty-wf");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    let b = backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, None, None).unwrap();

    let reset_to_t1 = |fx: &Fx| {
        let _ = std::fs::remove_dir_all(&fx.remote);
        let _ = std::fs::remove_dir_all(fx.install.path.join("kiln/data"));
        fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T1"));
        fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T1-bin");
        fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":1}"#);
    };

    for step in [
        RestoreStep::StageWrite(0),
        RestoreStep::AsideMove(0),
        RestoreStep::AsideMove(1),
        RestoreStep::EntryMoveOrig(0),
        RestoreStep::EntryInstall(0),
    ] {
        // Disk full -> full rollback
        reset_to_t1(&fx);
        let before = fx.live_state();
        set_restore_fault(step, RestoreFaultKind::DiskFull);
        assert!(restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id).is_err());
        clear_restore_fault();
        assert_eq!(fx.live_state(), before, "empty-wf disk full at {step:?}");

        // Power cut -> T1 files preserved + retry puts T0 in place with T1 set aside
        reset_to_t1(&fx);
        set_restore_fault(step, RestoreFaultKind::PowerCut);
        assert!(restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id).is_err());
        clear_restore_fault();
        restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id).unwrap();
        assert_eq!(std::fs::read(fx.remote.join("world0.ksd")).unwrap(), sv2c_world(WORLD_A_BYTES, b"T0"));
        assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists());
        assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists());
        let tr_asides = fx.set_aside_files(&fx.install.path.join("kiln/data/kiln.build/transient"), &format!("{WORLD_A}.bin"));
        let sp_asides = fx.set_aside_files(&fx.install.path.join("kiln/data/spawn"), &format!("{WORLD_A}.json"));
        assert!(tr_asides.iter().any(|p| std::fs::read(p).unwrap() == b"T1-bin"), "{step:?}");
        assert!(sp_asides.iter().any(|p| std::fs::read(p).unwrap() == br#"{"t":1}"#), "{step:?}");
    }
}

#[test]
fn archive_create_and_restore_handle_disk_full_and_power_cut() {
    let fx = Fx::new("archive-faults");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T0-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":0}"#);
    let slot_path = fx.remote.join("world0.ksd").display().to_string();

    // Creating an archive: disk full & power cut during worldFile write / manifest / publish.
    for kind in [RestoreFaultKind::DiskFull, RestoreFaultKind::PowerCut] {
        for step in [RestoreStep::BackupWrite(0), RestoreStep::BackupManifest, RestoreStep::BackupPublish] {
            set_restore_fault(step, kind);
            assert!(archive::archive_slot_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &slot_path, "T0", None, false, &|| Ok(false)).is_err());
            clear_restore_fault();
            assert!(archive::list_archives(&fx.dirs, &fx.install).unwrap().is_empty(), "{kind:?} {step:?}");
        }
    }

    let archived = archive::archive_slot_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &slot_path, "T0", None, false, &|| Ok(false)).unwrap();
    let aid = archived.archive.id;

    let reset_to_t1 = |fx: &Fx| {
        let _ = std::fs::remove_dir_all(&fx.remote);
        let _ = std::fs::remove_dir_all(fx.install.path.join("kiln/data"));
        fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T1"));
        fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T1-bin");
        fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":1}"#);
    };

    for step in [
        RestoreStep::StageWrite(1),
        RestoreStep::AsideMove(0),
        RestoreStep::EntryInstall(0),
        RestoreStep::WorldFileInstall(0),
    ] {
        reset_to_t1(&fx);
        let before = fx.live_state();
        set_restore_fault(step, RestoreFaultKind::DiskFull);
        assert!(archive::restore_archive_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &aid, Some("world0"), true, &|| Ok(false)).is_err());
        clear_restore_fault();
        assert_eq!(fx.live_state(), before, "archive disk full at {step:?}");

        reset_to_t1(&fx);
        set_restore_fault(step, RestoreFaultKind::PowerCut);
        assert!(archive::restore_archive_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &aid, Some("world0"), true, &|| Ok(false)).is_err());
        clear_restore_fault();
        archive::restore_archive_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &aid, Some("world0"), true, &|| Ok(false)).unwrap();
        assert_eq!(std::fs::read(fx.remote.join("world0.ksd")).unwrap(), sv2c_world(WORLD_A_BYTES, b"T0"));
        assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"T0-bin");
        assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"t":0}"#);
    }
}

#[cfg(feature = "zip")]
#[test]
fn transfer_export_and_import_handle_disk_full_and_power_cut() {
    let fx = Fx::new("transfer-faults");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T0-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":0}"#);
    let zip_path = fx.root.join("transfer.zip");

    for kind in [RestoreFaultKind::DiskFull, RestoreFaultKind::PowerCut] {
        for step in [RestoreStep::BackupWrite(0), RestoreStep::BackupPublish] {
            set_restore_fault(step, kind);
            assert!(transfer::export_transfer_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_path, transfer::TransferScope::Full, &|| Ok(false)).is_err());
            clear_restore_fault();
            assert!(!zip_path.exists(), "{kind:?} {step:?}: half-written zip published!");
        }
    }

    transfer::export_transfer_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_path, transfer::TransferScope::Full, &|| Ok(false)).unwrap();

    let reset_to_t1 = |fx: &Fx| {
        let _ = std::fs::remove_dir_all(&fx.remote);
        let _ = std::fs::remove_dir_all(fx.install.path.join("kiln/data"));
        fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T1"));
        fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"T1-bin");
        fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"t":1}"#);
    };

    for step in [
        RestoreStep::StageWrite(1),
        RestoreStep::AsideMove(0),
        RestoreStep::EntryInstall(0),
        RestoreStep::WorldFileInstall(0),
    ] {
        reset_to_t1(&fx);
        let before = fx.live_state();
        set_restore_fault(step, RestoreFaultKind::DiskFull);
        assert!(transfer::import_transfer_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_path, true, &|| Ok(false)).is_err());
        clear_restore_fault();
        assert_eq!(fx.live_state(), before, "transfer disk full at {step:?}");

        reset_to_t1(&fx);
        set_restore_fault(step, RestoreFaultKind::PowerCut);
        assert!(transfer::import_transfer_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_path, true, &|| Ok(false)).is_err());
        clear_restore_fault();
        transfer::import_transfer_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &zip_path, true, &|| Ok(false)).unwrap();
        assert_eq!(std::fs::read(fx.remote.join("world0.ksd")).unwrap(), sv2c_world(WORLD_A_BYTES, b"T0"));
        assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"T0-bin");
        assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"t":0}"#);
    }
}

#[test]
fn profile_swap_with_world_files_handles_disk_full_and_power_cut_recovery() {
    let fx = Fx::new("profile-faults");
    // Seed Shared with world A + its transient/spawn files.
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"SHARED-A"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"SHARED-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"owner":"shared"}"#);

    let owner_p1 = profile_saves::SaveOwner::Profile { profile_id: "p1".into() };
    let owner_shared = profile_saves::SaveOwner::Shared;

    // Switch Shared -> p1 (creates empty p1, stashes Shared) and populate p1 with world B + its transient/spawn files.
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &owner_p1, &|| Ok(false)).unwrap();
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_B_BYTES, b"P1-B"));
    fx.put(&fx.transient(&format!("{WORLD_B}.bin")), b"P1-bin");
    fx.put(&fx.spawn(&format!("{WORLD_B}.json")), br#"{"owner":"p1"}"#);

    // 1. Disk full at every move step during swap p1 -> Shared must roll back p1's world + worldFiles intact.
    for step in [
        RestoreStep::StageWrite(0),
        RestoreStep::StageWrite(1),
        RestoreStep::StageFlush(0),
        RestoreStep::AsideMove(0),
        RestoreStep::AsideMove(1),
        RestoreStep::EntryMoveOrig(0),
        RestoreStep::EntryInstall(0),
        RestoreStep::EntryInstall(1),
    ] {
        let before = fx.live_state();
        set_restore_fault(step, RestoreFaultKind::DiskFull);
        assert!(
            profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &owner_shared, &|| Ok(false)).is_err(),
            "expected disk full at {step:?}"
        );
        clear_restore_fault();
        assert_eq!(fx.live_state(), before, "profile swap disk full at {step:?} did not roll back");
    }

    // 2. Power cut mid-swap leaves journal; recover_pending_in restores the outgoing profile's world & worldFiles cleanly.
    for step in [
        RestoreStep::AsideMove(0),
        RestoreStep::EntryMoveOrig(0),
        RestoreStep::EntryInstall(0),
        RestoreStep::EntryInstall(1),
    ] {
        set_restore_fault(step, RestoreFaultKind::PowerCut);
        assert!(
            profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &owner_shared, &|| Ok(false)).is_err(),
            "expected power cut at {step:?}"
        );
        clear_restore_fault();
        let recovered = profile_saves::recover_pending_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &|| Ok(false)).unwrap();
        assert!(recovered.is_some(), "expected recovery note after power cut at {step:?}");
        // Since active game profile is not p1/shared (default Shared -> wait: active_game_owner == Shared == journal.to),
        // recovery settles cleanly onto one complete owner (Shared or p1) with matching world & worldFiles and zero mismatch!
        let live_world = std::fs::read(fx.remote.join("world0.ksd")).unwrap();
        if live_world == sv2c_world(WORLD_A_BYTES, b"SHARED-A") {
            assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_A}.bin"))).unwrap(), b"SHARED-bin");
            assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_A}.json"))).unwrap(), br#"{"owner":"shared"}"#);
            assert!(!fx.transient(&format!("{WORLD_B}.bin")).exists());
            assert!(!fx.spawn(&format!("{WORLD_B}.json")).exists());
            // Switch back to p1 for next iteration.
            profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &owner_p1, &|| Ok(false)).unwrap();
        } else {
            assert_eq!(live_world, sv2c_world(WORLD_B_BYTES, b"P1-B"));
            assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_B}.bin"))).unwrap(), b"P1-bin");
            assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_B}.json"))).unwrap(), br#"{"owner":"p1"}"#);
            assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists());
            assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists());
        }
    }
}
