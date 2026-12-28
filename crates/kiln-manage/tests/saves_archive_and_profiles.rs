// SPDX-License-Identifier: MIT
//! Integration tests for save archiving (archive, verify, free slot, slot-remapping restore, delete, Steam Cloud warning,
//! game-running refusal) and opt-in per-profile worlds & characters (default OFF, copy-current vs empty vs keep-existing
//! seeding, profile switching swaps, safety backup, crash-recovery journal).
//! Uses temp directories exclusively — never touches real player saves.

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::paths::DataDirs;
use kiln_manage::profile;
use kiln_manage::saves::archive::{
    self, ArchiveKind, LEGACY_WORLD_SLOTS, SlotFormat,
};
use kiln_manage::saves::profile_saves::{self, SaveOwner, SeedMode, SwapJournal, SwapPhase};
use kiln_manage::saves::{self, BackupReason, SaveDir};
use kiln_manage::ErrorCode;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

struct Fixture {
    root: PathBuf,
    dirs: DataDirs,
    install: GameInstall,
    remote: PathBuf,
    local: PathBuf,
}

impl Fixture {
    fn new(name: &str) -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let root = std::env::temp_dir().join(format!(
            "kiln-saves-arch-prof-{name}-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = std::fs::remove_dir_all(&root);
        let dirs = DataDirs::at(root.join("data"));
        let game = root.join("game");
        let remote = root.join("steam/userdata/12345678/1203620/remote");
        let local = root.join("prefix/drive_c/users/steamuser/Saved Games/keen games/Enshrouded");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
        std::fs::create_dir_all(&remote).unwrap();
        std::fs::create_dir_all(&local).unwrap();
        let install = GameInstall {
            id: format!("client-{name}"),
            kind: GameKind::Client,
            path: game,
            exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: Some(root.join("prefix")),
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Copy,
            source: "manual".into(),
        };
        Self { root, dirs, install, remote, local }
    }

    fn save_dirs(&self) -> Vec<SaveDir> {
        let mut out = vec![
            SaveDir {
                label: "steam-12345678".into(),
                path: self.remote.clone(),
                steam_id: Some("12345678".into()),
                recursive: false,
            },
            SaveDir {
                label: "local".into(),
                path: self.local.clone(),
                steam_id: None,
                recursive: true,
            },
        ];
        let chars = self.install.path.join("kiln/data/characters");
        if chars.is_dir() {
            out.push(SaveDir {
                label: "kiln-characters".into(),
                path: chars,
                steam_id: None,
                recursive: true,
            });
        }
        out
    }

    fn put(&self, path: &Path, bytes: &[u8]) {
        if let Some(p) = path.parent() {
            std::fs::create_dir_all(p).unwrap();
        }
        std::fs::write(path, bytes).unwrap();
    }
}

impl Drop for Fixture {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

/// Builds a synthetic SV2C save file with a deterministic 16-byte GUID (Windows byte order at +0x0C),
/// revision at +0x1C, timestamp at +0x20, and payload marker bytes.
fn sv2c_bytes(guid_seed: u8, payload: &[u8]) -> (Vec<u8>, String, String) {
    let mut b = vec![0u8; 48 + payload.len()];
    b[..4].copy_from_slice(b"SV2C");
    for i in 0..16 {
        b[12 + i] = guid_seed.wrapping_add(i as u8);
    }
    b[28..32].copy_from_slice(&7u32.to_le_bytes());
    b[32..36].copy_from_slice(&1_793_756_357u32.to_le_bytes());
    b[48..].copy_from_slice(payload);
    let g = &b[12..28];
    let hyphenated = format!(
        "{:02x}{:02x}{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
        g[3], g[2], g[1], g[0], g[5], g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]
    );
    let compact = hyphenated.replace('-', "");
    (b, hyphenated, compact)
}

#[test]
fn archive_verify_free_slot_and_restore_ksd_world_with_kiln_sidecars_and_remapping() {
    let f = Fixture::new("ksd-world");
    let (w0_bytes, w0_guid, _) = sv2c_bytes(0x10, b"main-world-save-data");
    let (w0_new_bytes, _, _) = sv2c_bytes(0x55, b"brand-new-world-in-slot-0");
    let w0_path = f.remote.join("world0.ksd");
    f.put(&w0_path, &w0_bytes);
    f.put(&f.remote.join("global.ksd"), b"global-keep");
    f.put(&f.remote.join("user_settings.json"), b"{\"fov\":90}");
    // Kiln world sidecars across all 4 client roots
    let kiln_worlds = f.install.path.join(format!("kiln/data/worlds/{w0_guid}/manifests/7.json"));
    let kiln_wt = f.install.path.join(format!("kiln/data/worldtables/worlds/{w0_guid}.json"));
    let kiln_regions = f.install.path.join(format!("kiln/data/kiln.build/regions/{w0_guid}.json"));
    let kiln_terrain = f.install.path.join(format!("kiln/data/kiln.terrain/{w0_guid}/mod-a.json"));
    f.put(&kiln_worlds, b"{\"gen\":7}");
    f.put(&kiln_wt, b"{\"materials\":{}}");
    f.put(&kiln_regions, b"{\"chunks\":[1,2,3]}");
    f.put(&kiln_terrain, b"{\"plans\":[]}");

    let slots = archive::list_slots_in(&f.install, &f.save_dirs()).unwrap();
    assert_eq!(slots.len(), 1);
    assert_eq!(slots[0].kind, ArchiveKind::World);
    assert_eq!(slots[0].format, SlotFormat::Ksd);
    assert_eq!(slots[0].slot_key, "world0");
    assert_eq!(slots[0].slot_index, Some(0));
    assert!(slots[0].steam_cloud);
    assert!(slots[0].has_kiln_data);
    assert_eq!(slots[0].kiln_data_files, 4);
    assert_eq!(slots[0].entity_guid.as_deref(), Some(w0_guid.as_str()));

    // Refused while game is running
    let err = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), w0_path.to_str().unwrap(),
        "Main World", Some("before freeing"), true, &|| Ok(true),
    ).unwrap_err();
    assert_eq!(err.code, ErrorCode::GameRunning);
    assert!(w0_path.is_file(), "game-running refusal must not touch active save");

    // Archive & free slot while game is stopped
    let res = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), w0_path.to_str().unwrap(),
        "Main World", Some("before freeing"), true, &|| Ok(false),
    ).unwrap();
    assert!(res.steam_cloud_warning, "Steam Cloud save must report warning");
    assert!(res.archive.freed_slot);
    assert!(res.archive.has_kiln_data);
    assert_eq!(res.archive.files, 5); // world0.ksd + 4 kiln sidecars
    assert_eq!(res.freed_files, vec!["world0.ksd"]);
    assert!(!w0_path.exists(), "world0.ksd must be removed after verified archive");
    assert!(f.remote.join("global.ksd").is_file(), "global.ksd must stay");
    assert!(f.remote.join("user_settings.json").is_file(), "user_settings.json must stay");

    // Independent archive verification succeeds
    let manifest = archive::verify_archive(&f.dirs, &f.install, &res.archive.id).unwrap();
    assert_eq!(manifest.entries.len(), 5);

    // Put a brand new world into slot 0 AND delete the Kiln sidecars to verify full restore
    f.put(&w0_path, &w0_new_bytes);
    std::fs::remove_file(&kiln_worlds).unwrap();
    std::fs::remove_file(&kiln_wt).unwrap();
    std::fs::remove_file(&kiln_regions).unwrap();
    std::fs::remove_file(&kiln_terrain).unwrap();

    // Slot options show slot 0 occupied, slot 1 recommended free
    let opts = archive::slot_options_in(&f.dirs, &f.install, &f.save_dirs(), &res.archive.id).unwrap();
    assert_eq!(opts.len(), 10);
    assert!(opts[0].occupied && opts[0].is_original);
    assert!(!opts[1].occupied && opts[1].recommended);

    // Explicitly targeting occupied slot 0 with allow_overwrite=false is REFUSED
    let conflict = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, Some("world0"), false, &|| Ok(false),
    ).unwrap_err();
    assert_eq!(conflict.code, ErrorCode::Conflict);
    assert_eq!(std::fs::read(&w0_path).unwrap(), w0_new_bytes);

    // Game-running refusal on restore
    let running = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, None, false, &|| Ok(true),
    ).unwrap_err();
    assert_eq!(running.code, ErrorCode::GameRunning);

    // Auto-pick free slot restores into world1.ksd (remapped!) + restores Kiln world sidecars
    let restored = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, None, false, &|| Ok(false),
    ).unwrap();
    assert_eq!(restored.restored_slot, "world1");
    assert!(restored.steam_cloud_warning);
    assert_eq!(std::fs::read(f.remote.join("world1.ksd")).unwrap(), w0_bytes);
    assert_eq!(std::fs::read(&w0_path).unwrap(), w0_new_bytes, "occupied world0 untouched");
    assert_eq!(std::fs::read(&kiln_worlds).unwrap(), b"{\"gen\":7}");
    assert_eq!(std::fs::read(&kiln_wt).unwrap(), b"{\"materials\":{}}");
    assert_eq!(std::fs::read(&kiln_regions).unwrap(), b"{\"chunks\":[1,2,3]}");
    assert_eq!(std::fs::read(&kiln_terrain).unwrap(), b"{\"plans\":[]}");

    // Explicit overwrite of occupied world0 creates pre-restore backup first
    let overwritten = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, Some("world0"), true, &|| Ok(false),
    ).unwrap();
    assert_eq!(overwritten.restored_slot, "world0");
    assert!(overwritten.backup_id.is_some(), "overwriting an occupied slot must make a safety backup first");
    assert_eq!(std::fs::read(&w0_path).unwrap(), w0_bytes);

    // Tampered archive is refused BEFORE touching live saves
    let arch_file = archive::archive_dir(&f.dirs, &f.install, &res.archive.id)
        .unwrap()
        .join("steam-12345678/world0.ksd");
    f.put(&arch_file, b"tampered!");
    let hash_err = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, Some("world2"), false, &|| Ok(false),
    ).unwrap_err();
    assert_eq!(hash_err.code, ErrorCode::HashMismatch);
    assert!(!f.remote.join("world2.ksd").exists());

    // Delete archive cleanly
    archive::delete_archive(&f.dirs, &f.install, &res.archive.id).unwrap();
    assert!(archive::list_archives(&f.dirs, &f.install).unwrap().is_empty());
}

