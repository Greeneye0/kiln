// SPDX-License-Identifier: MIT
// kiln-emf.dll: a Kiln plugin (<game>/kiln/plugins/) that loads unmodified EMF mods (EMF 0.3.3 to 0.6.20, EmfApi v48) on Kiln's
// services. In on_ready, after every service is up and before the game's entry point:
//   1. always host EMF mods: Kiln never chains EMF's own loader;
//   2. find the mods (the active profile's "emf" entries through kiln.profile, and <game>/emf/mods);
//   3. decide each mod (switch, API version, side, dependencies) and order them by their dependencies;
//   4. LoadLibraryExW + emf_mod_load(&table) under a fault guard (never FreeLibrary);
//   5. register what the mods asked for (event programs, chat), subscribe the world ticks;
//   6. write <state>/emf.json (status of every mod, unsupported calls).
// Docs: docs/kiln/emf.md (users), docs/re/emf-compat.md (mapping and evidence).
#include <algorithm>
#include <chrono>

#include <cstdio>

#include "emf_internal.h"
#include "lua_libraries.h"
#include "game_functions/common.g.h"
#include "../../../core/src/boot_with_chain.h"
#include "../../../core/src/emf_loader.h"
#include "canvas_host.h"
#include "canvas_service.h"
#include "mod_cost.h"
#include "nlohmann/json.hpp"
#include "hud_service.h"
#include "settings_service.h"
#include "window_service.h"
#include "slow_parts.h"

#include <map>

#include <psapi.h>

namespace kemf {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
uint32_t g_side = KILN_SIDE_SERVER;
Services S;
Paths P;
thread_local Context t_ctx;
std::string g_stepped_aside;

std::string unsupported_json();
std::string unsupported_reason(std::string_view id);
std::string calls_json();
std::string aliases_json();
std::string commands_json();

namespace {

std::atomic<bool> g_dirty{true};
std::atomic<size_t> g_loaded_mods{0};  // loaded EMF mods: gates per-tick dispatch, marker polling, emf.json refresh
SlowParts g_pre_parts;      // the server world's Pre, by part (a line when it takes over 100 ms)
uint64_t g_last_status = 0;
uint64_t g_steps = 0;
uint64_t g_last_cost = 0;
std::mutex g_cost_mutex;                      // g_costs: the tick thread updates, write_status reads (any thread)
std::map<const Mod*, CostReporter> g_costs;  // mod_cost.h: each loaded mod's cost over the last minute

CostSample cost_sample(const Mod& m) {
    CostSample s;
    s.steps = g_steps;
    s.tick_ns = m.tick_ns.load(std::memory_order_relaxed);
    s.reads = m.api_reads.load(std::memory_order_relaxed);
    s.scans = m.api_scans.load(std::memory_order_relaxed);
    s.scan_entities = m.api_scan_entities.load(std::memory_order_relaxed);
    s.scan_ns = m.api_scan_ns.load(std::memory_order_relaxed);
    return s;
}

// Once a minute on the server world's Pre: each loaded mod's cost per step; a line for a mod over 2 ms (mod_cost.h).
void mod_costs_minute(uint64_t now) {
    for (const auto& m : g_mods) {
        if (m->status != EMF_MOD_LOADED) continue;
        std::optional<CostLine> line;
        {
            std::lock_guard lock(g_cost_mutex);
            line = g_costs[m.get()].minute(m->id, cost_sample(*m), now);
        }
        if (line) logf(line->warn ? KILN_LOG_WARN : KILN_LOG_INFO, "%s", line->text.c_str());
    }
}

std::filesystem::path api_path(int32_t kind) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(kind, buf, sizeof buf, &n) != KILN_OK) return {};
    return std::filesystem::path(to_wide(std::string_view(buf, n)));
}

template <class T>
const T* service(const char* name, uint32_t version) {
    const auto* t = static_cast<const T*>(g_api->service(kstr(name), version));
    if (t && t->header.size < sizeof(KilnServiceHeader)) return nullptr;
    return t;
}

