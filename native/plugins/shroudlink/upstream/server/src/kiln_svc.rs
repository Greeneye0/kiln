// SPDX-License-Identifier: MIT
//! kiln: Kiln's own (not upstream's). The Kiln services shroudlink 0.9.0's attributes, loot, movement, death, fields and
//! raised events use in Kiln's build, typed once here: sigdb constants, the tick, world singletons and kiln.types (the
//! running build's reflection: types, fields by path, enum values, components, events). Every game value these ports
//! need comes through here or from a service table, never compiled in (docs/kiln/sigport.md, "game values").

use std::collections::HashSet;
use std::ffi::c_void;
use std::sync::OnceLock;

use crate::kiln::{api, owner, service_usable, Fp, KilnServiceHeader, KilnStr, KILN_OK};

// kiln-game-value: not a game value: kiln_api.h KilnResult (Kiln's ABI)
pub(crate) const KILN_ERR_INVALID_ARGUMENT: i32 = 1;
#[cfg(test)]
pub(crate) const KILN_ERR_WRONG_THREAD: i32 = 4;
pub(crate) const KILN_ERR_BUFFER_TOO_SMALL: i32 = 5;
/// kiln_api.h KILN_TICK_PRE (Kiln's ABI)
pub(crate) const KILN_TICK_PRE: i32 = 0;

/// kiln_api.h KilnTickInfo
#[repr(C)]
pub(crate) struct KilnTickInfo {
    pub size: u32,
    pub world_kind: u32,
    pub step: u64,
    pub clock: u32,
    pub clock_delta: u32,
    pub clock_period: i64,
    pub wall_delta_ms: f64,
}
pub(crate) type TickFn = unsafe extern "C" fn(*const KilnTickInfo, *mut c_void);

/// A result code of Kiln's ABI in words, for log lines.
pub(crate) fn result_text(rc: i32) -> &'static str {
    match rc {
        0 => "ok",
        1 => "invalid argument",
        2 => "not found",
        3 => "unavailable",
        4 => "wrong thread",
        5 => "buffer too small",
        6 => "revoked",
        7 => "internal error",
        _ => "unknown result",
    }
}

/// A layout constant Kiln's sigdb captured on this game build, or why there is none.
pub(crate) fn constant(name: &str) -> Result<i64, String> {
    let Some(f) = api().and_then(|a| a.constant) else { return Err("this Kiln core has no constant lookup".into()) };
    let mut v = 0i64;
    match unsafe { f(KilnStr::of(name), &mut v) } {
        KILN_OK => Ok(v),
        rc => Err(format!("Kiln's sigdb has no {name} on this game build ({})", result_text(rc))),
    }
}

/// Form a Rust reference only to a prefix the service actually supplies. Appended callbacks
/// have their own longer mirror and are resolved separately from the required prefix.
pub(crate) fn service<T>(name: &'static str, version: u32) -> Option<&'static T> {
    let lookup = api()?.service?;
    unsafe { service_table(lookup(KilnStr::lit(name), version).cast(), version) }
}

unsafe fn service_table<T>(table: *const KilnServiceHeader, version: u32) -> Option<&'static T> {
    let size = std::mem::size_of::<T>().max(std::mem::size_of::<KilnServiceHeader>());
    (service_usable(table, size) && (*table).version >= version).then(|| &*table.cast::<T>())
}

/// Whether the calling thread is the server world's tick thread (where Kiln's tick-only services answer).
pub(crate) fn on_tick_thread() -> bool {
    api().and_then(|a| a.on_tick_thread).is_some_and(|f| unsafe { f() })
}

/// The server world pointer, 0 before its first step.
pub(crate) fn server_world() -> usize {
    api().and_then(|a| a.server_world).map_or(0, |f| unsafe { f() })
}

