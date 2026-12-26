//! The Kiln runtime this launcher belongs to, when the launcher does not carry it: a direct build is made with a pin
//! (`KILN_LAUNCHER_RUNTIME_PIN`, build.rs; kiln_runtime_fetch::runtime_pack::RuntimePin) that says which runtime it is, where
//! it is and what its bytes are. It is downloaded when the player first installs Kiln, and after a launcher update for
//! the games that are offered it. The launcher never asks a server which runtime is the newest.
//!
//! Until it is there the runtime is on offer like any bundle the launcher has ([`PairedRuntime::listed`]'s `pending` says what the
//! download is), so the first install, an update, a switch back from a test build and a server's install choose the same
//! one they would choose afterwards. [`PairedRuntime::ready`] is asked by every one of them before it installs.
//!
//! The Nexus Mods build (no `runtime-fetch` feature) and a build without a pin (a developer's) have none of this: they
//! use the runtime they ship (commands/runtime.rs `import_shipped`) and the zips the player adds.

use kiln_launcher_lib::commands::app::launcher_log;
use kiln_launcher_lib::pair::{Carried, Chosen, DOWNLOAD_SHARE, Listed, PendingRuntime, installing, servers};
use kiln_launcher_lib::program::PairedRuntime;
use kiln_manage::bundle::{self, RuntimeBundle, RuntimeManifest};
use kiln_manage::install;
use kiln_manage::manifest::RunSide;
use kiln_manage::net::{Client, Transport, UreqTransport};
use kiln_manage::paths::DataDirs;
use kiln_manage::task::{Progress, Share};
use kiln_manage::Error;
use kiln_runtime_fetch::runtime_fetch::{self, Cancelable, PairState, Source};
use kiln_runtime_fetch::runtime_pack::RuntimePin;
use std::path::{Path, PathBuf};
use std::sync::{Arc, OnceLock};

/// The task stage of a download: the window offers its Cancel (ui/TaskProgress.tsx, the Deck's Kiln screen).
const STAGE: &str = "runtime_download";
const INSTALL_STAGE: &str = "runtime_install";

/// The program's build script checked the pin. An empty string means a build without a pin.
pub struct Pinned {
    text: &'static str,
    pin: OnceLock<Option<RuntimePin>>,
}

impl Pinned {
    pub const fn new(text: &'static str) -> Self {
        Self { text, pin: OnceLock::new() }
    }

    pub fn pin(&self) -> Option<&RuntimePin> {
        self.pin.get_or_init(|| {
            if self.text.is_empty() { return None; }
            RuntimePin::parse(self.text).map_err(|e| launcher_log("runtime", &e.message)).ok()
        }).as_ref()
    }
}

impl PairedRuntime for Pinned {
    fn version(&self) -> Option<&str> {
        self.pin().map(|p| p.version.as_str())
    }

    fn bundles(&self, d: &DataDirs) -> Result<Vec<RuntimeBundle>, Error> {
        Ok(self.listed(d)?.into_iter().map(|l| l.bundle).collect())
    }

    fn listed(&self, d: &DataDirs) -> Result<Vec<Listed>, Error> {
        match self.pin() {
            Some(pin) => listed_with(d, pin),
            None => Carried.listed(d),
        }
    }

    fn find(&self, d: &DataDirs, version: &str) -> Result<(RuntimeBundle, RuntimeManifest), Error> {
        match self.pin() {
            Some(pin) if pin.version == version => Ok((pin.bundle(&runtime_fetch::place(d, pin)), pin.about.clone())),
            _ => Carried.find(d, version),
        }
    }

    /// Whether the paired runtime knows the game's exe, downloaded or not.
    fn knows(&self, side: RunSide, sha256: &str) -> Option<bool> {
        self.pin().map(|p| kiln_manage::direct::known_in_manifest(&p.about, side, sha256))
    }

