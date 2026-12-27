// SPDX-License-Identifier: MIT
// gate: binder inventoryState (kiln.items loot: one player's loot pass steered and read, a marked container's stacks copied; no component written)
// gate: raw-function items/AreaLootBoxSite, items/AreaLootRadiusSite and items/AreaLootPullSite are places inside the area
// loot system, not functions: three mid hooks
// kiln.items loot (1.0; docs/kiln/services/items.md "Loot"). The methods are Greeneye0's Auto Loot's (MIT, Copyright (c)
// 2026 Greeneye0): the pickup numbers per pass, drops taken at once, unwanted drops left out of the loot system's search,
// and a container's loot read through a copy that leaves unwanted stacks out.
//
// The area loot system runs once per player and step on job workers. A before hook decides what this pass needs (nothing:
// one atomic read and out). The three sites then give the pass its own search box, radii and pull decision; the search
// the pass makes (items.areaLootSystem#lootSearch) loses the drops its filters leave; a marked container's loot
// (items.lootAction#sourceInventory) is read from a copy without the stacks its filters leave, so the game leaves them in
// the container. Nothing of the world is written. Everything is hooked on the first request only, and stays hooked.
#include "../owner_retire.h"
#include "loot.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cfloat>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "engine.h"
#include "game_functions/content.g.h"
#include "game_functions/items.g.h"
#include "game_functions/players.g.h"
#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "kiln_hook.hpp"
#include "loot_core.h"
#include "xfer.h"

namespace kitems {
KilnResult items_item_info(uint32_t id, KilnItemInfo* out);  // items.cpp
}

