// SPDX-License-Identifier: MIT
//! Update resilience: the exe cache, `tools/sigport/port.py` (port the symbol database to a new exe) and marking a
//! build verified. See docs/kiln/sigport.md.
//!
//! An update replaces the exe, and a port needs the old exe next to the new one, so kilnctl keeps a copy of the exes
//! that have a verified record (`<state>/exe-cache/<sha256>.exe`, reflinked when the filesystem can): the newest
//! three, and the build each instance runs now. The copy is never executed.
use crate::config::Instance;
use crate::{kiln, util};
use anyhow::{Context, Result, bail};
use std::path::{Path, PathBuf};
use std::process::Command;

pub fn cache_dir() -> PathBuf {
    util::state_dir().join("exe-cache")
}

/// Copies `exe` into the cache as `<sha>.exe` (once). Returns the cached path.
pub fn cache_exe(exe: &Path, sha: &str) -> Result<PathBuf> {
    let dst = cache_dir().join(format!("{sha}.exe"));
    if dst.exists() {
        return Ok(dst);
    }
    std::fs::create_dir_all(cache_dir())?;
    let tmp = cache_dir().join(format!(".{sha}.tmp{}", std::process::id()));
    util::run_status(Command::new("cp").args(["--reflink=auto", "--"]).arg(exe).arg(&tmp), "cp (exe cache)")?;
    if util::sha256(&tmp)? != sha {
        let _ = std::fs::remove_file(&tmp);
        bail!("{} changed while it was copied", exe.display());
    }
    std::fs::rename(&tmp, &dst)?;
    prune_cache();
    Ok(dst)
}

/// How many cached exes stay besides the builds instances run now: the newest ones are the next ports' baselines.
pub const KEEP_NEWEST: usize = 3;

/// The cached exes (`(cached at, sha)`) to remove: all but the `keep` newest, never a build in `in_use`.
fn to_prune(mut entries: Vec<(std::time::SystemTime, String)>, keep: usize, in_use: &[String]) -> Vec<String> {
    entries.sort_by(|a, b| b.0.cmp(&a.0));
    entries.into_iter().skip(keep).map(|(_, sha)| sha).filter(|sha| !in_use.contains(sha)).collect()
}

/// Keeps the cache from growing by one server exe per game build: the [`KEEP_NEWEST`] newest stay, and so does the
/// build each instance runs now (its exe's sha). Nothing is removed while an instance file or exe cannot be read.
pub fn prune_cache() {
    let mut in_use = Vec::new();
    for name in crate::config::list() {
        // the plain read: config::load would also make that instance's SteamCMD the one this update runs
        let Ok(inst) = kiln_manage::server::instance::load(&name) else { return };
        match util::sha256(&inst.exe()) {
            Ok(sha) => in_use.push(sha),
            Err(_) if !inst.exe().exists() => {}
            Err(_) => return,
        }
    }
    let entries: Vec<(std::time::SystemTime, String)> = std::fs::read_dir(cache_dir())
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| {
            let sha = e.file_name().to_string_lossy().strip_suffix(".exe")?.to_string();
            (sha.len() == 64 && sha.bytes().all(|b| b.is_ascii_hexdigit())).then_some(())?;
            Some((e.metadata().ok()?.modified().ok()?, sha))
        })
        .collect();
    for sha in to_prune(entries, KEEP_NEWEST, &in_use) {
        let _ = std::fs::remove_file(cache_dir().join(format!("{sha}.exe")));
    }
}

/// Build records of the instance (deployed) and of the source tree, by sha: verified?
fn record_verified(inst: &Instance, sha: &str) -> bool {
    if kiln::verified(inst, sha) == Some(true) {
        return true;
    }
    let p = inst.kiln.source.join(format!("sigdb/builds/server/{sha}.json"));
    std::fs::read_to_string(p).ok().and_then(|t| serde_json::from_str::<serde_json::Value>(&t).ok())
        .and_then(|v| v.get("verified")?.as_bool()).unwrap_or(false)
}

