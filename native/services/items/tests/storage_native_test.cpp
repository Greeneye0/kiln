// SPDX-License-Identifier: MIT
// Windows SEH and the actual engine adapter with a fake ECS; never starts or loads the game.
#include "../storage.cpp"
#include "../storage_engine.cpp"
#include "fake_types.h"
#include "gf_test_shim.h"
#include <cstdio>
#include <cstdarg>
#include <malloc.h>
#include <map>
#include <new>
#include <thread>
#include <set>
// Freed memory is poisoned and never reused (the heap's free-list words would cover the poison), so a container node
// used after another thread (or a callback) erased it faults at once instead of reading stale but plausible links.
void* operator new(size_t n) {
    if (void* p = std::malloc(n ? n : 1))
        return p;
    throw std::bad_alloc();
}
void operator delete(void* p) noexcept {
    if (p) {
        std::memset(p, 0xDD, _msize(p)); // the test leaks every freed block on purpose
    }
}
void operator delete(void* p, size_t) noexcept { operator delete(p); }
namespace kitems {
uint64_t fixture_epoch = 1;
uint32_t replaced_entity = 0;
bool instances_capture(uint32_t entity, uint32_t, uint64_t, uint32_t* stamp, uint64_t* epoch) {
    *epoch = fixture_epoch;
    *stamp = entity;
    return entity != 0;
}
uint64_t instances_epoch() { return fixture_epoch; }
uint32_t instances_peek(uint32_t entity) { return entity == replaced_entity ? entity + 1 : entity; }
}
namespace {
using namespace kitems;
using namespace kitems::storage;
int checks = 0, failed = 0;
uint32_t next_id = 2000;
std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> components;
bool fail_create = false, raise_create = false;
unsigned create_fail_at = 0;
uint32_t create_raw = 0;
bool create_fault = false, mutate_before_failure = false, destroy_fault = false;
uint8_t destroy_raw = 1;
unsigned setup_lookup_mode = 0;
void* readonly_setup = nullptr;
std::vector<std::string> storage_logs;
unsigned creates = 0, destroys = 0, writes = 0, converts = 0;
kiln::gate::functions::ScopedFake g_fake_get_component;
kiln::gate::functions::ScopedFake g_fake_write_other;
#define CHECK(...)                                                                                                     \
    do {                                                                                                               \
        ++checks;                                                                                                      \
        if (!(__VA_ARGS__)) {                                                                                          \
            ++failed;                                                                                                  \
            std::printf("FAIL %d %s\n", __LINE__, #__VA_ARGS__);                                                       \
        }                                                                                                              \
    } while (0)
// The World as the game lays it out (#135): its entity storage sits at world + world.storage (0xe179c0 on both
// qualified builds) and starts with the component registry. Only the storage's first pages are committed: a game call
// handed the storage where it wants the World (items/CreateEntity, PideFromRecord's context, an EntityRef,
// GetComponent) reaches world + 2 * world.storage, reserved and never committed, and faults with 0xc0000005 as on the
// hosting player's PC.
constexpr int64_t kWorldStorage = 0xe179c0;
uint8_t fake_registry[64]{};
uint8_t* world_block() {
    static uint8_t* base = [] {
        auto b = static_cast<uint8_t*>(VirtualAlloc(nullptr, 2 * kWorldStorage + 0x10000, MEM_RESERVE, PAGE_NOACCESS));
        auto page = reinterpret_cast<uintptr_t>(b + kWorldStorage) & ~uintptr_t(0xfff);
        VirtualAlloc(reinterpret_cast<void*>(page), 0x2000, MEM_COMMIT, PAGE_READWRITE);
        void* registry = fake_registry;
        std::memcpy(b + kWorldStorage, &registry, sizeof registry); // storage +0: the registry; +8 kind 0 (server)
        return b;
    }();
    return base;
}
uintptr_t game_world() { return reinterpret_cast<uintptr_t>(world_block()); }
void* game_storage() { return world_block() + kWorldStorage; }
// What every World-taking game function reads first: the registry at world + world.storage.
bool reached_registry(uintptr_t world) {
    return *reinterpret_cast<void* const volatile*>(world + static_cast<uintptr_t>(E.world_storage)) == fake_registry;
}
uint32_t __fastcall create(uintptr_t world, const CreateDesc* d) {
    // items/CreateEntity adds world.storage and spawn/CreateEntity reads the storage's registry before anything else
    CHECK(reached_registry(world) && world == game_world());
    ++creates;
    CHECK(d->flags == 4 && d->requested == 0 && d->count == 2);
    CHECK(std::memcmp(d->guid, default_inventory_guid, 16) == 0);
    if (raise_create)
        RaiseException(0xe0000012, 0, 0, nullptr);
    if (fail_create && creates == 2)
        return 0;
    const bool failing = creates == create_fail_at;
    if (failing && !mutate_before_failure) {
        if (create_fault)
            RaiseException(0xe0000012, 0, 0, nullptr);
        return create_raw;
    }
    auto e = next_id++;
    for (unsigned i = 0; i < d->count; ++i) {
        const auto& c = d->components[i];
        components[{e, c.hash}].assign(static_cast<const uint8_t*>(c.bytes),
                                       static_cast<const uint8_t*>(c.bytes) + c.size);
    }
    if (failing) {
        if (create_fault)
            RaiseException(0xe0000012, 0, 0, nullptr);
        return create_raw;
    }
    return e;
}
uint8_t __fastcall destroy(void* storage, uint32_t e, uint8_t mode, uint8_t skip) {
    CHECK(storage == game_storage()); // spawn/DestroyEntity: lea rdi, [rcx + storage.entities]
    CHECK(mode == 1 && skip == 0);
    ++destroys;
    if (destroy_fault)
        RaiseException(0xe0000013, 0, 0, nullptr);
    if (!destroy_raw)
        return 0;
    for (auto i = components.begin(); i != components.end();)
        i = i->first.first == e ? components.erase(i) : std::next(i);
    return destroy_raw;
}
bool gate_open = true;
unsigned gate_refusals = 0;
bool gate() {
    if (gate_refusals) {
        --gate_refusals;
        return false;
    }
    return gate_open;
}
PtrSize* lookup(PtrSize* out, uint32_t hash, uint32_t entity) {
    if (entity > kMaxPlayer && hash == kHashInventorySetup) {
        if (setup_lookup_mode == 1) {
            *out = {};
            return out;
        }
        if (setup_lookup_mode == 2)
            RaiseException(0xe0000014, 0, 0, nullptr);
        if (setup_lookup_mode == 3) {
            *out = {nullptr, 12};
            return out;
        }
        if (setup_lookup_mode == 4) {
            *out = {readonly_setup, 84};
            return out;
        }
    }
    auto i = components.find({entity, hash});
    *out = i == components.end() ? PtrSize{} : PtrSize{i->second.data(), i->second.size()};
    return out;
}
// GetComponent and WriteComponentTick take the World (lea rdi, [rdx + world.storage]).
PtrSize* __fastcall get(PtrSize* out, uintptr_t world, uint32_t hash, uint32_t entity) {
    CHECK(reached_registry(world) && world == game_world());
    return lookup(out, hash, entity);
}
PtrSize* __fastcall tick_write(PtrSize* out, uintptr_t world, uint32_t hash, uint32_t entity) {
    return get(out, world, hash, entity);
}
// The program accessors take the entity storage.
PtrSize* __fastcall other(PtrSize* out, void* storage, uint64_t hash, uint32_t e) {
    CHECK(storage == game_storage());
    return lookup(out, static_cast<uint32_t>(hash), e);
}
PtrSize* __fastcall write_other(PtrSize* out, void* storage, void*, uint64_t hash, uint32_t e, uint8_t) {
    return other(out, storage, hash, e);
}
void* __fastcall tracker(void*) { return reinterpret_cast<void*>(1); }
uint8_t __fastcall flag(void*) { return 0; }
Result8* __fastcall convert(Result8* out, void* r, const void* stack, uint8_t slot, void*, void*, EntityRef* ref) {
    // RecordFromStack looks a PIDE stack's row up at ref->world + world.storage + storage.entities
    const uint32_t pide = static_cast<const uint32_t*>(stack)[2];
    if (pide && pide != ref->id)
        CHECK(reached_registry(ref->world) && ref->world == game_world());
    ++converts;
    Record v{};
    v.item = static_cast<const uint32_t*>(stack)[0];
    v.slot = slot;
    v.count = static_cast<uint16_t>(static_cast<const uint32_t*>(stack)[1]);
    memory_from_record(v, static_cast<uint8_t*>(r));
    *out = {};
    return out;
}
uint8_t item_bytes[0x800]{};
uint32_t relocate_page = 0;
std::vector<std::vector<uint8_t>> retired_pages;
constexpr uint32_t late_item = 0xe4a53fe1;
bool late_item_registered = false;
bool move_no_room = false; // run_move: the target has no room (nothing moves)
unsigned late_item_lookups = 0, registry_reads = 0;
unsigned refuse_lookup = 0;
void* __fastcall lookup_item(uint32_t item, void*) {
    if (item == late_item && ++late_item_lookups == refuse_lookup)
        return nullptr;
    return item == 123 || (item == late_item && late_item_registered) ? item_bytes : nullptr;
}
void __fastcall reader(void* out, void* stream) {
    auto b = *static_cast<uint64_t**>(stream);
    Record r;
    CHECK(decode_record(reinterpret_cast<const uint8_t*>(b[0]), static_cast<size_t>(b[1]), &r));
    memory_from_record(r, static_cast<uint8_t*>(out));
    b[3] = b[1];
}
uint32_t __fastcall rebuild(const void*, uint32_t owner, const void*, const void* context) {
    // PideFromRecord hands context +0 to items/CreateEntity
    const auto world = kitems::storage::read<uintptr_t>(context, 0);
    CHECK(reached_registry(world) && world == game_world());
    auto& old = components[{relocate_page, kHashInventory}];
    retired_pages.push_back(std::move(old));
    old.assign(96, 0);
    components[{5000, kHashItemState}].assign(20, 0);
    components[{5000, 0xd7361788u}].resize(4);
    std::memcpy(components[{5000, 0xd7361788u}].data(), &owner, 4);
    return 5000;
}
void __fastcall writer(void* stream, const void* rec) {
    ++writes;
    Record r{};
    record_from_memory(static_cast<const uint8_t*>(rec), &r);
    auto wire = wire_record(r);
    auto b = *static_cast<uint64_t**>(stream);
    std::memcpy(reinterpret_cast<uint8_t*>(b[0]) + b[2], wire.data(), wire.size());
    b[2] += wire.size();
}
} // namespace
namespace kitems {
Engine E;
bool registry_count(void* registry, uint32_t* count, unsigned long*) {
    CHECK(registry == fake_registry);
    ++registry_reads;
    *count = late_item_registered ? 2 : 1;
    return true;
}
KilnApi fake_api{};
const KilnApi* items_api() { return &fake_api; }
KilnOwner items_owner() { return 7; }
void items_log(int, const char* format, ...) {
    char text[2048]{};
    va_list args;
    va_start(args, format);
    std::vsnprintf(text, sizeof text, format, args);
    va_end(args);
    storage_logs.emplace_back(text);
}
KilnResult items_item_info(uint32_t, KilnItemInfo*) { return KILN_ERR_NOT_FOUND; }
bool run_move(const Access&, const MoveJob& job, uint8_t*, KilnItemsMoveResult* out, unsigned long*) {
    auto src = kitems::storage::read<uint32_t>(components[{KILN_SLOT_INVENTORY(job.r.slot), kHashInventory}].data(),
                                               KILN_SLOT_INDEX(job.r.slot) * 12);
    auto& target = components[{101, kHashInventory}];
    auto& source = components[{KILN_SLOT_INVENTORY(job.r.slot), kHashInventory}];
    if (move_no_room) {
        *out = {};
        out->status = KILN_ITEMS_NO_ROOM;
        CHECK(src == 123 || src == late_item);
        return true;
    }
    uint32_t count = kitems::storage::read<uint32_t>(source.data(), KILN_SLOT_INDEX(job.r.slot) * 12 + 4);
    std::memcpy(target.data(), source.data() + KILN_SLOT_INDEX(job.r.slot) * 12, 12);
    std::memset(source.data() + KILN_SLOT_INDEX(job.r.slot) * 12, 0, 12);
    *out = {};
    out->status = KILN_ITEMS_DONE;
    out->done = count;
    out->stacks = 1;
    CHECK(src == 123 || src == late_item);
    return true;
}
void abandon_tx(uint8_t*) {}
NoteLease::~NoteLease() = default;
void NoteLease::begin(const Access&, const KilnEntity*, uint32_t) {}
void NoteLease::end(const Access&) {}
bool read_pages(const Access&, uint32_t entity, PageSet* out, bool* initialized) {
    *out = {};
    auto setup = components.find({entity, kHashInventorySetup});
    if (setup == components.end()) {
        if (initialized)
            *initialized = false;
        return false;
    }
    if (initialized)
        *initialized = setup->second[83] != 0;
    for (unsigned i = 0; i < 16; ++i) {
        uint32_t page = kitems::storage::read<uint32_t>(setup->second.data(), i * 4);
        if (!page)
            break;
        auto inv = components.find({page, kHashInventory});
        if (inv == components.end())
            return false;
        auto& p = out->p[out->n];
        p.entity = page;
        out->cat[out->n++] = 4;
        for (unsigned cell = 0; cell < 8; ++cell)
            p.s[cell] = {KILN_SLOT_ID(page, cell), kitems::storage::read<uint32_t>(inv->second.data(), cell * 12),
                         kitems::storage::read<uint32_t>(inv->second.data(), cell * 12 + 4),
                         kitems::storage::read<uint32_t>(inv->second.data(), cell * 12 + 8)};
    }
    return true;
}
} // namespace kitems
namespace {
uintptr_t server_override = 0; // another world than the program's: a stale access
uintptr_t KILN_CALL server() { return server_override ? server_override : game_world(); }
uintptr_t server_world_now() { return server(); }
bool KILN_CALL on_tick() { return true; }
// the client guard's first read faults (a hardware-style SEH exception, as a bad read in the guard would raise)
bool KILN_CALL on_tick_faults() {
    RaiseException(0xC0000005u, 0, 0, nullptr);
    return true;
}
KilnGamedataApi fake_gamedata{};
int64_t authored_slots = 40;
KilnResult KILN_CALL find_player(uint32_t section, KilnStr key, KilnGdEntry* out) {
    CHECK(section == KILN_GD_TEMPLATES && key.len == 36);
    out->id = 7;
    return KILN_OK;
}
KilnResult KILN_CALL get_default(uint32_t section, uint32_t id, KilnStr path, KilnContentValue* current,
                                 KilnContentValue* original) {
    CHECK(section == KILN_GD_TEMPLATES && id == 7 &&
          std::string(path.ptr, path.len) == "InventorySetup.genericSlotCount");
    current->type = original->type = KILN_CV_INT;
    current->i = 128;
    original->i = authored_slots;
    return KILN_OK;
}
KilnCapsApi fake_caps{};
const void* KILN_CALL service(KilnStr name, uint32_t) {
    if (fake_caps.header.size && std::string(name.ptr, name.len) == KILN_CAPS_SERVICE)
        return &fake_caps;
    return fake_gamedata.header.size && std::string(name.ptr, name.len) == KILN_GAMEDATA_SERVICE ? &fake_gamedata
                                                                                                 : nullptr;
}
void KILN_CALL stage_callback(uint32_t kind, void* user) {
    auto calls = static_cast<unsigned*>(user);
    ++*calls;
    CHECK(kind == KIS_EVENT_BATCH || kind == KIS_STAGE_PARKED || kind == KIS_STAGE_RESTORED);
    if (kind != KIS_EVENT_BATCH) {
        auto& event = kitems::model.events.back();
        CHECK(event.target && components.count({event.target, kHashInventorySetup}));
        bool unlocked = false;
        std::thread probe([&] {
            if (kitems::storage_mu.try_lock()) {
                unlocked = true;
                kitems::storage_mu.unlock();
            }
        });
        probe.join();
        CHECK(unlocked);
    }
}
unsigned returns_called = 0;
void KILN_CALL returned_callback(const KilnStorageReturnResult* result, void*) {
    ++returns_called;
    CHECK(result->status == KILN_ITEMS_DONE && result->done == 5 && result->kept == 0);
}
void service_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    fake_api.size = sizeof fake_api;
    fake_api.server_world = &server;
    fake_api.on_tick_thread = &on_tick;
    fake_api.service = &service;
    kitems::api = &fake_api;
    kitems::resolve_main_baseline();
    CHECK(kitems::main_baseline == 5 && !kitems::baseline_authored);
    fake_gamedata.header = {sizeof fake_gamedata, 1};
    fake_gamedata.find = &find_player;
    fake_gamedata.get = &get_default;
    kitems::resolve_main_baseline();
    CHECK(kitems::main_baseline == 5 && kitems::baseline_authored);
    authored_slots = 57;
    kitems::resolve_main_baseline();
    CHECK(kitems::main_baseline == 8 && kitems::baseline_authored);
    authored_slots = 0;
    kitems::resolve_main_baseline();
    CHECK(kitems::main_baseline == 5 && !kitems::baseline_authored);
    fake_gamedata = {};
    kitems::model = Model{};
    kitems::enabled = true;
    kitems::stage_point = true;
    kitems::detail = "ready";
    uint32_t handle = 0;
    KilnStorageDef d{};
    d.size = sizeof d;
    d.slots = 9;
    d.key = {"mod:bag", 7};
    d.filter.size = sizeof d.filter;
    CHECK(kitems::register_storage(10, &d, &handle) == KILN_OK && handle == 1);
    uint32_t holder = 99;
    CHECK(kitems::holder(10, handle, 1, &holder) == KILN_ERR_NOT_FOUND && holder == 0);
    unsigned calls = 0;
    uint64_t last = 99;
    CHECK(kitems::bind(0, &stage_callback, &calls, &last) == KILN_OK && last == 0);
    CHECK(kitems::bind(1, nullptr, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);
    auto join = kitems::model.join(0, 55, {}, 123, 1);
    KilnStorageWitness w{};
    w.size = sizeof w;
    CHECK(kitems::witness_of(1, 0, &w) == KILN_ERR_UNAVAILABLE);
    CHECK(kitems::witness_of(0, 0, &w) == KILN_OK && w.join == join && w.witness == 123);
    KilnStorageDoc doc{};
    doc.size = sizeof doc;
    doc.source = KIS_SOURCE_NEW;
    doc.account = 55;
    CHECK(kitems::restore(0, 0, join, &doc) == KILN_OK);
    CHECK(kitems::restore(0, 0, join, &doc) == KILN_ERR_INVALID_ARGUMENT);
    kitems::model.applied(0, 1);
    kitems::model.mark_built(0, "mod:bag", 2000, {2001, 2002});
    KilnStorageState s{};
    s.size = sizeof s;
    CHECK(kitems::state(11, handle, 1, &s) == KILN_ERR_NOT_FOUND);
    CHECK(kitems::state(10, handle, 1, &s) == KILN_OK && s.status == KIS_STATE_READY && s.pages == 2 &&
          s.holder == 2000);
    CHECK(kitems::set_ref(10, handle, 1, 13, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kitems::set_ref(10, handle, 1, 14, 9) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kitems::set_ref(10, handle, 1, 14, 8) == KILN_OK);
    CHECK(kitems::refs.size() == 1);
    uint32_t count = 0;
    CHECK(kitems::list(1, nullptr, 0, &count) == KILN_ERR_BUFFER_TOO_SMALL && count == 1);
    CHECK(kitems::list(1, &s, 1, &count) == KILN_OK && s.handle == handle);
    auto tag = kitems::model.begin_batch(7, 8, 1);
    kitems::model.capture(0, 234, {}, false, 0);
    kitems::model.complete();
    KilnStorageFrozenBatch b{};
    b.size = sizeof b;
    CHECK(kitems::take(0, tag, &b, nullptr, 0, nullptr, 0, nullptr, 0) == KILN_ERR_BUFFER_TOO_SMALL &&
          b.capture_count == 1 && b.saves_seq == 7);
    KilnStorageCapture capture{};
    capture.size = sizeof capture;
    CHECK(kitems::take(0, tag, &b, &capture, 1, nullptr, 0, nullptr, 0) == KILN_OK && capture.witness == 234);
    CHECK(kitems::release(1, tag) == KILN_ERR_UNAVAILABLE);
    CHECK(kitems::release(0, tag) == KILN_OK);
    CHECK(kitems::take(0, tag, &b, &capture, 1, nullptr, 0, nullptr, 0) == KILN_ERR_NOT_FOUND);
    Entry parked = kitems::entry_for("mod:bag", KIS_ENTRY_PARKED, 64, KIS_PARK_UNREGISTERED);
    KilnStorageRecord record{};
    record.slot = 0;
    record.length = 8;
    record.item = 123;
    record.count = 5;
    Record raw{};
    raw.slot = 0;
    raw.item = 123;
    raw.count = 5;
    auto wire = wire_record(raw);
    std::memcpy(record.data, wire.data(), wire.size());
    parked.records.push_back(record);
    kitems::model.players.at(0).entries.push_back(parked);
    uint64_t return_ticket = 0;
    CHECK(kitems::return_parked(10, 1, {"mod:bag", 7}, 2, nullptr, nullptr, &return_ticket) ==
          KILN_ERR_INVALID_ARGUMENT);
    CHECK(kitems::return_parked(10, 1, {"mod:bag", 7}, 100, &returned_callback, nullptr, &return_ticket) == KILN_OK &&
          return_ticket);
    CHECK(kitems::return_parked(10, 1, {"mod:bag", 7}, 100, nullptr, nullptr, &return_ticket) == KILN_ERR_UNAVAILABLE);
    components[{100, kHashInventorySetup}].assign(84, 0);
    uint32_t target_page = 101;
    std::memcpy(components[{100, kHashInventorySetup}].data(), &target_page, 4);
    components[{100, kHashInventorySetup}][64] = 4;
    components[{100, kHashInventorySetup}][81] = 8;
    components[{100, kHashInventorySetup}][83] = 1;
    components[{101, kHashInventory}].assign(96, 0);
    Access access{};
    access.storage = game_storage();
    E.tx_size = 16;
    std::unique_lock service_lock(kitems::storage_mu);
    kitems::return_post(access, service_lock);
    CHECK(kitems::returns.size() == 1 && kitems::returns.front().phase == 1);
    auto& pending = kitems::returns.front();
    KilnStorageState listed[2]{};
    listed[0].size = sizeof listed[0];
    CHECK(kitems::list(1, listed, 2, &count) == KILN_OK && count == 2 && listed[0].status == KIS_STATE_READY &&
          listed[1].status == KIS_STATE_PARKED && listed[1].holder == pending.holder.entity && listed[1].holder != 0 &&
          listed[1].handle == 0 && !std::strcmp(listed[0].key, listed[1].key));
    kitems::return_moves(access);
    CHECK(kitems::list(1, listed, 2, &count) == KILN_OK && count == 2);
    kitems::return_post(access, service_lock);
    CHECK(kitems::returns.empty());
    CHECK(kitems::list(1, listed, 2, &count) == KILN_OK && count == 1);
    CHECK(kitems::storage::read<uint32_t>(components[{101, kHashInventory}].data(), 0) == 123);
    kitems::deliver_returns();
    kitems::deliver_returns();
    CHECK(returns_called == 1);
    KilnItemsStorageStatus status{};
    status.size = sizeof status;
    CHECK(kitems::status(&status) == KILN_OK && status.storage && status.persist && status.stage_point &&
          status.registrations == 1);
    kitems::off(KILN_CAP_REASON_SYMBOL_MISSING, "characters/struct.equip_last mismatch");
    CHECK(kitems::status(&status) == KILN_OK && !status.storage && status.reason == KILN_CAP_REASON_SYMBOL_MISSING &&
          std::strstr(status.detail, "equip_last"));
    kitems::storage_reset();
    CHECK(kitems::model.bound() && kitems::model.players.empty() && kitems::model.registrations.size() == 1);
    // Owner-revoke queues native-only retirement; actual freeze/hint/delete happens at Post.
    kitems::enabled = true;
    auto rejoin = kitems::model.join(0, 55, {}, 123, 1, KIS_WITNESS_EXTRA_MAIN_PAGES);
    kitems::model.applied(0, 1);
    CHECK(kitems::model.players.at(0).witness.flags ==
          (KIS_WITNESS_READ | KIS_WITNESS_APPLIED | KIS_WITNESS_EXTRA_MAIN_PAGES));
    CHECK(kitems::restore(0, 0, rejoin, &doc) == KILN_OK);
    Holder live;
    CHECK(create_holder(access, 1, 9, &live));
    kitems::model.mark_built(0, "mod:bag", live.entity, live.pages);
    uint32_t live_stack[]{123, 5, 0};
    std::memcpy(components[{live.pages[0], kHashInventory}].data(), live_stack, 12);
    kitems::storage_owner_retiring(10, nullptr);
    CHECK(!kitems::model.registrations.count("mod:bag") && components.count({live.entity, kHashInventorySetup}) &&
          kitems::parks.size() == 1);
    auto& parked_player = kitems::model.players.at(0);
    const auto hints_before = calls;
    CHECK(kitems::park_holder(access, 0, rejoin, "mod:bag", KIS_PARK_UNREGISTERED, true, service_lock));
    CHECK(calls == hints_before + 1 && !components.count({live.entity, kHashInventorySetup}) &&
          parked_player.holders.empty() && parked_player.entries.size() == 1 &&
          parked_player.entries[0].records.size() == 1);
    auto saved_tag = kitems::model.begin_batch(9, 9, 2);
    kitems::model.capture(0, 456, parked_player.entries, false, 0);
    CHECK(kitems::model.flag_leaving(saved_tag, 0, rejoin));
    kitems::model.complete();
    Frozen saved_copy;
    CHECK(kitems::model.take(saved_tag, &saved_copy) == KILN_OK && saved_copy.entries.size() == 1);
    CHECK(kitems::register_storage(10, &d, &handle) == KILN_ERR_REVOKED);
    kitems::parks.clear();
    CHECK(kitems::storage_work());
    // A held document copy remains parked beside a usable registered empty holder.
    kitems::parks.clear();
    kitems::refs.clear();
    CHECK(kitems::register_storage(11, &d, &handle) == KILN_OK);
    auto held_join = kitems::model.join(0, 55, {}, 789, 3);
    KilnStorageEntry held{};
    held.size = sizeof held;
    held.kind = KIS_ENTRY_PARKED;
    held.slots = 9;
    held.reason = KIS_PARK_RETURNED;
    held.count = 1;
    std::strcpy(held.key, "mod:bag");
    doc.entry_count = 1;
    doc.record_count = 1;
    doc.entries = &held;
    doc.records = &record;
    CHECK(kitems::restore(0, 0, held_join, &doc) == KILN_OK);
    kitems::model.applied(0, 1);
    KilnWorldApi fake_world{};
    fake_world.header = {sizeof fake_world, 1};
    fake_world.game_wrap_info = +[](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        return KILN_OK;
    };
    kitems::world_api = &fake_world;
    kitems::death_before_wrap = 1;
    kitems::death_after_wrap = 2;
    kitems::structural_access = access;
    const auto f_cmap = kiln::gate::functions::items::componentMapFind::set_fake(
        [](void*, const void*) -> void* {
            static uint16_t index = 0;
            return &index;
        });
    service_lock.unlock();
    kitems::post(nullptr, nullptr);
    s.size = sizeof s;
    CHECK(kitems::state(11, handle, 1, &s) == KILN_OK && s.status == KIS_STATE_READY && s.holder && s.parked == 1 &&
          s.stacks == 0);
    unsigned held_events = 0;
    for (const auto& e : kitems::model.events)
        if (e.kind == KIS_EVENT_PARKED && e.reason == KIS_PARK_RETURNED) {
            ++held_events;
            CHECK(e.handle == handle && e.target == 0 && e.stacks == 1);
        }
    CHECK(held_events == 1 && kitems::model.players.at(0).entries.size() == 1 &&
          kitems::model.players.at(0).entries[0].row.reason == KIS_PARK_RETURNED);
    auto before_repeat = kitems::model.events.size();
    kitems::post(nullptr, nullptr);
    CHECK(kitems::model.events.size() == before_repeat);
    kitems::world_api = nullptr;
    kitems::storage_reset();
}

// ---- review: the per-key parked bound, held reasons, housekeeping events, the guard and callback lifetimes ----
unsigned review_hints = 0;
std::vector<KilnStorageEvent> hint_events;
void (*review_hook)(uint32_t kind) = nullptr;
void KILN_CALL review_stage(uint32_t kind, void* user) {
    ++*static_cast<unsigned*>(user);
    if (kind != KIS_EVENT_BATCH && !kitems::model.events.empty())
        hint_events.push_back(kitems::model.events.back());
    if (review_hook)
        review_hook(kind);
}
KilnStorageRecord review_record(uint16_t slot, uint32_t item, uint16_t count) {
    Record r{};
    r.slot = static_cast<uint8_t>(slot);
    r.item = item;
    r.count = count;
    auto wire = wire_record(r);
    KilnStorageRecord k{};
    k.slot = slot;
    k.item = item;
    k.count = count;
    k.length = static_cast<uint8_t>(wire.size());
    std::memcpy(k.data, wire.data(), wire.size());
    return k;
}
KilnStorageEntry review_entry(const char* key, uint32_t kind, uint32_t slots, uint32_t reason, uint32_t first,
                              uint32_t count) {
    KilnStorageEntry e{};
    e.size = sizeof e;
    e.kind = kind;
    std::snprintf(e.key, sizeof e.key, "%s", key);
    e.slots = slots;
    e.reason = reason;
    e.first = first;
    e.count = count;
    std::fill(std::begin(e.refs), std::end(e.refs), uint16_t(KIS_REF_NONE));
    return e;
}
KilnStorageDoc review_doc(uint64_t account, uint32_t source, KilnStorageEntry* entries, uint32_t entry_count,
                          KilnStorageRecord* records, uint32_t record_count) {
    KilnStorageDoc d{};
    d.size = sizeof d;
    d.source = source;
    d.account = account;
    d.entries = entries;
    d.entry_count = entry_count;
    d.records = records;
    d.record_count = record_count;
    return d;
}
uint32_t review_register(KilnOwner owner, const char* key, uint32_t slots) {
    KilnStorageDef d{};
    d.size = sizeof d;
    d.slots = slots;
    d.key = {key, std::strlen(key)};
    d.filter.size = sizeof d.filter;
    uint32_t handle = 0;
    CHECK(kitems::register_storage(owner, &d, &handle) == KILN_OK && handle);
    return handle;
}
void review_player(uint32_t entity) {
    auto& setup = components[{entity, kHashInventorySetup}];
    setup.assign(84, 0);
    setup[80] = 1;
    setup[83] = 1;
    components[{entity, kHashSlotSelection}].assign(216, 0);
}
std::vector<KilnStorageEvent> events_after(uint64_t seq, const char* key, uint32_t kind, uint32_t player = 0) {
    std::vector<KilnStorageEvent> out;
    for (const auto& e : kitems::model.events)
        if (e.seq > seq && e.kind == kind && !std::strcmp(e.key, key) && (!player || e.player == player))
            out.push_back(e);
    return out;
}
const KilnStorageState* review_row(const KilnStorageState* rows, uint32_t count, const char* key) {
    for (uint32_t i = 0; i < count; ++i)
        if (!std::strcmp(rows[i].key, key))
            return &rows[i];
    return nullptr;
}
void retire_life_one(uint32_t kind) {
    if (kind != KIS_STAGE_RESTORED || std::strcmp(kitems::model.events.back().key, "life:one"))
        return;
    review_hook = nullptr;
    // another thread may retire an owner while the model mutex is released around the hint; nothing may reuse the
    // erased registration's memory before Post continues, so a kept map iterator would fault on the poison
    kitems::storage_owner_retiring(50, nullptr);
}
void review_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    kitems::storage_reset();
    kitems::model = Model{};
    kitems::enabled = true;
    kitems::stage_point = true;
    kitems::garbage.clear();
    kitems::returned.clear();
    CHECK(kitems::bind(0, &review_stage, &review_hints, nullptr) == KILN_OK);
    KilnWorldApi fake_world{};
    fake_world.header = {sizeof fake_world, 1};
    fake_world.game_wrap_info = +[](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        return KILN_OK;
    };
    kitems::world_api = &fake_world;
    kitems::death_before_wrap = 1;
    kitems::death_after_wrap = 2;
    Access access{};
    access.items = fake_registry;
    access.storage = game_storage();
    access.ctx = reinterpret_cast<void*>(2);
    access.job = reinterpret_cast<void*>(3);
    for (int i = 0; i < A_COUNT; ++i)
        access.acc[i] = i == A_SETUP ? kHashInventorySetup : i == A_INVENTORY ? kHashInventory : kHashSlotSelection;
    kitems::structural_access = access;
    const auto f_cmap = kiln::gate::functions::items::componentMapFind::set_fake(
        [](void*, const void*) -> void* {
            static uint16_t index = 0;
            return &index;
        });
    item_bytes[E.item_flags] = 0;

    // 1. A live storage of 64 stacks and a held bag of the same key; the mod unloads. The held bag keeps its reason,
    //    the live records join it in free cells up to 64, the rest is quarantined, and nothing comes back by itself.
    review_player(1);
    review_register(20, "mod:bag", 64);
    auto join0 = kitems::model.join(0, 55, {}, 1, 1);
    KilnStorageRecord held_record = review_record(0, 123, 5);
    KilnStorageEntry held_entry = review_entry("mod:bag", KIS_ENTRY_PARKED, 9, KIS_PARK_RETURNED, 0, 1);
    auto doc0 = review_doc(55, KIS_SOURCE_SERVER, &held_entry, 1, &held_record, 1);
    CHECK(kitems::restore(0, 0, join0, &doc0) == KILN_OK);
    kitems::model.applied(0, 1);
    kitems::post(nullptr, nullptr);
    CHECK(kitems::model.players.at(0).holders.count("mod:bag") == 1);
    const Holder live = kitems::model.players.at(0).holders.at("mod:bag");
    CHECK(live.pages.size() == 8);
    for (size_t page = 0; page < live.pages.size(); ++page)
        for (uint32_t cell = 0; cell < 8; ++cell) {
            uint32_t stack[]{123, static_cast<uint32_t>(1 + page * 8 + cell), 0};
            std::memcpy(components[{live.pages[page], kHashInventory}].data() + cell * 12, stack, 12);
        }
    kitems::storage_owner_retiring(20, nullptr);
    {
        // a capture between the unload and the next Post already obeys the bound
        std::vector<Entry> frozen;
        EntityRef ref{1, 0, 0, 0, game_world(), nullptr};
        std::lock_guard lock(kitems::storage_mu);
        CHECK(kitems::freeze(kitems::model.players.at(0), nullptr, kitems::bindings.data(), &ref, &frozen));
        unsigned parked_entries = 0, parked = 0, full = 0;
        for (const auto& e : frozen) {
            if (e.row.kind == KIS_ENTRY_PARKED && !std::strcmp(e.row.key, "mod:bag")) {
                ++parked_entries;
                parked += static_cast<unsigned>(e.records.size());
                CHECK(e.row.reason == KIS_PARK_RETURNED);
            }
            if (e.row.kind == KIS_ENTRY_QUARANTINE)
                for (const auto& r : e.records)
                    full += r.reason == 6;
        }
        CHECK(parked_entries == 1 && parked == 64 && full == 1);
    }
    kitems::post(nullptr, nullptr);
    {
        const auto& entries = kitems::model.players.at(0).entries;
        unsigned parked_entries = 0, total = 0, full = 0;
        std::set<unsigned> cells;
        for (const auto& e : entries) {
            total += static_cast<unsigned>(e.records.size());
            if (e.row.kind == KIS_ENTRY_PARKED) {
                ++parked_entries;
                CHECK(e.row.reason == KIS_PARK_RETURNED && e.records.size() == 64 && e.records[0].count == 5);
                for (const auto& r : e.records)
                    cells.insert(r.slot);
            } else
                for (const auto& r : e.records)
                    full += r.reason == 6;
        }
        CHECK(parked_entries == 1 && cells.size() == 64 && full == 1 && total == 65);
        CHECK(kitems::model.players.at(0).holders.empty() && !components.count({live.entity, kHashInventorySetup}));
    }
    KilnStorageState rows[8]{};
    rows[0].size = sizeof rows[0];
    uint32_t count = 0;
    CHECK(kitems::list(1, rows, 8, &count) == KILN_OK);
    auto bag = review_row(rows, count, "mod:bag");
    CHECK(bag && bag->status == KIS_STATE_PARKED && bag->parked == 64 && bag->quarantined == 1);
    KilnItemsStorageStatus overall{};
    overall.size = sizeof overall;
    CHECK(kitems::status(&overall) == KILN_OK && overall.parked == 64 && overall.quarantined == 1);
    auto bag_again = review_register(21, "mod:bag", 64);
    kitems::post(nullptr, nullptr);
    kitems::post(nullptr, nullptr);
    KilnStorageState state{};
    state.size = sizeof state;
    CHECK(kitems::state(21, bag_again, 1, &state) == KILN_OK && state.status == KIS_STATE_READY && state.stacks == 0 &&
          state.parked == 64 && state.quarantined == 1);

    // 2. Hot reload: the old owner retires and the key is registered again before the next Post. Tearing down the old
    //    holder is housekeeping (handle 0, Target = the old holder); the new holder's RESTORED is public.
    review_player(2);
    review_register(30, "mod:pack", 8);
    auto join1 = kitems::model.join(1, 66, {}, 5, 1);
    auto doc1 = review_doc(66, KIS_SOURCE_NEW, nullptr, 0, nullptr, 0);
    CHECK(kitems::restore(0, 1, join1, &doc1) == KILN_OK);
    kitems::model.applied(1, 2);
    kitems::post(nullptr, nullptr);
    const Holder pack = kitems::model.players.at(1).holders.at("mod:pack");
    uint32_t pack_stack[]{123, 3, 0};
    std::memcpy(components[{pack.pages[0], kHashInventory}].data(), pack_stack, 12);
    kitems::storage_owner_retiring(30, nullptr);
    auto pack_again = review_register(31, "mod:pack", 8);
    auto before = kitems::model.last_event();
    kitems::post(nullptr, nullptr);
    auto parked_events = events_after(before, "mod:pack", KIS_EVENT_PARKED, 2);
    CHECK(parked_events.size() == 1 && parked_events[0].handle == 0 && parked_events[0].target == pack.entity);
    auto restored_events = events_after(before, "mod:pack", KIS_EVENT_RESTORED, 2);
    CHECK(!restored_events.empty() && restored_events[0].handle == pack_again && restored_events[0].target &&
          restored_events[0].target != pack.entity);
    CHECK(kitems::state(31, pack_again, 2, &state) == KILN_OK && state.stacks == 1 && state.parked == 0);

    // 3. A live copy of a key no mod registered: one public PARKED (Target 0) at the first restore, never two.
    review_player(3);
    auto join2 = kitems::model.join(2, 77, {}, 9, 1);
    KilnStorageRecord gone_record = review_record(0, 123, 2);
    KilnStorageEntry gone_entry = review_entry("gone:bag", KIS_ENTRY_LIVE, 8, 0, 0, 1);
    auto doc2 = review_doc(77, KIS_SOURCE_SERVER, &gone_entry, 1, &gone_record, 1);
    CHECK(kitems::restore(0, 2, join2, &doc2) == KILN_OK);
    kitems::model.applied(2, 3);
    before = kitems::model.last_event();
    kitems::post(nullptr, nullptr);
    auto gone_events = events_after(before, "gone:bag", KIS_EVENT_PARKED);
    CHECK(gone_events.size() == 1 && gone_events[0].target == 0 && gone_events[0].handle == 0 &&
          gone_events[0].reason == KIS_PARK_UNREGISTERED && gone_events[0].stacks == 1);
    rows[0].size = sizeof rows[0];
    CHECK(kitems::list(3, rows, 8, &count) == KILN_OK);
    auto gone = review_row(rows, count, "gone:bag");
    CHECK(gone && gone->status == KIS_STATE_PARKED && gone->parked == 1 && gone->holder == 0);

    // 4. Its parked return: the temporary holder's RESTORED and PARKED are housekeeping (handle 0, Target set).
    uint64_t ticket = 0;
    CHECK(kitems::return_parked(60, 3, {"gone:bag", 8}, 100, nullptr, nullptr, &ticket) == KILN_OK && ticket);
    before = kitems::model.last_event();
    kitems::post(nullptr, nullptr);
    auto temp_restored = events_after(before, "gone:bag", KIS_EVENT_RESTORED);
    CHECK(temp_restored.size() == 1 && temp_restored[0].handle == 0 && temp_restored[0].target);
    kitems::storage_program(access);
    before = kitems::model.last_event();
    kitems::post(nullptr, nullptr);
    auto temp_parked = events_after(before, "gone:bag", KIS_EVENT_PARKED);
    CHECK(temp_parked.size() == 1 && temp_parked[0].handle == 0 && temp_parked[0].target == temp_restored[0].target);

    // 5. The guard keeps refusing when one tracked page cannot be read (the game may already have removed it).
    kitems::model.mark_built(2, "fake:bag", 9001, {9002});
    kitems::client_actions.clear();
    ClientActionLayout action{};
    action.offset = 0;
    action.version = 32;
    action.consumed = 0;
    action.size = 32;
    action.refs = {4};
    kitems::client_actions.push_back(action);
    kitems::input_size = 40;
    kitems::consumed_size = 4;
    auto& input = components[{2, kitems::hash_name("PlayerInput")}];
    input.assign(40, 0);
    uint32_t version = 5, target_page = kitems::model.players.at(1).holders.at("mod:pack").pages[0], consumed = 4;
    std::memcpy(input.data() + 32, &version, 4);
    std::memcpy(input.data() + 4, &target_page, 4);
    auto& used = components[{2, kitems::hash_name("ServerConsumedPlayerInput")}];
    used.assign(4, 0);
    std::memcpy(used.data(), &consumed, 4);
    kitems::guard_client_inputs(server() + E.world_storage);
    std::memcpy(&consumed, components[{2, kitems::hash_name("ServerConsumedPlayerInput")}].data(), 4);
    CHECK(consumed == 5 && kitems::enabled);
    kitems::enabled = true;
    kitems::model.players.at(2).holders.erase("fake:bag");
    kitems::client_actions.clear();

    // 5b. A fault in the client guard (kiln.gate.functions' after subscriber on gameplay/DeliverEvents) stays in it: storage
    //     turns off (no more moves or captures) and the subscriber is never left by a fault, which would drop it and
    //     leave storage on with nothing refusing client actions on its pages.
    {
        fake_api.on_tick_thread = &on_tick_faults;
        KilnCallFrame frame{};
        frame.gpr[0] = server() + E.world_storage;
        KilnGameFuncCall call{};
        call.size = sizeof call;
        call.frame = &frame;
        kiln::gate::functions::gameplay::deliverEvents::AfterEvent ev(&call);
        bool escaped = false;
        try {
            kitems::on_deliver_events_after(ev);
        } catch (...) {
            escaped = true;
        }
        fake_api.on_tick_thread = &on_tick;
        CHECK(!escaped && !kitems::enabled);
        kitems::enabled = true;
    }

    // 6. A callback that retires the owner of the key being built (and registers another) must not break the pass.
    review_player(4);
    review_register(50, "life:one", 8);
    auto life_two = review_register(51, "life:two", 8);
    auto join3 = kitems::model.join(3, 88, {}, 11, 1);
    auto doc3 = review_doc(88, KIS_SOURCE_NEW, nullptr, 0, nullptr, 0);
    CHECK(kitems::restore(0, 3, join3, &doc3) == KILN_OK);
    kitems::model.applied(3, 4);
    review_hook = &retire_life_one;
    kitems::post(nullptr, nullptr);
    review_hook = nullptr;
    kitems::post(nullptr, nullptr);
    kitems::post(nullptr, nullptr);
    CHECK(kitems::state(51, life_two, 4, &state) == KILN_OK && state.status == KIS_STATE_READY);
    CHECK(!kitems::model.players.at(3).holders.count("life:one") && kitems::model.players.at(3).holders.count("life:two"));

    // 6b. Clearing a storage's reference never clears a reference the player has since pointed at another cell.
    const uint64_t bag_cell = KILN_SLOT_ID(5555, 2);
    std::memcpy(components[{4, kHashSlotSelection}].data() + 14 * 8, &bag_cell, 8);
    CHECK(kitems::set_ref(51, life_two, 4, 14, KIS_REF_CLEAR) == KILN_OK);
    kitems::storage_program(access);
    uint64_t selected = 0;
    std::memcpy(&selected, components[{4, kHashSlotSelection}].data() + 14 * 8, 8);
    CHECK(selected == bag_cell);
    CHECK(kitems::set_ref(51, life_two, 4, 14, 3) == KILN_OK);
    kitems::storage_program(access);
    std::memcpy(&selected, components[{4, kHashSlotSelection}].data() + 14 * 8, 8);
    const auto& life_holder = kitems::model.players.at(3).holders.at("life:two");
    CHECK(selected == KILN_SLOT_ID(life_holder.pages[0], 3) && life_holder.refs[KIS_REF_ARROW] == 3);
    CHECK(kitems::set_ref(51, life_two, 4, 14, KIS_REF_CLEAR) == KILN_OK);
    kitems::storage_program(access);
    std::memcpy(&selected, components[{4, kHashSlotSelection}].data() + 14 * 8, 8);
    CHECK(selected == 0 && kitems::model.players.at(3).holders.at("life:two").refs[KIS_REF_ARROW] == KIS_REF_NONE);

    // A hosted server can register the storage before the mod item. Keep its exact bytes through repeated
    // Posts and a capture, then rebuild it once when the item becomes available.
    {
        review_player(5);
        const auto handle = review_register(52, "late:bag", 1);
        const auto join = kitems::model.join(4, 99, {}, 12, 1);
        auto record = review_record(0, late_item, 1);
        record.flags = record.data[7] = 63; // level, durability, liquid, appearance, upgrades and socket
        for (auto size : option_sizes)
            for (unsigned i = 0; i < size; ++i) {
                record.data[record.length] = record.length;
                ++record.length;
            }
        record.level = record.data[8];
        auto entry = review_entry("late:bag", KIS_ENTRY_LIVE, 1, 0, 0, 1);
        auto doc = review_doc(99, KIS_SOURCE_SERVER, &entry, 1, &record, 1);
        CHECK(kitems::restore(0, 4, join, &doc) == KILN_OK);
        kitems::model.applied(4, 5);
        kitems::post(nullptr, nullptr);
        const auto after_build = kitems::model.events.back().seq;
        const auto logged = storage_logs.size();
        for (int n = 0; n < 99; ++n) {
            ++kitems::step;
            kitems::post(nullptr, nullptr);
        }
        CHECK(late_item_lookups == 2); // one confirmation, then wait for a change in registry size
        CHECK(registry_reads > 0 && registry_reads <= 4);
        CHECK(events_after(after_build, "late:bag", KIS_EVENT_PARKED, 5).empty());
        CHECK(events_after(after_build, "late:bag", KIS_EVENT_RESTORED, 5).empty());
        CHECK(storage_logs.size() == logged);
        CHECK(kitems::state(52, handle, 5, &state) == KILN_OK && state.parked == 1 &&
              state.quarantined == 0 && state.stacks == 0);
        std::vector<Entry> frozen;
        EntityRef ref{5, 0, 0, 0, game_world(), nullptr};
        CHECK(kitems::freeze(kitems::model.players.at(4), nullptr, kitems::bindings.data(), &ref, &frozen));
        CHECK(std::count_if(frozen.begin(), frozen.end(), [&](const Entry& e) {
            return !std::strcmp(e.row.key, "late:bag") && e.row.kind == KIS_ENTRY_PARKED &&
                   e.row.reason < KIS_PARK_HELD && e.records.size() == 1 && e.records[0].length == record.length &&
                   !std::memcmp(e.records[0].data, record.data, record.length);
        }) == 1);
        // Traits now resolve, but the insert's second lookup can miss. Retry once even if the count
        // stays constant. No event, record loss or duplicate restore between the two attempts.
        late_item_registered = true;
        refuse_lookup = late_item_lookups + 2;
        ++kitems::step;
        kitems::post(nullptr, nullptr);
        CHECK(late_item_lookups == refuse_lookup);
        CHECK(kitems::state(52, handle, 5, &state) == KILN_OK && state.parked == 1 &&
              state.quarantined == 0 && state.stacks == 0);
        CHECK(events_after(after_build, "late:bag", KIS_EVENT_PARKED, 5).empty());
        CHECK(events_after(after_build, "late:bag", KIS_EVENT_RESTORED, 5).empty());
        kitems::step += 25;
        kitems::post(nullptr, nullptr);
        ++kitems::step;
        kitems::post(nullptr, nullptr);
        CHECK(events_after(after_build, "late:bag", KIS_EVENT_RESTORED, 5).size() == 1);
        CHECK(kitems::state(52, handle, 5, &state) == KILN_OK && state.stacks == 1 &&
              state.parked == 0 && state.quarantined == 0);
    }

    // Several missing rows produce one accurate event. Structurally invalid records never enter a retry.
    {
        review_player(6);
        late_item_registered = false;
        const auto handle = review_register(53, "late:many", 4);
        const auto join = kitems::model.join(5, 100, {}, 13, 1);
        KilnStorageRecord records[]{review_record(0, late_item, 1), review_record(1, late_item, 2),
                                    review_record(2, late_item, 0), review_record(3, 0, 1)};
        auto entry = review_entry("late:many", KIS_ENTRY_LIVE, 4, 0, 0, 4);
        auto doc = review_doc(100, KIS_SOURCE_SERVER, &entry, 1, records, 4);
        CHECK(kitems::restore(0, 5, join, &doc) == KILN_OK);
        kitems::model.applied(5, 6);
        const auto before_build = kitems::model.last_event();
        kitems::post(nullptr, nullptr);
        const auto parked = events_after(before_build, "late:many", KIS_EVENT_PARKED, 6);
        CHECK(parked.size() == 1 && parked[0].stacks == 2 && parked[0].items == 3 &&
              parked[0].reason == KIS_PARK_UNREGISTERED);
        CHECK(kitems::state(53, handle, 6, &state) == KILN_OK && state.parked == 2 && state.quarantined == 2);
        late_item_registered = true;
        CHECK(kitems::unpark(0, 6, {"late:many", 9}) == KILN_OK);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::state(53, handle, 6, &state) == KILN_OK && state.parked == 0 && state.stacks == 2 &&
              state.quarantined == 2);
    }

