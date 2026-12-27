// SPDX-License-Identifier: MIT
//! The lab gate: boot a copy of an instance with policy `any` and Kiln's self tests (mods/tests/*), and compare the
//! results with a baseline run on a verified build. Used by `kilnctl port` / `kilnctl update` before a build is
//! marked verified, and by `kilnctl gate` (docs/kiln/sigport.md).
//!
//! The copy is the sibling instance `<name>-gate`: `<dir>.gate` (game files reflinked from the instance, the
//! instance's deployed `kiln/` folder and savegame copied, so it runs exactly the Kiln the instance would run) and
//! `<dir>.gate.pfx` (reflinked from the instance's prefix once). Its query port is the instance's + 1 unless given.
//! The instance itself is only read.
use crate::config::{self, InitSpec, Instance, Policy};
use crate::{capsweep, kiln, ops, procs, server, util};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, SystemTime};

/// Self tests that run unattended on a dedicated server without a player (one boot).
pub const DEFAULT_TESTS: &[&str] = &[
    "world-test", "players-test", "chat-test", "items-test", "settings-test", "gameplay-test", "hooks-test",
    "combat-test", "spawn-test", "content-test", "registry-proof-test",
];

#[derive(Debug, Clone)]
pub struct GateOpts {
    pub tests: Vec<String>,
    pub port: Option<u16>,
    pub boot_timeout: Duration,
    pub test_timeout: Duration,
    /// Replaces the copy's exe (dry runs against an exe the instance does not have yet).
    pub exe: Option<PathBuf>,
    /// Candidate definitions (a sigport output tree: server.json + server.d/).
    pub sigdb_tree: Option<PathBuf>,
    /// Candidate build record copied into the copy's kiln/sigdb/builds/server/.
    pub record: Option<PathBuf>,
    /// Keep the instance's own mods and native plugins in the copy. Off by default: a mod such as Kiln.Admin may
    /// talk to something outside the server folder (the dashboard's bridge folder), which the copy must not touch.
    pub instance_mods: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct TestResult {
    pub summary: bool,
    pub pass: u64,
    pub fail: u64,
    /// FAIL lines, digits replaced by '#' (entity ids and counts vary between runs).
    pub fails: Vec<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct GateResult {
    pub instance: String,
    pub sha256: String,
    pub date: String,
    pub kiln_active: bool,
    pub sigdb: String,
    pub tests: BTreeMap<String, TestResult>,
    pub green: bool,
    pub reasons: Vec<String>,
    pub baseline: Option<String>,
    /// The copy's kiln/state/capabilities.json, kept next to this result (a file name in the results folder); the
    /// baseline's copy is `baseline.capabilities.json`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub capabilities_file: Option<String>,
    /// The capability sweep against the baseline's table (capsweep.rs).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub capabilities: Option<capsweep::Sweep>,
    /// kiln.log lines of Kiln and its services saying OFF (from the source tag on, as printed), for the next gate's comparison.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub off_lines: Vec<String>,
}

pub fn gate_name(inst: &Instance) -> String {
    format!("{}-gate", inst.name)
}

fn results_dir(inst: &Instance) -> PathBuf {
    util::state_dir().join("gate").join(&inst.name)
}

pub fn baseline_path(inst: &Instance) -> PathBuf {
    results_dir(inst).join("baseline.json")
}

pub fn load_baseline(inst: &Instance) -> Option<GateResult> {
    serde_json::from_str(&std::fs::read_to_string(baseline_path(inst)).ok()?).ok()
}

/// The baseline's capability table, kept beside baseline.json.
pub fn baseline_caps_path(inst: &Instance) -> PathBuf {
    results_dir(inst).join("baseline.capabilities.json")
}

/// Records `r` as the instance's baseline: baseline.json and the run's capability table as baseline.capabilities.json (a
/// run without one removes an older table, so a later gate never compares with another build's).
pub fn record_baseline(inst: &Instance, r: &GateResult) -> Result<()> {
    std::fs::create_dir_all(results_dir(inst))?;
    let caps = baseline_caps_path(inst);
    match &r.capabilities_file {
        Some(f) => {
            std::fs::copy(results_dir(inst).join(f), &caps).with_context(|| format!("keeping {f} as the baseline's capabilities"))?;
        }
        None => {
            let _ = std::fs::remove_file(&caps);
        }
    }
    std::fs::write(baseline_path(inst), serde_json::to_string_pretty(r)? + "\n")?;
    Ok(())
}

/// Why run `r` cannot become the baseline, or None: Kiln inactive, a test without summary, or a copy that did not stop
/// cleanly (its capability table and kiln.log OFF lines may end before the world stopped, and every later gate would
/// compare with them).
pub fn baseline_refusal(r: &GateResult) -> Option<String> {
    if !r.kiln_active || r.tests.values().any(|t| !t.summary) {
        return Some("Kiln inactive or a test without summary".into());
    }
    r.reasons.iter().find(|w| w.starts_with(UNCLEAN_STOP))
        .map(|w| format!("{w} (its capability table may end before the world stopped); run it again"))
}

/// The baseline's capability table at `path` for the sweep, only when it belongs to the baseline `base` (baseline.json):
/// None when there is no baseline or it kept no table (recorded before kilnctl kept them, or by a kilnctl that does not,
/// which leaves an older table behind), Err when baseline.json names one that is gone, unreadable or another exe's.
pub fn baseline_table(path: &Path, base: Option<&GateResult>) -> Option<Result<capsweep::Snapshot, String>> {
    let b = base?;
    b.capabilities_file.as_ref()?;
    let snap = std::fs::read_to_string(path).map_err(|e| format!("{}: {e}", path.display())).and_then(|t| capsweep::parse(&t));
    Some(snap.and_then(|s| {
        if s.sha256.is_empty() || s.sha256 == b.sha256 {
            Ok(s)
        } else {
            Err(format!("it was written on another exe ({}) than the baseline's ({})", capsweep::short(&s.sha256), capsweep::short(&b.sha256)))
        }
    }))
}

/// The capability sweep of a finished run: the copy's table (`new`, None when the copy wrote none) against the baseline's
/// (`base`: None when no baseline table was kept, Err when it is unreadable or not the baseline's), explained by the new
/// build's record.
pub fn capability_sweep(sha: &str, base: Option<Result<capsweep::Snapshot, String>>, new: Option<Result<capsweep::Snapshot, String>>,
    record: &serde_json::Value, base_off: &[String], new_off: &[String]) -> (capsweep::Sweep, Option<String>) {
    let base = match base {
        None => return (capsweep::Sweep::not_compared("no baseline capabilities (no baseline, or one recorded before kilnctl kept \
            them): record one on a verified build with kilnctl gate <name> --baseline".into()), None),
        Some(Err(e)) => return (capsweep::Sweep::not_compared(format!("the baseline's capabilities are unusable ({e}): record the \
            baseline again on a verified build")), None),
        Some(Ok(b)) => b,
    };
    let new = match new {
        None => {
            let why = format!("capabilities: the gate copy wrote no {}, so nothing shows which features are on", capsweep::CAPS_REL);
            return (capsweep::Sweep::not_compared(why.clone()), Some(why));
        }
        Some(Err(e)) => {
            let why = format!("capabilities: the gate copy's {} is unreadable ({e})", capsweep::CAPS_REL);
            return (capsweep::Sweep::not_compared(why.clone()), Some(why));
        }
        Some(Ok(n)) => n,
    };
    if !new.sha256.is_empty() && new.sha256 != sha {
        let why = format!("capabilities: the gate copy's {} was written on another exe ({})", capsweep::CAPS_REL, capsweep::short(&new.sha256));
        return (capsweep::Sweep::not_compared(why.clone()), Some(why));
    }
    // a record the core would not apply on this exe (another exe's, the client's) explains nothing
    let bad = capsweep::record_problem(record, sha);
    let record = if bad.is_some() { &serde_json::Value::Null } else { record };
    let mut s = capsweep::sweep(&base, &new, record);
    s.add_log_off(base_off, new_off, record);
    if let Some(b) = bad {
        s.note = format!("{b}: it explains nothing on this exe");
    }
    let why = s.reason();
    (s, why)
}

// ---- log parsing ---------------------------------------------------------------------------------------------------

/// `(pass, fail)` of a summary line: "N PASS, M FAIL", "N passed, M failed", "PASS N FAIL M".
fn summary_counts(text: &str) -> Option<(u64, u64)> {
    let w: Vec<&str> = text.split(|c: char| c.is_whitespace() || c == ',' || c == ';' || c == ':' || c == '(' || c == ')')
        .filter(|s| !s.is_empty())
        .collect();
    let num = |s: &str| s.parse::<u64>().ok();
    let is_pass = |s: &str| s == "PASS" || s == "passed";
    let is_fail = |s: &str| s == "FAIL" || s == "failed";
    for i in 0..w.len().saturating_sub(3) {
        if let (Some(p), true, Some(f), true) = (num(w[i]), is_pass(w[i + 1]), num(w[i + 2]), is_fail(w[i + 3])) {
            return Some((p, f));
        }
        if let (true, Some(p), true, Some(f)) = (w[i] == "PASS", num(w[i + 1]), w[i + 2] == "FAIL", num(w[i + 3])) {
            return Some((p, f));
        }
    }
    None
}

fn normalise(s: &str) -> String {
    s.chars().map(|c| if c.is_ascii_digit() { '#' } else { c }).collect()
}

/// Kiln active (SimStep hooked), the sigdb boot line, and each test's results from kiln/logs/kiln.log.
pub fn parse_log(text: &str, tests: &[String]) -> (bool, String, BTreeMap<String, TestResult>) {
    let mut out: BTreeMap<String, TestResult> = tests.iter().map(|t| (t.clone(), TestResult::default())).collect();
    let mut active = false;
    let mut sigdb = String::new();
    for line in text.lines() {
        let line = line.trim_end_matches('\r');
        if line.contains("[kiln] tick: SimStep hooked") {
            active = true;
        }
        if let Some(i) = line.find("[kiln] sigdb: ") {
            sigdb = line[i + 14..].to_string();
        }
        let Some(i) = line.find("[mod:") else { continue };
        let rest = &line[i + 5..];
        let Some(j) = rest.find(']') else { continue };
        let Some(r) = out.get_mut(&rest[..j]) else { continue };
        let msg = rest[j + 1..].trim();
        if let Some((p, f)) = summary_counts(msg) {
            r.summary = true;
            r.pass = p;
            r.fail = f;
        } else if msg.split_whitespace().any(|w| w == "FAIL" || w == "FAIL:") {
            let n = normalise(msg);
            if !r.fails.contains(&n) {
                r.fails.push(n);
            }
        }
    }
    (active, sigdb, out)
}

/// Green: Kiln active, every test summarised, and no test fails more (or other checks) than in the baseline; without a
/// baseline, no test may fail at all.
pub fn verdict(r: &GateResult, baseline: Option<&GateResult>) -> (bool, Vec<String>) {
    let mut why = Vec::new();
    if !r.kiln_active {
        why.push("Kiln did not hook SimStep (sigdb or policy problem; see kiln/logs/kiln.log of the gate)".into());
    }
    for (t, x) in &r.tests {
        // Evidence production is not a self-test of the sigdb build. regproof judges every row fail-closed;
        // missing evidence (including an older/broken producer) must not prevent sigport marking a new build.
        if evidence_only(t) { continue; }
        if !x.summary {
            why.push(format!("{t}: no summary line (did not finish, or did not load)"));
            continue;
        }
        match baseline.and_then(|b| b.tests.get(t)) {
            Some(b) if b.summary => {
                let known: BTreeSet<&String> = b.fails.iter().collect();
                let new: Vec<&String> = x.fails.iter().filter(|f| !known.contains(f)).collect();
                if x.fail > b.fail || !new.is_empty() {
                    why.push(format!("{t}: {} FAIL (baseline {}){}", x.fail, b.fail,
                        if new.is_empty() { String::new() } else { format!("; new: {}", new.iter().map(|s| s.as_str()).collect::<Vec<_>>().join(" | ")) }));
                }
            }
            _ if x.fail > 0 => why.push(format!("{t}: {} FAIL and no baseline for this test", x.fail)),
            _ => {}
        }
    }
    (why.is_empty(), why)
}

// ---- the copy ------------------------------------------------------------------------------------------------------

fn cp(args: &[&std::ffi::OsStr]) -> Result<()> {
    util::run_status(Command::new("cp").args(["-a", "--reflink=auto"]).args(args), "cp --reflink=auto")
}

fn save_dir(inst: &Instance) -> PathBuf {
    let cfg = server::read_config(&inst.server_json()).ok();
    let dir = cfg.map(|c| c.save_dir).unwrap_or_else(|| "./savegame".into());
    server::host_path(&inst.dir, &inst.prefix, &dir)
}

fn random_password() -> Result<String> {
    use std::io::Read;
    let mut b = [0u8; 12];
    std::fs::File::open("/dev/urandom")?.read_exact(&mut b)?;
    Ok(b.iter().map(|x| format!("{x:02x}")).collect())
}

/// A test that produces registry proof evidence and is no self-test of the build: its results and its build never block
/// the gate (regproof judges its evidence fail-closed).
fn evidence_only(test: &str) -> bool {
    test == "registry-proof-test"
}

fn toml_str(s: &str) -> String {
    toml::Value::String(s.to_string()).to_string()
}

/// Builds one test mod (dotnet, Release) into <state>/gate-tests/<test>.
fn build_test(inst: &Instance, test: &str) -> Result<PathBuf> {
    let src = inst.kiln.source.join("mods/tests").join(test);
    let csproj = std::fs::read_dir(&src)
        .with_context(|| format!("no test mod {}", src.display()))?
        .flatten()
        .map(|e| e.path())
        .find(|p| p.extension().is_some_and(|x| x == "csproj"))
        .with_context(|| format!("{} has no .csproj", src.display()))?;
    let root = util::state_dir().join("gate-tests");
    let out = root.join(test);
    let st = Command::new("dotnet")
        .arg("build")
        .arg(&csproj)
        .args(["-c", "Release", "-v", "q", "-nologo", "-o"])
        .arg(&out)
        .arg("--artifacts-path")
        .arg(root.join(".dotnet"))
        .stdout(Stdio::null())
        .status()
        .context("running dotnet build")?;
    if !st.success() {
        bail!("dotnet build {} failed ({st})", csproj.display());
    }
    Ok(out)
}

/// A built mod folder into kiln/mods/<id>/ without the assemblies kiln/host provides (deploy-server.sh's rule).
fn install_mod(built: &Path, dst: &Path) -> Result<()> {
    std::fs::create_dir_all(dst)?;
    for e in std::fs::read_dir(built)?.flatten() {
        let n = e.file_name().to_string_lossy().into_owned();
        if n.starts_with("Kiln.") || n.ends_with(".deps.json") || n.ends_with(".runtimeconfig.json") {
            continue;
        }
        cp(&[e.path().as_os_str(), dst.as_os_str()])?;
    }
    Ok(())
}

/// Folders of the copy emptied before it boots: its own logs and console, and the registry proof's lab files (a lab
/// run of the instance's must never stand in for this one's).
pub const COPY_CLEAN: &[&str] = &["kiln/logs", "kiln/control", "kiln/data/content/registry/proof"];

/// The start of the reason a run gets when its copy did not stop cleanly: its capability table and kiln.log may end before
/// the world stopped (caps.cpp writes the table a last time on the exit path), so such a run is no baseline.
pub const UNCLEAN_STOP: &str = "the copy did not stop cleanly";

/// Files of the copy removed before it boots: the instance's capability table (the sweep reads the copy's own).
pub const COPY_REMOVE: &[&str] = &[capsweep::CAPS_REL];

/// The registry proof's request file for the copy (lab only: kiln.content and registry-proof-test produce the proof's
/// lab evidence only with it), when the producer is among the tests.
pub fn proof_request(tests: &[String]) -> Option<(&'static str, String)> {
    tests.iter().any(|t| t == "registry-proof-test").then(|| {
        ("kiln/data/content/registry/proof/request.json", "{\"format\": 1, \"by\": \"kilnctl gate\"}\n".to_string())
    })
}

/// A reflection-checked candidate ONLY in the disposable gate copy: an unknown build's live guard can then
/// produce evidence. Never enables rows in the source instance or writes a proven record back from the copy.
fn proof_candidate(source: &Path, copy: &Path) -> Result<()> {
    let kiln = copy.join("kiln");
    if !kiln.join("data/content/registry/proof/request.json").is_file() { return Ok(()); }
    let root = kiln.join("data/content/registry/proof/candidate");
    std::fs::create_dir_all(root.join("regmap"))?;
    cp(&[kiln.join("regmap/common").as_os_str(), root.join("regmap").as_os_str()])?;
    cp(&[source.join("schema").as_os_str(), root.as_os_str()])?;
    let exe = copy.join("enshrouded_server.exe");
    let sha = util::sha256(&exe)?;
    // isolated and stopped after its time like regproof's tools: a check that hangs would hold the update forever
    let args: [&std::ffi::OsStr; 7] = ["--root".as_ref(), root.as_os_str(), "--exe".as_ref(), exe.as_os_str(), "--record".as_ref(), "--side".as_ref(), "server".as_ref()];
    let status = crate::regproof::python(source, "tools/registrygen/regmap_check.py", &args, &root, "regmap_check.log")
        .context("checking the gate copy's candidate regmap")?;
    if !matches!(status.code(), Some(0 | 1)) { bail!("regmap_check.py failed ({status}); see {}", root.join("regmap_check.log").display()); }
    let candidate = root.join("regmap/server").join(format!("{sha}.json"));
    let mut record: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&candidate)?)?;
    if record["verified"] != true || record["side"] != "server" || record["exeSha256"] != sha {
        bail!("regmap_check.py produced no verified candidate for the gate copy's exe");
    }
    // bound to the copy's deployed regmap/common, or kiln.content enables none of its rows (a record of another mapping)
    record["regmapDigest"] = serde_json::Value::String(crate::regproof::regmap::digest(&kiln)?);
    let dst = kiln.join("regmap/server");
    std::fs::create_dir_all(&dst)?;
    std::fs::write(dst.join(format!("{sha}.json")), serde_json::to_string_pretty(&record)? + "\n")?;
    Ok(())
}

