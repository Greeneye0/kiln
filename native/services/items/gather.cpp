// SPDX-License-Identifier: MIT
// gate: raw-function (the gather/ places are inside functions, where a reward is handed out and nowhere else: gather/PlantGive, gather/NodeDrops, gather/NodeItemAmount, gather/NodeTemplateParts, gather/NodeSpawned, gather/NodeBagGive, gather/DigGive, gather/BreakableCall, gather/BreakableLoot, gather/BreakableSpawned, gather/PieceLoot, gather/LootSpawned, gather/RegrowGive; they need the frame and sometimes another way on)
// gate: binder inventoryState (kiln.gather: a fresh reward's items and amounts, before the game delivers them)
// kiln.gather v1 (native/core/abi/services/kiln_gather.h, since 1.0): published by kiln-items.dll next to kiln.items.
// Portable logic: gather_core.h. The note for the received rows: gather_mark.h. Sigdb: symbols/server.d/gather.json.
//
// Every place follows one plan: nobody asks -> out after two atomic loads; another world -> out; read what the game is about
// to give; ask the listeners; change nothing when they changed nothing; else hand the game the new list in its own form and
// let it deliver. The game's frame is written last, after everything that can fail.
#include "gather.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include "../owner_retire.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "gather_core.h"
#include "gather_mark.h"
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_gather.h"
#include "services/kiln_hooks.h"
#include "services/kiln_items.h"

