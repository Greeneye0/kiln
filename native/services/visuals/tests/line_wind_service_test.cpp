// SPDX-License-Identifier: MIT
// line_wind.cpp against fake core services: when the hook on the game's line update goes in, what a line gets through it, and what the log and the
// capability row say. One scenario per process (argv[1]): the service keeps its state for the life of the process.
#undef NDEBUG
#include <cassert>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <thread>
#include <vector>

#include "../../assets/kiln_assets_internal.h"
#include "game_functions/visuals.g.h"
#include "line_wind.h"
#include "line_wind_core.h"

namespace gf = kiln::gate::functions;

namespace {

constexpr KilnOwner kOwner = 7;
const std::string kRow = "visuals.line_wind";

std::string text_of(KilnStr s) { return {s.ptr, s.len}; }

// ---- what the core, kiln.caps, kiln.assets and the Gate are asked ----

struct Row {
    uint32_t state = 0, reason = 0;
    std::string text;
};
Row g_row;
int g_reports = 0;
std::vector<std::string> g_log;
bool g_feature = true, g_held = false;
uint32_t g_side = KILN_SIDE_CLIENT;
std::string g_missing;  // this constant sigdb doesn't have

void(KILN_CALL* g_sink)(void*) = nullptr;
bool g_windy = false;  // a model with a wind was registered
KilnAssetsInternalApi g_assets{};
bool g_have_assets = true;

struct Hook {
    KilnGameFuncFn fn = nullptr;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy = nullptr;
    KilnGameFuncDisabledFn disabled = nullptr;
};
Hook g_hook;
int g_subscribed = 0, g_breeze_calls = 0;
float g_direction[3] = {-0.0174524064f, 0.f, 0.999847695f};
KilnGateFunctionsApi g_gate{};
KilnCapsApi g_caps{};
KilnApi g_api{};

struct Set {
    void* where;
    uint32_t line;
    float air[3];
};
std::vector<Set> g_queued, g_direct;
void set_queued(void* queue, uint32_t id, const float* air) { g_queued.push_back({queue, id, {air[0], air[1], air[2]}}); }
void set_direct(void* pool, uint32_t index, const float* air) { g_direct.push_back({pool, index, {air[0], air[1], air[2]}}); }

const std::map<std::string, int64_t> kOffsets = {
#include "chain_offsets.inc"
};

const void* service(KilnStr name, uint32_t) {
    if (text_of(name) == KILN_ASSETS_INTERNAL_SERVICE) return g_have_assets ? &g_assets : nullptr;
    return nullptr;
}

void start() {
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner owner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        assert(owner == kOwner && text_of(name) == kRow);
        g_row = {state, reason, text_of(text)}, ++g_reports;
        return KILN_OK;
    };
    g_caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {
        if (!g_held || text_of(name) != kRow) return KILN_ERR_NOT_FOUND;
        out->state = KILN_CAP_UNAVAILABLE, out->reason = KILN_CAP_REASON_POLICY, out->text = {KILN_CAP_GATE_TEXT, sizeof KILN_CAP_GATE_TEXT - 1};
        return KILN_OK;
    };
    g_assets.header = {sizeof g_assets, KILN_ASSETS_INTERNAL_VERSION};
    g_assets.on_windy_model = [](void(KILN_CALL * fn)(void*), void* user) {
        assert(!user);
        g_sink = fn;
        if (fn && g_windy) fn(user);
    };
    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.state = [](uint32_t id) -> uint32_t {
        return id == gf::visuals::chainUpdate::kStableId || id == gf::visuals::chainWindQueued::kStableId ||
                       id == gf::visuals::chainWindDirect::kStableId || id == gf::visuals::breezeDirection::kStableId
                   ? KILN_GF_STATE_RESOLVED
                   : KILN_GF_STATE_UNRESOLVED;
    };
    g_gate.address = [](uint32_t id) -> uintptr_t {
        if (id == gf::visuals::chainWindQueued::kStableId) return reinterpret_cast<uintptr_t>(&set_queued);
        if (id == gf::visuals::chainWindDirect::kStableId) return reinterpret_cast<uintptr_t>(&set_direct);
        return 0;
    };
    g_gate.call_ex = [](KilnOwner, uint32_t id, KilnCallFrame* frame, int32_t, uint32_t) -> KilnResult {
        assert(id == gf::visuals::breezeDirection::kStableId);
        ++g_breeze_calls;
        std::memcpy(reinterpret_cast<void*>(static_cast<uintptr_t>(frame->gpr[0])), g_direction, sizeof g_direction);
        frame->rax = frame->gpr[0];
        return KILN_OK;
    };
    g_gate.subscribe = [](KilnOwner owner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* user, KilnHandle* out) -> KilnResult {
        assert(owner == kOwner && d->func_id == gf::visuals::chainUpdate::kStableId && d->phase == KILN_GF_PHASE_AFTER && !g_hook.fn);
        g_hook = {fn, user, d->destroy_user, d->on_disabled}, ++g_subscribed;
        *out = 77;
        return KILN_OK;
    };
    g_gate.unsubscribe = [](KilnHandle h) -> KilnResult {
        assert(h == 77 && g_hook.fn);
        if (g_hook.destroy) g_hook.destroy(g_hook.user);
        g_hook = {};
        return KILN_OK;
    };
    gf::bind(&g_gate);
    g_api.abi_version = KILN_ABI_VERSION;
    g_api.size = sizeof g_api;
    g_api.service = &service;
    g_api.side = [] { return g_side; };
    g_api.log = [](KilnOwner, int32_t, KilnStr line) { g_log.push_back(text_of(line)); };
    g_api.feature = [](KilnStr name) { return g_feature && text_of(name) == kRow; };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const auto it = kOffsets.find(text_of(name));
        if (it == kOffsets.end() || it->first == g_missing) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    klw::wind_init(&g_api, kOwner);
    klw::wind_ready(&g_caps);
}

