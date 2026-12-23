//! Effects turned invisible because the game had no room for their data (since `0.2.0-dev.33.28`). The game keeps the data of all
//! loaded effects in one store of 512 KiB in graphics memory; kiln.vfx makes that store larger at boot by what the mods bring
//! (native/services/vfx/data_store.h), and warns when an effect still finds no room.
//!
//! This check reads that warning of the latest boot in `kiln/logs/kiln.log`:
//! - `effect data: no room for 'more-spells:fire_burst' (5 KiB): the store's 512 KiB are taken by 148 effects that are all in
//!   use. Effects that need room are invisible. Most used by More Spells 377 KiB, War Horse 36 KiB`
//!
//! An effect of the game's own is named `a game effect <guid>`. kiln.vfx's other "effect data:" warnings are no finding. The
//! steps never tell a player to take a mod out: a world loaded without a mod loses the items it added.

use super::{Check, DoctorFinding, Fix, FixKind};
use crate::logs;
use crate::report::Level;
use std::collections::BTreeMap;
use std::path::Path;

const SOURCE: &str = "service:kiln-vfx.dll";
const PREFIX: &str = "effect data: ";
const NO_ROOM: &str = "no room for '";
const INVISIBLE: &str = "Effects that need room are invisible";

/// What the warning says.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Full {
    /// The effect that found no room: `<mod>:<block>`, or `a game effect <guid>`.
    pub effect: String,
    /// `More Spells 377 KiB, War Horse 36 KiB`; empty: the line names no mod.
    pub mods: String,
}

/// One warning, without its prefix.
fn warning(body: &str) -> Option<Full> {
    let (body, mods) = body.split_once(". Most used by ").unwrap_or((body, ""));
    let (effect, rest) = body.strip_prefix(NO_ROOM)?.split_once("' (")?;
    (!effect.is_empty() && rest.ends_with(INVISIBLE)).then(|| Full { effect: effect.into(), mods: mods.into() })
}

/// The first warning of the latest boot in kiln.log's `text`: the first effect that was left out.
pub fn parse(text: &str) -> Option<Full> {
    let mut full = None;
    for line in text.lines() {
        let Some(parsed) = logs::parse_line(line) else { continue };
        let body = parsed.message.trim();
        if parsed.source == "kiln" && body.starts_with("Kiln ") && body.contains(" starting") {
            full = None;
            continue;
        }
        if parsed.source == SOURCE && full.is_none() {
            full = body.strip_prefix(PREFIX).and_then(warning);
        }
    }
    full
}

