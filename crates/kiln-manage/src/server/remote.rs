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
    // Only start waits for the remote machine to cook mods and then load the world.
    let seconds = if matches!(args, ["kilnctl", "start", _]) { 3600 } else { 60 };
    let out = run_bytes(remote, args, Duration::from_secs(seconds))?;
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

/// The staged-update folder: the only place this module writes to or empties on another computer.
const INCOMING: &str = "kiln/staged/incoming";

/// In front of every script here; `$1` is the server folder. `walk FOLDER [make]` leaves that folder of it in `at`, one
/// name at a time, and stops at a link: nothing outside the server folder is read, written or removed through one. It
/// fails when a folder is missing and is not to be made. A new folder goes to the owner of the one it is in (a server
/// often runs as another user than the one who signs in); `kiln/staged` is not left behind when that can't be, since
/// the server has to write there. (No single quote and no backslash: every shell passes the script on as it is. The
/// first line is harmless to a Windows prompt, which would run that one alone.)
const WALK: &str = r#"LC_ALL=C
export LC_ALL
umask 022
stop() { echo "$1" >&2; exit 3; }
own() {
  want=$(stat -c %u:%g "$2" 2>/dev/null) || return 0
  [ "$(stat -c %u:%g "$1")" = "$want" ] && return 0
  chown "$want" "$1" 2>/dev/null && return 0
  [ "$1" = ./kiln/staged ] && [ "$(stat -c %u "$1")" != "${want%%:*}" ] || return 0
  rmdir "$1"
  stop "$1: Permission denied (it would not belong to the user the server runs as)"
}
walk() {
  at=.
  rest=$1/
  while [ -n "$rest" ]; do
    up=$at
    at=$at/${rest%%/*}
    rest=${rest#*/}
    if [ -L "$at" ]; then stop "$at is a link"; fi
    if [ ! -e "$at" ]; then
      [ "$2" = make ] || return 1
      mkdir -p "$at" || exit 3
      own "$at" "$up"
    fi
    if [ ! -d "$at" ]; then stop "$at is not a folder"; fi
  done
}
cd -- "$1" || exit 3
"#;

/// The file `$3` of `$2`, `$4` bytes long. A connection that ends early looks like the end of the file to `cat`, so the
/// bytes are counted: half a file is removed, never left as the real one.
const PUT: &str = r#"walk "$2" make
to=$at/$3
if [ -e "$to" ] || [ -L "$to" ]; then stop "$to is there already"; fi
cat > "$to" || { rm -f "$to"; exit 3; }
got=$(($(wc -c < "$to")))
if [ "$got" != "$4" ]; then rm -f "$to"; stop "only $got of $4 bytes arrived"; fi
"#;

const REMOVE: &str = r#"walk "$2" "" || exit 0
rm -rf "$at/$3"
"#;

/// The files of `$2` up to `$3` blocks of 512 bytes; a name with a line break in it is left out.
const LIST: &str = r#"walk "$2" "" || exit 0
cd "$at" || exit 3
find . -type f -size "-$3" ! -path "*
*"
"#;

const READ: &str = r#"walk "$2" "" || stop "$2: No such file"
from=$at/$3
if [ -L "$from" ]; then stop "$from is a link"; fi
if [ ! -f "$from" ]; then stop "$from: No such file"; fi
cat "$from"
"#;

/// Runs `body` after [`WALK`] in the server folder of the remote machine, with `args` as `$2` and on and `input` to read.
fn script(remote: &RemoteSpec, body: &str, args: &[&str], input: Option<&[u8]>, timeout: Duration) -> Result<Vec<u8>> {
    script_with(remote, body, args, input.map(|bytes| std::io::Cursor::new(bytes.to_vec())), timeout)
}

