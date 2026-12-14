//! A remote Kiln server's record (docs/kiln/launcher/control-port.md section 10): how the launcher reaches its control
//! port (host, port, login), the key pin it trusts, and the salt and password-hash settings of its last good sign-in.
//! Never the password: that is in the keyring (`rented::secret::control_store`, service `kiln-control`) or this
//! launcher's memory. Kept in `<data>/servers/control/<id>/connection.json` next to the launcher record
//! `<data>/servers/<id>.json` (runner `control`). The port's client is [`crate::control::client`] (feature
//! `control-client`); this part is always built, so every tool lists these servers.

use super::instance::{InstanceKind, ServerInstance, ServerRunner};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

/// The control port's default (control-port.md section 2).
pub const DEFAULT_PORT: u16 = 15637;

/// The password hash a server used at the last good sign-in (`{alg, m, t, p}`; kept as the record shows it, checked by
/// the client against Kiln's floor at every sign-in).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ControlKdf {
    pub alg: String,
    pub m: u32,
    pub t: u32,
    pub p: u32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ControlSpec {
    pub host: String,
    pub port: u16,
    /// The login (`owner` on a new server).
    pub user: String,
    /// `sha256//<base64>` of the server's public key (curl's `--pinnedpubkey` form). Kept only after a good sign-in;
    /// from then on a different key stops the launcher before any login message (control-port.md section 4).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pin: Option<String>,
    /// The login's salt at the last good sign-in (hex).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub salt: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kdf: Option<ControlKdf>,
    /// The server's own name, as its port said it at the last sign-in (`hello.server.name`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
}

impl ControlSpec {
    pub fn validate(&self) -> Result<()> {
        let h = self.host.trim();
        if h.is_empty() || h.len() > 253 || h != self.host || h.starts_with('-')
            || h.chars().any(|c| c.is_whitespace() || c.is_control() || "/\\@?#".contains(c))
        {
            return Err(Error::invalid(format!("{:?} is not a host name or address", self.host)));
        }
        if self.port == 0 {
            return Err(Error::invalid("the port must be 1 to 65535"));
        }
        if !valid_user(&self.user) {
            return Err(Error::invalid("the login is 1 to 64 of A-Z, a-z, 0-9, '.', '_' and '-', not starting with '.' or '-'"));
        }
        if let Some(p) = &self.pin
            && !valid_pin(p)
        {
            return Err(Error::invalid("the pinned key is not sha256//<base64 of 32 bytes>"));
        }
        if let Some(s) = &self.salt
            && (s.len() < 32 || s.len() > 128 || s.len() % 2 != 0 || !s.bytes().all(|c| c.is_ascii_hexdigit()))
        {
            return Err(Error::invalid("the kept salt is not 16 to 64 bytes of hex"));
        }
        if let Some(n) = &self.name
            && (n.chars().count() > 256 || n.chars().any(|c| c.is_control()))
        {
            return Err(Error::invalid("the server's name has control characters or is too long"));
        }
        Ok(())
    }

    /// `host:port` (`[v6]:port` for an IPv6 address).
    pub fn address(&self) -> String {
        if self.host.contains(':') { format!("[{}]:{}", self.host, self.port) } else { format!("{}:{}", self.host, self.port) }
    }

    /// The same server and login: a kept pin, salt and KDF stay valid only then.
    pub fn same_login(&self, other: &ControlSpec) -> bool {
        self.host.eq_ignore_ascii_case(&other.host) && self.port == other.port && self.user == other.user
    }
}

/// A login name (control-port.md section 3): 1 to 64 of `A-Z a-z 0-9 . _ -`, not starting with `.` or `-`.
pub fn valid_user(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 64
        && !name.starts_with(['.', '-'])
        && name.bytes().all(|c| c.is_ascii_alphanumeric() || matches!(c, b'.' | b'_' | b'-'))
}

/// `sha256//` and 44 characters of standard base64 (32 bytes, one `=`).
pub fn valid_pin(pin: &str) -> bool {
    pin.strip_prefix("sha256//").is_some_and(|b| {
        b.len() == 44 && b.ends_with('=') && !b[..43].contains('=') && b[..43].bytes().all(|c| c.is_ascii_alphanumeric() || c == b'+' || c == b'/')
    })
}

