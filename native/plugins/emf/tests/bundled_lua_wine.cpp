// SPDX-License-Identifier: MIT
// Headless boot of the production kiln-emf plugin with fake core services. No game, world, or engine hooks.
#include <windows.h>
#include <cstdlib>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>
#include <string>
#include <string_view>

#include "bundled_lua.h"
#include "kiln_api.h"
#include "services/kiln_profile.h"
#include "services/kiln_types.h"
#include "../lua/src/lua_host/library_api.h"

namespace {
std::string game, kiln, logs, config, state, script, sep_lua;
std::string_view mode;
std::string boot_log;
std::mutex log_lock;
const char* smoke = "bundled-lua-smoke-ran";

std::string utf8(const std::wstring& text) {
    const int n = WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    std::string out(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), n, nullptr, nullptr);
    return out;
}

std::string read_text(const std::filesystem::path& p) {
    std::ifstream in(p, std::ios::binary);
    if (!in) return {};
    std::ostringstream ss;
    ss << in.rdbuf();
    return ss.str();
}

KilnStr kstr(std::string_view s) { return {s.data(), s.size()}; }

bool is_profile_mode() {
    return mode == "profile" || mode == "profile-old-separate" || mode == "profile-off-separate" ||
           mode == "profile-newer-separate" || mode == "profile-older-separate" || mode == "profile-unknown-separate" ||
           mode == "profile-mismatch-with-dropin" || mode == "dedicated-old-separate";
}

KilnProfileApi profile{
    .header = {sizeof(KilnProfileApi), KILN_PROFILE_VERSION},
    .mode = []() -> uint32_t {
        if (mode == "no-mods") return KILN_PROFILE_NO_MODS;
        if (mode == "invalid") return KILN_PROFILE_INVALID;
        return is_profile_mode() ? KILN_PROFILE_ACTIVE : KILN_PROFILE_LEGACY;
    },
    .count = [](uint32_t kind) -> uint32_t {
        if (kind != KILN_PROFILE_KIND_EMF) return 0;
        if (mode == "profile") return 1;
        if (is_profile_mode()) return 2;
        return 0;
    },
    .get = [](uint32_t kind, uint32_t index, KilnProfileMod* row) -> KilnResult {
        if (kind != KILN_PROFILE_KIND_EMF) return KILN_ERR_NOT_FOUND;
        if (mode == "profile" && index == 0) {
            *row = {sizeof(KilnProfileMod), kind, kstr("lua-smoke"), kstr("1.0.0"), kstr(script), 1, 0};
            return KILN_OK;
        }
        if (is_profile_mode()) {
            if (index == 0) {
                const uint32_t en = mode == "profile-off-separate" ? 0u : 1u;
                static const char* const same = std::getenv("KILN_TEST_LUA_VERSION");  // the bundled host's
                const char* ver = mode == "profile-newer-separate" ? "1.99.0"
                                : mode == "profile-unknown-separate" && same ? same
                                : mode == "profile-older-separate" ? "1.33.0"
                                                                   : "1.43.0";
                *row = {sizeof(KilnProfileMod), kind, kstr("lua"), kstr(ver), kstr(sep_lua), en, 0};
                return KILN_OK;
            }
            if (index == 1) {
                *row = {sizeof(KilnProfileMod), kind, kstr("lua-smoke"), kstr("1.0.0"), kstr(script), 1, 0};
                return KILN_OK;
            }
        }
        return KILN_ERR_NOT_FOUND;
    },
    .dropins = []() -> uint32_t {
        return (mode == "legacy" || mode == "profile-mismatch-with-dropin") ? 1u << KILN_PROFILE_KIND_EMF : 0;
    },
    .config_dir = []() { return kstr(config); },
};

// Minimal fake kiln.types reporting the current game's PlayerState size (104 bytes) so kiln-emf can catch
// stale pre-update lua.dll copies (compiled for 96-byte PlayerState) before LoadLibraryExW.
struct FakeTypeTag {
    const char* name;
    const char* qualified;
    uint32_t hash;
    uint32_t size;
};
constexpr FakeTypeTag kPlayerState{"PlayerState", "keen::ecs::PlayerState",
                                   kemf::bundled_lua::fnv1a_32("keen::ecs::PlayerState"), 104};

