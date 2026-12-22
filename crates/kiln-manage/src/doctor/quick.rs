//! Kiln Doctor's quick check before Play (owner 2026-12-12: "quick checks every start, nothing heavy";
//! docs/kiln/launcher/doctor.md "Before each Play"). The launcher runs it right before each start and, when it finds
//! something, shows it with **Fix** (the Doctor page's own confirmed repair) and **Play anyway**. It never blocks a start:
//! a check that fails, panics or runs out of time is skipped, and the start goes on.
//!
//! Only cheap checks run here:
//! - the game's data files against Steam's record by size. For possible mixed builds [`super::game_data`]
//!   also checks the backup header (at most 16 MiB). Only a mismatch with Steam's file list now counts: a
//!   missing list, a Steam record that is missing, other or busy, and an earlier start's failure show nothing here;
//! - another loader's own loader next to the game on Windows ([`outside_loaders`]; under Wine/Proton that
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
pub const BUDGET: Duration = Duration::from_millis(100);

/// The budget of the tests whose point is what the check finds, not how fast it is. On a loaded runner (win1 capped at
/// x4.65) the work that takes 10-30 ms on an idle machine took 100-177 ms, [`BUDGET`] ran out, the findings were
/// dropped and a different test failed each run (bugs-3324-tests review). The out-of-time path has its own test with
/// a zero budget; the tests that prove the check stays cheap assert [`TEST_CHEAP_MS`] on its measured time.
#[cfg(test)]
pub(crate) const TEST_BUDGET: Duration = Duration::from_secs(30);

/// The most a quick check of a test game at real sizes may take: ten times [`BUDGET`], generous on a loaded runner
/// and still far under what reading or hashing a game data file of 48 GiB, or the page's full inventory, would take.
#[cfg(test)]
pub(crate) const TEST_CHEAP_MS: u64 = 1000;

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
    /// token (Fix opens the page, which checks again) and with each one's [`DoctorFinding::fingerprint`].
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
    if !matches!(crate::proc::find_game(install), Ok(None)) {
        out.skipped.push("Could not confirm the game is closed. Nothing was checked.".into());
        out.ms = t0.elapsed().as_millis() as u64;
        return out;
    }
    // Steam's own record must say the game is installed and idle: anything else (updating, a missing or other record)
    // is no evidence, and the data files are not compared
    let steam = super::steam_state(install).map_err(|e| e.message);
    if matches!(steam, Ok(true)) {
        out.skipped.push("Steam is updating or checking the game. Skipped the quick check.".into());
        out.ms = t0.elapsed().as_millis() as u64;
        return out;
    }
    let windows = install.platform == Platform::Windows;
    let steps: Vec<Step<'_>> = vec![
        ("game data", Box::new(move || match steam {
            Ok(false) => game_data(input, false, None).map(|(f, _)| f.into_iter().collect()),
            Ok(true) => Err("Steam is updating or checking the game's files: the data files were not compared.".into()),
            Err(why) => Err(why),
        })),
        // under Wine/Proton whether another loader loads is known only from the last start: the Doctor page says that,
        // not the check before Play
        ("loaders", Box::new(move || if windows { outside_loaders(game, t0, budget) } else { Ok(Vec::new()) })),
        ("chain.ini", Box::new(|| Ok(local_chain_missing(game, t0, budget).into_iter().collect()))),
        ("Kiln's files", Box::new(|| Ok(kiln_files_present(game, t0, budget)))),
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
    if t0.elapsed() >= budget {
        out.timed_out = true;
        out.findings.clear();
    }
    out.findings.sort_by(|a, b| a.level.cmp(&b.level).then(a.check.cmp(&b.check)).then(a.id.cmp(&b.id)));
    // no plan to run from here: Fix opens the Doctor page, whose own full check makes the plan the player confirms.
    // What stays is the finding's fingerprint, for the launcher's "Play anyway" until it changes.
    for f in &mut out.findings {
        f.fingerprint = Some(fingerprint(f));
        if let Some(fix) = f.fix.as_mut() {
            fix.token.clear();
        }
    }
    out.ms = t0.elapsed().as_millis() as u64;
    out
}

/// [`DoctorFinding::fingerprint`]: SHA-256 (hex) of the finding's id, level, plan token and values. The token already
/// binds what the check saw (the data files' sizes and Steam's record, the loader's file, the chain lines), the values
/// what the player is told: any change there is another fingerprint. One-way: the token cannot be read back from it.
pub fn fingerprint(f: &DoctorFinding) -> String {
    let token = f.fix.as_ref().map(|x| x.token.clone()).unwrap_or_default();
    let level = serde_json::to_string(&f.level).expect("a level serializes");
    let args = serde_json::to_string(&f.args).expect("strings serialize");
    token_of(&[f.id.clone(), level, token, args])
}

