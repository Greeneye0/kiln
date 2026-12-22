//! [`super`]: each rule alone, and a pass over a real Library with the calls into `apply` stood in for. Plans and
//! downloads are read from JSON, so a field `apply` adds with a default does not break them.

use super::*;
use crate::updates::status::{SourceInfo, SourceOrigin};
use crate::util::rfc3339;
use crate::{Error, ErrorCode};
use serde_json::{json, Value};
use std::cell::{Cell, RefCell};

const NOW: i64 = 1_800_000_000;
const DAY: i64 = WAIT_SECS;

// ------------------------------------------------------------------------------------------------ the rules

/// Facts under which every rule holds.
fn good() -> Facts {
    Facts {
        scope: Scope::Profile { server_bound: false },
        switched_on: true,
        choice: Choice::Automatic,
        pack_brings: false,
        pack_copy: false,
        from_nexus: false,
        game_open: false,
        busy: false,
        checked_at: Some(NOW - 60),
        new_upload: false,
        fit: Compatibility::Compatible,
        source: Match::Same,
        owner: Match::Same,
        shared_with_server: false,
        shared_too: false,
        data_too_big: false,
        keeps_none: false,
        published: Some(NOW - 2 * DAY),
        now: NOW,
        server_time: Some(NOW),
        first_seen: Some(NOW),
        group_waits: false,
        download: Some(Download { brings_another: false, author: Match::Same }),
    }
}

type Break = fn(&mut Facts);

/// One way to break each rule, and nothing else.
const BREAKS: &[(Rule, Break)] = &[
    (Rule::SwitchedOff, |f| f.switched_on = false),
    (Rule::NotChosen, |f| f.choice = Choice::Ask),
    (Rule::NotChosen, |f| f.choice = Choice::Stay),
    (Rule::ServerBound, |f| f.scope = Scope::Profile { server_bound: true }),
    (Rule::ServerElsewhere, |f| f.scope = Scope::Server { local: false }),
    (Rule::PackBrings, |f| f.pack_brings = true),
    (Rule::PackCopy, |f| f.pack_copy = true),
    (Rule::FromNexus, |f| f.from_nexus = true),
    (Rule::GameOpen, |f| f.game_open = true),
    (Rule::Busy, |f| f.busy = true),
    (Rule::NotChecked, |f| f.checked_at = None),
    (Rule::NotChecked, |f| f.checked_at = Some(NOW - DAY - 1)),
    (Rule::NotChecked, |f| f.checked_at = Some(NOW + CLOCK_SKEW_SECS + 1)),
    (Rule::SameVersion, |f| f.new_upload = true),
    (Rule::NotCompatible, |f| f.fit = Compatibility::Unknown),
    (Rule::NotCompatible, |f| f.fit = Compatibility::Incompatible),
    (Rule::OtherSource, |f| f.source = Match::Different),
    (Rule::OtherSource, |f| f.source = Match::Unknown),
    (Rule::OtherOwner, |f| f.owner = Match::Different),
    (Rule::OtherOwner, |f| f.owner = Match::Unknown),
    (Rule::OtherAuthor, |f| f.download = Some(Download { brings_another: false, author: Match::Different })),
    (Rule::OtherAuthor, |f| f.download = Some(Download { brings_another: false, author: Match::Unknown })),
    (Rule::BringsAnother, |f| f.download = Some(Download { brings_another: true, author: Match::Same })),
    (Rule::SharedWithServer, |f| f.shared_with_server = true),
    (Rule::DataTooBig, |f| f.data_too_big = true),
    (Rule::NoWayBack, |f| f.keeps_none = true),
    (Rule::NoDate, |f| f.published = None),
    (Rule::FutureDate, |f| f.published = Some(NOW + 1)),
    (Rule::WrongClock, |f| f.server_time = Some(NOW - CLOCK_SKEW_SECS - 1)),
    (Rule::WrongClock, |f| f.server_time = Some(NOW + CLOCK_SKEW_SECS + 1)),
    (Rule::JustSeen, |f| {
        f.server_time = None;
        f.first_seen = Some(NOW - DAY + 1);
    }),
    (Rule::JustSeen, |f| {
        f.server_time = None;
        f.first_seen = None;
    }),
    (Rule::TooNew, |f| f.published = Some(NOW - DAY + 1)),
    (Rule::GroupWaits, |f| f.group_waits = true),
];