pub fn folder(id: &str) -> Result<PathBuf> {
    super::instance::validate_name(id)?;
    Ok(super::instance::registry_dir()?.join("control").join(id))
}

pub fn load(id: &str) -> Result<ControlSpec> {
    let f = folder(id)?.join("connection.json");
    crate::util::read_json(&f)?.ok_or_else(|| Error::not_found(format!("No remote Kiln server '{id}'.")))
}

pub fn save(id: &str, spec: &ControlSpec) -> Result<()> {
    spec.validate()?;
    let d = folder(id)?;
    std::fs::create_dir_all(&d).map_err(crate::util::io_at(&d, "creating"))?;
    crate::util::write_json_atomic(&d.join("connection.json"), spec)
}

pub fn instance(id: &str, name: &str) -> ServerInstance {
    ServerInstance {
        id: id.into(),
        name: name.into(),
        kind: InstanceKind::Remote,
        dir: None,
        port: 0,
        query_port: 0,
        wine: None,
        policy: "ask".into(),
        source: "control".into(),
        remote: None,
        runner: ServerRunner::Control,
        prefix: None,
        backup_dir: None,
        kilnctl: None,
        stop_timeout_s: 90,
    }
}

/// A name a server or a host gave (`hello.server.name`, an address) made fit for the launcher: control characters
/// dropped, spaces at the ends trimmed, at most `max` characters. None when nothing is left.
pub fn clean_name(name: &str, max: usize) -> Option<String> {
    let s: String = name.chars().map(|c| if c.is_control() { ' ' } else { c }).collect();
    let s: String = s.trim().chars().take(max).collect();
    let s = s.trim_end().to_string();
    (!s.is_empty()).then_some(s)
}

fn check_name(name: &str) -> Result<&str> {
    let name = name.trim();
    if name.is_empty() || name.chars().count() > 64 || name.chars().any(|c| c.is_control()) {
        return Err(Error::invalid("server name: 1 to 64 characters"));
    }
    Ok(name)
}

/// Records a new remote Kiln server (after its first good sign-in: `spec` has the pin).
pub fn add(name: &str, spec: &ControlSpec) -> Result<ServerInstance> {
    spec.validate()?;
    let name = check_name(name)?;
    let taken: Vec<String> = super::instance::list()?.into_iter().map(|s| s.id).collect();
    // the id comes from the name (as a rented server's); a name without a letter or digit gets "kiln-server"
    let slug = if name.bytes().any(|c| c.is_ascii_alphanumeric()) { name } else { "kiln-server" };
    let id = super::rented::new_id(slug, &taken);
    save(&id, spec)?;
    let s = instance(&id, name);
    if let Err(e) = super::instance::record(&s) {
        let _ = std::fs::remove_dir_all(folder(&id)?);
        return Err(e);
    }
    Ok(s)
}

/// Changes the connection (and the launcher's name for it). `spec` is what a sign-in to the new connection just
/// confirmed: the caller signs in first, and its pin, salt and KDF are kept as they are (another login or address to the
/// same server keeps the same key, so a pin equal to the old one is right, not stale). A spec without a pin keeps no
/// salt or KDF either.
pub fn update(id: &str, name: Option<&str>, spec: &ControlSpec) -> Result<ServerInstance> {
    let mut s = super::instance::get(id)?;
    if s.runner != ServerRunner::Control {
        return Err(Error::new(ErrorCode::Unsupported, format!("{id} is not a remote Kiln server")));
    }
    load(id)?;
    let mut spec = spec.clone();
    if spec.pin.is_none() {
        spec.salt = None;
        spec.kdf = None;
    }
    let name = name.map(check_name).transpose()?;
    save(id, &spec)?;
    if let Some(n) = name {
        s.name = n.to_string();
        super::instance::record(&s)?;
    }
    Ok(s)
}

