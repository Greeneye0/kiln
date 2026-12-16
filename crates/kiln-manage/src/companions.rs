//! Optional settings packages. Match exact profile identities in one Library snapshot. No resolver edges,
//! downloads or recursive expansion. Only first adds may bring another package into a player's profile.

use crate::library::{self, LibraryEntry, LibraryRef, LibraryVersion};
use crate::manifest::{ModKind, Side};
use crate::paths::DataDirs;
use crate::profile::{ProfileMod, ProfileMods};
use std::collections::{BTreeMap, BTreeSet};

type Key = (ModKind, String);

fn usable(v: &LibraryVersion) -> bool {
    !v.changed && v.addon_for.is_none() && v.side != Some(Side::Server)
        && v.source.as_ref().and_then(|s| s.packaged_for) != Some(crate::manifest::RunSide::Server)
}

/// Library order is newest first. Prefer a client copy within that version, as on the Mods screen. Two equally
/// suitable builds with different content need the player's choice, never a directory enumeration tie-break.
fn pick(entry: &LibraryEntry) -> Option<&LibraryVersion> {
    // Kept versions can be picked explicitly, never as the automatically added package.
    let eligible = |v: &LibraryVersion| usable(v) && v.kept.is_none();
    let newest = entry.versions.iter().find(|v| eligible(v))?;
    let mut copies = entry.versions.iter().filter(|v| v.version == newest.version && eligible(v));
    let client = |v: &LibraryVersion| v.source.as_ref().and_then(|s| s.packaged_for).is_some();
    let best = copies.clone().find(|v| client(v)).unwrap_or(newest);
    (!copies.any(|v| client(v) == client(best) && v.hash != best.hash)).then_some(best)
}

fn reference(entry: &LibraryEntry, v: &LibraryVersion) -> LibraryRef {
    LibraryRef { kind: entry.kind, id: entry.id.clone(), version: v.version.clone(), hash: v.hash.clone() }
}

pub(crate) fn link(entries: &mut [LibraryEntry]) {
    let mut defaults = BTreeMap::new();
    let mut reverse: BTreeMap<Key, Option<LibraryRef>> = BTreeMap::new();
    let mut settings_entries: BTreeSet<Key> = BTreeSet::new();
    for e in entries.iter() {
        if e.kind == ModKind::Ember { continue; } // held in the Library until there is a loader
        let Some(v) = pick(e) else { continue };
        let r = reference(e, v);
        if let Some(t) = &v.settings_for {
            settings_entries.insert((e.kind, e.id.clone()));
            reverse.entry((t.engine, t.id.clone())).and_modify(|slot| *slot = None).or_insert(Some(r));
        } else if v.manifest.as_ref().is_none_or(|m| e.kind != ModKind::Kiln || m.get("settingsFor").is_none()) {
            defaults.insert((e.kind, e.id.clone()), r);
        } else {
            settings_entries.insert((e.kind, e.id.clone()));
        }
    }
    // A settings mod targeted by another declaration cannot safely be either half of an automatic pair.
    let targets: BTreeSet<_> = reverse.keys().cloned().collect();
    reverse.retain(|_, owner| !owner.as_ref().is_some_and(|r| targets.contains(&(r.kind, r.id.clone()))));
    for e in entries {
        if e.kind == ModKind::Ember { continue; }
        let key = (e.kind, e.id.clone());
        for v in e.versions.iter_mut().filter(|v| usable(v)) {
            v.companion = match &v.settings_for {
                // Another settings package cannot be a gameplay target. This also cuts cycles.
                Some(t) if !targets.contains(&key) => defaults.get(&(t.engine, t.id.clone())).cloned(),
                None if !settings_entries.contains(&key)
                    && (e.kind != ModKind::Kiln || v.manifest.as_ref().is_none_or(|m| m.get("settingsFor").is_none())) =>
                    reverse.get(&key).cloned().flatten(),
                _ => None,
            };
        }
    }
}

#[derive(Debug, Default)]
pub struct Expand {
    /// Entries whose validated companion is also in this explicit batch, so paired updates keep opt-outs.
    pub keep_off: BTreeSet<(ModKind, String)>,
    /// True when any entry in this batch has or is targeted by a settingsFor declaration.
    pub warn: bool,
}

/// Canonical profile key (`<kind>/<id>`) used for companion opt-out records.
pub fn key(kind: ModKind, id: &str) -> String {
    format!("{}/{id}", kind.as_str())
}

/// True when `opt_outs` explicitly records `kind`/`id` as opted out (trimmed, ASCII case-insensitive).
pub fn is_opted_out(opt_outs: &[String], kind: ModKind, id: &str) -> bool {
    let k = key(kind, id);
    opt_outs.iter().any(|entry| entry.trim().eq_ignore_ascii_case(&k))
}

