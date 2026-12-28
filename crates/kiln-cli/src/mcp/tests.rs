// SPDX-License-Identifier: MIT
//! The knowledge tools on the small fixture bundle (crates/kiln-cli/tests/mcp-fixture), the tool lists of both
//! transports, and the read-only rule of the HTTP handler.

use super::bundle::Bundle;
use super::handler::{Data, KilnMcp, knowledge_call};
use super::{knowledge, tools};
use serde_json::{Value, json};
use std::path::PathBuf;
use std::sync::OnceLock;

fn fixture_path() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("tests/mcp-fixture")
}

fn fixture() -> &'static Bundle {
    static B: OnceLock<Bundle> = OnceLock::new();
    B.get_or_init(|| Bundle::load(&fixture_path()).expect("the fixture bundle loads"))
}

fn ok(tool: &str, args: Value) -> String {
    match knowledge_call(fixture(), tool, &args) {
        Ok(t) => t,
        Err(e) => panic!("{tool} {args}: {e}"),
    }
}

fn err(tool: &str, args: Value) -> String {
    match knowledge_call(fixture(), tool, &args) {
        Ok(t) => panic!("{tool} {args} should refuse: {t}"),
        Err(e) => e,
    }
}

#[test]
fn the_fixture_parses() {
    let b = fixture();
    assert_eq!(b.meta.kiln, "0.2.0-dev.31.30");
    assert_eq!(b.meta.mod_api, "0.2.28");
    assert_eq!(b.assemblies.len(), 2);
    assert!(b.types.iter().any(|t| t.name == "ActionSpeed" && t.members.len() == 5));
    assert!(b.caps.iter().any(|r| r.name == "combat.heal" && r.server.as_deref() == Some("unavailable")));
    assert_eq!(b.reasons.len(), 8);  // through `reserved` (code 13, 0.2.0-dev.33.22)
    assert_eq!(b.released.len(), 3);
    assert!(b.notes.contains_key("0.2.0-dev.31.30"));
    assert!(b.schemas.contains_key("kiln.mod.schema.json") && b.schemas.contains_key("registry/loot.json"));
    assert!(b.examples.iter().any(|e| e.sample) && b.examples.iter().any(|e| !e.sample));
    assert!(b.skill_md.contains("kiln-modding"));
}

