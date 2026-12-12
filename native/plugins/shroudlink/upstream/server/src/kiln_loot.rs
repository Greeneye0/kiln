// SPDX-License-Identifier: MIT
//! kiln: Kiln's own (not upstream's). Better loot for mods (HostApi v9 `set_loot_boost`) in Kiln's build: upstream's
//! two post-hooks (loot.rs) at the same functions, with every place they read or write taken from Kiln's sigdb for
//! the running build instead of compiled in. `shroudlink/loot_gen_init` builds the generator state of every loot roll
//! (containers, bodies, destruction loot, pickup spawners); its hook multiplies the state's rarity weights
//! (`shroudlink/loot.gen.weights`, one f32 per `keen::ItemRarity` value). `shroudlink/loot_slot` rolls one slot; its
//! hook lifts the slot's u16 level (`shroudlink/loot.slot.level`). kiln.loot (kiln_loot.h) cannot do this: it has no
//! rarity weights, taps only the container path and edits the level before the draw, not after it.

use std::mem::size_of;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};

use chestsort_common::log;
use retour::GenericDetour;

use crate::hooks;
use crate::kiln_svc::{self, Types};

type InitFn = unsafe extern "system" fn(out: *mut u8, gen: *mut u8, system: usize, defaults: usize, request: usize) -> *mut u8;
type SlotFn = unsafe extern "system" fn(slot: *mut u8, item: *const u32, gen: *mut u8, rarity: *mut u8);

/// The rarity multipliers a mod passes (`set_loot_boost`'s `rarity[5]`).
// kiln-game-value: not a game value: shroudlink's SDK (HostApi v9 takes five multipliers); install refuses a build whose kiln.types keen::ItemRarity has another number of values
const API_RARITIES: usize = 5;
/// The game's rarities, one weight each in the generator state (kiln.types).
const ITEM_RARITY: &str = "keen::ItemRarity";
/// Slot rolls logged after each boost change (shroudlink's own budget, as upstream).
const MAX_LOGGED: u64 = 40;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Boost {
    /// the level a roll has at least
    pub min_level: f32,
    /// levels added on top
    pub add_levels: f32,
    /// multipliers of the rarity weights (common … legendary)
    pub rarity: [f32; API_RARITIES],
}

/// Where the hooks read and write on this game build, from Kiln's sigdb.
#[derive(Clone, Copy, Debug, PartialEq)]
struct Layout {
    /// the generator state's first rarity weight (f32, one per rarity)
    weights: usize,
    /// a rolled slot's level (u16)
    slot_level: usize,
    /// a rolled slot's count (u16, log only)
    slot_count: usize,
    /// a rolled slot's rarity (u8, log only)
    slot_rarity: usize,
    /// the generator state's level (f32, log only; Kiln's own capture, so optional)
    gen_level: Option<usize>,
}

static LAYOUT: OnceLock<Layout> = OnceLock::new();
static INIT: OnceLock<GenericDetour<InitFn>> = OnceLock::new();
static SLOT: OnceLock<GenericDetour<SlotFn>> = OnceLock::new();
/// slot rolls still logged after the last boost change (to see what a boost does)
static LOG_BUDGET: AtomicU64 = AtomicU64::new(MAX_LOGGED);
static BOOST: Mutex<Option<Boost>> = Mutex::new(None);
/// rolls changed so far
static BOOSTED: AtomicU64 = AtomicU64::new(0);

pub fn install() -> Result<(), String> {
    let rarities = rarity_count(kiln_svc::types())?;
    let layout = layout_from(kiln_svc::constant, rarities)?;
    let _ = LAYOUT.set(layout);
    log!("loot: generator weights at +{:#x} ({rarities} rarities), slot level at +{:#x}", layout.weights, layout.slot_level);
    unsafe {
        let target = std::mem::transmute::<usize, InitFn>(hooks::address("loot_gen_init")?);
        let detour = GenericDetour::<InitFn>::new(target, init_hook).map_err(|e| e.to_string())?;
        INIT.get_or_init(|| detour).enable().map_err(|e| e.to_string())?;
        let target = std::mem::transmute::<usize, SlotFn>(hooks::address("loot_slot")?);
        let detour = GenericDetour::<SlotFn>::new(target, slot_hook).map_err(|e| e.to_string())?;
        SLOT.get_or_init(|| detour).enable().map_err(|e| e.to_string())?;
    }
    Ok(())
}