// An EMF module in this process: emf_core.dll, or EMF's loader (dinput8.dll exporting emf_loader_identity).
std::string emf_in_process() {
    if (HMODULE h = GetModuleHandleW(L"emf_core.dll")) {
        wchar_t p[MAX_PATH] = L"";
        GetModuleFileNameW(h, p, MAX_PATH);
        return "EMF's core is loaded (" + to_utf8(p) + ")";
    }
    HMODULE mods[1024];
    DWORD needed = 0;
    if (!K32EnumProcessModules(GetCurrentProcess(), mods, sizeof mods, &needed)) return {};
    const DWORD n = std::min<DWORD>(needed / sizeof(HMODULE), 1024);
    for (DWORD i = 0; i < n; ++i) {
        if (GetProcAddress(mods[i], "emf_loader_identity") || GetProcAddress(mods[i], "emf_core_start")) {
            wchar_t p[MAX_PATH] = L"";
            GetModuleFileNameW(mods[i], p, MAX_PATH);
            return "EMF's loader is loaded (" + to_utf8(p) + "), it starts EMF and its mods";
        }
    }
    return {};
}

// ---------------------------------------------------------------------------------------------- ticks ---------
void KILN_CALL on_post(const KilnTickInfo* tick, void*) {
    const uint32_t kind = tick ? tick->world_kind : KILN_WORLD_SERVER;
    EmfWorld* w = world_of_kind(kind);
    if (!w) return;
    if (g_loaded_mods.load(std::memory_order_relaxed) == 0) {
        if (kind == KILN_WORLD_SERVER) {
            // Built-in emf/mods join check (covers EML content packs too) and built-in EMF commands run without EMF mods.
            net_after_step(w, static_cast<uint8_t>(kind));
            commands_after_step(w, static_cast<uint8_t>(kind));
        }
        return;
    }
    dispatch_after_step(w, static_cast<uint8_t>(kind));
}

void KILN_CALL on_world_post(const KilnTickInfo* tick, void* user) {
    const auto kind = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(user));
    (void)tick;
    EmfWorld* w = world_of_kind(kind);
    if (!w) return;
    if (g_loaded_mods.load(std::memory_order_relaxed) == 0) {
        // Keep the built-in emf/mods join check running on client worlds even with zero EMF mods loaded.
        if (kind == KILN_WORLD_CLIENT) net_after_step(w, static_cast<uint8_t>(kind));
        return;
    }
    dispatch_after_step(w, static_cast<uint8_t>(kind));
}

void KILN_CALL on_pre(const KilnTickInfo*, void*) {
    ++g_steps;
    dispatch_server_pre();
}

void lua_saves_left(uint32_t files, const char* when) {
    if (files)
        logf(KILN_LOG_WARN, "disk: %s, and %u file(s) of the Lua mods' saved data are not on the disk yet (it is slow, or refuses "
                            "them); they are tried until the game has ended", when, files);
    else
        logf(KILN_LOG_DEBUG, "disk: %s; the Lua mods' saved data is on the disk", when);
}

void KILN_CALL on_world_event(const KilnWorldEvent* e, void*) {
    if (!e || e->kind >= KILN_WORLD_KINDS) return;
    if (e->event == KILN_WORLD_STARTED || e->event == KILN_WORLD_STOPPING) reset_libraries(e->kind);
    if (e->event == KILN_WORLD_STARTED) {
        if (e->kind == KILN_WORLD_SERVER) saves_world_started(e->session);
        net_world_started(static_cast<uint8_t>(e->kind));
        if (e->kind == KILN_WORLD_SERVER) { components_world_started(); terrain_world_started(); orders_world_started(); paths_world_started(); ground_world_started(); }
        windows_world_started(static_cast<uint8_t>(e->kind));
        return;
    }
    if (e->event != KILN_WORLD_STOPPING) return;
    if (e->kind == KILN_WORLD_SERVER) saves_world_stopping();
    net_world_stopping(static_cast<uint8_t>(e->kind));
    if (e->kind == KILN_WORLD_SERVER) {
        terrain_world_stopping();
        orders_world_stopping();
        paths_world_stopping();
        ground_world_stopping();
        villagers_world_stopping();
        buffs_world_stopping();
        environment_hits_world_stopping();
        events_world_stopping();
        components_world_stopping();
        // Close this world's Lua saves and give queued files time to finish. On native Windows a plugin's
        // on_unload is off by default (kiln_api.h).
        if (const auto* saves = lua_saves.load(std::memory_order_acquire))
            lua_saves_left(saves->flush(saves->self, 5000), "the server world stops");
    }
    if (e->kind == KILN_WORLD_CLIENT) events_world_stopping(EMF_WORLD_CLIENT);  // the client world's relays (0.2.0-dev.29)
    commands_world_stopping(static_cast<uint8_t>(e->kind));  // Kiln.Chat's queued runs end refused
    windows_world_stopping(static_cast<uint8_t>(e->kind));
    map_world_stopping(static_cast<uint8_t>(e->kind));
    markers_world_stopping(static_cast<uint8_t>(e->kind));  // v33: that world's markers of every mod (0.2.0-dev.31.13)
    canvas_world_stopping(static_cast<uint8_t>(e->kind));   // v35: the map canvases (after the fog and the markers they show)
}

