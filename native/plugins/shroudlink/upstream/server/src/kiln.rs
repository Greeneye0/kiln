// SPDX-License-Identifier: MIT
//! kiln: shroudlink's server core as a Kiln plugin (`<game>/kiln/plugins/kiln-shroudlink.dll`). Kiln's own file, added
//! to the vendored core (docs/kiln/engines/shroudlink.md). In place of the `steam_api64.dll` proxy:
//!
//! 1. `kiln_plugin_early` hands shroudlink's EML data mods (bigger stacks/chests) to kiln-eml, the one writer of game
//!    data (`kiln_eml.h`: `kiln_eml_service(1)->add_mod`);
//! 2. `kiln_plugin_main` + `on_ready`: finds the mods (the profile's `mods.shroudlink` list, then `shroudlink_mods/`,
//!    the rule of every Kiln engine plugin), steps aside when a real shroudlink core runs in this process, and starts
//!    the core unchanged (`crate::start`) on its own thread, as its DllMain does;
//! 3. mirrors shroudlink's log into kiln.log (`[shroudlink] ...`) and writes `kiln/state/shroudlink.json`.
//!
//! Only the KilnApi fields used here are declared, in the order of native/core/abi/kiln_api.h.

use std::ffi::c_void;
use std::path::{Path, PathBuf};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::sync::atomic::{AtomicPtr, AtomicU64, Ordering};
use std::sync::Mutex;

use serde_json::{json, Value};
use windows_sys::Win32::Foundation::HMODULE;
use windows_sys::Win32::System::LibraryLoader::{GetModuleFileNameW, GetModuleHandleW, GetProcAddress};
use windows_sys::Win32::System::ProcessStatus::K32EnumProcessModules;
use windows_sys::Win32::System::Threading::GetCurrentProcess;

use crate::{hooks, plugins};

pub const PLUGIN_ID: &str = "kiln-shroudlink";
pub const PLUGIN_VERSION: &str = concat!(env!("CARGO_PKG_VERSION"), "+kiln.1");

pub(crate) const KILN_OK: i32 = 0;
pub(crate) const KILN_ERR_UNAVAILABLE: i32 = 3;
const LOG_ERROR: i32 = 1;
const LOG_WARN: i32 = 2;
const LOG_INFO: i32 = 3;
const PATH_GAME: i32 = 0;
const PATH_KILN: i32 = 1;
const PATH_DATA: i32 = 4;
const PATH_STATE: i32 = 7;
const PROFILE_LEGACY: u32 = 0;
const PROFILE_NO_MODS: u32 = 3;
const PROFILE_INVALID: u32 = 4;
/// The key of shroudlink's mods in a Kiln profile (`mods.shroudlink`), as `mods.greeneye` for Greeneye.
pub const ENGINE: &str = "shroudlink";

#[repr(C)]
#[derive(Clone, Copy)]
pub struct KilnStr {
    pub(crate) ptr: *const u8,
    pub(crate) len: usize,
}

impl KilnStr {
    pub(crate) fn of(s: &str) -> Self {
        Self { ptr: s.as_ptr(), len: s.len() }
    }
    pub(crate) fn lit(s: &'static str) -> Self {
        Self::of(s)
    }
    pub(crate) unsafe fn text(self) -> String {
        if self.ptr.is_null() || self.len == 0 {
            return String::new();
        }
        String::from_utf8_lossy(std::slice::from_raw_parts(self.ptr, self.len)).into_owned()
    }
}

pub(crate) type Fp = *const c_void;
/// `KilnApi.constant`: a layout constant of Kiln's sigdb for the running game build (kiln_api.h)
type ConstantFn = unsafe extern "C" fn(KilnStr, *mut i64) -> i32;
/// `KilnApi.symbol`: the absolute address of a sigdb symbol for the running game build (kiln_api.h)
type SymbolFn = unsafe extern "C" fn(KilnStr, *mut usize) -> i32;

#[repr(C)]
pub struct KilnApi {
    size: u32,
    abi_version: u32,
    version: Fp,
    log: Option<unsafe extern "C" fn(u64, i32, KilnStr)>,
    build_info: Fp,
    feature: Fp,
    path: Option<unsafe extern "C" fn(i32, *mut u8, usize, *mut usize) -> i32>,
    owner_create: Fp,
    owner_revoke: Fp,
    pub(crate) subscribe_tick: Option<unsafe extern "C" fn(u64, i32, crate::kiln_svc::TickFn, *mut c_void, *mut u64) -> i32>,
    pub(crate) unsubscribe: Option<unsafe extern "C" fn(u64) -> i32>,
    pub(crate) post: Option<unsafe extern "C" fn(u64, unsafe extern "C" fn(*mut c_void), *mut c_void) -> i32>,
    pub(crate) on_tick_thread: Option<unsafe extern "C" fn() -> bool>,
    tick_info: Fp,
    subscribe_log: Fp,
    symbol: Option<SymbolFn>,
    pub(crate) constant: Option<ConstantFn>,
    pub(crate) service: Option<unsafe extern "C" fn(KilnStr, u32) -> *const c_void>,
    register_service: Fp,
    pub(crate) server_world: Option<unsafe extern "C" fn() -> usize>,
    pub(crate) singleton: Option<unsafe extern "C" fn(usize, KilnStr) -> usize>,
    side: Option<unsafe extern "C" fn() -> u32>,
}

#[repr(C)]
pub struct KilnPluginInfo {
    size: u32,
    id: KilnStr,
    version: KilnStr,
    on_unload: Option<unsafe extern "C" fn(*mut c_void)>,
    user: *mut c_void,
    on_ready: Option<unsafe extern "C" fn(*mut c_void)>,
}

#[repr(C)]
pub(crate) struct KilnServiceHeader {
    pub(crate) size: u32,
    pub(crate) version: u32,
}

#[repr(C)]
struct KilnProfileApi {
    header: KilnServiceHeader,
    mode: Option<unsafe extern "C" fn() -> u32>,
    id: Option<unsafe extern "C" fn() -> KilnStr>,
    name: Fp,
    generation: Fp,
    count: Fp,
    get: Fp,
    dropins: Fp,
    config_dir: Fp,
    data_dir: Fp,
    json: Option<unsafe extern "C" fn() -> KilnStr>,
}

/// kiln_eml.h KilnEmlApi v1 (the table only: kiln-eml is GPL and never linked)
#[repr(C)]
struct KilnEmlApi {
    header: KilnServiceHeader,
    add_mod: Option<unsafe extern "C" fn(KilnStr, KilnStr) -> i32>,
    phase: Option<unsafe extern "C" fn() -> u32>,
    state_json: Fp,
}

static API: AtomicPtr<KilnApi> = AtomicPtr::new(std::ptr::null_mut());
static OWNER: AtomicU64 = AtomicU64::new(0);

/// kiln: the owner Kiln gave this plugin (kiln_plugin_main), 0 before.
pub(crate) fn owner() -> u64 {
    OWNER.load(Ordering::Relaxed)
}

pub(crate) fn api() -> Option<&'static KilnApi> {
    unsafe { API.load(Ordering::Acquire).as_ref() }
}

/// kiln.items v3+ (native/core/abi/services/kiln_items.h): the table up to `container_name`, the 18th function after
/// the header (give, take, cancel, cancel_owner, read, find_inventories, item_count, item_at, item_info, find_item,
/// item_id_of_guid, status, fuel, fuel_read, fuel_keep, fuel_keep_end, move, container_name).
#[repr(C)]
struct KilnItemsApi {
    header: KilnServiceHeader,
    #[allow(dead_code)] // only its size matters
    before: [Fp; 17],
    container_name: Option<unsafe extern "C" fn(u32, *mut u8, u32, *mut u32) -> i32>,
}
pub(crate) const KILN_ERR_NOT_FOUND: i32 = 2;

/// kiln.start_guard v1 (native/core/abi/services/kiln_start_guard.h): what is about to start, and the table up to `end`.
#[repr(C)]
struct KilnStartMod {
    size: u32,
    flags: u32,
    kind: KilnStr,
    id: KilnStr,
    name: KilnStr,
    files: *const KilnStr,
    file_count: u32,
    reserved: u32,
    fingerprint: KilnStr,
    needed_by: *const KilnStr,
    needed_by_count: u32,
    reserved2: u32,
}
#[repr(C)]
struct KilnStartGuardApi {
    header: KilnServiceHeader,
    begin: Option<unsafe extern "C" fn(*const KilnStartMod, *mut u64, *mut u32) -> i32>,
    end: Option<unsafe extern "C" fn(u64) -> i32>,
}

/// begin's skip 2 (KILN_START_SKIPPED_CUT_OFF); anything else but 0 is a crash.
const SKIPPED_CUT_OFF: u32 = 2; // kiln-game-value: not a game value: a number of Kiln's own interface

/// One mod DLL's start, written down for Kiln's crash guard while this lives. `skipped`: why it must not be loaded.
/// Without the service (an older kiln-core) every DLL simply loads.
pub(crate) struct StartMark {
    end: Option<unsafe extern "C" fn(u64) -> i32>,
    ticket: u64,
    pub(crate) skipped: Option<&'static str>,
}

/// The id a mod DLL's start is written down under: its file stem, with the folder's name before it when another of the mod
/// DLLs (`all`) has the same stem, so that a crash of one is not taken for the other's.
fn start_id(dll: &Path, all: &[PathBuf]) -> String {
    let stem = |p: &Path| p.file_stem().unwrap_or_default().to_string_lossy().into_owned();
    let own = stem(dll);
    let twin = all.iter().any(|p| p.as_path() != dll && stem(p.as_path()).eq_ignore_ascii_case(&own));
    match dll.parent().and_then(Path::file_name) {
        Some(folder) if twin => format!("{}/{own}", folder.to_string_lossy()),
        _ => own,
    }
}

impl StartMark {
    pub(crate) fn new(dll: &Path, all: &[PathBuf]) -> Self {
        let mut mark = StartMark { end: None, ticket: 0, skipped: None };
        let Some(service) = api().and_then(|a| a.service) else { return mark };
        let table = unsafe { service(KilnStr::lit("kiln.start_guard"), 1) }.cast::<KilnStartGuardApi>();
        if !unsafe { service_usable(table.cast(), std::mem::size_of::<KilnStartGuardApi>()) } { return mark; }
        let Some(KilnStartGuardApi { begin: Some(begin), end: Some(end), .. }) = (unsafe { table.as_ref() }) else { return mark };
        let id = start_id(dll, all);
        let path = dll.display().to_string();
        let files = [KilnStr::of(&path)];
        let what = KilnStartMod {
            size: std::mem::size_of::<KilnStartMod>() as u32,
            flags: 0,
            kind: KilnStr::lit("shroudlink"),
            id: KilnStr::of(&id),
            name: KilnStr::of(&id),
            files: files.as_ptr(),
            file_count: 1,
            reserved: 0,
            fingerprint: KilnStr::lit(""),
            needed_by: std::ptr::null(),
            needed_by_count: 0,
            reserved2: 0,
        };
        let mut skip = 0u32;
        if unsafe { begin(&what, &mut mark.ticket, &mut skip) } != 0 {
            mark.ticket = 0;
            skip = 0;
        }
        mark.skipped = match skip {
            0 => None,
            SKIPPED_CUT_OFF => Some("skipped, its start was cut off twice (the game crashed, was closed or was ended)"),
            _ => Some("skipped, the game crashed while it was starting"),
        };
        mark.end = Some(*end);
        mark
    }
}

