//! `host.logs` and the topics `host.log.game`, `host.log.kiln`, `host.log.manager` (control-port.md section 2.2).
//!
//! - **Where.** A host names each log folder's area root and the file in it ([`LogFile`], asked again at every read:
//!   the game's log folder comes from `enshrouded_server.json`). Every read goes through the `logs` area's jail: no
//!   link is followed, and errors name `logs/<folder>/<file>`, never the host's path.
//! - **`host.logs`** answers the last `lines` lines (200 by default, at most 5000), read backwards from the end, at most
//!   8 MiB of it; a line is cut at 8 KiB.
//! - **Following.** One poller per topic, shared by its subscribers (the last one's going stops it), reads what was
//!   added every second and pushes `{file, lines}` (at most 256 lines a push). It starts at the end of the file and
//!   follows it across restarts: a file that got shorter (truncated) or was replaced (another inode: a new run's log)
//!   is read again from its start, and a file that is gone for a while is waited for.

use super::{OpError, Subscription};
use crate::control::jail::Jail;
use crate::control::proto::code;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::io::{Read, Seek, SeekFrom};
use std::path::PathBuf;
use std::sync::{Arc, Mutex, Weak};
use std::time::Duration;
use tokio::sync::mpsc;

pub const DEFAULT_LINES: usize = 200;
pub const MAX_LINES: usize = 5000;
/// `host.logs` reads at most this much from the end.
pub const MAX_TAIL_BYTES: u64 = 8 * 1024 * 1024;
/// A line longer than this is cut (`…` at its end).
pub const MAX_LINE_BYTES: usize = 8 * 1024;
/// Lines per push.
pub const PUSH_LINES: usize = 256;
/// A poll reads at most this much (the rest at the next).
pub const POLL_BYTES: u64 = 1024 * 1024;
pub const POLL_EVERY: Duration = Duration::from_secs(1);

/// A log folder's area root and the file's name in it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LogFile {
    pub root: PathBuf,
    pub file: String,
}

/// Where a host keeps a log folder's file now (`game`, `kiln`, `manager`, `run`); `None`: it has none.
pub type FindLog = Arc<dyn Fn(&str) -> Option<LogFile> + Send + Sync>;

fn open(folder: &str, lf: &LogFile) -> std::result::Result<std::fs::File, OpError> {
    let jail = Jail::open(&lf.root).map_err(|_| OpError::new(code::NOT_FOUND, format!("logs/{folder}: no log yet")))?.named(&format!("logs/{folder}"));
    jail.open_file(&lf.file).map_err(|e| {
        let mut oe = OpError::from(e);
        if oe.code == code::NOT_FOUND {
            oe.message = format!("logs/{folder}/{}: no log yet", lf.file);
        }
        oe
    })
}

fn cut(line: &[u8]) -> String {
    let line = line.strip_suffix(b"\r").unwrap_or(line);
    if line.len() <= MAX_LINE_BYTES {
        return String::from_utf8_lossy(line).into_owned();
    }
    let mut s = String::from_utf8_lossy(&line[..MAX_LINE_BYTES]).into_owned();
    s.push('…');
    s
}

/// The last `lines` lines of an open file, and its size.
pub fn tail_file(f: &mut std::fs::File, lines: usize) -> std::io::Result<(Vec<String>, u64)> {
    let size = f.metadata()?.len();
    let lines = lines.clamp(1, MAX_LINES);
    let floor = size.saturating_sub(MAX_TAIL_BYTES);
    let mut pos = size;
    let mut buf: Vec<u8> = Vec::new();
    // read 64 KiB blocks backwards until there are enough line ends (one more than lines: the first may be partial)
    while pos > floor {
        let step = (pos - floor).min(64 * 1024);
        pos -= step;
        f.seek(SeekFrom::Start(pos))?;
        let mut block = vec![0u8; step as usize];
        f.read_exact(&mut block)?;
        block.extend_from_slice(&buf);
        buf = block;
        if buf.iter().filter(|b| **b == b'\n').count() > lines {
            break;
        }
    }
    let mut parts: Vec<&[u8]> = buf.split(|b| *b == b'\n').collect();
    if parts.last().is_some_and(|l| l.is_empty()) {
        parts.pop();
    }
    // the first part is a partial line unless the read started at the file's start
    if pos > 0 && !parts.is_empty() {
        parts.remove(0);
    }
    let start = parts.len().saturating_sub(lines);
    Ok((parts[start..].iter().map(|l| cut(l)).collect(), size))
}

