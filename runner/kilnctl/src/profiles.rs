// SPDX-License-Identifier: MIT
//! `kilnctl library` and `kilnctl profile`: the launcher's mod library and profiles from the command line
//! (kiln_manage::{library, profile}; data in $KILN_DATA_DIR or ~/.local/share/kiln).
use crate::bundle::{Printer, data_dirs};
use crate::util::Km;
use anyhow::{Result, bail};
use kiln_manage::manifest::{ModKind, RunSide};
use kiln_manage::paths::DataDirs;
use kiln_manage::profile::{Profile, ProfileMod};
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
            kiln_manage::companions::clear_opt_out(&mut p.companion_opt_outs, kind, &r.id);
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

// ------------------------------------------------------------------------------------------------ removal

/// The library versions a `kind:id[@version]` names: the newest one that is not kept for a roll back unless a version
/// is named, or every version of the entry with `all` (the kept ones too). Two builds of one version are told apart by
/// their folders' names (`<version>+<hash8>`, as `library list` shows them): a removal never picks one of them itself.
fn versions_of(dirs: &DataDirs, spec: &str, all: bool) -> Result<Vec<kiln_manage::library::LibraryRef>> {
    let Some((kind, rest)) = spec.split_once(':') else { bail!("{spec:?}: use kind:id[@version]") };
    let kind = parse_kind(kind)?;
    let (id, version) = rest.split_once('@').map(|(i, v)| (i, Some(v))).unwrap_or((rest, None));
    if all && version.is_some() {
        bail!("{spec:?}: --all-versions takes the whole entry, so no @version");
    }
    let entries = kiln_manage::library::list(dirs, Some(kind)).km()?;
    let Some(e) = entries.iter().find(|e| e.id == id) else { bail!("{} {id} is not in the library", kind.as_str()) };
    let picked: Vec<_> = if all {
        e.versions.iter().collect()
    } else {
        let build = |v: &kiln_manage::library::LibraryVersion| v.folder.file_name().unwrap_or_default().to_string_lossy().into_owned();
        let named = |builds: &mut dyn Iterator<Item = String>| builds.map(|b| format!("{}:{id}@{b}", kind.as_str())).collect::<Vec<_>>().join(", ");
        // A version may itself end in +<hash8>. Don't let the list order decide which build to remove.
        if let Some(w) = version
            && e.versions.iter().any(|v| v.version == w)
            && e.versions.iter().any(|v| v.version != w && build(v) == w)
        {
            bail!("{spec:?} is ambiguous: that version is also the folder of another build");
        }
        let Some(v) = e.versions.iter().find(|v| version.map_or(v.kept.is_none(), |w| v.version == w || build(v) == w)) else {
            match version {
                Some(w) => bail!("{id}: no version {w}"),
                None => bail!("{} {id}: only versions kept for a roll back are left; name one ({}) or pass --all-versions", kind.as_str(),
                    named(&mut e.versions.iter().map(|v| v.version.clone()))),
            }
        };
        let same: Vec<_> = e.versions.iter().filter(|o| o.version == v.version).collect();
        if same.len() > 1 && version.is_none_or(|w| w == v.version) {
            bail!("{} {id} {}: the library has {} builds of it; name one: {}", kind.as_str(), v.version, same.len(),
                named(&mut same.iter().map(|v| build(v))));
        }
        vec![v]
    };
    Ok(picked.into_iter()
        .map(|v| kiln_manage::library::LibraryRef { kind, id: id.into(), version: v.version.clone(), hash: v.hash.clone() })
        .collect())
}

