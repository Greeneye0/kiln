// SPDX-License-Identifier: MIT
// kiln.vfx model particles (api-appearance D), on the host: the learned table (model_particle_core.h) and the cook's model fields,
// built bytes and `models` patch points (cook/define.cpp, build.cpp, pack.cpp). No game. What the module does with the bytes is in
// native/services/vfx/shaders/test/test_model_particle.py.
#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>

#include "../model_particle_core.h"
#include "../shaders/kiln_vfx_params.h"
#ifdef MODEL_COOK_TEST  // model_claims.h uses the cooker's GUIDs
#include <map>
#include <memory>

#include "../../visuals/tests/model_fixture.h"
#include "../model_claims.h"
#endif

namespace {
unsigned g_checks = 0;
#define CHECK(x)                                                                                 \
    do {                                                                                         \
        if (!(x)) {                                                                              \
            std::fprintf(stderr, "%s:%d: CHECK failed: %s\n", __FILE__, __LINE__, #x);           \
            std::abort();                                                                        \
        }                                                                                        \
        ++g_checks;                                                                              \
    } while (0)

kvb::Guid guid(uint8_t seed) {
    kvb::Guid g;
    for (int i = 0; i < 16; ++i) g.b[i] = static_cast<uint8_t>(seed + i);
    return g;
}

KilnModelDescriptor desc(uint32_t flags, uint32_t reason = 0, uint8_t seed = 1) {
    KilnModelDescriptor d{};
    d.size = sizeof d;
    d.flags = flags;
    d.reason = reason;
    std::memcpy(d.model_guid, guid(seed).b, 16);
    return d;
}

void table() {
    using namespace kvx::mp;
    KilnModelRef r;
    CHECK(ref_of("item:0x0000abcd", &r) && r.kind == KILN_MODEL_REF_ITEM && r.item_id == 0xabcd && r.size == sizeof r);
    CHECK(!ref_of("item:0x00000000", &r));
    CHECK(!ref_of("item:0xABCD0000", &r));  // canonical keys are lower case (define.cpp writes them)
    CHECK(!ref_of("item:abcd", &r));
    CHECK(ref_of("prop:Prop_Lantern_01", &r) && r.kind == KILN_MODEL_REF_PROP && std::string(r.key) == "Prop_Lantern_01");
    // a mod's own prop: its template is "<mod>.<name>.prop", the name the lookup finds it by (33.28: documented)
    CHECK(ref_of("prop:my-mod.shard.prop", &r) && r.kind == KILN_MODEL_REF_PROP && std::string(r.key) == "my-mod.shard.prop");
    CHECK(!ref_of("prop:", &r));
    CHECK(!ref_of("prop:" + std::string(128, 'a'), &r));
    CHECK(ref_of("prop:" + std::string(127, 'a'), &r));
    CHECK(!ref_of("live", &r) && !ref_of("none", &r));

    Answer a;
    CHECK(decide(KILN_OK, desc(KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_HAS_BOUNDS), &a) == Decision::Known && a.known &&
          a.model == guid(1));
    CHECK(decide(KILN_OK, desc(KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_SKINNED), &a) == Decision::Refused &&
          a.why.find("skinned") != std::string::npos);
    CHECK(decide(KILN_OK, desc(KILN_MODEL_HAS_MODEL | KILN_MODEL_EMPTY), &a) == Decision::Refused && !a.known);
    CHECK(decide(KILN_OK, desc(KILN_MODEL_NO_MODEL), &a) == Decision::Refused);
    CHECK(decide(KILN_OK, desc(KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_NO_RESOURCE), &a) == Decision::Refused);
    CHECK(decide(KILN_OK, desc(KILN_MODEL_HAS_MODEL, KILN_MODEL_REASON_MODEL_MISSING), &a) == Decision::Refused);
    CHECK(decide(KILN_OK, desc(KILN_MODEL_HAS_MODEL, KILN_MODEL_REASON_LAYOUT), &a) == Decision::NotYet);  // can't tell skinned
    CHECK(decide(KILN_OK, desc(KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_GEOMETRY, 0, 0xf0), &a) == Decision::Known);
    KilnModelDescriptor zero = desc(KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_GEOMETRY);
    std::memset(zero.model_guid, 0, 16);
    CHECK(decide(KILN_OK, zero, &a) == Decision::NotYet && !a.known);
    CHECK(decide(KILN_ERR_UNAVAILABLE, desc(0, KILN_MODEL_REASON_NOT_READY), &a) == Decision::NotYet);
    CHECK(decide(KILN_ERR_WRONG_THREAD, desc(0), &a) == Decision::Elsewhere);  // another world's tick: queued again, not dropped
    CHECK(decide(KILN_ERR_NOT_FOUND, desc(0, KILN_MODEL_REASON_NOT_FOUND), &a) == Decision::Refused && !a.why.empty());

    // the file: round trip, and nothing of another build, side or shape
    const Header h{"5f0e", "client"};
    Table t;
    t["item:0x0000abcd"] = Answer{true, guid(7), ""};
    t["prop:Prop_Lantern_01"] = Answer{false, {}, "a skinned model (it has a skeleton): model particles draw rigid models only"};
    const std::string text = to_json(h, t);
    Table back;
    std::string why;
    CHECK(from_json(text, h, &back, &why) && back == t);
    // "named": what the mods' files named when an answer was learned, for the keys they named; a table of an earlier Kiln has none
    Said said, said_back;
    said["item:0x0000abcd"] = guid(8);
    said["prop:not_in_the_table"] = guid(9);  // never written without its answer
    CHECK(from_json(to_json(h, t, said), h, &back, &why, &said_back) && back == t && said_back.size() == 1 &&
          said_back.at("item:0x0000abcd") == guid(8));
    CHECK(from_json(text, h, &back, &why, &said_back) && said_back.empty());
    for (const char* named : {R"("x")", R"({"item:0x00000001":"000102030405060708090a0b0c0d0e0f"})", R"({"item:0x0000abcd":"zz"})",
                              R"({"item:0x0000abcd":"00000000000000000000000000000000"})"})
        CHECK(!from_json(std::string(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"refused":"x"}},"named":)") + named + "}",
                         h, &back, &why, &said_back) &&
              back.empty() && said_back.empty());
    // "late": a model seen only after the game's resources started, which the check at that moment leaves in
    Table late = t;
    late["prop:late"] = Answer{true, guid(7), "", true};
    CHECK(from_json(to_json(h, late, said), h, &back, &why, &said_back) && back == late && back.at("prop:late").late && said_back.size() == 1);
    for (const char* list : {R"({})", R"(["item:0x0000abcd"])", R"(["prop:not_in_the_table"])", R"([1])"})
        CHECK(!from_json(std::string(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"refused":"x"}},"late":)") + list + "}",
                         h, &back, &why, &said_back) &&
              back.empty());
    {
        Table used{{"a", {true, guid(1), ""}}, {"b", {true, guid(2), "", true}}, {"c", {true, guid(3), ""}}, {"d", {false, {}, "x"}}};
        CHECK((gone(&used, {guid(1), guid(2), guid(9)}) == std::set<kvb::Guid>{guid(1), guid(9)}));
        CHECK(!used.at("a").known && used.at("a").why == kNoModel && used.at("b").known && used.at("c").known && used.at("d").why == "x");
    }
    CHECK(!from_json(text, Header{"other", "client"}, &back, &why) && back.empty() && why.find("game build") != std::string::npos);
    CHECK(!from_json(text, Header{"5f0e", "server"}, &back, &why) && back.empty());
    CHECK(!from_json(text, Header{"", "client"}, &back, &why));
    CHECK(!from_json("{", h, &back, &why));
    CHECK(!from_json(R"({"format":2,"game":"5f0e","side":"client","models":{}})", h, &back, &why));
    CHECK(!from_json(R"({"format":1,"game":"5f0e","side":"client","models":{"item:abcd":{"model":"000102030405060708090a0b0c0d0e0f"}}})", h, &back, &why));
    CHECK(!from_json(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"model":"00000000000000000000000000000000"}}})", h, &back, &why));
    CHECK(!from_json(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"model":"zz"}}})", h, &back, &why));
    CHECK(!from_json(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"refused":""}}})", h, &back, &why));
    CHECK(!from_json(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"model":"000102030405060708090a0b0c0d0e0f","refused":"x"}}})", h, &back, &why));
    CHECK(from_json(R"({"format":1,"game":"5f0e","side":"client","models":{}})", h, &back, &why) && back.empty());
    CHECK(!from_json(std::string(kMaxFileBytes + 1, ' '), h, &back, &why));
    // A refusal longer than Kiln writes is no table of Kiln's. Cut to kMaxWhy bytes it ended inside a UTF-8 sequence, and the next
    // write threw (nlohmann's strict UTF-8) in the learner's tick: the tick was removed with a crash report, at every start.
    const std::string long_why = std::string(kMaxWhy - 1, 'a') + "\xc3\xa9";
    CHECK(!from_json(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"refused":")" + long_why + R"("}}})", h, &back,
                     &why) &&
          back.empty() && why.find("limit") != std::string::npos);
    CHECK(from_json(R"({"format":1,"game":"5f0e","side":"client","models":{"item:0x0000abcd":{"refused":")" + std::string(kMaxWhy - 2, 'a') +
                        "\xc3\xa9" + R"("}}})",
                    h, &back, &why) &&
          back.at("item:0x0000abcd").why.size() == kMaxWhy);
    // and a write never throws, whatever reason it is given: cut on a whole character, a byte that is no UTF-8 replaced
    Table odd;
    odd["item:0x0000abcd"] = Answer{false, {}, long_why};
    odd["item:0x0000abce"] = Answer{false, {}, "not \xff UTF-8"};
    bool threw = false;
    std::string written;
    try {
        written = to_json(h, odd);
    } catch (...) {
        threw = true;
    }
    CHECK(!threw && from_json(written, h, &back, &why) && back.at("item:0x0000abcd").why == std::string(kMaxWhy - 1, 'a'));

    kvb::Guid g;
    std::string w;
    CHECK(answer_of(t, "item:0x0000abcd", &g, &w) == kvb::CookOptions::ModelAnswer::Known && g == guid(7));
    CHECK(answer_of(t, "prop:Prop_Lantern_01", &g, &w) == kvb::CookOptions::ModelAnswer::Refused && w.find("skinned") != std::string::npos);
    CHECK(answer_of(t, "item:0x00000001", &g, &w) == kvb::CookOptions::ModelAnswer::Unknown);
}