void KILN_CALL on_ready(void*) {
    io_start();  // the disk thread: no file work on the world's tick
    // paths
    P.game = api_path(KILN_PATH_GAME);
    P.kiln = api_path(KILN_PATH_KILN);
    P.logs = api_path(KILN_PATH_LOGS);
    P.emf = P.game / L"emf";
    S.profile = service<KilnProfileApi>(KILN_PROFILE_SERVICE, 1);
    P.config = api_path(KILN_PATH_CONFIG);  // an older core: INVALID_ARGUMENT -> fall back below
    if (S.profile && sv(S.profile->config_dir()).size()) P.config = std::filesystem::path(to_wide(sv(S.profile->config_dir())));
    if (P.config.empty()) P.config = P.kiln / L"config";
    P.state = api_path(KILN_PATH_STATE);
    if (P.state.empty()) {
        P.state = P.logs;
        P.state_is_logs = true;
    }

    // 1. Kiln always hosts EMF mods, even if an outside loader put EMF in the process.
    wchar_t refused[2]{};
    const bool emf_loader_present = (GetEnvironmentVariableW(kEmfChainNotice, refused, 2) == 1 && refused[0] == L'1') || !emf_in_process().empty();
    // EMF's own loader running next to Kiln all the same (kiln-core found it and said so in kiln.log, compat.cpp
    // note_emf_loader): its own notice, the mods stay hosted here
    const bool emf_loader_running = GetEnvironmentVariableW(kiln::emf_loader::kRunningVar, nullptr, 0) > 0;

    // services (in-core and DLL services are all published by now)
    kiln::gate::functions::bind_from(g_api);
    S.build = service<KilnBuildApi>(KILN_BUILD_SERVICE, 1);
    S.caps = service<KilnCapsApi>(KILN_CAPS_SERVICE, 1);
    S.world = service<KilnWorldApi>(KILN_WORLD_SERVICE, 1);
    S.client = service<KilnClientApi>(KILN_CLIENT_SERVICE, 1);
    S.hooks = service<KilnHooksApi>(KILN_HOOKS_SERVICE, 1);
    S.items = service<KilnItemsApi>(KILN_ITEMS_SERVICE, 1);
    S.content = service<KilnContentApi>(KILN_CONTENT_SERVICE, 1);
    S.spawn = service<KilnSpawnApi>(KILN_SPAWN_SERVICE, 1);
    S.chat = service<KilnChatApi>(KILN_CHAT_SERVICE, 1);
    S.players = service<KilnPlayersApi>(KILN_PLAYERS_SERVICE, 1);
    S.saves = service<KilnSavesApi>(KILN_SAVES_SERVICE, 1);
    S.settings = service<KilnSettingsApi>(KILN_SETTINGS_SERVICE, 1);
    S.combat = service<KilnCombatApi>(KILN_COMBAT_SERVICE, 1);
    S.ui = service<KilnUiApi>(KILN_UI_SERVICE, 1);
    S.progression = service<KilnProgressionApi>(KILN_PROGRESSION_SERVICE, 1);
    if (emf_loader_running) screen_note(kiln::emf_loader::kRunningText);  // kiln.log has kiln-core's line already
    else if (emf_loader_present) core_note("EMF's own loader is not needed: Kiln runs EMF mods itself");
    logf(KILN_LOG_INFO,
         "kiln-emf %s (EmfApi v%u, %zu bytes) on %s; services: world %d, items %d, content %d, spawn %d, chat %d, players %d, "
         "saves %d, settings %d, combat %d, client %d, ui %d, profile %d, progression %d; config %s, status %s",
         kPluginVersion, kEmfApiVersion, sizeof(EmfApi), g_side == KILN_SIDE_SERVER ? "the server" : "the client",
         !!S.world, !!S.items, !!S.content, !!S.spawn, !!S.chat, !!S.players, !!S.saves, !!S.settings, !!S.combat,
         !!S.client, !!S.ui, !!S.profile, !!S.progression, path_utf8(P.config / L"emf").c_str(), path_utf8(P.state / L"emf.json").c_str());

    // 2-4. find, decide, order, load
    const EmfApi* table = api_table();
    net_on_ready();  // before commands: marked protocol lines never reach commands or on_chat
    commands_on_ready();  // before the mods: on_chat in emf_mod_load needs to know whether chat lines arrive
    discover_mods();
    diff_on_ready();  // binds kiln.types (for Lua host layout checks) and diff attribution (G5b), before prepare/load
    prepare_mods();  // switches, owners, and bundled vs separate EMF Lua host selection, before bounds and load
    settings_bounds_on_ready();  // the packages' widened settings bounds as their difficulty layers, before the stage (G5b)
    load_mods(table);
    settings_service_sync(true);

    size_t loaded = 0;
    for (const auto& m : g_mods) loaded += m->status == EMF_MOD_LOADED;
    g_loaded_mods.store(loaded, std::memory_order_release);
    markers_on_ready(loaded > 0);

    // 5. what the mods registered (components first: its E-prompt listener is an event registration; the on_hit
    // relay only when an EMF mod is loaded, v31)
    components_on_ready();
    if (loaded > 0) doors_on_ready();
    hits_on_ready(loaded > 0);
    players_on_ready(loaded > 0);  // v28: the EntityDiedEvent / HitEvent relays of on_player
    events_on_ready();
    hits_after_ready();
    players_after_ready();
    game_on_ready();
    hud_on_ready();
    install_ticks();

    logf(KILN_LOG_INFO, "kiln-emf: %zu of %zu EMF mod(s) loaded", loaded, g_mods.size());
    write_status();
}

