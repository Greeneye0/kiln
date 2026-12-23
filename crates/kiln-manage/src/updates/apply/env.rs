//! The games a profile runs in, the Kiln in each of them, and what a Library entry says about itself.

use super::Ctx;
use crate::game::{GameInstall, GameKind};
use crate::library::LibraryRef;
use crate::manifest::{Clients, KilnManifest, ModKind, RunSide, Side, KILN_ID, KILN_MANIFEST, NATIVE_MANIFEST};
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::resolver::ModState;
use crate::semver::{SemVersion, VersionRange};
use crate::updates::status::Compatibility;
use crate::Result;

/// The largest manifest read for its author names.
const MAX_MANIFEST_BYTES: u64 = 2 * 1024 * 1024;

/// One game of a profile.
pub(super) struct Runtime {
    pub game: GameInstall,
    pub side: RunSide,
    /// The installed Kiln's version and mod API. None: this cannot be told, so no release is known to fit.
    pub kiln: Option<(String, String)>,
}

/// The games `profile` is written into, and the launcher's selected game.
pub(super) fn games(ctx: &Ctx, profile: &str) -> Result<Vec<Runtime>> {
    let mut games = crate::modpack::pack::games_of(ctx.dirs, profile)?;
    if let Some(g) = ctx.game
        && !games.iter().any(|x| x.id == g.id || x.path == g.path)
    {
        games.push(g.clone());
    }
    Ok(games
        .into_iter()
        .map(|game| {
            let side = if game.kind == GameKind::Server { RunSide::Server } else { RunSide::Client };
            let kiln = installed_kiln(ctx.dirs, &game);
            Runtime { game, side, kiln }
        })
        .collect())
}

/// A game the profile is loaded on that runs now.
pub(super) fn running(ctx: &Ctx, profile: &str) -> Result<Option<GameInstall>> {
    let running = ctx.running;
    crate::modpack::pack::running_game(ctx.dirs, profile, &mut |g| running(g))
}

/// The receipt's runtime, believed only while the core in the game is the one the receipt lists, with the mod API its
/// bundle declares.
pub(super) fn installed_kiln(dirs: &DataDirs, game: &GameInstall) -> Option<(String, String)> {
    let receipt = crate::install::read_receipt(&game.path).ok()??;
    let core = "kiln/kiln-core.dll";
    let listed = receipt.files.iter().find(|f| f.path == core)?;
    let (sha, _) = crate::hash::sha256_file(&game.path.join(core)).ok()?;
    if sha != listed.sha256 {
        return None;
    }
    let bundle = crate::bundle::find(dirs, &receipt.runtime.version).ok()?;
    let api = crate::bundle::read(&bundle.file).ok()?.api?;
    SemVersion::parse(&receipt.runtime.version).ok()?;
    Some((receipt.runtime.version, api))
}

/// The verdict over every game of the profile: `judge(side, api)` for each. One game that does not fit decides it, one
/// that cannot be told leaves it unknown, and without a game nothing is known.
pub(super) fn fit(games: &[Runtime], mut judge: impl FnMut(RunSide, &str) -> Compatibility) -> Compatibility {
    let mut all = !games.is_empty();
    for g in games {
        let verdict = match &g.kiln {
            Some((_, api)) => judge(g.side, api),
            None => Compatibility::Unknown,
        };
        match verdict {
            Compatibility::Incompatible => return Compatibility::Incompatible,
            Compatibility::Compatible => {}
            Compatibility::Unknown => all = false,
        }
    }
    if all { Compatibility::Compatible } else { Compatibility::Unknown }
}

// ------------------------------------------------------------------------------------------------ text from outside

/// The longest name shown, in characters.
const MAX_SHOWN: usize = 100;
/// The longest change notes a plan carries, in characters.
const MAX_NOTES: usize = 20_000;

/// A character that is not text to read: a control character, or a mark that turns the direction of the words around it.
fn unreadable(c: char) -> bool {
    crate::manifest::is_join_text_bad(c) || matches!(c, '\u{200e}' | '\u{200f}' | '\u{61c}')
}

fn capped(text: String, max: usize) -> String {
    match text.char_indices().nth(max) {
        Some((at, _)) => format!("{}…", text[..at].trim_end()),
        None => text,
    }
}

/// A name somebody else chose, as one line that cannot change the words around it.
pub(in crate::updates) fn shown(name: &str) -> String {
    let line: String = name.chars().filter(|c| !unreadable(*c)).collect();
    capped(line.split_whitespace().collect::<Vec<_>>().join(" "), MAX_SHOWN)
}

/// What an author wrote about a version, as plain text with its line breaks. None: nothing to read.
pub(super) fn change_notes(text: &str) -> Option<String> {
    // (cut before it is looked at: the text may be megabytes)
    let text: String = text.chars().take(4 * MAX_NOTES).filter(|c| *c != '\r' && !unreadable(*c)).collect();
    Some(capped(text.trim().to_string(), MAX_NOTES)).filter(|t| !t.is_empty())
}

// ------------------------------------------------------------------------------------------------ versions and entries

/// A version as updates compare it: a tag's leading `v` does not count.
pub(super) fn version_of(v: &str) -> Option<SemVersion> {
    SemVersion::try_parse(v.strip_prefix('v').unwrap_or(v))
}

/// `a` is a higher version than `b` (false when either is no version).
pub(in crate::updates) fn newer(a: &str, b: &str) -> bool {
    version_of(a).zip(version_of(b)).is_some_and(|(a, b)| a.compare(&b) == std::cmp::Ordering::Greater)
}

pub(in crate::updates) fn is(m: &ProfileMod, r: &LibraryRef) -> bool {
    m.version == r.version && m.hash == r.hash
}

