// SPDX-License-Identifier: MIT
//! Updating a server's mods (kiln_manage::updates::apply::server) over a fake GitHub and a stand-in Kiln.Admin that
//! stages, restarts, rolls back and cancels on a real folder, as the server's own does.

use kiln_manage::bundle::{self, CreateOptions};
use kiln_manage::game::{self, GameInstall, GameKind, PathMode, Platform};
use kiln_manage::install::{self, InstallOptions};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::net::{Response, Transport, WireRequest};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::server::{add, control, instance::ServerInstance};
use kiln_manage::task::NoProgress;
use kiln_manage::updates::apply::server::{self, Admin, Host, Reach, SettingsChoice, State};
use kiln_manage::updates::apply::{Ctx, Outcome, Plan, Wanted, Why};
use kiln_manage::updates::auto::{Pass, Rule};
use kiln_manage::updates::choice::{self, Choice};
use kiln_manage::updates::coordinator::{self, CheckOptions};
use kiln_manage::updates::github::{self, GithubProvider};
use kiln_manage::updates::status::ModUpdateStatus;
use kiln_manage::{Error, ErrorCode, Result};
use serde_json::{json, Value};
use std::cell::{Cell, RefCell};
use std::collections::{HashMap, HashSet};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

// ------------------------------------------------------------------------------------------------ a fake GitHub

/// Its answers carry the time, as GitHub's do.
#[derive(Default)]
struct Hub {
    json: Mutex<HashMap<String, Value>>,
    files: Mutex<HashMap<String, Vec<u8>>>,
}

fn listing_url(id: &str) -> String {
    format!("https://api.github.com/repos/example/{id}/releases?per_page=100&page=1")
}

fn dated(status: u16, body: Vec<u8>) -> Response {
    const MONTHS: [&str; 12] = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    let at = kiln_manage::util::rfc3339(kiln_manage::util::now_unix());
    let month = MONTHS[at[5..7].parse::<usize>().unwrap() - 1];
    let date = format!("Mon, {} {month} {} {} GMT", &at[8..10], &at[..4], &at[11..19]);
    Response { status, headers: vec![("Content-Type".into(), "application/json".into()), ("Date".into(), date)], body }
}

impl Transport for Hub {
    fn exchange(&self, req: WireRequest) -> Result<Response> {
        Ok(match self.json.lock().unwrap().get(&req.url.wire()) {
            Some(v) => dated(200, serde_json::to_vec(v).unwrap()),
            None => dated(404, Vec::new()),
        })
    }

    fn download(&self, req: WireRequest, sink: &mut dyn Write) -> Result<Response> {
        let Some(bytes) = self.files.lock().unwrap().get(&req.url.wire()).cloned() else { return Ok(dated(404, Vec::new())) };
        sink.write_all(&bytes).unwrap();
        Ok(dated(200, Vec::new()))
    }
}

// ------------------------------------------------------------------------------------------------ mods

#[derive(Clone, Copy)]
struct Mod {
    id: &'static str,
    version: &'static str,
    side: &'static str,
    api: &'static str,
    author: &'static str,
    deps: &'static [(&'static str, &'static str)],
    /// It says it changes characters when players join.
    joins: bool,
    /// Released as one `.kiln` file.
    package: bool,
}

/// A server-only mod: its players need nothing.
fn server_mod(id: &'static str, version: &'static str) -> Mod {
    Mod { id, version, side: "server", api: "0.2", author: "Ember", deps: &[], joins: false, package: false }
}

fn manifest(m: Mod) -> Value {
    let deps: serde_json::Map<String, Value> = m.deps.iter().map(|(d, r)| (d.to_string(), json!(r))).collect();
    let extension = if m.package { "kiln" } else { "zip" };
    let mut v = json!({"id": m.id, "name": m.id.to_uppercase(), "version": m.version, "apiVersion": m.api, "side": m.side,
        "clients": if m.side == "server" { "none" } else { "mod" }, "entryAssembly": "M.dll", "authors": [m.author], "dependencies": deps,
        "updates": {"provider": "github", "repository": format!("example/{}", m.id), "asset": format!("{}-{{version}}.{extension}", m.id)}});
    if m.joins {
        v["joinEffects"] = json!({"changes": ["characters"], "description": "Gives every joining character a lantern."});
    }
    v
}

fn archive(path: &Path, m: Mod) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    let mut w = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    let prefix = if m.package { String::new() } else { format!("{}/", m.id) };
    let code = format!("{} {} {}", m.id, m.version, "x".repeat(2048)).into_bytes();
    for (name, data) in [("kiln.mod.json", serde_json::to_vec(&manifest(m)).unwrap()), ("M.dll", code)] {
        w.start_file(format!("{prefix}{name}"), zip::write::SimpleFileOptions::default()).unwrap();
        w.write_all(&data).unwrap();
    }
    w.finish().unwrap();
}

// ------------------------------------------------------------------------------------------------ a server with Kiln in it

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn read_json(path: &Path) -> Option<Value> {
    std::fs::read(path).ok().and_then(|b| serde_json::from_slice(&b).ok())
}

fn copy_tree(from: &Path, to: &Path) {
    if from.is_file() {
        std::fs::create_dir_all(to.parent().unwrap()).unwrap();
        std::fs::copy(from, to).unwrap();
        return;
    }
    std::fs::create_dir_all(to).unwrap();
    for e in std::fs::read_dir(from).unwrap().flatten() {
        copy_tree(&e.path(), &to.join(e.file_name()));
    }
}

fn names(dir: &Path) -> Vec<String> {
    let mut v: Vec<String> = std::fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    v.sort();
    v
}

