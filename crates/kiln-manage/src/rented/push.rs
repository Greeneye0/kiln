//! Writes a [`Plan`] to the host, so that a failure at any point leaves the server as it was:
//! 1. **Stage**: every new or changed unit is uploaded next to its place under a `.kiln-up-<r>-<name>` name (resumed
//!    after a broken connection, each file's size checked). Nothing the server reads has changed yet.
//! 2. **Swap**: renames only. A changed unit's old copy goes to `.kiln-old-<r>-<name>`, the staged one takes its place; a
//!    removed unit goes to `.kiln-rm-<r>-<name>`; a switch is one `.disabled` file. Each step is written to the local
//!    journal before it runs; a failed step puts every earlier one back, in reverse.
//! 3. **Clean up**: the parked `.kiln-old-`/`.kiln-rm-` trees are deleted. A host that keeps a file in use (a Windows
//!    server that runs) may refuse: those stay, listed for the player, and go at the next change.
//!
//! A launcher that stopped in the middle (closed, crashed, power) finds the journal at the next connection
//! ([`recover`]): a swap that did not finish is put back, a cleanup is finished.
//!
//! A host that refuses a temporary name (STOR of the `.kiln-up-` copy, or the RNTO into place; 32.18, G-Portal) gets
//! that unit uploaded under its own name in the swap instead ([`Step::Stored`]: put back by moving it to a `.kiln-rm-`
//! name and deleting that), and once that worked the server's [`Quirks`] remember it: its later changes upload every
//! unit that way. A host that refuses the `.kiln-rm-` name too gets the same fallback when the change is put back:
//! the unit is deleted under its own name inside `kiln/` and `mods/`; the game folder's `dinput8.dll` never is (its
//! old copy's bytes are written back over it, or a new one stays and the message says so).

use super::mirror::Layout;
use super::path::RPath;
use super::plan::{Change, Plan};
use super::quirks::Quirks;
use super::transport::{may_delete_stored, Kind, Session};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::Path;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Phase {
    Stage,
    Swap,
    Clean,
}

/// One step of the swap, and how it is undone.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", tag = "step")]
pub enum Step {
    Renamed { from: String, to: String },
    /// `.disabled` created.
    Touched { path: String },
    /// `.disabled` deleted.
    Deleted { path: String },
    /// A file or folder uploaded under its own name (the host refused the temporary one); `park` is the `.kiln-rm-`
    /// name it is moved to, and deleted under, when the change is put back.
    Stored { path: String, park: String },
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Journal {
    pub format: u32,
    pub plan: String,
    pub phase: Phase,
    /// Staged uploads (deleted when the change is put back: a staged unit swapped in and moved back is one of them
    /// again, so the list keeps every name until the push ends).
    pub staged: Vec<String>,
    /// Swap steps done, in order.
    pub done: Vec<Step>,
    /// Old and removed units waiting for the cleanup.
    pub parked: Vec<String>,
    /// The steps may move the game folder's dinput8.dll (a Kiln install): putting them back may too.
    #[serde(default)]
    pub proxy: bool,
    /// Units uploaded under their own names that putting the change back left in place so far (the host refused to
    /// move them to their `.kiln-rm-` name, and the launcher never deletes them by name there): an old copy the change
    /// moved aside is written back over one, else it stays and the message names it.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub kept: Vec<String>,
}

pub(crate) fn save(layout: &Layout, j: &Journal) -> Result<()> {
    crate::util::write_json_atomic(&layout.journal(), j)
}

/// What the push left on the host that it could not delete (in use there): deleted at the next change.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Leftovers {
    pub paths: Vec<String>,
}

fn leftovers_file(layout: &Layout) -> std::path::PathBuf {
    layout.root.join("leftovers.json")
}

pub(crate) fn token() -> Result<String> {
    Ok(crate::hash::hex(&crate::util::random_bytes::<4>()?))
}

