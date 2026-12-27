// SPDX-License-Identifier: MIT
//! A character's look in its save, for the save editor's Appearance tab (launcher/src/editor/kiln/Appearance.jsx).
//!
//! The first bytes of the `player_character` block are the game's appearance (Kiln.Visuals `CharacterLook` is the
//! reference; docs/kiln/services/appearance.md "The byte forms"): u8 body type (0 female, 1 male), then u32 voice,
//! preset, hairstyle item, beard item, hair colour, beard colour, skin colour, eyebrow colour and eye colour
//! (little-endian ids; 0: none), then u8 new proportions: 38 bytes, 37 before character revision 5. The browser's
//! codec (launcher/src/editor/shared/character-look.mjs) writes them; this module is the same codec, and the write
//! guard: a look the editor changes must stay one the game draws without a mod (owner pick D1, 2026-12-18), so a
//! changed field must be an id of the game's own lists (Kiln.Visuals' table, Data/character-looks.tsv).
//!
//! Kiln's look layer (a mod's hairstyle, colour, preset or body that the game's bytes cannot hold, the body size and
//! custom body parts) is the character's carried data, `mods["kiln-looks"].look` of
//! `<game>/kiln/data/characters/<id>.json` (the sidecar editor_storage reads). The editor puts mod looks in and takes
//! them out as Kiln's `Appearance.Set` does (the layer holds what the bytes can't; the bytes keep a game look under it),
//! so [`write_for_install`] writes the save and the layer together: both files compared with what the editor read, both
//! backed up, the sidecar's own bytes kept (only its `revision` and the layer change; a character without Kiln data gets
//! a new sidecar), sidecar first.

use crate::game::GameInstall;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::{BTreeMap, HashSet};
use std::path::Path;
use std::sync::OnceLock;
use super::editor;
use super::editor_storage::{character_id, member, rev, same_guid, sidecar_path, span};

pub const LOOK_SIZE: usize = 38;
pub const OLD_LOOK_SIZE: usize = 37;

/// A look field, in byte order.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Field { Body, Voice, Preset, Hair, Beard, HairColor, BeardColor, Skin, EyeBrows, Eyes }

impl Field {
    /// The u32 fields, in byte order (after the body byte).
    pub const IDS: [Field; 9] = [Field::Voice, Field::Preset, Field::Hair, Field::Beard, Field::HairColor, Field::BeardColor,
        Field::Skin, Field::EyeBrows, Field::Eyes];
    pub const ALL: [Field; 10] = [Field::Body, Field::Voice, Field::Preset, Field::Hair, Field::Beard, Field::HairColor,
        Field::BeardColor, Field::Skin, Field::EyeBrows, Field::Eyes];

    /// The launcher's name (character-look.mjs).
    pub fn name(self) -> &'static str {
        match self {
            Field::Body => "body", Field::Voice => "voice", Field::Preset => "preset", Field::Hair => "hair", Field::Beard => "beard",
            Field::HairColor => "hairColor", Field::BeardColor => "beardColor", Field::Skin => "skin", Field::EyeBrows => "eyeBrows",
            Field::Eyes => "eyes",
        }
    }

    /// The look layer's JSON name (Kiln.Visuals LookOverlayValue, serialized by Kiln.Saves with default options).
    pub fn layer_name(self) -> &'static str {
        match self {
            Field::Body => "Body", Field::Voice => "Voice", Field::Preset => "Preset", Field::Hair => "Hair", Field::Beard => "Beard",
            Field::HairColor => "HairColor", Field::BeardColor => "BeardColor", Field::Skin => "Skin", Field::EyeBrows => "EyeBrows",
            Field::Eyes => "Eyes",
        }
    }

    fn index(self) -> usize { Field::IDS.iter().position(|f| *f == self).unwrap_or(usize::MAX) }
}

/// The game's look bytes.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct CharacterLook {
    pub body: u8,
    /// [`Field::IDS`] in order.
    pub ids: [u32; 9],
    /// The 38th byte (false in a 37-byte look).
    pub new_proportions: bool,
}

impl CharacterLook {
    /// The look's size in a `player_character` block of this revision.
    pub fn size_for(revision: u32) -> usize { if revision >= 5 { LOOK_SIZE } else { OLD_LOOK_SIZE } }

    pub fn decode(b: &[u8]) -> Result<Self> {
        if b.len() != LOOK_SIZE && b.len() != OLD_LOOK_SIZE { return Err(Error::invalid("a look is 37 or 38 bytes")); }
        let mut ids = [0u32; 9];
        for (i, id) in ids.iter_mut().enumerate() {
            *id = u32::from_le_bytes([b[1 + 4 * i], b[2 + 4 * i], b[3 + 4 * i], b[4 + 4 * i]]);
        }
        Ok(Self { body: b[0], ids, new_proportions: b.len() == LOOK_SIZE && b[37] != 0 })
    }

    pub fn encode(&self, size: usize) -> Result<Vec<u8>> {
        if size != LOOK_SIZE && size != OLD_LOOK_SIZE { return Err(Error::invalid("a look is 37 or 38 bytes")); }
        let mut out = Vec::with_capacity(size);
        out.push(self.body);
        for id in self.ids { out.extend_from_slice(&id.to_le_bytes()); }
        if size == LOOK_SIZE { out.push(u8::from(self.new_proportions)); }
        Ok(out)
    }

    pub fn get(&self, field: Field) -> u32 {
        match field { Field::Body => u32::from(self.body), f => self.ids[f.index()] }
    }
}

/// The game's own lists, from Kiln.Visuals' table (one game build's; tools/kfc/kfc/characterlooks.py makes it).
pub struct LookCatalog {
    presets: HashSet<u32>,
    voices: HashSet<u32>,
    hairstyles: HashSet<u32>,
    beards: HashSet<u32>,
    hair_colours: HashSet<u32>,
    skin: HashSet<u32>,
    eyes: HashSet<u32>,
    eyebrows: HashSet<u32>,
}

const TABLE: &str = include_str!("../../../../managed/services/Kiln.Visuals/Data/character-looks.tsv");

impl LookCatalog {
    /// Kiln.Visuals' table (`kind  number  id  knowledge  ...` rows; `#` lines are comments).
    pub fn parse(tsv: &str) -> Result<Self> {
        let mut c = LookCatalog { presets: HashSet::new(), voices: HashSet::new(), hairstyles: HashSet::new(), beards: HashSet::new(),
            hair_colours: HashSet::new(), skin: HashSet::new(), eyes: HashSet::new(), eyebrows: HashSet::new() };
        for line in tsv.lines().map(|l| l.trim_end_matches('\r')).filter(|l| !l.is_empty() && !l.starts_with('#')) {
            let f: Vec<&str> = line.split('\t').collect();
            let id = f.get(2).and_then(|h| u32::from_str_radix(h, 16).ok())
                .ok_or_else(|| Error::new(ErrorCode::Parse, format!("character looks: bad row {line:?}")))?;
            let set = match f[0] {
                "preset" => &mut c.presets,
                "voice" => &mut c.voices,
                "hairstyle" => &mut c.hairstyles,
                "beard" => &mut c.beards,
                "hair" => &mut c.hair_colours,
                "skin" => &mut c.skin,
                "eyes" => &mut c.eyes,
                "eyebrows" => &mut c.eyebrows,
                _ => continue,
            };
            set.insert(id);
        }
        if c.presets.is_empty() || c.voices.is_empty() || c.skin.is_empty() {
            return Err(Error::new(ErrorCode::Parse, "character looks: no presets, voices or skin colours"));
        }
        Ok(c)
    }

    /// The table this launcher was built with.
    pub fn shipped() -> &'static LookCatalog {
        static CATALOG: OnceLock<LookCatalog> = OnceLock::new();
        CATALOG.get_or_init(|| LookCatalog::parse(TABLE).expect("managed/services/Kiln.Visuals/Data/character-looks.tsv"))
    }

    /// Whether the game draws `value` for `field` without a mod: body 0 or 1; one of its presets (none draws no body);
    /// a voice, hairstyle, beard or colour of its lists, or none (0). Mirrors Kiln.Visuals' split.
    pub fn knows(&self, field: Field, value: u32) -> bool {
        let list = match field {
            Field::Body => return value <= 1,
            Field::Preset => return self.presets.contains(&value),
            Field::Voice => &self.voices,
            Field::Hair => &self.hairstyles,
            Field::Beard => &self.beards,
            Field::HairColor | Field::BeardColor => &self.hair_colours,
            Field::Skin => &self.skin,
            Field::EyeBrows => &self.eyebrows,
            Field::Eyes => &self.eyes,
        };
        value == 0 || list.contains(&value)
    }

    /// The fields changed from `before` to `after` that the game cannot draw. A field the save already had is the game's
    /// own (it wrote it), whatever this table knows.
    pub fn undrawable(&self, before: &CharacterLook, after: &CharacterLook) -> Vec<Field> {
        Field::ALL.into_iter().filter(|f| before.get(*f) != after.get(*f) && !self.knows(*f, after.get(*f))).collect()
    }
}

fn u32_at(b: &[u8], at: usize) -> Option<u32> {
    b.get(at..at.checked_add(4)?).map(|s| u32::from_le_bytes([s[0], s[1], s[2], s[3]]))
}

