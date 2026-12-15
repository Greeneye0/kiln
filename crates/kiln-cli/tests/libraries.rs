// SPDX-License-Identifier: MIT
use serde_json::Value;
use std::path::Path;
use std::process::Command;

fn kiln(args: &[&str], expected: i32) -> Value {
    let result = Command::new(env!("CARGO_BIN_EXE_kiln"))
        .current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."))
        .args(["library", "--json"]).args(args).output().unwrap();
    assert_eq!(result.status.code(), Some(expected), "{}\n{}", String::from_utf8_lossy(&result.stdout), String::from_utf8_lossy(&result.stderr));
    serde_json::from_slice(&result.stdout).unwrap()
}

#[test]
fn discover_diff_and_preview_without_installing() {
    let old = "schema/fixtures/libraries/market.json";
    let shop = "schema/fixtures/libraries/shop.json";
    let reference = "mods/samples/Community/contracts/market.contract.json";
    let next = "managed/tests/LibraryFixtures/MarketNext/kiln.mod.json";
    let broken = "managed/tests/LibraryFixtures/ChangedQuote/kiln.mod.json";
    let list = kiln(&["list", old, shop], 0);
    assert_eq!(list["packages"][0]["id"], "market");
    let shown = kiln(&["show", reference, "market:api.quote"], 0);
    assert_eq!(shown["shape"]["units"], "goldMinor");
    assert_eq!(shown["source"], "reference");
    assert_eq!(kiln(&["diff", old, next], 0)["added"][0], "market:api.accepts");
    assert_eq!(kiln(&["diff", old, broken], 1)["breaking"][0], "market:api.quote");
    let compatible = kiln(&["validate", next, shop], 0);
    assert_eq!(compatible["status"], "Unknown");
    assert_eq!(compatible["canSwitch"], false);
    assert_eq!(kiln(&["validate", broken, shop], 1)["status"], "Incompatible");
    let migration = kiln(&["migrate", old, "--frozen", "0", "--gate", "1"], 0);
    assert_eq!(migration["restartRequired"], true);
    let pinned = kiln(&["migrate", old, "--frozen", "0"], 0);
    assert_eq!(pinned["proposed"], 0);
    assert!(pinned["manifest"].as_str().unwrap().contains("\"gate\": 0"));
}

#[test]
fn show_the_host_snapshot_without_describing_it_as_live_or_exporting_paths() {
    let state = "schema/fixtures/libraries/state/ordered.json";
    let snapshot = kiln(&["status", state], 0);
    assert_eq!(snapshot["scope"], "snapshot");
    assert_eq!(snapshot["generation"], 1);
    let market = snapshot["libraries"].as_array().unwrap().iter().find(|p| p["owner"] == "market").unwrap();
    let discount = market["members"].as_array().unwrap().iter().find(|m| m["id"] == "market:api.discount").unwrap();
    assert_eq!(discount["order"][0]["owner"], "loyalty");
    assert_eq!(discount["order"][1]["after"][0], "loyalty");
    assert!(!snapshot.to_string().contains("folder"));
    let out = Command::new(env!("CARGO_BIN_EXE_kiln"))
        .current_dir(Path::new(env!("CARGO_MANIFEST_DIR")).join("../.."))
        .args(["library", "status", state]).output().unwrap();
    let output = String::from_utf8(out.stdout).unwrap();
    assert!(out.status.success() && output.contains("snapshot"));
    assert!(output.contains("loyalty > guild") && output.contains("priority 0") && output.contains("after loyalty"), "{output}");
}