// The learner's queue over its two ticks. kiln.gamedata answers on the thread of the world kiln.content serves: a host's server
// world (its client world's tick gets KILN_ERR_WRONG_THREAD), a joined client's client world (there is no server world, so
// no server tick at all). A key is never lost to the wrong world's tick, and the right one learns it in the same generation.
void queue() {
    using namespace kvx::mp;
    Queue q;
    q.want("prop:Prop_Lantern_01");
    q.want("item:0x0000abcd");
    q.want("item:0x0000abcd");  // once
    q.want("Prop_Lantern_01");  // not a canonical key: never queued
    CHECK(q.wanted.size() == 2 && q.pending.size() == 2);
    const uint64_t gen = 5;

    // what kiln.gamedata answers on each world's thread when it serves `served`
    auto resolver = [](uint32_t served, uint32_t tick, int* calls) {
        return [=](const KilnModelRef* ref, KilnModelDescriptor* d) -> KilnResult {
            ++*calls;
            if (tick != served) return KILN_ERR_WRONG_THREAD;
            *d = desc(KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_GEOMETRY, 0, static_cast<uint8_t>(ref->kind * 16));
            return KILN_OK;
        };
    };
    auto tick = [&](Queue& queue, uint32_t served, uint32_t world, int* calls) {
        std::vector<std::pair<std::string, Answer>> learned;
        std::vector<std::string> back;
        uint64_t ep = 0;
        const auto todo = queue.take(gen, 16, &ep);
        resolve_batch(todo, resolver(served, world, calls), &learned, &back);
        queue.finish(todo.size(), back, ep);
        return learned;
    };

    // a host whose kiln.content serves the server world: the client world's tick (first) gives every key back after one try
    int calls = 0;
    auto learned = tick(q, KILN_WORLD_SERVER, KILN_WORLD_CLIENT, &calls);
    CHECK(learned.empty() && calls == 1 && q.pending.size() == 2);
    calls = 0;
    learned = tick(q, KILN_WORLD_SERVER, KILN_WORLD_SERVER, &calls);
    CHECK(learned.size() == 2 && calls == 2 && q.pending.empty());
    CHECK(learned[0].first == "item:0x0000abcd" && learned[0].second.known && learned[0].second.model == guid(KILN_MODEL_REF_ITEM * 16));

    // a joined client: only the client world ticks, and kiln.content serves it
    Queue j;
    j.want("item:0x0000abcd");
    calls = 0;
    learned = tick(j, KILN_WORLD_CLIENT, KILN_WORLD_CLIENT, &calls);
    CHECK(learned.size() == 1 && learned[0].second.known && j.pending.empty());

    // a key not ready yet waits for the next generation (a world becoming ready moves it), then is asked again
    Queue n;
    n.want("item:0x0000abcd");
    std::vector<std::pair<std::string, Answer>> none;
    std::vector<std::string> back;
    resolve_batch(n.take(gen, 16), [](const KilnModelRef*, KilnModelDescriptor* d) -> KilnResult { d->reason = KILN_MODEL_REASON_NOT_READY; return KILN_ERR_UNAVAILABLE; },
                  &none, &back);
    CHECK(none.empty() && back.empty() && n.pending.empty());
    CHECK(n.take(gen, 16).empty() && n.take(gen + 1, 16).size() == 1);

    // at most n per tick, the rest on the next one
    Queue m;
    for (uint32_t i = 1; i <= 20; ++i) {
        char key[24];
        std::snprintf(key, sizeof key, "item:0x%08x", i);
        m.want(key);
    }
    CHECK(m.take(gen, 16).size() == 16 && m.take(gen, 16).size() == 4 && m.take(gen, 16).empty());
    // the table's bound holds for the queue too
    Queue full;
    for (uint32_t i = 1; i <= kMaxKeys + 3; ++i) {
        char key[24];
        std::snprintf(key, sizeof key, "item:0x%08x", i);
        full.want(key);
    }
    CHECK(full.wanted.size() == kMaxKeys);
    // Past the bound a key is never learned. The cook knows to keep the fallback.
    CHECK(full.want("item:0x00000001") && !full.want("item:0x7fffffff"));
    {
        kvb::Guid g;
        std::string w;
        Table some;
        some["item:0x7ffffffe"] = Answer{true, guid(3), ""};
        CHECK(ask(full, some, "item:0x7fffffff", &g, &w) == kvb::CookOptions::ModelAnswer::Refused && w.find("at most 4096") != std::string::npos);
        CHECK(ask(full, some, "item:0x7ffffffe", &g, &w) == kvb::CookOptions::ModelAnswer::Known && g == guid(3));  // carried: drawn
        Queue room;
        w.clear();
        CHECK(ask(room, some, "item:0x7fffffff", &g, &w) == kvb::CookOptions::ModelAnswer::Unknown && w.empty() && room.wanted.size() == 1);
    }
    // the table written keeps every key asked for now, also when earlier starts carried a full table of keys no mod names any more
    Table carried;
    for (uint32_t i = 1; i <= kMaxKeys; ++i) {
        char key[24];
        std::snprintf(key, sizeof key, "item:0x%08x", i);
        carried[key] = Answer{true, guid(1), ""};
    }
    Table learned_now = carried;
    learned_now["prop:Zz_Asked_Now"] = Answer{true, guid(9), ""};  // sorts after every item key
    const std::set<std::string> asked = {"prop:Zz_Asked_Now"};
    const Header hh{"5f0e", "client"};
    Table back_in;
    std::string why_not;
    CHECK(from_json(to_json(hh, learned_now), hh, &back_in, &why_not) && !back_in.count("prop:Zz_Asked_Now"));  // unbounded: lost
    CHECK(from_json(to_json(hh, bounded(learned_now, asked)), hh, &back_in, &why_not));
    CHECK(back_in.size() == kMaxKeys && back_in.count("prop:Zz_Asked_Now") && back_in.at("prop:Zz_Asked_Now").model == guid(9));
    CHECK(bounded(carried, {}).size() == kMaxKeys && bounded({}, asked).empty());
    // nor more bytes than from_json reads: 4096 refused prop keys of 127 bytes, mostly quote marks (two bytes each once escaped),
    // came to 1.3 MB, so every later start dropped the whole table and every model particle drew nothing, for good
    Table wide;
    std::string last;
    for (uint32_t i = 0; i < kMaxKeys; ++i) {
        char num[8];
        std::snprintf(num, sizeof num, "%04u", static_cast<unsigned>(i));
        last = "prop:" + std::string(num) + std::string(123, '"');
        wide[last] = Answer{false, {}, "no such item or template in this game"};
    }
    const std::string wide_text = to_json(hh, bounded(wide, {last}));
    CHECK(wide_text.size() <= kMaxFileBytes);
    CHECK(from_json(wide_text, hh, &back_in, &why_not) && back_in.count(last) && back_in.size() < kMaxKeys);
    CHECK(bounded(learned_now, asked) == bounded(bounded(learned_now, asked), asked));  // what fits stays as it was

    // again() takes back only keys it knows
    full.again({"item:0x7fffffff"});
    CHECK(!full.pending.count("item:0x7fffffff"));

    // the table is written once nothing is pending or in flight and an answer changed. With no game build known there is no file:
    // the learner goes idle (its idle poll) instead of staying dirty and asking the resolver on every step of both worlds.
    Queue w;
    w.want("item:0x0000abcd");
    bool dirty = true;
    CHECK(!due(w, hh, &dirty) && dirty);  // a key is still pending
    uint64_t ep = 0;
    CHECK(w.take(gen, 16, &ep).size() == 1 && w.in_flight == 1);
    CHECK(!due(w, hh, &dirty) && dirty);  // still in flight: do not flush prematurely
    w.finish(1, {}, ep);
    CHECK(w.in_flight == 0 && due(w, hh, &dirty) && !dirty);
    CHECK(!due(w, hh, &dirty) && !dirty);  // nothing changed since
    dirty = true;
    CHECK(!due(w, Header{}, &dirty));
    CHECK(!dirty);

    // Concurrent host ticks: server pops 16/20, client pops the last 4 (Elsewhere). Server finishing first must not flush while
    // client's 4 keys are still in flight; once client returns them via finish(), pending is non-empty until server resolves them.
    {
        Queue host;
        for (uint32_t i = 1; i <= 20; ++i) {
            char key[24];
            std::snprintf(key, sizeof key, "item:0x%08x", i);
            host.want(key);
        }
        uint64_t ep_s = 0, ep_c = 0;
        const auto s_batch = host.take(gen, 16, &ep_s);
        const auto c_batch = host.take(gen, 16, &ep_c);
        CHECK(s_batch.size() == 16 && c_batch.size() == 4 && host.pending.empty() && host.in_flight == 20);
        bool host_dirty = true;
        host.finish(s_batch.size(), {}, ep_s);
        CHECK(host.in_flight == 4 && !due(host, hh, &host_dirty) && host_dirty);
        host.finish(c_batch.size(), c_batch, ep_c);
        CHECK(host.in_flight == 0 && host.pending.size() == 4 && !due(host, hh, &host_dirty) && host_dirty);
        const auto s_rest = host.take(gen, 16, &ep_s);
        CHECK(s_rest.size() == 4 && host.pending.empty() && host.in_flight == 4);
        host.finish(s_rest.size(), {}, ep_s);
        CHECK(host.in_flight == 0 && due(host, hh, &host_dirty) && !host_dirty);
    }

    // Prepare rollback / reload: reset() drops queued keys and advances epoch so stale in-flight completions cannot corrupt state.
    {
        Queue rb;
        rb.want("prop:Dropped_Mod_Prop");
        uint64_t stale_ep = 0;
        const auto taken = rb.take(gen, 16, &stale_ep);
        CHECK(taken.size() == 1 && rb.in_flight == 1);
        rb.reset();
        CHECK(rb.wanted.empty() && rb.pending.empty() && rb.in_flight == 0 && rb.generation == ~0ull);
        rb.want("prop:Kept_Mod_Prop");
        rb.finish(taken.size(), taken, stale_ep);  // stale completion ignored
        CHECK(rb.wanted.size() == 1 && rb.wanted.count("prop:Kept_Mod_Prop") && !rb.wanted.count("prop:Dropped_Mod_Prop"));
        CHECK(rb.pending.size() == 1 && rb.in_flight == 0);
    }

    // Bounded write retry: backoff 2s/4s/6s, warn once per episode, stop after kMaxAttempts, fresh budget on new change, full reset on success.
    {
        WriteRetry wr;
        CHECK(wr.ready(0));
        bool warn = false;
        CHECK(wr.on_failure(100, &warn) && warn);
        CHECK(!wr.ready(2099) && wr.ready(2100));
        CHECK(wr.on_failure(2100, &warn) && !warn);
        CHECK(!wr.ready(6099) && wr.ready(6100));
        CHECK(wr.on_failure(6100, &warn) && !warn);
        CHECK(!wr.ready(12099) && wr.ready(12100));
        CHECK(!wr.on_failure(12100, &warn) && !warn);  // cap hit: stop retrying
        wr.arm_new_change();
        CHECK(wr.ready(12100));
        CHECK(wr.on_failure(12100, &warn) && !warn);  // warning latch stays until a write succeeds
        wr.reset();
        CHECK(wr.ready(0) && wr.on_failure(0, &warn) && warn);  // fresh episode warns again
    }
}