#[test]
fn with_every_condition_true_the_update_installs_itself() {
    assert_eq!(waits_for(&good()), []);
    // and before the download, which says the rest
    assert_eq!(waits_for(&Facts { download: None, ..good() }), []);
}

#[test]
fn each_rule_alone_stops_it() {
    for (i, (rule, spoil)) in BREAKS.iter().enumerate() {
        let mut f = good();
        spoil(&mut f);
        assert_eq!(waits_for(&f), [*rule], "case {i}");
        assert!(!rule.holds(&f) && rule.holds(&good()), "case {i}");
    }
    for rule in Rule::ALL {
        assert!(BREAKS.iter().any(|(r, _)| *r == rule), "{rule:?} has no case");
    }
    assert_eq!(serde_json::to_value(Rule::SharedWithServer).unwrap(), "shared-with-server");
}

#[test]
fn a_day_is_a_day_by_the_sources_date() {
    let at = |published: i64| Facts { published: Some(published), ..good() };
    assert_eq!(waits_for(&at(NOW - DAY)), []);
    assert_eq!(waits_for(&at(NOW - DAY + 1)), [Rule::TooNew]);
    assert_eq!(waits_for(&at(NOW)), [Rule::TooNew]);
}

/// A PC clock set ahead makes every version look old: the source's clock says otherwise, and without one the day is
/// counted from when Kiln first saw the version.
#[test]
fn a_clock_that_is_ahead_does_not_shorten_the_wait() {
    let year = 365 * DAY;
    let just_out = Facts { now: NOW + year, checked_at: Some(NOW + year), published: Some(NOW - 60), ..good() };
    assert_eq!(waits_for(&just_out), [Rule::WrongClock, Rule::TooNew]);
    assert_eq!(waits_for(&Facts { server_time: None, first_seen: Some(NOW + year), ..just_out }), [Rule::JustSeen]);
    // a day of Kiln knowing of it, with no source's clock: allowed
    assert_eq!(waits_for(&Facts { server_time: None, first_seen: Some(NOW - DAY), ..good() }), []);
    // a clock that is behind makes the date a future one
    let behind = Facts { now: NOW - 30 * DAY, checked_at: Some(NOW - 30 * DAY), server_time: None, first_seen: Some(NOW - 32 * DAY), ..good() };
    assert_eq!(waits_for(&behind), [Rule::FutureDate]);
}

#[test]
fn mods_that_server_and_players_share_wait_for_the_second_switch_and_never_on_a_server() {
    let shared = Facts { shared_with_server: true, ..good() };
    assert_eq!(waits_for(&shared), [Rule::SharedWithServer]);
    assert_eq!(waits_for(&Facts { shared_too: true, ..shared }), []);
    let server = Facts { scope: Scope::Server { local: true }, ..good() };
    assert_eq!(waits_for(&server), []);
    assert_eq!(waits_for(&Facts { shared_with_server: true, shared_too: true, ..server }), [Rule::SharedWithServer]);
}

