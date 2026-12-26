//! Choosing a runtime for an install and keeping that version safe while the install is in progress.
//! A launcher without a download uses the runtime it ships and the zips the player adds ([`Carried`]).

use crate::program::PairedRuntime;
use serde::Serialize;
use kiln_manage::bundle::{self, RuntimeBundle, RuntimeManifest};
use kiln_manage::install::InstallOptions;
use kiln_manage::manifest::RunSide;
use kiln_manage::paths::DataDirs;
use kiln_manage::runtime_cleanup::{self, Cleaned, Keep, OldRuntime, Pick, Server, Users};
use kiln_manage::task::{Progress, Share};
use kiln_manage::Error;

/// The runtime an install goes on with. While it is held, cleaning up leaves its version alone.
pub struct Chosen {
    pub bundle: RuntimeBundle,
    /// What the check found in the paired runtime's file. `None`: a bundle the player has, not checked here.
    pub checked: Option<RuntimeManifest>,
    /// It was downloaded just now, so the game may have been started meanwhile.
    pub fetched: bool,
    _using: Using,
}

/// The versions installs are using now ([`Using`]).
static CHOSEN: std::sync::Mutex<Vec<String>> = std::sync::Mutex::new(Vec::new());

/// A version that stays while this lives.
struct Using(String);

impl Using {
    fn new(version: &str) -> Using {
        chosen().push(version.to_string());
        Using(version.to_string())
    }
}

impl Drop for Using {
    fn drop(&mut self) {
        let mut v = chosen();
        if let Some(i) = v.iter().position(|x| *x == self.0) {
            v.swap_remove(i);
        }
    }
}

fn chosen() -> std::sync::MutexGuard<'static, Vec<String>> {
    CHOSEN.lock().unwrap_or_else(|e| e.into_inner())
}

/// How much of an install that downloads first is the download, for its progress.
pub const DOWNLOAD_SHARE: f32 = 0.8;

impl Chosen {
    pub fn new(bundle: RuntimeBundle, checked: Option<RuntimeManifest>, fetched: bool) -> Chosen {
        let using = Using::new(&bundle.version);
        Chosen { bundle, checked, fetched, _using: using }
    }

    /// `options` for its install, which reads the file again: only what was checked goes into the game.
    pub fn options(&self, options: InstallOptions) -> InstallOptions {
        InstallOptions { checked: self.checked.clone().map(Box::new), ..options }
    }

    /// The progress of what comes after it: the whole, or what the download left.
    pub fn rest<'p>(&self, p: &'p mut dyn Progress) -> Share<'p> {
        Share::new(p, if self.fetched { DOWNLOAD_SHARE } else { 0.0 }, 1.0)
    }
}

/// The servers on this PC and the launcher's copies of the rented ones, with the folder each one's Kiln is in.
pub fn servers(d: &DataDirs) -> Vec<Server> {
    kiln_manage::data_folder::known_servers(d).into_iter().filter_map(|s| {
        let dir = match s.local_dir() {
            Ok(dir) => dir.to_path_buf(),
            // one the launcher has not read yet has no copy, and nothing of Kiln's that is known
            Err(_) => kiln_manage::rented::mirror::Layout::of(&s.id).ok().map(|l| l.mirror()).filter(|m| m.is_dir())?,
        };
        Some(Server { name: s.name, dir })
    }).collect()
}

/// Who has which runtime now.
fn users(d: &DataDirs) -> Users {
    let mut users = runtime_cleanup::users(d, &servers(d));
    users.add_unread_servers(d);
    users
}

/// The runtimes "Remove old runtimes" lists (kiln_manage::runtime_cleanup). `paired`: the runtime that belongs to this
/// launcher, carried or downloaded.
pub fn old_runtimes(d: &DataDirs, paired: Option<String>) -> Vec<OldRuntime> {
    // before the games are read: an install or pre-start pass that ends in between is in the one or in the other
    let installing = {
        let chosen = chosen();
        let prepassing = kiln_manage::prepass::lock_active_runtime_versions();
        let mut v = chosen.clone();
        v.extend(prepassing.versions());
        v
    };
    runtime_cleanup::plan(d, &Keep { paired, installing, users: users(d) })
}