/// A runtime bundle whose mod API is 0.2.20.
fn runtime(root: &Path) -> PathBuf {
    let s = root.join("stage");
    put(&s, "kiln-runtime.json", br#"{
  "format": 1, "kiln": "0.2.0-dev", "abi": 2, "api": "0.2.20", "dotnet": "10.0.14",
  "components": { "core": { "sides": ["server", "client"], "default": true, "description": "proxy, core, host" } },
  "builds": { "client": [ { "sha256": "ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618", "steamBuild": "26404966" } ] },
  "config": ["kiln/kiln.json"]
}"#);
    put(&s, "core/dinput8.dll", &build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], b"KilnProxy/2 0.2.0-dev+a\0"));
    put(&s, "core/kiln/kiln-core.dll", b"core");
    put(&s, "core/kiln/kiln.json", b"{\n  \"policy\": \"verified-only\"\n}\n");
    put(&s, "core/kiln/host/Kiln.Host.dll", b"host");
    bundle::create(&s, &root.join("out"), &CreateOptions { source_date_epoch: 1_793_793_600, git: "aaaaaaa".into() }).unwrap()
}

/// The server and its Kiln.Admin, both over one folder.
struct Fake {
    instance: ServerInstance,
    folder: PathBuf,
    running: Cell<bool>,
    /// Its Kiln.Admin does not answer.
    silent: Cell<bool>,
    /// Its Kiln.Admin has no staged updates.
    old: Cell<bool>,
    /// The n-th `update_stage` (from 1) is refused with this.
    refuse: RefCell<Option<(usize, &'static str)>>,
    /// The n-th `update_stage` never answers; with `true`, nothing does afterwards.
    cut: Cell<Option<(usize, bool)>>,
    /// Mods that fail to load at a start.
    fails: RefCell<HashSet<&'static str>>,
    stages: Cell<usize>,
    boots: Cell<usize>,
}

fn lost() -> Error {
    Error::new(ErrorCode::Network, "the connection dropped")
}

impl Fake {
    fn at(&self, rel: &str) -> PathBuf {
        self.folder.join(rel)
    }

    fn staged(&self, folder: &str) -> PathBuf {
        self.at("kiln/staged/mods").join(folder)
    }

    /// What `kiln/mods/<folder>` says of itself: (id, version).
    fn manifest_at(path: &Path) -> Option<(String, String)> {
        let v: Value = if path.is_file() {
            let mut z = zip::ZipArchive::new(std::fs::File::open(path).ok()?).ok()?;
            serde_json::from_reader(z.by_name("kiln.mod.json").ok()?).ok()?
        } else {
            read_json(&path.join("kiln.mod.json"))?
        };
        Some((v["id"].as_str()?.into(), v["version"].as_str()?.into()))
    }

    fn units(&self) -> Vec<String> {
        let mut v: HashSet<String> = names(&self.at("kiln/mods")).into_iter().collect();
        v.extend(names(&self.at("kiln/staged/mods")));
        let mut v: Vec<String> = v.into_iter().collect();
        v.sort();
        v
    }

    fn list(&self) -> Value {
        let units: Vec<Value> = self.units().into_iter().map(|folder| {
            let at = self.at("kiln/mods").join(&folder);
            let now = Self::manifest_at(&at);
            let staged = read_json(&self.staged(&folder).join("staged.json"));
            let previous = self.at("kiln/staged/previous/mods").join(&folder);
            let rollback = self.at(&format!("kiln/staged/rollback/mod.{folder}.json"));
            json!({
                "unit": format!("mod.{folder}"), "kind": "mod", "folder": folder, "id": now.as_ref().map(|n| n.0.clone()),
                "enabled": !at.join(".disabled").exists(), "current": now.as_ref().map(|n| json!({"version": n.1})),
                "staged": staged.map(|s| json!({"version": s["version"], "from": s["from"], "removal": s["remove"] == true})),
                "previous": Self::manifest_at(&previous.join(&folder)).map(|p| json!({"version": p.1})),
                "rollback": rollback.exists().then(|| json!({"by": "test"})), "probation": null,
            })
        }).collect();
        let results: Vec<Value> = names(&self.at("kiln/staged/results")).iter()
            .filter_map(|n| read_json(&self.at("kiln/staged/results").join(n))).collect();
        json!({"units": units, "results": results})
    }

    fn stage(&self, args: &Value) -> Result<Value> {
        let n = self.stages.get() + 1;
        self.stages.set(n);
        if let Some((at, what)) = *self.refuse.borrow() && at == n {
            return Err(Error::new(ErrorCode::Refused, what));
        }
        if let Some((at, stays)) = self.cut.get() && at == n {
            self.silent.set(stays);
            return Err(lost());
        }
        let source = self.at("kiln/staged/incoming").join(args["source"].as_str().unwrap());
        let folder = match args["folder"].as_str() {
            Some(f) => f.to_string(),
            None => {
                assert!(source.is_file() && source.extension().is_some_and(|e| e == "kiln"), "{args}");
                format!("{}.kiln", args["id"].as_str().unwrap())
            }
        };
        for f in args["files"].as_array().into_iter().flatten() {
            let file = source.join(f["path"].as_str().unwrap());
            assert_eq!(kiln_manage::hash::sha256_file(&file).unwrap().0, f["sha256"].as_str().unwrap(), "{file:?}");
        }
        let unit = self.staged(&folder);
        if unit.exists() {
            return Err(Error::new(ErrorCode::Refused, "an update of that unit is already waiting"));
        }
        let (id, version) = Self::manifest_at(&source).expect("a manifest in the source");
        assert_eq!(id, args["id"].as_str().unwrap());
        let from = Self::manifest_at(&self.at("kiln/mods").join(&folder)).map(|m| m.1);
        let files = unit.join("files");
        copy_tree(&source, &if source.is_file() { files.join(&folder) } else { files });
        put(&unit, "staged.json", &serde_json::to_vec(&json!({"format": 1, "kind": "mod", "folder": folder, "id": id, "version": version, "from": from})).unwrap());
        Ok(json!({"unit": format!("mod.{folder}"), "staged": {"version": version}}))
    }