#ifdef MODEL_COOK_TEST
uint32_t u32(const kvb::Bytes& b, size_t at) {
    uint32_t v;
    std::memcpy(&v, &b[at], 4);
    return v;
}
uint16_t u16(const kvb::Bytes& b, size_t at) {
    uint16_t v;
    std::memcpy(&v, &b[at], 2);
    return v;
}
float f32(const kvb::Bytes& b, size_t at) {
    float v;
    std::memcpy(&v, &b[at], 4);
    return v;
}
// A BlobArray {i32 rel, u32 count} at `field` of the VfxResource: the first element's offset and the count.
std::pair<size_t, uint32_t> array(const kvb::Bytes& r, size_t field) {
    const int32_t rel = static_cast<int32_t>(u32(r, field));
    return {static_cast<size_t>(static_cast<int64_t>(field) + rel), u32(r, field + 4)};
}
bool near(float a, float b) { return std::fabs(a - b) < 1e-5f; }

struct Cooked {
    kvb::CookResult r;
    kvb::Bytes vfx;     // the one VfxResource
    kvb::Bytes data;    // its gpuResourceData
    std::pair<size_t, uint32_t> models, meshes;
};

Cooked cook(const std::string& block, const kvb::CookOptions& opt, const std::string& name = "fx") {
    kvb::ModInput mod;
    if (const char* sample = std::getenv("VFX_MODEL_SAMPLE")) mod.dir = sample;
    mod.id = "m";
    mod.side = "client";
    mod.clients = "mod";
    mod.documents.emplace_back("blocks/a.json", R"({"format":1,"vfx":{")" + name + R"(":)" + block + "}}");
    Cooked c;
    c.r = kvb::cook_mods({mod}, opt);
    if (std::getenv("MODEL_TEST_VERBOSE"))
        for (const auto& e : c.r.errors) std::fprintf(stderr, "  error: %s\n", e.c_str());
    for (const auto& s : c.r.resources)
        if (s.type == kvb::kTypeVfx) c.vfx = s.data;
    if (!c.vfx.empty()) {
        const auto [at, n] = array(c.vfx, 0x2c);
        c.data.assign(c.vfx.begin() + static_cast<std::ptrdiff_t>(at), c.vfx.begin() + static_cast<std::ptrdiff_t>(at + n));
        c.models = array(c.vfx, 0x3c);
        c.meshes = array(c.vfx, 0x34);
    }
    return c;
}

bool has(const std::vector<std::string>& v, const char* needle) {
    for (const auto& s : v)
        if (s.find(needle) != std::string::npos) return true;
    return false;
}

