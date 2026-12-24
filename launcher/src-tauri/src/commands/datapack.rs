//! Review and add a data pack received from the website generator.

use super::TaskId;
use super::app::{spawn_task, to_value};
use crate::state::{blocking, dirs, game};
use kiln_manage::datapack::{Datapack, Preview};
use kiln_manage::quick::{DatapackTarget, datapack_target as resolve_target};
use kiln_manage::Error;
use std::sync::Mutex;
use tauri::{AppHandle, Emitter};

static LINKS: Mutex<Vec<String>> = Mutex::new(Vec::new());

pub(super) fn hold(app: &AppHandle, links: Vec<String>) {
    let count = {
        let mut pending = LINKS.lock().unwrap();
        pending.extend(links);
        let excess = pending.len().saturating_sub(20);
        pending.drain(..excess);
        pending.len()
    };
    let _ = app.emit("kiln://datapack-link", serde_json::json!({ "count": count }));
}

#[tauri::command]
pub fn datapack_links() -> Vec<String> {
    std::mem::take(&mut *LINKS.lock().unwrap())
}

#[tauri::command]
pub async fn datapack_preview(link: String) -> Result<Preview, Error> {
    blocking(move || Ok(Datapack::from_link(&link)?.preview)).await
}

#[tauri::command]
pub async fn datapack_target(game_id: String, id: String) -> Result<DatapackTarget, Error> {
    blocking(move || resolve_target(&dirs()?, &game(&game_id)?, &id)).await
}

#[tauri::command]
pub async fn datapack_add(app: AppHandle, game_id: String, link: String, target: DatapackTarget) -> Result<TaskId, Error> {
    let (install, pack) = blocking({
        let id = game_id.clone();
        move || Ok((game(&id)?, Datapack::from_link(&link)?))
    }).await?;
    let handle = app.clone();
    let title = format!("Adding {}", pack.preview.name);
    Ok(spawn_task(&app, "datapack_add", title, move |progress| {
        let report = pack.add(&dirs()?, &install, &target, progress)?;
        if report.applied {
            super::profile::emit_status_later(handle, game_id);
        }
        to_value(report)
    }))
}
