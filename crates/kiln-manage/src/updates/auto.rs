//! Updates that install themselves: which mods may, and why the others wait.
//!
//! Every condition is one named [`Rule`], and a mod is updated only when all of them hold for it ([`waits_for`]).
//! What Kiln does not know counts against: no date, no verdict, no record of where the installed copy came from.
//!
//! [`run`] is one pass over the profile on screen. The launcher calls it after the daily check, while nothing else
//! runs. It never complains: offline, or when something fails, nothing is updated and a later pass tries again. What
//! it did is told to the player once ([`untold`], [`told`]); why a mod waits is kept ([`waiting`]).
//!
//! The wait of a day is by the date the mod's source gives the version. A PC clock that is ahead must not shorten it:
//! the clock is compared with the time the source's answers carry, and where none does, Kiln has to have known of the
//! version for a day itself.
//!
//! A pass keeps its memory in `<data>/updates/auto.json`. Losing it only makes updates wait longer.

use super::apply::{self, Fetched, Outcome, Plan, PlanMod, Ready, ReadyMod, Switched, Wanted, Why};
use super::choice::{self, Choice, Choices};
use super::history;
use super::receipt::{self, ReceiptFile, ReceiptProvider, SourceIdentity, NEXUS_DESTINATION};
use super::status::{Compatibility, ModUpdateStatus, Provider, UpdateState};
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::net::{self, Transport, WireRequest};
use crate::paths::DataDirs;
use crate::task::Progress;
use crate::util::parse_rfc3339;
use crate::Result;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Mutex;

/// How long a version has been out before it installs itself.
pub const WAIT_SECS: i64 = 24 * 60 * 60;
/// How far the PC's clock may be from the source's.
pub const CLOCK_SKEW_SECS: i64 = 60 * 60;
pub const STATE_FILE: &str = "auto.json";
const FORMAT: u32 = 1;
/// The most versions remembered; the ones seen longest ago go first.
const KNOWN_MAX: usize = 200;
/// The largest manifest read for its author names.
const MAX_MANIFEST_BYTES: u64 = 2 * 1024 * 1024;

// ------------------------------------------------------------------------------------------------ the rules

/// A condition an update needs before it installs itself, named after why the mod waits when it does not hold.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum Rule {
    /// The main switch is on; for a server's mods, that server's switch.
    SwitchedOff,
    /// The player chose Automatic for the mod.
    NotChosen,
    /// The profile is not bound to a server.
    ServerBound,
    /// The server is on this PC.
    ServerElsewhere,
    /// No modpack brings the mod.
    PackBrings,
    /// The new version is not a copy from someone's Crucible pack.
    PackCopy,
    /// A game of the profile does not run.
    GameOpen,
    /// The launcher does nothing else, and no game is starting.
    Busy,
    /// A check succeeded within the last day.
    NotChecked,
    /// The version is a higher one, not the same one published again.
    SameVersion,
    /// The new version loads here.
    NotCompatible,
    /// It comes from where the installed copy came from.
    OtherSource,
    /// The same account holds that source.
    OtherOwner,
    /// It names the same authors.
    OtherAuthor,
    /// It brings no other mod along.
    BringsAnother,
    /// Server and players do not need it in the same version, or the second switch is on (never for a server's mods).
    SharedWithServer,
    /// The mod's own data is small enough to copy.
    DataTooBig,
    /// Settings keeps an earlier version to go back to.
    NoWayBack,
    /// The source says when the version came out.
    NoDate,
    /// That date is not in the future.
    FutureDate,
    /// This PC's clock agrees with the source's.
    WrongClock,
    /// Without a source's clock: Kiln has known of the version for a day.
    JustSeen,
    /// The version has been out for a day.
    TooNew,
    /// Every mod that goes together with it may install itself.
    GroupWaits,
}

/// Whether two things are the same, as far as Kiln knows.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Match {
    Same,
    Different,
    Unknown,
}