/// Read bounded local inputs only. In particular, never invoke the full loader inventory,
/// which also visits library sources, mod folders, external paths and the previous launch.
pub(super) fn small_json<T: serde::de::DeserializeOwned>(game: &Path, name: &str) -> Option<T> {
    let file = game.join(name);
    crate::engine_mods::refuse_symlink_path(game, &file).ok()?;
    let bytes = read_bounded(&file, 2 << 20).ok()??;
    serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).ok()
}

fn proxy_class(path: &Path) -> Option<crate::pe::ProxyClass> {
    let bytes = read_bounded(path, 8 << 20).ok()??;
    Some(crate::pe::inspect_bytes(&bytes))
}

fn outside_loaders(game: &Path, start: Instant, budget: Duration) -> std::result::Result<Vec<DoctorFinding>, String> {
    let Some(profile) = small_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE)
        .filter(|p| p.format == 1) else { return Ok(Vec::new()) };
    let view = crate::own_loaders::ProfileView::of_file(&profile);
    let mut names: Vec<_> = crate::engines::PROXY_NAMES.into_iter().filter(|n| movable(n))
        .map(|n| (n.to_string(), false)).collect();
    if let Ok(Some(bytes)) = chain_bytes(game) {
        names.extend(crate::chain::parse(&bytes).chain.into_iter()
            .filter(|e| e.relative && e.status == crate::chain::EntryStatus::Ok)
            .map(|e| (format!("kiln/{}", e.path), true)));
    }
    let mut found = Vec::new();
    let sf_dropins = std::cell::OnceCell::new();
    for (name, chained) in names {
        if start.elapsed() >= budget { break; }
        let Ok(Some(path)) = game_file(game, &name) else { continue };
        let Some(class) = proxy_class(&path).filter(|c| c.modified.is_none()) else { continue };
        let Some(engine) = crate::engines::Engine::of_proxy(class.kind).filter(|e| hosted_engine(*e)) else { continue };
        // the page's gate ([`super::loader_counts`]), over the kinds that engine's loader runs (ShroudForge's runs EML too)
        let kinds: Vec<ModKind> = ModKind::ALL.into_iter()
            .filter(|k| k.engine() == Some(engine) || (engine == crate::engines::Engine::ShroudForge && *k == ModKind::Eml))
            .collect();
        if !loader_counts(game, &view, engine, &kinds, &sf_dropins) {
            continue;
        }
        let id = format!("outside-loader-{}", engine_word(engine));
        if found.iter().any(|f: &DoctorFinding| f.id == id) { continue; }
        // This is a hint only. No inventory of affected mods and no restorable plan before Play.
        let mut plan = LoaderPlan { engine, kinds: Vec::new(), files: Vec::new(), chain: Vec::new(),
            targets: BTreeMap::new(), chain_hash: String::new(), only_there: Vec::new() };
        if chained {
            let entry = name["kiln/".len()..].to_string();
            plan.targets.insert(entry.clone(), String::new());
            plan.chain.push(entry);
        } else {
            plan.files.push((name, class.size.unwrap_or(0), String::new()));
        }
        let mut finding = loader_finding(&plan);
        if let Some(fix) = &mut finding.fix {
            fix.changes.clear();
            fix.lines.clear();
        }
        found.push(finding);
    }
    Ok(found)
}

/// Do not follow absolute paths from the chain file before Play, even mapped drives.
fn local_chain_missing(game: &Path, start: Instant, budget: Duration) -> Option<DoctorFinding> {
    let bytes = chain_bytes(game).ok()??;
    let ini = crate::chain::parse(&bytes);
    let mut missing_files = Vec::<String>::new();
    for entry in ini.chain.iter().chain(&ini.late) {
        if start.elapsed() >= budget || entry.status == crate::chain::EntryStatus::Refused {
            return None;
        }
        if entry.relative && missing(game, &entry.path) && !missing_files.iter().any(|m| m.eq_ignore_ascii_case(&entry.path)) {
            missing_files.push(entry.path.clone());
        }
    }
    chain_missing_finding(&bytes, missing_files)
}