/// Lays out `<dir>.gate` and writes the `<name>-gate` instance file. The instance is only read.
pub fn prepare(inst: &Instance, o: &GateOpts) -> Result<Instance> {
    if !kiln::is_deployed(inst) {
        bail!("{} has no Kiln deployed; the gate boots the instance's own kiln/ folder", inst.name);
    }
    let name = gate_name(inst);
    config::validate_name(&name)?;
    let gdir = util::with_suffix(&inst.dir, ".gate");
    let gpfx = util::with_suffix(&inst.dir, ".gate.pfx");
    // A custom instance prefix can have the very name we chose for the disposable copy.
    // Check before looking up a process to stop or removing either folder.
    for dst in [&gdir, &gpfx] {
        if dst.is_symlink() {
            bail!("gate: {} is a link, not a disposable copy", dst.display());
        }
        if dst.try_exists()? {
            let copy = dst.canonicalize()?;
            for src in [&inst.dir, &inst.prefix] {
                let live = src.canonicalize()?;
                if live.starts_with(&copy) || copy.starts_with(&live) {
                    bail!("gate: {} overlaps the instance's {}", dst.display(), src.display());
                }
            }
        }
    }
    let port = o.port.unwrap_or(inst.query_port.saturating_add(1));
    let file = config::instance_file(&name);
    let text = config::render(&InitSpec {
        name: &name,
        dir: &gdir,
        prefix: &gpfx,
        wine: &inst.wine,
        port,
        backup_dir: &util::with_suffix(&gdir, ".backups"),
        source: &inst.kiln.source,
        build: &inst.kiln.build,
        policy: Policy::Any,
        samples: false,
    });
    let mut text = text.replacen("# kilnctl instance", "# kilnctl gate copy (written by kilnctl port/gate; regenerated each run) of an instance", 1);
    for (k, v) in &inst.env {
        text.push_str(&format!("{} = {}\n", toml_str(k), toml_str(v)));
    }
    let g = config::parse(&name, &file, &text, &util::home())?;
    kiln_manage::proc::check_local_programs()?;
    if let Some(p) = procs::find_server(&g.prefix) {
        println!("gate: {name} is still running (pid {p}); stopping it");
        ops::stop(&g, None)?;
    }
    if procs::find_server(&inst.prefix).is_some() {
        println!("gate: note: {} is running; its save is copied as it is now", inst.name);
    }
    if gdir.exists() {
        std::fs::remove_dir_all(&gdir).with_context(|| format!("removing the old copy {}", gdir.display()))?;
    }
    std::fs::create_dir_all(&gdir)?;
    let mut entries: Vec<PathBuf> = std::fs::read_dir(&inst.dir)?
        .flatten()
        .filter(|e| !kiln::INSTANCE_FILES.contains(&e.file_name().to_string_lossy().as_ref()))
        .map(|e| e.path())
        .collect();
    entries.sort();
    entries.push(inst.dir.join("kiln"));
    if inst.dir.join("dinput8.dll").exists() {
        entries.push(inst.dir.join("dinput8.dll"));
    }
    let mut args: Vec<&std::ffi::OsStr> = entries.iter().map(|p| p.as_os_str()).collect();
    args.push(gdir.as_os_str());
    cp(&args)?;
    let mut clean = COPY_CLEAN.to_vec();
    if !o.instance_mods {
        clean.extend(["kiln/mods", "kiln/plugins"]);
    }
    for d in clean {
        let p = gdir.join(d);
        let _ = std::fs::remove_dir_all(&p);
        std::fs::create_dir_all(&p)?;
    }
    for f in COPY_REMOVE {
        let _ = std::fs::remove_file(gdir.join(f));
    }
    // the registry proof's lab evidence (kilnctl regproof): only with its producer among the tests
    if let Some((rel, text)) = proof_request(&o.tests) {
        let p = gdir.join(rel);
        std::fs::create_dir_all(p.parent().context("proof folder")?)?;
        std::fs::write(&p, text)?;
    }
    let save = save_dir(inst);
    if save.is_dir() {
        cp(&[save.as_os_str(), gdir.join("savegame").as_os_str()])?;
    }
    let mut cfg: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(inst.server_json())?)
        .context("the instance's enshrouded_server.json")?;
    cfg["name"] = format!("Kiln gate {}", inst.name).into();
    cfg["queryPort"] = port.into();
    cfg["saveDirectory"] = "./savegame".into();
    cfg["logDirectory"] = "./logs".into();
    // the copy is listed like any server for a minute: nobody who knows the instance's passwords may join it
    if let Some(groups) = cfg.get_mut("userGroups").and_then(|g| g.as_array_mut()) {
        for g in groups {
            if g.get("password").is_some() {
                g["password"] = random_password()?.into();
            }
        }
    }
    std::fs::write(g.server_json(), serde_json::to_string_pretty(&cfg)? + "\n")?;
    if !gpfx.join("system.reg").exists() {
        println!("gate: copying the prefix {} -> {}", inst.prefix.display(), gpfx.display());
        let _ = std::fs::remove_dir_all(&gpfx);
        cp(&[inst.prefix.as_os_str(), gpfx.as_os_str()])?;
    }
    let kj = gdir.join("kiln/kiln.json");
    if let Some(t) = kiln::set_policy(&std::fs::read_to_string(&kj)?, "any")? {
        std::fs::write(&kj, t)?;
    }
    if let Some(exe) = &o.exe {
        std::fs::remove_file(g.exe())?;
        cp(&[exe.as_os_str(), g.exe().as_os_str()])?;
    }
    if let Some(tree) = &o.sigdb_tree {
        let sd = gdir.join("kiln/sigdb");
        std::fs::copy(tree.join("server.json"), sd.join("server.json"))?;
        let _ = std::fs::remove_dir_all(sd.join("server.d"));
        std::fs::create_dir_all(sd.join("server.d"))?;
        for e in std::fs::read_dir(tree.join("server.d"))?.flatten() {
            std::fs::copy(e.path(), sd.join("server.d").join(e.file_name()))?;
        }
    }
    if let Some(rec) = &o.record {
        let dst = gdir.join("kiln/sigdb/builds/server");
        std::fs::create_dir_all(&dst)?;
        std::fs::copy(rec, dst.join(rec.file_name().context("record name")?))?;
    }
    if let Err(e) = proof_candidate(&inst.kiln.source, &gdir) {
        println!("gate: registry proof unproven: no candidate in the copy ({e:#})");
    }
    for t in &o.tests {
        let built = match build_test(inst, t) {
            Ok(b) => b,
            // evidence production never blocks the gate or sigport's mark (as the verdict skips its results): a producer that
            // does not build leaves every registry row without lab evidence (regproof: unproven), nothing more (review2 N3)
            Err(e) if evidence_only(t) => {
                println!("gate: {t} did not build ({e:#}): no live registry evidence from this gate (regproof keeps those rows unproven)");
                continue;
            }
            Err(e) => return Err(e),
        };
        install_mod(&built, &gdir.join("kiln/mods").join(t))?;
    }
    std::fs::create_dir_all(config::instances_dir())?;
    std::fs::write(&file, &text)?;
    println!("gate: {name} prepared: {} (UDP {port}), {} test mod(s){}{}{}", gdir.display(), o.tests.len(),
        if o.instance_mods { " + the instance's mods" } else { "" },
        if o.sigdb_tree.is_some() { ", candidate definitions" } else { "" },
        if o.exe.is_some() { ", exe replaced" } else { "" });
    Ok(g)
}

