// SPDX-License-Identifier: MIT
//! Tauri commands: pre-Play memory notice and per-mod memory breakdown (`kiln_manage::memory_notice`).

use crate::state::{blocking, dirs, game, read_settings};
use kiln_manage::Error;
use kiln_manage::game::GameKind;
use kiln_manage::memory_notice::{self, HoldPolicy, LastSessionHealth, MachineMemory, MemoryNotice};

/// Computes the profile's mod memory breakdown and, when a game and previous session peak exist,
/// compares RAM, Windows commit limit, and free video memory against what the PC has free.
#[tauri::command]
pub async fn memory_notice_get(
    game_id: Option<String>,
    profile_id: Option<String>,
) -> Result<MemoryNotice, Error> {
    blocking(move || {
        let d = dirs()?;
        let notices_enabled = read_settings()?.memory_notice;
        if let Some(gid) = game_id.as_deref().filter(|s| !s.is_empty()) {
            let install = game(gid)?;
            return memory_notice::compute_for_game(&d, &install, profile_id.as_deref(), notices_enabled);
        }
        let prof = profile_id.as_deref().filter(|s| !s.is_empty()).map(|id| kiln_manage::profile::get(&d, id)).transpose()?;
        let policy = HoldPolicy::for_kiln_v1(GameKind::Client, false);
        let estimate = memory_notice::estimate_profile(&d, prof.as_ref(), None, policy, None);
        Ok(memory_notice::evaluate(
            GameKind::Client,
            estimate,
            &MachineMemory::default(),
            None,
            &LastSessionHealth::default(),
            None,
            notices_enabled,
        ))
    })
    .await
}

/// Records that the player saw or acknowledged the memory notice for this game, mod list, and shortage gap.
/// The notice stays quiet until the mod list changes or the shortage grows by at least 1 GiB.
#[tauri::command]
pub async fn memory_notice_ack(
    game_id: String,
    mod_set_hash: String,
    max_short_bytes: u64,
) -> Result<(), Error> {
    blocking(move || {
        let d = dirs()?;
        memory_notice::save_ack(&d, &game_id, mod_set_hash, max_short_bytes)
    })
    .await
}
