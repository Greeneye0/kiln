//! What this launcher program is (kiln_launcher_lib::program): the stamps of its build (build.rs) and the capabilities it
//! links. The self-update is in the direct program only (feature `self-update`); without the feature nothing of it is in
//! here, not even its crate. main.rs and the tests of the program (tests/) use this file.

use kiln_launcher_lib::program::{ModUpdates, PairedRuntime, Program, SelfUpdate};

// The release check requires exactly one of these in every launcher program (tools/release/lib/release.py BUILD_MARKERS).
#[cfg(feature = "self-update")]
const DISTRIBUTION_MARKER: &str = "KILN-LAUNCHER-DISTRIBUTION:direct:self-update=1";
#[cfg(not(feature = "self-update"))]
const DISTRIBUTION_MARKER: &str = "KILN-LAUNCHER-DISTRIBUTION:nexus:self-update=0";

#[cfg(feature = "self-update")]
const SELF_UPDATE: Option<&dyn SelfUpdate> = Some(&kiln_launcher_update::DirectUpdate);
#[cfg(not(feature = "self-update"))]
const SELF_UPDATE: Option<&dyn SelfUpdate> = None;

#[cfg(feature = "self-update")]
const MOD_UPDATES: Option<&dyn ModUpdates> = Some(&kiln_launcher_update::DirectUpdate);
#[cfg(not(feature = "self-update"))]
const MOD_UPDATES: Option<&dyn ModUpdates> = None;

// build.rs checks that the pin belongs to this program. A developer's direct build can have an empty pin.
#[cfg(feature = "runtime-fetch")]
fn runtime() -> (&'static str, Option<&'static dyn PairedRuntime>) {
    static PINNED: kiln_launcher_runtime::Pinned =
        kiln_launcher_runtime::Pinned::new(include_str!(concat!(env!("OUT_DIR"), "/kiln-runtime-pin.json")));
    ("KILN-LAUNCHER-RUNTIME:fetch", Some(&PINNED))
}

#[cfg(not(feature = "runtime-fetch"))]
fn runtime() -> (&'static str, Option<&'static dyn PairedRuntime>) {
    ("KILN-LAUNCHER-RUNTIME:carried", None)
}

pub fn this_program() -> Program {
    let (runtime_marker, runtime) = runtime();
    Program {
        version: kiln_stamp::version!(),
        commit: env!("KILN_GIT_COMMIT"),
        channel: env!("KILN_LAUNCHER_BUILD_CHANNEL"),
        beta: env!("KILN_LAUNCHER_BUILD_BETA"),
        base_release: env!("KILN_LAUNCHER_BUILD_BASE_RELEASE"),
        distribution_marker: DISTRIBUTION_MARKER,
        runtime_marker,
        runtime,
        self_update: SELF_UPDATE,
        mod_updates: MOD_UPDATES,
        context: || tauri::generate_context!(),
    }
}