impl Drop for StartMark {
    fn drop(&mut self) {
        if let Some(end) = self.end.filter(|_| self.ticket != 0) {
            unsafe { end(self.ticket) };
        }
    }
}
static ITEMS: std::sync::OnceLock<usize> = std::sync::OnceLock::new();
static NAMES_SAID: std::sync::atomic::AtomicU8 = std::sync::atomic::AtomicU8::new(0);

fn items() -> Option<&'static KilnItemsApi> {
    let table = *ITEMS.get_or_init(|| {
        let Some(a) = api() else { return 0 };
        let t = unsafe { (a.service.unwrap())(KilnStr::lit("kiln.items"), 3) } as *const KilnItemsApi;
        let ok = unsafe { service_usable(t.cast(), std::mem::size_of::<KilnItemsApi>()) && (*t).header.version >= 3 && (*t).container_name.is_some() };
        if ok { t as usize } else { 0 }
    });
    unsafe { (table as *const KilnItemsApi).as_ref() }
}

/// The name kiln.items reads from the game's string table for `entity`, when it is the one whose key (its FNV-1a 64)
/// is `key`. None when Kiln cannot answer here (no service, the feature off, not on the server world's tick thread) or
/// answers differently: shroudlink's own name index answers then. The first answer of each kind is logged.
pub(crate) fn container_name(entity: u32, key: u64) -> Option<String> {
    let say = |bit: u8, text: &str| {
        if NAMES_SAID.fetch_or(bit, Ordering::Relaxed) & bit == 0 {
            chestsort_common::log!("{text}");
        }
    };
    let Some(f) = items().and_then(|t| t.container_name) else {
        say(1, "chest names: no kiln.items v3 here: shroudlink's name index looks for them");
        return None;
    };
    let mut buf = [0u8; 512];
    let mut len = 0u32;
    let rc = unsafe { f(entity, buf.as_mut_ptr(), buf.len() as u32, &mut len) };
    if rc != KILN_OK {
        if rc != KILN_ERR_NOT_FOUND {
            say(2, &format!("chest names: kiln.items cannot read them here (result {rc}): shroudlink's name index looks for them"));
        }
        return None;
    }
    let text = &buf[..(len as usize).min(buf.len() - 1)];
    if crate::names::fnv1a64(text) != key {
        say(4, "chest names: kiln.items answered a name that is not the object's key: shroudlink's name index looks for it");
        return None;
    }
    say(8, "chest names: read from kiln.items (the game's string table), no memory sweep");
    String::from_utf8(text.to_vec()).ok()
}

/// kiln: sigdb's name of `keen::ItemInfo.flags` (bit 1 `HasPIDE`). Kiln captures it per game build from the game's own
/// HasPIDE test in its give function (items/InventoryAddItems, the function shroudlink's `give_items` calls): +0x5d8 on
/// server 26430253 and client 26430625, +0x5dc on server 27054986, whose ItemInfo grew by 4 bytes before the field.
pub(crate) const ITEM_FLAGS: &str = "items/item.flags";
// kiln: kiln.types v1 prefix and records (native/core/abi/services/kiln_types.h). Validate the sigdb capture against
// this build's actual field and struct size, not a loose upper bound that can admit reads beyond ItemInfo.
#[repr(C)]
struct KilnTypesApi {
    header: KilnServiceHeader,
    before: [Fp; 4], // status, type_count, type_at, type_by_hash
    type_by_name: Option<unsafe extern "C" fn(KilnStr) -> *const c_void>,
    type_info: Option<unsafe extern "C" fn(*const c_void, *mut KilnTypeInfo) -> i32>,
    type_field: Option<unsafe extern "C" fn(*const c_void, u32, *mut KilnTypeField) -> i32>,
}

#[repr(C)]
struct KilnTypeInfo {
    size: u32,
    index: u32,
    name: KilnStr,
    qualified_name: KilnStr,
    type_size: u32,
    alignment: u16,
    kind: u8,
    flags: u8,
    hash: u32,
    field_count: u32,
    inner: Fp,
    defaults: Fp,
}

#[repr(C)]
struct KilnTypeField {
    name: KilnStr,
    type_: Fp,
    offset: u64,
}

/// A reflected field: its type's size, its offset in that type and its own size (kiln.types).
#[derive(Clone, Copy, Debug, PartialEq)]
struct ItemFlagsLayout {
    size: u32,
    offset: u64,
    width: u32,
}

unsafe fn item_flags_layout(types: *const KilnTypesApi) -> Option<ItemFlagsLayout> {
    field_layout(types, "keen::ItemInfo", "flags")
}

/// kiln: a reflected field of this game build (kiln.types): its type's size, its offset and its own size.
unsafe fn field_layout(types: *const KilnTypesApi, type_name: &str, field_name: &str) -> Option<ItemFlagsLayout> {
    if !service_usable(types.cast(), std::mem::size_of::<KilnTypesApi>()) { return None; }
    let (by_name, info, field) = ((*types).type_by_name?, (*types).type_info?, (*types).type_field?);
    let item = by_name(KilnStr::of(type_name));
    if item.is_null() { return None; }
    let mut item_info: KilnTypeInfo = std::mem::zeroed();
    item_info.size = std::mem::size_of::<KilnTypeInfo>() as u32;
    if info(item, &mut item_info) != KILN_OK { return None; }
    for index in 0..item_info.field_count {
        let mut f: KilnTypeField = std::mem::zeroed();
        if field(item, index, &mut f) != KILN_OK { return None; }
        if f.name.text() != field_name { continue; }
        if f.type_.is_null() { return None; }
        let mut field_info: KilnTypeInfo = std::mem::zeroed();
        field_info.size = std::mem::size_of::<KilnTypeInfo>() as u32;
        if info(f.type_, &mut field_info) != KILN_OK { return None; }
        return Some(ItemFlagsLayout { size: item_info.type_size, offset: f.offset, width: field_info.type_size });
    }
    None
}

pub(crate) const INVENTORY_SETUP: &str = "keen::ecs::InventorySetup";
pub(crate) const SLOT_SELECTION: &str = "keen::ecs::SlotSelection";

/// kiln: where game.rs reads `InventorySetup.isInitialized` and `SlotSelection.actionbarEntityIds` on this game build
/// (kiln.types v1, checked service prefix). Missing, of another size or outside its type: an error (the inventory
/// feature is off with it), never a guessed offset.
pub(crate) fn inventory_layout() -> Result<crate::game::Layout, String> {
    let a = api();
    let types = unsafe { a.and_then(|a| a.service).map(|service| service(KilnStr::lit("kiln.types"), 1).cast::<KilnTypesApi>()) };
    inventory_layout_from(|t, f| unsafe { types.and_then(|types| field_layout(types, t, f)) })
}

fn inventory_layout_from(field: impl Fn(&str, &str) -> Option<ItemFlagsLayout>) -> Result<crate::game::Layout, String> {
    let fits = |f: &ItemFlagsLayout, width: u32| f.width == width && f.offset.checked_add(width as u64).is_some_and(|end| end <= f.size as u64);
    let setup = field(INVENTORY_SETUP, "isInitialized").filter(|f| fits(f, 1))
        .ok_or_else(|| format!("kiln.types has no 1-byte {INVENTORY_SETUP}.isInitialized on this game build"))?;
    let bar = field(SLOT_SELECTION, "actionbarEntityIds").filter(|f| fits(f, 8))
        .ok_or_else(|| format!("kiln.types has no 8-byte {SLOT_SELECTION}.actionbarEntityIds (two entity ids) on this game build"))?;
    Ok(crate::game::Layout { setup_initialized: setup.offset as usize, actionbar: bar.offset as usize })
}

/// kiln: the address of a sigdb symbol on this game build (Kiln's sigdb resolves `name` once, against the game file).
pub(crate) fn symbol(name: &str) -> Result<usize, String> {
    unsafe { symbol_from(api().and_then(|a| a.symbol), name) }
}

unsafe fn symbol_from(symbol: Option<SymbolFn>, name: &str) -> Result<usize, String> {
    let Some(symbol) = symbol else { return Err("this Kiln core has no symbol lookup".into()) };
    let mut at = 0usize;
    let rc = symbol(KilnStr::of(name), &mut at);
    if rc != KILN_OK || at == 0 {
        return Err(format!("Kiln's sigdb has no {name} on this game build"));
    }
    Ok(at)
}

/// The byte offset of `keen::ItemInfo.flags` on this game build, from Kiln's sigdb and checked against its reflection.
pub(crate) fn item_flags() -> Result<usize, String> {
    let a = api();
    let layout = unsafe {
        a.and_then(|a| a.service).and_then(|service| item_flags_layout(service(KilnStr::lit("kiln.types"), 1).cast()))
    };
    unsafe { item_flags_from(a.and_then(|a| a.constant), layout) }
}

unsafe fn item_flags_from(constant: Option<ConstantFn>, layout: Option<ItemFlagsLayout>) -> Result<usize, String> {
    let Some(constant) = constant else { return Err("this Kiln core has no constant lookup".into()) };
    let mut at = 0i64;
    let rc = constant(KilnStr::lit(ITEM_FLAGS), &mut at);
    if rc != KILN_OK {
        return Err(format!("Kiln's sigdb has no {ITEM_FLAGS} for this game build (result {rc})"));
    }
    let Some(layout) = layout else { return Err("kiln.types has no ItemInfo.flags layout for this game build".into()) };
    if at < 0 || layout.width != 4 || layout.offset.checked_add(4).is_none_or(|end| end > layout.size as u64) || at as u64 != layout.offset {
        return Err(format!("Kiln's sigdb {ITEM_FLAGS} = {at:#x} disagrees with reflected ItemInfo.flags (+{:#x}, {} bytes, ItemInfo {} bytes)", layout.offset, layout.width, layout.size));
    }
    Ok(at as usize)
}

fn klog(level: i32, text: &str) {
    if let Some(a) = api() {
        let line = format!("[shroudlink] {text}");
        unsafe { (a.log.unwrap())(OWNER.load(Ordering::Relaxed), level, KilnStr::of(&line)) };
    }
}

/// Every line shroudlink writes to shroudlink.log also goes to kiln.log.
fn sink(line: &str) {
    let level = if line.starts_with("PANIC") || line.starts_with("CRASH") { LOG_ERROR } else if line.contains(" off: ") { LOG_WARN } else { LOG_INFO };
    klog(level, line.strip_prefix("shroudlink: ").unwrap_or(line));
}

fn kiln_path(kind: i32) -> Option<PathBuf> {
    let a = api()?;
    let mut buf = vec![0u8; 2048];
    let mut n = 0usize;
    if unsafe { (a.path.unwrap())(kind, buf.as_mut_ptr(), buf.len(), &mut n) } != KILN_OK || n == 0 || n > buf.len() {
        return None;
    }
    buf.truncate(n);
    Some(PathBuf::from(String::from_utf8_lossy(&buf).into_owned()))
}

fn side_name() -> &'static str {
    match api() {
        // `side` was appended to KilnApi; an older core is server-only
        Some(a) if unsafe { (a.side.unwrap())() } == 1 => "client",
        _ => "server",
    }
}

fn profile() -> Option<&'static KilnProfileApi> {
    let a = api()?;
    let p = unsafe { (a.service.unwrap())(KilnStr::lit("kiln.profile"), 1) } as *const KilnProfileApi;
    if !unsafe { service_usable(p.cast(), std::mem::size_of::<KilnProfileApi>()) } { return None; }
    let p = unsafe { p.as_ref()? };
    (p.mode.is_some() && p.id.is_some() && p.json.is_some()).then_some(p)
}

