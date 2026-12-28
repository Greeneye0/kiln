// SPDX-License-Identifier: MIT
// kiln.visuals' figure_lines.cpp against fake core services: when it changes the game's code, what the capability row and
// kiln.log say, and when it hooks the making of a model's lines. One scenario per process (argv[1]).
#undef NDEBUG
#include <cassert>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include "../../../core/src/hooks_protect_internal.h"
#include "../../assets/kiln_assets_internal.h"
#include "figure_lines.h"
#include "figure_lines_core.h"
#include "seh.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"

namespace kvis::seh {
bool copy_in(uintptr_t at, void* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(at), n);
    return true;
}
}  // namespace kvis::seh

namespace {

using namespace std::string_view_literals;

std::string g_scenario, g_log;
uint8_t g_code[16][16] = {}, g_file[16][16] = {};
std::map<std::string, uint8_t*> g_places;
int g_patches = 0, g_hooks_in = 0, g_reports = 0;
uint32_t g_reason = 99;
std::string g_text;
uint64_t g_generation = 5;
void (*g_ready)(void*) = nullptr;
void* g_hook = nullptr;

struct Model {
    uint8_t pad[0xd0];
    uint32_t* records;
    uint64_t count;
};
struct Pool {
    uint8_t pad[0x28];
    uint64_t free, room;
};
struct Scene {
    uint8_t pad[0x9e0];
    Pool* pool;
    void* queue;
};

bool is(const char* s) { return g_scenario == s; }
size_t times(const char* text) {
    size_t n = 0;
    for (size_t at = g_log.find(text); at != std::string::npos; at = g_log.find(text, at + 1)) ++n;
    return n;
}

void lay(const kfl::Site& s, int row) {
    uint8_t* at = &g_code[row][8];
    for (int i = 1; i <= s.lead; ++i) at[-i] = static_cast<uint8_t>(i);
    *at = s.from;
    g_places[s.name] = at;
}
bool changed(const kfl::Site& s) { return *g_places.at(s.name) == s.to; }
bool guards_in() {
    for (const kfl::Site& s : kfl::kGuards)
        if (!changed(s)) return false;
    return true;
}

KilnHooksInternalApi g_writer{};
KilnHooksApi g_hooks{};
KilnAssetsApi g_assets{};
KilnAssetsInternalApi g_inside{};
KilnCapsApi g_caps{};

uint8_t game_makes_lines(void* scene, void* model) {  // the game's own 0xe92b0: a place each while there are any
    auto* s = static_cast<Scene*>(scene);
    auto* m = static_cast<Model*>(model);
    for (uint64_t i = 0; i < m->count; ++i) m->records[i * 0x24] = s->pool->free ? static_cast<uint32_t>(s->pool->free--) : 0x10000u;
    return 1;
}

KilnApi api_setup() {
    g_writer.header = {sizeof g_writer, KILN_HOOKS_INTERNAL_VERSION};
    g_writer.patch_code = [](uint64_t owner, uintptr_t at, const void* bytes, size_t n, KilnHandle* out) -> KilnResult {
        assert(owner == 7 && n == 1);
        std::memcpy(reinterpret_cast<void*>(at), bytes, n);
        *out = static_cast<KilnHandle>(++g_patches);
        return KILN_OK;
    };
    g_writer.unpatch_code = [](KilnHandle) -> KilnResult { return assert(!"nothing goes back"), KILN_OK; };
    g_hooks.header = {sizeof g_hooks, KILN_HOOKS_VERSION};
    g_hooks.read_original = [](uintptr_t at, void* out, size_t n) -> KilnResult {
        std::memcpy(out, &g_file[0][0] + (at - reinterpret_cast<uintptr_t>(&g_code[0][0])), n);
        return KILN_OK;
    };
    g_hooks.raw_detour = [](KilnOwner owner, uintptr_t target, const KilnHookOrder*, void* fn, void** original, KilnHandle* out) -> KilnResult {
        assert(owner == 7 && target == reinterpret_cast<uintptr_t>(&game_makes_lines));
        ++g_hooks_in;
        g_hook = fn;
        *original = reinterpret_cast<void*>(target);
        *out = 77;
        return KILN_OK;
    };
    g_assets.header = {sizeof g_assets, KILN_ASSETS_VERSION};
    g_assets.when_resources_ready = [](void(KILN_CALL * fn)(void*), void*) -> KilnResult { return g_ready = fn, KILN_OK; };
    g_inside.header = {sizeof g_inside, KILN_ASSETS_INTERNAL_VERSION};
    g_inside.registry_generation = [] { return g_generation; };
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        assert(std::string_view(name.ptr, name.len) == "visuals.figure_lines" && state == KILN_CAP_UNAVAILABLE);
        ++g_reports;
        g_reason = reason;
        g_text.assign(text.ptr, text.len);
        return KILN_OK;
    };
    KilnApi a{};
    a.size = sizeof a;
    a.log = [](KilnOwner, int32_t, KilnStr t) { g_log.append(t.ptr, t.len).push_back('\n'); };
    a.side = []() -> uint32_t { return is("server") ? KILN_SIDE_SERVER : KILN_SIDE_CLIENT; };
    a.feature = [](KilnStr name) {
        const std::string_view n(name.ptr, name.len);
        return n == "qualified/visuals.figure_lines" ? !is("unknown") : !is("held");
    };
    a.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        if (n == "models/Chain2Init") return *out = reinterpret_cast<uintptr_t>(&game_makes_lines), KILN_OK;
        const auto it = g_places.find(n);
        if (it == g_places.end() || (is("missing") && n == "models/ChainMoveGuard")) return KILN_ERR_NOT_FOUND;
        return *out = reinterpret_cast<uintptr_t>(it->second), KILN_OK;
    };
    a.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const std::map<std::string, int64_t> all = {
            {"models/inst.lines", offsetof(Model, records)}, {"models/inst.line_count", offsetof(Model, count)},
            {"models/inst.line_record_bytes", 0x90},         {"models/render.line_queue", offsetof(Scene, queue)},
            {"models/render.line_pool", offsetof(Scene, pool)}, {"models/pool.free", offsetof(Pool, free)},
            {"models/pool.room", offsetof(Pool, room)}};
        return *out = all.at(std::string(name.ptr, name.len)), KILN_OK;
    };
    a.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_HOOKS_INTERNAL_SERVICE) return is("no_writer") ? nullptr : &g_writer;
        if (n == KILN_HOOKS_SERVICE) return &g_hooks;
        if (n == KILN_ASSETS_SERVICE) return &g_assets;
        if (n == KILN_ASSETS_INTERNAL_SERVICE) return &g_inside;
        if (n == KILN_CAPS_SERVICE) return &g_caps;
        return nullptr;
    };
    return a;
}

