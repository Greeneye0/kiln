//! Regression tests for importing large packaged mods (.kiln > 1 GiB) via zip, 7z, folder,
//! Nexus preflight, server add, and update of an installed copy, plus refusal of files over
//! the file and expansion limits, lying declared sizes, and loose DLLs over 512 MiB.

use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::manifest::ModKind;
use kiln_manage::paths::DataDirs;
use kiln_manage::task::NoProgress;
use kiln_manage::{CLIENT_APP_ID, ErrorCode, library, profile, quick};
use std::io::Write;
use std::path::{Path, PathBuf};

struct Tmp(PathBuf);
impl Drop for Tmp {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn tmp(tag: &str) -> Tmp {
    let p = std::env::temp_dir().join(format!("km-big-zip-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Tmp(p)
}

fn game(root: &Path) -> GameInstall {
    let g = root.join("game");
    std::fs::create_dir_all(g.join("kiln")).unwrap();
    std::fs::write(g.join("enshrouded.exe"), b"MZ").unwrap();
    GameInstall {
        id: "g-big".into(),
        kind: GameKind::Client,
        path: g,
        exe: "enshrouded.exe".into(),
        app_id: CLIENT_APP_ID,
        library: None,
        platform: Platform::Proton,
        prefix: None,
        build_id: None,
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Z,
        source: "manual".into(),
    }
}

/// Write a valid `.kiln` package slightly larger than 1 GiB (16 Stored chunks totaling 1,025 MiB).
#[cfg(feature = "zip")]
fn write_large_kiln(out: &Path, id: &str, version: &str, fill: u8) -> u64 {
    let f = std::fs::File::create(out).unwrap();
    let mut z = zip::ZipWriter::new(std::io::BufWriter::new(f));
    let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    let manifest = format!(
        r#"{{"id":"{id}","name":"A Large Mod","version":"{version}","apiVersion":"0.2","entryAssembly":"LargeMod.dll","side":"both"}}"#
    );
    z.start_file("kiln.mod.json", stored).unwrap();
    z.write_all(manifest.as_bytes()).unwrap();
    z.start_file("LargeMod.dll", stored).unwrap();
    z.write_all(b"MZ-placeholder").unwrap();
    let buf = vec![fill; 1024 * 1024];
    for chunk in 0..16 {
        z.start_file(format!("assets/chunk-{chunk:02}.bin"), stored).unwrap();
        // 16 * 64 MiB + 1 MiB = 1025 MiB (> 1 GiB = 1024 MiB)
        let mib = if chunk == 0 { 65 } else { 64 };
        for _ in 0..mib {
            z.write_all(&buf).unwrap();
        }
    }
    z.finish().unwrap();
    let size = std::fs::metadata(out).unwrap().len();
    assert!(size > 1024 * 1024 * 1024, "fixture must exceed 1 GiB, got {size}");
    size
}

#[cfg(feature = "zip")]
fn write_small_kiln(out: &Path, id: &str, version: &str) {
    let f = std::fs::File::create(out).unwrap();
    let mut z = zip::ZipWriter::new(std::io::BufWriter::new(f));
    let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    let manifest = format!(
        r#"{{"id":"{id}","name":"A Large Mod","version":"{version}","apiVersion":"0.2","entryAssembly":"LargeMod.dll","side":"both"}}"#
    );
    z.start_file("kiln.mod.json", stored).unwrap();
    z.write_all(manifest.as_bytes()).unwrap();
    z.start_file("LargeMod.dll", stored).unwrap();
    z.write_all(b"MZ-placeholder").unwrap();
    z.finish().unwrap();
}

#[cfg(feature = "zip")]
fn write_outer_zip(kiln: &Path, entry_name: &str, out: &Path) {
    let f = std::fs::File::create(out).unwrap();
    let mut z = zip::ZipWriter::new(std::io::BufWriter::new(f));
    let opts = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Stored);
    z.start_file(entry_name, opts).unwrap();
    let mut src = std::fs::File::open(kiln).unwrap();
    std::io::copy(&mut src, &mut z).unwrap();
    z.finish().unwrap();
}

#[cfg(all(feature = "zip", feature = "sevenz"))]
fn write_outer_7z(kiln: &Path, entry_name: &str, out: &Path) {
    let mut w = sevenz_rust2::ArchiveWriter::create(out).unwrap();
    w.set_content_methods(vec![sevenz_rust2::EncoderConfiguration::new(sevenz_rust2::EncoderMethod::COPY)]);
    let src = std::fs::File::open(kiln).unwrap();
    w.push_archive_entry(sevenz_rust2::ArchiveEntry::new_file(entry_name), Some(src)).unwrap();
    w.finish().unwrap();
}

#[cfg(feature = "zip")]
#[test]
fn folder_holding_large_kiln_installs() {
    let t = tmp("folder");
    let extracted = t.0.join("extracted");
    std::fs::create_dir_all(&extracted).unwrap();
    write_large_kiln(&extracted.join("large-mod-1.0.0.kiln"), "large-mod", "1.0.0", 0);

    quick::validate_import_path(&extracted).unwrap();

    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let r = quick::add_with(&dirs, &g, &[extracted], false, &mut NoProgress).unwrap();
    assert_eq!(r.added.len(), 1, "{r:?}");
    assert_eq!(r.added[0].id, "large-mod");
    assert_eq!(r.added[0].version, "1.0.0");
    assert!(r.import.skipped.is_empty(), "{:?}", r.import.skipped);

    // Update of an installed >1 GiB copy with "Remove replaced versions" enabled exercises library::remove_unused_of.
    std::fs::create_dir_all(&dirs.root).unwrap();
    std::fs::write(dirs.settings(), r#"{"keepVersions": 0, "removeReplacedVersions": true}"#).unwrap();
    let update_dir = t.0.join("v1.1.0");
    std::fs::create_dir_all(&update_dir).unwrap();
    write_small_kiln(&update_dir.join("large-mod-1.1.0.kiln"), "large-mod", "1.1.0");

    let r2 = quick::add_with(&dirs, &g, &[update_dir], false, &mut NoProgress).unwrap();
    assert_eq!(r2.added.len(), 1, "{r2:?}");
    assert_eq!(r2.added[0].version, "1.1.0");
    assert!(r2.not_removed.is_empty(), "replaced 1.0.0 must be removed cleanly: {:?}", r2.not_removed);
    assert_eq!(r2.removed_from_library.len(), 1, "{r2:?}");
    assert_eq!(r2.removed_from_library[0].version, "1.0.0");

    let p = profile::get(&dirs, r2.profile_id.as_deref().unwrap()).unwrap();
    assert_eq!(p.mods.kiln.len(), 1);
    assert_eq!(p.mods.kiln[0].version, "1.1.0");
}

#[cfg(feature = "zip")]
#[test]
fn zip_holding_large_kiln_installs_and_checks_nexus() {
    let t = tmp("zip");
    let pkg_v1 = t.0.join("large-mod-1.0.0.kiln");
    write_large_kiln(&pkg_v1, "large-mod", "1.0.0", 0);
    let zip_v1 = t.0.join("large-mod-1.0.0.zip");
    write_outer_zip(&pkg_v1, "large-mod-1.0.0.kiln", &zip_v1);
    std::fs::remove_file(&pkg_v1).unwrap();

    quick::validate_import_path(&zip_v1).unwrap();

    // Nexus archive preflight must also accept a >1 GiB zip.
    let check = kiln_manage::nexus::install::check_zip(&zip_v1, &[]).unwrap();
    assert_eq!(check.files, 1);

    // Dropped zip installs into the active profile.
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let r1 = quick::add_with(&dirs, &g, std::slice::from_ref(&zip_v1), false, &mut NoProgress).unwrap();
    assert_eq!(r1.added.len(), 1, "{r1:?}");
    assert_eq!(r1.added[0].id, "large-mod");
    assert_eq!(r1.added[0].version, "1.0.0");
}

#[cfg(feature = "zip")]
#[test]
fn server_add_plans_large_zip_holding_kiln() {
    let t = tmp("server-add");
    let pkg = t.0.join("large-mod-1.0.0.kiln");
    write_large_kiln(&pkg, "large-mod", "1.0.0", 0);
    let zip = t.0.join("large-mod-1.0.0.zip");
    write_outer_zip(&pkg, "large-mod-1.0.0.kiln", &zip);
    std::fs::remove_file(&pkg).unwrap();

    let dirs = DataDirs::at(t.0.join("data"));
    let srv = t.0.join("server");
    std::fs::create_dir_all(srv.join("kiln/mods")).unwrap();
    let plan = kiln_manage::server::add::plan_paths_with(&dirs, &srv, std::slice::from_ref(&zip), false, &mut NoProgress).unwrap();
    assert_eq!(plan.items.len(), 1, "{plan:?}");
    assert_eq!(plan.items[0].entry.id, "large-mod");
    assert_eq!(plan.items[0].action, kiln_manage::server::add::AddAction::New);
}

#[cfg(all(feature = "zip", feature = "sevenz"))]
#[test]
fn sevenz_holding_large_kiln_installs() {
    let t = tmp("7z");
    let pkg = t.0.join("large-mod-1.0.0.kiln");
    write_large_kiln(&pkg, "large-mod", "1.0.0", 0);
    let sevenz = t.0.join("large-mod-1.0.0.7z");
    write_outer_7z(&pkg, "large-mod-1.0.0.kiln", &sevenz);
    std::fs::remove_file(&pkg).unwrap();

    quick::validate_import_path(&sevenz).unwrap();

    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let r = quick::add_with(&dirs, &g, &[sevenz], false, &mut NoProgress).unwrap();
    assert_eq!(r.added.len(), 1, "{r:?}");
    assert_eq!(r.added[0].id, "large-mod");
    assert_eq!(r.added[0].version, "1.0.0");
    assert!(r.import.skipped.is_empty(), "{:?}", r.import.skipped);
}

#[cfg(feature = "zip")]
#[test]
fn over_new_limit_refused_with_real_limit_words() {
    let t = tmp("over-limit");

    // File lengths only. None of the large payloads is written.
    let folder = t.0.join("sizes");
    std::fs::create_dir_all(&folder).unwrap();
    let a = std::fs::File::create(folder.join("a.bin")).unwrap();
    a.set_len(quick::MAX_IMPORT_FILE + 1).unwrap();
    let e = quick::validate_import_path(&folder).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(e.message.contains("64 GiB"), "{}", e.message);
    a.set_len(quick::MAX_IMPORT_FILE).unwrap();
    let b = std::fs::File::create(folder.join("b.bin")).unwrap();
    b.set_len(quick::MAX_IMPORT_FILE).unwrap();
    quick::validate_import_path(&folder).unwrap();
    std::fs::write(folder.join("c.bin"), b"x").unwrap();
    let e = quick::validate_import_path(&folder).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(e.message.contains("128 GiB"), "{}", e.message);

    // This tiny download gets the minimum expansion allowance.
    let big_zip = t.0.join("over-ratio.zip");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&big_zip).unwrap());
        let opts = zip::write::SimpleFileOptions::default();
        z.start_file("a.bin", opts).unwrap();
        z.write_all(b"a").unwrap();
        z.start_file("b.bin", opts).unwrap();
        z.write_all(b"b").unwrap();
        z.finish().unwrap();
    }
    let mut bytes = std::fs::read(&big_zip).unwrap();
    let cds: Vec<usize> = bytes.windows(4).enumerate().filter(|(_, w)| *w == b"PK\x01\x02").map(|(i, _)| i).collect();
    assert_eq!(cds.len(), 2);
    for cd in cds {
        bytes[cd + 24..cd + 28].copy_from_slice(&(3u32 << 30).to_le_bytes());
    }
    std::fs::write(&big_zip, bytes).unwrap();
    let e = quick::validate_import_path(&big_zip).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert_eq!(e.detail.unwrap()["limitMiB"], 4096);
    assert!(e.message.contains("4096 MiB"), "{}", e.message);