// ---- the mod list -------------------------------------------------------------------------------------------------

/// kiln: hold the path open while reading/copying it. Ancestors above the authorized root may be links; the root
/// and everything below it may not. Final handle paths must still agree (also under Wine's drive mappings).
pub(crate) struct CheckedPath(Vec<OwnedHandle>);
// kiln: the running loader keeps its automatic dropin boundary pinned across discovery, copying and hot reload.
// Only directories are held here: DLL contents remain replaceable between loads. The core's hooks run until exit.
static DROPIN_GUARD: Mutex<Option<CheckedPath>> = Mutex::new(None);
pub(crate) fn safe_path_syntax(path: &Path) -> bool {
    let Some(s) = path.to_str() else { return false };
    if s.contains('\0') || !path.is_absolute() || s.starts_with("\\\\?\\") || s.starts_with("\\\\.\\") { return false; }
    s.split(['\\', '/']).enumerate().all(|(i, p)| {
        p.is_empty() || (i == 0 && p.len() == 2 && p.as_bytes()[0].is_ascii_alphabetic() && p.ends_with(':')) ||
        (p != "." && p != ".." && !p.contains(':') && !p.ends_with(['.', ' ']))
    })
}
fn under_wine() -> bool {
    unsafe { GetProcAddress(GetModuleHandleW(windows_sys::w!("ntdll.dll")), b"wine_get_version\0".as_ptr()).is_some() }
}
impl CheckedPath {
    /// kiln: aliases (including hard links) must not initialize the same DLL twice.
    fn file_identity(&self) -> Option<(u32, u32, u32)> {
        use windows_sys::Win32::Storage::FileSystem::*;
        let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
        if unsafe { GetFileInformationByHandle(self.0.last()?.as_raw_handle(), &mut info) } == 0 { return None; }
        Some((info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow))
    }

    pub(crate) fn open(root: &Path, file: &Path, regular: bool) -> Option<Self> {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::*;
        use windows_sys::Win32::Foundation::{ERROR_ACCESS_DENIED, GENERIC_READ, GetLastError, INVALID_HANDLE_VALUE, SetLastError};
        if !safe_path_syntax(root) || !safe_path_syntax(file) { return None; }
        let bases: Vec<_> = root.components().collect();
        let parts: Vec<_> = file.components().collect();
        if parts.len() < bases.len() || (regular && parts.len() == bases.len()) ||
            !bases.iter().zip(&parts).all(|(a,b)| a.as_os_str().to_string_lossy().eq_ignore_ascii_case(&b.as_os_str().to_string_lossy())) { return None; }
        let mut checked = Self(Vec::new());
        let mut path = PathBuf::new();
        let mut root_handle = None;
        let mut denied_ancestor = false;
        for (i, part) in parts.iter().enumerate() {
            path.push(part.as_os_str());
            // A drive prefix alone is not an absolute path yet.
            if !path.is_absolute() { continue; }
            let wide: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
            let last_file = i + 1 == parts.len() && regular;
            let mut h = unsafe { CreateFileW(wide.as_ptr(), GENERIC_READ, FILE_SHARE_READ | if last_file { 0 } else { FILE_SHARE_WRITE },
                std::ptr::null(), OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, std::ptr::null_mut()) };
            if h == INVALID_HANDLE_VALUE && i + 1 < bases.len() && unsafe { GetLastError() } == ERROR_ACCESS_DENIED && !under_wine() {
                // kiln: NTFS holds plain ancestors while a descendant is open. Denied listing does not rule out
                // delete rights, and an attributes-only handle cannot hold a junction in place. Never downgrade one.
                h = unsafe { CreateFileW(wide.as_ptr(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE,
                    std::ptr::null(), OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, std::ptr::null_mut()) };
                let attrs = if h == INVALID_HANDLE_VALUE {
                    if unsafe { GetLastError() } != ERROR_ACCESS_DENIED { return None; }
                    unsafe { GetFileAttributesW(wide.as_ptr()) }
                } else {
                    checked.0.push(unsafe { OwnedHandle::from_raw_handle(h) });
                    let mut info = unsafe { std::mem::zeroed() };
                    if unsafe { GetFileInformationByHandle(h, &mut info) } == 0 { return None; }
                    info.dwFileAttributes
                };
                if attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT) != FILE_ATTRIBUTE_DIRECTORY { return None; }
                denied_ancestor = true;
                continue;
            }
            if h == INVALID_HANDLE_VALUE { return None; }
            checked.0.push(unsafe { OwnedHandle::from_raw_handle(h) });
            if i + 1 < bases.len() { continue; }
            if i + 1 == bases.len() { root_handle = Some(h); }
            let attr = unsafe { GetFileAttributesW(wide.as_ptr()) };
            let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
            if attr == INVALID_FILE_ATTRIBUTES || attr & FILE_ATTRIBUTE_REPARSE_POINT != 0 ||
                unsafe { GetFileInformationByHandle(h, &mut info) } == 0 || info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT != 0 ||
                (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY == 0) != last_file { return None; }
        }
        fn final_path(h: windows_sys::Win32::Foundation::HANDLE, flags: u32) -> Result<String, u32> {
            let mut buf = vec![0u16; 32768];
            unsafe { SetLastError(0) };
            let n = unsafe { GetFinalPathNameByHandleW(h, buf.as_mut_ptr(), buf.len() as u32, flags) } as usize;
            if n > 0 && n < buf.len() { Ok(String::from_utf16_lossy(&buf[..n]).to_lowercase()) }
            else { Err(if n >= buf.len() { 0 } else { unsafe { GetLastError() } }) }
        }
        let root_handle = root_handle?;
        let leaf = checked.0.last()?.as_raw_handle();
        let (base, full) = match (final_path(root_handle, FILE_NAME_NORMALIZED), final_path(leaf, FILE_NAME_NORMALIZED)) {
            (Ok(b), Ok(f)) => (b, f),
            (Err(e1), Err(e2)) if denied_ancestor && e1 == ERROR_ACCESS_DENIED && e2 == ERROR_ACCESS_DENIED =>
                (final_path(root_handle, FILE_NAME_OPENED).ok()?, final_path(leaf, FILE_NAME_OPENED).ok()?),
            (Err(e), Ok(_)) | (Ok(_), Err(e)) if denied_ancestor && e == ERROR_ACCESS_DENIED =>
                (final_path(root_handle, FILE_NAME_OPENED).ok()?, final_path(leaf, FILE_NAME_OPENED).ok()?),
            _ => return None,
        };
        if full != base && !full.starts_with(&(base.trim_end_matches('\\').to_string() + "\\")) { return None; }
        Some(checked)
    }
}

/// One profile entry of `mods.shroudlink`: a mod DLL, or a folder of mod DLLs and/or EML data mods.
#[derive(Clone, Debug, PartialEq)]
pub struct Entry {
    pub id: String,
    pub path: PathBuf,
    pub enabled: bool,
}

/// What the profile says about shroudlink (the rule of docs/kiln/engines/README.md "Where mods are found").
#[derive(Clone, Debug, PartialEq)]
pub struct Plan {
    /// false: play-once no-mods or an invalid profile, nothing loads
    pub load: bool,
    pub listed: Vec<Entry>,
    /// also read `<game>/shroudlink_mods/`
    pub read_folder: bool,
    pub note: String,
}

/// A profile path as kiln-core resolves it: '/' -> '\', relative to `<game>/kiln/`.
fn resolve(path: &str, kiln: &Path) -> PathBuf {
    let p = path.replace('/', "\\");
    let b = p.as_bytes();
    let absolute = (b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && b[2] == b'\\') || p.starts_with("\\\\");
    if absolute {
        PathBuf::from(p)
    } else {
        kiln.join(p)
    }
}

/// The plan from the profile mode and text (pure: host-tested).
pub fn plan_from(mode: Option<u32>, profile_id: &str, text: &str, kiln: &Path) -> Plan {
    let mut plan = Plan { load: true, listed: Vec::new(), read_folder: true, note: String::new() };
    let invalid = |why: &str| Plan { load: false, listed: Vec::new(), read_folder: false, note: why.into() };
    match mode {
        None => {
            plan.note = "no kiln.profile service: shroudlink_mods/ only".into();
            return plan;
        }
        Some(PROFILE_NO_MODS) => return Plan { note: "play-once no-mods: nothing loads".into(), ..invalid("") },
        Some(PROFILE_INVALID) => return invalid("the profile is invalid: nothing loads"),
        Some(PROFILE_LEGACY) => {
            plan.note = "no profile (legacy layout): shroudlink_mods/".into();
            return plan;
        }
        Some(_) => {}
    }
    let Ok(doc) = serde_json::from_str::<Value>(text) else { return invalid("the profile text is invalid: nothing loads") };
    let Some(obj) = doc.as_object() else { return invalid("the profile text is invalid: nothing loads") };
    let mods = obj.get("mods");
    if mods.is_some_and(|m| !m.is_object()) {
        return invalid("the profile's mods are invalid: nothing loads");
    }
    let list = mods.and_then(|m| m.get(ENGINE));
    if list.is_some_and(|l| !l.is_array()) {
        return invalid("the profile's shroudlink list is invalid: nothing loads");
    }
    // kiln: `"dropins": true` reads every engine's folder; a list of kinds reads the folders it names.
    let dropins = match obj.get("dropins") {
        Some(Value::Bool(b)) => *b,
        Some(Value::Array(kinds)) => kinds.iter().any(|k| k.as_str() == Some(ENGINE)),
        _ => false,
    };
    if let Some(list) = list.and_then(Value::as_array) {
        for m in list {
            let path = m.get("path").and_then(Value::as_str).filter(|p| !p.is_empty() && !p.contains('\0'));
            let id_ok = m.get("id").map_or(true, |i| i.as_str().is_some_and(|s| !s.is_empty() && !s.contains('\0')));
            let enabled_ok = m.get("enabled").map_or(true, Value::is_boolean);
            let (Some(path), true, true) = (path, id_ok, enabled_ok) else {
                return invalid("a shroudlink profile entry is invalid: nothing loads");
            };
            plan.listed.push(Entry {
                id: m.get("id").and_then(Value::as_str).unwrap_or("").to_string(),
                path: resolve(path, kiln),
                enabled: m.get("enabled").and_then(Value::as_bool).unwrap_or(true),
            });
        }
    }
    // kiln: an active profile reads shroudlink_mods/ only with drop-ins on for shroudlink, list or no list.
    plan.read_folder = dropins;
    plan.note = format!(
        "profile '{profile_id}': {} listed{}",
        plan.listed.len(),
        if plan.read_folder {
            ", plus shroudlink_mods/ (drop-ins for shroudlink are on)"
        } else {
            "; shroudlink_mods/ is not read (drop-ins for shroudlink are off in this profile)"
        }
    );
    plan
}

fn plan() -> Plan {
    let kiln = kiln_path(PATH_KILN).unwrap_or_default();
    match profile() {
        None => plan_from(None, "", "", &kiln),
        Some(p) => unsafe { plan_from(Some((p.mode.unwrap())()), &(p.id.unwrap())().text(), &(p.json.unwrap())().text(), &kiln) },
    }
}

/// True for an EML data mod folder (mod.json + src/mod.lua), the kind kiln-eml runs.
pub fn is_eml_mod(dir: &Path) -> bool {
    CheckedPath::open(dir, &dir.join("mod.json"), true).is_some() &&
        CheckedPath::open(dir, &dir.join("src").join("mod.lua"), true).is_some()
}

