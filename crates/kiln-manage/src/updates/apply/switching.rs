//! Putting a ready group into its profile, the queue of groups that wait for a game to close, and what a crash left.
//!
//! The order of a switch: the copy of settings and data ([`before::take`]), the journal `switching.json`, the profile's
//! one save inside [`crate::kept`]'s transaction, the history entry, the queue, the journal's removal. A crash before
//! the save leaves the profile as it was and [`recover`] drops the copy; a crash after it leaves the new versions and
//! [`recover`] writes what was still missing.

use super::download::{self, changed};
use super::env::{self, in_library, is};
use super::{Ctx, Failed, Outcome, Plan, Ready, ReadyMod, Switched};
use crate::library::LibraryRef;
use crate::paths::DataDirs;
use crate::profile::{Profile, ProfileMod};
use crate::task::{NoProgress, Progress};
use crate::updates::before::{self, Change, Taken};
use crate::updates::{choice, history, root_of};
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

const QUEUE_FILE: &str = "queued.json";
const JOURNAL_FILE: &str = "switching.json";
const FORMAT: u32 = 1;

/// The points a switch can be cut off at, for the tests that stop it there.
#[doc(hidden)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Step {
    Taken,
    Journaled,
    KeptPrepared,
    Saved,
    Committed,
    Recorded,
    Unqueued,
}

impl Step {
    #[doc(hidden)]
    pub const ALL: [Step; 7] = [Step::Taken, Step::Journaled, Step::KeptPrepared, Step::Saved, Step::Committed, Step::Recorded, Step::Unqueued];
}

thread_local! {
    static STOP: std::cell::Cell<Option<Step>> = const { std::cell::Cell::new(None) };
}

/// The next switch on this thread panics at `step`, as a crash would cut it off there.
#[doc(hidden)]
pub fn stop_for_tests(step: Option<Step>) {
    STOP.with(|s| s.set(step));
}

fn crash_point(step: Step) {
    if STOP.with(|s| s.get()) == Some(step) {
        STOP.with(|s| s.set(None));
        panic!("injected crash at {step:?}");
    }
}

/// Everything [`recover`] needs to finish or take back one switch.
#[derive(Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Journal {
    format: u32,
    history: u64,
    ready: Ready,
    changes: Vec<Change>,
    added: Vec<LibraryRef>,
    switched_on: Vec<String>,
    taken: Taken,
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Queue {
    format: u32,
    #[serde(default)]
    groups: Vec<Ready>,
}

fn file(dirs: &DataDirs, name: &str) -> PathBuf {
    root_of(dirs).join(name)
}

fn write<T: Serialize>(dirs: &DataDirs, name: &str, value: &T) -> Result<()> {
    let root = root_of(dirs);
    std::fs::create_dir_all(&root).map_err(crate::util::io_at(&root, "creating"))?;
    let mut text = serde_json::to_vec_pretty(value)?;
    text.push(b'\n');
    crate::util::write_atomic_durable(&file(dirs, name), &text)
}

/// The file's content; one that cannot be read is set aside and counts as absent.
fn read<T: serde::de::DeserializeOwned>(dirs: &DataDirs, name: &str) -> Result<Option<T>> {
    let path = file(dirs, name);
    match crate::util::read_json::<T>(&path) {
        Err(e) if e.code == ErrorCode::Parse => {
            let _ = std::fs::rename(&path, crate::util::with_suffix(&path, ".unreadable"));
            Ok(None)
        }
        other => other,
    }
}

fn load_queue(dirs: &DataDirs) -> Result<Queue> {
    let queue: Queue = read(dirs, QUEUE_FILE)?.unwrap_or(Queue { format: FORMAT, groups: Vec::new() });
    if queue.format != FORMAT {
        return Err(Error::new(ErrorCode::Unsupported, "A newer Kiln wrote the list of waiting updates, so this one leaves it alone. Update Kiln, or close the game and update again."));
    }
    Ok(queue)
}

