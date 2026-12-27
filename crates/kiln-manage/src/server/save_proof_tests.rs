//! Stops that hung after their save, with the log lines of the one of 2026-12-25 whose logs are kept, and what must not pass for one.
use super::*;

pub(crate) const WORLD: &str = "5f49938c-09b6-467a-8366-67560a2c04ec";

/// A world file as the game writes it: header, blobs, the directory.
fn container(revision: u32, unix: u32, blobs: &[(&str, usize)]) -> Vec<u8> {
    let mut b = vec![0u8; 0x30];
    b[..4].copy_from_slice(b"SV2C");
    b[0x0C..0x1C].copy_from_slice(&[0x8c, 0x93, 0x49, 0x5f, 0xb6, 0x09, 0x7a, 0x46, 0x83, 0x66, 0x67, 0x56, 0x0a, 0x2c, 0x04, 0xec]);
    b[0x1C..0x20].copy_from_slice(&revision.to_le_bytes());
    b[0x20..0x24].copy_from_slice(&unix.to_le_bytes());
    let mut offsets = Vec::new();
    for (_, size) in blobs {
        offsets.push(b.len() as u32);
        b.resize(b.len() + size, 7);
    }
    b.resize(b.len().next_multiple_of(16), 0);
    let at = b.len() as u32 - 0x28;
    let mut name = 20 * blobs.len() as u32;
    for (i, (n, size)) in blobs.iter().enumerate() {
        for v in [name - 20 * i as u32, n.len() as u32, offsets[i], *size as u32, 0xABCD] {
            b.extend_from_slice(&v.to_le_bytes());
        }
        name += n.len() as u32;
    }
    blobs.iter().for_each(|(n, _)| b.extend_from_slice(n.as_bytes()));
    let size = b.len() as u32;
    b[0x08..0x0C].copy_from_slice(&size.to_le_bytes());
    b[0x28..0x2C].copy_from_slice(&at.to_le_bytes());
    b[0x2C..0x30].copy_from_slice(&(blobs.len() as u32).to_le_bytes());
    b
}

fn world(revision: u32, unix: u32) -> Vec<u8> {
    container(revision, unix, &[("world_metadata", 133), ("base00", 301)])
}

/// The names and sizes of a real server's world (2026-12-25) give that file's own length and directory offset.
#[test]
fn the_made_up_world_is_like_a_real_one() {
    let blobs = [
        ("world_metadata", 133), ("base00", 20601), ("entity_chunk00", 273), ("snapping", 41), ("miscellaneous", 51), ("world_knowledge", 57),
        ("weather", 1250), ("logic", 34), ("chunk_persistent_data", 40907),
    ];
    let b = container(2, 1798190060, &blobs);
    assert_eq!((b.len(), &b[0x28..0x2C]), (63691, &63368u32.to_le_bytes()[..]));
    let f = std::env::temp_dir().join(format!("km-save-proof-real-{}.ksd", crate::util::uuid_v4().unwrap()));
    std::fs::write(&f, b).unwrap();
    assert!(whole_world(&f).is_some());
    std::fs::remove_file(&f).unwrap();
}

const RUNNING: &str = "[I 00:00:18,003] [game_server] Switching state from LoadEcsScene to Run after 541.15 ms\n\
    [I 00:02:06,101] [server] Bad Performance 17,439 us (peak: 35,912 us)\n";
const BEGAN: &str = "[I 00:02:06,166] [app] Trigger gameflow shutdown, exit: Ctrl_C\n\
    [I 00:02:06,167] [app] start destruction step StartGame\n\
    [I 00:02:06,190] [game_server] Switching state from Run to Shutdown after 108.19 s\n";
const LEFT: &str = "[I 00:02:06,319] [game_server] Switching state from Shutdown to Destroy after 128.45 ms\n\
    [I 00:02:06,877] [app] start destruction step Init_SaveDataSystem\n";
const STEAM: &str = "[I 00:02:07,042] [app] start destruction step Init_AsyncIoSystem\n\
    [I 00:02:07,042] [app] start destruction step Init_Steamworks\n";
