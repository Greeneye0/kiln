// SPDX-License-Identifier: MIT
use super::*;
use serde_json::json;
use std::io::Write;

#[path = "library_install_selection_tests.rs"]
mod selection;
#[cfg(feature = "zip")]
#[path = "library_install_registry_tests.rs"]
mod registry;

// Only storage and interruption tests use placeholders for the images. The packaged
// CLI tests require the real companion even when every public declaration matches.
fn storage_only(_: &DataDirs, _: &Profile, _: Mode, _: &[String], _: Option<&Prepared>) -> Result<()> { Ok(()) }

fn apply(dirs: &DataDirs, id: &str, lock: &Path, labels: &[String], confirmation: &str) -> Result<Receipt> {
    apply_at(dirs, id, lock, labels, confirmation, storage_only, |_| {})
}

fn verify(dirs: &DataDirs, id: &str, mode: Mode) -> Result<Receipt> {
    verify_with(dirs, id, mode, storage_only)
}

const PROFILE: &str = "KILN_OFFLINE_CHILD_PROFILE";
const SOURCES: [&str; 2] = ["market", "shop"];
fn labels() -> Vec<String> { SOURCES.map(str::to_string).to_vec() }

fn archive(root: &Path, epoch: u8) -> PathBuf {
    let mut sources = Vec::new();
    for (id, manifest) in SOURCES.into_iter().zip([
        include_str!("../../../schema/fixtures/libraries/market.json"),
        include_str!("../../../schema/fixtures/libraries/shop.json"),
    ]) {
        let m = manifest::parse_kiln(manifest).unwrap();
        let file = format!("{id}-{epoch}.kiln");
        let path = root.join(&file);
        let mut zip = zip::ZipWriter::new(fs::File::create(&path).unwrap());
        for (name, bytes) in [("kiln.mod.json", manifest.as_bytes()), (m.entry_assembly.as_str(), &[epoch][..])] {
            zip.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            zip.write_all(bytes).unwrap();
        }
        zip.finish().unwrap();
        sources.push(json!({"origin":"file", "label": id, "id": id, "version": m.version,
            "path": file, "sha256": hash::sha256_file(&path).unwrap().0}));
    }
    let path = root.join(format!("review-{epoch}.json"));
    fs::write(&path, json!({"format":1,"mode":"server","sources":sources}).to_string()).unwrap();
    path
}

#[test]
fn review_checks_the_whole_selection_on_the_data_drive() {
    let root = TempDir::new(&std::env::temp_dir(), "review-space").unwrap();
    let dirs = DataDirs::at(root.path().join("data"));
    let id = profile::create(&dirs, "Locked", None).unwrap().id;
    let lock = archive(root.path(), 1);
    let bytes: u64 = SOURCES.iter().map(|name| fs::metadata(root.path().join(format!("{name}-1.kiln"))).unwrap().len()).sum();
    crate::fetch::with_free_space_for_tests(Some(1), || {
        let e = preview(&dirs, &id, &lock, &labels()).unwrap_err();
        assert!(e.detail.unwrap()["neededBytes"].as_u64().unwrap() >= crate::data_folder::needed_bytes(bytes, 2, 4096));
    });
    let plan = prepare(&dirs, &id, &lock, &labels()).unwrap();
    assert!(plan.scratch.path().starts_with(&dirs.root));
}

fn interrupt_name(point: Point) -> String { format!("{point:?}") }