    // Extra equipment (dev.33): Kiln itself returns the item of a slot whose mod went away to the backpack (no mod
    // callback). A full backpack keeps it parked and is tried again after 250 steps, logged once; an item that cannot
    // be rebuilt waits for the item registry, without a temporary inventory every 250 steps; a registered slot whose
    // item definition is still missing keeps the item for itself and takes it back when the definition arrives.
    {
        late_item_registered = false;
        move_no_room = false;
        const auto callbacks = kitems::returned.size();
        auto equipment_doc = [](uint64_t account, KilnStorageEntry* entry, KilnStorageRecord* record) {
            auto doc = review_doc(account, KIS_SOURCE_SERVER, entry, 1, record, 1);
            doc.flags = KIS_DOC_PAIRED;
            return doc;
        };
        auto logs_with = [](size_t from, const char* a, const char* b) {
            return std::count_if(storage_logs.begin() + static_cast<ptrdiff_t>(from), storage_logs.end(),
                                 [&](const std::string& l) {
                                     return l.find(a) != std::string::npos && l.find(b) != std::string::npos;
                                 });
        };
        auto parked_of = [](uint32_t player, const char* key) -> uint32_t {
            KilnStorageState rows[8]{};
            rows[0].size = sizeof rows[0];
            uint32_t n = 0;
            CHECK(kitems::list(player, rows, 8, &n) == KILN_OK);
            const auto* row = review_row(rows, n, key);
            return row ? row->parked : 0;
        };
        // a. registered slot, item definition not loaded yet
        review_player(7);
        const auto charm = review_register(54, "eq:_e1.charm", 1);
        const auto join_a = kitems::model.join(6, 101, {}, 14, 1);
        auto charm_record = review_record(0, late_item, 1);
        auto charm_entry = review_entry("eq:_e1.charm", KIS_ENTRY_LIVE, 1, 0, 0, 1);
        auto doc_a = equipment_doc(101, &charm_entry, &charm_record);
        CHECK(kitems::restore(0, 6, join_a, &doc_a) == KILN_OK);
        kitems::model.applied(6, 7);
        // b. a removed mod's slot holding that mod's own item
        review_player(8);
        const auto join_b = kitems::model.join(7, 102, {}, 15, 1);
        auto lamp_record = review_record(0, late_item, 1);
        auto lamp_entry = review_entry("gone:_e1.lamp", KIS_ENTRY_LIVE, 1, 0, 0, 1);
        auto doc_b = equipment_doc(102, &lamp_entry, &lamp_record);
        CHECK(kitems::restore(0, 7, join_b, &doc_b) == KILN_OK);
        kitems::model.applied(7, 8);
        // c. a removed mod's slot holding a known item, the backpack full
        review_player(9);
        const auto join_c = kitems::model.join(8, 103, {}, 16, 1);
        auto ring_record = review_record(0, 123, 1);
        auto ring_entry = review_entry("gone:_e1.ring", KIS_ENTRY_LIVE, 1, 0, 0, 1);
        auto doc_c = equipment_doc(103, &ring_entry, &ring_record);
        CHECK(kitems::restore(0, 8, join_c, &doc_c) == KILN_OK);
        kitems::model.applied(8, 9);
        components[{101, kHashInventory}].assign(96, 0);
        const auto logged = storage_logs.size();
        kitems::post(nullptr, nullptr);
        const auto start = kitems::step;
        CHECK(logs_with(logged, "equipment: returning", "gone:_e1.ring") == 1);
        CHECK(logs_with(logged, "equipment: returning", "gone:_e1.lamp") == 1);
        CHECK(logs_with(logged, "cannot be rebuilt", "gone:_e1.lamp") == 1);
        CHECK(logs_with(logged, "equipment:", "eq:_e1.charm") == 0);
        CHECK(kitems::returns.size() == 1 && kitems::returns.front().key == "gone:_e1.ring" &&
              kitems::returns.front().phase == 1 && kitems::returns.front().equipment_return);
        CHECK(kitems::state(54, charm, 7, &state) == KILN_OK && state.parked == 1 && state.stacks == 0);
        CHECK(parked_of(8, "gone:_e1.lamp") == 1);
        CHECK(kitems::model.players.at(7).equipment_retry.at("gone:_e1.lamp").registry == 1u);
        move_no_room = true;
        kitems::storage_program(access);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::returns.empty() && parked_of(9, "gone:_e1.ring") == 1);
        CHECK(kitems::model.players.at(8).equipment_retry.at("gone:_e1.ring").at == start + 250);
        const auto quiet = storage_logs.size();
        const auto created = creates;
        for (int n = 0; n < 10; ++n) {
            kitems::step += 24;
            kitems::post(nullptr, nullptr);
            CHECK(kitems::returns.empty());
        }
        CHECK(creates == created && storage_logs.size() == quiet);
        kitems::step = start + 250;
        const auto before_retry = kitems::model.last_event();
        kitems::post(nullptr, nullptr); // the ring again; the lamp still has nothing to be rebuilt with
        CHECK(events_after(before_retry, "gone:_e1.lamp", KIS_EVENT_RETURNED).empty());
        CHECK(kitems::returns.size() == 1 && kitems::returns.front().key == "gone:_e1.ring" && creates > created);
        const auto ring_created = creates; // its temporary holder and pages; the lamp built nothing
        move_no_room = false;
        kitems::storage_program(access);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::returns.empty() && parked_of(9, "gone:_e1.ring") == 0);
        CHECK(kitems::storage::read<uint32_t>(components[{101, kHashInventory}].data(), 0) == 123);
        CHECK(!kitems::model.players.at(8).equipment_retry.count("gone:_e1.ring"));
        CHECK(logs_with(quiet, "equipment: returning", "") == 0);
        CHECK(logs_with(quiet, "equipment: returned 1 item(s)", "gone:_e1.ring") == 1);
        CHECK(creates == ring_created && parked_of(8, "gone:_e1.lamp") == 1);
        // The definitions load (the registry grows): the registered slot keeps its own item, the lamp goes home.
        late_item_registered = true;
        kitems::step = start + 500;
        kitems::post(nullptr, nullptr);
        CHECK(kitems::state(54, charm, 7, &state) == KILN_OK && state.parked == 0 && state.stacks == 1);
        CHECK(kitems::returns.size() == 1 && kitems::returns.front().key == "gone:_e1.lamp");
        kitems::storage_program(access);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::returns.empty() && parked_of(8, "gone:_e1.lamp") == 0);
        CHECK(kitems::storage::read<uint32_t>(components[{101, kHashInventory}].data(), 0) == late_item);
        CHECK(logs_with(quiet, "equipment: returned 1 item(s)", "gone:_e1.lamp") == 1);
        CHECK(logs_with(logged, "equipment:", "eq:_e1.charm") == 0);
        CHECK(kitems::model.players.at(7).equipment_retry.empty() && kitems::model.players.at(8).equipment_retry.empty());
        CHECK(kitems::returned.size() == callbacks); // Kiln's own returns queue no mod callback
    }

    // 6e. Logged out: the game takes the character with its holders and pages away, the entry stays for 250 steps. In that
    //     time the storage's mod unloads (every server stop, a reload) and a parked return is under way. Neither may
    //     turn storage off: the player who is still here keeps every item, and the last save still captures it.
    {
        const auto new_player = [&](uint32_t slot, uint64_t account) {
            review_player(slot + 1);
            const auto join = kitems::model.join(slot, account, {}, 100 + slot, 1);
            auto doc = review_doc(account, KIS_SOURCE_NEW, nullptr, 0, nullptr, 0);
            CHECK(kitems::restore(0, slot, join, &doc) == KILN_OK);
            kitems::model.applied(slot, slot + 1);
        };
        const auto log_out = [&](uint32_t slot) { // what the game removes: the character and everything it owns
            std::set<uint32_t> gone_entities{slot + 1};
            for (const auto& [key, h] : kitems::model.players.at(slot).holders) {
                gone_entities.insert(h.entity);
                gone_entities.insert(h.pages.begin(), h.pages.end());
            }
            for (auto i = components.begin(); i != components.end();)
                i = gone_entities.count(i->first.first) ? components.erase(i) : std::next(i);
        };
        review_register(61, "leave:bag", 8);
        new_player(10, 110);
        new_player(11, 111);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::model.players.at(10).holders.count("leave:bag") &&
              kitems::model.players.at(11).holders.count("leave:bag"));
        uint32_t stack[]{123, 7, 0};
        std::memcpy(components[{kitems::model.players.at(11).holders.at("leave:bag").pages[0], kHashInventory}].data(),
                    stack, 12);
        log_out(10);
        const auto quiet = storage_logs.size();
        kitems::guard_client_inputs(server() + E.world_storage);
        CHECK(storage_logs.size() == quiet); // an ordinary logout is no warning
        before = kitems::model.last_event();
        kitems::storage_owner_retiring(61, nullptr);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled);
        CHECK(!kitems::model.players.at(10).holders.count("leave:bag") &&
              events_after(before, "leave:bag", KIS_EVENT_PARKED, 11).empty());
        const auto stays = events_after(before, "leave:bag", KIS_EVENT_PARKED, 12);
        CHECK(stays.size() == 1 && stays[0].items == 7);
        CHECK(kitems::model.players.at(11).entries.size() == 1 &&
              kitems::model.players.at(11).entries[0].records.size() == 1 &&
              kitems::model.players.at(11).entries[0].records[0].count == 7);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::garbage.empty());

        // the same player's items on their way back when it logs out (phase 2, then a second player in phase 1):
        // the temporary ~return/ holder is removed from the player's holders and queued through garbage cleanly.
        const auto has_temp_holder = [](uint32_t slot) {
            for (const auto& [k, h] : kitems::model.players.at(slot).holders)
                if (k.rfind("~return/", 0) == 0)
                    return true;
            return false;
        };
        uint64_t leaver_ticket = 0;
        CHECK(kitems::return_parked(62, 12, {"leave:bag", 9}, 100, nullptr, nullptr, &leaver_ticket) == KILN_OK);
        kitems::post(nullptr, nullptr);
        CHECK(has_temp_holder(11));
        kitems::storage_program(access);
        CHECK(kitems::returns.size() == 1 && kitems::returns.front().phase == 2);
        log_out(11);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::returns.empty() && !has_temp_holder(11) && kitems::garbage.size() == 1);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::garbage.empty());
        CHECK(!kitems::returned.empty() && kitems::returned.back().result.status == KILN_ITEMS_DROPPED);

        new_player(12, 112);
        auto p12_parked = entry_for("leave:bag", KIS_ENTRY_PARKED, 8, KIS_PARK_UNREGISTERED);
        p12_parked.records.push_back(review_record(0, 123, 5));
        kitems::model.players.at(12).entries.push_back(p12_parked);
        uint64_t phase1_ticket = 0;
        CHECK(kitems::return_parked(62, 13, {"leave:bag", 9}, 100, nullptr, nullptr, &phase1_ticket) == KILN_OK);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::returns.size() == 1 && kitems::returns.front().phase == 1 && has_temp_holder(12));
        log_out(12);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::returns.empty() && !has_temp_holder(12) && kitems::garbage.size() == 1);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::garbage.empty());
        CHECK(!kitems::returned.empty() && kitems::returned.back().result.status == KILN_ITEMS_DROPPED);
    }

    // 7. A character read at a join that does not parse: storage goes off (a layout mismatch, with a caps reason) and
    //    the slot's previous character keeps nothing a new occupant of the slot could use or pair.
    std::vector<uint8_t> character(0x5500);
    character[S.layout.main_pages] = 17;
    const auto old_holder = kitems::model.players.at(1).holders.at("mod:pack").entity;
    kitems::after_read(1, character.data());
    CHECK(!kitems::enabled && (kitems::model.players.at(1).witness.flags & KIS_WITNESS_LEFT) &&
          kitems::model.players.at(1).holders.empty() && kitems::garbage_contains(old_holder) &&
          kitems::detail.find("characters/struct") != std::string::npos);

    kitems::enabled = true;
    kitems::world_api = nullptr;
    kitems::storage_reset();
}
std::vector<std::string> caps_reported;
KilnResult KILN_CALL record_caps(KilnOwner, KilnStr name, uint32_t, uint32_t, KilnStr) {
    caps_reported.emplace_back(name.ptr, name.len);
    return KILN_OK;
}
// items.storage.client belongs to the managed kiln:storage mirror; the native service must not report it as well.
KilnPlayersApi fake_players{};
bool leaving_player_gone = false;
KilnResult KILN_CALL leaving_player_get(KilnEntity entity, KilnPlayer* out) {
    if (leaving_player_gone || entity != 1)
        return KILN_ERR_NOT_FOUND;
    out->state = KILN_PLAYER_LEAVING;
    return KILN_OK;
}
// A pre-create gate denial is the only failure with proof that no native mutation ran.
void holder_retry_tests() {
    kitems::storage_reset();
    kitems::model = Model{};
    kitems::enabled = true;
    CHECK(kitems::bind(0, &review_stage, &review_hints, nullptr) == KILN_OK);
    KilnWorldApi world{};
    world.header = {sizeof world, 1};
    world.game_wrap_info = +[](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        return KILN_OK;
    };
    kitems::world_api = &world;
    kitems::death_before_wrap = 1;
    kitems::death_after_wrap = 2;
    const auto f_cmap = kiln::gate::functions::items::componentMapFind::set_fake(
        [](void*, const void*) -> void* {
            static uint16_t index = 0;
            return &index;
        });
    auto prepare = [&] {
        kitems::structural_access.storage = game_storage();
        review_player(1);
        auto join = kitems::model.join(0, 55, {}, 19, 1);
        auto entry = review_entry("retry:bag", KIS_ENTRY_PARKED, 9, KIS_PARK_HELD, 0, 1);
        auto record = review_record(0, 123, 5);
        auto doc = review_doc(55, KIS_SOURCE_SERVER, &entry, 1, &record, 1);
        CHECK(kitems::restore(0, 0, join, &doc) == KILN_OK);
        kitems::model.applied(0, 1);
        return join;
    };
    review_register(80, "retry:bag", 9);
    prepare();
    auto before = creates;
    auto contents = entries_hash(kitems::model.players.at(0).entries);
    gate_refusals = 1;
    kitems::post(nullptr, nullptr);
    CHECK(kitems::enabled && creates == before && kitems::model.players.at(0).holders.empty());
    CHECK(entries_hash(kitems::model.players.at(0).entries) == contents);
    kitems::post(nullptr, nullptr);
    CHECK(kitems::enabled && creates == before + 3 && kitems::model.players.at(0).holders.count("retry:bag"));
    kitems::post(nullptr, nullptr);
    CHECK(creates == before + 3); // no duplicate holder

    // A second denial consumes the single retry; no busy loop or native work.
    kitems::storage_reset();
    prepare();
    before = creates;
    gate_refusals = 2;
    kitems::post(nullptr, nullptr);
    CHECK(kitems::enabled);
    kitems::post(nullptr, nullptr);
    CHECK(!kitems::enabled && creates == before);
    kitems::post(nullptr, nullptr);
    CHECK(creates == before);
    gate_refusals = 0;

    // Access/world switched under a pending retry: fail closed before any native call.
    kitems::enabled = true;
    kitems::storage_reset();
    prepare();
    before = creates;
    gate_refusals = 1;
    kitems::post(nullptr, nullptr);
    CHECK(kitems::enabled && creates == before);
    uint8_t other_bytes[16]{};
    void* other_registry = other_bytes + 8;
    std::memcpy(other_bytes, &other_registry, sizeof other_registry);
    kitems::structural_access.storage = other_bytes;
    kitems::post(nullptr, nullptr);
    CHECK(!kitems::enabled && creates == before && kitems::model.players.at(0).holders.empty());
    CHECK(kitems::detail.find("world/access changed") != std::string::npos);
    gate_refusals = 0;

    // Unload and world reset cancel pending work; a reused slot is a new join, not the old retry.
    kitems::enabled = true;
    kitems::storage_reset();
    const auto old_join = prepare();
    gate_refusals = 1;
    kitems::post(nullptr, nullptr);
    kitems::storage_cancel_owner(80);
    before = creates;
    kitems::post(nullptr, nullptr);
    CHECK(creates == before);
    kitems::storage_reset();
    CHECK(!kitems::structural_access.storage && kitems::model.players.empty());
    kitems::post(nullptr, nullptr);
    CHECK(creates == before);
    review_register(81, "retry:bag", 9);
    CHECK(prepare() != old_join);
    kitems::post(nullptr, nullptr);
    CHECK(kitems::enabled && creates == before + 3);
    // Failure after a native call is ambiguous, even when known-id cleanup reports success.
    // Keep persisted held/quarantine rows, witness/revision pairing, and another valid holder untouched.
    struct FailureCase {
        unsigned nth, lookup;
        uint32_t raw;
        bool fault, mutate, cleanup_fault;
        uint8_t cleanup_raw;
        const char* stage;
    };
    const FailureCase cases[]{
        {1, 0, 0, false, true, false, 1, "root-create"},
        {1, 0, 1, false, false, false, 1, "root-create"},
        {1, 0, UINT32_MAX, false, false, false, 1, "root-create"},
        {1, 0, 0, true, true, false, 1, "root-create"},
        {3, 0, 0, false, true, false, 7, "page-create"},
        {3, 0, 0, true, true, false, 1, "page-create"},
        {3, 0, 0, false, false, false, 0, "page-create"},
        {3, 0, 0, false, false, true, 1, "page-create"},
        {0, 1, 0, false, false, false, 1, "setup-lookup"},
        {0, 2, 0, false, false, false, 1, "setup-lookup"},
        {0, 3, 0, false, false, false, 1, "setup-lookup"},
        {0, 4, 0, false, false, false, 1, "setup-copy"},
    };
    readonly_setup = VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    CHECK(readonly_setup);
    DWORD old_protection = 0;
    CHECK(VirtualProtect(readonly_setup, 4096, PAGE_READONLY, &old_protection));
    for (const auto& c : cases) {
        std::printf("  holder failure: %s nth=%u lookup=%u raw=%u fault=%d cleanup_raw=%u cleanup_fault=%d\n",
                    c.stage, c.nth, c.lookup, c.raw, c.fault, c.cleanup_raw, c.cleanup_fault);
        kitems::storage_reset();
        kitems::enabled = true;
        prepare();
        auto& p = kitems::model.players.at(0);
        p.paired = true;
        p.revision = 61;
        auto quarantined = entry_for("retry:bag", KIS_ENTRY_QUARANTINE, 9, 0);
        auto record = review_record(2, 123, 2);
        record.reason = KIS_QUARANTINE_COUNT;
        quarantined.records.push_back(record);
        p.entries.push_back(quarantined);
        Holder unrelated;
        CHECK(create_holder(kitems::structural_access, 1, 8, &unrelated));
        p.holders.emplace("other:valid", unrelated);
        const auto unrelated_setup = components.at({unrelated.entity, kHashInventorySetup});
        const auto unrelated_page = components.at({unrelated.pages[0], kHashInventory});
        const auto witness_before = p.witness;
        const auto persisted = entries_hash(p.entries);
        const auto snapshot = components;
        before = creates;
        create_fail_at = c.nth ? creates + c.nth : 0;
        create_raw = c.raw;
        create_fault = c.fault;
        mutate_before_failure = c.mutate;
        destroy_fault = c.cleanup_fault;
        destroy_raw = c.cleanup_raw;
        setup_lookup_mode = c.lookup;
        kitems::post(nullptr, nullptr);
        CHECK(!kitems::enabled && p.holders.size() == 1 && p.holders.at("other:valid").entity == unrelated.entity);
        CHECK(entries_hash(p.entries) == persisted && p.paired && p.revision == 61 &&
              p.witness.witness == witness_before.witness && p.witness.join == witness_before.join);
        CHECK(components.at({unrelated.entity, kHashInventorySetup}) == unrelated_setup &&
              components.at({unrelated.pages[0], kHashInventory}) == unrelated_page);
        CHECK(kitems::detail.find(std::string("stage=") + c.stage) != std::string::npos);
        CHECK(kitems::detail.find("cleanup=") != std::string::npos);
        // #135: the one log line / capability text must name the native outcome and raw result
        CHECK(kitems::detail.find(" native=") != std::string::npos && kitems::detail.find(" raw=") != std::string::npos);
        CHECK(std::any_of(storage_logs.begin(), storage_logs.end(), [&](const std::string& line) {
            return line.find(std::string("stage=") + c.stage) != std::string::npos;
        }));
        const auto failed_creates = creates;
        kitems::post(nullptr, nullptr);
        CHECK(creates == failed_creates && creates == before + (c.nth ? c.nth : 3));
        create_fail_at = 0;
        create_fault = mutate_before_failure = destroy_fault = false;
        destroy_raw = 1;
        setup_lookup_mode = 0;
        components = snapshot; // only the fake ECS; never a game world
    }
    CHECK(VirtualFree(readonly_setup, 0, MEM_RELEASE));
    readonly_setup = nullptr;
    kitems::world_api = nullptr;
    kitems::storage_reset();
}

