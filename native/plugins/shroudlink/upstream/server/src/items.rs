//! Creating and destroying items for mods (HostApi v7), through the game's own inventory
//! functions, so slots, stack limits and the change log stay the game's:
//!
//! - `FUN_1401ac790(out, ctx, entity, slot, item, count, level?, rarity?, data?)` puts
//!   items into an entity's inventory (partial stacks first, then free slots), as the craft
//!   routine does with its outputs (`FUN_140194a30`); slot 0 lets it choose, the three
//!   optional values are `{ value, isSet }` and stay unset.
//! - `FUN_1401b3c00(out, ctx, slot, count, clear)` takes items out of a slot, as the slot
//!   transfer does with its source.
//!
//! Only plain stackable items: nothing with its own item entity (`HasPIDE`: durability,
//! level, perks), and never into or out of a player's inventory, except `pay`: a price
//! taken whole or not at all, never from the player's equipment or the item in hand.
//! Results are counted from the inventory before and after, not taken from the game's
//! return value.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::OnceLock;

use chestsort_common::log;

use crate::events;
use crate::game::{Ctx, SLOTS_PER_PAGE};
use crate::hooks;
use crate::world_ctx;

type GiveFn = unsafe extern "system" fn(out: *mut [u8; 32], ctx: *mut Ctx, entity: u32, slot: u64, item: u32, count: i32, level: *mut [u8; 8], rarity: *mut [u8; 2], data: *mut [u8; 8]) -> *mut u8;
type TakeFn = unsafe extern "system" fn(out: *mut [u8; 32], ctx: *mut Ctx, slot: u64, count: u32, clear: u8) -> *mut u8;

struct Functions {
    give: GiveFn,
    take: TakeFn,
    /// kiln: the byte offset of `ItemInfo.flags` on this game build
    flags: usize,
}

/// kiln: set once by [`install`] at start; empty while the feature is off
static FUNCTIONS: OnceLock<Functions> = OnceLock::new();
static REFUSAL_SAID: AtomicBool = AtomicBool::new(false); // kiln

/// `ItemInfo.flags` bit 1: `HasPIDE`. kiln: the flags' offset is the game build's ([`flags_offset`]), never compiled in:
/// +0x5d8 on server 26430253 and client 26430625, +0x5dc on server 27054986 (its ItemInfo grew by 4 bytes before it).
/// Upstream's standalone build (no Kiln): the offset since build 27094742 (shroudlink 0.9.0).
#[cfg(not(feature = "kiln"))]
// kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build reads sigdb items/item.flags
const ITEM_FLAGS: usize = 0x5dc;
const HAS_PIDE: u8 = 2;
/// At most this many items per call.
const MAX_COUNT: u32 = 10_000;

/// kiln: the two game functions and this build's `ItemInfo.flags` offset, once at start (lib.rs); an error turns the
/// feature off with that reason, so neither give nor remove ever reads an ItemInfo at a guessed offset.
pub fn install() -> Result<(), String> {
    // kiln: give/remove also use events::game()'s inventory helpers, not just their own write functions.
    if let Some(why) = hooks::problem(hooks::Feature::Inventory) {
        return Err(format!("needs the inventory feature: {why}"));
    }
    let (give, take) = (hooks::address("give_items")?, hooks::address("take_items")?);
    let flags = flags_offset().map_err(|e| format!("ItemInfo.flags: {e}"))?;
    log!("items: ItemInfo.flags at +{flags:#x} on this game build");
    let _ = FUNCTIONS.set(unsafe { Functions { give: std::mem::transmute::<usize, GiveFn>(give), take: std::mem::transmute::<usize, TakeFn>(take), flags } });
    Ok(())
}

/// kiln: Kiln's sigdb has `ItemInfo.flags` per game build (`items/item.flags`, kiln.rs).
#[cfg(feature = "kiln")]
fn flags_offset() -> Result<usize, String> {
    crate::kiln::item_flags()
}

/// Upstream's build (no Kiln): the offset shroudlink 0.9.0 was written for.
#[cfg(not(feature = "kiln"))]
fn flags_offset() -> Result<usize, String> {
    Ok(ITEM_FLAGS)
}

