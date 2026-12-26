//! A worker that reaches an inconclusive guard asks before it makes the change.
//! The web page supplies words only. The answer comes from a native dialog.
use kiln_manage::{Error, ErrorCode, Result};
use std::sync::{Mutex, OnceLock};
use tauri::{AppHandle, Listener, Manager};
use tauri_plugin_dialog::{DialogExt, MessageDialogButtons};

#[derive(Clone, serde::Deserialize)]
struct Words {
    question: String,
    confirm: String,
    cancel: String,
}

static APP: OnceLock<AppHandle> = OnceLock::new();
static WORDS: Mutex<Option<Words>> = Mutex::new(None);

pub fn setup(app: &AppHandle) {
    let _ = APP.set(app.clone());
    app.listen("kiln://process-check-words", |event| {
        if let Ok(words) = serde_json::from_str::<Words>(event.payload())
            && !words.question.trim().is_empty() && !words.confirm.trim().is_empty()
            && !words.cancel.trim().is_empty() && words.confirm != words.cancel
        {
            *WORDS.lock().unwrap_or_else(|e| e.into_inner()) = Some(words);
        }
    });
}

/// Called only inside a blocking worker. Never hold the language lock while
/// waiting for a decision. Closing the dialog, or no window, leaves files alone.
fn ask() -> Result<()> {
    let canceled = || Error::new(ErrorCode::Canceled, "Kiln couldn't check whether the game is closed.");
    let app = APP.get().ok_or_else(canceled)?;
    let window = app.get_webview_window("main").ok_or_else(canceled)?;
    let words = WORDS.lock().unwrap_or_else(|e| e.into_inner()).clone().ok_or_else(canceled)?;
    if app.dialog().message(words.question).title("Kiln").parent(&window)
        .buttons(MessageDialogButtons::OkCancelCustom(words.confirm, words.cancel)).blocking_show()
    {
        Ok(())
    } else {
        Err(canceled())
    }
}

pub fn interactive<T>(work: impl FnOnce() -> T) -> T {
    kiln_manage::proc::with_closed_check(ask, work)
}

#[cfg(test)]
mod tests {
    #[test]
    fn process_table_without_a_window_never_grants_permission() {
        assert_eq!(super::ask().unwrap_err().code, kiln_manage::ErrorCode::Canceled);
    }
}
