//! A rented server's password (or key passphrase), or a control-port login's password, in the system keyring: Linux's
//! Secret Service through `secret-tool` (attributes `application=kiln-launcher service=kiln-<kind> server=<id>`, the
//! secret on its standard input, never in its arguments), Windows' Credential Manager (`Kiln Launcher/<kind>/<id>`).
//! The kind is `rented` ([`store`]) or `control` ([`control_store`]): the same server id in both never shares a slot.
//! Never in a file: without a keyring (or when the player does not want it kept) the secret stays in this launcher's
//! memory until it closes, and the launcher asks again next time. `KILN_NO_KEYRING=1` uses memory only.

use super::Secret;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::sync::{LazyLock, Mutex};

pub trait Keyring: Send + Sync {
    fn get(&self, id: &str) -> Result<Option<Secret>>;
    fn set(&self, id: &str, secret: &Secret) -> Result<()>;
    fn clear(&self, id: &str) -> Result<()>;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Place {
    /// The system keyring: kept across launcher starts.
    Keyring,
    /// This launcher's memory: asked again after a restart.
    Memory,
}

pub struct Secrets {
    ring: Option<Box<dyn Keyring>>,
    memory: Mutex<HashMap<String, Secret>>,
}

impl Secrets {
    pub fn with(ring: Option<Box<dyn Keyring>>) -> Secrets {
        Secrets { ring, memory: Mutex::new(HashMap::new()) }
    }

    pub fn has_keyring(&self) -> bool {
        self.ring.is_some()
    }

    /// The secret for server `id`: this launcher's memory first, then the keyring. A keyring that can't be read
    /// counts as none (the launcher asks).
    pub fn get(&self, id: &str) -> Option<Secret> {
        if let Some(s) = self.memory.lock().unwrap().get(id) {
            return Some(s.clone());
        }
        self.ring.as_ref().and_then(|r| r.get(id).ok().flatten())
    }

    /// Where the secret for `id` is kept now (None: nowhere).
    pub fn place(&self, id: &str) -> Option<Place> {
        if self.memory.lock().unwrap().contains_key(id) {
            return Some(Place::Memory);
        }
        self.ring.as_ref().and_then(|r| r.get(id).ok().flatten()).map(|_| Place::Keyring)
    }

    /// Keeps the secret: in the keyring when `remember` and there is one (checked by reading it back), else in memory.
    pub fn set(&self, id: &str, secret: &Secret, remember: bool) -> Result<Place> {
        if secret.is_empty() {
            // nothing to keep (a key file without a passphrase): none in either place
            self.clear(id)?;
            return Ok(Place::Memory);
        }
        self.memory.lock().unwrap().insert(id.to_string(), secret.clone());
        if remember && let Some(r) = &self.ring {
            r.set(id, secret)?;
            if r.get(id)?.as_ref() != Some(secret) {
                return Err(Error::new(ErrorCode::Io, "The keyring did not keep the password."));
            }
            self.memory.lock().unwrap().remove(id);
            return Ok(Place::Keyring);
        }
        if remember {
            // asked to keep it, and there is no keyring: memory only, said so
            return Ok(Place::Memory);
        }
        if let Some(r) = &self.ring {
            r.clear(id)?;
        }
        Ok(Place::Memory)
    }

    /// Forgets it in both places.
    pub fn clear(&self, id: &str) -> Result<()> {
        self.memory.lock().unwrap().remove(id);
        match &self.ring {
            Some(r) => r.clear(id),
            None => Ok(()),
        }
    }
}

/// The launcher's store for rented servers (service `kiln-rented`).
pub fn store() -> &'static Secrets {
    static S: LazyLock<Secrets> = LazyLock::new(|| Secrets::with(ring_for("rented")));
    &S
}

/// The launcher's store for control-port logins (service `kiln-control`, control-port.md section 4).
pub fn control_store() -> &'static Secrets {
    static S: LazyLock<Secrets> = LazyLock::new(|| Secrets::with(ring_for("control")));
    &S
}

fn ring_for(kind: &'static str) -> Option<Box<dyn Keyring>> {
    let off = std::env::var("KILN_NO_KEYRING").is_ok_and(|v| !v.is_empty() && v != "0");
    if off { None } else { platform(kind) }
}

#[cfg(not(any(target_os = "linux", windows)))]
fn platform(_kind: &'static str) -> Option<Box<dyn Keyring>> {
    None
}

// ---------------------------------------------------------------- Linux: secret-tool

#[cfg(target_os = "linux")]
fn platform(kind: &'static str) -> Option<Box<dyn Keyring>> {
    crate::util::which("secret-tool").map(|exe| Box::new(SecretTool { exe, kind }) as Box<dyn Keyring>)
}