void KILN_CALL on_unload(void*) {
    // First, before anything here can take up its time (3 s): the Lua mods' data is a player's. Normally there is nothing
    // left to write since the server world stopped.
    const uint64_t unload_start = now_ms();
    if (const auto* saves = lua_saves.exchange(nullptr)) lua_saves_left(saves->stop(saves->self, 2000), "the game ends");
    terrain_shutdown();
    reset_libraries(KILN_WORLD_SERVER);
    reset_libraries(KILN_WORLD_CLIENT);
    lua_libraries.store(nullptr, std::memory_order_release);
    unbind_mod_keys();
    settings_service_sync(false);
    environment_hits_shutdown();
    doors_shutdown();
    hit_rules_shutdown();
    orders_shutdown();
    paths_shutdown();
    ground_shutdown();
    villagers_shutdown();
    net_shutdown();
    events_shutdown();
    program_hooks_shutdown();
    components_world_stopping();
    commands_world_stopping(KILN_WORLD_SERVER);
    map_shutdown();
    canvas_shutdown();  // the kiln.map canvases of the canvases' MAP commands
    windows_shutdown();
    write_status();
    // the last emf.json (on_unload's own limit is 3 s, and the Lua mods' data may have taken 2 s of it)
    io_stop(now_ms() - unload_start < 500 ? 2000 : 500);
}

}  // namespace

void install_ticks() {
    KilnHandle h = 0;
    const bool world_ok = g_api->subscribe_world(g_owner, &on_world_event, nullptr, &h) == KILN_OK;
    if (!world_ok) logf(KILN_LOG_WARN, "EMF world cleanup subscription failed");
    if (const auto* saves = lua_saves.load(std::memory_order_acquire)) {
        // subscribe_world can succeed with STARTED alone. Without STOPPING there may be no flush at all.
        KilnSessionInfo session{};
        session.size = sizeof session;
        if (!world_ok || !g_api->session || g_api->session(&session) != KILN_OK || !session.lifecycle) {
            lua_saves.store(nullptr, std::memory_order_release);
            logf(KILN_LOG_WARN, "disk: world stops are unavailable, so Lua mods' saved data is written on the world's step");
        } else if (!saves->start(saves->self)) {
            lua_saves.store(nullptr, std::memory_order_release);
            logf(KILN_LOG_WARN, "disk: the thread for the Lua mods' saved data did not start; it is written on the world's step");
        } else {
            logf(KILN_LOG_DEBUG, "disk: the Lua mods' saved data is written on the Lua host's own thread");
        }
    }
    const KilnResult a = g_api->subscribe_tick(g_owner, KILN_TICK_POST, &on_post, nullptr, &h);
    const KilnResult b = g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    if (a != KILN_OK || b != KILN_OK) logf(KILN_LOG_WARN, "server-world ticks unavailable (%d/%d): mods get no on_tick there", a, b);
    bool client_post_ok = false;
    if (g_side == KILN_SIDE_CLIENT) {
        const bool any_loaded = g_loaded_mods.load(std::memory_order_relaxed) > 0;
        for (uint32_t kind : {static_cast<uint32_t>(KILN_WORLD_CLIENT), static_cast<uint32_t>(KILN_WORLD_PREDICTION)}) {
            if (!any_loaded && kind == KILN_WORLD_PREDICTION) continue;
            const KilnResult r = g_api->subscribe_world_tick(g_owner, kind, KILN_TICK_POST, &on_world_post,
                                                              reinterpret_cast<void*>(static_cast<uintptr_t>(kind)), &h);
            if (r != KILN_OK) logf(KILN_LOG_WARN, "world kind %u ticks unavailable (%d)", kind, r);
            else if (kind == KILN_WORLD_CLIENT) client_post_ok = true;
        }
    }
    const auto* bridge = lua_libraries.load(std::memory_order_acquire);
    if (bridge && world_ok && a == KILN_OK && (g_side != KILN_SIDE_CLIENT || client_post_ok) &&
        g_api->size >= offsetof(KilnApi, register_service) + sizeof(void*) && g_api->register_service &&
        g_api->register_service(g_owner, kstr("kiln.emf.libraries"), bridge) != KILN_OK)
        logf(KILN_LOG_WARN, "EMF Lua library service is unavailable");
}