/// Removes what the player ticked there.
pub fn remove_old(d: &DataDirs, paired: Option<String>, picks: &[Pick]) -> Result<Cleaned, Error> {
    remove_old_with(d, paired, picks, || users(d))
}

fn remove_old_with(d: &DataDirs, paired: Option<String>, picks: &[Pick], users: impl Fn() -> Users) -> Result<Cleaned, Error> {
    // no install or pre-start pass takes up a runtime until this is done: one that waits here then finds its file there, or says it is not
    let installing = chosen();
    let prepassing = kiln_manage::prepass::lock_active_runtime_versions();
    runtime_cleanup::remove(d, picks, &|| {
        let mut active = installing.clone();
        active.extend(prepassing.versions());
        Keep { paired: paired.clone(), installing: active, users: users() }
    })
}

/// Keep installs from starting or ending while the automatic cleanup checks their versions.
pub fn installing() -> impl std::ops::Deref<Target = Vec<String>> {
    chosen()
}

/// A runtime row. When a download is pending the direct launcher supplies its JSON.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Listed {
    #[serde(flatten)]
    pub bundle: RuntimeBundle,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pending: Option<PendingRuntime>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(transparent)]
pub struct PendingRuntime(Box<serde_json::value::RawValue>);

impl PendingRuntime {
    pub fn of(status: &impl Serialize) -> Result<Self, Error> {
        serde_json::value::to_raw_value(status).map(Self)
            .map_err(|e| Error::new(kiln_manage::ErrorCode::Internal, e.to_string()))
    }
}

pub(crate) fn runtime() -> &'static dyn PairedRuntime {
    crate::program::get().runtime.unwrap_or(&Carried)
}

pub fn version() -> Option<&'static str> {
    runtime().version()
}

pub fn bundles(d: &DataDirs) -> Result<Vec<RuntimeBundle>, Error> {
    runtime().bundles(d)
}

pub fn listed(d: &DataDirs) -> Result<Vec<Listed>, Error> {
    runtime().listed(d)
}

pub fn find(d: &DataDirs, version: &str) -> Result<(RuntimeBundle, RuntimeManifest), Error> {
    runtime().find(d, version)
}

pub fn knows(side: RunSide, sha256: &str) -> Option<bool> {
    runtime().knows(side, sha256)
}

pub fn ready(d: &DataDirs, version: &str, p: &mut dyn Progress) -> Result<Chosen, Error> {
    runtime().ready(d, version, p)
}

pub fn import(d: &DataDirs, zip: &std::path::Path) -> Result<RuntimeBundle, Error> {
    runtime().import(d, zip)
}

pub fn start(app: &tauri::AppHandle) {
    runtime().start(app)
}

/// Without a paired runtime: the bundles in `<data>/runtime/`, as they are.
pub struct Carried;

impl PairedRuntime for Carried {
    /// The paired runtime's whole version.
    fn version(&self) -> Option<&str> {
        None
    }

    fn bundles(&self, d: &DataDirs) -> Result<Vec<RuntimeBundle>, Error> {
        bundle::list(d)
    }

    fn listed(&self, d: &DataDirs) -> Result<Vec<Listed>, Error> {
        Ok(self.bundles(d)?.into_iter().map(|bundle| Listed { bundle, pending: None }).collect())
    }

    fn find(&self, d: &DataDirs, version: &str) -> Result<(RuntimeBundle, RuntimeManifest), Error> {
        let b = bundle::find(d, version)?;
        let m = bundle::read(&b.file)?;
        Ok((b, m))
    }

    fn knows(&self, _side: RunSide, _sha256: &str) -> Option<bool> {
        None
    }

    fn ready(&self, d: &DataDirs, version: &str, _p: &mut dyn Progress) -> Result<Chosen, Error> {
        // it stays from before it is looked up
        let using = Using::new(version);
        Ok(Chosen { bundle: bundle::find(d, version)?, checked: None, fetched: false, _using: using })
    }

    fn import(&self, d: &DataDirs, zip: &std::path::Path) -> Result<RuntimeBundle, Error> {
        bundle::import(d, zip)
    }

