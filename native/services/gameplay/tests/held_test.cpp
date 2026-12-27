// SPDX-License-Identifier: MIT
// kiln.gameplay.protect's held client actions (since 0.2.0-dev.32.18) on the host, end to end with the real pieces: this
// service's Pre (gameplay.cpp on_pre: the Pre read of PlayerInput, protect_pre, discard_pre), kiln.playerstate's hold
// point (players/held_inputs.h, client_leases.h), and Kiln.Players' reader as PlayerStateEvents.Pump and Kiln.Gameplay's
// ProtectHolds run it (a selective lease for the inputs held_input wants, then held_decide for each held action and
// client_action_decide with the verdict). A made-up world: components, positions and the game's two programs that run a
// versioned action (inventory_actions, base_player_action: a new version runs once and is stored as consumed).
//
// The step as the game runs it (docs/re/player-state.md, "How a client's input gets there"): Pre, then SimStep's input
// copy (a client's action lands in PlayerInput here), then DeliverEvents (kiln.playerstate's hold point), then the
// programs. Each case sends its action through that copy. Checks: a refused action never changes the world and its
// version is consumed; an allowed one runs exactly once; each event once; objects before zones; handler overrides; a
// Destroy's protection before its DISCARD event; consecutive and mixed presses; a lease that ends; nothing held when
// nothing judges; a player who leaves and another on the same entity id; a world that stops; a faulting subscriber; a
// version judged in Pre and held after it.
//
// -DKILN_HELD_BEFORE builds the harness without Kiln.Players' lease and reader for these actions, against whatever
// sources it is given.
#include "../gameplay.cpp"

#include <algorithm>
#include <array>
#include <cstdio>
#include <map>
#include <string>
#include <vector>

#include "../../players/held_inputs.h"
#include "../held_layout.h"
#include "services/kiln_gameplay_protect.h"
#include "services/kiln_types.h"

