// SPDX-License-Identifier: MIT
//! kiln: Kiln's own (not upstream's). HostApi v9 attributes in Kiln's build, with upstream's answers (`attributes.rs`).
//! Values and slot facts (group root, slot, value type, the group's component) come from kiln.attributes, Kiln's index
//! of the game's attribute resource checked against its registry. Writes go through the game's own functions, each of
//! which re-runs the group's formulas: the u32 and float setters (sigdb `shroudlink/attr_set_u32`,
//! `shroudlink/attr_set_f32`, upstream's signatures) and, for s32 groups, the game's add-to-attribute (sigdb
//! `combat/AttrAdd`, with the difference to the current value; kiln.gate.functions lets a plugin call only its
//! advanced-tier functions, and AttrAdd is service-tier, so it is called at its sigdb address like the setters). The registry they
//! take is the server world's `impact::AttributeRegistry` singleton, the component kiln.world's. No layout, value-type
//! hash or recompute template is compiled in, and no detour sits on the game's lookup.
//!
//! Kiln's services answer on the server world's tick thread only: a call from another thread is logged once and
//! answered as with the feature off. Only Level and Experience are saved with a character: never written for players.

use std::ffi::c_void;
use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::{Mutex, OnceLock};

use chestsort_common::log;
use chestsort_common::scan::Module;
use shroudlink_sdk::attr;

use crate::hooks::{self, Feature};
use crate::kiln::{Fp, KilnServiceHeader, KILN_ERR_NOT_FOUND, KILN_OK};
use crate::kiln_svc::{self, result_text, KILN_ERR_INVALID_ARGUMENT};
use crate::{events, world_ctx};

// kiln-game-value: not a game value: kiln_attributes.h KILN_ATTRIBUTE_* (Kiln's ABI)
const KIND_S32: u8 = 0;
const KIND_U32: u8 = 1;
const KIND_F32: u8 = 2;

/// The roots of the groups a character save keeps (Level, Experience): a root's id is its own attribute's.
const SAVED: [u32; 2] = [attr::LEVEL, attr::EXPERIENCE];
const SAVED_TEXT: &str = "a player's Level and Experience are saved with the character: not written";
const OFF_THREAD: &str = "not on the server world's tick thread, where Kiln's attribute services answer";
/// Unknown attribute ids logged (each once), as upstream logged each unknown slot once.
const MAX_UNKNOWN_LOGGED: usize = 64;

/// kiln_attributes.h KilnAttributeRead
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
#[allow(dead_code)] // Kiln's ABI: every field, read or not
struct KilnAttributeRead {
    size: u32,
    id: u32,
    root: u32,
    slot: u16,
    kind: u8,
    reserved: u8,
    bits: u32,
    component: u32,
    value: f64,
}

/// kiln_attributes.h KilnAttributesStatus
#[repr(C)]
#[allow(dead_code)]
struct KilnAttributesStatus {
    size: u32,
    ready: u8,
    reserved: [u8; 3],
    groups: u32,
    attributes: u32,
    detail: [u8; 160],
}

/// kiln_attributes.h KilnAttributesApi v1
#[repr(C)]
struct KilnAttributesApi {
    header: KilnServiceHeader,
    status: Option<unsafe extern "C" fn(*mut KilnAttributesStatus) -> i32>,
    read: Option<unsafe extern "C" fn(u32, u32, *mut KilnAttributeRead) -> i32>,
    #[allow(dead_code)] // the table's size only
    read_many: Fp,
}

