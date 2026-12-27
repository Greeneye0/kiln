// SPDX-License-Identifier: MIT
#include "../../owner_retire.h"
// Tracked writes without the game: the table's layout (append-only) and a consumer built against v2 on it, what mods
// list and which names the program takes, one write over a fake component store (every status), the check one step
// later, the queue (order, cancel, owners, limits, world identity, the watch over waiting requests' entities), the
// delivery, the watchdog, the catalog, and the boundaries tests/parity.json shares with Kiln.TestKit's fake world.
#include "transform_fixture.h"
#include "../boot_programs.h"
#include "../transform_layout.h"
#include "../write_queue.h"
#include "../gate_frame.h"
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <memory>
#include <thread>
#include <type_traits>

// v2_consumer.cpp, compiled against the header 0.2.0-dev.26 shipped.
extern "C" bool v2_accepts(const void* table);
extern "C" void v2_call_all(const void* table);
extern "C" uint32_t v2_entries();
extern "C" uint32_t v2_table_size();
extern "C" uint32_t v2_cap_bits();
extern "C" uint32_t v2_struct_sizes(uint32_t* out, uint32_t capacity);

// The v2 table is a prefix of v3: nothing before write_submit moved, and the new entries follow in this order.
static_assert(offsetof(KilnWorldApi, status) == 184 && offsetof(KilnWorldApi, write_other) == 192);
static_assert(offsetof(KilnWorldApi, program_emit) == 232 && offsetof(KilnWorldApi, write_submit) == 240);
static_assert(offsetof(KilnWorldApi, write_cancel) == 248 && offsetof(KilnWorldApi, write_info) == 256);
static_assert(offsetof(KilnWorldApi, write_status) == 264 && offsetof(KilnWorldApi, write_declare) == 272);
static_assert(offsetof(KilnWorldApi, game_program_find) == 280);  // v3 ends there; v4 (0.2.0-dev.28) appends
// The managed mirrors (Kiln.World/WorldWrites.cs) and the test kit's fake are pinned to these.
static_assert(sizeof(KilnWorldWriteRequest) == 72 && offsetof(KilnWorldWriteRequest, data) == 24);
static_assert(offsetof(KilnWorldWriteRequest, change) == 32 && offsetof(KilnWorldWriteRequest, mod_id) == 56);
static_assert(sizeof(KilnWorldWriteResult) == 80 && offsetof(KilnWorldWriteResult, ticket) == 8);
static_assert(offsetof(KilnWorldWriteResult, before) == 48 && offsetof(KilnWorldWriteResult, reason) == 64);
static_assert(sizeof(KilnWorldWriteInfo) == 256 && offsetof(KilnWorldWriteInfo, writer_names) == 24);
static_assert(sizeof(KilnWorldWriteStatus) == 72 && offsetof(KilnWorldWriteStatus, submitted) == 32);
static_assert(KILN_WORLD_VERSION >= 3u && KILN_WORLD_CAP_TRACKED_WRITES == 8u);

using namespace kw;

namespace {
int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::fprintf(stderr, "FAIL %s\n", what);
    }
}

// Components as byte blocks per (entity, hash); counts what the write path did.
struct FakeStore final : WriteStore {
    std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> blocks;
    int reads = 0, marks = 0, formula_runs = 0, changes = 0;
    std::map<uint32_t, int> component_marks;
    uint32_t fault_mark_component = 0;
    bool fault_read = false, fault_mark = false, fault_formulas = false, fault_change = false, move_on_mark = false;
    std::vector<uint8_t> moved;
    bool read(uint32_t entity, const WriteType& type, const uint8_t** data, uint32_t* size) override {
        ++reads;
        *data = nullptr;
        *size = 0;
        if (fault_read) return false;
        auto at = blocks.find({entity, type.hash});
        if (at == blocks.end()) return true;
        *data = at->second.data();
        *size = static_cast<uint32_t>(at->second.size());
        return true;
    }
    bool mark(uint32_t entity, const WriteType& type, uint8_t** data, uint32_t* size) override {
        ++marks;
        ++component_marks[type.hash];
        *data = nullptr;
        *size = 0;
        if (fault_mark || type.hash == fault_mark_component) return false;
        auto at = blocks.find({entity, type.hash});
        if (at == blocks.end()) return true;
        if (move_on_mark) {
            moved = at->second;
            *data = moved.data();
        } else {
            *data = at->second.data();
        }
        *size = static_cast<uint32_t>(at->second.size());
        return true;
    }
    bool formulas(uint8_t* component, const WriteType&) override {
        ++formula_runs;
        if (fault_formulas) return false;
        // the game's clamp, as for Fuel: values[0] is held within 0..values[1]
        int32_t value, max;
        std::memcpy(&value, component + 8, 4);
        std::memcpy(&max, component + 12, 4);
        if (value > max) std::memcpy(component + 8, &max, 4);
        return true;
    }
    bool change(KilnWorldChangeFn fn, uint32_t entity, uint8_t* data, uint32_t size, void* user, bool* accepted) override {
        ++changes;
        if (fault_change) return false;
        *accepted = fn(entity, data, size, user);
        return true;
    }
    // Generations: an entity's SpawnTime; by default the id itself (stable), `gens` sets one, `no_gen` removes it.
    std::map<uint32_t, uint64_t> gens;
    std::set<uint32_t> no_gen;
    bool generation(uint32_t entity, uint64_t* out) override {
        if (no_gen.count(entity)) return false;
        const auto at = gens.find(entity);
        *out = at == gens.end() ? entity : at->second;
        return true;
    }
    // Incarnations of kiln.world's lifetime ledger: only those set here (none: none); `busy`: no answer now.
    std::map<uint32_t, uint32_t> incs;
    std::set<uint32_t> busy;
    Incarnation incarnation(uint32_t entity, uint32_t* out) override {
        if (busy.count(entity)) return Incarnation::Busy;
        const auto at = incs.find(entity);
        if (at == incs.end()) return Incarnation::None;
        *out = at->second;
        return Incarnation::Named;
    }
};

// A request as write_submit makes it for an entity with a generation (FakeStore's default: the id).
WriteJob job_of(uint32_t entity, uint32_t component, uint32_t offset, std::vector<uint8_t> data, uint32_t flags = 0) {
    WriteJob job;
    job.has_generation = true;
    job.generation = entity;
    job.entity = entity;
    job.component = component;
    job.offset = offset;
    job.length = static_cast<uint32_t>(data.size());
    job.data = std::move(data);
    job.flags = flags;
    return job;
}

std::vector<uint8_t> attribute_block(int32_t value, int32_t max) {
    std::vector<uint8_t> block(16);
    const uint32_t group = 0x05b0bf75;
    const uint16_t offset = 8;
    std::memcpy(block.data(), &group, 4);
    std::memcpy(block.data() + 4, &offset, 2);
    block[6] = 1;
    block[7] = 2;
    std::memcpy(block.data() + 8, &value, 4);
    std::memcpy(block.data() + 12, &max, 4);
    return block;
}

void declarations() {
    WriteDeclarations types;
    auto refused = types.add("alpha", {"Health", "Fuel", "bad-name", "keen::ecs::Health", "", "Health"});
    check(refused == std::vector<std::string>({"bad-name", "keen::ecs::Health", ""}), "names that are not component names are refused");
    check(types.count() == 2 && types.program_names() == std::vector<std::string>({"Health", "Fuel"}), "a repeated name counts once, order kept");
    types.add("beta", {"Fuel", "Scale"});
    WriteType type;
    uint32_t state = 99;
    check(types.lookup("alpha", write_hash("Fuel"), &type, &state) && state == KILN_WORLD_WRITES_PENDING && type.mods.size() == 2,
          "a listed type waits for the world");
    check(types.lookup("alpha", write_hash("Scale"), &type, &state) && state == KILN_WORLD_WRITES_NOT_LISTED,
          "a type another mod listed is not this mod's");
    check(types.lookup("", write_hash("Scale"), &type, &state) && state == KILN_WORLD_WRITES_PENDING, "no mod id: any listed type");
    check(!types.lookup("alpha", write_hash("Mana"), &type, &state) && state == KILN_WORLD_WRITES_NOT_DECLARED, "an unlisted type is not declared");
    types.set_unknown("Scale");
    types.set_program(true, false);
    check(types.lookup("beta", write_hash("Scale"), &type, &state) && state == KILN_WORLD_WRITES_UNKNOWN, "a name the world does not know stays refused");
    check(types.lookup("beta", write_hash("Fuel"), &type, &state) && state == KILN_WORLD_WRITES_READY, "the rest follow the program: ready");
    check(types.program_names() == std::vector<std::string>({"Health", "Fuel"}), "an unknown name leaves the program's list");
    uint32_t declared = 0, off = 0;
    types.counts(&declared, &off);
    check(declared == 2 && off == 1, "counts: two in the program, one refused");
    types.add_writer("Fuel", "fuel_setup", false);
    types.add_writer("Fuel", "actor_interaction", false);
    types.add_writer("Fuel", "fuel_init", true);
    types.add_writer("Mana", "mana_recharge", false);
    types.set_facts(write_hash("Fuel"), 16, true, true, true, false);
    check(types.lookup("", write_hash("Fuel"), &type, &state) && type.writers == 2 && type.init_writers == 1 &&
          type.writer_names == "fuel_setup, actor_interaction" && type.size == 16,
          "the game's writers of a listed type are counted and named, init programs apart");
    check(type.flags == (KILN_WORLD_WROTE_GAME_WRITES | KILN_WORLD_WROTE_ATTRIBUTE | KILN_WORLD_WROTE_BITS_KNOWN | KILN_WORLD_WROTE_SAVED),
          "facts keep the writer flag and carry attribute, saved, not replicated");
    check(types.lookup("", write_hash("Health"), &type, &state) && type.writers == 0 && type.flags == 0, "a type nobody else writes has no writer flag");
    types.clear_writers();
    check(types.lookup("", write_hash("Fuel"), &type, &state) && type.writers == 0 && !(type.flags & KILN_WORLD_WROTE_GAME_WRITES) &&
          (type.flags & KILN_WORLD_WROTE_SAVED), "a new world's scan starts from zero and keeps the facts");
    types.set_program(false, true);
    check(types.lookup("", write_hash("Fuel"), &type, &state) && state == KILN_WORLD_WRITES_OFF, "a refused program turns its types off");

    WriteDeclarations many;
    std::vector<std::string> names;
    for (int i = 0; i < 70; ++i) names.push_back("Type" + std::to_string(i));
    check(many.add("big", names).size() == 6, "one mod lists 64 names at most");
    names.clear();
    for (int i = 0; i < 40; ++i) names.push_back("Other" + std::to_string(i));
    many.add("more", names);
    check(many.lookup("more", write_hash("Other39"), &type, &state) && state == KILN_WORLD_WRITES_PENDING,
          "before a world says which names it has, every listed name waits");
    many.admit([](uint32_t) { return true; });
    check(many.count() == 104 && many.program_names().size() == kWriteMaxTypes, "the program takes 91 types, in listing order");
    check(many.lookup("more", write_hash("Other39"), &type, &state) && state == KILN_WORLD_WRITES_OVER_LIMIT, "a type past the limit says so");
    check(many.lookup("more", write_hash("Other26"), &type, &state) && state == KILN_WORLD_WRITES_PENDING &&
          many.lookup("more", write_hash("Other27"), &type, &state) && state == KILN_WORLD_WRITES_OVER_LIMIT,
          "the 91st is in, the 92nd is not (one of the engine's 92 accessors reads SpawnTime)");
    many.set_program(true, false);
    check(many.lookup("more", write_hash("Other39"), &type, &state) && state == KILN_WORLD_WRITES_OVER_LIMIT, "and it stays refused once the program runs");
    for (uint32_t s : {KILN_WORLD_WRITES_NOT_DECLARED, KILN_WORLD_WRITES_NOT_LISTED, KILN_WORLD_WRITES_UNKNOWN,
                       KILN_WORLD_WRITES_OVER_LIMIT, KILN_WORLD_WRITES_PENDING, KILN_WORLD_WRITES_OFF})
        check(!write_refusal(s, "Fuel", "alpha").empty(), "every refusal has a sentence");
    check(write_refusal(KILN_WORLD_WRITES_NOT_LISTED, "Fuel", "alpha").find("\"writes\": [\"Fuel\"]") != std::string::npos,
          "the sentence says what to add");

    // a mod whose "writes" could not be read at boot loads; every write of it is refused with what is wrong
    WriteDeclarations lists;
    lists.add("good", {"Fuel"});
    lists.refuse_list("bad", "\"writes\" must be a list of at most 64 component names");
    lists.admit([](uint32_t) { return true; });
    lists.set_program(true, false);
    check(lists.lookup("good", write_hash("Fuel"), &type, &state) && state == KILN_WORLD_WRITES_READY, "the other mods' lists stand");
    lists.lookup("bad", write_hash("Fuel"), &type, &state);
    check(state == KILN_WORLD_WRITES_LIST_REFUSED && lists.list_refusal("bad").find("at most 64") != std::string::npos,
          "the refused mod gets LIST_REFUSED for every type, with the reason kept");
    lists.lookup("bad", write_hash("Mana"), &type, &state);
    check(state == KILN_WORLD_WRITES_LIST_REFUSED && write_refusal(state, "Mana", "bad").find("the mod itself loaded") != std::string::npos,
          "also for a type nobody listed, and the sentence says the mod loaded");
    WriteJob j = job_of(7, write_hash("Fuel"), 0, {1});
    j.mod = "bad";
    FakeStore none;
    check(!write_run(j, &type, KILN_WORLD_WRITES_LIST_REFUSED, none) && j.status == KILN_WORLD_WRITE_NOT_DECLARED, "and its write is not declared");
}

