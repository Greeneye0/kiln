//! A world that was loaded without things from mods it was saved with (since `0.2.0-dev.33.23`): placeable things of a mod, and
//! items that may have been in its chests. Whatever of them was in the world, the game leaves out, with what was inside, and the
//! world's next save makes that final. Kiln's record names the kinds of things, not where or how many were placed.
//!
//! Placed things Kiln kept as plain ones of the game (a stand-in under the thing's own GUID) are not lost; they are said too.
//!
//! Kiln.Content sees it at the world's load and copies the world first (managed/services/Kiln.Content/GameDataMissing.Placed.cs).
//! This check reads its lines of the latest boot in `kiln/logs/kiln.log`:
//! - `missing gamedata: world <id> was saved with things from mods that this start does not have. Placeable things: <mod> (not
//!   loaded): <names>; and items that may have been in its chests: <mod> (...): <names>. Whatever of them ...` (with only items:
//!   `Items that may have been in its chests: ...`)
//! - `missing gamedata: world <id> holds things from mods that this start does not have, which stay in it as plain ones of the
//!   game until the mod is back: <mod> (...): <names>[. Kiln copies the world first all the same]`
//! - `missing gamedata: the copy of world <id> from before that is kiln/backups/new-build/<copy> in the game folder ...`
//! - `missing gamedata: world <id> is NOT copied (<why>). ...`
//!
//! A start whose worlds have everything says none of them, so the finding goes with the next start: by then the things are
//! back, or the world was saved without them and the copy is in the backups list.

use super::{Check, DoctorFinding, Fix, FixKind};
use crate::logs;
use crate::report::Level;
use std::collections::BTreeMap;
use std::path::Path;

const PREFIX: &str = "missing gamedata: ";
const COPIES: &str = "kiln/backups/new-build/";
const SAVED_WITH: &str = "was saved with things from mods that this start does not have. ";
const KEPT: &str = "holds things from mods that this start does not have, which stay in it as plain ones of the game until the mod is back: ";
/// What follows the things on the KEPT line when nothing else is missing.
const KEPT_COPY: &str = ". Kiln copies the world first all the same";
const PLACED: &str = "Placeable things: ";
const ITEMS: &str = "items that may have been in its chests: ";
/// ITEMS when they come first.
const ITEMS_FIRST: &str = "Items that may have been in its chests: ";
/// What Kiln.Content says about the mod itself, behind its id. The finding's steps cover both.
const MOD_STATES: [&str; 2] = [" (not loaded): ", " (loaded, but without these: see its errors and warnings above): "];

/// One world of the latest boot, as its lines say.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct WorldLoss {
    /// `chestmod: Big Chest, Small Chest; benchmod: Bench`; empty: nothing placed.
    pub placed: String,
    /// The same for items.
    pub items: String,
    /// Placed things that stand as plain ones of the game until their mod is back.
    pub kept: String,
    /// The copy's folder in the game folder.
    pub copy: Option<String>,
    /// Why there is no copy.
    pub not_copied: Option<String>,
}

fn by_mod(text: &str) -> String {
    MOD_STATES.iter().fold(text.to_string(), |t, state| t.replace(state, ": "))
}

