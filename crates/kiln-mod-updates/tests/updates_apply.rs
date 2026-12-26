// SPDX-License-Identifier: MIT
//! Updating installed mods (kiln_mod_updates::apply) over a fake GitHub and a fake Nexus Mods.

use kiln_manage::bundle::{self, CreateOptions};
use kiln_manage::game::{self, GameInstall, GameKind, PathMode, Platform};
use kiln_manage::install::{self, InstallOptions};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::{ModKind, UpdatesSpec, NEXUS_GAME_ID};
use kiln_manage::net::{Response, Transport, WireRequest};
use kiln_manage::nexus::{api, catalog::Catalog};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::task::{NoProgress, Progress};
use kiln_mod_updates::apply::{self, Ctx, Outcome, Plan, Ready, Step, Wanted, Why};
use kiln_mod_updates::auto::{self, Pass, Rule};
use kiln_mod_updates::before;
use kiln_mod_updates::choice::{self, Choice};
use kiln_manage::updates::coordinator::{self, CheckOptions};
use kiln_manage::updates::github::{self, GithubProvider};
use kiln_mod_updates::history;
use kiln_manage::updates::status::{CandidateIdentity, Compatibility, ModUpdateStatus, Provider, SourceInfo, SourceOrigin, UnknownReason, UpdateState};
use kiln_manage::{fetch, modpack::pack, profile, ErrorCode};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

// ------------------------------------------------------------------------------------------------ a fake GitHub

#[derive(Default)]
struct Hub {
    json: Mutex<HashMap<String, Value>>,
    files: Mutex<HashMap<String, Vec<u8>>>,
    /// The next download stops after this many bytes, as a dropped connection does.
    cut: Mutex<Option<usize>>,
    offline: Mutex<bool>,
    /// (url, its Range header)
    downloads: Mutex<Vec<(String, Option<String>)>>,
}

fn listing_url(id: &str) -> String {
    format!("https://api.github.com/repos/example/{id}/releases?per_page=100&page=1")
}
fn release_url(id: &str, release: u64) -> String {
    format!("https://api.github.com/repos/example/{id}/releases/{release}")
}
fn download_url(id: &str, version: &str) -> String {
    format!("https://github.com/example/{id}/releases/download/v{version}/{id}-{version}.zip")
}
fn release_id(id: &str, version: &str) -> u64 {
    u64::from_str_radix(&kiln_manage::hash::sha256_hex(format!("{id} {version}").as_bytes())[..8], 16).unwrap()
}

impl Hub {
    /// Makes `zip` the newest release of `example/<id>`.
    fn publish(&self, id: &str, version: &str, zip: &Path, digest: bool) {
        let bytes = std::fs::read(zip).unwrap();
        let rid = release_id(id, version);
        let mut asset = json!({"id": rid * 10, "name": format!("{id}-{version}.zip"), "size": bytes.len(), "updated_at": "2026-12-01T10:05:00Z"});
        if digest {
            asset["digest"] = json!(format!("sha256:{}", kiln_manage::hash::sha256_hex(&bytes)));
        }
        let release = json!({"id": rid, "tag_name": format!("v{version}"), "draft": false, "prerelease": false,
            "published_at": "2026-12-01T10:00:00Z", "assets": [asset]});
        let mut json = self.json.lock().unwrap();
        json.entry(listing_url(id)).or_insert_with(|| json!([])).as_array_mut().unwrap().insert(0, release.clone());
        json.insert(release_url(id, rid), release);
        self.files.lock().unwrap().insert(download_url(id, version), bytes);
    }

    /// Changes the newest release of `example/<id>` in every answer about it.
    fn edit(&self, id: &str, version: &str, f: impl Fn(&mut Value)) {
        let mut json = self.json.lock().unwrap();
        f(json.get_mut(&release_url(id, release_id(id, version))).unwrap());
        f(&mut json.get_mut(&listing_url(id)).unwrap()[0]);
    }

    /// Serves these bytes where the release file was.
    fn serve(&self, id: &str, version: &str, bytes: Vec<u8>) {
        self.files.lock().unwrap().insert(download_url(id, version), bytes);
    }

    fn served(&self, id: &str, version: &str) -> Vec<u8> {
        self.files.lock().unwrap()[&download_url(id, version)].clone()
    }

    fn corrupt(&self, id: &str, version: &str) -> Vec<u8> {
        let good = self.served(id, version);
        let mut bad = good.clone();
        let at = bad.len() / 2;
        bad[at] ^= 0xff;
        self.serve(id, version, bad);
        good
    }

    fn asked(&self, url: &str) {
        assert!(!*self.offline.lock().unwrap(), "asked while offline: {url}");
    }
}

impl Transport for Hub {
    fn exchange(&self, req: WireRequest) -> kiln_manage::Result<Response> {
        let url = req.url.wire();
        self.asked(&url);
        Ok(match self.json.lock().unwrap().get(&url) {
            Some(v) => Response { status: 200, headers: vec![("Content-Type".into(), "application/json".into())], body: serde_json::to_vec(v).unwrap() },
            None => Response { status: 404, headers: Vec::new(), body: Vec::new() },
        })
    }

    fn download(&self, req: WireRequest, sink: &mut dyn Write) -> kiln_manage::Result<Response> {
        let url = req.url.wire();
        self.asked(&url);
        let range = req.headers.iter().find(|(k, _)| k.eq_ignore_ascii_case("range")).map(|(_, v)| v.clone());
        self.downloads.lock().unwrap().push((url.clone(), range.clone()));
        let Some(bytes) = self.files.lock().unwrap().get(&url).cloned() else {
            return Ok(Response { status: 404, headers: Vec::new(), body: Vec::new() });
        };
        let start: usize = range.and_then(|r| r.strip_prefix("bytes=").and_then(|r| r.strip_suffix('-')).and_then(|n| n.parse().ok())).unwrap_or(0);
        if let Some(n) = self.cut.lock().unwrap().take() {
            sink.write_all(&bytes[start..start + n]).unwrap();
            return Err(kiln_manage::Error::new(ErrorCode::Network, "the connection dropped"));
        }
        sink.write_all(&bytes[start..]).unwrap();
        Ok(if start == 0 {
            Response { status: 200, headers: Vec::new(), body: Vec::new() }
        } else {
            let content = format!("bytes {start}-{}/{}", bytes.len() - 1, bytes.len());
            Response { status: 206, headers: vec![("Content-Range".into(), content)], body: Vec::new() }
        })
    }
}

// ------------------------------------------------------------------------------------------------ a game with Kiln in it

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

/// A runtime bundle whose mod API is 0.2.20.
fn runtime(root: &Path) -> PathBuf {
    let s = root.join("stage");
    put(&s, "kiln-runtime.json", br#"{
  "format": 1, "kiln": "0.2.0-dev", "abi": 2, "api": "0.2.20", "dotnet": "10.0.14",
  "components": {
    "core": { "sides": ["server", "client"], "default": true, "description": "proxy, core, host" },
    "sigdb-client": { "sides": ["client"], "default": true, "requires": ["core"] }
  },
  "builds": { "client": [ { "sha256": "ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618", "steamBuild": "26404966" } ] },
  "config": ["kiln/kiln.json"]
}"#);
    put(&s, "core/dinput8.dll", &build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], b"KilnProxy/2 0.2.0-dev+a\0"));
    put(&s, "core/kiln/kiln-core.dll", b"core");
    put(&s, "core/kiln/kiln.json", b"{\n  \"policy\": \"verified-only\"\n}\n");
    put(&s, "core/kiln/host/Kiln.Host.dll", b"host");
    put(&s, "sigdb-client/kiln/sigdb/client.json", b"{\"symbols\":{}}");
    bundle::create(&s, &root.join("out"), &CreateOptions { source_date_epoch: 1_793_793_600, git: "aaaaaaa".into() }).unwrap()
}

struct World {
    root: Tmp,
    dirs: DataDirs,
    game: GameInstall,
    pid: String,
}

fn world(tag: &str) -> World {
    kiln_mod_updates::register();
    let root = Path::new(env!("CARGO_TARGET_TMPDIR")).join(format!("updates-apply-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let dirs = DataDirs::at(root.join("data"));
    let folder = root.join("game");
    put(&folder, "enshrouded.exe", b"MZ");
    let mut game = GameInstall {
        id: "g-apply".into(), kind: GameKind::Client, path: folder, exe: "enshrouded.exe".into(), app_id: kiln_manage::CLIENT_APP_ID,
        library: None, platform: Platform::Proton, prefix: None, build_id: Some("26404966".into()), exe_sha256: None,
        steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
    };
    let zip = runtime(&root);
    bundle::import(&dirs, &zip).unwrap();
    install::install(&dirs, &game, &zip, &InstallOptions::default(), &mut NoProgress).unwrap();
    game.id = install::read_receipt(&game.path).unwrap().unwrap().install_id;
    game::write_record(&dirs, &game, None).unwrap();
    let pid = profile::create(&dirs, "Main", None).unwrap().id;
    profile::activate(&dirs, &pid, &game).unwrap();
    World { root: Tmp(root), dirs, game, pid }
}

/// `<id>-<version>.zip` of one Kiln mod whose releases are at `example/<id>`.
struct Zip<'a> {
    /// Its manifest names `example/<repo>` (None: `example/<id>`).
    repo: Option<&'a str>,
    id: &'a str,
    version: &'a str,
    api: &'a str,
    author: &'a str,
    deps: &'a [(&'a str, &'a str)],
}

fn zip_of(id: &'static str, version: &'static str) -> Zip<'static> {
    Zip { repo: None, id, version, api: "0.2", author: "Ember", deps: &[] }
}

impl World {
    fn zip(&self, m: Zip) -> PathBuf {
        let Zip { repo, id, version, api, author, deps } = m;
        let repo = repo.unwrap_or(id);
        let path = self.root.0.join(format!("zips/{id}-{version}.zip"));
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        let deps: serde_json::Map<String, Value> = deps.iter().map(|(d, r)| (d.to_string(), json!(r))).collect();
        let manifest = json!({"id": id, "name": id.to_uppercase(), "version": version, "apiVersion": api, "side": "both",
            "entryAssembly": "M.dll", "authors": [author], "dependencies": deps,
            "updates": {"provider": "github", "repository": format!("example/{repo}"), "asset": format!("{id}-{{version}}.zip")}});
        let mut w = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
        let o = zip::write::SimpleFileOptions::default();
        for (name, data) in [("kiln.mod.json", serde_json::to_vec(&manifest).unwrap()), ("M.dll", format!("{id} {version} {}", "x".repeat(4096)).into_bytes())] {
            w.start_file(format!("{id}/{name}"), o).unwrap();
            w.write_all(&data).unwrap();
        }
        w.finish().unwrap();
        path
    }

