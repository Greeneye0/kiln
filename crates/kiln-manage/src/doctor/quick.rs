//! Kiln Doctor's quick check before Play (owner 2026-12-12: "quick checks every start, nothing heavy";
//! docs/kiln/launcher/doctor.md "Before each Play"). The launcher runs it right before each start and, when it finds
//! something, shows it with **Fix** (the Doctor page's own confirmed repair) and **Play anyway**. It never blocks a start:
//! a check that fails, panics or runs out of time is skipped, and the start goes on. What was found before the time ran
//! out is shown; what was not looked at (no time, a link, a locked or oversized file) is named in [`Quick::skipped`].
//!
//! Only cheap checks run here:
//! - the game's data files against Steam's record by size. For possible mixed builds [`super::game_data`]
//!   also checks the backup header (at most 16 MiB), and on a mismatch the EML loader the last start named. Only a
//!   mismatch with Steam's file list now counts: a missing list, a Steam record that is missing, other or busy, and an
//!   earlier start's failure show nothing here;
//! - `kiln/chain.ini` lines to DLLs that are gone ([`super::check_chain_missing`]);
//! - Kiln's own files are there and `dinput8.dll` is Kiln's ([`kiln_files_present`]: file presence and the proxy's
//!   class, no hashing; the page's check also hashes them);
//! - last, because it reads the most: another loader's own loader next to the game on Windows
//!   ([`outside_loaders`]; under Wine/Proton that depends on the last start, which only the Doctor page reports). What a
//!   DLL is comes from [`super::loader_read`]: EML's own is 20 MB.
//!
//! No network, no hashing of big data files, nothing written. The measured time is in [`Quick::ms`] and the launcher's
//! log line ([`log_line`]).

use super::loader_read::{self, Unread};
use super::*;
use std::time::{Duration, Instant};

/// The most the quick check takes: past it the checks left are skipped and it says so ([`Quick::timed_out`]). The
/// launcher waits for it a little longer at most, then starts anyway. A check takes some tens of milliseconds; the rest
/// is room for the first read of a loader DLL of 20 MB or more from a slow disk (it was 100 ms before 0.2.0-dev.33.28,
/// less than such a read).
pub const BUDGET: Duration = Duration::from_millis(500);

/// The budget of the tests whose point is what the check finds, not how fast it is. On a loaded runner (win1 capped at
/// x4.65) the work that takes 10-30 ms on an idle machine took 100-177 ms, the budget of then (100 ms) ran out and a
/// different test failed each run (bugs-3324-tests review). The out-of-time path has its own tests (a zero budget, a
/// slow disk); the tests that prove the check stays cheap assert [`TEST_CHEAP_MS`] on its measured time.
#[cfg(test)]
pub(crate) const TEST_BUDGET: Duration = Duration::from_secs(30);

/// The most a quick check of a test game at real sizes may take: generous on a loaded runner and still far under what
/// reading or hashing a game data file of 48 GiB, or the page's full inventory, would take.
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
    /// Checks and files that were not looked at or failed, and why (English). The start goes on all the same.
    #[serde(default)]
    pub skipped: Vec<String>,
    /// It ran out of time ([`BUDGET`]): something was not looked at. What [`Quick::findings`] holds is certain.
    #[serde(default)]
    pub timed_out: bool,
}

/// What one step saw. No finding counts a part of its list (chain lines, the receipt's files), and a mixed-component
/// inventory that the time cut short is not used.
#[derive(Default)]
struct Seen {
    findings: Vec<DoctorFinding>,
    /// What it did not look at, and why: lines of [`Quick::skipped`] under the step's name.
    missed: Vec<String>,
    /// Something in `missed` is for lack of time.
    late: bool,
}

impl Seen {
    fn unread(&mut self, what: &str, why: Unread) {
        self.late |= why == Unread::OutOfTime;
        self.missed.push(format!("{what}: {}", why.why()));
    }

    fn out_of_time(&mut self) {
        self.late = true;
        self.missed.push(OUT_OF_TIME.into());
    }