namespace kg {
KilnResult component_change(KilnOwner, KilnEntity, uint32_t, const void*, uint32_t, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult workshop_recipes(uint32_t, uint32_t*, uint32_t, uint32_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult recipe(uint32_t, KilnGameplayRecipe*) { return KILN_ERR_UNAVAILABLE; }
KilnResult inject(const KilnGameplayInject*) { return KILN_ERR_UNAVAILABLE; }
bool program_active() { return false; }
uint16_t program_pid() { return 0; }
void program_world_reset() {}
bool seh_call(WalkFn, void*, unsigned long*) { return false; }
bool seh_build_target(uintptr_t) { return true; }
}  // namespace kg

namespace {
int checks = 0, failed = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failed; std::printf("FAIL %s:%d %s\n", g_case, __LINE__, #x); } } while (0)
const char* g_case = "";

using kiln::playerstate::ActionLayout;
using kiln::playerstate::ClientLeases;
using kiln::playerstate::HeldInputs;
using kiln::playerstate::HeldOwner;

// ---- the layout of the test's PlayerInput (as the reflected one: fromClient at 0, each action at its offset) ----
struct Act {
    const char* name;
    int64_t base, version;
    uint32_t bytes;
    int64_t consumed;  // in ServerConsumedPlayerInput
};
// kiln.playerstate's action list; index 0 is an unrelated action
const Act kActs[] = {
    {"changeEquipmentAction", 0x300, 0x300, 16, 0x40},
    {"inventoryTransferAction", 0x8, 0x8, 32, 0x4},
    {"sortInventoryAction", 0x70, 0x70, 8, 0x8},
    {"areaDepositPermissionAction", 0x100, 0x108, 12, 0xC},
    {"upgradeStorageAction", 0x10c, 0x144, 60, 0x10},
    {"flameAltarAction", 0x214, 0x218, 12, 0x14},
    {"itemAction", 0x1e4, 0x1f4, 24, 0x18},
};
enum : uint32_t { A_EQUIP, A_TRANSFER, A_SORT, A_DEPOSIT, A_UPGRADE, A_ALTAR, A_ITEM, A_COUNT };
constexpr uint32_t kPiSize = 0x5c8, kScSize = 0x80;

const std::map<std::string, int64_t> kConstants = {
    {"world.storage", 0x10},
    {"gameplay/pi.transfer.version", 0x8}, {"gameplay/pi.transfer.source", 0xC}, {"gameplay/pi.transfer.target", 0x10},
    {"gameplay/pi.transfer.slot", 0x14}, {"gameplay/pi.transfer.to_slot", 0x1C}, {"gameplay/pi.transfer.type", 0x24},
    {"gameplay/pi.transfer.flags", 0x25}, {"gameplay/pi.transfer.amount", 0x26}, {"gameplay/scpi.transfer", 0x4},
    {"gameplay/pi.sort.version", 0x70}, {"gameplay/pi.sort.target", 0x74}, {"gameplay/scpi.sort", 0x8},
    {"gameplay/pi.deposit.version", 0x108}, {"gameplay/pi.deposit.target", 0x100}, {"gameplay/pi.deposit.enable", 0x104},
    {"gameplay/scpi.deposit", 0xC},
    {"gameplay/pi.upgrade.version", 0x144}, {"gameplay/pi.upgrade.storage", 0x10c}, {"gameplay/scpi.upgrade", 0x10},
    {"gameplay/pi.altar.version", 0x218}, {"gameplay/pi.altar.base", 0x214}, {"gameplay/pi.altar.type", 0x21c},
    {"gameplay/scpi.altar", 0x14},
    {"gameplay/pi.item.version", 0x1f4}, {"gameplay/pi.item.type", 0x1f8}, {"gameplay/pi.item.slot", 0x1e4},
    {"gameplay/scpi.item", 0x18},
};
std::map<std::string, int64_t> g_constants = kConstants;

// ---- a made-up kiln.types: PlayerInput {fromClient (a typedef of the group) at 0, fromAdminClient at 0x400} ----
struct FType {
    std::string qn;
    uint8_t kind;
    uint32_t size;
    std::vector<std::pair<std::string, std::pair<const FType*, uint64_t>>> fields;
    const FType* inner = nullptr;
};
std::vector<FType*> g_types_all;
FType* make(std::string qn, uint8_t kind, uint32_t size) {
    auto* t = new FType{std::move(qn), kind, size, {}, nullptr};
    g_types_all.push_back(t);
    return t;
}
FType* g_pi_type = nullptr;
FType* g_from_client = nullptr;
FType* g_admin_action = nullptr;
bool g_types_on = true;
uint32_t g_pi_hash = 0;

void build_types() {
    FType* u32 = make("keen::uint32", KILN_TYPE_U32, 4);
    FType* vd = make("keen::ecs::ClientActionVersion", KILN_TYPE_STRUCT, 4);
    vd->fields.push_back({"value", {u32, 0}});
    g_from_client = make("keen::ecs::ClientInputData", KILN_TYPE_STRUCT, 0x3f0);
    for (uint32_t i = 0; i < A_COUNT; ++i) {
        FType* a = make(std::string("keen::ecs::") + kActs[i].name, KILN_TYPE_STRUCT, kActs[i].bytes);
        if (kActs[i].version > kActs[i].base) a->fields.push_back({"targetEntityId", {u32, 0}});
        a->fields.push_back({"versionData", {vd, static_cast<uint64_t>(kActs[i].version - kActs[i].base)}});
        const FType* field_type = a;
        if (i == A_ALTAR) {  // one action through a typedef, as the game's reflection has some
            FType* td = make("keen::ecs::FlameAltarActionAlias", KILN_TYPE_TYPEDEF, kActs[i].bytes);
            td->inner = a;
            field_type = td;
        }
        g_from_client->fields.push_back({kActs[i].name, {field_type, static_cast<uint64_t>(kActs[i].base)}});
    }
    FType* group_alias = make("keen::ecs::ClientInput", KILN_TYPE_TYPEDEF, 0x3f0);
    group_alias->inner = g_from_client;
    FType* admin = make("keen::ecs::AdminInputData", KILN_TYPE_STRUCT, 0x100);
    g_admin_action = make("keen::ecs::AdminTeleportAction", KILN_TYPE_STRUCT, 16);
    g_admin_action->fields.push_back({"versionData", {vd, 12}});
    admin->fields.push_back({"adminTeleport", {g_admin_action, 0}});
    g_pi_type = make("keen::ecs::PlayerInput", KILN_TYPE_STRUCT, kPiSize);
    g_pi_type->fields.push_back({"fromClient", {group_alias, 0}});
    g_pi_type->fields.push_back({"fromAdminClient", {admin, 0x400}});
    g_pi_hash = kg::ecs_hash("PlayerInput");
}

const KilnType* KILN_CALL types_by_hash(uint32_t h) {
    return g_types_on && h == g_pi_hash ? reinterpret_cast<const KilnType*>(g_pi_type) : nullptr;
}
KilnResult KILN_CALL types_info(const KilnType* t, KilnTypeInfo* out) {
    const auto* f = reinterpret_cast<const FType*>(t);
    if (!f || !out) return KILN_ERR_INVALID_ARGUMENT;
    out->qualified_name = KilnStr{f->qn.data(), f->qn.size()};
    out->name = out->qualified_name;
    out->type_size = f->size;
    out->kind = f->kind;
    out->field_count = static_cast<uint32_t>(f->fields.size());
    out->inner = reinterpret_cast<const KilnType*>(f->inner);
    return KILN_OK;
}
KilnResult KILN_CALL types_field(const KilnType* t, uint32_t i, KilnTypeField* out) {
    const auto* f = reinterpret_cast<const FType*>(t);
    if (!f || i >= f->fields.size()) return KILN_ERR_NOT_FOUND;
    const auto& fd = f->fields[i];
    out->name = KilnStr{fd.first.data(), fd.first.size()};
    out->type = reinterpret_cast<const KilnType*>(fd.second.first);
    out->offset = fd.second.second;
    return KILN_OK;
}
KilnTypesApi g_types_api{};

// ---- the made-up world ----
constexpr KilnEntity P1 = 1, P2 = 2;
constexpr KilnEntity kChest = 4000, kChestInv = 4001, kChest2 = 4200, kChest2Inv = 4201, kAltar = 4100;
constexpr KilnEntity kP1Inv = 5001, kP2Inv = 5002;
std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> g_comps;
std::map<uint32_t, std::array<int64_t, 3>> g_pos;
uintptr_t g_world = 0x7000;
uint32_t H_PI, H_SC, H_INV, H_SETUP, H_OWNER, H_BASE, H_OFFER;

std::vector<uint8_t>& comp(uint32_t hash, uint32_t e, size_t size) {
    auto& v = g_comps[{hash, e}];
    if (v.size() < size) v.resize(size);
    return v;
}
uint8_t* pi(KilnEntity e) { auto it = g_comps.find({H_PI, e}); return it == g_comps.end() ? nullptr : it->second.data(); }
uint8_t* sc(KilnEntity e) { auto it = g_comps.find({H_SC, e}); return it == g_comps.end() ? nullptr : it->second.data(); }
template <class T> T rd(const uint8_t* p, int64_t o) { T v; std::memcpy(&v, p + o, sizeof v); return v; }
template <class T> void wr(uint8_t* p, int64_t o, T v) { std::memcpy(p + o, &v, sizeof v); }

void set_pos(KilnEntity e, double x, double y, double z) { g_pos[e] = {kg::m_to_fixed(x), kg::m_to_fixed(y), kg::m_to_fixed(z)}; }

void stack(KilnEntity inv, uint8_t slot, uint32_t item, uint32_t count) {
    auto& v = comp(H_INV, inv, 96);
    wr<uint32_t>(v.data(), slot * 12, item);
    wr<uint32_t>(v.data(), slot * 12 + 4, count);
}
uint32_t item_at(KilnEntity inv, uint8_t slot) { return rd<uint32_t>(comp(H_INV, inv, 96).data(), slot * 12); }
uint32_t count_at(KilnEntity inv, uint8_t slot) { return rd<uint32_t>(comp(H_INV, inv, 96).data(), slot * 12 + 4); }

void container(KilnEntity owner, KilnEntity inv, uint8_t flags) {
    auto& setup = comp(H_SETUP, owner, 96);
    wr<uint32_t>(setup.data(), 0, inv);
    setup[80] = flags;
    wr<uint32_t>(comp(H_OWNER, inv, 4).data(), 0, owner);
    comp(H_INV, inv, 96);
}

struct Client {
    HeldOwner who;
    bool present = false;
};
std::map<KilnEntity, Client> g_clients;
uint64_t g_session = 1;

void join(KilnEntity e, uint64_t handle) {
    comp(H_PI, e, kPiSize).assign(kPiSize, 0);
    comp(H_SC, e, kScSize).assign(kScSize, 0);
    g_clients[e] = Client{HeldOwner{g_world, g_session, handle, handle * 10}, true};
    container(e, e == P1 ? kP1Inv : kP2Inv, 1 /* InventoryFlags IsPlayer */);
    set_pos(e, 0, 0, 0);
}
void leave(KilnEntity e) {
    g_comps.erase({H_PI, e});
    g_comps.erase({H_SC, e});
    g_clients.erase(e);
}

// ---- the game's two programs: a version that differs from the consumed one runs once and is stored ----
struct Effects {
    int transfers = 0, destroys = 0, sorts = 0, deposits = 0, upgrades = 0, trashes = 0, altar[4] = {};
    int altar_total() const { return altar[0] + altar[1] + altar[2] + altar[3]; }
} g_fx;
std::vector<std::string> g_order;  // what ran, in order

void run_programs() {
    for (auto& [e, c] : g_clients) {
        uint8_t* p = pi(e);
        uint8_t* s = sc(e);
        if (!p || !s) continue;
        for (uint32_t a = 0; a < A_COUNT; ++a) {
            const Act& x = kActs[a];
            const uint32_t v = rd<uint32_t>(p, x.version);
            if (v == rd<uint32_t>(s, x.consumed)) continue;
            wr<uint32_t>(s, x.consumed, v);
            g_order.push_back(std::string(x.name) + "#" + std::to_string(v));
            const uint8_t* b = p + x.base;
            switch (a) {
            case A_TRANSFER: {
                const uint32_t from = rd<uint32_t>(b, 0xC), to = rd<uint32_t>(b, 0x14);
                const uint8_t from_i = b[0x10], to_i = b[0x18], type = b[0x1C];
                if (type == 4) {  // Destroy
                    stack(from, from_i, 0, 0);
                    ++g_fx.destroys;
                } else {
                    const uint32_t it = item_at(from, from_i), n = count_at(from, from_i);
                    stack(from, from_i, 0, 0);
                    stack(to, to_i, it, count_at(to, to_i) + n);
                    ++g_fx.transfers;
                }
                break;
            }
            case A_SORT: ++g_fx.sorts; break;
            case A_DEPOSIT: ++g_fx.deposits; break;
            case A_UPGRADE: ++g_fx.upgrades; break;
            case A_ALTAR: ++g_fx.altar[b[8] & 3]; break;
            case A_ITEM:
                if (b[20] == 2) {  // Trash
                    stack(rd<uint32_t>(b, 0), b[4], 0, 0);
                    ++g_fx.trashes;
                }
                break;
            default: break;
            }
        }
    }
}

// ---- kiln.playerstate's hold point, with its ports on the made-up world ----
HeldInputs g_hold;
ClientLeases g_leases{8};
std::vector<ActionLayout> g_layouts;
struct Ports {
    uint8_t* input(uint32_t e) { return pi(e); }
    uint8_t* consumed(uint32_t e) { return sc(e); }
    bool owner(uint32_t e, HeldOwner* out) {
        auto it = g_clients.find(e);
        if (it == g_clients.end() || !pi(e)) return false;
        *out = it->second.who;
        return true;
    }
    bool copy(void* dst, const void* src, size_t n) {
        std::memcpy(dst, src, n);
        return true;
    }
};

// ---- the client: its actions queued for the next step's input copy ----
struct Send {
    KilnEntity e;
    uint32_t act;
    std::vector<uint8_t> bytes;  // the action's struct (version included)
};
std::vector<Send> g_queue;
std::map<KilnEntity, uint32_t> g_tick;  // a client's version is its own tick count

uint32_t next_version(KilnEntity e) { return g_tick[e] += 3; }
void send_transfer(KilnEntity e, uint32_t src_owner, uint32_t from, uint8_t fi, uint32_t dst_owner, uint32_t to, uint8_t ti,
                   uint8_t type = KILN_GAMEPLAY_TRANSFER_ALL, uint8_t flags = 0) {
    std::vector<uint8_t> b(32);
    wr<uint32_t>(b.data(), 0, next_version(e));
    wr<uint32_t>(b.data(), 4, src_owner);
    wr<uint32_t>(b.data(), 8, dst_owner);
    wr<uint32_t>(b.data(), 0xC, from);
    b[0x10] = fi;
    wr<uint32_t>(b.data(), 0x14, to);
    b[0x18] = ti;
    b[0x1C] = type;
    b[0x1D] = flags;
    g_queue.push_back({e, A_TRANSFER, b});
}
void send_op(KilnEntity e, uint32_t act, uint32_t target, uint8_t enable = 1) {
    std::vector<uint8_t> b(kActs[act].bytes);
    const int64_t vo = kActs[act].version - kActs[act].base;
    wr<uint32_t>(b.data(), vo, next_version(e));
    if (act == A_SORT) wr<uint32_t>(b.data(), 4, target);
    else {
        wr<uint32_t>(b.data(), 0, target);
        if (act == A_DEPOSIT) b[4] = enable;
    }
    g_queue.push_back({e, act, b});
}
void send_altar(KilnEntity e, uint32_t altar, uint8_t type) {
    std::vector<uint8_t> b(12);
    wr<uint32_t>(b.data(), 0, altar);
    wr<uint32_t>(b.data(), 4, next_version(e));
    b[8] = type;
    g_queue.push_back({e, A_ALTAR, b});
}
void send_trash(KilnEntity e, uint32_t inv, uint8_t slot) {
    std::vector<uint8_t> b(24);
    wr<uint32_t>(b.data(), 0, inv);
    b[4] = slot;
    wr<uint32_t>(b.data(), 16, next_version(e));
    b[20] = 2;  // Trash
    g_queue.push_back({e, A_ITEM, b});
}

// ---- events, as a native subscriber sees them ----
struct Seen {
    uint32_t kind, op, flags, zone, object, target, extra;
};
std::vector<Seen> g_events;
uint32_t g_verdict_kind = 0, g_verdict = KILN_GAMEPLAY_KEEP;  // the subscriber's answer to events of one kind
bool g_allow_denied = false;  // the subscriber allows what an object or a zone refused (a handler override)
bool g_fault = false;         // the subscriber faults on its next event
uint32_t KILN_CALL on_event(KilnGameplayEvent* ev, void*) {
    g_events.push_back({ev->kind, ev->op, ev->flags, ev->zone, ev->object, ev->target, ev->extra});
    if (g_allow_denied && (ev->flags & KILN_GAMEPLAY_F_DENIED)) return KILN_GAMEPLAY_ALLOW;
    return ev->kind == g_verdict_kind ? g_verdict : static_cast<uint32_t>(KILN_GAMEPLAY_KEEP);
}
int events(uint32_t kind) {
    int n = 0;
    for (const auto& s : g_events) n += s.kind == kind;
    return n;
}
const Seen* last(uint32_t kind) {
    for (auto it = g_events.rbegin(); it != g_events.rend(); ++it)
        if (it->kind == kind) return &*it;
    return nullptr;
}

// ---- the fake core ----
const KilnGameplayProtectApi* g_protect = nullptr;
KilnApi g_api_fake{};
std::vector<std::string> g_log;
KilnHandle g_sub = 0;

bool KILN_CALL api_feature(KilnStr n) {
    const auto s = kg::sv(n);
    return s == "gameplay.transfer" || s == "gameplay.container_ops" || s == "gameplay.altar_actions" ||
           s == "gameplay.discard" || s == "gameplay.kinds";
}
KilnResult KILN_CALL api_constant(KilnStr n, int64_t* out) {
    auto it = g_constants.find(std::string(kg::sv(n)));
    if (it == g_constants.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
KilnResult KILN_CALL api_symbol(KilnStr n, uintptr_t* out) {
    const auto s = kg::sv(n);
    *out = s == "GetComponent" ? 0x100 : s == "GetEntityTransform" ? 0x200 : 0;
    return *out ? KILN_OK : KILN_ERR_NOT_FOUND;
}
const void* KILN_CALL api_service(KilnStr n, uint32_t) {
    return kg::sv(n) == KILN_TYPES_SERVICE ? &g_types_api : nullptr;
}
KilnResult KILN_CALL api_register(KilnOwner, KilnStr n, const void* table) {
    if (kg::sv(n) == KILN_GAMEPLAY_PROTECT_SERVICE) g_protect = static_cast<const KilnGameplayProtectApi*>(table);
    return KILN_OK;
}
void KILN_CALL api_log(KilnOwner, int32_t, KilnStr t) { g_log.emplace_back(kg::sv(t)); }
uintptr_t KILN_CALL api_world() { return g_world; }
bool KILN_CALL api_tick() { return true; }
KilnResult KILN_CALL api_subscribe_tick(KilnOwner, int32_t, KilnTickFn, void*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }

// ---- Kiln.Players' reader: the named lease of the wanted inputs, then each held action answered once ----
constexpr uint64_t kNamedOwner = 77;
uint32_t ps_index(const char* action) {
    for (uint32_t i = 0; i < A_COUNT; ++i)
        if (std::strcmp(kActs[i].name, action) == 0) return i;
    return UINT32_MAX;
}
int g_decides = 0;
std::vector<KilnEntity> g_unlisted;  // players Kiln.Players does not watch yet (its roster lags a join)

void reader() {
#ifndef KILN_HELD_BEFORE
    std::vector<uint32_t> actions;
    std::map<uint32_t, uint32_t> held_index;  // playerstate action -> held_input index
    std::map<uint32_t, bool> on;
    for (uint32_t i = 0;; ++i) {
        KilnGameplayHeldInput hi{};
        hi.size = sizeof hi;
        if (g_protect->held_input(i, &hi) != KILN_OK) break;
        const uint32_t a = ps_index(hi.action);
        if (a == UINT32_MAX || hi.state != KILN_GAMEPLAY_HELD_READY) continue;
        held_index[a] = i;
        on[a] = hi.wanted != 0;
        if (hi.wanted) actions.push_back(a);
    }
    std::vector<uint32_t> players;
    for (auto& [e, c] : g_clients)
        if (std::find(g_unlisted.begin(), g_unlisted.end(), e) == g_unlisted.end()) players.push_back(e);
    if (actions.empty() || players.empty()) g_leases.set(kNamedOwner, nullptr, 0, nullptr, 0);  // StopNamedLease
    else g_leases.set(kNamedOwner, players.data(), static_cast<uint32_t>(players.size()), actions.data(), static_cast<uint32_t>(actions.size()));
    g_hold.forget_passed_unless(g_leases);
    std::vector<HeldInputs::Held> listed;
    g_hold.list([&](const HeldInputs::Held& h) {
        listed.push_back(h);
        return true;
    });
    for (const auto& h : listed) {
        uint32_t cancel = 0;
        if (held_index.count(h.index) && on[h.index]) {  // ClientActionFilters.Decide: the filters that are on
            const KilnResult rc = g_protect->held_decide(h.entity, held_index[h.index], h.version, h.bytes.data(), kActs[h.index].bytes, &cancel);
            CHECK(rc == KILN_OK);
        }
        ++g_decides;
        g_hold.decide(h.entity, h.index, h.version, cancel != 0);
    }
#endif
}

// One server step: Pre (this service's, then Kiln.Players'), the input copy, the hold point, the programs.
void step() {
    kg::on_pre(nullptr, nullptr);
    reader();
    for (const Send& s : g_queue)  // SimStep's input copy: the client's action as it sent it
        if (uint8_t* p = pi(s.e)) std::memcpy(p + kActs[s.act].base, s.bytes.data(), s.bytes.size());
    g_queue.clear();
    g_leases.age();
    Ports ports;
    g_hold.hold_point(ports, g_layouts, g_leases, [](uint32_t i) { return i < A_COUNT; });
    run_programs();
    kg::on_post(nullptr, nullptr);
}
void steps(int n) {
    for (int i = 0; i < n; ++i) step();
}

// ---- protection ----
std::vector<uint32_t> g_objects, g_zones;
uint32_t protect_object(KilnEntity e, uint32_t deny) {
    KilnGameplayObject o{};
    o.size = sizeof o;
    o.entity = e;
    o.deny = deny;
    uint32_t id = 0;
    CHECK(g_protect->object_add(9, &o, &id) == KILN_OK);
    g_objects.push_back(id);
    return id;
}
uint32_t zone_around(KilnEntity e, uint32_t deny) {
    KilnGameplayZone z{};
    z.size = sizeof z;
    z.deny = deny;
    z.shape = KILN_GAMEPLAY_ZONE_SPHERE;
    const auto& p = g_pos[e];
    z.center = KilnVec3{kg::fixed_to_m(p[0]), kg::fixed_to_m(p[1]), kg::fixed_to_m(p[2])};
    z.radius = 5;
    uint32_t id = 0;
    CHECK(kg::zone_add(9, &z, &id) == KILN_OK);
    g_zones.push_back(id);
    return id;
}

void reset_world() {
    // what a case leaves: objects, zones, subscribers, held actions and leases
    for (const uint32_t id : g_objects) g_protect->object_remove(id);
    for (const uint32_t id : g_zones) kg::zone_remove(id);
    g_objects.clear();
    g_zones.clear();
    if (g_sub) kg::t_unsubscribe(g_sub);
    g_sub = 0;
    g_hold.world_stopped(g_leases);
    kg::protect_world_reset();
    g_comps.clear();
    g_clients.clear();
    g_queue.clear();
    g_events.clear();
    g_order.clear();
    g_fx = Effects{};
    g_verdict_kind = 0;
    g_verdict = KILN_GAMEPLAY_KEEP;
    g_allow_denied = g_fault = false;
    g_decides = 0;
    g_unlisted.clear();
    join(P1, 11);
    container(kChest, kChestInv, 0);
    set_pos(kChest, 10, 0, 10);
    comp(H_OFFER, kChest, 8);
    container(kChest2, kChest2Inv, 0);
    set_pos(kChest2, -40, 0, -40);
    comp(H_OFFER, kChest2, 8);
    comp(H_BASE, kAltar, 8);
    set_pos(kAltar, 50, 0, 50);
    stack(kChestInv, 0, 0xA1, 5);
    stack(kChestInv, 1, 0xA2, 7);
    stack(kChest2Inv, 0, 0xB1, 3);
    stack(kP1Inv, 0, 0xC1, 2);
    stack(kP1Inv, 3, 0xC3, 9);
    steps(2);  // a quiet start: the scan sees the players
}
void subscribe(uint32_t mask) {
    CHECK(kg::t_subscribe(5, mask, &on_event, nullptr, &g_sub) == KILN_OK);
}
constexpr uint32_t bit(uint32_t k) { return 1u << k; }
constexpr uint32_t kAll = bit(KILN_GAMEPLAY_TRANSFER) | bit(KILN_GAMEPLAY_CONTAINER_OP) | bit(KILN_GAMEPLAY_ALTAR) | bit(KILN_GAMEPLAY_DISCARD);
uint32_t consumed(KilnEntity e, uint32_t act) { return rd<uint32_t>(sc(e), kActs[act].consumed); }
uint32_t sent(KilnEntity e) { return g_tick[e]; }

KilnGameplayProtectStatus status() {
    KilnGameplayProtectStatus st{};
    st.size = sizeof st;
    g_protect->status(&st);
    return st;
}

// ================================================================ cases ====
void case_transfer_object() {
    g_case = "transfer_object";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    const auto st0 = status();
    const auto hs0 = g_hold.stats;
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    steps(3);
    const auto st1 = status();
#ifndef KILN_HELD_BEFORE
    CHECK(g_hold.stats.held == hs0.held + 1 && g_hold.stats.dropped == hs0.dropped + 1 && g_hold.stats.ran == hs0.ran);
#endif
    CHECK(st1.transfers_seen == st0.transfers_seen + 1 && st1.transfers_canceled == st0.transfers_canceled + 1);
    CHECK(g_fx.transfers == 0);
    CHECK(item_at(kChestInv, 0) == 0xA1 && count_at(kChestInv, 0) == 5);
    CHECK(item_at(kP1Inv, 1) == 0);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 1);
    const Seen* s = last(KILN_GAMEPLAY_TRANSFER);
    CHECK(s && s->object != 0 && s->zone == 0 && (s->flags & KILN_GAMEPLAY_F_CANCELED));
    CHECK(consumed(P1, A_TRANSFER) == sent(P1));  // marked consumed: the game will not run it later either
    steps(3);
    CHECK(g_fx.transfers == 0 && events(KILN_GAMEPLAY_TRANSFER) == 1);
}

void case_transfer_into_protected() {
    g_case = "transfer_into_protected";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    send_transfer(P1, P1, kP1Inv, 0, kChest, kChestInv, 4);  // both sides are checked: into the chest too
    steps(3);
    CHECK(g_fx.transfers == 0 && item_at(kP1Inv, 0) == 0xC1 && item_at(kChestInv, 4) == 0);
}

void case_transfer_zone_and_object_order() {
    g_case = "transfer_zone_object_order";
    reset_world();
    const uint32_t obj = protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    zone_around(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    steps(3);
    const Seen* s = last(KILN_GAMEPLAY_TRANSFER);
    CHECK(s && s->object == obj && s->zone == 0);  // objects first
    CHECK(g_fx.transfers == 0);
    g_protect->object_remove(obj);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    steps(3);
    s = last(KILN_GAMEPLAY_TRANSFER);
    CHECK(s && s->object == 0 && s->zone != 0);  // then zones
    CHECK(g_fx.transfers == 0 && events(KILN_GAMEPLAY_TRANSFER) == 2);
}

void case_transfer_allowed() {
    g_case = "transfer_allowed";
    reset_world();
    subscribe(kAll);  // nothing protects: the subscriber alone judges
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    step();
    CHECK(g_fx.transfers == 0);  // held in the step it arrives
    step();
    CHECK(g_fx.transfers == 1);  // and run in the next
    steps(2);
    CHECK(g_fx.transfers == 1);
    CHECK(item_at(kP1Inv, 1) == 0xA1 && count_at(kP1Inv, 1) == 5 && item_at(kChestInv, 0) == 0);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 1);
    const Seen* s = last(KILN_GAMEPLAY_TRANSFER);
    CHECK(s && !(s->flags & KILN_GAMEPLAY_F_CANCELED) && s->target == kChest && s->extra == P1);
    steps(3);
    CHECK(g_fx.transfers == 1 && events(KILN_GAMEPLAY_TRANSFER) == 1);
}

void case_transfer_subscriber_cancels() {
    g_case = "transfer_subscriber_cancels";
    reset_world();
    subscribe(kAll);
    g_verdict_kind = KILN_GAMEPLAY_TRANSFER;
    g_verdict = KILN_GAMEPLAY_CANCEL;
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    steps(3);
    CHECK(g_fx.transfers == 0 && item_at(kChestInv, 0) == 0xA1 && events(KILN_GAMEPLAY_TRANSFER) == 1);
}

void case_transfer_override() {
    g_case = "transfer_override";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    g_allow_denied = true;  // a handler allows what the object refused
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    steps(3);
    CHECK(g_fx.transfers == 1 && item_at(kP1Inv, 1) == 0xA1);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 1);
    const Seen* s = last(KILN_GAMEPLAY_TRANSFER);
    CHECK(s && s->object != 0 && (s->flags & KILN_GAMEPLAY_F_DENIED));
}

void case_destroy() {
    g_case = "destroy";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    // another inventory's stack: refused as a move out of it, with no event of its own and no DISCARD
    send_transfer(P1, kChest, kChestInv, 1, 0, 0, 0, 4 /* Destroy */);
    steps(3);
    CHECK(g_fx.destroys == 0 && item_at(kChestInv, 1) == 0xA2);
    CHECK(events(KILN_GAMEPLAY_DISCARD) == 0 && events(KILN_GAMEPLAY_TRANSFER) == 0);
    CHECK(consumed(P1, A_TRANSFER) == sent(P1));
    // the player's own stack: its DISCARD event, which a subscriber cancels
    g_verdict_kind = KILN_GAMEPLAY_DISCARD;
    g_verdict = KILN_GAMEPLAY_CANCEL;
    send_transfer(P1, P1, kP1Inv, 3, 0, 0, 0, 4);
    steps(3);
    CHECK(g_fx.destroys == 0 && item_at(kP1Inv, 3) == 0xC3);
    CHECK(events(KILN_GAMEPLAY_DISCARD) == 1);
    const Seen* s = last(KILN_GAMEPLAY_DISCARD);
    CHECK(s && s->op == KILN_GAMEPLAY_DISCARD_DESTROY && s->extra == kP1Inv);
    // not canceled: it runs once
    g_verdict = KILN_GAMEPLAY_KEEP;
    send_transfer(P1, P1, kP1Inv, 3, 0, 0, 0, 4);
    steps(3);
    CHECK(g_fx.destroys == 1 && item_at(kP1Inv, 3) == 0 && events(KILN_GAMEPLAY_DISCARD) == 2);
}

void case_trash() {
    g_case = "trash";
    reset_world();
    subscribe(bit(KILN_GAMEPLAY_DISCARD));  // only a discard handler: item actions are held, transfers are not
    g_verdict_kind = KILN_GAMEPLAY_DISCARD;
    g_verdict = KILN_GAMEPLAY_CANCEL;
    send_trash(P1, kP1Inv, 0);
    steps(3);
    CHECK(g_fx.trashes == 0 && item_at(kP1Inv, 0) == 0xC1);
    CHECK(events(KILN_GAMEPLAY_DISCARD) == 1);
    const Seen* s = last(KILN_GAMEPLAY_DISCARD);
    CHECK(s && s->op == KILN_GAMEPLAY_DISCARD_TRASH);
    g_verdict = KILN_GAMEPLAY_KEEP;
    send_trash(P1, kP1Inv, 0);
    steps(3);
    CHECK(g_fx.trashes == 1 && item_at(kP1Inv, 0) == 0 && events(KILN_GAMEPLAY_DISCARD) == 2);
}

void case_container_ops() {
    g_case = "container_ops";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    send_op(P1, A_SORT, kChest);
    steps(2);
    send_op(P1, A_DEPOSIT, kChest, 1);
    steps(2);
    send_op(P1, A_UPGRADE, kChest);
    steps(3);
    CHECK(g_fx.sorts == 0 && g_fx.deposits == 0 && g_fx.upgrades == 0);
    CHECK(events(KILN_GAMEPLAY_CONTAINER_OP) == 3);
    // the same three on a container nothing protects run, once each
    send_op(P1, A_SORT, kChest2);
    send_op(P1, A_DEPOSIT, kChest2, 0);
    send_op(P1, A_UPGRADE, kChest2);
    steps(3);
    CHECK(g_fx.sorts == 1 && g_fx.deposits == 1 && g_fx.upgrades == 1);
    CHECK(events(KILN_GAMEPLAY_CONTAINER_OP) == 6);
}

void case_altar() {
    g_case = "altar";
    reset_world();
    const uint32_t obj = protect_object(kAltar, KILN_GAMEPLAY_DENY_ALTAR);
    subscribe(kAll);
    for (uint8_t t = 0; t < 4; ++t) {
        send_altar(P1, kAltar, t);
        steps(2);
    }
    steps(2);
    CHECK(g_fx.altar_total() == 0 && events(KILN_GAMEPLAY_ALTAR) == 4);
    const Seen* s = last(KILN_GAMEPLAY_ALTAR);
    CHECK(s && s->object != 0 && s->op == KILN_GAMEPLAY_ALTAR_SET_SPAWN);
    g_protect->object_remove(obj);
    const uint32_t zone = zone_around(kAltar, KILN_GAMEPLAY_DENY_ALTAR);
    send_altar(P1, kAltar, KILN_GAMEPLAY_ALTAR_ABANDON);
    steps(3);
    CHECK(g_fx.altar_total() == 0 && last(KILN_GAMEPLAY_ALTAR)->zone != 0);
    kg::zone_remove(zone);
    for (uint8_t t = 0; t < 4; ++t) {
        send_altar(P1, kAltar, t);
        steps(2);
    }
    steps(2);
    CHECK(g_fx.altar[0] == 1 && g_fx.altar[1] == 1 && g_fx.altar[2] == 1 && g_fx.altar[3] == 1);
    CHECK(events(KILN_GAMEPLAY_ALTAR) == 9);
}

void case_consecutive() {
    g_case = "consecutive";
    reset_world();
    subscribe(kAll);
    // two moves sent in consecutive steps: both judged once, both run, in order
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    step();
    const uint32_t first = sent(P1);
    send_transfer(P1, kChest, kChestInv, 1, P1, kP1Inv, 2);
    steps(4);
    CHECK(g_fx.transfers == 2 && item_at(kP1Inv, 1) == 0xA1 && item_at(kP1Inv, 2) == 0xA2);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 2);
    CHECK(g_order.size() == 2 && g_order[0] == "inventoryTransferAction#" + std::to_string(first));
    // the same with the first refused by a subscriber: the second still runs
    g_verdict_kind = KILN_GAMEPLAY_TRANSFER;
    g_verdict = KILN_GAMEPLAY_CANCEL;
    stack(kChestInv, 0, 0xA1, 5);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 5);
    step();
    send_transfer(P1, P1, kP1Inv, 3, P1, kP1Inv, 6);
    step();  // the first is answered here; the second arrives and is held in turn
    g_verdict = KILN_GAMEPLAY_KEEP;
    g_verdict_kind = 0;
    steps(4);
    CHECK(item_at(kP1Inv, 5) == 0 && item_at(kChestInv, 0) == 0xA1);
    CHECK(item_at(kP1Inv, 6) == 0xC3 && g_fx.transfers == 3 && events(KILN_GAMEPLAY_TRANSFER) == 4);
}

void case_mixed() {
    g_case = "mixed";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    // a refused move, an allowed altar action and an unrelated action in one step
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    send_altar(P1, kAltar, KILN_GAMEPLAY_ALTAR_RECLAIM);
    std::vector<uint8_t> eq(16);
    wr<uint32_t>(eq.data(), 0, next_version(P1));
    g_queue.push_back({P1, A_EQUIP, eq});
    step();
    CHECK(g_order.size() == 1 && g_order[0].rfind("changeEquipmentAction#", 0) == 0);  // not held: runs at once
    steps(3);
    CHECK(g_fx.transfers == 0 && g_fx.altar[1] == 1);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 1 && events(KILN_GAMEPLAY_ALTAR) == 1);
}

void case_nothing_judges() {
    g_case = "nothing_judges";
    reset_world();
    const uint64_t held = g_hold.stats.held;
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    send_altar(P1, kAltar, KILN_GAMEPLAY_ALTAR_ABANDON);
    step();
    CHECK(g_fx.transfers == 1 && g_fx.altar[0] == 1);  // in the step it arrives: nothing is held
    CHECK(g_hold.stats.held == held && g_leases.empty());
    CHECK(g_events.empty());
}

void case_lease_ends() {
    g_case = "lease_ends";
    reset_world();
    const uint32_t obj = protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    step();  // held at the hold point
    CHECK(g_hold.size() == 1 && g_fx.transfers == 0);
    g_protect->object_remove(obj);  // the protection goes before it is answered: nothing judges it, it runs
    steps(3);
    CHECK(g_fx.transfers == 1 && g_leases.empty() && g_hold.empty());
    // a protection added back: held and refused again
    protect_object(kChest2, KILN_GAMEPLAY_DENY_TRANSFER);
    send_transfer(P1, kChest2, kChest2Inv, 0, P1, kP1Inv, 2);
    steps(3);
    CHECK(g_fx.transfers == 1 && item_at(kChest2Inv, 0) == 0xB1);
}

void case_rejoin() {
    g_case = "rejoin";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    step();
    CHECK(g_hold.size() == 1);
    leave(P1);  // the player leaves with an action held
    step();
    CHECK(g_hold.empty() && g_fx.transfers == 0);
    join(P1, 12);  // another player on the same entity id, whose client counts from the same version
    stack(kP1Inv, 0, 0xC1, 2);
    g_tick[P1] -= 3;
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    steps(3);
    CHECK(g_fx.transfers == 0 && item_at(kChestInv, 0) == 0xA1);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 2);  // judged again: an earlier verdict is never reused for it
}

