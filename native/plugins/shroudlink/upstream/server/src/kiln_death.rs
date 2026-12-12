// SPDX-License-Identifier: MIT
//! kiln: Kiln's own (not upstream's). Death guards for mods (HostApi v13 `set_death_guard`, `death_guard`) in Kiln's
//! build, without a hook of shroudlink's own: upstream (death.rs) detours the game's death program and puts a guarded
//! entity's health back before it runs. Here kiln.decisions' native death guard, asked inside that same program
//! (`combat/DeathProgram`) for every entity of the server world at health 0 or less, skips a guarded entity's death in
//! that step, and the next Pre writes its share of the maximum health through kiln.combat. So a saved entity sits at
//! health 0 or less (not dead) for one step, and clients are sent that 0 for it.
//!
//! A guard is eligible while the last Pre saw its entity not Dead (`actor::StateFlag::Dead` in `Actor.currentState`,
//! the bit from kiln.types; upstream's test): a blow can land after the death program in a step (a fall does), so a
//! dying entity may already be at 0 at the Pre before its death is decided. A corpse carries Dead, so it is never
//! revived, and a respawned player is guarded again; an entity without an Actor must be alive (health 1 or more). A
//! newly armed guard protects from the next Pre on; a removed one at once. Kiln's guard is set while any
//! guard is armed and removed when none is (while one is set, kiln.decisions waits for the world's jobs every step).

use std::collections::BTreeMap;
use std::ffi::c_void;
use std::mem::size_of;
#[cfg(test)]
use std::mem::offset_of;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicUsize, Ordering};
use std::sync::{Mutex, MutexGuard, OnceLock};

use chestsort_common::log;

use crate::hooks;
use crate::kiln::{owner, Fp, KilnServiceHeader, KILN_ERR_NOT_FOUND, KILN_ERR_UNAVAILABLE, KILN_OK};
use crate::kiln_svc::{self, result_text, KilnTickInfo, KILN_TICK_PRE};

// kiln-game-value: not a game value: kiln_decisions.h (Kiln's ABI)
const KILN_DECISION_DEATH: u32 = 1;
const KILN_DEATH_GUARD_PASS: u32 = 0;
const KILN_DEATH_GUARD_SKIP: u32 = 1;

/// Guards that can be eligible at once (shroudlink's own table size; upstream had no limit, Ascension arms players).
const MAX_ELIGIBLE: usize = 1024;

/// kiln_decisions.h KilnDeathGuardFn
type GuardFn = unsafe extern "C" fn(world_epoch: u64, entity: u32, health: i32) -> u32;

/// kiln_decisions.h KilnDecisionsApiV1, the prefix through `set_death_guard` (appended: check `header.size`).
#[repr(C)]
struct KilnDecisionsApi {
    header: KilnServiceHeader,
    supported_kinds: Option<unsafe extern "C" fn() -> u64>,
    #[allow(dead_code)] // only its size matters: attach .. window_end
    _between: [Fp; 15],
    set_death_guard: Option<unsafe extern "C" fn(u64, Option<GuardFn>) -> i32>,
}

/// kiln_combat.h KilnHealth
#[repr(C)]
#[derive(Default)]
#[allow(dead_code)] // the C layout: kiln.combat fills it
struct KilnHealth {
    size: u32,
    current: i32,
    max: i32,
    dead: u8,
    has_actor: u8,
    invulnerable: u8,
    reserved: u8,
}

/// kiln_combat.h KilnCombatApi, the required prefix through `set_health`.
#[repr(C)]
struct KilnCombatApi {
    header: KilnServiceHeader,
    health: Option<unsafe extern "C" fn(u32, *mut KilnHealth) -> i32>,
    set_health: Option<unsafe extern "C" fn(u32, i32, *mut i32) -> i32>,
}

type SetHealthBy = unsafe extern "C" fn(u64, u32, i32, *mut i32) -> i32;

#[repr(C)]
struct KilnCombatByOwner {
    prefix: KilnCombatApi,
    #[allow(dead_code)] // only its size matters: heal .. hold_filter
    _between: [Fp; 13],
    set_health_by: Option<SetHealthBy>,
}

