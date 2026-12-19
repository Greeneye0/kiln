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
//! Kiln's look layer (a mod's hairstyle, colour or body that the game's bytes cannot hold, and custom body parts) is the
//! character's carried data, `mods["kiln-looks"].look` of `<game>/kiln/data/characters/<id>.json` (the sidecar
//! editor_storage reads). The editor only ever takes fields out of it (a player who picks a game look for a field no longer wants the mod's), so
//! [`write_for_install`] writes the save and a smaller layer together: both files compared with what the editor read,
//! both backed up, the sidecar's own bytes kept (only its `revision` and that one value change), sidecar first.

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

/// Kiln's look layer: a body type other than 0 and 1 (None: the game's), [`Field::IDS`] (0: the game's field) and the
/// custom body parts (`Parts`, Kiln.Visuals LookOverlayValue: a BodyPartSlot name -> its item, 0 hides the slot; None:
/// none). The body shape (`Shape`) and any field a newer Kiln adds are not read: they stay as they are, byte for byte.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct LookLayer { pub body: Option<u8>, pub ids: [u32; 9], pub parts: Option<BTreeMap<String, u32>> }

/// The layer's member that holds the custom body parts.
const PARTS: &str = "Parts";

impl LookLayer {
    pub fn is_empty(&self) -> bool {
        self.body.is_none() && self.ids.iter().all(|v| *v == 0) && self.parts.as_ref().is_none_or(BTreeMap::is_empty)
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
        Ok(layer)
    }

    /// Every field the layer sets is set to the same value in `other` (a body part slot too, its name in any case).
    pub fn within(&self, other: &LookLayer) -> bool {
        let part_in = |slot: &String, item: &u32| {
            other.parts.as_ref().is_some_and(|o| o.iter().any(|(s, i)| s.eq_ignore_ascii_case(slot) && i == item))
        };
        (self.body.is_none() || self.body == other.body) && self.ids.iter().zip(other.ids).all(|(a, b)| *a == 0 || *a == b)
            && self.parts.as_ref().is_none_or(|p| p.iter().all(|(s, i)| part_in(s, i)))
    }

    /// The `Parts` member's JSON (None: no parts, the member is not written).
    fn parts_json(&self) -> Option<String> {
        self.parts.as_ref().filter(|p| !p.is_empty()).map(|p| serde_json::to_string(p).unwrap_or_else(|_| "{}".into()))
    }

    /// A field's JSON value (`Body`: null when unset).
    fn value_json(&self, field: Field) -> String {
        match field {
            Field::Body => self.body.map_or("null".to_owned(), |b| b.to_string()),
            f => self.ids[f.index()].to_string(),
        }
    }

    /// The JSON Kiln writes: every field, `Body` null when unset, `Parts` only when there are some.
    pub fn to_json(&self) -> String {
        let mut out = format!("{{\"Body\":{}", self.body.map_or("null".to_owned(), |b| b.to_string()));
        for (i, f) in Field::IDS.iter().enumerate() { out.push_str(&format!(",\"{}\":{}", f.layer_name(), self.ids[i])); }
        if let Some(parts) = self.parts_json() { out.push_str(&format!(",\"{PARTS}\":{parts}")); }
        out.push('}');
        out
    }
}

/// The save and the smaller look layer, as the editor sends them.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LookWriteRequest {
    pub path: String,
    pub game_id: String,
    /// The save and the sidecar as the editor read them: either one changed since is a refusal (read it again).
    pub expected_save: Vec<u8>,
    pub expected_sidecar: String,
    pub data: Vec<u8>,
    /// The layer's new value (LookOverlayValue JSON), only fields the old layer sets; None takes the layer out (Kiln
    /// removes the key when it is empty).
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

/// The span to cut to take the member `key` out of the object at `at` (with one of its commas).
fn cut_member(text: &str, at: usize, key: &str) -> Result<(usize, usize)> {
    let list = members(text, at)?;
    let k = list.iter().position(|m| m.0 == key).ok_or_else(|| Error::invalid(format!("sidecar has no \"{key}\" member")))?;
    Ok(if k + 1 < list.len() { (list[k].1, list[k + 1].1) } else if k > 0 { (list[k - 1].3, list[k].3) } else { (list[k].1, list[k].3) })
}

/// The layer field a member name is (Kiln reads them in any case), or None for a field this launcher doesn't know.
fn layer_field(key: &str) -> Option<Field> { Field::ALL.into_iter().find(|f| key.eq_ignore_ascii_case(f.layer_name())) }