namespace kitems::loot_game {
namespace {

namespace gf = kiln::gate::functions;
using namespace kitems::loot;

static_assert(KILN_LOOT_GROUND == kGround && KILN_LOOT_CORPSE == kCorpse && KILN_LOOT_CHEST == kChest &&
                  KILN_LOOT_PLANT == kPlant && KILN_LOOT_COUNTED_ONLY == kCountedOnly && KILN_LOOT_COUNTED_NEVER == kCountedNever &&
                  KILN_LOOT_LEFT_FILTER == static_cast<uint32_t>(Why::Filter) &&
                  KILN_LOOT_LEFT_LIMIT == static_cast<uint32_t>(Why::Limit) &&
                  KILN_LOOT_LEFT_COUNTED == static_cast<uint32_t>(Why::Counted),
              "loot_core.h and kiln_items.h name the same values");

constexpr uint32_t fnv(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}
constexpr uint32_t kHashRuntimePickup = fnv("keen::ecs::DynamicRuntimePickupItem");
constexpr uint32_t kHashTemplatePickup = fnv("keen::ecs::RuntimePickupItem");
constexpr uint32_t kHashPickup = fnv("keen::ecs::PickupItem");
constexpr uint32_t kHashLootNode = fnv("keen::ecs::SceneLootNodeId");
constexpr uint32_t kHashItemState = fnv("keen::ecs::ItemState");
constexpr uint32_t kHashPlayerInput = fnv("keen::ecs::PlayerInput");
constexpr uint32_t kHashOffer = fnv("keen::ecs::InteractionOfferRuntime");
constexpr uint32_t kHashInventory = fnv("keen::ecs::Inventory");

// kiln-game-value: kept: keen::ecs::Inventory is 8 stacks, as items.cpp reads it; the component's size is checked before a read (1.0 loot lane)
constexpr uint32_t kStacks = 8;        // keen::ecs::Inventory: 8 stacks of {u32 item, u32 count, u32 item entity}
constexpr uint32_t kRowBytes = 16;     // kiln-game-value: kept: the search's row {u32 entity, f32 distance squared}, sigdb-pinned
constexpr uint32_t kMaxPlayers = 1023;
constexpr ULONGLONG kMarkMs = 500;     // the loot event is handled in this step or the next
constexpr ULONGLONG kAskMs = 5000;
constexpr size_t kMaxMarks = 64, kMaxAsks = 64, kKnowledgeRoom = 32;
// kiln-game-value: not a game value: Kiln's own distance, a little past the game's usual 3.5 m pickup
constexpr float kHandReach = 4.0f;     // metres: what holding the loot key takes by hand is never filtered

struct QueryList {  // the list world.spatialQuery fills
    uint8_t* data;
    uint64_t count, capacity;
};

// Where this build keeps what the loose items and the player's options say (kiln.types; 0 offsets: unknown).
struct Layout {
    bool runtime = false;  // DynamicRuntimePickupItem (else PickupItem)
    uint32_t item = 0, level = 0, rarity = 0, amount = 0;  // in the loose item's component
    uint32_t state_item = 0, state_rarity = 0, state_level = 0, state_size = 0;  // state_level 0: not on this build
    uint32_t input_flags = 0, input_size = 0;
    int collect_bit = -1;  // PlayerSettingFlags.AutoCollectLooseLoot
    int64_t input_at = 0;  // byte offset in the loot system's context, zero if unavailable
    uint8_t area_loot = 0;
};

struct PlayerSettings {
    KilnOwner owner = 0;
    float reach[4] = {};
    bool instant = false;
};
struct Mark {
    KilnOwner owner = 0;
    uint32_t container = 0, player = 0, source = 0;
    ULONGLONG until = 0;
};
struct Ask {
    uint64_t ticket = 0;
    KilnOwner owner = 0;
    uint32_t player = 0, entity = 0;
    ULONGLONG when = 0;
    bool done = false;
    std::vector<KilnLootKnowledge> rows;
};

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
uint32_t g_can = 0;  // KILN_LOOT_CAN_* (resolve)
Layout g_l;
int64_t g_knowledge_at = 0;  // byte offset of the knowledge handle in the loot system's context
int64_t g_guest_at = 0;      // byte offset of the last accepted player in an interaction offer

std::mutex g_lock;  // the tables below
std::shared_ptr<const Filters> g_filters = std::make_shared<Filters>();
std::unordered_map<uint32_t, PlayerSettings> g_players;
std::unordered_map<uint32_t, LeftLog> g_left;
std::vector<Mark> g_marks;
std::vector<Ask> g_asks;
uint64_t g_next_handle = 1, g_next_ticket = 1;

// The fast path of every pass, read without the lock: does any pass need anything, and whose.
std::atomic<bool> g_any{false}, g_everyone{false}, g_marked{false};
constexpr size_t kListed = 64;
std::atomic<uint32_t> g_listed[kListed];
std::atomic<bool> g_listed_all{false};  // more players than the list holds: every pass looks

void relist_locked() {
    std::vector<uint32_t> who;
    bool everyone = false;
    auto add = [&](uint32_t p) {
        if (p && std::find(who.begin(), who.end(), p) == who.end()) who.push_back(p);
    };
    for (const Filter& f : g_filters->all) {
        if (!f.player) everyone = true;
        add(f.player);
    }
    for (const auto& [player, s] : g_players) add(player);
    for (const Ask& a : g_asks)
        if (!a.done) add(a.player);
    g_listed_all.store(who.size() > kListed, std::memory_order_relaxed);
    for (size_t i = 0; i < kListed; ++i) g_listed[i].store(i < who.size() ? who[i] : 0, std::memory_order_relaxed);
    g_everyone.store(everyone, std::memory_order_relaxed);
    g_any.store(everyone || !who.empty(), std::memory_order_release);
}

bool listed(uint32_t player) {
    if (g_everyone.load(std::memory_order_relaxed) || g_listed_all.load(std::memory_order_relaxed)) return true;
    for (const auto& p : g_listed)
        if (p.load(std::memory_order_relaxed) == player) return true;
    return false;
}

// ---- reading the game, from the job worker of a pass or a loot action ----
struct Reader {
    void* program = nullptr;  // the ProgramContext (the systems' context[0])
    uintptr_t world = 0;      // the world whose components kiln reads
};

Reader reader_of(void* program) {
    Reader r{program, 0};
    void* job = *static_cast<void**>(program);
    if (!job) return r;
    const auto storage = gf::items::jobStorage::call(g_owner, job);
    if (storage.ok() && storage.value && E.world_storage)
        r.world = reinterpret_cast<uintptr_t>(storage.value) - static_cast<uintptr_t>(E.world_storage);
    return r;
}

const uint8_t* component(const Reader& r, uint32_t hash, uint32_t entity, uint64_t min_size) {
    if (!r.world || !entity) return nullptr;
    PtrSize ps{};
    if (!gf::world::getComponent::call(g_owner, &ps, reinterpret_cast<void*>(r.world), hash, entity).ok() || ps.size < min_size)
        return nullptr;
    return static_cast<const uint8_t*>(ps.ptr);
}

uint32_t u32_at(const uint8_t* p, uint32_t at) {
    uint32_t v;
    std::memcpy(&v, p + at, sizeof v);
    return v;
}

// The data of a loose item entity: its own component, or its template's when its own names no item.
const uint8_t* loose_data(const Reader& r, uint32_t entity) {
    const uint32_t need = g_l.amount + 2;
    if (!g_l.runtime) return component(r, kHashPickup, entity, need);
    const uint8_t* own = component(r, kHashRuntimePickup, entity, need);
    if (own && u32_at(own, g_l.item)) return own;
    const auto made = gf::world::getTemplateComponent::call(g_owner, reinterpret_cast<void*>(r.world), kHashTemplatePickup, entity);
    const auto* tpl = made.ok() ? static_cast<const uint8_t*>(made.value) : nullptr;
    return tpl && u32_at(tpl, g_l.item) ? tpl : own;
}

void kind_of(uint32_t item, uint8_t* category, uint8_t* rarity) {
    KilnItemInfo info{};
    info.size = sizeof info;
    if (item && items_item_info(item, &info) == KILN_OK) *category = info.category, *rarity = info.rarity;
}

uint32_t loot_node(const Reader& r, uint32_t entity) {
    const uint8_t* n = component(r, kHashLootNode, entity, 4);
    return n ? u32_at(n, 0) : 0;
}

// How many of `item` the player carries, over every inventory page.
uint64_t carried(const Reader& r, uint32_t player, uint32_t item) {
    static thread_local std::vector<KilnItemsSlot> slots(KILN_ITEMS_MAX_INVENTORIES * kStacks);
    ReadOut out{};
    out.slots = slots.data();
    out.capacity = static_cast<uint32_t>(slots.size());
    out.no_stamp = true;
    unsigned long code = 0;
    if (!r.world || !read_inventory(r.world, nullptr, player, &out, &code)) return 0;
    uint64_t n = 0;
    for (uint32_t i = 0; i < out.written; ++i)
        if (slots[i].item == item) n += slots[i].count;
    return n;
}

// The knowledge taking `entity` would teach (world.knowledgeOps); rows written, or 0.
uint32_t knowledge_of(const Reader& r, uint64_t knowledge, uint32_t entity, KilnLootKnowledge* rows, uint32_t room) {
    struct {
        void* entries;
        uint64_t count;
    } ops;
    alignas(8) uint32_t found[kKnowledgeRoom][3] = {};
    ops = {found, kKnowledgeRoom};
    if (!knowledge || !gf::world::knowledgeOps::call(g_owner, &ops, r.program, knowledge, entity).ok()) return 0;
    uint32_t n = 0;
    for (uint32_t i = 0; i < kKnowledgeRoom && n < room; ++i)
        if (found[i][0]) rows[n++] = {found[i][0], found[i][1], found[i][2]};
    return n;
}

// The player's own "auto-collect loose loot" option as the server holds it (a mod's hold included).
bool auto_collects(const Reader& r, uint32_t player) {
    if (g_l.collect_bit < 0) return true;
    const uint8_t* input = component(r, kHashPlayerInput, player, g_l.input_size);
    if (!input) return true;
    uint16_t flags;
    std::memcpy(&flags, input + g_l.input_flags, sizeof flags);
    return (flags >> g_l.collect_bit) & 1;
}

// The loot system's job worker, with this pass's own input. An ordinary typed call goes through the entry, so
// observers of players.buttonHeld see this question too. The game's collecting answer alone can stay false when
// every nearby drop was filtered out last time, or true from the option even after the key was released.
bool by_hand(const uint64_t* context, const Reader& reader, uint32_t player, bool collecting) {
    if (g_l.input_at) {
        auto* input = reinterpret_cast<void*>(context[g_l.input_at / sizeof(uint64_t)]);
        if (input) {
            const auto held = gf::players::buttonHeld::call(g_owner, input, g_l.area_loot);
            if (held.ok()) return held.value;
        }
    }
    static std::atomic<bool> warned{false};
    if (!warned.exchange(true, std::memory_order_relaxed))
        items_log(KILN_LOG_WARN, "items loot: cannot read the loot key, using the game's collecting answer and option");
    return collecting && !auto_collects(reader, player);
}

// ---- a pass ----
struct Pass {
    bool on = false;
    Reader reader;
    uint32_t player = 0;
    uint64_t knowledge = 0;
    bool by_hand = false;
    std::shared_ptr<const Filters> filters;  // keeps the judge's pointers alive
    Judge judge;
};
thread_local Pass t_pass;
// kiln-game-value: not a game value: only a first guess, replaced by what the radius site reads
std::atomic<float> g_game_radius{3.5f};  // the game's usual radius, as the radius site last saw it

void note_left(uint32_t player, const Left* lefts, size_t n) {
    if (!n) return;
    std::lock_guard<std::mutex> lock(g_lock);
    LeftLog& log = g_left[player];
    for (size_t i = 0; i < n; ++i) log.note(lefts[i]);
}

// The game's own function runs outside the lock: the other players' passes go on meanwhile.
void answer_asks(const Reader& r, uint64_t knowledge, uint32_t player) {
    struct Answer {
        uint64_t ticket;
        uint32_t entity;
        std::vector<KilnLootKnowledge> rows;
    };
    std::vector<Answer> answers;
    {
        std::lock_guard<std::mutex> lock(g_lock);
        for (const Ask& a : g_asks)
            if (!a.done && a.player == player) answers.push_back({a.ticket, a.entity, {}});
    }
    if (answers.empty()) return;
    for (Answer& a : answers) {
        KilnLootKnowledge rows[kKnowledgeRoom];
        a.rows.assign(rows, rows + knowledge_of(r, knowledge, a.entity, rows, kKnowledgeRoom));
    }
    std::lock_guard<std::mutex> lock(g_lock);
    for (Answer& a : answers) {
        const auto it = std::find_if(g_asks.begin(), g_asks.end(), [&](const Ask& q) { return q.ticket == a.ticket; });
        if (it != g_asks.end()) it->rows = std::move(a.rows), it->done = true;  // else: its mod went meanwhile
    }
    relist_locked();
}

void begin_pass(uint64_t* context, bool collecting) {
    t_pass.on = false;
    t_site = {};
    if (!g_any.load(std::memory_order_acquire)) return;
    void* program = reinterpret_cast<void*>(context[0]);
    if (!program) return;
    alignas(64) uint32_t who[16] = {};
    if (!gf::world::currentEntityId::call(g_owner, program, who).ok()) return;
    const uint32_t player = who[0];
    if (!player || player > kMaxPlayers || !listed(player)) return;
    const uint64_t knowledge =
        g_knowledge_at ? *reinterpret_cast<const uint64_t*>(reinterpret_cast<const uint8_t*>(context) + g_knowledge_at) : 0;
    const Reader reader = reader_of(program);
    answer_asks(reader, knowledge, player);
    SiteValues site;
    {
        std::lock_guard<std::mutex> lock(g_lock);
        if (const auto it = g_players.find(player); it != g_players.end())
            site = {it->second.reach[0], it->second.instant};
        t_pass.filters = g_filters;
    }
    t_site = site;
    t_pass.judge = t_pass.filters->for_player(player);
    if (t_pass.judge.empty()) return;
    t_pass.reader = reader;
    t_pass.player = player;
    t_pass.knowledge = knowledge;
    t_pass.by_hand = by_hand(context, reader, player, collecting);
    t_pass.on = true;
}

void end_pass() {
    t_pass.on = false;
    t_pass.filters.reset();
    t_pass.judge = {};
    t_site = {};
}

// Takes the drops the filters leave out of the pass's search, so they neither fly to the player nor are picked up. The
// list is changed only once every drop is judged: a read that faults half way leaves the game its whole list, and never a
// list with one drop in it twice.
void drop_unwanted(QueryList* list) {
    Pass& p = t_pass;
    const float radius = t_site.reach > 0 ? t_site.reach : g_game_radius.load(std::memory_order_relaxed);
    const uint64_t n = list->capacity && list->count > list->capacity ? list->capacity : list->count;
    std::vector<std::pair<uint32_t, uint64_t>> have;  // per item: carried, plus what this pass lets through
    Left lefts[kLeftKept];
    size_t left_n = 0;
    static thread_local std::vector<uint8_t> leave;
    leave.assign(n, 0);
    for (uint64_t i = 0; i < n; ++i) {
        const uint8_t* row = list->data + i * kRowBytes;
        uint32_t entity;
        float distance2;
        std::memcpy(&entity, row, 4);
        std::memcpy(&distance2, row + 4, 4);
        const uint8_t* data = loose_data(p.reader, entity);
        const uint32_t item = data ? u32_at(data, g_l.item) : 0;
        const bool in_hand = p.by_hand && distance2 <= kHandReach * kHandReach;
        bool take = true;
        if (item && !in_hand) {
            Thing t;
            t.item = item;
            t.source = kGround;
            kind_of(item, &t.category, &t.rarity);
            if (g_l.level && data[g_l.level]) t.level = data[g_l.level], t.rarity = data[g_l.rarity];  // a gear piece's own
            if (p.judge.needs.node) t.node = loot_node(p.reader, entity);
            if (p.judge.needs.counted) {
                KilnLootKnowledge one;
                t.counted = knowledge_of(p.reader, p.knowledge, entity, &one, 1) != 0;
            }
            uint64_t* count = nullptr;
            if (p.judge.needs.have) {
                auto it = std::find_if(have.begin(), have.end(), [&](const auto& h) { return h.first == item; });
                if (it == have.end()) it = have.emplace(have.end(), item, carried(p.reader, p.player, item));
                count = &it->second;
            }
            const auto v = p.judge.judge(t, count ? *count : 0);
            take = v.take;
            const bool in_reach = distance2 <= radius * radius;
            if (take && count && in_reach) {
                uint16_t amount;
                std::memcpy(&amount, data + g_l.amount, sizeof amount);
                *count += amount ? amount : 1;
            }
            if (!take && in_reach && left_n < kLeftKept)
                lefts[left_n++] = {item, kGround, v.why, v.filter, v.rule, GetTickCount64()};
        }
        leave[i] = !take;
    }
    uint64_t kept = 0;
    for (uint64_t i = 0; i < n; ++i) {
        if (leave[i]) continue;
        if (kept != i) std::memcpy(list->data + kept * kRowBytes, list->data + i * kRowBytes, kRowBytes);
        ++kept;
    }
    list->count = kept;
    note_left(p.player, lefts, left_n);
}

// ---- hooks ----
std::atomic<uint64_t> g_faults{0};
template <typename Body>
void guarded(Body&& body) {
    __try {
        body();
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        if (g_faults.fetch_add(1) == 0) items_log(KILN_LOG_WARN, "items loot: a pass faulted; the game's own behaviour stood");
    }
}

void on_system_before(gf::items::areaLootSystem::BeforeEvent& ev) {
    auto* context = static_cast<uint64_t*>(ev.context);
    const bool collecting = ev.collecting;
    guarded([&] { begin_pass(context, collecting); });
}
void on_system_after(gf::items::areaLootSystem::AfterEvent&) { end_pass(); }

using SearchFn = void (*)(void* world, void* list, void* index, const void* box, uint32_t type, uint8_t flag);
std::atomic<SearchFn> g_search{nullptr};
void search_wrapper(void* world, void* list, void* index, const void* box, uint32_t type, uint8_t flag) {
    g_search.load(std::memory_order_acquire)(world, list, index, box, type, flag);
    if (t_pass.on) guarded([&] { drop_unwanted(static_cast<QueryList*>(list)); });
}

using SourceFn = void* (*)(void* program, void* source, void* reader);
std::atomic<SourceFn> g_source{nullptr};

// What the filters say about a container's stacks. `stacks` (8 of {item, count, piece}) is the caller's copy: the item ids
// they leave are cleared in it. *wanted and *left count the filled ones.
void judge_stacks(const Reader& r, const Judge& judge, uint32_t container, uint32_t player, uint32_t source, uint32_t* stacks,
                  uint32_t* wanted, uint32_t* left, bool note = true) {
    const uint32_t node = judge.needs.node ? loot_node(r, container) : 0;
    Left lefts[kStacks];
    *wanted = *left = 0;
    for (uint32_t i = 0; i < kStacks; ++i) {
        const uint32_t item = stacks[i * 3], count = stacks[i * 3 + 1], piece = stacks[i * 3 + 2];
        if (!item || !count) continue;
        Thing t;
        t.item = item;
        t.node = node;
        t.source = source;
        kind_of(item, &t.category, &t.rarity);
        if (piece && piece != 0xffffffffu && g_l.state_size) {
            if (const uint8_t* state = component(r, kHashItemState, piece, g_l.state_size); state && u32_at(state, g_l.state_item) == item) {
                t.rarity = state[g_l.state_rarity];
                if (g_l.state_level) t.level = state[g_l.state_level];
            }
        }
        uint64_t have = 0;
        if (judge.needs.have) {
            have = carried(r, player, item);
            for (uint32_t k = 0; k < i; ++k)
                if (stacks[k * 3] == item) have += stacks[k * 3 + 1];  // what this loot already takes
        }
        const auto v = judge.judge(t, have);
        if (v.take) {
            ++*wanted;
            continue;
        }
        stacks[i * 3] = 0;
        lefts[(*left)++] = {item, source, v.why, v.filter, v.rule, GetTickCount64()};
    }
    if (note) note_left(player, lefts, *left);
}

// A plant's yield: the game hands out all of it or nothing, so it is left only when the filters leave every item of it.
void judge_yield(const Reader& r, const Judge& judge, uint32_t plant, uint32_t player, uint32_t source, const KilnItemId* items,
                 uint32_t count, uint32_t* wanted, uint32_t* left) {
    for (const bool note : {false, true}) {
        *wanted = *left = 0;
        for (uint32_t at = 0; at < count; at += kStacks) {
            uint32_t stacks[kStacks * 3] = {}, some = 0, none = 0;
            for (uint32_t i = 0; i < kStacks && at + i < count; ++i) stacks[i * 3] = items[at + i], stacks[i * 3 + 1] = 1;
            judge_stacks(r, judge, plant, player, source, stacks, &some, &none, note);
            *wanted += some;
            *left += none;
        }
        if (*wanted) return;  // taken whole: nothing was left
    }
}

// A marked container's stacks, copied with the unwanted item ids cleared; the game then leaves those in the container.
const uint32_t* wanted_only(void* program, const void* record, const uint32_t* inventory) {
    Mark marks[kMaxMarks];
    size_t marked = 0;
    std::shared_ptr<const Filters> filters;
    {
        std::lock_guard<std::mutex> lock(g_lock);
        const ULONGLONG now = GetTickCount64();
        for (const Mark& m : g_marks)
            if (now < m.until) marks[marked++] = m;
        if (!marked) {
            g_marks.clear();
            g_marked.store(false, std::memory_order_release);
            return inventory;
        }
        filters = g_filters;
    }
    const Mark* mark = nullptr;
    for (size_t i = 0; i < marked && !mark; ++i) {
        const auto r = gf::world::entityRecord::call(g_owner, program, marks[i].container);
        if (r.ok() && r.value == record) mark = &marks[i];
    }
    if (!mark) return inventory;
    const Judge judge = filters->for_player(mark->player);
    if (judge.empty()) return inventory;
    const Reader r = reader_of(program);
    // Another player the game has let in since (two at one corpse) takes it by their own rules, not the marked player's.
    const uint8_t* offer = component(r, kHashOffer, mark->container, static_cast<uint64_t>(g_guest_at) + 4);
    if (offer && u32_at(offer, static_cast<uint32_t>(g_guest_at)) != mark->player) return inventory;
    static thread_local uint32_t copy[kStacks * 3];
    std::memcpy(copy, inventory, sizeof copy);
    uint32_t wanted = 0, left = 0;
    judge_stacks(r, judge, mark->container, mark->player, mark->source, copy, &wanted, &left);
    return copy;
}

void* source_wrapper(void* program, void* source, void* reader) {
    void* inventory = g_source.load(std::memory_order_acquire)(program, source, reader);
    if (!inventory || !g_marked.load(std::memory_order_acquire)) return inventory;
    const uint32_t* out = static_cast<const uint32_t*>(inventory);
    guarded([&] { out = wanted_only(program, source, out); });
    return const_cast<uint32_t*>(out);
}

kiln::MidHook2 g_box_hook, g_radius_hook, g_pull_hook;
void box_body(KilnRegisters& r) { at_box(r); }
void radius_body(KilnRegisters& r) {
    const float game = at_radius(r);
    if (game > 0.5f && game < 200.0f) g_game_radius.store(game, std::memory_order_relaxed);
}
void pull_body(KilnRegisters& r) { at_pull(r); }

std::mutex g_install_lock;
std::atomic<uint32_t> g_installed{0};  // KILN_LOOT_CAN_* whose hooks are in

bool site(const char* name, uintptr_t* out) {
    *out = 0;
    return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out;
}

bool install_system() {
    static bool done = false, ok = false;
    if (done) return ok;
    done = true;
    auto before = gf::items::areaLootSystem::before(g_owner, &on_system_before, 0, 0, "items/LootPass");
    auto after = before.ok() ? gf::items::areaLootSystem::after(g_owner, &on_system_after, 0, 0, "items/LootPass")
                             : gf::Subscription{};
    if (!before.ok() || !after.ok()) return ok = false;
    before.detach();
    after.detach();
    return ok = true;
}

template <typename Fn>
bool wrap(KilnResult (*install)(KilnOwner, const KilnHookOrder*, void*, void**, KilnHandle*, const KilnGateFunctionsApi*),
          const char* label, void* fn, std::atomic<Fn>& original) {
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = KilnStr{label, std::strlen(label)};
    static_assert(sizeof(std::atomic<Fn>) == sizeof(void*));
    KilnHandle link = 0;
    return install(g_owner, &order, fn, reinterpret_cast<void**>(&original), &link, gf::bound()) == KILN_OK;
}

// Puts in the hooks `want` (KILN_LOOT_CAN_* bits) needs; returns the bits that are in. Under g_install_lock.
uint32_t install_locked(uint32_t want) {
    uint32_t in = g_installed.load();
    want &= g_can & ~in;
    if (!want) return in;
    if (!install_system()) return in;
    if ((want & KILN_LOOT_CAN_KNOWLEDGE) != 0) in |= KILN_LOOT_CAN_KNOWLEDGE;
    if ((want & KILN_LOOT_CAN_FILTER_GROUND) != 0 &&
        wrap(&gf::items::areaLootSystem::call_lootSearch::wrap, "items/LootSearch", reinterpret_cast<void*>(&search_wrapper), g_search))
        in |= KILN_LOOT_CAN_FILTER_GROUND;
    if ((want & KILN_LOOT_CAN_FILTER_CONTAINERS) != 0 &&
        wrap(&gf::items::lootAction::call_sourceInventory::wrap, "items/LootContainer", reinterpret_cast<void*>(&source_wrapper),
             g_source))
        in |= KILN_LOOT_CAN_FILTER_CONTAINERS;
    uintptr_t box = 0, radius = 0, pull = 0;
    if ((want & KILN_LOOT_CAN_REACH) != 0 && site("items/AreaLootBoxSite", &box) && site("items/AreaLootRadiusSite", &radius) &&
        g_box_hook.install_checked(g_api, g_owner, box, &box_body, "items/LootReachBox") &&
        g_radius_hook.install_checked(g_api, g_owner, radius, &radius_body, "items/LootReachRadius"))
        in |= KILN_LOOT_CAN_REACH;
    if ((want & KILN_LOOT_CAN_INSTANT) != 0 && site("items/AreaLootPullSite", &pull) &&
        g_pull_hook.install_checked(g_api, g_owner, pull, &pull_body, "items/LootInstant"))
        in |= KILN_LOOT_CAN_INSTANT;
    g_installed.store(in);
    return in;
}

bool need(uint32_t bits) {
    std::lock_guard<std::mutex> lock(g_install_lock);
    return (install_locked(bits) & bits) == bits;
}

bool feature(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }
bool constant(const char* name, int64_t* out) {
    return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out > 0;
}

bool resolve_layout() {
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return false;
    namespace ge = kiln::game_enum;
    uint64_t at = 0;
    uint32_t size = 0;
    uint64_t data = 0;
    std::string_view type = "keen::ecs::PickupItem";
    if (ge::field(t, "keen::ecs::DynamicRuntimePickupItem", "data", &data, &size)) {
        g_l.runtime = true;
        type = "keen::ecs::PickupItemData";
    }
    auto pick = [&](const char* name, uint32_t width, uint32_t* out) {
        if (!ge::field(t, type, name, &at, &size) || size != width) return false;
        *out = static_cast<uint32_t>(data + at);
        return true;
    };
    // PickupItemData's (older builds: PickupItem's) itemId and pickupAmount
    if (!pick("itemId", 4, &g_l.item) || !pick("pickupAmount", 2, &g_l.amount)) return false;
    if (!pick("level", 1, &g_l.level) || !pick("rarity", 1, &g_l.rarity)) g_l.level = g_l.rarity = 0;
    // kiln-game-value: not a game value: the size of a u32 the type data is checked against
    if (ge::field(t, "keen::ecs::ItemState", "itemId", &at, &size) && size == 4) {
        g_l.state_item = static_cast<uint32_t>(at);
        if (ge::field(t, "keen::ecs::ItemState", "itemRarityUi", &at, &size) && size == 1) {
            g_l.state_rarity = static_cast<uint32_t>(at);
            g_l.state_size = std::max(g_l.state_item + 4, g_l.state_rarity + 1);
            if (ge::field(t, "keen::ecs::ItemState", "itemLevelUi", &at, &size) && size == 1 && at) {
                g_l.state_level = static_cast<uint32_t>(at);
                g_l.state_size = std::max(g_l.state_size, g_l.state_level + 1);
            }
        }
    }
    uint64_t settings = 0, flags = 0;
    uint32_t settings_size = 0, flags_size = 0;
    const int64_t bit = ge::value(t, "keen::ecs::PlayerSettingFlags", "AutoCollectLooseLoot");
    const int64_t key = ge::value(t, "keen::ecs::PlayerInputType", "AreaLoot");
    int64_t input_at = 0;
    if (key >= 0 && key < 64 && feature("items.loot.key") && gf::players::buttonHeld::is_resolved() &&
        constant("items/loot.ctx_input", &input_at) && input_at % sizeof(uint64_t) == 0 && input_at < 0x4000) {
        g_l.input_at = input_at;
        g_l.area_loot = static_cast<uint8_t>(key);
    }
    if (ge::field(t, "keen::ecs::PlayerInput", "fromClientSettings", &settings, &settings_size) &&
        // kiln-game-value: not a game value: the size of the u16 flags the type data is checked against
        ge::field(t, "keen::ecs::PlayerClientSettings", "flags", &flags, &flags_size) && flags_size == 2 && bit >= 0 && bit < 16) {
        g_l.input_flags = static_cast<uint32_t>(settings + flags);
        g_l.input_size = g_l.input_flags + 2;
        g_l.collect_bit = static_cast<int>(bit);
    }
    return true;
}

}  // namespace

void resolve(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound()) gf::bind_from(api);
}

