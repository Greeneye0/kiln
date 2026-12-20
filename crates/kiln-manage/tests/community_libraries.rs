// SPDX-License-Identifier: MIT
use kiln_manage::manifest::{RunSide, parse_kiln};
use kiln_manage::resolver::{Candidate, Environment, Resolution, resolve_with_target};
use kiln_manage::community_libraries::Target;
use serde_json::Value;

const MARKET: &str = include_str!("../../../schema/fixtures/libraries/market.json");
const SHOP: &str = include_str!("../../../schema/fixtures/libraries/shop.json");
const CASES: &str = include_str!("../../../schema/fixtures/libraries/contract-cases.json");

#[test]
fn catalog_contributions_select_only_a_copied_server_timestamp() {
    use kiln_manage::community_libraries::LOCAL_API;
    use kiln_manage::{library::TempDir, library_tools::inspect};
    use std::fs;
    let provider = include_str!("../../../mods/samples/Community/Local/Skytime/kiln.mod.json");
    let consumer = include_str!("../../../mods/samples/Community/Local/Weatherlog/kiln.mod.json");
    let catalog = include_str!("../../../mods/samples/Community/Local/Skytime/gameFunctions.json");
    let target = Target { api: LOCAL_API.into(), format: 1, binding: 1 };
    let mut env = environment();
    env.api = LOCAL_API.into();
    let candidates = [candidate(consumer), candidate(provider)];
    let server = resolve_with_target(&candidates, &env, Some(&target)).unwrap();
    assert_eq!(server.order, ["skytime", "weatherlog"]);
    env.side = RunSide::Client;
    env.hosting = true;
    assert!(resolve_with_target(&candidates, &env, Some(&target)).unwrap().order.is_empty());
    for (text, key) in [(provider, "provides"), (consumer, "uses")] {
        for (field, bad) in [("input", "u32"), ("units", "seconds"), ("stage", "call"), ("role", "client")] {
            let mut edited: Value = serde_json::from_str(text).unwrap();
            edited["libraries"][key][0][field] = Value::String(bad.into());
            assert!(parse_kiln(&edited.to_string()).is_err(), "{key}.{field}");
        }
    }
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-weather-contract").unwrap();
    let root = temp.path();
    fs::write(root.join("kiln.mod.json"), provider).unwrap();
    fs::write(root.join("Skytime.dll"), b"inventory only").unwrap();
    assert!(inspect(root).is_err());
    let mapping = root.join("gameFunctions.json");
    fs::write(&mapping, catalog).unwrap();
    let checked = inspect(root).unwrap();
    assert!(!checked.provides["skytime:api.sample"].canonical.contains("sampleClock"));
    for field in ["id", "mapping", "catalog", "capability", "argument", "mode", "address", "trusted"] {
        let mut edited: Value = serde_json::from_str(catalog).unwrap();
        edited["entries"][0][field] = Value::String("other".into());
        fs::write(&mapping, edited.to_string()).unwrap();
        assert!(inspect(root).is_err(), "{field}");
    }
    fs::write(mapping, catalog).unwrap();
    fs::create_dir(root.join("sigdb")).unwrap();
    fs::write(root.join("sigdb/server.json"), "{}").unwrap();
    assert!(inspect(root).is_err());
}

fn candidate(text: &str) -> Candidate {
    let m = parse_kiln(text).unwrap();
    Candidate { dir: m.id.clone(), manifest: Some(m), error: None }
}

fn environment() -> Environment {
    Environment {
        kiln: "0.2".into(), api: "0.2.63-libraries.1".into(), side: RunSide::Server,
        unavailable_features: vec![], loaded: vec![], hosting: false,
    }
}

fn resolve(candidates: &[Candidate], env: &Environment) -> kiln_manage::Result<Resolution> {
    resolve_with_target(candidates, env, Some(&Target::fixture()))
}

#[test]
fn local_binding_needs_exact_target_evidence_and_a_floor_old_readers_enforce() {
    use kiln_manage::community_libraries::LOCAL_API;
    let local = include_str!("../../../mods/samples/Community/Local/Market/kiln.mod.json");
    let graph = [candidate(include_str!("../../../mods/samples/Community/Local/Shop/kiln.mod.json")), candidate(local)];
    for api in ["0.2.62", "0.2", "0.2.63 || 0.2.62", "*", ">=0.2.62", "=0.2.63-libraries.2"] {
        assert!(parse_kiln(&local.replace(LOCAL_API, api)).is_err(), "{api}");
    }
    for api in ["0.2.62", "0.2.63-libraries.1", LOCAL_API, "0.2.64", "0.2.64-alpha", "1.0.0", "1.0.0-rc.1", "2.0.0"] {
        let env = Environment { api: api.into(), ..environment() };
        assert!(resolve_with_target(&graph, &env, None).unwrap().order.is_empty());
        let target = Target { api: api.into(), format: 1, binding: 1 };
        let resolved = resolve_with_target(&graph, &env, Some(&target)).unwrap();
        if api == LOCAL_API || api == "0.2.64" {
            assert_eq!(resolved.order, ["market", "shop"]);
            assert!(resolve_with_target(&[candidate(MARKET)], &env, Some(&target)).unwrap().order.is_empty());
        } else if api == "1.0.0" {
            // Binding 1 qualifies on 1.x with the same evidence. Whether a bare 0.x apiVersion loads on
            // 1.x at all is the general API rule, checked first; the binding is never the refusal.
            assert!(resolved.rejected.iter().all(|r| !r.reason.contains("library format 1 binding")), "{:?}", resolved.rejected);
            assert!(resolved.order.is_empty() || resolved.order == ["market", "shop"], "{:?}", resolved.order);
            assert!(resolve_with_target(&[candidate(MARKET)], &env, Some(&target)).unwrap().order.is_empty());
        } else {
            assert!(resolved.order.is_empty(), "{api}");
        }
    }
}