// The server world's Pre. Nothing here waits for the disk (0.2.0-dev.29.17): emf.json goes to the disk thread, and
// commands.txt is looked for there. The minute's emf.json refresh (the mods' tick times) is only for loaded mods; a
// change (a fault, an unsupported call) is written within 5 s either way. A Pre over 100 ms says which part took it.
void dispatch_server_pre() {
    g_pre_parts.begin(qpc_ns());
    terrain_server_pre();
    g_pre_parts.part("blocks", qpc_ns());
    buffs_server_pre();
    g_pre_parts.part("buffs", qpc_ns());
    net_server_pre();
    g_pre_parts.part("net", qpc_ns());
    game_server_pre(&g_pre_parts);
    commands_server_pre();
    g_pre_parts.part("commands", qpc_ns());
    const uint64_t now = now_ms();
    const bool any_loaded = g_loaded_mods.load(std::memory_order_relaxed) > 0;
    if (any_loaded && now - g_last_cost >= 60000) {
        g_last_cost = now;
        mod_costs_minute(now);
    }
    if ((g_dirty.load() && now - g_last_status > 5000) || (any_loaded && now - g_last_status > 60000)) {
        g_last_status = now;
        write_status();
    }
    g_pre_parts.part("status", qpc_ns());
    if (auto line = g_pre_parts.end(qpc_ns(), now))
        logf(KILN_LOG_WARN, "slow tick: kiln-emf's server Pre took %s", line->c_str());
}

void mark_status_dirty() { g_dirty = true; }