namespace {
// What this build can do. kiln.types fills some time into the process, so it is worked out on the first question.
uint32_t can() {
    static std::once_flag once;
    static bool ready = false;
    std::lock_guard<std::mutex> lock(g_install_lock);
    if (ready) return g_can;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t || !t->type_count || !t->type_count()) return 0;
    ready = true;
    uint32_t bits = 0;
    if (gf::items::areaLootSystem::is_resolved() && gf::world::currentEntityId::is_resolved()) {
        if (feature("items.loot.reach")) bits |= KILN_LOOT_CAN_REACH;
        if (feature("items.loot.instant")) bits |= KILN_LOOT_CAN_INSTANT;
        const bool world = gf::items::jobStorage::is_resolved() && gf::world::getComponent::is_resolved() && E.world_storage;
        if (feature("items.loot.filter") && world && resolve_layout()) {
            if (!g_l.runtime || gf::world::getTemplateComponent::is_resolved()) bits |= KILN_LOOT_CAN_FILTER_GROUND;
            if (gf::world::entityRecord::is_resolved() && constant("taming/InteractionOfferRuntime.lastAcceptGuest", &g_guest_at))
                bits |= KILN_LOOT_CAN_FILTER_CONTAINERS;
        }
        if (feature("items.loot.knowledge") && world && gf::world::knowledgeOps::is_resolved() &&
            constant("items/loot.ctx_knowledge", &g_knowledge_at))
            bits |= KILN_LOOT_CAN_KNOWLEDGE;
    }
    g_can = bits;
    items_log(KILN_LOG_INFO, "items loot: can%s%s%s%s%s", bits & KILN_LOOT_CAN_REACH ? " reach" : "",
              bits & KILN_LOOT_CAN_INSTANT ? " instant" : "", bits & KILN_LOOT_CAN_FILTER_GROUND ? " filter-ground" : "",
              bits & KILN_LOOT_CAN_FILTER_CONTAINERS ? " filter-containers" : "", bits & KILN_LOOT_CAN_KNOWLEDGE ? " knowledge" : "");
    return g_can;
}