#[test]
fn a_bundle_of_another_format_is_refused() {
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    files.insert("bundle.json".into(), br#"{"format": 2, "kiln": "9.9.9"}"#.to_vec());
    let e = Bundle::from_files(&files).err().unwrap().to_string();
    assert!(e.contains("format 2"), "{e}");
}

#[test]
fn two_types_of_one_name_keep_their_own_data() {
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    files.insert("api-index/Ui.md".into(), b"# Ui (Kiln.Ui)\n\n## MarkerShape `0.2.1` \xe2\x80\x94 Shapes drawn on the screen.\nenum: Diamond, Cross\n".to_vec());
    files.insert("api-index/Markers.md".into(), b"# Markers (Kiln.Markers)\n\n## MarkerShape `0.2.47` \xe2\x80\x94 The world-label glyph.\nenum: Diamond, Flag\n".to_vec());
    let mut history = String::from_utf8(files["api-history.tsv"].clone()).unwrap();
    history.push_str("managed\tKiln.Markers\tKiln.MarkerShape\t0.2.0-dev.32.23\t0.2.47\nmanaged\tKiln.Ui\tKiln.MarkerShape\t0.2.0-dev.26\t0.2.1\n");
    files.insert("api-history.tsv".into(), history.into_bytes());
    let b = Bundle::from_files(&files).expect("the bundle loads");
    for (tool, args) in [("kiln_api", json!({"name": "MarkerShape"})), ("kiln_api_list", json!({"of": "MarkerShape"}))] {
        let t = knowledge_call(&b, tool, &args).unwrap();
        assert!(t.contains("Diamond, Cross") && t.contains("Diamond, Flag"), "{tool}: {t}");
    }
    let t = knowledge_call(&b, "kiln_api", &json!({"name": "MarkerShape"})).unwrap();
    assert!(t.contains("(Kiln 0.2.0-dev.26)") && t.contains("(Kiln 0.2.0-dev.32.23)"), "{t}");
}

#[test]
fn search_ranks_and_links() {
    let t = ok("kiln_search", json!({"query": "hot reload a mod"}));
    let first = t.lines().find(|l| l.starts_with("1. ")).unwrap();
    assert!(first.contains("Hot reload") && first.contains("https://frostdev.io/kiln/wiki/hot-reload"), "{t}");
    assert!(t.contains("(Kiln 0.2.0-dev.31.30 data, mod API 0.2.28)"));
    let t = ok("kiln_search", json!({"query": "hot reload", "source": "skill"}));
    assert!(t.contains("https://frostdev.io/kiln/agents/kiln-modding/references/testing.md") && !t.contains("/kiln/wiki/"), "{t}");
    assert!(ok("kiln_search", json!({"query": "zzzqqq"})).contains("Nothing"));
    assert!(err("kiln_search", json!({"query": "x".repeat(301)})).contains("300"));
    assert!(err("kiln_search", json!({})).contains("required"));
}

#[test]
fn api_member_with_since_and_capability() {
    let t = ok("kiln_api", json!({"name": "ActionSpeed.SetDefault"}));
    assert!(t.contains("`static SetDefault(ActionKind kind, double multiplier) -> void`"), "{t}");
    assert!(t.contains("Mod API: 0.2.28 (Kiln 0.2.0-dev.31.30)"), "{t}");
    assert!(t.contains("Experimental: no"), "{t}");
    assert!(t.contains("combat.action_speed") && t.contains("kiln.combat (the service)"), "{t}");
    assert!(t.contains("https://frostdev.io/kiln/api/api/services/Kiln.Combat.html"), "{t}");
    // with the namespace, and a member alone
    assert!(ok("kiln_api", json!({"name": "Kiln.ActionSpeed.SetDefault"})).contains("SetDefault"));
    assert!(ok("kiln_api", json!({"name": "Give"})).contains("## Items.Give"));
    // a member's own mod API mark wins over its type's; a [RequiresCapability] row
    let t = ok("kiln_api", json!({"name": "Health.Heal"}));
    assert!(t.contains("Mod API: 0.2.2 (Kiln 0.2.0-dev.27)") && t.contains("combat.heal"), "{t}");
}

#[test]
fn api_type_enum_and_misses() {
    let t = ok("kiln_api", json!({"name": "ActionSpeed"}));
    assert!(t.contains("KilnServices: Combat") && t.contains("5 member(s)"), "{t}");
    assert!(t.contains("wiki \"Player rules\" https://frostdev.io/kiln/wiki/player-rules"), "{t}");
    assert!(ok("kiln_api", json!({"name": "ActionKind"})).contains("Values: Melee, Bow, Tool"));
    // in the API record, not in the index: experimental
    let e = err("kiln_api", json!({"name": "ActionSpeed.LabProbe"}));
    assert!(e.contains("experimental") && e.contains("KILNX031"), "{e}");
    let e = err("kiln_api", json!({"name": "ActionSped"}));
    assert!(e.contains("kiln_request_api") && e.contains("workaround") && e.contains("https://frostdev.io/kiln/discord"), "{e}");
}

#[test]
fn api_list_of_a_service_and_a_type() {
    let t = ok("kiln_api_list", json!({"of": "Combat"}));
    assert!(t.contains("Kiln.Combat (KilnServices: Combat)") && t.contains("- ActionSpeed `0.2.28`") && t.contains("- Health"), "{t}");
    let t = ok("kiln_api_list", json!({"of": "ActionSpeed", "filter": "default"}));
    assert!(t.contains("SetDefault") && !t.contains("`const Max"), "{t}");
    let t = ok("kiln_api_list", json!({"of": "ActionSpeed", "limit": 2}));
    assert!(t.contains("3 more: offset 2"), "{t}");
    assert!(err("kiln_api_list", json!({"of": "Nope"})).contains("Combat"));
}

#[test]
fn capabilities_rows_reasons_and_queries() {
    let t = ok("kiln_capabilities", json!({"name": "combat.heal"}));
    assert!(t.contains("## combat.heal") && t.contains("unavailable (kiln-combat.dll skipped)"), "{t}");
    assert!(t.contains("`[RequiresCapability]` on: Health.Heal"), "{t}");
    let t = ok("kiln_capabilities", json!({"reason": "service-missing"}));
    assert!(t.contains("the service is not here") && t.contains("Repair the runtime"), "{t}");
    let t = ok("kiln_capabilities", json!({"query": "combat."}));
    assert!(t.contains("2 row(s)") && t.contains("combat.action_speed"), "{t}");
    let t = ok("kiln_capabilities", json!({}));
    assert!(t.contains("`symbol-missing`") && t.contains("Capabilities.Is"), "{t}");
    assert!(err("kiln_capabilities", json!({"name": "combat.nope"})).contains("unknown"));
    let tool = tools::all().into_iter().find(|d| d.name == "kiln_capabilities").unwrap();
    assert!(tool.schema["properties"]["reason"]["enum"].as_array().unwrap().contains(&json!("conflict")));
    let t = ok("kiln_capabilities", json!({"reason": "conflict"}));
    assert!(t.contains("another module changed code") && t.contains("Conflicts page") && t.contains("Capabilities.Is"), "{t}");
    assert!(tool.schema["properties"]["reason"]["enum"].as_array().unwrap().contains(&json!("not-applicable")));
    let t = ok("kiln_capabilities", json!({"reason": "not-applicable"}));
    assert!(t.contains("unavailable") && t.contains("never reads") && t.contains("code 12"), "{t}");
    assert!(tool.schema["properties"]["reason"]["enum"].as_array().unwrap().contains(&json!("reserved")));
    let t = ok("kiln_capabilities", json!({"reason": "reserved"}));
    assert!(t.contains("unavailable") && t.contains("does not build") && t.contains("code 13") && t.contains("Not in this version"), "{t}");
    assert!(knowledge::reason_fix("reserved").contains("not a fault") && knowledge::reason_fix("reserved").contains("Capabilities.Is"));
    assert!(knowledge::reason_fix("other-13").contains("no name for"));
    assert!(knowledge::reason_fix("other-14").contains("no name for"));
    for (registry, reason) in [("items", "wrong-side"), ("perks", "service-older"), ("buffs", "service-older")] {
        let name = format!("registry.{registry}.game_texts");
        let t = ok("kiln_capabilities", json!({"name": name}));
        assert!(t.contains(&name) && t.contains(reason), "{t}");
    }
}

#[test]
fn schema_list_summary_part_and_registry() {
    let t = ok("kiln_schema", json!({}));
    assert!(t.contains("kiln.mod.schema.json") && t.contains("registry/<name>") && t.contains("loot"), "{t}");
    let t = ok("kiln_schema", json!({"name": "kiln.mod.json"}));
    assert!(t.contains("Required: id, version, apiVersion") && t.contains("`side`"), "{t}");
    let t = ok("kiln_schema", json!({"name": "manifest", "pointer": "/properties/side"}));
    assert!(t.contains("\"server\""), "{t}");
    let t = ok("kiln_schema", json!({"name": "registry/loot"}));
    assert!(t.contains("Registry `loot`") && t.contains("Fields"), "{t}");
    assert!(err("kiln_schema", json!({"name": "manifest", "pointer": "/nope"})).contains("nothing at"));
    assert!(err("kiln_schema", json!({"name": "zzz"})).contains("No schema"));
}

#[test]
fn validate_checks_refuses_and_caps() {
    let t = ok("kiln_validate", json!({"text": r#"{"id": "Bad Id", "version": "1.0.0", "apiVersion": "0.2", "side": "sever", "license": "MIT"}"#}));
    assert!(t.starts_with("kiln.mod.json: 2 error(s)"), "{t}");
    assert!(t.contains("KL106") && t.contains("did you mean \"server\""), "{t}");
    let t = ok("kiln_validate", json!({"text": r#"{"id": "good", "version": "1.0.0", "apiVersion": "0.2", "license": "MIT"}"#, "file_name": "kiln.mod.json"}));
    assert!(t.contains("0 error(s)") && t.contains("No problems"), "{t}");
    // a data pack by kind
    let t = ok("kiln_validate", json!({"text": "{ \"items\": [ }", "kind": "content"}));
    assert!(t.starts_with("content/pack.json:") && !t.contains(" 0 error(s)"), "{t}");
    // refusals: a path, an empty text, too big
    assert!(err("kiln_validate", json!({"text": "{}", "file_name": "../../etc/passwd"})).contains("never a path"));
    assert!(err("kiln_validate", json!({"text": "  "})).contains("empty"));
    let big = format!("{{\"id\": \"{}\"}}", "a".repeat(knowledge::MAX_VALIDATE));
    assert!(err("kiln_validate", json!({"text": big})).contains("at most 64 KiB"));
    assert!(err("kiln_validate", json!({})).contains("required"));
}

#[test]
fn validate_echoes_no_more_than_a_short_redacted_excerpt() {
    let home = r"C:\Users\Svetlana\Documents\mods";
    let t = ok("kiln_validate", json!({"text": format!(r#"{{"id": "{home}", "version": "1.0.0", "apiVersion": "0.2", "license": "MIT"}}"#)}));
    assert!(!t.contains("Svetlana"), "{t}");
    let long = "b".repeat(5000);
    let t = ok("kiln_validate", json!({"text": format!(r#"{{"id": "{long}", "version": "1.0.0", "apiVersion": "0.2"}}"#)}));
    assert!(!t.contains(&"b".repeat(400)), "a finding quotes a short excerpt only");
}

#[test]
fn versions_releases_ranges_and_one_release() {
    let t = ok("kiln_versions", json!({}));
    assert!(t.contains("0.2.0-dev.31.30 (2026-11-28) mod API 0.2.28") && t.contains("Coming:"), "{t}");
    assert!(t.contains("0.2.0-dev.31.29") && t.contains("mod API 0.2.26"), "{t}");
    let t = ok("kiln_versions", json!({"apiVersion": "0.2.26"}));
    assert!(t.contains("Accepted mod APIs: 0.2.26, 0.2.28") && t.contains("first release that loads it: Kiln 0.2.0-dev.31.29") && t.contains("loads it"), "{t}");
    // a bare 0.x apiVersion also says how far it carries onto Kiln 1.x (the loader's rule)
    assert!(t.contains("a stable Kiln 1.x also loads it, as it loads 0.x mods up to mod API"), "{t}");
    let t = ok("kiln_versions", json!({"apiVersion": "0.3"}));
    assert!(t.contains("none of the released ones") && t.contains("refuses it"), "{t}");
    let t = ok("kiln_versions", json!({"kiln": ">=0.2.0-dev.31.30"}));
    assert!(t.contains("1 of 3 releases") && t.contains("accepted"), "{t}");
    let t = ok("kiln_versions", json!({"kiln": ">=0.2.0"}));
    assert!(t.contains("3 of 3"), "a plain range counts dev builds as their release: {t}");
    let t = ok("kiln_versions", json!({"version": "31.30"}));
    assert!(t.contains("Kiln 0.2.0-dev.31.30: dev channel") && t.contains("Mod API 0.2.28; build mods with the MDK of dev.31.30"), "{t}");
    assert!(err("kiln_versions", json!({"version": "99.9"})).contains("No release"));
    assert!(err("kiln_versions", json!({"apiVersion": ">=>="})).contains("apiVersion"));
}

#[test]
fn versions_distinguishes_an_empty_range_from_no_range() {
    // Empty and "*" both mean any version in the manifest's range grammar.
    for empty in ["", " \t "] {
        let api = ok("kiln_versions", json!({"apiVersion": empty}));
        assert!(api.contains("Accepted mod APIs: 0.2.2, 0.2.26, 0.2.28") && api.contains("mod API 0.2.28): loads it"), "{api}");
        let core = ok("kiln_versions", json!({"kiln": empty}));
        assert!(core.contains("3 of 3 releases accept it"), "{core}");
    }
    assert!(ok("kiln_versions", json!({})).contains("Releases (newest first)"));
    assert!(ok("kiln_versions", json!({"apiVersion":"", "kiln":">=1"})).contains("0 of 3 releases accept it"));
    assert!(ok("kiln_versions", json!({"kiln":"", "version":"31.30"})).contains("MDK of dev.31.30"));
}

#[test]
fn versions_includes_released_apis_before_the_build_table() {
    // The table starts at dev.27. The API record and release list also cover dev.26.
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    files.insert("roadmap.json".into(), br#"{"released":[{"version":"0.2.0-dev.27"},{"version":"0.2.0-dev.26"}]}"#.to_vec());
    let b = Bundle::from_files(&files).unwrap();
    let answer = knowledge_call(&b, "kiln_versions", &json!({"apiVersion":"=0.2.1"})).unwrap();
    assert!(answer.contains("first release that loads it: Kiln 0.2.0-dev.26 (mod API 0.2.1)"), "{answer}");
    assert!(answer.contains("Accepted mod APIs: 0.2.1\n"), "{answer}");
}

#[test]
fn versions_matches_kiln_beta_build_ids_and_tags_separately_from_final_builds() {
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    files.insert("release-notes/1.0.1-beta.1.md".into(), b"Preview notes".to_vec());
    // As in the published table, dev.32's beta has an API row but no roadmap release.
    files.insert("roadmap.json".into(), br#"{"released":[{"version":"1.0.1"},{"version":"1.0.1+beta.1"},{"version":"0.2.0-dev.32"}]}"#.to_vec());
    files.get_mut("skill/references/versions.md").unwrap().extend_from_slice(b"\n\
| 1.0.0 to 1.0.1 | 1.0.0 | 1.0.0 | patch series |\n\
| 1.0.1-beta.1 | 1.0.1 | 1.0.1-beta.1 | preview |\n\
| dev.32 (beta 1) | 0.2.27 | dev.32 | first beta |\n\
| dev.32 | 0.2.33 | dev.32 | final |\n");
    let b = Bundle::from_files(&files).unwrap();
    for (version, api, mdk) in [
        ("1.0.1+beta.1", "1.0.1", "1.0.1-beta.1"), ("1.0.1-beta.1", "1.0.1", "1.0.1-beta.1"),
        ("1.0.1", "1.0.0", "1.0.0"), ("dev.32-beta.1", "0.2.27", "dev.32"),
        ("0.2.0-dev.32+beta.1", "0.2.27", "dev.32"), ("32", "0.2.33", "dev.32"),
    ] {
        let answer = knowledge_call(&b, "kiln_versions", &json!({"version":version})).unwrap();
        assert!(answer.contains(&format!("Mod API {api}; build mods with the MDK of {mdk}")), "{version}: {answer}");
    }
    let notes = knowledge_call(&b, "kiln_release_notes", &json!({"version":"1.0.1+beta.1"})).unwrap();
    assert!(notes.contains("Preview notes") && notes.contains("/tag/v1.0.1-beta.1"), "{notes}");
    assert!(knowledge_call(&b, "kiln_versions", &json!({"version":"0.3.0-dev.32-beta.1"})).is_err());
}

#[test]
fn versions_keeps_stable_api_history_and_explicit_exclusions() {
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    files.insert("bundle.json".into(), br#"{"format":1,"kiln":"1.1.0","modApi":"1.1.0"}"#.to_vec());
    files.insert("roadmap.json".into(), br#"{"released":[{"version":"1.1.0"},{"version":"1.0.1"},{"version":"1.0.0"},{"version":"0.2.0-dev.31.30"}]}"#.to_vec());
    files.get_mut("skill/references/versions.md").unwrap().extend_from_slice(b"\n\
| 1.0.0 to 1.0.1 | 1.0.0 | 1.0.0 | stable release |\n\
| 1.1.0 | 1.1.0 | 1.1.0 | next API |\n");
    let b = Bundle::from_files(&files).unwrap();
    let versions = |args| knowledge_call(&b, "kiln_versions", &args).unwrap();
    let bare = versions(json!({"apiVersion": "0.2.28"}));
    assert!(bare.contains("Accepted mod APIs: 0.2.28, 1.0.0, 1.1.0"), "{bare}");
    assert!(bare.contains("Kiln 1.1.0 (mod API 1.1.0): loads it"), "{bare}");
    assert!(bare.contains("manifest.md#versions-and-ranges"), "{bare}");
    let bounded = versions(json!({"apiVersion": ">=0.2 <1"}));
    assert!(bounded.contains("Kiln 1.1.0 (mod API 1.1.0): refuses it"), "{bounded}");
    let exact = versions(json!({"apiVersion": "=1.0.0"}));
    assert!(exact.contains("first release that loads it: Kiln 1.0.0 (mod API 1.0.0)"), "{exact}");
    let patch = versions(json!({"version": "1.0.1"}));
    assert!(patch.contains("Mod API 1.0.0; build mods with the MDK of 1.0.0"), "{patch}");
    assert!(!versions(json!({})).contains("none yet before 1.0"));
}

#[test]
fn versions_keeps_a_prereleases_own_api_inside_a_stable_patch_series() {
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    files.insert("bundle.json".into(), br#"{"format":1,"kiln":"1.0.1","modApi":"1.0.0"}"#.to_vec());
    files.insert("roadmap.json".into(), br#"{"released":[{"version":"1.0.1"},{"version":"1.0.1-beta.1"},{"version":"1.0.0"},{"version":"1.0.0-dev.31.30"}]}"#.to_vec());
    files.get_mut("skill/references/versions.md").unwrap().extend_from_slice(b"\n\
| 1.0.0 to 1.0.1 | 1.0.0 | 1.0.0 | patch series |\n\
| 1.0.1-beta.1 | 1.0.1-beta.1 | 1.0.1-beta.1 | preview |\n\
| 1.0.0-dev.31.30 | 1.0.0-dev.1 | 1.0.0-dev.31.30 | development |\n");
    let b = Bundle::from_files(&files).unwrap();
    let versions = |args| knowledge_call(&b, "kiln_versions", &args).unwrap();
    let beta = versions(json!({"version": "1.0.1-beta.1"}));
    assert!(beta.contains("Mod API 1.0.1-beta.1; build mods with the MDK of 1.0.1-beta.1"), "{beta}");
    let exact = versions(json!({"apiVersion": "=1.0.1-beta.1"}));
    assert!(exact.contains("first release that loads it: Kiln 1.0.1-beta.1"), "{exact}");
    let dev = versions(json!({"version": "1.0.0-dev.31.30"}));
    assert!(dev.contains("Mod API 1.0.0-dev.1; build mods with the MDK of 1.0.0-dev.31.30"), "{dev}");
}

#[test]
fn versions_uses_the_cutoff_of_the_bundle_being_queried() {
    use kiln_manage::semver;
    let local = semver::last_zero_api().unwrap();
    let next = format!("0.{}.{}", local.minor, local.patch + 1);
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    files.get_mut("skill/references/versions.md").unwrap().extend_from_slice(
        format!("\n| dev.33.99 | {next} | dev.33.99 | last 0.x release |\n| 1.0.0 | 1.0.0 | 1.0.0 | freeze |\n").as_bytes());
    files.insert("roadmap.json".into(), br#"{"released":[{"version":"1.0.0"},{"version":"0.2.0-dev.33.99"}]}"#.to_vec());
    let mut meta = json!({"format":1,"kiln":"1.0.0","modApi":"1.0.0"});
    files.insert("bundle.json".into(), meta.to_string().into_bytes());
    let data = Data::new(Bundle::from_files(&files).unwrap());
    let old = data.current();
    meta["finalZeroApi"] = json!(next);
    files.insert("bundle.json".into(), meta.to_string().into_bytes());
    data.replace(Bundle::from_files(&files).unwrap());
    let answer = |b: &Bundle| knowledge_call(b, "kiln_versions", &json!({"apiVersion": next})).unwrap();
    let latest = answer(&data.current());
    // Once frozen, a conflicting bundle cannot raise this executable's recorded cutoff.
    let stamp = semver::SemVersion::parse(kiln_manage::profile::KILN_API).unwrap();
    let expected = if stamp.major == 0 { "loads it" } else { "refuses it" };
    assert!(latest.contains(&format!("Kiln 1.0.0 (mod API 1.0.0): {expected}")), "{latest}");
    assert!(answer(&old).contains("Kiln 1.0.0 (mod API 1.0.0): refuses it"));
    assert_eq!(semver::last_zero_api(), Some(local));
}

#[test]
fn release_notes_and_known_issues() {
    let t = ok("kiln_release_notes", json!({"version": "dev.31.30"}));
    assert!(t.starts_with("# Kiln 0.2.0-dev.31.30") && t.contains("releases/tag/v0.2.0-dev.31.30"), "{t}");
    assert!(ok("kiln_release_notes", json!({})).contains("0.2.0-dev.31.30"));
    assert!(ok("kiln_release_notes", json!({"version": "latest", "max_chars": 500})).len() < 900);
    assert!(err("kiln_release_notes", json!({"version": "0.2.0-dev.27"})).contains("no notes"));
    let t = ok("kiln_known_issues", json!({}));
    assert!(t.contains("proton-override") && t.contains("limits.md"), "{t}");
    let t = ok("kiln_known_issues", json!({"os": "windows"}));
    assert!(!t.contains("(`proton-override`"), "{t}");
}

#[test]
fn examples_from_samples_and_guides() {
    let t = ok("kiln_examples", json!({"topic": "chat command hello"}));
    assert!(t.contains("Hello") && t.contains("builds with every release") && t.contains("```csharp"), "{t}");
    assert!(t.contains("https://github.com/Kiln-Team/kiln/blob/main/mods/samples/Hello/Hello.cs"), "{t}");
    let t = ok("kiln_examples", json!({"topic": "OnLoad log", "samples_only": false, "language": "csharp", "limit": 5}));
    assert!(t.contains("from the guide"), "{t}");
    assert!(err("kiln_examples", json!({"topic": "zzqqzz"})).contains("No example"));
}

#[test]
fn explain_log_findings_and_cap() {
    let log = "[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.31.29 starting (pid 9)\n\
               [I 10:00:00.100] [kiln] boot complete; handing control to the game\n\
               [E 10:00:01.100] [host] mod speedy not loaded: speedy needs a newer Kiln runtime (it uses Kiln.ActionSpeed.SetDefault, which runtime 0.2.0-dev.31.29 doesn't have): update Kiln on the launcher's Runtime page\n\
               [E 10:00:02.000] [mod:other] cannot open /home/olga/.local/share/x.json\n";
    let t = ok("kiln_explain_log", json!({"log": log}));
    assert!(t.contains("[problem] missing-member: mod speedy was not loaded") && t.contains("update Kiln"), "{t}");
    assert!(t.contains("mod-errors") && !t.contains("olga"), "{t}");
    let big = "x".repeat(super::explain::MAX_LOG + 1);
    assert!(err("kiln_explain_log", json!({"log": big})).contains("256 KiB"));
}

#[test]
fn request_api_drafts_and_never_posts() {
    let t = ok("kiln_request_api", json!({"goal": "Make tamed wolves follow the player", "looked_for": "Creatures, CreatureControl", "wanted_call": "Pets.Follow(wolf, player);", "mod_id": "wolf-pack", "side": "server"}));
    assert!(t.starts_with("Nothing was posted."), "{t}");
    assert!(t.contains("Title: API request: Make tamed wolves follow the player"), "{t}");
    assert!(t.contains("https://github.com/Kiln-Team/kiln/issues/new?title=API%20request%3A%20Make%20tamed"), "{t}");
    assert!(t.contains("```csharp\nPets.Follow(wolf, player);\n```") && t.contains("**Mod**: wolf-pack") && t.contains("0.2.0-dev.31.30 (mod API 0.2.28)"), "{t}");
    assert!(t.contains("#mod-dev") && t.contains("https://discord.gg/7pjr8SMTfU") && t.contains("https://frostdev.io/kiln/discord"), "{t}");
    assert!(t.contains("https://github.com/Kiln-Team/kiln/issues") && t.contains("workaround"), "{t}");
    // a long body still makes a URL a browser opens
    let long = "word ".repeat(700);
    let t = ok("kiln_request_api", json!({"goal": long.trim()}));
    let url = t.split_whitespace().find(|w| w.starts_with("https://github.com/Kiln-Team/kiln/issues/new?")).unwrap();
    assert!(url.len() <= 7600, "{}", url.len());
    // a home path in the goal does not reach the draft
    let t = ok("kiln_request_api", json!({"goal": r"My mod at C:\Users\Kasimir\mods needs X"}));
    assert!(!t.contains("Kasimir"), "{t}");
    assert!(err("kiln_request_api", json!({})).contains("goal"));
}

#[test]
fn tool_lists_of_both_transports() {
    let local: Vec<&str> = tools::listed(true).iter().map(|t| t.name).collect();
    let http: Vec<&str> = tools::listed(false).iter().map(|t| t.name).collect();
    assert_eq!(local.len(), 23);
    assert_eq!(http.len(), 12);
    for t in ["kiln_new", "kiln_build", "kiln_lint", "kiln_test", "kiln_deploy", "kiln_reload", "kiln_refresh_metadata", "kiln_logs", "kiln_blocks", "kiln_catalog_query", "kiln_status"] {
        assert!(local.contains(&t) && !http.contains(&t), "{t}");
    }
    for t in tools::all() {
        assert!(t.name.starts_with("kiln_"));
        assert_eq!(t.schema["type"], "object", "{}", t.name);
        assert_eq!(t.schema["additionalProperties"], false, "{}", t.name);
        if !t.local {
            assert!(t.read_only, "{} is read-only", t.name);
        }
    }
}

#[tokio::test]
async fn the_http_handler_runs_no_project_tool() {
    let b = Bundle::load(&fixture_path()).unwrap();
    let remote = KilnMcp { data: Data::new(b), local: false, stats: None };
    for t in ["kiln_build", "kiln_deploy", "kiln_status", "kiln_logs", "kiln_new", "kiln_refresh_metadata"] {
        assert!(remote.run_tool(t, json!({})).await.is_none(), "{t} must be unknown over HTTP");
    }
    let (text, is_err) = remote.run_tool("kiln_api", json!({"name": "ActionSpeed.SetDefault"})).await.unwrap();
    assert!(!is_err && text.contains("SetDefault"));
    let info = remote.info();
    assert!(info.server_info.title.as_deref().unwrap().contains("0.2.0-dev.31.30"));
    assert!(info.server_info.description.as_deref().unwrap().contains("mod API 0.2.28"));
    let ins = info.instructions.as_deref().unwrap();
    assert!(!ins.contains("kiln_build"));
    assert!(ins.contains("kiln_request_api") && ins.contains("https://frostdev.io/kiln/discord") && ins.contains("workaround"), "{ins}");
}

/// Each `data.zip` download shares the bundle's bytes: it copied the whole zip for every request, so downloads at once
/// (not limited by the busy permits, which guard the MCP endpoint) held a copy each.
#[tokio::test]
async fn a_data_zip_download_shares_the_bundle_bytes() {
    use http_body_util::BodyExt;
    let d = scratch("zip-share");
    let z = d.join("kiln-mcp-data.zip");
    std::fs::write(&z, fixture_zip("0.2.0-dev.31.30", &d)).unwrap();
    let b = Bundle::load(&z).unwrap();
    let r = super::http::data_zip(&b);
    assert_eq!(r.status(), 200);
    let body = r.into_body().collect().await.unwrap().to_bytes();
    let zip = b.zip.as_ref().unwrap();
    assert_eq!(&body[..], &zip[..]);
    assert_eq!(body.as_ptr(), zip.as_ptr(), "the bundle's zip was copied for one download");
    let _ = std::fs::remove_dir_all(&d);
}

#[test]
fn search_miss_and_request_tool_discourage_workarounds() {
    let miss = ok("kiln_search", json!({"query": "zzzqqq"}));
    assert!(miss.contains("kiln_request_api") && miss.contains("https://github.com/Kiln-Team/kiln/issues") && miss.contains("https://frostdev.io/kiln/discord"), "{miss}");
    let req_tool = tools::all().into_iter().find(|t| t.name == "kiln_request_api").unwrap();
    assert!(req_tool.description.contains("workaround") && req_tool.description.contains("https://frostdev.io/kiln/discord"), "{}", req_tool.description);
    let explained = ok("kiln_explain_log", json!({"log": "[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.32.30 starting (pid 1)\n[W 10:00:00.100] [kiln] native mod foo 1.0: init returned KILN_NATIVE_INIT_UNSUPPORTED (2) on client build abc\n[I 10:00:00.200] [kiln] boot complete\n"}));
    assert!(explained.contains("[info] native-unsupported") && explained.contains("foo"), "{explained}");
}

/// The bundle download of `kiln mcp` (the cache, first run) against a stand-in for frostdev.io that serves `zip`.
struct ServeZip(Vec<u8>);
impl kiln_manage::net::Transport for ServeZip {
    fn exchange(&self, _req: kiln_manage::net::WireRequest) -> kiln_manage::Result<kiln_manage::net::Response> {
        Ok(kiln_manage::net::Response { status: 404, headers: vec![], body: vec![] })
    }
    fn download(&self, _req: kiln_manage::net::WireRequest, sink: &mut dyn std::io::Write) -> kiln_manage::Result<kiln_manage::net::Response> {
        sink.write_all(&self.0).unwrap();
        Ok(kiln_manage::net::Response { status: 200, headers: vec![], body: vec![] })
    }
}

/// The fixture bundle as a zip, its bundle.json's "kiln" set to `kiln`.
fn fixture_zip(kiln: &str, at: &std::path::Path) -> Vec<u8> {
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    let mut meta: Value = serde_json::from_slice(&files["bundle.json"]).unwrap();
    meta["kiln"] = json!(kiln);
    files.insert("bundle.json".into(), serde_json::to_vec(&meta).unwrap());
    let z = at.join("fixture.zip");
    super::bundle::write_zip(&files, &z).unwrap();
    std::fs::read(&z).unwrap()
}

fn scratch(tag: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("kiln-cli-mcp-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&d);
    std::fs::create_dir_all(&d).unwrap();
    d
}

const DATA_ZIP: &str = "https://frostdev.io/kiln/mcp/data.zip";

/// Two `kiln mcp` started at once with no bundle yet (two MCP clients) download into one cache: neither truncates or takes
/// the other's partial file, which one fixed `.download.part` let them do.
#[test]
fn a_bundle_download_leaves_another_download_alone() {
    let d = scratch("download-part");
    let cache = d.join("cache");
    std::fs::create_dir_all(&cache).unwrap();
    std::fs::write(cache.join(".download.part"), b"the other download's first half").unwrap();
    let got = super::download_into(&cache, &ServeZip(fixture_zip("0.2.0-dev.31.30", &d)), &[DATA_ZIP.to_string()]).unwrap();
    assert_eq!(got, cache.join("kiln-mcp-data-0.2.0-dev.31.30.zip"));
    assert_eq!(Bundle::load(&got).unwrap().meta.kiln, "0.2.0-dev.31.30");
    assert_eq!(std::fs::read(cache.join(".download.part")).ok().as_deref(), Some(&b"the other download's first half"[..]));
    let _ = std::fs::remove_dir_all(&d);
}

/// The Kiln a downloaded bundle names becomes its file name in the cache: one that is no release name (a path) is refused
/// and nothing is written outside the cache.
#[test]
fn a_downloaded_bundle_whose_kiln_is_no_release_name_is_refused() {
    let d = scratch("download-name");
    let cache = d.join("cache");
    let e = super::download_into(&cache, &ServeZip(fixture_zip("x/../../escaped", &d)), &[DATA_ZIP.to_string()]).unwrap_err();
    assert!(e.to_string().contains("release name"), "{e:#}");
    let names = |p: &std::path::Path| std::fs::read_dir(p).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned()).collect::<Vec<_>>();
    assert!(names(&cache).is_empty(), "{:?}", names(&cache));
    assert!(!names(&d).iter().any(|n| n.contains("escaped")), "{:?}", names(&d));
    let _ = std::fs::remove_dir_all(&d);
}

#[test]
fn a_bundle_download_clears_only_abandoned_partial_files() {
    let d = scratch("stale-parts");
    let cache = d.join("cache");
    std::fs::create_dir(&cache).unwrap();
    for name in [".download.part", ".download-1234.part", ".download-mine.part", "other.part"] {
        std::fs::File::create(cache.join(name)).unwrap().set_modified(std::time::UNIX_EPOCH).unwrap();
    }
    let fresh = if std::process::id() == 5678 { ".download-5679.part" } else { ".download-5678.part" };
    std::fs::write(cache.join(fresh), "fresh").unwrap();
    super::download_into(&cache, &ServeZip(fixture_zip("0.2.0-dev.31.30", &d)), &[DATA_ZIP.to_string()]).unwrap();
    assert!(!cache.join(".download.part").exists());
    assert!(!cache.join(".download-1234.part").exists());
    for name in [fresh, ".download-mine.part", "other.part"] {
        assert!(cache.join(name).exists(), "{name}");
    }
    let _ = std::fs::remove_dir_all(&d);
}

/// The fixture with files added or replaced.
fn with_files(more: &[(&str, &str)]) -> Bundle {
    let mut files = super::bundle::read_files(&fixture_path()).unwrap();
    for (path, text) in more {
        files.insert((*path).to_string(), text.as_bytes().to_vec());
    }
    Bundle::from_files(&files).expect("the bundle loads")
}

fn asked(b: &Bundle, tool: &str, args: Value) -> Result<String, String> {
    knowledge_call(b, tool, &args)
}

const NOTES_31_30: &str = "# Kiln 0.2.0-dev.31.30\n\n## Mod authors\n\n- **A player can now have 128 effects at the same time** instead of 16,\n  as [the guide](https://example.org/g) says.\n- Nothing to see in this point.\n\nA paragraph about effects and players is no point.\n";

#[test]
fn search_adds_what_the_release_notes_say() {
    let b = with_files(&[("release-notes/0.2.0-dev.31.30.md", NOTES_31_30)]);
    let t = asked(&b, "kiln_search", json!({"query": "how many effects can a player have at once"})).unwrap();
    assert!(t.contains("From the release notes"), "{t}");
    assert!(t.contains("- 0.2.0-dev.31.30: A player can now have 128 effects at the same time instead of 16, as the guide says."), "{t}");
    assert!(!t.contains("Nothing to see") && !t.contains("is no point") && !t.contains("example.org"), "{t}");
    let t = asked(&b, "kiln_search", json!({"query": "128 effects", "source": "releases"})).unwrap();
    assert!(t.starts_with("Release notes about") && t.contains("128 effects at the same time"), "{t}");
    // what the API calls a buff, a note may call an effect
    let t = asked(&b, "kiln_search", json!({"query": "how many buffs can a player have at once"})).unwrap();
    assert!(t.contains("A player can now have 128 effects"), "{t}");
    // one ordinary word is not enough to quote a note beside the pages
    let t = asked(&b, "kiln_search", json!({"query": "effects"})).unwrap();
    assert!(!t.contains("From the release notes"), "{t}");
    let t = asked(&b, "kiln_search", json!({"query": "players effects", "source": "wiki"})).unwrap();
    assert!(!t.contains("release notes"), "a chosen source stays that source: {t}");
}

#[test]
fn known_issues_say_what_the_notes_say() {
    let b = with_files(&[("release-notes/0.2.0-dev.31.30.md", NOTES_31_30)]);
    let t = asked(&b, "kiln_known_issues", json!({"query": "a player gets 16 effects"})).unwrap();
    assert!(t.contains("No problem in the launcher's known-problems list") && t.contains("update first") && t.contains("0.2.0-dev.31.30: A player"), "{t}");
    // without a query: the list alone
    assert!(!asked(&b, "kiln_known_issues", json!({})).unwrap().contains("Release notes about it"));
}

#[test]
fn the_release_the_data_is_of_counts_as_released() {
    // its roadmap still says "next": the newest release is the data's own, with its notes
    let roadmap = r#"{"released": [{"version": "0.2.0-dev.31.29", "date": "2026-11-28", "title": "Windows fix", "summary": "s"}],
        "upcoming": [{"version": "0.2.0-dev.31.30", "status": "next", "title": "Action speed", "summary": "s"}]}"#;
    let b = with_files(&[("roadmap.json", roadmap)]);
    let t = asked(&b, "kiln_versions", json!({})).unwrap();
    assert!(t.contains("Kiln 0.2.0-dev.31.30 is the newest release") && !t.contains("Coming:") && t.contains("- 0.2.0-dev.31.30 mod API"), "{t}");
    assert!(asked(&b, "kiln_release_notes", json!({})).unwrap().starts_with("# Kiln 0.2.0-dev.31.30"));
    let t = asked(&b, "kiln_versions", json!({"version": "latest"})).unwrap();
    assert!(t.starts_with("Kiln 0.2.0-dev.31.30: dev channel") && !t.contains(", released"), "{t}");
}

#[test]
fn api_finds_a_member_through_the_member_that_holds_it() {
    let content = "# Content (Kiln.Content)\n\n## Content `0.2.1` — Registries.\n- `static Buffs { get; } -> GameDataRegistry` — Buff types.\n\n## GameDataRegistry `0.2.1` — One registry.\n- `GetSlotBudget(EntityId target) -> BuffSlotBudgetResult` `0.2.28` — A player's effect slots.\n";
    let b = with_files(&[("api-index/Content.md", content)]);
    for name in ["Content.Buffs.GetSlotBudget", "Buffs.GetSlotBudget"] {
        let t = asked(&b, "kiln_api", json!({"name": name})).unwrap();
        assert!(t.contains("`Content.Buffs` is a `GameDataRegistry`") && t.contains("GetSlotBudget(EntityId target) -> BuffSlotBudgetResult"), "{name}: {t}");
    }
}

#[test]
fn capability_rows_written_short_and_misses() {
    let caps = "# caps\n\n## Rows\n\n| Row | Kind | Reported by | Unconfirmed | What it says |\n|---|---|---|---|---|\n| `blocks.apply.item`, `.weapon` | managed | Kiln.Blocks | | a built-in block is applied |\n| `players.input`, `.jump` | service rows | kiln.playerstate | | the typed input reader |\n| `players.action_hold_input`, `.action_hold_dodge` | sigdb features | core | | holding an action |\n| `ride.seat` | managed | Kiln.Creatures | | a player is carried |\n| `other.row` | managed | x | | a player |\n";
    let guide = "# Buffs\n\n## Room\n\nAsk `gamedata.expanded_buff_slots` first.\n";
    let b = with_files(&[("docs/services/caps.md", caps), ("docs/services/room.md", guide)]);
    for name in ["blocks.apply.weapon", "players.input.jump", "players.action_hold_dodge"] {
        assert!(asked(&b, "kiln_capabilities", json!({"name": name})).unwrap().contains(&format!("## {name}")), "{name}");
    }
    // the row named by the query first, and a row that only shares a common word left out
    let t = asked(&b, "kiln_capabilities", json!({"query": "ride seat player"})).unwrap();
    assert!(t.lines().find(|l| l.starts_with("- ")).unwrap().contains("`ride.seat`") && !t.contains("other.row"), "{t}");
    let e = asked(&b, "kiln_capabilities", json!({"name": "gamedata.expanded_buff_slots"})).unwrap_err();
    assert!(e.contains("is listed in docs/services/caps.md") && e.contains("The docs name it:") && e.contains("docs/kiln/services/room.md#room"), "{e}");
}

#[test]
fn a_missed_schema_pointer_names_what_is_there() {
    let e = err("kiln_schema", json!({"name": "manifest", "pointer": "/$defs/dllname"}));
    assert!(e.contains("nothing at") && e.contains("Like it there: dll.") && e.contains("At /$defs: ") && e.contains("range"), "{e}");
}

#[test]
fn explain_log_knows_the_lines_of_0_2_0_dev_33() {
    let log = "\
[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.33.40 starting (pid 1)
[I 10:00:00.100] [kiln] boot complete; handing control to the game
[W 10:00:01.000] [service:kiln-abilities.dll] kiln.abilities: the game's list of effect programs is full: 2047 of 2047 places used, 9 program(s) of mods left out. Spells, buffs and other effects that need them do nothing in this world.
[W 10:00:02.000] [mod:kiln.content] buff slots full 128/128, player Bartholomew (entity 77), requested Frost; holders: [0] x
[W 10:00:02.500] [kiln] hooks: Bartholomew
[W 10:00:03.000] [service:kiln-saves.dll] saves: this world does not fit the 64 MiB the game has for a save, so the save failed
[I 10:00:03.500] [service:kiln-saves.dll] saves: this world save takes 45.0 of the 64 MiB the game has for a save (70 %)
[W 10:00:04.000] [mod:kiln.content] missing gamedata: world 1 was saved with things from mods that this start does not have. Items.
[W 10:00:04.100] [mod:kiln.content] missing gamedata: the copy of world 1 from before that is kiln/backups/new-build/a (12 ms). To have the things back: ...
[E 10:00:05.000] [mod:kiln.blocks] blocks: my-mod: spell \"x\": no such effect (this block is left out, the mod goes on)
[W 10:00:06.000] [kiln] tick: no server step for 12 s (the last one is step 4) while a mod's task runs: my-mod/count. If the game stands still too, it may be waiting for that task; said once, nothing is stopped
[W 10:00:07.000] [service:kiln-ui.dll] ui: chat colours off for this start: the game ended while they were being drawn
[W 10:00:08.000] [host] prediction: the local player seems to be out of the game's prediction since 10:00:00 (3.0 rollbacks/s, 0.1 before; 2.00 ms a step, 1.00 before).
[I 10:00:09.000] [host] prediction: 2 corrections over 0.25 m in 60 s (largest 1.00 m; no server step ended in the 0.5 s before)
[W 10:00:10.000] [service:kiln-items.dll] player-storage: slot 1 is in game and its storage is not ready: no character
[W 10:00:10.500] [kiln] clr: Wine: this Wine is too old to interrupt a computing thread for .NET; a mod's long loop without system calls stops the game at the next garbage collection (GE-Proton 11 can)
[I 10:00:11.000] [kiln] late: loading C:\\game\\mods\\bad.dll (if the log ends here, the game ended while this DLL started)
";
    let e = super::explain::explain(log);
    let ids: Vec<&str> = e.findings.iter().map(|f| f.id).collect();
    for want in ["effect-programs-full", "buff-slots-full", "save-too-big", "save-size", "mods-missing-world", "world-copy", "block-left-out", "server-stalled", "feature-off", "prediction-lost", "prediction-corrections", "storage-not-ready", "wine-long-loop", "late-dll-ended-game"] {
        assert!(ids.contains(&want), "{want} in {ids:?}");
    }
    assert_eq!(ids.iter().filter(|&&i| i == "feature-off").count(), 1, "the late line is no feature switched off: {ids:?}");
    assert!(e.findings.iter().all(|f| !f.text.contains("Bartholomew")), "{:?}", e.findings);
    assert!(e.findings.iter().filter(|f| !matches!(f.id, "boot" | "mods-loaded")).all(|f| f.fix.is_some() && f.text.chars().count() <= 400), "{:?}", e.findings);
    // a late DLL after which the log goes on did not end the game
    let e = super::explain::explain(&format!("{log}[I 10:00:12.000] [kiln] late: 1 DLL(s) loaded\n"));
    assert!(!e.findings.iter().any(|f| f.id == "late-dll-ended-game"), "{:?}", e.findings);

    let e = super::explain::explain("[I 10:00:00.000] [kiln] Kiln 0.2.0-dev.33.40 starting (pid 1)\n[E 10:00:00.200] [kiln] clr: loading Kiln.Host.Entry.Init failed (0x8007013d)\n[E 10:00:00.201] [kiln] clr: .NET did not start (0x8007013d). Wine or Proton loaded dbghelp.dll (x) from the game folder. It may lack a function .NET needs.\n");
    assert!(e.findings.iter().any(|f| f.id == "foreign-dbghelp" && f.level == "problem"), "{:?}", e.findings);
    assert!(e.findings.iter().any(|f| f.id == "clr-failed"), "{:?}", e.findings);
}

/// A reader leaves a file over its limit out without a word, so the bundle is not built with one.
#[test]
fn a_bundle_is_not_built_with_a_file_a_reader_would_leave_out() {
    let d = scratch("too-big");
    for p in ["agent/skills/kiln-modding/references", "managed", "docs/kiln", "schema"] {
        std::fs::create_dir_all(d.join(p)).unwrap();
    }
    std::fs::write(d.join("agent/skills/kiln-modding/SKILL.md"), "x").unwrap();
    std::fs::File::create(d.join("managed/api-history.tsv")).unwrap().set_len((32 << 20) + 1).unwrap();
    let e = super::bundle::collect(&super::bundle::BuildInput { repo: &d, site: None, version: "0.2.0" }).unwrap_err();
    assert!(e.to_string().contains("api-history.tsv"), "{e:#}");
    let _ = std::fs::remove_dir_all(&d);
}
