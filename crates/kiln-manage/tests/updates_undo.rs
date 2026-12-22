//! The copy of a mod's settings and data before an update, and Undo (kiln_manage::updates::before): what comes back,
//! what stays, which files are whose, and that a stop at any point loses nothing. The updates are made with the real
//! switch (kiln_manage::updates::apply::switch) over mods already in the Library, so no network is used.
#![cfg(feature = "mod-updates")]

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::library::{self, LibraryRef};
use kiln_manage::manifest::ModKind;
use kiln_manage::net::{Response, Transport, WireRequest};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::task::NoProgress;
use kiln_manage::updates::apply::{self, Ctx, Outcome, Ready, ReadyMod};
use kiln_manage::updates::before::{self, DataState, UndoStep};
use kiln_manage::updates::history;
use kiln_manage::{kept, profile, quick, ErrorCode};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}
fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-undo-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    // (macOS: /tmp is a link; Windows: the long form of a path is none that a game is known by)
    Tmp(if cfg!(windows) { p } else { p.canonicalize().unwrap() })
}
fn put(root: &Path, rel: &str, data: &[u8]) {
    let p = root.join(rel);
    std::fs::create_dir_all(p.parent().unwrap()).unwrap();
    std::fs::write(p, data).unwrap();
}
/// The file's text; None: not there.
fn text(root: &Path, rel: &str) -> Option<String> {
    std::fs::read_to_string(root.join(rel)).ok()
}

struct NoNet;
impl Transport for NoNet {
    fn exchange(&self, _: WireRequest) -> kiln_manage::Result<Response> {
        panic!("no network in these tests")
    }
}

fn not_running(_: &GameInstall) -> kiln_manage::Result<bool> {
    Ok(false)
}

struct World {
    _t: Tmp,
    root: PathBuf,
    dirs: DataDirs,
    g: GameInstall,
}

/// A game with Kiln in it, known to the launcher: under Proton, on Windows the game itself. `copy`: the prefix has no Z:
/// drive, so the game has its own copy of the profile.
fn world_in(tag: &str, copy: bool) -> World {
    let t = tmp(tag);
    let root = t.0.clone();
    let dirs = DataDirs::at(root.join("data"));
    let game = root.join("game");
    put(&game, "enshrouded.exe", b"MZ");
    std::fs::create_dir_all(game.join("kiln")).unwrap();
    let pfx = (!cfg!(windows)).then(|| root.join("pfx"));
    #[cfg(unix)]
    if let Some(pfx) = &pfx {
        std::fs::create_dir_all(pfx.join("dosdevices")).unwrap();
        if !copy {
            std::os::unix::fs::symlink("/", pfx.join("dosdevices/z:")).unwrap();
        }
    }
    let g = GameInstall {
        id: "g-undo".into(), kind: GameKind::Client, path: game, exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID, library: None, platform: if cfg!(windows) { Platform::Windows } else { Platform::Proton }, prefix: pfx, build_id: None,
        exe_sha256: None, steam_flavor: None, path_mode: if copy { PathMode::Copy } else if cfg!(windows) { PathMode::Native } else { PathMode::Z },
        source: "manual".into(),
    };
    kiln_manage::game::write_record(&dirs, &g, None).unwrap();
    World { _t: t, root, dirs, g }
}

fn world(tag: &str) -> World {
    world_in(tag, false)
}

