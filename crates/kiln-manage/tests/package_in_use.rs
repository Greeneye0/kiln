//! An unpacked package folder that a running game has open is never replaced (`mod_package::Content::unpack`). The
//! game's Kiln reads a package's files there and holds `<folder>.use` while it may.
#![cfg(all(feature = "zip", any(target_os = "linux", windows)))]

use kiln_manage::{ErrorCode, mod_package};
use std::io::Write;
use std::path::{Path, PathBuf};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = kiln_manage::util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

/// An unpacked package, one of its files changed since: what the next unpack replaces.
fn damaged(name: &str) -> (Scratch, mod_package::Content, PathBuf, PathBuf) {
    let root = std::env::temp_dir().join(format!("kiln-package-in-use-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).unwrap();
    let package = root.join("blades.kiln");
    let mut z = zip::ZipWriter::new(std::fs::File::create(&package).unwrap());
    let manifest = br#"{"id":"blades","name":"Blades","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#;
    for (entry, data) in [("kiln.mod.json", &manifest[..]), ("Mod.dll", b"code")] {
        z.start_file(entry, zip::write::SimpleFileOptions::default()).unwrap();
        z.write_all(data).unwrap();
    }
    z.finish().unwrap();
    let content = mod_package::content(&package).unwrap();
    let folder = content.folder(&root.join("data"));
    content.unpack(&package, &folder).unwrap();
    std::fs::create_dir(folder.join("stray")).unwrap();
    assert!(!content.complete(&folder));
    (Scratch(root), content, package, folder)
}

fn lease(folder: &Path) -> PathBuf {
    let mut name = folder.as_os_str().to_owned();
    name.push(".use");
    name.into()
}

#[test]
fn a_folder_a_game_has_open_is_left_as_it_is() {
    let (_scratch, content, package, folder) = damaged("open");
    // as Kiln.Host holds it: open for reading, shared for reading only
    let mut open = std::fs::OpenOptions::new();
    open.read(true).write(false);
    std::fs::File::create(lease(&folder)).unwrap();
    #[cfg(windows)]
    std::os::windows::fs::OpenOptionsExt::share_mode(&mut open, 1);
    let held = open.open(lease(&folder)).unwrap();

    let refused = content.unpack(&package, &folder).unwrap_err();
    assert_eq!(refused.code, ErrorCode::GameRunning, "{}", refused.message);
    assert!(refused.message.contains("Close the game"), "{}", refused.message);
    assert!(folder.join("stray").is_dir() && folder.join("Mod.dll").is_file(), "nothing was moved");
    assert_eq!(std::fs::read_dir(folder.parent().unwrap()).unwrap().count(), 2, "no staging folder is left");

    drop(held);
    content.unpack(&package, &folder).unwrap();
    assert!(content.complete(&folder));
}

/// A complete folder is kept, so a running game is no reason to refuse.
#[test]
fn a_complete_folder_a_game_has_open_is_fine() {
    let (_scratch, content, package, folder) = damaged("complete");
    std::fs::remove_dir(folder.join("stray")).unwrap();
    std::fs::File::create(lease(&folder)).unwrap();
    let _held = std::fs::File::open(lease(&folder)).unwrap();
    content.unpack(&package, &folder).unwrap();
}

/// Under Wine or Proton the descriptor is another process's (the wineserver's), with no lock to see.
#[cfg(target_os = "linux")]
#[test]
fn a_descriptor_of_another_process_counts() {
    let (_scratch, content, package, folder) = damaged("process");
    std::fs::File::create(lease(&folder)).unwrap();
    let mut other = std::process::Command::new("sleep").arg("60")
        .stdin(std::fs::File::open(lease(&folder)).unwrap()).spawn().unwrap();
    let refused = content.unpack(&package, &folder);
    other.kill().unwrap();
    other.wait().unwrap();
    assert_eq!(refused.unwrap_err().code, ErrorCode::GameRunning);
    content.unpack(&package, &folder).unwrap();
    assert!(content.complete(&folder));
}