fn save_queue(dirs: &DataDirs, queue: &Queue) -> Result<()> {
    if queue.groups.is_empty() {
        return remove(dirs, QUEUE_FILE);
    }
    write(dirs, QUEUE_FILE, queue)
}

fn remove(dirs: &DataDirs, name: &str) -> Result<()> {
    let path = file(dirs, name);
    match std::fs::remove_file(&path) {
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => Err(crate::util::io_at(&path, "removing")(e)),
        _ => Ok(()),
    }
}

/// Whether two groups are about the same mod of the same profile: the newer one replaces the older.
fn overlaps(a: &Ready, b: &Ready) -> bool {
    a.profile == b.profile && a.mods.iter().any(|m| b.mods.iter().any(|o| o.kind == m.kind && o.id == m.id))
}

fn enqueue(dirs: &DataDirs, ready: &Ready) -> Result<()> {
    let mut queue = load_queue(dirs)?;
    queue.groups.retain(|g| !overlaps(g, ready));
    queue.groups.push(ready.clone());
    save_queue(dirs, &queue)
}

/// `ready` went in (or never will): it stops waiting, and so does a group it replaced, one that would bring another
/// version of one of its mods, or nothing it did not.
fn unqueue(dirs: &DataDirs, ready: &Ready) -> Result<()> {
    let mut queue = match load_queue(dirs) {
        Ok(q) => q,
        // a newer Kiln's: nothing of this one's waits in it
        Err(e) if e.code == ErrorCode::Unsupported => return Ok(()),
        Err(e) => return Err(e),
    };
    let had = queue.groups.len();
    let same = |a: &ReadyMod, b: &ReadyMod| a.kind == b.kind && a.id == b.id;
    queue.groups.retain(|g| {
        let replaced = g.profile == ready.profile
            && (g.mods.iter().any(|m| ready.mods.iter().any(|o| same(m, o) && m.to != o.to))
                || g.mods.iter().all(|m| ready.mods.iter().any(|o| same(m, o) && m.to == o.to)));
        g != ready && !replaced
    });
    if queue.groups.len() == had { Ok(()) } else { save_queue(dirs, &queue) }
}

/// The profile and the new version of every mod that waits, or whose switch a crash cut off. Changes nothing, and fails
/// on a file it cannot read.
pub(super) fn needed(dirs: &DataDirs) -> Result<Vec<(String, LibraryRef)>> {
    let waiting = crate::util::read_json::<Queue>(&file(dirs, QUEUE_FILE))?.map(|q| q.groups).unwrap_or_default();
    let cut_off = crate::util::read_json::<Journal>(&file(dirs, JOURNAL_FILE))?.map(|j| j.ready);
    Ok(waiting.into_iter().chain(cut_off).flat_map(|r| r.mods.into_iter().map(move |m| (r.profile.clone(), m.to))).collect())
}

pub(super) fn queued(dirs: &DataDirs) -> Result<Vec<Ready>> {
    let _quick = crate::quick::hold(dirs)?;
    Ok(load_queue(dirs)?.groups)
}

pub(super) fn cancel(dirs: &DataDirs, profile: &str, group: &str) -> Result<bool> {
    let _quick = crate::quick::hold(dirs)?;
    let mut queue = load_queue(dirs)?;
    let had = queue.groups.len();
    queue.groups.retain(|g| !(g.profile == profile && g.group == group));
    let found = queue.groups.len() != had;
    if found {
        save_queue(dirs, &queue)?;
    }
    Ok(found)
}

// ------------------------------------------------------------------------------------------------ switch

fn entry<'a>(profile: &'a Profile, m: &ReadyMod) -> Option<&'a ProfileMod> {
    profile.mods.list(m.kind).iter().find(|x| x.id == m.id)
}

/// The profile the group is for; None: it was deleted (another one may have its id now).
fn profile_of(dirs: &DataDirs, ready: &Ready) -> Result<Option<Profile>> {
    match crate::profile::get(dirs, &ready.profile) {
        Ok(p) => Ok(Some(p).filter(|p| p.created == ready.created)),
        Err(e) if e.code == ErrorCode::NotFound => Ok(None),
        Err(e) => Err(e),
    }
}

