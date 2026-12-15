// SPDX-License-Identifier: MIT
//! Static review uses real public descriptors. The CLI integration runs the built images.
use super::super::*;
use serde_json::{Value, json};
use std::io::Write;

const MARKET: &str = include_str!("../../../mods/samples/Community/Local/Market/kiln.mod.json");
const PRICES: &str = include_str!("../../../mods/samples/Community/Local/MarketPrices/kiln.mod.json");
const DECLARATION: &str = include_str!("../../../mods/samples/Community/Local/MarketPrices/registries/prices.json");
const AMBER: &str = include_str!("../../../mods/samples/Community/Local/Amber/kiln.mod.json");
const COINS: &str = include_str!("../../../mods/samples/Community/Local/Amber/registries/currencies.json");
const MINT: &str = include_str!("../../../mods/samples/Community/Local/Mint/kiln.mod.json");
const RATES: &str = include_str!("../../../mods/samples/Community/Local/Rates/kiln.mod.json");

fn package(root: &Path, raw: &str, entries: &[(&str, &str)]) -> Value {
    let m = manifest::parse_kiln(raw).unwrap();
    let file = format!("{}.kiln", m.id);
    let path = root.join(&file);
    let mut zip = zip::ZipWriter::new(fs::File::create(&path).unwrap());
    for (name, bytes) in std::iter::once(("kiln.mod.json", raw)).chain(entries.iter().copied()) {
        zip.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(bytes.as_bytes()).unwrap();
    }
    zip.finish().unwrap();
    json!({"origin":"file","label":m.id,"id":m.id,"version":m.version,"path":file,
        "sha256": hash::sha256_file(&path).unwrap().0})
}

fn review(root: &Path, sources: &[Value]) -> Result<Value> {
    let dirs = DataDirs::at(root.join("workspace"));
    let p = profile::create(&dirs, "Review", None)?;
    let lock = root.join("selection.json");
    fs::write(&lock, json!({"format":1,"mode":"server","sources":sources}).to_string())?;
    let labels: Vec<_> = sources.iter().map(|s| s["label"].as_str().unwrap().to_owned()).collect();
    let result = preview(&dirs, &p.id, &lock, &labels);
    assert_eq!(profile::get(&dirs, &p.id)?, p);
    assert!(!dirs.library().exists());
    Ok(serde_json::to_value(result?)?)
}

#[test]
fn registry_declaration_is_selected_as_data_only_with_its_exact_provider() {
    let t = TempDir::new(&std::env::temp_dir(), "kiln-declaration").unwrap();
    let root = t.path();
    let market = package(root, MARKET, &[("Market.dll","provider")]);
    let mint = package(root, MINT, &[("Mint.dll","provider")]);
    let mut amber = package(root, AMBER, &[("registries/currencies.json", COINS)]);
    assert!(review(root, &[market.clone(), mint.clone(), amber.clone()]).is_err());
    let marker = json!({"kind":"declaration","provider":"mint"});
    amber["registryInput"] = marker.clone();
    let plan = review(root, &[market.clone(), mint.clone(), amber.clone()]).unwrap();
    assert_eq!(plan["selection"][0]["registryInput"], marker);
    assert!(plan["selection"][1].get("registryInput").is_none());
    assert!(review(root, &[market.clone(), amber.clone()]).is_err());
    amber["registryInput"]["provider"] = json!("market");
    assert!(review(root, &[market.clone(), mint.clone(), amber]).is_err());

    let drift = COINS.replace("\"rate\":4", "\"rate\":0");
    assert_ne!(drift, COINS);
    for (manifest, files) in [
        (AMBER.to_owned(), vec![("registries/currencies.json", drift.as_str())]),
        (AMBER.to_owned(), vec![("registries/currencies.json", COINS), ("Extra.dll", "code")]),
        (AMBER.to_owned(), vec![("registries/renamed.json", COINS)]),
        (AMBER.replace("\"gate\":1", "\"gate\":0"), vec![("registries/currencies.json", COINS)]),
        (AMBER.replace("\"gate\":1", "\"gate\":1,\"boot\":true"), vec![("registries/currencies.json", COINS)]),
    ] {
        let mut bad = package(root, &manifest, &files);
        bad["registryInput"] = marker.clone();
        assert!(review(root, &[market.clone(), mint.clone(), bad]).is_err(), "{manifest} {files:?}");
    }
}

#[test]
fn a_provider_only_update_rechecks_the_installed_cold_declaration() {
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-registry-upgrade").unwrap();
    let root = temp.path();
    let dirs = DataDirs::at(root.join("data"));
    let profile = new_workspace(&dirs.root, "Mint").unwrap();
    let lock = root.join("libraries.lock.json");
    let market = package(root, MARKET, &[("Market.dll", "provider")]);
    let mint = package(root, MINT, &[("Mint.dll", "provider")]);
    let mut amber = package(root, AMBER, &[("registries/currencies.json", COINS)]);
    amber["registryInput"] = json!({"kind":"declaration","provider":"mint"});
    let labels = ["amber", "market", "mint"].map(str::to_owned);
    fs::write(&lock, json!({"format":1,"mode":"server","sources":[market, mint, amber]}).to_string()).unwrap();
    let plan = preview(&dirs, &profile.id, &lock, &labels).unwrap();
    let saved = super::apply(&dirs, &profile.id, &lock, &labels, &plan.confirmation).unwrap();
    // The callable shape stays identical. Only the provider's required
    // registry bounds drift, which the installed pack cannot satisfy.
    let changed = MINT.replace("\"max\":\"1000\"", "\"max\":\"1001\"");
    assert_ne!(changed, MINT);
    let upgrade = package(root, &changed, &[("Mint.dll", "update")]);
    fs::write(&lock, json!({"format":1,"mode":"server","sources":[upgrade]}).to_string()).unwrap();
    let refused = preview(&dirs, &profile.id, &lock, &["mint".to_owned()]).unwrap_err();
    assert!(refused.message.contains("exact cold declaration"), "{refused:?}");
    let original = super::verify(&dirs, &profile.id, Mode::Server).unwrap();
    assert_eq!(original.generation, saved.generation);
    assert_eq!(original.order, saved.order);
}

#[test]
fn contributor_requires_explicit_code_review_and_a_named_edit() {
    let t = TempDir::new(&std::env::temp_dir(), "kiln-contributor").unwrap();
    let root = t.path();
    let mut prices = package(root, PRICES, &[("MarketPrices.dll","provider"), ("registries/prices.json", DECLARATION)]);
    let mut rates = package(root, RATES, &[("Rates.dll", "code"), ("Rates.pdb","symbols")]);
    assert!(review(root, &[prices.clone(), rates.clone()]).is_err());
    let marker = json!({"kind":"contributor","provider":"market"});
    rates["registryInput"] = marker.clone();
    let plan = review(root, &[rates.clone(), prices.clone()]).unwrap();
    assert_eq!(plan["selection"][1]["registryInput"], marker);
    assert!(review(root, std::slice::from_ref(&rates)).is_err());
    rates["registryInput"]["kind"] = json!("declaration");
    assert!(review(root, &[prices.clone(), rates]).is_err());
    for files in [vec![], vec![("Other.dll","code")], vec![("Rates.dll","code"), ("Other.dll","code")]] {
        let mut input = package(root, RATES, &files);
        input["registryInput"] = marker.clone();
        assert!(review(root, &[prices.clone(), input]).is_err());
    }
    prices["registryInput"] = marker;
    assert!(review(root, &[prices]).is_err());
}
