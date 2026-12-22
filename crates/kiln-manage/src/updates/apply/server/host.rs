//! Where a server is and how it answers: the launcher's own ([`Live`]), or a test's. What differs between a folder on
//! this PC and one reached over SSH is here and nowhere else.

use super::{fail, trouble};
use crate::admin::client::{AdminClient, Transport};
use crate::server::instance::{ServerInstance, ServerRunner};
use crate::server::remote::{self, RemoteSpec};
use crate::util::io_at;
use crate::{Error, ErrorCode, Result};
use serde_json::Value;
use std::path::{Path, PathBuf};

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
    /// Its Kiln.Admin. An `Err` carries [`trouble::SILENT`].
    fn admin(&self) -> Result<Box<dyn Admin + '_>>;
    /// Copies the mod folder or package `from` to `kiln/staged/incoming/<name>`; -> `update_stage`'s `source`.
    fn send(&self, from: &Path, name: &str) -> Result<String>;
    /// Removes what [`Host::send`] put there (Kiln copies it, never moves it).
    fn unsend(&self, name: &str);
    /// The files below the server's `kiln/config`, '/'-separated.
    fn config_files(&self) -> Result<Vec<String>>;
    fn read_config(&self, rel: &str) -> Result<Vec<u8>>;
    fn write_config(&self, rel: &str, data: &[u8]) -> Result<()>;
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
}

impl Live {
    pub fn new(mut instance: ServerInstance) -> Live {
        // a rented server is seen through the copy of it on this PC, as its own page sees it
        if instance.runner == ServerRunner::Rented
            && let Ok(folder) = crate::server::rented::folder(&instance.id)
        {
            instance.dir = Some(folder.join("mirror"));
        }
        Live { instance }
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

struct Connected(AdminClient);

impl Admin for Connected {
    fn has(&self, op: &str) -> bool {
        self.0.session().ops.iter().any(|o| o == op)
    }
    fn kiln(&self) -> Option<String> {
        self.0.session().kiln.clone()
    }
    fn call(&self, op: &str, args: Value) -> Result<Value> {
        let Value::Object(args) = args else { return Err(Error::invalid("an op takes named arguments")) };
        self.0.call(op, args)
    }
}

impl Drop for Connected {
    fn drop(&mut self) {
        self.0.shutdown();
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
        match AdminClient::connect(&self.instance, Transport::Auto) {
            Ok(client) => Ok(Box::new(Connected(client))),
            Err(e) => Err(fail(e.code, trouble::SILENT, if self.remote().is_some() {
                "The server can't be reached. Check that it is on and Enshrouded runs there, then try again."
            } else {
                "The server runs, but its Kiln.Admin doesn't answer. Stop the server, then update."
            })),
        }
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
            Some(r) => remote::list_files(r, "kiln/config"),
            None => Ok(files_in(&self.here("kiln/config")?)?.into_iter().map(|(rel, _)| rel).collect()),
        }
    }

    fn read_config(&self, rel: &str) -> Result<Vec<u8>> {
        match self.remote() {
            Some(r) => remote::read_file(r, &format!("kiln/config/{rel}")),
            None => {
                let path = self.here(&format!("kiln/config/{rel}"))?;
                std::fs::read(&path).map_err(io_at(&path, "reading"))
            }
        }
    }

    fn write_config(&self, rel: &str, data: &[u8]) -> Result<()> {
        // (checked on both ways: the name comes from a list the server gave)
        inside(Path::new("config"), rel)?;
        match self.remote() {
            Some(r) => remote::write_config(r, rel, data),
            None => {
                let path = self.here(&format!("kiln/config/{rel}"))?;
                if let Some(parent) = path.parent() {
                    std::fs::create_dir_all(parent).map_err(io_at(parent, "creating"))?;
                }
                crate::util::write_atomic(&path, data)
            }
        }
    }
}

/// An error of an op, told apart for the interface's sentence.
pub(super) fn refused(e: Error) -> Error {
    if e.detail.as_ref().is_some_and(|d| d.get("server").is_some()) {
        return e;
    }
    let low = e.message.to_ascii_lowercase();
    let kind = if matches!(e.code, ErrorCode::Network | ErrorCode::Timeout) {
        trouble::SILENT
    } else if low.contains("free space") || low.contains("disk") || low.contains("no space") {
        trouble::DISK_FULL
    } else if low.contains("denied") || low.contains("permission") || low.contains("could not be written") {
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
    fail(e.code, kind, message)
}
