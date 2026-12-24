// SPDX-License-Identifier: MIT
//! `kilnctl gate status|conflicts|show|holds` (0.2.0-dev.32, the Gate's Conflicts, DESIGN 7.2; docs/kiln/kilnctl.md): what the
//! Gate did, from `<game>/kiln/state/registry.json` (its Gate members: `gate`, `instance`, `raw`, `events`, `actions`,
//! `loaders`, `declared`, and the asset registry's `assets`; written by kiln.content at each report and again while a world runs when they changed) and, for one
//! key's journal, from the running server through the control folder (`gate show <ref>`, Kiln.Host). The lab gate
//! (`kilnctl gate <name>`, `kilnctl gate lab <name>`) is gate.rs. Read-only: nothing here writes a file of the game's.
use anyhow::{Context, Result, bail};
use serde_json::Value;
use std::collections::BTreeSet;
use std::path::Path;

/// registry.json, relative to the game folder.
pub const REPORT_REL: &str = "kiln/state/registry.json";

/// The rows each list prints before "... and N more".
const SHOWN: usize = 40;

pub fn read(game: &Path) -> Result<Value> {
    let path = game.join(REPORT_REL);
    let text = std::fs::read_to_string(&path).with_context(|| format!("{} (start the game or server once with Kiln)", path.display()))?;
    serde_json::from_str(&text).with_context(|| format!("{} is not JSON", path.display()))
}

fn s<'a>(v: &'a Value, k: &str) -> &'a str {
    v.get(k).and_then(Value::as_str).unwrap_or("")
}
fn n(v: &Value, k: &str) -> u64 {
    v.get(k).and_then(Value::as_u64).unwrap_or(0)
}
fn rows<'a>(v: &'a Value, k: &str) -> &'a [Value] {
    v.get(k).and_then(Value::as_array).map(Vec::as_slice).unwrap_or(&[])
}
fn value_text(v: Option<&Value>) -> String {
    match v {
        None | Some(Value::Null) => "-".into(),
        Some(Value::String(t)) => t.clone(),
        Some(x) => x.to_string(),
    }
}
fn generation_word(w: &Value) -> &'static str {
    if n(w, "generation") == 1 { "new SDK" } else { "old SDK" }
}
fn more(lines: &mut Vec<String>, total: usize, what: &str) {
    if total > SHOWN {
        lines.push(format!("  ... and {} more {what} ({REPORT_REL} has them all)", total - SHOWN));
    }
}
/// `more` for a Gate list, and the rows registry.json itself left out at its cap (gate.truncated.<list>; review-gate-g14):
/// then the file does not have them all.
fn more_gate(lines: &mut Vec<String>, total: usize, doc: &Value, lists: &[&str], what: &str) {
    let cut: u64 = doc.get("gate").and_then(|g| g.get("truncated")).map(|t| lists.iter().map(|l| n(t, l)).sum()).unwrap_or(0);
    if cut == 0 {
        return more(lines, total, what);
    }
    if total > SHOWN {
        lines.push(format!("  ... and {} more {what} ({REPORT_REL} has them)", total - SHOWN));
    }
    lines.push(format!("  ... and {cut} more {what} left out of {REPORT_REL} itself (its cap: 2,000 rows a list)"));
}

/// The definitions' writer rows of mods built before the Gate on fields a mod built for it also writes ("old-SDK layers lie
/// below new-SDK layers"): Kiln's older paths and generation-0 registry edits, not the archive's base or the drift probe.
pub fn old_below_new(doc: &Value) -> usize {
    rows(doc, "fields")
        .iter()
        .filter(|f| rows(f, "writers").iter().any(|w| n(w, "generation") == 1))
        .map(|f| {
            rows(f, "writers")
                .iter()
                .filter(|w| n(w, "generation") != 1 && matches!(s(w, "kind"), "registry" | "oldPatch" | "oldPack" | "code"))
                .count()
        })
        .sum()
}

/// `kilnctl status`'s line ("gate  12 holds (3 mods), 2 old-SDK layers below new ones, 0 drifted"); None: the file has no
/// Gate member (a Kiln before the Gate, or none started yet).
pub fn status_line(doc: &Value) -> Option<String> {
    let c = doc.get("gate")?.get("counts")?;
    let mods = n(c, "holdMods");
    Some(format!(
        "{} hold{} ({} mod{}), {} old-SDK layer{} below new ones, {} drifted",
        n(c, "holds"),
        if n(c, "holds") == 1 { "" } else { "s" },
        mods,
        if mods == 1 { "" } else { "s" },
        old_below_new(doc),
        if old_below_new(doc) == 1 { "" } else { "s" },
        n(c, "drifted")
    ))
}

