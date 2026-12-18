//! Windows' registry for Kiln Doctor's admin fixes ([`super::Registry`] on HKLM's 64-bit view), and the elevated start
//! of the helper (`runas`, Windows' administrator prompt).

use super::{Elevated, RegData, Registry};
use crate::{Error, ErrorCode, Result};
use std::path::Path;
use windows_sys::Win32::Foundation::{CloseHandle, ERROR_CANCELLED, ERROR_FILE_NOT_FOUND, ERROR_MORE_DATA, ERROR_NO_MORE_ITEMS, GetLastError};
use windows_sys::Win32::System::Registry::{
    HKEY, HKEY_LOCAL_MACHINE, KEY_ENUMERATE_SUB_KEYS, KEY_QUERY_VALUE, KEY_SET_VALUE, KEY_WOW64_64KEY, REG_BINARY, REG_DWORD,
    REG_EXPAND_SZ, REG_MULTI_SZ, REG_OPTION_NON_VOLATILE, REG_QWORD, REG_SZ, RegCloseKey, RegCreateKeyExW, RegDeleteKeyExW,
    RegDeleteValueW, RegEnumKeyExW, RegEnumValueW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
};

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn reg_err(what: &str, rc: u32) -> Error {
    let code = if rc == 5 { ErrorCode::Permission } else { ErrorCode::Io };
    Error::new(code, format!("{what}: Windows error {rc}"))
}

/// An open key, closed on drop.
struct Key(HKEY);

impl Drop for Key {
    fn drop(&mut self) {
        // SAFETY: the handle came from RegOpenKeyExW/RegCreateKeyExW and is closed once.
        unsafe { RegCloseKey(self.0) };
    }
}

/// HKLM in its 64-bit view (or, for tests, any root and a key prefix under it: never HKLM in a test).
pub struct Hklm {
    root: HKEY,
    prefix: String,
}

impl Default for Hklm {
    fn default() -> Self {
        Self::new()
    }
}

impl Hklm {
    pub fn new() -> Hklm {
        Hklm { root: HKEY_LOCAL_MACHINE, prefix: String::new() }
    }

    /// HKCU: the player's own compatibility settings for the support report (`crate::compat_layers`, read only) and
    /// Kiln Doctor's per-user compatibility-layer repair (`crate::doctor::compat`, confirmed by the player). The
    /// elevated admin helper (`run_serialized`) never gets this one.
    pub fn current_user() -> Hklm {
        Hklm { root: windows_sys::Win32::System::Registry::HKEY_CURRENT_USER, prefix: String::new() }
    }

    /// Tests: keys under `root\prefix` instead of HKLM (HKCU and a scratch key).
    #[doc(hidden)]
    pub fn under(root: HKEY, prefix: &str) -> Hklm {
        Hklm { root, prefix: prefix.trim_end_matches('\\').to_string() }
    }

    fn path(&self, key: &str) -> String {
        if self.prefix.is_empty() { key.to_string() } else { format!(r"{}\{key}", self.prefix) }
    }

    /// The key, or None when it is not there.
    fn open(&self, key: &str, access: u32) -> Result<Option<Key>> {
        let k = wide(&self.path(key));
        let mut h: HKEY = std::ptr::null_mut();
        // SAFETY: k is NUL-terminated; h receives the handle.
        let rc = unsafe { RegOpenKeyExW(self.root, k.as_ptr(), 0, access | KEY_WOW64_64KEY, &mut h) };
        match rc {
            0 => Ok(Some(Key(h))),
            ERROR_FILE_NOT_FOUND => Ok(None),
            rc => Err(reg_err(&format!("opening {key}"), rc)),
        }
    }
}

fn utf16_text(b: &[u8]) -> String {
    let w: Vec<u16> = b.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
    String::from_utf16_lossy(&w).trim_end_matches('\0').to_string()
}