void case_world_restart() {
    g_case = "world_restart";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    step();
    CHECK(g_hold.size() == 1);
    // the world stops: what was held goes unapplied, the objects go inactive
    g_hold.world_stopped(g_leases);
    kg::protect_world_reset();
    ++g_session;
    g_world += 0x1000;
    for (auto& [e, c] : g_clients) c.who = HeldOwner{g_world, g_session, c.who.player, c.who.joined};
    steps(2);
    CHECK(g_fx.transfers == 0);
    // the next world: protected again, judged again
    protect_object(kChest2, KILN_GAMEPLAY_DENY_TRANSFER);
    send_transfer(P1, kChest2, kChest2Inv, 0, P1, kP1Inv, 2);
    steps(3);
    CHECK(g_fx.transfers == 0 && item_at(kChest2Inv, 0) == 0xB1);
    CHECK(consumed(P1, A_TRANSFER) == sent(P1));
}

void case_rejoin_scan() {
    g_case = "rejoin_scan";
    reset_world();
    subscribe(kAll);
    send_transfer(P1, kChest, kChestInv, 1, P1, kP1Inv, 1);  // allowed: its verdict is kept for its version
    steps(3);
    CHECK(g_fx.transfers == 1 && events(KILN_GAMEPLAY_TRANSFER) == 1);
    const uint32_t v = sent(P1);
    leave(P1);
    step();
    // another player on the entity id, not watched yet, whose client sends the same version; the Pre read sees it
    join(P1, 12);
    g_unlisted.push_back(P1);
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    std::vector<uint8_t> b(32);
    wr<uint32_t>(b.data(), 0, v);
    wr<uint32_t>(b.data(), 4, kChest);
    wr<uint32_t>(b.data(), 8, P1);
    wr<uint32_t>(b.data(), 0xC, kChestInv);
    wr<uint32_t>(b.data(), 0x14, kP1Inv);
    b[0x18] = 2;
    b[0x1C] = KILN_GAMEPLAY_TRANSFER_ALL;
    std::memcpy(pi(P1) + kActs[A_TRANSFER].base, b.data(), b.size());
    steps(3);
    CHECK(g_fx.transfers == 1 && item_at(kChestInv, 0) == 0xA1 && item_at(kP1Inv, 2) == 0);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 2);
}

