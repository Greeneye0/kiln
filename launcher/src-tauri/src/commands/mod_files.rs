//! OS file opens use the same UI drop path: .kiln mods go to the active profile; .kilnpack goes to Crucible's preview.
//! A double-click starts the launcher with the file (Windows `"<launcher>" "%1"`, the NSIS installer's association;
//! Linux `Exec=... %f`, the deb's and the AppImage's entries): when a launcher already runs, the file goes into its
//! inbox (`<data>/mod-file-inbox/`) and this process waits for a reader to claim it before ending; if that launcher
//! exits first, this start reclaims the file for its own window. With no running launcher it keeps it in memory. Either way
//! the window takes it with [`mod_package_files`] (shell/drop.tsx, every second) and hands it to the same flow as a
//! drop onto the window. Readers and the reclaiming start all take a queued file through one `Claim`, so exactly one
//! of them has it.
use kiln_manage::{Error, paths::DataDirs};
use std::{path::{Path, PathBuf}, sync::Mutex};
static HELD: Mutex<Vec<String>> = Mutex::new(Vec::new());

fn accepted(path: &str) -> bool {
    let p = Path::new(path);
    p.is_absolute() && (kiln_manage::mod_package::is_package(p)
        || p.extension().is_some_and(|s| s.eq_ignore_ascii_case(kiln_manage::modpack::pack::EXTENSION)))
}

/// Exactly one file, never launcher options embedded in an association invocation.
pub fn argument(args: &[String]) -> Result<Option<&str>, ()> {
    match args {
        [_, path] if accepted(path) => Ok(Some(path)),
        [_, flag, path] if flag == "--open-mod" && accepted(path) => Ok(Some(path)),
        _ if args.iter().skip(1).any(|s| s == "--open-mod" || accepted(s)) => Err(()),
        _ => Ok(None),
    }
}
fn inbox(d: &DataDirs) -> PathBuf { d.root.join("mod-file-inbox") }

/// Finder delivers file URLs to the running process instead of using command-line arguments.
#[cfg(target_os = "macos")]
pub(crate) fn opened(urls: &[tauri::Url]) {
    let mut held = HELD.lock().unwrap();
    for path in urls.iter().filter_map(|url| url.to_file_path().ok()) {
        if let Some(p) = path.to_str().filter(|p| accepted(p)) { held.push(p.into()); }
    }
}

/// Before the data gate: only hand off to a running launcher when its folder explicitly permits it. Otherwise keep
/// the path in memory for this window, as kiln:// links do. No package is opened or code loaded here.
pub fn entry(path: &str) -> bool {
    if let Some(d) = crate::folder::handoff_dirs() && hand_off(&d, path) {
        return false;
    }
    HELD.lock().unwrap().push(path.into());
    true
}

/// True: the launcher that runs with `d` (it holds Crucible's instance lock) has the file in its inbox. False: none
/// runs, the inbox could not be written, or that launcher ended while the file was queued (then the file is taken back,
/// as kiln:// links do, so it never waits in the inbox for a later start).
fn hand_off(d: &DataDirs, path: &str) -> bool {
    hand_off_with(d, path, || std::thread::sleep(std::time::Duration::from_millis(25)))
}

fn hand_off_with(d: &DataDirs, path: &str, mut wait: impl FnMut()) -> bool {
    use kiln_manage::crucible::links::{Found, find_instance};
    if !matches!(find_instance(d), Ok(Found::Running)) {
        return false;
    }
    let dir = inbox(d);
    let queued = (|| -> Result<PathBuf, Error> {
        kiln_manage::engine_mods::refuse_symlink_path(&d.root, &dir)?;
        std::fs::create_dir_all(&dir)?;
        let p = dir.join(format!("{}.json", kiln_manage::util::uuid_v4()?));
        kiln_manage::util::write_atomic_exclusive(&p, &serde_json::to_vec(path)?)?;
        Ok(p)
    })();
    let Ok(p) = queued else { return false };
    loop {
        if claimed(&p) || std::fs::symlink_metadata(&p).is_err_and(|e| e.kind() == std::io::ErrorKind::NotFound) {
            return true; // a reader claimed it
        }
        if matches!(find_instance(d), Ok(Found::Running)) {
            // A second lock probe is not an acknowledgement: that process can exit
            // immediately after it. Stay until a reader claims the file or it exits.
            wait();
            continue;
        }
        // Gone meanwhile: take the file back through the same claim a reader makes.
        return !reclaim(&p);
    }
}

