// SPDX-License-Identifier: MIT
//! The commands besides `run` and `preflight`.
use crate::config::{self, InitSpec, Instance, Policy};
use crate::preflight::{self, Level};
use crate::run::wineserver_wait;
use crate::server;
#[cfg(unix)]
use crate::server::LogWatch;
use crate::util::{self, fmt_utc, human_duration, human_size};
use crate::wine::{self, WineSpec};
use crate::{gate, kiln, procs, regproof, sigport, steam};
use anyhow::{Context, Result, bail};
use std::io::{BufRead, BufReader, Write};
#[cfg(unix)]
use std::os::unix::process::CommandExt;
use std::path::{Path, PathBuf};
#[cfg(unix)]
use std::process::Child;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, SystemTime};

pub struct InitArgs {
    pub name: String,
    pub dir: PathBuf,
    pub port: u16,
    pub wine: String,
    pub prefix: Option<PathBuf>,
    pub backup_dir: Option<PathBuf>,
    pub policy: Policy,
    pub samples: bool,
    pub kiln_source: Option<PathBuf>,
    pub kiln_build: Option<PathBuf>,
    pub force: bool,
}

fn absolute(p: &Path) -> Result<PathBuf> {
    let p = util::expand(&p.to_string_lossy(), &util::home());
    let p = if p.is_absolute() { p } else { std::env::current_dir()?.join(p) };
    Ok(util::clean(&p))
}

pub fn init(a: InitArgs) -> Result<()> {
    config::validate_name(&a.name)?;
    let file = config::instance_file(&a.name);
    if file.exists() && !a.force {
        bail!("{} exists (--force overwrites it)", file.display());
    }
    let home = util::home();
    let dir = absolute(&a.dir)?;
    let prefix = match &a.prefix {
        Some(p) => absolute(p)?,
        None => util::with_suffix(&dir, ".pfx"),
    };
    let backup_dir = match &a.backup_dir {
        Some(p) => absolute(p)?,
        None => util::with_suffix(&dir, ".backups"),
    };
    let source = match &a.kiln_source {
        Some(p) => absolute(p)?,
        None => config::compiled_source(),
    };
    let build = match &a.kiln_build {
        Some(p) => absolute(p)?,
        None => source.join("native/build"),
    };
    // `--wine ge` pins the newest GE-Proton installed now, so a later GE-Proton install does not swap the Wine
    // under an existing prefix.
    let mut spec = WineSpec::parse(&a.wine, &home)?;
    if spec == WineSpec::GeLatest {
        let (name, _) = wine::ge_installs(&home)
            .into_iter()
            .next()
            .context("no GE-Proton installed (see docs/kiln/kilnctl.md), or pass --wine system / a wine path")?;
        spec = WineSpec::Ge(name);
    }
    let runner = wine::resolve(&spec, &home)?;
    let text = config::render(&InitSpec {
        name: &a.name,
        dir: &dir,
        prefix: &prefix,
        wine: &spec,
        port: a.port,
        backup_dir: &backup_dir,
        source: &source,
        build: &build,
        policy: a.policy,
        samples: a.samples,
    });
    let inst = config::parse(&a.name, &file, &text, &home)?; // same validation as every later load
    std::fs::create_dir_all(config::instances_dir())?;
    std::fs::write(&file, text).with_context(|| format!("writing {}", file.display()))?;
    println!("instance {} -> {}", inst.name, file.display());
    println!("  dir     {}", inst.dir.display());
    println!("  prefix  {}", inst.prefix.display());
    println!("  wine    {} ({})", spec.to_config(), runner.wine.display());
    println!("  port    UDP {}", inst.query_port);
    println!("  kiln    {} (build {}, policy {})", inst.kiln.source.display(), inst.kiln.build.display(), inst.kiln.policy.as_str());
    println!("next: kilnctl install {0} && kilnctl prefix {0} && kilnctl deploy {0} && kilnctl start {0}", inst.name);
    Ok(())
}

fn refuse_running(inst: &Instance, what: &str) -> Result<()> {
    kiln_manage::proc::check_local_programs()?;
    if let Some(p) = procs::find_server(&inst.prefix) {
        bail!("{} is running (pid {p}); kilnctl stop {} before {what}", inst.name, inst.name);
    }
    if let Some(p) = procs::servers_in_dir(&inst.dir).first() {
        bail!("a server runs in {} with another prefix (pid {p}); stop it before {what}", inst.dir.display());
    }
    Ok(())
}

/// Writes enshrouded_server.json when missing (never edits an existing one).
fn ensure_server_json(inst: &Instance) -> Result<()> {
    let path = inst.server_json();
    if path.exists() {
        let c = server::read_config(&path)?;
        if c.query_port != inst.query_port {
            println!("warning: {} has queryPort {}, the instance says {}; preflight fails until they match", path.display(), c.query_port, inst.query_port);
        }
        return Ok(());
    }
    std::fs::write(&path, server::default_config(&format!("Kiln {}", inst.name), inst.query_port)?)?;
    println!("wrote {} (UDP {}, user groups with random passwords: edit the file to set your own)", path.display(), inst.query_port);
    Ok(())
}

pub fn install(inst: &Instance, reflink_from: Option<&Path>) -> Result<()> {
    refuse_running(inst, "installing")?;
    if let Some(src) = reflink_from {
        let src = src.canonicalize().with_context(|| format!("{}", src.display()))?;
        if !src.join(server::EXE).exists() {
            bail!("{} has no {}", src.display(), server::EXE);
        }
        if inst.dir.join(server::EXE).exists() {
            bail!("{} is already installed; run kilnctl install {} without --reflink-from to validate it", inst.dir.display(), inst.name);
        }
        let dir = inst.dir.canonicalize().unwrap_or_else(|_| inst.dir.clone());
        if dir.starts_with(&src) || src.starts_with(&dir) {
            bail!("source and target overlap");
        }
        std::fs::create_dir_all(&inst.dir)?;
        let mut entries: Vec<PathBuf> = std::fs::read_dir(&src)?
            .flatten()
            .filter(|e| !kiln::INSTANCE_FILES.contains(&e.file_name().to_string_lossy().as_ref()))
            .map(|e| e.path())
            .collect();
        entries.sort();
        println!("reflinking {} entries from {} (skipping {})", entries.len(), src.display(), kiln::INSTANCE_FILES.join(", "));
        let t0 = Instant::now();
        util::run_status(Command::new("cp").args(["-a", "--reflink=always"]).args(&entries).arg(&inst.dir), "cp --reflink=always")
            .context("reflink copy failed (source and target must be on the same btrfs/XFS filesystem)")?;
        println!("reflinked in {:.1} s", t0.elapsed().as_secs_f64());
    }
    std::fs::create_dir_all(&inst.dir)?;
    let t0 = Instant::now();
    steam::app_update(&inst.dir)?;
    if !inst.exe().exists() {
        bail!("steamcmd reported success but {} is missing", inst.exe().display());
    }
    ensure_server_json(inst)?;
    println!(
        "installed {} in {} (build {}, {})",
        inst.name,
        inst.dir.display(),
        steam::buildid(&inst.dir).unwrap_or_else(|| "?".into()),
        human_duration(t0.elapsed())
    );
    Ok(())
}

pub fn prefix(inst: &Instance) -> Result<()> {
    refuse_running(inst, "touching the prefix")?;
    let runner = wine::resolve(&inst.wine, &util::home())?;
    if let Some(parent) = inst.prefix.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let fresh = !inst.prefix.join("system.reg").exists();
    println!("{} prefix {} with {}", if fresh { "creating" } else { "updating" }, inst.prefix.display(), runner.label);
    let t0 = Instant::now();
    util::run_status(runner.command(inst).args(["wineboot", "-i"]).stdin(Stdio::null()), "wineboot -i")?;
    util::run_status(
        runner.command(inst).args(["reg", "add", "HKCU\\Software\\Wine\\Drivers", "/v", "Graphics", "/d", "null", "/f"]).stdin(Stdio::null()),
        "wine reg add (Graphics=null)",
    )?;
    wineserver_wait(&runner, inst, Duration::from_secs(60))?;
    match preflight::prefix_check(&inst.prefix) {
        Ok(m) => println!("prefix ok: {m} ({:.1} s)", t0.elapsed().as_secs_f64()),
        Err(e) => bail!("prefix check failed: {e}"),
    }
    Ok(())
}

pub fn deploy(inst: &Instance, from: Option<&Path>, samples: bool, build: bool) -> Result<()> {
    refuse_running(inst, "deploying")?;
    if !inst.exe().exists() {
        bail!("{} missing (kilnctl install {})", inst.exe().display(), inst.name);
    }
    kiln::deploy(inst, from, samples, build)
}

