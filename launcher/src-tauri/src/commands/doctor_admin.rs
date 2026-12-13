//! Tauri commands: Kiln Doctor's Windows settings that need an administrator (kiln_manage::doctor::admin;
//! docs/kiln/launcher/doctor.md "Windows settings"). The check reads the registry without elevation. A fix or an undo
//! writes a plan file in the launcher's data folder and starts this same exe in its helper mode
//! (`--kiln-doctor-elevated <plan>`, main.rs) through Windows' administrator prompt; the helper carries out only the
//! fixed allowlist and records the old values first (its Undo). A prompt answered No ends as "declined": nothing
//! changed, no error. Not offered over MCP: an AI assistant cannot ask for a UAC prompt.

use crate::state::{blocking, dirs};
use kiln_manage::doctor::admin::{self, Action, AdminOutcome, AdminScan, Choices};
use kiln_manage::{Error, ErrorCode};

fn action_of(id: &str) -> Result<Action, Error> {
    Action::from_id(id).ok_or_else(|| Error::invalid(format!("Kiln Doctor has no Windows setting \"{id}\"")))
}

/// The game's exe, full path (what the settings name).
#[cfg_attr(not(windows), allow(dead_code))]
fn exe_of(game_id: &str) -> Result<String, Error> {
    let g = crate::state::game(game_id)?;
    Ok(g.path.join(&g.exe).display().to_string())
}

/// The check (reads only; on other systems there is nothing to read).
pub fn scan_admin(game_id: &str) -> Result<AdminScan, Error> {
    #[cfg(windows)]
    {
        let d = dirs()?;
        let exe = exe_of(game_id)?;
        Ok(admin::scan(&admin::win::Hklm::new(), &exe, &admin::read_choices(&d)))
    }
    #[cfg(not(windows))]
    {
        let _ = game_id;
        Ok(AdminScan { supported: false, findings: Vec::new(), undo: Vec::new() })
    }
}

/// Writes `plan` beside the launcher's data, runs the helper through the administrator prompt, removes the plan.
#[cfg(windows)]
fn run_helper(plan: &admin::Plan, request: &str) -> Result<admin::Elevated, Error> {
    let d = dirs()?;
    let folder = d.root.join("doctor").join("admin");
    std::fs::create_dir_all(&folder).map_err(|e| Error::new(ErrorCode::Io, format!("creating {}: {e}", folder.display())))?;
    let file = folder.join(format!("plan-{request}.json"));
    std::fs::write(&file, plan.to_bytes()).map_err(|e| Error::new(ErrorCode::Io, format!("writing {}: {e}", file.display())))?;
    let exe = std::env::current_exe().map_err(|e| Error::new(ErrorCode::Internal, format!("the launcher's own path: {e}")));
    let r = exe.and_then(|exe| admin::win::run_elevated(&exe, &file));
    let _ = std::fs::remove_file(&file);
    r
}

fn log(msg: &str) {
    crate::commands::app::launcher_log("doctor", msg);
}

/// The fix of finding `finding_id` (the one the preview showed with `token`), after the player's yes.
pub fn repair_admin(game_id: &str, finding_id: &str, token: &str) -> Result<AdminOutcome, Error> {
    let action = action_of(finding_id)?;
    #[cfg(windows)]
    {
        let d = dirs()?;
        let exe = exe_of(game_id)?;
        let scan = admin::scan(&admin::win::Hklm::new(), &exe, &admin::read_choices(&d));
        let request = admin::request_id();
        let plan = admin::plan_for(&scan, finding_id, token, &exe, &request)?;
        let r = run_helper(&plan, &request).and_then(|e| admin::outcome(e, action, &request, false));
        match &r {
            Ok(o) => {
                log(&format!("Windows setting {} in {game_id}: {} ({})", action.id(), o.state, o.summary));
                if o.state == "done" && action.lowers_protection() {
                    let _ = admin::remember(&d, action, false);
                }
            }
            Err(e) => log(&format!("Windows setting {} in {game_id} not changed: {}", action.id(), e.message)),
        }
        r
    }
    #[cfg(not(windows))]
    {
        let _ = (game_id, token, action);
        Err(Error::new(ErrorCode::Unsupported, "Windows settings are checked on Windows only."))
    }
}

/// Puts back what the fix with record `record_id` changed (only what is still as the fix left it).
pub fn undo_admin(record_id: &str) -> Result<AdminOutcome, Error> {
    #[cfg(windows)]
    {
        let reg = admin::win::Hklm::new();
        let rec = admin::undo_records(&reg).into_iter().find(|r| r.id == record_id)
            .ok_or_else(|| Error::not_found("Kiln Doctor has no such repair to undo now: check again."))?;
        let request = admin::request_id();
        let plan = admin::Plan::Undo { request: request.clone(), record: rec.id.clone() };
        let r = run_helper(&plan, &request).and_then(|e| admin::outcome(e, rec.action, &rec.id, true));
        match &r {
            Ok(o) => log(&format!("undo of Windows setting {} ({}): {} ({})", rec.action.id(), rec.id, o.state, o.summary)),
            Err(e) => log(&format!("undo of Windows setting {} ({}) not done: {}", rec.action.id(), rec.id, e.message)),
        }
        r
    }
    #[cfg(not(windows))]
    {
        let _ = record_id;
        Err(Error::new(ErrorCode::Unsupported, "Windows settings are checked on Windows only."))
    }
}

/// The player's choice for a fix that lowers a protection: `keep` the protection (the page shows it quietly), or show
/// the offer again.
pub fn choice_admin(action: &str, keep: bool) -> Result<Choices, Error> {
    let a = action_of(action)?;
    let d = dirs()?;
    let r = if keep { admin::remember(&d, a, true) } else { admin::forget(&d, a) };
    if r.is_ok() {
        log(&format!("Windows setting {}: {}", a.id(), if keep { "the player keeps the protection" } else { "offer shown again" }));
    }
    r
}

#[tauri::command]
pub async fn doctor_admin_scan(game_id: String) -> Result<AdminScan, Error> {
    blocking(move || scan_admin(&game_id)).await
}

/// The fix behind Windows' administrator prompt. A prompt answered No is `state: "declined"`, not an error.
#[tauri::command]
pub async fn doctor_admin_repair(game_id: String, finding_id: String, token: String) -> Result<AdminOutcome, Error> {
    blocking(move || repair_admin(&game_id, &finding_id, &token)).await
}

/// Undo of a fix, behind Windows' administrator prompt.
#[tauri::command]
pub async fn doctor_admin_undo(record_id: String) -> Result<AdminOutcome, Error> {
    blocking(move || undo_admin(&record_id)).await
}

#[tauri::command]
pub async fn doctor_admin_choice(action: String, keep: bool) -> Result<Choices, Error> {
    blocking(move || choice_admin(&action, keep)).await
}
