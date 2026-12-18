//! (0.2.0-dev.33.18, MrIngramm) Kiln Doctor's check and repair for Windows compatibility layers
//! (`AppCompatFlags\Layers`, `crate::compat_layers`):
//! - Per-user (`HKCU`) breaking layers (`RUNASADMIN`, `RUNASHIGHEST`, `ELEVATECREATEPROCESS`, and older Windows
//!   compatibility modes) on the game's exes, `<game>\shroudforge\shroudforge.exe`, and the launcher are repaired
//!   directly by Kiln Doctor (`action: "compat-layers"`, `ChangeOp::RegistryValue`), with confirmation, exact backup
//!   and Undo. Display/DPI settings and custom flags stay.
//! - All-users (`HKLM`) breaking layers need administrator rights: Kiln Doctor never modifies HKLM here. It reports
//!   them as `compat-layers-all-users` (`FixKind::Advice`) with both the manual steps and a pointer to Doctor's
//!   **Windows settings** (`doctor::admin`, which runs the single elevated step behind Windows' UAC prompt with Undo).

use super::{Change, ChangeOp, Check, DoctorFinding, Fix, FixKind, admin, token_of};
use crate::compat_layers::{self as cl, LAYERS_KEY};
use crate::game::{GameInstall, Platform};
use crate::report::Level;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashSet};
use std::path::Path;

/// Registry access for compatibility-layer checks. Production passes Windows' live HKCU/HKLM; tests pass in-memory
/// [`admin::Fake`] registries (no real registry writes in tests).
pub struct CompatRegistries<'a> {
    pub hkcu: &'a dyn admin::Registry,
    pub hklm: Option<&'a dyn admin::Registry>,
    /// The running launcher's exe path (optional; any valid local `kiln-launcher.exe` path matches too).
    pub launcher: Option<&'a Path>,
}

/// Mutable HKCU registry access for repairing/undoing per-user compatibility layers (HKLM stays read-only).
pub struct CompatRegistriesMut<'a> {
    pub hkcu: &'a mut dyn admin::Registry,
    pub hklm: Option<&'a dyn admin::Registry>,
    pub launcher: Option<&'a Path>,
}

impl CompatRegistriesMut<'_> {
    pub fn as_ref(&self) -> CompatRegistries<'_> {
        CompatRegistries {
            hkcu: &*self.hkcu,
            hklm: self.hklm,
            launcher: self.launcher,
        }
    }
}

/// One HKCU `AppCompatFlags\Layers` value preserved in a Doctor backup record for Undo.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct RegistryBackup {
    /// The registry value name (the program's full path).
    pub name: String,
    /// Exact data before repair (preserves `Sz`, `ExpandSz`, or NUL-less `Other`).
    pub before: admin::RegData,
    /// Exact data after repair (`None` means the value was deleted).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub after: Option<admin::RegData>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct CompatEntry {
    pub name: String,
    pub before: admin::RegData,
    pub before_text: String,
    pub after: Option<admin::RegData>,
    pub after_text: Option<String>,
    pub flags: Vec<String>,
}

const HKCU_LAYERS_DISPLAY: &str = r"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

/// Reads all breaking compatibility-layer entries targeting this game's exes, `shroudforge\shroudforge.exe`, or the
/// launcher from `reg`.
pub(super) fn read_entries(
    reg: &dyn admin::Registry,
    install: &GameInstall,
    launcher: Option<&Path>,
) -> Result<Vec<CompatEntry>> {
    let mut out = Vec::new();
    for (name, data) in reg.values(LAYERS_KEY)? {
        if !cl::is_doctor_target(&name, &install.path, &install.exe, launcher) {
            continue;
        }
        let Some(before_text) = cl::value_text(&data) else { continue };
        if before_text.contains('\0') {
            continue;
        }
        let Some(after) = cl::after_reg_data(&data) else { continue };
        let after_text = after.as_ref().and_then(cl::value_text);
        let flags = cl::breaking_flags(&before_text);
        out.push(CompatEntry {
            name,
            before: data,
            before_text,
            after,
            after_text,
            flags,
        });
    }
    out.sort_by(|a, b| cl::norm(&a.name).cmp(&cl::norm(&b.name)));
    out.truncate(32);
    Ok(out)
}

/// Deterministic preview token binding every value name, exact before data, and exact after data.
pub(super) fn plan_token(entries: &[CompatEntry]) -> String {
    let mut parts = vec!["compat-layers".to_string()];
    for e in entries {
        parts.push(e.name.clone());
        parts.push(serde_json::to_string(&e.before).unwrap_or_default());
        parts.push(serde_json::to_string(&e.after).unwrap_or_default());
    }
    token_of(&parts)
}

