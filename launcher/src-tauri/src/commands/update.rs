//! Tauri commands: the launcher's self-update (crate kiln-launcher-update, which only the direct program links:
//! crate::program). Names and arguments: docs/kiln/launcher/contracts.md section 9.
//!
//! The Nexus Mods build (no self-update, crate::distribution) has the same commands, so the frontend and the command list
//! stay the same, but none of them updates anything: `update_status`, `update_check`, `update_skip`
//! and `update_ack` return a status with phase `disabled` (distribution `nexus`, page: the Kiln page on Nexus Mods),
//! `update_install`, `update_switch` and `update_restart` refuse with `unsupported`. Nothing in that build touches the
//! network for it.

use super::TaskId;
use crate::program::{self, SelfUpdate, UpdateStatus};
use kiln_manage::Error;
use std::time::Duration;
use tauri::AppHandle;

/// This launcher's self-update; without one, the refusal that `update_install`, `update_switch` and `update_restart` answer.
fn linked() -> Result<&'static dyn SelfUpdate, Error> {
    program::get().self_update.ok_or_else(disabled::refuse)
}

/// The update state now (also sent as `kiln://update` at every change). Asked before the start-up steps set it up, it
/// waits for them (at most 10 s; the self-update's `wait_started`).
#[tauri::command]
pub async fn update_status(app: AppHandle) -> Result<UpdateStatus, Error> {
    let Some(update) = program::get().self_update else { return UpdateStatus::of(&disabled::status(&app)) };
    let _ = tauri::async_runtime::spawn_blocking(|| update.wait_started(Duration::from_secs(10))).await;
    update.status()
}

/// Checks frostdev.io (then GitHub) now. Nexus build: the disabled status, nothing is asked.
#[tauri::command]
pub async fn update_check(app: AppHandle) -> Result<UpdateStatus, Error> {
    match program::get().self_update {
        Some(update) => update.check(&app, true).await,
        None => UpdateStatus::of(&disabled::status(&app)),
    }
}

/// Downloads, verifies and (AppImage) installs the update; the task's result is the status.
#[tauri::command]
pub async fn update_install(app: AppHandle) -> Result<TaskId, Error> {
    linked()?.install(&app)
}

/// (dev.29) The channel switch the player started: `channel` ("stable", "dev" or "beta"; the caller saved it as
/// `updateChannel` first), its newest build downloaded, verified and put in place (back from a test build also an older
/// one); `restore`: "Restart now" puts the "before beta" copy back first. The task's result is the status.
/// The Nexus build never switches: a launcher from the download page can (the UI links to it).
#[tauri::command]
pub async fn update_switch(app: AppHandle, channel: String, restore: Option<bool>) -> Result<TaskId, Error> {
    linked()?.switch(&app, &channel, restore.unwrap_or(false))
}

/// "Restart now" into the update that is ready. Returns only on failure.
#[tauri::command]
pub async fn update_restart(app: AppHandle) -> Result<(), Error> {
    linked()?.restart(&app)
}

/// Skips `version` (null: un-skips).
#[tauri::command]
pub async fn update_skip(app: AppHandle, version: Option<String>) -> Result<UpdateStatus, Error> {
    match program::get().self_update {
        Some(update) => update.skip(&app, version),
        None => UpdateStatus::of(&disabled::status(&app)),
    }
}

/// The user has seen the "updated" notice (clears `justUpdated`).
#[tauri::command]
pub async fn update_ack(app: AppHandle) -> Result<UpdateStatus, Error> {
    match program::get().self_update {
        Some(update) => update.ack(&app),
        None => UpdateStatus::of(&disabled::status(&app)),
    }
}

/// The Nexus Mods build: no self-update. The status has the direct build's shape (the frontend's `UpdateStatus`), with
/// phase `disabled`; nothing here reads the network or the update settings.
mod disabled {
    use crate::distribution::{self, Distribution};
    use kiln_manage::{Error, ErrorCode};
    use serde::Serialize;
    use tauri::{AppHandle, Runtime};

    const NO_SELF_UPDATE: &str = "This build comes from Nexus Mods and does not update itself: new versions are on the Kiln page there.";

    #[derive(Debug, Clone, Serialize)]
    #[serde(rename_all = "camelCase")]
    pub struct Install {
        pub kind: &'static str,
        pub in_place: bool,
        pub reason: Option<&'static str>,
    }

