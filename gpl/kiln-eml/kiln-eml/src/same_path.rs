// SPDX-License-Identifier: GPL-3.0-or-later
// kiln-eml's own path comparison.
// Shared by the export root (sf_startup/plan.rs), the install lock and the running-game check (runner.rs).
//! One file or folder by any of its names.
//!
//! Names alone are not enough on Windows. Wine (so Proton) gives back the spelling a path was asked for, not the
//! folder's own, from `fs::canonicalize` and from a process's image name: another case (`<game>\Mods` for `mods`), an
//! 8.3 short name (`<game>\SHRO~CSB` for `shroudforge`, `...\ENSHRO~1\mods` for the game folder) or another drive
//! letter for the same folder (`Z:\home\...` beside `S:\...` or `C:\...`) each give a name that differs from the
//! folder's own. Native Windows gives a folder's own spelling, but a share of a local folder (`\\localhost\C$\...`)
//! resolves to `\\?\UNC\...` all the same. So each test here holds by name OR by identity (Unix: device and inode;
//! Windows: volume serial number and file index, through every link and junction): either one is enough, so neither
//! can miss what the other finds.
use std::{fs, io, path::Path};

/// A file's or folder's identity: (device or volume serial number, inode or file index).
pub(crate) type Identity = (u64, u64);

/// Whether `path` is `base` or lies inside it: by name, component by component ([`names_within`]), or by identity
/// (`path` or one of its ancestors is the folder `base` is).
///
/// A missing `base` contains nothing, and an ancestor of `path` that does not exist is passed over (a protected folder
/// not made yet). On native Windows the resolved paths may share a plain, unlistable parent
/// above the game. Any other error is returned and the caller refuses.
pub(crate) fn within(path: &Path, base: &Path, _game: &Path) -> io::Result<bool> {
    if names_within(path, base) {
        return Ok(true);
    }
    let Some(base_id) = identity(base)? else {
        return Ok(false);
    };
    for ancestor in path.ancestors() {
        match identity(ancestor) {
            Ok(id) if id == Some(base_id) => return Ok(true),
            Ok(_) => {}
            // A denial alone cannot rule out another spelling of the protected folder.
            // Only skip a strict parent shared by both resolved endpoints and the game.
            // Still compare every higher ancestor, in either direction of the overlap test.
            #[cfg(windows)]
            Err(e) if e.raw_os_error() == Some(5) && ancestor != path && ancestor != base && ancestor != _game
                && base.starts_with(ancestor) && _game.starts_with(ancestor)
                && !sfi_core::same_folder::under_wine()
                && fs::symlink_metadata(ancestor).is_ok_and(|m| {
                    use std::os::windows::fs::MetadataExt;
                    m.is_dir() && m.file_attributes() & 0x400 == 0
                }) => {}
            Err(e) => return Err(e),
        }
    }
    Ok(false)
}

/// Whether `a` and `b` name one file or folder, as known: by the exact name, or by the identities the caller read
/// (`None`: none known, the exact name alone decides). Never by the folded name ([`names_equal`]): the fold may join
/// more than the system does (the Kelvin sign is `K` to it), and a "same" here is an acceptance (the install lock counts
/// as held), so it joins only what is surely one folder. Every other name of a folder has its identity, unless its
/// volume has no serial number: Wine gives 0 for every mount it knows no serial for (btrfs subvolumes, tmpfs), so two
/// folders on two such mounts can have one identity, and a 0 serial counts as unknown here.
pub(crate) fn same(a: &Path, a_id: Option<Identity>, b: &Path, b_id: Option<Identity>) -> bool {
    a == b || (a_id.is_some_and(|(volume, _)| volume != 0) && a_id == b_id)
}