/// Whose mods are asked about.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Scope {
    /// A profile of this launcher. `server_bound`: it belongs to a server.
    Profile { server_bound: bool },
    /// A server's own mods. `local`: the server runs on this PC.
    Server { local: bool },
}

/// What only the download shows.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Download {
    /// A mod the profile does not have, or has switched off, would come with it.
    pub brings_another: bool,
    pub author: Match,
}

/// Everything the rules look at, for one mod. Times are unix seconds.
#[derive(Debug, Clone, Copy)]
pub struct Facts {
    pub scope: Scope,
    /// The main switch, or the server's.
    pub switched_on: bool,
    pub choice: Choice,
    pub pack_brings: bool,
    pub pack_copy: bool,
    pub game_open: bool,
    pub busy: bool,
    /// When the last successful check answered. None: never, or a later try failed.
    pub checked_at: Option<i64>,
    pub new_upload: bool,
    pub fit: Compatibility,
    pub source: Match,
    pub owner: Match,
    pub shared_with_server: bool,
    /// The second switch.
    pub shared_too: bool,
    pub data_too_big: bool,
    pub keeps_none: bool,
    /// When the source says the new version came out.
    pub published: Option<i64>,
    /// The PC's clock.
    pub now: i64,
    /// The time a source's answer carried.
    pub server_time: Option<i64>,
    /// When a pass first saw this version, by the PC's clock.
    pub first_seen: Option<i64>,
    /// Another mod of the group waits.
    pub group_waits: bool,
    /// None before the download: the rules about it hold until then.
    pub download: Option<Download>,
}

impl Facts {
    /// The earlier of the two clocks, so a PC clock that is ahead does not make a version older.
    fn earliest_now(&self) -> i64 {
        self.server_time.map_or(self.now, |s| s.min(self.now))
    }
}

impl Rule {
    /// Every rule, in the order a player is told them: what they decided, what is in the way now, then what is the
    /// matter with the new version.
    pub const ALL: [Rule; 24] = [
        Rule::SwitchedOff,
        Rule::NotChosen,
        Rule::ServerBound,
        Rule::ServerElsewhere,
        Rule::PackBrings,
        Rule::PackCopy,
        Rule::GameOpen,
        Rule::Busy,
        Rule::NotChecked,
        Rule::SameVersion,
        Rule::NotCompatible,
        Rule::OtherSource,
        Rule::OtherOwner,
        Rule::OtherAuthor,
        Rule::BringsAnother,
        Rule::SharedWithServer,
        Rule::DataTooBig,
        Rule::NoWayBack,
        Rule::NoDate,
        Rule::FutureDate,
        Rule::WrongClock,
        Rule::JustSeen,
        Rule::TooNew,
        Rule::GroupWaits,
    ];

    /// Whether the condition holds, so this rule does not stop the update.
    pub fn holds(self, f: &Facts) -> bool {
        match self {
            Rule::SwitchedOff => f.switched_on,
            Rule::NotChosen => f.choice == Choice::Automatic,
            Rule::ServerBound => f.scope != Scope::Profile { server_bound: true },
            Rule::ServerElsewhere => f.scope != Scope::Server { local: false },
            Rule::PackBrings => !f.pack_brings,
            Rule::PackCopy => !f.pack_copy,
            Rule::GameOpen => !f.game_open,
            Rule::Busy => !f.busy,
            Rule::NotChecked => f.checked_at.is_some_and(|at| at <= f.now + CLOCK_SKEW_SECS && f.now - at <= super::STALE_AFTER_SECS),
            Rule::SameVersion => !f.new_upload,
            Rule::NotCompatible => f.fit == Compatibility::Compatible,
            Rule::OtherSource => f.source == Match::Same,
            Rule::OtherOwner => f.owner == Match::Same,
            Rule::OtherAuthor => f.download.is_none_or(|d| d.author == Match::Same),
            Rule::BringsAnother => f.download.is_none_or(|d| !d.brings_another),
            Rule::SharedWithServer => !f.shared_with_server || (f.shared_too && matches!(f.scope, Scope::Profile { .. })),
            Rule::DataTooBig => !f.data_too_big,
            Rule::NoWayBack => !f.keeps_none,
            Rule::NoDate => f.published.is_some(),
            Rule::FutureDate => f.published.is_none_or(|p| p <= f.earliest_now()),
            Rule::WrongClock => f.server_time.is_none_or(|s| s.abs_diff(f.now) <= CLOCK_SKEW_SECS as u64),
            Rule::JustSeen => f.server_time.is_some() || f.first_seen.is_some_and(|at| f.now - at >= WAIT_SECS),
            // a date in the future is FutureDate's to say
            Rule::TooNew => f.published.is_none_or(|p| p > f.earliest_now() || f.earliest_now() - p >= WAIT_SECS),
            Rule::GroupWaits => !f.group_waits,
        }
    }
}