    fn mods(&self) -> Value {
        let states = read_json(&self.at("kiln/state/mods.json")).unwrap_or_else(|| json!({"mods": []}));
        let rows: Vec<Value> = states["mods"].as_array().unwrap().iter().map(|m| {
            let state = m["state"].as_str().unwrap();
            json!({"id": m["id"], "version": m["version"], "state": format!("{}{}", &state[..1].to_uppercase(), &state[1..]), "error": m["reason"]})
        }).collect();
        json!(rows)
    }

    fn result(&self, unit: &str, op: &str) {
        let n = names(&self.at("kiln/staged/results")).len();
        put(&self.folder, &format!("kiln/staged/results/{n:03}.json"),
            &serde_json::to_vec(&json!({"unit": unit, "op": op, "ok": true, "finished": kiln_manage::util::now_rfc3339()})).unwrap());
    }

    /// A stop and a start: what waits is applied, then the mods load.
    fn restart(&self) {
        let previous = |folder: &str| self.at("kiln/staged/previous/mods").join(folder).join(folder);
        let mods = |folder: &str| self.at("kiln/mods").join(folder);
        let discard = |p: &Path| {
            let _ = if p.is_dir() { std::fs::remove_dir_all(p) } else { std::fs::remove_file(p) };
        };
        for name in names(&self.at("kiln/staged/rollback")) {
            let folder = name.strip_prefix("mod.").unwrap().strip_suffix(".json").unwrap().to_string();
            let aside = self.at("kiln/staged/aside");
            std::fs::rename(mods(&folder), &aside).unwrap();
            std::fs::rename(previous(&folder), mods(&folder)).unwrap();
            std::fs::rename(&aside, previous(&folder)).unwrap();
            std::fs::remove_file(self.at("kiln/staged/rollback").join(&name)).unwrap();
            self.result(&format!("mod.{folder}"), "rollback");
        }
        for folder in names(&self.at("kiln/staged/mods")) {
            let staged = read_json(&self.staged(&folder).join("staged.json")).unwrap();
            std::fs::create_dir_all(previous(&folder).parent().unwrap()).unwrap();
            discard(&previous(&folder));
            if mods(&folder).exists() {
                std::fs::rename(mods(&folder), previous(&folder)).unwrap();
            }
            if staged["remove"] != true {
                let files = self.staged(&folder).join("files");
                let from = if folder.ends_with(".kiln") { files.join(&folder) } else { files };
                std::fs::create_dir_all(self.at("kiln/mods")).unwrap();
                std::fs::rename(from, mods(&folder)).unwrap();
            }
            std::fs::remove_dir_all(self.staged(&folder)).unwrap();
            self.result(&format!("mod.{folder}"), "update");
        }
        let n = self.boots.get() + 1;
        self.boots.set(n);
        let now = kiln_manage::util::now_rfc3339();
        let states: Vec<Value> = names(&self.at("kiln/mods")).iter().filter_map(|folder| {
            let (id, version) = Self::manifest_at(&mods(folder))?;
            let failed = self.fails.borrow().contains(id.as_str());
            Some(json!({"id": id, "version": version, "folder": folder, "state": if failed { "failed" } else { "loaded" },
                "reason": failed.then(|| format!("{id} could not start"))}))
        }).collect();
        put(&self.folder, "kiln/state/boot.json", &serde_json::to_vec(&json!({"format": 1, "kiln": "0.2.0-dev", "pid": 4000 + n, "started": now,
            "written": now, "side": "server", "hooks": true, "profile": {"mode": "legacy", "generation": 0}})).unwrap());
        put(&self.folder, "kiln/state/mods.json", &serde_json::to_vec(&json!({"format": 1, "pid": 4000 + n, "written": now, "generation": n,
            "mods": states})).unwrap());
    }
}

struct Answering<'a>(&'a Fake);

impl Admin for Answering<'_> {
    fn has(&self, op: &str) -> bool {
        !self.0.old.get() || !op.starts_with("update_")
    }

    fn kiln(&self) -> Option<String> {
        Some("0.2.0-dev".into())
    }

    fn call(&self, op: &str, args: Value) -> Result<Value> {
        let fake = self.0;
        if fake.silent.get() {
            return Err(lost());
        }
        let folder = || args["unit"].as_str().unwrap().strip_prefix("mod.").unwrap().to_string();
        match op {
            "update_list" => Ok(fake.list()),
            "update_stage" => fake.stage(&args),
            "mods" => Ok(fake.mods()),
            "update_cancel" => {
                let folder = folder();
                let rollback = fake.at(&format!("kiln/staged/rollback/mod.{folder}.json"));
                if !fake.staged(&folder).exists() && !rollback.exists() {
                    return Err(Error::new(ErrorCode::Refused, "nothing waits for that unit"));
                }
                let _ = std::fs::remove_dir_all(fake.staged(&folder));
                let _ = std::fs::remove_file(rollback);
                Ok(json!({}))
            }
            "update_rollback" => {
                put(&fake.folder, &format!("kiln/staged/rollback/mod.{}.json", folder()), b"{}");
                Ok(json!({}))
            }
            "update_remove" => {
                let folder = args["folder"].as_str().unwrap();
                put(&fake.staged(folder), "staged.json", br#"{"format":1,"kind":"mod","remove":true,"version":""}"#);
                Ok(json!({}))
            }
            other => panic!("an op the launcher should not ask for: {other}"),
        }
    }
}

