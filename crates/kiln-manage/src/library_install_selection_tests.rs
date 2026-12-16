// SPDX-License-Identifier: MIT
#![cfg(feature = "zip")]
use crate as kiln_manage;
use super as install;
use crate::{hash, library::{self, TempDir},
    manifest::{self, ModKind}, paths::DataDirs, profile::{self, Profile, ProfileMod}};
use serde_json::{json, Value};
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

const PROVIDER: &str = include_str!("../../../schema/fixtures/libraries/market.json");
const CONSUMER: &str = include_str!("../../../schema/fixtures/libraries/shop.json");

fn package(root: &Path, label: &str, raw: &str, code: &[u8]) -> Value {
    let manifest = manifest::parse_kiln(raw).unwrap();
    let path = root.join(format!("{label}.kiln"));
    let mut zip = zip::ZipWriter::new(fs::File::create(&path).unwrap());
    for (key, data) in [("kiln.mod.json", raw.as_bytes()), (manifest.entry_assembly.as_str(), code)] {
        zip.start_file(key, zip::write::SimpleFileOptions::default()).unwrap();
        zip.write_all(data).unwrap();
    }
    zip.finish().unwrap();
    json!({"label": label, "id": manifest.id, "version": manifest.version, "origin": "file",
        "path": path.file_name().unwrap().to_str().unwrap(), "sha256": hash::sha256_file(&path).unwrap().0})
}

struct Case {
    _temp: TempDir, dirs: DataDirs, before: Profile, lock: PathBuf, overrides: PathBuf,
    original: Vec<u8>, request: Value,
}

impl Case {
    fn new() -> Self {
        let temp = TempDir::new(&std::env::temp_dir(), "kiln-addon").unwrap();
        let root = temp.path();
        let dirs = DataDirs::at(root.join("workspace"));
        let mut p = profile::create(&dirs, "Test profile", None).unwrap();
        p.notes = "keep my settings".to_string();
        p.mods.kiln.push(ProfileMod { id: "disabled".into(), version: "1.0.0".into(),
            hash: format!("kdh1:{}", "f".repeat(64)), enabled: false });
        let before = profile::save(&dirs, &p).unwrap();
        let original = fs::read(dirs.profile(&before.id).join(profile::META)).unwrap();
        let overrides = dirs.profile(&before.id).join("local/config/shop.json");
        fs::create_dir_all(overrides.parent().unwrap()).unwrap();
        fs::write(&overrides, b"my override").unwrap();
        let request = json!({ "format": 1, "mode": "server", "sources": [
            package(root, "first", PROVIDER, b"first build"),
            package(root, "selected", PROVIDER, b"second build"),
            package(root, "shop", CONSUMER, b"consumer"),
        ] });
        let lock = root.join("libraries.lock.json");
        fs::write(&lock, request.to_string()).unwrap();
        Self { _temp: temp, dirs, before, lock, overrides, original, request }
    }
    fn sources() -> Vec<String> { vec!["shop".into(), "selected".into()] }
    fn preview(&self) -> kiln_manage::Result<install::Preview> {
        install::preview(&self.dirs, &self.before.id, &self.lock, &Self::sources())
    }
    fn apply(&self, key: &str) -> kiln_manage::Result<install::Receipt> {
        install::apply(&self.dirs, &self.before.id, &self.lock, &Self::sources(), key)
    }
    fn untouched(&self) {
        assert_eq!(self.original, fs::read(self.dirs.profile(&self.before.id).join(profile::META)).unwrap());
        assert_eq!(fs::read(&self.overrides).unwrap(), b"my override");
    }
}

