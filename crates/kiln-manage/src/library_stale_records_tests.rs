//! [`heal_unnamed_package`] and [`profile_payload`] (KR-T6WX): a record an older launcher wrote for a packaged mod is
//! healed once and said once; every other shape is left as it is and said once, however often it is read.
use super::*;
use std::io::Write;

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = crate::util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn scratch(tag: &str) -> Scratch {
    let p = std::env::temp_dir().join(format!("km-stale-records-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Scratch(p)
}

const MANIFEST: &str = r#"{"id":"more-flame-altars","name":"More Flame Altars","version":"0.5.11","apiVersion":"0.2","entryAssembly":"MoreFlameAltars.dll"}"#;

fn package(path: &Path) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    let mut z = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    for (name, data) in [("kiln.mod.json", MANIFEST.as_bytes()), ("MoreFlameAltars.dll", b"MZ code".as_slice())] {
        z.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap();
}

fn strip(folder: &Path) {
    let path = record_path(folder);
    let mut rec: serde_json::Value = serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
    rec.as_object_mut().unwrap().remove("file");
    rec.as_object_mut().unwrap().remove("contentHash");
    std::fs::write(&path, serde_json::to_vec_pretty(&rec).unwrap()).unwrap();
}

fn log_lines(dirs: &DataDirs, needle: &str) -> usize {
    std::fs::read_to_string(dirs.logs().join("launcher.log")).unwrap_or_default().lines().filter(|l| l.contains(needle)).count()
}

#[test]
fn an_old_package_record_is_healed_and_said_once() {
    let _log = crate::logs::test_launcher_log();
    let s = scratch("heal");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = s.0.join("more-flame-altars.kiln");
    package(&pkg);
    let r = import(&dirs, &[pkg], &mut crate::task::NoProgress).unwrap().imported.remove(0);
    let folder = path_of(&dirs, &r).unwrap();
    let fresh = record(&dirs, &r).unwrap();
    strip(&folder);
    for _ in 0..3 {
        let rec = record(&dirs, &r).unwrap();
        assert_eq!((rec.file.as_deref(), rec.content_hash.as_deref()), (fresh.file.as_deref(), fresh.content_hash.as_deref()));
        assert!(records(&dirs, ModKind::Kiln).iter().any(|(_, rec)| rec.file == fresh.file && rec.content_hash == fresh.content_hash));
    }
    let on_disk: ImportRecord = crate::util::read_json(&record_path(&folder)).unwrap().unwrap();
    assert_eq!((on_disk.file, on_disk.content_hash), (fresh.file, fresh.content_hash), "written back");
    assert_eq!(log_lines(&dirs, "kiln more-flame-altars 0.5.11: its import record, written by a launcher that did not know .kiln packages"), 1);
    assert_eq!(profile_payload(&folder, &record(&dirs, &r).unwrap()).unwrap(), Some("more-flame-altars.kiln"));
}

#[test]
fn a_record_that_cannot_be_healed_is_said_once_and_never_put_into_a_profile_as_a_folder() {
    let _log = crate::logs::test_launcher_log();
    let s = scratch("unclear");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = s.0.join("more-flame-altars.kiln");
    package(&pkg);
    let r = import(&dirs, &[pkg.clone()], &mut crate::task::NoProgress).unwrap().imported.remove(0);
    let folder = path_of(&dirs, &r).unwrap();
    strip(&folder);
    // its files changed since the import: not the package's Library folder any more
    std::fs::write(folder.join("kiln.mod.json"), format!("{MANIFEST}\n")).unwrap();
    let before = std::fs::read(record_path(&folder)).unwrap();
    for _ in 0..3 {
        let rec = record(&dirs, &r).unwrap();
        assert_eq!(rec.file, None);
        records(&dirs, ModKind::Kiln);
        let e = profile_payload(&folder, &rec).unwrap_err();
        assert_eq!(e.code, ErrorCode::Refused);
        assert!(e.message.starts_with("more-flame-altars name 0.5.11 was not put into the game's profile")
            || e.message.contains("was not put into the game's profile"), "{}", e.message);
    }
    assert_eq!(std::fs::read(record_path(&folder)).unwrap(), before, "the record is left as it is");
    assert_eq!(log_lines(&dirs, "kiln more-flame-altars 0.5.11: its import record names no file and is left as it is: its files changed since it was imported"), 1);

    // a record that says contentHash without file is a package's too: refused, not written as a folder
    let mut rec = record(&dirs, &r).unwrap();
    rec.content_hash = Some("kdh1:00".into());
    std::fs::remove_file(folder.join("more-flame-altars.kiln")).unwrap();
    assert!(profile_payload(&folder, &rec).is_err());
    rec.content_hash = None;
    assert_eq!(profile_payload(&folder, &rec).unwrap(), None, "no package in the folder: a folder mod");

    // a folder mod with its DLL and a package of its id: a folder mod, said once
    let both = s.0.join("both");
    std::fs::create_dir_all(&both).unwrap();
    std::fs::write(both.join("kiln.mod.json"), MANIFEST.replace("0.5.11", "0.5.12")).unwrap();
    std::fs::write(both.join("MoreFlameAltars.dll"), b"MZ code").unwrap();
    std::fs::copy(&pkg, both.join("more-flame-altars.kiln")).unwrap();
    let r = import(&dirs, &[both], &mut crate::task::NoProgress).unwrap().imported.remove(0);
    let folder = path_of(&dirs, &r).unwrap();
    for _ in 0..3 {
        let rec = record(&dirs, &r).unwrap();
        assert_eq!(rec.file, None);
        assert_eq!(profile_payload(&folder, &rec).unwrap(), None);
    }
    assert_eq!(log_lines(&dirs, "kiln more-flame-altars 0.5.12: its import record names no file and is left as it is: it holds more-flame-altars.kiln and a DLL of its own (MoreFlameAltars.dll)"), 1);
}

/// An old record and its Library folder, the folder as a .kiln import of `pkg` stages it.
fn old_entry(dirs: &DataDirs, pkg: &Path) -> (LibraryRef, PathBuf) {
    let r = import(dirs, &[pkg.to_path_buf()], &mut crate::task::NoProgress).unwrap().imported.remove(0);
    let folder = path_of(dirs, &r).unwrap();
    strip(&folder);
    (r, folder)
}

/// A read-only Library: the package is checked outside it, used for this run and said once; the record stays as it is.
#[cfg(unix)]
#[test]
fn a_read_only_library_still_names_the_package() {
    use std::os::unix::fs::PermissionsExt;
    let _log = crate::logs::test_launcher_log();
    let s = scratch("read-only");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = s.0.join("more-flame-altars.kiln");
    package(&pkg);
    let (r, folder) = old_entry(&dirs, &pkg);
    let before = std::fs::read(record_path(&folder)).unwrap();
    let id_dir = folder.parent().unwrap().to_path_buf();
    std::fs::set_permissions(&id_dir, std::fs::Permissions::from_mode(0o555)).unwrap();
    if std::fs::File::create(id_dir.join("probe")).is_ok() {
        // root ignores the mode: nothing read-only to check here
        std::fs::set_permissions(&id_dir, std::fs::Permissions::from_mode(0o755)).unwrap();
        return;
    }
    for _ in 0..3 {
        let rec = record(&dirs, &r).unwrap();
        assert_eq!(rec.file.as_deref(), Some("more-flame-altars.kiln"), "healed for this run");
        assert_eq!(profile_payload(&folder, &rec).unwrap(), Some("more-flame-altars.kiln"));
    }
    std::fs::set_permissions(&id_dir, std::fs::Permissions::from_mode(0o755)).unwrap();
    assert_eq!(std::fs::read(record_path(&folder)).unwrap(), before, "nothing written");
    assert_eq!(log_lines(&dirs, "kiln more-flame-altars 0.5.11: its import record names no package although its folder holds more-flame-altars.kiln; used as the package, but the record could not be written"), 1);
}

/// What another writer put into the record after it was read (an import that learned something, another launcher's heal)
/// is never written over.
#[test]
fn a_record_changed_since_it_was_read_is_not_written_over() {
    let _log = crate::logs::test_launcher_log();
    let s = scratch("changed-meanwhile");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = s.0.join("more-flame-altars.kiln");
    package(&pkg);
    let (_, folder) = old_entry(&dirs, &pkg);
    let mut read: ImportRecord = crate::util::read_json(&record_path(&folder)).unwrap().unwrap();
    // meanwhile on disk: another writer's record
    let mut other = read.clone();
    other.name = Some("Learned meanwhile".into());
    std::fs::write(record_path(&folder), serde_json::to_vec_pretty(&other).unwrap()).unwrap();
    heal_unnamed_package(&dirs, &folder, &mut read);
    assert_eq!(read.file.as_deref(), Some("more-flame-altars.kiln"), "this read still names the package");
    let on_disk: ImportRecord = crate::util::read_json(&record_path(&folder)).unwrap().unwrap();
    assert_eq!(on_disk, other, "the other writer's record stays");
    assert_eq!(log_lines(&dirs, "now names its package"), 0);
    // the next read heals the record as it is now, keeping what was learned
    let mut now: ImportRecord = crate::util::read_json(&record_path(&folder)).unwrap().unwrap();
    heal_unnamed_package(&dirs, &folder, &mut now);
    let on_disk: ImportRecord = crate::util::read_json(&record_path(&folder)).unwrap().unwrap();
    assert_eq!((on_disk.file.as_deref(), on_disk.name.as_deref()), (Some("more-flame-altars.kiln"), Some("Learned meanwhile")));
    assert_eq!(log_lines(&dirs, "now names its package"), 1);
}

/// Many readers at once (two profiles, the Library page, a pack preview): one write, one line.
#[test]
fn readers_at_once_heal_it_once() {
    let _log = crate::logs::test_launcher_log();
    let s = scratch("at-once");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = s.0.join("more-flame-altars.kiln");
    package(&pkg);
    let (r, folder) = old_entry(&dirs, &pkg);
    std::thread::scope(|scope| {
        for _ in 0..8 {
            scope.spawn(|| {
                let _log = crate::logs::test_launcher_log();
                assert_eq!(record(&dirs, &r).unwrap().file.as_deref(), Some("more-flame-altars.kiln"));
            });
        }
    });
    let on_disk: ImportRecord = crate::util::read_json(&record_path(&folder)).unwrap().unwrap();
    assert_eq!(on_disk.file.as_deref(), Some("more-flame-altars.kiln"));
    assert_eq!(log_lines(&dirs, "now names its package"), 1);
}

/// A write that never finished (the launcher closed mid-write) leaves the old record and at most its temporary file: the
/// entry is read once and healed.
#[test]
fn an_interrupted_write_leaves_the_old_record_whole() {
    let _log = crate::logs::test_launcher_log();
    let s = scratch("interrupted");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = s.0.join("more-flame-altars.kiln");
    package(&pkg);
    let (r, folder) = old_entry(&dirs, &pkg);
    let mut tmp = record_path(&folder).into_os_string();
    tmp.push(".0123456789abcdef0123456789abcdef.kiln-tmp");
    std::fs::write(&tmp, b"{\"format\":1,\"ki").unwrap();
    let found: Vec<_> = records(&dirs, ModKind::Kiln).into_iter().filter(|(_, rec)| rec.id == r.id).collect();
    assert_eq!(found.len(), 1);
    assert_eq!(found[0].1.file.as_deref(), Some("more-flame-altars.kiln"));
}

/// A partial download (the package cut short) and a folder whose record hash matches but whose package is not the one
/// its metadata was mirrored from: never healed, and never put into a profile as a folder.
#[test]
fn a_cut_package_or_another_package_is_never_guessed() {
    let _log = crate::logs::test_launcher_log();
    let s = scratch("cut");
    let dirs = DataDirs::at(s.0.join("data"));
    let pkg = s.0.join("more-flame-altars.kiln");
    package(&pkg);
    let (r, folder) = old_entry(&dirs, &pkg);
    let bytes = std::fs::read(folder.join("more-flame-altars.kiln")).unwrap();
    let file = folder.join("more-flame-altars.kiln");
    let mut perms = std::fs::metadata(&file).unwrap().permissions();
    #[allow(clippy::permissions_set_readonly_false)]
    perms.set_readonly(false);
    std::fs::set_permissions(&file, perms).unwrap();
    std::fs::write(&file, &bytes[..bytes.len() / 2]).unwrap();
    let rec = record(&dirs, &r).unwrap();
    assert_eq!(rec.file, None);
    assert!(profile_payload(&folder, &rec).is_err(), "a cut package is neither healed nor written as a folder");

    // a hand-made folder: the manifest of 0.5.13 beside a package of 0.5.14, imported as a folder (its hash is its own)
    let odd = s.0.join("odd");
    std::fs::create_dir_all(&odd).unwrap();
    std::fs::write(odd.join("kiln.mod.json"), MANIFEST.replace("0.5.11", "0.5.13")).unwrap();
    let other = s.0.join("other").join("more-flame-altars.kiln");
    std::fs::create_dir_all(other.parent().unwrap()).unwrap();
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&other).unwrap());
        for (name, data) in [("kiln.mod.json", MANIFEST.replace("0.5.11", "0.5.14").into_bytes()), ("MoreFlameAltars.dll", b"MZ code".to_vec())] {
            z.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            z.write_all(&data).unwrap();
        }
        z.finish().unwrap();
    }
    std::fs::copy(&other, odd.join("more-flame-altars.kiln")).unwrap();
    let r = import(&dirs, &[odd], &mut crate::task::NoProgress).unwrap().imported.remove(0);
    let folder = path_of(&dirs, &r).unwrap();
    let rec = record(&dirs, &r).unwrap();
    assert_eq!((rec.file.as_deref(), rec.version.as_str()), (None, "0.5.13"), "imported as the folder it is");
    let e = profile_payload(&folder, &rec).unwrap_err();
    assert!(e.message.contains("is not the package its Library folder was made from"), "{}", e.message);
    assert_eq!(log_lines(&dirs, "kiln more-flame-altars 0.5.13: its import record names no file and is left as it is: more-flame-altars.kiln is not the package"), 1);
}