void cook_tests() {
    kvb::CookOptions known;
    std::vector<std::string> asked;
    known.model_of = [&](const std::string& key, kvb::Guid* g, std::string* why) {
        asked.push_back(key);
        if (key == "item:0x0000abcd") return *g = guid(0x40), kvb::CookOptions::ModelAnswer::Known;
        if (key == "prop:Prop_Lantern_01") return *g = guid(0x80), kvb::CookOptions::ModelAnswer::Known;
        if (key == "prop:Skinned") return *why = "a skinned model", kvb::CookOptions::ModelAnswer::Refused;
        return kvb::CookOptions::ModelAnswer::Unknown;
    };

    // one model particle, known: the KMP block, a models patch on KMP_MODEL, no mesh or image patch, KE_CHILD_STATE = KMP_STATE_SIZE
    {
        const Cooked c = cook(R"({"particles":[{"burst":3,"lifetime":2,"model":"item:43981","spinAxis":[0,0,2],"spin":90,
            "orbit":{"axis":[0,1,0],"radius":1.5,"degreesPerSecond":[180,360],"phaseDegrees":450},"size":0.5,"color":"#ffffff"}]})",
                              known);
        CHECK(c.r.errors.empty());
        CHECK(asked.size() == 1 && asked[0] == "item:0x0000abcd");  // the canonical key
        CHECK(c.r.blocks.size() == 1 && c.r.blocks[0].entries == 2);
        CHECK(c.models.second == 1 && c.meshes.second == 0);
        CHECK(array(c.vfx, 0x4c).second == 0);  // no image patch (not even the soft glow)
        const size_t at = c.models.first;
        const uint16_t start = u16(c.vfx, at), count = u16(c.vfx, at + 2);
        CHECK(count == 4 && start == KE_BLOCK_SIZE + KMP_MODEL);
        kvb::Guid g;
        std::memcpy(g.b, &c.vfx[at + 4], 16);
        CHECK(g == guid(0x40));
        CHECK(u32(c.data, KE_CHILD_STATE) == KMP_STATE_SIZE);
        CHECK(c.data.size() == KE_BLOCK_SIZE + KMP_BLOCK_SIZE);
        const size_t b = KE_BLOCK_SIZE;
        CHECK(u32(c.data, b + KS_VERSION) == KILN_VFX_ABI);
        CHECK(u32(c.data, b + KMP_MODEL) == KMP_NO_MODEL);  // the game writes the handle over it
        CHECK(u32(c.data, b + KS_DRAW_FLAGS) == 0 && u32(c.data, b + KS_FLAGS) == 0 && u32(c.data, b + KS_MESH) == 0 && u32(c.data, b + KS_IMAGE) == 0);
        CHECK(u32(c.data, b + KMP_FLAGS) == KMP_FLAG_ORBIT);
        CHECK(near(f32(c.data, b + KMP_SPIN_AXIS), 0) && near(f32(c.data, b + KMP_SPIN_AXIS + 4), 0) && near(f32(c.data, b + KMP_SPIN_AXIS + 8), 1));
        CHECK(near(f32(c.data, b + KMP_ORBIT_AXIS + 4), 1) && near(f32(c.data, b + KMP_ORBIT_RADIUS), 1.5f));
        CHECK(near(f32(c.data, b + KMP_ORBIT_RATE_MIN), 3.14159265f) && near(f32(c.data, b + KMP_ORBIT_RATE_MAX), 6.2831853f));
        CHECK(near(f32(c.data, b + KMP_ORBIT_PHASE), 3.14159265f / 2));  // 450 degrees = 90
        CHECK(near(f32(c.data, b + KS_SPIN_MIN), 3.14159265f / 2));
        CHECK(near(f32(c.data, b + KMP_DISSOLVE), -0.3f) && near(f32(c.data, b + KMP_DISSOLVE + 4), 0.7f) && near(f32(c.data, b + KMP_DISSOLVE + 12), 1.0f));
        CHECK(near(f32(c.data, b + KMP_EDGE), 1.0f) && u32(c.data, b + KMP_RESERVED) == 0);
        CHECK(near(f32(c.data, b + KS_SIZE_CURVE), 0.5f) && near(f32(c.data, b + KS_COLOR_CURVE + 4), 1.0f));
    }
    // two model particles and a quad in one effect: two models patches, one mesh patch, in particle order
    {
        asked.clear();
        const Cooked c = cook(R"({"particles":[{"burst":1,"model":"item:0xABCD"},{"burst":1},{"burst":1,"model":"prop:Prop_Lantern_01"}]})", known);
        CHECK(c.r.errors.empty() && c.models.second == 2 && c.meshes.second == 1);
        const size_t at = c.models.first;
        kvb::Guid g0, g1;
        std::memcpy(g0.b, &c.vfx[at + 4], 16);
        std::memcpy(g1.b, &c.vfx[at + 24], 16);
        CHECK(g0 == guid(0x40) && g1 == guid(0x80));
        CHECK(u16(c.vfx, at) == KE_BLOCK_SIZE + KMP_MODEL);
        CHECK(u16(c.vfx, at + 20) == 2 * KE_BLOCK_SIZE + KMP_BLOCK_SIZE + KS_BLOCK_SIZE + KE_BLOCK_SIZE + KMP_MODEL);
        CHECK(u32(c.data, KE_BLOCK_SIZE + KMP_BLOCK_SIZE + KE_CHILD_STATE) == KS_STATE_SIZE);  // the quad's emitter is as before
        // no "size": a model draws at its own size (1), the quad at its 0.25 m
        CHECK(near(f32(c.data, KE_BLOCK_SIZE + KS_SIZE_CURVE), 1.0f));
        CHECK(near(f32(c.data, 2 * KE_BLOCK_SIZE + KMP_BLOCK_SIZE + KS_SIZE_CURVE), 0.25f));
    }
    // An unknown or refused client model gets a real sprite, including its mesh, image and matching child state.
    {
        const Cooked c = cook(R"({"particles":[{"burst":1,"model":"prop:Unseen","size":0.4,"color":"#ff0000","alpha":0.7}]})", known);
        CHECK(c.r.errors.empty() && c.r.mod_errors.empty() && c.r.blocks.size() == 1 && c.models.second == 0);
        CHECK(c.meshes.second == 1 && c.r.used_meshes == 1 && c.data.size() == KE_BLOCK_SIZE + KS_BLOCK_SIZE);
        CHECK(u32(c.data, KE_CHILD_STATE) == KS_STATE_SIZE && u32(c.data, KE_BLOCK_SIZE + KS_FLAGS) == KS_FLAG_FACE_CAMERA);
        CHECK(near(f32(c.data, KE_BLOCK_SIZE + KS_SIZE_CURVE), 0.4f) && near(f32(c.data, KE_BLOCK_SIZE + KS_ALPHA_CURVE), 0.7f));
        CHECK(near(f32(c.data, KE_BLOCK_SIZE + KS_COLOR_CURVE), 1.f) && near(f32(c.data, KE_BLOCK_SIZE + KS_COLOR_CURVE + 4), 0.f));
        const auto [at, n] = array(c.vfx, 0x4c);
        CHECK(n == 1 && u16(c.vfx, at) == KE_BLOCK_SIZE + KS_IMAGE);
        CHECK(!std::memcmp(&c.vfx[at + 4], kvb::soft_glow_texture().b, 16));
        CHECK(has(c.r.warnings, "fallback") && has(c.r.warnings, "next start"));
        const Cooked d = cook(R"({"particles":[{"burst":1,"model":"prop:Skinned"}]})", known);
        CHECK(d.r.errors.empty() && d.r.mod_errors.empty() && d.r.blocks.size() == 1 && d.models.second == 0);
        CHECK(d.meshes.second == 1 && has(d.r.warnings, "a skinned model") && has(d.r.warnings, "fallback") && !has(d.r.warnings, "next start"));
        const Cooked e = cook(R"({"particles":[{"burst":1,"model":"prop:Unseen"}]})", kvb::CookOptions{});  // no table at all
        CHECK(e.r.errors.empty() && e.r.blocks.size() == 1 && e.models.second == 0 && !has(e.r.warnings, "next start"));  // a server: quiet
        CHECK(e.meshes.second == 0 && array(e.vfx, 0x4c).second == 0 && u32(e.data, KE_BLOCK_SIZE + KMP_MODEL) == KMP_NO_MODEL);
    }
    // The local layer keeps following its attachment while the client is still learning the model.
    {
        for (const bool learned : {false, true}) {
            const Cooked c = cook(learned ? R"({"particles":[{"burst":1,"space":"local","model":"item:43981"}]})"
                                          : R"({"particles":[{"burst":1,"space":"local","model":"prop:Unseen"}]})", known);
            CHECK(c.r.errors.empty() && c.r.blocks.size() == 1);
            CHECK(c.models.second == learned && c.meshes.second == !learned);
            const char* module = learned ? "kiln_model_local" : "kiln_sprite_local";
            CHECK(std::any_of(c.r.blobs.begin(), c.r.blobs.end(), [&](const auto& b) { return b.what == module; }));
        }
    }
    // "spinAxis" on a quad that doesn't face the camera (33.28): the flag and the axis behind the sprite's block. A particle
    // that doesn't say it gets the block it always got.
    {
        const Cooked c = cook(R"({"particles":[{"burst":1,"mesh":"quad-xz","spin":90,"spinAxis":[0,2,0]}]})", kvb::CookOptions{});
        CHECK(c.r.errors.empty() && c.data.size() == KE_BLOCK_SIZE + KS_SPIN_BLOCK_SIZE);
        CHECK(u32(c.data, KE_BLOCK_SIZE + KS_FLAGS) == KS_FLAG_SPIN_AXIS);
        CHECK(near(f32(c.data, KE_BLOCK_SIZE + KS_SPIN_AXIS), 0) && near(f32(c.data, KE_BLOCK_SIZE + KS_SPIN_AXIS + 4), 1) &&
              near(f32(c.data, KE_BLOCK_SIZE + KS_SPIN_AXIS + 8), 0));
        const Cooked plain = cook(R"({"particles":[{"burst":1,"mesh":"quad-xz","spin":90}]})", kvb::CookOptions{});
        CHECK(plain.r.errors.empty() && plain.data.size() == KE_BLOCK_SIZE + KS_BLOCK_SIZE && u32(plain.data, KE_BLOCK_SIZE + KS_FLAGS) == 0);
        const Cooked still = cook(R"({"particles":[{"burst":1,"faceCamera":false,"spinAxis":[1,0,0]}]})", kvb::CookOptions{});
        CHECK(still.r.errors.empty() && u32(still.data, KE_BLOCK_SIZE + KS_FLAGS) == KS_FLAG_SPIN_AXIS);
        // two quads in one effect: the longer block moves what follows it, patch points included
        const Cooked two = cook(R"({"particles":[{"burst":1,"mesh":"quad-xz","spinAxis":[0,1,0]},{"burst":1}]})", kvb::CookOptions{});
        CHECK(two.r.errors.empty() && two.meshes.second == 2);
        CHECK(u32(two.data, KE_BLOCK_SIZE + KS_SPIN_BLOCK_SIZE + KE_CHILD_STATE) == KS_STATE_SIZE);
        CHECK(u32(two.data, 2 * KE_BLOCK_SIZE + KS_SPIN_BLOCK_SIZE + KS_FLAGS) == KS_FLAG_FACE_CAMERA);
    }
    // a camera-facing quad rolls around the view axis, so an axis there says nothing
    for (const char* bad : {R"({"burst":1,"spinAxis":[0,1,0]})", R"({"burst":1,"mesh":"quad-xz","faceCamera":true,"spinAxis":[0,1,0]})",
                            R"({"burst":1,"mesh":"quad-xz","spinAxis":[0,0,0]})"}) {
        const Cooked c = cook(std::string(R"({"particles":[)") + bad + "]}", kvb::CookOptions{});
        CHECK(has(c.r.errors, "particles[0].spinAxis"));
    }
    // Past the table's room a mod goes whole, is said once and takes no part of the data store's share: the store is made
    // for the effects that are really served.
    {
        std::vector<kvb::ModInput> mods(3);
        const char* effects[3] = {R"("one":{"particles":[{"burst":1}]})",
                                  R"("two":{"particles":[{"burst":1}]},"three":{"particles":[{"burst":1}]})",
                                  R"("four":{"particles":[{"burst":1}]})"};
        for (size_t i = 0; i < mods.size(); ++i) {
            mods[i].id = std::string(1, static_cast<char>('a' + i)), mods[i].side = "client", mods[i].clients = "mod";
            mods[i].documents.emplace_back("blocks/a.json", std::string(R"({"format":1,"vfx":{)") + effects[i] + "}}");
        }
        kvb::CookOptions full;
        full.capacity.vfx = full.game.vfx + 2;
        const auto r = kvb::cook_mods(mods, full);
        CHECK(r.used_vfx == 2 && r.effect_data.size() == 2 && r.refused_mods.size() == 1 && r.mod_errors.count("b") &&
              r.mod_errors.at("b").size() == 1);
        for (const auto& e : r.effect_data) CHECK(e.mod != "b");
    }
    // One effect, two missing particles with different fallback choices and a known sibling. On the next start the
    // same definition uses the carried model without needing the fallback files or another registration.
    {
        const std::string block = R"({"particles":[
            {"burst":1,"model":"prop:Unseen","fallbackTexture":{"file":"vfx/spark.png","linear":true}},
            {"burst":1,"model":"prop:Unseen"},
            {"burst":1,"model":"item:43981","fallbackTexture":"ignored.png"}]})";
        const Cooked first = cook(block, known);
        CHECK(first.r.errors.empty() && first.r.blocks.size() == 1 && first.r.blocks[0].entries == 6);
        CHECK(first.models.second == 1 && first.meshes.second == 2 && first.r.used_meshes == 1);
        CHECK(!has(first.r.warnings, "ignored.png") && !has(first.r.warnings, "spark.png"));
        const auto [at, n] = array(first.vfx, 0x4c);
        CHECK(n == 2 && !std::memcmp(&first.vfx[at + 24 + 4], kvb::soft_glow_texture().b, 16));
        int textures = 0;
        for (const auto& s : first.r.resources)
            if (s.type == kvb::kTypeTexture) {
                ++textures;
                CHECK(!std::memcmp(&first.vfx[at + 4], s.guid.b, 16) && s.what.find("spark.png#linear") != std::string::npos);
            }
        CHECK(textures == 1);
        // what the effects' texture pool has to hold (texture_pool.h): each served texture once, with its size, and in the report
        CHECK(first.r.effect_textures.size() == 1);
        if (first.r.effect_textures.size() == 1) {
            const auto& t = first.r.effect_textures[0];
            CHECK(t.mod == "m" && t.block_bytes == 16 && t.width && t.height && t.levels && !t.id.empty());
            const auto report = kvb::report_json(first.r);
            CHECK(report["budget"]["effectTextures"]["textures"] == 1 &&
                  report["budget"]["effectTextures"]["mods"] == kvx::texpool::texture_bytes(t, 0));
        }
        // what the game's effect data store has to hold (data_store.h): each served VFX with the count its resource names
        CHECK(first.r.effect_data.size() == 1);
        if (first.r.effect_data.size() == 1) {
            const auto& e = first.r.effect_data[0];
            CHECK(e.mod == "m" && e.bytes && e.bytes == u32(first.vfx, 0x30) && !e.id.empty());
            const auto report = kvb::report_json(first.r);
            CHECK(report["budget"]["effectData"]["effects"] == 1 && report["budget"]["effectData"]["mods"] == e.bytes);
        }
        auto next = known;
        next.model_of = [](const std::string&, kvb::Guid* g, std::string*) { return *g = guid(7), kvb::CookOptions::ModelAnswer::Known; };
        next.read_file = [](const std::string&, kvb::Bytes*, std::string*) { CHECK(false); return false; };
        const Cooked second = cook(block, next);
        CHECK(second.r.errors.empty() && second.r.warnings.empty() && second.r.blocks.size() == 1);
        CHECK(second.models.second == 3 && second.meshes.second == 0 && array(second.vfx, 0x4c).second == 0);
        CHECK(first.r.blocks[0].guid == second.r.blocks[0].guid && first.r.blocks[0].definition == second.r.blocks[0].definition);
        const Cooked lost = cook(R"({"particles":[{"burst":1,"model":"prop:Unseen","fallbackTexture":"missing.png"}]})", known);
        CHECK(lost.r.errors.empty() && lost.r.blocks.size() == 1 && has(lost.r.warnings, "particles[0].fallbackTexture"));
        const auto [ip, count] = array(lost.vfx, 0x4c);
        CHECK(count == 1 && !std::memcmp(&lost.vfx[ip + 4], kvb::soft_glow_texture().b, 16));
    }
    // Additional fallback regressions: zero-GUID Known, empty-why Refused, corrupt & non-power-of-two fallbackTexture,
    // shared fallbackTexture dedup, spinAxis+orbit+omitted size on fallback, starter blob omission, and single-error malformed input.
    {
        // Known with a zero GUID must still fall back to a sprite and never emit a null VfxModelPatchPoint.
        kvb::CookOptions zero_known;
        zero_known.model_of = [](const std::string&, kvb::Guid* g, std::string*) {
            *g = kvb::Guid{};
            return kvb::CookOptions::ModelAnswer::Known;
        };
        const Cooked z = cook(R"({"particles":[{"burst":1,"model":"prop:ZeroGuid"}]})", zero_known);
        CHECK(z.r.errors.empty() && z.r.blocks.size() == 1 && z.models.second == 0 && z.meshes.second == 1);
        CHECK(has(z.r.warnings, "fallback"));

        // Refused with an empty reason still writes a clean warning without a blank reason segment.
        kvb::CookOptions empty_refuse;
        empty_refuse.model_of = [](const std::string&, kvb::Guid*, std::string* why) {
            why->clear();
            return kvb::CookOptions::ModelAnswer::Refused;
        };
        const Cooked er = cook(R"({"particles":[{"burst":1,"model":"prop:EmptyWhy"}]})", empty_refuse);
        CHECK(er.r.errors.empty() && er.r.blocks.size() == 1 && er.models.second == 0 && er.meshes.second == 1);
        CHECK(has(er.r.warnings, "no rigid model: using the fallback sprite") && !has(er.r.warnings, ": : "));

        // Corrupt (non-PNG) and non-power-of-two fallbackTexture files warn and fall back to the soft glow without failing the block.
        auto bad_png_opt = known;
        bad_png_opt.read_file = [](const std::string& path, kvb::Bytes* out, std::string*) {
            if (path.find("npot.png") != std::string::npos) {
                // Valid PNG signature + 13-byte IHDR declaring 3x3 RGBA (fails power-of-two check in decode_png).
                const uint8_t hdr[] = {0x89, 'P', 'N', 'G', 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 'I', 'H', 'D', 'R',
                                       0, 0, 0, 3, 0, 0, 0, 3, 8, 6, 0, 0, 0, 0, 0, 0, 0};
                out->assign(std::begin(hdr), std::end(hdr));
            } else {
                const char raw[] = "not a png at all";
                out->assign(raw, raw + sizeof(raw) - 1);
            }
            return true;
        };
        for (const char* name : {"corrupt.png", "npot.png"}) {
            const Cooked bp = cook(std::string(R"({"particles":[{"burst":1,"model":"prop:Unseen","fallbackTexture":")") + name + R"("}]})", bad_png_opt);
            CHECK(bp.r.errors.empty() && bp.r.blocks.size() == 1 && has(bp.r.warnings, "particles[0].fallbackTexture"));
            const auto [ip, count] = array(bp.vfx, 0x4c);
            CHECK(count == 1 && !std::memcmp(&bp.vfx[ip + 4], kvb::soft_glow_texture().b, 16));
        }

        // Two unseen model particles sharing one fallbackTexture emit one texture resource and patch both images to it.
        const Cooked shared = cook(R"({"particles":[
            {"burst":1,"model":"prop:UnseenA","fallbackTexture":"vfx/spark.png"},
            {"burst":1,"model":"prop:UnseenB","fallbackTexture":"vfx/spark.png"}]})", known);
        CHECK(shared.r.errors.empty() && shared.r.blocks.size() == 1 && shared.models.second == 0 && shared.meshes.second == 2);
        const auto [sip, scount] = array(shared.vfx, 0x4c);
        CHECK(scount == 2 && !std::memcmp(&shared.vfx[sip + 4], &shared.vfx[sip + 24 + 4], 16));
        int shared_tex = 0;
        for (const auto& s : shared.r.resources)
            if (s.type == kvb::kTypeTexture) ++shared_tex;
        CHECK(shared_tex == 1);
        CHECK(shared.r.effect_textures.size() == 1);

        // Unseen model particle with spinAxis, orbit, spin, roll and omitted size draws as a 1 m camera-facing sprite keeping spin/roll.
        const Cooked motion_fb = cook(R"({"particles":[{"burst":2,"lifetime":3,"model":"prop:Unseen","spinAxis":[0,0,1],"spin":90,"roll":45,
            "orbit":{"axis":[0,1,0],"radius":2.0,"degreesPerSecond":120}}]})", known);
        CHECK(motion_fb.r.errors.empty() && motion_fb.r.blocks.size() == 1 && motion_fb.models.second == 0 && motion_fb.meshes.second == 1);
        CHECK(motion_fb.data.size() == KE_BLOCK_SIZE + KS_BLOCK_SIZE && u32(motion_fb.data, KE_CHILD_STATE) == KS_STATE_SIZE);
        CHECK(u32(motion_fb.data, KE_BLOCK_SIZE + KS_FLAGS) == KS_FLAG_FACE_CAMERA);
        CHECK(near(f32(motion_fb.data, KE_BLOCK_SIZE + KS_SIZE_CURVE), 1.0f));
        CHECK(near(f32(motion_fb.data, KE_BLOCK_SIZE + KS_SPIN_MIN), 3.14159265f / 2));
        CHECK(near(f32(motion_fb.data, KE_BLOCK_SIZE + KS_ROLL_MIN), 3.14159265f / 4));

        // An all-fallback mod omits kiln_model from served blobs; a mixed mod serves kiln_model.
        auto has_blob = [](const kvb::CookResult& r, const char* name) {
            for (const auto& b : r.blobs)
                if (b.what == name) return true;
            return false;
        };
        CHECK(!has_blob(motion_fb.r, "kiln_model") && has_blob(motion_fb.r, "kiln_sprite"));
        const Cooked mixed = cook(R"({"particles":[{"burst":1,"model":"prop:Unseen"},{"burst":1,"model":"item:43981"}]})", known);
        CHECK(mixed.r.errors.empty() && has_blob(mixed.r, "kiln_model") && has_blob(mixed.r, "kiln_sprite"));

        // Filenames containing ".." inside a segment (not a parent-dir segment) are accepted by define.
        const Cooked dots = cook(R"({"particles":[{"burst":1,"model":"prop:Unseen","fallbackTexture":"vfx/a..b.png"}]})", known);
        CHECK(dots.r.errors.empty() && dots.r.blocks.size() == 1 && has(dots.r.warnings, "particles[0].fallbackTexture"));

        // Malformed fallbackTexture types emit one field error, never a duplicate relative-path error.
        for (const char* malformed : {
                 R"({"particles":[{"burst":1,"model":"prop:Unseen","fallbackTexture":123}]})",
                 R"({"particles":[{"burst":1,"model":"prop:Unseen","fallbackTexture":{}}]})",
                 R"({"particles":[{"burst":1,"model":"prop:Unseen","fallbackTexture":{"file":123}}]})",
                 R"({"particles":[{"burst":1,"model":"prop:Unseen","fallbackTexture":{"linear":true}}]})"}) {
            const Cooked mf = cook(malformed, known);
            CHECK(mf.r.blocks.empty() && mf.r.errors.size() == 1 && has(mf.r.errors, "particles[0].fallbackTexture"));
            CHECK(!has(mf.r.errors, "relative path"));
        }
    }
    // a quad is as before: no models array, the sprite's child state
    {
        const Cooked c = cook(R"({"particles":[{"burst":2}]})", known);
        CHECK(c.r.errors.empty() && c.models.second == 0 && c.meshes.second == 1 && u32(c.data, KE_CHILD_STATE) == KS_STATE_SIZE);
        CHECK(c.data.size() == KE_BLOCK_SIZE + KS_BLOCK_SIZE);
    }
    // mistakes name the field and register nothing
    const char* bad[][2] = {
        {R"({"burst":1,"fallbackTexture":"vfx/spark.png"})", "particles[0].fallbackTexture"},
        {R"({"burst":1,"model":"item:43981","fallbackTexture":"../x.png"})", "particles[0].fallbackTexture"},
        {R"({"burst":1,"model":"item:43981","fallbackTexture":"dir\\..\\x.png"})", "particles[0].fallbackTexture"},
        {R"({"burst":1,"model":"item:43981","fallbackTexture":"a\u0000b.png"})", "particles[0].fallbackTexture"},
        {R"({"burst":1,"model":"prop:Unseen","fallbackTexture":"a.txt"})", "particles[0].fallbackTexture"},
        {R"({"burst":1,"model":"prop:Unseen","fallbackTexture":{"file":"a.png","linear":7}})", "particles[0].fallbackTexture.linear"},
        {R"({"burst":1,"model":"item:0xABCD","texture":"a.png"})", "particles[0].texture"},
        {R"({"burst":1,"model":"item:0xABCD","mesh":"quad"})", "particles[0].mesh"},
        {R"({"burst":1,"model":"item:0xABCD","blend":"additive"})", "particles[0].blend"},
        {R"({"burst":1,"model":"item:0xABCD","lit":true})", "particles[0].lit"},
        {R"({"burst":1,"model":"item:0xABCD","emissive":0.5})", "particles[0].emissive"},
        {R"({"burst":1,"model":"item:0xABCD","spinAxis":[0,0,0]})", "particles[0].spinAxis"},
        {R"({"burst":1,"spinAxis":[0,1,0]})", "particles[0].spinAxis"},
        {R"({"burst":1,"orbit":{"axis":[0,1,0],"radius":1,"degreesPerSecond":90}})", "particles[0].orbit"},
        {R"({"burst":1,"model":"item:0xABCD","orbit":{"axis":[0,1,0],"degreesPerSecond":90}})", "particles[0].orbit.radius"},
        {R"({"burst":1,"model":"item:0xABCD","orbit":{"axis":[0,0,0],"radius":1,"degreesPerSecond":90}})", "particles[0].orbit.axis"},
        {R"({"burst":1,"model":"item:0xABCD","orbit":{"axis":[0,1,0],"radius":-1,"degreesPerSecond":90}})", "particles[0].orbit.radius"},
        {R"({"burst":1,"model":"item:0xABCD","orbit":{"axis":[0,1,0],"radius":1,"degreesPerSecond":90,"tilt":3}})", "particles[0].orbit.tilt"},
        {R"({"burst":1,"model":"live"})", "particles[0].model"},
        {R"({"burst":1,"model":"none"})", "particles[0].model"},
        {R"({"burst":1,"model":"item:0x0"})", "particles[0].model"},
        {R"({"burst":1,"model":"item:0x123456789"})", "particles[0].model"},
        {R"({"burst":1,"model":"item:4294967296"})", "particles[0].model"},
        {R"({"burst":1,"model":"prop: Lantern"})", "particles[0].model"},
        {R"({"burst":1,"model":"prop:"})", "particles[0].model"},
        {R"({"burst":1,"model":"prop:a\u0001b"})", "particles[0].model"},
        // GameModelRef's rule (string.Trim, char.IsControl): no Unicode white space at either end, no C1 control anywhere
        {R"({"burst":1,"model":"prop:\u00a0Lantern"})", "particles[0].model"},
        {R"({"burst":1,"model":"prop:Lantern\u3000"})", "particles[0].model"},
        {R"({"burst":1,"model":"prop:Lantern\u2028"})", "particles[0].model"},
        {R"({"burst":1,"model":"prop:a\u0085b"})", "particles[0].model"},
        {R"({"burst":1,"model":"prop:a\u009fb"})", "particles[0].model"},
        {R"({"burst":1,"model":"Prop_Lantern_01"})", "particles[0].model"},
        {R"({"burst":1,"model":7})", "particles[0].model"},
        // a per-play model is not built: no key for it (a data file that names one is refused, not quietly drawn without it)
        {R"({"burst":1,"model":"item:0xABCD","usePlaybackModel":true})", "particles[0].usePlaybackModel"},
        {R"({"burst":1,"usePlaybackModel":true})", "particles[0].usePlaybackModel"},
    };
    for (const auto& [particle, field] : bad) {
        const Cooked c = cook(std::string(R"({"particles":[)") + particle + "]}", known);
        if (!has(c.r.errors, field) || !c.r.blocks.empty()) {
            std::fprintf(stderr, "expected an error at %s for %s; errors:\n", field, particle);
            for (const auto& e : c.r.errors) std::fprintf(stderr, "  %s\n", e.c_str());
        }
        CHECK(has(c.r.errors, field) && c.r.blocks.empty());
    }
    {
        const Cooked c = cook(R"({"gameSpriteModule":true,"particles":[{"burst":1,"model":"item:0xABCD"}]})", known);
        CHECK(has(c.r.errors, "particles[0].model") && c.r.blocks.empty());
    }
    // a prop key with 127 bytes is fine; 128 is not
    {
        const Cooked ok = cook(R"({"particles":[{"burst":1,"model":"prop:)" + std::string(127, 'a') + R"("}]})", known);
        CHECK(ok.r.errors.empty() && ok.r.blocks.size() == 1);
        const Cooked no = cook(R"({"particles":[{"burst":1,"model":"prop:)" + std::string(128, 'a') + R"("}]})", known);
        CHECK(has(no.r.errors, "particles[0].model"));
        // other characters are fine, white space too when it is inside
        const Cooked inside = cook(R"({"particles":[{"burst":1,"model":"prop:a\u00a0b \u00e9\u4e2d\ud83d\ude00"}]})", known);
        CHECK(inside.r.errors.empty() && inside.r.blocks.size() == 1);
    }
    // What the game has no room for is refused: 65 entries, more particles than its 64 MiB hold, in one block or in several
    {
        std::string blocks = R"({"burst":1})";
        for (int i = 1; i < 32; ++i) blocks += R"(,{"burst":1})";
        const Cooked full = cook(R"({"particles":[)" + blocks + "]}", known);
        CHECK(full.r.errors.empty() && full.r.blocks.size() == 1 && full.r.blocks[0].entries == 64 && has(full.r.warnings, "64 particle entries"));
        const Cooked over = cook(R"({"light":{},"particles":[)" + blocks + "]}", known);
        CHECK(has(over.r.errors, "65 particle entries") && over.r.blocks.empty());

        const Cooked most = cook(R"({"particles":[{"burst":1,"maxCount":798914}]})", known);
        CHECK(most.r.errors.empty() && most.r.blocks.size() == 1 && has(most.r.warnings, "maxCount: 798914 is above 4096"));
        CHECK(has(cook(R"({"particles":[{"burst":1,"maxCount":798915}]})", known).r.errors, "maxCount: 798915 is outside 1..798914"));
        const Cooked two = cook(R"({"particles":[{"burst":1,"maxCount":500000},{"burst":1,"maxCount":500000}]})", known);
        CHECK(has(two.r.errors, "takes 73 MiB") && two.r.blocks.empty());

        // Direct build_vfx callers bypassing parse_block must still enforce the 64-entry cap.
        kvb::VfxDef direct;
        direct.name = "direct";
        direct.particles.resize(33);
        for (auto& p : direct.particles) p.burst = 1;
        kvb::BuiltVfx built;
        std::string why;
        CHECK(!kvb::build_vfx(direct, "m", [](const kvb::ParticleDef&) { return guid(1); },
                              [](const kvb::ParticleDef&) { return guid(2); }, &built, &why));
        CHECK(why.find("64") != std::string::npos);
    }
    // A number that is only untried is used as written, and one the shaders cut says so
    {
        const Cooked c = cook(R"({"particles":[{"burst":2000000,"rate":5000,"duration":1,"lifetime":1e30,"size":100}]})", known);
        CHECK(c.r.errors.empty() && c.r.blocks.size() == 1);
        CHECK(u32(c.data, KE_BURST) == 2000000 && near(f32(c.data, KE_RATE), 5000) && near(f32(c.data, KE_BLOCK_SIZE + KS_SIZE_CURVE), 100));
        CHECK(has(c.r.warnings, "burst: 2000000 is above 65535") && has(c.r.warnings, "273 seconds, and it ends at 1048576"));
        CHECK(has(c.r.warnings, "rate: 5000 is more than a block can start") && has(c.r.warnings, "size: larger than 64 m"));
        CHECK(has(c.r.warnings, "lifetime: 1e+30 is outside 0..3600, the range known to work"));
        CHECK(u32(c.vfx, 0x08) == UINT32_MAX && c.r.blocks[0].stop_after == 1e9f);  // the kill time and Kiln's own timer hold it
    }
}

