// SPDX-License-Identifier: MIT
//! `kilnctl library` and `kilnctl profile`: the launcher's mod library and profiles from the command line
//! (kiln_manage::{library, profile}; data in $KILN_DATA_DIR or ~/.local/share/kiln).
use crate::bundle::{Printer, data_dirs};
use crate::util::Km;
use anyhow::{Result, bail};
use kiln_manage::manifest::{ModKind, RunSide};
use kiln_manage::profile::ProfileMod;
use std::path::PathBuf;

pub fn parse_kind(s: &str) -> Result<ModKind> {
    match ModKind::parse(s) {
        Some(k) => Ok(k),
        None => bail!("kind {s:?}: {}", ModKind::ALL.map(|k| k.as_str()).join(", ")),
    }
}

pub fn import(paths: Vec<PathBuf>) -> Result<i32> {
    let dirs = data_dirs()?;
    let r = kiln_manage::library::import(&dirs, &paths, &mut Printer::new()).km()?;
    for x in &r.imported {
        println!("imported {} {} {} ({})", x.kind.as_str(), x.id, x.version, x.hash);
    }
    for x in &r.existing {
        println!("already  {} {} {} ({})", x.kind.as_str(), x.id, x.version, x.hash);
    }
    for s in &r.skipped {
        println!("skipped  {}: {}", s.path, s.reason);
    }
    for n in &r.notes {
        println!("{}", n.text);
    }
    Ok(if r.skipped.is_empty() { 0 } else { 1 })
}

pub fn list(kind: Option<String>) -> Result<i32> {
    let dirs = data_dirs()?;
    let k = kind.as_deref().map(parse_kind).transpose()?;
    for e in kiln_manage::library::list(&dirs, k).km()? {
        for v in &e.versions {
            println!("{:<7} {:<24} {:<14} {}  {}{}{}", e.kind.as_str(), e.id, v.version, v.hash, v.folder.display(),
                if v.changed { "  (changed on disk)" } else { "" }, if v.kept.is_some() { "  (kept for a roll back)" } else { "" });
        }
    }
    Ok(0)
}

/// `kind:id[@version]`: a Library entry whose files were changed in its folder becomes the mod's entry
/// (kiln_manage::library::take_over); the profiles that listed it list the new one.
pub fn take_over(spec: &str) -> Result<i32> {
    let dirs = data_dirs()?;
    let Some((kind, rest)) = spec.split_once(':') else { bail!("{spec:?}: use kind:id[@version]") };
    let kind = parse_kind(kind)?;
    let (id, version) = rest.split_once('@').map(|(i, v)| (i, Some(v))).unwrap_or((rest, None));
    let entries = kiln_manage::library::list(&dirs, Some(kind)).km()?;
    let Some(e) = entries.iter().find(|e| e.id == id) else { bail!("{} {id} is not in the library", kind.as_str()) };
    let Some(v) = e.versions.iter().find(|v| version.map_or(v.kept.is_none(), |w| v.version == w)) else { bail!("{id}: no version {}", version.unwrap_or("?")) };
    let r = kiln_manage::library::LibraryRef { kind, id: id.into(), version: v.version.clone(), hash: v.hash.clone() };
    let done = kiln_manage::library::take_over(&dirs, &r).km()?;
    if done.to == done.from {
        println!("{} {} {}: its files are the ones imported, nothing to take over", kind.as_str(), id, v.version);
    } else {
        println!("{} {}: now {} {} ({}), was {} ({})", kind.as_str(), id, done.name, done.to.version, done.to.hash, done.from.version, done.from.hash);
    }
    Ok(0)
}

/// `kind:id[@version]` in `profile`: back to an earlier version an update kept (kiln_manage::kept::rollback; the newest
/// kept one unless a version is named). Like `profile add` it saves the profile only: the game's profile.json and the
/// mod's settings in the game folder follow at the next activation (the launcher, or Play).
pub fn rollback(profile: &str, spec: &str) -> Result<i32> {
    let dirs = data_dirs()?;
    let Some((kind, rest)) = spec.split_once(':') else { bail!("{spec:?}: use kind:id[@version]") };
    let kind = parse_kind(kind)?;
    let (id, version) = rest.split_once('@').map(|(i, v)| (i, Some(v))).unwrap_or((rest, None));
    let to = match version {
        None => None,
        Some(w) => {
            let kept = kiln_manage::kept::kept_versions(&dirs, kind, id);
            let Some(v) = kept.iter().find(|v| v.version == w) else { bail!("{} {id} {w} is not kept for a roll back (kilnctl library list shows the kept ones)", kind.as_str()) };
            Some(kiln_manage::kept::VersionRef { version: v.version.clone(), hash: v.hash.clone() })
        }
    };
    let r = kiln_manage::kept::rollback(&dirs, None, profile, kind, id, to.as_ref()).km()?;
    println!("profile {}: {} {} -> {}{}", r.profile_id, r.name, r.from.version, r.to.version,
        if r.kept { format!(" ({} is kept)", r.from.version) } else { String::new() });
    for f in &r.settings {
        println!("  back at the next activation: {f}");
    }
    for n in &r.notices {
        println!("  {n}");
    }
    Ok(0)
}

pub fn create(name: &str, copy_from: Option<String>) -> Result<i32> {
    let dirs = data_dirs()?;
    let p = kiln_manage::profile::create(&dirs, name, copy_from.as_deref()).km()?;
    println!("profile {} ({}) in {}", p.id, p.name, dirs.profile(&p.id).display());
    Ok(0)
}

