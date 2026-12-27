//! `kiln cook` as it was before its body moved into kiln_manage::cook (0.2.0-dev.27): the exit codes, `--check`, the
//! `--json` shape, the sound blocks' step, the looks of the blocks, the lines and the stream each goes to. Made-up games
//! from tools/modelcook/tests/fakegame.py (nothing from the real game), the repository's cook tools through KILN_REPO.
//! Skipped when python3 cannot build the made-up game.
//!
//! `KILN_CLI_UNDER_TEST=<path to a kiln binary>` runs the same checks against another build (the proof that a build
//! from before the move answers alike).
use serde_json::{Value, json};
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

fn repo() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").canonicalize().unwrap()
}

fn kiln() -> Command {
    Command::new(std::env::var_os("KILN_CLI_UNDER_TEST").map(PathBuf::from).unwrap_or_else(|| PathBuf::from(env!("CARGO_BIN_EXE_kiln"))))
}

/// Every command gets scratch folders: the owner's Kiln data and settings are never resolved, and no game is found but
/// the one named.
fn scratch_env<'a>(cmd: &'a mut Command, root: &Path) -> &'a mut Command {
    for (k, sub) in [("KILN_DATA_DIR", "data"), ("XDG_DATA_HOME", "xdg/data"), ("XDG_CONFIG_HOME", "xdg/config"), ("XDG_CACHE_HOME", "xdg/cache"),
                     ("XDG_STATE_HOME", "xdg/state"), ("TMPDIR", "tmp"), ("KILN_OUT", "out"), ("HOME", "home"),
                     ("KILN_STEAM_ROOTS", "steam")] {
        let p = root.join(sub);
        std::fs::create_dir_all(&p).unwrap();
        cmd.env(k, p);
    }
    cmd.env("KILN_REPO", repo()).env("KILN_GAME", root.join("client"))
}

fn run(root: &Path, args: &[&str], dir: &Path) -> (i32, String, String) {
    let mut c = kiln();
    c.arg("cook").arg(dir).args(args);
    let o: Output = scratch_env(&mut c, root).output().unwrap();
    (o.status.code().unwrap_or(-1), String::from_utf8_lossy(&o.stdout).into_owned(), String::from_utf8_lossy(&o.stderr).into_owned())
}

fn json_of(stdout: &str) -> Value {
    serde_json::from_str(stdout.trim()).unwrap_or_else(|e| panic!("stdout is one JSON document ({e}): {stdout}"))
}