/// The look in an SV2C character save, and the `player_character` block's revision.
pub fn save_look(save: &[u8]) -> Result<(CharacterLook, u32)> {
    let bad = |what: &str| Error::new(ErrorCode::Parse, format!("character save: {what}"));
    if save.len() < 0x30 || &save[..4] != b"SV2C" { return Err(bad("SV2C header missing")); }
    let dir = (u32_at(save, 0x28).ok_or_else(|| bad("header"))? as usize).checked_add(40).ok_or_else(|| bad("directory"))?;
    let count = u32_at(save, 0x2c).ok_or_else(|| bad("header"))? as usize;
    for i in 0..count.min(4096) {
        let e = dir.checked_add(20 * i).ok_or_else(|| bad("directory"))?;
        let (Some(name_rel), Some(name_len), Some(off), Some(size)) = (u32_at(save, e), u32_at(save, e + 4), u32_at(save, e + 8), u32_at(save, e + 12))
        else { return Err(bad("directory")) };
        let name_at = e.checked_add(name_rel as usize).ok_or_else(|| bad("directory"))?;
        let name = save.get(name_at..name_at.saturating_add(name_len as usize)).ok_or_else(|| bad("block name"))?;
        if name != b"player_character" { continue; }
        let raw = save.get(off as usize..(off as usize).saturating_add(size as usize)).ok_or_else(|| bad("block outside the file"))?;
        if raw.len() < 14 || &raw[..4] != b"S2BH" { return Err(bad("player_character has no S2BH head")); }
        let revision = u32_at(raw, 10).ok_or_else(|| bad("block head"))?;
        let payload = if raw[9] == 1 { editor::zstd_decompress(&raw[14..])? } else { raw[14..].to_vec() };
        let n = CharacterLook::size_for(revision);
        let look = CharacterLook::decode(payload.get(..n).ok_or_else(|| bad("truncated character record"))?)?;
        return Ok((look, revision));
    }
    Err(bad("no player_character block"))
}

/// The save editor's write guard: refuses a save whose look changed to one the game cannot draw. Saves that hold no
/// readable look (not a character's, or the zstd feature is off) are left to the editor's other checks.
pub fn check_write(old: &[u8], new: &[u8]) -> Result<()> {
    let Ok((before, old_revision)) = save_look(old) else { return Ok(()) };
    let (after, new_revision) = save_look(new).map_err(|e| Error::invalid(format!("the new save has no readable character look: {}", e.message)))?;
    if old_revision != new_revision { return Err(Error::invalid("the character's revision changed")); }
    let bad = LookCatalog::shipped().undrawable(&before, &after);
    if bad.is_empty() { return Ok(()); }
    let names: Vec<&str> = bad.iter().map(|f| f.name()).collect();
    Err(Error::new(ErrorCode::Refused, format!("the game cannot draw this look without a mod ({}); pick from the game's own looks", names.join(", "))))
}

// ---- the look layer ----

/// Kiln's body size in the layer (Kiln.Visuals LookShapeValue, BodyShape): `Height` (1: the game's), and the other
/// factors, each following the height when unset (None). Members a newer Kiln adds are kept as they are (`rest`).
#[derive(Clone, Debug, PartialEq)]
pub struct LookShape {
    pub height: f64,
    /// Width, Labels, Colliders, Step, Camera ([`SHAPE_FACTORS`] after Height).
    pub factors: [Option<f64>; 5],
    /// Members of the shape this launcher doesn't know, as read.
    pub rest: serde_json::Map<String, Value>,
}

/// LookShapeValue's members, in order.
pub const SHAPE_FACTORS: [&str; 6] = ["Height", "Width", "Labels", "Colliders", "Step", "Camera"];
/// The factors the editor writes: the profile editor's and Kiln's range is any factor above 0; this keeps a written one
/// a float every runtime reads.
const SHAPE_MIN: f64 = 0.01;
const SHAPE_MAX: f64 = 100.0;

impl LookShape {
    fn read(value: &Value) -> Result<Option<Self>> {
        let bad = || Error::invalid("invalid Kiln body size");
        let obj = match value {
            Value::Null => return Ok(None),
            Value::Object(o) => o,
            _ => return Err(bad()),
        };
        let num = |v: Option<&Value>| -> Result<Option<f64>> {
            match v {
                None | Some(Value::Null) => Ok(None),
                Some(v) => v.as_f64().map(Some).ok_or_else(bad),
            }
        };
        let get = |name: &str| obj.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v);
        let mut factors = [None; 5];
        for (i, f) in factors.iter_mut().enumerate() {
            *f = num(get(SHAPE_FACTORS[i + 1]))?;
        }
        let rest = obj.iter().filter(|(k, _)| !SHAPE_FACTORS.iter().any(|f| k.eq_ignore_ascii_case(f))).map(|(k, v)| (k.clone(), v.clone())).collect();
        Ok(Some(LookShape { height: num(get("Height"))?.unwrap_or(1.0), factors, rest }))
    }

    /// Every factor finite and in the range a runtime reads.
    fn valid(&self) -> bool {
        std::iter::once(Some(self.height)).chain(self.factors).flatten().all(|v| v.is_finite() && (SHAPE_MIN..=SHAPE_MAX).contains(&v))
    }

    /// The JSON Kiln writes (every factor, null when unset), then the members this launcher doesn't know.
    fn to_json(&self) -> String {
        let n = |v: Option<f64>| v.map_or("null".to_owned(), |f| serde_json::Number::from_f64(f).map_or("null".to_owned(), |n| n.to_string()));
        let mut out = format!("{{\"Height\":{}", n(Some(self.height)));
        for (i, f) in self.factors.iter().enumerate() {
            out.push_str(&format!(",\"{}\":{}", SHAPE_FACTORS[i + 1], n(*f)));
        }
        for (k, v) in &self.rest {
            out.push_str(&format!(",{}:{}", serde_json::to_string(k).unwrap_or_default(), v));
        }
        out.push('}');
        out
    }
}

/// Kiln's look layer: a body type other than 0 and 1 (None: the game's), [`Field::IDS`] (0: the game's field), the body
/// size (`Shape`, None: the game's), the custom body parts (`Parts`, Kiln.Visuals LookOverlayValue: a BodyPartSlot name
/// -> its item, 0 hides the slot; None: none) and the parts in mods' places (`Places`: a place's full name -> [`LookPlace`];
/// None: none; since Kiln 0.2.0-dev.33.34). Any field a newer Kiln adds is not read: it stays as it is, byte for byte, and
/// so does `Regions` (the regions of the body a mod's code hides).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct LookLayer { pub body: Option<u8>, pub ids: [u32; 9], pub shape: Option<LookShape>, pub parts: Option<BTreeMap<String, u32>>,
    pub places: Option<BTreeMap<String, LookPlace>> }

/// What one place wears (Kiln.Visuals LookPlaceValue): the part's item and its up to three colours (0xRRGGBB; unset: the
/// character's own). Members a newer Kiln adds are kept as they are (`rest`).
#[derive(Clone, Debug, PartialEq)]
pub struct LookPlace {
    pub part: u32,
    /// Empty when no colour is set.
    pub colors: Vec<Option<u32>>,
    pub rest: serde_json::Map<String, Value>,
}

impl LookPlace {
    fn read(value: &Value) -> Result<Self> {
        let bad = || Error::invalid("invalid Kiln look layer");
        let number = |v: &Value| v.as_u64().and_then(|n| u32::try_from(n).ok()).ok_or_else(bad);
        let mut place = LookPlace { part: 0, colors: Vec::new(), rest: Default::default() };
        for (k, v) in value.as_object().ok_or_else(bad)? {
            if k.eq_ignore_ascii_case("part") {
                place.part = number(v)?;
            } else if k.eq_ignore_ascii_case("colors") {
                match v {
                    Value::Null => {}
                    Value::Array(list) => {
                        for c in list {
                            place.colors.push(if c.is_null() { None } else { Some(number(c)?) });
                        }
                    }
                    _ => return Err(bad()),
                }
            } else {
                place.rest.insert(k.clone(), v.clone());
            }
        }
        if place.colors.iter().all(Option::is_none) {
            place.colors.clear();
        } else if place.colors.len() < 3 {
            place.colors.resize(3, None);
        }
        Ok(place)
    }

    fn to_json(&self) -> String {
        let mut out = format!("{{\"part\":{}", self.part);
        if !self.colors.is_empty() {
            let colors: Vec<String> = self.colors.iter().map(|c| c.map_or("null".to_owned(), |c| c.to_string())).collect();
            out.push_str(&format!(",\"colors\":[{}]", colors.join(",")));
        }
        for (k, v) in &self.rest {
            out.push_str(&format!(",{}:{}", serde_json::to_string(k).unwrap_or_default(), v));
        }
        out.push('}');
        out
    }
}

/// The layer's members that hold the custom body parts and the body size.
const PARTS: &str = "Parts";
const SHAPE: &str = "Shape";
const PLACES: &str = "Places";
/// The members the layer writes only when they are set.
const OPTIONAL: [&str; 3] = [SHAPE, PARTS, PLACES];
/// The body part slots a layer's `Parts` names (Kiln.Visuals BodyPartSlot; hair and beard have fields of their own).
pub const PART_SLOTS: [&str; 13] =
    ["Head", "EyeBrow", "Neck", "Collar", "Chest", "Waist", "Crotch", "UpperArms", "LowerArms", "Hands", "UpperLegs", "LowerLegs", "Feet"];