    fn cut_short() -> Seen {
        let mut seen = Seen::default();
        seen.out_of_time();
        seen
    }
}

type Step<'a> = (&'static str, Box<dyn FnOnce() -> std::result::Result<Seen, String> + 'a>);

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
    // the steps that may read a loader's whole file come after those that do not
    let steps: Vec<Step<'_>> = vec![
        ("chain.ini", Box::new(|| Ok(local_chain_missing(game, t0, budget)))),
        ("Kiln's files", Box::new(|| Ok(kiln_files_present(game, t0, budget)))),
        ("game data", Box::new(move || match steam {
            Ok(false) => match game_data(input, false, None, t0.checked_add(budget)) {
                Ok((f, _)) => Ok(Seen { findings: f.into_iter().collect(), ..Seen::default() }),
                Err(why) if why == OUT_OF_TIME => Ok(Seen::cut_short()),
                Err(why) => Err(why),
            },
            Ok(true) => Err("Steam is updating or checking the game's files: the data files were not compared.".into()),
            Err(why) => Err(why),
        })),
        // last: it reads the most files. Under Wine/Proton whether another loader loads is known only from the last start:
        // the Doctor page says that, not the check before Play
        ("loaders", Box::new(move || Ok(if windows { outside_loaders(game, t0, budget) } else { Seen::default() }))),
    ];
    for (name, step) in steps {
        if t0.elapsed() >= budget {
            out.timed_out = true;
            out.skipped.push(format!("{name}: {OUT_OF_TIME}"));
            continue;
        }
        match std::panic::catch_unwind(std::panic::AssertUnwindSafe(step)) {
            Ok(Ok(seen)) => {
                out.findings.extend(seen.findings);
                out.timed_out |= seen.late;
                out.skipped.extend(seen.missed.into_iter().map(|m| format!("{name}: {m}")));
            }
            Ok(Err(why)) => out.skipped.push(format!("{name}: {why}")),
            Err(_) => out.skipped.push(format!("{name}: the check failed")),
        }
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
/// what the player is told: any change there is another fingerprint, except the Embervale Toolkit's note
/// ([`super::toolkit::note_game_data`]). It is left out when the check's time runs out, so on a slow disk the same
/// finding comes with it at one start and without it at the next, and the player would be asked again. One-way: the
/// token cannot be read back from it.
pub fn fingerprint(f: &DoctorFinding) -> String {
    let token = f.fix.as_ref().map(|x| x.token.clone()).unwrap_or_default();
    let level = serde_json::to_string(&f.level).expect("a level serializes");
    let args: BTreeMap<_, _> = f.args.iter().filter(|(k, _)| !super::toolkit::NOTE_ARGS.contains(&k.as_str())).collect();
    let args = serde_json::to_string(&args).expect("strings serialize");
    token_of(&[f.id.clone(), level, token, args])
}

/// Read bounded local inputs only. In particular, never invoke the full loader inventory,
/// which also visits library sources, mod folders, external paths and the previous launch.
pub(super) fn small_json<T: serde::de::DeserializeOwned>(game: &Path, name: &str) -> Option<T> {
    local_json(game, name).ok()?
}

/// [`small_json`], telling a file that is not there (None) from one that cannot be read, and why.
fn local_json<T: serde::de::DeserializeOwned>(game: &Path, name: &str) -> std::result::Result<Option<T>, String> {
    let file = game.join(name);
    crate::engine_mods::refuse_symlink_path(game, &file).map_err(|e| e.message)?;
    let Some(bytes) = read_bounded(&file, 2 << 20).map_err(|e| e.message)? else { return Ok(None) };
    serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).map(Some).map_err(|e| e.to_string())
}