// kiln.assets registers a model with a line that has a wind.
void windy_model() {
    g_windy = true;
    if (g_sink) std::thread([] { g_sink(nullptr); }).join();
}

// ---- a drawn model as this game build has it ----

struct Model {
    std::vector<uint8_t> data = std::vector<uint8_t>(0x400), inst = std::vector<uint8_t>(0x200), ctx = std::vector<uint8_t>(0xa00), records = std::vector<uint8_t>(3 * 0x90);
    int queue = 0, pool = 0;
    template <class T>
    static void put(std::vector<uint8_t>& b, int64_t at, T v) {
        assert(at >= 0 && static_cast<size_t>(at) + sizeof v <= b.size());
        std::memcpy(b.data() + at, &v, sizeof v);
    }
    explicit Model(bool with_queue) {
        const auto at = [](const char* name) { return kOffsets.at(name); };
        put<int32_t>(data, at("models/data.chain"), 0x20);
        const int64_t list = at("models/data.chain") + 0x20 + at("models/chain.lines");
        put<int32_t>(data, list, 0x40), put<uint32_t>(data, list + 4, 3);
        for (const int64_t i : {0, 2}) std::memcpy(data.data() + list + 0x40 + i * at("models/chain.line_bytes") + 1, "KW1", 3);
        for (uint32_t i = 0; i < 3; ++i) put<uint32_t>(records, i * at("models/inst.line_record_bytes"), i + 1);
        put<const uint8_t*>(inst, at("models/inst.lines"), records.data());
        put<uint64_t>(inst, at("models/inst.line_count"), 3);
        put<int64_t>(ctx, at("models/render.time"), 1'000'000'000);
        put<void*>(ctx, at("models/render.line_queue"), with_queue ? &queue : nullptr);
        put<void*>(ctx, at("models/render.line_pool"), &pool);
    }
    void drawn(uint32_t flags = 0) {
        KilnCallFrame frame{};
        frame.gpr[0] = reinterpret_cast<uintptr_t>(ctx.data()), frame.gpr[1] = reinterpret_cast<uintptr_t>(inst.data());
        frame.gpr[2] = reinterpret_cast<uintptr_t>(data.data());
        KilnGameFuncCall call{};
        call.size = sizeof call, call.flags = flags, call.func_id = gf::visuals::chainUpdate::kStableId, call.frame = &frame;
        if (g_hook.fn) g_hook.fn(&call, g_hook.user);
    }
};

// ---- the scenarios ----

void none() {  // no mod asks for wind: the row says it can be done, and nothing else happens
    start();
    assert(g_row.state == KILN_CAP_AVAILABLE && g_reports == 1);
    assert(!g_subscribed && !g_breeze_calls && g_log.empty() && g_sink);
    klw::wind_unload();
    assert(!g_sink && g_log.empty());
}

void late() {  // the model comes after the service is ready
    start();
    windy_model();
    assert(g_subscribed == 1 && g_breeze_calls == 1 && g_log.size() == 1 && g_reports == 1);
    windy_model();
    assert(g_subscribed == 1 && g_log.size() == 1);

    Model world(true);
    world.drawn();
    assert(g_direct.empty() && g_queued.size() == 2 && g_queued[0].where == &world.queue && g_queued[0].line == 1 && g_queued[1].line == 3);
    klw::Breeze b;
    assert(b.set(g_direction[0], g_direction[1], g_direction[2]));
    const int64_t origin[3] = {};
    const klw::Air want = b.at(b.here(1'000'000'000, origin), 2);
    assert(g_queued[1].air[0] == want.x && g_queued[1].air[1] == want.y && g_queued[1].air[2] == want.z);

    Model figure(false);
    figure.drawn();
    assert(g_queued.size() == 2 && g_direct.size() == 2 && g_direct[0].where == &figure.pool && g_direct[0].line == 0 && g_direct[1].line == 2);
    figure.drawn(KILN_GF_CALL_CANCELLED);
    figure.drawn(KILN_GF_CALL_UNWINDING);
    assert(g_direct.size() == 2);

    klw::wind_unload();
    assert(!g_hook.fn && !g_sink);
}

void early() {  // the model was there first
    g_windy = true;
    start();
    assert(g_row.state == KILN_CAP_AVAILABLE && g_subscribed == 1 && g_log.size() == 1);
}

void off(uint32_t reason, bool told = true) {  // there is no wind here: a reason in the row, one line when a mod asks for it, no hook
    start();
    assert(g_row.state == KILN_CAP_UNAVAILABLE && g_row.reason == reason && !g_row.text.empty() && g_log.empty());
    windy_model();
    windy_model();
    assert(!g_subscribed && !g_breeze_calls && g_log.size() == (told ? 1u : 0u));
    klw::wind_unload();
}
void unknown_build() { g_feature = false, off(KILN_CAP_REASON_SYMBOL_MISSING); }
void lost_offset() { g_missing = "models/render.line_pool", off(KILN_CAP_REASON_SYMBOL_MISSING); }
void held() { g_held = true, off(KILN_CAP_REASON_POLICY); }
void server() {
    g_side = KILN_SIDE_SERVER, off(KILN_CAP_REASON_WRONG_SIDE, false);
    assert(!g_sink);
}
void no_assets() { g_have_assets = false, off(KILN_CAP_REASON_SERVICE_MISSING, false); }
void old_assets() {  // a kiln.assets without the notice
    start();
    klw::wind_unload();
    g_assets.on_windy_model = nullptr;
    klw::wind_ready(&g_caps);
    assert(g_row.state == KILN_CAP_UNAVAILABLE && g_row.reason == KILN_CAP_REASON_SERVICE_MISSING);
}
void no_direction() {  // the game's function gives something else than a direction
    g_direction[2] = 0;
    start();
    windy_model();
    assert(!g_subscribed && g_row.state == KILN_CAP_UNAVAILABLE && g_row.reason == KILN_CAP_REASON_FAULTED && g_log.size() == 1);
}
void fault() {  // the Gate switched the hook off
    start();
    windy_model();
    assert(g_hook.disabled);
    g_hook.disabled(77, g_hook.user);
    assert(g_row.state == KILN_CAP_UNAVAILABLE && g_row.reason == KILN_CAP_REASON_FAULTED && g_log.size() == 2);
}

}  // namespace

int main(int argc, char** argv) {
    const std::map<std::string, void (*)()> scenarios = {{"none", &none}, {"late", &late}, {"early", &early}, {"unknown_build", &unknown_build},
                                                         {"lost_offset", &lost_offset}, {"held", &held}, {"server", &server}, {"no_assets", &no_assets},
                                                         {"old_assets", &old_assets}, {"no_direction", &no_direction}, {"fault", &fault}};
    assert(argc == 2 && scenarios.count(argv[1]));
    scenarios.at(argv[1])();
    std::printf("line-wind-service %s: PASS\n", argv[1]);
}
