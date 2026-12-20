// SPDX-License-Identifier: MIT
// Run the actual client Post over a synthetic Gate table. Delivery of world events and the
// core's session snapshots can fail independently. Each scenario starts a new process.
#include <algorithm>
#include <cstdio>
#include <new>
#include <string_view>
#include <vector>

#include "game_functions/quests.g.h"
#include "knowledge_internal.h"
#include "quest_layout_fixture.h"

namespace kiln::knowledge {
const KilnApi* g_api;
KilnOwner g_owner = 1;
void logf(int, const char*, ...) {}
}  // namespace kiln::knowledge

using namespace kiln::knowledge;
namespace gf = kiln::gate::functions;
namespace {
KilnTickFn post = nullptr;
KilnWorldEventFn event = nullptr;
uint32_t session = 1, calls = 0;
bool unavailable = false, advance_during_poll = false, menu = false;
std::string_view scenario;
}  // namespace

#define CHECK(c) do { if (!(c)) { std::fprintf(stderr, "FAIL %d: %s\n", __LINE__, #c); return 1; } } while (0)

int main(int argc, char** argv) {
    CHECK(argc == 2);
    scenario = argv[1];
    quest_fixture::use();
    KilnGateFunctionsApi gate{};
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* f) -> KilnResult {
        if (id == gf::quests::localKnowledgeVersion::kStableId) f->rax = 7;  // reused in every session
        else if (id == gf::quests::localQueryEval::kStableId) {
            ++calls;
            if (scenario == "lost-confirmation" && calls == 4097) unavailable = true;
            if (session == 2) reinterpret_cast<uint8_t*>(f->gpr[0])[8] = 4;
            f->rax = f->gpr[0];
        } else return KILN_ERR_UNAVAILABLE;
        return KILN_OK;
    };
    gf::bind(&gate);
    KilnApi api{};
    api.size = sizeof api;
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    api.feature = [](KilnStr) { return true; };
    api.world = [](uint32_t) -> uintptr_t { return session ? 1 : 0; };
    api.singleton = [](uintptr_t, KilnStr) -> uintptr_t { return 2; };
    api.session = [](KilnSessionInfo* out) -> KilnResult {
        if (unavailable) return KILN_ERR_UNAVAILABLE;
        out->worlds[KILN_WORLD_CLIENT] = session ? 1 : 0;
        out->sessions[KILN_WORLD_CLIENT] = session;
        out->lifecycle = scenario != "missed-stop";
        out->state = session && !menu ? KILN_SESSION_REMOTE : KILN_SESSION_NONE;
        if (advance_during_poll) {
            // A reader took a session sample just before the client completed a new world's first read.
            advance_during_poll = false;
            ++session;
            post(nullptr, nullptr);
            post(nullptr, nullptr);
        }
        return KILN_OK;
    };
    api.subscribe_world_tick = [](KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle* h) -> KilnResult {
        if (scenario == "throw-tick") throw std::bad_alloc();
        if (kind != KILN_WORLD_CLIENT || phase != KILN_TICK_POST) return KILN_ERR_INVALID_ARGUMENT;
        post = fn;
        *h = 1;
        return KILN_OK;
    };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void*, KilnHandle* h) -> KilnResult {
        if (scenario == "throw-events") throw std::bad_alloc();
        if (scenario == "no-events") return KILN_ERR_INTERNAL;
        event = fn;
        *h = 2;
        return KILN_OK;
    };
    if (scenario == "events-only") api.session = nullptr;
    g_api = &api;
    try {
        local_journal_main();
    } catch (...) {
        std::fprintf(stderr, "FAIL subscription exception escaped journal startup\n");
        return 1;
    }
    std::vector<KilnKnowledgeQuery> qs(4097);
    for (auto& q : qs) q.id = 1;
    uint64_t id = 0;
    CHECK(local_watch(0, qs.data(), qs.size(), 0, &id, nullptr) == KILN_OK && id);
    std::vector<uint8_t> states(qs.size());
    KilnKnowledgeLocalInfo info{};
    info.size = sizeof info;
    auto read = [&] { return local_read(id, states.data(), states.size(), &info) == KILN_OK; };
    if (scenario == "throw-tick") {
        CHECK(!post && read() && info.status == KILN_KNOW_LOCAL_OFF && info.why == KILN_KNOW_LOCAL_WHY_NO_SYMBOLS);
        return 0;
    }
    CHECK(post && (event != nullptr) == (scenario != "no-events" && scenario != "throw-events"));
    auto notify = [](uint32_t kind) {
        KilnWorldEvent e{sizeof e, kind, KILN_WORLD_CLIENT, session, 1};
        if (event) event(&e, nullptr);
    };
    notify(KILN_WORLD_STARTED);
    post(nullptr, nullptr);
    CHECK(calls == 4096 && read() && !info.passes);
    if (scenario == "lost-confirmation") {
        // The session lookup fails at the final sample only. A later successful lookup
        // must not let the interrupted pass through, even with the same version and session.
        post(nullptr, nullptr);
        CHECK(calls == 4097 && unavailable);
        unavailable = false;
        CHECK(read() && info.status == KILN_KNOW_LOCAL_NO_WORLD && !info.passes);
        post(nullptr, nullptr);
        CHECK(calls == 8193 && read() && info.status == KILN_KNOW_LOCAL_READING && !info.passes);
        post(nullptr, nullptr);
        CHECK(read() && info.passes == 1 && info.revision == 1);
        CHECK(local_unwatch(id) == KILN_OK);
        std::puts("PASS journal after a failed session confirmation");
        return 0;
    }
    if (scenario == "missed-stop") {
        // subscribe_world succeeded, but the destroy hook is unavailable. The core reports
        // NONE after stepping stops, retaining the old address and session until a new start.
        menu = true;
        CHECK(read() && info.status == KILN_KNOW_LOCAL_NO_WORLD && !info.passes);
        menu = false;
        post(nullptr, nullptr);
        CHECK(calls == 8192 && read() && info.status == KILN_KNOW_LOCAL_READING && !info.passes);
        post(nullptr, nullptr);
        CHECK(read() && info.passes == 1 && info.revision == 1);
        menu = true;
        CHECK(read() && info.status == KILN_KNOW_LOCAL_NO_WORLD && !info.passes && info.revision == 2);
        CHECK(std::all_of(states.begin(), states.end(), [](uint8_t s) { return s == KILN_KNOW_LOCAL_UNKNOWN; }));
        CHECK(local_unwatch(id) == KILN_OK);
        std::puts("PASS journal without a destroy hook");
        return 0;
    }
    if (scenario == "tick-fault") {
        post(nullptr, nullptr);
        CHECK(read() && info.passes == 1 && info.revision == 1);
        // A tick fault ends delivery, including STOPPING. No further Post can clear the watch.
        unavailable = true;
        CHECK(read() && info.status == KILN_KNOW_LOCAL_NO_WORLD && !info.passes && info.revision == 2);
        CHECK(std::all_of(states.begin(), states.end(), [](uint8_t s) { return s == KILN_KNOW_LOCAL_UNKNOWN; }));
        CHECK(local_unwatch(id) == KILN_OK);
        std::puts("PASS journal after tick delivery stopped");
        return 0;
    }
    notify(KILN_WORLD_STOPPING);
    ++session;
    notify(KILN_WORLD_STARTED);
    post(nullptr, nullptr);
    CHECK(read());
    std::printf("%s, after session change: calls %u passes %u first %u last %u\n", argv[1], calls, info.passes,
                states.front(), states.back());
    CHECK(calls == 8192 && !info.passes && info.status == KILN_KNOW_LOCAL_READING);
    if (!event) {
        unavailable = true;
        post(nullptr, nullptr);
        CHECK(calls == 8192 && read() && !info.passes);
        unavailable = false;
        post(nullptr, nullptr);
        CHECK(calls == 12288 && read() && !info.passes);
    }
    post(nullptr, nullptr);
    CHECK(read() && info.passes == 1 && info.status == KILN_KNOW_LOCAL_READY && info.knowledge_version == 7);
    CHECK(std::all_of(states.begin(), states.end(), [](uint8_t s) { return s == KILN_KNOW_LOCAL_MET; }));
    if (!event) {
        advance_during_poll = true;
        CHECK(read() && !advance_during_poll && info.passes == 1 && info.revision == 3);
        CHECK(std::all_of(states.begin(), states.end(), [](uint8_t s) { return s == KILN_KNOW_LOCAL_UNMET; }));
    }
    notify(KILN_WORLD_STOPPING);
    session = 0;
    CHECK(read() && info.status == KILN_KNOW_LOCAL_NO_WORLD && !info.passes && info.revision == (event ? 2u : 4u));
    CHECK(local_unwatch(id) == KILN_OK);
    std::puts("PASS journal session tracking");
}