void one_write() {
    WriteType plain;
    plain.name = "ScaleComponent";
    plain.hash = write_hash(plain.name);
    plain.state = KILN_WORLD_WRITES_READY;
    plain.writers = 3;
    plain.flags = KILN_WORLD_WROTE_GAME_WRITES | KILN_WORLD_WROTE_BITS_KNOWN | KILN_WORLD_WROTE_SAVED;
    FakeStore store;
    store.blocks[{7, plain.hash}] = {1, 2, 3, 4, 5, 6, 7, 8};

    auto job = job_of(7, plain.hash, 4, {9, 9});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE, "a write within the component is done");
    check(store.blocks[{7, plain.hash}] == std::vector<uint8_t>({1, 2, 3, 4, 9, 9, 7, 8}) && store.marks == 1, "only its bytes change, through one tracked mark");
    check(job.read && job.before == std::vector<uint8_t>({5, 6}) && job.after == std::vector<uint8_t>({9, 9}) && job.component_size == 8,
          "the result carries the bytes before and after");
    check(job.writers == 3 && job.out_flags == plain.flags && job.reason.empty(), "and what is known of the type");

    job = job_of(7, plain.hash, 4, {9, 9});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_UNCHANGED && store.marks == 1,
          "equal bytes: unchanged, and nothing is marked");

    job = job_of(8, plain.hash, 0, {1});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_NO_COMPONENT && !job.read &&
          job.reason.find("entity 8 has no ScaleComponent") != std::string::npos, "an entity without the component is named");

    job = job_of(7, plain.hash, 7, {1, 2});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_OUT_OF_RANGE && job.component_size == 8,
          "bytes past the end are refused with the live size");
    job = job_of(7, plain.hash, 0xFFFFFFF0u, {1, 2});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_OUT_OF_RANGE, "an offset that would wrap is refused");
    job = job_of(7, plain.hash, 0, {1, 2, 3, 4}, KILN_WORLD_WRITE_WHOLE);
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_OUT_OF_RANGE &&
          job.reason.find("4 bytes") != std::string::npos, "a whole value of another size is refused: a layout of another build");
    check(store.blocks[{7, plain.hash}] == std::vector<uint8_t>({1, 2, 3, 4, 9, 9, 7, 8}) && store.marks == 1, "none of the refusals wrote or marked");

    for (uint32_t state : {KILN_WORLD_WRITES_NOT_DECLARED, KILN_WORLD_WRITES_NOT_LISTED, KILN_WORLD_WRITES_UNKNOWN, KILN_WORLD_WRITES_OVER_LIMIT}) {
        job = job_of(7, plain.hash, 0, {1});
        job.mod = "alpha";
        check(!write_run(job, state == KILN_WORLD_WRITES_NOT_DECLARED ? nullptr : &plain, state, store) &&
              job.status == KILN_WORLD_WRITE_NOT_DECLARED && !job.reason.empty(), "a type that is not this mod's to write is not declared, with the reason");
    }
    for (uint32_t state : {KILN_WORLD_WRITES_PENDING, KILN_WORLD_WRITES_OFF}) {
        job = job_of(7, plain.hash, 0, {1});
        check(!write_run(job, &plain, state, store) && job.status == KILN_WORLD_WRITE_DROPPED, "no program: dropped");
    }
    check(store.marks == 1, "and none of those reached the store's write path");

    // the engine side faulting
    store.fault_read = true;
    job = job_of(7, plain.hash, 0, {1});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_FAULTED, "a faulting read fails the write");
    store.fault_read = false;
    store.fault_mark = true;
    job = job_of(7, plain.hash, 0, {42});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_FAULTED &&
          store.blocks[{7, plain.hash}][0] == 1, "a faulting tracked write leaves the bytes alone");
    store.fault_mark = false;
    store.move_on_mark = true;
    job = job_of(7, plain.hash, 0, {42});
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_FAULTED &&
          store.blocks[{7, plain.hash}][0] == 1 && store.moved[0] == 1, "another block than the one read is left alone");
    store.move_on_mark = false;

    // read-modify-write
    job = WriteJob();
    job.entity = 7;
    job.component = plain.hash;
    job.change = [](KilnEntity entity, void* data, uint32_t size, void* user) -> bool {
        auto* bytes = static_cast<uint8_t*>(data);
        *static_cast<uint32_t*>(user) = entity * 1000 + size;
        bytes[0] = static_cast<uint8_t>(bytes[0] + 10);
        return true;
    };
    uint32_t seen = 0;
    job.user = &seen;
    WriteJob revoked = job;
    revoked.owner = 987654;
    kiln::retire::mark(revoked.owner);
    check(!write_run(revoked, &plain, KILN_WORLD_WRITES_READY, store) &&
          revoked.status == KILN_WORLD_WRITE_DROPPED && seen == 0, "revocation closes even a detached change");
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE && seen == 7008,
          "a change callback gets the entity and the whole component");
    check(store.blocks[{7, plain.hash}][0] == 11 && job.offset == 0 && job.length == 8 && job.before[0] == 1 && job.after[0] == 11,
          "its edit is written, the result spans the component");
    job.change = [](KilnEntity, void* data, uint32_t, void*) -> bool {
        static_cast<uint8_t*>(data)[0] = 99;
        return false;
    };
    const int marks = store.marks;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_REFUSED &&
          store.blocks[{7, plain.hash}][0] == 11 && store.marks == marks, "a callback that returns false changes nothing: it edited a copy");
    job.change = [](KilnEntity, void*, uint32_t, void*) -> bool { return true; };
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_UNCHANGED && store.marks == marks,
          "a callback that changes nothing marks nothing");
    store.fault_change = true;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_FAULTED && store.marks == marks,
          "a faulting callback fails the write before anything is marked");
    store.fault_change = false;
    store.blocks[{9, plain.hash}] = std::vector<uint8_t>(kWriteMaxComponent + 1);
    job.entity = 9;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_OUT_OF_RANGE, "a component too big to copy is refused");
    auto partial = job_of(9, plain.hash, kWriteMaxComponent - 1, {5, 6});
    check(!write_run(partial, &plain, KILN_WORLD_WRITES_READY, store) && partial.status == KILN_WORLD_WRITE_DONE, "a field of a big component can still be written");

    // attributes
    WriteType fuel;
    fuel.name = "Fuel";
    fuel.hash = write_hash(fuel.name);
    fuel.state = KILN_WORLD_WRITES_READY;
    fuel.flags = KILN_WORLD_WROTE_ATTRIBUTE;
    store.blocks[{20, fuel.hash}] = attribute_block(100, 6400);
    const int32_t over = 9000;
    std::vector<uint8_t> value(4);
    std::memcpy(value.data(), &over, 4);
    job = job_of(20, fuel.hash, 8, value);
    check(!write_run(job, &fuel, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE && store.formula_runs == 1,
          "an attribute's formulas run after its write");
    int32_t held = 0;
    std::memcpy(&held, job.after.data(), 4);
    check(held == 6400, "and the result says what the game made of the value (the clamp)");
    auto header = attribute_block(5, 6400);
    header[7] = 9;
    job = job_of(20, fuel.hash, 0, header, KILN_WORLD_WRITE_WHOLE);
    check(!write_run(job, &fuel, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_REFUSED &&
          job.reason.find("World.Update") != std::string::npos && store.blocks[{20, fuel.hash}][7] == 2,
          "an attribute's header cannot be changed");
    job = job_of(20, fuel.hash, 0, attribute_block(5, 6400), KILN_WORLD_WRITE_WHOLE);
    check(!write_run(job, &fuel, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE && store.formula_runs == 2,
          "a whole attribute with the game's own header is written");
    store.fault_formulas = true;
    job = job_of(20, fuel.hash, 8, value);
    check(!write_run(job, &fuel, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_FAULTED, "faulting formulas are reported");
    store.fault_formulas = false;

    // the check one step later
    job = job_of(7, plain.hash, 1, {77}, KILN_WORLD_WRITE_VERIFY);
    check(write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE, "a write that asks for the check is held");
    write_check(job, &plain, store);
    check(job.out_flags & KILN_WORLD_WROTE_CHECKED && job.out_flags & KILN_WORLD_WROTE_KEPT, "bytes the game left alone are kept");
    job = job_of(7, plain.hash, 1, {78}, KILN_WORLD_WRITE_VERIFY);
    check(write_run(job, &plain, KILN_WORLD_WRITES_READY, store), "held again");
    store.blocks[{7, plain.hash}][1] = 3;  // the game's own writer ran
    write_check(job, &plain, store);
    check((job.out_flags & KILN_WORLD_WROTE_CHECKED) && !(job.out_flags & KILN_WORLD_WROTE_KEPT) && job.status == KILN_WORLD_WRITE_DONE,
          "bytes the game wrote over are checked, not kept; the write still happened");
    job = job_of(7, plain.hash, 1, {79}, KILN_WORLD_WRITE_VERIFY);
    check(write_run(job, &plain, KILN_WORLD_WRITES_READY, store), "held a third time");
    store.blocks.erase({7, plain.hash});
    write_check(job, &plain, store);
    check((job.out_flags & KILN_WORLD_WROTE_CHECKED) && !(job.out_flags & KILN_WORLD_WROTE_KEPT), "an entity gone one step later is not kept");
    WriteType alone = plain;  // a type no program of the game writes: nothing can write over it
    alone.writers = 0;
    alone.flags = 0;
    store.blocks[{7, plain.hash}] = {1, 2, 3, 4, 5, 6, 7, 8};
    job = job_of(7, plain.hash, 1, {80}, KILN_WORLD_WRITE_VERIFY);
    check(!write_run(job, &alone, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE &&
          !(job.out_flags & KILN_WORLD_WROTE_CHECKED), "a type with no other writer is answered at once, unchecked");
    fuel.writers = 2;
    job = job_of(20, fuel.hash, 8, std::vector<uint8_t>(4, 0), KILN_WORLD_WRITE_VERIFY);
    check(write_run(job, &fuel, KILN_WORLD_WRITES_READY, store), "an attribute write is held too");
    job = job_of(20, fuel.hash, 8, std::vector<uint8_t>(4, 0), KILN_WORLD_WRITE_VERIFY);
    check(!write_run(job, &fuel, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_UNCHANGED, "an unchanged write needs no check");
}

// A pair prepares both copies and marks both components before either block can change.
// kiln.world's lifetime ledger (dev.33): a request that named the entity's incarnation at submit writes only to that
// incarnation, right before the write; the SpawnTime alone cannot tell two entities of one step apart.
void incarnation_writes() {
    WriteType plain;
    plain.name = "ScaleComponent";
    plain.hash = write_hash(plain.name);
    plain.state = KILN_WORLD_WRITES_READY;
    FakeStore store;
    store.blocks[{7, plain.hash}] = {1, 2, 3, 4, 5, 6, 7, 8};
    store.incs[7] = 41;
    auto job = job_of(7, plain.hash, 0, {9});
    job.incarnation = 41;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE && store.blocks[{7, plain.hash}][0] == 9,
          "incarnation: the same incarnation writes");
    store.incs[7] = 42;  // the id reborn, SpawnTime the same (the store's default generation)
    job = job_of(7, plain.hash, 0, {8});
    job.incarnation = 41;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_NO_COMPONENT &&
              job.reason == write_reborn(7) && store.blocks[{7, plain.hash}][0] == 9 && !job.read,
          "incarnation: another incarnation under the same SpawnTime refuses, nothing read or written");
    store.incs.erase(7);  // forgotten (the invalidation epoch)
    job = job_of(7, plain.hash, 0, {8});
    job.incarnation = 41;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_NO_COMPONENT &&
              store.blocks[{7, plain.hash}][0] == 9 && job.reason.find("given to") == std::string::npos,
          "incarnation: forgetting the record refuses without claiming ID reuse");
    job = job_of(7, plain.hash, 0, {8});  // a request without one (no ledger, or an entity from before coverage): as before
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE && store.blocks[{7, plain.hash}][0] == 8,
          "incarnation: a request without one is checked by its SpawnTime only, as before");
    WriteType b;
    b.name = "DynamicAggro";
    b.hash = write_hash(b.name);
    b.state = KILN_WORLD_WRITES_READY;
    store.blocks[{7, b.hash}] = {5, 6};
    store.incs[7] = 43;
    WritePairJob pair;
    pair.entity = 7, pair.component_a = plain.hash, pair.component_b = b.hash, pair.has_generation = true, pair.generation = 7;
    pair.incarnation = 42;
    pair.change = [](uint8_t* a, uint32_t, uint8_t*, uint32_t, void*) -> bool { a[0] = 1; return true; };
    write_run_pair(pair, &plain, plain.state, &b, b.state, store);
    check(pair.status == KILN_WORLD_WRITE_NO_COMPONENT && pair.reason == write_reborn(7) && store.blocks[{7, plain.hash}][0] == 8,
          "incarnation: a pair write to another incarnation refuses");
}

// A busy ledger (a writer mid-section on another thread) is no answer: the request fails without a write, and its reason
// never says the id was given to another entity (a holder drops a stale entity for good).
void incarnation_busy_writes() {
    WriteType plain;
    plain.name = "ScaleComponent";
    plain.hash = write_hash(plain.name);
    plain.state = KILN_WORLD_WRITES_READY;
    FakeStore store;
    store.blocks[{7, plain.hash}] = {1, 2, 3, 4, 5, 6, 7, 8};
    store.incs[7] = 41;
    store.busy.insert(7);
    auto job = job_of(7, plain.hash, 0, {9});
    job.incarnation = 41;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_FAULTED &&
              job.reason == write_unanswered(7) && job.reason.find("given to") == std::string::npos &&
              store.blocks[{7, plain.hash}][0] == 1 && !job.read,
          "incarnation busy: no answer fails as a fault, nothing read or written, never another entity");
    store.busy.clear();
    job = job_of(7, plain.hash, 0, {9});
    job.incarnation = 41;
    check(!write_run(job, &plain, KILN_WORLD_WRITES_READY, store) && job.status == KILN_WORLD_WRITE_DONE && store.blocks[{7, plain.hash}][0] == 9,
          "incarnation busy: the same request once the ledger answers writes");
    WriteType b;
    b.name = "DynamicAggro";
    b.hash = write_hash(b.name);
    b.state = KILN_WORLD_WRITES_READY;
    store.blocks[{7, b.hash}] = {5, 6};
    store.busy.insert(7);
    WritePairJob pair;
    pair.entity = 7, pair.component_a = plain.hash, pair.component_b = b.hash, pair.has_generation = true, pair.generation = 7;
    pair.incarnation = 41;
    pair.change = [](uint8_t* a, uint32_t, uint8_t*, uint32_t, void*) -> bool { a[0] = 1; return true; };
    write_run_pair(pair, &plain, plain.state, &b, b.state, store);
    check(pair.status == KILN_WORLD_WRITE_FAULTED && pair.reason == write_unanswered(7) && store.blocks[{7, plain.hash}][0] == 9,
          "incarnation busy: a pair write fails as a fault, never another entity");
    // the check one step later: a busy ledger cannot say the bytes were kept
    job = job_of(7, plain.hash, 0, {9});
    job.incarnation = 41;
    job.after = {9};
    write_check(job, &plain, store);
    check((job.out_flags & KILN_WORLD_WROTE_CHECKED) && !(job.out_flags & KILN_WORLD_WROTE_KEPT),
          "incarnation busy: the check is not answered kept");
    store.busy.clear();
    job.out_flags = 0;
    write_check(job, &plain, store);
    check((job.out_flags & KILN_WORLD_WROTE_KEPT) != 0, "incarnation busy: answered again, the same incarnation's bytes are kept");
}