/// Removes any opt-out entry matching `kind`/`id` (trimmed, ASCII case-insensitive). Returns true if removed.
pub fn clear_opt_out(opt_outs: &mut Vec<String>, kind: ModKind, id: &str) -> bool {
    let k = key(kind, id);
    let before = opt_outs.len();
    opt_outs.retain(|entry| !entry.trim().eq_ignore_ascii_case(&k));
    opt_outs.len() != before
}

/// Adds the other half only if both entries are new to this profile. Explicit selections always win, including
/// versions supplied in the same batch. Returns which entries belong to a paired batch update and whether to emit
/// companion warnings.
pub fn expand(dirs: &DataDirs, before: &ProfileMods, refs: &mut Vec<LibraryRef>) -> Expand {
    expand_with_opt_outs(dirs, before, &[], refs)
}

/// Like [`expand`], while also respecting explicit companion opt-outs persisted on the profile:
/// an opted-out companion is never auto-added on first add, and stays off during paired batch updates.
pub fn expand_with_opt_outs(dirs: &DataDirs, before: &ProfileMods, opt_outs: &[String], refs: &mut Vec<LibraryRef>) -> Expand {
    let mut out = Expand::default();
    if refs.is_empty() { return out; }
    let input_keys: BTreeSet<Key> = refs.iter().map(|r| (r.kind, r.id.clone())).collect();
    let mut covered = input_keys.clone();
    // Only Kiln manifests can declare companions. Avoid traversing unrelated engines on each import.
    let Ok(mut entries) = library::list(dirs, Some(ModKind::Kiln)) else { return out };
    let mut kinds = BTreeSet::new();
    for e in &entries {
        for t in e.versions.iter().filter_map(|v| v.settings_for.as_ref()) {
            if input_keys.contains(&(e.kind, e.id.clone())) || input_keys.contains(&(t.engine, t.id.clone())) {
                out.warn = true;
                kinds.insert(t.engine);
            }
        }
    }
    if !out.warn { return out; }
    for kind in kinds.into_iter().filter(|k| *k != ModKind::Kiln) {
        if let Ok(mut more) = library::list(dirs, Some(kind)) { entries.append(&mut more); }
    }
    link(&mut entries);
    let present = |k, id: &str| before.list(k).iter().any(|m| m.id == id);
    let mut additions = Vec::new();
    for r in refs.iter() {
        let Some(v) = entries.iter().find(|e| e.kind == r.kind && e.id == r.id)
            .and_then(|e| e.versions.iter().find(|v| v.version == r.version && v.hash == r.hash)) else { continue };
        let Some(other) = &v.companion else { continue };
        if input_keys.contains(&(other.kind, other.id.clone())) {
            out.keep_off.insert((r.kind, r.id.clone()));
            out.keep_off.insert((other.kind, other.id.clone()));
            continue;
        }
        if present(r.kind, &r.id) || present(other.kind, &other.id) || is_opted_out(opt_outs, other.kind, &other.id)
            || !covered.insert((other.kind, other.id.clone())) { continue; }
        if library::record(dirs, other).is_ok() { additions.push(other.clone()); }
    }
    refs.extend(additions);
    out
}

/// Missing, switched off or unavailable gameplay must stay visible even though the settings mod can load.
pub fn warning(dirs: &DataDirs, mods: &ProfileMods, owner: &str, target: &crate::manifest::SettingsFor) -> Option<String> {
    let name = format!("{}:{}", target.engine.as_str(), target.id);
    let reason = match mods.list(target.engine).iter().find(|m| m.id == target.id) {
        None => format!("add {name} from the Library or import it first"),
        Some(m) if !m.enabled => format!("turn on {name} in this profile"),
        Some(m) if available(dirs, target.engine, m) => return None,
        Some(_) => format!("reimport {name} and check the selected version"),
    };
    Some(format!("kiln:{owner} provides settings only. For gameplay, {reason}."))
}

fn available(dirs: &DataDirs, kind: ModKind, m: &ProfileMod) -> bool {
    let r = LibraryRef { kind, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
    let Ok(rec) = library::record(dirs, &r) else { return false };
    let Ok(folder) = dirs.library_entry(kind, &r.id, &r.version, &r.hash) else { return false };
    kind != ModKind::Ember && rec.addon_for.is_none() && rec.side != Some(Side::Server)
        && rec.source.as_ref().and_then(|s| s.packaged_for) != Some(crate::manifest::RunSide::Server)
        && !library::changed_on_disk(&folder, &rec)
        && (kind != ModKind::Kiln || crate::manifest::read_kiln(&folder).is_ok_and(|man| man.id == m.id && man.settings_for.is_none()))
}

pub fn warnings(dirs: &DataDirs, mods: &ProfileMods) -> Vec<String> {
    mods.kiln.iter().filter(|m| m.enabled).filter_map(|m| {
        let r = LibraryRef { kind: ModKind::Kiln, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
        let folder = library::path_of(dirs, &r).ok()?;
        let t = crate::manifest::read_kiln(&folder).ok().filter(|man| man.id == m.id)?.settings_for?;
        warning(dirs, mods, &m.id, &t)
    }).collect()
}