#[test]
fn archive_free_and_restore_ksd_character_with_sidecar_and_slot_remapping() {
    let f = Fixture::new("ksd-char");
    let (c0_bytes, _, c0_compact) = sv2c_bytes(0x30, b"hero-aldric-save");
    let c0_path = f.local.join("0/character0.ksd");
    let sidecar = f.install.path.join(format!("kiln/data/characters/{c0_compact}.json"));
    f.put(&c0_path, &c0_bytes);
    f.put(&sidecar, b"{\"format\":1,\"revision\":3}");

    let res = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), c0_path.to_str().unwrap(),
        "Aldric", None, true, &|| Ok(false),
    ).unwrap();
    assert!(!res.steam_cloud_warning, "local save should not flag Steam Cloud");
    assert_eq!(res.archive.kind, ArchiveKind::Character);
    assert!(res.archive.has_kiln_data);
    assert!(!c0_path.exists());

    // Remove sidecar, restore into slot 4 (character4.ksd)
    std::fs::remove_file(&sidecar).unwrap();
    let restored = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, Some("character4"), false, &|| Ok(false),
    ).unwrap();
    assert_eq!(restored.restored_slot, "character4");
    assert_eq!(std::fs::read(f.local.join("0/character4.ksd")).unwrap(), c0_bytes);
    assert_eq!(std::fs::read(&sidecar).unwrap(), b"{\"format\":1,\"revision\":3}");
}