fn no_gate(doc: &Value) -> Result<&Value> {
    match doc.get("gate") {
        Some(g) => Ok(g),
        None => bail!("{REPORT_REL} has no Gate members: a Kiln before 0.2.0-dev.32, or kiln.gate did not start (kiln.log says why)"),
    }
}

/// `kilnctl gate status`: the Gate's turn, holds, queue, budgets and what became of removed mods' values.
pub fn status_lines(doc: &Value) -> Result<Vec<String>> {
    let g = no_gate(doc)?;
    let c = &g["counts"];
    let mut out = vec![format!("read      {} (the report itself: {})", s(g, "written"), s(doc, "written"))];
    out.push(format!(
        "holds     {} active ({} mod{}){}",
        n(c, "holds"),
        n(c, "holdMods"),
        if n(c, "holdMods") == 1 { "" } else { "s" },
        if g.get("holdsEnabled") == Some(&Value::Bool(false)) { "; holds are switched off (kiln.json \"gate\": {\"holds\": false})" } else { "" }
    ));
    out.push(format!("once      {} write(s) still journaled; {} raw entr{}", n(c, "once"), n(c, "raw"), if n(c, "raw") == 1 { "y" } else { "ies" }));
    if let Some(worlds) = g.get("worlds").and_then(Value::as_object) {
        for (side, w) in worlds {
            if n(w, "turns") == 0 && n(w, "holds") == 0 && n(w, "queued") == 0 {
                continue;
            }
            out.push(format!(
                "{side:<9} step {}, {} turns, {} queued, {} applied, {} clamped, {} refused, {} dropped; turn {} us (max {}), holds {} us, hold lag {}; journal {} ({} dropped); game changes {}; frame reads {} ({} over budget)",
                n(w, "step"), n(w, "turns"), n(w, "queued"), n(w, "applied"), n(w, "clamped"), n(w, "refused"), n(w, "dropped"),
                n(w, "turnUsLast"), n(w, "turnUsMax"), n(w, "holdsUsLast"), n(w, "holdLag"), n(w, "journal"), n(w, "journalDropped"),
                n(w, "gameChanges"), n(w, "frameReads"), n(w, "frameOver")
            ));
        }
    }
    let removed: Vec<String> = ["reverted", "kept", "drifted", "parked", "dropped", "released", "pending", "uncertain", "restored", "unpatched", "other"]
        .iter()
        .filter(|k| n(c, k) > 0)
        .map(|k| format!("{} {k}", n(c, k)))
        .collect();
    out.push(format!("removals  {}", if removed.is_empty() { "none".to_string() } else { removed.join(", ") }));
    out.push(format!("same turn {} line(s); loaders {} best effort; old-SDK layers below new ones: {}", n(c, "sameTurn"), n(c, "bestEffort"), old_below_new(doc)));
    Ok(out)
}

/// Which sections `kilnctl gate conflicts` prints (none chosen: every one).
#[derive(Debug, Clone, Copy, Default)]
pub struct Sections {
    pub definitions: bool,
    pub instance: bool,
    pub removals: bool,
    pub raw: bool,
    pub events: bool,
    pub loaders: bool,
    pub declared: bool,
    pub assets: bool,
}
impl Sections {
    fn all(self) -> Self {
        let any = self.definitions || self.instance || self.removals || self.raw || self.events || self.loaders || self.declared || self.assets;
        if any { self } else { Sections { definitions: true, instance: true, removals: true, raw: true, events: true, loaders: true, declared: true, assets: true } }
    }
}