/// `kind:id[@version]...`: the versions go from the Library (kiln_manage::library::{remove_many, remove_and_settings}),
/// the profiles and game folders are left as they are. One look at the running processes and the profiles for the whole
/// batch without `--settings`. A version something still names is refused unless `force`; a running game refuses the
/// batch whole, whatever `force` says. Exit 1 when any version stayed.
pub fn remove(entries: &[String], all_versions: bool, force: bool, settings: bool) -> Result<i32> {
    let dirs = data_dirs()?;
    let mut refs = Vec::new();
    for spec in entries {
        for r in versions_of(&dirs, spec, all_versions)? {
            if !refs.contains(&r) { refs.push(r); }
        }
    }
    let said = |r: &kiln_manage::library::LibraryRef| format!("{} {} {}", r.kind.as_str(), r.id, r.version);
    // kiln_manage::proc reads /proc, or Windows' process list: on a Mac it finds nothing, so nothing refuses there
    if cfg!(target_os = "macos") {
        println!("note     kilnctl can't tell on a Mac whether the game runs: close Enshrouded before you remove a mod");
    }
    if force {
        for r in &refs {
            let users = kiln_manage::library::users(&dirs, r);
            if !users.is_empty() {
                println!("forced   {}: still listed by {}, which will show it as missing (kilnctl profile remove drops it there)", said(r), users.join(", "));
            }
        }
    }
    let mut stayed = 0;
    if settings {
        // one at a time: the settings of a mod go once its last version in the Library has gone
        for r in &refs {
            match kiln_manage::library::remove_and_settings(&dirs, r, force, true) {
                Ok(removal) => {
                    println!("removed  {}", said(r));
                    for s in removal.iter().flat_map(|s| s.removed.iter()) {
                        println!("  settings {s}");
                    }
                    for b in removal.iter().filter_map(|s| s.backup.as_ref()) {
                        println!("  a copy of them is in {b}");
                    }
                    for n in removal.iter().flat_map(|s| s.notes.iter()) {
                        println!("  {n}");
                    }
                }
                Err(e) => {
                    println!("refused  {}: {}", said(r), e.message);
                    stayed += 1;
                }
            }
        }
        let mods: std::collections::BTreeSet<_> = refs.iter().map(|r| (r.kind, r.id.as_str())).collect();
        for (kind, id) in mods {
            let left: Vec<String> = kiln_manage::library::list(&dirs, Some(kind)).km()?.into_iter().filter(|e| e.id == id)
                .flat_map(|e| e.versions).map(|v| v.version).collect();
            if !left.is_empty() {
                println!("  {} {id}: its settings stay, {} {} still in the library", kind.as_str(), left.join(", "), if left.len() == 1 { "is" } else { "are" });
            }
        }
    } else {
        let report = kiln_manage::library::remove_many(&dirs, &refs, force).km()?;
        for r in &report.removed {
            println!("removed  {}", said(r));
        }
        for f in &report.failed {
            println!("refused  {}: {}", said(&f.entry), f.error.message);
            stayed += 1;
        }
    }
    Ok(if stayed == 0 { 0 } else { 1 })
}

// ------------------------------------------------------------------------------------------------ profiles

pub fn list_profiles() -> Result<i32> {
    let dirs = data_dirs()?;
    for p in kiln_manage::profile::list(&dirs).km()? {
        // the counts are one field per mod kind: the kinds this profile has something of, in the order they are declared
        let counts = serde_json::to_value(&p.counts).unwrap_or_default();
        let mods: Vec<String> = counts.as_object().into_iter().flatten()
            .filter_map(|(kind, n)| n.as_u64().filter(|n| *n > 0).map(|n| format!("{kind} {n}")))
            .collect();
        println!("{:<24} {:<28} {:<22} {}{}{}", p.id, p.name, p.updated,
            if mods.is_empty() { "no mods".to_owned() } else { mods.join(", ") },
            if p.active.is_empty() { String::new() } else { format!("  (active on {})", p.active.join(", ")) },
            if p.isolated_saves { "  (its own worlds)" } else { "" });
    }
    Ok(0)
}

/// The profile's folder moves to `<data>/backups/profiles/<id>-<date>/`, so a delete can be undone by hand. Refused
/// while a game has it active, as the launcher does (the game reads the mods' settings from that folder), and while its
/// own isolated worlds and characters are the live ones in the game. A pack's profile goes as `pack uninstall`
/// takes it, the only way the launcher offers for one (its queued update goes too).
pub fn delete(profile: &str) -> Result<i32> {
    use kiln_manage::modpack::pack;
    use kiln_manage::{game, playonce, proc, util};
    let dirs = data_dirs()?;
    let p = kiln_manage::profile::get(&dirs, profile).km()?;
    // The list is best effort. Before moving settings, check the actual files, including local servers without
    // an install record. A client consumes the play-once flag at startup but can keep using the file until exit.
    let installs = game::known(&dirs).km()?;
    let mut active = Vec::new();
    for g in &installs {
        if kiln_manage::profile::read_game_profile(&g.path).km()?.is_some_and(|f| f.id == p.id) {
            active.push(g.id.clone());
        }
        let once = g.path.join(kiln_manage::paths::game::PROFILE_ONCE);
        if g.kind == game::GameKind::Client && once.try_exists()?
            && (playonce::reads_once_profile(&g.path, false, util::now_unix()) || proc::find_exe(&g.path, &g.exe).km()?.is_some())
            && util::read_json::<kiln_manage::profile::ProfileFile>(&once).km()?.is_some_and(|f| f.id == p.id)
        {
            active.push(format!("{} (play-once)", g.id));
        }
    }
    for server in kiln_manage::server::instance::list().km()? {
        if let Some(dir) = server.dir
            && !installs.iter().any(|g| g.path == dir)
            && kiln_manage::profile::read_game_profile(&dir).km()?.is_some_and(|f| f.id == p.id)
        {
            active.push(server.id);
        }
    }
    if !active.is_empty() {
        bail!("profile {} is active on {}, which reads its mods' settings from the profile's folder: activate another one there first \
               (kilnctl client activate OTHER, or client activate --deactivate)", p.id, active.join(", "));
    }
    let own_saves = dirs.profile(&p.id).join("saves").is_dir();
    let instance = pack::instance(&dirs, &p.id).km()?;
    if instance.is_some() && kiln_manage::saves::profile_saves::is_live_owner(&dirs, &p.id).km()? {
        // Uninstall removes the queued pack update before profile::delete checks the live saves.
        bail!("profile {} owns the game's active isolated saves: activate another profile first", p.id);
    }
    let unused = match &instance {
        Some(_) => pack::uninstall(&dirs, &p.id).km()?.unused,
        None => {
            kiln_manage::profile::delete(&dirs, &p.id).km()?;
            Vec::new()
        }
    };
    println!("profile {} ({}{}) deleted; its folder is in {}", p.id, p.name, if instance.is_some() { ", a pack" } else { "" },
        dirs.backups().join("profiles").display());
    if own_saves {
        println!("  its own worlds and characters are in there too (saves)");
    }
    for u in &unused {
        println!("  unused in the library: {} {} {}", u.kind.as_str(), u.id, u.version);
    }
    Ok(0)
}