#[test]
fn legacy_hex_world_groups_siblings_frees_all_and_remaps_slot_prefix() {
    let f = Fixture::new("legacy-hex");
    let slot0 = LEGACY_WORLD_SLOTS[0]; // 3ad85aea
    let slot1 = LEGACY_WORLD_SLOTS[1]; // 3bd85c7d
    let p_main = f.remote.join(slot0);
    f.put(&p_main, b"legacy-world-main");
    f.put(&f.remote.join(format!("{slot0}_info")), b"legacy-info");
    f.put(&f.remote.join(format!("{slot0}-index")), b"{\"latest\":1}");
    f.put(&f.remote.join(format!("{slot0}-1")), b"legacy-rolling-1");
    f.put(&f.remote.join(format!("{slot0}_info-index")), b"{\"latest\":0}");
    f.put(&f.install.path.join(format!("kiln/data/worlds/{slot0}/7/world.json")), b"{\"k\":1}");

    let slots = archive::list_slots_in(&f.install, &f.save_dirs()).unwrap();
    assert_eq!(slots.len(), 1, "all sibling files of {slot0} must group into one logical slot: {slots:?}");
    assert_eq!(slots[0].format, SlotFormat::LegacyHex);
    assert_eq!(slots[0].file_count, 5);
    assert_eq!(slots[0].slot_index, Some(0));

    let res = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), p_main.to_str().unwrap(),
        "Legacy Main", None, true, &|| Ok(false),
    ).unwrap();
    assert_eq!(res.freed_files.len(), 5);
    for name in [
        slot0.to_string(),
        format!("{slot0}_info"),
        format!("{slot0}-index"),
        format!("{slot0}-1"),
        format!("{slot0}_info-index"),
    ] {
        assert!(!f.remote.join(&name).exists(), "{name} should be removed on free slot");
    }

    // Restore into slot 2 (3bd85c7d) — all 5 sibling files + Kiln legacy sidecar must remap!
    let restored = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, Some(slot1), false, &|| Ok(false),
    ).unwrap();
    assert_eq!(restored.restored_slot, slot1);
    assert_eq!(std::fs::read(f.remote.join(slot1)).unwrap(), b"legacy-world-main");
    assert_eq!(std::fs::read(f.remote.join(format!("{slot1}_info"))).unwrap(), b"legacy-info");
    assert_eq!(std::fs::read(f.remote.join(format!("{slot1}-index"))).unwrap(), b"{\"latest\":1}");
    assert_eq!(std::fs::read(f.remote.join(format!("{slot1}-1"))).unwrap(), b"legacy-rolling-1");
    assert_eq!(std::fs::read(f.remote.join(format!("{slot1}_info-index"))).unwrap(), b"{\"latest\":0}");
    assert_eq!(
        std::fs::read(f.install.path.join(format!("kiln/data/worlds/{slot1}/7/world.json"))).unwrap(),
        b"{\"k\":1}"
    );
}

#[test]
fn per_profile_isolated_saves_default_off_seed_swap_and_preserve_settings() {
    let f = Fixture::new("prof-swap");
    let regular = profile::create(&f.dirs, "Regular", None).unwrap();
    let creative = profile::create(&f.dirs, "Creative", None).unwrap();
    assert!(!regular.isolated_saves, "existing/new profiles must default to shared saves (OFF)");
    assert!(!creative.isolated_saves);

    let (shared_w, shared_guid, _) = sv2c_bytes(0x01, b"shared-survival-world");
    let (creative_w, creative_guid, _) = sv2c_bytes(0x02, b"creative-build-world");
    f.put(&f.remote.join("world0.ksd"), &shared_w);
    f.put(&f.remote.join("global.ksd"), b"global-stays-shared");
    f.put(&f.remote.join("user_settings.json"), b"{\"graphics\":2}");
    f.put(&f.install.path.join(format!("kiln/data/worlds/{shared_guid}/m.json")), b"shared-kiln-data");

    // Switching between two shared profiles is a fast no-op (no swap, no backup)
    let noop = profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(), &SaveOwner::Shared, &|| Ok(false),
    ).unwrap();
    assert!(!noop.swapped);
    assert!(saves::backups(&f.dirs, &f.install).unwrap().is_empty());

    // Activate creative first (still shared)
    profile::activate(&f.dirs, &creative.id, &f.install).unwrap();

    // Refuses enabling isolation while game is running on active profile
    let running_err = profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::Empty), &|| Ok(true),
    ).unwrap_err();
    assert_eq!(running_err.code, ErrorCode::GameRunning);
    assert!(!profile::get(&f.dirs, &creative.id).unwrap().isolated_saves);
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), shared_w);

    // Enable isolation on active Creative with SeedMode::Empty:
    // stashes Shared safely, makes a safety backup, clears worlds/kiln-sidecars, preserves global.ksd & user_settings.json!
    let enabled = profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::Empty), &|| Ok(false),
    ).unwrap();
    assert!(enabled.profile.isolated_saves);
    assert!(enabled.backup_id.is_some());
    assert!(enabled.steam_cloud_warning);
    assert!(!f.remote.join("world0.ksd").exists(), "fresh isolated profile starts with empty worlds");
    assert!(!f.install.path.join(format!("kiln/data/worlds/{shared_guid}/m.json")).exists());
    assert_eq!(std::fs::read(f.remote.join("global.ksd")).unwrap(), b"global-stays-shared");
    assert_eq!(std::fs::read(f.remote.join("user_settings.json")).unwrap(), b"{\"graphics\":2}");

    // Player creates a Creative world + Kiln sidecar
    f.put(&f.remote.join("world0.ksd"), &creative_w);
    f.put(&f.install.path.join(format!("kiln/data/worlds/{creative_guid}/m.json")), b"creative-kiln-data");

    // Refuses swapping while game is running
    let run_swap = profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(), &SaveOwner::Shared, &|| Ok(true),
    ).unwrap_err();
    assert_eq!(run_swap.code, ErrorCode::GameRunning);
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), creative_w);

    // Switch back to Shared (Regular): Creative stashed, Shared restored, pre-swap backup recorded with ProfileSwap reason!
    let to_shared = profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(), &SaveOwner::Shared, &|| Ok(false),
    ).unwrap();
    assert!(to_shared.swapped);
    assert!(to_shared.backup_id.is_some());
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), shared_w);
    assert_eq!(std::fs::read(f.install.path.join(format!("kiln/data/worlds/{shared_guid}/m.json"))).unwrap(), b"shared-kiln-data");
    assert!(!f.install.path.join(format!("kiln/data/worlds/{creative_guid}/m.json")).exists());
    let bks = saves::backups(&f.dirs, &f.install).unwrap();
    assert!(bks.iter().any(|b| b.reason == BackupReason::ProfileSwap));

    // Switch back to Creative: Creative's world & sidecar come back byte-for-byte!
    let to_creative = profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(),
        &SaveOwner::Profile { profile_id: creative.id.clone() }, &|| Ok(false),
    ).unwrap();
    assert!(to_creative.swapped);
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), creative_w);
    assert_eq!(std::fs::read(f.install.path.join(format!("kiln/data/worlds/{creative_guid}/m.json"))).unwrap(), b"creative-kiln-data");

    // Disable isolation on active Creative -> stashes Creative (never deletes!), restores Shared!
    let disabled = profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), false, None, &|| Ok(false),
    ).unwrap();
    assert!(!disabled.profile.isolated_saves);
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), shared_w);

    // Re-enable with KeepExisting -> brings Creative's stashed world back!
    let reenabled = profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::KeepExisting), &|| Ok(false),
    ).unwrap();
    assert!(reenabled.profile.isolated_saves);
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), creative_w);

    // Play-once for a profile with a different save owner is refused
    let once_err = profile::write_once(&f.dirs, &regular.id, &f.install).unwrap_err();
    assert_eq!(once_err.code, ErrorCode::Unsupported);

    // Deleting a profile whose saves are currently live is refused
    let del_err = profile::delete(&f.dirs, &creative.id).unwrap_err();
    assert_eq!(del_err.code, ErrorCode::Conflict);
}

