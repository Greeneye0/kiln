//! Updates that put themselves on a server: only one on this PC, only with that server's own switch on, only mods set
//! to Automatic, and only what every rule of [`crate::updates::auto`] allows. A mod its players need too is never one
//! of them, and neither is one that would need a yes, a stop or a restart from Kiln.

use super::record;
use super::{fetch, installed, plan, put, trouble, Host};
use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::server::instance::{ServerInstance, ServerRunner};
use crate::task::Progress;
use crate::updates::apply::{authors, shared_with_server, Ctx, Outcome, Plan, PlanMod, Ready, Source, Wanted, Why};
use crate::updates::auto::{came_from, checked_source, keep_downloads, owner_of, remember, same, version_key, waits_for, Download, Facts,
    Known, Pass, Report, Rule, Scope, ServerClock, Waiting};
use crate::updates::choice::{self, Choice, Choices};
use crate::updates::receipt::{self, ReceiptFile};
use crate::updates::status::{ModUpdateStatus, Provider, UpdateState};
use crate::util::parse_rfc3339;
use crate::Result;
use std::collections::BTreeMap;
use std::sync::Mutex;

/// Why the server's mods that are set to Automatic have not updated, as of the last pass.
pub fn waiting_automatic(dirs: &DataDirs, instance: &ServerInstance) -> Result<Vec<Waiting>> {
    Ok(record::load(dirs, instance)?.waiting)
}

/// One pass over one server. It never complains: when something fails nothing is updated and a later pass tries again.
/// What it put in is an [`super::Entry`] with `automatic` set, until the player has been told.
pub fn auto(ctx: &Ctx, host: &dyn Host, statuses: &[ModUpdateStatus], pass: &Pass, progress: &mut dyn Progress) -> Report {
    let mut report = Report::default();
    if let Err(e) = one_pass(ctx, host, statuses, pass, progress, &mut report) {
        crate::logs::launcher_note("updates", &format!("automatic updates of {} stopped: {}", host.instance().name, e.message));
    }
    report
}

fn on_this_pc(instance: &ServerInstance) -> bool {
    instance.dir.is_some() && !matches!(instance.runner, ServerRunner::Rented | ServerRunner::Control)
}