/// What the guards need of Kiln (host tests stand in for it).
trait Kiln {
    /// current and maximum health; None when kiln.combat has none for the entity (tick thread)
    fn health(&self, entity: u32) -> Option<(i32, i32)>;
    /// writes current health: the value applied, or Kiln's result (tick thread)
    fn set_health(&self, entity: u32, value: i32) -> Result<i32, i32>;
    /// sets (true) or removes this plugin's guard in kiln.decisions (any thread)
    fn guard(&self, on: bool) -> Result<(), i32>;
    /// the Actor's Dead flag; None without an Actor (tick thread)
    fn dead(&self, entity: u32) -> Option<bool>;
}

/// The two service tables, checked in `install`.
struct Services {
    decisions: &'static KilnDecisionsApi,
    combat: &'static KilnCombatApi,
    /// kiln.combat has `set_health_by` (0.2.0-dev.32): the write is journaled under the plugin's owner
    by_owner: Option<SetHealthBy>,
    /// `keen::actor::StateFlag::Dead`, a bit of `Actor.currentState` (kiln.types)
    dead_bit: u32,
}
// the tables are Kiln's, immutable and valid for the process
unsafe impl Send for Services {}
unsafe impl Sync for Services {}

impl Kiln for Services {
    fn health(&self, entity: u32) -> Option<(i32, i32)> {
        let mut h = KilnHealth { size: size_of::<KilnHealth>() as u32, ..Default::default() };
        let health = self.combat.health?;
        (unsafe { health(entity, &mut h) } == KILN_OK).then_some((h.current, h.max))
    }

    fn set_health(&self, entity: u32, value: i32) -> Result<i32, i32> {
        let mut applied = 0i32;
        let rc = unsafe {
            match (self.by_owner, self.combat.set_health) {
                (Some(f), _) => f(owner(), entity, value, &mut applied),
                (_, Some(f)) => f(entity, value, &mut applied),
                _ => KILN_ERR_UNAVAILABLE,
            }
        };
        if rc == KILN_OK { Ok(applied) } else { Err(rc) }
    }

    fn guard(&self, on: bool) -> Result<(), i32> {
        let Some(set) = self.decisions.set_death_guard else { return Err(KILN_ERR_UNAVAILABLE) };
        match unsafe { set(owner(), on.then_some(guard_fn as GuardFn)) } {
            KILN_OK => Ok(()),
            // removing a guard Kiln already dropped (the owner was revoked)
            KILN_ERR_NOT_FOUND if !on => Ok(()),
            rc => Err(rc),
        }
    }

    fn dead(&self, entity: u32) -> Option<bool> {
        let mut state = [0u8; 8];
        let n = crate::fields::read(entity, "Actor", "currentState", &mut state);
        (n > 0 && n <= state.len()).then(|| u64::from_le_bytes(state) >> self.dead_bit & 1 != 0)
    }
}

struct Guards {
    /// armed guards: entity -> share of its maximum health it comes back with
    armed: BTreeMap<u32, f32>,
    /// whether this plugin's guard is set in kiln.decisions
    native: bool,
}

struct State {
    guards: Mutex<Guards>,
    /// whether any guard is armed (the Pre's quick way out)
    any: AtomicBool,
    /// the entities the guard skips: armed and alive at the last Pre (0: none). Written in Pre and on removal, read by
    /// the death program (no world job runs in Pre).
    eligible: [AtomicU32; MAX_ELIGIBLE],
    /// set by the guard when it skipped `eligible[i]`'s death; taken in the next Pre
    hit: [AtomicBool; MAX_ELIGIBLE],
    len: AtomicUsize,
    /// the guard's questions so far (any entity), and the first entity asked about (for the log)
    asked: AtomicU32,
    first_asked: AtomicU32,
    /// what the last Pre logged: armed << 32 | eligible (u64::MAX: nothing yet)
    told: std::sync::atomic::AtomicU64,
}

impl State {
    const fn new() -> Self {
        State {
            guards: Mutex::new(Guards { armed: BTreeMap::new(), native: false }),
            any: AtomicBool::new(false),
            eligible: [const { AtomicU32::new(0) }; MAX_ELIGIBLE],
            hit: [const { AtomicBool::new(false) }; MAX_ELIGIBLE],
            len: AtomicUsize::new(0),
            asked: AtomicU32::new(0),
            first_asked: AtomicU32::new(0),
            told: std::sync::atomic::AtomicU64::new(u64::MAX),
        }
    }

