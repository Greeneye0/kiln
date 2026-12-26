//! Installing mod updates in the Kiln Launcher (direct builds only).
//!
//! Moved out of `kiln-manage` so that both launcher programs (direct and Nexus Mods) link the exact same build of
//! `kiln-manage` and `kiln-launcher-lib`. Programs that link this crate call [`register`] once at startup (next to
//! `kiln_manage::buildinfo::set`) so `kiln_manage::kept` and `kiln_manage::library` delegate to [`before`] and
//! [`apply::needed`].
//!
//! | module | what |
//! |---|---|
//! | `apply` | an update from the check's answer to the profile: plan, download, switch, the queue for when a game runs, repair after a crash |
//! | `before` | what a switch replaces, copied first: settings and the mods' own data, and Undo, which puts them back |
//! | `history` | which mods changed version in a profile, when, and what was undone |
//! | `choice` | what the player chose for each mod: Automatic, Ask or Stay, and the switches for all of them |
//! | `auto` | updates that install themselves: every rule they have to pass, one pass over a profile, why a mod waits |

pub mod apply;
pub mod auto;
pub mod before;
pub mod choice;
pub mod history;

// Internal shims so the files moved from `kiln_manage::updates::*` keep their paths intact.
use kiln_manage::updates::{coordinator, lock, receipt, root_of, status, STALE_AFTER_SECS};
use kiln_manage::for_updates as mod_size;
#[cfg(test)]
use kiln_manage::CLIENT_APP_ID;
use kiln_manage::{
    admin, bundle, crucible, data_folder, engine_mods, fetch, game, hash, install, kept, library, logs, manifest, mod_package, mod_settings,
    modpack, net, nexus, paths, proc, profile, publish, quick, release_binding, resolver, semver, server, settings_files, start_failures, state,
    steam, task, util, version, Error, ErrorCode, Result, SERVER_APP_ID,
};

mod durable {
    pub(crate) use kiln_manage::for_updates::{flush_contents, rename_dir};
}

mod updates {
    pub(crate) use crate::{apply, auto, before, choice, history};
    pub(crate) use kiln_manage::updates::*;
}

struct Hooks;

impl kiln_manage::updates::BeforeUpdate for Hooks {
    fn prune(&self, dirs: &kiln_manage::paths::DataDirs) {
        before::prune(dirs);
    }

    fn follow(
        &self,
        dirs: &kiln_manage::paths::DataDirs,
        profile: &kiln_manage::profile::Profile,
        changes: &[(kiln_manage::manifest::ModKind, kiln_manage::profile::ProfileMod, kiln_manage::profile::ProfileMod)],
        data_from_before: &[String],
    ) -> Box<dyn kiln_manage::updates::Follow> {
        Box::new(before::follow(dirs, profile, changes, data_from_before))
    }

    fn after_place(
        &self,
        dirs: &kiln_manage::paths::DataDirs,
        profile: &kiln_manage::profile::Profile,
        game: &std::path::Path,
    ) -> Vec<String> {
        before::after_place(dirs, profile, game)
    }

    fn needed(&self, dirs: &kiln_manage::paths::DataDirs) -> kiln_manage::Result<Vec<(String, kiln_manage::library::LibraryRef)>> {
        apply::needed(dirs)
    }
}

/// Registers this crate's hooks (`BeforeUpdate` and `waiting_updates`) with `kiln-manage`.
/// Called once at startup by launcher programs that link this crate, and idempotent in tests.
pub fn register() {
    kiln_manage::updates::register_before(&Hooks);
}