    /// `UpdateStatus` of the Nexus build (the fields of the self-update's own, which this build does not link).
    #[derive(Debug, Clone, Serialize)]
    #[serde(rename_all = "camelCase")]
    pub struct UpdateStatus {
        pub current: String,
        pub distribution: Distribution,
        /// The build's own channel (a pre-release is dev); nothing follows it here.
        pub channel: &'static str,
        /// (dev.29) The same: a Nexus build is never a test build (they are not uploaded there).
        pub build_channel: &'static str,
        /// (dev.29) Always null: never a test build.
        pub beta: Option<u32>,
        /// (dev.29) Always null: no switch.
        pub switching: Option<()>,
        pub restore_requested: bool,
        pub before_beta_warning: Vec<String>,
        /// (dev.29) Always null: no copy from before a beta to put back.
        pub before_beta: Option<()>,
        pub auto: bool,
        pub install: Install,
        /// Where new versions are: the Kiln page on Nexus Mods.
        pub page: &'static str,
        /// Always `disabled`.
        pub phase: &'static str,
        pub checked: Option<String>,
        pub available: Option<()>,
        pub failures: Vec<()>,
        pub progress: Option<()>,
        pub ready: Option<()>,
        pub skipped: Option<String>,
        pub just_updated: Option<()>,
        /// Always null: nothing goes into the game by itself after an update (there is none).
        pub shipped_runtime: Option<()>,
        pub task_id: Option<String>,
        pub error: Option<Error>,
    }

    /// The bundle this binary was built into (Tauri patches it into each package's binary), for the record.
    fn bundle_kind() -> &'static str {
        use tauri::utils::config::BundleType as B;
        match tauri::utils::platform::bundle_type() {
            Some(B::AppImage) => "appimage",
            Some(B::Deb) => "deb",
            Some(B::Rpm) => "rpm",
            Some(B::Nsis) => "nsis",
            Some(B::Msi) => "msi",
            _ => "unbundled",
        }
    }

    pub fn disabled(current: &str) -> UpdateStatus {
        let pre = kiln_manage::semver::SemVersion::parse(current).map(|v| v.is_prerelease()).unwrap_or(true);
        UpdateStatus {
            current: current.into(),
            distribution: Distribution::Nexus,
            channel: if pre { "dev" } else { "stable" },
            build_channel: if pre { "dev" } else { "stable" },
            beta: None,
            switching: None,
            restore_requested: false,
            before_beta_warning: vec![],
            before_beta: None,
            auto: false,
            install: Install { kind: bundle_kind(), in_place: false, reason: Some(NO_SELF_UPDATE) },
            page: distribution::NEXUS_PAGE,
            phase: "disabled",
            checked: None,
            available: None,
            failures: vec![],
            progress: None,
            ready: None,
            skipped: None,
            just_updated: None,
            shipped_runtime: None,
            task_id: None,
            error: None,
        }
    }

    pub fn status<R: Runtime>(app: &AppHandle<R>) -> UpdateStatus {
        disabled(&app.package_info().version.to_string())
    }

    /// What `update_install`, `update_switch` and `update_restart` answer.
    pub fn refuse() -> Error {
        Error::new(ErrorCode::Unsupported, NO_SELF_UPDATE).with_detail(distribution::NEXUS_PAGE)
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn the_status_is_disabled_and_the_others_refuse() {
            let app = tauri::test::mock_app();
            let h = app.handle();
            let current = h.package_info().version.to_string();
            let s = serde_json::to_value(status(h)).unwrap();
            assert_eq!(s["phase"], "disabled");
            assert_eq!(s["distribution"], "nexus");
            assert_eq!(s["page"], distribution::NEXUS_PAGE);
            assert_eq!(s["current"], current.as_str());
            assert_eq!(s["auto"], false);
            assert_eq!(s["install"]["inPlace"], false);
            assert_eq!(s["install"]["kind"], "unbundled");
            assert!(s["available"].is_null() && s["ready"].is_null() && s["justUpdated"].is_null());
            assert_eq!(s["failures"], serde_json::json!([]));
            // the direct build's fields, so the frontend's UpdateStatus fits
            for k in ["channel", "buildChannel", "beta", "switching", "beforeBeta", "checked", "progress", "skipped", "taskId", "error"] {
                assert!(s.get(k).is_some(), "{k} missing");
            }
            // never a test build, and its channel follows the version
            assert_eq!((s["buildChannel"].as_str(), s["beta"].is_null()), (s["channel"].as_str(), true));
            // what an install, a switch and a restart answer: the player's way to a new version is the Nexus page
            let e = super::super::linked().err().expect("a launcher without a self-update installs nothing");
            assert_eq!((e.code, e.message.as_str()), (ErrorCode::Unsupported, NO_SELF_UPDATE));
            assert_eq!(e.detail, Some(distribution::NEXUS_PAGE.into()));
        }

        #[test]
        fn channel_follows_the_version() {
            assert_eq!(disabled("0.2.0-dev.15").channel, "dev");
            assert_eq!(disabled("0.2.0").channel, "stable");
        }
    }
}