/// kiln_world.h KilnWorldApi: the table up to `component` (register_program .. component_hash before it).
#[repr(C)]
struct KilnWorldApi {
    header: KilnServiceHeader,
    #[allow(dead_code)] // only its size matters
    before: [Fp; 13],
    component: Option<unsafe extern "C" fn(u32, u32, *mut u32) -> *const c_void>,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Kind {
    U32,
    S32,
    F32,
}

/// Where a slot lives, from kiln.attributes.
#[derive(Clone, Copy, Debug)]
pub struct Slot {
    pub root: u32,
    /// `qualifiedHash` of the group's component
    pub component: u32,
    pub kind: Kind,
    /// the slot in the group's component (upstream's field; Kiln's build writes through the game's functions)
    #[allow(dead_code)]
    pub index: u16,
}

/// FUN_140197fa0 / FUN_140111ef0 (comp, registry, value, attrId): the store, then the group's typed recompute.
type SetU32Fn = unsafe extern "system" fn(*mut u8, *mut u8, u32, u32);
type SetF32Fn = unsafe extern "system" fn(*mut u8, *mut u8, f32, u32);
/// `combat/AttrAdd(component, registry, delta, id)`: adds to an s32 slot and re-runs its group's formulas
type AddFn = unsafe extern "system" fn(*mut u8, *mut u8, i32, u32);

/// What `get` and `set` ask outside the service tables (host tests replace it).
#[derive(Clone, Copy)]
struct Host {
    on_tick: fn() -> bool,
    registry: fn() -> Option<usize>,
    is_player: fn(u32) -> Option<bool>,
}

struct Fns {
    attributes: &'static KilnAttributesApi,
    world: &'static KilnWorldApi,
    set_u32: SetU32Fn,
    set_f32: SetF32Fn,
    add: AddFn,
    host: Host,
}
unsafe impl Send for Fns {}
unsafe impl Sync for Fns {}

static FNS: OnceLock<Fns> = OnceLock::new();
/// Things logged once: 1 off the tick thread, 2 kiln.attributes refused a read, 4 no registry.
static SAID: AtomicU8 = AtomicU8::new(0);
static UNKNOWN: Mutex<Vec<u32>> = Mutex::new(Vec::new());

fn say_once(bit: u8, text: impl FnOnce() -> String) {
    if SAID.fetch_or(bit, Ordering::Relaxed) & bit == 0 {
        log!("attributes: {}", text());
    }
}

const LIVE: Host = Host { on_tick: kiln_svc::on_tick_thread, registry: live_registry, is_player: live_is_player };

fn live_registry() -> Option<usize> {
    kiln_svc::singleton(kiln_svc::server_world(), "impact::AttributeRegistry")
}

fn live_is_player(entity: u32) -> Option<bool> {
    world_ctx::with(|ctx| unsafe { events::game().is_player(ctx, entity) })
}

/// Needs Kiln's attribute and world services, `combat/AttrAdd` and the hook points `attr_lookup` (checked against Kiln's own
/// combat/AttrFind), `attr_set_u32` and `attr_set_f32`; telling players apart needs the inventory and world_context
/// features.
pub fn install(module: &Module) -> Result<(), String> {
    for feature in [Feature::Inventory, Feature::WorldContext] {
        if !hooks::available(feature) {
            return Err(format!("needs the {} feature (to tell players apart)", feature.name()));
        }
    }
    let lookup = hooks::address("attr_lookup")?;
    let find = crate::kiln::symbol("combat/AttrFind")?;
    if find != lookup {
        return Err(format!("shroudlink/attr_lookup (+{:#x}) is not combat/AttrFind (+{:#x})", module.rva(lookup), module.rva(find)));
    }
    let (u32_at, f32_at) = (hooks::address("attr_set_u32")?, hooks::address("attr_set_f32")?);
    let attributes = kiln_svc::service::<KilnAttributesApi>("kiln.attributes", 1)
        .filter(|t| t.status.is_some() && t.read.is_some())
        .ok_or("no kiln.attributes v1 here (Kiln 0.2.0-dev.32.37 or later, kiln-combat with combat.health on)")?;
    let world = kiln_svc::service::<KilnWorldApi>("kiln.world", 1)
        .filter(|t| t.component.is_some())
        .ok_or("no kiln.world with its component lookup here")?;
    let add_at = crate::kiln::symbol("combat/AttrAdd")?;
    let fns = Fns {
        attributes,
        world,
        set_u32: unsafe { std::mem::transmute::<usize, SetU32Fn>(u32_at) },
        set_f32: unsafe { std::mem::transmute::<usize, SetF32Fn>(f32_at) },
        add: unsafe { std::mem::transmute::<usize, AddFn>(add_at) },
        host: LIVE,
    };
    FNS.set(fns).map_err(|_| "attributes are installed already".to_string())?;
    let status = status().map_or_else(|| "status unknown".to_string(), |(ready, detail)| if ready { "ready".into() } else { format!("not ready yet: {detail}") });
    log!(
        "attributes: read through kiln.attributes ({status}); u32/f32 setters at +{:#x}/+{:#x}, s32 through combat/AttrAdd at +{:#x}",
        module.rva(u32_at),
        module.rva(f32_at),
        module.rva(add_at)
    );
    Ok(())
}

/// kiln.attributes' status (any thread): ready, and why not.
fn status() -> Option<(bool, String)> {
    status_of(FNS.get()?.attributes)
}

fn status_of(attributes: &KilnAttributesApi) -> Option<(bool, String)> {
    let f = attributes.status?;
    let mut s: KilnAttributesStatus = unsafe { std::mem::zeroed() };
    s.size = std::mem::size_of::<KilnAttributesStatus>() as u32;
    if unsafe { f(&mut s) } != KILN_OK {
        return None;
    }
    let end = s.detail.iter().position(|&b| b == 0).unwrap_or(s.detail.len());
    Some((s.ready != 0, String::from_utf8_lossy(&s.detail[..end]).into_owned()))
}

fn off_thread(fns: &Fns) -> bool {
    if (fns.host.on_tick)() {
        return false;
    }
    say_once(1, || format!("called off the server world's tick thread (thread {:?}): answered as with the feature off", std::thread::current().id()));
    true
}

/// One attribute of an entity from kiln.attributes, on the tick thread.
fn read(fns: &Fns, entity: u32, id: u32) -> Result<(Slot, KilnAttributeRead), String> {
    let f = fns.attributes.read.ok_or("attributes are off")?;
    let mut r = KilnAttributeRead { size: std::mem::size_of::<KilnAttributeRead>() as u32, ..Default::default() };
    match unsafe { f(entity, id, &mut r) } {
        KILN_OK => {}
        KILN_ERR_INVALID_ARGUMENT => {
            let mut unknown = UNKNOWN.lock().unwrap_or_else(|e| e.into_inner());
            if !unknown.contains(&id) && unknown.len() < MAX_UNKNOWN_LOGGED {
                unknown.push(id);
                log!("attributes: no slot {id:#010x}");
            }
            return Err(format!("unknown attribute {id:#010x}"));
        }
        KILN_ERR_NOT_FOUND => return Err(format!("entity {entity} has no attribute {id:#010x}")),
        rc => {
            let why = match status_of(fns.attributes) {
                Some((false, detail)) => format!("{}: {detail}", result_text(rc)),
                _ => result_text(rc).to_string(),
            };
            say_once(2, || format!("kiln.attributes cannot read here ({why}; tick thread: {})", (fns.host.on_tick)()));
            return Err(format!("kiln.attributes cannot read here ({why})"));
        }
    }
    let kind = match r.kind {
        KIND_U32 => Kind::U32,
        KIND_S32 => Kind::S32,
        KIND_F32 => Kind::F32,
        other => return Err(format!("attribute {id:#010x} has a value type Kiln does not know ({other})")),
    };
    Ok((Slot { root: r.root, component: r.component, kind, index: r.slot }, r))
}

/// Where an entity's slot with this id lives (kiln.attributes places a slot through an entity that carries its group);
/// None for an unknown id, an entity without the group, or off the tick thread.
pub fn slot(entity: u32, id: u32) -> Option<Slot> {
    let fns = FNS.get()?;
    if off_thread(fns) {
        return None;
    }
    read(fns, entity, id).ok().map(|(slot, _)| slot)
}

/// An entity's attribute slot (`shroudlink_sdk::attr`), None if it has none.
pub fn get(entity: u32, id: u32) -> Option<f64> {
    get_in(FNS.get()?, entity, id)
}

fn get_in(fns: &Fns, entity: u32, id: u32) -> Option<f64> {
    if off_thread(fns) {
        return None;
    }
    read(fns, entity, id).ok().map(|(_, r)| r.value)
}

/// Writes an entity's attribute slot (rounded and clamped to its type) through the game's own write, which recomputes
/// the slots that depend on it. On the server world's tick thread.
pub fn set(entity: u32, id: u32, value: f64) -> Result<(), String> {
    set_in(FNS.get().ok_or("attributes are off")?, entity, id, value)
}

fn set_in(fns: &Fns, entity: u32, id: u32, value: f64) -> Result<(), String> {
    if !value.is_finite() {
        return Err(format!("value {value}"));
    }
    // is_player builds a game context too. Check the calling thread before even that lookup.
    if off_thread(fns) {
        return Err(OFF_THREAD.to_string());
    }
    let mut player = None;
    let mut refuse = |root: u32| -> Result<(), String> {
        if !SAVED.contains(&root) {
            return Ok(());
        }
        match *player.get_or_insert_with(|| (fns.host.is_player)(entity)) {
            Some(false) => Ok(()),
            Some(true) => Err(SAVED_TEXT.to_string()),
            None => Err("the world has not loaded yet".to_string()),
        }
    };
    // before the read: a player whose group cannot be read here is still refused with the reason
    refuse(id)?;
    let (slot, current) = read(fns, entity, id)?;
    refuse(slot.root)?;
    if slot.kind == Kind::F32 && !(value as f32).is_finite() {
        return Err(format!("value {value} exceeds the float slot's range"));
    }
    let Some(registry) = (fns.host.registry)() else {
        say_once(4, || "no impact::AttributeRegistry in the server world (is Kiln's singletons feature off?)".into());
        return Err("no impact::AttributeRegistry in the server world".to_string());
    };
    let component = fns.world.component.ok_or("attributes are off")?;
    let mut size = 0u32;
    let comp = unsafe { component(entity, slot.component, &mut size) } as *mut u8;
    if comp.is_null() {
        return Err(format!("entity {entity} has no attribute {id:#010x}"));
    }
    let registry = registry as *mut u8;
    unsafe {
        match slot.kind {
            Kind::U32 => (fns.set_u32)(comp, registry, value.round().clamp(0.0, u32::MAX as f64) as u32, id),
            Kind::F32 => (fns.set_f32)(comp, registry, value as f32, id),
            Kind::S32 => {
                let want = value.round().clamp(i32::MIN as f64, i32::MAX as f64) as i32;
                // the game's add wraps the same way (`add [slot], delta`)
                let delta = want.wrapping_sub(current.bits as i32);
                (fns.add)(comp, registry, delta, id);
            }
        }
    }
    Ok(())
}

pub unsafe extern "C" fn api_attribute(entity: u32, id: u32, out: *mut f64) -> bool {
    match get(entity, id) {
        Some(v) if !out.is_null() => {
            *out = v;
            true
        }
        _ => false,
    }
}

pub unsafe extern "C" fn api_set_attribute(entity: u32, id: u32, value: f64) -> bool {
    match set(entity, id, value) {
        Ok(()) => true,
        Err(e) => {
            // off the tick thread is logged once (`off_thread`), not at every call
            if e != OFF_THREAD {
                log!("attributes: set {id:#010x} of {entity} to {value}: {e}");
            }
            false
        }
    }
}

/// For the self-test: is the registry known and kiln.attributes ready (on the tick thread).
pub fn registry_known() -> bool {
    FNS.get().is_some_and(|f| !off_thread(f) && (f.host.registry)().is_some()) && status().is_some_and(|s| s.0)
}

/// For the self-test: why the registry or kiln.attributes cannot answer.
pub fn registry_problem() -> String {
    match (FNS.get(), status()) {
        (None, _) => "attributes are off".into(),
        (Some(f), _) if !(f.host.on_tick)() => OFF_THREAD.into(),
        (Some(f), _) if (f.host.registry)().is_none() => "no impact::AttributeRegistry in the server world".into(),
        (_, Some((false, detail))) => format!("kiln.attributes not ready: {detail}"),
        (_, None) => "kiln.attributes has no status".into(),
        _ => "ready".into(),
    }
}

/// For the self-test: whether the calling thread is the one Kiln's attribute services answer on.
pub fn on_tick_thread() -> bool {
    FNS.get().is_some_and(|f| (f.host.on_tick)())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    #[test]
    fn mirrors_match_kiln_s_c_layouts() {
        // kiln-game-value: not a game value: kiln_attributes.h, kiln_world.h sizes (Kiln's ABI)
        assert_eq!(std::mem::size_of::<KilnAttributeRead>(), 32);
        assert_eq!(std::mem::offset_of!(KilnAttributeRead, value), 24);
        assert_eq!(std::mem::offset_of!(KilnWorldApi, component), 8 + 13 * 8);
    }

    const NPC: u32 = 7;
    const PLAYER: u32 = 9;
    const COMP: u32 = 0xc0c0_0001;

    thread_local! {
        static SLOTS: RefCell<Vec<(u32, u32, KilnAttributeRead)>> = const { RefCell::new(Vec::new()) };
        static CALLS: RefCell<Vec<String>> = const { RefCell::new(Vec::new()) };
        static TICK: RefCell<bool> = const { RefCell::new(true) };
        static GROUP: RefCell<[u8; 64]> = const { RefCell::new([0; 64]) };
    }

    fn calls() -> Vec<String> {
        CALLS.with(|c| std::mem::take(&mut *c.borrow_mut()))
    }
    fn note(s: String) {
        CALLS.with(|c| c.borrow_mut().push(s));
    }
    fn comp() -> usize {
        GROUP.with(|g| g.borrow_mut().as_mut_ptr() as usize)
    }

    unsafe extern "C" fn read(entity: u32, id: u32, out: *mut KilnAttributeRead) -> i32 {
        note(format!("read {entity} {id:#x}"));
        if (*out).size != 32 {
            return KILN_ERR_INVALID_ARGUMENT;
        }
        SLOTS.with(|s| match s.borrow().iter().find(|x| x.1 == id) {
            None => KILN_ERR_INVALID_ARGUMENT,
            Some(x) if x.0 != entity => KILN_ERR_NOT_FOUND,
            Some(x) => {
                *out = x.2;
                KILN_OK
            }
        })
    }
    unsafe extern "C" fn component(entity: u32, hash: u32, size: *mut u32) -> *const c_void {
        *size = 64;
        if entity == NPC && hash == COMP { comp() as *const c_void } else { std::ptr::null() }
    }
    unsafe extern "system" fn add(comp: *mut u8, registry: *mut u8, delta: i32, id: u32) {
        note(format!("add {:#x} {:#x} {delta} {id:#x}", comp as usize, registry as usize));
    }
    unsafe extern "system" fn set_u32(comp: *mut u8, registry: *mut u8, value: u32, id: u32) {
        note(format!("u32 {:#x} {:#x} {value} {id:#x}", comp as usize, registry as usize));
    }
    unsafe extern "system" fn set_f32(comp: *mut u8, registry: *mut u8, value: f32, id: u32) {
        note(format!("f32 {:#x} {:#x} {value} {id:#x}", comp as usize, registry as usize));
    }

    fn fns() -> &'static Fns {
        let attributes = Box::leak(Box::new(KilnAttributesApi { header: KilnServiceHeader { size: 32, version: 1 }, status: None, read: Some(read), read_many: std::ptr::null() }));
        let world = Box::leak(Box::new(KilnWorldApi { header: KilnServiceHeader { size: 120, version: 4 }, before: [std::ptr::null(); 13], component: Some(component) }));
        let host = Host { on_tick: || TICK.with(|t| *t.borrow()), registry: || Some(0x5eed), is_player: |e| Some(e == PLAYER) };
        Box::leak(Box::new(Fns { attributes, world, set_u32, set_f32, add, host }))
    }

