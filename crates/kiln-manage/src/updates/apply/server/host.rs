//! Where a server is and how it answers: the launcher's own ([`Live`]), or a test's. What differs between a folder on
//! this PC and one reached over SSH is here and nowhere else.

use super::trouble;
use crate::admin::client::{AdminClient, Transport};
use crate::server::instance::{ServerInstance, ServerRunner};
use crate::server::remote::{self, RemoteSpec};
use crate::util::io_at;
use crate::{Error, ErrorCode, Result};
use serde_json::{json, Value};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

/// A settings file is small; a larger one is left alone.
pub(super) const MAX_CONFIG: usize = 4 * 1024 * 1024;

/// Kiln.Admin, connected.
pub trait Admin {
    /// Whether it has the op (its `ready.ops`).
    fn has(&self, op: &str) -> bool;
    /// The version of Kiln the server runs, when it says.
    fn kiln(&self) -> Option<String>;
    fn call(&self, op: &str, args: Value) -> Result<Value>;
}

/// A server as an update sees it.
pub trait Host {
    fn instance(&self) -> &ServerInstance;
    /// A process of it runs. A server on another computer is taken to run, and asked.
    fn running(&self) -> bool;
    /// Its Kiln.Admin, connected anew when the last connection was lost. An `Err` carries [`trouble::SILENT`].
    fn admin(&self) -> Result<Box<dyn Admin + '_>>;
    /// Copies the mod folder or package `from` to `kiln/staged/incoming/<name>`; -> `update_stage`'s `source`.
    fn send(&self, from: &Path, name: &str) -> Result<String>;
    /// Removes what [`Host::send`] put there (Kiln copies it, never moves it).
    fn unsend(&self, name: &str);
    /// The files below the server's `kiln/config`, '/'-separated, without those larger than a settings file is.
    fn config_files(&self) -> Result<Vec<String>>;
    fn read_config(&self, rel: &str) -> Result<Vec<u8>>;
    /// Writes a settings file; None: removes it. Only in a stopped server's folder on this PC.
    fn write_config(&self, rel: &str, data: Option<&[u8]>) -> Result<()>;
}

/// The connection failed, not what was asked: whether the server did it is not known.
pub(super) fn lost(e: &Error) -> bool {
    matches!(e.code, ErrorCode::Network | ErrorCode::Timeout | ErrorCode::AdminUnavailable)
}

/// The regular files below `root` by their '/'-separated path; links are left out. None at all: no such folder.
pub(super) fn files_in(root: &Path) -> Result<Vec<(String, PathBuf)>> {
    fn walk(dir: &Path, prefix: &str, depth: u32, out: &mut Vec<(String, PathBuf)>) -> Result<()> {
        let entries = match std::fs::read_dir(dir) {
            Ok(e) => e,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(e) => return Err(io_at(dir, "reading")(e)),
        };
        for e in entries {
            let e = e.map_err(io_at(dir, "reading"))?;
            let Some(name) = e.file_name().to_str().map(str::to_string) else { continue };
            let kind = e.file_type().map_err(io_at(&e.path(), "reading"))?;
            let rel = format!("{prefix}{name}");
            if kind.is_dir() && depth < 32 {
                walk(&e.path(), &format!("{rel}/"), depth + 1, out)?;
            } else if kind.is_file() {
                out.push((rel, e.path()));
            }
        }
        Ok(())
    }
    let mut out = Vec::new();
    walk(root, "", 0, &mut out)?;
    out.sort();
    Ok(out)
}

/// `rel` as a path inside a folder: plain names only.
pub(super) fn inside(root: &Path, rel: &str) -> Result<PathBuf> {
    let plain = !rel.is_empty() && !rel.starts_with('/') && !rel.contains('\\')
        && rel.split('/').all(|s| !s.is_empty() && s != "." && s != ".." && !s.contains(':'));
    if !plain {
        return Err(Error::invalid(format!("{rel:?} is not a path inside the folder")));
    }
    Ok(rel.split('/').fold(root.to_path_buf(), |p, s| p.join(s)))
}

/// Copies the folder or file `from` to `to`, links left out.
pub(super) fn copy(from: &Path, to: &Path) -> Result<()> {
    let files = if from.is_file() { vec![(String::new(), from.to_path_buf())] } else { files_in(from)? };
    for (rel, file) in files {
        let target = if rel.is_empty() { to.to_path_buf() } else { inside(to, &rel)? };
        if let Some(parent) = target.parent() {
            std::fs::create_dir_all(parent).map_err(io_at(parent, "creating"))?;
        }
        std::fs::copy(&file, &target).map_err(io_at(&target, "copying"))?;
    }
    Ok(())
}

/// The launcher's way to a server.
pub struct Live {
    instance: ServerInstance,
    /// One connection for all that a command asks, and one wait for a server that can't be reached.
    admin: Mutex<Option<Result<Arc<Link>>>>,
}

impl Live {
    pub fn new(mut instance: ServerInstance) -> Live {
        // a rented server is seen through the copy of it on this PC, as its own page sees it
        if instance.runner == ServerRunner::Rented
            && let Ok(folder) = crate::server::rented::folder(&instance.id)
        {
            instance.dir = Some(folder.join("mirror"));
        }
        Live { instance, admin: Mutex::new(None) }
    }

    fn held(&self) -> std::sync::MutexGuard<'_, Option<Result<Arc<Link>>>> {
        self.admin.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn remote(&self) -> Option<&RemoteSpec> {
        self.instance.remote.as_ref().filter(|_| self.instance.dir.is_none())
    }

