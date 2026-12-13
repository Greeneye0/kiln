//! Tauri commands: Kiln Doctor (kiln_manage::doctor; docs/kiln/launcher/doctor.md). The Doctor page reads
//! `doctor_scan`; its Fix button runs `doctor_repair` with the token the preview showed, after the player's yes in the
//! page's confirm; Undo is `doctor_undo`. The repairs the launcher has already (Runtime's Repair and update, Play's list)
//! are only pointed at: the page runs them through their own flows, and `doctor_repair` refuses them.

use crate::state::{blocking, dirs};
use kiln_manage::Error;
use kiln_manage::doctor::{self, By, RepairRecord, Scan};

/// Steam's "prefer System32 images" flag, read from the running steam.exe (Windows; None elsewhere or not running).
fn prefers_system32() -> Option<bool> {
    kiln_manage::launch::steam_prefers_system32(None)
}

/// A fresh check of the game (reads only).
pub fn scan_game(game_id: &str) -> Result<Scan, Error> {
    scan_install(&crate::state::game(game_id)?)
}

pub(crate) fn scan_install(g: &kiln_manage::game::GameInstall) -> Result<Scan, Error> {
    let d = dirs()?;
    let roots = crate::state::steam_roots();
    let state = crate::state::install_state_now(&d, g).ok();
    Ok(doctor::scan(&doctor::ScanInput {
        dirs: &d, install: g, roots: Some(&roots), install_state: state, steam_prefers_system32: prefers_system32(),
    }))
}

/// Runs Kiln Doctor's repair of `finding_id` (the one its preview showed with `token`) and says so in launcher.log.
pub fn repair_game(game_id: &str, finding_id: &str, token: &str, by: By) -> Result<RepairRecord, Error> {
    let d = dirs()?;
    let g = crate::state::game(game_id)?;
    let roots = crate::state::steam_roots();
    let input = doctor::ScanInput { dirs: &d, install: &g, roots: Some(&roots), install_state: None, steam_prefers_system32: prefers_system32() };
    let r = doctor::repair(&input, finding_id, token, by, &kiln_manage::launch::desktop_open);
    match &r {
        Ok(rec) => crate::commands::app::launcher_log("doctor", &format!("{} {} for {finding_id} in {game_id}: {}", rec.id, rec.action, rec.summary)),
        Err(e) => crate::commands::app::launcher_log("doctor", &format!("repair of {finding_id} in {game_id} refused or failed: {}", e.message)),
    }
    r
}

/// Undoes Kiln Doctor's repair `record_id` and says so in launcher.log.
pub fn undo_game(game_id: &str, record_id: &str, by: By) -> Result<RepairRecord, Error> {
    let g = crate::state::game(game_id)?;
    let r = doctor::undo(&g, record_id, by);
    match &r {
        Ok(rec) => crate::commands::app::launcher_log("doctor", &format!("undo of {} in {game_id}: {}", rec.id, rec.summary)),
        Err(e) => crate::commands::app::launcher_log("doctor", &format!("undo of {record_id} in {game_id} refused: {}", e.message)),
    }
    r
}

/// Kiln Doctor's check of the game: findings with their fixes, and the repairs that ran.
#[tauri::command]
pub async fn doctor_scan(game_id: String) -> Result<Scan, Error> {
    blocking(move || scan_game(&game_id)).await
}

/// Runs the repair the page's confirm showed (`token` from its finding's fix). Refuses when anything changed since.
#[tauri::command]
pub async fn doctor_repair(game_id: String, finding_id: String, token: String) -> Result<RepairRecord, Error> {
    blocking(move || repair_game(&game_id, &finding_id, &token, By::Launcher)).await
}

/// Puts back what a Doctor repair changed (only what is still as the repair left it).
#[tauri::command]
pub async fn doctor_undo(game_id: String, record_id: String) -> Result<RepairRecord, Error> {
    blocking(move || undo_game(&game_id, &record_id, By::Launcher)).await
}