fn outside_loaders(game: &Path, start: Instant, budget: Duration) -> Seen {
    let mut seen = Seen::default();
    let profile = match local_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE) {
        Ok(Some(p)) if p.format == 1 => p,
        Ok(None) => return seen,
        Ok(Some(_)) => {
            seen.missed.push(format!("{}: a format this launcher does not know", crate::paths::game::PROFILE));
            return seen;
        }
        Err(why) => {
            seen.missed.push(format!("{}: {why}", crate::paths::game::PROFILE));
            return seen;
        }
    };
    let view = crate::own_loaders::ProfileView::of_file(&profile);
    // no loader can count ([`loader_counts`]) without a mod of an engine Kiln hosts or ShroudForge drop-ins: then
    // nothing is read
    if !view.dropins_shroudforge
        && !ModKind::ALL.into_iter().any(|k| k.engine().is_some_and(hosted_engine) && view.enabled(k).next().is_some())
    {
        return seen;
    }
    // a file, and for a chain.ini line its text; a line to a DLL next to the game that is looked at anyway adds nothing
    let mut names: Vec<(String, Option<String>)> = crate::engines::PROXY_NAMES.into_iter().filter(|n| movable(n))
        .map(|n| (n.to_string(), None)).collect();
    let beside_the_game = names.len();
    match chain_bytes(game) {
        Ok(Some(bytes)) => for e in crate::chain::parse(&bytes).chain {
            let file = chain_file(&e.path);
            if e.relative && e.status == crate::chain::EntryStatus::Ok
                && !names[..beside_the_game].iter().any(|(n, _)| n.eq_ignore_ascii_case(&file))
            {
                names.push((file, Some(e.path)));
            }
        },
        Ok(None) => {}
        Err(e) => seen.missed.push(format!("{}: {}", crate::paths::game::CHAIN, e.message)),
    }
    let out_of_time = || start.elapsed() >= budget;
    // what is known already comes first: a slow file cannot hide it
    let mut loaders = Vec::new();
    let mut unread = Vec::new();
    for (at, (name, chained)) in names.into_iter().enumerate() {
        // every name is a look into the folder, which a dead network drive may answer only after many seconds
        if out_of_time() {
            seen.out_of_time();
            break;
        }
        match game_file(game, &name) {
            Ok(Some(path)) => match loader_read::known(&path) {
                Some(class) => loaders.push((at, name, chained, class)),
                None => unread.push((at, name, chained, path)),
            },
            Ok(None) => {}
            Err(e) => seen.missed.push(format!("{name}: {}", e.message)),
        }
    }
    for (at, name, chained, path) in unread {
        // past the time not even its size is asked for
        let class = if out_of_time() { Err(Unread::OutOfTime) } else { loader_read::loader_class(&path, start.checked_add(budget)) };
        match class {
            Ok(Some(class)) => loaders.push((at, name, chained, class)),
            Ok(None) => {}
            Err(why) => seen.unread(&name, why),
        }
    }
    loaders.sort_by_key(|(at, ..)| *at);
    let mut sf_dropins = std::cell::OnceCell::new();
    let mut plans: Vec<LoaderPlan> = Vec::new();
    for (_, name, chained, class) in loaders {
        if class.modified.is_some() {
            continue;
        }
        let Some(engine) = crate::engines::Engine::of_proxy(class.kind).filter(|e| hosted_engine(*e)) else { continue };
        // the page's gate ([`super::loader_counts`]), over the kinds that engine's loader runs (ShroudForge's runs EML too)
        let kinds: Vec<ModKind> = ModKind::ALL.into_iter()
            .filter(|k| k.engine() == Some(engine) || (engine == crate::engines::Engine::ShroudForge && *k == ModKind::Eml))
            .collect();
        // with drop-ins only, the gate looks at every loader file once more, in the time that is left
        let by_dropins = engine == crate::engines::Engine::ShroudForge && view.dropins_shroudforge
            && !kinds.iter().any(|k| view.enabled(*k).next().is_some());
        if by_dropins && sf_dropins.get().is_none() && out_of_time() {
            seen.unread(&name, Unread::OutOfTime);
            continue;
        }
        let (counts, unread) = loader_read::within(start.checked_add(budget), || loader_counts(game, &profile, &view, engine, &kinds, &sf_dropins));
        if unread == Some(Unread::OutOfTime) {
            // the gate's answer lacks a file: it is not kept
            sf_dropins.take();
            seen.unread(&name, Unread::OutOfTime);
            continue;
        }
        if !counts {
            continue;
        }
        // Group all loader files for the same engine (e.g. pre-1.8.5 ShroudForge `dbghelp.dll` + `winmm.dll`),
        // matching Doctor's full scan. Still a hint only: no inventory of affected mods or restorable plan before Play.
        let plan = match plans.iter_mut().position(|p| p.engine == engine) {
            Some(i) => &mut plans[i],
            None => {
                plans.push(LoaderPlan { engine, kinds: Vec::new(), files: Vec::new(), chain: Vec::new(),
                    targets: BTreeMap::new(), chain_hash: String::new(), only_there: Vec::new() });
                plans.last_mut().unwrap()
            }
        };
        if let Some(entry) = chained {
            if !plan.chain.iter().any(|c| c.eq_ignore_ascii_case(&entry)) {
                plan.targets.insert(entry.clone(), String::new());
                plan.chain.push(entry);
            }
        } else if !plan.files.iter().any(|f| f.0.eq_ignore_ascii_case(&name)) {
            plan.files.push((name, class.size.unwrap_or(0), String::new()));
        }
    }
    for plan in &plans {
        let mut finding = loader_finding(plan);
        if let Some(fix) = &mut finding.fix {
            fix.changes.clear();
            fix.lines.clear();
        }
        seen.findings.push(finding);
    }
    seen
}

