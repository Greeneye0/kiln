//! Shared plumbing for the chestsort client and server DLLs.

pub mod log;
// kiln: the extra-updraft rule binds game layouts compiled in; Kiln's build has its own (server/src/kiln_movement.rs)
#[cfg(not(feature = "kiln"))]
pub mod movement;
pub mod proxy;
pub mod scan;

use std::path::PathBuf;

/// Directory of the host executable (the game or server install folder).
pub fn game_dir() -> PathBuf {
    std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(|d| d.to_path_buf()))
        .unwrap_or_else(|| PathBuf::from("."))
}