/// `<parent>/.kiln-<tag>-<r>-<name>`
pub(crate) fn beside(p: &RPath, tag: &str, r: &str) -> Result<RPath> {
    let parent = p.parent().ok_or_else(|| Error::invalid("no parent"))?;
    let name: String = p.name().chars().take(120).collect();
    parent.join(&format!(".kiln-{tag}-{r}-{name}"))
}

/// Uploads a local file or folder tree to `to` (which does not exist yet).
pub fn upload_tree(s: &mut Session, from: &Path, to: &RPath, progress: &mut dyn Progress) -> Result<u32> {
    let md = std::fs::symlink_metadata(from).map_err(crate::util::io_at(from, "reading"))?;
    if md.file_type().is_symlink() {
        return Err(Error::new(ErrorCode::Refused, format!("{}: links are not uploaded", from.display())));
    }
    if md.is_file() {
        progress.report(None, &format!("uploading {to}"));
        s.upload(from, to).map_err(|e| with_remote(e, to.as_str()))?;
        return Ok(1);
    }
    s.mkdir_all(to)?;
    let mut n = 0;
    let mut entries: Vec<_> = std::fs::read_dir(from).map_err(crate::util::io_at(from, "reading"))?.collect::<std::io::Result<Vec<_>>>()?;
    entries.sort_by_key(|e| e.file_name());
    for e in entries {
        let name = e.file_name().into_string().map_err(|_| Error::invalid("a non-Unicode name"))?;
        n += upload_tree(s, &e.path(), &to.join(&name)?, progress)?;
    }
    Ok(n)
}

/// Puts one step back, from what the host has now: a step that never ran (the launcher stopped between writing the
/// journal and the step, or the host refused it) or that was put back already is left as it is, so every step can be
/// put back again after any interruption.
///
/// A unit uploaded under its own name ([`Step::Stored`]) whose `.kiln-rm-` name the host refuses (32.18) falls back as
/// the upload did, to its own name: inside `kiln/` and `mods/` it is deleted under that name
/// ([`Session::remove_stored`]); anywhere else (the game folder's `dinput8.dll`), or when the host refuses that too, it
/// stays and goes into `kept`. When the change had moved an old copy of a kept file aside (the [`Step::Renamed`]
/// before it), that copy's bytes are written over it under its own name, and the moved-aside copy is deleted.
fn undo(s: &mut Session, layout: &Layout, step: &Step, kept: &mut Vec<String>) -> Result<()> {
    match step {
        Step::Renamed { from, to } => {
            let (f, t) = (RPath::new(from)?, RPath::new(to)?);
            match (s.stat(&f)?, s.stat(&t)?) {
                (None, Some(_)) => s.rename(&t, &f),
                // never moved, or moved back already
                (Some(_), None) => Ok(()),
                // the change's own upload stayed at `from` (see Stored): the old copy goes back over it
                (Some(a), Some(b)) if kept.contains(from) && a.kind == Kind::File && b.kind == Kind::File => {
                    write_back(s, layout, &t, &f)?;
                    s.remove_tree(&t)?;
                    kept.retain(|k| k != from);
                    Ok(())
                }
                (Some(_), Some(_)) => Err(Error::new(ErrorCode::Conflict, format!("both {f} and {t} are on the server: put back by hand"))),
                // neither: nothing is left to move back
                (None, None) => Ok(()),
            }
        }
        Step::Touched { path } => {
            let p = RPath::new(path)?;
            if s.stat(&p)?.is_some() { s.remove_file(&p) } else { Ok(()) }
        }
        Step::Deleted { path } => {
            let p = RPath::new(path)?;
            if s.stat(&p)?.is_none() { s.touch(&p) } else { Ok(()) }
        }
        Step::Stored { path, park } => {
            let (p, k) = (RPath::new(path)?, RPath::new(park)?);
            if s.stat(&p)?.is_some() {
                match s.rename(&p, &k) {
                    Ok(()) => {}
                    // a host that refuses the parked name: deleted under its own name where the launcher may (the
                    // journal says this change put it there, where nothing was), else it stays
                    Err(e) if e.code == ErrorCode::Permission => {
                        let gone = may_delete_stored(&p) && match s.remove_stored(&p) {
                            Ok(()) => true,
                            Err(e) if e.code == ErrorCode::Permission => false,
                            Err(e) => return Err(e),
                        };
                        if !gone && !kept.contains(path) {
                            kept.push(path.clone());
                        }
                    }
                    Err(e) => return Err(e),
                }
            }
            if s.stat(&k)?.is_some() { s.remove_tree(&k) } else { Ok(()) }
        }
    }
}

