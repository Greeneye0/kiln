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

/// Takes `count` of `item` from a player's inventory, all or nothing (HostApi v14): a price
/// for something a mod sells. Equipped items and the item in hand are never taken.
pub fn pay(player: u32, item: u32, count: u32) -> bool {
    let Some(f) = functions() else { return false };
    if count == 0 || count > MAX_COUNT {
        return count == 0;
    }
    let paid = world_ctx::with(|ctx| unsafe {
        let game = events::game();
        if !game.is_player(ctx, player) || !plain(ctx, item, f.flags) { // kiln: flags at this build's offset
            return false;
        }
        let Some(setup) = game.inventory_setup(ctx, player) else { return false };
        let reserved = game.player_reserved(ctx, player).slots;
        let mut stacks = Vec::new();
        for page in game.pages(ctx, setup).pages().iter().filter(|p| p.entity != 0) {
            for index in 0..SLOTS_PER_PAGE {
                let slot = crate::game::slot_id(page.entity, index);
                let stack = page.slots.add(index as usize);
                if (*stack).item_id == item && (*stack).count > 0 && !reserved.contains(&slot) {
                    stacks.push((slot, stack));
                }
            }
        }
        let have: u32 = stacks.iter().map(|&(_, s)| (*s).count).sum();
        if have < count {
            return false;
        }
        let mut left = count;
        // the smallest stacks first, so a price leaves as few part stacks as it can
        stacks.sort_by_key(|&(_, s)| (*s).count);
        for (slot, stack) in stacks {
            if left == 0 {
                break;
            }
            let take = left.min((*stack).count);
            let mut out = [0u8; 32];
            (f.take)(&mut out, ctx, slot, take, 1);
            left -= take;
        }
        let after = count_of(ctx, player, item).unwrap_or(have);
        if have - after != count {
            log!("items: paying {count} x item {item} took {} from player {player}", have - after);
        }
        true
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
}
