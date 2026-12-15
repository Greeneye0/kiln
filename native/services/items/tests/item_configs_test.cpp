// SPDX-License-Identifier: MIT
// Tests the production item_configs.cpp + item_configs_logic.h table and all four MidHook2 handlers
// (ApplyItemConfigs, EquipImpactSlot, ApplyBuffDuration, ApplyBuffSpawn) in dedicated and hosted modes.
#include "../gear.h"
#include "../item_configs.h"
#include "../item_configs_logic.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <string>
#include <thread>
#include <vector>

namespace {
using namespace kitems;
using State = KilnItemsConfigState;
using Override = KilnItemsConfigOverride;

int g_checks = 0;
#define CHECK(x)                                                                          \
    do {                                                                                  \
        ++g_checks;                                                                       \
        if (!(x)) {                                                                       \
            std::fprintf(stderr, "FAIL %d: %s\n", __LINE__, #x);                          \
            std::abort();                                                                 \
        }                                                                                 \
    } while (0)

KilnApi host{};
KilnHooksApi hooks{};
KilnCapsApi caps{};

int cap_reports = 0;
uint32_t cap_state = KILN_CAP_AVAILABLE, cap_reason = KILN_CAP_REASON_NONE;
bool on_tick = true, verified = true, qualified = true, enabled = true, hosted = false;
bool missing_sym = false, hooks_enabled = true, instances_live = true;
bool wrong_layout = false, gear_reader = true;
bool have_impact_sys = true, have_perk_reg = true, have_item_reg = true, have_attr_reg = true;
uint64_t g_epoch = 1;
uintptr_t g_world = 100;
uintptr_t g_sys = 0x1000, g_perk_reg = 0x2000, g_item_reg = 0x3000, g_attr_reg = 0x4000;
int g_installs = 0, g_revokes = 0;
uintptr_t g_fail_site = 0;

constexpr uint32_t kSwordType = 1133;
constexpr uint32_t kPouchType = 2244;
constexpr uint32_t kAmmoType = 3355;
constexpr uint32_t kSwordA = 2002;
constexpr uint32_t kSwordB = 2003;
constexpr uint32_t kPouchA = 2004;
constexpr uint32_t kAmmoA = 2005;

std::map<uint32_t, std::pair<uint32_t, uint32_t>> g_stamps;  // entity -> {stamp, item}

constexpr uintptr_t kSiteApply = 1, kSiteEquip = 2, kSiteBuffDur = 3, kSiteBuffSpawn = 4;
struct Link {
    KilnMidFn fn = nullptr;
    void* user = nullptr;
    void apply(KilnRegisters& r) const {
        if (fn) fn(&r, user);
    }
};
Link g_links[5]{};

// Synthetic ImpactInstance buffer matching sigdb offsets.
struct FakeImpactInstance {
    alignas(16) uint8_t bytes[0x220]{};
    alignas(16) uint8_t data[256]{};
    uint32_t impact_id = 0;

    void init(uint32_t id, uint32_t owner_entity, bool stopped = false) {
        std::memset(bytes, 0, sizeof bytes);
        std::memset(data, 0, sizeof data);
        impact_id = id;
        std::memcpy(bytes + 0x08, &owner_entity, 4);
        const uintptr_t p = reinterpret_cast<uintptr_t>(data);
        const uint64_t sz = sizeof data;
        std::memcpy(bytes + 0x18, &p, 8);
        std::memcpy(bytes + 0x20, &sz, 8);
        bytes[0x1f2] = stopped ? 0x08u : 0u;
    }

    void add_scaled(uint32_t config_id) {
        uint8_t n = bytes[0x1e8];
        CHECK(n < 4);
        uint8_t* elem = bytes + 0x168 + static_cast<size_t>(n) * 0x20;
        std::memcpy(elem + 0x0c, &config_id, 4);  // 0x174 - 0x168 = 0x0c
        bytes[0x1e8] = static_cast<uint8_t>(n + 1);
    }
};

std::map<uint32_t, FakeImpactInstance*> g_instances;

void* KILN_CALL fake_lookup(uintptr_t sys, uint32_t impact_id) {
    if (sys != g_sys) return nullptr;
    auto it = g_instances.find(impact_id);
    return it == g_instances.end() ? nullptr : it->second->bytes;
}

// Synthetic program->variables BlobArray<ImpactVariable>.
struct FakeVarsBlob {
    int32_t rel = 8;
    uint32_t count = 0;
    uint8_t raw[16 * 0x18]{};

    void add(uint32_t config_id, uint32_t type_hash, uint16_t off) {
        uint8_t* p = raw + static_cast<size_t>(count) * 0x18;
        std::memset(p, 0, 0x18);
        std::memcpy(p + 0x04, &config_id, 4);
        std::memcpy(p + 0x08, &type_hash, 4);
        const auto width = static_cast<uint16_t>(cfg::type_hash_width(type_hash));
        std::memcpy(p + 0x0c, &width, 2);
        std::memcpy(p + 0x0e, &off, 2);
        ++count;
    }
};

int64_t f32_raw(float f) {
    uint32_t bits = 0;
    std::memcpy(&bits, &f, 4);
    return static_cast<int64_t>(bits);
}

int64_t f64_raw(double d) {
    int64_t bits = 0;
    std::memcpy(&bits, &d, 8);
    return bits;
}

std::string key(KilnStr n) { return {n.ptr, n.len}; }

void setup_host() {
    host = KilnApi{};
    hooks = KilnHooksApi{};
    caps = KilnCapsApi{};
    host.size = sizeof host;
    host.feature = [](KilnStr n) {
        const auto s = key(n);
        if (s == "items.gear.configs") return enabled;
        if (s == "qualified/items.gear.configs") return qualified;
        return false;
    };
    host.on_tick_thread = [] { return on_tick; };
    host.build_info = [](KilnBuildInfo* b) -> KilnResult {
        b->verified = verified;
        b->hooks_enabled = hooks_enabled;
        b->side = hosted ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
        return KILN_OK;
    };
    host.constant = [](KilnStr n, int64_t* dst) -> KilnResult {
        const std::map<std::string, int64_t> offsets = {
            {"items/PerkSlots.item", 0x08},      {"items/CfgEntry.pide", 0x0c},
            {"items/CfgEntry.ammoInfo", 0x40},   {"items/CfgProgram.vars", 0x28},
            {"items/CfgInit.impact", 0x70},      {"items/CfgInit.system", 0xe0},
            {"items/CfgImpact.id", 0x14},        {"items/CfgInfo.impactValues", 0x5fc},
            {"items/CfgInst.owner", 0x08},       {"items/CfgInst.data", 0x18},
            {"items/CfgInst.dataSize", 0x20},    {"items/CfgInst.flags", 0x1f2},
            {"items/CfgInst.scaledBase", 0x168}, {"items/CfgInst.scaledId", 0x174},
            {"items/CfgInst.scaledCount", 0x1e8},{"items/CfgSlot.pide", 0x0c},
            {"items/CfgSlot.impact", 0x14},      {"items/PerkSlots.registry", 0x78},
            {"items/BuffCtx.item", 0x10},        {"items/BuffCtx.itemReg", 0xc8},
        };
        const auto s = key(n);
        if (s == "items/BuffDur.stack") {
            if (!hosted) return KILN_ERR_NOT_FOUND;
            *dst = 0x58;
            return KILN_OK;
        }
        auto it = offsets.find(s);
        if (it == offsets.end()) return KILN_ERR_NOT_FOUND;
        *dst = it->second;
        if (wrong_layout && s == "items/CfgInst.owner") *dst += 4;
        return KILN_OK;
    };
    host.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        const auto s = key(n);
        if (missing_sym && s == "items/ApplyBuffSpawn") return KILN_ERR_NOT_FOUND;
        const std::map<std::string, uintptr_t> syms = {
            {"items/ApplyItemConfigs", kSiteApply},
            {"items/EquipImpactSlot", kSiteEquip},
            {"items/ApplyBuffDuration", kSiteBuffDur},
            {"items/ApplyBuffSpawn", kSiteBuffSpawn},
            {"items/ImpactInstanceLookup", reinterpret_cast<uintptr_t>(&fake_lookup)},
        };
        auto it = syms.find(s);
        if (it == syms.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    host.singleton = [](uintptr_t w, KilnStr n) -> uintptr_t {
        if (!w || w != g_world) return 0;
        const auto s = key(n);
        if (s == "impact::ImpactSystem") return have_impact_sys ? g_sys : 0;
        if (s == "PerkRegistry") return have_perk_reg ? g_perk_reg : 0;
        if (s == "g38_items::ItemRegistry") return have_item_reg ? g_item_reg : 0;
        if (s == "impact::AttributeRegistry") return have_attr_reg ? g_attr_reg : 0;
        return 0;
    };
    host.service = [](KilnStr n, uint32_t) -> const void* {
        if (key(n) == KILN_CAPS_SERVICE) return &caps;
        if (key(n) == KILN_HOOKS_SERVICE) return &hooks;
        return nullptr;
    };
    caps.header = {sizeof caps, KILN_CAPS_VERSION};
    caps.report = [](KilnOwner, KilnStr n, uint32_t state, uint32_t reason, KilnStr) -> KilnResult {
        if (key(n) != "items.gear.configs") return KILN_ERR_INVALID_ARGUMENT;
        ++cap_reports;
        cap_state = state;
        cap_reason = reason;
        return KILN_OK;
    };
    hooks.header = {sizeof hooks, KILN_HOOKS_VERSION};
    hooks.mid2_checked = [](KilnOwner, uintptr_t at, const KilnHookOrder*, KilnMidFn fn, void* user, KilnHandle* out,
                            uint32_t*) -> KilnResult {
        ++g_installs;
        if (at == g_fail_site) return KILN_ERR_UNAVAILABLE;
        g_links[at] = Link{fn, user};
        *out = at;
        return KILN_OK;
    };
    hooks.revoke = [](KilnHandle h) -> KilnResult {
        ++g_revokes;
        if (h >= 1 && h <= 4) g_links[h] = Link{};
        return KILN_OK;
    };
}

State make_state(uint32_t entity, uint32_t stamp, uint32_t item, std::initializer_list<Override> ovs) {
    State s{};
    s.size = sizeof s;
    s.entity = entity;
    s.stamp = stamp;
    s.item = item;
    s.count = static_cast<uint32_t>(ovs.size());
    uint32_t i = 0;
    for (const auto& o : ovs) s.entries[i++] = o;
    return s;
}

void run_apply(uint32_t used_item, uint32_t used_pide, uint32_t ammo_item, uint32_t ammo_pide, uint32_t impact_id,
               FakeVarsBlob& vars, uintptr_t sys = g_sys) {
    uint8_t used_entry[0x60]{};
    std::memcpy(used_entry + 0x08, &used_item, 4);
    std::memcpy(used_entry + 0x0c, &used_pide, 4);
    std::memcpy(used_entry + 0x30, &ammo_item, 4);
    std::memcpy(used_entry + 0x34, &ammo_pide, 4);

    uint8_t impact_comp[0x20]{};
    std::memcpy(impact_comp + 0x14, &impact_id, 4);
    uint8_t init_ctx[0x100]{};
    const uintptr_t imp_ptr = reinterpret_cast<uintptr_t>(impact_comp);
    std::memcpy(init_ctx + 0x70, &imp_ptr, 8);
    std::memcpy(init_ctx + 0xe0, &sys, 8);

    KilnRegisters r{};
    r.r13 = reinterpret_cast<uintptr_t>(used_entry);
    r.rbx = reinterpret_cast<uintptr_t>(init_ctx);
    r.rsi = reinterpret_cast<uintptr_t>(&vars);
    g_links[kSiteApply].apply(r);
}

bool run_equip_slot(uint32_t active_pide, uint32_t active_impact, uint32_t desired_item, uint32_t desired_pide,
                    uintptr_t perk_reg = g_perk_reg) {
    uint8_t slot[0x50]{};
    std::memcpy(slot + 0x0c, &active_pide, 4);
    std::memcpy(slot + 0x14, &active_impact, 4);
    uint8_t desired[0x30]{};
    std::memcpy(desired + 0x08, &desired_item, 4);
    std::memcpy(desired + 0x0c, &desired_pide, 4);
    uint8_t job_ctx[0x90]{};
    std::memcpy(job_ctx + 0x78, &perk_reg, 8);

    KilnRegisters r{};
    r.rax = desired_pide;
    r.rsi = reinterpret_cast<uintptr_t>(slot);
    r.r15 = reinterpret_cast<uintptr_t>(desired);
    r.r14 = reinterpret_cast<uintptr_t>(job_ctx);
    g_links[kSiteEquip].apply(r);
    return static_cast<uint32_t>(r.rax) != desired_pide;  // true = forced mismatch/restart
}

int64_t run_buff_duration(uint32_t item, uint32_t pide, int64_t vanilla_ns, uintptr_t item_reg = g_item_reg) {
    uint8_t ctx[0xe0]{};
    std::memcpy(ctx + 0x10, &item, 4);
    std::memcpy(ctx + 0x14, &pide, 4);
    std::memcpy(ctx + 0xc8, &item_reg, 8);
    alignas(16) uint8_t fake_stack[0x80]{};
    std::memcpy(fake_stack + 0x58, &vanilla_ns, 8);

    KilnRegisters r{};
    r.r12 = reinterpret_cast<uintptr_t>(ctx);
    r.rdi = static_cast<uint64_t>(vanilla_ns);
    r.rsp = reinterpret_cast<uintptr_t>(fake_stack);
    g_links[kSiteBuffDur].apply(r);
    if (!hosted) return static_cast<int64_t>(r.rdi);
    int64_t out = 0;
    std::memcpy(&out, fake_stack + 0x58, 8);
    return out;
}

void run_buff_spawn(uint32_t buff_entity, uint32_t item, uint32_t pide, uintptr_t item_reg = g_item_reg) {
    uint8_t ctx[0xe0]{};
    std::memcpy(ctx + 0x10, &item, 4);
    std::memcpy(ctx + 0x14, &pide, 4);
    std::memcpy(ctx + 0xc8, &item_reg, 8);

    KilnRegisters r{};
    r.rbx = buff_entity;
    r.r12 = reinterpret_cast<uintptr_t>(ctx);
    g_links[kSiteBuffSpawn].apply(r);
}

}  // namespace

namespace kitems {
void items_log(int, const char*, ...) {}
uintptr_t items_server_world() { return g_world; }
bool instances_on() { return instances_live; }
bool gear_read_ready() { return gear_reader; }
uint64_t instances_epoch() { return g_epoch; }
uint32_t instances_peek(uint32_t entity) {
    auto it = g_stamps.find(entity);
    return it == g_stamps.end() ? 0 : it->second.first;
}
KilnResult gear_read(KilnEntity entity, uint32_t stamp, KilnItemsGearState* out) {
    auto it = g_stamps.find(entity);
    if (it == g_stamps.end() || (stamp && it->second.first != stamp)) return KILN_ERR_NOT_FOUND;
    *out = KilnItemsGearState{};
    out->item = it->second.second;
    return KILN_OK;
}
}  // namespace kitems

int main(int argc, char** argv) {
    hosted = argc > 1 && std::strcmp(argv[1], "hosted") == 0;
    setup_host();
    g_stamps[kSwordA] = {101, kSwordType};
    g_stamps[kSwordB] = {102, kSwordType};
    g_stamps[kPouchA] = {103, kPouchType};
    g_stamps[kAmmoA] = {104, kAmmoType};

    // 1. Resolve gating (unverified, unqualified, missing symbol -> unavailable & reported to caps)
    for (bool* flag : {&verified, &hooks_enabled, &qualified, &missing_sym, &wrong_layout}) {
        const bool was = *flag;
        *flag = !was;
        item_configs_resolve(&host, 7);
        CHECK(item_configs_write(7, nullptr) == KILN_ERR_UNAVAILABLE);
        *flag = was;
    }
    CHECK(cap_reports >= 4 && cap_state == KILN_CAP_UNAVAILABLE);

    // 2. Clean resolve + probe (side-effect free, zero hooks installed)
    item_configs_resolve(&host, 7);
    CHECK(item_configs_write(7, nullptr) == KILN_OK && g_installs == 0);
    for (bool* flag : {&instances_live, &gear_reader, &have_impact_sys, &have_item_reg, &have_perk_reg, &have_attr_reg}) {
        *flag = false;
        CHECK(item_configs_write(7, nullptr) == KILN_ERR_UNAVAILABLE);
        *flag = true;
    }
    on_tick = false;
    CHECK(item_configs_write(7, nullptr) == KILN_ERR_WRONG_THREAD);
    on_tick = true;

    // 3. Validation failures (never install hooks)
    {
        State bad = make_state(kSwordA, 101, kSwordType, {{0x9d74c0c0u, KILN_ITEMS_CFG_SINT32, 0, 0, 50}});
        bad.size = 16;
        CHECK(item_configs_write(7, &bad) == KILN_ERR_INVALID_ARGUMENT);
        bad = make_state(kSwordA, 101, kSwordType, {{0, KILN_ITEMS_CFG_SINT32, 0, 0, 1}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_INVALID_ARGUMENT);
        // Duplicate config_id
        bad = make_state(kSwordA, 101, kSwordType,
                         {{0x9d74c0c0u, KILN_ITEMS_CFG_SINT32, 0, 0, 1}, {0x9d74c0c0u, KILN_ITEMS_CFG_SINT32, 0, 0, 2}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_INVALID_ARGUMENT);
        // Non-finite float & double
        bad = make_state(kSwordA, 101, kSwordType, {{0x9d74c0c0u, KILN_ITEMS_CFG_FLOAT, 0, 0, f32_raw(NAN)}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_INVALID_ARGUMENT);
        bad = make_state(kSwordA, 101, kSwordType, {{0x9d74c0c0u, KILN_ITEMS_CFG_NUMBER, 0, 0, f64_raw(INFINITY)}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_INVALID_ARGUMENT);
        // Bad bool & clear
        bad = make_state(kSwordA, 101, kSwordType, {{0x9d74c0c0u, KILN_ITEMS_CFG_BOOL, 0, 0, 2}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_INVALID_ARGUMENT);
        bad = make_state(kSwordA, 101, kSwordType, {{0x9d74c0c0u, KILN_ITEMS_CFG_CLEAR, 0, 0, 1}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_INVALID_ARGUMENT);
        // Stale stamp & mismatched item
        bad = make_state(kSwordA, 999, kSwordType, {{0x9d74c0c0u, KILN_ITEMS_CFG_SINT32, 0, 0, 1}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_NOT_FOUND);
        bad = make_state(kSwordA, 101, kPouchType, {{0x9d74c0c0u, KILN_ITEMS_CFG_SINT32, 0, 0, 1}});
        CHECK(item_configs_write(7, &bad) == KILN_ERR_NOT_FOUND);
        CHECK(g_installs == 0);
    }

    // 4. Partial hook install failure rolls back all earlier hooks and disables until next world
    {
        g_fail_site = kSiteBuffDur;
        State s = make_state(kSwordA, 101, kSwordType, {{0x9d74c0c0u, KILN_ITEMS_CFG_SINT32, 0, 0, 75}});
        CHECK(item_configs_write(7, &s) == KILN_ERR_UNAVAILABLE);
        CHECK(g_installs == 3 && g_revokes == 2 && !g_links[kSiteApply].fn && !g_links[kSiteEquip].fn);
        CHECK(item_configs_write(7, nullptr) == KILN_ERR_UNAVAILABLE);
        g_fail_site = 0;
        item_configs_world_reset();
        CHECK(cap_state == KILN_CAP_AVAILABLE);
        CHECK(item_configs_write(7, nullptr) == KILN_OK);
    }

    // 5. Write typed + NUMBER + CLEAR overrides on SwordA; SwordB (same type) stays completely untouched!
    constexpr uint32_t kCfgHealth = 0x9d74c0c0u;      // Sint32
    constexpr uint32_t kCfgMagArmor = 0x26a98c21u;    // Uint32
    constexpr uint32_t kCfgCrit = 0xd98a69f9u;        // Float
    constexpr uint32_t kCfgTime = 0x11112222u;        // Time
    constexpr uint32_t kCfgBool = 0x33334444u;        // Bool
    constexpr uint32_t kCfgClearMe = 0x55556666u;     // Sint32 cleared to 0
    constexpr uint32_t kCfgScaledGem = 0x77778888u;   // Float with scaled entry in ImpactInstance

    FakeVarsBlob vars{};
    vars.add(kCfgHealth, cfg::kTypeHashSint32, 0x00);
    vars.add(kCfgMagArmor, cfg::kTypeHashUint32, 0x04);
    vars.add(kCfgCrit, cfg::kTypeHashFloat, 0x08);
    vars.add(kCfgTime, cfg::kTypeHashTime, 0x10);
    vars.add(kCfgBool, cfg::kTypeHashBool, 0x18);
    vars.add(kCfgClearMe, cfg::kTypeHashSint32, 0x1c);
    vars.add(kCfgScaledGem, cfg::kTypeHashFloat, 0x20);

    State sword_a = make_state(kSwordA, 101, kSwordType, {
        {kCfgHealth, KILN_ITEMS_CFG_NUMBER, 0, 0, f64_raw(120.0)},
        {kCfgMagArmor, KILN_ITEMS_CFG_NUMBER, 0, 0, f64_raw(45.0)},
        {kCfgCrit, KILN_ITEMS_CFG_NUMBER, 0, 0, f64_raw(0.25)},
        {kCfgTime, KILN_ITEMS_CFG_TIME, 0, 0, 900000000000LL},
        {kCfgBool, KILN_ITEMS_CFG_BOOL, 0, 0, 1},
        {kCfgClearMe, KILN_ITEMS_CFG_CLEAR, 0, 0, 0},
        {kCfgScaledGem, KILN_ITEMS_CFG_FLOAT, 0, 0, f32_raw(3.5f)},
    });
    CHECK(item_configs_write(7, &sword_a) == KILN_OK);
    CHECK(g_installs == 7);  // 3 failed + 4 succeeded

    // Readback check on SwordA and untouched SwordB
    State rbA{};
    rbA.size = sizeof rbA;
    CHECK(item_configs_read(kSwordA, 101, &rbA) == KILN_OK && rbA.count == 7 && rbA.revision == 1);
    State rbB{};
    rbB.size = sizeof rbB;
    CHECK(item_configs_read(kSwordB, 102, &rbB) == KILN_OK && rbB.count == 0 && rbB.revision == 0);

    // Simulate ApplyItemConfigs on SwordA: vanilla defaults pre-filled, scaled gem present
    FakeImpactInstance instA{}, instB{};
    instA.init(11, 5001);
    int32_t def_clear = 99;
    std::memcpy(instA.data + 0x1c, &def_clear, 4);
    instA.add_scaled(kCfgScaledGem);
    instA.add_scaled(0x9999aaaau);
    g_instances[11] = &instA;

    instB.init(12, 5002);
    int32_t def_hp = 10;
    std::memcpy(instB.data + 0x00, &def_hp, 4);
    std::memcpy(instB.data + 0x1c, &def_clear, 4);
    g_instances[12] = &instB;

    run_apply(kSwordType, kSwordA, 0, 0, 11, vars);
    run_apply(kSwordType, kSwordB, 0, 0, 12, vars);

    int32_t hpA = 0, hpB = 0, clA = -1, clB = -1;
    uint32_t maA = 0;
    float critA = 0, gemA = 0;
    int64_t timeA = 0;
    std::memcpy(&hpA, instA.data + 0x00, 4);
    std::memcpy(&maA, instA.data + 0x04, 4);
    std::memcpy(&critA, instA.data + 0x08, 4);
    std::memcpy(&timeA, instA.data + 0x10, 8);
    std::memcpy(&clA, instA.data + 0x1c, 4);
    std::memcpy(&gemA, instA.data + 0x20, 4);
    std::memcpy(&hpB, instB.data + 0x00, 4);
    std::memcpy(&clB, instB.data + 0x1c, 4);

    CHECK(hpA == 120 && maA == 45u && std::fabs(critA - 0.25f) < 1e-6f && timeA == 900000000000LL);
    CHECK(instA.data[0x18] == 1 && clA == 0 && std::fabs(gemA - 3.5f) < 1e-6f);
    // Scaled entry for kCfgScaledGem removed, other scaled entry preserved
    CHECK(instA.bytes[0x1e8] == 1);
    uint32_t rem_scaled = 0;
    std::memcpy(&rem_scaled, instA.bytes + 0x168 + 0x0c, 4);
    CHECK(rem_scaled == 0x9999aaaau);
    // Sibling SwordB untouched!
    CHECK(hpB == 10 && clB == 99);

    // The backing allocation may fit four bytes even though this particular
    // descriptor owns only two. Leave both it and the neighboring bytes intact.
    auto narrow = vars;
    const uint16_t short_field = 2;
    std::memcpy(narrow.raw + 0x0c, &short_field, sizeof short_field);
    run_apply(kSwordType, kSwordA, 0, 0, 12, narrow);
    std::memcpy(&hpB, instB.data, 4);
    CHECK(hpB == 10);

    // Wrong ImpactSystem (e.g. client world on hosted client) does nothing!
    FakeImpactInstance instWrong{};
    instWrong.init(13, 5003);
    std::memcpy(instWrong.data + 0x00, &def_hp, 4);
    g_instances[13] = &instWrong;
    run_apply(kSwordType, kSwordA, 0, 0, 13, vars, g_sys + 0x99);
    int32_t hpW = 0;
    std::memcpy(&hpW, instWrong.data + 0x00, 4);
    CHECK(hpW == 10);

    // 6. Live equipped-slot restart state machine (zero infinite loops!)
    // instA (5001) was just initialized at rev 1 -> no restart needed!
    CHECK(!run_equip_slot(kSwordA, 5001, kSwordType, kSwordA));
    // Transient uses must not evict confirmation of a live equipped slot.
    for (uint32_t i = 0; i < cfg::kMaxActiveImpacts; ++i) {
        instA.init(11, 10000 + i);
        run_apply(kSwordType, kSwordA, 0, 0, 11, vars);
    }
    CHECK(!run_equip_slot(kSwordA, 5001, kSwordType, kSwordA));
    // SwordB (untouched) -> never restarts!
    CHECK(!run_equip_slot(kSwordB, 5002, kSwordType, kSwordB));
    // Wrong PerkRegistry (client world) -> never restarts!
    CHECK(!run_equip_slot(kSwordA, 4999, kSwordType, kSwordA, g_perk_reg + 1));

    // Item already equipped before write (impact 4999 never seen by ApplyItemConfigs) -> triggers restart ONCE!
    CHECK(run_equip_slot(kSwordA, 4999, kSwordType, kSwordA));
    // If retire was busy and 4999 stays alive one more tick -> retries!
    CHECK(run_equip_slot(kSwordA, 4999, kSwordType, kSwordA));
    // Once replaced by brand-new impact 5010 (even BEFORE ApplyItemConfigs runs!) -> NO restart!
    CHECK(!run_equip_slot(kSwordA, 5010, kSwordType, kSwordA));
    CHECK(!run_equip_slot(kSwordA, 5010, kSwordType, kSwordA));

    // Edit SwordA again -> rev becomes 2 -> 5010 restarts!
    State sword_a2 = make_state(kSwordA, 101, kSwordType, {{kCfgHealth, KILN_ITEMS_CFG_SINT32, 0, 0, 200}});
    CHECK(item_configs_write(7, &sword_a2) == KILN_OK);
    CHECK(run_equip_slot(kSwordA, 5010, kSwordType, kSwordA));
    // Clear SwordA completely (count=0) -> rev becomes 3 -> 5011 restarts to restore vanilla defaults!
    CHECK(!run_equip_slot(kSwordA, 5011, kSwordType, kSwordA));
    State sword_clear = make_state(kSwordA, 101, kSwordType, {});
    CHECK(item_configs_write(7, &sword_clear) == KILN_OK);
    CHECK(item_configs_read(kSwordA, 101, &rbA) == KILN_OK && rbA.count == 0 && rbA.revision == 3);
    CHECK(run_equip_slot(kSwordA, 5011, kSwordType, kSwordA));
    CHECK(!run_equip_slot(kSwordA, 5012, kSwordType, kSwordA));

    // 7. Ammo item override (e.g. Eternal Spell / Arrow fired from bow/staff)
    State ammo_ov = make_state(kAmmoA, 104, kAmmoType, {{kCfgCrit, KILN_ITEMS_CFG_FLOAT, 0, 0, f32_raw(0.40f)}});
    CHECK(item_configs_write(7, &ammo_ov) == KILN_OK);
    FakeImpactInstance instAmmo{};
    instAmmo.init(14, 5020);
    g_instances[14] = &instAmmo;
    run_apply(kSwordType, kSwordB, kAmmoType, kAmmoA, 14, vars);
    float critAmmo = 0;
    std::memcpy(&critAmmo, instAmmo.data + 0x08, 4);
    CHECK(std::fabs(critAmmo - 0.40f) < 1e-6f);

    // 8. Base buff duration (0xbee6d4a9) AND buff impact values via buffEntity side-table!
    State pouch_ov = make_state(kPouchA, 103, kPouchType, {
        {cfg::kConfigBuffDuration, KILN_ITEMS_CFG_TIME, 0, 0, 120000000000LL},  // 120s
        {kCfgHealth, KILN_ITEMS_CFG_SINT32, 0, 0, 88},
    });
    CHECK(item_configs_write(7, &pouch_ov) == KILN_OK);
    // Dedicated uses rdi, hosted uses [rsp+0x58]
    CHECK(run_buff_duration(kPouchType, kPouchA, 900000000000LL) == 120000000000LL);
    // Wrong item registry (client world) or another copy keeps vanilla duration
    CHECK(run_buff_duration(kPouchType, kPouchA, 900000000000LL, g_item_reg + 1) == 900000000000LL);
    CHECK(run_buff_duration(kPouchType, kSwordB, 900000000000LL) == 900000000000LL);

    // Buff spawns as entity 6001 -> impact_initialize runs with usedPide=0, usedItem=kPouchType, owner=6001!
    run_buff_spawn(6001, kPouchType, kPouchA);
    FakeImpactInstance instBuff{};
    instBuff.init(15, 6001);
    g_instances[15] = &instBuff;
    run_apply(kPouchType, 0, 0, 0, 15, vars);
    int32_t buffHp = 0;
    std::memcpy(&buffHp, instBuff.data + 0x00, 4);
    CHECK(buffHp == 88);

    // A spawn captures one roll. Even when the initializer retained the PIDE it must
    // consume that snapshot, never the reroll or a second copy of the snapshot.
    for (uint32_t source : {0u, kPouchA}) {
        run_buff_spawn(6001, kPouchType, kPouchA);
        auto reroll = pouch_ov;
        reroll.entries[1].raw = 33;
        CHECK(item_configs_write(7, &reroll) == KILN_OK);
        instBuff.init(15, 6001);
        run_apply(kPouchType, source, 0, 0, 15, vars);
        std::memcpy(&buffHp, instBuff.data, 4);
        CHECK(buffHp == 88);
        instBuff.init(15, 6001);
        run_apply(kPouchType, 0, 0, 0, 15, vars);
        std::memcpy(&buffHp, instBuff.data, 4);
        CHECK(buffHp == 0);
        CHECK(item_configs_write(7, &pouch_ov) == KILN_OK);
    }

    // Unrelated buff entity 6002 of same kPouchType (from another copy) stays untouched!
    FakeImpactInstance instBuffOther{};
    instBuffOther.init(16, 6002);
    std::memcpy(instBuffOther.data + 0x00, &def_hp, 4);
    g_instances[16] = &instBuffOther;
    run_apply(kPouchType, 0, 0, 0, 16, vars);
    int32_t buffHpOther = 0;
    std::memcpy(&buffHpOther, instBuffOther.data + 0x00, 4);
    CHECK(buffHpOther == 10);

    // A new spawn can reuse the id even while the earlier stamped item is still live.
    run_buff_spawn(6001, kPouchType, kPouchA);
    run_buff_spawn(6001, kPouchType, kSwordB);
    instBuff.init(15, 6001);
    run_apply(kPouchType, 0, 0, 0, 15, vars);
    std::memcpy(&buffHp, instBuff.data, 4);
    CHECK(buffHp == 0);
    // A different stamped source consuming this same owner invalidates its pending association.
    g_stamps[2006] = {105, kPouchType};
    run_buff_spawn(6001, kPouchType, kPouchA);
    run_apply(kPouchType, 2006, 0, 0, 15, vars);
    run_apply(kPouchType, 0, 0, 0, 15, vars);
    std::memcpy(&buffHp, instBuff.data, 4);
    CHECK(buffHp == 0);
    run_buff_spawn(6001, kPouchType, kPouchA);
    run_apply(kSwordType, kSwordB, 0, 0, 15, vars);
    run_apply(kPouchType, 0, 0, 0, 15, vars);
    std::memcpy(&buffHp, instBuff.data, 4);
    CHECK(buffHp == 0);

    // Do not resurrect the source's roll after a stamp changes between spawn and init.
    run_buff_spawn(6001, kPouchType, kPouchA);
    ++g_stamps[kPouchA].first;
    run_apply(kPouchType, 0, 0, 0, 15, vars);
    std::memcpy(&buffHp, instBuff.data, 4);
    CHECK(buffHp == 0);
    --g_stamps[kPouchA].first;
    // The managed numeric path uses seconds. A rounded double at +2^63 must never be cast to int64.
    pouch_ov.entries[0] = {cfg::kConfigBuffDuration, KILN_ITEMS_CFG_NUMBER, 0, 0, f64_raw(2.5)};
    CHECK(item_configs_write(7, &pouch_ov) == KILN_OK);
    CHECK(run_buff_duration(kPouchType, kPouchA, 42) == 2500000000LL);
    CHECK(cfg::write_var_value(instA.data, sizeof instA.data, 0x10, cfg::kTypeHashTime, pouch_ov.entries[0]));
    std::memcpy(&timeA, instA.data + 0x10, 8);
    CHECK(timeA == 2500000000LL);
    pouch_ov.entries[0].raw = f64_raw(0x1p63 / 1e9);
    CHECK(!cfg::write_var_value(instA.data, sizeof instA.data, 0x10, cfg::kTypeHashTime, pouch_ov.entries[0]));
    CHECK(item_configs_write(7, &pouch_ov) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(!cfg::write_var_value(instA.data, 0x11, 0x10, cfg::kTypeHashTime, pouch_ov.entries[0]));
    CHECK(!cfg::write_var_value(instA.data, 0x20, 0, 0x737c8f86u, sword_a.entries[0]));

    // 9. Epoch change clears all overrides cleanly
    // A replacement singleton can appear before the next world reset callback. A stale
    // read must not tell the keeper that its old effects are still active on the new system.
    ++g_sys;
    CHECK(item_configs_read(kPouchA, 103, &rbA) == KILN_OK && rbA.count == 0);
    pouch_ov.entries[0].raw = f64_raw(2.5);
    CHECK(item_configs_write(7, &pouch_ov) == KILN_OK);
    CHECK(run_buff_duration(kPouchType, kPouchA, 42) == 2500000000LL);
    ++g_epoch;
    item_configs_pre();
    CHECK(item_configs_read(kPouchA, 103, &rbA) == KILN_OK && rbA.count == 0 && rbA.revision == 0);
    CHECK(run_buff_duration(kPouchType, kPouchA, 900000000000LL) == 900000000000LL);

    // 10. Thread-safety stress: concurrent writes on tick thread + hook reads on worker thread
    std::atomic<bool> stop{false}, bad_worker{false};
    std::thread worker([&] {
        FakeImpactInstance instT{};
        while (!stop.load(std::memory_order_relaxed)) {
            instT.init(99, 7001);
            g_instances[99] = &instT;
            run_apply(kSwordType, kSwordA, 0, 0, 99, vars);
            (void)run_equip_slot(kSwordA, 7001, kSwordType, kSwordA);
            (void)run_buff_duration(kPouchType, kPouchA, 1000LL);
        }
    });
    for (int i = 0; i < 400; ++i) {
        State st = (i & 1) ? sword_a : sword_clear;
        if (item_configs_write(7, &st) != KILN_OK) bad_worker.store(true);
    }
    stop.store(true, std::memory_order_relaxed);
    worker.join();
    CHECK(!bad_worker.load());

    std::printf("PASS item_configs_test (%s, %d checks)\n", hosted ? "hosted" : "dedicated", g_checks);
    return 0;
}