/// `host.logs {file, lines?}`.
pub fn tail(find: &FindLog, folder: &str, lines: Option<u64>) -> std::result::Result<Value, OpError> {
    let lf = find(folder).ok_or_else(|| OpError::new(code::NOT_FOUND, format!("this server has no {folder} log")))?;
    let mut f = open(folder, &lf)?;
    let n = lines.map(|n| n as usize).unwrap_or(DEFAULT_LINES).clamp(1, MAX_LINES);
    let (lines, size) = tail_file(&mut f, n).map_err(|e| OpError::new(code::OP_FAILED, format!("logs/{folder}/{}: {e}", lf.file)))?;
    Ok(json!({"file": folder, "lines": lines, "size": size}))
}

// ---------------------------------------------------------------------------------------------------------------
// Following

/// Where a follower is in its file.
#[derive(Debug, Default)]
pub struct Cursor {
    /// (device, inode) of the file read last; another means a new file.
    id: Option<(u64, u64)>,
    offset: u64,
    /// The end of a line not finished yet.
    partial: Vec<u8>,
    started: bool,
}

#[cfg(unix)]
fn identity(md: &std::fs::Metadata) -> Option<(u64, u64)> {
    use std::os::unix::fs::MetadataExt;
    Some((md.dev(), md.ino()))
}

#[cfg(not(unix))]
fn identity(_: &std::fs::Metadata) -> Option<(u64, u64)> {
    None
}

impl Cursor {
    /// New complete lines since the last poll. The first poll only finds the end (nothing is pushed).
    pub fn poll(&mut self, f: &mut std::fs::File) -> std::io::Result<Vec<String>> {
        let md = f.metadata()?;
        let id = identity(&md);
        let len = md.len();
        if !self.started {
            self.started = true;
            self.id = id;
            self.offset = len;
            return Ok(Vec::new());
        }
        if id != self.id || len < self.offset {
            // a new run's file, or the same file truncated: from its start
            self.id = id;
            self.offset = 0;
            self.partial.clear();
        }
        if len == self.offset {
            return Ok(Vec::new());
        }
        let take = (len - self.offset).min(POLL_BYTES);
        f.seek(SeekFrom::Start(self.offset))?;
        let mut buf = vec![0u8; take as usize];
        f.read_exact(&mut buf)?;
        self.offset += take;
        let mut data = std::mem::take(&mut self.partial);
        data.extend_from_slice(&buf);
        let mut lines: Vec<String> = Vec::new();
        let mut rest: &[u8] = &data;
        while let Some(i) = rest.iter().position(|b| *b == b'\n') {
            lines.push(cut(&rest[..i]));
            rest = &rest[i + 1..];
        }
        if rest.len() > MAX_LINE_BYTES {
            lines.push(cut(rest));
        } else {
            self.partial = rest.to_vec();
        }
        Ok(lines)
    }
}

struct Topic {
    subs: Vec<(u64, mpsc::Sender<Value>)>,
    task: Option<tokio::task::JoinHandle<()>>,
}

/// The `host.log.*` topics of one host.
pub struct Followers {
    find: FindLog,
    topics: Mutex<HashMap<String, Topic>>,
    next: std::sync::atomic::AtomicU64,
    every: Duration,
}

impl Followers {
    pub fn new(find: FindLog) -> Arc<Followers> {
        Followers::with_interval(find, POLL_EVERY)
    }

    pub fn with_interval(find: FindLog, every: Duration) -> Arc<Followers> {
        Arc::new(Followers { find, topics: Mutex::new(HashMap::new()), next: std::sync::atomic::AtomicU64::new(1), every })
    }

    pub fn find(&self) -> &FindLog {
        &self.find
    }