void filters_changed_locked(std::shared_ptr<const Filters> next) {
    g_filters = std::move(next);
    relist_locked();
}
}  // namespace

uint32_t KILN_CALL t_status() { return g_api ? can() : 0; }

KilnResult KILN_CALL t_filter_add(KilnOwner owner, KilnEntity player, const KilnLootRule* rules, uint32_t count,
                                  uint64_t* handle) {
    if (!rules || !count || count > KILN_LOOT_MAX_ITEMS || !handle || player > kMaxPlayers) return KILN_ERR_INVALID_ARGUMENT;
    *handle = 0;
    Filter f;
    f.owner = owner;
    f.player = player;
    size_t listed_ids = 0;
    for (uint32_t i = 0; i < count; ++i) {
        const KilnLootRule& in = rules[i];
        if (in.size != sizeof(KilnLootRule) || (in.sources & ~kAllSources) || in.counted > KILN_LOOT_COUNTED_NEVER ||
            (in.item_count && !in.items) || (in.node_count && !in.nodes) || (in.except_count && !in.except))
            return KILN_ERR_INVALID_ARGUMENT;
        listed_ids += size_t(in.item_count) + in.node_count + in.except_count;
        if (listed_ids > KILN_LOOT_MAX_ITEMS) return KILN_ERR_INVALID_ARGUMENT;
        Rule r;
        r.sources = in.sources;
        r.categories = in.categories;
        r.rarities = in.rarities;
        r.counted = in.counted;
        r.take_up_to = in.take_up_to;
        r.below_level = in.below_level;
        r.items.assign(in.items, in.items + in.item_count);
        r.nodes.assign(in.nodes, in.nodes + in.node_count);
        r.except.assign(in.except, in.except + in.except_count);
        std::sort(r.items.begin(), r.items.end());
        std::sort(r.nodes.begin(), r.nodes.end());
        std::sort(r.except.begin(), r.except.end());
        f.rules.push_back(std::move(r));
    }
    const uint32_t bits = can() & (KILN_LOOT_CAN_FILTER_GROUND | KILN_LOOT_CAN_FILTER_CONTAINERS);
    if (!bits || !need(bits)) return KILN_ERR_UNAVAILABLE;
    std::lock_guard<std::mutex> lock(g_lock);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (g_filters->all.size() >= KILN_LOOT_MAX_FILTERS) return KILN_ERR_UNAVAILABLE;
    auto next = std::make_shared<Filters>(*g_filters);
    f.handle = g_next_handle++;
    *handle = f.handle;
    next->all.push_back(std::move(f));
    filters_changed_locked(std::move(next));
    return KILN_OK;
}