#[test]
fn kiln_cook_answers_as_it_did_before_the_move() {
    let root = std::env::temp_dir().join(format!("kiln-cook-cli-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let root = root.canonicalize().unwrap();
    let sword = root.join("mods/sword");
    let mut c = Command::new("python3");
    c.arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(root.join("client")).args(["--side", "client", "--mod"]).arg(&sword)
        .arg("--kiln-out").arg(root.join("out"));
    match scratch_env(&mut c, &root).output() {
        Ok(o) if o.status.success() => {}
        other => {
            eprintln!("skipped: the made-up game could not be built: {other:?}");
            let _ = std::fs::remove_dir_all(&root);
            return;
        }
    }
    let _ = std::fs::remove_file(sword.join("CMakeLists.txt"));
    std::fs::write(sword.join("kiln.mod.json"), r#"{ "id": "sword", "name": "Sword", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }"#).unwrap();
    let recipe = sword.join("assets/cook.json");
    let r = recipe.display().to_string();

    // a folder without anything to cook: said, exit 0; --json: ok and no recipes
    let plain = root.join("mods/plain");
    std::fs::create_dir_all(&plain).unwrap();
    std::fs::write(plain.join("kiln.mod.json"), r#"{ "id": "plain", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    let (code, out, _) = run(&root, &[], &plain);
    assert_eq!((code, out.trim()), (0, "no cook recipes (*/cook.json) in this project"));
    let (code, out, err) = run(&root, &["--json"], &plain);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [] })));
    assert_eq!(err.trim(), "no cook recipes (*/cook.json) in this project");
    // blocks with no looks in them: the looks' probe says so, exit 0
    std::fs::create_dir_all(plain.join("blocks")).unwrap();
    std::fs::write(plain.join("blocks/items.json"), r#"{ "format": 1, "items": {} }"#).unwrap();
    let (code, out, _) = run(&root, &[], &plain);
    assert_eq!((code, out.trim()), (0, "no cook recipes (*/cook.json) in this project, and no looks with files in blocks/*.json"));

    // --check before the first cook: exit 1, the recipe "cook needed"; --json: needed true, no ok/cooked keys
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()));
    let (code, out, _) = run(&root, &["--check", "--json"], &sword);
    assert_eq!((code, json_of(&out)), (1, json!({ "ok": false, "recipes": [{ "recipe": r, "tool": "modelcook", "needed": true }] })));

    // the cook: what Kiln says and each line of the tools on stdout, exit 0; nothing in the game folder but what the
    // tools read (a run by hand writes no receipt; this game has no kiln folder)
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    assert!(out.starts_with(&format!("kiln: cooking {r} (modelcook)\n")), "{out}");
    assert!(out.contains("ok: ") && out.contains(" file(s), report "), "{out}");
    assert!(sword.join("assets/cooked/cook-report.json").is_file());
    // again: up to date, said; --json: ok true, cooked false
    let (code, out, _) = run(&root, &[], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));
    let (code, out, _) = run(&root, &["--json"], &sword);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "modelcook", "ok": true, "cooked": false }] })));
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));

    // a cook that fails: exit 1; the tool's error goes to stderr as it did, Kiln's line to stdout; --json: stdout is the
    // result alone (ok false, cooked true), every line on stderr
    let broken = root.join("mods/broken");
    kiln_manage::util::copy_tree(&sword, &broken).unwrap();
    std::fs::remove_dir_all(broken.join("assets/cooked")).unwrap();
    std::fs::remove_file(broken.join("assets/src/sword.gltf")).unwrap();
    let br = broken.join("assets/cook.json").display().to_string();
    let (code, out, err) = run(&root, &[], &broken);
    assert_eq!(code, 1, "{out}{err}");
    assert!(out.starts_with(&format!("kiln: cooking {br} (modelcook)\n")), "{out}");
    assert!(err.contains("sword.gltf") && !out.contains("sword.gltf"), "the tool's error on stderr: {err} / {out}");
    let (code, out, err) = run(&root, &["--json"], &broken);
    assert_eq!((code, json_of(&out)), (1, json!({ "ok": false, "recipes": [{ "recipe": br, "tool": "modelcook", "ok": false, "cooked": true }] })));
    assert!(err.contains(&format!("kiln: cooking {br} (modelcook)")) && err.contains("sword.gltf"), "{err}");

    // a recipe of a tool there is none of: exit 1 with the error, nothing cooked
    std::fs::write(broken.join("assets/cook.json"), r#"{ "format": 1, "tool": "nonsense", "out": "cooked", "steps": [] }"#).unwrap();
    let (code, out, err) = run(&root, &[], &broken);
    assert_eq!(code, 1, "{out}{err}");
    assert!(err.trim().starts_with(&format!("kiln: {br}: no cook tool 'nonsense' in ")), "{err}");
    let (code, out, _) = run(&root, &["--json"], &broken);
    let v = json_of(&out);
    assert_eq!((code, &v["ok"], &v["error"]["code"]), (1, &json!(false), &json!("tool_missing")), "{v}");

    // the sound blocks' step comes first: a check says the recipe is behind the blocks (exit 1); the cook writes their
    // steps into assets/cook.json and says so
    let sounds = root.join("mods/sounds");
    std::fs::create_dir_all(sounds.join("blocks")).unwrap();
    std::fs::create_dir_all(sounds.join("audio")).unwrap();
    std::fs::write(sounds.join("audio/a.wav"), b"RIFF").unwrap();
    std::fs::write(sounds.join("kiln.mod.json"), r#"{ "id": "sounds", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    std::fs::write(sounds.join("blocks/s.json"), r#"{ "format": 1, "sounds": { "hum": { "clips": ["audio/a.wav"] } } }"#).unwrap();
    let (code, out, _) = run(&root, &["--check"], &sounds);
    assert_eq!(code, 1, "{out}");
    assert!(out.lines().next().is_some_and(|l| l.starts_with("kiln: ") && l.contains("behind the blocks (1 sound block(s))")), "{out}");
    let (_, out, err) = run(&root, &[], &sounds);
    assert!(out.lines().next().is_some_and(|l| l.starts_with("kiln: ") && l.contains("written, 1 sound block(s): hum")), "{out}{err}");
    assert!(sounds.join("assets/cook.json").is_file());
    let (_, out, _) = run(&root, &["--check"], &sounds);
    assert!(out.lines().next().is_some_and(|l| l.contains("up to date (1 sound block(s))")), "{out}");
    let _ = std::fs::remove_dir_all(&root);
}

/// `kiln build`'s cook before the build: silent when nothing is to cook, the tools' lines when it cooks, a warning (and
/// the build goes on) for a recipe whose tool or game is missing. The build itself fails here on purpose (no dotnet on
/// the PATH these commands get): only what the cook said before it is looked at.
#[test]
fn kiln_builds_cook_answers_as_it_did_before_the_move() {
    let root = std::env::temp_dir().join(format!("kiln-build-cook-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(root.join("bin")).unwrap();
    let root = root.canonicalize().unwrap();
    let python = std::env::split_paths(&std::env::var_os("PATH").unwrap_or_default()).map(|d| d.join("python3")).find(|p| p.is_file());
    let Some(python) = python else {
        eprintln!("skipped: no python3");
        return;
    };
    #[cfg(unix)]
    std::os::unix::fs::symlink(&python, root.join("bin/python3")).unwrap();
    let sword = root.join("mods/sword");
    let mut c = Command::new(&python);
    c.arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(root.join("client")).args(["--side", "client", "--mod"]).arg(&sword)
        .arg("--kiln-out").arg(root.join("out"));
    match scratch_env(&mut c, &root).output() {
        Ok(o) if o.status.success() => {}
        other => {
            eprintln!("skipped: the made-up game could not be built: {other:?}");
            let _ = std::fs::remove_dir_all(&root);
            return;
        }
    }
    let _ = std::fs::remove_file(sword.join("CMakeLists.txt"));
    std::fs::write(sword.join("kiln.mod.json"), r#"{ "id": "sword", "name": "Sword", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }"#).unwrap();
    std::fs::write(sword.join("Sword.csproj"), "<Project Sdk=\"Kiln.Sdk\"></Project>\n").unwrap();
    let r = sword.join("assets/cook.json").display().to_string();
    let build = |game: bool| {
        let mut c = kiln();
        c.arg("build").arg(&sword);
        scratch_env(&mut c, &root).env("PATH", root.join("bin"));
        if !game {
            c.env_remove("KILN_GAME");
        }
        let o = c.output().unwrap();
        (o.status.code().unwrap_or(-1), String::from_utf8_lossy(&o.stdout).into_owned(), String::from_utf8_lossy(&o.stderr).into_owned())
    };
    // no game found: a warning, nothing cooked, and the build goes on (to dotnet, which is not there)
    let (code, out, err) = build(false);
    assert_eq!(code, 1, "{out}{err}");
    assert_eq!(out.trim(), format!("kiln: warning: {r}: the cook reads your installed game; none found (--game or KILN_GAME)"), "{err}");
    assert!(err.contains("dotnet"), "{err}");
    // the cook runs: Kiln's line and the tools' lines, then the build
    let (_, out, err) = build(true);
    assert!(out.starts_with(&format!("kiln: cooking {r} (modelcook)\n")) && out.contains(" file(s), report "), "{out}{err}");
    assert!(err.contains("dotnet"), "{err}");
    // up to date: not a word from the cook
    let (_, out, err) = build(true);
    assert_eq!(out, "", "{err}");
    // a recipe of a tool there is none of: a warning, and the build goes on
    std::fs::write(sword.join("assets/cook.json"), r#"{ "format": 1, "tool": "nonsense", "out": "cooked", "steps": [] }"#).unwrap();
    let (_, out, err) = build(true);
    assert!(out.trim().starts_with(&format!("kiln: warning: {r}: no cook tool 'nonsense' in ")), "{out}{err}");
    assert!(err.contains("dotnet"), "{err}");
    let _ = std::fs::remove_dir_all(&root);
}

/// Files cooked before receipts existed (a cook of Kiln 0.2.0-dev.26, or a tool run by hand) pass the recipe's own
/// check, but no receipt of the game lists them: plain `kiln cook` cooks the recipe again and the receipts are there
/// afterwards, so the game loads its files (the recovery the release notes give a server's operator). `--check` says so.
#[test]
fn kiln_cook_cooks_again_what_no_receipt_of_the_game_lists() {
    let root = std::env::temp_dir().join(format!("kiln-cook-receipt-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let root = root.canonicalize().unwrap();
    let sword = root.join("mods/sword");
    let mut c = Command::new("python3");
    c.arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(root.join("client")).args(["--side", "client", "--mod"]).arg(&sword)
        .arg("--kiln-out").arg(root.join("out"));
    match scratch_env(&mut c, &root).output() {
        Ok(o) if o.status.success() => {}
        other => {
            eprintln!("skipped: the made-up game could not be built: {other:?}");
            let _ = std::fs::remove_dir_all(&root);
            return;
        }
    }
    let _ = std::fs::remove_file(sword.join("CMakeLists.txt"));
    std::fs::write(sword.join("kiln.mod.json"), r#"{ "id": "sword", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    std::fs::create_dir_all(root.join("client/kiln")).unwrap();
    let recipe = sword.join("assets/cook.json");
    let r = recipe.display().to_string();
    // cooked by hand: the tool, without Kiln asking for a receipt
    let mut by_hand = Command::new("python3");
    by_hand.arg("-I").arg(repo().join("tools/modelcook/modelcook.py")).arg("--game").arg(root.join("client")).arg("recipe").arg(&recipe).arg("--update-manifest");
    let o = scratch_env(&mut by_hand, &root).env_remove("KILN_COOK_RECEIPT").output().unwrap();
    assert!(o.status.success(), "{}", String::from_utf8_lossy(&o.stderr));
    let receipts = root.join("client/kiln/state/cook-receipts");
    assert!(!receipts.exists(), "a tool run by hand writes no receipt");
    let made = std::fs::read(sword.join("assets/cooked/a.bin")).unwrap();
    // the check: needed (no receipt of this game), exit 1
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()));
    // plain kiln cook: cooked again, and the receipts are written
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    assert!(out.starts_with(&format!("kiln: {r}: no receipt of this game lists its files: cooked again, so the game loads them\nkiln: cooking {r} (modelcook)\n")), "{out}");
    let listed: Vec<Value> = std::fs::read_dir(&receipts).unwrap().flatten().map(|f| serde_json::from_slice(&std::fs::read(f.path()).unwrap()).unwrap()).collect();
    assert!(listed.iter().any(|x| x["files"].get("cooked/a.bin").is_some()), "{listed:?}");
    assert_eq!(std::fs::read(sword.join("assets/cooked/a.bin")).unwrap(), made, "the same bytes, now with their receipt");
    // and now it is up to date
    let (code, out, _) = run(&root, &[], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));
    let _ = std::fs::remove_dir_all(&root);
}
/// When a recipe's top tool has no steps of its own (empty steps, or every step belongs to a dispatched tool), a
/// second plain `kiln cook` does nothing — even when the target game has `kiln/` and checks receipts. A changed file,
/// option, tool, missing receipt or newer Kiln floor still cooks.
#[test]
fn kiln_cook_skips_second_cook_when_top_tool_has_no_steps() {
    let root = std::env::temp_dir().join(format!("kiln-cook-nosteps-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let root = root.canonicalize().unwrap();
    let mod_dir = root.join("mods/dispatched");
    let mut c = Command::new("python3");
    c.arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(root.join("client")).args(["--side", "client", "--mod"]).arg(&mod_dir)
        .arg("--kiln-out").arg(root.join("out"));
    match scratch_env(&mut c, &root).output() {
        Ok(o) if o.status.success() => {}
        other => {
            eprintln!("skipped: the made-up game could not be built: {other:?}");
            let _ = std::fs::remove_dir_all(&root);
            return;
        }
    }
    let _ = std::fs::remove_file(mod_dir.join("CMakeLists.txt"));
    std::fs::write(mod_dir.join("kiln.mod.json"), r#"{ "id": "dispatched", "name": "Dispatched", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    std::fs::create_dir_all(root.join("client/kiln")).unwrap();
    let recipe = mod_dir.join("assets/cook.json");
    let r = recipe.display().to_string();

    // 1. Top tool is animcook (0 own steps); its single step belongs to modelcook.
    let base_doc = serde_json::from_str::<Value>(&std::fs::read_to_string(&recipe).unwrap()).unwrap();
    let model_step = base_doc["steps"][0].clone();
    let mut anim_top = json!({
        "format": 1, "tool": "animcook", "out": "cooked",
        "inputs": { "model": base_doc["inputs"]["model"] },
        "steps": [ json!({ "tool": "modelcook", "op": "model", "gltf": model_step["gltf"], "base": "model", "guid": "@model", "mode": "override", "stem": "a" }) ]
    });
    std::fs::write(&recipe, serde_json::to_string_pretty(&anim_top).unwrap()).unwrap();

    let (code, out, err) = run(&root, &[], &mod_dir);
    assert_eq!(code, 0, "first cook failed: {out}{err}");
    assert!(mod_dir.join("assets/cooked/cook-report.modelcook.json").is_file(), "{out}");
    assert!(!mod_dir.join("assets/cooked/cook-report.json").exists(), "top tool has no own steps");

    // Second plain kiln cook and --check must do nothing.
    let (code, out, err) = run(&root, &["--check"], &mod_dir);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()), "{err}");
    let (code, out, err) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "animcook", "ok": true, "cooked": false }] })), "{err}");

    // Changed source file still cooks.
    let sword_gltf = mod_dir.join("assets/src/sword.gltf");
    let mut gltf_text = std::fs::read_to_string(&sword_gltf).unwrap();
    gltf_text.push(' ');
    std::fs::write(&sword_gltf, gltf_text).unwrap();
    let (code, out, _) = run(&root, &["--check"], &mod_dir);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()));
    let (code, out, err) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "animcook", "ok": true, "cooked": true }] })), "{err}");
    let (code, out, _) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "animcook", "ok": true, "cooked": false }] })));

    // Changed option in the recipe still cooks.
    anim_top["steps"][0]["globalScale"] = json!(1.0);
    std::fs::write(&recipe, serde_json::to_string_pretty(&anim_top).unwrap()).unwrap();
    let (code, out, _) = run(&root, &["--check"], &mod_dir);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()));
    let (code, out, err) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "animcook", "ok": true, "cooked": true }] })), "{err}");

    // Missing receipt for the dispatched tool still cooks.
    let receipts = root.join("client/kiln/state/cook-receipts");
    std::fs::remove_dir_all(&receipts).unwrap();
    let (code, out, _) = run(&root, &["--check"], &mod_dir);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()));
    let (code, out, err) = run(&root, &[], &mod_dir);
    assert_eq!(code, 0, "{out}{err}");
    assert!(out.contains("no receipt of this game lists its files"), "{out}");
    let (code, out, _) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "animcook", "ok": true, "cooked": false }] })));

    // Changed Kiln (mod requires >=0.2.0-dev.33.28, receipt claims an older Kiln) still cooks once, then stays current.
    std::fs::write(mod_dir.join("kiln.mod.json"), r#"{ "id": "dispatched", "name": "Dispatched", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "dependencies": { "kiln": ">=0.2.0-dev.33.28" } }"#).unwrap();
    for entry in std::fs::read_dir(&receipts).unwrap().flatten() {
        let mut rec: Value = serde_json::from_slice(&std::fs::read(entry.path()).unwrap()).unwrap();
        rec["kiln"] = json!("0.2.0-dev.33.27");
        std::fs::write(entry.path(), serde_json::to_string_pretty(&rec).unwrap()).unwrap();
    }
    let (code, out, _) = run(&root, &["--check"], &mod_dir);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()));
    let (code, out, err) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "animcook", "ok": true, "cooked": true }] })), "{err}");
    let (code, out, _) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "animcook", "ok": true, "cooked": false }] })));

    // Changed tool in the recipe (switching top tool from animcook to modelcook with animcook step) still cooks.
    let model_top = json!({
        "format": 1, "tool": "modelcook", "out": "cooked",
        "steps": [ { "tool": "animcook", "op": "skeleton", "name": "g", "gltf": "src/golem.glb" } ]
    });
    std::fs::write(&recipe, serde_json::to_string_pretty(&model_top).unwrap()).unwrap();
    let (code, out, _) = run(&root, &["--check"], &mod_dir);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()));
    let (code, out, err) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "modelcook", "ok": true, "cooked": true }] })), "{err}");
    let (code, out, _) = run(&root, &["--json"], &mod_dir);
    assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": r, "tool": "modelcook", "ok": true, "cooked": false }] })));

    // 2. Empty recipe (no steps for any tool): neither first nor second plain cook runs a cook.
    let empty = root.join("mods/empty");
    std::fs::create_dir_all(empty.join("assets")).unwrap();
    std::fs::write(empty.join("kiln.mod.json"), r#"{ "id": "empty", "name": "Empty", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    let empty_recipe = empty.join("assets/cook.json");
    let er = empty_recipe.display().to_string();
    std::fs::write(&empty_recipe, r#"{ "format": 1, "tool": "modelcook", "out": "cooked", "steps": [] }"#).unwrap();
    for _ in 0..2 {
        let (code, out, err) = run(&root, &["--check"], &empty);
        assert_eq!((code, out.trim()), (0, format!("{er}: up to date").as_str()), "{err}");
        let (code, out, err) = run(&root, &["--json"], &empty);
        assert_eq!((code, json_of(&out)), (0, json!({ "ok": true, "recipes": [{ "recipe": er, "tool": "modelcook", "ok": true, "cooked": false }] })), "{err}");
    }
    let _ = std::fs::remove_dir_all(&root);
}

/// Regression checks for `kiln cook`'s up-to-date decision: when anything a cook depends on changed or cannot be
/// verified, `kiln cook` must cook instead of silently shipping stale outputs.
#[test]
fn kiln_cook_never_skips_when_dependencies_or_state_change() {
    let root = std::env::temp_dir().join(format!("kiln-cook-nodoubt-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let root = root.canonicalize().unwrap();
    let sword = root.join("mods/sword");
    let mut c = Command::new("python3");
    c.arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(root.join("client")).args(["--side", "client", "--mod"]).arg(&sword)
        .arg("--kiln-out").arg(root.join("out"));
    match scratch_env(&mut c, &root).output() {
        Ok(o) if o.status.success() => {}
        other => {
            eprintln!("skipped: the made-up game could not be built: {other:?}");
            let _ = std::fs::remove_dir_all(&root);
            return;
        }
    }
    let _ = std::fs::remove_file(sword.join("CMakeLists.txt"));
    std::fs::write(sword.join("kiln.mod.json"), r#"{ "id": "sword", "name": "Sword", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    std::fs::create_dir_all(root.join("client/kiln")).unwrap();
    let recipe = sword.join("assets/cook.json");
    let r = recipe.display().to_string();

    // Baseline cook + second cook is up to date.
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));

    // 1. Source edited with the exact same byte length and mtime still cooks.
    let gltf = sword.join("assets/src/sword.gltf");
    let orig_mtime = std::fs::metadata(&gltf).unwrap().modified().unwrap();
    let orig_text = std::fs::read_to_string(&gltf).unwrap();
    let edited = if orig_text.contains("\"name\": \"") {
        orig_text.replacen("\"name\": \"", "\"name\": \"X", 1).replacen("X", "", 0)
    } else {
        orig_text.replacen("\"2.0\"", "\"2.1\"", 1)
    };
    let mut edited_bytes = orig_text.as_bytes().to_vec();
    let pos = orig_text.find("2.0").expect("glTF asset version 2.0");
    edited_bytes[pos + 2] = b'1';
    let _ = edited;
    assert_eq!(edited_bytes.len(), orig_text.len());
    assert_ne!(edited_bytes, orig_text.as_bytes());
    std::fs::write(&gltf, &edited_bytes).unwrap();
    std::fs::OpenOptions::new().write(true).open(&gltf).unwrap().set_modified(orig_mtime).unwrap();
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()), "same-size same-mtime source edit must cook");
    // Restore original gltf and recook cleanly.
    std::fs::write(&gltf, &orig_text).unwrap();
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");

    // 2. Deleted output file still cooks.
    std::fs::remove_file(sword.join("assets/cooked/a.bin")).unwrap();
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()), "deleted output must cook");
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");

    // 3. Another Kiln version (even when kiln.mod.json has no dependencies.kiln, and the receipt file hashes are intact) still cooks.
    let report_path = sword.join("assets/cooked/cook-report.json");
    let mut rep_doc: Value = serde_json::from_slice(&std::fs::read(&report_path).unwrap()).unwrap();
    rep_doc["kiln"] = json!("0.2.0-dev.33.27");
    let new_rep_bytes = serde_json::to_vec_pretty(&rep_doc).unwrap();
    std::fs::write(&report_path, &new_rep_bytes).unwrap();
    let new_rep_sha = kiln_manage::hash::sha256_hex(&new_rep_bytes);
    let receipts = root.join("client/kiln/state/cook-receipts");
    for entry in std::fs::read_dir(&receipts).unwrap().flatten() {
        let mut rec: Value = serde_json::from_slice(&std::fs::read(entry.path()).unwrap()).unwrap();
        rec["kiln"] = json!("0.2.0-dev.33.27");
        if rec["files"].get("cooked/cook-report.json").is_some() {
            rec["files"]["cooked/cook-report.json"] = json!(new_rep_sha);
        }
        std::fs::write(entry.path(), serde_json::to_string_pretty(&rec).unwrap()).unwrap();
    }
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()), "another Kiln version must cook even without dependencies.kiln");
    // without a game (a mod's build server) the tool's own check decides: the files that came with the mod stay as they are
    let cooked = std::fs::read(sword.join("assets/cooked/a.bin")).unwrap();
    for (args, said) in [(&["--check"][..], format!("{r}: up to date")), (&[][..], format!("{r}: up to date"))] {
        let mut c = kiln();
        c.arg("cook").arg(&sword).args(args);
        let o = scratch_env(&mut c, &root).env_remove("KILN_GAME").output().unwrap();
        assert_eq!((o.status.code(), String::from_utf8_lossy(&o.stdout).trim()), (Some(0), said.as_str()), "{}", String::from_utf8_lossy(&o.stderr));
    }
    assert_eq!(std::fs::read(sword.join("assets/cooked/a.bin")).unwrap(), cooked);
    assert_eq!(std::fs::read(&report_path).unwrap(), new_rep_bytes);
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    assert!(out.contains("cooked by another Kiln or tool version"), "{out}");
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));

    // 4. Deleted assets/cooked/npc-bodies.v1.json when an npc-bodies receipt exists must cook.
    let npc_path = sword.join("assets/cooked/npc-bodies.v1.json");
    std::fs::write(&npc_path, br#"{"format":1,"bodies":{},"entries":[]}"#).unwrap();
    let npc_sha = kiln_manage::hash::sha256_hex(br#"{"format":1,"bodies":{},"entries":[]}"#);
    std::fs::write(receipts.join("npc-bodies-test.json"), serde_json::to_vec(&json!({
        "format": 1, "tool": "npc-bodies", "mod": sword, "recipe": "assets/cook.json",
        "files": { "cooked/npc-bodies.v1.json": npc_sha }
    })).unwrap()).unwrap();
    std::fs::remove_file(&npc_path).unwrap();
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()), "deleted npc-bodies.v1.json must cook");
    std::fs::remove_file(receipts.join("npc-bodies-test.json")).unwrap();

    // 5. Newly added assets/physics.json (absent during cook 1) must trigger cook.
    let physics = sword.join("assets/physics.json");
    std::fs::write(&physics, r#"{ "format": 1, "models": {} }"#).unwrap();
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()), "newly added assets/physics.json must cook");
    std::fs::remove_file(&physics).unwrap();

    // 6. Mod with its own steps reading a source outside the mod dir and lacking a receipt must NOT be skipped.
    let ext_mod = root.join("mods/extmod");
    kiln_manage::util::copy_tree(&sword, &ext_mod).unwrap();
    let shared_dir = root.join("shared-art");
    std::fs::create_dir_all(&shared_dir).unwrap();
    std::fs::copy(ext_mod.join("assets/src/sword.gltf"), shared_dir.join("sword.gltf")).unwrap();
    let ext_recipe = ext_mod.join("assets/cook.json");
    let mut ext_doc: Value = serde_json::from_str(&std::fs::read_to_string(&ext_recipe).unwrap()).unwrap();
    for st in ext_doc["steps"].as_array_mut().unwrap() {
        if st.get("gltf").and_then(Value::as_str) == Some("src/sword.gltf") {
            st["gltf"] = json!("../../../shared-art/sword.gltf");
        }
    }
    std::fs::write(&ext_recipe, serde_json::to_string_pretty(&ext_doc).unwrap()).unwrap();
    std::fs::remove_dir_all(ext_mod.join("assets/cooked")).unwrap();
    // Cook by hand (no receipt written). The recipe's relative source uses "..",
    // which Windows won't resolve under the verbatim prefix from canonicalize().
    let mut by_hand = Command::new("python3");
    by_hand.arg("-I").arg(repo().join("tools/modelcook/modelcook.py")).arg("--game").arg(root.join("client"))
        .arg("recipe").arg(kiln_manage::winpath::plain(ext_recipe.clone())).arg("--update-manifest");
    let o = scratch_env(&mut by_hand, &root).env_remove("KILN_COOK_RECEIPT").output().unwrap();
    assert!(o.status.success(), "{}", String::from_utf8_lossy(&o.stderr));
    let (code, out, _) = run(&root, &["--check"], &ext_mod);
    assert_eq!((code, out.trim()), (1, format!("{}: cook needed", ext_recipe.display()).as_str()),
        "external source without receipt must cook, never drop tool from active reports");

    // 7. Corrupt JSON in a candidate cook-report.<tool>.json forces a cook when in doubt.
    let corrupt_mod = root.join("mods/corrupt");
    std::fs::create_dir_all(corrupt_mod.join("assets/cooked")).unwrap();
    std::fs::write(corrupt_mod.join("kiln.mod.json"), r#"{ "id": "corrupt", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    let cr = corrupt_mod.join("assets/cook.json");
    std::fs::write(&cr, r#"{ "format": 1, "tool": "animcook", "out": "cooked", "steps": [] }"#).unwrap();
    std::fs::write(corrupt_mod.join("assets/cooked/cook-report.modelcook.json"), b"{ not json").unwrap();
    let (code, out, _) = run(&root, &["--check"], &corrupt_mod);
    assert_eq!((code, out.trim()), (1, format!("{}: cook needed", cr.display()).as_str()), "corrupt cook report must force cook");

    // 8. Changed tool code in the tools checkout (same VERSION) invalidates up-to-date check.
    let tools_copy = root.join("tools-checkout");
    std::fs::create_dir_all(tools_copy.join("tools")).unwrap();
    std::fs::copy(repo().join("VERSION"), tools_copy.join("VERSION")).unwrap();
    std::fs::create_dir_all(tools_copy.join("agent/skills/kiln-modding/references")).unwrap();
    std::fs::copy(repo().join("agent/skills/kiln-modding/references/versions.md"),
        tools_copy.join("agent/skills/kiln-modding/references/versions.md")).unwrap();
    for dir in ["kfc", "modelcook", "animcook", "soundcook", "impact"] {
        kiln_manage::util::copy_tree(&repo().join("tools").join(dir), &tools_copy.join("tools").join(dir)).unwrap();
    }
    let run_with_repo = |args: &[&str], dir: &Path| -> (i32, String, String) {
        let mut cmd = kiln();
        cmd.arg("cook").arg(dir).args(args);
        scratch_env(&mut cmd, &root).env("KILN_REPO", &tools_copy);
        let o = cmd.output().unwrap();
        (o.status.code().unwrap_or(-1), String::from_utf8_lossy(&o.stdout).into_owned(), String::from_utf8_lossy(&o.stderr).into_owned())
    };
    let (code, out, err) = run_with_repo(&[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    let (code, out, _) = run_with_repo(&["--check"], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));
    let steps_py = tools_copy.join("tools/modelcook/cook/steps.py");
    let mut py_src = std::fs::read_to_string(&steps_py).unwrap();
    py_src.push_str("\n# tool change check\n");
    std::fs::write(&steps_py, py_src).unwrap();
    let (code, out, _) = run_with_repo(&["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()), "changed tool code must trigger cook");
    let (code, out, err) = run_with_repo(&[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    let (code, out, _) = run_with_repo(&["--check"], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));

    // 9. `kiln cook --force` reports per-model cache hits, and `--no-cache` disables the cache.
    let (code, out, err) = run(&root, &["--force"], &sword);
    assert_eq!(code, 0, "{out}{err}");
    let (code, out, err) = run(&root, &["--force"], &sword);
    assert_eq!(code, 0, "{out}{err}");
    assert!(out.contains("from cache"), "warm kiln cook --force must report cache reuse: {out}");
    let (code, out, err) = run(&root, &["--force", "--no-cache"], &sword);
    assert_eq!(code, 0, "{out}{err}");
    assert!(!out.contains("from cache"), "--no-cache must disable model cache: {out}");

    let _ = std::fs::remove_dir_all(&root);
}

/// 33.31: a cook that was owed and skipped. A new assets/physics.json changes no file the last cook recorded, so the
/// tool's own `--check`, which `kiln cook` asks, said "up to date"; and a second cook after it must be up to date again.
#[test]
fn kiln_cook_cooks_again_after_a_new_physics_json() {
    let root = std::env::temp_dir().join(format!("kiln-cook-physics-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let root = root.canonicalize().unwrap();
    let sword = root.join("mods/sword");
    let mut c = Command::new("python3");
    c.arg(repo().join("tools/modelcook/tests/fakegame.py")).arg(root.join("client")).args(["--side", "client", "--mod"]).arg(&sword)
        .arg("--kiln-out").arg(root.join("out"));
    match scratch_env(&mut c, &root).output() {
        Ok(o) if o.status.success() => {}
        other => {
            eprintln!("skipped: the made-up game could not be built: {other:?}");
            let _ = std::fs::remove_dir_all(&root);
            return;
        }
    }
    let _ = std::fs::remove_file(sword.join("CMakeLists.txt"));
    std::fs::write(sword.join("kiln.mod.json"), r#"{ "id": "sword", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll" }"#).unwrap();
    std::fs::create_dir_all(root.join("client/kiln")).unwrap();
    let r = sword.join("assets/cook.json").display().to_string();
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()));

    std::fs::write(sword.join("assets/physics.json"), r#"{ "format": 1, "models": {} }"#).unwrap();
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (1, format!("{r}: cook needed").as_str()), "a new assets/physics.json");
    let (code, out, err) = run(&root, &[], &sword);
    assert_eq!(code, 0, "{out}{err}");
    let (code, out, _) = run(&root, &["--check"], &sword);
    assert_eq!((code, out.trim()), (0, format!("{r}: up to date").as_str()), "cooked once, then up to date");
    let _ = std::fs::remove_dir_all(&root);
}
