// SPDX-License-Identifier: MIT
// kiln.markers' logical store with a fake world clock (the test starts and stops worlds and runs each client step's
// dispatch itself): chapter 04 §6 M01 (local lifecycle), M02 (limits and ownership), M14 logical half (no visibility
// before the admission slice), plus the publisher rules, the error rule, world stop and the subscription rules.
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstring>
#include <functional>
#include <future>
#include <string>
#include <thread>
#include <vector>

#include "check.h"
#include <memory>
#include "store.h"
#include "text.h"

using namespace kmk;

namespace {

// "%08d" of a small counter into the first eight bytes of a 128-byte label (the rest stays 'x')
void stamp(std::string& text, int n) {
    char d[16];
    std::snprintf(d, sizeof d, "%08d", n % 100000000);
    std::memcpy(text.data(), d, 8);
}

struct Seen {
    uint32_t kind, cause, affected, audience;
    uint64_t sequence, publisher_generation, world_epoch;
    std::string owner, key;
    uint32_t recipient = 0;
};

struct Spec {
    KilnMarkerSpec s{};
    std::string key, text;
    explicit Spec(std::string k, std::string t = "Raid entrance", uint32_t surfaces = KILN_MARKER_COMPASS | KILN_MARKER_WORLD)
        : key(std::move(k)), text(std::move(t)) {
        s.size = sizeof s;
        s.surfaces = surfaces;
        s.position = {3670, 820, 1500};
        s.rgba = 0xffffffffu;
        sync();
    }
    void sync() {
        s.key = KilnStr{key.data(), key.size()};
        s.text = KilnStr{text.data(), text.size()};
    }
    const KilnMarkerSpec* operator&() {
        sync();
        return &s;
    }
};

struct H {
    Arena arena;
    Switches sw;
    Store store{arena, sw};
    Subscribers subs;
    std::vector<Seen> seen;
    KilnHandle handle = 0;
    std::function<void(const KilnMarkerChange&)> also;  // a callback's extra work (reentrancy)

    explicit H(bool world = true, std::chrono::milliseconds patience = std::chrono::milliseconds(100)) : subs(nullptr, patience) {
        sw.local = true;
        sw.compass = true;
        sw.world = true;
        if (world) store.world_started(KILN_WORLD_CLIENT);
        CHECK_EQ(subs.subscribe(900, &H::on_change, nullptr, nullptr, this, &handle), KILN_OK);
    }
    static void KILN_CALL on_change(const KilnMarkerChange* c, void* user) {
        H* h = static_cast<H*>(user);
        h->seen.push_back({c->kind, c->cause, c->affected, c->audience, c->sequence, c->publisher_generation, c->world_epoch, c->owner, c->key,
                           c->recipient});
        if (h->also) h->also(*c);
    }
    void post() {
        subs.dispatch([this] { return store.take(kRoleClient); });
    }
    KilnResult set(KilnOwner o, Spec& sp, KilnMarkerResult* r) { return store.set_local(o, &sp, r); }
    KilnMarkerResult set(KilnOwner o, Spec& sp) {
        KilnMarkerResult r{};
        r.size = sizeof r;
        CHECK_EQ(store.set_local(o, &sp, &r), KILN_OK);
        return r;
    }
    KilnMarkerResult remove(KilnOwner o, const std::string& key) {
        KilnMarkerResult r{};
        r.size = sizeof r;
        CHECK_EQ(store.remove_local(o, KilnStr{key.data(), key.size()}, &r), KILN_OK);
        return r;
    }
    KilnMarkerResult clear(KilnOwner o) {
        KilnMarkerResult r{};
        r.size = sizeof r;
        CHECK_EQ(store.clear_local(o, &r), KILN_OK);
        return r;
    }
    KilnResult bind(KilnOwner o, const std::string& ns) { return store.bind(o, KilnStr{ns.data(), ns.size()}); }
    size_t count(uint32_t kind) const {
        size_t n = 0;
        for (const Seen& s : seen) n += s.kind == kind;
        return n;
    }
};

bool reason_starts(const KilnMarkerResult& r, const char* prefix) { return std::strncmp(r.reason, prefix, std::strlen(prefix)) == 0; }

// ---- M01 ----------------------------------------------------------------------------------------------------------------

void m01_local_lifecycle() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "boss_mod"), KILN_OK);
    Spec a("gate"), b("gate", "Raid entrance (open)");
    KilnMarkerResult r = h.set(1, a);
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(r.committed, 1u);
    CHECK_EQ(r.affected, 1u);
    h.post();
    r = h.set(1, a);  // the same value again: accepted, nothing changed, no event
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(r.committed, 1u);
    CHECK_EQ(r.affected, 0u);
    h.post();
    r = h.set(1, b);
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(r.affected, 1u);
    h.post();
    r = h.remove(1, "gate");
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(r.affected, 1u);
    h.post();
    r = h.remove(1, "gate");
    CHECK_EQ(r.status, KILN_MARKER_NOT_FOUND);
    CHECK_EQ(r.committed, 0u);
    CHECK(reason_starts(r, "NotFound"));
    h.post();
    r = h.clear(1);  // empty scope: idempotent, no event
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(r.affected, 0u);
    h.post();
    CHECK_EQ(h.seen.size(), 3u);
    CHECK_EQ(h.count(KILN_MARKER_ADDED), 1u);
    CHECK_EQ(h.count(KILN_MARKER_UPDATED), 1u);
    CHECK_EQ(h.count(KILN_MARKER_REMOVED), 1u);
    if (h.seen.size() == 3) {
        CHECK_EQ(h.seen[0].kind, KILN_MARKER_ADDED);
        CHECK_EQ(h.seen[1].kind, KILN_MARKER_UPDATED);
        CHECK_EQ(h.seen[2].kind, KILN_MARKER_REMOVED);
        CHECK(h.seen[0].owner == "boss_mod" && h.seen[0].key == "gate");
        CHECK(h.seen[0].sequence < h.seen[1].sequence && h.seen[1].sequence < h.seen[2].sequence);
        CHECK_EQ(h.seen[0].audience, KILN_MARKER_LOCAL);
        CHECK_EQ(h.seen[0].cause, KILN_MARKER_API);
        uint64_t epoch = 0;
        h.store.world_epoch(KILN_WORLD_CLIENT, &epoch);
        CHECK(epoch != 0 && h.seen[0].world_epoch == epoch);
        CHECK(h.seen[0].publisher_generation != 0);
    }
    CHECK_EQ(h.store.local_count(), 0u);
    kmk_test::end("M01 local lifecycle");
}

// ---- M02 ----------------------------------------------------------------------------------------------------------------