/// How long a queued file stays valid; older ones are dropped unread. A claim or a `.reading` file this old was left by
/// a reader that died, and is removed.
const STALE: std::time::Duration = std::time::Duration::from_secs(3600);

fn fresh(m: &std::fs::Metadata) -> bool {
    m.modified().ok().and_then(|t| t.elapsed().ok()).is_some_and(|age| age < STALE)
}

/// Past [`STALE`]. A time in the future is not: a clock set back must not clear a claim someone holds. A file system
/// without modification times is: no queued file is [`fresh`] there, so nothing is ever read and a cleared claim cannot
/// let a file be read twice, while keeping it would strand its file for good.
fn stale(m: &std::fs::Metadata) -> bool {
    m.modified().map_or(true, |t| t.elapsed().is_ok_and(|age| age >= STALE))
}

/// The right to move one queued `<id>.json` off its name: `<id>.claim` beside it, made with `create_new`
/// (`O_CREAT|O_EXCL`, Windows `CREATE_NEW`), which exactly one caller can do on every system. A rename alone is no such
/// claim on Windows: it moves the file a handle opened, even after another reader's rename moved it, so several renames
/// of one name all succeed. Dropping a claim (also on a panic) releases it.
struct Claim(PathBuf);

impl Claim {
    fn take(queued: &Path) -> std::io::Result<Self> {
        let marker = queued.with_extension(CLAIM);
        std::fs::OpenOptions::new().write(true).create_new(true).open(&marker)?;
        Ok(Self(marker))
    }
}

impl Drop for Claim {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}

const CLAIM: &str = "claim";
const READING: &str = "reading";

fn claimed(queued: &Path) -> bool {
    std::fs::symlink_metadata(queued.with_extension(CLAIM)).is_ok()
}

/// The sender's recovery after the launcher exited: true when this start has the file back (it was still queued and
/// unclaimed). False when a reader has it, or the claim or removal failed: then it stays with the inbox rather than
/// being delivered twice. The claim is released either way, as nothing was read here.
fn reclaim(queued: &Path) -> bool {
    let Ok(_claim) = Claim::take(queued) else { return false };
    std::fs::remove_file(queued).is_ok()
}

/// Everything queued for this launcher's window, oldest first among the inbox's files (each read once, then removed);
/// anything stale, linked, too big or not a mod or modpack path is dropped unread. A file another reader claimed is
/// left to it; a [`STALE`] claim or `.reading` file (its reader died) is removed.
fn take_inbox(d: &DataDirs) -> Result<Vec<String>, Error> {
    take_inbox_with(d, |_| {})
}

fn take_inbox_with(d: &DataDirs, mut before_delivery: impl FnMut(&Path)) -> Result<Vec<String>, Error> {
    let dir = inbox(d);
    kiln_manage::engine_mods::refuse_symlink_path(&d.root, &dir)?;
    let mut files: Vec<(std::time::SystemTime, PathBuf)> = std::fs::read_dir(&dir).into_iter().flatten().flatten()
        .map(|e| (e.metadata().and_then(|m| m.modified()).unwrap_or(std::time::UNIX_EPOCH), e.path())).collect();
    files.sort();
    let mut out = Vec::new();
    for (_, p) in files {
        match p.extension().and_then(|s| s.to_str()) {
            Some("json") => {},
            // Left by a reader that died (or a launcher from before claims), or a sender's temporary file from a write it
            // did not finish: removed once stale, never piled up.
            Some(CLAIM | READING | "kiln-tmp") => { clear_stale(&p); continue }
            _ => continue,
        }
        let Ok(id) = kiln_manage::util::uuid_v4() else { continue };
        let reading = dir.join(format!("{id}.{READING}"));
        // Claim it, move it off its queued name, let the claim go: from then on only this reader has it. Another window
        // and this version's sender recovery take it through the claim too. A sender from before claims removes the
        // queued name without one; on Linux and macOS exactly one of that removal and this rename succeeds.
        if Claim::take(&p).and_then(|_claim| std::fs::rename(&p, &reading)).is_err() {
            continue; // someone else has it, or it stays queued for a later round
        }
        if std::fs::symlink_metadata(&reading).is_ok_and(|m| m.is_file() && !m.is_symlink() && m.len() < 65536 && fresh(&m))
            && let Ok(Some(path)) = kiln_manage::util::read_json::<String>(&reading)
            && accepted(&path)
        { before_delivery(&p); out.push(path); }
        let _ = std::fs::remove_file(reading); // else removed once stale
    }
    Ok(out)
}

