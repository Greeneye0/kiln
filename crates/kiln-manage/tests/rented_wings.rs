//! Kiln's SFTP client against a small SFTP server inside this test (127.0.0.1, SSH and all, a folder on disk) that
//! answers as Pterodactyl's wings does (github.com/pterodactyl/wings `sftp/handler.go` on `pkg/sftp`'s request server),
//! where that differs from OpenSSH:
//! - a listing that fails is the general failure, also for a folder that isn't there (only a stat says "no such file");
//! - opening a file to write empties it, whatever the client asked for;
//! - mkdir makes the missing folders above too and takes a folder that is there; a removal takes what is in a folder
//!   and takes a name that isn't there.
//!
//! [`Host::Openssh`] answers as OpenSSH's sftp-server does in those places. The client side is the launcher's own:
//! `ops::open`, `ops::status_at`, `ops::plan_at`, `kiln::plan_at` and `kiln::apply_at`.
use kiln_manage::bundle::{self, CreateOptions};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::rented::mirror::Layout;
use kiln_manage::rented::ops::{self, Request};
use kiln_manage::rented::path::RPath;
use kiln_manage::rented::sftp::Sftp;
use kiln_manage::rented::transport::{Kind, Session, Transport};
use kiln_manage::rented::{kiln, Auth, Pin, PinKind, Protocol, RentedSpec, Secret};
use kiln_manage::task::NoProgress;
use kiln_manage::ErrorCode;
use russh::keys::{Algorithm, HashAlg, PrivateKey};
use russh::server::{Auth as SshAuth, ChannelOpenHandle, Msg};
use russh::{Channel, ChannelId};
use russh_sftp::protocol::{Attrs, Data, File, FileAttributes, Handle, Name, OpenFlags, Status, StatusCode};
use russh_sftp::server::StatusReply;
use std::collections::{BTreeSet, HashMap};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::Duration;

#[derive(Clone, Copy, PartialEq, Default)]
enum Host {
    #[default]
    Wings,
    Openssh,
}

/// How the server behaves (set while it runs) and what it was asked.
#[derive(Default)]
struct World {
    host: Host,
    /// Folders that are there and whose listing fails with the general failure.
    shut: BTreeSet<String>,
    /// Folders whose listing is refused (permission denied).
    locked: BTreeSet<String>,
    /// Paths whose stat fails with the general failure.
    no_stat: BTreeSet<String>,
    /// Once: the file whose path ends like this takes only this many bytes, then nothing more on that handle.
    cut: Option<(&'static str, u64)>,
    /// "opendir /x", "stat /x", "open /x", and "wrote /x from N" (the first write of a handle).
    log: Vec<String>,
}

enum Open {
    Dir(Option<Vec<File>>),
    File { path: String, file: std::fs::File, written: bool, broken: bool },
}

struct Files {
    root: PathBuf,
    world: Arc<Mutex<World>>,
    open: HashMap<String, Open>,
    next: u32,
}

impl Files {
    fn real(&self, path: &str) -> PathBuf {
        self.root.join(path.trim_start_matches('/'))
    }
    fn handle(&mut self, id: u32, open: Open) -> Handle {
        self.next += 1;
        let handle = self.next.to_string();
        self.open.insert(handle.clone(), open);
        Handle { id, handle }
    }
    fn note(&self, what: String) {
        self.world.lock().unwrap().log.push(what);
    }
    fn attrs(&self, id: u32, path: &str) -> Result<Attrs, StatusReply> {
        self.note(format!("stat {path}"));
        if self.world.lock().unwrap().no_stat.contains(path) {
            return Err(failure());
        }
        match std::fs::symlink_metadata(self.real(path)) {
            Ok(m) => Ok(Attrs { id, attrs: FileAttributes::from(&m) }),
            Err(_) => Err(no_such_file()),
        }
    }
}

fn failure() -> StatusReply {
    StatusCode::Failure.with_message("failure")
}
fn no_such_file() -> StatusReply {
    StatusCode::NoSuchFile.with_message("no such file")
}
fn ok(id: u32) -> Status {
    Status { id, status_code: StatusCode::Ok, error_message: "Ok".into(), language_tag: "en-US".into() }
}

impl russh_sftp::server::Handler for Files {
    type Error = StatusReply;