fn decode(kind: u32, b: &[u8]) -> RegData {
    let value = match kind {
        REG_SZ => RegData::Sz(utf16_text(b)),
        REG_EXPAND_SZ => RegData::ExpandSz(utf16_text(b)),
        REG_MULTI_SZ => RegData::MultiSz(utf16_text(b).split('\0').filter(|s| !s.is_empty()).map(str::to_string).collect()),
        REG_DWORD if b.len() == 4 => RegData::Dword(u32::from_le_bytes([b[0], b[1], b[2], b[3]])),
        REG_QWORD if b.len() == 8 => RegData::Qword(u64::from_le_bytes(b.try_into().unwrap_or([0; 8]))),
        REG_BINARY => RegData::Binary(b.to_vec()),
        k => RegData::Other { kind: k, bytes: b.to_vec() },
    };
    // Lossy UTF-16 or noncanonical terminators must never be normalized by an Undo.
    if matches!(value, RegData::Sz(_) | RegData::ExpandSz(_)) && encode(&value).1 != b {
        return RegData::Other { kind, bytes: b.to_vec() };
    }
    value
}

fn encode(d: &RegData) -> (u32, Vec<u8>) {
    let text = |s: &str| s.encode_utf16().chain(std::iter::once(0)).flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
    match d {
        RegData::Sz(s) => (REG_SZ, text(s)),
        RegData::ExpandSz(s) => (REG_EXPAND_SZ, text(s)),
        RegData::MultiSz(v) => {
            let mut b: Vec<u8> = v.iter().flat_map(|s| text(s)).collect();
            b.extend_from_slice(&[0, 0]);
            (REG_MULTI_SZ, b)
        }
        RegData::Dword(n) => (REG_DWORD, n.to_le_bytes().to_vec()),
        RegData::Qword(n) => (REG_QWORD, n.to_le_bytes().to_vec()),
        RegData::Binary(b) => (REG_BINARY, b.clone()),
        RegData::Other { kind, bytes } => (*kind, bytes.clone()),
    }
}

impl Registry for Hklm {
    fn value(&self, key: &str, name: &str) -> Result<Option<RegData>> {
        let Some(k) = self.open(key, KEY_QUERY_VALUE)? else { return Ok(None) };
        let n = wide(name);
        let mut buf = vec![0u8; 512];
        loop {
            let mut kind = 0u32;
            let mut len = buf.len() as u32;
            // SAFETY: buf/len describe a writable buffer; n is NUL-terminated.
            let rc = unsafe { RegQueryValueExW(k.0, n.as_ptr(), std::ptr::null(), &mut kind, buf.as_mut_ptr(), &mut len) };
            match rc {
                0 => return Ok(Some(decode(kind, &buf[..len as usize]))),
                ERROR_FILE_NOT_FOUND => return Ok(None),
                ERROR_MORE_DATA if len as usize > buf.len() && len <= 1 << 20 => buf.resize(len as usize, 0),
                rc => return Err(reg_err(&format!("reading {key}\\{name}"), rc)),
            }
        }
    }

    fn values(&self, key: &str) -> Result<Vec<(String, RegData)>> {
        let Some(k) = self.open(key, KEY_QUERY_VALUE)? else { return Ok(Vec::new()) };
        let mut out = Vec::new();
        let mut i = 0u32;
        let mut name = vec![0u16; 16_384];
        let mut data = vec![0u8; 4096];
        loop {
            let mut name_len = name.len() as u32;
            let mut data_len = data.len() as u32;
            let mut kind = 0u32;
            // SAFETY: both buffers and their lengths are valid and writable.
            let rc = unsafe {
                RegEnumValueW(k.0, i, name.as_mut_ptr(), &mut name_len, std::ptr::null(), &mut kind, data.as_mut_ptr(), &mut data_len)
            };
            match rc {
                0 => {
                    out.push((String::from_utf16(&name[..name_len as usize]).map_err(|_| Error::invalid("invalid registry value name"))?, decode(kind, &data[..data_len as usize])));
                    i += 1;
                }
                ERROR_MORE_DATA if data_len as usize > data.len() && data_len <= 1 << 20 => data.resize(data_len as usize, 0),
                ERROR_NO_MORE_ITEMS => return Ok(out),
                rc => return Err(reg_err(&format!("listing {key}"), rc)),
            }
        }
    }