void pair_writes() {
    WriteType a, b;
    a.name = "SelectedTargets";
    a.hash = write_hash(a.name);
    a.state = KILN_WORLD_WRITES_READY;
    b.name = "DynamicAggro";
    b.hash = write_hash(b.name);
    b.state = KILN_WORLD_WRITES_READY;
    const std::vector<uint8_t> before_a{1, 2, 3, 4}, before_b{5, 6, 7};
    const std::vector<uint8_t> after_a{9, 2, 3, 4}, after_b{5, 8, 7};
    FakeStore store;
    WritePairJob job;
    uint32_t seen = 0;
    auto reset = [&] {
        store = FakeStore{};
        store.blocks[{7, a.hash}] = before_a;
        store.blocks[{7, b.hash}] = before_b;
        job = WritePairJob{};
        job.entity = 7;
        job.component_a = a.hash;
        job.component_b = b.hash;
        job.has_generation = true;
        job.generation = 7;
        job.mod = "alpha";
        job.change = [](uint8_t* a, uint32_t a_size, uint8_t* b, uint32_t b_size, void* user) -> bool {
            *static_cast<uint32_t*>(user) = a_size * 100 + b_size;
            a[0] = 9;
            b[1] = 8;
            return true;
        };
        seen = 0;
        job.user = &seen;
    };
    auto run = [&] { write_run_pair(job, &a, a.state, &b, b.state, store); };
    auto untouched = [&] { return store.blocks.at({7, a.hash}) == before_a && store.blocks.at({7, b.hash}) == before_b; };
    auto snapshots = [&] {
        return job.read && job.before_a == before_a && job.after_a == before_a && job.before_b == before_b && job.after_b == before_b;
    };
    int previous_checks = checks, previous_failures = failures;
    auto report = [&](const char* name) {
        std::printf("world pair writes: %s: %d checks, %d failures\n", name, checks - previous_checks, failures - previous_failures);
        previous_checks = checks;
        previous_failures = failures;
    };

    reset();
    store.blocks.erase({7, a.hash});
    run();
    check(job.status == KILN_WORLD_WRITE_NO_COMPONENT && job.reason.find(a.name) != std::string::npos && !job.read,
          "pair missing A: no component, naming A");
    check(store.blocks.size() == 1 && store.blocks.at({7, b.hash}) == before_b && store.marks == 0 && seen == 0,
          "pair missing A: B untouched, no mark or callback");
    report("missing A");

    reset();
    store.blocks.erase({7, b.hash});
    run();
    check(job.status == KILN_WORLD_WRITE_NO_COMPONENT && job.reason.find(b.name) != std::string::npos && !job.read,
          "pair missing B: no component, naming B");
    check(store.blocks.size() == 1 && store.blocks.at({7, a.hash}) == before_a && store.marks == 0 && seen == 0,
          "pair missing B: A untouched, no mark or callback");
    report("missing B");

    reset();
    store.fault_mark_component = b.hash;
    run();
    check(job.status == KILN_WORLD_WRITE_FAULTED && !job.reason.empty(), "pair mark B faults: faulted with a reason");
    check(untouched() && store.marks == 2 && store.component_marks[a.hash] == 1 && store.component_marks[b.hash] == 1,
          "pair mark B faults: A was marked first, neither component was written");
    check(snapshots(), "pair mark B faults: both results still describe the original bytes");
    report("mark B faults");

    reset();
    store.move_on_mark = true;
    run();
    check(job.status == KILN_WORLD_WRITE_FAULTED && job.reason.find("another block") != std::string::npos,
          "pair marked block differs: faulted, naming another block");
    check(untouched() && store.moved == before_a && store.marks == 1 && snapshots(),
          "pair marked block differs: originals and returned block untouched, B not marked");
    report("marked block differs");

    for (bool absent : {false, true}) {
        reset();
        if (absent) store.no_gen.insert(7);
        else store.gens[7] = 8;
        run();
        check(job.status == KILN_WORLD_WRITE_NO_COMPONENT && job.reason == write_replaced(7),
              "pair generation changed or missing: same lifetime refusal as a single write");
        check(untouched() && store.reads == 0 && store.marks == 0 && seen == 0 && !job.read,
              "pair generation changed or missing: neither component read, marked or written");
    }
    report("generation changed or missing");

    reset();
    job.lost = true;
    run();
    check(job.status == KILN_WORLD_WRITE_NO_COMPONENT && job.reason == write_lost(7, a.name),
          "pair lost: same lost-entity refusal as a single write");
    check(untouched() && store.reads == 0 && store.marks == 0 && seen == 0 && !job.read,
          "pair lost: no read, callback, mark or write");
    report("lost");

    reset();
    job.component_b = a.hash;
    write_run_pair(job, &a, a.state, &a, a.state, store);
    check(job.status == KILN_WORLD_WRITE_REFUSED && job.reason == "the two components must differ",
          "pair same component twice: refused with the specified reason");
    check(untouched() && store.reads == 0 && store.marks == 0 && seen == 0, "pair same component twice: refused before any access");
    report("same component twice");

    for (WriteType* attribute : {&a, &b}) {
        reset();
        attribute->flags = KILN_WORLD_WROTE_ATTRIBUTE;
        run();
        attribute->flags = 0;
        check(job.status == KILN_WORLD_WRITE_REFUSED && job.reason == "attributes are not supported in a pair write",
              "pair attribute A or B: refused with the specified reason");
        check(untouched() && store.reads == 0 && store.marks == 0 && store.formula_runs == 0 && seen == 0,
              "pair attribute A or B: neither component accessed or formulas run");
    }
    report("attribute type");

    reset();
    job.change = [](uint8_t* a, uint32_t, uint8_t* b, uint32_t, void*) -> bool { a[0] = 99; b[0] = 99; return false; };
    run();
    check(job.status == KILN_WORLD_WRITE_REFUSED && !job.reason.empty(), "pair change returns false: refused with a reason");
    check(untouched() && store.marks == 0 && snapshots(), "pair change returns false: only copies changed, both before/after equal");
    report("change returns false");

    reset();
    job.change = [](uint8_t*, uint32_t, uint8_t*, uint32_t, void*) -> bool { return true; };
    run();
    check(job.status == KILN_WORLD_WRITE_UNCHANGED && job.reason.empty(), "pair unchanged: unchanged without a refusal");
    check(untouched() && store.marks == 0 && snapshots(), "pair unchanged: both snapshots right and nothing marked");
    report("unchanged");

    reset();
    store.fault_change = true;  // internal C++ callback, not the store's guarded mod-callback path
    run();
    check(job.status == KILN_WORLD_WRITE_DONE && job.reason.empty() && seen == 403 && store.changes == 0,
          "pair success: direct callback gets both live sizes and user data");
    check(store.blocks.at({7, a.hash}) == after_a && store.blocks.at({7, b.hash}) == after_b,
          "pair success: both prepared copies written");
    check(store.marks == 2 && store.component_marks[a.hash] == 1 && store.component_marks[b.hash] == 1,
          "pair success: each component marked exactly once");
    check(job.read && job.before_a == before_a && job.after_a == after_a && job.before_b == before_b && job.after_b == after_b,
          "pair success: before and after right for both components");
    report("success");

    for (uint32_t large : {a.hash, b.hash}) {
        reset();
        store.blocks[{7, large}].resize(kWriteMaxComponent + 1);
        const auto before = store.blocks;
        run();
        check(job.status == KILN_WORLD_WRITE_OUT_OF_RANGE && job.reason.find(large == a.hash ? a.name : b.name) != std::string::npos,
              "pair oversize A or B: out of range, naming the component");
        check(store.blocks == before && store.marks == 0 && seen == 0 && !job.read,
              "pair oversize A or B: no callback, mark or bytes written");
    }
    report("oversize");

    for (bool first : {true, false}) {
        for (uint32_t state : {KILN_WORLD_WRITES_NOT_DECLARED, KILN_WORLD_WRITES_NOT_LISTED, KILN_WORLD_WRITES_UNKNOWN,
                               KILN_WORLD_WRITES_OVER_LIMIT, KILN_WORLD_WRITES_PENDING, KILN_WORLD_WRITES_OFF,
                               KILN_WORLD_WRITES_LIST_REFUSED}) {
            reset();
            const WriteType* refused = state == KILN_WORLD_WRITES_NOT_DECLARED ? nullptr : (first ? &a : &b);
            write_run_pair(job, first ? refused : &a, first ? state : a.state, first ? &b : refused, first ? b.state : state, store);
            const bool never = state == KILN_WORLD_WRITES_PENDING || state == KILN_WORLD_WRITES_OFF;
            check(job.status == (never ? KILN_WORLD_WRITE_DROPPED : KILN_WORLD_WRITE_NOT_DECLARED) &&
                  job.reason == write_refusal(state, refused ? refused->name : "", job.mod),
                  "pair type A or B not ready: same status and refusal as a single write");
            check(untouched() && store.reads == 0 && store.marks == 0 && seen == 0, "pair type A or B not ready: no access");
        }
    }
    report("types known and ready");

    reset();
    store.fault_read = true;
    run();
    check(job.status == KILN_WORLD_WRITE_FAULTED && !job.reason.empty(), "pair read faults: faulted with a reason");
    check(untouched() && store.marks == 0 && seen == 0 && !job.read, "pair read faults: no callback, mark or write");
    report("read faults");

    for (bool first : {true, false}) {
        reset();
        job.user = &first;
        job.change = [](uint8_t* a, uint32_t, uint8_t* b, uint32_t, void* user) -> bool {
            if (*static_cast<bool*>(user)) a[0] = 9;
            else b[1] = 8;
            return true;
        };
        run();
        check(job.status == KILN_WORLD_WRITE_DONE && store.component_marks[a.hash] == 1 && store.component_marks[b.hash] == 1,
              "pair only one changes: still marks both components before committing");
        check(job.read && job.before_a == before_a && job.before_b == before_b &&
              job.after_a == (first ? after_a : before_a) && job.after_b == (first ? before_b : after_b) &&
              store.blocks.at({7, a.hash}) == job.after_a && store.blocks.at({7, b.hash}) == job.after_b,
              "pair only one changes: both snapshots and live blocks right");
    }
    report("only one component changes");
}