    /// The bundle of `version` for an install, every byte of the paired runtime checked now, and downloaded first when
    /// it is not there (or not it). Any other version is the bundle the player has.
    fn ready(&self, d: &DataDirs, version: &str, p: &mut dyn Progress) -> Result<Chosen, Error> {
        match self.pin() {
            Some(pin) if pin.version == version => ready_with(d, pin, &Cancelable::new(Arc::new(UreqTransport::new())), p),
            _ => Carried.ready(d, version, p),
        }
    }

    fn import(&self, d: &DataDirs, zip: &Path) -> Result<RuntimeBundle, Error> {
        match self.pin() {
            Some(pin) => runtime_fetch::import_by_hand(d, pin, zip),
            None => Carried.import(d, zip),
        }
    }

    /// Once per start: a game or server that has Kiln and is offered the paired runtime (the launcher was updated, or
    /// went back from a test build) gets it downloaded now, also while the game runs; it goes in as every update does,
    /// with the game closed. A first install waits for the player's Install. A download that fails here is not tried
    /// again by itself: Update game does it.
    fn start(&'static self, app: &tauri::AppHandle) {
        let Some(pin) = self.pin() else { return };
        remove_carried();
        let Ok(d) = kiln_launcher_lib::state::dirs() else { return };
        if runtime_fetch::status(&d, pin).state == PairState::Ready || !wanted(&d, pin) {
            return;
        }
        let a = app.clone();
        kiln_launcher_lib::commands::app::spawn_task(app, STAGE, format!("Download Kiln {}", pin.kiln()), move |p| {
            let got = self.ready(&kiln_launcher_lib::state::dirs()?, &pin.version, p)?;
            kiln_launcher_lib::state::forget_install_states();
            for g in kiln_manage::game::known(&kiln_launcher_lib::state::dirs()?).unwrap_or_default() {
                kiln_launcher_lib::watch::emit_status(&a, &g.id);
            }
            p.report(Some(1.0), &format!("Kiln {} is ready to install", pin.kiln()));
            kiln_launcher_lib::commands::app::to_value(&got.bundle)
        });
    }

    fn selftest(&self) -> Result<String, String> {
        let Some(pin) = self.pin() else {
            if !self.text.is_empty() || option_env!("KILN_RELEASE_BUILD").is_some() {
                return Err("the pin of this launcher's Kiln runtime cannot be read".into());
            }
            return Ok("no paired runtime (not a release build): this launcher uses the runtime zips the player adds".into());
        };
        let beta = kiln_launcher_lib::distribution::beta().map(|n| format!("-beta.{n}")).unwrap_or_default();
        if pin.release != format!("{}{beta}", pin.kiln()) {
            return Err(format!("release {} with Kiln {}", pin.release, pin.version));
        }
        Ok(format!("{}: {} ({} bytes), or {}", pin.version, pin.pack.urls[0], pin.pack.size, pin.zip.name))
    }
}

/// `<data>/runtime/`'s bundles with the paired runtime among them, newest first. It is listed once, as the pin
/// describes it: a file that only says it is that version does not stand for it, there or not.
fn listed_with(d: &DataDirs, pin: &RuntimePin) -> Result<Vec<Listed>, Error> {
    let mut out: Vec<Listed> = bundle::list(d)?.into_iter().filter(|b| b.version != pin.version).map(|bundle| Listed { bundle, pending: None }).collect();
    let status = runtime_fetch::status(d, pin);
    let pending = (status.state != PairState::Ready).then(|| PendingRuntime::of(&status)).transpose()?;
    out.push(Listed { bundle: pin.bundle(&runtime_fetch::place(d, pin)), pending });
    out.sort_by(|a, b| bundle::compare(&b.bundle, &a.bundle));
    Ok(out)
}