fn unique_programs(entries: &[CompatEntry]) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for e in entries {
        let p = cl::program(&e.name);
        if !out.iter().any(|existing| existing.eq_ignore_ascii_case(p)) {
            out.push(p.to_string());
        }
    }
    out
}

/// Every flag makes Windows run the program itself as administrator (`RUNASADMIN`, `RUNASHIGHEST`), so the "run as an
/// administrator" words fit. `ELEVATECREATEPROCESS` only elevates what the program starts: it gets the general words.
fn run_as_admin_only(flags: &[String]) -> bool {
    !flags.is_empty() && flags.iter().all(|f| f.eq_ignore_ascii_case("RUNASADMIN") || f.eq_ignore_ascii_case("RUNASHIGHEST"))
}

fn user_finding(entries: &[CompatEntry]) -> DoctorFinding {
    let progs = unique_programs(entries);
    let flags = cl::unique_breaking_flags(entries.iter().map(|e| e.before_text.as_str()));
    let progs_str = progs.join(", ");
    let flags_str = flags.join(", ");
    let admin_only = run_as_admin_only(&flags);
    let reason = if admin_only { "admin" } else { "compat" };

    let (title, text) = if admin_only {
        (
            format!("Windows is set to run {progs_str} as an administrator."),
            format!(
                "Your Windows account has {flags_str} set for {progs_str}. A game running without administrator rights \
                 can't start a program set that way (Windows error 740), which can break ShroudForge's windows and \
                 shortcuts or stop Kiln from loading. The fix clears those settings for your account; display settings \
                 stay, and Undo puts them back."
            ),
        )
    } else {
        (
            format!("Windows compatibility settings are on for {progs_str}."),
            format!(
                "Your Windows account has {flags_str} set for {progs_str}. Running as administrator or in an older \
                 Windows compatibility mode can break helper starts (Windows error 740) or stop Kiln from loading. The \
                 fix clears those settings for your account; display settings stay, and Undo puts them back."
            ),
        )
    };

    let mut changes = Vec::with_capacity(entries.len());
    let mut lines = Vec::with_capacity(entries.len());
    for e in entries {
        changes.push(Change {
            op: ChangeOp::RegistryValue,
            path: e.name.clone(),
            to: e.after_text.clone(),
            size: None,
            line: Some(e.before_text.clone()),
        });
        let line = match &e.after_text {
            Some(after) => format!(
                "Changes {} in {HKCU_LAYERS_DISPLAY} from {} to {after}.",
                e.name, e.before_text
            ),
            None => format!("Removes {} ({}) from {HKCU_LAYERS_DISPLAY}.", e.name, e.before_text),
        };
        lines.push(line);
    }

    let args = BTreeMap::from([
        ("programs".into(), progs_str),
        ("flags".into(), flags_str),
        ("count".into(), entries.len().to_string()),
        ("scope".into(), "user".into()),
        ("reason".into(), reason.into()),
    ]);

    DoctorFinding {
        id: "compat-layers".into(),
        check: Check::CompatLayers,
        level: Level::Warning,
        title,
        text,
        args,
        fix: Some(Fix {
            kind: FixKind::Doctor,
            action: Some("compat-layers".into()),
            changes,
            lines,
            undo: true,
            game_closed: true,
            version: None,
            page: None,
            steps: Vec::new(),
            token: plan_token(entries),
            blocked: None,
        }),
        fingerprint: None,
    }
}

fn all_users_finding(entries: &[CompatEntry]) -> DoctorFinding {
    let progs = unique_programs(entries);
    let flags = cl::unique_breaking_flags(entries.iter().map(|e| e.before_text.as_str()));
    let progs_str = progs.join(", ");
    let flags_str = flags.join(", ");
    let admin_only = run_as_admin_only(&flags);
    let reason = if admin_only { "allUsersAdmin" } else { "allUsersCompat" };

    let (title, text) = if admin_only {
        (
            format!("Windows is set to run {progs_str} as an administrator for all users."),
            format!(
                "Windows' all-users compatibility settings (HKLM) have {flags_str} set for {progs_str}. Changing \
                 all-users settings needs administrator rights, so Kiln never changes them silently. You can clear them \
                 in one step with Undo in Windows settings below, or change them yourself."
            ),
        )
    } else {
        (
            format!("Windows compatibility settings are on for {progs_str} (all users)."),
            format!(
                "Windows' all-users compatibility settings (HKLM) have {flags_str} set for {progs_str}. Changing \
                 all-users settings needs administrator rights, so Kiln never changes them silently. You can clear them \
                 in one step with Undo in Windows settings below, or change them yourself."
            ),
        )
    };

    let mut steps = vec![
        "To clear these in one step with Undo, use Fix in Windows settings below on this page (Windows will ask for administrator rights once).".to_string(),
    ];
    for prog in &progs {
        steps.push(format!(
            "Or change it yourself: right-click {prog}, open Properties > Compatibility, click \"Change settings for all users\", and untick \"Run this program as an administrator\" and any compatibility mode."
        ));
    }

    let args = BTreeMap::from([
        ("programs".into(), progs_str),
        ("flags".into(), flags_str),
        ("count".into(), entries.len().to_string()),
        ("scope".into(), "allUsers".into()),
        ("reason".into(), reason.into()),
    ]);

    DoctorFinding {
        id: "compat-layers-all-users".into(),
        check: Check::CompatLayers,
        level: Level::Warning,
        title,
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
            steps,
            token: plan_token(entries),
            blocked: None,
        }),
        fingerprint: None,
    }
}

