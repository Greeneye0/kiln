//! `kilnctl control serve` (control-port.md sections 8 and 9): the environment read into a [`Config`], the state
//! folder prepared, the relay and a host backend made, the port bound (again every 10 s while another process holds
//! it), and served until SIGINT or SIGTERM.
//!
//! Never logs a secret: a generated password is written to the password file (Docker:
//! `/data/state/control-password.txt`) and the log says where it is; only `kilnctl control enable`, run by the owner in
//! a terminal, prints one.

use super::host::{Backend, Host};
use super::relay::{KapRelay, Locate, RelayConfig};
use super::{Config, HostOps, Relay, Server, init_state, proxy};
use crate::{Error, ErrorCode, Result};
use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;

/// How long the daemon waits between tries while its port is taken.
pub const BIND_RETRY: Duration = Duration::from_secs(10);

/// The control port's environment (section 8). `None`: not set.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Env {
    pub port: Option<String>,
    pub bind: Option<String>,
    pub password: Option<String>,
    pub password_file: Option<String>,
    pub tls_cert: Option<String>,
    pub tls_key: Option<String>,
    pub proxy_from: Option<String>,
}

impl Env {
    pub fn from_process() -> Env {
        let get = |k: &str| std::env::var(k).ok().filter(|v| !v.trim().is_empty());
        Env {
            port: get("KILN_CONTROL_PORT"),
            bind: get("KILN_CONTROL_BIND"),
            password: get("KILN_CONTROL_PASSWORD"),
            password_file: get("KILN_CONTROL_PASSWORD_FILE"),
            tls_cert: get("KILN_CONTROL_TLS_CERT"),
            tls_key: get("KILN_CONTROL_TLS_KEY"),
            proxy_from: get("KILN_CONTROL_PROXY_FROM"),
        }
    }

    /// Never shows the password.
    pub fn redacted(&self) -> String {
        format!(
            "port={:?} bind={:?} password={} tls={} proxy_from={:?}",
            self.port,
            self.bind,
            if self.password.is_some() || self.password_file.is_some() { "<set>" } else { "<none>" },
            self.tls_cert.is_some(),
            self.proxy_from
        )
    }
}

fn bad(msg: impl Into<String>) -> Error {
    Error::new(ErrorCode::InvalidArgument, msg)
}

/// The daemon's [`Config`] from the environment: `default_port` (the query port) and `default_bind` when they are not
/// set. A bad value is a start error, never a silent default (a `KILN_CONTROL_PROXY_FROM` that does not parse would
/// otherwise turn the PROXY header off and make every client the proxy). `KILN_CONTROL_PROXY_FROM` names proxies'
/// own addresses: a range (`172.18.0.0/16`, a Docker network) is a start error too, because every address in it could
/// send a PROXY header and pick the address the limits and the audit log see.
pub fn config_from(env: &Env, state: &Path, default_port: u16, default_bind: IpAddr, password_file: Option<PathBuf>) -> Result<(Config, Option<String>)> {
    let port = match &env.port {
        Some(p) => p.trim().parse::<u16>().ok().filter(|p| *p > 0).ok_or_else(|| bad(format!("KILN_CONTROL_PORT {p:?} is not a port (1 to 65535)")))?,
        None => default_port,
    };
    let bind = match &env.bind {
        Some(b) => b.trim().parse::<IpAddr>().map_err(|_| bad(format!("KILN_CONTROL_BIND {b:?} is not an IP address")))?,
        None => default_bind,
    };
    let mut cfg = Config::new(state, SocketAddr::new(bind, port));
    cfg.tls_files = match (&env.tls_cert, &env.tls_key) {
        (Some(c), Some(k)) => Some((PathBuf::from(c), PathBuf::from(k))),
        (None, None) => None,
        _ => return Err(bad("KILN_CONTROL_TLS_CERT and KILN_CONTROL_TLS_KEY go together")),
    };
    if let Some(p) = &env.proxy_from {
        cfg.proxy_from = proxy::parse_list(p).map_err(|e| bad(format!("KILN_CONTROL_PROXY_FROM: {e}")))?;
        if let Some(r) = cfg.proxy_from.iter().find(|c| !c.is_single()) {
            return Err(bad(format!("KILN_CONTROL_PROXY_FROM holds the range {r}: name each proxy's own address, never a network's range")));
        }
    }
    cfg.password_file = password_file;
    let password = match (&env.password, &env.password_file) {
        (Some(_), Some(_)) => return Err(bad("KILN_CONTROL_PASSWORD and KILN_CONTROL_PASSWORD_FILE: set one")),
        (Some(p), None) => Some(p.clone()),
        (None, Some(f)) => {
            let text = std::fs::read_to_string(f).map_err(|e| bad(format!("KILN_CONTROL_PASSWORD_FILE cannot be read: {}", e.kind())))?;
            let pw = text.trim_end_matches(['\r', '\n']).to_string();
            if pw.is_empty() {
                return Err(bad("KILN_CONTROL_PASSWORD_FILE is empty"));
            }
            Some(pw)
        }
        (None, None) => None,
    };
    Ok((cfg, password))
}

