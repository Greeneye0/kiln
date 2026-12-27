// SPDX-License-Identifier: GPL-3.0-or-later
//! The game's data for the boot phase from the game's own files (kiln.boot's source when a start has no boot snapshot:
//! a rented server, where nobody can run `kiln boot-snapshot`). One query at a time, the same questions with the same
//! answers as the snapshot (docs/kiln/modding/boot-gamedata.md): the type graph from the executable's reflection, the
//! resources from the archive as the game shipped it ([`archive`]), decoded by the snapshot tool's rules ([`walk`],
//! [`kinds`]).
//!
//! Read only: no startup pass, no grant, no lock, nothing written. Nothing is read before [`BootFiles::open`], and
//! what a query does not need is not decoded.

mod archive;
mod kinds;
mod table;
mod walk;

use std::collections::{BTreeMap, HashMap};
use std::path::Path;

use kfc::guid::{Guid, ResourceId};
use kfc::reflection::{LookupKey, TypeRegistry};
use serde_json::Value;

use archive::Archive;
use kinds::{Failed, Kind, Which, fnv1a32};
use walk::{ConfigNames, Graph, Stop, Walker};

pub use table::{KilnEmlBootFilesV1, kiln_eml_boot_files_service};

/// The executable is refused above this.
const EXE_MAX: u64 = 256 << 20;
const NOT_FOUND: &str = "not in the game's files";

/// What a query comes to.
#[derive(Debug, PartialEq, Eq)]
pub enum Answer {
    /// `{"resourceId","typeHash","part","value"}`, and the value's length in it.
    Ok { envelope: String, value_bytes: usize },
    NotFound(String),
    Unavailable(String),
    Invalid,
}

fn answer(guid: &str, type_hash: u32, part: u32, value: &str) -> Answer {
    Answer::Ok {
        envelope: format!("{{\"resourceId\":\"{guid}\",\"typeHash\":\"{type_hash:08x}\",\"part\":{part},\"value\":{value}}}"),
        value_bytes: value.len(),
    }
}

const NO_GUID: &str = "00000000-0000-0000-0000-000000000000";

pub struct BootFiles {
    graph: Graph,
    archive: Archive,
    which: &'static str,
    configs: Option<ConfigNames>,
    kinds: [Option<Result<Kind, String>>; 4],
    /// Why a kind that is empty has no entries (the game's data is not what the rule reads).
    empty: [Option<String>; 4],
    /// `names:templates/<component>`: the templates (their places in the kind's order) by the types of their own
    /// components, made for all types at the first such query.
    components: Option<HashMap<String, Vec<u32>>>,
}

impl BootFiles {
    /// The files of the game in `game` whose executable is `<stem>.exe`: its index and its reflection are read.
    pub fn open(game: &Path, stem: &str) -> Result<Self, String> {
        let exe = game.join(format!("{stem}.exe"));
        let size = std::fs::metadata(&exe).map_err(|e| format!("{stem}.exe could not be read: {e}"))?.len();
        if size > EXE_MAX {
            return Err(format!("{stem}.exe is larger than the reader reads"));
        }
        let files = archive::files(game, stem);
        let archive = Archive::open(&files)?;
        let registry =
            TypeRegistry::load_from_executable(&exe).map_err(|e| format!("{stem}.exe's type list could not be read: {e}"))?;
        let graph = Graph::from_registry(&registry)?;
        fits(&archive, stem, |hash| {
            registry.get_by_hash(LookupKey::Qualified(hash)).map(|t| (t.qualified_name.as_str(), t.internal_hash))
        })?;
        Ok(Self::with(graph, archive, files.which))
    }

    fn with(graph: Graph, archive: Archive, which: &'static str) -> Self {
        Self {
            graph,
            archive,
            which,
            configs: None,
            kinds: [None, None, None, None],
            empty: [None, None, None, None],
            components: None,
        }
    }

