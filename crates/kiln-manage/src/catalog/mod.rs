//! Local game-data catalogs: the ids mods write (item, recipe, template, sequence, perk, buff, skill-node names,
//! config aliases, GUIDs and `0x` ids, sound cues, loca texts, the world's spires, shrines, roots, obelisks and bosses)
//! made from the user's **own installed game**, read-only, into the
//! launcher's data folder. Readers: the linter (`crate::lint`), the VS Code extension, `kiln catalog search`, and the
//! `Kiln.GameIds` source generator (IntelliSense constants for mods). The catalog is game data: it is never committed,
//! bundled or downloaded. Docs: docs/kiln/modding/catalogs.md.
//!
//! One file per side: `<dir>/client.json` (from `enshrouded.kfc` + `enshrouded.exe`) and `<dir>/server.json` (from a
//! dedicated server's `enshrouded_server.kfc`). `<dir>` = `$KILN_CATALOG` when it is a folder, else
//! `<launcher data dir>/catalog` ([`default_dir`]). The format (`kind: "kiln.catalog"`, `format: 1`) is shared with
//! the linter and the VS Code extension; the JSON Schema is `catalog.schema.json` next to this file, a synthetic fixture
//! `testdata/client.json`.
//!
//! This part (paths, the reader, search, status) is in the default build. Making a catalog reads the game's KFC4 data
//! and reflection and needs feature `gameart` ([`build`], [`build_default`], [`types`]).

#[cfg(feature = "gameart")]
pub mod auto;
#[cfg(feature = "gameart")]
mod decode;
#[cfg(feature = "gameart")]
mod extract;
#[cfg(feature = "gameart")]
mod editor_names;
#[cfg(feature = "gameart")]
pub(crate) use editor_names::extract as extract_editor_names;
#[cfg(feature = "gameart")]
pub mod types;
#[cfg(feature = "gameart")]
mod world;
#[cfg(test)]
mod tests;

#[cfg(feature = "gameart")]
pub use extract::{BuildInfo, BuildOptions, build, build_default, game_dirs};

use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

/// `format` of the catalog files this module writes and reads.
pub const FORMAT: u32 = 1;
/// `kind` of a catalog file.
pub const KIND: &str = "kiln.catalog";
/// What gets extracted and how. Bump it when a section or field rule changes, so existing catalogs read as outdated
/// and `build_default` remakes them.
/// 2: graphs. 3: template fields, configs, field kinds. 4: vfx. 5: materials. 6: world things.
/// 7: first graph state in `nodeDefinitions`, stable VFX names and type lookups.
pub const RECIPE: u32 = 7;
/// The sides, in lookup order for `side: None`.
pub const SIDES: [&str; 2] = ["client", "server"];
/// Every section name the format defines (all optional in a file).
pub const SECTIONS: [&str; 24] = [
    "items", "recipes", "loot", "drops", "templates", "arsenals", "graphs", "sequences", "buffs", "perks", "skills", "configs", "workshops",
    "itemCategories", "resources", "sounds", "vfx", "materials", "spires", "shrines", "shroudRoots", "obelisks", "bosses", "loca",
];

/// The game build a catalog was made from.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GameInfo {
    /// "client" | "server"
    #[serde(default)]
    pub side: String,
    /// The game folder (host path).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dir: Option<String>,
    /// Steam's build id (`26430625`), when known.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub steam_build: Option<String>,
    /// The same as `steamBuild` (the linter's reader reads `build`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub build: Option<String>,
    /// Keen's data build (`1287369`): the first part of the `.kfc` version.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub svn: Option<String>,
    /// The whole `.kfc` version string: changes with every data build (what [`status`] compares).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kfc_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exe_sha256: Option<String>,
}

/// One entry of a section. `name` (the key mods write), `id` (`0x%08x`) and `guid` (lower-case) when the game has
/// them; every other field is kept in `extra` (e.g. `displayName`, `description`, `kind`, `maxStack`, `icon`).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Entry {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub guid: Option<String>,
    #[serde(flatten)]
    pub extra: Map<String, Value>,
}