/// The rules that do not hold, the most telling first. Empty: the update may install itself.
pub fn waits_for(f: &Facts) -> Vec<Rule> {
    Rule::ALL.into_iter().filter(|r| !r.holds(f)).collect()
}

// ------------------------------------------------------------------------------------------------ source and authors

/// Where an installed copy came from, as far as Kiln knows: what it saw when the bytes arrived, else what that
/// version's own manifest says.
fn came_from(dirs: &DataDirs, receipts: &ReceiptFile, r: &LibraryRef) -> Option<SourceIdentity> {
    let seen = receipts.receipt(r).and_then(|x| match x.provider {
        ReceiptProvider::Github => Some(SourceIdentity { provider: Provider::Github, destination: x.destination.to_ascii_lowercase() }),
        ReceiptProvider::Nexus => Some(SourceIdentity {
            provider: Provider::Nexus,
            destination: format!("{NEXUS_DESTINATION}/{}/{}", x.mod_id, x.file_chain_id.as_deref().unwrap_or_default()),
        }),
        ReceiptProvider::Local => None,
    });
    seen.or_else(|| {
        let folder = crate::library::path_of(dirs, r).ok()?;
        super::coordinator::authored(r.kind, &folder).map(|spec| SourceIdentity::of(&spec))
    })
}

/// The source the check asked.
fn checked_source(s: &ModUpdateStatus) -> Option<SourceIdentity> {
    s.source.as_ref().map(|i| SourceIdentity {
        provider: i.provider,
        destination: if i.provider == Provider::Github { i.destination.to_ascii_lowercase() } else { i.destination.clone() },
    })
}

fn same<T: PartialEq>(a: Option<T>, b: Option<T>) -> Match {
    match (a, b) {
        (Some(a), Some(b)) if a == b => Match::Same,
        (Some(_), Some(_)) => Match::Different,
        _ => Match::Unknown,
    }
}

/// The account that holds a source: a GitHub repository's owner, a Nexus Mods page.
fn owner_of(s: &SourceIdentity) -> (Provider, &str) {
    let mut parts = s.destination.split('/');
    let owner = if s.provider == Provider::Nexus { parts.nth(1) } else { parts.next() };
    (s.provider, owner.unwrap_or_default())
}

/// The authors a Library entry's own manifest names (its kind's manifest file, or the manifest inside a packaged Kiln
/// mod), for comparing: lower case, sorted. None: it names nobody, or there is no manifest of the author's to read.
fn authors(dirs: &DataDirs, r: &LibraryRef) -> Option<Vec<String>> {
    let folder = crate::library::path_of(dirs, r).ok()?;
    let record = crate::library::record(dirs, r).ok()?;
    let names: Vec<String> = match crate::mod_package::payload(&record) {
        Some(package) => crate::mod_package::manifest(&folder.join(package)).ok()?.authors,
        None => {
            let file = match r.kind {
                ModKind::Kiln => crate::manifest::KILN_MANIFEST,
                ModKind::Native => crate::manifest::NATIVE_MANIFEST,
                _ => "mod.json",
            };
            let root = super::coordinator::authored_manifest(&folder, file, MAX_MANIFEST_BYTES)?.1.to_value();
            ["authors", "author"].iter()
                .filter_map(|key| root.get(*key))
                .flat_map(|v| match v.as_array() {
                    Some(list) => list.iter().filter_map(serde_json::Value::as_str).collect(),
                    None => v.as_str().into_iter().collect::<Vec<_>>(),
                })
                .map(str::to_string)
                .collect()
        }
    };
    let mut out: Vec<String> = names.iter().map(|a| a.trim().to_lowercase()).filter(|a| !a.is_empty()).collect();
    out.sort();
    out.dedup();
    (!out.is_empty()).then_some(out)
}

