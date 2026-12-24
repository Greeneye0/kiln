//! Client requirements of a registry-only data pack. Read the shipped Kiln field metadata, not game paths.
use super::LMod;
use std::collections::{BTreeSet, HashMap};
use std::sync::OnceLock;

type Fields = HashMap<(String, String), Option<u8>>;
struct Table {
    fields: Fields,
    texts: BTreeSet<String>,
}
fn table() -> &'static Table {
    static TABLE: OnceLock<Table> = OnceLock::new();
    TABLE.get_or_init(|| {
        fn visit(out: &mut Fields, registry: &str, prefix: &str, fields: &serde_json::Value, read_only: bool) {
            let Some(fields) = fields.as_object() else { return };
            for (name, spec) in fields {
                let path = format!("{prefix}{name}");
                let ro = spec["readOnly"].as_bool().unwrap_or(read_only);
                if spec["type"] == "struct" {
                    visit(out, registry, &format!("{path}."), &spec["fields"], ro);
                    continue;
                }
                let requirement = requirement_of(spec, ro);
                out.insert((registry.into(), path.clone()), requirement);
                if spec["type"] == "list" && spec["of"]["type"] == "struct" {
                    visit(out, registry, &format!("{path}[]."), &spec["of"]["fields"], ro);
                }
            }
        }
        let mut fields = Fields::new();
        let mut texts = BTreeSet::new();
        // G13: Kiln's own declared registries (kiln:rarityRolls, ...: schema/registry/kiln/*.json, the rows
        // tools/registrygen/declared_gen.py writes)
        let own: serde_json::Value = serde_json::from_str(include_str!("declared.g.json")).expect("Kiln's declared registries' table");
        for (registry, doc) in own["registries"].as_object().into_iter().flatten() {
            for (path, row) in doc["fields"].as_object().into_iter().flatten() {
                fields.insert((registry.clone(), path.clone()), requirement_of(row, row["readOnly"].as_bool().unwrap_or(false)));
            }
        }
        for text in [
            include_str!("../../../../schema/registry/items.json"),
            include_str!("../../../../schema/registry/recipes.json"),
            include_str!("../../../../schema/registry/loot.json"),
            include_str!("../../../../schema/registry/drops.json"),
            include_str!("../../../../schema/registry/balance.json"),
            // dev.32 (experimental)
            include_str!("../../../../schema/registry/creatures.json"),
            include_str!("../../../../schema/registry/arsenals.json"),
            include_str!("../../../../schema/registry/perks.json"),
            include_str!("../../../../schema/registry/skills.json"),
            include_str!("../../../../schema/registry/knowledge.json"),
            include_str!("../../../../schema/registry/stations.json"),
            include_str!("../../../../schema/registry/buffs.json"),
            include_str!("../../../../schema/registry/abilities.json"),
            include_str!("../../../../schema/registry/world.json"),
            include_str!("../../../../schema/registry/difficulty.json"),
            include_str!("../../../../schema/registry/limits.json"),
            include_str!("../../../../schema/registry/lootRules.json"),
            include_str!("../../../../schema/registry/randomLoot.json"),
            // dev.32 round 2 (experimental)
            include_str!("../../../../schema/registry/impacts.json"),
            include_str!("../../../../schema/registry/storage.json"),
            // dev.32 round 3, the Gate (experimental)
            include_str!("../../../../schema/registry/materials.json"),
            include_str!("../../../../schema/registry/terrainMaterials.json"),
            include_str!("../../../../schema/registry/spawns.json"),
            // 0.2.0-dev.32.1: the player templates' movement values
            include_str!("../../../../schema/registry/movement.json"),
            // 0.2.0-dev.32.2: the host's named world-setting presets (joining clients need no local copy)
            include_str!("../../../../schema/registry/difficultyPresets.json"),
            // 0.2.0-dev.32.2 (client-looks): registries each player's own game owns (localOnly: the client's own mod authors them)
            include_str!("../../../../schema/registry/difficultyUi.json"),
            include_str!("../../../../schema/registry/fog.json"),
            include_str!("../../../../schema/registry/mapZoom.json"),
            include_str!("../../../../schema/registry/intro.json"),
            include_str!("../../../../schema/registry/mapMarkerLooks.json"),
            // 0.2.0-dev.33.30: the game's lore notes (texts alone, no fields)
            include_str!("../../../../schema/registry/lore.json"),
        ] {
            let doc: serde_json::Value = serde_json::from_str(text).expect("shipped registry schema");
            let registry = doc["registry"].as_str().expect("registry name");
            visit(&mut fields, registry, "", &doc["fields"], false);
            aliases(&mut fields, registry, &doc["aliases"]);
            if doc["entry"]["texts"].as_array().is_some_and(|t| !t.is_empty()) {
                texts.insert(registry.into());
            }
        }
        Table { fields, texts }
    })
}
fn fields() -> &'static Fields {
    &table().fields
}
fn has_texts(registry: &str) -> bool {
    table().texts.contains(registry)
}