impl Entry {
    /// `displayName`, when the entry has one.
    pub fn display_name(&self) -> Option<&str> {
        self.extra.get("displayName").and_then(Value::as_str)
    }
    pub fn get(&self, key: &str) -> Option<&Value> {
        self.extra.get(key)
    }
}

/// One field a section's entries have (from the game's reflection): `items` -> `maxStackSize` (`uint16`).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct FieldInfo {
    /// Dotted path as data packs write it (`damageSetup.dmgMod`, `perkIds[2]`, `tags[*].tag`).
    pub path: String,
    /// The game's type name without `keen::` (`uint16`, `ItemRarity`, `Time`, `BlobArray<ItemTagWeight>`).
    #[serde(rename = "type")]
    pub type_name: String,
    /// false for identity fields data packs may not change (ids, GUIDs, flags); absent: not known.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub writable: Option<bool>,
    /// The value names of an enum or flag field.
    #[serde(default, rename = "enum", skip_serializing_if = "Option::is_none")]
    pub enum_values: Option<Vec<String>>,
    /// Their numbers, when they are not 0, 1, 2, ... (for a flag field: the bit).
    #[serde(default, rename = "enumNumbers", skip_serializing_if = "Option::is_none")]
    pub enum_numbers: Option<Vec<u64>>,
    /// What the value is: a scalar's name (`float32`, `uint16`, `bool`), `time`, `enum`, `flags`, `ref`, `guid`, `string`,
    /// `list`, `variant`, `optional`, `configs` or `struct`. Absent in catalogs made before this existed.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kind: Option<String>,
}

/// A catalog file (lenient: unknown keys are kept, every key is optional).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Catalog {
    #[serde(default)]
    pub format: u32,
    #[serde(default)]
    pub kind: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub generator: Option<String>,
    /// RFC 3339 UTC.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub generated: Option<String>,
    /// [`RECIPE`] of the generator that made it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub recipe: Option<u32>,
    #[serde(default)]
    pub game: GameInfo,
    /// Language codes of the game's texts (`en-us`, `de-de`, ...); `displayName`s are `en-us`.
    #[serde(default)]
    pub languages: Vec<String>,
    /// The folder holding the item icons (`<data>/editor-assets/icons`, made by the launcher's game art), or null.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub icons: Option<String>,
    #[serde(default)]
    pub sections: BTreeMap<String, Vec<Entry>>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub fields: BTreeMap<String, Vec<FieldInfo>>,
    /// Entries per section (written by the generator; recomputed by [`Catalog::counts`] when absent).
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub counts: BTreeMap<String, u64>,
    /// What could not be extracted (a section the game changed, ...); the rest of the catalog is still valid.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub problems: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub seconds: Option<f64>,
    #[serde(flatten)]
    pub extra: Map<String, Value>,
}

impl Catalog {
    /// Reads a catalog file. A file that is not a catalog (`kind` set to something else, or `format` newer than this
    /// reader) is refused; everything inside is lenient.
    pub fn load(path: &Path) -> Result<Catalog> {
        let text = std::fs::read(path).map_err(crate::util::io_at(path, "reading"))?;
        Self::from_slice(&text).map_err(|e| Error::new(e.code, format!("{}: {}", path.display(), e.message)))
    }

