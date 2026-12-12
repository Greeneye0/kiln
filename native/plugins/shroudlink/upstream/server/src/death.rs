//! Death guards for mods (HostApi v13 `set_death_guard`): a one-shot save from death.
//!
//! The game decides death in one system (`FUN_14008a5a0`, build 27094742): for every entity
//! with `Health` it reads the `Health` slot, and below 1 (unless the actor's
//! `currentState` has Spawning, bit 12) it sets Dead (bit 7) in `currentState` and raises
//! `EntityDiedEvent`. There is no "cannot die" flag. So the core runs right before that
//! system: a guarded entity below 1 health that is not Dead yet gets its health set to a
//! share of its maximum and its guard used up; the system then finds it alive, and nothing
//! of the game's is skipped.

use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{LazyLock, Mutex, OnceLock};

use chestsort_common::log;
use retour::GenericDetour;
use shroudlink_sdk::attr;

use crate::{attributes, fields, hooks};

type SystemFn = unsafe extern "system" fn(system: u64) -> u64;

/// `actor::StateFlag::Dead` in `Actor.currentState`
const DEAD: u64 = 1 << 7;

static DEATH: OnceLock<GenericDetour<SystemFn>> = OnceLock::new();
/// armed guards: entity -> share of its maximum health it comes back with
static GUARDS: LazyLock<Mutex<HashMap<u32, f32>>> = LazyLock::new(|| Mutex::new(HashMap::new()));
static ANY: AtomicBool = AtomicBool::new(false);

pub fn install() -> Result<(), String> {
    unsafe {
        let target = std::mem::transmute::<usize, SystemFn>(hooks::address("death_system")?);
        let detour = GenericDetour::<SystemFn>::new(target, death_hook).map_err(|e| e.to_string())?;
        DEATH.get_or_init(|| detour).enable().map_err(|e| e.to_string())?;
    }
    Ok(())
}

fn dead(entity: u32) -> bool {
    let mut state = [0u8; 8];
    fields::read(entity, "Actor", "currentState", &mut state) == 8 && u64::from_le_bytes(state) & DEAD != 0
}

unsafe extern "system" fn death_hook(system: u64) -> u64 {
    if ANY.load(Ordering::Relaxed) {
        let guards: Vec<(u32, f32)> = GUARDS.lock().unwrap().iter().map(|(&e, &h)| (e, h)).collect();
        for (entity, share) in guards {
            let Some(health) = attributes::get(entity, attr::HEALTH) else { continue };
            if health >= 1.0 || dead(entity) {
                continue;
            }
            let max = attributes::get(entity, attr::HEALTH_MAX).unwrap_or(1.0);
            let back = (max * share as f64).round().max(1.0);
            match attributes::set(entity, attr::HEALTH, back) {
                Ok(()) => {
                    let mut all = GUARDS.lock().unwrap();
                    all.remove(&entity);
                    ANY.store(!all.is_empty(), Ordering::Relaxed);
                    log!("death: entity {entity} saved from death with {back} of {max} health");
                }
                Err(e) => log!("death: entity {entity} could not be saved: {e}"),
            }
        }
    }
    DEATH.get().unwrap().call(system)
}

/// HostApi v13: arms (`health` > 0, a share of the maximum health, at most 1) or removes
/// (0) a one-shot death guard. False if the server cannot (the feature "death").
pub unsafe extern "C" fn api_set_death_guard(entity: u32, health: f32) -> bool {
    if !hooks::available(hooks::Feature::Death) {
        return false;
    }
    let mut all = GUARDS.lock().unwrap();
    if health > 0.0 && health.is_finite() {
        all.insert(entity, health.min(1.0));
    } else {
        all.remove(&entity);
    }
    ANY.store(!all.is_empty(), Ordering::Relaxed);
    true
}

/// HostApi v13: the armed guard's health share, 0 when none is armed (never, or used up).
pub unsafe extern "C" fn api_death_guard(entity: u32) -> f32 {
    GUARDS.lock().unwrap().get(&entity).copied().unwrap_or(0.0)
}
