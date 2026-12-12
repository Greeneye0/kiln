// SPDX-License-Identifier: MIT
//! kiln: Kiln's own (not upstream's). Component fields by name for mods (HostApi v11 `read_field`, `write_field`,
//! `field_offset`) in Kiln's build. Upstream's `fields.rs` serves `component_fields.tsv`, a reflection table compiled
//! in for one game build; here every layout comes from kiln.types, the running build's own reflection, walked by path
//! with the rules that generated that table (research/scripts/componenttypes.py): base classes first, typedefs
//! followed, `[i]` on static arrays of at most 16 elements, and only leaves answer (a struct or an unindexed small
//! array is no field). On build 27235125 this gives all 12,859 rows of upstream's table
//! (`../../tests/shroudlink_fields_types_test.py`).
//!
//! As upstream, the layout is picked by the size the entity's archetype stores: `keen::ecs::Name` if it is that size,
//! else `keen::ecs::DynamicName` (the server's `Locomotion` stores a 456-byte `DynamicLocomotion`). The component's
//! hash is kiln.types', accepted only for a type in the game's own ECS component list. Reads and writes go through
//! the same `components::of` path as `world::read_component`.

use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;

use chestsort_common::log;

use crate::kiln_svc::{kind, types, Node, TypeRef, Types, MAX_ARRAY};
use crate::{components, events, world_ctx};

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Field {
    pub offset: usize,
    pub size: usize,
    /// u8 … i64, f32, f64, bool, enum, bits, guid, ref (a resource's 16-byte guid), bytes
    pub kind: &'static str,
}

/// Lookups remembered per (component, stored size, path) and per component name (Kiln's own bound: a mod asking for
/// ever new names cannot grow it without end; when full it starts over).
const MAX_CACHED: usize = 4096;

#[derive(Default)]
struct Cache {
    fields: HashMap<(String, usize, String), Option<Field>>,
    hashes: HashMap<String, Option<u32>>,
}

static CACHE: Mutex<Option<Cache>> = Mutex::new(None);

/// Upstream's kind of a leaf of this kiln.types kind.
fn kind_name(k: u8) -> Option<&'static str> {
    Some(match k {
        kind::BOOL => "bool",
        kind::U8 => "u8",
        kind::S8 => "i8",
        kind::U16 => "u16",
        kind::S16 => "i16",
        kind::U32 => "u32",
        kind::S32 => "i32",
        kind::U64 => "u64",
        kind::S64 => "i64",
        kind::F32 => "f32",
        kind::F64 => "f64",
        kind::ENUM => "enum",
        kind::BITMASK8..=kind::BITMASK64 => "bits",
        kind::GUID => "guid",
        kind::OBJECT_REFERENCE => "ref",
        _ => return None,
    })
}

/// The field at a node, if it is a leaf: a primitive, or a static array the table did not flatten (no elements, more
/// than [`MAX_ARRAY`], or no element type) as its bytes.
fn leaf(n: &Node) -> Option<Field> {
    let kind = match kind_name(n.kind) {
        Some(k) => k,
        None if n.kind == kind::STATIC_ARRAY && (n.count == 0 || n.count > MAX_ARRAY || n.inner.is_none()) => "bytes",
        None => return None,
    };
    Some(Field { offset: usize::try_from(n.offset).ok()?, size: n.size as usize, kind })
}

/// A component's short name as upstream's table had them (`FallDamage`, never `keen::ecs::FallDamage`).
fn short_name(name: &str) -> bool {
    let mut b = name.bytes();
    b.next().is_some_and(|c| c.is_ascii_alphabetic() || c == b'_') && b.all(|c| c.is_ascii_alphanumeric() || c == b'_')
}

/// `keen::ecs::<component>` if it is `stored` bytes, else `keen::ecs::Dynamic<component>` (upstream's rule).
fn layout(t: &Types, component: &str, stored: usize) -> Option<TypeRef> {
    if !short_name(component) {
        return None;
    }
    [format!("keen::ecs::{component}"), format!("keen::ecs::Dynamic{component}")]
        .iter()
        .filter_map(|name| t.by_name(name))
        .find(|&ty| t.info(ty).is_some_and(|i| i.type_size as usize == stored))
}

/// The leaf `path` names in `component` stored in `stored` bytes.
fn resolve(t: &Types, component: &str, stored: usize, path: &str) -> Option<Field> {
    leaf(&t.walk(layout(t, component, stored)?, path)?)
}