/// A world singleton by its type name (`impact::AttributeRegistry`), on the tick thread; None when Kiln has none.
pub(crate) fn singleton(world: usize, name: &str) -> Option<usize> {
    let f = api()?.singleton?;
    (world != 0).then(|| unsafe { f(world, KilnStr::of(name)) }).filter(|&p| p != 0)
}

/// Runs `fn_` at every Pre or Post of the server world's step, on the tick thread. The handle, or Kiln's result.
pub(crate) fn subscribe_tick(phase: i32, fn_: TickFn, user: *mut c_void) -> Result<u64, String> {
    let f = api().and_then(|a| a.subscribe_tick).ok_or("this Kiln core has no tick subscription")?;
    let mut handle = 0u64;
    match unsafe { f(owner(), phase, fn_, user, &mut handle) } {
        KILN_OK => Ok(handle),
        rc => Err(format!("Kiln refused a tick subscription ({})", result_text(rc))),
    }
}

// ---- kiln.types ------------------------------------------------------------------------------------------------------

/// kiln_types.h KILN_TYPE_* (Kiln's ABI: the game's primitive kinds as kiln.types numbers them)
pub(crate) mod kind {
    // kiln-game-value: not a game value: kiln_types.h KILN_TYPE_* (Kiln's ABI)
    pub const BOOL: u8 = 1;
    pub const U8: u8 = 2;
    pub const S8: u8 = 3;
    pub const U16: u8 = 4;
    pub const S16: u8 = 5;
    pub const U32: u8 = 6;
    pub const S32: u8 = 7;
    pub const U64: u8 = 8;
    pub const S64: u8 = 9;
    pub const F32: u8 = 10;
    pub const F64: u8 = 11;
    pub const ENUM: u8 = 12;
    pub const BITMASK8: u8 = 13;
    pub const BITMASK64: u8 = 16;
    pub const TYPEDEF: u8 = 17;
    pub const STRUCT: u8 = 18;
    pub const STATIC_ARRAY: u8 = 19;
    pub const OBJECT_REFERENCE: u8 = 28;
    pub const GUID: u8 = 29;
}

/// kiln: kiln_types.h KilnTypesStatus (Kiln's ABI)
#[repr(C)]
struct TypesStatus {
    size: u32,
    types: u8,
    systems: u8,
    events: u8,
    profiling: u8,
    type_count: u32,
    component_count: u32,
    event_type_count: u32,
    system_count: u32,
    systems_off: u32,
    profile_seconds: f64,
    detail: crate::kiln::KilnStr,
}

/// kiln_types.h KilnTypesApi v1, in order through the original event_post.
#[repr(C)]
struct KilnTypesV1 {
    pub header: KilnServiceHeader,
    status: Option<unsafe extern "C" fn(*mut TypesStatus) -> i32>,
    pub type_count: Fp,
    pub type_at: Fp,
    pub type_by_hash: Option<unsafe extern "C" fn(u32) -> *const c_void>,
    pub type_by_name: Option<unsafe extern "C" fn(KilnStr) -> *const c_void>,
    pub type_info: Option<unsafe extern "C" fn(*const c_void, *mut TypeInfo) -> i32>,
    pub type_field: Option<unsafe extern "C" fn(*const c_void, u32, *mut TypeField) -> i32>,
    pub type_enum: Option<unsafe extern "C" fn(*const c_void, u32, *mut KilnStr, *mut i64) -> i32>,
    pub component_type_count: Option<unsafe extern "C" fn() -> u32>,
    pub component_type_at: Option<unsafe extern "C" fn(u32) -> *const c_void>,
    pub event_type_count: Option<unsafe extern "C" fn() -> u32>,
    pub event_type_at: Option<unsafe extern "C" fn(u32) -> *const c_void>,
    pub systems: [Fp; 6], // system_count, system_info, system_find, system_set_enabled, profile, event_each
    pub event_post: Option<unsafe extern "C" fn(usize, u32, *const c_void, u32) -> i32>,
}