// The mods' files at this start (model_claims.h), and a cooked model judged by its own bytes as model_particle.cpp does it
// (kiln.internal.model_ref's describe: model_ref_core.h read_model).
using Disk = std::map<std::string, std::vector<uint8_t>>;

kvx::mp::Answer looked_at(const kvx::mp::Installed& in, const Disk& disk, const kvb::Guid& g) {
    const auto m = in.models.find(g);
    if (m == in.models.end() || !disk.count(m->second.file)) return {};
    for (const std::string& b : m->second.blobs)
        if (!disk.count(b)) return {};
    const std::vector<uint8_t>& bytes = disk.at(m->second.file);
    KilnModelDescriptor d{};
    d.size = sizeof d;
    d.flags = KILN_MODEL_HAS_MODEL;
    kmr::read_model(bytes.data(), bytes.size(), layout(), &d);
    return kvx::mp::seen(KILN_OK, d, g);
}

// The boot cook's model_of over those files and what earlier starts carried.
kvb::CookOptions at_start(const kvx::mp::Installed& in, const Disk& disk, const kvx::mp::Table& carried = {}, const kvx::mp::Said& said = {}) {
    kvb::CookOptions opt;
    auto queue = std::make_shared<kvx::mp::Queue>();
    opt.model_of = [&in, &disk, carried, said, queue](const std::string& key, kvb::Guid* g, std::string* why) {
        const auto c = carried.find(key);
        const kvx::mp::Answer a = kvx::mp::start_answer(c == carried.end() ? nullptr : &c->second, kvx::mp::said_of(said, key), in.named(key),
                                                        [&](const kvb::Guid& x) { return looked_at(in, disk, x); });
        return kvx::mp::ask_start(*queue, key, a, g, why);
    };
    return opt;
}