    /// A subscriber of `host.log.<folder>`. The first one starts the poller.
    pub fn subscribe(self: &Arc<Self>, folder: &str) -> Subscription {
        let (tx, rx) = mpsc::channel(256);
        let id = self.next.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        let mut topics = self.topics.lock().unwrap_or_else(|e| e.into_inner());
        let t = topics.entry(folder.to_string()).or_insert_with(|| Topic { subs: Vec::new(), task: None });
        t.subs.push((id, tx));
        if t.task.as_ref().is_none_or(|h| h.is_finished()) {
            t.task = Some(tokio::spawn(poll_loop(Arc::downgrade(self), folder.to_string(), self.every)));
        }
        Subscription { rx, guard: Some(Box::new(FollowGuard { followers: Arc::downgrade(self), folder: folder.to_string(), id })) }
    }

    fn send(&self, folder: &str, v: Value) -> bool {
        let mut topics = self.topics.lock().unwrap_or_else(|e| e.into_inner());
        let Some(t) = topics.get_mut(folder) else { return false };
        t.subs.retain(|(_, tx)| !matches!(tx.try_send(v.clone()), Err(mpsc::error::TrySendError::Closed(_))));
        !t.subs.is_empty()
    }
}

struct FollowGuard {
    followers: Weak<Followers>,
    folder: String,
    id: u64,
}

impl Drop for FollowGuard {
    fn drop(&mut self) {
        let Some(f) = self.followers.upgrade() else { return };
        let mut topics = f.topics.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(t) = topics.get_mut(&self.folder) {
            t.subs.retain(|(id, _)| *id != self.id);
            if t.subs.is_empty() {
                if let Some(h) = t.task.take() {
                    h.abort();
                }
                topics.remove(&self.folder);
            }
        }
    }
}

