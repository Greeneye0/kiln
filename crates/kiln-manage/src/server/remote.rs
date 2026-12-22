//! Remote servers over SSH (the user's ssh config and agent; Kiln stores no keys or passwords). Every call is
//! non-interactive (`-o BatchMode=yes`): a host that needs a password fails with ErrorCode::Network instead of
//! prompting. Remote machines are expected to be Linux (POSIX shell, `cat`).

use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::process::{Command, Stdio};
use std::time::Duration;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RemoteSpec {
    /// ssh destination as the user's ssh config knows it (host alias or user@host).
    pub host: String,
    #[serde(default)]
    pub port: Option<u16>,
    /// The server folder on the remote machine.
    pub dir: String,
    /// kilnctl instance name there, when it uses kilnctl.
    #[serde(default)]
    pub instance: Option<String>,
}

impl RemoteSpec {
    /// Refuses destinations ssh would read as options, and relative or odd server folders.
    pub fn validate(&self) -> Result<()> {
        let h = &self.host;
        if h.is_empty() || h.starts_with('-') || h.len() > 255 || h.chars().any(|c| c.is_whitespace() || c.is_control()) {
            return Err(Error::invalid(format!("ssh host {h:?} is not a host name or alias")));
        }
        if !self.dir.starts_with('/') || self.dir.contains('\0') || self.dir.contains('\n') {
            return Err(Error::invalid(format!("remote server folder {:?} must be an absolute path", self.dir)));
        }
        Ok(())
    }

    /// `ssh -o BatchMode=yes [-p port] [extra...] <host>`, ready for the remote command.
    pub fn ssh(&self, extra: &[&str]) -> Command {
        let mut c = crate::hostenv::command(ssh_program());
        c.args(["-o", "BatchMode=yes", "-o", "ConnectTimeout=10"]);
        if let Some(p) = self.port {
            c.args(["-p", &p.to_string()]);
        }
        c.args(extra);
        c.arg("--").arg(&self.host);
        c.stdin(Stdio::null());
        c
    }

    fn path(&self, relative: &str) -> Result<String> {
        if relative.is_empty() || relative.starts_with('/') || relative.split('/').any(|s| s == "..") {
            return Err(Error::invalid(format!("{relative:?} must be a relative path inside the server folder")));
        }
        Ok(format!("{}/{}", self.dir.trim_end_matches('/'), relative))
    }
}

/// The ssh client: `$KILN_SSH` when set (tests, an unusual install), else `ssh` from PATH.
pub fn ssh_program() -> std::ffi::OsString {
    std::env::var_os("KILN_SSH").filter(|s| !s.is_empty()).unwrap_or_else(|| "ssh".into())
}

/// POSIX shell single-quoting.
pub fn sh_quote(s: &str) -> String {
    if !s.is_empty() && s.chars().all(|c| c.is_ascii_alphanumeric() || "-_./:=@%+,".contains(c)) {
        return s.to_string();
    }
    format!("'{}'", s.replace('\'', "'\\''"))
}

/// Runs a command on the remote machine (`ssh -o BatchMode=yes`, each argument shell-quoted), returns stdout.
pub fn run(remote: &RemoteSpec, args: &[&str]) -> Result<String> {
    let out = run_bytes(remote, args, Duration::from_secs(60))?;
    Ok(String::from_utf8_lossy(&out).into_owned())
}

fn run_bytes(remote: &RemoteSpec, args: &[&str], timeout: Duration) -> Result<Vec<u8>> {
    remote.validate()?;
    let line = args.iter().map(|a| sh_quote(a)).collect::<Vec<_>>().join(" ");
    let mut cmd = remote.ssh(&[]);
    cmd.arg(line).stdout(Stdio::piped()).stderr(Stdio::piped());
    finished(remote, cmd.spawn(), timeout)
}

/// What the started ssh printed, once it has ended well.
fn finished(remote: &RemoteSpec, child: std::io::Result<std::process::Child>, timeout: Duration) -> Result<Vec<u8>> {
    let child = child.map_err(|e| Error::new(ErrorCode::Network, format!("cannot run ssh: {e}")))?;
    let out = wait_with_timeout(child, timeout)?;
    if !out.status.success() {
        let err = String::from_utf8_lossy(&out.stderr).trim().to_string();
        // the remote command's own failure ("No such file") vs ssh's (exit 255)
        let code = if out.status.code() == Some(255) { ErrorCode::Network } else if err.contains("No such file") { ErrorCode::NotFound } else { ErrorCode::Io };
        return Err(Error::new(code, format!("ssh {}: {}", remote.host, if err.is_empty() { format!("exit {}", out.status) } else { err })));
    }
    Ok(out.stdout)
}

fn wait_with_timeout(mut child: std::process::Child, timeout: Duration) -> Result<std::process::Output> {
    use std::io::Read;
    let mut stdout = child.stdout.take();
    let mut stderr = child.stderr.take();
    let t_out = std::thread::spawn(move || {
        let mut b = Vec::new();
        if let Some(s) = stdout.as_mut() {
            let _ = s.read_to_end(&mut b);
        }
        b
    });
    let t_err = std::thread::spawn(move || {
        let mut b = Vec::new();
        if let Some(s) = stderr.as_mut() {
            let _ = s.read_to_end(&mut b);
        }
        b
    });
    let start = std::time::Instant::now();
    let status = loop {
        if let Some(st) = child.try_wait()? {
            break st;
        }
        if start.elapsed() > timeout {
            let _ = child.kill();
            let _ = child.wait();
            return Err(Error::new(ErrorCode::Timeout, format!("ssh did not finish within {} s", timeout.as_secs())));
        }
        std::thread::sleep(Duration::from_millis(20));
    };
    Ok(std::process::Output { status, stdout: t_out.join().unwrap_or_default(), stderr: t_err.join().unwrap_or_default() })
}