#[test]
fn per_profile_swap_crash_recovery_restores_all_saves_from_journal() {
    let f = Fixture::new("crash-rec");
    let creative = profile::create(&f.dirs, "Creative", None).unwrap();
    let (shared_w, shared_guid, _) = sv2c_bytes(0x0a, b"precious-shared-world");
    let (creative_w, _, _) = sv2c_bytes(0x0b, b"creative-world");
    f.put(&f.remote.join("world0.ksd"), &shared_w);
    f.put(&f.install.path.join(format!("kiln/data/worlds/{shared_guid}/m.json")), b"precious-sidecar");

    // Enable isolation on inactive Creative with CopyCurrent, then overwrite its stash via a normal round trip
    profile::activate(&f.dirs, &creative.id, &f.install).unwrap();
    profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::Empty), &|| Ok(false),
    ).unwrap();
    f.put(&f.remote.join("world0.ksd"), &creative_w);
    // Switch back to Shared so BOTH stashes exist and verified on disk:
    // Shared is live, Creative is stashed in profiles/creative/saves/<gameId>.
    profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(), &SaveOwner::Shared, &|| Ok(false),
    ).unwrap();
    // Stash Shared cleanly via one more switch to Creative, then back, wait — let's capture the real shared stash!
    profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(),
        &SaveOwner::Profile { profile_id: creative.id.clone() }, &|| Ok(false),
    ).unwrap();
    // Now Creative is live, Shared is stashed in backups/save-sets/<gameId>/shared,
    // and profile.json points to creative.
    // Simulate a hard crash mid-swap from Shared -> Creative where half the live files were deleted/corrupted
    // AND a Swapping journal was left on disk!
    let shared_stash = f.dirs.backups().join("save-sets").join(&f.install.id).join("shared");
    let creative_stash = f.dirs.profile(&creative.id).join("saves").join(&f.install.id);
    assert!(shared_stash.join("set.json").is_file());
    assert!(creative_stash.join("set.json").is_file());

    // Corrupt live save folder as if killed mid-swap (world0.ksd deleted, stray .kiln-tmp left)
    std::fs::remove_file(f.remote.join("world0.ksd")).unwrap();
    f.put(&f.remote.join(".kiln-swap-deadbeef-0.kiln-tmp"), b"half-written");

    // Write an interrupted Swapping journal (from: Shared, to: Creative)
    // Make profile.json point to a shared profile so recovery rolls back cleanly to Shared!
    let regular = profile::create(&f.dirs, "Regular", None).unwrap();
    // Write profile.json pointing to regular without running swap
    let pj = f.install.path.join("kiln/profile.json");
    let mut pf: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&pj).unwrap()).unwrap();
    pf["id"] = serde_json::Value::String(regular.id.clone());
    std::fs::write(&pj, serde_json::to_string_pretty(&pf).unwrap()).unwrap();

    let journal = SwapJournal {
        format: 1,
        game_id: f.install.id.clone(),
        from: SaveOwner::Shared,
        to: SaveOwner::Profile { profile_id: creative.id.clone() },
        from_stash_dir: shared_stash.display().to_string(),
        to_stash_dir: creative_stash.display().to_string(),
        backup_id: "safety-bk".into(),
        phase: SwapPhase::Swapping,
        started: "2026-12-08T00:00:00Z".into(),
        played_backup_id: None,
    };
    let jp = profile_saves::journal_path(&f.dirs, &f.install.id);
    f.put(&jp, serde_json::to_string_pretty(&journal).unwrap().as_bytes());

    // While game is running, status reports pending_recovery without mutating live saves
    let st_running = profile_saves::status_in(&f.dirs, &f.install, &f.save_dirs(), &|| Ok(true)).unwrap();
    assert!(st_running.pending_recovery);
    assert!(jp.is_file());

    // On next open (game stopped), recovery restores Shared completely & cleans up .kiln-tmp and journal!
    let note = profile_saves::recover_pending_in(&f.dirs, &f.install, &f.save_dirs(), &|| Ok(false))
        .unwrap()
        .expect("must return recovery note");
    assert!(!note.is_empty());
    assert!(!jp.exists(), "journal must be cleared after recovery");
    assert!(!f.remote.join(".kiln-swap-deadbeef-0.kiln-tmp").exists(), "stray swap temp must be cleaned");
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), shared_w);
    assert_eq!(
        std::fs::read(f.install.path.join(format!("kiln/data/worlds/{shared_guid}/m.json"))).unwrap(),
        b"precious-sidecar"
    );
    let st_after = profile_saves::status_in(&f.dirs, &f.install, &f.save_dirs(), &|| Ok(false)).unwrap();
    assert!(!st_after.pending_recovery);
    assert_eq!(st_after.live_owner, SaveOwner::Shared);
}

