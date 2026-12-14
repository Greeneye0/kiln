//! A real host backend behind the real port: the Docker backend over a fake manager socket, through HTTPS ops.

use super::*;
use crate::control::server::host::Host;
use crate::control::server::host::docker::{Docker, DockerPaths};
use tokio::io::AsyncBufReadExt;

struct HostFixture {
    dir: PathBuf,
    srv: ServerHandle,
    owner_pw: String,
    seen: Arc<Mutex<Vec<Value>>>,
    paths: DockerPaths,
    _manager: tokio::task::JoinHandle<()>,
}

impl Drop for HostFixture {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.paths.state);
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

const SETTINGS: &str = r#"{
	"name": "Test Isle",
	"saveDirectory": "./savegame",
	"logDirectory": "./logs",
	"ip": "0.0.0.0",
	"queryPort": 15637,
	"slotCount": 16,
	"gameSettingsPreset": "Default",
	"userGroups": [
		{
			"name": "Admin",
			"password": "throwaway-group-pw",
			"canKickBan": true,
			"canAccessInventories": true,
			"canEditBase": true,
			"canExtendBase": true,
			"reservedSlots": 0
		}
	]
}
"#;

async fn docker_fixture(tag: &str) -> HostFixture {
    let dir = temp(tag);
    let mut paths = DockerPaths::under(&dir.join("data"));
    // short: a Unix socket's path has at most 107 bytes
    paths.state = PathBuf::from(format!("/tmp/kch-{}-{}", std::process::id(), proto::hex(&crate::control::scram::random::<4>().unwrap())));
    for d in [&paths.server, &paths.backups, &paths.config, &paths.state] {
        std::fs::create_dir_all(d).unwrap();
    }
    std::fs::write(paths.server.join("enshrouded_server.json"), SETTINGS).unwrap();
    std::fs::create_dir_all(paths.server.join("logs")).unwrap();
    std::fs::write(paths.server.join("logs/enshrouded_server.log"), "one\ntwo\nthree\n").unwrap();
    std::fs::create_dir_all(paths.server.join("kiln/config/sub")).unwrap();
    std::fs::write(paths.server.join("kiln/config/network.json"), "{\"a\": 1}\n").unwrap();
    std::fs::write(paths.server.join("kiln/config/sub/deep.json"), "{}\n").unwrap();
    // the manager
    let seen: Arc<Mutex<Vec<Value>>> = Arc::new(Mutex::new(Vec::new()));
    let l = tokio::net::UnixListener::bind(paths.socket()).unwrap();
    let s2 = seen.clone();
    let manager = tokio::spawn(async move {
        while let Ok((c, _)) = l.accept().await {
            let seen = s2.clone();
            tokio::spawn(async move {
                let (r, mut w) = c.into_split();
                let mut line = String::new();
                if tokio::io::BufReader::new(r).read_line(&mut line).await.unwrap_or(0) == 0 {
                    return;
                }
                let req: Value = serde_json::from_str(&line).unwrap();
                seen.lock().unwrap().push(req.clone());
                let a = match req["cmd"].as_str().unwrap_or("") {
                    "state" => json!({"ok": true, "state": "stopped", "held": false}),
                    "settings_locks" => json!({"ok": true, "mode": "merge", "locked": ["name"]}),
                    "config_owner" if req["file"] == "kiln/config/sub/deep.json" => json!({"ok": true, "origin": "config", "src": "/data/config/deep.json", "srcRel": "deep.json", "writable": false, "why": "host-folder-read-only"}),
                    "config_owner" => json!({"ok": true, "origin": "server", "writable": true}),
                    // lane C: a put over a unit placed in the server folder by hand is the daemon's to do
                    "mods_change" if req["action"] == "put" && req["name"] == "by-hand.dll" => {
                        json!({"ok": false, "why": "server", "dest": "by-hand.dll", "error": "by-hand.dll is in the server folder"})
                    }
                    "mods_change" => json!({"ok": true, "changed": true, "synced": true}),
                    _ => json!({"ok": true}),
                };
                let mut out = serde_json::to_vec(&a).unwrap();
                out.push(b'\n');
                let _ = w.write_all(&out).await;
            });
        }
    });
    let backend = Arc::new(Docker::new(paths.clone()));
    let host = Host::new(backend, None, Duration::from_millis(50));
    let mut cfg = Config::new(&dir.join("state"), "127.0.0.1:0".parse().unwrap());
    cfg.password_file = Some(dir.join("control-password.txt"));
    let init = init_state(&cfg, None).unwrap();
    let srv = Server::bind(cfg, host, None).await.unwrap().spawn();
    HostFixture { dir, srv, owner_pw: init.generated_password.unwrap(), seen, paths, _manager: manager }
}