/// Prepares the copy, starts it, waits for the tests' summaries, stops it and judges the results.
pub fn run(inst: &Instance, o: &GateOpts) -> Result<GateResult> {
    let g = prepare(inst, o)?;
    let sha = util::sha256(&g.exe())?;
    let log = g.dir.join("kiln/logs/kiln.log");
    if let Err(e) = ops::start(&g, false, o.boot_timeout) {
        // a copy that missed its boot time keeps running (ops::start leaves a slow server be): the gate's own copy is stopped,
        // or it stays up next to the instance the update starts after a failed gate
        let _ = ops::stop(&g, None);
        return Err(e.context("gate: starting the copy"));
    }
    let t0 = Instant::now();
    let mut last = String::new();
    loop {
        let text = server::read_log(&log).unwrap_or_default();
        let (_, _, r) = parse_log(&text, &o.tests);
        let pending: Vec<&String> = r.iter().filter(|(_, x)| !x.summary).map(|(t, _)| t).collect();
        let now = format!("{} of {} tests done", r.len() - pending.len(), r.len());
        if now != last {
            println!("gate: {now}");
            last = now;
        }
        if pending.is_empty() || t0.elapsed() > o.test_timeout || procs::find_server(&g.prefix).is_none() {
            break;
        }
        std::thread::sleep(Duration::from_secs(2));
    }
    let stopped = ops::stop(&g, None);
    let text = server::read_log(&log).unwrap_or_default();
    let (active, sigdb, tests) = parse_log(&text, &o.tests);
    let mut r = GateResult {
        instance: inst.name.clone(),
        sha256: sha.clone(),
        date: util::fmt_utc(SystemTime::now()),
        kiln_active: active,
        sigdb,
        tests,
        off_lines: capsweep::log_off_lines(&text),
        ..Default::default()
    };
    let base = load_baseline(inst);
    let (green, mut why) = verdict(&r, base.as_ref());
    match &stopped {
        Ok(None) => {}
        Ok(Some(_)) => why.push(format!("{UNCLEAN_STOP}: the game hung after its save")),
        Err(e) => why.push(format!("{UNCLEAN_STOP}: {e:#}")),
    }
    std::fs::create_dir_all(results_dir(inst))?;
    let stem = format!("{}-{}", &sha[..12], util::stamp(SystemTime::now()));
    // the capability sweep: the copy's table, kept with the results, against the baseline's
    let new_caps = std::fs::read_to_string(g.dir.join(capsweep::CAPS_REL)).ok();
    if let Some(t) = &new_caps {
        let f = format!("{stem}.capabilities.json");
        std::fs::write(results_dir(inst).join(&f), t)?;
        r.capabilities_file = Some(f);
    }
    let base_caps = baseline_table(&baseline_caps_path(inst), base.as_ref());
    let record = std::fs::read_to_string(g.dir.join(format!("kiln/sigdb/builds/server/{sha}.json"))).ok()
        .and_then(|t| serde_json::from_str(&t).ok()).unwrap_or(serde_json::Value::Null);
    let base_off = base.as_ref().map(|b| b.off_lines.clone()).unwrap_or_default();
    let (sweep, caps_why) = capability_sweep(&sha, base_caps, new_caps.map(|t| capsweep::parse(&t)), &record, &base_off, &r.off_lines);
    why.extend(caps_why);
    std::fs::write(results_dir(inst).join(format!("{stem}.capabilities.txt")), sweep.lines().join("\n") + "\n")?;
    r.capabilities = Some(sweep);
    r.green = green && stopped.is_ok() && why.is_empty();
    r.reasons = why;
    r.baseline = base.map(|b| format!("{} ({})", &b.sha256[..12.min(b.sha256.len())], b.date));
    let file = results_dir(inst).join(format!("{stem}.json"));
    std::fs::write(&file, serde_json::to_string_pretty(&r)? + "\n")?;
    print(&r);
    println!("gate: results {} (capabilities: {})", file.display(), results_dir(inst).join(format!("{stem}.capabilities.txt")).display());
    Ok(r)
}

