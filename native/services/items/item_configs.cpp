// SPDX-License-Identifier: MIT
// gate: binder itemState (per-instance item impact config and base-buff overrides, without mutating ItemInfo)
// gate: raw-function Four verified mid hooks on server/hosted worlds: ApplyItemConfigs writes typed per-copy values into
// the initialized ImpactInstance buffer; EquipImpactSlot triggers a clean retire+respawn when an equipped copy's config
// revision changes; ApplyBuffDuration overrides BuffDuration (0xbee6d4a9); ApplyBuffSpawn records buffEntity -> pide.
#include "item_configs.h"
#include "gear.h"
#include "instances.h"
#include "item_configs_logic.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"

#ifdef _WIN32
#include <windows.h>
#endif
#include <atomic>
#include <cstring>

namespace kitems {
void items_log(int level, const char* fmt, ...);
uintptr_t items_server_world();

namespace {

using LookupFn = void*(KILN_CALL*)(uintptr_t impact_system, uint32_t impact_id);

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
LookupFn g_lookup = nullptr;

struct Layout {
    uintptr_t apply_site = 0;
    uintptr_t equip_site = 0;
    uintptr_t buff_dur_site = 0;
    uintptr_t buff_spawn_site = 0;
    size_t entry_item = 0;
    size_t entry_pide = 0;
    size_t entry_ammo_stride = 0;
    size_t init_impact = 0;
    size_t init_system = 0;
    size_t impact_id = 0;
    size_t inst_owner = 0;
    size_t inst_data = 0;
    size_t inst_data_size = 0;
    size_t inst_flags = 0;
    size_t inst_scaled_base = 0;
    size_t inst_scaled_id = 0;
    size_t inst_scaled_count = 0;
    size_t slot_pide = 0;
    size_t slot_impact = 0;
    size_t slot_registry = 0;
    size_t buff_item = 0;
    size_t buff_pide = 0;
    size_t buff_item_reg = 0;
    size_t buff_dur_stack = 0;  // 0 on dedicated server (duration in rdi); nonzero on hosted client ([rsp + stack])
} g_l{};

kiln::MidHook2 g_apply_hook, g_equip_hook, g_buff_dur_hook, g_buff_spawn_hook;
bool g_installed = false, g_install_failed = false;

cfg::ConfigTable g_table;
std::atomic<uintptr_t> g_impact_system{0};
std::atomic<uintptr_t> g_perk_registry{0};
std::atomic<uintptr_t> g_item_registry{0};
uint32_t g_steps = 0;

KilnStr str(const char* s) { return {s, std::strlen(s)}; }

void report(uint32_t state, uint32_t reason, const char* why) {
    const auto* caps = g_api && g_api->service
                           ? static_cast<const KilnCapsApi*>(g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION))
                           : nullptr;
    if (caps && caps->report) caps->report(g_owner, str("items.gear.configs"), state, reason, str(why));
}

template <typename T>
bool load_safe(uintptr_t ptr, size_t offset, T& out) noexcept {
    if (!ptr) return false;
#ifdef _WIN32
    __try {
#endif
        std::memcpy(&out, reinterpret_cast<const void*>(ptr + offset), sizeof out);
        return true;
#ifdef _WIN32
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#endif
}

template <typename T>
bool store_safe(uintptr_t ptr, size_t offset, const T& val) noexcept {
    if (!ptr) return false;
#ifdef _WIN32
    __try {
#endif
        std::memcpy(reinterpret_cast<void*>(ptr + offset), &val, sizeof val);
        return true;
#ifdef _WIN32
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#endif
}

void* lookup_instance_safe(uintptr_t sys, uint32_t id) noexcept {
    if (!g_lookup || !sys || !id) return nullptr;
#ifdef _WIN32
    __try {
#endif
        return g_lookup(sys, id);
#ifdef _WIN32
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
#endif
}

bool apply_overrides_safe(uint8_t* inst, uint8_t* data, size_t data_size, const uint8_t* vars, uint32_t var_count,
                          const KilnItemsConfigOverride* entries, uint32_t count) noexcept {
#ifdef _WIN32
    __try {
#endif
        cfg::apply_to_instance(inst, data, data_size, vars, var_count, g_l.inst_scaled_base, g_l.inst_scaled_id,
                               g_l.inst_scaled_count, entries, count);
        return true;
#ifdef _WIN32
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#endif
}

// Mid hook at items/ApplyItemConfigs (after usedItem impactValues/blockSetup/scaledCostSetup and ammo impactValues).
// r13 = usedItemEntry*, rbx = initCtx*, rsi = &program->variables (BlobArray<ImpactVariable>).
void on_apply_item_configs(KilnRegisters& r) {
    const uintptr_t want_sys = g_impact_system.load(std::memory_order_acquire);
    if (!want_sys || !r.rbx || !r.r13 || !r.rsi) return;
    uintptr_t sys = 0;
    if (!load_safe(r.rbx, g_l.init_system, sys) || sys != want_sys) return;

    uint32_t used_item = 0, used_pide = 0, ammo_item = 0, ammo_pide = 0;
    if (!load_safe(r.r13, g_l.entry_item, used_item) || !load_safe(r.r13, g_l.entry_pide, used_pide)) return;
    (void)load_safe(r.r13, g_l.entry_ammo_stride + g_l.entry_item, ammo_item);
    (void)load_safe(r.r13, g_l.entry_ammo_stride + g_l.entry_pide, ammo_pide);

    const uint64_t cur_epoch = instances_epoch();
    KilnItemsConfigState used_state{}, ammo_state{};
    const bool have_used = used_pide != 0 && g_table.lookup_live(used_pide, used_item, cur_epoch, &instances_peek, used_state);
    const bool have_ammo = ammo_pide != 0 && g_table.lookup_live(ammo_pide, ammo_item, cur_epoch, &instances_peek, ammo_state);
    const bool check_buff = g_table.has_pending_buffs();
    if (!have_used && !have_ammo && !check_buff) return;

    uintptr_t impact_comp = 0;
    uint32_t impact_id = 0;
    if (!load_safe(r.rbx, g_l.init_impact, impact_comp) || !load_safe(impact_comp, g_l.impact_id, impact_id) || !impact_id)
        return;

    uint8_t* inst = static_cast<uint8_t*>(lookup_instance_safe(sys, impact_id));
    if (!inst) return;
    const uintptr_t inst_addr = reinterpret_cast<uintptr_t>(inst);
    uint8_t flags = 0;
    uint32_t owner_entity = 0;
    uintptr_t data_ptr = 0;
    uint64_t data_size = 0;
    if (!load_safe(inst_addr, g_l.inst_flags, flags) || (flags & 0x08u) != 0) return;  // stopped
    if (!load_safe(inst_addr, g_l.inst_owner, owner_entity)) return;
    if (!load_safe(inst_addr, g_l.inst_data, data_ptr) || !load_safe(inst_addr, g_l.inst_data_size, data_size)) return;

    KilnItemsConfigState buff_state{};
    const bool have_buff =
        check_buff && owner_entity != 0 &&
        g_table.lookup_buff_overrides(owner_entity, used_item, used_pide, cur_epoch, &instances_peek, buff_state);
    if (sys != g_impact_system.load(std::memory_order_acquire) || cur_epoch != instances_epoch()) return;
    if (!have_buff && have_used && owner_entity != 0 && used_state.revision != 0)
        g_table.record_impact_applied(owner_entity, used_pide, used_state.revision, used_state.stamp, cur_epoch);

    const bool apply_used = !have_buff && have_used && used_state.count > 0;
    const bool apply_ammo = have_ammo && ammo_state.count > 0;
    const bool apply_buff = have_buff && buff_state.count > 0;
    if ((!apply_used && !apply_ammo && !apply_buff) || !data_ptr || data_size == 0 || data_size > 1048576u) return;

    int32_t rel_vars = 0;
    uint32_t var_count = 0;
    if (!load_safe(r.rsi, 0, rel_vars) || !load_safe(r.rsi, 4, var_count) || rel_vars == 0 || var_count == 0 ||
        var_count > 4096u)
        return;
    const auto* vars = reinterpret_cast<const uint8_t*>(r.rsi + static_cast<intptr_t>(rel_vars));
    auto* data = reinterpret_cast<uint8_t*>(data_ptr);

    if (apply_used)
        apply_overrides_safe(inst, data, static_cast<size_t>(data_size), vars, var_count, used_state.entries,
                             used_state.count);
    if (apply_buff)
        apply_overrides_safe(inst, data, static_cast<size_t>(data_size), vars, var_count, buff_state.entries,
                             buff_state.count);
    if (apply_ammo)
        apply_overrides_safe(inst, data, static_cast<size_t>(data_size), vars, var_count, ammo_state.entries,
                             ammo_state.count);
}

// Mid hook at items/EquipImpactSlot: cmp dword [rsi + 0xc], eax (active.pide vs desired.pide).
// If the active equipped item has a newer config revision, flip eax so the game cleanly retires and respawns the slot.
void on_equip_impact_slot(KilnRegisters& r) {
    const uintptr_t want_reg = g_perk_registry.load(std::memory_order_acquire);
    if (!want_reg || !r.rsi || !r.r14 || !r.r15) return;
    uintptr_t reg = 0;
    if (!load_safe(r.r14, g_l.slot_registry, reg) || reg != want_reg) return;
    const uint32_t desired_pide = static_cast<uint32_t>(r.rax);
    if (!desired_pide) return;
    uint32_t active_pide = 0, active_impact = 0, desired_item = 0;
    if (!load_safe(r.rsi, g_l.slot_pide, active_pide) || active_pide != desired_pide) return;
    if (!load_safe(r.rsi, g_l.slot_impact, active_impact) || !active_impact) return;
    if (!load_safe(r.r15, g_l.entry_item, desired_item) || !desired_item) return;
    if (g_table.needs_equip_restart(desired_pide, desired_item, active_impact, instances_epoch(), &instances_peek))
        r.rax = static_cast<uint64_t>(desired_pide ^ 1u);
}

// Mid hook at items/ApplyBuffDuration: overrides BuffDuration (0xbee6d4a9, int64 nanoseconds) for a stamped item copy.
void on_apply_buff_duration(KilnRegisters& r) {
    const uintptr_t want_reg = g_item_registry.load(std::memory_order_acquire);
    if (!want_reg || !r.r12) return;
    uintptr_t reg = 0;
    if (!load_safe(r.r12, g_l.buff_item_reg, reg) || reg != want_reg) return;
    uint32_t item = 0, pide = 0;
    if (!load_safe(r.r12, g_l.buff_item, item) || !load_safe(r.r12, g_l.buff_pide, pide) || !item || !pide) return;
    KilnItemsConfigState st{};
    if (!g_table.lookup_live(pide, item, instances_epoch(), &instances_peek, st) || st.count == 0) return;
    int64_t dur_ns = 0;
    if (!cfg::extract_buff_duration_ns(st.entries, st.count, dur_ns)) return;
    if (g_l.buff_dur_stack == 0)
        r.rdi = static_cast<uint64_t>(dur_ns);
    else
        (void)store_safe(r.rsp, g_l.buff_dur_stack, dur_ns);
}

// Mid hook at items/ApplyBuffSpawn: ebx = newly spawned buff entity ID, r12 = ApplyBuffContext*.
void on_apply_buff_spawn(KilnRegisters& r) {
    const uintptr_t want_reg = g_item_registry.load(std::memory_order_acquire);
    const uint32_t buff_entity = static_cast<uint32_t>(r.rbx);
    if (!want_reg || !buff_entity || !r.r12) return;
    uintptr_t reg = 0;
    if (!load_safe(r.r12, g_l.buff_item_reg, reg) || reg != want_reg) return;
    uint32_t item = 0, pide = 0;
    if (!load_safe(r.r12, g_l.buff_item, item) || !load_safe(r.r12, g_l.buff_pide, pide)) return;
    g_table.record_buff_spawn(buff_entity, pide, item, instances_epoch(), &instances_peek);
}

bool install() {
    if (g_installed) return true;
    if (g_apply_hook.install_checked(g_api, g_owner, g_l.apply_site, &on_apply_item_configs, "items/ApplyItemConfigs") &&
        g_equip_hook.install_checked(g_api, g_owner, g_l.equip_site, &on_equip_impact_slot, "items/EquipImpactSlot") &&
        g_buff_dur_hook.install_checked(g_api, g_owner, g_l.buff_dur_site, &on_apply_buff_duration,
                                        "items/ApplyBuffDuration") &&
        g_buff_spawn_hook.install_checked(g_api, g_owner, g_l.buff_spawn_site, &on_apply_buff_spawn,
                                          "items/ApplyBuffSpawn")) {
        g_installed = true;
        items_log(KILN_LOG_INFO,
                  "items.gear.configs: installed apply, equip-slot restart, buff-duration and buff-spawn hooks");
        return true;
    }
    g_apply_hook.revoke();
    g_equip_hook.revoke();
    g_buff_dur_hook.revoke();
    g_buff_spawn_hook.revoke();
    g_install_failed = true;
    items_log(KILN_LOG_ERROR,
              "items.gear.configs: could not install all four hooks, per-copy item config overrides off until next world");
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
           "the four item-config links could not be installed, off until the next world");
    return false;
}

bool addresses(uint32_t side) {
    auto addr = [](const char* key, uintptr_t& v) { return g_api->symbol(str(key), &v) == KILN_OK && v != 0; };
    auto cst = [](const char* key, size_t& v, int64_t max_v = 4096) {
        int64_t raw = 0;
        if (g_api->constant(str(key), &raw) != KILN_OK || raw < 0 || raw > max_v) return false;
        v = static_cast<size_t>(raw);
        return true;
    };
    uintptr_t lookup = 0;
    size_t ammo_info = 0, vars_off = 0, info_impact_values = 0;
    if (!addr("items/ApplyItemConfigs", g_l.apply_site) || !addr("items/EquipImpactSlot", g_l.equip_site) ||
        !addr("items/ApplyBuffDuration", g_l.buff_dur_site) || !addr("items/ApplyBuffSpawn", g_l.buff_spawn_site) ||
        !addr("items/ImpactInstanceLookup", lookup) ||
        !cst("items/PerkSlots.item", g_l.entry_item) || !cst("items/CfgEntry.pide", g_l.entry_pide) ||
        !cst("items/CfgEntry.ammoInfo", ammo_info) || !cst("items/CfgProgram.vars", vars_off) ||
        !cst("items/CfgInit.impact", g_l.init_impact) || !cst("items/CfgInit.system", g_l.init_system) ||
        !cst("items/CfgImpact.id", g_l.impact_id) || !cst("items/CfgInfo.impactValues", info_impact_values) ||
        !cst("items/CfgInst.owner", g_l.inst_owner) || !cst("items/CfgInst.data", g_l.inst_data) ||
        !cst("items/CfgInst.dataSize", g_l.inst_data_size) || !cst("items/CfgInst.flags", g_l.inst_flags) ||
        !cst("items/CfgInst.scaledBase", g_l.inst_scaled_base) || !cst("items/CfgInst.scaledId", g_l.inst_scaled_id) ||
        !cst("items/CfgInst.scaledCount", g_l.inst_scaled_count) || !cst("items/CfgSlot.pide", g_l.slot_pide) ||
        !cst("items/CfgSlot.impact", g_l.slot_impact) || !cst("items/PerkSlots.registry", g_l.slot_registry) ||
        !cst("items/BuffCtx.item", g_l.buff_item) || !cst("items/BuffCtx.itemReg", g_l.buff_item_reg))
        return false;
    if (g_l.entry_pide != g_l.entry_item + 4 || ammo_info <= 0x18 || vars_off == 0 ||
        g_l.inst_scaled_id < g_l.inst_scaled_base || g_l.inst_scaled_id - g_l.inst_scaled_base + 4 > cfg::kScaledStride)
        return false;
    // kiln-game-value: sigdb items/CfgEntry.ammoInfo is checked against the used ItemInfo pointer at +0x18 and the measured 40-byte stride below.
    g_l.entry_ammo_stride = ammo_info - 0x18;
    g_l.buff_pide = g_l.buff_item + 4;         // ItemInstanceInfo: item at +0x08, pide at +0x0c => +4 in BuffCtx
    // Accept only the layouts measured in item_configs_sigdb_test.py. The two earliest
    // images on each side have a different ItemInfo offset, but identical instance fields.
    if ((info_impact_values != 1528 && info_impact_values != 1532) || vars_off != offsetof(kab::ProgramHeader, layout) ||
        g_l.init_impact != 0x70 || g_l.init_system != 0xe0 || g_l.impact_id != 0x14 ||
        g_l.inst_owner != 8 || g_l.inst_data != kab::Engine::inst_data || g_l.inst_data_size != kab::Engine::inst_data_size ||
        g_l.inst_flags != 0x1f2 ||
        g_l.inst_scaled_base != 0x168 || g_l.inst_scaled_count != g_l.inst_scaled_base + cfg::kScaledStride * cfg::kScaledMax ||
        g_l.inst_scaled_id != g_l.inst_scaled_base + 12 || g_l.slot_registry != 0x78 ||
        g_l.slot_pide != 12 || g_l.slot_impact != 20 || g_l.entry_ammo_stride != 40 || g_l.entry_item != 8 ||
        g_l.buff_item != 16 || g_l.buff_item_reg != 0xc8) return false;
    if (side == KILN_SIDE_CLIENT) {
        if (!cst("items/BuffDur.stack", g_l.buff_dur_stack, 512) || g_l.buff_dur_stack != 88) return false;
    } else if (side != KILN_SIDE_SERVER) return false;
    g_lookup = reinterpret_cast<LookupFn>(lookup);
    return true;
}

struct Context {
    uintptr_t world = 0;
    uintptr_t impact_sys = 0;
    uintptr_t perk_reg = 0;
    uintptr_t item_reg = 0;
};

enum class Access { Read, Write, Probe };

KilnResult ready(Context& ctx, Access access) {
    if (!g_lookup || !g_api || !g_api->on_tick_thread || !g_api->singleton) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!instances_on() || !gear_read_ready()) return KILN_ERR_UNAVAILABLE;
    if (access != Access::Read && !g_installed) {
        const auto* hooks = kiln::hooks_v2(g_api);
        if (g_install_failed || !hooks ||
            hooks->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(hooks->mid2_checked) ||
            !hooks->mid2_checked || !hooks->revoke)
            return KILN_ERR_UNAVAILABLE;
    }
    ctx.world = items_server_world();
    if (!ctx.world) return KILN_ERR_UNAVAILABLE;
    ctx.impact_sys = g_api->singleton(ctx.world, str("impact::ImpactSystem"));
    ctx.perk_reg = g_api->singleton(ctx.world, str("PerkRegistry"));
    ctx.item_reg = g_api->singleton(ctx.world, str("g38_items::ItemRegistry"));
    if (!ctx.impact_sys || !ctx.perk_reg || !ctx.item_reg) return KILN_ERR_UNAVAILABLE;
    if (access == Access::Probe && !g_api->singleton(ctx.world, str("impact::AttributeRegistry")))
        return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

void clear_singletons() {
    g_impact_system.store(0, std::memory_order_release);
    g_perk_registry.store(0, std::memory_order_release);
    g_item_registry.store(0, std::memory_order_release);
}

// A registry can be replaced before the world-reset notification. Invalidate on
// reads too, or the keeper can mistake the old snapshot for a completed restore.
void invalidate_replaced_context(const Context& ctx) {
    const auto sys = g_impact_system.load(std::memory_order_acquire);
    if (sys && (sys != ctx.impact_sys || g_perk_registry.load(std::memory_order_relaxed) != ctx.perk_reg ||
                g_item_registry.load(std::memory_order_relaxed) != ctx.item_reg)) {
        clear_singletons();
        g_table.reset(instances_epoch());
    }
}

void publish_singletons(const Context& ctx) {
    g_impact_system.store(ctx.impact_sys, std::memory_order_release);
    g_perk_registry.store(ctx.perk_reg, std::memory_order_release);
    g_item_registry.store(ctx.item_reg, std::memory_order_release);
}

}  // namespace

void item_configs_resolve(const KilnApi* a, KilnOwner plugin) {
    g_api = a;
    g_owner = plugin;
    g_lookup = nullptr;
    g_l = Layout{};
    KilnBuildInfo b{};
    b.size = sizeof b;
    if (!g_api || !g_api->feature(str("items.gear.configs"))) return;
    const char* why = nullptr;
    uint32_t reason = KILN_CAP_REASON_POLICY;
    if (!g_api->build_info || g_api->build_info(&b) != KILN_OK || !b.verified || !b.hooks_enabled)
        why = "needs a verified game build with hooks on";
    else if (!g_api->feature(str("qualified/items.gear.configs")))
        why = "this game build's record does not qualify items.gear.configs";
    else if (!addresses(b.side)) {
        why = "the item-config hooks, lookup or struct offsets did not resolve cleanly";
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
    }
    if (why) {
        items_log(KILN_LOG_WARN, "items.gear.configs: off, %s", why);
        report(KILN_CAP_UNAVAILABLE, reason, why);
    }
}

void item_configs_world_reset() {
    if (g_install_failed) report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    g_install_failed = false;
    clear_singletons();
    g_table.reset(instances_epoch());
    g_steps = 0;
}

void item_configs_pre() {
    if (!g_impact_system.load(std::memory_order_relaxed)) return;
    const uint64_t cur_epoch = instances_epoch();
    if (g_table.epoch() != cur_epoch) {
        clear_singletons();
        g_table.reset(cur_epoch);
        g_steps = 0;
        return;
    }
    if (++g_steps < 120) return;
    g_steps = 0;
    g_table.prune(cur_epoch, &instances_peek);
    if (g_table.empty()) clear_singletons();
}

KilnResult KILN_CALL item_configs_read(KilnEntity entity, uint32_t stamp, KilnItemsConfigState* out) {
    if (!out || out->size < sizeof(KilnItemsConfigState) || !entity || !stamp) return KILN_ERR_INVALID_ARGUMENT;
    Context ctx{};
    const KilnResult rc = ready(ctx, Access::Read);
    if (rc != KILN_OK) return rc;
    invalidate_replaced_context(ctx);
    if (instances_peek(entity) != stamp) return KILN_ERR_NOT_FOUND;
    KilnItemsGearState gs{};
    const KilnResult gr = gear_read(entity, stamp, &gs);
    if (gr != KILN_OK) return gr;
    if (!gs.item) return KILN_ERR_NOT_FOUND;

    const uint32_t out_size = out->size;
    KilnItemsConfigState result{};
    if (!g_table.read(entity, stamp, gs.item, instances_epoch(), result)) {
        result.entity = entity;
        result.stamp = stamp;
        result.item = gs.item;
        result.count = 0;
        result.revision = 0;
    }
    if (instances_peek(entity) != stamp) return KILN_ERR_NOT_FOUND;
    result.size = out_size;
    *out = result;
    return KILN_OK;
}

KilnResult KILN_CALL item_configs_write(KilnOwner, const KilnItemsConfigState* input) {
    Context ctx{};
    if (!input) return ready(ctx, Access::Probe);
    if (input->size != sizeof(KilnItemsConfigState)) return KILN_ERR_INVALID_ARGUMENT;
    const KilnItemsConfigState req = *input;
    if (!cfg::validate_request(req)) return KILN_ERR_INVALID_ARGUMENT;

    const KilnResult rc = ready(ctx, Access::Write);
    if (rc != KILN_OK) return rc;
    if (instances_peek(req.entity) != req.stamp) return KILN_ERR_NOT_FOUND;
    KilnItemsGearState gs{};
    const KilnResult gr = gear_read(req.entity, req.stamp, &gs);
    if (gr != KILN_OK) return gr;
    if (!gs.item || gs.item != req.item) return KILN_ERR_NOT_FOUND;

    if (req.count > 0 && !install()) return KILN_ERR_UNAVAILABLE;

    if (ctx.world != items_server_world() ||
        ctx.impact_sys != g_api->singleton(ctx.world, str("impact::ImpactSystem")) ||
        ctx.perk_reg != g_api->singleton(ctx.world, str("PerkRegistry")) ||
        ctx.item_reg != g_api->singleton(ctx.world, str("g38_items::ItemRegistry")))
        return KILN_ERR_UNAVAILABLE;
    if (instances_peek(req.entity) != req.stamp) return KILN_ERR_NOT_FOUND;

    const uint64_t cur_epoch = instances_epoch();
    invalidate_replaced_context(ctx);
    const KilnResult wr = g_table.write(req, cur_epoch);
    if (wr != KILN_OK) return wr;
    if (g_table.empty()) clear_singletons();
    else publish_singletons(ctx);
    return KILN_OK;
}

}  // namespace kitems
