// SPDX-License-Identifier: MIT
//! `kilnctl control`: the Kiln control port of an instance (docs/kiln/launcher/control-port.md section 9, the Docker
//! image's daemon in section 8). The daemon itself is kiln_manage::control::server::daemon.
//!
//! - `serve <name>` / `serve --host docker`: runs the daemon (the systemd unit's ExecStart; the image's manager).
//! - `enable <name> [--port] [--bind]`: the state folder, the owner login (its password and the pin printed once),
//!   `control_port` in the instance file, and the user unit `kiln-control@<name>`.
//! - `disable <name>`: the unit off, `control_port` out of the instance file; logins and the key stay.
//! - `password <name>`: a new owner password, printed once (the daemon restarts to read it).
//! - `users`, `tokens`, `status`: what the state folder holds (no secret).
use crate::util::Km;
use anyhow::{Result, bail};
use clap::Subcommand;
use kiln_manage::control::auth_store::{self, AuthStore};
use kiln_manage::control::server::daemon;
use std::net::IpAddr;
use std::path::{Path, PathBuf};

/// The unit `enable` installs (`ExecStart` points at the kilnctl that ran it).
pub const UNIT: &str = include_str!("../../systemd/kiln-control@.service");
const UNIT_NAME: &str = "kiln-control@.service";

#[derive(Subcommand)]
pub enum ControlCmd {
    /// Run the control port in the foreground (the unit kiln-control@<NAME>; the Docker image's manager)
    Serve {
        /// The kilnctl instance (not with --host docker)
        name: Option<String>,
        /// kilnctl (default) or docker (the image: /data, its manager socket)
        #[arg(long, default_value = "kilnctl")]
        host: String,
        /// State folder [default: $XDG_STATE_HOME/kiln/control/<NAME>; Docker: /data/state/control]
        #[arg(long)]
        state: Option<PathBuf>,
    },
    /// Turn the control port on: print the owner password and the pin once, set control_port, start kiln-control@<NAME>
    Enable {
        name: String,
        /// TCP port [default: the instance's control_port, else its query port]
        #[arg(long)]
        port: Option<u16>,
        /// Address to listen on [default: 0.0.0.0]
        #[arg(long)]
        bind: Option<IpAddr>,
        /// Write the unit and the instance file only; start nothing
        #[arg(long)]
        no_start: bool,
    },
    /// Turn the control port off (logins and the TLS key stay in the state folder)
    Disable { name: String },
    /// Make a new password for the owner login and print it once
    Password { name: String },
    /// List the logins
    Users {
        name: Option<String>,
        #[arg(long)]
        state: Option<PathBuf>,
    },
    /// List the script tokens (never the tokens themselves)
    Tokens {
        name: Option<String>,
        #[arg(long)]
        state: Option<PathBuf>,
    },
    /// The port, the pin, the unit's state
    Status { name: String },
}

fn state_of(name: Option<&str>, state: Option<PathBuf>) -> Result<PathBuf> {
    match (state, name) {
        (Some(s), _) => Ok(s),
        (None, Some(n)) => {
            crate::config::validate_name(n)?;
            Ok(daemon::kilnctl_state(n))
        }
        (None, None) => bail!("name the instance, or give --state"),
    }
}

fn systemctl(args: &[&str]) -> Result<bool> {
    let st = std::process::Command::new("systemctl").arg("--user").args(args).status()?;
    Ok(st.success())
}

/// Is a unit in this `is-active` state running a daemon, or about to? Only "inactive" and "failed" are sure no
/// (and nothing, when systemctl is not there).
fn unit_may_run(state: &str) -> bool {
    !matches!(state, "inactive" | "failed" | "")
}

fn systemctl_out(args: &[&str]) -> String {
    std::process::Command::new("systemctl").arg("--user").args(args).output().map(|o| String::from_utf8_lossy(&o.stdout).trim().to_string()).unwrap_or_default()
}

/// The unit text with `ExecStart` on this kilnctl (when it is not ~/.local/bin/kilnctl).
pub fn unit_text(exe: &Path, home: &Path) -> Result<String> {
    if exe == home.join(".local/bin/kilnctl") {
        return Ok(UNIT.to_string());
    }
    let s = exe.to_str().ok_or_else(|| anyhow::anyhow!("kilnctl's path is not UTF-8"))?;
    if s.chars().any(|c| c.is_whitespace() || c == '%' || c == '"' || c == '\\') {
        bail!("kilnctl's path {s:?} holds spaces or quotes; install kilnctl in ~/.local/bin (docs/kiln/kilnctl.md)");
    }
    Ok(UNIT.replace("ExecStart=%h/.local/bin/kilnctl", &format!("ExecStart={s}")))
}

