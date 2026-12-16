//! Doctor & support-report diagnostics for dynamic Solid `VoxelStore` expansion (`0.2.0-dev.33.10+`).
//!
//! Parses the latest boot in `kiln/logs/kiln.log` for Lane 1's structured `voxel store:` lines:
//! - `voxel store: expanded (side=..., pools=..., added=... MiB, capacity=... MiB, physical=... MiB, chunks=..., osAvail=... MiB)`
//! - `voxel store: world exceeded vanilla limit (pools=..., physical=... MiB, chunks=..., pendingMips=...); ...`
//! - `voxel store: expansion capped/exhausted (side=..., reason=..., req=... B, pools=..., capacity=... MiB, osAvail=... MiB)`
//! - `voxel store: released <N> dynamic pool(s) (side=...)` (ignored when `N == 0`)
//!
//! Combines log evidence with local `.ksd` save scanning ([`crate::saves::voxel_envelope`]) so
//! healthy normal worlds stay 100% quiet, worlds over vanilla's building memory get a calm
//! `Level::Info` notice, and RAM/cap exhaustion gets an actionable `Level::Warning`.

use super::{Check, DoctorFinding, Fix, FixKind, ScanInput};
use crate::game::GameKind;
use crate::logs;
use crate::report::Level;
use crate::saves::voxel_envelope::{self, MIN_SAFE_KILN_VERSION, VoxelEnvelopeReport};
use std::collections::BTreeMap;
use std::path::Path;

/// Structured summary of `voxel store:` lines from the latest boot in `kiln.log`.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct VoxelStoreLogSummary {
    /// `voxel store: expanded (...)` appeared in the latest boot.
    pub expanded: bool,
    /// Number of expansion lines seen in the latest boot.
    pub expansion_count: u32,
    /// Last `voxel store: expanded ...` message (body without timestamp/source).
    pub last_expanded_line: Option<String>,
    /// `voxel store: world exceeded vanilla limit (...)` appeared in the latest boot.
    pub exceeded_vanilla: bool,
    /// Last `voxel store: world exceeded vanilla limit ...` message.
    pub last_exceeded_line: Option<String>,
    /// `voxel store: expansion capped...` or `voxel store: expansion exhausted...` appeared in the latest boot.
    pub capped_or_exhausted: bool,
    /// Number of capped/exhausted lines seen in the latest boot.
    pub capped_count: u32,
    /// Last capped/exhausted message.
    pub last_capped_line: Option<String>,
    /// Total non-zero dynamic pools reported released in the latest boot (`released N dynamic pool(s)`, `N > 0`).
    pub released_pools: u32,
    /// Last `voxel store: released <N> dynamic pool(s) ...` message where `N > 0`.
    pub last_released_line: Option<String>,
}

impl VoxelStoreLogSummary {
    /// True when any dynamic voxel-store expansion or limit event occurred in the latest boot.
    pub fn any(&self) -> bool {
        self.expanded || self.exceeded_vanilla || self.capped_or_exhausted || self.released_pools > 0
    }
}

fn is_voxel_store_source(source: &str) -> bool {
    source.eq_ignore_ascii_case("service:kiln-build.dll")
        || source.eq_ignore_ascii_case("service:kiln-build")
        || source.eq_ignore_ascii_case("kiln")
}

/// Parses the released pool count from `voxel store: released <N> dynamic pool(s) ...`.
fn parse_released_pools(low: &str) -> Option<u32> {
    let rest = low.strip_prefix("voxel store: released ")?;
    let count_str = rest.split_whitespace().next()?;
    if count_str.is_empty() || !count_str.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    count_str.parse::<u32>().ok()
}