/// Writes the host's file `old` over `live` (the change's own upload there, which the host would not let the launcher
/// move aside), through a copy on this PC.
fn write_back(s: &mut Session, layout: &Layout, old: &RPath, live: &RPath) -> Result<()> {
    let tmp = layout.root.join("put-back.tmp");
    let size = s.stat(old)?.map(|e| e.size);
    s.download(old, &tmp, size)?;
    let r = s.overwrite(&tmp, live);
    let _ = std::fs::remove_file(&tmp);
    r.map(|_| ())
}

/// Where a unit uploaded under its own name is parked when the change is put back: beside it, or for the game folder's
/// own file (`dinput8.dll`: the launcher may neither write nor delete a `.kiln-rm-` name beside it) in `kiln/`.
fn park_of(p: &RPath, r: &str) -> Result<RPath> {
    if p.depth() >= 2 {
        return beside(p, "rm", r);
    }
    let name: String = p.name().chars().take(120).collect();
    RPath::new("kiln")?.child(&format!(".kiln-rm-{r}-{name}"))
}

/// Uploads `from` (a file or folder) to `p` under its own name, journaled first so a failure later puts it back.
pub(crate) fn store_direct(s: &mut Session, layout: &Layout, j: &mut Journal, from: &Path, p: &RPath, r: &str, progress: &mut dyn Progress) -> Result<u32> {
    if s.stat(p)?.is_some() {
        return Err(Error::new(ErrorCode::Conflict, format!("{p} appeared on the server meanwhile")));
    }
    j.done.push(Step::Stored { path: p.as_str().into(), park: park_of(p, r)?.as_str().into() });
    save(layout, j)?;
    upload_tree(s, from, p, progress)
}

/// `detail` with `key` set (an object keeps its other fields: the page reads `needSecret`, `trust`, ...).
fn detail_with(detail: Option<serde_json::Value>, key: &str, v: serde_json::Value) -> serde_json::Value {
    match detail {
        Some(serde_json::Value::Object(mut m)) => {
            m.insert(key.into(), v);
            serde_json::Value::Object(m)
        }
        Some(other) => serde_json::json!({ key: v, "detail": other }),
        None => serde_json::json!({ key: v }),
    }
}

/// `e` with the remote path whose upload failed (`remote`, read by [`named`]); the rest of its detail stays.
pub(crate) fn with_remote(mut e: Error, remote: &str) -> Error {
    e.detail = Some(detail_with(e.detail.take(), "remote", remote.into()));
    e
}

/// Whether the host refused a write under a temporary name (the unit then goes up under its own name).
pub(crate) fn refused(e: &Error) -> bool {
    e.code == ErrorCode::Permission
}

/// A failed upload of `what` (a game-folder path) in plain words: which file, which FTP/SFTP step, and what the player
/// can do (`by_hand`: "upload the server pack by hand", ...).
pub(crate) fn named(what: &str, e: Error, by_hand: &str) -> Error {
    let file = e.detail.as_ref().and_then(|d| d.get("remote")).and_then(|v| v.as_str()).map(unstaged).unwrap_or_else(|| what.to_string());
    let msg = match e.code {
        ErrorCode::Permission => format!("The server refused {file} ({}). {by_hand}, or ask your host why it refuses this file.", e.message),
        ErrorCode::Network | ErrorCode::Timeout | ErrorCode::Busy => format!(
            "The server stopped answering while {file} went up ({}), after several tries with pauses. Some hosts limit how many \
             files go up a minute: try again in a few minutes, or {}.", e.message, lower_first(by_hand)),
        // a login the reconnect needs, a key to trust, ...: the page acts on the detail, which stays
        _ => {
            let message = format!("{file}: {}", e.message);
            return Error { message, ..e };
        }
    };
    let detail = detail_with(e.detail, "file", file.into());
    Error::new(e.code, msg).with_detail(detail)
}