#[cfg(target_os = "linux")]
pub struct SecretTool {
    pub exe: std::path::PathBuf,
    /// `rented` or `control`: the service is `kiln-<kind>`.
    pub kind: &'static str,
}

#[cfg(target_os = "linux")]
impl SecretTool {
    /// secret-tool with a 5 s limit (a keyring waiting for an unlock nobody answers must not hang the launcher).
    fn run(&self, args: &[&str], id: &str, stdin: Option<&str>) -> Result<(bool, String)> {
        use std::io::{Read, Write};
        use std::process::Stdio;
        crate::server::instance::validate_name(id)?;
        let mut child = crate::hostenv::command(&self.exe)
            .args(args)
            .args(["application", "kiln-launcher", "service", &format!("kiln-{}", self.kind), "server", id])
            .stdin(if stdin.is_some() { Stdio::piped() } else { Stdio::null() })
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|e| Error::new(ErrorCode::Unsupported, format!("secret-tool: {e}")))?;
        if let Some(s) = stdin
            && let Some(mut i) = child.stdin.take()
        {
            let _ = i.write_all(s.as_bytes());
        }
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
        loop {
            if let Some(st) = child.try_wait()? {
                let mut out = String::new();
                if let Some(mut o) = child.stdout.take() {
                    let _ = o.read_to_string(&mut out);
                }
                return Ok((st.success(), out));
            }
            if std::time::Instant::now() > deadline {
                let _ = child.kill();
                let _ = child.wait();
                return Err(Error::new(ErrorCode::Timeout, "the keyring did not answer"));
            }
            std::thread::sleep(std::time::Duration::from_millis(30));
        }
    }
}

#[cfg(target_os = "linux")]
impl Keyring for SecretTool {
    fn get(&self, id: &str) -> Result<Option<Secret>> {
        let (ok, out) = self.run(&["lookup"], id, None)?;
        // secret-tool prints the secret as stored (no newline added)
        Ok(ok.then(|| Secret::new(out)).filter(|s| !s.is_empty()))
    }
    fn set(&self, id: &str, secret: &Secret) -> Result<()> {
        let label = format!("--label=Kiln Launcher: {} server {id}", self.kind);
        let (ok, _) = self.run(&["store", &label], id, Some(secret.expose()))?;
        if ok { Ok(()) } else { Err(Error::new(ErrorCode::Unsupported, "the keyring refused the password")) }
    }
    fn clear(&self, id: &str) -> Result<()> {
        let (ok, _) = self.run(&["clear"], id, None)?;
        if ok || self.get(id)?.is_none() { Ok(()) } else { Err(Error::new(ErrorCode::Io, "The keyring could not remove the password.")) }
    }
}

// ---------------------------------------------------------------- Windows: Credential Manager

#[cfg(windows)]
fn platform(kind: &'static str) -> Option<Box<dyn Keyring>> {
    Some(Box::new(WinCred { kind }))
}

#[cfg(windows)]
struct WinCred {
    /// `rented` or `control`: the target is `Kiln Launcher/<kind>/<id>`.
    kind: &'static str,
}

#[cfg(windows)]
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/// Credential Manager's refusal with its Windows error code (1312, ERROR_NO_SUCH_LOGON_SESSION: a session without a
/// signed-in user's credentials, such as an SSH key login), in the message and `detail.winError`.
#[cfg(windows)]
fn cred_error(kind: ErrorCode, what: &str, code: u32) -> Error {
    Error::new(kind, format!("Credential Manager {what} (Windows error {code}).")).with_detail(serde_json::json!({ "winError": code }))
}

#[cfg(windows)]
fn target(kind: &str, id: &str) -> Result<Vec<u16>> {
    crate::server::instance::validate_name(id)?;
    Ok(wide(&format!("Kiln Launcher/{kind}/{id}")))
}

