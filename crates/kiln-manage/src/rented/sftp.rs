//! SFTP as a [`Transport`] (russh, pure Rust on ring; its SFTP subsystem, russh-sftp). Password, keyboard-interactive
//! with the password (hosts that ask that way), or an OpenSSH key file. The host key is checked before the login:
//! the pinned fingerprint, else none, and an unknown or changed key fails the connection with a [`TrustRequest`] for
//! the player (Kiln keeps its own pins: the player's known_hosts is neither read nor written).

use super::path::{self, RPath};
use super::transport::{Entry, Kind, Transport};
use super::{Auth, PinKind, RentedSpec, Secret, TrustRequest};
use crate::{Error, ErrorCode, Result};
use russh::keys::{HashAlg, PublicKeyOrCertificate};
use std::future::Future;
use std::io::{Read, Write};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncSeekExt, AsyncWriteExt};

const CONNECT: Duration = Duration::from_secs(20);
const CHUNK: usize = 256 * 1024;

struct Check {
    pin: Option<String>,
    seen: Arc<Mutex<Option<TrustRequest>>>,
    /// The server says it is OpenSSH (Windows' too).
    openssh: Arc<AtomicBool>,
}

impl russh::client::Handler for Check {
    type Error = russh::Error;

    async fn check_server_key(&mut self, key: &PublicKeyOrCertificate) -> std::result::Result<bool, Self::Error> {
        let (fp, what) = match key {
            PublicKeyOrCertificate::PublicKey { key, .. } => (key.fingerprint(HashAlg::Sha256).to_string(), key.algorithm().to_string()),
            PublicKeyOrCertificate::Certificate(c) => (c.public_key().fingerprint(HashAlg::Sha256).to_string(), format!("{} certificate", c.algorithm())),
        };
        if self.pin.as_deref() == Some(fp.as_str()) {
            return Ok(true);
        }
        *self.seen.lock().unwrap() = Some(TrustRequest { kind: PinKind::SshHostKey, fingerprint: fp, what: Some(what), reason: None, was: self.pin.clone() });
        Ok(false)
    }

    async fn kex_done(&mut self, _secret: Option<&[u8]>, _names: &russh::Names, session: &mut russh::client::Session) -> std::result::Result<(), Self::Error> {
        self.openssh.store(session.remote_sshid().starts_with(b"SSH-2.0-OpenSSH"), Ordering::Relaxed);
        Ok(())
    }
}

pub struct Sftp {
    spec: RentedSpec,
    secret: Secret,
    rt: tokio::runtime::Runtime,
    conn: Option<(russh::client::Handle<Check>, russh_sftp::client::SftpSession)>,
    base: String,
    openssh: Arc<AtomicBool>,
}

fn sftp_error(what: &str, e: russh_sftp::client::error::Error) -> Error {
    use russh_sftp::client::error::Error as E;
    use russh_sftp::protocol::StatusCode as S;
    match e {
        E::Status(s) => {
            let code = match s.status_code {
                S::NoSuchFile => ErrorCode::NotFound,
                S::PermissionDenied => ErrorCode::Permission,
                S::NoConnection | S::ConnectionLost => ErrorCode::Network,
                S::OpUnsupported => ErrorCode::Unsupported,
                _ => ErrorCode::Io,
            };
            Error::new(code, format!("{what}: {} ({})", s.error_message, s.status_code))
        }
        E::Timeout => Error::new(ErrorCode::Timeout, format!("{what}: the server did not answer")),
        other => Error::new(ErrorCode::Network, format!("{what}: {other}")),
    }
}

fn ssh_error(what: &str, e: russh::Error) -> Error {
    Error::new(ErrorCode::Network, format!("{what}: {e}"))
}

/// A failure during the login: never tried again by the session (a host may lock the account after failed tries).
fn login_error(e: russh::Error) -> Error {
    Error::new(ErrorCode::Refused, format!("the login: {e}"))
}

fn refused_login(spec: &RentedSpec) -> Error {
    Error::new(ErrorCode::AuthFailed, format!("{} refused the login for {}", spec.host, spec.user)).with_detail(serde_json::json!({ "needSecret": true }))
}

impl Sftp {
    pub fn connect(spec: &RentedSpec, secret: &Secret) -> Result<Sftp> {
        let rt = tokio::runtime::Builder::new_current_thread().enable_all().build().map_err(|e| Error::new(ErrorCode::Internal, format!("runtime: {e}")))?;
        let mut s = Sftp { spec: spec.clone(), secret: secret.clone(), rt, conn: None, base: "/".into(), openssh: Default::default() };
        s.open()?;
        Ok(s)
    }

