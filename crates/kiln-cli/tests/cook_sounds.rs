// SPDX-License-Identifier: MIT
//! Compare Kiln's pipe with the Python reference on random and extreme QOA slices.
use std::process::Command;

#[test]
fn independent_sound_check_matches_python() {
    let candidates = if cfg!(windows) { ["python.exe", "python3.exe"] } else { ["python3.14", "python3"] };
    let Some(python) = candidates.into_iter().find(|exe| {
        Command::new(exe).args(["-I", "-c", "import sys; sys.exit(sys.version_info < (3, 10))"]).output().is_ok_and(|o| o.status.success())
    }) else {
        eprintln!("skipped: the cook tools need Python 3.10 or newer");
        return;
    };
    let result = Command::new(python)
        .current_dir(env!("CARGO_MANIFEST_DIR"))
        .args(["-I", "-X", "utf8", "-m", "unittest", "discover", "-s", "../../tools/soundcook/tests", "-p", "test_sound_check.py"])
        .env("KILN_TEST_COOK_SOUNDS", env!("CARGO_BIN_EXE_kiln"))
        .env_remove("KILN_COOK_SOUNDS")
        .output()
        .unwrap();
    assert!(result.status.success(), "{}\n{}", String::from_utf8_lossy(&result.stdout), String::from_utf8_lossy(&result.stderr));
}