/// The default bind: every IPv4 address (Docker publishes the port; `KILN_CONTROL_PUBLISH` limits it on the host).
pub const ANY: IpAddr = IpAddr::V4(Ipv4Addr::UNSPECIFIED);

/// A line for the log; never a secret.
fn say(line: &str) {
    eprintln!("kiln-control: {line}");
}

/// Waits for SIGINT or SIGTERM.
pub async fn stop_signal() {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{SignalKind, signal};
        let (Ok(mut term), Ok(mut int)) = (signal(SignalKind::terminate()), signal(SignalKind::interrupt())) else {
            std::future::pending::<()>().await;
            return;
        };
        tokio::select! {
            _ = term.recv() => {}
            _ = int.recv() => {}
        }
    }
    #[cfg(not(unix))]
    {
        let _ = tokio::signal::ctrl_c().await;
    }
}

/// Runs the daemon over a backend until `shutdown` resolves.
pub async fn serve<B: Backend>(cfg: Config, env_password: Option<String>, backend: Arc<B>, shutdown: impl std::future::Future<Output = ()> + Send) -> Result<()> {
    let init = init_state(&cfg, env_password.as_deref())?;
    if init.new_certificate {
        say("made a new TLS certificate");
    }
    say(&format!("certificate pin {}", init.pin));
    if init.generated_password.is_some() {
        match &cfg.password_file {
            Some(f) => say(&format!("made a password for the owner login; it is in {} (change it from the launcher)", f.display())),
            None => say("made a password for the owner login; `kilnctl control password` makes a new one and prints it"),
        }
    }
    super::host::local::sweep_named(&cfg.state_dir.join(super::UPLOADS_DIR));
    let locate: Locate = {
        let b = backend.clone();
        Arc::new(move || Some(b.admin_dir()))
    };
    let relay = KapRelay::spawn(RelayConfig::default().check_room(&cfg.limits), locate);
    let host = Host::new(backend, Some(relay.clone() as Arc<dyn Relay>), Duration::from_secs(1));
    tokio::pin!(shutdown);
    let mut told = false;
    let server = loop {
        match Server::bind(cfg.clone(), host.clone() as Arc<dyn HostOps>, Some(relay.clone() as Arc<dyn Relay>)).await {
            Ok(s) => break s,
            Err(e) if e.message.contains("in use") || e.message.contains("os error 98") => {
                if !told {
                    say(&format!("{}; trying again every {} s", e.message, BIND_RETRY.as_secs()));
                    told = true;
                }
                tokio::select! {
                    _ = &mut shutdown => { relay.close(); return Ok(()); }
                    _ = tokio::time::sleep(BIND_RETRY) => {}
                }
            }
            Err(e) => {
                relay.close();
                return Err(e);
            }
        }
    };
    say(&format!("listening on {} ({} host)", server.local_addr(), host.backend().kind()));
    let r = server.serve(shutdown).await;
    relay.close();
    say("stopped");
    r
}

/// The state folder of a kilnctl instance's daemon: `$XDG_STATE_HOME/kiln/control/<name>`.
pub fn kilnctl_state(name: &str) -> PathBuf {
    crate::util::state_dir().join("control").join(name)
}

/// What `kilnctl control enable --bind` chose (`<state>/serve.json`: `{bind}`).
pub const SERVE_FILE: &str = "serve.json";

pub fn read_serve_bind(state: &Path) -> Option<IpAddr> {
    let v: serde_json::Value = crate::util::read_json(&state.join(SERVE_FILE)).ok().flatten()?;
    v["bind"].as_str()?.parse().ok()
}

pub fn write_serve_bind(state: &Path, bind: IpAddr) -> Result<()> {
    super::make_private_dir(state)?;
    crate::util::write_json_atomic(&state.join(SERVE_FILE), &serde_json::json!({"bind": bind.to_string()}))
}

fn runtime() -> Result<tokio::runtime::Runtime> {
    tokio::runtime::Builder::new_multi_thread().enable_all().build().map_err(|e| Error::new(ErrorCode::Internal, format!("starting the runtime: {e}")))
}

/// The image's query port, the control port's default: `QUERY_PORT` as compose publishes the port by it (the image
/// sets the server's file from it at every start, after this reads it), else the server's file, else 15637. A
/// `QUERY_PORT` that is not a port is a start error, as it is for the image's own scripts.
pub fn docker_query_port(query_env: Option<&str>, server: &Path) -> Result<u16> {
    if let Some(q) = query_env.map(str::trim).filter(|q| !q.is_empty()) {
        return q.parse::<u16>().ok().filter(|p| *p >= 1024).ok_or_else(|| bad(format!("QUERY_PORT {q:?} is not a port (1024 to 65535)")));
    }
    Ok(crate::server::game::read_config(&server.join(crate::server::game::CONFIG)).map(|c| c.query_port).unwrap_or(crate::server::instance::DEFAULT_PORT))
}

