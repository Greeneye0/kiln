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
                     ("XDG_STATE_HOME", "xdg/state"), ("TMPDIR", "tmp"), ("KILN_OUT", "out"), ("HOME", "home")] {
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
