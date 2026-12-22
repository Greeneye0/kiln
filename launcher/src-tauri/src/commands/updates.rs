//! Tauri command: update checks for installed mods (kiln_manage::updates; docs/kiln/launcher/catalog.md, "Update
//! notices"). One command, `updates_check`, and one event, `kiln://mod-updates`, with the same payload (the
//! `CheckReport` of `kiln updates check --json`): the Catalog page and the main screen's mod list both read it.
//!
//! A check only reads: it downloads no mod, installs none, changes no profile and reloads nothing (what installs an
//! update is mod_updates.rs, in a build with the self-update). GitHub sources are read anonymously (no credential can be
//! sent: kiln_manage::updates::github); mods installed from Nexus Mods are checked through the launcher's own catalog,
//! with the player's sign-in when there is one, as before.
//!
//! Mods with no source of their own may get a candidate from a Crucible pack (kiln_manage::crucible::mod_updates: the
//! player's installed packs, then a bounded public search; nothing while Crucible is off). Such a candidate is shown with
//! its pack and creator and installed only by `updates_crucible_install`, the player's Install.
//!
//! The request may carry one change of a mod's update source, applied before the check: a manual mapping (refused
//! with `conflict` when the mod is checked against another place and the change is not confirmed), the confirmation
//! of a source that changed by itself, or the removal of a mapping.

use crate::state::{blocking, dirs};
use kiln_manage::manifest::{ModKind, UpdatesSpec};
use kiln_manage::net::{self, Transport, WireRequest};
use kiln_manage::paths::DataDirs;
use kiln_manage::task::Progress;
use kiln_manage::updates::coordinator::{self, CheckItem, CheckOptions, CheckReport, UpdateProvider};
use kiln_manage::updates::github::{self, GithubProvider};
use kiln_manage::updates::nexus::NexusProvider;
use kiln_manage::updates::receipt;
use kiln_manage::updates::{CrucibleProvider, ModUpdateStatus, Provider};
use kiln_manage::crucible::{mod_updates, Crucible};
use kiln_manage::Error;
use serde::Deserialize;
use std::sync::Mutex;
use tauri::{AppHandle, Emitter};

/// Emitted after every check with its `CheckReport`.
pub const EVENT: &str = "kiln://mod-updates";

/// One check at a time in this launcher.
static CHECKING: Mutex<()> = Mutex::new(());

/// A change of one mod's update source.
#[derive(Debug, Clone, Deserialize)]
#[serde(tag = "action", rename_all = "camelCase")]
pub enum SourceChange {
    /// The player says where the mod's updates are. `spec`: the manifest's `updates` shape. `confirm`: replace another
    /// source the mod is checked against.
    Map { kind: ModKind, id: String, spec: serde_json::Value, #[serde(default)] confirm: bool },
    /// The mod's source changed (another repository in a new version's manifest, a new install): accept it.
    Confirm { kind: ModKind, id: String },
    /// Forget the player's mapping.
    Unmap { kind: ModKind, id: String },
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct UpdatesRequest {
    /// No request to any provider: what is remembered.
    pub offline: bool,
    /// Ask again although a recent answer is remembered (a provider's request limit still holds).
    pub refresh: bool,
    /// The daily background check: a source answered within the last day is not asked again.
    pub automatic: bool,
    /// The providers this check asks; the others answer from what is remembered, as in an offline check. None: all.
    /// The Catalog page asks Nexus Mods only, so opening it sends nothing to GitHub.
    pub providers: Option<Vec<Provider>>,
    /// `<kind>/<id>` of the mods this check asks about; the others answer from what is remembered. None: all. "Check
    /// again" beside one mod asks (with `refresh`) about that one, not about every mod of the Library.
    pub mods: Option<Vec<String>>,
    pub source: Option<SourceChange>,
}

impl UpdatesRequest {
    /// Whether this check may send a request to `p`.
    fn asks(&self, p: Provider) -> bool {
        !self.offline && self.providers.as_ref().is_none_or(|l| l.contains(&p))
    }
}

/// A provider the request does not ask: it answers from what it remembers, with no request.
struct Remembered<'a>(&'a dyn UpdateProvider);

impl UpdateProvider for Remembered<'_> {
    fn provider(&self) -> Provider {
        self.0.provider()
    }
    fn check(&self, items: &[CheckItem], opts: &CheckOptions, progress: &mut dyn Progress) -> kiln_manage::Result<Vec<ModUpdateStatus>> {
        self.0.check(items, &CheckOptions { offline: true, refresh: false, automatic: false, ..opts.clone() }, progress)
    }
    fn check_unsourced(&self, targets: &[coordinator::Target], opts: &CheckOptions, progress: &mut dyn Progress) -> kiln_manage::Result<Vec<Option<ModUpdateStatus>>> {
        self.0.check_unsourced(targets, &CheckOptions { offline: true, refresh: false, automatic: false, ..opts.clone() }, progress)
    }
}