/// Parses `voxel store:` events from the **latest boot** in `kiln.log` text.
///
/// Anchors on the last `[kiln] Kiln <v> starting` line (matching [`crate::logs::boot_state`])
/// so an earlier run's messages do not persist after a clean restart.
pub fn parse_voxel_store_log(text: &str) -> VoxelStoreLogSummary {
    let lines: Vec<&str> = text.lines().collect();
    let start = lines
        .iter()
        .rposition(|l| {
            logs::parse_line(l).is_some_and(|p| {
                p.source == "kiln" && p.message.starts_with("Kiln ") && p.message.contains(" starting")
            })
        })
        .unwrap_or(0);

    let mut out = VoxelStoreLogSummary::default();
    for line in &lines[start..] {
        let Some(parsed) = logs::parse_line(line) else { continue };
        if !is_voxel_store_source(&parsed.source) {
            continue;
        }
        let body = parsed.message.strip_prefix("build: ").unwrap_or(parsed.message.as_str()).trim();
        let low = body.to_ascii_lowercase();
        if low.starts_with("voxel store: expansion capped") || low.starts_with("voxel store: expansion exhausted") {
            out.capped_or_exhausted = true;
            out.capped_count = out.capped_count.saturating_add(1);
            out.last_capped_line = Some(body.to_string());
        } else if low.starts_with("voxel store: world exceeded vanilla limit") {
            out.exceeded_vanilla = true;
            out.last_exceeded_line = Some(body.to_string());
        } else if low.starts_with("voxel store: expanded") {
            out.expanded = true;
            out.expansion_count = out.expansion_count.saturating_add(1);
            out.last_expanded_line = Some(body.to_string());
        } else if let Some(released) = parse_released_pools(&low) {
            if released > 0 {
                out.released_pools = out.released_pools.saturating_add(released);
                out.last_released_line = Some(body.to_string());
            }
        }
    }
    out
}

/// Reads the bounded tail of `<game>/kiln/logs/kiln.log` and parses voxel-store lines from the latest boot.
fn read_log_summary(game: &Path) -> VoxelStoreLogSummary {
    let Ok(Some(path)) = super::game_file(game, "kiln/logs/kiln.log") else {
        return VoxelStoreLogSummary::default();
    };
    if !std::fs::symlink_metadata(&path).is_ok_and(|m| m.is_file()) {
        return VoxelStoreLogSummary::default();
    }
    let Ok(chunk) = logs::read_path(&path, None, Some(crate::report::KILN_LOG_MAX)) else {
        return VoxelStoreLogSummary::default();
    };
    parse_voxel_store_log(&chunk.text)
}

fn format_world_list(report: &VoxelEnvelopeReport) -> String {
    let mut names: Vec<String> = report
        .worlds
        .iter()
        .take(5)
        .map(|w| w.display_name.clone().unwrap_or_else(|| w.file.clone()))
        .collect();
    if report.worlds.len() > 5 {
        names.push(format!("(+{})", report.worlds.len() - 5));
    }
    names.join(", ")
}