/// How many rarities the running build has: `keen::ItemRarity`'s values, which must be 0, 1, 2 … (the weights are
/// stored in that order).
fn rarity_count(types: Option<Types>) -> Result<usize, String> {
    let types = types.ok_or("kiln.types is not available")?;
    let values = types.enum_values(ITEM_RARITY).ok_or_else(|| format!("kiln.types has no {ITEM_RARITY} on this game build"))?;
    if values.iter().enumerate().any(|(i, &(_, v))| v != i as i64) {
        return Err(format!("{ITEM_RARITY}'s values are not 0, 1, 2 … on this game build: {values:?}"));
    }
    Ok(values.len())
}

/// The hooks' layout from sigdb's constants, for a build with `rarities` rarities. Off with the reason when a constant
/// is missing, the rarity count is not the API's, or the weights are not one f32 per rarity in a row.
fn layout_from(constant: impl Fn(&str) -> Result<i64, String>, rarities: usize) -> Result<Layout, String> {
    let offset = |name: &str| constant(name).and_then(|v| usize::try_from(v).map_err(|_| format!("Kiln's sigdb {name} = {v} is no offset")));
    if rarities != API_RARITIES {
        return Err(format!("{ITEM_RARITY} has {rarities} values on this game build; set_loot_boost takes {API_RARITIES} rarity multipliers"));
    }
    let weights = offset("shroudlink/loot.gen.weights")?;
    let last = offset("shroudlink/loot.gen.weights_last")?;
    if weights.checked_add((rarities - 1) * size_of::<f32>()) != Some(last) {
        return Err(format!("the generator's rarity weights are not {rarities} f32 in a row on this game build (first +{weights:#x}, last +{last:#x})"));
    }
    Ok(Layout {
        weights,
        slot_level: offset("shroudlink/loot.slot.level")?,
        slot_count: offset("shroudlink/loot.slot.count")?,
        slot_rarity: offset("shroudlink/loot.slot.rarity")?,
        gen_level: offset("content/loot.level.base").ok(),
    })
}

/// Multiplies the generator state's rarity weights.
unsafe fn scale_weights(gen: *mut u8, layout: &Layout, boost: &Boost) {
    let weights = gen.add(layout.weights).cast::<f32>();
    for (i, m) in boost.rarity.iter().enumerate() {
        let w = weights.add(i);
        w.write_unaligned(w.read_unaligned() * m);
    }
}

/// Lifts a rolled slot's level: at least `min_level`, then `add_levels` on top, within u16. The rolled and the new level.
unsafe fn lift_level(slot: *mut u8, layout: &Layout, boost: &Boost) -> (u16, u16) {
    let level = slot.add(layout.slot_level).cast::<u16>();
    let rolled = level.read_unaligned();
    let lifted = ((rolled as f32).max(boost.min_level) + boost.add_levels).clamp(0.0, u16::MAX as f32) as u16;
    level.write_unaligned(lifted);
    (rolled, lifted)
}

fn take_log_slot(budget: &AtomicU64) -> bool {
    // Concurrent loot rolls must not decrement zero and wrap the log budget to u64::MAX.
    let mut left = budget.load(Ordering::Relaxed);
    while left != 0 {
        match budget.compare_exchange_weak(left, left - 1, Ordering::Relaxed, Ordering::Relaxed) {
            Ok(_) => return true,
            Err(now) => left = now,
        }
    }
    false
}

fn current() -> Option<Boost> {
    *BOOST.lock().unwrap_or_else(|e| e.into_inner())
}

unsafe extern "system" fn init_hook(out: *mut u8, gen: *mut u8, system: usize, defaults: usize, request: usize) -> *mut u8 {
    let r = INIT.get().unwrap().call(out, gen, system, defaults, request);
    // the level is lifted per slot (slot_hook); here only the rarity weights
    if let (Some(b), Some(layout), false) = (current(), LAYOUT.get(), gen.is_null()) {
        scale_weights(gen, layout, &b);
        BOOSTED.fetch_add(1, Ordering::Relaxed);
    }
    r
}

