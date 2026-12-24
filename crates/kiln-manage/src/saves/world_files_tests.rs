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

        // Invariant C: world0.ksd must NEVER vanish at any power-cut point (always intact T1 or intact T0).
        let world_bytes = std::fs::read(fx.remote.join("world0.ksd"))
            .unwrap_or_else(|e| panic!("{step:?}: world0.ksd disappeared after power cut: {e}"));
        assert!(
            world_bytes == sv2c_world(WORLD_A_BYTES, b"T1") || world_bytes == sv2c_world(WORLD_A_BYTES, b"T0"),
            "{step:?}: world0.ksd corrupted after power cut"
        );

        // Invariant A: if world0.ksd is already T0, NO active T1 worldFile may exist at its live path.
        if world_bytes == sv2c_world(WORLD_A_BYTES, b"T0") {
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

fn tj_fnv64(bytes: &[u8]) -> u64 {
    let mut h: u64 = 1469598103934665603;
    for &b in bytes {
        h = (h ^ u64::from(b)).wrapping_mul(1099511628211);
    }
    h
}

fn make_tj_snap_bytes(generation: u64) -> Vec<u8> {
    let mut v = Vec::with_capacity(32);
    v.extend_from_slice(b"KLNTRJ02");
    v.extend_from_slice(&2u32.to_le_bytes());
    v.extend_from_slice(&0u32.to_le_bytes());
    v.extend_from_slice(&generation.to_le_bytes());
    let sum = tj_fnv64(&v);
    v.extend_from_slice(&sum.to_le_bytes());
    v
}

fn make_tj_log_bytes(generation: u64) -> Vec<u8> {
    let mut v = Vec::with_capacity(24);
    v.extend_from_slice(b"KLNTRL02");
    v.extend_from_slice(&generation.to_le_bytes());
    let sum = tj_fnv64(&v);
    v.extend_from_slice(&sum.to_le_bytes());
    v
}

#[test]
fn verify_transient_pairs_allows_static_torn_generations_and_catches_real_companions() {
    let fx = Fx::new("torn-pairs");
    // 1. A statically existing .bin(gen 1) + .log(gen 2) pair on disk must NOT block backups, restores,
    //    or server snapshots (Journal::load() warns and replays it; refusing locks players out of restoring!).
    let bin = fx.transient(&format!("{WORLD_A}.bin"));
    let log = fx.transient(&format!("{WORLD_A}.log"));
    let bin_bytes = make_tj_snap_bytes(1);
    let log_bytes = make_tj_log_bytes(2);
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"T0"));
    fx.put(&bin, &bin_bytes);
    fx.put(&log, &log_bytes);
    let copied = vec![
        (WORLD_FILE_TRANSIENT.into(), format!("{WORLD_A}.bin"), bin.clone(), bin_bytes.len() as u64, hash::sha256_hex(&bin_bytes)),
        (WORLD_FILE_TRANSIENT.into(), format!("{WORLD_A}.log"), log.clone(), log_bytes.len() as u64, hash::sha256_hex(&log_bytes)),
    ];
    assert!(
        verify_transient_pairs(&copied).is_ok(),
        "statically torn .bin(1)/.log(2) must not refuse backup"
    );
    let b = backup_from(&fx.dirs, &fx.install, &fx.save_dirs(), BackupReason::Manual, None, None)
        .expect("backup must succeed even when live disk already has a torn transient pair");
    restore_to_outcome(&fx.dirs, &fx.install, &fx.save_dirs(), &b.id)
        .expect("restore (including pre-restore safety backup) must succeed with torn live transient pair");
    assert!(
        snapshot_transient_files(&fx.install.path).is_ok(),
        "server transient snapshot must not refuse statically torn .bin(1)/.log(2)"
    );

    // 2. Uppercase regular-file companion .LOG appearing beside copied uppercase .BIN on case-sensitive FS
    //    must still be detected, while a stray directory of that name must not falsely fail backup.
    let upper = WORLD_B.to_ascii_uppercase();
    let ubin = fx.transient(&format!("{upper}.BIN"));
    let ulog = fx.transient(&format!("{upper}.LOG"));
    let ub = make_tj_snap_bytes(2);
    let ul = make_tj_log_bytes(2);
    fx.put(&ubin, &ub);
    std::fs::create_dir_all(&ulog).unwrap();
    let copied_one = vec![
        (WORLD_FILE_TRANSIENT.into(), format!("{upper}.BIN"), ubin.clone(), ub.len() as u64, hash::sha256_hex(&ub)),
    ];
    assert!(
        verify_transient_pairs(&copied_one).is_ok(),
        "non-file directory named like a companion must not cause a false pair error"
    );
    std::fs::remove_dir_all(&ulog).unwrap();
    fx.put(&ulog, &ul);
    assert!(verify_transient_pairs(&copied_one).is_err(), "uppercase regular-file companion .LOG must be detected");
}

