//! Effects turned invisible because the game had no room for a texture (since `0.2.0-dev.33.28`). The game keeps the textures of
//! all effects in one block of graphics memory with a fixed number of texture slots; kiln.vfx makes both larger at boot for what
//! the mods bring (native/services/vfx/texture_pool.h), and warns once when a texture still finds no room.
//!
//! This check reads that warning of the latest boot in `kiln/logs/kiln.log`:
//! - `effect textures: no room in the game's pool for 'vfx_ribbon_soft': effects that use it are invisible. Most used by More
//!   Spells 127 MiB, GlimmerFX 119 MiB`
//! - `effect textures: all 512 of the game's texture slots are in use: effects that need another texture are invisible. Most used
//!   by More Spells 93, GlimmerFX 77`
//!
//! (`Most used by ...` only when a mod brings textures of its own.) The steps never tell a player to take a mod out: a world
//! loaded without a mod loses the items it added.

use super::{Check, DoctorFinding, Fix, FixKind};
use crate::logs;
use crate::report::Level;
use std::collections::BTreeMap;
use std::path::Path;

const SOURCE: &str = "service:kiln-vfx.dll";
const PREFIX: &str = "effect textures: ";
const NO_ROOM: &str = "no room in the game's pool for '";
const NO_SLOT: &str = "of the game's texture slots are in use: effects that need another texture are invisible";

/// What the warning says.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Full {
    /// The texture that found no room; empty: the slots ran out.
    pub texture: String,
    /// `More Spells 127 MiB, GlimmerFX 119 MiB` (textures: `More Spells 93, ...`); empty: no mod brings any.
    pub mods: String,
}

/// One warning, without its prefix.
fn warning(body: &str) -> Option<Full> {
    let (body, mods) = body.split_once(". Most used by ").unwrap_or((body, ""));
    let texture = match body.strip_prefix(NO_ROOM) {
        Some(rest) => rest.strip_suffix("': effects that use it are invisible").filter(|t| !t.is_empty())?,
        None => {
            body.strip_prefix("all ")?.strip_suffix(NO_SLOT)?;
            ""
        }
    };
    Some(Full { texture: texture.into(), mods: mods.into() })
}

/// The warning of the latest boot in kiln.log's `text`.
pub fn parse(text: &str) -> Option<Full> {
    let mut full = None;
    for line in text.lines() {
        let Some(parsed) = logs::parse_line(line) else { continue };
        let body = parsed.message.trim();
        if parsed.source == "kiln" && body.starts_with("Kiln ") && body.contains(" starting") {
            full = None;
            continue;
        }
        if parsed.source == SOURCE {
            if let Some(f) = body.strip_prefix(PREFIX).and_then(warning) {
                full = Some(f);
            }
        }
    }
    full
}

pub fn findings_from(full: &Full) -> DoctorFinding {
    let mut text = String::from(
        "The game keeps the textures of all effects in one block of graphics memory, and there was no room for all of them. Some effects, the game's own or a mod's, stay invisible.");
    let mut args = BTreeMap::new();
    if !full.texture.is_empty() {
        text.push_str(&format!(" The first one left out: {}.", full.texture));
        args.insert("texture".to_string(), full.texture.clone());
    }
    if !full.mods.is_empty() {
        text.push_str(&format!(" Mods with the most effect textures: {}.", full.mods));
        args.insert("mods".to_string(), full.mods.clone());
    }
    let steps = [
        "Close the game and start it again. What found no room is loaded anew.",
        "Update your mods: a newer version may use smaller textures.",
        "If effects stay invisible, send a support report from Kiln so we can see what takes the room.",
    ];
    DoctorFinding {
        id: "effect-textures-full".into(),
        check: Check::EffectTextures,
        level: Level::Warning,
        title: "Effects turned invisible: no room for their textures".into(),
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

    // The warnings kiln.vfx writes: its own test (native/services/vfx/tests/test_texture_pool.cpp) makes this very file, so
    // neither side's words can change alone. No room, no slot, many mods, no mod with textures.
    const LINES: &str = include_str!("../../../../native/services/vfx/tests/effect_texture_warnings.txt");
    fn line(i: usize) -> &'static str {
        LINES.lines().nth(i).unwrap()
    }

    fn boot(lines: &[&str]) -> String {
        let mut log = "[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.28 starting (pid 42)\n".to_string();
        for l in lines {
            log.push_str(&format!("[W 12:00:09.000] [service:kiln-vfx.dll] {l}\n"));
        }
        log
    }

    #[test]
    fn the_texture_and_the_mods_are_read() {
        let full = parse(&boot(&[line(0)])).unwrap();
        assert_eq!((full.texture.as_str(), full.mods.as_str()), ("smoke_fog_loop_v2_albedo_8x16", "More Spells 127 MiB, GlimmerFX 119 MiB"));
        let f = findings_from(&full);
        assert_eq!((f.id.as_str(), f.check, f.level), ("effect-textures-full", Check::EffectTextures, Level::Warning));
        assert!(f.text.contains("The first one left out: smoke_fog_loop_v2_albedo_8x16."), "{}", f.text);
        assert!(f.text.contains("More Spells 127 MiB, GlimmerFX 119 MiB."), "{}", f.text);
        assert_eq!(f.fix.unwrap().steps.len(), 3);
    }

    #[test]
    fn every_warning_kiln_vfx_writes_is_read() {
        assert_eq!(LINES.lines().count(), 4);
        for l in LINES.lines() {
            assert!(parse(&boot(&[l])).is_some(), "not read: {l}");
        }
        let slots = parse(&boot(&[line(1)])).unwrap();
        assert_eq!((slots.texture.as_str(), slots.mods.as_str()), ("", "More Spells 93, GlimmerFX 77"));
        assert_eq!(parse(&boot(&[line(3)])).unwrap().mods, "");
        // a build Kiln does not know says no number
        let unknown = "effect textures: all of the game's texture slots are in use: effects that need another texture are invisible";
        assert!(parse(&boot(&[unknown])).is_some());
    }

    #[test]
    fn no_step_tells_a_player_to_take_a_mod_out() {
        let steps = findings_from(&parse(&boot(&[line(0)])).unwrap()).fix.unwrap().steps.join(" ").to_lowercase();
        assert!(!steps.contains("remove") && !steps.contains("turn off") && !steps.contains("uninstall") && !steps.contains("disable"), "{steps}");
    }

    #[test]
    fn only_the_latest_boot_and_only_kiln_vfxs_own_lines_count() {
        assert_eq!(parse(&format!("{}{}", boot(&[line(0)]), boot(&[]))), None);
        // a mod's own line is no word of Kiln's, and the boot line is no warning
        let spoof = format!("{}[W 12:00:09.000] [mod:fx] {}\n",
            boot(&["effect textures: the game's 256 MiB and 127 MiB of mods (More Spells 127) in a pool of 400 MiB, 640 texture slots (the game's 512)"]), line(0));
        assert_eq!(parse(&spoof), None);
        assert!(report_finding(&boot(&[line(0)])).unwrap().text.contains("GlimmerFX 119 MiB"));
        assert!(report_finding(&boot(&[])).is_none());
    }
}