/// The profile already has what the group brings.
fn done(profile: &Profile, ready: &Ready) -> bool {
    ready.mods.iter().all(|m| entry(profile, m).is_some_and(|e| is(e, &m.to) && (e.enabled || !m.switch_on)))
}

/// The mod is in the profile as it was when the group was downloaded.
fn untouched(profile: &Profile, m: &ReadyMod) -> bool {
    match (entry(profile, m), &m.from) {
        (Some(e), Some(from)) => is(e, from),
        (None, None) => true,
        _ => false,
    }
}

fn names(ready: &Ready) -> Vec<String> {
    ready.mods.iter().map(|m| m.name.clone()).collect()
}

fn failed(ready: &Ready, error: Error, api: Option<String>) -> Outcome {
    Outcome::Failed(Failed::of(ready, error, api))
}

/// What one locked attempt did; the game's profile is written after the lock is let go.
enum Done {
    Saved(Switched),
    Outcome(Outcome),
}

/// Switches `ready` now if it can; the caller has checked for leftovers of a crash. `queue`: with a game of the profile
/// running, the group waits for it to close.
fn attempt(ctx: &Ctx, ready: &Ready, queue: bool) -> Result<Done> {
    let _quick = crate::quick::hold(ctx.dirs)?;
    let no = |code: ErrorCode, message: String| Ok(Done::Outcome(failed(ready, Error::new(code, message), None)));
    let Some(profile) = profile_of(ctx.dirs, ready)? else {
        return no(ErrorCode::NotFound, "The profile this update was for is gone.".into());
    };
    let wait = || {
        if queue {
            enqueue(ctx.dirs, ready)?;
        }
        Ok(Done::Outcome(Outcome::Waiting(ready.clone())))
    };
    if env::running(ctx, &profile.id)?.is_some() {
        return wait();
    }
    let mut switched = Switched {
        profile: ready.profile.clone(),
        group: ready.group.clone(),
        mods: ready.mods.clone(),
        notes: ready.notes.clone(),
        activated: Vec::new(),
        not_activated: Vec::new(),
        history: 0,
    };
    if done(&profile, ready) {
        unqueue(ctx.dirs, ready)?;
        return Ok(Done::Saved(switched));
    }
    let choices = choice::load(ctx.dirs).choices;
    for m in &ready.mods {
        let there = entry(&profile, m).is_some_and(|e| is(e, &m.to));
        if !there && !untouched(&profile, m) {
            return no(ErrorCode::Conflict, format!("{} changed since the update was downloaded. Check for updates again.", m.name));
        }
        // the player may have said so while the group waited
        if !there && m.from.as_ref().is_some_and(|f| *f != m.to) && choices.of(m.kind, &m.id) == choice::Choice::Stay {
            return no(ErrorCode::Conflict, format!("{} stays on the version you have, as you chose.", m.name));
        }
        if !in_library(ctx.dirs, &m.to) {
            return no(ErrorCode::Conflict, format!("The downloaded {} {} is no longer in the Library. Update again.", m.name, m.to.version));
        }
    }
    let games = env::games(ctx, &profile.id)?;
    if let Some((error, api)) = download::obstacle(ctx, &games, &profile, &ready.mods)? {
        return Ok(Done::Outcome(failed(ready, error, api)));
    }
    let changes: Vec<Change> = ready.mods.iter()
        .filter_map(|m| m.from.clone().map(|from| Change { kind: m.kind, id: m.id.clone(), from, to: m.to.clone() }))
        .collect();
    let added: Vec<LibraryRef> = ready.mods.iter().filter(|m| m.from.is_none()).map(|m| m.to.clone()).collect();
    let switched_on: Vec<String> = ready.mods.iter().filter(|m| m.switch_on).map(|m| format!("{}/{}", m.kind.as_str(), m.id)).collect();
    let history = history::next_id(ctx.dirs)?;
    let paths: Vec<PathBuf> = games.iter().map(|g| g.game.path.clone()).collect();
    let taken = match before::take(ctx.dirs, &profile.id, &paths, &changes) {
        Ok(t) => t,
        Err(e) => {
            let message = format!("Kiln couldn't keep a copy of the settings, so nothing changed. {}", e.message);
            return Ok(Done::Outcome(failed(ready, Error::new(e.code, message), None)));
        }
    };
    crash_point(Step::Taken);
    // the copy may have taken a while
    if env::running(ctx, &profile.id)?.is_some() {
        before::put_back(ctx.dirs, &taken)?;
        return wait();
    }
    let journal = Journal { format: FORMAT, history, ready: ready.clone(), changes, added, switched_on, taken };
    if let Err(e) = write(ctx.dirs, JOURNAL_FILE, &journal) {
        let _ = before::put_back(ctx.dirs, &journal.taken);
        return Err(e);
    }
    crash_point(Step::Journaled);
    let after = changed(&profile, &ready.mods);
    let prepared = crate::kept::prepare_saved(ctx.dirs, &profile, &after);
    crash_point(Step::KeptPrepared);
    if let Err(e) = crate::profile::save(ctx.dirs, &after) {
        prepared.abort();
        let _ = before::put_back(ctx.dirs, &journal.taken);
        remove(ctx.dirs, JOURNAL_FILE)?;
        return Ok(Done::Outcome(failed(ready, e, None)));
    }
    // from here on the new versions are the profile's: nothing below takes them back
    crash_point(Step::Saved);
    switched.notes.extend(prepared.commit());
    switched.notes.extend(journal.taken.notes.iter().cloned());
    crash_point(Step::Committed);
    switched.history = history;
    if let Err(e) = finish(ctx.dirs, &journal) {
        switched.notes.push(format!("The update is in, but Kiln couldn't write it down yet: {}", e.message));
    }
    Ok(Done::Saved(switched))
}

