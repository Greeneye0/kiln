//! Updating the mods of a server: the same check, sources, fit and questions as a profile's, put in the way the
//! server takes them.
//!
//! | the server | how ([`Reach`]) | back again |
//! |---|---|---|
//! | on this PC or over SSH, running, its Kiln.Admin takes staged updates | `update_stage`: live at the next start | cancel before the start, else the version Kiln kept |
//! | on this PC, stopped | the Mods page's own add, with its backup: loads at the start | that backup, else the Library's earlier version |
//! | rented (file access only) | downloaded here, then written through the rented page's own plan | that plan's backup |
//!
//! Kiln never starts, stops or restarts a server for an update. Native and engine mods, and a mod that has to be
//! switched on for another, wait until the server is stopped. Kiln.Admin and Kiln's own files are updated with Kiln,
//! never here. A mod's settings are copied before its version changes, and put back only while the server is stopped;
//! worlds and saves are never read or written.
//!
//! Nothing is said that the server did not say: a group is on its way only once Kiln.Admin has taken all of it (an
//! answer that never came is asked for again, then taken back, else the entry says that only a part may be there), and
//! a mod has loaded only when the server names it as loaded.
//!
//! A server stands in the plans as the profile [`profile_id`]: what [`super::Plan`] and [`super::Ready`] say of a
//! profile they say of the server's mods, so one window and one set of words serve both.

mod auto;
mod back;
mod host;
mod installed;
mod put;
mod record;
mod settings;

pub use auto::{auto, waiting_automatic};
pub use back::{check, go_back, preview, take_back, went_back_written, Preview, SettingsBack, SettingsChoice};
pub use host::{Admin, Host, Live};
pub use put::{consent, fetch, put, record_written};
pub use record::{entries, told, Entry, Moved, Problem, State};

use super::{Blocked, Ctx, Offers, Plan, Wanted, Why};
use crate::server::instance::ServerRunner;
use crate::task::Progress;
use crate::updates::status::ModUpdateStatus;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};

/// What [`profile_id`] starts with: no profile's id can (they are `a-z`, `0-9` and `-`).
pub const PREFIX: &str = "@server.";

/// The name a server goes by where a plan says a profile.
pub fn profile_id(server: &str) -> String {
    format!("{PREFIX}{server}")
}

/// The server a plan or an update is about; None: it is a profile's.
pub fn server_of(profile: &str) -> Option<&str> {
    profile.strip_prefix(PREFIX)
}

/// How an update gets to a server now.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum Reach {
    /// It runs and its Kiln.Admin takes the update: live at the next start.
    Staged,
    /// It is stopped: written into its folder now.
    Direct,
    /// Rented: written to the host over its file access.
    Rented,
}

/// Why a server cannot take an update now: in the error's `detail.server`, for the interface's own sentence.
pub mod trouble {
    /// It cannot be reached, or its Kiln.Admin does not answer.
    pub const SILENT: &str = "silent";
    /// Its Kiln.Admin has no staged updates.
    pub const TOO_OLD: &str = "tooOld";
    /// It refused, saying why in the message.
    pub const REFUSED: &str = "refused";
    /// It has no room for the copy.
    pub const DISK_FULL: &str = "diskFull";
    /// It may not write its own folder.
    pub const RIGHTS: &str = "rights";
    /// What was asked can only be done while it is stopped.
    pub const NEEDS_STOP: &str = "needsStop";
    /// Another update of it is going on.
    pub const BUSY: &str = "busy";
    /// The connection broke off in the middle: a part of the change may wait on the server.
    pub const PART: &str = "part";
}

pub(crate) fn fail(code: ErrorCode, kind: &str, message: impl Into<String>) -> Error {
    Error::new(code, message).with_detail(serde_json::json!({ "server": kind }))
}

/// How an update would get to the server as it is now. An `Err` says why none can ([`trouble`]).
pub fn reach(host: &dyn Host) -> Result<Reach> {
    match host.instance().runner {
        ServerRunner::Rented => return Ok(Reach::Rented),
        ServerRunner::Control => {
            return Err(Error::new(ErrorCode::Unsupported, "Change this server's mods on its own page."));
        }
        _ => {}
    }
    if !host.running() {
        return Ok(Reach::Direct);
    }
    let admin = host.admin()?;
    if !admin.has("update_stage") || !admin.has("update_list") {
        return Err(fail(ErrorCode::Unsupported, trouble::TOO_OLD,
            "This server's Kiln is too old to take an update while it runs. Stop the server, then update."));
    }
    Ok(Reach::Staged)
}