/// Builds Doctor findings from already-parsed log and local-save scan results (pure, easy to test).
pub fn findings_from(log: &VoxelStoreLogSummary, saves: &VoxelEnvelopeReport) -> Vec<DoctorFinding> {
    let mut out = Vec::new();

    if log.capped_or_exhausted {
        let mut args = BTreeMap::from([
            ("reason".into(), "capped".into()),
            ("config".into(), "kiln/config/build.json".into()),
            ("setting".into(), "voxelStoreMaxMiB".into()),
        ]);
        if let Some(detail) = &log.last_capped_line {
            args.insert("detail".into(), detail.clone());
        }
        let steps = vec![
            "Close memory-heavy apps (such as browsers or other games) before loading large worlds so Kiln has enough free RAM headroom.".into(),
            "If you configured a manual cap, open kiln/config/build.json and raise voxelStoreMaxMiB (or set it to 0 to scale automatically with available RAM).".into(),
        ];
        out.push(DoctorFinding {
            id: "voxel-store-capped".into(),
            check: Check::VoxelStore,
            level: Level::Warning,
            title: "Building memory expansion hit its limit".into(),
            text: "During the last session, Kiln could not expand Enshrouded's building memory further because the PC hit its free RAM reserve or the voxelStoreMaxMiB cap in kiln/config/build.json. Close heavy apps or raise voxelStoreMaxMiB to avoid missing blocks or smeared textures in very large worlds.".into(),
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
                steps,
                token: String::new(),
                blocked: None,
            }),
        });
    }

    if log.exceeded_vanilla || log.expanded || log.released_pools > 0 || !saves.worlds.is_empty() {
        let mut args = BTreeMap::from([
            ("reason".into(), "overVanilla".into()),
            ("version".into(), MIN_SAFE_KILN_VERSION.into()),
            ("worldCount".into(), saves.worlds.len().to_string()),
        ]);
        let text = if !saves.worlds.is_empty() {
            let worlds = format_world_list(saves);
            args.insert("worlds".into(), worlds.clone());
            format!(
                "One or more local worlds ({worlds}) grew past Enshrouded's vanilla building-memory limit. Kiln {MIN_SAFE_KILN_VERSION}+ expands building memory automatically. Players without Kiln cannot join these worlds, and you should back up your saves before ever opening the game without Kiln."
            )
        } else {
            format!(
                "This world grew past Enshrouded's vanilla building-memory limit. Kiln {MIN_SAFE_KILN_VERSION}+ expands building memory automatically. Players without Kiln cannot join it, and you should back up your saves before ever opening the game without Kiln."
            )
        };
        out.push(DoctorFinding {
            id: "voxel-store-over-vanilla".into(),
            check: Check::VoxelStore,
            level: Level::Info,
            title: "World exceeds vanilla building memory".into(),
            text,
            args,
            fix: None,
        });
    }

    out
}

/// Runs the Doctor voxel-store check against `kiln.log` and local client saves (read-only).
pub(crate) fn check(input: &ScanInput<'_>) -> Vec<DoctorFinding> {
    let log = read_log_summary(&input.install.path);
    let saves = if input.install.kind == GameKind::Client {
        match input.roots {
            Some(roots) => voxel_envelope::scan_install_in(input.install, roots),
            None => voxel_envelope::scan_install(input.install),
        }
    } else {
        VoxelEnvelopeReport::default()
    };
    findings_from(&log, &saves)
}

fn safe_report_slot_name(file: &str) -> &str {
    if voxel_envelope::is_world_ksd(file) {
        file
    } else {
        "world.ksd"
    }
}

