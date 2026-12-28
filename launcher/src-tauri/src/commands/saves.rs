//! Tauri commands: saves. Names and arguments: docs/kiln/launcher/contracts.md section 9.
//! Save slots, archives, per-profile save isolation, and backups on kiln_manage::saves;
//! destructive slot freeing, restore, and active save swaps refuse while the game runs.

use crate::state::{blocking, dirs};
use kiln_manage::Error;
use kiln_manage::saves::archive::{
    self, ArchiveSlotResult, BackupSlot, LogicalSaveSlot, OldSaveCopies, RestoreArchiveResult, SaveArchive,
    SlotOccupancy,
};
use kiln_manage::saves::profile_saves::{self, ProfileSavesStatus, SeedMode, SetIsolationResult};
use kiln_manage::saves::transfer::{
    self, TransferExportResult, TransferImportResult, TransferInspectResult, TransferScope,
    TransferSummary,
};
use kiln_manage::saves::voxel_envelope::{self, VoxelEnvelopeReport};
use kiln_manage::saves::{self, BackupReason, SaveBackup, SaveSlot};
use std::path::PathBuf;
use tauri::AppHandle;

#[tauri::command]
pub async fn saves_list(game_id: String) -> Result<Vec<SaveSlot>, Error> {
    blocking(move || saves::list(&crate::state::game(&game_id)?)).await
}

#[tauri::command]
pub async fn saves_voxel_envelope(game_id: String) -> Result<VoxelEnvelopeReport, Error> {
    blocking(move || Ok(voxel_envelope::scan_install_in(&crate::state::game(&game_id)?, &crate::state::save_roots()?))).await
}

#[tauri::command]
pub async fn saves_backups(game_id: String) -> Result<Vec<SaveBackup>, Error> {
    blocking(move || saves::backups(&dirs()?, &crate::state::game(&game_id)?)).await
}

#[tauri::command]
pub async fn saves_backup(game_id: String, note: Option<String>, expected_worlds: Option<Vec<String>>) -> Result<SaveBackup, Error> {
    blocking(move || {
        let note = note.as_deref().map(str::trim).filter(|n| !n.is_empty());
        let game = crate::state::game(&game_id)?;
        let roots = crate::state::save_roots()?;
        if let Some(worlds) = expected_worlds {
            crate::state::refuse_running(&game)?;
            return saves::backup_for_voxel_guard(&dirs()?, &game, &roots, note, &worlds);
        }
        saves::backup_from(&dirs()?, &game, &saves::backup_dirs_in(&game, &roots), BackupReason::Manual, note, None)
    })
    .await
}

#[derive(Debug, Clone, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveRestoreResult {
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub world_files_omitted: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub world_files_aside: Vec<String>,
}

#[tauri::command]
pub async fn saves_restore(game_id: String, backup_id: String) -> Result<SaveRestoreResult, Error> {
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        crate::state::refuse_running(&g)?;
        let saves = saves::backup_dirs_in(&g, &crate::state::save_roots()?);
        let outcome = saves::restore_to_outcome(&dirs()?, &g, &saves, &backup_id)?;
        let aside = saves::format_aside_summary(&outcome.world_files_aside);
        if outcome.world_files_omitted || aside.is_some() {
            let mut parts = Vec::new();
            if let Some(where_kept) = aside {
                parts.push(format!("replaced world files kept aside at {where_kept}"));
            }
            if outcome.world_files_omitted {
                parts.push(saves::WORLD_FILES_OMITTED_NOTE.to_string());
            }
            crate::commands::app::launcher_log("saves", &format!("restored backup {backup_id} for {}: {}", g.id, parts.join("; ")));
        }
        Ok(SaveRestoreResult {
            world_files_omitted: outcome.world_files_omitted,
            world_files_aside: outcome.world_files_aside,
        })
    })
    .await
}

#[tauri::command]
pub async fn saves_delete(game_id: String, backup_id: String) -> Result<(), Error> {
    blocking(move || saves::delete(&dirs()?, &crate::state::game(&game_id)?, &backup_id)).await
}