/// EML data mods among the roots: a root that is one, or its direct subfolders that are.
pub fn eml_mods(roots: &[PathBuf]) -> Vec<PathBuf> {
    let mut out = Vec::new();
    for root in roots.iter().filter(|r| r.is_dir()) {
        let Some(_guard) = CheckedPath::open(root, root, false) else { continue };
        if is_eml_mod(root) {
            out.push(root.clone());
            continue;
        }
        let Ok(entries) = std::fs::read_dir(root) else { continue };
        let mut subs: Vec<PathBuf> = entries.flatten().map(|e| e.path()).filter(|p| p.is_dir() && is_eml_mod(p)).collect();
        subs.sort();
        out.extend(subs);
    }
    out
}

/// The roots shroudlink's loader reads, in order: enabled profile entries, then `<game>/shroudlink_mods` and its direct
/// subfolders (kiln: the launcher's server sync puts each mod in a folder of its own, `shroudlink_mods/<id>/`).
pub fn roots(plan: &Plan, game: &Path) -> Vec<PathBuf> {
    if !plan.load {
        return Vec::new();
    }
    let mut roots: Vec<PathBuf> = plan.listed.iter().filter(|e| e.enabled).map(|e| e.path.clone()).collect();
    if plan.read_folder {
        let dir = game.join(plugins::DIR);
        roots.push(dir.clone());
        roots.extend(mod_folders(&dir));
    }
    roots
}

/// kiln: the direct subfolders of `shroudlink_mods/` that can hold mod DLLs: not hidden (staging, `.loaded`), not an
/// EML data mod (eml_mods finds those below the folder root), not a link, sorted.
pub fn mod_folders(dir: &Path) -> Vec<PathBuf> {
    let Some(_guard) = CheckedPath::open(dir, dir, false) else { return Vec::new() };
    let Ok(entries) = std::fs::read_dir(dir) else { return Vec::new() };
    let mut subs: Vec<PathBuf> = entries.flatten().map(|e| e.path())
        .filter(|p| p.is_dir() && !p.file_name().and_then(|n| n.to_str()).map_or(true, |n| n.starts_with('.')))
        .filter(|p| CheckedPath::open(dir, p, false).is_some() && !is_eml_mod(p))
        .collect();
    subs.sort();
    subs
}

/// Mod DLLs below the roots (a root DLL, or the DLLs directly in a root folder), as the loader will see them.
pub fn mod_dlls(roots: &[PathBuf]) -> Vec<PathBuf> {
    // kiln: byte-identical copies in the old flat and synced layouts are one mod too. Compare only equal-sized
    // candidates, with bounded buffers; names alone cannot identify mods (several mods may use `mod.dll`).
    fn same_contents(a: &Path, b: &Path, mut len: u64) -> std::io::Result<bool> {
        use std::io::Read;
        let mut a = std::fs::File::open(a)?;
        let mut b = std::fs::File::open(b)?;
        let mut left = [0u8; 16384];
        let mut right = [0u8; 16384];
        while len > 0 {
            let n = len.min(left.len() as u64) as usize;
            a.read_exact(&mut left[..n])?;
            b.read_exact(&mut right[..n])?;
            if left[..n] != right[..n] { return Ok(false); }
            len -= n as u64;
        }
        Ok(true)
    }
    let is_dll = |p: &Path| p.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll"));
    let mut out = Vec::new();
    let mut seen = std::collections::HashSet::new();
    let mut accepted: Vec<(u64, PathBuf, CheckedPath)> = Vec::new();
    let mut add = |path: PathBuf| {
        // kiln: preserve the outer authorized boundary even when a child was added as another root. In particular,
        // a discovered subfolder must not authorize a subsequently replaced shroudlink_mods junction above it.
        let base = roots.iter().filter_map(|r| {
            let a: Vec<_> = r.components().collect();
            let b: Vec<_> = path.components().collect();
            if a.len() > b.len() || !a.iter().zip(&b).all(|(a, b)|
                a.as_os_str().to_string_lossy().eq_ignore_ascii_case(&b.as_os_str().to_string_lossy())) { return None; }
            if a.len() == b.len() { r.parent() } else { Some(r.as_path()) }
        }).min_by_key(|r| r.components().count());
        let Some(guard) = base.and_then(|base| CheckedPath::open(base, &path, true)) else { return };
        let Some(id) = guard.file_identity() else { return };
        if !seen.insert(id) { return; }
        let Ok(meta) = std::fs::metadata(&path) else { return };
        if accepted.iter().any(|(len, other, _)| *len == meta.len() && same_contents(other, &path, *len).unwrap_or(false)) { return; }
        // Keep both files stable during subsequent comparisons, including their checked directory components.
        accepted.push((meta.len(), path.clone(), guard));
        out.push(path);
    };
    for root in roots {
        if root.is_file() {
            if is_dll(root) { add(root.clone()); }
        } else if let Ok(entries) = std::fs::read_dir(root) {
            let mut v: Vec<PathBuf> = entries.flatten().map(|e| e.path()).filter(|p| is_dll(p)).collect();
            v.sort();
            for p in v { add(p); }
        }
    }
    out
}

// ---- step aside -----------------------------------------------------------------------------------------------------

/// A real shroudlink core already loaded in this process: `steam_api64.dll`/`crashhandler64.dll`/`dinput8.dll` (also
/// chained by Kiln from kiln/chain/) or `shroudlink_core.dll` loaded by the client addon. The core is the only DLL
/// exporting both `CrashHandlerFactory` and `DirectInput8Create`.
fn real_core_in_process() -> Option<String> {
    let ours = own_module();
    let mut mods: Vec<HMODULE> = vec![std::ptr::null_mut(); 1024];
    let mut needed = 0u32;
    let ok = unsafe { K32EnumProcessModules(GetCurrentProcess(), mods.as_mut_ptr(), (mods.len() * 8) as u32, &mut needed) };
    if ok == 0 {
        return None;
    }
    mods.truncate((needed as usize / 8).min(1024));
    for m in mods {
        if m.is_null() || m == ours {
            continue;
        }
        let both = unsafe { GetProcAddress(m, b"CrashHandlerFactory\0".as_ptr()).is_some() && GetProcAddress(m, b"DirectInput8Create\0".as_ptr()).is_some() };
        let name = module_path(m);
        let is_core_name = name.rsplit(['\\', '/']).next().is_some_and(|n| n.eq_ignore_ascii_case("shroudlink_core.dll"));
        let bytes = std::fs::read(&name).unwrap_or_default();
        if is_core_image(both, is_core_name, &bytes) {
            return Some(name);
        }
    }
    None
}

// kiln: both exports also occur in unrelated proxy chains. Require shroudlink's own core strings as evidence.
fn is_core_image(both: bool, core_name: bool, bytes: &[u8]) -> bool {
    (both || core_name) && [b"shroudlink server ".as_slice(), b"chestsort_server_".as_slice()]
        .iter().all(|s| bytes.windows(s.len()).any(|w| w == *s))
}

fn own_module() -> HMODULE {
    use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleExW, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT};
    let mut m: HMODULE = std::ptr::null_mut();
    unsafe { GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, own_module as *const u16, &mut m) };
    m
}

fn module_path(m: HMODULE) -> String {
    let mut buf = [0u16; 1024];
    let n = unsafe { GetModuleFileNameW(m, buf.as_mut_ptr(), buf.len() as u32) } as usize;
    String::from_utf16_lossy(&buf[..n])
}

// ---- state --------------------------------------------------------------------------------------------------------

/// kiln: what an enabled profile entry does while this plugin stands aside for shroudlink's own core. That core reads
/// only `<game>/shroudlink_mods/*.dll`; Kiln copies nothing there, so an entry runs only when its DLL already is one of
/// those files (`own-loader`), else it does not load (`not-loaded`). `core`: the core's file as found in the process
/// (empty when another core claimed the process first); the reason names that file, since removing it lets Kiln run the
/// mod. `shroudlink_core.dll` is the one the client addon loads from the game folder (its singleplayer mode): the addon
/// itself stays, it draws the MODS tab (a player report of 2026-11-16, where the hint named the wrong files).
pub fn aside_entry(e: &Entry, game: &Path, core: &str) -> (&'static str, String) {
    let dir = game.join(plugins::DIR);
    let flat_dll = e.path.extension().is_some_and(|x| x.eq_ignore_ascii_case("dll"))
        && e.path.parent().is_some_and(|p| p == dir.as_path() || (p.exists() && dir.exists() && same_dir(p, &dir)));
    if flat_dll {
        return ("own-loader", format!("runs under shroudlink's own core (the profile entry is in {}, where it reads)", plugins::DIR));
    }
    let file = core.rsplit(['\\', '/']).next().unwrap_or_default();
    let fix = if !file.is_empty() {
        format!("Remove shroudlink's own core ({core}) to let Kiln run it; the client addon stays and keeps its MODS tab")
    } else {
        "Remove shroudlink's own core (steam_api64.dll, crashhandler64.dll or dinput8.dll in the game folder, or \
         shroudlink_core.dll, which shroudlink's client addon loads) to let Kiln run it".to_string()
    };
    ("not-loaded", format!(
        "shroudlink's own core runs this start and reads only <game>\\{}\\*.dll; this mod is in Kiln's Library, so it does not \
         load. {fix}",
        plugins::DIR
    ))
}

fn same_dir(a: &Path, b: &Path) -> bool {
    match (std::fs::canonicalize(a), std::fs::canonicalize(b)) {
        (Ok(x), Ok(y)) => x == y,
        _ => false,
    }
}

struct State {
    plan_note: String,
    stepped_aside: String,
    /// kiln: the file of the real core this plugin stood aside for (aside_entry names it)
    core: String,
    started: bool,
    claimed_elsewhere: bool,
    profile_mods: Vec<Entry>,
    eml: Vec<(String, String)>,
}

static STATE: Mutex<State> = Mutex::new(State {
    plan_note: String::new(),
    stepped_aside: String::new(),
    core: String::new(),
    started: false,
    claimed_elsewhere: false,
    profile_mods: Vec::new(),
    eml: Vec::new(),
});

