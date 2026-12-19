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