    pub fn from_slice(text: &[u8]) -> Result<Catalog> {
        let text = text.strip_prefix(b"\xef\xbb\xbf").unwrap_or(text);
        let parse = |e: serde_json::Error| Error::new(ErrorCode::Parse, e.to_string());
        let mut v: Value = serde_json::from_slice(text).map_err(parse)?;
        let obj = v.as_object_mut().ok_or_else(|| Error::new(ErrorCode::Parse, "a catalog is a JSON object"))?;
        // lenient sections: an array of strings inside `sections` (older catalogs put `languages` there) moves
        // to the top level; non-object entries are dropped
        if let Some(Value::Object(secs)) = obj.get_mut("sections") {
            let langs = secs.remove("languages");
            for list in secs.values_mut() {
                match list {
                    Value::Array(a) => a.retain(Value::is_object),
                    other => *other = Value::Array(Vec::new()),
                }
            }
            if let Some(Value::Array(l)) = langs
                && !obj.contains_key("languages")
            {
                obj.insert("languages".into(), Value::Array(l.into_iter().filter(Value::is_string).collect()));
            }
        }
        let c: Catalog = serde_json::from_value(v).map_err(parse)?;
        if !c.kind.is_empty() && c.kind != KIND {
            return Err(Error::new(ErrorCode::Parse, format!("not a game-data catalog (kind '{}')", c.kind)));
        }
        if c.format > FORMAT {
            return Err(Error::new(ErrorCode::Unsupported, format!("catalog format {} is newer than this reader ({FORMAT})", c.format)));
        }
        Ok(c)
    }

    pub fn section(&self, name: &str) -> &[Entry] {
        self.sections.get(name).map(Vec::as_slice).unwrap_or(&[])
    }

    /// Entries per section.
    pub fn counts(&self) -> BTreeMap<String, u64> {
        self.sections.iter().map(|(k, v)| (k.clone(), v.len() as u64)).collect()
    }

    /// The entry of `section` a mod's key names: a name (case-sensitive, as the game has it), a `0x` id
    /// (case-insensitive), or a GUID (case-insensitive). Globs are the caller's business.
    pub fn lookup(&self, section: &str, key: &str) -> Option<&Entry> {
        let k = key.trim();
        let lower = k.to_ascii_lowercase();
        let key_is_id = lower.starts_with("0x");
        let key_is_guid = lower.len() == 36 && lower.chars().filter(|c| *c == '-').count() == 4;
        self.section(section).iter().find(|e| {
            e.name.as_deref() == Some(k)
                || (key_is_id && e.id.as_deref() == Some(lower.as_str()))
                || (key_is_guid && e.guid.as_deref() == Some(lower.as_str()))
        })
    }
}

/// A search result.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Hit {
    pub section: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub guid: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
}

/// Entries whose name, display name, id or GUID contain `query` (case-insensitive; every whitespace-separated word
/// must match). Exact matches first, then prefix matches, then the rest; within a rank in section and file order.
/// `section`: only that one (else every section but `loca`, unless the query starts with `loca:`). `limit` 0 = 50.
/// One of the game's old, test or unused entries, by the markers in its name (the catalog has no flag for them): a `Z_`
/// prefix; a `_`-separated word DEPRECATED, DONOTPLACE, DONOTUSE, UNUSED, NOTFINISHED, NORECIPE, WIP, DEBUG, CHEAT,
/// PROTOTYPE, PROTO, PLACEHOLDER or TEST (TEST2; a first word starting with Test, as TestItem); OLD after the first word;
/// or DO_NOT_PLACE, DO_NOT_USE, TO_BE_DELETED; in any case. Pack Studio's pickers leave these out unless the creator asks
/// for them, and kiln lint notes a reference to one (KL407), unless the game's own data still uses it ([`used_names`]). On the 2026-11 catalog: 63 of 4268 items (Z_Material_Sand_DEPRECATED,
/// Food_T6_common_Fish_Bait_TEST, VC_Body_Head_01_old...), 40 loot entries, 1 workshop, no recipes, perks or buffs. Words
/// inside a longer word do not count (Temple, Swipe, oldTools, TargetDummy, the barber's dummy wig heads).
pub fn is_hidden_name(name: &str) -> bool {
    const WORDS: &[&str] = &["deprecated", "donotplace", "donotuse", "unused", "notfinished", "norecipe", "wip", "debug", "cheat", "prototype", "proto", "placeholder"];
    let lower = name.to_ascii_lowercase();
    if lower.starts_with("z_") || ["do_not_place", "do_not_use", "to_be_deleted"].iter().any(|p| lower.contains(p)) {
        return true;
    }
    lower.split('_').filter(|w| !w.is_empty()).enumerate().any(|(i, w)| {
        WORDS.contains(&w)
            || w.strip_prefix("test").is_some_and(|rest| rest.bytes().all(|b| b.is_ascii_digit()) || i == 0)
            || (i > 0 && w == "old")
    })
}