pub(in crate::updates) fn in_library(dirs: &DataDirs, r: &LibraryRef) -> bool {
    crate::library::record(dirs, r).is_ok() && crate::library::path_of(dirs, r).is_ok_and(|p| p.exists())
}

pub(in crate::updates) fn name_of(dirs: &DataDirs, r: &LibraryRef) -> String {
    crate::library::record(dirs, r).ok().and_then(|x| x.name).map(|n| shown(&n)).filter(|n| !n.is_empty()).unwrap_or_else(|| r.id.clone())
}

/// A Library entry's manifest, for the kinds that have one with dependencies (a package's lies beside it).
pub(super) fn manifest(dirs: &DataDirs, r: &LibraryRef) -> Option<KilnManifest> {
    let folder = crate::library::path_of(dirs, r).ok()?;
    if folder.join(KILN_MANIFEST).is_file() {
        return crate::manifest::read_kiln(&folder).ok();
    }
    crate::manifest::read_native(&folder).ok().map(|n| crate::profile::native_as_manifest(&n))
}

/// The mods a Library entry needs: (id, versions).
pub(in crate::updates) fn needs(dirs: &DataDirs, r: &LibraryRef) -> Vec<(String, String)> {
    manifest(dirs, r)
        .map(|m| m.dependencies.into_iter().filter(|d| !d.optional && d.id != KILN_ID).map(|d| (d.id, d.range)).collect())
        .unwrap_or_default()
}

/// The `kiln` range of a Library entry that asks for a newer Kiln than one of `games` has: exactly the mods a cook lets
/// wait for an update of Kiln ([`VersionRange::asks_newer_kiln`]).
pub(super) fn needs_kiln(dirs: &DataDirs, r: &LibraryRef, games: &[Runtime]) -> Option<String> {
    kiln_range_where(&manifest(dirs, r)?, games, VersionRange::asks_newer_kiln)
}

/// The `kiln` range of `manifest` that the loader refuses in one of `games`: it asks for a newer Kiln or an older one.
pub(super) fn refuses_kiln(manifest: &KilnManifest, games: &[Runtime]) -> Option<String> {
    kiln_range_where(manifest, games, |range, has| !range.satisfies_kiln(has))
}

fn kiln_range_where(manifest: &KilnManifest, games: &[Runtime], says: impl Fn(&VersionRange, &SemVersion) -> bool) -> Option<String> {
    let text = manifest.kiln_range()?;
    let range = VersionRange::try_parse(text).ok()?;
    games.iter().filter_map(|g| SemVersion::try_parse(&g.kiln.as_ref()?.0)).any(|has| says(&range, &has)).then(|| text.to_string())
}

/// A server and its players need the same version of this mod.
pub(in crate::updates) fn shared_with_server(dirs: &DataDirs, r: &LibraryRef) -> bool {
    manifest(dirs, r).is_some_and(|m| m.side != Side::Client && m.players_clients() != Clients::None)
}

/// The authors an entry's own manifest names, for comparing. None: it names nobody, or there is no manifest of the
/// author's to read.
pub(in crate::updates) fn authors(dirs: &DataDirs, r: &LibraryRef) -> Option<Vec<String>> {
    let file = match r.kind {
        ModKind::Kiln => KILN_MANIFEST,
        ModKind::Native => NATIVE_MANIFEST,
        _ => "mod.json",
    };
    let folder = crate::library::path_of(dirs, r).ok()?;
    let (_, root) = crate::updates::coordinator::authored_manifest(&folder, file, MAX_MANIFEST_BYTES)?;
    crate::crucible::mod_updates::authors_of(&root.to_value())
}

// ------------------------------------------------------------------------------------------------ what a change breaks

/// A mod that loads with the profile as it is and would not after the change, or a new version that would not load.
pub(super) struct Break {
    pub kind: ModKind,
    pub id: String,
    /// The resolver's reason.
    pub reason: String,
}

/// What the change from `before` to `after` would stop from loading, in any game of the profile. A mod that already
/// fails to load is not counted: the change does not make it worse.
pub(super) fn breaks(ctx: &Ctx, games: &[Runtime], before: &Profile, after: &Profile) -> Result<Vec<Break>> {
    let mut out: Vec<Break> = Vec::new();
    let mut targets: Vec<(RunSide, Option<&std::path::Path>, Option<(&str, &str)>)> = games
        .iter()
        .map(|g| (g.side, Some(g.game.path.as_path()), g.kiln.as_ref().map(|(k, a)| (k.as_str(), a.as_str()))))
        .collect();
    if targets.is_empty() {
        targets.push((RunSide::Client, None, None));
    }
    let mut add = |kind: ModKind, id: &str, reason: &str| {
        if !out.iter().any(|b| b.kind == kind && b.id == id) {
            out.push(Break { kind, id: id.into(), reason: reason.into() });
        }
    };
    for (side, game, kiln) in targets {
        let was = crate::profile::resolve_against(ctx.dirs, before, side, game, kiln)?;
        let will = crate::profile::resolve_against(ctx.dirs, after, side, game, kiln)?;
        let failed_before = |id: &str| was.kiln.rejected.iter().any(|r| r.id == id && r.state == ModState::Failed);
        for r in &will.kiln.rejected {
            if r.state == ModState::Failed && !failed_before(&r.id) {
                add(ModKind::Kiln, &r.id, &r.reason);
            }
        }
        for n in will.native.iter().filter(|n| !n.enabled) {
            let switched_off = !after.mods.native.iter().any(|m| m.id == n.id && m.enabled);
            if !switched_off && !was.native.iter().any(|w| w.id == n.id && !w.enabled) {
                add(ModKind::Native, &n.id, n.reason.as_deref().unwrap_or("it would not load"));
            }
        }
    }
    Ok(out)
}
