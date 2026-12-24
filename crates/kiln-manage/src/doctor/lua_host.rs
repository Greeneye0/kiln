//! Kiln Doctor & support-report check for a separate EMF Lua host (`lua` mod) alongside Kiln's bundled Lua host
//! (`kiln/plugins/emf-lua/`).
//!
//! - Switched-off separate copies produce no finding (Kiln's bundled host runs cleanly).
//! - Enabled separate copies produce one clear finding naming the copy, why it matters, and what to do:
//!   - Profile entries offer `FixKind::Page` to `"/"` (Open Play) so the player can remove it from their profile.
//!   - Hand-placed `emf/mods/` drop-ins offer `FixKind::Advice` with steps to move it aside (Kiln never deletes player files).

use super::*;
use crate::lua_host::{DecisionKind, LuaHostStatus, SeparateOrigin};

/// Returns the stable reason key used for Doctor i18n lookup.
pub(crate) fn reason_key(s: &LuaHostStatus) -> &'static str {
    match (s.decision, s.origin) {
        (DecisionKind::BundledSkippedSeparate | DecisionKind::BundledForced, SeparateOrigin::Profile) => "skippedProfile",
        (DecisionKind::BundledSkippedSeparate | DecisionKind::BundledForced, SeparateOrigin::Dropin) => "skippedDropin",
        (DecisionKind::SeparateUsed, SeparateOrigin::Profile) => "usedNewerProfile",
        (DecisionKind::SeparateUsed, SeparateOrigin::Dropin) => "usedNewerDropin",
        (DecisionKind::SeparateForced, SeparateOrigin::Profile) => "usedForcedProfile",
        (DecisionKind::SeparateForced, SeparateOrigin::Dropin) => "usedForcedDropin",
    }
}

pub(crate) fn level_of(s: &LuaHostStatus) -> Level {
    if s.decision == DecisionKind::SeparateUsed && !s.separate_has_issue {
        Level::Info
    } else {
        Level::Warning
    }
}

fn title_of(s: &LuaHostStatus) -> String {
    match s.decision {
        DecisionKind::BundledSkippedSeparate | DecisionKind::BundledForced => {
            format!("Separate {} {} is skipped; Kiln uses its own Lua host.", s.name, s.version)
        }
        DecisionKind::SeparateUsed => {
            format!("Separate {} {} is used instead of Kiln's Lua host.", s.name, s.version)
        }
        DecisionKind::SeparateForced => {
            format!("Separate {} {} is forced by kiln.json.", s.name, s.version)
        }
    }
}

fn text_of(s: &LuaHostStatus) -> String {
    match (s.decision, s.origin) {
        (DecisionKind::BundledSkippedSeparate | DecisionKind::BundledForced, SeparateOrigin::Profile) => format!(
            "Your profile has \"{}\" ({}), which Kiln skips ({}). Kiln brings its own matching Lua host ({}) so Lua mods fit the running game. Remove \"{}\" from your profile on Play — or set \"emf\": {{\"luaHost\": \"separate\"}} in kiln/kiln.json if you want to keep it.",
            s.name, s.version, s.why, s.bundled_version, s.name
        ),
        (DecisionKind::BundledSkippedSeparate | DecisionKind::BundledForced, SeparateOrigin::Dropin) => format!(
            "The game folder has \"{}\" ({}) at {}, which Kiln skips ({}). Kiln brings its own matching Lua host ({}) so Lua mods fit the running game. Move {} out of emf/mods — or set \"emf\": {{\"luaHost\": \"separate\"}} in kiln/kiln.json if you want to keep it.",
            s.name, s.version, s.path, s.why, s.bundled_version, s.path
        ),
        (DecisionKind::SeparateUsed, SeparateOrigin::Profile) => format!(
            "Your profile has \"{}\" ({}), which Kiln runs instead of its bundled Lua host ({}) because it is {}. Remove \"{}\" from your profile on Play to switch back to Kiln's bundled Lua host.",
            s.name, s.version, s.bundled_version, s.why, s.name
        ),
        (DecisionKind::SeparateUsed, SeparateOrigin::Dropin) => format!(
            "The game folder has \"{}\" ({}) at {}, which Kiln runs instead of its bundled Lua host ({}) because it is {}. Move {} out of emf/mods to switch back to Kiln's bundled Lua host.",
            s.name, s.version, s.path, s.bundled_version, s.why, s.path
        ),
        (DecisionKind::SeparateForced, SeparateOrigin::Profile) => format!(
            "Your profile has \"{}\" ({}), and kiln/kiln.json forces it instead of Kiln's bundled Lua host ({}) ({}). If Lua mods stop working after a game update, remove \"{}\" from your profile on Play or change \"emf.luaHost\" back to \"auto\" in kiln/kiln.json.",
            s.name, s.version, s.bundled_version, s.why, s.name
        ),
        (DecisionKind::SeparateForced, SeparateOrigin::Dropin) => format!(
            "The game folder has \"{}\" ({}) at {}, and kiln/kiln.json forces it instead of Kiln's bundled Lua host ({}) ({}). If Lua mods stop working after a game update, move {} out of emf/mods or change \"emf.luaHost\" back to \"auto\" in kiln/kiln.json.",
            s.name, s.version, s.path, s.bundled_version, s.why, s.path
        ),
    }
}