void m02_limits_and_ownership() {
    kmk_test::begin();
    H h;
    const std::string ns[5] = {"ns.a", "ns.b", "ns.c", "ns.d", "ns.e"};
    for (int i = 0; i < 5; ++i) CHECK_EQ(h.bind(10 + i, ns[i]), KILN_OK);
    // no Kiln limit on local markers per namespace (128 until 0.2.0-dev.32.24): 300 in one (a dispatch every 50: at
    // most 64 changes of one publisher wait for one)
    for (int k = 0; k < 300; ++k) {
        Spec s("k" + std::to_string(k), "same label");
        CHECK_EQ(h.set(10, s).status, KILN_MARKER_ACCEPTED);
        if (k % 50 == 49) h.post();
    }
    h.post();
    CHECK_EQ(h.store.local_count(), 300u);
    // an update of an existing key goes through
    Spec upd("k5", "other label");
    CHECK_EQ(h.set(10, upd).status, KILN_MARKER_ACCEPTED);
    h.post();
    // nor in all (512 until 0.2.0-dev.32.24, 1024 with received ones): 300 + 4 x 200 = 1100
    for (int i = 1; i < 5; ++i)
        for (int k = 0; k < 200; ++k) {
            Spec s("k" + std::to_string(k), "same label");
            CHECK_EQ(h.set(10 + i, s).status, KILN_MARKER_ACCEPTED);
            if (k % 50 == 49) h.post();
        }
    h.post();
    CHECK_EQ(h.store.local_count(), 1100u);
    Spec fifth("k200", "same label");
    KilnMarkerResult r = h.set(14, fifth);
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(r.committed, 1u);
    h.post();
    CHECK_EQ(h.store.local_count(), 1101u);
    // two publishers, the same key: separate records
    Spec mine("k0", "a"), theirs("k0", "b");
    CHECK_EQ(h.set(10, mine).affected, 1u);
    CHECK_EQ(h.set(11, theirs).affected, 1u);
    h.post();
    CHECK_EQ(h.set(10, mine).affected, 0u);  // 10's record is still "a": the other owner did not overwrite it
    // removing one record removes only it; nothing is ever evicted
    CHECK_EQ(h.remove(12, "k7").status, KILN_MARKER_ACCEPTED);
    h.post();
    CHECK_EQ(h.store.local_count(), 1100u);
    Spec again("k8", "same label");
    CHECK_EQ(h.set(12, again).affected, 0u);  // its neighbour is still there, unchanged
    // interned text: the same label again costs nothing; removal gives nothing back
    const uint64_t before = h.store.text_charged("ns.a");
    CHECK(before == std::strlen("same label") + std::strlen("other label") + std::strlen("a"));
    CHECK_EQ(h.remove(10, "k1").status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(h.store.text_charged("ns.a"), before);
    h.post();
    kmk_test::end("M02 limits and ownership");
}

// The text budget of one namespace: 256 KiB of new text, then FULL before the record changes.
void text_budget() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "chatty"), KILN_OK);
    std::string text(128, 'x');
    int accepted = 0;
    KilnMarkerResult last{};
    for (int i = 0; i < 3000; ++i) {
        stamp(text, i);
        Spec s("k", text);
        last = h.set(1, s);
        if (last.status != KILN_MARKER_ACCEPTED) break;
        ++accepted;
        h.post();
    }
    CHECK_EQ(accepted, static_cast<int>(Arena::kNamespaceBytes / 128));
    CHECK_EQ(last.status, KILN_MARKER_FULL);
    CHECK(std::strstr(last.reason, "256 KiB") != nullptr);
    // the record is still the last accepted text (no partial change), and a known label still works
    stamp(text, accepted - 1);
    Spec same("k", text);
    CHECK_EQ(h.set(1, same).affected, 0u);
    Spec old("k", std::string("00000000") + std::string(120, 'x'));
    CHECK_EQ(h.set(1, old).status, KILN_MARKER_ACCEPTED);
    // releasing and binding the namespace again does not reset its count
    CHECK_EQ(h.store.release(1), KILN_OK);
    CHECK_EQ(h.bind(2, "chatty"), KILN_OK);
    stamp(text, 99999);
    Spec fresh("k", text);
    CHECK_EQ(h.set(2, fresh).status, KILN_MARKER_FULL);
    h.post();
    kmk_test::end("text budget per namespace (256 KiB, kept after release)");
}

// ---- M14, the logical half ----------------------------------------------------------------------------------------------

void m14_logical() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "m14"), KILN_OK);
    Spec a("brief");
    CHECK_EQ(h.set(1, a).status, KILN_MARKER_ACCEPTED);
    CHECK_EQ(h.remove(1, "brief").status, KILN_MARKER_ACCEPTED);
    h.post();  // both, in order, in the first dispatch
    CHECK_EQ(h.seen.size(), 2u);
    if (h.seen.size() == 2) {
        CHECK_EQ(h.seen[0].kind, KILN_MARKER_ADDED);
        CHECK_EQ(h.seen[1].kind, KILN_MARKER_REMOVED);
    }
    // a clear of several records: one CLEARED with their count
    for (int k = 0; k < 5; ++k) {
        Spec s("c" + std::to_string(k));
        h.set(1, s);
    }
    h.post();
    h.seen.clear();
    KilnMarkerResult r = h.clear(1);
    CHECK_EQ(r.affected, 5u);
    h.post();
    CHECK_EQ(h.seen.size(), 1u);
    if (!h.seen.empty()) {
        CHECK_EQ(h.seen[0].kind, KILN_MARKER_CLEARED);
        CHECK_EQ(h.seen[0].affected, 5u);
        CHECK(h.seen[0].key.empty());
    }
    // a callback that writes: no deadlock, and its change arrives in the next dispatch, not this one
    h.seen.clear();
    int writes = 0;
    h.also = [&](const KilnMarkerChange& c) {
        if (c.kind != KILN_MARKER_ADDED || std::strcmp(c.key, "first") != 0) return;
        Spec s("second");
        KilnMarkerResult rr{};
        rr.size = sizeof rr;
        h.store.set_local(1, &s, &rr);
        writes += rr.status == KILN_MARKER_ACCEPTED;
    };
    Spec first("first");
    h.set(1, first);
    h.post();
    CHECK_EQ(writes, 1);
    CHECK_EQ(h.seen.size(), 1u);  // "second" waits for the next dispatch
    h.post();
    CHECK_EQ(h.seen.size(), 2u);
    if (h.seen.size() == 2) CHECK(h.seen[1].key == "second");
    h.also = nullptr;
    kmk_test::end("M14 logical half (set+remove before a step, one clear summary, writes from a callback)");
}

// ---- the queue limits ---------------------------------------------------------------------------------------------------

void pending_limits() {
    kmk_test::begin();
    H h;
    for (int i = 0; i < 6; ++i) CHECK_EQ(h.bind(20 + i, "pub" + std::to_string(i)), KILN_OK);
    for (int k = 0; k < 64; ++k) {
        Spec s("p" + std::to_string(k));
        CHECK_EQ(h.set(20, s).status, KILN_MARKER_ACCEPTED);
    }
    Spec next("p64");
    KilnMarkerResult r = h.set(20, next);
    CHECK_EQ(r.status, KILN_MARKER_FULL);
    CHECK(std::strstr(r.reason, "next client step") != nullptr);
    CHECK_EQ(h.remove(20, "p0").status, KILN_MARKER_FULL);  // a removal waits for a slot too
    CHECK_EQ(h.clear(20).status, KILN_MARKER_FULL);
    h.post();
    CHECK_EQ(h.store.pending(kRoleClient), 0u);
    CHECK_EQ(h.set(20, next).status, KILN_MARKER_ACCEPTED);  // slots back after the dispatch
    h.post();
    // 256 for all publishers together
    int ok = 0;
    for (int i = 0; i < 5; ++i)
        for (int k = 0; k < 60; ++k) {
            Spec s("q" + std::to_string(k));
            ok += h.set(21 + (i % 4), s).status == KILN_MARKER_ACCEPTED && i < 4;
        }
    CHECK_EQ(h.store.pending(kRoleClient), 240u);  // 4 x 60; the fifth round was updates of the same keys: identical
    for (int k = 0; k < 16; ++k) {
        Spec s("r" + std::to_string(k));
        CHECK_EQ(h.set(25, s).status, KILN_MARKER_ACCEPTED);
    }
    CHECK_EQ(h.store.pending(kRoleClient), 256u);
    Spec more("r16");
    r = h.set(25, more);  // pub5 has 16 waiting, under its own 64: the process's 256 refuse it
    CHECK_EQ(r.status, KILN_MARKER_FULL);
    CHECK(std::strstr(r.reason, "256 marker changes") != nullptr);
    h.post();
    CHECK_EQ(h.store.pending(kRoleClient), 0u);
    (void)ok;
    kmk_test::end("pending changes: 64 per publisher, 256 in all, freed by the dispatch");
}