/// A failure while uploading under temporary names: nothing the server reads had changed (said when the staged copies
/// are gone again too).
pub(crate) fn staging_failed(e: Error, back: bool) -> Error {
    if !back {
        return e;
    }
    let msg = format!("{} Nothing on the server changed.", e.message);
    Error { message: msg, ..e }
}

/// The error's detail with `putBack` (whether every step was put back) added, and `kept` (what stays as uploaded).
pub(crate) fn put_back_detail(detail: Option<serde_json::Value>, back: bool, kept: &[String]) -> serde_json::Value {
    let d = detail_with(detail, "putBack", back.into());
    if kept.is_empty() { d } else { detail_with(Some(d), "kept", kept.into()) }
}

/// The end of a failed swap's message: what putting it back did. One still to finish says what not to do meanwhile:
/// the next connection takes back what stands where the change put files, a copy uploaded by hand in the host's file
/// manager too (the error's "upload ... by hand" is for after it), and a server started now runs old and new files.
pub(crate) fn put_back_words(back: bool, kept: &[String]) -> String {
    match (back, kept) {
        (false, _) => format!("Some steps could not be put back yet; the next connection tries again. {PUT_BACK_PENDING}"),
        (true, []) => "Nothing on the server changed: every step was put back.".into(),
        (true, k) => format!("Every step was put back except {}: the host refused to move the new copy aside, so it stays on the server.", k.join(", ")),
    }
}

/// What not to do while a change is still to be put back (see [`put_back_words`]).
const PUT_BACK_PENDING: &str = "Until then, don't start the server, and don't upload these files by hand (the launcher would take them back).";

fn lower_first(s: &str) -> String {
    let mut c = s.chars();
    c.next().map(|f| f.to_lowercase().chain(c).collect()).unwrap_or_default()
}

/// A remote path without the launcher's staging folders: `kiln/.kiln-up-ab12/kiln/x.dll` -> `kiln/x.dll`,
/// `kiln/mods/.kiln-up-ab12-night-owl/a.dll` -> `kiln/mods/night-owl/a.dll`.
fn unstaged(p: &str) -> String {
    let segs: Vec<&str> = p.split('/').collect();
    if let Some(i) = segs.iter().position(|s| s.starts_with(".kiln-up-")) {
        let rest = &segs[i][".kiln-up-".len()..];
        // `<r>` alone: a staging folder holding game-folder paths; `<r>-<name>`: a unit staged beside its place
        return match rest.split_once('-') {
            None => segs[i + 1..].join("/"),
            Some((_, name)) => segs[..i].iter().copied().chain([name]).chain(segs[i + 1..].iter().copied()).collect::<Vec<_>>().join("/"),
        };
    }
    p.to_string()
}

/// Puts the swap back (every done step, in reverse), then deletes what was staged. Ok(false) when a step could not be
/// put back (the journal stays for the next try).
pub(crate) fn roll_back(s: &mut Session, layout: &Layout, j: &mut Journal, progress: &mut dyn Progress) -> Result<bool> {
    s.allow_proxy(j.proxy);
    let r = roll_back_steps(s, layout, j, progress);
    s.allow_proxy(false);
    r
}