/// Formats privacy-safe support-report summary line(s) and findings for `report.rs`.
///
/// Uses only generic slot filenames (`world0.ksd`) and numeric counts (never player world titles)
/// so public support reports do not leak custom world names.
pub(crate) fn report_entries(
    log: &VoxelStoreLogSummary,
    saves: &VoxelEnvelopeReport,
) -> (Vec<String>, Vec<crate::report::Finding>) {
    let mut summary_lines = Vec::new();
    let mut findings = Vec::new();

    if !log.any() && saves.worlds.is_empty() {
        return (summary_lines, findings);
    }

    let mut parts = Vec::new();
    if log.expanded {
        let detail = log.last_expanded_line.as_deref().unwrap_or("voxel store: expanded");
        parts.push(format!("expanded {}x ({detail})", log.expansion_count));
    }
    if log.exceeded_vanilla {
        let brief = log
            .last_exceeded_line
            .as_deref()
            .map(|l| l.split(';').next().unwrap_or(l).trim())
            .filter(|l| !l.is_empty())
            .unwrap_or("world exceeded vanilla limit");
        parts.push(brief.to_string());
    }
    if log.released_pools > 0 {
        if let Some(detail) = &log.last_released_line {
            parts.push(format!("released {} pool(s) ({detail})", log.released_pools));
        } else {
            parts.push(format!("released {} pool(s)", log.released_pools));
        }
    }
    if log.capped_or_exhausted {
        let detail = log.last_capped_line.as_deref().unwrap_or("voxel store: expansion capped/exhausted");
        parts.push(format!("capped/exhausted {}x ({detail})", log.capped_count));
    }
    if !parts.is_empty() {
        summary_lines.push(format!("Voxel store:   {}", parts.join("; ")));
    }
    if !saves.worlds.is_empty() {
        let described: Vec<String> = saves
            .worlds
            .iter()
            .take(5)
            .map(|w| {
                format!(
                    "{} ({} bases, {} L6 chunks, {:.1} MiB)",
                    safe_report_slot_name(&w.file),
                    w.base_count,
                    w.unique_l6_chunks,
                    w.estimated_l6_mib
                )
            })
            .collect();
        let more = if saves.worlds.len() > 5 {
            format!(" (+{} more)", saves.worlds.len() - 5)
        } else {
            String::new()
        };
        summary_lines.push(format!(
            "Voxel saves:   {} over vanilla limit: {}{}",
            saves.worlds.len(),
            described.join(", "),
            more
        ));
    }

    if log.capped_or_exhausted {
        findings.push(crate::report::Finding {
            id: "voxel-store-capped".into(),
            level: Level::Warning,
            text: "Kiln's building-memory expansion hit the machine's RAM headroom or configured voxelStoreMaxMiB cap in kiln/config/build.json at the last start. Close heavy apps or raise voxelStoreMaxMiB (0 = automatic).".into(),
        });
    }

    if log.exceeded_vanilla || log.expanded || log.released_pools > 0 || !saves.worlds.is_empty() {
        let detail = if !saves.worlds.is_empty() {
            let slots: Vec<String> = saves
                .worlds
                .iter()
                .take(5)
                .map(|w| {
                    format!(
                        "{} ({} bases, {} L6 chunks)",
                        safe_report_slot_name(&w.file),
                        w.base_count,
                        w.unique_l6_chunks
                    )
                })
                .collect();
            let more = if saves.worlds.len() > 5 {
                format!(" (+{} more)", saves.worlds.len() - 5)
            } else {
                String::new()
            };
            format!(" ({}{})", slots.join(", "), more)
        } else {
            String::new()
        };
        findings.push(crate::report::Finding {
            id: "voxel-store-over-vanilla".into(),
            level: Level::Info,
            text: format!(
                "This world grew past Enshrouded's vanilla building-memory limit{detail}. Kiln {MIN_SAFE_KILN_VERSION}+ expands building memory automatically; players without Kiln cannot join, and saves should be backed up before opening without Kiln."
            ),
        });
    }

    (summary_lines, findings)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::saves::voxel_envelope::WorldVoxelEnvelope;

    #[test]
    fn normal_log_and_no_overgrown_saves_stay_completely_quiet() {
        let log_text = "\
[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 1234)
[I 12:00:00.400] [service:kiln-build.dll] voxel store: dynamic expansion on (uncapped; OS headroom guard active)
[I 12:00:00.500] [kiln] boot complete; handing control to the game
[I 12:15:00.000] [service:kiln-build.dll] voxel store: released 0 dynamic pool(s) (side=server)
[I 12:15:00.010] [service:kiln-build.dll] voxel store: released 0 dynamic pool(s) (side=client)
";
        let log = parse_voxel_store_log(log_text);
        assert!(!log.any());
        assert_eq!(log.released_pools, 0);
        let empty_saves = VoxelEnvelopeReport::default();
        assert!(findings_from(&log, &empty_saves).is_empty());
        let (lines, report_findings) = report_entries(&log, &empty_saves);
        assert!(lines.is_empty());
        assert!(report_findings.is_empty());
    }

    #[test]
    fn expanded_and_exceeded_log_lines_emit_info_only() {
        // Exact format strings emitted by Lane 1 (native/services/build/voxel_store_dynamic.cpp).
        let log_text = "\
[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 1234)
[I 12:01:02.000] [service:kiln-build.dll] voxel store: expanded (side=server, pools=2, added=32 MiB, capacity=70 MiB, physical=39 MiB, chunks=31000, osAvail=14000 MiB)
[W 12:01:02.010] [service:kiln-build.dll] voxel store: world exceeded vanilla limit (pools=2, physical=39 MiB, chunks=31000, pendingMips=0); players without Kiln 0.2.0-dev.33.10+ cannot join without losing bases or smearing textures
[I 12:10:00.000] [service:kiln-build.dll] voxel store: released 1 dynamic pool(s) (side=server)
";
        let log = parse_voxel_store_log(log_text);
        assert!(log.expanded);
        assert_eq!(log.expansion_count, 1);
        assert!(log.exceeded_vanilla);
        assert_eq!(log.released_pools, 1);
        assert!(!log.capped_or_exhausted);

        let findings = findings_from(&log, &VoxelEnvelopeReport::default());
        assert_eq!(findings.len(), 1);
        assert_eq!(findings[0].id, "voxel-store-over-vanilla");
        assert_eq!(findings[0].check, Check::VoxelStore);
        assert_eq!(findings[0].level, Level::Info);
        assert!(findings[0].fix.is_none());

        let (lines, rf) = report_entries(&log, &VoxelEnvelopeReport::default());
        assert_eq!(lines.len(), 1);
        assert!(lines[0].contains("Voxel store:"));
        assert!(lines[0].contains("side=server, pools=2, added=32 MiB"));
        assert!(lines[0].contains("pools=2, physical=39 MiB, chunks=31000, pendingMips=0"));
        assert!(lines[0].contains("released 1 pool(s)"));
        assert_eq!(rf.len(), 1);
        assert_eq!(rf[0].id, "voxel-store-over-vanilla");
        assert_eq!(rf[0].level, Level::Info);
    }

    #[test]
    fn capped_or_exhausted_log_emits_warning_with_advice() {
        let log_text = "\
[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 1234)
[W 12:05:10.000] [service:kiln-build.dll] voxel store: expansion capped/exhausted (side=server, reason=configured voxelStoreMaxMiB ceiling reached, req=327688 B, pools=4, capacity=256 MiB, osAvail=512 MiB)
";
        let log = parse_voxel_store_log(log_text);
        assert!(log.capped_or_exhausted);
        assert_eq!(log.capped_count, 1);

        let findings = findings_from(&log, &VoxelEnvelopeReport::default());
        assert_eq!(findings.len(), 1);
        assert_eq!(findings[0].id, "voxel-store-capped");
        assert_eq!(findings[0].level, Level::Warning);
        let fix = findings[0].fix.as_ref().expect("advice fix");
        assert_eq!(fix.kind, FixKind::Advice);
        assert!(fix.steps.iter().any(|s| s.contains("voxelStoreMaxMiB")));

        let (lines, rf) = report_entries(&log, &VoxelEnvelopeReport::default());
        assert_eq!(lines.len(), 1);
        assert!(lines[0].contains("capped/exhausted"));
        assert_eq!(rf.len(), 1);
        assert_eq!(rf[0].id, "voxel-store-capped");
        assert_eq!(rf[0].level, Level::Warning);
    }

    #[test]
    fn non_zero_released_pools_after_tail_truncation_still_flags_info() {
        let log_text = "\
[I 12:30:00.000] [service:kiln-build.dll] voxel store: released 2 dynamic pool(s) (side=server)
";
        let log = parse_voxel_store_log(log_text);
        assert!(log.any());
        assert_eq!(log.released_pools, 2);
        let findings = findings_from(&log, &VoxelEnvelopeReport::default());
        assert_eq!(findings.len(), 1);
        assert_eq!(findings[0].id, "voxel-store-over-vanilla");
        assert_eq!(findings[0].level, Level::Info);
    }

    #[test]
    fn third_party_mod_cannot_spoof_voxel_store_diagnostics() {
        let log_text = "\
[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 1234)
[W 12:01:00.000] [mod:some-mod] voxel store: expansion capped/exhausted (side=server, reason=fake)
[I 12:01:01.000] [mod:some-mod] voxel store: expanded (side=server, pools=9)
";
        let log = parse_voxel_store_log(log_text);
        assert!(!log.any());
        assert!(findings_from(&log, &VoxelEnvelopeReport::default()).is_empty());
    }

    #[test]
    fn stale_previous_boot_lines_are_ignored_after_clean_restart() {
        let log_text = "\
[I 11:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 1000)
[W 11:05:10.000] [service:kiln-build.dll] voxel store: expansion capped/exhausted (side=server, reason=OS safe memory headroom exhausted, req=327688 B, pools=3, capacity=134 MiB, osAvail=400 MiB)
[I 11:06:00.000] [service:kiln-build.dll] voxel store: released 2 dynamic pool(s) (side=server)
[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 2000)
[I 12:00:00.500] [kiln] boot complete; handing control to the game
[I 12:05:00.000] [service:kiln-build.dll] voxel store: released 0 dynamic pool(s) (side=server)
";
        let log = parse_voxel_store_log(log_text);
        assert!(!log.any());
        assert!(findings_from(&log, &VoxelEnvelopeReport::default()).is_empty());
    }

    #[test]
    fn overgrown_local_save_emits_info_and_redacts_display_name_in_report() {
        let saves = VoxelEnvelopeReport {
            worlds: vec![
                WorldVoxelEnvelope {
                    display_name: Some("Alice Private Realm".into()),
                    file: "world0.ksd".into(),
                    path: "/home/alice/secret/world0.ksd".into(),
                    steam_id: Some("12345".into()),
                    base_count: 35,
                    unique_l6_chunks: 34_000,
                    estimated_l6_mib: 31.4,
                    exceeds_vanilla: true,
                },
                WorldVoxelEnvelope {
                    display_name: Some("Bob Realm".into()),
                    file: "world_bob_custom.ksd".into(),
                    path: "/home/bob/world_bob_custom.ksd".into(),
                    steam_id: None,
                    base_count: 20,
                    unique_l6_chunks: 26_000,
                    estimated_l6_mib: 27.0,
                    exceeds_vanilla: true,
                },
            ],
            ..VoxelEnvelopeReport::default()
        };

        let findings = findings_from(&VoxelStoreLogSummary::default(), &saves);
        assert_eq!(findings.len(), 1);
        assert_eq!(findings[0].id, "voxel-store-over-vanilla");
        assert_eq!(findings[0].level, Level::Info);
        assert_eq!(
            findings[0].args.get("worlds").map(String::as_str),
            Some("Alice Private Realm, Bob Realm")
        );

        // Support report uses generic slot filenames only, never custom world titles, custom filenames, or paths.
        let (lines, rf) = report_entries(&VoxelStoreLogSummary::default(), &saves);
        assert_eq!(lines.len(), 1);
        assert!(lines[0].contains("world0.ksd"));
        assert!(lines[0].contains("world.ksd"));
        assert!(!lines[0].contains("Alice Private Realm"));
        assert!(!lines[0].contains("world_bob_custom"));
        assert!(!lines[0].contains("/home/"));
        assert_eq!(rf.len(), 1);
        assert_eq!(rf[0].level, Level::Info);
        assert!(!rf[0].text.contains("Alice Private Realm"));
        assert!(!rf[0].text.contains("world_bob_custom"));
        assert!(!rf[0].text.contains("/home/"));
    }

    #[test]
    fn report_entries_marks_overflow_beyond_five_worlds_in_summary_and_finding() {
        let saves = VoxelEnvelopeReport {
            worlds: (0..6)
                .map(|i| WorldVoxelEnvelope {
                    display_name: Some(format!("Private World {i}")),
                    file: format!("world{i}.ksd"),
                    path: format!("/home/user/world{i}.ksd"),
                    steam_id: None,
                    base_count: 20 + i,
                    unique_l6_chunks: 26_000 + i * 100,
                    estimated_l6_mib: 27.0,
                    exceeds_vanilla: true,
                })
                .collect(),
            ..VoxelEnvelopeReport::default()
        };
        let (lines, rf) = report_entries(&VoxelStoreLogSummary::default(), &saves);
        assert_eq!(lines.len(), 1);
        assert!(lines[0].contains("(+1 more)"), "summary={}", lines[0]);
        assert!(!lines[0].contains("Private World"));
        assert_eq!(rf.len(), 1);
        assert!(rf[0].text.contains("(+1 more)"), "finding={}", rf[0].text);
        assert!(!rf[0].text.contains("Private World"));
    }

    #[test]
    fn end_to_end_doctor_scan_and_report_build_wire_voxel_store() {
        let tmp = std::env::temp_dir().join(format!("kiln-voxel-doc-e2e-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        let game = tmp.join("game");
        let data = tmp.join("data");
        std::fs::create_dir_all(game.join("kiln/logs")).unwrap();
        std::fs::create_dir_all(&data).unwrap();
        std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();

        let install = crate::game::GameInstall {
            id: "test-client".into(),
            kind: GameKind::Client,
            path: game.clone(),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: crate::game::Platform::Proton,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: crate::game::PathMode::Native,
            source: "manual".into(),
        };
        let dirs = crate::paths::DataDirs::at(data.clone());

        // 1. Clean kiln.log -> zero voxel-store findings in Doctor or Report.
        std::fs::write(
            game.join("kiln/logs/kiln.log"),
            "[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 42)\n[I 12:00:01.000] [kiln] boot complete; handing control to the game\n",
        )
        .unwrap();
        let scan_clean = crate::doctor::scan(&ScanInput {
            dirs: &dirs,
            install: &install,
            roots: Some(&[]),
            install_state: None,
            steam_prefers_system32: None,
        });
        assert!(scan_clean.findings.iter().all(|f| f.check != Check::VoxelStore));
        let rep_clean = crate::report::build(&crate::report::ReportInput {
            dirs: Some(dirs.clone()),
            install: Some(install.clone()),
            roots: Some(Vec::new()),
            redactor: Some(crate::report::Redactor::new(None, None, None)),
            ..Default::default()
        });
        assert!(rep_clean.findings.iter().all(|f| !f.id.starts_with("voxel-store-")));
        assert!(!rep_clean.summary.contains("Voxel store:"));

        // 2. kiln.log with expanded + capped/exhausted -> both Warning and Info findings in Doctor and Report.
        std::fs::write(
            game.join("kiln/logs/kiln.log"),
            "\
[I 12:00:00.100] [kiln] Kiln 0.2.0-dev.33.10 starting (pid 43)
[I 12:01:00.000] [service:kiln-build.dll] voxel store: expanded (side=server, pools=2, added=32 MiB, capacity=70 MiB, physical=39 MiB, chunks=31200, osAvail=12000 MiB)
[W 12:01:00.100] [service:kiln-build.dll] voxel store: world exceeded vanilla limit (pools=2, physical=39 MiB, chunks=31200, pendingMips=0); players without Kiln 0.2.0-dev.33.10+ cannot join without losing bases or smearing textures
[W 12:02:00.000] [service:kiln-build.dll] voxel store: expansion capped/exhausted (side=server, reason=configured voxelStoreMaxMiB ceiling reached, req=327688 B, pools=4, capacity=256 MiB, osAvail=512 MiB)
",
        )
        .unwrap();
        let scan_hit = crate::doctor::scan(&ScanInput {
            dirs: &dirs,
            install: &install,
            roots: Some(&[]),
            install_state: None,
            steam_prefers_system32: None,
        });
        assert!(scan_hit.findings.iter().any(|f| f.id == "voxel-store-capped" && f.level == Level::Warning));
        assert!(scan_hit.findings.iter().any(|f| f.id == "voxel-store-over-vanilla" && f.level == Level::Info));

        let rep_hit = crate::report::build(&crate::report::ReportInput {
            dirs: Some(dirs),
            install: Some(install),
            roots: Some(Vec::new()),
            redactor: Some(crate::report::Redactor::new(None, None, None)),
            ..Default::default()
        });
        assert!(rep_hit.findings.iter().any(|f| f.id == "voxel-store-capped" && f.level == Level::Warning));
        assert!(rep_hit.findings.iter().any(|f| f.id == "voxel-store-over-vanilla" && f.level == Level::Info));
        assert!(rep_hit.summary.contains("Voxel store:"));

        let _ = std::fs::remove_dir_all(&tmp);
    }
}