struct Judge<'a> {
    dirs: &'a DataDirs,
    server: &'a str,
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

    fn facts(&self, m: &PlanMod) -> Facts {
        let status = self.statuses.iter().find(|s| s.library_ref.kind == m.kind && s.library_ref.id == m.id);
        let new = status.and_then(checked_source);
        let old = came_from(self.dirs, &self.receipts, &m.from);
        let known = self.known.get(&version_key(m.kind, &m.id, &m.version));
        Facts {
            scope: Scope::Server { local: true },
            switched_on: self.choices.server_on(self.server),
            choice: self.choices.of(m.kind, &m.id),
            pack_brings: false,
            pack_copy: matches!(m.source, Source::Crucible { .. }) || new.as_ref().is_some_and(|s| s.provider == Provider::Crucible),
            from_nexus: matches!(m.source, Source::Nexus { .. }) || new.as_ref().is_some_and(|s| s.provider == Provider::Nexus),
            // (a running server takes a staged update at its next start)
            game_open: false,
            busy: (self.pass.busy)(),
            checked_at: status.filter(|s| !s.stale).and_then(|s| s.checked_at.as_deref()).and_then(parse_rfc3339),
            new_upload: status.is_some_and(|s| s.state == UpdateState::NewUpload),
            fit: m.fit,
            source: same(old.as_ref(), new.as_ref()),
            owner: same(old.as_ref().map(owner_of), new.as_ref().map(owner_of)),
            shared_with_server: m.shared_with_server,
            shared_too: false,
            data_too_big: false,
            keeps_none: false,
            published: m.published.as_deref().and_then(parse_rfc3339).or_else(|| known.and_then(|k| k.published)),
            now: self.pass.now,
            server_time: self.server_time,
            first_seen: known.map(|k| k.first_seen),
            group_waits: false,
            download: None,
        }
    }

    fn downloaded(&self, m: &PlanMod, to: &LibraryRef, brings_another: bool) -> Facts {
        let mut f = self.facts(m);
        if m.published.is_none() {
            let known = self.known.get(&version_key(m.kind, &m.id, &m.version));
            f.published = known.filter(|k| k.hash.as_deref() == Some(to.hash.as_str())).and_then(|k| k.published);
        }
        f.from_nexus |= came_from(self.dirs, &self.receipts, to).is_some_and(|s| s.provider == Provider::Nexus);
        f.shared_with_server |= shared_with_server(self.dirs, to);
        f.download = Some(Download { brings_another, author: same(authors(self.dirs, &m.from), authors(self.dirs, to)) });
        f
    }

    fn judge<'p>(&self, plan: &'p Plan, ready: &Ready) -> Vec<(&'p PlanMod, Vec<Rule>)> {
        let planned: Vec<_> = ready.mods.iter()
            .filter_map(|r| plan.groups.iter().flat_map(|g| &g.mods).find(|m| m.kind == r.kind && m.id == r.id).map(|m| (m, r))).collect();
        let brings_another = planned.len() < ready.mods.len() || planned.iter().any(|(_, r)| r.switch_on);
        planned.into_iter().map(|(m, r)| (m, waits_for(&self.downloaded(m, &r.to, brings_another)))).collect()
    }

    fn wait(&self, m: &PlanMod, rules: Vec<Rule>, blocked: Option<Why>, with: Option<String>) -> Waiting {
        Waiting { profile: super::profile_id(self.server), kind: m.kind, id: m.id.clone(), name: m.name.clone(), version: Some(m.version.clone()),
            rules, blocked, with }
    }

    /// The group's mods the player set to Automatic wait, when any mod of it has a rule against it. -> whether.
    fn hold(&self, judged: &[(&PlanMod, Vec<Rule>)], report: &mut Report) -> bool {
        let Some(blocker) = judged.iter().find(|(_, rules)| !rules.is_empty()).map(|(m, _)| m.name.clone()) else { return false };
        for (m, rules) in judged.iter().filter(|(m, _)| self.chosen(m.kind, &m.id)) {
            report.waiting.push(if rules.is_empty() {
                self.wait(m, vec![Rule::GroupWaits], None, Some(blocker.clone()))
            } else {
                self.wait(m, rules.clone(), None, None)
            });
        }
        true
    }
}

fn keep_waiting(dirs: &DataDirs, instance: &ServerInstance, waiting: &[Waiting]) -> Result<()> {
    if record::load(dirs, instance)?.waiting == waiting {
        return Ok(());
    }
    record::change(dirs, instance, |f| f.waiting = waiting.to_vec())
}

