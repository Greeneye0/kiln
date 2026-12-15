// SPDX-License-Identifier: MIT
// Run the production table and the three installed MidHook2 handlers with synthetic gear and job frames.
#include "../gear.h"
#include "../perks.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"

#include <array>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <string>
#include <thread>

namespace {
using namespace kitems;
using Slots = KilnItemsPerkSlots;
int checks;
#define CHECK(x) do { ++checks; if (!(x)) { std::fprintf(stderr, "FAIL %d: %s\n", __LINE__, #x); std::abort(); } } while (0)

KilnApi host{};
KilnHooksApi hooks{};
KilnCapsApi caps{};
// kiln-items' own report of the items.gear.perks row: none yet, or the last state and reason
int cap_reports;
uint32_t cap_state = KILN_CAP_AVAILABLE, cap_reason = KILN_CAP_REASON_NONE;
bool tick = true, verified = true, qualified = true, enabled = true, server = true, missing = false, gear = true;
uint64_t epoch = 1;
uint32_t stamp = 14;
bool invalidate_during_lookup = false, switch_world_during_lookup = false, item_layout_matches = true;
bool attributes = true, items = true, hooks_enabled = true;
uint32_t perk_offset = 0x65c;
uint8_t available = 5, unlocked = 4;
uintptr_t world = 100;
uintptr_t reg = 10;
int installs, revokes;
uintptr_t fail_site;
constexpr uint32_t Type = 1133, Entity = 2002, Other = 2003, Modded = 0xffff0210u;
uint32_t base[5] = {41, 42, 43, 44, 45};
constexpr uintptr_t Armor = 1, Damage = 2, Equip = 3;
struct Link {
    KilnMidFn fn;
    void* user;
    void apply(KilnRegisters& r) const { fn(&r, user); }
};
Link sites[4]{};
const void* find(uint32_t id, uintptr_t world_registry) {
    if (switch_world_during_lookup) {
        switch_world_during_lookup = false;
        ++world; // registry pointer reused across worlds
    }
    if (invalidate_during_lookup) {
        invalidate_during_lookup = false;
        ++stamp; // item destroyed or replaced after the initial read
    }
    return world_registry == reg && (id == Modded || (id >= 41 && id <= 50)) ? &host : nullptr;
}

std::string key(KilnStr n) { return {n.ptr, n.len}; }
void setup() {
    host.size = sizeof host;
    host.feature = [](KilnStr n) { return key(n) == "items.gear.perks" ? enabled : qualified; };
    host.on_tick_thread = [] { return tick; };
    host.build_info = [](KilnBuildInfo* b) -> KilnResult {
        b->verified = verified;
        b->hooks_enabled = hooks_enabled;
        b->side = server ? KILN_SIDE_SERVER : KILN_SIDE_CLIENT;
        return KILN_OK;
    };
    host.constant = [](KilnStr n, int64_t* dst) -> KilnResult {
        const std::map<std::string, int64_t> offsets = {{"items/ArmorSlot.pide", 0x6c}, {"items/PerkSlots.item", 8},
            {"items/PerkSlots.pide", 12}, {"items/PerkSlots.registry", 0x78}, {"items/PerkSlots.ids", perk_offset},
            {"items/PerkSlots.delta", perk_offset - 24}};
        *dst = offsets.at(key(n));
        return KILN_OK;
    };
    host.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        if (missing && key(n) == "items/PerkDamage") return KILN_ERR_NOT_FOUND;
        const std::map<std::string, uintptr_t> symbols = {{"items/PerkRegistryFind", reinterpret_cast<uintptr_t>(&find)},
            {"items/PerkArmor", Armor}, {"items/PerkDamage", Damage}, {"items/PerkEquip", Equip}};
        *out = symbols.at(key(n));
        return KILN_OK;
    };
    host.singleton = [](uintptr_t w, KilnStr n) -> uintptr_t {
        if (!w || w != world) return 0;
        if (key(n) == "g38_items::ItemRegistry") return items ? 20 : 0;
        if (key(n) == "impact::AttributeRegistry") return attributes ? 30 : 0;
        return key(n) == "PerkRegistry" ? reg : 0;
    };
    host.service = [](KilnStr n, uint32_t) -> const void* {
        if (key(n) == KILN_CAPS_SERVICE) return &caps;
        return key(n) == KILN_HOOKS_SERVICE ? &hooks : nullptr;
    };
    caps.header = {sizeof caps, KILN_CAPS_VERSION};
    caps.report = [](KilnOwner, KilnStr n, uint32_t state, uint32_t reason, KilnStr) -> KilnResult {
        if (key(n) != "items.gear.perks") return KILN_ERR_INVALID_ARGUMENT;
        ++cap_reports;
        cap_state = state;
        cap_reason = reason;
        return KILN_OK;
    };
    hooks.header = {sizeof hooks, 2};
    hooks.mid2_checked = [](KilnOwner, uintptr_t target, const KilnHookOrder*, KilnMidFn fn, void* user, KilnHandle* h,
                            uint32_t*) -> KilnResult {
        ++installs;
        if (target == fail_site) return KILN_ERR_UNAVAILABLE;
        sites[target] = {fn, user};
        *h = target;
        return KILN_OK;
    };
    hooks.revoke = [](KilnHandle h) -> KilnResult { ++revokes; sites[h] = {}; return KILN_OK; };
}