impl Host for Fake {
    fn instance(&self) -> &ServerInstance {
        &self.instance
    }
    fn running(&self) -> bool {
        self.running.get()
    }
    fn admin(&self) -> Result<Box<dyn Admin + '_>> {
        if self.silent.get() {
            return Err(lost().with_detail(json!({"server": "silent"})));
        }
        Ok(Box::new(Answering(self)))
    }
    fn send(&self, from: &Path, name: &str) -> Result<String> {
        copy_tree(from, &self.at("kiln/staged/incoming").join(name));
        Ok(name.into())
    }
    fn unsend(&self, name: &str) {
        let p = self.at("kiln/staged/incoming").join(name);
        let _ = if p.is_dir() { std::fs::remove_dir_all(p) } else { std::fs::remove_file(p) };
    }
    fn config_files(&self) -> Result<Vec<String>> {
        fn walk(dir: &Path, prefix: &str, out: &mut Vec<String>) {
            for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
                let name = format!("{prefix}{}", e.file_name().to_string_lossy());
                if e.path().is_dir() { walk(&e.path(), &format!("{name}/"), out) } else { out.push(name) }
            }
        }
        let mut out = Vec::new();
        walk(&self.at("kiln/config"), "", &mut out);
        out.sort();
        Ok(out)
    }
    fn read_config(&self, rel: &str) -> Result<Vec<u8>> {
        Ok(std::fs::read(self.at("kiln/config").join(rel))?)
    }
    fn write_config(&self, rel: &str, data: &[u8]) -> Result<()> {
        put(&self.at("kiln/config"), rel, data);
        Ok(())
    }
}

// ------------------------------------------------------------------------------------------------ the world

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

struct World {
    root: Tmp,
    dirs: DataDirs,
    hub: Hub,
    server: Fake,
}

const CLOSED: fn(&GameInstall) -> Result<bool> = |_| Ok(false);

fn instance(folder: &Path, remote: bool) -> ServerInstance {
    let (dir, remote) = if remote {
        (Value::Null, json!({"host": "owner@server", "dir": "/srv/enshrouded"}))
    } else {
        (json!(folder), Value::Null)
    };
    serde_json::from_value(json!({"id": "t", "name": "Home", "kind": "local", "dir": dir, "port": 27140, "queryPort": 27140,
        "wine": null, "policy": "any", "source": "launcher", "remote": remote})).unwrap()
}