type EventPostBy = unsafe extern "C" fn(u64, usize, u32, *const c_void, u32) -> i32;

#[repr(C)]
struct KilnTypesFull {
    prefix: KilnTypesV1,
    appended: [Fp; 7], // system_release_owner .. ecs_registry
    event_post_by: Option<EventPostBy>,
}

/// kiln_types.h KilnTypeInfo
#[repr(C)]
#[derive(Clone, Copy)]
pub(crate) struct TypeInfo {
    pub size: u32,
    pub index: u32,
    pub name: KilnStr,
    pub qualified_name: KilnStr,
    pub type_size: u32,
    pub alignment: u16,
    pub kind: u8,
    pub flags: u8,
    pub hash: u32,
    pub field_count: u32,
    pub inner: *const c_void,
    pub defaults: *const c_void,
}

/// kiln_types.h KilnTypeField
#[repr(C)]
pub(crate) struct TypeField {
    pub name: KilnStr,
    pub type_: *const c_void,
    pub offset: u64,
}

/// A type of the running build (kiln.types' handle: valid for the process, compared by pointer).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub(crate) struct TypeRef(pub *const c_void);
unsafe impl Send for TypeRef {}
unsafe impl Sync for TypeRef {}

/// A place in a type: where it starts in the root, and what is there.
#[derive(Clone, Copy)]
pub(crate) struct Node {
    pub ty: TypeRef,
    pub offset: u64,
    pub size: u32,
    pub kind: u8,
    /// a static array's element, a struct's base, a typedef's target
    pub inner: Option<TypeRef>,
    /// a struct's own fields, an enum's values, a static array's elements
    pub count: u32,
}

/// Indexed arrays: upstream's reflection table flattens arrays of at most this many elements (componenttypes.py).
pub(crate) const MAX_ARRAY: u32 = 16;
/// Typedef hops and base classes followed (Kiln's own bound).
const MAX_CHAIN: usize = 64;
/// Path segments (Kiln's own bound).
const MAX_PATH: usize = 512;