/// Kiln's files by presence only: each file of the install receipt is there (config files aside) and `dinput8.dll` is
/// Kiln's. The same finding as the page's [`super::check_kiln_files`], built without hashing any file. When the proxy
/// slot is replaced or case-colliding, also runs a bounded mixed-component inventory check.
fn kiln_files_present(game: &Path, start: Instant, budget: Duration) -> Vec<DoctorFinding> {
    let Some(receipt) = small_json::<crate::install::InstallReceipt>(game, crate::paths::game::RECEIPT) else {
        return Vec::new();
    };
    if receipt.format != 1 || receipt.files.len() > 4096 { return Vec::new(); }
    let missing: Vec<String> = receipt
        .files
        .iter()
        .take_while(|_| start.elapsed() < budget)
        .filter(|f| !f.config)
        .filter(|f| crate::bundle::safe_rel_path(&f.path).is_ok()
            && !f.path.split('/').any(crate::winpath::dos_device_name)
            && matches!(std::fs::symlink_metadata(game.join(&f.path)), Err(e) if e.kind() == std::io::ErrorKind::NotFound)
            && matches!(game_file(game, &f.path), Ok(None)))
        .map(|f| f.path.clone())
        .collect();
    if start.elapsed() >= budget { return Vec::new(); }
    let proxy_variants = crate::mixed_inventory::find_proxy_variants(game, crate::install::PROXY);
    let proxy_collision = proxy_variants.len() > 1;
    let safe_proxy = |p: &Path| {
        crate::engine_mods::refuse_symlink_path(game, p).ok()?;
        proxy_class(p)
    };
    let proxy = if proxy_variants.len() == 1 {
        safe_proxy(&proxy_variants[0])
    } else if proxy_collision {
        proxy_variants
            .iter()
            .filter_map(|p| safe_proxy(p))
            .find(|c| c.kind != crate::pe::ProxyKind::Kiln)
            .or_else(|| proxy_variants.first().and_then(|p| safe_proxy(p)))
    } else {
        None
    };
    let foreign = proxy.as_ref().is_some_and(|p| !matches!(p.kind, crate::pe::ProxyKind::Kiln | crate::pe::ProxyKind::None));
    let inv = if (foreign || proxy_collision) && start.elapsed() < budget {
        Some(crate::mixed_inventory::inspect_game(game, Some(&receipt), Some((start, budget))))
    } else {
        None
    };
    let repair_blocked = proxy_collision.then(|| {
        let names: Vec<String> = proxy_variants
            .iter()
            .filter_map(|p| p.file_name().and_then(|n| n.to_str()).map(str::to_string))
            .collect();
        format!(
            "two files match one Windows proxy slot ({}); remove or move the extra copy before repairing",
            names.join(" and ")
        )
    });
    let st = InstallState {
        installed: true,
        greeneye: crate::install::greeneye_problem(game, &receipt, false),
        greeneye_can_apply: false,
        receipt: Some(receipt),
        proxy,
        modified: missing.clone(),
        missing_files: missing,
        dinput8_recycled_by_shroudforge: false,
        repair_blocked,
        upgrade_available: None,
        missing_parts: Vec::new(),
        switch_back: None,
        core_version: None,
        half_installed: false,
    };
    let profile = st.greeneye.and_then(|_| small_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE))
        .filter(|p| p.format == 1);
    let mut out = Vec::new();
    if let Some(f) = check_kiln_files(&st, profile.as_ref(), inv.as_ref()) {
        out.push(f);
    }
    if let Some(i) = inv.as_ref().filter(|i| i.blocks_ready)
        && let Some(f) = check_mixed_components(i)
    {
        out.push(f);
    }
    out
}

/// The launcher's log line: `quick check before Play: no problems (12 ms)` or the finding ids, what was skipped and
/// whether it ran out of time.
pub fn log_line(q: &Quick) -> String {
    let found = if q.timed_out { "incomplete".to_string() } else if q.findings.is_empty() {
        "no problems".to_string()
    } else {
        q.findings.iter().map(|f| f.id.as_str()).collect::<Vec<_>>().join(", ")
    };
    let skipped = if q.skipped.is_empty() { String::new() } else { format!("; skipped: {}", q.skipped.join("; ")) };
    let late = if q.timed_out { "; out of time, the start went on" } else { "" };
    format!("quick check before Play in {}: {found} ({} ms){skipped}{late}", q.game_id, q.ms)
        .replace(['\r', '\n'], " ")
}

#[cfg(test)]
#[path = "quick_tests.rs"]
mod tests;