/// `kilnctl deploy --bundle`: the runtime bundle's server components (its zip, or the folder it was unpacked to) through
/// kiln_manage::install (a first deploy: the defaults; an update: the installed ones plus every new or newly default
/// component not turned off, see install::resolve_components; `samples` adds samples), then the instance's policy in
/// kiln/kiln.json (kept when the file exists, like deploy).
pub fn deploy_bundle(inst: &Instance, bundle: &Path, samples: bool) -> Result<()> {
    refuse_running(inst, "deploying")?;
    if !inst.exe().exists() {
        bail!("{} missing (kilnctl install {})", inst.exe().display(), inst.name);
    }
    let mut g = kiln_manage::game::inspect(&inst.dir).map_err(|e| anyhow::anyhow!(e.message))?;
    g.kind = kiln_manage::game::GameKind::Server;
    g.platform = kiln_manage::game::Platform::Wine;
    g.prefix = Some(inst.prefix.clone());
    g.source = "kilnctl".into();
    if samples || inst.kiln.samples {
        let dirs = crate::bundle::data_dirs()?;
        let options = kiln_manage::install::InstallOptions {
            installer: Some(format!("kilnctl {}", env!("CARGO_PKG_VERSION"))), ..Default::default()
        };
        let r = kiln_manage::install::install_adding(&dirs, &g, bundle, &options, &["samples".into()], &mut crate::bundle::Printer::new())
            .map_err(|e| anyhow::anyhow!(e.message))?;
        crate::bundle::print_receipt(&r, &g.path);
    } else {
        crate::bundle::install_into(&g, bundle, None, Vec::new(), false)?;
    }
    // the bundle's kiln.json is installed only when missing; the instance's policy goes in either way (in place)
    let kiln_json = kiln::kiln_dir(inst).join("kiln.json");
    if let Some(new) = kiln::set_deploy_policy(&std::fs::read_to_string(&kiln_json)?, inst.kiln.policy, inst.kiln.policy_explicit)? {
        std::fs::write(&kiln_json, new)?;
        println!("kiln/kiln.json: policy set to {}", inst.kiln.policy.as_str());
    }
    Ok(())
}

pub fn preflight_cmd(inst: &Instance) -> Result<i32> {
    let checks = preflight::run(inst);
    preflight::print(&checks);
    let warns = checks.iter().filter(|c| c.level == Level::Warn).count();
    if preflight::failed(&checks) {
        let fails = checks.iter().filter(|c| c.level == Level::Fail).count();
        println!("preflight {}: FAILED ({fails} failure(s), {warns} warning(s))", inst.name);
        return Ok(1);
    }
    println!("preflight {}: ok ({warns} warning(s))", inst.name);
    Ok(0)
}

/// `systemctl --user is-active <unit>`; None when systemctl or the user manager is unavailable.
pub fn unit_state(unit: &str) -> Option<String> {
    let out = Command::new("systemctl").args(["--user", "is-active", unit]).stderr(Stdio::null()).output().ok()?;
    let s = String::from_utf8_lossy(&out.stdout).trim().to_string();
    (!s.is_empty()).then_some(s)
}

fn unit_busy(state: Option<&str>) -> bool {
    matches!(state, Some("active" | "activating" | "reloading" | "deactivating"))
}

pub(crate) fn log_path(inst: &Instance) -> PathBuf {
    let cfg = server::read_config(&inst.server_json()).ok();
    let dir = cfg.map(|c| c.log_dir).unwrap_or_else(|| "./logs".into());
    server::host_path(&inst.dir, &inst.prefix, &dir).join(server::LOG)
}

fn save_dir(inst: &Instance) -> PathBuf {
    let cfg = server::read_config(&inst.server_json()).ok();
    let dir = cfg.map(|c| c.save_dir).unwrap_or_else(|| "./savegame".into());
    server::host_path(&inst.dir, &inst.prefix, &dir)
}

#[cfg(unix)]
fn tail_file(path: &Path, lines: usize) -> String {
    let text = server::read_log(path).unwrap_or_default();
    let v: Vec<&str> = text.lines().collect();
    v[v.len().saturating_sub(lines)..].join("\n")
}