pub fn print(r: &GateResult) {
    println!("gate: Kiln {}; sigdb {}", if r.kiln_active { "active (SimStep hooked)" } else { "NOT active" },
        if r.sigdb.is_empty() { "?" } else { &r.sigdb });
    for (t, x) in &r.tests {
        if x.summary {
            println!("gate:   {t:16} {:3} PASS {:3} FAIL", x.pass, x.fail);
        } else {
            println!("gate:   {t:16} no summary");
        }
    }
    println!("gate: {}{}", if r.green { "GREEN" } else { "RED" },
        r.baseline.as_ref().map(|b| format!(" (baseline {b})")).unwrap_or_else(|| " (no baseline: self-test FAILs count; registry evidence is judged per row)".into()));
    for w in &r.reasons {
        println!("gate:   {w}");
    }
    if let Some(s) = &r.capabilities {
        let lines = s.lines();
        for l in lines.iter().take(SHOWN_CAPS) {
            println!("gate: {l}");
        }
        if lines.len() > SHOWN_CAPS {
            println!("gate:   ... and {} more lines (the .capabilities.txt beside the results has them all)", lines.len() - SHOWN_CAPS);
        }
    }
}

/// The capability lines `print` shows (the report file has every one).
const SHOWN_CAPS: usize = 60;