// ---- kiln#135: items/CreateEntity, PideFromRecord's context and an EntityRef take the World, not its storage ----
// Fuzen777's hosted world (client 5d9ef2f140b8, dev.31 beta 1): stage=root-create native=fault raw=0
// native_error=0xc0000005, before anything existed. The old adapter handed items/CreateEntity the storage; the
// wrapper adds world.storage itself, so the game read world + 2 * world.storage. Same on a dedicated server: no lab
// ever built a holder, because no player joins a lab.
void world_convention_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    kitems::storage_reset();
    kitems::model = Model{};
    kitems::enabled = true;
    kitems::stage_point = true;
    kitems::garbage.clear();
    kitems::returned.clear();
    CHECK(kitems::bind(0, &review_stage, &review_hints, nullptr) == KILN_OK);
    Access a{};
    a.storage = game_storage();
    a.ctx = reinterpret_cast<void*>(2);
    a.job = reinterpret_cast<void*>(3);
    for (int i = 0; i < A_COUNT; ++i)
        a.acc[i] = i == A_SETUP ? kHashInventorySetup : i == A_INVENTORY ? kHashInventory : kHashSlotSelection;
    CreateDesc d{};
    std::memcpy(d.guid, default_inventory_guid, 16);
    d.flags = 4;
    uint8_t setup[84]{};
    uint32_t owner = 1;
    ComponentDesc cs[]{{kHashInventorySetup, 0, setup, 84}, {0xd7361788u, 0, &owner, 4}};
    d.components = cs;
    d.count = 2;

    // 1. The old call, the storage where the World goes: the game's fault, through the same guard, nothing created.
    const auto creates_before = creates;
    const NativeCall old_call = make(reinterpret_cast<uintptr_t>(game_storage()), &d);
    std::printf("  #135 old call: native=%s raw=%u native_error=0x%08x\n",
                old_call.error ? "fault" : "returned", old_call.value, old_call.error);
    CHECK(old_call.called && old_call.value == 0 && old_call.error == kGfFaultError && creates == creates_before);

    // 1b. SEH fault capture on remove(), clear_holder_references(), and reference_write() (only_from / fault paths).
    destroy_fault = true;
    NativeCall remove_call{};
    CHECK(!remove(game_storage(), 9999, &remove_call) && remove_call.called && remove_call.value == 0 &&
          remove_call.error == kGfFaultError);
    destroy_fault = false;
    {
        namespace gf = kiln::gate::functions;
        Holder ref_h;
        ref_h.entity = 7100;
        ref_h.pages = {7101};
        components[{1, kHashSlotSelection}].assign(216, 0);
        const uint64_t slot_from = KILN_SLOT_ID(7101, 2);
        const uint64_t slot_other = KILN_SLOT_ID(7202, 1);
        const uint64_t slot_new = KILN_SLOT_ID(7303, 0);
        std::memcpy(components[{1, kHashSlotSelection}].data() + 14 * 8, &slot_from, 8);
        const std::vector<uint32_t> empty_from;
        const std::vector<uint32_t> wrong_from{9999};
        const std::vector<uint32_t> match_from{7101};
        CHECK(reference_write(a, 1, 14, slot_new, false, &empty_from));
        CHECK(kitems::storage::read<uint64_t>(components[{1, kHashSlotSelection}].data(), 14 * 8) == slot_from);
        CHECK(reference_write(a, 1, 14, slot_new, false, &wrong_from));
        CHECK(kitems::storage::read<uint64_t>(components[{1, kHashSlotSelection}].data(), 14 * 8) == slot_from);
        CHECK(reference_write(a, 1, 14, slot_new, false, &match_from));
        CHECK(kitems::storage::read<uint64_t>(components[{1, kHashSlotSelection}].data(), 14 * 8) == slot_new);
        std::memcpy(components[{1, kHashSlotSelection}].data() + 14 * 8, &slot_other, 8);
        {
            const auto f_wo = gf::items::writeOther::set_fake(
                [](void*, void*, void*, uint64_t, uint32_t, uint8_t) -> void* {
                    RaiseException(0xe0000015, 0, 0, nullptr);
                    return nullptr;
                });
            CHECK(!reference_write(a, 1, 14, slot_new));
        }
        g_fake_write_other = gf::items::writeOther::set_fake(
            [](void* out, void* st, void* tr, uint64_t acc, uint32_t e, uint8_t fl) -> void* {
                return write_other(static_cast<PtrSize*>(out), st, tr, acc, e, fl);
            });
        {
            const auto f_gc = gf::world::getComponent::set_fake(
                [](void*, void*, uint32_t, uint32_t) -> void* {
                    RaiseException(0xe0000016, 0, 0, nullptr);
                    return nullptr;
                });
            CHECK(!clear_holder_references(game_world(), 1, ref_h));
        }
        g_fake_get_component = gf::world::getComponent::set_fake(
            [](void* out, void* w, uint32_t h, uint32_t e) -> void* {
                return get(static_cast<PtrSize*>(out), reinterpret_cast<uintptr_t>(w), h, e);
            });
        components[{1, kHashSlotSelection}].assign(216, 0);
    }

    // 2. The adapter now hands it the World: root and pages are built.
    Holder h;
    HolderBuild build;
    CHECK(create_holder(a, 1, 9, &h, &build) && build.stage == HolderStage::None && h.pages.size() == 2 &&
          creates == creates_before + 3);

    // 3. A storage that is not the live server world's: refused before any native call, and not retryable.
    server_override = game_world() + 0x10000;
    Holder refused;
    HolderBuild refused_build;
    CHECK(!create_holder(a, 1, 9, &refused, &refused_build) && refused_build.stage == HolderStage::World &&
          !refused_build.native.called && !refused_build.retryable() && creates == creates_before + 3 &&
          !refused.entity);
    server_override = 0;

    // 4. PIDE stacks: a reference naming the World freezes them (the game's own reference from CapturesDone does);
    //    one naming the storage faults inside the converter's guard and the freeze fails closed.
    Holder held;
    held.entity = 7000;
    held.slots = 8;
    held.pages = {7001};
    uint32_t pide_stack[]{123, 1, 5000};
    components[{7001, kHashInventory}].assign(96, 0);
    std::memcpy(components[{7001, kHashInventory}].data(), pide_stack, 12);
    const auto converts_before = converts;
    EntityRef game_ref{1, 0, 0, 0, game_world(), nullptr};
    Entry frozen;
    CHECK(freeze_holder(held, nullptr, nullptr, &game_ref, &frozen) && frozen.records.size() == 1 &&
          converts == converts_before + 1);
    EntityRef storage_ref{1, 0, 0, 0, reinterpret_cast<uintptr_t>(game_storage()), nullptr};
    Entry not_frozen;
    CHECK(!freeze_holder(held, nullptr, nullptr, &storage_ref, &not_frozen));
    components.erase({7001, kHashInventory});
    if (h.entity)
        CHECK(destroy_holder(a, &h));

    // 5. Post with a program access from another world than the server's: off, no native call, and it says so.
    KilnWorldApi fake_world_api{};
    fake_world_api.header = {sizeof fake_world_api, 1};
    fake_world_api.game_wrap_info = +[](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = KILN_WRAP_OK;
        return KILN_OK;
    };
    kitems::world_api = &fake_world_api;
    kitems::death_before_wrap = 1;
    kitems::death_after_wrap = 2;
    const auto f_cmap = kiln::gate::functions::items::componentMapFind::set_fake(
        [](void*, const void*) -> void* {
            static uint16_t index = 0;
            return &index;
        });
    review_player(1);
    review_register(90, "world:bag", 9);
    auto join = kitems::model.join(0, 55, {}, 31, 1);
    auto doc = review_doc(55, KIS_SOURCE_NEW, nullptr, 0, nullptr, 0);
    CHECK(kitems::restore(0, 0, join, &doc) == KILN_OK);
    kitems::model.applied(0, 1);
    kitems::structural_access = a;
    server_override = game_world() + 0x10000;
    const auto destroys_before = destroys;
    kitems::post(nullptr, nullptr);
    CHECK(!kitems::enabled && creates == creates_before + 3 && destroys == destroys_before &&
          kitems::model.players.at(0).holders.empty() &&
          kitems::detail.find("is not the server world's") != std::string::npos &&
          kitems::detail.find("no native call") != std::string::npos);
    server_override = 0;

    // 6. The same join with the access of the live server world: the holder is built at the first Post.
    kitems::enabled = true;
    kitems::storage_reset();
    review_register(91, "world:pack", 9);
    join = kitems::model.join(0, 55, {}, 32, 1);
    CHECK(kitems::restore(0, 0, join, &doc) == KILN_OK);
    kitems::model.applied(0, 1);
    kitems::structural_access = a;
    kitems::post(nullptr, nullptr);
    if (!kitems::enabled)
        std::printf("  #135 post: %s\n", kitems::detail.c_str());
    CHECK(kitems::enabled && kitems::model.players.at(0).holders.count("world:pack") == 1);
    kitems::world_api = nullptr;
    kitems::storage_reset();
    kitems::model = Model{};
}