#[test]
fn legacy_characters_archive_free_and_restore_and_full_world_slots_refuse_autopick() {
    let f = Fixture::new("legacy-chars-full");
    let chars = f.remote.join("characters");
    f.put(&chars, b"legacy-chars-main");
    f.put(&f.remote.join("characters-index"), b"{\"latest\":1}");
    f.put(&f.remote.join("characters-1"), b"legacy-chars-1");

    let res = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), chars.to_str().unwrap(),
        "Legacy Characters", None, true, &|| Ok(false),
    ).unwrap();
    assert_eq!((res.archive.kind, res.archive.slot_format), (ArchiveKind::Character, SlotFormat::LegacyCharacters));
    assert_eq!(res.freed_files.len(), 3);
    assert!(!chars.exists());
    assert!(!f.remote.join("characters-index").exists());
    assert!(!f.remote.join("characters-1").exists());

    let restored = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, None, false, &|| Ok(false),
    ).unwrap();
    assert_eq!(restored.restored_slot, "characters");
    assert_eq!(std::fs::read(&chars).unwrap(), b"legacy-chars-main");
    assert_eq!(std::fs::read(f.remote.join("characters-index")).unwrap(), b"{\"latest\":1}");
    assert_eq!(std::fs::read(f.remote.join("characters-1")).unwrap(), b"legacy-chars-1");

    // Fill all 10 .ksd world slots and archive slot 0 without freeing -> auto-pick restore must return Conflict
    for i in 0..10 {
        let (bytes, _, _) = sv2c_bytes(0x60 + i as u8, format!("world-{i}").as_bytes());
        f.put(&f.remote.join(format!("world{i}.ksd")), &bytes);
    }
    let w_arch = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), f.remote.join("world0.ksd").to_str().unwrap(),
        "Full Test", None, false, &|| Ok(false),
    ).unwrap();
    let full_err = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &w_arch.archive.id, None, false, &|| Ok(false),
    ).unwrap_err();
    assert_eq!(full_err.code, ErrorCode::Conflict);
}

#[test]
fn copy_current_isolation_forks_shared_saves_and_committed_journal_recovers_cleanly() {
    let f = Fixture::new("copy-current-committed");
    let creative = profile::create(&f.dirs, "Creative", None).unwrap();
    profile::activate(&f.dirs, &creative.id, &f.install).unwrap();

    let (orig_w, _, _) = sv2c_bytes(0x70, b"shared-base-world");
    let (forked_w, _, _) = sv2c_bytes(0x71, b"creative-forked-changes");
    f.put(&f.remote.join("world0.ksd"), &orig_w);

    // Inactive profile with CopyCurrent while game is running must also refuse (never snapshot mid-write)
    let inactive = profile::create(&f.dirs, "Mod Testing", None).unwrap();
    let run_err = profile_saves::set_profile_isolation_in(
        &f.dirs, &inactive.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::CopyCurrent), &|| Ok(true),
    ).unwrap_err();
    assert_eq!(run_err.code, ErrorCode::GameRunning);

    // Enable isolation on active Creative with CopyCurrent
    let res = profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
    ).unwrap();
    assert!(res.profile.isolated_saves);
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), orig_w);

    // Modify Creative's world, then switch to Shared: Shared still has the pre-fork world!
    f.put(&f.remote.join("world0.ksd"), &forked_w);
    profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(), &SaveOwner::Shared, &|| Ok(false),
    ).unwrap();
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), orig_w);

    // Write a stale Committed journal pointing to Shared and verify recovery cleans it cleanly
    let jp = profile_saves::journal_path(&f.dirs, &f.install.id);
    let committed = SwapJournal {
        format: 1,
        game_id: f.install.id.clone(),
        from: SaveOwner::Profile { profile_id: creative.id.clone() },
        to: SaveOwner::Shared,
        from_stash_dir: String::new(),
        to_stash_dir: String::new(),
        backup_id: "bk-committed".into(),
        phase: SwapPhase::Committed,
        started: "2026-12-08T00:00:00Z".into(),
        played_backup_id: None,
    };
    f.put(&jp, serde_json::to_string_pretty(&committed).unwrap().as_bytes());
    let note = profile_saves::recover_pending_in(&f.dirs, &f.install, &f.save_dirs(), &|| Ok(false))
        .unwrap()
        .expect("committed journal note");
    assert!(note.contains("bk-committed"));
    assert!(!jp.exists());
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), orig_w);
}

#[test]
fn profile_save_preserves_isolated_saves_and_no_game_copy_refuses() {
    let f = Fixture::new("save-preserve-and-nogame-copy");
    let creative = profile::create(&f.dirs, "Creative", None).unwrap();

    // CopyCurrent without a game install must refuse rather than silently skipping the copy.
    let no_game_copy = profile_saves::set_profile_isolation(
        &f.dirs, &creative.id, None, true, Some(SeedMode::CopyCurrent),
    ).unwrap_err();
    assert_eq!(no_game_copy.code, ErrorCode::InvalidArgument);

    profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::Empty), &|| Ok(false),
    ).unwrap();

    // Verify profile::save preserves stored isolated_saves if caller passes false (e.g. partial client).
    let mut creative_loaded = profile::get(&f.dirs, &creative.id).unwrap();
    assert!(creative_loaded.isolated_saves);
    creative_loaded.isolated_saves = false;
    creative_loaded.notes = "updated notes".into();
    let saved_back = profile::save(&f.dirs, &creative_loaded).unwrap();
    assert!(saved_back.isolated_saves, "profile::save must preserve isolated_saves flag");
}