    fn subkeys(&self, key: &str) -> Result<Vec<String>> {
        let Some(k) = self.open(key, KEY_ENUMERATE_SUB_KEYS)? else { return Ok(Vec::new()) };
        let mut out = Vec::new();
        let mut name = vec![0u16; 256];
        for i in 0.. {
            let mut len = name.len() as u32;
            // SAFETY: name/len describe a writable buffer; the class and time are not asked for.
            let rc = unsafe {
                RegEnumKeyExW(k.0, i, name.as_mut_ptr(), &mut len, std::ptr::null(), std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut())
            };
            match rc {
                0 => out.push(String::from_utf16(&name[..len as usize]).map_err(|_| Error::invalid("invalid registry key name"))?),
                ERROR_NO_MORE_ITEMS => break,
                rc => return Err(reg_err(&format!("listing {key}"), rc)),
            }
        }
        Ok(out)
    }

    fn set(&mut self, key: &str, name: &str, data: &RegData) -> Result<()> {
        let k = wide(&self.path(key));
        let mut h: HKEY = std::ptr::null_mut();
        // SAFETY: k is NUL-terminated; h receives the handle; no class, default security.
        let rc = unsafe {
            RegCreateKeyExW(self.root, k.as_ptr(), 0, std::ptr::null(), REG_OPTION_NON_VOLATILE, KEY_SET_VALUE | KEY_WOW64_64KEY,
                std::ptr::null(), &mut h, std::ptr::null_mut())
        };
        if rc != 0 {
            return Err(reg_err(&format!("opening {key} to write"), rc));
        }
        let h = Key(h);
        let (kind, bytes) = encode(data);
        let n = wide(name);
        // SAFETY: bytes is a valid buffer of the given length.
        let rc = unsafe { RegSetValueExW(h.0, n.as_ptr(), 0, kind, bytes.as_ptr(), bytes.len() as u32) };
        if rc != 0 {
            return Err(reg_err(&format!("writing {key}\\{name}"), rc));
        }
        Ok(())
    }

    fn delete(&mut self, key: &str, name: &str) -> Result<()> {
        let Some(k) = self.open(key, KEY_SET_VALUE)? else { return Ok(()) };
        let n = wide(name);
        // SAFETY: n is NUL-terminated.
        match unsafe { RegDeleteValueW(k.0, n.as_ptr()) } {
            0 | ERROR_FILE_NOT_FOUND => Ok(()),
            rc => Err(reg_err(&format!("removing {key}\\{name}"), rc)),
        }
    }

    fn delete_key(&mut self, key: &str) -> Result<()> {
        let k = wide(&self.path(key));
        // SAFETY: k is NUL-terminated.
        match unsafe { RegDeleteKeyExW(self.root, k.as_ptr(), KEY_WOW64_64KEY, 0) } {
            0 | ERROR_FILE_NOT_FOUND => Ok(()),
            rc => Err(reg_err(&format!("removing {key}"), rc)),
        }
    }
}