/// Checks HKCU and (when supplied) HKLM `AppCompatFlags\Layers` on Windows installs.
pub(super) fn check(
    install: &GameInstall,
    compat: Option<&CompatRegistries<'_>>,
    skipped: &mut Vec<String>,
) -> Vec<DoctorFinding> {
    if install.platform != Platform::Windows {
        return Vec::new();
    }
    let Some(compat) = compat else {
        return Vec::new();
    };
    let mut findings = Vec::new();
    match read_entries(compat.hkcu, install, compat.launcher) {
        Ok(entries) if !entries.is_empty() => findings.push(user_finding(&entries)),
        Ok(_) => {}
        Err(_) => skipped.push("Kiln could not read Windows compatibility settings for this account.".into()),
    }
    if let Some(hklm) = compat.hklm
        && let Ok(entries) = all_users_entries(hklm, install)
        && !entries.is_empty()
    {
        findings.push(all_users_finding(&entries));
    }
    findings
}

/// HKLM's breaking layers exactly as the elevated fix in Windows settings lists them ([`admin::candidates`] for
/// `appcompat-layer`), so the card never names a value that fix would leave alone.
fn all_users_entries(hklm: &dyn admin::Registry, install: &GameInstall) -> Result<Vec<CompatEntry>> {
    let exe = install.path.join(&install.exe).to_string_lossy().into_owned();
    let mut out = Vec::new();
    for e in admin::candidates(hklm, admin::Action::AppcompatLayer, &exe)? {
        let Some(before_text) = cl::value_text(&e.data) else { continue };
        out.push(CompatEntry {
            flags: cl::breaking_flags(&before_text),
            after_text: e.after.as_ref().and_then(cl::value_text),
            name: e.name,
            before: e.data,
            before_text,
            after: e.after,
        });
    }
    out.sort_by(|a, b| cl::norm(&a.name).cmp(&cl::norm(&b.name)));
    Ok(out)
}

/// Validates a backup's registry entries before apply or Undo: only allowlisted targets for this game/launcher and
/// exact allowlisted transitions from `before` -> `after`.
pub(super) fn validate_backup(
    install: &GameInstall,
    launcher: Option<&Path>,
    entries: &[RegistryBackup],
) -> Result<()> {
    let invalid = || Error::new(ErrorCode::Conflict, "The compatibility-settings backup does not match this game.");
    if entries.is_empty() || entries.len() > 32 {
        return Err(invalid());
    }
    let mut seen = HashSet::new();
    for e in entries {
        if !cl::is_doctor_target(&e.name, &install.path, &install.exe, launcher) {
            return Err(invalid());
        }
        if !seen.insert(cl::norm(&e.name)) {
            return Err(invalid());
        }
        let Some(before_text) = cl::value_text(&e.before) else {
            return Err(invalid());
        };
        if before_text.contains('\0') {
            return Err(invalid());
        }
        if cl::after_reg_data(&e.before) != Some(e.after.clone()) {
            return Err(invalid());
        }
    }
    Ok(())
}

fn write_value(reg: &mut dyn admin::Registry, name: &str, data: Option<&admin::RegData>) -> Result<()> {
    match data {
        Some(d) => reg.set(LAYERS_KEY, name, d),
        None => reg.delete(LAYERS_KEY, name),
    }
}

fn matches_live(reg: &dyn admin::Registry, name: &str, expected: &Option<admin::RegData>) -> bool {
    matches!(reg.value(LAYERS_KEY, name), Ok(value) if value == *expected)
}