// The leave timeout: a leaving player whose entity still exists keeps its holders past 250 steps (the game's leave save
// can still capture it); once the entity is gone they go, and the slot is marked left.
void leave_timeout_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    kitems::api = &fake_api;
    kitems::world_api = nullptr;
    kitems::model = Model{};
    kitems::garbage.clear();
    kitems::enabled = true;
    kitems::baseline_authored = true;
    fake_players.get = &leaving_player_get;
    kitems::players_api = &fake_players;
    uint32_t handle = 0;
    KilnStorageDef d{};
    d.size = sizeof d;
    d.slots = 8;
    d.key = {"mod:bag", 7};
    d.filter.size = sizeof d.filter;
    CHECK(kitems::model.register_def(10, d, &handle) == KILN_OK);
    kitems::model.join(0, 55, {}, 1, 1);
    kitems::model.applied(0, 1);
    kitems::model.mark_built(0, "mod:bag", 4100, {4101});
    components[{1, kHashInventorySetup}].assign(84, 0);
    kitems::storage_pre(1000); // LEAVING: the leave starts here
    CHECK(kitems::model.players.at(0).leaving && kitems::garbage.empty());
    kitems::storage_pre(1300); // past 250 steps, the entity still exists: kept
    CHECK(kitems::garbage.empty() && kitems::model.players.at(0).holders.count("mod:bag") &&
          !(kitems::model.players.at(0).witness.flags & KIS_WITNESS_LEFT));
    components.erase({1, kHashInventorySetup});
    leaving_player_gone = true;
    kitems::storage_pre(1302); // the entity is gone: torn down
    CHECK(kitems::garbage.size() == 1 && kitems::model.players.at(0).holders.empty() &&
          (kitems::model.players.at(0).witness.flags & KIS_WITNESS_LEFT));
    kitems::garbage.clear();
    kitems::players_api = nullptr;
    leaving_player_gone = false;
}
// Carried pairs through storage.cpp's own hooks, no game: a capture of slot 0 whose conversions the fake game makes as
// docs/re/player-storage.md "Carried pairs" reads them (worn records into the character's optionals, list records into
// the vector the page walker grows by one before each), then the same character read at a join in the next world, whose
// PideFromRecord calls build new item entities (worn records from a temporary list, list records in place). What it
// proves: the two scopes, the address-to-place mapping, one place per record across capture and join, the carried_map
// row and its refusals. What it cannot: that the game calls these hooks in this order (carried_sigdb_test.py checks the
// call sites statically on both builds; a real capture and join need the server lab).
namespace carried_fixture {
uint8_t player_records[16 * 0x40]{};
KilnResult KILN_CALL players_status(KilnPlayersStatus* out) {
    out->records = 1;
    out->server_players = reinterpret_cast<uintptr_t>(player_records);
    return KILN_OK;
}
Record rec(uint8_t slot, uint32_t item, uint16_t count = 1, uint8_t level = 0) {
    Record r;
    r.slot = slot;
    r.item = item;
    r.count = count;
    if (level) {
        r.present[0] = true;
        r.options[0] = {level};
    }
    return r;
}
// A character struct as the game fills it, and the record vector it owns.
struct Character {
    std::vector<uint8_t> bytes = std::vector<uint8_t>(0x5500);
    std::vector<uint8_t> list = std::vector<uint8_t>(248 * 56);
    uint64_t len = 0;
    Character() { sync(); }
    void sync() {
        const uint8_t* p = list.data();
        uint64_t cap = 248;
        std::memcpy(bytes.data() + S.layout.list, &p, 8);
        std::memcpy(bytes.data() + S.layout.list + 8, &len, 8);
        std::memcpy(bytes.data() + S.layout.list + 16, &cap, 8);
    }
    uint8_t* worn(unsigned i) { return bytes.data() + S.layout.equip0 + i * S.layout.equip_stride; }
    void wear(unsigned i, const Record& r) {
        CHECK(memory_from_record(r, worn(i)));
        worn(i)[56] = 1;
    }
    uint8_t* grow(const Record& r) { // the page walker: one more element, then the conversion writes it
        ++len;
        sync();
        auto at = list.data() + (len - 1) * 56;
        CHECK(memory_from_record(r, at));
        return at;
    }
    void pages(uint32_t main_first, uint32_t main_count, uint32_t extra_first, uint32_t extra_count) {
        bytes[S.layout.main_pages] = 5;
        bytes[S.layout.extra_pages] = extra_count ? 1 : 0;
        std::memcpy(bytes.data() + S.layout.main_pages + 4, &main_first, 4);
        std::memcpy(bytes.data() + S.layout.main_pages + 8, &main_count, 4);
        std::memcpy(bytes.data() + S.layout.extra_pages + 4, &extra_first, 4);
        std::memcpy(bytes.data() + S.layout.extra_pages + 8, &extra_count, 4);
    }
};
struct Call {
    KilnCallFrame frame{};
    uint64_t stack[4]{};
    KilnGameFuncCall call{};
    Call() {
        call.size = sizeof call;
        call.frame = &frame;
        frame.stack = stack;
    }
};
void converted(void* record, uint32_t item, uint32_t entity, bool ok = true) {
    Result8 result{};
    result.error = ok ? 0 : 1;
    uint32_t stack[3]{item, 1, entity};
    Call c;
    c.frame.gpr[0] = reinterpret_cast<uintptr_t>(&result);
    c.frame.gpr[1] = reinterpret_cast<uintptr_t>(record);
    c.frame.gpr[2] = reinterpret_cast<uintptr_t>(stack);
    kiln::gate::functions::items::recordFromStack::Event ev(&c.call);
    on_record_from_stack(ev);
}
void built(const void* record, uint32_t entity) {
    Call c;
    c.frame.gpr[0] = reinterpret_cast<uintptr_t>(record);
    c.frame.rax = entity;
    kiln::gate::functions::items::pideFromRecord::Event ev(&c.call);
    on_pide_from_record(ev);
}
// The game's characters/Capture of slot 0: `body` converts, as the game would between the hook's entry and return.
template <class F> void capture(Character& ch, F&& body, bool ok = true) {
    Result8 result{};
    result.error = ok ? 0 : 1;
    EntityRef entity{1, 0, 0, 0, 0, nullptr};
    Call c;
    c.frame.gpr[0] = reinterpret_cast<uintptr_t>(&result);
    c.frame.gpr[1] = reinterpret_cast<uintptr_t>(ch.bytes.data());
    c.stack[2] = reinterpret_cast<uintptr_t>(&entity);
    kiln::gate::functions::characters::capture::BeforeEvent before(&c.call);
    on_capture_before(before);
    body();
    kiln::gate::functions::characters::capture::AfterEvent after(&c.call);
    on_capture_after(after);
}
// The game's characters/JoinApply of slot 0: the read fills `ch`, then `body` builds the item entities.
template <class F> void join(Character& ch, F&& body, bool applied = true) {
    Result8 result{}, read{};
    Call c;
    c.frame.gpr[0] = reinterpret_cast<uintptr_t>(&result);
    c.frame.gpr[3] = 0; // slot 0
    kiln::gate::functions::characters::joinApply::BeforeEvent before(&c.call);
    on_join_apply_before(before);
    Call r;
    r.frame.gpr[0] = reinterpret_cast<uintptr_t>(&read);
    r.frame.gpr[1] = reinterpret_cast<uintptr_t>(ch.bytes.data());
    kiln::gate::functions::characters::read::AfterEvent after_read(&r.call);
    on_read_after(after_read);
    body();
    result.error = applied ? 0 : 1;
    kiln::gate::functions::characters::joinApply::AfterEvent after(&c.call);
    on_join_apply_after(after);
}
struct Got {
    KilnResult rc = KILN_ERR_NOT_FOUND;
    KilnCarriedMap map{};
    std::vector<KilnCarriedPair> pairs;
};
Got get(uint32_t kind, uint64_t id, KilnOwner owner = 0) {
    Got g;
    g.map.size = sizeof g.map;
    g.rc = kitems::carried_map(owner, kind, id, &g.map, nullptr, 0);
    if (g.rc != KILN_ERR_BUFFER_TOO_SMALL && g.rc != KILN_OK)
        return g;
    g.pairs.resize(g.map.pair_count);
    for (auto& p : g.pairs)
        p.size = sizeof p;
    g.rc = kitems::carried_map(owner, kind, id, &g.map, g.pairs.data(), static_cast<uint32_t>(g.pairs.size()));
    return g;
}
const KilnCarriedPair* at(const Got& g, uint32_t place, uint32_t index) {
    for (const auto& p : g.pairs)
        if (p.place == place && p.index == index)
            return &p;
    return nullptr;
}
} // namespace carried_fixture