    fn unimplemented(&self) -> StatusReply {
        StatusCode::OpUnsupported.into()
    }

    async fn realpath(&mut self, id: u32, _path: String) -> Result<Name, StatusReply> {
        Ok(Name { id, files: vec![File::dummy("/")] })
    }

    async fn stat(&mut self, id: u32, path: String) -> Result<Attrs, StatusReply> {
        self.attrs(id, &path)
    }

    async fn lstat(&mut self, id: u32, path: String) -> Result<Attrs, StatusReply> {
        self.attrs(id, &path)
    }

    async fn fstat(&mut self, id: u32, handle: String) -> Result<Attrs, StatusReply> {
        match self.open.get(&handle) {
            Some(Open::File { file, .. }) => Ok(Attrs { id, attrs: FileAttributes::from(&file.metadata().map_err(|_| failure())?) }),
            _ => Err(failure()),
        }
    }

    async fn opendir(&mut self, id: u32, path: String) -> Result<Handle, StatusReply> {
        self.note(format!("opendir {path}"));
        let (host, shut, locked) = {
            let w = self.world.lock().unwrap();
            (w.host, w.shut.contains(&path), w.locked.contains(&path))
        };
        if locked {
            return Err(StatusCode::PermissionDenied.with_message("permission denied"));
        }
        let dir = self.real(&path);
        if host == Host::Openssh && !dir.exists() {
            return Err(no_such_file());
        }
        if shut || !dir.is_dir() {
            return Err(failure());
        }
        let mut files = Vec::new();
        for e in std::fs::read_dir(&dir).map_err(|_| failure())?.flatten() {
            let m = std::fs::symlink_metadata(e.path()).map_err(|_| failure())?;
            files.push(File::new(e.file_name().to_string_lossy(), FileAttributes::from(&m)));
        }
        Ok(self.handle(id, Open::Dir(Some(files))))
    }

    async fn readdir(&mut self, id: u32, handle: String) -> Result<Name, StatusReply> {
        match self.open.get_mut(&handle) {
            Some(Open::Dir(files)) => match files.take() {
                Some(files) => Ok(Name { id, files }),
                None => Err(StatusCode::Eof.into()),
            },
            _ => Err(failure()),
        }
    }

    async fn open(&mut self, id: u32, filename: String, pflags: OpenFlags, _attrs: FileAttributes) -> Result<Handle, StatusReply> {
        self.note(format!("open {filename}"));
        let host = self.world.lock().unwrap().host;
        let real = self.real(&filename);
        let file = if pflags.contains(OpenFlags::WRITE) {
            match host {
                Host::Wings => {
                    std::fs::create_dir_all(real.parent().unwrap()).map_err(|_| failure())?;
                    std::fs::OpenOptions::new().read(true).write(true).create(true).truncate(true).open(&real)
                }
                Host::Openssh => std::fs::OpenOptions::from(pflags).open(&real),
            }
        } else {
            std::fs::File::open(&real)
        };
        let file = file.map_err(|e| if e.kind() == std::io::ErrorKind::NotFound { no_such_file() } else { failure() })?;
        Ok(self.handle(id, Open::File { path: filename, file, written: false, broken: false }))
    }

    async fn read(&mut self, id: u32, handle: String, offset: u64, len: u32) -> Result<Data, StatusReply> {
        let Some(Open::File { file, .. }) = self.open.get_mut(&handle) else { return Err(failure()) };
        file.seek(SeekFrom::Start(offset)).map_err(|_| failure())?;
        let mut data = Vec::new();
        (&mut *file).take(len as u64).read_to_end(&mut data).map_err(|_| failure())?;
        if data.is_empty() {
            return Err(StatusCode::Eof.into());
        }
        Ok(Data { id, data })
    }