/// Used also by the pipeline's standalone test entry point, whose transport is confined to the lab.
#[doc(hidden)]
pub fn ready_with(d: &DataDirs, pin: &RuntimePin, net: &dyn Transport, p: &mut dyn Progress) -> Result<Chosen, Error> {
    if let Ok((bundle, manifest)) = runtime_fetch::ready(d, pin) {
        return Ok(Chosen::new(bundle, Some(manifest), false));
    }
    p.stage(STAGE);
    let client = Client::new(runtime_fetch::policy(), net, &runtime_fetch::user_agent());
    let got = runtime_fetch::fetch_after_others(d, pin, &client, &mut Share::new(p, 0.0, DOWNLOAD_SHARE))?;
    p.stage(INSTALL_STAGE);
    if got.source != Source::Kept {
        launcher_log("runtime", &format!("Kiln {} downloaded ({:?}, {} bytes) and checked", pin.version, got.source, got.fetched));
        clean(d, pin, &server_folders(d));
    }
    Ok(Chosen::new(got.bundle, Some(got.manifest), true))
}

/// Earlier downloads of Kiln's own that no game, no server and no running install uses (runtime_fetch::clean).
/// Fails soft: what stays goes after the next download.
fn clean(d: &DataDirs, pin: &RuntimePin, servers: &[PathBuf]) {
    let installing = installing();
    let prepassing = kiln_manage::prepass::lock_active_runtime_versions();
    if let Some(p) = runtime_fetch::unread_server(d) {
        launcher_log("runtime", &format!("{} cannot be read, so which Kiln that server has is not known: no earlier Kiln download is removed", p.display()));
        return;
    }
    let Some(mut keep) = runtime_fetch::in_use(d, servers) else {
        launcher_log("runtime", "a game's or server's Kiln cannot be read now: no earlier Kiln download is removed");
        return;
    };
    keep.extend(installing.iter().cloned());
    keep.extend(prepassing.versions());
    match runtime_fetch::clean(d, pin, &keep) {
        Ok(gone) if gone.is_empty() => {}
        Ok(gone) => launcher_log("runtime", &format!("removed earlier Kiln downloads nothing uses: {}", gone.join(", "))),
        Err(e) => launcher_log("runtime", &format!("earlier Kiln downloads stay: {}", e.message)),
    }
}

fn server_folders(d: &DataDirs) -> Vec<PathBuf> {
    servers(d).into_iter().map(|s| s.dir).collect()
}

fn wanted(d: &DataDirs, pin: &RuntimePin) -> bool {
    let games = kiln_manage::game::known(d).unwrap_or_default();
    games.iter().any(|g| kiln_launcher_lib::state::install_state_now(d, g).is_ok_and(|st| offered(&st, pin)))
        || server_folders(d).iter().any(|dir| install::read_receipt(dir).ok().flatten().is_some_and(|r| server_behind(&r, pin)))
}

/// The game has Kiln, and the paired runtime is its update or its way back.
fn offered(st: &install::InstallState, pin: &RuntimePin) -> bool {
    st.upgrade_available.as_deref() == Some(pin.version.as_str()) || st.switch_back.as_ref().is_some_and(|s| s.to == pin.version)
}

fn server_behind(r: &install::InstallReceipt, pin: &RuntimePin) -> bool {
    bundle::compare_versions(&pin.version, &r.runtime.version).is_gt()
}

/// An update over a Windows install that carried its runtime leaves that zip beside the launcher (142 MB nothing
/// reads any more, and the new uninstaller does not know it). The setup puts nothing else in that folder.
fn remove_carried() {
    if let Some(zip) = carried_runtime() {
        match remove_carried_at(&zip) {
            Ok(true) => launcher_log("runtime", &format!("removed the runtime an earlier launcher carried: {}", zip.display())),
            Ok(false) => {}
            Err(e) => launcher_log("runtime", &format!("{} stays: {}", zip.display(), e.message)),
        }
    }
}

/// Removes `zip` when it is a plain file and a Kiln runtime, and its folder when that is empty then.
fn remove_carried_at(zip: &Path) -> Result<bool, Error> {
    if !std::fs::symlink_metadata(zip).is_ok_and(|m| m.is_file()) || bundle::read(zip).is_err() {
        return Ok(false);
    }
    std::fs::remove_file(zip).map_err(kiln_manage::util::io_at(zip, "removing"))?;
    if let Some(dir) = zip.parent() {
        let _ = std::fs::remove_dir(dir);
    }
    Ok(true)
}