    /// Runs a future on this connection's runtime (on a thread of its own when called from inside another runtime,
    /// as the launcher's blocking tasks are).
    fn run<F>(&self, f: F) -> F::Output
    where
        F: Future + Send,
        F::Output: Send,
    {
        if tokio::runtime::Handle::try_current().is_ok() {
            std::thread::scope(|sc| sc.spawn(|| self.rt.block_on(f)).join().expect("the SFTP thread panicked"))
        } else {
            self.rt.block_on(f)
        }
    }

    fn open(&mut self) -> Result<()> {
        self.conn = None;
        let spec = self.spec.clone();
        let secret = self.secret.clone();
        let seen = Arc::new(Mutex::new(None));
        let check = Check { pin: spec.pin_for(PinKind::SshHostKey).map(|p| p.fingerprint.clone()), seen: seen.clone(), openssh: self.openssh.clone() };
        let key = match &spec.auth {
            Auth::Key { path } => {
                let pass = (!secret.is_empty()).then(|| secret.expose().to_string());
                Some(russh::keys::load_secret_key(path, pass.as_deref()).map_err(|e| {
                    let msg = e.to_string();
                    let low = msg.to_ascii_lowercase();
                    if low.contains("passphrase") || low.contains("decrypt") || low.contains("encrypted") {
                        Error::new(ErrorCode::AuthFailed, format!("the key file {path} needs its passphrase ({msg})")).with_detail(serde_json::json!({ "needSecret": true }))
                    } else {
                        Error::new(ErrorCode::InvalidArgument, format!("the key file {path}: {msg}"))
                    }
                })?)
            }
            Auth::Password => None,
        };
        let r = self.run(async move {
            let config = Arc::new(russh::client::Config {
                inactivity_timeout: Some(Duration::from_secs(300)),
                keepalive_interval: Some(Duration::from_secs(30)),
                ..Default::default()
            });
            let mut h = match tokio::time::timeout(CONNECT, russh::client::connect(config, (spec.host.as_str(), spec.port), check)).await {
                Err(_) => return Err(Error::new(ErrorCode::Timeout, format!("{}:{} did not answer", spec.host, spec.port))),
                Ok(Err(e)) => return Err(seen.lock().unwrap().take().map(TrustRequest::into_error).unwrap_or_else(|| ssh_error(&format!("connecting to {}", spec.host), e))),
                Ok(Ok(h)) => h,
            };
            let ok = match key {
                Some(k) => {
                    let hash = h.best_supported_rsa_hash().await.map_err(login_error)?.flatten();
                    h.authenticate_publickey(spec.user.clone(), russh::keys::PrivateKeyWithHashAlg::new(Arc::new(k), hash)).await.map_err(login_error)?.success()
                }
                None => {
                    // which methods the server takes, so the password is sent once: as a password, or as the answer to
                    // a prompt when the server only asks that way
                    let methods = match h.authenticate_none(spec.user.clone()).await.map_err(login_error)? {
                        russh::client::AuthResult::Success => None,
                        russh::client::AuthResult::Failure { remaining_methods, .. } => Some(remaining_methods),
                    };
                    match methods {
                        None => true,
                        Some(m) if m.contains(&russh::MethodKind::Password) || !m.contains(&russh::MethodKind::KeyboardInteractive) =>
                            h.authenticate_password(spec.user.clone(), secret.expose().to_string()).await.map_err(login_error)?.success(),
                        Some(_) => {
                        let mut r = h.authenticate_keyboard_interactive_start(spec.user.clone(), None::<String>).await.map_err(login_error)?;
                        let mut rounds = 0;
                        loop {
                            match r {
                                russh::client::KeyboardInteractiveAuthResponse::Success => break true,
                                russh::client::KeyboardInteractiveAuthResponse::Failure { .. } => break false,
                                russh::client::KeyboardInteractiveAuthResponse::InfoRequest { prompts, .. } if rounds < 3 => {
                                    rounds += 1;
                                    // one prompt is the password; a server asking more than that once is not answered
                                    if prompts.len() > 1 && rounds > 1 {
                                        break false;
                                    }
                                    let answers = prompts.iter().map(|_| secret.expose().to_string()).collect();
                                    r = h.authenticate_keyboard_interactive_respond(answers).await.map_err(login_error)?;
                                }
                                _ => break false,
                            }
                        }
                        }
                    }
                }
            };
            if !ok {
                return Err(refused_login(&spec));
            }
            let ch = h.channel_open_session().await.map_err(|e| ssh_error("opening SFTP", e))?;
            ch.request_subsystem(true, "sftp").await.map_err(|e| ssh_error("opening SFTP", e))?;
            let sftp = russh_sftp::client::SftpSession::new(ch.into_stream()).await.map_err(|e| sftp_error("opening SFTP", e))?;
            let login = sftp.canonicalize(".").await.unwrap_or_else(|_| "/".into());
            Ok((h, sftp, login))
        });
        let (h, sftp, login) = r?;
        self.base = path::resolve_base(&self.spec.dir, &login);
        self.conn = Some((h, sftp));
        Ok(())
    }