/// Exit without unwinding or running TempDir and lock destructors. The parent checks the
/// durable profile without the lock file or its package sources, then retries when needed.
#[test]
fn interrupted_switch() {
    if let Ok(id) = std::env::var(PROFILE) {
        let root = PathBuf::from(std::env::var_os("KILN_OFFLINE_CHILD_ROOT").unwrap());
        let stop = std::env::var("KILN_OFFLINE_CHILD_STOP").unwrap();
        let confirm = std::env::var("KILN_OFFLINE_CHILD_TOKEN").unwrap();
        apply_at(&DataDirs::at(root.join("data")), &id, &root.join("inputs/review-2.json"), &labels(), &confirm, storage_only, |point| {
            if interrupt_name(point) == stop { std::process::exit(73); }
        }).unwrap();
        panic!("missed interruption at {stop}");
    }

    for point in [Point::Approved, Point::Named(0), Point::Recorded(0), Point::Named(1),
        Point::Recorded(1), Point::Verified, Point::Published] {
        let scratch = TempDir::new(&std::env::temp_dir(), "kiln-switch").unwrap();
        let root = fs::canonicalize(scratch.path()).unwrap();
        let inputs = root.join("inputs");
        fs::create_dir(&inputs).unwrap();
        let dirs = DataDirs::at(root.join("data"));
        let id = profile::create(&dirs, "Locked", None).unwrap().id;
        let first = archive(&inputs, 1);
        let old = preview(&dirs, &id, &first, &labels()).unwrap();
        apply(&dirs, &id, &first, &labels(), &old.confirmation).unwrap();
        let before = profile::get(&dirs, &id).unwrap();
        let original = fs::read(dirs.profile(&id).join(profile::META)).unwrap();
        let second = archive(&inputs, 2);
        let next = preview(&dirs, &id, &second, &labels()).unwrap();
        let output = std::process::Command::new(std::env::current_exe().unwrap())
            .args(["--exact", "library_install::tests::interrupted_switch", "--nocapture"])
            .env(PROFILE, &id).env("KILN_OFFLINE_CHILD_ROOT", &root)
            .env("KILN_OFFLINE_CHILD_STOP", interrupt_name(point)).env("KILN_OFFLINE_CHILD_TOKEN", &next.confirmation)
            .env("TEMP", &root).env("TMP", &root).env("TMPDIR", &root)
            .output().unwrap();
        assert_eq!(output.status.code(), Some(73), "{point:?}: {} {}",
            String::from_utf8_lossy(&output.stdout), String::from_utf8_lossy(&output.stderr));
        fs::rename(&inputs, root.join("offline")).unwrap();
        let seen = verify(&dirs, &id, Mode::Server).unwrap();
        let current = profile::get(&dirs, &id).unwrap();
        assert_eq!(seen.generation, current.generation);
        assert_eq!(seen.order, ["market", "shop"]);
        if point != Point::Published {
            assert_eq!(current, before, "{point:?}");
            assert_eq!(fs::read(dirs.profile(&id).join(profile::META)).unwrap(), original);
            fs::rename(root.join("offline"), &inputs).unwrap();
            apply(&dirs, &id, &second, &labels(), &next.confirmation).unwrap();
        }
        let final_set = profile::get(&dirs, &id).unwrap();
        assert_eq!(final_set.generation, before.generation + 1);
        assert_eq!(final_set.mods.kiln.len(), 2);
        for row in &final_set.mods.kiln {
            assert_eq!(row.hash, next.selection.iter().find(|m| m.id == row.id).unwrap().storage_hash);
            assert_ne!(row.hash, before.mods.kiln.iter().find(|m| m.id == row.id).unwrap().hash);
        }
        assert!(verify(&dirs, &id, Mode::Server).is_ok());
    }
}

#[test]
fn records_follow_flushed_payloads_and_the_profile_switch_is_last() {
    use durable::Event;
    let root = TempDir::new(&std::env::temp_dir(), "kiln-order").unwrap();
    let dirs = DataDirs::at(root.path().join("data"));
    let id = profile::create(&dirs, "Locked", None).unwrap().id;
    let lock = archive(root.path(), 1);
    let plan = preview(&dirs, &id, &lock, &labels()).unwrap();
    let (receipt, events) = durable::recording(|| apply(&dirs, &id, &lock, &labels(), &plan.confirmation));
    receipt.unwrap();
    let profile_dir = dirs.profile(&id);
    let publication = events.iter().position(|e| matches!(e, Event::File(p) if p == &profile_dir.join(profile::META))).unwrap();
    assert!(matches!(&events[publication + 1], Event::Dir(p) if p == &profile_dir));
    assert_eq!(publication + 2, events.len());
    for row in &profile::get(&dirs, &id).unwrap().mods.kiln {
        let folder = library::path_of(&dirs, &reference(row)).unwrap();
        let record = crate::util::with_suffix(&folder, ".json");
        let payload = folder.join(mod_package::filename(&row.id));
        let recorded = events[..publication].iter().position(|e| matches!(e,
            Event::Journal {path, names, ..} if path == &record && names.contains(&folder))).unwrap();
        assert!(events[..recorded].iter().any(|e| matches!(e, Event::File(p) if p == &payload)));
        assert!(events[..recorded].iter().any(|e| matches!(e, Event::Dir(p) if p == &folder)));
    }
}