/// Removes a [`STALE`] claim, `.reading` or temporary file. A claim's reader died before it moved the queued file (or
/// right after): a file still queued was never read, and is judged as any queued file is. It is no newer than its claim,
/// so it goes unread.
fn clear_stale(p: &Path) {
    if std::fs::symlink_metadata(p).is_ok_and(|m| stale(&m)) { let _ = std::fs::remove_file(p); }
}

fn take_pending(d: &DataDirs, held: &Mutex<Vec<String>>) -> Result<Vec<String>, Error> {
    let queued = take_inbox(d)?; // a refused inbox must not discard this start's held file
    let mut out = std::mem::take(&mut *held.lock().unwrap());
    out.extend(queued);
    Ok(out)
}

#[tauri::command]
pub async fn mod_package_files() -> Result<Vec<String>, Error> {
    crate::state::blocking(|| {
        let _writing = crate::state::writing();
        let d = crate::state::dirs()?; // nothing is consumed until the data gate is open
        take_pending(&d, &HELD)
    }).await
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn file_arguments_keep_mods_and_modpacks_distinct_and_reject_options() {
        let args = |xs: &[&str]| xs.iter().map(|s| s.to_string()).collect::<Vec<_>>();
        let dir = std::env::temp_dir();
        for name in ["a.kiln", "a.KILNPACK", "Better Torches 日本語.kiln"] {
            let file = dir.join(name);
            let p = file.to_str().unwrap();
            assert_eq!(argument(&args(&["kiln", p])), Ok(Some(p)));
            assert_eq!(argument(&args(&["kiln", "--open-mod", p])), Ok(Some(p)));
            assert!(argument(&args(&["kiln", "--open-mod", p, "--selftest"])).is_err());
            for other in ["--selftest", "--kiln-ctrl-c", "--deck", "kiln://crucible/H7QK-3MZP", "nxm://enshrouded/mods/1/files/2"] {
                assert!(argument(&args(&["kiln", p, other])).is_err());
                assert!(argument(&args(&["kiln", other, p])).is_err());
            }
        }
        assert!(argument(&args(&["kiln", "--open-mod", "/tmp/a.zip"])).is_err());
        assert_ne!(kiln_manage::mod_package::MIME, "application/vnd.kiln.pack+zip");
        // what the associations pass: the path alone (two files selected: one process each); never a relative path
        assert_eq!(argument(&args(&["kiln", "relative.kiln"])), Ok(None));
        let two = [dir.join("a.kiln"), dir.join("b.kiln")].map(|p| p.to_str().unwrap().to_owned());
        assert!(argument(&args(&["kiln", &two[0], &two[1]])).is_err());
    }

    #[test]
    fn concurrent_windows_claim_each_queued_file_once() {
        let root = std::env::temp_dir().join(format!("kiln-mod-readers-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.clone());
        std::fs::create_dir_all(inbox(&d)).unwrap();
        for i in 0..64 {
            std::fs::write(inbox(&d).join(format!("{i}.json")), serde_json::to_vec(root.join(format!("Mod {i} 日本語.kiln")).to_str().unwrap()).unwrap()).unwrap();
        }
        let ready = std::sync::Barrier::new(8);
        let mut got = std::thread::scope(|scope| {
            let workers: Vec<_> = (0..8).map(|_| scope.spawn(|| { ready.wait(); take_inbox(&d).unwrap() })).collect();
            workers.into_iter().flat_map(|worker| worker.join().unwrap()).collect::<Vec<_>>()
        });
        assert_eq!(got.len(), 64);
        got.sort();
        got.dedup();
        assert_eq!(got.len(), 64);
        assert_eq!(std::fs::read_dir(inbox(&d)).unwrap().count(), 0);
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Many readers race for one file at a time (a rename is no claim on Windows: it moves the file by a handle opened
    /// before another reader's rename, so several "win").
    #[test]
    fn readers_racing_for_one_file_deliver_it_once() {
        let root = std::env::temp_dir().join(format!("kiln-mod-race-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.clone());
        std::fs::create_dir_all(inbox(&d)).unwrap();
        let path = root.join("Torch 日本語.kiln").to_str().unwrap().to_owned();
        for round in 0..200 {
            std::fs::write(inbox(&d).join(format!("{round}.json")), serde_json::to_vec(&path).unwrap()).unwrap();
            let ready = std::sync::Barrier::new(8);
            let got: usize = std::thread::scope(|scope| {
                let readers: Vec<_> = (0..8).map(|_| scope.spawn(|| { ready.wait(); take_inbox(&d).unwrap().len() })).collect();
                readers.into_iter().map(|reader| reader.join().unwrap()).sum()
            });
            assert_eq!(got, 1, "round {round}: one queued file was delivered {got} times");
            assert_eq!(std::fs::read_dir(inbox(&d)).unwrap().count(), 0, "round {round}: the inbox kept files");
        }
        std::fs::remove_dir_all(root).unwrap();
    }

    /// The sender's recovery after the launcher exits races readers that are still taking the inbox: exactly one of
    /// them has the file.
    #[test]
    fn a_sender_recovering_while_readers_race_has_the_file_or_hands_it_off_once() {
        use std::sync::atomic::{AtomicBool, Ordering};
        let root = std::env::temp_dir().join(format!("kiln-mod-recover-race-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.clone());
        let path = root.join("Torch 日本語.kiln").to_str().unwrap().to_owned();
        for round in 0..100 {
            let mut running = kiln_manage::crucible::links::acquire_instance(&d).unwrap();
            assert!(running.is_some());
            let done = AtomicBool::new(false);
            let (handed, delivered) = std::thread::scope(|scope| {
                let readers: Vec<_> = (0..4).map(|_| scope.spawn(|| {
                    let mut got = 0;
                    loop {
                        let last = done.load(Ordering::SeqCst);
                        got += take_inbox(&d).unwrap().len();
                        if last { break got; }
                    }
                })).collect();
                let handed = hand_off_with(&d, &path, || drop(running.take()));
                done.store(true, Ordering::SeqCst);
                (handed, readers.into_iter().map(|reader| reader.join().unwrap()).sum::<usize>())
            });
            assert_eq!(delivered + usize::from(!handed), 1, "round {round}: handed {handed}, delivered {delivered}");
            assert!(take_inbox(&d).unwrap().is_empty());
        }
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn handoff_waits_for_a_claim_and_recovers_if_the_instance_exits() {
        for consumed in [false, true] {
            let root = std::env::temp_dir().join(format!("kiln-mod-shutdown-{consumed}-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&root);
            let d = DataDirs::at(root.clone());
            let mut running = kiln_manage::crucible::links::acquire_instance(&d).unwrap();
            let mut delivered = Vec::new();
            let mut waited = false;
            let path = root.join("Torch 日本語.kiln").to_str().unwrap().to_owned();
            let handed = hand_off_with(&d, &path, || {
                assert!(!waited, "the handoff did not finish after shutdown");
                waited = true;
                if consumed { delivered = take_inbox(&d).unwrap(); }
                drop(running.take()); // exit just after a probe said Running
            });
            assert!(waited, "a running lock alone was treated as delivery");
            assert_eq!(handed, consumed);
            assert_eq!(delivered.len() + usize::from(!handed), 1);
            assert!(take_inbox(&d).unwrap().is_empty());
            std::fs::remove_dir_all(root).unwrap();
        }
    }

    #[cfg(unix)]
    #[test]
    fn an_inbox_error_does_not_discard_this_starts_file() {
        let root = std::env::temp_dir().join(format!("kiln-mod-held-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.clone());
        std::fs::create_dir_all(&root).unwrap();
        let held = Mutex::new(vec![root.join("Torch 日本語.kiln").to_str().unwrap().to_owned()]);
        std::os::unix::fs::symlink(root.join("missing"), inbox(&d)).unwrap();
        assert!(take_pending(&d, &held).is_err());
        assert_eq!(held.lock().unwrap().len(), 1, "held file lost when the inbox was refused");
        std::fs::remove_file(inbox(&d)).unwrap();
        assert_eq!(take_pending(&d, &held).unwrap().len(), 1);
        assert!(take_pending(&d, &held).unwrap().is_empty());
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_sender_reclaiming_during_delivery_does_not_install_twice() {
        let root = std::env::temp_dir().join(format!("kiln-mod-reclaim-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.clone());
        std::fs::create_dir_all(inbox(&d)).unwrap();
        let path = root.join("Torch 日本語.kiln").to_str().unwrap().to_owned();
        // The sender observed the old instance exit and tries to keep the file locally: this one through the claim, and
        // one from before claims (an older launcher opened by the file association) by removing the queued name.
        let senders: [(&str, fn(&Path) -> bool); 2] = [("this", reclaim), ("an older", |queued| std::fs::remove_file(queued).is_ok())];
        for (sender, take_back) in senders {
            std::fs::write(inbox(&d).join("test.json"), serde_json::to_vec(&path).unwrap()).unwrap();
            let mut reclaimed = false;
            let got = take_inbox_with(&d, |queued| reclaimed = take_back(queued)).unwrap();
            assert_eq!(usize::from(reclaimed) + got.len(), 1, "{sender} sender and a reader both delivered the file");
            assert_eq!(std::fs::read_dir(inbox(&d)).unwrap().count(), 0, "the inbox kept files");
        }
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A sender from before claims races a reader: its recovery removes the queued name without a claim. Exactly one of
    /// them has the file, as before claims: the reader moves the file off that name before reading it, and a rename and
    /// a removal of one name cannot both succeed on Linux or macOS. (On Windows the two race as they did before claims.)
    #[cfg(unix)]
    #[test]
    fn an_older_senders_recovery_racing_a_reader_has_the_file_or_hands_it_off_once() {
        let root = std::env::temp_dir().join(format!("kiln-mod-old-sender-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.clone());
        std::fs::create_dir_all(inbox(&d)).unwrap();
        let path = root.join("Torch 日本語.kiln").to_str().unwrap().to_owned();
        for round in 0..400u64 {
            let queued = inbox(&d).join(format!("{round}.json"));
            std::fs::write(&queued, serde_json::to_vec(&path).unwrap()).unwrap();
            let ready = std::sync::Barrier::new(2);
            let (kept, delivered) = std::thread::scope(|scope| {
                let reader = scope.spawn(|| { ready.wait(); take_inbox(&d).unwrap().len() });
                ready.wait();
                // Land the removal at different points of the reader's round.
                let at = std::time::Instant::now() + std::time::Duration::from_micros(round % 100);
                while std::time::Instant::now() < at { std::hint::spin_loop(); }
                let kept = std::fs::remove_file(&queued).is_ok(); // the older sender keeps what it removed
                (kept, reader.join().unwrap())
            });
            assert_eq!(usize::from(kept) + delivered, 1, "round {round}: kept {kept}, delivered {delivered}");
            assert!(take_inbox(&d).unwrap().is_empty());
        }
        std::fs::remove_dir_all(root).unwrap();
    }

    /// A reader that died holding a claim strands its file only until the claim is stale: nobody reads it meanwhile, then
    /// the claim goes, and the file (older than its claim) goes unread. So do an orphaned stale claim, an old launcher's
    /// stale `.reading` file and a stale temporary file of a sender that died writing.
    #[test]
    fn a_dead_readers_claim_expires_and_its_file_goes_unread() {
        let root = std::env::temp_dir().join(format!("kiln-mod-stale-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let d = DataDirs::at(root.clone());
        std::fs::create_dir_all(inbox(&d)).unwrap();
        let queued = inbox(&d).join("dead.json");
        std::fs::write(&queued, serde_json::to_vec(root.join("Torch 日本語.kiln").to_str().unwrap()).unwrap()).unwrap();
        std::fs::write(queued.with_extension(CLAIM), b"").unwrap(); // its reader died here
        for name in ["orphan.claim", "old.reading", "fresh.reading", ".x.json.00112233aabbccdd.kiln-tmp"] {
            std::fs::write(inbox(&d).join(name), b"").unwrap();
        }
        assert!(take_inbox(&d).unwrap().is_empty(), "read under another reader's claim");
        assert!(claimed(&queued) && !reclaim(&queued), "the sender took a claimed file back");
        let names = || {
            let mut names: Vec<_> = std::fs::read_dir(inbox(&d)).unwrap().flatten().map(|e| e.file_name().into_string().unwrap()).collect();
            names.sort();
            names
        };
        assert_eq!(names(), [".x.json.00112233aabbccdd.kiln-tmp", "dead.claim", "dead.json", "fresh.reading", "old.reading", "orphan.claim"]);
        let old = std::time::SystemTime::now() - STALE - std::time::Duration::from_secs(60);
        let age = |name: &str, by: u64| {
            let f = std::fs::File::options().write(true).open(inbox(&d).join(name)).unwrap();
            f.set_modified(old - std::time::Duration::from_secs(by)).unwrap();
        };
        age("dead.json", 60); // queued before its reader claimed it
        for name in ["dead.claim", "orphan.claim", "old.reading", ".x.json.00112233aabbccdd.kiln-tmp"] { age(name, 0); }
        // Oldest first, the file may still be claimed when its turn comes; the round after, its claim is gone too.
        for _ in 0..2 { assert!(take_inbox(&d).unwrap().is_empty(), "a stale claim's file was read"); }
        assert_eq!(names(), ["fresh.reading"]);
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Double-click with a launcher running: argv -> that launcher's inbox -> its window's `mod_package_files` (the drop
    /// flow). Without one: this start keeps the file (HELD).
    #[test]
    fn a_double_clicked_file_reaches_the_running_launchers_window_once() {
        let root = std::env::temp_dir().join(format!("kiln-mod-files-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        let d = DataDirs::at(root.join("data"));
        let file = root.join("Better Torches.kiln");
        let pack = root.join("Ashen Frontier.KILNPACK");
        let (file, pack) = (file.to_str().unwrap(), pack.to_str().unwrap());
        // no launcher runs: nothing queued, nothing created in the data folder
        assert!(!hand_off(&d, file));
        assert!(!inbox(&d).exists());
        // a launcher runs (it holds Crucible's instance lock)
        let running = kiln_manage::crucible::links::acquire_instance(&d).unwrap().expect("the running launcher");
        let mut delivered = Vec::new();
        assert!(hand_off_with(&d, file, || delivered.extend(take_inbox(&d).unwrap())));
        assert!(hand_off_with(&d, pack, || delivered.extend(take_inbox(&d).unwrap())));
        // something that is no mod path never reaches the window
        std::fs::write(inbox(&d).join("x.json"), serde_json::to_vec("/etc/passwd").unwrap()).unwrap();
        std::fs::write(inbox(&d).join("y.txt"), "not json").unwrap();
        delivered.extend(take_inbox(&d).unwrap());
        let mut got = delivered;
        got.sort();
        let mut want = vec![file.to_owned(), pack.to_owned()];
        want.sort();
        assert_eq!(got, want);
        assert!(take_inbox(&d).unwrap().is_empty(), "taken once");
        // only what is not the inbox's is left (never read)
        assert_eq!(std::fs::read_dir(inbox(&d)).unwrap().flatten().map(|e| e.file_name()).collect::<Vec<_>>(), ["y.txt"]);
        // that launcher ended: the next double-click starts a window that keeps its file
        drop(running);
        assert!(!hand_off(&d, file));
        assert!(take_inbox(&d).unwrap().is_empty());
        let _ = std::fs::remove_dir_all(&root);
    }
}
