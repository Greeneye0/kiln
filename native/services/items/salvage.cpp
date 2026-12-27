// SPDX-License-Identifier: MIT
// gate: binder inventoryState (Items.Salvage: the game's own Trash request in one player's input around one run; the game does the change)
// kiln.items salvage (1.0; docs/kiln/services/items.md "Salvage"): one piece of gear salvaged as the game does it. The
// game's own Trash request is put into the player's input around one run of inventory_actions and taken out again, so the
// game works out what comes out and swaps the piece for it in its own transaction (no room: nothing happens). It goes in
// only while the player has no inventory action of their own waiting (an item action, a move, a sort), and the player's last
// one is put back, so theirs is never lost, and a piece that is gone after the run went by this request. Greeneye0's Auto
// Loot's method (MIT, Copyright (c) 2026 Greeneye0).
//
// The game runs inventory_actions in pieces, on several workers at once when players are in the world, each piece for its
// own players. A request goes in only in the piece that runs its player: another piece may be reading that player's input.
//
// Nothing is hooked until something is salvaged; with nothing waiting the hook costs one atomic load.
#include "../owner_retire.h"
#include "salvage.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <utility>
#include <vector>

#include "engine.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_types.h"
#include "xfer.h"

namespace kitems::salvage {
namespace {

namespace gf = kiln::gate::functions;

constexpr uint32_t fnv(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}
constexpr uint32_t kHashInput = fnv("keen::ecs::PlayerInput");
constexpr uint32_t kHashConsumed = fnv("keen::ecs::ServerConsumedPlayerInput");
constexpr uint32_t kHashInventory = fnv("keen::ecs::Inventory");

// kiln-game-value: kept: keen::ecs::Inventory is 8 stacks, as items.cpp reads it; the component's size is checked before a read (1.0 loot lane)
constexpr uint32_t kStacks = 8;          // keen::ecs::Inventory: 8 stacks of {u32 item, u32 count, u32 item entity}
// kiln-game-value: sigdb gameplay/pi.item.version: the capture is checked against this and salvage is off if it differs
constexpr int64_t kVersionAt = 0x10;     // in the item action: after the two InventorySlotIds (checked against sigdb)
// kiln-game-value: sigdb gameplay/pi.item.type: checked the same way
constexpr int64_t kTypeAt = 0x14;        // then the action's type byte (checked against sigdb)
constexpr uint32_t kActionSize = 24;     // the whole item action
constexpr uint32_t kFreshVersion = 0x40000000u;  // flipped into the version so the game sees a new request
constexpr ULONGLONG kTryMs = 2000;       // the player's own actions are waited out this long
constexpr ULONGLONG kKeepMs = 10000;     // an answer nobody takes is dropped
constexpr size_t kMaxRequests = 32, kPerRun = 8;

struct Layout {
    int64_t version = 0, type = 0, slot = 0, consumed = 0;
    int64_t transfer = 0, transfer_done = 0, sort = 0, sort_done = 0;  // the versions of the player's move and sort
    int64_t entities = 0, entity_count = 0;                            // in the job: the players of this piece of the run
    uint8_t trash = 0;
    int64_t equipment = 0;  // InventoryCategory.Equipment: what lies on such a page is worn
};

enum class State { Waiting, Running, Done };

struct Request {
    uint64_t ticket = 0;
    KilnOwner owner = 0;
    uint32_t player = 0, inventory = 0, index = 0, item = 0, piece = 0;
    ULONGLONG made = 0;
    State state = State::Waiting;
    std::vector<std::pair<uint32_t, uint64_t>> before;  // what the player carried right before the game ran it
    KilnSalvageResult result{};
};

struct Injected {
    uint64_t ticket;
    uint32_t player;
    uint32_t consumed, version;
    uint8_t action[kActionSize];
};

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Layout g_l;
bool g_ready = false, g_can = false;  // under g_setup
std::mutex g_setup;
KilnHandle g_hook = 0;

std::mutex g_lock;  // the requests
std::vector<Request> g_requests;
uint64_t g_next = 1;
std::atomic<int> g_waiting{0};  // Waiting or Running: the hook's one question

thread_local Injected t_in[kPerRun];
thread_local size_t t_count = 0;

void count_locked() {
    g_waiting.store(static_cast<int>(std::count_if(g_requests.begin(), g_requests.end(), [](const Request& q) {
        return q.state == State::Waiting || q.state == State::Running;
    })));
}

uint32_t u32_at(const uint8_t* p, int64_t at) {
    uint32_t v;
    std::memcpy(&v, p + at, sizeof v);
    return v;
}
void set_u32(uint8_t* p, int64_t at, uint32_t v) { std::memcpy(p + at, &v, sizeof v); }

uint8_t* component(uintptr_t world, uint32_t hash, uint32_t entity, uint64_t min_size) {
    if (!world || !entity) return nullptr;
    PtrSize ps{};
    if (!gf::world::getComponent::call(g_owner, &ps, reinterpret_cast<void*>(world), hash, entity).ok() || ps.size < min_size)
        return nullptr;
    return static_cast<uint8_t*>(ps.ptr);
}

// The world a system's run is for (its ProgramContext's job says which).
uintptr_t world_of(void* program) {
    void* job = program ? *static_cast<void**>(program) : nullptr;
    if (!job) return 0;
    const auto storage = gf::items::jobStorage::call(g_owner, job);
    return storage.ok() && storage.value && E.world_storage
               ? reinterpret_cast<uintptr_t>(storage.value) - static_cast<uintptr_t>(E.world_storage)
               : 0;
}

// Whether this piece of the run is for the player. The game never has two pieces with one player at a time.
bool runs_for(void* program, uint32_t player) {
    const uint8_t* job = *static_cast<const uint8_t**>(program);
    uint64_t count = 0;
    const uint8_t* ids = nullptr;
    std::memcpy(&count, job + g_l.entity_count, sizeof count);
    std::memcpy(&ids, job + g_l.entities, sizeof ids);
    // kiln-game-value: kept: the job lists its entities 16 bytes apart, as kiln.world's slices read them (wraps.cpp)
    for (uint64_t i = 0; ids && i < count; ++i)
        if (u32_at(ids, static_cast<int64_t>(i) * 16) == player) return true;
    return false;
}

// Whether the slot still holds that very piece.
bool holds(uintptr_t world, const Request& q) {
    const uint8_t* inv = component(world, kHashInventory, q.inventory, kStacks * 12);
    return inv && u32_at(inv, q.index * 12) == q.item && u32_at(inv, q.index * 12 + 4) && u32_at(inv, q.index * 12 + 8) == q.piece;
}

// The player's inventory pages: what they carry of each item, and the asked slot among them.
struct Bags {
    std::vector<std::pair<uint32_t, uint64_t>> have;
    bool theirs = false;  // the slot is one of this player's
    bool worn = false;    // what lies in it is worn or held
};
Bags bags_of(uintptr_t world, uint32_t player, uint32_t inventory, uint32_t index) {
    static thread_local std::vector<KilnItemsSlot> slots(KILN_ITEMS_MAX_INVENTORIES * kStacks);
    ReadOut out{};
    out.slots = slots.data();
    out.capacity = static_cast<uint32_t>(slots.size());
    out.no_stamp = true;
    unsigned long code = 0;
    Bags b;
    if (!world || !read_inventory(world, nullptr, player, &out, &code)) return b;
    for (uint32_t i = 0; i < out.written; ++i) {
        const KilnItemsSlot& s = slots[i];
        if (s.slot == KILN_SLOT_ID(inventory, index)) {
            b.theirs = true;
            b.worn = (s.flags & KILN_ITEMS_SLOT_EQUIPPED) != 0 || s.category == g_l.equipment;
        }
        if (!s.item || !s.count) continue;
        const auto it = std::find_if(b.have.begin(), b.have.end(), [&](const auto& h) { return h.first == s.item; });
        if (it == b.have.end()) b.have.emplace_back(s.item, s.count);
        else it->second += s.count;
    }
    return b;
}

void finish(Request& q, uint32_t state) {
    q.state = State::Done;
    q.result.state = state;
}

void finish_salvaged(Request& q, uintptr_t world) {
    finish(q, KILN_SALVAGE_DONE);
    for (const auto& [item, count] : bags_of(world, q.player, q.inventory, q.index).have) {
        const auto was = std::find_if(q.before.begin(), q.before.end(), [item = item](const auto& h) { return h.first == item; });
        const uint64_t had = was == q.before.end() ? 0 : was->second;
        if (count > had && q.result.got_count < KILN_SALVAGE_GOT)
            q.result.got[q.result.got_count++] = {item, static_cast<uint32_t>(count - had)};
    }
}

// True when the request is in the player's input. Else: they have an action of their own waiting (it waits too), or it is
// over (the piece is no longer there, or worn by now).
bool put_in(uintptr_t world, Request& q, Injected& out) {
    const int64_t end = std::max({g_l.slot + kActionSize, g_l.version + 4, g_l.type + 1, g_l.transfer + 4, g_l.sort + 4});
    const int64_t done = std::max({g_l.consumed, g_l.transfer_done, g_l.sort_done}) + 4;
    uint8_t* input = component(world, kHashInput, q.player, static_cast<uint64_t>(end));
    const uint8_t* consumed = component(world, kHashConsumed, q.player, static_cast<uint64_t>(done));
    if (!input || !consumed || !holds(world, q)) return finish(q, KILN_SALVAGE_GONE), false;
    const uint32_t version = u32_at(input, g_l.version);
    if (version != u32_at(consumed, g_l.consumed) || u32_at(input, g_l.transfer) != u32_at(consumed, g_l.transfer_done) ||
        u32_at(input, g_l.sort) != u32_at(consumed, g_l.sort_done))
        return false;
    Bags bags = bags_of(world, q.player, q.inventory, q.index);
    if (!bags.theirs) return finish(q, KILN_SALVAGE_GONE), false;
    if (bags.worn) return finish(q, KILN_SALVAGE_WORN), false;
    q.before = std::move(bags.have);
    out.ticket = q.ticket;
    out.player = q.player;
    out.consumed = version;
    out.version = version ^ kFreshVersion;
    std::memcpy(out.action, input + g_l.slot, kActionSize);
    uint8_t* action = input + g_l.slot;
    std::memset(action, 0, kActionSize);
    set_u32(action, 0, q.inventory);
    action[4] = static_cast<uint8_t>(q.index);
    input[g_l.type] = g_l.trash;
    set_u32(input, g_l.version, out.version);
    return true;
}

// True when the game ran it. The player's own last action and its consumed version stand again.
bool put_back(uintptr_t world, const Injected& in) {
    if (uint8_t* input = component(world, kHashInput, in.player, static_cast<uint64_t>(g_l.version) + 4);
        input && u32_at(input, g_l.version) == in.version)
        std::memcpy(input + g_l.slot, in.action, kActionSize);
    uint8_t* consumed = component(world, kHashConsumed, in.player, static_cast<uint64_t>(g_l.consumed) + 4);
    if (!consumed || u32_at(consumed, g_l.consumed) != in.version) return false;
    set_u32(consumed, g_l.consumed, in.consumed);
    return true;
}

void run_before(void* program) {
    const uintptr_t world = world_of(program);
    if (!world || world != g_api->world(KILN_WORLD_SERVER)) return;  // never a client's prediction
    std::lock_guard<std::mutex> lock(g_lock);
    const ULONGLONG now = GetTickCount64();
    for (Request& q : g_requests) {
        if (q.state != State::Waiting) continue;
        if (now - q.made > kTryMs) {
            finish(q, KILN_SALVAGE_NOT_RUN);
            continue;
        }
        // one request per player in a run: the input holds one item action
        if (t_count >= kPerRun || !runs_for(program, q.player) ||
            std::any_of(t_in, t_in + t_count, [&](const Injected& i) { return i.player == q.player; }))
            continue;
        if (put_in(world, q, t_in[t_count])) q.state = State::Running, ++t_count;
    }
    count_locked();
}

void run_after(void* program) {
    const uintptr_t world = world_of(program);
    bool ran[kPerRun] = {};
    for (size_t i = 0; i < t_count; ++i) ran[i] = put_back(world, t_in[i]);  // first: whatever else happens
    std::lock_guard<std::mutex> lock(g_lock);
    for (size_t i = 0; i < t_count; ++i) {
        const auto q = std::find_if(g_requests.begin(), g_requests.end(), [&](const Request& r) { return r.ticket == t_in[i].ticket; });
        if (q == g_requests.end() || q->state != State::Running) continue;  // its mod went meanwhile
        if (!ran[i]) q->state = State::Waiting;                             // another run has the player: again
        // the game swaps the piece for what comes out, or leaves it, in one transaction inside the run (inventory_actions,
        // its Trash), so this is the answer; later the player may have moved the piece
        else if (holds(world, *q)) finish(*q, KILN_SALVAGE_REFUSED);
        else finish_salvaged(*q, world);
    }
    count_locked();
}

void KILN_CALL before(void* program, void*) {
    if (!g_waiting.load(std::memory_order_acquire) || t_count) return;
    __try {
        run_before(program);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        items_log(KILN_LOG_WARN, "items salvage: a run faulted; the game's own behaviour stood");
    }
}

void KILN_CALL after(void* program, void*) {
    if (!t_count) return;
    __try {
        run_after(program);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        items_log(KILN_LOG_WARN, "items salvage: putting a player's input back faulted");
    }
    t_count = 0;
}

bool constant(const char* name, int64_t* out) {
    return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out >= 0;
}

// What this build can do. kiln.types fills some time into the process, so it is worked out on the first question.
bool can() {
    std::lock_guard<std::mutex> lock(g_setup);
    if (g_ready || !g_api) return g_can;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t || !t->type_count || !t->type_count()) return false;
    g_ready = true;
    const int64_t trash = kiln::game_enum::value(t, "ItemActionType", "Trash");
    g_l.equipment = kiln::game_enum::value(t, "keen::InventoryCategory", "Equipment");
    g_can = t->header.size >= offsetof(KilnTypesApi, system_hook) + sizeof(t->system_hook) && t->system_find && t->system_hook &&
            gf::world::getComponent::is_resolved() && gf::items::jobStorage::is_resolved() && E.world_storage && trash > 0 &&
            trash < 256 && g_l.equipment > 0 && constant("gameplay/pi.item.version", &g_l.version) && constant("gameplay/pi.item.type", &g_l.type) &&
            constant("gameplay/pi.item.slot", &g_l.slot) && constant("gameplay/scpi.item", &g_l.consumed) &&
            constant("gameplay/pi.transfer.version", &g_l.transfer) && constant("gameplay/scpi.transfer", &g_l.transfer_done) &&
            constant("gameplay/pi.sort.version", &g_l.sort) && constant("gameplay/scpi.sort", &g_l.sort_done) &&
            constant("world/job.entity_list", &g_l.entities) && constant("world/job.entity_count", &g_l.entity_count) &&
            g_l.version - g_l.slot == kVersionAt && g_l.type - g_l.slot == kTypeAt;
    g_l.trash = static_cast<uint8_t>(trash);
    return g_can;
}

bool install() {
    std::lock_guard<std::mutex> lock(g_setup);
    if (g_hook) return true;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    constexpr char kSystem[] = "inventory_actions";
    const int32_t index = t->system_find(KilnStr{kSystem, sizeof(kSystem) - 1});
    if (index < 0 || t->system_hook(g_owner, static_cast<uint32_t>(index), &before, &after, nullptr, &g_hook) != KILN_OK) g_hook = 0;
    return g_hook != 0;
}

}  // namespace