/// Serialize elevated helpers across sessions. A pre-existing object can only cause refusal.
/// This is a one-shot process: the handle stays open through all reads, writes and recovery.
pub(super) fn run_serialized(bytes: &[u8]) -> super::Exit {
    use windows_sys::Win32::Foundation::ERROR_ALREADY_EXISTS;
    use windows_sys::Win32::System::Threading::CreateMutexW;
    let name = wide(r"Global\KilnDoctorRegistryRepair");
    // SAFETY: terminated name, default security. We use exclusive creation, not mutex ownership.
    let handle = unsafe { CreateMutexW(std::ptr::null(), 0, name.as_ptr()) };
    if handle.is_null() {
        return super::Exit::Failed;
    }
    // SAFETY: read the status of CreateMutexW before calling anything else.
    let result = if unsafe { GetLastError() } == ERROR_ALREADY_EXISTS {
        super::Exit::Refused
    } else {
        super::run_plan(bytes, &mut Hklm::new(), &crate::util::now_rfc3339()).0
    };
    // SAFETY: valid handle from CreateMutexW, closed once.
    unsafe { CloseHandle(handle) };
    result
}

/// Start this launcher with the checked plan as one hex argument and await its exit code.
pub fn run_elevated(exe: &Path, choice: &str, plan: &super::Plan) -> Result<Elevated> {
    use windows_sys::Win32::System::Threading::{GetExitCodeProcess, INFINITE, WaitForSingleObject};
    use windows_sys::Win32::UI::Shell::{SEE_MASK_NOASYNC, SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW, ShellExecuteExW};
    use windows_sys::Win32::UI::WindowsAndMessaging::SW_HIDE;
    use std::os::windows::ffi::OsStrExt;
    let verb = wide("runas");
    let file: Vec<_> = exe.as_os_str().encode_wide().chain(std::iter::once(0)).collect();
    let encoded = crate::hash::hex(&plan.to_bytes());
    super::helper_plan(choice, &encoded).ok_or_else(|| Error::invalid("This repair needs the matching confirmation."))?;
    let params = wide(&format!("{} {choice} {encoded}", super::HELPER_ARG));
    let mut info = SHELLEXECUTEINFOW {
        cbSize: std::mem::size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC,
        lpVerb: verb.as_ptr(),
        lpFile: file.as_ptr(),
        lpParameters: params.as_ptr(),
        nShow: SW_HIDE,
        ..Default::default()
    };
    // SAFETY: info is fully initialised; its strings outlive the call.
    if unsafe { ShellExecuteExW(&mut info) } == 0 {
        // SAFETY: plain call.
        let err = unsafe { GetLastError() };
        if err == ERROR_CANCELLED {
            return Ok(Elevated::Declined);
        }
        return Err(Error::new(ErrorCode::Permission, format!("Windows did not start Kiln Doctor's helper (error {err})")));
    }
    if info.hProcess.is_null() {
        return Err(Error::new(ErrorCode::Internal, "Windows started Kiln Doctor's helper without a process handle"));
    }
    let mut code = 0u32;
    // SAFETY: hProcess is a valid process handle (SEE_MASK_NOCLOSEPROCESS); it is closed once below.
    let known = unsafe {
        let ok = WaitForSingleObject(info.hProcess, INFINITE) == 0 && GetExitCodeProcess(info.hProcess, &mut code) != 0;
        CloseHandle(info.hProcess);
        ok
    };
    if !known {
        return Err(Error::new(ErrorCode::Io, "Could not confirm the helper result. Check the Windows settings again."));
    }
    Ok(Elevated::Exited(code))
}

#[cfg(test)]
mod tests {
    //! The registry code against a scratch key under HKCU (never HKLM): every type round trips, listing, removal, and a
    //! whole fix and its undo through `run_plan`.
    use super::super::*;
    use super::Hklm;
    use windows_sys::Win32::System::Registry::{HKEY_CURRENT_USER, RegDeleteTreeW};

    struct Scratch(String);

    impl Drop for Scratch {
        fn drop(&mut self) {
            let k = super::wide(&self.0);
            // SAFETY: k is NUL-terminated; only this test's scratch key under HKCU is removed.
            let status = unsafe { RegDeleteTreeW(HKEY_CURRENT_USER, k.as_ptr()) };
            if !std::thread::panicking() {
                assert_eq!(status, 0, "remove HKCU scratch tree");
            }
        }
    }

