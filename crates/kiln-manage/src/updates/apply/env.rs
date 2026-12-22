//! The games a profile runs in, and the Kiln in each of them.

use super::Ctx;
use crate::game::{GameInstall, GameKind};
use crate::manifest::{ModKind, RunSide, KILN_MANIFEST};
use crate::paths::DataDirs;
use crate::profile::Profile;
use crate::resolver::ModState;
use crate::updates::status::Compatibility;
use crate::Result;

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

/// A game of the profile that runs now, the selected one included.
pub(super) fn running(ctx: &Ctx, profile: &str) -> Result<Option<GameInstall>> {
    let running = ctx.running;
    crate::modpack::pack::running_game(ctx.dirs, profile, &mut |g| running(g))
}

/// The receipt's runtime, believed only while the core in the game is the one the receipt lists, with the mod API its
/// bundle declares.
fn installed_kiln(dirs: &DataDirs, game: &GameInstall) -> Option<(String, String)> {
    let receipt = crate::install::read_receipt(&game.path).ok()??;
    let core = "kiln/kiln-core.dll";
    let listed = receipt.files.iter().find(|f| f.path == core)?;
    let (sha, _) = crate::hash::sha256_file(&game.path.join(core)).ok()?;
    if sha != listed.sha256 {
        return None;
    }
    let bundle = crate::bundle::find(dirs, &receipt.runtime.version).ok()?;
    let api = crate::bundle::read(&bundle.file).ok()?.api?;
    crate::semver::SemVersion::parse(&receipt.runtime.version).ok()?;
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

/// The mod's manifest in a Library entry's folder, for the kinds that have one with dependencies.
pub(super) fn manifest_in(folder: &std::path::Path) -> Option<crate::manifest::KilnManifest> {
    if folder.join(KILN_MANIFEST).is_file() {
        return crate::manifest::read_kiln(folder).ok();
    }
    crate::manifest::read_native(folder).ok().map(|n| crate::profile::native_as_manifest(&n))
}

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
