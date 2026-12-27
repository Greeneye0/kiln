// SPDX-License-Identifier: MIT
#include <atomic>
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <vector>
#include <algorithm>
#include <array>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <unordered_map>
#include "fake_types.h"
#include "nlohmann/json.hpp"
#include "engine.h"
#include "sequence_assist.h"
namespace kab { Engine E; }
namespace {
using namespace kab;
std::atomic<uintptr_t> g_world{1};
bool on_tick() { return true; }
std::vector<uint8_t> actor(0xc20);
void* component(uintptr_t, uint32_t, uint32_t, uint64_t* size) { *size = actor.size(); return actor.data(); }
bool read_bytes(const void* from, void* to, size_t n) { std::memcpy(to, from, n); return true; }
bool write_bytes(void* to, const void* from, size_t n) { std::memcpy(to, from, n); return true; }
sequence::State g_actor_state;
sequence::Hold g_actor_hold;
constexpr uint32_t kSeqFlagHold = 0x10000, kActorInput = 0x5c3c6dd8;
struct HoldSeq { size_t gates = 1; std::vector<int> subs{0}; };
#include "sequence_hold_struct_under_test.h"
std::vector<SeqHold> g_seq_holds;
std::map<uint32_t,int> g_hold_cache;
static unsigned clears = 0;
std::atomic<bool> g_sequences_stale{false};
void assist_clear() { ++clears; }
std::atomic<uint64_t> c_holds{0}, c_hold_bits{0};
bool g_have_sequences = true;
std::map<uint32_t, int> g_sequence_keys;
const void* sequence_key(uint32_t) { return actor.data(); }
std::shared_ptr<const HoldSeq> hold_spec(uint32_t) { return std::make_shared<HoldSeq>(); }
uint64_t hold_need(int, int64_t, bool* future) { *future = true; return 4; }
int triggers = 0;
bool trigger_sequence(void*, uint32_t, uint32_t, int64_t, uint16_t) { ++triggers; return true; }
int64_t ecs_now(uintptr_t) { return 12345; }
void logi(const char*, ...) {}
#include "sequence_state_under_test.h"
#include "sequence_hold_under_test.h"
std::map<std::string, std::string> bases;
KilnResult KILN_CALL type_info(const KilnType* type, KilnTypeInfo* out) {
    auto rc = fake_types::type_info(type, out);
    if (rc == KILN_OK) {
        auto it = bases.find(std::string(out->qualified_name.ptr, out->qualified_name.len));
        if (it != bases.end()) out->inner = fake_types::handle(fake_types::current->find(it->second));
    }
    return rc;
}
std::vector<std::pair<std::string, int64_t>> flags;
KilnResult KILN_CALL type_enum(const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) {
    if (type != fake_types::handle(fake_types::current->find("keen::actor::StateFlag")) || i >= flags.size())
        return KILN_ERR_NOT_FOUND;
    *name = fake_types::ks(flags[i].first);
    *value = flags[i].second;
    return KILN_OK;
}
void real_builds(const char* root) {
    int builds = 0;
    for (const char* side : {"client", "server"})
        for (const auto& path : std::filesystem::directory_iterator(std::filesystem::path(root) / "sigdb/types" / side)) {
            if (path.path().stem() == "c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f") continue;
            std::ifstream f(path.path()); const auto dump = nlohmann::json::parse(f);
            fake_types::Catalog c; bases.clear();
            for (const auto& t : dump["types"]) {
                uint8_t kind = t.value("kind", 0); const uint32_t size = t.value("size", 0u);
                if (kind == KILN_TYPE_TYPEDEF) kind = size == 1 ? KILN_TYPE_U8 : size == 2 ? KILN_TYPE_U16 : size == 4 ? KILN_TYPE_U32 : KILN_TYPE_U64;
                std::vector<fake_types::Field> fields;
                if (kind == KILN_TYPE_STRUCT && t.contains("fields"))
                    for (const auto& field : t["fields"]) fields.push_back({field.value("name", ""), field.value("type", ""), field.value("offset", 0ull)});
                const auto name = t.value("qualifiedName", ""); c.add(name, size, kind, 0, std::move(fields));
                if ((kind == KILN_TYPE_STRUCT || kind == KILN_TYPE_BLOB_ARRAY) && t.contains("inner"))
                    bases[name] = t["inner"];
                if (name == "keen::actor::StateFlag") {
                    flags.clear();
                    for (const auto& v : t["values"]) flags.emplace_back(v.at("name"), v.at("value"));
                    c.find(name)->count = flags.size();
                }
            }
            auto types = fake_types::api(&c); types.type_info = &type_info;
            types.type_enum = &type_enum;
            assist::Layout swing;
            assert(assist::resolve(&types, &swing));
            // The checked-in ECS dumps omit resource types. Their absence must only
            // disable the preflight, never the swing or the observation of its result.
            assert(swing.ok_reqs() == bool(c.find("keen::actor::ActorSequenceResource")));
            assert(swing.ok_grounded() && swing.ok_effective_playback() && swing.dead_bit >= 0);
            assert(swing.grounded_bit == 0 && swing.actor_state == 0xbf8);
            const auto state = sequence::resolve_state(&types); const auto hold = sequence::resolve_hold(&types);
            assert(state.ok() && hold.ok());
            assert(state.runtime == 0xc08 && state.runtime_size == 24 && state.seq == 0xc08 && state.time == 0xc10 && state.call == 0xc1c && state.minimum == 0xc20);
            assert(hold.sub == 0x170 && hold.time == 0x180 && hold.play == 0x1b1 && hold.set == 0xbd0 && hold.id.minimum == 0xc20);
            auto* playback = c.find("keen::actor::ActionSequencePlaybackContext"); const auto fields = playback->fields;
            std::erase_if(playback->fields, [](auto& f) { return f.name == "setStateMask"; }); playback->count = playback->fields.size();
            assert(!sequence::resolve_hold(&types).ok() && sequence::resolve_state(&types).ok());
            playback->fields = fields; playback->count = fields.size();
            auto* runtime = c.find("keen::actor::SequenceRuntimeId");
            std::erase_if(runtime->fields, [](auto& f) { return f.name == "callIndex"; }); runtime->count = runtime->fields.size();
            assert(!sequence::resolve_state(&types).ok() && sequence::resolve_hold(&types).ok());
            std::printf("PASS %s: actor state and playback historical values unchanged; missing fields have independent scope\n", path.path().stem().c_str());
            ++builds;
        }
    assert(builds == 11);  // every type dump except c5c9fe50, including client 27410447 and server 27410843
}
}
int main(int argc, char** argv) {
    assert(argc == 2);
    g_hold_cache.emplace(1, 1);
    holds_clear();  // the world's destroying thread may only signal the tick thread
    assert(clears == 0 && g_hold_cache.size() == 1);
    sequence_session();
    sequence_session();
    assert(clears == 1 && g_hold_cache.empty());
    uint32_t sequence = 99, call = 99;
    int64_t time = 99;
    // A missing reflected runtime id must not fall through to the old compiled actor layout.
    assert(t_sequence_state(7, &sequence, &time, &call) == KILN_ERR_UNAVAILABLE);
    assert(sequence == 99 && time == 99 && call == 99);
    E.trigger_counter = 0;
    assert(t_sequence_play(7, 42, KILN_SEQUENCE_TRIGGER_EXTERNAL | kSeqFlagHold) == KILN_ERR_UNAVAILABLE && triggers == 0);
    assert(t_sequence_play(7, 42, KILN_SEQUENCE_TRIGGER_EXTERNAL) == KILN_OK && triggers == 1);
    g_actor_state = {0xc08, 24, 0xc08, 0xc10, 0xc1c, 0xc20, nullptr};
    const uint32_t want = 42; const int64_t at = 12345;
    std::memcpy(actor.data() + 0xc08, &want, sizeof want);
    std::memcpy(actor.data() + 0xc10, &at, sizeof at); actor[0xc1c] = 3;
    assert(t_sequence_state(7, &sequence, &time, &call) == KILN_OK && sequence == want && time == at && call == 3);
    g_actor_hold.id = g_actor_state; g_actor_hold.sub = 0x170; g_actor_hold.time = 0x180;
    g_actor_hold.play = 0x1b1; g_actor_hold.set = 0xbd0; g_actor_hold.why = nullptr;
    actor[0x1b1] = 1;
    assert(t_sequence_play(7, 42, KILN_SEQUENCE_TRIGGER_EXTERNAL | kSeqFlagHold) == KILN_OK);
    const auto before = actor;
    holds_pre(1);
    uint64_t mask = 0; std::memcpy(&mask, actor.data() + 0xbd0, sizeof mask);
    assert(mask == 4);
    size_t changed = 0; for (size_t i = 0; i < actor.size(); ++i) changed += actor[i] != before[i];
    assert(changed == 1);
    real_builds(argv[1]);
    std::puts("sequence layout: checks passed across eleven reflected builds; held writes and state reads fail independently");
}