#[test]
fn archive_rejects_cross_world_and_character_world_files() {
    let fx = Fx::new("archive-smuggle");
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"A-T0"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"A-bin");
    let slot_path = fx.remote.join("world0.ksd").display().to_string();
    let res = archive::archive_slot_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &slot_path, "World A", None, false, &|| Ok(false),
    ).unwrap();
    let adir = archive::archives_root(&fx.dirs, &fx.install).join(&res.archive.id);

    // Tamper archive.json to replace worldFiles with World B's spawn file (with a valid worldFilesSha256).
    let b_bytes = br#"{"world":"B"}"#;
    fx.put(&adir.join("kiln-spawn").join(format!("{WORLD_B}.json")), b_bytes);
    let b_sha = hash::sha256_hex(b_bytes);
    let b_rel = format!("{WORLD_B}.json");
    let wf_digest = hash::sha256_hex(
        format!("kiln-spawn|kiln-spawn|{b_rel}|{}|{b_sha}\n", b_bytes.len()).as_bytes(),
    );
    let mut m: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(adir.join("archive.json")).unwrap()).unwrap();
    m["worldFiles"] = serde_json::json!([{
        "role": "kiln-spawn",
        "dir": "kiln-spawn",
        "rel": b_rel,
        "source": "x",
        "size": b_bytes.len(),
        "sha256": b_sha
    }]);
    m["worldFilesSha256"] = serde_json::Value::String(wf_digest);
    std::fs::write(adir.join("archive.json"), serde_json::to_vec_pretty(&m).unwrap()).unwrap();

    assert!(
        archive::verify_archive(&fx.dirs, &fx.install, &res.archive.id).is_err(),
        "world archive carrying another world's worldFiles must be rejected"
    );

    // Character archive with worldFiles must also be rejected.
    fx.put(&fx.remote.join("character0.ksd"), &sv2c_world(WORLD_B_BYTES, b"CHAR"));
    let cres = archive::archive_slot_in(
        &fx.dirs, &fx.install, &fx.raw_save_dirs(), &fx.remote.join("character0.ksd").display().to_string(),
        "Char", None, false, &|| Ok(false),
    ).unwrap();
    let cdir = archive::archives_root(&fx.dirs, &fx.install).join(&cres.archive.id);
    let mut cm: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(cdir.join("archive.json")).unwrap()).unwrap();
    cm["worldFiles"] = serde_json::json!([]);
    cm["worldFilesSha256"] = serde_json::Value::String(hash::sha256_hex(b""));
    std::fs::write(cdir.join("archive.json"), serde_json::to_vec_pretty(&cm).unwrap()).unwrap();
    assert!(
        archive::verify_archive(&fx.dirs, &fx.install, &cres.archive.id).is_err(),
        "character archive carrying worldFiles must be rejected"
    );
}