void carried_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    using namespace carried_fixture;
    kitems::storage_reset();
    kitems::model = Model{};
    kitems::enabled = true;
    kitems::stage_point = true;
    kitems::carried_on = true;
    kitems::baseline_authored = true;
    kitems::saves_api = nullptr;
    CHECK(kitems::bind(0, &review_stage, &review_hints, nullptr) == KILN_OK);
    KilnPlayersApi players{};
    players.header = {sizeof players, 1};
    players.status = &players_status;
    kitems::players_api = &players;
    kitems::player_stride = 0x40;
    kitems::account_offset = 0;
    kitems::id_offset = 8;
    const uint64_t account = 55;
    std::memcpy(player_records, &account, 8);
    std::array<uint8_t, 16> id{};
    for (uint8_t i = 0; i < 16; ++i)
        player_records[8 + i] = id[i] = static_cast<uint8_t>(0xa0 + i);

    // The saved character: worn ordinals 2 and 7, two identical swords in main slots 0 and 1, a stack of 20 with no
    // item entity, two backpack records.
    const Record w2 = rec(0, 0x100, 1, 5), w7 = rec(1, 0x200, 1, 3), sword0 = rec(0, 0x300, 1, 4), sword1 = rec(1, 0x300, 1, 4),
                 heap = rec(9, 0x400, 20), bag0 = rec(2, 0x500), bag1 = rec(3, 0x600, 1, 1);
    Character a;
    kitems::model.join(0, account, id, 1, 1);
    kitems::model.applied(0, 1);
    converted(a.worn(2), 0x100, 999); // a conversion outside any capture: never counted
    capture(a, [&] {
        a.wear(2, w2);
        converted(a.worn(2), 0x100, 11);
        a.wear(7, w7);
        converted(a.worn(7), 0x200, 12);
        converted(a.grow(sword0), 0x300, 21);
        converted(a.grow(sword1), 0x300, 22);
        converted(a.grow(heap), 0x400, 0);
        converted(a.grow(bag0), 0x500, 34);
        converted(a.grow(bag1), 0x600, 35);
        a.pages(0, 3, 3, 2);
    });
    const auto seq = kitems::model.players.at(0).witness.capture_seq;
    const auto tag = kitems::model.active_tag();
    uint64_t saved_witness = 0;
    CHECK(character_witness(a.bytes.data(), &saved_witness));
    auto cap = get(KIS_CARRIED_CAPTURE, seq);
    CHECK(cap.rc == KILN_OK && cap.map.flags == KIS_MAP_COMPLETE && cap.map.reason == KIS_MAP_REASON_NONE);
    CHECK(cap.map.kind == KIS_CARRIED_CAPTURE && cap.map.seq == seq && cap.map.tag == tag && cap.map.slot == 0 &&
          cap.map.account == account && cap.map.character[0] == 0xa0 && cap.map.witness == saved_witness);
    CHECK(cap.pairs.size() == 7);
    CHECK(at(cap, KIS_PLACE_WORN, 2) && at(cap, KIS_PLACE_WORN, 2)->entity == 11);
    CHECK(at(cap, KIS_PLACE_WORN, 7) && at(cap, KIS_PLACE_WORN, 7)->entity == 12);
    CHECK(at(cap, KIS_PLACE_MAIN, 0) && at(cap, KIS_PLACE_MAIN, 0)->entity == 21);
    CHECK(at(cap, KIS_PLACE_MAIN, 1) && at(cap, KIS_PLACE_MAIN, 1)->entity == 22);
    CHECK(at(cap, KIS_PLACE_MAIN, 2) && at(cap, KIS_PLACE_MAIN, 2)->entity == 0 && at(cap, KIS_PLACE_MAIN, 2)->count == 20);
    CHECK(at(cap, KIS_PLACE_EXTRA, 0) && at(cap, KIS_PLACE_EXTRA, 0)->entity == 34);
    CHECK(at(cap, KIS_PLACE_EXTRA, 1) && at(cap, KIS_PLACE_EXTRA, 1)->entity == 35);
    for (const auto& p : cap.pairs)
        CHECK(p.size == sizeof p && p.entity != 999);
    // the row: who may read it, and its argument checks
    CHECK(get(KIS_CARRIED_CAPTURE, seq, 7).rc == KILN_ERR_UNAVAILABLE); // not the persistence owner
    CHECK(get(KIS_CARRIED_CAPTURE, seq + 100).rc == KILN_ERR_NOT_FOUND);
    CHECK(get(KIS_CARRIED_JOIN, seq).rc == KILN_ERR_NOT_FOUND);
    {
        KilnCarriedMap m{};
        m.size = 8;
        CHECK(kitems::carried_map(0, KIS_CARRIED_CAPTURE, seq, &m, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
        m.size = sizeof m;
        CHECK(kitems::carried_map(0, 3, seq, &m, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(kitems::carried_map(0, KIS_CARRIED_CAPTURE, seq, &m, nullptr, 4) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(kitems::carried_map(0, KIS_CARRIED_CAPTURE, seq, nullptr, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
        kitems::carried_on = false;
        CHECK(kitems::carried_map(0, KIS_CARRIED_CAPTURE, seq, &m, nullptr, 0) == KILN_ERR_UNAVAILABLE);
        kitems::carried_on = true;
    }

    replaced_entity = 21;
    CHECK(get(KIS_CARRIED_CAPTURE, seq).rc == KILN_ERR_NOT_FOUND);
    replaced_entity = 0;

    // A capture that missed a conversion is refused with its reason and no pairs; a nested capture proves nothing.
    Character b;
    capture(b, [&] {
        b.wear(2, w2);
        converted(b.worn(2), 0x100, 11);
        converted(b.grow(sword0), 0x300, 21);
        b.grow(sword1); // converted where Kiln could not see it
        b.pages(0, 2, 0, 0);
    });
    auto missing = get(KIS_CARRIED_CAPTURE, kitems::model.players.at(0).witness.capture_seq);
    CHECK(missing.rc == KILN_OK && missing.map.flags == KIS_MAP_REFUSED && missing.map.reason == KIS_MAP_REASON_INCOMPLETE &&
          missing.pairs.empty());
    Character n;
    uint64_t inner_seq = 0;
    capture(n, [&] {
        capture(n, [] {}); // a capture inside a capture: the scope is spoiled and ends at the inner return
        inner_seq = kitems::model.players.at(0).witness.capture_seq;
        n.wear(2, w2);
        converted(n.worn(2), 0x100, 11);
    });
    auto inner = get(KIS_CARRIED_CAPTURE, inner_seq);
    CHECK(inner.rc == KILN_OK && inner.map.flags == KIS_MAP_REFUSED && inner.map.reason == KIS_MAP_REASON_OVERFLOW &&
          inner.pairs.empty());
    const auto outer_seq = kitems::model.players.at(0).witness.capture_seq;
    CHECK(outer_seq != inner_seq && get(KIS_CARRIED_CAPTURE, outer_seq).rc == KILN_ERR_NOT_FOUND); // no scope, no map
    // a failed capture keeps nothing
    const auto before_failed = kitems::model.players.at(0).witness.capture_seq;
    Character f;
    capture(f, [&] {
        f.wear(2, w2);
        converted(f.worn(2), 0x100, 11);
    }, false);
    CHECK(kitems::model.players.at(0).witness.capture_seq == before_failed);
    // the batch's maps go with the batch
    kitems::model.complete();
    CHECK(kitems::release(0, tag) == KILN_OK);
    CHECK(get(KIS_CARRIED_CAPTURE, seq).rc == KILN_ERR_NOT_FOUND);

    // The next world: the same character read at its join. New addresses, new item entities, the same records.
    kitems::storage_reset();
    kitems::model = Model{};
    CHECK(kitems::bind(0, &review_stage, &review_hints, nullptr) == KILN_OK);
    Character g;
    g.wear(2, w2);
    g.wear(7, w7);
    g.grow(sword0);
    g.grow(sword1);
    g.grow(heap);
    g.grow(bag0);
    g.grow(bag1);
    g.pages(0, 3, 3, 2);
    std::vector<uint8_t> temp(2 * 56); // JoinApply's list of the present worn records, in ordinal order
    CHECK(memory_from_record(w2, temp.data()) && memory_from_record(w7, temp.data() + 56));
    join(g, [&] {
        built(temp.data(), 101);
        built(temp.data() + 56, 102);
        built(g.list.data(), 121);
        built(g.list.data() + 56, 122);
        built(g.list.data() + 3 * 56, 134);
        built(g.list.data() + 4 * 56, 135);
    });
    const auto first_join = kitems::model.players.at(0).witness.join;
    CHECK(kitems::model.players.at(0).applied && kitems::model.players.at(0).witness.witness == saved_witness);
    auto j = get(KIS_CARRIED_JOIN, first_join);
    CHECK(j.rc == KILN_OK && j.map.flags == KIS_MAP_COMPLETE && j.map.kind == KIS_CARRIED_JOIN &&
          j.map.join == first_join && j.map.witness == saved_witness && j.map.player == 1 &&
          j.map.account == account && j.map.character[15] == 0xaf);
    CHECK(j.pairs.size() == 6 && !at(j, KIS_PLACE_MAIN, 2));
    for (const auto& p : j.pairs) {
        auto c = at(cap, p.place, p.index);
        CHECK(c && c->record == p.record && c->item == p.item && c->entity != p.entity);
    }
    CHECK(at(j, KIS_PLACE_WORN, 2) && at(j, KIS_PLACE_WORN, 2)->entity == 101 && !(at(j, KIS_PLACE_WORN, 2)->flags & KIS_PAIR_AMBIGUOUS));
    CHECK(at(j, KIS_PLACE_MAIN, 0)->entity == 121 && at(j, KIS_PLACE_MAIN, 1)->entity == 122);
    CHECK(at(j, KIS_PLACE_EXTRA, 1) && at(j, KIS_PLACE_EXTRA, 1)->entity == 135);

    ++fixture_epoch;
    CHECK(get(KIS_CARRIED_JOIN, first_join).rc == KILN_ERR_NOT_FOUND);

    // A join apply that fails after the read: kept as refused (not applied), never as pairs.
    Character h = g;
    h.sync();
    join(h, [&] { built(h.list.data(), 121); }, false);
    auto refused = get(KIS_CARRIED_JOIN, kitems::model.players.at(0).witness.join);
    CHECK(refused.rc == KILN_OK && refused.map.flags == KIS_MAP_REFUSED && refused.map.reason == KIS_MAP_REASON_NOT_APPLIED &&
          refused.pairs.empty());
    CHECK(get(KIS_CARRIED_JOIN, first_join).rc == KILN_ERR_NOT_FOUND); // the slot's next join replaced its map
    // A conversion the join cannot place: an address inside the read list's storage but past its length.
    Character k = g;
    k.sync();
    join(k, [&] {
        built(temp.data(), 101);
        built(temp.data() + 56, 102);
        built(k.list.data(), 121);
        built(k.list.data() + 56, 122);
        built(k.list.data() + 3 * 56, 134);
        built(k.list.data() + 4 * 56, 135);
        built(k.list.data() + 9 * 56, 136);
    });
    auto stray = get(KIS_CARRIED_JOIN, kitems::model.players.at(0).witness.join);
    CHECK(stray.rc == KILN_OK && stray.map.flags == KIS_MAP_REFUSED && stray.pairs.empty());

    kitems::players_api = nullptr;
    kitems::carried_on = false;
    kitems::storage_reset();
    kitems::model = Model{};
}
// The game's player records as identity() reads them (handle +0, account, character), and the players rows from them.
constexpr size_t kRecStride = 0x148, kRecAccount = 0x48, kRecCharacter = 0x50;
std::vector<uint8_t> player_records;
uint32_t record_state[16]{};
KilnResult KILN_CALL record_status(KilnPlayersStatus* out) {
    out->records = 1;
    out->server_players = reinterpret_cast<uintptr_t>(player_records.data());
    return KILN_OK;
}
KilnResult KILN_CALL record_get(KilnEntity entity, KilnPlayer* out) {
    uint32_t handle = 0;
    if (entity && entity <= 16)
        std::memcpy(&handle, player_records.data() + (entity - 1) * kRecStride, 4);
    if (!handle)
        return KILN_ERR_NOT_FOUND;
    out->entity = entity;
    out->slot = entity - 1;
    out->handle = handle;
    out->state = record_state[entity - 1];
    return KILN_OK;
}
void set_handle(uint32_t slot, uint32_t handle) {
    std::memcpy(player_records.data() + slot * kRecStride, &handle, 4);
}
auto fake_component_map() {
    return kiln::gate::functions::items::componentMapFind::set_fake([](void*, const void*) -> void* {
        static uint16_t index = 0;
        return &index;
    });
}
// characters/Capture as a world save calls it for the player in `slot`.
void game_capture(uint32_t slot, const void* character) {
    kitems::storage::Result8 result{};
    EntityRef ref{slot + 1, 0, 0, 0, game_world(), nullptr};
    uint64_t stack[3]{0, 0, reinterpret_cast<uint64_t>(&ref)};
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uint64_t>(&result);
    frame.gpr[1] = reinterpret_cast<uint64_t>(character);
    frame.stack = stack;
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.frame = &frame;
    kiln::gate::functions::characters::capture::AfterEvent ev(&call);
    kitems::on_capture_after(ev);
}
enum class Read { Ok, Failed, None };
// characters/JoinApply with the characters/Read it makes: the join of a character that has a save.
void game_join_apply(uint32_t slot, const void* character, Read outcome = Read::Ok) {
    kitems::storage::Result8 result{};
    uint64_t stack[1]{};
    KilnCallFrame join{};
    join.gpr[0] = reinterpret_cast<uint64_t>(&result);
    join.gpr[3] = slot;
    join.stack = stack;
    KilnCallFrame read{};
    read.gpr[0] = reinterpret_cast<uint64_t>(&result);
    read.gpr[1] = reinterpret_cast<uint64_t>(character);
    KilnGameFuncCall join_call{}, read_call{};
    join_call.size = read_call.size = sizeof join_call;
    join_call.frame = &join;
    read_call.frame = &read;
    kiln::gate::functions::characters::joinApply::BeforeEvent before(&join_call);
    kitems::on_join_apply_before(before);
    if (outcome == Read::Failed)
        result.error = 7;
    if (outcome != Read::None) {
        kiln::gate::functions::characters::read::AfterEvent after_read_event(&read_call);
        kitems::on_read_after(after_read_event);
    }
    kiln::gate::functions::characters::joinApply::AfterEvent after(&join_call);
    kitems::on_join_apply_after(after);
}
// A server with readable player records and everything a storage needs to be built.
struct JoinTest {
    KilnWorldApi world{};
    std::vector<uint8_t> character = std::vector<uint8_t>(0x5500); // an empty inventory, in the layout main() derived
    decltype(fake_component_map()) component_map = fake_component_map();
    decltype(components) other_tests = std::exchange(components, {});
    uint64_t at = 10'000;

    JoinTest() {
        kitems::storage_reset();
        kitems::model = Model{};
        kitems::enabled = true;
        kitems::baseline_authored = true;
        kitems::join_hook_lost = false;
        CHECK(kitems::bind(0, &review_stage, &review_hints, nullptr) == KILN_OK);
        world.header = {sizeof world, 1};
        world.game_wrap_info = +[](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
            out->state = KILN_WRAP_ACTIVE;
            out->disabled = KILN_WRAP_OK;
            return KILN_OK;
        };
        kitems::world_api = &world;
        kitems::death_before_wrap = 1;
        kitems::death_after_wrap = 2;
        kitems::structural_access = {};
        kitems::structural_access.items = fake_registry;
        kitems::structural_access.storage = game_storage();
        kitems::structural_access.ctx = reinterpret_cast<void*>(2);
        kitems::structural_access.job = reinterpret_cast<void*>(3);
        for (int i = 0; i < A_COUNT; ++i)
            kitems::structural_access.acc[i] = i == A_SETUP       ? kHashInventorySetup
                                               : i == A_INVENTORY ? kHashInventory
                                                                  : kHashSlotSelection;
        item_bytes[E.item_flags] = 0;
        player_records.assign(16 * kRecStride, 0);
        std::fill(std::begin(record_state), std::end(record_state), 0u);
        kitems::player_stride = kRecStride;
        kitems::account_offset = kRecAccount;
        kitems::id_offset = kRecCharacter;
        kitems::state_offset = -1;
        fake_players.status = &record_status;
        fake_players.get = &record_get;
        kitems::players_api = &fake_players;
    }
    ~JoinTest() {
        kitems::storage_reset();
        kitems::join_hook_lost = false;
        kitems::carried_on = false;
        kitems::state_offset = -1;
        kitems::players_api = nullptr;
        kitems::world_api = nullptr;
        components = std::move(other_tests);
    }
    // One server step (never one of report_not_ready's: its clock is the test's own).
    void step() {
        while (++at % 50 == 0) {}
        kitems::storage_pre(at);
        kitems::post(nullptr, nullptr);
    }
    // The record of a login, as the game fills it: JOINING until the character is in game.
    void record(uint32_t slot, uint32_t handle, uint64_t account, uint8_t id, uint32_t state) {
        uint8_t* row = player_records.data() + slot * kRecStride;
        set_handle(slot, handle);
        std::memcpy(row + kRecAccount, &account, 8);
        std::memset(row + kRecCharacter, id, 16);
        record_state[slot] = state;
    }
    void log_in(uint32_t slot, uint32_t handle, uint64_t account, uint8_t id) {
        record(slot, handle, account, id, KILN_PLAYER_JOINING);
        step();
    }
    void enter(uint32_t slot) {
        record_state[slot] = KILN_PLAYER_IN_GAME;
        review_player(slot + 1);
        step();
    }
    void new_character(uint32_t slot, uint32_t handle, uint64_t account, uint8_t id) {
        log_in(slot, handle, account, id);
        enter(slot);
    }
    void saved_character(uint32_t slot, uint32_t handle, uint64_t account, uint8_t id) {
        log_in(slot, handle, account, id);
        game_join_apply(slot, character.data());
        enter(slot);
    }
    const Player* live(uint32_t slot) const {
        auto p = kitems::model.players.find(slot);
        return p == kitems::model.players.end() || (p->second.witness.flags & KIS_WITNESS_LEFT) ? nullptr : &p->second;
    }
    uint64_t join(uint32_t slot) const { return live(slot) ? live(slot)->witness.join : 0; }
    // One world save: every slot of `slots` is captured. The batch it leaves for kiln.saves, empty when none.
    Frozen save(std::initializer_list<uint32_t> slots) {
        std::lock_guard lock(kitems::storage_mu);
        for (uint32_t slot : slots)
            game_capture(slot, character.data());
        Frozen batch;
        if (const uint64_t tag = kitems::model.active_tag()) {
            CHECK(kitems::model.take(tag, &batch, false) == KILN_OK);
            kitems::model.complete();
            kitems::model.release(tag);
        }
        return batch;
    }
    // What kiln.saves sends: the stored copy of (account, id), `count` of item 123 in mod:lent, or no copy at all.
    KilnResult restore(uint32_t slot, uint64_t account, uint8_t id, uint16_t count) {
        auto record = review_record(2, 123, count);
        auto entry = review_entry("mod:lent", KIS_ENTRY_LIVE, 8, 0, 0, 1);
        auto doc = count ? review_doc(account, KIS_SOURCE_SERVER, &entry, 1, &record, 1)
                         : review_doc(account, KIS_SOURCE_NEW, nullptr, 0, nullptr, 0);
        std::memset(doc.character, id, 16);
        return kitems::restore(0, slot, join(slot), &doc);
    }
    KilnStorageState state(uint32_t handle, uint32_t player) const {
        KilnStorageState s{};
        s.size = sizeof s;
        CHECK(kitems::state(90, handle, player, &s) == KILN_OK);
        return s;
    }
    // How many of item 123 all built holders keep, whoever they belong to.
    uint32_t items_built() const {
        uint32_t n = 0;
        for (const auto& [at, bytes] : components)
            if (at.second == kHashInventory && at.first > 16)
                for (size_t cell = 0; cell + 12 <= bytes.size() && cell < 96; cell += 12) {
                    uint32_t stack[2]{};
                    std::memcpy(stack, bytes.data() + cell, 8);
                    n += stack[0] == 123 ? stack[1] : 0;
                }
        return n;
    }
};
// A brand-new character uploads only its creator choices, so the server spawns it without characters/JoinApply or
// characters/Read (docs/re/player-storage.md). Its storage stayed Waiting for the whole session.
void new_character_join_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    {
        std::puts("  new character: joined from its first world save, which stages nothing for it");
        JoinTest t;
        const uint32_t lent = review_register(90, "mod:lent", 8);
        t.new_character(0, 0x40, 55, 0xC1);
        CHECK(!t.live(0) && t.state(lent, 1).status == KIS_STATE_WAITING);
        auto batch = t.save({0});
        CHECK(batch.captures.empty() && batch.entries.empty());
        CHECK(t.live(0));
        if (!t.live(0))
            return;
        const auto witness = t.live(0)->witness;
        CHECK(t.live(0)->applied && !t.live(0)->restored && witness.player == 1 && witness.account == 55 &&
              witness.character[0] == 0xC1 && witness.character[15] == 0xC1);
        // Until kiln.saves restored it, a mod finds no storage to put into or take from, and a save says "unrestored".
        t.step();
        uint32_t holder = 0;
        CHECK(kitems::holder(90, lent, 1, &holder) == KILN_ERR_NOT_FOUND && !holder);
        CHECK(kitems::set_ref(90, lent, 1, 12, 0) == KILN_ERR_NOT_FOUND);
        CHECK(t.state(lent, 1).status == KIS_STATE_WAITING);
        batch = t.save({0});
        CHECK(batch.captures.size() == 1 && batch.captures[0].flags == KIS_CAPTURE_UNRESTORED && batch.entries.empty());
        CHECK(t.join(0) == witness.join);
        CHECK(t.restore(0, 55, 0xC1, 0) == KILN_OK);
        t.step();
        CHECK(t.state(lent, 1).status == KIS_STATE_READY);
        const auto built = creates;
        batch = t.save({0}); // the next world save: the same join, its storage captured, nothing built again
        CHECK(batch.captures.size() == 1 && !batch.captures[0].flags && batch.captures[0].join == witness.join &&
              batch.entries.size() == 1 && !std::strcmp(batch.entries[0].key, "mod:lent"));
        t.step();
        CHECK(t.join(0) == witness.join && creates == built);
    }
    {
        std::puts("  saved character: joined by JoinApply, never by a capture");
        JoinTest t;
        const uint32_t lent = review_register(90, "mod:lent", 8);
        t.saved_character(1, 0x41, 66, 0xC2);
        const uint64_t join = t.join(1);
        CHECK(join && t.live(1)->applied);
        t.save({1});
        CHECK(t.join(1) == join);
        kitems::model.leave(1); // it left: a late capture of the same login joins nothing
        CHECK(t.save({1}).captures.empty() && !t.live(1) && t.state(lent, 2).status == KIS_STATE_WAITING);
    }
    {
        std::puts("  a login not known to be a new character's is never joined from a capture");
        struct Case {
            const char* name;
            void (*login)(JoinTest&);
        };
        const Case cases[]{
            {"the game's read failed",
             [](JoinTest& t) {
                 t.log_in(0, 0x40, 55, 0xC1);
                 game_join_apply(0, t.character.data(), Read::Failed);
                 t.enter(0);
             }},
            {"JoinApply ran without a read Kiln saw",
             [](JoinTest& t) {
                 t.log_in(0, 0x40, 55, 0xC1);
                 game_join_apply(0, t.character.data(), Read::None);
                 t.enter(0);
             }},
            {"the player record could not be read in JoinApply",
             [](JoinTest& t) {
                 t.log_in(0, 0x40, 55, 0xC1);
                 set_handle(0, 0);
                 game_join_apply(0, t.character.data(), Read::Failed);
                 set_handle(0, 0x40);
                 t.enter(0);
             }},
            {"Kiln started after the login",
             [](JoinTest& t) {
                 t.record(0, 0x40, 55, 0xC1, KILN_PLAYER_IN_GAME);
                 t.enter(0);
             }},
            {"the JoinApply hook was dropped after a fault",
             [](JoinTest& t) {
                 kitems::join_hook_lost = true;
                 t.new_character(0, 0x40, 55, 0xC1);
             }},
            {"the player is leaving",
             [](JoinTest& t) {
                 t.new_character(0, 0x40, 55, 0xC1);
                 record_state[0] = KILN_PLAYER_LEAVING;
             }},
            {"the player is still joining", [](JoinTest& t) { t.log_in(0, 0x40, 55, 0xC1); }},
            {"the player record has no character id", [](JoinTest& t) { t.new_character(0, 0x40, 55, 0); }},
        };
        for (const auto& c : cases) {
            JoinTest t;
            const uint32_t lent = review_register(90, "mod:lent", 8);
            c.login(t);
            const auto built = creates;
            for (int save = 0; save < 3; ++save) {
                const auto batch = t.save({0});
                t.step();
                // Nothing staged for it: kiln.saves keeps the stored copy as it is.
                if (t.live(0) || !batch.captures.empty() || creates != built ||
                    t.state(lent, 1).status != KIS_STATE_WAITING) {
                    std::printf("  FAILED case: %s (save %d)\n", c.name, save + 1);
                    CHECK(false);
                }
            }
        }
    }
    {
        std::puts("  two new characters in one save, beside a saved one");
        JoinTest t;
        const uint32_t lent = review_register(90, "mod:lent", 8);
        t.saved_character(2, 0x42, 77, 0xC3);
        CHECK(t.restore(2, 77, 0xC3, 9) == KILN_OK);
        t.new_character(0, 0x40, 55, 0xC1);
        t.new_character(1, 0x41, 66, 0xC2);
        const auto batch = t.save({0, 1, 2});
        CHECK(batch.captures.size() == 1 && batch.captures[0].slot == 2 && !batch.captures[0].flags);
        CHECK(t.live(0) && t.live(1) && t.join(0) != t.join(1));
        CHECK(t.restore(0, 66, 0xC2, 4) != KILN_OK); // the other one's copy is refused
        CHECK(t.restore(0, 55, 0xC1, 0) == KILN_OK && t.restore(1, 66, 0xC2, 0) == KILN_OK);
        t.step();
        CHECK(t.state(lent, 1).status == KIS_STATE_READY && t.state(lent, 2).status == KIS_STATE_READY);
        CHECK(!t.state(lent, 1).stacks && !t.state(lent, 2).stacks && t.state(lent, 3).stacks == 1 && t.items_built() == 9);
    }
    {
        std::puts("  a new character in the slot of a player who just left gets nothing of theirs");
        JoinTest t;
        const uint32_t lent = review_register(90, "mod:lent", 8);
        t.saved_character(0, 0x40, 55, 0xC1);
        CHECK(t.restore(0, 55, 0xC1, 5) == KILN_OK);
        t.step();
        CHECK(t.state(lent, 1).stacks == 1 && t.items_built() == 5);
        const uint32_t old_holder = t.state(lent, 1).holder;
        const uint64_t old_join = t.join(0);
        t.log_in(0, 0x80, 66, 0xC2); // before any save, and before the leave was seen
        CHECK(!t.live(0) && !t.items_built() && !components.count({old_holder, kHashInventorySetup}));
        uint32_t holder = 0;
        CHECK(t.state(lent, 1).status == KIS_STATE_WAITING && kitems::holder(90, lent, 1, &holder) == KILN_ERR_NOT_FOUND);
        t.enter(0);
        CHECK(t.save({0}).captures.empty() && t.live(0) && t.join(0) != old_join && t.live(0)->witness.account == 66);
        CHECK(t.restore(0, 55, 0xC1, 5) != KILN_OK); // the last player's copy
        CHECK(t.restore(0, 66, 0xC2, 0) == KILN_OK);
        t.step();
        CHECK(t.state(lent, 1).status == KIS_STATE_READY && !t.state(lent, 1).stacks && !t.items_built());
    }
    {
        std::puts("  the same new character on a new connection gets its stored copy, once");
        JoinTest t;
        const uint32_t lent = review_register(90, "mod:lent", 8);
        t.new_character(0, 0x40, 55, 0xC1);
        t.save({0});
        CHECK(t.restore(0, 55, 0xC1, 5) == KILN_OK);
        t.step();
        CHECK(t.items_built() == 5);
        const uint64_t first = t.join(0);
        t.new_character(0, 0x80, 55, 0xC1); // it never saved its character: the game treats it as new again
        CHECK(!t.live(0) && !t.items_built());
        t.save({0});
        CHECK(t.live(0) && t.join(0) != first && t.restore(0, 55, 0xC1, 5) == KILN_OK);
        CHECK(t.restore(0, 55, 0xC1, 5) != KILN_OK); // a second answer for the same join
        for (int i = 0; i < 3; ++i)
            t.step();
        CHECK(t.items_built() == 5 && t.state(lent, 1).stacks == 1);
        // The next time it has a save: the ordinary join, from the slot's next login.
        t.saved_character(0, 0xC0, 55, 0xC1);
        CHECK(t.live(0) && !t.items_built() && t.restore(0, 55, 0xC1, 5) == KILN_OK);
        t.step();
        CHECK(t.items_built() == 5);
    }
    {
        std::puts("  a copy restored late into play: no body, then the body, then a leave");
        JoinTest t;
        const uint32_t lent = review_register(90, "mod:lent", 8);
        t.new_character(0, 0x40, 55, 0xC1);
        t.save({0});
        components.erase({1, kHashInventorySetup}); // no inventory on the player's entity (dead, respawning)
        const auto built = creates;
        CHECK(t.restore(0, 55, 0xC1, 5) == KILN_OK);
        t.step();
        t.step();
        CHECK(creates == built && t.state(lent, 1).status == KIS_STATE_WAITING && t.live(0)->entries.size() == 1);
        // A save now stages the restored copy itself, never an empty storage.
        const auto batch = t.save({0});
        CHECK(batch.captures.size() == 1 && !batch.captures[0].flags && batch.records.size() == 1 &&
              batch.records[0].count == 5);
        review_player(1);
        t.step();
        CHECK(t.state(lent, 1).status == KIS_STATE_READY && t.items_built() == 5);
        // Joined, but the player leaves before the copy arrives: the copy is refused and nothing is built.
        t.new_character(1, 0x41, 66, 0xC2);
        t.save({1});
        const uint64_t join = t.join(1);
        CHECK(join);
        record_state[1] = KILN_PLAYER_LEAVING;
        components.erase({2, kHashInventorySetup});
        for (int i = 0; i < 260; ++i)
            t.step();
        CHECK(!t.live(1));
        auto doc = review_doc(66, KIS_SOURCE_NEW, nullptr, 0, nullptr, 0);
        std::memset(doc.character, 0xC2, 16);
        CHECK(kitems::restore(0, 1, join, &doc) == KILN_ERR_NOT_FOUND && t.items_built() == 5);
    }
    {
        std::puts("  live player transiently without InventorySetup keeps its holder and pending return");
        JoinTest t;
        review_register(91, "stay:bag", 8);
        t.saved_character(0, 0x40, 55, 0xC1);
        auto record = review_record(0, 123, 6);
        auto entry = review_entry("stay:bag", KIS_ENTRY_LIVE, 8, 0, 0, 1);
        auto doc = review_doc(55, KIS_SOURCE_SERVER, &entry, 1, &record, 1);
        std::memset(doc.character, 0xC1, 16);
        CHECK(kitems::restore(0, 0, t.join(0), &doc) == KILN_OK);
        t.step();
        CHECK(kitems::model.players.at(0).holders.count("stay:bag") == 1);
        // Transiently missing InventorySetup while still IN_GAME: park freezes instead of discarding the holder.
        components.erase({1, kHashInventorySetup});
        CHECK(!kitems::character_gone(kitems::model.players.at(0)));
        kitems::storage_owner_retiring(91, nullptr);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::model.players.at(0).holders.empty());
        CHECK(kitems::model.players.at(0).entries.size() == 1 &&
              kitems::model.players.at(0).entries[0].records.size() == 1 &&
              kitems::model.players.at(0).entries[0].records[0].count == 6);
        // Pending phase-0 return waits instead of dropping as "the player left" while IN_GAME without InventorySetup.
        components[{100, kHashInventorySetup}].assign(84, 0);
        uint32_t chest_page = 101;
        std::memcpy(components[{100, kHashInventorySetup}].data(), &chest_page, 4);
        components[{100, kHashInventorySetup}][64] = 4;
        components[{100, kHashInventorySetup}][81] = 8;
        components[{100, kHashInventorySetup}][83] = 1;
        components[{101, kHashInventory}].assign(96, 0);
        uint64_t ticket = 0;
        CHECK(kitems::return_parked(92, 1, {"stay:bag", 8}, 100, nullptr, nullptr, &ticket) == KILN_OK);
        const auto creates_before = creates;
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::returns.size() == 1 && kitems::returns.front().phase == 0 &&
              creates == creates_before);
        review_player(1);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::returns.size() == 1 && kitems::returns.front().phase == 1);
        const Access prog_access = kitems::structural_access;
        move_no_room = true;
        kitems::storage_program(prog_access);
        move_no_room = false;
        CHECK(kitems::returns.size() == 1 && kitems::returns.front().phase == 2);
        // Missing InventorySetup in phase 2 while still IN_GAME: freezes unmoved records back into entries instead of dropping.
        components.erase({1, kHashInventorySetup});
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::returns.empty() && kitems::model.players.at(0).holders.empty());
        CHECK(kitems::model.players.at(0).entries.size() == 1 &&
              kitems::model.players.at(0).entries[0].records.size() == 1 &&
              kitems::model.players.at(0).entries[0].records[0].count == 6);
        CHECK(!kitems::returned.empty() && kitems::returned.back().result.status == KILN_ITEMS_NO_ROOM);
    }
    {
        std::puts("  slot taken by a new player inside 250 steps never uses the new player's InventorySetup");
        JoinTest t;
        review_register(93, "reused:bag", 8);
        t.saved_character(0, 0x40, 55, 0xC1);
        auto record = review_record(0, 123, 4);
        auto entry = review_entry("reused:bag", KIS_ENTRY_LIVE, 8, 0, 0, 1);
        auto doc = review_doc(55, KIS_SOURCE_SERVER, &entry, 1, &record, 1);
        std::memset(doc.character, 0xC1, 16);
        CHECK(kitems::restore(0, 0, t.join(0), &doc) == KILN_OK);
        t.step();
        const Holder old_h = kitems::model.players.at(0).holders.at("reused:bag");
        // Queue a phase-0 return for Player A before Player A logs out.
        auto parked = entry_for("reused:parked", KIS_ENTRY_PARKED, 8, KIS_PARK_UNREGISTERED);
        parked.records.push_back(review_record(0, 123, 3));
        kitems::model.players.at(0).entries.push_back(parked);
        uint64_t a_ticket = 0;
        CHECK(kitems::return_parked(94, 1, {"reused:parked", 13}, 1, nullptr, nullptr, &a_ticket) == KILN_OK);
        // Player A logs out (entity + holder/pages destroyed); Player B (new/unsaved, handle 0x80) takes slot 0 and
        // spawns entity 1 with a fresh InventorySetup before follow_players runs.
        for (auto e : std::vector<uint32_t>{1, old_h.entity, old_h.pages[0]})
            for (auto it = components.begin(); it != components.end();)
                it = it->first.first == e ? components.erase(it) : std::next(it);
        t.record(0, 0x80, 66, 0xC2, KILN_PLAYER_IN_GAME);
        review_player(1);
        CHECK(kitems::slot_reassigned(kitems::model.players.at(0)));
        CHECK(kitems::character_gone(kitems::model.players.at(0)));
        const auto quiet = storage_logs.size();
        kitems::guard_client_inputs(server() + E.world_storage);
        CHECK(storage_logs.size() == quiet);
        // Mod unload + return_post do not fault on A's gone pages, do not create a return holder on B, and do not touch
        // B's SlotSelection.
        const uint64_t b_sel = KILN_SLOT_ID(7777, 1);
        std::memcpy(components[{1, kHashSlotSelection}].data() + 14 * 8, &b_sel, 8);
        const auto creates_before = creates;
        kitems::storage_owner_retiring(93, nullptr);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && creates == creates_before && kitems::model.players.at(0).holders.empty() &&
              kitems::returns.empty());
        CHECK(!kitems::returned.empty() && kitems::returned.back().result.status == KILN_ITEMS_DROPPED);
        CHECK(kitems::storage::read<uint64_t>(components[{1, kHashSlotSelection}].data(), 14 * 8) == b_sel);
        // A late capture or build pass for slot 0 does not pair or build A's storage on B.
        review_register(96, "reused:parked", 8);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && creates == creates_before && kitems::model.players.at(0).holders.empty());
        CHECK(t.save({0}).captures.empty());
    }
    {
        std::puts("  same-step logout (live record state 4/5 before Pre) does not fault on mod unload");
        JoinTest t;
        constexpr size_t kRecState = 0x0a;
        kitems::state_offset = kRecState;
        review_register(95, "same:bag", 8);
        t.saved_character(0, 0x40, 55, 0xC1);
        player_records[kRecState] = 3; // IN_GAME in live record
        auto doc = review_doc(55, KIS_SOURCE_NEW, nullptr, 0, nullptr, 0);
        std::memset(doc.character, 0xC1, 16);
        CHECK(kitems::restore(0, 0, t.join(0), &doc) == KILN_OK);
        t.step();
        const Holder h = kitems::model.players.at(0).holders.at("same:bag");
        // UpdatePlayers case 4 removes entity 1 and sets live state 5, while players_api->get still has Pre's IN_GAME.
        for (auto e : std::vector<uint32_t>{1, h.entity, h.pages[0]})
            for (auto it = components.begin(); it != components.end();)
                it = it->first.first == e ? components.erase(it) : std::next(it);
        player_records[kRecState] = 5;
        CHECK(record_state[0] == KILN_PLAYER_IN_GAME && !kitems::model.players.at(0).leaving);
        CHECK(kitems::character_gone(kitems::model.players.at(0)));
        kitems::storage_owner_retiring(95, nullptr);
        kitems::post(nullptr, nullptr);
        CHECK(kitems::enabled && kitems::model.players.at(0).holders.empty());
    }
}
// Persist.Carried: a new character brought nothing, so its join for the carried map is empty and complete, and the world
// save that joins its storage is captured like any other, with the pairs of what it picked up before. A login that is not
// known to be a new character's gets neither.
void new_character_carried_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    using carried_fixture::Character, carried_fixture::converted, carried_fixture::get, carried_fixture::at;
    {
        std::puts("  new character: an empty, complete carried join, and the joining save's own pairs");
        JoinTest t;
        kitems::carried_on = true;
        t.new_character(0, 0x40, 55, 0xC1);
        CHECK(!t.join(0));
        // picked up, and worn, before the first world save
        Character ch;
        carried_fixture::capture(ch, [&] {
            ch.wear(7, carried_fixture::rec(1, 0x200, 1, 3));
            converted(ch.worn(7), 0x200, 12);
            converted(ch.grow(carried_fixture::rec(0, 0x300, 1, 4)), 0x300, 21);
            ch.pages(0, 1, 0, 0);
        });
        const uint64_t join = t.join(0);
        CHECK(join);
        if (join) {
            const auto witness = t.live(0)->witness;
            auto j = get(KIS_CARRIED_JOIN, join);
            CHECK(j.rc == KILN_OK && j.map.flags == KIS_MAP_COMPLETE && j.map.reason == KIS_MAP_REASON_NONE && j.pairs.empty());
            CHECK(j.map.kind == KIS_CARRIED_JOIN && j.map.join == join && j.map.witness == witness.witness &&
                  j.map.account == 55 && j.map.character[0] == 0xC1 && j.map.character[15] == 0xC1 &&
                  j.map.player == 1 && j.map.slot == 0);
            const uint64_t tag = kitems::model.active_tag();
            Frozen batch;
            CHECK(tag && kitems::model.take(tag, &batch, false) == KILN_OK);
            CHECK(batch.captures.size() == 1 && batch.captures[0].flags == KIS_CAPTURE_UNRESTORED &&
                  batch.captures[0].join == join && batch.entries.empty() && batch.records.empty());
            if (batch.captures.size() == 1) {
                auto c = get(KIS_CARRIED_CAPTURE, batch.captures[0].seq);
                CHECK(c.rc == KILN_OK && c.map.flags == KIS_MAP_COMPLETE && c.map.join == join &&
                      c.map.witness == witness.witness && c.pairs.size() == 2);
                CHECK(at(c, KIS_PLACE_WORN, 7) && at(c, KIS_PLACE_WORN, 7)->entity == 12);
                CHECK(at(c, KIS_PLACE_MAIN, 0) && at(c, KIS_PLACE_MAIN, 0)->entity == 21);
            }
            kitems::model.complete();
            kitems::model.release(tag);
            t.save({0}); // the next world save: the same join, its map kept
            CHECK(t.join(0) == join && get(KIS_CARRIED_JOIN, join).rc == KILN_OK);
        }
    }
    {
        std::puts("  two new characters in one world save: a join and a map each");
        JoinTest t;
        kitems::carried_on = true;
        t.new_character(0, 0x40, 55, 0xC1);
        t.new_character(1, 0x41, 66, 0xC2);
        const auto batch = t.save({0, 1});
        CHECK(batch.captures.size() == 2 && t.join(0) && t.join(1) && t.join(0) != t.join(1));
        const auto a = get(KIS_CARRIED_JOIN, t.join(0)), b = get(KIS_CARRIED_JOIN, t.join(1));
        CHECK(a.rc == KILN_OK && a.map.account == 55 && a.map.slot == 0);
        CHECK(b.rc == KILN_OK && b.map.account == 66 && b.map.slot == 1);
    }
    {
        std::puts("  a login not known to be new: no join, no capture, no carried map");
        struct Case {
            const char* name;
            void (*login)(JoinTest&);
        };
        const Case cases[]{
            {"Kiln started after the login",
             [](JoinTest& t) {
                 t.record(0, 0x40, 55, 0xC1, KILN_PLAYER_IN_GAME);
                 t.enter(0);
             }},
            {"the JoinApply hook was dropped after a fault",
             [](JoinTest& t) {
                 kitems::join_hook_lost = true;
                 t.new_character(0, 0x40, 55, 0xC1);
             }},
            {"the player record has no character id", [](JoinTest& t) { t.new_character(0, 0x40, 55, 0); }},
        };
        for (const auto& c : cases) {
            JoinTest t;
            kitems::carried_on = true;
            c.login(t);
            const auto batch = t.save({0});
            if (t.live(0) || !batch.captures.empty()) {
                std::printf("  FAILED case: %s\n", c.name);
                CHECK(false);
            }
        }
    }
}
// The one line that says why a storage is still not ready: only when a player really waits, then when the cause changes.
void not_ready_line_tests() {
    using namespace kitems;
    using namespace kitems::storage;
    JoinTest t;
    size_t from = storage_logs.size();
    std::string last;
    auto said = [&] {
        size_t n = 0;
        for (size_t i = from; i < storage_logs.size(); ++i)
            if (storage_logs[i].find("storage is not ready") != std::string::npos) {
                ++n;
                last = storage_logs[i];
            }
        return n;
    };
    auto says = [&](const char* text) { return last.find(text) != std::string::npos; };
    uint64_t now = 1000;
    auto wait = [&](uint64_t seconds) { // checked about once a second, as storage_pre does
        for (uint64_t i = 0; i < seconds; ++i)
            kitems::report_not_ready(now += 1000);
    };

    std::puts("  no line in a healthy session");
    t.new_character(0, 0x40, 55, 0xC1);
    wait(200); // nothing registered
    review_register(90, "mod:lent", 8);
    review_register(90, "mod:bag", 8);
    t.log_in(0, 0x80, 55, 0xC1);
    wait(60); // still joining
    t.enter(0);
    wait(115); // saves are about 30 s apart; one is missed now and then
    t.save({0});
    wait(5);
    CHECK(t.restore(0, 55, 0xC1, 0) == KILN_OK);
    t.step();
    wait(200);
    t.saved_character(1, 0x41, 66, 0xC2);
    wait(3);
    CHECK(t.restore(1, 66, 0xC2, 0) == KILN_OK);
    t.step();
    wait(200);
    CHECK(said() == 0);
    set_handle(1, 0); // the second player is gone; the lines below are the first one's

    std::puts("  a new character no save captures: after two minutes, then per cause");
    from = storage_logs.size();
    t.new_character(0, 0xC0, 77, 0xC3);
    wait(1); // the first check in game starts its clock
    wait(119);
    CHECK(said() == 0);
    wait(1);
    CHECK(said() == 1 && says("slot 0 ") && says("mod:bag, mod:lent: ") && says("a new character has no save yet"));
    wait(100);
    CHECK(said() == 1); // the same cause: quiet
    t.save({0}); // joined; kiln.saves has not restored yet
    wait(10);
    CHECK(said() == 1); // a step on the way to ready is no news
    wait(1);
    CHECK(said() == 2 && says("kiln.saves has not handed over"));
    CHECK(t.restore(0, 77, 0xC3, 0) == KILN_OK);
    components.erase({1, kHashInventorySetup});
    t.step();
    wait(11);
    CHECK(said() == 3 && says("inventory is not set up yet"));
    review_player(1);
    t.step();
    wait(60);
    CHECK(said() == 3); // ready: nothing to say

    std::puts("  every other cause after 30 seconds in game");
    auto after_30s = [&](const char* text) {
        from = storage_logs.size();
        wait(30);
        const size_t before = said();
        wait(1);
        const bool ok = before == 0 && said() == 1 && says(text);
        if (!ok)
            std::printf("  FAILED line: expected \"%s\", got %zu then %zu: %s\n", text, before, said(), last.c_str());
        return ok;
    };
    t.log_in(0, 0x100, 88, 0xC4);
    game_join_apply(0, t.character.data(), Read::Failed);
    t.enter(0);
    CHECK(after_30s("the character read at the join is not tied to this player"));
    t.record(0, 0x140, 88, 0xC4, KILN_PLAYER_IN_GAME);
    t.step();
    CHECK(after_30s("did not see this player log in"));
    t.new_character(0, 0x180, 88, 0); // no character id
    t.save({0});
    CHECK(after_30s("a world save captured this new character, but Kiln could not read"));
    kitems::join_hook_lost = true;
    t.new_character(0, 0x1C0, 88, 0xC4);
    CHECK(after_30s("hook on the game's join was switched off"));
    kitems::join_hook_lost = false;

    std::puts("  time the game did not run is no waiting");
    from = storage_logs.size();
    t.log_in(0, 0x200, 88, 0xC4);
    game_join_apply(0, t.character.data(), Read::Failed);
    t.enter(0);
    wait(2);
    kitems::report_not_ready(now += 600'000); // the PC slept ten minutes
    wait(20);
    CHECK(said() == 0);
    wait(10);
    CHECK(said() == 1);

    std::puts("  storage off, not in game, and six lines at most");
    from = storage_logs.size();
    kitems::enabled = false;
    kitems::detail = "test: the structural hooks are gone";
    record_state[0] = KILN_PLAYER_LEAVING;
    wait(60);
    CHECK(said() == 0);
    record_state[0] = KILN_PLAYER_IN_GAME;
    wait(12);
    CHECK(said() == 1 && says("player storage is off") && says("(test: the structural hooks are gone)"));
    for (int i = 0; i < 12; ++i) {
        kitems::enabled = i % 2 == 0;
        wait(12);
    }
    CHECK(said() == 5); // the sixth of this connection: one came before the storage went off
    kitems::enabled = true;
}
void init_caps_test() {
    fake_caps.header = {sizeof fake_caps, 1};
    fake_caps.report = &record_caps;
    fake_api.feature = +[](KilnStr) -> bool { return false; };
    fake_api.subscribe_tick = +[](KilnOwner, int32_t, KilnTickFn, void*, KilnHandle* out) -> KilnResult {
        *out = 1;
        return KILN_OK;
    };
    fake_api.register_service = +[](KilnOwner, KilnStr, const void*) -> KilnResult { return KILN_OK; };
    kitems::storage_init();
    CHECK(std::count(caps_reported.begin(), caps_reported.end(), "items.storage") == 1);
    CHECK(std::count(caps_reported.begin(), caps_reported.end(), "items.storage.client") == 0);
    fake_caps = {};
}

// ---- The client inventory guard at storage_ready (kiln#135) ----
// A catalog shaped like both approved builds' PlayerInput: the nine inventory-addressed actions with their versionData,
// their refs and their consumed versions, plus members that are not actions (an enum with two values, a bitmask
// typedef, a bool) between them, as ClientPlayerInputData has.
const char* const kGuarded[]{"inventoryTransferAction", "sortInventoryAction",   "areaDepositPermissionAction",
                             "upgradeStorageAction",    "changeEquipmentAction", "swapEquipmentSetAction",
                             "itemAction",              "weaponGemAction",       "playerCraftingAction"};
std::string consumed_name(const std::string& action) {
    std::string c = "consumed" + action;
    c[8] = static_cast<char>(c[8] - 32);
    return c;
}
void guard_catalog(fake_types::Catalog& c, const char* drop_action = nullptr, const char* drop_consumed = nullptr) {
    c.add("keen::uint8", 1, KILN_TYPE_U8);
    c.add("keen::uint32", 4, KILN_TYPE_U32);
    c.add("keen::Time", 8, KILN_TYPE_U64);
    c.add("keen::bool", 1, KILN_TYPE_BOOL);
    c.add("keen::ecs::DirectionalInputMode", 1, KILN_TYPE_ENUM, 2); // two values, no fields
    c.add("keen::ecs::ClientPlayerStateMask", 2, KILN_TYPE_TYPEDEF);
    c.add_struct("keen::VersionedData", 4, {{"version", "keen::uint32", 0}});
    c.add_struct("keen::ecs::EntityId", 4, {{"id", "keen::uint32", 0}});
    c.add_struct("keen::InventorySlotId", 8, {{"entityId", "keen::ecs::EntityId", 0}, {"slotIndex", "keen::uint32", 4}});
    std::vector<fake_types::Field> group, used;
    uint64_t at = 0;
    for (const char* name : kGuarded) {
        const std::string type = std::string("keen::ecs::T_") + name;
        c.add_struct(type, 16,
                     {{"versionData", "keen::VersionedData", 0},
                      {"targetEntityId", "keen::ecs::EntityId", 4},
                      {"slotId", "keen::InventorySlotId", 8}});
        if (!drop_action || std::strcmp(drop_action, name))
            group.push_back({name, type, at});
        if (!drop_consumed || std::strcmp(drop_consumed, name))
            used.push_back({consumed_name(name), "keen::VersionedData", 4 * used.size()});
        at += 16;
        if (!std::strcmp(name, "sortInventoryAction")) { // non-actions between the actions
            group.push_back({"movementStickInputMode", "keen::ecs::DirectionalInputMode", at});
            group.push_back({"mask", "keen::ecs::ClientPlayerStateMask", at + 2});
            group.push_back({"isRespawnChargedFully", "keen::bool", at + 4});
            at += 8;
        }
    }
    c.add_struct("keen::ecs::ClientPlayerInputData", static_cast<uint32_t>(at), group);
    c.add_struct("keen::ecs::PlayerInput", static_cast<uint32_t>(at + 8),
                 {{"serverTime", "keen::Time", 0}, {"fromClient", "keen::ecs::ClientPlayerInputData", 8}});
    c.add_struct("keen::ecs::ServerConsumedPlayerInput", static_cast<uint32_t>(4 * used.size()), used);
}
// DeliverEvents' first bytes on both approved builds, and what a Kiln detour (another owner's raw link) leaves there.
uint8_t deliver_code[32]{0x40, 0x56, 0x41, 0x55, 0x41, 0x56, 0x48, 0x83, 0xec, 0x40, 0x48, 0x8b, 0x31, 0x45, 0x33, 0xed};
uint8_t deliver_file[32]{0x40, 0x56, 0x41, 0x55, 0x41, 0x56, 0x48, 0x83, 0xec, 0x40, 0x48, 0x8b, 0x31, 0x45, 0x33, 0xed};
bool client_hold = true, deliver_known = true;
uint32_t deliver_state = KILN_CODE_MANAGED;
unsigned continued = 0;
uintptr_t __fastcall deliver_next(uintptr_t a, uintptr_t, uintptr_t, uintptr_t) {
    ++continued;
    return a + 1;
}
// The guard resolves DeliverEvents through kiln.gate.functions now: no lookup by name is left to answer.
KilnResult KILN_CALL guard_symbol(KilnStr, uintptr_t*) { return KILN_ERR_NOT_FOUND; }
namespace deliver_gf = kiln::gate::functions::gameplay::deliverEvents;
// The kiln.gate.functions subscriptions on gameplay/DeliverEvents (the guard is one after, "items/StorageClientGuard").
std::vector<gf_test_shim::SubRecord> guard_subs() {
    std::vector<gf_test_shim::SubRecord> out;
    auto& s = gf_test_shim::state();
    std::lock_guard lk(s.mu);
    for (const auto& sub : s.subs)
        if (sub.func_id == deliver_gf::kStableId)
            out.push_back(sub);
    return out;
}
bool one_guard_sub() {
    const auto subs = guard_subs();
    return subs.size() == 1 && subs[0].phase == KILN_GF_PHASE_AFTER && subs[0].label == "items/StorageClientGuard";
}
bool KILN_CALL guard_feature(KilnStr name) {
    return client_hold && std::string(name.ptr, name.len) == "players.client_action_hold";
}
KilnResult KILN_CALL guard_code_state(uintptr_t at, size_t n, uint32_t* state, uint64_t* generation) {
    CHECK(at == reinterpret_cast<uintptr_t>(deliver_code) && n == 16);
    *state = deliver_state;
    *generation = 1;
    return KILN_OK;
}
// SEH-guarded like kiln.hooks' read: a jump the refusal follows may lead anywhere.
bool guarded_copy(void* out, uintptr_t at, size_t n) {
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(at), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
KilnResult KILN_CALL guard_read(uintptr_t at, void* out, size_t n) {
    return guarded_copy(out, at, n) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL guard_read_original(uintptr_t at, void* out, size_t n) {
    std::memcpy(out, deliver_file + (at - reinterpret_cast<uintptr_t>(deliver_code)), n);
    return KILN_OK;
}
// The guard is a kiln.gate.functions subscription: a raw detour on DeliverEvents as well would hook it twice.
unsigned raw_detours = 0;
KilnResult KILN_CALL guard_raw_detour(KilnOwner, uintptr_t, const KilnHookOrder*, void*, void**, KilnHandle*) {
    ++raw_detours;
    return KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL guard_retiring(KilnOwner, KilnOwnerRetiringFn, void*, KilnHandle* out) {
    *out = 5;
    return KILN_OK;
}
void unused_member() {}
template <class T> void set(T& member) { member = reinterpret_cast<T>(&unused_member); }
KilnWorldApi guard_world{};
KilnTypesApi guard_types{};
KilnPlayersApi guard_players{};
KilnSavesApi guard_saves{};
KilnHooksApi guard_hooks{};
std::vector<std::pair<std::string, std::string>> guard_caps; // name, text
KilnResult KILN_CALL guard_report(KilnOwner, KilnStr name, uint32_t, uint32_t, KilnStr text) {
    guard_caps.emplace_back(std::string(name.ptr, name.len), std::string(text.ptr, text.len));
    return KILN_OK;
}
const void* KILN_CALL guard_service(KilnStr n, uint32_t) {
    const std::string name(n.ptr, n.len);
    if (name == KILN_WORLD_SERVICE)
        return &guard_world;
    if (name == KILN_TYPES_SERVICE)
        return &guard_types;
    if (name == KILN_PLAYERS_SERVICE)
        return &guard_players;
    if (name == KILN_SAVES_SERVICE)
        return &guard_saves;
    if (name == KILN_HOOKS_SERVICE)
        return &guard_hooks;
    if (name == KILN_CAPS_SERVICE)
        return &fake_caps;
    return nullptr;
}
// One storage_ready from a storage that storage_init enabled; the detail it leaves.
std::string run_ready(fake_types::Catalog& catalog) {
    guard_types = fake_types::api(&catalog);
    set(guard_types.in_system_callback);
    guard_types.header.size = sizeof guard_types;
    kitems::enabled = true;
    kitems::detail = "waiting for services";
    kitems::reason = KILN_CAP_REASON_NONE;
    kitems::client_actions.clear();
    for (const auto& sub : guard_subs()) // the run before's guard
        gf_test_shim::detail::api_unsubscribe(sub.handle);
    gf_test_shim::set_addr(deliver_gf::kStableId, deliver_known ? reinterpret_cast<uintptr_t>(deliver_code) : 0);
    raw_detours = 0;
    guard_caps.clear();
    kitems::storage_ready();
    return kitems::detail;
}
bool has(const std::string& text, const char* part) { return text.find(part) != std::string::npos; }
void guard_ready_tests() {
    using namespace kitems;
    const auto saved_api = fake_api;
    const auto saved_caps = fake_caps;
    fake_api.service = &guard_service;
    fake_api.symbol = &guard_symbol;
    fake_api.feature = &guard_feature;
    fake_caps.header = {sizeof fake_caps, 1};
    fake_caps.report = &guard_report;
    guard_world.header = {sizeof guard_world, 1};
    set(guard_world.in_program);
    set(guard_world.game_program_find);
    set(guard_world.game_program_list);
    set(guard_world.game_program_wrap);
    set(guard_world.game_wrap_info);
    guard_players.header = {sizeof guard_players, 1};
    set(guard_players.get);
    set(guard_players.status);
    guard_saves.header = {sizeof guard_saves, 1};
    set(guard_saves.next_event);
    guard_hooks.header = {sizeof guard_hooks, 2};
    guard_hooks.subscribe_owner_retiring = &guard_retiring;
    guard_hooks.code_state = &guard_code_state;
    guard_hooks.read = &guard_read;
    guard_hooks.read_original = &guard_read_original;
    guard_hooks.raw_detour = &guard_raw_detour;
    // Another Kiln owner (kiln-players) raw-linked DeliverEvents first: its bytes are the registry's detour.
    const uint8_t kiln_detour[6]{0xe9, 0x10, 0x20, 0x30, 0x40, 0x90};
    std::memcpy(deliver_code, kiln_detour, sizeof kiln_detour);

    // 1. Both builds' layout (non-action members between the actions) with DeliverEvents already in Kiln's registry:
    //    the guard joins that chain and storage is ready.
    {
        fake_types::Catalog c;
        guard_catalog(c);
        const auto why = run_ready(c);
        CHECK(kitems::enabled && one_guard_sub() && raw_detours == 0 &&
              deliver_gf::address() == reinterpret_cast<uintptr_t>(deliver_code));
        CHECK(kitems::client_actions.size() == 9 && kitems::input_size == c.find("keen::ecs::PlayerInput")->size &&
              kitems::consumed_size == 36);
        if (!kitems::enabled)
            std::printf("  storage_ready left: %s\n", why.c_str());
        // kiln-shroudlink hooks DeliverEvents later, in front of the registry's detour: nothing checks again, and a
        // DeliverEvents call still reaches the game, with the guard after it.
        deliver_state = KILN_CODE_FOREIGN;
        continued = 0;
        {
            auto original = deliver_gf::set_fake([](void* st, uint64_t a, uint64_t b, uint64_t d) -> uint64_t {
                return deliver_next(reinterpret_cast<uintptr_t>(st), a, b, d);
            });
            const auto r = deliver_gf::invoke_for_test(reinterpret_cast<void*>(uintptr_t{41}), 0, 0, 0);
            CHECK(r.ok() && r.value == 42 && continued == 1 && kitems::enabled && one_guard_sub());
        }
        deliver_state = KILN_CODE_MANAGED;
    }
    // 2. Each refusal says which check failed; the caps reason stays symbol-missing.
    const char* prefix = "items.storage: client inventory guard is unavailable: ";
    {
        fake_types::Catalog c;
        guard_catalog(c);
        client_hold = false;
        const auto why = run_ready(c);
        client_hold = true;
        CHECK(!kitems::enabled && guard_subs().empty() && kitems::reason == KILN_CAP_REASON_SYMBOL_MISSING &&
              why == std::string(prefix) + "sigdb feature players.client_action_hold is off on this build");
        CHECK(!guard_caps.empty() && guard_caps.back().first == "items.storage" && guard_caps.back().second == why);
    }
    {
        fake_types::Catalog c;
        guard_catalog(c);
        deliver_known = false;
        const auto why = run_ready(c);
        deliver_known = true;
        CHECK(!kitems::enabled && guard_subs().empty() && why == std::string(prefix) + "symbol missing: gameplay/DeliverEvents");
    }
    {
        // A Kiln detour placed over another module's patch (Kiln's E9 in front): refused, with the bytes Kiln saw and
        // what to do; the jump into memory nothing maps is followed no further.
        fake_types::Catalog c;
        guard_catalog(c);
        deliver_state = KILN_CODE_FOREIGN;
        const auto why = run_ready(c);
        deliver_state = KILN_CODE_MANAGED;
        CHECK(!kitems::enabled && guard_subs().empty() && has(why, prefix) && has(why, "gameplay/DeliverEvents") &&
              has(why, "outside Kiln's hook registry") && has(why, "live e9 10 20 30 40 90 48 83") &&
              has(why, "file 40 56 41 55 41 56 48 83") && has(why, "(in no module") &&
              has(why, "Remove that mod or loader"));
        std::printf("  foreign: %s\n", why.c_str());
    }
    {
        // Another module's hook in retour's shape (shroudlink's own core): jmp [rip+0] to a relay in private memory,
        // whose jmp [rip+0] goes to the hook in its module (this test's exe stands in for that DLL). The refusal names
        // the module, not the relay, and says what to do.
        fake_types::Catalog c;
        guard_catalog(c);
        auto* relay = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        CHECK(relay != nullptr);
        const uint8_t jmp_rip[6]{0xff, 0x25, 0, 0, 0, 0};
        const uint64_t hook = reinterpret_cast<uintptr_t>(&deliver_next), to_relay = reinterpret_cast<uintptr_t>(relay);
        uint8_t saved[16];
        std::memcpy(saved, deliver_code, 16);
        if (relay) {
            std::memcpy(relay, jmp_rip, 6);
            std::memcpy(relay + 6, &hook, 8);
            std::memcpy(deliver_code, jmp_rip, 6);
            std::memcpy(deliver_code + 6, &to_relay, 8);
        }
        deliver_state = KILN_CODE_FOREIGN;
        const auto why = run_ready(c);
        deliver_state = KILN_CODE_MANAGED;
        std::memcpy(deliver_code, saved, 16);
        if (relay)
            VirtualFree(relay, 0, MEM_RELEASE);
        CHECK(!kitems::enabled && guard_subs().empty() && has(why, prefix) && has(why, "its jump leads into ") &&
              has(why, ".exe+0x") && !has(why, "in no module") && has(why, "Remove that mod or loader") &&
              has(why, "restart") && has(why, "shroudlink's own core") && has(why, "live ff 25 00 00 00 00") &&
              has(why, "file 40 56 41 55 41 56 48 83"));
        std::printf("  foreign relay: %s\n", why.c_str());
    }
    {
        fake_types::Catalog c;
        guard_catalog(c);
        deliver_state = KILN_CODE_UNKNOWN;
        const auto why = run_ready(c);
        deliver_state = KILN_CODE_MANAGED;
        CHECK(!kitems::enabled && guard_subs().empty() && has(why, "gameplay/DeliverEvents") && has(why, "could not be read"));
    }
    {
        fake_types::Catalog c;
        guard_catalog(c, "itemAction");
        const auto why = run_ready(c);
        CHECK(!kitems::enabled && guard_subs().empty() && has(why, prefix) &&
              has(why, "PlayerInput.fromClient has no itemAction"));
    }
    {
        fake_types::Catalog c;
        guard_catalog(c, nullptr, "weaponGemAction");
        const auto why = run_ready(c);
        CHECK(!kitems::enabled && guard_subs().empty() && has(why, "weaponGemAction") &&
              has(why, "no consumedWeaponGemAction in ServerConsumedPlayerInput"));
    }
    {
        fake_types::Catalog c;
        guard_catalog(c);
        const int attempts = gf_test_shim::state().entry_sub_attempts;
        gf_test_shim::state().fail_nth_sub = gf_test_shim::state().sub_attempts + 1;
        const auto why = run_ready(c);
        gf_test_shim::state().fail_nth_sub = 0;
        CHECK(!kitems::enabled && guard_subs().empty() && gf_test_shim::state().entry_sub_attempts == attempts + 1 &&
              why == std::string(prefix) + "gameplay/DeliverEvents: kiln.gate.functions subscription failed");
        std::printf("  install: %s\n", why.c_str());
    }
    for (const auto& sub : guard_subs())
        gf_test_shim::detail::api_unsubscribe(sub.handle);
    gf_test_shim::set_addr(deliver_gf::kStableId, 0);
    fake_api = saved_api;
    fake_caps = saved_caps;
    kitems::world_api = nullptr;
    kitems::types_api = nullptr;
    kitems::players_api = nullptr;
    kitems::saves_api = nullptr;
    kitems::client_actions.clear();
    kitems::enabled = true;
    fake_types::current = nullptr;
}
} // namespace
int main() {
    using namespace kitems;
    using namespace kitems::storage;
    namespace gf = kiln::gate::functions;
    std::setvbuf(stdout, nullptr, _IONBF, 0); // a faulting check must not lose the lines before it
    gf_test_shim::reset();
    std::vector<gf::ScopedFake> fakes;
    g_fake_get_component = gf::world::getComponent::set_fake([](void* out, void* w, uint32_t h, uint32_t e) -> void* {
        return get(static_cast<PtrSize*>(out), reinterpret_cast<uintptr_t>(w), h, e);
    });
    fakes.push_back(gf::world::readOther::set_fake([](void* out, void* st, uint64_t acc, uint32_t e) -> void* {
        return other(static_cast<PtrSize*>(out), st, acc, e);
    }));
    g_fake_write_other = gf::items::writeOther::set_fake([](void* out, void* st, void* tr, uint64_t acc, uint32_t e, uint8_t fl) -> void* {
        return write_other(static_cast<PtrSize*>(out), st, tr, acc, e, fl);
    });
    fakes.push_back(gf::items::jobTracker::set_fake([](void* j) -> void* { return tracker(j); }));
    fakes.push_back(gf::items::jobWriteFlag::set_fake([](void* c) -> uint8_t { return flag(c); }));
    E.setup_initialized = 83;
    E.world_storage = kWorldStorage;
    S.server_world = &server_world_now;
    fakes.push_back(gf::items::createEntity::set_fake([](void* w, const void* d) -> uint32_t {
        return create(reinterpret_cast<uintptr_t>(w), static_cast<const CreateDesc*>(d));
    }));
    fakes.push_back(gf::spawn::destroyEntity::set_fake([](void* st, uint32_t e, uint8_t mode, uint8_t skip) -> uint8_t {
        return destroy(st, e, mode, skip);
    }));
    fakes.push_back(gf::items::recordFromStack::set_fake(
        [](void* out, void* r, const void* st, uint8_t slot, void* attrs, void* bindings, void* ref) -> void* {
            return convert(static_cast<Result8*>(out), r, st, slot, attrs, bindings, static_cast<EntityRef*>(ref));
        }));
    fakes.push_back(gf::items::recordWrite::set_fake([](void* stream, const void* rec) { writer(stream, rec); }));
    fakes.push_back(gf::items::recordRead::set_fake([](void* out, void* stream) { reader(out, stream); }));
    fakes.push_back(gf::items::pideFromRecord::set_fake(
        [](const void* rec, uint32_t owner, const void* info, const void* ctx) -> uint32_t {
            return rebuild(rec, owner, info, ctx);
        }));
    fakes.push_back(gf::items::writeComponentTick::set_fake([](void* out, void* w, uint32_t h, uint32_t e) -> void* {
        return tick_write(static_cast<PtrSize*>(out), reinterpret_cast<uintptr_t>(w), h, e);
    }));
    fakes.push_back(gf::content::itemRegistryFind::set_fake([](uint32_t item, void* reg) -> void* { return lookup_item(item, reg); }));
    E.item_flags = 0x20;
    E.item_max_stack = 0x24;
    uint16_t max_stack = 100;
    std::memcpy(item_bytes + E.item_max_stack, &max_stack, 2);
    item_bytes[0xcc] = 8;
    item_bytes[0x104] = 6;
    item_bytes[0x54c] = 1;
    static int64_t pid_at = 0x54c;
    fake_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        if (std::string(name.ptr, name.len) != "items/item.pid_entity") return KILN_ERR_NOT_FOUND;
        *out = pid_at;
        return KILN_OK;
    };
    Access a{};
    a.storage = game_storage();
    a.ctx = reinterpret_cast<void*>(2);
    a.job = reinterpret_cast<void*>(3);
    for (int i = 0; i < A_COUNT; ++i)
        a.acc[i] = i == A_SETUP       ? kHashInventorySetup
                   : i == A_INVENTORY ? kHashInventory
                   : i == A_OWNER     ? 0xd7361788u
                                      : kHashSlotSelection;
    S.structural_gate = &gate;
    std::puts("storage native: engine adapter cases");
    Holder h;
    gate_open = false;
    CHECK(!create_holder(a, 1, 9, &h) && creates == 0);
    gate_open = true;
    std::puts("  adapter: initial create");
    CHECK(create_holder(a, 1, 9, &h));
    CHECK(h.entity == 2000 && h.pages.size() == 2);
    CHECK(components[{h.entity, kHashInventorySetup}][81] == 16 &&
          components[{h.entity, kHashInventorySetup}][83] == 1 &&
          components[{h.entity, kHashInventorySetup}][82] == 16);
    CHECK(components[{h.entity, kHashInventorySetup}][64] == 4);
    CHECK(components[{h.entity, kHashInventorySetup}].size() == 84);
    CHECK(components[{h.pages[0], kHashInventory}].size() == 96);
    components[{1, kHashInventorySetup}].assign(84, 0);
    components[{1, kHashInventorySetup}][80] = 1;
    components[{1, kHashInventorySetup}][81] = 40;
    components[{1, kHashInventorySetup}][83] = 1;
    for (uint32_t i = 0; i < 5; ++i) {
        uint32_t page = 10001 + i;
        std::memcpy(components[{1, kHashInventorySetup}].data() + i * 4, &page, 4);
        components[{1, kHashInventorySetup}][64 + i] = 4;
        components[{page, kHashInventory}].assign(96, 0);
        components[{page, 0xd7361788u}].resize(4);
        uint32_t player = 1;
        std::memcpy(components[{page, 0xd7361788u}].data(), &player, 4);
    }
    const auto player_pages_before = components;
    auto deletes_before = destroys;
    Holder reserved;
    reserved.entity = 1;
    reserved.pages = {10001};
    CHECK(!destroy_holder(a, &reserved) && components == player_pages_before && destroys == deletes_before);
    components = player_pages_before;
    destroys = deletes_before;
    Holder wrong_owner = h;
    wrong_owner.pages = {10001};
    CHECK(!destroy_holder(a, &wrong_owner) && components == player_pages_before && destroys == deletes_before);
    components = player_pages_before;
    destroys = deletes_before;
    uint32_t stack[]{1, 5, 0};
    std::memcpy(components[{h.pages[0], kHashInventory}].data(), stack, 12);
    EntityRef ref{1, 0, 0, 0, game_world(), nullptr};
    Entry entry;
    CHECK(freeze_holder(h, nullptr, nullptr, &ref, &entry));
    CHECK(entry.records.size() == 1 && entry.records[0].count == 5 && entry.records[0].length == 8 && writes == 1 &&
          converts == 1);
    components[{1, kHashSlotSelection}].resize(216);
    CHECK(reference_write(a, 1, 14, KILN_SLOT_ID(h.pages[0], 0)));
    uint64_t cell = 0;
    std::memcpy(&cell, components[{1, kHashSlotSelection}].data() + 14 * 8, 8);
    CHECK(cell == KILN_SLOT_ID(h.pages[0], 0));
    CHECK(!reference_write(a, 1, 13, cell));
    item_bytes[E.item_flags] = 2;
    relocate_page = h.pages[1];
    Record rebuilt{};
    rebuilt.item = 123;
    rebuilt.count = 1;
    rebuilt.slot = 8;
    auto rebuilt_wire = wire_record(rebuilt);
    KilnStorageRecord saved{};
    saved.slot = 8;
    saved.item = 123;
    saved.count = 1;
    saved.length = static_cast<uint8_t>(rebuilt_wire.size());
    std::memcpy(saved.data, rebuilt_wire.data(), rebuilt_wire.size());
    uint32_t why_rebuild = 0;
    CHECK(insert_record(a, h, saved, &why_rebuild));
    uint32_t stored = 0;
    std::memcpy(&stored, components[{h.pages[1], kHashInventory}].data(), 4);
    CHECK(stored == 123);
    uint32_t item_owner = 0;
    std::memcpy(&item_owner, components[{5000, 0xd7361788u}].data(), 4);
    CHECK(item_owner == h.entity);
    // 27054986: pidEntity moved +4. A GUID whose only nonzero byte is its last used to be mistaken for an empty
    // template, because the compiled-in +0x54c read the preceding four bytes and only the GUID's first twelve.
    const auto before_pid_shift = components;
    pid_at = 0x550;
    std::memset(item_bytes + 0x54c, 0, 20);
    item_bytes[0x55f] = 1;
    std::memset(components[{h.pages[1], kHashInventory}].data(), 0, 12);
    std::puts("  adapter: 27054986 pidEntity at +0x550");
    CHECK(insert_record(a, h, saved, &why_rebuild));
    components = before_pid_shift;
    std::memset(components[{h.pages[1], kHashInventory}].data(), 0, 12);
    item_bytes[0x55f] = 0;
    item_bytes[0x54c] = 1;  // a nonzero preceding field is not a template
    CHECK(!insert_record(a, h, saved, &why_rebuild) && why_rebuild == KIS_QUARANTINE_REBUILD);
    components = before_pid_shift;
    fake_api.constant = nullptr;
    std::memset(components[{h.pages[1], kHashInventory}].data(), 0, 12);
    CHECK(!insert_record(a, h, saved, &why_rebuild) && why_rebuild == KIS_QUARANTINE_REBUILD);
    components = before_pid_shift;
    item_bytes[E.item_flags] = 0;
    Record padded = rebuilt;
    padded.slot = 9;
    auto padded_wire = wire_record(padded);
    auto padded_saved = saved;
    padded_saved.slot = 9;
    padded_saved.length = static_cast<uint8_t>(padded_wire.size());
    std::memcpy(padded_saved.data, padded_wire.data(), padded_wire.size());
    const auto before_padding = components;
    CHECK(!insert_record(a, h, padded_saved, &why_rebuild) && why_rebuild == KIS_QUARANTINE_SLOT &&
          components == before_padding);
    const auto main_setup = components[{1, kHashInventorySetup}];
    CHECK(clear_holder_references(game_world(), 1, h));
    CHECK(kitems::storage::read<uint64_t>(components[{1, kHashSlotSelection}].data(), 14 * 8) == 0 &&
          components[{1, kHashInventorySetup}] == main_setup);
    std::puts("  adapter: full cleanup");
    CHECK(destroy_holder(a, &h) && destroys == 4);
    creates = 0;
    fail_create = true;
    std::puts("  adapter: failed page cleanup");
    CHECK(!create_holder(a, 1, 9, &h));
    CHECK(!h.entity && destroys == 5);
    fail_create = false;
    raise_create = true;
    std::puts("  adapter: create fault");
    CHECK(!create_holder(a, 1, 9, &h));
    raise_create = false;
    Record rec{};
    rec.item = 123;
    rec.slot = 3;
    rec.count = 5;
    for (unsigned i = 0; i < 6; ++i) {
        rec.present[i] = true;
        rec.options[i].assign(option_sizes[i], 0);
    }
    uint8_t memory[56]{};
    CHECK(memory_from_record(rec, memory));
    Record same{};
    CHECK(record_from_memory(memory, &same) && wire_record(rec) == wire_record(same));
    CHECK(same.present[0] && same.present[5]);
    Layout layout;
    std::string why;
    CHECK(derive_layout({0x1a68, 0x1aa4, 0x1dec, 0x1e28, 0x1e38, 0x1e44, 0x1e50, 56}, &layout, &why));
    S.layout = layout;
    std::vector<uint8_t> character(0x5500);
    uint64_t hash = 0;
    Inventory empty{};
    std::vector<uint8_t> encoded;
    encode(empty, &encoded);
    CHECK(character_witness(character.data(), &hash) && hash == witness(encoded));
    uint32_t witness_flags = 0;
    character[layout.main_pages] = 5;
    CHECK(character_witness(character.data(), &hash, 5, &witness_flags) && witness_flags == KIS_WITNESS_READ);
    character[layout.main_pages] = 6;
    CHECK(character_witness(character.data(), &hash, 5, &witness_flags) &&
          witness_flags == (KIS_WITNESS_READ | KIS_WITNESS_EXTRA_MAIN_PAGES));
    character[layout.main_pages] = 8;
    CHECK(character_witness(character.data(), &hash, 5, &witness_flags) &&
          (witness_flags & KIS_WITNESS_EXTRA_MAIN_PAGES));
    CHECK(character_witness(character.data(), &hash, 8, &witness_flags) && witness_flags == KIS_WITNESS_READ);
    character[layout.main_pages] = 5;
    character[layout.extra_pages] = 16;
    CHECK(character_witness(character.data(), &hash, 5, &witness_flags) && witness_flags == KIS_WITNESS_READ);
    character[layout.extra_pages] = 0;
    {
        // saves-io: a captured character without a backpack: main {5 pages, first 0, 2 records}, backpack left at its
        // default {0, 0, 0} by the game's Capture (storage_logic.h page_ranges_ok). It reads, as the same character
        // read at its join (backpack first = 2) does, with the same witness.
        uint8_t records[2 * 56]{};
        for (unsigned i = 0; i < 2; ++i) {
            Record r{};
            r.item = 40 + i;
            r.slot = static_cast<uint8_t>(i);
            r.count = 1;
            CHECK(memory_from_record(r, records + i * 56));
        }
        auto put32 = [&](int64_t at, uint32_t v) { std::memcpy(character.data() + at, &v, 4); };
        auto put64 = [&](int64_t at, uint64_t v) { std::memcpy(character.data() + at, &v, 8); };
        const uint8_t* list = records;
        std::memcpy(character.data() + layout.list, &list, 8);
        put64(layout.list + 8, 2);
        put64(layout.list + 16, 2);
        put32(layout.main_pages + 4, 0);
        put32(layout.main_pages + 8, 2);
        uint64_t captured = 0, read = 0;
        CHECK(character_witness(character.data(), &captured));
        put32(layout.extra_pages + 4, 2);
        CHECK(character_witness(character.data(), &read) && read == captured);
        put32(layout.extra_pages + 8, 1);  // a backpack record past the vector's end: still refused
        CHECK(!character_witness(character.data(), &read));
        std::memset(character.data() + layout.list, 0, 24);
        std::memset(character.data() + layout.main_pages + 4, 0, 8);
        std::memset(character.data() + layout.extra_pages + 4, 0, 8);
    }
    character[layout.main_pages] = 17;
    CHECK(!character_witness(character.data(), &hash));
    std::puts("  adapter: read fault");
    CHECK(!character_witness(reinterpret_cast<void*>(1), &hash));
    std::puts("storage native: service_tests");
    service_tests();
    std::puts("storage native: review_tests");
    review_tests();
    std::puts("storage native: holder_retry_tests");
    holder_retry_tests();
    std::puts("storage native: world_convention_tests");
    world_convention_tests();
    std::puts("storage native: leave_timeout_tests");
    leave_timeout_tests();
    std::puts("storage native: carried_tests");
    carried_tests();
    std::puts("storage native: new_character_join_tests");
    new_character_join_tests();
    new_character_carried_tests();
    std::puts("storage native: not_ready_line_tests");
    not_ready_line_tests();
    std::puts("storage native: guard_ready_tests");
    guard_ready_tests();
    std::puts("storage native: init_caps_test");
    HANDLE finished = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::thread retire;
    {
        std::lock_guard held(kitems::callback_mu);
        retire = std::thread([&] { kitems::storage_owner_retiring(987654, nullptr); SetEvent(finished); });
        CHECK(WaitForSingleObject(finished, 2000) == WAIT_OBJECT_0);
    }
    retire.join();
    CloseHandle(finished);
    init_caps_test(); // last: storage_init replaces the structural gate the tests above use
    std::printf("storage native: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