impl LookLayer {
    pub fn is_empty(&self) -> bool {
        self.body.is_none() && self.ids.iter().all(|v| *v == 0) && self.shape.is_none() && self.parts.as_ref().is_none_or(BTreeMap::is_empty)
            && self.places.as_ref().is_none_or(BTreeMap::is_empty)
    }

    /// The layer in `value` (an object of LookOverlayValue's fields, names in any case; missing: 0 / null).
    pub fn read(value: &Value) -> Result<Self> {
        let bad = || Error::invalid("invalid Kiln look layer");
        let obj = value.as_object().ok_or_else(bad)?;
        let get = |name: &str| obj.iter().find(|(k, _)| k.eq_ignore_ascii_case(name)).map(|(_, v)| v);
        let mut layer = LookLayer::default();
        match get("Body") {
            None | Some(Value::Null) => {}
            Some(v) => layer.body = Some(v.as_u64().and_then(|b| u8::try_from(b).ok()).ok_or_else(bad)?),
        }
        for (i, f) in Field::IDS.iter().enumerate() {
            layer.ids[i] = match get(f.layer_name()) {
                None => 0,
                Some(v) => v.as_u64().and_then(|n| u32::try_from(n).ok()).ok_or_else(bad)?,
            };
        }
        if let Some(s) = get(SHAPE) {
            layer.shape = LookShape::read(s)?;
        }
        match get(PARTS) {
            None | Some(Value::Null) => {}
            Some(Value::Object(m)) => {
                let mut parts = BTreeMap::new();
                for (slot, item) in m {
                    parts.insert(slot.clone(), item.as_u64().and_then(|n| u32::try_from(n).ok()).ok_or_else(bad)?);
                }
                if !parts.is_empty() { layer.parts = Some(parts); }
            }
            Some(_) => return Err(bad()),
        }
        match get(PLACES) {
            None | Some(Value::Null) => {}
            Some(Value::Object(m)) => {
                let places = m.iter().map(|(name, v)| Ok((name.clone(), LookPlace::read(v)?))).collect::<Result<BTreeMap<_, _>>>()?;
                if !places.is_empty() { layer.places = Some(places); }
            }
            Some(_) => return Err(bad()),
        }
        Ok(layer)
    }

    /// What a runtime reads of a layer the editor writes: a changed body size has every factor in range, and every body
    /// part slot it adds or changes is one Kiln knows (a slot `before` has, as it is, stays whatever its name).
    fn check_new(&self, before: &LookLayer) -> Result<()> {
        if self.shape.as_ref().is_some_and(|s| before.shape.as_ref() != Some(s) && !s.valid()) {
            return Err(Error::invalid(format!("a body size factor is between {SHAPE_MIN} and {SHAPE_MAX}")));
        }
        for (slot, item) in self.parts.iter().flatten() {
            let kept = before.parts.iter().flatten().any(|(s, i)| s.eq_ignore_ascii_case(slot) && i == item);
            if !kept && !PART_SLOTS.iter().any(|s| s.eq_ignore_ascii_case(slot)) {
                return Err(Error::invalid(format!("\"{slot}\" is no body part slot Kiln's look layer has")));
            }
        }
        // a new or changed place is a mod's ("mod:place"), wears a part and names colours as 0xRRGGBB; one `before` has, as
        // it is, stays
        for (name, place) in self.places.iter().flatten() {
            if before.places.as_ref().and_then(|p| p.get(name)) == Some(place) { continue; }
            if !name.split_once(':').is_some_and(|(m, n)| !m.is_empty() && !n.is_empty()) {
                return Err(Error::invalid(format!("\"{name}\" is no name of a mod's place (mod:place)")));
            }
            if place.part == 0 {
                return Err(Error::invalid(format!("the place {name} names no part")));
            }
            if place.colors.iter().flatten().any(|c| *c > 0x00ff_ffff) {
                return Err(Error::invalid(format!("a colour of the place {name} is not 0xRRGGBB")));
            }
        }
        Ok(())
    }

    /// The `Parts` member's JSON (None: no parts, the member is not written).
    fn parts_json(&self) -> Option<String> {
        self.parts.as_ref().filter(|p| !p.is_empty()).map(|p| serde_json::to_string(p).unwrap_or_else(|_| "{}".into()))
    }

    /// The `Places` member's JSON (None: no places, the member is not written).
    fn places_json(&self) -> Option<String> {
        self.places.as_ref().filter(|p| !p.is_empty()).map(|p| {
            let members: Vec<String> = p.iter().map(|(name, v)| format!("{}:{}", serde_json::to_string(name).unwrap_or_default(), v.to_json())).collect();
            format!("{{{}}}", members.join(","))
        })
    }

    /// The JSON of one of the [`OPTIONAL`] members (None: not written).
    fn optional_json(&self, name: &str) -> Option<String> {
        match name {
            SHAPE => self.shape.as_ref().map(LookShape::to_json),
            PARTS => self.parts_json(),
            _ => self.places_json(),
        }
    }

    /// A field's JSON value (`Body`: null when unset).
    fn value_json(&self, field: Field) -> String {
        match field {
            Field::Body => self.body.map_or("null".to_owned(), |b| b.to_string()),
            f => self.ids[f.index()].to_string(),
        }
    }

    /// The JSON Kiln writes: every field, `Body` null when unset, `Shape`, `Parts` and `Places` only when set.
    pub fn to_json(&self) -> String {
        let mut out = format!("{{\"Body\":{}", self.body.map_or("null".to_owned(), |b| b.to_string()));
        for (i, f) in Field::IDS.iter().enumerate() { out.push_str(&format!(",\"{}\":{}", f.layer_name(), self.ids[i])); }
        if let Some(shape) = &self.shape { out.push_str(&format!(",\"{SHAPE}\":{}", shape.to_json())); }
        if let Some(parts) = self.parts_json() { out.push_str(&format!(",\"{PARTS}\":{parts}")); }
        if let Some(places) = self.places_json() { out.push_str(&format!(",\"{PLACES}\":{places}")); }
        out.push('}');
        out
    }
}

/// The save and the new look layer, as the editor sends them.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LookWriteRequest {
    pub path: String,
    pub game_id: String,
    /// The save and the sidecar as the editor read them (None: the character had no Kiln data): either one changed since
    /// is a refusal (read it again).
    pub expected_save: Vec<u8>,
    #[serde(default)]
    pub expected_sidecar: Option<String>,
    pub data: Vec<u8>,
    /// The layer's new value (LookOverlayValue JSON); None or empty takes the layer out (Kiln removes the key when it is
    /// empty).
    pub look: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct LookWriteResult { pub backup: String }

/// The members of the object at `at`: (key, key start, value start, value end). Only for text serde_json accepted.
fn members(text: &str, at: usize) -> Result<Vec<(String, usize, usize, usize)>> {
    let b = text.as_bytes();
    if b.get(at) != Some(&b'{') { return Err(Error::invalid("sidecar: not an object")); }
    let (mut i, mut out) = (span::ws(b, at + 1), Vec::new());
    while b[i] == b'"' {
        let name_end = span::string_end(b, i);
        let name: String = serde_json::from_str(&text[i..name_end])?;
        let start = span::ws(b, span::ws(b, name_end) + 1);
        let end = span::value_end(b, start);
        out.push((name, i, start, end));
        i = span::ws(b, end);
        if b[i] == b',' { i = span::ws(b, i + 1); }
    }
    Ok(out)
}

/// The value span of the member `key` of the object at `at`, if it has one (a repeated key is refused, as [`member`]).
fn find_member(text: &str, at: usize, key: &str) -> Result<Option<(usize, usize)>> {
    let found: Vec<_> = members(text, at)?.into_iter().filter(|m| m.0 == key).collect();
    match found.as_slice() {
        [] => Ok(None),
        [m] => Ok(Some((m.2, m.3))),
        _ => Err(Error::invalid(format!("sidecar has no single \"{key}\" member"))),
    }
}

/// An object's value span, or an error naming it: the sidecar's `mods` and `kiln-looks` are objects.
fn object_at(text: &str, at: Option<(usize, usize)>, what: &str) -> Result<Option<(usize, usize)>> {
    match at {
        Some(s) if text.as_bytes()[s.0] != b'{' => Err(Error::invalid(format!("sidecar: {what} is not an object"))),
        s => Ok(s),
    }
}

/// The span to cut to take the member `key` out of the object at `at` (with one of its commas).
fn cut_member(text: &str, at: usize, key: &str) -> Result<(usize, usize)> {
    let list = members(text, at)?;
    let k = list.iter().position(|m| m.0 == key).ok_or_else(|| Error::invalid(format!("sidecar has no \"{key}\" member")))?;
    Ok(if k + 1 < list.len() { (list[k].1, list[k + 1].1) } else if k > 0 { (list[k - 1].3, list[k].3) } else { (list[k].1, list[k].3) })
}

/// The spans to cut to take the members `keys` out of the object at `at`: neighbours at once, with the commas that go with
/// them (cut one by one, the last member and the one before it would overlap).
fn cut_members(text: &str, at: usize, keys: &[&str]) -> Result<Vec<(usize, usize)>> {
    let list = members(text, at)?;
    let gone = |i: usize| keys.contains(&list[i].0.as_str());
    let (mut i, mut out) = (0, Vec::new());
    while i < list.len() {
        if !gone(i) { i += 1; continue; }
        let mut j = i;
        while j + 1 < list.len() && gone(j + 1) { j += 1; }
        out.push(if j + 1 < list.len() { (list[i].1, list[j + 1].1) } else if i > 0 { (list[i - 1].3, list[j].3) } else { (list[i].1, list[j].3) });
        i = j + 1;
    }
    Ok(out)
}