// ------------------------------------------------------------------------------------------------ a Library

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> (Tmp, DataDirs) {
    let root = std::env::temp_dir().join(format!("kiln-updates-auto-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    (Tmp(root.clone()), DataDirs::at(root.join("data")))
}

/// Imports one version of a mod into the Library. `extra`: more of its manifest.
fn import(t: &Tmp, dirs: &DataDirs, id: &str, version: &str, extra: Value) -> LibraryRef {
    let folder = t.0.join("src").join(format!("{id}-{version}"));
    std::fs::create_dir_all(&folder).unwrap();
    let mut manifest = json!({"id": id, "version": version, "apiVersion": "0.2"});
    manifest.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
    std::fs::write(folder.join("kiln.mod.json"), manifest.to_string()).unwrap();
    let report = crate::library::import(dirs, &[folder], &mut crate::task::NoProgress).unwrap();
    report.imported.first().cloned().unwrap_or_else(|| panic!("{:?}", report))
}

fn by_ember(repository: &str) -> Value {
    json!({"authors": ["Ember"], "updates": {"provider": "github", "repository": repository}})
}

fn status(r: &LibraryRef, name: &str, repository: &str) -> ModUpdateStatus {
    let source = SourceInfo { provider: Provider::Github, destination: repository.into(), origin: SourceOrigin::Manifest, authenticated: false, spec: None, crucible: None };
    let mut s = ModUpdateStatus::new(r.clone(), name, Some(source)).with_state(UpdateState::Available);
    s.candidate_version = Some("1.5.0".into());
    s.checked_at = Some(rfc3339(NOW - 60));
    s
}

fn planned(from: &LibraryRef, name: &str) -> Value {
    json!({"kind": "kiln", "id": from.id, "name": name, "from": from, "version": "1.5.0",
        "source": {"provider": "github", "repository": "ember/glow", "releaseId": "1", "tag": "v1.5.0", "assetId": "2", "asset": "a.zip", "size": 10, "sha256": "ab"},
        "fit": "compatible", "side": null, "sharedWithServer": false, "published": rfc3339(NOW - 2 * DAY), "size": 10, "dataTooBig": false, "pageUrl": null})
}

fn plan_of(mods: Vec<Value>) -> Plan {
    let groups = if mods.is_empty() { json!([]) } else { json!([{"id": format!("kiln/{}", mods[0]["id"].as_str().unwrap()), "mods": mods}]) };
    serde_json::from_value(json!({"profile": "main", "groups": groups, "blocked": [], "running": null, "serverBound": false,
        "keepsNone": false, "downloadBytes": 10})).unwrap()
}

/// A downloaded group: (from, to) per mod; from None: a mod that comes along.
fn ready(mods: &[(Option<&LibraryRef>, &LibraryRef)]) -> Ready {
    let mods: Vec<Value> = mods.iter().map(|(from, to)| json!({"kind": "kiln", "id": to.id, "name": to.id, "from": from, "to": to})).collect();
    serde_json::from_value(json!({"profile": "main", "group": format!("kiln/{}", mods[0]["id"].as_str().unwrap()), "mods": mods, "notes": []})).unwrap()
}

struct Fake {
    plan: Result<Plan>,
    fetched: Fetched,
    /// The game started between the pass's question and the switch.
    queued: bool,
    server_time: Option<i64>,
    /// The number the switch gives its history entry; 0: the profile had it already.
    history: u64,
    /// What the player does while a group is switched.
    at_switch: Box<dyn Fn()>,
    calls: RefCell<Vec<String>>,
}

impl Fake {
    fn new(plan: Plan, ready: Vec<Ready>) -> Fake {
        Fake { plan: Ok(plan), fetched: Fetched { ready, failed: Vec::new() }, queued: false, server_time: Some(NOW), history: 7,
            at_switch: Box::new(|| ()), calls: RefCell::default() }
    }
    fn calls(&self) -> Vec<String> {
        self.calls.take()
    }
}

impl Updates for Fake {
    fn plan(&self, profile: &str, wanted: &[Wanted], _: &mut dyn Progress) -> Result<Plan> {
        assert!(wanted.iter().all(|w| !w.confirmed), "a pass never answers the player's question");
        self.calls.borrow_mut().push(format!("plan {profile} {}", wanted.len()));
        self.plan.clone()
    }
    fn fetch(&self, _: &Plan, groups: &[String], _: &mut dyn Progress) -> Result<Fetched> {
        self.calls.borrow_mut().push(format!("fetch {}", groups.join(",")));
        Ok(self.fetched.clone())
    }
    fn switch(&self, ready: &Ready) -> Result<Outcome> {
        self.calls.borrow_mut().push(format!("switch {}", ready.group));
        (self.at_switch)();
        if self.queued {
            return Ok(Outcome::Waiting(ready.clone()));
        }
        Ok(Outcome::Updated(serde_json::from_value(json!({"profile": ready.profile, "group": ready.group, "mods": ready.mods,
            "notes": [], "activated": [], "notActivated": [], "history": self.history})).unwrap()))
    }
    fn server_time(&self) -> Option<i64> {
        self.server_time
    }
}

fn pass_with(fake: &Fake, dirs: &DataDirs, statuses: &[ModUpdateStatus], busy: &dyn Fn() -> bool) -> Report {
    let pass = Pass { profile: "main", busy, now: NOW };
    run_with(fake, dirs, statuses, &pass, &mut crate::task::NoProgress)
}

fn pass(fake: &Fake, dirs: &DataDirs, statuses: &[ModUpdateStatus]) -> Report {
    pass_with(fake, dirs, statuses, &|| false)
}

fn rules_of(r: &Report) -> Vec<(&str, Vec<Rule>)> {
    r.waiting.iter().map(|w| (w.id.as_str(), w.rules.clone())).collect()
}

/// "glow" 1.4.0 installed and 1.5.0 to get, the main switch on and Automatic chosen.
fn glow(tag: &str) -> (Tmp, DataDirs, LibraryRef, LibraryRef) {
    let (t, dirs) = tmp(tag);
    let old = import(&t, &dirs, "glow", "1.4.0", by_ember("ember/glow"));
    let new = import(&t, &dirs, "glow", "1.5.0", by_ember("ember/glow"));
    choice::set_automatic(&dirs, true).unwrap();
    choice::set_mod(&dirs, ModKind::Kiln, "glow", Choice::Automatic).unwrap();
    (t, dirs, old, new)
}

#[test]
fn nothing_is_asked_about_until_both_switches_of_the_player_are_on() {
    let (t, dirs) = tmp("off");
    let old = import(&t, &dirs, "glow", "1.4.0", by_ember("ember/glow"));
    let statuses = [status(&old, "Glow", "ember/glow")];
    let fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![]);
    assert_eq!(pass(&fake, &dirs, &statuses), Report::default());
    assert!(!state_path(&dirs).exists() && !choice::path_of(&dirs).exists(), "off: nothing is written");
    // the mod's choice without the main switch, and the main switch without the mod's choice
    choice::set_mod(&dirs, ModKind::Kiln, "glow", Choice::Automatic).unwrap();
    pass(&fake, &dirs, &statuses);
    choice::set_mod(&dirs, ModKind::Kiln, "glow", Choice::Stay).unwrap();
    choice::set_automatic(&dirs, true).unwrap();
    pass(&fake, &dirs, &statuses);
    // and a file a newer Kiln wrote
    std::fs::write(choice::path_of(&dirs), r#"{"format": 2, "automatic": true, "mods": {"kiln/glow": "automatic"}}"#).unwrap();
    pass(&fake, &dirs, &statuses);
    assert_eq!(fake.calls(), Vec::<String>::new());
}

#[test]
fn an_update_that_passes_every_rule_installs_and_is_told_once() {
    let (_t, dirs, old, new) = glow("good");
    let fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &new)])]);
    let r = pass(&fake, &dirs, &[status(&old, "Glow", "ember/glow")]);
    assert_eq!((r.updated.len(), rules_of(&r)), (1, vec![]));
    assert_eq!(fake.calls(), ["plan main 1", "fetch kiln/glow", "switch kiln/glow"]);
    assert_eq!(read_state(&dirs).unwrap().untold, [7]);
    told(&dirs, &[7, 8]).unwrap();
    assert_eq!(read_state(&dirs).unwrap().untold, Vec::<u64>::new());
    assert!(untold(&dirs).unwrap().is_empty(), "nothing untold: the history is not even read");
}