Slots read(uint32_t e = Entity) {
    Slots slots{};
    slots.size = sizeof slots;
    CHECK(perk_slots_read(e, stamp, &slots) == KILN_OK);
    return slots;
}

KilnRegisters run(uintptr_t target, uint32_t entity, unsigned slot, uint32_t type = Type, uintptr_t registry = 10) {
    std::array<uint32_t, 30> frame{};
    frame[26] = type;
    frame[27] = entity;
    uintptr_t jobs[16]{};
    jobs[15] = registry;
    KilnRegisters r{};
    r.rsp = uintptr_t(frame.data());
    r.r15 = uintptr_t(&frame[24]);
    r.rcx = base[slot];
    r.rdx = registry;
    r.rbx = slot;
    if (target == Equip) {
        r.r13 = r.r15;
        r.r15 = uintptr_t(jobs);
        r.rbx = base[slot];
        r.r14 = slot;
        r.rsi = 4;
    }
    sites[target].apply(r);
    return r;
}
}  // namespace

namespace kitems {
void items_log(int, const char*, ...) {}
uint32_t instances_peek(uint32_t e) { return e == Entity || e == Other ? stamp : 0; }
uint64_t instances_epoch() { return epoch; }
bool instances_on() { return true; }
uintptr_t items_server_world() { return world; }
bool gear_perk_layout(uint32_t offset) { return item_layout_matches && offset == perk_offset; }
KilnResult gear_read_with_defaults(KilnEntity e, uint32_t s, KilnItemsGearState* out, uint32_t* ids) {
    if (instances_peek(e) != s) return KILN_ERR_NOT_FOUND;
    out->flags = gear ? KILN_ITEMS_GEAR_HAS_PERKS : 0;
    out->available = available;
    out->unlocked = unlocked;
    out->item = Type;
    std::memcpy(ids, base, sizeof base);
    return KILN_OK;
}
}  // namespace kitems

