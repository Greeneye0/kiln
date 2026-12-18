// SPDX-License-Identifier: MIT
//! Read the selected packages and the same installation evidence as preview.
//! A matching installation cannot establish live operation availability.
use super::{Check, DoctorFinding, Fix, FixKind, GameKind, Level, ModKind, ScanInput, token_of};
use crate::community_libraries::{Target, installed::InstallIssue, is_local_api};
use crate::manifest::{KilnManifest, RunSide, Side};
use crate::profile::ProfileFile;
use crate::semver::SemVersion;
use std::collections::{BTreeMap, BTreeSet};

pub(super) fn check(input: &ScanInput<'_>, profile: Option<&ProfileFile>) -> Vec<DoctorFinding> {
    let game = &input.install.path;
    let side = if input.install.kind == GameKind::Server { RunSide::Server } else { RunSide::Client };
    let hosted = side == RunSide::Client && crate::profile::hosted_server_mods(game);
    let drops = crate::profile::managed_dropins(game, profile.is_none_or(|p| p.dropins.names(ModKind::Kiln)));
    let mut selected = BTreeMap::<String, String>::new();
    let mut fixture = BTreeSet::new();
    let mut dedicated = BTreeSet::new();
    let mut include = |m: KilnManifest| {
        let Some(libraries) = m.libraries else { return };
        if matches!((side, m.side), (RunSide::Server, Side::Client)) ||
            (side == RunSide::Client && m.side == Side::Server && !hosted) { return; }
        if !is_local_api(&m.api_version) {
            fixture.insert(m.id);
        } else if side == RunSide::Client &&
            libraries.provides.values().chain(libraries.uses.values()).any(|member| member.kind == "function") {
            dedicated.insert(m.id);
        } else {
            let replace = selected.get(&m.id).is_none_or(|prev| {
                SemVersion::try_parse(&m.api_version)
                    .zip(SemVersion::try_parse(prev))
                    .is_none_or(|(next, cur)| next.compare(&cur).is_gt())
            });
            if replace {
                selected.insert(m.id, m.api_version);
            }
        }
    };
    let mut listed = BTreeSet::new();
    if let Some(file) = profile {
        // A profile lists disabled ids too. A package yields to a matching
        // folder before the enabled flag is applied, just as in LoadAll.
        for row in &file.mods.kiln {
            let Some(path) = crate::launch::game_path(input.install, &row.path) else {
                listed.insert(row.id.as_str());
                continue;
            };
            let package = !path.is_dir() && crate::mod_package::is_package(&path);
            if package && drops.folder_ids.contains(&row.id) && path.is_file() { continue; }
            listed.insert(row.id.as_str());
            if !row.enabled { continue; }
            let manifest = if package && path.is_file() { crate::mod_package::manifest(&path) }
                else if path.is_dir() { crate::manifest::read_kiln(&path) } else { continue };
            if let Ok(m) = manifest && m.id == row.id { include(m); }
        }
    }
    for source in drops.sources {
        if let Some(m) = source.manifest && !listed.contains(m.id.as_str()) { include(m); }
    }
    let mut results = Vec::new();
    if !fixture.is_empty() {
        results.push(advice(fixture, "fixture",
            "These packages use a test binding that the installed host cannot load.",
            "Replace the test packages with their authors' builds for the installed library API. Editing the manifest does not rebuild the code."));
    }
    if !dedicated.is_empty() {
        results.push(advice(dedicated, "dedicated",
            "These game-function observations are available only on a dedicated server.",
            "Keep these packages and their required consumers in the dedicated server profile. Disable them in a client or hosted profile."));
    }
    if !selected.is_empty() {
        match Target::installation(input.dirs, game, side) {
            Err(issue) => {
                use InstallIssue::*;
                let (reason, text, step) = match issue {
                    Off => ("off", "Community libraries are switched off in this game's Kiln settings.",
                        "To use these mods with a compatible runtime, set mods.community_libraries to true in kiln/kiln.json. Otherwise disable the listed mods."),
                    Settings => ("settings", "Kiln could not read the community library setting.",
                        "Check kiln/kiln.json for a valid mods object. Use true or false for mods.community_libraries without quotation marks."),
                    Receipt => ("receipt", "Kiln could not verify this game's installation receipt.",
                        "Use Runtime to install a complete compatible Kiln bundle for this game. Keep your profile and mod data."),
                    Side => ("side", "The installed runtime belongs to a different game side.",
                        "Select this game on Runtime and install its client or dedicated server bundle."),
                    Bundle => ("bundle", "The launcher could not match the installation with its original runtime bundle.",
                        "Import the matching runtime bundle or use Runtime to reinstall a complete compatible bundle. A missing local copy alone does not prove a running mod failed."),
                    Binding => ("binding", "This runtime does not advertise a compatible community library binding.",
                        "Select a runtime that includes the matching library support, or disable these mods until one is available."),
                    Files => ("files", "The installed core, host, API or library marker could not be matched to the selected bundle.",
                        "Review Runtime and repair the complete installation. Keep the core, host and API together from the same bundle."),
                };
                results.push(advice(selected.into_keys().collect(), reason, text, step));
            }
            Ok(target) => {
                let actual = SemVersion::try_parse(&target.api);
                let incompatible: BTreeSet<String> = selected.into_iter()
                    .filter(|(_, required)| actual.as_ref().zip(SemVersion::try_parse(required).as_ref())
                        .is_none_or(|(have, need)| have.compare(need).is_lt()))
                    .map(|(id, _)| id)
                    .collect();
                if !incompatible.is_empty() {
                    results.push(advice(incompatible, "api",
                        "The installed runtime API is older than what these community library packages require.",
                        "Use Runtime to install a newer compatible Kiln bundle for this game, or disable these mods until one is available."));
                }
            }
        }
    }
    results
}

fn advice(ids: BTreeSet<String>, reason: &str, text: &str, step: &str) -> DoctorFinding {
    let names = ids.into_iter().collect::<Vec<_>>().join(", ");
    let id = match reason {
        "fixture" | "dedicated" => format!("community-libraries-{reason}"),
        _ => "community-libraries".into(),
    };
    DoctorFinding {
        id: id.clone(), check: Check::CommunityLibraries, level: Level::Warning,
        title: format!("Check community library support for {names}."),
        text: text.into(),
        args: [("mods".into(), names.clone()), ("reason".into(), reason.into())].into(),
        fix: Some(Fix {
            kind: FixKind::Advice, action: None, changes: Vec::new(), lines: Vec::new(),
            undo: false, game_closed: false, version: None, page: None,
            steps: vec!["Close the game or server before making changes.".into(), step.into(),
                "Run Doctor again after the change. After restarting, check the current host log for the affected mods.".into()],
            token: token_of(&[id, reason.into(), names]), blocked: None,
        }),
        fingerprint: None,
    }
}
