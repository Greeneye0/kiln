// SPDX-License-Identifier: MIT
use kiln_manage::library::TempDir;
use kiln_manage::library_state::{
    INVALID_RESPONSE_REMEDY, PARTIAL_ACTIVE_PREFIX, PARTIAL_REGISTERED_PREFIX, PROVIDER_FAULT_REMEDY,
    REMOVED_FAILED_REMEDY, UNSUPPORTED_LOCAL_REMEDY, WITHDRAWN_REMEDY, filter_mods_state,
};
use kiln_manage::paths::DataDirs;
use kiln_manage::report::{Level, Redactor, Report, ReportInput, build};
use kiln_manage::state::ModsJson;
use serde_json::{Value, json};
use std::fs;
use std::path::PathBuf;

struct Harness {
    _tmp: TempDir,
    game: PathBuf,
    dirs: DataDirs,
}

impl Harness {
    fn new(name: &str) -> Self {
        let tmp = TempDir::new(&std::env::temp_dir(), name).unwrap();
        let game = tmp.path().join("game");
        let data = tmp.path().join("data");
        fs::create_dir_all(game.join("kiln/state")).unwrap();
        fs::create_dir_all(game.join("kiln/logs")).unwrap();
        fs::create_dir_all(&data).unwrap();
        fs::write(game.join("kiln/state/boot.json"), json!({
            "format": 1,
            "kiln": "0.2.0-dev",
            "pid": 412,
            "written": "2026-12-15T11:00:00Z",
            "bootId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "side": "server",
            "hooks": true,
            "policy": "verified-only",
            "profile": { "mode": "active", "id": "p1", "generation": 1 }
        }).to_string()).unwrap();
        Self { _tmp: tmp, game, dirs: DataDirs::at(data) }
    }

    fn write(&self, rel: &str, text: &str) {
        let p = self.game.join(rel);
        fs::create_dir_all(p.parent().unwrap()).unwrap();
        fs::write(p, text).unwrap();
    }

    fn report(&self) -> Report {
        build(&ReportInput {
            game_dir: Some(self.game.clone()),
            dirs: Some(self.dirs.clone()),
            roots: Some(Vec::new()),
            redactor: Some(Redactor::new(Some("/home/secret-user"), Some("secret-user"), Some("secret-host"))),
            ..Default::default()
        })
    }
}

fn attached<'a>(r: &'a Report, name: &str) -> Option<String> {
    r.files.iter().find(|(n, _)| n == name).map(|(_, b)| String::from_utf8_lossy(b).into_owned())
}

fn member_json(
    owner: &str,
    owner_ver: &str,
    id: &str,
    kind: &str,
    direction: &str,
    stage: &str,
    role: &str,
    status: &str,
    remedy: &str,
    extra: Value,
) -> Value {
    let importing = direction == "uses";
    let provider = id.split(':').next().unwrap();
    let mut m = json!({
        "id": id,
        "kind": kind,
        "direction": direction,
        "stage": stage,
        "role": role,
        "scope": "world",
        "provider": provider,
        "providerVersion": if importing { Some("2.3.1") } else { Some(owner_ver) },
        "packageRange": if importing { Some("^2.3") } else { None },
        "contractRange": if importing { Some("^1.0") } else { None },
        "contractVersion": "1.0.0",
        "optional": false,
        "chain": if importing { json!([owner, provider]) } else { json!([owner]) },
        "generation": 1,
        "status": status,
        "conflictField": null,
        "caller": null,
        "executionOwner": if importing && matches!(kind, "modifier" | "decision" | "notice" | "function") { owner } else { provider },
        "lastResult": null,
        "calls": 0,
        "refusals": 0,
        "cycle": false,
        "truncated": false,
        "aliases": [],
        "order": [],
        "remedy": remedy,
        "summary": ""
    });
    if let Some(obj) = extra.as_object() {
        for (k, v) in obj {
            m[k] = v.clone();
        }
    }
    let mut note = format!("{owner} {owner_ver} {direction} {id}");
    if let (Some(p), Some(c)) = (m["packageRange"].as_str(), m["contractRange"].as_str()) {
        note.push_str(&format!(
            " (package {p}, contract {c}). Found {}, contract {}",
            m["providerVersion"].as_str().unwrap_or("no provider"),
            m["contractVersion"].as_str().unwrap_or("absent"),
        ));
    }
    note.push_str(&format!(". {role}/world {status}"));
    if let Some(field) = m["conflictField"].as_str() {
        note.push_str(&format!(". Check {field}"));
    }
    if m["conflictField"].as_str() == Some("dependency") {
        let path: Vec<&str> = m["chain"].as_array().unwrap().iter().map(|x| x.as_str().unwrap()).collect();
        note.push_str(&format!(". The required path is {}", path.join(" > ")));
    }
    let order = m["order"].as_array().unwrap();
    if !order.is_empty() {
        let names: Vec<&str> = order.iter().map(|r| r["owner"].as_str().unwrap()).collect();
        note.push_str(&format!(". Order {}", names.join(" > ")));
        if order.iter().any(|r| r.get("unmatchedBefore").and_then(Value::as_u64).unwrap_or(0) != 0
            || r.get("unmatchedAfter").and_then(Value::as_u64).unwrap_or(0) != 0) {
            note.push_str(". Some order requests have no matching listener");
        }
    }
    note.push('.');
    if !remedy.is_empty() {
        note.push(' ');
        note.push_str(remedy);
    }
    m["summary"] = Value::String(note);
    m
}

