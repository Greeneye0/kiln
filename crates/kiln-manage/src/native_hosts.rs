//! Native mods that declare `"hosts": ["greeneye"]` in `native.json` (a native mod that hosts Greeneye mods): whether a
//! profile has one that will really start, and what `kiln/state/greeneye.json` says about a host.
//!
//! The rules are the loader's (native/core/src/native_mods.cpp `resolve`): a mod counts when Kiln will start it on this
//! side (valid manifest, on, side, `kiln` range, `native.policy`, compat `disable` rules, requirements and
//! incompatibilities, no load-order cycle) with its DLLs and those of what it requires there; of several, the first in
//! load order hosts. schema/fixtures/native-hosts/cases.json holds the loader and this file to the same answers.

use crate::compat::{self, Facts, Matcher, RuleAction, RuleSource};
use crate::config::{self, NativePolicy};
use crate::manifest::{self, IncompatibleSpec, ModKind, NativePhase, Side};
use crate::own_loaders::ProfileView;
use crate::paths::DataDirs;
use crate::profile::{Dropins, Profile, ProfileFile};
use crate::semver::{SemVersion, VersionRange};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};

/// The native mod that hosts an engine's mods.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SelectedHost {
    pub id: String,
    pub name: String,
    pub phase: NativePhase,
}

/// Only Greeneye's mods can be hosted in 1.0.
pub fn is_supported_engine(engine: &str) -> bool {
    engine == "greeneye"
}

/// Why a mod is not (or not yet) running, as far as choosing a host needs it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum St {
    /// Kiln starts it in its phase.
    Pending,
    /// The proxy loaded it before Kiln (phase dllmain).
    Loaded,
    /// Switched off; a phase dllmain mod the proxy loaded anyway runs all the same.
    Disabled,
    /// Anything else that keeps it from running.
    Off,
}

/// One native mod of the start, in the loader's candidate order (the profile's entries, then the drop-in folders).
struct Candidate {
    /// Empty when native.json cannot be read.
    id: String,
    name: String,
    folder_name: String,
    version: Option<SemVersion>,
    phase: NativePhase,
    side: Side,
    after: Vec<String>,
    before: Vec<String>,
    requires: Vec<String>,
    incompatible: Vec<(String, VersionRange)>,
    hosts: Vec<String>,
    kiln: Option<String>,
    on_by_default: bool,
    dropin: bool,
    /// The profile entry's switch and id (None for a drop-in).
    entry: Option<(String, bool)>,
    /// The drop-in folder holds a `.disabled` file.
    switched_off_file: bool,
    /// Every DLL of native.json is there.
    files: bool,
    /// Phase dllmain: how many of its DLLs the proxy loads before Kiln, and how many chain.ini [late] defers.
    proxied: (usize, usize),
    dlls: Vec<String>,
    state: St,
}

impl Candidate {
    fn read(dir: &Path, fallback_name: &str) -> Candidate {
        let mut c = Candidate {
            id: String::new(),
            name: String::new(),
            folder_name: dir.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_else(|| fallback_name.to_string()),
            version: None,
            phase: NativePhase::Early,
            side: Side::Client,
            after: Vec::new(),
            before: Vec::new(),
            requires: Vec::new(),
            incompatible: Vec::new(),
            hosts: Vec::new(),
            kiln: None,
            on_by_default: true,
            dropin: false,
            entry: None,
            switched_off_file: false,
            files: false,
            proxied: (0, 0),
            dlls: Vec::new(),
            state: St::Off,
        };
        let man = match manifest::read_native(dir) {
            Ok(man) => man,
            Err(_) => {
                // a broken native.json still holds its id against a later mod of the same one
                c.id = manifest::read_text(&dir.join(manifest::NATIVE_MANIFEST))
                    .ok()
                    .and_then(|t| crate::jsonc::parse(&t).ok())
                    .and_then(|v| v.get("id").and_then(|i| i.as_str()).map(str::to_string))
                    .unwrap_or_default();
                return c;
            }
        };
        c.name = man.name.filter(|s| !s.is_empty()).unwrap_or_else(|| man.id.clone());
        c.id = man.id;
        c.version = SemVersion::try_parse(&man.version);
        c.phase = man.phase;
        c.side = man.side;
        c.after = man.after;
        c.before = man.before;
        c.requires = man.requires;
        c.hosts = man.hosts;
        c.kiln = man.kiln;
        c.on_by_default = man.enabled;
        match man.incompatible {
            IncompatibleSpec::Ids(ids) => {
                if let Ok(any) = VersionRange::try_parse("*") {
                    c.incompatible = ids.into_iter().map(|id| (id, any.clone())).collect();
                }
            }
            IncompatibleSpec::Ranges(map) => {
                c.incompatible = map.into_iter().filter_map(|(id, r)| Some((id, VersionRange::try_parse(&r).ok()?))).collect();
            }
        }
        c.dlls = man.dlls;
        // a package of .asi files only is Ultimate ASI Loader's, never kiln-core's
        c.files = !c.dlls.is_empty() && c.dlls.iter().all(|rel| dll_path(dir, rel).is_file());
        if !c.dlls.is_empty() {
            c.state = St::Pending;
        }
        c
    }
}

/// A DLL of native.json as Windows and Wine find it: whatever the case of its name on this disk.
fn dll_path(dir: &Path, rel: &str) -> PathBuf {
    rel.split('/').filter(|s| !s.is_empty()).fold(dir.to_path_buf(), |p, part| crate::sf_paths::ci_child(&p, part))
}

