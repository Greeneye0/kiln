use super::*;
use crate::server::instance::windows_instance;

struct Quiet;
impl Progress for Quiet {
    fn report(&mut self, _: Option<f32>, _: &str) {}
}

/// A scratch folder with one server in it, `lab`, the way a used one looks.
struct Fx(PathBuf);

impl Drop for Fx {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn put(root: &Path, rel: &str, bytes: impl AsRef<[u8]>) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, bytes).unwrap();
}

/// A whole world file with one empty-named block, as the game lays it out (docs/re/saves.md).
fn world(revision: u32) -> Vec<u8> {
    let mut f = vec![0u8; 0x30];
    f[..4].copy_from_slice(b"SV2C");
    f[0x0C..0x1C].copy_from_slice(&[7; 16]);
    f[0x1C..0x20].copy_from_slice(&revision.to_le_bytes());
    f.extend([9u8; 16]);
    let at = f.len();
    let mut entry = Vec::new();
    for v in [20u32, 1, 0x30, 16, 0] {
        entry.extend(v.to_le_bytes());
    }
    entry.push(b'x');
    f.extend(entry);
    let size = f.len() as u32;
    f[0x08..0x0C].copy_from_slice(&size.to_le_bytes());
    f[0x28..0x2C].copy_from_slice(&((at - 0x28) as u32).to_le_bytes());
    f[0x2C..0x30].copy_from_slice(&1u32.to_le_bytes());
    f
}