/// A provider that is asked about some of the mods; it answers for the others from what it remembers.
struct Only<'a>(&'a dyn UpdateProvider, &'a [String]);

impl Only<'_> {
    fn names(&self, r: &kiln_manage::library::LibraryRef) -> bool {
        self.1.iter().any(|m| m.split_once('/').is_some_and(|(kind, id)| kind == r.kind.as_str() && id == r.id))
    }
    /// `list` in its order, the named ones answered by `ask` and the others by `recall`.
    fn split<T: Clone, S>(&self, list: &[T], of: impl Fn(&T) -> &kiln_manage::library::LibraryRef,
        mut ask: impl FnMut(&[T]) -> kiln_manage::Result<Vec<S>>, mut recall: impl FnMut(&[T]) -> kiln_manage::Result<Vec<S>>) -> kiln_manage::Result<Vec<S>> {
        let (named, others): (Vec<T>, Vec<T>) = list.iter().cloned().partition(|x| self.names(of(x)));
        // what is remembered first: a provider's own list may be written anew by the question
        let mut others = if others.is_empty() { Vec::new() } else { recall(&others)? }.into_iter();
        let mut named = if named.is_empty() { Vec::new() } else { ask(&named)? }.into_iter();
        Ok(list.iter().filter_map(|x| if self.names(of(x)) { named.next() } else { others.next() }).collect())
    }
}

impl UpdateProvider for Only<'_> {
    fn provider(&self) -> Provider {
        self.0.provider()
    }
    fn check(&self, items: &[CheckItem], opts: &CheckOptions, progress: &mut dyn Progress) -> kiln_manage::Result<Vec<ModUpdateStatus>> {
        let progress = std::cell::RefCell::new(progress);
        self.split(items, |i| &i.target.library_ref, |l| self.0.check(l, opts, &mut **progress.borrow_mut()),
            |l| Remembered(self.0).check(l, opts, &mut **progress.borrow_mut()))
    }
    fn check_unsourced(&self, targets: &[coordinator::Target], opts: &CheckOptions, progress: &mut dyn Progress) -> kiln_manage::Result<Vec<Option<ModUpdateStatus>>> {
        let progress = std::cell::RefCell::new(progress);
        self.split(targets, |t| &t.library_ref, |l| self.0.check_unsourced(l, opts, &mut **progress.borrow_mut()),
            |l| Remembered(self.0).check_unsourced(l, opts, &mut **progress.borrow_mut()))
    }
}

/// A manual mapping's source, read by the manifest's own rules (the frontend's value is not trusted to follow them).
fn read_spec(value: &serde_json::Value) -> Result<UpdatesSpec, Error> {
    let text = serde_json::json!({ "updates": value }).to_string();
    let root = kiln_manage::jsonc::parse_tree(&text).map_err(|e| Error::invalid(e.to_string()))?;
    match kiln_manage::manifest::parse_updates(&root) {
        (Some(spec), _) => Ok(spec),
        (None, why) => Err(Error::invalid(format!("That is not an update source: {}.", why.unwrap_or_else(|| "nothing was given".into())))),
    }
}

