// SPDX-License-Identifier: MIT
// Exercise the real lifetime subscriptions and the placement call against the function registry.
#include "../lifetime.cpp"
#include "../../queries/placement_colliders.cpp"
// The host exercises profile resolution and wrong-thread refusal, never the Windows terrain lock.
using LONG = int32_t;
static LONG InterlockedCompareExchange(volatile LONG*, LONG, LONG) { std::abort(); }
static LONG InterlockedDecrement(volatile LONG*) { std::abort(); }
#ifndef __try
#define __try try
#endif
#define __except(filter) catch (...)
#include "../../queries/residency.cpp"
#undef __except
#include "services/game_functions_core.h"
#include <cassert>
#include <set>
#include <thread>

namespace kw {
const KilnApi* g_api;
KilnOwner g_owner = 1;
Layout L{};
std::atomic<uintptr_t> g_world{0x10000};
void logf(int, const char*, ...) {}
bool seh_copy(void* out, const void* src, size_t n) {
    if (!src) return false;
    std::memcpy(out, src, n);
    return true;
}
}
namespace kq {
const KilnWorldApi* g_world = nullptr;
Clock now() { return {}; }
bool world_ready(const Clock&) { return false; }
const KilnApi* g_api;
KilnOwner g_owner = 2;
bool seh_copy(uintptr_t, void* out, size_t n) {
    assert(n == sizeof(uintptr_t));
    uintptr_t physics = 1;
    std::memcpy(out, &physics, n);
    return true;
}
}

// Which function a return address is in, for the hooks' "did SimStep call DestroyEntity": the game's unwind tables
// stand in as one value here.
static uintptr_t g_caller_function = 0;
namespace kiln {
uintptr_t function_start(uintptr_t) noexcept { return g_caller_function; }
}

namespace gf = kiln::gate::functions;
struct Entry { void* record; uint8_t fresh; };
static uint32_t process_side;
static uintptr_t client_world;
static bool on_server = true;
static bool qualified = true;
static bool fail_install = true, fault_retire = false, fault_destroy = false;
static constexpr uintptr_t kSimStep = 0x4000;
static bool collider_enabled = true, collider_fault = false;
static int64_t box_type = 7;
static unsigned collider_calls = 0;
static KilnCapsApi caps{};
static uint32_t lifetime_state = KILN_CAP_PENDING;
static unsigned lifetime_reports = 0;
static std::set<std::string_view> withdrawn;

// Different program workers can append to the same server log. Each consumer gets its own cursor.
static void concurrent_changes() {
    kw::entity_changes::Log log;
    log.start();
    uint64_t epoch = 0, cursor = 0;
    uint32_t n = 0;
    assert(log.read(&epoch, &cursor, nullptr, 0, &n) == KILN_WORLD_CHANGES_RESYNC);
    uint64_t second_epoch = epoch, second_cursor = cursor;
    std::thread writers[4];
    for (uint32_t i = 0; i < 4; ++i)
        writers[i] = std::thread([&, i] {
            for (uint32_t j = 1; j <= 1024; ++j)
                log.record(i * 1024 + j, KILN_WORLD_CHANGE_COMPONENT_ADDED);
        });
    KilnWorldEntityChange batch[31]{};
    uint32_t seen[4]{};
    auto drain = [&] {
        do {
            assert(log.read(&epoch, &cursor, batch, 31, &n) == KILN_WORLD_CHANGES_OK);
            for (uint32_t i = 0; i < n; ++i) {
                const auto id = batch[i].entity;
                assert(batch[i].kind == KILN_WORLD_CHANGE_COMPONENT_ADDED && id && id <= 4096);
                assert((id - 1) % 1024 == seen[(id - 1) / 1024]++);
            }
        } while (n);
    };
    drain();
    for (auto& writer : writers) writer.join();
    drain();
    for (const auto count : seen) assert(count == 1024);
    assert(log.read(&second_epoch, &second_cursor, batch, 31, &n) == KILN_WORLD_CHANGES_OK && n == 31);
    log.invalidate();
    assert(log.read(&epoch, &cursor, batch, 31, &n) == KILN_WORLD_CHANGES_RESYNC && !n);
    assert(log.read(&second_epoch, &second_cursor, batch, 31, &n) == KILN_WORLD_CHANGES_RESYNC && !n);
    assert(epoch == second_epoch && cursor == second_cursor);
}