fn install_unit() -> Result<()> {
    let home = kiln_manage::util::home();
    let dir = kiln_manage::util::config_dir().parent().map(Path::to_path_buf).unwrap_or_else(|| home.join(".config")).join("systemd/user");
    std::fs::create_dir_all(&dir)?;
    let exe = std::env::current_exe()?;
    let text = unit_text(&exe, &home)?;
    let path = dir.join(UNIT_NAME);
    if std::fs::read_to_string(&path).ok().as_deref() != Some(text.as_str()) {
        kiln_manage::util::write_atomic(&path, text.as_bytes()).km()?;
        if !systemctl(&["daemon-reload"])? {
            bail!("systemctl --user daemon-reload failed");
        }
    }
    Ok(())
}

/// A new generated password for the owner login, saved as its verifier (the clear text is only returned).
fn new_owner_password(state: &Path) -> Result<String> {
    let mut store = AuthStore::open(&state.join(auth_store::AUTH_FILE)).km()?;
    let pw = auth_store::generate_password().km()?;
    if store.has_owner() {
        let v = kiln_manage::control::scram::new_verifier(&pw).km()?;
        store.set_verifier(auth_store::OWNER, v, auth_store::Origin::Generated).km()?;
    } else {
        store.apply_env_password(&pw).km()?;
    }
    store.save().km()?;
    Ok(pw)
}