pub fn findings_from(full: &Full) -> DoctorFinding {
    let mut text = format!(
        "The game keeps the data of all loaded effects in one block of graphics memory, and there was no room for all of them. Some effects, the game's own or a mod's, stay invisible. The first one left out: {}.",
        full.effect);
    let mut args = BTreeMap::from([("effect".to_string(), full.effect.clone())]);
    if !full.mods.is_empty() {
        text.push_str(&format!(" Mods with the most effect data: {}.", full.mods));
        args.insert("mods".to_string(), full.mods.clone());
    }
    let steps = [
        "Close the game and start it again.",
        "Update Kiln and your mods.",
        "If effects stay invisible, send a support report from Kiln so we can see what takes the room.",
    ];
    DoctorFinding {
        id: "effect-data-full".into(),
        check: Check::EffectData,
        level: Level::Warning,
        title: "Effects turned invisible: no room for their data".into(),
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

    // The warnings kiln.vfx writes: its own test (native/services/vfx/tests/test_data_store.cpp) makes this very file, so
    // neither side's words can change alone.
    const LINES: &str = include_str!("../../../../native/services/vfx/tests/effect_data_warnings.txt");
    const BURST: &str = "effect data: no room for 'more-spells:fire_burst' (5 KiB): the store's 512 KiB are taken by 148 effects that are all in use. Effects that need room are invisible. Most used by More Spells 377 KiB, War Horse 36 KiB";

    fn boot(lines: &[&str]) -> String {
        let mut log = "[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.28 starting (pid 42)\n".to_string();
        for l in lines {
            log.push_str(&format!("[W 12:00:09.000] [service:kiln-vfx.dll] {l}\n"));
        }
        log
    }

    #[test]
    fn the_effect_and_the_mods_are_read() {
        let full = parse(&boot(&[BURST])).unwrap();
        assert_eq!((full.effect.as_str(), full.mods.as_str()), ("more-spells:fire_burst", "More Spells 377 KiB, War Horse 36 KiB"));
        let f = findings_from(&full);
        assert_eq!((f.id.as_str(), f.check, f.level), ("effect-data-full", Check::EffectData, Level::Warning));
        assert_eq!(f.title, "Effects turned invisible: no room for their data");
        assert!(f.text.contains("The first one left out: more-spells:fire_burst."), "{}", f.text);
        assert!(f.text.contains("More Spells 377 KiB, War Horse 36 KiB."), "{}", f.text);
        assert_eq!((f.args["effect"].as_str(), f.args["mods"].as_str()), ("more-spells:fire_burst", "More Spells 377 KiB, War Horse 36 KiB"));
        assert_eq!(f.fix.unwrap().steps.len(), 3);
    }

    #[test]
    fn every_no_room_warning_kiln_vfx_writes_is_read() {
        let mut read = 0;
        for l in LINES.lines() {
            let found = parse(&boot(&[l]));
            assert_eq!(found.is_some(), l.starts_with("effect data: no room for "), "{l}");
            if let Some(full) = found {
                assert!(l.contains(&format!("'{}' (", full.effect)), "{l}");
                assert!(!full.mods.is_empty() && l.ends_with(&format!(". Most used by {}", full.mods)), "{l}");
                read += 1;
            }
        }
        assert!(read > 0);
    }

    #[test]
    fn the_other_warnings_are_no_finding() {
        for l in [
            "effect data: 'more-spells:fire_burst' is not ready after 1.5 s: it waits for its shaders or textures, not for room (in use 431 of 1024 KiB)",
            "effect data: the game could not make a store of 1024 KiB: it has its own 512 KiB, and at most 128 KiB of the mods' 414 KiB (More Spells 377) stay loaded. Some effects may show late or not at all",
            "effect textures: no room in the game's pool for 'vfx_ribbon_soft': effects that use it are invisible",
        ] {
            assert_eq!(parse(&boot(&[l])), None, "{l}");
        }
    }

    #[test]
    fn no_step_tells_a_player_to_take_a_mod_out() {
        let steps = findings_from(&parse(&boot(&[BURST])).unwrap()).fix.unwrap().steps.join(" ").to_lowercase();
        assert!(!steps.contains("remove") && !steps.contains("turn off") && !steps.contains("uninstall") && !steps.contains("disable"), "{steps}");
    }

    #[test]
    fn the_first_effect_left_out_of_the_latest_boot_and_only_kiln_vfxs_own_lines_count() {
        let later = BURST.replace("fire_burst", "frost_nova");
        assert_eq!(parse(&boot(&[BURST, &later])).unwrap().effect, "more-spells:fire_burst");
        assert_eq!(parse(&format!("{}{}", boot(&[BURST]), boot(&[&later]))).unwrap().effect, "more-spells:frost_nova");
        assert_eq!(parse(&format!("{}{}", boot(&[BURST]), boot(&[]))), None);
        // a mod's own line is no word of Kiln's
        let spoof = format!("{}[W 12:00:09.000] [mod:fx] {BURST}\n", boot(&[]));
        assert_eq!(parse(&spoof), None);
        assert!(report_finding(&boot(&[BURST])).unwrap().text.contains("War Horse 36 KiB"));
        assert!(report_finding(&boot(&[])).is_none());
    }
}
