//! Kiln's usage counts (docs/kiln/launcher/app.md, "What the launcher sends"): after a game, which of Kiln's own hooks,
//! game functions and registries are in the loaded mods' code, and how many of those mods have each (1, 2, or 3 and
//! more). It says nothing about what ran. Events, API areas and the number of other names are read here too but are not
//! part of what leaves ([`WIDER`]).
//!
//! Read, after the game has ended: `kiln/state/mods.json` for the mods that were loaded; what each of their DLLs refers
//! to (metadata only, [`clr`]); `kiln/state/registry.json` for the registries they added or changed something in; and
//! `kiln/state/hooks.json` for native mods' hooks only.
//!
//! **Only names of Kiln's own list leave this module** (names.json, made by tools/launcher/usage_names.py), written as
//! that list writes them. Any other name is dropped: [`Counts`] holds listed names and numbers, so no mod's id, name,
//! version or file can reach the message. Nothing here reaches the network; the launcher sends (launcher/src-tauri usage_counts).

mod clr;
#[cfg(test)]
mod tests;

#[doc(hidden)]
pub use clr::build_test_assembly;

use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::{BTreeMap, BTreeSet};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime};

/// Whether a message also holds the events, the API areas and how many names of each kind were not on Kiln's list.
///
/// **Off, and it stays off until three things are done:** the text players were given (Kiln's privacy page, "Which Kiln
/// features are used") names them and that longer text is approved and published, `settings.usage` says so in every
/// language (launcher/src/i18n), and docs/kiln/launcher/app.md does. Until then a message holds the hooks, the game
/// functions, the registries and the Kiln version, and nothing else (test
/// `the_shipped_message_holds_what_players_were_told_and_nothing_else`).
const WIDER: bool = false;

/// The largest message the receiving side takes.
pub const MESSAGE_MAX: usize = 64 * 1024;

/// A DLL larger than this is not read, nor anything once a session's DLLs came to [`DLL_TOTAL`]. A native DLL costs its
/// first [`HEAD`] bytes.
const DLL_MAX: u64 = 32 << 20;
const DLL_TOTAL: u64 = 512 << 20;
/// Where a PE image's headers are: what is looked at before the rest of a DLL is read.
const HEAD: u64 = 4096;
/// A summary that takes longer is given up, and nothing is sent: a slow or enormous mod folder.
const TIME: Duration = Duration::from_secs(30);
/// Per mod: the DLLs read, the folder entries looked at, and how many folders deep.
const DLLS_PER_MOD: usize = 64;
const FOLDER_ENTRIES: usize = 4096;
/// The names of a `.kiln` package looked at (its pictures and sounds are in there too).
const PACKAGE_ENTRIES: usize = 65_536;
const FOLDER_DEPTH: usize = 3;
const MODS_MAX: usize = 1000;
const MODS_JSON_MAX: u64 = 8 << 20;
const REGISTRY_MAX: u64 = 8 << 20;
/// A file system's coarse write times ([`written_between`]).
const SLACK: Duration = Duration::from_secs(2);

#[derive(Debug, Clone, Copy)]
enum Kind {
    Hooks,
    GameFunctions,
    Registries,
    Events,
    Api,
}

impl Kind {
    const ALL: [Kind; 5] = [Kind::Hooks, Kind::GameFunctions, Kind::Registries, Kind::Events, Kind::Api];

    /// Part of every message; the others only with [`WIDER`].
    fn told(self) -> bool {
        matches!(self, Kind::Hooks | Kind::GameFunctions | Kind::Registries)
    }

    /// The message's key.
    fn key(self) -> &'static str {
        match self {
            Kind::Hooks => "hooks",
            Kind::GameFunctions => "gameFunctions",
            Kind::Registries => "registries",
            Kind::Events => "events",
            Kind::Api => "api",
        }
    }
}