    async fn write(&mut self, id: u32, handle: String, offset: u64, data: Vec<u8>) -> Result<Status, StatusReply> {
        let world = self.world.clone();
        let Some(Open::File { path, file, written, broken }) = self.open.get_mut(&handle) else { return Err(failure()) };
        if *broken {
            return Err(failure());
        }
        let mut w = world.lock().unwrap();
        if !*written {
            *written = true;
            w.log.push(format!("wrote {path} from {offset}"));
        }
        let mut take = data.len();
        if let Some((end, at)) = w.cut
            && path.ends_with(end)
            && offset + data.len() as u64 > at
        {
            take = at.saturating_sub(offset) as usize;
            *broken = true;
            w.cut = None;
        }
        file.seek(SeekFrom::Start(offset)).map_err(|_| failure())?;
        file.write_all(&data[..take]).map_err(|_| failure())?;
        if *broken { Err(failure()) } else { Ok(ok(id)) }
    }

    async fn close(&mut self, id: u32, handle: String) -> Result<Status, StatusReply> {
        self.open.remove(&handle);
        Ok(ok(id))
    }

    async fn mkdir(&mut self, id: u32, path: String, _attrs: FileAttributes) -> Result<Status, StatusReply> {
        std::fs::create_dir_all(self.real(&path)).map_err(|_| failure())?;
        Ok(ok(id))
    }

    async fn rename(&mut self, id: u32, oldpath: String, newpath: String) -> Result<Status, StatusReply> {
        let (from, to) = (self.real(&oldpath), self.real(&newpath));
        if std::fs::symlink_metadata(&from).is_err() {
            return Err(no_such_file());
        }
        if std::fs::symlink_metadata(&to).is_ok() {
            return Err(failure());
        }
        std::fs::create_dir_all(to.parent().unwrap()).map_err(|_| failure())?;
        std::fs::rename(from, to).map_err(|_| failure())?;
        Ok(ok(id))
    }

    async fn remove(&mut self, id: u32, filename: String) -> Result<Status, StatusReply> {
        remove_all(&self.real(&filename))?;
        Ok(ok(id))
    }

    async fn rmdir(&mut self, id: u32, path: String) -> Result<Status, StatusReply> {
        remove_all(&self.real(&path))?;
        Ok(ok(id))
    }
}

fn remove_all(p: &Path) -> Result<(), StatusReply> {
    match std::fs::symlink_metadata(p) {
        Ok(m) if m.is_dir() => std::fs::remove_dir_all(p).map_err(|_| failure()),
        Ok(_) => std::fs::remove_file(p).map_err(|_| failure()),
        Err(_) => Ok(()),
    }
}

/// One SSH connection: any password, one SFTP subsystem.
struct Ssh {
    root: PathBuf,
    world: Arc<Mutex<World>>,
    channels: HashMap<ChannelId, Channel<Msg>>,
}

impl russh::server::Handler for Ssh {
    type Error = russh::Error;

    async fn auth_password(&mut self, _user: &str, _password: &str) -> Result<SshAuth, russh::Error> {
        Ok(SshAuth::Accept)
    }

    async fn channel_open_session(&mut self, channel: Channel<Msg>, reply: ChannelOpenHandle, _session: &mut russh::server::Session) -> Result<(), russh::Error> {
        self.channels.insert(channel.id(), channel);
        reply.accept().await;
        Ok(())
    }

    async fn subsystem_request(&mut self, id: ChannelId, name: &str, session: &mut russh::server::Session) -> Result<(), russh::Error> {
        match self.channels.remove(&id) {
            Some(channel) if name == "sftp" => {
                session.channel_success(id)?;
                let files = Files { root: self.root.clone(), world: self.world.clone(), open: HashMap::new(), next: 0 };
                russh_sftp::server::run(channel.into_stream(), files).await;
            }
            _ => session.channel_failure(id)?,
        }
        Ok(())
    }