int main(int argc, char**) {
    server = argc == 1;
    setup();
    // Every refused build also lowers the capability row (the core's own is the sigdb feature alone, so
    // Capabilities.Is("items.gear.perks") said available on an unqualified client build while every write was refused).
    // A feature that is off already has the core's row; kiln-items adds nothing to it.
    for (auto* flag : {&verified, &qualified, &enabled, &missing, &hooks_enabled}) {
        *flag = !*flag;
        const int before = cap_reports;
        cap_state = KILN_CAP_AVAILABLE;
        perks_resolve(&host, 1);
        CHECK(perk_slots_write(7, nullptr) == KILN_ERR_UNAVAILABLE);
        if (flag == &enabled) CHECK(cap_reports == before);
        else CHECK(cap_reports == before + 1 && cap_state == KILN_CAP_UNAVAILABLE &&
                   cap_reason == (flag == &missing ? KILN_CAP_REASON_SYMBOL_MISSING : KILN_CAP_REASON_POLICY));
        *flag = !*flag;
    }
    const int reports = cap_reports;
    perk_offset = 0x658;
    perks_resolve(&host, 1);
    CHECK(perk_slots_write(7, nullptr) == KILN_OK && read().mask == 0 && !installs);
    perk_offset = 0x65c;
    perks_resolve(&host, 1);
    CHECK(perk_slots_write(7, nullptr) == KILN_OK && !installs && cap_reports == reports);
    tick = false;
    CHECK(perk_slots_write(7, nullptr) == KILN_ERR_WRONG_THREAD);
    tick = true;
    world = 0;
    CHECK(perk_slots_write(7, nullptr) == KILN_ERR_UNAVAILABLE);
    world = 100;
    reg = 0;
    CHECK(perk_slots_write(7, nullptr) == KILN_ERR_UNAVAILABLE);
    reg = 10;
    for (auto* flag : {&item_layout_matches, &attributes, &items}) {
        *flag = false;
        CHECK(perk_slots_write(7, nullptr) == KILN_ERR_UNAVAILABLE && !installs);
        *flag = true;
    }
    hooks.header.size = offsetof(KilnHooksApi, mid2_checked);
    CHECK(perk_slots_write(7, nullptr) == KILN_ERR_UNAVAILABLE && !installs);
    hooks.header.size = sizeof hooks;
    auto checked = hooks.mid2_checked;
    hooks.mid2_checked = nullptr;
    CHECK(perk_slots_write(7, nullptr) == KILN_ERR_UNAVAILABLE && !installs);
    hooks.mid2_checked = checked;
    Slots short_buffer{};
    short_buffer.size = sizeof(short_buffer) - 1;
    CHECK(perk_slots_read(Entity, stamp, &short_buffer) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(perk_slots_write(7, &short_buffer) == KILN_ERR_INVALID_ARGUMENT);
    auto a = read();
    CHECK(a.stamp == stamp && a.item == Type && a.entity == Entity && a.mask == 0 && !std::memcmp(a.ids, base, sizeof base));
    struct { Slots slots; uint32_t tail; } extended{{}, 0xdea1beef};
    extended.slots.size = sizeof extended;
    CHECK(perk_slots_read(Entity, stamp, &extended.slots) == KILN_OK && extended.slots.size == sizeof extended &&
          extended.tail == 0xdea1beef);
    a.mask = 0x20;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_INVALID_ARGUMENT);
    a.mask = 0x17;
    a.ids[0] = Modded;
    a.ids[1] = 0;
    a.ids[2] = 49;
    a.ids[3] = 0x1111;  // ignored, slot not in the mask
    a.ids[4] = 0x2222;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_INVALID_ARGUMENT && !installs);
    a.ids[4] = 48;
    auto bad = a;
    ++bad.item;
    CHECK(perk_slots_write(7, &bad) == KILN_ERR_NOT_FOUND);
    bad = a;
    ++bad.stamp;
    CHECK(perk_slots_write(7, &bad) == KILN_ERR_NOT_FOUND);
    tick = false;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_WRONG_THREAD);
    CHECK(perk_slots_read(Entity, stamp, &bad) == KILN_ERR_WRONG_THREAD);
    tick = true;
    available = 6;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_UNAVAILABLE);
    available = 2;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_UNAVAILABLE);
    available = 5;
    gear = false;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_NOT_FOUND);
    gear = true;
    fail_site = Equip;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_UNAVAILABLE && revokes == 2 && !sites[Armor].fn && !sites[Damage].fn);
    CHECK(read().mask == 0);
    CHECK(cap_state == KILN_CAP_UNAVAILABLE && cap_reason == KILN_CAP_REASON_FAULTED);
    fail_site = 0;
    CHECK(perk_slots_write(7, nullptr) == KILN_ERR_UNAVAILABLE);
    CHECK(perk_slots_write(7, &a) == KILN_ERR_UNAVAILABLE && installs == 3);
    perks_world_reset();  // the next world retries the links, so the row comes back
    CHECK(cap_state == KILN_CAP_AVAILABLE && cap_reason == KILN_CAP_REASON_NONE);
    const int faulted = cap_reports;
    CHECK(perk_slots_write(7, nullptr) == KILN_OK);
    CHECK(perk_slots_write(7, &a) == KILN_OK && installs == 6);
    perks_world_reset();
    CHECK(cap_reports == faulted);  // a world whose links went in reports nothing at its reset
    CHECK(perk_slots_write(7, &a) == KILN_OK && installs == 6);
    auto snap = read();
    CHECK(snap.mask == a.mask && snap.ids[0] == Modded && snap.ids[1] == 0 && snap.ids[3] == base[3] && snap.ids[4] == 48);
    CHECK(read(Other).mask == 0);
    // Different value variants of the same perk use distinct registered IDs. Check
    // all three real consumers together, including a reroll while both copies exist.
    auto sibling = read(Other);
    sibling.mask = 1;
    sibling.ids[0] = 48;
    CHECK(perk_slots_write(0, &sibling) == KILN_OK);
    for (uint32_t value_id : {48u, 49u}) {
        sibling.ids[0] = value_id;
        CHECK(perk_slots_write(0, &sibling) == KILN_OK);
        CHECK(run(Equip, Other, 0).rbx == value_id && run(Equip, Entity, 0).rbx == Modded);
        for (auto site : {Armor, Damage})
            CHECK(run(site, Other, 0).rcx == value_id && run(site, Entity, 0).rcx == Modded);
    }
    sibling.mask = 0;
    CHECK(perk_slots_write(0, &sibling) == KILN_OK && run(Equip, Other, 0).rbx == base[0]);
    for (auto site : {Armor, Damage}) {
        CHECK(run(site, Entity, 0).rcx == Modded);
        CHECK(run(site, Entity, 1).rcx == 0);
        CHECK(run(site, Entity, 2).rcx == 49);
        CHECK(run(site, Entity, 3).rcx == base[3]);
        CHECK(run(site, Other, 0).rcx == base[0]);
        CHECK(run(site, Entity, 0, Type + 1).rcx == base[0]);
        CHECK(run(site, Entity, 0, Type, 9).rcx == base[0]);
    }
    CHECK(run(Equip, Entity, 0).rbx == Modded);
    auto hidden = run(Equip, Entity, 1);
    CHECK(hidden.rbx == 0 && hidden.rsi == 1);
    CHECK(run(Equip, Entity, 2).rbx == 49 && run(Equip, Entity, 2).rsi == 4);
    CHECK(run(Equip, Entity, 4).rbx == base[4]);  // locked and still dormant
    CHECK(run(Equip, Other, 1).rbx == base[1] && run(Equip, Other, 1).rsi == 4);
    auto invalid = a;
    invalid.ids[4] = 888;
    CHECK(perk_slots_write(7, &invalid) == KILN_ERR_INVALID_ARGUMENT && read().ids[4] == 48);
    base[3] = 50;  // a later type change reaches inherited slots
    CHECK(read().ids[3] == 50);
    // The game executes its three consumers on workers while a tick writer publishes the whole row.
    std::atomic<bool> bad_read{false};
    std::thread worker([&] {
        for (int i = 0; i < 20000; ++i) {
            auto id = run(Damage, Entity, 0).rcx;
            if ((id != 41 && id != Modded) || run(Armor, Other, 0).rcx != 41) bad_read.store(true);
        }
    });
    auto clear = a;
    clear.mask = 0;
    for (int i = 0; i < 2000; ++i)
        if (perk_slots_write(7, (i & 1) ? &a : &clear) != KILN_OK) bad_read.store(true);
    worker.join();
    CHECK(!bad_read.load());
    CHECK(perk_slots_write(7, &clear) == KILN_OK && read().mask == 0);
    CHECK(run(Equip, Entity, 1).rsi == 4 && run(Equip, Entity, 1).rbx == 42);
    CHECK(run(Armor, Entity, 0).rcx == 41 && run(Damage, Entity, 0).rcx == 41);
    base[2] = 0;
    CHECK(perk_slots_write(7, &a) == KILN_OK && run(Equip, Entity, 2).rbx == 49);
    CHECK(perk_slots_write(7, &clear) == KILN_OK && run(Equip, Entity, 2).rsi == 2 && read().mask == 0);
    CHECK(perk_slots_write(0, &a) == KILN_OK);
    ++stamp;
    CHECK(run(Equip, Entity, 0).rbx == 41 && read().mask == 0);
    CHECK(perk_slots_write(0, &a) == KILN_ERR_NOT_FOUND);
    a.stamp = stamp;
    CHECK(perk_slots_write(0, &a) == KILN_OK);
    ++epoch;
    CHECK(run(Equip, Entity, 0).rbx == 41 && read().mask == 0);
    perks_pre();
    CHECK(read().mask == 0 && run(Armor, Entity, 0).rcx == 41);
    CHECK(perk_slots_write(0, &a) == KILN_OK);
    invalidate_during_lookup = true;
    CHECK(perk_slots_write(7, &a) == KILN_ERR_NOT_FOUND);
    CHECK(read().mask == 0 && run(Damage, Entity, 0).rcx == 41);
    a.stamp = stamp;
    CHECK(perk_slots_write(7, &a) == KILN_OK);
    reg = 11;
    CHECK(read().mask == 0 && run(Damage, Entity, 0, Type, reg).rcx == 41);
    CHECK(perk_slots_write(7, &a) == KILN_OK);
    CHECK(run(Damage, Entity, 0, Type, reg).rcx == Modded && run(Damage, Entity, 0).rcx == 41);
    clear.stamp = stamp;
    clear.ids[0] = 50;
    clear.mask = 1;
    switch_world_during_lookup = true;
    CHECK(perk_slots_write(7, &clear) == KILN_ERR_UNAVAILABLE);
    --world;
    CHECK(read().ids[0] == Modded);
    perks_world_reset();
    CHECK(read().mask == 0 && run(Damage, Entity, 0, Type, reg).rcx == 41);
    // A hosted game closes its world and hosts another in the same process (a dedicated server restarts the whole process):
    // the three links stay installed, the rows went with the world, and the next world steers at its own registry only.
    const int links = installs, closed = reg;
    world = 300;
    reg = 30;
    ++epoch;
    ++stamp;
    a.stamp = stamp;
    CHECK(read().mask == 0 && run(Damage, Entity, 0, Type, closed).rcx == 41);
    CHECK(perk_slots_write(7, &a) == KILN_OK && installs == links);
    for (auto site : {Armor, Damage}) {
        CHECK(run(site, Entity, 0, Type, reg).rcx == Modded && run(site, Entity, 2, Type, reg).rcx == 49);
        CHECK(run(site, Entity, 0, Type, closed).rcx == base[0] && run(site, Entity, 0, Type, 9).rcx == base[0]);
    }
    CHECK(run(Equip, Entity, 0, Type, reg).rbx == Modded && run(Equip, Entity, 0, Type, closed).rbx == base[0]);
    perks_world_reset();
    CHECK(read().mask == 0 && run(Damage, Entity, 0, Type, reg).rcx == 41);
    std::printf("PASS %d perk checks with the production API, consumers and concurrent readers\n", checks);
}