    /// Into the Library only.
    fn import(&self, m: Zip) -> LibraryRef {
        let zip = self.zip(m);
        library::import(&self.dirs, &[zip], &mut NoProgress).unwrap().imported.remove(0)
    }

    /// Into the Library and the profile.
    fn add(&self, m: Zip) -> LibraryRef {
        let r = self.import(m);
        let mut p = profile::get(&self.dirs, &self.pid).unwrap();
        p.mods.list_mut(r.kind).push(profile::ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled: true });
        profile::save(&self.dirs, &p).unwrap();
        r
    }

    fn release(&self, hub: &Hub, m: Zip) {
        let (id, version) = (m.id, m.version);
        let zip = self.zip(m);
        hub.publish(id, version, &zip, true);
    }

    /// `id version`, switched-on mods of the profile.
    fn mods(&self) -> Vec<String> {
        let mut v: Vec<String> = profile::get(&self.dirs, &self.pid).unwrap().mods.kiln.iter()
            .map(|m| format!("{} {}{}", m.id, m.version, if m.enabled { "" } else { " off" })).collect();
        v.sort();
        v
    }

    fn check(&self, hub: &Hub) -> Vec<ModUpdateStatus> {
        let provider = GithubProvider::new(&self.dirs, hub, &github::user_agent());
        let opts = CheckOptions { offline: false, refresh: true, automatic: false, now: kiln_manage::util::now_unix(), api_version: "0.2.20".into() };
        coordinator::check(&self.dirs, &[&provider], &opts, &mut NoProgress).unwrap().mods
    }

    fn wanted(&self, hub: &Hub, ids: &[&str]) -> Vec<Wanted> {
        let statuses = self.check(hub);
        ids.iter().map(|id| {
            let status = statuses.iter().find(|s| s.library_ref.id == *id).unwrap_or_else(|| panic!("no status for {id}")).clone();
            Wanted { status, confirmed: false }
        }).collect()
    }

    fn plan(&self, hub: &Hub, wanted: &[Wanted]) -> Plan {
        let ctx = ctx(self, hub, &CLOSED);
        apply::plan(&ctx, &self.pid, wanted, &mut NoProgress).unwrap()
    }

    fn update(&self, hub: &Hub, plan: &Plan) -> Vec<Outcome> {
        let ctx = ctx(self, hub, &CLOSED);
        apply::update(&ctx, plan, None, &mut NoProgress).unwrap()
    }

    fn ready(&self, hub: &Hub, plan: &Plan) -> Ready {
        let ctx = ctx(self, hub, &CLOSED);
        let mut fetched = apply::fetch(&ctx, plan, None, &mut NoProgress).unwrap();
        assert!(fetched.failed.is_empty(), "{:?}", fetched.failed);
        fetched.ready.remove(0)
    }
}

impl World {
    /// The player picks a version by hand.
    fn pick(&self, r: &LibraryRef) {
        let mut p = profile::get(&self.dirs, &self.pid).unwrap();
        let m = p.mods.list_mut(r.kind).iter_mut().find(|m| m.id == r.id).unwrap();
        (m.version, m.hash) = (r.version.clone(), r.hash.clone());
        profile::save(&self.dirs, &p).unwrap();
    }

    /// "lamp" 1.0.0 in the profile and 1.1.0 ready in the Library.
    fn lamp_ready(&self, hub: &Hub) -> Ready {
        self.add(zip_of("lamp", "1.0.0"));
        self.release(hub, zip_of("lamp", "1.1.0"));
        self.ready(hub, &self.plan(hub, &self.wanted(hub, &["lamp"])))
    }

    fn updates(&self, file: &str) -> PathBuf {
        self.dirs.root.join("updates").join(file)
    }

    /// Cuts the switch of `ready` off at `step`.
    fn cut(&self, hub: &Hub, ready: &Ready, step: Step) {
        let ctx = ctx(self, hub, &CLOSED);
        apply::stop_for_tests(Some(step));
        let cut = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| apply::switch(&ctx, ready)));
        apply::stop_for_tests(None);
        assert!(cut.is_err(), "{step:?} was not reached");
    }
}

const CLOSED: fn(&GameInstall) -> kiln_manage::Result<bool> = |_| Ok(false);
const RUNNING: fn(&GameInstall) -> kiln_manage::Result<bool> = |_| Ok(true);

fn ctx<'a>(w: &'a World, hub: &'a Hub, running: &'a dyn Fn(&GameInstall) -> kiln_manage::Result<bool>) -> Ctx<'a> {
    Ctx { dirs: &w.dirs, game: Some(&w.game), github: hub, nexus: None, crucible: None, running }
}

/// (the ids updated, the errors of the groups that failed)
fn told(outcomes: &[Outcome]) -> (Vec<String>, Vec<kiln_manage::Error>) {
    let mut updated = Vec::new();
    let mut failed = Vec::new();
    for o in outcomes {
        match o {
            Outcome::Updated(s) => updated.extend(s.mods.iter().map(|m| m.id.clone())),
            Outcome::Failed(f) => failed.push(f.error.clone()),
            Outcome::Waiting(r) => panic!("waits: {r:?}"),
        }
    }
    updated.sort();
    (updated, failed)
}

// ------------------------------------------------------------------------------------------------ the tests

#[test]
fn an_update_goes_in_keeps_the_old_version_and_is_written_down() {
    let w = world("basic");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let wanted = w.wanted(&hub, &["lamp"]);
    let plan = w.plan(&hub, &wanted);
    assert!(plan.blocked.is_empty(), "{:?}", plan.blocked);
    let m = &plan.groups[0].mods[0];
    // no kiln-release.json: nothing says which mod API it needs
    assert_eq!((m.version.as_str(), m.fit, m.published.as_deref()), ("1.1.0", Compatibility::Unknown, Some("2026-12-01T10:05:00Z")));
    assert_eq!(plan.download_bytes, m.size.unwrap());
    assert_eq!(w.mods(), ["lamp 1.0.0"], "a plan changes nothing");

    let out = w.update(&hub, &plan);
    let Outcome::Updated(s) = &out[0] else { panic!("{out:?}") };
    assert_eq!(w.mods(), ["lamp 1.1.0"]);
    assert_eq!((s.activated.len(), s.not_activated.len()), (1, 0), "{s:?}");
    let entry = &history::list(&w.dirs).unwrap()[0];
    assert_eq!((entry.id, entry.changes[0].from.version.as_str(), entry.changes[0].to.version.as_str()), (s.history, "1.0.0", "1.1.0"));
    let versions: Vec<String> = library::list(&w.dirs, Some(ModKind::Kiln)).unwrap()[0].versions.iter().map(|v| v.version.clone()).collect();
    assert_eq!(versions.len(), 2, "the old version stays in the Library: {versions:?}");
    assert!(std::fs::read_dir(w.dirs.root.join("updates/download")).unwrap().next().is_none(), "the download is gone once imported");
    assert!(apply::queued(&w.dirs).unwrap().is_empty());

    // what is installed now is not offered again
    let again = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    assert_eq!(again.blocked[0].why, Why::NotNewer, "{again:?}");
}

#[test]
fn data_too_big_to_copy_is_said_before_the_update() {
    let w = world("big");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let wanted = w.wanted(&hub, &["lamp"]);
    assert!(!w.plan(&hub, &wanted).groups[0].mods[0].data_too_big);
    // where the profile keeps it, or where a shared one is in the game; the files are sparse
    for folder in [w.dirs.profile(&w.pid).join("data/lamp"), w.game.path.join("kiln/data/lamp")] {
        put(&folder, "big.bin", b"");
        let file = std::fs::File::options().write(true).open(folder.join("big.bin")).unwrap();
        file.set_len(kiln_mod_updates::before::DATA_COPY_LIMIT + 1).unwrap();
    }
    assert!(w.plan(&hub, &wanted).groups[0].mods[0].data_too_big);
}

#[test]
fn a_broken_download_continues_where_it_stopped() {
    let w = world("resume");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    let half = hub.served("lamp", "1.1.0").len() / 2;
    *hub.cut.lock().unwrap() = Some(half);
    let (updated, failed) = told(&w.update(&hub, &plan));
    assert!(updated.is_empty());
    assert_eq!(failed[0].code, ErrorCode::Network, "{failed:?}");
    assert_eq!(w.mods(), ["lamp 1.0.0"]);

    let (updated, failed) = told(&w.update(&hub, &plan));
    assert_eq!((updated, failed.len()), (vec!["lamp".to_string()], 0));
    let ranges: Vec<Option<String>> = hub.downloads.lock().unwrap().iter().map(|d| d.1.clone()).collect();
    assert_eq!(ranges, [None, Some(format!("bytes={half}-"))]);
}

#[test]
fn a_file_of_another_size_or_hash_installs_nothing() {
    let w = world("wrong");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    let good = hub.corrupt("lamp", "1.1.0");
    let short = good[..good.len() - 7].to_vec();
    for bad in [hub.served("lamp", "1.1.0"), short] {
        hub.serve("lamp", "1.1.0", bad);
        let (updated, failed) = told(&w.update(&hub, &plan));
        assert!(updated.is_empty());
        assert_eq!(failed[0].code, ErrorCode::HashMismatch, "{failed:?}");
        assert_eq!(w.mods(), ["lamp 1.0.0"]);
        assert_eq!(library::list(&w.dirs, Some(ModKind::Kiln)).unwrap()[0].versions.len(), 1, "nothing reached the Library");
    }
}

#[test]
fn a_release_without_a_checksum_gets_only_its_page() {
    let w = world("nosum");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    let zip = w.zip(zip_of("lamp", "1.1.0"));
    hub.publish("lamp", "1.1.0", &zip, false);
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    assert!(plan.groups.is_empty(), "{plan:?}");
    assert_eq!(plan.blocked[0].why, Why::NoChecksum);
    assert!(plan.blocked[0].page_url.is_some());
}