    fn lock(&self) -> MutexGuard<'_, Guards> {
        self.guards.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Arms (`share` > 0, at most 1) or removes (0) `entity`'s guard. An error when kiln.decisions refuses the guard.
    fn set(&self, kiln: &dyn Kiln, entity: u32, share: f32) -> Result<bool, String> {
        let mut g = self.lock();
        if share > 0.0 && share.is_finite() {
            // Never report a guard as armed if the native callback has no slot for it.
            // Updates and removals of existing guards still work when the table is full.
            if entity == 0 || (g.armed.len() >= MAX_ELIGIBLE && !g.armed.contains_key(&entity)) {
                return Ok(false);
            }
            if !g.native {
                kiln.guard(true).map_err(|rc| format!("kiln.decisions refused shroudlink's death guard ({})", result_text(rc)))?;
                g.native = true;
            }
            g.armed.insert(entity, share.min(1.0));
        } else {
            g.armed.remove(&entity);
            self.forget(entity);
            self.release(&mut g, kiln);
        }
        self.any.store(!g.armed.is_empty(), Ordering::Release);
        Ok(true)
    }

    /// The armed guard's share, 0 when none is armed (never, removed or used up).
    fn share(&self, entity: u32) -> f32 {
        self.lock().armed.get(&entity).copied().unwrap_or(0.0)
    }

    /// `entity` is no longer skipped from now on.
    fn forget(&self, entity: u32) {
        for slot in &self.eligible {
            let _ = slot.compare_exchange(entity, 0, Ordering::AcqRel, Ordering::Relaxed);
        }
    }

    /// Removes Kiln's guard when no guard is armed.
    fn release(&self, g: &mut Guards, kiln: &dyn Kiln) {
        if g.armed.is_empty() && g.native {
            match kiln.guard(false) {
                Ok(()) => g.native = false,
                Err(rc) => log!("death: kiln.decisions kept shroudlink's death guard ({})", result_text(rc)),
            }
        }
    }

    /// The death program's question for an entity at health 0 or less (its thread, inside the simulation): skip its
    /// death in this step when it is eligible. No lock, no allocation.
    fn guard(&self, entity: u32) -> u32 {
        if entity == 0 {
            return KILN_DEATH_GUARD_PASS;
        }
        if self.asked.fetch_add(1, Ordering::AcqRel) == 0 {
            self.first_asked.store(entity, Ordering::Release);
        }
        let n = self.len.load(Ordering::Acquire).min(MAX_ELIGIBLE);
        for (slot, hit) in self.eligible.iter().zip(&self.hit).take(n) {
            if slot.load(Ordering::Acquire) == entity {
                hit.store(true, Ordering::Release);
                return KILN_DEATH_GUARD_SKIP;
            }
        }
        KILN_DEATH_GUARD_PASS
    }