fn apply(dirs: &DataDirs, change: &SourceChange, now: i64) -> Result<(), Error> {
    match change {
        SourceChange::Map { kind, id, spec, confirm } => receipt::set_manual_source(dirs, *kind, id, &read_spec(spec)?, *confirm, now),
        SourceChange::Unmap { kind, id } => receipt::clear_manual_source(dirs, *kind, id).map(|_| ()),
        SourceChange::Confirm { kind, id } => {
            let target = coordinator::targets(dirs)?.into_iter().find(|t| t.library_ref.kind == *kind && t.library_ref.id == *id)
                .ok_or_else(|| Error::not_found(format!("{id} is not in the library.")))?;
            coordinator::confirm_source(dirs, &target, now).map(|_| ())
        }
    }
}

/// The command without Tauri: the source change, then the check with these providers.
pub fn run(dirs: &DataDirs, providers: &[&dyn UpdateProvider], request: &UpdatesRequest, now: i64) -> Result<CheckReport, Error> {
    if let Some(change) = &request.source {
        apply(dirs, change, now)?;
    }
    let opts = CheckOptions { offline: request.offline, refresh: request.refresh && !request.offline, automatic: request.automatic, now, ..CheckOptions::manual() };
    let remembered: Vec<Remembered> = providers.iter().map(|p| Remembered(*p)).collect();
    let only: Vec<Only> = providers.iter().map(|p| Only(*p, request.mods.as_deref().unwrap_or_default())).collect();
    let providers: Vec<&dyn UpdateProvider> = providers.iter().zip(&remembered).zip(&only)
        .map(|((p, r), o)| match (request.offline || request.asks(p.provider()), &request.mods) {
            (false, _) => r as &dyn UpdateProvider,
            (true, Some(_)) if !request.offline => o,
            (true, _) => *p,
        })
        .collect();
    coordinator::check(dirs, &providers, &opts, &mut kiln_manage::task::NoProgress)
}

/// The transport of an offline check: it cannot send anything.
struct NoNetwork;

impl Transport for NoNetwork {
    fn exchange(&self, req: WireRequest) -> kiln_manage::Result<net::Response> {
        Err(net::network_error(&req.url))
    }
}

/// Looks for newer versions of the installed mods. Returns the result set and emits it as `kiln://mod-updates`.
#[tauri::command]
pub async fn updates_check(app: AppHandle, request: Option<UpdatesRequest>) -> Result<CheckReport, Error> {
    let report = check(request.unwrap_or_default()).await?;
    let _ = app.emit(EVENT, &report);
    Ok(report)
}

/// `updates_check` without the event (the MCP server's `updates_check` sends it itself: crate::mcp::read).
pub async fn check(request: UpdatesRequest) -> Result<CheckReport, Error> {
    blocking(move || {
        let _one = CHECKING.lock().unwrap_or_else(|e| e.into_inner());
        check_now(&request).inspect(remember)
    })
    .await
}

/// The last check's answers, as the window has them.
static LAST: Mutex<Option<CheckReport>> = Mutex::new(None);

fn remember(report: &CheckReport) {
    *LAST.lock().unwrap_or_else(|e| e.into_inner()) = Some(report.clone());
}

/// The last check's answers, or what is remembered on disk when there was none since the start. Blocks; no request.
/// (The installing of mod updates reads it for every list it draws: an offline check hashes every Kiln mod.)
#[cfg_attr(not(feature = "self-update"), allow(dead_code))]
pub(crate) fn last_report() -> Result<CheckReport, Error> {
    if let Some(r) = LAST.lock().unwrap_or_else(|e| e.into_inner()).clone() {
        return Ok(r);
    }
    let _one = CHECKING.lock().unwrap_or_else(|e| e.into_inner());
    check_now(&UpdatesRequest { offline: true, ..Default::default() }).inspect(remember)
}

