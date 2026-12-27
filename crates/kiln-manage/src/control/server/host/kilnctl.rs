//! A plain Linux kilnctl host (control-port.md section 9): `systemctl --user start|stop kiln@<name>` when that unit
//! is installed, else `kilnctl start|stop <name>`; `kilnctl update`; kilnctl's backups and kiln-manage's local mods code on
//! the server folder (no `/data/mods` layer here).
//!
//! A stop from the control port holds the server: `held.json` in the daemon's state folder, cleared by a start. The
//! systemd unit does not start a stopped unit again, so the hold is what `host.status` shows.
//!
//! The programs are paths in [`KilnctlConfig`] (`systemctl`, the running `kilnctl`), so tests run fakes without
//! changing `PATH` for the whole process.

use super::super::files::UploadFile;
use super::super::logs::LogFile;
use super::super::tasks::TaskEnd;
use super::super::{BoxFut, OpCtx, OpError, OpResult};
use super::docker::run_bounded;
use super::{Backend, ConfigOwner, HostInfo, local};
use crate::control::proto::{Area, HostState, code};
use crate::server::instance::ServerInstance;
use crate::task::NoProgress;
use serde_json::{Value, json};
use std::path::{Path, PathBuf};
use std::time::Duration;

/// How long a start, stop or update may take before the daemon gives up waiting for it.
pub const LONG: Duration = Duration::from_secs(2 * 60 * 60);
const HELD: &str = "held.json";

#[derive(Debug, Clone)]
pub struct KilnctlConfig {
    /// The instance's name (`kiln@<name>`).
    pub name: String,
    /// The daemon's state folder (`$XDG_STATE_HOME/kiln/control/<name>`): the hold and the kept copies of removed mods.
    pub state: PathBuf,
    pub systemctl: PathBuf,
    pub kilnctl: PathBuf,
    /// kilnctl's run log (`kilnctl start` without systemd).
    pub run_log: Option<PathBuf>,
}

impl KilnctlConfig {
    /// For an instance, with the programs on `PATH` and this kilnctl.
    pub fn new(name: &str, state: &Path) -> KilnctlConfig {
        KilnctlConfig {
            name: name.to_string(),
            state: state.to_path_buf(),
            systemctl: PathBuf::from("systemctl"),
            kilnctl: std::env::current_exe().unwrap_or_else(|_| PathBuf::from("kilnctl")),
            run_log: None,
        }
    }
}

pub struct Kilnctl {
    cfg: KilnctlConfig,
    si: ServerInstance,
}

async fn blocking<T: Send + 'static>(f: impl FnOnce() -> T + Send + 'static) -> std::result::Result<T, OpError> {
    tokio::task::spawn_blocking(f).await.map_err(|_| OpError::new(code::INTERNAL, "the operation stopped unexpectedly"))
}

/// A program's run: its exit and its output's last lines (for the error).
fn run(program: &Path, args: &[&str], within: Duration) -> std::result::Result<(bool, String), OpError> {
    let mut cmd = std::process::Command::new(program);
    cmd.args(args).stdin(std::process::Stdio::null()).stdout(std::process::Stdio::piped()).stderr(std::process::Stdio::null());
    let name = program.file_name().and_then(|n| n.to_str()).unwrap_or("program").to_string();
    let out = run_bounded(cmd, within).map_err(|e| OpError::new(code::OP_FAILED, format!("{name} {}: {e}", args.first().unwrap_or(&""))))?;
    let text = String::from_utf8_lossy(&out.stdout);
    let tail: Vec<&str> = text.lines().rev().take(5).collect();
    Ok((out.status.success(), tail.into_iter().rev().collect::<Vec<_>>().join("\n")))
}

fn ok_or_failed(what: &str, r: (bool, String)) -> OpResult {
    match r {
        (true, out) => Ok(json!({"ok": true, "output": out})),
        (false, out) => Err(OpError::new(code::OP_FAILED, format!("{what} failed")).with_detail(json!({"output": out}))),
    }
}

impl Kilnctl {
    pub fn new(cfg: KilnctlConfig, si: ServerInstance) -> Kilnctl {
        Kilnctl { cfg, si }
    }