const KILN_AUTOSAVE: &str = "[I 09:14:02.050] [service:kiln-saves.dll] saves: world written: revision 17, world0.ksd, header ok (rev 17, 1798190042), \
    37.1 ms after the request (autosave save #8, Save2Thread 628)\n";
const KILN_WRITTEN: &str = "[I 09:14:20.195] [service:kiln-saves.dll] saves: world written: revision 18, world0.ksd, header ok (rev 18, \
    1798190060), 20.1 ms after the request (shutdown save #11, Save2Thread 628)\n";
const DATA: &str = "0000000018-1798190060.json";

/// A server's folder that saved revision 17 a while ago and runs.
pub(crate) struct Server {
    pub dir: PathBuf,
}

fn append(p: PathBuf, text: &str) {
    use std::io::Write;
    std::fs::OpenOptions::new().create(true).append(true).open(p).unwrap().write_all(text.as_bytes()).unwrap();
}

impl Server {
    pub fn new(name: &str) -> Self {
        let dir = std::env::temp_dir().join(format!("km-save-proof-{name}-{}", crate::util::uuid_v4().unwrap()));
        for d in ["savegame/backup", "logs", "kiln/logs"] {
            std::fs::create_dir_all(dir.join(d)).unwrap();
        }
        let s = Self { dir };
        s.game(RUNNING);
        s.kiln(KILN_AUTOSAVE);
        s.world(17, 1798190042);
        s.data("0000000017-1798190042.json");
        s
    }

    pub fn log(&self) -> PathBuf {
        self.dir.join("logs/enshrouded_server.log")
    }

    fn game(&self, text: &str) {
        append(self.log(), text);
    }

    fn kiln(&self, text: &str) {
        append(self.dir.join("kiln/logs/kiln.log"), text);
    }

    fn world(&self, revision: u32, unix: u32) {
        std::fs::write(self.dir.join("savegame/world0.ksd"), world(revision, unix)).unwrap();
    }

    fn data(&self, name: &str) {
        let d = self.dir.join("kiln/data/worlds").join(WORLD).join("manifests");
        std::fs::create_dir_all(&d).unwrap();
        std::fs::write(d.join(name), b"{}").unwrap();
    }

    fn save(&self) {
        self.data(DATA);
        self.world(18, 1798190060);
        self.kiln(KILN_WRITTEN);
    }

    /// The whole stop up to the step that hangs, with its save or without one.
    pub fn stop(&self, saved: bool) {
        self.game(BEGAN);
        if saved {
            self.save();
        }
        self.game(LEFT);
        self.game(STEAM);
    }

    fn watch(&self) -> Watch {
        Watch::new(&self.dir, self.dir.join("savegame"), self.log())
    }
}

impl Drop for Server {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.dir);
    }
}

#[test]
fn a_save_is_proven_when_the_last_fact_is_there() {
    let s = Server::new("proven");
    let mut w = s.watch();
    let mut then = |what: &str, step: &dyn Fn()| {
        step();
        w.look(0);
        (what.to_string(), w.proven())
    };
    let missing = [
        then("a running server", &|| ()),
        then("the stop began", &|| s.game(BEGAN)),
        then("the world file is new", &|| s.world(18, 1798190060)),
        then("Kiln says so", &|| s.kiln(KILN_WRITTEN)),
        then("the game left its Shutdown state; the mods' data is missing", &|| s.game(LEFT)),
        then("another timeline's data of the same revision", &|| s.data("0000000018-1798000000.json")),
    ];
    for (what, p) in missing {
        assert_eq!(p, None, "{what}");
    }
    let p = then("staged", &|| s.data("0000000018.pending.json")).1.expect("saved");
    assert_eq!((p.world.as_str(), p.revision, p.unix), (WORLD, 18, 1798190060));
    assert_eq!(p.text(), format!("world0.ksd, revision 18, {}, 2026-12-25 09:14:20Z", crate::util::human_size(p.bytes)));
    assert!(p.hung_text().starts_with("the world is saved (world0.ksd, revision 18, ") && p.hung_text().ends_with("so Kiln ended it"), "{}", p.hung_text());
}

