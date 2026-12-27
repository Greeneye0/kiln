//! Models missing because the game had no room for them (since 0.2.0-dev.33.35). The game keeps the models it has loaded, its own and the
//! mods', in one block of graphics memory whose size it sets at start by the card's memory (400 to 600 MB), and a model that
//! finds no room is not there. Kiln's host reads the game's own lines about it, writes one warning, and counts the models in
//! its line of the memory in use.
//!
//! This check reads both from the latest boot in `kiln/logs/kiln.log`:
//! - `model memory: no room for 'cave_wyrm_body' (a model of Big Mod): the game's model memory is full, so it is missing in
//!   the game` (also without the mod, and without a name)
//! - `memory use: ..., no room for 3 models`
//!
//! The steps never tell a player to take a mod out: a world loaded without a mod loses the items it added.
//!
//! The support report's summary shows the latest boot's last memory line too ([`memory_in_use`]).

use super::{Check, DoctorFinding, Fix, FixKind};
use crate::logs;
use crate::report::Level;
use std::collections::BTreeMap;
use std::path::Path;

const SOURCE: &str = "host";
const WARNING: &str = "model memory: no room for ";
const NAMED_END: &str = "': the game's model memory is full, so it is missing in the game";
const OF_MOD: &str = "' (a model of ";
const OF_MOD_END: &str = "): the game's model memory is full, so it is missing in the game";
const UNNAMED: &str = "a model: the game's model memory is full, so something is missing in the game";
const MINUTE: &str = "memory use: ";
const COUNT: &str = ", no room for ";

/// What the lines say.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Full {
    /// The first model left out; empty: the game did not say which.
    pub model: String,
    /// The mod whose model it is; empty: the game's own, or unknown.
    pub mod_name: String,
    /// How many models found no room, as the latest memory line counts them; 0: no line says.
    pub count: u64,
}

/// One warning, without its start.
fn warning(rest: &str) -> Option<Full> {
    if rest == UNNAMED {
        return Some(Full::default());
    }
    let rest = rest.strip_prefix('\'')?;
    let (model, mod_name) = match rest.strip_suffix(OF_MOD_END) {
        Some(named) => named.split_once(OF_MOD)?,
        None => (rest.strip_suffix(NAMED_END)?, ""),
    };
    (!model.is_empty()).then(|| Full { model: model.into(), mod_name: mod_name.into(), count: 0 })
}

/// The number at the end of a memory line's `no room for N model(s)`.
fn count(line: &str) -> Option<u64> {
    let (_, rest) = line.rsplit_once(COUNT)?;
    let (n, what) = rest.split_once(' ')?;
    what.starts_with("model").then(|| n.parse().ok()).flatten()
}

/// The latest boot's last memory line in kiln.log's `text`, without its start.
pub(crate) fn memory_in_use(text: &str) -> Option<String> {
    let mut last = None;
    for line in text.lines() {
        let Some(parsed) = logs::parse_line(line) else { continue };
        let body = parsed.message.trim();
        if parsed.source == "kiln" && body.starts_with("Kiln ") && body.contains(" starting") {
            last = None;
        } else if parsed.source == SOURCE {
            last = body.strip_prefix(MINUTE).map(str::to_string).or(last);
        }
    }
    last
}

/// What the latest boot in kiln.log's `text` says.
pub fn parse(text: &str) -> Option<Full> {
    let (mut full, mut counted) = (None::<Full>, 0);
    for line in text.lines() {
        let Some(parsed) = logs::parse_line(line) else { continue };
        let body = parsed.message.trim();
        if parsed.source == "kiln" && body.starts_with("Kiln ") && body.contains(" starting") {
            (full, counted) = (None, 0);
            continue;
        }
        if parsed.source != SOURCE {
            continue;
        }
        if let Some(f) = body.strip_prefix(WARNING).and_then(warning) {
            full = Some(f);
        } else if body.starts_with(MINUTE) {
            counted = count(body).unwrap_or(counted);
        }
    }
    full.map(|f| Full { count: counted, ..f })
}