#[test]
fn exact_public_bytes_and_actual_target_are_both_required() {
    let market = candidate(MARKET);
    let shop = candidate(SHOP);
    let quote = &market.manifest.as_ref().unwrap().libraries.as_ref().unwrap().provides["market:api.quote"];
    let consumer = &shop.manifest.as_ref().unwrap().libraries.as_ref().unwrap().uses["market:api.quote"];
    let vectors: Value = serde_json::from_str(CASES).unwrap();
    assert_eq!(quote.canonical, vectors["canonicalQuote"]);
    assert_eq!(quote.canonical, consumer.canonical);
    assert_eq!(quote.fingerprint, consumer.fingerprint);
    for target in [None, Some(Target { api: "0.2.62".into(), ..Target::fixture() }), Some(Target { binding: 2, ..Target::fixture() })] {
        let result = resolve_with_target(std::slice::from_ref(&market), &environment(), target.as_ref()).unwrap();
        assert!(result.rejected[0].reason.contains("target runtime"));
    }
    let mut old = candidate(MARKET);
    old.dir = "old".into();
    old.manifest.as_mut().unwrap().api_version = "999".into();
    let result = resolve(&[old, market, shop], &environment()).unwrap();
    assert_eq!(result.selected_sources["market"], "market");
}

#[test]
fn shared_controls_reject_bad_declarations_and_incompatible_imports() {
    let vectors: Value = serde_json::from_str(CASES).unwrap();
    for row in vectors["cases"].as_array().unwrap() {
        let input = MARKET.replace(row["replace"].as_str().unwrap(), row["with"].as_str().unwrap());
        assert_ne!(input, MARKET);
        if row["accept"] == false {
            assert!(parse_kiln(&input).is_err(), "{row}");
        } else {
            let result = resolve(&[candidate(SHOP), candidate(&input)], &environment()).unwrap();
            assert_eq!(result.order.iter().any(|id| id == "shop"), row["bind"], "{row}");
            if row["bind"] == false {
                assert!(result.rejected[0].reason.contains("market:api.quote"), "{row}");
            }
        }
    }
}