void case_faulting_subscriber() {
    g_case = "faulting_subscriber";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    g_fault = true;  // the subscriber faults: it is removed, the object's refusal stands
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    steps(3);
    CHECK(g_fx.transfers == 0 && item_at(kChestInv, 0) == 0xA1);
}

void case_scan_then_hold() {
    g_case = "scan_then_hold";
    reset_world();
    subscribe(kAll);
    // a version already in PlayerInput at Pre (written between steps, as a lab does): the Pre read judges it, the hold
    // point takes it up after, and the held copy gets that verdict again with no second event
    std::vector<uint8_t> b(32);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    b = g_queue.back().bytes;
    g_queue.clear();
    std::memcpy(pi(P1) + kActs[A_TRANSFER].base, b.data(), b.size());
    steps(3);
    CHECK(g_fx.transfers == 1 && events(KILN_GAMEPLAY_TRANSFER) == 1);
    // and refused in Pre: consumed there, never held
    g_verdict_kind = KILN_GAMEPLAY_TRANSFER;
    g_verdict = KILN_GAMEPLAY_CANCEL;
    send_transfer(P1, kChest, kChestInv, 1, P1, kP1Inv, 2);
    b = g_queue.back().bytes;
    g_queue.clear();
    std::memcpy(pi(P1) + kActs[A_TRANSFER].base, b.data(), b.size());
    const uint64_t held = g_hold.stats.held;
    steps(3);
    CHECK(g_fx.transfers == 1 && item_at(kChestInv, 1) == 0xA2 && events(KILN_GAMEPLAY_TRANSFER) == 2);
    CHECK(g_hold.stats.held == held);
}