fn dropin_steps(s: &LuaHostStatus) -> Vec<String> {
    match s.decision {
        DecisionKind::SeparateForced => vec![
            "Close the game.".into(),
            format!("Open kiln/kiln.json and change \"emf.luaHost\" back to \"auto\" (or remove the setting), or move {} out of emf/mods.", s.path),
            "Start the game through Kiln again.".into(),
        ],
        _ => vec![
            "Close the game.".into(),
            format!("Move {} out of emf/mods so Kiln uses its bundled Lua host ({}).", s.path, s.bundled_version),
            "Start the game through Kiln again.".into(),
        ],
    }
}

pub(super) fn check(input: &ScanInput<'_>, profile_file: Option<&crate::profile::ProfileFile>) -> Option<DoctorFinding> {
    let emf_state = std::fs::read_to_string(input.install.path.join("kiln/state/emf.json"))
        .ok()
        .and_then(|t| serde_json::from_str::<serde_json::Value>(&t).ok());
    let s = crate::lua_host::inspect(
        Some(input.dirs),
        &input.install.path,
        Some(input.install),
        profile_file,
        emf_state.as_ref(),
    )?;
    let reason = reason_key(&s);
    let mut args = BTreeMap::new();
    args.insert("reason".into(), reason.into());
    args.insert("name".into(), s.name.clone());
    args.insert("version".into(), s.version.clone());
    args.insert("bundledVersion".into(), s.bundled_version.clone());
    args.insert("detail".into(), s.why.clone());
    args.insert("path".into(), s.path.clone());

    let fix = match s.origin {
        SeparateOrigin::Profile => Some(Fix {
            kind: FixKind::Page,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: Some("/".into()),
            steps: Vec::new(),
            token: token_of(&["emf-lua-host".into(), reason.into(), s.version.clone()]),
            blocked: None,
        }),
        SeparateOrigin::Dropin => Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps: dropin_steps(&s),
            token: token_of(&["emf-lua-host".into(), reason.into(), s.path.clone()]),
            blocked: None,
        }),
    };

    Some(DoctorFinding {
        id: "emf-lua-host".into(),
        check: Check::EmfLuaHost,
        level: level_of(&s),
        title: title_of(&s),
        text: text_of(&s),
        args,
        fix,
        fingerprint: None,
    })
}

/// One plain finding for `summary.txt` and `report.json` (`id: "emf-lua-host"`).
pub(crate) fn report_finding(s: &LuaHostStatus) -> crate::report::Finding {
    crate::report::Finding {
        id: "emf-lua-host".into(),
        level: level_of(s),
        text: format!("{} {}", title_of(s), text_of(s)),
    }
}
