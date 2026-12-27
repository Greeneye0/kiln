//! What a launcher program brings to this library. The library is one build for every program and every release: it holds
//! no version and nothing that belongs to one kind of launcher only. The program (launcher/src-tauri/src/main.rs, a few
//! lines) says those things once, first thing in its `main` ([`set`]):
//! - what it was built as: Kiln's version, the commit, the channel, a test build's beta number, its distribution marker,
//!   Tauri's embedded config;
//! - the capabilities that only some programs have. Each one is a trait here, a crate of its own that implements it, and
//!   an `Option` in [`Program`]. Only a program that links the crate can fill it in, so the program without it (the
//!   Nexus Mods build) holds neither its code nor its addresses: the linker never sees them. The direct program brings
//!   [`SelfUpdate`], [`ModUpdates`] and [`PairedRuntime`].
//!
//! Reading the program before `main` said it stops the process with a message; it is never an empty answer. This
//! library's own unit tests have no `main`: there it is a program without any capability, as the Nexus Mods build.

use crate::pair::{Chosen, Listed};
use kiln_manage::bundle::{RuntimeBundle, RuntimeManifest};
use kiln_manage::manifest::RunSide;
use kiln_manage::paths::DataDirs;
use kiln_manage::task::Progress;
use kiln_manage::Error;
use serde::Serialize;
use serde_json::value::RawValue;
use std::future::Future;
use std::pin::Pin;
use std::sync::OnceLock;
use std::time::Duration;
use tauri::{AppHandle, Builder, Wry};

pub struct Program {
    /// Kiln's version: `kiln_stamp::version!()`. [`set`] hands it to kiln-manage, everything reads it there
    /// (`kiln_manage::version`).
    pub version: &'static str,
    /// The commit it was built from (7 digits; empty when the build could not know it).
    pub commit: &'static str,
    /// The channel it was made for (`KILN_LAUNCHER_CHANNEL`): `stable`, `dev`, `beta`, or empty: the version decides.
    pub channel: &'static str,
    /// A test build's beta number (`KILN_LAUNCHER_BETA`), else empty.
    pub beta: &'static str,
    /// A test build: the release it follows (`KILN_LAUNCHER_BASE_RELEASE`), else empty.
    pub base_release: &'static str,
    /// The words the release check looks for in the program file (tools/release/lib/release.py `BUILD_MARKERS`). They
    /// are written in the program, never here: a launcher holds exactly one.
    pub distribution_marker: &'static str,
    /// How the launcher gets its runtime, for the release scanner.
    pub runtime_marker: &'static str,
    /// None when the program carries its runtime.
    pub runtime: Option<&'static dyn PairedRuntime>,
    /// The self-update; None: this launcher never updates itself (Nexus Mods).
    pub self_update: Option<&'static dyn SelfUpdate>,
    /// Installing mod updates; None: this launcher never installs mod updates (Nexus Mods).
    pub mod_updates: Option<&'static dyn ModUpdates>,
    /// The app as tauri.conf.json makes it: `tauri::generate_context!()`, with the pages and a release build's version.
    pub context: fn() -> tauri::Context,
}

/// The `context` of a test that opens no app.
pub fn no_context() -> tauri::Context {
    panic!("this test has no app: its program brings no tauri::generate_context!()")
}

impl Program {
    /// (dev.29) The beta number as a number, None for every build that is no test build.
    pub fn beta(&self) -> Option<u32> {
        self.beta.parse().ok().filter(|n| *n > 0)
    }
}

static PROGRAM: OnceLock<Program> = OnceLock::new();

/// Says what this program is, Kiln's version with it. Once, before anything else of the library runs. [`crate::run`] takes
/// what it gives back, so a launcher that forgets this does not compile.
pub fn set(program: Program) -> &'static Program {
    let version = program.version;
    assert!(PROGRAM.set(program).is_ok(), "the launcher said twice what it is: only its main may call program::set, once");
    kiln_manage::buildinfo::set(version);
    if let Some(u) = get().mod_updates {
        u.register();
    }
    get()
}

/// This program.
pub fn get() -> &'static Program {
    #[cfg(test)]
    return PROGRAM.get_or_init(|| Program {
        version: kiln_manage::version(), commit: "", channel: "", beta: "", base_release: "",
        distribution_marker: "KILN-LAUNCHER-DISTRIBUTION:nexus:self-update=0",
        runtime_marker: "KILN-LAUNCHER-RUNTIME:carried",
        runtime: None,
        self_update: None,
        mod_updates: None,
        context: no_context,
    });
    #[cfg(not(test))]
    PROGRAM.get().expect("the launcher library was used before the program said what it is: its main calls kiln_launcher_lib::program::set first")
}

/// The update status as the page gets it (`update_status`, `kiln://update`): JSON as the self-update wrote it. The library
/// only hands it on, so it does not know the fields.
#[derive(Debug, Clone, Serialize)]
#[serde(transparent)]
pub struct UpdateStatus(Box<RawValue>);

impl UpdateStatus {
    pub fn of(status: &impl Serialize) -> Result<UpdateStatus, Error> {
        serde_json::value::to_raw_value(status).map(UpdateStatus)
            .map_err(|e| Error::new(kiln_manage::ErrorCode::Internal, e.to_string()))
    }
}

/// The Kiln a newer launcher brings: what a mod update that needs a newer Kiln can be told about it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Offered {
    /// Its runtime's version, else its own.
    pub version: String,
    /// Its mod API, when its release says it.
    pub api: Option<String>,
}