// ------------------------------------------------------------------------------------------------ what a pass keeps

/// A mod the player set to Automatic that did not install itself.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Waiting {
    pub profile: String,
    pub kind: ModKind,
    pub id: String,
    pub name: String,
    pub version: Option<String>,
    /// The rules that did not hold, the most telling first. Empty: [`Waiting::blocked`] says why.
    pub rules: Vec<Rule>,
    /// The plan has no Update button for it either.
    pub blocked: Option<Why>,
    /// With [`Rule::GroupWaits`]: the name of the mod that holds the group back.
    pub with: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct State {
    format: u32,
    /// History entries made by a pass that the player has not been told about.
    untold: Vec<u64>,
    /// By `<kind>/<id>@<version>`.
    known: BTreeMap<String, Known>,
    waiting: Vec<Waiting>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct Known {
    first_seen: i64,
    published: Option<i64>,
    /// The Library entry a pass downloaded as this version.
    hash: Option<String>,
}

fn state_path(dirs: &DataDirs) -> PathBuf {
    super::root_of(dirs).join(STATE_FILE)
}

/// The memory, empty when there is none or it cannot be read. None: a newer Kiln wrote it.
fn read_state(dirs: &DataDirs) -> Option<State> {
    let value = crate::util::read_json::<serde_json::Value>(&state_path(dirs)).ok().flatten().unwrap_or_default();
    if value.get("format").and_then(serde_json::Value::as_u64).is_some_and(|f| f > u64::from(FORMAT)) {
        return None;
    }
    Some(serde_json::from_value(value).unwrap_or_default())
}

fn update_state<T>(dirs: &DataDirs, f: impl FnOnce(&mut State) -> T) -> Result<T> {
    let _lock = super::lock(dirs)?;
    let newer = read_state(dirs).is_none();
    let mut state = read_state(dirs).unwrap_or_default();
    let out = f(&mut state);
    if !newer {
        state.format = FORMAT;
        crate::util::write_json_atomic(&state_path(dirs), &state)?;
    }
    Ok(out)
}

/// Why the profile's mods that are set to Automatic have not updated, as of the last pass.
pub fn waiting(dirs: &DataDirs, profile: &str) -> Vec<Waiting> {
    read_state(dirs).unwrap_or_default().waiting.into_iter().filter(|w| w.profile == profile).collect()
}

fn of_these(entries: Vec<history::Entry>, ids: &[u64]) -> Vec<history::Entry> {
    entries.into_iter().filter(|e| ids.contains(&e.id) && !e.undone).collect()
}

/// The updates that installed themselves and the player has not been told about, the newest first.
pub fn untold(dirs: &DataDirs) -> Result<Vec<history::Entry>> {
    let ids = read_state(dirs).unwrap_or_default().untold;
    if ids.is_empty() {
        return Ok(Vec::new());
    }
    Ok(of_these(history::list(dirs)?, &ids))
}

/// The player has been told about these.
pub fn told(dirs: &DataDirs, ids: &[u64]) -> Result<()> {
    update_state(dirs, |s| s.untold.retain(|id| !ids.contains(id)))
}

fn version_key(kind: ModKind, id: &str, version: &str) -> String {
    format!("{}@{version}", choice::key(kind, id))
}

/// Notes each planned version the first time it is seen, with its date. -> what is known of all of them.
fn remember(dirs: &DataDirs, plan: &Plan, now: i64) -> Result<BTreeMap<String, Known>> {
    update_state(dirs, |s| {
        for m in plan.groups.iter().flat_map(|g| &g.mods) {
            let k = s.known.entry(version_key(m.kind, &m.id, &m.version)).or_insert_with(|| Known { first_seen: now, ..Default::default() });
            // seen "later than now": the clock was set back since, and the count starts again
            k.first_seen = k.first_seen.min(now);
            if let Some(p) = m.published.as_deref().and_then(parse_rfc3339) {
                k.published = Some(p);
            }
        }
        while s.known.len() > KNOWN_MAX {
            let Some(oldest) = s.known.iter().min_by_key(|(_, k)| k.first_seen).map(|(key, _)| key.clone()) else { break };
            s.known.remove(&oldest);
        }
        s.known.clone()
    })
}

// ------------------------------------------------------------------------------------------------ one pass

/// The calls a pass makes into [`apply`], so a test can stand in for them.
pub trait Updates {
    fn plan(&self, profile: &str, wanted: &[Wanted], progress: &mut dyn Progress) -> Result<Plan>;
    fn fetch(&self, plan: &Plan, groups: &[String], progress: &mut dyn Progress) -> Result<Fetched>;
    fn switch(&self, ready: &Ready) -> Result<Outcome>;
    fn cancel(&self, profile: &str, group: &str) -> Result<()>;
    /// The time a source's answer carried during this pass, when one did.
    fn server_time(&self) -> Option<i64>;
}

/// `Mon, 21 Dec 2026 20:59:00 GMT`, the form of a `Date` header.
fn parse_http_date(text: &str) -> Option<i64> {
    const MONTHS: [&str; 12] = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
    let parts: Vec<&str> = text.split_ascii_whitespace().collect();
    let [_, day, month, year, time, "GMT"] = parts.as_slice() else { return None };
    let month = MONTHS.iter().position(|m| m == month)? + 1;
    parse_rfc3339(&format!("{year}-{month:02}-{day}T{time}Z"))
}

/// The connection GitHub is asked over, noting the time its answers carry.
struct ServerClock<'a> {
    inner: &'a dyn Transport,
    seen: Mutex<Option<i64>>,
}