/// The game's old "Water" item, Food_T1_raw_hydration_Water_Pouch_Filled_DEPRECATED (item id 4066550441): a leather canteen,
/// an item like any other. The recipe screen borrows its name and icon for a recipe's water row ("Water 92 / 2"), but that
/// row is the recipe's `waterCharges`, not this item: no game recipe takes the item, and a recipe input naming it takes the
/// item, never a station's tank (netjunk, 0.2.0-dev.30.2). Hidden like the game's other old entries since 0.2.0-dev.30.3;
/// kiln lint KL408 points a recipe input naming it to the recipe's water ([`TANK_STATIONS`]).
pub const STATION_WATER: &str = "Food_T1_raw_hydration_Water_Pouch_Filled_DEPRECATED";

/// The game's crafting stations with a water tank: `(workshop id, tank charges, name)`. A recipe's water
/// (`RecipeInfo.waterCharges`, a definition's `"water"`: charges a craft, 64 units each) is paid at the start of a craft:
/// a factory station pays it from its own tank (`Fuel`) and nothing else, a player's craft from the crafter and the base's
/// wells and barrels (docs/re/stations.md section 3.6). The six factory templates with `Fuel` + `FuelSetup` of the
/// 2026-11 game (`maxFuelCharges`; T1_Seedling_Factory, T3_Oven_Factory, T2_Fireplace_Factory, T4_Laboratory_Factory,
/// T6_coffeemaker_brewer_Factory, T4_Honey_Factory), by their `Crafting.workshopId`. Pack Studio has a copy
/// (launcher/src/api/stationWater.ts, checked against this one by unit/station-water.test.ts).
pub const TANK_STATIONS: &[(u32, u32, &str)] = &[
    (0xba67134f, 150, "Seedbed"),
    (0x1ee9f0bf, 100, "Oven"),
    (0x39fbd98f, 100, "Cooking Station"),
    (0x20b86c20, 100, "Laboratory"),
    (0x6b8247d6, 100, "Coffee Brewer"),
    (0x269a27a7, 50, "Beehive"),
];

/// The game's factory stations without a water tank: `(workshop id, name)`. Their start pays a recipe's water from the
/// station alone, so a recipe there that asks for water never starts. Every other workshop is a crafting menu (the
/// player's own, the Workbench, the Kitchen, the NPCs), where a craft takes water from the crafter and the base, as the
/// game's own Kitchen and Alchemist recipes do. 2026-11 game: the `FactoryStation` templates without `Fuel`.
pub const DRY_STATIONS: &[(u32, &str)] = &[
    (0x6ad05fce, "Butter Churn"),
    (0xd08b9300, "Alchemy Station"),
    (0x485ec29c, "Blast Furnace"),
    (0x34564abc, "Force Generator"),
    (0xa6ebcde3, "Roaster"),
    (0x8dca2c49, "Forge"),
    (0x865085ea, "Infusion Altar"),
    (0xe26134b5, "Spinning Wheel"),
    (0x3a3cc728, "Loom"),
    (0x7d96fde8, "Seafood Grill"),
    (0xa4b9eaa5, "Tanning Station"),
    (0x847eab53, "Kiln"),
    (0x2546ae49, "Charcoal Kiln"),
    (0x1abf2d27, "Ectoplasm Press"),
    (0xf5aab50a, "Smelter"),
    (0xd4796c9a, "Spinning Machine"),
    (0x73306967, "Hand Spindle"),
    (0x0a921c7b, "Farmbed"),
    (0x056d94f8, "Grinding Stones"),
    (0x3b51fb95, "Coloring Station"),
    (0x1abf8143, "Table Saw"),
    (0x6b95dc33, "Drying Rack"),
    (0x7251e0d8, "Mill"),
];