void test_gate_pair_submit_installs_done() {
    const int before_checks = checks, before_failures = failures;
    WriteType a, b;
    a.name = "SelectedTargets", a.hash = write_hash(a.name), a.state = KILN_WORLD_WRITES_READY;
    b.name = "DynamicAggro", b.hash = write_hash(b.name), b.state = KILN_WORLD_WRITES_READY;
    for (int mode = 0; mode < 5; ++mode) {
        struct State { int changes = 0, callbacks = 0, applied = 0; uint32_t status = 99; } state;
        auto change = [](uint8_t* a, uint32_t, uint8_t* b, uint32_t, void* u) {
            ++static_cast<State*>(u)->changes;
            a[0] = 9, b[1] = 8;
            return true;
        };
        auto callback = [](const KilnWorldWriteResult* r, void* u) {
            auto& s = *static_cast<State*>(u);
            ++s.callbacks;
            s.status = r->status;
            if (r->status == KILN_WORLD_WRITE_DONE) ++s.applied;
        };
        auto job = write_pair_job(91, 7, a.hash, b.hash, change, callback, &state);
        check(job.callback == callback && job.user == &state && job.pair_change == change,
              "test_gate_pair_submit_installs_done: shared production constructor installs callback and context");
        job.epoch = 1, job.has_generation = true, job.generation = 7;
        FakeStore store;
        store.blocks[{7, a.hash}] = {1, 2};
        store.blocks[{7, b.hash}] = {3, 4};
        WriteQueue q;
        uint64_t ticket = 0;
        if (mode == 1) {
            job.status = KILN_WORLD_WRITE_NOT_DECLARED;
            q.reject(std::move(job), 10, &ticket);
        } else {
            q.submit(std::move(job), 10, &ticket);
            if (mode == 4) q.drop_stale(2, 11);
            else {
                auto batch = q.take(1);
                if (mode == 2) store.fault_mark_component = b.hash;
                if (mode == 3) store.blocks.erase({7, b.hash});
                write_run_pair(batch[0], &a, a.state, &b, b.state, store);
                q.complete(std::move(batch[0]), 11);
                q.end_update();
            }
        }
        auto done = q.drain();
        check(done.size() == 1 && done[0].callback == callback && done[0].ticket == ticket,
              "test_gate_pair_submit_installs_done: callback survives submit, rejection and application");
        const auto delivered = write_deliver(q, done, [](KilnOwner) { return true; }, [&](WriteJob& j) {
            KilnWorldWriteResult r{};
            r.size = sizeof r, r.status = j.status, r.ticket = j.ticket;
            r.before = j.read ? j.before.data() : nullptr, r.after = j.read ? j.after.data() : nullptr;
            j.callback(&r, j.user);
        });
        check(delivered == 1 && state.callbacks == 1 && q.outstanding() == 0,
              "test_gate_pair_submit_installs_done: exactly one callback delivered and its place released");
        check(state.applied == (mode == 0 ? 1 : 0) &&
              (mode == 0 || store.blocks.at({7, a.hash}) == std::vector<uint8_t>({1, 2})),
              "test_gate_pair_submit_installs_done: failed pair commits never create a successful receipt");
    }
    const std::string here = std::string(__FILE__).substr(0, std::string(__FILE__).find_last_of('/') + 1);
    std::ifstream in(here + "../writes.cpp");
    const std::string source((std::istreambuf_iterator<char>(in)), {});
    check(source.find("write_pair_job(g_owner, entity, component_a, component_b, change, done, user)") != std::string::npos,
          "test_gate_pair_submit_installs_done: production pair submission uses the tested constructor");
    std::printf("test_gate_pair_submit_installs_done: %d checks, %d failures\n", checks - before_checks, failures - before_failures);
}

struct DeclarationHost {
    WriteDeclarations types;
    KilnOwner owner = 0;
    std::string who;
    bool frozen = false;
    unsigned calls = 0;
};
DeclarationHost* g_declaration_host = nullptr;

void test_ai_target_early_declaration() {
    const int before_checks = checks, before_failures = failures;
    DeclarationHost host;
    g_declaration_host = &host;
    auto declare = [](KilnOwner owner, KilnStr who, const KilnStr* names, uint32_t count) -> KilnResult {
        auto& h = *g_declaration_host;
        ++h.calls;
        if (h.frozen) return KILN_ERR_UNAVAILABLE;
        h.owner = owner, h.who.assign(who.ptr, who.len);
        std::vector<std::string> list;
        for (uint32_t i = 0; i < count; ++i) list.emplace_back(names[i].ptr, names[i].len);
        return h.types.add(h.who, list).empty() ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    };
    gateframe::AiTargetDeclaration state;
    check(state.run(91, declare) && state.attempted && state.result == KILN_OK && state.reason.empty(),
          "test_ai_target_early_declaration: boot declaration stores success before names freeze");
    check(host.owner == 91 && host.who == "kiln.world" &&
          host.types.program_names() == std::vector<std::string>({"DynamicAggro", "SelectedTargets"}),
          "test_ai_target_early_declaration: exact owner, service and two names, without CurrentTransform");
    host.frozen = true;
    check(!state.run(91, declare) && host.calls == 1 && state.result == KILN_OK,
          "test_ai_target_early_declaration: no late redeclaration after program access freezes");
    gateframe::AiTargetDeclaration refused;
    check(refused.run(91, declare) && refused.result == KILN_ERR_UNAVAILABLE &&
          refused.reason == "gate:unmapped: ai.target: kiln.world could not declare DynamicAggro and SelectedTargets for tracked writes (rc " +
                            std::to_string(KILN_ERR_UNAVAILABLE) + ")",
          "test_ai_target_early_declaration: refusal result and exact reason retained for later backend");
    const auto calls = host.calls;
    check(!refused.run(91, declare) && host.calls == calls && refused.result == KILN_ERR_UNAVAILABLE,
          "test_ai_target_early_declaration: failure is attempted and logged only once");
    const std::string here = std::string(__FILE__).substr(0, std::string(__FILE__).find_last_of('/') + 1);
    std::ifstream in(here + "../world.cpp");
    const std::string source((std::istreambuf_iterator<char>(in)), {});
    const auto init = source.find("const bool hooked = programs_init();");
    const auto declaration = source.find("gate_frame_declare_ai_target();", init);
    const auto first_registration = source.find("register_program(owner,", init);
    const auto defines = source.find("wraps_define_row(F.programs);", init);
    check(init != std::string::npos && declaration != std::string::npos && declaration < defines && declaration < first_registration,
          "test_ai_target_early_declaration: production boot declares after programs_init and before registration");
    g_declaration_host = nullptr;
    std::printf("test_ai_target_early_declaration: %d checks, %d failures\n", checks - before_checks, failures - before_failures);
}