// The game runs any version that differs from the consumed one, whatever its number: after a refused move, a move that
// carries an earlier, allowed version's number is held and judged like any other.
void case_earlier_version_number() {
    g_case = "earlier_version_number";
    reset_world();
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    subscribe(kAll);
    send_transfer(P1, P1, kP1Inv, 0, P1, kP1Inv, 2);  // within the player's own inventory: allowed
    const uint32_t first = sent(P1);
    steps(3);
    CHECK(g_fx.transfers == 1 && item_at(kP1Inv, 2) == 0xC1);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);  // out of the protected chest: refused
    steps(3);
    CHECK(g_fx.transfers == 1 && item_at(kChestInv, 0) == 0xA1 && consumed(P1, A_TRANSFER) == sent(P1));
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    wr<uint32_t>(g_queue.back().bytes.data(), 0, first);
    steps(3);
    CHECK(g_fx.transfers == 1 && item_at(kChestInv, 0) == 0xA1 && item_at(kP1Inv, 1) == 0);
    CHECK(consumed(P1, A_TRANSFER) == first);
    CHECK(events(KILN_GAMEPLAY_TRANSFER) == 3);
    CHECK(last(KILN_GAMEPLAY_TRANSFER) && last(KILN_GAMEPLAY_TRANSFER)->object != 0);
}