#[test]
fn a_check_that_is_old_failed_or_out_of_date_starts_nothing() {
    let w = world("stale");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let good = w.wanted(&hub, &["lamp"]);

    let mut old = good.clone();
    old[0].status.checked_at = Some(kiln_manage::util::rfc3339(kiln_manage::util::now_unix() - 2 * 24 * 3600));
    let mut unknown = good.clone();
    unknown[0].status.state = UpdateState::Unknown;
    for wanted in [old, unknown] {
        let plan = w.plan(&hub, &wanted);
        assert!(plan.groups.is_empty());
        assert_eq!(plan.blocked[0].why, Why::NotChecked, "{plan:?}");
    }

    // the release's file was replaced after the check
    let rid = release_id("lamp", "1.1.0");
    hub.json.lock().unwrap().get_mut(&release_url("lamp", rid)).unwrap()["assets"][0]["id"] = json!(1);
    let plan = w.plan(&hub, &good);
    assert_eq!(plan.blocked[0].why, Why::NotChecked, "another check helps: {plan:?}");
    // or the whole release was taken back
    hub.json.lock().unwrap().remove(&release_url("lamp", rid));
    let plan = w.plan(&hub, &good);
    assert_eq!(plan.blocked[0].why, Why::NotChecked, "{plan:?}");
    assert_eq!(w.mods(), ["lamp 1.0.0"]);
}

/// What the author wrote comes along as plain text, and neither it nor a name can change the words around it.
#[test]
fn text_from_outside_is_plain_and_has_an_end() {
    let w = world("notes");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let mut wanted = w.wanted(&hub, &["lamp"]);
    let notes = |body: Value| {
        hub.edit("lamp", "1.1.0", |r| r["body"] = body.clone());
        w.plan(&hub, &wanted).groups[0].mods[0].notes.clone()
    };
    assert_eq!(notes(json!("## New\r\n- <b>brighter</b> \u{202e}sgub\u{0}\r\n")).as_deref(), Some("## New\n- <b>brighter</b> sgub"));
    for nothing in [json!(null), json!(" \r\n\u{202e}")] {
        assert_eq!(notes(nothing), None);
    }
    let long = notes(json!("é".repeat(100_000))).unwrap();
    assert!(long.chars().count() == 20_001 && long.ends_with('…'), "{}", long.chars().count());

    wanted[0].status.name = format!("La\u{202e}mp\n{}", "x".repeat(100_000));
    let name = w.plan(&hub, &wanted).groups[0].mods[0].name.clone();
    assert!(name.starts_with("Lamp xxx") && name.chars().count() == 101, "{name}");
    let ctx = ctx(&w, &hub, &CLOSED);
    assert_eq!(apply::offers(&ctx, &w.pid, &[wanted[0].status.clone()]).unwrap().offered[0].name, name);
    wanted[0].status.name = "\u{202e} \u{200f}".into();
    assert_eq!(w.plan(&hub, &wanted).groups[0].mods[0].name, "lamp");
}

/// An error that says nothing about a group (the data folder, the process list) must not hide what already went in.
#[test]
fn what_went_in_is_told_when_a_later_group_cannot_be_tried() {
    let w = world("later-error");
    let hub = Hub::default();
    for id in ["anvil", "bell"] {
        w.add(zip_of(id, "1.0.0"));
        w.release(&hub, zip_of(id, "1.1.0"));
    }
    let plan = w.plan(&hub, &w.wanted(&hub, &["anvil", "bell"]));
    let broken = |_: &GameInstall| match w.mods()[0].as_str() {
        "anvil 1.1.0" => Err(kiln_manage::Error::new(ErrorCode::Io, "the disk is gone")),
        _ => Ok(false),
    };
    let out = apply::update(&ctx(&w, &hub, &broken), &plan, None, &mut NoProgress).unwrap();
    let (updated, failed) = told(&out);
    assert_eq!((updated, failed[0].code), (vec!["anvil".to_string()], ErrorCode::Io));
    let Outcome::Failed(f) = &out[1] else { panic!("{out:?}") };
    assert_eq!((f.group.as_str(), f.names.as_slice(), f.mods.as_slice()), ("kiln/bell", &["BELL".to_string()][..], &["kiln/bell".to_string()][..]));
    assert_eq!(w.mods(), ["anvil 1.1.0", "bell 1.0.0"]);

    // and the same for what waited for the game
    let w = world("later-error-queued");
    let hub = Hub::default();
    for id in ["anvil", "bell"] {
        w.add(zip_of(id, "1.0.0"));
        w.release(&hub, zip_of(id, "1.1.0"));
    }
    let plan = w.plan(&hub, &w.wanted(&hub, &["anvil", "bell"]));
    assert_eq!(apply::update(&ctx(&w, &hub, &RUNNING), &plan, None, &mut NoProgress).unwrap().len(), 2);
    let broken = |_: &GameInstall| match w.mods()[0].as_str() {
        "anvil 1.1.0" => Err(kiln_manage::Error::new(ErrorCode::Io, "the disk is gone")),
        _ => Ok(false),
    };
    let (updated, failed) = told(&apply::apply_queued(&ctx(&w, &hub, &broken), None).unwrap());
    assert_eq!((updated, failed.len()), (vec!["anvil".to_string()], 1));
    assert_eq!(apply::queued(&w.dirs).unwrap().len(), 1, "it waits for the next try");
    let (updated, _) = told(&apply::apply_queued(&ctx(&w, &hub, &CLOSED), None).unwrap());
    assert_eq!((updated, w.mods()), (vec!["bell".to_string()], vec!["anvil 1.1.0".to_string(), "bell 1.1.0".to_string()]));
}

/// Cancel while the groups go in: the ones before it are in and told, the others are as they were.
#[test]
fn cancel_between_two_groups_leaves_whole_mods_and_says_which() {
    struct Cancel<'a>(&'a World);
    impl Progress for Cancel<'_> {
        fn report(&mut self, _: Option<f32>, _: &str) {}
        fn canceled(&self) -> bool {
            self.0.mods()[0] == "anvil 1.1.0"
        }
    }
    let w = world("cancel");
    let hub = Hub::default();
    for id in ["anvil", "bell"] {
        w.add(zip_of(id, "1.0.0"));
        w.release(&hub, zip_of(id, "1.1.0"));
    }
    let plan = w.plan(&hub, &w.wanted(&hub, &["anvil", "bell"]));
    let (updated, failed) = told(&apply::update(&ctx(&w, &hub, &CLOSED), &plan, None, &mut Cancel(&w)).unwrap());
    assert_eq!((updated, failed[0].code), (vec!["anvil".to_string()], ErrorCode::Canceled));
    assert_eq!(w.mods(), ["anvil 1.1.0", "bell 1.0.0"]);
}

#[test]
fn a_changed_source_waits_for_the_players_yes() {
    let w = world("source");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    w.wanted(&hub, &["lamp"]);
    // the newest version in the Library now names another repository
    w.import(Zip { repo: Some("elsewhere"), ..zip_of("lamp", "1.0.1") });
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    assert!(plan.groups.is_empty(), "{plan:?}");
    assert!(plan.blocked[0].why == Why::NotChecked && plan.blocked[0].message.contains("another place"), "{plan:?}");
}

#[test]
fn one_bad_group_among_three_leaves_the_others() {
    let w = world("three");
    let hub = Hub::default();
    for id in ["anvil", "bell", "cart"] {
        w.add(zip_of(id, "1.0.0"));
        w.release(&hub, zip_of(id, "1.1.0"));
    }
    let plan = w.plan(&hub, &w.wanted(&hub, &["anvil", "bell", "cart"]));
    assert_eq!(plan.groups.len(), 3);
    hub.corrupt("bell", "1.1.0");
    let (updated, failed) = told(&w.update(&hub, &plan));
    assert_eq!((updated, failed.len()), (vec!["anvil".to_string(), "cart".to_string()], 1));
    assert_eq!(w.mods(), ["anvil 1.1.0", "bell 1.0.0", "cart 1.1.0"]);
}

#[test]
fn a_mod_and_the_library_it_needs_go_together_or_not_at_all() {
    let w = world("together");
    let hub = Hub::default();
    w.add(zip_of("lib", "1.0.0"));
    w.add(Zip { deps: &[("lib", ">=1.0.0")], ..zip_of("tool", "1.0.0") });
    w.release(&hub, zip_of("lib", "1.1.0"));
    w.release(&hub, Zip { deps: &[("lib", ">=1.1.0")], ..zip_of("tool", "1.1.0") });
    let plan = w.plan(&hub, &w.wanted(&hub, &["tool", "lib"]));
    assert_eq!((plan.groups.len(), plan.groups[0].mods.len()), (1, 2), "{plan:?}");

    let good = hub.corrupt("lib", "1.1.0");
    let (updated, failed) = told(&w.update(&hub, &plan));
    assert_eq!((updated.len(), failed.len()), (0, 1));
    assert_eq!(w.mods(), ["lib 1.0.0", "tool 1.0.0"]);

    hub.serve("lib", "1.1.0", good);
    let (updated, _) = told(&w.update(&hub, &plan));
    assert_eq!(updated, ["lib", "tool"]);
    assert_eq!(w.mods(), ["lib 1.1.0", "tool 1.1.0"]);
}

#[test]
fn a_library_update_that_would_stop_another_mod_waits_and_names_it() {
    let w = world("breaks");
    let hub = Hub::default();
    w.add(zip_of("lib", "1.0.0"));
    w.add(Zip { deps: &[("lib", "<1.1.0")], ..zip_of("app", "1.0.0") });
    w.release(&hub, zip_of("lib", "1.1.0"));
    let plan = w.plan(&hub, &w.wanted(&hub, &["lib"]));
    let (updated, failed) = told(&w.update(&hub, &plan));
    assert!(updated.is_empty());
    assert!(failed[0].code == ErrorCode::Refused && failed[0].message.contains("APP"), "{failed:?}");
    assert_eq!(failed[0].detail, Some(json!({"stops": "APP"})));
    assert_eq!(w.mods(), ["app 1.0.0", "lib 1.0.0"]);
}