#[test]
fn inspection_is_local_and_confirmation_binds_the_exact_selection_and_profile() {
    let case = Case::new();
    let plan = case.preview().unwrap();
    assert_eq!(plan.order, ["market", "shop"]);
    assert_eq!(plan.target, crate::community_libraries::Target::fixture());
    assert!(plan.warnings.iter().any(|s| s.contains("Test binding") && s.contains("cannot load")));
    assert_eq!(plan.selection[0].source, "selected");
    assert_eq!(plan.selection[0].archive_sha256, case.request["sources"][1]["sha256"]);
    assert_eq!(plan.confirmation.len(), 64);
    assert!(plan.restart_required && !plan.runtime_verified);
    assert_eq!(case.preview().unwrap().confirmation, plan.confirmation);
    assert!(case.apply("").is_err());
    assert!(case.apply(&"a".repeat(64)).is_err());
    assert!(!case.dirs.library().exists());
    case.untouched();

    let alternate = ["first".into(), "shop".into()];
    assert!(install::apply(&case.dirs, &case.before.id, &case.lock, &alternate, &plan.confirmation).is_err());
    case.untouched();
    let receipt = case.apply(&plan.confirmation).unwrap();
    let after = profile::get(&case.dirs, &case.before.id).unwrap();
    assert_eq!(after.generation, case.before.generation + 1);
    assert_eq!(receipt.generation, after.generation);
    assert_eq!(receipt.target, plan.target);
    assert_eq!(receipt.warnings, plan.warnings);
    assert_eq!(after.notes, case.before.notes);
    assert_eq!(after.mods.kiln[0], case.before.mods.kiln[0]);
    assert_eq!(after.mods.kiln.len(), 3);
    assert_eq!(fs::read(&case.overrides).unwrap(), b"my override");
    assert!(case.apply(&plan.confirmation).is_err());
    let entry = after.mods.kiln.iter().find(|m| m.id == "market").unwrap();
    let r = library::LibraryRef { id: entry.id.clone(), version: entry.version.clone(), hash: entry.hash.clone(), kind: ModKind::Kiln };
    let folder = library::path_of(&case.dirs, &r).unwrap();
    let bytes = fs::read(folder.join("market.kiln")).unwrap();
    assert_eq!(bytes, fs::read(case.lock.with_file_name("selected.kiln")).unwrap());
    assert_ne!(bytes, fs::read(case.lock.with_file_name("first.kiln")).unwrap());
    assert!(library::record(&case.dirs, &r).unwrap().source.unwrap().from.ends_with("selected.kiln"));
    fs::remove_file(case.lock.with_file_name("selected.kiln")).unwrap();
    fs::remove_file(&case.lock).unwrap();
    let verified = install::verify(&case.dirs, &after.id, plan.mode).unwrap();
    assert_eq!(verified.generation, after.generation);
    assert_eq!(verified.target, plan.target);
    assert_eq!(verified.warnings, plan.warnings);
    fs::write(folder.join("market.kiln"), b"modified after install").unwrap();
    assert!(install::verify(&case.dirs, &after.id, plan.mode).is_err());
}

#[test]
fn unknown_ambiguous_missing_and_rewritten_artifacts_refuse_before_import() {
    let mut case = Case::new();
    let check = |labels: &[&str]| install::preview(&case.dirs, &case.before.id, &case.lock,
        &labels.iter().map(|id| id.to_string()).collect::<Vec<_>>());
    for labels in [&[][..], &["unknown"], &["first", "selected"], &["shop"], &["first", "first"]] {
        assert!(check(labels).is_err(), "{labels:?}");
    }
    let original = case.request.clone();
    for (field, bad) in [
        ("origin", "unknown"), ("origin", "registry"), ("version", "2.4.0"),
        ("path", "../selected.kiln"), ("path", "https://example.invalid/x.kiln"),
        ("id", "another"), ("sha256", &"0".repeat(64)),
    ] {
        case.request = original.clone();
        case.request["sources"][1][field] = json!(bad);
        fs::write(&case.lock, case.request.to_string()).unwrap();
        assert!(case.preview().is_err(), "accepted {field}={bad}");
        case.untouched();
    }
    fs::write(&case.lock, original.to_string()).unwrap();
    let plan = case.preview().unwrap();
    fs::copy(case.lock.with_file_name("first.kiln"), case.lock.with_file_name("selected.kiln")).unwrap();
    assert!(case.apply(&plan.confirmation).is_err());
    assert!(!case.dirs.library().exists());
    case.untouched();
}

#[test]
fn an_edit_since_preview_requires_review_and_does_not_reenable_an_unrelated_mod() {
    let case = Case::new();
    let plan = case.preview().unwrap();
    let mut changed = case.before.clone();
    changed.notes = "edited while reviewing".to_string();
    let changed = profile::save(&case.dirs, &changed).unwrap();
    assert!(case.apply(&plan.confirmation).is_err());
    assert_eq!(profile::get(&case.dirs, &changed.id).unwrap(), changed);
    assert_ne!(case.preview().unwrap().confirmation, plan.confirmation);
    assert!(!case.dirs.library().exists());
}

#[test]
fn old_and_extra_profile_fields_survive_and_a_repeat_is_a_verified_noop() {
    let case = Case::new();
    let path = case.dirs.profile(&case.before.id).join(profile::META);
    let mut raw: Value = serde_json::from_slice(&case.original).unwrap();
    raw.as_object_mut().unwrap().remove("dropins");
    raw["futureLauncher"] = json!({"setting":[true, "do not touch"]});
    raw["mods"]["kiln"][0]["settings"] = json!({"option":7});
    raw["mods"]["futureEngine"] = json!(["example"]);
    fs::write(&path, raw.to_string()).unwrap();
    let plan = case.preview().unwrap();
    assert!(plan.selection[0].required_by.iter().any(|line| line.contains("market:api.quote") && line.contains("^1.0")));
    let receipt = case.apply(&plan.confirmation).unwrap();
    let bytes = fs::read(&path).unwrap();
    let after: Value = serde_json::from_slice(&bytes).unwrap();
    assert!(after.get("dropins").is_none());
    assert_eq!(after["futureLauncher"], raw["futureLauncher"]);
    assert_eq!(after["mods"]["futureEngine"], raw["mods"]["futureEngine"]);
    assert_eq!(after["mods"]["kiln"][0], raw["mods"]["kiln"][0]);
    let again = case.preview().unwrap();
    assert!(!again.restart_required);
    let repeated = case.apply(&again.confirmation).unwrap();
    assert!(!repeated.restart_required);
    assert_eq!(repeated.generation, receipt.generation);
    assert_eq!(fs::read(&path).unwrap(), bytes);

    let selected = &again.selection[0];
    let folder = library::path_of(&case.dirs, &library::LibraryRef {
        kind: ModKind::Kiln, id: selected.id.clone(), version: selected.version.clone(), hash: selected.storage_hash.clone()
    }).unwrap();
    fs::write(folder.join("market.kiln"), b"local changes").unwrap();
    assert!(case.apply(&again.confirmation).is_err());
    assert_eq!(fs::read(folder.join("market.kiln")).unwrap(), b"local changes");
    assert_eq!(fs::read(&path).unwrap(), bytes);
}

