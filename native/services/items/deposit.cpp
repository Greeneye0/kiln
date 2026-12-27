// SPDX-License-Identifier: MIT
// gate: binder inventoryState (kiln.items: add one local AreaDepositEvent, move through the game's transaction)
// gate: raw-function items/DepositPassSite and items/StationUseSite are mid hooks inside the two event paths.
// Based on Greeneye0's Quick Deposit (MIT, Copyright (c) 2026 Greeneye0).
// The job copies 16 bytes of each event into areaDeposit, then
// commits on zero error and rolls back otherwise. We append only to an empty pass owned by this login.
// No game object is retained by the ticket. The live vector and iterator never leave the pass's thread.
#include "../owner_retire.h"
#include "deposit.h"
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <utility>
#include <vector>

#include "containers.h"
#include "engine.h"
#include "game_functions/items.g.h"
#include "game_functions/players.g.h"
#include "services/kiln_client.h"
#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "kiln_hook.hpp"
#include "stations.h"
#include "xfer.h"

namespace kitems { uint64_t items_next_ticket(); }
namespace kitems::deposit {
namespace {
namespace gf = kiln::gate::functions;
namespace trigger = gf::items::areaDepositTrigger;

struct Request {
    KilnOwner owner{};
    KilnEntity player{}, station{};
    uint32_t session{}, limit{};
    int32_t base{};
    uint64_t ticket{}, deadline{};
    std::atomic<bool> stopped{};
    // Protected by lock. A worker fills rows privately, publishing only on commit.
    bool claimed = false;
    uint32_t state = KILN_DEPOSIT_PENDING;
    std::vector<KilnDepositRow> rows;
};
using Job = std::shared_ptr<Request>;
std::mutex lock, install_lock;
std::map<uint64_t, Job> jobs;
std::atomic<uint64_t> queued{};
std::atomic<uint64_t> writer{};
bool installed = false;

struct List { void** data; uint64_t count, capacity; };
struct Mark { uint64_t ticket, check; };
struct Pass { void* program; List* list; uint32_t player; uint64_t ticket; };
// kiln-game-value: kept: actor event layout checked by items/DepositRecord and items/DepositCopy in sigdb.
struct alignas(16) Event {
    uint32_t type = 0xbe053f84u, offset = 4;
    uint8_t header[0x60]{};
    Mark mark{};
};
// kiln-game-value: kept: items/DepositRecord adds 0x64 to the offset of 4, items/DepositCopy copies 16 bytes.
static_assert(offsetof(Event, mark) == 0x68 && sizeof(Mark) == 16);
thread_local Pass pass{};
thread_local Event record;
thread_local void* committing{};
thread_local uint64_t commit_ticket{};
using Collect = void (*)(void*, void*, void*, bool, void*);
using Prop = void* (*)(void*, uint32_t);
std::atomic<Collect> collect_next{};
std::atomic<Prop> prop_next{};
kiln::MidHook2 site;
uint64_t player_bit(uint32_t player) { return uint64_t{1} << (player % 64); }
bool waiting() { return queued.load(std::memory_order_acquire) != 0; }
void relist() { // lock held. A collision costs a lookup, never a claim for another player.
    uint64_t players = 0;
    for (const auto& [ticket, job] : jobs)
        if (!job->claimed && !job->stopped && !job->state) players |= player_bit(job->player);
    queued.store(players, std::memory_order_release);
}
void release(uint64_t ticket) { writer.compare_exchange_strong(ticket, 0); }

constexpr uint32_t hash_of(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}
bool station_offer(uintptr_t world, KilnEntity station) {
    // kiln-game-value: kept: interaction sequence shared by the small and large Quick Stack Stations.
    constexpr uint32_t deposit_sequence = 2217063924u;
    namespace ge = kiln::game_enum;
    const auto* types = ge::types(items_api());
    constexpr auto name = "keen::ecs::InteractionOfferRuntime";
    uint64_t at = 0, over = 0;
    uint32_t size = 0;
    if (!world || !station || !types || !ge::field(types, name, "defaultSequence", &at, &size) || size != 4 ||
        !ge::field(types, name, "overrideSequence", &over, &size) || size != 4) return false;
    PtrSize data{};
    if (!gf::world::getComponent::call(items_owner(), &data, reinterpret_cast<void*>(world), hash_of(name), station).ok() ||
        !data.ptr || data.size < std::max(at, over) + 4) return false;
    __try {
        auto* bytes = static_cast<uint8_t*>(data.ptr);
        uint32_t seq, replacement;
        std::memcpy(&seq, bytes + at, 4);
        std::memcpy(&replacement, bytes + over, 4);
        return seq == deposit_sequence && !replacement;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool who(void* program, uint32_t* player, bool queued_only = false) {
    __try {
        if (!program || !E.world_storage) return false;
        alignas(16) uint32_t id[16]{};
        if (!gf::world::currentEntityId::call(items_owner(), program, id).ok() || !id[0]) return false;
        if (queued_only && !(queued.load(std::memory_order_acquire) & player_bit(id[0]))) return false;
        auto* job = *static_cast<void**>(program);
        if (!job) return false;
        const auto storage = gf::items::jobStorage::call(items_owner(), job);
        const auto world = items_api()->server_world();
        if (!world || !storage.ok() || reinterpret_cast<uintptr_t>(storage.value) != world + E.world_storage) return false;
        *player = id[0];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

void capture(KilnRegisters& r) {
    pass = {};
    if (!waiting()) return;
    pass.program = reinterpret_cast<void*>(r.r15);
    pass.list = reinterpret_cast<List*>(r.rcx);
}
bool append(List* list, uint64_t ticket) {
    __try {
        if (!list || !list->data || list->count || list->capacity != 16) return false;
        record.mark = {ticket, ~ticket};
        list->data[0] = &record;
        list->count = 1;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
void collect(void* out, void* view, void* type, bool flag, void* ctx) {
    const auto captured = std::exchange(pass, {});
    collect_next.load()(out, view, type, flag, ctx);
    if (!captured.program || captured.list != out || !waiting() || writer.load()) return;
    uint32_t player = 0;
    if (!who(captured.program, &player, true)) return;
    std::lock_guard guard(lock);
    for (auto& [ticket, j] : jobs) {
        if (j->player != player || j->claimed || j->state || j->stopped || GetTickCount64() >= j->deadline) continue;
        if (!deposit_access(player, j->session) || !append(captured.list, ticket)) return;
        j->claimed = true;
        relist();
        pass = {captured.program, nullptr, player, ticket};
        return;
    }
}
void* prop(void* program, uint32_t entity) {
    const auto next = prop_next.load();
    void* existing = next(program, entity);
    if (existing || !pass.ticket || pass.program != program) return existing;
    uint32_t player = 0;
    return who(program, &player) && player == pass.player ? next(program, player) : nullptr;
}

// Compare both inventories in both directions. Equal total counts alone could hide a swapped piece of gear.
using Key = std::pair<uint32_t, uint32_t>;
using Counts = std::map<Key, uint64_t>;
bool read(const Access& a, uint32_t entity, Counts& counts, Counts* bags = nullptr,
          std::map<uint32_t, uint64_t>* locked = nullptr) {
    PageSet pages;
    bool init = false;
    if (!read_pages(a, entity, &pages, &init) || !init) return false;
    PlayerGuard g;
    if (bags) player_guard(a, entity, &g);
    for (uint32_t i = 0; i < pages.n; ++i) {
        const auto& p = pages.p[i];
        const bool bag = bags && pages.cat[i] == kLinkGeneric && p.entity != g.actionbar[0] && p.entity != g.actionbar[1];
        for (const auto& s : p.s) {
            if (is_empty(s)) continue;
            const Key key{s.item, pide_of(s)};
            counts[key] += s.count;
            if (bag) (*bags)[key] += s.count;
            if (bag && locked && xfer_slot_protected(entity, s.item, s.slot)) (*locked)[s.item] += s.count;
        }
    }
    return true;
}

bool transfer(void* tx, KilnEntity chest, KilnEntity player, bool& canceled) {
    Result12 result[3]{};
    xfer_mod_begin(false, false, true);  // the player's own deposit: containers' item filters count
    const auto r = gf::items::quickStack::call(items_owner(), result, tx, chest, player, nullptr);
    canceled = xfer_mod_end();
    return r.ok() && r.value == result && !result->error;
}

bool run(Request& j, void* tx, std::vector<KilnDepositRow>& rows) {
    Access a;
    if (!access_from_tx(tx, &a) || a.ctx != pass.program || j.stopped) return false;
    uint32_t session = 0;
    std::vector<uint32_t> chests;
    int32_t base = j.base;
    if ((j.station && !station_offer(items_api()->server_world(), j.station)) ||
        !deposit_base(j.player, j.station, &base, &session, &chests) || session != j.session || base != j.base) return false;
    if (j.limit && chests.size() > j.limit) chests.resize(j.limit);
    Counts source, bag;
    if (!read(a, j.player, source, &bag)) return false;
    std::set<uint32_t> matches, denied;
    std::map<uint32_t, Counts> used;
    for (const auto chest : chests) {
        if (j.stopped || !deposit_access(j.player, j.session)) return false;
        Counts before;
        if (chest == j.player || !deposit_accepts(j.player, chest) || !read(a, chest, before)) continue;
        for (const auto& [key, count] : before) matches.insert(key.first);
        bool canceled = false;
        if (!transfer(tx, chest, j.player, canceled)) return false;
        Counts after, left, remaining;
        if (!read(a, j.player, left, &remaining) || !read(a, chest, after) || !deposit_accepts(j.player, chest)) return false;
        for (const auto& [key, count] : before)  // a rule kept them, or the container does not take them (containers.cpp)
            if (canceled || containers::refuses(a, chest, key.first)) denied.insert(key.first);
        std::map<uint32_t, uint64_t> moved;
        for (const auto& [key, n] : source) {
            const uint64_t amount = n - left[key];
            if (left[key] > n || amount > bag[key] || remaining[key] != bag[key] - amount) return false;
            if (amount) {
                before[key] += amount;
                moved[key.first] += amount;
            }
        }
        for (const auto& [key, n] : left) if (n && !source.count(key)) return false;
        if (before != after) return false;
        if (!moved.empty()) used[chest] = std::move(after);
        for (const auto& [item, count] : moved) rows.push_back({item, chest, count, KILN_DEPOSIT_MOVED, 0});
        source.swap(left);
        bag.swap(remaining);
    }
    std::map<uint32_t, uint64_t> stayed, locked;
    Counts verify, final_bag;
    if (!read(a, j.player, verify, &final_bag, &locked)) return false;
    std::erase_if(source, [](const auto& entry) { return !entry.second; });
    if (source != verify) return false;
    for (const auto& [key, n] : bag) if (n) stayed[key.first] += n;
    for (const auto& [item, n] : stayed) {
        const auto keep = std::min(n, std::max<uint64_t>(locked[item], xfer_kept_amount(j.player, item, KILN_TRANSFER_QUICK_STACK)));
        if (keep) rows.push_back({item, 0, keep, KILN_DEPOSIT_KEPT, 0});
        const uint32_t reason = !matches.count(item) ? KILN_DEPOSIT_NO_MATCH :
                                denied.count(item) ? KILN_DEPOSIT_PROTECTED : KILN_DEPOSIT_NO_ROOM;
        if (n > keep) rows.push_back({item, 0, n - keep, reason, 0});
    }
    for (const auto& [chest, expected] : used) {
        Counts actual;
        if (!deposit_accepts(j.player, chest) || !read(a, chest, actual) || actual != expected) return false;
    }
    return !j.stopped && deposit_access(j.player, j.session);
}

bool marked(const void* payload) {
    if (!pass.ticket || !payload) return false;
    __try {
        Mark mark;
        std::memcpy(&mark, payload, sizeof mark);
        return mark.ticket == pass.ticket && mark.check == ~pass.ticket;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

void on_area(gf::items::areaDeposit::OverrideEvent& ev) {
    if (!marked(ev.payload)) {
        ev.call_original();
        return;
    }
    auto* result = static_cast<Result12*>(ev.resultOut);
    *result = {};
    result->error = 1;  // rollback unless the entire pass below succeeds
    ev.set_result(result);
    const auto ticket = std::exchange(pass.ticket, 0);
    Job j;
    {
        std::lock_guard guard(lock);
        auto i = jobs.find(ticket);
        if (i == jobs.end()) return;
        j = i->second;
        uint64_t idle = 0;
        if (ev.player != j->player || ev.player != pass.player || !writer.compare_exchange_strong(idle, ticket)) {
            j->state = KILN_DEPOSIT_NOT_RUN;
            return;
        }
    }
    committing = ev.context;
    commit_ticket = ticket;
    std::vector<KilnDepositRow> rows;
    bool ok = false;
    try {
        ok = run(*j, ev.context, rows);
    } catch (...) { ok = false; }
    pass = {};
    std::lock_guard guard(lock);
    if (!ok || j->stopped) return;  // keep the writer until the game's rollback has finished
    j->rows = std::move(rows);
    result->error = 0;
}
void committed(void* tx, bool success) {
    if (!commit_ticket || committing != tx) return;
    const auto ticket = std::exchange(commit_ticket, 0);
    committing = nullptr;
    std::lock_guard guard(lock);
    if (auto i = jobs.find(ticket); i != jobs.end()) {
        auto& j = *i->second;
        if (!success) j.rows.clear();
        j.state = success ? KILN_DEPOSIT_DONE : KILN_DEPOSIT_REFUSED;
    }
    release(ticket);
}
void after_commit(gf::items::inventoryCommit::AfterEvent& ev) {
    committed(ev.tx, !ev.cancelled() && !ev.unwinding());
}
void after_rollback(gf::items::inventoryRollback::AfterEvent& ev) { committed(ev.tx, false); }

template<class Site, class Fn>
bool wrap(const char* name, Fn fn, std::atomic<Fn>& next) {
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = KilnStr{name, std::strlen(name)};
    KilnHandle handle = 0;
    static_assert(sizeof(next) == sizeof(void*));
    return Site::wrap(items_owner(), &order, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&next), &handle) == KILN_OK;
}

bool install() {
    std::lock_guard guard(install_lock);
    static bool tried = false;
    if (installed || tried) return installed;
    tried = true;
    const auto* api = items_api();
    uintptr_t at = 0;
    constexpr char name[] = "items/DepositPassSite";
    if (!E.tx_layout_ok || !E.world_storage || api->symbol({name, sizeof name - 1}, &at) != KILN_OK || !at ||
        !gf::items::quickStack::is_resolved() || !gf::world::currentEntityId::is_resolved() ||
        !gf::items::jobStorage::is_resolved()) return false;
    auto area = gf::items::areaDeposit::override_fn(items_owner(), &on_area, 0, 0, "items/WholeBase");
    auto commit = gf::items::inventoryCommit::after(items_owner(), &after_commit, 0, 0, "items/DepositReceipt");
    auto rollback = gf::items::inventoryRollback::after(items_owner(), &after_rollback, 0, 0, "items/DepositRollback");
    if (!area.ok() || !commit.ok() || !rollback.ok() || !site.install_checked(api, items_owner(), at, &capture, "items/DepositPass") ||
        !wrap<trigger::call_stationProp>("items/DepositStation", &prop, prop_next) ||
        !wrap<trigger::call_depositEvents>("items/DepositEvents", &collect, collect_next)) return false;
    area.detach();
    commit.detach();
    rollback.detach();
    return installed = true;
}

KilnResult prepare_target(uint32_t player, int32_t& index, uint32_t station, uint32_t& session, std::vector<uint32_t>& chests) {
    if (!items_api()->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!player || (station ? index != -1 : index < 0)) return KILN_ERR_INVALID_ARGUMENT;
    if (!items_api()->feature({"items.deposit", 13})) return KILN_ERR_UNAVAILABLE;
    if ((station && !station_offer(items_api()->server_world(), station)) ||
        !deposit_base(player, station, &index, &session, &chests)) return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

void cancel(Request& j) {
    j.stopped = true;
}
}  // namespace

KilnResult KILN_CALL targets(uint32_t player, int32_t index, uint32_t station, uint32_t* out, uint32_t cap, uint32_t* n) {
    if (!n || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *n = 0;
    std::vector<uint32_t> chests;
    uint32_t session = 0;
    const auto rc = prepare_target(player, index, station, session, chests);
    if (rc != KILN_OK) return rc;
    *n = static_cast<uint32_t>(chests.size());
    if (*n > cap) return KILN_ERR_BUFFER_TOO_SMALL;
    if (*n) std::copy(chests.begin(), chests.end(), out);
    return KILN_OK;
}
KilnResult KILN_CALL area(KilnOwner owner, uint32_t player, int32_t index, uint32_t station, uint32_t limit, uint64_t* ticket) {
    if (!ticket) return KILN_ERR_INVALID_ARGUMENT;
    *ticket = 0;
    std::vector<uint32_t> chests;
    auto j = std::make_shared<Request>();
    const auto rc = prepare_target(player, index, station, j->session, chests);
    if (rc != KILN_OK) return rc;
    if (!install()) return KILN_ERR_UNAVAILABLE;
    j->player = player;
    j->owner = owner;
    j->base = index;
    j->station = station;
    j->limit = limit;
    const auto now = GetTickCount64();
    j->deadline = now + 5000;
    std::lock_guard guard(lock);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    std::erase_if(jobs, [now](const auto& entry) {
        if (now < entry.second->deadline + 5000 || writer.load() == entry.first) return false;
        cancel(*entry.second);
        return true;
    });
    if (jobs.size() >= 64) return KILN_ERR_UNAVAILABLE;
    for (const auto& [id, other] : jobs)
        if (!other->state && other->player == player) return KILN_ERR_UNAVAILABLE;
    *ticket = j->ticket = items_next_ticket();
    jobs[*ticket] = j;
    relist();
    return KILN_OK;
}

KilnResult KILN_CALL take(uint64_t ticket, uint32_t* state, KilnDepositRow* rows, uint32_t capacity, uint32_t* count) {
    if (!items_api()->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!state || !count || (capacity && !rows)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard guard(lock);
    const auto i = jobs.find(ticket);
    if (i == jobs.end()) return KILN_ERR_NOT_FOUND;
    auto& j = *i->second;
    // Expire a request waiting for a pass. Only commit or rollback can answer for an active transaction.
    if (!j.state && writer.load() != ticket && GetTickCount64() >= j.deadline) {
        cancel(j);
        relist();
        j.state = KILN_DEPOSIT_NOT_RUN;
        j.rows.clear();
    }
    *state = j.state;
    *count = 0;
    if (!j.state) return KILN_OK;
    *count = static_cast<uint32_t>(j.rows.size());
    if (capacity < *count) return KILN_ERR_BUFFER_TOO_SMALL;
    if (*count) std::copy(j.rows.begin(), j.rows.end(), rows);
    jobs.erase(i);
    return KILN_OK;
}
bool cancel_ticket(uint64_t ticket) {
    std::lock_guard guard(lock);
    auto it = jobs.find(ticket);
    if (it == jobs.end() || it->second->state) return false;
    cancel(*it->second);
    jobs.erase(it);
    relist();
    return true;
}
void end_owner(KilnOwner owner) {
    std::lock_guard guard(lock);
    std::erase_if(jobs, [owner](const auto& entry) {
        if (entry.second->owner != owner) return false;
        cancel(*entry.second);
        return true;
    });
    relist();
}
void world_reset() {
    std::lock_guard guard(lock);
    for (auto& [id, j] : jobs) cancel(*j);
    jobs.clear();
    relist();
    writer.store(0);
}

// The client allocates its interaction event twice. The target is live in edi before the named
// useEvent call, while r13 is the program. Only a paired allocation for the local player can be stopped.
namespace {
using StationEmit = void* (*)(void*, uint32_t, uint32_t, uint16_t);
std::atomic<StationEmit> emit_next{};
std::atomic<KilnStationUseFn> station_listener{};
kiln::MidHook2 station_site;
bool station_installed = false;
const KilnClientApi* client_service = nullptr;
const KilnWorldApi* world_service = nullptr;
struct Interaction {
    void* program;
    void* queue;
    uint32_t station;
};
thread_local Interaction interaction{};
struct VerdictCache {
    uint32_t generation, player, station;
    uint64_t step;
    bool cancel;
};
std::mutex use_lock;
VerdictCache last_use{};

void capture_use(KilnRegisters& regs) {
    interaction = {};
    if (!station_listener.load()) return;
    interaction = {reinterpret_cast<void*>(regs.r13), reinterpret_cast<void*>(regs.rax), static_cast<uint32_t>(regs.rdi)};
}

bool local_interaction(void* program, uint32_t player, uintptr_t world) {
    __try {
        if (!program || !E.world_storage) return false;
        void* job = *static_cast<void**>(program);
        if (!job) return false;
        const auto storage = gf::items::jobStorage::call(items_owner(), job);
        if (!storage.ok() || !storage.value) return false;
        const auto source = reinterpret_cast<uintptr_t>(storage.value) - E.world_storage;
        if (source != world && (!source || source != items_api()->world(KILN_WORLD_PREDICTION))) return false;
        alignas(16) uint32_t who[16]{};
        return gf::world::currentEntityId::call(items_owner(), program, who).ok() && who[0] == player;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool intercept(const Interaction& use, KilnStationUseFn listener) {
    KilnClientState cs{};
    cs.size = sizeof cs;
    if (client_service->state(&cs) != KILN_OK || !cs.local_player) return false;
    const auto world = items_api()->world(KILN_WORLD_CLIENT);
    if (!world || !local_interaction(use.program, cs.local_player, world) || !station_offer(world, use.station)) return false;
    {
        std::lock_guard guard(use_lock);
        if (cs.generation == last_use.generation && cs.local_player == last_use.player && use.station == last_use.station &&
            cs.client_steps - last_use.step <= 1) return last_use.cancel;
    }
    uint8_t guid[16]{};
    const auto* w = world_service;
    if (w && w->header.size >= offsetof(KilnWorldApi, ecs_template_uuid) + sizeof(w->ecs_template_uuid) &&
        w->entity_open && w->ecs_template_uuid) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        if (w->entity_open(items_owner(), items_owner(), KILN_WORLD_CLIENT, 0, use.station, &ref) == KILN_OK &&
            w->ecs_template_uuid(items_owner(), &ref, guid) != KILN_OK) std::memset(guid, 0, sizeof guid);
    }
    const bool canceled = listener(cs.local_player, use.station, guid) != 0;
    std::lock_guard guard(use_lock);
    last_use = {cs.generation, cs.local_player, use.station, cs.client_steps, canceled};
    return canceled;
}

void* emit_use(void* queue, uint32_t hash, uint32_t size, uint16_t flags) {
    const auto use = std::exchange(interaction, {});
    const auto listener = station_listener.load();
    // kiln-game-value: kept: AcceptOfferedInteractionEvent and its byte size are part of items/StationUseSite.
    if (listener && hash == 0x82e404b2u && size == 24 && queue && use.queue == queue && use.station &&
        intercept(use, listener)) return nullptr;
    return emit_next.load()(queue, hash, size, flags);
}
}  // namespace

KilnResult KILN_CALL station_listen(KilnStationUseFn listener) {
    const auto* api = items_api();
    if (!api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (listener && !station_installed) {
        if (api->side() != KILN_SIDE_CLIENT || !api->feature({"items.station_use", 17})) return KILN_ERR_UNAVAILABLE;
        constexpr char site_name[] = "items/StationUseSite";
        constexpr char client[] = KILN_CLIENT_SERVICE, world[] = KILN_WORLD_SERVICE;
        client_service = static_cast<const KilnClientApi*>(api->service({client, sizeof client - 1}, KILN_CLIENT_VERSION));
        world_service = static_cast<const KilnWorldApi*>(api->service({world, sizeof world - 1}, KILN_WORLD_VERSION));
        uintptr_t at = 0;
        if (!client_service || !client_service->state || !gf::world::currentEntityId::is_resolved() ||
            !gf::world::getComponent::is_resolved() || !gf::items::jobStorage::is_resolved() ||
            api->symbol({site_name, sizeof site_name - 1}, &at) != KILN_OK || !at ||
            !station_site.install_checked(api, items_owner(), at, &capture_use, "items/StationUse") ||
            !wrap<gf::players::useInteraction::call_useEvent>("items/StationUseEvent", &emit_use, emit_next))
            return KILN_ERR_UNAVAILABLE;
        station_installed = true;
    }
    std::lock_guard guard(use_lock);
    if (station_listener.exchange(listener) != listener) last_use = {};
    return KILN_OK;
}
uint8_t KILN_CALL station_listening() { return station_listener.load() ? 1 : 0; }
}  // namespace kitems::deposit