/// A layer member this launcher reads and writes: a look field or the body parts.
fn known_member(key: &str) -> bool { layer_field(key).is_some() || key.eq_ignore_ascii_case(PARTS) }

/// The new sidecar: the original bytes with the top-level `revision` one higher and `mods["kiln-looks"].look` replaced
/// by `layer` (taken out when None or empty; `kiln-looks` with it when nothing else is left in it). A layer that holds a
/// field this launcher doesn't know (a newer Kiln's) keeps it, byte for byte: then only the known fields' values change
/// in place and the layer stays, as only Kiln can tell whether the rest is empty.
fn build_sidecar(text: &str, old: &Value, id: &str, layer: Option<&LookLayer>) -> Result<String> {
    if old["format"] != 1 || !same_guid(&old["character"], id) {
        return Err(Error::invalid("sidecar character or format does not match"));
    }
    let before = LookLayer::read(&old["mods"]["kiln-looks"]["look"])
        .map_err(|_| Error::new(ErrorCode::Refused, "this character has no Kiln look layer; read it again"))?;
    let layer = layer.filter(|l| !l.is_empty());
    if let Some(l) = layer
        && !l.within(&before)
    {
        return Err(Error::invalid("the editor only takes fields out of Kiln's look layer"));
    }
    // CharacterSync's own counter: a server takes a carried copy whose revision is higher than its own.
    let envelope = rev(&old["revision"])? + 1;
    rev(&envelope.into())?;
    let root = span::ws(text.as_bytes(), 0);
    let mods = member(text, root, "mods")?;
    let looks = member(text, mods.0, "kiln-looks")?;
    let look = member(text, looks.0, "look")?;
    let fields = members(text, look.0)?;
    let edit = if fields.iter().any(|m| !known_member(&m.0)) {
        let new = layer.cloned().unwrap_or_default();
        // each known member's value in place; the body parts' member taken out when none are left
        let mut edits = Vec::with_capacity(fields.len());
        for (key, _, start, end) in &fields {
            if let Some(f) = layer_field(key) {
                edits.push((*start, *end, new.value_json(f)));
            } else if key.eq_ignore_ascii_case(PARTS) {
                match new.parts_json() {
                    Some(parts) => edits.push((*start, *end, parts)),
                    None => { let (a, b) = cut_member(text, look.0, key)?; edits.push((a, b, String::new())); }
                }
            }
        }
        edits.sort_by_key(|e| e.0);
        let (mut value, mut at) = (String::with_capacity(look.1 - look.0), look.0);
        for (start, end, v) in edits {
            value.push_str(&text[at..start]);
            value.push_str(&v);
            at = end;
        }
        value.push_str(&text[at..look.1]);
        (look, value)
    } else {
        match layer {
            Some(l) => (look, l.to_json()),
            None if members(text, looks.0)?.len() == 1 => (cut_member(text, mods.0, "kiln-looks")?, String::new()),
            None => (cut_member(text, looks.0, "look")?, String::new()),
        }
    };
    let mut parts = [(member(text, root, "revision")?, envelope.to_string()), edit];
    parts.sort_by_key(|((start, _), _)| *start);
    let mut out = String::with_capacity(text.len() + 256);
    let mut at = 0;
    for ((start, end), value) in parts {
        out.push_str(&text[at..start]);
        out.push_str(&value);
        at = end;
    }
    out.push_str(&text[at..]);
    // The result: the same document but for the revision and the layer's known fields, which are `layer`'s.
    let next: Value = serde_json::from_str(&out)?;
    let rest = |v: &Value| -> Value {
        let mut v = v.clone();
        if let Some(o) = v.as_object_mut() { o.remove("revision"); }
        if let Some(o) = v["mods"].as_object_mut() {
            let empty = o.get_mut("kiln-looks").and_then(Value::as_object_mut).map(|l| {
                let unknown = l.get_mut("look").and_then(Value::as_object_mut).map(|look| {
                    look.retain(|k, _| !known_member(k));
                    !look.is_empty()
                });
                if unknown != Some(true) { l.remove("look"); }
                l.is_empty()
            });
            if empty == Some(true) { o.remove("kiln-looks"); }
        }
        v
    };
    let written = match &next["mods"]["kiln-looks"]["look"] { Value::Null => LookLayer::default(), v => LookLayer::read(v)? };
    if rest(old) != rest(&next) || rev(&next["revision"])? != envelope || written != layer.cloned().unwrap_or_default() {
        return Err(Error::new(ErrorCode::Internal, "the look layer edit changed other data"));
    }
    Ok(out)
}