/// What a workshop does with a recipe's water.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StationWater {
    /// A factory station with a tank of this many charges.
    Tank { charges: u32, name: &'static str },
    /// A factory station without a tank: a recipe there that asks for water never starts.
    NoTank { name: &'static str },
    /// A crafting menu (or a workshop this table does not know): the crafter's and the base's water.
    Menu,
}

pub fn station_water(workshop: u32) -> StationWater {
    if let Some(&(_, charges, name)) = TANK_STATIONS.iter().find(|s| s.0 == workshop) {
        StationWater::Tank { charges, name }
    } else if let Some(&(_, name)) = DRY_STATIONS.iter().find(|s| s.0 == workshop) {
        StationWater::NoTank { name }
    } else {
        StationWater::Menu
    }
}

/// Adds the names a catalog field holds to `used`: a name, a list of names, or a list of stacks (`{"item": name}`).
pub fn note_used(used: &mut std::collections::HashSet<String>, field: Option<&Value>) {
    match field {
        Some(Value::String(s)) => {
            used.insert(s.clone());
        }
        Some(Value::Array(list)) => {
            for x in list {
                match x {
                    Value::String(s) => {
                        used.insert(s.clone());
                    }
                    Value::Object(o) => {
                        if let Some(Value::String(s)) = o.get("item") {
                            used.insert(s.clone());
                        }
                    }
                    _ => {}
                }
            }
        }
        _ => {}
    }
}

/// The names the game's own data still uses, so a hidden-looking name among them stays listed (and gets no KL407):
/// recipe inputs, outputs and stations, and the members of recipe input categories. On the 2026-11 catalog this keeps 7
/// of the 63 hidden-looking items (the WIP party hats, confetti mortars and Pillbug bait, the Improved Laboratory). Not
/// [`STATION_WATER`] (hidden since 0.2.0-dev.30.3: it is not the tank).
pub fn used_names(cat: &Catalog) -> std::collections::HashSet<String> {
    let mut used = std::collections::HashSet::new();
    for e in cat.sections.get("recipes").into_iter().flatten() {
        for k in ["inputs", "outputs", "workshopName"] {
            note_used(&mut used, e.get(k));
        }
    }
    for e in cat.sections.get("itemCategories").into_iter().flatten() {
        note_used(&mut used, e.get("items"));
    }
    used
}

/// One recipe input category of the game (`itemCategories`; a recipe input `{"category": "0x..", "count": n}` takes
/// any of its items): Pack Studio's "Any of" ingredient. The game gives categories no name, so the editor words one by its
/// items. 22 on the 2026-11 catalog (the woods, the stones, the sands, fish...), used by 123 recipes.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ItemCategory {
    /// `0x%08x`, the form recipe inputs write.
    pub id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    pub items: Vec<CategoryItem>,
    /// The game's recipes that take it, in catalog order.
    pub recipes: Vec<CategoryRecipe>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CategoryItem {
    pub name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
    /// [`is_hidden_name`] and not used by the game's data ([`used_names`]), as the pickers mark it. Members of a category
    /// count as used, so this stays false on the game's own catalogs; kept so the editor applies one rule everywhere.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub hidden: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CategoryRecipe {
    pub name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
}

/// A `0x` id (or a decimal one) as a number, so `0x0D0D0001` and `0x0d0d0001` are one category.
fn id_number(s: &str) -> Option<u32> {
    let t = s.trim();
    match t.strip_prefix("0x").or_else(|| t.strip_prefix("0X")) {
        Some(h) => u32::from_str_radix(h, 16).ok(),
        None => t.parse().ok(),
    }
}

/// The catalog's item categories with their items' display names and the recipes that take each (Pack Studio's category
/// picker). An entry without an id is left out (a recipe could not name it).
pub fn item_categories(cat: &Catalog) -> Vec<ItemCategory> {
    let used = used_names(cat);
    let names: std::collections::HashMap<&str, Option<&str>> =
        cat.sections.get("items").into_iter().flatten().filter_map(|e| Some((e.name.as_deref()?, e.display_name()))).collect();
    let mut by_id: std::collections::HashMap<u32, Vec<CategoryRecipe>> = std::collections::HashMap::new();
    for r in cat.sections.get("recipes").into_iter().flatten() {
        let Some(name) = r.name.clone() else { continue };
        let mut seen = Vec::new();
        for i in r.get("inputs").and_then(Value::as_array).into_iter().flatten() {
            let id = match i.get("category") {
                Some(Value::String(s)) => id_number(s),
                Some(Value::Number(n)) => n.as_u64().and_then(|n| u32::try_from(n).ok()),
                _ => None,
            };
            if let Some(id) = id.filter(|id| !seen.contains(id)) {
                seen.push(id);
                by_id.entry(id).or_default().push(CategoryRecipe { name: name.clone(), display_name: r.display_name().map(str::to_string) });
            }
        }
    }
    cat.sections
        .get("itemCategories")
        .into_iter()
        .flatten()
        .filter_map(|e| {
            let id = e.id.clone()?;
            let items = e
                .get("items")
                .and_then(Value::as_array)
                .into_iter()
                .flatten()
                .filter_map(Value::as_str)
                .map(|n| CategoryItem {
                    name: n.to_string(),
                    display_name: names.get(n).copied().flatten().map(str::to_string),
                    hidden: is_hidden_name(n) && !used.contains(n),
                })
                .collect();
            let recipes = id_number(&id).and_then(|n| by_id.remove(&n)).unwrap_or_default();
            Some(ItemCategory { id, name: e.name.clone(), items, recipes })
        })
        .collect()
}

pub fn search(cat: &Catalog, query: &str, section: Option<&str>, limit: usize) -> Vec<Hit> {
    let limit = if limit == 0 { 50 } else { limit };
    let words: Vec<String> = query.split_whitespace().map(str::to_lowercase).collect();
    let whole = query.trim().to_lowercase();
    let mut ranked: Vec<(u8, Hit)> = Vec::new();
    for (sname, entries) in &cat.sections {
        match section {
            Some(s) if s != sname => continue,
            None if sname == "loca" => continue,
            _ => {}
        }
        for e in entries {
            // a VFX has no name of its own: what else uses it finds it too
            let used_by = ["names", "usedBy"].into_iter().flat_map(|k| e.get(k).and_then(Value::as_array).into_iter().flatten()).filter_map(Value::as_str);
            let fields: Vec<String> = [e.name.as_deref(), e.display_name(), e.id.as_deref(), e.guid.as_deref(), e.get("text").and_then(Value::as_str)]
                .into_iter()
                .flatten()
                .chain(used_by)
                .map(str::to_lowercase)
                .collect();
            if fields.is_empty() || !words.iter().all(|w| fields.iter().any(|f| f.contains(w))) {
                continue;
            }
            let rank = if fields.contains(&whole) {
                0
            } else if fields.iter().any(|f| f.starts_with(&whole)) {
                1
            } else {
                2
            };
            ranked.push((
                rank,
                Hit {
                    section: sname.clone(),
                    name: e.name.clone(),
                    id: e.id.clone(),
                    guid: e.guid.clone(),
                    display_name: e.display_name().map(str::to_string).or_else(|| e.get("text").and_then(Value::as_str).map(str::to_string)),
                },
            ));
        }
    }
    ranked.sort_by_key(|(r, _)| *r); // stable: keeps section and file order within a rank
    ranked.into_iter().take(limit).map(|(_, h)| h).collect()
}

/// `<launcher data dir>/catalog` (Linux `~/.local/share/kiln/catalog`, Windows `%LOCALAPPDATA%\Kiln\catalog`;
/// `$KILN_DATA_DIR/catalog` when that is set). `$KILN_CATALOG` is not applied here: see [`catalog_dir`].
pub fn default_dir() -> Result<PathBuf> {
    Ok(crate::paths::DataDirs::locate()?.root.join("catalog"))
}

/// The folder catalogs are read from and written to: `$KILN_CATALOG` when it names a folder (or a file: its folder),
/// else [`default_dir`].
pub fn catalog_dir() -> Result<PathBuf> {
    if let Some(v) = std::env::var_os("KILN_CATALOG").filter(|v| !v.is_empty()) {
        let p = PathBuf::from(v);
        if p.extension().is_some_and(|x| x == "json") && !p.is_dir() {
            return Ok(p.parent().map(Path::to_path_buf).unwrap_or_default());
        }
        return Ok(p);
    }
    default_dir()
}

/// `<dir>/<side>.json`.
pub fn file_for(dir: &Path, side: &str) -> PathBuf {
    dir.join(format!("{side}.json"))
}

/// The catalog file to read, first hit wins:
/// 1. `explicit` (a file, or a folder holding `<side>.json`);
/// 2. `$KILN_CATALOG` (a file, or a folder);
/// 3. [`default_dir`].
///
/// `side` None = `client.json`, then `server.json`. None when no such file exists.
pub fn find(side: Option<&str>, explicit: Option<&Path>) -> Option<PathBuf> {
    let sides: Vec<&str> = match side {
        Some(s) => vec![s],
        None => SIDES.to_vec(),
    };
    let in_dir = |d: &Path| sides.iter().map(|s| file_for(d, s)).find(|f| f.is_file());
    let try_path = |p: &Path| if p.is_dir() { in_dir(p) } else { p.is_file().then(|| p.to_path_buf()) };
    if let Some(p) = explicit {
        return try_path(p);
    }
    if let Some(v) = std::env::var_os("KILN_CATALOG").filter(|v| !v.is_empty()) {
        return try_path(Path::new(&v));
    }
    default_dir().ok().and_then(|d| in_dir(&d))
}

/// A catalog file compared with the installed game.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatalogStatus {
    pub side: String,
    pub path: PathBuf,
    pub exists: bool,
    /// true: made from exactly the installed data build with the current [`RECIPE`]; false: the game (or the recipe)
    /// changed since, rebuild; None: unknown (no file, no game to compare with, or an unreadable file).
    pub current: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub game: Option<GameInfo>,
    /// The installed game's data build (`.kfc` version's first part), when a game was given.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub game_build: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub generated: Option<String>,
    #[serde(default)]
    pub counts: BTreeMap<String, u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

/// The side of a game folder: "client" (`enshrouded.kfc`) or "server" (`enshrouded_server.kfc`).
pub fn side_of(game_dir: &Path) -> Option<&'static str> {
    if game_dir.join("enshrouded.kfc").is_file() {
        Some("client")
    } else if game_dir.join("enshrouded_server.kfc").is_file() {
        Some("server")
    } else {
        None
    }
}