#[test]
fn a_new_dependency_comes_along_from_the_library() {
    let w = world("along");
    let hub = Hub::default();
    w.add(zip_of("tool", "1.0.0"));
    w.import(zip_of("extra", "1.0.0"));
    w.release(&hub, Zip { deps: &[("extra", ">=1.0.0")], ..zip_of("tool", "1.1.0") });
    let plan = w.plan(&hub, &w.wanted(&hub, &["tool"]));
    let ready = w.ready(&hub, &plan);
    let extra = ready.mods.iter().find(|m| m.id == "extra").expect("comes along");
    assert_eq!(extra.from, None);
    let (updated, _) = told(&w.update(&hub, &plan));
    assert_eq!(updated, ["extra", "tool"]);
    assert_eq!(w.mods(), ["extra 1.0.0", "tool 1.1.0"]);
    let entry = history::list(&w.dirs).unwrap().remove(0);
    assert_eq!(entry.added[0].id, "extra");
    // the window can say what leaves again, and it does
    assert_eq!(before::preview(&w.dirs, entry.id).unwrap().leaves, ["EXTRA"]);
    before::undo(&w.dirs, Some(&w.game), &CLOSED, entry.id, &[]).unwrap();
    assert_eq!(w.mods(), ["tool 1.0.0"]);
}

#[test]
fn a_version_that_needs_a_newer_kiln_stays_out() {
    let w = world("newer-kiln");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, Zip { api: "0.2.50", ..zip_of("lamp", "1.1.0") });
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    let ctx = ctx(&w, &hub, &CLOSED);
    let fetched = apply::fetch(&ctx, &plan, None, &mut NoProgress).unwrap();
    assert!(fetched.ready.is_empty());
    let f = &fetched.failed[0];
    assert_eq!((f.error.code, f.api.as_deref()), (ErrorCode::Unsupported, Some("0.2.50")), "{f:?}");
    assert_eq!(w.mods(), ["lamp 1.0.0"]);
}

/// A mod API that ends before this Kiln's: it stays out too, and nobody is told to update Kiln: after the download, and at
/// once for a version the Library has.
#[test]
fn a_version_for_an_older_kiln_stays_out_and_asks_for_no_newer_one() {
    let w = world("older-kiln");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, Zip { api: "0.1.x", ..zip_of("lamp", "1.1.0") });
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    let ctx = ctx(&w, &hub, &CLOSED);
    let fetched = apply::fetch(&ctx, &plan, None, &mut NoProgress).unwrap();
    assert!(fetched.ready.is_empty());
    let f = &fetched.failed[0];
    let words = "LAMP 1.1.0 is made for an older Kiln (mod API 0.1.x) and doesn't load on this one. It stays as it is.";
    assert_eq!((f.error.code, f.api.as_deref(), &f.error.detail, f.error.message.as_str()), (ErrorCode::Refused, None, &None, words));
    assert_eq!(w.mods(), ["lamp 1.0.0"]);

    let row = apply::offers(&ctx, &w.pid, &w.check(&hub)).unwrap().blocked.remove(0);
    assert_eq!((row.why, row.api.as_deref(), row.message.as_str()), (Why::Unavailable, None, words));
}

/// The same for the Kiln its `dependencies` ask for, in the words the cook has for it: after the download, and at once for
/// a version the Library has.
#[test]
fn a_version_whose_kiln_range_is_above_the_games_kiln_stays_out() {
    let w = world("newer-kiln-range");
    let hub = Hub::default();
    for id in ["lamp", "bell", "cart", "drum"] {
        w.add(zip_of(id, "1.0.0"));
    }
    w.release(&hub, Zip { deps: &[("kiln", ">=1.0.0-beta.1")], ..zip_of("lamp", "1.1.0") });
    w.release(&hub, Zip { api: "0.2.50", deps: &[("kiln", ">=1.0.0-beta.1")], ..zip_of("bell", "1.1.0") });
    w.release(&hub, Zip { deps: &[("kiln", ">=0.2")], ..zip_of("cart", "1.1.0") });
    w.release(&hub, Zip { deps: &[("kiln", "<0.1")], ..zip_of("drum", "1.1.0") });
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp", "bell", "cart", "drum"]));
    assert_eq!(plan.groups.len(), 4, "no source says it before the download: {plan:?}");
    let out = w.update(&hub, &plan);
    let failed = |id: &str| out.iter().find_map(|o| match o {
        Outcome::Failed(f) if f.mods == [format!("kiln/{id}")] => Some((f.error.code, f.api.as_deref(), f.error.detail.clone(), f.error.message.clone())),
        _ => None,
    }).unwrap_or_else(|| panic!("{id}: {out:?}"));
    let range = || Some(json!({"needsKiln": ">=1.0.0-beta.1"}));
    assert_eq!(failed("lamp"), (ErrorCode::Unsupported, None, range(), "LAMP 1.1.0 needs a newer Kiln (Kiln >=1.0.0-beta.1). Update Kiln first.".into()));
    assert_eq!(failed("bell"), (ErrorCode::Unsupported, Some("0.2.50"), range(), "BELL 1.1.0 needs a newer Kiln (mod API 0.2.50). Update Kiln first.".into()));
    // one for an older Kiln: a newer Kiln is no help
    let older = "DRUM 1.1.0 is made for an older Kiln (Kiln <0.1) and doesn't load on this one. It stays as it is.";
    assert_eq!(failed("drum"), (ErrorCode::Refused, None, None, older.into()));
    assert_eq!(w.mods(), ["bell 1.0.0", "cart 1.1.0", "drum 1.0.0", "lamp 1.0.0"]);

    let statuses = w.check(&hub);
    let ctx = ctx(&w, &hub, &CLOSED);
    let row = |blocked: Vec<apply::Blocked>, id: &str| blocked.into_iter().find(|b| b.id == id).map(|b| (b.why, b.api, b.needs_kiln, b.message));
    let lamp = Some((Why::NeedsNewerKiln, None, Some(">=1.0.0-beta.1".to_string()), "LAMP 1.1.0 needs a newer Kiln (Kiln >=1.0.0-beta.1). Update Kiln first.".to_string()));
    assert_eq!(row(apply::offers(&ctx, &w.pid, &statuses).unwrap().blocked, "lamp"), lamp);
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp", "bell", "drum"]));
    assert!(plan.groups.is_empty(), "{plan:?}");
    assert_eq!(row(plan.blocked.clone(), "drum"), Some((Why::Unavailable, None, None, older.into())));
    assert_eq!(row(plan.blocked.clone(), "lamp"), lamp);
    let bell = row(plan.blocked, "bell").unwrap();
    assert_eq!((bell.0, bell.1.as_deref(), bell.2.as_deref()), (Why::NeedsNewerKiln, Some("0.2.50"), Some(">=1.0.0-beta.1")));
}

#[test]
fn other_authors_are_asked_about() {
    let w = world("authors");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, Zip { author: "Mallory", ..zip_of("lamp", "1.1.0") });
    let mut wanted = w.wanted(&hub, &["lamp"]);
    let (updated, failed) = told(&w.update(&hub, &w.plan(&hub, &wanted)));
    assert!(updated.is_empty());
    assert_eq!(failed[0].detail.as_ref().unwrap()["reason"], "authors", "{failed:?}");
    wanted[0].confirmed = true;
    let (updated, _) = told(&w.update(&hub, &w.plan(&hub, &wanted)));
    assert_eq!(updated, ["lamp"]);
}

/// Two mods of one group have new authors: the question names one, and a yes to it says nothing about the other.
#[test]
fn a_yes_is_for_the_mod_that_was_asked_about() {
    let w = world("authors-two");
    let hub = Hub::default();
    w.add(zip_of("lib", "1.0.0"));
    w.add(Zip { deps: &[("lib", ">=1.0.0")], ..zip_of("tool", "1.0.0") });
    w.release(&hub, Zip { author: "Mallory\u{202e}", ..zip_of("lib", "1.1.0") });
    w.release(&hub, Zip { author: "Trent", deps: &[("lib", ">=1.0.0")], ..zip_of("tool", "1.1.0") });
    let mut wanted = w.wanted(&hub, &["lib", "tool"]);
    let mut asked = Vec::new();
    while let (_, failed) = told(&w.update(&hub, &w.plan(&hub, &wanted)))
        && let Some(e) = failed.first()
    {
        let detail = e.detail.as_ref().unwrap();
        assert_eq!((e.code, &detail["reason"]), (ErrorCode::Conflict, &json!("authors")));
        assert_eq!(w.mods(), ["lib 1.0.0", "tool 1.0.0"]);
        let key = detail["mod"].as_str().unwrap().to_string();
        assert_eq!(detail["name"], key.trim_start_matches("kiln/").to_uppercase());
        assert!(detail["candidate"] == json!(["mallory"]) || detail["candidate"] == json!(["trent"]), "{detail}");
        assert!(!asked.contains(&key), "asked twice about {key}");
        wanted.iter_mut().find(|x| format!("kiln/{}", x.status.library_ref.id) == key).unwrap().confirmed = true;
        asked.push(key);
    }
    asked.sort();
    assert_eq!((asked, w.mods()), (vec!["kiln/lib".to_string(), "kiln/tool".to_string()], vec!["lib 1.1.0".to_string(), "tool 1.1.0".to_string()]));
}

/// Two groups of the plan turn out to need each other in their new versions, and fail as one: both are named, so
/// "Try again" takes both.
#[test]
fn groups_that_fail_as_one_are_all_named() {
    let w = world("merged-fail");
    let hub = Hub::default();
    w.add(zip_of("lib", "1.0.0"));
    w.add(zip_of("tool", "1.0.0"));
    w.release(&hub, Zip { api: "0.2.50", ..zip_of("lib", "1.1.0") });
    w.release(&hub, Zip { deps: &[("lib", ">=1.1.0")], ..zip_of("tool", "1.1.0") });
    let plan = w.plan(&hub, &w.wanted(&hub, &["tool", "lib"]));
    assert_eq!(plan.groups.len(), 2);
    let out = w.update(&hub, &plan);
    let [Outcome::Failed(f)] = out.as_slice() else { panic!("{out:?}") };
    assert_eq!((f.names.as_slice(), f.mods.as_slice()), (&["TOOL".to_string(), "LIB".to_string()][..], &["kiln/tool".to_string(), "kiln/lib".to_string()][..]));
    assert_eq!(w.mods(), ["lib 1.0.0", "tool 1.0.0"]);
}