/// (0.2.0-dev.32.36) What the last checks remember for each installed mod, no request sent (an offline check, no
/// event); None while another check runs or when it fails. The MCP server's `mods_list` (crate::mcp::read).
pub async fn remembered() -> Option<CheckReport> {
    blocking(|| {
        let _one = match CHECKING.try_lock() {
            Ok(g) => g,
            Err(std::sync::TryLockError::Poisoned(p)) => p.into_inner(),
            Err(std::sync::TryLockError::WouldBlock) => return Ok(None),
        };
        Ok(check_now(&UpdatesRequest { offline: true, ..Default::default() }).ok())
    })
    .await
    .ok()
    .flatten()
}

/// One check, under [`CHECKING`].
fn check_now(request: &UpdatesRequest) -> Result<CheckReport, Error> {
    let dirs = dirs()?;
    let real = net::UreqTransport::with_timeouts(github::REQUEST_TIMEOUT, github::REQUEST_TIMEOUT);
    let transport: &dyn Transport = if request.asks(Provider::Github) { &real } else { &NoNetwork };
    let github = GithubProvider::new(&dirs, transport, &github::user_agent());
    // the launcher's own catalog (the player's sign-in, if any); none in a build with Nexus Mods off
    let catalog = super::nexus::the_catalog().ok();
    let nexus = NexusProvider::new(&dirs, catalog.as_deref());
    // Crucible's packs, for the mods with no source of their own: none while Crucible is off in this build
    let service = super::crucible::service().ok();
    let packs = service.as_ref().map(|(ep, t)| {
        let transport: &dyn Transport = if request.asks(Provider::Crucible) { t.as_ref() } else { &NoNetwork };
        CrucibleProvider::new(&dirs, Crucible::new(ep, transport, &super::crucible::launcher_version()))
    });
    let mut providers: Vec<&dyn UpdateProvider> = vec![&github, &nexus];
    if let Some(p) = packs.as_ref().filter(|p| p.enabled()) {
        providers.push(p);
    }
    run(&dirs, &providers, request, kiln_manage::util::now_unix())
}