KilnResult KILN_CALL t_filter_end(KilnOwner owner, uint64_t handle) {
    std::lock_guard<std::mutex> lock(g_lock);
    auto next = std::make_shared<Filters>(*g_filters);
    const auto it = std::find_if(next->all.begin(), next->all.end(),
                                 [&](const Filter& f) { return f.handle == handle && f.owner == owner; });
    if (it == next->all.end()) return KILN_ERR_NOT_FOUND;
    next->all.erase(it);
    filters_changed_locked(std::move(next));
    return KILN_OK;
}

KilnResult KILN_CALL t_player_set(KilnOwner owner, KilnEntity player, const KilnLootPlayer* settings) {
    if (!player || player > kMaxPlayers || (settings && settings->size != sizeof(KilnLootPlayer)))
        return KILN_ERR_INVALID_ARGUMENT;
    PlayerSettings s;
    s.owner = owner;
    if (settings) {
        for (int i = 0; i < 4; ++i) {
            const float r = settings->reach[i];
            if (!(r >= 0.0f && r <= FLT_MAX)) return KILN_ERR_INVALID_ARGUMENT;  // no number, or no end
            s.reach[i] = r;
        }
        s.instant = settings->instant != 0;
    }
    const uint32_t bits = (s.reach[0] > 0 ? KILN_LOOT_CAN_REACH : 0u) | (s.instant ? KILN_LOOT_CAN_INSTANT : 0u);
    if (bits && ((can() & bits) != bits || !need(bits))) return KILN_ERR_UNAVAILABLE;
    std::lock_guard<std::mutex> lock(g_lock);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const bool empty = !s.instant && s.reach[0] == 0 && s.reach[1] == 0 && s.reach[2] == 0 && s.reach[3] == 0;
    if (empty) g_players.erase(player);
    else g_players[player] = s;
    relist_locked();
    return KILN_OK;
}