#[test]
fn cross_dir_restore_from_local_subdir_to_flat_steam_dir_detects_occupancy() {
    let f = Fixture::new("cross-dir-subdir");
    let (c0_local, _, _) = sv2c_bytes(0x41, b"local-character-0");
    let (c0_steam, _, _) = sv2c_bytes(0x42, b"steam-character-0");
    let local_c0 = f.local.join("0/character0.ksd");
    f.put(&local_c0, &c0_local);
    f.put(&f.remote.join("character0.ksd"), &c0_steam);

    let local_only = vec![SaveDir {
        label: "local".into(),
        path: f.local.clone(),
        steam_id: None,
        recursive: true,
    }];
    let arch = archive::archive_slot_in(
        &f.dirs, &f.install, &local_only, local_c0.to_str().unwrap(), "Local Char", None, false, &|| Ok(false),
    ).unwrap();

    // Now restore when only flat steam-12345678 exists: character0 MUST show occupied and auto-pick character1 at top level!
    let steam_only = vec![SaveDir {
        label: "steam-12345678".into(),
        path: f.remote.clone(),
        steam_id: Some("12345678".into()),
        recursive: false,
    }];
    let opts = archive::slot_options_in(&f.dirs, &f.install, &steam_only, &arch.archive.id).unwrap();
    assert!(opts[0].occupied, "character0 in flat steam dir MUST be marked occupied");
    assert!(!opts[1].occupied && opts[1].recommended, "character1 must be recommended");

    let restored = archive::restore_archive_in(
        &f.dirs, &f.install, &steam_only, &arch.archive.id, None, false, &|| Ok(false),
    ).unwrap();
    assert_eq!(restored.restored_slot, "character1");
    assert_eq!(std::fs::read(f.remote.join("character1.ksd")).unwrap(), c0_local);
    assert!(!f.remote.join("0").exists(), "flat non-recursive steam dir must not get a 0/ subdir");
    assert_eq!(std::fs::read(f.remote.join("character0.ksd")).unwrap(), c0_steam);
}

#[test]
fn pending_journal_blocks_delete_and_recovers_after_data_folder_move_and_tampered_manifests_fail() {
    let f = Fixture::new("sec-move-delete");
    let creative = profile::create(&f.dirs, "Creative", None).unwrap();
    let regular = profile::create(&f.dirs, "Regular", None).unwrap();
    profile::activate(&f.dirs, &regular.id, &f.install).unwrap();

    let (shared_w, _, _) = sv2c_bytes(0x51, b"shared-safe-world");
    f.put(&f.remote.join("world0.ksd"), &shared_w);
    f.put(&f.remote.join("user_settings.json"), b"{\"keep\":\"settings\"}");

    // Seed creative stash & regular archive
    profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::Empty), &|| Ok(false),
    ).unwrap();
    let arch = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), f.remote.join("world0.ksd").to_str().unwrap(),
        "Safe World", None, false, &|| Ok(false),
    ).unwrap();

    // 1. Tampered archive trying to overwrite user_settings.json under role="slot" when originalSlot==targetSlot must fail!
    let arch_dir = archive::archive_dir(&f.dirs, &f.install, &arch.archive.id).unwrap();
    let mut m: archive::ArchiveManifest = serde_json::from_str(&std::fs::read_to_string(arch_dir.join("archive.json")).unwrap()).unwrap();
    f.put(&arch_dir.join("steam-12345678/user_settings.json"), b"EVIL");
    m.entries[0].rel = "user_settings.json".into();
    m.entries[0].size = 4;
    m.entries[0].sha256 = kiln_manage::hash::sha256_hex(b"EVIL");
    let row = format!("{}|{}|{}|{}|{}\n", m.entries[0].role, m.entries[0].dir, m.entries[0].rel, m.entries[0].size, m.entries[0].sha256);
    m.archive.manifest_sha256 = kiln_manage::hash::sha256_hex(row.as_bytes());
    f.put(&arch_dir.join("archive.json"), serde_json::to_string_pretty(&m).unwrap().as_bytes());
    let tamper_err = archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &arch.archive.id, Some("world0"), true, &|| Ok(false),
    ).unwrap_err();
    assert_eq!(tamper_err.code, ErrorCode::Schema);
    assert_eq!(std::fs::read(f.remote.join("user_settings.json")).unwrap(), b"{\"keep\":\"settings\"}");

    // 2. Deleting inactive isolated profile moves its saves stash to backups/profiles/, and recreating is clean
    let inactive = profile::create(&f.dirs, "TempIso", None).unwrap();
    profile_saves::set_profile_isolation_in(
        &f.dirs, &inactive.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
    ).unwrap();
    assert!(f.dirs.profile(&inactive.id).join("saves").join(&f.install.id).join("set.json").is_file());
    profile::delete(&f.dirs, &inactive.id).unwrap();
    assert!(!f.dirs.profile(&inactive.id).exists());
    let backed_profiles: Vec<_> = std::fs::read_dir(f.dirs.backups().join("profiles")).unwrap().flatten().collect();
    assert!(backed_profiles.iter().any(|e| e.path().join("saves").join(&f.install.id).join("set.json").is_file()));

    // 3. Pending swap journal blocks profile::delete for referenced profiles AND recovers using current data root after move
    // First populate shared stash on disk via a round-trip swap.
    profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(), &SaveOwner::Profile { profile_id: creative.id.clone() }, &|| Ok(false),
    ).unwrap();
    profile_saves::sync_for_owner_in(
        &f.dirs, &f.install, &f.save_dirs(), &SaveOwner::Shared, &|| Ok(false),
    ).unwrap();
    let jp = profile_saves::journal_path(&f.dirs, &f.install.id);
    let evil_journal = SwapJournal {
        format: 1,
        game_id: f.install.id.clone(),
        from: SaveOwner::Shared,
        to: SaveOwner::Profile { profile_id: creative.id.clone() },
        from_stash_dir: "/nonexistent/old-data-root/backups/save-sets/shared".into(),
        to_stash_dir: "/nonexistent/old-data-root/profiles/creative/saves".into(),
        backup_id: "moved-bk".into(),
        phase: SwapPhase::Swapping,
        started: "2026-12-08T00:00:00Z".into(),
        played_backup_id: None,
    };
    f.put(&jp, serde_json::to_string_pretty(&evil_journal).unwrap().as_bytes());
    let del_blocked = profile::delete(&f.dirs, &creative.id).unwrap_err();
    assert_eq!(del_blocked.code, ErrorCode::Conflict, "pending journal referencing creative must block profile::delete");

    // Simulate moved data folder recovery: even though journal's stored stash paths point to /nonexistent/old-data-root,
    // recover_pending_in must resolve stashes from f.dirs!
    std::fs::remove_file(f.remote.join("world0.ksd")).unwrap();
    let rec = profile_saves::recover_pending_in(&f.dirs, &f.install, &f.save_dirs(), &|| Ok(false)).unwrap();
    assert!(rec.is_some());
    assert_eq!(std::fs::read(f.remote.join("world0.ksd")).unwrap(), shared_w);
}