/// The player's Install of an update a Crucible pack offers for a mod with no source of its own (a task; result
/// `kiln_manage::crucible::mod_updates::InstallResult`). The archive the notice named is downloaded from Crucible's CDN
/// (size and sha256 checked) and imported into the Library (every kdh1 checked); no profile changes (the UI then offers
/// "Use <version>"). Refused with `conflict` (detail `{installed, candidate, reason}`) until the request carries
/// `acceptAuthors`, unless the copy comes from a pack the player installed (worked out again from their instances, never
/// from the request) and names the same, known authors as the installed version (0.2.0-dev.32.37: `TrustReason`).
#[tauri::command]
pub async fn updates_crucible_install(app: AppHandle, request: mod_updates::InstallRequest) -> Result<super::TaskId, Error> {
    let d = blocking(dirs).await?;
    let title = format!("Installing {} from a Crucible pack", request.id);
    Ok(super::app::spawn_task(&app, "updates_crucible_install", title, move |p| {
        let (ep, t) = super::crucible::service()?;
        let c = Crucible::new(&ep, t.as_ref(), &super::crucible::launcher_version());
        let r = mod_updates::install(&d, &c, &request, p)?;
        super::app::launcher_log("updates", &format!("installed {} {} from Crucible pack version {} (authors changed: {})", r.library_ref.id, r.library_ref.version, request.version_id, r.authors_changed));
        super::app::to_value(r)
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_manage::ErrorCode;
    use kiln_manage::updates::{SourceOrigin, UnknownReason, UpdateState};

    const NOW: i64 = 1_800_000_000;

    /// A provider that answers "a newer version is out" for everything and remembers the options it was given.
    struct Fake(Provider, Mutex<Vec<(usize, CheckOptions)>>);

    impl UpdateProvider for Fake {
        fn provider(&self) -> Provider {
            self.0
        }
        fn check(&self, items: &[CheckItem], opts: &CheckOptions, _: &mut dyn Progress) -> kiln_manage::Result<Vec<ModUpdateStatus>> {
            self.1.lock().unwrap().push((items.len(), opts.clone()));
            Ok(items.iter().map(|i| {
                let mut s = i.status(false).with_state(UpdateState::Available);
                s.candidate_version = Some("9.9.9".into());
                s
            }).collect())
        }
    }

    struct Tmp(std::path::PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    /// A data folder with two mods: one whose manifest names a GitHub repository, one with no source.
    fn library(tag: &str) -> (Tmp, DataDirs) {
        let root = std::env::temp_dir().join(format!("kiln-launcher-updates-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let dirs = DataDirs::at(root.join("data"));
        let mut folders = Vec::new();
        for (name, manifest) in [
            ("glow", r#"{"id": "lantern-glow", "version": "1.9.0", "apiVersion": "0.2", "updates": {"provider": "github", "repository": "example-org/lantern-glow"}}"#),
            ("local", r#"{"id": "local-tweaks", "version": "0.4.0", "apiVersion": "0.2"}"#),
        ] {
            std::fs::create_dir_all(root.join("src").join(name)).unwrap();
            std::fs::write(root.join("src").join(name).join("kiln.mod.json"), manifest).unwrap();
            folders.push(root.join("src").join(name));
        }
        assert_eq!(kiln_manage::library::import(&dirs, &folders, &mut kiln_manage::task::NoProgress).unwrap().imported.len(), 2);
        (Tmp(root), dirs)
    }

    fn of<'a>(r: &'a CheckReport, id: &str) -> &'a ModUpdateStatus {
        r.mods.iter().find(|m| m.library_ref.id == id).unwrap()
    }

    fn request(json: serde_json::Value) -> UpdatesRequest {
        serde_json::from_value(json).unwrap()
    }

    fn snapshot(dir: &std::path::Path) -> Vec<(String, Vec<u8>)> {
        fn walk(d: &std::path::Path, root: &std::path::Path, out: &mut Vec<(String, Vec<u8>)>) {
            for e in std::fs::read_dir(d).into_iter().flatten().flatten() {
                if e.path().is_dir() { walk(&e.path(), root, out) } else { out.push((e.path().strip_prefix(root).unwrap().display().to_string(), std::fs::read(e.path()).unwrap())) }
            }
        }
        let mut out = Vec::new();
        walk(dir, dir, &mut out);
        out.sort();
        out
    }

    #[test]
    fn the_request_becomes_the_checks_options_and_the_result_is_one_status_per_mod() {
        let (_t, dirs) = library("options");
        let gh = Fake(Provider::Github, Mutex::default());
        let r = run(&dirs, &[&gh], &UpdatesRequest::default(), NOW).unwrap();
        assert_eq!(r.mods.len(), 2);
        assert_eq!((of(&r, "lantern-glow").state, of(&r, "lantern-glow").candidate_version.as_deref()), (UpdateState::Available, Some("9.9.9")));
        assert_eq!((of(&r, "local-tweaks").state, of(&r, "local-tweaks").source.as_ref()), (UpdateState::Unsupported, None));
        run(&dirs, &[&gh], &request(serde_json::json!({"automatic": true})), NOW).unwrap();
        run(&dirs, &[&gh], &request(serde_json::json!({"refresh": true})), NOW).unwrap();
        // offline wins over refresh: an offline check never asks again
        let r = run(&dirs, &[&gh], &request(serde_json::json!({"offline": true, "refresh": true})), NOW).unwrap();
        assert!(r.offline);
        let seen: Vec<(usize, bool, bool, bool)> = gh.1.lock().unwrap().iter().map(|(n, o)| (*n, o.offline, o.refresh, o.automatic)).collect();
        assert_eq!(seen, [(1, false, false, false), (1, false, false, true), (1, false, true, false), (1, true, false, false)]);
        // the payload is the CLI's document: camelCase keys of CheckReport
        let v = serde_json::to_value(&r).unwrap();
        assert!(v["checkedAt"].is_string() && v["mods"][0]["libraryRef"]["id"].is_string() && v["mods"][0]["pageUrl"].is_null(), "{v}");
    }

    /// The Catalog's check asks Nexus Mods only: GitHub answers from what it remembers, with no request.
    #[test]
    fn a_provider_the_request_does_not_ask_is_checked_offline() {
        let (_t, dirs) = library("providers");
        let gh = Fake(Provider::Github, Mutex::default());
        let nx = Fake(Provider::Nexus, Mutex::default());
        // one mod on each provider: local-tweaks gets a Nexus Mods source by hand
        let to_nexus = request(serde_json::json!({"offline": true, "source": {"action": "map", "kind": "kiln", "id": "local-tweaks",
            "spec": {"provider": "nexus", "gameId": 5811, "modId": 316, "fileChainId": "90316"}}}));
        run(&dirs, &[&gh, &nx], &to_nexus, NOW).unwrap();
        let only_nexus = request(serde_json::json!({"providers": ["nexus"], "refresh": true}));
        assert!(only_nexus.asks(Provider::Nexus) && !only_nexus.asks(Provider::Github));
        run(&dirs, &[&gh, &nx], &only_nexus, NOW).unwrap();
        run(&dirs, &[&gh, &nx], &request(serde_json::json!({"providers": ["github", "nexus"]})), NOW).unwrap();
        run(&dirs, &[&gh, &nx], &UpdatesRequest::default(), NOW).unwrap();
        let seen = |f: &Fake| -> Vec<(usize, bool, bool)> { f.1.lock().unwrap().iter().map(|(n, o)| (*n, o.offline, o.refresh)).collect() };
        // the offline mapping, then: GitHub remembered only (no request, no refresh), asked, asked
        assert_eq!(seen(&gh), [(1, true, false), (1, true, false), (1, false, false), (1, false, false)]);
        assert_eq!(seen(&nx), [(1, true, false), (1, false, true), (1, false, false), (1, false, false)]);
        assert!(!request(serde_json::json!({"offline": true, "providers": ["nexus"]})).asks(Provider::Nexus));
        assert!(UpdatesRequest::default().asks(Provider::Github));
    }

    /// "Check again" beside one mod: that one is asked about, however recent its answer, and the others are not. Each
    /// answer stays with its own mod.
    #[test]
    fn a_check_of_one_mod_asks_about_that_one_alone() {
        let (_t, dirs) = library("one-mod");
        let gh = Fake(Provider::Github, Mutex::default());
        let map = |id: &str, repo: &str| request(serde_json::json!({"offline": true, "source": {"action": "map", "kind": "kiln", "id": id,
            "spec": {"provider": "github", "repository": repo}}}));
        run(&dirs, &[&gh], &map("local-tweaks", "example-org/local-tweaks"), NOW).unwrap();
        gh.1.lock().unwrap().clear();
        for (mods, asked, recalled) in [(serde_json::json!(["kiln/local-tweaks"]), 1, 1), (serde_json::json!(["kiln/lantern-glow", "kiln/local-tweaks"]), 2, 0),
            (serde_json::json!(["emf/lantern-glow", "gone"]), 0, 2)] {
            let r = run(&dirs, &[&gh], &request(serde_json::json!({"refresh": true, "mods": mods})), NOW).unwrap();
            let ids: Vec<&str> = r.mods.iter().map(|m| m.library_ref.id.as_str()).collect();
            assert_eq!(ids, ["lantern-glow", "local-tweaks"]);
            let count = |refresh: bool| gh.1.lock().unwrap().iter().filter(|(_, o)| o.refresh == refresh && o.offline != refresh).map(|(n, _)| n).sum::<usize>();
            assert_eq!((count(true), count(false)), (asked, recalled));
            gh.1.lock().unwrap().clear();
        }
        // offline: nothing is asked, whatever is named
        run(&dirs, &[&gh], &request(serde_json::json!({"offline": true, "refresh": true, "mods": ["kiln/local-tweaks"]})), NOW).unwrap();
        assert!(gh.1.lock().unwrap().iter().all(|(n, o)| *n == 2 && o.offline && !o.refresh));
    }

    /// Crucible's packs, for mods with no source: asked only when the request asks Crucible; otherwise offline.
    #[test]
    fn crucible_is_asked_only_about_mods_with_no_source_and_only_when_the_request_names_it() {
        struct Packs(Mutex<Vec<(Vec<String>, bool)>>);
        impl UpdateProvider for Packs {
            fn provider(&self) -> Provider {
                Provider::Crucible
            }
            fn check(&self, _: &[CheckItem], _: &CheckOptions, _: &mut dyn Progress) -> kiln_manage::Result<Vec<ModUpdateStatus>> {
                panic!("no mod has Crucible as its own source")
            }
            fn check_unsourced(&self, targets: &[coordinator::Target], opts: &CheckOptions, _: &mut dyn Progress) -> kiln_manage::Result<Vec<Option<ModUpdateStatus>>> {
                self.0.lock().unwrap().push((targets.iter().map(|t| t.library_ref.id.clone()).collect(), opts.offline));
                Ok(vec![None; targets.len()])
            }
        }
        let (_t, dirs) = library("crucible");
        let (gh, packs) = (Fake(Provider::Github, Mutex::default()), Packs(Mutex::default()));
        run(&dirs, &[&gh, &packs], &request(serde_json::json!({"providers": ["nexus"]})), NOW).unwrap();
        run(&dirs, &[&gh, &packs], &UpdatesRequest::default(), NOW).unwrap();
        let r = run(&dirs, &[&gh, &packs], &request(serde_json::json!({"providers": ["crucible"]})), NOW).unwrap();
        // local-tweaks has no source; lantern-glow names its GitHub repository and is never handed to Crucible
        assert_eq!(*packs.0.lock().unwrap(), [(vec!["local-tweaks".to_string()], true), (vec!["local-tweaks".to_string()], false), (vec!["local-tweaks".to_string()], false)]);
        assert_eq!(of(&r, "local-tweaks").state, UpdateState::Unsupported);
    }

    #[test]
    fn the_source_dialog_gets_the_complete_source_spec() {
        let (_t, dirs) = library("source-spec");
        let gh = Fake(Provider::Github, Mutex::default());
        let spec = serde_json::json!({"provider": "github", "repository": "example-org/lantern-glow",
            "tagPattern": "mods/glow/v{version}", "asset": "glow-{version}.zip", "channel": "prerelease"});
        let req = request(serde_json::json!({"offline": true, "source": {"action": "map", "kind": "kiln", "id": "lantern-glow", "spec": spec}}));
        let r = run(&dirs, &[&gh], &req, NOW).unwrap();
        let json = serde_json::to_value(of(&r, "lantern-glow")).unwrap();
        assert_eq!(json["source"]["spec"], spec, "opening and saving the dialog must preserve the source's tag, asset and channel");
    }

    #[test]
    fn a_mapping_is_read_by_the_manifests_rules_and_a_changed_source_needs_the_players_yes() {
        let (_t, dirs) = library("mapping");
        let gh = Fake(Provider::Github, Mutex::default());
        let map = |id: &str, spec: serde_json::Value, confirm: bool| request(serde_json::json!({"offline": true, "source": {"action": "map", "kind": "kiln", "id": id, "spec": spec, "confirm": confirm}}));
        // a mod without a source gets one from the player
        let r = run(&dirs, &[&gh], &map("local-tweaks", serde_json::json!({"provider": "github", "repository": "example-org/local-tweaks"}), false), NOW).unwrap();
        let s = of(&r, "local-tweaks").source.clone().unwrap();
        assert_eq!((s.destination.as_str(), s.origin), ("example-org/local-tweaks", SourceOrigin::Manual));
        // what is not a source by the manifest's rules is refused, and nothing is checked
        let asked = gh.1.lock().unwrap().len();
        for bad in [serde_json::json!({"provider": "github", "repository": "https://github.com/a/b"}), serde_json::json!({"provider": "github", "repository": "a/b", "url": "https://evil.example"}),
            serde_json::json!({"provider": "feed", "url": "https://evil.example/feed.json"}), serde_json::json!("example-org/x"), serde_json::Value::Null] {
            let e = run(&dirs, &[&gh], &map("local-tweaks", bad.clone(), true), NOW).unwrap_err();
            assert_eq!(e.code, ErrorCode::InvalidArgument, "{bad}");
        }
        assert_eq!(gh.1.lock().unwrap().len(), asked);
        // the authored mod was checked against its manifest's repository; another place needs a yes
        run(&dirs, &[&gh], &UpdatesRequest::default(), NOW).unwrap();
        let elsewhere = serde_json::json!({"provider": "github", "repository": "someone-else/lantern-glow"});
        let e = run(&dirs, &[&gh], &map("lantern-glow", elsewhere.clone(), false), NOW).unwrap_err();
        assert_eq!(e.code, ErrorCode::Conflict);
        let r = run(&dirs, &[&gh], &request(serde_json::json!({"offline": true})), NOW).unwrap();
        assert_eq!(of(&r, "lantern-glow").source.as_ref().unwrap().destination, "example-org/lantern-glow", "nothing changed without the yes");
        let r = run(&dirs, &[&gh], &map("lantern-glow", elsewhere, true), NOW).unwrap();
        assert_eq!(of(&r, "lantern-glow").source.as_ref().unwrap().destination, "someone-else/lantern-glow");
        // the mapping removed: the manifest's source is another place than the accepted one, so it waits for a yes
        let unmap = request(serde_json::json!({"offline": true, "source": {"action": "unmap", "kind": "kiln", "id": "lantern-glow"}}));
        let r = run(&dirs, &[&gh], &unmap, NOW).unwrap();
        assert_eq!((of(&r, "lantern-glow").state, of(&r, "lantern-glow").reason), (UpdateState::Unknown, Some(UnknownReason::SourceConflict)));
        let confirm = request(serde_json::json!({"offline": true, "source": {"action": "confirm", "kind": "kiln", "id": "lantern-glow"}}));
        let r = run(&dirs, &[&gh], &confirm, NOW).unwrap();
        let s = of(&r, "lantern-glow");
        assert_eq!((s.state, s.source.as_ref().unwrap().destination.as_str(), s.source.as_ref().unwrap().origin), (UpdateState::Available, "example-org/lantern-glow", SourceOrigin::Manifest));
        // a mod that is not there
        let ghost = request(serde_json::json!({"source": {"action": "confirm", "kind": "kiln", "id": "ghost"}}));
        assert_eq!(run(&dirs, &[&gh], &ghost, NOW).unwrap_err().code, ErrorCode::NotFound);
    }

    /// The launcher half of "no auto install" on the Rust side: a check that finds updates leaves the library and the
    /// profiles byte for byte as they were.
    #[test]
    fn a_check_that_finds_updates_changes_nothing_but_its_own_files() {
        let (_t, dirs) = library("no-install");
        let gh = Fake(Provider::Github, Mutex::default());
        let before = snapshot(&dirs.library());
        for req in [UpdatesRequest::default(), request(serde_json::json!({"automatic": true})), request(serde_json::json!({"refresh": true}))] {
            let r = run(&dirs, &[&gh], &req, NOW).unwrap();
            assert_eq!(of(&r, "lantern-glow").state, UpdateState::Available);
        }
        assert_eq!(snapshot(&dirs.library()), before);
        assert!(!dirs.profiles().exists());
        let mut top: Vec<String> = std::fs::read_dir(&dirs.root).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
        top.sort();
        assert_eq!(top, ["library", "updates"]);
    }
}