impl ServerClock<'_> {
    fn note(&self, r: &net::Response) {
        if let Some(t) = r.header("date").and_then(parse_http_date) {
            *self.seen.lock().unwrap_or_else(|e| e.into_inner()) = Some(t);
        }
    }

    fn time(&self) -> Option<i64> {
        *self.seen.lock().unwrap_or_else(|e| e.into_inner())
    }
}

impl Transport for ServerClock<'_> {
    fn exchange(&self, req: WireRequest) -> Result<net::Response> {
        let r = self.inner.exchange(req)?;
        self.note(&r);
        Ok(r)
    }

    fn download(&self, req: WireRequest, sink: &mut dyn std::io::Write) -> Result<net::Response> {
        let r = self.inner.download(req, sink)?;
        self.note(&r);
        Ok(r)
    }
}

struct Live<'a> {
    ctx: &'a apply::Ctx<'a>,
    clock: ServerClock<'a>,
}

impl Live<'_> {
    fn ctx(&self) -> apply::Ctx<'_> {
        apply::Ctx { github: &self.clock, ..*self.ctx }
    }
}

impl Updates for Live<'_> {
    fn plan(&self, profile: &str, wanted: &[Wanted], progress: &mut dyn Progress) -> Result<Plan> {
        apply::plan(&self.ctx(), profile, wanted, progress)
    }
    fn fetch(&self, plan: &Plan, groups: &[String], progress: &mut dyn Progress) -> Result<Fetched> {
        apply::fetch(&self.ctx(), plan, Some(groups), progress)
    }
    fn switch(&self, ready: &Ready) -> Result<Outcome> {
        apply::switch(&self.ctx(), ready)
    }
    fn cancel(&self, profile: &str, group: &str) -> Result<()> {
        apply::cancel(self.ctx.dirs, profile, group).map(|_| ())
    }
    fn server_time(&self) -> Option<i64> {
        self.clock.time()
    }
}