#[test]
fn only_the_untold_entries_that_still_stand_are_told() {
    let entry = |id: u64, undone: bool| -> history::Entry {
        serde_json::from_value(json!({"id": id, "at": rfc3339(NOW), "profile": "main", "names": ["Glow"], "changes": [],
            "taken": {}, "undone": undone})).unwrap()
    };
    let picked = of_these(vec![entry(9, false), entry(8, true), entry(7, false)], &[7, 8]);
    assert_eq!(picked.iter().map(|e| e.id).collect::<Vec<_>>(), [7]);
}

#[test]
fn a_busy_launcher_and_a_failed_plan_change_nothing() {
    let (_t, dirs, old, new) = glow("busy");
    let statuses = [status(&old, "Glow", "ember/glow")];
    let mut plan = planned(&old, "Glow");
    plan["dataTooBig"] = json!(true);
    let fake = Fake::new(plan_of(vec![plan]), vec![]);
    assert_eq!(rules_of(&pass(&fake, &dirs, &statuses)), [("glow", vec![Rule::DataTooBig])]);
    assert_eq!(fake.calls(), ["plan main 1"]);
    let kept = waiting(&dirs, "main");
    assert_eq!((kept.len(), kept[0].name.as_str(), kept[0].version.as_deref()), (1, "Glow", Some("1.5.0")));
    assert!(waiting(&dirs, "other").is_empty());

    assert_eq!(pass_with(&fake, &dirs, &statuses, &|| true), Report::default());
    assert_eq!(fake.calls(), Vec::<String>::new());
    let mut offline = Fake::new(plan_of(vec![]), vec![ready(&[(Some(&old), &new)])]);
    offline.plan = Err(Error::new(ErrorCode::Network, "offline"));
    assert_eq!(pass(&offline, &dirs, &statuses), Report::default());
    assert_eq!(offline.calls(), ["plan main 1"]);
    assert_eq!(waiting(&dirs, "main"), kept, "what was known stays");
    // switched off: the reasons go
    choice::set_automatic(&dirs, false).unwrap();
    pass(&fake, &dirs, &statuses);
    assert!(waiting(&dirs, "main").is_empty());
}