/// names.json: Kiln's own names, the only ones a message holds.
pub struct Names {
    lists: [BTreeSet<String>; 5],
    /// A hook as a typed class of Kiln.Sigs spells it ([`folded`]) -> the symbol.
    typed_hooks: BTreeMap<String, String>,
    /// A game function id in lower case -> the id.
    functions: BTreeMap<String, String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NamesFile {
    v: u32,
    hooks: Vec<String>,
    game_functions: Vec<String>,
    registries: Vec<String>,
    events: Vec<String>,
    api: Vec<String>,
}

/// A name as a C# identifier and a sigdb one both fold: `CreatureFlight/Body` and `creature-flight/Body` are one.
fn folded(name: &str) -> String {
    name.chars().filter(|c| !matches!(c, '-' | '_')).flat_map(char::to_lowercase).collect()
}

impl Names {
    pub fn parse(json: &str) -> Result<Names> {
        let f: NamesFile = serde_json::from_str(json)?;
        if f.v != 1 {
            return Err(Error::new(ErrorCode::Schema, "names.json: an unknown format"));
        }
        let typed_hooks = f.hooks.iter().map(|h| (folded(h), h.clone())).collect();
        let functions = f.game_functions.iter().map(|g| (g.to_lowercase(), g.clone())).collect();
        let lists = [f.hooks, f.game_functions, f.registries, f.events, f.api].map(|l| l.into_iter().collect());
        Ok(Names { lists, typed_hooks, functions })
    }

    fn listed<'a>(&'a self, kind: Kind, name: &str) -> Option<&'a str> {
        self.lists[kind as usize].get(name).map(String::as_str)
    }
}

/// What one message says: listed names with the number of mods that name each (at most 3), and with [`WIDER`] per kind
/// how many different names were not on the list.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
pub struct Counts {
    pub used: BTreeMap<&'static str, BTreeMap<String, u8>>,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    pub other: BTreeMap<&'static str, u32>,
}

#[derive(Default)]
struct Tally {
    /// kind -> listed name -> the mods that name it.
    used: [BTreeMap<String, BTreeSet<String>>; 5],
    /// kind -> names outside the list: only their number leaves ([`Tally::counts`]).
    other: [BTreeSet<String>; 5],
    /// A mod was loaded.
    any: bool,
    /// [`WIDER`].
    wider: bool,
}

impl Tally {
    fn name(&mut self, kind: Kind, listed: Option<&str>, mod_id: &str, raw: &str) {
        // what the message does not hold is not gathered either
        if !self.wider && (!kind.told() || listed.is_none()) {
            return;
        }
        match listed {
            Some(n) => {
                self.used[kind as usize].entry(n.to_string()).or_default().insert(mod_id.to_string());
            }
            None => {
                self.other[kind as usize].insert(raw.to_string());
            }
        }
    }

    fn counts(self) -> Counts {
        let mut out = Counts::default();
        for (kind, (used, other)) in Kind::ALL.into_iter().zip(self.used.into_iter().zip(self.other)) {
            if !used.is_empty() {
                out.used.insert(kind.key(), used.into_iter().map(|(name, mods)| (name, mods.len().min(3) as u8)).collect());
            }
            if !other.is_empty() {
                out.other.insert(kind.key(), other.len() as u32);
            }
        }
        out
    }
}

/// One game session to sum up: the game folder, how a path as the game names it is read on this computer, and which of
/// the game's state files are this session's ([`written_between`]).
pub struct Session<'a> {
    pub game_dir: &'a Path,
    pub to_host: &'a dyn Fn(&str) -> Option<PathBuf>,
    pub fresh: &'a dyn Fn(&Path) -> bool,
}

/// [`Session::fresh`] for a session that ran from `from` to `to`: the file was last written in between.
pub fn written_between(from: SystemTime, to: SystemTime) -> impl Fn(&Path) -> bool {
    move |path| std::fs::metadata(path).and_then(|m| m.modified()).is_ok_and(|t| t + SLACK >= from && t <= to + SLACK)
}

/// What the session's loaded mods use; None when no mod was loaded, or reading them took over [`TIME`]: then there is
/// nothing to send.
pub fn summarize(names: &Names, session: &Session) -> Option<Counts> {
    summary(names, session, WIDER)
}

fn summary(names: &Names, session: &Session, wider: bool) -> Option<Counts> {
    let mut tally = Tally { wider, ..Default::default() };
    from_mods(names, session, &mut tally, Instant::now() + TIME)?;
    from_registry(names, session, &mut tally);
    from_hooks(names, session, &mut tally);
    tally.any.then(|| tally.counts())
}

/// The message for Kiln version `kiln`; None when it would be over [`MESSAGE_MAX`].
pub fn message(kiln: &str, counts: &Counts) -> Option<Vec<u8>> {
    #[derive(Serialize)]
    struct Message<'a> {
        v: u32,
        kiln: &'a str,
        #[serde(flatten)]
        counts: &'a Counts,
    }
    let bytes = serde_json::to_vec(&Message { v: 1, kiln, counts }).ok()?;
    (bytes.len() <= MESSAGE_MAX).then_some(bytes)
}

