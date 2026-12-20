// SPDX-License-Identifier: MIT
//! Static registry carry, since 0.2.0-dev.32.15. Layouts prove reads, never a new build's layout-dependent writes.
//! The wire states stay ok/unproven: Carried is a proof status, not a new state older runtimes might misread.
use super::{Inputs, Proof, RowVerdict, refl, regmap};
use serde_json::Value;
use std::collections::BTreeMap;

pub const PROVEN_BY: &str = "carry";
pub const LAB_REQUIRED: &str = "layout-dependent writes need a lab proof on this build; static layout carry proves no writes";
pub const LAYOUT_DIFFERS: &str = "root or member path layouts differ or are incomplete; a new proof is needed on this build";

/// The source must be a proven record of the same mapping and side, tied to the actual old reflection, not a
/// regmap_check reflection-only candidate. This check also guards carry evidence attached to ordinary lab proofs.
pub fn source_problems(inp: &Inputs) -> Vec<String> {
    let mut errors = Vec::new();
    let empty = Value::Null;
    let source = inp.previous.as_ref().unwrap_or(&empty);
    if source.get("verified").and_then(Value::as_bool) != Some(true)
        || !matches!(source.get("provenBy").and_then(Value::as_str), Some("lab" | "mirror" | "carry")) {
        errors.push("the carry source is not a verified lab, mirror or carry record".into());
    }
    for (key, want) in [("side", inp.side.as_str()), ("regmapDigest", inp.regmap_digest.as_str())] {
        if want.is_empty() || source.get(key).and_then(Value::as_str) != Some(want) {
            errors.push(format!("the carry source has another or missing {key}"));
        }
    }
    match (&inp.old_exe_sha, &inp.old_refl, &inp.new_refl) {
        (Some(old), Some(a), Some(b)) if old.len() == 64 && inp.new_exe_sha.len() == 64
            && old.bytes().chain(inp.new_exe_sha.bytes()).all(|c| c.is_ascii_hexdigit())
            && old != &inp.new_exe_sha && a.exe_sha256 == *old && b.exe_sha256 == inp.new_exe_sha
            && source.get("exeSha256").and_then(Value::as_str) == Some(old.as_str()) => {}
        _ => errors.push("carry needs distinct old/new exe identities and reflection dumps tied to them and the source record".into()),
    }
    errors
}

/// Evidence of each row whose exact layout carries from a previously proven row. A source hold never becomes a proof.
pub fn evidence(inp: &Inputs) -> BTreeMap<String, BTreeMap<String, String>> {
    let mut out = BTreeMap::new();
    if !source_problems(inp).is_empty() { return out; }
    let (Some(old), Some(new), Some(source)) = (&inp.old_refl, &inp.new_refl, &inp.previous) else { return out; };
    for (q, f, field, row) in regmap::qualified(&regmap::on_side(&inp.map, &inp.side)) {
        if !row.has_mapping() || row.state.as_deref() == Some("unproven") || source["rows"][&q] != "ok" { continue; }
        let mut hashes = BTreeMap::new();
        let parts = f.per_source();
        let ok = !parts.is_empty() && parts.iter().all(|part| {
            let root = &part.entries.resource_type;
            // The source record's root pin must describe the old dump, not a different capture with the same exe label.
            let pinned = source["layouts"][root].as_str().and_then(|s| u64::from_str_radix(s.trim_start_matches("0x"), 16).ok());
            if pinned.is_none() || pinned != old.get(root).and_then(|t| t.layout) { return false; }
            match refl::layout_evidence(part, field, row, old, new) {
                Ok(e) => { hashes.extend(e); true }
                Err(_) => false,
            }
        });
        if ok { out.insert(q, hashes); }
    }
    out
}

/// Attach audit evidence without relaxing any lab requirement or overriding a disproof. The ordinary proof still
/// needs fresh round-trip evidence for writes, including the knowledgeRewards virtual rows.
pub fn annotate(p: &mut Proof, inp: &Inputs) {
    let carried = evidence(inp);
    if let Some(d) = &mut p.refl {
        for (q, hashes) in carried {
            if let Some(row) = d.rows.get_mut(&q).filter(|r| r.status == refl::Status::Same) {
                row.status = refl::Status::Carried;
                p.carried.insert(q, hashes);
            }
        }
    }
    if !p.carried.is_empty() {
        let source = inp.previous.as_ref().unwrap();
        p.notes.push(format!("layout carry source regmap/{}/{}.json (canonical-json sha256 {}, mapping {})", inp.side,
            inp.old_exe_sha.as_deref().unwrap_or_default(), kiln_manage::hash::sha256_hex(source.to_string().as_bytes()), inp.regmap_digest));
    }
}

