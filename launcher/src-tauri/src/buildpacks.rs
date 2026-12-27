//! Data-only build packs (docs/kiln/build-packs.md, since 0.2.0-dev.32.15): the launcher keeps the packs of the game
//! folders it knows in step with the index on frostdev.io (kiln_manage::buildpacks::sync): every client install and
//! every server it runs from this computer, with Kiln installed. The index is read 20 s after the start and every two
//! hours; a game folder whose exe or Kiln changed (a game update on patch day, a Kiln update) is read again at the next
//! look, every ten minutes. A read that fails is tried again after 10 minutes, then 20, 40, 80 and every two hours; no
//! index on the host (404: none published yet) counts as a read that found nothing. Each sync's lines go to
//! launcher.log, only when they differ from the folder's last ones (a failure: its first time only); the Play page and
//! the server's page show what stands in and what Kiln withdrew (the game status' `build.pack`, the server status'
//! `pack`). The game itself never fetches. Nothing here holds up a start: the worker runs in its own thread.

use kiln_manage::buildpacks::{self, Target};
use std::collections::HashMap;
use std::path::PathBuf;
use std::time::{Duration, Instant};

/// How often the index is read when nothing changed.
pub const EVERY: Duration = Duration::from_secs(2 * 60 * 60);
/// How often the game folders are looked at (local reads only).
pub const LOOK: Duration = Duration::from_secs(10 * 60);
const FIRST: Duration = Duration::from_secs(20);
const TIMEOUT: Duration = Duration::from_secs(30);

/// One game folder to keep in step: its folder, side, the exe's sha256 and the installed Kiln's version.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct Folder {
    pub game: PathBuf,
    pub side: &'static str,
    pub sha256: String,
    pub kiln: String,
}

/// The game folders now: the launcher's client installs and its local servers, with Kiln installed (an install receipt).
pub fn folders() -> Vec<Folder> {
    let mut out = Vec::new();
    let mut add = |game: PathBuf, side: &'static str, exe: &str| {
        let Ok(Some(r)) = kiln_manage::install::read_receipt(&game) else { return };
        let Ok(sha) = kiln_manage::filecache::sha256(&game.join(exe)) else { return };
        let f = Folder { game, side, sha256: sha.to_ascii_lowercase(), kiln: r.runtime.version };
        if !out.contains(&f) {
            out.push(f);
        }
    };
    if let Ok(d) = crate::state::dirs() {
        for g in kiln_manage::game::known(&d).unwrap_or_default() {
            let side = if g.kind == kiln_manage::game::GameKind::Server { "server" } else { "client" };
            add(g.path.clone(), side, &g.exe);
        }
    }
    for s in kiln_manage::server::instance::list().unwrap_or_default() {
        if let Ok(dir) = s.local_dir() {
            add(dir.to_path_buf(), "server", kiln_manage::game::SERVER_EXE);
        }
    }
    out
}

/// What the worker keeps of a folder between looks: when it was last read, how many reads failed in a row, and the
/// lines it last wrote to launcher.log (the same lines are not written again).
#[derive(Debug, Clone, Default)]
pub struct Seen {
    pub at: Option<Instant>,
    pub fails: u32,
    pub said: Vec<String>,
}

/// How long a folder waits after its last read: [`EVERY`] after a read, and after `fails` failed reads in a row
/// [`LOOK`], then twice as long each time up to [`EVERY`] (10, 20, 40, 80 min, then two hours): no retry storm while
/// frostdev.io does not answer.
pub fn wait_after(fails: u32) -> Duration {
    if fails == 0 {
        return EVERY;
    }
    LOOK.saturating_mul(1u32 << (fails - 1).min(8)).min(EVERY)
}