    // ZIP64 is valid even when the entries are small.
    let zip64 = t.0.join("zip64.zip");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&zip64).unwrap());
        z.set_raw_zip64_extensible_data_sector(Box::new([]));
        z.start_file("a.txt", zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(b"hi").unwrap();
        z.finish().unwrap();
    }
    quick::validate_import_path(&zip64).unwrap();
    assert_eq!(quick::MAX_IMPORT_FILE, 64 << 30);
    assert_eq!(quick::MAX_IMPORT_BYTES, 128 << 30);
    assert_eq!(kiln_manage::nexus::MAX_DOWNLOAD, quick::MAX_IMPORT_FILE);
    assert_eq!(kiln_manage::nexus::install::MAX_UNPACKED, quick::MAX_IMPORT_BYTES);
    #[cfg(feature = "http")]
    assert_eq!(kiln_manage::install_link::MAX_PACKAGE_BYTES, quick::MAX_IMPORT_FILE);
}

#[cfg(feature = "zip")]
#[test]
fn lying_declared_size_is_still_refused() {
    let t = tmp("lying");
    let dirs = DataDirs::at(t.0.join("data"));

    // Case A: declared smaller than actual inflated payload (claims 4 bytes, inflates to 64 bytes).
    let smaller = t.0.join("claims-smaller.zip");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&smaller).unwrap());
        z.start_file("data.txt", zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated)).unwrap();
        z.write_all(&[b'A'; 64]).unwrap();
        z.finish().unwrap();
    }
    let mut raw = std::fs::read(&smaller).unwrap();
    let lh = raw.windows(4).position(|w| w == b"PK\x03\x04").unwrap();
    let cd = raw.windows(4).position(|w| w == b"PK\x01\x02").unwrap();
    raw[lh + 22..lh + 26].copy_from_slice(&4u32.to_le_bytes());
    raw[cd + 24..cd + 28].copy_from_slice(&4u32.to_le_bytes());
    std::fs::write(&smaller, raw).unwrap();

    assert_eq!(quick::validate_import_path(&smaller).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(library::unpack_to_temp(&smaller, t.0.as_path()).err().expect("refused").code, ErrorCode::Refused);
    assert_eq!(library::import(&dirs, std::slice::from_ref(&smaller), &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    assert!(kiln_manage::nexus::install::check_zip(&smaller, &[]).is_err());

    // Case B: declared larger than actual inflated payload (claims 1000 bytes, inflates to 4 bytes).
    let larger = t.0.join("claims-larger.zip");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&larger).unwrap());
        z.start_file("data.txt", zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated)).unwrap();
        z.write_all(b"tiny").unwrap();
        z.finish().unwrap();
    }
    let mut raw = std::fs::read(&larger).unwrap();
    let lh = raw.windows(4).position(|w| w == b"PK\x03\x04").unwrap();
    let cd = raw.windows(4).position(|w| w == b"PK\x01\x02").unwrap();
    raw[lh + 22..lh + 26].copy_from_slice(&1000u32.to_le_bytes());
    raw[cd + 24..cd + 28].copy_from_slice(&1000u32.to_le_bytes());
    std::fs::write(&larger, raw).unwrap();

    assert_eq!(quick::validate_import_path(&larger).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(library::unpack_to_temp(&larger, t.0.as_path()).err().expect("refused").code, ErrorCode::Refused);
    assert_eq!(library::import(&dirs, std::slice::from_ref(&larger), &mut NoProgress).unwrap_err().code, ErrorCode::Refused);
    assert!(kiln_manage::nexus::install::check_zip(&larger, &[]).is_err());
}