/// The descriptor hash of a game ECS component by its short name (`keen::ecs::Component`, the base of them all, is
/// none).
fn component_hash(t: &Types, components: &HashSet<TypeRef>, component: &str) -> Option<u32> {
    if !short_name(component) || component == "Component" {
        return None;
    }
    let ty = t.by_name(&format!("keen::ecs::{component}")).filter(|ty| components.contains(ty))?;
    t.info(ty).map(|i| i.hash)
}

impl Cache {
    fn bounded<K, V>(map: &mut HashMap<K, V>) -> &mut HashMap<K, V> {
        if map.len() >= MAX_CACHED {
            map.clear();
        }
        map
    }

    fn field(&mut self, t: &Types, component: &str, stored: usize, path: &str) -> Option<Field> {
        let key = (component.to_owned(), stored, path.to_owned());
        if let Some(&known) = self.fields.get(&key) {
            return known;
        }
        let found = resolve(t, component, stored, path);
        Self::bounded(&mut self.fields).insert(key, found);
        found
    }

    fn hash(&mut self, t: &Types, components: &HashSet<TypeRef>, component: &str) -> Option<u32> {
        if let Some(&known) = self.hashes.get(component) {
            return known;
        }
        let found = component_hash(t, components, component);
        Self::bounded(&mut self.hashes).insert(component.to_owned(), found);
        found
    }
}

/// kiln.types, or None (said once in the log: then no field is known, as upstream answers for an unknown one).
fn reflection() -> Option<Types> {
    static SAID: AtomicBool = AtomicBool::new(false);
    let t = types();
    if t.is_none() && !SAID.swap(true, Ordering::Relaxed) {
        log!("fields: Kiln has no kiln.types, so no component field is known by name");
    }
    t
}

fn cached<R>(f: impl FnOnce(&mut Cache, &Types) -> Option<R>) -> Option<R> {
    let t = reflection()?;
    let mut cache = CACHE.lock().ok()?;
    f(cache.get_or_insert_with(Cache::default), &t)
}

/// Where `path` sits in `component` stored in `stored` bytes, on the running build (any thread: kiln.types only).
pub fn field(component: &str, stored: usize, path: &str) -> Option<Field> {
    cached(|cache, t| cache.field(t, component, stored, path))
}

/// A field of an entity's component: its address and description.
fn locate(ctx: *mut crate::game::Ctx, entity: u32, component: &str, path: &str) -> Option<(*mut u8, Field)> {
    let hash = cached(|cache, t| cache.hash(t, t.components(), component))?;
    unsafe {
        let record = events::game().entity_record(ctx, entity)?;
        let (addr, stored) = components::of(ctx, &record, hash)?;
        let field = field(component, stored as usize, path)?;
        (field.offset + field.size <= stored as usize).then(|| (addr.add(field.offset), field))
    }
}

/// Copies a field into `out` (up to its length); returns the field's size, 0 if the entity
/// has no such component or field.
pub fn read(entity: u32, component: &str, path: &str, out: &mut [u8]) -> usize {
    world_ctx::with(|ctx| {
        let (at, field) = locate(ctx, entity, component, path)?;
        let n = field.size.min(out.len());
        unsafe { std::ptr::copy_nonoverlapping(at, out.as_mut_ptr(), n) };
        Some(field.size)
    })
    .flatten()
    .unwrap_or(0)
}

/// Writes a field; `data` must have the field's exact size.
pub fn write(entity: u32, component: &str, path: &str, data: &[u8]) -> bool {
    world_ctx::with(|ctx| {
        let (at, field) = locate(ctx, entity, component, path)?;
        (field.size == data.len()).then(|| unsafe { std::ptr::copy_nonoverlapping(data.as_ptr(), at, data.len()) })
    })
    .flatten()
    .is_some()
}

unsafe fn text<'a>(ptr: *const u8, len: usize) -> Option<&'a str> {
    (!ptr.is_null()).then(|| std::str::from_utf8(std::slice::from_raw_parts(ptr, len)).ok()).flatten()
}