uint32_t KILN_CALL t_left(KilnEntity player, KilnLootLeft* rows, uint32_t capacity) {
    if (!rows || !capacity) return 0;
    std::lock_guard<std::mutex> lock(g_lock);
    const auto it = g_left.find(player);
    if (it == g_left.end()) return 0;
    const auto& e = it->second.entries;
    const uint32_t n = static_cast<uint32_t>(std::min<size_t>(e.size(), capacity));
    for (uint32_t i = 0; i < n; ++i) {
        const Left& l = e[e.size() - n + i];
        rows[i] = {l.item, l.source, static_cast<uint32_t>(l.why), l.rule, l.filter, l.step};
    }
    return n;
}

namespace {
// Reads the container on the tick thread, where the world is at rest. False: it could not be read.
bool judge_now(const Judge& judge, uint32_t container, uint32_t player, uint32_t source, uint32_t* wanted, uint32_t* left) {
    bool read = false;
    guarded([&] {
        const Reader r{nullptr, g_api->world(KILN_WORLD_SERVER)};
        const uint8_t* inventory = component(r, kHashInventory, container, kStacks * 12);
        if (!inventory) return;
        uint32_t stacks[kStacks * 3];
        std::memcpy(stacks, inventory, sizeof stacks);
        judge_stacks(r, judge, container, player, source, stacks, wanted, left);
        read = true;
    });
    return read;
}
}  // namespace