/// Reads a remote file (e.g. kiln/data/kiln-admin/endpoint.json), relative to the server folder.
pub fn read_file(remote: &RemoteSpec, relative: &str) -> Result<Vec<u8>> {
    let path = remote.path(relative)?;
    run_bytes(remote, &["cat", "--", &path], Duration::from_secs(30))
}

/// Reads a remote file by its absolute path (a profile's data folder may be outside the server folder).
pub fn read_abs_file(remote: &RemoteSpec, path: &str) -> Result<Vec<u8>> {
    if !path.starts_with('/') || path.contains('\0') || path.contains('\n') || path.split('/').any(|s| s == "..") {
        return Err(Error::invalid(format!("{path:?} must be an absolute path on the server")));
    }
    run_bytes(remote, &["cat", "--", path], Duration::from_secs(30))
}

/// The staged-update folder, the only place this module writes to on another computer.
const INCOMING: &str = "kiln/staged/incoming";

/// Writes one file under `kiln/staged/incoming` (`cat > file`, its folders made first).
pub fn write_incoming(remote: &RemoteSpec, relative: &str, data: &[u8]) -> Result<()> {
    let path = remote.path(&format!("{INCOMING}/{relative}"))?;
    let folder = path.rsplit_once('/').map_or("/", |(folder, _)| folder);
    write_with(remote, &format!("mkdir -p -- {} && cat > {}", sh_quote(folder), sh_quote(&path)), data)
}

/// Removes what [`write_incoming`] put there.
pub fn remove_incoming(remote: &RemoteSpec, name: &str) -> Result<()> {
    if name.is_empty() || name.contains('/') || name == "." || name == ".." {
        return Err(Error::invalid(format!("{name:?} is not one folder or file under {INCOMING}")));
    }
    let path = remote.path(&format!("{INCOMING}/{name}"))?;
    run(remote, &["rm", "-rf", "--", &path]).map(|_| ())
}

/// The files below `relative` in the server folder, '/'-separated from it; none when there is no such folder.
pub fn list_files(remote: &RemoteSpec, relative: &str) -> Result<Vec<String>> {
    let path = remote.path(relative)?;
    remote.validate()?;
    let line = format!("cd -- {} 2>/dev/null || exit 0; find . -type f", sh_quote(&path));
    let mut cmd = remote.ssh(&[]);
    cmd.arg(line).stdout(Stdio::piped()).stderr(Stdio::piped());
    let out = finished(remote, cmd.spawn(), Duration::from_secs(60))?;
    Ok(String::from_utf8_lossy(&out).lines().filter_map(|l| l.strip_prefix("./")).map(str::to_string).collect())
}

/// Writes `relative` in the server folder, which is one of its settings files.
pub fn write_config(remote: &RemoteSpec, relative: &str, data: &[u8]) -> Result<()> {
    let path = remote.path(&format!("kiln/config/{relative}"))?;
    let folder = path.rsplit_once('/').map_or("/", |(folder, _)| folder);
    let tmp = format!("{path}.kiln-tmp");
    write_with(remote, &format!("mkdir -p -- {} && cat > {} && mv -- {} {}", sh_quote(folder), sh_quote(&tmp), sh_quote(&tmp), sh_quote(&path)), data)
}

/// Runs `line` on the remote machine with `data` as its input.
fn write_with(remote: &RemoteSpec, line: &str, data: &[u8]) -> Result<()> {
    use std::io::Write;
    remote.validate()?;
    let mut cmd = remote.ssh(&[]);
    cmd.arg(line).stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped());
    let mut child = cmd.spawn().map_err(|e| Error::new(ErrorCode::Network, format!("cannot run ssh: {e}")))?;
    let input = child.stdin.take();
    let data = data.to_vec();
    // (written beside the wait: a full pipe must not hold the deadline up)
    let writer = std::thread::spawn(move || input.map_or(Ok(()), |mut s| s.write_all(&data)));
    finished(remote, Ok(child), Duration::from_secs(600))?;
    writer.join().unwrap_or(Ok(())).map_err(|e| Error::new(ErrorCode::Network, format!("ssh {}: {e}", remote.host)))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn quoting_and_validation() {
        assert_eq!(sh_quote("a/b.json"), "a/b.json");
        assert_eq!(sh_quote("it's here"), "'it'\\''s here'");
        assert_eq!(sh_quote(""), "''");
        let r = RemoteSpec { host: "-oProxyCommand=x".into(), port: None, dir: "/srv".into(), instance: None };
        assert!(r.validate().is_err());
        let r = RemoteSpec { host: "box".into(), port: Some(2222), dir: "/srv/e".into(), instance: None };
        assert!(r.validate().is_ok());
        assert!(r.path("../etc/passwd").is_err());
        assert_eq!(r.path("kiln/data/x").unwrap(), "/srv/e/kiln/data/x");
    }
}