/// The newest cached exe with a verified record, other than `except`.
pub fn baseline_exe(inst: &Instance, except: &str) -> Option<(PathBuf, String)> {
    let mut v: Vec<(std::time::SystemTime, PathBuf, String)> = std::fs::read_dir(cache_dir())
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| {
            let name = e.file_name().to_string_lossy().into_owned();
            let sha = name.strip_suffix(".exe")?.to_string();
            if sha.len() != 64 || sha == except || !record_verified(inst, &sha) {
                return None;
            }
            Some((e.metadata().ok()?.modified().ok()?, e.path(), sha))
        })
        .collect();
    v.sort();
    v.pop().map(|(_, p, s)| (p, s))
}

/// Caches the instance's exe when its build is verified (bootstraps the next update's port).
pub fn remember_verified_exe(inst: &Instance) -> Option<PathBuf> {
    let sha = util::sha256(&inst.exe()).ok()?;
    if !record_verified(inst, &sha) {
        return None;
    }
    cache_exe(&inst.exe(), &sha).ok()
}

#[derive(Debug, Default, Clone)]
pub struct PortReport {
    pub out: PathBuf,
    pub new_sha: String,
    pub complete: bool,
    pub defs_unchanged: bool,
    /// Explicit containment plan for an incomplete port; the ordinary gate and deployed-definitions checks remain.
    pub partial_markable: bool,
    /// port.py's summary.tree_check_mismatches is an empty list: the written tree resolves as the port did. A report
    /// that lists a name, or does not say, is never markable (complete or not).
    pub tree_matches: bool,
    pub holds: Vec<serde_json::Value>,
    pub symbols: (u64, u64),
    pub constants: (u64, u64),
    pub low: Vec<String>,
    pub lost: Vec<String>,
    pub features_lost: Vec<String>,
    pub changed: usize,
    pub unverified_fixed: Vec<String>,
    /// "sig needs review: <symbol>: was [...], is [...]": described functions whose code changed, or whose descriptor
    /// the core would refuse on the new build (port.py's summary.sig_review; matching descriptors can remain on)
    pub sig_review: Vec<String>,
    /// "must-port <section> <name>: ..." lines: listed names (tools/sigport/must_port.json) the port could not take to
    /// the new exe (port.py's summary.must_port.failed); each makes the port incomplete
    pub must_port: Vec<String>,
    /// The same for warn-level names (port.py's summary.must_port.warned): said, but the port stays complete
    pub must_port_warn: Vec<String>,
}

impl PortReport {
    pub fn markable(&self) -> bool {
        self.must_port.is_empty() && self.tree_matches
            && (self.complete || (self.partial_markable && !self.holds.is_empty()))
    }
    pub fn record(&self) -> PathBuf {
        self.out.join(format!("builds/server/{}.json", self.new_sha))
    }
    pub fn tree(&self) -> PathBuf {
        self.out.join("tree")
    }
    pub fn patch(&self) -> PathBuf {
        self.out.join("symbols.patch")
    }
    pub fn print(&self) {
        println!("sigport   {}/{} symbols, {}/{} constants ported; {} strategies changed{}",
            self.symbols.0, self.symbols.1, self.constants.0, self.constants.1, self.changed,
            if self.defs_unchanged { " (the deployed definitions work as they are)" } else { " (needs symbols.patch)" });
        if !self.low.is_empty() {
            println!("          low confidence: {}", self.low.join(", "));
        }
        if !self.lost.is_empty() {
            println!("          lost: {}", self.lost.join(", "));
        }
        if !self.features_lost.is_empty() {
            println!("          features off on the new build: {}", self.features_lost.join(", "));
        }
        if !self.unverified_fixed.is_empty() {
            println!("          fixed constants nothing checks (the gate's tests do): {}", self.unverified_fixed.len());
        }
        if !self.holds.is_empty() {
            println!("          verified-with-holds candidate: {} features off (report.json lists reasons)", self.holds.len());
        }
        for l in &self.sig_review {
            println!("          {l}");
        }
        for l in &self.must_port {
            println!("          {l}");
        }
        for l in &self.must_port_warn {
            println!("          warning: {l}");
        }
        println!("          report {}", self.out.join("report.txt").display());
    }
}