fn one_pass(ctx: &Ctx, host: &dyn Host, statuses: &[ModUpdateStatus], pass: &Pass, progress: &mut dyn Progress, report: &mut Report) -> Result<()> {
    let instance = host.instance();
    let dirs = ctx.dirs;
    let choices = choice::load(dirs).choices;
    if !on_this_pc(instance) || !choices.server_on(&instance.id) {
        return keep_waiting(dirs, instance, &[]);
    }
    // never while an update of this server is going on
    if (pass.busy)() || record::hold(dirs, instance).is_err() {
        return Ok(());
    }
    let chosen = |s: &ModUpdateStatus| choices.of(s.library_ref.kind, &s.library_ref.id) == Choice::Automatic;
    let wanted: Vec<Wanted> = statuses.iter()
        .filter(|s| matches!(s.state, UpdateState::Available | UpdateState::NewUpload) || (s.state == UpdateState::Current && chosen(s)))
        .map(|s| Wanted { status: s.clone(), confirmed: false })
        .collect();
    if !wanted.iter().any(|w| chosen(&w.status)) {
        return keep_waiting(dirs, instance, &[]);
    }
    let clock = ServerClock { inner: ctx.github, seen: Mutex::new(None) };
    let ctx = Ctx { github: &clock, ..*ctx };
    let ctx = &ctx;
    let planned = match plan(ctx, host, &wanted, progress) {
        Ok(plan) => plan,
        // it runs and can't take an update like this: everything chosen waits for a stop
        Err(e) if e.detail.as_ref().is_some_and(|d| d["server"] == trouble::TOO_OLD || d["server"] == trouble::SILENT) => {
            let here = installed::read(dirs, host)?;
            report.waiting = wanted.iter().filter(|w| chosen(&w.status) && w.status.state != UpdateState::Current).filter_map(|w| {
                let r = &w.status.library_ref;
                here.find(r.kind, &r.id).map(|_| Waiting { profile: super::profile_id(&instance.id), kind: r.kind, id: r.id.clone(),
                    name: w.status.name.clone(), version: w.status.candidate_version.clone(), rules: Vec::new(), blocked: Some(Why::NeedsStop), with: None })
            }).collect();
            return keep_waiting(dirs, instance, &report.waiting);
        }
        Err(e) => return Err(e),
    };
    let mut judge = Judge {
        dirs,
        server: &instance.id,
        statuses,
        pass,
        receipts: receipt::load(dirs)?,
        known: remember(dirs, &planned, pass.now)?,
        server_time: clock.time(),
        choices: choices.clone(),
    };
    for b in planned.blocked.iter().filter(|b| b.why != Why::NotNewer && judge.chosen(b.kind, &b.id)) {
        report.waiting.push(Waiting { profile: super::profile_id(&instance.id), kind: b.kind, id: b.id.clone(), name: b.name.clone(),
            version: b.version.clone(), rules: Vec::new(), blocked: Some(b.why), with: None });
    }
    // what was taken back before it started is not put in again by itself
    let taken = record::taken_back(dirs, instance)?;
    let mut eligible = Vec::new();
    for g in &planned.groups {
        if g.mods.iter().any(|m| taken.iter().any(|t| t.kind == m.kind && t.id == m.id && t.version == m.version)) {
            report.waiting.extend(g.mods.iter().filter(|m| judge.chosen(m.kind, &m.id)).map(|m| judge.wait(m, Vec::new(), Some(Why::Undone), None)));
            continue;
        }
        let judged: Vec<_> = g.mods.iter().map(|m| (m, waits_for(&judge.facts(m)))).collect();
        if !judge.hold(&judged, report) {
            eligible.push(g.id.clone());
        }
    }
    if eligible.is_empty() || progress.canceled() {
        return keep_waiting(dirs, instance, &report.waiting);
    }

    let fetched = fetch(ctx, host, &planned, Some(&eligible), progress)?;
    for failed in &fetched.failed {
        let other_authors = failed.error.detail.as_ref().is_some_and(|d| d["reason"] == "authors");
        if let Some(g) = planned.groups.iter().find(|g| g.id == failed.group).filter(|_| other_authors) {
            report.waiting.extend(g.mods.iter().filter(|m| judge.chosen(m.kind, &m.id)).map(|m| judge.wait(m, vec![Rule::OtherAuthor], None, None)));
        } else {
            crate::logs::launcher_note("updates", &format!("automatic update of {}: {}", failed.names.join(", "), failed.error.message));
        }
    }
    judge.known = keep_downloads(dirs, &planned, &fetched)?;
    judge.receipts = receipt::load(dirs)?;
    for ready in &fetched.ready {
        // what the player chose, as it is now: a download takes a while
        judge.choices = choice::load(dirs).choices;
        let judged = judge.judge(&planned, ready);
        if judged.is_empty() || judge.hold(&judged, report) {
            continue;
        }
        let mine = |why| judged.iter().filter(|(m, _)| judge.chosen(m.kind, &m.id)).map(move |(m, _)| (*m, why));
        if !put::joins(dirs, &installed::read(dirs, host)?, &ready.mods).is_empty() {
            report.waiting.extend(mine(Why::AsksFirst).map(|(m, why)| judge.wait(m, Vec::new(), Some(why), None)));
            continue;
        }
        if progress.canceled() || (pass.busy)() {
            break;
        }
        match put::put(ctx, host, ready, true, false, progress)? {
            Outcome::Updated(s) => report.updated.push(s),
            Outcome::Waiting(_) => {}
            Outcome::Failed(f) => {
                if f.error.detail.as_ref().is_some_and(|d| d["server"] == trouble::NEEDS_STOP) {
                    report.waiting.extend(mine(Why::NeedsStop).map(|(m, why)| judge.wait(m, Vec::new(), Some(why), None)));
                }
                crate::logs::launcher_note("updates", &format!("automatic update of {}: {}", f.names.join(", "), f.error.message));
            }
        }
    }
    keep_waiting(dirs, instance, &report.waiting)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::updates::status::{Compatibility, SourceInfo, SourceOrigin};

    fn lamp() -> LibraryRef {
        LibraryRef { kind: ModKind::Kiln, id: "lamp".into(), version: "1.0.0".into(), hash: String::new() }
    }

    /// What keeps Lamp 1.1.0 from `source` waiting, in the plan and once it is in the Library, when `checked` is what
    /// the check found at `at` and it is `now`.
    fn rules(source: Source, checked: Provider, at: Option<i64>, now: i64) -> [Vec<Rule>; 2] {
        let dirs = DataDirs::at(std::env::temp_dir().join("kiln-no-such-folder"));
        let mut status = ModUpdateStatus::new(lamp(), "Lamp", Some(SourceInfo { provider: checked, destination: "example/lamp".into(),
            origin: SourceOrigin::Manifest, authenticated: false, spec: None, crucible: None }));
        status.checked_at = at.map(crate::util::rfc3339);
        let judge = Judge { dirs: &dirs, server: "t", statuses: &[status], pass: &Pass { profile: "@server.t", busy: &|| false, now },
            choices: Choices::default(), receipts: ReceiptFile::default(), known: BTreeMap::new(), server_time: None };
        let new = PlanMod { kind: ModKind::Kiln, id: "lamp".into(), name: "Lamp".into(), from: lamp(), version: "1.1.0".into(),
            source, fit: Compatibility::Compatible, side: None, shared_with_server: false, published: None, notes: None, size: None,
            data_too_big: false, confirmed: false, page_url: None };
        [waits_for(&judge.facts(&new)), waits_for(&judge.downloaded(&new, &LibraryRef { version: "1.1.0".into(), ..lamp() }, false))]
    }

    fn library() -> Source {
        Source::Library { hash: String::new() }
    }

    /// A download through a player's account at Nexus Mods and a pack's copy never go in by themselves, whichever says
    /// so: the plan or the check.
    #[test]
    fn a_download_from_nexus_mods_or_a_pack_waits_for_a_click() {
        let nexus = Source::Nexus { mod_id: "1".into(), file_id: "2".into(), chain_id: "3".into() };
        let pack = Source::Crucible { pack_id: "p".into(), pack_name: "P".into(), version_id: "v".into(), sha256: String::new(), size: 0 };
        for (source, checked, rule) in [(nexus, Provider::Github, Rule::FromNexus), (library(), Provider::Nexus, Rule::FromNexus),
            (pack, Provider::Github, Rule::PackCopy), (library(), Provider::Crucible, Rule::PackCopy)]
        {
            assert!(rules(source, checked, None, 0)[0].contains(&rule), "{rule:?}");
        }
        let plain = &rules(library(), Provider::Github, None, 0)[0];
        assert!(!plain.contains(&Rule::FromNexus) && !plain.contains(&Rule::PackCopy), "{plain:?}");
        // (nothing says where the copy that is there came from)
        assert!(plain.contains(&Rule::OtherSource) && plain.contains(&Rule::OtherOwner), "{plain:?}");
    }

    /// The plan refuses an old check and the download another author's version before these are asked: they hold alone.
    #[test]
    fn an_old_check_and_an_author_nobody_knows_wait() {
        let (now, hour) = (1_800_000_000, 3600);
        for (at, waits) in [(None, true), (Some(now - 25 * hour), true), (Some(now - hour), false)] {
            assert_eq!(rules(library(), Provider::Github, at, now)[0].contains(&Rule::NotChecked), waits, "{at:?}");
        }
        let [planned, downloaded] = rules(library(), Provider::Github, Some(now), now);
        assert!(!planned.contains(&Rule::OtherAuthor) && downloaded.contains(&Rule::OtherAuthor), "{planned:?} {downloaded:?}");
    }
}