#[derive(Clone, Copy)]
pub(crate) struct Types(&'static KilnTypesV1, Option<EventPostBy>);
unsafe impl Send for Types {}
unsafe impl Sync for Types {}

/// kiln.types v1. Event posting is optional and cannot disable field or enum lookups.
pub(crate) fn types() -> Option<Types> {
    static TYPES: OnceLock<Option<Types>> = OnceLock::new();
    *TYPES.get_or_init(|| {
        let t = service::<KilnTypesV1>("kiln.types", 1)?;
        let complete = t.type_by_hash.is_some() && t.type_by_name.is_some() && t.type_info.is_some() && t.type_field.is_some() && t.type_enum.is_some()
            && t.component_type_count.is_some() && t.component_type_at.is_some();
        let by = service::<KilnTypesFull>("kiln.types", 1).and_then(|full| full.event_post_by);
        complete.then_some(Types(t, by))
    })
}

impl Types {
    /// The event stream capability is fixed when kiln.types initializes, independently of reflection.
    pub(crate) fn posting(&self) -> Result<u32, String> {
        if self.0.event_type_count.is_none() || self.0.event_type_at.is_none() {
            return Err("kiln.types has no event type list".into());
        }
        if self.1.is_none() && self.0.event_post.is_none() {
            return Err("kiln.types has no event posting callback".into());
        }
        let status = self.0.status.ok_or("kiln.types has no status")?;
        let mut s: TypesStatus = unsafe { std::mem::zeroed() };
        s.size = std::mem::size_of::<TypesStatus>() as u32;
        match unsafe { status(&mut s) } {
            KILN_OK if s.events != 0 && s.event_type_count != 0 => Ok(s.event_type_count),
            KILN_OK => Err(format!("kiln.types found no event streams ({})", unsafe { s.detail.text() })),
            rc => Err(format!("kiln.types has no status ({})", result_text(rc))),
        }
    }

    pub(crate) fn by_name(&self, name: &str) -> Option<TypeRef> {
        let t = unsafe { (self.0.type_by_name?)(KilnStr::of(name)) };
        (!t.is_null()).then_some(TypeRef(t))
    }

    pub(crate) fn by_hash(&self, hash: u32) -> Option<TypeRef> {
        let t = unsafe { (self.0.type_by_hash?)(hash) };
        (!t.is_null()).then_some(TypeRef(t))
    }

    pub(crate) fn info(&self, t: TypeRef) -> Option<TypeInfo> {
        let mut i: TypeInfo = unsafe { std::mem::zeroed() };
        i.size = std::mem::size_of::<TypeInfo>() as u32;
        (unsafe { (self.0.type_info?)(t.0, &mut i) } == KILN_OK).then_some(i)
    }

    /// Own field `index` of a struct: its name, type and offset in that struct.
    pub(crate) fn field(&self, t: TypeRef, index: u32) -> Option<(String, TypeRef, u64)> {
        let mut f: TypeField = unsafe { std::mem::zeroed() };
        if unsafe { (self.0.type_field?)(t.0, index, &mut f) } != KILN_OK || f.type_.is_null() {
            return None;
        }
        Some((unsafe { f.name.text() }, TypeRef(f.type_), f.offset))
    }

    fn node(&self, t: TypeRef, offset: u64) -> Option<Node> {
        let i = self.info(t)?;
        Some(Node { ty: t, offset, size: i.type_size, kind: i.kind, inner: (!i.inner.is_null()).then_some(TypeRef(i.inner)), count: i.field_count })
    }

    /// `t` through its typedefs (each the same size as what it names).
    fn resolved(&self, mut n: Node) -> Option<Node> {
        for _ in 0..MAX_CHAIN {
            if n.kind != kind::TYPEDEF {
                return Some(n);
            }
            let target = self.node(n.inner?, n.offset)?;
            if target.size != n.size {
                return None;
            }
            n = target;
        }
        None
    }

    /// A struct's member by name, its base classes first (a base sits at +0; the first name found wins, as upstream's
    /// table generator kept the first).
    fn member(&self, owner: Node, name: &str) -> Option<Node> {
        let mut chain = vec![owner.ty];
        let mut at = owner;
        for _ in 0..MAX_CHAIN {
            match at.inner.and_then(|b| self.node(b, 0)) {
                Some(base) if base.kind == kind::STRUCT => {
                    chain.push(base.ty);
                    at = base;
                }
                _ => break,
            }
        }
        for &t in chain.iter().rev() {
            let count = self.info(t)?.field_count;
            for i in 0..count {
                let (n, ft, off) = self.field(t, i)?;
                if n == name {
                    let node = self.resolved(self.node(ft, owner.offset.checked_add(off)?)?)?;
                    // A nested field must fit its own struct, including when inherited from a base.
                    let extent = owner.size.min(self.info(t)?.type_size);
                    return (off.checked_add(u64::from(node.size))? <= u64::from(extent)).then_some(node);
                }
            }
        }
        None
    }

    /// The node `path` ("a.b[2].c") names in `root`, every step inside its owner. An index needs a static array of at
    /// most [`MAX_ARRAY`] elements.
    pub(crate) fn walk(&self, root: TypeRef, path: &str) -> Option<Node> {
        if path.is_empty() || path.len() > MAX_PATH {
            return None;
        }
        let top = self.resolved(self.node(root, 0)?)?;
        let mut n = top;
        for segment in path.split('.') {
            let (name, mut rest) = segment.split_at(segment.find('[').unwrap_or(segment.len()));
            if !valid_name(name) || n.kind != kind::STRUCT {
                return None;
            }
            n = self.member(n, name)?;
            while !rest.is_empty() {
                let (index, after) = rest.strip_prefix('[')?.split_once(']')?;
                if index.len() > 1 && index.starts_with('0') {
                    return None; // upstream's table only contains the canonical decimal index
                }
                let index: u32 = index.parse().ok().filter(|_| index.bytes().all(|b| b.is_ascii_digit()))?;
                if n.kind != kind::STATIC_ARRAY || n.count == 0 || n.count > MAX_ARRAY || index >= n.count {
                    return None;
                }
                let element = self.node(n.inner?, 0)?;
                let start = n.offset.checked_add(index as u64 * element.size as u64)?;
                if (index as u64 + 1) * element.size as u64 > n.size as u64 {
                    return None;
                }
                n = self.resolved(Node { offset: start, ..element })?;
                rest = after;
            }
            if n.offset.checked_add(n.size as u64)? > top.size as u64 {
                return None;
            }
        }
        Some(n)
    }

    /// A reflected type's size (`keen::ecs::DynamicLocomotion`).
    pub(crate) fn size_of(&self, name: &str) -> Option<u32> {
        self.info(self.by_name(name)?).map(|i| i.type_size)
    }

    /// Every value of an enum or bitmask (through typedefs): name and number.
    pub(crate) fn enum_values(&self, name: &str) -> Option<Vec<(String, i64)>> {
        let n = self.resolved(self.node(self.by_name(name)?, 0)?)?;
        let mut out = Vec::with_capacity(n.count as usize);
        for i in 0..n.count {
            let (mut s, mut v) = (KilnStr::lit(""), 0i64);
            if unsafe { (self.0.type_enum?)(n.ty.0, i, &mut s, &mut v) } != KILN_OK {
                return None;
            }
            out.push((unsafe { s.text() }, v));
        }
        Some(out)
    }

    /// The number of `value` in the enum `name`.
    pub(crate) fn enum_value(&self, name: &str, value: &str) -> Option<i64> {
        self.enum_values(name)?.into_iter().find(|(n, _)| n == value).map(|(_, v)| v)
    }

    /// The game's ECS component types (by handle), built once.
    pub(crate) fn components(&self) -> &'static HashSet<TypeRef> {
        static SET: OnceLock<HashSet<TypeRef>> = OnceLock::new();
        SET.get_or_init(|| self.list(self.0.component_type_count, self.0.component_type_at))
    }

    /// The game's ECS event types (by handle), built once.
    pub(crate) fn events(&self) -> &'static HashSet<TypeRef> {
        static SET: OnceLock<HashSet<TypeRef>> = OnceLock::new();
        SET.get_or_init(|| self.list(self.0.event_type_count, self.0.event_type_at))
    }

    pub(crate) fn list(&self, count: Option<unsafe extern "C" fn() -> u32>, at: Option<unsafe extern "C" fn(u32) -> *const c_void>) -> HashSet<TypeRef> {
        let (Some(count), Some(at)) = (count, at) else { return HashSet::new() };
        (0..unsafe { count() }).map(|i| unsafe { at(i) }).filter(|t| !t.is_null()).map(TypeRef).collect()
    }

    /// The reflected size of the ECS event type `hash`, when it is one on this build.
    pub(crate) fn event_size(&self, hash: u32, events: &HashSet<TypeRef>) -> Option<u32> {
        let t = self.by_hash(hash).filter(|t| events.contains(t))?;
        self.info(t).map(|i| i.type_size)
    }

    /// Queues an event into the server world's stream (tick thread): Kiln's result code.
    pub(crate) fn post(&self, world: usize, hash: u32, data: &[u8]) -> i32 {
        unsafe {
            if let Some(f) = self.1 {
                return f(owner(), world, hash, data.as_ptr().cast(), data.len() as u32);
            }
            match self.0.event_post {
                Some(f) => f(world, hash, data.as_ptr().cast(), data.len() as u32),
                None => crate::kiln::KILN_ERR_UNAVAILABLE,
            }
        }
    }
}