pub fn findings_from(full: &Full) -> DoctorFinding {
    let mut text = String::from(
        "The game keeps the models it has loaded, its own and the mods', in one block of graphics memory. It sets the block's size when it starts, by the graphics card's memory (400 to 600 MB). There was no room for a model, so it is missing in the game.");
    let mut args = BTreeMap::new();
    if !full.model.is_empty() {
        text.push_str(&format!(" The first one left out: {}.", full.model));
        args.insert("model".to_string(), full.model.clone());
    }
    if !full.mod_name.is_empty() {
        text.push_str(&format!(" It belongs to the mod {}.", full.mod_name));
        args.insert("mod".to_string(), full.mod_name.clone());
    }
    if full.count > 1 {
        text.push_str(&format!(" Models without room so far: {}.", full.count));
        args.insert("models".to_string(), full.count.to_string());
    }
    let steps = [
        "Close the game and start it again: the block starts empty.",
        "It can help to have fewer different mounts, creatures and building pieces around you at once.",
        "Update your mods: a newer version may use smaller models.",
        "If models stay missing, send a support report from Kiln so we can see what takes the room.",
    ];
    DoctorFinding {
        id: "model-room-full".into(),
        check: Check::ModelRoom,
        level: Level::Warning,
        title: "Models missing: the game had no room for them".into(),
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
    parse(&logs::read_path(&path, None, Some(crate::report::KILN_LOG_MAX)).ok()?.text).map(|f| findings_from(&f))
}

/// The support report's finding (a server owner's report to HQ included).
pub(crate) fn report_finding(text: &str) -> Option<crate::report::Finding> {
    let found = findings_from(&parse(text)?);
    Some(crate::report::Finding { id: found.id, level: found.level, text: found.text })
}

#[cfg(test)]
mod tests {
    use super::*;

    // The warnings Kiln's host writes: its own test (managed/tests/Kiln.Host.Tests/GameMemoryLinesTests.cs) makes these very
    // lines, so neither side's words can change alone. Named with its mod, named, unnamed, and a failure that was not for room.
    const LINES: &str = include_str!("../../../../managed/tests/Kiln.Host.Tests/model_room_warnings.txt");
    fn line(i: usize) -> &'static str {
        LINES.lines().nth(i).unwrap()
    }

    fn boot(lines: &[&str]) -> String {
        let mut log = "[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.34 starting (pid 42)\n".to_string();
        for l in lines {
            log.push_str(&format!("[W 12:00:09.000] [host] {l}\n"));
        }
        log
    }

    #[test]
    fn every_room_warning_is_read_with_the_model_and_its_mod() {
        assert_eq!(LINES.lines().count(), 4);
        assert_eq!(parse(&boot(&[line(0)])).unwrap(), Full { model: "cave_wyrm_body".into(), mod_name: "Big Mod".into(), count: 0 });
        assert_eq!(parse(&boot(&[line(1)])).unwrap(), Full { model: "cave_wyrm_body".into(), mod_name: String::new(), count: 0 });
        assert_eq!(parse(&boot(&[line(2)])).unwrap(), Full::default());
        assert_eq!(parse(&boot(&[line(3)])), None);  // not for room
    }

    #[test]
    fn the_count_is_the_latest_memory_lines_and_the_boot_the_latest() {
        let text = boot(&[
            line(0),
            "memory use: process 10.0 GB (peak 10.4 GB), no room for 1 model",
            "memory use: process 10.1 GB (peak 10.4 GB), no room for 3 models, 2 textures not made",
        ]);
        assert_eq!(parse(&text).unwrap().count, 3);
        assert!(parse(&format!("{text}{}", boot(&[]))).is_none());
        // a mod's own line is no word of Kiln's
        assert!(parse(&format!("{}[W 12:00:09.000] [mod:x] {}\n", boot(&[]), line(0))).is_none());
    }

    #[test]
    fn the_report_shows_the_latest_boots_last_memory_line() {
        let text = boot(&[
            "memory use: process 1.0 GB (peak 1.0 GB)",
            "memory use: process 10.0 GB (peak 10.4 GB), .NET 160 MB",
            "memory by mod, largest first: Big Mod 1 MB (packages 1 MB) (read in 0.1 ms)",
            "memory: the machine's memory is nearly full",
        ]);
        assert_eq!(memory_in_use(&text).as_deref(), Some("process 10.0 GB (peak 10.4 GB), .NET 160 MB"));
        assert_eq!(memory_in_use(&format!("{text}{}", boot(&[]))), None);
    }

    #[test]
    fn the_finding_names_what_is_missing_and_never_asks_to_take_a_mod_out() {
        let found = report_finding(&boot(&[line(0), "memory use: .NET 1 MB, no room for 2 models"])).unwrap();
        assert_eq!((found.id.as_str(), found.level), ("model-room-full", Level::Warning));
        assert!(found.text.contains("cave_wyrm_body") && found.text.contains("the mod Big Mod") && found.text.contains("so far: 2."), "{}", found.text);
        let finding = findings_from(&parse(&boot(&[line(2)])).unwrap());
        assert_eq!((finding.check, finding.args.len()), (Check::ModelRoom, 0));
        let steps = finding.fix.unwrap().steps.join(" ").to_lowercase();
        assert!(!steps.contains("remove") && !steps.contains("turn off") && !steps.contains("uninstall") && !steps.contains("disable"), "{steps}");
    }
}