pub unsafe extern "C" fn api_read_field(entity: u32, component: *const u8, component_len: usize, path: *const u8, path_len: usize, out: *mut u8, cap: usize) -> usize {
    let (Some(component), Some(path)) = (text(component, component_len), text(path, path_len)) else { return 0 };
    let mut buf = vec![0u8; cap];
    let size = read(entity, component, path, &mut buf);
    std::ptr::copy_nonoverlapping(buf.as_ptr(), out, size.min(cap));
    size
}

/// HostApi v11: where a field sits in a component stored in `stored` bytes (a pure lookup, no world access: mods read
/// a component once and decode its fields locally).
pub unsafe extern "C" fn api_field_offset(component: *const u8, component_len: usize, stored: usize, path: *const u8, path_len: usize, offset: *mut u32, size: *mut u32) -> bool {
    let (Some(component), Some(path)) = (text(component, component_len), text(path, path_len)) else { return false };
    let Some(field) = field(component, stored, path) else { return false };
    if !offset.is_null() {
        *offset = field.offset as u32;
    }
    if !size.is_null() {
        *size = field.size as u32;
    }
    true
}

pub unsafe extern "C" fn api_write_field(entity: u32, component: *const u8, component_len: usize, path: *const u8, path_len: usize, data: *const u8, len: usize) -> bool {
    let (Some(component), Some(path)) = (text(component, component_len), text(path, path_len)) else { return false };
    !data.is_null() && write(entity, component, path, std::slice::from_raw_parts(data, len))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::kiln_svc::fake::*;

    /// keen::ecs::Thing (96 bytes, a component, base keen::ecs::Component) and its 16-byte DynamicThing twin.
    fn reflection() -> Types {
        let mut component = ty("keen::ecs::Component", 0, kind::STRUCT);
        component.hash = 0x1111;
        let mut base = ty("keen::Base", 4, kind::STRUCT);
        base.fields = vec![("a", 3, 0)];
        let mut thing = ty("keen::ecs::Thing", 96, kind::STRUCT);
        thing.hash = 0xabcd;
        thing.inner = Some(1);
        thing.fields = vec![("b", 4, 4), ("inner", 5, 8), ("list", 6, 16), ("big", 7, 40), ("alias", 9, 72), ("guid", 13, 76)];
        let mut inner = ty("keen::Inner", 8, kind::STRUCT);
        inner.fields = vec![("x", 3, 0), ("y", 8, 4)];
        let mut list = ty("keen::List", 24, kind::STATIC_ARRAY);
        list.inner = Some(5);
        list.count = 3;
        let mut big = ty("keen::Big", 32, kind::STATIC_ARRAY);
        big.inner = Some(10);
        big.count = 32;
        let mut alias = ty("keen::Alias", 4, kind::TYPEDEF);
        alias.inner = Some(11);
        let mut flags = ty("keen::Flags", 4, kind::BITMASK8 + 2);
        flags.values = vec![("Jump", 1)];
        let mut dynamic = ty("keen::ecs::DynamicThing", 16, kind::STRUCT);
        dynamic.fields = vec![("falling", 12, 0), ("altitude", 8, 4)];
        let mut event = ty("keen::ecs::NotAComponent", 4, kind::STRUCT);
        event.hash = 0xeeee;
        event.fields = vec![("a", 3, 0)];
        let types = vec![
            component,                                   // 0
            base,                                        // 1
            thing,                                       // 2
            ty("keen::uint32", 4, kind::U32),            // 3
            ty("keen::uint16", 2, kind::U16),            // 4
            inner,                                       // 5
            list,                                        // 6
            big,                                         // 7
            ty("keen::float32", 4, kind::F32),           // 8
            alias,                                       // 9
            ty("keen::uint8", 1, kind::U8),              // 10
            flags,                                       // 11
            ty("keen::bool", 1, kind::BOOL),             // 12
            ty("keen::Guid", 16, kind::GUID),            // 13
            dynamic,                                     // 14
            event,                                       // 15
        ];
        let t = install(types);
        COMPONENTS.with(|c| *c.borrow_mut() = vec![0, 2]);
        t
    }

    /// The game's component list of this thread's fake (kiln_svc's `components()` is built once per process).
    fn components(t: &Types) -> HashSet<TypeRef> {
        ["keen::ecs::Component", "keen::ecs::Thing"].iter().filter_map(|n| t.by_name(n)).collect()
    }

    #[test]
    fn fields_come_from_kiln_types_by_path() {
        let t = reflection();
        let at = |stored: usize, p: &str| resolve(&t, "Thing", stored, p).map(|f| (f.offset, f.size, f.kind));
        assert_eq!(at(96, "a"), Some((0, 4, "u32")), "a base class's field");
        assert_eq!(at(96, "b"), Some((4, 2, "u16")));
        assert_eq!(at(96, "inner.y"), Some((12, 4, "f32")));
        assert_eq!(at(96, "list[0].x"), Some((16, 4, "u32")));
        assert_eq!(at(96, "list[2].y"), Some((16 + 16 + 4, 4, "f32")));
        assert_eq!(at(96, "alias"), Some((72, 4, "bits")), "through the typedef");
        assert_eq!(at(96, "guid"), Some((76, 16, "guid")));
        assert_eq!(at(96, "big"), Some((40, 32, "bytes")), "an array of more than 16 is a bytes leaf");
        assert_eq!(at(96, "list[3].x"), None, "past the array");
        assert_eq!(at(96, "big[1]"), None, "only arrays of at most 16 are indexed");
        for not_a_leaf in ["inner", "list", "list[1]"] {
            assert_eq!(at(96, not_a_leaf), None, "{not_a_leaf}");
        }
        for bad in ["", "nope", "inner.", "inner..y", "list[1", "list[x].y", "a::b"] {
            assert_eq!(at(96, bad), None, "{bad}");
        }
    }

    #[test]
    fn the_stored_size_picks_the_dynamic_twin() {
        let t = reflection();
        assert_eq!(resolve(&t, "Thing", 16, "altitude"), Some(Field { offset: 4, size: 4, kind: "f32" }));
        assert_eq!(resolve(&t, "Thing", 16, "falling").map(|f| f.kind), Some("bool"));
        assert_eq!(resolve(&t, "Thing", 96, "altitude"), None, "the full type has no such field");
        assert_eq!(resolve(&t, "Thing", 20, "a"), None, "neither size");
        assert_eq!(resolve(&t, "DynamicThing", 16, "altitude").map(|f| f.offset), Some(4), "the twin by its own name");
        for qualified in ["keen::ecs::Thing", "ecs::Thing", "Thing ", ""] {
            assert_eq!(resolve(&t, qualified, 96, "b"), None, "{qualified:?}");
        }
    }

    #[test]
    fn only_game_components_have_a_hash() {
        let t = reflection();
        let list = components(&t);
        assert_eq!(component_hash(&t, &list, "Thing"), Some(0xabcd));
        assert_eq!(component_hash(&t, &list, "Component"), None, "the base of every component");
        assert_eq!(component_hash(&t, &list, "NotAComponent"), None);
        assert_eq!(component_hash(&t, &list, "DynamicThing"), None, "not in the game's component list");
        assert_eq!(component_hash(&t, &list, "keen::ecs::Thing"), None);
    }

    #[test]
    fn the_cache_remembers_and_stays_bounded() {
        let t = reflection();
        let mut cache = Cache::default();
        assert_eq!(cache.field(&t, "Thing", 96, "b").map(|f| f.offset), Some(4));
        assert_eq!(cache.field(&t, "Thing", 96, "b").map(|f| f.offset), Some(4), "from the cache");
        assert_eq!(cache.hash(&t, &components(&t), "Thing"), Some(0xabcd));
        for i in 0..MAX_CACHED + 10 {
            let _ = cache.field(&t, "Thing", 96, &format!("nope{i}"));
            let _ = cache.hash(&t, &HashSet::new(), &format!("Nope{i}"));
            assert!(cache.fields.len() <= MAX_CACHED && cache.hashes.len() <= MAX_CACHED);
        }
        assert_eq!(cache.field(&t, "Thing", 96, "list[1].y").map(|f| f.offset), Some(16 + 8 + 4));
    }

    #[test]
    fn without_kiln_types_no_field_is_known() {
        // the host test has no Kiln: kiln.types is missing, as on a Kiln without it
        assert_eq!(field("Thing", 96, "b"), None);
        unsafe {
            let (mut offset, mut size) = (9u32, 9u32);
            assert!(!api_field_offset(b"Actor".as_ptr(), 5, 3832, b"currentState".as_ptr(), 12, &mut offset, &mut size));
            assert_eq!((offset, size), (9, 9), "nothing written");
            assert!(!api_field_offset(std::ptr::null(), 0, 3832, b"x".as_ptr(), 1, &mut offset, &mut size));
        }
    }
}
