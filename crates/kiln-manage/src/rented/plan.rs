//! What a change does to a rented server, before anything is written there: the mirror as the host has it (`base`)
//! against the mirror after the Mods page's logic ran on it (`work`), in whole units (a mod folder, or a single file
//! such as the launcher's receipt). The player sees this list; [`super::push`] writes exactly it.

use super::mirror::{self, TREES};
use super::path::RPath;
use super::transport::may_write;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;

/// Folders whose entries are units, with how deep their units sit: `kiln/mods/<x>`, `kiln/disabled/<kind>/<x>`,
/// `kiln/config/emf/<id>.ini`, `emf/mods/<x>`.
pub const CONTAINERS: [(&str, usize); 8] = [
    ("kiln/mods", 3),
    ("kiln/native", 3),
    ("kiln/eml/mods", 4),
    ("kiln/disabled", 4),
    ("kiln/kept-mod-files", 4),
    ("kiln/config/emf", 4),
    ("emf/mods", 3),
    ("mods", 2),
];
/// Single files the mod logic writes: the launcher's receipt of synced engine mods.
pub const FILE_UNITS: [&str; 1] = ["kiln/state/server-library.json"];
/// What the mod logic leaves on this PC only (its lock).
const LOCAL_ONLY: [&str; 1] = ["kiln/state/server-library.lock"];

/// The unit a path of the mirror belongs to; None outside the tracked places.
pub fn unit_of(rel: &str) -> Option<String> {
    if let Some(name) = rel.strip_prefix("kiln/config/emf/") && !name.is_empty() && !super::transport::emf_ini(name) {
        return None;
    }
    let rel = rel.trim_end_matches('/');
    if FILE_UNITS.contains(&rel) {
        return Some(rel.to_string());
    }
    let segs: Vec<&str> = rel.split('/').collect();
    for (c, depth) in CONTAINERS {
        let cs: Vec<&str> = c.split('/').collect();
        if segs.len() >= cs.len() && segs[..cs.len()] == cs[..] {
            // a deeper container (kiln/eml/mods) is not a unit of a shallower one: none starts with another here
            return if segs.len() >= depth { Some(segs[..depth].join("/")) } else { Some(String::new()) };
        }
    }
    None
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", tag = "op")]
pub enum Change {
    /// A new mod folder (or file).
    Add { path: String, files: u32, bytes: u64 },
    /// A folder whose contents change: the whole new folder goes up, then replaces the old one.
    Replace { path: String, files: u32, bytes: u64 },
    Remove { path: String, files: u32 },
    /// The same folder, somewhere else (an engine mod switched off or on).
    Move { from: String, to: String },
    /// `.disabled` created in the folder.
    SwitchOff { path: String },
    /// `.disabled` deleted from the folder.
    SwitchOn { path: String },
}

impl Change {
    /// The unit(s) on the host it touches.
    pub fn places(&self) -> Vec<&str> {
        match self {
            Change::Add { path, .. } | Change::Replace { path, .. } | Change::Remove { path, .. } | Change::SwitchOff { path } | Change::SwitchOn { path } => vec![path],
            Change::Move { from, to } => vec![from, to],
        }
    }
    pub fn upload_bytes(&self) -> u64 {
        match self {
            Change::Add { bytes, .. } | Change::Replace { bytes, .. } => *bytes,
            _ => 0,
        }
    }
}

/// A change waiting for the player's yes.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Plan {
    pub format: u32,
    pub id: String,
    pub server: String,
    pub created: String,
    /// "add", "remove", "enable", "disable", "restore", "kiln"
    pub what: String,
    /// One line for the player ("Add Night Owl 1.2.0").
    pub title: String,
    pub changes: Vec<Change>,
    pub upload_bytes: u64,
    pub upload_files: u32,
    /// What the player should know (restart from the host's panel, what was refused).
    #[serde(default)]
    pub notes: Vec<String>,
    /// The host's listing of every touched place when the plan was made: a host that changed since is refused.
    #[serde(default)]
    pub base: BTreeMap<String, (u64, Option<i64>)>,
    /// Set when the change puts a boot-phase mod on a server that can give it no game data: a warning, the plan stands.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub boot_old_kiln: Option<BootOldKiln>,
}

/// The first Kiln whose OnBoot reads the game's own files where there is no boot snapshot
/// (native/core/src/services/boot_service.cpp): an older one needs the snapshot for any game data.
pub const OWN_FILES_SINCE: &str = "0.2.0-dev.33.34";

/// The server's Kiln is older than [`OWN_FILES_SINCE`] and no boot snapshot is there, so these mods' OnBoot reads of
/// game data find nothing.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BootOldKiln {
    /// The boot mods the change puts there, by their names.
    pub mods: Vec<String>,
    /// The server's Kiln.
    pub kiln: String,
    /// The first Kiln that needs no snapshot.
    pub needs: String,
}