fn functions() -> Option<&'static Functions> {
    let f = FUNCTIONS.get();
    // kiln: say once why mods' give/remove calls do nothing
    if f.is_none() && !REFUSAL_SAID.swap(true, Ordering::Relaxed) {
        log!("items: give/remove refused: feature 'items' is off: {}", hooks::problem(hooks::Feature::Items).unwrap_or_else(|| "not started".into()));
    }
    f
}

/// Items of `item` in an entity's inventory.
unsafe fn count_of(ctx: *mut Ctx, entity: u32, item: u32) -> Option<u32> {
    let game = events::game();
    let setup = game.inventory_setup(ctx, entity)?;
    let mut n = 0;
    for page in game.pages(ctx, setup).pages().iter().filter(|p| p.entity != 0) {
        for slot in 0..SLOTS_PER_PAGE {
            let stack = &*page.slots.add(slot as usize);
            if stack.item_id == item {
                n += stack.count;
            }
        }
    }
    Some(n)
}

/// A plain stackable item the game knows. kiln: its flags read at this build's offset.
unsafe fn plain(ctx: *mut Ctx, item: u32, flags: usize) -> bool {
    events::game().item_info(ctx, item).is_some_and(|info| no_pide(info as *const _ as *const u8, flags))
}

/// kiln: an ItemInfo whose flags (at `flags`) lack `HasPIDE`.
unsafe fn no_pide(info: *const u8, flags: usize) -> bool {
    *info.add(flags) & HAS_PIDE == 0
}

/// Puts up to `count` of `item` into an entity's inventory; returns how many it took.
pub fn give(entity: u32, item: u32, count: u32) -> u32 {
    let Some(f) = functions() else { return 0 };
    let count = count.min(MAX_COUNT);
    if count == 0 {
        return 0;
    }
    let given = world_ctx::with(|ctx| unsafe {
        let game = events::game();
        if game.is_player(ctx, entity) || !plain(ctx, item, f.flags) {
            return 0;
        }
        let Some(before) = count_of(ctx, entity, item) else { return 0 };
        let mut out = [0u8; 32];
        let (mut level, mut rarity, mut data) = ([0u8; 8], [0u8; 2], [0u8; 8]);
        (f.give)(&mut out, ctx, entity, 0, item, count as i32, &mut level, &mut rarity, &mut data);
        count_of(ctx, entity, item).unwrap_or(before).saturating_sub(before)
    })
    .unwrap_or(0);
    log!("items: {given} of {count} x item {item} created in {entity}");
    given
}

/// Removes up to `count` items from one slot of an entity's inventory; returns how many.
pub fn remove(entity: u32, slot: u64, count: u32) -> u32 {
    let Some(f) = functions() else { return 0 };
    let count = count.min(MAX_COUNT);
    if count == 0 {
        return 0;
    }
    let removed = world_ctx::with(|ctx| unsafe {
        let game = events::game();
        if game.is_player(ctx, entity) {
            return 0;
        }
        let Some(setup) = game.inventory_setup(ctx, entity) else { return 0 };
        let (page, index) = (slot as u32, (slot >> 32) as u8);
        let pages = game.pages(ctx, setup);
        let Some(page) = pages.pages().iter().find(|p| p.entity == page && p.entity != 0) else { return 0 };
        if index >= SLOTS_PER_PAGE {
            return 0;
        }
        let stack = &*page.slots.add(index as usize);
        let (item, before) = (stack.item_id, stack.count);
        if before == 0 || !plain(ctx, item, f.flags) {
            return 0;
        }
        let mut out = [0u8; 32];
        (f.take)(&mut out, ctx, slot, count.min(before), 1);
        let after = if stack.item_id == item { stack.count } else { 0 };
        before.saturating_sub(after)
    })
    .unwrap_or(0);
    log!("items: {removed} of {count} removed from slot {slot:#x} of {entity}");
    removed
}

// kiln: keep values only. The game's writers may invalidate a page pointer. Include empty slots
// and protected stacks in the readback so a vanished page or moved item cannot count as a debit.
type PaymentSlots = std::collections::BTreeMap<u64, (u32, bool)>; // (count, reserved)

