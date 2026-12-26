//! Tauri commands: Kiln Doctor's check of the dedicated servers this launcher runs on this PC
//! (kiln_manage::doctor::server; docs/kiln/launcher/doctor.md "Servers on this PC"). `doctor_servers` compares each
//! server's files with SteamCMD's record (sizes only); `doctor_server_repair` runs SteamCMD's check of the files
//! (`app_update 2278520 validate`, the server's own Update) as a task, refused while the server runs, then checks again.

use super::TaskId;
use super::app::{Sink, spawn_task_to, to_value};
use crate::state::{blocking, dirs};
use kiln_manage::doctor::{By, server};
use kiln_manage::server::{adopt, instance, steamcmd};
use kiln_manage::{Error, ErrorCode};
use tauri::AppHandle;

fn roots() -> Vec<kiln_manage::steam::SteamRoot> {
    server::steamcmd_roots(&steamcmd::program(), &crate::state::steam_roots())
}

/// A server process runs from the folder: this launcher's run, one started elsewhere, or one this user may not look
/// into (fails closed, as a start does: [`adopt::identify`]).
fn running(s: &instance::ServerInstance) -> bool {
    !matches!(adopt::identify(s), adopt::Found::Stopped)
}

/// The check of every server SteamCMD keeps on this PC (reads only).
pub fn servers() -> Result<Vec<server::ServerCheck>, Error> {
    let d = dirs()?;
    let roots = roots();
    let mut out = Vec::new();
    for s in instance::list()?.iter().filter(|s| server::eligible(s)) {
        let Ok(dir) = s.local_dir() else { continue };
        out.push(server::check(&d, &s.id, &s.name, dir, running(s), &roots));
    }
    Ok(out)
}

/// Kiln Doctor's check of the servers on this PC.
#[tauri::command]
pub async fn doctor_servers() -> Result<Vec<server::ServerCheck>, Error> {
    blocking(servers).await
}

/// SteamCMD's check of the files of `server_id` (the plan its check showed with `token`): a task. Refused while the
/// server runs (the page offers the server's own Stop first). Kiln is not installed again here; the result says when
/// the server's "Install Kiln" is needed.
#[tauri::command]
pub async fn doctor_server_repair(app: AppHandle, server_id: String, token: String) -> Result<TaskId, Error> {
    Ok(doctor_server_repair_to(&Sink::from(&app), server_id, token))
}

/// [`doctor_server_repair`] whose events go to `sink`.
pub fn doctor_server_repair_to(sink: &Sink, server_id: String, token: String) -> TaskId {
    spawn_task_to(sink, "doctor_server_repair", format!("Checking {server_id}'s files (SteamCMD)"), move |p| {
        let d = dirs()?;
        let inst = instance::get(&server_id)?;
        if !server::eligible(&inst) {
            return Err(Error::new(ErrorCode::Unsupported, "Kiln Doctor checks only servers that SteamCMD keeps on this PC."));
        }
        let dir = inst.local_dir()?.to_path_buf();
        kiln_manage::server::run::check_local(&inst)?;
        let is_running = || running(&inst) || !matches!(instance::get(&server_id), Ok(current)
            if server::eligible(&current) && current.dir == inst.dir && current.name == inst.name && current.runner == inst.runner);
        let mut validate = |dir: &std::path::Path, p: &mut dyn kiln_manage::task::Progress| steamcmd::update(dir, p);
        let r = server::repair(&d, &inst.id, &inst.name, &dir, &token, By::Launcher, &roots(), &is_running, &mut validate, p);
        match &r {
            Ok(rep) => crate::commands::app::launcher_log(
                "doctor",
                &format!("{} {} for server {}: {}", rep.record.id, rep.record.action, inst.id, rep.record.summary),
            ),
            Err(e) => crate::commands::app::launcher_log("doctor", &format!("server repair of {} refused or failed: {}", inst.id, e.message)),
        }
        to_value(r?)
    })
}