/// A C identifier: what a reflected field is called.
fn valid_name(name: &str) -> bool {
    let mut b = name.bytes();
    b.next().is_some_and(|c| c.is_ascii_alphabetic() || c == b'_') && b.all(|c| c.is_ascii_alphanumeric() || c == b'_')
}

/// Host tests: a fake kiln.types over types declared in the test (thread-local, so tests run side by side).
#[cfg(test)]
pub(crate) mod fake {
    use super::*;
    use std::cell::RefCell;

    pub struct FakeType {
        pub name: &'static str,
        pub size: u32,
        pub kind: u8,
        pub hash: u32,
        pub inner: Option<usize>,
        pub count: u32,
        pub fields: Vec<(&'static str, usize, u64)>,
        pub values: Vec<(&'static str, i64)>,
    }

    pub fn ty(name: &'static str, size: u32, kind: u8) -> FakeType {
        FakeType { name, size, kind, hash: 0, inner: None, count: 0, fields: vec![], values: vec![] }
    }

    thread_local! {
        pub static TYPES: RefCell<Vec<FakeType>> = const { RefCell::new(Vec::new()) };
        pub static COMPONENTS: RefCell<Vec<usize>> = const { RefCell::new(Vec::new()) };
        pub static EVENTS: RefCell<Vec<usize>> = const { RefCell::new(Vec::new()) };
        pub static POSTED: RefCell<Vec<(u32, Vec<u8>)>> = const { RefCell::new(Vec::new()) };
        pub static POST_RESULT: RefCell<i32> = const { RefCell::new(0) };
    }

    fn handle(i: usize) -> *const c_void {
        (i + 1) as *const c_void
    }
    fn index(t: *const c_void) -> Option<usize> {
        let i = (t as usize).checked_sub(1)?;
        TYPES.with(|v| (i < v.borrow().len()).then_some(i))
    }
    fn leak(s: &str) -> KilnStr {
        KilnStr::of(Box::leak(s.to_string().into_boxed_str()))
    }

    unsafe extern "C" fn by_hash(hash: u32) -> *const c_void {
        TYPES.with(|v| v.borrow().iter().position(|t| t.hash == hash && hash != 0).map_or(std::ptr::null(), handle))
    }
    unsafe extern "C" fn by_name(name: KilnStr) -> *const c_void {
        let name = name.text();
        TYPES.with(|v| v.borrow().iter().position(|t| t.name == name).map_or(std::ptr::null(), handle))
    }
    unsafe extern "C" fn info(t: *const c_void, out: *mut TypeInfo) -> i32 {
        let Some(i) = index(t) else { return 2 };
        TYPES.with(|v| {
            let t = &v.borrow()[i];
            let o = &mut *out;
            o.name = leak(t.name);
            o.qualified_name = leak(t.name);
            o.type_size = t.size;
            o.kind = t.kind;
            o.hash = t.hash;
            o.field_count = if t.kind == kind::STRUCT { t.fields.len() as u32 } else if t.values.is_empty() { t.count } else { t.values.len() as u32 };
            o.inner = t.inner.map_or(std::ptr::null(), handle);
        });
        0
    }
    unsafe extern "C" fn field(t: *const c_void, i: u32, out: *mut TypeField) -> i32 {
        let Some(t) = index(t) else { return 2 };
        TYPES.with(|v| match v.borrow()[t].fields.get(i as usize) {
            Some(&(name, ty, offset)) => {
                *out = TypeField { name: leak(name), type_: handle(ty), offset };
                0
            }
            None => 1,
        })
    }
    unsafe extern "C" fn value(t: *const c_void, i: u32, name: *mut KilnStr, value: *mut i64) -> i32 {
        let Some(t) = index(t) else { return 2 };
        TYPES.with(|v| match v.borrow()[t].values.get(i as usize) {
            Some(&(n, x)) => {
                *name = leak(n);
                *value = x;
                0
            }
            None => 1,
        })
    }
    unsafe extern "C" fn component_count() -> u32 {
        COMPONENTS.with(|c| c.borrow().len() as u32)
    }
    unsafe extern "C" fn component_at(i: u32) -> *const c_void {
        COMPONENTS.with(|c| c.borrow().get(i as usize).map_or(std::ptr::null(), |&t| handle(t)))
    }
    unsafe extern "C" fn status(out: *mut TypesStatus) -> i32 {
        (*out).events = u8::from(event_count() != 0);
        (*out).event_type_count = event_count();
        KILN_OK
    }
    unsafe extern "C" fn event_count() -> u32 {
        EVENTS.with(|c| c.borrow().len() as u32)
    }
    unsafe extern "C" fn event_at(i: u32) -> *const c_void {
        EVENTS.with(|c| c.borrow().get(i as usize).map_or(std::ptr::null(), |&t| handle(t)))
    }
    unsafe extern "C" fn post(_world: usize, hash: u32, data: *const c_void, size: u32) -> i32 {
        let rc = POST_RESULT.with(|r| *r.borrow());
        if rc == 0 {
            POSTED.with(|p| p.borrow_mut().push((hash, std::slice::from_raw_parts(data.cast::<u8>(), size as usize).to_vec())));
        }
        rc
    }

    /// Installs `types` for this thread and returns a kiln.types view over them (a v1 table without event_post_by).
    pub fn install(types: Vec<FakeType>) -> Types {
        TYPES.with(|v| *v.borrow_mut() = types);
        let table = Box::leak(Box::new(KilnTypesV1 {
            header: KilnServiceHeader { size: std::mem::size_of::<KilnTypesV1>() as u32, version: 1 },
            status: Some(status),
            type_count: std::ptr::null(),
            type_at: std::ptr::null(),
            type_by_hash: Some(by_hash),
            type_by_name: Some(by_name),
            type_info: Some(info),
            type_field: Some(field),
            type_enum: Some(value),
            component_type_count: Some(component_count),
            component_type_at: Some(component_at),
            event_type_count: Some(event_count),
            event_type_at: Some(event_at),
            systems: [std::ptr::null(); 6],
            event_post: Some(post),
        }));
        Types(table, None)
    }
}

#[cfg(test)]
mod tests {
    use super::fake::*;
    use super::*;