fn mod_src(root: &Path, id: &str, version: &str) -> PathBuf {
    let d = root.join(format!("src/{id}-{version}"));
    put(&d, "kiln.mod.json", format!(r#"{{ "id": "{id}", "name": "{id}", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }}"#).as_bytes());
    put(&d, "M.dll", format!("{id} {version}").as_bytes());
    d
}

fn greeneye_src(root: &Path, version: &str) -> PathBuf {
    let d = root.join(format!("src/worstmap-{version}/worstmap"));
    put(&d, "mod.json", format!(r#"{{"id":"worstmap","name":"The Worst Map Mod","version":"{version}","dll":"map.dll","side":"client"}}"#).as_bytes());
    put(&d, "map.dll", &build_test_dll(&["GreeneyeModStart"], version.as_bytes()));
    d
}

impl World {
    fn install(&self, src: &Path) {
        quick::add_with(&self.dirs, &self.g, &[src.to_path_buf()], false, &mut NoProgress).unwrap();
    }
    fn pid(&self) -> String {
        profile::read_game_profile(&self.g.path).unwrap().expect("profile.json").id
    }
    fn now(&self, kind: ModKind, id: &str) -> LibraryRef {
        let m = profile::get(&self.dirs, &self.pid()).unwrap().mods.list(kind).iter().find(|m| m.id == id).cloned().expect("in the profile");
        LibraryRef { kind, id: m.id, version: m.version, hash: m.hash }
    }
    fn version(&self, id: &str) -> String {
        self.now(ModKind::Kiln, id).version
    }
    fn import(&self, src: &Path, kind: ModKind) -> LibraryRef {
        let r = library::import(&self.dirs, &[src.to_path_buf()], &mut NoProgress).unwrap();
        r.imported.iter().chain(&r.existing).find(|x| x.kind == kind).cloned().unwrap_or_else(|| panic!("not imported: {r:?}"))
    }
    fn ready(&self, to: Vec<LibraryRef>) -> Ready {
        let mods: Vec<ReadyMod> = to.into_iter().map(|to| ReadyMod { kind: to.kind, id: to.id.clone(), name: to.id.clone(),
            from: Some(self.now(to.kind, &to.id)), to, switch_on: false }).collect();
        let created = profile::get(&self.dirs, &self.pid()).unwrap().created;
        Ready { profile: self.pid(), created, group: format!("{}/{}", mods[0].kind.as_str(), mods[0].id), mods, notes: Vec::new() }
    }
    /// A new version of each mod, downloaded (imported) but not switched to.
    fn downloaded(&self, mods: &[(&str, &str)]) -> Ready {
        let to = mods.iter().map(|(id, v)| self.import(&mod_src(&self.root, id, v), ModKind::Kiln)).collect();
        self.ready(to)
    }
    fn switch(&self, ready: &Ready) -> Outcome {
        let ctx = Ctx { dirs: &self.dirs, game: Some(&self.g), github: &NoNet, nexus: None, crucible: None, running: &not_running };
        apply::switch(&ctx, ready).unwrap()
    }
    fn recover_update(&self) -> Vec<String> {
        let ctx = Ctx { dirs: &self.dirs, game: Some(&self.g), github: &NoNet, nexus: None, crucible: None, running: &not_running };
        apply::recover(&ctx).unwrap()
    }
    /// Switches and returns the history id.
    fn update(&self, mods: &[(&str, &str)]) -> u64 {
        updated(self.switch(&self.downloaded(mods)))
    }
    fn undo(&self, id: u64, data: &[&str]) -> kiln_manage::Result<before::Undone> {
        let data: Vec<String> = data.iter().map(|s| s.to_string()).collect();
        before::undo(&self.dirs, Some(&self.g), &not_running, id, &data)
    }
    /// What "Go back to <version>" of the kept versions does: an ordinary change of the profile.
    fn go_to_kept(&self, id: &str) {
        kept::rollback(&self.dirs, Some(&self.g), &self.pid(), ModKind::Kiln, id, None).unwrap();
        profile::refresh_active(&self.dirs, &self.g).unwrap();
    }
    fn config(&self) -> PathBuf {
        self.dirs.profile(&self.pid()).join("config")
    }
    fn set(&self, rel: &str, value: &str) {
        put(&self.config(), rel, value.as_bytes());
    }
    fn get(&self, rel: &str) -> Option<String> {
        text(&self.config(), rel)
    }
    /// The mod's own data (the default: shared by the game's profiles).
    fn data(&self, id: &str) -> PathBuf {
        self.g.path.join("kiln/data").join(id)
    }
    fn entry(&self, id: u64) -> history::Entry {
        history::list(&self.dirs).unwrap().into_iter().find(|e| e.id == id).expect("in the history")
    }
    /// The copies on disk.
    fn copies(&self) -> Vec<PathBuf> {
        let mut out: Vec<PathBuf> = std::fs::read_dir(self.dirs.root.join("updates/before")).into_iter().flatten().flatten()
            .map(|e| e.path()).filter(|p| p.is_dir()).collect();
        out.sort();
        out
    }
}

fn updated(o: Outcome) -> u64 {
    match o {
        Outcome::Updated(s) => s.history,
        o => panic!("not updated: {o:?}"),
    }
}

/// Every file below `dir` whose bytes contain `needle`.
fn holding(dir: &Path, needle: &str) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut stack = vec![dir.to_path_buf()];
    while let Some(d) = stack.pop() {
        for e in std::fs::read_dir(d).into_iter().flatten().flatten() {
            let p = e.path();
            if std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_dir()) {
                stack.push(p);
            } else if std::fs::read(&p).is_ok_and(|b| b.windows(needle.len()).any(|w| w == needle.as_bytes())) {
                out.push(p);
            }
        }
    }
    out
}

/// stacks 1.0.0 with two settings files and data, updated to 2.0.0, which then rewrites them.
fn rewritten(w: &World) -> u64 {
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    w.set("stacks.json", "one");
    w.set("stacks-client.json", "client one");
    put(&w.data("stacks"), "book.db", b"data one");
    let id = w.update(&[("stacks", "2.0.0")]);
    w.set("stacks.json", "two");
    std::fs::remove_file(w.config().join("stacks-client.json")).unwrap();
    w.set("stacks-new.json", "only two knows this");
    put(&w.data("stacks"), "book.db", b"data two");
    put(&w.data("stacks"), "new.db", b"new in two");
    id
}

fn old_settings(w: &World) {
    assert_eq!((w.get("stacks.json").as_deref(), w.get("stacks-client.json").as_deref(), w.get("stacks-new.json")),
        (Some("one"), Some("client one"), None));
}

fn new_settings(w: &World) {
    assert_eq!((w.get("stacks.json").as_deref(), w.get("stacks-client.json"), w.get("stacks-new.json").as_deref()),
        (Some("two"), None, Some("only two knows this")));
}

fn data_of(w: &World) -> (Option<String>, Option<String>) {
    (text(&w.data("stacks"), "book.db"), text(&w.data("stacks"), "new.db"))
}

#[test]
fn undo_brings_the_old_settings_back_and_the_newer_ones_return_with_the_newer_version() {
    let w = world("settings");
    let id = rewritten(&w);
    let p = before::preview(&w.dirs, id).unwrap();
    assert!(p.possible, "{p:?}");
    assert_eq!((p.mods[0].from.as_str(), p.mods[0].to.as_str(), p.mods[0].settings, p.mods[0].data), ("1.0.0", "2.0.0", true, DataState::Changed));
    assert_eq!(before::latest_for(&w.dirs, &w.pid(), ModKind::Kiln, "stacks").unwrap(), Some(id));

    let u = w.undo(id, &[]).unwrap();
    assert_eq!(w.version("stacks"), "1.0.0", "{u:?}");
    old_settings(&w);
    // the data stays unless the player picks the data from before
    assert_eq!(data_of(&w), (Some("data two".into()), Some("new in two".into())));
    assert!(w.entry(id).undone);
    assert_eq!(u.mods[0].version.as_deref(), Some("1.0.0"));

    // twice: refused, nothing changes
    assert_eq!(w.undo(id, &[]).unwrap_err().code, ErrorCode::Refused);
    old_settings(&w);

    // the newer version comes back with the settings it had
    w.go_to_kept("stacks");
    assert_eq!(w.version("stacks"), "2.0.0");
    new_settings(&w);
    assert_eq!(data_of(&w), (Some("data two".into()), Some("new in two".into())));

    // and the older one with its own again
    w.go_to_kept("stacks");
    old_settings(&w);
}

#[test]
fn the_data_from_before_is_exchanged_and_comes_back_with_the_newer_version() {
    let w = world("data");
    let id = rewritten(&w);
    // the package cache is not data: never copied, never removed
    put(&w.data("stacks"), ".kiln-content/unpacked.bin", b"cache of two");
    w.undo(id, &["kiln/stacks"]).unwrap();
    assert_eq!(data_of(&w), (Some("data one".into()), None));
    assert_eq!(text(&w.data("stacks"), ".kiln-content/unpacked.bin").as_deref(), Some("cache of two"));
    assert!(holding(&w.dirs.root.join("updates"), "cache of two").is_empty());

    w.go_to_kept("stacks");
    assert_eq!(data_of(&w), (Some("data two".into()), Some("new in two".into())));
    new_settings(&w);
}

#[test]
fn data_over_the_limit_is_said_beforehand_and_never_touched() {
    let w = world("big");
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    w.set("stacks.json", "one");
    put(&w.data("stacks"), "book.db", b"data one");
    std::fs::File::create(w.data("stacks").join("huge.bin")).unwrap().set_len(before::DATA_COPY_LIMIT + 1).unwrap();
    let profile = profile::get(&w.dirs, &w.pid()).unwrap();
    assert!(before::data_too_big(&w.dirs, &profile, std::slice::from_ref(&w.g.path), "stacks"));

    let id = w.update(&[("stacks", "2.0.0")]);
    assert_eq!(w.entry(id).taken.too_big, ["kiln/stacks"]);
    w.set("stacks.json", "two");
    put(&w.data("stacks"), "book.db", b"data two");
    assert_eq!(before::preview(&w.dirs, id).unwrap().mods[0].data, DataState::NoCopy);

    let e = w.undo(id, &["kiln/stacks"]).unwrap_err();
    assert_eq!(e.code, ErrorCode::InvalidArgument, "{e:?}");
    assert_eq!((w.version("stacks").as_str(), w.get("stacks.json").as_deref()), ("2.0.0", Some("two")));

    w.undo(id, &[]).unwrap();
    assert_eq!(w.get("stacks.json").as_deref(), Some("one"));
    assert_eq!(text(&w.data("stacks"), "book.db").as_deref(), Some("data two"));
    assert_eq!(std::fs::metadata(w.data("stacks").join("huge.bin")).unwrap().len(), before::DATA_COPY_LIMIT + 1);
}

#[test]
fn names_inside_each_other_odd_names_links_and_saves_stay_apart() {
    let w = world("names");
    for id in ["auto", "kiln-auto", "kiln-auto-loot"] {
        w.install(&mod_src(&w.root, id, "1.0.0"));
    }
    let mine = ["kiln-auto.json", "Kiln-Auto-Server.JSON", "kiln-auto/deep/filter (2).json", "kiln-auto-ünïcode.ini"];
    let others = ["kiln-auto-loot.json", "Kiln-Auto-Loot-client.json", "kiln-auto-loot/x.json", "auto.json", "my-kiln-auto.json", "kiln-autofarm.json"];
    for rel in mine.iter().chain(&others) {
        w.set(rel, "one");
    }
    // links out of the config folder: never read, never written
    let outside = w.root.join("outside");
    put(&outside, "secret.json", b"OUTSIDE");
    #[cfg(unix)] // (Windows lets only an administrator make one)
    {
        std::os::unix::fs::symlink(outside.join("secret.json"), w.config().join("kiln-auto-link.json")).unwrap();
        std::os::unix::fs::symlink(&outside, w.config().join("kiln-auto/linked")).unwrap();
    }
    // a world and a character beside the mods' data: not a mod's, whatever is installed
    put(&w.g.path, "kiln/data/worlds/w1.db", b"WORLD-SECRET");
    put(&w.g.path, "kiln/data/characters/c1.db", b"CHARACTER-SECRET");

    let id = w.update(&[("kiln-auto", "2.0.0")]);
    for rel in mine.iter().chain(&others) {
        w.set(rel, "two");
    }
    w.undo(id, &[]).unwrap();
    for rel in mine {
        assert_eq!(w.get(rel).as_deref(), Some("one"), "{rel}");
    }
    for rel in others {
        assert_eq!(w.get(rel).as_deref(), Some("two"), "{rel} is another mod's");
    }
    assert_eq!(text(&outside, "secret.json").as_deref(), Some("OUTSIDE"));
    #[cfg(unix)]
    assert!(std::fs::symlink_metadata(w.config().join("kiln-auto-link.json")).unwrap().is_symlink());
    for secret in ["OUTSIDE", "WORLD-SECRET", "CHARACTER-SECRET"] {
        assert!(holding(&w.dirs.root.join("updates"), secret).is_empty(), "{secret} was copied");
    }
}

#[test]
fn in_copy_mode_undo_reaches_the_games_copy_too() {
    let w = world_in("copy", true);
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    let game_config = w.g.path.join("kiln/profiles").join(w.pid()).join("config");
    // written by the mod in the game's copy, not yet copied back
    put(&game_config, "stacks.json", b"one, set in game");
    let id = w.update(&[("stacks", "2.0.0")]);
    put(&game_config, "stacks.json", b"two, set in game");
    w.undo(id, &[]).unwrap();
    assert_eq!(text(&game_config, "stacks.json").as_deref(), Some("one, set in game"));
    assert_eq!(w.get("stacks.json").as_deref(), Some("one, set in game"));
    // nothing of the newer version's was lost
    w.go_to_kept("stacks");
    assert_eq!(text(&game_config, "stacks.json").as_deref(), Some("two, set in game"));
    assert_eq!(w.get("stacks.json").as_deref(), Some("two, set in game"));
}

#[test]
fn a_mod_that_keeps_its_settings_beside_itself_gets_them_back() {
    for keep in [1, 0] {
        let w = world(&format!("beside{keep}"));
        put(&w.dirs.root, "settings.json", format!(r#"{{"keepVersions":{keep}}}"#).as_bytes());
        w.install(&greeneye_src(&w.root, "1.0.0"));
        let ini = "greeneye/worstmap/minimap_config.ini";
        put(&w.g.path, ini, b"zoom=1");
        let to = w.import(&greeneye_src(&w.root, "2.0.0"), ModKind::Greeneye);
        let id = updated(w.switch(&w.ready(vec![to])));
        put(&w.g.path, ini, b"zoom=9");
        w.undo(id, &[]).unwrap();
        assert_eq!(w.now(ModKind::Greeneye, "worstmap").version, "1.0.0");
        assert_eq!(text(&w.g.path, ini).as_deref(), Some("zoom=1"), "keep {keep}");
    }
}

#[test]
fn update_after_undo_and_undo_again() {
    let w = world("again");
    let first = rewritten(&w);
    w.undo(first, &[]).unwrap();
    w.set("stacks.json", "one, changed since");
    let second = w.update(&[("stacks", "3.0.0")]);
    assert_eq!(w.get("stacks.json").as_deref(), Some("one, changed since"));
    w.set("stacks.json", "three");
    w.undo(second, &[]).unwrap();
    assert_eq!((w.version("stacks").as_str(), w.get("stacks.json").as_deref()), ("1.0.0", Some("one, changed since")));
}

#[test]
fn a_chain_of_updates_undoes_step_by_step() {
    let w = world("chain");
    put(&w.dirs.root, "settings.json", br#"{"keepVersions":5}"#);
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    let mut ids = Vec::new();
    for (from, to) in [("1", "2.0.0"), ("2", "3.0.0"), ("3", "4.0.0")] {
        w.set("stacks.json", from);
        ids.push(w.update(&[("stacks", to)]));
    }
    w.set("stacks.json", "4");
    // only the newest update of a mod can be undone first
    assert_eq!(w.undo(ids[0], &[]).unwrap_err().code, ErrorCode::Conflict);
    for (id, want) in ids.iter().rev().zip(["3", "2", "1"]) {
        w.undo(*id, &[]).unwrap();
        assert_eq!(w.get("stacks.json").as_deref(), Some(want));
    }
}

#[test]
fn older_copies_go_with_the_setting_and_never_the_last_way_back() {
    let w = world("prune");
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    let mut last = 0;
    for (from, to) in [("1", "2.0.0"), ("2", "3.0.0"), ("3", "4.0.0")] {
        w.set("stacks.json", from);
        last = w.update(&[("stacks", to)]);
    }
    assert_eq!(w.copies().len(), 1, "one earlier version is kept: {:?}", w.copies());
    w.set("stacks.json", "4");
    w.undo(last, &[]).unwrap();
    assert_eq!(w.get("stacks.json").as_deref(), Some("3"));
    // the set-aside settings of 4.0.0 are there for its return
    w.go_to_kept("stacks");
    assert_eq!(w.get("stacks.json").as_deref(), Some("4"));
}

#[test]
fn no_room_and_a_running_game_change_nothing() {
    let w = world("refused");
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    w.set("stacks.json", "one");
    let ready = w.downloaded(&[("stacks", "2.0.0")]);
    let o = kept::with_free_space_for_tests(Some(0), || w.switch(&ready));
    let Outcome::Failed(f) = &o else { panic!("{o:?}") };
    assert!(f.error.message.contains("free space"), "{}", f.error.message);
    assert_eq!(w.version("stacks"), "1.0.0");
    assert!(w.copies().is_empty(), "no trace: {:?}", w.copies());
    assert!(history::list(&w.dirs).unwrap().is_empty());

    let id = updated(w.switch(&ready));
    w.set("stacks.json", "two");
    let e = before::undo(&w.dirs, Some(&w.g), &|_| Ok(true), id, &[]).unwrap_err();
    assert_eq!(e.code, ErrorCode::GameRunning);

    let copies = w.copies();
    let e = kept::with_free_space_for_tests(Some(0), || w.undo(id, &[])).unwrap_err();
    assert!(e.message.contains("nothing changed"), "{}", e.message);
    assert_eq!((w.version("stacks").as_str(), w.get("stacks.json").as_deref()), ("2.0.0", Some("two")));
    assert_eq!(w.copies(), copies);
    assert!(!w.entry(id).undone);

    // a folder Kiln cannot write in is found before anything changes (Windows: a file that is held open, below)
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(w.config(), std::fs::Permissions::from_mode(0o555)).unwrap();
        let e = w.undo(id, &[]).unwrap_err();
        std::fs::set_permissions(w.config(), std::fs::Permissions::from_mode(0o755)).unwrap();
        assert_eq!(e.code, ErrorCode::Permission, "{e:?}");
        assert_eq!(w.version("stacks"), "2.0.0");
    }

    w.undo(id, &[]).unwrap();
    assert_eq!(w.get("stacks.json").as_deref(), Some("one"));
}

/// A file as another program holds it: `share` is what it lets others do meanwhile (0 nothing, 1 read).
#[cfg(windows)]
fn held(path: &Path, share: u32) -> std::fs::File {
    use std::os::windows::fs::OpenOptionsExt;
    std::fs::OpenOptions::new().read(true).share_mode(share).open(path).unwrap()
}

/// Windows: a program has one of the mod's files open. Undo finds that before it changes anything, says which file, and
/// works once the file is closed.
#[test]
#[cfg(windows)]
fn undo_while_another_program_holds_a_file_changes_nothing() {
    for share in [0, 1] {
        let w = world(&format!("held-{share}"));
        let id = rewritten(&w);
        for (path, data) in [(w.config().join("stacks.json"), &[][..]), (w.config().join("stacks-new.json"), &[][..]), (w.data("stacks").join("book.db"), &["kiln/stacks"][..])] {
            let file = held(&path, share);
            let e = w.undo(id, data).unwrap_err();
            assert!(e.message.contains(path.file_name().unwrap().to_str().unwrap()), "{e:?}");
            drop(file);
            assert_eq!((w.version("stacks").as_str(), w.entry(id).undone), ("2.0.0", false), "{share} {path:?}");
            new_settings(&w);
            assert_eq!(text(&w.data("stacks"), "book.db").as_deref(), Some("data two"));
        }
        // data nobody asked to bring back: what is in use now is kept, so a file that cannot even be read stops it too
        let file = held(&w.data("stacks").join("book.db"), share);
        let went = w.undo(id, &[]);
        drop(file);
        if share == 0 {
            assert!(went.unwrap_err().message.contains("nothing changed"));
            assert_eq!(w.version("stacks"), "2.0.0");
            new_settings(&w);
            w.undo(id, &[]).unwrap();
        } else {
            went.unwrap();
        }
        assert_eq!(w.version("stacks"), "1.0.0");
        old_settings(&w);
        assert_eq!(text(&w.data("stacks"), "book.db").as_deref(), Some("data two"));
    }
}

/// Windows: a program has a file of the mod open while its update goes in. The mod ends on one whole version with its
/// settings, and the update works once the file is closed.
#[test]
#[cfg(windows)]
fn an_update_while_another_program_holds_a_file_ends_whole() {
    for share in [0, 1] {
        for what in ["settings", "data", "dll"] {
            let w = world(&format!("held-update-{what}-{share}"));
            w.install(&mod_src(&w.root, "stacks", "1.0.0"));
            w.set("stacks.json", "one");
            put(&w.data("stacks"), "book.db", b"data one");
            let ready = w.downloaded(&[("stacks", "2.0.0")]);
            let path = match what {
                "settings" => w.config().join("stacks.json"),
                "data" => w.data("stacks").join("book.db"),
                _ => holding(&w.dirs.library(), "stacks 1.0.0").into_iter().find(|p| p.ends_with("M.dll")).expect("the old version's file"),
            };
            let file = held(&path, share);
            let ctx = Ctx { dirs: &w.dirs, game: Some(&w.g), github: &NoNet, nexus: None, crucible: None, running: &not_running };
            let went = apply::switch(&ctx, &ready);
            drop(file);
            let now = w.version("stacks");
            println!("{what} {share}: {now}, {went:?}");
            assert_eq!(w.get("stacks.json").as_deref(), Some("one"), "{what} {share}");
            assert_eq!(text(&w.data("stacks"), "book.db").as_deref(), Some("data one"), "{what} {share}");
            let id = match went {
                Ok(Outcome::Updated(s)) => s.history,
                other => {
                    assert_eq!(now, "1.0.0", "{what} {share}: {other:?}");
                    updated(w.switch(&ready))
                }
            };
            assert_eq!(w.version("stacks"), "2.0.0", "{what} {share}");
            // and there is a way back with the old settings
            w.set("stacks.json", "two");
            w.undo(id, &[]).unwrap();
            assert_eq!((w.version("stacks").as_str(), w.get("stacks.json").as_deref()), ("1.0.0", Some("one")), "{what} {share}");
        }
    }
}

/// A switch cut off at each of its steps, the copy's own included: the old version with its settings, or the new one
/// with a way back.
#[test]
fn an_update_cut_off_at_any_step_keeps_the_way_back() {
    let mut cuts: Vec<Option<apply::Step>> = apply::Step::ALL.into_iter().map(Some).collect();
    cuts.push(None); // inside the copy
    for (n, step) in cuts.into_iter().enumerate() {
        let w = world(&format!("cut-update{n}"));
        w.install(&mod_src(&w.root, "stacks", "1.0.0"));
        w.set("stacks.json", "one");
        let ready = w.downloaded(&[("stacks", "2.0.0")]);
        match step {
            Some(s) => apply::stop_for_tests(Some(s)),
            None => before::stop_undo_for_tests(Some(UndoStep::Copied)),
        }
        assert!(catch_unwind(AssertUnwindSafe(|| w.switch(&ready))).is_err(), "{step:?} was not reached");
        w.recover_update();
        assert_eq!(w.get("stacks.json").as_deref(), Some("one"), "{step:?}");
        if w.version("stacks") == "1.0.0" {
            assert!(history::list(&w.dirs).unwrap().is_empty(), "{step:?}");
            updated(w.switch(&ready));
        }
        let id = history::list(&w.dirs).unwrap()[0].id;
        w.set("stacks.json", "two");
        w.undo(id, &[]).unwrap();
        assert_eq!((w.version("stacks").as_str(), w.get("stacks.json").as_deref()), ("1.0.0", Some("one")), "{step:?}");
        assert!(std::fs::read_dir(w.dirs.root.join("updates/before")).unwrap().flatten()
            .all(|e| !e.file_name().to_string_lossy().starts_with(".stage-")), "{step:?}");
    }
}

#[test]
fn an_undo_cut_off_at_any_step_is_finished_or_never_happened() {
    for step in [UndoStep::Copied, UndoStep::Journaled, UndoStep::Saved, UndoStep::Restored, UndoStep::PutBack] {
        let w = world(&format!("cut-undo-{step:?}"));
        let id = rewritten(&w);
        before::stop_undo_for_tests(Some(step));
        assert!(catch_unwind(AssertUnwindSafe(|| w.undo(id, &["kiln/stacks"]))).is_err(), "{step:?} was not reached");
        before::recover(&w.dirs, &not_running).unwrap();
        assert!(before::recover(&w.dirs, &not_running).unwrap().is_empty(), "{step:?}: recover twice");
        if matches!(step, UndoStep::Copied | UndoStep::Journaled) {
            assert_eq!(w.version("stacks"), "2.0.0", "{step:?}");
            new_settings(&w);
            assert_eq!(data_of(&w).0.as_deref(), Some("data two"));
            assert!(!w.entry(id).undone);
            w.undo(id, &["kiln/stacks"]).unwrap();
        }
        assert_eq!(w.version("stacks"), "1.0.0", "{step:?}");
        old_settings(&w);
        assert_eq!(data_of(&w), (Some("data one".into()), None), "{step:?}");
        assert!(w.entry(id).undone, "{step:?}");
        w.go_to_kept("stacks");
        new_settings(&w);
        assert_eq!(data_of(&w), (Some("data two".into()), Some("new in two".into())), "{step:?}");
    }
}

/// An Undo stopped with only part of the files back, and the player picks the newer version by hand instead: it gets
/// all of its own files, and what the folders held in between is kept too.
#[test]
fn a_half_done_restore_followed_by_another_version_loses_nothing() {
    let w = world("half");
    let id = rewritten(&w);
    before::stop_undo_for_tests(Some(UndoStep::Restored));
    assert!(catch_unwind(AssertUnwindSafe(|| w.undo(id, &[]))).is_err());
    assert_eq!(w.version("stacks"), "1.0.0");
    w.go_to_kept("stacks");
    assert_eq!(w.version("stacks"), "2.0.0");
    new_settings(&w);
    before::recover(&w.dirs, &not_running).unwrap();
    new_settings(&w);
    assert!(!w.entry(id).undone);
    // and the older version's are still its own
    w.go_to_kept("stacks");
    old_settings(&w);
}

fn on(w: &World, id: &str) -> Option<bool> {
    profile::get(&w.dirs, &w.pid()).unwrap().mods.kiln.iter().find(|m| m.id == id).map(|m| m.enabled)
}

#[test]
fn what_the_update_brought_along_or_switched_on_goes_back_unless_a_mod_needs_it() {
    for needed in [false, true] {
        let w = world(&format!("along-{needed}"));
        w.install(&mod_src(&w.root, "stacks", "1.0.0"));
        w.install(&mod_src(&w.root, "helper", "1.0.0"));
        let mut p = profile::get(&w.dirs, &w.pid()).unwrap();
        p.mods.kiln.iter_mut().find(|m| m.id == "helper").unwrap().enabled = false;
        profile::save(&w.dirs, &p).unwrap();

        let mut ready = w.downloaded(&[("stacks", "2.0.0")]);
        let lib = w.import(&mod_src(&w.root, "lib", "1.0.0"), ModKind::Kiln);
        ready.mods.push(ReadyMod { kind: ModKind::Kiln, id: "lib".into(), name: "lib".into(), from: None, to: lib, switch_on: false });
        let helper = w.now(ModKind::Kiln, "helper");
        ready.mods.push(ReadyMod { kind: ModKind::Kiln, id: "helper".into(), name: "helper".into(), from: Some(helper.clone()), to: helper,
            switch_on: true });
        let id = updated(w.switch(&ready));
        assert_eq!((on(&w, "lib"), on(&w, "helper")), (Some(true), Some(true)));
        // a mod that was only switched on has no version to go back to
        assert_eq!(before::preview(&w.dirs, id).unwrap().mods.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["stacks"]);
        assert_eq!(before::latest_for(&w.dirs, &w.pid(), ModKind::Kiln, "helper").unwrap(), None);
        w.set("lib.json", "kept when it leaves");
        if needed {
            let d = mod_src(&w.root, "uses-lib", "1.0.0");
            put(&d, "kiln.mod.json", br#"{ "id": "uses-lib", "name": "Uses lib", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both", "dependencies": { "lib": "*" } }"#);
            w.install(&d);
        }

        let u = w.undo(id, &[]).unwrap();
        assert_eq!(w.version("stacks"), "1.0.0");
        assert_eq!(on(&w, "helper"), Some(false));
        assert_eq!(u.mods.iter().filter(|m| m.id == "stacks").count(), 1);
        assert_eq!(on(&w, "lib"), needed.then_some(true), "{:?}", u.notes);
        assert_eq!(u.notes.iter().any(|n| n.contains("needs it")), needed, "{:?}", u.notes);
        assert_eq!(w.get("lib.json").as_deref(), Some("kept when it leaves"));
    }
}

#[test]
fn a_profiles_own_data_folder_is_copied_too() {
    let w = world("own-data");
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    let mut p = profile::get(&w.dirs, &w.pid()).unwrap();
    p.data_dir = profile::DataDirMode::Profile;
    profile::save(&w.dirs, &p).unwrap();
    let data = w.dirs.profile(&w.pid()).join("data/stacks");
    put(&data, "book.db", b"data one");
    let id = w.update(&[("stacks", "2.0.0")]);
    put(&data, "book.db", b"data two");
    assert_eq!(before::preview(&w.dirs, id).unwrap().mods[0].data, DataState::Changed);
    w.undo(id, &["kiln/stacks"]).unwrap();
    assert_eq!(text(&data, "book.db").as_deref(), Some("data one"));
}

/// Shroudtopia's mods share one settings file: only the mod's own entry is copied and comes back.
#[test]
fn shroudtopias_shared_file_gives_back_only_the_mods_own_entry() {
    let w = world("shroudtopia");
    w.install(&mod_src(&w.root, "stacks", "1.0.0"));
    let at = |version: &str, fill: &str| profile::ProfileMod { id: "flight".into(), version: version.into(), hash: format!("kdh1:{}", fill.repeat(64)),
        enabled: true };
    let (v1, v2) = (at("1.0.0", "a"), at("2.0.0", "b"));
    let as_ref = |m: &profile::ProfileMod| LibraryRef { kind: ModKind::Shroudtopia, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    let mut p = profile::get(&w.dirs, &w.pid()).unwrap();
    p.mods.shroudtopia = vec![v1.clone()];
    let p = profile::save(&w.dirs, &p).unwrap();
    let file = "shroudtopia/shroudtopia.json";
    w.set(file, r#"{"mods":{"Flight":{"speed":1},"other":{"x":1}}}"#);
    before::take(&w.dirs, &p.id, std::slice::from_ref(&w.g.path), &[before::Change { kind: ModKind::Shroudtopia, id: "flight".into(), from: as_ref(&v1),
        to: as_ref(&v2) }]).unwrap();
    let change = |from: &profile::Profile, to: &profile::ProfileMod| {
        let mut after = from.clone();
        after.mods.shroudtopia = vec![to.clone()];
        let prepared = kept::prepare_saved(&w.dirs, from, &after);
        let saved = profile::save(&w.dirs, &after).unwrap();
        prepared.commit();
        saved
    };
    let p = change(&p, &v2);
    w.set(file, r#"{"mods":{"Flight":{"speed":2},"other":{"x":2}}}"#);
    let value = || serde_json::from_str::<serde_json::Value>(&w.get(file).unwrap()).unwrap();
    let p = change(&p, &v1);
    assert_eq!((&value()["mods"]["Flight"]["speed"], &value()["mods"]["other"]["x"]), (&1.into(), &2.into()));
    change(&p, &v2);
    assert_eq!(value()["mods"]["Flight"]["speed"], 2);
}

/// The player picked the old version by hand (its settings came back, the data stayed), then takes Undo with the data
/// from before: only the data is exchanged.
#[test]
fn the_data_from_before_comes_back_even_when_the_old_version_is_already_there() {
    let w = world("data-only");
    let id = rewritten(&w);
    w.go_to_kept("stacks");
    old_settings(&w);
    assert_eq!(data_of(&w).0.as_deref(), Some("data two"));
    w.set("stacks.json", "one, changed since going back");
    let u = w.undo(id, &["kiln/stacks"]).unwrap();
    assert_eq!(data_of(&w), (Some("data one".into()), None), "{u:?}");
    assert_eq!(w.get("stacks.json").as_deref(), Some("one, changed since going back"), "the settings stay: {u:?}");
    // the newer version still has its own settings, and the data that was exchanged is kept
    assert!(!holding(&w.dirs.root.join("updates"), "data two").is_empty());
    w.go_to_kept("stacks");
    assert_eq!(w.version("stacks"), "2.0.0");
    new_settings(&w);
}

/// A version's settings still wait to be put back when an update copies the mod: the copy holds that version's
/// settings and the data as it is now.
#[test]
fn a_copy_made_while_settings_wait_has_todays_data() {
    let w = world("waiting");
    let first = rewritten(&w);
    before::stop_undo_for_tests(Some(UndoStep::Saved));
    assert!(catch_unwind(AssertUnwindSafe(|| w.undo(first, &[]))).is_err());
    assert_eq!(w.version("stacks"), "1.0.0");
    new_settings(&w); // nothing is back yet
    put(&w.data("stacks"), "book.db", b"data since");
    let second = w.update(&[("stacks", "3.0.0")]);
    put(&w.data("stacks"), "book.db", b"data three");
    w.undo(second, &["kiln/stacks"]).unwrap();
    assert_eq!(data_of(&w).0.as_deref(), Some("data since"));
    // 1.0.0's own settings, which were still waiting
    old_settings(&w);
}

/// A second profile with the same mod.
fn second_profile(w: &World, name: &str, data_dir: profile::DataDirMode) -> String {
    let mods = profile::get(&w.dirs, &w.pid()).unwrap().mods;
    let mut p = profile::create(&w.dirs, name, None).unwrap();
    (p.mods, p.data_dir) = (mods, data_dir);
    profile::save(&w.dirs, &p).unwrap().id
}

/// The shared data is in the game's folder, which may have another profile loaded by the time the player goes back.
#[test]
fn data_in_a_game_that_has_another_profile_now_comes_back_too() {
    let w = world("other-loaded");
    let id = rewritten(&w);
    let mine = w.pid();
    let other = profile::create(&w.dirs, "Empty", None).unwrap().id;
    profile::activate(&w.dirs, &other, &w.g).unwrap();
    assert_eq!(w.pid(), other);
    assert_eq!(before::preview(&w.dirs, id).unwrap().mods[0].data, DataState::Changed);
    let key = ["kiln/stacks".to_string()];
    let e = before::undo(&w.dirs, None, &|_| Ok(true), id, &key).unwrap_err();
    assert_eq!(e.code, ErrorCode::GameRunning, "that game may be writing the data: {e:?}");
    assert_eq!(data_of(&w).0.as_deref(), Some("data two"));

    before::undo(&w.dirs, None, &not_running, id, &key).unwrap();
    assert_eq!(profile::get(&w.dirs, &mine).unwrap().mods.kiln[0].version, "1.0.0");
    assert_eq!(data_of(&w), (Some("data one".into()), None));
    assert_eq!(text(&w.dirs.profile(&mine), "config/stacks.json").as_deref(), Some("one"));
}

#[test]
fn data_on_a_drive_that_is_not_there_is_said_and_the_rest_can_still_go_back() {
    let w = world("no-drive");
    let id = rewritten(&w);
    let (mine, away) = (w.pid(), w.root.join("unplugged"));
    std::fs::rename(&w.g.path, &away).unwrap();
    let undo = |data: &[String]| before::undo(&w.dirs, None, &not_running, id, data);
    let e = undo(&["kiln/stacks".into()]).unwrap_err();
    assert!(e.code == ErrorCode::NotFound && e.message.contains("Connect that drive"), "{e:?}");
    assert_eq!(profile::get(&w.dirs, &mine).unwrap().mods.kiln[0].version, "2.0.0");
    undo(&[]).unwrap();
    assert_eq!(profile::get(&w.dirs, &mine).unwrap().mods.kiln[0].version, "1.0.0");
    assert_eq!(text(&w.dirs.profile(&mine), "config/stacks.json").as_deref(), Some("one"));
    std::fs::rename(&away, &w.g.path).unwrap();
    assert_eq!(data_of(&w).0.as_deref(), Some("data two"), "today's data stays");
}

#[test]
fn the_preview_names_the_profiles_that_share_the_data() {
    let w = world("sharers");
    let id = rewritten(&w);
    second_profile(&w, "Duo", profile::DataDirMode::Shared);
    second_profile(&w, "On its own", profile::DataDirMode::Profile);
    profile::create(&w.dirs, "Without the mod", None).unwrap();
    assert_eq!(before::preview(&w.dirs, id).unwrap().mods[0].data_also, ["Duo"]);

    let mut p = profile::get(&w.dirs, &w.pid()).unwrap();
    p.data_dir = profile::DataDirMode::Profile;
    profile::save(&w.dirs, &p).unwrap();
    assert!(before::preview(&w.dirs, id).unwrap().mods[0].data_also.is_empty());
}

/// Settings wait to be put back, and the next switch is cut off before its save: they still wait.
#[test]
fn settings_that_wait_survive_a_switch_that_never_happened() {
    for step in [apply::Step::Journaled, apply::Step::KeptPrepared] {
        let w = world(&format!("waits-{step:?}"));
        let first = rewritten(&w);
        before::stop_undo_for_tests(Some(UndoStep::Saved));
        assert!(catch_unwind(AssertUnwindSafe(|| w.undo(first, &[]))).is_err());
        new_settings(&w); // nothing is back yet
        let ready = w.downloaded(&[("stacks", "3.0.0")]);
        apply::stop_for_tests(Some(step));
        assert!(catch_unwind(AssertUnwindSafe(|| w.switch(&ready))).is_err(), "{step:?} was not reached");
        w.recover_update();
        assert_eq!(w.version("stacks"), "1.0.0", "{step:?}");
        before::recover(&w.dirs, &not_running).unwrap();
        old_settings(&w);
        w.go_to_kept("stacks");
        new_settings(&w);
    }
}

/// The copies of a deleted profile are not a new one's, even when it has the same id.
#[test]
fn a_new_profile_with_the_same_id_has_nothing_to_go_back_to() {
    let w = world("same-id");
    let id = rewritten(&w);
    let mine = profile::get(&w.dirs, &w.pid()).unwrap();
    let other = profile::create(&w.dirs, "Empty", None).unwrap().id;
    profile::activate(&w.dirs, &other, &w.g).unwrap();
    profile::delete(&w.dirs, &mine.id).unwrap();
    let mut again = profile::create(&w.dirs, &mine.name, None).unwrap();
    assert_eq!(again.id, mine.id, "the id is used again");
    again.mods = mine.mods.clone();
    let again = profile::save(&w.dirs, &again).unwrap();
    put(&w.dirs.profile(&again.id), "config/stacks.json", b"the new one's");
    assert_eq!(before::preview(&w.dirs, id).unwrap_err().code, ErrorCode::NotFound);
    assert_eq!(before::undo(&w.dirs, None, &not_running, id, &[]).unwrap_err().code, ErrorCode::NotFound);
    assert_eq!(before::latest_for(&w.dirs, &again.id, ModKind::Kiln, "stacks").unwrap(), None);
    // and an ordinary change of version puts none of them back
    let old = w.import(&mod_src(&w.root, "stacks", "1.0.0"), ModKind::Kiln);
    kept::rollback(&w.dirs, None, &again.id, ModKind::Kiln, "stacks", Some(&kept::VersionRef { version: old.version, hash: old.hash })).unwrap();
    assert_eq!(profile::get(&w.dirs, &again.id).unwrap().mods.kiln[0].version, "1.0.0");
    assert_eq!(text(&w.dirs.profile(&again.id), "config/stacks.json").as_deref(), Some("the new one's"));
}

/// The mods are back, and only the list of updates cannot be written: that is no failed Undo, and the next start
/// finishes it.
#[test]
#[cfg(unix)]
fn an_undo_that_cannot_be_written_down_is_done_and_finished_later() {
    use std::os::unix::fs::PermissionsExt;
    let w = world("unwritten");
    let id = rewritten(&w);
    let folder = w.dirs.root.join("updates");
    let mode = |m: u32| std::fs::set_permissions(&folder, std::fs::Permissions::from_mode(m)).unwrap();
    mode(0o555);
    let undone = w.undo(id, &[]);
    mode(0o755);
    let undone = undone.unwrap();
    assert!(undone.notes.iter().any(|n| n.contains("couldn't write it down")), "{:?}", undone.notes);
    assert_eq!((w.version("stacks").as_str(), w.entry(id).undone), ("1.0.0", false));
    old_settings(&w);
    before::recover(&w.dirs, &not_running).unwrap();
    assert!(w.entry(id).undone);
    old_settings(&w);
}

#[test]
fn a_damaged_note_of_an_undo_stops_nothing() {
    let w = world("damaged");
    let id = rewritten(&w);
    put(&w.dirs.root, "updates/before/undo.json", b"{");
    assert!(before::recover(&w.dirs, &not_running).unwrap().is_empty());
    put(&w.dirs.root, "updates/before/undo.json", b"{");
    w.undo(id, &[]).unwrap();
    old_settings(&w);
}