unsafe fn payment_slots(ctx: *mut Ctx, player: u32, item: u32) -> Option<PaymentSlots> {
    let game = events::game();
    if !game.is_player(ctx, player) {
        return None;
    }
    let setup = game.inventory_setup(ctx, player)?;
    let reserved = game.player_reserved(ctx, player).slots;
    let mut slots = PaymentSlots::new();
    for page in game.pages(ctx, setup).pages().iter().filter(|p| p.entity != 0) {
        for index in 0..SLOTS_PER_PAGE {
            let slot = crate::game::slot_id(page.entity, index);
            let stack = &*page.slots.add(index as usize);
            if stack.count == 0 || stack.item_id == item {
                // A plain payment cannot restore an item with attached state.
                if stack.pide != 0 || slots.insert(slot, (stack.count, reserved.contains(&slot))).is_some() {
                    return None;
                }
            }
        }
    }
    Some(slots)
}

// kiln: both writers return a fresh inventory snapshot. A short charge is never success.
// Compensate only a measured debit, once, into the same slot. An ambiguous readback is
// not evidence of a debit, and retrying a failed refund could duplicate items.
fn pay_stacks(
    mut slots: PaymentSlots,
    count: u32,
    mut take: impl FnMut(u64, u32) -> Option<PaymentSlots>,
    mut refund: impl FnMut(u64, u32) -> Option<PaymentSlots>,
) -> Result<bool, &'static str> {
    let mut stacks: Vec<_> = slots.iter().filter_map(|(&slot, &(n, reserved))| {
        (n > 0 && !reserved).then_some((slot, n))
    }).collect();
    if stacks.iter().map(|&(_, n)| u64::from(n)).sum::<u64>() < u64::from(count) {
        return Ok(false);
    }
    stacks.sort_by_key(|&(_, n)| n);
    let mut debits = Vec::new();
    let mut left = count;
    for (slot, before) in stacks {
        let asked = left.min(before);
        let after = take(slot, asked).ok_or("cannot verify debit")?;
        let &(remaining, _) = after.get(&slot).ok_or("payment slot changed")?;
        slots.insert(slot, (remaining, false));
        let Some(taken) = before.checked_sub(remaining).filter(|&n| n <= asked && slots == after) else {
            return Err("unexpected inventory change during debit");
        };
        if taken > 0 {
            debits.push((slot, before, taken));
        }
        if taken != asked {
            for (slot, before, n) in debits.into_iter().rev() {
                slots.insert(slot, (before, false));
                if refund(slot, n).as_ref() != Some(&slots) {
                    return Err("could not verify refund after short debit");
                }
            }
            return Ok(false);
        }
        left -= taken;
        if left == 0 {
            return Ok(true);
        }
    }
    Ok(false)
}

/// Takes `count` of `item` from a player's inventory, all or nothing (HostApi v14): a price
/// for something a mod sells. Equipped items and the item in hand are never taken.
pub fn pay(player: u32, item: u32, count: u32) -> bool {
    let Some(f) = functions() else { return false };
    if count == 0 || count > MAX_COUNT {
        return count == 0;
    }
    let paid = world_ctx::with(|ctx| unsafe {
        // kiln: plain items only, with this build's flags offset. Both operations run on the
        // game thread in the same world context. The public give/remove APIs still reject players.
        if !plain(ctx, item, f.flags) {
            return false;
        }
        let Some(slots) = payment_slots(ctx, player, item) else { return false };
        let result = pay_stacks(slots, count, |slot, n| {
            let mut out = [0u8; 32];
            (f.take)(&mut out, ctx, slot, n, 1);
            payment_slots(ctx, player, item)
        }, |slot, n| {
            let mut out = [0u8; 32];
            let (mut level, mut rarity, mut data) = ([0u8; 8], [0u8; 2], [0u8; 8]);
            (f.give)(&mut out, ctx, player, slot, item, n as i32, &mut level, &mut rarity, &mut data);
            payment_slots(ctx, player, item)
        });
        result.unwrap_or_else(|why| {
            log!("items: paying {count} x item {item} for player {player}: {why}");
            false
        })
    })
    .unwrap_or(false);
    log!("items: player {player} {} {count} x item {item}", if paid { "paid" } else { "could not pay" });
    paid
}