    /// Pre (tick thread): saves the entities whose death the guard skipped, then decides who is eligible until the next
    /// Pre.
    fn pre(&self, kiln: &dyn Kiln) {
        let n = self.len.load(Ordering::Acquire).min(MAX_ELIGIBLE);
        if n == 0 && !self.any.load(Ordering::Acquire) {
            return;
        }
        let mut g = self.lock();
        // a failed write leaves the entity at 0: it is not skipped again, so it dies instead of staying in limbo
        let mut failed = Vec::new();
        for (slot, hit) in self.eligible.iter().zip(&self.hit).take(n) {
            if !hit.swap(false, Ordering::AcqRel) {
                continue;
            }
            let entity = slot.load(Ordering::Acquire);
            let Some(&share) = g.armed.get(&entity) else { continue }; // removed since (0 included)
            match kiln.health(entity) {
                // healed by something else in between: alive, the guard stays
                Some((current, _)) if current >= 1 => {}
                Some((_, max)) => {
                    let back = (max as f64 * share as f64).round().max(1.0) as i32;
                    match kiln.set_health(entity, back) {
                        Ok(applied) if applied > 0 => {
                            g.armed.remove(&entity);
                            log!("death: entity {entity} saved from death with {applied} of {max} health");
                        }
                        Ok(applied) => {
                            failed.push(entity);
                            log!("death: entity {entity} could not be saved (health stayed at {applied})");
                        }
                        Err(rc) => {
                            failed.push(entity);
                            log!("death: entity {entity} could not be saved ({})", result_text(rc));
                        }
                    }
                }
                None => {
                    failed.push(entity);
                    log!("death: entity {entity} could not be saved (kiln.combat has no health for it)");
                }
            }
        }
        let mut count = 0;
        let mut left_out = Vec::new();
        for &entity in g.armed.keys() {
            if count == MAX_ELIGIBLE {
                break;
            }
            let health = kiln.health(entity);
            let living = match (health, kiln.dead(entity)) {
                (None, _) => false,
                (Some(_), Some(dead)) => !dead,
                (Some((current, _)), None) => current >= 1,
            };
            if entity != 0 && !failed.contains(&entity) && living {
                self.eligible[count].store(entity, Ordering::Release);
                count += 1;
            } else if left_out.len() < 4 {
                left_out.push((entity, health));
            }
        }
        let now = (g.armed.len() as u64) << 32 | count as u64;
        if self.told.swap(now, Ordering::AcqRel) != now {
            let asked = self.asked.load(Ordering::Acquire);
            let first = if asked == 0 { String::new() } else { format!(", first about entity {}", self.first_asked.load(Ordering::Acquire)) };
            let out: Vec<String> = left_out.iter().map(|(e, h)| match h {
                Some((current, max)) => format!("{e} at {current}/{max} (dead {:?})", kiln.dead(*e)),
                None => format!("{e} without health in kiln.combat"),
            }).collect();
            let out = if out.is_empty() { String::new() } else { format!("; not eligible: {}", out.join(", ")) };
            log!("death: {} guard(s) armed, {count} eligible; kiln.decisions asked {asked} time(s){first}{out}", g.armed.len());
        }
        for slot in &self.eligible[count..n.max(count)] {
            slot.store(0, Ordering::Release);
        }
        self.len.store(count, Ordering::Release);
        self.release(&mut g, kiln);
        self.any.store(!g.armed.is_empty(), Ordering::Release);
    }
}

static STATE: State = State::new();
static SERVICES: OnceLock<Services> = OnceLock::new();

unsafe extern "C" fn guard_fn(_world_epoch: u64, entity: u32, _health: i32) -> u32 {
    STATE.guard(entity)
}

unsafe extern "C" fn pre(_info: *const KilnTickInfo, _user: *mut c_void) {
    if let Some(s) = SERVICES.get() {
        STATE.pre(s);
    }
}

/// Needs kiln.decisions with the native guard (and a death producer on this build) and kiln.combat's health; Kiln's
/// death hook goes in with the first armed guard, not here (Kiln hooks nothing while nobody listens).
pub fn install() -> Result<(), String> {
    if let Some(why) = hooks::problem(hooks::Feature::WorldContext) {
        return Err(format!("reading Actor.currentState needs the world_context feature: {why}"));
    }
    let decisions = kiln_svc::service::<KilnDecisionsApi>("kiln.decisions", 1)
        .filter(|d| d.set_death_guard.is_some())
        .ok_or("kiln.decisions has no native death guard (not here, or older than 0.2.0-dev.29)")?;
    let kinds = decisions.supported_kinds.map_or(0, |f| unsafe { f() });
    if kinds & (1 << KILN_DECISION_DEATH) == 0 {
        return Err("kiln.decisions has no death producer on this game build (its events.death is off)".into());
    }
    let combat = kiln_svc::service::<KilnCombatApi>("kiln.combat", 1)
        .filter(|c| c.health.is_some() && c.set_health.is_some())
        .ok_or("kiln.combat has no health functions")?;
    let by_owner = kiln_svc::service::<KilnCombatByOwner>("kiln.combat", 1).and_then(|c| c.set_health_by);
    let dead_bit = kiln_svc::types()
        .and_then(|t| t.enum_value("keen::actor::StateFlag", "Dead"))
        .and_then(|v| u32::try_from(v).ok().filter(|&b| b < 64))
        .ok_or("kiln.types has no keen::actor::StateFlag Dead (to tell a corpse from the dying)")?;
    let _ = SERVICES.set(Services { decisions, combat, by_owner, dead_bit });
    kiln_svc::subscribe_tick(KILN_TICK_PRE, pre, std::ptr::null_mut())?;
    Ok(())
}