    fn layout() -> Types {
        // 0 Base { a u32 @0 }, 1 Root : Base { b u16 @4, inner Inner @8, list [Inner; 3] @16, big [u8; 32] @40, alias @72 }
        let mut base = ty("Base", 4, kind::STRUCT);
        base.fields = vec![("a", 2, 0)];
        let mut root = ty("Root", 80, kind::STRUCT);
        root.inner = Some(0);
        root.fields = vec![("b", 3, 4), ("inner", 4, 8), ("list", 5, 16), ("big", 6, 40), ("alias", 8, 72)];
        let mut inner = ty("Inner", 8, kind::STRUCT);
        inner.fields = vec![("x", 2, 0), ("y", 7, 4)];
        let mut list = ty("List", 24, kind::STATIC_ARRAY);
        list.inner = Some(4);
        list.count = 3;
        let mut big = ty("Big", 32, kind::STATIC_ARRAY);
        big.inner = Some(9);
        big.count = 32;
        let mut alias = ty("Alias", 4, kind::TYPEDEF);
        alias.inner = Some(10);
        let mut flags = ty("Flags", 4, kind::ENUM);
        flags.values = vec![("Zero", 0), ("Jump", 10)];
        install(vec![base, root, ty("u32", 4, kind::U32), ty("u16", 2, kind::U16), inner, list, big, ty("f32", 4, kind::F32), alias, ty("u8", 1, kind::U8), flags])
    }

