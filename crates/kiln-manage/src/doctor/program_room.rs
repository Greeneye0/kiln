//! Spells and buffs of mods that do nothing because the game's list of effect programs was full (since `0.2.0-dev.33.40`). The
//! game's list has 2,047 places and Kiln makes it longer when mods need more; where it can't, some programs are left out.
//!
//! This check reads kiln.abilities' line of the latest boot in `kiln/logs/kiln.log` (native/services/abilities/program_room.h):
//! - `kiln.abilities: the game's list of effect programs is full: 2047 of 2047 places used, 312 program(s) of mods left out.
//!   Spells, … Most of the list is from: alpha 900, beta 500. Left out: beta 312. Kiln can't make the list longer: …. The next …`
//!
//! The steps never tell a player to take a mod out: a world loaded without a mod loses the items it added.

use super::{Check, DoctorFinding, Fix, FixKind};
use crate::logs;
use crate::report::Level;
use std::collections::BTreeMap;
use std::path::Path;

const SOURCE: &str = "service:kiln-abilities.dll";
const PREFIX: &str = "kiln.abilities: the game's list of effect programs is full: ";

/// What the line says.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Full {
    pub places: String,
    /// How many programs found no place.
    pub left: String,
    /// `alpha 900, beta 500`: whose programs fill the list; empty: the line names no mod.
    pub mods: String,
    /// `beta 312`: whose were left out.
    pub out: String,
}

/// One line, without its prefix.
fn line(body: &str) -> Option<Full> {
    let number = |s: &str| (!s.is_empty() && s.len() < 10 && s.bytes().all(|b| b.is_ascii_digit())).then(|| s.to_string());
    let (used, rest) = body.split_once(" of ")?;
    let (places, rest) = rest.split_once(" places used, ")?;
    let (left, rest) = rest.split_once(" program(s) of mods left out. ")?;
    if used != places || places.starts_with('0') || left.starts_with('0') {
        return None;
    }
    let part = |start: &str| rest.split_once(start).and_then(|(_, r)| r.split_once(". ")).map(|(p, _)| p.to_string()).unwrap_or_default();
    Some(Full { places: number(places)?, left: number(left)?, mods: part(" Most of the list is from: "), out: part(" Left out: ") })
}

/// The last line of the latest boot in kiln.log's `text`: Kiln says it again only with new numbers.
pub fn parse(text: &str) -> Option<Full> {
    let mut full = None;
    for l in text.lines() {
        let Some(parsed) = logs::parse_line(l) else { continue };
        let body = parsed.message.trim();
        if parsed.source == "kiln" && body.starts_with("Kiln ") && body.contains(" starting") {
            full = None;
        } else if parsed.source.eq_ignore_ascii_case(SOURCE) {
            full = body.strip_prefix(PREFIX).and_then(line).or(full);
        }
    }
    full
}

pub fn findings_from(full: &Full) -> DoctorFinding {
    let mut text = format!(
        "The game has room for {} effect programs. Kiln couldn't expand the list to load the remaining {}. Spells and buffs that need those programs won't work in that world.",
        full.places, full.left);
    let mut args = BTreeMap::from([("places".to_string(), full.places.clone()), ("left".to_string(), full.left.clone())]);
    for (key, words, mods) in [("mods", "Mods using the most slots", &full.mods), ("out", "Left out", &full.out)] {
        if !mods.is_empty() {
            text.push_str(&format!(" {words}: {mods}."));
            args.insert(key.to_string(), mods.clone());
        }
    }
    let steps = [
        "If kiln/config/content.json says \"expandedRoom\": false, change it to true.",
        "Update Kiln and your mods, then start the game again.",
        "If spells or buffs still do nothing, send a support report from Kiln so we can see why.",
    ];
    DoctorFinding {
        id: "program-room-full".into(),
        check: Check::ProgramRoom,
        level: Level::Warning,
        title: "Some modded spells or buffs may have no effect".into(),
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

    // The lines kiln.abilities writes: its own test (native/services/abilities/tests/programs_test.cpp) makes this very file,
    // so neither side's words can change alone.
    const LINES: &str = include_str!("../../../../native/services/abilities/tests/full_list_lines.txt");

    fn boot(lines: &[&str]) -> String {
        let mut log = "[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.40 starting (pid 42)\n".to_string();
        for l in lines {
            log.push_str(&format!("[W 12:00:09.000] [service:kiln-abilities.dll] kiln.abilities: {l}\n"));
        }
        log
    }

    #[test]
    fn both_lines_kiln_abilities_writes_are_read() {
        let lines: Vec<&str> = LINES.lines().collect();
        assert_eq!(lines.len(), 2);
        let full = parse(&boot(&lines[..1])).unwrap();
        assert_eq!(full, Full { places: "2047".into(), left: "312".into(), mods: "alpha 900, beta 500, gamma 75".into(), out: "beta 300, gamma 12".into() });
        assert_eq!(parse(&boot(&lines[1..])).unwrap(), Full { places: "2047".into(), left: "1".into(), mods: String::new(), out: "beta 1".into() });
        let f = findings_from(&full);
        assert_eq!((f.id.as_str(), f.check, f.level), ("program-room-full", Check::ProgramRoom, Level::Warning));
        assert!(f.text.contains("2047 effect programs") && f.text.contains("remaining 312.") && f.text.contains("alpha 900, beta 500, gamma 75."), "{}", f.text);
        assert_eq!((f.args["places"].as_str(), f.args["left"].as_str(), f.args["out"].as_str()), ("2047", "312", "beta 300, gamma 12"));
        assert!(report_finding(&boot(&lines)).unwrap().text.contains("Left out: beta 1."));
    }

    #[test]
    fn no_step_tells_a_player_to_take_a_mod_out() {
        let steps = findings_from(&Full::default()).fix.unwrap().steps.join(" ").to_lowercase();
        assert!(!steps.contains("remove") && !steps.contains("turn off") && !steps.contains("uninstall") && !steps.contains("disable"), "{steps}");
    }

    #[test]
    fn service_filename_case_and_partial_writes() {
        let log = boot(&[LINES.lines().next().unwrap()]);
        assert_eq!(parse(&log.replace(SOURCE, "service:Kiln-Abilities.DLL")), parse(&log));
        assert_eq!(parse(&log.replace("2047 of", "2 of")), None);
        assert_eq!(parse(&log.replace("312 program(s)", "0 program(s)")), None);
    }

    #[test]
    fn only_kilns_own_line_of_the_latest_boot_counts() {
        let first = LINES.lines().next().unwrap();
        assert_eq!(parse(&format!("{}{}", boot(&[first]), boot(&[]))), None);
        assert_eq!(parse(&format!("{}[W 12:00:09.000] [mod:fx] kiln.abilities: {first}\n", boot(&[]))), None);
        assert_eq!(parse(&boot(&["the world's list of effect programs grew from 2048 to 8192 slots, 2047 programs now"])), None);
    }
}