#[tauri::command]
pub async fn saves_slots(game_id: String) -> Result<Vec<LogicalSaveSlot>, Error> {
    blocking(move || archive::list_slots(&crate::state::game(&game_id)?)).await
}

/// The `migrated` folders that hold saves of the old format: no slots, but the player should know they are there.
#[tauri::command]
pub async fn saves_old_copies(game_id: String) -> Result<Vec<OldSaveCopies>, Error> {
    blocking(move || archive::old_copies(&crate::state::game(&game_id)?)).await
}

#[tauri::command]
pub async fn saves_archives(game_id: String) -> Result<Vec<SaveArchive>, Error> {
    blocking(move || archive::list_archives(&dirs()?, &crate::state::game(&game_id)?)).await
}

#[tauri::command]
pub async fn saves_archive(
    game_id: String,
    path: String,
    name: String,
    note: Option<String>,
    free_slot: bool,
) -> Result<ArchiveSlotResult, Error> {
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        if free_slot {
            crate::state::refuse_running(&g)?;
        }
        let res = archive::archive_slot(&dirs()?, &g, &path, &name, note.as_deref(), free_slot)?;
        crate::commands::app::launcher_log(
            "saves",
            &format!(
                "archived {:?} ({}) for {} as {}{}",
                res.archive.name,
                res.archive.original_slot,
                g.id,
                res.archive.id,
                if free_slot { "; slot freed" } else { "" }
            ),
        );
        Ok(res)
    })
    .await
}

#[tauri::command]
pub async fn saves_backup_slots(game_id: String, backup_id: String) -> Result<Vec<BackupSlot>, Error> {
    blocking(move || archive::backup_slots(&dirs()?, &crate::state::game(&game_id)?, &backup_id)).await
}

#[tauri::command]
pub async fn saves_archive_slots(game_id: String, archive_id: String) -> Result<Vec<SlotOccupancy>, Error> {
    blocking(move || archive::slot_options(&dirs()?, &crate::state::game(&game_id)?, &archive_id)).await
}

#[tauri::command]
pub async fn saves_archive_restore(
    game_id: String,
    archive_id: String,
    target_slot: Option<String>,
    allow_overwrite: bool,
) -> Result<RestoreArchiveResult, Error> {
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        crate::state::refuse_running(&g)?;
        let res = archive::restore_archive(&dirs()?, &g, &archive_id, target_slot.as_deref(), allow_overwrite)?;
        let aside = saves::format_aside_summary(&res.world_files_aside);
        crate::commands::app::launcher_log(
            "saves",
            &format!(
                "restored archive {} into {} for {}{}{}",
                res.archive_id,
                res.restored_slot,
                g.id,
                aside.map(|w| format!("; replaced world files kept aside at {w}")).unwrap_or_default(),
                if res.world_files_omitted { format!("; {}", saves::WORLD_FILES_OMITTED_NOTE) } else { String::new() }
            ),
        );
        Ok(res)
    })
    .await
}

#[tauri::command]
pub async fn saves_archive_delete(game_id: String, archive_id: String) -> Result<(), Error> {
    blocking(move || archive::delete_archive(&dirs()?, &crate::state::game(&game_id)?, &archive_id)).await
}

#[tauri::command]
pub async fn saves_profile_status(game_id: String) -> Result<ProfileSavesStatus, Error> {
    blocking(move || {
        let st = profile_saves::status(&dirs()?, &crate::state::game(&game_id)?)?;
        // the page asks again and again, and the launcher's start logged what it recovered
        static LOGGED: std::sync::Mutex<Option<String>> = std::sync::Mutex::new(None);
        if let Some(note) = &st.recovery_note {
            if let Ok(mut logged) = LOGGED.lock() {
                if logged.as_deref() != Some(note.as_str()) {
                    crate::commands::app::launcher_log("saves", note);
                    *logged = Some(note.clone());
                }
            }
        }
        Ok(st)
    })
    .await
}

