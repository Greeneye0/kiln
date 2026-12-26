//! The real program's `--selftest` (no window, a temporary folder): it passes, and says which launcher this is. It starts
//! as every launcher does, so it also fails when `main` forgets to say its version or what it is (kiln_manage::buildinfo,
//! kiln_launcher_lib::program).

#[test]
fn the_program_passes_and_names_its_distribution() {
    let out = std::env::temp_dir().join(format!("kiln-program-selftest-{}.json", std::process::id()));
    let run = std::process::Command::new(env!("CARGO_BIN_EXE_kiln-launcher")).arg("--selftest").arg("--out").arg(&out).output().unwrap();
    let said = format!("{}{}", String::from_utf8_lossy(&run.stdout), String::from_utf8_lossy(&run.stderr));
    assert!(run.status.success(), "{:?}: {said}", run.status);
    let report: serde_json::Value = serde_json::from_slice(&std::fs::read(&out).unwrap()).unwrap();
    std::fs::remove_file(&out).unwrap();
    // these words are read by the release check and shown in a support report: they stay as they were
    let (distribution, marker, update) = if cfg!(feature = "self-update") {
        ("direct", "KILN-LAUNCHER-DISTRIBUTION:direct:self-update=1",
         "distribution direct; sources frostdev.io, GitHub (https); bundled as none (not a bundle)")
    } else {
        ("nexus", "KILN-LAUNCHER-DISTRIBUTION:nexus:self-update=0",
         "distribution nexus: no self-update in this build, new versions on https://www.nexusmods.com/enshrouded/mods/301; bundled as none (not a bundle)")
    };
    assert_eq!(report["distribution"], distribution);
    assert_eq!(report["buildMarker"], marker);
    let check = report["checks"].as_array().unwrap().iter().find(|c| c["name"] == "self_update").unwrap();
    assert_eq!(check["detail"], update);
    // both versions of the program, as it says them itself: Tauri's (this build's config names none: the crate's) and Kiln's
    let check = report["checks"].as_array().unwrap().iter().find(|c| c["name"] == "versions").unwrap();
    assert_eq!(check["detail"], format!("launcher {}, Kiln {}", env!("CARGO_PKG_VERSION"), report["kiln"].as_str().unwrap()));
}