/// `kilnctl gate conflicts`: per section, who touches what (the launcher's Conflicts page, as text).
pub fn conflicts_lines(doc: &Value, which: Sections) -> Result<Vec<String>> {
    let which = which.all();
    let mut out = Vec::new();
    if which.definitions {
        out.push("definitions: fields where old-SDK layers lie below new-SDK layers (mods built for the Gate stack on top, whatever the load order)".into());
        let mixed: Vec<&Value> = rows(doc, "fields").iter().filter(|f| rows(f, "writers").iter().any(|w| n(w, "generation") == 1)).collect();
        for f in mixed.iter().take(SHOWN) {
            let chain: Vec<String> = rows(f, "writers")
                .iter()
                .map(|w| {
                    let who = if s(w, "who").is_empty() { s(w, "mod") } else { s(w, "who") };
                    let mut t = format!("{who} ({}) {}", generation_word(w), value_text(w.get("value")));
                    if s(w, "base") == "game" {
                        t += &format!(" on the game's {}, {} had it stacked", value_text(w.get("gameValue")), value_text(w.get("stacked")));
                    }
                    t
                })
                .collect();
            out.push(format!("  {}[{}].{} = {}: {}", s(f, "registry"), s(f, "id"), s(f, "field"), value_text(f.get("result")), chain.join(" < ")));
        }
        if mixed.is_empty() {
            out.push("  none".into());
        }
        more(&mut out, mixed.len(), "fields");
    }
    if which.instance {
        out.push("live values (instance registries): holds and one-time writes per field".into());
        let inst = rows(doc, "instance");
        for r in inst.iter().take(SHOWN) {
            let ws: Vec<String> = rows(r, "writers")
                .iter()
                .map(|w| {
                    let cadence = if s(w, "cadence").is_empty() { String::new() } else { format!(", {}", s(w, "cadence")) };
                    let gone = if w.get("removed") == Some(&Value::Bool(true)) { ", mod removed, no longer in effect" } else { "" };
                    format!("{} {} ({}{cadence}, {} key(s), {} on removal{gone})", s(w, "who"), s(w, "kind"), generation_word(w), n(w, "keys"), s(w, "removal"))
                })
                .collect();
            out.push(format!("  {}.{}: {} key(s), {} game change(s): {}", s(r, "registry"), s(r, "field"), n(r, "keys"), n(r, "gameChanges"), ws.join("; ")));
        }
        if inst.is_empty() {
            out.push("  none".into());
        }
        more_gate(&mut out, inst.len(), doc, &["instance"], "fields");
    }
    if which.removals {
        out.push("removed mods: what became of their live values".into());
        let rem = doc.get("gate").map(|g| rows(g, "removals")).unwrap_or(&[]);
        for r in rem.iter().take(SHOWN) {
            let detail = if s(r, "detail").is_empty() { String::new() } else { format!(" ({})", s(r, "detail")) };
            let who = if s(r, "who").is_empty() { String::new() } else { format!(", changed by {}", s(r, "who")) };
            out.push(format!("  {} {}: {}{detail}{who}", s(r, "mod"), s(r, "ref"), s(r, "outcome")));
        }
        if rem.is_empty() {
            out.push("  none".into());
        }
        more_gate(&mut out, rem.len(), doc, &["removals"], "removals");
    }
    if which.events {
        out.push("events and actions: which mods touch which kind".into());
        let ev = rows(doc, "events");
        for e in ev.iter().take(SHOWN) {
            let ws: Vec<String> = rows(e, "writers")
                .iter()
                .map(|w| {
                    let by = if s(w, "overriddenBy").is_empty() { String::new() } else { format!(", {} overridden by {}", n(w, "overridden"), s(w, "overriddenBy")) };
                    format!("{} {} write(s){by}", s(w, "who"), n(w, "writes"))
                })
                .collect();
            out.push(format!("  event {}.{}: {}", s(e, "event"), s(e, "field"), ws.join("; ")));
        }
        let acts = rows(doc, "actions");
        for a in acts.iter().take(SHOWN) {
            let ws: Vec<String> = rows(a, "writers")
                .iter()
                .map(|w| {
                    let noted = if n(w, "noted") > 0 { format!(", {} noted (an old API, at once)", n(w, "noted")) } else { String::new() };
                    let refused = if n(w, "refused") > 0 { format!(", {} refused", n(w, "refused")) } else { String::new() };
                    format!("{} {} call(s){noted}{refused}", s(w, "who"), n(w, "calls"))
                })
                .collect();
            out.push(format!("  action {}: {}", s(a, "action"), ws.join("; ")));
        }
        if ev.is_empty() && acts.is_empty() {
            out.push("  none".into());
        }
        more_gate(&mut out, ev.len().max(acts.len()), doc, &["events", "actions"], "rows");
    }
    if which.raw {
        out.push("raw entries (the native tier: game paths and symbols, writes and patches)".into());
        let raw = rows(doc, "raw");
        for r in raw.iter().take(SHOWN) {
            let covered = if s(r, "covered").is_empty() { String::new() } else { format!(", the Kiln field {}", s(r, "covered")) };
            let outcome = if s(r, "outcome").is_empty() { String::new() } else { format!(", {}", s(r, "outcome")) };
            out.push(format!("  {} {} by {} ({}, {}{covered}{outcome})", s(r, "kind"), s(r, "ref"), s(r, "who"), generation_word(r), s(r, "class")));
        }
        if raw.is_empty() {
            out.push("  none".into());
        }
        more_gate(&mut out, raw.len(), doc, &["raw"], "raw entries");
    }
    if which.loaders {
        out.push("other loaders".into());
        let ls = rows(doc, "loaders");
        for l in ls.iter().take(SHOWN) {
            if s(l, "how") == "outside" {
                out.push(format!("  {}: installed beside Kiln, best effort: {}", s(l, "loader"), s(l, "detail")));
            } else {
                let pkgs: Vec<&str> = rows(l, "packages").iter().filter_map(Value::as_str).collect();
                let own = if s(l, "ownCode") == "bestEffort" { "; their own native code is seen after the fact (best effort)" } else { "" };
                out.push(format!("  {}: hosted, {} package(s) routed through the Gate ({}){own}", s(l, "loader"), pkgs.len(), pkgs.join(", ")));
            }
        }
        if ls.is_empty() {
            out.push("  none".into());
        }
        more_gate(&mut out, ls.len(), doc, &["loaders"], "loaders");
    }
    if which.assets {
        // the asset registry (G12, kiln.assets' registry_json): who serves each asset with a layer, and its conflict lines
        out.push("assets (models, textures, sounds, effects mods add or replace)".into());
        let a = doc.get("assets");
        let entries = a.map(|a| rows(a, "entries")).unwrap_or(&[]);
        for e in entries.iter().take(SHOWN) {
            let layers: Vec<String> = rows(e, "layers")
                .iter()
                .map(|l| format!("{} ({}{})", s(l, "who"), generation_word(l), if l.get("served") == Some(&Value::Bool(true)) { ", served" } else { "" }))
                .collect();
            out.push(format!("  {} ({}): served {}; layers {}", s(e, "id"), s(e, "kind"), value_text(e.get("winner")), layers.join(", ")));
        }
        for c in a.map(|a| rows(a, "conflicts")).unwrap_or(&[]).iter().take(SHOWN) {
            out.push(format!("  conflict {}: {}", s(c, "asset"), s(c, "text")));
        }
        if entries.is_empty() {
            out.push("  none".into());
        }
        more(&mut out, entries.len(), "assets");
    }
    if which.declared {
        out.push("declared registries".into());
        let ds = rows(doc, "declared");
        for d in ds.iter().take(SHOWN) {
            let refused: Vec<&str> = rows(d, "refused").iter().filter_map(Value::as_str).collect();
            if s(d, "registry").is_empty() {
                out.push(format!("  refused: {} in {}: {}", s(d, "declaredBy"), s(d, "source"), refused.join("; ")));
            } else {
                out.push(format!(
                    "  {} {} ({}, declared by {} in {}): {} field(s), {} entr{}{}",
                    s(d, "registry"), s(d, "version"), s(d, "backend"), s(d, "declaredBy"), s(d, "source"), n(d, "fields"), n(d, "entries"),
                    if n(d, "entries") == 1 { "y" } else { "ies" },
                    if refused.is_empty() { String::new() } else { format!("; refused: {}", refused.join("; ")) }
                ));
            }
        }
        if ds.is_empty() {
            out.push("  none".into());
        }
    }
    Ok(out)
}

