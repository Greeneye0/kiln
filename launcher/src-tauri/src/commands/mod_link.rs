//! Tauri commands: "Install with Kiln" links for one .kiln mod (kiln_manage::install_link;
//! docs/kiln/launcher/install-links.md). A `kiln://mod?url=...` link arrives as Crucible's do (commands/crucible.rs:
//! `link_entry`, the inbox, `to_window`), waits here, and `kiln://mod-link` says how many wait. The window's
//! ModLinkHost (shell/ModLinkHost.tsx) shows the address first and downloads only on the player's click
//! (`mod_link_fetch`, a task), then shows what the package is and where it came from, and installs it with the
//! ordinary add (shell/drop.tsx `useAddMods` -> `library_add`) once `mod_link_ready` found the reviewed bytes unchanged.

use super::TaskId;
use super::app::{launcher_log, spawn_task, to_value};
use crate::state::{blocking, dirs};
use kiln_manage::Error;
use kiln_manage::install_link::{self, ModLink, SiteMode, Sites};
use serde::Serialize;
use std::sync::{Mutex, Once};
use tauri::{AppHandle, Emitter};

/// `{count}` mod links wait (`mod_links`).
pub const EVENT: &str = "kiln://mod-link";

static LINKS: Mutex<Vec<String>> = Mutex::new(Vec::new());

/// Keeps the newest 20 links for the window and says so.
pub(super) fn hold(app: &AppHandle, links: Vec<String>) {
    let count = {
        let mut pending = LINKS.lock().unwrap();
        pending.extend(links);
        let excess = pending.len().saturating_sub(20);
        pending.drain(..excess);
        pending.len()
    };
    let _ = app.emit(EVENT, serde_json::json!({ "count": count }));
}

static CLEARED: Once = Once::new();

/// Once per run, before the first link is shown or downloaded: removes every download a launcher left in
/// `<data>/state/mod-links/` (closed or ended with a review open). No review is open yet, and a download started at the
/// same time waits for this (`Once`), so nothing a review holds goes.
fn clear_once() {
    CLEARED.call_once(|| {
        if let Err(e) = dirs().and_then(|d| install_link::clear_staging(&d)) {
            launcher_log("links", &format!("could not remove earlier mod link downloads: {}", e.message));
        }
    });
}

fn take_links() -> Vec<String> {
    std::mem::take(&mut *LINKS.lock().unwrap())
}

/// Mod links that arrived since the last call (drained). The window's first call also clears earlier downloads
/// ([`clear_once`]).
#[tauri::command]
pub async fn mod_links() -> Result<Vec<String>, Error> {
    blocking(|| {
        clear_once();
        Ok(take_links())
    }).await
}

/// What the first look shows, before anything is downloaded.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ModLinkInfo {
    /// The link, canonical.
    pub link: String,
    /// The address without its query.
    pub address: String,
    pub host: String,
    pub site_known: bool,
    /// The SHA-256 the link pins, if it does.
    pub sha256: Option<String>,
    /// `<data>/mod-links.json`: "any" or "listed".
    pub sites: SiteMode,
    /// The site rules let this link download (false: `listed` and the host is not on the list).
    pub allowed: bool,
}

fn info(link: &ModLink, sites: &Sites) -> ModLinkInfo {
    ModLinkInfo {
        link: link.to_link(),
        address: link.url.redacted(),
        host: link.host().to_string(),
        site_known: install_link::site_known(link.host(), &[]),
        sha256: link.sha256.clone(),
        sites: sites.hosts,
        allowed: sites.allows(link.host(), &[]),
    }
}

/// Reads a link and the site rules; nothing is sent anywhere.
#[tauri::command]
pub async fn mod_link_info(link: String) -> Result<ModLinkInfo, Error> {
    blocking(move || {
        let l = install_link::parse(&link)?;
        Ok(info(&l, &Sites::read(&dirs()?)?))
    }).await
}

/// The player's "Download and check": a task whose result is `kiln_manage::install_link::Fetched`.
#[tauri::command]
pub async fn mod_link_fetch(app: AppHandle, link: String) -> Result<TaskId, Error> {
    let l = blocking(move || install_link::parse(&link)).await?;
    let title = format!("Downloading a mod from {}", l.host());
    let agent = format!("kiln-launcher/{}", super::crucible::launcher_version());
    Ok(spawn_task(&app, "mod_link_fetch", title, move |p| {
        clear_once();
        let d = dirs()?;
        let sites = Sites::read(&d)?;
        let transport = kiln_manage::net::UreqTransport::new();
        let f = install_link::fetch(&d, &l, &sites, &transport, &agent, p)?;
        launcher_log("links", &format!("downloaded a linked mod for review: {} {} from {} ({} bytes)", f.package.id, f.package.version, f.file_host, f.size));
        to_value(f)
    }))
}

/// The reviewed download's path for `library_add`, once it still has the SHA-256 the review showed.
#[tauri::command]
pub async fn mod_link_ready(id: String, sha256: String) -> Result<String, Error> {
    blocking(move || Ok(install_link::ready(&dirs()?, &id, &sha256)?.display().to_string())).await
}

/// Removes a download (installed, or the player said no).
#[tauri::command]
pub async fn mod_link_discard(id: String) -> Result<(), Error> {
    blocking(move || install_link::discard(&dirs()?, &id)).await
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_first_look_names_the_site_and_hides_the_query() {
        let l = install_link::parse("kiln://mod?url=https%3A%2F%2Ffiles.example.org%2Fm.kiln%3Ftoken%3DSECRET").unwrap();
        let any = info(&l, &Sites::default());
        assert_eq!((any.host.as_str(), any.address.as_str()), ("files.example.org", "https://files.example.org/m.kiln"));
        assert!(any.allowed && !any.site_known && any.sha256.is_none());
        let v = serde_json::to_value(&any).unwrap();
        assert!(!v["address"].as_str().unwrap().contains("SECRET") && !v["host"].as_str().unwrap().contains("SECRET"), "the shown address has no query");
        assert_eq!(v["sites"], "any");
        let listed = info(&l, &Sites { hosts: SiteMode::Listed, allow: vec![] });
        assert!(!listed.allowed);
        let gh = install_link::parse("kiln://mod?url=https%3A%2F%2Fgithub.com%2Fa%2Fb%2Freleases%2Flatest%2Fdownload%2Fm.kiln").unwrap();
        let known = info(&gh, &Sites { hosts: SiteMode::Listed, allow: vec![] });
        assert!(known.allowed && known.site_known);
    }

    #[test]
    fn mod_links_wait_for_the_window_once() {
        LINKS.lock().unwrap().extend(["kiln://mod?url=https%3A%2F%2Fgithub.com%2Fa.kiln".to_string()]);
        assert_eq!(take_links().len(), 1);
        assert!(take_links().is_empty());
    }
}
