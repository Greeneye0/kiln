//! Kiln Doctor's quick check before Play (owner 2026-12-12: "quick checks every start, nothing heavy";
//! docs/kiln/launcher/doctor.md "Before each Play"). The launcher runs it right before each start and, when it finds
//! something, shows it with **Fix** (the Doctor page's own confirmed repair) and **Play anyway**. It never blocks a start:
//! a check that fails, panics or runs out of time is skipped, and the start goes on.
//!
//! Only cheap checks run here:
//! - the game's data files against Steam's record by **size** only ([`super::game_data`] without hashing; the Doctor
//!   page's full check also compares `enshrouded.kfc`'s SHA-1). Only a mismatch with Steam's file list now counts: a
//!   missing list, a Steam record that is missing, other or busy, and an earlier start's failure show nothing here;
//! - another loader's own loader next to the game on Windows ([`super::check_outside_loaders`]; under Wine/Proton that
//!   depends on the last start, which only the Doctor page reports);
//! - `kiln/chain.ini` lines to DLLs that are gone ([`super::check_chain_missing`]);
//! - Kiln's own files are there and `dinput8.dll` is Kiln's ([`kiln_files_present`]: file presence and the proxy's
//!   class, no hashing; the page's check also hashes them).
//!
//! No network, no hashing of big data files, nothing written. The measured time is in [`Quick::ms`] and the launcher's
//! log line ([`log_line`]).

use super::*;
use std::time::{Duration, Instant};

/// The most the quick check takes: past it the checks left are skipped and it says so ([`Quick::timed_out`]). The
/// launcher waits for it a little longer at most, then starts anyway.
pub const BUDGET: Duration = Duration::from_millis(1500);

/// The quick check's result.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Quick {
    pub game_id: String,
    /// When (RFC 3339 UTC).
    pub at: String,
    /// How long it took, in milliseconds.
    pub ms: u64,
    /// What it found, worst first: the same ids, words and fixes as the Doctor page's ([`super::scan`]), without a plan
    /// token (Fix opens the page, which checks again).
    pub findings: Vec<DoctorFinding>,
    /// Checks that did not run or failed, and why (English). The start goes on all the same.
    #[serde(default)]
    pub skipped: Vec<String>,
    /// It ran out of time ([`BUDGET`]): the checks after that point did not run.
    #[serde(default)]
    pub timed_out: bool,
}

type Step<'a> = (&'static str, Box<dyn FnOnce() -> std::result::Result<Vec<DoctorFinding>, String> + 'a>);

/// Runs the cheap checks of the game in `input`, in at most `budget`. Reads only; never fails (a check that errs or
/// panics is listed in [`Quick::skipped`]).
pub fn check(input: &ScanInput<'_>, budget: Duration) -> Quick {
    let t0 = Instant::now();
    let install = input.install;
    let game = install.path.as_path();
    let mut out = Quick { game_id: install.id.clone(), at: crate::util::now_rfc3339(), ms: 0, findings: Vec::new(), skipped: Vec::new(), timed_out: false };
    // a running game is refused by the start itself; its files are in use
    if crate::proc::find_game(install).ok().flatten().is_some() {
        out.skipped.push("The game runs: nothing was checked.".into());
        out.ms = t0.elapsed().as_millis() as u64;
        return out;
    }
    // Steam's own record must say the game is installed and idle: anything else (updating, a missing or other record)
    // is no evidence, and the data files are not compared
    let steam = super::steam_state(install).map_err(|e| e.message);
    let profile = crate::profile::read_game_profile(game).ok().flatten();
    let windows = install.platform == Platform::Windows;
    let steps: Vec<Step<'_>> = vec![
        ("game data", Box::new(move || match steam {
            Ok(false) => game_data(input, false).map(|f| f.into_iter().collect()),
            Ok(true) => Err("Steam is updating or checking the game's files: the data files were not compared.".into()),
            Err(why) => Err(why),
        })),
        // under Wine/Proton whether another loader loads is known only from the last start: the Doctor page says that,
        // not the check before Play
        ("loaders", Box::new(move || Ok(if windows { check_outside_loaders(input, profile.as_ref()) } else { Vec::new() }))),
        ("chain.ini", Box::new(|| Ok(check_chain_missing(game).into_iter().collect()))),
        ("Kiln's files", Box::new(|| Ok(kiln_files_present(game).into_iter().collect()))),
    ];
    for (name, step) in steps {
        if t0.elapsed() >= budget {
            out.timed_out = true;
            out.skipped.push(format!("{name}: not checked (out of time)"));
            continue;
        }
        match std::panic::catch_unwind(std::panic::AssertUnwindSafe(step)) {
            Ok(Ok(found)) => out.findings.extend(found),
            Ok(Err(why)) => out.skipped.push(format!("{name}: {why}")),
            Err(_) => out.skipped.push(format!("{name}: the check failed")),
        }
    }
    out.findings.sort_by(|a, b| a.level.cmp(&b.level).then(a.check.cmp(&b.check)).then(a.id.cmp(&b.id)));
    // no plan to run from here: Fix opens the Doctor page, whose own full check makes the plan the player confirms
    for fix in out.findings.iter_mut().filter_map(|f| f.fix.as_mut()) {
        fix.token.clear();
    }
    out.ms = t0.elapsed().as_millis() as u64;
    out
}

/// Kiln's files by presence only: each file of the install receipt is there (config files aside) and `dinput8.dll` is
/// Kiln's. The same finding as the page's [`super::check_kiln_files`], built without hashing any file.
fn kiln_files_present(game: &Path) -> Option<DoctorFinding> {
    let receipt = crate::install::read_receipt(game).ok().flatten()?;
    let missing: Vec<String> = receipt
        .files
        .iter()
        .filter(|f| !f.config)
        .filter(|f| matches!(std::fs::symlink_metadata(game.join(&f.path)), Err(e) if e.kind() == std::io::ErrorKind::NotFound))
        .map(|f| f.path.clone())
        .collect();
    let proxy = crate::pe::classify_proxy(&game.join(crate::install::PROXY)).ok();
    let st = InstallState {
        installed: true,
        receipt: Some(receipt),
        proxy,
        modified: missing.clone(),
        missing_files: missing,
        repair_blocked: None,
        upgrade_available: None,
        missing_parts: Vec::new(),
        switch_back: None,
        core_version: None,
    };
    check_kiln_files(&st)
}

/// The launcher's log line: `quick check before Play: no problems (12 ms)` or the finding ids, what was skipped and
/// whether it ran out of time.
pub fn log_line(q: &Quick) -> String {
    let found = if q.findings.is_empty() {
        "no problems".to_string()
    } else {
        q.findings.iter().map(|f| f.id.as_str()).collect::<Vec<_>>().join(", ")
    };
    let skipped = if q.skipped.is_empty() { String::new() } else { format!("; skipped: {}", q.skipped.join("; ")) };
    let late = if q.timed_out { "; out of time, the start went on" } else { "" };
    format!("quick check before Play in {}: {found} ({} ms){skipped}{late}", q.game_id, q.ms)
}

#[cfg(test)]
#[path = "quick_tests.rs"]
mod tests;