/// A schema's other names of fields ("aliases", 0.2.0-dev.32.1, EMBER Q2: balance.playerLevelMax is xpCurve.levelMax,
/// shroudTime.base is fogResistance.base): Kiln reads an edit naming one as that field, so it asks of a joined client what the
/// field asks. A leaf alias names one field; a struct alias every leaf of a struct at the root, under its own name.
fn aliases(out: &mut Fields, registry: &str, aliases: &serde_json::Value) {
    for (alias, a) in aliases.as_object().into_iter().flatten() {
        let Some(of) = a["of"].as_str() else { continue };
        let under = format!("{of}.");
        let rows: Vec<(String, Option<u8>)> = out
            .iter()
            .filter(|((r, path), _)| r == registry && (path == of || path.starts_with(&under)))
            .map(|((_, path), need)| (format!("{alias}{}", &path[of.len()..]), *need))
            .collect();
        for (path, need) in rows {
            out.entry((registry.into(), path)).or_insert(need);
        }
    }
}

/// What a field's edit asks of a joined client (its "joinedClient"): 0 none, 1 Kiln, 2 the mod; None: no claim (read-only,
/// unknown timing).
fn requirement_of(spec: &serde_json::Value, read_only: bool) -> Option<u8> {
    if read_only { return None }
    match spec["joinedClient"].as_str() {
        Some("serverOnly") => Some(0),
        Some("now" | "worldLoad") => Some(1),
        Some("restart" | "localOnly") => Some(2),
        _ => None, // unknown timing/raw data is not a safety claim
    }
}

/// G13: the declared registries of the mods being linted (each mod folder's registries/<name>.json, DESIGN 6.2), so a pack
/// that edits another mod's declared registry gets the same advice from its fields' "joinedClient".
pub(super) fn declared_fields(mods: &[LMod]) -> Fields {
    fn visit(out: &mut Fields, registry: &str, prefix: &str, fields: &serde_json::Value, read_only: bool) {
        let Some(fields) = fields.as_object() else { return };
        for (name, spec) in fields {
            let path = format!("{prefix}{name}");
            let ro = spec["readOnly"].as_bool().unwrap_or(read_only);
            if spec["type"] == "struct" {
                visit(out, registry, &format!("{path}."), &spec["fields"], ro);
                continue;
            }
            // a mod's declaration may leave joinedClient out: its field counts as serverOnly (Kiln holds a kiln back-end's
            // values on each side; a binder's are its code's), and assumed() says so in KL213's advice
            let mut spec = spec.clone();
            if spec.get("joinedClient").is_none() && let Some(o) = spec.as_object_mut() { o.insert("joinedClient".into(), "serverOnly".into()); }
            out.insert((registry.into(), path.clone()), requirement_of(&spec, ro));
            if spec["type"] == "list" && spec["of"]["type"] == "struct" {
                visit(out, registry, &format!("{path}[]."), &spec["of"]["fields"], ro);
            }
        }
    }
    let mut out = Fields::new();
    for m in mods {
        let Ok(rd) = std::fs::read_dir(m.root.join("registries")) else { continue };
        let mut files: Vec<_> = rd.flatten().map(|e| e.path()).filter(|p| p.extension().is_some_and(|x| x.eq_ignore_ascii_case("json"))).collect();
        files.sort();
        for p in files.into_iter().take(64) {
            let Ok(text) = std::fs::read_to_string(&p) else { continue };
            let Ok(doc) = serde_json::from_str::<serde_json::Value>(&text) else { continue };
            let Some(name) = doc["registry"].as_str() else { continue };
            if !name.contains(':') || name.starts_with("kiln:") { continue }
            visit(&mut out, name, "", &doc["fields"], false);
        }
    }
    out
}