/// Do not follow absolute paths from the chain file before Play, even mapped drives.
fn local_chain_missing(game: &Path, start: Instant, budget: Duration) -> Seen {
    let mut seen = Seen::default();
    let bytes = match chain_bytes(game) {
        Ok(Some(bytes)) => bytes,
        Ok(None) => return seen,
        Err(e) => {
            seen.missed.push(e.message);
            return seen;
        }
    };
    let ini = crate::chain::parse(&bytes);
    let mut missing_files = Vec::<String>::new();
    for entry in ini.chain.iter().chain(&ini.late) {
        if entry.status == crate::chain::EntryStatus::Refused {
            seen.missed.push("more lines than Kiln reads, so missing DLLs were not looked for".into());
            return seen;
        }
        // the finding counts every missing line: part of the file gives none
        if start.elapsed() >= budget {
            seen.out_of_time();
            return seen;
        }
        if entry.relative && missing(game, &entry.path) && !missing_files.iter().any(|m| m.eq_ignore_ascii_case(&entry.path)) {
            missing_files.push(entry.path.clone());
        }
    }
    let absolute = ini.chain.iter().chain(&ini.late).filter(|e| !e.relative).count();
    if absolute > 0 {
        seen.missed.push(format!("{absolute} full path(s): only looked at on the Doctor page"));
    }
    seen.findings.extend(chain_missing_finding(&bytes, missing_files));
    seen
}