/// The task an op answered (`{task}`), once it is no longer running (at most 10 s).
async fn task_end(c: &mut Client, bearer: &str, started: &Value) -> Value {
    let id = started["task"].as_str().unwrap_or_else(|| panic!("no task: {started:?}")).to_string();
    let mut t = Value::Null;
    for _ in 0..200 {
        t = c.op(bearer, "host.task_get", json!({"id": id})).await.json()["data"].clone();
        if t["state"] != "running" {
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    t
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn docker_host_through_the_port() {
    let f = docker_fixture("docker").await;
    let addr = f.srv.addr;
    let owner = login(addr, "owner", &f.owner_pw).await.unwrap().session;
    let v = crate::control::scram::new_verifier("throwaway-viewer").unwrap();
    let mut c = connect(addr).await.unwrap();
    assert_eq!(c.op(&owner, "host.user_add", json!({"name": "vic", "role": "viewer", "verifier": v})).await.status, 200);
    let viewer = login(addr, "vic", "throwaway-viewer").await.unwrap().session;

    // status: the backend's kind and the state the manager reports
    tokio::time::sleep(Duration::from_millis(150)).await;
    let st = c.op(&viewer, "host.status", json!({})).await.json()["data"].clone();
    assert_eq!((st["kind"].as_str(), st["state"].as_str(), st["game"]["up"].as_bool()), (Some("docker"), Some("stopped"), Some(false)), "{st}");
    assert_eq!(st["control"]["role"], "viewer");

    // settings: a viewer never sees a group's password; a locked key is refused; a change keeps the file's layout
    let s = c.op(&viewer, "host.settings_get", json!({})).await.json()["data"].clone();
    assert_eq!(s["settings"]["userGroups"][0]["password"], "<secret>");
    assert_eq!(s["locked"], json!(["name"]));
    let s = c.op(&owner, "host.settings_get", json!({})).await.json()["data"].clone();
    assert_eq!(s["settings"]["userGroups"][0]["password"], "throwaway-group-pw");
    let r = c.op(&owner, "host.settings_set", json!({"path": "name", "value": "Other"})).await;
    assert_eq!((r.status, r.json()["code"].as_str()), (409, Some("refused")), "{:?}", r.json());
    let r = c.op(&owner, "host.settings_set", json!({"path": "slotCount", "value": 8})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    let text = std::fs::read_to_string(f.paths.server.join("enshrouded_server.json")).unwrap();
    assert!(text.contains("\"slotCount\": 8"), "{text}");
    assert_eq!(text.replace("\"slotCount\": 8", "\"slotCount\": 16"), SETTINGS, "every other byte stays");
    assert_eq!(c.op(&viewer, "host.settings_set", json!({"path": "slotCount", "value": 4})).await.status, 403);

    // kiln/config: listed with their owners; a read-only source refuses; a write goes through the jail
    let files = c.op(&owner, "host.config_files", json!({})).await.json()["data"].clone();
    let names: Vec<&str> = files["files"].as_array().unwrap().iter().map(|x| x["file"].as_str().unwrap()).collect();
    assert_eq!(names, vec!["network.json", "sub/deep.json"]);
    assert_eq!(files["files"][1]["changeable"], false);
    let g = c.op(&owner, "host.config_get", json!({"file": "network.json"})).await.json()["data"].clone();
    assert_eq!(g["text"], "{\"a\": 1}\n");
    let r = c.op(&owner, "host.config_put", json!({"file": "network.json", "text": "{\"a\": 2}\n"})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    assert_eq!(std::fs::read_to_string(f.paths.server.join("kiln/config/network.json")).unwrap(), "{\"a\": 2}\n");
    let r = c.op(&owner, "host.config_put", json!({"file": "sub/deep.json", "text": "{}"})).await;
    assert_eq!(r.json()["detail"]["why"], "host-folder-read-only");
    assert_eq!(c.op(&owner, "host.config_get", json!({"file": "../../enshrouded_server.json"})).await.status, 400);

    // logs: the last lines; a viewer may not read the manager's
    let l = c.op(&viewer, "host.logs", json!({"file": "game", "lines": 2})).await.json()["data"].clone();
    assert_eq!(l["lines"], json!(["two", "three"]));
    assert_eq!(c.op(&viewer, "host.logs", json!({"file": "manager"})).await.status, 403);

    // a task: start answers at once, then ends; the manager heard who asked
    let t = c.op(&owner, "host.start", json!({})).await.json()["data"].clone();
    let id = t["task"].as_str().unwrap().to_string();
    let mut done = Value::Null;
    for _ in 0..100 {
        done = c.op(&viewer, "host.task_get", json!({"id": id})).await.json()["data"].clone();
        if done["state"] != "running" {
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    assert_eq!(done["state"], "done", "{done:?}");
    assert_eq!(done["by"], "owner (control port)");
    assert!(f.seen.lock().unwrap().iter().any(|r| r["cmd"] == "start" && r["by"] == "owner (control port)"));
    assert_eq!(c.op(&viewer, "host.tasks", json!({})).await.json()["data"]["tasks"].as_array().unwrap().len(), 1);

    // a backup import: a real .tar.gz, checked, then listed with its manifest
    let src = f.dir.join("src");
    std::fs::create_dir_all(src.join("savegame")).unwrap();
    std::fs::write(src.join("savegame/world"), b"w").unwrap();
    let tgz = f.dir.join("b.tar.gz");
    let ok = std::process::Command::new("tar").arg("-czf").arg(&tgz).arg("-C").arg(&src).arg("savegame").status().unwrap();
    assert!(ok.success());
    let data = std::fs::read(&tgz).unwrap();
    let sha = crate::hash::sha256_hex(&data);
    let up = c.send("PUT", proto::path::UPLOAD, &[("Authorization", format!("Bearer {owner}")), ("Kiln-Sha256", sha)], &data).await.json();
    let r = c.op(&owner, "host.backup_import", json!({"upload": up["upload"]})).await;
    assert_eq!(r.status, 200, "{:?}", r.json());
    assert_eq!(r.json()["data"]["backup"]["paths"], json!(["savegame"]));
    let b = c.op(&viewer, "host.backups", json!({})).await.json()["data"].clone();
    assert_eq!(b["backups"][0]["reason"], "import");
    // a non-archive upload is refused
    let junk = b"not an archive".to_vec();
    let up = c.send("PUT", proto::path::UPLOAD, &[("Authorization", format!("Bearer {owner}")), ("Kiln-Sha256", crate::hash::sha256_hex(&junk))], &junk).await.json();
    assert_eq!(c.op(&owner, "host.backup_import", json!({"upload": up["upload"]})).await.status, 400);

    // mods_add: the manager gets the staged upload's absolute path, and the staged file is gone after its answer
    let bytes = b"a mod".to_vec();
    let up = c.send("PUT", proto::path::UPLOAD, &[("Authorization", format!("Bearer {owner}")), ("Kiln-Sha256", crate::hash::sha256_hex(&bytes))], &bytes).await.json();
    assert_eq!(c.op(&owner, "host.mods_add", json!({"upload": up["upload"], "name": "../x.kiln"})).await.status, 400);
    let up = c.send("PUT", proto::path::UPLOAD, &[("Authorization", format!("Bearer {owner}")), ("Kiln-Sha256", crate::hash::sha256_hex(&bytes))], &bytes).await.json();
    let t = c.op(&owner, "host.mods_add", json!({"upload": up["upload"], "name": "new.kiln"})).await.json()["data"].clone();
    let t = task_end(&mut c, &viewer, &t).await;
    assert_eq!(t["state"], "done", "{t:?}");
    let put = f.seen.lock().unwrap().iter().rfind(|r| r["action"] == "put").cloned().unwrap();
    assert_eq!((put["name"].as_str(), put["by"].as_str()), (Some("new.kiln"), Some("owner (control port)")));
    let staged = PathBuf::from(put["upload"].as_str().unwrap());
    assert!(staged.is_absolute() && !staged.exists(), "{staged:?}");
    // a `server` refusal: replaced in place by the daemon's local add, never answered as the manager's refusal
    let up = c.send("PUT", proto::path::UPLOAD, &[("Authorization", format!("Bearer {owner}")), ("Kiln-Sha256", crate::hash::sha256_hex(&bytes))], &bytes).await.json();
    let t = c.op(&owner, "host.mods_add", json!({"upload": up["upload"], "name": "by-hand.dll"})).await.json()["data"].clone();
    let t = task_end(&mut c, &viewer, &t).await;
    assert_ne!(t["state"], "running");
    assert_ne!(t["error"]["detail"]["why"], "server", "{t:?}");
    let puts = f.seen.lock().unwrap().iter().filter(|r| r["action"] == "put" && r["name"] == "by-hand.dll").count();
    assert_eq!(puts, 1, "the manager was asked once");
    let left: Vec<_> = std::fs::read_dir(staged.parent().unwrap()).unwrap().flatten().map(|e| e.file_name()).collect();
    assert!(left.is_empty(), "staged uploads and .add folders are gone: {left:?}");
}