fn roll_back_steps(s: &mut Session, layout: &Layout, j: &mut Journal, progress: &mut dyn Progress) -> Result<bool> {
    while let Some(step) = j.done.last().cloned() {
        if let Err(e) = undo(s, layout, &step, &mut j.kept) {
            progress.report(None, &format!("could not put back {step:?}: {}", e.message));
            save(layout, j)?;
            return Ok(false);
        }
        j.done.pop();
        save(layout, j)?;
    }
    for k in &j.kept {
        progress.report(None, &format!("{k} stays on the server as uploaded: the host refused to move it aside"));
    }
    for st in j.staged.clone() {
        let p = RPath::new(&st)?;
        if let Err(e) = s.remove_tree(&p) {
            progress.report(None, &format!("could not delete the staged {st}: {}", e.message));
        }
    }
    let _ = std::fs::remove_file(layout.journal());
    Ok(true)
}

pub(crate) fn clean(s: &mut Session, layout: &Layout, j: &mut Journal, progress: &mut dyn Progress) -> Result<Vec<String>> {
    j.phase = Phase::Clean;
    save(layout, j)?;
    let mut left: Vec<String> = crate::util::read_json::<Leftovers>(&leftovers_file(layout))?.map(|l| l.paths).unwrap_or_default();
    left.extend(j.parked.iter().cloned());
    left.sort();
    left.dedup();
    let mut still = Vec::new();
    for p in left {
        match RPath::new(&p).and_then(|rp| s.remove_tree(&rp)) {
            Ok(()) => {}
            Err(e) if e.code == ErrorCode::Refused => {} // never a parked name: dropped from the list
            Err(e) => {
                progress.report(None, &format!("{p} stays on the server for now ({})", e.message));
                still.push(p);
            }
        }
    }
    crate::util::write_json_atomic(&leftovers_file(layout), &Leftovers { paths: still.clone() })?;
    let _ = std::fs::remove_file(layout.journal());
    Ok(still)
}

/// Finishes or puts back what an earlier push left in the journal.
pub fn recover(s: &mut Session, layout: &Layout, progress: &mut dyn Progress) -> Result<()> {
    let Some(mut j) = crate::util::read_json::<Journal>(&layout.journal())? else { return Ok(()) };
    // a game folder that isn't there now, or is empty after the swap began (the host's disk is not mounted yet): every
    // step would read as "nothing to put back", and the old copies would stay parked for good. The journal waits.
    match s.list(&RPath::root()) {
        Ok(None) => return Err(super::mirror::no_game_folder(s)),
        Ok(Some(l)) if l.is_empty() && !j.done.is_empty() => return Err(Error::new(ErrorCode::Conflict, "The server's game folder is empty right now, and an earlier \
            change still has to be put back there. Try again when your host's file manager shows the server's files.")),
        _ => {}
    }
    match j.phase {
        Phase::Stage | Phase::Swap => {
            progress.report(None, "an earlier change did not finish: putting the server back as it was");
            if !roll_back(s, layout, &mut j, progress)? {
                return Err(Error::new(ErrorCode::Conflict, "An earlier change to this server did not finish and could not be put back yet. Try again. Until it \
                    is put back, don't start the server, and don't upload its files by hand (the launcher would take them back)."));
            }
        }
        Phase::Clean => {
            clean(s, layout, &mut j, progress)?;
        }
    }
    Ok(())
}

/// A rename written to the journal before it runs. The step stays in the journal whatever the answer: a rename whose
/// answer was lost may have happened, and putting it back ([`undo`]) looks at the host first. (A move into place the
/// host refused is taken out by the caller that falls back on it: [`refused_move`].)
pub(crate) fn journaled_rename(s: &mut Session, layout: &Layout, j: &mut Journal, from: &RPath, to: &RPath) -> Result<()> {
    j.done.push(Step::Renamed { from: from.as_str().into(), to: to.as_str().into() });
    save(layout, j)?;
    s.rename(from, to)
}

/// The move of a staged copy into place that [`journaled_rename`] just wrote to the journal, refused by the host: the
/// host answered (550/553 to RNTO, its source still there), so nothing moved, and the step comes out. Left in, it would
/// hold the put-back when a file had appeared at the place meanwhile (the reason a host answers "550 exists"): both
/// names on the server, the server locked out of every later change.
pub(crate) fn refused_move(layout: &Layout, j: &mut Journal) -> Result<()> {
    debug_assert!(matches!(j.done.last(), Some(Step::Renamed { .. })));
    j.done.pop();
    save(layout, j)
}