/// After a good sign-in: the pin (first link, or a changed key the user trusted), the salt and KDF it used, the name
/// the server gave. Nothing is written when nothing changed.
pub fn remember_login(id: &str, pin: &str, salt: &str, kdf: ControlKdf, server_name: Option<&str>) -> Result<ControlSpec> {
    let mut spec = load(id)?;
    let before = spec.clone();
    spec.pin = Some(pin.to_string());
    spec.salt = Some(salt.to_string());
    spec.kdf = Some(kdf);
    if let Some(n) = server_name.and_then(|n| clean_name(n, 256)) {
        spec.name = Some(n);
    }
    if spec != before {
        save(id, &spec)?;
    }
    Ok(spec)
}

/// Forgets what this PC keeps for the server (the connection record), never anything on the server.
pub fn forget_files(id: &str) -> Result<()> {
    let d = folder(id)?;
    if d.exists() {
        std::fs::remove_dir_all(&d).map_err(crate::util::io_at(&d, "deleting"))?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    const PIN: &str = "sha256//q83vEjRWeJCrze8SNFZ4kKvN7xI0VniQq83vEjRWeJA=";

    fn spec() -> ControlSpec {
        ControlSpec { host: "203.0.113.7".into(), port: DEFAULT_PORT, user: "owner".into(), pin: Some(PIN.into()),
            salt: Some("00".repeat(16)), kdf: Some(ControlKdf { alg: "argon2id".into(), m: 65536, t: 3, p: 1 }), name: None }
    }

    #[test]
    fn a_record_has_a_host_a_login_and_maybe_a_pin_never_a_password() {
        spec().validate().unwrap();
        let json = serde_json::to_string(&spec()).unwrap();
        assert!(json.contains("\"pin\":\"sha256//") && !json.to_lowercase().contains("password"), "{json}");
        for bad in [
            ControlSpec { host: "a b".into(), ..spec() },
            ControlSpec { host: "".into(), ..spec() },
            ControlSpec { host: "x/y".into(), ..spec() },
            ControlSpec { port: 0, ..spec() },
            ControlSpec { user: "".into(), ..spec() },
            ControlSpec { user: "-owner".into(), ..spec() },
            ControlSpec { user: "own er".into(), ..spec() },
            ControlSpec { pin: Some("SHA256:abc".into()), ..spec() },
            ControlSpec { pin: Some("sha256//short=".into()), ..spec() },
            ControlSpec { salt: Some("00".repeat(8)), ..spec() },
            ControlSpec { salt: Some("zz".repeat(16)), ..spec() },
        ] {
            assert!(bad.validate().is_err(), "{bad:?}");
        }
        // older records without the optional parts read fine
        let old: ControlSpec = serde_json::from_str(r#"{"host":"h.example","port":15637,"user":"owner"}"#).unwrap();
        old.validate().unwrap();
        assert_eq!(old.pin, None);
    }

    #[test]
    fn a_name_a_server_gives_is_made_fit_for_the_launcher() {
        assert_eq!(clean_name("  Ember Isles  ", 64).as_deref(), Some("Ember Isles"));
        assert_eq!(clean_name("a\u{7}b\nc", 64).as_deref(), Some("a b c"));
        assert_eq!(clean_name(&"x".repeat(300), 64).map(|n| n.chars().count()), Some(64));
        assert_eq!(clean_name("\u{1b}[31m", 64).as_deref(), Some("[31m"));
        assert_eq!(clean_name(" \t\n ", 64), None);
        // what comes out always passes the record's own checks
        let long = clean_name(&"\u{e9}".repeat(400), 256).unwrap();
        ControlSpec { name: Some(long), ..spec() }.validate().unwrap_or_else(|e| panic!("{e:?}"));
        assert!(check_name(&clean_name(&"n".repeat(200), 64).unwrap()).is_ok());
    }

    #[test]
    fn the_address_brackets_ipv6_and_a_login_is_host_port_and_user() {
        assert_eq!(spec().address(), "203.0.113.7:15637");
        assert_eq!(ControlSpec { host: "2001:db8::7".into(), ..spec() }.address(), "[2001:db8::7]:15637");
        assert!(spec().same_login(&ControlSpec { host: "203.0.113.7".into(), pin: None, ..spec() }));
        assert!(!spec().same_login(&ControlSpec { user: "ops".into(), ..spec() }));
        assert!(!spec().same_login(&ControlSpec { port: 15638, ..spec() }));
    }
}