#[test]
fn data_folder_move_preserves_save_archives_and_profile_saves() {
    use kiln_manage::data_folder::{self as df, Facts};
    use kiln_manage::data_folder_move::{self as dfm, MoveOptions};
    use kiln_manage::paths::DataEnv;
    use kiln_manage::task::NoProgress;

    let f = Fixture::new("df-move");
    let default_root = f.root.join("default-data");
    let moved_root = f.root.join("moved-data");
    let env = DataEnv {
        windows: cfg!(windows),
        home: Some(f.root.join("home").into_os_string()),
        xdg_data_home: Some(f.root.join("xdg").into_os_string()),
        local_app_data: Some(f.root.join("localappdata").into_os_string()),
        ..Default::default()
    };
    // Put data in default_root ($XDG_DATA_HOME/kiln)
    let def_dirs = DataDirs::at(env.default_root().unwrap());
    std::fs::create_dir_all(&def_dirs.root).unwrap();
    let creative = profile::create(&def_dirs, "Creative", None).unwrap();
    let (shared_w, _, _) = sv2c_bytes(0x61, b"df-move-world");
    let w0 = f.local.join("0/world0.ksd");
    f.put(&w0, &shared_w);
    let saves = vec![SaveDir { label: "local".into(), path: f.local.clone(), steam_id: None, recursive: true }];
    let arch = archive::archive_slot_in(
        &def_dirs, &f.install, &saves, w0.to_str().unwrap(), "Moved Archive", None, false, &|| Ok(false),
    ).unwrap();
    profile_saves::set_profile_isolation_in(
        &def_dirs, &creative.id, Some((&f.install, &saves)), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
    ).unwrap();
    // Create a settings.json so data_folder_move counts() sees settings
    f.put(&def_dirs.settings(), b"{\"savesKeep\":10}\n");
    let _ = default_root;

    let located = env.locate().unwrap();
    let inv = df::inventory(&located.dirs.root, &env).unwrap();
    assert!(inv.known.iter().any(|k| k.name == "backups") && inv.known.iter().any(|k| k.name == "profiles"));
    let facts = Facts { same_volume: Some(true), hard_links: false, ..Facts::all_clear() };
    let res = dfm::move_to(&located, &env, &moved_root, &facts, None, &MoveOptions::default(), &mut NoProgress).unwrap();
    assert!(res.cleanup.as_ref().is_some_and(|c| c.done));

    let new_dirs = env.locate().unwrap().dirs;
    assert_eq!(new_dirs.root, moved_root);
    let archives = archive::list_archives(&new_dirs, &f.install).unwrap();
    assert_eq!(archives.len(), 1);
    assert_eq!(archives[0].id, arch.archive.id);
    assert!(archive::verify_archive(&new_dirs, &f.install, &arch.archive.id).is_ok());
    assert!(profile_saves::stash_dir(&new_dirs, &f.install.id, &SaveOwner::Profile { profile_id: creative.id }).join("set.json").is_file());
}

/// The item values that travel with a character (`Persist.Carried`) are part of its record: a backup holds them and a
/// restore puts that moment's back. A backup from before 1.0.0 has none and leaves the ones that are there now.
#[test]
fn a_backup_holds_the_item_values_of_characters_and_an_older_one_leaves_those_of_now() {
    let f = Fixture::new("carried-backup");
    let (c0, _, compact) = sv2c_bytes(0x40, b"hero");
    let items = f.install.path.join(format!("kiln/data/characters/items/{compact}.json"));
    f.put(&f.remote.join("character0.ksd"), &c0);
    f.put(&f.install.path.join(format!("kiln/data/characters/{compact}.json")), b"record");

    let older = saves::backup_before_start(&f.dirs, &f.install, &f.save_dirs(), Some("kms1-a"), None).unwrap();
    f.put(&items, b"kills 3");
    f.put(&items.with_extension("json.prev"), b"kills 2");
    let with = saves::backup_before_start(&f.dirs, &f.install, &f.save_dirs(), Some("kms1-a"), None).unwrap();
    assert_eq!(with.files, older.files + 2);
    f.put(&items, b"kills 9");

    saves::restore_to(&f.dirs, &f.install, &f.save_dirs(), &older.id).unwrap();
    assert_eq!(std::fs::read(&items).unwrap(), b"kills 9", "a backup without item values says nothing about them");
    saves::restore_to(&f.dirs, &f.install, &f.save_dirs(), &with.id).unwrap();
    assert_eq!(std::fs::read(&items).unwrap(), b"kills 3");
    assert_eq!(std::fs::read(items.with_extension("json.prev")).unwrap(), b"kills 2");

    // listed with the save slots: the character's record, not its item values as slots of their own
    let listed: Vec<String> = saves::list_in(&f.save_dirs()).unwrap().into_iter().map(|s| s.file).collect();
    assert_eq!(listed, ["character0.ksd".to_string(), format!("{compact}.json")]);
}

#[test]
fn an_archived_character_brings_its_item_values_back_and_no_other_characters() {
    let f = Fixture::new("carried-archive");
    let (c0, _, compact) = sv2c_bytes(0x48, b"hero");
    let items = f.install.path.join("kiln/data/characters/items");
    f.put(&f.remote.join("character0.ksd"), &c0);
    f.put(&items.join(format!("{compact}.json")), b"kills 3");
    f.put(&items.join(format!("{compact}.json.prev")), b"kills 2");
    f.put(&items.join("ffffffffffffffffffffffffffffffff.json"), b"another character");

    let res = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), f.remote.join("character0.ksd").to_str().unwrap(),
        "Aldric", None, true, &|| Ok(false),
    ).unwrap();
    assert!(res.archive.has_kiln_data);
    let m = archive::verify_archive(&f.dirs, &f.install, &res.archive.id).unwrap();
    let mut kiln: Vec<&str> = m.entries.iter().filter(|e| e.role == "kiln-characters").map(|e| e.rel.as_str()).collect();
    kiln.sort();
    assert_eq!(kiln, [format!("items/{compact}.json"), format!("items/{compact}.json.prev")]);

    f.put(&items.join(format!("{compact}.json")), b"kills 9");
    archive::restore_archive_in(
        &f.dirs, &f.install, &f.save_dirs(), &res.archive.id, None, true, &|| Ok(false),
    ).unwrap();
    assert_eq!(std::fs::read(items.join(format!("{compact}.json"))).unwrap(), b"kills 3");
    assert_eq!(std::fs::read(items.join("ffffffffffffffffffffffffffffffff.json")).unwrap(), b"another character");
}