    fn scratch(name: &str) -> (Scratch, Hklm) {
        let prefix = format!(r"Software\KilnDoctorTest-{name}-{}", request_id());
        (Scratch(prefix.clone()), Hklm::under(HKEY_CURRENT_USER, &prefix))
    }

    #[test]
    fn windows_registry_round_trips_every_type_under_a_scratch_key() {
        for bad in [&[0x41u8, 0][..], &[0, 0xd8, 0, 0], &[1], &[0, 0, 0, 0]] {
            assert!(matches!(super::decode(super::REG_SZ, bad), RegData::Other { .. }));
        }
        let (_s, mut reg) = scratch("types");
        let key = r"A\B";
        let all = [
            ("sz", RegData::Sz("C:\\Tools\\dbg.exe".into())),
            ("expand", RegData::ExpandSz("%SystemRoot%\\x".into())),
            ("multi", RegData::MultiSz(vec!["one".into(), "two".into()])),
            ("dword", RegData::Dword(0x100)),
            ("qword", RegData::Qword(PREFER_SYSTEM32_ON)),
            ("binary", RegData::Binary(vec![0, 0, 0, 0, 0, 0, 0, 0x10])),
        ];
        assert_eq!(reg.value(key, "sz").unwrap(), None, "a missing key reads as nothing");
        assert!(reg.values(key).unwrap().is_empty());
        for (n, d) in &all {
            reg.set(key, n, d).unwrap();
            assert_eq!(reg.value(key, n).unwrap().as_ref(), Some(d), "{n}");
        }
        assert_eq!(reg.values(key).unwrap().len(), all.len());
        assert_eq!(reg.subkeys("A").unwrap(), ["B"]);
        reg.delete(key, "sz").unwrap();
        reg.delete(key, "sz").unwrap();
        assert_eq!(reg.value(key, "sz").unwrap(), None);
        reg.set(r"A\B\C", "record", &RegData::Sz("{}".into())).unwrap();
        reg.delete_key(r"A\B\C").unwrap();
        assert!(reg.subkeys(key).unwrap().is_empty());
    }

    #[test]
    fn windows_registry_runs_a_fix_and_its_undo_under_a_scratch_key() {
        let (_s, mut reg) = scratch("plan");
        let exe = r"C:\Games\Steam\steamapps\common\Enshrouded\enshrouded.exe";
        reg.set(IFEO, "Debugger", &RegData::Sz(r"C:\Tools\dbg.exe".into())).unwrap();
        reg.set(IFEO, "MitigationOptions", &RegData::Binary(vec![0, 0, 0, 0, 0, 2, 0, 0x10])).unwrap();
        let s = scan(&reg, exe, &Choices::default()).unwrap();
        assert_eq!(s.findings.iter().map(|f| f.id.as_str()).collect::<Vec<_>>(), ["ifeo-debugger", "mitigation-prefer-system32"]);
        let f = &s.findings[1];
        let request = request_id();
        let plan = plan_for(&s, &f.id, &f.token, exe, &request).unwrap();
        assert_eq!(run_plan(&plan.to_bytes(), &mut reg, "2026-12-12T00:00:00Z").0, Exit::Done);
        assert_eq!(reg.value(IFEO, "MitigationOptions").unwrap(), Some(RegData::Binary(vec![0, 0, 0, 0, 0, 2, 0, 0])), "CFG's bits stay");
        assert_eq!(undo_records(&reg).unwrap().len(), 1);
        let undo = Plan::Undo { request: request_id(), record: request, digest: undo_records(&reg).unwrap()[0].token() };
        assert_eq!(run_plan(&undo.to_bytes(), &mut reg, "2026-12-12T00:01:00Z").0, Exit::Done);
        assert_eq!(reg.value(IFEO, "MitigationOptions").unwrap(), Some(RegData::Binary(vec![0, 0, 0, 0, 0, 2, 0, 0x10])));
        assert!(undo_records(&reg).unwrap().is_empty());
    }
}
