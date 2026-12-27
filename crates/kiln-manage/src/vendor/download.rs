//! Downloading a component into its version folder, checked file by file.
//!
//! - Only the manifest's URLs are fetched, through [`crate::net::Client`] with [`policy`]: https on port 443, public
//!   addresses only, no proxy, no cookie, no credential, a User-Agent naming Kiln and its version, `Accept-Encoding:
//!   identity` (the file's own bytes, never a compressed answer), `Range` when it goes on, and nothing else of Kiln's
//!   (the transport adds `Accept: */*`).
//!   A redirect is followed once, only where [`super::manifest::redirect_hosts`] allows it (a release asset to GitHub's
//!   asset storage); a raw file is never redirected.
//! - Each file goes to `<name>.part` in the version folder, never more than the manifest's size (a longer answer
//!   stops the download), and is hashed as it arrives. It becomes `<name>` only when its size and SHA-256 are the
//!   manifest's; a file that differs is deleted and the download fails, saying so.
//! - Cancel (the task's) stops between two writes and keeps the `.part` file; the next download goes on from it with
//!   a range request. When the answer to that is not the rest of the same file (a 200, a 416, another range, a body
//!   that does not verify), the part is deleted and the file is fetched again from its start, once.
//! - A file already in the folder with the manifest's size and SHA-256 is kept (an interrupted component goes on
//!   with the next file).
//! - Last, the receipt (atomically). Then, for an update, the earlier versions of the component go: only after the
//!   new one verified, so a failed update keeps the old one.
//!
//! Time bounds are the transport's: the launcher's real transport ([`crate::net::UreqTransport::new`]) gives up after
//! 10 s without a connection and 60 s without a byte.

use super::manifest::{redirect_hosts, Component, VendorFile, HOSTS};
use super::store::{Receipt, ReceiptFile, ReceiptLicense, Store, PART_SUFFIX, RECEIPT, RECEIPT_FORMAT};
use crate::fetch::{self, remove_plain, Meter, PinnedFile, Stop};
use crate::net::{Client, Policy};
use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::Path;

/// Every host a vendor download may reach (the manifest's hosts and the redirect targets), none with a credential.
pub fn policy() -> Policy {
    let mut p = Policy::new("vendor downloads");
    for (host, redirects) in HOSTS {
        p = p.plain_host(host);
        for r in redirects {
            if p.rule(r).is_none() {
                p = p.plain_host(r);
            }
        }
    }
    p
}

/// `kiln/<version>`: the tool and its version, nothing about the player or the PC (the same as the update check's).
pub fn user_agent() -> String {
    format!("kiln/{}", crate::version())
}

/// What [`download`] did.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DownloadReport {
    pub receipt: Receipt,
    /// The folder, relative to the game folder.
    pub folder: String,
    /// Bytes fetched in this run (0 when every file was there already).
    pub fetched: u64,
    /// Files kept because they were there already, verified.
    pub kept: Vec<String>,
    /// Earlier versions removed after this one verified.
    pub replaced: Vec<String>,
    /// What could not be cleaned up (an earlier version's folder that stays), one sentence each.
    pub warnings: Vec<String>,
}

/// The vendor's name for messages ("AMD's server"): the component's vendorName.
fn from(c: &Component, host: &str) -> String {
    format!("{} ({host})", c.vendor_name)
}

/// Downloads every file of `c` into its version folder (see the module), writes the receipt, and removes earlier
/// versions of `c`. `installer` goes into the receipt (`kiln-launcher <version>`). The caller checked that the game
/// does not run and that the player agreed to the licence.
pub fn download(store: &Store, c: &Component, client: &Client, installer: &str, progress: &mut dyn Progress) -> Result<DownloadReport> {
    if !c.pinned() {
        return Err(Error::new(ErrorCode::Refused, format!("{} is not available in this build of Kiln: its files' checksums are not pinned yet. Nothing was downloaded.", c.name)));
    }
    let _lock = store.lock()?;
    let folder = store.folder(&c.vendor, &c.version);
    store.guard(&folder)?;
    check_space(&folder, c)?;
    std::fs::create_dir_all(&folder).map_err(crate::util::io_at(&folder, "creating"))?;
    store.guard(&folder)?;
    // a receipt goes first: the folder is not complete while its files change
    let receipt_path = folder.join(RECEIPT);
    if std::fs::symlink_metadata(&receipt_path).is_ok() {
        std::fs::remove_file(&receipt_path).map_err(crate::util::io_at(&receipt_path, "removing"))?;
    }
    // what is there already and right stays; anything else under a file's name goes
    let mut kept = Vec::new();
    let mut todo: Vec<&VendorFile> = Vec::new();
    for f in &c.files {
        let p = folder.join(&f.name);
        match std::fs::symlink_metadata(&p) {
            Ok(m) if m.is_file() && m.len() == f.size => {
                let (sha, _) = crate::hash::sha256_file(&p).map_err(|e| Error::new(e.code, format!("checking {}: {}", p.display(), e.message)))?;
                if sha == f.sha256 {
                    kept.push(f.name.clone());
                    continue;
                }
                remove_plain(&p)?;
            }
            Ok(m) if m.is_file() => remove_plain(&p)?,
            Ok(_) => return Err(Error::new(ErrorCode::Refused, format!("{} is not a plain file. Remove it, then try again.", p.display()))),
            Err(_) => {}
        }
        todo.push(f);
    }
    let total: u64 = todo.iter().map(|f| f.size).sum();
    let mut done = 0u64;
    let mut fetched = 0u64;
    for f in &todo {
        if progress.canceled() {
            return Err(canceled());
        }
        fetched += fetch_file(&folder, c, f, client, Meter { done, total }, progress)?;
        done += f.size;
    }
    progress.report(Some(1.0), &format!("{} is checked", c.name));
    let receipt = Receipt {
        format: RECEIPT_FORMAT,
        component: c.id.clone(),
        vendor: c.vendor.clone(),
        version: c.version.clone(),
        installed: crate::util::now_rfc3339(),
        installer: Some(installer.to_string()),
        license: ReceiptLicense { name: c.license.name.clone(), sha256: c.license.sha256.clone() },
        files: c.files.iter().map(|f| ReceiptFile { name: f.name.clone(), size: f.size, sha256: f.sha256.clone(), url: f.url.clone() }).collect(),
    };
    crate::util::write_json_atomic(&receipt_path, &receipt)?;
    // the earlier versions go only now that this one is complete
    let (replaced, warnings) = match store.remove_locked(c, Some(&c.version)) {
        Ok(r) => (r.removed, r.kept),
        Err(e) => (Vec::new(), vec![format!("The earlier version of {} stays in the game folder: {}", c.name, e.message)]),
    };
    Ok(DownloadReport { receipt, folder: Store::rel(&c.vendor, &c.version), fetched, kept, replaced, warnings })
}

