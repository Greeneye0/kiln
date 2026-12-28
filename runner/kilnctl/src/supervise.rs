// SPDX-License-Identifier: MIT
//! (0.2.0-dev.31.31) `kilnctl supervise <server folder> [--steamcmd <path>]`: a plain Windows dedicated server's
//! supervisor (no launcher, no systemd). It starts the server windowless (its output in the capture file, like the
//! launcher's start), then stays in its console: after a restart Kiln.Admin asked for (a Kilnwarden schedule) or a
//! crash it starts the server again, with the backoff and limit of the server's supervisor.json, SteamCMD first when
//! asked. Ctrl-C here stops the server with its save and ends. Closing the window ends only the supervisor: the server
//! keeps running unsupervised. The decisions are kiln_manage::server::supervise's (the launcher's own).
use crate::util::Km;
use anyhow::Result;
use kiln_manage::server::supervise::{self, console_stop, Action, Supervised};
use std::path::Path;
use std::time::Duration;

/// How often the supervisor looks.
const EVERY: Duration = Duration::from_secs(2);

/// Prints a task's progress lines.
struct Print;

impl kiln_manage::task::Progress for Print {
    fn canceled(&self) -> bool { console_stop::asked() }
    fn report(&mut self, _fraction: Option<f32>, message: &str) {
        if !message.trim().is_empty() {
            eprintln!("  {}", message.trim());
        }
    }
}

fn now() -> i64 {
    kiln_manage::util::now_unix()
}

pub fn run(dir: &Path, steamcmd: Option<&Path>) -> Result<i32> {
    if !cfg!(windows) {
        anyhow::bail!("kilnctl supervise is for a plain Windows server; on Linux the systemd unit kiln@<name> supervises a kilnctl instance (docs/kiln/kilnctl.md)");
    }
    let program = match steamcmd {
        Some(p) => Some(kiln_manage::server::steamcmd::check_program(&p.display().to_string()).km()?),
        None => None,
    };
    kiln_manage::server::steamcmd::set_program(program);
    let inst = supervise::folder_instance(dir).km()?;
    let dir = inst.dir.clone().unwrap_or_default();
    console_stop::install();
    let mut s = Supervised::new(inst.clone(), "supervise");
    println!("kilnctl supervise {} (SteamCMD: {})", dir.display(), kiln_manage::server::steamcmd::program_label());
    match kiln_manage::server::run::pid(&inst) {
        Some(p) if s.adopt(now()) => println!("{} runs (pid {p}): watching it again", inst.name),
        Some(p) => {
            // started elsewhere: watched for crashes; a restart it asks for needs a start from here (its run id)
            s.watch.running(now(), p, kiln_manage::server::run::world_up(&inst));
            println!("{} runs (pid {p}, not started here): crashes are restarted; for requested restarts, stop it and start it with kilnctl supervise", inst.name);
        }
        None => {
            s.begin_run();
            println!("starting {}", inst.name);
            let st = kiln_manage::server::run::start(&inst, &mut Print).km()?;
            println!("{} runs (pid {})", inst.name, st.pid.map(|p| p.to_string()).unwrap_or_else(|| "?".into()));
            s.watch.running(now(), st.pid.unwrap_or(0), true);
        }
    }
    let mut shown = s.watch.log.last().cloned();
    println!("Ctrl-C stops the server (with its save) and this supervisor");
    loop {
        std::thread::sleep(EVERY);
        if console_stop::asked() {
            s.watch.deliberate(now());
            let cfg = s.config();
            s.beat(now(), &cfg, None);
            println!("stopping {} (Ctrl-C)", inst.name);
            let r = kiln_manage::server::run::stop(&inst, &mut Print);
            s.watch.pid = None;
            s.beat(now(), &cfg, None);
            supervise::end_runs(&dir);
            return match r {
                Ok(_) => Ok(0),
                Err(e) => {
                    eprintln!("the stop failed: {}", e.message);
                    Ok(1)
                }
            };
        }
        if let Some(Action::Restart { update, reason }) = s.poll(now()) {
            println!("restarting {} ({reason}){}", inst.name, if update { ": SteamCMD update first" } else { "" });
            s.begin_run();
            let mut upd = None;
            let r = supervise::restart_run(&inst, update, &mut Print, &mut |o| upd = Some(o));
            if let Some(o) = upd {
                println!("SteamCMD: {}", o.message);
                s.watch.last_update = Some(o);
            }
            let cfg = s.config();
            s.watch.restarted(now(), r.as_ref().map(|_| ()).map_err(|e| e.message.clone()), &cfg);
            s.beat(now(), &cfg, None);
        }
        // the supervisor's new log lines (the log keeps its newest lines only: after the last one shown)
        let from = shown.as_ref().and_then(|l| s.watch.log.iter().rposition(|x| x == l)).map_or(0, |i| i + 1);
        for l in &s.watch.log[from..] {
            println!("[{}] {}", l.at, l.text);
        }
        shown = s.watch.log.last().cloned();
    }
}