void case_two_players() {
    g_case = "two_players";
    reset_world();
    join(P2, 21);
    stack(kP2Inv, 0, 0xD1, 1);
    protect_object(kChest, KILN_GAMEPLAY_DENY_TRANSFER);
    send_transfer(P1, kChest, kChestInv, 0, P1, kP1Inv, 1);
    send_transfer(P2, P2, kP2Inv, 0, kChest2, kChest2Inv, 3);
    steps(3);
    CHECK(item_at(kChestInv, 0) == 0xA1 && item_at(kChest2Inv, 3) == 0xD1 && g_fx.transfers == 1);
}

// ---- kiln: a TELEPORTED handler that changes the watch list (a one-shot unwatch, or watching more) ----
std::vector<KilnEntity> g_tp_seen;
int g_tp_action = 0;  // 1: the handler unwatches the entity it heard about, 2: it watches 64 more
uint32_t KILN_CALL on_teleported(KilnGameplayEvent* ev, void*) {
    if (ev->kind != KILN_GAMEPLAY_TELEPORTED) return KILN_GAMEPLAY_KEEP;
    g_tp_seen.push_back(ev->actor);
    if (ev->actor == 100 && g_tp_action == 1) kg::watch(100, false);
    if (ev->actor == 100 && g_tp_action == 2)
        for (KilnEntity e = 500; e < 564; ++e) kg::watch(e, true);
    if (ev->actor == 100 && g_tp_action == 3) {
        g_tp_action = 0;
        kg::teleport_post();  // nested notification must not walk the same counts again
        kg::t_unsubscribe(g_sub);
        g_sub = 0;
    }
    return KILN_GAMEPLAY_KEEP;
}
std::vector<KilnEntity> tp_seen_sorted() {
    std::vector<KilnEntity> v = g_tp_seen;
    std::sort(v.begin(), v.end());
    return v;
}
void case_teleport_watch_changed_by_handler() {
    for (const int action : {1, 2, 3}) {
        g_case = action == 3 ? "teleport_nested_unsubscribe" :
                 action == 1 ? "teleport_unwatch_in_handler" : "teleport_watch_more_in_handler";
        reset_world();
        CHECK(kg::t_subscribe(5, bit(KILN_GAMEPLAY_TELEPORTED), &on_teleported, nullptr, &g_sub) == KILN_OK);
        const uint32_t tpc = kg::ecs_hash("TeleportCount");
        for (const KilnEntity e : {100u, 101u, 102u}) {
            kg::watch(e, true);
            comp(tpc, e, 1)[0] = 0;
        }
        step();
        for (const KilnEntity e : {100u, 101u, 102u}) comp(tpc, e, 1)[0] = 1;  // all three teleported this step
        g_tp_seen.clear();
        g_tp_action = action;
        step();
        g_tp_action = 0;
        CHECK((tp_seen_sorted() == (action == 3 ? std::vector<KilnEntity>{100} : std::vector<KilnEntity>{100, 101, 102})));
        for (const KilnEntity e : {100u, 101u, 102u}) comp(tpc, e, 1)[0] = 2;
        g_tp_seen.clear();
        step();
        // the handler's change took effect: an unwatched 100 reports no more
        if (action == 3) CHECK(g_tp_seen.empty());
        else CHECK((tp_seen_sorted() == (action == 1 ? std::vector<KilnEntity>{101, 102} : std::vector<KilnEntity>{100, 101, 102})));
        for (KilnEntity e = 100; e < 103; ++e) kg::watch(e, false);
        for (KilnEntity e = 500; e < 564; ++e) kg::watch(e, false);
    }
}

