//! Newer versions of installed mods: the check that finds them, and the launcher's own updates.
//!
//! A check asks whether a newer version is published, and where. It only reads: it downloads no mod, installs none,
//! changes no profile and reloads nothing. Nothing in the game makes a request: only the launcher and
//! `kiln updates check` call this module. (`crate::crucible::mod_updates::install` is the player's "Install" of a
//! Crucible candidate, outside the check.)
//!
//! Installing what a check found lives in its own crate (`kiln-mod-updates`), which only the launcher that updates
//! itself links. A build without that crate has none of that code and registers no [`BeforeUpdate`] hook.
//!
//! | module | what |
//! |---|---|
//! | [`status`] | [`ModUpdateStatus`]: the one result per installed mod that the CLI prints and the launcher shows |
//! | [`receipt`] | source receipts (`<data>/updates/receipts.json`): what Kiln saw when a mod was installed or imported, the source accepted for a mod, manual mappings, the migration of Nexus install records |
//! | [`coordinator`] | which source a mod has (manual mapping, then receipt, then manifest), the confirmation a changed source needs, the fan-out to providers, one result set |
//! | [`github_select`] | which release of a GitHub repository is a mod's newest version and how it compares with the installed one: pure functions, no request |
//! | [`github`] | the GitHub provider: anonymous reads of a repository's releases, at most one small metadata file per check, never a mod's zip |
//! | [`cache`] | what checks remember (`<data>/updates/cache.json`): the last answer per source, its validators, waits after failures and request limits |
//! | [`nexus`] | the Nexus Mods provider: the existing signed-in check of the catalog, unchanged, as statuses |
//! | [`crate::crucible::mod_updates`] | the Crucible provider: for mods with no source of their own, a newer version in a Crucible pack (the player's installed packs, then a bounded public search), shown with the pack and its creator; installed only when the player says so |
//! | `apply` | an update from the check's answer to the profile: plan, download, switch, the queue for when a game runs, repair after a crash |
//! | `before` | what a switch replaces, copied first: settings and the mods' own data, and Undo, which puts them back |
//! | `history` | which mods changed version in a profile, when, and what was undone |
//! | `choice` | what the player chose for each mod: Automatic, Ask or Stay, and the switches for all of them |
//! | `auto` | updates that install themselves: every rule they have to pass, one pass over a profile, why a mod waits |
//!
//! The rule every part keeps: a check that did not succeed never reads as "up to date". It is `unknown` with a
//! reason, or an earlier "update available" kept and marked stale.

pub mod cache;
pub mod coordinator;
pub mod github;
pub mod github_select;
pub mod nexus;
pub mod receipt;
pub mod status;

pub use coordinator::{check, CheckItem, CheckOptions, CheckReport, Target, UpdateProvider};
pub use receipt::{SourceIdentity, SourceReceipt};
pub use status::{CandidateIdentity, Compatibility, Coverage, CrucibleSource, ModUpdateStatus, Provider, SourceInfo, SourceOrigin, UnknownReason, UpdateState};
#[cfg(all(feature = "zip", feature = "http"))] // the crucible module's own gate (lib.rs): default builds have no Crucible
pub use crate::crucible::mod_updates::CrucibleProvider;

use crate::paths::DataDirs;
use crate::Result;
use std::path::PathBuf;

/// The version of the rules a receipt or a cached answer was made under (source selection, release selection,
/// comparison). Raised when a rule changes what an old record means; older records are then read as unbound.
pub const POLICY_VERSION: u32 = 3;

/// An answer older than this is stale: shown, marked, and never as "up to date". Also how often an automatic check
/// asks a provider about one source.
pub const STALE_AFTER_SECS: i64 = 24 * 60 * 60;

/// `<data>/updates`
pub fn root_of(dirs: &DataDirs) -> PathBuf {
    dirs.root.join("updates")
}

/// Serializes a read-modify-write of this folder's files across threads and processes (the launcher and the CLI).
#[doc(hidden)]
pub fn lock(dirs: &DataDirs) -> Result<crate::util::LockedFile> {
    let root = root_of(dirs);
    std::fs::create_dir_all(&root).map_err(crate::util::io_at(&root, "creating"))?;
    let path = root.join(".lock");
    let f = std::fs::OpenOptions::new().create(true).truncate(false).write(true).open(&path).map_err(crate::util::io_at(&path, "opening"))?;
    f.lock().map_err(crate::util::io_at(&path, "locking"))?;
    Ok(crate::util::LockedFile(f))
}

/// Prepared settings/data follow-up for a profile version change, implemented by `kiln-mod-updates`.
pub trait Follow: Send {
    fn failure(&self) -> Option<&crate::Error>;
    fn commit(self: Box<Self>) -> Vec<String>;
    fn abort(self: Box<Self>);
}

/// Hooks `kiln-manage` calls when a program links `kiln-mod-updates` (direct launcher builds).
/// Registered once at program start via [`register_before`]; when unregistered (Nexus Mods build, CLIs),
/// every call is a no-op / empty list, matching the build without mod-updates.
pub trait BeforeUpdate: Sync + Send {
    fn prune(&self, dirs: &DataDirs);
    fn follow(
        &self,
        dirs: &DataDirs,
        profile: &crate::profile::Profile,
        changes: &[(crate::manifest::ModKind, crate::profile::ProfileMod, crate::profile::ProfileMod)],
        data_from_before: &[String],
    ) -> Box<dyn Follow>;
    fn after_place(&self, dirs: &DataDirs, profile: &crate::profile::Profile, game: &std::path::Path) -> Vec<String>;
    fn needed(&self, dirs: &DataDirs) -> Result<Vec<(String, crate::library::LibraryRef)>>;
}

static BEFORE_UPDATE: std::sync::OnceLock<&'static dyn BeforeUpdate> = std::sync::OnceLock::new();

/// Registers the `kiln-mod-updates` hook for `kept` and `library::unused`. Idempotent.
pub fn register_before(hook: &'static dyn BeforeUpdate) {
    let _ = BEFORE_UPDATE.set(hook);
}

pub(crate) fn before_hook() -> Option<&'static dyn BeforeUpdate> {
    BEFORE_UPDATE.get().copied()
}