/// The worlds of the latest boot in kiln.log's `text` that were loaded without things from mods, by world id.
pub fn parse(text: &str) -> BTreeMap<String, WorldLoss> {
    let mut worlds: BTreeMap<String, WorldLoss> = BTreeMap::new();
    for line in text.lines() {
        let Some(parsed) = logs::parse_line(line) else { continue };
        if parsed.source != "kiln" {
            continue;
        }
        let body = parsed.message.trim();
        if body.starts_with("Kiln ") && body.contains(" starting") {
            worlds.clear();
            continue;
        }
        let Some(body) = body.strip_prefix(PREFIX) else { continue };
        if let Some((id, folder)) = body.strip_prefix("the copy of world ").and_then(|b| b.split_once(" from before that is ")) {
            let folder = folder.split_once(" in the game folder").map_or("", |(f, _)| f);
            if folder.strip_prefix(COPIES).is_some_and(|name| !name.is_empty() && name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-'))
                && let Some(world) = worlds.get_mut(id)
            {
                world.copy = Some(folder.to_string());
                world.not_copied = None;
            }
        } else if let Some((id, rest)) = body.strip_prefix("world ").and_then(|b| b.split_once(' ')) {
            if let Some(what) = rest.strip_prefix(SAVED_WITH).and_then(|r| r.split_once(". Whatever of them")).map(|(what, _)| what) {
                let (placed, items) = match what.split_once(&format!("; and {ITEMS}")) {
                    Some((placed, items)) => (placed, items),
                    None => what.strip_prefix(ITEMS_FIRST).map_or((what, ""), |items| ("", items)),
                };
                let placed = by_mod(placed.strip_prefix(PLACED).unwrap_or(placed));
                worlds.insert(id.to_string(), WorldLoss { placed, items: by_mod(items), ..Default::default() });
            } else if let Some(what) = rest.strip_prefix(KEPT) {
                // comes after the line of what is lost, when the world has one
                worlds.entry(id.to_string()).or_default().kept = by_mod(what.strip_suffix(KEPT_COPY).unwrap_or(what));
            } else if let Some(why) = rest.strip_prefix("is NOT copied (").and_then(|r| r.split_once("). ")).map(|(why, _)| why)
                && let Some(world) = worlds.get_mut(id)
            {
                world.not_copied = Some(why.to_string());
                world.copy = None;
            }
        }
    }
    worlds
}

/// Every world's `what`, each said once.
fn all<'a>(worlds: &'a BTreeMap<String, WorldLoss>, what: impl Fn(&'a WorldLoss) -> &'a str) -> String {
    let mut seen: Vec<&str> = worlds.values().map(what).filter(|w| !w.is_empty()).collect();
    seen.sort_unstable();
    seen.dedup();
    seen.join("; ")
}

pub fn findings_from(worlds: &BTreeMap<String, WorldLoss>) -> Option<DoctorFinding> {
    if worlds.is_empty() {
        return None;
    }
    let (placed, items, kept) = (all(worlds, |w| &w.placed), all(worlds, |w| &w.items), all(worlds, |w| &w.kept));
    if placed.is_empty() && items.is_empty() {
        return Some(kept_finding(kept));
    }
    let folder = all(worlds, |w| w.copy.as_deref().unwrap_or_default());
    let why = all(worlds, |w| w.not_copied.as_deref().unwrap_or_default());
    // neither: the log ends before Kiln said how the copy went
    let reason = if !why.is_empty() { "notCopied" } else if !folder.is_empty() { "copied" } else { "unknown" };
    let mut text = String::from(
        "The world was saved with these things from mods, and this start does not have them. Whatever of them was in the world, the game left out, with everything inside it, and the world's next save makes that final. If you removed the mod on purpose, there is nothing to do.");
    let mut args = BTreeMap::from([("reason".to_string(), reason.to_string())]);
    for (key, value, words) in [
        ("placed", placed, "Placeable things"),
        ("items", items, "Items that may have been in its chests"),
        ("kept", kept, "Still there as plain ones of the game until the mod is back"),
        ("folder", folder, "Kiln copied the world from before that to"),
        ("why", why, "Kiln could not copy the world first"),
    ] {
        if !value.is_empty() {
            text.push_str(&format!(" {words}: {value}."));
            args.insert(key.into(), value);
        }
    }
    let steps: &[&str] = if reason == "copied" {
        &[
            "Close the game, or stop the server. Don't play on in this world first: the copy has nothing of what happens after it was made.",
            "Install the missing mod again. If it is installed but had errors, update or repair it.",
            "On the Saves page (for a server: its Backups page), restore the copy marked \"safety copy for mod content\". It puts back this world only.",
            "Start through Kiln again.",
        ]
    } else {
        &[
            "Copy your save folder to a safe place before you play on: its \"backup\" folder has the game's own older saves.",
            "Install the missing mod again. If it is installed but had errors, update or repair it.",
            "If the things are gone, put back a save from before that, then start through Kiln again.",
        ]
    };
    Some(finding(
        if reason == "notCopied" { Level::Problem } else { Level::Warning },
        "A world was loaded without mod content it was saved with",
        text,
        args,
        steps,
    ))
}

/// Only placed things that stand as plain ones: nothing was lost.
fn kept_finding(kept: String) -> DoctorFinding {
    finding(
        Level::Warning,
        "A mod is missing: what it placed stands as plain things",
        format!(
            "This start does not have a mod whose things are placed in a world. Nothing of them is lost: they stand there as plain ones of the game, with what is in them, until the mod is back. The mod's own locks and rules do not hold meanwhile. Kept as plain ones: {kept}."
        ),
        BTreeMap::from([("reason".to_string(), "kept".to_string()), ("kept".to_string(), kept)]),
        &["Install the missing mod again. If it is installed but had errors, update or repair it.", "Start through Kiln again."],
    )
}

fn finding(level: Level, title: &str, text: String, args: BTreeMap<String, String>, steps: &[&str]) -> DoctorFinding {
    DoctorFinding {
        id: "missing-content".into(),
        check: Check::MissingContent,
        level,
        title: title.into(),
        text,
        args,
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps: steps.iter().map(|s| s.to_string()).collect(),
            token: String::new(),
            blocked: None,
        }),
        fingerprint: None,
    }
}