/// HostApi v13: arms (`health` > 0, a share of the maximum health, at most 1) or removes (0) a one-shot death guard.
/// False if the server cannot (the feature "death").
pub unsafe extern "C" fn api_set_death_guard(entity: u32, health: f32) -> bool {
    if !hooks::available(hooks::Feature::Death) {
        return false;
    }
    let Some(services) = SERVICES.get() else { return false };
    match STATE.set(services, entity, health) {
        Ok(armed_or_removed) => armed_or_removed,
        Err(why) => {
            hooks::disable(hooks::Feature::Death, why);
            false
        }
    }
}

/// HostApi v13: the armed guard's health share, 0 when none is armed (never, or used up).
pub unsafe extern "C" fn api_death_guard(entity: u32) -> f32 {
    STATE.share(entity)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::{Cell, RefCell};
    use std::collections::BTreeSet;

    #[test]
    fn the_tables_mirror_kiln_s_headers() {
        // kiln-game-value: not a game value: kiln_decisions.h / kiln_combat.h layouts (Kiln's ABI, their static_asserts)
        assert_eq!((offset_of!(KilnDecisionsApi, supported_kinds), offset_of!(KilnDecisionsApi, set_death_guard)), (8, 136));
        // kiln-game-value: not a game value: kiln_combat.h KilnCombatApi (Kiln's ABI; attribute_add_by is at 152)
        assert_eq!((offset_of!(KilnCombatApi, health), offset_of!(KilnCombatApi, set_health), offset_of!(KilnCombatByOwner, set_health_by)), (8, 16, 128));
        // kiln-game-value: not a game value: kiln_combat.h KilnHealth (Kiln's ABI)
        assert_eq!((size_of::<KilnHealth>(), offset_of!(KilnHealth, current), offset_of!(KilnHealth, max), offset_of!(KilnHealth, dead)), (16, 4, 8, 12));
    }

    /// kiln.combat and kiln.decisions as far as the guards see them.
    #[derive(Default)]
    struct Fake {
        health: RefCell<BTreeMap<u32, (i32, i32)>>,
        refuse_writes: RefCell<BTreeSet<u32>>,
        refuse_guard: Cell<bool>,
        native: Cell<bool>,
        guard_calls: Cell<u32>,
        /// entities with an Actor: whether it is Dead (others have none)
        actors: RefCell<BTreeMap<u32, bool>>,
    }

    impl Fake {
        fn hp(&self, entity: u32, current: i32, max: i32) {
            self.health.borrow_mut().insert(entity, (current, max));
        }
        fn current(&self, entity: u32) -> i32 {
            self.health.borrow()[&entity].0
        }
    }

    impl Kiln for Fake {
        fn health(&self, entity: u32) -> Option<(i32, i32)> {
            self.health.borrow().get(&entity).copied()
        }
        fn set_health(&self, entity: u32, value: i32) -> Result<i32, i32> {
            if self.refuse_writes.borrow().contains(&entity) {
                return Err(KILN_ERR_UNAVAILABLE);
            }
            let mut all = self.health.borrow_mut();
            let h = all.get_mut(&entity).ok_or(KILN_ERR_NOT_FOUND)?;
            h.0 = value.clamp(0, h.1);
            Ok(h.0)
        }
        fn guard(&self, on: bool) -> Result<(), i32> {
            self.guard_calls.set(self.guard_calls.get() + 1);
            if on && self.refuse_guard.get() {
                return Err(KILN_ERR_UNAVAILABLE);
            }
            self.native.set(on);
            Ok(())
        }
        fn dead(&self, entity: u32) -> Option<bool> {
            self.actors.borrow().get(&entity).copied()
        }
    }

    /// The death program's visit: health at 0 or less asks the guard; a pass would mark it dead (here: nothing).
    fn dies(state: &State, kiln: &Fake, entity: u32) -> bool {
        if let Some(h) = kiln.health.borrow_mut().get_mut(&entity) {
            h.0 = 0;
        }
        state.guard(entity) == KILN_DEATH_GUARD_PASS
    }

    #[test]
    fn a_guard_saves_once_with_its_share_and_then_is_used_up() {
        let (state, kiln) = (State::new(), Fake::default());
        kiln.hp(7, 80, 200);
        assert_eq!(kiln.guard_calls.get(), 0, "Kiln's guard is set lazily");
        state.set(&kiln, 7, 0.3).unwrap();
        assert!(kiln.native.get(), "set at the first armed guard");
        assert_eq!(state.share(7), 0.3);
        assert!(dies(&state, &kiln, 7), "armed, but not eligible before the next Pre");
        kiln.hp(7, 80, 200);
        state.pre(&kiln);
        assert!(!dies(&state, &kiln, 7), "eligible: its death is skipped");
        assert_eq!(state.share(7), 0.3, "still armed until the Pre writes its health");
        state.pre(&kiln);
        assert_eq!(kiln.current(7), 60, "round(200 * 0.3)");
        assert_eq!(state.share(7), 0.0, "used up");
        assert!(!kiln.native.get(), "Kiln's guard removed with the last armed guard");
        assert!(dies(&state, &kiln, 7), "a used guard saves no more");
        // the share of a tiny maximum still brings it back with 1
        kiln.hp(8, 3, 3);
        state.set(&kiln, 8, 0.1).unwrap();
        state.pre(&kiln);
        assert!(!dies(&state, &kiln, 8));
        state.pre(&kiln);
        assert_eq!(kiln.current(8), 1);
        // more than 1 is clamped to the whole maximum
        kiln.hp(9, 50, 120);
        state.set(&kiln, 9, 4.0).unwrap();
        assert_eq!(state.share(9), 1.0);
    }

    #[test]
    fn a_corpse_is_never_revived_and_a_respawned_entity_is_guarded_again() {
        let (state, kiln) = (State::new(), Fake::default());
        kiln.hp(5, 0, 100); // dead already
        state.set(&kiln, 5, 0.5).unwrap();
        state.pre(&kiln);
        assert!(dies(&state, &kiln, 5), "at 0 at the Pre: not eligible");
        state.pre(&kiln);
        assert_eq!(kiln.current(5), 0, "nothing written");
        assert_eq!(state.share(5), 0.5, "the guard waits for a life");
        kiln.hp(5, 100, 100); // respawned
        state.pre(&kiln);
        assert!(!dies(&state, &kiln, 5));
        state.pre(&kiln);
        assert_eq!(kiln.current(5), 50);
        assert!(dies(&state, &kiln, 6), "an entity without a guard dies");
    }

    #[test]
    fn an_actor_hit_after_the_death_check_is_still_saved_but_a_dead_one_is_not() {
        let (state, kiln) = (State::new(), Fake::default());
        kiln.hp(1, 100, 200);
        kiln.actors.borrow_mut().insert(1, false);
        state.set(&kiln, 1, 0.3).unwrap();
        state.pre(&kiln);
        // the fall's damage lands after this step's death check: the Pre sees 0, not Dead
        kiln.hp(1, 0, 200);
        state.pre(&kiln);
        assert!(!dies(&state, &kiln, 1), "dying, not dead: still eligible, its death is skipped");
        state.pre(&kiln);
        assert_eq!(kiln.current(1), 60);
        // a corpse with an Actor (Dead) is not revived, though its health says nothing more than 0
        kiln.hp(2, 0, 100);
        kiln.actors.borrow_mut().insert(2, true);
        state.set(&kiln, 2, 0.5).unwrap();
        state.pre(&kiln);
        assert!(dies(&state, &kiln, 2));
        state.pre(&kiln);
        assert_eq!(kiln.current(2), 0);
    }

    #[test]
    fn removal_takes_effect_at_once() {
        let (state, kiln) = (State::new(), Fake::default());
        kiln.hp(3, 10, 10);
        kiln.hp(4, 10, 10);
        state.set(&kiln, 3, 0.5).unwrap();
        state.set(&kiln, 4, 0.5).unwrap();
        state.pre(&kiln);
        state.set(&kiln, 3, 0.0).unwrap();
        assert_eq!(state.share(3), 0.0);
        assert!(kiln.native.get(), "4 is still armed");
        assert!(dies(&state, &kiln, 3), "removed before the next Pre: not skipped");
        // removed after the skip: the Pre writes nothing, and the entity dies at the next visit
        assert!(!dies(&state, &kiln, 4));
        state.set(&kiln, 4, f32::NAN).unwrap();
        assert!(!kiln.native.get());
        state.pre(&kiln);
        assert_eq!(kiln.current(4), 0);
        assert!(dies(&state, &kiln, 4));
    }

    #[test]
    fn a_failed_write_makes_the_entity_ineligible_instead_of_holding_it_in_limbo() {
        let (state, kiln) = (State::new(), Fake::default());
        kiln.hp(2, 40, 40);
        state.set(&kiln, 2, 0.5).unwrap();
        state.pre(&kiln);
        assert!(!dies(&state, &kiln, 2));
        kiln.refuse_writes.borrow_mut().insert(2);
        state.pre(&kiln);
        assert_eq!(kiln.current(2), 0);
        assert_eq!(state.share(2), 0.5, "not used: nothing was saved");
        assert!(dies(&state, &kiln, 2), "not skipped again: it dies");
        // an entity kiln.combat no longer knows is not skipped either
        kiln.hp(11, 40, 40);
        state.set(&kiln, 11, 0.5).unwrap();
        state.pre(&kiln);
        assert!(!dies(&state, &kiln, 11));
        kiln.health.borrow_mut().remove(&11);
        state.pre(&kiln);
        assert_eq!(state.guard(11), KILN_DEATH_GUARD_PASS);
    }

    #[test]
    fn guard_capacity_never_silently_displaces_an_armed_entity() {
        let (state, kiln) = (State::new(), Fake::default());
        assert_eq!(state.set(&kiln, 0, 0.5), Ok(false));
        assert!(!kiln.native.get());
        for id in 2..=MAX_ELIGIBLE as u32 + 1 {
            assert_eq!(state.set(&kiln, id, 0.5), Ok(true));
        }
        assert_eq!(state.set(&kiln, 1, 0.5), Ok(false));
        assert_eq!(state.share(1), 0.0);
        assert_eq!(state.set(&kiln, 2, 0.75), Ok(true));
        assert_eq!(state.share(2), 0.75);
        assert_eq!(state.set(&kiln, 2, 0.0), Ok(true));
        assert_eq!(state.set(&kiln, 1, 0.5), Ok(true));
        assert!(kiln.native.get());
    }

    #[test]
    fn zero_applied_health_is_not_a_successful_save() {
        let (state, kiln) = (State::new(), Fake::default());
        kiln.hp(2, 40, 40);
        state.set(&kiln, 2, 0.5).unwrap();
        state.pre(&kiln);
        assert!(!dies(&state, &kiln, 2));
        kiln.hp(2, 0, 0); // a zero maximum clamps even a successful set_health to zero
        state.pre(&kiln);
        assert_eq!(state.share(2), 0.5, "no save, so no cooldown");
        assert!(dies(&state, &kiln, 2), "do not hold the entity at zero");
    }

    #[test]
    fn a_refused_kiln_guard_arms_nothing() {
        let (state, kiln) = (State::new(), Fake::default());
        kiln.refuse_guard.set(true);
        kiln.hp(1, 10, 10);
        let why = state.set(&kiln, 1, 0.5).unwrap_err();
        assert!(why.contains("refused") && why.contains("unavailable"), "{why}");
        assert_eq!(state.share(1), 0.0);
        state.pre(&kiln);
        assert_eq!(state.guard(1), KILN_DEATH_GUARD_PASS);
        // removing what was never armed is fine and asks Kiln nothing
        let calls = kiln.guard_calls.get();
        state.set(&kiln, 1, 0.0).unwrap();
        assert_eq!(kiln.guard_calls.get(), calls);
        assert_eq!(state.guard(0), KILN_DEATH_GUARD_PASS, "entity 0 is never guarded");
    }
}