// ---- world lifecycle ----------------------------------------------------------------------------------------------------

void world_stop_and_epochs() {
    kmk_test::begin();
    H h(false);
    CHECK_EQ(h.bind(1, "one"), KILN_OK);
    CHECK_EQ(h.bind(2, "two"), KILN_OK);
    CHECK_EQ(h.bind(3, "three"), KILN_OK);
    uint64_t e = 7;
    CHECK_EQ(h.store.world_epoch(KILN_WORLD_CLIENT, &e), KILN_OK);
    CHECK_EQ(e, 0u);
    Spec s("x");
    KilnMarkerResult r = h.set(1, s);  // no client world: refused, nothing deferred
    CHECK_EQ(r.status, KILN_MARKER_NOT_READY);
    CHECK_EQ(r.committed, 0u);
    CHECK_EQ(h.remove(1, "x").status, KILN_MARKER_NOT_READY);
    CHECK_EQ(h.clear(1).status, KILN_MARKER_NOT_READY);
    h.store.world_started(KILN_WORLD_CLIENT);
    uint64_t first = 0;
    h.store.world_epoch(KILN_WORLD_CLIENT, &first);
    CHECK(first != 0);
    h.store.world_started(KILN_WORLD_SERVER);
    uint64_t server = 0;
    h.store.world_epoch(KILN_WORLD_SERVER, &server);
    CHECK(server != 0 && server != first);
    CHECK_EQ(h.store.world_epoch(KILN_WORLD_PREDICTION, &e), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.store.world_epoch(3, &e), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.store.world_epoch(KILN_WORLD_CLIENT, nullptr), KILN_ERR_INVALID_ARGUMENT);
    Spec a("a"), b("b"), c("c");
    h.set(1, a);
    h.set(1, b);
    h.set(2, c);
    h.post();
    h.seen.clear();
    h.store.world_stopping(KILN_WORLD_CLIENT);
    h.post();  // the glue delivers on the stopping thread before the stop returns
    CHECK_EQ(h.seen.size(), 2u);  // one CLEARED per nonempty scope; "three" had nothing
    for (const Seen& x : h.seen) {
        CHECK_EQ(x.kind, KILN_MARKER_CLEARED);
        CHECK_EQ(x.cause, KILN_MARKER_WORLD_STOPPED);
        CHECK_EQ(x.world_epoch, first);
    }
    if (h.seen.size() == 2) CHECK(h.seen[0].affected + h.seen[1].affected == 3);
    CHECK_EQ(h.store.local_count(), 0u);
    h.store.world_epoch(KILN_WORLD_CLIENT, &e);
    CHECK_EQ(e, 0u);
    CHECK_EQ(h.set(1, a).status, KILN_MARKER_NOT_READY);
    // a new world: a new epoch, never an old one; the store starts empty (session only)
    h.store.world_started(KILN_WORLD_CLIENT);
    uint64_t second = 0;
    h.store.world_epoch(KILN_WORLD_CLIENT, &second);
    CHECK(second > server);
    CHECK_EQ(h.set(1, a).affected, 1u);
    // a start without a stop ends the old world's records too
    h.post();
    h.seen.clear();
    h.store.world_started(KILN_WORLD_CLIENT);
    h.post();
    CHECK_EQ(h.seen.size(), 1u);
    if (!h.seen.empty()) CHECK_EQ(h.seen[0].cause, KILN_MARKER_WORLD_STOPPED);
    kmk_test::end("world stop: one CLEARED per scope, then nothing until a new epoch");
}

// ---- publishers ---------------------------------------------------------------------------------------------------------

void publishers() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(0, "x"), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.bind(1, ""), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.bind(1, "has space"), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.bind(1, std::string(65, 'a')), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.bind(1, std::string(64, 'a')), KILN_OK);
    CHECK_EQ(h.bind(1, std::string(64, 'a')), KILN_OK);  // again, same namespace
    CHECK_EQ(h.bind(1, "other"), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.bind(2, "Mod.Name:v2-x_y"), KILN_OK);
    CHECK_EQ(h.bind(3, "Mod.Name:v2-x_y"), KILN_ERR_INVALID_ARGUMENT);  // a live binding holds it
    Spec s("k");
    KilnMarkerResult r{};
    r.size = sizeof r;
    CHECK_EQ(h.store.set_local(4, &s, &r), KILN_ERR_INVALID_ARGUMENT);  // never bound
    CHECK(std::strstr(r.reason, "not bound") != nullptr);
    CHECK_EQ(h.set(2, s).status, KILN_MARKER_ACCEPTED);
    h.post();
    const uint64_t gen = h.seen.back().publisher_generation;
    h.seen.clear();
    CHECK_EQ(h.store.release(2), KILN_OK);
    CHECK_EQ(h.store.release(2), KILN_OK);  // nothing left: still fine
    CHECK_EQ(h.store.release(0), KILN_ERR_INVALID_ARGUMENT);
    h.post();
    CHECK_EQ(h.seen.size(), 1u);
    if (!h.seen.empty()) {
        CHECK_EQ(h.seen[0].kind, KILN_MARKER_CLEARED);
        CHECK_EQ(h.seen[0].cause, KILN_MARKER_OWNER_RETIRED);
        CHECK_EQ(h.seen[0].affected, 1u);
    }
    CHECK_EQ(h.store.local_count(), 0u);
    CHECK_EQ(h.bind(3, "Mod.Name:v2-x_y"), KILN_OK);  // free again; a new generation
    CHECK_EQ(h.set(3, s).status, KILN_MARKER_ACCEPTED);
    h.post();
    CHECK(h.seen.back().publisher_generation > gen);
    // the ledger: 64 distinct namespaces in the process, a released one keeps its place
    H l;
    int ok = 0;
    for (int i = 0; i < 64; ++i) ok += l.bind(100 + i, "led" + std::to_string(i)) == KILN_OK;
    CHECK_EQ(ok, 64);
    CHECK_EQ(l.bind(300, "led64"), KILN_ERR_BUFFER_TOO_SMALL);
    CHECK_EQ(l.store.release(100), KILN_OK);
    CHECK_EQ(l.bind(300, "led64"), KILN_ERR_BUFFER_TOO_SMALL);  // the released namespace still counts
    CHECK_EQ(l.bind(300, "led0"), KILN_OK);                     // but it can be bound again
    kmk_test::end("publishers: namespaces, live bindings, generations, the 64-namespace ledger");
}