#[cfg(feature = "zip")]
#[test]
fn transfer_rejects_tampered_or_mismatched_world_files_manifest() {
    use std::io::Write;
    let fx = Fx::new("transfer-wf-tamper");
    let payload = b"T0-bin";
    let sha = hash::sha256_hex(payload);
    let arch_path = format!("kiln/data/kiln.build/regions/transient-{WORLD_A}.bin");
    let rel = format!("transient-{WORLD_A}.bin");
    let manifest_sha = hash::sha256_hex(
        format!("kiln-build-regions|kiln-build-regions|{arch_path}|{rel}|{}|{sha}\n", payload.len()).as_bytes(),
    );

    for (tag, bad_wf) in [
        ("traversal", serde_json::json!(["../../etc/passwd"])),
        ("mismatched-empty", serde_json::json!([])),
    ] {
        let zp = fx.root.join(format!("bad-{tag}.zip"));
        let f = std::fs::File::create(&zp).unwrap();
        let mut w = zip::ZipWriter::new(f);
        let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        w.start_file(&arch_path, opts).unwrap();
        w.write_all(payload).unwrap();
        let m = serde_json::json!({
            "format": 1,
            "scope": "kiln-only",
            "created": "2026-12-24T00:00:00Z",
            "sourceOs": "linux",
            "sourcePlatform": "proton",
            "sourceGameId": "g",
            "files": 1,
            "bytes": payload.len(),
            "manifestSha256": manifest_sha,
            "entries": [{
                "category": "kiln-build-regions",
                "dir": "kiln-build-regions",
                "archivePath": arch_path,
                "rel": rel,
                "size": payload.len(),
                "sha256": sha
            }],
            "worldFiles": bad_wf
        });
        w.start_file("kiln-transfer.json", opts).unwrap();
        w.write_all(m.to_string().as_bytes()).unwrap();
        w.finish().unwrap();

        assert!(
            transfer::inspect_transfer_in(&fx.install, &fx.raw_save_dirs(), &zp).is_err(),
            "transfer with {tag} worldFiles must be rejected"
        );
    }
}

#[test]
fn profile_swap_to_older_stash_does_not_leak_unrelated_worlds() {
    let fx = Fx::new("profile-older-no-leak");
    let shared = profile_saves::SaveOwner::Shared;
    let p1 = profile_saves::SaveOwner::Profile { profile_id: "p1".into() };

    // Shared has World A + WORLD_A worldFiles; p1 has World B (older 33.x stash without worldFiles).
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"SHARED-A"));
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"A-bin");
    fx.put(&fx.spawn(&format!("{WORLD_A}.json")), br#"{"w":"a"}"#);
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p1, &|| Ok(false)).unwrap();
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_B_BYTES, b"P1-B"));
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &shared, &|| Ok(false)).unwrap();

    // Strip worldFiles from p1's set.json to simulate a 33.x stash containing only World B.
    let p1_set = profile_saves::stash_dir(&fx.dirs, &fx.install.id, &p1).join("set.json");
    let mut v: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&p1_set).unwrap()).unwrap();
    v.as_object_mut().unwrap().remove("worldFiles");
    v.as_object_mut().unwrap().remove("worldFilesSha256");
    std::fs::write(&p1_set, serde_json::to_vec_pretty(&v).unwrap()).unwrap();

    let rep = profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p1, &|| Ok(false)).unwrap();
    assert!(rep.world_files_omitted);
    // WORLD_A is NOT in p1; its transient/spawn files must NOT linger live under p1!
    assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists(), "WORLD_A.bin leaked into p1");
    assert!(!fx.spawn(&format!("{WORLD_A}.json")).exists(), "WORLD_A.json leaked into p1");
}