/// Kiln's assemblies under managed/ that are no API area (names.json's `api`): the host and the build's tools
/// (tools/launcher/test_usage_names.py keeps the list complete).
const NOT_AREAS: &[&str] = &[
    "Kiln.Analyzers",
    "Kiln.Analyzers.CodeFixes",
    "Kiln.GameIds",
    "Kiln.Host",
    "Kiln.ImpactNatives",
    "Kiln.LibraryCheck",
    "Kiln.Sdk.Bake",
    "Kiln.Sdk.Tasks",
    "Kiln.Sigs.Generator",
];

/// Kiln's own among the ids the state files give: Kiln, the game, Kiln's own mods and registries.
fn is_kiln(id: &str) -> bool {
    matches!(id, "kiln" | "game" | "enshrouded" | "native" | "permissions")
        || crate::library::KILN_BUNDLED_MOD_DIRS.contains(&id)
        || ["kiln.", "kiln:", "native."].iter().any(|p| id.starts_with(p))
}

/// A regular file's bytes, when it has at most `max` of them.
fn regular(path: &Path, max: u64) -> Option<Vec<u8>> {
    // checked first: opening a pipe would wait for a writer
    if !std::fs::metadata(path).ok()?.is_file() {
        return None;
    }
    let mut out = Vec::new();
    std::fs::File::open(path).ok()?.take(max + 1).read_to_end(&mut out).ok()?;
    (out.len() as u64 <= max).then_some(out)
}

/// A state file of this session as JSON; None for an older, missing, too large or broken one.
fn state(session: &Session, rel: &str, max: u64) -> Option<Value> {
    let path = session.game_dir.join(rel);
    if !(session.fresh)(&path) {
        return None;
    }
    let bytes = regular(&path, max)?;
    serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).ok()
}

fn list<'a>(v: &'a Value, key: &str) -> impl Iterator<Item = &'a Value> + use<'a> {
    v.get(key).and_then(Value::as_array).into_iter().flatten()
}

fn text<'a>(v: &'a Value, key: &str) -> Option<&'a str> {
    v.get(key).and_then(Value::as_str)
}

/// The bytes of the .NET DLL `r`, at most `max` of them; None for a native or larger one, which is not read to its end.
fn managed_dll(mut r: impl Read, max: u64) -> Option<Vec<u8>> {
    let mut out = Vec::new();
    r.by_ref().take(HEAD).read_to_end(&mut out).ok()?;
    if !crate::pe::has_clr_header(&out) {
        return None;
    }
    r.take((max + 1).saturating_sub(out.len() as u64)).read_to_end(&mut out).ok()?;
    (out.len() as u64 <= max).then_some(out)
}

/// What the DLLs of one mod refer to: `place` as mods.json's `folder` says it, a folder or a `.kiln` package. None once
/// `end` has passed.
fn mod_references(place: &Path, budget: &mut u64, end: Instant) -> Option<Vec<clr::References>> {
    let mut read = Vec::new();
    let mut take = |r: &mut dyn Read| {
        if let Some(bytes) = managed_dll(r, DLL_MAX.min(*budget)) {
            *budget -= bytes.len() as u64;
            read.extend(clr::references(&bytes));
        }
        Instant::now() < end
    };
    #[cfg(feature = "zip")]
    if crate::mod_package::is_package(place) {
        // (a place that is no regular file is passed over: opening a pipe would wait for a writer)
        if std::fs::metadata(place).is_ok_and(|m| m.is_file())
            && let Some(mut zip) = std::fs::File::open(place).ok().and_then(|f| zip::ZipArchive::new(f).ok())
        {
            let dlls: Vec<usize> = zip
                .file_names()
                .take(PACKAGE_ENTRIES)
                .enumerate()
                .filter(|(_, name)| {
                    name.as_ref().is_ok_and(|n| n.to_ascii_lowercase().ends_with(".dll") && n.matches('/').count() <= FOLDER_DEPTH)
                })
                .map(|(i, _)| i)
                .take(DLLS_PER_MOD)
                .collect();
            for i in dlls {
                if let Ok(mut entry) = zip.by_index(i)
                    && !take(&mut entry)
                {
                    return None;
                }
            }
        }
        return Some(read);
    }
    for path in dlls(place) {
        if std::fs::metadata(&path).is_ok_and(|m| m.is_file())
            && let Ok(mut file) = std::fs::File::open(&path)
            && !take(&mut file)
        {
            return None;
        }
    }
    Some(read)
}