// ---- the error rule -----------------------------------------------------------------------------------------------------

KilnResult try_set(H& h, Spec& s, KilnMarkerResult* r) {
    std::memset(r, 0, sizeof *r);
    r->size = sizeof *r;
    return h.store.set_local(1, &s, r);
}

void validation() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "v"), KILN_OK);
    KilnMarkerResult r{};
    auto bad = [&](Spec& s, const char* needle) {
        const KilnResult rc = try_set(h, s, &r);
        CHECK_EQ(rc, KILN_ERR_INVALID_ARGUMENT);
        if (needle && !std::strstr(r.reason, needle)) {
            std::printf("  reason was: %s (wanted %s)\n", r.reason, needle);
            CHECK(false);
        }
    };
    { Spec s("k"); s.s.surfaces = 0; bad(s, "surfaces"); }
    { Spec s("k"); s.s.surfaces = 8; bad(s, "surfaces"); }
    { Spec s("bad key"); bad(s, "key"); }
    { Spec s(""); bad(s, "key"); }
    { Spec s(std::string(65, 'k')); bad(s, "key"); }
    { Spec s("k"); s.s.position.x = 12000.5; bad(s, "outside"); }
    { Spec s("k"); s.s.position.y = 5000.5; bad(s, "outside"); }
    { Spec s("k"); s.s.position.z = -1000.5; bad(s, "outside"); }
    { Spec s("k"); s.s.position.x = std::nan(""); bad(s, "finite"); }
    { Spec s("k"); s.s.height = 128.5f; bad(s, "height"); }
    { Spec s("k"); s.s.max_distance = -1; bad(s, "max_distance"); }
    { Spec s("k"); s.s.max_distance = 100000.5f; bad(s, "max_distance"); }
    { Spec s("k"); s.s.priority = 32768; bad(s, "priority"); }
    { Spec s("k"); s.s.priority = -32769; bad(s, "priority"); }
    { Spec s("k"); s.s.map_label_mode = 2; bad(s, "map_label_mode"); }
    { Spec s("k"); s.s.map_label_mode = 1; bad(s, "MAP"); }
    { Spec s("k", std::string(129, 'a')); bad(s, "128"); }
    { Spec s("k", "line\nbreak"); bad(s, "control"); }
    { Spec s("k", std::string("c1 \xc2\x85 next line")); bad(s, "control"); }
    { Spec s("k", std::string("\xc3\x28")); bad(s, "UTF-8"); }
    { Spec s("k", std::string("\xe0\x80\xaf")); bad(s, "overlong"); }
    { Spec s("k", std::string("\xed\xa0\x80")); bad(s, "code point"); }
    { Spec s("k", std::string("\xe2\x82")); bad(s, "cut"); }
    { Spec s("k"); s.s.icon_type = 5; bad(s, "icon_type must be 0"); }
    { Spec s("k"); s.s.size = offsetof(KilnMarkerSpec, text_style) - 8; bad(s, "size"); }
    // limits that are allowed
    { Spec s("k", std::string(128, 'a')); s.s.position = {12000, 5000, -1000}; s.s.height = -128; s.s.max_distance = 100000;
      s.s.priority = -32768; CHECK_EQ(try_set(h, s, &r), KILN_OK); CHECK_EQ(r.status, KILN_MARKER_ACCEPTED); }
    { Spec s("k2", "Zoë — 東京 🙂"); CHECK_EQ(try_set(h, s, &r), KILN_OK); CHECK_EQ(r.status, KILN_MARKER_ACCEPTED); }
    { Spec s("k3", ""); CHECK_EQ(try_set(h, s, &r), KILN_OK); CHECK_EQ(r.status, KILN_MARKER_ACCEPTED); }
    // the result itself
    { Spec s("k"); KilnMarkerResult small{}; small.size = sizeof small - 4; CHECK_EQ(h.store.set_local(1, &s, &small), KILN_ERR_INVALID_ARGUMENT);
      CHECK_EQ(h.store.set_local(1, &s, nullptr), KILN_ERR_INVALID_ARGUMENT); CHECK_EQ(h.store.set_local(1, nullptr, &r), KILN_ERR_INVALID_ARGUMENT); }
    // a larger caller struct is accepted
    { Spec s("k4"); s.s.size = sizeof(KilnMarkerSpec) + 16; CHECK_EQ(try_set(h, s, &r), KILN_OK); }
    h.post();
    kmk_test::end("schema: every bound and grammar of chapter 04 §4.5 is an invalid argument");
}

IconAnswer catalog_stub(uint32_t id, void* ctx) {
    const int state = *static_cast<int*>(ctx);
    if (state == 0) return IconAnswer::NotReady;
    if (id == 0xffe5e444u) return IconAnswer::Ok;
    if (id == 0x1095684eu) return IconAnswer::NotForMap;
    return IconAnswer::Unknown;
}

void capabilities_and_icons() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "caps"), KILN_OK);
    KilnMarkerResult r{};
    Spec map("m", "well", KILN_MARKER_MAP);
    map.s.icon_type = 0xffe5e444u;
    // the map row is off: unavailable, naming it
    CHECK_EQ(try_set(h, map, &r), KILN_ERR_UNAVAILABLE);
    CHECK(std::strcmp(r.reason, "markers.map") == 0);
    h.sw.map = true;
    int catalog = 0;
    h.store.set_icon_check(&catalog_stub, &catalog);
    CHECK_EQ(try_set(h, map, &r), KILN_OK);
    CHECK_EQ(r.status, KILN_MARKER_CATALOG_NOT_READY);
    CHECK_EQ(r.committed, 0u);
    catalog = 1;
    CHECK_EQ(try_set(h, map, &r), KILN_OK);
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    Spec unknown("u", "x", KILN_MARKER_MAP);
    unknown.s.icon_type = 0x12345678u;
    CHECK_EQ(try_set(h, unknown, &r), KILN_ERR_INVALID_ARGUMENT);
    Spec travel("t", "x", KILN_MARKER_MAP);
    travel.s.icon_type = 0x1095684eu;
    CHECK_EQ(try_set(h, travel, &r), KILN_ERR_INVALID_ARGUMENT);
    CHECK(std::strstr(r.reason, "fast-travel") != nullptr);
    Spec nomapicon("n", "x", KILN_MARKER_MAP);
    CHECK_EQ(try_set(h, nomapicon, &r), KILN_ERR_INVALID_ARGUMENT);
    // compass and world rows; the native tooltip; anchors
    Spec both("b");
    h.sw.compass = false;
    CHECK_EQ(try_set(h, both, &r), KILN_ERR_UNAVAILABLE);
    CHECK(std::strcmp(r.reason, "markers.compass") == 0);
    h.sw.compass = true;
    h.sw.world = false;
    CHECK_EQ(try_set(h, both, &r), KILN_ERR_UNAVAILABLE);
    CHECK(std::strcmp(r.reason, "markers.world") == 0);
    h.sw.world = true;
    Spec tip("tip", "x", KILN_MARKER_MAP);
    tip.s.icon_type = 0xffe5e444u;
    tip.s.map_label_mode = KILN_MARKER_LABEL_NATIVE_TOOLTIP;
    CHECK_EQ(try_set(h, tip, &r), KILN_ERR_UNAVAILABLE);
    CHECK(std::strcmp(r.reason, "markers.map_text") == 0);
    Spec follow("f");
    follow.s.follow = 42;
    CHECK_EQ(try_set(h, follow, &r), KILN_ERR_UNAVAILABLE);
    CHECK(std::strcmp(r.reason, "markers.anchors.client") == 0);
    h.sw.local = false;
    CHECK_EQ(try_set(h, both, &r), KILN_ERR_UNAVAILABLE);
    CHECK(std::strcmp(r.reason, "markers.local") == 0);
    KilnMarkerResult rr{};
    rr.size = sizeof rr;
    CHECK_EQ(h.store.remove_local(1, KilnStr{"m", 1}, &rr), KILN_ERR_UNAVAILABLE);
    CHECK_EQ(h.store.clear_local(1, &rr), KILN_ERR_UNAVAILABLE);
    h.sw.local = true;
    // a refused request changed nothing: one record ("m")
    CHECK_EQ(h.store.local_count(), 1u);
    h.post();
    CHECK_EQ(h.seen.size(), 1u);
    kmk_test::end("capabilities name the missing row; icons by the catalog's answer (M13 store half)");
}