int main(int argc, char**) {
    concurrent_changes();
    process_side = argc > 1 ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
    KilnApi api{};
    caps.find = [](KilnStr name, KilnCapRow* row) -> KilnResult {
        assert(row->size == sizeof *row);
        if (process_side == KILN_SIDE_SERVER && std::string_view(name.ptr, name.len) == "creature_control.ground.jump")
            return KILN_ERR_NOT_FOUND;
        row->state = KILN_CAP_AVAILABLE;
        return KILN_OK;
    };
    caps.report = [](KilnOwner owner, KilnStr name, uint32_t state, uint32_t reason, KilnStr) -> KilnResult {
        assert(owner == kw::g_owner);
        const std::string_view key(name.ptr, name.len);
        if (key != "world.entity_incarnation") {
            assert(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_FAULTED);
            assert(withdrawn.insert(key).second);
            return KILN_OK;
        }
        assert(reason == (state == KILN_CAP_AVAILABLE ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_FAULTED));
        lifetime_state = state;
        ++lifetime_reports;
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        return std::string_view(name.ptr, name.len) == KILN_CAPS_SERVICE ? &caps : nullptr;
    };
    api.side = []() -> uint32_t { return process_side; };
    api.feature = [](KilnStr) { return qualified; };
    api.constant = [](KilnStr key, int64_t* out) -> KilnResult {
        const std::string_view name(key.ptr, key.len);
        if (name == "spawn/storage.entity_map") *out = 64;
        else if (name == "spawn/record.id") *out = 0;
        else if (name == "world/lifetime.emplace_inserted") *out = offsetof(Entry, fresh);
        else if (name == "queries/box.bytes") *out = 96;
        else if (name == "queries/box.half") *out = 80;
        else if (name == "queries/hit.stride") *out = 104;
        else if (name == "speed/cast.box") *out = box_type;
        else *out = 4;
        return KILN_OK;
    };
    api.build_info = [](KilnBuildInfo* info) -> KilnResult {
        info->side = process_side;
        info->hooks_enabled = 1;
        info->verified = 1;
        return KILN_OK;
    };
    api.server_world = []() -> uintptr_t { return kw::g_world.load(); };
    api.singleton = [](uintptr_t, KilnStr) -> uintptr_t { return 0x20000; };
    kw::g_api = kq::g_api = &api;
    api.on_tick_thread = [] { return on_server; };
    uint8_t server[256]{}, client[256]{};
    client_world = reinterpret_cast<uintptr_t>(client);
    api.session = [](KilnSessionInfo* s) -> KilnResult {
        s->worlds[KILN_WORLD_CLIENT] = client_world;
        return KILN_OK;
    };
    kw::L.world_storage = 128;
    kw::L.storage_kind = 4;
    client[128 + kw::L.storage_kind] = KILN_WORLD_CLIENT;
    kw::g_world = reinterpret_cast<uintptr_t>(server);
    kiln::gate::GameFunctionsEnv env{};
    env.side = process_side;
    env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) {
        *out = name == "world/EntityMapEmplace" ? 0x2000 : name == "spawn/DestroyEntity" ? 0x3000
             : name == "SimStep" ? kSimStep : 0x1000;
        return true;
    };
    env.feature_on = [](void*, std::string_view name) { return name != "queries.collider_volume" || collider_enabled; };
    env.call_with_frame = [](void*, uintptr_t target, KilnCallFrame* f, uint32_t nstack) {
        assert(target == 0x1000 && nstack == 4 && f->stack);
        assert(f->gpr[0] && f->gpr[1] == 0x20000 && f->gpr[2] == UINT32_MAX && f->gpr[3] == UINT32_MAX);
        assert(f->stack[0] == 7 && f->stack[1] && f->stack[2] && !f->stack[3]);
        ++collider_calls;
        f->rax = 1;
        return !collider_fault;
    };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t at, uint32_t, uint32_t, bool checked, KilnTypedFn, void*, KilnHandle* h) -> KilnResult {
        assert(checked);
        if (fail_install && at == 0x2000) return KILN_ERR_UNAVAILABLE;
        *h = 1;
        return KILN_OK;
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) {
        if (fault_retire && call->func_id == gf::world::entityRetire::kStableId) return false;
        if (fault_destroy && call->func_id == gf::spawn::destroyEntity::kStableId) return false;
        fn(call, user);
        return true;
    };
    // Owner 3 is not one of Kiln's own: an owner made through the public KilnApi (a native plugin named "kiln.*" may
    // still subscribe to internal functions). Owners 1, 2 and 4 are Kiln services.
    env.owner_may_alias = [](void*, KilnOwner o) { return o != 3; };
    kiln::gate::GameFunctionsCore core(env);
    gf::bind(core.table());
    const auto storage = kw::storage_of(kw::g_world.load());
    void* map = reinterpret_cast<void*>(storage + 64);
    uint32_t id = 1025, child = 2049, serial = 0;
    Entry other{&child, 1};
    bool nested = false, bad_result = false, unwind = false;
    unsigned local_depth = 0;
    auto insert = gf::world::entityMapEmplace::set_fake([&](void* m, void* out, const void* key) -> void* {
        if (m != map) {
            if (local_depth) {
                --local_depth;
                if (local_depth) assert(gf::world::entityMapEmplace::invoke_for_test(m, out, key).ok());
                else assert(gf::world::entityMapEmplace::invoke_for_test(map, &other, &child).ok());
            }
            return out;
        }
        assert(m == map && (key == &id || key == &child));
        // Even reusing the same pointer and id, the old serial must be gone before the original.
        uint32_t current = 0;
        assert(kw::lifetime_current(*static_cast<const uint32_t*>(key), &current) == KILN_ERR_NOT_FOUND);
        if (unwind) throw 42;
        if (nested && key == &id) {
            assert(gf::world::entityMapEmplace::invoke_for_test(map, &other, &child).ok());
            assert(kw::lifetime_current(child, &current) == KILN_OK);
            assert(kw::lifetime_current(id, &current) == KILN_ERR_NOT_FOUND);
        }
        return bad_result ? nullptr : out;
    });
    auto retire = gf::world::entityRetire::set_fake([&](void* s, const void* record, uint8_t) -> uint64_t {
        uint32_t current = 0;
        if (reinterpret_cast<uintptr_t>(s) != storage || !record) return 47;
        assert(kw::lifetime_current(*static_cast<const uint32_t*>(record), &current) ==
               (fault_retire ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND));
        return 47;
    });
    kw::lifetime_init(false);
    assert(kw::lifetime_refusal());
    qualified = false;
    kw::lifetime_init(true);
    assert(kw::lifetime_refusal());
    qualified = true;
    kw::lifetime_init(true);
    assert(kw::lifetime_refusal());
    KilnGameFuncInfo info{sizeof info};
    assert(core.info(gf::world::entityRetire::kStableId, &info) == KILN_OK && !info.subscriber_count);
    fail_install = false;
    kw::lifetime_init(true);
    assert(!kw::lifetime_refusal());
    kw::lifetime_ready();
    assert(lifetime_state == KILN_CAP_AVAILABLE && lifetime_reports == 1);
    Entry entry{&id, 1};
    // A host's client may keep the same numeric ID after the server world shuts down.
    auto& ledger = kw::lifetime::ledger();
    const auto client_storage = kw::storage_of(0x30000);
    ledger.inserted(storage, id, 1, true);
    ledger.inserted(client_storage, id, 2, true);
    assert(kw::lifetime_current(id, &serial) == KILN_OK);
    uint32_t client_serial = 0;
    assert(ledger.lookup(client_storage, id, 2, &client_serial) == kw::lifetime::Answer::Enrolled);
    assert(client_serial != serial);
    const auto stop = [](uint32_t kind, uintptr_t world) {
        kw::lifetime_world_stopping({sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, kind, 1, world});
    };
    const auto server_epoch = ledger.epoch();
    stop(KILN_WORLD_SERVER, kw::g_world.load());
    ledger.inserted(storage, id, 1, true, server_epoch);
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);
    assert(ledger.lookup(client_storage, id, 2, &serial) == kw::lifetime::Answer::Enrolled && serial == client_serial);
    ledger.inserted(storage, id, 1, true);
    uint32_t hosted = 0;
    assert(kw::lifetime_current(id, &hosted) == KILN_OK && hosted != client_serial);
    for (uintptr_t n = 0; n < 6; ++n) {
        const auto world = 0x40000 + n * 0x1000;
        ledger.inserted(kw::storage_of(world), id, 3, true);
        stop(KILN_WORLD_PREDICTION, world);
        assert(ledger.stats().storages == 2 && ledger.stats().entries == 2);
        assert(ledger.lookup(kw::storage_of(world), id, 3, &serial) == kw::lifetime::Answer::Unenrolled);
    }
    stop(KILN_WORLD_CLIENT, 0x30000);
    assert(ledger.stats().storages == 1 && kw::lifetime_current(id, &serial) == KILN_OK && serial == hosted);
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &entry, &id).ok());
    assert(kw::lifetime_current(id, &serial) == KILN_OK);
    const auto first = serial;
    // kiln.internal.world.changes records server-world births and retirements, and ignores client/prediction worlds.
    uint64_t ch_epoch = 0, ch_cursor = 0;
    KilnWorldEntityChange ch_buf[16]{};
    uint32_t ch_n = 0;
    assert(kw::c_read(&ch_epoch, &ch_cursor, nullptr, 0, &ch_n) == KILN_WORLD_CHANGES_RESYNC && ch_epoch != 0);
    // The client delta path can share the ID and call the same hooks, even on the same thread.
    void* predicted_map = client + 128 + 64;
    Entry predicted{&id, 1};
    const auto before = ledger.epoch();
    for (auto kind : {KILN_WORLD_CLIENT, KILN_WORLD_PREDICTION}) {
        client[128 + kw::L.storage_kind] = kind;
        // Deep local nesting must leave room for an authoritative birth inside it.
        local_depth = 10;
        predicted.fresh = 2;  // a malformed local result must not invalidate server keys
        assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
        assert(!kw::depth && !kw::lifetime_suspended() && kw::t_same(id, first));
        assert(kw::lifetime_current(child, &serial) == KILN_OK);
        predicted.fresh = 1;
        assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
        assert(ledger.stats().storages == 1);
        assert(gf::world::entityRetire::invoke_for_test(client + 128, &id, 0).ok());
        assert(ledger.epoch() == before && kw::t_same(id, first));
    }
    // The very same key and record on both sides. Idle hooks have not started any client tracking.
    assert(!kw::g_client_tracking.load());
    client[128 + kw::L.storage_kind] = KILN_WORLD_CLIENT;
    assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
    assert(!kw::t_client_incarnation(3, id));
    if (process_side == KILN_SIDE_CLIENT) {
        assert(kw::g_client_tracking.load());
        assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
        const auto one = kw::t_client_incarnation(3, id);
        assert(one && kw::t_client_incarnation(4, id) == one);
        kw::client_lifetime_retire(3);
        assert(kw::t_client_incarnation(4, id) == one);
        assert(gf::world::entityRetire::invoke_for_test(client + 128, &id, 0).ok());
        assert(!kw::t_client_incarnation(4, id));
        assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
        auto two = kw::t_client_incarnation(4, id);
        assert(two && two != one);
        client[128 + kw::L.storage_kind] = KILN_WORLD_PREDICTION;
        assert(gf::world::entityRetire::invoke_for_test(client + 128, &id, 0).ok());
        assert(kw::t_client_incarnation(4, id) == two);
        client[128 + kw::L.storage_kind] = KILN_WORLD_CLIENT;
        predicted.fresh = 2;
        assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
        assert(!kw::t_client_incarnation(4, id));
        predicted.fresh = 1;
        assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
        assert(kw::t_client_incarnation(4, id));
        stop(KILN_WORLD_CLIENT, client_world);
        assert(!kw::t_client_incarnation(4, id));
        kw::client_lifetime_retire(4);
        assert(!kw::t_client_incarnation(3, id)); // retired caller cannot start it up again
    }
    assert(!kw::g_client_tracking.load() && ledger.epoch() == before && kw::t_same(id, first));
    assert(kw::c_read(&ch_epoch, &ch_cursor, ch_buf, 16, &ch_n) == KILN_WORLD_CHANGES_OK && ch_n == 2 &&
           ch_buf[0].entity == child && ch_buf[0].kind == KILN_WORLD_CHANGE_BORN &&
           ch_buf[1].entity == child && ch_buf[1].kind == KILN_WORLD_CHANGE_BORN);
    stop(KILN_WORLD_SERVER, kw::g_world.load());
    assert(kw::c_read(&ch_epoch, &ch_cursor, ch_buf, 16, &ch_n) == KILN_WORLD_CHANGES_RESYNC && ch_n == 0);
    ledger.inserted(storage, id, 1, true, before);  // late return from before STOPPING
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);
    // A stop before the first completed birth has no allocated table to forget.
    const auto empty_epoch = ledger.epoch();
    stop(KILN_WORLD_SERVER, kw::g_world.load());
    ledger.inserted(storage, id, 1, true, empty_epoch);
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);
    kw::g_world = 0;
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_UNAVAILABLE);
    assert(gf::world::entityMapEmplace::invoke_for_test(predicted_map, &predicted, &id).ok());
    kw::g_world = reinterpret_cast<uintptr_t>(server);  // rehost with the same addresses
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &entry, &id).ok());
    assert(kw::lifetime_current(id, &serial) == KILN_OK && serial != first);
    const auto rehosted = serial;
    entry.fresh = 0;
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &entry, &id).ok());
    assert(kw::lifetime_current(id, &serial) == KILN_OK && rehosted != serial);
    assert(kw::c_read(&ch_epoch, &ch_cursor, ch_buf, 16, &ch_n) == KILN_WORLD_CHANGES_RESYNC);
    uint64_t second_epoch = ch_epoch, second_cursor = ch_cursor;
    auto result = gf::world::entityRetire::invoke_for_test(reinterpret_cast<void*>(storage), &id, 0);
    assert(kw::c_read(&ch_epoch, &ch_cursor, ch_buf, 16, &ch_n) == KILN_WORLD_CHANGES_OK &&
           ch_n == 1 && ch_buf[0].entity == id && ch_buf[0].kind == KILN_WORLD_CHANGE_RETIRED);
    assert(kw::c_read(&second_epoch, &second_cursor, ch_buf, 16, &ch_n) == KILN_WORLD_CHANGES_OK &&
           ch_n == 1 && ch_buf[0].entity == id && ch_buf[0].kind == KILN_WORLD_CHANGE_RETIRED);
    assert(result.ok() && result.value == 47);
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);

    nested = true;
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &entry, &id).ok());
    uint32_t child_serial = 0;
    assert(kw::lifetime_current(id, &serial) == KILN_OK);
    assert(kw::lifetime_current(child, &child_serial) == KILN_OK && serial != child_serial);
    nested = false;
    // The registry permits before handlers to replace the key. Invalidate the actual
    // target before the original, even if the caller supplied a different ID.
    {
        auto redirect = gf::world::entityMapEmplace::before(3, [&](auto& ev) { ev.key = &child; }, -10);
        assert(redirect && gf::world::entityMapEmplace::invoke_for_test(map, &other, &id).ok());
        uint32_t current = 0;
        assert(kw::lifetime_current(child, &current) == KILN_OK && current != child_serial);
        assert(kw::lifetime_current(id, &current) == KILN_OK && current == serial);
        auto teardown = gf::world::entityRetire::before(3, [&](auto& ev) { ev.record = &child; }, -10);
        assert(teardown && gf::world::entityRetire::invoke_for_test(reinterpret_cast<void*>(storage), &id, 0).value == 47);
        assert(kw::lifetime_current(id, &current) == KILN_OK && current == serial);
    }
    // The engine boundary (INT32_MIN) is Kiln's: a later subscriber there that is not Kiln's own still runs on the far
    // side of the lifetime observers, so they see the record that is actually retired or inserted and the result the
    // engine returned (sweep s1, job 1213-114032-1982151: before the fix a tied retirement redirect ran after them).
    {
        uint32_t current = 0;
        auto redirect = gf::world::entityMapEmplace::before(3, [&](auto& ev) { ev.key = &child; }, INT32_MIN);
        assert(redirect && gf::world::entityMapEmplace::invoke_for_test(map, &other, &id).ok());
        assert(kw::lifetime_current(id, &current) == KILN_OK && current == serial);
        assert(kw::lifetime_current(child, &current) == KILN_OK);
        const uint32_t redirected = current;
        auto teardown = gf::world::entityRetire::before(3, [&](auto& ev) { ev.record = &child; }, INT32_MIN);
        assert(teardown && gf::world::entityRetire::invoke_for_test(reinterpret_cast<void*>(storage), &id, 0).value == 47);
        assert(kw::lifetime_current(id, &current) == KILN_OK && current == serial);
        assert(kw::lifetime_current(child, &current) == KILN_ERR_NOT_FOUND);
        redirect.reset();
        teardown.reset();
        // An AFTER there runs after the insertion observer read the engine's result, not before.
        const auto epoch = kw::lifetime::ledger().epoch();
        auto rewrite = gf::world::entityMapEmplace::after(3, [&](auto& ev) { ev.set_result(nullptr); }, INT32_MIN);
        auto rewritten = gf::world::entityMapEmplace::invoke_for_test(map, &other, &child);
        assert(rewrite && rewritten.ok() && !rewritten.value);
        assert(kw::lifetime::ledger().epoch() == epoch);
        assert(kw::lifetime_current(child, &current) == KILN_OK && current != redirected);
        assert(kw::lifetime_current(id, &current) == KILN_OK && current == serial);
        assert(gf::world::entityRetire::invoke_for_test(reinterpret_cast<void*>(storage), &child, 0).value == 47);
        assert(kw::lifetime_current(child, &current) == KILN_ERR_NOT_FOUND);
    }
    // Kiln's own subscriptions at the boundary keep registration order among themselves (Kiln subscribes there only
    // to observe). A tied one registered later still must not enroll a mismatched ID.
    {
        auto redirect = gf::world::entityMapEmplace::before(4, [&](auto& ev) { ev.key = &child; }, INT32_MIN);
        assert(redirect && gf::world::entityMapEmplace::invoke_for_test(map, &other, &id).ok());
        assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);
    }
    entry.fresh = 2;
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &entry, &id).ok());
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);
    entry.fresh = 1;
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &other, &child).ok());
    // Use the throwing core seam directly. The generated test wrapper is noexcept.
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uintptr_t>(map);
    frame.gpr[1] = reinterpret_cast<uintptr_t>(&entry);
    frame.gpr[2] = reinterpret_cast<uintptr_t>(&id);
    unwind = true;
    try {
        core.invoke_hook_for_test(gf::world::entityMapEmplace::kStableId, &frame, 0);
        assert(false);
    } catch (int value) { assert(value == 42); }
    unwind = false;
    assert(kw::depth == 0 && kw::lifetime_current(child, &child_serial) == KILN_ERR_NOT_FOUND);
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &entry, &id).ok());
    assert(kw::lifetime_current(id, &serial) == KILN_OK);
    assert(gf::world::entityMapEmplace::invoke_for_test(map, &other, &child).ok());
    // A missing result leaves neither the old ID nor any other serial trusted.
    bad_result = true;
    const auto epoch = kw::lifetime::ledger().epoch();
    auto failed = gf::world::entityMapEmplace::invoke_for_test(map, &entry, &id);
    assert(failed.ok() && !failed.value);
    assert(kw::lifetime::ledger().epoch() != epoch);
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_NOT_FOUND);
    assert(kw::lifetime_current(child, &child_serial) == KILN_ERR_NOT_FOUND);
    // Reject a map below its offset before trying to read a wrapped storage address.
    assert(gf::world::entityMapEmplace::invoke_for_test(reinterpret_cast<void*>(63), &entry, &id).ok());
    assert(kw::depth == 0 && !ledger.stats().entries);
    assert(!kw::lifetime_suspended());
    // ---- what a retirement was (retired()) ----
    // World objects' retirements on the server are handed on with their cause; nothing of the dynamic ids above was.
    KilnWorldRetirementCursor at{};
    KilnWorldRetirement got[16]{};
    const auto drain = [&](uint32_t want_missed = 0) {
        uint32_t n = 99, missed = 99;
        assert(kw::kInternal.retired(&at, got, 16, &n, &missed) == KILN_OK && missed == want_missed);
        return n;
    };
    const auto was = [&](uint32_t i, uint32_t entity, uint32_t cause, uint8_t reason) {
        return got[i].entity == entity && got[i].cause == cause && got[i].reason == reason;
    };
    assert(drain() == 0 && at.instance);
    const uint32_t chest = 0x80000000u | 1025u, child_object = 0x80000000u | 2049u;
    uint32_t parent_of = 0;  // DestroyEntity destroys this one first, inside its own call
    uint8_t child_mode = 0;
    auto destroy = gf::spawn::destroyEntity::set_fake([&](void* s, uint32_t entity, uint8_t mode, uint8_t) -> uint8_t {
        if (parent_of == entity) {
            parent_of = 0;
            assert(gf::spawn::destroyEntity::invoke_for_test(s, child_object, child_mode, 0).ok());
        }
        uint32_t record = entity;
        assert(gf::world::entityRetire::invoke_for_test(s, &record, mode).value == 47);
        return 1;
    });
    const auto kill = [&](uint32_t entity, uint8_t mode, uintptr_t step_caller = 0, uintptr_t on = 0) {
        g_caller_function = step_caller;
        assert(gf::spawn::destroyEntity::invoke_for_test(reinterpret_cast<void*>(on ? on : storage), entity, mode, 0).ok());
    };
    kill(chest, 0);
    kill(chest, 2);
    kill(chest, 1, kSimStep);
    kill(chest, 1, 0x5000);  // a sweep of the world (teardown, scene swap, savegame load), a mod's or Kiln's own call
    assert(drain() == 4);
    assert(was(0, chest, KILN_WORLD_RETIREMENT_DESTROYED, 0) && was(1, chest, KILN_WORLD_RETIREMENT_UNLOADED, 2));
    assert(was(2, chest, KILN_WORLD_RETIREMENT_DESTROYED, 1) && was(3, chest, KILN_WORLD_RETIREMENT_UNKNOWN, 1));
    // Retired by the deserializer, the delta applier or teardown: the routine is called without DestroyEntity.
    g_caller_function = kSimStep;
    for (uint8_t reason : {uint8_t{4}, uint8_t{1}, uint8_t{0}}) {
        uint32_t record = chest;
        assert(gf::world::entityRetire::invoke_for_test(reinterpret_cast<void*>(storage), &record, reason).value == 47);
    }
    assert(drain() == 3);
    for (uint32_t i = 0; i < 3; ++i) assert(got[i].cause == KILN_WORLD_RETIREMENT_UNKNOWN);
    // A call inside a call: each retirement is its own call's, and the outer one is still right afterwards.
    parent_of = chest;
    child_mode = 2;
    kill(chest, 0);
    assert(drain() == 2 && was(0, child_object, KILN_WORLD_RETIREMENT_UNLOADED, 2) &&
           was(1, chest, KILN_WORLD_RETIREMENT_DESTROYED, 0));
    // Entities with dynamic ids do not come back, and the client's storage is not the server's: neither is handed on.
    kill(id, 0);
    kill(chest, 0, 0, reinterpret_cast<uintptr_t>(client + 128));
    assert(drain() == 0);
    // A record nobody can read is counted, never guessed.
    assert(gf::world::entityRetire::invoke_for_test(reinterpret_cast<void*>(storage), nullptr, 0).ok());
    assert(drain(1) == 0);
    // cap, and bad calls
    kill(chest, 0);
    kill(child_object, 0);
    uint32_t n = 0, missed = 0;
    assert(kw::kInternal.retired(&at, got, 1, &n, &missed) == KILN_OK && n == 1 && got[0].entity == chest);
    assert(drain() == 1 && got[0].entity == child_object);
    assert(kw::kInternal.retired(nullptr, got, 16, &n, &missed) == KILN_ERR_INVALID_ARGUMENT);
    assert(kw::kInternal.retired(&at, nullptr, 16, &n, &missed) == KILN_ERR_INVALID_ARGUMENT);
    // The DestroyEntity observer lost: no destroy is known from then on; unloads still are, and the ledger runs on.
    fault_destroy = true;
    kill(chest, 0);
    fault_destroy = false;
    kw::lifetime_pre();
    kill(chest, 0);
    kill(chest, 2);
    assert(drain() == 3 && was(1, chest, KILN_WORLD_RETIREMENT_UNKNOWN, 0) && was(2, chest, KILN_WORLD_RETIREMENT_UNLOADED, 2));
    assert(!kw::lifetime_refusal());

    fault_retire = true;
    assert(gf::world::entityRetire::invoke_for_test(reinterpret_cast<void*>(storage), &id, 0).value == 47);
    assert(kw::lifetime_refusal());
    assert(kw::lifetime_current(id, &serial) == KILN_ERR_UNAVAILABLE);
    assert(kw::lifetime_suspended() && withdrawn.empty());
    // A suspended ledger hands nothing on: what it missed is unknown.
    assert(kw::kInternal.retired(&at, got, 16, &n, &missed) == KILN_ERR_UNAVAILABLE && n == 0);
    assert(kw::c_read(&ch_epoch, &ch_cursor, ch_buf, 16, &ch_n) == KILN_WORLD_CHANGES_INACTIVE &&
           !ch_epoch && !ch_cursor && !ch_n);
    if (process_side == KILN_SIDE_CLIENT) stop(KILN_WORLD_SERVER, kw::g_world.load());
    else kw::lifetime_pre();
    assert(lifetime_state == KILN_CAP_UNAVAILABLE && lifetime_reports == 2);
    std::set<std::string_view> expected{
        "queries.placement_exclusions", "anim.nonplayer_identity", "creature_control.ground", "world.rider_teleport"};
    if (process_side == KILN_SIDE_CLIENT) expected.insert("creature_control.ground.jump");
    assert(withdrawn == expected);
    kw::lifetime_pre();
    stop(KILN_WORLD_SERVER, kw::g_world.load());
    assert(lifetime_state == KILN_CAP_UNAVAILABLE && lifetime_reports == 2);

    bool complete = true;
    auto overlap = gf::queries::colliderVolume::set_fake([&](void* hits, void* world, uint32_t a, uint32_t b,
                                                            uint32_t type, const void* ref, const void* poses, uint8_t flags) {
        assert(hits && reinterpret_cast<uintptr_t>(world) == 0x20000);
        assert(a == UINT32_MAX && b == UINT32_MAX && type == 7 && ref && poses && !flags);
        return complete;
    });
    KilnQueryEntityRequest box{};
    box.half_extents = {1, 1, 1};
    kq::resolve_collider_volume();
    on_server = false;
    assert(!kq::check_collider_volume(box, nullptr, 0).known);
    assert(!kq::check_collider_residency({}, 0, box.center, box.half_extents));
    on_server = true;
    assert(kq::resolve_profile().storage == 4);
    qualified = false;
    assert(!kq::resolve_profile().storage);
    qualified = true;
    auto clear = kq::check_collider_volume(box, nullptr, 0);
    assert(clear.known && !clear.occupied);
    complete = false;
    auto unknown = kq::check_collider_volume(box, nullptr, 0);
    assert(!unknown.known && std::string_view(unknown.reason) == "ColliderHitLimit");
    // Fakes bypass feature checks. Exercise a real GF refusal and a guarded
    // call fault separately, through the register and stack transport.
    overlap.reset();
    collider_enabled = false;
    const auto held = kq::check_collider_volume(box, nullptr, 0);
    assert(!held.known && !collider_calls);
    collider_enabled = true;
    assert(kq::check_collider_volume(box, nullptr, 0).known && collider_calls == 1);
    assert(std::string_view(held.reason) == "ColliderQueryUnavailable");
    qualified = false;
    kq::resolve_collider_volume();
    assert(!kq::check_collider_volume(box, nullptr, 0).known);
    qualified = true;
    box_type = (int64_t{1} << 32) + 7;
    kq::resolve_collider_volume();
    assert(!kq::check_collider_volume(box, nullptr, 0).known && collider_calls == 1);
    box_type = 7;
    kq::resolve_collider_volume();
    collider_fault = true;
    const auto fault = kq::check_collider_volume(box, nullptr, 0);
    assert(!fault.known && std::string_view(fault.reason) == "ColliderQueryFault" && collider_calls == 2);
    collider_fault = false;
    assert(!kq::check_collider_volume(box, nullptr, 0).known && collider_calls == 2);
    gf::bind(nullptr);
    std::puts("lifetime and placement hooks passed");
}
