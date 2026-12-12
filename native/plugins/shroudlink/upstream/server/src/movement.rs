//! Movement abilities for mods (HostApi v10 `set_movement`): extra updrafts per glide.
//! The server simulates every player's movement too (`FUN_1400c8c40`, the same glider
//! system as the client's), and its copy decides: an updraft only the client's prediction
//! gives back never lifts, and the server's state then overwrites the client's. So the core
//! runs the shared rule (`chestsort_common::movement`: the updraft flag, CanJump and the
//! updraft's action opportunity) on each granted player right before every glider run; the
//! addon runs the same rule on its prediction. Verified in game on 2026-11-03.
//!
//! A component stores only its dynamic part per entity: the player's `Locomotion` is a
//! 456-byte `DynamicLocomotion` (the 632-byte `Locomotion` type is shared config), so the
//! server has no component named `DynamicLocomotion`. `research/scripts/assets.py` shows
//! a type's layout; the stored size is what `components::of` reports.

use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{LazyLock, Mutex, OnceLock};

use chestsort_common::log;
use chestsort_common::movement::{recharge_runs, updraft_rule, FLAGS, INPUT_JUMP, LOCOMOTION_SIZE, MAX_EXTRA_UPDRAFTS, RUNS_PER_SECOND, USED_MASK, USED_SHIFT};
use retour::GenericDetour;

use crate::game::{Ctx, EntityRecord};
use crate::{components, events, fields, hooks, world_ctx};

type GliderFn = unsafe extern "system" fn(system: u64) -> u64;

/// `qualifiedHash` of `keen::ecs::Locomotion`, `PlayerInput` and `Actor` (and their
/// `keen::ds::ecs` twins; the descriptor table holds one of each).
const LOCOMOTION_HASHES: [u32; 2] = [0x410d_b2d6, 0xfb3c_fd91];
const INPUT_HASHES: [u32; 2] = [0xfb4f_945a, 0xd072_c9f3];
const ACTOR_HASHES: [u32; 2] = [0x009e_8b34, 0xbcc1_2ca9];
/// `Actor` begins with the `BaseActor` fields the rule uses
const ACTOR_SIZE: usize = 3832;
/// `PlayerInput.fromClient.digitalInput` (u64), from the reflection table: build 27094742
/// moved it from +0x3b0 to +0x3b8
const DIGITAL_INPUT: &str = "fromClient.digitalInput";

static GLIDER: OnceLock<GenericDetour<GliderFn>> = OnceLock::new();
/// extra updrafts per player entity
static GRANTS: LazyLock<Mutex<HashMap<u32, u32>>> = LazyLock::new(|| Mutex::new(HashMap::new()));
/// glider-system runs per recharged updraft, per player entity
static RECHARGE: LazyLock<Mutex<HashMap<u32, u32>>> = LazyLock::new(|| Mutex::new(HashMap::new()));
static ANY: AtomicBool = AtomicBool::new(false);
/// glider-system runs and when counting started, for measuring the server's tick
/// (`RUNS_PER_SECOND`; logged a few times)
static RATE: Mutex<Option<(std::time::Instant, u64, u32)>> = Mutex::new(None);
/// players whose components were found or missed (logged once each)
static SEEN: Mutex<Vec<(u32, bool)>> = Mutex::new(Vec::new());

fn once(entity: u32, found: bool, text: impl FnOnce() -> String) {
    let mut seen = SEEN.lock().unwrap();
    if !seen.contains(&(entity, found)) {
        seen.push((entity, found));
        log!("movement: player {entity}: {}", text());
    }
}

pub fn install() -> Result<(), String> {
    unsafe {
        let target = std::mem::transmute::<usize, GliderFn>(hooks::address("glider")?);
        let detour = GenericDetour::<GliderFn>::new(target, glider_hook).map_err(|e| e.to_string())?;
        GLIDER.get_or_init(|| detour).enable().map_err(|e| e.to_string())?;
    }
    Ok(())
}

unsafe fn component(ctx: *mut Ctx, record: &EntityRecord, hashes: &[u32], size: usize) -> Option<*mut u8> {
    hashes.iter().find_map(|&h| components::of(ctx, record, h)).filter(|&(_, s)| s as usize == size).map(|(a, _)| a)
}