/// The `.kfc` version string of a game folder (header read only: cheap).
pub fn kfc_version(game_dir: &Path) -> Option<String> {
    let k = ["enshrouded.kfc", "enshrouded_server.kfc"].iter().map(|n| game_dir.join(n)).find(|p| p.is_file())?;
    read_kfc_version(&k).ok()
}

/// The version string at 0x10 of a `.kfc` (same as gameart::kfc::read_version, without needing feature `gameart`).
fn read_kfc_version(path: &Path) -> Result<String> {
    use std::io::{Read, Seek, SeekFrom};
    let bad = |m: &str| Error::new(ErrorCode::Parse, format!("{}: {m}", path.display()));
    let mut f = std::fs::File::open(path).map_err(crate::util::io_at(path, "reading"))?;
    let mut head = [0u8; 0x18];
    f.read_exact(&mut head).map_err(crate::util::io_at(path, "reading"))?;
    if &head[..4] != b"KFC4" {
        return Err(bad("not a KFC4 file"));
    }
    let rel = u32::from_le_bytes(head[0x10..0x14].try_into().unwrap()) as u64;
    let len = u32::from_le_bytes(head[0x14..0x18].try_into().unwrap()) as usize;
    if len == 0 || len > 4096 {
        return Err(bad("bad version string"));
    }
    let mut b = vec![0u8; len];
    f.seek(SeekFrom::Start(0x10 + rel)).map_err(crate::util::io_at(path, "reading"))?;
    f.read_exact(&mut b).map_err(crate::util::io_at(path, "reading"))?;
    Ok(String::from_utf8_lossy(&b).into_owned())
}