async fn poll_loop(followers: Weak<Followers>, folder: String, every: Duration) {
    let cursor = Arc::new(Mutex::new(Cursor::default()));
    let mut tick = tokio::time::interval(every);
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    loop {
        tick.tick().await;
        let Some(f) = followers.upgrade() else { return };
        let find = f.find.clone();
        let (c, fo) = (cursor.clone(), folder.clone());
        let read = tokio::task::spawn_blocking(move || -> Option<(String, Vec<String>)> {
            let lf = find(&fo)?;
            let mut file = open(&fo, &lf).ok()?;
            let lines = c.lock().unwrap_or_else(|e| e.into_inner()).poll(&mut file).ok()?;
            Some((lf.file, lines))
        })
        .await
        .ok()
        .flatten();
        if let Some((file, lines)) = read {
            for chunk in lines.chunks(PUSH_LINES) {
                if !f.send(&folder, json!({"file": file, "lines": chunk})) {
                    return;
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp(tag: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("km-ctl-logs-{tag}-{}-{}", std::process::id(), crate::control::proto::hex(&crate::control::scram::random::<4>().unwrap())));
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn tail_reads_the_last_lines() {
        let d = temp("tail");
        let p = d.join("x.log");
        let text: String = (1..=10_000).map(|i| format!("line {i}\r\n")).collect();
        std::fs::write(&p, &text).unwrap();
        let mut f = std::fs::File::open(&p).unwrap();
        let (lines, size) = tail_file(&mut f, 3).unwrap();
        assert_eq!(lines, vec!["line 9998", "line 9999", "line 10000"]);
        assert_eq!(size, text.len() as u64);
        let (lines, _) = tail_file(&mut f, 99_999).unwrap();
        assert_eq!(lines.len(), MAX_LINES);
        // no trailing newline; a short file
        std::fs::write(&p, "a\nb").unwrap();
        let mut f = std::fs::File::open(&p).unwrap();
        assert_eq!(tail_file(&mut f, 10).unwrap().0, vec!["a", "b"]);
        std::fs::write(&p, "").unwrap();
        let mut f = std::fs::File::open(&p).unwrap();
        assert!(tail_file(&mut f, 10).unwrap().0.is_empty());
        // a very long line is cut
        std::fs::write(&p, format!("{}\nend\n", "x".repeat(MAX_LINE_BYTES * 2))).unwrap();
        let mut f = std::fs::File::open(&p).unwrap();
        let (lines, _) = tail_file(&mut f, 2).unwrap();
        assert!(lines[0].ends_with('…') && lines[0].len() < MAX_LINE_BYTES + 8);
        assert_eq!(lines[1], "end");
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn tail_through_the_jail() {
        let d = temp("jail");
        std::fs::write(d.join("kiln.log"), "one\ntwo\n").unwrap();
        let root = d.clone();
        let find: FindLog = Arc::new(move |f| (f == "kiln").then(|| LogFile { root: root.clone(), file: "kiln.log".into() }));
        let v = tail(&find, "kiln", Some(1)).unwrap();
        assert_eq!(v, json!({"file": "kiln", "lines": ["two"], "size": 8}));
        assert_eq!(tail(&find, "game", None).unwrap_err().code, code::NOT_FOUND);
        #[cfg(unix)]
        {
            // a link in the area is not followed, and the error names no host path
            std::fs::remove_file(d.join("kiln.log")).unwrap();
            std::os::unix::fs::symlink("/etc/hostname", d.join("kiln.log")).unwrap();
            let e = tail(&find, "kiln", None).unwrap_err();
            assert!(!e.message.contains(&d.display().to_string()), "{}", e.message);
            assert!(!e.message.contains("/etc"), "{}", e.message);
        }
        let _ = std::fs::remove_dir_all(&d);
    }

    #[test]
    fn a_cursor_follows_across_restarts() {
        let d = temp("cursor");
        let p = d.join("g.log");
        std::fs::write(&p, "old 1\nold 2\n").unwrap();
        let mut c = Cursor::default();
        let mut f = std::fs::File::open(&p).unwrap();
        assert!(c.poll(&mut f).unwrap().is_empty(), "starts at the end");
        std::fs::OpenOptions::new().append(true).open(&p).unwrap().write_all(b"new 1\nhalf").unwrap();
        assert_eq!(c.poll(&mut f).unwrap(), vec!["new 1"]);
        std::fs::OpenOptions::new().append(true).open(&p).unwrap().write_all(b" done\r\n").unwrap();
        assert_eq!(c.poll(&mut f).unwrap(), vec!["half done"]);
        // truncated in place: from the start
        std::fs::write(&p, "boot\n").unwrap();
        assert_eq!(c.poll(&mut f).unwrap(), vec!["boot"]);
        // replaced by a new file (a new run): from its start
        let tmp = d.join("g.log.new");
        std::fs::write(&tmp, "run 2 line 1\nrun 2 line 2\n").unwrap();
        std::fs::rename(&tmp, &p).unwrap();
        let mut f2 = std::fs::File::open(&p).unwrap();
        #[cfg(unix)]
        assert_eq!(c.poll(&mut f2).unwrap(), vec!["run 2 line 1", "run 2 line 2"]);
        let _ = (&mut f2, std::fs::remove_dir_all(&d));
    }

    use std::io::Write;

    #[tokio::test]
    async fn followers_share_one_poller_and_push_new_lines() {
        let d = temp("follow");
        let p = d.join("kiln.log");
        std::fs::write(&p, "before\n").unwrap();
        let root = d.clone();
        let find: FindLog = Arc::new(move |_| Some(LogFile { root: root.clone(), file: "kiln.log".into() }));
        let fol = Followers::with_interval(find, Duration::from_millis(30));
        let mut a = fol.subscribe("kiln");
        let mut b = fol.subscribe("kiln");
        tokio::time::sleep(Duration::from_millis(120)).await;
        std::fs::OpenOptions::new().append(true).open(&p).unwrap().write_all(b"after 1\nafter 2\n").unwrap();
        let va = tokio::time::timeout(Duration::from_secs(5), a.rx.recv()).await.unwrap().unwrap();
        let vb = tokio::time::timeout(Duration::from_secs(5), b.rx.recv()).await.unwrap().unwrap();
        assert_eq!(va, json!({"file": "kiln.log", "lines": ["after 1", "after 2"]}));
        assert_eq!(va, vb);
        assert_eq!(fol.topics.lock().unwrap().len(), 1);
        drop(a);
        drop(b);
        assert!(fol.topics.lock().unwrap().is_empty(), "the last subscriber stops the poller");
        let _ = std::fs::remove_dir_all(&d);
    }
}