/// What a pass is about.
pub struct Pass<'a> {
    /// The profile on screen.
    pub profile: &'a str,
    /// The launcher's own word: a task other than this one runs, or a game is starting or running. Asked before the
    /// plan and again before every switch.
    pub busy: &'a dyn Fn() -> bool,
    /// The PC's clock, unix seconds.
    pub now: i64,
}

#[derive(Debug, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Report {
    pub updated: Vec<Switched>,
    pub waiting: Vec<Waiting>,
}

/// One pass: updates what the player set to Automatic and every rule allows. `statuses`: the check's answers
/// (`CheckReport::mods`). Run it as a task that can be canceled: Play must not wait for it.
pub fn run(ctx: &apply::Ctx, statuses: &[ModUpdateStatus], pass: &Pass, progress: &mut dyn Progress) -> Report {
    let live = Live { ctx, clock: ServerClock { inner: ctx.github, seen: Mutex::new(None) } };
    run_with(&live, ctx.dirs, statuses, pass, progress)
}

/// [`run`] over other hands.
pub fn run_with(updates: &dyn Updates, dirs: &DataDirs, statuses: &[ModUpdateStatus], pass: &Pass, progress: &mut dyn Progress) -> Report {
    let mut report = Report::default();
    if let Err(e) = one_pass(updates, dirs, statuses, pass, progress, &mut report) {
        crate::logs::launcher_note("updates", &format!("automatic updates stopped: {}", e.message));
    }
    report
}

struct Judge<'a> {
    dirs: &'a DataDirs,
    statuses: &'a [ModUpdateStatus],
    pass: &'a Pass<'a>,
    choices: Choices,
    receipts: ReceiptFile,
    known: BTreeMap<String, Known>,
    server_time: Option<i64>,
}