#[test]
fn profile_swap_to_older_stash_keeps_third_older_profiles_world_files() {
    const WORLD_C: &str = "8b3e4c5d-0000-4000-8000-00000000000c";
    const WORLD_C_BYTES: [u8; 16] = [
        0x5d, 0x4c, 0x3e, 0x8b, 0x00, 0x00, 0x00, 0x40, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0c,
    ];
    let fx = Fx::new("profile-older-three-way");
    let shared = profile_saves::SaveOwner::Shared;
    let p1 = profile_saves::SaveOwner::Profile { profile_id: "p1".into() };
    let p2 = profile_saves::SaveOwner::Profile { profile_id: "p2".into() };

    // Build stashes for Shared (World A), p1 (World B), p2 (World C).
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"SHARED-A"));
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p1, &|| Ok(false)).unwrap();
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_B_BYTES, b"P1-B"));
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p2, &|| Ok(false)).unwrap();
    fx.put(&fx.remote.join("world0.ksd"), &sv2c_world(WORLD_C_BYTES, b"P2-C"));
    profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &shared, &|| Ok(false)).unwrap();

    // Simulate 33.x upgrade: both p1 and p2 stashes lack worldFiles, and all three worlds' files live on disk.
    for owner in [&p1, &p2] {
        let set_path = profile_saves::stash_dir(&fx.dirs, &fx.install.id, owner).join("set.json");
        let mut v: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&set_path).unwrap()).unwrap();
        v.as_object_mut().unwrap().remove("worldFiles");
        v.as_object_mut().unwrap().remove("worldFilesSha256");
        std::fs::write(&set_path, serde_json::to_vec_pretty(&v).unwrap()).unwrap();
    }
    fx.put(&fx.transient(&format!("{WORLD_A}.bin")), b"A-live");
    fx.put(&fx.transient(&format!("{WORLD_B}.bin")), b"B-live");
    fx.put(&fx.transient(&format!("{WORLD_C}.bin")), b"C-live");
    fx.put(&fx.spawn(&format!("{WORLD_C}.json")), br#"{"c":1}"#);

    // Switch Shared -> p1: WORLD_A (outgoing) is removed, WORLD_B (incoming) AND WORLD_C (p2's 33.x world) stay!
    let rep1 = profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p1, &|| Ok(false)).unwrap();
    assert!(rep1.world_files_omitted);
    assert!(!fx.transient(&format!("{WORLD_A}.bin")).exists(), "outgoing WORLD_A should not leak into p1");
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_B}.bin"))).unwrap(), b"B-live");
    assert_eq!(
        std::fs::read(fx.transient(&format!("{WORLD_C}.bin"))).ok().as_deref(),
        Some(b"C-live".as_slice()),
        "WORLD_C from p2's 33.x stash must not be deleted when switching Shared -> p1"
    );
    assert_eq!(
        std::fs::read(fx.spawn(&format!("{WORLD_C}.json"))).ok().as_deref(),
        Some(br#"{"c":1}"#.as_slice()),
        "WORLD_C spawn file from p2's 33.x stash must survive Shared -> p1"
    );

    // Switch p1 -> p2: WORLD_B is removed, WORLD_C is still intact for p2!
    let rep2 = profile_saves::sync_for_owner_in(&fx.dirs, &fx.install, &fx.raw_save_dirs(), &p2, &|| Ok(false)).unwrap();
    assert!(rep2.world_files_omitted);
    assert!(!fx.transient(&format!("{WORLD_B}.bin")).exists(), "outgoing WORLD_B should not leak into p2");
    assert_eq!(std::fs::read(fx.transient(&format!("{WORLD_C}.bin"))).unwrap(), b"C-live");
    assert_eq!(std::fs::read(fx.spawn(&format!("{WORLD_C}.json"))).unwrap(), br#"{"c":1}"#);
}

#[test]
fn failed_rollback_retains_original_backup_files_in_restore_and_profile_swap() {
    // 1. restore_files_with_aside: file 0 installed, file 1 fails, and rolling back file 0 fails ->
    //    `.kiln-restore-...-0.original.kiln-tmp` MUST stay on disk with file 0's original bytes!
    let fx = Fx::new("rollback-keep-orig");
    let src0 = fx.root.join("src0");
    let src1 = fx.root.join("src1");
    fx.put(&src0, b"NEW-0");
    fx.put(&src1, b"NEW-1");
    let dst0 = fx.remote.join("world0.ksd");
    let dst1 = fx.remote.join("world1.ksd");
    fx.put(&dst0, b"ORIGINAL-0");
    fx.put(&dst1, b"ORIGINAL-1");

    let dst0_for_hook = dst0.clone();
    tests::set_restore_hook(RestoreStep::EntryMoveOrig(1), move || {
        // Turn dst0 into a non-empty directory so rolling back dst0 via rename_replace_new fails even under root.
        std::fs::remove_file(&dst0_for_hook)?;
        std::fs::create_dir(&dst0_for_hook)?;
        std::fs::write(dst0_for_hook.join("blocker"), b"x")?;
        Err(Error::new(ErrorCode::Io, "injected phase-2 failure"))
    });
    let plan = vec![
        RestoreInstall { src: src0, target: dst0.clone(), sha256: hash::sha256_hex(b"NEW-0"), size: 5, keep_aside: false },
        RestoreInstall { src: src1, target: dst1.clone(), sha256: hash::sha256_hex(b"NEW-1"), size: 5, keep_aside: false },
    ];
    let err = restore_files_with_aside(&plan, &[]).unwrap_err();
    clear_restore_fault();
    assert!(err.message.contains("rollback needs recovery"), "{}", err.message);
    let kept_origs: Vec<Vec<u8>> = std::fs::read_dir(&fx.remote)
        .unwrap()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().ends_with(".original.kiln-tmp"))
        .map(|e| std::fs::read(e.path()).unwrap())
        .collect();
    assert!(
        kept_origs.iter().any(|b| b == b"ORIGINAL-0"),
        "failed rollback deleted the surviving original copy of world0.ksd! found: {kept_origs:?}"
    );

    // 2. Same invariant in profile_saves::apply_set_to_live.
    let fx2 = Fx::new("swap-rollback-keep-orig");
    let shared = profile_saves::SaveOwner::Shared;
    let p1 = profile_saves::SaveOwner::Profile { profile_id: "p1".into() };
    fx2.put(&fx2.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"P1-W0"));
    fx2.put(&fx2.remote.join("world1.ksd"), &sv2c_world(WORLD_B_BYTES, b"P1-W1"));
    profile_saves::sync_for_owner_in(&fx2.dirs, &fx2.install, &fx2.raw_save_dirs(), &p1, &|| Ok(false)).unwrap();
    fx2.put(&fx2.remote.join("world0.ksd"), &sv2c_world(WORLD_A_BYTES, b"LIVE-W0"));
    fx2.put(&fx2.remote.join("world1.ksd"), &sv2c_world(WORLD_B_BYTES, b"LIVE-W1"));
    let w0_for_hook = fx2.remote.join("world0.ksd");
    tests::set_restore_hook(RestoreStep::EntryMoveOrig(1), move || {
        std::fs::remove_file(&w0_for_hook)?;
        std::fs::create_dir(&w0_for_hook)?;
        std::fs::write(w0_for_hook.join("blocker"), b"x")?;
        Err(Error::new(ErrorCode::Io, "injected swap phase-3 failure"))
    });
    let err2 = profile_saves::sync_for_owner_in(&fx2.dirs, &fx2.install, &fx2.raw_save_dirs(), &shared, &|| Ok(false)).unwrap_err();
    clear_restore_fault();
    assert!(err2.message.contains("rollback needs recovery"), "{}", err2.message);
    let kept_swap_origs: Vec<Vec<u8>> = std::fs::read_dir(&fx2.remote)
        .unwrap()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().ends_with(".orig.kiln-tmp"))
        .map(|e| std::fs::read(e.path()).unwrap())
        .collect();
    assert!(
        kept_swap_origs.iter().any(|b| b == &sv2c_world(WORLD_A_BYTES, b"LIVE-W0")),
        "failed profile swap rollback deleted the surviving original copy of world0.ksd! found len={}",
        kept_swap_origs.len()
    );
}