    fn start(&'static self, _app: &tauri::AppHandle) {}

    fn selftest(&self) -> Result<String, String> {
        Ok("ships its Kiln runtime".into())
    }
}

/// In every build: the Nexus Mods one has "Remove old runtimes" too.
#[cfg(test)]
mod old_runtimes_tests {
    use super::*;
    use kiln_manage::ErrorCode;
    use kiln_manage::runtime_cleanup::{Reason, Stay};

    #[test]
    fn an_install_and_a_removal_never_take_the_same_runtime() {
        let root = std::env::temp_dir().join(format!("kl-old-runtimes-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.join("data"));
        let v: Vec<String> = (1..=3).map(|n| {
            let stage = root.join(format!("stage-{n}"));
            std::fs::create_dir_all(stage.join("core")).unwrap();
            std::fs::write(stage.join("core/dinput8.dll"), b"proxy").unwrap();
            std::fs::write(stage.join("kiln-runtime.json"), format!(r#"{{ "format": 1, "kiln": "0.2.0-dev.91.{n}", "abi": 1, "components": {{ "core": {{ "sides": ["client"] }} }} }}"#)).unwrap();
            let zip = bundle::create(&stage, &root.join("out"), &bundle::CreateOptions { source_date_epoch: 1_790_000_000 + n, git: "1111111".into() }).unwrap();
            bundle::import(&d, &zip).unwrap().version
        }).collect();
        let own = Some(v[2].clone());
        let list = || runtime_cleanup::plan(&d, &Keep { paired: own.clone(), installing: chosen().clone(), users: Users::default() });
        let why = || list().into_iter().map(|o| o.kept).collect::<Vec<_>>();
        assert_eq!(why(), [Some(Reason::Launcher), None, None]);
        let all: Vec<Pick> = list().into_iter().map(|o| Pick { file: o.file, stamp: o.stamp }).collect();
        let remove = || remove_old_with(&d, own.clone(), &all, Users::default).unwrap();

        let p = &mut kiln_manage::task::NoProgress;
        assert_eq!(serde_json::to_string(&Carried.listed(&d).unwrap()).unwrap(), serde_json::to_string(&bundle::list(&d).unwrap()).unwrap());
        let installing = Carried.ready(&d, &v[0], p).unwrap();
        assert_eq!(why(), [Some(Reason::Launcher), None, Some(Reason::Installing)]);
        let out = remove();
        assert_eq!(out.removed.iter().map(|f| f.version.as_str()).collect::<Vec<_>>(), [v[1].as_str()]);
        assert_eq!(out.stayed.iter().map(|s| s.why.clone()).collect::<Vec<_>>(), [Stay::Kept { kept: Reason::Launcher }, Stay::Kept { kept: Reason::Installing }]);
        assert!(installing.bundle.file.is_file());
        // the install ended, and an install of one that is gone says so and holds nothing
        drop(installing);
        assert_eq!(Carried.ready(&d, &v[1], p).err().unwrap().code, ErrorCode::NotFound);
        assert_eq!(remove().removed.iter().map(|f| f.version.as_str()).collect::<Vec<_>>(), [v[0].as_str()]);
        assert_eq!(bundle::list(&d).unwrap().into_iter().map(|b| b.version).collect::<Vec<_>>(), [v[2].clone()]);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn a_running_prepass_holds_its_runtime_against_removal() {
        let root = std::env::temp_dir().join(format!("kl-old-runtimes-prepass-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.join("data"));
        let v: Vec<String> = (1..=2).map(|n| {
            let stage = root.join(format!("stage-{n}"));
            std::fs::create_dir_all(stage.join("core")).unwrap();
            std::fs::write(stage.join("core/dinput8.dll"), b"proxy").unwrap();
            std::fs::write(stage.join("kiln-runtime.json"), format!(r#"{{ "format": 1, "kiln": "0.2.0-dev.92.{n}", "abi": 1, "components": {{ "core": {{ "sides": ["client"] }} }} }}"#)).unwrap();
            let zip = bundle::create(&stage, &root.join("out"), &bundle::CreateOptions { source_date_epoch: 1_790_000_100 + n, git: "1111111".into() }).unwrap();
            bundle::import(&d, &zip).unwrap().version
        }).collect();
        let own = Some(v[1].clone());
        let hold = kiln_manage::prepass::RuntimeHold::new(&v[0]);
        let list = old_runtimes(&d, own.clone());
        assert_eq!(list.iter().find(|o| o.version == v[0]).unwrap().kept, Some(Reason::Installing));
        let picks: Vec<Pick> = list.into_iter().map(|o| Pick { file: o.file, stamp: o.stamp }).collect();
        let out = remove_old_with(&d, own.clone(), &picks, Users::default).unwrap();
        assert!(out.removed.is_empty());
        assert!(out.stayed.iter().any(|s| s.why == Stay::Kept { kept: Reason::Installing }));
        drop(hold);
        let out = remove_old_with(&d, own, &picks, Users::default).unwrap();
        assert_eq!(out.removed.iter().map(|f| f.version.as_str()).collect::<Vec<_>>(), [v[0].as_str()]);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn a_prepass_starting_mid_removal_cannot_lose_its_runtime() {
        let root = std::env::temp_dir().join(format!("kl-old-runtimes-prepass-race-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.join("data"));
        let v: Vec<String> = (1..=2).map(|n| {
            let stage = root.join(format!("stage-{n}"));
            std::fs::create_dir_all(stage.join("core")).unwrap();
            std::fs::write(stage.join("core/dinput8.dll"), b"proxy").unwrap();
            std::fs::write(stage.join("kiln-runtime.json"), format!(r#"{{ "format": 1, "kiln": "0.2.0-dev.93.{n}", "abi": 1, "components": {{ "core": {{ "sides": ["client"] }} }} }}"#)).unwrap();
            let zip = bundle::create(&stage, &root.join("out"), &bundle::CreateOptions { source_date_epoch: 1_790_000_200 + n, git: "1111111".into() }).unwrap();
            bundle::import(&d, &zip).unwrap().version
        }).collect();
        let own = Some(v[1].clone());
        let list = old_runtimes(&d, own.clone());
        let target_file = d.runtime().join(&list.iter().find(|o| o.version == v[0]).unwrap().file);
        let picks: Vec<Pick> = list.into_iter().filter(|o| o.version == v[0]).map(|o| Pick { file: o.file, stamp: o.stamp }).collect();

        let (acquired_tx, acquired_rx) = std::sync::mpsc::channel();
        let (release_tx, release_rx) = std::sync::mpsc::channel();
        let release_rx = std::sync::Mutex::new(Some(release_rx));
        let acquired_mid_remove = std::sync::atomic::AtomicBool::new(false);
        let v0 = v[0].clone();
        let handle = std::sync::Mutex::new(None);
        let out = remove_old_with(&d, own, &picks, || {
            let mut slot = handle.lock().unwrap();
            if slot.is_none() {
                let v0_c = v0.clone();
                let tx = acquired_tx.clone();
                let rx = release_rx.lock().unwrap().take().unwrap();
                *slot = Some(std::thread::spawn(move || {
                    let _hold = kiln_manage::prepass::RuntimeHold::new(&v0_c);
                    let _ = tx.send(());
                    let _ = rx.recv();
                }));
                if acquired_rx.recv_timeout(std::time::Duration::from_millis(60)).is_ok() {
                    acquired_mid_remove.store(true, std::sync::atomic::Ordering::SeqCst);
                }
            }
            Users::default()
        }).unwrap();
        let mid = acquired_mid_remove.load(std::sync::atomic::Ordering::SeqCst);
        if !mid {
            acquired_rx.recv().unwrap();
        }
        // If RuntimeHold::new succeeded during remove_old_with, target_file must NOT have been deleted while held.
        // With ACTIVE_VERSIONS locked across remove_old_with, RuntimeHold::new blocks until removal finishes (mid == false).
        assert!(!mid || target_file.is_file(), "prepass acquired RuntimeHold mid-removal and its runtime was still deleted");
        assert!(!mid, "RuntimeHold::new must block while remove_old_with runs");
        assert_eq!(out.removed.iter().map(|f| f.version.as_str()).collect::<Vec<_>>(), [v[0].as_str()]);
        let _ = release_tx.send(());
        handle.into_inner().unwrap().unwrap().join().unwrap();
        let _ = std::fs::remove_dir_all(&root);
    }
}