// A queued pair is still one WriteJob: the queue owns its ticket, bounds, lifetime watch and completion.
void queued_pairs() {
    WriteType a, b;
    a.name = "SelectedTargets";
    a.hash = write_hash(a.name);
    a.state = KILN_WORLD_WRITES_READY;
    b.name = "DynamicAggro";
    b.hash = write_hash(b.name);
    b.state = KILN_WORLD_WRITES_READY;
    const std::vector<uint8_t> before_a{1, 2}, before_b{3, 4, 5};
    const std::vector<uint8_t> after_a{9, 2}, after_b{3, 8, 5};
    FakeStore store;
    int calls = 0;
    auto reset = [&] {
        store = FakeStore{};
        store.blocks[{7, a.hash}] = before_a;
        store.blocks[{7, b.hash}] = before_b;
        store.blocks[{900, a.hash}] = {0};
        calls = 0;
    };
    auto make = [&] {
        WriteJob job;
        job.owner = 91;
        job.entity = 7;
        job.component = a.hash;
        job.component_b = b.hash;
        job.pair_change = [](uint8_t* a, uint32_t, uint8_t* b, uint32_t, void* user) -> bool {
            ++*static_cast<int*>(user);
            a[0] = 9;
            b[1] = 8;
            return true;
        };
        job.user = &calls;
        job.mod = "internal";
        job.epoch = 1;
        job.has_generation = true;
        job.generation = 7;
        return job;
    };
    auto apply = [&](WriteJob& job) {
        if (job.component_b) write_run_pair(job, &a, a.state, &b, b.state, store);
        else write_run(job, &a, a.state, store);
    };
    auto unchanged = [&] { return store.blocks.at({7, a.hash}) == before_a && store.blocks.at({7, b.hash}) == before_b; };
    auto present = [&](const WriteJob& job) {
        for (uint32_t hash : {job.component, job.component_b}) {
            if (!hash) continue;
            const uint8_t* data = nullptr;
            uint32_t size = 0;
            if (store.read(job.entity, hash == a.hash ? a : b, &data, &size) && (!data || !size)) return false;
        }
        return true;
    };
    int previous_checks = checks, previous_failures = failures;
    auto report = [&](const char* name) {
        std::printf("world queued pair: %s: %d checks, %d failures\n", name, checks - previous_checks, failures - previous_failures);
        previous_checks = checks;
        previous_failures = failures;
    };

    reset();
    {
        WriteQueue q;
        uint64_t ticket = 0;
        check(q.submit(make(), 10, &ticket) == KILN_OK && ticket && q.waiting() == 1 && q.outstanding() == 1,
              "queued pair success: one request and one ticket");
        auto batch = q.take(1);
        check(batch.size() == 1 && batch[0].component == a.hash && batch[0].component_b == b.hash && batch[0].owner == 91 &&
              batch[0].mod == "internal" && batch[0].epoch == 1 && batch[0].pair_change && batch[0].user == &calls,
              "queued pair success: queue preserves both components and the callback context");
        apply(batch[0]);
        check(batch[0].status == KILN_WORLD_WRITE_DONE && calls == 1 && store.component_marks[a.hash] == 1 &&
              store.component_marks[b.hash] == 1 && store.blocks.at({7, a.hash}) == after_a && store.blocks.at({7, b.hash}) == after_b,
              "queued pair success: both components written and marked exactly once");
        q.complete(std::move(batch[0]), 11);
        q.end_update();
        auto done = q.drain();
        check(done.size() == 1 && done[0].ticket == ticket && done[0].status == KILN_WORLD_WRITE_DONE && done[0].steps == 1 && done[0].read &&
              done[0].before == before_a && done[0].after == after_a && done[0].before_b == before_b && done[0].after_b == after_b,
              "queued pair success: completion retains both before/after snapshots under the same ticket");
        check(q.counters().submitted == 1 && q.counters().written == 1 && q.counters().failed == 0 && q.outstanding() == 1,
              "queued pair success: counted once until delivery");
        q.end_delivery();
        check(q.outstanding() == 0, "queued pair success: delivery frees one place");
    }
    report("success");

    for (bool missing : {true, false}) {
        reset();
        WriteQueue q;
        q.submit(make(), 0, nullptr);
        if (missing) store.blocks.erase({7, b.hash});
        else store.fault_mark_component = b.hash;
        auto batch = q.take(1);
        apply(batch[0]);
        check(batch[0].status == (missing ? KILN_WORLD_WRITE_NO_COMPONENT : KILN_WORLD_WRITE_FAULTED) && !batch[0].reason.empty(),
              "queued pair all-or-nothing: missing B or faulting mark B reports failure");
        check(store.blocks.at({7, a.hash}) == before_a && (missing || store.blocks.at({7, b.hash}) == before_b) &&
              store.marks == (missing ? 0 : 2) && calls == (missing ? 0 : 1),
              "queued pair all-or-nothing: neither failure writes any component bytes");
        check(missing ? !batch[0].read : (batch[0].read && batch[0].before == before_a && batch[0].after == before_a &&
                                         batch[0].before_b == before_b && batch[0].after_b == before_b),
              "queued pair all-or-nothing: failure snapshots describe actual unchanged bytes");
        q.complete(std::move(batch[0]), 1);
        q.end_update();
        check(q.counters().failed == 1 && q.counters().written == 0, "queued pair all-or-nothing: one failed request counted");
    }
    report("all-or-nothing");

    reset();
    {
        WriteQueue q;
        for (size_t i = 0; i < kWriteMaxPending - 1; ++i) q.submit(job_of(900, a.hash, 0, {1}), 0, nullptr);
        uint64_t ticket = 0;
        check(q.submit(make(), 0, &ticket) == KILN_OK && ticket && q.outstanding() == kWriteMaxPending,
              "queued pair pending cap: cap minus one singles plus one pair fits exactly");
        check(q.submit(job_of(900, a.hash, 0, {1}), 0, nullptr) == KILN_ERR_BUFFER_TOO_SMALL &&
              q.submit(make(), 0, nullptr) == KILN_ERR_BUFFER_TOO_SMALL && q.outstanding() == kWriteMaxPending,
              "queued pair pending cap: either kind of extra request is refused");
        check(q.cancel(ticket) && q.outstanding() == kWriteMaxPending - 1 && q.submit(make(), 0, nullptr) == KILN_OK,
              "queued pair pending cap: cancelling it frees exactly one place");
    }
    report("pending cap");

    reset();
    {
        WriteQueue old, gate;
        for (size_t i = 0; i < kWritePerUpdate - 1; ++i) old.submit(job_of(900, a.hash, 0, {1}), 0, nullptr);
        gate.submit(make(), 0, nullptr);
        gate.submit(job_of(900, a.hash, 0, {1}), 0, nullptr);
        auto share = take_update(old, gate);
        check(share.old.size() == kWritePerUpdate - 1 && share.gate.size() == 1 && share.gate[0].component_b == b.hash && gate.not_run() == 1,
              "queued pair update cap: the one remaining place takes the entire pair");
        for (auto& job : share.old) apply(job);
        apply(share.gate[0]);
        check(share.gate[0].status == KILN_WORLD_WRITE_DONE && calls == 1 && store.blocks.at({7, a.hash}) == after_a &&
              store.blocks.at({7, b.hash}) == after_b && store.component_marks[b.hash] == 1,
              "queued pair update cap: neither component waits for the next update");
    }
    report("update cap");

    reset();
    {
        WriteQueue q;
        uint64_t ticket = 0;
        q.submit(make(), 0, &ticket);
        check(q.cancel(ticket) && !q.cancel(ticket) && q.take(kWritePerUpdate).empty() && q.outstanding() == 0,
              "queued pair cancel: removed once before its run");
        check(unchanged() && calls == 0 && store.marks == 0 && q.counters().written == 0,
              "queued pair cancel: no callback or component mutation");
    }
    report("cancel before run");

    reset();
    {
        WriteQueue q;
        q.submit(make(), 3, nullptr);
        q.drop_stale(2, 9);
        auto done = q.drain();
        check(q.not_run() == 0 && done.size() == 1 && done[0].status == KILN_WORLD_WRITE_DROPPED &&
              done[0].reason == write_world_changed() && done[0].steps == 6 && done[0].component_b == b.hash,
              "queued pair world change: one stale request dropped with the normal reason");
        check(unchanged() && calls == 0 && store.marks == 0 && q.counters().failed == 1,
              "queued pair world change: no callback or mutation, one failure counted");
        q.end_delivery();
    }
    report("world change");

    for (uint32_t lost : {a.hash, b.hash}) {
        reset();
        WriteQueue q;
        for (size_t i = 0; i < kWritePerUpdate; ++i) q.submit(job_of(900, a.hash, 0, {1}), 0, nullptr);
        q.submit(make(), 0, nullptr);
        for (auto& job : q.take(kWritePerUpdate)) {
            apply(job);
            q.complete(std::move(job), 1);
        }
        store.blocks.erase({7, lost});
        q.watch(present);
        q.end_update();
        store.blocks[{7, lost}] = lost == a.hash ? before_a : before_b;
        const int marks = store.marks;
        auto batch = q.take(kWritePerUpdate);
        check(batch.size() == 1 && batch[0].lost, "queued pair lost while waiting: either component's absence is remembered");
        apply(batch[0]);
        check(batch[0].status == KILN_WORLD_WRITE_NO_COMPONENT && batch[0].reason.find("lost its") != std::string::npos &&
              unchanged() && calls == 0 && store.marks == marks && !batch[0].read,
              "queued pair lost while waiting: never writes after the component reappears");
    }
    report("entity lost while waiting");

    for (bool missing : {false, true}) {
        reset();
        WriteQueue q;
        q.submit(make(), 0, nullptr);
        if (missing) store.no_gen.insert(7);
        else store.gens[7] = 8;
        auto batch = q.take(1);
        apply(batch[0]);
        check(batch[0].status == KILN_WORLD_WRITE_NO_COMPONENT && batch[0].reason == write_replaced(7),
              "queued pair generation changed or missing: captured generation checked before writing");
        check(unchanged() && calls == 0 && store.reads == 0 && store.marks == 0 && !batch[0].read,
              "queued pair generation changed or missing: neither component accessed");
    }
    report("generation changed or missing");

    reset();
    {
        WriteQueue full, room;
        for (size_t i = 0; i < kWritePerUpdate; ++i) full.submit(job_of(900, a.hash, 0, {1}), 0, nullptr);
        WriteJob bare = make();
        bare.has_generation = false;
        uint64_t ticket = 0;
        check(full.submit(WriteJob(bare), 0, &ticket) == KILN_OK && ticket && full.not_run() == kWritePerUpdate,
              "queued pair no generation: not kept waiting behind a full update");
        auto done = full.drain();
        check(done.size() == 1 && done[0].ticket == ticket && done[0].status == KILN_WORLD_WRITE_DROPPED &&
              done[0].reason == write_no_generation(7) && unchanged() && calls == 0 && store.marks == 0,
              "queued pair no generation: normal dropped result without a write");
        full.end_delivery();
        room.submit(std::move(bare), 0, nullptr);
        auto batch = room.take(1);
        apply(batch[0]);
        check(batch[0].status == KILN_WORLD_WRITE_DONE && calls == 1 && store.blocks.at({7, a.hash}) == after_a &&
              store.blocks.at({7, b.hash}) == after_b, "queued pair no generation: runs with room in the next update");
    }
    report("no generation");

    reset();
    {
        WriteJob single = job_of(7, a.hash, 0, {9});
        check(single.component_b == 0 && single.pair_change == nullptr && single.before_b.empty() && single.after_b.empty(),
              "queued pair single defaults: zero second component and no pair callback or snapshots");
        WriteQueue q;
        q.submit(std::move(single), 0, nullptr);
        auto batch = q.take(1);
        apply(batch[0]);
        check(batch[0].status == KILN_WORLD_WRITE_DONE && batch[0].before == std::vector<uint8_t>({1}) &&
              batch[0].after == std::vector<uint8_t>({9}) && batch[0].before_b.empty() && batch[0].after_b.empty() && calls == 0 &&
              store.component_marks[a.hash] == 1 && store.component_marks[b.hash] == 0 && store.blocks.at({7, b.hash}) == before_b,
              "queued pair single defaults: old single write still changes and marks A only");
    }
    report("single jobs unchanged");
}

int g_delivered = 0;

void queue() {
    WriteQueue q;
    uint64_t t1 = 0, t2 = 0, t3 = 0;
    auto make = [](KilnOwner owner, uint32_t entity) {
        WriteJob job = job_of(entity, 1, 0, {1});
        job.owner = owner;
        job.callback = [](const KilnWorldWriteResult*, void*) { ++g_delivered; };
        return job;
    };
    check(q.submit(make(5, 1), 10, &t1) == KILN_OK && q.submit(make(5, 2), 10, &t2) == KILN_OK && q.submit(make(6, 3), 11, &t3) == KILN_OK,
          "requests are accepted");
    check(t1 == 1 && t2 == 2 && t3 == 3 && q.waiting() == 3 && q.not_run() == 3, "tickets count up from 1");
    check(q.cancel(t2) && !q.cancel(t2) && q.waiting() == 2, "a request that has not run is removed by cancel, once");
    auto batch = q.take(1);
    check(batch.size() == 1 && batch[0].ticket == t1 && batch[0].entity == 1, "the oldest request runs first");
    check(q.cancel(t1), "a request that runs right now can still lose its callback");
    batch[0].status = KILN_WORLD_WRITE_DONE;
    q.complete(std::move(batch[0]), 12);
    q.end_update();
    auto done = q.drain();
    check(done.size() == 1 && done[0].callback == nullptr && done[0].steps == 2, "it completes without a callback, with its steps");
    check(q.drain().empty(), "a result is handed over once");
    batch = q.take(8);
    check(batch.size() == 1 && batch[0].ticket == t3, "the rest follow in order");
    batch[0].status = KILN_WORLD_WRITE_DONE;
    q.hold(std::move(batch[0]));
    q.end_update();
    check(q.waiting() == 1 && q.not_run() == 0 && q.drain().empty(), "a held request waits for its check, not for a run");
    check(q.owners() == std::vector<KilnOwner>({6}), "its owner is still watched");
    check(q.cancel(t3), "cancel reaches a held request");
    auto due = q.verify_due();
    check(due.size() == 1 && due[0].callback == nullptr && q.verify_due().empty(), "the check is due once");
    q.complete(std::move(due[0]), 13);
    q.end_update();
    check(q.drain().size() == 1 && q.waiting() == 0, "and then it is done");

    // owners that unload
    uint64_t a = 0, b = 0, c = 0;
    q.submit(make(7, 1), 20, &a);
    q.submit(make(8, 2), 20, &b);
    q.submit(make(7, 3), 20, &c);
    q.drop_owner(7);
    batch = q.take(8);
    check(batch.size() == 1 && batch[0].ticket == b, "an unloaded owner's waiting requests never run");
    batch[0].status = KILN_WORLD_WRITE_UNCHANGED;
    q.complete(std::move(batch[0]), 21);
    q.end_update();
    q.drop_owner(8);
    done = q.drain();
    check(done.size() == 1 && done[0].callback == nullptr, "and a finished one loses its callback");

    // the world goes away
    q.submit(make(9, 1), 30, &a);
    q.submit(make(9, 2), 30, &b);
    batch = q.take(1);
    batch[0].status = KILN_WORLD_WRITE_DONE;
    q.hold(std::move(batch[0]));
    q.end_update();
    q.drop_waiting("no server world", 40);
    done = q.drain();
    check(done.size() == 2 && q.waiting() == 0, "nothing waits for a world that is gone");
    bool dropped = false, written = false;
    for (const auto& job : done) {
        if (job.status == KILN_WORLD_WRITE_DROPPED && job.reason == "no server world" && job.steps == 10) dropped = true;
        if (job.status == KILN_WORLD_WRITE_DONE && !(job.out_flags & KILN_WORLD_WROTE_CHECKED)) written = true;
    }
    check(dropped && written, "a request that never ran is dropped with the reason; a written one completes unchecked");

    // a request refused at submit
    WriteJob refused = make(9, 5);
    refused.status = KILN_WORLD_WRITE_NOT_DECLARED;
    refused.reason = "add it";
    uint64_t ticket = 0;
    q.reject(std::move(refused), 50, &ticket);
    done = q.drain();
    check(ticket != 0 && done.size() == 1 && done[0].ticket == ticket && done[0].status == KILN_WORLD_WRITE_NOT_DECLARED && q.not_run() == 0,
          "a request refused at submit is delivered like any other, without a run");

    // limits
    WriteQueue full;
    KilnResult last = KILN_OK;
    for (size_t i = 0; i < kWriteMaxPending + 1; ++i) last = full.submit(make(1, 1), 0, nullptr);
    check(last == KILN_ERR_BUFFER_TOO_SMALL && full.waiting() == kWriteMaxPending, "the queue refuses the request past its limit");
    check(full.take(kWritePerUpdate).size() == kWritePerUpdate && full.not_run() == kWriteMaxPending - kWritePerUpdate, "one update takes its share");
    const WriteCounters n = q.counters();
    check(n.submitted == 9 && n.written == 3 && n.unchanged == 1 && n.failed == 2, "the counters add up");
}