#[test]
fn copy_verified_makes_readonly_source_writable_and_remove_stale_partials_skips_bare_partial() {
    let fx = Fx::new("ro-and-partials");
    let src = fx.root.join("readonly.ksd");
    fx.put(&src, b"readonly-save-bytes");
    let mut ro = std::fs::metadata(&src).unwrap().permissions();
    ro.set_readonly(true);
    std::fs::set_permissions(&src, ro).unwrap();

    let dst = fx.root.join("copied/readonly.ksd");
    copy_verified(&src, &dst).unwrap();
    let dst_perms = std::fs::metadata(&dst).unwrap().permissions();
    assert!(!dst_perms.readonly(), "copy_verified must make backup copy writable so flush/cleanup succeed on Windows");
    // Restore write bit on src so TempDir cleanup succeeds on Windows too.
    let _ = crate::util::make_writable(&src);

    // remove_stale_partials must delete `.<id>.partial`, NOT bare `.partial` or symlinks.
    let root = fx.root.join("partials");
    std::fs::create_dir_all(root.join(".20261224T000000Z.partial")).unwrap();
    std::fs::create_dir_all(root.join(".partial")).unwrap();
    remove_stale_partials(&root);
    assert!(!root.join(".20261224T000000Z.partial").exists());
    assert!(root.join(".partial").is_dir(), "bare .partial folder must not be matched by remove_stale_partials");
}