#[cfg(test)]
mod tests {
    use super::*;

    const LOG: &str = "[I 01:35:15.423] [kiln] tick: SimStep hooked (world.storage=0xe179c0)\n\
[I 01:35:15.421] [kiln] sigdb: 185/185 symbols, 303/303 constants resolved in 323.7 ms\n\
[I 01:35:37.308] [mod:settings-test] FAIL day/night: clock moved 12 s, want 10\n\
[I 01:35:37.308] [mod:settings-test] SUMMARY settings-test: 41 PASS, 1 FAIL\n\
[I 01:35:46.384] [mod:spawn-test] spawn-test: INFO summary: 42 PASS, 1 FAIL\n\
[I 01:35:46.384] [mod:spawn-test] spawn-test: FAIL entity 1127 not found\n\
[I 01:35:47.959] [mod:gameplay-test] gameplay-test: done, 48 PASS, 0 FAIL\r\n\
[I 01:35:48.000] [mod:world-test] world-test: PASS status\n\
[I 01:42:32.165] [mod:net-test] net-test: PASS 7 FAIL 0\n\
[I 01:42:32.165] [mod:chat-test] chat-test: 50 passed, 0 failed\n";

    fn tests() -> Vec<String> {
        ["settings-test", "spawn-test", "gameplay-test", "world-test", "net-test", "chat-test"].map(String::from).to_vec()
    }