// Refusals at submit count against the same limit, and one Pre delivers a bounded share.
void saturation() {
    WriteQueue q;
    int refused = 0;
    for (size_t i = 0; i < kWriteMaxPending + 10; ++i) {
        WriteJob job = job_of(1, 1, 0, {1});
        job.status = KILN_WORLD_WRITE_NOT_DECLARED;
        job.callback = [](const KilnWorldWriteResult*, void*) {};
        if (q.reject(std::move(job), 0, nullptr) != KILN_OK) ++refused;
    }
    check(refused == 10 && q.outstanding() == kWriteMaxPending, "refusals pile up to the limit and no further");
    check(q.submit(job_of(1, 1, 0, {1}), 0, nullptr) == KILN_ERR_BUFFER_TOO_SMALL, "and a request to run is refused while they wait");
    auto first = q.drain();
    check(first.size() == kWriteDeliverPerPre && q.outstanding() == kWriteMaxPending,
          "one Pre delivers a bounded share, and a drained answer still counts until it is handed over");
    q.end_delivery();
    check(q.outstanding() == kWriteMaxPending - kWriteDeliverPerPre, "the rest wait for the next Pre");
    check(q.submit(job_of(1, 1, 0, {1}), 0, nullptr) == KILN_OK, "delivered answers free their places");
}

// The limit counts a request until its answer was handed over: callbacks that submit while their batch is delivered
// never take the total past it (the review's case: 4096 refusals, 1024 drained, a callback submits 1024 more).
WriteQueue* g_sat = nullptr;
size_t g_sat_max = 0;
int g_sat_accepted = 0, g_sat_refused = 0;
void saturation_during_delivery() {
    WriteQueue q;
    g_sat = &q;
    for (size_t i = 0; i < kWriteMaxPending; ++i) {
        WriteJob job = job_of(1, 1, 0, {1});
        job.status = KILN_WORLD_WRITE_NOT_DECLARED;
        job.callback = [](const KilnWorldWriteResult*, void*) {
            for (int k = 0; k < 1024; ++k) {
                const KilnResult rc = g_sat->submit(job_of(2, 1, 0, {1}), 0, nullptr);
                if (rc == KILN_OK) ++g_sat_accepted;
                else ++g_sat_refused;
                g_sat_max = std::max(g_sat_max, g_sat->outstanding());
            }
        };
        q.reject(std::move(job), 0, nullptr);
    }
    auto done = q.drain();
    write_deliver(q, done, [](KilnOwner) { return true; }, [](WriteJob& job) {
        KilnWorldWriteResult r{};
        r.size = sizeof r;
        job.callback(&r, job.user);
    });
    check(g_sat_max <= kWriteMaxPending, "the total never passes the limit while a batch is delivered");
    check(g_sat_accepted == static_cast<int>(kWriteDeliverPerPre) - 1 && q.outstanding() == kWriteMaxPending - 1,
          "each delivered answer frees one place, after its callback ran");
    g_sat = nullptr;
}

// The world a request was asked in, and the entity it names.
void identity() {
    WriteQueue q;
    auto make = [](uint64_t epoch, uint32_t entity) {
        WriteJob job = job_of(entity, 1, 0, {1});
        job.epoch = epoch;
        job.callback = [](const KilnWorldWriteResult*, void*) {};
        return job;
    };
    uint64_t old_pending = 0, old_held = 0, now_pending = 0;
    q.submit(make(1, 5), 10, &old_held);
    q.submit(make(1, 6), 10, &old_pending);
    auto batch = q.take(1);
    batch[0].status = KILN_WORLD_WRITE_DONE;
    q.hold(std::move(batch[0]));
    q.end_update();
    q.submit(make(2, 7), 11, &now_pending);
    q.drop_stale(2, 12);
    auto done = q.drain();
    check(done.size() == 2 && q.waiting() == 1 && q.not_run() == 1, "a new world ends the requests of the old one, not its own");
    bool dropped = false, unchecked = false;
    for (const auto& job : done) {
        if (job.ticket == old_pending && job.status == KILN_WORLD_WRITE_DROPPED && job.reason == write_world_changed()) dropped = true;
        if (job.ticket == old_held && job.status == KILN_WORLD_WRITE_DONE && !(job.out_flags & KILN_WORLD_WROTE_CHECKED)) unchecked = true;
    }
    check(dropped && unchecked, "one that never ran is dropped with the reason; one already written completes unchecked");
    q.end_delivery();
}

// A request that waits behind a full update while its entity goes away and an entity is made again under the same id
// (a player's slot: entity = slot + 1) never writes into the new entity.
void lifetime(const nlohmann::json& fx) {
    const auto& lt = fx.at("lifetime");
    WriteType scale;
    scale.name = "ScaleComponent";
    scale.hash = write_hash(scale.name);
    scale.state = KILN_WORLD_WRITES_READY;
    const size_t filler = lt.at("filler").get<size_t>();
    auto present_in = [&](FakeStore& store) {
        return [&store, &scale](const WriteJob& job) {
            const uint8_t* data = nullptr;
            uint32_t size = 0;
            return store.read(job.entity, scale, &data, &size) && data && size;
        };
    };

    // 1. The review's case: a request waits behind a full update; its entity is there at the watch, and is removed and
    // made again under the same id (with the same component) before the next update. The generation tells them apart.
    {
        FakeStore store;
        store.blocks[{1, scale.hash}] = {0, 0, 0, 0};
        store.blocks[{900, scale.hash}] = {0, 0, 0, 0};
        store.gens[1] = 111;  // the first entity's SpawnTime
        WriteQueue q;
        for (size_t i = 0; i < filler; ++i) q.submit(job_of(900, scale.hash, 0, {static_cast<uint8_t>(i), 1, 1, 1}), 0, nullptr);
        WriteJob mine_job = job_of(1, scale.hash, 0, {7, 7, 7, 7});
        mine_job.generation = 111;
        uint64_t mine = 0;
        q.submit(std::move(mine_job), 0, &mine);
        for (auto& job : q.take(kWritePerUpdate)) {
            write_run(job, &scale, KILN_WORLD_WRITES_READY, store);
            q.complete(std::move(job), 1);
        }
        q.watch(present_in(store));  // still there: not lost
        q.end_update();
        store.blocks[{1, scale.hash}] = {3, 3, 3, 3};  // removed and made again between the two updates
        store.gens[1] = 222;
        auto batch = q.take(kWritePerUpdate);
        check(batch.size() == 1 && batch[0].ticket == mine && !batch[0].lost, "the watch saw an entity there each time");
        write_run(batch[0], &scale, KILN_WORLD_WRITES_READY, store);
        const auto& want = lt.at("replaced");
        check(want.at("status") == "NoComponent" && batch[0].status == KILN_WORLD_WRITE_NO_COMPONENT &&
                  batch[0].reason.find(want.at("reasonContains").get<std::string>()) != std::string::npos,
              "the generation compared right before the write refuses the new entity, as the fixture says");
        check(store.blocks[{1, scale.hash}] == std::vector<uint8_t>({3, 3, 3, 3}), "and the new entity under the same id is untouched");
    }
    // 2. An entity without a generation (no SpawnTime: loaded from the save, or a player) is never kept waiting behind a
    // full update: it is answered at once.
    {
        WriteQueue q;
        for (size_t i = 0; i < filler; ++i) q.submit(job_of(900, scale.hash, 0, {1}), 0, nullptr);
        WriteJob bare = job_of(1, scale.hash, 0, {7});
        bare.has_generation = false;
        uint64_t ticket = 0;
        check(q.submit(std::move(bare), 0, &ticket) == KILN_OK && ticket != 0, "it is accepted as a request");
        check(q.not_run() == filler, "but not queued behind the full share");
        auto done = q.drain();
        const auto& want = lt.at("noGeneration");
        check(done.size() == 1 && done[0].ticket == ticket && want.at("status") == "Dropped" && done[0].status == KILN_WORLD_WRITE_DROPPED &&
                  done[0].reason.find(want.at("reasonContains").get<std::string>()) != std::string::npos,
              "it is answered Dropped at once, with the reason the fixture says");
        q.end_delivery();
        WriteQueue room;
        WriteJob fits = job_of(1, scale.hash, 0, {7});
        fits.has_generation = false;
        room.submit(std::move(fits), 0, nullptr);
        check(room.not_run() == 1, "with room in the next update it is queued as any other");
    }
    // 3. The watch still ends a waiting request whose entity is gone at an update.
    {
        FakeStore store;
        store.blocks[{1, scale.hash}] = {0, 0, 0, 0};
        WriteQueue q;
        for (size_t i = 0; i < filler; ++i) q.submit(job_of(900, scale.hash, 0, {1}), 0, nullptr);
        q.submit(job_of(1, scale.hash, 0, {7}), 0, nullptr);
        q.take(kWritePerUpdate);
        store.blocks.erase({1, scale.hash});
        q.watch(present_in(store));
        q.end_update();
        store.blocks[{1, scale.hash}] = {3};
        auto batch = q.take(kWritePerUpdate);
        check(batch.size() == 1 && batch[0].lost, "the request that waited saw its entity go");
        write_run(batch[0], &scale, KILN_WORLD_WRITES_READY, store);
        check(lt.at("status") == "NoComponent" && batch[0].status == KILN_WORLD_WRITE_NO_COMPONENT &&
                  batch[0].reason.find(lt.at("reasonContains").get<std::string>()) != std::string::npos &&
                  store.blocks[{1, scale.hash}] == std::vector<uint8_t>({3}),
              "and never writes, also when the id is back");
    }
    // the check one step later does not count another entity's bytes as kept
    {
        FakeStore store;
        store.blocks[{5, scale.hash}] = {0, 0, 0, 0};
        WriteJob held = job_of(5, scale.hash, 0, {9, 9, 9, 9}, KILN_WORLD_WRITE_VERIFY);
        WriteType written = scale;
        written.writers = 1;
        check(write_run(held, &written, KILN_WORLD_WRITES_READY, store), "held for its check");
        store.gens[5] = 999;
        write_check(held, &written, store);
        check((held.out_flags & KILN_WORLD_WROTE_CHECKED) && !(held.out_flags & KILN_WORLD_WROTE_KEPT), "another entity's bytes are not kept");
    }
}

// The watchdog counts the requests held for their check too: a world that stops between a write and its check still
// answers it.
void watchdog() {
    WriteQueue q;
    uint64_t t = 0;
    WriteJob held = job_of(1, 1, 0, {1}, KILN_WORLD_WRITE_VERIFY);
    held.callback = [](const KilnWorldWriteResult*, void*) {};
    q.submit(std::move(held), 0, &t);
    auto batch = q.take(8);
    batch[0].status = KILN_WORLD_WRITE_DONE;
    q.hold(std::move(batch[0]));
    q.end_update();
    check(q.not_run() == 0 && q.waiting() == 1, "only a held request is left");
    WriteWatchdog w;
    const int64_t last_update = 1000;
    check(!w.stalled(q, 1000, last_update), "it starts watching");
    check(!w.stalled(q, 1000 + kWriteStallMs, last_update), "10 s are not over yet");
    check(w.stalled(q, 2000 + kWriteStallMs, last_update), "past 10 s with no update, a held request alone is stalled");
    q.drop_waiting("no world", 5);
    auto done = q.drain();
    check(done.size() == 1 && done[0].status == KILN_WORLD_WRITE_DONE && !(done[0].out_flags & KILN_WORLD_WROTE_CHECKED),
          "the held request completes, written and unchecked");
    q.end_delivery();
    WriteWatchdog running;
    WriteQueue busy, idle;
    busy.submit(job_of(1, 1, 0, {1}), 0, nullptr);
    check(!running.stalled(busy, 20000, 0) && !running.stalled(busy, 45000, 44000), "a program that runs is never stalled");
    check(!running.stalled(idle, 90000, 0), "nothing waiting: nothing to drop");
}