/// Per side: the catalog in `dir` (client.json, server.json) and, when `game_dir` is given, whether it is current for
/// that game (only the side of that game is compared; the other side's `current` is None).
pub fn status(dir: &Path, game_dir: Option<&Path>) -> Result<Vec<CatalogStatus>> {
    status_for_games(dir, game_dir.as_slice())
}

/// Like [`status`], comparing each catalog with the first game of its side and reading each catalog only once.
pub fn status_for_games(dir: &Path, games: &[&Path]) -> Result<Vec<CatalogStatus>> {
    let mut out = Vec::new();
    for side in SIDES {
        let game_version = games.iter().copied().find(|g| side_of(g) == Some(side)).and_then(kfc_version);
        let path = file_for(dir, side);
        let exists = path.is_file();
        let mut st = CatalogStatus {
            side: side.to_string(),
            path: path.clone(),
            exists,
            current: None,
            game: None,
            game_build: game_version.as_deref().map(|v| v.split('|').next().unwrap_or("").to_string()),
            generated: None,
            counts: BTreeMap::new(),
            error: None,
        };
        if exists {
            match Catalog::load(&path) {
                Ok(c) => {
                    st.counts = if c.counts.is_empty() { c.counts() } else { c.counts.clone() };
                    st.generated = c.generated.clone();
                    if let Some(v) = &game_version {
                        st.current = Some(c.game.kfc_version.as_deref() == Some(v.as_str()) && c.recipe == Some(RECIPE));
                    }
                    st.game = Some(c.game);
                }
                Err(e) => st.error = Some(e.message),
            }
        }
        out.push(st);
    }
    Ok(out)
}