#[test]
fn with_the_game_running_it_waits_and_goes_in_later_without_the_network() {
    let w = world("running");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let wanted = w.wanted(&hub, &["lamp"]);
    let running = ctx(&w, &hub, &RUNNING);
    let plan = apply::plan(&running, &w.pid, &wanted, &mut NoProgress).unwrap();
    assert!(plan.running.is_some());
    let out = apply::update(&running, &plan, None, &mut NoProgress).unwrap();
    let Outcome::Waiting(ready) = &out[0] else { panic!("{out:?}") };
    assert_eq!(w.mods(), ["lamp 1.0.0"], "a running game is not touched");
    assert_eq!(apply::queued(&w.dirs).unwrap(), std::slice::from_ref(ready));
    assert!(apply::apply_queued(&running, None).unwrap().is_empty(), "still running");

    assert!(apply::cancel(&w.dirs, &w.pid, &ready.group).unwrap());
    assert!(!apply::cancel(&w.dirs, &w.pid, &ready.group).unwrap());
    assert!(apply::queued(&w.dirs).unwrap().is_empty());
    assert!(matches!(apply::switch(&running, ready).unwrap(), Outcome::Waiting(_)));

    *hub.offline.lock().unwrap() = true;
    let closed = ctx(&w, &hub, &CLOSED);
    let out = apply::apply_queued(&closed, Some(&w.pid)).unwrap();
    assert_eq!(told(&out).0, ["lamp"]);
    assert_eq!(w.mods(), ["lamp 1.1.0"]);
    assert!(apply::queued(&w.dirs).unwrap().is_empty());
}

#[test]
fn a_crash_at_any_step_leaves_everything_as_before_or_finishes_the_job() {
    for step in Step::ALL {
        let w = world(&format!("crash-{step:?}"));
        let hub = Hub::default();
        w.add(zip_of("lamp", "1.0.0"));
        w.release(&hub, zip_of("lamp", "1.1.0"));
        let ready = w.ready(&hub, &w.plan(&hub, &w.wanted(&hub, &["lamp"])));
        let ctx = ctx(&w, &hub, &CLOSED);
        apply::stop_for_tests(Some(step));
        let cut = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| apply::switch(&ctx, &ready)));
        apply::stop_for_tests(None);
        assert!(cut.is_err(), "{step:?} was not reached");

        apply::recover(&ctx).unwrap();
        let saved = !matches!(step, Step::Taken | Step::Journaled | Step::KeptPrepared);
        assert_eq!(w.mods(), [if saved { "lamp 1.1.0" } else { "lamp 1.0.0" }], "after {step:?}");
        assert_eq!(history::list(&w.dirs).unwrap().len(), usize::from(saved), "after {step:?}");
        assert!(!w.dirs.root.join("updates/switching.json").exists(), "after {step:?}");

        // and the same group goes in (or is in) afterwards
        assert_eq!(told(&[apply::switch(&ctx, &ready).unwrap()]).0, ["lamp"], "after {step:?}");
        assert_eq!(w.mods(), ["lamp 1.1.0"], "after {step:?}");
        assert_eq!(history::list(&w.dirs).unwrap().len(), 1, "after {step:?}");
    }
}

#[test]
fn without_disk_room_nothing_is_downloaded() {
    let w = world("room");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    let (updated, failed) = told(&fetch::with_free_space_for_tests(Some(1000), || w.update(&hub, &plan)));
    assert!(updated.is_empty());
    // (`io`: the window's own sentence about the disk, in the player's language)
    assert!(failed[0].code == ErrorCode::Io && failed[0].message.contains("disk space"), "{failed:?}");
    assert!(hub.downloads.lock().unwrap().is_empty());
    assert_eq!(w.mods(), ["lamp 1.0.0"]);
}

#[test]
fn a_version_the_player_went_back_from_is_not_offered_again() {
    let w = world("undone");
    let hub = Hub::default();
    let old = w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    w.update(&hub, &w.plan(&hub, &w.wanted(&hub, &["lamp"])));
    let entry = history::list(&w.dirs).unwrap().remove(0);
    assert!(history::mark_undone(&w.dirs, entry.id).unwrap());
    let mut p = profile::get(&w.dirs, &w.pid).unwrap();
    (p.mods.kiln[0].version, p.mods.kiln[0].hash) = (old.version.clone(), old.hash.clone());
    profile::save(&w.dirs, &p).unwrap();

    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    assert_eq!(plan.blocked[0].why, Why::Undone, "{plan:?}");
}

#[test]
fn another_profile_takes_the_new_version_from_the_library() {
    let w = world("second");
    let hub = Hub::default();
    let old = w.add(zip_of("lamp", "1.0.0"));
    let other = profile::create(&w.dirs, "Other", None).unwrap().id;
    let mut p = profile::get(&w.dirs, &other).unwrap();
    p.mods.kiln.push(profile::ProfileMod { id: old.id.clone(), version: old.version.clone(), hash: old.hash.clone(), enabled: false });
    profile::save(&w.dirs, &p).unwrap();
    w.release(&hub, zip_of("lamp", "1.1.0"));
    w.update(&hub, &w.plan(&hub, &w.wanted(&hub, &["lamp"])));

    let wanted = w.wanted(&hub, &["lamp"]);
    assert_eq!(wanted[0].status.state, UpdateState::Current, "the Library has the newest");
    let ctx = ctx(&w, &hub, &CLOSED);
    let plan = apply::plan(&ctx, &other, &wanted, &mut NoProgress).unwrap();
    let m = &plan.groups[0].mods[0];
    assert_eq!((m.version.as_str(), plan.download_bytes, m.fit), ("1.1.0", 0, Compatibility::Compatible), "{plan:?}");
    let before = hub.downloads.lock().unwrap().len();
    assert_eq!(told(&apply::update(&ctx, &plan, None, &mut NoProgress).unwrap()).0, ["lamp"]);
    assert_eq!(hub.downloads.lock().unwrap().len(), before, "nothing was downloaded");
    let saved = profile::get(&w.dirs, &other).unwrap();
    // switched off stays switched off
    assert_eq!((saved.mods.kiln[0].version.as_str(), saved.mods.kiln[0].enabled), ("1.1.0", false));
}

#[test]
fn a_pack_mod_is_left_to_its_pack_until_the_player_takes_it_over() {
    let w = world("pack");
    let hub = Hub::default();
    let lamp = w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let instance = w.dirs.profile(&w.pid).join("pack");
    put(&instance, "instance.json", json!({"format": 1, "pack": "cosy", "name": "Cosy Pack", "version": "1.0.0", "sha256": "a".repeat(64),
        "installed": "2026-12-01T00:00:00Z"}).to_string().as_bytes());
    put(&instance, "base/kiln-modpack.json", json!({"format": 2, "kind": "pack", "id": "cosy", "name": "Cosy Pack", "version": "1.0.0",
        "mods": [{"kind": "kiln", "id": "lamp", "version": "1.0.0", "path": "mods/kiln/lamp", "hash": lamp.hash}],
        "order": {}, "dropins": [], "overrides": []}).to_string().as_bytes());

    let wanted = w.wanted(&hub, &["lamp"]);
    let plan = w.plan(&hub, &wanted);
    assert_eq!(plan.blocked[0].why, Why::Pinned, "{plan:?}");
    assert!(plan.blocked[0].message.contains("Cosy Pack"));
    // nor does another mod's update change it, though the Library has the version that one needs
    w.import(zip_of("lamp", "1.1.0"));
    w.add(zip_of("tool", "1.0.0"));
    w.release(&hub, Zip { deps: &[("lamp", ">=1.1.0")], ..zip_of("tool", "1.1.0") });
    let (updated, failed) = told(&w.update(&hub, &w.plan(&hub, &w.wanted(&hub, &["tool"]))));
    assert!(updated.is_empty() && failed[0].message.contains("Cosy Pack"), "{failed:?}");
    assert_eq!(w.mods(), ["lamp 1.0.0", "tool 1.0.0"]);

    pack::set_managed(&w.dirs, &w.pid, ModKind::Kiln, "lamp", true).unwrap();
    assert_eq!(w.plan(&hub, &wanted).groups.len(), 1);
    pack::set_managed(&w.dirs, &w.pid, ModKind::Kiln, "lamp", false).unwrap();
    assert_eq!(w.plan(&hub, &wanted).blocked[0].why, Why::Pinned);
}

#[test]
fn a_file_swapped_into_an_old_release_is_as_old_as_the_swap() {
    let w = world("swapped");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let published = || w.plan(&hub, &w.wanted(&hub, &["lamp"])).groups[0].mods[0].published.clone();
    hub.edit("lamp", "1.1.0", |r| r["assets"][0]["updated_at"] = json!("2026-12-20T08:00:00Z"));
    assert_eq!(published().as_deref(), Some("2026-12-20T08:00:00Z"));
    // a release made public long after its file was put there
    hub.edit("lamp", "1.1.0", |r| r["published_at"] = json!("2026-12-21T08:00:00Z"));
    assert_eq!(published().as_deref(), Some("2026-12-21T08:00:00Z"));
    // one of the two is not said: no date
    hub.edit("lamp", "1.1.0", |r| r["assets"][0]["updated_at"] = Value::Null);
    assert_eq!(published(), None);
}

#[test]
fn a_mod_set_to_stay_stays_whatever_asks_for_another_version() {
    let w = world("stays");
    let hub = Hub::default();
    let lib = w.add(zip_of("lib", "1.0.0"));
    w.add(Zip { deps: &[("lib", ">=1.0.0")], ..zip_of("tool", "1.0.0") });
    w.import(zip_of("lib", "1.1.0"));
    w.release(&hub, zip_of("lib", "1.1.0"));
    w.release(&hub, Zip { deps: &[("lib", ">=1.1.0")], ..zip_of("tool", "1.1.0") });
    let ready = w.ready(&hub, &w.plan(&hub, &w.wanted(&hub, &["tool", "lib"])));
    choice::set_mod(&w.dirs, ModKind::Kiln, "lib", Choice::Stay).unwrap();
    let plan = w.plan(&hub, &w.wanted(&hub, &["tool", "lib"]));
    assert_eq!((plan.blocked.len(), plan.blocked[0].id.as_str(), plan.blocked[0].why), (1, "lib", Why::Stays), "{plan:?}");

    // another mod's update needs it newer, and the Library has that version
    let (updated, failed) = told(&w.update(&hub, &plan));
    assert!(updated.is_empty());
    assert!(failed[0].code == ErrorCode::Refused && failed[0].message.contains("LIB"), "{failed:?}");
    // and a group that was ready before the player said so
    let ctx = ctx(&w, &hub, &CLOSED);
    let (_, failed) = told(&[apply::switch(&ctx, &ready).unwrap()]);
    assert!(failed[0].code == ErrorCode::Conflict && failed[0].message.contains("stays"), "{failed:?}");
    assert_eq!(w.mods(), ["lib 1.0.0", "tool 1.0.0"]);
    assert!(library::list(&w.dirs, Some(ModKind::Kiln)).unwrap().iter().any(|m| m.versions.iter().any(|v| v.hash == lib.hash)));
}