void write_status() {
    g_dirty = false;
    using json = nlohmann::json;
    static const char* kStatus[] = {"loaded", "failed", "disabled", "rejected", "script", "pending"};
    json mods = json::array();
    for (const auto& m : g_mods) {
        json j = {{"id", m->id},
                  {"name", m->name},
                  {"version", m->version},
                  {"status", !m->state.empty() ? m->state.c_str() : m->status < 6 ? kStatus[m->status] : "?"},
                  {"reason", m->reason.empty() ? unsupported_reason(m->id) : m->reason},
                  {"source", m->source},
                  {"origin", m->origin},
                  {"folder", path_utf8(m->folder)},
                  {"side", m->side.empty() ? "both" : m->side},
                  {"emf", m->emf_min},
                  {"enabled", m->enabled},
                  {"loadMs", m->load_ms},
                  {"faults", m->faults.load()},
                  {"tickCalls", m->tick_calls.load()},
                  {"tickMsTotal", static_cast<double>(m->tick_ns.load()) / 1e6},
                  {"tickMsPerStep", g_steps ? static_cast<double>(m->tick_ns.load()) / 1e6 / static_cast<double>(g_steps) : 0.0},
                  {"tickMsMax", static_cast<double>(m->tick_max_ns.load()) / 1e6}};
        if (m->status == EMF_MOD_LOADED) {
            // mod_cost.h: what the mod asked kiln-emf for, and the last minute per server step
            CostWindow w;
            {
                std::lock_guard lock(g_cost_mutex);
                if (auto it = g_costs.find(m.get()); it != g_costs.end()) w = it->second.last();
            }
            j["cost"] = {{"componentReads", m->api_reads.load()},
                         {"entityScans", m->api_scans.load()},
                         {"entityScanEntities", m->api_scan_entities.load()},
                         {"entityScanMs", static_cast<double>(m->api_scan_ns.load()) / 1e6},
                         {"lastMinute", {{"steps", w.steps},
                                         {"msPerStep", w.ms_per_step},
                                         {"componentReadsPerStep", w.reads_per_step},
                                         {"entityScansPerStep", w.scans_per_step},
                                         {"entitiesPerScan", w.entities_per_scan},
                                         {"entityScanMsPerStep", w.scan_ms_per_step}}}};
            // G5b: its in-place component writes, attributed by diff (raw entries of emf:<mod> in kiln.gate's report)
            j["gate"] = {{"owner", "emf:" + m->id},
                         {"diffWrites", m->diff_writes.load()},
                         {"diffOver", m->diff_over.load()},
                         {"diffUnrecorded", m->diff_unrecorded.load()}};
        }
        if (!m->dll.empty()) j["dll"] = path_utf8(m->dll);
        if (!m->main.empty()) j["main"] = m->main;
        if (!m->profile_id.empty()) j["profileId"] = m->profile_id;
        json deps = json::array();
        for (const auto& d : m->deps) deps.push_back({{"id", d.id}, {"version", d.range}, {"optional", d.optional}});
        j["depends"] = deps;
        mods.push_back(j);
    }
    json doc = {{"format", 1},
                {"pid", static_cast<uint64_t>(GetCurrentProcessId())},
                {"plugin", kPluginId},
                {"version", kPluginVersion},
                {"emfApi", kEmfApiVersion},
                {"side", g_side == KILN_SIDE_SERVER ? "server" : "client"},
                {"steppedAside", !g_stepped_aside.empty()},
                {"steppedAsideReason", g_stepped_aside},
                {"emfIdle", ""},
                {"configDir", path_utf8(P.config)},
                {"updatedUnixMs", static_cast<int64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(
                                                           std::chrono::system_clock::now().time_since_epoch())
                                                           .count())},
                {"serverSteps", g_steps},
                {"mods", mods}};
    if (g_stepped_aside.empty()) {
        try {
            doc["blocks"] = json::parse(terrain_status_json());
            doc["unsupported"] = json::parse(unsupported_json());
            doc["commands"] = json::parse(commands_json());
            doc["signatures"] = json::parse(aliases_json());
            const std::string lua_host = lua_host_status_json();
            if (!lua_host.empty()) doc["luaHost"] = json::parse(lua_host);
        } catch (...) {
        }
    }
    io_write(P.state / L"emf.json", doc.dump(2) + "\n");  // on the disk thread (it logs a failed write)
}

}  // namespace kemf

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    using namespace kemf;
    if (!api || api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, session) + sizeof(void*))
        return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    g_side = api->side();
    kiln::gate::functions::bind_from(api);
    info->id = KilnStr{kPluginId, std::strlen(kPluginId)};
    info->version = KilnStr{kPluginVersion, std::strlen(kPluginVersion)};
    if (info->size >= offsetof(KilnPluginInfo, on_ready) + sizeof(void*)) info->on_ready = &on_ready;
    info->on_unload = &on_unload;
    // the menu's way to its settings (a private table; without it Kiln.Ui writes emf/commands.txt)
    if (api->size >= offsetof(KilnApi, register_service) + sizeof(void*) && api->register_service)
        api->register_service(owner, kstr(KILN_EMF_SETTINGS_SERVICE), settings_service());
    // the lines of hud_set for Kiln.Ui's line boxes (a private client table; without it kiln-emf draws the lines itself)
    if (g_side == KILN_SIDE_CLIENT && api->size >= offsetof(KilnApi, register_service) + sizeof(void*) && api->register_service)
        api->register_service(owner, kstr(KILN_EMF_HUD_SERVICE), hud_service());
    // the canvases of canvas_set / canvas_draw for Kiln.Ui's drawer (a private table; without it only the MAP command is drawn)
    if (g_side == KILN_SIDE_CLIENT) {
        CanvasSources sources;
        sources.fog = &fog_source;
        sources.markers = &minimap_markers;
        sources.image = &image_native;
        canvas_init(sources);
        if (api->size >= offsetof(KilnApi, register_service) + sizeof(void*) && api->register_service)
            api->register_service(owner, kstr(KILN_EMF_CANVAS_SERVICE), canvas_service());
        if (api->size >= offsetof(KilnApi, register_service) + sizeof(void*) && api->register_service)
            api->register_service(owner, kstr(KILN_EMF_WINDOW_SERVICE), window_service());
    }
    return KILN_OK;
}