    fn sftp(&self) -> Result<&russh_sftp::client::SftpSession> {
        self.conn.as_ref().map(|c| &c.1).ok_or_else(|| Error::new(ErrorCode::Network, "not connected"))
    }

    fn abs(&self, p: &RPath) -> String {
        path::absolute(&self.base, p)
    }
}

fn kind_of(m: &russh_sftp::client::fs::Metadata) -> Kind {
    let t = m.file_type();
    if t.is_symlink() {
        Kind::Link
    } else if t.is_dir() {
        Kind::Dir
    } else if t.is_file() {
        Kind::File
    } else {
        Kind::Other
    }
}

impl Transport for Sftp {
    fn describe(&self) -> String {
        self.spec.describe()
    }

    fn list(&mut self, dir: &RPath) -> Result<Option<Vec<Entry>>> {
        let abs = self.abs(dir);
        let sftp = self.sftp()?;
        let r = self.run(async { sftp.read_dir(abs.clone()).await });
        match r {
            Ok(rd) => Ok(Some(rd.filter(|e| e.file_name() != "." && e.file_name() != "..").map(|e| {
                let m = e.metadata();
                Entry { name: e.file_name(), kind: kind_of(&m), size: m.size.unwrap_or(0), mtime: m.mtime.map(i64::from) }
            }).collect())),
            Err(e) => {
                // wings (Pterodactyl) answers every listing it can't give with the general failure, also for a folder
                // that isn't there; only a stat says which
                let general = matches!(&e, russh_sftp::client::error::Error::Status(s) if s.status_code == russh_sftp::protocol::StatusCode::Failure);
                let mut e = sftp_error(&format!("listing {dir}"), e);
                if e.code == ErrorCode::NotFound || (general && matches!(self.stat(dir), Ok(None))) {
                    return Ok(None);
                }
                if general {
                    e.message.push_str(". The server gave no reason: check in your host's file manager that this folder opens.");
                }
                Err(e)
            }
        }
    }

    fn stat(&mut self, p: &RPath) -> Result<Option<Entry>> {
        let abs = self.abs(p);
        let sftp = self.sftp()?;
        match self.run(async { sftp.symlink_metadata(abs.clone()).await }) {
            Ok(m) => Ok(Some(Entry { name: p.name().to_string(), kind: kind_of(&m), size: m.size.unwrap_or(0), mtime: m.mtime.map(i64::from) })),
            Err(e) => {
                let e = sftp_error(&format!("reading {p}"), e);
                if e.code == ErrorCode::NotFound { Ok(None) } else { Err(e) }
            }
        }
    }

    fn get(&mut self, p: &RPath, offset: u64, to: &mut dyn Write) -> Result<u64> {
        let abs = self.abs(p);
        let sftp = self.sftp()?;
        let mut file = self.run(async {
            let mut f = sftp.open(abs.clone()).await?;
            f.seek(std::io::SeekFrom::Start(offset)).await.map_err(|e| russh_sftp::client::error::Error::IO(e.to_string()))?;
            Ok::<_, russh_sftp::client::error::Error>(f)
        }).map_err(|e| sftp_error(&format!("reading {p}"), e))?;
        let mut n = 0u64;
        let mut buf = vec![0u8; CHUNK];
        loop {
            let got = self.run(async { file.read(&mut buf).await }).map_err(|e| super::transport::net_error(&format!("reading {p}"), e))?;
            if got == 0 {
                break;
            }
            to.write_all(&buf[..got]).map_err(|e| super::transport::net_error(&format!("reading {p}"), e))?;
            n += got as u64;
        }
        let _ = self.run(async { file.close().await });
        Ok(n)
    }

    fn head(&mut self, p: &RPath, n: usize) -> Result<Option<Vec<u8>>> {
        if self.openssh.load(Ordering::Relaxed) {
            return Ok(None);
        }
        let abs = self.abs(p);
        let sftp = self.sftp()?;
        let what = format!("reading {p}");
        let mut file = self.run(async { sftp.open(abs).await }).map_err(|e| sftp_error(&what, e))?;
        let mut head = Vec::new();
        self.run(async { (&mut file).take(n as u64).read_to_end(&mut head).await }).map_err(|e| super::transport::net_error(&what, e))?;
        let _ = self.run(async { file.close().await });
        Ok(Some(head))
    }