namespace kitems {
// items.cpp
void items_log(int level, const char* fmt, ...);
const KilnApi* items_api();
KilnOwner items_owner();
KilnResult items_item_info(uint32_t id, KilnItemInfo* out);
uint64_t current_step();
bool items_tx_in_server_world(void* tx);         // the transaction is the server world's and readable
uint32_t items_tx_operator(const void* tx);
uintptr_t items_world_of(const void* storage);   // the world whose entity storage this is; 0 when unknown
bool items_entity_position(uintptr_t world, uint32_t entity, double out[3]);
// fishing.cpp
void fishing_mark();  // the catch handout notes its transactions from now on

namespace {

namespace gf = kiln::gate::functions;
using namespace gather;

constexpr const char* kFeature = "items.gathering";

constexpr uint32_t fnv(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}
constexpr uint32_t kHashLoose = fnv("keen::ecs::DynamicRuntimePickupItem");
constexpr uint32_t kHashDespawnLink = fnv("keen::ecs::DespawnLink");
constexpr uint32_t kHashOwner = fnv("keen::ecs::OwnerRelationship");
constexpr uint32_t kHashUpgrade = fnv("keen::ecs::DynamicUpgrade");
constexpr uint32_t kHashGrowth = fnv("keen::ecs::Growth");

// The shapes the sigdb patterns pin: the strides and offsets below are bytes of the instructions those patterns match, so a
// game update that moves one stops the pattern and items.gathering is off, never wrong.
// kiln-game-value: sigdb gather/PlantGive (its add rdi,0x18 / [rdi-8] / [rdi] / add rdi,0x28)
constexpr size_t kStack = 0x28, kStackItem = 0x10, kStackCount = 0x18;
// kiln-game-value: sigdb gather/NodeDrops and gather/NodePut (ResourceNodePickupDrops and ResourceNodeDropInfo, by reflection the same)
constexpr size_t kDrop = 0x28, kDropItem = 0x10, kDropAmount = 0x20, kDropWeight = 0x24, kDropsInWorld = 0x20;
// kiln-game-value: sigdb gather/DigGive with rules/ApplyMaterials (its [rdi+rcx+0x10], [rdi+rcx+0x14], add rdi,0x18)
constexpr size_t kMaterial = 0x18, kMaterialItem = 0x10, kMaterialCount = 0x14;
constexpr uint64_t kInlineMaterials = 8;   // kiln-game-value: sigdb @gather/DigCapacity (cmp rax,9: from there on the heap)
constexpr size_t kPart = 24;               // kiln-game-value: sigdb gather/NodeTemplateParts (one override { hash, data, size })
constexpr size_t kTransform = 0x38;        // kiln-game-value: sigdb gather/SpawnLoot (the WorldTransform it copies)
constexpr size_t kArgsTransform = 0x18, kArgsSource = 0x50;  // kiln-game-value: sigdb gather/SpawnLoot (its [rsi+0x18], [rsi+0x50])
// kiln-game-value: sigdb gather/RegrowGive ([rsp+0x20] = item, [rsp+0x28] = count), as items/InventoryAddItems takes them
constexpr size_t kStackArg0 = 0x20, kStackArg1 = 0x28;
constexpr size_t kPatch = 14;              // not a game value: the longest jump kiln.hooks writes (g_sites below)

// How much one loose item can carry: the game's fields are a u16 (nodes) and one byte (SpawnRandomLoot).
// kiln-game-value: not a game value: the most a u16 and a byte hold
constexpr uint32_t kNodeMost = 0xFFFF, kLooseMost = 0xFF;
constexpr uint32_t kBagMost = 0x7FFFFFFF;
constexpr uint32_t kMaxLines = 256;        // more than any table of the game: a list this long is a misread
constexpr uint32_t kMaxFaults = 8;

struct Site {
    const char* name;
    KilnMidFn fn;
    uintptr_t at;
};

struct Places {
    uintptr_t node_put = 0, node_next = 0, break_done = 0, piece_next = 0, regrow_next = 0;
    int64_t plant_tx = 0, plant_host = 0;
    int64_t hit_source = 0, hit_root = 0, hit_target = 0;
    int64_t height_min = 0, height_max = 0, speed_min = 0, speed_max = 0;
    int64_t node_source = 0, node_state = 0, node_rng = 0, node_transform = 0, node_count = 0, node_parts = 0, node_target = 0,
            node_tx = 0;
    int64_t dig_count = 0, dig_list = 0, dig_cap = 0;
    int64_t loot_item = 0, loot_amount = 0, loot_level = 0, loot_rng = 0;
    int64_t piece_event_at = 0, piece_event = 0;
    int64_t record_template = 0, storage_kind = 0;
} P;

Listeners g_listeners;
std::atomic<bool> g_have{false}, g_hooked{false}, g_off{false};
std::atomic<uint64_t> g_rewards{0}, g_changed{0};
std::atomic<uint64_t> g_listener_faults{0}, g_read_faults{0};  // apart: a mod's faults never turn the feature off
std::mutex g_mu;  // the installation and the reason
std::string g_why = "Kiln is still starting";
std::atomic<bool> g_said_unknown{false}, g_said_grown{false}, g_said_left{false}, g_said_listener{false}, g_said_regrow{false};

template <typename T>
T rd(uintptr_t at) {
    T v;
    std::memcpy(&v, reinterpret_cast<const void*>(at), sizeof v);
    return v;
}
template <typename T>
void wr(uintptr_t at, T v) {
    std::memcpy(reinterpret_cast<void*>(at), &v, sizeof v);
}

bool asked() { return !g_listeners.empty() || g_marking.load(std::memory_order_acquire); }

// ---- the row and the way off ----
void report_row() {
    const KilnApi* api = items_api();
    const auto* caps = api && api->service ? static_cast<const KilnCapsApi*>(api->service(
                                                 KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION))
                                           : nullptr;
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    std::string why;
    {
        std::lock_guard lock(g_mu);
        why = g_why;
    }
    const bool off = g_off.load(), on = g_have.load() && !off;
    if (on)
        why = g_hooked.load() ? "fresh rewards from gathering, on the server (hooks in)"
                              : "fresh rewards from gathering, on the server (no hook until used)";
    caps->report(items_owner(), KilnStr{kFeature, std::strlen(kFeature)}, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 on ? KILN_CAP_REASON_NONE : off ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING,
                 KilnStr{why.data(), why.size()});
}

void turn_off(const char* why) {
    if (g_off.exchange(true)) return;
    g_marks_work.store(false, std::memory_order_release);
    {
        std::lock_guard lock(g_mu);
        g_why = why;
    }
    report_row();
    items_log(KILN_LOG_ERROR, "gathering: off until a restart: %s", why);
}

void fault(const char* where, unsigned long code) {
    const uint64_t n = g_read_faults.fetch_add(1) + 1;
    items_log(KILN_LOG_ERROR, "gathering: reading %s faulted (0x%08lx); the game's own reward goes out", where, code);
    if (n >= kMaxFaults) turn_off("reading the game's rewards faulted too often");
}

thread_local bool t_inside = false;  // a listener that makes the game hand something out: that reward goes as it is

// Runs one place under a guard. No object with a destructor lives in this frame.
void guarded(void (*place)(KilnRegisters*), KilnRegisters* regs, const char* where) {
    const bool inside = t_inside;
    __try {
        place(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        t_inside = inside;
        fault(where, GetExceptionCode());
    }
}
bool guarded_listener(const Listener& l, KilnGatherReward* view) {
    __try {
        l.fn(view, l.user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- reading who and where, on the program's own thread ----
struct Program {
    void* context = nullptr;
    uintptr_t world = 0;
};
// The program's world, when it is the server's.
bool server_program(uintptr_t context, Program* out) {
    if (!context) return false;
    void* job = rd<void*>(context);
    if (!job) return false;
    const auto s = gf::items::jobStorage::call(items_owner(), job);
    if (!s.ok() || !s.value || rd<uint8_t>(reinterpret_cast<uintptr_t>(s.value) + P.storage_kind) != 0) return false;
    out->context = reinterpret_cast<void*>(context);
    out->world = items_world_of(s.value);
    return true;
}

struct PartRef {
    void* data = nullptr;
    uint64_t size = 0;
};
uint32_t first_word(const Program& p, uint32_t hash, uint32_t entity) {
    PartRef part;
    if (!p.world || !entity ||
        !gf::world::getComponent::call(items_owner(), &part, reinterpret_cast<void*>(p.world), hash, entity).ok() || !part.data ||
        part.size < 4)
        return 0;
    return rd<uint32_t>(reinterpret_cast<uintptr_t>(part.data));
}

// A planted crop's stage hangs on its growth root (docs/re/spawn.md): DespawnLink or OwnerRelationship names the root, the
// root's DynamicUpgrade names this stage, and the root's template has Growth. A wild plant has no such root.
bool planted(const Program& p, uint32_t entity) {
    for (const uint32_t link : {kHashDespawnLink, kHashOwner}) {
        const uint32_t root = first_word(p, link, entity);
        if (!root || root == entity || first_word(p, kHashUpgrade, root) != entity) continue;
        const auto growth = gf::world::getTemplateComponent::call(items_owner(), reinterpret_cast<void*>(p.world), kHashGrowth, root);
        if (growth.ok() && growth.value) return true;
    }
    return false;
}

void who_and_what(const Program& p, uint32_t entity, KilnGatherReward* head) {
    head->entity = entity;
    if (!entity) return;
    const auto record = gf::world::entityRecord::call(items_owner(), p.context, entity);
    if (!record.ok() || !record.value) return;
    const auto guid = rd<uintptr_t>(reinterpret_cast<uintptr_t>(record.value) + P.record_template);
    if (guid) std::memcpy(head->template_guid, reinterpret_cast<const void*>(guid), 16);
}
// kiln-game-value: sigdb gather/SpawnLoot (the WorldTransform the game hands on: three 32.32 fixed-point numbers first)
void place_of(uintptr_t transform, KilnGatherReward* head) {
    if (!transform) return;
    for (int i = 0; i < 3; ++i) head->position[i] = static_cast<double>(rd<int64_t>(transform + 8 * static_cast<size_t>(i))) * 0x1p-32;
    head->has_position = 1;
}

KilnGatherReward head_of(uint32_t source, uint32_t flags, uint64_t id) {
    KilnGatherReward h{};
    h.size = sizeof h;
    h.source = source;
    h.flags = flags;
    h.id = id;
    return h;
}

// ---- the listeners ----
uint32_t stack_of(uint32_t item) {
    KilnItemInfo info{};
    info.size = sizeof info;
    if (!item || items_item_info(item, &info) != KILN_OK) return 0;
    return info.max_stack ? info.max_stack : 1;
}
bool guid_of(uint32_t item, uint8_t out[16]) {
    KilnItemInfo info{};
    info.size = sizeof info;
    if (!item || items_item_info(item, &info) != KILN_OK) return false;
    std::memcpy(out, info.guid, 16);
    return true;
}

struct Scratch {
    std::vector<Line> game, lines;
    Plan plan;
};
Scratch& scratch() {
    static thread_local Scratch s;
    return s;
}
// Asks the listeners about s.game. True: s.plan is what to deliver instead. False: nothing changed, s.plan is stale.
bool ask(const KilnGatherReward& head, uint32_t biggest, Scratch& s) {
    if (g_listeners.empty() || t_inside) return false;
    const auto list = g_listeners.read();
    g_rewards.fetch_add(1, std::memory_order_relaxed);
    t_inside = true;
    const bool changed = run(head, s.game, *list, guarded_listener, &s.lines, &g_listener_faults);
    t_inside = false;
    if (changed) g_changed.fetch_add(1, std::memory_order_relaxed);
    if (g_listener_faults.load(std::memory_order_relaxed) && !g_said_listener.exchange(true))
        items_log(KILN_LOG_ERROR, "gathering: a listener faulted; what it wanted is left out");
    if (!changed) return false;
    // ApplyMaterials takes one u32 count per material. InventoryAddItems splits it into bag slots.
    // Expanding stacks here would exhaust the heap list and cut off later materials and the undo record.
    make_plan(s.lines, s.game, biggest, [&](uint32_t item) {
        const uint32_t stack = stack_of(item);
        return stack && head.source == KILN_GATHER_TERRAIN ? biggest : stack;
    }, &s.plan);
    if (s.plan.unknown && !g_said_unknown.exchange(true))
        items_log(KILN_LOG_WARN, "gathering: a mod asked for item %u, which this server does not know; it is left out", s.plan.unknown);
    if (s.plan.grown && !g_said_grown.exchange(true))
        items_log(KILN_LOG_WARN, "gathering: a mod gives so much at once that one piece holds more than a stack (never tried in the game)");
    if (s.plan.left_out) {
        if (!g_said_left.exchange(true))
            items_log(KILN_LOG_WARN, "gathering: one reward would overflow the %zu loose item marks; keeping the game's reward", Ground::kRoom);
        return false;
    }
    return true;
}

Line line_of(uint32_t item, uint32_t amount, size_t origin) {
    Line l{};
    l.item = item;
    l.amount = amount;
    l.origin = static_cast<int32_t>(origin);
    return l;
}

// ---- a plant taken by hand ----
void plant(KilnRegisters* regs) {
    Program p;
    if (!server_program(regs->r12, &p)) return;
    const uintptr_t first = regs->rdi, end = regs->r14;
    if (!first || end <= first || (end - first) % kStack || (end - first) / kStack > kMaxLines) return;
    const size_t n = (end - first) / kStack;
    const uintptr_t tx = regs->rbp + static_cast<uintptr_t>(P.plant_tx);
    const auto host = rd<uint32_t>(rd<uintptr_t>(regs->rsp + static_cast<uintptr_t>(P.plant_host)));
    const uint64_t id = next_reward();
    if (!t_inside && !g_listeners.empty()) {
        Scratch& s = scratch();
        s.game.clear();
        for (size_t i = 0; i < n; ++i)
            s.game.push_back(line_of(rd<uint32_t>(first + i * kStack + kStackItem), rd<uint32_t>(first + i * kStack + kStackCount), i));
        KilnGatherReward h = head_of(KILN_GATHER_PLANT, KILN_GATHER_LAST | KILN_GATHER_TO_BAG, id);
        h.causer = rd<uint32_t>(regs->r15);
        who_and_what(p, host, &h);
        if (p.world) h.flags |= KILN_GATHER_PLANTED_KNOWN | (planted(p, host) ? static_cast<uint32_t>(KILN_GATHER_PLANTED) : 0u);
        h.has_position = items_entity_position(p.world, host, h.position);
        if (ask(h, kBagMost, s)) {
            // the loop below reads the stacks of this list until it is done, on this thread
            static thread_local std::vector<uint8_t> stacks;
            stacks.assign((s.plan.pieces.size() + 1) * kStack, 0);
            const auto base = reinterpret_cast<uintptr_t>(stacks.data());
            for (size_t i = 0; i < s.plan.pieces.size(); ++i) {
                const Piece& q = s.plan.pieces[i];
                const uintptr_t to = base + i * kStack;
                if (q.origin >= 0 && q.change != KILN_GATHER_ITEM)
                    std::memcpy(reinterpret_cast<void*>(to), reinterpret_cast<const void*>(first + static_cast<size_t>(q.origin) * kStack), kStack);
                wr<uint32_t>(to + kStackItem, q.item);
                wr<uint32_t>(to + kStackCount, q.amount);
            }
            regs->rdi = base;
            regs->r14 = base + s.plan.pieces.size() * kStack;
        }
    }
    if (g_marking.load(std::memory_order_relaxed))
        note_tx(reinterpret_cast<const void*>(tx), host, current_step(), id, KILN_GATHER_PLANT);
}
void KILN_CALL on_plant(KilnRegisters* regs, void*) {
    if (regs && asked() && !g_off.load(std::memory_order_acquire)) guarded(plant, regs, "a plant's reward");
}

// ---- a blow on a tree or a rock ----
// One reward for each blow. At the first turn of the game's loop Kiln makes all its picks (the game's own way, with its own
// random state), asks once, and then feeds the loop one piece for each turn.
struct Blow {
    uintptr_t frame = 0;   // the program's rsp; 0: none
    uint64_t id = 0;
    uint32_t entity = 0;
    bool ours = false;     // Kiln feeds the loop
    bool draw = false;     // each real turn still consumes its weighted draw before scattering
    std::vector<uint8_t> entries;  // kDrop bytes for each piece
    std::vector<Piece> pieces;
    struct {
        uint8_t parts[4 * kPart];
        struct {
            uint32_t item;
            uint8_t level, rarity;
            uint16_t amount;
        } loose;
    } over{};
};
thread_local Blow t_blow;

void blow_begin(KilnRegisters* regs) {
    t_blow.frame = 0;
    t_blow.ours = false;
    Program p;
    if (!asked() || g_off.load(std::memory_order_acquire) || !server_program(regs->r12, &p)) return;
    const auto frame_at = [&](int64_t bp8) { return rd<uintptr_t>(regs->rbp + static_cast<uintptr_t>(bp8)); };
    const uintptr_t target = rd<uintptr_t>(regs->rsp + static_cast<uintptr_t>(P.node_target));
    t_blow.entity = rd<uint32_t>(target);
    t_blow.id = next_reward();
    t_blow.frame = regs->rsp;
    if (g_listeners.empty() || t_inside) return;

    const auto count = rd<uint64_t>(regs->rbp + static_cast<uintptr_t>(P.node_count));
    const auto rel = rd<int32_t>(regs->r15);
    // kiln-game-value: sigdb gather/NodeDrops ({ i32 offset, u32 count })
    const auto kinds = rd<uint32_t>(regs->r15 + 4);
    if (!rel || !kinds || kinds > kMaxLines || !count || count > kMaxLines) return;
    const uintptr_t drops = regs->r15 + static_cast<uintptr_t>(static_cast<intptr_t>(rel));
    const bool world = rd<uint8_t>(regs->r14 + kDropsInWorld) != 0;
    const uintptr_t rng_at = regs->rsp + static_cast<uintptr_t>(P.node_rng);
    // kiln-game-value: sigdb @gather/NodePick (the random state: two u32)
    Random rng{rd<uint32_t>(rng_at), rd<uint32_t>(rng_at + 4)};
    // The placement code uses this very same generator before the next weighted pick.
    // The disk takes two draws even at fixed radius. Height and speed skip fixed ranges.
    const int scatter = world ? 3 + (rd<float>(regs->r14 + P.height_min) < rd<float>(regs->r14 + P.height_max)) +
                                      (rd<float>(regs->r14 + P.speed_min) < rd<float>(regs->r14 + P.speed_max)) : 0;
    const auto weight = [&](uint32_t j) { return rd<float>(drops + j * kDrop + kDropWeight); };
    float total = 0;
    for (uint32_t j = 0; j < kinds; ++j) total += weight(j);
    t_blow.draw = total > 0;
    Scratch& s = scratch();
    s.game.clear();
    static thread_local std::vector<uint32_t> picked;
    picked.clear();
    for (uint64_t i = 0; i < count; ++i) {
        const int32_t k = pick(kinds, &rng, weight, total);
        if (k < 0) continue;
        for (int j = 0; j < scatter; ++j) random_between(&rng, 0, 1);
        const uintptr_t e = drops + static_cast<size_t>(k) * kDrop;
        Line l = line_of(0, 0, s.game.size());
        // kiln-game-value: sigdb gather/NodePut (its movups of the entry's 16-byte template GUID)
        const bool own = rd<uint64_t>(e) || rd<uint64_t>(e + 8);
        if (own && world) {
            std::memcpy(l.template_guid, reinterpret_cast<const void*>(e), 16);
        } else {
            uint32_t h = 0x811c9dc5u;  // the item id is the FNV-1a of its GUID (kiln_items.h)
            for (size_t b = 0; b < 16; ++b) h = (h ^ rd<uint8_t>(e + kDropItem + b)) * 0x01000193u;
            l.item = h;
            l.amount = rd<uint8_t>(e + kDropAmount);
            // A temporary catalog miss must never suppress a game drop on an unrelated edit.
            if (!rd<uint64_t>(e + kDropItem) && !rd<uint64_t>(e + kDropItem + 8)) continue;
        }
        s.game.push_back(l);
        picked.push_back(static_cast<uint32_t>(k));
    }
    KilnGatherReward h = head_of(KILN_GATHER_NODE, world ? 0u : static_cast<uint32_t>(KILN_GATHER_TO_BAG), t_blow.id);
    h.causer = rd<uint32_t>(frame_at(P.node_source));
    h.root = rd<uint32_t>(target + static_cast<uintptr_t>(P.hit_root - P.hit_target));
    who_and_what(p, t_blow.entity, &h);
    place_of(frame_at(P.node_transform), &h);
    // kiln-game-value: sigdb @gather/NodeState (the drops left, a byte the program counts down)
    if (const uintptr_t state = frame_at(P.node_state); state && rd<uint8_t>(state + 2) == 0) h.flags |= KILN_GATHER_LAST;
    // An observer leaves every register and the original random state to the game.
    if (!ask(h, world ? kNodeMost : kBagMost, s)) return;

    t_blow.pieces = s.plan.pieces;
    t_blow.entries.assign((t_blow.pieces.size() + 1) * kDrop, 0);
    for (size_t i = 0; i < t_blow.pieces.size(); ++i) {
        const Piece& q = t_blow.pieces[i];
        uint8_t* to = t_blow.entries.data() + i * kDrop;
        const bool from_game = q.origin >= 0;
        if (from_game) std::memcpy(to, reinterpret_cast<const void*>(drops + picked[static_cast<size_t>(q.origin)] * kDrop), kDrop);
        if (q.change == KILN_GATHER_KEEP) continue;
        // the same item keeps the game's look (its own template with another amount), except in the bag, where only the item counts
        if (q.change == KILN_GATHER_ITEM || !world) std::memset(to, 0, 16);
        if (q.change == KILN_GATHER_ITEM || !world) guid_of(q.item, to + kDropItem);
        to[kDropAmount] = static_cast<uint8_t>(std::min<uint32_t>(q.amount, 0xFF));
    }
    if (t_blow.pieces.empty()) wr(rng_at, rng);
    wr<uint64_t>(regs->rbp + static_cast<uintptr_t>(P.node_count), t_blow.pieces.size());
    t_blow.ours = true;
}
Blow* blow_of(const KilnRegisters* regs) { return t_blow.frame && t_blow.frame == regs->rsp ? &t_blow : nullptr; }
const Piece* piece_of(const Blow* b, const KilnRegisters* regs) {
    return b && b->ours && regs->r13 < b->pieces.size() ? &b->pieces[regs->r13] : nullptr;
}
void blow_turn(KilnRegisters* regs) {
    if (regs->r13 == 0) blow_begin(regs);
    Blow* b = blow_of(regs);
    if (!b || !b->ours) return;
    if (!piece_of(b, regs)) {
        regs->rip = P.node_next;
        return;
    }
    const auto transform = rd<uintptr_t>(regs->rbp + static_cast<uintptr_t>(P.node_transform));
    if (b->draw) {
        const uintptr_t at = regs->rsp + static_cast<uintptr_t>(P.node_rng);
        Random rng = rd<Random>(at);
        random_between(&rng, 0, 1);
        wr(at, rng);
    }
    regs->rdi = reinterpret_cast<uintptr_t>(b->entries.data() + regs->r13 * kDrop);
    regs->rsi = transform;
    regs->rip = P.node_put;
}
void KILN_CALL on_node(KilnRegisters* regs, void*) {
    if (!regs || t_inside) return;
    if (regs->r13 == 0 ? !asked() : !t_blow.frame) {
        t_blow.frame = 0;
        return;
    }
    guarded(blow_turn, regs, "a blow's reward");
}
// An item entry about to become a loose item: cx is its amount, wider than the entry's own byte.
void KILN_CALL on_node_amount(KilnRegisters* regs, void*) {
    if (!t_blow.frame) return;
    const Piece* q = piece_of(blow_of(regs), regs);
    if (q && q->change != KILN_GATHER_KEEP) regs->rcx = q->amount;
}
// An entry with a template of its own and another amount: the loose item says so itself, over its template's word.
void node_parts(KilnRegisters* regs) {
    Blow* b = blow_of(regs);
    const Piece* q = piece_of(b, regs);
    if (!q || q->change != KILN_GATHER_AMOUNT) return;
    const uintptr_t at = regs->rbp + static_cast<uintptr_t>(P.node_parts);
    const auto parts = rd<uintptr_t>(at);
    // kiln-game-value: sigdb gather/NodeTemplateParts ({ overrides, u64 count = 3 })
    if (!parts || rd<uint64_t>(at + 8) != 3) return;
    std::memcpy(b->over.parts, reinterpret_cast<const void*>(parts), 3 * kPart);
    b->over.loose = {q->item, q->pickup_level, q->pickup_rarity, static_cast<uint16_t>(q->amount)};
    const auto mine = reinterpret_cast<uintptr_t>(b->over.parts) + 3 * kPart;
    wr<uint64_t>(mine, kHashLoose);
    // kiln-game-value: sigdb gather/NodeTemplateParts (one override: { u32 hash, void* data, u64 size })
    wr<uint64_t>(mine + 8, reinterpret_cast<uintptr_t>(&b->over.loose));
    // kiln-game-value: sigdb gather/NodeTemplateParts (one override: { u32 hash, void* data, u64 size })
    wr<uint64_t>(mine + 16, sizeof b->over.loose);
    wr<uint64_t>(at, reinterpret_cast<uintptr_t>(b->over.parts));
    // kiln-game-value: sigdb gather/NodeTemplateParts ({ overrides, u64 count })
    wr<uint64_t>(at + 8, 4);
}
void KILN_CALL on_node_parts(KilnRegisters* regs, void*) {
    if (t_blow.frame) guarded(node_parts, regs, "a drop's parts");
}
void KILN_CALL on_node_spawned(KilnRegisters* regs, void*) {
    if (!t_blow.frame || !g_marking.load(std::memory_order_acquire)) return;
    if (const Blow* b = blow_of(regs)) ground().add(static_cast<uint32_t>(regs->rbx), b->id, KILN_GATHER_NODE);
}
void KILN_CALL on_node_bag(KilnRegisters* regs, void*) {
    if (!t_blow.frame) return;
    Blow* b = blow_of(regs);
    if (!b) return;
    if (const Piece* q = piece_of(b, regs); q && q->change != KILN_GATHER_KEEP) regs->rdi = q->amount;
    if (g_marking.load(std::memory_order_acquire))
        note_tx(reinterpret_cast<const void*>(regs->rbp + static_cast<uintptr_t>(P.node_tx)), b->entity, current_step(), b->id, KILN_GATHER_NODE);
}

// ---- the ground dug away ----
void dig(KilnRegisters* regs) {
    void* tx = reinterpret_cast<void*>(regs->r12);
    const uintptr_t list_at = regs->rsp + static_cast<uintptr_t>(P.dig_list), count_at = regs->rsp + static_cast<uintptr_t>(P.dig_count);
    const auto n = rd<uint64_t>(count_at);
    const auto list = rd<uintptr_t>(list_at);
    if (!n || !list || n > kMaxLines || !tx || !items_tx_in_server_world(tx)) return;
    const uint64_t id = next_reward();
    if (!t_inside && !g_listeners.empty()) {
        Scratch& s = scratch();
        s.game.clear();
        for (size_t i = 0; i < n; ++i)
            s.game.push_back(line_of(rd<uint32_t>(list + i * kMaterial + kMaterialItem), rd<uint32_t>(list + i * kMaterial + kMaterialCount), i));
        KilnGatherReward h = head_of(KILN_GATHER_TERRAIN, KILN_GATHER_TO_BAG, id);
        h.causer = items_tx_operator(tx);
        if (regs->r13) {
            for (size_t i = 0; i < 3; ++i) h.position[i] = rd<float>(regs->r13 + 4 * i);
            h.has_position = 1;
        }
        if (ask(h, kBagMost, s)) {
            static thread_local std::vector<uint8_t> entries;
            const auto& pieces = s.plan.pieces;
            entries.assign((pieces.size() + 1) * kMaterial, 0);
            for (size_t i = 0; i < pieces.size(); ++i) {
                uint8_t* to = entries.data() + i * kMaterial;
                if (pieces[i].origin >= 0 && pieces[i].change != KILN_GATHER_ITEM)
                    std::memcpy(to, reinterpret_cast<const void*>(list + static_cast<size_t>(pieces[i].origin) * kMaterial), kMaterial);
                else
                    guid_of(pieces[i].item, to);
                std::memcpy(to + kMaterialItem, &pieces[i].item, 4);
                std::memcpy(to + kMaterialCount, &pieces[i].amount, 4);
            }
            // The game frees a list of its own that grew past the frame by this same pointer: that one is written in place.
            const auto room = rd<uint64_t>(regs->rbp + static_cast<uintptr_t>(P.dig_cap));
            uint64_t now = pieces.size();
            if (room <= kInlineMaterials) {
                wr<uint64_t>(list_at, reinterpret_cast<uintptr_t>(entries.data()));
            } else {
                if (now > room) {
                    now = room;
                    if (!g_said_left.exchange(true))
                        items_log(KILN_LOG_WARN, "gathering: one dig can give %llu stacks here; the rest a mod added is left out",
                                  static_cast<unsigned long long>(room));
                }
                std::memcpy(reinterpret_cast<void*>(list), entries.data(), static_cast<size_t>(now) * kMaterial);
            }
            wr<uint64_t>(count_at, now);
        }
    }
    if (g_marking.load(std::memory_order_relaxed)) note_tx(tx, kAnySource, current_step(), id, KILN_GATHER_TERRAIN);
}
void KILN_CALL on_dig(KilnRegisters* regs, void*) {
    if (regs && asked() && !g_off.load(std::memory_order_acquire)) guarded(dig, regs, "a dig's reward");
}

// ---- something broke ----
struct Broken {
    uint32_t entity = 0, causer = 0, root = 0;  // the blow that broke it (on_break_call)
    uint32_t loot_of = 0;                       // whose loose items come next, for the marks
    uint64_t id = 0;
};
thread_local Broken t_broken;

// The hit event's row from the address of its target.
void read_hit(uintptr_t target) {
    t_broken.causer = rd<uint32_t>(target + static_cast<uintptr_t>(P.hit_source - P.hit_target));
    t_broken.root = rd<uint32_t>(target + static_cast<uintptr_t>(P.hit_root - P.hit_target));
    t_broken.entity = rd<uint32_t>(target);
}
void KILN_CALL on_break_call(KilnRegisters* regs, void*) {
    t_broken.entity = 0;
    if (!asked() || g_off.load(std::memory_order_acquire) || regs->rdi < 0x10000) return;
    // rdi only names a row when a blow destroyed it; otherwise it is any number, so a fault here is no fault of the game's
    __try {
        read_hit(regs->rdi);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        t_broken.entity = 0;
    }
}

struct LootArgs {  // SpawnRandomLoot's first argument (sigdb gather/SpawnLoot)
    void* commands;
    void* random;
    void* registry;
    uint8_t transform[kTransform];
    uint32_t source;
    uint32_t pad;
};
static_assert(offsetof(LootArgs, transform) == kArgsTransform && offsetof(LootArgs, source) == kArgsSource);
struct LooseItem {
    uint32_t item, amount;
};

// Puts the plan's pieces on the ground. False: not even the first could be put there, so the game's own way goes on.
bool put_pieces(const Plan& plan, void* args, uint32_t level) {
    bool first = true;
    for (const Piece& q : plan.pieces) {
        LooseItem it{q.item, std::min(q.amount, kLooseMost)};
        if (!gf::items::spawnRandomLoot::call(items_owner(), args, &it, level).ok()) {
            if (first) return false;
            items_log(KILN_LOG_ERROR, "gathering: a loose item could not be put on the ground");
        }
        first = false;
    }
    return true;
}

bool ask_broken(const Program& p, uint32_t entity, uintptr_t transform, uint32_t item, uint32_t amount, uint32_t level, Scratch& s) {
    s.game.clear();
    s.game.push_back(line_of(item, amount, 0));
    s.game[0].level = level;
    KilnGatherReward h = head_of(KILN_GATHER_BREAKABLE, KILN_GATHER_LAST, t_broken.id);
    who_and_what(p, entity, &h);
    if (t_broken.entity == entity) h.causer = t_broken.causer, h.root = t_broken.root;
    place_of(transform, &h);
    return ask(h, kLooseMost, s);
}

void break_loot(KilnRegisters* regs) {
    Program p;
    if (!server_program(regs->r15, &p)) return;
    const auto sp = [&](int64_t at) { return regs->rsp + static_cast<uintptr_t>(at); };
    const auto item = rd<uint32_t>(sp(P.loot_item));
    const uint32_t amount = rd<uint16_t>(sp(P.loot_amount)), level = rd<uint16_t>(sp(P.loot_level));
    if (!item || !amount) return;
    alignas(64) uint32_t self[16] = {};
    if (!gf::world::currentEntityId::call(items_owner(), p.context, self).ok() || !self[0]) return;
    t_broken.id = next_reward();
    t_broken.loot_of = self[0];
    Scratch& s = scratch();
    if (t_inside || g_listeners.empty() || !ask_broken(p, self[0], regs->r12, item, amount, level, s)) return;
    if (!s.plan.pieces.empty()) {
        const auto commands = gf::world::jobCommandBuffer::call(items_owner(), p.context);
        if (!commands.ok() || !commands.value) return;
        LootArgs args{};
        args.commands = commands.value;
        args.random = reinterpret_cast<void*>(regs->rbp + static_cast<uintptr_t>(P.loot_rng));
        args.registry = reinterpret_cast<void*>(regs->rdi);
        std::memcpy(args.transform, reinterpret_cast<const void*>(regs->r12), kTransform);
        args.source = self[0];
        if (!put_pieces(s.plan, &args, level)) return;
    }
    regs->rip = P.break_done;
}
void KILN_CALL on_break_loot(KilnRegisters* regs, void*) {
    t_broken.loot_of = 0;
    if (regs && asked() && !g_off.load(std::memory_order_acquire)) guarded(break_loot, regs, "a broken object's loot");
}

void piece_loot(KilnRegisters* regs) {
    Program p;
    if (!server_program(regs->r15, &p) || !regs->rcx || !regs->rdx) return;
    const auto item = rd<uint32_t>(regs->rdx);
    // kiln-game-value: sigdb gather/PieceLoot (rdx -> { item u32, amount u16 })
    const uint32_t amount = rd<uint16_t>(regs->rdx + 4);
    const auto entity = rd<uint32_t>(regs->rcx + kArgsSource);
    if (!item || !amount || !entity) return;
    read_hit(rd<uintptr_t>(regs->rbp + static_cast<uintptr_t>(P.piece_event)) + static_cast<uintptr_t>(P.hit_target - P.piece_event_at));
    t_broken.id = next_reward();
    t_broken.loot_of = entity;
    Scratch& s = scratch();
    const auto level = static_cast<uint32_t>(regs->r8);
    if (t_inside || g_listeners.empty() || !ask_broken(p, entity, regs->rcx + kArgsTransform, item, amount, level, s)) return;
    if (!put_pieces(s.plan, reinterpret_cast<void*>(regs->rcx), level)) return;
    regs->rip = P.piece_next;
}
void KILN_CALL on_piece_loot(KilnRegisters* regs, void*) {
    t_broken.loot_of = 0;
    if (regs && asked() && !g_off.load(std::memory_order_acquire)) guarded(piece_loot, regs, "a broken piece's material");
}

// rax -> the loose item just made
void mark_loose(uintptr_t entity_at) {
    if (entity_at) ground().add(rd<uint32_t>(entity_at), t_broken.id, KILN_GATHER_BREAKABLE);
}
void loot_spawned(KilnRegisters* regs) {
    if (t_broken.loot_of && rd<uint32_t>(regs->rsi + kArgsSource) == t_broken.loot_of) mark_loose(regs->rax);
}
void KILN_CALL on_loot_spawned(KilnRegisters* regs, void*) {
    if (t_broken.loot_of && g_marking.load(std::memory_order_acquire)) guarded(loot_spawned, regs, "a loose item");
}
void break_spawned(KilnRegisters* regs) { mark_loose(regs->rax); }
void KILN_CALL on_break_spawned(KilnRegisters* regs, void*) {
    if (t_broken.loot_of && g_marking.load(std::memory_order_acquire)) guarded(break_spawned, regs, "a loose item");
}

// ---- fruit that grew back ----
void regrow(KilnRegisters* regs) {
    Program p;
    if (t_inside || g_listeners.empty() || !server_program(regs->r13, &p)) return;
    const uintptr_t item_at = regs->rsp + kStackArg0, count_at = regs->rsp + kStackArg1;
    const auto entity = static_cast<uint32_t>(regs->r8);
    Scratch& s = scratch();
    s.game.clear();
    s.game.push_back(line_of(rd<uint32_t>(item_at), rd<uint32_t>(count_at), 0));
    if (!s.game[0].item || !s.game[0].amount) return;
    KilnGatherReward h = head_of(KILN_GATHER_REGROWTH, KILN_GATHER_TO_BAG, next_reward());
    who_and_what(p, entity, &h);
    h.has_position = items_entity_position(p.world, entity, h.position);
    if (p.world) h.flags |= KILN_GATHER_PLANTED_KNOWN | (planted(p, entity) ? static_cast<uint32_t>(KILN_GATHER_PLANTED) : 0u);
    if (!ask(h, kBagMost, s)) return;
    if (s.plan.pieces.empty()) {
        regs->rip = P.regrow_next;
        return;
    }
    // In their order, so that the plant's own fruit takes the room before what a mod adds. The game's own call gives the last
    // piece: its error byte, the only thing the game looks at, still decides over the whole transaction.
    const Piece last = s.plan.pieces.back();
    for (size_t i = 0; i + 1 < s.plan.pieces.size(); ++i) {
        const Piece& q = s.plan.pieces[i];
        alignas(8) uint8_t result[16] = {}, level[16] = {}, rarity[16] = {}, fuel[16] = {};
        const auto r = gf::items::inventoryAddItems::call(items_owner(), result, reinterpret_cast<void*>(regs->rdx), entity, regs->r9, q.item,
                                                         q.amount, level, rarity, fuel);
        // kiln-game-value: sigdb gather/RegrowGive and gather/PlantGive (Result12: the error byte at 0, what did not fit at 8)
        if ((!r.ok() || result[0] || rd<uint32_t>(reinterpret_cast<uintptr_t>(result) + 8)) && !g_said_regrow.exchange(true))
            items_log(KILN_LOG_WARN, "gathering: a plant's own inventory has no room for all the fruit a mod gives it; the rest is left out");
    }
    wr<uint32_t>(item_at, last.item);
    wr<uint32_t>(count_at, last.amount);
}
void KILN_CALL on_regrow(KilnRegisters* regs, void*) {
    if (regs && !g_listeners.empty() && !g_off.load(std::memory_order_acquire)) guarded(regrow, regs, "fruit that grew back");
}

// ---- the hooks ----
// A place belongs here only when nothing in the game jumps or returns to a byte behind its first that the hook overwrites
// (gather_sigdb_test.py reads that in the exes). That is so for the 5-byte jump at all of them. The 14-byte jump, which
// kiln.hooks takes when no memory is free within 2 GB, would cover such a byte at PieceLoot, BreakableSpawned and NodeDrops:
// the hook library refuses those, because they hold a call or a jump, and writes nothing (gather_hook_test.cpp). PlantGive,
// the first in the list, is refused the same way, so the feature is off then before any hook is in.
Site g_sites[] = {
    {"gather/PlantGive", &on_plant, 0},          {"gather/NodeDrops", &on_node, 0},
    {"gather/NodeItemAmount", &on_node_amount, 0}, {"gather/NodeTemplateParts", &on_node_parts, 0},
    {"gather/NodeSpawned", &on_node_spawned, 0}, {"gather/NodeBagGive", &on_node_bag, 0},
    {"gather/DigGive", &on_dig, 0},              {"gather/BreakableCall", &on_break_call, 0},
    {"gather/BreakableLoot", &on_break_loot, 0}, {"gather/BreakableSpawned", &on_break_spawned, 0},
    {"gather/PieceLoot", &on_piece_loot, 0},     {"gather/LootSpawned", &on_loot_spawned, 0},
    {"gather/RegrowGive", &on_regrow, 0},
};

bool ensure_hooks() {
    if (g_off.load(std::memory_order_acquire) || !g_have.load(std::memory_order_acquire)) return false;
    if (g_hooked.load(std::memory_order_acquire)) return true;
    static std::mutex install;
    std::unique_lock one(install);
    if (g_hooked.load(std::memory_order_acquire)) return true;
    if (g_off.load(std::memory_order_acquire)) return false;
    const KilnApi* api = items_api();
    const auto* hooks = static_cast<const KilnHooksApi*>(
        api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, KILN_HOOKS_VERSION));
    if (!hooks || !hooks->mid) {
        turn_off("kiln.hooks cannot place a hook inside a function");
        return false;
    }
    for (const Site& s : g_sites) {
        KilnHandle h = 0;
        const KilnResult rc = hooks->mid(items_owner(), s.at, 0, s.fn, nullptr, &h);
        if (rc != KILN_OK || !h) {
            char b[160];
            std::snprintf(b, sizeof b, "the hook at %s could not be placed (%d)", s.name, static_cast<int>(rc));
            turn_off(b);  // the ones already in do nothing then
            return false;
        }
    }
    g_hooked.store(true, std::memory_order_release);
    one.unlock();  // a capability subscriber may itself register a listener
    report_row();
    items_log(KILN_LOG_INFO, "gathering: the hooks where the game hands out a fresh reward are in");
    return true;
}
void want_marks() {
    fishing_mark();
    ensure_hooks();
}

// ---- the table ----
KilnResult KILN_CALL t_listen(KilnOwner owner, int32_t priority, KilnGatherFn fn, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (!ensure_hooks()) return KILN_ERR_UNAVAILABLE;
    return g_listeners.listen(owner, priority, fn, user, out,
                              [](KilnOwner o) { return kiln::retire::gone(o) ? KILN_ERR_REVOKED : KILN_OK; });
}
KilnResult KILN_CALL t_unlisten(KilnHandle handle) { return g_listeners.unlisten(handle); }
KilnResult KILN_CALL t_status(KilnGatherStatus* out) {
    if (!out || out->size < sizeof(KilnGatherStatus)) return KILN_ERR_INVALID_ARGUMENT;
    KilnGatherStatus s{};
    s.size = sizeof s;
    s.available = g_have.load() && !g_off.load();
    s.hooked = g_hooked.load();
    s.listeners = g_listeners.count();
    s.rewards = g_rewards.load();
    s.changed = g_changed.load();
    s.faults = g_listener_faults.load() + g_read_faults.load();
    if (!s.available) {
        std::lock_guard lock(g_mu);
        std::snprintf(s.reason, sizeof s.reason, "%s", g_why.c_str());
    }
    *out = s;
    return KILN_OK;
}
const KilnGatherApi kGatherTable = {{sizeof(KilnGatherApi), KILN_GATHER_VERSION}, &t_listen, &t_unlisten, &t_status};

bool sym(const char* name, uintptr_t* out) {
    const KilnApi* api = items_api();
    *out = 0;
    return api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out;
}
bool cst(const char* name, int64_t* out) {
    const KilnApi* api = items_api();
    return api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}
// A frame offset out of an 8-bit displacement: sigdb's d8 is unsigned.
bool cst8(const char* name, int64_t* out) {
    if (!cst(name, out) || *out < 0 || *out > 255) return false;
    if (*out > 127) *out -= 256;
    return true;
}
const char* resolve() {
    const KilnApi* api = items_api();
    if (!api || !api->feature(KilnStr{kFeature, std::strlen(kFeature)})) return "items.gathering is off on this game build";
    for (Site& s : g_sites)
        if (!sym(s.name, &s.at)) return "a place where the game hands out a reward was not found on this game build";
    if (!sym("gather/NodePut", &P.node_put) || !sym("gather/NodeNext", &P.node_next) || !sym("gather/BreakableDone", &P.break_done) ||
        !sym("gather/PieceNext", &P.piece_next) || !sym("gather/RegrowNext", &P.regrow_next))
        return "a way past a reward was not found on this game build";
    if (!cst("gather/plant.tx", &P.plant_tx) || !cst8("gather/plant.host_sp", &P.plant_host) || !cst("gather/hit.source", &P.hit_source) ||
        !cst("gather/hit.root", &P.hit_root) || !cst("gather/hit.target", &P.hit_target) || !cst8("gather/node.source_bp", &P.node_source) ||
        !cst("gather/node.state_bp", &P.node_state) || !cst8("gather/node.rng_sp", &P.node_rng) ||
        !cst("gather/node.height_min", &P.height_min) || !cst("gather/node.height_max", &P.height_max) ||
        !cst("gather/node.speed_min", &P.speed_min) || !cst("gather/node.speed_max", &P.speed_max) ||
        !cst8("gather/node.transform_bp", &P.node_transform) || !cst("gather/node.count", &P.node_count) ||
        !cst("gather/node.parts", &P.node_parts) || !cst8("gather/node.target_sp", &P.node_target) || !cst("gather/node.bag_tx", &P.node_tx) ||
        !cst8("gather/dig.count_sp", &P.dig_count) || !cst8("gather/dig.list_sp", &P.dig_list) || !cst8("gather/dig.cap_bp", &P.dig_cap) ||
        !cst8("gather/breakable.item_sp", &P.loot_item) || !cst8("gather/breakable.amount_sp", &P.loot_amount) ||
        !cst8("gather/breakable.level_sp", &P.loot_level) || !cst8("gather/breakable.rng_bp", &P.loot_rng) ||
        !cst8("gather/piece.event_at", &P.piece_event_at) || !cst("gather/piece.event_bp", &P.piece_event) ||
        !cst("spawn/record.template", &P.record_template) || !cst("storage.kind", &P.storage_kind))
        return "an offset in the game's reward code was not found on this game build";
    // a way past a hooked call has to lie behind what the hook overwrites, or be the very next instruction
    if (P.dig_count != P.dig_list + 8 || P.loot_amount != P.loot_item + 4 || P.loot_level != P.loot_item + 8 ||
        P.node_put <= g_sites[1].at + kPatch || P.node_next <= P.node_put || P.storage_kind < 0)
        return "the game's reward code has another shape on this game build";
    if (!gf::items::jobStorage::is_resolved() || !gf::items::spawnRandomLoot::is_resolved() || !gf::items::inventoryAddItems::is_resolved() ||
        !gf::world::jobCommandBuffer::is_resolved() || !gf::world::currentEntityId::is_resolved() || !gf::world::entityRecord::is_resolved() ||
        !gf::world::getComponent::is_resolved() || !gf::world::getTemplateComponent::is_resolved())
        return "a game function the rewards need was not found on this game build";
    return nullptr;
}

}  // namespace

// Every service is up and the game functions are bound: before that kiln.gather says that Kiln is still starting.
void gather_ready() {
    const char* why = resolve();
    {
        std::lock_guard lock(g_mu);
        g_why = why ? why : "";
    }
    g_have.store(!why, std::memory_order_release);
    g_want.store(&want_marks, std::memory_order_release);
    g_marks_work.store(!why, std::memory_order_release);
    if (why) items_log(KILN_LOG_WARN, "gathering: %s", why);
    report_row();
}

void gather_publish() {
    if (const KilnApi* api = items_api())
        api->register_service(items_owner(), KilnStr{KILN_GATHER_SERVICE, sizeof(KILN_GATHER_SERVICE) - 1}, &kGatherTable);
}

void gather_world_stop() {
    if (gather::g_marking.load(std::memory_order_acquire)) gather::forget_marks();
}

void gather_cancel_owner(KilnOwner owner) { g_listeners.remove_owner(owner); }

}  // namespace kitems