#[test]
fn a_running_game_or_a_plan_without_a_button_stops_before_the_download() {
    let (_t, dirs, old, _new) = glow("running");
    let statuses = [status(&old, "Glow", "ember/glow")];
    let mut plan = plan_of(vec![planned(&old, "Glow")]);
    plan.running = Some("game".into());
    let fake = Fake::new(plan, vec![]);
    assert_eq!(rules_of(&pass(&fake, &dirs, &statuses)), [("glow", vec![Rule::GameOpen])]);
    assert_eq!(fake.calls(), ["plan main 1"]);

    let blocked = |why: &str| {
        let mut plan = plan_of(vec![]);
        plan.blocked = vec![serde_json::from_value(json!({"kind": "kiln", "id": "glow", "name": "Glow", "version": "1.5.0", "why": why,
            "message": "m", "api": null, "pageUrl": null})).unwrap()];
        Fake::new(plan, vec![])
    };
    let r = pass(&blocked("pinned"), &dirs, &statuses);
    assert_eq!((rules_of(&r), r.waiting[0].blocked), (vec![("glow", vec![Rule::PackBrings])], Some(Why::Pinned)));
    let r = pass(&blocked("needs-newer-kiln"), &dirs, &statuses);
    assert_eq!((rules_of(&r), r.waiting[0].blocked), (vec![("glow", vec![])], Some(Why::NeedsNewerKiln)));
    assert_eq!(pass(&blocked("not-newer"), &dirs, &statuses), Report::default());
    assert!(waiting(&dirs, "main").is_empty());
}

#[test]
fn what_only_the_download_shows_stops_the_switch() {
    let (t, dirs, old, new) = glow("download");
    let statuses = [status(&old, "Glow", "ember/glow")];
    let lib = import(&t, &dirs, "lantern", "1.0.0", json!({}));
    let along = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &new), (None, &lib)])]);
    assert_eq!(rules_of(&pass(&along, &dirs, &statuses)), [("glow", vec![Rule::BringsAnother])]);
    assert_eq!(along.calls(), ["plan main 1", "fetch kiln/glow"]);

    let mallory = import(&t, &dirs, "glow", "1.6.0", json!({"authors": ["Mallory"]}));
    let other = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &mallory)])]);
    assert_eq!(rules_of(&pass(&other, &dirs, &statuses)), [("glow", vec![Rule::OtherAuthor])]);
    assert_eq!(other.calls(), ["plan main 1", "fetch kiln/glow"]);
    let nobody = import(&t, &dirs, "glow", "1.7.0", json!({}));
    let unnamed = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &nobody)])]);
    assert_eq!(rules_of(&pass(&unnamed, &dirs, &statuses)), [("glow", vec![Rule::OtherAuthor])]);

    // apply's own question about authors is the same answer
    let mut asked = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![]);
    asked.fetched.failed = vec![apply::Failed { group: "kiln/glow".into(), names: vec!["Glow".into()], mods: vec!["kiln/glow".into()],
        error: Error::new(ErrorCode::Conflict, "other authors").with_detail(json!({"reason": "authors"})), api: None }];
    assert_eq!(rules_of(&pass(&asked, &dirs, &statuses)), [("glow", vec![Rule::OtherAuthor])]);
    // a download that broke off is not a reason to tell the player
    asked.fetched.failed[0].error = Error::new(ErrorCode::Network, "broke off");
    assert_eq!(pass(&asked, &dirs, &statuses), Report::default());
}