pub(crate) fn write_state() {
    let Some(dir) = kiln_path(PATH_STATE) else { return };
    let st = STATE.lock().unwrap_or_else(|e| e.into_inner());
    let outcomes = plugins::OUTCOMES.lock().unwrap_or_else(|e| e.into_inner()).clone();
    let mut mods: Vec<Value> = outcomes
        .iter()
        .map(|(p, r)| match r {
            Ok(id) => json!({ "id": id, "dll": p.display().to_string(), "status": "loaded", "reason": "" }),
            Err(e) => json!({ "id": p.file_stem().map(|s| s.to_string_lossy().to_string()).unwrap_or_default(), "dll": p.display().to_string(), "status": "skipped", "reason": e }),
        })
        .collect();
    for e in st.profile_mods.iter().filter(|e| !e.enabled) {
        mods.push(json!({ "id": e.id, "dll": e.path.display().to_string(), "status": "skipped", "reason": "switched off in the profile" }));
    }
    // kiln: standing aside (a real core runs, or another core claimed the process): the enabled profile entries too
    if !st.stepped_aside.is_empty() || st.claimed_elsewhere {
        let game = kiln_path(PATH_GAME).unwrap_or_default();
        for e in st.profile_mods.iter().filter(|e| e.enabled) {
            let (status, reason) = aside_entry(e, &game, &st.core);
            mods.push(json!({ "id": e.id, "dll": e.path.display().to_string(), "status": status, "reason": reason }));
        }
    }
    let (on, off): (Vec<Value>, serde_json::Map<String, Value>) = if st.started {
        let on = hooks::working().into_iter().map(Value::from).collect();
        let mut off: serde_json::Map<String, Value> = hooks::FEATURES.iter().filter_map(|&f| hooks::problem(f).map(|why| (f.name().to_string(), Value::from(why)))).collect();
        if let Some(why) = crate::game_events::raise_problem() {
            off.insert("raise_event".into(), Value::from(why));
        }
        (on, off)
    } else {
        (Vec::new(), serde_json::Map::new())
    };
    let doc = json!({
        "format": 1,
        "plugin": PLUGIN_ID,
        "version": PLUGIN_VERSION,
        "side": side_name(),
        "plan": st.plan_note,
        "steppedAside": !st.stepped_aside.is_empty(),
        "steppedAsideReason": st.stepped_aside,
        "corePath": st.core,
        "started": st.started,
        "claimedElsewhere": st.claimed_elsewhere,
        "features": on,
        "featuresOff": off,
        "mods": mods,
        "eml": st.eml.iter().map(|(p, r)| json!({ "path": p, "result": r })).collect::<Vec<_>>(),
        "updatedUnixMs": std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_millis() as u64).unwrap_or(0),
    });
    let file = dir.join("shroudlink.json");
    let tmp = dir.join("shroudlink.json.tmp");
    let text = serde_json::to_string_pretty(&doc).unwrap_or_default() + "\n";
    if std::fs::write(&tmp, text).and_then(|_| std::fs::rename(&tmp, &file)).is_err() {
        klog(LOG_WARN, &format!("cannot write {}", file.display()));
    }
}

// ---- entry points ---------------------------------------------------------------------------------------------------

/// KILN_ABI_VERSION 1, and a table long enough for every field declared here.
unsafe fn api_usable(api: *const KilnApi) -> bool {
    // Read only the header until the complete prefix is known to exist.
    if api.is_null() || (*api.cast::<u32>()) < std::mem::size_of::<KilnApi>() as u32 { return false; }
    let a = &*api;
    a.abi_version == 1 && a.log.is_some() && a.path.is_some() && a.service.is_some() && a.side.is_some()
}

unsafe fn info_usable(info: *mut KilnPluginInfo) -> bool {
    !info.is_null() && *info.cast::<u32>() as usize >= std::mem::size_of::<KilnPluginInfo>()
}

pub(crate) unsafe fn service_usable(table: *const KilnServiceHeader, size: usize) -> bool {
    !table.is_null() && *table.cast::<u32>() as usize >= size && (*table).version >= 1
}

unsafe fn eml_table(table: *const KilnEmlApi) -> Option<&'static KilnEmlApi> {
    // kiln: v2 appends fields; request and validate only the v1 prefix, including its version and required slot.
    if !service_usable(table.cast(), std::mem::size_of::<KilnEmlApi>()) { return None; }
    table.as_ref().filter(|t| t.add_mod.is_some())
}

/// Early phase: hand the EML data mods among shroudlink's mods to kiln-eml before the game reads its data.
#[no_mangle]
pub unsafe extern "C" fn kiln_plugin_early(api: *const KilnApi, owner: u64, info: *mut KilnPluginInfo) -> i32 {
    if !api_usable(api) || !info_usable(info) {
        return KILN_ERR_UNAVAILABLE;
    }
    API.store(api as *mut KilnApi, Ordering::Release);
    OWNER.store(owner, Ordering::Relaxed);
    if let Some(info) = info.as_mut() {
        info.id = KilnStr::lit(PLUGIN_ID);
        info.version = KilnStr::lit(PLUGIN_VERSION);
    }
    let plan = plan();
    let game = kiln_path(PATH_GAME).unwrap_or_default();
    let found = eml_mods(&roots(&plan, &game));
    if found.is_empty() {
        return KILN_ERR_UNAVAILABLE;
    }
    let name: Vec<u16> = "kiln-eml.dll".encode_utf16().chain([0]).collect();
    let module = GetModuleHandleW(name.as_ptr());
    let get = if module.is_null() { None } else { GetProcAddress(module, b"kiln_eml_service\0".as_ptr()) };
    let eml: Option<&KilnEmlApi> = get.and_then(|f| {
        let f: unsafe extern "C" fn(u32) -> *const KilnEmlApi = std::mem::transmute(f);
        eml_table(f(1))
    });
    let mut st = STATE.lock().unwrap_or_else(|e| e.into_inner());
    for dir in &found {
        let path = dir.display().to_string();
        let result = match eml {
            None => {
                klog(LOG_WARN, &format!("EML data mod {path} not run: kiln-eml.dll is not installed (it is Kiln's EML runner)"));
                "kiln-eml missing".to_string()
            }
            Some(t) => match (t.add_mod.unwrap())(KilnStr::of(&path), KilnStr::lit("shroudlink")) {
                KILN_OK => {
                    klog(LOG_INFO, &format!("EML data mod {path} handed to kiln-eml"));
                    "handed to kiln-eml".to_string()
                }
                rc => {
                    klog(LOG_WARN, &format!("kiln-eml refused EML data mod {path} ({rc})"));
                    format!("refused ({rc})")
                }
            },
        };
        st.eml.push((path, result));
    }
    KILN_OK
}

#[no_mangle]
pub unsafe extern "C" fn kiln_plugin_main(api: *const KilnApi, owner: u64, info: *mut KilnPluginInfo) -> i32 {
    if !info_usable(info) || !api_usable(api) {
        return KILN_ERR_UNAVAILABLE;
    }
    API.store(api as *mut KilnApi, Ordering::Release);
    OWNER.store(owner, Ordering::Relaxed);
    let info = &mut *info;
    info.id = KilnStr::lit(PLUGIN_ID);
    info.version = KilnStr::lit(PLUGIN_VERSION);
    if info.size as usize >= std::mem::size_of::<KilnPluginInfo>() {
        info.on_ready = Some(on_ready);
    } else {
        klog(LOG_ERROR, "this Kiln core has no on_ready; shroudlink stays off");
        return KILN_ERR_UNAVAILABLE;
    }
    KILN_OK
}

/// kiln: one line per enabled profile entry while standing aside; WARN for those that do not load.
fn log_aside(plan: &Plan, game: &Path, core: &str) {
    for e in plan.listed.iter().filter(|e| e.enabled) {
        let (status, reason) = aside_entry(e, game, core);
        let id = if e.id.is_empty() { "?" } else { &e.id };
        klog(if status == "not-loaded" { LOG_WARN } else { LOG_INFO }, &format!("profile mod {id}: {status}: {reason}"));
    }
}

