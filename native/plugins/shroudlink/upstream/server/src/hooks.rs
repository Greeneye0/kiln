//! Every place the core hooks or calls in the server, by feature. At startup all of them
//! are looked up; a feature whose hook points are missing (a game update changed that
//! code) is switched off on its own while the others keep working. The result goes to the
//! log, to `shroudlink_hooks.txt` and, as the feature list, to every addon in the welcome.
//!
//! `research/scripts/checksigs.py` checks these signatures against a new game build before
//! anything is deployed.

use std::collections::BTreeMap;
use std::fmt::Write as _;
use std::sync::OnceLock;

use chestsort_common::log;
use chestsort_common::scan::Module;

pub const REPORT: &str = "shroudlink_hooks.txt";

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug)]
pub enum Feature {
    /// the channel to client addons (mods, windows, building blocks)
    Channel,
    /// inventory events for quick stack and Quick Stack Stations, the game API
    Inventory,
    /// inventory events for "move all"
    MoveAll,
    /// a game context outside inventory hooks (self-test, actions like teleport)
    WorldContext,
    /// game events (died, picked up, levelled up, built …) for mods
    GameEvents,
    /// buffs for mods, through the game's impact VM
    Buffs,
    /// creating and removing items for mods (`server/src/items.rs`)
    Items,
    /// reading and writing attributes (Level, Strength_Base, DamageMod …) for mods
    Attributes,
    /// better loot rolls for mods (`server/src/loot.rs`)
    Loot,
    /// movement abilities for mods: extra updrafts (`server/src/movement.rs`)
    Movement,
    /// one-shot saves from death for mods (`server/src/death.rs`)
    Death,
}

impl Feature {
    pub fn name(self) -> &'static str {
        match self {
            Feature::Channel => "channel",
            Feature::Inventory => "inventory",
            Feature::MoveAll => "move_all",
            Feature::WorldContext => "world_context",
            Feature::GameEvents => "game_events",
            Feature::Buffs => "buffs",
            Feature::Items => "items",
            Feature::Attributes => "attributes",
            Feature::Loot => "loot",
            Feature::Movement => "movement",
            Feature::Death => "death",
        }
    }
}

pub struct HookPoint {
    pub name: &'static str,
    pub feature: Feature,
    /// IDA-style pattern at the function entry, unique in `.text`
    /// kiln: upstream's standalone build only; Kiln's build looks the hook point up in Kiln's sigdb as
    /// `shroudlink/<name>` (sigdb/symbols/server.d/shroudlink.json holds these signatures, in the same order)
    #[cfg(not(feature = "kiln"))]
    pub signature: &'static str,
}