    fn put(&mut self, p: &RPath, offset: u64, from: &mut dyn Read) -> Result<u64> {
        use russh_sftp::protocol::OpenFlags;
        let abs = self.abs(p);
        let sftp = self.sftp()?;
        let flags = if offset == 0 { OpenFlags::WRITE | OpenFlags::CREATE | OpenFlags::TRUNCATE } else { OpenFlags::WRITE };
        let mut file = self.run(async {
            let mut f = sftp.open_with_flags(abs.clone(), flags).await?;
            if offset > 0 {
                f.seek(std::io::SeekFrom::Start(offset)).await.map_err(|e| russh_sftp::client::error::Error::IO(e.to_string()))?;
            }
            Ok::<_, russh_sftp::client::error::Error>(f)
        }).map_err(|e| sftp_error(&format!("writing {p}"), e))?;
        // wings empties a file it opens to write, whatever it was asked: going on would leave zeros before the offset, at
        // the right size. Only a server that still has exactly those bytes is gone on with (more than that can be the
        // broken connection's last writes, landed after the file was emptied).
        if offset > 0 {
            match self.run(async { file.metadata().await }) {
                Ok(m) if m.size == Some(offset) => {}
                // another size, or a server that doesn't say (a lost connection is no answer: it is tried again)
                Ok(_) | Err(russh_sftp::client::error::Error::Status(_)) => {
                    let _ = self.run(async { file.close().await });
                    return Err(Error::new(ErrorCode::Unsupported, format!("writing {p}: the server did not keep what was sent before")));
                }
                Err(e) => return Err(sftp_error(&format!("writing {p}"), e)),
            }
        }
        let mut n = 0u64;
        let mut buf = vec![0u8; CHUNK];
        loop {
            let got = from.read(&mut buf).map_err(|e| super::transport::net_error(&format!("writing {p}"), e))?;
            if got == 0 {
                break;
            }
            self.run(async { file.write_all(&buf[..got]).await }).map_err(|e| super::transport::net_error(&format!("writing {p}"), e))?;
            n += got as u64;
        }
        self.run(async {
            file.flush().await?;
            file.close().await
        }).map_err(|e| super::transport::net_error(&format!("writing {p}"), e))?;
        Ok(n)
    }

    fn mkdir(&mut self, p: &RPath) -> Result<()> {
        let abs = self.abs(p);
        let sftp = self.sftp()?;
        match self.run(async { sftp.create_dir(abs.clone()).await }) {
            Ok(()) => Ok(()),
            Err(e) => {
                if self.stat(p)?.is_some() {
                    return Err(Error::new(ErrorCode::AlreadyExists, format!("{p} exists")));
                }
                Err(sftp_error(&format!("creating {p}"), e))
            }
        }
    }

    fn rename(&mut self, from: &RPath, to: &RPath) -> Result<()> {
        let (f, t) = (self.abs(from), self.abs(to));
        let sftp = self.sftp()?;
        self.run(async { sftp.rename(f, t).await }).map_err(|e| sftp_error(&format!("moving {from} to {to}"), e))
    }

    fn remove_file(&mut self, p: &RPath) -> Result<()> {
        let abs = self.abs(p);
        let sftp = self.sftp()?;
        self.run(async { sftp.remove_file(abs).await }).map_err(|e| sftp_error(&format!("deleting {p}"), e))
    }

    fn remove_dir(&mut self, p: &RPath) -> Result<()> {
        let abs = self.abs(p);
        let sftp = self.sftp()?;
        self.run(async { sftp.remove_dir(abs).await }).map_err(|e| sftp_error(&format!("deleting {p}"), e))
    }

    fn reconnect(&mut self) -> Result<()> {
        if let Some((h, sftp)) = self.conn.take() {
            let _ = self.run(async move {
                let _ = sftp.close().await;
                let _ = h.disconnect(russh::Disconnect::ByApplication, "", "en").await;
            });
        }
        self.open()
    }
}

impl Drop for Sftp {
    fn drop(&mut self) {
        if let Some((h, sftp)) = self.conn.take() {
            let _ = self.run(async move {
                let _ = sftp.close().await;
                let _ = h.disconnect(russh::Disconnect::ByApplication, "", "en").await;
            });
        }
    }
}