/// What the push did.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Pushed {
    pub uploaded: u32,
    /// Parked trees the host kept (in use): deleted at the next change.
    pub leftovers: Vec<String>,
}

/// Writes `plan` from `work` (the mirror after the change). The host must still have what the plan was made from.
pub fn push(s: &mut Session, layout: &Layout, plan: &Plan, work: &Path, progress: &mut dyn Progress) -> Result<Pushed> {
    let before = Quirks::load(layout);
    let mut q = before.clone();
    q.apply(s);
    let r = push_with(s, layout, plan, work, &mut q, progress);
    q.keep(layout, s, &before);
    r
}

const MOD_BY_HAND: &str = "Upload the mod's folder by hand in your host's file manager";

/// Where a unit's upload comes from: its folder in `work`, or for the engine receipt a copy that names no path of this
/// PC (kept in `tmp` until the push ends).
fn source(p: &RPath, work: &Path, layout: &Layout, tmp: &mut Option<std::path::PathBuf>) -> Result<std::path::PathBuf> {
    if p.as_str() != super::mirror::ENGINE_RECEIPT {
        return Ok(p.on(work));
    }
    let src = p.on(work);
    let neutral = super::mirror::receipt_to_host(&std::fs::read(&src).map_err(crate::util::io_at(&src, "reading"))?, work)?;
    let t = layout.root.join("engine-receipt.up.json");
    crate::util::write_atomic(&t, &neutral)?;
    *tmp = Some(t.clone());
    Ok(t)
}

fn push_with(s: &mut Session, layout: &Layout, plan: &Plan, work: &Path, q: &mut Quirks, progress: &mut dyn Progress) -> Result<Pushed> {
    recover(s, layout, progress)?;
    let now = super::mirror::fingerprint(s, &plan.watched())?;
    if now != plan.base {
        return Err(Error::new(ErrorCode::Conflict, "The server's files changed since this plan was made (someone else, or the host). Review the change again."));
    }
    let r = token()?;
    let mut j = Journal { format: 1, plan: plan.id.clone(), phase: Phase::Stage, staged: Vec::new(), done: Vec::new(), parked: Vec::new(), proxy: false,
        kept: Vec::new() };
    save(layout, &j)?;
    let mut tmp: Option<std::path::PathBuf> = None;
    let out = push_steps(s, layout, plan, work, q, &r, &mut j, &mut tmp, progress);
    if let Some(t) = tmp {
        let _ = std::fs::remove_file(t);
    }
    out
}