/// Writes a catalog: `<path>.tmp`, renamed over the file. The layout is diff-friendly and compact: header fields
/// pretty-printed, one entry per line.
pub fn write(path: &Path, cat: &Catalog) -> Result<u64> {
    let text = to_text(cat)?;
    crate::util::write_atomic(path, text.as_bytes())?;
    Ok(text.len() as u64)
}

/// The text [`write`] writes.
pub fn to_text(cat: &Catalog) -> Result<String> {
    let mut head = serde_json::to_value(cat)?;
    let obj = head.as_object_mut().ok_or_else(|| Error::new(ErrorCode::Internal, "catalog is not an object"))?;
    let sections = obj.remove("sections");
    let fields = obj.remove("fields");
    let mut s = String::from("{\n");
    let mut first = true;
    let mut sep = |s: &mut String| {
        if !first {
            s.push_str(",\n");
        }
        first = false;
    };
    for (k, v) in obj.iter() {
        sep(&mut s);
        s.push_str(&format!("  {}: {}", serde_json::to_string(k)?, serde_json::to_string(v)?));
    }
    // entries straight from the structs: `name`, `id`, `guid` lead each line (a Value would sort the keys)
    fn block<T: Serialize>(s: &mut String, key: &str, m: &BTreeMap<String, Vec<T>>) -> Result<()> {
        s.push_str(&format!("  \"{key}\": {{"));
        for (i, (name, list)) in m.iter().enumerate() {
            s.push_str(if i == 0 { "\n" } else { ",\n" });
            s.push_str(&format!("    {}: [", serde_json::to_string(name)?));
            for (j, e) in list.iter().enumerate() {
                s.push_str(if j == 0 { "\n      " } else { ",\n      " });
                s.push_str(&serde_json::to_string(e)?);
            }
            s.push_str(if list.is_empty() { "]" } else { "\n    ]" });
        }
        s.push_str(if m.is_empty() { "}" } else { "\n  }" });
        Ok(())
    }
    let _ = (sections, fields);
    sep(&mut s);
    block(&mut s, "sections", &cat.sections)?;
    if !cat.fields.is_empty() {
        sep(&mut s);
        block(&mut s, "fields", &cat.fields)?;
    }
    s.push_str("\n}\n");
    Ok(s)
}

/// `0x%08x`.
pub fn hex_id(v: u32) -> String {
    format!("0x{v:08x}")
}