/// The file or folder at `path` (links followed), or `None` when there is none or its filesystem gives no file number
/// (some network shares give 0 for every file; names alone decide there).
pub(crate) fn identity(path: &Path) -> io::Result<Option<Identity>> {
    match file_identity(path) {
        Ok((_, 0)) => Ok(None),
        Ok(id) => Ok(Some(id)),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e),
    }
}
#[cfg(unix)]
fn file_identity(path: &Path) -> io::Result<Identity> {
    use std::os::unix::fs::MetadataExt as _;
    let meta = fs::metadata(path)?;
    Ok((meta.dev(), meta.ino()))
}
#[cfg(windows)]
fn file_identity(path: &Path) -> io::Result<Identity> {
    use std::os::windows::{fs::OpenOptionsExt as _, io::AsRawHandle as _};
    use windows::Win32::{
        Foundation::HANDLE,
        Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle},
    };
    // FILE_READ_ATTRIBUTES, and FILE_FLAG_BACKUP_SEMANTICS so a folder opens; a reparse point is followed. Shared for
    // reading, writing and deleting, so a running executable opens too.
    let file = fs::OpenOptions::new()
        .access_mode(0x80)
        .share_mode(0x1 | 0x2 | 0x4)
        .custom_flags(0x0200_0000)
        .open(path)?;
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    unsafe { GetFileInformationByHandle(HANDLE(file.as_raw_handle()), &mut info) }.map_err(io::Error::other)?;
    Ok((
        info.dwVolumeSerialNumber as u64,
        ((info.nFileIndexHigh as u64) << 32) | info.nFileIndexLow as u64,
    ))
}
#[cfg(not(any(unix, windows)))]
fn file_identity(_: &Path) -> io::Result<Identity> {
    Err(io::ErrorKind::NotFound.into())
}

/// [`within`] by name: on Windows each component compared with [`fold`], elsewhere exactly (`Path::starts_with`).
#[cfg(windows)]
pub(crate) fn names_within(path: &Path, base: &Path) -> bool {
    let (path, base) = (key(path), key(base));
    path.len() >= base.len() && path[..base.len()] == base[..]
}
#[cfg(not(windows))]
pub(crate) fn names_within(path: &Path, base: &Path) -> bool {
    path.starts_with(base)
}

/// One name for the same path: on Windows each component compared with [`fold`], elsewhere exactly. Coarser than the
/// system on Windows, so only for a refusal (the running-game check), never for an acceptance (see [`same`]).
#[cfg(windows)]
pub(crate) fn names_equal(a: &Path, b: &Path) -> bool {
    key(a) == key(b)
}
#[cfg(not(windows))]
pub(crate) fn names_equal(a: &Path, b: &Path) -> bool {
    a == b
}

#[cfg(windows)]
fn key(p: &Path) -> Vec<String> {
    p.components().map(|c| c.as_os_str().to_string_lossy().chars().map(fold).collect()).collect()
}

/// A name's character as NTFS and Wine compare names, or coarser (it may only make more names equal): the upper case of
/// its lower case, each where it is one character. NTFS and Wine upper-case each UTF-16 unit by a table; upper-casing
/// alone misses the Greek letters with a subscript iota, whose full upper case is two letters (`ᾳ` U+1FB3 is `ᾼ`
/// U+1FBC to both; `ᾀ` U+1F80 is `ᾈ` U+1F88). Lower-casing first joins them. The test
/// `the_name_fold_joins_what_the_system_upcase_table_joins` checks this against the running system's table. Coarser
/// than the table for a few letters (the Kelvin sign is `K` here, its own letter to NTFS).
pub(crate) fn fold(c: char) -> char {
    let mut lower = c.to_lowercase();
    let lower = if lower.len() == 1 { lower.next().unwrap_or(c) } else { c };
    let mut upper = lower.to_uppercase();
    if upper.len() == 1 { upper.next().unwrap_or(lower) } else { lower }
}