unsafe extern "system" fn slot_hook(slot: *mut u8, item: *const u32, gen: *mut u8, rarity: *mut u8) {
    SLOT.get().unwrap().call(slot, item, gen, rarity);
    let (Some(b), Some(layout)) = (current(), LAYOUT.get()) else { return };
    if slot.is_null() {
        return;
    }
    let (rolled, lifted) = lift_level(slot, layout, &b);
    if take_log_slot(&LOG_BUDGET) {
        let generator = match layout.gen_level {
            Some(at) if !gen.is_null() => format!(" (generator level {})", gen.add(at).cast::<f32>().read_unaligned()),
            _ => String::new(),
        };
        log!(
            "loot: slot item {} x{} rarity {} level {rolled} -> {lifted}{generator}",
            slot.cast::<u32>().read_unaligned(),
            slot.add(layout.slot_count).cast::<u16>().read_unaligned(),
            *slot.add(layout.slot_rarity),
        );
    }
}

/// Sets the boost every following roll gets (None: the game's own loot).
pub fn set(boost: Option<Boost>) {
    let mut current = BOOST.lock().unwrap_or_else(|e| e.into_inner());
    if *current != boost {
        log!("loot: boost {boost:?} ({} roll(s) boosted so far)", BOOSTED.load(Ordering::Relaxed));
        *current = boost;
        LOG_BUDGET.store(MAX_LOGGED, Ordering::Relaxed);
    }
}

pub fn boosted() -> u64 {
    BOOSTED.load(Ordering::Relaxed)
}

/// Where the hooks work on this build, for the self-test (None before `install`).
pub fn layout_text() -> Option<String> {
    LAYOUT.get().map(|l| format!("weights +{:#x} x{API_RARITIES}, slot level +{:#x}", l.weights, l.slot_level))
}