    /// From the instance file, as `kilnctl control serve <name>` runs it.
    #[cfg(feature = "server")]
    pub fn for_instance(i: &crate::server::instance::Instance, cfg: KilnctlConfig) -> Kilnctl {
        let mut cfg = cfg;
        cfg.run_log.get_or_insert_with(|| i.run_log());
        Kilnctl { cfg, si: crate::server::instance::from_kilnctl(i) }
    }

    fn unit(&self) -> String {
        format!("kiln@{}.service", self.cfg.name)
    }

    /// Is the systemd user unit there (`LoadState=loaded`)?
    fn has_unit(&self) -> bool {
        let unit = self.unit();
        matches!(run(&self.cfg.systemctl, &["--user", "show", "-p", "LoadState", "--value", &unit], Duration::from_secs(10)), Ok((true, out)) if out.trim() == "loaded")
    }

    fn held(&self) -> Option<Value> {
        crate::util::read_json::<Value>(&self.cfg.state.join(HELD)).ok().flatten()
    }

    fn set_held(&self, by: Option<&str>) -> std::result::Result<(), OpError> {
        let p = self.cfg.state.join(HELD);
        match by {
            Some(by) => crate::util::write_json_atomic(&p, &json!({"by": by, "at": crate::util::now_rfc3339()})).map_err(OpError::from),
            None => match std::fs::remove_file(&p) {
                Ok(()) => Ok(()),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
                Err(e) => Err(OpError::new(code::OP_FAILED, format!("clearing the hold: {e}"))),
            },
        }
    }

    fn start_now(&self) -> OpResult {
        self.set_held(None)?;
        let name = self.cfg.name.clone();
        if self.has_unit() {
            let unit = self.unit();
            ok_or_failed("systemctl start", run(&self.cfg.systemctl, &["--user", "start", &unit], LONG)?)
        } else {
            ok_or_failed("kilnctl start", run(&self.cfg.kilnctl, &["start", &name], LONG)?)
        }
    }

    fn stop_now(&self) -> OpResult {
        let name = self.cfg.name.clone();
        if self.has_unit() {
            let unit = self.unit();
            ok_or_failed("systemctl stop", run(&self.cfg.systemctl, &["--user", "stop", &unit], LONG)?)
        } else {
            ok_or_failed("kilnctl stop", run(&self.cfg.kilnctl, &["stop", &name], LONG)?)
        }
    }

    fn info_now(&self) -> HostInfo {
        let st = crate::server::run::status(&self.si).map(|s| s.state).unwrap_or(crate::server::ServerState::Unknown);
        let held = self.held();
        let state = match st {
            crate::server::ServerState::Running => HostState::Running,
            crate::server::ServerState::Starting => HostState::Starting,
            crate::server::ServerState::Stopping => HostState::Stopping,
            _ if held.is_some() => HostState::Held,
            _ => HostState::Stopped,
        };
        let mut i = HostInfo::new(state);
        if state == HostState::Held {
            i.snapshot.held = true;
            i.snapshot.held_by = held.as_ref().and_then(|h| h["by"].as_str()).map(str::to_string);
            i.snapshot.since = held.as_ref().and_then(|h| h["at"].as_str()).map(str::to_string).or(i.snapshot.since);
        }
        i
    }

    fn server(&self) -> &Path {
        self.si.dir.as_deref().unwrap_or(Path::new("/nonexistent"))
    }

}

/// kilnctl's backups as `host.backups` lists them (blocking).
fn backups_of(si: &ServerInstance) -> std::result::Result<Vec<Value>, OpError> {
    let list = crate::server::backup::list(si).map_err(OpError::from)?;
    let mut out: Vec<Value> = list
        .into_iter()
        .map(|b| json!({"name": b.name, "at": b.created, "reason": b.source, "gameBuild": null, "kiln": null, "bytes": b.bytes, "sha256": null}))
        .collect();
    out.sort_by(|a, b| b["at"].as_str().cmp(&a["at"].as_str()));
    Ok(out)
}

