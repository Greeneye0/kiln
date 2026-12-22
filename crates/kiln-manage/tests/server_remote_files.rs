// SPDX-License-Identifier: MIT
//! What the launcher writes, lists, reads and removes on a server reached over SSH, against a stand-in `ssh` that runs
//! the command in a shell on this computer. In a file of its own: `KILN_SSH` holds for the whole process.
#![cfg(unix)]

use kiln_manage::server::remote::{self, RemoteSpec};
use kiln_manage::ErrorCode;
use std::os::unix::fs::{symlink, PermissionsExt};
use std::path::{Path, PathBuf};
use std::sync::OnceLock;

/// The host says how the connection behaves: `cut-<n>` ends after n bytes, `full` has no room, `other` belongs to
/// another user than the one who signs in.
const SSH: &str = r#"#!/bin/sh
while [ "$1" != -- ]; do shift; done
case $2 in
  cut-*) head -c "${2#cut-}" | sh -c "$3"; exit 255 ;;
  full) ulimit -f 1; exec sh -c "$3" ;;
  other) PATH=${0%/*}/other:$PATH; export PATH; exec sh -c "$3" ;;
  *) exec sh -c "$3" ;;
esac
"#;

fn program(path: &Path, text: &str) {
    std::fs::create_dir_all(path.parent().unwrap()).unwrap();
    std::fs::write(path, text).unwrap();
    std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o755)).unwrap();
}

fn root() -> &'static Path {
    static ROOT: OnceLock<PathBuf> = OnceLock::new();
    ROOT.get_or_init(|| {
        let root = Path::new(env!("CARGO_TARGET_TMPDIR")).join(format!("server-remote-files-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        program(&root.join("bin/ssh"), SSH);
        program(&root.join("bin/other/stat"), "#!/bin/sh\ncase $3 in ./kiln) id=1001 ;; *) id=1000 ;; esac\n[ \"$2\" = %u ] && echo $id || echo $id:$id\n");
        program(&root.join("bin/other/chown"), "#!/bin/sh\nexit 1\n");
        // SAFETY: set once, before any test of this file reads it.
        unsafe { std::env::set_var("KILN_SSH", root.join("bin/ssh")) };
        root
    })
}

/// A server folder with a name a shell would trip over.
fn server(tag: &str, host: &str) -> (PathBuf, RemoteSpec) {
    let dir = root().join(format!("{tag} $(touch oops) it's"));
    std::fs::create_dir_all(dir.join("kiln/config")).unwrap();
    let spec = RemoteSpec { host: host.into(), port: None, dir: dir.display().to_string(), instance: None };
    (dir, spec)
}

fn tree(dir: &Path) -> Vec<String> {
    fn walk(dir: &Path, prefix: &str, out: &mut Vec<String>) {
        for e in std::fs::read_dir(dir).into_iter().flatten().flatten() {
            let name = format!("{prefix}{}", e.file_name().to_string_lossy());
            if e.file_type().unwrap().is_dir() { walk(&e.path(), &format!("{name}/"), out) } else { out.push(name) }
        }
    }
    let mut out = Vec::new();
    walk(dir, "", &mut out);
    out.sort();
    out
}

#[test]
fn odd_names_arrive_as_they_are_and_nothing_runs() {
    let (dir, spec) = server("names", "box");
    let names = ["-rf", "a b.txt", "it's.txt", "\"q\".txt", "$(touch oops).txt", "`touch oops`", "*", "sub/-n", "Lamp.dll", "ünï.txt", "a;b&c|d>e"];
    for n in names {
        remote::write_incoming(&spec, &format!("update-1/{n}"), n.as_bytes()).unwrap_or_else(|e| panic!("{n}: {e:?}"));
    }
    let incoming = dir.join("kiln/staged/incoming/update-1");
    let mut want: Vec<String> = names.map(String::from).into();
    want.sort();
    assert_eq!(tree(&incoming), want);
    for n in names {
        assert_eq!(std::fs::read(incoming.join(n)).unwrap(), n.as_bytes());
    }
    assert!(!tree(root()).iter().any(|f| f.ends_with("oops")), "no name ran as a command");
    // names that differ only in their letters' case are two files, or the second is refused where the disk has one for both
    match remote::write_incoming(&spec, "update-1/lamp.dll", b"small") {
        Ok(()) => assert_eq!(std::fs::read(incoming.join("lamp.dll")).unwrap(), b"small"),
        Err(e) => assert!(e.message.contains("is there already"), "{e:?}"),
    }
    assert_eq!(std::fs::read(incoming.join("Lamp.dll")).unwrap(), b"Lamp.dll");

    remote::remove_incoming(&spec, "update-1").unwrap();
    assert!(tree(&dir.join("kiln/staged")).is_empty());
    // (what is not there is as good as removed)
    remote::remove_incoming(&spec, "update-1").unwrap();
}

#[test]
fn a_name_that_leads_out_of_the_folder_is_refused_before_anything_is_sent() {
    let (dir, spec) = server("out", "box");
    for n in ["../x", "a/../../x", "/etc/x", "a\\b", "a//b", "a/", "", ".", "..", "a\nb", "a\rb", "C:x"] {
        assert_eq!(remote::write_incoming(&spec, n, b"x").unwrap_err().code, ErrorCode::InvalidArgument, "{n:?}");
        assert_eq!(remote::remove_incoming(&spec, n).unwrap_err().code, ErrorCode::InvalidArgument, "{n:?}");
        assert!(remote::read_in(&spec, "kiln/config", n).is_err(), "{n:?}");
    }
    assert!(remote::remove_incoming(&spec, "a/b").is_err(), "one name only");
    assert!(remote::write_incoming(&spec, &"n".repeat(300), b"x").is_err(), "a name too long for the disk");
    assert!(tree(&dir).is_empty());
}

#[test]
fn a_connection_that_ends_halfway_leaves_no_half_file() {
    let (dir, spec) = server("cut", "cut-1000");
    let e = remote::write_incoming(&spec, "update-1/M.dll", &[7; 100_000]).unwrap_err();
    assert_eq!(e.code, ErrorCode::Network, "{e:?}");
    assert!(tree(&dir).is_empty(), "{:?}", tree(&dir));
    // and a whole one does arrive over it
    let _ = remote::write_incoming(&spec, "update-1/small", &[7; 10]);
    assert_eq!(std::fs::read(dir.join("kiln/staged/incoming/update-1/small")).unwrap(), [7; 10]);
}

#[test]
fn a_full_disk_leaves_no_half_file() {
    let (dir, spec) = server("full", "full");
    assert!(remote::write_incoming(&spec, "update-1/M.dll", &[7; 100_000]).is_err());
    assert!(tree(&dir).is_empty(), "{:?}", tree(&dir));
}

#[test]
fn a_link_on_the_way_is_never_followed() {
    for (n, link) in ["kiln/staged", "kiln/staged/incoming", "kiln/staged/incoming/update-1"].into_iter().enumerate() {
        let (dir, spec) = server(&format!("link-{n}"), "box");
        let outside = root().join(format!("outside-{n}"));
        std::fs::create_dir_all(outside.join("incoming/update-1")).unwrap();
        std::fs::create_dir_all(outside.join("update-1")).unwrap();
        std::fs::write(outside.join("precious"), b"mine").unwrap();
        std::fs::create_dir_all(dir.join(link).parent().unwrap()).unwrap();
        symlink(&outside, dir.join(link)).unwrap();
        let e = remote::write_incoming(&spec, "update-1/M.dll", b"x").unwrap_err();
        assert!(e.message.contains("is a link"), "{link}: {e:?}");
        let removed = remote::remove_incoming(&spec, "update-1");
        assert_eq!(removed.is_ok(), n == 2, "a link in the folder itself goes, what it leads to stays: {removed:?}");
        assert_eq!(tree(&outside), ["precious"]);
        assert!(outside.join("update-1").is_dir() && outside.join("incoming/update-1").is_dir());
    }
    // the file's own name is a link there
    let (dir, spec) = server("link-file", "box");
    let target = root().join("target-file");
    std::fs::write(&target, b"mine").unwrap();
    std::fs::create_dir_all(dir.join("kiln/staged/incoming")).unwrap();
    symlink(&target, dir.join("kiln/staged/incoming/M.dll")).unwrap();
    assert!(remote::write_incoming(&spec, "M.dll", b"x").is_err());
    assert_eq!(std::fs::read(&target).unwrap(), b"mine");
}

#[test]
fn settings_are_listed_and_read_but_not_through_links() {
    let (dir, spec) = server("config", "box");
    let config = dir.join("kiln/config");
    std::fs::create_dir_all(config.join("lamp")).unwrap();
    for (n, data) in [("lamp.json", &b"{}"[..]), ("lamp/colors.json", b"red"), ("a\nb.json", b"x"), ("big.json", &[0; 9000])] {
        std::fs::write(config.join(n), data).unwrap();
    }
    symlink("/etc/hostname", config.join("lamp-link.json")).unwrap();
    symlink("/etc", config.join("lamp-dir")).unwrap();
    let mut files = remote::list_files(&spec, "kiln/config", 8192).unwrap();
    files.sort();
    assert_eq!(files, ["lamp.json", "lamp/colors.json"]);
    assert_eq!(remote::read_in(&spec, "kiln/config", "lamp/colors.json").unwrap(), b"red");
    assert!(remote::read_in(&spec, "kiln/config", "lamp-link.json").unwrap_err().message.contains("is a link"));
    assert!(remote::read_in(&spec, "kiln/config", "lamp-dir/hostname").unwrap_err().message.contains("is a link"));
    assert_eq!(remote::read_in(&spec, "kiln/config", "gone.json").unwrap_err().code, ErrorCode::NotFound);

    // no such folder: no files; one that can't be read: said, not taken for empty
    let (dir, spec) = server("config-none", "box");
    std::fs::remove_dir(dir.join("kiln/config")).unwrap();
    assert!(remote::list_files(&spec, "kiln/config", 8192).unwrap().is_empty());
    symlink("/etc", dir.join("kiln/config")).unwrap();
    assert!(remote::list_files(&spec, "kiln/config", 8192).unwrap_err().message.contains("is a link"));
    let missing = RemoteSpec { dir: root().join("no-server").display().to_string(), ..spec };
    assert!(remote::list_files(&missing, "kiln/config", 8192).is_err(), "no server there at all");
}

#[test]
fn a_staging_folder_the_server_could_not_write_to_is_not_left_behind() {
    let (dir, spec) = server("owner", "other");
    let e = remote::write_incoming(&spec, "update-1/M.dll", b"x").unwrap_err();
    assert!(e.message.contains("Permission denied"), "{e:?}");
    assert!(!dir.join("kiln/staged").exists());
    // one the server made itself is fine: what is put into it only has to be read
    std::fs::create_dir_all(dir.join("kiln/staged")).unwrap();
    remote::write_incoming(&spec, "update-1/M.dll", b"x").unwrap();
    let mode = |p: &str| std::fs::metadata(dir.join(p)).unwrap().permissions().mode() & 0o777;
    assert_eq!((mode("kiln/staged/incoming/update-1"), mode("kiln/staged/incoming/update-1/M.dll")), (0o755, 0o644));
}
