//! A rented server's record: the connection (host, port, protocol, login, game folder, pinned key), never its secret.
//! Kept in `<data>/servers/rented/<id>/connection.json` next to the launcher record `<data>/servers/<id>.json` (runner
//! `rented`). The transfers themselves are in [`crate::rented`] (feature `rented`); this part is always built, so every
//! tool lists rented servers.

use super::instance::{InstanceKind, ServerInstance, ServerRunner};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

/// How the launcher reaches the host's files.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum Protocol {
    /// SSH file transfer (Pterodactyl-based panels use it, usually on port 2022).
    Sftp,
    /// FTP that switches to TLS (`AUTH TLS`) before the login.
    FtpsExplicit,
    /// FTP inside TLS from the first byte (usually port 990).
    FtpsImplicit,
    /// Unencrypted FTP: password and files can be read on the way. Only with [`RentedSpec::plain_ok`].
    Ftp,
}

impl Protocol {
    pub fn default_port(self) -> u16 {
        match self {
            Protocol::Sftp => 22,
            Protocol::FtpsExplicit | Protocol::Ftp => 21,
            Protocol::FtpsImplicit => 990,
        }
    }
    pub fn scheme(self) -> &'static str {
        match self {
            Protocol::Sftp => "sftp",
            Protocol::FtpsExplicit => "ftps (explicit)",
            Protocol::FtpsImplicit => "ftps (implicit)",
            Protocol::Ftp => "ftp",
        }
    }
    pub fn is_ftp(self) -> bool {
        !matches!(self, Protocol::Sftp)
    }
}

/// How the login proves itself. The secret (password, or the key file's passphrase) is never in the record.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", tag = "kind")]
pub enum Auth {
    Password,
    /// An OpenSSH private key file on this PC (SFTP only); its passphrase, when it has one, is the secret.
    Key { path: String },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum PinKind {
    SshHostKey,
    TlsCert,
}

/// A host key or certificate the player accepted (trust on first use, as ssh's known_hosts).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Pin {
    pub kind: PinKind,
    /// `SHA256:<base64>` (OpenSSH's form; for a certificate, of its DER bytes).
    pub fingerprint: String,
    /// The key's algorithm (`ssh-ed25519`) or the certificate's subject, for the player.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub what: Option<String>,
    /// When the player accepted it (RFC 3339).
    pub accepted: String,
}

/// What a connection found that needs the player's yes: an SSH host key or a TLS certificate nobody vouches for (first
/// use), or one that changed since it was pinned. The error's detail (`ErrorCode::ConsentRequired`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TrustRequest {
    pub kind: PinKind,
    pub fingerprint: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub what: Option<String>,
    /// Why the system does not trust it (a TLS certificate: self-signed, expired, another host's name).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    /// The fingerprint pinned before, when this one replaced it (a reinstalled host, or someone in between).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub was: Option<String>,
}

impl TrustRequest {
    pub fn into_error(self) -> Error {
        let what = match self.kind { PinKind::SshHostKey => "SSH host key", PinKind::TlsCert => "TLS certificate" };
        let message = match &self.was {
            Some(was) => format!("The server's {what} changed (was {was}, now {}). Check with your host before you trust it.", self.fingerprint),
            None => format!("The server's {what} is not known yet ({}): check it and trust it once.", self.fingerprint),
        };
        Error::new(ErrorCode::ConsentRequired, message).with_detail(serde_json::json!({ "trust": self }))
    }
    pub fn pin(&self) -> Pin {
        Pin { kind: self.kind, fingerprint: self.fingerprint.clone(), what: self.what.clone(), accepted: crate::util::now_rfc3339() }
    }
}

/// A rented server's connection (no secret in it).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RentedSpec {
    pub host: String,
    pub port: u16,
    pub protocol: Protocol,
    pub user: String,
    pub auth: Auth,
    /// The game folder (the one with enshrouded_server.exe) as the host's file access shows it: `/` when the login
    /// starts there, an absolute path, or one relative to where the login starts.
    pub dir: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pin: Option<Pin>,
    /// Plain FTP only: the player accepted that the password and the files travel unencrypted.
    #[serde(default)]
    pub plain_ok: bool,
    /// The most the launcher sends or reads per second, in KiB (0: no limit), for hosts that share a line.
    #[serde(default)]
    pub limit_kib: u32,
    /// The host's control panel (where the server is restarted), shown as a link.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub panel_url: Option<String>,
}