fn mods_doc(side: &str, api: &str, mods: Value) -> Value {
    json!({
        "format": 1,
        "pid": 412,
        "written": "2026-12-15T11:00:02Z",
        "generation": 4,
        "bootId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "side": side,
        "api": api,
        "mods": mods,
    })
}

fn mod_entry(id: &str, version: &str, state: &str, side: &str, api: &str, generation: u64, members: Vec<Value>) -> Value {
    json!({
        "id": id,
        "version": version,
        "state": state,
        "side": side,
        "library": {
            "format": 1,
            "api": api,
            "build": "0.2.0-dev",
            "owner": id,
            "version": version,
            "side": side,
            "generation": generation,
            "truncated": false,
            "members": members,
        }
    })
}

#[test]
fn local_binding_failure_recovery_and_withdrawal_templates_round_trip_and_reject_tampering() {
    let parse = |v: &Value| serde_json::from_value::<ModsJson>(v.clone()).unwrap();

    // 1. Voluntary withdrawal (not an issue)
    let withdrawn = member_json("firstquote", "1.0.0", "market:api.quoted", "notice", "uses", "final", "authority",
        "Unbound", WITHDRAWN_REMEDY, json!({}));
    // 2. Failed removed listener (is an issue)
    let removed_fail = member_json("board", "1.0.0", "market:api.quoted", "notice", "uses", "final", "authority",
        "Unbound", REMOVED_FAILED_REMEDY, json!({}));
    // 3. ProviderFault and InvalidResponse on a call member (both provider and consumer)
    let faulted_call = member_json("shop", "1.0.0", "market:api.quote", "call", "uses", "invoke", "authority",
        "Unavailable", PROVIDER_FAULT_REMEDY, json!({ "caller": "shop", "lastResult": "ProviderFault", "calls": 3, "refusals": 1 }));
    let invalid_call = member_json("market", "2.3.1", "market:api.quote", "call", "provides", "invoke", "authority",
        "Unavailable", INVALID_RESPONSE_REMEDY, json!({ "caller": "shop", "lastResult": "InvalidResponse", "calls": 2, "refusals": 0 }));
    // 4. Partial listener failure (active, active + cycle, and pending)
    let partial_active = member_json("guild", "1.0.0", "market:api.discount", "modifier", "uses", "compose", "authority",
        "Ready", PARTIAL_ACTIVE_PREFIX, json!({ "calls": 4, "lastResult": "Success" }));
    let cycle_remedy = format!("{PARTIAL_ACTIVE_PREFIX} Order cycle. Using priority and stable ties. Remove a conflicting before or after constraint.");
    let partial_cycle = member_json("guild", "1.0.0", "market:api.quoted", "notice", "uses", "final", "authority",
        "Ready", &cycle_remedy, json!({ "cycle": true }));
    let pending_remedy = format!("{PARTIAL_REGISTERED_PREFIX} Wait for installation and verified world readiness.");
    let partial_pending = member_json("loyalty", "1.0.0", "market:api.discount", "modifier", "uses", "compose", "authority",
        "Pending", &pending_remedy, json!({}));
    // 5. Local-binding Unsupported remedy mentioning mods.community_libraries
    let unsupported_local = member_json("almanac", "1.0.0", "weatherlog:api.last", "call", "uses", "invoke", "authority",
        "Unsupported", UNSUPPORTED_LOCAL_REMEDY, json!({ "providerVersion": "1.0.0", "packageRange": "^1" }));

    let doc = mods_doc("server", "0.2.63", json!([
        mod_entry("firstquote", "1.0.0", "loaded", "server", "0.2.63", 2, vec![withdrawn]),
        mod_entry("board", "1.0.0", "loaded", "server", "0.2.63", 2, vec![removed_fail]),
        mod_entry("shop", "1.0.0", "loaded", "server", "0.2.63", 2, vec![faulted_call]),
        mod_entry("market", "2.3.1", "loaded", "server", "0.2.63", 1, vec![invalid_call]),
        mod_entry("guild", "1.0.0", "loaded", "server", "0.2.63", 2, vec![partial_active, partial_cycle]),
        mod_entry("loyalty", "1.0.0", "loaded", "server", "0.2.63", 2, vec![partial_pending]),
        mod_entry("almanac", "1.0.0", "failed", "server", "0.2.63", 0, vec![unsupported_local]),
    ]));

    let parsed = parse(&doc);
    let fq = parsed.mods[0].library_report().expect("voluntary withdrawal accepted");
    assert!(fq.members[0].is_withdrawn());
    assert!(!fq.members[0].is_issue());

    let brd = parsed.mods[1].library_report().expect("failed removed listener accepted");
    assert!(!brd.members[0].is_withdrawn());
    assert!(brd.members[0].is_issue());

    assert!(parsed.mods[2].library_report().expect("ProviderFault accepted").members[0].is_issue());
    assert!(parsed.mods[3].library_report().expect("InvalidResponse accepted").members[0].is_issue());

    let gld = parsed.mods[4].library_report().expect("partial active and cycle accepted");
    assert!(gld.members[0].has_partial_failure() && gld.members[0].is_issue());
    assert!(gld.members[1].has_partial_failure() && gld.members[1].is_issue());

    let loy = parsed.mods[5].library_report().expect("partial pending accepted");
    assert!(loy.members[0].has_partial_failure() && loy.members[0].is_issue());

    assert!(parsed.mods[6].library_report().expect("local Unsupported accepted").members[0].is_issue());

    // Tampered remedies or wrong status/kind combinations must still be rejected.
    let mut tampered = doc.clone();
    tampered["mods"][0]["library"]["members"][0]["kind"] = "call".into();
    tampered["mods"][0]["library"]["members"][0]["stage"] = "invoke".into();
    assert!(parse(&tampered).mods[0].library_report().is_none(), "withdrawn remedy only valid for listener kinds");

    let mut arbitary_fault = doc.clone();
    let bad_remedy = "SecretException stopped this member. Check the provider before reloading. Verify the effect before taking further action. Do not replay.";
    arbitary_fault["mods"][2]["library"]["members"][0]["remedy"] = bad_remedy.into();
    arbitary_fault["mods"][2]["library"]["members"][0]["summary"] =
        arbitary_fault["mods"][2]["library"]["members"][0]["summary"].as_str().unwrap().replace(PROVIDER_FAULT_REMEDY, bad_remedy).into();
    assert!(parse(&arbitary_fault).mods[2].library_report().is_none(), "arbitrary failure prefix must be rejected");

    let mut wrong_api = doc.clone();
    wrong_api["mods"][0]["library"]["api"] = "0.2.62".into();
    filter_mods_state(&mut wrong_api);
    assert!(wrong_api["mods"][0].get("library").is_none(), "cross-API library block must be stripped");

    let mut wrong_side = doc.clone();
    wrong_side["mods"][0]["library"]["side"] = "client".into();
    filter_mods_state(&mut wrong_side);
    assert!(wrong_side["mods"][0].get("library").is_none(), "cross-side library block must be stripped");
}