impl Judge<'_> {
    fn chosen(&self, kind: ModKind, id: &str) -> bool {
        self.choices.of(kind, id) == Choice::Automatic
    }

    fn facts(&self, plan: &Plan, m: &PlanMod) -> Facts {
        let status = self.statuses.iter().find(|s| s.library_ref.kind == m.kind && s.library_ref.id == m.id);
        let new = status.and_then(checked_source);
        let old = came_from(self.dirs, &self.receipts, &m.from);
        let known = self.known.get(&version_key(m.kind, &m.id, &m.version));
        Facts {
            scope: Scope::Profile { server_bound: plan.server_bound },
            switched_on: self.choices.automatic,
            choice: self.choices.of(m.kind, &m.id),
            pack_brings: false, // the plan puts such a mod in `blocked`
            pack_copy: matches!(m.source, apply::Source::Crucible { .. }) || new.as_ref().is_some_and(|s| s.provider == Provider::Crucible),
            game_open: plan.running.is_some(),
            busy: (self.pass.busy)(),
            checked_at: status.filter(|s| !s.stale).and_then(|s| s.checked_at.as_deref()).and_then(parse_rfc3339),
            new_upload: status.is_some_and(|s| s.state == UpdateState::NewUpload),
            fit: m.fit,
            source: same(old.as_ref(), new.as_ref()),
            owner: same(old.as_ref().map(owner_of), new.as_ref().map(owner_of)),
            shared_with_server: m.shared_with_server,
            shared_too: self.choices.shared_too,
            data_too_big: m.data_too_big,
            keeps_none: plan.keeps_none,
            published: m.published.as_deref().and_then(parse_rfc3339).or_else(|| known.and_then(|k| k.published)),
            now: self.pass.now,
            server_time: self.server_time,
            first_seen: known.map(|k| k.first_seen),
            group_waits: false,
            download: None,
        }
    }

    /// The facts once the download is there. A date remembered from an earlier pass counts only for the very copy
    /// that pass downloaded.
    fn downloaded(&self, plan: &Plan, m: &PlanMod, ready: &Ready) -> Facts {
        let mut f = self.facts(plan, m);
        let to = ready.mods.iter().find(|r| r.kind == m.kind && r.id == m.id).map(|r| &r.to);
        if m.published.is_none() {
            let known = self.known.get(&version_key(m.kind, &m.id, &m.version));
            f.published = known.filter(|k| to.is_some_and(|to| k.hash.as_deref() == Some(to.hash.as_str()))).and_then(|k| k.published);
        }
        f.download = Some(Download {
            brings_another: ready.mods.iter().any(comes_along),
            author: same(authors(self.dirs, &m.from), to.and_then(|to| authors(self.dirs, to))),
        });
        f
    }

    fn wait(&self, m: &PlanMod, rules: Vec<Rule>, with: Option<String>) -> Waiting {
        Waiting {
            profile: self.pass.profile.to_string(),
            kind: m.kind,
            id: m.id.clone(),
            name: m.name.clone(),
            version: Some(m.version.clone()),
            rules,
            blocked: None,
            with,
        }
    }

    /// The group's mods the player set to Automatic wait, when any mod of it has a rule against it. -> whether.
    fn hold(&self, judged: &[(&PlanMod, Vec<Rule>)], report: &mut Report) -> bool {
        let Some(blocker) = judged.iter().find(|(_, rules)| !rules.is_empty()).map(|(m, _)| m.name.clone()) else { return false };
        for (m, rules) in judged.iter().filter(|(m, _)| self.chosen(m.kind, &m.id)) {
            report.waiting.push(if rules.is_empty() {
                self.wait(m, vec![Rule::GroupWaits], Some(blocker.clone()))
            } else {
                self.wait(m, rules.clone(), None)
            });
        }
        true
    }
}

/// A mod the switch would add or switch on, beside the ones the player has.
fn comes_along(m: &ReadyMod) -> bool {
    m.from.is_none() || m.switch_on
}