    /// The registry proof's lab evidence (kilnctl regproof): with registry-proof-test among the tests the copy gets the
    /// request file kiln.content and the test mod produce for; without it, nothing (no proof work in the copy).
    #[test]
    fn the_registry_proof_runs_in_the_gate_by_default() {
        assert!(DEFAULT_TESTS.contains(&"registry-proof-test"));
        assert!(evidence_only("registry-proof-test") && !evidence_only("content-test"), "only the producer's build failure is tolerated");
        let with: Vec<String> = DEFAULT_TESTS.iter().map(|s| s.to_string()).collect();
        let (rel, text) = proof_request(&with).expect("requested with the producer");
        assert_eq!(rel, "kiln/data/content/registry/proof/request.json");
        assert_eq!(serde_json::from_str::<serde_json::Value>(&text).unwrap()["format"], 1);
        assert!(proof_request(&["world-test".to_string()]).is_none());
    }

    #[test]
    fn the_copy_starts_without_the_instances_registry_proof_files() {
        assert!(COPY_CLEAN.contains(&"kiln/data/content/registry/proof"), "{COPY_CLEAN:?}");
    }

    /// The sweep reads the copy's own table, never the instance's that the copy of kiln/ brought along.
    #[test]
    fn the_copy_starts_without_the_instances_capability_table() {
        assert!(COPY_REMOVE.contains(&"kiln/state/capabilities.json"), "{COPY_REMOVE:?}");
    }