#[test]
fn a_version_left_by_picking_an_older_one_is_not_offered_until_a_newer_comes() {
    let w = world("picked");
    let hub = Hub::default();
    let old = w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    w.update(&hub, &w.plan(&hub, &w.wanted(&hub, &["lamp"])));
    w.pick(&old);
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    assert_eq!(plan.blocked[0].why, Why::Undone, "{plan:?}");
    w.release(&hub, zip_of("lamp", "1.2.0"));
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    assert!(plan.blocked.is_empty(), "{plan:?}");
    assert_eq!(plan.groups[0].mods[0].version, "1.2.0");
}

/// A deleted profile's id is free again: nothing that was the old one's happens to the new one.
#[test]
fn a_new_profile_with_a_deleted_ones_id_gets_nothing_of_it() {
    let w = world("again");
    let hub = Hub::default();
    let old = w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let make = || {
        let mut p = profile::create(&w.dirs, "Other", None).unwrap();
        p.mods.kiln.push(profile::ProfileMod { id: old.id.clone(), version: old.version.clone(), hash: old.hash.clone(), enabled: true });
        profile::save(&w.dirs, &p).unwrap().id
    };
    let version = |id: &str| profile::get(&w.dirs, id).unwrap().mods.kiln[0].version.clone();
    let ctx = ctx(&w, &hub, &CLOSED);
    let first = make();
    let plan = apply::plan(&ctx, &first, &w.wanted(&hub, &["lamp"]), &mut NoProgress).unwrap();
    let waiting = apply::fetch(&ctx, &plan, None, &mut NoProgress).unwrap().ready.remove(0);
    // one that waits, and one whose switch is cut off
    put(&w.dirs.root, "updates/queued.json", json!({"format": 1, "groups": [waiting]}).to_string().as_bytes());
    w.cut(&hub, &waiting, Step::Journaled);
    profile::delete(&w.dirs, &first).unwrap();
    assert_eq!(make(), first, "the id is used again");
    let out = apply::apply_queued(&ctx, None).unwrap();
    assert_eq!(told(&out).1[0].code, ErrorCode::NotFound, "{out:?}");
    assert!(apply::queued(&w.dirs).unwrap().is_empty());
    assert_eq!((version(&first).as_str(), history::list(&w.dirs).unwrap().len()), ("1.0.0", 0));

    // what the old one went back from is offered to the new one
    let plan = apply::plan(&ctx, &first, &w.wanted(&hub, &["lamp"]), &mut NoProgress).unwrap();
    apply::update(&ctx, &plan, None, &mut NoProgress).unwrap();
    let id = history::list(&w.dirs).unwrap()[0].id;
    history::mark_undone(&w.dirs, id).unwrap();
    profile::delete(&w.dirs, &first).unwrap();
    make();
    let plan = apply::plan(&ctx, &first, &w.wanted(&hub, &["lamp"]), &mut NoProgress).unwrap();
    assert_eq!(plan.groups.len(), 1, "{plan:?}");
}

#[test]
fn clean_up_leaves_what_a_waiting_update_needs() {
    let w = world("cleanup");
    let hub = Hub::default();
    let ready = w.lamp_ready(&hub);
    let new = ready.mods[0].to.clone();
    let running = ctx(&w, &hub, &RUNNING);
    assert!(library::unused(&w.dirs).unwrap().contains(&new), "nothing lists it yet");
    assert!(matches!(apply::switch(&running, &ready).unwrap(), Outcome::Waiting(_)));
    assert!(!library::unused(&w.dirs).unwrap().contains(&new));
    let report = library::remove_many_with(&w.dirs, std::slice::from_ref(&new), false, &mut |_, _| Ok(None)).unwrap();
    assert!(report.removed.is_empty() && report.failed[0].error.message.contains("waiting update"), "{report:?}");
    assert_eq!(told(&apply::apply_queued(&ctx(&w, &hub, &CLOSED), None).unwrap()).0, ["lamp"]);

    // and one whose switch was cut off before the profile had it
    let (w, hub) = (world("cleanup-cut"), Hub::default());
    let ready = w.lamp_ready(&hub);
    w.cut(&hub, &ready, Step::Journaled);
    assert!(!library::unused(&w.dirs).unwrap().contains(&ready.mods[0].to));
}