#[cfg(windows)]
impl Keyring for WinCred {
    fn get(&self, id: &str) -> Result<Option<Secret>> {
        use windows_sys::Win32::Security::Credentials::{CRED_TYPE_GENERIC, CREDENTIALW, CredFree, CredReadW};
        let target = target(self.kind, id)?;
        let mut p: *mut CREDENTIALW = std::ptr::null_mut();
        // SAFETY: target is NUL-terminated; on success p points to a CREDENTIALW the API allocated, freed below.
        unsafe {
            if CredReadW(target.as_ptr(), CRED_TYPE_GENERIC, 0, &mut p) == 0 {
                let code = windows_sys::Win32::Foundation::GetLastError();
                return if code == windows_sys::Win32::Foundation::ERROR_NOT_FOUND { Ok(None) } else { Err(cred_error(ErrorCode::Io, "could not read the password", code)) };
            }
            if p.is_null() {
                return Ok(None);
            }
            let c = &*p;
            let blob = if c.CredentialBlobSize == 0 { &[][..] } else { std::slice::from_raw_parts(c.CredentialBlob, c.CredentialBlobSize as usize) };
            let s = String::from_utf8_lossy(blob).into_owned();
            CredFree(p as *const core::ffi::c_void);
            Ok(Some(Secret::new(s)).filter(|s| !s.is_empty()))
        }
    }
    fn set(&self, id: &str, secret: &Secret) -> Result<()> {
        use windows_sys::Win32::Security::Credentials::{CRED_PERSIST_LOCAL_MACHINE, CRED_TYPE_GENERIC, CREDENTIALW, CredWriteW};
        let target = target(self.kind, id)?;
        let user = wide("kiln");
        let mut blob = secret.expose().as_bytes().to_vec();
        // SAFETY: every pointer in the struct outlives the call; CredWriteW copies what it keeps.
        let ok = unsafe {
            let mut c: CREDENTIALW = std::mem::zeroed();
            c.Type = CRED_TYPE_GENERIC;
            c.TargetName = target.as_ptr() as *mut u16;
            c.UserName = user.as_ptr() as *mut u16;
            c.CredentialBlobSize = blob.len() as u32;
            c.CredentialBlob = blob.as_mut_ptr();
            c.Persist = CRED_PERSIST_LOCAL_MACHINE;
            CredWriteW(&c, 0)
        };
        // the code before anything else can change it
        let code = if ok != 0 { 0 } else { unsafe { windows_sys::Win32::Foundation::GetLastError() } };
        blob.fill(0);
        if ok != 0 { Ok(()) } else { Err(cred_error(ErrorCode::Unsupported, "refused the password", code)) }
    }
    fn clear(&self, id: &str) -> Result<()> {
        use windows_sys::Win32::Security::Credentials::{CRED_TYPE_GENERIC, CredDeleteW};
        let target = target(self.kind, id)?;
        // SAFETY: NUL-terminated target.
        let ok = unsafe { CredDeleteW(target.as_ptr(), CRED_TYPE_GENERIC, 0) };
        let code = if ok != 0 { 0 } else { unsafe { windows_sys::Win32::Foundation::GetLastError() } };
        if ok != 0 || code == windows_sys::Win32::Foundation::ERROR_NOT_FOUND { Ok(()) } else { Err(cred_error(ErrorCode::Io, "could not remove the password", code)) }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The real Credential Manager: a control login and a rented server with the same id each have their own
    /// `Kiln Launcher/<kind>/<id>` credential, read back and removed. A session without a user's credentials (an SSH key
    /// login on a runner: Windows error 1312) has no Credential Manager; the test then says so and checks nothing else.
    #[cfg(windows)]
    #[test]
    fn windows_credential_manager_keeps_each_kind_in_its_own_slot() {
        let id = format!("kiln-test-{}", std::process::id());
        let (control, rented) = (WinCred { kind: "control" }, WinCred { kind: "rented" });
        if let Err(e) = control.set(&id, &Secret::new("control-pass")) {
            let code = e.detail.as_ref().and_then(|d| d.get("winError")).and_then(|c| c.as_u64());
            assert_eq!(code, Some(1312), "only a session without credentials may refuse: {e:?}");
            eprintln!("skipped: no Credential Manager in this session ({})", e.message);
            return;
        }
        rented.set(&id, &Secret::new("rented-pass")).unwrap();
        assert_eq!(control.get(&id).unwrap().unwrap().expose(), "control-pass");
        assert_eq!(rented.get(&id).unwrap().unwrap().expose(), "rented-pass");
        // through the store: kept in the keyring, read back, forgotten
        let s = Secrets::with(Some(Box::new(WinCred { kind: "control" })));
        assert_eq!(s.set(&id, &Secret::new("pa ss'w\u{f6}rd"), true).unwrap(), Place::Keyring);
        assert_eq!(s.place(&id), Some(Place::Keyring));
        assert_eq!(s.get(&id).unwrap().expose(), "pa ss'w\u{f6}rd");
        s.clear(&id).unwrap();
        assert!(control.get(&id).unwrap().is_none());
        assert_eq!(rented.get(&id).unwrap().unwrap().expose(), "rented-pass", "the other kind's slot stays");
        rented.clear(&id).unwrap();
        rented.clear(&id).unwrap(); // a second clear finds nothing and is fine
        assert!(control.get("../x").is_err(), "an id that is not a server id is refused");
    }

    #[derive(Default)]
    struct Ring(Mutex<HashMap<String, String>>, bool);
    impl Keyring for Ring {
        fn get(&self, id: &str) -> Result<Option<Secret>> {
            Ok(self.0.lock().unwrap().get(id).map(|s| Secret::new(s.clone())))
        }
        fn set(&self, id: &str, s: &Secret) -> Result<()> {
            if self.1 {
                return Err(Error::new(ErrorCode::Io, "locked"));
            }
            self.0.lock().unwrap().insert(id.into(), s.expose().into());
            Ok(())
        }
        fn clear(&self, id: &str) -> Result<()> {
            self.0.lock().unwrap().remove(id);
            Ok(())
        }
    }

    #[test]
    fn a_password_lives_in_the_keyring_or_in_memory_never_in_a_file() {
        let s = Secrets::with(Some(Box::new(Ring::default())));
        assert_eq!(s.set("gtx", &Secret::new("hunter2"), true).unwrap(), Place::Keyring);
        assert_eq!(s.get("gtx").unwrap().expose(), "hunter2");
        assert_eq!(s.place("gtx"), Some(Place::Keyring));
        // not kept: memory only, and the keyring forgets it
        assert_eq!(s.set("gtx", &Secret::new("other"), false).unwrap(), Place::Memory);
        assert_eq!(s.get("gtx").unwrap().expose(), "other");
        assert_eq!(s.place("gtx"), Some(Place::Memory));
        s.clear("gtx").unwrap();
        assert!(s.get("gtx").is_none());
        // an empty secret (a key without a passphrase) is kept nowhere and asks for nothing
        let e = Secrets::with(Some(Box::new(Ring::default())));
        assert_eq!(e.set("gtx", &Secret::new(""), true).unwrap(), Place::Memory);
        assert!(e.get("gtx").is_none());
        // no keyring: memory, also when asked to keep it
        let m = Secrets::with(None);
        assert_eq!(m.set("gtx", &Secret::new("p"), true).unwrap(), Place::Memory);
        assert_eq!(m.get("gtx").unwrap().expose(), "p");
        // a keyring that refuses: an error, nothing claimed kept
        let locked = Secrets::with(Some(Box::new(Ring(Default::default(), true))));
        assert!(locked.set("gtx", &Secret::new("p"), true).is_err());
        assert_eq!(format!("{:?}", Secret::new("hunter2")), "Secret(..)");
    }

    /// The real adapter against a stand-in secret-tool that logs its arguments: the password goes on standard input,
    /// never into the arguments (a process list shows those), and every slot names the server.
    #[cfg(target_os = "linux")]
    #[test]
    fn secret_tool_gets_the_password_on_stdin_and_the_server_in_its_attributes() {
        use std::os::unix::fs::PermissionsExt;
        let t = crate::library::TempDir::new(&std::env::temp_dir(), "rented-secret-tool").unwrap();
        let d = t.path();
        let script = d.join("secret-tool");
        std::fs::write(&script, format!(
            "#!/bin/sh\nd='{}'\necho \"$@\" >> \"$d/args\"\nop=$1; shift\nkey=\nfor a in \"$@\"; do case \"$a\" in --label=*) ;; *) key=\"$key.$a\";; esac; done\n\
             f=\"$d/slot$key\"\ncase \"$op\" in\n  lookup) [ -f \"$f\" ] && cat \"$f\" || exit 1;;\n  store) cat > \"$f\";;\n  clear) rm -f \"$f\";;\nesac\n",
            d.display())).unwrap();
        std::fs::set_permissions(&script, std::fs::Permissions::from_mode(0o755)).unwrap();
        let ring = SecretTool { exe: script.clone(), kind: "rented" };
        ring.set("ember-isles", &Secret::new("pa ss'word")).unwrap();
        assert_eq!(ring.get("ember-isles").unwrap().unwrap().expose(), "pa ss'word");
        assert!(ring.get("other").unwrap().is_none());
        let args = std::fs::read_to_string(d.join("args")).unwrap();
        assert!(!args.contains("pa ss"), "{args}");
        assert!(args.contains("service kiln-rented server ember-isles"), "{args}");
        ring.clear("ember-isles").unwrap();
        assert!(ring.get("ember-isles").unwrap().is_none());
        assert!(ring.get("../x").is_err(), "an id that is not a server id is refused");
        // a control login with the same server id has its own slot (service kiln-control)
        let control = SecretTool { exe: script, kind: "control" };
        ring.set("ember-isles", &Secret::new("rented-pass")).unwrap();
        control.set("ember-isles", &Secret::new("control-pass")).unwrap();
        assert_eq!(ring.get("ember-isles").unwrap().unwrap().expose(), "rented-pass");
        assert_eq!(control.get("ember-isles").unwrap().unwrap().expose(), "control-pass");
        let args = std::fs::read_to_string(d.join("args")).unwrap();
        assert!(args.contains("service kiln-control server ember-isles"), "{args}");
        assert!(args.contains("--label=Kiln Launcher: control server ember-isles"), "{args}");
    }
}
