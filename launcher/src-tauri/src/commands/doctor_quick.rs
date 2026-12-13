//! Tauri command: Kiln Doctor's quick check before Play (kiln_manage::doctor::quick; docs/kiln/launcher/doctor.md
//! "Before each Play"). Play asks for it before the start; what it finds shows with **Fix** and **Play anyway**. It
//! never stops a start: an error, a panic or a slow disk ends in "nothing found" and the start goes on.

use crate::state::{blocking, dirs};
use kiln_manage::Error;
use kiln_manage::doctor::{self, quick::Quick};

/// The quick check of `game_id` (reads only, in at most [`doctor::quick::BUDGET`]), logged in launcher.log.
pub fn quick_game(game_id: &str) -> Result<Quick, Error> {
    let run = || -> Result<Quick, Error> {
        let d = dirs()?;
        let g = crate::state::game(game_id)?;
        // no Steam process read here: the quick check has no Steam System32 step
        let roots = crate::state::steam_roots();
        let input = doctor::ScanInput { dirs: &d, install: &g, roots: Some(&roots), install_state: None, steam_prefers_system32: None };
        Ok(doctor::quick::check(&input, doctor::quick::BUDGET))
    };
    let r = match std::panic::catch_unwind(std::panic::AssertUnwindSafe(run)) {
        Ok(r) => r,
        Err(_) => Err(Error::new(kiln_manage::ErrorCode::Internal, "the quick check stopped unexpectedly")),
    };
    match &r {
        Ok(q) => crate::commands::app::launcher_log("doctor", &doctor::quick::log_line(q)),
        Err(e) => crate::commands::app::launcher_log("doctor", &format!("quick check before Play in {game_id} did not run ({}); the start went on", e.message)),
    }
    r
}

/// Kiln Doctor's quick check before Play: what it finds, with the same ids, words and fixes as the Doctor page.
#[tauri::command]
pub async fn doctor_quick(game_id: String) -> Result<Quick, Error> {
    blocking(move || quick_game(&game_id)).await
}