#[test]
fn profiles_with_their_own_characters_have_their_own_item_values() {
    let f = Fixture::new("carried-profiles");
    let creative = profile::create(&f.dirs, "Creative", None).unwrap();
    let own = SaveOwner::Profile { profile_id: creative.id.clone() };
    let to = |owner: &SaveOwner| {
        profile_saves::sync_for_owner_in(&f.dirs, &f.install, &f.save_dirs(), owner, &|| Ok(false)).unwrap();
    };
    let (c0, _, compact) = sv2c_bytes(0x50, b"hero");
    let items = f.install.path.join(format!("kiln/data/characters/items/{compact}.json"));
    f.put(&f.remote.join("character0.ksd"), &c0);
    f.put(&items, b"shared: kills 3");
    // the same character in both, each with its own values from here on
    profile_saves::set_profile_isolation_in(
        &f.dirs, &creative.id, Some((&f.install, &f.save_dirs())), true, Some(SeedMode::CopyCurrent), &|| Ok(false),
    ).unwrap();
    to(&own);
    assert_eq!(std::fs::read(&items).unwrap(), b"shared: kills 3");
    f.put(&items, b"creative: kills 50");
    to(&SaveOwner::Shared);
    assert_eq!(std::fs::read(&items).unwrap(), b"shared: kills 3");
    // none in this set: the values of the other one do not stay on the same character
    std::fs::remove_file(&items).unwrap();
    to(&own);
    assert_eq!(std::fs::read(&items).unwrap(), b"creative: kills 50");
    to(&SaveOwner::Shared);
    assert!(!items.exists());
    to(&own);

    // The shared set as a Kiln before 1.0.0 leaves it: no mark, no item values, and the files stayed in the game folder.
    // They may be the only copy of that set's characters' values, so they stay.
    let set = profile_saves::stash_dir(&f.dirs, &f.install.id, &SaveOwner::Shared).join(profile_saves::SET_JSON);
    let mut json: serde_json::Value = serde_json::from_slice(&std::fs::read(&set).unwrap()).unwrap();
    assert_eq!(json.as_object_mut().unwrap().remove("characterItems"), Some(true.into()));
    std::fs::write(&set, serde_json::to_vec_pretty(&json).unwrap()).unwrap();
    to(&SaveOwner::Shared);
    assert_eq!(std::fs::read(&items).unwrap(), b"creative: kills 50");
    assert_eq!(std::fs::read(f.remote.join("character0.ksd")).unwrap(), c0);
}

/// A `world<N>.ksd` whose directory holds the game's `world_metadata` block with `name`.
fn named_world(guid_seed: u8, name: &str) -> Vec<u8> {
    let mut block = b"S2BH\x02\0\0\0\x0b\0\x03\0\0\0".to_vec();
    block.extend([0; 57]);
    block.extend((name.len() as u32).to_le_bytes());
    block.extend(name.as_bytes());
    let mut bytes = sv2c_bytes(guid_seed, &block).0;
    let dir_off = bytes.len() as u32;
    bytes[40..44].copy_from_slice(&(dir_off - 40).to_le_bytes());
    bytes[44..48].copy_from_slice(&1u32.to_le_bytes());
    for word in [20, 14, 48, block.len() as u32, 0] {
        bytes.extend(word.to_le_bytes());
    }
    bytes.extend(b"world_metadata");
    bytes
}

#[test]
fn a_world_goes_by_its_own_name_in_the_list_an_archive_the_slot_picker_and_a_backup() {
    let f = Fixture::new("world-names");
    let w0 = f.remote.join("world0.ksd");
    f.put(&w0, &named_world(0x10, "Mega Citadel"));
    f.put(&f.remote.join("world3.ksd"), &sv2c_bytes(0x20, b"no name in here").0);
    let names = |slots: Vec<archive::LogicalSaveSlot>| {
        slots.into_iter().map(|s| (s.slot_index, s.display_name)).collect::<Vec<_>>()
    };
    assert_eq!(
        names(archive::list_slots_in(&f.install, &f.save_dirs()).unwrap()),
        [(Some(0), Some("Mega Citadel".into())), (Some(3), None)]
    );

    let backup = saves::backup_from(&f.dirs, &f.install, &f.save_dirs(), BackupReason::Manual, None, None).unwrap();
    let kept = archive::archive_slot_in(
        &f.dirs, &f.install, &f.save_dirs(), w0.to_str().unwrap(), "World slot 1", None, true, &|| Ok(false),
    ).unwrap().archive;
    let listed = archive::list_archives(&f.dirs, &f.install).unwrap();
    assert_eq!(listed[0].display_name.as_deref(), Some("Mega Citadel"));
    let json = std::fs::read_to_string(archive::archive_dir(&f.dirs, &f.install, &kept.id).unwrap().join("archive.json")).unwrap();
    assert!(!json.contains("displayName"), "the name is read, never written");

    f.put(&w0, &named_world(0x30, "Winter Farm"));
    let slots = archive::slot_options_in(&f.dirs, &f.install, &f.save_dirs(), &kept.id).unwrap();
    assert_eq!(slots[0].existing_name.as_deref(), Some("Winter Farm"));
    assert_eq!((slots[1].occupied, slots[1].existing_name.clone()), (false, None));
    assert_eq!((slots[3].occupied, slots[3].existing_name.clone()), (true, None));

    // the backup has the world of its day, not the one in the slot now
    let inside = archive::backup_slots(&f.dirs, &f.install, &backup.id).unwrap();
    assert_eq!(
        inside.into_iter().map(|s| (s.slot_index, s.display_name)).collect::<Vec<_>>(),
        [(Some(0), Some("Mega Citadel".into())), (Some(3), None)]
    );
    assert_eq!(archive::backup_slots(&f.dirs, &f.install, "nope").unwrap_err().code, ErrorCode::NotFound);
}