/// A host panel link the launcher keeps and opens: an http(s) address of at most 2048 characters, no space or control.
fn panel_ok(u: &str) -> bool {
    (u.starts_with("https://") || u.starts_with("http://")) && u.len() <= 2048 && !u.chars().any(|c| c.is_whitespace() || c.is_control())
}

impl RentedSpec {
    /// The saved host panel link, for "Open host panel": http or https (many LAN panels are http), checked again here
    /// because the record is a file a player can edit.
    pub fn panel_link(&self) -> Result<&str> {
        let u = self.panel_url.as_deref()
            .ok_or_else(|| Error::not_found("this server has no host panel link; add one in its connection settings"))?;
        if !panel_ok(u) {
            return Err(Error::invalid("the host panel link must be an http(s) address"));
        }
        Ok(u)
    }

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
        if self.user.is_empty() || self.user.len() > 256 || self.user.chars().any(|c| c.is_control()) {
            return Err(Error::invalid("the user name is empty or has control characters"));
        }
        if let Auth::Key { path } = &self.auth {
            if self.protocol != Protocol::Sftp {
                return Err(Error::invalid("a key file signs in over SFTP only"));
            }
            if path.trim().is_empty() || path.chars().any(|c| c.is_control()) {
                return Err(Error::invalid("the key file is not a path"));
            }
        }
        if self.protocol == Protocol::Ftp && !self.plain_ok {
            return Err(Error::new(ErrorCode::ConsentRequired,
                "Plain FTP sends the password and every file unencrypted: confirm that you want it, or use SFTP or FTPS."));
        }
        check_base(&self.dir)?;
        if let Some(u) = &self.panel_url
            && !panel_ok(u)
        {
            return Err(Error::invalid("the host panel link must be an http(s) address"));
        }
        if let Some(p) = &self.pin {
            let want = if self.protocol == Protocol::Sftp { PinKind::SshHostKey } else { PinKind::TlsCert };
            if p.kind != want || !p.fingerprint.starts_with("SHA256:") {
                return Err(Error::invalid("the pinned key does not fit this protocol"));
            }
        }
        Ok(())
    }

    /// `sftp://user@host:2022/srv` for messages (no secret).
    pub fn describe(&self) -> String {
        let scheme = match self.protocol { Protocol::Sftp => "sftp", Protocol::FtpsExplicit | Protocol::FtpsImplicit => "ftps", Protocol::Ftp => "ftp" };
        format!("{scheme}://{}@{}:{}{}{}", self.user, self.host, self.port, if self.dir.starts_with('/') { "" } else { "/" }, self.dir)
    }

    /// The pin of the kind this protocol uses.
    pub fn pin_for(&self, kind: PinKind) -> Option<&Pin> {
        self.pin.as_ref().filter(|p| p.kind == kind)
    }
}


/// The game folder as the player typed it: `/`, an absolute path, or one relative to the login's folder. No `..`, no
/// drive colon, no backslash, no control characters.
pub fn check_base(dir: &str) -> Result<()> {
    if dir.len() > 1024 || dir.chars().any(|c| c.is_control()) || dir.contains('\\') {
        return Err(Error::invalid(format!("{dir:?} is not a folder path on the host (use / between folders)")));
    }
    for seg in dir.split('/').filter(|s| !s.is_empty()) {
        if seg == ".." || seg.contains(':') {
            return Err(Error::invalid(format!("{dir:?}: the game folder may not use '..' or a drive letter")));
        }
    }
    Ok(())
}

/// `<data>/servers/rented/<id>`: the connection, the mirror, plans, the journal.
pub fn folder(id: &str) -> Result<PathBuf> {
    super::instance::validate_name(id)?;
    Ok(super::instance::registry_dir()?.join("rented").join(id))
}

/// The connection of rented server `id`.
pub fn load(id: &str) -> Result<RentedSpec> {
    let f = folder(id)?.join("connection.json");
    crate::util::read_json(&f)?.ok_or_else(|| Error::not_found(format!("No rented server '{id}'.")))
}

/// Saves the connection (validated).
pub fn save(id: &str, spec: &RentedSpec) -> Result<()> {
    spec.validate()?;
    let d = folder(id)?;
    std::fs::create_dir_all(&d).map_err(crate::util::io_at(&d, "creating"))?;
    crate::util::write_json_atomic(&d.join("connection.json"), spec)
}