pub fn run(cmd: ControlCmd) -> Result<i32> {
    match cmd {
        ControlCmd::Serve { name, host, state } => {
            match (host.as_str(), name) {
                ("docker", None) => daemon::serve_docker(state).km()?,
                ("docker", Some(_)) => bail!("--host docker takes no instance name"),
                ("kilnctl", Some(n)) => {
                    crate::config::validate_name(&n)?;
                    if state.is_some() {
                        bail!("--state is for --host docker; a kilnctl instance keeps $XDG_STATE_HOME/kiln/control/<name>");
                    }
                    daemon::serve_kilnctl(&n).km()?
                }
                ("kilnctl", None) => bail!("name the instance (kilnctl control serve <name>)"),
                (h, _) => bail!("--host is kilnctl or docker, not {h:?}"),
            }
            Ok(0)
        }
        ControlCmd::Enable { name, port, bind, no_start } => {
            let inst = crate::config::load(&name)?;
            let port = port.or(inst.control_port).unwrap_or(inst.query_port);
            if port < 1024 {
                bail!("port {port} is below 1024");
            }
            let state = daemon::kilnctl_state(&name);
            let bind = bind.or_else(|| daemon::read_serve_bind(&state)).unwrap_or(daemon::ANY);
            let (cfg, _) = daemon::config_from(&daemon::Env::default(), &state, port, bind, None).km()?;
            let init = kiln_manage::control::server::init_state(&cfg, None).km()?;
            daemon::write_serve_bind(&state, bind).km()?;
            kiln_manage::server::instance::set_control_port(&name, Some(port)).km()?;
            install_unit()?;
            println!("Kiln control port for {name}: TCP {bind}:{port}");
            println!("  certificate pin: {}", init.pin);
            match &init.generated_password {
                // shown once: it is stored nowhere in the clear
                Some(pw) => {
                    println!("  login: owner");
                    println!("  password: {pw}");
                    println!("  (shown once; change it from the launcher, or make a new one with kilnctl control password {name})");
                }
                None => println!("  the owner login is unchanged (kilnctl control password {name} makes a new password)"),
            }
            println!("  open TCP {port} in the firewall to reach it from other machines");
            if no_start {
                println!("  not started (--no-start): systemctl --user enable --now kiln-control@{name}");
            } else if !systemctl(&["enable", "--now", &format!("kiln-control@{name}")])? {
                bail!("systemctl --user enable --now kiln-control@{name} failed (journalctl --user -u kiln-control@{name})");
            } else {
                // a changed port reaches a running daemon only at its restart
                let _ = systemctl(&["try-restart", &format!("kiln-control@{name}")]);
            }
            println!("  the game gets KILN_CONTROL_PORT at its next start (kilnctl stop/start {name})");
            Ok(0)
        }
        ControlCmd::Disable { name } => {
            crate::config::validate_name(&name)?;
            // a unit never enabled fails to disable, which is fine; a daemon that still runs (or will) is not "off"
            let unit = format!("kiln-control@{name}");
            if !systemctl(&["disable", "--now", &unit]).unwrap_or(false) && unit_may_run(&systemctl_out(&["is-active", &unit])) {
                bail!("systemctl --user disable --now {unit} failed and the control port still runs (journalctl --user -u {unit})");
            }
            kiln_manage::server::instance::set_control_port(&name, None).km()?;
            println!("Kiln control port for {name}: off (its logins and key stay in {})", daemon::kilnctl_state(&name).display());
            Ok(0)
        }
        ControlCmd::Password { name } => {
            crate::config::validate_name(&name)?;
            let state = daemon::kilnctl_state(&name);
            // the daemon writes auth.json from memory (a token's use, an owner's change): stopped first, it cannot
            // put the old password back between this write and its restart. Not only "active": a unit that is
            // starting, reloading or waiting to restart (Restart=always) runs a daemon too, or soon will.
            let unit = format!("kiln-control@{name}");
            let was_active = unit_may_run(&systemctl_out(&["is-active", &unit]));
            if was_active && !systemctl(&["stop", &unit])? {
                bail!("systemctl --user stop {unit} failed; the password is unchanged");
            }
            let made = new_owner_password(&state);
            if was_active && !systemctl(&["start", &unit])? {
                eprintln!("systemctl --user start {unit} failed (journalctl --user -u {unit})");
            }
            let pw = made?;
            println!("New password for the owner login of {name}: {pw}");
            println!("(shown once; every session of the owner login ends)");
            Ok(0)
        }
        ControlCmd::Users { name, state } => {
            let state = state_of(name.as_deref(), state)?;
            let store = AuthStore::open(&state.join(auth_store::AUTH_FILE)).km()?;
            for u in store.users() {
                println!("{}\t{}\tchanged {}", u.name, u.role.as_str(), u.changed);
            }
            Ok(0)
        }
        ControlCmd::Tokens { name, state } => {
            let state = state_of(name.as_deref(), state)?;
            let store = AuthStore::open(&state.join(auth_store::AUTH_FILE)).km()?;
            for t in store.tokens() {
                println!("{}\t{}\t{}\tlast used {}", t.id, t.name, t.role.as_str(), t.last_used.as_deref().unwrap_or("never"));
            }
            Ok(0)
        }
        ControlCmd::Status { name } => {
            let inst = crate::config::load(&name)?;
            let state = daemon::kilnctl_state(&name);
            let unit = format!("kiln-control@{name}.service");
            let active = systemctl_out(&["is-active", &unit]);
            match inst.control_port {
                Some(p) => println!("control port: TCP {}:{p}", daemon::read_serve_bind(&state).unwrap_or(daemon::ANY)),
                None => println!("control port: off (kilnctl control enable {name})"),
            }
            println!("unit {unit}: {}", if active.is_empty() { "unknown" } else { &active });
            // the pin of the certificate Kiln made (a host's own, KILN_CONTROL_TLS_CERT in the unit, has its own)
            let cert = state.join(kiln_manage::control::server::TLS_CERT_FILE);
            if cert.is_file() {
                match kiln_manage::control::server::tls::pin_of_file(&cert) {
                    Ok(pin) => println!("certificate pin: {pin}"),
                    Err(e) => println!("certificate pin: unreadable ({e})"),
                }
            }
            if state.join(auth_store::AUTH_FILE).is_file() {
                let store = AuthStore::open(&state.join(auth_store::AUTH_FILE)).km()?;
                println!("logins: {}, tokens: {}", store.users().len(), store.tokens().len());
            }
            Ok(if active == "active" { 0 } else { 3 })
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_unit_points_at_this_kilnctl() {
        let home = Path::new("/home/x");
        assert_eq!(unit_text(&home.join(".local/bin/kilnctl"), home).unwrap(), UNIT);
        let t = unit_text(Path::new("/opt/kiln/kilnctl"), home).unwrap();
        assert!(t.contains("ExecStart=/opt/kiln/kilnctl control serve %i"));
        assert!(unit_text(Path::new("/opt/my kiln/kilnctl"), home).is_err());
        assert!(UNIT.contains("Restart=always"));
    }

    #[test]
    fn a_password_change_stops_every_unit_that_may_run() {
        for st in ["active", "activating", "reloading", "deactivating", "refreshing"] {
            assert!(unit_may_run(st), "{st}");
        }
        for st in ["inactive", "failed", ""] {
            assert!(!unit_may_run(st), "{st:?}");
        }
    }
}