/// The history entry, the queue and the journal of a saved switch. What fails stays in the journal for [`recover`].
fn finish(dirs: &DataDirs, journal: &Journal) -> Result<()> {
    let entry = history::Entry {
        id: journal.history,
        at: crate::util::now_rfc3339(),
        profile: journal.ready.profile.clone(),
        created: journal.ready.created.clone(),
        names: names(&journal.ready),
        changes: journal.changes.clone(),
        added: journal.added.clone(),
        switched_on: journal.switched_on.clone(),
        taken: journal.taken.clone(),
        notes: journal.ready.notes.iter().chain(&journal.taken.notes).cloned().collect(),
        undone: false,
    };
    history::record(dirs, entry)?;
    crash_point(Step::Recorded);
    unqueue(dirs, &journal.ready)?;
    crash_point(Step::Unqueued);
    remove(dirs, JOURNAL_FILE)
}

/// Writes the profile into its games, and the outcome.
fn activated(dirs: &DataDirs, done: Done, progress: &mut dyn Progress) -> Outcome {
    match done {
        Done::Outcome(o) => o,
        Done::Saved(mut s) => {
            (s.activated, s.not_activated) = crate::modpack::pack::activate_loaded(dirs, &s.profile, progress);
            // (the outcome says it too: a list that cannot be written changes nothing about the update)
            let notes: Vec<String> = s.notes.iter().chain(&s.not_activated).cloned().collect();
            let _ = history::note(dirs, s.history, &notes);
            Outcome::Updated(s)
        }
    }
}

pub(super) fn switch(ctx: &Ctx, ready: &Ready, queue: bool) -> Result<Outcome> {
    recover(ctx)?;
    let done = attempt(ctx, ready, queue)?;
    Ok(activated(ctx.dirs, done, &mut NoProgress))
}