fn strings(v: &serde_json::Value, path: &[&str]) -> Vec<String> {
    let mut x = v;
    for p in path {
        x = &x[*p];
    }
    x.as_array().into_iter().flatten().filter_map(|s| s.as_str().map(str::to_string)).collect()
}

pub fn parse_report(text: &str, out: PathBuf) -> Result<PortReport> {
    let v: serde_json::Value = serde_json::from_str(text).context("sigport report.json")?;
    let s = &v["summary"];
    let n = |a: &str, b: &str| s[a][b].as_u64().unwrap_or(0);
    Ok(PortReport {
        out,
        new_sha: v["new"]["sha256"].as_str().unwrap_or_default().to_string(),
        complete: s["complete"].as_bool().unwrap_or(false),
        defs_unchanged: s["defs_unchanged"].as_bool().unwrap_or(false),
        partial_markable: s["partial"]["markable"].as_bool().unwrap_or(false)
            && s["partial"]["uncovered"].as_array().is_some_and(|a| a.is_empty()),
        tree_matches: s["tree_check_mismatches"].as_array().is_some_and(|a| a.is_empty()),
        holds: s["partial"]["holds"].as_array().cloned().unwrap_or_default(),
        symbols: (n("symbols", "ported"), n("symbols", "resolved_old")),
        constants: (n("constants", "ported"), n("constants", "resolved_old")),
        low: [strings(s, &["symbols", "low_confidence"]), strings(s, &["constants", "low_confidence"])].concat(),
        lost: [strings(s, &["symbols", "lost"]), strings(s, &["constants", "lost"])].concat(),
        features_lost: strings(s, &["features", "lost"]),
        changed: s["strategies_changed"].as_array().map(|a| a.len()).unwrap_or(0),
        unverified_fixed: strings(s, &["unverified_fixed"]),
        sig_review: strings(s, &["sig_review"]),
        must_port: strings(s, &["must_port", "failed"]),
        must_port_warn: strings(s, &["must_port", "warned"]),
    })
}

/// The definitions a port starts from: the deployed ones, else the source tree's.
pub fn defs(inst: &Instance) -> PathBuf {
    let deployed = kiln::kiln_dir(inst).join("sigdb/server.json");
    if deployed.exists() { deployed } else { inst.kiln.source.join("sigdb/symbols/server.json") }
}

/// Runs tools/sigport/port.py. Exit 1 (incomplete) still gives a report.
pub fn port(inst: &Instance, old: &Path, new: &Path, defs: &Path, out: &Path) -> Result<PortReport> {
    let tool = inst.kiln.source.join("tools/sigport/port.py");
    if !tool.exists() {
        bail!("{} not found (kiln.source)", tool.display());
    }
    std::fs::create_dir_all(out)?;
    println!("python3 {} --old {} --new {} --defs {} --out {}", tool.display(), old.display(), new.display(),
        defs.display(), out.display());
    let st = Command::new("python3")
        .arg("-I")
        .arg(&tool)
        .args(["--side", "server", "--quiet", "--old"])
        .arg(old)
        .arg("--new")
        .arg(new)
        .arg("--defs")
        .arg(defs)
        .arg("--out")
        .arg(out)
        .stdout(std::process::Stdio::null())
        .status()
        .context("running python3 tools/sigport/port.py")?;
    let text = std::fs::read_to_string(out.join("report.json"))
        .with_context(|| format!("port.py wrote no report ({st})"))?;
    if !matches!(st.code(), Some(0 | 1)) {
        bail!("port.py failed ({st})");
    }
    parse_report(&text, out.to_path_buf())
}