void case_teleport_world_replaced() {
    g_case = "teleport_world_replaced";
    reset_world();
    CHECK(kg::t_subscribe(5, bit(KILN_GAMEPLAY_TELEPORTED), &on_teleported, nullptr, &g_sub) == KILN_OK);
    const uint32_t tpc = kg::ecs_hash("TeleportCount");
    kg::watch(100, true);
    comp(tpc, 100, 1)[0] = 0;
    step();
    g_tp_seen.clear();
    g_world += 0x1000;  // no stop, and a mod in the replacement world calls watch before gameplay's Pre
    kg::watch(101, true);
    comp(tpc, 100, 1)[0] = comp(tpc, 101, 1)[0] = 1;
    step();
    CHECK(g_tp_seen.empty());
    comp(tpc, 100, 1)[0] = comp(tpc, 101, 1)[0] = 2;
    step();
    CHECK(g_tp_seen == std::vector<KilnEntity>{101});
    kg::teleport_world_reset();
}

// ---- layouts: held_input's state and reasons ----
void case_layouts() {
    g_case = "layouts";
    reset_world();
    KilnGameplayHeldInput hi{};
    hi.size = sizeof hi;
    uint32_t n = 0;
    while (g_protect->held_input(n, &hi) == KILN_OK) {
        CHECK(hi.state == KILN_GAMEPLAY_HELD_READY);
        CHECK(hi.bytes == kActs[ps_index(hi.action)].bytes);
        ++n;
    }
    CHECK(n == 6);
    KilnGameplayProtectStatus st{};
    st.size = sizeof st;
    CHECK(g_protect->status(&st) == KILN_OK && st.held_inputs == 1);
    uint32_t cancel = 9;
    uint8_t shortp[4] = {};
    CHECK(g_protect->held_decide(P1, 0, 1, shortp, sizeof shortp, &cancel) == KILN_ERR_INVALID_ARGUMENT && cancel == 0);
    std::vector<uint8_t> b(32);
    wr<uint32_t>(b.data(), 0, 41);
    CHECK(g_protect->held_decide(P1, 0, 42, b.data(), 32, &cancel) == KILN_ERR_INVALID_ARGUMENT);  // not its version
    CHECK(g_protect->held_decide(P1, 99, 41, b.data(), 32, &cancel) == KILN_ERR_NOT_FOUND);
}
}  // namespace