#[test]
fn independent_packages_and_the_optional_integration_survive() {
    let loyalty = include_str!("../../../schema/fixtures/libraries/loyalty.json");
    let optional = SHOP.replace("\"shop\"", "\"ui\"").replace("\"^2.3\"", r#"{"version":"^2.3","optional":true}"#);
    let mut packages = [
        candidate(&MARKET.replace("api.quote", "api.other")), candidate(SHOP),
        candidate(loyalty), candidate(&optional),
        candidate(r#"{"id":"hud","version":"1","apiVersion":"0.2","dependencies":{"shop":"*"}}"#),
    ];
    for _ in 0..2 {
        let result = resolve(&packages, &environment()).unwrap();
        assert_eq!(result.order, ["market", "loyalty", "ui"]);
        assert_eq!(result.rejected.len(), 2);
        assert_eq!(result.optional_libraries.len(), 1);
        assert!(result.optional_libraries[0].contains("market:api.quote"));
        assert!(result.rejected.iter().all(|r| r.reason.contains("market:api.quote")));
        packages.reverse();
    }
    assert_eq!(resolve(&[candidate(&optional)], &environment()).unwrap().order, ["ui"]);
    assert!(parse_kiln(&SHOP.replace("\"market\":", "\"loyalty\":")).is_err());
    for fixture in [
        include_str!("../../../schema/fixtures/libraries/travel.json"),
        include_str!("../../../schema/fixtures/libraries/voyager.json"),
        include_str!("../../../schema/fixtures/libraries/legacy.json"),
    ] {
        assert!(parse_kiln(fixture).unwrap().warnings.is_empty());
    }
}

#[test]
fn diamond_keeps_each_quote_in_its_namespace_and_orders_the_shared_provider_once() {
    let base: Value = serde_json::from_str(MARKET).unwrap();
    let buyer: Value = serde_json::from_str(SHOP).unwrap();
    let region = |id: &str| {
        let mut region = buyer.clone();
        region["id"] = id.into();
        region["entryAssembly"] = format!("{id}.dll").into();
        region["libraries"]["provides"] = serde_json::json!([base["libraries"]["provides"][0]]);
        region
    };
    let east = region("east");
    let west = region("west");
    let mut checkout = buyer.clone();
    checkout["dependencies"] = serde_json::json!({"east":"^1", "west":"^1"});
    let quote = |id: &str| {
        let mut request = buyer["libraries"]["uses"][0].clone();
        request["id"] = format!("{id}:api.quote").into();
        request
    };
    checkout["libraries"]["uses"] = serde_json::json!([quote("east"), quote("west")]);
    let mut packages = [candidate(&checkout.to_string()), candidate(&west.to_string()),
        candidate(MARKET), candidate(&east.to_string())];
    for _ in 0..2 {
        let result = resolve(&packages, &environment()).unwrap();
        assert_eq!(result.order, ["market", "east", "west", "shop"]);
        assert!(result.rejected.is_empty());
        packages.reverse();
    }
    // Knowing the base member's name through both regions grants neither a dependency nor a key.
    checkout["libraries"]["uses"][0] = quote("market");
    assert!(parse_kiln(&checkout.to_string()).is_err());
    let mut broken = west;
    broken["libraries"]["provides"][0]["units"] = "silver".into();
    checkout["libraries"]["uses"][0] = quote("east");
    let result = resolve(&[candidate(&checkout.to_string()), candidate(&broken.to_string()),
        candidate(MARKET), candidate(&east.to_string())], &environment()).unwrap();
    assert_eq!(result.order, ["market", "east", "west"]);
    assert_eq!(result.rejected.len(), 1);
    assert!(result.rejected[0].reason.contains("west:api.quote"));
}

#[test]
fn ambiguous_transitive_exports_never_change_legacy_order() {
    let mut inputs = [
        candidate(r#"{"id":"left","version":"1","apiVersion":"0.2","exports":["Wallet.dll"]}"#),
        candidate(r#"{"id":"right","version":"1","apiVersion":"0.2","exports":["wallet.dll"]}"#),
        candidate(r#"{"id":"bridge","version":"1","apiVersion":"0.2","dependencies":{"left":"*","right":"*"}}"#),
        candidate(&SHOP.replace(r#""market":"^2.3""#, r#""market":"^2.3","bridge":"*""#)),
        candidate(MARKET),
    ];
    for _ in 0..2 {
        let result = resolve(&inputs, &environment()).unwrap();
        assert_eq!(result.rejected.len(), 1);
        let error = &result.rejected[0].reason;
        assert!(error.contains("AmbiguousExport") && error.contains("left 1") && error.contains("right 1"), "{error}");
        assert!(result.order.iter().any(|id| id == "bridge"));
        inputs.reverse();
    }
}

#[test]
fn shared_process_refuses_different_menu_and_world_sources() {
    let mut server = candidate(r#"{"id":"x","version":"1","apiVersion":"0.2","side":"server"}"#);
    server.dir = "a".into();
    let mut client = candidate(r#"{"id":"x","version":"2","apiVersion":"0.2","side":"client"}"#);
    client.dir = "b".into();
    let shop = candidate(r#"{"id":"shop","version":"1","apiVersion":"0.2","side":"both","dependencies":{"x":"*"}}"#);
    let safe = candidate(r#"{"id":"safe","version":"1","apiVersion":"0.2","side":"both"}"#);
    let mut inputs = [server, client, shop, safe];
    for hosting in [false, true] {
        let env = Environment { side: RunSide::Client, hosting, ..environment() };
        let result = kiln_manage::resolver::resolve_process(&inputs, &env, None, true).unwrap();
        assert_eq!(result.order, ["safe"]);
        assert!(result.rejected.iter().all(|r| r.reason.contains("different sources")));
    }
    let menu = Environment { side: RunSide::Client, ..environment() };
    let standalone = kiln_manage::resolver::resolve_process(&inputs, &menu, None, false).unwrap();
    assert!(standalone.order.iter().any(|id| id == "x"));
    inputs.swap(0, 1);
    let result = kiln_manage::resolver::resolve_process(&inputs, &menu, None, true).unwrap();
    assert_eq!(result.selected_sources["x"], "b");
    assert!(result.order.iter().any(|id| id == "shop"));
}

#[test]
fn offline_diff_and_reference_discovery_do_not_grant_an_implementation() {
    use kiln_manage::library_tools::{inspect, diff, preview};
    let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../..");
    let sample = root.join("schema/fixtures/libraries");
    let old = inspect(&sample.join("market.json")).unwrap();
    let shop = inspect(&sample.join("shop.json")).unwrap();
    let reference = inspect(&root.join("mods/samples/Community/contracts/market.contract.json")).unwrap();
    assert_eq!(reference.provides, old.provides);
    assert_eq!(reference.source, "reference");
    let fixtures = root.join("managed/tests/LibraryFixtures");
    let next = inspect(&fixtures.join("MarketNext/kiln.mod.json")).unwrap();
    let broken = inspect(&fixtures.join("ChangedQuote/kiln.mod.json")).unwrap();
    let added = diff(&old, &next).unwrap();
    assert_eq!(added.added, ["market:api.accepts"]);
    assert!(added.breaking.is_empty());
    let changed = diff(&old, &broken).unwrap();
    assert_eq!(changed.breaking, ["market:api.quote"]);
    assert!(diff(&old, &shop).is_err());
    let report = preview(&[old.clone(), shop.clone()], RunSide::Server, false).unwrap();
    assert_eq!(report.status, "Unknown");
    assert_eq!(report.order, ["market", "shop"]);
    assert!(report.rejected.is_empty());
    assert!(!report.can_switch);
    let missing = preview(&[reference.clone(), shop.clone()], RunSide::Server, false).unwrap();
    assert!(missing.order.is_empty());
    assert_eq!(missing.status, "Unknown");
    assert!(!missing.can_switch);
    let mixed = preview(&[reference, broken.clone(), shop.clone()], RunSide::Server, false).unwrap();
    assert_eq!(mixed.status, "Incompatible");
    let report = preview(&[broken, shop], RunSide::Server, false).unwrap();
    assert_eq!(report.status, "Incompatible");
    assert!(report.rejected.iter().any(|r| r.reason.contains("market:api.quote") && r.reason.contains("units")));
}

#[test]
fn an_operation_can_depend_only_on_an_imported_observation() {
    let watcher = include_str!("../../../schema/fixtures/libraries/observation/watcher.json");
    let manifest = parse_kiln(watcher).unwrap();
    assert!(!manifest.advanced);
    for legacy in ["advanced", "native"] {
        let mut m: serde_json::Value = serde_json::from_str(watcher).unwrap();
        m[legacy] = false.into();
        assert!(parse_kiln(&m.to_string()).is_ok());
    }
    let libraries = manifest.libraries.unwrap();
    assert_eq!(libraries.observations["watcher:api.last"], "voyager:api.depart");
    assert!(!libraries.provides["watcher:api.last"].canonical.contains("voyager"));
    for malformed in [
        watcher.replace(r#""api.last":"#, r#""api.missing":"#),
        watcher.replace(r#""api.last":"voyager:api.depart""#, r#""api.last":"missing:api.depart""#),
        watcher.replace(r#""voyager":"^1""#, r#""voyager":{"version":"^1","optional":true}"#),
        watcher.replace(r#""api.last":"voyager:api.depart""#, r#""api.last":"voyager:api.depart","api.last":"pioneer:api.leave""#),
    ] {
        assert!(parse_kiln(&malformed).is_err(), "{malformed}");
    }
}

#[test]
fn library_snapshot_is_optional_scoped_and_redacted() {
    use kiln_manage::state::ModsJson;
    let mut fixture: serde_json::Value = serde_json::from_str(
        include_str!("../../../schema/fixtures/libraries/state/ordered.json")).unwrap();
    let parse = |v: &serde_json::Value| serde_json::from_value::<ModsJson>(v.clone()).unwrap();
    let state = parse(&fixture);
    let (index, package) = state.mods.iter().enumerate().find(|(_, entry)| entry.id == "market").unwrap();
    let report = package.library_report().unwrap();
    let discount = report.members.iter().find(|m| m.id == "market:api.discount").unwrap();
    assert_eq!(discount.order[0].priority, 10);
    assert_eq!(discount.order[1].after, ["loyalty"]);
    let value = fixture["mods"][index]["library"].clone();
    for (field, bad) in [
        ("format", serde_json::json!(999)),
        ("version", serde_json::json!("0.1.0")),
        ("owner", serde_json::json!("another-mod")),
        ("secret", serde_json::json!("raw-payload")),
        ("members", serde_json::json!(vec![value["members"][0].clone(); 65])),
    ] {
        fixture["mods"][index]["library"] = value.clone();
        fixture["mods"][index]["library"][field] = bad;
        let filtered = parse(&fixture);
        assert_eq!(filtered.mods[index].id, "market");
        assert!(filtered.mods[index].library_report().is_none(), "{field}");
    }
    for (field, bad) in [
        ("caller", "bad\nid"), ("summary", "log from /private/root"), ("summary", "unrelated untrusted text"),
        ("lastResult", "0x1234"), ("remedy", "install a different tool"), ("status", "unknown"),
        ("provider", "unrelated"), ("conflictField", "/path"), ("id", "unqualified"),
    ] {
        fixture["mods"][index]["library"] = value.clone();
        fixture["mods"][index]["library"]["members"][0][field] = serde_json::json!(bad);
        assert!(parse(&fixture).mods[index].library_report().is_none(), "{field}");
    }
    fixture["mods"][index].as_object_mut().unwrap().remove("library");
    assert!(parse(&fixture).mods[index].library_report().is_none());
}

#[test]
fn saved_reentry_is_bounded_to_public_members_and_the_attempted_target() {
    use kiln_manage::state::ModsJson;
    let fixture: Value = serde_json::from_str(include_str!(
        "../../../schema/fixtures/libraries/state/recursion.json")).unwrap();
    let parse = |v: &Value| serde_json::from_value::<ModsJson>(v.clone()).unwrap();
    let state = parse(&fixture);
    let report = state.mods[0].library_report().expect("valid recursive refusal");
    let index = report.members.iter().position(|f| f.id == "market:api.quote").unwrap();
    let saved = serde_json::to_value(report).unwrap();
    let fact = &saved["members"][index];
    assert_eq!(fact["lastResult"], "Success");
    assert_eq!(fact["lastCallRefusal"]["reason"], "Reentrant");
    assert_eq!(fact["lastCallRefusal"]["path"], serde_json::json!(["market:api.quote", "market:api.price", "market:api.quote"]));
    for (field, bad) in [
        ("caller", serde_json::json!("bad\ncaller")),
        ("reason", serde_json::json!("other")),
        ("omitted", serde_json::json!(34)),
        ("omitted", serde_json::json!(1)),
        ("path", serde_json::json!(["market:api.quote", "shop:api.other"])),
        ("path", serde_json::json!(["/private/data", "market:api.quote"])),
        ("path", serde_json::json!(["shop:api.other", "market:api.quote"])),
        ("path", serde_json::json!(vec!["market:api.quote"; 17])),
        ("path", serde_json::json!([])),
        ("payload", serde_json::json!("private")),
    ] {
        let mut invalid = fixture.clone();
        invalid["mods"][0]["library"]["members"][index]["lastCallRefusal"][field] = bad;
        let managed = parse(&invalid);
        assert_eq!(managed.mods[0].id, "market");
        assert!(managed.mods[0].library_report().is_none(), "{field}");
    }
}

#[test]
fn absent_order_targets_are_bounded_and_cannot_supply_arbitrary_summary_text() {
    use kiln_manage::state::ModsJson;
    let raw = include_str!("../../../schema/fixtures/libraries/state/unmatched.json");
    let fixture: Value = serde_json::from_str(raw).unwrap();
    let parse = |v: &Value| serde_json::from_value::<ModsJson>(v.clone()).unwrap();
    let state = parse(&fixture);
    let (index, package) = state.mods.iter().enumerate().find(|(_, entry)| entry.id == "market").unwrap();
    let report = package.library_report().unwrap();
    let (which, discount) = report.members.iter().enumerate().find(|(_, m)| m.id == "market:api.discount").unwrap();
    assert_eq!(discount.order.len(), 1);
    assert!(discount.order[0].after.is_empty());
    assert!(discount.summary.contains("no matching listener"));
    assert!(!raw.contains("loyalty"));
    for bad in [serde_json::json!(-1), serde_json::json!(0), serde_json::json!(9), serde_json::json!("1")] {
        let mut invalid = fixture.clone();
        invalid["mods"][index]["library"]["members"][which]["order"][0]["unmatchedAfter"] = bad;
        assert!(parse(&invalid).mods[index].library_report().is_none());
    }
    let mut over = fixture.clone();
    let row = &mut over["mods"][index]["library"]["members"][which]["order"][0];
    row["after"] = serde_json::json!(["shop"]);
    row["unmatchedAfter"] = 8.into();
    assert!(parse(&over).mods[index].library_report().is_none());
}

#[test]
fn applied_inputs_are_private_and_require_real_evidence() {
    let market = include_str!("../../../schema/fixtures/libraries/data/market.json");
    let vectors: Value = serde_json::from_str(include_str!("../../../schema/fixtures/libraries/data/changes.json")).unwrap();
    for change in vectors.as_array().unwrap() {
        let proposed = market.replace(change["replace"].as_str().unwrap(), change["with"].as_str().unwrap());
        assert_ne!(proposed, market);
        assert_eq!(parse_kiln(&proposed).is_ok(), change["accept"].as_bool().unwrap(), "{change}");
    }
    let m = parse_kiln(market).unwrap().libraries.unwrap();
    assert_eq!(m.provides["market:api.quote"].canonical, parse_kiln(MARKET).unwrap().libraries.unwrap().provides["market:api.quote"].canonical);
    assert_eq!(m.numbers["market:api.quote"].registry, "market:prices");
    let rejected = resolve(&[candidate(market)], &environment()).unwrap().rejected;
    assert!(rejected[0].reason.contains("applied"));
}

#[test]
fn a_data_package_can_only_supply_a_direct_required_cold_declaration() {
    let mint = include_str!("../../../schema/fixtures/libraries/data/mint.json");
    let vectors: Value = serde_json::from_str(include_str!("../../../schema/fixtures/libraries/data/mint-changes.json")).unwrap();
    let input = parse_kiln(mint).unwrap().libraries.unwrap();
    assert_eq!(input.numbers["mint:api.quote"].registry, "amber:currencies");
    for change in vectors.as_array().unwrap() {
        let proposed = mint.replace(change["replace"].as_str().unwrap(), change["with"].as_str().unwrap());
        assert_ne!(proposed, mint);
        assert_eq!(parse_kiln(&proposed).is_ok(), change["accept"].as_bool().unwrap(), "{change}");
    }
    assert!(resolve(&[candidate(mint)], &environment()).unwrap().rejected[0].reason.contains("applied"));
}

#[test]
fn remote_contracts_neither_grant_local_uses_nor_activate_by_inference() {
    let orchard = include_str!("../../../schema/fixtures/libraries/peers/orchard.json");
    let stall = include_str!("../../../schema/fixtures/libraries/peers/stall.json");
    let signs = include_str!("../../../schema/fixtures/libraries/peers/signs.json");
    let changes: Value = serde_json::from_str(include_str!("../../../schema/fixtures/libraries/peers/changes.json")).unwrap();
    let authority = parse_kiln(orchard).unwrap();
    let l = authority.libraries.as_ref().unwrap();
    assert!(l.uses.is_empty() && authority.dependencies.is_empty());
    let p = &l.peers["orchard:stall.prices"];
    assert!(p.mismatch(&authority, Some(&parse_kiln(stall).unwrap())).is_none());
    assert!(p.mismatch(&authority, None).unwrap().contains("MissingDependency"));
    for (from, to, reason) in [
        ("1.1.2", "2.0.0", "RangeMismatch"), ("prices\":1", "prices\":2", "wire 2"),
        ("stall.prices", "stall.other", "no protocol"), ("api.display", "api.other", "no such member"),
        ("priceLabel", "other", "different units"), ("1.1.0", "2.0.0", "RangeMismatch"),
    ] {
        let client = parse_kiln(&stall.replace(from, to)).unwrap();
        assert!(p.mismatch(&authority, Some(&client)).unwrap().contains(reason));
    }
    for row in changes.as_array().unwrap() {
        let original = if row["name"] == "stall" { stall } else { orchard };
        let proposed = original.replace(row["replace"].as_str().unwrap(), row["with"].as_str().unwrap());
        assert_ne!(original, proposed);
        assert!(parse_kiln(&proposed).is_err(), "{row}");
    }
    let result = resolve(&[candidate(orchard), candidate(MARKET)], &environment()).unwrap();
    assert_eq!(result.order, ["market"]);
    assert!(result.rejected[0].reason.contains("peer admission"));
    let client = Environment { side: RunSide::Client, ..environment() };
    assert!(resolve(&[candidate(stall)], &client).unwrap().order.is_empty());
    assert_eq!(resolve(&[candidate(stall), candidate(signs)], &client).unwrap().order, ["signs", "stall"]);
}

#[test]
fn a_large_consumer_major_cannot_wrap_to_the_provider_major() {
    let input = |major: &str| SHOP.replace("\"major\":1", &format!("\"major\":{major}"));
    for value in ["-1", "1.0", "2147483648", "4294967297", "18446744073709551615"] {
        assert!(parse_kiln(&input(value)).is_err(), "accepted major {value}");
    }
    assert!(parse_kiln(&input("2147483647")).is_ok());
}

#[test]
fn applied_pack_report_names_only_the_selected_cold_dependency() {
    use kiln_manage::state::ModsJson;
    let fixture: Value = serde_json::from_str(include_str!(
        "../../../schema/fixtures/libraries/state/repacked.json")).unwrap();
    let parse = |v: &Value| serde_json::from_value::<ModsJson>(v.clone()).unwrap();
    let state = parse(&fixture);
    for id in ["mint", "mint-shop"] {
        let owner = state.mods.iter().position(|m| m.id == id).unwrap();
        let report = state.mods[owner].library_report().expect("valid pack refusal");
        let index = report.members.iter().position(|f| f.id == "mint:api.quote").unwrap();
        let saved = serde_json::to_value(report).unwrap();
        let fact = &saved["members"][index];
        assert_eq!(fact["status"], "Unavailable");
        assert_eq!(fact["conflictField"], "dataPack");
        assert_eq!(fact["chain"].as_array().unwrap().last().unwrap(), "amber");
        for (field, bad) in [
            ("chain", serde_json::json!([id, "mint"])),
            ("chain", serde_json::json!([id, "mint", "amber", "more"])),
            ("role", "client".into()),
            ("status", "Ready".into()),
            ("remedy", "Inspect my private files".into()),
        ] {
            let mut invalid = fixture.clone();
            invalid["mods"][owner]["library"]["members"][index][field] = bad;
            assert!(parse(&invalid).mods[owner].library_report().is_none(), "{id}.{field}");
        }
        for replacement in ["../amber", "bad\npack", "mint", id] {
            let mut invalid = fixture.clone();
            let entry = &mut invalid["mods"][owner]["library"]["members"][index];
            *entry["chain"].as_array_mut().unwrap().last_mut().unwrap() = replacement.into();
            for field in ["summary", "remedy"] {
                entry[field] = entry[field].as_str().unwrap().replace("amber", replacement).into();
            }
            assert!(parse(&invalid).mods[owner].library_report().is_none(), "{replacement}");
        }
    }
}

#[test]
fn public_reference_vectors_match_the_sdk() {
    use kiln_manage::{library::TempDir, library_tools::inspect};
    let scratch = TempDir::new(&std::env::temp_dir(), "library-pins").unwrap();
    let path = scratch.path().join("market.contract.json");
    let raw = include_str!("../../../mods/samples/Community/contracts/market.contract.json").replace("\r\n", "\n");
    let vectors: Value = serde_json::from_str(include_str!("../../../schema/fixtures/libraries/reference-cases.json")).unwrap();
    for row in vectors.as_array().unwrap() {
        let input = raw.replacen(row["replace"].as_str().unwrap(), row["with"].as_str().unwrap(), 1);
        assert_ne!(input, raw, "unused fixture {row}");
        std::fs::write(&path, input).unwrap();
        let result = inspect(&path);
        assert_eq!(result.is_ok(), row["accept"].as_bool().unwrap(), "case {}: {result:?}", row["id"]);
    }
    let mut pin: Value = serde_json::from_str(&raw).unwrap();
    pin["members"].as_array_mut().unwrap().reverse();
    std::fs::write(&path, pin.to_string()).unwrap();
    assert_eq!(inspect(&path).unwrap().provides.len(), 3);
    pin["members"] = serde_json::json!([]);
    std::fs::write(&path, pin.to_string()).unwrap();
    assert!(inspect(&path).is_err(), "an empty reference is not public contract evidence");

    // All 129 rows would be valid separately. The extra row must be refused
    // because it no longer fits a provider, even if it is never imported.
    let mut manifest: Value = serde_json::from_str(MARKET).unwrap();
    let base = manifest["libraries"]["provides"][0].clone();
    manifest["libraries"]["provides"] = Value::Array((0..128).map(|i| {
        let mut row = base.clone();
        row["name"] = Value::String(format!("api.quote{i}"));
        row
    }).collect());
    let api = parse_kiln(&manifest.to_string()).unwrap().libraries.unwrap();
    pin["members"] = Value::Array(api.provides.values().map(|m| serde_json::json!({
        "shape": serde_json::from_str::<Value>(&m.canonical).unwrap(),
        "sha256": m.fingerprint, "version": m.version,
    })).collect());
    std::fs::write(&path, pin.to_string()).unwrap();
    assert_eq!(inspect(&path).unwrap().provides.len(), 128);
    pin["members"].as_array_mut().unwrap().push(serde_json::from_str::<Value>(&raw).unwrap()["members"][0].clone());
    std::fs::write(&path, pin.to_string()).unwrap();
    assert!(inspect(&path).unwrap_err().to_string().contains("128 members"));
}

#[test]
fn game_function_vectors_match_canonical_hashes_and_reject_invalid_modes_or_legacy_targets() {
    use kiln_manage::community_libraries::LOCAL_API;
    use kiln_manage::{library::TempDir, library_tools::{diff, inspect, migrate, preview}};
    let orchard_raw = include_str!("../../../schema/fixtures/libraries/game-functions/orchard.json");
    let harvester_raw = include_str!("../../../schema/fixtures/libraries/game-functions/harvester.json");
    let banner_raw = include_str!("../../../schema/fixtures/libraries/game-functions/banner.json");
    let contract_raw = include_str!("../../../schema/fixtures/libraries/game-functions/orchard.contract.json").replace("\r\n", "\n");
    let vectors: Value = serde_json::from_str(include_str!("../../../schema/fixtures/libraries/game-functions/cases.json")).unwrap();

    // Exact canonical JSON and SHA-256 parity with Managed SDK (sdk/CANONICAL.md Vectors 1 & 2).
    let orchard = parse_kiln(orchard_raw).unwrap();
    let harvester = parse_kiln(harvester_raw).unwrap();
    let banner = parse_kiln(banner_raw).unwrap();
    let provided = &orchard.libraries.as_ref().unwrap().provides["orchard:api.harvest"];
    let used = &harvester.libraries.as_ref().unwrap().uses["orchard:api.harvest"];
    let hud = &banner.libraries.as_ref().unwrap().provides["orchard:hud.banner"];
    assert_eq!(provided.kind, "gameFunction");
    assert_eq!(provided.effect, "mutation");
    assert_eq!(provided.canonical, vectors["canonicalHarvest"]);
    assert_eq!(provided.fingerprint, vectors["harvestSha256"]);
    assert_eq!(provided.canonical, used.canonical);
    assert_eq!(provided.fingerprint, used.fingerprint);
    assert_eq!(hud.canonical, vectors["canonicalBanner"]);
    assert_eq!(hud.fingerprint, vectors["bannerSha256"]);

    // Target gating: 0.2.64+ admits gameFunction (query & mutation, server/hosted/client),
    // while 0.2.63, fixture, prerelease, 2.0.0 and missing targets refuse it. On 1.0.0 the binding
    // qualifies; the general API rule alone decides whether a bare 0.x apiVersion loads there.
    let pair = [candidate(harvester_raw), candidate(orchard_raw)];
    for api in ["0.2.62", "0.2.63-libraries.1", LOCAL_API, "0.2.64", "0.2.65", "0.2.64-alpha", "1.0.0", "1.0.0-rc.1", "2.0.0"] {
        let env = Environment { api: api.into(), ..environment() };
        assert!(resolve_with_target(&pair, &env, None).unwrap().order.is_empty());
        let target = Target { api: api.into(), format: 1, binding: 1 };
        let res = resolve_with_target(&pair, &env, Some(&target)).unwrap();
        if api == "0.2.64" || api == "0.2.65" {
            assert_eq!(res.order, ["orchard", "harvester"], "{api}: {:?}", res.rejected);
        } else if api == "1.0.0" {
            assert!(res.rejected.iter().all(|r| !r.reason.contains("library format 1 binding")), "{:?}", res.rejected);
            assert!(res.order.is_empty() || res.order == ["orchard", "harvester"], "{:?}", res.order);
        } else {
            assert!(res.order.is_empty(), "{api} unexpectedly admitted gameFunction: {:?}", res.order);
        }
    }
    // Hosted client and standalone client roles both work on 0.2.64.
    let t64 = Target { api: "0.2.64".into(), format: 1, binding: 1 };
    let hosted_env = Environment { api: "0.2.64".into(), side: RunSide::Client, hosting: true, ..environment() };
    assert_eq!(resolve_with_target(&pair, &hosted_env, Some(&t64)).unwrap().order, ["orchard", "harvester"]);
    let client_env = Environment { api: "0.2.64".into(), side: RunSide::Client, hosting: false, ..environment() };
    assert_eq!(resolve_with_target(&[candidate(banner_raw)], &client_env, Some(&t64)).unwrap().order, ["orchard"]);

    // Existing 0.2.63 packages continue loading alongside 0.2.64 gameFunction packages on a 0.2.64 target,
    // while call with effect:"mutation" remains refused (no global mutation enablement).
    let market63 = include_str!("../../../mods/samples/Community/Local/Market/kiln.mod.json");
    let shop63 = include_str!("../../../mods/samples/Community/Local/Shop/kiln.mod.json");
    let env64 = Environment { api: "0.2.64".into(), ..environment() };
    let mixed = resolve_with_target(&[candidate(shop63), candidate(market63), candidate(harvester_raw), candidate(orchard_raw)], &env64, Some(&t64)).unwrap();
    assert_eq!(mixed.order, ["market", "orchard", "harvester", "shop"]);
    let mutating_call = market63.replacen("\"effect\":\"query\"", "\"effect\":\"mutation\"", 1).replace("0.2.63", "0.2.64");
    assert_ne!(mutating_call, market63);
    let refused_mut = resolve_with_target(&[candidate(&mutating_call)], &env64, Some(&t64)).unwrap();
    assert!(refused_mut.order.is_empty());
    assert!(refused_mut.rejected[0].reason.contains("unqualified mutation"), "{:?}", refused_mut.rejected);

    // Portable valid/invalid cases and mode mismatch reporting.
    for row in vectors["cases"].as_array().unwrap() {
        let input = orchard_raw.replacen(row["replace"].as_str().unwrap(), row["with"].as_str().unwrap(), 1);
        assert_ne!(input, orchard_raw, "unused vector {row}");
        if row["accept"] == false {
            assert!(parse_kiln(&input).is_err(), "accepted invalid {row}");
        } else {
            let res = resolve_with_target(&[candidate(harvester_raw), candidate(&input)], &env64, Some(&t64)).unwrap();
            assert_eq!(res.order.iter().any(|id| id == "harvester"), row["bind"], "{row}");
            if row["bind"] == false {
                let reason = &res.rejected[0].reason;
                assert!(reason.contains("orchard:api.harvest"), "{row}: {reason}");
                if row["id"].as_str().unwrap().ends_with("-mode") {
                    assert!(reason.contains("different modes"), "{row}: {reason}");
                }
            }
        }
    }

    // Consumer without direct dependency, consumer on 0.2.63 / fixture, and peer gameFunction are rejected.
    assert!(parse_kiln(&harvester_raw.replace("\"orchard\": \"^1.0\"", "\"other\": \"^1.0\"")).is_err());
    assert!(parse_kiln(&harvester_raw.replace("0.2.64", "0.2.63")).is_err());
    assert!(parse_kiln(&harvester_raw.replace("0.2.64", "=0.2.63-libraries.1")).is_err());
    let mut peer_gf: Value = serde_json::from_str(include_str!("../../../schema/fixtures/libraries/peers/orchard.json")).unwrap();
    peer_gf["apiVersion"] = "0.2.64".into();
    peer_gf["libraries"]["peers"][0]["members"][0] = serde_json::json!({
        "id": "stall:api.display", "major": 1, "range": "^1", "kind": "gameFunction",
        "role": "client", "thread": "clientTick", "scope": "world", "effect": "query",
        "input": "u32", "output": {"type": "text", "maxBytes": 32}, "units": "priceLabel", "modes": ["call"]
    });
    assert!(parse_kiln(&peer_gf.to_string()).is_err());

    // Folder inventory requires only entryAssembly (no gameFunctions.json or sigdb needed).
    // Shipped sigdb/*.json is permitted for a gameFunction provider, while bundled Kiln.Hooks.dll is rejected.
    // Public .contract.json round-trips cleanly and rejects tampering.
    let scratch = TempDir::new(&std::env::temp_dir(), "kiln-gf-inspect").unwrap();
    let dir = scratch.path().join("orchard");
    std::fs::create_dir(&dir).unwrap();
    std::fs::write(dir.join("kiln.mod.json"), orchard_raw).unwrap();
    std::fs::write(dir.join("Orchard.dll"), b"managed fixture").unwrap();
    let inspected_folder = inspect(&dir).unwrap();
    assert_eq!(inspected_folder.provides["orchard:api.harvest"].fingerprint, vectors["harvestSha256"]);
    std::fs::create_dir(dir.join("sigdb")).unwrap();
    std::fs::write(dir.join("sigdb/server.json"), r#"{"format":1,"side":"server","sigs":{}}"#).unwrap();
    assert_eq!(inspect(&dir).unwrap().provides, inspected_folder.provides);
    std::fs::remove_dir_all(dir.join("sigdb")).unwrap();
    std::fs::write(dir.join("Kiln.Hooks.dll"), b"bundled host dll").unwrap();
    assert!(inspect(&dir).unwrap_err().to_string().contains("AmbiguousExport"));
    std::fs::remove_file(dir.join("Kiln.Hooks.dll")).unwrap();

    let ref_path = scratch.path().join("orchard.contract.json");
    std::fs::write(&ref_path, &contract_raw).unwrap();
    let inspected_ref = inspect(&ref_path).unwrap();
    assert_eq!(inspected_ref.source, "reference");
    assert_eq!(inspected_ref.provides, inspected_folder.provides);
    for bad_ref in [
        contract_raw.replace("b6701af9", "06701af9"),
        contract_raw.replace("\"before\",\n          ", ""),
        contract_raw.replace("\"kind\": \"gameFunction\"", "\"kind\": \"gameFunction\", \"mapping\": \"bad\""),
    ] {
        std::fs::write(&ref_path, bad_ref).unwrap();
        assert!(inspect(&ref_path).is_err());
    }

    // Offline preview, diff and migrate preserve 0.2.64 for gameFunction packages.
    let harvester_path = scratch.path().join("harvester.json");
    std::fs::write(&harvester_path, harvester_raw).unwrap();
    let harvester_art = inspect(&harvester_path).unwrap();
    let ok_preview = preview(&[inspected_folder.clone(), harvester_art.clone()], RunSide::Server, false).unwrap();
    assert_eq!(ok_preview.status, "Unknown");
    assert_eq!(ok_preview.order, ["orchard", "harvester"]);
    let narrow_path = scratch.path().join("narrow.json");
    std::fs::write(&narrow_path, orchard_raw.replace("\"override\"", "\"observe\"").replace("\"observe\", \"observe\"", "\"observe\"")).unwrap();
    let narrow = inspect(&narrow_path).unwrap();
    assert_eq!(diff(&inspected_folder, &narrow).unwrap().breaking, ["orchard:api.harvest"]);
    let migrated = migrate(&dir.join("kiln.mod.json"), Some(1), Some(1)).unwrap();
    assert!(migrated.manifest.contains("\"apiVersion\": \"0.2.64\""), "{}", migrated.manifest);

    // Optional gameFunction consumer survives absent or mismatched provider with a warning.
    let optional_raw = harvester_raw
        .replace("\"harvester\"", "\"tally\"")
        .replace("\"orchard\": \"^1.0\"", r#""orchard": {"version": "^1.0", "optional": true}"#);
    let absent_opt = resolve_with_target(&[candidate(&optional_raw)], &env64, Some(&t64)).unwrap();
    assert_eq!(absent_opt.order, ["tally"]);
    assert_eq!(absent_opt.optional_libraries.len(), 1);
    assert!(absent_opt.optional_libraries[0].contains("orchard:api.harvest"));
    let mismatch_opt = resolve_with_target(
        &[candidate(&optional_raw), candidate(&orchard_raw.replace("\"override\"", "\"observe\"").replace("\"observe\", \"observe\"", "\"observe\""))],
        &env64,
        Some(&t64),
    ).unwrap();
    assert_eq!(mismatch_opt.order, ["orchard", "tally"]);
    assert_eq!(mismatch_opt.optional_libraries.len(), 1);
    assert!(mismatch_opt.optional_libraries[0].contains("different modes"));

    // Weather 33.7 `function` observation stays preserved on apiVersion 0.2.64 (server-only, no sigdb).
    let sky64 = include_str!("../../../mods/samples/Community/Local/Skytime/kiln.mod.json").replace("0.2.63", "0.2.64");
    let weather64 = include_str!("../../../mods/samples/Community/Local/Weatherlog/kiln.mod.json").replace("0.2.63", "0.2.64");
    let sky_pair = [candidate(&weather64), candidate(&sky64)];
    assert_eq!(resolve_with_target(&sky_pair, &env64, Some(&t64)).unwrap().order, ["skytime", "weatherlog"]);
    assert!(resolve_with_target(&sky_pair, &hosted_env, Some(&t64)).unwrap().order.is_empty());
}

#[test]
fn migrate_preserves_0263_for_older_ranges_and_selects_0264_for_0264_ranges() {
    use kiln_manage::{library::TempDir, library_tools::migrate};
    let scratch = TempDir::new(&std::env::temp_dir(), "kiln-migrate-floor").unwrap();
    let write = |name: &str, api: &str| {
        let p = scratch.path().join(format!("{name}.json"));
        std::fs::write(&p, format!(
            r#"{{"id":"demo","version":"1.0.0","apiVersion":"{api}","gate":1,"entryAssembly":"Demo.dll"}}"#
        )).unwrap();
        p
    };

    // Ranges satisfied by 0.2.63 keep the 0.2.63 floor.
    for api in ["0.2", "*", "0.2.63", ">=0.2.60"] {
        let migrated = migrate(&write("ok63", api), Some(1), Some(1)).unwrap();
        assert_eq!(parse_kiln(&migrated.manifest).unwrap().api_version, "0.2.63", "{api}: {}", migrated.manifest);
    }

    // Ranges requiring 0.2.64 migrate to the valid 0.2.64 local floor instead of failing.
    for api in [">=0.2.64", "^0.2.64", "[0.2.64,0.3)", "=0.2.64", "0.2.64"] {
        let migrated = migrate(&write("ok64", api), Some(1), Some(1))
            .unwrap_or_else(|e| panic!("expected 0.2.64 migration for {api}: {e}"));
        assert_eq!(parse_kiln(&migrated.manifest).unwrap().api_version, "0.2.64", "{api}: {}", migrated.manifest);
    }

    // Fixture stays exact prerelease; ranges excluding both 0.2.63 and 0.2.64 still fail.
    let fixture = migrate(&write("fix", "=0.2.63-libraries.1"), Some(1), Some(1)).unwrap();
    assert_eq!(parse_kiln(&fixture.manifest).unwrap().api_version, "=0.2.63-libraries.1", "{}", fixture.manifest);
    for bad in [">=0.2.65", "0.2.65", "<=0.2.62", "=0.2.64-rc.1"] {
        assert!(migrate(&write("bad", bad), Some(1), Some(1)).is_err(), "accepted {bad}");
    }
}