/// Two planned groups may be one after the download (`group` is then one of the two), and an archive may hold a version
/// of a mod nobody asked about: every mod of what is switched has passed the rules, or nothing is.
#[test]
fn every_mod_that_would_change_is_judged_whatever_group_it_was_planned_in() {
    let (t, dirs, old, new) = glow("merged");
    let lib = import(&t, &dirs, "lantern", "1.4.0", by_ember("ember/glow"));
    let lib_new = import(&t, &dirs, "lantern", "1.5.0", by_ember("ember/glow"));
    let statuses = [status(&old, "Glow", "ember/glow"), status(&lib, "Lantern", "ember/glow")];
    let mut plan = plan_of(vec![planned(&old, "Glow")]);
    plan.groups.extend(plan_of(vec![planned(&lib, "Lantern")]).groups);
    let both = ready(&[(Some(&old), &new), (Some(&lib), &lib_new)]);
    let r = pass(&Fake::new(plan.clone(), vec![both.clone()]), &dirs, &statuses);
    // Lantern was not chosen
    assert_eq!((r.updated.len(), rules_of(&r)), (0, vec![("glow", vec![Rule::GroupWaits])]), "{r:?}");
    choice::set_mod(&dirs, ModKind::Kiln, "lantern", Choice::Automatic).unwrap();
    assert_eq!(pass(&Fake::new(plan, vec![both.clone()]), &dirs, &statuses).updated.len(), 1);
    // not planned at all, though it has a version in the profile
    let fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![both]);
    assert_eq!(rules_of(&pass(&fake, &dirs, &statuses)), [("glow", vec![Rule::BringsAnother])]);
    assert_eq!(fake.calls(), ["plan main 2", "fetch kiln/glow"]);
}

#[test]
fn what_the_player_changes_during_the_download_counts() {
    let (t, dirs, old, new) = glow("changed-mind");
    let lib = import(&t, &dirs, "lantern", "1.4.0", by_ember("ember/glow"));
    let lib_new = import(&t, &dirs, "lantern", "1.5.0", by_ember("ember/glow"));
    choice::set_mod(&dirs, ModKind::Kiln, "lantern", Choice::Automatic).unwrap();
    let statuses = [status(&old, "Glow", "ember/glow"), status(&lib, "Lantern", "ember/glow")];
    let mut plan = plan_of(vec![planned(&old, "Glow")]);
    plan.groups.extend(plan_of(vec![planned(&lib, "Lantern")]).groups);
    let mut fake = Fake::new(plan, vec![ready(&[(Some(&old), &new)]), ready(&[(Some(&lib), &lib_new)])]);
    // while the first is switched, the player sets the second to Stay
    let at = dirs.clone();
    fake.at_switch = Box::new(move || {
        choice::set_mod(&at, ModKind::Kiln, "lantern", Choice::Stay).unwrap();
    });
    let r = pass(&fake, &dirs, &statuses);
    assert_eq!((r.updated.len(), rules_of(&r)), (1, vec![]), "a mod that is not Automatic has nothing to wait for");
    assert_eq!(fake.calls(), ["plan main 2", "fetch kiln/glow,kiln/lantern", "switch kiln/glow"]);
}

#[test]
fn updates_from_nexus_mods_wait_for_the_player() {
    let (_t, dirs, old, new) = glow("nexus");
    let mut plan = planned(&old, "Glow");
    plan["source"] = json!({"provider": "nexus", "modId": "316", "fileId": "8002", "chainId": "90316"});
    let fake = Fake::new(plan_of(vec![plan]), vec![]);
    let r = pass(&fake, &dirs, &[status(&old, "Glow", "ember/glow")]);
    assert_eq!(rules_of(&r), [("glow", vec![Rule::FromNexus])]);
    assert_eq!(fake.calls(), ["plan main 1"]);

    // and one the Library already has from there
    receipt::update(&dirs, |f| {
        f.bind_archive(std::slice::from_ref(&new), &"a".repeat(64));
        let r = f.receipts.iter_mut().find(|r| r.library_ref == new).unwrap();
        (r.provider, r.mod_id) = (ReceiptProvider::Nexus, "316".into());
        (true, ())
    }).unwrap();
    let fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &new)])]);
    let r = pass(&fake, &dirs, &[status(&old, "Glow", "ember/glow")]);
    assert_eq!((r.updated.len(), rules_of(&r)), (0, vec![("glow", vec![Rule::FromNexus])]));
}

#[test]
fn what_the_profile_had_already_is_not_news() {
    let (_t, dirs, old, new) = glow("had");
    let mut fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &new)])]);
    fake.history = 0;
    assert_eq!(pass(&fake, &dirs, &[status(&old, "Glow", "ember/glow")]), Report::default());
    assert!(read_state(&dirs).unwrap().untold.is_empty());
}