/// Runs `f` with the game disk's free space answered as `free` (None: not known), for tests of the disk check.
#[doc(hidden)]
pub fn with_free_space_for_tests<R>(free: Option<u64>, f: impl FnOnce() -> R) -> R {
    crate::fetch::with_free_space_for_tests(free, f)
}

/// Refuses a download the game's disk has no room for, before anything is written or fetched: the bytes still to
/// come (a file there with the manifest's size counts as there, a part file as arrived) need a margin on top
/// ([`crate::fetch::room`]), so a download never fills the disk the game saves to. A disk whose free space is not known
/// is not refused.
fn check_space(folder: &Path, c: &Component) -> Result<()> {
    let len = |p: &Path| std::fs::symlink_metadata(p).ok().filter(|m| m.is_file()).map(|m| m.len());
    let (mut bytes, mut files) = (0u64, 0u64);
    for f in &c.files {
        if len(&folder.join(&f.name)) == Some(f.size) {
            continue;
        }
        let part = len(&folder.join(format!("{}{PART_SUFFIX}", f.name))).filter(|n| *n < f.size).unwrap_or(0);
        bytes += f.size - part;
        files += 1;
    }
    crate::fetch::room(folder, bytes, files).map_err(|(free, need)| {
        Error::new(ErrorCode::Refused, format!(
            "The game's disk has {} free. {} needs {} there, with room to spare so the disk does not fill up. Free some space, then try again. Nothing was downloaded.",
            crate::util::human_size(free), c.name, crate::util::human_size(need)))
    })
}

fn canceled() -> Error {
    Error::new(ErrorCode::Canceled, "The download was canceled. What arrived is kept, so the next download goes on from there.")
}

/// Fetches one file into `<folder>/<name>.part`, verifies it and renames it ([`crate::fetch::fetch`]). Returns the bytes
/// fetched; a failure is worded for the player here.
fn fetch_file(folder: &Path, c: &Component, f: &VendorFile, client: &Client, meter: Meter, progress: &mut dyn Progress) -> Result<u64> {
    let host = crate::net::policy::parse_url(&f.url)?.host;
    let pinned = PinnedFile { name: &f.name, label: &f.name, url: &f.url, size: f.size, sha256: &f.sha256, redirects: redirect_hosts(&host) };
    let size = crate::util::human_size;
    fetch::fetch(folder, &pinned, client, meter, progress).map_err(|stop| match stop {
        Stop::Canceled => canceled(),
        Stop::NotPlain(p) => Error::new(ErrorCode::Refused, format!("{} is not a plain file. Remove it, then try again.", p.display())),
        Stop::Refused(e) => Error::new(ErrorCode::Refused, format!("{} Nothing more was downloaded.", e.message)),
        Stop::Disk(_) => Error::new(ErrorCode::Io, format!(
            "Kiln could not write {} into {}. Check the game's disk has room and can be written to, then try again. What arrived is kept.",
            f.name, folder.display())),
        Stop::Lost(e) => Error::new(ErrorCode::Network, format!(
            "The download of {} from {} stopped ({}). What arrived is kept: Try again goes on from there.", f.name, from(c, &host), e.message.trim_end_matches('.'))),
        Stop::Status(s) => Error::new(ErrorCode::Network, format!(
            "{} answered {s} for {}: {}. Nothing was kept from this answer.", from(c, &host), f.name, fetch::status_means(s))),
        Stop::TooLong => Error::new(ErrorCode::HashMismatch, format!(
            "{} from {} is larger than the {} this build of Kiln expects. Kiln deleted what arrived.", f.name, from(c, &host), size(f.size))),
        Stop::Short(have) => Error::new(ErrorCode::Network, format!(
            "The download of {} from {} ended early ({} of {}). Kiln deleted what arrived. Try again.", f.name, from(c, &host), size(have), size(f.size))),
        Stop::Mismatch => Error::new(ErrorCode::HashMismatch, format!(
            "{} from {} is not the file Kiln expects: its size or SHA-256 differs from the one this build of Kiln pinned. Kiln deleted it. \
             Try again later; if it happens again, the file changed at {} and Kiln needs an update.", f.name, from(c, &host), c.vendor_name))
            .with_detail(serde_json::json!({ "file": f.name, "url": f.url, "size": f.size, "sha256": f.sha256 })),
        Stop::Other(e) => e,
    })
}
