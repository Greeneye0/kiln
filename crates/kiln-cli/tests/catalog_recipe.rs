//! The catalog path summary must agree with status, including across extractor updates.
#![cfg(all(feature = "catalog", feature = "catalog-build"))]

use kiln_manage::catalog::{self, Catalog, RECIPE};
use serde_json::Value;
use std::{fs, process::Command};

#[test]
fn catalog_path_checks_the_recipe_and_requires_a_known_game() {
    let root = std::env::temp_dir().join(format!("kiln-cli-catalog-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let game = root.join("game");
    let dir = root.join("catalog");
    fs::create_dir_all(&game).unwrap();
    fs::create_dir_all(&dir).unwrap();
    let run = |cmd: &str| -> Value {
        let out = Command::new(env!("CARGO_BIN_EXE_kiln"))
            .env("KILN_DATA_DIR", &root)
            .env("KILN_CATALOG", &dir)
            .env("KILN_CATALOG_GAME", &game)
            .args(["--json", "catalog", cmd])
            .output().unwrap();
        assert!(out.status.success(), "{}", String::from_utf8_lossy(&out.stdout));
        serde_json::from_slice(&out.stdout).unwrap()
    };
    let mut cat = Catalog { kind: catalog::KIND.into(), format: catalog::FORMAT, ..Default::default() };
    cat.game.side = "client".into();
    cat.game.kfc_version = Some("4242".into());
    cat.recipe = Some(6); // the last recipe with arbitrary graph state choices
    let file = dir.join("client.json");
    catalog::write(&file, &cat).unwrap();
    assert!(run("path")["current"].is_null());

    let mut header = b"KFC4".to_vec();
    header.resize(0x10, 0);
    header.extend_from_slice(&8u32.to_le_bytes());
    header.extend_from_slice(&4u32.to_le_bytes());
    header.extend_from_slice(b"4242");
    fs::write(game.join("enshrouded.kfc"), header).unwrap();
    assert_eq!(run("status")["catalogs"][0]["current"], false);
    assert_eq!(run("path")["current"], false);
    cat.recipe = Some(RECIPE);
    catalog::write(&file, &cat).unwrap();
    assert_eq!(run("path")["current"], true);
    fs::write(dir.join("server.json"), b"unreadable").unwrap();
    assert!(run("path")["current"].is_null());
    fs::remove_dir_all(root).unwrap();
}