#[test]
fn a_game_that_starts_in_between_leaves_nothing_in_the_queue() {
    let (_t, dirs, old, new) = glow("queued");
    let mut fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &new)])]);
    fake.queued = true;
    let r = pass(&fake, &dirs, &[status(&old, "Glow", "ember/glow")]);
    assert_eq!((r.updated.len(), rules_of(&r)), (0, vec![("glow", vec![Rule::GameOpen])]));
    assert_eq!(fake.calls(), ["plan main 1", "fetch kiln/glow", "switch kiln/glow"]);
    assert!(read_state(&dirs).unwrap().untold.is_empty());
}

#[test]
fn mods_that_go_together_all_need_the_choice() {
    let (t, dirs, old, _new) = glow("group");
    let lib = import(&t, &dirs, "lantern", "1.4.0", by_ember("ember/glow"));
    let statuses = [status(&old, "Glow", "ember/glow"), status(&lib, "Lantern", "ember/glow")];
    let fake = Fake::new(plan_of(vec![planned(&old, "Glow"), planned(&lib, "Lantern")]), vec![]);
    let r = pass(&fake, &dirs, &statuses);
    assert_eq!(rules_of(&r), [("glow", vec![Rule::GroupWaits])]);
    assert_eq!(r.waiting[0].with.as_deref(), Some("Lantern"));
    // both are planned, so the plan sees what goes together
    assert_eq!(fake.calls(), ["plan main 2"]);
}

/// Play pressed after the download: the next pass finds the version in the Library, which has no date of its own.
#[test]
fn an_interrupted_pass_finishes_later_with_the_date_it_saw() {
    let (t, dirs, old, new) = glow("interrupted");
    let statuses = [status(&old, "Glow", "ember/glow")];
    let fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![ready(&[(Some(&old), &new)])]);
    let asked = Cell::new(0);
    // free before the plan and before the download, busy before the switch
    let r = pass_with(&fake, &dirs, &statuses, &|| {
        asked.set(asked.get() + 1);
        asked.get() > 2
    });
    assert_eq!(rules_of(&r), [("glow", vec![Rule::Busy])]);
    assert_eq!(fake.calls(), ["plan main 1", "fetch kiln/glow"]);

    let mut current = statuses[0].clone().with_state(UpdateState::Current);
    current.library_ref = new.clone();
    let mut from_library = planned(&old, "Glow");
    from_library["published"] = Value::Null;
    let again = Fake::new(plan_of(vec![from_library.clone()]), vec![ready(&[(Some(&old), &new)])]);
    assert_eq!(pass(&again, &dirs, std::slice::from_ref(&current)).updated.len(), 1);

    // another copy under that version is not the one that pass downloaded
    let other = import(&t, &dirs, "glow", "1.5.0", json!({"authors": ["Ember"], "description": "other bytes"}));
    assert_ne!(other.hash, new.hash);
    let swapped = Fake::new(plan_of(vec![from_library]), vec![ready(&[(Some(&old), &other)])]);
    let r = pass(&swapped, &dirs, &[current]);
    assert_eq!(rules_of(&r), [("glow", vec![Rule::NoDate])]);
    assert_eq!(swapped.calls(), ["plan main 1", "fetch kiln/glow"]);
}

#[test]
fn a_clock_ahead_of_the_sources_waits() {
    let (_t, dirs, old, _new) = glow("clock");
    let mut fake = Fake::new(plan_of(vec![planned(&old, "Glow")]), vec![]);
    fake.server_time = Some(NOW - 10 * DAY);
    let r = pass(&fake, &dirs, &[status(&old, "Glow", "ember/glow")]);
    assert_eq!(rules_of(&r), [("glow", vec![Rule::FutureDate, Rule::WrongClock])]);
    // no source's clock and never seen before
    fake.server_time = None;
    std::fs::remove_file(state_path(&dirs)).unwrap();
    let r = pass(&fake, &dirs, &[status(&old, "Glow", "ember/glow")]);
    assert_eq!(rules_of(&r), [("glow", vec![Rule::JustSeen])]);
}