/// Every one of these is the stop of `a_save_is_proven...` with one thing wrong.
#[test]
fn what_is_not_this_stops_whole_save_is_not_proven() {
    type Case = (&'static str, fn(&Server));
    const FAILED: &str = "[W 09:14:21.000] [service:kiln-saves.dll] saves: world write #12 FAILED (result 11, shutdown save #11); the game retries\n";
    const BEHIND: &str = "[W 09:14:20.190] [service:kiln-saves.dll] saves: the world write of revision 18 waited 5900 ms for Kiln.Saves' writer and went \
        ahead for the shutdown (staging 3 of 4 on disk); a crash before the writer finishes loads an older generation of mod data\n";
    let cases: [Case; 14] = [
        ("no save at all", |s| s.game(LEFT)),
        ("the game still is in its Shutdown state", |s| s.save()),
        ("a server without Kiln", |s| { s.data(DATA); s.world(18, 1798190060); s.game(LEFT) }),
        ("only an autosave was written", |s| {
            s.data(DATA);
            s.world(18, 1798190060);
            s.kiln(&KILN_WRITTEN.replace("shutdown save", "autosave save"));
            s.game(LEFT)
        }),
        ("the last write failed", |s| { s.save(); s.kiln(FAILED); s.game(LEFT) }),
        ("a later write left another revision", |s| { s.save(); s.world(19, 1798190061); s.game(LEFT) }),
        ("the file is of another time", |s| { s.save(); s.world(18, 1798190061); s.game(LEFT) }),
        ("Kiln's writer was behind", |s| { s.kiln(BEHIND); s.save(); s.game(LEFT) }),
        ("a mod that logs Kiln's words", |s| {
            s.data(DATA);
            s.world(18, 1798190060);
            s.kiln(&KILN_WRITTEN.replace("[service:kiln-saves.dll]", "[mod:x] [service:kiln-saves.dll]"));
            s.game(LEFT)
        }),
        ("the game: a save failed", |s| { s.save(); s.game("[W 00:02:06,200] [server] Failed to Save. Retry 1\n"); s.game(LEFT) }),
        ("the game: it gave up waiting", |s| { s.save(); s.game(&LEFT.replace("128.45 ms", "10.01 s")) }),
        ("the game: a time nobody knows", |s| { s.save(); s.game(&LEFT.replace("128.45 ms", "2 min")) }),
        ("the file is cut", |s| {
            s.save();
            let w = world(18, 1798190060);
            std::fs::write(s.dir.join("savegame/world0.ksd"), &w[..w.len() - 1]).unwrap();
            s.game(LEFT)
        }),
        ("the file is another world's", |s| {
            s.save();
            let mut w = world(18, 1798190060);
            w[0x0C] ^= 1;
            std::fs::write(s.dir.join("savegame/world0.ksd"), w).unwrap();
            s.game(LEFT)
        }),
    ];
    for (what, stop) in cases {
        let s = Server::new("unproven");
        let mut w = s.watch();
        s.game(BEGAN);
        stop(&s);
        s.game(STEAM);
        w.look(0);
        assert_eq!(w.seen.step.as_deref(), Some(STEAM_STEP), "{what}: the logs were read");
        assert_eq!(w.proven(), None, "{what}");
    }
}

/// An earlier run or stop never speaks for this one: only what is logged from now on counts.
#[test]
fn what_was_logged_before_the_watch_does_not_count() {
    let s = Server::new("before");
    s.stop(true);
    let mut w = s.watch();
    w.look(0);
    assert!(!w.seen.began && w.proven().is_none());
    // the next run: the game empties its log, Kiln starts a new one
    std::fs::write(s.log(), RUNNING).unwrap();
    std::fs::rename(s.dir.join("kiln/logs/kiln.log"), s.dir.join("kiln/logs/kiln.prev.log")).unwrap();
    w.look(0);
    assert!(!w.seen.began && w.seen.written.is_none());
    s.game(BEGAN);
    s.data("0000000019.pending.json");
    s.world(19, 1798190100);
    s.kiln(&KILN_WRITTEN.replace("revision 18", "revision 19").replace("rev 18", "rev 19").replace("1798190060", "1798190100"));
    s.game(LEFT);
    w.look(0);
    assert_eq!(w.proven().map(|p| p.revision), Some(19), "{:?}", w.seen);
}

/// A player who leaves while the server stops can bring one more save after the shutdown's, and a slow writer hours ago says
/// nothing about this save.
#[test]
fn the_last_save_may_follow_the_shutdowns() {
    let s = Server::new("player");
    let mut w = s.watch();
    s.kiln("[W 08:00:00.000] [service:kiln-saves.dll] saves: the world write of revision 5 waited 6000 ms for Kiln.Saves' writer and went ahead \
        (staging 3 of 4 on disk); a crash before the writer finishes loads an older generation of mod data\n");
    s.game(BEGAN);
    s.save();
    s.data("0000000019.pending.json");
    s.world(19, 1798190061);
    s.kiln("[I 09:14:20.300] [service:kiln-saves.dll] saves: world written: revision 19, world0.ksd, header ok (rev 19, 1798190061), 30.0 ms \
        after the request (player left save #12, Save2Thread 628)\n");
    s.game(LEFT);
    w.look(0);
    assert_eq!(w.proven().map(|p| p.revision), Some(19), "{:?}", w.seen);
}

#[test]
fn a_world_file_is_whole_or_nothing() {
    let s = Server::new("whole");
    let f = s.dir.join("savegame/world0.ksd");
    let good = world(18, 1798190060);
    assert_eq!(whole_world(&f).unwrap().revision, 17);
    for cut in [0, 3, 0x2F, 0x30, good.len() / 2, good.len() - 1] {
        std::fs::write(&f, &good[..cut]).unwrap();
        assert_eq!(whole_world(&f), None, "cut at {cut}");
    }
    let mut long = good.clone();
    long.push(0);
    std::fs::write(&f, long).unwrap();
    assert_eq!(whole_world(&f), None, "longer than its header says");
    let at = u32::from_le_bytes(good[0x28..0x2C].try_into().unwrap()) as usize;
    for (what, at, v) in [("the directory lies outside", 0x28, u32::MAX), ("too many blobs", 0x2C, 1000), ("no blob", 0x2C, 0), ("a blob that is longer", at + 40 + 12, 134), ("a blob elsewhere", at + 40 + 20 + 8, 0x30), ("the last blob is shorter", at + 40 + 20 + 12, 200)] {
        let mut b = good.clone();
        b[at..at + 4].copy_from_slice(&u32::to_le_bytes(v));
        std::fs::write(&f, b).unwrap();
        assert_eq!(whole_world(&f), None, "{what}");
    }
    std::fs::write(&f, good).unwrap();
    assert_eq!(whole_world(&f).unwrap().revision, 18);
}

/// A game that waits and writes nothing, for as long as this is there.
#[cfg(target_os = "linux")]
struct Idle(std::process::Child);

#[cfg(target_os = "linux")]
impl Idle {
    fn new() -> Self {
        Self(std::process::Command::new("sleep").arg("120").spawn().unwrap())
    }
}

#[cfg(target_os = "linux")]
impl Drop for Idle {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

#[cfg(target_os = "linux")]
#[test]
fn a_hang_after_the_save_ends_the_wait_once_nothing_is_written() {
    let (s, game) = (Server::new("hang"), Idle::new());
    let mut w = s.watch();
    let t0 = Instant::now();
    let end = std::thread::scope(|sc| {
        sc.spawn(|| {
            s.stop(true);
            std::thread::sleep(Duration::from_millis(2500));
            std::fs::create_dir_all(s.dir.join("kiln/state")).unwrap();
            std::fs::write(s.dir.join("kiln/state/x.json"), b"{}").unwrap(); // something still writes: the count starts again
        });
        wait_end(game.0.id(), &|| true, &mut w, Duration::from_secs(60))
    });
    assert!(matches!(&end, End::Hung(p) if p.revision == 18), "{end:?}");
    assert!(t0.elapsed() >= Duration::from_millis(2500) + 3 * LOOK_EVERY && t0.elapsed() < Duration::from_secs(30), "{:?}", t0.elapsed());
}

/// The clock of a suspended machine jumps: the looks count, not the time between them.
#[cfg(target_os = "linux")]
#[test]
fn looks_are_counted_not_time() {
    let (s, game) = (Server::new("looks"), Idle::new());
    let mut w = s.watch();
    s.stop(true);
    w.look(game.0.id());
    std::thread::sleep(LOOK_EVERY * (QUIET_LOOKS + 1));
    for n in 1..=QUIET_LOOKS {
        assert_eq!(w.poll(game.0.id(), false).is_some(), n == QUIET_LOOKS, "look {n}");
        assert_eq!(w.poll(game.0.id(), true), None, "not twice in a second");
        std::thread::sleep(LOOK_EVERY);
    }
}

#[cfg(target_os = "linux")]
#[test]
fn everything_else_gets_its_whole_time() {
    let game = Idle::new();
    let wait = Duration::from_secs(6);
    // (what, the game's process, how it stops, whether its save is proven at the end)
    let cases: [(&str, u32, fn(&Server), bool); 3] = [
        ("saved, but it hangs in another step", game.0.id(), |s| { s.game(BEGAN); s.save(); s.game(LEFT) }, true),
        ("saved, but nobody can see what it writes", u32::MAX, |s| s.stop(true), true),
        ("not saved", game.0.id(), |s| s.stop(false), false),
    ];
    for (what, pid, stop, proven) in cases {
        let s = Server::new("late");
        let mut w = s.watch();
        stop(&s);
        let t0 = Instant::now();
        let end = wait_end(pid, &|| true, &mut w, wait);
        assert!(t0.elapsed() >= wait, "{what}");
        assert!(matches!(&end, End::Late(p) if p.is_some() == proven), "{what}: {end:?}");
    }
}

#[test]
fn a_server_that_ends_by_itself_is_no_hang() {
    let s = Server::new("clean");
    let mut w = s.watch();
    s.stop(true);
    let t0 = Instant::now();
    assert_eq!(wait_end(0, &|| t0.elapsed() < Duration::from_millis(1500), &mut w, Duration::from_secs(30)), End::Itself);
}

#[test]
fn the_note_is_about_the_last_run_only() {
    let s = Server::new("note");
    let run_log = s.dir.join("srv.run.log");
    assert_eq!(read_note(&run_log, &s.log()), None);
    let save = whole_world(&s.dir.join("savegame/world0.ksd")).unwrap();
    write_note(&run_log, &save);
    assert!(s.dir.join("srv.run.hung-stop.json").is_file());
    let n = read_note(&run_log, &s.log()).expect("the last run");
    assert_eq!(n.save, save);
    assert!(n.text().starts_with("the world is saved (world0.ksd, revision 17, "), "{}", n.text());
    // the game wrote its log again since: another run
    let later = std::fs::File::options().append(true).open(s.log()).unwrap();
    later.set_modified(SystemTime::now() + Duration::from_secs(60)).unwrap();
    assert_eq!(read_note(&run_log, &s.log()), None);
    clear_note(&run_log);
    assert!(!note_path(&run_log).exists());
}

#[test]
fn the_games_durations() {
    let d = game_duration;
    assert_eq!(d("128.45 ms"), Some(Duration::from_micros(128_450)));
    assert_eq!(d("693.00 us"), Some(Duration::from_micros(693)));
    assert_eq!(d("10.02 s"), Some(Duration::from_millis(10_020)));
    for t in ["", "5", "x ms", "-1 s", "1 h"] {
        assert_eq!(d(t), None, "{t:?}");
    }
}