/// Kiln's files by presence only: each file of the install receipt is there (config files aside) and `dinput8.dll` is
/// Kiln's. The same finding as the page's [`super::check_kiln_files`], built without hashing any file. When the proxy
/// slot is replaced or case-colliding, also runs a bounded mixed-component inventory check.
fn kiln_files_present(game: &Path, start: Instant, budget: Duration) -> Seen {
    let mut seen = Seen::default();
    let receipt = match local_json::<crate::install::InstallReceipt>(game, crate::paths::game::RECEIPT) {
        Ok(Some(receipt)) => receipt,
        Ok(None) => return seen,
        Err(why) => {
            seen.missed.push(format!("{}: {why}", crate::paths::game::RECEIPT));
            return seen;
        }
    };
    if receipt.format != 1 || receipt.files.len() > 4096 {
        seen.missed.push(format!("{}: a format or size this check does not read", crate::paths::game::RECEIPT));
        return seen;
    }
    let mut all_looked_at = true;
    let missing: Vec<String> = receipt
        .files
        .iter()
        .take_while(|_| {
            all_looked_at = start.elapsed() < budget;
            all_looked_at
        })
        .filter(|f| !f.config)
        .filter(|f| crate::bundle::safe_rel_path(&f.path).is_ok()
            && !f.path.split('/').any(crate::winpath::dos_device_name)
            && matches!(std::fs::symlink_metadata(game.join(&f.path)), Err(e) if e.kind() == std::io::ErrorKind::NotFound)
            && matches!(game_file(game, &f.path), Ok(None)))
        .map(|f| f.path.clone())
        .collect();
    // the finding counts the missing files: part of the list gives none
    if !all_looked_at {
        seen.out_of_time();
        return seen;
    }
    let proxy_variants = crate::mixed_inventory::find_proxy_variants(game, crate::install::PROXY);
    let proxy_collision = proxy_variants.len() > 1;
    let deadline = start.checked_add(budget);
    let mut classes = Vec::new();
    for p in &proxy_variants {
        let name = p.file_name().unwrap_or_default().to_string_lossy().into_owned();
        if let Err(e) = crate::engine_mods::refuse_symlink_path(game, p) {
            seen.missed.push(format!("{name}: {}", e.message));
            continue;
        }
        match loader_read::loader_class(p, deadline) {
            Ok(class) => classes.extend(class),
            Err(why) => seen.unread(&name, why),
        }
    }
    // of two files in one Windows slot, the one that is not Kiln's
    let proxy = classes.iter().find(|c| c.kind != crate::pe::ProxyKind::Kiln).or(classes.first()).cloned();
    let foreign = proxy.as_ref().is_some_and(|p| !matches!(p.kind, crate::pe::ProxyKind::Kiln | crate::pe::ProxyKind::None));
    let mut inv = None;
    if foreign || proxy_collision {
        if start.elapsed() < budget {
            inv = Some(crate::mixed_inventory::inspect_game(game, Some(&receipt), Some((start, budget))));
        }
        // the inventory stops at the budget: what it holds then may be a part, which says nothing
        if start.elapsed() >= budget {
            inv = None;
            seen.late = true;
            seen.missed.push("mixed components: not checked (out of time)".into());
        }
    }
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
    let dinput8_recycled_by_shroudforge =
        start.elapsed() < budget && crate::install::dinput8_recycled_by_shroudforge(game, Some(&receipt), &missing);
    let st = InstallState {
        installed: true,
        greeneye: crate::install::greeneye_problem(game, &receipt, false),
        greeneye_can_apply: false,
        receipt: Some(receipt),
        proxy,
        modified: missing.clone(),
        missing_files: missing,
        dinput8_recycled_by_shroudforge,
        repair_blocked,
        upgrade_available: None,
        missing_parts: Vec::new(),
        switch_back: None,
        core_version: None,
        half_installed: false,
    };
    let profile = st.greeneye.and_then(|_| small_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE))
        .filter(|p| p.format == 1);
    if let Some(f) = check_kiln_files(game, &st, profile.as_ref(), inv.as_ref()) {
        seen.findings.push(f);
    }
    if let Some(i) = inv.as_ref().filter(|i| i.blocks_ready)
        && let Some(f) = check_mixed_components(i)
    {
        seen.findings.push(f);
    }
    seen
}

/// The launcher's log line: `quick check before Play: no problems (12 ms)` or the finding ids, what was skipped and
/// whether it ran out of time. "no problems" only when everything was looked at.
pub fn log_line(q: &Quick) -> String {
    let found = if !q.findings.is_empty() {
        q.findings.iter().map(|f| f.id.as_str()).collect::<Vec<_>>().join(", ")
    } else if q.timed_out {
        "incomplete".to_string()
    } else if !q.skipped.is_empty() {
        "nothing found".to_string()
    } else {
        "no problems".to_string()
    };
    let skipped = if q.skipped.is_empty() { String::new() } else { format!("; skipped: {}", q.skipped.join("; ")) };
    let late = match (q.timed_out, q.findings.is_empty()) {
        (false, _) => "",
        (true, true) => "; out of time, the start went on",
        (true, false) => "; out of time, not everything was checked",
    };
    format!("quick check before Play in {}: {found} ({} ms){skipped}{late}", q.game_id, q.ms)
        .replace(['\r', '\n'], " ")
}

#[cfg(test)]
#[path = "quick_tests.rs"]
mod tests;