pub unsafe extern "C" fn api_pay_items(player: u32, item: u32, count: u32) -> bool {
    pay(player, item, count)
}

pub unsafe extern "C" fn api_give_items(entity: u32, item: u32, count: u32) -> u32 {
    give(entity, item, count)
}

pub unsafe extern "C" fn api_remove_items(entity: u32, slot: u64, count: u32) -> u32 {
    remove(entity, slot, count)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// An ItemInfo (0x828 bytes on both builds), zero but for `flags` at `at`.
    fn item_info(at: usize, flags: u32) -> Vec<u8> {
        let mut bytes = vec![0u8; 0x828];
        bytes[at..at + 4].copy_from_slice(&flags.to_le_bytes());
        bytes
    }

    #[test]
    fn has_pide_is_read_where_the_build_keeps_the_flags() {
        const PIDE: u32 = 1 << 1; // keen::ItemFlag HasPIDE = 1 on 26430253 and 27054986
        // server 27054986: flags at +0x5dc; +0x5d8 is now fitToItemModelBoundingBox (0 here)
        let (sword, fibre) = (item_info(0x5dc, PIDE), item_info(0x5dc, 0));
        assert!(!unsafe { no_pide(sword.as_ptr(), 0x5dc) }, "a 27054986 item with its own entity is not plain");
        assert!(unsafe { no_pide(fibre.as_ptr(), 0x5dc) });
        // server 26430253 / client 26430625: flags at +0x5d8
        let (sword, fibre) = (item_info(0x5d8, PIDE), item_info(0x5d8, 0));
        assert!(!unsafe { no_pide(sword.as_ptr(), 0x5d8) });
        assert!(unsafe { no_pide(fibre.as_ptr(), 0x5d8) });
    }

    // kiln: the third slot is held/equipped, and larger than the whole price.
    fn coins(a: u32, b: u32) -> PaymentSlots {
        [(1, (a, false)), (2, (b, false)), (3, (100, true))].into()
    }

    #[test]
    fn payment_preflights_unreserved_stacks_then_takes_smallest_first() {
        assert_eq!(pay_stacks(coins(6, 2), 9, |_, _| panic!(), |_, _| panic!()), Ok(false));
        let mut calls = vec![];
        let paid = pay_stacks(coins(6, 2), 5, |slot, n| {
            calls.push((slot, n));
            Some(if slot == 2 { coins(6, 0) } else { coins(3, 0) })
        }, |_, _| panic!());
        assert_eq!(paid, Ok(true));
        assert_eq!(calls, [(2, 2), (1, 3)]);
    }

    #[test]
    fn payment_failed_or_unverifiable_debit_never_grants_or_mints() {
        assert_eq!(pay_stacks(coins(6, 0), 3, |_, _| Some(coins(6, 0)), |_, _| panic!()), Ok(false));
        let mut moved = coins(3, 0);
        moved.insert(3, (103, true));
        for after in [None, Some(moved), Some(coins(7, 0)), Some(coins(2, 0)), Some(PaymentSlots::new())] {
            assert!(pay_stacks(coins(6, 0), 3, |_, _| after.clone(), |_, _| panic!()).is_err());
        }
    }

    #[test]
    fn payment_short_debit_returns_only_measured_amounts_to_their_slots() {
        let mut refunds = vec![];
        let paid = pay_stacks(coins(6, 2), 5, |slot, _| {
            Some(if slot == 2 { coins(6, 0) } else { coins(5, 0) })
        }, |slot, n| {
            refunds.push((slot, n));
            Some(if slot == 1 { coins(6, 0) } else { coins(6, 2) })
        });
        assert_eq!(paid, Ok(false));
        assert_eq!(refunds, [(1, 1), (2, 2)]);
    }

    #[test]
    fn payment_failed_refund_is_reported_without_retry() {
        for after in [None, Some(coins(4, 0)), Some(coins(5, 0))] {
            let mut refunds = vec![];
            let paid = pay_stacks(coins(6, 0), 3, |_, _| Some(coins(4, 0)), |slot, n| {
                refunds.push((slot, n));
                after.clone()
            });
            assert_eq!(paid, Err("could not verify refund after short debit"));
            assert_eq!(refunds, [(1, 2)]);
        }
    }
}