pub(super) fn switch_each(ctx: &Ctx, ready: &[Ready], progress: &mut dyn Progress) -> Vec<Outcome> {
    ready.iter().map(|r| {
        let outcome = super::planning::canceled(progress).and_then(|()| {
            progress.stage("switch");
            switch(ctx, r, true)
        });
        outcome.unwrap_or_else(|e| failed(r, e, None))
    }).collect()
}

pub(super) fn update(ctx: &Ctx, plan: &Plan, groups: Option<&[String]>, progress: &mut dyn Progress) -> Result<Vec<Outcome>> {
    let fetched = download::fetch(ctx, plan, groups, progress)?;
    let mut out = switch_each(ctx, &fetched.ready, progress);
    out.extend(fetched.failed.into_iter().map(Outcome::Failed));
    Ok(out)
}

pub(super) fn apply_queued(ctx: &Ctx, profile: Option<&str>) -> Result<Vec<Outcome>> {
    recover(ctx)?;
    let mut out = Vec::new();
    for ready in queued(ctx.dirs)?.into_iter().filter(|r| profile.is_none_or(|p| r.profile == p)) {
        if env::running(ctx, &ready.profile).is_ok_and(|g| g.is_some()) {
            continue;
        }
        let done = match attempt(ctx, &ready, true) {
            Ok(done) => done,
            // the data folder: this one waits on, and what went in before it is still told
            Err(e) => {
                out.push(failed(&ready, e, None));
                continue;
            }
        };
        let outcome = activated(ctx.dirs, done, &mut NoProgress);
        // what can never go in stops waiting; a disk that failed is tried again at the next Play
        if let Outcome::Failed(f) = &outcome
            && matches!(f.error.code, ErrorCode::Conflict | ErrorCode::Refused | ErrorCode::Unsupported | ErrorCode::NotFound)
        {
            // (one that cannot be taken off the list is tried, and told, again)
            let _ = crate::quick::hold(ctx.dirs).and_then(|_quick| unqueue(ctx.dirs, &ready));
        }
        out.push(outcome);
    }
    Ok(out)
}

pub(super) fn recover(ctx: &Ctx) -> Result<Vec<String>> {
    let (notes, saved) = {
        let _quick = crate::quick::hold(ctx.dirs)?;
        let Some(journal) = read::<Journal>(ctx.dirs, JOURNAL_FILE)? else { return Ok(Vec::new()) };
        if journal.format != FORMAT {
            return Err(Error::new(ErrorCode::Unsupported, "An update was cut off in a newer Kiln. Update Kiln to finish it."));
        }
        let list = names(&journal.ready).join(", ");
        match profile_of(ctx.dirs, &journal.ready)? {
            Some(p) if done(&p, &journal.ready) => {
                // no other switch before this one is written down: it would take the journal's place
                finish(ctx.dirs, &journal).map_err(|e| Error::new(e.code,
                    format!("The update of {list} is in, but Kiln couldn't write it down yet, so it can't start another one: {}", e.message)))?;
                (vec![format!("Kiln finished updating {list}.")], Some((p.id, journal.history)))
            }
            // its mods are neither as before nor as after: whoever changed them since had a reason, and the copy stays
            Some(p) if !journal.ready.mods.iter().all(|m| untouched(&p, m)) => {
                remove(ctx.dirs, JOURNAL_FILE)?;
                (vec![format!("The update of {list} was cut off, and its mods were changed since. They stay as they are now.")], None)
            }
            _ => {
                before::put_back(ctx.dirs, &journal.taken)?;
                remove(ctx.dirs, JOURNAL_FILE)?;
                (vec![format!("The update of {list} was cut off before it changed anything.")], None)
            }
        }
    };
    let mut notes = notes;
    if let Some((id, history)) = saved
        && env::running(ctx, &id).is_ok_and(|g| g.is_none())
    {
        let (_, not) = crate::modpack::pack::activate_loaded(ctx.dirs, &id, &mut NoProgress);
        let _ = history::note(ctx.dirs, history, &not);
        notes.extend(not);
    }
    Ok(notes)
}