/// The self-update of the direct builds (crate kiln-launcher-update; docs/kiln/launcher/releasing.md, "The two builds").
/// The commands of commands/update.rs, the start-up steps and the status feed reach it through this.
pub trait SelfUpdate: Sync {
    /// Adds the updater plugin, before the app is built.
    fn plugin(&self, app: Builder<Wry>) -> Builder<Wry>;
    /// This start's state, then the automatic checks. Once, when the data folder is free.
    fn start(&self, app: AppHandle);
    /// Waits up to `max` for [`start`](Self::start) (blocks the thread); true once it ran.
    fn wait_started(&self, max: Duration) -> bool;
    fn status(&self) -> Result<UpdateStatus, Error>;
    /// The Kiln the newer launcher of the last check brings; None: no newer one is known. No request.
    fn offered(&self) -> Option<Offered>;
    /// Asks the update sources now; `manual`: the player asked.
    fn check<'a>(&'a self, app: &'a AppHandle, manual: bool) -> Pin<Box<dyn Future<Output = Result<UpdateStatus, Error>> + Send + 'a>>;
    /// Downloads, verifies and installs the update as a task; its id.
    fn install(&self, app: &AppHandle) -> Result<String, Error>;
    /// The same for a switch to `channel` that the player started; an unknown channel is refused.
    fn switch(&self, app: &AppHandle, channel: &str, restore: bool) -> Result<String, Error>;
    /// Restarts into the update that is ready. Returns only on failure.
    fn restart(&self, app: &AppHandle) -> Result<(), Error>;
    fn skip(&self, app: &AppHandle, version: Option<String>) -> Result<UpdateStatus, Error>;
    fn ack(&self, app: &AppHandle) -> Result<UpdateStatus, Error>;
    /// Sends the status again when something it holds is known only now (the shipped runtime), once it has started.
    fn emit_if_started(&self, app: &AppHandle);
    /// The id updates compare: `version`, and a test build's beta number.
    fn this_build(&self, version: &str) -> String;
    /// Is the build `remote` an update for `current` (ids: [`this_build`](Self::this_build)) on `channel`?
    fn accepts(&self, current: &str, remote: &str, channel: &str) -> bool;
    /// `--selftest`'s look at the update sources: a line for the report.
    fn selftest(&self) -> Result<String, String>;
}

/// A launcher that downloads its runtime supplies this implementation. Otherwise [`crate::pair::Carried`] handles
/// the bundles that are already on disk.
pub trait PairedRuntime: Sync {
    fn version(&self) -> Option<&str>;
    fn bundles(&self, d: &DataDirs) -> Result<Vec<RuntimeBundle>, Error>;
    fn listed(&self, d: &DataDirs) -> Result<Vec<Listed>, Error>;
    fn find(&self, d: &DataDirs, version: &str) -> Result<(RuntimeBundle, RuntimeManifest), Error>;
    fn knows(&self, side: RunSide, sha256: &str) -> Option<bool>;
    fn ready(&self, d: &DataDirs, version: &str, p: &mut dyn Progress) -> Result<Chosen, Error>;
    fn import(&self, d: &DataDirs, zip: &std::path::Path) -> Result<RuntimeBundle, Error>;
    fn start(&'static self, app: &AppHandle);
    fn selftest(&self) -> Result<String, String>;
}

/// Installing mod updates (direct builds only; implemented by crate `kiln-launcher-update` on top of `kiln-mod-updates`).
pub trait ModUpdates: Sync {
    /// Registers `kiln-mod-updates`'s hooks (`BeforeUpdate`, `waiting_updates`) with `kiln-manage`. Called once from [`set`].
    fn register(&self);
    /// Startup recovery and any queued updates whose game closed while no launcher ran.
    fn startup(&self, app: AppHandle, dirs: &kiln_manage::paths::DataDirs);
    /// Applies updates that waited for a game to close.
    fn after_close(&self, app: AppHandle);
    /// Cancels any running automatic mod-update pass (Play does not wait for it).
    fn stop_automatic(&self);
    /// Tauri command names this capability handles.
    fn commands(&self) -> &'static [&'static str];
    /// Dispatches a Tauri invoke for one of [`commands`](Self::commands).
    fn invoke(&self, invoke: tauri::ipc::Invoke<Wry>) -> bool;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_library_alone_has_no_capability() {
        assert!(get().self_update.is_none());
        assert!(get().mod_updates.is_none());
        assert!(get().runtime.is_none());
        assert_eq!((get().commit, get().channel, get().beta, get().base_release), ("", "", "", ""));
    }

    #[test]
    fn a_beta_number_is_a_number_above_zero() {
        let beta = |beta| Program { version: "0.2.0-dev", commit: "", channel: "beta", beta, base_release: "", distribution_marker: "", runtime_marker: "", runtime: None, self_update: None, mod_updates: None, context: no_context }.beta();
        assert_eq!([beta("3"), beta("12"), beta(""), beta("0"), beta("x")], [Some(3), Some(12), None, None, None]);
    }

    #[test]
    #[should_panic(expected = "said twice")]
    fn a_second_program_is_refused() {
        get();
        set(Program { version: "0.2.0-dev", commit: "abc1234", channel: "", beta: "", base_release: "", distribution_marker: "", runtime_marker: "", runtime: None, self_update: None, mod_updates: None, context: no_context });
    }

    #[test]
    fn a_status_is_handed_on_as_it_was_written() {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Status { zeta: u32, alpha: Option<String>, build_channel: &'static str, progress: f64 }
        let s = Status { zeta: 1, alpha: None, build_channel: "dev", progress: 0.1 };
        // the order of the fields and the numbers' digits too
        assert_eq!(serde_json::to_string(&UpdateStatus::of(&s).unwrap()).unwrap(), serde_json::to_string(&s).unwrap());
    }
}
