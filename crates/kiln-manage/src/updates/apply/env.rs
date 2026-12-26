//! The games a profile runs in, the Kiln in each of them, and what a Library entry says about itself.

use super::Ctx;
use crate::game::{GameInstall, GameKind};
use crate::library::LibraryRef;
use crate::manifest::{Clients, KilnManifest, ModKind, RunSide, Side, KILN_ID, KILN_MANIFEST, NATIVE_MANIFEST};
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::resolver::ModState;
use crate::semver::{self, SemVersion, VersionRange};
use crate::updates::github_select::{self, Declared};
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

/// The `kiln` range of a Library entry that one of `games` does not meet, and would with an update of Kiln.
pub(super) fn needs_kiln(dirs: &DataDirs, r: &LibraryRef, games: &[Runtime]) -> Option<String> {
    kiln_range_where(&manifest(dirs, r)?, games, newer_helps)
}

/// The same for the mod API. Only a Kiln mod names one (a plain DLL's manifest is read as this launcher's own).
pub(super) fn needs_api(manifest: &KilnManifest, kind: ModKind, games: &[Runtime]) -> Option<String> {
    let d = declared(manifest, kind)?;
    games.iter().filter_map(|g| g.kiln.as_ref()).any(|(_, has)| github_select::asks_newer_kiln(&d, has, kind)).then_some(d.api_version)
}

/// What `manifest` asks for, as the player reads it ("mod API 0.2.x", "Kiln <1"), when one of `games` does not load it and
/// an update of Kiln is no help. It comes before [`needs_api`] and [`needs_kiln`]: another game's Kiln may be too old for
/// the same mod, and updating that one is no help either.
pub(super) fn older_kiln(manifest: &KilnManifest, kind: ModKind, games: &[Runtime]) -> Option<String> {
    declared(manifest, kind).and_then(|d| older_api(&d, kind, games))
        .or_else(|| kiln_range_where(manifest, games, |range, has| !range.satisfies_kiln(has) && !newer_helps(range, has)).map(|r| format!("Kiln {r}")))
}

/// [`older_kiln`] for what a source says before the download.
pub(super) fn older_api(d: &Declared, kind: ModKind, games: &[Runtime]) -> Option<String> {
    games.iter().filter_map(|g| g.kiln.as_ref()).any(|(_, has)| github_select::asks_older_kiln(d, has, kind)).then(|| asked(d, kind))
}

/// What a source's word on the Kiln is about: the mod API, or for a kind that names none its `kiln` range.
pub(super) fn asked(d: &Declared, kind: ModKind) -> String {
    format!("{} {}", if kind == ModKind::Kiln { "mod API" } else { "Kiln" }, d.api_version)
}

fn declared(manifest: &KilnManifest, kind: ModKind) -> Option<Declared> {
    (kind == ModKind::Kiln).then(|| Declared { side: manifest.side, api_version: manifest.api_version.clone() })
}

fn newer_helps(range: &VersionRange, has: &SemVersion) -> bool {
    semver::update_helps(range, has, crate::version(), |v| range.satisfies_kiln(v))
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::game::{PathMode, Platform};

    fn on(kilns: &[(&str, &str)]) -> Vec<Runtime> {
        let game = GameInstall {
            id: "g".into(), kind: GameKind::Client, path: "g".into(), exe: "enshrouded.exe".into(), app_id: crate::CLIENT_APP_ID, library: None,
            platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        };
        // (no version: a Kiln that cannot be told)
        kilns.iter().map(|(kiln, api)| Runtime { game: game.clone(), side: RunSide::Client, kiln: (!kiln.is_empty()).then(|| (kiln.to_string(), api.to_string())) }).collect()
    }

    const OLD: (&str, &str) = ("0.2.0-dev.33.1", "0.2.60");
    const NOW: (&str, &str) = ("1.0.0", "1.0.0");

    /// (what it is made for, the mod API to update for, the Kiln to update for)
    fn says(api: &str, kiln: &str, kilns: &[(&str, &str)]) -> (Option<String>, Option<String>, Option<String>) {
        let m = crate::manifest::parse_kiln(&format!(r#"{{"id": "lamp", "version": "1.0.0", "apiVersion": "{api}", "entryAssembly": "M.dll", "dependencies": {{"kiln": "{kiln}"}}}}"#)).unwrap();
        let games = on(kilns);
        (older_kiln(&m, ModKind::Kiln, &games), needs_api(&m, ModKind::Kiln, &games), kiln_range_where(&m, &games, newer_helps))
    }

    #[test]
    fn an_update_of_kiln_is_asked_for_only_where_it_helps() {
        let fits = (None, None, None);
        let older = |what: &str| Some(what.to_string());
        assert_eq!(says("0.2", ">=0.2", &[OLD, NOW]), fits);
        assert_eq!(says("0.2.x", "*", &[OLD]), fits);
        assert_eq!(says("0.2.x", "*", &[NOW]).0, older("mod API 0.2.x"));
        assert_eq!(says("0.2", "<1", &[NOW]).0, older("Kiln <1"));
        // one game's Kiln is too old for it and the other's too new, in either order
        for games in [[OLD, NOW], [NOW, OLD]] {
            assert_eq!(says("~0.2.70", "*", &games).0, older("mod API ~0.2.70"));
        }
        // the game's Kiln is before it, and the one an update brings is past it
        assert_eq!(says("~0.2.70", "*", &[OLD]), (older("mod API ~0.2.70"), None, None));
        assert_eq!(says("0.2", ">=0.2.0-dev.33.20 <0.3", &[OLD]), (older("Kiln >=0.2.0-dev.33.20 <0.3"), None, None));
        // a bare version is carried to 1.x
        assert_eq!(says("0.2.70", "*", &[OLD]), (None, older("0.2.70"), None));
        // a range with a gap: the next part is ahead
        assert_eq!(says("0.2.x || >=99", "*", &[NOW]), (None, older("0.2.x || >=99"), None));
        assert_eq!(says("0.2", "0.2.x || >=99", &[NOW]), (None, None, older("0.2.x || >=99")));
        // nothing is said about a Kiln that cannot be told
        assert_eq!(says("0.1.x", "<0.1", &[("", "")]), fits);
    }

    /// A plain DLL has no mod API: only its `kiln` range counts.
    #[test]
    fn a_plain_dll_asks_for_no_mod_api() {
        let native = |kiln: &str| {
            let text = format!(r#"{{"id": "glow", "version": "1.0.0", "dlls": ["glow.dll"], "kiln": "{kiln}"}}"#);
            crate::profile::native_as_manifest(&crate::manifest::parse_native(&text).unwrap())
        };
        let (old, now) = (on(&[OLD]), on(&[NOW]));
        assert_eq!((needs_api(&native(">=0.2"), ModKind::Native, &old), older_kiln(&native(">=0.2"), ModKind::Native, &old)), (None, None));
        assert_eq!(older_kiln(&native("<1"), ModKind::Native, &now).as_deref(), Some("Kiln <1"));
        // its source may say that range before the download
        let d = Declared { side: Side::Both, api_version: "0.2.x".into() };
        assert_eq!(older_api(&d, ModKind::Native, &now).as_deref(), Some("Kiln 0.2.x"));
    }
}
