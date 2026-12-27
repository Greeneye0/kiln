//! Almost no room left for mods' creatures (since `0.2.0-dev.33.28`). A world has a limited number of places for creature
//! templates (the game's, or Kiln's larger table since `0.2.0-dev.33.29`) and for action sequences (what a creature does when
//! it is hurt, stunned or dies). kiln.content counts both in every world (native/services/content/creature_room.h) and warns
//! when less than a tenth of the free room is left. Since `0.2.0-dev.33.29` the list of action sequences grows where Kiln can
//! make it bigger, and then no warning is about it.
//!
//! This check reads those warnings of the latest boot in `kiln/logs/kiln.log`:
//! - `creature room: almost full: 54 templates left of the 546 the game leaves free; most used by War Horse 492. A template
//!   that does not fit is refused`
//! - `creature room: almost full: 126 action sequences left of the 1,926 the game leaves free; most used by War Horse 1,800.
//!   An action sequence that does not fit is refused`
//!
//! (`the larger table leaves free` where a table is Kiln's bigger one; `left of 13,000 places` while the game's own number is
//! not known; `; most used by ...` only when a mod adds any.)

use super::{Check, DoctorFinding, Fix, FixKind};
use crate::logs;
use crate::report::Level;
use std::collections::BTreeMap;
use std::path::Path;

const SOURCE: &str = "service:kiln-content.dll";
const PREFIX: &str = "creature room: almost full: ";

/// One table running short, as its warning says.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Short {
    pub left: String,
    pub of: String,
    /// `War Horse 492, More Spells 40`; empty: no mod adds any.
    pub users: String,
}

/// What the latest boot warned about.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Low {
    pub templates: Option<Short>,
    pub sequences: Option<Short>,
}

/// `1,926`: a number as the line writes it.
fn number(s: &str) -> bool {
    s.starts_with(|c: char| c.is_ascii_digit()) && s.bytes().all(|b| b.is_ascii_digit() || b == b',')
}

/// One warning, without its prefix: whether it is about sequences, and what it says.
fn warning(body: &str) -> Option<(bool, Short)> {
    let (body, sequences) = match body.strip_suffix(". A template that does not fit is refused") {
        Some(b) => (b, false),
        None => (body.strip_suffix(". An action sequence that does not fit is refused")?, true),
    };
    let (left, rest) = body.split_once(" left of ")?;
    let left = left.split_once(' ').map_or(left, |(n, _)| n);
    let (of, users) = rest.split_once("; most used by ").unwrap_or((rest, ""));
    // the game's table, Kiln's larger one (gamedata.template_room), or a count without the game's own
    let of = of
        .strip_prefix("the ")
        .and_then(|o| o.strip_suffix(" the game leaves free").or_else(|| o.strip_suffix(" the larger table leaves free")))
        .or_else(|| of.strip_suffix(" places"))?;
    (number(left) && number(of)).then(|| (sequences, Short { left: left.into(), of: of.into(), users: users.into() }))
}

/// The warnings of the latest boot in kiln.log's `text`: the last one of each table.
pub fn parse(text: &str) -> Low {
    let mut low = Low::default();
    for line in text.lines() {
        let Some(parsed) = logs::parse_line(line) else { continue };
        let body = parsed.message.trim();
        if parsed.source == "kiln" && body.starts_with("Kiln ") && body.contains(" starting") {
            low = Low::default();
            continue;
        }
        if parsed.source != SOURCE {
            continue;
        }
        if let Some((sequences, short)) = body.strip_prefix(PREFIX).and_then(warning) {
            *(if sequences { &mut low.sequences } else { &mut low.templates }) = Some(short);
        }
    }
    low
}

fn sentence(what: &str, s: &Short) -> String {
    let users = if s.users.is_empty() { String::new() } else { format!(" Most used by {}.", s.users) };
    format!(" {what}: {} left of {}.{users}", s.left, s.of)
}

pub fn findings_from(low: &Low) -> Option<DoctorFinding> {
    if low.templates.is_none() && low.sequences.is_none() {
        return None;
    }
    // only what is short: since 0.2.0-dev.33.29 the list of action sequences grows where Kiln can, and then it never is
    let mut text = String::from(match (&low.templates, &low.sequences) {
        (Some(_), Some(_)) => "A world has a limited number of places for creature templates and for action sequences (what a creature does when it is hurt, stunned or dies), and mods use nearly all of them. A mod's creature or animation that does not fit is refused.",
        (Some(_), None) => "A world has a limited number of places for creature templates, and mods use nearly all of them. A mod's creature that does not fit is refused.",
        _ => "A world has a limited number of places for action sequences (what a creature does when it is hurt, stunned or dies), and mods use nearly all of them. A mod's animation that does not fit is refused.",
    });
    let mut args = BTreeMap::new();
    for (table, short, words) in [("template", &low.templates, "Creature templates"), ("sequence", &low.sequences, "Action sequences")] {
        let Some(s) = short else { continue };
        text.push_str(&sentence(words, s));
        args.insert(format!("{table}Left"), s.left.clone());
        args.insert(format!("{table}Of"), s.of.clone());
        if !s.users.is_empty() {
            args.insert(format!("{table}Users"), s.users.clone());
        }
    }
    let steps = [
        "To see what each mod uses, an admin types /kiln.templates in the chat.",
        "If creatures from a mod are missing or do not react, update Kiln and your mods, then start again. If it stays, send a support report from Kiln so we can see what takes the room.",
    ];
    Some(DoctorFinding {
        id: "creature-room-low".into(),
        check: Check::CreatureRoom,
        level: Level::Warning,
        title: "Almost no room left for more mod creatures".into(),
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
    })
}