KilnResult KILN_CALL t_judge_container(KilnOwner owner, KilnEntity container, KilnEntity player, uint32_t source, uint32_t take,
                                       const KilnItemId* yield, uint32_t yield_count, uint32_t* wanted, uint32_t* left) {
    if (!container || !player || player > kMaxPlayers || (source != kCorpse && source != kChest && source != kPlant) || !wanted ||
        !left || (yield_count && !yield) || yield_count > KILN_LOOT_MAX_ITEMS)
        return KILN_ERR_INVALID_ARGUMENT;
    *wanted = *left = 0;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    std::shared_ptr<const Filters> filters;
    {
        std::lock_guard<std::mutex> lock(g_lock);
        filters = g_filters;
    }
    const Judge judge = filters->for_player(player);
    if (yield_count) {
        guarded([&] {
            judge_yield(Reader{nullptr, g_api->world(KILN_WORLD_SERVER)}, judge, container, player, source, yield, yield_count, wanted, left);
        });
        return KILN_OK;
    }
    if (!judge_now(judge, container, player, source, wanted, left)) return KILN_ERR_NOT_FOUND;
    if (*left && !(g_installed.load() & KILN_LOOT_CAN_FILTER_CONTAINERS)) *wanted = 0;  // it could only be taken whole
    if (!take || !*wanted || judge.empty()) return KILN_OK;
    std::lock_guard<std::mutex> lock(g_lock);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const ULONGLONG now = GetTickCount64();
    std::erase_if(g_marks, [&](const Mark& m) { return now >= m.until || m.container == container; });
    if (g_marks.size() >= kMaxMarks) g_marks.erase(g_marks.begin());
    g_marks.push_back({owner, container, player, source, now + kMarkMs});
    g_marked.store(true, std::memory_order_release);
    return KILN_OK;
}