    async fn channel_eof(&mut self, id: ChannelId, session: &mut russh::server::Session) -> Result<(), russh::Error> {
        session.close(id)?;
        Ok(())
    }
}

struct Server {
    tmp: PathBuf,
    /// The server's folder (what SFTP shows as "/").
    root: PathBuf,
    world: Arc<Mutex<World>>,
    port: u16,
    fingerprint: String,
}

impl Drop for Server {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.tmp);
    }
}

impl Server {
    /// A server over an empty folder, answering on a thread that ends with the test process.
    fn start(tag: &str, host: Host) -> Server {
        let tmp = std::env::temp_dir().join(format!("km-rented-wings-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        std::fs::create_dir_all(tmp.join("host")).unwrap();
        let tmp = tmp.canonicalize().unwrap();
        let root = tmp.join("host");
        let world = Arc::new(Mutex::new(World { host, ..Default::default() }));
        let key = PrivateKey::random(&mut russh::keys::key::safe_rng(), Algorithm::Ed25519).unwrap();
        let fingerprint = key.public_key().fingerprint(HashAlg::Sha256).to_string();
        let config = Arc::new(russh::server::Config {
            auth_rejection_time: Duration::ZERO,
            auth_rejection_time_initial: Some(Duration::ZERO),
            keys: vec![key],
            ..Default::default()
        });
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        listener.set_nonblocking(true).unwrap();
        let (r, w) = (root.clone(), world.clone());
        std::thread::spawn(move || {
            let rt = tokio::runtime::Builder::new_current_thread().enable_all().build().unwrap();
            rt.block_on(async move {
                let listener = tokio::net::TcpListener::from_std(listener).unwrap();
                while let Ok((stream, _)) = listener.accept().await {
                    let ssh = Ssh { root: r.clone(), world: w.clone(), channels: HashMap::new() };
                    let config = config.clone();
                    tokio::spawn(async move {
                        if let Ok(session) = russh::server::run_stream(config, stream, ssh).await {
                            let _ = session.await;
                        }
                    });
                }
            });
        });
        Server { tmp, root, world, port, fingerprint }
    }

    fn spec(&self, dir: &str) -> RentedSpec {
        let pin = Pin { kind: PinKind::SshHostKey, fingerprint: self.fingerprint.clone(), what: None, accepted: "2026-12-23T00:00:00Z".into() };
        RentedSpec { host: "127.0.0.1".into(), port: self.port, protocol: Protocol::Sftp, user: "u".into(), auth: Auth::Password, dir: dir.into(),
            pin: Some(pin), plain_ok: false, limit_kib: 0, panel_url: None }
    }
    fn session(&self, dir: &str) -> Session {
        ops::open(&self.spec(dir), &Secret::new("pw")).unwrap().without_pauses()
    }
    fn sftp(&self) -> Sftp {
        Sftp::connect(&self.spec("/"), &Secret::new("pw")).unwrap()
    }
    fn put(&self, rel: &str, data: &[u8]) {
        put(&self.root, rel, data);
    }
    fn get(&self, rel: &str) -> Vec<u8> {
        std::fs::read(self.root.join(rel)).unwrap()
    }
    fn asked(&self, what: &str) -> usize {
        self.world.lock().unwrap().log.iter().filter(|l| *l == what).count()
    }
    fn forget(&self) {
        self.world.lock().unwrap().log.clear();
    }
}

fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}

fn rp(p: &str) -> RPath {
    RPath::new(p).unwrap()
}

#[test]
fn a_folder_that_is_not_there_lists_as_nothing_and_only_a_failed_listing_is_asked_about() {
    for host in [Host::Wings, Host::Openssh] {
        let h = Server::start(if host == Host::Wings { "absent" } else { "absent-openssh" }, host);
        h.put("kiln/mods/a/kiln.mod.json", b"{}");
        let mut t = h.sftp();
        assert_eq!(t.list(&rp("kiln/data/kilnwarden")).unwrap(), None);
        assert_eq!(t.list(&rp("kiln/eml")).unwrap(), None);
        h.forget();
        let there = t.list(&rp("kiln/mods")).unwrap().unwrap();
        assert_eq!(there.iter().map(|e| (e.name.as_str(), e.kind)).collect::<Vec<_>>(), vec![("a", Kind::Dir)]);
        assert_eq!(h.asked("stat /kiln/mods"), 0, "no second question for a listing that works");
    }
}

#[test]
fn a_folder_that_is_there_and_cannot_be_listed_keeps_its_error() {
    let h = Server::start("shut", Host::Wings);
    h.put("kiln/data/kilnwarden/launcher-endpoint.json", b"{}");
    h.world.lock().unwrap().shut.insert("/kiln/data/kilnwarden".into());
    let mut t = h.sftp();
    let e = t.list(&rp("kiln/data/kilnwarden")).unwrap_err();
    assert_eq!(e.code, ErrorCode::Io, "{e:?}");
    assert!(e.message.contains("listing kiln/data/kilnwarden: failure") && e.message.contains("file manager"), "{}", e.message);
    // the stat fails too: the listing's error stays
    h.world.lock().unwrap().no_stat.insert("/kiln/data/kilnwarden".into());
    let e = t.list(&rp("kiln/data/kilnwarden")).unwrap_err();
    assert!(e.message.contains("listing kiln/data/kilnwarden: failure"), "{}", e.message);
    // refused: not a question of whether it is there
    h.world.lock().unwrap().locked.insert("/kiln/data".into());
    h.forget();
    let e = t.list(&rp("kiln/data")).unwrap_err();
    assert_eq!(e.code, ErrorCode::Permission, "{e:?}");
    assert_eq!(h.asked("stat /kiln/data"), 0);
    // and the whole read of the server stops with it (it lists kilnwarden's folder, not the refused one above)
    let dirs = DataDirs::at(h.tmp.join("data"));
    let mut s = h.session("/");
    let e = ops::status_at(&dirs, "gtx", &h.spec("/"), Layout::new(h.tmp.join("srv")), &mut s, &mut NoProgress).unwrap_err();
    assert!(e.code == ErrorCode::Io && e.message.contains("listing kiln/data/kilnwarden"), "{e:?}");
}

/// The game's own files, and Kiln's as a server that ran has them, without `lacks` (and everything under it).
fn kiln_server(h: &Server, lacks: &str) {
    for (rel, data) in [
        ("enshrouded_server.exe", &b""[..]),
        ("enshrouded_server.json", br#"{"name":"rented","gameSettings":{"a":1}}"#),
        ("kiln/kiln.json", b"{}"),
        ("kiln/mods/by-hand/kiln.mod.json", br#"{ "id": "by-hand", "version": "0.9.0", "apiVersion": "0.2", "entryAssembly": "H.dll" }"#),
        ("kiln/mods/by-hand/H.dll", b"hand placed"),
        ("kiln/eml/mods/x/mod.json", b"{}"),
        ("kiln/state/mods.json", b"{}"),
        ("kiln/data/other/x.txt", b"x"),
    ] {
        if lacks.is_empty() || !(rel == lacks || rel.starts_with(&format!("{lacks}/"))) {
            h.put(rel, data);
        }
    }
}

#[test]
fn a_server_without_one_of_kilns_folders_is_linked_and_read() {
    for (tag, lacks) in [("no-warden", "kiln/data/kilnwarden"), ("no-data", "kiln/data"), ("no-eml", "kiln/eml"), ("no-state", "kiln/state"), ("no-kiln", "kiln")] {
        let h = Server::start(tag, Host::Wings);
        kiln_server(&h, lacks);
        let dirs = DataDirs::at(h.tmp.join("data"));
        let layout = Layout::new(h.tmp.join("srv"));
        let mut s = h.session("/");
        // what linking asks
        assert!(s.stat(&rp("enshrouded_server.exe")).unwrap().is_some(), "{lacks}");
        assert_eq!(s.stat(&rp("kiln/.install.json")).unwrap(), None, "{lacks}");
        let st = ops::status_at(&dirs, "gtx", &h.spec("/"), layout.clone(), &mut s, &mut NoProgress).unwrap_or_else(|e| panic!("{lacks}: {e:?}"));
        let mods: Vec<&str> = st.mods.iter().map(|m| m.folder.as_str()).collect();
        assert_eq!(mods.contains(&"by-hand"), lacks != "kiln", "{lacks}: {mods:?}");
        let read = ops::players_settings_at(&layout, &mut s, &mut NoProgress).unwrap_or_else(|e| panic!("{lacks}: {e:?}"));
        assert!(read.game_settings, "{lacks}");
    }
}

fn import_kiln_mod(dirs: &DataDirs, root: &Path, id: &str, version: &str) -> LibraryRef {
    let d = root.join(format!("src/{id}-{version}"));
    put(&d, "kiln.mod.json", format!(r#"{{ "id": "{id}", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "server" }}"#).as_bytes());
    put(&d, "M.dll", format!("{id} {version}").as_bytes());
    let r = library::import(dirs, &[d], &mut NoProgress).unwrap();
    r.imported.into_iter().chain(r.existing).find(|x| x.kind == ModKind::Kiln && x.id == id).unwrap()
}

/// A runtime bundle as tools/package/stage.sh makes one, small.
fn bundle_zip(root: &Path, tag: &str, core: &[u8]) -> PathBuf {
    let s = root.join(format!("stage-{tag}"));
    put(&s, "kiln-runtime.json", br#"{
  "format": 1, "kiln": "0.2.0-dev", "abi": 2, "api": "0.2.28", "dotnet": "10.0.14",
  "components": { "core": { "sides": ["server", "client"], "default": true } },
  "config": ["kiln/kiln.json"]
}"#);
    let proxy = build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"], format!("KilnProxy/2 0.2.0-dev+{tag}\0").as_bytes());
    put(&s, "core/dinput8.dll", &proxy);
    put(&s, "core/kiln/kiln-core.dll", core);
    put(&s, "core/kiln/kiln.json", b"{}");
    put(&s, "core/kiln/host/Kiln.Host.dll", b"host");
    bundle::create(&s, &root.join(format!("out-{tag}")), &CreateOptions { source_date_epoch: 1_793_793_600, git: "f01d3a5".into() }).unwrap()
}

#[test]
fn kiln_and_mods_go_up_onto_a_wings_server_without_kiln() {
    let h = Server::start("install", Host::Wings);
    h.put("enshrouded_server.exe", b"");
    h.put("enshrouded_server.json", b"{}");
    let dirs = DataDirs::at(h.tmp.join("data"));
    let layout = Layout::new(h.tmp.join("srv"));
    let spec = h.spec("/");
    let mut s = h.session("/");
    for (tag, core) in [("a", &b"core one"[..]), ("b", b"core two, longer")] {
        let v = bundle::import(&dirs, &bundle_zip(&h.tmp, tag, core)).unwrap();
        let p = kiln::plan_at(&dirs, "gtx", layout.clone(), &mut s, &v.version, &mut NoProgress).unwrap();
        let st = kiln::apply_at(&dirs, "gtx", &spec, layout.clone(), &mut s, &p.id, &mut NoProgress).unwrap();
        assert_eq!(st.kiln.as_ref().map(|k| k.version.as_str()), Some(v.version.as_str()));
        assert_eq!(h.get("kiln/kiln-core.dll"), core);
    }
    for version in ["1.0.0", "1.1.0"] {
        let owl = import_kiln_mod(&dirs, &h.tmp, "night-owl", version);
        let p = ops::plan_at(&dirs, "gtx", layout.clone(), &mut s, &Request::Add { entries: vec![owl] }, &mut NoProgress).unwrap();
        ops::apply_at(&dirs, "gtx", &spec, layout.clone(), &mut s, &p.id, &mut NoProgress).unwrap();
        assert_eq!(h.get("kiln/mods/night-owl/M.dll"), format!("night-owl {version}").as_bytes());
    }
    let p = ops::plan_at(&dirs, "gtx", layout.clone(), &mut s, &Request::Remove { folder: "night-owl".into() }, &mut NoProgress).unwrap();
    let a = ops::apply_at(&dirs, "gtx", &spec, layout.clone(), &mut s, &p.id, &mut NoProgress).unwrap();
    assert!(!h.root.join("kiln/mods/night-owl").exists());
    let p = ops::plan_at(&dirs, "gtx", layout.clone(), &mut s, &Request::Restore { backup: a.backup.unwrap() }, &mut NoProgress).unwrap();
    ops::apply_at(&dirs, "gtx", &spec, layout.clone(), &mut s, &p.id, &mut NoProgress).unwrap();
    assert_eq!(h.get("kiln/mods/night-owl/M.dll"), b"night-owl 1.1.0");
    let mut names = Vec::new();
    walk(&h.root, &mut names);
    assert!(!names.iter().any(|n| n.starts_with(".kiln-up-") || n.starts_with(".kiln-old-") || n.starts_with(".kiln-rm-")), "{names:?}");
}

fn walk(dir: &Path, names: &mut Vec<String>) {
    for e in std::fs::read_dir(dir).unwrap().flatten() {
        names.push(e.file_name().to_string_lossy().into_owned());
        if e.path().is_dir() {
            walk(&e.path(), names);
        }
    }
}

/// An upload that broke goes on from what the server has, where that is kept, and goes whole where it is not (wings
/// empties a file it opens: going on would leave nothing but zeros before the offset, at the right size).
#[test]
fn a_broken_upload_arrives_whole() {
    const CUT: u64 = 300_000;
    let data: Vec<u8> = (0..1_000_000u32).map(|i| (i % 251) as u8 + 1).collect();
    for host in [Host::Wings, Host::Openssh] {
        let h = Server::start(if host == Host::Wings { "cut" } else { "cut-openssh" }, host);
        std::fs::create_dir_all(h.root.join("kiln/mods/.kiln-up-t")).unwrap();
        let from = h.tmp.join("big.bin");
        std::fs::write(&from, &data).unwrap();
        h.world.lock().unwrap().cut = Some(("big.bin", CUT));
        let mut s = h.session("/");
        s.upload(&from, &rp("kiln/mods/.kiln-up-t/big.bin")).unwrap();
        assert!(h.world.lock().unwrap().cut.is_none(), "the upload was broken once");
        let got = h.get("kiln/mods/.kiln-up-t/big.bin");
        assert!(got == data, "{} of {} bytes, the first wrong one at {:?}", got.len(), data.len(), got.iter().zip(&data).position(|(a, b)| a != b));
        let resumed = h.asked(&format!("wrote /kiln/mods/.kiln-up-t/big.bin from {CUT}"));
        assert_eq!(resumed, usize::from(host == Host::Openssh), "{:?}", h.world.lock().unwrap().log);
    }
}

/// A game folder that isn't there lists as empty everywhere in it: it is named, not read as a server without Kiln (an
/// install would make the folders and put Kiln where the server never looks).
#[test]
fn a_game_folder_that_is_not_there_is_named_and_nothing_is_made() {
    for host in [Host::Wings, Host::Openssh] {
        let h = Server::start(if host == Host::Wings { "wrong" } else { "wrong-openssh" }, host);
        kiln_server(&h, "");
        let dirs = DataDirs::at(h.tmp.join("data"));
        let layout = Layout::new(h.tmp.join("srv"));
        let mut s = h.session("/enshrouded");
        let e = ops::status_at(&dirs, "gtx", &h.spec("/enshrouded"), layout.clone(), &mut s, &mut NoProgress).unwrap_err();
        assert_eq!(e.code, ErrorCode::NotFound, "{e:?}");
        assert!(e.message.contains("Game folder") && e.message.contains("/enshrouded"), "{}", e.message);
        let v = bundle::import(&dirs, &bundle_zip(&h.tmp, "a", b"core")).unwrap();
        let e = kiln::plan_at(&dirs, "gtx", layout, &mut s, &v.version, &mut NoProgress).unwrap_err();
        assert_eq!(e.code, ErrorCode::NotFound, "{e:?}");
        assert!(!h.root.join("enshrouded").exists());
    }
}