    #[test]
    fn field_paths_require_complete_indices_and_stay_inside_each_parent() {
        let t = layout();
        let root = t.by_name("Root").unwrap();
        for bad in ["a[", "inner[.x", "list[1][.y", "list[01].x", "list[1].x["] {
            assert!(t.walk(root, bad).is_none(), "{bad}");
        }
        super::fake::TYPES.with(|types| types.borrow_mut()[4].fields[1].2 = 8);
        assert!(t.walk(root, "inner.y").is_none(), "inside Root but beyond Inner");
        assert!(t.walk(root, "list[1].y").is_none(), "inside list but beyond this element");
    }

    #[test]
    fn services_accept_only_complete_prefixes_of_the_requested_version() {
        let t = layout();
        let table = std::ptr::from_ref(t.0).cast::<KilnServiceHeader>();
        unsafe {
            assert!(service_table::<KilnTypesV1>(table, 1).is_some());
            assert!(service_table::<KilnTypesFull>(table, 1).is_none(), "legacy table ends at event_post");
            assert!(service_table::<KilnTypesV1>(table, 2).is_none(), "old version");
            assert!(service_table::<KilnTypesV1>(std::ptr::null(), 1).is_none());
        }
        assert!(t.posting().is_err_and(|why| why.contains("no event streams")));
        assert!(t.by_name("Root").is_some(), "reflection is still available");
        EVENTS.with(|events| events.borrow_mut().push(0));
        assert_eq!(t.posting(), Ok(1));
    }