#[cfg(unix)]
enum Launch<'a> {
    Detached(&'a mut Child),
    Gate(&'a mut Child),
    Systemd(&'a str),
}

/// Only this gate's unreaped `kilnctl run` child. It handles SIGTERM even while waiting
/// for Wine to create the server process, when a prefix lookup would find nothing.
#[cfg(unix)]
fn stop_booting_copy(inst: &Instance, child: &mut Child) -> Result<()> {
    procs::signal(child.id(), libc::SIGTERM).context("signalling the server runner")?;
    let since = Instant::now();
    while child.try_wait()?.is_none() {
        if since.elapsed() >= inst.stop_timeout {
            bail!("runner pid {} is still running after {} s", child.id(), inst.stop_timeout.as_secs());
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    if let Some(pid) = procs::find_server(&inst.prefix) {
        bail!("server pid {pid} is still running in the copy's prefix");
    }
    Ok(())
}

#[cfg(unix)]
fn wait_ready(inst: &Instance, mut watch: LogWatch, timeout: Duration, mut launch: Launch, mut messages: Option<std::fs::File>) -> Result<()> {
    let t0 = Instant::now();
    let mut clock = kiln_manage::server::autocook::ReadyClock::new(t0);
    loop {
        // The foreground runner writes to its run log even after we leave. Forward only its cook lines, including
        // those from fast jobs which started and finished between polls. systemd already has them in the journal.
        if let Some(file) = messages.as_mut() {
            for line in BufReader::new(file).lines().map_while(Result::ok) {
                if line.starts_with("kilnctl: cooking mod ") || line.starts_with("kilnctl: preparing to cook ")
                    || line.starts_with("kilnctl: warning: could not cook ") {
                    eprintln!("{line}");
                }
            }
        }
        if watch.poll().is_some_and(|t| t.contains(server::READY)) {
            let pid = procs::find_server(&inst.prefix).map(|p| p.to_string()).unwrap_or_else(|| "?".into());
            println!("{} up after {:.0} s (pid {pid}, UDP {}): \"{}\" in {}", inst.name, t0.elapsed().as_secs_f64(),
                inst.query_port, server::READY, watch.path().display());
            return Ok(());
        }
        match &mut launch {
            Launch::Detached(child) | Launch::Gate(child) => {
                if let Some(st) = child.try_wait()? {
                    bail!("{} exited during start ({st}); last lines of {}:\n{}", inst.name, inst.run_log().display(), tail_file(&inst.run_log(), 15));
                }
            }
            Launch::Systemd(unit) => {
                if t0.elapsed() > Duration::from_secs(3) && !unit_busy(unit_state(unit).as_deref()) {
                    let reason = crate::run::last_stop(inst).map(|s| format!("; Kiln stopped the start: {} {}", s.reason, s.advice)).unwrap_or_default();
                    bail!("{unit} is {}{reason} (journalctl --user -u {unit})", unit_state(unit).unwrap_or_else(|| "unknown".into()));
                }
            }
        }
        let preparing = kiln_manage::server::autocook::status(&inst.dir).is_some_and(|s| {
            s.cooking() && match &launch {
                Launch::Detached(child) | Launch::Gate(child) => child.id() == s.pid,
                Launch::Systemd(_) => true,
            }
        });
        let cooking = preparing || procs::find_server(&inst.prefix)
            .and_then(|pid| kiln_manage::server::autocook::in_server(&inst.dir, pid)).is_some();
        let elapsed = clock.poll(Instant::now(), cooking);
        if kiln_manage::server::supervise::console_stop::asked() {
            // Never signal a pid read from a progress file. Only our unreaped child or the named unit can be stopped.
            if cooking {
                match launch {
                    Launch::Detached(child) | Launch::Gate(child) => stop_booting_copy(inst, child)?,
                    Launch::Systemd(unit) => util::run_status(Command::new("systemctl").args(["--user", "stop", unit]), "systemctl --user stop")?,
                }
                bail!("{} start canceled while preparing mods", inst.name);
            }
            bail!("stopped waiting for {}", inst.name);
        }
        if !cooking && elapsed >= timeout {
            if let Launch::Gate(child) = launch {
                let stop = match stop_booting_copy(inst, child) {
                    Ok(()) => "the gate copy was stopped".to_string(),
                    Err(e) => format!("stopping the gate copy failed: {e:#} (check kilnctl status {})", inst.name),
                };
                bail!("no \"{}\" in {} after {} s; {stop}", server::READY, watch.path().display(), timeout.as_secs());
            }
            bail!("no \"{}\" in {} after {} s; the server keeps running (kilnctl logs {})", server::READY,
                watch.path().display(), timeout.as_secs(), inst.name);
        }
        std::thread::sleep(Duration::from_millis(500));
    }
}

pub fn start(inst: &Instance, systemd: bool, timeout: Duration) -> Result<()> {
    start_with(inst, systemd, timeout, false)
}

pub fn start_gate(inst: &Instance, timeout: Duration) -> Result<()> {
    start_with(inst, false, timeout, true)
}

// Windows: kilnctl's instances are Wine servers on Linux (start/stop); a native Windows server runs in the launcher.
#[cfg(not(unix))]
fn start_with(_inst: &Instance, _systemd: bool, _timeout: Duration, _gate: bool) -> Result<()> {
    bail!("{}", util::UNIX_ONLY)
}

#[cfg(not(unix))]
pub fn stop(_inst: &Instance, _timeout: Option<Duration>) -> Result<Option<kiln_manage::server::save_proof::Saved>> {
    bail!("{}", util::UNIX_ONLY)
}

#[cfg(unix)]
fn start_with(inst: &Instance, systemd: bool, timeout: Duration, gate: bool) -> Result<()> {
    kiln_manage::proc::check_local_programs()?;
    if let Some(p) = procs::find_server(&inst.prefix) {
        if gate { bail!("{} is already running (pid {p})", inst.name); }
        println!("{} is already running (pid {p})", inst.name);
        return Ok(());
    }
    // (0.2.0-dev.32.15) data-only build packs: the index read before the start (a failure is one line; the start goes on)
    crate::buildpacks::before_start(inst);
    let unit = inst.unit();
    if systemd {
        let watch = LogWatch::new(log_path(inst));
        println!("systemctl --user start {unit}");
        util::run_status(Command::new("systemctl").args(["--user", "start", &unit]), "systemctl --user start")?;
        let _signals = kiln_manage::server::supervise::console_stop::while_waiting();
        return wait_ready(inst, watch, timeout, Launch::Systemd(&unit), None);
    }
    let checks = preflight::run(inst);
    if preflight::failed(&checks) {
        preflight::print(&checks);
        bail!("preflight failed; not starting {}", inst.name);
    }
    let watch = LogWatch::new(log_path(inst));
    let run_log = inst.run_log();
    std::fs::create_dir_all(run_log.parent().context("run log folder")?)?;
    if run_log.metadata().is_ok_and(|m| m.len() > 8 << 20) {
        std::fs::rename(&run_log, util::with_suffix(&run_log, ".old"))?; // one generation is enough
    }
    let mut log = std::fs::OpenOptions::new().create(true).append(true).open(&run_log)?;
    writeln!(log, "---- kilnctl start {} at {}", inst.name, fmt_utc(SystemTime::now()))?;
    let mut cmd = Command::new(std::env::current_exe()?);
    cmd.args(["run", &inst.name]).stdin(Stdio::null()).stdout(log.try_clone()?).stderr(log);
    // SAFETY: setsid is async-signal-safe; the runner gets its own session, away from this terminal.
    unsafe {
        cmd.pre_exec(|| {
            if libc::setsid() < 0 {
                return Err(std::io::Error::last_os_error());
            }
            Ok(())
        });
    }
    let messages = std::fs::File::open(&run_log).and_then(|mut f| {
        use std::io::{Seek, SeekFrom};
        f.seek(SeekFrom::End(0))?;
        Ok(f)
    }).ok();
    let _signals = kiln_manage::server::supervise::console_stop::while_waiting();
    let mut child = cmd.spawn().context("starting kilnctl run")?;
    println!("started kilnctl run {} (pid {}, output {}); waiting for the world", inst.name, child.id(), run_log.display());
    wait_ready(inst, watch, timeout, if gate { Launch::Gate(&mut child) } else { Launch::Detached(&mut child) }, messages)
}

#[cfg(unix)]
fn report_save(inst: &Instance, before: Option<SystemTime>) {
    let dir = save_dir(inst);
    match server::newest_file(&dir) {
        Some((f, t, len)) if before.is_none_or(|b| t > b) => {
            println!("save written: {} ({}, {})", f.display(), human_size(len), fmt_utc(t))
        }
        Some((f, t, _)) => println!("warning: no save written during the stop (newest {} from {})", f.display(), fmt_utc(t)),
        None => println!("warning: no save in {}", dir.display()),
    }
}

/// Ok(Some): the world was saved, then the game hung while shutting down and was ended (kiln_manage::server::save_proof).
#[cfg(unix)]
pub fn stop(inst: &Instance, timeout: Option<Duration>) -> Result<Option<kiln_manage::server::save_proof::Saved>> {
    use kiln_manage::server::save_proof::{self, End, Watch};
    // `kilnctl run` may have been the first to end it
    let ended_by_run = || save_proof::read_note(&inst.run_log(), &log_path(inst)).map(|n| n.save);
    let timeout = timeout.unwrap_or(inst.stop_timeout);
    let unit = inst.unit();
    let before = server::newest_file(&save_dir(inst)).map(|(_, t, _)| t);
    let t0 = Instant::now();
    if unit_busy(unit_state(&unit).as_deref()) {
        // Through systemd, so the unit ends cleanly and Restart=on-failure does not bring the server back.
        println!("{} runs under systemd: systemctl --user stop {unit}", inst.name);
        util::run_status(Command::new("systemctl").args(["--user", "stop", &unit]), "systemctl --user stop")?;
        println!("{} stopped after {:.1} s ({unit}: {})", inst.name, t0.elapsed().as_secs_f64(),
            unit_state(&unit).unwrap_or_else(|| "?".into()));
        if let Some(save) = ended_by_run() {
            println!("{}: {}", inst.name, save.hung_text());
            return Ok(Some(save));
        }
        report_save(inst, before);
        return Ok(None);
    }
    kiln_manage::proc::check_local_programs()?;
    let Some(pid) = procs::find_server(&inst.prefix) else {
        println!("{} is not running", inst.name);
        return Ok(None);
    };
    let run_id = procs::env_value(pid, "KILN_RUN_ID");
    let runner = wine::resolve(&inst.wine, &util::home())?;
    let mut watch = Watch::new(&inst.dir, save_dir(inst), log_path(inst));
    procs::signal(pid, libc::SIGINT).with_context(|| format!("SIGINT to pid {pid}"))?;
    println!("SIGINT -> pid {pid}; waiting up to {} s for the save", timeout.as_secs());
    let hung = match save_proof::wait_end(pid, &|| procs::alive(pid), &mut watch, timeout) {
        End::Itself => ended_by_run(),
        End::Hung(save) | End::Late(Some(save)) => {
            save_proof::write_note(&inst.run_log(), &save);
            let _ = procs::signal(pid, libc::SIGKILL);
            Some(save)
        }
        End::Late(None) => {
            let _ = procs::signal(pid, libc::SIGKILL);
            let _ = runner.wineserver(inst).arg("-k").status();
            bail!("{} still running after {} s: killed (SIGKILL, wineserver -k); the save may be incomplete", inst.name, timeout.as_secs());
        }
    };
    let exited = t0.elapsed();
    let waited = wineserver_wait(&runner, inst, Duration::from_secs(30));
    if let Some(save) = hung {
        if let Some(id) = run_id {
            procs::end_wine_leftovers(&inst.prefix, &id);
        }
        println!("{} stopped after {:.1} s: {}", inst.name, t0.elapsed().as_secs_f64(), save.hung_text());
        return Ok(Some(save));
    }
    waited?;
    println!("{} stopped: server exited after {:.1} s, wineserver gone after {:.1} s", inst.name, exited.as_secs_f64(), t0.elapsed().as_secs_f64());
    report_save(inst, before);
    Ok(None)
}

pub fn status(inst: &Instance) -> Result<i32> {
    let pid = procs::find_server(&inst.prefix);
    let unknown = pid.is_none() && kiln_manage::proc::local_programs().is_err();
    if pid.is_none() && let Some(n) = kiln_manage::server::save_proof::read_note(&inst.run_log(), &log_path(inst)) {
        println!("Last stop: {}", n.text());
    }
    if pid.is_none() && let Some(stop) = crate::run::last_stop(inst) {
        println!("Last start stopped by Kiln: {}\n{}", stop.reason, stop.advice);
    }
    println!("instance  {} ({})", inst.name, inst.file.display());
    let build = steam::buildid(&inst.dir).map(|b| format!(", build {b}")).unwrap_or_default();
    let installed = if inst.exe().exists() { "installed" } else { "NOT INSTALLED" };
    println!("dir       {} ({installed}{build})", inst.dir.display());
    let pfx = if preflight::prefix_check(&inst.prefix).is_ok() { "ok" } else { "missing or incomplete" };
    println!("prefix    {} ({pfx})", inst.prefix.display());
    match wine::resolve(&inst.wine, &util::home()) {
        Ok(r) => println!("wine      {} -> {} ({})", inst.wine.to_config(), r.wine.display(), r.version().unwrap_or_else(|| "?".into())),
        Err(e) => println!("wine      {}: {e:#}", inst.wine.to_config()),
    }
    let log = log_path(inst);
    let state = server::read_log(&log).and_then(|t| server::last_state(&t));
    match pid {
        Some(p) => {
            let up = procs::uptime(p).map(human_duration).unwrap_or_else(|| "?".into());
            let bound = if procs::udp_inodes(inst.query_port).is_empty() { "not bound yet" } else { "bound" };
            println!("server    running, pid {p}, up {up}, world {}, UDP {} {bound}", state.unwrap_or_else(|| "?".into()), inst.query_port);
            println!("sync      {}", kiln_manage::wine_sync::running(p).text());
        }
        None if unknown => println!("server    unknown (Kiln cannot check running programs)"),
        None => println!("server    stopped (UDP {}){}", inst.query_port, state.map(|s| format!(", last world state {s}")).unwrap_or_default()),
    }
    if let Some(s) = unit_state(&inst.unit()) {
        println!("systemd   {}: {s}", inst.unit());
    }
    let kl = kiln::kiln_dir(inst).join("logs/kiln.log");
    if kiln::is_deployed(inst) {
        let policy = std::fs::read_to_string(kiln::kiln_dir(inst).join("kiln.json"))
            .map(|text| kiln_manage::config::build_policy(&text, "server"))
            .unwrap_or_default().as_str();
        let text = server::read_log(&kl).unwrap_or_default();
        let build = text.lines().rev().find(|l| l.contains("[kiln] build ")).map(|l| l.trim().to_string());
        let booted = if text.contains("boot complete") { "boot complete" } else { "no boot in kiln.log yet" };
        println!("kiln      deployed, policy {policy}, {booted}{}", build.map(|l| format!("; {l}")).unwrap_or_default());
        // what a reload, a runtime pass or a live edit left waiting for a restart (registry.json's RestartRequired rows)
        match kiln_manage::registry_restart::read(&inst.dir) {
            Ok(Some(w)) => println!("registry  {}{}", kiln_manage::registry_restart::summary(&w, 5),
                if w.total > 0 { format!(" ({} has each reason)", kiln_manage::registry_restart::REPORT_REL) } else { String::new() }),
            Ok(None) => println!("registry  no {} yet", kiln_manage::registry_restart::REPORT_REL),
            Err(e) => println!("registry  {}", e.message),
        }
        // the Gate (0.2.0-dev.32): holds, old-SDK layers below new ones, drifted values (kilnctl gate status has the rest)
        if let Some(line) = crate::gate_report::read(&inst.dir).ok().as_ref().and_then(crate::gate_report::status_line) {
            println!("gate      {line}");
        }
    } else {
        println!("kiln      not deployed");
    }
    match server::newest_file(&save_dir(inst)) {
        Some((f, t, len)) => println!("save      {} ({}, {})", f.display(), human_size(len), fmt_utc(t)),
        None => println!("save      none yet"),
    }
    let backups = backups(inst);
    match backups.last() {
        Some(b) => println!("backups   {} in {}, newest {}", backups.len(), inst.backup_dir.display(),
            b.file_name().unwrap_or_default().to_string_lossy()),
        None => println!("backups   none ({})", inst.backup_dir.display()),
    }
    println!("logs      {}", log.display());
    Ok(if unknown { 4 } else if pid.is_some() { 0 } else { 3 })
}

pub fn logs(inst: &Instance, lines: usize, follow: bool, kiln_log: bool, run_log: bool) -> Result<()> {
    let path = if kiln_log {
        kiln::kiln_dir(inst).join("logs/kiln.log")
    } else if run_log {
        inst.run_log()
    } else {
        log_path(inst)
    };
    if !path.exists() && !follow {
        bail!("{} does not exist yet", path.display());
    }
    let mut cmd = Command::new("tail");
    cmd.arg("-n").arg(lines.to_string());
    if follow {
        cmd.arg("-F");
    }
    let mut child = cmd.arg(&path).stdout(Stdio::piped()).spawn().context("starting tail")?;
    let out = child.stdout.take().context("tail stdout")?;
    let mut stdout = std::io::stdout().lock();
    for line in BufReader::new(out).split(b'\n') {
        let line = line?;
        let line = String::from_utf8_lossy(&line);
        if writeln!(stdout, "{}", line.trim_end_matches('\r')).is_err() {
            break; // reader went away
        }
        if follow {
            stdout.flush().ok();
        }
    }
    let _ = child.kill();
    let _ = child.wait();
    Ok(())
}

fn backups(inst: &Instance) -> Vec<PathBuf> {
    let prefix = format!("{}-savegame-", inst.name);
    let mut v: Vec<PathBuf> = std::fs::read_dir(&inst.backup_dir)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().starts_with(&prefix))
        .map(|e| e.path())
        .collect();
    v.sort();
    v
}

/// A backup or update cannot use the status screen's fallback for a broken configuration.
fn checked_save_dir(inst: &Instance) -> Result<PathBuf> {
    Ok(kiln_manage::server::run::save_dir(&kiln_manage::server::instance::from_kilnctl(inst))?)
}

/// `<backup_dir>/<name>-savegame-<UTC stamp>.tar.gz`: the save folder, then Kiln's persistent data (`kiln/data`:
/// the per-world sidecars of kiln.saves and kiln.spawn, and the mods' data folders).
///
/// Order matters for consistency with a running server: kiln.saves writes a world save's mod-data generation
/// (`kiln/data/worlds/<id>/manifests/<rev>*.json`) before the game writes the world file, and keeps the newest 30
/// generations, so the sidecars read after the world file always contain the generation of the world file in the
/// archive. Restore with the server stopped: `tar -xzf <backup> -C <dir>`.
pub fn backup(inst: &Instance) -> Result<PathBuf> {
    backup_with(inst, true)
}

/// `needs_save` false: the backup before an update. A server whose save folder holds no save yet is updated too.
fn backup_with(inst: &Instance, needs_save: bool) -> Result<PathBuf> {
    // one with another prefix too (a host's panel started it): a restore is never taken back under a running server
    let stopped = || {
        kiln_manage::proc::check_local_programs()?;
        if let Some(p) = procs::find_server(&inst.prefix).or_else(|| procs::servers_in_dir(&inst.dir).into_iter().next()) {
            return Err(kiln_manage::Error::new(
                kiln_manage::ErrorCode::Conflict,
                format!("{} is running (pid {p})", inst.name),
            ));
        }
        Ok(())
    };
    let running = procs::find_server(&inst.prefix).or_else(|| procs::servers_in_dir(&inst.dir).into_iter().next());
    if running.is_none() {
        match kiln_manage::server::backup::settle_restore_checked(&inst.dir, &inst.backup_dir, &inst.name, &stopped) {
            Ok(Some(line)) => println!("note: {line}"),
            Ok(None) => {}
            Err(e) if e.code == kiln_manage::ErrorCode::Conflict && stopped().is_err() => {}
            Err(e) => return Err(e.into()),
        }
    }
    let save = checked_save_dir(inst)?;
    if !save.is_dir() {
        bail!("no savegame folder yet ({})", save.display());
    }
    let running_now = procs::find_server(&inst.prefix).or_else(|| procs::servers_in_dir(&inst.dir).into_iter().next());
    if let Some(p) = running_now {
        println!("note: {} is running (pid {p}); a save the game is writing right now is retried", inst.name);
    }
    std::fs::create_dir_all(&inst.backup_dir)?;
    // no restore, reset or settling of a cut restore moves the world while it is read; a start is not refused
    let _world = kiln_manage::saves::server_backup_lock(&inst.backup_dir, &inst.name)?;
    let stamp = util::stamp(SystemTime::now());
    let mut file = inst.backup_dir.join(format!("{}-savegame-{stamp}.tar.gz", inst.name));
    let mut n = 1;
    while file.exists() {
        file = inst.backup_dir.join(format!("{}-savegame-{stamp}-{n}.tar.gz", inst.name));
        n += 1;
    }
    let with_data = kiln::kiln_dir(inst).join(KILN_DATA).is_dir();
    let args = backup_args(&file, &save, &inst.dir, with_data)?;
    for attempt in 1..=3 {
        let journal = kiln_manage::saves::transient_state(&inst.dir);
        let st = Command::new("tar").args(&args).status().context("running tar")?;
        match st.code() {
            Some(0) => {
                if with_data && (journal.is_none() || kiln_manage::saves::transient_state(&inst.dir) != journal) {
                    if attempt < 3 {
                        println!("Kiln's journal of temporary blocks was rewritten during the backup; retrying");
                        std::thread::sleep(Duration::from_secs(2));
                        continue;
                    }
                    println!("note: {}", kiln_manage::saves::TRANSIENT_KEPT_CHANGING);
                }
                kiln_manage::server::backup::check_tarball(&kiln_manage::server::instance::from_kilnctl(inst), &save, &file, needs_save)
                    .inspect_err(|_| { let _ = std::fs::remove_file(&file); })?;
                kiln_manage::saves::flush_backup(&file)?;
                let len = file.metadata().map(|m| m.len()).unwrap_or(0);
                let what = if with_data { "savegame + kiln/data" } else { "savegame" };
                println!("backup {} ({}, {what})", file.display(), human_size(len));
                return Ok(file);
            }
            // GNU tar: 1 = a file changed while it was read (the game or Kiln saved meanwhile)
            Some(1) if attempt < 3 => {
                println!("the save changed during the backup; retrying");
                std::thread::sleep(Duration::from_secs(2));
            }
            _ => {
                let _ = std::fs::remove_file(&file);
                bail!("tar failed ({st})");
            }
        }
    }
    let _ = std::fs::remove_file(&file);
    bail!("the save kept changing during the backup")
}

/// Kiln's persistent data, relative to the kiln folder.
const KILN_DATA: &str = "data";

/// tar arguments of a backup: the save folder first, then `kiln/data` (relative to the instance folder) without
/// in-flight temp files of kiln.saves' atomic writes.
fn backup_args(file: &Path, save: &Path, inst_dir: &Path, with_data: bool) -> Result<Vec<std::ffi::OsString>> {
    let parent = save.parent().context("savegame folder has no parent")?;
    let base = save.file_name().context("savegame folder name")?;
    let mut a: Vec<std::ffi::OsString> = vec![
        "-czf".into(),
        file.into(),
        "--exclude=*.tmp-*".into(),
        "--exclude=*.before-restore-*".into(),
    ];
    // tar stores a link as the link, which would leave the world out: followed when one of the two folders is one (as
    // kiln-manage's server/backup.rs does)
    if kiln_manage::util::is_link(save) || kiln_manage::util::is_link(&inst_dir.join("kiln").join(KILN_DATA)) {
        a.push("-h".into());
    }
    a.extend(["-C".into(), parent.into(), base.into()]);
    if with_data {
        a.extend(["-C".into(), inst_dir.into(), Path::new("kiln").join(KILN_DATA).into()]);
    }
    Ok(a)
}

pub struct UpdateArgs {
    pub no_start: bool,
    pub timeout: Duration,
    /// No stop, backup, SteamCMD or start: port and gate as if `new_exe` (default: the instance's exe) had just been
    /// installed. Never writes a verified record.
    pub dry_run: bool,
    pub new_exe: Option<PathBuf>,
    pub old_exe: Option<PathBuf>,
    pub no_port: bool,
    pub flow: FlowArgs,
}

/// What `port` / `update` do after the symbols are ported.
#[derive(Clone)]
pub struct FlowArgs {
    pub gate: bool,
    pub mark: bool,
    pub defs: Option<PathBuf>,
    pub gate_opts: gate::GateOpts,
}

pub fn update(inst: &Instance, a: UpdateArgs) -> Result<()> {
    if a.dry_run {
        let new = match &a.new_exe {
            Some(p) => absolute(p)?,
            None => inst.exe(),
        };
        println!("== dry run: no stop, backup, steamcmd or start; treating {} as the updated exe", new.display());
        let sha = util::sha256(&new)?;
        let report = kiln::sigdb_check(inst, &new);
        print_sigdb(&report);
        if kiln::verified(inst, &sha) == Some(true) {
            println!("verified  {sha} already has a verified record; nothing to port");
            return Ok(());
        }
        if a.no_port {
            return Ok(());
        }
        let mut flow = a.flow.clone();
        flow.mark = false;
        port_flow(inst, a.old_exe.clone(), &new, &flow, true)?;
        return Ok(());
    }
    kiln_manage::proc::check_local_programs()?;
    let was_running = procs::find_server(&inst.prefix).is_some();
    let state = unit_state(&inst.unit());
    let via_systemd = unit_busy(state.as_deref());
    // Finish a pending stop before touching files, but respect the host's request to stay down.
    let restart = (was_running || via_systemd) && state.as_deref() != Some("deactivating") && !a.no_start;
    // A config that names no usable save folder refuses the backup and the start: say so while the server still runs.
    checked_save_dir(inst)?;
    if was_running || via_systemd {
        println!("== stop");
        stop(inst, None)?;
    }
    // Only before SteamCMD writes, or after proving the installed build is unchanged.
    let failed = |what: &str, e: anyhow::Error| -> anyhow::Error {
        if restart {
            println!("== start again: {what} failed");
            after_failure(what, e, || start(inst, via_systemd, a.timeout))
        } else {
            e
        }
    };
    println!("== backup");
    // A restore cut short right after moving savegame aside leaves save_dir missing: settle it first so the update
    // backs up the real world rather than skipping the backup.
    let stopped = || {
        kiln_manage::proc::check_local_programs()?;
        if let Some(p) = procs::find_server(&inst.prefix).or_else(|| procs::servers_in_dir(&inst.dir).into_iter().next()) {
            return Err(kiln_manage::Error::new(
                kiln_manage::ErrorCode::Conflict,
                format!("{} is running (pid {p})", inst.name),
            ));
        }
        Ok(())
    };
    if stopped().is_ok() {
        let _held = crate::lock::hold().map_err(|e| failed("the backup", e))?;
        if let Some(line) = kiln_manage::server::backup::settle_restore_checked(&inst.dir, &inst.backup_dir, &inst.name, &stopped)
            .map_err(|e| failed("the backup", e.into()))?
        {
            println!("note: {line}");
        }
    }
    // the one step of an update that may use the launcher's data root (a backup_dir inside it): the lock for that step
    let backup = if checked_save_dir(inst).map_err(|e| failed("the backup", e))?.is_dir() {
        Some({
            let _held = crate::lock::hold().map_err(|e| failed("the backup", e))?;
            backup_with(inst, false).map_err(|e| failed("the backup", e))?
        })
    } else {
        println!("no savegame yet; nothing to back up");
        None
    };
    let old_build = steam::buildid(&inst.dir);
    let old_sha = util::sha256(&inst.exe()).ok();
    // the port after the update needs the old exe: keep it while it is still there
    let cached_old = sigport::remember_verified_exe(inst);
    if let Some(p) = &cached_old {
        println!("exe cache {}", p.display());
    }
    println!("== steamcmd");
    let before = installed_files(&inst.dir);
    let incomplete = |what: &str, e: anyhow::Error| {
        let saved = backup.as_ref().map(|p| format!(" Backup: {}.", p.display())).unwrap_or_default();
        anyhow::anyhow!("{what} failed: {e:#}\nThe game files changed or could not be checked. The update may be incomplete. \
                         The server stays stopped.{saved} Run `kilnctl update {}` again before starting it.", inst.name)
    };
    if let Err(e) = steam::app_update(&inst.dir) {
        if before.is_some() && before == installed_files(&inst.dir) && old_sha.is_some() && old_sha == util::sha256(&inst.exe()).ok() {
            return Err(failed("steamcmd's update", e));
        }
        return Err(incomplete("steamcmd's update", e));
    }
    let new_build = steam::buildid(&inst.dir);
    let new_sha = util::sha256(&inst.exe()).map_err(|e| incomplete("reading the updated server exe", e))?;
    println!("== Kiln on the new build");
    let report = kiln::sigdb_check(inst, &inst.exe());
    let mut verified = kiln::verified(inst, &new_sha);
    let changed = old_sha.as_deref() != Some(new_sha.as_str());
    let deployed = kiln::is_deployed(inst);
    let mut outcome = None;
    if deployed && verified != Some(true) && !a.no_port {
        println!("== sigport: no verified record for {new_sha}");
        match port_flow(inst, a.old_exe.clone().or(cached_old), &inst.exe(), &a.flow, false) {
            Ok(o) => outcome = Some(o),
            Err(e) => println!("sigport   failed: {e:#}"),
        }
        verified = kiln::verified(inst, &new_sha);
    }
    if deployed && outcome.is_none() && !regproof::record_verified(&kiln::kiln_dir(inst), "server", &new_sha)
        && inst.kiln.source.join("regmap/common").is_dir() {
        println!("registry  no verified regmap record for {}: every registry field is refused on this build until \
                  `kilnctl regproof {} --mark` proves it (after a lab run with the registry proof producer)", &new_sha[..12], inst.name);
    }
    println!("== summary for {}", inst.name);
    let b = |o: &Option<String>| o.clone().unwrap_or_else(|| "?".into());
    println!("build     {} -> {} ({}), exe sha256 {}", b(&old_build), b(&new_build), if changed { "CHANGED" } else { "unchanged" }, new_sha);
    print_sigdb(&report);
    if deployed {
        println!("verified  {}", kiln::policy_note(inst.kiln.policy, verified));
    } else {
        println!("kiln      not deployed in this instance (the check used {})", inst.kiln.source.join("sigdb/symbols/server.json").display());
    }
    if let Some(o) = &outcome {
        println!("sigport   {}", o.summary);
    }
    if let Some(b) = backup {
        println!("backup    {}", b.display());
    }
    if restart {
        println!("== start");
        start(inst, via_systemd, a.timeout)?;
    }
    Ok(())
}

/// SteamCMD can replace the archive or a DLL before the exe. Compare every top-level file, including
/// additions and removals. FileKey includes inode and change time even when Steam restores the mtime.
fn installed_files(dir: &Path) -> Option<std::collections::BTreeMap<std::ffi::OsString, kiln_manage::filecache::FileKey>> {
    let mut files = std::collections::BTreeMap::new();
    for entry in std::fs::read_dir(dir).ok()? {
        let entry = entry.ok()?;
        let kind = entry.file_type().ok()?;
        if kind.is_dir() { continue; }
        if !kind.is_file() { return None; }
        let file = std::fs::File::open(entry.path()).ok()?;
        let key = kiln_manage::filecache::FileKey::from_metadata(&file.metadata().ok()?)?;
        files.insert(entry.file_name(), key);
    }
    (files.contains_key(std::ffi::OsStr::new(server::EXE)) && files.contains_key(std::ffi::OsStr::new("enshrouded_server.kfc")))
        .then_some(files)
}

/// Keep the original failure first. A start timeout can leave the server running.
fn after_failure(what: &str, err: anyhow::Error, restart: impl FnOnce() -> Result<()>) -> anyhow::Error {
    match restart() {
        Ok(()) => err.context(format!("{what} failed; the server was started again and runs the build it had before")),
        Err(e) => anyhow::anyhow!("{what} failed: {err:#}\nStarting the server again failed too: {e:#}"),
    }
}

fn print_sigdb(report: &Result<kiln::SigdbReport>) {
    match report {
        Ok(r) => {
            println!("sigdb     {}/{} symbols, {}/{} constants resolve ({})", r.symbols_ok, r.symbols, r.constants_ok, r.constants, r.json.display());
            for f in &r.failed {
                println!("          FAIL {f}");
            }
            let off = r.off();
            let on: Vec<&str> = r.features.iter().filter(|(_, v)| **v).map(|(n, _)| n.as_str()).collect();
            println!("features  on: {}", if on.is_empty() { "none".into() } else { on.join(", ") });
            println!("features  OFF: {}", if off.is_empty() { "none".into() } else { off.join(", ") });
        }
        Err(e) => println!("sigdb     check failed: {e:#}"),
    }
}

pub struct FlowOutcome {
    pub marked: Option<PathBuf>,
    pub summary: String,
}

/// sigport port (old -> new) -> lab gate -> mark verified. Marks only when the port is complete, the deployed
/// definitions need no change (the instance runs them as they are) and the gate is green; otherwise it writes what a
/// human has to do next to the port's output (NEXT.txt). `dry` only says what it would mark.
pub fn port_flow(inst: &Instance, old: Option<PathBuf>, new: &Path, f: &FlowArgs, dry: bool) -> Result<FlowOutcome> {
    let new_sha = util::sha256(new)?;
    let old = match old {
        Some(p) => absolute(&p)?,
        None => sigport::baseline_exe(inst, &new_sha).map(|(p, _)| p).with_context(|| {
            format!("no cached exe with a verified record in {} (kilnctl caches the exe of a verified build before \
                     an update, and on kilnctl port/gate); pass --old <exe>", sigport::cache_dir().display())
        })?,
    };
    let defs = match &f.defs {
        Some(p) => absolute(p)?,
        None => sigport::defs(inst),
    };
    let out = util::state_dir().join("sigport").join(&inst.name)
        .join(format!("{}-{}", &new_sha[..12], util::stamp(SystemTime::now())));
    let rep = sigport::port(inst, &old, new, &defs, &out)?;
    rep.print();
    let mut next = Vec::new();
    let mut gate_res = None;
    if f.gate {
        let mut o = f.gate_opts.clone();
        o.record = Some(rep.record());
        o.sigdb_tree = (!rep.defs_unchanged).then(|| rep.tree());
        o.exe = (util::clean(new) != util::clean(&inst.exe())).then(|| new.to_path_buf());
        match gate::run(inst, &o) {
            Ok(r) => gate_res = Some(r),
            Err(e) => next.push(format!("the gate failed to run: {e:#}")),
        }
    } else {
        next.push("no gate run (--no-gate): boot a lab with policy any and the self tests before marking".into());
    }
    let green = gate_res.as_ref().is_some_and(|r| r.green);
    if !rep.complete {
        if rep.markable() {
            next.push(format!("verified-with-holds candidate: {} features remain off; report.json lists each reason; \
                               only a green gate and unchanged deployed definitions permit marking", rep.holds.len()));
        } else {
            next.push(incomplete_reason(&rep));
        }
    }
    next.extend(next_for_sigs(&rep));
    next.extend(must_port_warnings(&rep));
    if !rep.defs_unchanged {
        next.push(format!("the definitions need changes: review and apply {} to the Kiln tree (git apply), redeploy \
                           (kilnctl deploy {}), then run kilnctl port {} --mark", rep.patch().display(), inst.name, inst.name));
    }
    if let Some(r) = &gate_res {
        if !r.green {
            next.push(format!("gate RED: {}", r.reasons.join("; ")));
        }
    }
    let ok = green && rep.markable() && rep.defs_unchanged;
    let mut marked = None;
    let summary;
    if ok && f.mark && !dry {
        let r = gate_res.as_ref().expect("green implies a gate result");
        let note = format!("verified by kilnctl {} ({}): sigport port from {} ({}/{} symbols, {}/{} constants), gate green: {}",
            if dry { "dry run" } else { "update/port" }, util::fmt_utc(SystemTime::now()),
            util::sha256(&old).map(|s| s[..12].to_string()).unwrap_or_default(),
            rep.symbols.0, rep.symbols.1, rep.constants.0, rep.constants.1,
            r.tests.iter().map(|(t, x)| format!("{t} {}/{}", x.pass, x.pass + x.fail)).collect::<Vec<_>>().join(", "));
        let p = sigport::mark_verified(inst, &rep, &note)?;
        // the new build's green run (and its capability table) is the next update's baseline
        gate::record_baseline(inst, r)?;
        println!("verified  wrote {} (a copy for the repository: {})", p.display(),
            rep.out.join(format!("verified-{new_sha}.json")).display());
        marked = Some(p);
        summary = format!("marked verified ({})", rep.out.display());
    } else if ok {
        summary = format!("ready to mark verified ({}); {}", rep.out.display(),
            if dry { "dry run: not written" } else { "pass --mark to write the record" });
        println!("verified  {summary}");
    } else {
        summary = format!("left for a human: {}", rep.out.join("NEXT.txt").display());
        println!("verified  not marked; {summary}");
        for n in &next {
            println!("          - {n}");
        }
    }
    // the registry proof (registry P2) after the build record: its evidence is the lab the gate just ran, so it needs a
    // green gate; its regmap record is marked only when the build record was, and only when every step of it is green
    // (otherwise every registry field stays refused on the new build)
    if green {
        let (reg, reg_next) = regproof::flow(inst, new, marked.is_some(), dry);
        println!("registry  {reg}");
        next.extend(reg_next);
    } else {
        println!("registry  skipped: no green lab gate on this build (the gate's lab run is the registry proof's evidence)");
        next.push("registry proof skipped (no green gate): every registry field stays refused on this build".into());
    }
    let text = format!("kilnctl port flow for {} ({})\nold {}\nnew {} ({new_sha})\ndefs {}\nresult: {summary}\n\n{}\n",
        inst.name, util::fmt_utc(SystemTime::now()), old.display(), new.display(), defs.display(),
        if next.is_empty() { "nothing left to do".to_string() } else { next.iter().map(|n| format!("- {n}")).collect::<Vec<_>>().join("\n") });
    std::fs::write(rep.out.join("NEXT.txt"), text)?;
    Ok(FlowOutcome { marked, summary })
}

/// NEXT.txt's line for an incomplete port: the names below the confidence, the lost ones, and each must-port name the
/// port could not take to the new exe (tools/sigport/must_port.json), which alone makes a port incomplete.
pub fn incomplete_reason(rep: &sigport::PortReport) -> String {
    let mut s = format!("the port is incomplete: low confidence {:?}, lost {:?} (see {})", rep.low, rep.lost,
        rep.out.join("report.txt").display());
    for l in &rep.must_port {
        s.push_str("; ");
        s.push_str(l);
    }
    s
}

/// NEXT.txt lines for warn-level must-port names the port could not take to the new exe (tools/sigport/must_port.json):
/// they do not stop a mark, but a human should port them.
pub fn must_port_warnings(rep: &sigport::PortReport) -> Vec<String> {
    rep.must_port_warn.iter()
        .map(|l| format!("warning: {l}; the build can still be marked verified, but port the name (tools/sigport/port.py)"))
        .collect()
}

/// NEXT.txt lines for the port's descriptor reviews. They do not stop a mark. A review can also flag changed code
/// whose descriptor still matches; only a refused descriptor's sig/<symbol> row is turned off by the core.
pub fn next_for_sigs(rep: &sigport::PortReport) -> Vec<String> {
    rep.sig_review.iter()
        .map(|l| format!("{l}; review the descriptor before using typed hooks or calls; only refused descriptors are disabled automatically (docs/kiln/sigport.md)"))
        .collect()
}

pub fn port_cmd(inst: &Instance, old: Option<PathBuf>, new: Option<PathBuf>, f: &FlowArgs) -> Result<i32> {
    if let Some(p) = sigport::remember_verified_exe(inst) {
        println!("exe cache {}", p.display());
    }
    let new = match new {
        Some(p) => absolute(&p)?,
        None => inst.exe(),
    };
    let o = port_flow(inst, old, &new, f, false)?;
    Ok(if o.marked.is_some() || o.summary.starts_with("ready") { 0 } else { 1 })
}

/// Boots the gate copy on the instance as it is; `baseline` records the result as the instance's baseline (only on a
/// verified build).
pub fn gate_cmd(inst: &Instance, o: &gate::GateOpts, baseline: bool) -> Result<i32> {
    let sha = util::sha256(&inst.exe())?;
    if let Some(p) = sigport::remember_verified_exe(inst) {
        println!("exe cache {}", p.display());
    }
    if baseline && kiln::verified(inst, &sha) != Some(true) {
        bail!("{sha} has no verified record in {}: a baseline must come from a verified build", inst.name);
    }
    let mut r = gate::run(inst, o)?;
    if baseline {
        if let Some(why) = gate::baseline_refusal(&r) {
            bail!("not recorded as baseline: {why}");
        }
        r.green = true;
        r.reasons.clear();
        gate::record_baseline(inst, &r)?;
        println!("gate: baseline recorded: {}", gate::baseline_path(inst).display());
        if r.capabilities_file.is_none() {
            println!("gate: note: the copy wrote no {}; later gates cannot compare capabilities with this baseline", crate::capsweep::CAPS_REL);
        }
        return Ok(0);
    }
    Ok(if r.green { 0 } else { 1 })
}

pub fn list() -> Result<()> {
    let names = config::list();
    if names.is_empty() {
        println!("no instances in {} (kilnctl init <name> --dir <dir>)", config::instances_dir().display());
    }
    for n in names {
        match config::load(&n) {
            Ok(i) => {
                let st = match procs::find_server(&i.prefix) {
                    Some(p) => format!("running (pid {p})"),
                    None if kiln_manage::proc::local_programs().is_err() => "unknown".into(),
                    None => "stopped".into(),
                };
                println!("{:<20} UDP {:<5}  {:<20} {}", n, i.query_port, st, i.dir.display());
            }
            Err(e) => println!("{n:<20} invalid: {e:#}"),
        }
    }
    Ok(())
}


// Unix: kilnctl's Wine instances (Unix paths, tar, /proc); on Windows kilnctl only bundles, installs and administers.
#[cfg(all(test, unix))]
mod tests {
    use super::*;

    #[test]
    fn review_backup_checks_the_config_even_without_a_port() {
        let root = std::env::temp_dir().join(format!("kilnctl-backup-config-{}", kiln_manage::util::uuid_v4().unwrap()));
        let server = root.join("server");
        let inst = config::parse("backup-config", &root.join("instance.toml"), &format!("dir = {:?}\nwine = \"system\"\n",
            server.to_str().unwrap()), &root).unwrap();
        std::fs::create_dir_all(server.join("savegame")).unwrap();
        std::fs::write(server.join("savegame/old"), "old").unwrap();
        std::fs::write(inst.server_json(), b"{").unwrap();
        assert!(backup(&inst).is_err());
        assert!(backup_with(&inst, false).is_err());
        std::fs::write(inst.server_json(), br#"{"saveDirectory":"./new"}"#).unwrap();
        std::fs::create_dir_all(server.join("new")).unwrap();
        assert!(backup(&inst).is_err());
        // An update can keep the empty folder. It must still use the configured one.
        let safety = backup_with(&inst, false).unwrap();
        let out = Command::new("tar").arg("-tzf").arg(safety).output().unwrap();
        assert!(out.status.success());
        assert_eq!(String::from_utf8_lossy(&out.stdout).trim(), "new/");
        std::fs::write(server.join("new/world"), "current").unwrap();
        let tar = backup(&inst).unwrap();
        let out = Command::new("tar").arg("-tzf").arg(tar).output().unwrap();
        assert!(String::from_utf8_lossy(&out.stdout).contains("new/world"));
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A host's panel starts the server's exe itself, with a prefix of its own, after a launcher's restore was cut short:
    /// `kilnctl backup` (a cron job) must not exchange the save folder under it.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_backup_takes_no_cut_restore_back_under_a_running_server() {
        let root = std::env::temp_dir().join(format!("kilnctl-backup-running-{}", std::process::id()));
        let (server, aside) = (root.join("server"), root.join("backups/before-restore-20261224T000000Z"));
        let _ = std::fs::remove_dir_all(&root);
        for (dir, world) in [(&server, "the running server's"), (&aside, "from before the restore")] {
            std::fs::create_dir_all(dir.join("savegame")).unwrap();
            std::fs::write(dir.join("savegame/3ad85aea"), world).unwrap();
        }
        let (staged_sha, staged_size) = kiln_manage::hash::sha256_file(&server.join("savegame/3ad85aea")).unwrap();
        let (before_sha, before_size) = kiln_manage::hash::sha256_file(&aside.join("savegame/3ad85aea")).unwrap();
        let marker = serde_json::json!({
            "backup": "b.tar.gz", "save": "savegame", "aside": aside,
            "began": kiln_manage::util::now_unix(),
            "known_save_files": [
                {"rel": "3ad85aea", "size": before_size, "sha256": before_sha, "origin": "before"},
                {"rel": "3ad85aea", "size": staged_size, "sha256": staged_sha, "origin": "staged"},
            ],
            "paths": [{"at": "savegame", "was": true}],
        });
        std::fs::write(server.join(".kiln-restore.json"), marker.to_string()).unwrap();
        let inst = config::parse("backup-running", &root.join("instance.toml"), &format!("dir = {:?}\nbackup_dir = {:?}\nwine = \"system\"\n",
            server.to_str().unwrap(), root.join("backups").to_str().unwrap()), &root).unwrap();
        // ends when its input closes
        let mut running = Command::new("sh").arg0("enshrouded_server.exe").args(["-c", "read x"]).current_dir(&server)
            .stdin(std::process::Stdio::piped()).spawn().unwrap();
        let world = || std::fs::read_to_string(server.join("savegame/3ad85aea")).unwrap();
        let made = backup(&inst);
        let while_running = world();
        running.kill().unwrap();
        running.wait().unwrap();
        made.unwrap();
        assert_eq!(while_running, "the running server's");
        backup(&inst).unwrap();
        assert_eq!(world(), "from before the restore");
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn sample_bundle_deploy_preserves_opt_outs_when_new_defaults_require_them() {
        // Isolate DataDirs::locate in a child test process instead of changing this process's environment.
        const ROOT: &str = "KILN_COMP19_DEPLOY_TEST_ROOT";
        let Some(root) = std::env::var_os(ROOT).map(PathBuf::from) else {
            let root = std::env::temp_dir().join(format!("kilnctl-sample-deploy-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&root);
            let result = Command::new(std::env::current_exe().unwrap())
                .args(["--exact", "ops::tests::sample_bundle_deploy_preserves_opt_outs_when_new_defaults_require_them", "--nocapture"])
                .env(ROOT, &root).env("KILN_DATA_DIR", root.join("data"))
                .output().unwrap();
            let _ = std::fs::remove_dir_all(&root);
            assert!(result.status.success(), "{}\n{}", String::from_utf8_lossy(&result.stdout), String::from_utf8_lossy(&result.stderr));
            return;
        };
        let put = |base: &Path, rel: &str, bytes: &[u8]| {
            let p = base.join(rel);
            std::fs::create_dir_all(p.parent().unwrap()).unwrap();
            std::fs::write(p, bytes).unwrap();
        };
        let game = root.join("server");
        put(&game, "enshrouded_server.exe", b"MZ synthetic server");
        let g = kiln_manage::game::inspect(&game).unwrap();
        let dirs = kiln_manage::paths::DataDirs::at(root.join("data"));
        for (tag, late_default, epoch) in [("aaaaaaa", false, 1_793_793_600), ("bbbbbbb", true, 1_793_880_000)] {
            let stage = root.join(tag);
            let manifest = serde_json::json!({
                "format": 1, "kiln": "0.2.0-dev", "abi": 2, "config": ["kiln/kiln.json"],
                "components": {
                    "core": {"sides": ["client", "server"], "default": true},
                    "emf": {"sides": ["client", "server"], "default": true, "requires": ["core"]},
                    "late": {"sides": ["client", "server"], "default": late_default, "requires": ["emf"]},
                    "sigdb-server": {"sides": ["server"], "default": true, "requires": ["core"]},
                    "samples": {"sides": ["server"], "default": false, "requires": ["core"]}
                }
            });
            put(&stage, "kiln-runtime.json", &serde_json::to_vec(&manifest).unwrap());
            put(&stage, "core/dinput8.dll", &kiln_manage::pe::build_test_dll(&["DirectInput8Create", "KilnProxyInfo"], b"KilnProxy/2 0.2.0-dev\0"));
            put(&stage, "core/kiln/kiln.json", b"{\"policy\":\"verified-only\"}");
            for (part, path) in [("emf", "kiln/plugins/emf.dll"), ("late", "kiln/plugins/late.dll"),
                                 ("sigdb-server", "kiln/sigdb/server.json"), ("samples", "kiln/mods/sample.dll")] {
                put(&stage, &format!("{part}/{path}"), tag.as_bytes());
            }
            let zip = kiln_manage::bundle::create(&stage, &root.join("out"), &kiln_manage::bundle::CreateOptions {
                source_date_epoch: epoch, git: tag.into()
            }).unwrap();
            if !late_default {
                kiln_manage::install::install(&dirs, &g, &zip, &kiln_manage::install::InstallOptions {
                    components: Some(vec!["core".into(), "sigdb-server".into()]), ..Default::default()
                }, &mut kiln_manage::task::NoProgress).unwrap();
            } else {
                let inst = config::parse("synthetic-review", &root.join("instance.toml"),
                    &format!("dir = {:?}\nwine = \"system\"\n", game.to_str().unwrap()), &root).unwrap();
                deploy_bundle(&inst, &zip, true).unwrap();
            }
        }
        let r = kiln_manage::install::read_receipt(&game).unwrap().unwrap();
        assert_eq!(r.runtime.components, ["core", "emf", "late", "samples", "sigdb-server"]);
        assert_eq!(r.runtime.deselected.as_deref().unwrap(), ["emf"]);
        assert!(game.join("kiln/mods/sample.dll").is_file());
    }

    #[test]
    fn backup_args_save_then_kiln_data() {
        let a = backup_args(Path::new("/b/x.tar.gz"), Path::new("/srv/x/savegame"), Path::new("/srv/x"), true).unwrap();
        let a: Vec<String> = a.iter().map(|s| s.to_string_lossy().into_owned()).collect();
        assert_eq!(a, ["-czf", "/b/x.tar.gz", "--exclude=*.tmp-*", "--exclude=*.before-restore-*", "-C", "/srv/x", "savegame", "-C", "/srv/x", "kiln/data"]);
        let b = backup_args(Path::new("/b/x.tar.gz"), Path::new("/elsewhere/save"), Path::new("/srv/x"), false).unwrap();
        assert_eq!(b.len(), 7);
        assert_eq!(b[6], "save");
    }

    /// The archive of a linked save folder holds the world, not the link.
    #[cfg(unix)]
    #[test]
    fn backup_follows_a_linked_save_folder() {
        let root = std::env::temp_dir().join(format!("kilnctl-backup-link-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let (inst, elsewhere) = (root.join("srv"), root.join("elsewhere"));
        std::fs::create_dir_all(&inst).unwrap();
        std::fs::create_dir_all(&elsewhere).unwrap();
        std::fs::write(elsewhere.join("world0.ksd"), b"SV2C").unwrap();
        std::os::unix::fs::symlink(&elsewhere, inst.join("savegame")).unwrap();
        let file = root.join("b.tar.gz");
        let st = Command::new("tar").args(backup_args(&file, &inst.join("savegame"), &inst, false).unwrap()).status().unwrap();
        assert!(st.success());
        let out = Command::new("tar").arg("-tzf").arg(&file).output().unwrap();
        assert!(String::from_utf8_lossy(&out.stdout).lines().any(|l| l == "savegame/world0.ksd"), "{out:?}");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// Runs the real tar on a fake instance: the archive holds the save and the sidecars, without temp files, and
    /// extracts back to the same layout.
    #[test]
    fn backup_archive_contains_sidecars() {
        let root = std::env::temp_dir().join(format!("kilnctl-backup-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let inst = root.join("srv");
        let world = inst.join("kiln/data/worlds/11111111-2222-4333-8444-555555555555");
        std::fs::create_dir_all(inst.join("savegame")).unwrap();
        std::fs::create_dir_all(world.join("manifests")).unwrap();
        std::fs::create_dir_all(world.join("blobs/ab")).unwrap();
        std::fs::write(inst.join("savegame/world0.ksd"), b"SV2C").unwrap();
        std::fs::write(world.join("manifests/0000003007-1793770110.json"), b"{}").unwrap();
        std::fs::write(world.join("blobs/ab/ab12.json"), b"{}").unwrap();
        std::fs::write(world.join("blobs/ab/ab12.json.tmp-7-1"), b"partial").unwrap();
        std::fs::create_dir_all(inst.join("kiln/data/spawn")).unwrap();
        std::fs::write(inst.join("kiln/data/spawn/3ad85aea.json"), b"{}").unwrap();
        std::fs::write(inst.join("kiln/data/spawn/3ad85aea.json.before-restore-20261224T000000Z"), b"{}").unwrap();
        let file = root.join("b.tar.gz");
        let st = Command::new("tar").args(backup_args(&file, &inst.join("savegame"), &inst, true).unwrap()).status().unwrap();
        assert!(st.success());
        let out = Command::new("tar").arg("-tzf").arg(&file).output().unwrap();
        let list = String::from_utf8_lossy(&out.stdout);
        assert!(list.lines().any(|l| l == "savegame/world0.ksd"), "{list}");
        assert!(list.lines().any(|l| l.ends_with("manifests/0000003007-1793770110.json")), "{list}");
        assert!(list.lines().any(|l| l.ends_with("blobs/ab/ab12.json")), "{list}");
        assert!(list.lines().any(|l| l.ends_with("spawn/3ad85aea.json")), "{list}");
        assert!(!list.contains(".tmp-"), "{list}");
        assert!(!list.contains(".before-restore-"), "{list}");
        let restore = root.join("restore");
        std::fs::create_dir_all(&restore).unwrap();
        assert!(Command::new("tar").arg("-xzf").arg(&file).arg("-C").arg(&restore).status().unwrap().success());
        assert!(restore.join("savegame/world0.ksd").exists());
        assert!(restore.join("kiln/data/worlds/11111111-2222-4333-8444-555555555555/blobs/ab/ab12.json").exists());
        let _ = std::fs::remove_dir_all(&root);
    }
}

// The update's failure path runs anywhere: what it says, with a start that works and one that fails.
#[cfg(test)]
mod update_failure_tests {
    use super::*;

    #[test]
    fn a_failed_step_says_whether_the_server_runs_again() {
        let mut started = 0;
        let e = after_failure("steamcmd's update", anyhow::anyhow!("steamcmd exited 8"), || { started += 1; Ok(()) });
        let said = format!("{e:#}");
        assert_eq!(started, 1);
        assert!(said.starts_with("steamcmd's update failed; the server was started again and runs the build it had before"), "{said}");
        assert!(said.contains("steamcmd exited 8"), "{said}");
        let e = after_failure("the backup", anyhow::anyhow!("disk full"), || bail!("the port is taken"));
        let said = format!("{e:#}");
        assert!(said.contains("the backup failed: disk full\nStarting the server again failed too: the port is taken"), "{said}");
        assert!(said.contains("disk full"), "{said}");
    }
}

#[cfg(all(test, unix))]
#[test]
fn gate_timeout_excludes_a_long_cook_before_the_world() {
    let root = std::env::temp_dir().join(format!("kilnctl-cooking-gate-{}", std::process::id()));
    let inst = config::parse("test-gate", &root.join("copy.toml"), "dir = \"~/copy\"\n", &root).unwrap();
    let path = inst.dir.join("kiln/state/server-cook.json");
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    let mut child = Command::new("sleep").arg("30").spawn().unwrap();
    let snapshot = serde_json::json!({"pid":child.id(),"total":1,"warnings":[],"active":[{"number":1,"name":"Mod","sinceMs":0}]});
    std::fs::write(&path, snapshot.to_string()).unwrap();
    let log = log_path(&inst);
    std::fs::create_dir_all(log.parent().unwrap()).unwrap();
    let watch = LogWatch::new(log.clone());
    let writer = std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(1200));
        std::fs::remove_file(path).unwrap();
        std::fs::write(log, server::READY).unwrap();
    });
    let result = wait_ready(&inst, watch, Duration::from_millis(600), Launch::Gate(&mut child), None);
    let _ = child.kill();
    child.wait().unwrap();
    writer.join().unwrap();
    std::fs::remove_dir_all(root).unwrap();
    result.unwrap();
}

#[cfg(all(test, target_os = "linux"))]
#[test]
fn gate_timeout_follows_the_live_servers_wine_pid_and_stops_on_exit() {
    use std::os::unix::process::CommandExt;
    use kiln_manage::start_progress::{PROGRESS_JSON, fmt_ms, unix_ms};
    use kiln_manage::server::autocook::in_server;
    let root = std::env::temp_dir().join(format!("kilnctl-server-cook-{}", std::process::id()));
    let inst = config::parse("test-gate", &root.join("copy.toml"), "dir = \"~/copy\"\n", &root).unwrap();
    let path = inst.dir.join(PROGRESS_JSON);
    let proxy = inst.dir.join("kiln/logs/proxy.log");
    let log = log_path(&inst);
    for dir in [path.parent().unwrap(), proxy.parent().unwrap(), log.parent().unwrap(), &inst.prefix] {
        std::fs::create_dir_all(dir).unwrap();
    }
    let mut child = Command::new("sleep").arg0("enshrouded_server.exe").arg("30")
        .env("WINEPREFIX", &inst.prefix).current_dir(&inst.dir).spawn().unwrap();
    let pid = child.id();
    let started = fmt_ms(unix_ms(std::time::SystemTime::now()));
    let doc = serde_json::json!({"format":1, "side":"server", "state":"booting", "started":started,
        "pid":84, "atMs":0, "steps":[{"id":"services", "ms":0, "detail":"cook: 1/2 sample"}]});
    std::fs::write(path, doc.to_string()).unwrap();
    std::fs::write(&proxy, "Kiln proxy 1 (dinput8.dll, pid 80)\r\n").unwrap();
    assert!(in_server(&inst.dir, pid).is_none());
    std::fs::write(&proxy, "Kiln proxy 1 (dinput8.dll, pid 84)\r\n").unwrap();
    assert_eq!(in_server(&inst.dir, pid).unwrap().active[0].name, "sample");
    let watch = LogWatch::new(log.clone());
    let writer = std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(1200));
        std::fs::write(log, server::READY).unwrap();
    });
    let result = wait_ready(&inst, watch, Duration::from_millis(600), Launch::Gate(&mut child), None);
    let _ = child.kill();
    child.wait().unwrap();
    writer.join().unwrap();
    assert!(in_server(&inst.dir, pid).is_none());
    std::fs::remove_dir_all(root).unwrap();
    result.unwrap();
}

#[cfg(all(test, unix))]
#[test]
fn gate_timeout_stops_its_runner_even_before_wine_starts() {
    let root = std::env::temp_dir().join(format!("kilnctl-late-gate-{}", std::process::id()));
    let inst = config::parse("test-gate", &root.join("copy.toml"), "dir = \"~/copy\"\n", &root).unwrap();
    let mut child = Command::new("sleep").arg("30").spawn().unwrap();
    let err = wait_ready(&inst, LogWatch::new(log_path(&inst)), Duration::ZERO, Launch::Gate(&mut child), None).unwrap_err();
    let stopped = child.try_wait().unwrap().is_some();
    if !stopped { child.kill().unwrap(); child.wait().unwrap(); }
    assert!(stopped && err.to_string().contains("copy was stopped"), "{err:#}");
}

#[cfg(all(test, unix))]
#[test]
fn gate_timeout_reports_a_runner_that_did_not_stop() {
    let root = std::env::temp_dir().join(format!("kilnctl-hung-gate-{}", std::process::id()));
    let mut inst = config::parse("test-gate", &root.join("copy.toml"), "dir = \"~/copy\"\n", &root).unwrap();
    inst.stop_timeout = Duration::ZERO;
    let mut cmd = Command::new("sleep");
    // SAFETY: signal is async-signal-safe. Only this test child ignores SIGTERM.
    unsafe { cmd.pre_exec(|| { libc::signal(libc::SIGTERM, libc::SIG_IGN); Ok(()) }); }
    let mut child = cmd.arg("30").spawn().unwrap();
    let err = wait_ready(&inst, LogWatch::new(log_path(&inst)), Duration::ZERO, Launch::Gate(&mut child), None).unwrap_err();
    child.kill().unwrap();
    child.wait().unwrap();
    let said = err.to_string();
    assert!(said.contains(server::READY) && said.contains("stopping the gate copy failed") && said.contains("still running"), "{said}");
}