#[allow(clippy::too_many_arguments)]
fn push_steps(s: &mut Session, layout: &Layout, plan: &Plan, work: &Path, q: &mut Quirks, r: &str, j: &mut Journal, tmp: &mut Option<std::path::PathBuf>,
              progress: &mut dyn Progress) -> Result<Pushed> {
    let mut uploaded = 0;
    // units that go up under their own names in the swap (the host refused a temporary name)
    let mut direct: std::collections::BTreeSet<String> = Default::default();
    // 1. stage
    let staged = (|| -> Result<Vec<(RPath, RPath)>> {
        let mut out = Vec::new();
        for c in &plan.changes {
            if let Change::Add { path, .. } | Change::Replace { path, .. } = c {
                let p = RPath::new(path)?;
                s.mkdir_all(&p.parent().unwrap_or_default())?;
                if q.goes_direct() {
                    direct.insert(path.clone());
                    continue;
                }
                let up = beside(&p, "up", r)?;
                j.staged.push(up.as_str().to_string());
                save(layout, j)?;
                let src = source(&p, work, layout, tmp)?;
                match upload_tree(s, &src, &up, progress) {
                    Ok(n) => {
                        uploaded += n;
                        out.push((p, up));
                    }
                    Err(e) if refused(&e) => {
                        progress.report(None, &format!("the server refused the temporary name of {path} ({}): it goes up under its own name", e.message));
                        q.refused_temp(path);
                        // whatever of it went up is deleted with the cleanup
                        j.parked.push(up.as_str().into());
                        save(layout, j)?;
                        direct.insert(path.clone());
                    }
                    Err(e) => return Err(named(path, e, MOD_BY_HAND)),
                }
            }
        }
        Ok(out)
    })();
    let staged = match staged {
        Ok(v) => v,
        Err(e) => {
            let back = roll_back(s, layout, j, progress)?;
            return Err(staging_failed(e, back));
        }
    };
    // 2. swap
    j.phase = Phase::Swap;
    save(layout, j)?;
    let swapped = (|| -> Result<()> {
        for c in &plan.changes {
            progress.report(None, &format!("{c:?}"));
            match c {
                Change::Remove { path, .. } => {
                    let p = RPath::new(path)?;
                    let rm = beside(&p, "rm", r)?;
                    journaled_rename(s, layout, j, &p, &rm)?;
                    j.parked.push(rm.as_str().into());
                }
                Change::Move { from, to } => {
                    let (f, t) = (RPath::new(from)?, RPath::new(to)?);
                    s.mkdir_all(&t.parent().unwrap_or_default())?;
                    journaled_rename(s, layout, j, &f, &t)?;
                }
                Change::SwitchOff { path } => {
                    let flag = RPath::new(path)?.join(".disabled")?;
                    j.done.push(Step::Touched { path: flag.as_str().into() });
                    save(layout, j)?;
                    s.touch(&flag)?;
                }
                Change::SwitchOn { path } => {
                    let flag = RPath::new(path)?.join(".disabled")?;
                    j.done.push(Step::Deleted { path: flag.as_str().into() });
                    save(layout, j)?;
                    s.remove_file(&flag)?;
                }
                Change::Replace { path, .. } | Change::Add { path, .. } => {
                    let p = RPath::new(path)?;
                    if matches!(c, Change::Replace { .. }) {
                        let old = beside(&p, "old", r)?;
                        journaled_rename(s, layout, j, &p, &old)?;
                        j.parked.push(old.as_str().into());
                    } else if s.stat(&p)?.is_some() {
                        return Err(Error::new(ErrorCode::Conflict, format!("{p} appeared on the server meanwhile")));
                    }
                    let put = if direct.contains(path) {
                        true
                    } else {
                        let up = &staged.iter().find(|(x, _)| *x == p).expect("staged").1;
                        match journaled_rename(s, layout, j, up, &p) {
                            Ok(()) => false,
                            Err(e) if refused(&e) => {
                                progress.report(None, &format!("the server refused to move {path} into place ({}): it goes up under its own name", e.message));
                                refused_move(layout, j)?;
                                q.refused_temp(path);
                                j.parked.push(up.as_str().into());
                                true
                            }
                            Err(e) => return Err(e),
                        }
                    };
                    if put {
                        let src = source(&p, work, layout, tmp)?;
                        uploaded += store_direct(s, layout, j, &src, &p, r, progress).map_err(|e| named(path, e, MOD_BY_HAND))?;
                        q.stored_direct(path);
                    }
                }
            }
            save(layout, j)?;
        }
        Ok(())
    })();
    if let Err(e) = swapped {
        let back = roll_back(s, layout, j, progress)?;
        let how = put_back_words(back, &j.kept);
        return Err(Error::new(e.code, format!("{} {how}", e.message)).with_detail(put_back_detail(e.detail, back, &j.kept)));
    }
    // 3. clean up
    let leftovers = clean(s, layout, j, progress)?;
    Ok(Pushed { uploaded, leftovers })
}

/// The kind of what is at `p` on the host (None: nothing).
pub fn kind_at(s: &mut Session, p: &RPath) -> Result<Option<Kind>> {
    Ok(s.stat(p)?.map(|e| e.kind))
}