impl Fx {
    fn new() -> Fx {
        let root = std::fs::canonicalize(std::env::temp_dir()).unwrap().join(format!("kiln-duplicate-{}", crate::util::uuid_v4().unwrap()));
        let lab = root.join("lab");
        put(&lab, super::super::game::EXE, vec![1u8; 70_000]);
        put(&lab, "enshrouded_server.kfc", vec![2u8; 9_000]);
        put(&lab, "enshrouded_server.log", "a run");
        put(&lab, "steamapps/appmanifest_2278520.acf", "app");
        put(&lab, "dinput8.dll", "proxy");
        let config = super::super::game::default_config("Lab", 27100).unwrap()
            .replace("\"saveDirectory\": \"./savegame\"", &format!("\"saveDirectory\": {}", serde_json::to_string(&lab.join("savegame").display().to_string()).unwrap()))
            .replace("\"slotCount\": 16", "// six of us\n\t\"slotCount\": 6");
        put(&lab, "enshrouded_server.json", config);
        put(&lab, "savegame/world0.ksd", world(18));
        put(&lab, "kiln/kiln-core.dll", "core");
        put(&lab, "kiln/.install.json", r#"{"format":1,"installId":"11111111-2222-8333-8444-555555555555","files":[]}"#);
        put(&lab, "kiln/kiln.json", "{ \"server\": { \"policy\": \"any\" } }");
        put(&lab, "kiln/mods/isle-icons/kiln.mod.json", r#"{"id":"isle-icons"}"#);
        put(&lab, "kiln/disabled/kiln/off/kiln.mod.json", "{}");
        put(&lab, "kiln/config/isle-icons.json", format!("{{\n  // mine\n  \"size\": 3,\n  \"webhook\": \"https://discord.com/api/webhooks/1/abc\",\n  \"botToken\": \"s3cr3t\",\n  \"admins\": [\"76561198000000001\"],\n  \"icons\": {}\n}}\n",
            serde_json::to_string(&lab.join("icons").display().to_string()).unwrap()));
        put(&lab, "kiln/config/chat.ini", "size = 4\npassword = \"hunter2\"\r\nlimit = 9\n");
        put(&lab, "kiln/config/network.json", r#"{ "serverId": "srv-aaaabbbbcccc", "port": 0 }"#);
        for f in ["kiln/data/kiln-admin/admin-token", "kiln/data/kiln-admin/config.json", "kiln/data/kiln-network/server-id", "kiln/data/kiln-network/server-ui-key",
            "kiln/data/kilnwarden/accounts.json", "kiln/data/kiln-webadmin/sessions.json", "kiln/data/bank/api-token.txt"] {
            put(&lab, f, "FIRST-SERVERS-SECRET");
        }
        put(&lab, "kiln/data/kiln-admin/supervisor.json", r#"{"format":1}"#);
        put(&lab, "kiln/data/worlds/w1/items.json", "{}");
        put(&lab, "kiln/data/bank/chests.json", r#"{"chests":3,"apiKey":"FIRST-SERVERS-SECRET"}"#);
        for f in ["kiln/state/boot.json", "kiln/logs/kiln.log", "kiln/backups/b/backup.json", "kiln/staged/x", "kiln/control/key.pem"] {
            put(&lab, f, "a run's");
        }
        Fx(root)
    }

    fn lab(&self) -> ServerInstance {
        windows_instance("lab", "Lab", &self.0.join("lab"))
    }

    fn spec(&self, with_world: bool) -> DuplicateSpec {
        DuplicateSpec { from: "lab".into(), id: "lab-copy".into(), name: "Lab (tests)".into(), dir: self.0.join("lab-copy"), port: 27300 + (std::process::id() % 800) as u16 * 2 + 1, with_world }
    }

    fn run(&self, spec: &DuplicateSpec) -> Result<Duplicated> {
        let src = self.lab();
        build(&src, std::slice::from_ref(&src), spec, &mut || Ok(windows_instance(&spec.id, spec.name.trim(), &spec.dir)), &mut Quiet)
    }

    /// Every file under `rel` with its bytes and time.
    fn tree(&self, rel: &str) -> BTreeMap<String, (Vec<u8>, SystemTime)> {
        let mut f = Found::default();
        walk(&self.0.join(rel), Path::new(""), &|_| false, &mut Vec::new(), &mut f).unwrap();
        f.items.iter().map(|i| (slashed(&i.rel), (std::fs::read(&i.from).unwrap(), std::fs::metadata(&i.from).unwrap().modified().unwrap()))).collect()
    }

    fn names(&self) -> Vec<String> {
        let mut v: Vec<String> = std::fs::read_dir(&self.0).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned()).collect();
        v.sort();
        v
    }
}

#[test]
fn a_copy_has_the_files_mods_and_settings_and_none_of_the_first_servers_logins() {
    let fx = Fx::new();
    let before = fx.tree("lab");
    let spec = fx.spec(false);
    let done = fx.run(&spec).unwrap();
    assert_eq!(fx.tree("lab"), before, "the first server is only read");
    assert_eq!(fx.names(), ["lab", "lab-copy"]);

    let copy = fx.tree("lab-copy");
    let names: Vec<&str> = copy.keys().map(String::as_str).collect();
    assert_eq!(names, ["dinput8.dll", "enshrouded_server.exe", "enshrouded_server.json", "enshrouded_server.kfc", "kiln/.install.json", "kiln/config/chat.ini",
        "kiln/config/isle-icons.json", "kiln/config/network.json", "kiln/data/kiln-admin/supervisor.json", "kiln/disabled/kiln/off/kiln.mod.json", "kiln/kiln-core.dll",
        "kiln/kiln.json", "kiln/mods/isle-icons/kiln.mod.json", "steamapps/appmanifest_2278520.acf"]);
    for same in ["enshrouded_server.exe", "kiln/kiln.json", "kiln/mods/isle-icons/kiln.mod.json"] {
        assert_eq!(copy[same], before[same], "{same}: bytes and time");
    }
    let all: Vec<u8> = copy.values().flat_map(|(b, _)| b.clone()).collect();
    let all = String::from_utf8_lossy(&all);
    for secret in ["FIRST-SERVERS-SECRET", "s3cr3t", "hunter2", "discord.com", "srv-aaaabbbbcccc", "11111111-2222"] {
        assert!(!all.contains(secret), "{secret} is in the copy");
    }

    let text = |rel: &str| String::from_utf8(copy[rel].0.clone()).unwrap();
    let icons = text("kiln/config/isle-icons.json");
    assert!(icons.contains("// mine") && icons.contains("\"size\": 3") && icons.contains("76561198000000001") && icons.contains("\"botToken\": \"\""), "{icons}");
    assert_eq!(crate::jsonc::parse(&icons).unwrap()["icons"], fx.0.join("lab-copy").join("icons").display().to_string());
    assert_eq!(text("kiln/config/chat.ini"), "size = 4\npassword = \"\"\r\nlimit = 9\n");
    assert_eq!(crate::jsonc::parse(&text("kiln/config/network.json")).unwrap(), serde_json::json!({ "port": 0 }));
    assert_eq!(done.left_out, ["kiln/config/chat.ini password", "kiln/config/isle-icons.json webhook", "kiln/config/isle-icons.json botToken", "kiln/config/network.json serverId"]);

    let config = super::super::game::parse_config(&text("enshrouded_server.json")).unwrap();
    assert_eq!((config.name.as_str(), config.query_port, config.save_dir.as_str(), config.slot_count), ("Lab (tests)", spec.port, "./savegame", Some(6)));
    assert!(text("enshrouded_server.json").contains("// six of us"));
    assert_eq!(done.new_passwords, ["Admin", "Friend", "Guest", "Visitor"]);
    let passwords = |t: &str| crate::jsonc::parse(t).unwrap()["userGroups"].as_array().unwrap().iter().map(|g| g["password"].as_str().unwrap().to_string()).collect::<Vec<_>>();
    let (old, new) = (passwords(std::str::from_utf8(&before["enshrouded_server.json"].0).unwrap()), passwords(&text("enshrouded_server.json")));
    assert!(new.iter().all(|p| p.len() == 16 && !old.contains(p)));
    assert_eq!(crate::game::install_id_for(&spec.dir), crate::game::path_install_id(&spec.dir));
    assert!(!done.world && done.server.dir.as_deref() == Some(&*spec.dir));
}

#[test]
fn the_world_comes_along_when_asked_with_what_mods_keep_about_it_but_no_token() {
    let fx = Fx::new();
    let done = fx.run(&fx.spec(true)).unwrap();
    let copy = fx.tree("lab-copy");
    assert_eq!(copy["savegame/world0.ksd"].0, world(18));
    assert!(copy.contains_key("kiln/data/worlds/w1/items.json"));
    assert_eq!(copy["kiln/data/bank/chests.json"].0, br#"{"chests":3,"apiKey":""}"#);
    let data: Vec<&String> = copy.keys().filter(|k| k.starts_with("kiln/data")).collect();
    assert_eq!(data, ["kiln/data/bank/chests.json", "kiln/data/kiln-admin/supervisor.json", "kiln/data/worlds/w1/items.json"]);
    for hold in ["kiln/data/kiln-admin", "kiln/data/kiln-network", "kiln/data/kilnwarden", "kiln/data/kiln-webadmin", "kiln/data/bank/api-token.txt"] {
        assert!(done.left_out.iter().any(|x| x == hold), "{hold} is named: {:?}", done.left_out);
    }
    assert!(done.world);
}

#[test]
fn a_save_in_the_middle_of_being_written_is_waited_for_and_never_half_copied() {
    let fx = Fx::new();
    let file = fx.0.join("lab/savegame/world0.ksd");
    // the game writes a world in place, from its start: half of it is there
    std::fs::write(&file, &world(19)[..70]).unwrap();
    let f = file.clone();
    let game = std::thread::spawn(move || {
        std::thread::sleep(PAUSE * 3);
        std::fs::write(&f, world(19)).unwrap();
    });
    fx.run(&fx.spec(true)).unwrap();
    game.join().unwrap();
    assert_eq!(fx.tree("lab-copy")["savegame/world0.ksd"].0, world(19));

    // it never gets whole: no server, nothing left, the first as it was
    let mut spec = fx.spec(true);
    (spec.id, spec.dir) = ("second".into(), fx.0.join("deep/er/second"));
    std::fs::write(&file, &world(20)[..70]).unwrap();
    let e = fx.run(&spec).unwrap_err();
    assert_eq!(e.code, ErrorCode::Conflict, "{}", e.message);
    assert_eq!(fx.names(), ["lab", "lab-copy"]);
}

#[test]
fn whatever_stops_it_leaves_no_half_server() {
    struct Stop(u32);
    impl Progress for Stop {
        fn report(&mut self, _: Option<f32>, _: &str) {
            self.0 = self.0.saturating_sub(1);
        }
        fn canceled(&self) -> bool {
            self.0 == 0
        }
    }
    let fx = Fx::new();
    let before = fx.tree("lab");
    let (src, spec) = (fx.lab(), fx.spec(true));
    for after in [1, 3, 8, 14] {
        let mut listed = false;
        let e = build(&src, &[], &spec, &mut || { listed = true; Ok(fx.lab()) }, &mut Stop(after)).unwrap_err();
        assert!(e.code == ErrorCode::Canceled && !listed, "stopped after {after}: {}", e.message);
        assert_eq!(fx.names(), ["lab"]);
    }
    // the last step, the list, fails: the folder in its place goes too
    let e = build(&src, &[], &spec, &mut || Err(Error::new(ErrorCode::Io, "no room for the record")), &mut Quiet).unwrap_err();
    assert_eq!(e.message, "no room for the record");
    assert_eq!(fx.names(), ["lab"]);
    assert_eq!(fx.tree("lab"), before);
}

#[test]
fn taken_ids_ports_and_folders_are_refused_before_anything_is_written() {
    let fx = Fx::new();
    let src = fx.lab();
    let try_with = |change: &dyn Fn(&mut DuplicateSpec)| {
        let mut spec = fx.spec(false);
        change(&mut spec);
        let e = build(&src, std::slice::from_ref(&src), &spec, &mut || unreachable!(), &mut Quiet).unwrap_err();
        assert_eq!(fx.names(), ["lab"], "{}", e.message);
        e.code
    };
    assert_eq!(try_with(&|s| s.id = "lab".into()), ErrorCode::AlreadyExists);
    assert_eq!(try_with(&|s| s.id = "Not An Id".into()), ErrorCode::InvalidArgument);
    assert_eq!(try_with(&|s| s.port = 27100), ErrorCode::AlreadyExists);
    assert_eq!(try_with(&|s| s.port = 80), ErrorCode::InvalidArgument);
    assert_eq!(try_with(&|s| s.name = " ".into()), ErrorCode::InvalidArgument);
    assert_eq!(try_with(&|s| s.dir = fx.0.join("lab")), ErrorCode::AlreadyExists);
    assert_eq!(try_with(&|s| s.dir = fx.0.join("lab/copy")), ErrorCode::InvalidArgument);
    let socket = std::net::UdpSocket::bind("0.0.0.0:0").unwrap();
    let used = socket.local_addr().unwrap().port();
    assert_eq!(try_with(&|s| s.port = used), ErrorCode::AlreadyExists);
    // a server without a world has none to copy
    std::fs::remove_file(fx.0.join("lab/savegame/world0.ksd")).unwrap();
    assert_eq!(try_with(&|s| s.with_world = true), ErrorCode::NotFound);
    // backups of an earlier server of that folder's name stay its own
    put(&fx.0, "lab-copy.backups/old.tar.gz", "x");
    let e = build(&src, &[], &fx.spec(false), &mut || unreachable!(), &mut Quiet).unwrap_err();
    assert_eq!((e.code, fx.names()), (ErrorCode::AlreadyExists, vec!["lab".to_string(), "lab-copy.backups".into()]));
}

#[test]
fn the_plan_names_free_things_and_what_it_takes() {
    let fx = Fx::new();
    let src = fx.lab();
    let p = plan(&src, std::slice::from_ref(&src)).unwrap();
    assert_eq!((p.id.as_str(), p.dir.as_path()), ("lab-copy", &*fx.0.join("lab-copy")));
    assert!(p.port >= 15637 && p.port != src.query_port && p.bytes > 79_000 && p.world_bytes > 0 && !p.running);
    std::fs::create_dir(fx.0.join("lab-copy")).unwrap();
    assert_eq!(plan(&src, std::slice::from_ref(&src)).unwrap().id, "lab-copy-2");
    let mut remote = src.clone();
    remote.dir = None;
    assert_eq!(plan(&remote, &[]).unwrap_err().code, ErrorCode::Unsupported);
}

#[test]
fn paths_move_only_when_they_are_the_first_servers() {
    let m = Move(vec![("/srv/lab".into(), "/srv/new".into())]);
    assert_eq!(m.apply("/srv/lab/icons;/srv/lab-2/x").as_deref(), Some("/srv/new/icons;/srv/lab-2/x"));
    assert_eq!(m.apply("/srv/lab").as_deref(), Some("/srv/new"));
    assert_eq!(m.apply("/srv/laboratory"), None);
}

#[cfg(unix)]
#[test]
fn a_linked_folder_is_copied_not_linked() {
    let fx = Fx::new();
    put(&fx.0, "elsewhere/kiln.mod.json", "{}");
    std::os::unix::fs::symlink(fx.0.join("elsewhere"), fx.0.join("lab/kiln/mods/linked")).unwrap();
    std::os::unix::fs::symlink(fx.0.join("lab"), fx.0.join("lab/kiln/mods/round")).unwrap();
    fx.run(&fx.spec(false)).unwrap();
    let there = fx.0.join("lab-copy/kiln/mods/linked");
    assert!(there.join("kiln.mod.json").is_file() && !std::fs::symlink_metadata(&there).unwrap().is_symlink());
    assert!(!fx.0.join("lab-copy/kiln/mods/round/enshrouded_server.exe").exists());
}