// Each callback is checked right before it runs: one that ran before it may have cancelled it or unloaded its owner.
std::set<KilnOwner> g_dead;
std::vector<int> g_ran;
WriteQueue* g_q = nullptr;
uint64_t g_cancel_me = 0;

void delivery() {
    WriteQueue q;
    g_q = &q;
    auto make = [](KilnOwner owner, int tag, KilnWorldWriteFn fn) {
        WriteJob job = job_of(1, 1, 0, {1});
        job.owner = owner;
        job.status = KILN_WORLD_WRITE_NOT_DECLARED;
        job.callback = fn;
        job.user = reinterpret_cast<void*>(static_cast<intptr_t>(tag));
        return job;
    };
    auto record = [](const KilnWorldWriteResult*, void* user) { g_ran.push_back(static_cast<int>(reinterpret_cast<intptr_t>(user))); };
    // 1 (owner 10) unloads owner 20; 2 (owner 20) must not run. 3 (owner 10) cancels 4; 4 must not run. 5 runs.
    q.reject(make(10, 1, [](const KilnWorldWriteResult*, void*) { g_ran.push_back(1); g_dead.insert(20); }), 0, nullptr);
    q.reject(make(20, 2, record), 0, nullptr);
    q.reject(make(10, 3, [](const KilnWorldWriteResult*, void*) { g_ran.push_back(3); g_q->cancel(g_cancel_me); }), 0, nullptr);
    q.reject(make(30, 4, record), 0, &g_cancel_me);
    q.reject(make(30, 5, record), 0, nullptr);
    auto done = q.drain();
    const size_t n = write_deliver(q, done, [](KilnOwner owner) { return !g_dead.count(owner); },
                                   [](WriteJob& job) {
                                       KilnWorldWriteResult r{};
                                       r.size = sizeof r;
                                       job.callback(&r, job.user);
                                   });
    check(g_ran == std::vector<int>({1, 3, 5}) && n == 3, "a callback is not run after an earlier one unloaded its owner or cancelled it");
    check(!q.wanted(g_cancel_me), "nothing stays wanted after the delivery");
    g_q = nullptr;
}

void deps() {
    WriteDeps d;
    d.programs = d.write_other = d.read_other = d.names = true;
    d.job_storage = 0x40;
    check(write_deps_ok(d), "everything resolved: tracked writes are offered");
    for (int i = 0; i < 5; ++i) {
        WriteDeps m = d;
        if (i == 0) m.programs = false;
        if (i == 1) m.write_other = false;
        if (i == 2) m.read_other = false;
        if (i == 3) m.names = false;
        if (i == 4) m.job_storage = -1;
        check(!write_deps_ok(m), i == 2 ? "without ReadOther (every write reads first) they are not offered" : "a missing dependency turns them off");
    }
}

// write_info's source for a type nobody listed: published whole, read on any thread while a new one is published.
void catalog() {
    WriteCatalog c;
    CatalogEntry e;
    using A = WriteCatalog::Answer;
    check(c.find(0, 5, &e) == A::NotReady && c.find(1, 5, &e) == A::NotReady, "not ready before a world published its catalog");
    auto map = std::make_shared<WriteCatalog::Map>();
    (*map)[5].writers = 2;
    (*map)[5].writer_names = "fuel_setup, actor_interaction";
    c.publish(map, 1, false);
    check(c.find(1, 5, &e) == A::Found && e.writers == 2 && e.writer_names == "fuel_setup, actor_interaction" && c.find(1, 6, &e) == A::Absent,
          "a published entry is found for its world");
    check(c.find(2, 5, &e) == A::NotReady, "while a new world (epoch 2) is being set up, the old catalog is not its: not ready");
    c.publish(std::make_shared<WriteCatalog::Map>(), 2, false);
    check(c.find(2, 5, &e) == A::Absent && !c.current().bits, "the new world's catalog answers for the new world only");
    std::atomic<bool> stop{false};
    std::atomic<int> reads{0}, bad{0};
    std::vector<std::thread> readers;
    for (int t = 0; t < 4; ++t)
        readers.emplace_back([&] {
            CatalogEntry x;
            while (!stop.load()) {
                if (c.find(3, 5, &x) == WriteCatalog::Answer::Found && x.writer_names.size() < 5) ++bad;
                ++reads;
            }
        });
    c.publish(map, 3, true);
    for (int i = 0; i < 2000; ++i) {
        auto next = std::make_shared<WriteCatalog::Map>();
        for (uint32_t k = 0; k < 64; ++k) (*next)[k].writer_names = "program_" + std::to_string(i);
        (*next)[5].writer_names = "program_" + std::to_string(i);
        c.publish(next, 3, true);
    }
    stop.store(true);
    for (auto& t : readers) t.join();
    check(bad.load() == 0 && reads.load() > 0, "readers on other threads always see a whole catalog");
}

// ---- tests/parity.json: the boundaries Kiln.TestKit's fake world mirrors ----

std::vector<std::string> expand(const nlohmann::json& spec) {
    std::vector<std::string> out;
    auto one = [&](const nlohmann::json& item) {
        if (item.is_string()) {
            out.push_back(item.get<std::string>());
            return;
        }
        const std::string pattern = item.at("pattern").get<std::string>();
        const int count = item.at("count").get<int>(), from = item.value("from", 0);
        for (int i = from; i < from + count; ++i) {
            std::string name = pattern;
            if (const auto at = name.find("{i}"); at != std::string::npos) name.replace(at, 3, std::to_string(i));
            out.push_back(name);
        }
    };
    if (spec.is_array()) for (const auto& item : spec) one(item);
    else one(spec);
    return out;
}

// "known:3" -> a name the test's world has, "unknown:3" -> one it does not.
std::string world_name(const std::string& ref) {
    const auto colon = ref.find(':');
    return (ref.substr(0, colon) == "known" ? "Known" : "Nope") + ref.substr(colon + 1);
}

const char* state_name(uint32_t state) {
    switch (state) {
        case KILN_WORLD_WRITES_READY: return "Ready";
        case KILN_WORLD_WRITES_PENDING: return "Pending";
        case KILN_WORLD_WRITES_NOT_DECLARED: return "NotDeclared";
        case KILN_WORLD_WRITES_NOT_LISTED: return "NotListed";
        case KILN_WORLD_WRITES_UNKNOWN: return "UnknownComponent";
        case KILN_WORLD_WRITES_OVER_LIMIT: return "OverLimit";
        default: return "Off";
    }
}

void parity(const nlohmann::json& fx) {
    const auto& lim = fx.at("limits");
    check(lim.at("perUpdate") == kWritePerUpdate && lim.at("maxPending") == kWriteMaxPending && lim.at("maxTypes") == kWriteMaxTypes &&
          lim.at("maxPerMod") == kWriteMaxPerMod && lim.at("deliverPerPre") == kWriteDeliverPerPre && lim.at("maxBytes") == kWriteMaxBytes &&
          lim.at("maxPerMod") == kBootWrites, "parity: the limits are the native ones");

    // one update runs perUpdate requests, the next the rest
    const auto& b = fx.at("batch");
    WriteQueue q;
    for (int i = 0; i < b.at("submitted").get<int>(); ++i) q.submit(job_of(1, 1, 0, {1}), 0, nullptr);
    const size_t first = q.take(kWritePerUpdate).size();
    q.end_update();
    const size_t second = q.take(kWritePerUpdate).size();
    check(first == b.at("firstStep").get<size_t>() && second == b.at("secondStep").get<size_t>(), "parity: 513 requests run 512, then 1");

    // the manifest's "writes", as boot_programs.cpp reads it
    for (const auto& c : fx.at("manifests")) {
        nlohmann::json manifest = c.at("manifest");
        if (manifest.contains("writes") && manifest["writes"].is_object()) manifest["writes"] = expand(manifest["writes"]);
        bool valid = true;
        std::vector<std::string> list;
        try { list = parse_boot_writes(manifest); }
        catch (const std::runtime_error&) { valid = false; }
        const std::string what = "parity manifest: " + c.at("case").get<std::string>();
        check(valid == c.at("valid").get<bool>(), what.c_str());
        if (valid && c.contains("writes")) check(list == c.at("writes").get<std::vector<std::string>>(), what.c_str());
        if (valid && c.contains("count")) check(list.size() == c.at("count").get<size_t>(), what.c_str());
    }

    // which names the program takes
    std::set<uint32_t> world;
    for (int i = 0; i < 200; ++i) world.insert(write_hash("Known" + std::to_string(i)));
    for (const auto& c : fx.at("declarations")) {
        WriteDeclarations d;
        for (const auto& mod : c.at("mods")) {
            std::vector<std::string> names;
            for (const auto& ref : expand(mod.at("writes"))) names.push_back(world_name(ref));
            d.add(mod.at("id").get<std::string>(), names);
        }
        d.admit([&](uint32_t hash) { return world.count(hash) != 0; });
        d.set_program(true, false);
        auto expect = [&](const std::string& mod, const nlohmann::json& states) {
            for (const auto& [ref, want] : states.items()) {
                WriteType type;
                uint32_t state = 0;
                d.lookup(mod, write_hash(world_name(ref)), &type, &state);
                const std::string what = "parity declarations: " + c.at("case").get<std::string>() + " (" + ref + " for '" + mod + "': " +
                                         state_name(state) + ")";
                check(want.get<std::string>() == state_name(state), what.c_str());
            }
        };
        expect("", c.at("expect"));
        if (c.contains("expectFor"))
            for (const auto& [mod, states] : c.at("expectFor").items()) expect(mod, states);
    }

    // CurrentTransform's bytes
    const auto& t = fx.at("transform");
    const std::string hex = t.at("hex").get<std::string>();
    std::vector<uint8_t> bytes;
    for (size_t i = 0; i + 1 < hex.size(); i += 2) bytes.push_back(static_cast<uint8_t>(std::stoul(hex.substr(i, 2), nullptr, 16)));
    KilnTransform out{};
    check(t.at("minSize") == kTransformMinSize && t.at("component") == "CurrentTransform" &&
          write_hash("CurrentTransform") == kCurrentTransformHash, "parity transform: the component and its size");
    check(transform_decode(bytes.data(), static_cast<uint32_t>(bytes.size()), &out), "parity transform: decoded");
    const auto p = t.at("position"), r = t.at("rotation"), s = t.at("scale");
    bool same = out.position.x == p[0].get<double>() && out.position.y == p[1].get<double>() && out.position.z == p[2].get<double>();
    for (int i = 0; i < 4; ++i) same = same && out.rotation[i] == r[i].get<float>();
    for (int i = 0; i < 3; ++i) same = same && out.scale[i] == s[i].get<float>();
    check(same, "parity transform: position, rotation and scale as the fixture says");
    check(!transform_decode(bytes.data(), kTransformMinSize - 1, &out), "parity transform: a smaller component is no transform");
}

// ---- a consumer built against v2, on the v3 table ----

std::vector<int> g_hits;
template <int I, class F>
struct StubOf;
template <int I, class R, class... A>
struct StubOf<I, R(KILN_CALL*)(A...)> {
    static R KILN_CALL fn(A...) {
        g_hits.push_back(I);
        if constexpr (!std::is_void_v<R>) return R{};
    }
};