/// `kind:id` of mods the profile lists (an `@version` must be the one it lists). The profile's own list, not the
/// Library's: a mod whose Library copy is gone can still be switched off or dropped.
fn in_profile(p: &Profile, specs: &[String]) -> Result<Vec<(ModKind, String)>> {
    let mut out = Vec::new();
    for spec in specs {
        let Some((kind, rest)) = spec.split_once(':') else { bail!("{spec:?}: use kind:id") };
        let kind = parse_kind(kind)?;
        let (id, version) = rest.split_once('@').map(|(i, v)| (i, Some(v))).unwrap_or((rest, None));
        let Some(m) = p.mods.list(kind).iter().find(|m| m.id == id) else {
            bail!("{} {id} is not in the profile {} (kilnctl profile show {})", kind.as_str(), p.name, p.id)
        };
        if let Some(w) = version.filter(|w| *w != m.version) {
            bail!("the profile {} has {} {id} {}, not {w}", p.name, kind.as_str(), m.version);
        }
        if !out.contains(&(kind, id.to_owned())) {
            out.push((kind, id.to_owned()));
        }
    }
    Ok(out)
}

/// Switches mods of a profile on or off, each by itself: the launcher's switch takes a paired settings companion along,
/// here it is named too or stays (a warning says so when it is left on alone). Switching one on also clears its companion
/// opt-out, as `add` does for an explicit add. Like `add` it saves the profile only: the game's `kiln/profile.json` and
/// the mods' settings in the game folder follow at the profile's next activation.
pub fn set_enabled(profile: &str, mods: &[String], on: bool) -> Result<i32> {
    change(profile, mods, Some(on))
}

/// Drops mods from a profile, and their companion opt-outs with them, as the launcher's Remove does; the Library keeps its
/// copies ([`remove`] takes those). Like `add` it saves the profile only: the game folder follows at the profile's next
/// activation.
pub fn drop_mods(profile: &str, mods: &[String]) -> Result<i32> {
    change(profile, mods, None)
}

/// [`set_enabled`] (`Some(on)`) and [`drop_mods`] (`None`): one read, one save.
fn change(profile: &str, mods: &[String], enabled: Option<bool>) -> Result<i32> {
    let dirs = data_dirs()?;
    let mut p = kiln_manage::profile::get(&dirs, profile).km()?;
    let before = p.clone();
    let picks = in_profile(&p, mods)?;
    for (kind, id) in &picks {
        let list = p.mods.list_mut(*kind);
        match enabled {
            None => list.retain(|m| m.id != *id),
            Some(on) => if let Some(m) = list.iter_mut().find(|m| m.id == *id) { m.enabled = on; },
        }
        if enabled != Some(false) {
            kiln_manage::companions::clear_opt_out(&mut p.companion_opt_outs, *kind, id);
        }
    }
    // a version this profile asked to keep for a roll back that it no longer lists goes with the save, as in `add`
    let kept = kiln_manage::kept::prepare_saved(&dirs, &before, &p);
    let p = match kiln_manage::profile::save(&dirs, &p).km() {
        Ok(p) => p,
        Err(e) => {
            kept.abort();
            return Err(e);
        }
    };
    println!("profile {} saved (generation {}, fingerprint {})", p.id, p.generation, kiln_manage::profile::fingerprint(&p));
    let what = match enabled { None => "dropped", Some(true) => "on", Some(false) => "off" };
    for (kind, id) in &picks {
        println!("  {what} {} {}", kind.as_str(), id);
    }
    for note in kiln_manage::companions::warnings(&dirs, &p.mods) {
        println!("  warning: {note}");
    }
    for line in kept.commit() {
        println!("  {line}");
    }
    println!("  the game follows at the profile's next activation (kilnctl client activate {})", p.id);
    Ok(0)
}