/// What decides for this start besides the mods themselves.
struct Start {
    side: Side,
    kiln: String,
    /// `native.policy` is "never": every mod Kiln would load is refused (not the proxy's).
    refused: bool,
    user: BTreeMap<String, bool>,
    compat_off: BTreeSet<String>,
}

fn phase_rank(p: NativePhase) -> usize {
    match p {
        NativePhase::Dllmain => 0,
        NativePhase::Early => 1,
        NativePhase::Boot => 2,
        NativePhase::World => 3,
    }
}

fn satisfies_kiln(range: &str, kiln: &str) -> bool {
    let Ok(range) = VersionRange::try_parse(range) else { return false };
    let Some(kiln) = SemVersion::try_parse(kiln) else { return true };
    // a dev build counts as its release
    range.satisfies(&kiln) || range.satisfies(&SemVersion::new(kiln.major, kiln.minor, kiln.patch))
}

/// The native mod of `mods` that hosts `engine` under `start`: native_mods.cpp add_candidate and resolve().
fn choose(mut mods: Vec<Candidate>, start: &Start, engine: &str) -> Option<SelectedHost> {
    // each mod by itself
    for m in &mut mods {
        if m.state != St::Pending {
            continue;
        }
        if m.kiln.as_deref().is_some_and(|r| !satisfies_kiln(r, &start.kiln))
            || m.entry.as_ref().is_some_and(|(id, _)| *id != m.id)
        {
            m.state = St::Off;
        } else if m.entry.as_ref().is_some_and(|(_, on)| !on || start.compat_off.contains(&m.id))
            || !start.user.get(&m.id).copied().unwrap_or(m.on_by_default)
            || (m.dropin && m.switched_off_file)
        {
            m.state = St::Disabled;
        }
    }
    // duplicate ids: the first keeps it
    for i in 1..mods.len() {
        if !mods[i].id.is_empty() && mods[..i].iter().any(|o| o.id == mods[i].id) {
            mods[i].state = St::Off;
        }
    }
    // side and policy, then what the proxy did with phase dllmain
    for m in &mut mods {
        if m.state == St::Pending && ((m.side != Side::Both && m.side != start.side) || (start.refused && m.phase != NativePhase::Dllmain)) {
            m.state = St::Off;
        }
        if m.phase != NativePhase::Dllmain {
            continue;
        }
        let (loaded, late) = m.proxied;
        let total = m.dlls.len();
        match m.state {
            St::Disabled if loaded > 0 => m.state = St::Loaded,
            St::Pending => {
                m.state = if (start.refused && loaded == 0) || (start.refused && late > 0) || loaded + late == 0 {
                    St::Off
                } else if late > 0 && loaded + late == total {
                    St::Pending
                } else if loaded < total {
                    St::Off
                } else {
                    St::Loaded
                };
            }
            _ => {}
        }
    }
    let order = order(&mut mods);
    let at = order.into_iter().find(|&i| mods[i].hosts.iter().any(|h| h == engine) && can_start(&mods, i, &mut BTreeSet::new()))?;
    let m = &mods[at];
    Some(SelectedHost { id: m.id.clone(), name: m.name.clone(), phase: m.phase })
}

/// Whether what `mods[i]` requires lets it run (native_mods.cpp check_deps).
fn deps_hold(mods: &[Candidate], i: usize) -> bool {
    let m = &mods[i];
    let runs = |o: &Candidate| o.state == St::Pending || o.state == St::Loaded;
    let required = m.requires.iter().all(|r| {
        let dep = mods.iter().find(|o| o.id == *r && o.state == St::Pending).or_else(|| mods.iter().find(|o| o.id == *r));
        dep.is_some_and(|d| {
            d.state == St::Loaded
                || (d.state == St::Pending
                    && phase_rank(d.phase) <= phase_rank(m.phase)
                    // a late dllmain mod loads after the early and boot phases ran
                    && !(d.phase == NativePhase::Dllmain && matches!(m.phase, NativePhase::Early | NativePhase::Boot)))
        })
    });
    required
        && !m.incompatible.iter().any(|(id, range)| {
            mods.iter().find(|o| o.id == *id).is_some_and(|o| runs(o) && o.version.as_ref().is_some_and(|v| range.satisfies(v)))
        })
}

/// Fails what cannot run, then the load order: the proxy's mods as listed, then each phase by `after`, `before` and
/// `requires` inside it, ties by id and folder. A load-order cycle fails its members and everything starts over.
fn order(mods: &mut [Candidate]) -> Vec<usize> {
    loop {
        loop {
            let mut pending: Vec<usize> = (0..mods.len()).filter(|&i| mods[i].state == St::Pending).collect();
            pending.sort_by(|&a, &b| mods[a].id.cmp(&mods[b].id));
            let mut changed = false;
            for i in pending {
                if !deps_hold(mods, i) {
                    mods[i].state = St::Off;
                    changed = true;
                }
            }
            if !changed {
                break;
            }
        }
        let mut out: Vec<usize> =
            (0..mods.len()).filter(|&i| mods[i].phase == NativePhase::Dllmain && matches!(mods[i].state, St::Pending | St::Loaded)).collect();
        let mut cyclic: Vec<usize> = Vec::new();
        for phase in [NativePhase::Early, NativePhase::Boot, NativePhase::World] {
            let nodes: Vec<usize> = (0..mods.len()).filter(|&i| mods[i].state == St::Pending && mods[i].phase == phase).collect();
            let node = |id: &str| nodes.iter().copied().find(|&i| mods[i].id == id);
            let mut next: BTreeMap<usize, BTreeSet<usize>> = nodes.iter().map(|&i| (i, BTreeSet::new())).collect();
            for &i in &nodes {
                for p in mods[i].requires.iter().chain(&mods[i].after).filter_map(|id| node(id)) {
                    next.entry(p).or_default().insert(i);
                }
                for n in mods[i].before.iter().filter_map(|id| node(id)) {
                    next.entry(i).or_default().insert(n);
                }
            }
            let mut waiting: BTreeMap<usize, usize> = nodes.iter().map(|&i| (i, 0)).collect();
            for to in next.values().flatten() {
                *waiting.entry(*to).or_default() += 1;
            }
            let mut ready: BTreeSet<(String, String, usize)> = nodes
                .iter()
                .filter(|i| waiting[i] == 0)
                .map(|&i| (mods[i].id.clone(), mods[i].folder_name.clone(), i))
                .collect();
            while let Some((_, _, i)) = ready.pop_first() {
                out.push(i);
                for &to in &next[&i] {
                    let left = waiting.entry(to).or_default();
                    *left -= 1;
                    if *left == 0 {
                        ready.insert((mods[to].id.clone(), mods[to].folder_name.clone(), to));
                    }
                }
            }
            // only the members of a cycle fail; what merely waited for one is ordered in the next round
            cyclic.extend(nodes.iter().copied().filter(|&i| waiting[&i] > 0 && reaches(&next, i, i)));
        }
        if cyclic.is_empty() {
            return out;
        }
        for i in cyclic {
            mods[i].state = St::Off;
        }
    }
}

