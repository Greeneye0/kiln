// lua: the EMF mod that runs Lua mods (emf/mods/<id>/mod.json with "main": "main.lua"). Built only on the public API:
// everything it does goes through src/lua_host (one Lua state per script mod, protected calls, live reload).
// Console: lua.status (every script mod and its state), lua.reload (check the files now), lua.perf (each script mod's
// time per world step since the last lua.perf).
#include <windows.h>

#include <string>

#include "emf/emf.hpp"
#include "lua_host/host.h"
#include "lua_host/saves_api.h"
#include "lua_host/start_mark.h"
#include "lua_host/wheel_api.h"
#include "lua_host/window_api.h"

namespace {
constexpr const char* kMod = "lua";
emf::lua::Host* g_host = nullptr;  // lives for the process (mods are never unloaded)

std::wstring mods_dir() {
    wchar_t exe[MAX_PATH];
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    std::wstring d(exe);
    return d.substr(0, d.find_last_of(L"\\/")) + L"\\emf\\mods";
}
}  // namespace

extern "C" __declspec(dllexport) bool emf_mod_load(const EmfApi* api) {
    if (!emf::init(api)) return false;
    if (!emf::has_v17()) {  // emf::init refuses an older core already (lua.dll is built against v17)
        EMF_LOG(kMod, "needs EMF API v17 or newer");
        return false;
    }
    g_host = new emf::lua::Host(api, mods_dir());
    g_host->load_all();  // script mods run now; their events and programs are registered before the first world
    emf::on_tick([](emf::World w) { g_host->tick(w.raw()); });
    emf::add_command("lua.status", ": every Lua mod and whether it runs", [](emf::World, const std::vector<std::string>&) {
        for (const auto& id : g_host->ids()) EMF_REPLY("%s: %s", id.c_str(), g_host->status(id).c_str());
        EMF_REPLY("%zu Lua mod(s)", g_host->script_count());
    });
    emf::add_command("lua.perf", ": how long each Lua mod took per world step since the last lua.perf",
                     [](emf::World, const std::vector<std::string>&) {
                         double seconds = 0;
                         const auto lines = g_host->perf_report(&seconds);
                         EMF_REPLY("lua.perf: the last %.1f s, per world step (counted again from now):", seconds);
                         if (lines.empty()) EMF_REPLY("  no Lua mod ran in a world step meanwhile");
                         for (const auto& l : lines) EMF_REPLY("  %s", l.c_str());
                     });
    emf::add_command("lua.reload", ": reload the Lua mods whose files changed (this also happens every second)",
                     [](emf::World, const std::vector<std::string>&) {
                         g_host->check_reload_now();
                         EMF_REPLY("checked");
                     });
    EMF_LOG(kMod, "ready: %zu Lua mod(s)", g_host->script_count());
    return true;
}

// Optional Kiln-only table. The normal EMF load entry point and the upstream EmfApi layout are unchanged.
extern "C" __declspec(dllexport) const emf::lua::LibraryApi* kiln_emf_libraries_v1() {
    return g_host ? g_host->library_api() : nullptr;
}

// Optional Kiln-only table the other way: kiln-emf hands its wheel with sub-entries in, before emf_mod_load.
// kiln.emf.window v1 (lua_host/window_api.h): kiln-emf's table for windows in the game's look, set the same way.
extern "C" __declspec(dllexport) void kiln_emf_window_v1(const emf::lua::WindowLookApi* api) {
    emf::lua::g_window_look.store(api, std::memory_order_release);
}

// kiln.emf.start_mark v1 (lua_host/start_mark.h): Kiln's crash guard around each script's load, set the same way.
extern "C" __declspec(dllexport) void kiln_emf_start_mark_v1(const emf::lua::StartMarkApi* api) {
    emf::lua::g_start_mark.store(api, std::memory_order_release);
}

extern "C" __declspec(dllexport) void kiln_emf_wheel_v1(const emf::lua::WheelTreeApi* api) {
    emf::lua::g_wheel_tree.store(api, std::memory_order_release);
}

// Kiln only too (saves_api.h): the thread for the Lua mods' saved data, and its flushes. Nothing may escape a C call; a
// flush that could not run counts as one file that is not on the disk.
extern "C" __declspec(dllexport) const emf::lua::SavesApi* kiln_emf_saves_v1() {
    using emf::lua::Host;
    if (!g_host) return nullptr;
    static const emf::lua::SavesApi table{
        sizeof(emf::lua::SavesApi), 1, g_host,
        [](void* host) -> int32_t {
            try {
                return static_cast<Host*>(host)->start_saves() ? 1 : 0;
            } catch (...) {
                return 0;
            }
        },
        [](void* host, uint32_t timeout_ms) -> uint32_t {
            try {
                return static_cast<uint32_t>(static_cast<Host*>(host)->flush_saves(timeout_ms, true));
            } catch (...) {
                return 1;
            }
        },
        [](void* host, uint32_t timeout_ms) -> uint32_t {
            try {
                return static_cast<uint32_t>(static_cast<Host*>(host)->stop_saves(timeout_ms));
            } catch (...) {
                return 1;
            }
        }};
    return &table;
}