/// One sync of one folder through `transport`: the lines for launcher.log (none when they are the ones it wrote last;
/// after a failure, a line only for the first of a row).
pub fn sync_one(transport: &dyn kiln_manage::net::Transport, f: &Folder, now: Instant, seen: &mut Seen) -> Vec<String> {
    let client = kiln_manage::net::Client::new(buildpacks::policy(), transport, &format!("kiln-launcher/{}", env!("CARGO_PKG_VERSION")));
    let target = Target { game: &f.game, side: f.side, sha256: &f.sha256, kiln: &f.kiln };
    seen.at = Some(now);
    match buildpacks::sync(&client, &target, &kiln_manage::util::now_rfc3339()) {
        Ok(r) => {
            seen.fails = 0;
            if r.lines == seen.said {
                return Vec::new();
            }
            seen.said = r.lines.clone();
            r.lines
        }
        Err(e) => {
            seen.fails = seen.fails.saturating_add(1);
            seen.said.clear();
            if seen.fails > 1 {
                return Vec::new();
            }
            vec![format!("the build pack index was not read ({}); nothing new was installed; trying again in {} min, then less often",
                         e.message, wait_after(1).as_secs() / 60)]
        }
    }
}

/// Which folders are due: new or changed since their last read (a new exe or Kiln is a new folder), or waited
/// [`wait_after`] their failures since it.
pub fn due(now: Instant, folders: &[Folder], seen: &HashMap<Folder, Seen>) -> Vec<Folder> {
    folders.iter()
        .filter(|f| seen.get(*f).and_then(|s| s.at.map(|at| (at, s.fails))).is_none_or(|(at, fails)| now.duration_since(at) >= wait_after(fails)))
        .cloned()
        .collect()
}

static WAKE: std::sync::LazyLock<WakeGate> = std::sync::LazyLock::new(WakeGate::new);
static STARTED: std::sync::Once = std::sync::Once::new();

struct WakeGate {
    generation: std::sync::Mutex<u64>,
    cv: std::sync::Condvar,
}

impl WakeGate {
    fn new() -> Self {
        Self { generation: std::sync::Mutex::new(0), cv: std::sync::Condvar::new() }
    }

    fn wake(&self) {
        let mut g = self.generation.lock().unwrap_or_else(|e| e.into_inner());
        *g = g.wrapping_add(1);
        self.cv.notify_all();
    }