/// An offline record: only exact-layout read-only rows carry; every write waits for the lab. This path does not run
/// a game, harvest data, mark an instance, keep exports or claim a lab proof.
pub fn prove(inp: &Inputs, when: &str) -> Proof {
    let mut p = Proof { when: when.into(), side: inp.side.clone(), exe_sha256: inp.new_exe_sha.clone(),
        old_exe_sha256: inp.old_exe_sha.clone(), regmap_digest: inp.regmap_digest.clone(), carry_only: true, ..Default::default() };
    p.blockers.extend(inp.problems.clone());
    p.blockers.extend(source_problems(inp));
    let empty = Value::Null;
    let candidate = inp.candidate.as_ref().unwrap_or(&empty);
    if candidate["exeSha256"].as_str() != Some(inp.new_exe_sha.as_str()) || candidate["side"].as_str() != Some(inp.side.as_str())
        || candidate["verified"] != true {
        p.blockers.push("no reflection-checked candidate of the new exe and side".into());
    }
    if let Some(source) = &inp.previous {
        for kind in ["renames", "removals", "suffixes"] {
            if let Some(history) = source["aliases"][kind].as_array() {
                for pin in history {
                    if !candidate["aliases"][kind].as_array().is_some_and(|a| a.contains(pin)) {
                        p.blockers.push(format!("the candidate dropped a source alias {kind} entry; static carry cannot rewrite id history"));
                    }
                }
            }
        }
    }
    if let (Some(old), Some(new)) = (&inp.old_refl, &inp.new_refl) {
        p.refl = Some(refl::diff(&regmap::on_side(&inp.map, &inp.side), old, new));
    }
    annotate(&mut p, inp);
    let source = inp.previous.as_ref().unwrap_or(&empty);
    for (q, _, _, row) in regmap::qualified(&regmap::on_side(&inp.map, &inp.side)) {
        let (state, reason) = if !row.has_mapping() { ("unmapped", None) }
            else if row.state.as_deref() == Some("unproven") { ("unproven", row.reason.clone().or_else(|| Some("when the game reads this field is not proven".into()))) }
            else if source["rows"][&q] != "ok" {
                ("unproven", Some(source["reasons"][&q].as_str().unwrap_or("this row is not proven in the source record").into()))
            } else if row.backend != "none" { ("unproven", Some(LAB_REQUIRED.into())) }
            else if candidate["rows"][&q] != "ok" || !p.carried.contains_key(&q) || !p.blockers.is_empty() {
                ("unproven", Some(LAYOUT_DIFFERS.into()))
            } else { ("ok", None) };
        let provenance = (state == "ok").then(|| source["provenance"][&q].as_str().map(str::to_string)).flatten();
        p.rows.insert(q, RowVerdict { state: state.into(), why: reason.iter().cloned().collect(), reason, provenance });
    }
    // A leaf is never enabled behind an unproven list (including writable lists).
    for (q, f, field, _) in regmap::qualified(&regmap::on_side(&inp.map, &inp.side)) {
        if let Some(list) = regmap::list_of(field) {
            let parent = format!("{}.{list}", f.registry);
            if p.rows.get(&parent).is_none_or(|r| r.state != "ok") {
                if let Some(r) = p.rows.get_mut(&q).filter(|r| r.state == "ok") {
                    r.state = "unproven".into();
                    r.reason = Some(format!("its list field {parent} is not proven on this build"));
                    r.provenance = None;
                }
            }
        }
    }
    super::keep_reasons(&mut p, &inp.map, inp.recorded.as_ref(), None);
    p.verified = p.blockers.is_empty();
    p
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::regproof::refl::tests::{db, old_types};
    use crate::regproof::regmap::tests::{DIGEST, sample};
    use serde_json::json;

    fn inputs() -> Inputs {
        let old = "a".repeat(64);
        let new = "b".repeat(64);
        let mut map = sample();
        map.get_mut("gadgets").unwrap().rows.get_mut("label").unwrap().backend = "none".into();
        Inputs { side: "server".into(), new_exe_sha: new.clone(), old_exe_sha: Some(old.clone()), regmap_digest: DIGEST.into(), map,
            old_refl: Some(db(old_types(), &old)), new_refl: Some(db(old_types(), &new)),
            previous: Some(json!({"verified": true, "provenBy": "lab", "side": "server", "exeSha256": old, "regmapDigest": DIGEST,
                "layouts": {"demo::Gadget": "0x00001111", "demo::PlanBook": "0x00004444"},
                "rows": {"gadgets.label": "ok", "gadgets.size": "ok"}})),
            candidate: Some(json!({"verified": true, "side": "server", "exeSha256": new, "rows": {"gadgets.label": "ok", "gadgets.size": "ok"}})),
            ..Default::default() }
    }

    #[test]
    fn carry_refuses_wrong_source_identity_mapping_or_proof() {
        for (key, value) in [("verified", json!(false)), ("provenBy", json!(null)), ("side", json!("client")),
            ("exeSha256", json!("c".repeat(64))), ("regmapDigest", json!("0".repeat(64)))] {
            let mut i = inputs();
            i.previous.as_mut().unwrap()[key] = value;
            let p = prove(&i, "test");
            assert!(!p.verified, "{key}");
            assert!(p.carried.is_empty(), "{key}");
            assert_ne!(p.rows["gadgets.label"].state, "ok", "{key}");
        }
    }

    #[test]
    fn carry_rejects_malformed_exe_identities_even_when_labels_agree() {
        let mut i = inputs();
        let bad = "z".repeat(64);
        i.old_exe_sha = Some(bad.clone());
        i.old_refl.as_mut().unwrap().exe_sha256 = bad.clone();
        i.previous.as_mut().unwrap()["exeSha256"] = json!(bad);
        assert!(!prove(&i, "test").verified);
    }

    #[test]
    fn carry_keeps_source_holds_common_holds_and_unknown_backends() {
        let mut i = inputs();
        i.previous.as_mut().unwrap()["rows"]["gadgets.label"] = json!("unproven");
        i.previous.as_mut().unwrap()["reasons"] = json!({"gadgets.label": "a missing sample"});
        let p = prove(&i, "test");
        assert_eq!(p.rows["gadgets.label"].reason.as_deref(), Some("a missing sample"));
        // a row the source build had no place for keeps its words too
        i.previous.as_mut().unwrap()["rows"]["gadgets.label"] = json!("unmapped");
        i.previous.as_mut().unwrap()["reasons"] = json!({"gadgets.label": "each player has their own"});
        assert_eq!(prove(&i, "test").rows["gadgets.label"].reason.as_deref(), Some("each player has their own"));
        let mut i = inputs();
        i.map.get_mut("gadgets").unwrap().rows.get_mut("label").unwrap().state = Some("unproven".into());
        assert_eq!(prove(&i, "test").rows["gadgets.label"].state, "unproven");
        i.recorded = Some(json!({"rows": {"gadgets.label": "unproven"}, "reasons": {"gadgets.label": "this build's own words"}}));
        assert_eq!(prove(&i, "test").rows["gadgets.label"].reason.as_deref(), Some("this build's own words"));
        let mut i = inputs();
        i.map.get_mut("gadgets").unwrap().rows.get_mut("label").unwrap().backend.clear();
        assert_eq!(prove(&i, "test").rows["gadgets.label"].reason.as_deref(), Some(LAB_REQUIRED));
    }

    #[test]
    fn carry_holds_differing_roots_and_missing_or_inconsistent_member_hashes() {
        for name in ["demo::Gadget", "demo::Hit", "demo::bool"] {
            let mut i = inputs();
            i.new_refl.as_mut().unwrap().types.get_mut(name).unwrap().layout = Some(0xbad);
            assert_eq!(prove(&i, "test").rows["gadgets.label"].reason.as_deref(), Some(LAYOUT_DIFFERS), "{name}");
        }
        let mut i = inputs();
        i.previous.as_mut().unwrap()["layouts"]["demo::Gadget"] = json!("0xdeadbeef");
        assert!(prove(&i, "test").carried.is_empty());
        let mut i = inputs();
        i.candidate.as_mut().unwrap()["rows"]["gadgets.label"] = json!("unmapped");
        assert_eq!(prove(&i, "test").rows["gadgets.label"].state, "unproven");
    }

    #[test]
    fn carry_preserves_retired_ids_and_alias_pins() {
        for kind in ["renames", "removals", "suffixes"] {
            let mut i = inputs();
            i.previous.as_mut().unwrap()["aliases"] = json!({kind: [{"registry": "gadgets", "id": "game:old"}]});
            let p = prove(&i, "test");
            assert!(!p.verified, "{kind}");
            assert_ne!(p.rows["gadgets.label"].state, "ok");
            i.candidate.as_mut().unwrap()["aliases"] = i.previous.as_ref().unwrap()["aliases"].clone();
            assert!(prove(&i, "test").verified, "{kind}");
        }
    }

    #[test]
    fn virtual_knowledge_roots_are_part_of_the_closure() {
        let mut map = sample();
        map.get_mut("gadgets").unwrap().rows.get_mut("label").unwrap().conv = "knowledgeKind".into();
        let roots = crate::regproof::roots(&map);
        assert!(roots.contains(&"keen::GameKnowledgeResource".into()));
        assert!(roots.contains(&"keen::GameKnowledgeQueryResourceDb".into()));
    }
}