    /// `<server>/<rel>`, with no link on the way there.
    fn here(&self, rel: &str) -> Result<PathBuf> {
        let server = self.instance.local_dir()?;
        let path = inside(server, rel)?;
        crate::engine_mods::refuse_symlink_path(server, &path)?;
        Ok(path)
    }
}

struct Link(AdminClient);

impl Drop for Link {
    fn drop(&mut self) {
        self.0.shutdown();
    }
}

struct Connected<'a> {
    link: Arc<Link>,
    live: &'a Live,
}

impl Admin for Connected<'_> {
    fn has(&self, op: &str) -> bool {
        self.link.0.session().ops.iter().any(|o| o == op)
    }
    fn kiln(&self) -> Option<String> {
        self.link.0.session().kiln.clone()
    }
    fn call(&self, op: &str, args: Value) -> Result<Value> {
        let Value::Object(args) = args else { return Err(Error::invalid("an op takes named arguments")) };
        // (a lost connection never comes back: the next `admin()` makes a new one)
        self.link.0.call(op, args).inspect_err(|e| if lost(e) { *self.live.held() = None })
    }
}

impl Host for Live {
    fn instance(&self) -> &ServerInstance {
        &self.instance
    }

    fn running(&self) -> bool {
        match self.instance.runner {
            ServerRunner::Rented | ServerRunner::Control => false,
            _ => self.remote().is_some() || crate::server::run::pid(&self.instance).is_some(),
        }
    }

    fn admin(&self) -> Result<Box<dyn Admin + '_>> {
        let mut held = self.held();
        let link = held.get_or_insert_with(|| AdminClient::connect(&self.instance, Transport::Auto).map(|c| Arc::new(Link(c))).map_err(|e| {
            let message = if self.remote().is_some() {
                "The server can't be reached. Check that it is on and Enshrouded runs there, then try again."
            } else {
                "The server runs, but its Kiln.Admin doesn't answer. Stop the server, then update."
            };
            Error::new(e.code, message).with_detail(json!({ "server": trouble::SILENT, "said": e.message }))
        }));
        Ok(Box::new(Connected { link: link.clone()?, live: self }))
    }

    fn send(&self, from: &Path, name: &str) -> Result<String> {
        if let Some(r) = self.remote() {
            if from.is_file() {
                let data = std::fs::read(from).map_err(io_at(from, "reading"))?;
                remote::write_incoming(r, name, &data)?;
            } else {
                for (rel, file) in files_in(from)? {
                    let data = std::fs::read(&file).map_err(io_at(&file, "reading"))?;
                    remote::write_incoming(r, &format!("{name}/{rel}"), &data)?;
                }
            }
        } else {
            copy(from, &self.here(&format!("kiln/staged/incoming/{name}"))?)?;
        }
        Ok(name.to_string())
    }

    fn unsend(&self, name: &str) {
        if let Some(r) = self.remote() {
            let _ = remote::remove_incoming(r, name);
        } else if let Ok(path) = self.here(&format!("kiln/staged/incoming/{name}")) {
            let _ = if path.is_dir() { std::fs::remove_dir_all(&path) } else { std::fs::remove_file(&path) };
        }
    }

    fn config_files(&self) -> Result<Vec<String>> {
        match self.remote() {
            Some(r) => remote::list_files(r, "kiln/config", MAX_CONFIG),
            None => Ok(files_in(&self.here("kiln/config")?)?.into_iter()
                .filter(|(_, file)| std::fs::metadata(file).is_ok_and(|m| m.len() <= MAX_CONFIG as u64)).map(|(rel, _)| rel).collect()),
        }
    }

    fn read_config(&self, rel: &str) -> Result<Vec<u8>> {
        match self.remote() {
            Some(r) => remote::read_in(r, "kiln/config", rel),
            None => {
                let path = self.here(&format!("kiln/config/{rel}"))?;
                std::fs::read(&path).map_err(io_at(&path, "reading"))
            }
        }
    }

    fn write_config(&self, rel: &str, data: Option<&[u8]>) -> Result<()> {
        // (whether a server on another computer runs is never known, and a running one is not written under)
        let path = self.here(&format!("kiln/config/{rel}"))?;
        let Some(data) = data else {
            return match std::fs::remove_file(&path) {
                Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(io_at(&path, "removing")(e)),
                _ => Ok(()),
            };
        };
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent).map_err(io_at(parent, "creating"))?;
        }
        crate::util::write_atomic(&path, data)
    }
}

/// An error of an op, told apart for the interface's sentence; `detail.said` is what the server (or the connection)
/// said itself.
pub(super) fn refused(e: Error) -> Error {
    if e.code == ErrorCode::Canceled || e.detail.as_ref().is_some_and(|d| d.get("server").is_some()) {
        return e;
    }
    let low = e.message.to_ascii_lowercase();
    let says = |words: &[&str]| words.iter().any(|w| low.contains(w));
    let kind = if lost(&e) {
        trouble::SILENT
    } else if says(&["free space", "no space left", "not enough space", "enough space on the disk", "disk is full", "disk full", "quota exceeded"]) {
        trouble::DISK_FULL
    } else if e.code == ErrorCode::Permission || says(&["denied", "not permitted"]) {
        trouble::RIGHTS
    } else {
        trouble::REFUSED
    };
    let message = match kind {
        trouble::SILENT => "The connection to the server broke off. Nothing changed there; try again.".to_string(),
        trouble::DISK_FULL => format!("The server has no room for the update. Free some space there, then try again. ({})", e.message),
        trouble::RIGHTS => format!("The server may not write its own folder. Check the folder's permissions, then try again. ({})", e.message),
        _ => format!("The server didn't take the update: {}", e.message),
    };
    Error::new(e.code, message).with_detail(json!({ "server": kind, "said": e.message }))
}