// The held field lookup alone (held_layout.h), on the same made-up table: found, unique, typedefs, and refusals.
static void layout_unit() {
    g_case = "held_field";
    using kg::protect::HeldField;
    HeldField f;
    std::string why;
    CHECK(kg::protect::held_field(&g_types_api, g_pi_hash, "upgradeStorageAction", &f, &why));
    CHECK(f.base == 0x10c && f.version == 0x144 && f.bytes == 60 && why.empty());
    CHECK(kg::protect::held_field(&g_types_api, g_pi_hash, "flameAltarAction", &f, &why) && f.version == 0x218);  // via a typedef
    CHECK(kg::protect::held_covers(f, f.base, f.bytes) && kg::protect::held_covers(f, 0x21c, 1));
    CHECK(!kg::protect::held_covers(f, f.base - 1, 4) && !kg::protect::held_covers(f, f.base + 10, 4));
    CHECK(!kg::protect::held_field(&g_types_api, g_pi_hash, "noSuchAction", &f, &why) && why.find("no client action") != std::string::npos);
    CHECK(f.base == -1 && !kg::protect::held_covers(f, 0, 1));
    // another group's action (fromAdminClient at +0x400)
    CHECK(kg::protect::held_field(&g_types_api, g_pi_hash, "adminTeleport", &f, &why) && f.base == 0x400 && f.version == 0x40c);
    // a struct field with no versionData is no client action
    CHECK(!kg::protect::held_field(&g_types_api, g_pi_hash, "versionData", &f, &why));
    g_types_on = false;
    CHECK(!kg::protect::held_field(&g_types_api, g_pi_hash, "itemAction", &f, &why) && why.find("PlayerInput") != std::string::npos);
    g_types_on = true;
    CHECK(!kg::protect::held_field(nullptr, g_pi_hash, "itemAction", &f, &why) && why.find("kiln.types") != std::string::npos);
    // one action in two groups: refused, not guessed
    g_from_client->fields.push_back({"adminTeleport", {g_admin_action, 0x3c0}});
    CHECK(!kg::protect::held_field(&g_types_api, g_pi_hash, "adminTeleport", &f, &why) && why.find("more than one") != std::string::npos);
    g_from_client->fields.pop_back();
    // an action that would reach past PlayerInput's end
    g_pi_type->size = 0x200;
    CHECK(kg::protect::held_field(&g_types_api, g_pi_hash, "inventoryTransferAction", &f, &why));  // still inside
    CHECK(!kg::protect::held_field(&g_types_api, g_pi_hash, "flameAltarAction", &f, &why) && why.find("outside") != std::string::npos);
    g_pi_type->size = kPiSize;
}

int main(int argc, char** argv) {
    const std::string mode = argc > 1 ? argv[1] : "all";
    build_types();
    g_types_api.header = KilnServiceHeader{sizeof g_types_api, KILN_TYPES_VERSION};
    g_types_api.type_by_hash = &types_by_hash;
    g_types_api.type_info = &types_info;
    g_types_api.type_field = &types_field;
    g_api_fake.size = sizeof g_api_fake;
    g_api_fake.log = &api_log;
    g_api_fake.feature = &api_feature;
    g_api_fake.constant = &api_constant;
    g_api_fake.symbol = &api_symbol;
    g_api_fake.service = &api_service;
    g_api_fake.register_service = &api_register;
    g_api_fake.server_world = &api_world;
    g_api_fake.on_tick_thread = &api_tick;
    g_api_fake.subscribe_tick = &api_subscribe_tick;
    if (mode == "mismatch") g_constants["gameplay/pi.altar.version"] = 0x21c;  // sigdb and kiln.types disagree
    KilnGateFunctionsApi gfa{};
    gfa.header = KilnServiceHeader{sizeof gfa, KILN_GATE_FUNCTIONS_VERSION};
    gfa.info = [](uint32_t, KilnGameFuncInfo* out) -> KilnResult {
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = 1;
        return KILN_OK;
    };
    kiln::gate::functions::bind(&gfa);
    kg::g_api = &g_api_fake;
    kg::g_owner = 3;
    kg::resolve();
    CHECK(kg::protect_register(3) == KILN_OK && g_protect);
    H_PI = kg::ecs_hash("PlayerInput");
    H_SC = kg::ecs_hash("ServerConsumedPlayerInput");
    H_INV = kg::ecs_hash("Inventory");
    H_SETUP = kg::ecs_hash("InventorySetup");
    H_OWNER = kg::ecs_hash("OwnerRelationship");
    H_BASE = kg::ecs_hash("BaseIdComponent");
    H_OFFER = kg::ecs_hash("InteractionOffer");
    for (uint32_t i = 0; i < A_COUNT; ++i) g_layouts.push_back(ActionLayout{kActs[i].base, kActs[i].version, kActs[i].consumed, kActs[i].bytes});
    if (!g_protect) return 1;
#ifndef KILN_HELD_BEFORE
    if (g_protect->header.size < offsetof(KilnGameplayProtectApi, held_decide) + sizeof(void*)) {
        std::printf("FAIL: kiln.gameplay.protect has no held_decide\n");
        return 1;
    }
    if (mode == "mismatch") {
        g_case = "mismatch";
        KilnGameplayHeldInput hi{};
        hi.size = sizeof hi;
        CHECK(g_protect->held_input(4, &hi) == KILN_OK && hi.state == KILN_GAMEPLAY_HELD_UNREADABLE);
        CHECK(std::string(hi.reason).find("flameAltarAction") != std::string::npos);
        KilnGameplayProtectStatus st{};
        st.size = sizeof st;
        CHECK(g_protect->status(&st) == KILN_OK && st.held_inputs == 0 && std::string(st.reason).find("held flameAltarAction") != std::string::npos);
        CHECK(g_protect->held_input(1, &hi) == KILN_OK && hi.state == KILN_GAMEPLAY_HELD_READY);  // the others stay
        std::printf("%s: %d checks, %d failed\n", mode.c_str(), checks, failed);
        return failed ? 1 : 0;
    }
    layout_unit();
    case_layouts();
#endif
    case_transfer_object();
    case_transfer_into_protected();
    case_transfer_zone_and_object_order();
    case_transfer_allowed();
    case_transfer_subscriber_cancels();
    case_transfer_override();
    case_destroy();
    case_trash();
    case_container_ops();
    case_altar();
    case_consecutive();
    case_mixed();
    case_nothing_judges();
    case_lease_ends();
    case_rejoin();
    case_rejoin_scan();
    case_world_restart();
    case_faulting_subscriber();
    case_scan_then_hold();
    case_earlier_version_number();
    case_two_players();
    case_teleport_watch_changed_by_handler();
    case_teleport_world_replaced();
    std::printf("%s: %d checks, %d failed\n", mode.c_str(), checks, failed);
    return failed ? 1 : 0;
}

namespace kg {
bool seh_subscriber(KilnGameplayFn f, KilnGameplayEvent* e, void* u, uint32_t* v, unsigned long* code) {
    if (g_fault) {
        g_fault = false;
        *code = 0xC0000005ul;
        return false;
    }
    *v = f(e, u);
    return true;
}
bool seh_get_transform(uintptr_t, KilnEntity e, const int64_t** out) {
    auto it = g_pos.find(e);
    if (it == g_pos.end()) return false;
    *out = it->second.data();
    return true;
}
bool seh_get_component(uintptr_t, uint32_t hash, uint32_t e, void** ptr, uint32_t* size) {
    auto it = g_comps.find({hash, e});
    if (it == g_comps.end()) return false;
    *ptr = it->second.data();
    *size = static_cast<uint32_t>(it->second.size());
    return true;
}
}  // namespace kg