/// Runs the check against the bounded tail of `<game>/kiln/logs/kiln.log` (read-only).
pub(crate) fn check(game: &Path) -> Option<DoctorFinding> {
    let path = super::game_file(game, "kiln/logs/kiln.log").ok()??;
    if !std::fs::symlink_metadata(&path).is_ok_and(|m| m.is_file()) {
        return None;
    }
    findings_from(&parse(&logs::read_path(&path, None, Some(crate::report::KILN_LOG_MAX)).ok()?.text))
}

/// The support report's finding (a server owner's report to HQ included).
pub(crate) fn report_finding(text: &str) -> Option<crate::report::Finding> {
    let found = findings_from(&parse(text))?;
    Some(crate::report::Finding { id: found.id, level: found.level, text: found.text })
}

#[cfg(test)]
mod tests {
    use super::*;

    // The warnings kiln.content writes: its own test (native/services/content/tests/creature_room_test.cpp) makes this very file,
    // so neither side's words can change alone. Templates, sequences, one left without the game's own count, full.
    const LINES: &str = include_str!("../../../../native/services/content/tests/creature_room_warnings.txt");
    fn line(i: usize) -> &'static str {
        LINES.lines().nth(i).unwrap()
    }

    fn boot(lines: &[&str]) -> String {
        let mut log = "[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.28 starting (pid 42)\n".to_string();
        for l in lines {
            log.push_str(&format!("[W 12:00:09.000] [service:kiln-content.dll] {l}\n"));
        }
        log
    }

    #[test]
    fn both_tables_are_read_with_who_uses_them() {
        let f = findings_from(&parse(&boot(&[line(0), line(1)]))).unwrap();
        assert_eq!((f.id.as_str(), f.check, f.level), ("creature-room-low", Check::CreatureRoom, Level::Warning));
        assert_eq!((f.args["templateLeft"].as_str(), f.args["templateOf"].as_str(), f.args["templateUsers"].as_str()), ("54", "546", "War Horse 492"));
        assert_eq!((f.args["sequenceLeft"].as_str(), f.args["sequenceOf"].as_str(), f.args["sequenceUsers"].as_str()), ("126", "1,926", "War Horse 1,800"));
        assert!(f.text.contains("Creature templates: 54 left of 546. Most used by War Horse 492."), "{}", f.text);
        assert!(f.text.contains("Action sequences: 126 left of 1,926."), "{}", f.text);
        assert_eq!(f.fix.unwrap().steps.len(), 2);
    }

    #[test]
    fn one_table_one_left_and_a_table_without_a_known_game_count() {
        let f = findings_from(&parse(&boot(&[line(2)]))).unwrap();
        assert_eq!((f.args["templateLeft"].as_str(), f.args["templateOf"].as_str()), ("1", "13,000"));
        assert!(!f.args.contains_key("templateUsers") && !f.args.contains_key("sequenceLeft"), "{:?}", f.args);
    }

    #[test]
    fn every_warning_kiln_content_writes_is_read() {
        assert_eq!(LINES.lines().count(), 6);
        for l in LINES.lines() {
            assert!(findings_from(&parse(&boot(&[l]))).is_some(), "not read: {l}");
        }
        let larger = parse(&boot(&[line(4)])).templates.unwrap();
        assert_eq!((larger.left.as_str(), larger.of.as_str()), ("390", "3,930"));
        let grown = parse(&boot(&[line(5)])).sequences.unwrap();
        assert_eq!((grown.left.as_str(), grown.of.as_str(), grown.users.as_str()), ("522", "6,022", "Bears 5,500"));
        let full = parse(&boot(&[line(3)])).templates.unwrap();
        assert_eq!((full.left.as_str(), full.users.as_str()), ("0", "War Horse 400, More Spells 100, Bears 30, Ants 16"));
    }

    #[test]
    fn only_the_latest_boot_and_only_kiln_contents_own_lines_count() {
        assert!(parse(&format!("{}{}", boot(&[line(0)]), boot(&[]))) == Low::default());
        let again = "creature room: almost full: 40 templates left of the 546 the game leaves free; most used by War Horse 506. A template that does not fit is refused";
        assert_eq!(parse(&boot(&[line(0), again])).templates.unwrap().left, "40");
        // a mod's own line is no word of Kiln's, and the plain count is no warning
        let spoof = format!("{}[W 12:00:09.000] [mod:warhorse] {}\n", boot(&["creature room: mods use 0 of the 546 templates the game leaves free; 546 left"]), line(0));
        assert_eq!(parse(&spoof), Low::default());
        assert!(findings_from(&parse(&spoof)).is_none());
        assert!(report_finding(&boot(&[line(1)])).unwrap().text.contains("War Horse 1,800"));
    }

    #[test]
    fn no_step_tells_a_player_to_take_a_mod_out() {
        let steps = findings_from(&parse(&boot(&[line(0), line(1)]))).unwrap().fix.unwrap().steps.join(" ").to_lowercase();
        assert!(!steps.contains("remove") && !steps.contains("turn off") && !steps.contains("uninstall") && !steps.contains("disable"), "{steps}");
    }

    #[test]
    fn the_text_names_only_what_is_short() {
        let templates = findings_from(&parse(&boot(&[line(0)]))).unwrap().text;
        assert!(templates.contains("creature templates") && !templates.contains("action sequences"), "{templates}");
        let sequences = findings_from(&parse(&boot(&[line(1)]))).unwrap().text;
        assert!(sequences.contains("places for action sequences") && !sequences.contains("reature templates"), "{sequences}");
        let both = findings_from(&parse(&boot(&[line(0), line(1)]))).unwrap().text;
        assert!(both.contains("creature templates and for action sequences"), "{both}");
    }
}