/// Other names of one path for the Windows tests: its 8.3 name, and the same folder by another drive letter or share.
#[cfg(all(test, windows))]
pub(crate) mod windows_names {
    use std::{
        ffi::{CStr, OsString, c_char, c_void},
        fs,
        os::windows::ffi::{OsStrExt as _, OsStringExt as _},
        path::{Path, PathBuf},
    };
    #[link(name = "kernel32", kind = "raw-dylib")]
    unsafe extern "system" {
        fn GetShortPathNameW(long: *const u16, short: *mut u16, len: u32) -> u32;
        fn GetModuleHandleW(name: *const u16) -> *mut c_void;
        fn GetProcAddress(module: *mut c_void, name: *const u8) -> *mut c_void;
    }
    fn wide(s: &std::ffi::OsStr) -> Vec<u16> {
        s.encode_wide().chain([0]).collect()
    }
    /// The 8.3 name of `path`, if the volume made one that differs.
    pub(crate) fn short(path: &Path) -> Option<PathBuf> {
        let long = wide(path.as_os_str());
        let mut buf = vec![0u16; 4096];
        let len = unsafe { GetShortPathNameW(long.as_ptr(), buf.as_mut_ptr(), buf.len() as u32) } as usize;
        let short = (len > 0 && len < buf.len()).then(|| PathBuf::from(OsString::from_wide(&buf[..len])))?;
        (short != path).then_some(short)
    }
    /// `path` by another way to its volume: under Wine Z:\<its Unix path>, on Windows \\localhost\<drive>$\... (when
    /// that share answers).
    pub(crate) fn other_path(path: &Path) -> Option<PathBuf> {
        let full = fs::canonicalize(path).ok()?;
        let full = full.to_str()?.strip_prefix(r"\\?\")?.to_owned();
        let kernel32 = unsafe { GetModuleHandleW(wide("kernel32".as_ref()).as_ptr()) };
        let unix_name = unsafe { GetProcAddress(kernel32, c"wine_get_unix_file_name".as_ptr().cast()) };
        let other = if unix_name.is_null() {
            let (drive, rest) = full.split_once(r":\")?;
            PathBuf::from(format!(r"\\localhost\{drive}$\{rest}"))
        } else {
            // SAFETY: Wine's kernel32 export: char *CDECL wine_get_unix_file_name(LPCWSTR)
            let unix_name: unsafe extern "C" fn(*const u16) -> *const c_char = unsafe { std::mem::transmute(unix_name) };
            let unix = unsafe { unix_name(wide(full.as_ref()).as_ptr()) };
            if unix.is_null() {
                return None;
            }
            let unix = unsafe { CStr::from_ptr(unix) }.to_str().ok()?.replace('/', r"\");
            PathBuf::from(format!("Z:{unix}"))
        };
        (other.as_os_str() != full.as_str() && fs::metadata(&other).is_ok()).then_some(other)
    }
}

/// `same` is an acceptance (a held install lock counts for the other name), so it joins only what is surely one folder.
#[cfg(test)]
mod same_tests {
    use super::same;
    use std::path::Path;

    #[test]
    fn only_the_exact_name_or_a_known_identity_is_the_same_folder() {
        let (a, b) = (Path::new("/games/K"), Path::new("/games/\u{212A}"));
        assert!(same(a, None, a, None), "the exact name");
        assert!(!same(a, None, b, None), "the fold is not enough (the Kelvin sign is its own letter to NTFS)");
        assert!(same(a, Some((7, 5)), b, Some((7, 5))), "one volume, one file number");
        assert!(!same(a, Some((7, 5)), b, Some((8, 5))), "two volumes");
        assert!(!same(a, None, b, Some((7, 5))) && !same(a, Some((7, 5)), b, None), "one identity unknown");
        // Wine gives volume serial 0 for every mount it has no serial for (btrfs subvolumes, tmpfs: `Z:\home` and
        // `Z:\var\log` are both (0, 0x100) on a btrfs system), so a 0 serial does not tell two folders apart
        assert!(!same(a, Some((0, 0x100)), b, Some((0, 0x100))), "a volume without a serial");
    }
}

#[cfg(all(test, windows))]
mod tests {
    #[link(name = "ntdll", kind = "raw-dylib")]
    unsafe extern "system" {
        fn RtlUpcaseUnicodeChar(c: u16) -> u16;
    }

    /// Two names NTFS (or Wine) treats as one must have one key: for every UTF-16 unit, its upper case by the system's
    /// own table folds to what the unit folds to. (Units above U+FFFF are surrogate pairs, compared exactly by both.)
    #[test]
    fn the_name_fold_joins_what_the_system_upcase_table_joins() {
        let mut apart = Vec::new();
        for unit in 0..=0xFFFFu16 {
            let upper = unsafe { RtlUpcaseUnicodeChar(unit) };
            let (Some(c), Some(u)) = (char::from_u32(unit as u32), char::from_u32(upper as u32)) else {
                continue;
            };
            if super::fold(c) != super::fold(u) {
                apart.push(format!("{unit:04X}->{upper:04X}"));
            }
        }
        assert!(apart.is_empty(), "one name to the system, two keys here: {apart:?}");
        // and it is no wider than it must be for the protected names
        assert!(!super::names_within(std::path::Path::new(r"C:\game\ｍｏｄｓ"), std::path::Path::new(r"C:\game\mods")));
    }

    #[test]
    fn within_tolerates_inaccessible_ancestor_above_game() {
        use std::{ffi::c_void, path::{Path, PathBuf}, process::Command};
        use mod_loader_lua::test_gate::output;
        #[repr(C)]
        struct Luid { low: u32, high: i32 }
        #[repr(C)]
        struct LuidAndAttributes { luid: Luid, attributes: u32 }
        #[repr(C)]
        struct TokenPrivileges { count: u32, privs: [LuidAndAttributes; 1] }
        #[link(name = "kernel32")]
        unsafe extern "system" {
            fn GetCurrentThread() -> *mut c_void;
            fn CloseHandle(h: *mut c_void) -> i32;
        }
        #[link(name = "advapi32")]
        unsafe extern "system" {
            fn ImpersonateSelf(level: i32) -> i32;
            fn RevertToSelf() -> i32;
            fn OpenThreadToken(thread: *mut c_void, access: u32, open_as_self: i32, token: *mut *mut c_void) -> i32;
            fn LookupPrivilegeValueW(sys: *const u16, name: *const u16, luid: *mut Luid) -> i32;
            fn AdjustTokenPrivileges(token: *mut c_void, disable_all: i32, new_state: *const TokenPrivileges, len: u32, prev: *mut c_void, ret_len: *mut u32) -> i32;
        }
        struct ThreadGuard;
        impl Drop for ThreadGuard {
            fn drop(&mut self) { unsafe { RevertToSelf(); } }
        }
        if sfi_core::same_folder::under_wine() {
            eprintln!("skipped: Wine does not enforce NTFS ACLs");
            return;
        }
        let _priv_guard = unsafe {
            assert_ne!(ImpersonateSelf(2), 0, "ACL test needs a thread token");
            let g = ThreadGuard;
            let mut tok = std::ptr::null_mut();
            if OpenThreadToken(GetCurrentThread(), 0x20 | 0x8, 1, &mut tok) != 0 {
                for name in ["SeBackupPrivilege\0", "SeRestorePrivilege\0"] {
                    let w: Vec<u16> = name.encode_utf16().collect();
                    let mut luid = Luid { low: 0, high: 0 };
                    if LookupPrivilegeValueW(std::ptr::null(), w.as_ptr(), &mut luid) != 0 {
                        let tp = TokenPrivileges { count: 1, privs: [LuidAndAttributes { luid, attributes: 0 }] };
                        AdjustTokenPrivileges(tok, 0, &tp, size_of::<TokenPrivileges>() as u32, std::ptr::null_mut(), std::ptr::null_mut());
                    }
                }
                CloseHandle(tok);
            }
            g
        };
        let out = output(Command::new("whoami").args(["/user", "/fo", "csv", "/nh"])).expect("whoami");
        assert!(out.status.success());
        let text = String::from_utf8_lossy(&out.stdout);
        let sid = text.trim().rsplit(',').next().unwrap().trim_matches('"');
        assert!(sid.starts_with("S-1-"), "whoami did not return a SID");
        let account = format!("*{sid}");
        struct Cleanup(PathBuf, Vec<PathBuf>);
        impl Drop for Cleanup {
            fn drop(&mut self) {
                self.1.sort();
                for path in &self.1 {
                    let _ = output(Command::new("icacls").arg(path).args(["/reset", "/L", "/Q"]));
                }
                if let Err(e) = std::fs::remove_dir_all(&self.0) {
                    eprintln!("removing ACL fixture failed: {e}");
                    assert!(std::thread::panicking(), "ACL fixture left behind");
                }
            }
        }
        let temp_root = if Path::new("C:\\kiln-runner\\jobs").is_dir() { PathBuf::from("C:\\kiln-runner\\jobs") } else { std::env::temp_dir() };
        let base = temp_root.join(format!("eml-within-anc-{}", std::process::id()));
        std::fs::create_dir(&base).expect("create a new ACL fixture");
        let mut clean = Cleanup(base.clone(), Vec::new());
        let mut acl = |path: &Path, args: &[&str]| {
            clean.1.push(path.to_owned());
            assert!(output(Command::new("icacls").arg(path).args(args).args(["/L", "/Q"])).unwrap().status.success(), "setting test ACL");
        };
        let user = base.join("user");
        let steam = user.join("steam");
        let game = steam.join("game");
        let exports = game.join("kiln").join("data").join("exports");
        let sf = game.join("shroudforge");
        std::fs::create_dir_all(&exports).unwrap();
        std::fs::create_dir_all(&sf).unwrap();
        let deny = format!("{account}:(WDAC)");
        acl(&steam, &["/inheritance:d"]);
        acl(&user, &["/inheritance:r", "/grant:r", &deny]);
        assert_eq!(super::identity(&user).unwrap_err().raw_os_error(), Some(5));

        use crate::sf_startup::plan::ExportRoot;
        assert!(!super::within(&exports, &sf, &game).unwrap(), "no-RA ancestor must not fail within()");
        assert!(super::within(&sf.join("sub"), &sf, &game).unwrap(), "path inside base still detected");
        let real_sf = sf.canonicalize().unwrap();
        assert!(!super::names_within(&sf, &real_sf));
        assert!(super::within(&sf.join("sub"), &real_sf, &game).unwrap(), "same folder by identity");
        assert!(ExportRoot::select(&exports, &game).is_ok(), "exports below no-RA ancestor");
        assert!(ExportRoot::select(&sf, &game).is_err(), "protected export root");
        assert!(ExportRoot::select(&steam, &game).is_err(), "export root containing the game");

        // An unreadable component inside the game cannot be dropped from the identity walk.
        let data = exports.parent().unwrap();
        acl(&exports, &["/inheritance:d"]);
        acl(data, &["/inheritance:r", "/grant:r", &deny]);
        assert_eq!(super::identity(data).unwrap_err().raw_os_error(), Some(5));
        assert!(super::identity(&exports).unwrap().is_some());
        assert!(super::within(&exports, &sf, &game).is_err(), "unresolved in-game ancestor");
        assert!(ExportRoot::select(&exports, &game).is_err());
        acl(data, &["/reset"]);
        acl(&sf, &["/inheritance:r", "/grant:r", &deny]);
        assert_eq!(super::identity(&sf).unwrap_err().raw_os_error(), Some(5));
        assert!(super::within(&exports, &sf, &game).is_err(), "denied base");
        assert!(super::within(&sf, &exports, &game).is_err(), "denied path");
        assert!(ExportRoot::select(&exports, &game).is_err(), "denied protected folder");
    }
}