/// While a switch that is in cannot be written down, no other one takes its journal's place.
#[test]
fn no_second_switch_before_the_first_is_written_down() {
    let w = world("unwritten");
    let hub = Hub::default();
    let ready = w.lamp_ready(&hub);
    w.add(zip_of("bell", "1.0.0"));
    w.release(&hub, zip_of("bell", "1.1.0"));
    let bell = w.ready(&hub, &w.plan(&hub, &w.wanted(&hub, &["bell"])));
    w.cut(&hub, &ready, Step::Saved);
    let history_file = w.updates("history.json");
    std::fs::write(&history_file, r#"{"format": 9, "entries": []}"#).unwrap();
    let ctx = ctx(&w, &hub, &CLOSED);
    let e = apply::recover(&ctx).unwrap_err();
    assert!(e.message.contains("LAMP"), "{e:?}");
    assert!(apply::switch(&ctx, &bell).is_err());
    assert_eq!(w.mods(), ["bell 1.0.0", "lamp 1.1.0"]);
    std::fs::remove_file(&history_file).unwrap();
    assert_eq!(told(&[apply::switch(&ctx, &bell).unwrap()]).0, ["bell"]);
    let names: Vec<String> = history::list(&w.dirs).unwrap().into_iter().flat_map(|e| e.names).collect();
    assert_eq!(names, ["BELL", "LAMP"]);
}

#[test]
fn after_a_cut_off_switch_a_version_picked_by_hand_and_the_copy_both_stay() {
    let w = world("cut-then-picked");
    let hub = Hub::default();
    let ready = w.lamp_ready(&hub);
    w.cut(&hub, &ready, Step::Journaled);
    let copies = || std::fs::read_dir(w.updates("before")).unwrap().flatten().filter(|e| e.path().is_dir()).count();
    assert_eq!(copies(), 1);
    w.pick(&w.import(zip_of("lamp", "1.0.5")));
    let ctx = ctx(&w, &hub, &CLOSED);
    let notes = apply::recover(&ctx).unwrap();
    assert!(notes[0].contains("changed since"), "{notes:?}");
    assert_eq!((w.mods(), copies()), (vec!["lamp 1.0.5".to_string()], 1));
    assert!(apply::recover(&ctx).unwrap().is_empty());
    let (_, failed) = told(&[apply::switch(&ctx, &ready).unwrap()]);
    assert!(failed[0].message.contains("changed since"), "{failed:?}");
}

/// A game Kiln could not write the mods into is found after the update is written down: the entry says it all the same,
/// so it can be read later when nobody was there to see the update go in.
#[test]
fn the_list_keeps_what_the_player_has_to_know_about_an_update() {
    let hub = Hub::default();
    // a folder where Kiln writes the game's profile first: nothing can be written into the game
    let stuck = |w: &World| std::fs::create_dir(w.game.path.join("kiln/profile.json.tmp")).unwrap();
    let entry = |w: &World| history::list(&w.dirs).unwrap().remove(0);

    let w = world("said-later");
    let mut ready = w.lamp_ready(&hub);
    ready.notes.push("A setting is new.".into());
    stuck(&w);
    let out = apply::switch(&ctx(&w, &hub, &CLOSED), &ready).unwrap();
    let Outcome::Updated(s) = &out else { panic!("{out:?}") };
    assert_eq!(s.not_activated.len(), 1, "{s:?}");
    assert_eq!(entry(&w).notes, ["A setting is new.".to_string(), s.not_activated[0].clone()]);

    // the same when a crash cut the update off and the next start finishes it
    let w = world("said-after-a-crash");
    let hub = Hub::default();
    let ready = w.lamp_ready(&hub);
    w.cut(&hub, &ready, Step::Recorded);
    assert!(entry(&w).notes.is_empty());
    stuck(&w);
    let said = apply::recover(&ctx(&w, &hub, &CLOSED)).unwrap();
    assert_eq!((said.len(), entry(&w).notes), (2, said[1..].to_vec()), "{said:?}");
}

#[test]
fn a_game_that_starts_during_the_copy_is_not_updated_under() {
    let w = world("starts");
    let hub = Hub::default();
    let ready = w.lamp_ready(&hub);
    let asked = std::cell::Cell::new(0);
    let starts = |_: &GameInstall| {
        asked.set(asked.get() + 1);
        Ok(asked.get() > 1)
    };
    assert!(matches!(apply::switch(&ctx(&w, &hub, &starts), &ready).unwrap(), Outcome::Waiting(_)));
    assert_eq!((w.mods(), apply::queued(&w.dirs).unwrap().len()), (vec!["lamp 1.0.0".to_string()], 1));
    assert!(!w.updates("switching.json").exists());
    assert_eq!(std::fs::read_dir(w.updates("before")).unwrap().flatten().filter(|e| e.path().is_dir()).count(), 0, "the copy is gone again");
    assert_eq!(told(&apply::apply_queued(&ctx(&w, &hub, &CLOSED), None).unwrap()).0, ["lamp"]);
}

#[test]
fn a_newer_kilns_list_of_waiting_updates_is_left_alone() {
    let w = world("newer-queue");
    let hub = Hub::default();
    let ready = w.lamp_ready(&hub);
    let newer = r#"{"format": 2, "groups": [], "more": 1}"#;
    put(&w.dirs.root, "updates/queued.json", newer.as_bytes());
    assert_eq!(apply::switch(&ctx(&w, &hub, &RUNNING), &ready).unwrap_err().code, ErrorCode::Unsupported);
    assert_eq!(told(&[apply::switch(&ctx(&w, &hub, &CLOSED), &ready).unwrap()]).0, ["lamp"]);
    assert_eq!(std::fs::read_to_string(w.updates("queued.json")).unwrap(), newer);
}

/// Another launcher, or the pass that updates by itself, downloads right now: this one waits and can be canceled.
#[test]
fn two_downloads_go_one_after_the_other() {
    struct Impatient(u32);
    impl kiln_manage::task::Progress for Impatient {
        fn report(&mut self, _: Option<f32>, _: &str) {
            self.0 += 1;
        }
        fn canceled(&self) -> bool {
            self.0 > 1
        }
    }
    let w = world("two");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp"]));
    let other = std::fs::File::create(w.updates("download.lock")).unwrap();
    other.lock().unwrap();
    let ctx = ctx(&w, &hub, &CLOSED);
    assert_eq!(apply::fetch(&ctx, &plan, None, &mut Impatient(0)).unwrap_err().code, ErrorCode::Canceled);
    assert!(hub.downloads.lock().unwrap().is_empty());
    drop(other);
    assert_eq!(apply::fetch(&ctx, &plan, None, &mut NoProgress).unwrap().ready.len(), 1);
}

// ------------------------------------------------------------------------------------------------ Nexus Mods

struct Nexus {
    premium: bool,
    zip: Vec<u8>,
    manifest: Value,
}

impl api::Transport for Nexus {
    fn send(&self, req: &api::HttpRequest) -> kiln_manage::Result<api::HttpResponse> {
        let url = req.url.as_str();
        let version = json!({"data": {"id": "9000002", "file": {"id": "90310"}, "game_scoped_id": "8002", "version": "1.1.0",
            "name": "lamp-1.1.0.zip", "uploaded_at": "2026-12-01T10:00:00Z", "manifest_url": "https://files.nexus.test/lamp.json"}});
        let body = if url.ends_with("/v1/users/validate.json") {
            json!({"name": "tester", "is_premium": self.premium})
        } else if url.ends_with("/v3/games/enshrouded/mod-file-versions/8002") {
            version
        } else if url.ends_with("/v3/games/enshrouded/mods/310") {
            json!({"data": {"id": "5000000", "game_scoped_id": "310", "name": "Lamp"}})
        } else if url.ends_with("/v3/mods/5000000/files") {
            json!({"data": {"mod_files": [{"id": "90310"}]}})
        } else if url.ends_with("/v3/games/enshrouded/mod-file-versions/8002/download-link") {
            json!({"data": {"links": [{"url": "https://cdn.nexus.test/lamp-1.1.0.zip"}]}})
        } else if url == "https://files.nexus.test/lamp.json" {
            self.manifest.clone()
        } else {
            return Ok(api::HttpResponse { status: 404, headers: Vec::new(), body: Vec::new() });
        };
        Ok(api::HttpResponse { status: 200, headers: vec![("content-type".into(), "application/json".into())], body: serde_json::to_vec(&body).unwrap() })
    }

    fn open(&self, _url: &str, _headers: &[(String, String)]) -> kiln_manage::Result<api::HttpStream> {
        Ok(api::HttpStream { status: 200, length: Some(self.zip.len() as u64), reader: Box::new(std::io::Cursor::new(self.zip.clone())) })
    }
}

fn nexus_status(of: &LibraryRef) -> ModUpdateStatus {
    let source = SourceInfo {
        provider: Provider::Nexus,
        destination: "enshrouded/310/90310".into(),
        origin: SourceOrigin::Receipt,
        authenticated: true,
        spec: Some(UpdatesSpec::Nexus { game_id: NEXUS_GAME_ID, mod_id: 310, file_chain_id: "90310".into() }),
        crucible: None,
    };
    let mut s = ModUpdateStatus::new(of.clone(), "Lamp", Some(source));
    s.state = UpdateState::Available;
    s.candidate_version = Some("1.1.0".into());
    s.candidate_identity = Some(CandidateIdentity { file_version_id: Some("8002".into()), ..Default::default() });
    s.checked_at = Some(kiln_manage::util::rfc3339(kiln_manage::util::now_unix()));
    s.page_url = Some("https://www.nexusmods.com/enshrouded/mods/310".into());
    s
}

#[test]
fn nexus_mods_updates_need_premium_and_are_checked_against_the_file_list() {
    let w = world("nexus");
    let hub = Hub::default();
    let lamp = w.add(zip_of("lamp", "1.0.0"));
    let zip = std::fs::read(w.zip(zip_of("lamp", "1.1.0"))).unwrap();
    let sizes: Vec<Value> = {
        let mut a = zip::ZipArchive::new(std::io::Cursor::new(&zip)).unwrap();
        (0..a.len()).map(|i| {
            let e = a.by_index(i).unwrap();
            json!({"path": e.name().unwrap(), "size": e.size()})
        }).collect()
    };
    let catalog = |premium: bool, manifest: Value| {
        let app = api::AppId::kiln_launcher("test");
        let client = api::Client::new(Arc::new(Nexus { premium, zip: zip.clone(), manifest }), Some("token".into()), app).without_gap();
        Catalog::new(kiln_manage::nexus::catalog::root_of(&w.dirs), client)
    };
    let wanted = [Wanted { status: nexus_status(&lamp), confirmed: false }];
    let run = |c: &Catalog| {
        let ctx = Ctx { nexus: Some(c), ..ctx(&w, &hub, &CLOSED) };
        let plan = apply::plan(&ctx, &w.pid, &wanted, &mut NoProgress).unwrap();
        let out = apply::update(&ctx, &plan, None, &mut NoProgress).unwrap();
        (plan, out)
    };

    let (plan, out) = run(&catalog(false, json!([])));
    assert_eq!((plan.blocked[0].why, out.len()), (Why::NotPremium, 0), "{plan:?}");
    assert!(plan.blocked[0].page_url.is_some());

    // nothing to check it against: nothing is installed
    let (_, out) = run(&catalog(true, json!([])));
    assert_eq!(told(&out).1[0].code, ErrorCode::HashMismatch, "{out:?}");
    assert_eq!(w.mods(), ["lamp 1.0.0"]);

    let (_, out) = run(&catalog(true, json!(sizes)));
    let (updated, failed) = told(&out);
    assert!(failed.is_empty(), "{failed:?}");
    assert_eq!(updated, ["lamp"]);
    assert_eq!(w.mods(), ["lamp 1.1.0"]);
}

// ------------------------------------------------------------------------------------------------ the automatic pass

impl Hub {
    /// Gives the newest release of `example/<id>` the `kiln-release.json` that says which mod API the version needs.
    fn declare(&self, id: &str, version: &str) {
        let rid = release_id(id, version);
        let zip = self.served(id, version);
        let binding = json!({"format": 1, "mods": [{"id": id, "version": version, "side": "both", "apiVersion": "0.2",
            "artifact": {"name": format!("{id}-{version}.zip"), "sha256": kiln_manage::hash::sha256_hex(&zip), "bytes": zip.len()}}]});
        let mut json = self.json.lock().unwrap();
        let mut release = json[&release_url(id, rid)].clone();
        release["assets"].as_array_mut().unwrap().push(json!({"id": rid * 10 + 1, "name": "kiln-release.json",
            "size": serde_json::to_vec(&binding).unwrap().len()}));
        json.insert(listing_url(id), json!([release.clone()]));
        json.insert(release_url(id, rid), release);
        json.insert(format!("https://api.github.com/repos/example/{id}/releases/assets/{}", rid * 10 + 1), binding);
    }
}

/// [`Hub`] whose answers carry the time, as GitHub's do.
struct Dated<'a>(&'a Hub);

impl Dated<'_> {
    fn dated(mut r: Response) -> Response {
        const MONTHS: [&str; 12] = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
        let at = kiln_manage::util::rfc3339(kiln_manage::util::now_unix());
        let month = MONTHS[at[5..7].parse::<usize>().unwrap() - 1];
        r.headers.push(("Date".into(), format!("Mon, {} {month} {} {} GMT", &at[8..10], &at[..4], &at[11..19])));
        r
    }
}

impl Transport for Dated<'_> {
    fn exchange(&self, req: WireRequest) -> kiln_manage::Result<Response> {
        self.0.exchange(req).map(Self::dated)
    }
    fn download(&self, req: WireRequest, sink: &mut dyn Write) -> kiln_manage::Result<Response> {
        self.0.download(req, sink).map(Self::dated)
    }
}

#[test]
fn a_mod_set_to_automatic_updates_itself_when_every_rule_holds_and_is_told_once() {
    let w = world("auto");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    hub.declare("lamp", "1.1.0");
    choice::set_automatic(&w.dirs, true).unwrap();
    choice::set_mod(&w.dirs, ModKind::Kiln, "lamp", Choice::Automatic).unwrap();
    // the daily check, then the pass
    let pass = |source: &dyn Transport| {
        let statuses = w.check(&hub);
        let ctx = Ctx { github: source, ..ctx(&w, &hub, &CLOSED) };
        let now = kiln_manage::util::now_unix();
        auto::run(&ctx, &statuses, &Pass { profile: &w.pid, busy: &|| false, now }, &mut NoProgress)
    };

    // server and players share it, and the answers carry no time: Kiln has to have known the version for a day itself
    let report = pass(&hub);
    assert!(report.updated.is_empty(), "{report:?}");
    assert_eq!(report.waiting[0].rules, [Rule::SharedWithServer, Rule::JustSeen], "{report:?}");
    assert_eq!(auto::waiting(&w.dirs, &w.pid), report.waiting);
    assert_eq!(w.mods(), ["lamp 1.0.0"]);

    // the second switch, and an answer that says the time: the release is weeks old
    choice::set_shared_too(&w.dirs, true).unwrap();
    let report = pass(&Dated(&hub));
    assert!(report.waiting.is_empty(), "{report:?}");
    assert_eq!((report.updated.len(), w.mods()), (1, vec!["lamp 1.1.0".to_string()]), "{report:?}");
    let news = auto::untold(&w.dirs).unwrap();
    assert_eq!((news.len(), news[0].id), (1, report.updated[0].history));
    auto::told(&w.dirs, &[news[0].id]).unwrap();
    assert!(auto::untold(&w.dirs).unwrap().is_empty());
}