impl Backend for Kilnctl {
    fn kind(&self) -> &'static str {
        "kilnctl"
    }

    fn server_dir(&self) -> &Path {
        self.server()
    }

    fn prefix(&self) -> Option<&Path> {
        self.si.prefix.as_deref()
    }

    fn log_file(&self, folder: &str) -> Option<LogFile> {
        let (root, file) = match folder {
            "game" => (super::docker::game_log_dir(self.server(), self.prefix()), crate::server::game::LOG.to_string()),
            "kiln" => (self.server().join("kiln").join("logs"), "kiln.log".to_string()),
            "run" => {
                let p = self.cfg.run_log.as_ref()?;
                (p.parent()?.to_path_buf(), p.file_name()?.to_str()?.to_string())
            }
            _ => return None,
        };
        Some(LogFile { root, file })
    }

    fn area_root(&self, area: Area, sub: Option<&str>) -> Option<PathBuf> {
        match area {
            Area::Mods => Some(self.server().join("kiln").join("mods")),
            Area::Config => Some(self.server().join("kiln").join("config")),
            Area::Saves => crate::server::run::save_dir(&self.si).ok(),
            Area::Backups => self.si.backups(),
            Area::Logs => self.log_file(sub?).map(|l| l.root),
        }
    }

    fn poll(&self) -> BoxFut<'_, HostInfo> {
        Box::pin(async move {
            let me = Kilnctl { cfg: self.cfg.clone(), si: self.si.clone() };
            blocking(move || me.info_now()).await.unwrap_or_else(|_| HostInfo::new(HostState::Stopped))
        })
    }

    fn start(&self, _by: String) -> BoxFut<'_, OpResult> {
        let me = Kilnctl { cfg: self.cfg.clone(), si: self.si.clone() };
        Box::pin(async move { blocking(move || me.start_now()).await? })
    }

    fn stop(&self, by: String) -> BoxFut<'_, OpResult> {
        let me = Kilnctl { cfg: self.cfg.clone(), si: self.si.clone() };
        Box::pin(async move {
            blocking(move || {
                // held first: a unit that stops by itself meanwhile stays stopped too
                me.set_held(Some(&by))?;
                me.stop_now()
            })
            .await?
        })
    }

    fn restart_down(&self, _by: String) -> BoxFut<'_, OpResult> {
        let me = Kilnctl { cfg: self.cfg.clone(), si: self.si.clone() };
        Box::pin(async move {
            blocking(move || {
                if !matches!(me.info_now().snapshot.state, HostState::Stopped | HostState::Held) {
                    me.stop_now()?;
                }
                me.start_now()
            })
            .await?
        })
    }

    fn update(&self, dry_run: bool, _by: String) -> BoxFut<'_, TaskEnd> {
        let me = Kilnctl { cfg: self.cfg.clone(), si: self.si.clone() };
        Box::pin(async move {
            let r = blocking(move || {
                let name = me.cfg.name.clone();
                let mut args = vec!["update", name.as_str()];
                if dry_run {
                    args.push("--dry-run");
                }
                ok_or_failed("kilnctl update", run(&me.cfg.kilnctl, &args, LONG)?)
            })
            .await;
            match r {
                Ok(r) => r.into(),
                Err(e) => TaskEnd::Failed(e),
            }
        })
    }

    fn backups(&self) -> std::result::Result<Vec<Value>, OpError> {
        backups_of(&self.si)
    }

    fn backup_create(&self, _reason: String, _by: String) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                let b = crate::server::backup::create(&si, &mut NoProgress).map_err(OpError::from)?;
                Ok(json!({"backup": {"name": b.name, "at": b.created, "bytes": b.bytes, "reason": b.source}}))
            })
            .await?
        })
    }

    fn backup_restore(&self, name: String, _by: String) -> BoxFut<'_, OpResult> {
        let me = Kilnctl { cfg: self.cfg.clone(), si: self.si.clone() };
        Box::pin(async move {
            blocking(move || {
                let was_up = !matches!(me.info_now().snapshot.state, HostState::Stopped | HostState::Held);
                if was_up {
                    me.stop_now()?;
                }
                let stopped = || match crate::server::run::pid_for_change(&me.si)? {
                    Some(p) => Err(crate::Error::new(
                        crate::ErrorCode::Conflict,
                        format!("stop the server to restore this backup (it is still running, pid {p})"),
                    )),
                    None => Ok(()),
                };
                let listed = || crate::server::backup::list(&me.si).is_ok_and(|bs| bs.iter().any(|b| b.name == name));
                // an error anywhere in here leaves by the one way below, which starts a server that ran again
                let restore = || -> std::result::Result<Option<String>, OpError> {
                    stopped().map_err(OpError::from)?;
                    // A cut restore must be settled before the safety backup: otherwise a missing savegame skips the
                    // safety backup, or restoring the cut restore's `before-restore-` folder fails after create() settles it.
                    let was_listed = listed();
                    if let (Ok(dir), Some(backups)) = (me.si.local_dir(), me.si.backups()) {
                        let id = crate::server::backup::mods_off_id(&me.si);
                        let settled = crate::server::backup::settle_restore_checked(dir, &backups, id, &stopped).map_err(OpError::from)?;
                        if settled.is_some() && was_listed && !listed() {
                            return Ok(None); // asked for was what that restore had put aside: it is back in place
                        }
                    }
                    // the safety backup of what the restore replaces comes first: without it nothing is replaced (a server
                    // with no save yet has nothing to keep)
                    let has_save = crate::server::run::save_dir(&me.si).is_ok_and(|p| p.is_dir());
                    let safety = has_save.then(|| crate::server::backup::create_safety(&me.si, &mut NoProgress)).transpose().map_err(|e| {
                        let mut oe = OpError::from(e);
                        oe.message = format!("the safety backup failed, so nothing was restored: {}", oe.message);
                        oe
                    })?;
                    crate::server::backup::restore(&me.si, &name, &mut NoProgress).map_err(OpError::from)?;
                    Ok(safety.map(|b| b.name))
                };
                match restore() {
                    Ok(safety) => {
                        // the restore is done whatever the start does: say so, and where the replaced save went
                        if was_up && let Err(mut e) = me.start_now() {
                            let kept = safety.as_deref().map(|s| format!(" (the save it replaced is in {s})")).unwrap_or_default();
                            e.message = format!("{name} was restored{kept}, but the server did not start again: {}", e.message);
                            return Err(e);
                        }
                        Ok(json!({"restored": name, "safety": safety, "started": was_up}))
                    }
                    Err(mut e) => {
                        if was_up && stopped().is_ok() && let Err(s) = me.start_now() {
                            e.message = format!("{} (and the server did not start again: {})", e.message, s.message);
                        }
                        Err(e)
                    }
                }
            })
            .await?
        })
    }

    fn backup_import(&self, ctx: OpCtx, upload: UploadFile, name: Option<String>) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                // kilnctl's tarballs: `<id>-savegame-<stamp>.tar.gz` of the save folder (and kiln/data)
                let mut head = [0u8; 2];
                {
                    use std::io::Read;
                    let mut f = std::fs::File::open(&upload.path).map_err(|e| OpError::new(code::OP_FAILED, format!("the upload cannot be read: {e}")))?;
                    let _ = f.read(&mut head);
                }
                if super::docker::compression(&head) != Some("gz") {
                    return Err(OpError::new(code::INVALID_ARGUMENT, "a kilnctl backup is a .tar.gz archive"));
                }
                let existing = backups_of(&si)?;
                let stamp = crate::util::ts_compact(crate::util::now_unix());
                let fallback = format!("{}-savegame-{stamp}-import.tar.gz", si.id);
                let name = match name {
                    Some(n) if super::check_name(&n).is_ok() && n.ends_with(".tar.gz") && !n.starts_with('.') => n,
                    _ => fallback,
                };
                if existing.iter().any(|b| b["name"].as_str() == Some(name.as_str())) {
                    return Err(OpError::new(code::CONFLICT, format!("a backup {name} is there already")));
                }
                // a restore unpacks it into the save folder's parent: only the save folder and kiln/data may be in it,
                // and its files must fit there
                let save_dir = crate::server::run::save_dir(&si).ok();
                let save = super::docker::save_name(save_dir.as_deref());
                let unpack_to = save_dir.as_deref().and_then(Path::parent).filter(|p| p.is_dir()).map(Path::to_path_buf).or_else(|| si.dir.clone()).ok_or_else(|| OpError::new(code::NOT_FOUND, "this server has no folder"))?;
                let top = super::docker::check_backup_upload(&ctx, &upload, "gz", &save, &unpack_to)?.top;
                let j = ctx.jail(Area::Backups, None)?;
                let mut f = std::fs::File::open(&upload.path).map_err(|e| OpError::new(code::OP_FAILED, format!("the upload cannot be read: {e}")))?;
                let w = j.write(&name, &mut f, upload.bytes, &ctx.disk_guard(), true).map_err(OpError::from)?;
                Ok(json!({"backup": {"name": name, "bytes": w.bytes, "sha256": w.sha256, "paths": top}}))
            })
            .await?
        })
    }

    fn backup_delete(&self, name: String) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                let listed = backups_of(&si)?;
                let entry = listed.iter().find(|b| b["name"].as_str() == Some(name.as_str())).ok_or_else(|| OpError::new(code::NOT_FOUND, format!("no backup {name:?}")))?;
                match entry["reason"].as_str() {
                    Some("kilnctl") => {}
                    // no rotation touches these: only somebody at the server can say the world is no longer wanted
                    Some("replaced") => {
                        return Err(OpError::new(code::REFUSED, format!(
                            "{name} is the world that a restore replaced; it stays until somebody deletes its folder on the server itself"
                        )));
                    }
                    _ => return Err(OpError::new(code::REFUSED, format!("{name} is Kiln's own backup; Kiln keeps and rotates those"))),
                }
                let dir = si.backups().ok_or_else(|| OpError::new(code::NOT_FOUND, "this server has no backups folder"))?;
                super::docker::delete_backup(&dir, &name, &listed)
            })
            .await?
        })
    }

    fn mods(&self) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                let server = si.local_dir().map_err(OpError::from)?.to_path_buf();
                let list = local::list(&si)?;
                let receipt = crate::install::read_receipt(&server).ok().flatten();
                let out: Vec<Value> = list
                    .iter()
                    .map(|m| {
                        let unit = local::unit_of(m);
                        let kiln = receipt.as_ref().is_some_and(|r| r.files.iter().any(|f| f.path.eq_ignore_ascii_case(&unit) || f.path.to_ascii_lowercase().starts_with(&format!("{}/", unit.to_ascii_lowercase()))));
                        if kiln { local::entry(&server, m, "kiln", false, Some("kiln")) } else { local::entry(&server, m, "server", true, None) }
                    })
                    .collect();
                Ok(json!({"mods": out}))
            })
            .await?
        })
    }

    fn mods_add(&self, _ctx: OpCtx, upload: UploadFile, name: String, consent: local::Consent, _by: String) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                let dirs = crate::paths::DataDirs::locate().map_err(OpError::from)?;
                let named = local::named_upload(&upload, &name)?;
                local::add_path(&dirs, &si, &named.path, consent)
            })
            .await?
        })
    }

    fn mods_remove(&self, unit: String, consent: local::Consent, _by: String) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                let dirs = crate::paths::DataDirs::locate().map_err(OpError::from)?;
                local::remove(&dirs, &si, &unit, consent)
            })
            .await?
        })
    }

    fn mods_set_enabled(&self, unit: String, on: bool, consent: local::Consent, _by: String) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move { blocking(move || local::set_enabled(&si, &unit, on, consent)).await? })
    }

    fn mods_removed(&self) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                let dirs = crate::paths::DataDirs::locate().map_err(OpError::from)?;
                Ok(json!({"removed": local::removed_list(&dirs, &si)?}))
            })
            .await?
        })
    }

    fn mods_put_back(&self, name: String, _by: String) -> BoxFut<'_, OpResult> {
        let si = self.si.clone();
        Box::pin(async move {
            blocking(move || {
                let dirs = crate::paths::DataDirs::locate().map_err(OpError::from)?;
                local::put_back(&dirs, &si, &name)
            })
            .await?
        })
    }

    /// The server's own file is the file; `queryPort` is the instance file's (`query_port`: kilnctl's preflight refuses
    /// a server file that says another).
    fn settings_locks(&self) -> BoxFut<'_, std::result::Result<(String, Vec<String>), OpError>> {
        Box::pin(async { Ok(("file".to_string(), vec!["queryPort".to_string()])) })
    }

    fn config_owner(&self, _file: String) -> BoxFut<'_, std::result::Result<ConfigOwner, OpError>> {
        Box::pin(async { Ok(ConfigOwner::server()) })
    }
}

#[cfg(test)]
mod tests;