/// What the server's mod rows may offer, from the check's statuses alone: no source is asked.
pub fn offers(ctx: &Ctx, host: &dyn Host, statuses: &[ModUpdateStatus]) -> Result<Offers> {
    let here = installed::read(ctx.dirs, host)?;
    let games = here.runtime(ctx.dirs, host);
    let mut out = super::planning::offers_of(ctx, &here.profile, &games, statuses)?;
    let left = record::left_behind(ctx.dirs, host.instance())?;
    for offer in std::mem::take(&mut out.offered) {
        let why = if left.iter().any(|l| l.kind == offer.kind && l.id == offer.id && l.version == offer.version) {
            Some((Why::Undone, went_back(&offer.name, &offer.version)))
        } else {
            here.find(offer.kind, &offer.id).filter(|m| m.by_hand).map(|_| (Why::ByHand, by_hand(&offer.name)))
        };
        match why {
            None => out.offered.push(offer),
            Some((why, message)) => out.blocked.push(Blocked {
                kind: offer.kind,
                id: offer.id,
                name: offer.name,
                version: Some(offer.version),
                why,
                message,
                api: None,
                needs_kiln: None,
                page_url: offer.page_url,
            }),
        }
    }
    Ok(out)
}

fn went_back(name: &str, version: &str) -> String {
    format!("You went back from {name} {version} on this server, so it isn't offered again. You can still pick it in the mod's menu.")
}

fn by_hand(name: &str) -> String {
    format!("{name} was put on this server by hand. Update it from the list below, which asks first.")
}

/// [`super::plan`] for a server: its mods, the fit against the Kiln it has, and what can only go in while it is
/// stopped. Nothing is written.
pub fn plan(ctx: &Ctx, host: &dyn Host, wanted: &[Wanted], progress: &mut dyn Progress) -> Result<Plan> {
    let how = reach(host)?;
    let here = installed::read(ctx.dirs, host)?;
    let games = here.runtime(ctx.dirs, host);
    let left = record::left_behind(ctx.dirs, host.instance())?;
    let mut blocked = Vec::new();
    let wanted: Vec<Wanted> = wanted.iter().filter(|w| {
        let r = &w.status.library_ref;
        let Some(m) = here.find(r.kind, &r.id) else { return false };
        let version = w.status.candidate_version.as_deref().unwrap_or(&r.version).to_string();
        let why = if left.iter().any(|l| l.kind == r.kind && l.id == r.id && l.version == version) {
            Some((Why::Undone, went_back(&w.status.name, &version)))
        } else {
            m.by_hand.then(|| (Why::ByHand, by_hand(&w.status.name)))
        };
        // (a mod with nothing newer says nothing either way)
        let newer = !matches!(w.status.state, crate::updates::UpdateState::Current) || super::env::newer(&r.version, &m.version);
        match why.filter(|_| newer) {
            None => true,
            Some((why, message)) => {
                blocked.push(Blocked { kind: r.kind, id: r.id.clone(), name: w.status.name.clone(), version: Some(version), why, message,
                    api: None, needs_kiln: None, page_url: w.status.page_url.clone() });
                false
            }
        }
    }).cloned().collect();
    let mut plan = super::planning::plan_of(ctx, &here.profile, &games, &wanted, progress)?;
    blocked.append(&mut plan.blocked);
    plan.blocked = blocked;
    // (a server keeps what a change replaced whatever Settings says of the Library's earlier versions, and the mods'
    // own data is left where it is)
    (plan.keeps_none, plan.server_bound, plan.running) = (false, false, None);
    for m in plan.groups.iter_mut().flat_map(|g| &mut g.mods) {
        m.data_too_big = false;
        // (what is on the server may be another mod than the Library's of that name)
        m.shared_with_server |= here.find(m.kind, &m.id).is_some_and(|now| now.players);
    }
    if how == Reach::Staged {
        for group in std::mem::take(&mut plan.groups) {
            let stays = group.mods.iter().any(|m| m.kind != crate::manifest::ModKind::Kiln);
            if !stays {
                plan.groups.push(group);
                continue;
            }
            plan.blocked.extend(group.mods.into_iter().map(|m| Blocked {
                message: format!("{} can only change while the server is stopped. Stop it, then update.", m.name),
                kind: m.kind, id: m.id, name: m.name, version: Some(m.version), why: Why::NeedsStop, api: None, needs_kiln: None,
                page_url: m.page_url,
            }));
        }
        plan.download_bytes = plan.groups.iter().flat_map(|g| &g.mods).filter_map(|m| m.size).sum();
    }
    Ok(plan)
}