/// `kilnctl control serve --host docker`: the image's folders from the environment; the state in
/// `<STATE_DIR>/control` unless `state` says otherwise; a generated password in `<STATE_DIR>/control-password.txt`.
pub fn serve_docker(state: Option<PathBuf>) -> Result<()> {
    let paths = super::host::docker::DockerPaths::from_env();
    let state = state.unwrap_or_else(|| paths.state.join("control"));
    let query = docker_query_port(std::env::var("QUERY_PORT").ok().as_deref(), &paths.server)?;
    let (cfg, pw) = config_from(&Env::from_process(), &state, query, ANY, Some(paths.state.join("control-password.txt")))?;
    let backend = Arc::new(super::host::docker::Docker::new(paths));
    runtime()?.block_on(serve(cfg, pw, backend, stop_signal()))
}

/// `kilnctl control serve <name>`: the instance's `control_port` (else its query port) and the bind `enable` chose,
/// unless the environment sets them.
pub fn serve_kilnctl(name: &str) -> Result<()> {
    let inst = crate::server::instance::load(name)?;
    let state = kilnctl_state(name);
    let port = inst.control_port.unwrap_or(inst.query_port);
    let bind = read_serve_bind(&state).unwrap_or(ANY);
    let (cfg, pw) = config_from(&Env::from_process(), &state, port, bind, None)?;
    let kc = super::host::kilnctl::KilnctlConfig::new(name, &state);
    let backend = Arc::new(super::host::kilnctl::Kilnctl::for_instance(&inst, kc));
    runtime()?.block_on(serve(cfg, pw, backend, stop_signal()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_environment_or_a_start_error() {
        let state = std::env::temp_dir().join("km-ctl-daemon-cfg");
        let (cfg, pw) = config_from(&Env::default(), &state, 15637, ANY, None).unwrap();
        assert_eq!(cfg.bind.port(), 15637);
        assert!(cfg.proxy_from.is_empty());
        assert_eq!(pw, None);
        let env = Env { port: Some("16000".into()), bind: Some("127.0.0.1".into()), proxy_from: Some("172.18.0.5".into()), password: Some("throwaway-pw".into()), ..Env::default() };
        let (cfg, pw) = config_from(&env, &state, 15637, ANY, None).unwrap();
        assert_eq!(cfg.bind.to_string(), "127.0.0.1:16000");
        assert_eq!(cfg.proxy_from.len(), 1);
        assert_eq!(pw.as_deref(), Some("throwaway-pw"));
        assert!(!env.redacted().contains("throwaway"));
        // single addresses, also written as /32 or /128 (an IPv4-mapped one is its IPv4 address)
        let one = Env { proxy_from: Some("10.0.0.5, 10.0.0.6/32 2001:db8::7/128,::ffff:10.0.0.8/128".into()), ..Env::default() };
        assert_eq!(config_from(&one, &state, 15637, ANY, None).unwrap().0.proxy_from.len(), 4);
        // a range is a start error that names the variable (an IPv6 /32 is a range too)
        for range in ["10.0.0.5, 172.18.0.0/16", "2001:db8::/32", "10.0.0.0/31", "0.0.0.0/0"] {
            let e = config_from(&Env { proxy_from: Some(range.into()), ..Env::default() }, &state, 15637, ANY, None).err().unwrap_or_else(|| panic!("{range} was taken"));
            assert!(e.message.contains("KILN_CONTROL_PROXY_FROM") && e.message.contains("range"), "{range}: {}", e.message);
        }
        for bad in [
            Env { proxy_from: Some("proxy.local".into()), ..Env::default() },
            Env { port: Some("0".into()), ..Env::default() },
            Env { bind: Some("everywhere".into()), ..Env::default() },
            Env { tls_cert: Some("/c.pem".into()), ..Env::default() },
            Env { password: Some("a".into()), password_file: Some("/f".into()), ..Env::default() },
        ] {
            assert!(config_from(&bad, &state, 15637, ANY, None).is_err(), "{bad:?}");
        }
    }

    #[test]
    fn the_images_query_port() {
        let d = std::env::temp_dir().join(format!("km-ctl-daemon-qp-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        assert_eq!(docker_query_port(None, &d).unwrap(), crate::server::instance::DEFAULT_PORT, "no file yet");
        std::fs::write(d.join(crate::server::game::CONFIG), "{\"queryPort\": 16010, \"saveDirectory\": \"./savegame\", \"logDirectory\": \"./logs\"}").unwrap();
        assert_eq!(docker_query_port(None, &d).unwrap(), 16010);
        assert_eq!(docker_query_port(Some(""), &d).unwrap(), 16010, "blank is unset");
        // compose publishes the port by QUERY_PORT: it wins over a file the image has not synced yet
        assert_eq!(docker_query_port(Some("16020"), &d).unwrap(), 16020);
        for bad in ["80", "port", "70000"] {
            assert!(docker_query_port(Some(bad), &d).unwrap_err().message.contains("QUERY_PORT"), "{bad}");
        }
        let _ = std::fs::remove_dir_all(&d);
    }
}