void resolve(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound()) gf::bind_from(api);
}

uint32_t KILN_CALL t_status() { return can() ? 1u : 0u; }

KilnResult KILN_CALL t_salvage(KilnOwner owner, KilnEntity player, uint64_t slot, uint64_t* ticket) {
    const uint32_t inventory = static_cast<uint32_t>(slot), index = static_cast<uint32_t>(slot >> 32);
    if (!ticket || !player || !inventory || index >= kStacks) return KILN_ERR_INVALID_ARGUMENT;
    *ticket = 0;
    if (!can()) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    const uint8_t* inv = component(world, kHashInventory, inventory, kStacks * 12);
    if (!inv || !component(world, kHashInput, player, static_cast<uint64_t>(g_l.version) + 4)) return KILN_ERR_NOT_FOUND;
    Request q;
    q.owner = owner;
    q.player = player;
    q.inventory = inventory;
    q.index = index;
    q.item = u32_at(inv, index * 12);
    q.piece = u32_at(inv, index * 12 + 8);
    if (!q.item || !u32_at(inv, index * 12 + 4)) return KILN_ERR_NOT_FOUND;
    if (!q.piece || q.piece == 0xffffffffu) return KILN_ERR_INVALID_ARGUMENT;  // a plain stack is no piece of gear
    const Bags bags = bags_of(world, player, inventory, index);
    if (!bags.theirs) return KILN_ERR_NOT_FOUND;  // another player's, or a chest's
    if (!install()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard<std::mutex> lock(g_lock);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const ULONGLONG now = GetTickCount64();
    std::erase_if(g_requests, [now](const Request& r) { return r.state != State::Running && now - r.made > kKeepMs; });
    if (g_requests.size() >= kMaxRequests ||
        std::any_of(g_requests.begin(), g_requests.end(), [&](const Request& r) { return r.state != State::Done && r.piece == q.piece; }))
        return KILN_ERR_UNAVAILABLE;
    q.ticket = g_next++;
    q.made = now;
    q.result.size = sizeof q.result;
    q.result.item = q.item;
    if (bags.worn) finish(q, KILN_SALVAGE_WORN);
    *ticket = q.ticket;
    g_requests.push_back(std::move(q));
    count_locked();
    return KILN_OK;
}

KilnResult KILN_CALL t_salvage_take(uint64_t ticket, KilnSalvageResult* out) {
    if (!out || out->size != sizeof(KilnSalvageResult)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api || !g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard<std::mutex> lock(g_lock);
    const auto q = std::find_if(g_requests.begin(), g_requests.end(), [ticket](const Request& r) { return r.ticket == ticket; });
    if (q == g_requests.end()) return KILN_ERR_NOT_FOUND;
    if (q->state == State::Waiting) {
        // no piece of the run is for a player who left, so that is seen here
        const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
        if (!component(world, kHashInput, q->player, static_cast<uint64_t>(g_l.version) + 4) || !holds(world, *q))
            finish(*q, KILN_SALVAGE_GONE);
        else if (GetTickCount64() - q->made > kTryMs) finish(*q, KILN_SALVAGE_NOT_RUN);
    }
    if (q->state != State::Done) {
        *out = {};
        out->size = sizeof *out;
        out->state = KILN_SALVAGE_PENDING;
        out->item = q->item;
        return KILN_OK;
    }
    *out = q->result;
    g_requests.erase(q);
    count_locked();
    return KILN_OK;
}

void end_owner(KilnOwner owner) {
    std::lock_guard<std::mutex> lock(g_lock);
    std::erase_if(g_requests, [owner](const Request& r) { return r.owner == owner; });  // a run under way still puts back
    count_locked();
}

void world_reset() {
    std::lock_guard<std::mutex> lock(g_lock);
    g_requests.clear();
    count_locked();
}

}  // namespace kitems::salvage