pub const POINTS: &[HookPoint] = &[
    // FUN_140909660(out, strings, oldId, &text): stores a rename sent by a client (the
    // client exe has a second function with the first 12 bytes, hence the longer pattern)
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/set_string (pr-s5-plugins review)
    HookPoint { name: "set_string", feature: Feature::Channel, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 10 55 56 57 41 54 41 57 48 83 EC 30" },
    // FUN_1409234b0(strings, &id, &text, &size, slot, gen): next string to send to a slot
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/next_pending (pr-s5-plugins review)
    HookPoint { name: "next_pending", feature: Feature::Channel, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 54 41 55 41 56 41 57 48 83 EC 20 8B 7C 24 70" },
    // FUN_140942620(strings, id, &text, slot, size): a string was sent
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/mark_sent (pr-s5-plugins review)
    HookPoint { name: "mark_sent", feature: Feature::Channel, #[cfg(not(feature = "kiln"))] signature: "48 89 74 24 20 57 48 83 EC 20 83 B9 E4 01 00 00 00" },
    // FUN_1401ad1c0(out, ctx, to, from, feedback): quick stack; its calls give the helpers
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/quick_stack (pr-s5-plugins review)
    HookPoint { name: "quick_stack", feature: Feature::Inventory, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 20 FE FF FF 48 81 EC E0 02 00 00 48 8B 72 18" },
    // FUN_1401ac400(out, ctx, player, station, sound): Quick Stack Station; gives the entity lookup
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/area_deposit (pr-s5-plugins review)
    HookPoint { name: "area_deposit", feature: Feature::Inventory, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 20 FE FF FF 48 81 EC E0 02 00 00 4C 8B FA" },
    // FUN_1401ad940(out, ctx, from, to, mode, flag): move all
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/move_all (pr-s5-plugins review)
    HookPoint { name: "move_all", feature: Feature::MoveAll, #[cfg(not(feature = "kiln"))] signature: "48 89 4C 24 08 55 53 56 57 41 54 41 56 48 8D AC 24 A8 FC FF FF" },
    // FUN_14019c480(system): world system that builds an inventory context once after loading
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/boot_system (pr-s5-plugins review)
    HookPoint { name: "boot_system", feature: Feature::WorldContext, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 18 55 56 57 41 56 41 57 48 8D AC 24 30 8E FF FF" },
    // FUN_1401b2bf0(ctx, descriptor): fills an inventory context
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/build_ctx (pr-s5-plugins review)
    HookPoint { name: "build_ctx", feature: Feature::WorldContext, #[cfg(not(feature = "kiln"))] signature: "C6 81 A8 71 00 00 00 48 8B 42 08 48 89 01" },
    // FUN_1406ba490(scheduler): dispatches the frame's game events and empties the queues
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/dispatch_events (pr-s5-plugins review)
    HookPoint { name: "dispatch_events", feature: Feature::GameEvents, #[cfg(not(feature = "kiln"))] signature: "40 56 41 55 41 56 48 83 EC 40 48 8B 31 45 33 ED 4C 8B F1 4C 39 A9" },
    // FUN_140182290(out, args, vm): impact native getSelf, called by nearly every program
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/impact_get_self (pr-s5-plugins review)
    HookPoint { name: "impact_get_self", feature: Feature::Buffs, #[cfg(not(feature = "kiln"))] signature: "40 57 48 83 EC 20 48 8B 02 48 8B F9 4D 8B 08 8B 08 85 C9 74 ?? 0F B7 C1 49 8B 48 30 48 89 5C 24 38" },
    // FUN_1401775c0(out, args, vm): impact native applyBuff(buffType, target, …)
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/impact_apply_buff (pr-s5-plugins review)
    HookPoint { name: "impact_apply_buff", feature: Feature::Buffs, #[cfg(not(feature = "kiln"))] signature: "4C 89 44 24 18 55 56 57 41 54 41 55 41 56 41 57 48 8D 6C 24 80" },
    // FUN_1401ac790(out, ctx, entity, slot, item, count, level?, rarity?, data?): puts items into an inventory
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/give_items (pr-s5-plugins review)
    HookPoint { name: "give_items", feature: Feature::Items, #[cfg(not(feature = "kiln"))] signature: "4C 89 4C 24 20 48 89 54 24 10 48 89 4C 24 08 55 53 56 57 41 54 41 55 41 56 48 8D AC 24 60 FF FF FF" },
    // FUN_1401b3c00(out, ctx, slot, count, clear): takes items out of a slot
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/take_items (pr-s5-plugins review)
    HookPoint { name: "take_items", feature: Feature::Items, #[cfg(not(feature = "kiln"))] signature: "40 53 55 57 41 54 41 56 48 83 EC 60" },
    // FUN_140986f90(out, attrId, registry): an attribute slot's entry in the registry
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/attr_lookup
    HookPoint { name: "attr_lookup", feature: Feature::Attributes, #[cfg(not(feature = "kiln"))] signature: "89 54 24 10 53 48 83 EC 20 48 8B D9 48 8D 54 24 38 49 8D 48 68" },
    // FUN_140197fa0(comp, registry, u32 value, attrId): sets a u32 slot, then its call 2 recomputes the component
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/attr_set_u32
    HookPoint { name: "attr_set_u32", feature: Feature::Attributes, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 30 41 8B F0 48 8B FA 4C 8B C2 48 8B D9 41 8B D1 48 8D 4C 24 20 E8 ?? ?? ?? ?? 0F B6 4C 24 20 84 C9 74 ?? 33 C0 84 C9 75 ?? EB ?? 48 8B 44 24 28 0F B7 40 0C 0F B7 D0 48 85 DB 74 ?? F6 43 06 01 74 ?? 0F B7 4B 04 48 03 CB 89 34 91" },
    // FUN_140111ef0(comp, registry, f32 value, attrId): sets a float slot and recomputes
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/attr_set_f32
    HookPoint { name: "attr_set_f32", feature: Feature::Attributes, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 08 57 48 83 EC 40 48 8B FA 0F 29 74 24 30 48 8B D9 4C 8B C2 41 8B D1 48 8D 4C 24 20 0F 28 F2 E8 ?? ?? ?? ?? 0F B6 4C 24 20 84 C9 74 ?? 33 C0 84 C9 75 ?? EB ?? 48 8B 44 24 28 0F B7 40 0C 0F B7 D0 48 85 DB 74 ?? F6 43 06 01 74 ?? 0F B7 4B 04 48 03 CB F3 0F 11 34 91" },
    // FUN_140166180(slot, item, gen, rarity): one rolled slot (+0 item, +4 count, +6 rarity, +8 level)
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/loot_slot (kiln_loot.rs)
    HookPoint { name: "loot_slot", feature: Feature::Loot, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 54 41 55 41 56 41 57 48 83 EC 30 4D 8B 58 10" },
    // FUN_140166d60(out, gen, lootSys, defaults, req): the generator state of every loot roll
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/loot_gen_init (kiln_loot.rs)
    HookPoint { name: "loot_gen_init", feature: Feature::Loot, #[cfg(not(feature = "kiln"))] signature: "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 56 41 57 48 83 EC 20 48 8B 7C 24 60" },
    // FUN_14008a5a0(system): the death system (health below 1: Dead, EntityDiedEvent)
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build hooks no death system (kiln_death.rs) and names sigdb combat/DeathProgram for the report
    HookPoint { name: "death_system", feature: Feature::Death, #[cfg(not(feature = "kiln"))] signature: "40 55 56 48 8D 6C 24 E8 48 81 EC 18 01 00 00 41 B8 88 00 00 00" },
    // FUN_1400ca7c0(system): the glider system (updrafts), the same code as the client's
    // kiln: upstream's standalone build only: Kiln's build wraps that program by name through kiln.world (kiln_movement.rs)
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build has no glider hook point (kiln_movement.rs)
    #[cfg(not(feature = "kiln"))] HookPoint { name: "glider", feature: Feature::Movement, #[cfg(not(feature = "kiln"))] signature: "48 89 4C 24 08 55 53 48 8D AC 24 C8 F5 FF FF 48 81 EC 38 0B 00 00 41 B8 C8 05 00 00 48 8D 55 F0 48 8B D9 E8" },
    // FUN_14003aba0(ctx): zeroes an inventory context
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/init_ctx (pr-s5-plugins review)
    HookPoint { name: "init_ctx", feature: Feature::WorldContext, #[cfg(not(feature = "kiln"))] signature: "33 D2 33 C0 48 89 11 48 89 51 08 48 89 51 10 48 89 51 18 48 89 51 20 48 89 51 28 48 89 51 30 48 89 51 38 48 89 51 40 48 89 51 48 48 89 51 50 48 89 51 58 48 89 51 60 48 89 51 68 48 89 51 70 48 89 51 78 48 89 81 80 00 00 00" },
];

/// kiln: other builds' code of a hook point, tried in this order when its own signature is not found (upstream's
/// standalone build only: Kiln's sigdb lists them as further strategies of shroudlink/<name>). Each one is the
/// same function, checked against the build it was taken from (its body compared with the build the signature above
/// was written for: same stores, same layout), so a hook point still turns off when a game update changes the code.
#[cfg(not(feature = "kiln"))]
pub const ALTERNATIVES: &[(&str, &str)] = &[
    // server 27054986 (game update 2026-12-01): FUN_14003fb40 stores the same zeroes and inline-buffer pointers as
    // before, reordered; only +0x80..+0x90, which build_ctx fills from its descriptor (now 16 bytes, before 8 + 4), lost
    // its zeroing but for a byte at +0x8c. Context size, the +0xb0 flags and the +0x118 inline buffer are unchanged.
    // kiln-game-value: kept: upstream shroudlink's standalone build only (cfg not kiln); Kiln's build resolves sigdb shroudlink/init_ctx (pr-s5-plugins review)
    ("init_ctx", "33 D2 48 8D 81 18 01 00 00 88 91 8C 00 00 00 88 91 B0 00 00 00 48 89 91 E0 00 00 00 48 89 11 48 89 51 08 48 89 51 10 48 89 51 18 48 89 51 20 48 89 51 28 48 89 51 30 48 89 51 38 48 89 51 40 48 89 51 48 48 89 51 50 48 89 51 58 48 89 51 60 48 89 51 68 48 89 51 70 48 89 51 78"),
];

/// kiln: a hook point's address: its own signature, else its [`ALTERNATIVES`] in order; the own signature's error when
/// none is found.
#[cfg(not(feature = "kiln"))]
fn find_point(point: &HookPoint, find: impl Fn(&str) -> Result<usize, String>) -> Result<usize, String> {
    let own = find(point.signature);
    if own.is_ok() {
        return own;
    }
    ALTERNATIVES.iter().filter(|(name, _)| *name == point.name).find_map(|(_, signature)| find(signature).ok()).ok_or_else(|| own.unwrap_err())
}

pub struct Registry {
    found: BTreeMap<&'static str, Result<usize, String>>,
    /// features switched off later (e.g. a hook that could not be installed), with the reason
    disabled: BTreeMap<Feature, String>,
}

static REGISTRY: OnceLock<std::sync::Mutex<Registry>> = OnceLock::new();

fn registry() -> std::sync::MutexGuard<'static, Registry> {
    REGISTRY.get().expect("hooks::scan runs first").lock().unwrap_or_else(|e| e.into_inner())
}

/// Looks up every hook point once. The self-test can simulate a game update that broke
/// hook points: lines `break <name>` in its marker file make them missing.
pub fn scan(module: &Module) {
    let marker = std::fs::read_to_string(chestsort_common::game_dir().join(crate::selftest::MARKER)).unwrap_or_default();
    let broken: Vec<&str> = marker.lines().filter_map(|l| l.trim().strip_prefix("break ")).map(str::trim).collect();
    #[cfg(not(feature = "kiln"))]
    let lookup = |p: &HookPoint| find_point(p, |sig| module.find(sig));
    // kiln: Kiln's build compiles in no signature: Kiln's sigdb resolves every hook point by name
    #[cfg(feature = "kiln")]
    let lookup = {
        let _ = module;
        |p: &HookPoint| kiln_lookup(p, crate::kiln::symbol)
    };
    let found = lookup_all_with(|p| if broken.contains(&p.name) { Err("broken by the self-test".to_string()) } else { lookup(p) });
    let _ = REGISTRY.set(std::sync::Mutex::new(Registry { found, disabled: BTreeMap::new() }));
}

/// kiln: a hook point's name in Kiln's sigdb. Kiln's build hooks no death system of its own: its death guards go through
/// kiln.decisions, whose guard sits in Kiln's `combat/DeathProgram` (upstream's `death_system`), so that row names
/// Kiln's symbol, for shroudlink_hooks.txt and so the feature is off when Kiln's sigdb has no death program. Nothing may
/// detour `hooks::address("death_system")` in Kiln's build.
#[cfg(feature = "kiln")]
fn sigdb_name(point: &HookPoint) -> String {
    match point.feature {
        Feature::Death => DEATH_PROGRAM.to_string(),
        _ => format!("shroudlink/{}", point.name),
    }
}

/// kiln: Kiln's death program, where kiln.decisions' death guard is asked (kiln_death.rs).
#[cfg(feature = "kiln")]
const DEATH_PROGRAM: &str = "combat/DeathProgram";

/// kiln: Kiln's build looks every hook point up by its sigdb name.
#[cfg(feature = "kiln")]
fn kiln_lookup(point: &HookPoint, symbol: impl Fn(&str) -> Result<usize, String>) -> Result<usize, String> {
    symbol(&sigdb_name(point))
}

/// kiln: every hook point looked up once, in POINTS' order.
fn lookup_all_with(mut lookup: impl FnMut(&HookPoint) -> Result<usize, String>) -> BTreeMap<&'static str, Result<usize, String>> {
    POINTS.iter().map(|p| (p.name, lookup(p))).collect()
}

/// kiln: every hook point by its sigdb name (Kiln's build), in POINTS' order.
#[cfg(all(feature = "kiln", test))]
fn lookup_all(symbol: impl Fn(&str) -> Result<usize, String>) -> BTreeMap<&'static str, Result<usize, String>> {
    lookup_all_with(|p| kiln_lookup(p, &symbol))
}

/// kiln: the missing hook points of a feature, `name: reason` each, in POINTS' order.
fn missing(found: &BTreeMap<&'static str, Result<usize, String>>, feature: Feature) -> Vec<String> {
    POINTS.iter().filter(|p| p.feature == feature).filter_map(|p| found[p.name].as_ref().err().map(|e| format!("{}: {e}", p.name))).collect()
}

/// Address of a hook point, if it was found.
pub fn address(name: &str) -> Result<usize, String> {
    registry().found.get(name).cloned().unwrap_or_else(|| Err(format!("unknown hook point {name}")))
}

/// Why a feature is off, or None when all its hook points were found and it was not disabled.
pub fn problem(feature: Feature) -> Option<String> {
    let r = registry();
    if let Some(reason) = r.disabled.get(&feature) {
        return Some(reason.clone());
    }
    let missing = missing(&r.found, feature);
    (!missing.is_empty()).then(|| missing.join("; "))
}

pub fn available(feature: Feature) -> bool {
    problem(feature).is_none()
}

/// Switches a feature off (its hook points were found, but something else failed).
pub fn disable(feature: Feature, reason: String) {
    log!("feature '{}' off: {reason}", feature.name());
    registry().disabled.insert(feature, reason);
    // kiln: movement and death can first fail after startup, when the world becomes available.
    #[cfg(feature = "kiln")]
    if crate::shroudlink_core_ready() {
        if let Some(module) = Module::main() {
            report(&module);
        }
        crate::kiln::write_state();
    }
}

pub const FEATURES: &[Feature] = &[Feature::Channel, Feature::Inventory, Feature::MoveAll, Feature::GameEvents, Feature::WorldContext, Feature::Buffs, Feature::Items, Feature::Attributes, Feature::Loot, Feature::Movement, Feature::Death];

/// The features that work, for addons and mods (none before the scan, e.g. in unit tests).
pub fn working() -> Vec<&'static str> {
    if REGISTRY.get().is_none() {
        return Vec::new();
    }
    FEATURES.iter().filter(|&&f| available(f)).map(|f| f.name()).collect()
}

/// Logs the result and writes `shroudlink_hooks.txt`.
pub fn report(module: &Module) {
    let mut text = String::new();
    for &feature in FEATURES {
        match problem(feature) {
            None => {
                let _ = writeln!(text, "ON  {}", feature.name());
            }
            Some(why) => {
                let _ = writeln!(text, "OFF {}: {why}", feature.name());
            }
        }
    }
    #[cfg(feature = "kiln")]
    if let Some(why) = crate::game_events::raise_problem() {
        let _ = writeln!(text, "OFF raise_event: {why}");
    }
    let r = registry();
    for p in POINTS {
        let _ = match &r.found[p.name] {
            Ok(addr) => writeln!(text, "    {:<14} {:<10} +{:#x}", p.name, p.feature.name(), module.rva(*addr)),
            Err(e) => writeln!(text, "    {:<14} {:<10} {e}", p.name, p.feature.name()),
        };
    }
    drop(r);
    let _ = std::fs::write(chestsort_common::game_dir().join(REPORT), &text);
    log!("features: {}", FEATURES.iter().map(|&f| format!("{} {}", f.name(), if available(f) { "on" } else { "OFF" })).collect::<Vec<_>>().join(", "));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(not(feature = "kiln"))]
    /// Signature matching as `Module::find` does it: the one match of an IDA-style pattern in `code`, at `base + i`.
    fn unique_in(code: &'static [u8], base: usize) -> impl Fn(&str) -> Result<usize, String> {
        move |pattern: &str| {
            let pat: Vec<Option<u8>> = pattern.split_whitespace().map(|t| if t.starts_with('?') { None } else { u8::from_str_radix(t, 16).ok() }).collect();
            let hits: Vec<usize> = code.windows(pat.len()).enumerate().filter(|(_, w)| pat.iter().zip(w.iter()).all(|(p, b)| p.map_or(true, |p| p == *b))).map(|(i, _)| base + i).collect();
            match hits.as_slice() {
                [one] => Ok(*one),
                [] => Err(format!("pattern not found: {pattern}")),
                _ => Err(format!("pattern not unique: {pattern}")),
            }
        }
    }

    /// The inventory context constructor's first bytes: server 26430253 FUN_14003ed10 and server 27054986 FUN_14003fb40.
    #[cfg(not(feature = "kiln"))]
    const CTOR_26430253: &[u8] = &[
        0x33, 0xd2, 0x33, 0xc0, 0x48, 0x89, 0x11, 0x48, 0x89, 0x51, 0x08, 0x48, 0x89, 0x51, 0x10, 0x48, 0x89, 0x51, 0x18, 0x48, 0x89, 0x51,
        0x20, 0x48, 0x89, 0x51, 0x28, 0x48, 0x89, 0x51, 0x30, 0x48, 0x89, 0x51, 0x38, 0x48, 0x89, 0x51, 0x40, 0x48, 0x89, 0x51, 0x48, 0x48,
        0x89, 0x51, 0x50, 0x48, 0x89, 0x51, 0x58, 0x48, 0x89, 0x51, 0x60, 0x48, 0x89, 0x51, 0x68, 0x48, 0x89, 0x51, 0x70, 0x48, 0x89, 0x51,
        0x78, 0x48, 0x89, 0x81, 0x80, 0x00, 0x00, 0x00, 0x89, 0x81, 0x88, 0x00, 0x00, 0x00,
    ];
    #[cfg(not(feature = "kiln"))]
    const CTOR_27054986: &[u8] = &[
        0x33, 0xd2, 0x48, 0x8d, 0x81, 0x18, 0x01, 0x00, 0x00, 0x88, 0x91, 0x8c, 0x00, 0x00, 0x00, 0x88, 0x91, 0xb0, 0x00, 0x00, 0x00, 0x48,
        0x89, 0x91, 0xe0, 0x00, 0x00, 0x00, 0x48, 0x89, 0x11, 0x48, 0x89, 0x51, 0x08, 0x48, 0x89, 0x51, 0x10, 0x48, 0x89, 0x51, 0x18, 0x48,
        0x89, 0x51, 0x20, 0x48, 0x89, 0x51, 0x28, 0x48, 0x89, 0x51, 0x30, 0x48, 0x89, 0x51, 0x38, 0x48, 0x89, 0x51, 0x40, 0x48, 0x89, 0x51,
        0x48, 0x48, 0x89, 0x51, 0x50, 0x48, 0x89, 0x51, 0x58, 0x48, 0x89, 0x51, 0x60, 0x48, 0x89, 0x51, 0x68, 0x48, 0x89, 0x51, 0x70, 0x48,
        0x89, 0x51, 0x78, 0x48, 0x89, 0x91, 0x90, 0x00, 0x00, 0x00, 0x48, 0x89, 0x91, 0x98, 0x00, 0x00, 0x00,
    ];

    #[cfg(not(feature = "kiln"))]
    fn point(name: &str) -> &'static HookPoint {
        POINTS.iter().find(|p| p.name == name).unwrap()
    }

    #[test]
    fn items_refuse_before_resolving_writes_when_inventory_helpers_are_off() {
        // kiln: writes still use events::game(), which exists only after inventory setup. Resolved write hook points
        // alone are not enough; fail on this dependency before even consulting ItemInfo metadata.
        let found = POINTS.iter().map(|p| {
            let address = if p.name == "boot_system" { Err("test has no world".into()) } else { Ok(1usize) };
            (p.name, address)
        }).collect();
        let disabled = BTreeMap::from([(Feature::Inventory, "quick_stack unavailable".into())]);
        assert!(REGISTRY.set(std::sync::Mutex::new(Registry { found, disabled })).is_ok());
        #[cfg(feature = "kiln")]
        {
            let why = crate::world_ctx::install().expect_err("must not publish a context without events::game()");
            assert!(why.contains("needs the inventory feature"), "{why}");
            disable(Feature::WorldContext, why);
            let why = crate::death::install().expect_err("death needs the Actor field");
            assert!(why.contains("needs the world_context feature"), "{why}");
            assert!(available(Feature::Loot) && available(Feature::GameEvents), "unrelated features stay on");
            assert!(crate::game_events::raise_problem().is_some(), "receiving events does not imply posting works");
        }
        let result = crate::items::install();
        assert!(result.as_ref().is_err_and(|why| why.contains("needs the inventory feature")), "{result:?}");
    }

    /// kiln: Kiln's build asks Kiln's sigdb for every hook point by its name, shroudlink/<name>, in POINTS' order; a name
    /// the running build's sigdb does not resolve is that point's reason, and only its feature is off.
    #[cfg(feature = "kiln")]
    #[test]
    fn kiln_hook_points_are_sigdb_names_and_a_lost_one_turns_off_its_feature_alone() {
        let asked = std::cell::RefCell::new(Vec::new());
        let found = lookup_all(|name: &str| {
            asked.borrow_mut().push(name.to_string());
            if name == "shroudlink/init_ctx" {
                Err(format!("Kiln's sigdb has no {name} on this game build"))
            } else {
                Ok(0x1_4000_0000 + asked.borrow().len())
            }
        });
        // kiln: death's row asks Kiln's death program
        assert_eq!(*asked.borrow(), POINTS.iter().map(sigdb_name).collect::<Vec<_>>());
        assert!(asked.borrow().contains(&DEATH_PROGRAM.to_string()) && asked.borrow().contains(&"shroudlink/loot_gen_init".to_string()));
        assert!(!asked.borrow().contains(&"shroudlink/death_system".to_string()));
        assert_eq!(found["set_string"], Ok(0x1_4000_0001));
        for &feature in FEATURES {
            let off = missing(&found, feature);
            if feature == Feature::WorldContext {
                assert_eq!(off, vec!["init_ctx: Kiln's sigdb has no shroudlink/init_ctx on this game build".to_string()]);
            } else {
                assert!(off.is_empty(), "{feature:?}: {off:?}");
            }
        }
        // every name resolved: every feature's hook points are there
        let all = lookup_all(|_| Ok(1));
        assert!(FEATURES.iter().all(|&f| missing(&all, f).is_empty()));
        // kiln: movement has no hook point in Kiln's build (its install decides, kiln_movement.rs); every other
        // feature still has its own
        for &feature in FEATURES {
            let points = POINTS.iter().filter(|p| p.feature == feature).count();
            assert_eq!(points == 0, feature == Feature::Movement, "{feature:?}: {points} hook point(s)");
        }
    }

    /// kiln: attributes are in Kiln's build: their three hook points are asked of the sigdb, and a lost one turns off
    /// attributes alone.
    #[cfg(feature = "kiln")]
    #[test]
    fn kiln_asks_the_sigdb_for_the_attribute_hook_points() {
        let asked = std::cell::RefCell::new(Vec::new());
        let found = lookup_all(|name: &str| {
            asked.borrow_mut().push(name.to_string());
            if name == "shroudlink/attr_set_f32" { Err(format!("Kiln's sigdb has no {name} on this game build")) } else { Ok(1) }
        });
        for name in ["shroudlink/attr_lookup", "shroudlink/attr_set_u32", "shroudlink/attr_set_f32"] {
            assert!(asked.borrow().iter().any(|n| n == name), "{name} not asked");
        }
        assert_eq!(missing(&found, Feature::Attributes), vec!["attr_set_f32: Kiln's sigdb has no shroudlink/attr_set_f32 on this game build".to_string()]);
        assert!(FEATURES.iter().filter(|&&f| f != Feature::Attributes).all(|&f| missing(&found, f).is_empty()));
    }

    #[cfg(not(feature = "kiln"))] // kiln: upstream's signatures are its standalone build's only
    #[test]
    fn init_ctx_is_found_on_both_server_builds() {
        let init = point("init_ctx");
        // server 26430253: the own signature, as before
        assert_eq!(find_point(init, unique_in(CTOR_26430253, 0x14003ed10)), Ok(0x14003ed10));
        // server 27054986 (game update 2026-12-01): its reordered constructor, through the alternative
        assert_eq!(find_point(init, unique_in(CTOR_27054986, 0x14003fb40)), Ok(0x14003fb40));
        // neither build's code: off, with the own signature's error
        let none = find_point(init, unique_in(&[0xcc; 64], 0)).unwrap_err();
        assert!(none.contains(init.signature), "{none}");
    }

    #[cfg(not(feature = "kiln"))] // kiln: upstream's signatures are its standalone build's only
    #[test]
    fn alternatives_belong_to_known_hook_points_and_never_to_a_build_s_other_code() {
        for (name, signature) in ALTERNATIVES {
            let p = POINTS.iter().find(|p| p.name == *name).unwrap_or_else(|| panic!("alternative for unknown hook point {name}"));
            assert_ne!(p.signature, *signature);
        }
        // the 27054986 alternative does not match 26430253's constructor (its own signature does)
        let old = unique_in(CTOR_26430253, 0);
        assert!(ALTERNATIVES.iter().filter(|(n, _)| *n == "init_ctx").all(|(_, s)| old(s).is_err()));
        // a hook point without alternatives is found by its own signature only
        let quick_stack = point("quick_stack");
        assert!(find_point(quick_stack, unique_in(CTOR_27054986, 0)).is_err());
    }
}