impl Plan {
    pub fn is_empty(&self) -> bool {
        self.changes.is_empty()
    }
    /// Every place on the host the plan touches (a check before it is written).
    pub fn places(&self) -> Vec<RPath> {
        let mut v: BTreeSet<&str> = BTreeSet::new();
        for c in &self.changes {
            v.extend(c.places());
        }
        v.into_iter().filter_map(|p| RPath::new(p).ok()).collect()
    }

    /// A new folder under another name may carry the same EMF id. Recheck the two listings
    /// before uploading without treating the parent folders as units to replace or back up.
    pub(super) fn watched(&self) -> Vec<RPath> {
        let mut places = self.places();
        if places.iter().any(|p| mirror::is_emf_unit(p.as_str())) {
            places.retain(|p| !mirror::is_emf_unit(p.as_str()));
            places.push(RPath::new("emf/mods").unwrap());
            places.push(RPath::new("kiln/disabled/emf").unwrap());
        }
        places
    }
}

type Files = BTreeMap<String, (u64, Option<std::time::SystemTime>)>;

fn same_file(base: &Path, work: &Path, rel: &str, b: &(u64, Option<std::time::SystemTime>), w: &(u64, Option<std::time::SystemTime>)) -> Result<bool> {
    if rel.ends_with('/') {
        return Ok(true);
    }
    if b.0 != w.0 {
        return Ok(false);
    }
    if b.1.is_some() && b.1 == w.1 {
        return Ok(true); // the working copy keeps the mirror's times: an untouched file
    }
    let p = RPath::new(rel)?;
    Ok(crate::hash::sha256_file(&p.on(base))?.0 == crate::hash::sha256_file(&p.on(work))?.0)
}

fn unit_files<'a>(files: &'a Files, unit: &str) -> BTreeMap<&'a str, &'a (u64, Option<std::time::SystemTime>)> {
    let pre = format!("{unit}/");
    files.iter().filter(|(k, _)| k.trim_end_matches('/') == unit || k.starts_with(&pre)).map(|(k, v)| (k.as_str(), v)).collect()
}

fn count(files: &BTreeMap<&str, &(u64, Option<std::time::SystemTime>)>) -> (u32, u64) {
    files.iter().filter(|(k, _)| !k.ends_with('/')).fold((0, 0), |(n, b), (_, v)| (n + 1, b + v.0))
}

/// The content of a unit relative to it (for telling a move from a remove and an add): name -> sha256 ("" for folders).
fn content(root: &Path, unit: &str, files: &BTreeMap<&str, &(u64, Option<std::time::SystemTime>)>) -> Result<BTreeMap<String, String>> {
    let mut out = BTreeMap::new();
    for k in files.keys() {
        let rel = k.strip_prefix(unit).unwrap_or(k).to_string();
        let h = if k.ends_with('/') { String::new() } else { crate::hash::sha256_file(&RPath::new(k)?.on(root))?.0 };
        out.insert(rel, h);
    }
    Ok(out)
}