KilnResult KILN_CALL t_knowledge_ask(KilnOwner owner, KilnEntity player, KilnEntity entity, uint64_t* ticket) {
    if (!player || player > kMaxPlayers || !entity || !ticket) return KILN_ERR_INVALID_ARGUMENT;
    *ticket = 0;
    if (!(can() & KILN_LOOT_CAN_KNOWLEDGE) || !need(KILN_LOOT_CAN_KNOWLEDGE)) return KILN_ERR_UNAVAILABLE;
    std::lock_guard<std::mutex> lock(g_lock);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const ULONGLONG now = GetTickCount64();
    std::erase_if(g_asks, [&](const Ask& a) { return now - a.when > kAskMs; });
    if (g_asks.size() >= kMaxAsks) return KILN_ERR_UNAVAILABLE;
    Ask a;
    a.ticket = g_next_ticket++;
    a.owner = owner;
    a.player = player;
    a.entity = entity;
    a.when = now;
    *ticket = a.ticket;
    g_asks.push_back(std::move(a));
    relist_locked();
    return KILN_OK;
}

KilnResult KILN_CALL t_knowledge_take(uint64_t ticket, KilnLootKnowledge* rows, uint32_t capacity, uint32_t* count) {
    if (!count || (capacity && !rows)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    std::lock_guard<std::mutex> lock(g_lock);
    const ULONGLONG now = GetTickCount64();
    const auto it = std::find_if(g_asks.begin(), g_asks.end(), [&](const Ask& a) { return a.ticket == ticket; });
    if (it == g_asks.end() || now - it->when > kAskMs) return KILN_ERR_NOT_FOUND;
    if (!it->done) {
        *count = KILN_LOOT_PENDING;
        return KILN_OK;
    }
    if (it->rows.size() > capacity) {
        *count = static_cast<uint32_t>(it->rows.size());
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    std::copy(it->rows.begin(), it->rows.end(), rows);
    *count = static_cast<uint32_t>(it->rows.size());
    g_asks.erase(it);
    return KILN_OK;
}

void end_owner(KilnOwner owner) {
    std::lock_guard<std::mutex> lock(g_lock);
    auto next = std::make_shared<Filters>(*g_filters);
    std::erase_if(next->all, [&](const Filter& f) { return f.owner == owner; });
    std::erase_if(g_players, [&](const auto& p) { return p.second.owner == owner; });
    std::erase_if(g_marks, [&](const Mark& m) { return m.owner == owner; });
    std::erase_if(g_asks, [&](const Ask& a) { return a.owner == owner; });
    filters_changed_locked(std::move(next));
}

void world_reset() {
    std::lock_guard<std::mutex> lock(g_lock);
    auto next = std::make_shared<Filters>(*g_filters);
    std::erase_if(next->all, [](const Filter& f) { return f.player != 0; });  // entity ids are reused
    g_players.clear();
    g_left.clear();
    g_marks.clear();
    g_asks.clear();
    g_marked.store(false);
    filters_changed_locked(std::move(next));
}

}  // namespace kitems::loot_game