/// KL213's hint for a pack that edits a declared field whose declaration gives no joinedClient (taken as serverOnly): the
/// first such field, "<registry>.<field>".
pub(super) fn assumed(m: &LMod, mods: &[LMod]) -> Option<String> {
    let mut named = std::collections::BTreeSet::new();
    for file in &m.files {
        if file.kind != "content" { continue }
        let Some(section) = file.root.as_ref().and_then(|r| r.get("registry")) else { continue };
        for phase in ["add", "alter", "final"] {
            for edit in section.get(phase).and_then(|b| b.as_array()).into_iter().flatten() {
                let (Some(registry), Some(field)) = (edit.str_of("registry"), edit.str_of("field")) else { continue };
                let Some(g) = generic_field(field) else { continue };
                if registry.contains(':') && !registry.starts_with("kiln:") { named.insert((registry.to_string(), g)); }
            }
        }
    }
    if named.is_empty() { return None }
    for d in mods {
        let Ok(rd) = std::fs::read_dir(d.root.join("registries")) else { continue };
        for p in rd.flatten().map(|e| e.path()) {
            let Ok(doc) = std::fs::read_to_string(&p).map_err(|_| ()).and_then(|t| serde_json::from_str::<serde_json::Value>(&t).map_err(|_| ())) else { continue };
            let Some(name) = doc["registry"].as_str() else { continue };
            for (registry, field) in &named {
                if registry != name { continue }
                let mut spec = &doc["fields"];
                for part in field.replace("[]", "").split('.') {
                    spec = if spec[part].is_object() { &spec[part] } else { &spec["fields"][part] };
                    if spec["type"] == "list" { spec = &spec["of"]; }
                }
                if spec.is_object() && spec.get("joinedClient").is_none() {
                    return Some(format!("{name}'s declaration gives {field} no joinedClient: it counts as serverOnly"));
                }
            }
        }
    }
    None
}

/// The registries the field/texts table holds (tests: every shipped schema is one of them).
#[cfg(test)]
pub(super) fn registries() -> std::collections::BTreeSet<String> {
    let t = table();
    t.fields.keys().map(|(registry, _)| registry.clone()).chain(t.texts.iter().cloned()).collect()
}

fn generic_field(path: &str) -> Option<String> {
    let mut result = String::new();
    let mut rest = path;
    while let Some(i) = rest.find('[') {
        result.push_str(&rest[..i]);
        let end = rest[i..].find(']')? + i;
        let index = &rest[i + 1..end];
        if !index.is_empty() && index != "*" && !index.bytes().all(|c| c.is_ascii_digit()) { return None }
        result.push_str("[]");
        rest = &rest[end + 1..];
    }
    result.push_str(rest);
    Some(result)
}

fn field_requirement(registry: &str, path: &str, declared: &Fields) -> Option<u8> {
    let field = generic_field(path)?;
    let table = if registry.contains(':') && !registry.starts_with("kiln:") { declared } else { fields() };
    let direct = table.get(&(registry.into(), field.clone()));
    direct.or_else(|| field.strip_suffix("[]").and_then(|parent| table.get(&(registry.into(), parent.into())))).copied().flatten()
}

pub(super) fn clients(m: &LMod, mods: &[LMod]) -> Option<&'static str> {
    // G13: the declared registries of the mods linted with this one (read only when the pack names one)
    let declared = std::cell::OnceCell::new();
    let declared_of = |registry: &str| -> &Fields { if registry.contains(':') { declared.get_or_init(|| declared_fields(mods)) } else { static NONE: OnceLock<Fields> = OnceLock::new(); NONE.get_or_init(Fields::new) } };
    let manifest = m.manifest()?.root.as_ref()?;
    if m.native || manifest.str_of("entryAssembly").is_some_and(|s| !s.is_empty()) || manifest.get("native").is_some() { return None }
    let mut requirement = 0;
    let mut edits = 0;
    for file in &m.files {
        if file.kind == "manifest" { continue }
        if file.kind != "content" { return None }
        let root = file.root.as_ref()?;
        if root.as_object()?.iter().any(|member| !matches!(member.key.as_str(), "$schema" | "format" | "registry")) { return None }
        let section = root.get("registry")?;
        for phase in ["add", "alter", "final"] {
            let Some(batch) = section.get(phase) else { continue };
            for edit in batch.as_array()? {
                if edit.get("raw").is_some() { return None }
                let registry = edit.str_of("registry")?;
                let need = if let Some(operation) = edit.str_of("entry") {
                    match (registry, operation) {
                        ("loot", "remove") | ("drops", "add") => 0,
                        ("items" | "recipes", "add" | "remove") => 1,
                        _ => return None,
                    }
                } else if let Some(field) = edit.str_of("field") {
                    field_requirement(registry, field, declared_of(registry))?
                } else if has_texts(registry) && (edit.get("name").is_some() || edit.get("description").is_some()) {
                    1
                } else {
                    return None;
                };
                requirement = requirement.max(need);
                if let Some(overrides) = edit.get("fields") {
                    for field in overrides.as_object()? {
                        requirement = requirement.max(field_requirement(registry, &field.key, declared_of(registry))?);
                    }
                }
                edits += 1;
            }
        }
    }
    (edits > 0).then_some(match requirement { 0 => "none", 1 => "kiln", _ => "mod" })
}
