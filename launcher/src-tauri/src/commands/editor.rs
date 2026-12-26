//! Tauri commands: editor. Names and arguments: docs/kiln/launcher/contracts.md section 9.
//! The vendored Save Editor's commands (launcher/src/editor/src/tauri-api.js maps its invoke names to these), on
//! kiln_manage::saves::editor (Linux-aware: Steam userdata under every root, Proton prefixes). Binary results go back
//! as raw IPC responses (ArrayBuffer in JS).

use crate::state::blocking;
use kiln_manage::Error;
use kiln_manage::saves::editor::{self, EditorBackup, EditorFileInfo, EditorSaveFile};
use tauri::ipc::Response;

#[tauri::command]
pub async fn editor_list_saves() -> Result<Vec<EditorSaveFile>, Error> {
    blocking(editor::list_saves).await
}

#[tauri::command]
pub async fn editor_file_info(path: String) -> Result<EditorFileInfo, Error> {
    blocking(move || editor::file_info(&path)).await
}

#[tauri::command]
pub async fn editor_read_file(path: String) -> Result<Response, Error> {
    blocking(move || editor::read_file(&path).map(Response::new)).await
}

#[tauri::command]
pub async fn editor_zstd_decompress(data: Vec<u8>) -> Result<Response, Error> {
    blocking(move || editor::zstd_decompress(&data).map(Response::new)).await
}

#[tauri::command]
pub async fn editor_zstd_compress(data: Vec<u8>) -> Result<Response, Error> {
    blocking(move || editor::zstd_compress(&data).map(Response::new)).await
}

// The editor polls this every three seconds and asks again before preparing
// a save. Only the actual write should ask the player for confirmation.
fn editor_status(scan: Result<bool, Error>) -> Result<Option<bool>, Error> {
    match scan {
        Err(e) if kiln_manage::proc::table_unavailable(&e) => Ok(None),
        result => result.map(Some),
    }
}

#[test]
fn process_table_editor_status_leaves_confirmation_to_the_write() {
    use kiln_manage::ErrorCode;
    let unknown = Error::new(ErrorCode::ConsentRequired, "Cannot check")
        .with_detail(serde_json::json!({ "kind": "processTableUnavailable" }));
    kiln_manage::proc::with_closed_check(|| panic!("a poll must never ask"), || {
        assert_eq!(editor_status(Err(unknown)).unwrap(), None);
        assert_eq!(editor_status(Ok(true)).unwrap(), Some(true));
        assert_eq!(editor_status(Ok(false)).unwrap(), Some(false));
        assert!(editor_status(Err(Error::new(ErrorCode::Io, "scan failed"))).is_err());
    });
}

#[tauri::command]
pub async fn editor_game_running() -> Result<Option<bool>, Error> {
    blocking(|| editor_status(editor::game_running())).await
}

#[tauri::command]
pub async fn editor_backup_file(path: String) -> Result<String, Error> {
    blocking(move || editor::backup_file(&path)).await
}

#[tauri::command]
pub async fn editor_write_save(path: String, data: Vec<u8>) -> Result<(), Error> {
    blocking(move || editor::write_save(&path, &data)).await
}

#[tauri::command]
pub async fn editor_list_backups(target: String) -> Result<Vec<EditorBackup>, Error> {
    blocking(move || editor::list_backups(&target)).await
}

#[tauri::command]
pub async fn editor_restore_backup(src: String, target: String) -> Result<(), Error> {
    blocking(move || editor::restore_backup(&src, &target)).await
}

#[tauri::command]
pub async fn editor_storage_read(path: String, game_id: Option<String>) -> Result<Option<kiln_manage::saves::editor_storage::StorageSnapshot>, Error> {
    blocking(move || {
        let installs = kiln_manage::game::known(&crate::state::dirs()?)?;
        let selected = game_id.or_else(|| crate::state::read_settings().ok().and_then(|s| s.default_game_id));
        let clients = || installs.iter().filter(|g| g.kind == kiln_manage::game::GameKind::Client);
        let install = clients().find(|g| selected.as_ref().is_some_and(|id| g.id == *id)).or_else(|| clients().next());
        install.map(|g| kiln_manage::saves::editor_storage::read_for_install(g, &path)).transpose()
    }).await
}

#[tauri::command]
pub async fn editor_return_storage(request: kiln_manage::saves::editor_storage::ReturnRequest) -> Result<kiln_manage::saves::editor_storage::ReturnResult, Error> {
    blocking(move || crate::process_check::returning_storage(|| {
        kiln_manage::saves::editor_storage::return_for_install(&crate::state::game(&request.game_id)?, &request)
    })).await
}

/// The save editor's Appearance tab: the edited save and a smaller Kiln look layer, written together
/// (kiln_manage::saves::editor_look).
#[tauri::command]
pub async fn editor_look_write(request: kiln_manage::saves::editor_look::LookWriteRequest) -> Result<kiln_manage::saves::editor_look::LookWriteResult, Error> {
    blocking(move || kiln_manage::saves::editor_look::write_for_install(&crate::state::game(&request.game_id)?, &request)).await
}

#[tauri::command]
pub async fn editor_open_backups() -> Result<(), Error> {
    blocking(|| {
        let dir = editor::backups_dir()?;
        std::fs::create_dir_all(&dir)?;
        crate::state::open_external(dir.as_os_str())
    })
    .await
}