/// The DLLs of a mod's folder, a few folders deep.
fn dlls(folder: &Path) -> Vec<PathBuf> {
    let (mut found, mut folders, mut looked) = (Vec::new(), vec![(folder.to_path_buf(), 0)], 0);
    while let Some((dir, depth)) = folders.pop() {
        let Ok(entries) = std::fs::read_dir(&dir) else { continue };
        for entry in entries.flatten() {
            looked += 1;
            if looked > FOLDER_ENTRIES || found.len() >= DLLS_PER_MOD {
                return found;
            }
            let Ok(kind) = entry.file_type() else { continue };
            let path = entry.path();
            // a link to a folder is not followed: it could lead anywhere, and back
            if kind.is_dir() {
                if depth < FOLDER_DEPTH {
                    folders.push((path, depth + 1));
                }
            } else if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("dll")) {
                found.push(path);
            }
        }
    }
    found
}

/// The loaded mods' DLLs. None once `end` has passed.
fn from_mods(names: &Names, session: &Session, tally: &mut Tally, end: Instant) -> Option<()> {
    let Some(doc) = state(session, crate::paths::game::MODS_JSON, MODS_JSON_MAX) else { return Some(()) };
    let mut budget = DLL_TOTAL;
    for m in list(&doc, "mods").take(MODS_MAX) {
        let (Some(id), Some(state)) = (text(m, "id"), text(m, "state")) else { continue };
        // disabled and unloaded mods were loaded first
        if !matches!(state, "loaded" | "disabled" | "unloaded") || is_kiln(id) {
            continue;
        }
        tally.any = true;
        let Some(folder) = text(m, "folder").and_then(|f| (session.to_host)(f)) else { continue };
        let read = mod_references(&folder, &mut budget, end)?;
        // a build's output folder holds copies of Kiln's assemblies beside the mod's own: what a copy refers to is
        // Kiln's own use, and what the mod refers to in it is still Kiln's
        let kilns = |name: &str| names.listed(Kind::Api, name).is_some() || NOT_AREAS.contains(&name);
        // a mod's own assemblies, whatever they are called, are not Kiln's areas
        let own: BTreeSet<&str> = read.iter().map(|r| r.name.as_str()).filter(|name| !kilns(name)).collect();
        for refs in &read {
            if !kilns(&refs.name) {
                from_references(names, refs, &own, id, tally);
            }
        }
    }
    Some(())
}

fn from_references(names: &Names, refs: &clr::References, own: &BTreeSet<&str>, id: &str, tally: &mut Tally) {
    for a in &refs.assemblies {
        if a.starts_with("Kiln.") && !own.contains(a.as_str()) {
            tally.name(Kind::Api, names.listed(Kind::Api, a), id, a);
        }
    }
    for t in &refs.types {
        let [top] = t.names.as_slice() else { continue };
        if !t.assembly.starts_with("Kiln.") || own.contains(t.assembly.as_str()) {
            continue;
        }
        // without the number of its type parameters
        let top = top.split('`').next().unwrap_or(top);
        // Kiln's events: its public types named ...Event (interfaces apart), as tools/launcher/usage_names.py lists them
        let interface = top.starts_with('I') && top[1..].starts_with(|c: char| c.is_ascii_uppercase());
        if top.ends_with("Event") && !interface {
            let full = format!("{}.{top}", t.namespace);
            tally.name(Kind::Events, names.listed(Kind::Events, &full), id, &full);
        }
        // a typed hook class, Kiln.Sigs.<Area>.<Name>: the symbol <area>/<Name>, or <Name> alone
        if t.assembly == "Kiln.Sigs"
            && let Some(area) = t.namespace.strip_prefix("Kiln.Sigs.")
        {
            let full = format!("{area}/{top}");
            let symbol = names.typed_hooks.get(&folded(&full)).or_else(|| names.typed_hooks.get(&folded(top)));
            tally.name(Kind::Hooks, symbol.map(String::as_str), id, &full);
        }
    }
    // a game function: the field Kiln.GameFunctions.<Area>.<Name>
    for (ty, field) in &refs.fields {
        let t = &refs.types[*ty];
        if t.assembly == "Kiln.Hooks"
            && t.namespace == "Kiln"
            && let [outer, area] = t.names.as_slice()
            && outer == "GameFunctions"
        {
            let function = format!("{area}.{field}").to_lowercase();
            tally.name(Kind::GameFunctions, names.functions.get(&function).map(String::as_str), id, &function);
        }
    }
}