fn reaches(next: &BTreeMap<usize, BTreeSet<usize>>, from: usize, to: usize) -> bool {
    let mut seen = BTreeSet::new();
    let mut todo = vec![from];
    while let Some(at) = todo.pop() {
        for &n in next.get(&at).into_iter().flatten() {
            if n == to {
                return true;
            }
            if seen.insert(n) {
                todo.push(n);
            }
        }
    }
    false
}

/// A mod whose files, or those of a mod it requires, are missing fails only when its turn comes: it is no host.
fn can_start(mods: &[Candidate], i: usize, seen: &mut BTreeSet<usize>) -> bool {
    if !seen.insert(i) {
        return true;
    }
    if mods[i].state == St::Pending && !mods[i].files {
        return false;
    }
    mods[i].requires.iter().all(|r| mods.iter().position(|o| o.id == *r).is_some_and(|d| can_start(mods, d, seen)))
}

// ---- the launcher's and kilnctl's view of a profile ----

fn side_of(game_dir: &Path) -> Side {
    if game_dir.join(crate::game::SERVER_EXE).is_file() { Side::Server } else { Side::Client }
}

fn kiln_version_of(game_dir: &Path) -> String {
    crate::install::read_receipt(game_dir)
        .ok()
        .flatten()
        .map(|r| r.runtime.version)
        .filter(|v| !v.is_empty())
        .unwrap_or_else(|| crate::version().to_string())
}

/// The native mods a compat `disable` rule switches off in the profile before the loader reads it (compat.cpp
/// apply_early). `mods`: the profile's mods, for the rules' `when`.
fn compat_off(game_dir: &Path, config_dir: &Path, mods: &[(ModKind, String, bool)]) -> BTreeSet<String> {
    let (rules, _) = compat::load_rules(&[
        (game_dir.join(compat::SHIPPED_RULES), RuleSource::Kiln),
        (config_dir.join(compat::RULES_FILE), RuleSource::User),
    ]);
    let disables: Vec<_> = rules.iter().filter(|r| r.rule.action == RuleAction::Disable).collect();
    if disables.is_empty() {
        return BTreeSet::new();
    }
    let mut facts = Facts { engines: vec!["kiln".into()], ..Facts::default() };
    for (k, id, _) in mods.iter().filter(|(_, _, on)| *on) {
        if k.is_engine() {
            facts.engines.push(compat::kind_engine(*k).into());
        }
        facts.mods.push(format!("{}:{id}", compat::kind_engine(*k)));
    }
    facts.modules.extend(crate::engines::scan_proxies(game_dir).iter().map(|s| s.name.to_ascii_lowercase()));
    if let Ok(ini) = crate::chain::read(game_dir) {
        facts.modules.extend(
            ini.chain.iter().chain(&ini.profile).filter(|e| e.status == crate::chain::EntryStatus::Ok)
                .map(|e| compat::file_name(&e.path).to_ascii_lowercase()),
        );
    }
    disables
        .iter()
        .filter(|r| r.rule.when.iter().all(|m| facts.holds(m)))
        .filter_map(|r| match &r.rule.subject {
            Some(Matcher::Mod(target)) => compat::canon_mod(target).strip_prefix("kiln:").map(str::to_string),
            _ => None,
        })
        .collect()
}

/// Kiln's drop-in folder `kiln/native`, as native_mods.cpp discover() lists it.
fn dropins(game_dir: &Path) -> Vec<Candidate> {
    let Ok(rd) = std::fs::read_dir(game_dir.join(crate::paths::game::DROPIN_NATIVE)) else { return Vec::new() };
    let mut dirs: Vec<PathBuf> =
        rd.flatten().map(|e| e.path()).filter(|p| p.is_dir() && p.join(manifest::NATIVE_MANIFEST).is_file()).collect();
    dirs.sort();
    dirs.iter()
        .map(|dir| {
            let mut c = Candidate::read(dir, "");
            c.dropin = true;
            c.switched_off_file = dir.join(".disabled").exists();
            c
        })
        .collect()
}

/// The game folder and profile the choice is made for.
struct Ask<'a> {
    game_dir: &'a Path,
    config_dir: &'a Path,
    profile_mods: &'a [(ModKind, String, bool)],
}