/// The game starts between the pass's question and its switch, and the player has queued a version of that mod
/// themselves: theirs stays.
#[test]
fn a_pass_never_touches_what_the_player_queued() {
    let w = world("auto-queue");
    let hub = Hub::default();
    let from = w.add(zip_of("lamp", "1.0.0"));
    let theirs = w.import(zip_of("lamp", "1.0.5"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    hub.declare("lamp", "1.1.0");
    choice::set_automatic(&w.dirs, true).unwrap();
    choice::set_shared_too(&w.dirs, true).unwrap();
    choice::set_mod(&w.dirs, ModKind::Kiln, "lamp", Choice::Automatic).unwrap();
    let statuses: Vec<ModUpdateStatus> = w.check(&hub);
    let ready: Ready = serde_json::from_value(json!({"profile": w.pid, "created": profile::get(&w.dirs, &w.pid).unwrap().created, "group": "kiln/lamp",
        "mods": [{"kind": "kiln", "id": "lamp", "name": "LAMP", "from": from, "to": theirs}]})).unwrap();
    assert!(matches!(apply::switch(&ctx(&w, &hub, &RUNNING), &ready).unwrap(), Outcome::Waiting(_)));
    let queued = apply::queued(&w.dirs).unwrap();

    let (asked, started) = (std::cell::Cell::new(0), std::cell::Cell::new(false));
    // asked before the plan, about the plan, and before the switch
    let busy = || {
        asked.set(asked.get() + 1);
        started.set(asked.get() >= 3);
        false
    };
    let running = |_: &GameInstall| Ok(started.get());
    let source = Dated(&hub);
    let ctx = Ctx { github: &source, ..ctx(&w, &hub, &running) };
    let report = auto::run(&ctx, &statuses, &Pass { profile: &w.pid, busy: &busy, now: kiln_manage::util::now_unix() }, &mut NoProgress);
    assert!(started.get(), "{report:?}");
    assert!(report.updated.is_empty(), "{report:?}");
    assert_eq!(report.waiting.len(), 1, "{report:?}");
    assert_eq!(apply::queued(&w.dirs).unwrap(), queued);
    assert_eq!(w.mods(), ["lamp 1.0.0"]);
}

/// A download is in the Library before it is in the profile: while the player is asked about it, and after they cancel an
/// update that waits. The check's answer is about that very release, so the mod is still offered, with no new request,
/// and a yes then works. The same for another profile that has the old version.
#[test]
fn what_was_downloaded_and_did_not_go_in_is_still_offered() {
    let w = world("still-offered");
    let hub = Hub::default();
    for id in ["lamp", "bell"] {
        w.add(zip_of(id, "1.0.0"));
    }
    w.release(&hub, Zip { author: "Mallory", ..zip_of("lamp", "1.1.0") });
    w.release(&hub, zip_of("bell", "1.1.0"));
    let plan = w.plan(&hub, &w.wanted(&hub, &["lamp", "bell"]));
    let outcomes = apply::update(&ctx(&w, &hub, &RUNNING), &plan, None, &mut NoProgress).unwrap();
    assert!(outcomes.iter().any(|o| matches!(o, Outcome::Failed(f) if f.mods == ["kiln/lamp"])), "{outcomes:?}");
    assert!(outcomes.iter().any(|o| matches!(o, Outcome::Waiting(r) if r.group == "kiln/bell")), "{outcomes:?}");
    assert!(apply::cancel(&w.dirs, &w.pid, "kiln/bell").unwrap());

    *hub.offline.lock().unwrap() = true;
    let provider = GithubProvider::new(&w.dirs, &hub, &github::user_agent());
    let opts = CheckOptions { offline: true, refresh: false, automatic: false, now: kiln_manage::util::now_unix(), api_version: "0.2.20".into() };
    let statuses = || coordinator::check(&w.dirs, &[&provider], &opts, &mut NoProgress).unwrap().mods;
    let offered = |pid: &str| {
        let mut o: Vec<String> = apply::offers(&ctx(&w, &hub, &CLOSED), pid, &statuses()).unwrap().offered.iter().map(|o| format!("{} {} -> {}", o.id, o.from.version, o.version)).collect();
        o.sort();
        o
    };
    assert_eq!(offered(&w.pid), ["bell 1.0.0 -> 1.1.0", "lamp 1.0.0 -> 1.1.0"]);

    let other = profile::create(&w.dirs, "Other", None).unwrap();
    let mut p = profile::get(&w.dirs, &other.id).unwrap();
    p.mods.kiln = profile::get(&w.dirs, &w.pid).unwrap().mods.kiln;
    profile::save(&w.dirs, &p).unwrap();

    // the question comes again, and the yes is enough
    let mut wanted: Vec<Wanted> = statuses().into_iter().filter(|s| s.library_ref.id == "lamp").map(|status| Wanted { status, confirmed: false }).collect();
    let (updated, failed) = told(&w.update(&hub, &w.plan(&hub, &wanted)));
    assert_eq!((updated.len(), &failed[0].detail.as_ref().unwrap()["reason"]), (0, &json!("authors")));
    wanted[0].confirmed = true;
    assert_eq!(told(&w.update(&hub, &w.plan(&hub, &wanted))).0, ["lamp"]);
    assert_eq!(w.mods(), ["bell 1.0.0", "lamp 1.1.0"]);
    assert_eq!(offered(&w.pid), ["bell 1.0.0 -> 1.1.0"]);
    assert_eq!(offered(&other.id), ["bell 1.0.0 -> 1.1.0", "lamp 1.0.0 -> 1.1.0"]);
}

/// A row's answer comes from the check alone: the hub refuses every request while it is offline.
#[test]
fn offers_say_what_each_row_may_do_without_asking_a_source() {
    let w = world("offers");
    let hub = Hub::default();
    w.add(zip_of("lamp", "1.0.0"));
    w.add(zip_of("lib", "1.0.0"));
    w.add(Zip { deps: &[("lib", ">=1.0.0")], ..zip_of("tool", "1.0.0") });
    w.add(zip_of("bare", "1.0.0"));
    w.release(&hub, zip_of("lamp", "1.1.0"));
    w.release(&hub, zip_of("lib", "1.1.0"));
    // the very bytes that are installed: nothing newer
    w.release(&hub, Zip { deps: &[("lib", ">=1.0.0")], ..zip_of("tool", "1.0.0") });
    let bare = w.zip(zip_of("bare", "1.1.0"));
    hub.publish("bare", "1.1.0", &bare, false);
    let statuses = w.check(&hub);
    *hub.offline.lock().unwrap() = true;

    let row = |statuses: &[ModUpdateStatus]| {
        let out = apply::offers(&ctx(&w, &hub, &CLOSED), &w.pid, statuses).unwrap();
        let mut offered: Vec<String> = out.offered.iter().map(|o| format!("{} {} -> {}", o.id, o.from.version, o.version)).collect();
        let mut blocked: Vec<(String, Why)> = out.blocked.iter().map(|b| (b.id.clone(), b.why)).collect();
        offered.sort();
        blocked.sort_by(|a, b| a.0.cmp(&b.0));
        (offered, blocked)
    };
    let (offered, blocked) = row(&statuses);
    assert_eq!(offered, ["lamp 1.0.0 -> 1.1.0", "lib 1.0.0 -> 1.1.0"]);
    assert_eq!(blocked, [("bare".to_string(), Why::NoChecksum), ("tool".to_string(), Why::NotNewer)]);

    choice::set_mod(&w.dirs, ModKind::Kiln, "lamp", Choice::Stay).unwrap();
    assert!(row(&statuses).1.contains(&("lamp".to_string(), Why::Stays)));
    // no source, or never asked: the row says nothing
    let mut quiet = statuses.clone();
    for s in &mut quiet {
        if s.library_ref.id == "lib" {
            s.source = None;
        } else {
            s.state = UpdateState::Unknown;
            s.reason = Some(UnknownReason::NotChecked);
            s.checked_at = None;
        }
    }
    assert_eq!(row(&quiet), (Vec::new(), Vec::new()));
    // an answer that is over a day old offers nothing
    let mut old = statuses;
    old.iter_mut().for_each(|s| s.stale = true);
    let (offered, blocked) = row(&old);
    // (a check never leaves a `current` answer stale, so "tool" stays as it was)
    assert!(offered.is_empty() && blocked.iter().all(|(id, why)| *why == if id == "tool" { Why::NotNewer } else { Why::NotChecked }), "{blocked:?}");

    // a plan for one mod takes the mods that belong with it, and no other
    let all = old;
    let ids = |keys: &[&str]| {
        let keys: Vec<String> = keys.iter().map(|k| k.to_string()).collect();
        let mut ids: Vec<String> = apply::together(&ctx(&w, &hub, &CLOSED), &all, &keys).into_iter().map(|s| s.library_ref.id).collect();
        ids.sort();
        ids
    };
    assert_eq!(ids(&["kiln/lib"]), ["lib", "tool"]);
    assert_eq!(ids(&["kiln/tool"]), ["lib", "tool"]);
    assert_eq!(ids(&["kiln/lamp"]), ["lamp"]);
}

/// A candidate from an installed pack, planned, fetched and switched in the player's own profile.
#[test]
fn an_update_from_a_pack_goes_into_the_profile() {
    use kiln_mod_updates::apply::Source;
    kiln_mod_updates::register();
    kiln_manage::crucible::with_pack_update(|b, main, fake, cb, status| {
        let ctx = Ctx { dirs: b, game: None, github: fake, nexus: None, crucible: Some(cb), running: &|_| Ok(false) };
        let wanted = [Wanted { status, confirmed: false }];
        let has_version = |version: &str| library::list(b, Some(ModKind::Kiln)).unwrap().iter()
            .any(|e| e.id == "alpha" && e.versions.iter().any(|v| v.version == version));
        let plan = apply::plan(&ctx, main, &wanted, &mut NoProgress).unwrap();
        assert!(plan.blocked.is_empty(), "{:?}", plan.blocked);
        assert!(matches!(plan.groups[0].mods[0].source, Source::Crucible { .. }), "{plan:?}");
        assert!(!has_version("1.1.0"), "a plan downloads nothing");

        let out = apply::update(&ctx, &plan, None, &mut NoProgress).unwrap();
        assert!(matches!(&out[..], [Outcome::Updated(_)]), "{out:?}");
        let alpha = profile::get(b, main).unwrap().mods.kiln.into_iter().find(|m| m.id == "alpha").unwrap();
        assert_eq!(alpha.version, "1.1.0");
        assert!(has_version("1.0.0"), "the old version stays");
    });
}