/// Applies (or undoes) the backed-up HKCU compatibility-layer changes: verifies every live value matches what the
/// preview/repair expects before writing anything, verifies each write, commits history, and rolls back on any error.
pub(super) fn apply_registry(
    hkcu: &mut dyn admin::Registry,
    backup_id: &str,
    entries: &[RegistryBackup],
    undo: bool,
    commit: impl FnOnce() -> Result<()>,
) -> Result<()> {
    let conflict = || Error::new(
        ErrorCode::Conflict,
        "Windows compatibility settings changed since the check. Kiln Doctor left them alone.",
    );
    let pairs: Vec<(&str, Option<admin::RegData>, Option<admin::RegData>)> = entries
        .iter()
        .map(|e| {
            if undo {
                (e.name.as_str(), e.after.clone(), Some(e.before.clone()))
            } else {
                (e.name.as_str(), Some(e.before.clone()), e.after.clone())
            }
        })
        .collect();

    for (name, old, _) in &pairs {
        if !matches_live(hkcu, name, old) {
            return Err(conflict());
        }
    }

    let mut applied = 0usize;
    let result: Result<()> = (|| {
        for (name, old, new) in &pairs {
            if !matches_live(hkcu, name, old) {
                return Err(conflict());
            }
            write_value(hkcu, name, new.as_ref())?;
            applied += 1;
            if !matches_live(hkcu, name, new) {
                return Err(Error::new(
                    ErrorCode::Io,
                    format!("Could not verify Windows compatibility setting change for {name}."),
                ));
            }
        }
        commit()
    })();

    if let Err(error) = result {
        let mut incomplete = false;
        for (name, old, new) in pairs[..applied].iter().rev() {
            if !matches_live(hkcu, name, old)
                && (!matches_live(hkcu, name, new)
                    || write_value(hkcu, name, old.as_ref()).is_err()
                    || !matches_live(hkcu, name, old))
            {
                incomplete = true;
            }
        }
        if incomplete {
            return Err(Error::new(
                ErrorCode::Conflict,
                format!(
                    "Could not put every Windows compatibility setting back. Check {}/{backup_id} before playing. {}",
                    super::BACKUPS,
                    error.message
                ),
            ));
        }
        return Err(error);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::doctor::admin::{Fake, RegData, Registry};
    use crate::doctor::{By, RecordState, ScanInput, repair_with_compat, scan_with_compat, undo_with_compat};
    use crate::game::{GameInstall, GameKind, PathMode, Platform};
    use crate::paths::DataDirs;
    use std::path::PathBuf;

    struct TmpGame {
        root: PathBuf,
        dirs: DataDirs,
        install: GameInstall,
    }

    impl Drop for TmpGame {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.root);
        }
    }

    impl TmpGame {
        fn new(tag: &str, platform: Platform) -> Self {
            let root = std::env::temp_dir().join(format!("kiln-doctor-compat-{tag}-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&root);
            let game = root.join("Enshrouded");
            std::fs::create_dir_all(game.join("kiln")).unwrap();
            let install = GameInstall {
                id: format!("g-{tag}"),
                kind: GameKind::Client,
                path: game,
                exe: "enshrouded.exe".into(),
                app_id: crate::CLIENT_APP_ID,
                library: None,
                platform,
                prefix: None,
                build_id: None,
                exe_sha256: None,
                steam_flavor: None,
                path_mode: PathMode::Native,
                source: "manual".into(),
            };
            let dirs = DataDirs::at(root.join("data"));
            Self { root, dirs, install }
        }

        fn input(&self) -> ScanInput<'_> {
            ScanInput {
                dirs: &self.dirs,
                install: &self.install,
                roots: Some(&[]),
                install_state: None,
                steam_prefers_system32: None,
            }
        }

        fn exe_path(&self, rel: &str) -> String {
            self.install.path.join(rel).to_string_lossy().into_owned()
        }
    }

    #[test]
    fn hkcu_scan_repair_and_undo_round_trip_on_fake_registry() {
        let fx = TmpGame::new("hkcu-rt", Platform::Windows);
        let sf = fx.exe_path("shroudforge/shroudforge.exe");
        let game_exe = fx.exe_path("enshrouded.exe");
        let launcher = r"C:\Users\player\AppData\Local\Kiln Launcher\kiln-launcher.exe";
        let other = r"C:\Windows\notepad.exe";
        let utf16 = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();

        let mut hkcu = Fake::default();
        hkcu.put(LAYERS_KEY, &sf, RegData::Sz("~ HIGHDPIAWARE RUNASADMIN".into()));
        hkcu.put(LAYERS_KEY, &game_exe, RegData::Sz("$ ~ WIN8RTM RUNASHIGHEST".into()));
        hkcu.put(LAYERS_KEY, launcher, RegData::Other { kind: 1, bytes: utf16("~ RUNASADMIN") });
        hkcu.put(LAYERS_KEY, &fx.exe_path("enshrouded_server.exe"), RegData::Sz("~ HIGHDPIAWARE".into()));
        hkcu.put(LAYERS_KEY, &fx.exe_path("random_tool.exe"), RegData::Sz("~ RUNASADMIN".into()));
        hkcu.put(LAYERS_KEY, other, RegData::Sz("~ RUNASADMIN".into()));

        let scan = scan_with_compat(
            &fx.input(),
            Some(&CompatRegistries { hkcu: &hkcu, hklm: None, launcher: Some(Path::new(launcher)) }),
        );
        let finding = scan.findings.iter().find(|f| f.id == "compat-layers").expect("compat-layers finding");
        assert_eq!(finding.check, Check::CompatLayers);
        assert_eq!(finding.level, Level::Warning);
        assert_eq!(finding.args["scope"], "user");
        assert_eq!(finding.args["reason"], "compat");
        assert_eq!(finding.args["count"], "3");
        let fix = finding.fix.as_ref().expect("fix");
        assert_eq!(fix.kind, FixKind::Doctor);
        assert_eq!(fix.action.as_deref(), Some("compat-layers"));
        assert!(fix.undo);
        assert_eq!(fix.changes.len(), 3);
        assert!(fix.changes.iter().all(|c| c.op == ChangeOp::RegistryValue));
        let sf_change = fix.changes.iter().find(|c| c.path == sf).unwrap();
        assert_eq!(sf_change.line.as_deref(), Some("~ HIGHDPIAWARE RUNASADMIN"));
        assert_eq!(sf_change.to.as_deref(), Some("~ HIGHDPIAWARE"));
        let launcher_change = fix.changes.iter().find(|c| c.path == launcher).unwrap();
        assert_eq!(launcher_change.to, None);

        // Apply repair
        let mut regs = CompatRegistriesMut { hkcu: &mut hkcu, hklm: None, launcher: Some(Path::new(launcher)) };
        let rec = repair_with_compat(
            &fx.input(),
            Some(&mut regs),
            "compat-layers",
            &fix.token,
            By::Launcher,
            &|_| Ok(()),
        )
        .expect("repair succeeds");
        assert_eq!(rec.state, RecordState::Done);
        assert!(rec.can_undo());
        assert_eq!(hkcu.value(LAYERS_KEY, &sf).unwrap(), Some(RegData::Sz("~ HIGHDPIAWARE".into())));
        assert_eq!(hkcu.value(LAYERS_KEY, &game_exe).unwrap(), None);
        assert_eq!(hkcu.value(LAYERS_KEY, launcher).unwrap(), None);
        assert_eq!(hkcu.value(LAYERS_KEY, other).unwrap(), Some(RegData::Sz("~ RUNASADMIN".into())), "notepad untouched");
        assert_eq!(
            hkcu.value(LAYERS_KEY, &fx.exe_path("enshrouded_server.exe")).unwrap(),
            Some(RegData::Sz("~ HIGHDPIAWARE".into())),
            "display-only entry untouched"
        );
        assert_eq!(
            hkcu.value(LAYERS_KEY, &fx.exe_path("random_tool.exe")).unwrap(),
            Some(RegData::Sz("~ RUNASADMIN".into())),
            "non-target exe untouched"
        );

        // Re-scan: finding is gone, history record is undoable, support report summarizes it
        let after = scan_with_compat(
            &fx.input(),
            Some(&CompatRegistries { hkcu: &hkcu, hklm: None, launcher: Some(Path::new(launcher)) }),
        );
        assert!(!after.findings.iter().any(|f| f.id == "compat-layers"));
        assert_eq!(after.history.len(), 1);
        assert!(after.history[0].can_undo());
        let (_, report_lines) = crate::doctor::report_history(&fx.install.path).unwrap();
        assert!(report_lines.iter().any(|l| l.contains("compat-layers")), "{report_lines:?}");

        // Undo puts exact original values (including NUL-less Other) back
        let mut regs = CompatRegistriesMut { hkcu: &mut hkcu, hklm: None, launcher: Some(Path::new(launcher)) };
        let undone = undo_with_compat(&fx.install, Some(&mut regs), &rec.id, By::Launcher).expect("undo succeeds");
        assert_eq!(undone.state, RecordState::Undone);
        assert!(!undone.can_undo());
        assert_eq!(hkcu.value(LAYERS_KEY, &sf).unwrap(), Some(RegData::Sz("~ HIGHDPIAWARE RUNASADMIN".into())));
        assert_eq!(hkcu.value(LAYERS_KEY, &game_exe).unwrap(), Some(RegData::Sz("$ ~ WIN8RTM RUNASHIGHEST".into())));
        assert_eq!(
            hkcu.value(LAYERS_KEY, launcher).unwrap(),
            Some(RegData::Other { kind: 1, bytes: utf16("~ RUNASADMIN") })
        );

        let restored = scan_with_compat(
            &fx.input(),
            Some(&CompatRegistries { hkcu: &hkcu, hklm: None, launcher: Some(Path::new(launcher)) }),
        );
        assert!(restored.findings.iter().any(|f| f.id == "compat-layers"));
    }

    #[test]
    fn hkcu_conflicts_rollback_and_tampered_backup_are_handled_safely() {
        let fx = TmpGame::new("hkcu-safe", Platform::Windows);
        let sf = fx.exe_path("shroudforge/shroudforge.exe");
        let game_exe = fx.exe_path("enshrouded.exe");
        let mut hkcu = Fake::default();
        hkcu.put(LAYERS_KEY, &sf, RegData::Sz("~ RUNASADMIN".into()));
        hkcu.put(LAYERS_KEY, &game_exe, RegData::Sz("~ ELEVATECREATEPROCESS HIGHDPIAWARE".into()));

        let scan = scan_with_compat(&fx.input(), Some(&CompatRegistries { hkcu: &hkcu, hklm: None, launcher: None }));
        let finding = scan.findings.iter().find(|f| f.id == "compat-layers").unwrap();
        assert_eq!(finding.args["reason"], "compat", "ELEVATECREATEPROCESS does not run the game as administrator");
        let token = finding.fix.as_ref().unwrap().token.clone();

        // 1. Value changed after preview -> refused before any write
        hkcu.put(LAYERS_KEY, &sf, RegData::Sz("~ HIGHDPIAWARE RUNASADMIN".into()));
        let writes_before = hkcu.writes;
        let mut regs = CompatRegistriesMut { hkcu: &mut hkcu, hklm: None, launcher: None };
        let err = repair_with_compat(&fx.input(), Some(&mut regs), "compat-layers", &token, By::Launcher, &|_| Ok(()))
            .unwrap_err();
        assert_eq!(err.code, ErrorCode::Conflict);
        assert_eq!(hkcu.writes, writes_before, "no registry writes on stale token");

        // 2. Halfway write failure -> first write rolled back
        let scan2 = scan_with_compat(&fx.input(), Some(&CompatRegistries { hkcu: &hkcu, hklm: None, launcher: None }));
        let token2 = scan2.findings.iter().find(|f| f.id == "compat-layers").unwrap().fix.as_ref().unwrap().token.clone();
        hkcu.fail_at = Some(hkcu.writes + 1);
        let mut regs = CompatRegistriesMut { hkcu: &mut hkcu, hklm: None, launcher: None };
        let err = repair_with_compat(&fx.input(), Some(&mut regs), "compat-layers", &token2, By::Launcher, &|_| Ok(()))
            .unwrap_err();
        assert_eq!(err.code, ErrorCode::Permission);
        hkcu.fail_at = None;
        assert_eq!(hkcu.value(LAYERS_KEY, &sf).unwrap(), Some(RegData::Sz("~ HIGHDPIAWARE RUNASADMIN".into())));
        assert_eq!(
            hkcu.value(LAYERS_KEY, &game_exe).unwrap(),
            Some(RegData::Sz("~ ELEVATECREATEPROCESS HIGHDPIAWARE".into()))
        );

        // 3. Succeed, then edit registry before Undo -> Undo refuses and leaves edited value alone
        let mut regs = CompatRegistriesMut { hkcu: &mut hkcu, hklm: None, launcher: None };
        let rec = repair_with_compat(&fx.input(), Some(&mut regs), "compat-layers", &token2, By::Launcher, &|_| Ok(()))
            .unwrap();
        hkcu.put(LAYERS_KEY, &sf, RegData::Sz("~ WIN7RTM".into()));
        let writes_before = hkcu.writes;
        let mut regs = CompatRegistriesMut { hkcu: &mut hkcu, hklm: None, launcher: None };
        let err = undo_with_compat(&fx.install, Some(&mut regs), &rec.id, By::Launcher).unwrap_err();
        assert_eq!(err.code, ErrorCode::Conflict);
        assert_eq!(hkcu.writes, writes_before, "Undo wrote nothing after external change");
        assert_eq!(hkcu.value(LAYERS_KEY, &sf).unwrap(), Some(RegData::Sz("~ WIN7RTM".into())));

        // 4. Forged backup targeting notepad.exe is rejected by validate_backup
        let forged = vec![RegistryBackup {
            name: r"C:\Windows\notepad.exe".into(),
            before: RegData::Sz("~ RUNASADMIN".into()),
            after: None,
        }];
        assert_eq!(validate_backup(&fx.install, None, &forged).unwrap_err().code, ErrorCode::Conflict);
    }

    #[test]
    fn run_as_administrator_words_only_for_runasadmin_and_runashighest() {
        let f = |v: &[&str]| v.iter().map(|s| s.to_string()).collect::<Vec<_>>();
        assert!(run_as_admin_only(&f(&["RUNASADMIN"])));
        assert!(run_as_admin_only(&f(&["runasadmin", "RunAsHighest"])));
        assert!(!run_as_admin_only(&f(&["ELEVATECREATEPROCESS"])));
        assert!(!run_as_admin_only(&f(&["RUNASADMIN", "WIN8RTM"])));
        assert!(!run_as_admin_only(&[]));
    }

    /// A Windows game folder that need not exist: [`check`] reads only the registry.
    fn windows_install() -> GameInstall {
        GameInstall {
            id: "g-win".into(),
            kind: GameKind::Client,
            path: PathBuf::from(r"C:\Games\Enshrouded"),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform: Platform::Windows,
            prefix: None,
            build_id: None,
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Native,
            source: "manual".into(),
        }
    }

    struct FailReg;
    impl Registry for FailReg {
        fn value(&self, _: &str, _: &str) -> Result<Option<RegData>> {
            Err(Error::new(ErrorCode::Permission, "denied"))
        }
        fn values(&self, _: &str) -> Result<Vec<(String, RegData)>> {
            Err(Error::new(ErrorCode::Permission, "denied"))
        }
        fn subkeys(&self, _: &str) -> Result<Vec<String>> {
            Err(Error::new(ErrorCode::Permission, "denied"))
        }
        fn set(&mut self, _: &str, _: &str, _: &RegData) -> Result<()> {
            Err(Error::new(ErrorCode::Permission, "denied"))
        }
        fn delete(&mut self, _: &str, _: &str) -> Result<()> {
            Err(Error::new(ErrorCode::Permission, "denied"))
        }
        fn delete_key(&mut self, _: &str) -> Result<()> {
            Err(Error::new(ErrorCode::Permission, "denied"))
        }
    }

    #[test]
    fn hklm_is_reported_as_advice_never_modified_and_proton_is_skipped() {
        let install = windows_install();
        let sf = r"C:\Games\Enshrouded\shroudforge\shroudforge.exe";
        let launcher = r"C:\Users\player\AppData\Local\Kiln Launcher\kiln-launcher.exe";
        // a launcher exe saved under another name: HKCU's fix knows the running launcher's path, the elevated fix
        // (and so the all-users card) only kiln-launcher.exe
        let renamed = r"D:\Downloads\kiln-launcher (1).exe";
        let hkcu = Fake::default();
        let mut hklm = Fake::default();
        hklm.put(LAYERS_KEY, sf, RegData::Sz("~ RUNASADMIN".into()));
        hklm.put(LAYERS_KEY, launcher, RegData::Sz("~ RUNASHIGHEST HIGHDPIAWARE".into()));
        hklm.put(LAYERS_KEY, renamed, RegData::Sz("~ RUNASADMIN".into()));
        hklm.put(LAYERS_KEY, r"C:\Games\Enshrouded\other_tool.exe", RegData::Sz("~ RUNASADMIN".into()));

        let regs = CompatRegistries { hkcu: &hkcu, hklm: Some(&hklm), launcher: Some(Path::new(renamed)) };
        let mut skipped = Vec::new();
        let findings = check(&install, Some(&regs), &mut skipped);
        assert!(skipped.is_empty(), "{skipped:?}");
        assert!(!findings.iter().any(|f| f.id == "compat-layers"));
        let all_users = findings.iter().find(|f| f.id == "compat-layers-all-users").expect("HKLM finding");
        assert_eq!(all_users.check, Check::CompatLayers);
        assert_eq!(all_users.args["scope"], "allUsers");
        assert_eq!(all_users.args["reason"], "allUsersAdmin");
        assert_eq!(all_users.args["programs"], "shroudforge.exe, kiln-launcher.exe");
        assert_eq!(all_users.args["count"], "2");
        let fix = all_users.fix.as_ref().unwrap();
        assert_eq!(fix.kind, FixKind::Advice);
        assert!(fix.changes.is_empty() && !fix.undo);
        assert!(all_users.text.contains("administrator"));
        assert!(fix.steps.iter().any(|s| s.contains("Windows settings")));
        assert!(fix.steps.iter().any(|s| s.contains("Change settings for all users")));

        // The card names exactly what the elevated fix in Windows settings would change
        let exe = r"C:\Games\Enshrouded\enshrouded.exe";
        let elevated = admin::candidates(&hklm, admin::Action::AppcompatLayer, exe).unwrap();
        let mut names: Vec<&str> = elevated.iter().map(|e| e.name.as_str()).collect();
        names.sort_by_key(|n| n.to_lowercase());
        assert_eq!(names, [sf, launcher]);
        assert_eq!(hklm.writes, 0, "the check only reads");

        // The same values in HKCU: the running launcher's own path counts there too
        let mut hkcu2 = Fake::default();
        hkcu2.put(LAYERS_KEY, renamed, RegData::Sz("~ RUNASADMIN".into()));
        let regs = CompatRegistries { hkcu: &hkcu2, hklm: None, launcher: Some(Path::new(renamed)) };
        let user = check(&install, Some(&regs), &mut skipped);
        assert_eq!(user.iter().find(|f| f.id == "compat-layers").map(|f| f.args["programs"].as_str()), Some("kiln-launcher (1).exe"));

        // Unelevated doctor::repair never runs an advice card. HKLM values are named by Windows paths, so only a game
        // folder with one (the Windows runner's temp folder) has the card to ask for.
        let fx = TmpGame::new("hklm-advice", Platform::Windows);
        let sf_tmp = fx.exe_path("shroudforge/shroudforge.exe");
        let mut hklm_tmp = Fake::default();
        hklm_tmp.put(LAYERS_KEY, &sf_tmp, RegData::Sz("~ RUNASADMIN".into()));
        let mut hkcu_tmp = Fake::default();
        let scan = scan_with_compat(&fx.input(), Some(&CompatRegistries { hkcu: &hkcu_tmp, hklm: Some(&hklm_tmp), launcher: None }));
        let token = scan.findings.iter().find(|f| f.id == "compat-layers-all-users").map(|f| f.fix.as_ref().unwrap().token.clone());
        assert_eq!(token.is_some(), cfg!(windows));
        let mut regs = CompatRegistriesMut { hkcu: &mut hkcu_tmp, hklm: Some(&hklm_tmp), launcher: None };
        let err = repair_with_compat(&fx.input(), Some(&mut regs), "compat-layers-all-users", &token.unwrap_or_default(), By::Launcher, &|_| Ok(()))
            .unwrap_err();
        assert_eq!(err.code, if cfg!(windows) { ErrorCode::Refused } else { ErrorCode::NotFound });
        assert_eq!(hklm_tmp.value(LAYERS_KEY, &sf_tmp).unwrap(), Some(RegData::Sz("~ RUNASADMIN".into())));
        assert_eq!(hkcu_tmp.writes, 0);

        // Non-Windows (Proton) does not check Windows registry layers
        let proton = TmpGame::new("proton", Platform::Proton);
        let mut hkcu_p = Fake::default();
        hkcu_p.put(LAYERS_KEY, &proton.exe_path("shroudforge/shroudforge.exe"), RegData::Sz("~ RUNASADMIN".into()));
        let pscan = scan_with_compat(&proton.input(), Some(&CompatRegistries { hkcu: &hkcu_p, hklm: None, launcher: None }));
        assert!(!pscan.findings.iter().any(|f| f.check == Check::CompatLayers));

        // Unreadable HKCU records a skipped note; unreadable HKLM stays quiet while HKCU still runs
        let fail_reg = FailReg;
        let mut skipped = Vec::new();
        let bad_hkcu = check(&install, Some(&CompatRegistries { hkcu: &fail_reg, hklm: Some(&hklm), launcher: None }), &mut skipped);
        assert!(skipped.iter().any(|s| s.contains("Windows compatibility settings")), "{skipped:?}");
        assert!(bad_hkcu.iter().any(|f| f.id == "compat-layers-all-users"), "HKLM still reported");

        let mut good_hkcu = Fake::default();
        good_hkcu.put(LAYERS_KEY, sf, RegData::Sz("~ RUNASADMIN".into()));
        let mut skipped = Vec::new();
        let bad_hklm = check(&install, Some(&CompatRegistries { hkcu: &good_hkcu, hklm: Some(&fail_reg), launcher: None }), &mut skipped);
        assert!(bad_hklm.iter().any(|f| f.id == "compat-layers"));
        assert!(skipped.is_empty(), "HKLM failure stays quiet: {skipped:?}");
    }
}
