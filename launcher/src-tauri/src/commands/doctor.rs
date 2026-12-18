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
    Ok(scan_with_save_roots(&d, g, crate::state::save_roots(), crate::state::steam_roots))
}

fn scan_with_save_roots(
    d: &kiln_manage::paths::DataDirs,
    g: &kiln_manage::game::GameInstall,
    save_roots: Result<Vec<kiln_manage::steam::SteamRoot>, Error>,
    fallback: impl FnOnce() -> Vec<kiln_manage::steam::SteamRoot>,
) -> Scan {
    let roots_incomplete = save_roots.is_err();
    let roots = save_roots.unwrap_or_else(|_| fallback());
    let state = crate::state::install_state_now(d, g).ok();
    let input = doctor::ScanInput {
        dirs: d, install: g, roots: Some(&roots), install_state: state, steam_prefers_system32: prefers_system32(),
    };
    #[cfg(windows)]
    let mut scan = {
        let hkcu = doctor::admin::win::Hklm::current_user();
        let hklm = doctor::admin::win::Hklm::new();
        let launcher = std::env::current_exe().ok();
        doctor::scan_with_compat(
            &input,
            Some(&doctor::CompatRegistries {
                hkcu: &hkcu,
                hklm: Some(&hklm),
                launcher: launcher.as_deref(),
            }),
        )
    };
    #[cfg(not(windows))]
    let mut scan = doctor::scan(&input);
    if roots_incomplete && g.kind == kiln_manage::game::GameKind::Client
        && !scan.skipped.iter().any(|s| s == doctor::voxel_store::INCOMPLETE_SKIP)
    {
        scan.skipped.push(doctor::voxel_store::INCOMPLETE_SKIP.into());
    }
    scan
}

/// Runs Kiln Doctor's repair of `finding_id` (the one its preview showed with `token`) and says so in launcher.log.
pub fn repair_game(game_id: &str, finding_id: &str, token: &str, by: By) -> Result<RepairRecord, Error> {
    let d = dirs()?;
    let g = crate::state::game(game_id)?;
    let roots = crate::state::steam_roots();
    let input = doctor::ScanInput { dirs: &d, install: &g, roots: Some(&roots), install_state: None, steam_prefers_system32: prefers_system32() };
    #[cfg(windows)]
    let r = {
        let mut hkcu = doctor::admin::win::Hklm::current_user();
        let hklm = doctor::admin::win::Hklm::new();
        let launcher = std::env::current_exe().ok();
        let mut regs = doctor::CompatRegistriesMut {
            hkcu: &mut hkcu,
            hklm: Some(&hklm),
            launcher: launcher.as_deref(),
        };
        doctor::repair_with_compat(&input, Some(&mut regs), finding_id, token, by, &kiln_manage::launch::desktop_open)
    };
    #[cfg(not(windows))]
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
    #[cfg(windows)]
    let r = {
        let mut hkcu = doctor::admin::win::Hklm::current_user();
        let launcher = std::env::current_exe().ok();
        let mut regs = doctor::CompatRegistriesMut {
            hkcu: &mut hkcu,
            hklm: None,
            launcher: launcher.as_deref(),
        };
        doctor::undo_with_compat(&g, Some(&mut regs), record_id, by)
    };
    #[cfg(not(windows))]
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

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
    use kiln_manage::paths::DataDirs;

    #[test]
    fn failed_save_roots_marks_doctor_voxel_check_skipped() {
        let tmp = std::env::temp_dir().join(format!("kl-doctor-save-roots-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        let game = tmp.join("game");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        std::fs::write(game.join("kiln/chain.ini"), "[chain]\nmissing_mod.dll\n").unwrap();
        let dirs = DataDirs::at(tmp.join("data"));
        let client = GameInstall {
            id: "doctor-roots".into(),
            kind: GameKind::Client,
            path: game.clone(),
            exe: "enshrouded.exe".into(),
            app_id: kiln_manage::CLIENT_APP_ID,
            library: None,
            platform: Platform::Proton,
            prefix: Some(tmp.join("pfx")),
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Native,
            source: "manual".into(),
        };
        let err = Error::new(kiln_manage::ErrorCode::Io, "unreadable settings.json");
        let scan = scan_with_save_roots(&dirs, &client, Err(err), Vec::new);
        assert_eq!(
            scan.skipped.iter().filter(|s| s.as_str() == doctor::voxel_store::INCOMPLETE_SKIP).count(),
            1,
            "{:?}",
            scan.skipped
        );
        // Unrelated Doctor checks still run cleanly when save_roots fails.
        assert!(scan.findings.iter().any(|f| f.id == "chain-missing"), "{:?}", scan.findings);

        // If the fallback root itself is incomplete, INCOMPLETE_SKIP is not duplicated.
        let missing_fallback = || vec![kiln_manage::steam::SteamRoot {
            path: tmp.join("unmounted-steam"),
            flavor: kiln_manage::steam::SteamFlavor::Native,
        }];
        let scan_dup = scan_with_save_roots(
            &dirs,
            &client,
            Err(Error::new(kiln_manage::ErrorCode::Io, "unreadable settings.json")),
            missing_fallback,
        );
        assert_eq!(
            scan_dup.skipped.iter().filter(|s| s.as_str() == doctor::voxel_store::INCOMPLETE_SKIP).count(),
            1,
            "{:?}",
            scan_dup.skipped
        );

        // Servers do not check client local save roots, so failed save_roots does not add INCOMPLETE_SKIP.
        let mut server = client;
        server.kind = GameKind::Server;
        let scan_server = scan_with_save_roots(
            &dirs,
            &server,
            Err(Error::new(kiln_manage::ErrorCode::Io, "unreadable settings.json")),
            Vec::new,
        );
        assert!(!scan_server.skipped.iter().any(|s| s == doctor::voxel_store::INCOMPLETE_SKIP), "{:?}", scan_server.skipped);
        let _ = std::fs::remove_dir_all(&tmp);
    }
}