/// A stopped server on this PC with Kiln (mod API 0.2.20) and no mods.
fn world(tag: &str) -> World {
    let root = Path::new(env!("CARGO_TARGET_TMPDIR")).join(format!("server-updates-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let dirs = DataDirs::at(root.join("data"));
    let folder = root.join("server");
    put(&folder, "enshrouded_server.exe", b"MZ");
    let mut server = GameInstall {
        id: "g-server".into(), kind: GameKind::Server, path: folder.clone(), exe: "enshrouded_server.exe".into(),
        app_id: kiln_manage::SERVER_APP_ID, library: None, platform: Platform::Wine, prefix: None, build_id: None, exe_sha256: None,
        steam_flavor: None, path_mode: PathMode::Native, source: "manual".into(),
    };
    let zip = runtime(&root);
    bundle::import(&dirs, &zip).unwrap();
    install::install(&dirs, &server, &zip, &InstallOptions::default(), &mut NoProgress).unwrap();
    server.id = install::read_receipt(&server.path).unwrap().unwrap().install_id;
    game::write_record(&dirs, &server, None).unwrap();
    std::fs::create_dir_all(folder.join("kiln/mods")).unwrap();
    let server = Fake {
        instance: instance(&folder, false),
        folder,
        running: Cell::new(false),
        silent: Cell::new(false),
        old: Cell::new(false),
        refuse: RefCell::new(None),
        cut: Cell::new(None),
        fails: RefCell::new(HashSet::new()),
        stages: Cell::new(0),
        boots: Cell::new(0),
    };
    World { root: Tmp(root), dirs, hub: Hub::default(), server }
}

impl World {
    fn file(&self, m: Mod) -> PathBuf {
        let path = self.root.0.join(format!("files/{}-{}.{}", m.id, m.version, if m.package { "kiln" } else { "zip" }));
        archive(&path, m);
        path
    }

    /// Into the Library, then onto the server as its Mods page adds it.
    fn seed(&self, m: Mod) -> LibraryRef {
        let r = library::import(&self.dirs, &[self.file(m)], &mut NoProgress).unwrap().imported.remove(0);
        let opts = add::AddOptions { replace_by_hand: false, changes_characters: true };
        add::add_with(&self.dirs, &self.server.instance, std::slice::from_ref(&r), opts, &mut NoProgress).unwrap();
        r
    }

    /// Makes this the newest GitHub release of the mod, with the `kiln-release.json` that says which mod API it needs.
    fn release(&self, m: Mod) {
        let bytes = std::fs::read(self.file(m)).unwrap();
        let name = format!("{}-{}.{}", m.id, m.version, if m.package { "kiln" } else { "zip" });
        let digest = kiln_manage::hash::sha256_hex(&bytes);
        let rid = u64::from_str_radix(&kiln_manage::hash::sha256_hex(format!("{} {}", m.id, m.version).as_bytes())[..8], 16).unwrap();
        let binding = json!({"format": 1, "mods": [{"id": m.id, "version": m.version, "side": m.side, "apiVersion": m.api,
            "artifact": {"name": name, "sha256": digest, "bytes": bytes.len()}}]});
        let release = json!({"id": rid, "tag_name": format!("v{}", m.version), "draft": false, "prerelease": false,
            "published_at": "2026-12-01T10:00:00Z", "assets": [
                {"id": rid * 10, "name": name, "size": bytes.len(), "updated_at": "2026-12-01T10:05:00Z", "digest": format!("sha256:{digest}")},
                {"id": rid * 10 + 1, "name": "kiln-release.json", "size": serde_json::to_vec(&binding).unwrap().len()}]});
        let mut answers = self.hub.json.lock().unwrap();
        answers.entry(listing_url(m.id)).or_insert_with(|| json!([])).as_array_mut().unwrap().insert(0, release.clone());
        answers.insert(format!("https://api.github.com/repos/example/{}/releases/{rid}", m.id), release);
        answers.insert(format!("https://api.github.com/repos/example/{}/releases/assets/{}", m.id, rid * 10 + 1), binding);
        self.hub.files.lock().unwrap().insert(format!("https://github.com/example/{}/releases/download/v{}/{name}", m.id, m.version), bytes);
    }

    fn ctx(&self) -> Ctx<'_> {
        Ctx { dirs: &self.dirs, game: None, github: &self.hub, nexus: None, crucible: None, running: &CLOSED }
    }

    fn statuses(&self) -> Vec<ModUpdateStatus> {
        let provider = GithubProvider::new(&self.dirs, &self.hub, &github::user_agent());
        let opts = CheckOptions { offline: false, refresh: true, automatic: false, now: kiln_manage::util::now_unix(), api_version: "0.2.20".into() };
        coordinator::check(&self.dirs, &[&provider], &opts, &mut NoProgress).unwrap().mods
    }

    fn wanted(&self, ids: &[&str]) -> Vec<Wanted> {
        let statuses = self.statuses();
        ids.iter().map(|id| {
            let status = statuses.iter().find(|s| s.library_ref.id == *id).unwrap_or_else(|| panic!("no status for {id}")).clone();
            Wanted { status, confirmed: false }
        }).collect()
    }

    fn plan(&self, ids: &[&str]) -> Plan {
        server::plan(&self.ctx(), &self.server, &self.wanted(ids), &mut NoProgress).unwrap()
    }

    /// The button: plan, download, put in.
    fn update(&self, ids: &[&str]) -> Vec<Outcome> {
        let plan = self.plan(ids);
        assert!(plan.blocked.is_empty(), "{:?}", plan.blocked);
        let fetched = server::fetch(&self.ctx(), &self.server, &plan, None, &mut NoProgress).unwrap();
        assert!(fetched.failed.is_empty(), "{:?}", fetched.failed);
        fetched.ready.iter().map(|r| server::put(&self.ctx(), &self.server, r, false, false, &mut NoProgress).unwrap()).collect()
    }

    /// The update went in; its history number.
    fn updated(&self, ids: &[&str]) -> u64 {
        match self.update(ids).as_slice() {
            [Outcome::Updated(s)] => s.history,
            other => panic!("{other:?}"),
        }
    }

    fn failed(&self, ids: &[&str]) -> Error {
        match self.update(ids).as_slice() {
            [Outcome::Failed(f)] => f.error.clone(),
            other => panic!("{other:?}"),
        }
    }

    /// `id version` of the server's folder.
    fn versions(&self) -> Vec<String> {
        let mut v: Vec<String> = control::mods(&instance(&self.server.folder, false)).unwrap().into_iter()
            .map(|m| format!("{} {}", m.id, m.version.unwrap_or_default())).collect();
        v.sort();
        v
    }

    fn entry(&self, id: u64) -> server::Entry {
        server::entries(&self.dirs, &self.server.instance).unwrap().into_iter().find(|e| e.id == id).unwrap()
    }

    fn check(&self) -> Vec<(u64, State)> {
        server::check(&self.ctx(), &self.server).unwrap().into_iter().map(|e| (e.id, e.state)).collect()
    }

    fn staged(&self) -> Vec<String> {
        names(&self.server.at("kiln/staged/mods"))
    }

    fn config(&self, name: &str) -> Option<String> {
        std::fs::read_to_string(self.server.at("kiln/config").join(name)).ok()
    }

    /// Lamp 1.0.0 on the server, 1.1.0 released.
    fn lamp(&self) {
        self.seed(server_mod("lamp", "1.0.0"));
        self.release(server_mod("lamp", "1.1.0"));
    }

    /// Lamp 1.0.0 and the mod it needs, both with a 1.1.0 that only goes together.
    fn group(&self) {
        const OLD: &[(&str, &str)] = &[("wick", ">=1.0.0")];
        const NEW: &[(&str, &str)] = &[("wick", ">=1.1.0")];
        self.seed(server_mod("wick", "1.0.0"));
        self.seed(Mod { deps: OLD, ..server_mod("lamp", "1.0.0") });
        self.release(server_mod("wick", "1.1.0"));
        self.release(Mod { deps: NEW, ..server_mod("lamp", "1.1.0") });
    }
}

// ------------------------------------------------------------------------------------------------ the button

#[test]
fn a_running_server_takes_an_update_at_its_next_start_and_says_when_it_loaded() {
    let w = world("running");
    w.lamp();
    put(&w.server.folder, "kiln/config/lamp.json", b"old");
    w.server.running.set(true);
    assert_eq!(server::reach(&w.server).unwrap(), Reach::Staged);

    let id = w.updated(&["lamp"]);
    assert_eq!(w.versions(), ["lamp 1.0.0"], "the running server keeps what it has");
    assert_eq!(w.staged(), ["lamp"]);
    assert!(names(&w.server.at("kiln/staged/incoming")).is_empty(), "the upload is gone once staged");
    let e = w.entry(id);
    assert_eq!((e.state, e.how, e.mods[0].from.as_ref().unwrap().version.as_str(), e.mods[0].to.version.as_str()),
        (State::Waiting, Reach::Staged, "1.0.0", "1.1.0"));
    let kept = w.dirs.root.join(format!("updates/servers/t.settings/{id}/before/lamp.json"));
    assert_eq!(std::fs::read(kept).unwrap(), b"old");
    assert!(w.check().is_empty(), "nothing to say before a start");

    w.server.restart();
    assert_eq!(w.check(), [(id, State::Done)]);
    assert_eq!(w.versions(), ["lamp 1.1.0"]);
    assert!(control::mods(&w.server.instance).unwrap()[0].source.is_some(), "the Mods page knows it is the launcher's copy");
}

#[test]
fn a_stopped_server_is_written_now_and_looked_at_after_its_start() {
    let w = world("stopped");
    w.lamp();
    let id = w.updated(&["lamp"]);
    assert_eq!(w.versions(), ["lamp 1.1.0"]);
    assert_eq!((w.entry(id).how, w.entry(id).state), (Reach::Direct, State::Waiting));
    assert!(w.check().is_empty());
    w.server.restart();
    assert_eq!(w.check(), [(id, State::Done)]);
}

#[test]
fn a_package_is_staged_as_one_file_and_stays_the_launchers() {
    let w = world("package");
    w.seed(Mod { package: true, ..server_mod("lamp", "1.0.0") });
    w.release(Mod { package: true, ..server_mod("lamp", "1.1.0") });
    w.server.running.set(true);
    let id = w.updated(&["lamp"]);
    assert_eq!(w.staged(), ["lamp.kiln"]);
    w.server.restart();
    assert_eq!(w.check(), [(id, State::Done)]);
    let mods = control::mods(&w.server.instance).unwrap();
    assert_eq!((mods[0].folder.as_str(), mods[0].version.as_deref()), ("lamp.kiln", Some("1.1.0")));
    assert!(mods[0].source.is_some(), "{mods:?}");
}

#[test]
fn a_group_that_comes_up_half_names_the_mod_and_goes_back_whole() {
    let w = world("half");
    w.group();
    w.server.running.set(true);
    let id = w.updated(&["lamp", "wick"]);
    assert_eq!(w.staged(), ["lamp", "wick"]);
    w.server.fails.borrow_mut().insert("lamp");
    w.server.restart();
    assert_eq!(w.check(), [(id, State::Half)]);
    let e = w.entry(id);
    assert_eq!(e.problems.iter().map(|p| (p.name.as_str(), p.why.as_str())).collect::<Vec<_>>(), [("LAMP", "lamp could not start")]);

    let back = server::go_back(&w.ctx(), &w.server, id, SettingsChoice::Keep, &mut NoProgress).unwrap();
    assert_eq!((back.back_of, back.state, back.mods.len()), (Some(id), State::Waiting, 2));
    assert_eq!(w.entry(id).state, State::WentBack);
    w.server.fails.borrow_mut().clear();
    w.server.restart();
    assert_eq!(w.check(), [(back.id, State::Done)]);
    assert_eq!(w.versions(), ["lamp 1.0.0", "wick 1.0.0"]);

    // and these versions are not offered to this server again
    let plan = w.plan(&["lamp", "wick"]);
    assert!(plan.groups.is_empty(), "{:?}", plan.groups);
    assert!(plan.blocked.iter().all(|b| b.why == Why::Undone), "{:?}", plan.blocked);
}

#[test]
fn a_refused_stage_leaves_nothing_of_the_group_behind() {
    let w = world("refused");
    w.group();
    w.server.running.set(true);
    *w.server.refuse.borrow_mut() = Some((2, "not enough free space: 3 GiB needed"));
    let e = w.failed(&["lamp", "wick"]);
    assert_eq!(e.detail.as_ref().unwrap()["server"], "diskFull", "{e:?}");
    assert!(w.staged().is_empty());
    assert!(names(&w.server.at("kiln/staged/incoming")).is_empty());
    assert!(server::entries(&w.dirs, &w.server.instance).unwrap().is_empty());
    assert_eq!(w.versions(), ["lamp 1.0.0", "wick 1.0.0"]);
}

#[test]
fn a_connection_that_drops_in_the_middle_is_cleaned_up_or_said() {
    let w = world("cut");
    w.group();
    w.server.running.set(true);
    // it drops once and is back for the cleanup
    w.server.cut.set(Some((2, false)));
    let e = w.failed(&["lamp", "wick"]);
    assert_eq!(e.detail.as_ref().unwrap()["server"], "silent", "{e:?}");
    assert!(w.staged().is_empty());
    assert!(server::entries(&w.dirs, &w.server.instance).unwrap().is_empty());

    // it drops and stays away: the first of the two is staged there, and the list keeps it
    w.server.stages.set(0);
    w.server.cut.set(Some((2, true)));
    let e = w.failed(&["lamp", "wick"]);
    assert!(e.message.contains("part of this update may be waiting"), "{e:?}");
    assert_eq!(w.staged(), ["wick"], "what is needed goes first");
    let left = server::entries(&w.dirs, &w.server.instance).unwrap();
    assert_eq!((left.len(), left[0].state, left[0].mods.len()), (1, State::Waiting, 2));

    w.server.silent.set(false);
    server::take_back(&w.ctx(), &w.server, left[0].id, &mut NoProgress).unwrap();
    assert!(w.staged().is_empty());
    assert_eq!(w.entry(left[0].id).state, State::TakenBack);
}

#[test]
fn a_start_with_only_part_of_a_group_is_said_so() {
    let w = world("part");
    w.group();
    w.server.running.set(true);
    w.server.cut.set(Some((2, true)));
    w.failed(&["lamp", "wick"]);
    w.server.silent.set(false);
    w.server.restart();
    let done = server::check(&w.ctx(), &w.server).unwrap();
    assert_eq!((done[0].state, done[0].problems.iter().map(|p| p.name.as_str()).collect::<Vec<_>>()), (State::Half, vec!["LAMP"]));
}

#[test]
fn going_back_asks_about_settings_and_keeps_both_sets() {
    for (choice, after) in [(SettingsChoice::Before, "old"), (SettingsChoice::Keep, "new")] {
        let w = world(if choice == SettingsChoice::Keep { "keep" } else { "before" });
        w.lamp();
        put(&w.server.folder, "kiln/config/lamp.json", b"old");
        put(&w.server.folder, "savegame/3ad85aea", b"world");
        let id = w.updated(&["lamp"]);
        w.server.restart();
        w.check();
        assert!(!server::preview(&w.ctx(), &w.server, id).unwrap().settings_differ, "nothing to ask while they are the same");
        put(&w.server.folder, "kiln/config/lamp.json", b"new");
        assert!(server::preview(&w.ctx(), &w.server, id).unwrap().settings_differ);

        server::go_back(&w.ctx(), &w.server, id, choice, &mut NoProgress).unwrap();
        assert_eq!(w.versions(), ["lamp 1.0.0"]);
        assert_eq!(w.config("lamp.json").as_deref(), Some(after));
        let kept = w.dirs.root.join(format!("updates/servers/t.settings/{id}"));
        assert_eq!(std::fs::read(kept.join("before/lamp.json")).unwrap(), b"old");
        assert_eq!(std::fs::read(kept.join("today/lamp.json")).unwrap(), b"new");
        assert_eq!(std::fs::read(w.server.at("savegame/3ad85aea")).unwrap(), b"world");
    }
}

#[test]
fn an_update_can_be_taken_back_before_the_start_and_is_still_offered() {
    let w = world("take-back");
    w.lamp();
    for running in [true, false] {
        w.server.running.set(running);
        let id = w.updated(&["lamp"]);
        server::take_back(&w.ctx(), &w.server, id, &mut NoProgress).unwrap();
        assert_eq!(w.entry(id).state, State::TakenBack);
        assert!(w.staged().is_empty());
        assert_eq!(w.versions(), ["lamp 1.0.0"]);
    }
    w.server.running.set(true);
    let id = w.updated(&["lamp"]);
    w.server.restart();
    let e = server::take_back(&w.ctx(), &w.server, id, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "it has started with it: {e:?}");
}

#[test]
fn a_version_that_needs_a_newer_kiln_than_the_server_has_does_not_go_in() {
    let w = world("newer-kiln");
    w.seed(server_mod("lamp", "1.0.0"));
    w.release(Mod { api: "0.3", ..server_mod("lamp", "1.1.0") });
    let plan = w.plan(&["lamp"]);
    assert!(plan.groups.is_empty(), "{:?}", plan.groups);
    assert_eq!(plan.blocked[0].why, Why::NeedsNewerKiln, "{:?}", plan.blocked);
}

#[test]
fn a_server_whose_kiln_cannot_stage_says_what_to_do() {
    let w = world("old-kiln");
    w.lamp();
    w.server.running.set(true);
    w.server.old.set(true);
    let e = server::plan(&w.ctx(), &w.server, &w.wanted(&["lamp"]), &mut NoProgress).unwrap_err();
    assert_eq!(e.detail.as_ref().unwrap()["server"], "tooOld", "{e:?}");
    // stopped, it is written as any other
    w.server.running.set(false);
    w.updated(&["lamp"]);
    assert_eq!(w.versions(), ["lamp 1.1.0"]);
}

#[test]
fn a_mod_that_changes_characters_goes_in_only_on_a_yes() {
    let w = world("joins");
    w.seed(Mod { joins: true, ..server_mod("lamp", "1.0.0") });
    w.release(Mod { joins: true, ..server_mod("lamp", "1.1.0") });
    w.server.running.set(true);
    let e = w.failed(&["lamp"]);
    assert_eq!(e.code, ErrorCode::ConsentRequired, "{e:?}");
    assert_eq!(e.detail.as_ref().unwrap()["changesCharacters"][0]["id"], "lamp");
    assert!(w.staged().is_empty());

    let plan = w.plan(&["lamp"]);
    let ready = server::fetch(&w.ctx(), &w.server, &plan, None, &mut NoProgress).unwrap().ready.remove(0);
    let out = server::put(&w.ctx(), &w.server, &ready, false, true, &mut NoProgress).unwrap();
    assert!(matches!(out, Outcome::Updated(_)), "{out:?}");
    assert_eq!(w.staged(), ["lamp"]);
}

#[test]
fn a_server_elsewhere_is_asked_through_kiln_admin() {
    let mut w = world("remote");
    w.lamp();
    w.server.instance = instance(&w.server.folder, true);
    w.server.running.set(true);
    let id = w.updated(&["lamp"]);
    assert_eq!(w.staged(), ["lamp"]);
    assert!(w.check().is_empty());
    w.server.restart();
    assert_eq!(w.check(), [(id, State::Done)]);

    // the connection gone, a look says so and changes nothing
    w.release(server_mod("lamp", "1.2.0"));
    w.updated(&["lamp"]);
    w.server.silent.set(true);
    let e = server::check(&w.ctx(), &w.server).unwrap_err();
    assert_eq!(e.detail.as_ref().unwrap()["server"], "silent", "{e:?}");
}

// ------------------------------------------------------------------------------------------------ automatic

impl World {
    /// The server's switch on, the mod set to Automatic, then one pass after a check.
    fn automatic(&self, ids: &[&str]) -> kiln_manage::updates::auto::Report {
        for id in ids {
            choice::set_mod(&self.dirs, ModKind::Kiln, id, Choice::Automatic).unwrap();
        }
        self.pass(&|| false)
    }

    fn pass(&self, busy: &dyn Fn() -> bool) -> kiln_manage::updates::auto::Report {
        let statuses = self.statuses();
        let profile = server::profile_id("t");
        server::auto(&self.ctx(), &self.server, &statuses, &Pass { profile: &profile, busy, now: kiln_manage::util::now_unix() }, &mut NoProgress)
    }

    fn switch_on(&self) {
        choice::set_server(&self.dirs, "t", true).unwrap();
    }
}

#[test]
fn auto_stages_what_every_rule_allows_and_tells_once() {
    let w = world("auto");
    w.lamp();
    w.switch_on();
    w.server.running.set(true);
    let report = w.automatic(&["lamp"]);
    assert!(report.waiting.is_empty(), "{:?}", report.waiting);
    assert_eq!(report.updated.len(), 1);
    assert_eq!(w.staged(), ["lamp"]);
    let news = server::untold(&w.dirs, &w.server.instance).unwrap();
    assert_eq!((news.len(), news[0].automatic, news[0].id), (1, true, report.updated[0].history));
    server::told(&w.dirs, &w.server.instance, &[news[0].id]).unwrap();
    assert!(server::untold(&w.dirs, &w.server.instance).unwrap().is_empty());
}

#[test]
fn auto_writes_a_stopped_server() {
    let w = world("auto-stopped");
    w.lamp();
    w.switch_on();
    assert_eq!(w.automatic(&["lamp"]).updated.len(), 1);
    assert_eq!(w.versions(), ["lamp 1.1.0"]);
}

#[test]
fn auto_is_off_until_the_servers_own_switch_is_on() {
    let w = world("auto-off");
    w.lamp();
    choice::set_automatic(&w.dirs, true).unwrap();
    assert!(w.automatic(&["lamp"]).updated.is_empty());
    assert_eq!(w.versions(), ["lamp 1.0.0"]);
}

#[test]
fn auto_leaves_a_mod_the_player_did_not_set_to_automatic() {
    let w = world("auto-ask");
    w.lamp();
    w.switch_on();
    assert!(w.pass(&|| false).updated.is_empty());
    assert_eq!(w.versions(), ["lamp 1.0.0"]);
}

#[test]
fn auto_never_runs_for_a_server_elsewhere() {
    let mut w = world("auto-remote");
    w.lamp();
    w.switch_on();
    w.server.instance = instance(&w.server.folder, true);
    w.server.running.set(true);
    assert!(w.automatic(&["lamp"]).updated.is_empty());
    assert!(w.staged().is_empty());
}

#[test]
fn auto_never_puts_in_a_mod_its_players_need_too() {
    let w = world("auto-shared");
    w.seed(Mod { side: "both", ..server_mod("lamp", "1.0.0") });
    w.release(Mod { side: "both", ..server_mod("lamp", "1.1.0") });
    w.switch_on();
    choice::set_shared_too(&w.dirs, true).unwrap();
    let report = w.automatic(&["lamp"]);
    assert!(report.updated.is_empty());
    assert!(report.waiting[0].rules.contains(&Rule::SharedWithServer), "{:?}", report.waiting);
    assert_eq!(server::waiting_automatic(&w.dirs, &w.server.instance).unwrap(), report.waiting);
}

#[test]
fn auto_stays_out_while_something_else_goes_on() {
    let w = world("auto-busy");
    w.lamp();
    w.switch_on();
    choice::set_mod(&w.dirs, ModKind::Kiln, "lamp", Choice::Automatic).unwrap();
    assert!(w.pass(&|| true).updated.is_empty());

    // an update by hand of this server is going on
    let lock = w.dirs.root.join("updates/servers");
    std::fs::create_dir_all(&lock).unwrap();
    let held = std::fs::File::create(lock.join("t.lock")).unwrap();
    held.try_lock().unwrap();
    assert!(w.pass(&|| false).updated.is_empty());
    assert_eq!(w.versions(), ["lamp 1.0.0"]);
    drop(held);
    assert_eq!(w.pass(&|| false).updated.len(), 1);
}

#[test]
fn auto_waits_for_a_yes_about_characters() {
    let w = world("auto-joins");
    w.seed(Mod { joins: true, ..server_mod("lamp", "1.0.0") });
    w.release(Mod { joins: true, ..server_mod("lamp", "1.1.0") });
    w.switch_on();
    let report = w.automatic(&["lamp"]);
    assert!(report.updated.is_empty());
    assert_eq!(report.waiting[0].blocked, Some(Why::AsksFirst), "{:?}", report.waiting);
}

#[test]
fn auto_does_not_put_back_in_what_was_taken_back() {
    let w = world("auto-taken-back");
    w.lamp();
    w.switch_on();
    w.server.running.set(true);
    let id = w.automatic(&["lamp"]).updated[0].history;
    server::take_back(&w.ctx(), &w.server, id, &mut NoProgress).unwrap();
    let report = w.pass(&|| false);
    assert!(report.updated.is_empty(), "{report:?}");
    assert_eq!(report.waiting[0].blocked, Some(Why::Undone), "{:?}", report.waiting);
}

#[test]
fn auto_waits_for_a_stop_when_the_servers_kiln_cannot_stage() {
    let w = world("auto-old");
    w.lamp();
    w.switch_on();
    w.server.running.set(true);
    w.server.old.set(true);
    let report = w.automatic(&["lamp"]);
    assert_eq!(report.waiting[0].blocked, Some(Why::NeedsStop), "{report:?}");
}