/// The launcher record of a rented server (no folder on this PC, nothing to start).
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
        source: "rented".into(),
        remote: None,
        runner: ServerRunner::Rented,
        prefix: None,
        backup_dir: None,
        kilnctl: None,
        stop_timeout_s: 90,
    }
}

/// An id for `name` that no server has yet ("Ember Isles (GTX)" -> "ember-isles-gtx").
pub fn new_id(name: &str, taken: &[String]) -> String {
    let base: String = name.to_ascii_lowercase().chars().map(|c| if c.is_ascii_alphanumeric() { c } else { '-' }).collect::<String>();
    let base: String = base.split('-').filter(|s| !s.is_empty()).collect::<Vec<_>>().join("-").chars().take(40).collect();
    let base = if base.is_empty() { "rented".to_string() } else { base };
    let mut id = base.clone();
    let mut n = 2;
    while taken.contains(&id) {
        id = format!("{base}-{n}");
        n += 1;
    }
    id
}

/// Links a rented server: its record and its connection. The connection is not tried here (the launcher tries it
/// first, with the secret).
pub fn add(name: &str, spec: &RentedSpec) -> Result<ServerInstance> {
    spec.validate()?;
    let name = name.trim();
    if name.is_empty() || name.len() > 64 {
        return Err(Error::invalid("server name: 1 to 64 characters"));
    }
    let taken: Vec<String> = super::instance::list()?.into_iter().map(|s| s.id).collect();
    let id = new_id(name, &taken);
    save(&id, spec)?;
    let s = instance(&id, name);
    if let Err(e) = super::instance::record(&s) {
        let _ = std::fs::remove_dir_all(folder(&id)?);
        return Err(e);
    }
    Ok(s)
}

/// Changes a linked server's connection (and name). A changed host, port or protocol drops the pinned key (a key
/// belongs to the server, not to the login).
pub fn update(id: &str, name: Option<&str>, spec: &RentedSpec) -> Result<ServerInstance> {
    let mut s = super::instance::get(id)?;
    if s.runner != ServerRunner::Rented {
        return Err(Error::new(ErrorCode::Unsupported, format!("{id} is not a rented server")));
    }
    let old = load(id)?;
    let mut spec = spec.clone();
    if !same_host(&old, &spec) && spec.pin == old.pin {
        spec.pin = None;
    }
    save(id, &spec)?;
    forget_host_quirks(&folder(id)?, &old, &spec);
    if let Some(n) = name.map(str::trim).filter(|n| !n.is_empty()) {
        if n.len() > 64 {
            return Err(Error::invalid("server name: 1 to 64 characters"));
        }
        s.name = n.to_string();
        super::instance::record(&s)?;
    }
    Ok(s)
}

/// The same server behind both connections (its key, and what the launcher learned about it, stay).
fn same_host(a: &RentedSpec, b: &RentedSpec) -> bool {
    a.host == b.host && a.port == b.port && a.protocol == b.protocol
}

/// What the launcher learned about a host (`host.json`, crate::rented::quirks: it refuses temporary names, the gap
/// between data connections) belongs to that host: a changed host, port or protocol forgets it, as it drops the key.
fn forget_host_quirks(dir: &std::path::Path, old: &RentedSpec, new: &RentedSpec) {
    if !same_host(old, new) {
        let _ = std::fs::remove_file(dir.join("host.json"));
    }
}