    /// Which of the game's files are read.
    pub fn which(&self) -> &'static str {
        self.which
    }

    /// Bytes of resources held for later queries.
    pub fn held_bytes(&self) -> u64 {
        self.archive.held_bytes()
    }

    /// Bytes read from the resource file so far.
    pub fn read_bytes(&self) -> u64 {
        self.archive.read_bytes()
    }

    pub fn query(&mut self, query: &str) -> Answer {
        let Some((form, arg)) = query.split_once(':') else { return Answer::Invalid };
        match form {
            "names" => match arg.strip_prefix("resources/") {
                Some(type_name) => self.resources_of(type_name),
                None => self.names(arg),
            },
            "resource" => self.resource(arg),
            "item" => self.entry(Which::Items, arg),
            "template" => self.entry(Which::Templates, arg),
            "skill" => self.entry(Which::Skills, &arg.to_ascii_lowercase()),
            "material" => self.entry(Which::Materials, arg),
            _ => Answer::Invalid,
        }
    }

    fn kind(&mut self, which: Which) -> Result<&Kind, String> {
        let slot = &mut self.kinds[which as usize];
        if slot.is_none() {
            *slot = Some(match kinds::build(which, &self.graph, &mut self.archive) {
                Ok(kind) => Ok(kind),
                // as the snapshot: a kind the game's data cannot give is empty
                Err(Failed::Rule(why)) => {
                    self.empty[which as usize] = Some(why);
                    Ok(BTreeMap::new())
                }
                Err(Failed::Read(why)) => Err(why),
            });
        }
        match slot {
            Some(Ok(kind)) => Ok(kind),
            Some(Err(why)) => Err(why.clone()),
            None => Err("the kind was not read".into()),
        }
    }

    /// The config vocabulary of every impact program, read at the first value.
    fn configs(&mut self) -> Result<(), String> {
        if self.configs.is_some() {
            return Ok(());
        }
        let mut names = ConfigNames::new();
        let mut programs = self.archive.of_type(fnv1a32("keen::ImpactProgram"));
        self.archive.in_stream_order(&mut programs);
        for id in programs {
            let blob = self.archive.read_once(&id)?;
            names.add_program(&self.graph, &blob);
        }
        self.configs = Some(names.finish());
        Ok(())
    }

    /// The value of `id` read as `ty` from offset `at`, as compact JSON; Err: why the snapshot would not hold it.
    fn decode(&mut self, id: ResourceId, ty: usize, at: i64, nodes: i64) -> Result<String, String> {
        self.configs()?;
        let blob = self.archive.read(&id)?;
        let Some(configs) = &self.configs else { return Err("the impact programs were not read".into()) };
        let too_large = || "the value is over 4 MiB".to_string();
        match Walker::new(&self.graph, configs).value(ty, &blob, at, nodes) {
            Ok(value @ Value::Object(_)) => {
                let text = walk::json_text(&value)?;
                if text.len() > walk::VALUE_MAX { Err(too_large()) } else { Ok(text) }
            }
            Ok(_) => Err("the resource is not a JSON object".into()),
            Err(Stop::Bytes) => Err(too_large()),
            Err(Stop::Nodes) => Err("the value has more parts than are read for one".into()),
        }
    }

    fn entry(&mut self, which: Which, name: &str) -> Answer {
        let row = match self.kind(which) {
            Ok(kind) => kind.get(name).copied(),
            Err(why) => return Answer::Unavailable(why),
        };
        let Some(row) = row else {
            let why = self.empty[which as usize].as_ref();
            return Answer::NotFound(why.map_or(NOT_FOUND.into(), |why| format!("none of this kind is read: {why}")));
        };
        match self.decode(row.id, row.ty, row.at, walk::KIND_NODES) {
            Ok(value) => answer(
                &walk::guid_text(row.id.guid().data()),
                row.id.type_hash(),
                row.id.part_index(),
                &value,
            ),
            // the snapshot holds no entry for a record it cannot decode: the same answer, with the reason
            Err(why) => Answer::NotFound(why),
        }
    }

    fn names(&mut self, arg: &str) -> Answer {
        let (which, component) = match arg.split_once('/') {
            Some((which, component)) => (which, component),
            None => (arg, ""),
        };
        let which = match which {
            "items" => Which::Items,
            "templates" => Which::Templates,
            "skills" => Which::Skills,
            "materials" => Which::Materials,
            _ => return Answer::Invalid,
        };
        if !component.is_empty() && which != Which::Templates {
            return Answer::Invalid;
        }
        let names = if component.is_empty() {
            match self.kind(which) {
                Ok(kind) => kind.keys().cloned().collect(),
                Err(why) => return Answer::Unavailable(why),
            }
        } else {
            match self.templates_with(component) {
                Ok(names) => names,
                Err(why) => return Answer::Unavailable(why),
            }
        };
        let value = serde_json::json!({ "names": names }).to_string();
        answer(NO_GUID, 0, 0, &value)
    }

    /// The templates one of whose own components has this type.
    fn templates_with(&mut self, component: &str) -> Result<Vec<String>, String> {
        if self.components.is_none() {
            self.components = Some(self.templates_by_component()?);
        }
        let hits = self.components.as_ref().and_then(|c| c.get(component)).cloned().unwrap_or_default();
        let names: Vec<&String> = self.kind(Which::Templates)?.keys().collect();
        Ok(hits.iter().filter_map(|&i| names.get(i as usize).map(|n| n.to_string())).collect())
    }

    fn templates_by_component(&mut self) -> Result<HashMap<String, Vec<u32>>, String> {
        let rows: Vec<kinds::Row> = self.kind(Which::Templates)?.values().copied().collect();
        let no_configs = ConfigNames::new();
        let walker = Walker::new(&self.graph, &no_configs);
        let mut templates: HashMap<usize, Vec<u32>> = HashMap::new();
        for (number, row) in (0..).zip(rows) {
            let Some(list) = self.graph.fields(row.ty).iter().find(|f| f.name == "components").cloned() else {
                continue;
            };
            let blob = self.archive.read(&row.id)?;
            for ty in walker.variants(self.graph.get(list.ty), &blob, i64::from(list.offset)) {
                templates.entry(ty).or_default().push(number);
            }
        }
        let mut by_name: HashMap<String, Vec<u32>> = HashMap::new();
        for (ty, numbers) in templates {
            by_name.entry(walk::brief_of(&self.graph.ty(ty).name).to_string()).or_default().extend(numbers);
        }
        for numbers in by_name.values_mut() {
            numbers.sort_unstable();
            numbers.dedup();
        }
        Ok(by_name)
    }

    fn resource(&mut self, arg: &str) -> Answer {
        let not_found = || Answer::NotFound(NOT_FOUND.into());
        let mut key = arg.to_ascii_lowercase();
        // <GUID>/<qualified type name>/<part>: the name stands for its hash
        if let (Some(a), Some(b)) = (arg.find('/'), arg.rfind('/')) {
            if b > a {
                let middle = &arg[a + 1..b];
                if !(middle.len() == 8 && middle.bytes().all(|c| c.is_ascii_hexdigit())) {
                    key = format!("{}/{:08x}{}", arg[..a].to_ascii_lowercase(), fnv1a32(middle), &arg[b..]);
                }
            }
        }
        let mut parts = key.split('/');
        let (Some(guid), Some(hash), Some(part), None) = (parts.next(), parts.next(), parts.next(), parts.next()) else {
            return not_found();
        };
        let (Some(guid), Ok(hash), Ok(number)) = (Guid::parse(guid), u32::from_str_radix(hash, 16), part.parse::<u32>())
        else {
            return not_found();
        };
        let id = ResourceId::new(guid, hash, number);
        // only the snapshot's own spelling of a key names a resource
        if format!("{}/{hash:08x}/{number}", walk::guid_text(id.guid().data())) != key || !self.archive.has(&id) {
            return not_found();
        }
        let unread = |why: &str| Answer::Unavailable(format!("the game has this resource, but its value is not read: {why}"));
        let Some(ty) = self.graph.hashed(hash) else { return unread("its type is not in the game's reflection") };
        if kinds::VALUES_NOT_STORED.contains(&self.graph.ty(ty).name.as_str()) {
            return unread("values of this type are bulk asset data");
        }
        match self.decode(id, ty, 0, walk::RESOURCE_NODES) {
            Ok(value) => answer(&walk::guid_text(id.guid().data()), hash, number, &value),
            Err(why) => unread(&why),
        }
    }

    /// `names:resources/<type>`: every resource of the type with its name.
    fn resources_of(&mut self, type_name: &str) -> Answer {
        let allowed = |c: char| c.is_ascii_alphanumeric() || c == '_' || c == ':';
        if type_name.is_empty() || type_name.len() > 160 || !type_name.contains("::") || !type_name.chars().all(allowed) {
            return Answer::Invalid;
        }
        let hash = fnv1a32(type_name);
        let ids = self.archive.of_type(hash);
        if ids.is_empty() {
            return Answer::NotFound("no resource of this type in the game's files".into());
        }
        let ty = self.graph.hashed(hash);
        let name_at = ty.and_then(|t| kinds::name_member(&self.graph, t));
        // no value of these types is read afterwards: their bytes (up to 50 MiB) are not held for one
        let names_only = ty.is_some_and(|t| kinds::VALUES_NOT_STORED.contains(&self.graph.ty(t).name.as_str()));
        let mut entries: Vec<(String, String, u32)> = Vec::with_capacity(ids.len());
        let mut ordered = ids;
        self.archive.in_stream_order(&mut ordered);
        for id in ordered {
            let blob = match name_at {
                None => Ok(None),
                Some(_) if names_only => self.archive.read_once(&id).map(|blob| Some(blob.into())),
                Some(_) => self.archive.read(&id).map(Some),
            };
            let name = match (blob, name_at) {
                (Ok(Some(blob)), Some(at)) => walk::blob_string(&blob, at).to_string(),
                (Ok(_), _) => String::new(),
                // a list with some of its names missing would be taken for the game's
                (Err(why), _) => return Answer::Unavailable(why),
            };
            entries.push((name, walk::guid_text(id.guid().data()), id.part_index()));
        }
        entries.sort();
        let mut names: Vec<&str> =
            entries.iter().map(|(name, guid, _)| if name.is_empty() { guid } else { name }.as_str()).collect();
        names.sort_unstable();
        names.dedup();
        let list: Vec<Value> = entries
            .iter()
            .map(|(name, guid, part)| {
                let mut entry = serde_json::Map::new();
                entry.insert("resourceId".into(), Value::String(guid.clone()));
                entry.insert("part".into(), Value::from(*part));
                entry.insert("name".into(), Value::String(name.clone()));
                Value::Object(entry)
            })
            .collect();
        let mut value = serde_json::Map::new();
        value.insert("names".into(), Value::from(names));
        value.insert("resources".into(), Value::Array(list));
        answer(NO_GUID, hash, 0, &Value::Object(value).to_string())
    }
}

/// The archive was made for this executable: each has a hash of every resource type's layout, and values read by
/// another layout are wrong without a sign of it. They differ while a server is only half updated.
fn fits<'a>(archive: &Archive, stem: &str, of_exe: impl Fn(u32) -> Option<(&'a str, u32)>) -> Result<(), String> {
    let mut other: Vec<&str> = archive
        .layouts()
        .filter_map(|(hash, layout)| of_exe(hash).filter(|&(_, exe)| exe != layout).map(|(name, _)| name))
        .collect();
    other.sort_unstable();
    match other.first() {
        None => Ok(()),
        Some(first) => Err(format!(
            "{stem}.kfc is of another version of the game than {stem}.exe ({} kind(s) of data have another layout, {first} is one)",
            other.len()
        )),
    }
}

#[cfg(test)]
mod tests;