    fn slot(entity: u32, id: u32, root: u32, kind: u8, bits: u32) {
        let value = match kind {
            KIND_S32 => bits as i32 as f64,
            KIND_F32 => f32::from_bits(bits) as f64,
            _ => bits as f64,
        };
        let r = KilnAttributeRead { size: 32, id, root, slot: 3, kind, reserved: 0, bits, component: COMP, value };
        SLOTS.with(|s| s.borrow_mut().push((entity, id, r)));
    }

    #[test]
    fn writes_go_through_the_game_s_own_typed_writes() {
        let f = fns();
        slot(NPC, attr::LEVEL, attr::LEVEL, KIND_U32, 12);
        slot(NPC, attr::HEALTH_MAX_ADDER, 0x1111, KIND_S32, (-20i32) as u32);
        slot(NPC, attr::MOVEMENT_MOD, 0x2222, KIND_F32, 50f32.to_bits());
        let c = comp();
        assert_eq!(get_in(f, NPC, attr::LEVEL), Some(12.0));
        assert_eq!(get_in(f, NPC, attr::HEALTH_MAX_ADDER), Some(-20.0));
        calls();
        assert_eq!(set_in(f, NPC, attr::LEVEL, 30.6), Ok(()));
        assert_eq!(calls(), vec![format!("read {NPC} {:#x}", attr::LEVEL), format!("u32 {c:#x} 0x5eed 31 {:#x}", attr::LEVEL)], "an NPC's Level: the u32 setter");
        assert_eq!(set_in(f, NPC, attr::LEVEL, -4.0), Ok(()));
        assert!(calls()[1].starts_with(&format!("u32 {c:#x} 0x5eed 0 ")), "clamped to the type");
        // s32: the game's add with the difference to the current value
        assert_eq!(set_in(f, NPC, attr::HEALTH_MAX_ADDER, 80.0), Ok(()));
        assert_eq!(calls()[1], format!("add {c:#x} 0x5eed 100 {:#x}", attr::HEALTH_MAX_ADDER));
        assert_eq!(set_in(f, NPC, attr::MOVEMENT_MOD, 150.0), Ok(()));
        assert_eq!(calls()[1], format!("f32 {c:#x} 0x5eed 150 {:#x}", attr::MOVEMENT_MOD));
        assert!(set_in(f, NPC, attr::LEVEL, f64::NAN).is_err());
        assert!(calls().is_empty(), "nothing read or written for a value that is no number");
    }