/// Validate the record independently of the caller's green gate. A partial candidate cannot lose even one hold.
fn verified_candidate(report: &PortReport, mut rec: serde_json::Value, note: &str) -> Result<serde_json::Value> {
    if !report.markable() || !report.defs_unchanged {
        bail!("port cannot be marked: incomplete/uncontained or definitions not deployed");
    }
    if rec["sha256"].as_str() != Some(report.new_sha.as_str()) || rec["side"].as_str() != Some("server") {
        bail!("candidate record identity differs from the port report");
    }
    for hold in &report.holds {
        if hold["feature"].as_str().is_none_or(|s| s.is_empty())
            || hold["reason"].as_str().is_none_or(|s| s.trim().is_empty())
            || !rec["holds"].as_array().is_some_and(|a| a.contains(hold)) {
            bail!("candidate record is missing an explicit feature hold from the port report");
        }
    }
    rec["verified"] = serde_json::Value::Bool(true);
    rec["note"] = serde_json::Value::String(if report.holds.is_empty() { note.to_string() }
        else { format!("{note}; verified with {} explicit feature holds", report.holds.len()) });
    Ok(rec)
}

/// Writes the candidate record after the normal green gate, with every partial-port hold intact. Refuses to
/// replace a record that is already verified. Returns the path.
pub fn mark_verified(inst: &Instance, report: &PortReport, note: &str) -> Result<PathBuf> {
    let text = std::fs::read_to_string(report.record()).with_context(|| format!("{}", report.record().display()))?;
    let rec = verified_candidate(report, serde_json::from_str(&text)?, note)?;
    let dst = kiln::kiln_dir(inst).join(format!("sigdb/builds/server/{}.json", report.new_sha));
    if kiln::verified(inst, &report.new_sha) == Some(true) {
        bail!("{} is already verified; not replaced", dst.display());
    }
    std::fs::create_dir_all(dst.parent().context("builds folder")?)?;
    std::fs::write(&dst, serde_json::to_string_pretty(&rec)? + "\n")?;
    // the copy a human commits into the repository (deploy-server.sh copies sigdb/builds/server/*.json)
    std::fs::write(report.out.join(format!("verified-{}.json", report.new_sha)), serde_json::to_string_pretty(&rec)? + "\n")?;
    Ok(dst)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn partial_report_can_mark_only_with_the_same_explicit_holds() {
        let j = r#"{"new":{"sha256":"ab"},"summary":{"complete":false,"defs_unchanged":true,"tree_check_mismatches":[],
            "partial":{"markable":true,"holds":[{"feature":"a","reason":"unproven Fn"}],"uncovered":[]}}}"#;
        let r = parse_report(j, PathBuf::from("/o")).unwrap();
        assert!(r.markable());
        let rec = serde_json::json!({"sha256":"ab","side":"server","verified":false,
            "holds":[{"feature":"a","reason":"unproven Fn"}]});
        assert!(verified_candidate(&r, rec.clone(), "green gate").is_ok());
        let mut missing = rec.clone();
        missing.as_object_mut().unwrap().remove("holds");
        assert!(verified_candidate(&r, missing, "green gate").is_err());
        let mut wrong_sha = rec;
        wrong_sha["sha256"] = serde_json::json!("other");
        assert!(verified_candidate(&r, wrong_sha, "green gate").is_err());
        let blocked = j.replace("\"uncovered\":[]", "\"uncovered\":[\"symbols:Orphan\"]");
        assert!(!parse_report(&blocked, PathBuf::new()).unwrap().markable());
        let must = j.replace("\"complete\":false", "\"must_port\":{\"failed\":[\"Fn\"]},\"complete\":false");
        assert!(!parse_report(&must, PathBuf::new()).unwrap().markable());
    }

    /// Each blocker refuses the mark on its own, whatever the partial plan says: a written-tree mismatch (or a report
    /// that does not say there is none), definitions the instance does not run as they are, a plan that is not
    /// markable or holds nothing, and a hold without a feature or a reason.
    #[test]
    fn every_blocker_refuses_a_partial_mark() {
        let j = r#"{"new":{"sha256":"ab"},"summary":{"complete":false,"defs_unchanged":true,"tree_check_mismatches":[],
            "partial":{"markable":true,"holds":[{"feature":"a","reason":"unproven Fn"}],"uncovered":[]}}}"#;
        let rec = serde_json::json!({"sha256":"ab","side":"server","verified":false,
            "holds":[{"feature":"a","reason":"unproven Fn"}]});
        assert!(parse_report(j, PathBuf::new()).unwrap().markable());
        let blocked = |text: String| {
            let r = parse_report(&text, PathBuf::new()).unwrap();
            assert!(!r.markable(), "{text}");
            assert!(verified_candidate(&r, rec.clone(), "green gate").is_err(), "{text}");
        };
        blocked(j.replace("\"tree_check_mismatches\":[]", "\"tree_check_mismatches\":[\"Fn\"]"));
        blocked(j.replace("\"tree_check_mismatches\":[],", ""));
        blocked(j.replace("\"markable\":true", "\"markable\":false"));
        blocked(j.replace("{\"feature\":\"a\",\"reason\":\"unproven Fn\"}", ""));
        blocked(j.replace("\"uncovered\":[]", "\"uncovered\":null"));
        // a complete report is refused on a written-tree mismatch too
        blocked(j.replace("\"complete\":false", "\"complete\":true")
            .replace("\"tree_check_mismatches\":[]", "\"tree_check_mismatches\":[\"Fn\"]"));
        let undeployed = parse_report(&j.replace("\"defs_unchanged\":true", "\"defs_unchanged\":false"), PathBuf::new()).unwrap();
        assert!(undeployed.markable() && verified_candidate(&undeployed, rec.clone(), "green gate").is_err());
        for hold in [r#"{"feature":"a","reason":" "}"#, r#"{"capability":"a","reason":"why"}"#] {
            let r = parse_report(&j.replace("{\"feature\":\"a\",\"reason\":\"unproven Fn\"}", hold), PathBuf::new()).unwrap();
            let mut with = rec.clone();
            with["holds"] = serde_json::json!([serde_json::from_str::<serde_json::Value>(hold).unwrap()]);
            assert!(verified_candidate(&r, with, "green gate").is_err(), "{hold}");
        }
    }

    #[test]
    fn report_summary() {
        let j = r#"{"new": {"sha256": "ab"}, "summary": {"complete": false, "defs_unchanged": false,
            "symbols": {"resolved_old": 120, "ported": 119, "low_confidence": ["x"], "lost": []},
            "constants": {"resolved_old": 300, "ported": 298, "low_confidence": [], "lost": ["c1", "c2"]},
            "features": {"lost": ["time.weather"]}, "strategies_changed": ["a", "b"], "unverified_fixed": ["f"]}}"#;
        let r = parse_report(j, PathBuf::from("/o")).unwrap();
        assert_eq!((r.symbols, r.constants), ((119, 120), (298, 300)));
        assert_eq!(r.low, ["x"]);
        assert_eq!(r.lost, ["c1", "c2"]);
        assert_eq!(r.changed, 2);
        assert!(!r.complete && !r.defs_unchanged);
        assert_eq!(r.record(), PathBuf::from("/o/builds/server/ab.json"));
        assert!(parse_report("{", PathBuf::new()).is_err());
        assert!(r.sig_review.is_empty()); // a report of a port.py without descriptors
        assert!(r.must_port.is_empty()); // nor must-port names
    }

    /// A port incomplete only because of a must-port name says which, in its print and in NEXT.txt's reason.
    #[test]
    fn must_port_failures_are_named() {
        let j = r#"{"new": {"sha256": "ab"}, "summary": {"complete": false, "defs_unchanged": true,
            "symbols": {"resolved_old": 3, "ported": 3, "low_confidence": [], "lost": []},
            "must_port": {"checked": ["build/RetSaveRegionsWorldSave"], "not_declared": [],
                          "failed": ["must-port symbol build/RetSaveRegionsWorldSave: does not resolve on the new exe (no match). kiln.build: ..."]}}}"#;
        let r = parse_report(j, PathBuf::from("/o")).unwrap();
        assert!(!r.complete);
        assert_eq!(r.must_port.len(), 1);
        assert!(r.must_port[0].starts_with("must-port symbol build/RetSaveRegionsWorldSave: does not resolve"));
        let reason = crate::ops::incomplete_reason(&r);
        assert!(reason.contains("must-port symbol build/RetSaveRegionsWorldSave"), "{reason}");
        assert!(reason.contains("low confidence []") && reason.contains("lost []"), "{reason}");
        assert!(r.must_port_warn.is_empty());
        assert!(crate::ops::must_port_warnings(&r).is_empty());
    }

    /// A warn-level must-port name the port could not take: the port stays complete (it can be marked), and NEXT.txt
    /// still says so.
    #[test]
    fn must_port_warnings_leave_the_port_complete() {
        let j = r#"{"new": {"sha256": "ab"}, "summary": {"complete": true, "defs_unchanged": true,
            "must_port": {"checked": ["build/RetSaveRegionsBaseZones"], "not_declared": [], "failed": [],
                          "warned": ["must-port symbol build/RetSaveRegionsBaseZones (warning only): does not resolve on the new exe (no match). kiln.build: ..."]}}}"#;
        let r = parse_report(j, PathBuf::from("/o")).unwrap();
        assert!(r.complete && r.must_port.is_empty());
        assert_eq!(r.must_port_warn.len(), 1);
        let lines = crate::ops::must_port_warnings(&r);
        assert_eq!(lines.len(), 1);
        assert!(lines[0].starts_with("warning: must-port symbol build/RetSaveRegionsBaseZones (warning only)"), "{lines:?}");
        assert!(lines[0].contains("the build can still be marked verified"), "{lines:?}");
    }

    #[test]
    fn a_review_line_does_not_claim_a_matching_descriptor_is_disabled() {
        let j = r#"{"new": {"sha256": "ab"}, "summary": {"sig_review": ["sig needs review: m/F: return changed"]}}"#;
        let r = parse_report(j, PathBuf::from("/o")).unwrap();
        let lines = crate::ops::next_for_sigs(&r);
        assert!(!lines[0].contains("stay off on this build until"));
        assert!(lines[0].contains("only refused descriptors are disabled automatically"));
    }

    #[test]
    fn sig_review_lines() {
        let j = r#"{"new": {"sha256": "ab"}, "summary": {"complete": true, "defs_unchanged": true,
            "sig_review": ["sig needs review: time/SetTimeScale: was [rcx, xmm1, r8], is [rcx, xmm1, r8, stack+0x28] (mismatch: x)"]}}"#;
        let r = parse_report(j, PathBuf::from("/o")).unwrap();
        assert_eq!(r.sig_review.len(), 1);
        assert!(r.sig_review[0].starts_with("sig needs review: time/SetTimeScale: was [rcx, xmm1, r8], is "));
        assert_eq!(crate::ops::next_for_sigs(&r), vec![
            "sig needs review: time/SetTimeScale: was [rcx, xmm1, r8], is [rcx, xmm1, r8, stack+0x28] (mismatch: x); \
             review the descriptor before using typed hooks or calls; only refused descriptors are disabled automatically (docs/kiln/sigport.md)".to_string()]);
    }

    /// The cache keeps the newest three exes (port baselines) and every build an instance runs now; older ones go.
    #[test]
    fn the_exe_cache_keeps_the_newest_three_and_what_runs() {
        let t = |s: u64| std::time::UNIX_EPOCH + std::time::Duration::from_secs(s);
        let sha = |c: char| c.to_string().repeat(64);
        let entries = vec![(t(10), sha('a')), (t(50), sha('e')), (t(20), sha('b')), (t(40), sha('d')), (t(30), sha('c'))];
        let mut gone = to_prune(entries.clone(), 3, &[]);
        gone.sort();
        assert_eq!(gone, vec![sha('a'), sha('b')]);
        // an instance still runs build a: it stays
        assert_eq!(to_prune(entries.clone(), 3, &[sha('a')]), vec![sha('b')]);
        // three or fewer: nothing goes
        assert!(to_prune(entries[..3].to_vec(), 3, &[]).is_empty());
    }
}
