//! engines::register_loader: a registered loader takes its Library kind (its own test binary: the registry is
//! process-wide, and the detection tests expect no loader).

use kiln_manage::engines::{self, ImportCtx, Loader};
use kiln_manage::library::{self, DetectKind, Skipped};
use kiln_manage::paths::DataDirs;
use kiln_manage::pe::build_test_dll;
use kiln_manage::task::NoProgress;

fn record_skip(ctx: &mut ImportCtx) -> kiln_manage::Result<()> {
    ctx.report.skipped.push(Skipped { path: ctx.detected.path.clone(), reason: "handled by the test loader".into() });
    Ok(())
}

#[test]
fn a_registered_loader_takes_its_kind() {
    let t = std::env::temp_dir().join(format!("km-engines-loader-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&t);
    let d = t.join("greeneye-mod");
    std::fs::create_dir_all(&d).unwrap();
    std::fs::write(d.join("mod.json"), br#"{"id":"find","name":"Find","version":"1.0.0","dll":"find.dll"}"#).unwrap();
    std::fs::write(d.join("find.dll"), build_test_dll(&["GreeneyeModStart"], b"")).unwrap();
    let dirs = DataDirs::at(t.join("data"));
    // replaces the built-in importer (engine_mods) for this test binary
    assert_eq!(engines::register_loader(DetectKind::Greeneye, Loader { name: "test", import: record_skip }).map(|l| l.name), Some("kiln-greeneye"));
    assert!(DetectKind::Greeneye.importable());
    assert!(library::detect(&d).unwrap().reason.contains("Library importer: test"));
    let rep = library::import(&dirs, std::slice::from_ref(&d), &mut NoProgress).unwrap();
    assert_eq!(rep.skipped.iter().map(|s| s.reason.as_str()).collect::<Vec<_>>(), ["handled by the test loader"]);
    let _ = std::fs::remove_dir_all(&t);
}

#[test]
fn registry_is_safe_for_concurrent_registration_lookup_and_reentrant_import() {
    fn reentrant(_: &mut ImportCtx) -> kiln_manage::Result<()> {
        // The import callback must run after the registry's read lock has been released.
        engines::register_loader(DetectKind::Ember, Loader { name: "reentrant", import: record_skip });
        assert!(DetectKind::Ember.importable());
        Ok(())
    }
    std::thread::scope(|scope| {
        for _ in 0..8 {
            scope.spawn(|| {
                for _ in 0..100 {
                    engines::register_loader(DetectKind::Set, Loader { name: "thread-test", import: reentrant });
                    assert_eq!(engines::loader_for(DetectKind::Set).unwrap().name, "thread-test");
                }
            });
        }
    });
    let d = library::Detected { kind: DetectKind::Set, path: String::new(), id: None, version: None, name: None,
        reason: String::new(), items: vec![], asi_omit: vec![], engine: None, inventory: None };
    (engines::loader_for(DetectKind::Set).unwrap().import)(&mut ImportCtx {
        dirs: &DataDirs::at(std::env::temp_dir()), detected: &d, src: std::path::Path::new("."),
        from: &library::ImportSource { kind: "folder".into(), from: String::new(), packaged_for: None }, report: &mut Default::default(),
    }).unwrap();
}