fn one_pass(updates: &dyn Updates, dirs: &DataDirs, statuses: &[ModUpdateStatus], pass: &Pass, progress: &mut dyn Progress,
            report: &mut Report) -> Result<()> {
    let choices = choice::load(dirs).choices;
    let chosen = |s: &ModUpdateStatus| choices.of(s.library_ref.kind, &s.library_ref.id) == Choice::Automatic;
    // Every newer version, so the plan sees what goes together; and a chosen mod whose newer version the Library
    // already has (a pass that was interrupted after its download).
    let wanted: Vec<Wanted> = statuses.iter()
        .filter(|s| matches!(s.state, UpdateState::Available | UpdateState::NewUpload) || (s.state == UpdateState::Current && chosen(s)))
        .map(|s| Wanted { status: s.clone(), confirmed: false })
        .collect();
    if !choices.automatic || !wanted.iter().any(|w| chosen(&w.status)) {
        return keep_waiting(dirs, pass.profile, &[]);
    }
    if (pass.busy)() {
        return Ok(());
    }
    let plan = updates.plan(pass.profile, &wanted, progress)?;
    let judge = Judge {
        dirs,
        statuses,
        pass,
        receipts: receipt::load(dirs)?,
        known: remember(dirs, &plan, pass.now)?,
        server_time: updates.server_time(),
        choices: choices.clone(),
    };

    for b in plan.blocked.iter().filter(|b| b.why != Why::NotNewer && judge.chosen(b.kind, &b.id)) {
        report.waiting.push(Waiting {
            profile: pass.profile.to_string(),
            kind: b.kind,
            id: b.id.clone(),
            name: b.name.clone(),
            version: b.version.clone(),
            rules: (b.why == Why::Pinned).then_some(Rule::PackBrings).into_iter().collect(),
            blocked: Some(b.why),
            with: None,
        });
    }
    let mut eligible = Vec::new();
    for g in &plan.groups {
        let judged: Vec<_> = g.mods.iter().map(|m| (m, waits_for(&judge.facts(&plan, m)))).collect();
        // a group no rule is against is one the player chose as a whole (Rule::NotChosen)
        if !judge.hold(&judged, report) {
            eligible.push(g.id.clone());
        }
    }
    if eligible.is_empty() || progress.canceled() {
        return keep_waiting(dirs, pass.profile, &report.waiting);
    }

    let fetched = updates.fetch(&plan, &eligible, progress)?;
    for failed in &fetched.failed {
        let other_authors = failed.error.detail.as_ref().is_some_and(|d| d["reason"] == "authors");
        if let Some(g) = plan.groups.iter().find(|g| g.id == failed.group).filter(|_| other_authors) {
            report.waiting.extend(g.mods.iter().filter(|m| judge.chosen(m.kind, &m.id)).map(|m| judge.wait(m, vec![Rule::OtherAuthor], None)));
        } else {
            crate::logs::launcher_note("updates", &format!("automatic update of {}: {}", failed.names.join(", "), failed.error.message));
        }
    }
    let judge = Judge { known: keep_downloads(dirs, &plan, &fetched)?, ..judge };
    for ready in &fetched.ready {
        let Some(g) = plan.groups.iter().find(|g| g.id == ready.group) else { continue };
        let judged: Vec<_> = g.mods.iter().map(|m| (m, waits_for(&judge.downloaded(&plan, m, ready)))).collect();
        if judge.hold(&judged, report) {
            continue;
        }
        if progress.canceled() {
            break;
        }
        match updates.switch(ready)? {
            Outcome::Updated(s) => {
                update_state(dirs, |state| state.untold.push(s.history))?;
                report.updated.push(s);
            }
            // the game started in between: nothing that installs itself waits in the queue
            Outcome::Waiting(r) => {
                updates.cancel(&r.profile, &r.group)?;
                report.waiting.extend(g.mods.iter().map(|m| judge.wait(m, vec![Rule::GameOpen], None)));
            }
            Outcome::Failed(f) => {
                crate::logs::launcher_note("updates", &format!("automatic update of {}: {}", f.names.join(", "), f.error.message));
            }
        }
    }
    keep_waiting(dirs, pass.profile, &report.waiting)
}

fn keep_waiting(dirs: &DataDirs, profile: &str, waiting: &[Waiting]) -> Result<()> {
    // nothing kept and nothing to keep: no file is written
    if waiting.is_empty() && self::waiting(dirs, profile).is_empty() {
        return Ok(());
    }
    update_state(dirs, |s| {
        s.waiting.retain(|w| w.profile != profile);
        s.waiting.extend_from_slice(waiting);
    })
}

/// Notes what was downloaded with the source's date, under the version as the Library spells it: a later pass finds it
/// there, where it has no date.
fn keep_downloads(dirs: &DataDirs, plan: &Plan, fetched: &Fetched) -> Result<BTreeMap<String, Known>> {
    update_state(dirs, |s| {
        for ready in &fetched.ready {
            for m in plan.groups.iter().filter(|g| g.id == ready.group).flat_map(|g| &g.mods) {
                // without a date from the source, what an earlier pass noted stays
                if m.published.is_none() {
                    continue;
                }
                let planned = s.known.get(&version_key(m.kind, &m.id, &m.version)).cloned();
                let to = ready.mods.iter().find(|r| r.kind == m.kind && r.id == m.id);
                if let (Some(mut k), Some(to)) = (planned, to) {
                    k.hash = Some(to.to.hash.clone());
                    s.known.insert(version_key(m.kind, &m.id, &to.to.version), k);
                }
            }
        }
        s.known.clone()
    })
}

#[cfg(test)]
#[path = "auto_tests.rs"]
mod tests;