// ---- subscriptions ------------------------------------------------------------------------------------------------------

// issue 160: with markers.map_text on (surfaces.cpp: markers.map on and markers.map_tooltip_text resolved) a NativeTooltip
// map marker is stored with its label mode and its text in the arena, which the surfaces write into its map entry; off
// again, a new one is refused naming the row and the stored one stays as it is.
void native_tooltip_when_on() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "wp4"), KILN_OK);
    h.sw.map = true;
    int catalog = 1;
    h.store.set_icon_check(&catalog_stub, &catalog);
    h.sw.map_text = true;
    std::string text = "Golden chest 1";
    Spec tip("wp4.icon_chest", text, KILN_MARKER_MAP);
    tip.s.icon_type = 0xffe5e444u;
    tip.s.map_label_mode = KILN_MARKER_LABEL_NATIVE_TOOLTIP;
    KilnMarkerResult r{};
    CHECK_EQ(try_set(h, tip, &r), KILN_OK);
    CHECK(r.status == KILN_MARKER_ACCEPTED && r.affected == 1);
    std::vector<ClientRow> rows;
    h.store.snapshot_client(&rows);
    CHECK_EQ(rows.size(), size_t{1});
    if (!rows.empty()) {
        CHECK_EQ(rows[0].rec.label_mode, static_cast<uint32_t>(KILN_MARKER_LABEL_NATIVE_TOOLTIP));
        CHECK(rows[0].rec.text == text);
        CHECK(rows[0].rec.text.data() != tip.text.data());  // the arena's copy, not the caller's bytes
        const char* kept = rows[0].rec.text.data();
        tip.text.assign(tip.text.size(), 'x');  // the caller's buffer changes; the stored text does not
        h.store.snapshot_client(&rows);
        CHECK(rows[0].rec.text == text && rows[0].rec.text.data() == kept);
    }
    // the switch off again: a new NativeTooltip marker is refused naming the row, None still goes
    h.sw.map_text = false;
    Spec tip2("wp4.other", "Golden chest 2", KILN_MARKER_MAP);
    tip2.s.icon_type = 0xffe5e444u;
    tip2.s.map_label_mode = KILN_MARKER_LABEL_NATIVE_TOOLTIP;
    CHECK_EQ(try_set(h, tip2, &r), KILN_ERR_UNAVAILABLE);
    CHECK(std::strcmp(r.reason, "markers.map_text") == 0);
    tip2.s.map_label_mode = KILN_MARKER_LABEL_NONE;
    CHECK_EQ(try_set(h, tip2, &r), KILN_OK);
    CHECK_EQ(h.store.local_count(), 2u);
    h.post();
    kmk_test::end("issue 160: NativeTooltip is stored with its arena text once markers.map_text is on; refused naming the row when off");
}

struct Counter {
    int calls = 0;
    bool fault = false;
    Subscribers* subs = nullptr;
    KilnHandle self = 0;
    bool unsubscribe_inside = false;
    KilnResult inside_rc = -1;
};

void KILN_CALL count_change(const KilnMarkerChange*, void* user) {
    Counter* c = static_cast<Counter*>(user);
    ++c->calls;
    if (c->unsubscribe_inside) c->inside_rc = c->subs->unsubscribe(c->self);
    if (c->fault) throw 1;  // the host build's stand-in for a fault in a native callback
}

void KILN_CALL count_catalog(const KilnMarkerCatalogChange*, void* user) { ++static_cast<Counter*>(user)->calls; }

void subscriptions() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "subs"), KILN_OK);
    Counter faulty, healthy, leaver, catalog_only;
    faulty.fault = true;
    leaver.unsubscribe_inside = true;
    leaver.subs = &h.subs;
    KilnHandle hf = 0, hh = 0, hc = 0;
    CHECK_EQ(h.subs.subscribe(0, &count_change, nullptr, nullptr, nullptr, &hf), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.subs.subscribe(5, nullptr, nullptr, nullptr, nullptr, &hf), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(h.subs.subscribe(5, &count_change, nullptr, nullptr, &faulty, &hf), KILN_OK);
    CHECK_EQ(h.subs.subscribe(6, &count_change, nullptr, nullptr, &healthy, &hh), KILN_OK);
    CHECK_EQ(h.subs.subscribe(7, &count_change, nullptr, nullptr, &leaver, &leaver.self), KILN_OK);
    CHECK_EQ(h.subs.subscribe(8, nullptr, nullptr, &count_catalog, &catalog_only, &hc), KILN_OK);
    Spec a("a"), b("b");
    h.set(1, a);
    h.set(1, b);
    h.post();
    CHECK_EQ(faulty.calls, 1);   // faulted on the first note: gone, the second note skips it
    CHECK_EQ(healthy.calls, 2);  // unaffected
    CHECK_EQ(leaver.calls, 1);   // unsubscribed itself inside the first call, which returned at once
    CHECK_EQ(leaver.inside_rc, KILN_OK);
    CHECK_EQ(catalog_only.calls, 0);
    CHECK_EQ(h.subs.unsubscribe(hf), KILN_ERR_NOT_FOUND);
    CHECK_EQ(h.subs.unsubscribe(leaver.self), KILN_ERR_NOT_FOUND);
    KilnMarkerCatalogChange cc{};
    cc.ready = 1;
    cc.count = 43;
    h.store.post_catalog(kRoleClient, cc);
    h.post();
    CHECK_EQ(catalog_only.calls, 1);
    CHECK_EQ(healthy.calls, 2);  // no change callback for a catalog note
    h.subs.remove_owner(6);
    h.set(1, a);  // identical: nothing
    Spec c2("c");
    h.set(1, c2);
    h.post();
    CHECK_EQ(healthy.calls, 2);
    CHECK_EQ(h.subs.unsubscribe(hh), KILN_ERR_NOT_FOUND);
    kmk_test::end("subscriptions: a faulting one goes alone, unsubscribe from inside returns, remove_owner");
}