    #[test]
    fn event_post_by_uses_the_appended_slot_only_when_present() {
        unsafe extern "C" fn by_owner(who: u64, _: usize, _: u32, _: *const c_void, _: u32) -> i32 {
            if who == owner() { KILN_OK } else { KILN_ERR_INVALID_ARGUMENT }
        }
        // kiln-game-value: not a game value: kiln_types.h callback offsets in kiln-abi/src/layout.rs
        assert_eq!(std::mem::offset_of!(KilnTypesFull, event_post_by), 216);
        let mut table: KilnTypesFull = unsafe { std::mem::zeroed() };
        table.prefix.header = KilnServiceHeader { size: std::mem::size_of::<KilnTypesFull>() as u32, version: 1 };
        table.event_post_by = Some(by_owner);
        let table = Box::leak(Box::new(table));
        let raw = std::ptr::from_ref(table).cast::<KilnServiceHeader>();
        let by = unsafe { service_table::<KilnTypesFull>(raw, 1) }.and_then(|t| t.event_post_by);
        let t = Types(&table.prefix, by);
        assert_eq!(t.post(0, 1, &[1]), KILN_OK, "only the owner callback is present");
    }

    #[test]
    fn walks_paths_like_upstreams_table() {
        let t = layout();
        let root = t.by_name("Root").unwrap();
        let at = |p: &str| t.walk(root, p).map(|n| (n.offset, n.size, n.kind));
        assert_eq!(at("a"), Some((0, 4, kind::U32)), "a base class's field");
        assert_eq!(at("b"), Some((4, 2, kind::U16)));
        assert_eq!(at("inner.y"), Some((12, 4, kind::F32)));
        assert_eq!(at("list[2].y"), Some((16 + 16 + 4, 4, kind::F32)));
        assert_eq!(at("alias"), Some((72, 4, kind::ENUM)), "through the typedef");
        assert_eq!(at("list[3].y"), None, "past the array");
        assert_eq!(at("big[1]"), None, "only arrays of at most 16 are indexed");
        assert_eq!(at("big").map(|n| n.1), Some(32));
        for bad in ["", "nope", "inner.", "inner..y", "b.x", "list[1", "list[x]", "list[1]x", "a::b", "list[-1].y"] {
            assert!(at(bad).is_none(), "{bad}");
        }
        assert_eq!(t.enum_value("Flags", "Jump"), Some(10));
        assert_eq!(t.enum_value("Alias", "Jump"), Some(10), "through the typedef");
        assert_eq!(t.enum_value("Flags", "Fly"), None);
        assert_eq!(t.size_of("Root"), Some(80));
    }
}