    #[test]
    fn a_player_s_level_and_experience_are_never_written() {
        let f = fns();
        slot(PLAYER, attr::LEVEL_MAX, attr::LEVEL, KIND_U32, 25);
        assert_eq!(set_in(f, PLAYER, attr::LEVEL, 1.0), Err(SAVED_TEXT.to_string()));
        assert!(calls().is_empty(), "refused before any read: the self-test's fake player carries no Level");
        assert_eq!(set_in(f, PLAYER, attr::LEVEL_MAX, 99.0), Err(SAVED_TEXT.to_string()), "a slot of the Level group");
        assert_eq!(calls(), vec![format!("read {PLAYER} {:#x}", attr::LEVEL_MAX)]);
        // the player's group is not in the fake world: no component, nothing written
        TICK.with(|t| *t.borrow_mut() = false);
        assert_eq!(set_in(f, PLAYER, attr::EXPERIENCE, 1.0), Err(OFF_THREAD.to_string()), "refused off the tick thread too");
    }

    #[test]
    fn off_the_tick_thread_kiln_s_services_are_never_called() {
        let f = fns();
        slot(NPC, attr::LEVEL, attr::LEVEL, KIND_U32, 12);
        TICK.with(|t| *t.borrow_mut() = false);
        assert_eq!(get_in(f, NPC, attr::LEVEL), None);
        assert_eq!(set_in(f, NPC, attr::LEVEL, 3.0), Err(OFF_THREAD.to_string()));
        assert!(calls().is_empty());
    }