const char* const kRock = "11111111-2222-3333-4444-555555555501";
const char* const kBones = "11111111-2222-3333-4444-555555555502";
const char* const kOther = "11111111-2222-3333-4444-555555555503";
const char* const kItem = "11111111-2222-3333-4444-555555555504";
const char* const kGone = "11111111-2222-3333-4444-555555555505";

kvb::Guid parsed(const char* text) {
    kvb::Guid g;
    CHECK(kvb::parse_guid(text, &g));
    return g;
}

// What an effect of one model particle draws: the model's GUID, or nothing for the fallback sprite.
std::optional<kvb::Guid> drawn(const std::string& key, const kvb::CookOptions& opt, const char* warns = nullptr) {
    const Cooked c = cook(R"({"particles":[{"burst":1,"model":")" + key + R"("}]})", opt);
    CHECK(c.r.errors.empty() && c.r.blocks.size() == 1 && c.models.second + c.meshes.second == 1);
    if (warns) CHECK(has(c.r.warnings, warns));
    if (c.models.second != 1) return std::nullopt;
    CHECK(c.r.warnings.empty());
    kvb::Guid g;
    std::memcpy(g.b, &c.vfx[c.models.first + 4], 16);
    return g;
}

void first_start_tests() {
    using namespace kvx::mp;
    const kvb::Guid rock = parsed(kRock), bones = parsed(kBones), other = parsed(kOther), gone = parsed(kGone);
    float mn[3] = {-1, 0, -1}, mx[3] = {1, 1, 1};
    Disk disk;
    disk["m/assets/cooked/rock.bin"] = make({36}, {{0, 1}}, false, mn, mx).b;
    disk["m/assets/cooked/rock.blob"] = {1};
    disk["m/assets/cooked/bones.bin"] = make({36}, {{0, 1}}, true, mn, mx).b;

    // a mod's files as a mod writes them
    const std::string pack = std::string(R"(// a data pack
    {"format":1,"templates":{"add":[
        {"name":"m.rock","base":"item:x","removeComponents":["StaticCollider"],"fields":{"ModelResource.model":")") + kRock + R"("}},
        {"name":"m.bones","fields":{"ModelResource.model":")" + kBones + R"("}},
        {"name":"m.bare","base":"Prop_Lantern_01"},
        {"name":"m.copied","copyComponents":{"ModelResource":"Prop_Lantern_01"},"fields":{"ModelResource.model":")" + kRock + R"("}},
        {"name":"m.gone","fields":{"ModelResource.model":")" + kGone + R"("}},
    ]},"items":{"add":[
        {"guid":")" + kItem + R"(","name":"m.stone","iconModel":")" + kRock + R"("},
    ]}})";
    const std::string shipped = std::string(R"({"entries":[
        {"kind":"resource","guid":")") + kRock + R"(","type":"keen::RenderModel","part":0,"file":"cooked/rock.bin","mode":"new",
         "patch":[{"offset":272,"blob":"cooked/rock.blob"}]},
        {"kind":"resource","guid":")" + kBones + R"(","type":"0x177394C7","file":"cooked/bones.bin"},
        {"kind":"resource","guid":")" + kOther + R"(","type":"keen::RenderModel","file":"../cooked/rock.bin"},
        {"kind":"texture","guid":")" + kGone + R"(","file":"cooked/rock.bin"}
    ]})";
    const auto all = [](const std::string&) { return true; };
    Installed in;
    in.pack(kvb::parse_relaxed(pack));
    in.manifest("m/assets", kvb::parse_relaxed(shipped), all);
    CHECK(in.models.size() == 2 && in.models.at(rock).file == "m/assets/cooked/rock.bin" && in.models.at(rock).blobs.size() == 1);

    // the first start, nothing carried: the mod's own model draws; one with bones is refused; a template without a model of its
    // own, or whose model no mod ships, waits for a world
    CHECK(drawn("prop:m.rock", at_start(in, disk)) == rock);
    CHECK(!drawn("prop:m.bones", at_start(in, disk), "a skinned model"));
    CHECK(!drawn("prop:m.bare", at_start(in, disk), "next start"));
    CHECK(!drawn("prop:m.copied", at_start(in, disk), "next start"));
    CHECK(!drawn("prop:m.gone", at_start(in, disk), "next start"));
    CHECK(!drawn("prop:M.Rock", at_start(in, disk), "next start"));  // a template is found by its exact name
    CHECK(!drawn("prop:Prop_Lantern_01", at_start(in, disk), "next start"));
    {
        char item[32];
        uint32_t id = 0x811c9dc5u;
        for (uint8_t b : parsed(kItem).b) id = (id ^ b) * 0x01000193u;
        std::snprintf(item, sizeof item, "item:0x%08x", id);
        CHECK(drawn(item, at_start(in, disk)) == rock);
        Installed bundle;  // "model": "item:..." copies that item's icon over the add's own: not known from the files
        bundle.pack(kvb::parse_relaxed(std::string(R"({"items":{"add":[{"guid":")") + kItem + R"(","model":"item:x","iconModel":")" + kRock + R"("}]}})"));
        CHECK(!bundle.named(item));
        Installed refs;  // "refs" is applied over both
        refs.pack(kvb::parse_relaxed(std::string(R"({"items":{"add":[{"guid":")") + kItem + R"(","model":"item:x","iconModel":")" + kRock +
                                     R"(","refs":{"iconModel":")" + kBones + R"("}}]}})"));
        CHECK(refs.named(item) == bones);
    }
    // a file kiln.assets would not load (a missing blob), or a path the module may not read
    {
        Disk torn = disk;
        torn.erase("m/assets/cooked/rock.blob");
        CHECK(!drawn("prop:m.rock", at_start(in, torn), "next start"));
        Installed refused;
        refused.pack(kvb::parse_relaxed(pack));
        refused.manifest("m/assets", kvb::parse_relaxed(shipped), [](const std::string&) { return false; });
        CHECK(refused.models.empty() && !drawn("prop:m.rock", at_start(refused, disk), "next start"));
    }
    // two mods answer one key differently: neither is taken
    for (const char* name : {"m.rock", "M.ROCK"}) {
        Installed two;
        two.pack(kvb::parse_relaxed(pack));
        two.pack(kvb::parse_relaxed(std::string(R"({"templates":{"add":[{"name":")") + name + R"(","fields":{"ModelResource.model":")" + kBones + R"("}}]}})"));
        two.manifest("m/assets", kvb::parse_relaxed(shipped), all);
        CHECK(!two.named("prop:m.rock") && !drawn("prop:m.rock", at_start(two, disk), "next start"));
    }
    // a prop block's template and the model the cook makes of its glTF
    {
        Installed blocks;
        blocks.blocks("m", kvb::parse_relaxed(R"({"format":1,"props":{"lamp":{"visual":{"model":"models\\lamp.GLB"}},
            "game":{"visual":{"model":"11111111-2222-3333-4444-555555555501"}},"none":{}}})"));
        CHECK(blocks.named("prop:m.lamp.prop") == kvb::block_id("m", "model", "models/lamp"));
        CHECK(blocks.named("prop:m.game.prop") == rock && !blocks.named("prop:m.none.prop"));
    }

    // carried from earlier starts. A model a world learned wins while the files name what they named then, a game's model
    // (nothing of it to look at) included.
    CHECK(drawn("prop:m.rock", at_start(in, disk, {{"prop:m.rock", {true, other, ""}}}, {{"prop:m.rock", rock}})) == other);
    CHECK(drawn("prop:Prop_Lantern_01", at_start(in, disk, {{"prop:Prop_Lantern_01", {true, other, ""}}})) == other);
    CHECK(!drawn("prop:m.rock", at_start(in, disk, {{"prop:m.rock", {false, {}, "a world's reason"}}}, {{"prop:m.rock", rock}}), "a world's reason"));
    // the mod's update gave the template another model: never the old one
    CHECK(drawn("prop:m.rock", at_start(in, disk, {{"prop:m.rock", {true, gone, ""}}}, {{"prop:m.rock", gone}})) == rock);
    CHECK(drawn("prop:m.rock", at_start(in, disk, {{"prop:m.rock", {false, {}, "an old reason"}}}, {{"prop:m.rock", gone}})) == rock);
    CHECK(!drawn("prop:m.bare", at_start(in, disk, {{"prop:m.bare", {true, gone, ""}}}, {{"prop:m.bare", gone}}), "next start"));
    // a table of an earlier Kiln ("named" not there): the files' model
    CHECK(drawn("prop:m.rock", at_start(in, disk, {{"prop:m.rock", {true, gone, ""}}})) == rock);
    CHECK(drawn("prop:m.rock", at_start(in, disk, {{"prop:m.rock", {true, rock, ""}}})) == rock);
    // the same GUID, but the update's model has bones now
    CHECK(!drawn("prop:m.bones", at_start(in, disk, {{"prop:m.bones", {true, bones, ""}}}, {{"prop:m.bones", bones}}), "a skinned model"));
}
#endif
}  // namespace

int main() {
    table();
    queue();
#ifdef MODEL_COOK_TEST
    cook_tests();
    first_start_tests();
#endif
    std::printf("model particles: %u checks passed\n", g_checks);
    return 0;
}