fn script_with(remote: &RemoteSpec, body: &str, args: &[&str], input: Option<impl std::io::Read + Send + 'static>, timeout: Duration) -> Result<Vec<u8>> {
    remote.validate()?;
    let line = ["sh", "-c", &format!("{WALK}{body}"), "kiln", &remote.dir].iter().chain(args).map(|a| sh_quote(a)).collect::<Vec<_>>().join(" ");
    let mut cmd = remote.ssh(&[]);
    cmd.arg(line).stdout(Stdio::piped()).stderr(Stdio::piped());
    let Some(input) = input else { return finished(remote, cmd.spawn(), timeout) };
    let mut child = cmd.stdin(Stdio::piped()).spawn().map_err(|e| Error::new(ErrorCode::Network, format!("cannot run ssh: {e}")))?;
    let stdin = child.stdin.take();
    let mut data = input;
    // (written beside the wait: a full pipe must not hold the deadline up)
    let writer = std::thread::spawn(move || stdin.map_or(Ok(()), |mut s| std::io::copy(&mut data, &mut s).map(|_| ())));
    let out = finished(remote, Ok(child), timeout)?;
    writer.join().unwrap_or(Ok(())).map_err(|e| Error::new(ErrorCode::Network, format!("ssh {}: {e}", remote.host)))?;
    Ok(out)
}

/// `<under>/<relative>` as its folder and its name. Only plain names: no `..`, nothing absolute, no backslash, no
/// control character ([`crate::bundle::safe_rel_path`]).
fn parts<'a>(under: &str, relative: &'a str) -> Result<(String, &'a str)> {
    crate::bundle::safe_rel_path(relative).map_err(|_| Error::invalid(format!("{relative:?} is not a path inside {under}")))?;
    Ok(match relative.rsplit_once('/') {
        Some((folder, name)) => (format!("{under}/{folder}"), name),
        None => (under.to_string(), relative),
    })
}

/// Writes one new file under `kiln/staged/incoming`, its folders made first.
pub fn write_incoming(remote: &RemoteSpec, relative: &str, data: &[u8]) -> Result<()> {
    let (folder, name) = parts(INCOMING, relative)?;
    script(remote, PUT, &[&folder, name, &data.len().to_string()], Some(data), Duration::from_secs(600)).map(|_| ())
}

/// Send a staged mod without keeping either a package or a large asset in memory.
#[doc(hidden)]
pub fn send_file(remote: &RemoteSpec, relative: &str, path: &std::path::Path) -> Result<()> {
    let (folder, name) = parts(INCOMING, relative)?;
    let file = std::fs::File::open(path).map_err(crate::util::io_at(path, "reading"))?;
    let size = file.metadata()?.len();
    script_with(remote, PUT, &[&folder, name, &size.to_string()], Some(file), Duration::from_secs(600 + size / (1 << 20))).map(|_| ())
}

/// Removes what [`write_incoming`] put there: one name directly in that folder.
pub fn remove_incoming(remote: &RemoteSpec, name: &str) -> Result<()> {
    let (folder, name) = parts(INCOMING, name)?;
    if folder != INCOMING {
        return Err(Error::invalid(format!("{name:?} is not one folder or file under {INCOMING}")));
    }
    script(remote, REMOVE, &[&folder, name], None, Duration::from_secs(60)).map(|_| ())
}

/// The files below `folder` in the server folder that are no larger than `max` bytes, '/'-separated from it. None when
/// there is no such folder; names Windows could not have are left out.
pub fn list_files(remote: &RemoteSpec, folder: &str, max: usize) -> Result<Vec<String>> {
    let blocks = (max / 512 + 1).to_string();
    let out = script(remote, LIST, &[crate::bundle::safe_rel_path(folder)?, &blocks], None, Duration::from_secs(60))?;
    Ok(String::from_utf8_lossy(&out).lines().filter_map(|l| l.strip_prefix("./")).filter(|l| crate::bundle::safe_rel_path(l).is_ok())
        .map(str::to_string).collect())
}

/// Reads the file `relative` of `folder` in the server folder, never through a link.
pub fn read_in(remote: &RemoteSpec, folder: &str, relative: &str) -> Result<Vec<u8>> {
    let (folder, name) = parts(crate::bundle::safe_rel_path(folder)?, relative)?;
    script(remote, READ, &[&folder, name], None, Duration::from_secs(60))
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