    /// A baseline.json written before the sweep (no capabilities members) still loads.
    #[test]
    fn an_older_baseline_still_loads() {
        let old = r#"{"instance": "s", "sha256": "f0d824be7fcd", "date": "2026-11-11", "kiln_active": true, "sigdb": "", "tests": {},
                      "green": true, "reasons": [], "baseline": null}"#;
        let r: GateResult = serde_json::from_str(old).unwrap();
        assert!(r.capabilities_file.is_none() && r.capabilities.is_none() && r.off_lines.is_empty());
        let back: GateResult = serde_json::from_str(&serde_json::to_string(&r).unwrap()).unwrap();
        assert!(back.capabilities.is_none());
    }

    /// A run whose copy was killed is no baseline: its table may be from before the world stopped, and a later clean run
    /// would show every row the world's stop turns pending as lowered.
    #[test]
    fn a_copy_that_did_not_stop_cleanly_is_no_baseline() {
        let mut r = GateResult { kiln_active: true, reasons: vec!["self-test: 1 FAIL".into()], ..Default::default() };
        assert!(baseline_refusal(&r).is_none(), "test results are judged by the baseline, not here");
        r.reasons.push(format!("{UNCLEAN_STOP}: still running after 60 s, killed"));
        let why = baseline_refusal(&r).unwrap();
        assert!(why.starts_with(UNCLEAN_STOP) && why.ends_with("run it again"), "{why}");
        r.reasons.clear();
        r.kiln_active = false;
        assert!(baseline_refusal(&r).unwrap().contains("Kiln inactive"));
    }

    /// The sweep compares only with the baseline's own table: a baseline.capabilities.json that baseline.json does not
    /// name (left by an older baseline, or with baseline.json gone) or that another exe wrote is no baseline.
    #[test]
    fn only_the_baseline_s_own_table_is_compared() {
        let dir = std::env::temp_dir().join(format!("kilnctl-baseline-table-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("baseline.capabilities.json");
        let base_sha = "b".repeat(64);
        let table = |sha: &str| format!(r#"{{"exe": {{"sha256": "{sha}"}}, "capabilities": [{{"name": "x", "state": "available"}}]}}"#);
        let with = GateResult { sha256: base_sha.clone(), capabilities_file: Some("bbbb-1.capabilities.json".into()), ..Default::default() };
        let without = GateResult { sha256: base_sha.clone(), ..Default::default() };
        std::fs::write(&path, table(&base_sha)).unwrap();
        assert!(baseline_table(&path, None).is_none(), "no baseline.json: the table left beside it is not compared");
        assert!(baseline_table(&path, Some(&without)).is_none(), "a baseline that kept no table");
        assert_eq!(baseline_table(&path, Some(&with)).unwrap().unwrap().rows.len(), 1);
        std::fs::write(&path, table(&"e".repeat(64))).unwrap();
        let e = baseline_table(&path, Some(&with)).unwrap().unwrap_err();
        assert!(e.contains("another exe (eeeeeeeeeeee) than the baseline's (bbbbbbbbbbbb)"), "{e}");
        std::fs::remove_file(&path).unwrap();
        assert!(baseline_table(&path, Some(&with)).unwrap().is_err(), "named by baseline.json but gone");
        let (s, why) = capability_sweep(&"d".repeat(64), baseline_table(&path, Some(&with)), caps(&"d".repeat(64), ""), &serde_json::Value::Null, &[], &[]);
        assert!(!s.compared && why.is_none() && s.note.contains("unusable") && s.note.contains("record the baseline again"), "{s:?}");
        let _ = std::fs::remove_dir_all(&dir);
    }

    fn caps(sha: &str, rows: &str) -> Option<Result<capsweep::Snapshot, String>> {
        Some(capsweep::parse(&format!(r#"{{"exe": {{"sha256": "{sha}"}}, "capabilities": [{rows}]}}"#)))
    }

    /// Red only for an unexplained change or a new build that wrote no usable table; a missing baseline table is said, not red.
    #[test]
    fn the_capability_sweep_decides_with_the_gate() {
        let sha = "d".repeat(64);
        let on = r#"{"name": "content.level_guard", "state": "available", "reason": "none", "reasonText": "", "source": "sigdb"}"#;
        let off = r#"{"name": "content.level_guard", "state": "unavailable", "reason": "symbol-missing", "reasonText": "clamp", "source": "sigdb"}"#;
        let null = serde_json::Value::Null;
        let (s, why) = capability_sweep(&sha, None, caps(&sha, off), &null, &[], &[]);
        assert!(!s.compared && why.is_none() && s.note.contains("--baseline"), "{s:?}");
        let (s, why) = capability_sweep(&sha, Some(Err("not JSON".into())), caps(&sha, off), &null, &[], &[]);
        assert!(!s.compared && why.is_none() && s.note.contains("unusable (not JSON)"));
        let (_, why) = capability_sweep(&sha, caps("f", on), None, &null, &[], &[]);
        assert!(why.unwrap().contains("wrote no kiln/state/capabilities.json"));
        let (_, why) = capability_sweep(&sha, caps("f", on), caps(&"e".repeat(64), on), &null, &[], &[]);
        assert!(why.unwrap().contains("another exe (eeeeeeeeeeee)"), "a stale table is no evidence");
        let (s, why) = capability_sweep(&sha, caps("f", on), caps(&sha, off), &null, &[], &["[service:x] level guard OFF".into()]);
        let why = why.unwrap();
        assert!(why.contains("content.level_guard (off)") && why.contains("kiln.log: 1 OFF(s)"), "{why}");
        assert_eq!(s.log_off[0].line, "[service:x] level guard OFF");
        let (s, why) = capability_sweep(&sha, caps("f", on), caps(&sha, on), &null, &["[service:x] level guard OFF".into()], &["[service:x] level guard OFF".into()]);
        assert!(why.is_none() && s.log_off.is_empty(), "a line both builds print is no change");
        let rec = serde_json::json!({"sha256": sha, "side": "server", "holds": [{"feature": "content.level_guard", "reason": "waits for the ItemInfo port"}]});
        // the core applies a record's holds only on its own exe and side: another exe's, the client's or one without
        // a sha256 explains nothing, and the report says why
        for (bad, says) in [(serde_json::json!({"sha256": "e".repeat(64)}), "another exe (eeeeeeeeeeee)"), (serde_json::json!({"sha256": sha, "side": "client"}), "side \"client\""),
                            (serde_json::json!({}), "no sha256"), (serde_json::json!([1]), "no JSON object")] {
            let r = match bad.as_object() {
                Some(b) => {
                    let mut r = rec.clone();
                    let o = r.as_object_mut().expect("an object");
                    o.remove("sha256");
                    o.extend(b.clone());
                    r
                }
                None => bad.clone(),
            };
            let (s, why) = capability_sweep(&sha, caps("f", on), caps(&sha, off), &r, &[], &[]);
            assert!(why.unwrap().contains("content.level_guard (off)") && s.note.contains(says) && s.note.contains("explains nothing"), "{r}: {}", s.note);
        }
        let (s, why) = capability_sweep(&sha, caps("f", on), caps(&sha, off), &rec, &[], &[]);
        assert!(why.is_none() && s.compared && s.changes.len() == 1 && s.note.is_empty(), "{s:?}");
        // the gate result carries the sweep as JSON (the notes' off list is generated from it)
        let r = GateResult { capabilities: Some(s), ..Default::default() };
        let v = serde_json::to_value(&r).unwrap();
        assert_eq!(v["capabilities"]["changes"][0]["kind"], "off");
        assert_eq!(v["capabilities"]["changes"][0]["explainedBy"], "held in the build record (content.level_guard: waits for the ItemInfo port)");
    }

    #[test]
    fn parses_summaries_and_fails() {
        let (active, sigdb, r) = parse_log(LOG, &tests());
        assert!(active);
        assert!(sigdb.starts_with("185/185 symbols"));
        assert_eq!((r["settings-test"].pass, r["settings-test"].fail), (41, 1));
        assert_eq!(r["settings-test"].fails, ["FAIL day/night: clock moved ## s, want ##"]);
        assert_eq!(r["spawn-test"].fails, ["spawn-test: FAIL entity #### not found"]);
        assert_eq!((r["gameplay-test"].pass, r["gameplay-test"].summary), (48, true));
        assert!(!r["world-test"].summary);
        assert_eq!((r["net-test"].pass, r["net-test"].fail), (7, 0));
        assert_eq!((r["chat-test"].pass, r["chat-test"].fail), (50, 0));
    }

    #[test]
    fn candidate_regmap_is_requested_and_written_only_in_the_copy() {
        let dir = std::env::temp_dir().join(format!("kilnctl-proof-candidate-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let (source, copy) = (dir.join("source"), dir.join("copy"));
        std::fs::create_dir_all(source.join("tools/registrygen")).unwrap();
        std::fs::create_dir_all(source.join("schema")).unwrap();
        std::fs::write(source.join("schema/marker"), "schema").unwrap();
        std::fs::create_dir_all(copy.join("kiln/regmap/common")).unwrap();
        std::fs::write(copy.join("kiln/regmap/common/test.json"), "{}").unwrap();
        std::fs::write(copy.join("enshrouded_server.exe"), "fake exe, read only").unwrap();
        let sha = util::sha256(&copy.join("enshrouded_server.exe")).unwrap();
        let target = copy.join(format!("kiln/regmap/server/{sha}.json"));
        proof_candidate(&source, &copy).unwrap(); // no request: even a missing checker is not opened
        assert!(!target.exists());
        std::fs::write(source.join("tools/registrygen/regmap_check.py"), r#"
import argparse, hashlib, json
from pathlib import Path
p = argparse.ArgumentParser()
for name in ('root', 'exe', 'side'): p.add_argument('--' + name)
p.add_argument('--record', action='store_true')
a = p.parse_args()
r = Path(a.root)
assert (r / 'schema/marker').read_text() == 'schema'
assert (r / 'regmap/common/test.json').is_file()
h = hashlib.sha256(Path(a.exe).read_bytes()).hexdigest()
d = r / 'regmap/server'
d.mkdir(parents=True)
(d / (h + '.json')).write_text(json.dumps({'regmap': 1, 'side': a.side, 'exeSha256': h, 'verified': True, 'rows': {'test.x': 'ok'}}))
"#).unwrap();
        let request = copy.join("kiln/data/content/registry/proof/request.json");
        std::fs::create_dir_all(request.parent().unwrap()).unwrap();
        std::fs::write(&request, "{}").unwrap();
        proof_candidate(&source, &copy).unwrap();
        assert!(target.is_file());
        let written: serde_json::Value = serde_json::from_str(&std::fs::read_to_string(&target).unwrap()).unwrap();
        assert_eq!(written["regmapDigest"], crate::regproof::regmap::digest(&copy.join("kiln")).unwrap(),
                   "the candidate is bound to the copy's mapping, or kiln.content would enable none of its rows");
        assert!(!source.join("regmap/server").exists(), "no candidate in the source tree or instance");
        std::fs::remove_dir_all(&copy).unwrap();
        assert!(!target.exists(), "candidate expires with the gate copy");
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn missing_registry_evidence_does_not_block_the_build_mark() {
        let log = "[kiln] tick: SimStep hooked\n[mod:registry-proof-test] registry-proof-test: SUMMARY registry-proof-test: 0 PASS, 1 FAIL\n";
        let (active, sigdb, tests) = parse_log(log, &["registry-proof-test".into()]);
        let r = GateResult { kiln_active: active, sigdb, tests, ..Default::default() };
        assert!(verdict(&r, None).0, "registry evidence is judged per row, not as the sigport build gate: {:?}", verdict(&r, None));
        let mut other = r;
        other.tests.insert("content-test".into(), TestResult { summary: true, fail: 1, ..Default::default() });
        assert!(!verdict(&other, None).0, "ordinary self-test failures still block the build mark");
    }

    #[test]
    fn verdict_against_a_baseline() {
        let (active, sigdb, tests) = parse_log(LOG, &tests());
        let mut r = GateResult { kiln_active: active, sigdb, tests, ..Default::default() };
        r.tests.remove("world-test");
        // no baseline: known failures count
        let (green, why) = verdict(&r, None);
        assert!(!green);
        assert_eq!(why.len(), 2, "{why:?}");
        // the same failures in the baseline: green
        let base = r.clone();
        assert!(verdict(&r, Some(&base)).0);
        // a new failure is a regression even at the same count
        let mut worse = r.clone();
        worse.tests.get_mut("spawn-test").unwrap().fails = vec!["spawn-test: FAIL other".into()];
        let (g2, why2) = verdict(&worse, Some(&base));
        assert!(!g2 && why2[0].contains("new: spawn-test: FAIL other"), "{why2:?}");
        // a missing summary and an idle Kiln are red
        let mut idle = r.clone();
        idle.kiln_active = false;
        idle.tests.get_mut("chat-test").unwrap().summary = false;
        assert_eq!(verdict(&idle, Some(&base)).1.len(), 2);
    }
}