    fn snapshot(&self) -> u64 {
        *self.generation.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn wait_next(&self, seen_gen: &mut u64, timeout: Duration) -> bool {
        let g = self.generation.lock().unwrap_or_else(|e| e.into_inner());
        if *g != *seen_gen {
            *seen_gen = *g;
            return true;
        }
        let (g, _) = self
            .cv
            .wait_timeout_while(g, timeout, |cur| *cur == *seen_gen)
            .unwrap_or_else(|e| e.into_inner());
        if *g != *seen_gen {
            *seen_gen = *g;
            return true;
        }
        false
    }
}

/// Wakes the build-packs worker so known game folders are checked promptly (e.g. when the live status feed reports
/// updated packs). Safe to call even before [`start`] has spawned the thread.
pub fn wake() {
    WAKE.wake();
}

/// The worker: in its own thread, for as long as the launcher runs.
pub fn start() {
    STARTED.call_once(|| {
        let _ = std::thread::Builder::new().name("kiln-build-packs".into()).spawn(|| {
            let mut seen_gen = WAKE.snapshot();
            let _ = WAKE.wait_next(&mut seen_gen, FIRST);
            let transport = kiln_manage::net::UreqTransport::with_timeouts(TIMEOUT, TIMEOUT);
            let mut seen: HashMap<Folder, Seen> = HashMap::new();
            loop {
                let now = Instant::now();
                let folders = folders();
                seen.retain(|f, _| folders.contains(f));
                for f in due(now, &folders, &seen) {
                    let s = seen.entry(f.clone()).or_default();
                    for l in sync_one(&transport, &f, now, s) {
                        crate::commands::app::launcher_log("packs", &format!("{}: {l}", f.game.display()));
                    }
                }
                if WAKE.wait_next(&mut seen_gen, LOOK) {
                    // Explicit wake (status feed reported updated packs): clear cooldown so folders re-check now.
                    seen.values_mut().for_each(|s| s.at = None);
                }
            }
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::net::fake::{FakeTransport, Reply};
    use kiln_manage::net::Method;

    #[test]
    fn wake_gate_wakes_waiter_promptly_and_resets_timeout() {
        let gate = std::sync::Arc::new(WakeGate::new());
        let mut seen = gate.snapshot();
        assert!(!gate.wait_next(&mut seen, Duration::from_millis(10)));

        let g2 = gate.clone();
        let handle = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(15));
            g2.wake();
        });
        let start = Instant::now();
        let woken = gate.wait_next(&mut seen, Duration::from_secs(5));
        handle.join().unwrap();
        assert!(woken);
        assert!(start.elapsed() < Duration::from_secs(1));
        assert!(!gate.wait_next(&mut seen, Duration::from_millis(10)));
    }

    fn folder(name: &str, sha: char) -> Folder {
        Folder { game: std::env::temp_dir().join(name), side: "server", sha256: sha.to_string().repeat(64), kiln: "0.2.0-dev.32.15".into() }
    }

    fn at(t: Instant, fails: u32) -> Seen {
        Seen { at: Some(t), fails, said: Vec::new() }
    }

    #[test]
    fn due_when_new_changed_or_waited_out() {
        let now = Instant::now();
        let (a, b) = (folder("a", 'a'), folder("b", 'b'));
        let mut seen = HashMap::new();
        assert_eq!(due(now, &[a.clone(), b.clone()], &seen).len(), 2, "never read: both");
        seen.insert(a.clone(), at(now, 0));
        seen.insert(b.clone(), at(now - EVERY, 0));
        assert_eq!(due(now, &[a.clone(), b.clone()], &seen), vec![b.clone()], "two hours old: again");
        // the game updated: another exe, a folder of its own
        let a2 = Folder { sha256: "c".repeat(64), ..a.clone() };
        assert_eq!(due(now, &[a2.clone()], &seen), vec![a2], "a new exe: at once");
    }

    #[test]
    fn failures_back_off_to_two_hours() {
        let waits: Vec<u64> = (0..8).map(|n| wait_after(n).as_secs() / 60).collect();
        assert_eq!(waits, vec![120, 10, 20, 40, 80, 120, 120, 120]);
        let now = Instant::now();
        let a = folder("a", 'a');
        let mut seen = HashMap::new();
        seen.insert(a.clone(), at(now - LOOK, 1));
        assert_eq!(due(now, std::slice::from_ref(&a), &seen).len(), 1, "one failure: the next look");
        seen.insert(a.clone(), at(now - LOOK, 2));
        assert!(due(now, std::slice::from_ref(&a), &seen).is_empty(), "two in a row: twenty minutes");
        seen.insert(a.clone(), at(now - 2 * LOOK, 2));
        assert_eq!(due(now, std::slice::from_ref(&a), &seen).len(), 1);
    }

    /// Owner 12-03: the Nexus Mods build of the launcher (`--no-default-features`: no self-update, distribution.rs)
    /// fetches build packs as every other build does; nothing here depends on the distribution. The library is the same in
    /// both builds, and in its tests it is the Nexus build (program.rs): `cargo test -p kiln-launcher-lib buildpacks`.
    #[test]
    fn nexus_build_fetches_build_packs_too() {
        use kiln_manage::hash::sha256_hex;
        use std::io::Write;
        let sha = "a".repeat(64);
        let game = std::env::temp_dir().join(format!("kiln-launcher-packs-{}-{}", crate::distribution::current().as_str(), std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        std::fs::create_dir_all(game.join("kiln/sigdb/builds/server")).unwrap();
        // a pack as buildpack.py makes it (stored, not deflated: the launcher's zip crate has no deflate here)
        let record = serde_json::json!({"sha256": sha, "side": "server", "record": 2, "verified": true}).to_string().into_bytes();
        let rel = format!("sigdb/builds/server/{sha}.json");
        let (id, created, kiln) = ("p-nexus", "2026-12-04T09:00:00Z", "0.2.0-dev.32.15");
        let manifest = serde_json::json!({"format": 1, "id": id, "created": created, "kiln": {"min": kiln, "max": kiln},
            "builds": [{"side": "server", "sha256": sha, "verified": true}],
            "files": [{"path": rel, "sha256": sha256_hex(&record), "size": record.len()}]}).to_string().into_bytes();
        let mut buf = std::io::Cursor::new(Vec::new());
        {
            let mut z = zip::ZipWriter::new(&mut buf);
            let o = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
            for (n, b) in [(rel.as_str(), &record), ("kiln-pack.json", &manifest)] {
                z.start_file(n, o).unwrap();
                z.write_all(b).unwrap();
            }
            z.finish().unwrap();
        }
        let data = buf.into_inner();
        let entry = serde_json::json!({"id": id, "file": format!("{id}.zip"), "sha256": sha256_hex(&data), "size": data.len(),
            "manifest_sha256": sha256_hex(&manifest), "created": created, "kiln": {"min": kiln, "max": kiln},
            "builds": [{"side": "server", "sha256": sha}], "withdrawn": false});
        let index = serde_json::json!({"format": 1, "updated": created, "packs": [entry]}).to_string();
        let t = FakeTransport::new();
        t.reply(Method::Get, buildpacks::INDEX_URL, Reply::json(200, &index));
        t.reply(Method::Get, &format!("{}{id}.zip", buildpacks::BASE_URL), Reply::bytes(200, &data));
        let f = Folder { game: game.clone(), side: "server", sha256: sha.clone(), kiln: kiln.into() };
        let mut seen = Seen::default();
        let lines = sync_one(&t, &f, Instant::now(), &mut seen);
        assert!(lines.iter().any(|l| l.contains("installed build pack p-nexus")), "{} build: {lines:?}", crate::distribution::current().as_str());
        assert!(t.sent().iter().all(|r| r.host == buildpacks::HOST) && t.sent().len() == 2, "the index and the pack, from frostdev.io");
        assert!(buildpacks::standing_in(&game, "server", &sha, kiln).is_some_and(|(e, verified)| e.id == id && verified));
        let _ = std::fs::remove_dir_all(&game);
    }

    #[test]
    fn one_get_to_frostdev_io_quiet_repeats_and_a_failure_changes_nothing() {
        let game = std::env::temp_dir().join(format!("kiln-launcher-packs-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        std::fs::create_dir_all(game.join("kiln/sigdb/builds/server")).unwrap();
        let f = Folder { game: game.clone(), ..folder("x", 'a') };
        let mut seen = Seen::default();
        let now = Instant::now();
        // today: no index published. One quiet line, no failure (the next read is two hours later), no folder made
        let t = FakeTransport::new();
        t.reply(Method::Get, buildpacks::INDEX_URL, Reply::status(404));
        let lines = sync_one(&t, &f, now, &mut seen);
        assert!(lines.len() == 1 && lines[0].contains("no build pack index is published yet"), "{lines:?}");
        assert_eq!(seen.fails, 0);
        assert!(!game.join("kiln/packs").exists());
        let sent = t.sent();
        assert_eq!(sent.len(), 1);
        assert_eq!(sent[0].host, buildpacks::HOST);
        assert!(sent[0].header("user-agent").is_some_and(|a| a.starts_with("kiln-launcher/")), "the tool and its version only");
        let t = FakeTransport::new();
        t.reply(Method::Get, buildpacks::INDEX_URL, Reply::status(404));
        assert!(sync_one(&t, &f, now, &mut seen).is_empty(), "the same answer again: nothing new in launcher.log");
        // an index: its lines
        let t = FakeTransport::new();
        t.reply(Method::Get, buildpacks::INDEX_URL, Reply::json(200, r#"{"format": 1, "updated": "2026-12-04T10:00:00Z", "packs": []}"#));
        assert!(sync_one(&t, &f, now, &mut seen).iter().any(|l| l.contains("no build pack for this game build")));
        // no answer: one line for the first failure, none for the next ones, and the waits grow
        for n in 1..=3 {
            let t = FakeTransport::new();
            t.reply(Method::Get, buildpacks::INDEX_URL, Reply::NotSent);
            let lines = sync_one(&t, &f, now, &mut seen);
            assert_eq!(seen.fails, n);
            assert_eq!(lines.len(), usize::from(n == 1), "{lines:?}");
            if n == 1 {
                assert!(lines[0].contains("nothing new was installed") && lines[0].contains("10 min"), "{lines:?}");
            }
        }
        let _ = std::fs::remove_dir_all(&game);
    }
}