/// Writes the edited save and the smaller look layer of `install`'s sidecar (see the module doc). Refuses while the game
/// runs, when either file changed since the editor read it, or when the save's look is one the game cannot draw.
pub fn write_for_install(install: &GameInstall, r: &LookWriteRequest) -> Result<LookWriteResult> {
    let running = || -> Result<()> {
        if editor::game_running()? { Err(Error::new(ErrorCode::GameRunning, "quit Enshrouded before saving")) } else { Ok(()) }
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
    let side = sidecar_path(install, &id)?;
    let _side_lock = editor::lock_target(&side)?;
    if std::fs::read(&side)? != r.expected_sidecar.as_bytes() {
        return Err(Error::new(ErrorCode::Refused, "Kiln's data for this character changed; read it again"));
    }
    let old: Value = serde_json::from_str(&r.expected_sidecar)?;
    let layer = match &r.look {
        Some(text) => Some(LookLayer::read(&serde_json::from_str(text)?)?),
        None => None,
    };
    let sidecar = build_sidecar(&r.expected_sidecar, &old, &id, layer.as_ref())?;
    let backup = editor::make_backup(&p)?;
    crate::durable::replace(&backup.join("look-sidecar.json"), r.expected_sidecar.as_bytes())?;
    running()?;
    // Compared again after the backup (cloud sync, another editor).
    if std::fs::read(&p)? != actual || std::fs::read(&side)? != r.expected_sidecar.as_bytes() {
        return Err(Error::new(ErrorCode::Refused, "character or Kiln's data changed during the backup; read it again"));
    }
    crate::durable::replace(&side.with_extension("json.prev"), r.expected_sidecar.as_bytes())?;
    crate::durable::replace(&side, sidecar.as_bytes())?;
    #[cfg(test)]
    tests::after_sidecar();
    // The layer goes first: a save write that fails or is refused after it leaves the game's look showing whole, which
    // every game draws. As the storage return does, the game and both files are checked again before the save is
    // replaced: a game started, or a save written by the game or a cloud sync meanwhile, keeps its own save.
    running()?;
    if std::fs::read(&p)? != actual || std::fs::read(&side)? != sidecar.as_bytes() {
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
        assert!(LookLayer::read(&serde_json::json!({"Body": 2})).unwrap().within(&LookLayer::read(&serde_json::json!({"Body": 2, "Eyes": 1})).unwrap()));
        assert!(!LookLayer::read(&serde_json::json!({"Eyes": 2})).unwrap().within(&LookLayer::read(&serde_json::json!({"Eyes": 1})).unwrap()));
    }

    struct Fixture { root: std::path::PathBuf, install: GameInstall, target: std::path::PathBuf, side: std::path::PathBuf, request: LookWriteRequest }
    impl Drop for Fixture { fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.root); } }
    // Other mods' data is kept byte for byte: integers past 2^53, 1.0, odd spacing and key order.
    const OTHER: &str = r#""other": {"big": 18446744073709551615, "f": 1.0}"#;
    impl Fixture {
        fn new(looks: &str) -> Self {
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
            std::fs::create_dir_all(side.parent().unwrap()).unwrap();
            let text = format!("{{\n  \"format\": 1,\n  \"character\": \"{id}\",\n  \"revision\": 41,\n  \"mods\": {{ {OTHER}, \"kiln-looks\": {looks} }}\n}}\n");
            std::fs::write(&side, &text).unwrap();
            std::fs::write(&target, &old).unwrap();
            super::super::editor::tests::set_io(root.join("backups/editor"));
            let request = LookWriteRequest { path: target.display().to_string(), game_id: install.id.clone(), expected_save: old,
                expected_sidecar: text, data, look: None };
            Self { root, install, target, side, request }
        }
        fn write(&self) -> Result<LookWriteResult> { write_for_install(&self.install, &self.request) }
        fn sidecar(&self) -> String { std::fs::read_to_string(&self.side).unwrap() }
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
        assert_eq!(std::fs::read_to_string(f.side.with_extension("json.prev")).unwrap(), f.request.expected_sidecar);
        let backup = Path::new(&r.backup);
        assert_eq!(std::fs::read(backup.join("character0.ksd")).unwrap(), f.request.expected_save);
        assert_eq!(std::fs::read_to_string(backup.join("look-sidecar.json")).unwrap(), f.request.expected_sidecar);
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
        // and still nothing is added or changed
        let mut f = Fixture::new(NEWER);
        f.request.look = Some(r#"{"Eyes": 3}"#.into());
        assert!(f.write().is_err());
        assert_eq!(f.sidecar(), f.request.expected_sidecar);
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
        // the editor keeps or takes out parts, never adds or changes one
        let keep = LookLayer::read(&serde_json::json!({"Parts": {"chest": 7}})).unwrap();
        assert!(keep.within(&l));
        assert!(!LookLayer::read(&serde_json::json!({"Parts": {"Chest": 8}})).unwrap().within(&l));
        assert!(!LookLayer::read(&serde_json::json!({"Parts": {"Feet": 7}})).unwrap().within(&l));

        // a layer with parts and a shape (Kiln's body size, unknown here): "Remove mod looks" takes the parts out with
        // the looks, and the shape stays byte for byte
        const SHAPED: &str = r#"{"look": {"Hair": 3735928559, "Shape": {"Height": 1.2, "Width": null}, "Parts": {"Chest": 7, "Hands": 0}, "Skin": 4660}}"#;
        let f = Fixture::new(SHAPED);
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Hair": 0, "Shape": {"Height": 1.2, "Width": null}, "Skin": 0}}"#), "{}", f.sidecar());
        // a field taken out keeps the parts
        let mut f = Fixture::new(SHAPED);
        f.request.look = Some(r#"{"Hair":3735928559,"Parts":{"Chest":7,"Hands":0}}"#.into());
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Hair": 3735928559, "Shape": {"Height": 1.2, "Width": null}, "Parts": {"Chest":7,"Hands":0}, "Skin": 0}}"#), "{}", f.sidecar());
        // the parts as the last member go too
        let f = Fixture::new(r#"{"look": {"Shape": {"Height": 0.9}, "Parts": {"Chest": 7}}}"#);
        f.write().unwrap();
        assert!(f.sidecar().contains(r#""kiln-looks": {"look": {"Shape": {"Height": 0.9}}}"#), "{}", f.sidecar());
        // parts alone (nothing unknown): the whole layer goes
        let f = Fixture::new(r#"{"look": {"Body": null, "Hair": 0, "Parts": {"Chest": 7}}}"#);
        f.write().unwrap();
        assert!(!f.sidecar().contains("kiln-looks"), "{}", f.sidecar());
        // and a part can't be added
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(r#"{"Hair":3735928559,"Parts":{"Chest":7}}"#.into());
        assert!(f.write().is_err());
        assert_eq!(f.sidecar(), f.request.expected_sidecar);
    }

    #[test]
    fn the_layer_write_refuses_new_fields_changes_and_undrawable_looks() {
        let mut f = Fixture::new(LAYER);
        f.request.look = Some(r#"{"Eyes": 9}"#.into());
        assert!(f.write().is_err(), "the editor cannot add a mod look");
        f.request.look = Some(r#"{"Hair": 1}"#.into());
        assert!(f.write().is_err(), "nor change one");
        f.request.look = None;
        let mut modded = look();
        modded.ids[Field::Beard.index()] = 0xfeedface;
        let keep = std::mem::replace(&mut f.request.data, character(1, &modded, 7));
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused);
        f.request.data = character(2, &look(), 7);
        assert!(f.write().is_err(), "another character's save");
        f.request.data = keep;
        f.request.expected_sidecar.push(' ');
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused, "sidecar changed since it was read");
        f.request.expected_sidecar.pop();
        f.request.expected_save[40] ^= 1;
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused, "save changed since it was read");
        f.request.expected_save[40] ^= 1;
        f.request.game_id = "another".into();
        assert!(f.write().is_err());
        f.request.game_id = f.install.id.clone();
        // nothing was written by the refusals
        assert_eq!(f.sidecar(), f.request.expected_sidecar);
        assert_eq!(std::fs::read(&f.target).unwrap(), f.request.expected_save);
        let f = Fixture::new(r#"{"keep": 1}"#);
        assert_eq!(f.write().unwrap_err().code, ErrorCode::Refused, "no layer to take fields out of");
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
        assert_eq!(std::fs::read_to_string(f.side.with_extension("json.prev")).unwrap(), f.request.expected_sidecar);
    }
}