/// The changes from `base` (the mirror as the host has it) to `work` (after the change), refused when the change
/// touches anything a rented server does not take.
pub fn diff(base: &Path, work: &Path) -> Result<Vec<Change>> {
    let mut b = mirror::scan_local(base)?;
    let mut w = mirror::scan_local(work)?;
    for l in LOCAL_ONLY {
        b.remove(l);
        w.remove(l);
    }
    // the mod logic's own leftovers on this PC (a staging folder kept for recovery would be a bug: refused below)
    let mut units: BTreeSet<String> = BTreeSet::new();
    for (k, wv) in &w {
        let changed = match b.get(k) {
            None => true,
            Some(bv) => !same_file(base, work, k, bv, wv)?,
        };
        if !changed {
            continue;
        }
        let Some(u) = unit_of(k) else {
            return Err(Error::new(ErrorCode::Internal, format!("the change wrote {k}, which a rented server does not take")));
        };
        if u.is_empty() {
            if k.ends_with('/') {
                continue; // a container folder itself (kiln/disabled/<kind>/): made when its unit goes up
            }
            return Err(Error::new(ErrorCode::Internal, format!("the change wrote {k} outside a mod folder")));
        }
        units.insert(u);
    }
    for k in b.keys() {
        if !w.contains_key(k)
            && let Some(u) = unit_of(k).filter(|u| !u.is_empty())
        {
            units.insert(u);
        }
    }
    let mut adds = Vec::new();
    let mut removes = Vec::new();
    let mut out = Vec::new();
    for u in &units {
        let p = RPath::new(u)?;
        if !may_write(&p, false) || u.split('/').any(super::transport::is_temp_name) {
            return Err(Error::new(ErrorCode::Refused, format!("{u}: a rented server takes changes inside kiln/, mods/ and emf/mods/ only")));
        }
        if u.eq_ignore_ascii_case(&format!("mods/{}", crate::engine_mods::ENSHWICK_LOADER_FOLDER)) {
            return Err(Error::new(ErrorCode::Refused, "mods/enshwick is the Enshwick loader's own folder"));
        }
        let bf = unit_files(&b, u);
        let wf = unit_files(&w, u);
        match (bf.is_empty(), wf.is_empty()) {
            (true, false) => adds.push(u.clone()),
            (false, true) => removes.push(u.clone()),
            (false, false) => {
                let mut differ: BTreeSet<&str> = BTreeSet::new();
                for (k, wv) in &wf {
                    match bf.get(k) {
                        Some(bv) if same_file(base, work, k, bv, wv)? => {}
                        _ => {
                            differ.insert(k);
                        }
                    }
                }
                for k in bf.keys() {
                    if !wf.contains_key(k) {
                        differ.insert(k);
                    }
                }
                let flag = format!("{u}/.disabled");
                if differ.len() == 1 && differ.contains(flag.as_str()) {
                    out.push(if wf.contains_key(flag.as_str()) { Change::SwitchOff { path: u.clone() } } else { Change::SwitchOn { path: u.clone() } });
                } else if !differ.is_empty() {
                    let (files, bytes) = count(&wf);
                    out.push(Change::Replace { path: u.clone(), files, bytes });
                }
            }
            (true, true) => {}
        }
    }
    // a folder that went from one place to another with the same contents: one rename on the host
    let mut moved_to: BTreeSet<String> = BTreeSet::new();
    let mut removed_left = Vec::new();
    for r in removes {
        let name = r.rsplit('/').next().unwrap_or("").to_string();
        let bf = unit_files(&b, &r);
        let rc = content(base, &r, &bf)?;
        let mut found = None;
        for a in adds.iter().filter(|a| !moved_to.contains(*a) && a.rsplit('/').next() == Some(name.as_str())) {
            let wf = unit_files(&w, a);
            if content(work, a, &wf)? == rc {
                found = Some(a.clone());
                break;
            }
        }
        match found {
            Some(a) => {
                moved_to.insert(a.clone());
                out.push(Change::Move { from: r, to: a });
            }
            None => removed_left.push(r),
        }
    }
    for r in removed_left {
        let (files, _) = count(&unit_files(&b, &r));
        out.push(Change::Remove { path: r, files });
    }
    for a in adds.into_iter().filter(|a| !moved_to.contains(a)) {
        let (files, bytes) = count(&unit_files(&w, &a));
        out.push(Change::Add { path: a, files, bytes });
    }
    // removals and moves first, the receipt last (as the mod logic orders them on this PC)
    out.sort_by_key(|c| {
        let receipt = c.places().iter().any(|p| FILE_UNITS.contains(p));
        let rank = match c {
            Change::Remove { .. } => 0,
            Change::Move { .. } => 1,
            Change::SwitchOff { .. } | Change::SwitchOn { .. } => 2,
            Change::Replace { .. } | Change::Add { .. } => 3,
        };
        (receipt, rank)
    });
    let _ = TREES;
    Ok(out)
}

/// Copies a mirror to `to` (a plan's base), keeping every file's time, so an untouched file compares equal without
/// reading it.
pub fn snapshot(from: &Path, to: &Path) -> Result<()> {
    if to.exists() {
        std::fs::remove_dir_all(to).map_err(crate::util::io_at(to, "replacing"))?;
    }
    std::fs::create_dir_all(to).map_err(crate::util::io_at(to, "creating"))?;
    for (rel, (_, t)) in mirror::scan_local(from)? {
        if let Some(d) = rel.strip_suffix('/') {
            let p = RPath::new(d)?.on(to);
            std::fs::create_dir_all(&p).map_err(crate::util::io_at(&p, "creating"))?;
            continue;
        }
        let p = RPath::new(&rel)?;
        let dst = p.on(to);
        if let Some(parent) = dst.parent() {
            std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
        }
        std::fs::copy(p.on(from), &dst).map_err(crate::util::io_at(&dst, "copying to"))?;
        if let Some(t) = t {
            let f = std::fs::OpenOptions::new().write(true).open(&dst).map_err(crate::util::io_at(&dst, "writing"))?;
            f.set_modified(t).map_err(crate::util::io_at(&dst, "setting the time of"))?;
        }
    }
    Ok(())
}