// Several threads write while the client step dispatches: every accepted change arrives once, in sequence order.
void threads() {
    kmk_test::begin();
    H h;
    for (int i = 0; i < 4; ++i) CHECK_EQ(h.bind(40 + i, "t" + std::to_string(i)), KILN_OK);
    std::atomic<int> accepted{0};
    std::atomic<bool> stop{false};
    std::vector<std::thread> writers;
    for (int i = 0; i < 4; ++i)
        writers.emplace_back([&, i] {
            for (int k = 0; k < 2000; ++k) {
                Spec s("w" + std::to_string(k % 100), "v" + std::to_string(k));
                KilnMarkerResult r{};
                r.size = sizeof r;
                if (h.store.set_local(40 + i, &s, &r) == KILN_OK && r.status == KILN_MARKER_ACCEPTED && r.affected) ++accepted;
            }
        });
    std::thread poster([&] {
        while (!stop.load()) h.post();
    });
    for (auto& w : writers) w.join();
    stop = true;
    poster.join();
    h.post();
    CHECK_EQ(static_cast<int>(h.seen.size()), accepted.load());
    bool ordered = true;
    for (size_t i = 1; i < h.seen.size(); ++i) ordered &= h.seen[i].sequence > h.seen[i - 1].sequence;
    CHECK(ordered);
    CHECK_EQ(h.store.pending(kRoleClient), 0u);
    kmk_test::end("threads: writers on four threads, a dispatching thread, every accepted change once and in order");
}

void spec_style_tail() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(5, "styles"), KILN_OK);
    Spec s("label");
    s.s.text_style = 1;
    s.s.show_icon = 0;
    CHECK(h.set(5, s).committed);
    std::vector<ClientRow> rows;
    h.store.snapshot_client(&rows);
    CHECK(rows.size() == 1 && rows[0].rec.text_style == 1 && rows[0].rec.show_icon == 0);
    s.s.show_icon = 1;
    CHECK_EQ(h.set(5, s).affected, 1u);
    s.s.text_style = 8;
    CHECK_EQ(h.set(5, s).affected, 1u);
    // A truly old allocation: no readable bytes beyond v1's 96-byte prefix (ASan checks this).
    s.sync();
    auto old = std::make_unique<uint8_t[]>(96);
    std::memcpy(old.get(), &s.s, 96);
    auto* legacy = reinterpret_cast<KilnMarkerSpec*>(old.get());
    legacy->size = 96;
    KilnMarkerResult r{}; r.size = sizeof r;
    CHECK_EQ(h.store.set_local(5, legacy, &r), KILN_OK);
    CHECK(r.committed);
    h.store.snapshot_client(&rows);
    CHECK(rows[0].rec.text_style == 0 && rows[0].rec.show_icon == 1);
    s.s.size = 100; // complete style, but no show_icon: independently size-checked
    CHECK(h.set(5, s).committed);
    h.store.snapshot_client(&rows);
    CHECK(rows[0].rec.text_style == 8 && rows[0].rec.show_icon == 1);
    s.s.size = sizeof s.s; s.s.text_style = 9;
    CHECK_EQ(h.set(5, s, &r), KILN_ERR_INVALID_ARGUMENT);
    s.s.text_style = 1; s.s.show_icon = 2;
    CHECK_EQ(h.set(5, s, &r), KILN_ERR_INVALID_ARGUMENT);
    kmk_test::end("spec.additive_style_tail_and_old_producer_defaults");
}

}  // namespace

// ---- issue 163: the player's map Remove ---------------------------------------------------------------------------------

void player_deletes() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "chest_mod"), KILN_OK);
    Spec a("loot");
    h.set(1, a);
    h.post();
    CHECK_EQ(h.seen.size(), 1u);
    const uint64_t gen = h.seen.empty() ? 0 : h.seen[0].publisher_generation;
    const uint32_t pending = h.store.pending(kRoleClient);
    // a local record: it goes, one REMOVED for its owner, cause PLAYER_DELETED, recipient the player; not counted
    CHECK(!h.store.player_delete_local(gen + 1, "loot", 42));  // another publisher generation
    CHECK(!h.store.player_delete_local(gen, "other", 42));     // no such key
    CHECK(h.store.player_delete_local(gen, "loot", 42));
    CHECK_EQ(h.store.pending(kRoleClient), pending);
    CHECK_EQ(h.store.local_count(), 0u);
    CHECK(!h.store.player_delete_local(gen, "loot", 42));      // gone already
    h.post();
    CHECK_EQ(h.seen.size(), 2u);
    if (h.seen.size() == 2) {
        const Seen& d = h.seen[1];
        CHECK(d.kind == KILN_MARKER_REMOVED && d.cause == KILN_MARKER_PLAYER_DELETED && d.audience == KILN_MARKER_LOCAL);
        CHECK(d.owner == "chest_mod" && d.key == "loot" && d.recipient == 42u && d.affected == 1u && d.publisher_generation == gen);
    }
    // nothing re-adds it; the owner's Set again does (Added)
    KilnMarkerResult r{};
    r.size = sizeof r;
    CHECK_EQ(h.store.remove_local(1, KilnStr{"loot", 4}, &r), KILN_OK);
    CHECK_EQ(r.status, KILN_MARKER_NOT_FOUND);
    h.set(1, a);
    h.post();
    CHECK(h.seen.size() == 3 && h.seen[2].kind == KILN_MARKER_ADDED && h.seen[2].cause == KILN_MARKER_API);
    CHECK_EQ(h.store.local_count(), 1u);
    // a received record: only the current link's, under its wire id
    ReceivedRecord rr;
    rr.ns = "server_mod";
    rr.remote_generation = 9;
    rr.key = "camp";
    rr.wire_id = 3;
    rr.revision = 1;
    rr.rec.surfaces = KILN_MARKER_COMPASS;
    rr.rec.x = 3670, rr.rec.y = 820, rr.rec.z = 1500;
    std::string why;
    CHECK(h.store.received_apply(5, {rr}, {}, false, KILN_MARKER_API, &why));
    h.post();
    std::vector<ClientRow> rows;
    h.store.snapshot_client(&rows);
    const ClientRow* got = nullptr;
    for (const ClientRow& c : rows)
        if (c.source == KILN_MARKER_RECEIVED) got = &c;
    CHECK(got && got->remote_generation == 9 && got->wire_id == 3 && got->peer_generation == 5);
    CHECK(!h.store.received_player_delete(6, "server_mod", 9, "camp", 3, 42));  // another link
    CHECK(!h.store.received_player_delete(5, "server_mod", 9, "camp", 4, 42));  // another wire id
    CHECK(!h.store.received_player_delete(5, "server_mod", 8, "camp", 3, 42));  // another server generation
    CHECK(h.store.received_player_delete(5, "server_mod", 9, "camp", 3, 42));
    CHECK_EQ(h.store.received_count(), 0u);
    CHECK(!h.store.received_player_delete(5, "server_mod", 9, "camp", 3, 42));
    const size_t before = h.seen.size();
    h.post();
    CHECK_EQ(h.seen.size(), before + 1);
    if (h.seen.size() == before + 1) {
        const Seen& d = h.seen.back();
        CHECK(d.kind == KILN_MARKER_REMOVED && d.cause == KILN_MARKER_PLAYER_DELETED && d.audience == KILN_MARKER_RECEIVED);
        CHECK(d.owner == "server_mod" && d.key == "camp" && d.recipient == 42u);
    }
    // no client world: nothing
    h.store.world_stopping(KILN_WORLD_CLIENT);
    h.post();
    CHECK(!h.store.player_delete_local(gen, "loot", 42));
    kmk_test::end("issue 163: a player's map Remove takes a local record (REMOVED, PLAYER_DELETED, the player) or the link's received one, once");
}