/// Removes what the launcher keeps for a rented server on this PC (connection, mirror, plans). Nothing on the host
/// changes; the backups of its changes stay in `<data>/backups/rented/<id>`.
pub fn forget_files(id: &str) -> Result<()> {
    let d = folder(id)?;
    // a change that runs holds the server's lock (crate::rented::mirror::Layout::lock): its journal must stay
    if let Ok(f) = std::fs::OpenOptions::new().read(true).write(true).open(d.join(".lock")) {
        match f.try_lock() {
            // unlocked, not only closed (crate::util::LockedFile): a program another thread starts meanwhile keeps a copy
            Ok(()) => drop(crate::util::LockedFile(f)),
            Err(std::fs::TryLockError::WouldBlock) => return Err(Error::new(ErrorCode::Busy, "A change to this server is running: remove it when it is done.")),
            Err(std::fs::TryLockError::Error(e)) => return Err(crate::util::io_at(&d, "locking")(e)),
        }
    }
    if d.exists() {
        std::fs::remove_dir_all(&d).map_err(crate::util::io_at(&d, "deleting"))?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn spec() -> RentedSpec {
        RentedSpec {
            host: "203.0.113.7".into(), port: 8821, protocol: Protocol::FtpsExplicit, user: "u1".into(), auth: Auth::Password,
            dir: "/".into(), pin: None, plain_ok: false, limit_kib: 0, panel_url: Some("https://panel.example/".into()),
        }
    }

    #[test]
    fn a_connection_is_checked_before_it_is_kept() {
        spec().validate().unwrap();
        for bad in [
            RentedSpec { host: "-oProxyCommand=x".into(), ..spec() },
            RentedSpec { host: "a b".into(), ..spec() },
            RentedSpec { host: "user@host".into(), ..spec() },
            RentedSpec { port: 0, ..spec() },
            RentedSpec { user: "".into(), ..spec() },
            RentedSpec { dir: "/srv/../etc".into(), ..spec() },
            RentedSpec { panel_url: Some("javascript:alert(1)".into()), ..spec() },
            RentedSpec { auth: Auth::Key { path: "/k".into() }, ..spec() },
        ] {
            assert!(bad.validate().is_err(), "{bad:?}");
        }
        // plain FTP needs the player's yes
        let plain = RentedSpec { protocol: Protocol::Ftp, ..spec() };
        assert_eq!(plain.validate().unwrap_err().code, ErrorCode::ConsentRequired);
        RentedSpec { plain_ok: true, ..plain }.validate().unwrap();
        // a pin of the other protocol's kind is refused
        let pin = Pin { kind: PinKind::SshHostKey, fingerprint: "SHA256:x".into(), what: None, accepted: "now".into() };
        assert!(RentedSpec { pin: Some(pin.clone()), ..spec() }.validate().is_err());
        RentedSpec { pin: Some(pin), protocol: Protocol::Sftp, ..spec() }.validate().unwrap();
    }

    #[test]
    fn the_saved_panel_link_opens_http_too() {
        assert_eq!(spec().panel_link().unwrap(), "https://panel.example/");
        // many LAN panels are http: the form takes them, and the button opens them
        let lan = RentedSpec { panel_url: Some("http://192.168.1.20:8080/".into()), ..spec() };
        lan.validate().unwrap();
        assert_eq!(lan.panel_link().unwrap(), "http://192.168.1.20:8080/");
        assert_eq!(RentedSpec { panel_url: None, ..spec() }.panel_link().unwrap_err().code, ErrorCode::NotFound);
        // a record edited by hand: never anything but an http(s) address
        for bad in ["javascript:alert(1)", "file:///C:/Windows/System32/calc.exe", "http://a b", "https://x\n", "HTTPS-ish://x"] {
            assert!(RentedSpec { panel_url: Some(bad.into()), ..spec() }.panel_link().is_err(), "{bad}");
        }
    }

    #[test]
    fn what_was_learned_about_a_host_goes_when_the_connection_names_another() {
        let d = std::env::temp_dir().join(format!("km-rented-quirks-{}", std::process::id()));
        std::fs::create_dir_all(&d).unwrap();
        let q = d.join("host.json");
        std::fs::write(&q, br#"{"directUpload":true,"paceMs":2000}"#).unwrap();
        // the same host, another login or speed limit: kept
        forget_host_quirks(&d, &spec(), &RentedSpec { user: "u2".into(), limit_kib: 64, ..spec() });
        assert!(q.is_file());
        for other in [RentedSpec { host: "198.51.100.9".into(), ..spec() }, RentedSpec { port: 21, ..spec() }, RentedSpec { protocol: Protocol::FtpsImplicit, ..spec() }] {
            std::fs::write(&q, b"{}").unwrap();
            forget_host_quirks(&d, &spec(), &other);
            assert!(!q.exists(), "{other:?}");
        }
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn the_record_holds_no_secret_and_ids_come_from_the_name() {
        let text = serde_json::to_string(&spec()).unwrap();
        assert!(!text.to_ascii_lowercase().contains("password\":"), "{text}");
        assert_eq!(new_id("Ember Isles (GTX)", &[]), "ember-isles-gtx");
        assert_eq!(new_id("Ember Isles", &["ember-isles".into()]), "ember-isles-2");
        assert_eq!(new_id("!!!", &[]), "rented");
    }
}