#[test]
#[cfg(unix)]
fn links_cannot_redirect_a_source_or_a_profile_write() {
    use std::os::unix::fs::symlink;
    let case = Case::new();
    let original = case.lock.with_file_name("selected.kiln");
    let moved = case.lock.with_file_name("moved.kiln");
    fs::rename(&original, &moved).unwrap();
    symlink(&moved, &original).unwrap();
    assert!(case.preview().is_err());
    fs::remove_file(&original).unwrap();
    fs::rename(&moved, &original).unwrap();
    let plan = case.preview().unwrap();
    let other = case.lock.with_file_name("other");
    fs::create_dir(&other).unwrap();
    symlink(&other, case.dirs.library()).unwrap();
    assert!(case.apply(&plan.confirmation).is_err());
    assert_eq!(fs::read_dir(&other).unwrap().count(), 0);
    case.untouched();
}

#[test]
fn an_existing_folder_can_have_an_opaque_same_named_package_file() {
    let case = Case::new();
    let src = case.lock.with_file_name("example");
    fs::create_dir(&src).unwrap();
    fs::write(src.join("kiln.mod.json"),
        r#"{"id":"example","version":"1.0.0","apiVersion":"*","entryAssembly":"Example.dll"}"#).unwrap();
    fs::write(src.join("Example.dll"), b"example").unwrap();
    fs::write(src.join("example.kiln"), b"opaque, not an archive").unwrap();
    let r = library::import(&case.dirs, &[src], &mut kiln_manage::task::NoProgress).unwrap().imported.remove(0);
    let mut profile = case.before.clone();
    profile.mods.kiln.push(ProfileMod { id:r.id, version:r.version, hash:r.hash, enabled:true });
    profile::save(&case.dirs, &profile).unwrap();
    let plan = case.preview().unwrap();
    assert!(plan.order.iter().any(|id| id == "example"));
    let receipt = case.apply(&plan.confirmation).unwrap();
    assert_eq!(receipt.order, plan.order);
}

#[test]
fn local_game_function_packages_preview_apply_and_verify_on_api_0264() {
    let temp = TempDir::new(&std::env::temp_dir(), "kiln-gf-select").unwrap();
    let root = temp.path();
    let dirs = DataDirs::at(root.join("workspace"));
    let p = profile::create(&dirs, "Orchard profile", None).unwrap();
    let orchard = include_str!("../../../schema/fixtures/libraries/game-functions/orchard.json");
    let harvester = include_str!("../../../schema/fixtures/libraries/game-functions/harvester.json");
    let market = include_str!("../../../mods/samples/Community/Local/Market/kiln.mod.json");
    let lock = root.join("libraries.lock.json");
    let doc = json!({
        "format": 1,
        "mode": "server",
        "sources": [
            package(root, "orchard", orchard, b"orchard dll"),
            package(root, "harvester", harvester, b"harvester dll"),
            package(root, "market", market, b"market 0.2.63 dll"),
        ]
    });
    fs::write(&lock, doc.to_string()).unwrap();
    let labels: Vec<String> = ["harvester", "market", "orchard"].into_iter().map(str::to_owned).collect();
    let plan = install::preview(&dirs, &p.id, &lock, &labels).unwrap();
    assert_eq!(plan.target.api, crate::profile::KILN_API);
    assert_eq!(plan.order, ["market", "orchard", "harvester"]);
    assert!(!plan.warnings.iter().any(|w| w.contains("Test binding")));
    let receipt = install::apply(&dirs, &p.id, &lock, &labels, &plan.confirmation).unwrap();
    assert_eq!(receipt.order, ["market", "orchard", "harvester"]);
    assert_eq!(receipt.target.api, crate::profile::KILN_API);
    let verified = install::verify(&dirs, &p.id, install::Mode::Server).unwrap();
    assert_eq!(verified.order, ["market", "orchard", "harvester"]);
    assert_eq!(verified.target.api, crate::profile::KILN_API);
}