/// The edit that adds the member `key: value` at the end of the object at `at`.
fn add_member(text: &str, at: usize, key: &str, value: &str) -> Result<(usize, usize, String)> {
    let key = serde_json::to_string(key)?;
    Ok(match members(text, at)?.last() {
        Some(last) => (last.3, last.3, format!(", {key}: {value}")),
        None => (at + 1, at + 1, format!("{key}: {value}")),
    })
}

/// The layer field a member name is (Kiln reads them in any case), or None for a field this launcher doesn't know.
fn layer_field(key: &str) -> Option<Field> { Field::ALL.into_iter().find(|f| key.eq_ignore_ascii_case(f.layer_name())) }

/// Which of the [`OPTIONAL`] members a member name is, in any case.
fn optional_member(key: &str) -> Option<&'static str> { OPTIONAL.into_iter().find(|n| key.eq_ignore_ascii_case(n)) }

/// A layer member this launcher reads and writes: a look field, the body size, the body parts or the places.
fn known_member(key: &str) -> bool { layer_field(key).is_some() || optional_member(key).is_some() }

/// A new sidecar for a character that has none: CharacterSync's envelope with only the look layer.
fn new_sidecar(id: &str, layer: &LookLayer) -> String {
    format!("{{\n  \"format\": 1,\n  \"character\": \"{id}\",\n  \"revision\": 1,\n  \"mods\": {{\"kiln-looks\": {{\"look\": {}}}}}\n}}\n", layer.to_json())
}

/// The new sidecar (None: nothing to change): the original bytes (`text`; None: the character has none yet, a new one is
/// made) with the top-level `revision` one higher and `mods["kiln-looks"].look` set to `layer` (taken out when None or
/// empty; `kiln-looks` with it when nothing else is left in it; `mods`, `kiln-looks` and `look` added when missing). A
/// layer that holds a field this launcher doesn't know (a newer Kiln's) keeps it, byte for byte: then only the known
/// fields change in place (added at its end, taken out) and the layer stays, as only Kiln can tell whether the rest is
/// empty.
fn build_sidecar(text: Option<&str>, id: &str, layer: Option<&LookLayer>) -> Result<Option<String>> {
    let layer = layer.filter(|l| !l.is_empty());
    let Some(text) = text else {
        let Some(l) = layer else { return Ok(None) };
        l.check_new(&LookLayer::default())?;
        let out = new_sidecar(id, l);
        let next: Value = serde_json::from_str(&out)?;
        if LookLayer::read(&next["mods"]["kiln-looks"]["look"])? != *l {
            return Err(Error::new(ErrorCode::Internal, "the new look layer reads back otherwise"));
        }
        return Ok(Some(out));
    };
    let old: Value = serde_json::from_str(text)?;
    if old["format"] != 1 || !same_guid(&old["character"], id) {
        return Err(Error::invalid("sidecar character or format does not match"));
    }
    let root = span::ws(text.as_bytes(), 0);
    let mods = object_at(text, find_member(text, root, "mods")?, "mods")?;
    let looks = match mods { Some(m) => object_at(text, find_member(text, m.0, "kiln-looks")?, "kiln-looks")?, None => None };
    let look = match looks { Some(k) => find_member(text, k.0, "look")?, None => None };
    // the layer as it is: an object (a null or missing one is none)
    let look = look.filter(|l| text.as_bytes()[l.0] != b'n');
    let before = match look {
        Some(l) => LookLayer::read(&serde_json::from_str(&text[l.0..l.1])?)
            .map_err(|_| Error::new(ErrorCode::Refused, "this character's Kiln look layer can't be read; read it again"))?,
        None => LookLayer::default(),
    };
    if let Some(l) = layer {
        l.check_new(&before)?;
    }
    if layer.is_none() && look.is_none() {
        return Ok(None);
    }
    // CharacterSync's own counter: a server takes a carried copy whose revision is higher than its own.
    let envelope = rev(&old["revision"])? + 1;
    rev(&envelope.into())?;
    let mut edits: Vec<(usize, usize, String)> = vec![{
        let r = member(text, root, "revision")?;
        (r.0, r.1, envelope.to_string())
    }];
    match (look, layer) {
        (Some(look), _) if members(text, look.0)?.iter().any(|m| !known_member(&m.0)) => {
            let new = layer.cloned().unwrap_or_default();
            // each known member's value in place, the body size, parts and places taken out when unset and added when new
            let fields = members(text, look.0)?;
            let has = |name: &str| fields.iter().any(|m| m.0.eq_ignore_ascii_case(name));
            let mut gone: Vec<&str> = Vec::new();
            for (key, _, start, end) in &fields {
                if let Some(f) = layer_field(key) {
                    edits.push((*start, *end, new.value_json(f)));
                } else if let Some(name) = optional_member(key) {
                    match new.optional_json(name) {
                        Some(v) => edits.push((*start, *end, v)),
                        None => gone.push(key),
                    }
                }
            }
            for (a, b) in cut_members(text, look.0, &gone)? { edits.push((a, b, String::new())); }
            let mut added = String::new();
            for f in Field::ALL {
                let unset = if f == Field::Body { new.body.is_none() } else { new.ids[f.index()] == 0 };
                if !has(f.layer_name()) && !unset {
                    added.push_str(&format!(", \"{}\": {}", f.layer_name(), new.value_json(f)));
                }
            }
            for name in OPTIONAL {
                if let (false, Some(v)) = (has(name), new.optional_json(name)) {
                    added.push_str(&format!(", \"{name}\": {v}"));
                }
            }
            if !added.is_empty() {
                // after the last member (the layer has one: an unknown one)
                let end = fields.last().map(|m| m.3).unwrap_or(look.0 + 1);
                edits.push((end, end, added));
            }
        }
        (Some(look), Some(l)) => edits.push((look.0, look.1, l.to_json())),
        (Some(_), None) => {
            let (m, k) = (mods.unwrap_or_default(), looks.unwrap_or_default());
            let (a, b) = if members(text, k.0)?.len() == 1 { cut_member(text, m.0, "kiln-looks")? } else { cut_member(text, k.0, "look")? };
            edits.push((a, b, String::new()));
        }
        (None, Some(l)) => {
            let value = l.to_json();
            edits.push(match (mods, looks) {
                (_, Some(k)) => match find_member(text, k.0, "look")? {
                    // a null layer: replaced
                    Some(n) => (n.0, n.1, value),
                    None => add_member(text, k.0, "look", &value)?,
                },
                (Some(m), None) => add_member(text, m.0, "kiln-looks", &format!("{{\"look\": {value}}}"))?,
                (None, _) => add_member(text, root, "mods", &format!("{{\"kiln-looks\": {{\"look\": {value}}}}}"))?,
            });
        }
        (None, None) => unreachable!(),
    }
    edits.sort_by_key(|e| e.0);
    let mut out = String::with_capacity(text.len() + 256);
    let mut at = 0;
    for (start, end, value) in edits {
        out.push_str(&text[at..start]);
        out.push_str(&value);
        at = end;
    }
    out.push_str(&text[at..]);
    // The result: the same document but for the revision and the layer's known fields, which are `layer`'s.
    let next: Value = serde_json::from_str(&out)?;
    let rest = |v: &Value| -> Value {
        let mut v = v.clone();
        if let Some(o) = v.as_object_mut() {
            o.remove("revision");
            let mods_empty = o.get_mut("mods").and_then(Value::as_object_mut).map(|mods| {
                let empty = mods.get_mut("kiln-looks").and_then(Value::as_object_mut).map(|l| {
                    let unknown = l.get_mut("look").and_then(Value::as_object_mut).map(|look| {
                        look.retain(|k, _| !known_member(k));
                        !look.is_empty()
                    });
                    if unknown != Some(true) { l.remove("look"); }
                    l.is_empty()
                });
                if empty == Some(true) { mods.remove("kiln-looks"); }
                mods.is_empty()
            });
            if mods_empty == Some(true) { o.remove("mods"); }
        }
        v
    };
    let written = match &next["mods"]["kiln-looks"]["look"] { Value::Null => LookLayer::default(), v => LookLayer::read(v)? };
    if rest(&old) != rest(&next) || rev(&next["revision"])? != envelope || written != layer.cloned().unwrap_or_default() {
        return Err(Error::new(ErrorCode::Internal, "the look layer edit changed other data"));
    }
    Ok(Some(out))
}

/// A file's bytes, or None when there is none.
fn read_if_there(p: &Path) -> Result<Option<Vec<u8>>> {
    match std::fs::read(p) {
        Ok(b) => Ok(Some(b)),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e.into()),
    }
}