    #[test]
    fn saved_attribute_calls_off_tick_never_enter_the_game_context() {
        let f = fns();
        let host = Host { is_player: |_| panic!("entered world context on a worker"), ..f.host };
        let guarded = Fns { host, attributes: f.attributes, world: f.world, set_u32: f.set_u32, set_f32: f.set_f32, add: f.add };
        TICK.with(|t| *t.borrow_mut() = false);
        assert_eq!(set_in(&guarded, PLAYER, attr::LEVEL, 1.0), Err(OFF_THREAD.to_string()));
        assert!(calls().is_empty());
    }

    #[test]
    fn finite_doubles_that_overflow_float_slots_are_refused() {
        let f = fns();
        slot(NPC, attr::MOVEMENT_MOD, 0x2222, KIND_F32, 50f32.to_bits());
        for value in [f64::MAX, -f64::MAX] {
            assert!(set_in(f, NPC, attr::MOVEMENT_MOD, value).is_err());
            assert!(calls().iter().all(|c| c.starts_with("read ")), "nothing written");
        }
    }

    #[test]
    fn unknown_ids_and_entities_without_the_group_are_refused() {
        let f = fns();
        slot(NPC, attr::LEVEL, attr::LEVEL, KIND_U32, 12);
        slot(NPC, attr::HEALTH, 0x3333, 0xff, 5);
        assert!(set_in(f, NPC, 0x0bad_0bad, 1.0).is_err_and(|e| e.contains("unknown attribute")));
        assert!(set_in(f, 3, attr::LEVEL, 1.0).is_err_and(|e| e.contains("has no attribute")));
        assert!(set_in(f, NPC, attr::HEALTH, 1.0).is_err_and(|e| e.contains("value type")));
        assert_eq!(get_in(f, 3, attr::LEVEL), None);
        assert!(calls().iter().all(|c| c.starts_with("read ")), "nothing written");
    }

    #[test]
    fn without_install_the_mod_api_answers_as_with_the_feature_off() {
        unsafe {
            let mut value = 7.0;
            assert!(!api_attribute(1, 2, &mut value));
            assert_eq!(value, 7.0, "nothing written");
            assert!(!api_set_attribute(1, 2, 3.0));
        }
        assert!(!registry_known());
    }
}