fn host_of(ask: &Ask<'_>, candidates: Vec<Candidate>, engine: &str) -> Option<SelectedHost> {
    // no mod declares it: nothing else is read (this runs every few seconds for the Engines page)
    if !is_supported_engine(engine) || !candidates.iter().any(|c| c.hosts.iter().any(|h| h == engine)) {
        return None;
    }
    let side = side_of(ask.game_dir);
    let side_name = if side == Side::Server { "server" } else { "client" };
    let policy = std::fs::read_to_string(ask.game_dir.join(crate::paths::game::KILN).join("kiln.json"))
        .map(|text| config::native_policy(&text, side_name))
        .unwrap_or_default();
    let start = Start {
        side,
        kiln: kiln_version_of(ask.game_dir),
        // "verified-only" refuses nothing here: a start of an unverified build that runs mods at all allows them
        // (boot.cpp, allow_unverified_session), as crate::sfi_plan::native_permission also has it
        refused: policy == NativePolicy::Never,
        user: config::native_switches(ask.config_dir).into_iter().filter_map(|(id, sw)| Some((id, sw.enabled?))).collect(),
        compat_off: compat_off(ask.game_dir, ask.config_dir, ask.profile_mods),
    };
    choose(candidates, &start, engine)
}

/// The host of `engine`'s mods once `profile` is activated in `game_dir`.
pub fn host_for_profile(dirs: &DataDirs, profile: &Profile, game_dir: &Path, engine: &str) -> Option<SelectedHost> {
    let mut candidates = Vec::new();
    for m in &profile.mods.native {
        let r = crate::library::LibraryRef { kind: ModKind::Native, id: m.id.clone(), version: m.version.clone(), hash: m.hash.clone() };
        let Ok(dir) = crate::library::path_of(dirs, &r) else { continue };
        let mut c = Candidate::read(&dir, &m.id);
        c.entry = Some((m.id.clone(), m.enabled));
        // activation writes every enabled phase dllmain mod into chain.ini [profile], the late ones into [late] too
        if m.enabled && c.files {
            c.proxied = if profile.late.contains(&m.id) { (0, c.dlls.len()) } else { (c.dlls.len(), 0) };
        }
        candidates.push(c);
    }
    if match profile.dropins_file() {
        Dropins::All(all) => all,
        Dropins::Kinds(kinds) => kinds.contains(&ModKind::Native),
    } {
        candidates.extend(dropins(game_dir));
    }
    let mods: Vec<_> = ModKind::ALL.into_iter().flat_map(|k| profile.mods.list(k).iter().map(move |m| (k, m.id.clone(), m.enabled))).collect();
    let config_dir = dirs.profile(&profile.id).join("config");
    host_of(&Ask { game_dir, config_dir: &config_dir, profile_mods: &mods }, candidates, engine)
}

/// The host of `engine`'s mods under the game's own `kiln/profile.json`.
pub fn host_for_profile_file(profile: &ProfileFile, game_dir: &Path, engine: &str) -> Option<SelectedHost> {
    host_for_view(&ProfileView::of_file(profile).with_file_sources(profile, game_dir), game_dir, engine)
}

/// The host of `engine`'s mods for a [`ProfileView`] with its sources (`with_library` or `with_file_sources`).
pub fn host_for_view(view: &ProfileView, game_dir: &Path, engine: &str) -> Option<SelectedHost> {
    let (mut chain_profile, mut chain_late) = (Vec::new(), Vec::new());
    if !view.from_profile && let Ok(ini) = crate::chain::read(game_dir) {
        let paths = |list: &[crate::chain::ChainEntry]| -> Vec<PathBuf> {
            list.iter().filter(|e| e.status == crate::chain::EntryStatus::Ok).filter_map(|e| host_path_from_game_path(&e.path, game_dir)).collect()
        };
        (chain_profile, chain_late) = (paths(&ini.profile), paths(&ini.late));
    }
    let same = |a: &Path, b: &Path| {
        let canon = |p: &Path| p.canonicalize().unwrap_or_else(|_| p.to_path_buf()).to_string_lossy().to_ascii_lowercase();
        canon(a) == canon(b)
    };
    let mut candidates = Vec::new();
    for (_, id, enabled) in view.mods.iter().filter(|(k, _, _)| *k == ModKind::Native) {
        let Some(dir) = view.sources.iter().find(|(k, i, _)| *k == ModKind::Native && i == id).map(|(_, _, p)| p.as_path()) else { continue };
        let mut c = Candidate::read(dir, id);
        c.entry = Some((id.clone(), *enabled));
        if view.from_profile {
            if *enabled && c.files {
                c.proxied = (c.dlls.len(), 0);
            }
        } else {
            for rel in &c.dlls {
                let dll = dll_path(dir, rel);
                if chain_late.iter().any(|p| same(p, &dll)) {
                    c.proxied.1 += 1;
                } else if chain_profile.iter().any(|p| same(p, &dll)) {
                    c.proxied.0 += 1;
                }
            }
        }
        candidates.push(c);
    }
    if view.dropins_native {
        candidates.extend(dropins(game_dir));
    }
    let config_dir = view.config_dir.clone().unwrap_or_else(|| game_dir.join(crate::paths::game::KILN).join("config"));
    host_of(&Ask { game_dir, config_dir: &config_dir, profile_mods: &view.mods }, candidates, engine)
}