/// Runs the check against the bounded tail of `<game>/kiln/logs/kiln.log` (read-only).
pub(crate) fn check(game: &Path) -> Option<DoctorFinding> {
    let path = super::game_file(game, "kiln/logs/kiln.log").ok()??;
    if !std::fs::symlink_metadata(&path).is_ok_and(|m| m.is_file()) {
        return None;
    }
    findings_from(&parse(&logs::read_path(&path, None, Some(crate::report::KILN_LOG_MAX)).ok()?.text))
}

/// The support report's finding: what is missing and where the copy is. Why there is none can name the player's folders, so it
/// stays in kiln.log, which the report redacts.
pub(crate) fn report_finding(text: &str) -> Option<crate::report::Finding> {
    let worlds = parse(text);
    let found = findings_from(&worlds)?;
    let part = |key: &str, words: &str| found.args.get(key).map(|v| format!(" {words}: {v}.")).unwrap_or_default();
    if found.args["reason"] == "kept" {
        return Some(crate::report::Finding {
            id: found.id.clone(),
            level: found.level,
            text: format!("At the last start a mod was missing whose things are placed in a world; they stand there as plain ones, nothing lost.{}", part("kept", "Kept")),
        });
    }
    Some(crate::report::Finding {
        id: found.id.clone(),
        level: found.level,
        text: format!(
            "At the last start a world was loaded without things from mods it was saved with; whatever of them was in it is gone with its next save.{}{}{}{}{}",
            part("placed", "Placeable things"),
            part("items", "Items that may have been in its chests"),
            part("kept", "Still there as plain ones"),
            part("folder", "Kiln copied the world from before that to"),
            if found.args["reason"] == "notCopied" { " Kiln could not copy the world first (kiln.log says why)." } else { "" },
        ),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    const A: &str = "11111111-2222-4333-8444-555555555555";
    const B: &str = "22222222-2222-4333-8444-555555555555";

    // The lines as managed/tests/Kiln.Contract.Tests/MissingPlacedTests.cs holds them.
    fn boot(lines: &[String]) -> String {
        let mut log = "[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.23 starting (pid 42)\n".to_string();
        for l in lines {
            log.push_str(&format!("[W 12:00:09.000] [kiln] missing gamedata: {l}\n"));
        }
        log
    }
    fn misses(id: &str, what: &str) -> String {
        format!("world {id} was saved with things from mods that this start does not have. {what}. Whatever of them was placed in it, or lay in its chests, the game left out when it loaded the world, with what was inside. Its next save makes that final, so Kiln copies the world first")
    }
    fn copied(id: &str, copy: &str) -> String {
        format!("the copy of world {id} from before that is kiln/backups/new-build/{copy} in the game folder (3 ms). To have the things back: stop the game or the server, ...")
    }
    const CHEST: &str = "Placeable things: chestmod (not loaded): Big Chest";

    #[test]
    fn a_copied_world_names_the_things_and_the_copy() {
        let log = boot(&[misses(A, CHEST), copied(A, "20261220T120000Z-missing-mods")]);
        let f = findings_from(&parse(&log)).unwrap();
        assert_eq!((f.id.as_str(), f.check, f.level), ("missing-content", Check::MissingContent, Level::Warning));
        assert_eq!(f.args["reason"], "copied");
        assert_eq!(f.args["placed"], "chestmod: Big Chest");
        assert_eq!(f.args["folder"], "kiln/backups/new-build/20261220T120000Z-missing-mods");
        assert!(!f.args.contains_key("items") && !f.args.contains_key("why"));
        assert!(f.text.contains("chestmod: Big Chest") && f.text.contains("20261220T120000Z-missing-mods"));
        assert_eq!(f.fix.unwrap().steps.len(), 4);
    }

    #[test]
    fn a_world_without_a_copy_is_a_problem_and_the_report_leaves_the_reason_out() {
        let what = "Placeable things: chestmod (loaded, but without these: see its errors and warnings above): Big Chest; and items that may have been in its chests: gemmod (not loaded): Star Gem, Ruby";
        let log = boot(&[misses(A, what), format!("world {A} is NOT copied (1.2 GiB free on the disk of C:\\Users\\player\\Enshrouded (Steam)\\kiln; the copy needs 3 GiB). Whatever the world held of the missing things is gone from it with its next save. Copy ...")]);
        let f = findings_from(&parse(&log)).unwrap();
        assert_eq!((f.level, f.args["reason"].as_str()), (Level::Problem, "notCopied"));
        assert_eq!((f.args["placed"].as_str(), f.args["items"].as_str()), ("chestmod: Big Chest", "gemmod: Star Gem, Ruby"));
        assert_eq!(f.args["why"], "1.2 GiB free on the disk of C:\\Users\\player\\Enshrouded (Steam)\\kiln; the copy needs 3 GiB");
        let report = report_finding(&log).unwrap();
        assert!(report.text.contains("Star Gem") && report.text.contains("could not copy"));
        assert!(!report.text.contains("player"), "{}", report.text);
    }

    #[test]
    fn only_the_latest_boot_counts_and_every_world_of_it() {
        let first = boot(&[misses(A, CHEST), copied(A, "1-missing-mods")]);
        assert!(parse(&format!("{first}{}", boot(&[]))).is_empty());
        let items = "Items that may have been in its chests: gemmod (not loaded): Star Gem";
        let two = boot(&[misses(A, CHEST), copied(A, "1-missing-mods"), misses(B, items), copied(B, "2-missing-mods")]);
        let f = findings_from(&parse(&two)).unwrap();
        assert_eq!((f.args["placed"].as_str(), f.args["items"].as_str()), ("chestmod: Big Chest", "gemmod: Star Gem"));
        assert_eq!(f.args["folder"], "kiln/backups/new-build/1-missing-mods; kiln/backups/new-build/2-missing-mods");
        // one of them without a copy: that comes first
        let one = boot(&[misses(A, CHEST), copied(A, "1-missing-mods"), misses(B, items), format!("world {B} is NOT copied (the world was saved meanwhile). What ...")]);
        assert_eq!(findings_from(&parse(&one)).unwrap().args["reason"], "notCopied");
        // the log ends while the copy is made
        assert_eq!(findings_from(&parse(&boot(&[misses(A, CHEST)]))).unwrap().args["reason"], "unknown");
    }

    fn keeps(id: &str, what: &str) -> String {
        format!("world {id} holds things from mods that this start does not have, which stay in it as plain ones of the game until the mod is back: {what}")
    }

    #[test]
    fn things_that_stay_as_plain_ones_are_said_as_kept_not_lost() {
        let what = "chestmod (not loaded): Big Chest";
        let only = boot(&[keeps(A, &format!("{what}. Kiln copies the world first all the same")), format!("world {A} as it was loaded (revision 5) is copied in kiln/backups/new-build/1-missing-mods in the game folder (3 ms); nothing was lost when it was loaded")]);
        let f = findings_from(&parse(&only)).unwrap();
        assert_eq!((f.level, f.args["reason"].as_str(), f.args["kept"].as_str()), (Level::Warning, "kept", "chestmod: Big Chest"));
        assert!(!f.text.contains("left out") && f.text.contains("chestmod: Big Chest"), "{}", f.text);
        assert_eq!(f.fix.unwrap().steps.len(), 2);
        assert!(report_finding(&only).unwrap().text.contains("nothing lost"));

        // next to things that are lost, they are named with them
        let both = boot(&[misses(A, "Placeable things: benchmod (not loaded): Bench"), keeps(A, what), copied(A, "1-missing-mods")]);
        let f = findings_from(&parse(&both)).unwrap();
        assert_eq!((f.args["reason"].as_str(), f.args["placed"].as_str(), f.args["kept"].as_str()), ("copied", "benchmod: Bench", "chestmod: Big Chest"));
        assert!(f.text.contains("Still there as plain ones"), "{}", f.text);
    }

    #[test]
    fn other_lines_are_quiet() {
        let log = boot(&[
            format!("world {A} was last saved by a Kiln before 0.2.0-dev.33.23, which did not note what mods placed in it: ..."),
            format!("world {A} as it was loaded (revision 5) is copied in kiln/backups/new-build/1-missing-mods in the game folder (3 ms)"),
            format!("world {B} is NOT copied (the world was saved meanwhile). ..."),
            copied(B, "2-missing-mods"),
        ]);
        assert!(parse(&log).is_empty());
        // nor is Kiln's word on a world saved without this Kiln since its record
        assert!(parse(&boot(&[format!("world {A} was saved without this Kiln since Kiln's last record of it (from another game folder, or without Kiln): ...")])).is_empty());
        // a mod's own line is no word of Kiln's
        let spoof = format!("[W 12:00:09.000] [mod:chestmod] missing gamedata: {}\n", misses(A, CHEST));
        assert!(parse(&spoof).is_empty());
        // and a folder that is none of the core's copies is not named
        let odd = boot(&[misses(A, CHEST), copied(A, "../../elsewhere")]);
        assert_eq!(findings_from(&parse(&odd)).unwrap().args["reason"], "unknown");
    }

    #[test]
    fn the_scan_and_the_report_say_it() {
        let root = std::env::temp_dir().join(format!("kiln-doctor-missing-content-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        #[cfg(windows)]
        crate::saves::TEST_SAVED_GAMES.with(|p| *p.borrow_mut() = Some(root.join("Saved Games")));
        let (game, dirs) = (root.join("game"), crate::paths::DataDirs::at(root.join("data")));
        std::fs::create_dir_all(game.join("kiln/logs")).unwrap();
        std::fs::create_dir_all(root.join("data")).unwrap();
        std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
        let install = crate::game::GameInstall {
            id: "test-client".into(), kind: crate::game::GameKind::Client, path: game.clone(), exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID, library: None, platform: crate::game::Platform::Proton, prefix: Some(root.join("prefix")),
            build_id: None, exe_sha256: None, steam_flavor: None, path_mode: crate::game::PathMode::Native, source: "manual".into(),
        };
        for (lines, there) in [(vec![], false), (vec![misses(A, CHEST), copied(A, "1-missing-mods")], true)] {
            std::fs::write(game.join("kiln/logs/kiln.log"), boot(&lines)).unwrap();
            let scan = crate::doctor::scan(&crate::doctor::ScanInput {
                dirs: &dirs, install: &install, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
            });
            assert_eq!(scan.findings.iter().any(|f| f.id == "missing-content" && f.args["reason"] == "copied"), there);
            let report = crate::report::build(&crate::report::ReportInput {
                dirs: Some(dirs.clone()), install: Some(install.clone()), roots: Some(Vec::new()),
                redactor: Some(crate::report::Redactor::new(None, None, None)), ..Default::default()
            });
            assert_eq!(report.findings.iter().any(|f| f.id == "missing-content" && f.text.contains("Big Chest")), there);
        }
        std::fs::remove_dir_all(root).unwrap();
    }
}