/// The player's held digital input bits (`PlayerInput`), located by the reflection table.
unsafe fn digital_input(ctx: *mut Ctx, record: &EntityRecord) -> Option<*const u64> {
    let (input, stored) = INPUT_HASHES.iter().find_map(|&h| components::of(ctx, record, h))?;
    let field = fields::layout("PlayerInput", stored as usize)?.fields.get(DIGITAL_INPUT)?;
    (field.size == 8 && field.offset + 8 <= stored as usize).then(|| input.add(field.offset) as *const u64)
}

unsafe extern "system" fn glider_hook(system: u64) -> u64 {
    if ANY.load(Ordering::Relaxed) {
        let grants: Vec<(u32, u32)> = GRANTS.lock().unwrap().iter().map(|(&e, &u)| (e, u)).collect();
        let recharge = RECHARGE.lock().unwrap().clone();
        world_ctx::with(|ctx| {
            let game = events::game();
            for (entity, extra) in grants {
                let Some(record) = game.entity_record(ctx, entity) else { continue };
                let found = (
                    component(ctx, &record, &LOCOMOTION_HASHES, LOCOMOTION_SIZE),
                    digital_input(ctx, &record),
                    component(ctx, &record, &ACTOR_HASHES, ACTOR_SIZE),
                );
                let (Some(locomotion), Some(input), Some(actor)) = found else {
                    once(entity, false, || format!("no Locomotion, PlayerInput or Actor component ({found:?})"));
                    continue;
                };
                once(entity, true, || format!("locomotion at {:#x}, input at {:#x}, actor at {:#x}", locomotion as usize, input as usize, actor as usize));
                let held = *input & (1u64 << INPUT_JUMP) != 0;
                let used = |l: *mut u8| (*(l.add(FLAGS) as *const u16) & USED_MASK) >> USED_SHIFT;
                let before = used(locomotion);
                updraft_rule(locomotion, actor, Some(held), extra, recharge.get(&entity).copied().unwrap_or(0));
                let after = used(locomotion);
                // an extra updraft given (up) or recharged (down, while gliding); a landing
                // resets the count and is not news
                if after > before || (after + 1 == before && after > 0) || (after == 0 && before == 1) {
                    log!("movement: player {entity}: extra updrafts used {before} -> {after} of {extra}");
                }
            }
        });
    }
    measure_rate();
    GLIDER.get().unwrap().call(system)
}

/// Logs the server's glider-system runs per second three times (recharge intervals are
/// counted in runs at `RUNS_PER_SECOND`).
fn measure_rate() {
    let mut rate = RATE.lock().unwrap();
    match *rate {
        None => *rate = Some((std::time::Instant::now(), 0, 0)),
        Some((_, _, 3)) => {}
        Some((at, runs, logs)) if at.elapsed().as_secs() >= 20 => {
            log!("movement: the server's glider system runs {:.1} times per second (the rule assumes {RUNS_PER_SECOND})", runs as f64 / at.elapsed().as_secs_f64());
            *rate = Some((std::time::Instant::now(), 0, logs + 1));
        }
        Some((at, runs, logs)) => *rate = Some((at, runs + 1, logs)),
    }
}

/// HostApi v10: extra air jumps (not applied yet) and extra updrafts per glide for a player;
/// zeros remove the grant. False if the server cannot (the feature "movement").
pub unsafe extern "C" fn api_set_movement(player: u32, extra_jumps: u32, extra_updrafts: u32) -> bool {
    if !hooks::available(hooks::Feature::Movement) {
        return false;
    }
    let updrafts = extra_updrafts.min(MAX_EXTRA_UPDRAFTS);
    let mut grants = GRANTS.lock().unwrap();
    let before = if updrafts == 0 { grants.remove(&player) } else { grants.insert(player, updrafts) };
    if before != (updrafts > 0).then_some(updrafts) {
        log!("movement: player {player} gets {updrafts} extra updraft(s) ({extra_jumps} extra jump(s) asked, not applied yet)");
    }
    ANY.store(!grants.is_empty(), Ordering::Relaxed);
    true
}

/// HostApi v12: a used extra updraft comes back every `seconds` while the player glides.
pub unsafe extern "C" fn api_set_updraft_recharge(player: u32, seconds: f32) -> bool {
    if !hooks::available(hooks::Feature::Movement) {
        return false;
    }
    let runs = recharge_runs(seconds);
    let mut all = RECHARGE.lock().unwrap();
    let before = if runs == 0 { all.remove(&player) } else { all.insert(player, runs) };
    if before != (runs > 0).then_some(runs) {
        log!("movement: player {player}: an extra updraft comes back every {seconds} s ({runs} runs) while gliding");
    }
    true
}