/// The runtime zip beside a launcher the Windows setup installed (an earlier one carried it; this crate removes it when
/// this one does not).
fn carried_runtime() -> Option<std::path::PathBuf> {
    let exe = std::env::current_exe().ok().filter(|_| kiln_launcher_lib::own_files::nsis())?;
    Some(exe.parent()?.join(kiln_launcher_lib::commands::runtime::SHIPPED_RUNTIME)).filter(|p| p.is_file())
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::ErrorCode;
    use kiln_manage::install::{InstallOptions, InstallState};
    use kiln_manage::net::{Response, Transport, WireRequest};
    use kiln_runtime_fetch::runtime_fetch::PairStatus;
    use std::io::Write;
    use std::path::{Path, PathBuf};
    use std::sync::Mutex;

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn lab(tag: &str) -> (Tmp, DataDirs) {
        let t = Tmp(std::env::temp_dir().join(format!("kl-pair-{tag}-{}", std::process::id())));
        let _ = std::fs::remove_dir_all(&t.0);
        let d = DataDirs::at(t.0.join("data"));
        std::fs::create_dir_all(d.runtime()).unwrap();
        (t, d)
    }

    /// The small release every reader of the format is tested with (crates/kiln-runtime-fetch/tests/runtime_fetch.rs).
    fn fixture(name: &str) -> Vec<u8> {
        std::fs::read(Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../../crates/kiln-runtime-fetch/tests/fixtures/runtime-pack").join(name)).unwrap()
    }

    fn pending(status: &PendingRuntime) -> PairStatus {
        serde_json::from_value(serde_json::to_value(status).unwrap()).unwrap()
    }

    fn pin() -> RuntimePin {
        RuntimePin::parse(&String::from_utf8(fixture("kiln-runtime-pin.json")).unwrap()).unwrap()
    }

    /// Serves the release's files by their pinned addresses, from where a Range asks.
    struct Net {
        asked: Mutex<Vec<String>>,
        /// The connection breaks after this many bytes.
        cut: Option<usize>,
    }

    impl Net {
        fn new(cut: Option<usize>) -> Net {
            Net { asked: Mutex::new(Vec::new()), cut }
        }
        fn asked(&self) -> usize {
            self.asked.lock().unwrap().len()
        }
    }

    impl Transport for Net {
        fn exchange(&self, _: WireRequest) -> kiln_manage::Result<Response> {
            panic!("a runtime download streams")
        }
        fn download(&self, req: WireRequest, sink: &mut dyn Write) -> kiln_manage::Result<Response> {
            let url = req.url.wire();
            self.asked.lock().unwrap().push(url.clone());
            let pin = pin();
            let Some(a) = [&pin.pack, &pin.zip].into_iter().find(|a| a.urls[0] == url) else { return Err(kiln_manage::net::network_error(&req.url)) };
            let data = fixture(&a.name);
            let from = req.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case("range"))
                .map(|(_, v)| v.trim_start_matches("bytes=").trim_end_matches('-').parse::<usize>().unwrap());
            let rest = &data[from.unwrap_or(0)..];
            for c in rest[..self.cut.unwrap_or(rest.len()).min(rest.len())].chunks(4096) {
                sink.write_all(c)?;
            }
            if self.cut.is_some() {
                return Err(kiln_manage::net::network_error(&req.url));
            }
            Ok(match from {
                None => Response { status: 200, ..Default::default() },
                Some(n) => Response { status: 206, headers: vec![("Content-Range".into(), format!("bytes {n}-{}/{}", data.len() - 1, data.len()))], body: Vec::new() },
            })
        }
    }

    /// A bundle of another version in `<data>/runtime/`.
    fn other_bundle(t: &Tmp, d: &DataDirs, kiln: &str, epoch: i64) -> RuntimeBundle {
        let stage = t.0.join(format!("stage-{kiln}"));
        std::fs::create_dir_all(stage.join("core/kiln")).unwrap();
        std::fs::write(stage.join("core/dinput8.dll"), b"proxy").unwrap();
        std::fs::write(stage.join("core/kiln/kiln-core.dll"), kiln).unwrap();
        std::fs::write(stage.join("kiln-runtime.json"), format!(r#"{{ "format": 1, "kiln": "{kiln}", "abi": 1, "components": {{ "core": {{ "sides": ["client", "server"] }} }} }}"#)).unwrap();
        let zip = bundle::create(&stage, &t.0.join("out"), &bundle::CreateOptions { source_date_epoch: epoch, git: "1111111".into() }).unwrap();
        bundle::import(d, &zip).unwrap()
    }

    fn state_with(version: &str, installer: &str) -> InstallState {
        serde_json::from_value(serde_json::json!({
            "installed": true, "proxy": null, "modified": [], "upgradeAvailable": null,
            "receipt": { "format": 1, "installId": "x", "installed": "2026-12-20T00:00:00Z", "installer": installer,
                "runtime": { "version": version, "components": ["core"] }, "side": "client", "files": [], "replaced": [] },
        })).unwrap()
    }

    #[test]
    fn the_paired_runtime_is_on_offer_before_it_is_downloaded() {
        let ((t, d), pin) = (lab("offer"), pin());
        // nothing there: a first install has its runtime, with what the download is
        let list = listed_with(&d, &pin).unwrap();
        let mut v = serde_json::to_value(&list).unwrap();
        assert_eq!((v.as_array().unwrap().len(), v[0]["version"].as_str()), (1, Some(pin.version.as_str())));
        assert_eq!(v[0]["pending"]["size"], pin.pack.size);
        assert_eq!(v[0]["pending"]["zipUrl"], pin.zip.urls[0].as_str());
        v[0].as_object_mut().unwrap().remove("pending");
        // an older and a newer one beside it: newest first, as the page lists them
        let older = other_bundle(&t, &d, "0.2.0-dev.98.1", 1_790_000_000);
        let newer = other_bundle(&t, &d, "0.2.0-dev.99.2", 1_799_000_000);
        let versions = |l: &[Listed]| l.iter().map(|l| (l.bundle.version.clone(), l.pending.is_some())).collect::<Vec<_>>();
        let want = |pending| vec![(newer.version.clone(), false), (pin.version.clone(), pending), (older.version.clone(), false)];
        assert_eq!(versions(&listed_with(&d, &pin).unwrap()), want(true));

        // the game's update and its way back are decided as with the runtime there
        let bundles: Vec<_> = listed_with(&d, &pin).unwrap().into_iter().map(|l| l.bundle).collect();
        let mut st = state_with(&older.version, "kiln-launcher 0.2.0-dev.98.1");
        kiln_launcher_lib::state::runtime_policy(&mut st, RunSide::Client, Some(&pin.version), false, &bundles);
        assert_eq!((st.upgrade_available.as_deref(), &st.switch_back), (Some(pin.version.as_str()), &None));
        assert!(offered(&st, &pin));
        let mut st = state_with(&newer.version, "kiln-launcher 0.2.0-dev.99.2 beta 1");
        kiln_launcher_lib::state::runtime_policy(&mut st, RunSide::Client, Some(&pin.version), false, &bundles);
        assert_eq!((st.upgrade_available.as_deref(), st.switch_back.as_ref().map(|s| s.to.as_str())), (None, Some(pin.version.as_str())));
        assert!(offered(&st, &pin));
        // the newer runtime was the player's own choice: nothing is offered, so nothing is downloaded
        let mut st = state_with(&newer.version, "kiln-launcher 0.2.0-dev.99.1");
        kiln_launcher_lib::state::runtime_policy(&mut st, RunSide::Client, Some(&pin.version), false, &bundles);
        assert!(!offered(&st, &pin) && st.switch_back.is_none());
        // a test build of the launcher offers the newest there is, its own also before it is there
        let without_newer: Vec<_> = bundles.iter().filter(|b| b.version != newer.version).cloned().collect();
        let mut st = state_with(&older.version, "kiln-launcher 0.2.0-dev.98.1");
        kiln_launcher_lib::state::runtime_policy(&mut st, RunSide::Client, Some(&pin.version), true, &without_newer);
        assert_eq!(st.upgrade_available.as_deref(), Some(pin.version.as_str()));

        // there, and then a file that only has its name
        std::fs::write(runtime_fetch::place(&d, &pin), fixture(&pin.zip.name)).unwrap();
        assert_eq!(versions(&listed_with(&d, &pin).unwrap()), want(false));
        assert_eq!(serde_json::to_value(&listed_with(&d, &pin).unwrap()[1]).unwrap(), v[0], "the bundle is listed the same before and after");
        let found = bundle::list(&d).unwrap().into_iter().find(|b| b.version == pin.version).unwrap();
        assert_eq!(listed_with(&d, &pin).unwrap()[1].bundle, found, "and as the folder says it");
        // a copy of it the player put there under another name is the same row, not a second one
        let copy = d.runtime().join(&pin.zip.name);
        std::fs::write(&copy, fixture(&pin.zip.name)).unwrap();
        assert_eq!(versions(&listed_with(&d, &pin).unwrap()), want(false));
        std::fs::remove_file(copy).unwrap();
        let twin = t.0.join("out").join(older.file.file_name().unwrap());
        std::fs::copy(&twin, runtime_fetch::place(&d, &pin)).unwrap();
        assert_eq!(listed_with(&d, &pin).unwrap().iter().filter(|l| l.bundle.version == pin.version).map(|l| l.pending.as_ref().map(|s| pending(s).state)).collect::<Vec<_>>(),
            [Some(PairState::Different)]);
    }

    #[test]
    fn an_install_downloads_it_once_and_checks_every_byte_before_each_use() {
        let ((_t, d), pin, net) = (lab("ready"), pin(), Net::new(None));
        #[derive(Default)]
        struct Seen(Vec<String>, Vec<Option<f32>>);
        impl Progress for Seen {
            fn report(&mut self, f: Option<f32>, _: &str) {
                self.1.push(f);
            }
            fn stage(&mut self, id: &str) {
                self.0.push(id.into());
            }
        }
        let mut p = Seen::default();
        let b = ready_with(&d, &pin, &net, &mut p).unwrap();
        assert!(b.fetched && b.bundle.version == pin.version);
        assert_eq!(p.0, ["runtime_download", "runtime_install"]);
        assert!(p.1.iter().flatten().all(|f| *f <= 0.801), "{:?}", p.1);
        b.rest(&mut p).report(Some(0.5), "installing");
        assert!(p.1.last().unwrap().is_some_and(|f| (f - 0.9).abs() < 0.001), "the install is the rest of the bar");
        assert_eq!(std::fs::read(&b.bundle.file).unwrap(), fixture(&pin.zip.name));
        // its install reads the file again: it goes by what was checked
        assert_eq!(b.options(InstallOptions::default()).checked.as_deref(), Some(&bundle::read(&b.bundle.file).unwrap()));
        drop(b);
        let asked = net.asked();
        let b = ready_with(&d, &pin, &net, &mut p).unwrap();
        assert!(!b.fetched && b.options(InstallOptions::default()).checked.is_some());
        assert_eq!(net.asked(), asked, "it is there");
        // changed in place, its size and time as they were: the install does not take it
        let file = b.bundle.file.clone();
        let at = std::fs::metadata(&file).unwrap().modified().unwrap();
        let mut bytes = fixture(&pin.zip.name);
        let mid = bytes.len() / 2;
        bytes[mid] ^= 1;
        std::fs::write(&file, &bytes).unwrap();
        std::fs::File::options().write(true).open(&file).unwrap().set_modified(at).unwrap();
        assert!(ready_with(&d, &pin, &net, &mut p).unwrap().fetched);
        assert_eq!(std::fs::read(&file).unwrap(), fixture(&pin.zip.name));
    }

    #[test]
    fn two_installs_at_once_share_one_download() {
        let ((_t, d), pin, net) = (lab("two"), pin(), Net::new(None));
        std::thread::scope(|s| {
            let runs: Vec<_> = (0..3).map(|_| s.spawn(|| ready_with(&d, &pin, &net, &mut kiln_manage::task::NoProgress).map(|b| b.bundle.version.clone()))).collect();
            for r in runs {
                assert_eq!(r.join().unwrap().unwrap(), pin.version);
            }
        });
        assert_eq!(net.asked(), 1);
    }

    #[test]
    fn a_canceled_or_broken_download_installs_nothing_and_goes_on_later() {
        let ((t, d), pin) = (lab("cancel"), pin());
        let older = other_bundle(&t, &d, "0.2.0-dev.98.1", 1_790_000_000);
        struct Cancel;
        impl Progress for Cancel {
            fn report(&mut self, _: Option<f32>, _: &str) {}
            fn canceled(&self) -> bool {
                true
            }
        }
        let net = Net::new(None);
        assert_eq!(ready_with(&d, &pin, &net, &mut Cancel).err().unwrap().code, ErrorCode::Canceled);
        assert_eq!(ready_with(&d, &pin, &Net::new(Some(20_000)), &mut kiln_manage::task::NoProgress).err().unwrap().code, ErrorCode::Network);
        let l = listed_with(&d, &pin).unwrap();
        assert_eq!(pending(l[0].pending.as_ref().unwrap()).arrived, 20_000, "the page says how much is there");
        assert!(l[1].bundle == older && older.file.is_file(), "the runtime before it stays");
        assert!(ready_with(&d, &pin, &net, &mut kiln_manage::task::NoProgress).unwrap().fetched);
    }

    #[test]
    fn cleaning_up_leaves_what_a_running_install_uses() {
        let ((t, d), pin, net) = (lab("clean"), pin(), Net::new(None));
        // three older ones Kiln downloaded itself, so the oldest is neither of the newest two
        let olds: Vec<_> = (1..=3).map(|n| other_bundle(&t, &d, &format!("0.2.0-dev.97.{n}"), 1_780_000_000 + n)).collect();
        ready_with(&d, &pin, &net, &mut kiln_manage::task::NoProgress).unwrap();
        let ledger = d.runtime().join("fetched.json");
        let mut v: serde_json::Value = serde_json::from_slice(&std::fs::read(&ledger).unwrap()).unwrap();
        for b in &olds {
            let m = std::fs::metadata(&b.file).unwrap();
            let modified = m.modified().unwrap().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos() as u64;
            v["files"].as_array_mut().unwrap().push(serde_json::json!({ "version": b.version, "sha256": b.sha256, "size": m.len(), "fetched": "2026-12-01T00:00:00Z", "modified": modified }));
        }
        std::fs::write(&ledger, v.to_string()).unwrap();
        let using = Chosen::new(olds[0].clone(), None, false);
        // a server that cannot be read: nothing is removed
        clean(&d, &pin, &[t.0.join("unplugged")]);
        assert!(olds.iter().all(|b| b.file.is_file()));
        // a server whose record is damaged, or a newer launcher's, is in no list of servers: it may have any of them
        let record = d.root.join("servers/my-server.json");
        std::fs::create_dir_all(record.parent().unwrap()).unwrap();
        for text in ["{", r#"{ "id": "my-server", "name": "My server", "runner": { "new": true } }"#] {
            std::fs::write(&record, text).unwrap();
            assert!(kiln_manage::data_folder::known_servers(&d).iter().all(|s| s.id != "my-server"));
            clean(&d, &pin, &[]);
            assert!(olds.iter().all(|b| b.file.is_file()), "{text}");
        }
        std::fs::remove_file(&record).unwrap();
        clean(&d, &pin, &[]);
        assert_eq!(olds.iter().map(|b| b.file.is_file()).collect::<Vec<_>>(), [true, false, true], "the paired and the newest before it, and the one in use");
        drop(using);
        clean(&d, &pin, &[]);
        assert!(!olds[0].file.is_file());
    }

    #[test]
    fn cleaning_up_leaves_what_a_running_prepass_uses() {
        let ((t, d), pin, net) = (lab("clean-prepass"), pin(), Net::new(None));
        let olds: Vec<_> = (1..=3).map(|n| other_bundle(&t, &d, &format!("0.2.0-dev.96.{n}"), 1_780_000_100 + n)).collect();
        ready_with(&d, &pin, &net, &mut kiln_manage::task::NoProgress).unwrap();
        let ledger = d.runtime().join("fetched.json");
        let mut v: serde_json::Value = serde_json::from_slice(&std::fs::read(&ledger).unwrap()).unwrap();
        for b in &olds {
            let m = std::fs::metadata(&b.file).unwrap();
            let modified = m.modified().unwrap().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos() as u64;
            v["files"].as_array_mut().unwrap().push(serde_json::json!({ "version": b.version, "sha256": b.sha256, "size": m.len(), "fetched": "2026-12-01T00:00:00Z", "modified": modified }));
        }
        std::fs::write(&ledger, v.to_string()).unwrap();
        let hold = kiln_manage::prepass::RuntimeHold::new(&olds[0].version);
        clean(&d, &pin, &[]);
        assert_eq!(olds.iter().map(|b| b.file.is_file()).collect::<Vec<_>>(), [true, false, true]);
        drop(hold);
        clean(&d, &pin, &[]);
        assert!(!olds[0].file.is_file());
    }

    #[test]
    fn the_zip_an_earlier_launcher_carried_goes_and_nothing_else_does() {
        let ((t, _d), pin) = (lab("carried"), pin());
        let dir = t.0.join("app/runtime");
        std::fs::create_dir_all(&dir).unwrap();
        let zip = dir.join("kiln-runtime.zip");
        assert!(!remove_carried_at(&zip).unwrap(), "nothing there");
        std::fs::write(&zip, b"not a runtime").unwrap();
        assert!(!remove_carried_at(&zip).unwrap() && zip.is_file());
        std::fs::write(&zip, fixture(&pin.zip.name)).unwrap();
        std::fs::write(dir.join("notes.txt"), b"mine").unwrap();
        assert!(remove_carried_at(&zip).unwrap() && !zip.exists() && dir.join("notes.txt").is_file());
        std::fs::remove_file(dir.join("notes.txt")).unwrap();
        std::fs::write(&zip, fixture(&pin.zip.name)).unwrap();
        assert!(remove_carried_at(&zip).unwrap() && !dir.exists());
    }

    #[test]
    fn a_server_is_behind_only_with_an_older_kiln() {
        let pin = pin();
        let has = |v: &str| server_behind(state_with(v, "kiln-launcher x").receipt.as_ref().unwrap(), &pin);
        assert!(has("0.2.0-dev.98.1+20261201.1111111"));
        assert!(!has(&pin.version) && !has("0.2.0-dev.99.2+20261221.2222222"));
    }

    #[test]
    fn this_test_binary_has_no_pin_and_uses_the_bundles_it_is_given() {
        let ((t, d), p) = (lab("no-pin"), &mut kiln_manage::task::NoProgress);
        let runtime = Pinned::new("");
        assert!(runtime.pin().is_none() && runtime.version().is_none() && runtime.text.is_empty() && runtime.knows(RunSide::Client, &"0".repeat(64)).is_none());
        let b = other_bundle(&t, &d, "0.2.0-dev.98.1", 1_790_000_000);
        assert_eq!(runtime.bundles(&d).unwrap(), [b.clone()]);
        assert!(!runtime.ready(&d, &b.version, p).unwrap().fetched);
        assert_eq!(runtime.ready(&d, "0.2.0-dev.99.9+x", p).err().unwrap().code, ErrorCode::NotFound);
    }
}
