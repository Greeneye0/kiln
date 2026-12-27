// SPDX-License-Identifier: MIT
// Test-only NTFS fixtures for the three Windows ancestor walks in this workspace.
use std::{ffi::c_void, fs, path::{Path, PathBuf}, process::Command};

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
    fn AdjustTokenPrivileges(token: *mut c_void, disable_all: i32, new_state: *const TokenPrivileges,
                             len: u32, prev: *mut c_void, ret_len: *mut u32) -> i32;
}

struct ThreadGuard;
impl Drop for ThreadGuard {
    fn drop(&mut self) { unsafe { RevertToSelf(); } }
}

// The runner can have backup rights a game process lacks. Change only this test thread.
fn disable_backup_privs() -> ThreadGuard {
    unsafe {
        assert_ne!(ImpersonateSelf(2), 0, "ACL test needs a thread token");
        let guard = ThreadGuard;
        let mut tok = std::ptr::null_mut();
        assert_ne!(OpenThreadToken(GetCurrentThread(), 0x20 | 0x8, 1, &mut tok), 0);
        for name in ["SeBackupPrivilege\0", "SeRestorePrivilege\0"] {
            let w: Vec<u16> = name.encode_utf16().collect();
            let mut luid = Luid { low: 0, high: 0 };
            if LookupPrivilegeValueW(std::ptr::null(), w.as_ptr(), &mut luid) != 0 {
                let tp = TokenPrivileges { count: 1, privs: [LuidAndAttributes { luid, attributes: 0 }] };
                AdjustTokenPrivileges(tok, 0, &tp, size_of::<TokenPrivileges>() as u32, std::ptr::null_mut(), std::ptr::null_mut());
            }
        }
        CloseHandle(tok);
        guard
    }
}

pub struct Fixture {
    pub base: PathBuf,
    pub account: String,
    changed: Vec<PathBuf>,
    _guard: ThreadGuard,
}

impl Fixture {
    pub fn new(name: &str) -> Self {
        let guard = disable_backup_privs();
        let out = Command::new("whoami").args(["/user", "/fo", "csv", "/nh"]).output().expect("whoami");
        assert!(out.status.success());
        let text = String::from_utf8_lossy(&out.stdout);
        let sid = text.trim().rsplit(',').next().unwrap().trim_matches('"');
        assert!(sid.starts_with("S-1-"), "whoami did not return a SID");
        let account = format!("*{sid}");
        let jobs = Path::new(r"C:\kiln-runner\jobs");
        let root = if jobs.is_dir() { jobs.to_owned() } else { std::env::temp_dir() };
        let base = root.join(format!("sfi-{name}-anc-{}", std::process::id()));
        fs::create_dir(&base).expect("create a new ACL fixture");
        Self { base, account, changed: Vec::new(), _guard: guard }
    }

    pub fn acl(&mut self, path: &Path, args: &[&str]) {
        assert!(path.starts_with(&self.base));
        self.changed.push(path.to_owned());
        let result = Command::new("icacls").arg(path).args(args).args(["/L", "/Q"]).output().expect("icacls");
        assert!(result.status.success(), "setting test ACL");
    }

    pub fn deny_attributes(&mut self, path: &Path) {
        self.acl(path, &["/inheritance:r", "/grant:r", &format!("{}:(WDAC)", self.account)]);
    }

    pub fn junction(&self, link: &Path, target: &Path) {
        assert!(Command::new("cmd").args(["/D", "/C", "mklink", "/J"]).arg(link).arg(target)
            .output().expect("mklink").status.success(), "create test junction");
    }
}

impl Drop for Fixture {
    fn drop(&mut self) {
        // Reset each changed entry, parents first, even when enumeration is denied.
        self.changed.sort();
        self.changed.dedup();
        for path in &self.changed {
            let _ = Command::new("icacls").arg(path).args(["/reset", "/L", "/Q"]).output();
        }
        if let Err(e) = fs::remove_dir_all(&self.base) {
            eprintln!("removing ACL fixture failed: {e}");
            assert!(std::thread::panicking(), "ACL fixture left behind");
        }
    }
}