/// `kilnctl gate holds [--mod <id>]`: every held field (pin, min, max, range), its owner, cadence and removal choice.
pub fn holds_lines(doc: &Value, only: Option<&str>) -> Result<Vec<String>> {
    no_gate(doc)?;
    let only = only.map(str::to_lowercase);
    let mut out = Vec::new();
    let mut mods = BTreeSet::new();
    for r in rows(doc, "instance") {
        for w in rows(r, "writers") {
            let who = s(w, "who");
            if w.get("removed") == Some(&Value::Bool(true))
                || !s(w, "kind").starts_with("hold:")
                || only.as_deref().is_some_and(|m| who.to_lowercase() != m)
            {
                continue;
            }
            mods.insert(who.to_string());
            let cadence = if s(w, "cadence").is_empty() { "step" } else { s(w, "cadence") };
            out.push(format!(
                "  {}.{}: {} {} on {} key(s) ({}, every {cadence}; on removal: {})",
                s(r, "registry"), s(r, "field"), who, &s(w, "kind")["hold:".len()..], n(w, "keys"), generation_word(w), s(w, "removal")
            ));
        }
    }
    let head = match (&only, out.len()) {
        (Some(m), 0) => format!("{m} holds nothing"),
        (_, 0) => "no holds".to_string(),
        (_, k) => format!("{k} held field(s) by {} mod(s)", mods.len()),
    };
    out.insert(0, head);
    Ok(out)
}