#[tauri::command]
pub async fn saves_profile_set_isolation(
    app: AppHandle,
    profile_id: String,
    game_id: Option<String>,
    isolated: bool,
    seed_mode: Option<SeedMode>,
) -> Result<SetIsolationResult, Error> {
    let emit_gid = game_id.clone();
    let res = blocking(move || {
        let d = dirs()?;
        let g = game_id.as_deref().map(crate::state::game).transpose()?;
        let res = profile_saves::set_profile_isolation(&d, &profile_id, g.as_ref(), isolated, seed_mode)?;
        crate::commands::app::launcher_log(
            "saves",
            &format!(
                "profile {} isolated_saves={isolated} (seed={seed_mode:?}){}",
                res.profile.id,
                if res.world_files_omitted { format!("; {}", saves::WORLD_FILES_OMITTED_NOTE) } else { String::new() }
            ),
        );
        Ok(res)
    })
    .await?;
    if let Some(gid) = emit_gid {
        crate::commands::profile::emit_status_later(app, gid);
    }
    Ok(res)
}

#[tauri::command]
pub async fn saves_transfer_summary(game_id: String) -> Result<TransferSummary, Error> {
    blocking(move || {
        let d = dirs()?;
        let g = crate::state::game(&game_id)?;
        let roots = crate::state::steam_roots();
        transfer::transfer_summary_with_roots(&d, &g, &roots)
    })
    .await
}

#[tauri::command]
pub async fn saves_export_transfer(
    game_id: String,
    path: String,
    scope: TransferScope,
) -> Result<TransferExportResult, Error> {
    if path.trim().is_empty() {
        return Err(Error::invalid("Choose where to export the save transfer zip."));
    }
    let mut out = PathBuf::from(&path);
    if !out.extension().is_some_and(|e| e.eq_ignore_ascii_case("zip")) {
        out.as_mut_os_string().push(".zip");
    }
    blocking(move || {
        let d = dirs()?;
        let g = crate::state::game(&game_id)?;
        crate::state::refuse_running(&g)?;
        let roots = crate::state::steam_roots();
        let res = transfer::export_transfer_with_roots(&d, &g, &roots, &out, scope)?;
        crate::commands::app::launcher_log(
            "saves",
            &format!(
                "exported {:?} transfer for {} to {} ({} files, {} bytes)",
                res.scope, g.id, res.path, res.files, res.bytes
            ),
        );
        Ok(res)
    })
    .await
}

#[tauri::command]
pub async fn saves_inspect_transfer(game_id: String, path: String) -> Result<TransferInspectResult, Error> {
    if path.trim().is_empty() {
        return Err(Error::invalid("Choose a save transfer .zip file to inspect."));
    }
    blocking(move || {
        let g = crate::state::game(&game_id)?;
        let roots = crate::state::steam_roots();
        transfer::inspect_transfer_with_roots(&g, &roots, std::path::Path::new(&path))
    })
    .await
}

#[tauri::command]
pub async fn saves_import_transfer(
    game_id: String,
    path: String,
    allow_overwrite: bool,
) -> Result<TransferImportResult, Error> {
    if path.trim().is_empty() {
        return Err(Error::invalid("Choose a save transfer .zip file to import."));
    }
    blocking(move || {
        let d = dirs()?;
        let g = crate::state::game(&game_id)?;
        crate::state::refuse_running(&g)?;
        let roots = crate::state::steam_roots();
        let res = transfer::import_transfer_with_roots(
            &d,
            &g,
            &roots,
            std::path::Path::new(&path),
            allow_overwrite,
        )?;
        let aside = saves::format_aside_summary(&res.world_files_aside);
        crate::commands::app::launcher_log(
            "saves",
            &format!(
                "imported {:?} transfer for {} ({} files; overwritten {}; backup={:?}){}{}",
                res.scope,
                g.id,
                res.imported_files,
                res.overwritten_files,
                res.backup_id,
                aside.map(|w| format!("; replaced world files kept aside at {w}")).unwrap_or_default(),
                if res.world_files_omitted { format!("; {}", saves::WORLD_FILES_OMITTED_NOTE) } else { String::new() }
            ),
        );
        Ok(res)
    })
    .await
}
