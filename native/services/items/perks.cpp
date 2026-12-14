// SPDX-License-Identifier: MIT
// gate: binder itemState (per-instance gear perk selection, without changing the item or its type)
// gate: raw-function Equipment must steer both the impact cache's selected ID and its unlock comparison. The registry lookup itself has no item argument. The three consumer links must all be installed before publishing any override.
#include "perks.h"
#include "gear.h"
#include "instances.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"

#ifdef _WIN32
#include <windows.h>
#endif
#include <atomic>
#include <cstring>
#include <mutex>
#include <shared_mutex>
#include <unordered_map>

namespace kitems {
void items_log(int level, const char* fmt, ...);
uintptr_t items_server_world();

namespace {
using Slots = KilnItemsPerkSlots;
static_assert(sizeof(Slots) == 40 && offsetof(Slots, ids) == 20);  // kiln-game-value: not a game value: KilnItemsPerkSlots ABI
constexpr uint32_t Count = 5;
constexpr uint32_t Mask = (1u << Count) - 1;

const KilnApi* api;
KilnOwner owner;
using Find = const void*(KILN_CALL*)(uint32_t id, uintptr_t registry);
Find find_perk;
struct Layout {
    uintptr_t armor, damage, equip;
    size_t stack_entity, item, entity, registry, ids;
} layout{};
kiln::MidHook2 armor_hook, damage_hook, equip_hook;
bool installed = false, install_failed = false;  // tick thread, installation is attempted once per world
struct Entry {
    Slots slots;
    // Clearing an override over an empty default must retire its cached impact too.
    uint32_t retire;
};
std::shared_mutex mutex;
std::unordered_map<uint32_t, Entry> entries;
std::atomic<uintptr_t> registry{};
uint64_t epoch = 0;
uint32_t steps = 0;

KilnStr str(const char* s) { return {s, std::strlen(s)}; }

// The capability row. The core's own report is the sigdb feature alone, so kiln.items lowers it wherever every write
// is refused (Capabilities.Is then agrees with Items.PerkWriteAvailable); a later report of this owner replaces it.
void report(uint32_t state, uint32_t reason, const char* why) {
    const auto* caps = api && api->service
                           ? static_cast<const KilnCapsApi*>(api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION))
                           : nullptr;
    if (caps && caps->report) caps->report(owner, str("items.gear.perks"), state, reason, str(why));
}

template <typename T> T load(uintptr_t ptr, size_t offset) {
    T value{};
#ifdef _WIN32
    __try {
#endif
        std::memcpy(&value, reinterpret_cast<const void*>(ptr + offset), sizeof value);
#ifdef _WIN32
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return {}; // no proof of the type, entity or registry, so use the game value
    }
#endif
    return value;
}

// Jobs retain a PerkRegistry pointer and their item entity. A worker never calls a managed mod or writes
// through a game pointer. It takes a single copy of one row and checks the still-live stamp before using it.
bool get(uintptr_t reg, uint32_t entity, uint32_t item, Entry& out) {
    if (!reg || !entity || !item) return false;
    std::shared_lock lock(mutex);
    // Check the registry and stamp while holding the row lock. A writer can replace the
    // registry contents between the fast-path check at a consumer and this lookup.
    if (reg != registry.load()) return false;
    const auto it = entries.find(entity);
    if (it == entries.end() || it->second.slots.item != item || instances_peek(entity) != it->second.slots.stamp ||
        epoch != instances_epoch()) return false;
    out = it->second;
    return true;
}

// Two calls to PerkRegistryFind. ECX is the current slot's ID, RDX the registry. Both loops already
// stop at PerkContainerNew.unlockedPerks. The type's ID array stays read-only, even on worker threads.
void choose(KilnRegisters& r, uintptr_t instance) {
    if (!instance || !r.rdx || r.rbx >= Count || r.rdx != registry.load()) return;
    Entry row;
    if (get(r.rdx, load<uint32_t>(instance, layout.entity), load<uint32_t>(instance, layout.item), row) &&
        (row.slots.mask & (1u << r.rbx))) r.rcx = row.slots.ids[r.rbx];
}

void armor(KilnRegisters& r) {
    // The stack's item pair is the same {type, entity} pair as in the used item entry.
    choose(r, r.rsp + layout.stack_entity - layout.entity);
}

void damage(KilnRegisters& r) { choose(r, r.r15); }

// The game compares EBX with the installed impact's ID before calling PerkRegistryFind. If the new ID
// is zero its fast path would leave the old impact alive. Treat just this iteration as locked to have
// the game retire it. ESI reloads from the actual perk container on every iteration.
void equip(KilnRegisters& r) {
    if (!registry.load() || !r.r13 || !r.r15 || r.r14 >= Count || r.r14 >= r.rsi) return;
    Entry row;
    if (!get(load<uintptr_t>(r.r15, layout.registry), load<uint32_t>(r.r13, layout.entity),
             load<uint32_t>(r.r13, layout.item), row)) return;
    const uint32_t bit = 1u << r.r14;
    if (row.slots.mask & bit) r.rbx = row.slots.ids[r.r14];
    else if (!(row.retire & bit)) return;
    if (!r.rbx) r.rsi = r.r14;
}

bool install() {
    if (installed) return true;
    if (armor_hook.install_checked(api, owner, layout.armor, &armor, "items/PerkArmor") &&
        damage_hook.install_checked(api, owner, layout.damage, &damage, "items/PerkDamage") &&
        equip_hook.install_checked(api, owner, layout.equip, &equip, "items/PerkEquip")) {
        installed = true;
        items_log(KILN_LOG_INFO, "items.gear.perks: installed equipment, armor and damage hooks");
        return true;
    }
    armor_hook.revoke();
    damage_hook.revoke();
    equip_hook.revoke();
    install_failed = true;
    items_log(KILN_LOG_ERROR, "items.gear.perks: could not install all three hooks, overrides off until the next world");
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the three perk links could not be installed, off until the next world");
    return false;
}

bool addresses() {
    auto address = [](const char* key, uintptr_t& v) { return api->symbol(str(key), &v) == KILN_OK && v; };
    auto constant = [](const char* key, size_t& value) {
        int64_t v = 0;
        if (api->constant(str(key), &v) != KILN_OK || v < 0 || v > 4096) return false;
        value = static_cast<size_t>(v);
        return true;
    };
    uintptr_t find = 0;
    size_t delta = 0;
    if (!address("items/PerkRegistryFind", find) || !address("items/PerkArmor", layout.armor) ||
        !address("items/PerkDamage", layout.damage) || !address("items/PerkEquip", layout.equip) ||
        !constant("items/ArmorSlot.pide", layout.stack_entity) ||
        !constant("items/PerkSlots.item", layout.item) || !constant("items/PerkSlots.pide", layout.entity) ||
        !constant("items/PerkSlots.registry", layout.registry) ||
        !constant("items/PerkSlots.ids", layout.ids) || !constant("items/PerkSlots.delta", delta) ||
        layout.entity != layout.item + sizeof(uint32_t) || layout.stack_entity < layout.entity ||
        layout.ids != delta + 24) return false;  // kiln-game-value: sigdb items/PerkEquip uses cache + 0x18 as the loop base.
    find_perk = reinterpret_cast<Find>(find);
    return true;
}

KilnResult validate(uintptr_t reg, const Slots& row) {
#ifdef _WIN32
    __try {
#endif
        for (uint32_t i = 0; i < Count; ++i) {
            if ((row.mask & (1u << i)) && row.ids[i] && !find_perk(row.ids[i], reg)) return KILN_ERR_INVALID_ARGUMENT;
        }
#ifdef _WIN32
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return KILN_ERR_UNAVAILABLE;
    }
#endif
    return KILN_OK;
}

struct Context {
    uintptr_t world;
    uintptr_t reg;
};
enum class Access { Read, Write, Probe };

// The probe has no side effects. Require the same world, registries and layout as an actual
// operation. Only writes need the checked hook service. A read can still show live defaults.
KilnResult ready(Context& ctx, Access access) {
    if (!find_perk || !api->on_tick_thread || !api->singleton) return KILN_ERR_UNAVAILABLE;
    if (!api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!instances_on() || !gear_perk_layout(static_cast<uint32_t>(layout.ids))) return KILN_ERR_UNAVAILABLE;
    if (access != Access::Read && !installed) {
        const auto* hooks = kiln::hooks_v2(api);
        if (install_failed || !hooks || hooks->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(hooks->mid2_checked) ||
            !hooks->mid2_checked || !hooks->revoke) return KILN_ERR_UNAVAILABLE;
    }
    ctx.world = items_server_world();
    if (!ctx.world || !(ctx.reg = api->singleton(ctx.world, str("PerkRegistry")))) return KILN_ERR_UNAVAILABLE;
    // Reads and writes acquire these through gear_read_with_defaults. The probe has no item to read.
    if (access == Access::Probe && (!api->singleton(ctx.world, str("g38_items::ItemRegistry")) ||
                                    !api->singleton(ctx.world, str("impact::AttributeRegistry"))))
        return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

KilnResult current(uint32_t entity, uint32_t stamp, Slots& out, Context& ctx, Access access) {
    if (!entity || !stamp) return KILN_ERR_INVALID_ARGUMENT;
    const auto rc = ready(ctx, access);
    if (rc != KILN_OK) return rc;
    if (instances_peek(entity) != stamp) return KILN_ERR_NOT_FOUND;
    KilnItemsGearState state{};
    const auto result = gear_read_with_defaults(entity, stamp, &state, out.ids);
    if (result != KILN_OK) return result;
    if (!state.item || !(state.flags & KILN_ITEMS_GEAR_HAS_PERKS)) return KILN_ERR_NOT_FOUND;
    if (state.available > Count || state.unlocked > state.available) return KILN_ERR_UNAVAILABLE;
    out.size = sizeof out;
    out.entity = entity;
    out.stamp = stamp;
    out.item = state.item;
    return KILN_OK;
}

void reset_locked() {
    registry.store(0);
    entries.clear();
    epoch = instances_epoch();
    steps = 0;
}
}  // namespace

void perks_resolve(const KilnApi* a, KilnOwner plugin) {
    api = a;
    owner = plugin;
    find_perk = nullptr;
    KilnBuildInfo b{};
    b.size = sizeof b;
    if (!api->feature(str("items.gear.perks"))) return;  // the core's feature row already says why
    const char* why = nullptr;
    uint32_t reason = KILN_CAP_REASON_POLICY;
    if (!api->build_info || api->build_info(&b) != KILN_OK || !b.verified || !b.hooks_enabled)
        why = "needs a verified game build with hooks on";
    else if (!api->feature(str("qualified/items.gear.perks")))
        why = "this game build's record does not qualify items.gear.perks";
    else if (!addresses()) {
        why = "the three consumers, the registry call or the item and cache offsets do not agree";
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
    }
    if (why) {
        items_log(KILN_LOG_WARN, "items.gear.perks: off, %s", why);
        report(KILN_CAP_UNAVAILABLE, reason, why);
    }
}

void perks_world_reset() {
    std::unique_lock lock(mutex);
    // a failed install is retried in the next world, so its row comes back with it
    if (install_failed) report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    install_failed = false;
    reset_locked();
}

void perks_pre() {
    if (!registry.load()) return;
    std::unique_lock lock(mutex);
    if (epoch != instances_epoch()) return reset_locked();
    if (++steps < 120) return;
    steps = 0;
    std::erase_if(entries, [](const auto& p) { return instances_peek(p.first) != p.second.slots.stamp; });
    if (entries.empty()) registry.store(0);
}

KilnResult KILN_CALL perk_slots_read(KilnEntity entity, uint32_t stamp, Slots* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    Slots result{};
    Context ctx{};
    const auto rc = current(entity, stamp, result, ctx, Access::Read);
    if (rc != KILN_OK) return rc;
    Entry row;
    if (get(ctx.reg, entity, result.item, row) && row.slots.stamp == stamp) {
        result.mask = row.slots.mask;
        for (uint32_t i = 0; i < Count; ++i)
            if (result.mask & (1u << i)) result.ids[i] = row.slots.ids[i];
    }
    if (instances_peek(entity) != stamp) return KILN_ERR_NOT_FOUND;
    result.size = out->size;
    *out = result;
    return KILN_OK;
}

KilnResult KILN_CALL perk_slots_write(KilnOwner, const Slots* input) {
    Context ctx{};
    if (!input) return ready(ctx, Access::Probe);
    if (input->size < sizeof *input) return KILN_ERR_INVALID_ARGUMENT;
    const Slots request = *input;
    if (!request.item || (request.mask & ~Mask)) return KILN_ERR_INVALID_ARGUMENT;
    Slots defaults{};
    const auto rc = current(request.entity, request.stamp, defaults, ctx, Access::Write);
    if (rc != KILN_OK) return rc;
    if (defaults.item != request.item) return KILN_ERR_NOT_FOUND;
    const auto checked = validate(ctx.reg, request);
    if (checked != KILN_OK) return checked;
    if (request.mask && !install()) return KILN_ERR_UNAVAILABLE;

    // Validation and installing the hooks can take time. Do not publish a request whose
    // target vanished in the meantime, or clear another world's rows for a stale registry.
    if (ctx.world != items_server_world() || ctx.reg != api->singleton(ctx.world, str("PerkRegistry")))
        return KILN_ERR_UNAVAILABLE;
    std::unique_lock lock(mutex);
    if (instances_peek(request.entity) != request.stamp) return KILN_ERR_NOT_FOUND;
    if (epoch != instances_epoch() || registry.load() != ctx.reg) reset_locked();
    auto it = entries.find(request.entity);
    Entry next{request, 0};
    if (it != entries.end() && it->second.slots.stamp == request.stamp) {
        const auto& prior = it->second;
        for (uint32_t i = 0; i < Count; ++i) {
            const auto bit = 1u << i;
            if (!(request.mask & bit) && !defaults.ids[i] && ((prior.retire | prior.slots.mask) & bit)) next.retire |= bit;
        }
    }
    if (next.slots.mask || next.retire) {
        entries.insert_or_assign(request.entity, next);
        registry.store(ctx.reg);
    } else if (it != entries.end()) {
        entries.erase(it);
        if (entries.empty()) registry.store(0);
    }
    return KILN_OK;
}
}  // namespace kitems