unsafe extern "C" fn on_ready(_user: *mut c_void) {
    let mut plan = plan();
    let game = kiln_path(PATH_GAME).unwrap_or_else(chestsort_common::game_dir);
    // kiln: children added by roots() must not turn the automatic directory into a permitted linked ancestor.
    // Keep its directory handles alive from before discovery until the loader stops (process exit).
    let dropin_guard = if plan.read_folder {
        let dir = game.join(plugins::DIR);
        let guard = CheckedPath::open(&dir, &dir, false);
        if guard.is_none() { plan.read_folder = false; }
        guard
    } else { None };
    let roots = roots(&plan, &game);
    {
        let mut st = STATE.lock().unwrap_or_else(|e| e.into_inner());
        st.plan_note = plan.note.clone();
        st.profile_mods = plan.listed.clone();
    }
    klog(LOG_INFO, &format!("{PLUGIN_ID} {PLUGIN_VERSION} ({}): {}", side_name(), plan.note));
    if let Some(core) = real_core_in_process() {
        let why = format!("shroudlink's own core runs in this process ({core}); its mods in shroudlink_mods/ load there");
        klog(LOG_INFO, &format!("{PLUGIN_ID} steps aside: {why}"));
        log_aside(&plan, &game, &core);
        {
            let mut st = STATE.lock().unwrap_or_else(|e| e.into_inner());
            st.stepped_aside = why;
            st.core = core;
        }
        write_state();
        return;
    }
    let dlls = mod_dlls(&roots);
    for e in plan.listed.iter().filter(|e| !e.enabled) {
        klog(LOG_INFO, &format!("{} ({}): switched off in the profile", if e.id.is_empty() { "?" } else { &e.id }, e.path.display()));
    }
    if dlls.is_empty() {
        klog(LOG_INFO, "no shroudlink mods (profile mods.shroudlink, shroudlink_mods/): the core stays off, nothing is hooked");
        write_state();
        return;
    }
    klog(LOG_INFO, &format!("starting shroudlink's core for {} mod DLL(s)", dlls.len()));
    chestsort_common::log::set_sink(sink);
    let shadow = kiln_path(PATH_DATA).unwrap_or_else(|| game.join("kiln").join("data")).join("shroudlink").join("loaded");
    let (plan_for_log, game_for_log) = (plan.clone(), game.clone());
    // as the core's own DllMain: on a thread of its own, so the game goes on starting while it scans and hooks
    std::thread::spawn(move || {
        let started = crate::start(move || plugins::load_from(roots, shadow));
        if started {
            *DROPIN_GUARD.lock().unwrap_or_else(|e| e.into_inner()) = dropin_guard;
        }
        {
            let mut st = STATE.lock().unwrap_or_else(|e| e.into_inner());
            st.started = started;
            st.claimed_elsewhere = !started;
        }
        if started {
            klog(LOG_INFO, &format!("shroudlink core running: features [{}]", hooks::working().join(", ")));
        } else {
            klog(LOG_INFO, &format!("{PLUGIN_ID} steps aside: another shroudlink core claimed this process first"));
            log_aside(&plan_for_log, &game_for_log, "");
        }
        write_state();
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn kiln() -> PathBuf {
        PathBuf::from("C:\\g\\kiln")
    }

    unsafe extern "C" fn test_log(_: u64, _: i32, _: KilnStr) {}
    unsafe extern "C" fn test_path(_: i32, _: *mut u8, _: usize, _: *mut usize) -> i32 { KILN_ERR_UNAVAILABLE }
    unsafe extern "C" fn test_service(_: KilnStr, _: u32) -> *const c_void { std::ptr::null() }
    unsafe extern "C" fn test_side() -> u32 { 0 }
    unsafe extern "C" fn test_add(_: KilnStr, _: KilnStr) -> i32 { KILN_OK }

    unsafe extern "C" fn flags_27054986(name: KilnStr, out: *mut i64) -> i32 {
        if name.text() != ITEM_FLAGS { return KILN_ERR_NOT_FOUND; }
        *out = 0x5dc;
        KILN_OK
    }
    unsafe extern "C" fn flags_26430253(name: KilnStr, out: *mut i64) -> i32 {
        if name.text() != ITEM_FLAGS { return KILN_ERR_NOT_FOUND; }
        *out = 0x5d8;
        KILN_OK
    }
    unsafe extern "C" fn flags_unresolved(_: KilnStr, _: *mut i64) -> i32 { KILN_ERR_NOT_FOUND }
    unsafe extern "C" fn flags_absurd(_: KilnStr, out: *mut i64) -> i32 {
        *out = -4;
        KILN_OK
    }

    unsafe extern "C" fn flags_outside_item_info(_: KilnStr, out: *mut i64) -> i32 {
        *out = 0x828; // kiln: one byte past ItemInfo on all three reviewed builds
        KILN_OK
    }

    fn flags_layout(offset: u64) -> Option<ItemFlagsLayout> {
        Some(ItemFlagsLayout { size: 0x828, offset, width: 4 })
    }

    #[test]
    fn item_flags_outside_the_actual_item_info_are_refused() {
        assert!(unsafe { item_flags_from(Some(flags_outside_item_info), flags_layout(0x5dc)) }.is_err());
        // kiln: even mutually agreeing bad metadata must leave four bytes inside this build's ItemInfo.
        for offset in [0x825, 0x828, u64::MAX] {
            assert!(unsafe { item_flags_from(Some(flags_outside_item_info), flags_layout(offset)) }.is_err());
        }
        assert!(unsafe { item_flags_from(Some(flags_27054986), Some(ItemFlagsLayout { size: 0x5df, offset: 0x5dc, width: 4 })) }.is_err());
        assert!(unsafe { item_flags_from(Some(flags_27054986), Some(ItemFlagsLayout { size: 0x828, offset: 0x5dc, width: 1 })) }.is_err());
    }

    unsafe extern "C" fn symbol_init_ctx(name: KilnStr, out: *mut usize) -> i32 {
        if name.text() != "shroudlink/init_ctx" { return KILN_ERR_NOT_FOUND; }
        *out = 0x1_4003_fb40;
        KILN_OK
    }
    unsafe extern "C" fn symbol_null(_: KilnStr, out: *mut usize) -> i32 {
        *out = 0;
        KILN_OK
    }

    #[test]
    fn inventory_fields_come_from_kiln_types_per_build() {
        // every build Kiln has a record of: InventorySetup (84 bytes) isInitialized +0x53, SlotSelection (216 bytes)
        // actionbarEntityIds +0xa0 (StaticArray<EntityId,2>)
        let reflected = |t: &str, f: &str| match (t, f) {
            (INVENTORY_SETUP, "isInitialized") => Some(ItemFlagsLayout { size: 84, offset: 0x53, width: 1 }),
            (SLOT_SELECTION, "actionbarEntityIds") => Some(ItemFlagsLayout { size: 216, offset: 0xa0, width: 8 }),
            _ => None,
        };
        assert_eq!(inventory_layout_from(reflected), Ok(crate::game::Layout { setup_initialized: 0x53, actionbar: 0xa0 }));
        // a build that moved them: its own offsets
        let moved = |t: &str, f: &str| reflected(t, f).map(|l| ItemFlagsLayout { size: l.size + 8, offset: l.offset + 4, ..l });
        assert_eq!(inventory_layout_from(moved), Ok(crate::game::Layout { setup_initialized: 0x57, actionbar: 0xa4 }));
        // missing, another size or outside its type: off with the reason, never a guessed offset
        let missing = inventory_layout_from(|t, f| reflected(t, f).filter(|_| f != "isInitialized")).unwrap_err();
        assert!(missing.contains("keen::ecs::InventorySetup.isInitialized"), "{missing}");
        let missing = inventory_layout_from(|t, f| reflected(t, f).filter(|_| t != SLOT_SELECTION)).unwrap_err();
        assert!(missing.contains("keen::ecs::SlotSelection.actionbarEntityIds"), "{missing}");
        assert!(inventory_layout_from(|t, f| reflected(t, f).map(|l| ItemFlagsLayout { width: l.width * 2, ..l })).is_err());
        assert!(inventory_layout_from(|t, f| reflected(t, f).map(|l| ItemFlagsLayout { size: l.offset as u32, ..l })).is_err());
        assert!(inventory_layout_from(|t, f| reflected(t, f).map(|l| ItemFlagsLayout { offset: u64::MAX, ..l })).is_err());
        assert!(inventory_layout_from(|_, _| None).is_err());
    }

    #[test]
    fn symbols_come_from_kiln_s_sigdb_and_a_missing_one_is_an_error_naming_it() {
        assert_eq!(unsafe { symbol_from(Some(symbol_init_ctx), "shroudlink/init_ctx") }, Ok(0x1_4003_fb40));
        assert_eq!(unsafe { symbol_from(Some(symbol_init_ctx), "shroudlink/take_items") },
                   Err("Kiln's sigdb has no shroudlink/take_items on this game build".to_string()));
        assert!(unsafe { symbol_from(Some(symbol_null), "shroudlink/init_ctx") }.is_err());
        assert!(unsafe { symbol_from(None, "shroudlink/init_ctx") }.is_err());
    }

    #[test]
    fn item_flags_come_from_kiln_s_sigdb_per_build() {
        // game update 27054986: ItemInfo grew by 4 bytes before `flags` (0x5d8 -> 0x5dc); the offset is the build's own
        assert_eq!(unsafe { item_flags_from(Some(flags_27054986), flags_layout(0x5dc)) }, Ok(0x5dc));
        assert_eq!(unsafe { item_flags_from(Some(flags_26430253), flags_layout(0x5d8)) }, Ok(0x5d8));
        // kiln: a stale, in-range old-build constant cannot select the new build's neighbouring bytes.
        assert!(unsafe { item_flags_from(Some(flags_26430253), flags_layout(0x5dc)) }.is_err());
        assert!(unsafe { item_flags_from(Some(flags_27054986), flags_layout(0x5d8)) }.is_err());
        // missing or nonsense: no offset (the items feature turns off with the reason), never a guessed one
        let missing = unsafe { item_flags_from(Some(flags_unresolved), flags_layout(0x5dc)) }.unwrap_err();
        assert!(missing.contains(ITEM_FLAGS), "{missing}");
        assert!(unsafe { item_flags_from(Some(flags_absurd), flags_layout(0x5dc)) }.is_err());
        assert!(unsafe { item_flags_from(None, flags_layout(0x5dc)) }.is_err());
        assert!(unsafe { item_flags_from(Some(flags_27054986), None) }.is_err());
    }

    #[test]
    fn item_flags_reflection_uses_the_checked_types_service_prefix() {
        unsafe extern "C" fn by_name(name: KilnStr) -> Fp {
            if name.text() == "keen::ItemInfo" { 1usize as Fp } else { std::ptr::null() }
        }
        unsafe extern "C" fn info(t: Fp, out: *mut KilnTypeInfo) -> i32 {
            assert_eq!((*out).size as usize, std::mem::size_of::<KilnTypeInfo>());
            (*out).type_size = if t as usize == 1 { 0x828 } else { 4 };
            (*out).field_count = 1;
            KILN_OK
        }
        unsafe extern "C" fn field(_: Fp, index: u32, out: *mut KilnTypeField) -> i32 {
            assert_eq!(index, 0);
            *out = KilnTypeField { name: KilnStr::lit("flags"), type_: 2usize as Fp, offset: 0x5dc };
            KILN_OK
        }
        let mut types: KilnTypesApi = unsafe { std::mem::zeroed() };
        types.header.size = std::mem::size_of::<KilnTypesApi>() as u32;
        types.header.version = 1;
        types.type_by_name = Some(by_name); types.type_info = Some(info); types.type_field = Some(field);
        assert_eq!(std::mem::size_of::<KilnTypesApi>(), 64);
        assert_eq!(std::mem::size_of::<KilnTypeInfo>(), 72);
        assert_eq!(std::mem::size_of::<KilnTypeField>(), 32);
        assert_eq!(unsafe { item_flags_layout(&types) }.map(|f| (f.size, f.offset, f.width)), Some((0x828, 0x5dc, 4)));
        for size in 0..std::mem::size_of::<KilnTypesApi>() {
            types.header.size = size as u32;
            assert!(unsafe { item_flags_layout(&types) }.is_none());
        }
        assert!(unsafe { item_flags_layout(std::ptr::null()) }.is_none());
        types.header.size = std::mem::size_of::<KilnTypesApi>() as u32;
        types.type_field = None;
        assert!(unsafe { item_flags_layout(&types) }.is_none());
    }

    #[test]
    fn entry_contracts_reject_short_tables_without_writing() {
        let mut a: KilnApi = unsafe { std::mem::zeroed() };
        a.size = std::mem::size_of::<KilnApi>() as u32;
        a.abi_version = 1;
        a.log = Some(test_log); a.path = Some(test_path); a.service = Some(test_service); a.side = Some(test_side);
        assert!(unsafe { api_usable(&a) });
        for size in 0..std::mem::size_of::<KilnApi>() {
            a.size = size as u32;
            assert!(!unsafe { api_usable(&a) });
        }
        a.size = std::mem::size_of::<KilnApi>() as u32;
        a.abi_version = 2;
        assert!(!unsafe { api_usable(&a) });
        a.abi_version = 1;
        for size in 0..std::mem::size_of::<KilnPluginInfo>() {
            let mut tiny = size as u32;
            for entry in [kiln_plugin_main, kiln_plugin_early] {
                assert_eq!(unsafe { entry(&a, 0, (&mut tiny as *mut u32).cast()) }, KILN_ERR_UNAVAILABLE);
                assert_eq!(tiny, size as u32);
            }
        }
        a.log = None;
        assert!(!unsafe { api_usable(&a) });
    }

    #[test]
    fn eml_accepts_v1_prefix_and_newer_versions_but_not_invalid_headers() {
        let mut t: KilnEmlApi = unsafe { std::mem::zeroed() };
        t.header.size = std::mem::size_of::<KilnEmlApi>() as u32;
        t.header.version = 1;
        assert!(unsafe { eml_table(&t) }.is_none());
        t.add_mod = Some(test_add);
        assert!(unsafe { eml_table(&t) }.is_some());
        t.header.version = 2;
        assert!(unsafe { eml_table(&t) }.is_some());
        t.header.version = 0;
        assert!(unsafe { eml_table(&t) }.is_none());
        t.header.version = 1; t.header.size -= 1;
        assert!(unsafe { eml_table(&t) }.is_none());
    }

    #[test]
    fn proxy_exports_and_filenames_alone_do_not_identify_shroudlink() {
        assert!(!is_core_image(true, false, b"an unrelated proxy chain"));
        assert!(!is_core_image(false, true, b"unrelated renamed DLL"));
        assert!(is_core_image(true, false, b"shroudlink server 0.8 chestsort_server_"));
    }

    #[test]
    fn detour_chains_onto_an_existing_relative_jump() {
        use windows_sys::Win32::System::Memory::*;
        use std::sync::atomic::AtomicUsize;
        static NEXT: AtomicUsize = AtomicUsize::new(0);
        unsafe extern "C" fn outer() -> u32 {
            let next: unsafe extern "C" fn() -> u32 = std::mem::transmute(NEXT.load(Ordering::SeqCst));
            next() + 100
        }
        unsafe {
            let code = VirtualAlloc(std::ptr::null(), 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE) as *mut u8;
            assert!(!code.is_null());
            std::ptr::write_bytes(code, 0x90, 4096);
            // The same E9 rel32 form used by an existing inline detour: preserve its relay, not the disk prologue.
            *code = 0xe9;
            std::ptr::copy_nonoverlapping(59i32.to_le_bytes().as_ptr(), code.add(1), 4);
            std::ptr::copy_nonoverlapping([0xb8, 11, 0, 0, 0, 0xc3].as_ptr(), code.add(64), 6);
            let detour = retour::RawDetour::new(code.cast(), outer as *const ()).unwrap();
            NEXT.store(detour.trampoline() as *const () as usize, Ordering::SeqCst);
            detour.enable().unwrap();
            let call: unsafe extern "C" fn() -> u32 = std::mem::transmute(code);
            assert_eq!(call(), 111);
            detour.disable().unwrap();
            assert_eq!(call(), 11);
            drop(detour);
            VirtualFree(code.cast(), 0, MEM_RELEASE);
        }
    }

    #[test]
    fn mod_paths_reject_traversal_aliases_and_directory_links() {
        assert!(!safe_path_syntax(Path::new("C:\\mods\\..\\elsewhere\\m.dll")));
        assert!(!safe_path_syntax(Path::new("C:\\mods\\m.dll:code")));
        assert!(!safe_path_syntax(Path::new("C:\\mods\\alias.\\m.dll")));
        let base = std::env::temp_dir().join(format!("sl-paths-{}", std::process::id()));
        std::fs::create_dir_all(base.join("real")).unwrap();
        std::fs::write(base.join("real/m.dll"), b"x").unwrap();
        assert_eq!(mod_dlls(&[base.join("real")]).len(), 1);
        let linked = base.join("link");
        if std::os::windows::fs::symlink_dir(base.join("real"), &linked).is_ok() {
            assert!(mod_dlls(&[linked.clone()]).is_empty());
            // A link above the authorized root is a permitted player layout.
            std::fs::create_dir_all(base.join("real/sub")).unwrap();
            std::fs::write(base.join("real/sub/m.dll"), b"x").unwrap();
            assert_eq!(mod_dlls(&[linked.join("sub")]).len(), 1);
            let _ = std::fs::remove_dir(linked);
        }
        let _ = std::fs::remove_dir_all(base);
    }

    #[test]
    fn unlistable_ancestors_above_root_still_allow_mods_and_keep_refusals() {
        use std::os::windows::ffi::OsStrExt;
        use std::process::Command;
        use windows_sys::Win32::Foundation::{CloseHandle, ERROR_ACCESS_DENIED, GENERIC_READ, GetLastError, INVALID_HANDLE_VALUE, LUID};
        use windows_sys::Win32::Security::{AdjustTokenPrivileges, ImpersonateSelf, LookupPrivilegeValueW, RevertToSelf, SecurityImpersonation, LUID_AND_ATTRIBUTES, TOKEN_ADJUST_PRIVILEGES, TOKEN_PRIVILEGES, TOKEN_QUERY};
        use windows_sys::Win32::Storage::FileSystem::{CreateFileW, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING};
        use windows_sys::Win32::System::Threading::{GetCurrentThread, OpenThreadToken};

        struct ThreadAclGuard;
        impl Drop for ThreadAclGuard {
            fn drop(&mut self) { unsafe { RevertToSelf(); } }
        }
        if under_wine() {
            eprintln!("skipped: Wine does not enforce NTFS ACLs");
            return;
        }
        let _priv_guard = unsafe {
            assert_ne!(ImpersonateSelf(SecurityImpersonation), 0, "ACL test needs a thread token");
            let guard = ThreadAclGuard;
            let mut tok = std::ptr::null_mut();
            if OpenThreadToken(GetCurrentThread(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, 1, &mut tok) != 0 {
                for name in ["SeBackupPrivilege\0", "SeRestorePrivilege\0"] {
                    let w: Vec<u16> = name.encode_utf16().collect();
                    let mut luid = LUID { LowPart: 0, HighPart: 0 };
                    if LookupPrivilegeValueW(std::ptr::null(), w.as_ptr(), &mut luid) != 0 {
                        let tp = TOKEN_PRIVILEGES { PrivilegeCount: 1, Privileges: [LUID_AND_ATTRIBUTES { Luid: luid, Attributes: 0 }] };
                        AdjustTokenPrivileges(tok, 0, &tp, std::mem::size_of::<TOKEN_PRIVILEGES>() as u32, std::ptr::null_mut(), std::ptr::null_mut());
                    }
                }
                CloseHandle(tok);
            }
            guard
        };

        let out = Command::new("whoami").args(["/user", "/fo", "csv", "/nh"]).output().expect("whoami");
        assert!(out.status.success());
        let text = String::from_utf8_lossy(&out.stdout);
        let sid = text.trim().rsplit(',').next().unwrap().trim_matches('"');
        assert!(sid.starts_with("S-1-"), "whoami did not return a SID");
        let account = format!("*{sid}");
        struct Cleanup { base: PathBuf, changed: Vec<PathBuf> }
        impl Cleanup {
            fn acl(&mut self, path: &Path, args: &[&str]) {
                self.changed.push(path.to_owned());
                assert!(Command::new("icacls").arg(path).args(args).args(["/L", "/Q"]).output().unwrap().status.success(), "setting test ACL");
            }
        }
        impl Drop for Cleanup {
            fn drop(&mut self) {
                for p in &self.changed {
                    let _ = Command::new("icacls").arg(p).args(["/reset", "/L", "/Q"]).output();
                }
                if let Err(e) = std::fs::remove_dir_all(&self.base) {
                    eprintln!("removing ACL fixture failed: {e}");
                    assert!(std::thread::panicking(), "ACL fixture left behind");
                }
            }
        }
        let temp_root = if Path::new("C:\\kiln-runner\\jobs").is_dir() { PathBuf::from("C:\\kiln-runner\\jobs") } else { std::env::temp_dir() };
        let base = temp_root.join(format!("sl-ancestors-{}", std::process::id()));
        std::fs::create_dir(&base).expect("create a new ACL fixture");
        let mut clean = Cleanup { base: base.clone(), changed: Vec::new() };
        let user = base.join("user");
        let steam = user.join("steam");
        let mod_dir = steam.join("game").join("shroudlink_mods").join("mod");
        let dll = mod_dir.join("m.dll");
        let outside = base.join("outside");
        std::fs::create_dir_all(&mod_dir).unwrap();
        std::fs::create_dir_all(&outside).unwrap();
        std::fs::write(&dll, b"x").unwrap();
        std::fs::write(outside.join("escape.dll"), b"x").unwrap();

        let try_open = |p: &Path, access: u32| -> u32 {
            let w: Vec<u16> = p.as_os_str().encode_wide().chain([0]).collect();
            let h = unsafe { CreateFileW(w.as_ptr(), access, FILE_SHARE_READ | FILE_SHARE_WRITE, std::ptr::null(), OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, std::ptr::null_mut()) };
            if h == INVALID_HANDLE_VALUE { unsafe { GetLastError() } } else { unsafe { CloseHandle(h) }; 0 }
        };

        clean.acl(&steam, &["/inheritance:d"]);
        clean.acl(&user, &["/inheritance:r", "/grant:r", &format!("{account}:(S,X,RA,REA,RC,WDAC)"), "/deny", &format!("{account}:(RD)")]);
        assert_eq!(try_open(&user, GENERIC_READ), ERROR_ACCESS_DENIED);
        assert_eq!(try_open(&user, FILE_READ_ATTRIBUTES), 0);
        // (a) deny RD on ancestor: accepted
        assert!(CheckedPath::open(&mod_dir, &dll, true).is_some(), "deny-RD ancestor must not refuse mod DLL");
        assert!(CheckedPath::open(&mod_dir, &mod_dir, false).is_some(), "deny-RD ancestor must not refuse mod dir");
        assert_eq!(mod_dlls(&[mod_dir.clone()]), vec![dll.clone()]);

        // (c) junction below root still refused under unlistable ancestor
        let out_junc = mod_dir.join("out_junc");
        assert!(Command::new("cmd").args(["/D", "/C", "mklink", "/J"]).arg(&out_junc).arg(&outside).output().unwrap().status.success());
        assert!(CheckedPath::open(&mod_dir, &out_junc.join("escape.dll"), true).is_none(), "junction below root must still be refused");
        assert!(CheckedPath::open(&out_junc, &out_junc, false).is_none(), "junction at root");

        // (b) no FILE_READ_ATTRIBUTES on ancestor either (only WDAC; traverse via SeChangeNotifyPrivilege)
        clean.acl(&user, &["/reset"]);
        clean.acl(&user, &["/inheritance:r", "/grant:r", &format!("{account}:(WDAC)")]);
        assert_eq!(try_open(&user, GENERIC_READ), ERROR_ACCESS_DENIED);
        assert_eq!(try_open(&user, FILE_READ_ATTRIBUTES), ERROR_ACCESS_DENIED);
        assert!(CheckedPath::open(&mod_dir, &dll, true).is_some(), "no-RA ancestor must not refuse mod DLL");
        assert!(CheckedPath::open(&mod_dir, &mod_dir, false).is_some(), "no-RA ancestor must not refuse mod dir");
        assert_eq!(mod_dlls(&[mod_dir.clone()]), vec![dll.clone()]);

        // (d) missing ancestor and denied root/file still refused
        let missing = base.join("no_such_user").join("mod");
        assert!(CheckedPath::open(&missing, &missing.join("m.dll"), true).is_none());
        let denied_root = steam.join("game").join("shroudlink_mods").join("denied_mod");
        let denied_root_dll = denied_root.join("m.dll");
        std::fs::create_dir_all(&denied_root).unwrap();
        std::fs::write(&denied_root_dll, b"x").unwrap();
        clean.acl(&denied_root_dll, &["/inheritance:d"]);
        clean.acl(&denied_root, &["/inheritance:r", "/grant:r", &format!("{account}:(S,X,RA,REA,RC,WDAC)"), "/deny", &format!("{account}:(RD)")]);
        assert_eq!(try_open(&denied_root, GENERIC_READ), ERROR_ACCESS_DENIED);
        assert!(CheckedPath::open(&denied_root, &denied_root_dll, true).is_none(), "denied root must still be refused");
        let denied_file = mod_dir.join("denied.dll");
        std::fs::write(&denied_file, b"x").unwrap();
        clean.acl(&denied_file, &["/inheritance:r", "/grant:r", &format!("{account}:(S,RA,RC,WDAC)"), "/deny", &format!("{account}:(RD)")]);
        assert_eq!(try_open(&denied_file, GENERIC_READ), ERROR_ACCESS_DENIED);
        assert!(CheckedPath::open(&mod_dir, &denied_file, true).is_none(), "denied file must still be refused");

        let drive = base.ancestors().last().unwrap();
        assert!(CheckedPath::open(drive, drive, false).is_some());
        assert!(CheckedPath::open(&mod_dir, &mod_dir, true).is_none());
        let link = base.join("junction");
        assert!(Command::new("cmd").args(["/D", "/C", "mklink", "/J"]).arg(&link).arg(&steam).output().unwrap().status.success());
        let linked = link.join("game").join("shroudlink_mods").join("mod");
        assert!(CheckedPath::open(&linked, &linked.join("m.dll"), true).is_some());
        clean.acl(&link, &["/deny", &format!("{account}:(RD)")]);
        assert_eq!(try_open(&link, GENERIC_READ), ERROR_ACCESS_DENIED);
        assert_eq!(try_open(&link, FILE_READ_ATTRIBUTES), 0);
        assert!(CheckedPath::open(&linked, &linked.join("m.dll"), true).is_none(), "denied junction above root");
    }

    #[test]
    fn legacy_and_missing_service_read_the_folder() {
        for mode in [None, Some(PROFILE_LEGACY)] {
            let p = plan_from(mode, "", "", &kiln());
            assert!(p.load && p.read_folder && p.listed.is_empty());
        }
    }

    #[test]
    fn no_mods_and_invalid_load_nothing() {
        for mode in [PROFILE_NO_MODS, PROFILE_INVALID] {
            let p = plan_from(Some(mode), "x", "{}", &kiln());
            assert!(!p.load && !p.read_folder);
            assert!(roots(&p, Path::new("C:\\g")).is_empty());
        }
        assert!(!plan_from(Some(1), "x", "not json", &kiln()).load);
        assert!(!plan_from(Some(1), "x", r#"{"mods":{"shroudlink":{}}}"#, &kiln()).load);
        assert!(!plan_from(Some(1), "x", r#"{"mods":{"shroudlink":[{"id":"a"}]}}"#, &kiln()).load);
        assert!(!plan_from(Some(1), "x", r#"{"mods":{"shroudlink":[{"path":"a","enabled":"no"}]}}"#, &kiln()).load);
    }

    #[test]
    fn profile_list_replaces_the_folder_unless_dropins() {
        let text = r#"{"mods":{"shroudlink":[{"id":"chestsort","path":"library/chestsort/chestsort.dll"},{"id":"meter","path":"D:/m/meter","enabled":false}]}}"#;
        let p = plan_from(Some(1), "main", text, &kiln());
        assert!(p.load && !p.read_folder);
        assert_eq!(p.listed[0].path, PathBuf::from("C:\\g\\kiln").join("library\\chestsort\\chestsort.dll"));
        assert_eq!(p.listed[1].path, PathBuf::from("D:\\m\\meter"));
        assert!(!p.listed[1].enabled);
        let r = roots(&p, Path::new("C:\\g"));
        assert_eq!(r.len(), 1, "the disabled entry is not a root");
        let with = plan_from(Some(1), "main", &text.replace("{\"mods\"", "{\"dropins\":true,\"mods\""), &kiln());
        assert!(with.read_folder);
        assert_eq!(roots(&with, Path::new("C:\\g")).last().unwrap(), &Path::new("C:\\g").join("shroudlink_mods"));
        // kiln: a profile that does not list shroudlink reads the folder only with drop-ins on
        let other = plan_from(Some(1), "main", r#"{"mods":{"kiln":[]}}"#, &kiln());
        assert!(other.load && !other.read_folder);
        let other_on = plan_from(Some(1), "main", r#"{"dropins":true,"mods":{"kiln":[]}}"#, &kiln());
        assert!(other_on.read_folder);
        // kiln: a "dropins" list reads the folder only when it names shroudlink
        let named = plan_from(Some(1), "main", &text.replace("{\"mods\"", "{\"dropins\":[\"emf\",\"shroudlink\"],\"mods\""), &kiln());
        assert!(named.read_folder);
        let unnamed = plan_from(Some(1), "main", &text.replace("{\"mods\"", "{\"dropins\":[\"emf\"],\"mods\""), &kiln());
        assert!(!unnamed.read_folder);
    }

    #[test]
    fn standing_aside_reports_profile_entries_truthfully() {
        let game = Path::new("C:\\g");
        let library = Entry { id: "chestsort".into(), path: PathBuf::from("C:\\g\\kiln\\library\\chestsort\\chestsort.dll"), enabled: true };
        let (status, reason) = aside_entry(&library, game, "C:\\g\\steam_api64.dll");
        assert_eq!(status, "not-loaded");
        assert!(reason.contains("reads only <game>\\shroudlink_mods\\*.dll"), "{reason}");
        assert!(reason.contains("Remove shroudlink's own core (C:\\g\\steam_api64.dll)"), "{reason}");
        let flat = Entry { id: "meter".into(), path: game.join("shroudlink_mods").join("meter.dll"), enabled: true };
        assert_eq!(aside_entry(&flat, game, "").0, "own-loader");
        // the launcher's per-mod folders are Kiln's layout: upstream's core does not read them
        let nested = Entry { id: "meter".into(), path: game.join("shroudlink_mods").join("meter").join("meter.dll"), enabled: true };
        assert_eq!(aside_entry(&nested, game, "").0, "not-loaded");
        // the singleplayer package's client addon loaded a core left next to the game (a player report of 2026-11-16):
        // the hint names that file and keeps the addon
        let (status, reason) = aside_entry(&library, game, "S:\\steamapps\\common\\Enshrouded\\shroudlink_core.dll");
        assert_eq!(status, "not-loaded");
        assert!(reason.contains("S:\\steamapps\\common\\Enshrouded\\shroudlink_core.dll") && reason.contains("MODS tab"), "{reason}");
        assert!(!reason.contains("dinput8.dll"), "the addon is not the core: {reason}");
        let (_, reason) = aside_entry(&library, game, "C:\\g\\kiln\\chain\\shroudlink_core.dll");
        assert!(reason.contains("C:\\g\\kiln\\chain\\shroudlink_core.dll"), "{reason}");
        assert!(!reason.contains("client addon loaded"), "a chained core need not come from the addon: {reason}");
    }

    /// The loader over Kiln's roots, with shroudlink's own example mod (hello_mod.dll next to the test binary's
    /// folder, as upstream's plugins::tests::example_plugin_round_trip expects; build.sh --test builds it).
    #[test]
    fn loads_a_real_mod_from_a_profile_root() {
        let dll = std::env::current_exe().unwrap().parent().unwrap().parent().unwrap().join("hello_mod.dll");
        if !dll.exists() {
            eprintln!("skipped: build hello_mod first ({})", dll.display());
            return;
        }
        let base = std::env::temp_dir().join(format!("kiln-shroudlink-load-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let lib = base.join("library").join("hello");
        std::fs::create_dir_all(&lib).unwrap();
        std::fs::copy(&dll, lib.join("hello_mod.dll")).unwrap();
        std::fs::write(lib.join("broken.dll"), b"not a dll").unwrap();
        plugins::load_from(vec![lib.clone(), base.join("missing")], base.join("shadow"));
        let out = plugins::OUTCOMES.lock().unwrap().clone();
        assert!(out.iter().any(|(p, r)| p == &lib.join("hello_mod.dll") && r.as_deref() == Ok("hello")), "{out:?}");
        assert!(out.iter().any(|(p, r)| p == &lib.join("broken.dll") && r.is_err()), "{out:?}");
        assert!(base.join("shadow").read_dir().unwrap().count() >= 1, "loaded from a shadow copy");
    }

    #[test]
    fn overlapping_profile_and_dropin_roots_load_each_file_once() {
        let base = std::env::temp_dir().join(format!("sl-overlap-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let mods = base.join("shroudlink_mods");
        let folder = mods.join("meter");
        std::fs::create_dir_all(&folder).unwrap();
        let flat = mods.join("flat.dll");
        let nested = folder.join("meter.dll");
        std::fs::write(&flat, b"flat").unwrap();
        std::fs::write(&nested, b"nested").unwrap();
        let mut roots = vec![nested.clone(), folder.clone(), flat.clone(), mods.clone()];
        roots.extend(mod_folders(&mods));
        assert_eq!(mod_dlls(&roots), vec![nested.clone(), flat.clone()], "first profile occurrence wins");
        let alias = mods.join("alias.dll");
        std::fs::hard_link(&nested, &alias).unwrap();
        assert_eq!(mod_dlls(&[nested.clone(), mods.clone(), folder.clone()]), vec![nested.clone(), flat.clone()], "hard links also refer to the same file");
        let copied = mods.join("meter.dll");
        std::fs::copy(&nested, &copied).unwrap();
        std::fs::copy(&nested, mods.join("renamed.dll")).unwrap();
        assert_eq!(mod_dlls(&[mods.clone(), folder.clone()]), vec![alias.clone(), flat.clone()], "flat files win over identical synced copies, even renamed");
        std::fs::write(&copied, b"others").unwrap();
        assert_eq!(mod_dlls(&[folder, mods]), vec![nested, flat, copied], "equal-sized distinct DLLs with the same name remain separate mods");
        let _ = std::fs::remove_dir_all(base);
    }

    #[test]
    fn dropin_directory_guard_blocks_replacement_but_allows_mod_updates() {
        let base = std::env::temp_dir().join(format!("sl-pin-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let mods = base.join("shroudlink_mods");
        std::fs::create_dir_all(mods.join("meter")).unwrap();
        let dll = mods.join("meter/meter.dll");
        std::fs::write(&dll, b"before").unwrap();
        let guard = CheckedPath::open(&mods, &mods, false).unwrap();
        assert!(std::fs::rename(&mods, base.join("moved")).is_err(), "the automatic root must remain pinned through copying and reloads");
        std::fs::write(&dll, b"after").unwrap();
        assert_eq!(std::fs::read(&dll).unwrap(), b"after");
        drop(guard);
        std::fs::rename(&mods, base.join("moved")).unwrap();
        std::fs::remove_dir_all(base).unwrap();
    }

    #[test]
    fn discovered_subfolders_keep_the_dropin_root_as_their_boundary() {
        let base = std::env::temp_dir().join(format!("sl-boundary-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let mods = base.join("shroudlink_mods");
        let moved = base.join("moved");
        std::fs::create_dir_all(mods.join("meter")).unwrap();
        std::fs::write(mods.join("meter/meter.dll"), b"x").unwrap();
        let mut roots = vec![mods.clone()];
        roots.extend(mod_folders(&mods));
        assert_eq!(mod_dlls(&roots).len(), 1);
        std::fs::rename(&mods, &moved).unwrap();
        if std::os::windows::fs::symlink_dir(&moved, &mods).is_ok() {
            // A previously discovered child cannot make the dropin root a permitted linked ancestor.
            assert!(mod_dlls(&roots).is_empty());
            std::fs::remove_dir(&mods).unwrap();
        } else {
            eprintln!("skipped dropin replacement: directory symlinks unavailable");
        }
        let _ = std::fs::remove_dir_all(base);
    }

    #[test]
    fn finds_dlls_and_eml_mods() {
        let base = std::env::temp_dir().join(format!("kiln-shroudlink-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let mods = base.join("shroudlink_mods");
        std::fs::create_dir_all(mods.join("stacks").join("src")).unwrap();
        std::fs::write(mods.join("b.dll"), b"b").unwrap();
        std::fs::write(mods.join("a.DLL"), b"a").unwrap();
        std::fs::write(mods.join("notes.txt"), b"").unwrap();
        std::fs::write(mods.join("stacks").join("mod.json"), b"{}").unwrap();
        std::fs::write(mods.join("stacks").join("src").join("mod.lua"), b"").unwrap();
        let single = base.join("one.dll");
        std::fs::write(&single, b"").unwrap();
        let roots = vec![single.clone(), mods.clone()];
        let dlls = mod_dlls(&roots);
        assert_eq!(dlls, vec![single.clone(), mods.join("a.DLL"), mods.join("b.dll")]);
        assert_eq!(eml_mods(&roots), vec![mods.join("stacks")]);
        assert_eq!(eml_mods(&[mods.join("stacks")]), vec![mods.join("stacks")]);
        // the launcher's synced folders (shroudlink_mods/<id>/) are roots too; hidden and EML folders are not
        std::fs::create_dir_all(mods.join("meter")).unwrap();
        std::fs::write(mods.join("meter").join("meter.dll"), b"").unwrap();
        std::fs::create_dir_all(mods.join(".kiln-sync-1").join("new")).unwrap();
        std::fs::write(mods.join(".kiln-sync-1").join("new").join("x.dll"), b"").unwrap();
        assert_eq!(mod_folders(&mods), vec![mods.join("meter")]);
        let plan = plan_from(None, "", "", &kiln());
        let r = super::roots(&plan, &base);
        assert_eq!(r, vec![mods.clone(), mods.join("meter")]);
        assert_eq!(mod_dlls(&r), vec![mods.join("a.DLL"), mods.join("b.dll"), mods.join("meter").join("meter.dll")]);
        assert_eq!(eml_mods(&r), vec![mods.join("stacks")], "an EML folder is handed over once");
        let _ = std::fs::remove_dir_all(&base);
    }
}