/// Writes the edited save and the new look layer of `install`'s sidecar (see the module doc). Refuses while the game
/// runs, when either file changed since the editor read it, or when the save's look is one the game cannot draw.
pub fn write_for_install(install: &GameInstall, r: &LookWriteRequest) -> Result<LookWriteResult> {
    let running = || -> Result<()> {
        if crate::proc::for_change(editor::game_running())? { Err(Error::new(ErrorCode::GameRunning, "quit Enshrouded before saving")) } else { Ok(()) }
    };
    running()?;
    if r.game_id != install.id { return Err(Error::new(ErrorCode::Refused, "the selected game changed; read the character again")); }
    let p = editor::target_path(Path::new(&r.path))?;
    if !p.file_name().and_then(|s| s.to_str()).is_some_and(editor::is_character_file) {
        return Err(Error::invalid("only characterN.ksd saves have a look"));
    }
    let _save_lock = editor::lock_target(&p)?;
    let actual = std::fs::read(&p)?;
    if actual != r.expected_save { return Err(Error::new(ErrorCode::Refused, "character changed; read it again")); }
    if r.data.len() < 0x30 || &r.data[..4] != b"SV2C" { return Err(Error::invalid("not a save (SV2C header missing)")); }
    let id = character_id(&actual)?;
    if character_id(&r.data)? != id { return Err(Error::invalid("the new save is another character")); }
    check_write(&actual, &r.data)?;
    let layer = match &r.look {
        Some(text) => Some(LookLayer::read(&serde_json::from_str(text)?)?),
        None => None,
    };
    let expected = r.expected_sidecar.as_deref();
    let sidecar = build_sidecar(expected, &id, layer.as_ref())?;
    let side = sidecar_path(install, &id)?;
    // Kiln.Saves reads `<id>.json.prev` when `<id>.json` is missing (CharacterSidecar.Read): a character whose carried
    // data is only there would lose it to a new sidecar that holds nothing but the look layer (Kiln reads the new file,
    // and its next write copies that over the .prev)
    if expected.is_none() && sidecar.is_some() && std::fs::symlink_metadata(side.with_extension("json.prev")).is_ok() {
        return Err(Error::new(ErrorCode::Refused,
            "Kiln's data for this character is only in its older copy (.json.prev); play the character once with Kiln, then edit its look"));
    }
    if let (None, Some(_), Some(dir)) = (expected, &sidecar, side.parent()) {
        // the first Kiln data of this character: Kiln makes the folder too
        std::fs::create_dir_all(dir)?;
    }
    let _side_lock = if side.parent().is_some_and(Path::is_dir) { Some(editor::lock_target(&side)?) } else { None };
    let expected_bytes = expected.map(str::as_bytes);
    if read_if_there(&side)?.as_deref() != expected_bytes {
        return Err(Error::new(ErrorCode::Refused, "Kiln's data for this character changed; read it again"));
    }
    let backup = editor::make_backup(&p)?;
    if let Some(old) = expected_bytes {
        crate::durable::replace(&backup.join("look-sidecar.json"), old)?;
    }
    running()?;
    // Compared again after the backup (cloud sync, another editor).
    if std::fs::read(&p)? != actual || read_if_there(&side)?.as_deref() != expected_bytes {
        return Err(Error::new(ErrorCode::Refused, "character or Kiln's data changed during the backup; read it again"));
    }
    if let Some(new) = &sidecar {
        if let Some(old) = expected_bytes {
            crate::durable::replace(&side.with_extension("json.prev"), old)?;
        }
        crate::durable::replace(&side, new.as_bytes())?;
    }
    #[cfg(test)]
    tests::after_sidecar();
    // The layer goes first: a save write that fails or is refused after it leaves the layer over a look every game draws
    // (the bytes only ever hold the game's own looks). As the storage return does, the game and both files are checked
    // again before the save is replaced: a game started, or a save written by the game or a cloud sync meanwhile, keeps
    // its own save.
    running()?;
    let now = sidecar.as_deref().map(str::as_bytes).or(expected_bytes);
    if std::fs::read(&p)? != actual || read_if_there(&side)?.as_deref() != now {
        return Err(Error::new(ErrorCode::Refused, "character or Kiln's data changed while saving; read it again"));
    }
    editor::replace_save(&p, &r.data, None)?;
    Ok(LookWriteResult { backup: backup.display().to_string() })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::game::{GameInstall, GameKind, PathMode, Platform};
    use std::sync::atomic::{AtomicU64, Ordering};

    const PRESET_01: u32 = 0x8dda1c5c;
    const SKIN_A: u32 = 0x2df51029;

    // A test's step between the sidecar write and the save write (another writer, a game that starts).
    thread_local! { static AFTER_SIDECAR: std::cell::RefCell<Option<Box<dyn FnOnce()>>> = std::cell::RefCell::new(None); }
    pub(super) fn after_sidecar() {
        if let Some(step) = AFTER_SIDECAR.with(|s| s.borrow_mut().take()) { step(); }
    }

    fn look() -> CharacterLook {
        // Preset 01 of the shipped table (male): voice, preset, hair, beard, hair colour, beard colour, skin, brows, eyes
        CharacterLook { body: 1, ids: [0xd65cb555, PRESET_01, 0xf3c51cf2, 0, 0x234d55c1, 0x234d55c1, SKIN_A, 0x1aae2ee7, 0x6ddfe44a], new_proportions: true }
    }

    #[test]
    fn look_bytes_round_trip_in_both_sizes() {
        let l = look();
        let bytes = l.encode(LOOK_SIZE).unwrap();
        assert_eq!(bytes.len(), 38);
        assert_eq!(bytes[0], 1);
        assert_eq!(&bytes[5..9], &PRESET_01.to_le_bytes());
        assert_eq!(bytes[37], 1);
        // the same bytes as the browser codec's test (launcher/unit/editor-look.test.ts GOLDEN)
        assert_eq!(crate::hash::hex(&bytes), "0155b55cd65c1cda8df21cc5f300000000c1554d23c1554d232910f52de72eae1a4ae4df6d01");
        assert_eq!(CharacterLook::decode(&bytes).unwrap(), l);
        let old = l.encode(OLD_LOOK_SIZE).unwrap();
        assert_eq!(old.len(), 37);
        assert_eq!(CharacterLook::decode(&old).unwrap(), CharacterLook { new_proportions: false, ..l });
        assert_eq!(CharacterLook::size_for(4), 37);
        assert_eq!(CharacterLook::size_for(5), 38);
        assert!(CharacterLook::decode(&[0; 36]).is_err());
        assert!(l.encode(40).is_err());
        assert_eq!(l.get(Field::Skin), SKIN_A);
        assert_eq!(l.get(Field::Body), 1);
    }

    #[test]
    fn the_shipped_table_knows_the_games_lists() {
        let c = LookCatalog::shipped();
        assert_eq!(c.presets.len(), 54);
        assert_eq!((c.skin.len(), c.hair_colours.len(), c.eyes.len(), c.eyebrows.len()), (15, 23, 15, 8));
        assert_eq!((c.voices.len(), c.hairstyles.len(), c.beards.len()), (10, 40, 14));
        let l = look();
        for f in Field::ALL { assert!(c.knows(f, l.get(f)), "{f:?}"); }
        assert!(!c.knows(Field::Body, 2));
        assert!(!c.knows(Field::Preset, 0), "no preset draws no body");
        assert!(c.knows(Field::Hair, 0) && c.knows(Field::Beard, 0) && c.knows(Field::Skin, 0));
        assert!(!c.knows(Field::Hair, 0xdeadbeef));
        assert!(!c.knows(Field::Skin, PRESET_01), "a preset id is no skin colour");
    }

    #[test]
    fn only_changed_fields_must_be_drawable() {
        let c = LookCatalog::shipped();
        let mut before = look();
        before.ids[Field::Hair.index()] = 0xdeadbeef; // a save the game wrote with an id this table lacks
        let mut after = before;
        after.ids[Field::Skin.index()] = 0x1e70734c;
        assert!(c.undrawable(&before, &after).is_empty(), "the save's own hair stays");
        after.ids[Field::Eyes.index()] = 0x1234;
        after.body = 7;
        assert_eq!(c.undrawable(&before, &after), vec![Field::Body, Field::Eyes]);
    }

    /// An SV2C file with `blocks` (name, S2BH block raw) and the character id bytes `guid` at 12..28.
    fn sv2c(guid: u8, blocks: &[(&str, Vec<u8>)]) -> Vec<u8> {
        let mut out = vec![0u8; 0x30];
        out[..4].copy_from_slice(b"SV2C");
        out[12..28].fill(guid);
        let mut entries = Vec::new();
        for (name, raw) in blocks { entries.push((out.len() as u32, raw.len() as u32, name.as_bytes().to_vec())); out.extend_from_slice(raw); }
        while !out.len().is_multiple_of(8) { out.push(0); }
        let dir = out.len();
        let mut names = Vec::new();
        for (i, (off, size, name)) in entries.iter().enumerate() {
            let rel = 20 * (entries.len() - i) + names.len();
            for v in [rel as u32, name.len() as u32, *off, *size, 0] { out.extend_from_slice(&v.to_le_bytes()); }
            names.extend_from_slice(name);
        }
        out.extend_from_slice(&names);
        let len = out.len() as u32;
        out[8..12].copy_from_slice(&len.to_le_bytes());
        out[0x28..0x2c].copy_from_slice(&((dir - 40) as u32).to_le_bytes());
        out[0x2c..0x30].copy_from_slice(&(entries.len() as u32).to_le_bytes());
        out
    }

    /// A stored (uncompressed) S2BH block of `revision` holding `payload`.
    fn block(revision: u32, payload: &[u8]) -> Vec<u8> {
        let mut raw = b"S2BH".to_vec();
        raw.extend_from_slice(&[0; 6]);
        raw.extend_from_slice(&revision.to_le_bytes());
        raw.extend_from_slice(payload);
        raw
    }

    fn character(guid: u8, l: &CharacterLook, revision: u32) -> Vec<u8> {
        let mut payload = l.encode(CharacterLook::size_for(revision)).unwrap();
        payload.extend_from_slice(&[0xab; 40]); // the rest of the record (attributes, level, ...)
        sv2c(guid, &[("character_data", block(revision, &[1, 2, 3])), ("player_character", block(revision, &payload))])
    }

    #[test]
    fn the_look_is_read_from_a_save_of_either_revision() {
        let l = look();
        assert_eq!(save_look(&character(1, &l, 7)).unwrap(), (l, 7));
        assert_eq!(save_look(&character(1, &l, 4)).unwrap(), (CharacterLook { new_proportions: false, ..l }, 4));
        assert!(save_look(&sv2c(1, &[("character_data", block(7, &[1]))])).is_err());
        assert!(save_look(b"SV2C").is_err());
        let mut truncated = character(1, &l, 7);
        truncated.truncate(80);
        assert!(save_look(&truncated).is_err());
    }

    #[cfg(feature = "saves")]
    #[test]
    fn a_compressed_character_block_is_read() {
        let l = look();
        let mut payload = l.encode(LOOK_SIZE).unwrap();
        payload.extend_from_slice(&[0xab; 40]);
        let mut raw = block(7, &[]);
        raw[9] = 1;
        raw.extend_from_slice(&editor::zstd_compress(&payload).unwrap());
        assert_eq!(save_look(&sv2c(1, &[("player_character", raw)])).unwrap(), (l, 7));
    }

    #[test]
    fn the_write_guard_refuses_a_look_the_game_cannot_draw() {
        let l = look();
        let old = character(1, &l, 7);
        let mut drawn = l;
        drawn.ids[Field::Skin.index()] = 0x1e70734c;
        check_write(&old, &character(1, &drawn, 7)).unwrap();
        check_write(&old, &old).unwrap();
        let mut modded = l;
        modded.ids[Field::Hair.index()] = 0xdeadbeef;
        let e = check_write(&old, &character(1, &modded, 7)).unwrap_err();
        assert_eq!(e.code, ErrorCode::Refused);
        assert!(e.message.contains("hair"), "{}", e.message);
        let mut no_preset = l;
        no_preset.ids[Field::Preset.index()] = 0;
        assert!(check_write(&old, &character(1, &no_preset, 7)).is_err());
        assert!(check_write(&old, &character(1, &l, 4)).is_err(), "revision changed");
        assert!(check_write(&old, b"SV2C-not-a-character-save-at-all-but-long-enough-for-a-header").is_err());
        // saves the guard cannot read are left to the editor's other checks
        check_write(&[b'S', b'V', b'2', b'C', 0, 0], &[1, 2, 3]).unwrap();
    }

    #[test]
    fn layer_json_reads_in_any_case_and_writes_as_kiln_does() {
        let v: Value = serde_json::from_str(r#"{"body":null,"hair":3735928559,"Skin":4660}"#).unwrap();
        let l = LookLayer::read(&v).unwrap();
        assert_eq!(l.body, None);
        assert_eq!(l.ids[Field::Hair.index()], 0xdeadbeef);
        assert_eq!(l.ids[Field::Skin.index()], 0x1234);
        assert_eq!(l.to_json(), r#"{"Body":null,"Voice":0,"Preset":0,"Hair":3735928559,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":4660,"EyeBrows":0,"Eyes":0}"#);
        assert_eq!(LookLayer::read(&serde_json::from_str(&l.to_json()).unwrap()).unwrap(), l);
        assert!(LookLayer::read(&serde_json::json!({"Body": 300})).is_err());
        assert!(LookLayer::read(&serde_json::json!({"Hair": -1})).is_err());
        assert!(LookLayer::read(&serde_json::json!({"Hair": 4294967296u64})).is_err());
        assert!(LookLayer::read(&serde_json::json!([1])).is_err());
    }

    #[test]
    fn the_body_size_reads_writes_and_keeps_what_it_does_not_know() {
        let l = LookLayer::read(&serde_json::json!({"Shape": {"height": 1.1, "Width": 0.85, "Step": null, "Tilt": [1, 2]}})).unwrap();
        let s = l.shape.clone().unwrap();
        assert_eq!((s.height, s.factors), (1.1, [Some(0.85), None, None, None, None]));
        assert_eq!(l.to_json(), r#"{"Body":null,"Voice":0,"Preset":0,"Hair":0,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0,"Shape":{"Height":1.1,"Width":0.85,"Labels":null,"Colliders":null,"Step":null,"Camera":null,"Tilt":[1,2]}}"#);
        assert_eq!(LookLayer::read(&serde_json::from_str(&l.to_json()).unwrap()).unwrap(), l);
        assert!(!l.is_empty());
        // Kiln's default height; a null shape is none
        assert_eq!(LookLayer::read(&serde_json::json!({"Shape": {"Width": 2}})).unwrap().shape.unwrap().height, 1.0);
        assert!(LookLayer::read(&serde_json::json!({"Shape": null})).unwrap().is_empty());
        assert!(LookLayer::read(&serde_json::json!({"Shape": 1})).is_err());
        assert!(LookLayer::read(&serde_json::json!({"Shape": {"Height": "tall"}})).is_err());
        // a new or changed size is in range; one the layer had stays whatever it is
        let none = LookLayer::default();
        let shaped = |h: f64| LookLayer { shape: Some(LookShape { height: h, factors: [None; 5], rest: Default::default() }), ..Default::default() };
        shaped(1.25).check_new(&none).unwrap();
        for bad in [0.0, -1.0, 1000.0] {
            assert!(shaped(bad).check_new(&none).is_err(), "{bad}");
        }
        shaped(1000.0).check_new(&shaped(1000.0)).unwrap();
        // a new part names a slot Kiln has; hair and beard have fields of their own
        let parts = |slot: &str| LookLayer { parts: Some([(slot.to_string(), 7)].into()), ..Default::default() };
        parts("Chest").check_new(&none).unwrap();
        parts("upperArms").check_new(&none).unwrap();
        assert!(parts("Hair").check_new(&none).is_err());
        assert!(parts("Tail").check_new(&none).is_err());
        parts("Tail").check_new(&parts("Tail")).unwrap();
    }

    struct Fixture { root: std::path::PathBuf, install: GameInstall, target: std::path::PathBuf, side: std::path::PathBuf, request: LookWriteRequest }
    impl Drop for Fixture { fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.root); } }
    // Other mods' data is kept byte for byte: integers past 2^53, 1.0, odd spacing and key order.
    const OTHER: &str = r#""other": {"big": 18446744073709551615, "f": 1.0}"#;
    impl Fixture {
        fn new(looks: &str) -> Self {
            Self::with(|id| Some(format!("{{\n  \"format\": 1,\n  \"character\": \"{id}\",\n  \"revision\": 41,\n  \"mods\": {{ {OTHER}, \"kiln-looks\": {looks} }}\n}}\n")))
        }
        /// A character whose sidecar is `sidecar(id)` (None: it has none).
        fn with(sidecar: impl Fn(&str) -> Option<String>) -> Self {
            static NEXT: AtomicU64 = AtomicU64::new(0);
            let root = std::env::temp_dir().join(format!("kiln-look-write-{}-{}", std::process::id(), NEXT.fetch_add(1, Ordering::Relaxed)));
            let install = GameInstall { id: "look-test".into(), kind: GameKind::Client, path: root.join("game"), exe: "enshrouded.exe".into(),
                app_id: crate::CLIENT_APP_ID, library: None, platform: Platform::Windows, prefix: None,
                build_id: None, exe_sha256: None, steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into() };
            let target = root.join("remote/character0.ksd");
            std::fs::create_dir_all(target.parent().unwrap()).unwrap();
            let old = character(1, &look(), 7);
            let mut next = look();
            next.ids[Field::Skin.index()] = 0x1e70734c;
            let data = character(1, &next, 7);
            let id = character_id(&old).unwrap();
            let side = sidecar_path(&install, &id).unwrap();
            let text = sidecar(&id);
            if let Some(t) = &text {
                std::fs::create_dir_all(side.parent().unwrap()).unwrap();
                std::fs::write(&side, t).unwrap();
            }
            std::fs::write(&target, &old).unwrap();
            super::super::editor::tests::set_io(root.join("backups/editor"));
            let request = LookWriteRequest { path: target.display().to_string(), game_id: install.id.clone(), expected_save: old,
                expected_sidecar: text, data, look: None };
            Self { root, install, target, side, request }
        }
        fn write(&self) -> Result<LookWriteResult> { write_for_install(&self.install, &self.request) }
        fn sidecar(&self) -> String { std::fs::read_to_string(&self.side).unwrap() }
        fn expected(&self) -> &str { self.request.expected_sidecar.as_deref().unwrap() }
    }

    const LAYER: &str = r#"{"look": {"Body":null,"Voice":0,"Preset":0,"Hair":3735928559,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":4660,"EyeBrows":0,"Eyes":0}}"#;

    #[test]
    fn a_smaller_layer_is_spliced_in_and_the_revision_rises() {
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(r#"{"Body":null,"Hair":3735928559}"#.into());
        let r = f.write().unwrap();
        let text = f.sidecar();
        assert!(text.contains(OTHER), "other mods' bytes kept: {text}");
        assert!(text.contains("\"revision\": 42"), "{text}");
        let v: Value = serde_json::from_str(&text).unwrap();
        let l = LookLayer::read(&v["mods"]["kiln-looks"]["look"]).unwrap();
        assert_eq!((l.ids[Field::Hair.index()], l.ids[Field::Skin.index()]), (0xdeadbeef, 0));
        assert_eq!(std::fs::read(&f.target).unwrap(), f.request.data);
        assert_eq!(std::fs::read_to_string(f.side.with_extension("json.prev")).unwrap(), f.expected());
        let backup = Path::new(&r.backup);
        assert_eq!(std::fs::read(backup.join("character0.ksd")).unwrap(), f.request.expected_save);
        assert_eq!(std::fs::read_to_string(backup.join("look-sidecar.json")).unwrap(), f.expected());
    }

    #[test]
    fn an_empty_layer_takes_the_key_out() {
        let f = Fixture::new(LAYER);
        f.write().unwrap();
        let text = f.sidecar();
        assert!(!text.contains("kiln-looks"), "{text}");
        assert!(text.contains(OTHER) && text.contains("\"revision\": 42"), "{text}");
        serde_json::from_str::<Value>(&text).unwrap();
        // with another key beside it, only "look" goes
        let mut f = Fixture::new(r#"{"look": {"Eyes": 5}, "keep": [1.0]}"#);
        f.request.look = Some(r#"{"Body":null}"#.into());
        f.write().unwrap();
        let text = f.sidecar();
        assert!(text.contains(r#""kiln-looks": {"keep": [1.0]}"#), "{text}");
        let f = Fixture::new(r#"{"keep": 2, "look": {"Eyes": 5}}"#);
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"keep": 2}"#), "{}", f.sidecar());
    }

    #[test]
    fn a_layer_field_this_launcher_does_not_know_is_kept() {
        // a newer Kiln's layer (a body scale, a tint): only the known fields change, in place, and the layer stays
        const NEWER: &str = r#"{"look": {"Hair": 3735928559, "Scale":  1.25, "Skin": 4660, "Tints": {"Hair": 7, "Eyes": [1, 2.0]}, "Body": 9}}"#;
        let mut f = Fixture::new(NEWER);
        f.request.look = Some(r#"{"Hair":3735928559,"Body":9}"#.into());
        f.write().unwrap();
        let text = f.sidecar();
        assert!(text.contains(r#""kiln-looks": {"look": {"Hair": 3735928559, "Scale":  1.25, "Skin": 0, "Tints": {"Hair": 7, "Eyes": [1, 2.0]}, "Body": 9}}"#), "{text}");
        assert!(text.contains(OTHER) && text.contains("\"revision\": 42"), "{text}");
        // every known field taken out: still only Kiln can tell the rest is empty
        let f = Fixture::new(NEWER);
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Hair": 0, "Scale":  1.25, "Skin": 0, "Tints": {"Hair": 7, "Eyes": [1, 2.0]}, "Body": null}}"#), "{}", f.sidecar());
        // a field added or changed: in place, a new one after the rest, and the layer stays
        let mut f = Fixture::new(NEWER);
        f.request.look = Some(r#"{"Hair": 1, "Eyes": 3, "Shape": {"Height": 1.1}, "Parts": {"Chest": 7}}"#.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Hair": 1, "Scale":  1.25, "Skin": 0, "Tints": {"Hair": 7, "Eyes": [1, 2.0]}, "Body": null, "Eyes": 3, "Shape": {"Height":1.1,"Width":null,"Labels":null,"Colliders":null,"Step":null,"Camera":null}, "Parts": {"Chest":7}}}"#), "{}", f.sidecar());
    }

    #[test]
    fn members_at_the_end_of_a_newer_layer_are_taken_out_together() {
        // the size and the parts, both after a member this launcher doesn't know, taken out in one write
        let f = Fixture::new(r#"{"look": {"Scale": 2, "Shape": {"Height": 0.9}, "Parts": {"Chest": 7}}}"#);
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Scale": 2}}"#), "{}", f.sidecar());
    }

    #[test]
    fn custom_body_parts_are_read_kept_and_taken_out_with_the_mod_looks() {
        // Kiln.Visuals writes Parts only when there are some (slot name -> item, 0 hides the slot) and Shape when set
        let l = LookLayer::read(&serde_json::json!({"Hair": 1, "Parts": {"Chest": 7, "Hands": 0}})).unwrap();
        assert_eq!(l.parts.as_ref().map(BTreeMap::len), Some(2));
        assert_eq!(l.to_json(), r#"{"Body":null,"Voice":0,"Preset":0,"Hair":1,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0,"Parts":{"Chest":7,"Hands":0}}"#);
        assert_eq!(LookLayer::read(&serde_json::from_str(&l.to_json()).unwrap()).unwrap(), l);
        assert!(!LookLayer::read(&serde_json::json!({"Parts": {"Chest": 7}})).unwrap().is_empty());
        assert!(LookLayer::read(&serde_json::json!({"Parts": {}})).unwrap().is_empty());
        assert!(LookLayer::read(&serde_json::json!({"Parts": {"Chest": -1}})).is_err());
        assert!(LookLayer::read(&serde_json::json!({"Parts": [7]})).is_err());
        // a layer with parts and a size: "Remove mod looks" takes the parts out with the looks and keeps the size (the
        // editor sends it), written as Kiln writes the layer
        const SHAPED: &str = r#"{"look": {"Hair": 3735928559, "Shape": {"Height": 1.2, "Width": null}, "Parts": {"Chest": 7, "Hands": 0}, "Skin": 4660}}"#;
        let mut f = Fixture::new(SHAPED);
        f.request.look = Some(r#"{"Shape":{"Height":1.2,"Width":null}}"#.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Body":null,"Voice":0,"Preset":0,"Hair":0,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0,"Shape":{"Height":1.2,"Width":null,"Labels":null,"Colliders":null,"Step":null,"Camera":null}}}"#), "{}", f.sidecar());
        // the size reset (the game's normal size) with everything else: the whole layer goes
        let f = Fixture::new(SHAPED);
        f.write().unwrap();
        assert!(!f.sidecar().contains("kiln-looks"), "{}", f.sidecar());
        // with a member this launcher doesn't know: the parts as the last member go, the size in place
        let mut f = Fixture::new(r#"{"look": {"Scale": 2, "Shape": {"Height": 0.9}, "Parts": {"Chest": 7}}}"#);
        f.request.look = Some(r#"{"Shape":{"Height":0.9,"Width":1.15}}"#.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Scale": 2, "Shape": {"Height":0.9,"Width":1.15,"Labels":null,"Colliders":null,"Step":null,"Camera":null}}}"#), "{}", f.sidecar());
        // a part added, one changed, one hidden
        let mut f = Fixture::new(r#"{"look": {"Parts": {"Chest": 7}}}"#);
        f.request.look = Some(r#"{"Parts":{"Chest":8,"Feet":9,"Head":0}}"#.into());
        f.write().unwrap();
        let v: Value = serde_json::from_str(&f.sidecar()).unwrap();
        assert_eq!(v["mods"]["kiln-looks"]["look"]["Parts"], serde_json::json!({"Chest": 8, "Feet": 9, "Head": 0}));
        // a slot Kiln has no part for is refused, and nothing is written
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(r#"{"Hair":3735928559,"Parts":{"Beard":7}}"#.into());
        assert!(f.write().is_err());
        assert_eq!(f.sidecar(), f.expected());
    }

    #[test]
    fn places_are_read_written_and_kept_with_what_this_launcher_does_not_know() {
        let l = LookLayer::read(&serde_json::json!({"places": {
            "fox:tail": {"Part": 7, "COLORS": [16777215, null, 0], "tilt": 1},
            "fox:ears": {"part": 9, "colors": [null, null, null]}}})).unwrap();
        // the form Kiln reads: the places by full name, `part`, `colors` only when one is set
        assert_eq!(l.to_json(), r#"{"Body":null,"Voice":0,"Preset":0,"Hair":0,"Beard":0,"HairColor":0,"BeardColor":0,"Skin":0,"EyeBrows":0,"Eyes":0,"Places":{"fox:ears":{"part":9},"fox:tail":{"part":7,"colors":[16777215,null,0],"tilt":1}}}"#);
        assert_eq!(LookLayer::read(&serde_json::from_str(&l.to_json()).unwrap()).unwrap(), l);
        assert!(!l.is_empty());
        for none in [serde_json::json!({"Places": {}}), serde_json::json!({"Places": null})] {
            assert!(LookLayer::read(&none).unwrap().is_empty(), "{none}");
        }
        for bad in [serde_json::json!({"Places": [1]}), serde_json::json!({"Places": {"a:b": 7}}), serde_json::json!({"Places": {"a:b": {"part": -1}}}),
            serde_json::json!({"Places": {"a:b": {"part": 1, "colors": 5}}}), serde_json::json!({"Places": {"a:b": {"part": 1, "colors": ["red"]}}})] {
            assert!(LookLayer::read(&bad).is_err(), "{bad}");
        }
        // a new or changed place names a mod's place, a part and 0xRRGGBB colours; one the layer had stays as it is
        let none = LookLayer::default();
        let placed = |name: &str, part: u32, colour: u32| LookLayer::read(&serde_json::json!({"Places": {name: {"part": part, "colors": [colour]}}})).unwrap();
        placed("fox:tail", 7, 0x00ff_ffff).check_new(&none).unwrap();
        for bad in [placed("tail", 7, 1), placed(":tail", 7, 1), placed("fox:", 7, 1), placed("fox:tail", 0, 1), placed("fox:tail", 7, 0x0100_0000)] {
            assert!(bad.check_new(&none).is_err(), "{}", bad.to_json());
            bad.check_new(&bad).unwrap();
        }
    }

    #[test]
    fn places_are_written_beside_a_member_this_launcher_only_keeps() {
        const HIDDEN: &str = r#"{"look": {"Regions": ["fox:ears"], "Places": {"fox:tail": {"part": 7}}}}"#;
        // one changed, one added
        let mut f = Fixture::new(HIDDEN);
        f.request.look = Some(r#"{"Places":{"fox:tail":{"part":8,"colors":[1,null,null]},"fox:wings":{"part":9}}}"#.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Regions": ["fox:ears"], "Places": {"fox:tail":{"part":8,"colors":[1,null,null]},"fox:wings":{"part":9}}}}"#), "{}", f.sidecar());
        // all taken off: the places go, what a mod's code hides stays
        let f = Fixture::new(HIDDEN);
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Regions": ["fox:ears"]}}"#), "{}", f.sidecar());
        // the first place beside it
        let mut f = Fixture::new(r#"{"look": {"Regions": ["fox:ears"]}}"#);
        f.request.look = Some(r#"{"Places":{"fox:tail":{"part":7}}}"#.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Regions": ["fox:ears"], "Places": {"fox:tail":{"part":7}}}}"#), "{}", f.sidecar());
        // into a layer it knows whole: written as Kiln writes it; a place that names no part is refused
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(r#"{"Places":{"fox:tail":{"part":7}}}"#.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""Eyes":0,"Places":{"fox:tail":{"part":7}}}}"#), "{}", f.sidecar());
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(r#"{"Places":{"fox:tail":{"part":0}}}"#.into());
        assert!(f.write().is_err());
        assert_eq!(f.sidecar(), f.expected());
    }

    #[test]
    fn mod_looks_are_added_where_there_were_none() {
        const ADD: &str = r#"{"Hair":2130755311,"Skin":2130755585,"Preset":2130759681,"Body":null,"Shape":{"Height":1.1,"Width":null},"Parts":{"Chest":2130755330}}"#;
        let want = LookLayer::read(&serde_json::from_str(ADD).unwrap()).unwrap();
        let layer_of = |f: &Fixture| {
            let v: Value = serde_json::from_str(&f.sidecar()).unwrap();
            (LookLayer::read(&v["mods"]["kiln-looks"]["look"]).unwrap(), v)
        };
        // into a layer that had other looks: replaced as Kiln writes it
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(ADD.into());
        f.write().unwrap();
        let (got, v) = layer_of(&f);
        assert_eq!(got, want);
        assert_eq!(v["revision"], 42);
        assert!(f.sidecar().contains(OTHER), "{}", f.sidecar());
        assert_eq!(std::fs::read(&f.target).unwrap(), f.request.data, "the save is written too");
        // no layer yet, kiln-looks with other data
        let mut f = Fixture::new(r#"{"keep": 1}"#);
        f.request.look = Some(ADD.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"keep": 1, "look": {"Body":null,"#), "{}", f.sidecar());
        assert_eq!(layer_of(&f).0, want);
        // a null layer
        let mut f = Fixture::new(r#"{"look": null}"#);
        f.request.look = Some(ADD.into());
        f.write().unwrap();
        assert_eq!(layer_of(&f).0, want);
        // no kiln-looks, no mods
        for mods in [Some(format!("{{ {OTHER} }}")), Some("{}".into()), None] {
            let mut f = Fixture::with(|id| Some(match &mods {
                Some(m) => format!("{{\"format\": 1, \"character\": \"{id}\", \"revision\": 3, \"mods\": {m}}}"),
                None => format!("{{\"format\": 1, \"character\": \"{id}\", \"revision\": 3}}"),
            }));
            f.request.look = Some(ADD.into());
            f.write().unwrap();
            let (got, v) = layer_of(&f);
            assert_eq!((got, v["revision"].clone()), (want.clone(), serde_json::json!(4)), "{}", f.sidecar());
            if mods.as_deref().is_some_and(|m| m.contains("other")) {
                assert!(f.sidecar().contains(OTHER), "{}", f.sidecar());
            }
        }
        // no sidecar at all: a new one, revision 1, no backup of a sidecar that wasn't there
        let mut f = Fixture::with(|_| None);
        f.request.look = Some(ADD.into());
        let r = f.write().unwrap();
        let (got, v) = layer_of(&f);
        assert_eq!((got, v["revision"].clone(), v["format"].clone()), (want.clone(), serde_json::json!(1), serde_json::json!(1)));
        assert!(same_guid(&v["character"], &character_id(&f.request.expected_save).unwrap()));
        assert!(!Path::new(&r.backup).join("look-sidecar.json").exists());
        assert!(!f.side.with_extension("json.prev").exists());
        // ... and with nothing to add, none is made
        let f = Fixture::with(|_| None);
        f.write().unwrap();
        assert!(!f.side.exists());
        // Kiln's data only in the older copy (Kiln reads <id>.json.prev when <id>.json is missing): no new sidecar over it,
        // nothing written
        let mut f = Fixture::with(|_| None);
        f.request.look = Some(ADD.into());
        std::fs::create_dir_all(f.side.parent().unwrap()).unwrap();
        let prev = f.side.with_extension("json.prev");
        std::fs::write(&prev, format!("{{\"format\": 1, \"revision\": 9, \"mods\": {{ {OTHER} }}}}")).unwrap();
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused);
        assert!(!f.side.exists());
        assert!(std::fs::read_to_string(&prev).unwrap().contains(OTHER));
        assert_eq!(std::fs::read(&f.target).unwrap(), f.request.expected_save, "the save is not written either");
        // a sidecar that appeared since the editor read none is a refusal
        let mut f = Fixture::with(|_| None);
        f.request.look = Some(ADD.into());
        std::fs::create_dir_all(f.side.parent().unwrap()).unwrap();
        std::fs::write(&f.side, "{}").unwrap();
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused);
        assert_eq!(f.sidecar(), "{}");
    }

    #[test]
    fn the_layer_write_refuses_bad_sizes_slots_and_undrawable_looks() {
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(r#"{"Shape": {"Height": 0}}"#.into());
        assert!(f.write().is_err(), "a size no runtime draws");
        f.request.look = Some(r#"{"Parts": {"Tail": 1}}"#.into());
        assert!(f.write().is_err(), "a slot Kiln has no part for");
        f.request.look = Some(r#"{"Hair": -1}"#.into());
        assert!(f.write().is_err(), "not a layer");
        f.request.look = None;
        let mut modded = look();
        modded.ids[Field::Beard.index()] = 0xfeedface;
        let keep = std::mem::replace(&mut f.request.data, character(1, &modded, 7));
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused);
        f.request.data = character(2, &look(), 7);
        assert!(f.write().is_err(), "another character's save");
        f.request.data = keep;
        f.request.expected_sidecar.as_mut().unwrap().push(' ');
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused, "sidecar changed since it was read");
        f.request.expected_sidecar.as_mut().unwrap().pop();
        let keep_sidecar = f.request.expected_sidecar.take();
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused, "the editor read no sidecar, there is one");
        f.request.expected_sidecar = keep_sidecar;
        f.request.expected_save[40] ^= 1;
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused, "save changed since it was read");
        f.request.expected_save[40] ^= 1;
        f.request.game_id = "another".into();
        assert!(f.write().is_err());
        f.request.game_id = f.install.id.clone();
        // nothing was written by the refusals
        assert_eq!(f.sidecar(), f.expected());
        assert_eq!(std::fs::read(&f.target).unwrap(), f.request.expected_save);
        // no layer and none asked for: the sidecar stays as it is, the save is written
        let f = Fixture::new(r#"{"keep": 1}"#);
        f.write().unwrap();
        assert_eq!(f.sidecar(), f.expected());
        assert_eq!(std::fs::read(&f.target).unwrap(), f.request.data);
        // a layer the launcher can't read is not overwritten
        let mut f = Fixture::new(r#"{"look": {"Hair": "x"}}"#);
        f.request.look = Some(r#"{"Hair": 1}"#.into());
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused);
    }

    #[test]
    fn a_save_written_meanwhile_is_kept() {
        // the game (or a cloud sync) writes the save after the layer is written: the editor's save must not replace it
        let f = Fixture::new(LAYER);
        let (target, theirs) = (f.target.clone(), character(1, &look(), 7).into_iter().chain([7u8; 8]).collect::<Vec<u8>>());
        let written = theirs.clone();
        AFTER_SIDECAR.with(|s| *s.borrow_mut() = Some(Box::new(move || std::fs::write(&target, &written).unwrap())));
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused);
        assert_eq!(std::fs::read(&f.target).unwrap(), theirs, "the other writer's save stays");
        // the layer was already smaller: the game's look shows whole, which every game draws
        assert!(!f.sidecar().contains("kiln-looks"), "{}", f.sidecar());
        assert_eq!(std::fs::read_to_string(f.side.with_extension("json.prev")).unwrap(), f.expected());
    }
}