/// `kind:id[@version]`: the newest library version unless one is named.
pub fn add(profile: &str, mods: &[String], disabled: bool) -> Result<i32> {
    let dirs = data_dirs()?;
    let mut p = kiln_manage::profile::get(&dirs, profile).km()?;
    let before = p.clone();
    let mut refs = Vec::new();
    for spec in mods {
        let Some((kind, rest)) = spec.split_once(':') else { bail!("{spec:?}: use kind:id[@version]") };
        let kind = parse_kind(kind)?;
        let (id, version) = rest.split_once('@').map(|(i, v)| (i, Some(v))).unwrap_or((rest, None));
        let entries = kiln_manage::library::list(&dirs, Some(kind)).km()?;
        let Some(e) = entries.iter().find(|e| e.id == id) else { bail!("{} {id} is not in the library (kilnctl library import)", kind.as_str()) };
        let Some(v) = e.versions.iter().find(|v| version.map_or(v.kept.is_none(), |w| v.version == w)) else { bail!("{id}: no version {}", version.unwrap_or("?")) };
        refs.push(kiln_manage::library::LibraryRef { kind, id: id.into(), version: v.version.clone(), hash: v.hash.clone() });
    }
    let explicit = refs.len();
    let exp = if disabled { Default::default() } else { kiln_manage::companions::expand_with_opt_outs(&dirs, &before.mods, &before.companion_opt_outs, &mut refs) };
    for r in &refs {
        let kind = r.kind;
        let list = p.mods.list_mut(kind);
        // Paired updates keep opt-outs; an explicit add of a single entry switches it on.
        let current = list.iter_mut().find(|m| m.id == r.id);
        let opted_out = kiln_manage::companions::is_opted_out(&p.companion_opt_outs, kind, &r.id);
        let keep_off = exp.keep_off.contains(&(kind, r.id.clone())) && (opted_out || current.as_ref().is_some_and(|m| !m.enabled));
        let enabled = !disabled && !keep_off;
        if enabled && opted_out {
            let key = kiln_manage::companions::key(kind, &r.id);
            p.companion_opt_outs.retain(|k| k != &key);
        }
        let m = ProfileMod { id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone(), enabled };
        if let Some(slot) = current { *slot = m; } else { list.push(m); }
    }
    // another version of a mod already in the profile: the one it replaced is kept for a roll back (kiln_manage::kept),
    // one transaction with the save
    let kept = kiln_manage::kept::prepare_saved(&dirs, &before, &p);
    let p = match kiln_manage::profile::save(&dirs, &p).km() {
        Ok(p) => p,
        Err(e) => {
            kept.abort();
            return Err(e);
        }
    };
    println!("profile {} saved (generation {}, fingerprint {})", p.id, p.generation, kiln_manage::profile::fingerprint(&p));
    for r in &refs[explicit..] {
        println!("  paired {}:{} {}", r.kind.as_str(), r.id, r.version);
    }
    for note in kiln_manage::companions::warnings(&dirs, &p.mods) {
        println!("  warning: {note}");
    }
    for line in kept.commit() {
        println!("  {line}");
    }
    Ok(0)
}

pub fn show(profile: &str, side: &str) -> Result<i32> {
    let dirs = data_dirs()?;
    let p = kiln_manage::profile::get(&dirs, profile).km()?;
    println!("profile {} ({}), generation {}, updated {}", p.id, p.name, p.generation, p.updated);
    for kind in ModKind::ALL {
        let k = kind.as_str();
        for m in p.mods.list(kind) {
            println!("  {k:<7} {:<24} {:<10} {}{}", m.id, m.version, m.hash, if m.enabled { "" } else { "  (disabled)" });
        }
    }
    let side = if side == "server" { RunSide::Server } else { RunSide::Client };
    let r = kiln_manage::profile::resolve_preview(&dirs, &p, side).km()?;
    println!("load order ({}): {}", if side == RunSide::Server { "server" } else { "client" }, r.kiln.order.join(", "));
    for x in &r.kiln.rejected {
        println!("  not loaded {} ({:?}): {}", x.id, x.state, x.reason);
    }
    for n in &r.native {
        println!("  native {} {} {:?}{}", n.id, n.version, n.phase, n.reason.as_deref().map(|r| format!(": {r}")).unwrap_or_default());
    }
    for w in &r.warnings {
        println!("  warning: {w}");
    }
    Ok(0)
}

pub fn replace_dll(profile: &str, spec: &str, file: &std::path::Path, confirmed: bool) -> Result<i32> {
    let dirs = data_dirs()?;
    let Some((kind, id)) = spec.split_once(':') else { bail!("{spec:?}: use native:id") };
    let kind = parse_kind(kind)?;
    let p = kiln_manage::profile::get(&dirs, profile).km()?;
    let Some(m) = p.mods.list(kind).iter().find(|m| m.id == id) else { bail!("{spec}: not in profile {profile}") };
    let from = kiln_manage::library::LibraryRef { kind, id: id.into(), version: m.version.clone(), hash: m.hash.clone() };
    let r = kiln_manage::library::replace_dll(&dirs, profile, &from, file, confirmed).km()?;
    println!("{} {}: {} ({}) — game follows at next activation", kind.as_str(), id, r.entry.version, r.entry.hash);
    for notice in r.notices { println!("  {notice}"); }
    Ok(0)
}