#[cfg(feature = "zip")]
#[test]
fn loose_dll_over_512_mib_is_still_refused() {
    let t = tmp("dll-limit");
    let over_dll: u64 = (512 << 20) + 1;

    // 1. Bare DLL file over 512 MiB.
    let bare = t.0.join("huge.dll");
    std::fs::File::create(&bare).unwrap().set_len(over_dll).unwrap();
    let e = quick::validate_import_path(&bare).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(e.message.contains("512 MiB"), "{}", e.message);
    assert!(!e.message.contains("1 GiB"), "{}", e.message);

    // 2. Folder containing a loose DLL over 512 MiB.
    let dir = t.0.join("folder-dll");
    std::fs::create_dir_all(&dir).unwrap();
    let nested = dir.join("mod.dll");
    std::fs::File::create(&nested).unwrap().set_len(over_dll).unwrap();
    let e = quick::validate_import_path(&dir).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(e.message.contains("512 MiB"), "{}", e.message);
    std::fs::remove_file(&nested).unwrap();

    // 3. Folder containing a loose .asi over 512 MiB.
    let asi = dir.join("plugin.asi");
    std::fs::File::create(&asi).unwrap().set_len(over_dll).unwrap();
    let e = quick::validate_import_path(&dir).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(e.message.contains("512 MiB"), "{}", e.message);
    std::fs::remove_file(&asi).unwrap();

    // 4. Zip containing a loose DLL declaring over 512 MiB.
    let zip_dll = t.0.join("huge-dll.zip");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&zip_dll).unwrap());
        z.start_file("mod.dll", zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(b"MZ").unwrap();
        z.finish().unwrap();
    }
    let mut raw = std::fs::read(&zip_dll).unwrap();
    let cd = raw.windows(4).position(|w| w == b"PK\x01\x02").unwrap();
    raw[cd + 24..cd + 28].copy_from_slice(&(over_dll as u32).to_le_bytes());
    std::fs::write(&zip_dll, raw).unwrap();
    let e = quick::validate_import_path(&zip_dll).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert!(e.message.contains("512 MiB"), "{}", e.message);
    assert!(!e.message.contains("1 GiB"), "{}", e.message);

    // 5. library::replace_dll still refuses a DLL over 512 MiB.
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let good = t.0.join("small.dll");
    std::fs::write(&good, kiln_manage::pe::build_test_dll(&[], b"")).unwrap();
    let added = quick::add_with(&dirs, &g, &[good], false, &mut NoProgress).unwrap();
    let pid = added.profile_id.unwrap();
    let entry = library::LibraryRef {
        kind: ModKind::Native,
        id: added.added[0].id.clone(),
        version: added.added[0].version.clone(),
        hash: added.added[0].hash.clone(),
    };
    let e = library::replace_dll(&dirs, &pid, &entry, &bare, true).unwrap_err();
    assert!(e.message.contains("512 MiB"), "{}", e.message);
    std::fs::remove_file(&bare).unwrap();
}