#[test]
fn support_report_shows_local_binding_counters_ordered_observers_aliases_freshness_and_findings() {
    let h = Harness::new("kiln-p02-support");
    h.write("kiln/kiln.json", r#"{"mods":{"community_libraries":true}}"#);

    let bar_member = member_json(
        "barometer", "1.0.0", "barometer:api.reading", "function", "provides", "observe", "authority",
        "Ready", "",
        json!({
            "caller": "barometer",
            "lastResult": "Success",
            "calls": 7,
            "refusals": 0,
            "aliases": ["barometer:api.reading", "skytime:api.sample"],
            "order": [
                {
                    "position": 1, "owner": "cloudwatch", "version": "1.0.0", "generation": 3,
                    "member": "barometer:api.reading", "priority": 10, "before": [], "after": [],
                    "calls": 1, "status": "Disabled"
                },
                {
                    "position": 2, "owner": "weatherlog", "version": "1.0.0", "generation": 4,
                    "member": "skytime:api.sample", "priority": 5, "before": [], "after": [],
                    "calls": 6, "status": "Ready"
                }
            ]
        }),
    );
    let cw_member = member_json(
        "cloudwatch", "1.0.0", "barometer:api.reading", "function", "uses", "observe", "authority",
        "Disabled", "Correct the failed handler and reload its owner.",
        json!({
            "providerVersion": "1.0.0",
            "packageRange": "^1",
            "contractRange": "^1",
            "caller": "barometer",
            "lastResult": "ProviderFault",
            "calls": 1,
            "refusals": 0,
        }),
    );
    let withdrawn_member = member_json(
        "firstquote", "1.0.0", "market:api.quoted", "notice", "uses", "final", "authority",
        "Unbound", WITHDRAWN_REMEDY, json!({}),
    );
    let opt_missing = member_json(
        "ledger", "1.0.0", "market:api.quoted", "notice", "uses", "final", "authority",
        "MissingDependency", "Install a compatible provider and reload the integration.",
        json!({
            "optional": true,
            "providerVersion": null,
            "contractVersion": null,
        }),
    );

    let state = mods_doc("server", "0.2.63", json!([
        mod_entry("barometer", "1.0.0", "loaded", "server", "0.2.63", 1, vec![bar_member]),
        mod_entry("cloudwatch", "1.0.0", "loaded", "server", "0.2.63", 3, vec![cw_member]),
        mod_entry("firstquote", "1.0.0", "loaded", "server", "0.2.63", 5, vec![withdrawn_member]),
        mod_entry("ledger", "1.0.0", "loaded", "server", "0.2.63", 6, vec![opt_missing]),
    ]));
    h.write("kiln/state/mods.json", &state.to_string());

    let report = h.report();
    assert!(report.summary.contains("library (last start, not running, side server, Kiln 0.2.0-dev, API 0.2.63, gen 1):"), "{}", report.summary);
    assert!(report.summary.contains("function observe · provider barometer 1.0.0 · caller barometer · executes as barometer · gen 1 · calls 7 · refusals 0 · last Success"), "{}", report.summary);
    assert!(report.summary.contains("shared site: barometer:api.reading, skytime:api.sample"), "{}", report.summary);
    assert!(report.summary.contains("order 1. cloudwatch 1.0.0 · priority 10 · calls 1 · Disabled"), "{}", report.summary);
    assert!(report.summary.contains("order 2. weatherlog 1.0.0 · priority 5 · calls 6 · Ready · via skytime:api.sample"), "{}", report.summary);
    assert!(report.summary.contains("Community libraries: enabled in kiln/kiln.json (mods.community_libraries = true), but local binding files are unverified"), "{}", report.summary);

    // Findings: required Disabled observer -> Warning library-issue; optional missing -> Info library-optional-issue;
    // voluntary withdrawal -> NOT a finding!
    let issue = report.findings.iter().find(|f| f.id == "library-issue").expect("required library-issue finding");
    assert_eq!(issue.level, Level::Warning);
    assert!(issue.text.contains("cloudwatch > barometer (Disabled, server)"), "{}", issue.text);
    assert!(!issue.text.contains("firstquote"), "voluntary withdrawal must not become an issue finding: {}", issue.text);

    let opt = report.findings.iter().find(|f| f.id == "library-optional-issue").expect("optional library finding");
    assert_eq!(opt.level, Level::Info);
    assert!(opt.text.contains("ledger > market (MissingDependency, server)"), "{}", opt.text);

    // Attached mods.json retains verified library blocks and redacts nothing private into them.
    let raw = attached(&report, "game/kiln/state/mods.json").unwrap();
    assert!(raw.contains("barometer:api.reading") && raw.contains("The consumer removed its listener."));

    // Stale mods.json (mismatched bootId) skips library lines AND findings completely.
    let mut stale = state.clone();
    stale["bootId"] = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb".into();
    h.write("kiln/state/mods.json", &stale.to_string());
    let stale_report = h.report();
    assert!(stale_report.summary.contains("stale from an earlier run"), "{}", stale_report.summary);
    assert!(!stale_report.summary.contains("barometer:api.reading"), "{}", stale_report.summary);
    assert!(stale_report.findings.iter().all(|f| !f.id.starts_with("library-")), "{:?}", stale_report.findings);
}

#[test]
fn support_report_surfaces_unsupported_local_binding_and_operator_setting_status() {
    let h = Harness::new("kiln-p02-unsupported");
    h.write("kiln/kiln.json", r#"{}"#);
    let unsupported = member_json(
        "shop", "1.0.0", "market:api.quote", "call", "uses", "invoke", "authority",
        "Unsupported", UNSUPPORTED_LOCAL_REMEDY,
        json!({ "providerVersion": "2.3.1" }),
    );
    let state = mods_doc("server", "0.2.63", json!([
        mod_entry("shop", "1.0.0", "failed", "server", "0.2.63", 0, vec![unsupported]),
    ]));
    h.write("kiln/state/mods.json", &state.to_string());

    let report = h.report();
    assert!(report.summary.contains("Community libraries: off (mods.community_libraries is not enabled in kiln/kiln.json)"), "{}", report.summary);
    let finding = report.findings.iter().find(|f| f.id == "library-unsupported").expect("library-unsupported finding");
    assert_eq!(finding.level, Level::Warning);
    assert!(finding.text.contains("shop") && finding.text.contains("mods.community_libraries"), "{}", finding.text);
}

#[test]
fn game_function_state_reports_round_trip_and_support_withdrawal_and_partial_listener_remedies() {
    let parse = |v: &Value| serde_json::from_value::<ModsJson>(v.clone()).unwrap();
    let fixture: Value = serde_json::from_str(include_str!(
        "../../../schema/fixtures/libraries/state/game-function.json"
    ))
    .unwrap();
    let parsed = parse(&fixture);
    let orchard = parsed.mods[0].library_report().expect("gameFunction provider accepted");
    assert_eq!(orchard.members[0].kind, "gameFunction");
    assert_eq!(orchard.members[0].stage, "dispatch");
    assert!(!orchard.members[0].is_issue());
    let harvester = parsed.mods[1].library_report().expect("gameFunction consumer accepted");
    assert_eq!(harvester.members[0].kind, "gameFunction");
    assert_eq!(harvester.members[0].stage, "dispatch");
    assert!(!harvester.members[0].is_issue());

    // Listener withdrawal and partial-failure remedies are valid for gameFunction (stage "dispatch").
    let withdrawn_gf = member_json(
        "harvester", "1.0.0", "orchard:api.harvest", "gameFunction", "uses", "dispatch", "authority",
        "Unbound", WITHDRAWN_REMEDY, json!({ "providerVersion": "1.0.0", "packageRange": "^1.0", "executionOwner": "harvester" }),
    );
    let partial_gf = member_json(
        "harvester", "1.0.0", "orchard:api.harvest", "gameFunction", "uses", "dispatch", "authority",
        "Ready", PARTIAL_ACTIVE_PREFIX, json!({ "providerVersion": "1.0.0", "packageRange": "^1.0", "executionOwner": "harvester" }),
    );
    let doc = mods_doc("server", "0.2.64", json!([
        mod_entry("harvester", "1.0.0", "loaded", "server", "0.2.64", 2, vec![withdrawn_gf, partial_gf]),
    ]));
    let checked = parse(&doc);
    let hr = checked.mods[0].library_report().expect("gameFunction withdrawal and partial failure accepted");
    assert!(hr.members[0].is_withdrawn() && !hr.members[0].is_issue());
    assert!(hr.members[1].has_partial_failure() && hr.members[1].is_issue());

    // Non-dispatch stages for gameFunction (e.g. compose, invoke, final) must be rejected.
    for bad in ["compose", "invoke", "final"] {
        let mut bad_stage = fixture.clone();
        bad_stage["mods"][0]["library"]["members"][0]["stage"] = bad.into();
        assert!(parse(&bad_stage).mods[0].library_report().is_none(), "accepted stage {bad}");
    }
}