/// A path of `kiln/profile.json` or chain.ini on this system: a `Z:` path, one relative to `<game>/kiln`, or a host path.
pub(crate) fn host_path_from_game_path(p: &str, game_dir: &Path) -> Option<PathBuf> {
    let p = p.trim();
    if p.is_empty() {
        return None;
    }
    crate::winpath::z_to_unix(p).or_else(|| {
        let h = PathBuf::from(p);
        if h.is_absolute() {
            Some(h)
        } else if crate::winpath::is_absolute_game_path(p) {
            None
        } else {
            Some(p.split(['\\', '/']).filter(|c| !c.is_empty()).fold(game_dir.join(crate::paths::game::KILN), |d, c| {
                if c == ".." { d.parent().map(Path::to_path_buf).unwrap_or(d) } else { d.join(c) }
            }))
        }
    })
}

// ---- Reading native host metadata from kiln/state/greeneye.json ----

/// Native-host information read from `kiln/state/greeneye.json`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct StateHost {
    pub id: String,
    pub name: String,
    pub failed: bool,
    pub stepped_aside: bool,
}

/// Extracts native-host metadata from an engine state JSON (`kiln/state/greeneye.json`).
/// Returns `None` for an ordinary `kiln-greeneye` run (running, idle, or stepped aside for Greeneye's own loader).
pub fn state_host(st: &serde_json::Value) -> Option<StateHost> {
    let obj = st.as_object()?;
    let hosted_by = obj.get("hostedBy").and_then(|v| v.as_object());
    let hb_id = hosted_by.and_then(|h| h.get("id")).and_then(|v| v.as_str()).filter(|s| !s.is_empty());
    let hb_name = hosted_by.and_then(|h| h.get("name")).and_then(|v| v.as_str()).filter(|s| !s.is_empty());
    let plugin = obj.get("plugin").and_then(|v| v.as_str()).filter(|s| !s.is_empty());
    let custom_plugin = plugin.filter(|p| *p != "kiln-greeneye");
    let host_name = obj.get("hostName").and_then(|v| v.as_str()).filter(|s| !s.is_empty());
    let failed = obj.get("hostFailed").and_then(|v| v.as_bool()).unwrap_or(false);
    let stepped_aside = obj.get("steppedAside").and_then(|v| v.as_bool()).unwrap_or(false);
    let id = hb_id.or(custom_plugin)?;
    let name = host_name.or(hb_name).unwrap_or(id);
    Some(StateHost {
        id: id.to_string(),
        name: name.to_string(),
        failed,
        stepped_aside,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture_path() -> PathBuf {
        PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("../../schema/fixtures/native-hosts/cases.json")
    }

    /// A case of the shared fixture as files: the game folder, the Library folders, the drop-ins, chain.ini, the
    /// profile's config folder and `kiln/profile.json`.
    fn materialize(root: &Path, c: &serde_json::Value) -> (PathBuf, ProfileFile) {
        let put = |path: PathBuf, bytes: &[u8]| {
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, bytes).unwrap();
        };
        let (game, config) = (root.join("game"), root.join("config"));
        let side = c["side"].as_str().unwrap_or("client");
        let exe = game.join(if side == "server" { crate::game::SERVER_EXE } else { crate::game::CLIENT_EXE });
        put(exe.clone(), c["name"].as_str().unwrap().as_bytes());
        put(game.join(crate::paths::game::RECEIPT), serde_json::json!({
            "format": 1, "installId": "fixture", "installed": "2026-01-01T00:00:00Z", "side": side, "files": [],
            "runtime": { "version": c["kilnVersion"].as_str().unwrap_or("1.0.0") },
        }).to_string().as_bytes());
        put(game.join("kiln/kiln.json"), serde_json::json!({ "native": { "policy": c["policy"].as_str().unwrap_or("always") } }).to_string().as_bytes());

        let mut entries = Vec::new();
        let (mut chain, mut late) = (String::from("[profile]\n"), String::from("[late]\n"));
        for item in c["mods"].as_array().unwrap() {
            let dropin = item["source"].as_str() == Some("dropin");
            let folder = item["folderName"].as_str().unwrap();
            let dir = if dropin { game.join("kiln/native").join(folder) } else { root.join("lib").join(folder) };
            let manifest = &item["manifest"];
            put(dir.join("native.json"), manifest.to_string().as_bytes());
            let enabled = item["profileEnabled"].as_bool().unwrap_or(true);
            let proxied = manifest["phase"].as_str() == Some("dllmain") && item["proxyLoaded"].as_bool().unwrap_or(!dropin && enabled);
            for dll in manifest["dlls"].as_array().into_iter().flatten().filter_map(|d| d.as_str()) {
                if item["dllsPresent"].as_bool().unwrap_or(true) {
                    put(dir.join(dll), b"MZ");
                }
                if proxied {
                    // as activation writes it: a Z: path under Wine and Proton, the path itself on Windows
                    let drive = if cfg!(windows) { "" } else { "Z:" };
                    let line = format!("{drive}{}\n", dir.join(dll).display());
                    chain.push_str(&line);
                    if item["lateDeferred"].as_bool().unwrap_or(false) {
                        late.push_str(&line);
                    }
                }
            }
            if item["hasDisabledFile"].as_bool().unwrap_or(false) {
                put(dir.join(".disabled"), b"");
            }
            if !dropin {
                entries.push(serde_json::json!({ "id": item["profileId"].as_str().unwrap(), "path": dir, "enabled": enabled }));
            }
        }
        put(game.join(crate::paths::game::CHAIN), format!("{chain}{late}").as_bytes());

        let user: serde_json::Map<String, serde_json::Value> = c["userState"].as_object().into_iter().flatten()
            .map(|(id, on)| (id.clone(), serde_json::json!({ "enabled": on })))
            .collect();
        put(config.join(crate::config::NATIVE_STATE), serde_json::json!({ "format": 1, "mods": user }).to_string().as_bytes());
        let rules: Vec<_> = c["compatDisabled"].as_array().into_iter().flatten().filter_map(|v| v.as_str())
            .map(|id| serde_json::json!({ "id": format!("fixture.{id}"), "when": [{ "engine": "kiln" }], "action": "disable",
                                          "subject": { "mod": format!("native:{id}") }, "message": "fixture" }))
            .collect();
        put(config.join(compat::RULES_FILE), serde_json::json!({ "format": 1, "rules": rules }).to_string().as_bytes());

        let profile: ProfileFile = serde_json::from_value(serde_json::json!({
            "format": 1, "id": "fixture", "generation": 1, "configDir": config, "dropins": true, "mods": { "native": entries },
        })).expect("fixture profile.json");
        (game, profile)
    }

    /// The launcher gives the loader's answer for every case both are held to, read from files as the game has them.
    #[test]
    fn shared_fixture_matches_core_rules() {
        let bytes = std::fs::read(fixture_path()).expect("read shared native-hosts fixture");
        let doc: serde_json::Value = serde_json::from_slice(&bytes).expect("parse fixture json");
        let cases = doc["cases"].as_array().expect("cases array");
        assert!(cases.len() >= 30, "expected comprehensive fixture cases");

        let mut wrong = Vec::new();
        for c in cases {
            let name = c["name"].as_str().unwrap();
            let t = crate::library::TempDir::new(&std::env::temp_dir(), "native-hosts-fixture").unwrap();
            let (game, profile) = materialize(t.path(), c);
            let got = host_for_profile_file(&profile, &game, "greeneye").map(|h| {
                let phase = serde_json::to_value(h.phase).unwrap();
                (h.id, h.name, phase.as_str().unwrap().to_string())
            });
            let want = c["expectHost"].as_object().map(|w| {
                let field = |k: &str| w.get(k).and_then(|v| v.as_str()).map(str::to_string);
                (field("id").expect("expectHost.id"), field("name"), field("phase"))
            });
            let same = match (&got, &want) {
                (None, None) => true,
                (Some((id, name, phase)), Some((wid, wname, wphase))) => {
                    id == wid && wname.as_ref().is_none_or(|n| n == name) && wphase.as_ref().is_none_or(|p| p == phase)
                }
                _ => false,
            };
            if !same {
                wrong.push(format!("{name}: expected {want:?}, got {got:?}"));
            }
        }
        assert!(wrong.is_empty(), "{wrong:#?}");
    }

    #[test]
    fn state_host_parses_running_aside_and_failed_states() {
        assert!(state_host(&serde_json::json!({"plugin": "kiln-greeneye", "status": "running"})).is_none());
        assert!(state_host(&serde_json::json!({"plugin": "kiln-greeneye", "steppedAside": true, "steppedAsideReason": "Greeneye Loader runs"})).is_none());

        let running = state_host(&serde_json::json!({"plugin": "my-host", "hostName": "My Host", "status": "running"})).unwrap();
        assert_eq!(running, StateHost { id: "my-host".into(), name: "My Host".into(), failed: false, stepped_aside: false });

        let aside = state_host(&serde_json::json!({
            "plugin": "kiln-greeneye",
            "steppedAside": true,
            "hostedBy": {"id": "my-host", "name": "My Host"}
        })).unwrap();
        assert_eq!(aside, StateHost { id: "my-host".into(), name: "My Host".into(), failed: false, stepped_aside: true });

        let failed = state_host(&serde_json::json!({
            "plugin": "my-host",
            "hostFailed": true,
            "hostedBy": {"id": "my-host", "name": "My Host"},
            "status": "failed"
        })).unwrap();
        assert_eq!(failed, StateHost { id: "my-host".into(), name: "My Host".into(), failed: true, stepped_aside: false });
    }

    fn import_native_host(dirs: &DataDirs, root: &Path, id: &str, name: &str, hosts: &[&str]) -> crate::profile::ProfileMod {
        let src = root.join(format!("src-native-{id}"));
        std::fs::create_dir_all(&src).unwrap();
        let hosts_json = serde_json::to_string(hosts).unwrap();
        std::fs::write(
            src.join("native.json"),
            format!(r#"{{"format":1,"id":"{id}","name":"{name}","version":"1.0.0","side":"both","dlls":["{id}.dll"],"phase":"boot","hosts":{hosts_json}}}"#),
        )
        .unwrap();
        std::fs::write(src.join(format!("{id}.dll")), crate::pe::build_test_dll(&[], b"native-host")).unwrap();
        let r = crate::library::import(dirs, &[src], &mut crate::task::NoProgress).unwrap();
        let item = r.imported.iter().chain(&r.existing).find(|x| x.kind == ModKind::Native && x.id == id).cloned().unwrap();
        crate::profile::ProfileMod { id: item.id, version: item.version, hash: item.hash, enabled: true }
    }

    fn import_greeneye_mod(dirs: &DataDirs, root: &Path, id: &str) -> crate::profile::ProfileMod {
        let src = root.join(format!("src-ge-{id}"));
        std::fs::create_dir_all(&src).unwrap();
        std::fs::write(
            src.join("mod.json"),
            format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","dll":"{id}.dll","side":"client","api":2}}"#),
        )
        .unwrap();
        std::fs::write(src.join(format!("{id}.dll")), crate::pe::build_test_dll(&["GreeneyeModStart"], id.as_bytes())).unwrap();
        let r = crate::library::import(dirs, &[src], &mut crate::task::NoProgress).unwrap();
        let item = r.imported.iter().chain(&r.existing).find(|x| x.kind == ModKind::Greeneye && x.id == id).cloned().unwrap();
        crate::profile::ProfileMod { id: item.id, version: item.version, hash: item.hash, enabled: true }
    }

    #[test]
    fn native_host_suppresses_greeneye_copies_removes_existing_and_restores_when_off() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "native-host-place").unwrap();
        let dirs = DataDirs::at(tmp.path().join("data"));
        let game = tmp.path().join("game");
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();

        let ge = import_greeneye_mod(&dirs, tmp.path(), "map-mod");
        let host = import_native_host(&dirs, tmp.path(), "ge-host", "Sample Host", &["greeneye"]);

        // 1. Without host: Kiln places <game>/greeneye/map-mod/.
        let mut p = crate::profile::create(&dirs, "p", None).unwrap();
        p.mods.greeneye.push(ge.clone());
        let rep1 = crate::engine_mods::place(&dirs, &p, &game).unwrap();
        assert!(rep1.placed.iter().any(|s| s == "greeneye:map-mod"), "placed without host: {rep1:?}");
        assert!(game.join("greeneye/map-mod/map-mod.dll").is_file());
        // Simulate player-written settings in the placed folder.
        std::fs::write(game.join("greeneye/map-mod/user.ini"), "zoom=2\n").unwrap();

        // 2. Enable native host: existing Kiln copy is removed, player settings kept, no new copy placed.
        p.mods.native.push(host.clone());
        let rep2 = crate::engine_mods::place(&dirs, &p, &game).unwrap();
        assert!(rep2.removed.iter().any(|s| s == "greeneye:map-mod"), "removed when hosted: {rep2:?}");
        assert!(!game.join("greeneye/map-mod").exists(), "greeneye copy removed while hosted");
        assert!(game.join("kiln/kept-mod-files/greeneye/map-mod/user.ini").is_file(), "player settings preserved");

        // 3. Switch native host off: next activation restores the copy AND the kept settings.
        p.mods.native[0].enabled = false;
        let rep3 = crate::engine_mods::place(&dirs, &p, &game).unwrap();
        assert!(rep3.placed.iter().any(|s| s == "greeneye:map-mod"), "restored after host off: {rep3:?}");
        assert!(game.join("greeneye/map-mod/map-mod.dll").is_file());
        assert_eq!(std::fs::read_to_string(game.join("greeneye/map-mod/user.ini")).unwrap(), "zoom=2\n");
    }

    #[test]
    fn native_host_suppresses_own_loader_note_prerequisite_and_doctor_warning() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "native-host-notes").unwrap();
        let dirs = DataDirs::at(tmp.path().join("data"));
        let game = tmp.path().join("game");
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
        // Greeneye's own loader next to the game.
        std::fs::write(
            game.join("dbgcore.dll"),
            crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"Greeneye-Loader-"),
        )
        .unwrap();
        // Install receipt with greeneye part turned off.
        let receipt = serde_json::json!({
            "format": 1,
            "installed": "2026-12-24T00:00:00Z",
            "runtime": {"version": "1.0.0", "built": "2026-12-24T00:00:00Z", "sha256": "0".repeat(64)},
            "parts": {"greeneye": false},
            "files": []
        });
        std::fs::write(game.join("kiln/.install.json"), serde_json::to_vec(&receipt).unwrap()).unwrap();

        let ge = import_greeneye_mod(&dirs, tmp.path(), "map-mod");
        let host = import_native_host(&dirs, tmp.path(), "ge-host", "Sample Host", &["greeneye"]);
        let host_dir = crate::library::path_of(&dirs, &crate::library::LibraryRef {
            kind: ModKind::Native, id: host.id.clone(), version: host.version.clone(), hash: host.hash.clone(),
        }).unwrap();
        let ge_dir = crate::library::path_of(&dirs, &crate::library::LibraryRef {
            kind: ModKind::Greeneye, id: ge.id.clone(), version: ge.version.clone(), hash: ge.hash.clone(),
        }).unwrap();

        // Active profile.json with host enabled.
        let pf = serde_json::json!({
            "format": 1,
            "id": "p",
            "generation": 1,
            "configDir": game.join("kiln/config").display().to_string(),
            "dataDir": game.join("kiln/data").display().to_string(),
            "dropins": false,
            "mods": {
                "native": [{"id": "ge-host", "path": host_dir.display().to_string(), "enabled": true}],
                "greeneye": [{"id": "map-mod", "path": ge_dir.display().to_string(), "enabled": true}]
            }
        });
        std::fs::write(game.join("kiln/profile.json"), serde_json::to_vec(&pf).unwrap()).unwrap();

        // own_loaders::notes suppresses Greeneye own-loader note while hosted (even though find() still sees dbgcore.dll).
        let profile_file = crate::profile::read_game_profile(&game).unwrap().unwrap();
        let view = ProfileView::of_file(&profile_file).with_file_sources(&profile_file, &game);
        let loaders = crate::own_loaders::find(&game, Some(&view));
        assert!(loaders.iter().any(|l| l.kind == ModKind::Greeneye), "find() still detects dbgcore.dll (no policy)");
        let notes = crate::own_loaders::notes(&game, &loaders, Some(&view));
        assert!(!notes.iter().any(|n| n.loader.kind == ModKind::Greeneye), "no own-loader note for Greeneye while hosted");

        // engine_mods::status uses host id, suppresses prerequisite and own_loader.
        let statuses = crate::engine_mods::status(&game);
        let ge_st = statuses.iter().find(|s| s.kind == ModKind::Greeneye).unwrap();
        assert_eq!(ge_st.plugin, "ge-host");
        assert!(ge_st.prerequisite.is_none(), "prerequisite suppressed while hosted");
        assert!(ge_st.own_loader.is_none(), "own_loader note suppressed while hosted");

        // Custom greeneye.json written by the host mod is read verbatim.
        std::fs::write(
            game.join("kiln/state/greeneye.json"),
            r#"{"format":1,"plugin":"ge-host","hostName":"Sample Host","status":"running","started":1,"failed":0,"steppedAside":false,"mods":[{"id":"map-mod","status":"started"}]}"#,
        )
        .unwrap();
        let statuses2 = crate::engine_mods::status(&game);
        let ge_st2 = statuses2.iter().find(|s| s.kind == ModKind::Greeneye).unwrap();
        assert_eq!(ge_st2.plugin, "ge-host");
        assert!(ge_st2.prerequisite.is_none());

        // Host switched off since that start: Kiln's own Greeneye part runs the next one, and it is off.
        let mut off = pf.clone();
        off["mods"]["native"][0]["enabled"] = serde_json::json!(false);
        std::fs::write(game.join("kiln/profile.json"), serde_json::to_vec(&off).unwrap()).unwrap();
        let statuses3 = crate::engine_mods::status(&game);
        let ge_st3 = statuses3.iter().find(|s| s.kind == ModKind::Greeneye).unwrap();
        assert!(ge_st3.prerequisite.is_some(), "the last start's host does not hide that the part is off now");
    }

    /// Windows and Wine do not mind the case of a DLL's name; a Linux disk does.
    #[test]
    fn a_dll_named_in_another_case_still_hosts() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "native-host-case").unwrap();
        let dir = tmp.path().join("ge-host");
        std::fs::create_dir_all(dir.join("Bin")).unwrap();
        std::fs::write(dir.join("Bin/Ge-Host.dll"), b"MZ").unwrap();
        std::fs::write(
            dir.join("native.json"),
            r#"{"format":1,"id":"ge-host","version":"1.0.0","dlls":["bin/ge-host.dll"],"hosts":["greeneye"]}"#,
        )
        .unwrap();
        assert!(Candidate::read(&dir, "ge-host").files);
    }

    #[test]
    fn report_and_start_failures_handle_hosted_and_failed_host_states() {
        let tmp = crate::library::TempDir::new(&std::env::temp_dir(), "native-host-report").unwrap();
        let game = tmp.path().join("game");
        std::fs::create_dir_all(game.join("kiln/state")).unwrap();
        std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();

        // Case 1: kiln-greeneye stepped aside for native host -> Info finding (NOT own-loader Problem).
        std::fs::write(
            game.join("kiln/state/greeneye.json"),
            r#"{"format":1,"plugin":"kiln-greeneye","pid":42,"status":"stepped aside","steppedAside":true,"steppedAsideReason":"Sample Host hosts the Greeneye mods","hostedBy":{"id":"ge-host","name":"Sample Host"},"mods":[{"id":"map-mod","status":"stepped aside","reason":"stepped aside: Sample Host hosts the Greeneye mods"}]}"#,
        )
        .unwrap();
        let input = crate::report::ReportInput {
            game_dir: Some(game.clone()),
            tool: "test".into(),
            roots: Some(Vec::new()),
            ..Default::default()
        };
        let rep1 = crate::report::build(&input);
        assert!(rep1.findings.iter().any(|f| f.id == "engine-host" && f.level == crate::report::Level::Info && f.text.contains("Sample Host")),
            "expected Info engine-host finding, got {:?}", rep1.findings);
        assert!(!rep1.findings.iter().any(|f| f.id == "own-loader"), "must not emit own-loader for native host: {:?}", rep1.findings);

        // Case 2: native host failed -> Problem engine-host-failed + start_failures names the host.
        let failed_json = serde_json::json!({
            "format": 1,
            "plugin": "ge-host",
            "hostName": "Sample Host",
            "hostedBy": {"id": "ge-host", "name": "Sample Host"},
            "pid": 42,
            "status": "failed",
            "hostFailed": true,
            "steppedAside": false,
            "reason": "Sample Host was to host them and failed: init returned 1",
            "mods": [{"id": "map-mod", "name": "Map Mod", "status": "failed", "reason": "Sample Host was to host them and failed: init returned 1"}]
        });
        std::fs::write(game.join("kiln/state/greeneye.json"), serde_json::to_vec(&failed_json).unwrap()).unwrap();
        let rep2 = crate::report::build(&input);
        assert!(rep2.findings.iter().any(|f| f.id == "engine-host-failed" && f.level == crate::report::Level::Problem && f.text.contains("Sample Host was to host them and failed")),
            "expected Problem engine-host-failed finding, got {:?}", rep2.findings);

        let sf = crate::start_failures::collect(None, None, None, &[(ModKind::Greeneye, &failed_json)], None);
        assert_eq!(sf.len(), 1);
        assert_eq!(sf[0].id, "map-mod");
        assert_eq!(sf[0].source_name, "Sample Host");
        assert!(sf[0].reason.as_deref().unwrap_or("").contains("Sample Host was to host them and failed"));

        // Case 3: host failed with empty mods list still emits a host failure when native.json didn't emit it.
        let empty_failed = serde_json::json!({
            "format": 1,
            "plugin": "ge-host",
            "hostName": "Sample Host",
            "hostedBy": {"id": "ge-host", "name": "Sample Host"},
            "pid": 42,
            "status": "failed",
            "hostFailed": true,
            "reason": "Sample Host was to host them and failed: returned UNSUPPORTED",
            "mods": []
        });
        let sf2 = crate::start_failures::collect(None, None, None, &[(ModKind::Greeneye, &empty_failed)], None);
        assert_eq!(sf2.len(), 1);
        assert_eq!(sf2[0].id, "ge-host");
        assert_eq!(sf2[0].source_name, "Sample Host");
    }
}