/// A ref's registry and field: "creatureState[e:12.3].health" -> ("creatureState", Some("e:12.3"), "health").
pub fn split_ref(r: &str) -> Option<(&str, Option<&str>, &str)> {
    if let Some(lb) = r.find('[') {
        let rb = r[lb..].find("].")? + lb;
        Some((&r[..lb], Some(&r[lb + 1..rb]), &r[rb + 2..]))
    } else {
        let dot = r.find('.')?;
        Some((&r[..dot], None, &r[dot + 1..]))
    }
}

/// `kilnctl gate show <ref>` without a running server: the file's rows for that field (a definitions field's writer chain,
/// an instance field's aggregated row); one key's journal needs the running server.
pub fn show_offline_lines(doc: &Value, reference: &str) -> Result<Vec<String>> {
    let Some((registry, key, field)) = split_ref(reference) else {
        bail!("{reference}: give <registry>[<key>].<field> (\"creatureState[e:12.3].health\") or <registry>.<field>");
    };
    let mut out = Vec::new();
    for f in rows(doc, "fields") {
        if s(f, "registry") == registry && s(f, "field") == field && key.is_none_or(|k| s(f, "id") == k) {
            out.push(format!("{}[{}].{}: base {} ({}), result {} (winner {})", registry, s(f, "id"), field,
                value_text(f.get("base").and_then(|b| b.get("value"))), f.get("base").map(|b| s(b, "origin")).unwrap_or(""),
                value_text(f.get("result")), value_text(f.get("winner"))));
            for w in rows(f, "writers") {
                let who = if s(w, "who").is_empty() { s(w, "mod") } else { s(w, "who") };
                let base = match s(w, "base") {
                    "game" => format!(", on the game's {} ({} had it stacked)", value_text(w.get("gameValue")), value_text(w.get("stacked"))),
                    "beneath" => ", on the value beneath".to_string(),
                    _ => String::new(),
                };
                out.push(format!("  {} {} ({}): {}{base}", s(w, "kind"), who, generation_word(w), value_text(w.get("value"))));
            }
        }
    }
    for r in rows(doc, "instance") {
        if s(r, "registry") == registry && s(r, "field") == field {
            let sample: Vec<&str> = rows(r, "sample").iter().filter_map(Value::as_str).collect();
            out.push(format!("{registry}.{field}: {} key(s) ({}), {} game change(s)", n(r, "keys"), sample.join(", "), n(r, "gameChanges")));
            for w in rows(r, "writers") {
                let gone = if w.get("removed") == Some(&Value::Bool(true)) { ", mod removed, no longer in effect" } else { "" };
                out.push(format!("  {} {} ({}, {} key(s), on removal: {}{gone})", s(w, "kind"), s(w, "who"), generation_word(w), n(w, "keys"), s(w, "removal")));
            }
        }
    }
    if out.is_empty() {
        out.push(format!("{reference}: no row in {REPORT_REL} (its last report: no mod wrote or held it then)"));
    }
    // review-gate-g14: these are the last report's rows, whether or not it has one of this registry; one key's journal is the
    // running server's (the last save's Gate bundle is not read)
    if key.is_some() {
        out.push(format!(
            "one key's journal (its value before the first write, Kiln's last value, the game's changes): with the server running; \
             these are {REPORT_REL}'s rows of the last report (the last save's Gate bundle is not read)"
        ));
    }
    Ok(out)
}