void v2_consumer() {
    KilnWorldApi t{};
    t.header = {sizeof(KilnWorldApi), KILN_WORLD_VERSION};
    int i = 0;
#define STUB(field) t.field = &StubOf<__COUNTER__, decltype(t.field)>::fn
    const int base = __COUNTER__ + 1;
    STUB(register_program); STUB(program_slot); STUB(program_info); STUB(iter_begin); STUB(iter_next); STUB(current_entity);
    STUB(command_buffer); STUB(queue_push); STUB(queue_add); STUB(queue_remove); STUB(mark_written); STUB(read_other);
    STUB(component_hash); STUB(component); STUB(exists); STUB(transform); STUB(position); STUB(find); STUB(entity_count);
    STUB(server_world); STUB(teleport); STUB(teleport_cancel); STUB(status); STUB(write_other); STUB(unregister_program);
    STUB(bind_program); STUB(capabilities); STUB(program_events); STUB(program_emit);
    STUB(write_submit); STUB(write_cancel); STUB(write_info); STUB(write_status); STUB(write_declare);
#undef STUB
    (void)i;
    check(v2_accepts(&t), "v2 consumer: a v3 table passes its size and version checks");
    check(v2_table_size() == offsetof(KilnWorldApi, write_submit), "v2 consumer: its whole table is the v3 table's prefix");
    g_hits.clear();
    v2_call_all(&t);
    bool in_order = g_hits.size() == v2_entries();
    for (size_t k = 0; in_order && k < g_hits.size(); ++k) in_order = g_hits[k] == base + static_cast<int>(k);
    check(in_order, "v2 consumer: each of its 29 calls lands on the entry v3 has at that place");
    uint32_t sizes[16] = {};
    const uint32_t n = v2_struct_sizes(sizes, 16);
    const uint32_t now[] = {sizeof(KilnProgramDesc), sizeof(KilnProgramInfo), sizeof(KilnNames), sizeof(KilnTransform), sizeof(KilnVec3),
                            sizeof(KilnTeleportRequest), sizeof(KilnTeleportResult), sizeof(KilnWorldStatus)};
    bool same = n == sizeof now / sizeof now[0];
    for (uint32_t k = 0; same && k < n; ++k) same = sizes[k] == now[k];
    check(same, "v2 consumer: every struct it shares with v3 kept its size");
    check((v2_cap_bits() & KILN_WORLD_CAP_TRACKED_WRITES) == 0, "v2 consumer: the new capability bit is one it never knew");
    KilnWorldApi small = t;
    small.header.size = v2_table_size();
    check(small.header.size < offsetof(KilnWorldApi, write_submit) + sizeof(void*), "a v3 consumer's size check refuses a v2 table's write entries");
}

// tests/abi.json: every field of the v3 header, in order, at its offset; the managed mirrors are checked against the
// same file.
void abi(const nlohmann::json& fx) {
    nlohmann::json now;
    auto list = [&](const char* name, size_t size) -> nlohmann::json& {
        now[name]["size"] = size;
        now[name]["fields"] = nlohmann::json::array();
        return now[name]["fields"];
    };
#define F(S, f) l.push_back(nlohmann::json::array({#f, offsetof(S, f)}))
    {
        // the v3 table: its extent is where v4's first member starts (v4 is "KilnWorldApiV4", checked by wraps_test)
        auto& l = list("KilnWorldApi", offsetof(KilnWorldApi, game_program_find));
        F(KilnWorldApi, header); F(KilnWorldApi, register_program); F(KilnWorldApi, program_slot); F(KilnWorldApi, program_info);
        F(KilnWorldApi, iter_begin); F(KilnWorldApi, iter_next); F(KilnWorldApi, current_entity); F(KilnWorldApi, command_buffer);
        F(KilnWorldApi, queue_push); F(KilnWorldApi, queue_add); F(KilnWorldApi, queue_remove); F(KilnWorldApi, mark_written);
        F(KilnWorldApi, read_other); F(KilnWorldApi, component_hash); F(KilnWorldApi, component); F(KilnWorldApi, exists);
        F(KilnWorldApi, transform); F(KilnWorldApi, position); F(KilnWorldApi, find); F(KilnWorldApi, entity_count);
        F(KilnWorldApi, server_world); F(KilnWorldApi, teleport); F(KilnWorldApi, teleport_cancel); F(KilnWorldApi, status);
        F(KilnWorldApi, write_other); F(KilnWorldApi, unregister_program); F(KilnWorldApi, bind_program); F(KilnWorldApi, capabilities);
        F(KilnWorldApi, program_events); F(KilnWorldApi, program_emit); F(KilnWorldApi, write_submit); F(KilnWorldApi, write_cancel);
        F(KilnWorldApi, write_info); F(KilnWorldApi, write_status); F(KilnWorldApi, write_declare);
    }
    {
        auto& l = list("KilnWorldWriteRequest", sizeof(KilnWorldWriteRequest));
        F(KilnWorldWriteRequest, size); F(KilnWorldWriteRequest, flags); F(KilnWorldWriteRequest, entity); F(KilnWorldWriteRequest, component);
        F(KilnWorldWriteRequest, offset); F(KilnWorldWriteRequest, length); F(KilnWorldWriteRequest, data); F(KilnWorldWriteRequest, change);
        F(KilnWorldWriteRequest, callback); F(KilnWorldWriteRequest, user); F(KilnWorldWriteRequest, mod_id);
    }
    {
        auto& l = list("KilnWorldWriteResult", sizeof(KilnWorldWriteResult));
        F(KilnWorldWriteResult, size); F(KilnWorldWriteResult, status); F(KilnWorldWriteResult, ticket); F(KilnWorldWriteResult, entity);
        F(KilnWorldWriteResult, component); F(KilnWorldWriteResult, offset); F(KilnWorldWriteResult, length); F(KilnWorldWriteResult, component_size);
        F(KilnWorldWriteResult, flags); F(KilnWorldWriteResult, steps); F(KilnWorldWriteResult, writers); F(KilnWorldWriteResult, before);
        F(KilnWorldWriteResult, after); F(KilnWorldWriteResult, reason);
    }
    {
        auto& l = list("KilnWorldWriteInfo", sizeof(KilnWorldWriteInfo));
        F(KilnWorldWriteInfo, size); F(KilnWorldWriteInfo, state); F(KilnWorldWriteInfo, flags); F(KilnWorldWriteInfo, writers);
        F(KilnWorldWriteInfo, init_writers); F(KilnWorldWriteInfo, component_size); F(KilnWorldWriteInfo, writer_names);
    }
    {
        auto& l = list("KilnWorldWriteStatus", sizeof(KilnWorldWriteStatus));
        F(KilnWorldWriteStatus, size); F(KilnWorldWriteStatus, program); F(KilnWorldWriteStatus, available); F(KilnWorldWriteStatus, running);
        F(KilnWorldWriteStatus, attributes); F(KilnWorldWriteStatus, bits); F(KilnWorldWriteStatus, declared); F(KilnWorldWriteStatus, refused);
        F(KilnWorldWriteStatus, pending); F(KilnWorldWriteStatus, reserved); F(KilnWorldWriteStatus, submitted); F(KilnWorldWriteStatus, written);
        F(KilnWorldWriteStatus, unchanged); F(KilnWorldWriteStatus, failed); F(KilnWorldWriteStatus, updates);
    }
#undef F
    for (const auto& [name, layout] : now.items()) {
        const std::string what = std::string("abi.json: ") + name + " field for field";
        check(fx.contains(name) && fx.at(name) == layout, what.c_str());
    }
    check(fx.at("v2Entries").get<size_t>() * sizeof(void*) == v2_table_size(), "abi.json: the v2 table is its first v2Entries entries");
}

void manifest_writes() {
    auto parse = [](const char* text) { return parse_boot_writes(nlohmann::json::parse(text)); };
    auto bad = [&](const char* text) { try { parse(text); return false; } catch (const std::runtime_error&) { return true; } };
    check(parse(R"({"id":"a"})").empty(), "a manifest without writes lists nothing");
    check(parse(R"({"writes":["Fuel","Health","Fuel"]})") == std::vector<std::string>({"Fuel", "Health"}), "writes are read in order, once each");
    check(bad(R"({"writes":"Fuel"})") && bad(R"({"writes":[1]})") && bad(R"({"writes":["keen::ecs::Fuel"]})") && bad(R"({"writes":["a b"]})"),
          "anything but a list of component names is refused");
    std::string many = R"({"writes":[)";
    for (int i = 0; i < 65; ++i) many += (i ? ",\"T" : "\"T") + std::to_string(i) + "\"";
    check(bad((many + "]}").c_str()), "over 64 names are refused");
}
}  // namespace

// Lane G10's review (coordinator: "an old mod's World.Write must behave exactly as it did before the Gate under a burst"):
// 5,000 World.Write without an entity generation in one step, alone (the pre-Gate outcome) and beside a burst of the
// Gate's frame writes in their own queue (take_update): every old request ends the same way, in the same update, and the
// Gate's writes only use what the old ones left of each update.
void gen0_burst_beside_the_gate() {
    constexpr size_t kOld = 5000, kGate = 1024;
    // per old request: 'r' refused at submit, 'd' answered DROPPED at once, else the update (1, 2, ...) it ran in
    auto run = [](bool with_gate, size_t* gate_ran_first_update) {
        WriteQueue old, gate;
        std::vector<int> outcome(kOld, 0);
        std::map<uint64_t, size_t> index;
        auto submit_gate = [&](size_t n) {
            for (size_t i = 0; i < n; ++i) {
                WriteJob g = job_of(static_cast<uint32_t>(20000 + i), 1, 0, {1});
                if (gate.submit(std::move(g), 0, nullptr) != KILN_OK) break;
            }
        };
        if (with_gate) submit_gate(kGate / 2);  // the Gate's turn (Pre) before the mod's handler
        for (size_t i = 0; i < kOld; ++i) {
            WriteJob job = job_of(static_cast<uint32_t>(1 + i), 1, 0, {1});
            job.has_generation = false;  // World.Write without SpawnTime: the no-generation rule applies
            uint64_t t = 0;
            if (old.submit(std::move(job), 0, &t) != KILN_OK) {
                outcome[i] = 'r';
                continue;
            }
            index[t] = i;
        }
        if (with_gate) submit_gate(kGate / 2);  // and more after it
        for (const auto& job : old.drain(kOld)) outcome[index[job.ticket]] = job.status == KILN_WORLD_WRITE_DROPPED ? 'd' : '?';
        old.end_delivery();
        for (int update = 1; update <= 16; ++update) {
            UpdateShare share = take_update(old, gate, kWritePerUpdate);
            if (update == 1 && gate_ran_first_update) *gate_ran_first_update = share.gate.size();
            for (auto& job : share.old) {
                outcome[index[job.ticket]] = update;
                job.status = KILN_WORLD_WRITE_DONE;
                old.complete(std::move(job), static_cast<uint64_t>(update));
            }
            for (auto& job : share.gate) {
                job.status = KILN_WORLD_WRITE_DONE;
                gate.complete(std::move(job), static_cast<uint64_t>(update));
            }
            old.end_update();
            gate.end_update();
            old.drain(kOld), old.end_delivery();
            gate.drain(kOld), gate.end_delivery();
        }
        return outcome;
    };
    size_t gate_first = 99;
    const std::vector<int> alone = run(false, nullptr), beside = run(true, &gate_first);
    size_t refused = 0, dropped = 0, ran = 0;
    for (int o : alone) refused += o == 'r', dropped += o == 'd', ran += o >= 1 && o <= 16;
    check(ran == kWritePerUpdate && dropped == kWriteMaxPending - kWritePerUpdate && refused == kOld - kWriteMaxPending,
          "5,000 World.Write without a generation, alone (before the Gate): 512 run in the next update, 3,584 DROPPED at once, 904 refused");
    check(alone == beside, "beside 1,024 Gate frame writes: every old request ends exactly as it did alone (same outcome, same update)");
    check(gate_first == 0, "the Gate's frame writes take no place of the old ones' update (they get what is left)");
    // and with no old burst, the Gate's queue gets the whole update
    WriteQueue none, gate;
    for (size_t i = 0; i < kWritePerUpdate + 10; ++i) gate.submit(job_of(static_cast<uint32_t>(1 + i), 1, 0, {1}), 0, nullptr);
    const UpdateShare s = take_update(none, gate, kWritePerUpdate);
    check(s.old.empty() && s.gate.size() == kWritePerUpdate, "without old requests the Gate's writes use the whole update (512)");
}

int main(int argc, char** argv) {
    transform_fixture();
    const char* fixture = argc > 1 ? argv[1] : "parity.json";
    std::ifstream in(fixture);
    if (!in) {
        std::fprintf(stderr, "cannot read %s\n", fixture);
        return 2;
    }
    const nlohmann::json fx = nlohmann::json::parse(in);
    const std::string dir = std::string(fixture).substr(0, std::string(fixture).find_last_of('/') + 1);
    std::ifstream abi_in(dir + "abi.json");
    if (!abi_in) {
        std::fprintf(stderr, "cannot read %sabi.json\n", dir.c_str());
        return 2;
    }
    const nlohmann::json abi_fx = nlohmann::json::parse(abi_in);
    test_gate_pair_submit_installs_done();
    test_ai_target_early_declaration();
    declarations();
    one_write();
    incarnation_writes();
    incarnation_busy_writes();
    pair_writes();
    queued_pairs();
    queue();
    saturation();
    saturation_during_delivery();
    identity();
    lifetime(fx);
    watchdog();
    delivery();
    deps();
    catalog();
    parity(fx);
    v2_consumer();
    abi(abi_fx);
    manifest_writes();
    gen0_burst_beside_the_gate();
    std::printf("world tracked writes: %s %d checks, %d failures\n", failures ? "FAIL" : "PASS", checks, failures);
    return failures ? 1 : 0;
}