// Since 1.0 (kiln_markers.h get_local, list_client): what the local store holds reads back by the same key, as stored
// (normalized), per owner; every local record of every publisher (by namespace, then key), then the received ones.
void reads() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "zeta_mod"), KILN_OK);
    CHECK_EQ(h.bind(2, "alpha_mod"), KILN_OK);
    ReadRow row;
    CHECK(!h.store.read_local(1, "loot", &row));  // nothing set
    CHECK(!h.store.read_local(9, "loot", &row));  // not bound
    KilnMarkerSpecEx ex{};
    Spec a("loot", "Loot here");
    ex.base = *&a;
    ex.base.size = sizeof ex;
    ex.base.position = {-0.0, 820.5, 1500};
    ex.base.height = 2.5f;
    ex.base.max_distance = 300;
    ex.base.rgba = 0x11223344u;
    ex.base.priority = -7;
    ex.base.text_style = 3;
    ex.base.show_icon = 0;
    ex.appearance = KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR | KILN_MARKER_APPEAR_SHAPE;
    ex.bar = 0.25f;
    ex.shape = 2;
    KilnMarkerResult r{};
    r.size = sizeof r;
    CHECK_EQ(h.store.set_local(1, &ex.base, &r), KILN_OK);
    CHECK_EQ(r.status, KILN_MARKER_ACCEPTED);
    uint64_t gen = 0;
    CHECK(h.store.publisher(1, nullptr, &gen));
    CHECK(h.store.read_local(1, "loot", &row));
    CHECK(row.source == KILN_MARKER_LOCAL && row.recipient == 0u && row.flags == 0u && row.owner == 1u && row.generation == gen);
    CHECK(row.ns == "zeta_mod" && row.key == "loot" && row.text == "Loot here");
    CHECK(row.rec.surfaces == (KILN_MARKER_COMPASS | KILN_MARKER_WORLD) && row.rec.x == 0 && !std::signbit(row.rec.x) &&
          row.rec.y == 820.5 && row.rec.z == 1500);
    CHECK(row.rec.height == 2.5f && row.rec.max_distance == 300.0f && row.rec.rgba == 0x11223344u && row.rec.priority == -7);
    CHECK(row.rec.icon == 0u && row.rec.label_mode == 0u && row.rec.text_style == 3u && row.rec.show_icon == 0u && row.rec.follow == 0u);
    CHECK(row.rec.appearance == (KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR | KILN_MARKER_APPEAR_SHAPE) &&
          row.rec.bar == 0.25f && row.rec.shape == 2u && row.rec.image == 0u);
    CHECK(!h.store.read_local(2, "loot", &row));  // another owner's key is not the caller's
    // an update reads the new value; the old text's bytes are not the row's (it owns a copy)
    a.text = "Moved";
    a.s.show_icon = 1;  // the plain spec, its show_icon given (the helper's default is 0)
    h.set(1, a);
    CHECK(h.store.read_local(1, "loot", &row) && row.text == "Moved" && row.rec.appearance == 0u && row.rec.show_icon == 1u);
    a.text.assign(9, 'x');
    CHECK(row.text == "Moved");
    // every publisher's records, by namespace then key (owner 2 binds after owner 1 but sorts first)
    Spec b("b_key", "B"), c("a_key", "C");
    h.set(2, b);
    h.set(2, c);
    std::vector<ReadRow> all;
    h.store.read_client(&all);
    CHECK_EQ(all.size(), 3u);
    if (all.size() == 3) {
        CHECK(all[0].ns == "alpha_mod" && all[0].key == "a_key" && all[0].owner == 2u && all[0].text == "C");
        CHECK(all[1].ns == "alpha_mod" && all[1].key == "b_key");
        CHECK(all[2].ns == "zeta_mod" && all[2].key == "loot" && all[2].owner == 1u);
    }
    // received records follow the local ones: owner 0, the virtual publisher, FOLLOWS and the last pose for a followed one
    ReceivedRecord fixed, followed;
    fixed.ns = "beta_srv";
    fixed.remote_generation = 4;
    fixed.key = "camp";
    fixed.wire_id = 1;
    fixed.revision = 1;
    fixed.rec.surfaces = KILN_MARKER_COMPASS;
    fixed.rec.x = 100, fixed.rec.y = 200, fixed.rec.z = 300;
    fixed.rec.text = "Camp";
    followed = fixed;
    followed.ns = "a_srv";
    followed.key = "boss";
    followed.wire_id = 2;
    followed.followed = true;
    followed.rec.text = "Boss";
    std::string why;
    CHECK(h.store.received_apply(5, {fixed, followed}, {}, true, KILN_MARKER_SNAPSHOT, &why));
    h.store.received_pose("a_srv", 4, "boss", 10, 20, 30, KILN_MARKER_READY);
    h.store.read_client(&all);
    CHECK_EQ(all.size(), 5u);
    if (all.size() == 5) {
        CHECK(all[2].source == KILN_MARKER_LOCAL);
        const ReadRow& f = all[3];
        CHECK(f.source == KILN_MARKER_RECEIVED && f.owner == 0u && f.ns == "a_srv" && f.key == "boss" && f.text == "Boss" && f.generation != 0u);
        CHECK(f.flags == KILN_MARKER_RECORD_FOLLOWS && f.rec.follow == 0u && f.rec.x == 10 && f.rec.y == 20 && f.rec.z == 30);
        const ReadRow& x = all[4];
        CHECK(x.source == KILN_MARKER_RECEIVED && x.ns == "beta_srv" && x.key == "camp" && x.flags == 0u && x.rec.x == 100 && x.text == "Camp");
    }
    CHECK(!h.store.read_local(1, "camp", &row));  // get_local is local only
    // a retired owner has nothing at once; a removed key, a cleared owner, a stopped world neither
    CHECK_EQ(h.store.retire(2), KILN_OK);
    CHECK(!h.store.read_local(2, "a_key", &row));
    h.store.read_client(&all);
    CHECK_EQ(all.size(), 3u);
    h.remove(1, "loot");
    CHECK(!h.store.read_local(1, "loot", &row));
    h.set(1, a);
    h.clear(1);
    CHECK(!h.store.read_local(1, "loot", &row));
    h.set(1, a);
    h.store.world_stopping(KILN_WORLD_CLIENT);
    CHECK(!h.store.read_local(1, "loot", &row));
    h.store.read_client(&all);
    CHECK_EQ(all.size(), 0u);
    kmk_test::end("1.0 reads: get_local and list_client read the stored, normalized value per owner; local by namespace and key, then received");
}

// The limits of the tests with a callback held on another thread: it stays held for kHeld at most (a failed check never
// hangs the run), and what must get past it has kThrough. On a slow machine that comes late; held up, it never comes.
constexpr std::chrono::seconds kHeld{60}, kThrough{30};