/// The mod behind a writer's name in the report, which also calls it `mod:<id>`, `native:<id>`, `<id>/<key>` and
/// `<id>: <place>`; None for one that is no mod (Kiln and its services, an admin's command, an owner that is gone).
fn mod_of(who: &str) -> Option<&str> {
    let who = who.strip_prefix("mod:").or_else(|| who.strip_prefix("native:")).unwrap_or(who);
    // a hosted loader's package keeps its loader: "eml:<package>: <place>"
    let who = who.split('/').next()?.split(": ").next()?;
    let none = who.is_empty() || is_kiln(who) || who.starts_with("service:") || matches!(who, "console" | "the game" | "(revoked)");
    (!none).then_some(who)
}

/// Which mods added or changed something in which registry, as the game reports it (schema/state-registry.schema.json).
fn from_registry(names: &Names, session: &Session, tally: &mut Tally) {
    let Some(doc) = state(session, crate::registry_plan::REPORT_REL, REGISTRY_MAX) else { return };
    let mut changed = |registry: Option<&str>, who: Option<&str>| {
        let (Some(registry), Some(who)) = (registry, who.and_then(mod_of)) else { return };
        tally.any = true;
        tally.name(Kind::Registries, names.listed(Kind::Registries, registry), who, registry);
    };
    for field in list(&doc, "fields") {
        for w in list(field, "writers") {
            // not a change of a mod's: the reference check, and a value that drifted with no writer Kiln knows
            if !matches!(text(w, "kind"), Some("check" | "drift") | None) {
                changed(text(field, "registry"), text(w, "mod").or_else(|| text(w, "who")));
            }
        }
    }
    for entry in list(&doc, "added").chain(list(&doc, "removed")) {
        changed(text(entry, "registry"), text(entry, "mod"));
    }
    for entry in list(&doc, "gameTexts") {
        for m in list(entry, "mods") {
            changed(text(entry, "registry"), m.as_str());
        }
    }
    for declared in list(&doc, "declared") {
        changed(text(declared, "registry"), text(declared, "declaredBy"));
    }
    // the values mods write or hold while the game runs, and the actions they call
    for row in list(&doc, "instance") {
        for w in list(row, "writers") {
            changed(text(row, "registry"), text(w, "who"));
        }
    }
    for row in list(&doc, "events") {
        for w in list(row, "writers") {
            changed(text(row, "event"), text(w, "who"));
        }
    }
    for row in list(&doc, "actions") {
        for w in list(row, "writers") {
            if w.get("calls").and_then(Value::as_u64).is_some_and(|n| n > 0) {
                changed(text(row, "action").and_then(|a| a.split('.').next()), text(w, "who"));
            }
        }
    }
    for row in list(&doc, "raw") {
        changed(text(row, "covered").and_then(|c| c.split(['.', '[']).next()), text(row, "who"));
    }
}

/// Native mods' hooks. (A C# mod's hooks are listed under Kiln there: their DLL says which they are.)
fn from_hooks(names: &Names, session: &Session, tally: &mut Tally) {
    let Some(doc) = state(session, crate::compat::HOOKS_JSON, crate::compat::MAX_HOOKS_BYTES) else { return };
    for target in list(&doc, "targets") {
        for link in list(target, "links") {
            let Some(id) = text(link, "owner").and_then(|o| o.strip_prefix("native:").or_else(|| o.strip_prefix("emf:"))) else { continue };
            if is_kiln(id) {
                continue;
            }
            tally.any = true;
            match text(target, "symbol") {
                Some(s) => tally.name(Kind::Hooks, names.listed(Kind::Hooks, s), id, s),
                // a place without a name: counted once, by an address that does not leave
                None => tally.name(Kind::Hooks, None, id, text(target, "rva").unwrap_or_default()),
            }
            // "items.equipItem", with "#tap" or "+0x10" for a place inside it
            if let Some(f) = text(target, "gameFunction").and_then(|f| f.split(['#', '+']).next()) {
                tally.name(Kind::GameFunctions, names.functions.get(&f.to_lowercase()).map(String::as_str), id, f);
            }
        }
    }
}
