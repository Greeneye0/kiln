// SPDX-License-Identifier: MIT
//! Exercise the real hidden entry point with Python's fixed and randomized meshes.
//! The ordinary Python suite also runs the failure cases without a built Kiln.
use std::process::Command;

#[test]
fn compiled_models_match_python() {
    let candidates = if cfg!(windows) { ["python.exe", "python3.exe"] } else { ["python3.14", "python3"] };
    let Some(python) = candidates.into_iter().find(|exe| {
        Command::new(exe).args(["-I", "-c", "from compression import zstd"]).output().is_ok_and(|o| o.status.success())
    }) else {
        eprintln!("skipped: making the game fixture needs Python with compression.zstd");
        return;
    };
    let result = Command::new(python)
        .current_dir(env!("CARGO_MANIFEST_DIR"))
        .args(["-I", "-X", "utf8", "-m", "unittest", "discover", "-s", "../../tools/modelcook/tests", "-p", "test_compiled_models.py"])
        .env("KILN_TEST_MODELS", env!("CARGO_BIN_EXE_kiln"))
        .env_remove("KILN_COOK_MODELS")
        .env("KILN_MODEL_CACHE", "0")
        .output()
        .unwrap();
    assert!(result.status.success(), "{}\n{}", String::from_utf8_lossy(&result.stdout), String::from_utf8_lossy(&result.stderr));
}