// Two worlds' steps that only meet: the second waits for the first and delivers its notes in the same step, so its pending
// slots are free again (a publisher that changes markers every step never sees Full for it).
void steps_that_meet_both_deliver() {
    kmk_test::begin();
    H h(true, kHeld);  // the first delivery is always young enough to wait for
    CHECK_EQ(h.bind(1, "meet_mod"), KILN_OK);
    std::mutex mu;
    std::condition_variable cv;
    bool entered = false, release = false;
    h.also = [&](const KilnMarkerChange& c) {
        if (std::strcmp(c.key, "first") != 0) return;
        std::unique_lock<std::mutex> lk(mu);
        entered = true;
        cv.notify_all();
        cv.wait_for(lk, kHeld, [&] { return release; });
    };
    Spec first("first"), second("second");
    CHECK_EQ(h.set(1, first).status, KILN_MARKER_ACCEPTED);
    std::thread first_step([&] { h.post(); });
    {
        std::unique_lock<std::mutex> lk(mu);
        CHECK(cv.wait_for(lk, kThrough, [&] { return entered; }));
    }
    CHECK_EQ(h.set(1, second).status, KILN_MARKER_ACCEPTED);
    std::atomic<bool> delivered{false};
    std::thread second_step([&] { delivered = h.subs.try_dispatch([&] { return h.store.take(kRoleClient); }); });
    std::this_thread::sleep_for(std::chrono::milliseconds(20));  // it is most likely waiting by now; right either way
    {
        std::lock_guard<std::mutex> lk(mu);
        release = true;
        cv.notify_all();
    }
    first_step.join();
    second_step.join();
    CHECK(delivered.load());
    CHECK_EQ(h.store.pending(kRoleClient), 0u);
    CHECK_EQ(h.seen.size(), 2u);
    if (h.seen.size() == 2) CHECK(h.seen[0].key == "first" && h.seen[1].key == "second");
    kmk_test::end("F9: two steps that meet both deliver, in order, in the same step");
}

// A blocked callback on one world's dispatch must not block another world's step on deliver_mu_: the second dispatch
// gives up after its patience and leaves its queued notes intact in exact order for the next step.
void dispatch_does_not_block_other_world() {
    kmk_test::begin();
    H h;
    CHECK_EQ(h.bind(1, "hang_mod"), KILN_OK);
    std::mutex mu;
    std::condition_variable cv;
    bool entered = false;
    bool release = false;
    h.also = [&](const KilnMarkerChange& c) {
        if (std::strcmp(c.key, "first") != 0) return;
        std::unique_lock<std::mutex> lk(mu);
        entered = true;
        cv.notify_all();
        cv.wait_for(lk, kHeld, [&] { return release; });
    };
    Spec first("first"), second("second");
    CHECK_EQ(h.set(1, first).status, KILN_MARKER_ACCEPTED);
    std::thread first_step([&] { h.post(); });
    {
        std::unique_lock<std::mutex> lk(mu);
        CHECK(cv.wait_for(lk, kThrough, [&] { return entered; }));
    }
    CHECK_EQ(h.set(1, second).status, KILN_MARKER_ACCEPTED);
    std::promise<void> done_p;
    auto done_f = done_p.get_future();
    std::thread second_step([&] {
        h.post();
        done_p.set_value();
    });
    const bool non_blocking = done_f.wait_for(kThrough) == std::future_status::ready;
    CHECK(non_blocking);
    if (non_blocking) CHECK_EQ(h.store.pending(kRoleClient), 1u);  // deferred, not dropped
    {
        std::lock_guard<std::mutex> lk(mu);
        release = true;
        cv.notify_all();
    }
    first_step.join();
    second_step.join();
    h.also = nullptr;
    h.post();
    CHECK_EQ(h.seen.size(), 2u);
    if (h.seen.size() == 2) {
        CHECK(h.seen[0].key == "first");
        CHECK(h.seen[1].key == "second");
    }
    CHECK_EQ(h.store.pending(kRoleClient), 0u);

    // Visibility notes pushed via push_notes stay queued in exact order across a deferred step, and dispatch_for
    // respects its timeout (logging once on timeout, and delivering when released within the timeout).
    static std::vector<std::string> logged;
    logged.clear();
    auto capture_log = [](int, const char* text) { logged.emplace_back(text); };
    Subscribers bounded(capture_log);
    struct VisState {
        std::mutex mu;
        std::condition_variable cv;
        bool entered = false;
        bool release = false;
        std::vector<std::string> events;
    } vs;
    auto on_chg = [](const KilnMarkerChange* c, void* u) {
        auto* s = static_cast<VisState*>(u);
        s->events.push_back(std::string("chg:") + c->key);
        if (std::strcmp(c->key, "hold") != 0) return;
        std::unique_lock<std::mutex> lk(s->mu);
        s->entered = true;
        s->cv.notify_all();
        s->cv.wait_for(lk, kHeld, [&] { return s->release; });
    };
    auto on_vis = [](const KilnMarkerVisibility* v, void* u) {
        static_cast<VisState*>(u)->events.push_back(std::string("vis:") + v->key);
    };
    KilnHandle bh = 0;
    CHECK_EQ(bounded.subscribe(901, on_chg, on_vis, nullptr, &vs, &bh), KILN_OK);
    Spec hold("hold"), next("next");
    CHECK_EQ(h.set(1, hold).status, KILN_MARKER_ACCEPTED);
    std::thread holder([&] { bounded.dispatch([&] { return h.store.take(kRoleClient); }); });
    {
        std::unique_lock<std::mutex> lk(vs.mu);
        CHECK(vs.cv.wait_for(lk, kThrough, [&] { return vs.entered; }));
    }
    CHECK_EQ(h.set(1, next).status, KILN_MARKER_ACCEPTED);
    Note vis{};
    vis.kind = Note::Visibility;
    vis.role = kRoleClient;
    vis.visibility.size = sizeof(vis.visibility);
    std::snprintf(vis.visibility.key, sizeof vis.visibility.key, "%s", "vis_after_next");
    std::vector<Note> extra{vis};
    h.store.push_notes(kRoleClient, std::move(extra));
    CHECK(!bounded.try_dispatch([&] { return h.store.take(kRoleClient); }));
    CHECK(!bounded.dispatch_for([&] { return h.store.take(kRoleClient); }, std::chrono::milliseconds(30)));
    CHECK_EQ(logged.size(), 1u);
    {
        std::lock_guard<std::mutex> lk(vs.mu);
        vs.release = true;
        vs.cv.notify_all();
    }
    holder.join();
    CHECK(bounded.dispatch_for([&] { return h.store.take(kRoleClient); }, std::chrono::milliseconds(500)));
    CHECK_EQ(vs.events.size(), 3u);
    if (vs.events.size() == 3) {
        CHECK(vs.events[0] == "chg:hold");
        CHECK(vs.events[1] == "chg:next");
        CHECK(vs.events[2] == "vis:vis_after_next");
    }
    kmk_test::end("F9: a blocked callback on deliver_mu_ does not stall another step's dispatch");
}

int main() {
    spec_style_tail();
    m01_local_lifecycle();
    m02_limits_and_ownership();
    text_budget();
    m14_logical();
    pending_limits();
    world_stop_and_epochs();
    publishers();
    validation();
    capabilities_and_icons();
    native_tooltip_when_on();
    subscriptions();
    steps_that_meet_both_deliver();
    dispatch_does_not_block_other_world();
    threads();
    player_deletes();
    reads();
    return kmk_test::finish("store_test");
}