#[test]
fn where_the_installed_copy_came_from_is_what_kiln_saw_else_what_it_says_itself() {
    let (t, dirs) = tmp("source");
    let said = import(&t, &dirs, "said", "1.0.0", by_ember("Ember/Glow"));
    let silent = import(&t, &dirs, "silent", "1.0.0", json!({}));
    let seen = import(&t, &dirs, "seen", "1.0.0", by_ember("ember/glow"));
    receipt::update(&dirs, |f| {
        f.bind_archive(std::slice::from_ref(&seen), &"a".repeat(64));
        let r = f.receipts.iter_mut().find(|r| r.library_ref == seen).unwrap();
        (r.provider, r.destination) = (ReceiptProvider::Github, "fork/glow".into());
        (true, ())
    }).unwrap();
    let receipts = receipt::load(&dirs).unwrap();
    let github = |d: &str| SourceIdentity { provider: Provider::Github, destination: d.into() };
    assert_eq!(came_from(&dirs, &receipts, &said), Some(github("ember/glow")));
    assert_eq!(came_from(&dirs, &receipts, &silent), None);
    // a fork: what Kiln saw wins over the manifest it carries from upstream
    assert_eq!(came_from(&dirs, &receipts, &seen), Some(github("fork/glow")));
    let upstream = github("ember/glow");
    assert_eq!(same(came_from(&dirs, &receipts, &seen).as_ref(), Some(&upstream)), Match::Different);
    assert_eq!(same(came_from(&dirs, &receipts, &silent).as_ref(), Some(&upstream)), Match::Unknown);
    // the account: another repository of the same owner is the same owner
    assert_eq!(owner_of(&github("ember/other")), owner_of(&upstream));
    let nexus = SourceIdentity { provider: Provider::Nexus, destination: "enshrouded/316/90316".into() };
    assert_eq!(owner_of(&nexus), (Provider::Nexus, "316"));
    assert_eq!(authors(&dirs, &said), Some(vec!["ember".to_string()]));
    assert_eq!(authors(&dirs, &silent), None);
}

#[test]
fn the_memory_of_a_newer_kiln_is_left_alone() {
    let (_t, dirs) = tmp("state");
    std::fs::create_dir_all(super::super::root_of(&dirs)).unwrap();
    let newer = r#"{"format": 2, "untold": [1]}"#;
    std::fs::write(state_path(&dirs), newer).unwrap();
    told(&dirs, &[1]).unwrap();
    assert_eq!(std::fs::read_to_string(state_path(&dirs)).unwrap(), newer);
    assert!(untold(&dirs).unwrap().is_empty() && waiting(&dirs, "main").is_empty());
    // a damaged one is begun again
    std::fs::write(state_path(&dirs), "{").unwrap();
    told(&dirs, &[1]).unwrap();
    assert_eq!(read_state(&dirs).unwrap().format, FORMAT);
}

#[test]
fn the_sources_clock_is_read_from_the_date_header() {
    assert_eq!(parse_http_date("Sun, 06 Nov 1994 08:49:37 GMT"), Some(784_111_777));
    for odd in ["", "Sunday, 06-Nov-94 08:49:37 GMT", "Sun, 06 Nov 1994 08:49:37 CET", "Sun, 06 Foo 1994 08:49:37 GMT", "soon"] {
        assert_eq!(parse_http_date(odd), None, "{odd:?}");
    }
    struct Says(&'static str);
    impl Transport for Says {
        fn exchange(&self, _: WireRequest) -> Result<net::Response> {
            Ok(net::Response { status: 200, headers: vec![("Date".into(), self.0.into())], body: b"x".to_vec() })
        }
        fn download(&self, req: WireRequest, sink: &mut dyn std::io::Write) -> Result<net::Response> {
            sink.write_all(b"streamed").unwrap();
            self.exchange(req)
        }
    }
    let request = || WireRequest { method: net::Method::Get, url: net::policy::parse_url("https://api.github.com/x").unwrap(), headers: Vec::new(),
        body: net::Body::Empty, max_response: 100 };
    let says = Says("Sun, 06 Nov 1994 08:49:37 GMT");
    let clock = ServerClock { inner: &says, seen: Mutex::new(None) };
    assert_eq!(clock.time(), None);
    clock.exchange(request()).unwrap();
    assert_eq!(clock.time(), Some(784_111_777));
    let clock = ServerClock { inner: &says, seen: Mutex::new(None) };
    let mut got = Vec::new();
    clock.download(request(), &mut got).unwrap();
    assert_eq!((got.as_slice(), clock.time()), (&b"streamed"[..], Some(784_111_777)));
}