/// One key's journal from the running server (kiln.gate journal_json through Kiln.Host's `gate show`).
pub fn show_live_lines(j: &Value) -> Vec<String> {
    let mut out = vec![format!("{} (live)", s(j, "ref"))];
    if j.get("journal") == Some(&Value::Null) {
        out.push("  no journal: no mod wrote or holds this key".into());
        return out;
    }
    if let Some(raw) = j.get("raw").and_then(Value::as_array) {
        for r in raw {
            out.push(format!("  {} {} ({}): {}", s(r, "kind"), s(r, "who"), generation_word(r), s(r, "outcome")));
        }
        return out;
    }
    out.push(format!("  base {} (before the first mod's write), last {} (Kiln's last value)", value_text(j.get("base")), value_text(j.get("last"))));
    for w in rows(j, "writers") {
        out.push(format!("  {} {} {} {} ({}; {} write(s), last at step {}; on removal: {})", s(w, "kind"), s(w, "who"), s(w, "op"),
            value_text(w.get("value")), generation_word(w), n(w, "writes"), n(w, "step"), s(w, "removal")));
    }
    for h in rows(j, "holds") {
        let view = if s(h, "view") == "server" { " (the server's)" } else { "" };
        out.push(format!("  hold {} {} lo {} hi {} ({}, every {}; on removal: {}){view}", s(h, "hold"), s(h, "who"),
            value_text(h.get("lo")), value_text(h.get("hi")), generation_word(h), if s(h, "cadence").is_empty() { "step" } else { s(h, "cadence") },
            if s(h, "removal").is_empty() { "revert" } else { s(h, "removal") }));
    }
    if let Some(g) = j.get("game") {
        out.push(format!("  the game's own changes: {} (last {} at step {})", n(g, "count"), value_text(g.get("last")), n(g, "step")));
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn doc() -> Value {
        json!({
            "format": 1, "written": "2026-11-29T12:00:00Z",
            "fields": [
                {"registry": "items", "id": "game:wood", "field": "maxStack", "base": {"origin": "archive", "value": 250}, "result": 2001, "winner": "plusone",
                 "writers": [{"kind": "code", "mod": "bigstacks", "value": 1000},
                             {"kind": "registry", "mod": "newstacks", "generation": 1, "base": "game", "gameValue": 250, "stacked": 2000, "value": 500},
                             {"kind": "registry", "mod": "plusone", "generation": 1, "base": "beneath", "value": 2001}]},
                {"registry": "items", "id": "game:stone", "field": "maxStack", "base": {"origin": "archive", "value": 20}, "result": 40, "winner": "old",
                 "writers": [{"kind": "registry", "mod": "old", "value": 40}]}
            ],
            "gate": {"format": 1, "written": "2026-11-29T12:00:05Z", "holdsEnabled": true,
                     "worlds": {"server": {"step": 90, "turns": 90, "holds": 2, "queued": 0}, "client": {"step": 0, "turns": 0}},
                     "removals": [{"mod": "gone", "ref": "creatureState[e:3.1].health", "outcome": "drifted", "detail": "released", "who": "the game"}],
                     "counts": {"holds": 2, "holdMods": 1, "once": 1, "raw": 1, "sameTurn": 0, "bestEffort": 1, "drifted": 1, "reverted": 0}},
            "instance": [{"registry": "creatureState", "field": "attributes.stamina", "keys": 2, "gameChanges": 14, "sample": ["e:1.1", "e:2.1"],
                          "writers": [{"who": "staminapin", "kind": "hold:min", "generation": 1, "keys": 2, "removal": "keep", "cadence": "step"}]},
                         {"registry": "creatureState", "field": "health", "keys": 1, "gameChanges": 0, "sample": ["e:1.1"],
                          "writers": [{"who": "oldheal", "kind": "once", "generation": 0, "keys": 1, "removal": "revert"}]}],
            "raw": [{"ref": "sym:game.server.tickRate", "kind": "write", "who": "nativetick", "generation": 0, "class": "data", "covered": "worldState.timeScale"}],
            "events": [{"event": "impactEvents", "field": "damage", "writers": [{"who": "e1", "writes": 2, "overridden": 1, "overriddenBy": "e2"}]}],
            "actions": [{"action": "creatureState.damage", "writers": [{"who": "oldcombat", "calls": 5, "noted": 5}]}],
            "loaders": [{"loader": "emf", "how": "hosted", "ownCode": "bestEffort", "packages": ["emf:big_stacks"]},
                        {"loader": "shroudlink", "how": "outside", "bestEffort": true, "detail": "installed beside Kiln"}],
            "declared": [{"registry": "mymod:quests", "declaredBy": "mymod", "source": "registries/quests.json", "backend": "kiln", "version": "1.0.0", "fields": 3, "entries": 2}],
            "assets": {"format": 1, "registry": "assets", "counts": {"entries": 1, "layers": 2, "served": 1, "pending": 0, "conflicts": 1},
                       "entries": [{"id": "game:tex", "kind": "texture", "game": true, "source": "game", "winner": "retexture",
                                    "layers": [{"who": "oldtex", "generation": 0, "served": false}, {"who": "retexture", "generation": 1, "served": true}]}],
                       "conflicts": [{"asset": "game:tex", "kind": "overridden", "winner": "retexture", "losers": ["oldtex"], "certainty": "certain", "text": "retexture over oldtex"}]}
        })
    }

    #[test]
    fn the_status_line_counts_holds_old_sdk_layers_below_new_ones_and_drifted_values() {
        assert_eq!(old_below_new(&doc()), 1);
        assert_eq!(status_line(&doc()).unwrap(), "2 holds (1 mod), 1 old-SDK layer below new ones, 1 drifted");
        assert!(status_line(&json!({"format": 1})).is_none(), "a file without the Gate: no line");
    }

    #[test]
    fn status_shows_the_turn_the_holds_and_the_removals() {
        let l = status_lines(&doc()).unwrap().join("\n");
        assert!(l.contains("holds     2 active (1 mod)"), "{l}");
        assert!(l.contains("server    step 90, 90 turns"), "{l}");
        assert!(!l.contains("client "), "an idle world is left out: {l}");
        assert!(l.contains("removals  1 drifted"), "{l}");
        assert!(status_lines(&json!({"format": 1})).is_err(), "no Gate members: says so");
    }

    #[test]
    fn conflicts_show_both_values_of_a_game_based_op_and_every_section() {
        let l = conflicts_lines(&doc(), Sections::default()).unwrap().join("\n");
        assert!(l.contains("items[game:wood].maxStack = 2001: bigstacks (old SDK) 1000 < newstacks (new SDK) 500 on the game's 250, 2000 had it stacked < plusone (new SDK) 2001"), "{l}");
        assert!(!l.contains("game:stone"), "a field with old-SDK layers only is no mixed field: {l}");
        assert!(l.contains("creatureState.attributes.stamina: 2 key(s), 14 game change(s): staminapin hold:min (new SDK, step, 2 key(s), keep on removal)"), "{l}");
        assert!(l.contains("gone creatureState[e:3.1].health: drifted (released), changed by the game"), "{l}");
        assert!(l.contains("event impactEvents.damage: e1 2 write(s), 1 overridden by e2"), "{l}");
        assert!(l.contains("action creatureState.damage: oldcombat 5 call(s), 5 noted (an old API, at once)"), "{l}");
        assert!(l.contains("write sym:game.server.tickRate by nativetick (old SDK, data, the Kiln field worldState.timeScale)"), "{l}");
        assert!(l.contains("shroudlink: installed beside Kiln, best effort") && l.contains("emf: hosted, 1 package(s)"), "{l}");
        assert!(l.contains("mymod:quests 1.0.0 (kiln, declared by mymod in registries/quests.json): 3 field(s), 2 entries"), "{l}");
        assert!(l.contains("game:tex (texture): served retexture; layers oldtex (old SDK), retexture (new SDK, served)") && l.contains("conflict game:tex: retexture over oldtex"), "{l}");
        let only = conflicts_lines(&doc(), Sections { raw: true, ..Default::default() }).unwrap().join("\n");
        assert!(only.contains("tickRate") && !only.contains("staminapin"), "--raw: that section only: {only}");
    }

    #[test]
    fn holds_list_every_held_field_or_one_mods() {
        let l = holds_lines(&doc(), None).unwrap();
        assert_eq!(l[0], "1 held field(s) by 1 mod(s)");
        assert!(l[1].contains("creatureState.attributes.stamina: staminapin min on 2 key(s) (new SDK, every step; on removal: keep)"), "{l:?}");
        assert_eq!(holds_lines(&doc(), Some("oldheal")).unwrap(), vec!["oldheal holds nothing".to_string()]);
    }

    #[test]
    fn show_reads_the_files_rows_without_a_server_and_the_journal_with_one() {
        assert_eq!(split_ref("creatureState[e:12.3].health"), Some(("creatureState", Some("e:12.3"), "health")));
        assert_eq!(split_ref("worldState.time.scale"), Some(("worldState", None, "time.scale")));
        let d = show_offline_lines(&doc(), "items[game:wood].maxStack").unwrap().join("\n");
        assert!(d.contains("base 250 (archive), result 2001") && d.contains("registry newstacks (new SDK): 500, on the game's 250 (2000 had it stacked)"), "{d}");
        let i = show_offline_lines(&doc(), "creatureState[e:1.1].health").unwrap().join("\n");
        assert!(i.contains("creatureState.health: 1 key(s) (e:1.1)") && i.contains("with the server running"), "{i}");
        assert!(show_offline_lines(&doc(), "nonsense").is_err());
        let live = show_live_lines(&json!({"ref": "creatureState[e:1.1].health", "base": 100, "last": 80,
            "writers": [{"who": "oldheal", "generation": 0, "kind": "once", "op": "set", "value": 80, "writes": 1, "step": 7, "removal": "revert"}],
            "holds": [{"who": "pin", "generation": 1, "hold": "min", "lo": 50, "hi": null, "cadence": "change", "removal": "keep"}],
            "game": {"count": 3, "last": 60, "step": 9}})).join("\n");
        assert!(live.contains("base 100 (before the first mod's write), last 80") && live.contains("once oldheal set 80 (old SDK; 1 write(s), last at step 7")
            && live.contains("hold min pin lo 50 hi - (new SDK, every change; on removal: keep)") && live.contains("the game's own changes: 3 (last 60 at step 9)"), "{live}");
        assert!(show_live_lines(&json!({"ref": "x[k].y", "journal": null})).join("\n").contains("no journal"));
    }

    /// review-gate-g14: rows registry.json itself left out at its cap (gate.truncated) are said, and the file is not said to
    /// have them all then
    #[test]
    fn conflicts_say_the_rows_the_file_left_out() {
        let mut d = doc();
        d["gate"]["truncated"] = json!({"removals": 7, "raw": 2});
        let l = conflicts_lines(&d, Sections { removals: true, raw: true, ..Default::default() }).unwrap().join("\n");
        assert!(l.contains("7 more removals left out of kiln/state/registry.json itself"), "{l}");
        assert!(l.contains("2 more raw entries left out of kiln/state/registry.json itself"), "{l}");
        assert!(!l.contains("has them all"), "{l}");
        let all = conflicts_lines(&doc(), Sections { removals: true, ..Default::default() }).unwrap().join("\n");
        assert!(!all.contains("left out"), "nothing left out, nothing said: {all}");
    }

    /// review-gate-g14: without the running server (stopped, or it did not answer) `gate show` of one key says that its
    /// journal needs the server and that these are the last report's rows, also when that report has no row of the registry
    #[test]
    fn show_without_the_server_says_one_keys_journal_needs_it() {
        let p = show_offline_lines(&doc(), "petState[p:4.1].loyalty").unwrap().join("\n");
        assert!(p.contains("no row in kiln/state/registry.json"), "{p}");
        assert!(p.contains("with the server running") && p.contains("not read"), "a key's journal: the server, not this file: {p}");
        let d = show_offline_lines(&doc(), "items.maxStack").unwrap().join("\n");
        assert!(!d.contains("with the server running"), "no key, no journal to point at: {d}");
    }

    #[test]
    fn removed_instance_writers_are_shown_in_plain_words_and_left_out_of_active_holds() {
        let mut d = doc();
        d["instance"][0]["writers"].as_array_mut().unwrap().push(json!({
            "who": "oldpin", "kind": "hold:pin", "generation": 1, "keys": 1, "removal": "revert", "cadence": "step", "removed": true
        }));
        let c = conflicts_lines(&d, Sections { instance: true, ..Default::default() }).unwrap().join("\n");
        assert!(c.contains("oldpin hold:pin (new SDK, step, 1 key(s), revert on removal, mod removed, no longer in effect)"), "{c}");
        assert!(!c.contains("staminapin hold:min (new SDK, step, 2 key(s), keep on removal, mod removed"), "{c}");
        let h = holds_lines(&d, None).unwrap().join("\n");
        assert!(h.contains("staminapin") && !h.contains("oldpin"), "removed mod holds nothing: {h}");
        let sh = show_offline_lines(&d, "creatureState.attributes.stamina").unwrap().join("\n");
        assert!(sh.contains("oldpin (new SDK, 1 key(s), on removal: revert, mod removed, no longer in effect)"), "{sh}");
    }
}