pub unsafe extern "C" fn api_set_loot_boost(min_level: f64, add_levels: f64, rarity: *const f64) -> bool {
    if !min_level.is_finite() || !add_levels.is_finite() || !hooks::available(hooks::Feature::Loot) {
        return false;
    }
    let mut weights = [1f32; API_RARITIES];
    if !rarity.is_null() {
        for (i, w) in weights.iter_mut().enumerate() {
            let m = *rarity.add(i);
            *w = if m.is_finite() { m.clamp(0.0, 100.0) as f32 } else { 1.0 };
        }
    }
    let (min_level, add_levels) = (min_level.clamp(0.0, 255.0) as f32, add_levels.clamp(-255.0, 255.0) as f32);
    let none = min_level == 0.0 && add_levels == 0.0 && weights == [1.0; API_RARITIES];
    set((!none).then_some(Boost { min_level, add_levels, rarity: weights }));
    true
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::kiln_svc::fake::{install, ty};
    use crate::kiln_svc::kind;

    /// Test offsets, deliberately not any build's: the hooks use whatever sigdb captured.
    fn constants(name: &str) -> Result<i64, String> {
        match name {
            "shroudlink/loot.gen.weights" => Ok(40),
            "shroudlink/loot.gen.weights_last" => Ok(56),
            "shroudlink/loot.slot.level" => Ok(10),
            "shroudlink/loot.slot.count" => Ok(4),
            "shroudlink/loot.slot.rarity" => Ok(6),
            _ => Err(format!("Kiln's sigdb has no {name} on this game build (not found)")),
        }
    }

    fn rarities(values: &[(&'static str, i64)]) -> Result<usize, String> {
        let mut rarity = ty(ITEM_RARITY, 1, kind::ENUM);
        rarity.values = values.to_vec();
        rarity_count(Some(install(vec![rarity])))
    }

    const FIVE: [(&str, i64); 5] = [("Common", 0), ("Uncommon", 1), ("Rare", 2), ("Epic", 3), ("Legendary", 4)];

    #[test]
    fn the_layout_comes_from_sigdb_and_kiln_types_or_the_feature_is_off() {
        assert_eq!(rarities(&FIVE), Ok(5));
        let layout = layout_from(constants, 5).unwrap();
        assert_eq!(layout, Layout { weights: 40, slot_level: 10, slot_count: 4, slot_rarity: 6, gen_level: None });
        // the log's generator level is Kiln's own capture when it has it
        let with_level = |n: &str| if n == "content/loot.level.base" { Ok(24) } else { constants(n) };
        assert_eq!(layout_from(with_level, 5).unwrap().gen_level, Some(24));
        // a missing constant names itself
        for name in ["shroudlink/loot.gen.weights", "shroudlink/loot.gen.weights_last", "shroudlink/loot.slot.level", "shroudlink/loot.slot.count", "shroudlink/loot.slot.rarity"] {
            let why = layout_from(|n: &str| if n == name { Err(format!("Kiln's sigdb has no {n}")) } else { constants(n) }, 5).unwrap_err();
            assert!(why.contains(name), "{why}");
        }
        // weights not one f32 per rarity in a row, or a negative offset
        assert!(layout_from(|n: &str| if n.ends_with("weights_last") { Ok(60) } else { constants(n) }, 5).unwrap_err().contains("not 5 f32 in a row"));
        assert!(layout_from(|n: &str| if n.ends_with("slot.level") { Ok(-2) } else { constants(n) }, 5).unwrap_err().contains("is no offset"));
        // another number of rarities than the API's: off, whatever the constants say
        for count in [4, 6] {
            assert!(layout_from(constants, count).unwrap_err().contains(&format!("has {count} values")));
        }
        assert_eq!(rarities(&FIVE[..4]), Ok(4));
        let six = [FIVE.as_slice(), &[("Mythic", 5)]].concat();
        assert_eq!(rarities(&six), Ok(6));
        assert!(rarities(&[("Common", 0), ("Rare", 2)]).unwrap_err().contains("not 0, 1, 2"));
        assert!(rarity_count(None).is_err());
        assert!(rarity_count(Some(install(vec![]))).unwrap_err().contains("has no keen::ItemRarity"));
    }

    #[test]
    fn invalid_loot_levels_are_refused_and_the_log_budget_stops_at_zero() {
        for bad in [f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
            assert!(!unsafe { api_set_loot_boost(bad, 0.0, std::ptr::null()) });
            assert!(!unsafe { api_set_loot_boost(0.0, bad, std::ptr::null()) });
        }
        let budget = AtomicU64::new(1);
        assert!(take_log_slot(&budget));
        assert!(!take_log_slot(&budget));
        assert_eq!(budget.load(Ordering::Relaxed), 0);
    }

    #[test]
    fn the_hooks_scale_weights_and_lift_levels_where_the_layout_says() {
        let layout = layout_from(constants, 5).unwrap();
        let boost = Boost { min_level: 20.0, add_levels: 3.0, rarity: [0.5, 1.0, 2.0, 3.0, 4.0] };
        let mut gen = vec![0u8; 64];
        for (i, w) in [10f32, 8.0, 4.0, 2.0, 1.0].iter().enumerate() {
            gen[40 + 4 * i..44 + 4 * i].copy_from_slice(&w.to_le_bytes());
        }
        gen[60..64].copy_from_slice(&7f32.to_le_bytes());
        unsafe { scale_weights(gen.as_mut_ptr(), &layout, &boost) };
        let read = |at: usize| f32::from_le_bytes(gen[at..at + 4].try_into().unwrap());
        assert_eq!((0..5).map(|i| read(40 + 4 * i)).collect::<Vec<_>>(), vec![5.0, 8.0, 8.0, 6.0, 4.0]);
        assert_eq!(read(60), 7.0, "nothing past the last weight");

        let mut slot = vec![0u8; 16];
        let mut lift = |rolled: u16, boost: Boost| {
            slot[10..12].copy_from_slice(&rolled.to_le_bytes());
            let r = unsafe { lift_level(slot.as_mut_ptr(), &layout, &boost) };
            assert_eq!(u16::from_le_bytes([slot[10], slot[11]]), r.1);
            r.1
        };
        assert_eq!(lift(5, boost), 23, "floored to 20, then +3");
        assert_eq!(lift(30, boost), 33, "above the floor: +3");
        assert_eq!(lift(2, Boost { min_level: 0.0, add_levels: -255.0, ..boost }), 0, "never below 0");
        assert_eq!(lift(u16::MAX - 1, Boost { min_level: 0.0, add_levels: 255.0, ..boost }), u16::MAX, "never past u16");
        assert!(slot[..10].iter().chain(&slot[12..]).all(|&b| b == 0), "only the level written");
    }
}