void nothing_changed(uint32_t reason, const char* text) {
    assert(g_patches == 0 && !g_ready && g_hooks_in == 0);
    assert(g_reports == 1 && g_reason == reason && g_text.find(text) != std::string::npos && times("keeps the game's room") == 1);
}

}  // namespace

int main(int argc, char** argv) {
    assert(argc == 2);
    g_scenario = argv[1];
    int row = 0;
    for (const kfl::Site& s : kfl::kGuards) lay(s, row++);
    lay(kfl::kRoom, row);
    std::memcpy(g_file, g_code, sizeof g_code);
    if (is("conflict")) *g_places.at("models/ChainReadGuard") = 0xcc;
    if (is("room_taken")) *g_places.at("models/FigureLineBlocks") = 3;
    if (is("no_mods")) g_generation = 1;
    static const KilnApi api = api_setup();
    kfl::lines_init(&api, 7);
    kfl::lines_ready();

    if (is("server") || is("held")) assert(g_patches == 0 && g_reports == 0 && g_log.empty() && !g_ready);  // the core's row says why
    else if (is("unknown")) nothing_changed(KILN_CAP_REASON_SYMBOL_MISSING, "not measured");
    else if (is("missing")) nothing_changed(KILN_CAP_REASON_SYMBOL_MISSING, "models/ChainMoveGuard");
    else if (is("conflict")) nothing_changed(KILN_CAP_REASON_CONFLICT, "models/ChainReadGuard reads 0xcc");
    else if (is("no_writer")) nothing_changed(KILN_CAP_REASON_SERVICE_MISSING, "kiln.hooks");
    else if (is("room_taken")) {
        assert(guards_in() && g_patches == 7 && *g_places.at("models/FigureLineBlocks") == 3);
        assert(g_reports == 1 && g_reason == KILN_CAP_REASON_CONFLICT && g_text.find("left out safely") != std::string::npos && g_ready);
    } else {
        assert(guards_in() && changed(kfl::kRoom) && g_patches == 8 && g_reports == 0 && times("room for 256") == 1 && g_ready);
        assert(g_hooks_in == 0);  // not before the mods' files are known
        g_ready(nullptr);
        assert(g_hooks_in == (is("no_mods") ? 0 : 1));
    }
    if (is("full")) {
        const auto made = reinterpret_cast<uint8_t (*)(void*, void*)>(g_hook);
        Pool pool{{}, 4, 256};
        Scene scene{{}, &pool, nullptr};
        std::vector<uint32_t> records(8 * 0x24);
        Model model{{}, records.data(), 4};
        const std::string before = g_log;
        assert(made(&scene, &model) == 1 && g_log == before);  // the last four places
        model.count = 7;
        assert(made(&scene, &model) == 1);
        assert(times("wants at least 263 swinging lines") == 1 && times("and has room for 256") == 1);
        const std::string after = g_log;
        assert(made(&scene, &model) == 1 && g_log == after);  // once
    }
    std::printf("figure_lines_service_test %s: PASS\n", argv[1]);
    return 0;
}