KilnTypesApi types{
    .header = {sizeof(KilnTypesApi), KILN_TYPES_VERSION},
    .status = nullptr,
    .type_count = nullptr,
    .type_at = nullptr,
    .type_by_hash = [](uint32_t hash) -> const KilnType* {
        if (hash == kPlayerState.hash) return reinterpret_cast<const KilnType*>(&kPlayerState);
        return nullptr;
    },
    .type_by_name = nullptr,
    .type_info = [](const KilnType* t, KilnTypeInfo* out) -> KilnResult {
        if (!t || !out || out->size < sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
        const auto* tag = reinterpret_cast<const FakeTypeTag*>(t);
        out->name = kstr(tag->name);
        out->qualified_name = kstr(tag->qualified);
        out->hash = tag->hash;
        out->type_size = tag->size;
        return KILN_OK;
    },
};

int fail(const char* why) {
    std::fprintf(stderr, "EMF Lua bootstrap: %s (Windows error %lu)\n", why, GetLastError());
    return 1;
}
}  // namespace

int main(int argc, char** argv) {
    if (argc != 3)
        return fail("usage: <mode> <ignored|runs|bundled-skips|bundled-skips-rejects|separate-runs|separate-kept|separate-forced>");
    mode = argv[1];
    const std::string_view expect = argv[2];
    if (expect != "ignored" && expect != "runs" && expect != "bundled-skips" && expect != "bundled-skips-rejects" &&
        expect != "separate-runs" && expect != "separate-kept" && expect != "separate-forced")
        return fail("invalid expectation");
    const bool expect_bundled = expect == "runs" || expect == "bundled-skips" || expect == "bundled-skips-rejects";
    const bool expect_lua_loaded = expect != "ignored";
    const bool expect_script_runs = expect_lua_loaded && expect != "bundled-skips-rejects";

    wchar_t exe[MAX_PATH];
    const DWORD n = GetModuleFileNameW(nullptr, exe, MAX_PATH);
    if (!n || n == MAX_PATH) return fail("test executable path unavailable");
    const auto root = std::filesystem::path(std::wstring(exe, n)).parent_path();
    if (mode == "own-emf" && !LoadLibraryW((root / L"emf_core.dll").c_str())) return fail("stand-in EMF loader did not load");
    game = utf8(root.wstring());
    kiln = game + "\\kiln";
    logs = kiln + "\\logs";
    config = kiln + "\\config";
    state = kiln + "\\state";
    script = game + "\\emf\\mods\\lua-smoke";
    sep_lua = game + "\\lib-lua";

    static const KilnServiceHeader* libraries = nullptr;
    static KilnWorldEventFn world_cb = nullptr;
    static void* world_user = nullptr;
    KilnApi api{};
    api.register_service = [](KilnOwner, KilnStr name, const void* table) -> KilnResult {
        if (std::string_view(name.ptr, name.len) == "kiln.emf.libraries")
            libraries = static_cast<const KilnServiceHeader*>(table);
        return KILN_OK;
    };
    api.size = sizeof api;
    api.abi_version = KILN_ABI_VERSION;
    api.side = []() -> uint32_t {
        return (mode == "dedicated" || mode == "dedicated-old-separate") ? KILN_SIDE_SERVER : KILN_SIDE_CLIENT;
    };
    api.log = [](KilnOwner, int32_t, KilnStr s) {
        std::lock_guard lock(log_lock);
        std::printf("%.*s\n", static_cast<int>(s.len), s.ptr);
        boot_log.append(s.ptr, s.len).push_back('\n');
    };
    api.path = [](int32_t kind, char* out, size_t cap, size_t* len) -> KilnResult {
        const std::string* p = nullptr;
        switch (kind) {
        case KILN_PATH_GAME: p = &game; break;
        case KILN_PATH_KILN: p = &kiln; break;
        case KILN_PATH_LOGS: p = &logs; break;
        case KILN_PATH_CONFIG: p = &config; break;
        case KILN_PATH_STATE: p = &state; break;
        default: return KILN_ERR_NOT_FOUND;
        }
        *len = p->size();
        if (*len > cap) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(out, p->data(), *len);
        return KILN_OK;
    };
    api.owner_create = [](KilnStr) -> KilnOwner { static KilnOwner next = 1; return ++next; };
    api.owner_revoke = [](KilnOwner) {};
    api.build_info = [](KilnBuildInfo*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.feature = [](KilnStr) { return false; };
    api.service = [](KilnStr s, uint32_t) -> const void* {
        const std::string_view name(s.ptr, s.len);
        if (name == KILN_PROFILE_SERVICE) return &profile;
        if (name == KILN_TYPES_SERVICE) return &types;
        return nullptr;
    };
    api.symbol = [](KilnStr, uintptr_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.constant = [](KilnStr, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.subscribe_tick = [](KilnOwner, int32_t, KilnTickFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void* user, KilnHandle*) -> KilnResult {
        world_cb = fn;
        world_user = user;
        return KILN_OK;
    };
    api.subscribe_world_tick = [](KilnOwner, uint32_t, int32_t, KilnTickFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    api.session = [](KilnSessionInfo* s) -> KilnResult {
        s->lifecycle = mode == "no-stop" ? 0 : 1;
        return KILN_OK;
    };
    api.server_world = []() -> uintptr_t { return 0; };
    api.world = [](uint32_t) -> uintptr_t { return 0; };

    const HMODULE plugin = LoadLibraryW((root / L"kiln/plugins/kiln-emf.dll").c_str());
    if (!plugin) return fail("kiln-emf did not load");
    const auto start = reinterpret_cast<KilnPluginMainFn>(GetProcAddress(plugin, "kiln_plugin_main"));
    KilnPluginInfo info{.size = sizeof(KilnPluginInfo)};
    if (!start || start(&api, 1, &info) != KILN_OK || !info.on_ready) return fail("kiln-emf did not register");
    info.on_ready(info.user);
    const auto said = [](const char* text) {
        std::lock_guard lock(log_lock);
        return boot_log.find(text) != std::string::npos;
    };
    const auto loaded_lua = GetModuleHandleW(L"lua.dll");
    const emf::lua::LibraryApi* lib = nullptr;
    uint64_t pre_unload_srv = 0, pre_unload_cli = 0;
    if (expect_bundled && loaded_lua && GetProcAddress(loaded_lua, "kiln_emf_libraries_v1")) {
        if (!libraries || libraries->size != sizeof(emf::lua::LibraryApi) || libraries->version != 1)
            return fail("Lua libraries table missing");
        lib = reinterpret_cast<const emf::lua::LibraryApi*>(libraries);
        if (!lib->self || !lib->reset || !lib->epoch || !lib->offer || !lib->retire || !lib->take || !lib->reply || !lib->publish)
            return fail("Lua libraries table has null function pointer");
        if (!world_cb) return fail("kiln-emf did not subscribe world events");
        const uint64_t e0 = lib->epoch(lib->self, KILN_WORLD_SERVER);
        const uint64_t c0 = lib->epoch(lib->self, KILN_WORLD_CLIENT);
        if (e0 != 1 || c0 != 1) return fail("unexpected initial library epochs");
        KilnWorldEvent ev{.size = sizeof(KilnWorldEvent), .event = KILN_WORLD_STARTED, .kind = KILN_WORLD_SERVER, .session = 1, .world = 0};
        world_cb(&ev, world_user);
        const uint64_t e1 = lib->epoch(lib->self, KILN_WORLD_SERVER);
        if (e1 != e0 + 1) return fail("KILN_WORLD_STARTED did not reset server library epoch");
        const char probe_name[] = "smoke:api.ping";
        const uint64_t ep = lib->offer(lib->self, KILN_WORLD_SERVER, e1, {probe_name, sizeof(probe_name) - 1}, 1, 0);
        if (ep == 0) return fail("offer on registered kiln.emf.libraries failed");
        // The save thread runs, and kiln-emf flushes it when the server world stops: a normal exit on native Windows
        // calls no on_unload.
        const bool stops = mode != "no-stop";
        if (said("the Lua mods' saved data is written on the Lua host's own thread") != stops) return fail("wrong save thread policy");
        if (!stops && !said("world stops are unavailable")) return fail("missing synchronous fallback");
        ev.event = KILN_WORLD_STOPPING;
        world_cb(&ev, world_user);
        if (said("the server world stops; the Lua mods' saved data is on the disk") != stops) return fail("unexpected world flush policy");
        pre_unload_srv = lib->epoch(lib->self, KILN_WORLD_SERVER);
        pre_unload_cli = lib->epoch(lib->self, KILN_WORLD_CLIENT);
        if (pre_unload_srv != e1 + 1 || pre_unload_cli != c0) return fail("KILN_WORLD_STOPPING did not reset only server epoch");
    } else if (!expect_bundled && libraries) {
        return fail("Lua libraries published without the bundled runtime");
    }
    if (info.on_unload) info.on_unload(info.user);
    if (lib) {
        if (lib->epoch(lib->self, KILN_WORLD_SERVER) <= pre_unload_srv ||
            lib->epoch(lib->self, KILN_WORLD_CLIENT) <= pre_unload_cli)
            return fail("on_unload did not reset both server and client library epochs");
        if (said("the game ends; the Lua mods' saved data is on the disk") != (mode != "no-stop")) return fail("unexpected game exit flush policy");
    }

    std::lock_guard lock(log_lock);
    const auto lua = GetModuleHandleW(L"lua.dll");
    if (!expect_lua_loaded && lua) return fail("unexpectedly mapped lua.dll");
    if (expect_lua_loaded && !lua) return fail("lua.dll did not map");
    if (expect_script_runs != (boot_log.find(smoke) != std::string::npos)) return fail("unexpected Lua script result");
    const bool loaded_as_bundled = boot_log.find("bundled): loaded") != std::string::npos;
    if (expect_bundled != loaded_as_bundled) return fail(expect_bundled ? "Lua did not load as a bundled mod" : "bundled Lua loaded when separate was expected");
    // Invariant: nothing may load two Lua hosts or load one twice.
    size_t lua_loads = 0;
    for (size_t pos = 0; (pos = boot_log.find("lua 1.", pos)) != std::string::npos; pos += 6) {
        const size_t eol = boot_log.find('\n', pos);
        const std::string_view line(boot_log.data() + pos, (eol == std::string::npos ? boot_log.size() : eol) - pos);
        if (line.find("): loaded in ") != std::string::npos) ++lua_loads;
    }
    if (expect_lua_loaded && lua_loads != 1) return fail("expected exactly 1 loaded lua host");
    if (!expect_lua_loaded && lua_loads != 0) return fail("unexpected loaded lua host");

    const std::string emf_json = read_text(root / L"kiln/state/emf.json");
    if (expect == "runs") {
        if (boot_log.find("EMF Lua host:") != std::string::npos) return fail("unexpected EMF Lua host warning");
        if (emf_json.find("\"luaHost\"") != std::string::npos) return fail("unexpected luaHost entry in emf.json");
    } else if (expect == "bundled-skips" || expect == "bundled-skips-rejects") {
        if (boot_log.find("EMF Lua host: skipped separate") == std::string::npos) return fail("missing skipped-separate warning line");
        if (emf_json.find("\"bundled-skipped-separate\"") == std::string::npos) return fail("missing bundled-skipped-separate in emf.json");
        if (mode == "profile-old-separate" || mode == "dedicated-old-separate") {
            if (boot_log.find("PlayerState (96 vs game 104)") == std::string::npos) return fail("missing PlayerState mismatch reason");
        }
    } else if (expect == "separate-runs") {
        if (boot_log.find("EMF Lua host: using separate") == std::string::npos) return fail("missing separate-used log line");
        if (emf_json.find("\"separate-used\"") == std::string::npos) return fail("missing separate-used in emf.json");
    } else if (expect == "separate-kept") {
        if (boot_log.find("EMF Lua host: keeping separate") == std::string::npos) return fail("missing separate-kept log line");
        if (emf_json.find("\"separate-kept\"") == std::string::npos) return fail("missing separate-kept in emf.json");
    } else if (expect == "separate-forced") {
        if (boot_log.find("EMF Lua host: using separate") == std::string::npos) return fail("missing separate-forced log line");
        if (boot_log.find("emf.luaHost") == std::string::npos) return fail("missing kiln.json override mention in log");
        if (emf_json.find("\"separate-forced\"") == std::string::npos) return fail("missing separate-forced in emf.json");
    }
    std::puts("PASS: bundled EMF Lua bootstrap");
    return 0;
}