#[cfg(feature = "zip")]
#[test]
fn damaged_directory_in_a_zip_is_refused_before_publishing_its_mod() {
    let t = tmp("bad-directory");
    let dirs = DataDirs::at(t.0.join("data"));
    let path = t.0.join("bad.zip");
    let mut z = zip::ZipWriter::new(std::fs::File::create(&path).unwrap());
    let opts = zip::write::SimpleFileOptions::default();
    z.start_file("kiln.mod.json", opts).unwrap();
    z.write_all(br#"{"id":"broken","name":"Broken","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}"#).unwrap();
    z.start_file("M.dll", opts).unwrap();
    z.write_all(b"MZ").unwrap();
    z.add_directory("assets/", opts).unwrap();
    drop(z.finish().unwrap());
    let mut bytes = std::fs::read(&path).unwrap();
    let cd = bytes.windows(4).rposition(|w| w == b"PK\x01\x02").unwrap();
    bytes[cd + 24..cd + 28].copy_from_slice(&1u32.to_le_bytes());
    std::fs::write(&path, bytes).unwrap();

    assert!(quick::validate_import_path(&path).is_err());
    assert!(library::detect(&path).is_err());
    assert!(library::import(&dirs, &[path], &mut NoProgress).is_err());
    assert!(library::list(&dirs, None).unwrap().is_empty());
    assert!(std::fs::read_dir(dirs.library()).unwrap().next().is_none());
}

#[cfg(feature = "zip")]
#[test]
fn password_protected_zip_is_refused_before_any_mod_is_published() {
    let t = tmp("password");
    let dirs = DataDirs::at(t.0.join("data"));
    let source = t.0.join("plain.kiln");
    write_small_kiln(&source, "plain", "1.0.0");
    let bad = t.0.join("password.zip");
    write_outer_zip(&source, "plain.kiln", &bad);
    let mut bytes = std::fs::read(&bad).unwrap();
    let cd = bytes.windows(4).rposition(|w| w == b"PK\x01\x02").unwrap();
    bytes[6] |= 1;
    bytes[cd + 8] |= 1;
    std::fs::write(&bad, bytes).unwrap();
    let e = quick::add_with(&dirs, &game(&t.0), &[bad], false, &mut NoProgress).unwrap_err();
    assert_eq!(e.code, ErrorCode::Refused);
    assert_eq!(e.detail.unwrap()["importLimit"], "zipPassword");
    assert!(library::list(&dirs, None).unwrap().is_empty());
    assert!(profile::list(&dirs).unwrap().is_empty());
}

#[cfg(feature = "zip")]
#[test]
fn quick_add_skips_only_the_package_that_does_not_fit() {
    let t = tmp("space-batch");
    let dirs = DataDirs::at(t.0.join("data"));
    let g = game(&t.0);
    let a = t.0.join("first.kiln");
    let b = t.0.join("last.kiln");
    let big = t.0.join("big.kiln");
    write_small_kiln(&a, "first", "1.0.0");
    write_small_kiln(&b, "last", "1.0.0");
    let mut z = zip::ZipWriter::new(std::fs::File::create(&big).unwrap());
    let opts = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    z.start_file("kiln.mod.json", opts).unwrap();
    z.write_all(br#"{"id":"big","name":"Big","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}"#).unwrap();
    z.start_file("M.dll", opts).unwrap();
    z.write_all(&vec![1; 2 << 20]).unwrap();
    drop(z.finish().unwrap());
    let r = kiln_manage::fetch::with_free_space_for_tests(Some(257 << 20), || {
        quick::add_with(&dirs, &g, &[a, big, b], false, &mut NoProgress)
    }).unwrap();
    assert_eq!(r.added.iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["first", "last"]);
    assert_eq!(r.import.skipped.len(), 1);
    assert!(r.import.skipped[0].reason.contains("free disk space"));
    assert!(r.import.skipped[0].path.ends_with("big.kiln"));
}

#[cfg(feature = "zip")]
#[test]
fn damaged_zip_in_a_batch_does_not_hide_successful_mods() {
    let t = tmp("batch");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = game(&t.0);
    let a = t.0.join("first.kiln");
    let b = t.0.join("last.kiln");
    write_small_kiln(&a, "first", "1.0.0");
    write_small_kiln(&b, "last", "1.0.0");
    let bad = t.0.join("bad.zip");
    write_outer_zip(&a, "broken.kiln", &bad);
    let mut bytes = std::fs::read(&bad).unwrap();
    let cd = bytes.windows(4).rposition(|w| w == b"PK\x01\x02").unwrap();
    bytes[cd + 16] ^= 1;
    std::fs::write(&bad, bytes).unwrap();
    let invalid = t.0.join("bad.kiln");
    std::fs::write(&invalid, b"not a package").unwrap();
    let broken = t.0.join("header.zip");
    std::fs::write(&broken, b"not a zip").unwrap();
    let r = quick::add_with(&dirs, &game, &[a, bad, invalid, broken, b], false, &mut NoProgress).unwrap();
    assert_eq!(r.added.len(), 2, "{r:?}");
    assert_eq!(r.import.skipped.len(), 3);
    assert!(r.import.skipped.iter().any(|s| s.path.ends_with("bad.zip")));
    assert!(std::fs::read_dir(dirs.library()).unwrap().flatten().all(|e| !e.file_name().to_string_lossy().starts_with('.')));
}

#[cfg(all(feature = "zip", feature = "sevenz"))]
#[test]
fn review_move_refused_7z_names_leave_the_other_drops_in_place() {
    let t = tmp("7z-names");
    let dirs = DataDirs::at(t.0.join("data"));
    let game = game(&t.0);
    let good = t.0.join("good.kiln");
    write_small_kiln(&good, "good", "1.0.0");
    let twins = t.0.join("twins.7z");
    let device = t.0.join("device.7z");
    for (path, names) in [(&twins, ["A.dll", "a.DLL"]), (&device, ["readme", "mods/aux.txt"])] {
        let mut writer = sevenz_rust2::ArchiveWriter::create(path).unwrap();
        for name in names {
            writer.push_archive_entry(sevenz_rust2::ArchiveEntry::new_file(name), Some(&b"x"[..])).unwrap();
        }
        writer.finish().unwrap();
        assert_eq!(quick::validate_import_path(path).unwrap_err().code, ErrorCode::Refused);
    }
    let r = quick::add_with(&dirs, &game, &[twins, good, device], false, &mut NoProgress).unwrap();
    assert_eq!(r.added.len(), 1, "{r:?}");
    assert_eq!(r.import.skipped.len(), 2);
    assert!(r.import.skipped.iter().all(|s| s.reason.contains("duplicate or reserved")));
}

#[cfg(feature = "zip")]
#[test]
fn loose_files_parsed_in_memory_keep_the_old_size_bound() {
    let t = tmp("read-limit");
    for name in [".dll", "kiln.mod.json", "native.json", "mod.json", "dinput8-chain.ini"] {
        let path = t.0.join(name);
        std::fs::File::create(&path).unwrap().set_len((512 << 20) + 1).unwrap();
        let e = quick::validate_import_path(&t.0).expect_err(name);
        assert_eq!(e.code, ErrorCode::Refused);
        assert!(e.message.contains("512 MiB"), "{}", e.message);
        std::fs::remove_file(path).unwrap();
    }
}

#[cfg(all(windows, feature = "zip"))]
#[test]
fn windows_long_path_zip_update_releases_both_package_handles() {
    let t = tmp("long-path");
    let mut root = t.0.clone();
    while root.as_os_str().len() < 270 { root.push("nested-mod-folder"); }
    std::fs::create_dir_all(&root).unwrap();
    let dirs = DataDirs::at(root.join("data"));
    let g = game(&root);
    let package = root.join("mod.kiln");
    let archive = root.join("mod.zip");
    std::fs::create_dir_all(&dirs.root).unwrap();
    std::fs::write(dirs.settings(), r#"{"keepVersions": 0, "removeReplacedVersions": true}"#).unwrap();
    for version in ["1.0.0", "1.1.0"] {
        write_small_kiln(&package, "long-mod", version);
        write_outer_zip(&package, "folder/mod.kiln", &archive);
        let r = quick::add_with(&dirs, &g, std::slice::from_ref(&archive), false, &mut NoProgress).unwrap();
        assert_eq!(r.added[0].version, version);
        assert!(r.not_removed.is_empty());
        if version == "1.1.0" { assert_eq!(r.removed_from_library[0].version, "1.0.0"); }
        std::fs::remove_file(&archive).unwrap();
        std::fs::remove_file(&package).unwrap();
    }
}
