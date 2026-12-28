// SPDX-License-Identifier: MIT
// The real api.cpp service lookup/registration block (between its "service lookup" markers), compiled against host
// stubs: Kiln-internal tables ("kiln.internal.*") are registered only by Kiln's own service owners and resolved only
// through the services' KilnApi; plugins, managed mods and foreign DLLs get nothing. Built twice by
// test-service-access.sh with the production build identity (KILN_VERSION + KILN_BUILD): once stamped, once without
// build metadata (KILN_BUILD "", KILN_TEST_UNSTAMPED), where no DLL may get internal access.
#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <vector>
#ifdef KILN_READER_LOCKS
#include <pthread.h>
thread_local uint64_t reader_locks{};
extern "C" int __real_pthread_mutex_lock(pthread_mutex_t*);
extern "C" int __wrap_pthread_mutex_lock(pthread_mutex_t* lock) {
    ++reader_locks;
    return __real_pthread_mutex_lock(lock);
}
#endif
#include "kiln_api.h"
#include "../src/native_reload.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_launch.h"
#include "../src/launch_internal.h"
#include "../src/hooks_protect_internal.h"
#include "../src/owners_internal.h"
#include "services/kiln_profile.h"
#include "services/kiln_progress.h"
#include "services/kiln_start_guard.h"
#include "services/kiln_native_reload.h"
#include "../../plugins/compat/original_code_service.h"
#include "../src/mod_values_host.h"  // KILN_MOD_VALUES_BACKEND_SERVICE (Kiln-internal)
#include "../src/owners_internal.h"  // KILN_OWNERS_INTERNAL_SERVICE (Kiln-internal)
#include "../src/gate_internal.h"    // KILN_GATE_INTERNAL_SERVICE (Kiln-internal, in-core)
#include "../src/boot_internal.h"     // KILN_BOOT_INTERNAL_SERVICE (Kiln-internal)
#include "../src/services/boot_author_internal.h"
#include "../src/tickstats_internal.h"  // kiln.internal.tickstats and kiln.internal.tickstats.host (Kiln-internal)
#include "../src/tick_post_internal.h"  // kiln.internal.tick.post (Kiln-internal)
#include "../src/client_aim_internal.h"  // kiln.internal.client.aim (Kiln-internal)
#include "../src/entry_internal.h"  // kiln.internal.entry (Kiln-internal)
#include "../src/ui_values_host.h"  // kiln.internal.ui.values.host (Kiln-internal, the managed host's view)

namespace {
int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (!ok) { ++failures; std::fprintf(stderr, "FAIL %s\n", what); }
}
std::string last_log;
void KILN_CALL dummy_log(KilnOwner, int32_t, KilnStr) {}
KilnResult KILN_CALL dummy_session(KilnSessionInfo*) { return KILN_OK; }
}  // namespace

namespace kiln {
inline std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }
bool g_hooks = true;
std::set<KilnOwner> alive{1, 2, 3, 4, 5, 6};
namespace reg {
uint64_t revision = 1;
uint64_t version() { return revision; }
bool owner_alive(KilnOwner o) { return o == 0 || alive.count(o); }
std::string owner_name(KilnOwner o) { return o == 3 ? std::string("mod:Fishing-Plus") : "owner:" + std::to_string(o); }
std::vector<std::string> host_created;  // the names owner_create_managed_host was given
KilnOwner owner_create_managed_host(std::string_view id) {
    host_created.emplace_back(id);
    return 42;
}
const KilnOwnersInternalApi owners_internal_own{{sizeof(KilnOwnersInternalApi), KILN_OWNERS_INTERNAL_VERSION}, nullptr,
                                                nullptr, nullptr, nullptr};
const KilnOwnersInternalApi* owners_internal_table() { return &owners_internal_own; }  // stands for registry.cpp's table
}  // namespace reg
namespace svc {
// the in-core services' tables: kiln.internal.gate stands for services/gate_service.cpp's (KILN_SERVICE gate_internal)
const KilnServiceHeader gate_internal_own{sizeof(KilnServiceHeader), KILN_GATE_INTERNAL_VERSION};
const void* find(std::string_view name, uint32_t v) {
    return name == KILN_GATE_INTERNAL_SERVICE && v <= KILN_GATE_INTERNAL_VERSION ? &gate_internal_own : nullptr;
}
}
namespace profile { const void* table() { return nullptr; } }
namespace gate::game_functions {
const KilnServiceHeader catalog{sizeof(KilnServiceHeader), 1};
const KilnServiceHeader dynamic_host{sizeof(KilnServiceHeader), 1};
const void* observation_table() { return &catalog; }
const void* dynamic_host_table() { return &dynamic_host; }
}
namespace progress { const void* table() { return nullptr; } }
namespace start_guard {
const KilnServiceHeader own{sizeof(KilnStartGuardApi), KILN_START_GUARD_VERSION};  // stands for start_guard.cpp's table
const void* table() { return &own; }
}  // namespace start_guard
namespace native_mods {
const KilnServiceHeader reload_own{sizeof(KilnNativeReloadApi), KILN_NATIVE_RELOAD_VERSION};
const void* reload_table() { return &reload_own; }
}  // namespace native_mods
namespace compat {
const OriginalCodeApi original{{sizeof(OriginalCodeApi), kOriginalCodeVersion}, nullptr, nullptr, nullptr, nullptr, nullptr};
const OriginalCodeApi* original_code_table() { return &original; }  // stands for the core's compat.cpp table
}  // namespace compat
namespace tasks_svc {
const KilnServiceHeader host{sizeof(KilnServiceHeader), 1};  // stands for the core's kiln.internal.tasks.host table
bool running = true;
const void* host_table() { return running ? &host : nullptr; }
}  // namespace tasks_svc
namespace launch {
const KilnLaunchApi own{{sizeof(KilnLaunchApi), KILN_LAUNCH_VERSION}, nullptr, nullptr};  // stands for launch.cpp's table
const KilnLaunchApi* table() { return &own; }
const KilnLaunchInternalApi internal_own{{sizeof(KilnLaunchInternalApi), KILN_LAUNCH_INTERNAL_VERSION}, nullptr};
const KilnLaunchInternalApi* internal_table() { return &internal_own; }  // stands for launch.cpp's internal table
}  // namespace launch
namespace hooks {
const KilnHooksInternalApi internal_own{{sizeof(KilnHooksInternalApi), KILN_HOOKS_INTERNAL_VERSION}, nullptr, nullptr, nullptr, nullptr};
const KilnHooksInternalApi* internal_table() { return &internal_own; }  // stands for hooks_protect.cpp's table
}  // namespace hooks
namespace mod_values {
const KilnServiceHeader backend{sizeof(KilnServiceHeader), 1};  // stands for the core's kiln.internal.mod-values.backend
bool running = true;
const void* backend_table() { return running ? &backend : nullptr; }
}  // namespace mod_values
namespace tick {
// stand for tick.cpp's tables: kiln.internal.tickstats (the services' sections) and kiln.internal.tickstats.host
const KilnTickStatsInternalApi internal_own{{sizeof(KilnTickStatsInternalApi), KILN_TICKSTATS_INTERNAL_VERSION}, nullptr,
                                           nullptr};
const KilnTickStatsInternalApi* tickstats_internal_table() { return &internal_own; }
const KilnTickStatsHostApi host_own{{sizeof(KilnTickStatsHostApi), KILN_TICKSTATS_HOST_VERSION}, nullptr, nullptr, nullptr,
                                    nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr};
const KilnTickStatsHostApi* tickstats_host_table() { return &host_own; }
const KilnTickPostInternalApi post_own{{sizeof(KilnTickPostInternalApi), KILN_TICK_POST_INTERNAL_VERSION}, nullptr};
const KilnTickPostInternalApi* tick_post_internal_table() { return &post_own; }
}  // namespace tick
namespace client_aim {
// stands for services/client.cpp's kiln.internal.client.aim table
const KilnClientAimInternalApi aim_own{{sizeof(KilnClientAimInternalApi), KILN_CLIENT_AIM_INTERNAL_VERSION}, nullptr,
                                       nullptr, nullptr, nullptr, nullptr};
const KilnClientAimInternalApi* internal_table() { return &aim_own; }
}  // namespace client_aim
namespace entry {
const KilnEntryInternalApi entry_own{{sizeof(KilnEntryInternalApi), KILN_ENTRY_INTERNAL_VERSION}, nullptr};
const KilnEntryInternalApi* internal_table() { return &entry_own; }  // stands for entry.cpp's table
}  // namespace entry
namespace uivalues {
// stands for services/ui_values.cpp's kiln.internal.ui.values.host table (NULL on a server)
const KilnUiValuesHostApi ui_host{{sizeof(KilnUiValuesHostApi), KILN_UI_VALUES_HOST_VERSION}, nullptr};
bool client_side = true;
const KilnUiValuesHostApi* host_table() { return client_side ? &ui_host : nullptr; }
}  // namespace uivalues
namespace caps {
const void* table() { return nullptr; }
int published = 0;
void service_published(KilnOwner, std::string_view, uint32_t) { ++published; }
}  // namespace caps
const KilnBootInternalApi boot_internal_own{{sizeof(KilnBootInternalApi), KILN_BOOT_INTERNAL_VERSION}, nullptr, nullptr, nullptr};
const KilnBootInternalApi* boot_internal_table() { return &boot_internal_own; }
namespace boot_svc {
const AuthorApi author_own{{sizeof(AuthorApi), author_version}, nullptr};
const AuthorApi* author_table() { return &author_own; }
}  // namespace boot_svc
}  // namespace kiln
#define KILN_TASKS_HOST_SERVICE "kiln.internal.tasks.host"  // tasks_host.h
#define KILN_TASKS_HOST_VERSION 1u
#define KLOG_I(...) (void)0
#define KLOG_W(...) (last_log = "warn")
#define KLOG_E(...) (last_log = "error")

namespace kiln {
namespace {
// api.cpp's services' owner_create (outside the block since 6b784f3c), which services_api_from hands to Kiln's services
KilnOwner KILN_CALL api_owner_create_service(KilnStr) { return 0; }
#include "service_access.inc"
}  // namespace
}  // namespace kiln

// The managed host's view (api_for_managed_host): exactly the core's own kiln.internal.tasks.host and
// kiln.internal.mod-values.backend on top of the plugins' lookup; no other view resolves them, nobody publishes those
// names, and the owners the host creates through it are marked as the host's.
void managed_host_view() {
    using namespace kiln;
    const KilnStr host{KILN_TASKS_HOST_SERVICE, std::strlen(KILN_TASKS_HOST_SERVICE)};
    const KilnStr other{"kiln.internal.example", 21};
    const KilnServiceHeader spoof{sizeof(KilnServiceHeader), 1};
    check(api_service_managed_host(host, 1) == &tasks_svc::host, "the host view resolves the core's lease table");
    check(api_service_managed_host(host, 2) == nullptr, "...not for a later version");
    constexpr char observations[] = "kiln.internal.library.observations";
    const KilnStr observer{observations, sizeof observations - 1};
    check(api_service_managed_host(observer, 1) == &gate::game_functions::catalog &&
          !api_service_managed_host(observer, 2) && !api_service(observer, 1) && !api_service_services(observer, 1),
          "only this host sees the matching in-core catalog observation table");
    g_hooks = false;
    check(!api_service_managed_host(observer, 1), "safe idle withholds the catalog even if its table exists");
    g_hooks = true;
    check(api_service_managed_host(observer, 1) == &gate::game_functions::catalog,
          "the active managed host can obtain the catalog again");
    check(api_register_service_services(1, observer, &gate::game_functions::catalog) == KILN_ERR_INVALID_ARGUMENT &&
          api_register_service(1, observer, &gate::game_functions::catalog) == KILN_ERR_INVALID_ARGUMENT,
          "the core reserves the catalog observation name even from signed services");
    constexpr char dyn_host_name[] = "kiln.internal.game_functions.host";
    const KilnStr dyn_host{dyn_host_name, sizeof dyn_host_name - 1};
    check(api_service_managed_host(dyn_host, 1) == &gate::game_functions::dynamic_host &&
          !api_service_managed_host(dyn_host, 2) && !api_service(dyn_host, 1) && !api_service_services(dyn_host, 1),
          "only the managed host sees kiln.internal.game_functions.host v1");
    g_hooks = false;
    check(!api_service_managed_host(dyn_host, 1),
          "safe idle withholds kiln.internal.game_functions.host even when its table exists");
    g_hooks = true;
    check(api_service_managed_host(dyn_host, 1) == &gate::game_functions::dynamic_host,
          "the active managed host resolves kiln.internal.game_functions.host again");
    check(api_register_service_services(1, dyn_host, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
          api_register_service(2, dyn_host, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody can register or spoof kiln.internal.game_functions.host, not even a signed service");
    // v1-gate-local: Kiln.Ui's Gate disposer binding, the managed host's only
    const KilnStr ui_host{KILN_UI_VALUES_HOST_SERVICE, std::strlen(KILN_UI_VALUES_HOST_SERVICE)};
    check(api_service_managed_host(ui_host, 1) == &uivalues::ui_host && !api_service_managed_host(ui_host, 2) &&
              !api_service(ui_host, 1) && !api_service_services(ui_host, 1),
          "only the managed host sees kiln.internal.ui.values.host v1");
    g_hooks = false;
    check(!api_service_managed_host(ui_host, 1), "safe idle withholds kiln.internal.ui.values.host");
    g_hooks = true;
    uivalues::client_side = false;
    check(!api_service_managed_host(ui_host, 1), "a server has no kiln.internal.ui.values.host (kiln.ui.values is client only)");
    uivalues::client_side = true;
    check(api_register_service_services(1, ui_host, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, ui_host, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody can register or spoof kiln.internal.ui.values.host, not even a signed service");
    check(api_service_managed_host(ui_host, 1) == &uivalues::ui_host && !api_service(ui_host, 1) && !api_service_services(ui_host, 1),
          "kiln.internal.ui.values.host: the views say the same after the attempts");
    check(api_service(host, 1) == nullptr, "the plugins' view never resolves it");
    check(api_service_services(host, 1) == nullptr, "the services' view never resolves it");
    check(api_register_service_services(1, host, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, host, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody publishes that name, not even a Kiln service owner");
    check(api_service_managed_host(host, 1) == &tasks_svc::host && api_service_services(host, 1) == nullptr,
          "and the views still say the same after the attempts");
    check(api_service_managed_host(other, 1) == nullptr, "the host view resolves no other internal table");
    const KilnStr open{"kiln.example", 12};
    check(api_service_managed_host(open, 1) == api_service(open, 1), "public names resolve as for plugins");
    KilnApi plugins{};
    plugins.size = sizeof plugins;
    plugins.service = &api_service;
    plugins.register_service = &api_register_service;
    plugins.log = &dummy_log;
    const KilnApi view = managed_host_api_from(plugins);
    KilnApi expected = plugins;
    expected.service = &api_service_managed_host;
    expected.owner_create = &api_owner_create_managed_host;
    check(std::memcmp(&view, &expected, sizeof view) == 0,
          "the host's KilnApi is the plugins' one with the host lookup and the host's owner_create only (it publishes like a plugin)");
    check(view.owner_create(KilnStr{"mod:fishing", 11}) == 42 && reg::host_created == std::vector<std::string>{"mod:fishing"},
          "an owner the host creates through its KilnApi is made as the managed host's (kiln.mod-values maps mod:<id> only for those)");
    tasks_svc::running = false;
    check(api_service_managed_host(host, 1) == nullptr, "while kiln.tasks is not running: nothing (the host reports it)");
    tasks_svc::running = true;

    // kiln.internal.mod-values.backend: Kiln.ModValues binds the native facade's backend through it, nothing else
    const KilnStr mv{KILN_MOD_VALUES_BACKEND_SERVICE, std::strlen(KILN_MOD_VALUES_BACKEND_SERVICE)};
    check(std::string_view(KILN_MOD_VALUES_BACKEND_SERVICE) == "kiln.internal.mod-values.backend" && internal_name(sv(mv)),
          "the mod-values backend has a Kiln-internal name");
    check(api_service_managed_host(mv, 1) == &mod_values::backend, "the host view resolves the core's mod-values backend");
    check(api_service_managed_host(mv, 2) == nullptr, "...not for a later version");
    check(api_service(mv, 1) == nullptr && api_service_services(mv, 1) == nullptr, "the plugins' and the services' views never resolve it");
    // kiln.internal.boot: Kiln.Host reads bootId for mods.json through it, no other view resolves or publishes it
    const KilnStr boot_svc{KILN_BOOT_INTERNAL_SERVICE, std::strlen(KILN_BOOT_INTERNAL_SERVICE)};
    check(std::string_view(KILN_BOOT_INTERNAL_SERVICE) == "kiln.internal.boot" && internal_name(sv(boot_svc)),
          "the boot internal table has a Kiln-internal name");
    check(api_service_managed_host(boot_svc, KILN_BOOT_INTERNAL_VERSION) == &boot_internal_own,
          "the host view resolves kiln.internal.boot");
    check(api_service_managed_host(boot_svc, KILN_BOOT_INTERNAL_VERSION + 1) == nullptr, "...not for a later version");
    check(api_service(boot_svc, 1) == nullptr && api_service_services(boot_svc, 1) == nullptr,
          "the plugins' and services' views never resolve kiln.internal.boot");
    check(api_register_service_services(1, boot_svc, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, boot_svc, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody can publish kiln.internal.boot");
    check(api_register_service_services(1, mv, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, mv, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody publishes that name, not even a Kiln service owner");
    check(api_service_managed_host(mv, 1) == &mod_values::backend && api_service_services(mv, 1) == nullptr,
          "and the views still say the same after the attempts");
    // kiln.internal.player_action_holds_link_v2: kiln-players publishes it as a Kiln service of this build;
    // Kiln.Network's PlayerHoldProjection resolves it through the managed host view, while plugins never see it.
    const KilnStr holds_link{"kiln.internal.player_action_holds_link_v2", 41};
    const KilnServiceHeader holds_tbl{sizeof(KilnServiceHeader), 2};
    check(api_service_managed_host(holds_link, 2) == nullptr,
          "before publish, the host view does not resolve kiln.internal.player_action_holds_link_v2");
    alive.insert(1);
    alive.insert(2);
    service_owner_add(1);
    check(api_register_service(1, holds_link, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, holds_link, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, holds_link, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "only a Kiln service owner through the services view may publish kiln.internal.player_action_holds_link_v2");
    constexpr char visual_name[] = "kiln.internal.creature_visuals";
    const KilnStr visuals{visual_name, sizeof visual_name - 1};
    check(api_service_managed_host(visuals, 1) == nullptr, "before publish, the host view does not resolve the creature visual bridge");
    check(api_register_service(1, visuals, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, visuals, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, visuals, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod cannot publish kiln.internal.creature_visuals ahead of kiln-world");
    check(api_register_service_services(1, visuals, &holds_tbl) == KILN_OK &&
          api_service_managed_host(visuals, 1) == &holds_tbl && !api_service(visuals, 1),
          "only the host and Kiln services see the creature visual bridge");
    // kiln.internal.pets.state (1.0, R2-4 F3): kiln-creature-control's petState binder hands Kiln.Taming the held refunds its
    // world's load brought; the host view and Kiln services resolve it once a Kiln service published it, plugins never
    constexpr char pets_name[] = "kiln.internal.pets.state";
    const KilnStr pets_state{pets_name, sizeof pets_name - 1};
    const KilnServiceHeader pets_tbl{sizeof(KilnServiceHeader), 1};
    check(api_service_managed_host(pets_state, 1) == nullptr, "before publish, the host view does not resolve kiln.internal.pets.state");
    check(api_register_service(1, pets_state, &pets_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, pets_state, &pets_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, pets_state, &pets_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod or a plugin cannot publish kiln.internal.pets.state ahead of kiln-creature-control");
    check(api_register_service_services(1, pets_state, &pets_tbl) == KILN_OK && api_service_managed_host(pets_state, 1) == &pets_tbl &&
              api_service_services(pets_state, 1) == &pets_tbl && !api_service(pets_state, 1) && !api_service_managed_host(pets_state, 2),
          "a Kiln service publishes kiln.internal.pets.state: the host and the services resolve it, the plugins never, nor a later version");
    constexpr char rides_name[] = "kiln.internal.world.rides";
    const KilnStr rides{rides_name, sizeof rides_name - 1};
    check(api_register_service_services(1, rides, &holds_tbl) == KILN_OK &&
          api_service_managed_host(rides, 1) == &holds_tbl && !api_service(rides, 1),
          "only the host and Kiln services see kiln.world's rides table");
    constexpr char containers_name[] = "kiln.internal.containers";
    const KilnStr containers{containers_name, sizeof containers_name - 1};
    check(api_register_service_services(1, containers, &holds_tbl) == KILN_OK &&
          api_service_managed_host(containers, 1) == &holds_tbl && !api_service(containers, 1),
          "only the host and Kiln services see kiln.items' container filters");
    constexpr char view_name[] = "kiln.internal.rider_view";
    const KilnStr riders{view_name, sizeof view_name - 1};
    check(api_register_service(1, riders, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, riders, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod cannot publish kiln.internal.rider_view ahead of kiln-world");
    check(api_register_service_services(1, riders, &holds_tbl) == KILN_OK &&
              api_service_managed_host(riders, 1) == &holds_tbl && !api_service(riders, 1),
          "only the host and Kiln services see the riders' view");
    constexpr char lead_name[] = "kiln.internal.flight_lead";
    const KilnStr lead{lead_name, sizeof lead_name - 1};
    check(api_register_service(1, lead, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, lead, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod cannot publish kiln.internal.flight_lead ahead of kiln-world");
    check(api_register_service_services(1, lead, &holds_tbl) == KILN_OK &&
              api_service_managed_host(lead, 1) == &holds_tbl && !api_service(lead, 1),
          "only the host and Kiln services see the flight lead");
    constexpr char drawn_name[] = "kiln.internal.drawn_slots";
    const KilnStr drawn{drawn_name, sizeof drawn_name - 1};
    check(api_register_service(1, drawn, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, drawn, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod cannot publish kiln.internal.drawn_slots ahead of kiln-world");
    check(api_register_service_services(1, drawn, &holds_tbl) == KILN_OK &&
              api_service_managed_host(drawn, 1) == &holds_tbl && !api_service(drawn, 1),
          "only the host and Kiln services see where slots are drawn");
    constexpr const char* read_names[] = {"kiln.internal.client_reads.characters", "kiln.internal.client_reads.time"};
    for (const char* read_name : read_names) {
        const KilnStr reads{read_name, std::strlen(read_name)};
        check(api_register_service(1, reads, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
                  api_register_service_services(2, reads, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT,
              "a mod cannot publish kiln.internal.client_reads.* ahead of kiln-characters and kiln-time");
        check(api_register_service_services(1, reads, &holds_tbl) == KILN_OK &&
                  api_service_managed_host(reads, 1) == &holds_tbl && !api_service(reads, 1),
              "only the host and Kiln services see who asks for the client reads");
    }
    constexpr char model_name[] = "kiln.internal.creature_model";
    const KilnStr model{model_name, sizeof model_name - 1};
    check(api_register_service(1, model, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, model, &holds_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod cannot publish kiln.internal.creature_model ahead of kiln-visuals");
    check(api_register_service_services(1, model, &holds_tbl) == KILN_OK &&
              api_service_managed_host(model, 1) == &holds_tbl && !api_service(model, 1),
          "only the host and Kiln services see why a creature's model isn't showing");
    check(api_register_service_services(1, holds_link, &holds_tbl) == KILN_OK,
          "a Kiln service publishes kiln.internal.player_action_holds_link_v2");
    check(api_service_managed_host(holds_link, 2) == &holds_tbl,
          "the host view resolves kiln.internal.player_action_holds_link_v2");
    check(api_service_managed_host(holds_link, 3) == nullptr, "...not for a later version");
    check(api_service_services(holds_link, 2) == &holds_tbl,
          "the services' view also resolves kiln.internal.player_action_holds_link_v2");
    check(api_service(holds_link, 2) == nullptr,
          "the plugins' view never resolves kiln.internal.player_action_holds_link_v2");
    alive.erase(1);
    check(api_service_managed_host(holds_link, 2) == nullptr && api_service_services(holds_link, 2) == nullptr,
          "after the owner unloads, kiln.internal.player_action_holds_link_v2 resolves nowhere");
    alive.insert(1);
    g_published.clear();
    g_service_owners.clear();
    const KilnStr old{"kiln.mod-values.backend", 23};
    check(api_service_managed_host(old, 1) == nullptr && api_service(old, 1) == nullptr, "the old public name resolves nowhere");
    mod_values::running = false;
    check(api_service_managed_host(mv, 1) == nullptr, "while kiln.mod-values is not running: nothing (Kiln.ModValues reports it)");
    mod_values::running = true;
}

// kiln.internal.body_physics (abi/services/kiln_body_physics.h): kiln-visuals publishes it as a Kiln service of this
// build and Kiln.Visuals (BodyPhysicsNative) resolves it through the managed host view; plugins never see it.
// bug-body-scale-3319: 0.2.0-dev.33.18 and .19 published it, but the host view did not resolve the name, so every
// lookup from Kiln.Visuals got null ("native kiln.internal.body_physics is missing" in kiln.log on both sides).
void body_physics_host_view() {
    using namespace kiln;
    g_published.clear();
    g_service_owners.clear();
    constexpr char body_name[] = "kiln.internal.body_physics";
    const KilnStr body{body_name, sizeof body_name - 1};
    const KilnServiceHeader body_tbl{24, 1};  // KilnBodyPhysicsApi v1: 24 bytes
    alive.insert(1);
    alive.insert(2);
    service_owner_add(1);
    check(api_service_managed_host(body, 1) == nullptr, "before publish, the host view does not resolve body physics");
    check(api_register_service(1, body, &body_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, body, &body_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, body, &body_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod or plugin cannot publish kiln.internal.body_physics ahead of kiln-visuals");
    check(api_register_service_services(1, body, &body_tbl) == KILN_OK, "kiln-visuals publishes kiln.internal.body_physics");
    check(api_service_managed_host(body, 1) == &body_tbl,
          "the managed host view resolves kiln.internal.body_physics (Kiln.Visuals' BodyPhysicsNative)");
    check(api_service_managed_host(body, 2) == nullptr, "...not for a later version");
    check(api_service_services(body, 1) == &body_tbl && api_service(body, 1) == nullptr,
          "the services' view resolves it too; the plugins' view never does");
    alive.erase(1);
    check(api_service_managed_host(body, 1) == nullptr, "after kiln-visuals unloads, it resolves nowhere");
    alive.insert(1);
    g_published.clear();
    g_service_owners.clear();
}

// kiln.internal.resource_rules (since 1.0): kiln-content publishes it; Kiln.Api's Overrides (ResourceRules.cs) and kiln-assets'
// Gate binder ask for it. A mod or plugin can never publish it, and the plugins' view never resolves it.
void resource_rules_host_view() {
    using namespace kiln;
    g_published.clear();
    g_service_owners.clear();
    constexpr char rules_name[] = "kiln.internal.resource_rules";
    const KilnStr rules{rules_name, sizeof rules_name - 1};
    const KilnServiceHeader rules_tbl{32, 1};  // KilnResourceRulesApi v1: 32 bytes
    alive.insert(1);
    alive.insert(2);
    service_owner_add(1);
    check(api_service_managed_host(rules, 1) == nullptr, "before publish, the host view does not resolve resource rules");
    check(api_register_service(1, rules, &rules_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, rules, &rules_tbl) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(2, rules, &rules_tbl) == KILN_ERR_INVALID_ARGUMENT,
          "a mod or plugin cannot publish kiln.internal.resource_rules ahead of kiln-content");
    check(api_register_service_services(1, rules, &rules_tbl) == KILN_OK, "kiln-content publishes kiln.internal.resource_rules");
    check(api_service_managed_host(rules, 1) == &rules_tbl, "the managed host view resolves it (Kiln.Api's ResourceRules)");
    check(api_service_managed_host(rules, 2) == nullptr, "...not for a later version");
    check(api_service_services(rules, 1) == &rules_tbl && api_service(rules, 1) == nullptr,
          "the services' view resolves it too (kiln-assets' Gate binder); the plugins' view never does");
    alive.erase(1);
    check(api_service_managed_host(rules, 1) == nullptr, "after kiln-content unloads, it resolves nowhere");
    alive.insert(1);
    g_published.clear();
    g_service_owners.clear();
}

// Every Kiln-internal name Kiln's own managed code asks the host for (test-service-access.sh lists the
// "kiln.internal.*" literals under managed/, outside the tests) resolves in
// the managed host view: as one of the core's own tables, or as the table a Kiln service of this build published under
// it. A name added on the managed side without the host view (bug-body-scale-3319: kiln.internal.body_physics) fails here.
// Kiln.Saves and Kiln.Network get the relayed tables through gate_table. They stay out of the direct host view.
struct ManagedName {
    const char* name;
    const char* where;
    bool relayed;
};
const ManagedName kManagedNames[] = {
#include "managed_internal_names.inc"
};
void managed_names_resolve() {
    using namespace kiln;
    g_published.clear();
    g_service_owners.clear();
    tasks_svc::running = mod_values::running = g_hooks = true;
    alive.insert(7);
    service_owner_add(7);
    static const KilnServiceHeader tbl{sizeof(KilnServiceHeader), 99};  // any version the managed side asks for
    check(std::size(kManagedNames) >= 10, "the managed sources name their Kiln-internal tables");
    for (const ManagedName& m : kManagedNames) {
        const KilnStr n{m.name, std::strlen(m.name)};
        if (m.relayed) {
            check(!api_service_managed_host(n, 1), "the host cannot bypass the kiln.saves relay");
            api_register_service_services(7, n, &tbl);
            check(!api_service_managed_host(n, 1) && !api_service(n, 1),
                  "a published name cannot expose a kiln.saves relay to the host or plugins");
            continue;
        }
        bool ok = api_service_managed_host(n, 1) != nullptr;  // the core's own
        if (!ok) ok = api_register_service_services(7, n, &tbl) == KILN_OK && api_service_managed_host(n, 1) == &tbl;
        if (!ok) std::fprintf(stderr, "  %s (%s): Kiln's managed code asks for it, the managed host view never resolves it\n",
                              m.name, m.where);
        check(ok, "every Kiln-internal name Kiln's managed code asks for resolves in the managed host view");
        check(api_service(n, 1) == nullptr, "managed internal tables stay hidden from the public plugin view");
    }
    g_published.clear();
    g_service_owners.clear();
}

// kiln.launch (launch.h): the core's own table in every view, hooked or safe idle, and nobody publishes the name.
void launch_views() {
    using namespace kiln;
    const KilnStr name{KILN_LAUNCH_SERVICE, std::strlen(KILN_LAUNCH_SERVICE)};
    for (const bool hooks : {true, false}) {
        g_hooks = hooks;
        const char* mode = hooks ? " (hooks on)" : " (safe idle)";
        check(api_service(name, 1) == &launch::own, std::string("the plugins' view resolves kiln.launch").append(mode).c_str());
        check(api_service_services(name, 1) == &launch::own,
              std::string("the services' view resolves kiln.launch").append(mode).c_str());
        check(api_service_managed_host(name, 1) == &launch::own,
              std::string("the managed host's view resolves kiln.launch").append(mode).c_str());
        check(!api_service(name, 2) && !api_service_services(name, 2) && !api_service_managed_host(name, 2),
              std::string("...not for a later version").append(mode).c_str());
    }
    g_hooks = true;
    const KilnServiceHeader spoof{sizeof(KilnLaunchApi), 1};
    alive.insert(7);
    service_owner_add(7);  // a Kiln service of this build
    const int before = caps::published;
    last_log.clear();
    check(api_register_service(2, name, &spoof) == KILN_ERR_INVALID_ARGUMENT, "a plugin cannot publish kiln.launch");
    check(last_log == "warn", "...and the refusal is logged");
    check(api_register_service(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nor can a Kiln service, through either KilnApi");
    check(caps::published == before, "a refused publication adds no capability row");
    check(api_service(name, 1) == &launch::own && api_service_services(name, 1) == &launch::own,
          "and every view still resolves the core's table");
    alive.erase(7);
}

// kiln.start_guard (start_guard.h): the same, the core's own table in every view, hooked or safe idle.
void start_guard_views() {
    using namespace kiln;
    const KilnStr name{KILN_START_GUARD_SERVICE, std::strlen(KILN_START_GUARD_SERVICE)};
    for (const bool hooks : {true, false}) {
        g_hooks = hooks;
        check(api_service(name, 1) == &start_guard::own && api_service_services(name, 1) == &start_guard::own &&
                  api_service_managed_host(name, 1) == &start_guard::own,
              std::string("every view resolves kiln.start_guard").append(hooks ? " (hooks on)" : " (safe idle)").c_str());
        check(!api_service(name, 2) && !api_service_services(name, 2) && !api_service_managed_host(name, 2),
              "...not for a later version");
    }
    g_hooks = true;
    const KilnServiceHeader spoof{sizeof(KilnStartGuardApi), 1};
    alive.insert(7);
    service_owner_add(7);
    const int before = caps::published;
    check(api_register_service(2, name, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody publishes kiln.start_guard");
    check(caps::published == before && api_service(name, 1) == &start_guard::own, "and the core's table stays");
    alive.erase(7);
}

// kiln.native.reload (kiln_native_reload.h): the core's own table in every view, hooked or safe idle; nobody publishes it.
void native_reload_views() {
    using namespace kiln;
    const KilnStr name{KILN_NATIVE_RELOAD_SERVICE, std::strlen(KILN_NATIVE_RELOAD_SERVICE)};
    for (const bool hooks : {true, false}) {
        g_hooks = hooks;
        check(api_service(name, 1) == &native_mods::reload_own &&
                  api_service_services(name, 1) == &native_mods::reload_own &&
                  api_service_managed_host(name, 1) == &native_mods::reload_own,
              std::string("every view resolves kiln.native.reload").append(hooks ? " (hooks on)" : " (safe idle)").c_str());
        check(!api_service(name, 2) && !api_service_services(name, 2) && !api_service_managed_host(name, 2),
              "...not for a later version");
    }
    g_hooks = true;
    const KilnServiceHeader spoof{sizeof(KilnNativeReloadApi), 1};
    alive.insert(7);
    service_owner_add(7);
    const int before = caps::published;
    check(api_register_service(2, name, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody publishes kiln.native.reload");
    check(caps::published == before && api_service(name, 1) == &native_mods::reload_own, "and the core's table stays");
    alive.erase(7);
}

// kiln.internal.launch (launch_internal.h): the core's own, through the services' view only; nobody publishes it.
void internal_launch_views() {
    using namespace kiln;
    const KilnStr name{KILN_LAUNCH_INTERNAL_SERVICE, std::strlen(KILN_LAUNCH_INTERNAL_SERVICE)};
    for (const bool hooks : {true, false}) {
        g_hooks = hooks;
        const char* mode = hooks ? " (hooks on)" : " (safe idle)";
        check(api_service_services(name, 1) == &launch::internal_own,
              std::string("the services' view resolves kiln.internal.launch").append(mode).c_str());
        check(api_service(name, 1) == nullptr, std::string("the plugins' view never resolves it").append(mode).c_str());
        check(api_service_managed_host(name, 1) == nullptr,
              std::string("nor the managed host's view").append(mode).c_str());
        check(api_service_services(name, 2) == nullptr, std::string("...not for a later version").append(mode).c_str());
    }
    g_hooks = true;
    const KilnServiceHeader spoof{sizeof(KilnLaunchInternalApi), 1};
    alive.insert(7);
    service_owner_add(7);
    const int before = caps::published;
    check(api_register_service_services(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "not even a Kiln service publishes kiln.internal.launch");
    check(api_register_service(2, name, &spoof) == KILN_ERR_INVALID_ARGUMENT, "nor a plugin");
    check(caps::published == before && api_service_services(name, 1) == &launch::internal_own,
          "and the services' view still resolves the core's table");
    alive.erase(7);
}

// kiln.internal.hooks (hooks_protect_internal.h): the core's own, through the services' view only; nobody publishes it.
void internal_hooks_views() {
    using namespace kiln;
    const KilnStr name{KILN_HOOKS_INTERNAL_SERVICE, std::strlen(KILN_HOOKS_INTERNAL_SERVICE)};
    for (const bool hooks : {true, false}) {
        g_hooks = hooks;
        const char* mode = hooks ? " (hooks on)" : " (safe idle)";
        check(api_service_services(name, 1) == &hooks::internal_own,
              std::string("the services' view resolves kiln.internal.hooks").append(mode).c_str());
        check(api_service(name, 1) == nullptr, std::string("the plugins' view never resolves it").append(mode).c_str());
        check(api_service_managed_host(name, 1) == nullptr,
              std::string("nor the managed host's view").append(mode).c_str());
        check(api_service_services(name, KILN_HOOKS_INTERNAL_VERSION) == &hooks::internal_own,
              std::string("...at its version").append(mode).c_str());
        check(api_service_services(name, KILN_HOOKS_INTERNAL_VERSION + 1) == nullptr,
              std::string("...not for a later version").append(mode).c_str());
    }
    g_hooks = true;
    const KilnHooksInternalApi spoof{{sizeof(KilnHooksInternalApi), 1}, nullptr, nullptr, nullptr, nullptr};
    alive.insert(7);
    service_owner_add(7);
    const int before = caps::published;
    last_log.clear();
    check(api_register_service_services(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT && last_log == "warn",
          "not even a Kiln service publishes kiln.internal.hooks (refused with a warning)");
    check(api_register_service(2, name, &spoof) == KILN_ERR_INVALID_ARGUMENT, "nor a plugin");
    check(caps::published == before && api_service_services(name, 1) == &hooks::internal_own && api_service(name, 1) == nullptr,
          "and the services' view still resolves the core's table, the plugins' view still nothing");
    alive.erase(7);
}

// kiln.internal.owners (owners_internal.h): the core's own, through the services' view and the managed host's view only;
// nobody publishes it.
void internal_owners_views() {
    using namespace kiln;
    const KilnStr name{KILN_OWNERS_INTERNAL_SERVICE, std::strlen(KILN_OWNERS_INTERNAL_SERVICE)};
    for (const bool hooks : {true, false}) {
        g_hooks = hooks;
        const char* mode = hooks ? " (hooks on)" : " (safe idle)";
        check(api_service_services(name, 1) == &reg::owners_internal_own,
              std::string("the services' view resolves kiln.internal.owners").append(mode).c_str());
        check(api_service_managed_host(name, 1) == &reg::owners_internal_own,
              std::string("the managed host's view resolves it").append(mode).c_str());
        check(api_service(name, 1) == nullptr, std::string("the plugins' view never resolves it").append(mode).c_str());
        check(api_service_services(name, 2) == &reg::owners_internal_own && api_service_managed_host(name, 2) == &reg::owners_internal_own,
              std::string("v2 (owner_id, kiln.registry's min_version) resolves the same table in both views").append(mode).c_str());
        check(api_service_services(name, 3) == &reg::owners_internal_own && api_service_managed_host(name, 3) == &reg::owners_internal_own &&
                  api_service(name, 3) == nullptr,
              std::string("v3 (managed_host, kiln.world's min_version) resolves the same table in both views, never the plugins'").append(mode).c_str());
        check(api_service_services(name, 4) == &reg::owners_internal_own && api_service_managed_host(name, 4) == &reg::owners_internal_own &&
                  api_service(name, 4) == nullptr,
              std::string("v4 reload observers are internal only").append(mode).c_str());
        check(api_service_services(name, 5) == nullptr && api_service_managed_host(name, 5) == nullptr,
              std::string("...not a later version").append(mode).c_str());
    }
    g_hooks = true;
    const KilnOwnersInternalApi spoof{{sizeof(KilnOwnersInternalApi), 1}, nullptr, nullptr, nullptr, nullptr};
    alive.insert(7);
    service_owner_add(7);
    const int before = caps::published;
    last_log.clear();
    check(api_register_service_services(7, name, &spoof) == KILN_ERR_INVALID_ARGUMENT && last_log == "warn",
          "not even a Kiln service publishes kiln.internal.owners (refused with a warning)");
    check(api_register_service(2, name, &spoof) == KILN_ERR_INVALID_ARGUMENT, "nor a plugin");
    check(caps::published == before && api_service_services(name, 1) == &reg::owners_internal_own &&
              api_service_managed_host(name, 1) == &reg::owners_internal_own && api_service(name, 1) == nullptr,
          "and the services' and the host's views still resolve the core's table, the plugins' view still nothing");
    alive.erase(7);
}

// kiln.internal.gate (gate_internal.h, G5a): the core's own in-core table, through the services' view and the managed host's
// view only (Kiln.Host may hand the Gate its load order and reloads itself); nobody publishes the name.
void internal_gate_views() {
    using namespace kiln;
    const KilnStr name{KILN_GATE_INTERNAL_SERVICE, std::strlen(KILN_GATE_INTERNAL_SERVICE)};
    g_hooks = true;
    check(api_service_services(name, 1) == &svc::gate_internal_own, "the services' view resolves kiln.internal.gate");
    check(api_service_managed_host(name, 1) == &svc::gate_internal_own, "the managed host's view resolves kiln.internal.gate");
    check(api_service(name, 1) == nullptr, "the plugins' view never resolves kiln.internal.gate");
    check(api_service_managed_host(name, 2) == nullptr, "...not a later version");
    const KilnServiceHeader spoof{sizeof(KilnServiceHeader), 1};
    alive.insert(8);
    service_owner_add(8);
    last_log.clear();
    check(api_register_service_services(8, name, &spoof) == KILN_ERR_INVALID_ARGUMENT && last_log == "warn",
          "not even a Kiln service publishes kiln.internal.gate (reserved for the core, refused with a warning)");
    check(api_register_service(2, name, &spoof) == KILN_ERR_INVALID_ARGUMENT, "nor a plugin");
    check(api_service_managed_host(name, 1) == &svc::gate_internal_own && api_service(name, 1) == nullptr,
          "the host's view still resolves the core's table, the plugins' view still nothing");
    alive.erase(8);
}

// kiln.internal.registry: kiln-content.dll (a Kiln service owner) publishes it; the managed host's view resolves exactly that
// published table, the plugins' never; a plugin cannot publish the name.
void registry_host_view() {
    using namespace kiln;
    const KilnStr name{"kiln.internal.registry", 22};
    const KilnServiceHeader table{104, 6};  // v6 is additive: older prefix requests still resolve this one published table
    check(api_service_managed_host(name, 1) == nullptr, "nothing before kiln-content.dll publishes it");
    check(api_register_service(2, name, &table) == KILN_ERR_INVALID_ARGUMENT, "a plugin cannot publish kiln.internal.registry");
    check(api_service_managed_host(name, 1) == nullptr, "...and the host view still resolves nothing");
    alive.insert(9);
    service_owner_add(9);
    check(api_register_service_services(9, name, &table) == KILN_OK, "a Kiln service publishes it");
    check(api_service_managed_host(name, 1) == &table, "the managed host's view resolves the published table");
    check(api_service_managed_host(name, 5) == &table, "a v5 prefix request resolves the v6 table");
    check(api_service_managed_host(name, 6) == &table, "a v6 request resolves its 104-byte table");
    check(api_service_managed_host(name, 7) == nullptr, "...not for a later version");
    check(api_service(name, 1) == nullptr && api_service(name, 6) == nullptr, "the plugins' view never resolves it, at any version");
    constexpr char numbers[] = "kiln.internal.registry.numbers";
    const KilnStr reader{numbers, sizeof(numbers) - 1};
    const KilnServiceHeader reader_table{56, 1};
    const auto before = caps::published;
    check(api_service_managed_host(reader, 1) == nullptr, "no reader before publication");
    check(api_register_service(9, reader, &reader_table) == KILN_ERR_INVALID_ARGUMENT, "a plugin cannot supply the private reader");
    check(api_register_service_services(9, reader, &reader_table) == KILN_OK, "the content service supplies the reader");
#ifdef KILN_READER_LOCKS
    const auto before_cold = reader_locks;
#endif
    check(api_service_managed_host(reader, 1) == &reader_table && !api_service_managed_host(reader, 2),
          "the host resolves the supported reader revision only");
#ifdef KILN_READER_LOCKS
    const auto before_warm = reader_locks;
    bool consistent = true;
    for (unsigned i = 0; i < 4096; ++i)
        if (api_service_managed_host(reader, 1) != &reader_table) consistent = false;
    const auto warm = reader_locks - before_warm;
    std::printf("registry reader: %llu cold locks, %llu writer locks over 4096 warm lookups\n",
                static_cast<unsigned long long>(before_warm - before_cold), static_cast<unsigned long long>(warm));
    check(before_warm > before_cold, "the detector sees the publication mutex during cold lookup");
    check(consistent && warm == 0, "warm reader lookups retain the same table without global locks");
#endif
    g_hooks = false;
    check(!api_service_managed_host(reader, 1), "safe idle invalidates a hot lookup");
    g_hooks = true;
    ++reg::revision;
    check(api_service_managed_host(reader, 1) == &reader_table, "an unrelated registry change retains an active reader");
    check(!api_service(reader, 1) && caps::published == before, "a registry reader stays private");
    const KilnStr other{"kiln.internal.example2", 22};
    check(api_register_service_services(9, other, &table) == KILN_OK && api_service_managed_host(other, 1) == nullptr,
          "another published internal table stays out of the host view");
    alive.erase(9);
    ++reg::revision;
    check(api_service_managed_host(name, 1) == nullptr, "its owner revoked: gone");
    check(!api_service_managed_host(reader, 1), "a retired registry cannot supply new reads");
}

void hud_panel_host_view() {
    using namespace kiln;
    constexpr char key[] = "kiln.internal.ui.hudpanels";
    const KilnStr name{key, sizeof(key) - 1};
    const KilnServiceHeader table{16, 1};
    const auto before = caps::published;
    alive.insert(12);
    service_owner_add(12);
    check(!api_service_managed_host(name, 1), "no HUD bridge before publication");
    check(api_register_service(12, name, &table) == KILN_ERR_INVALID_ARGUMENT, "no plugin publication with a service owner");
    check(api_register_service_services(12, name, &table) == KILN_OK, "a Kiln service publishes the private HUD bridge");
    check(api_service_managed_host(name, 1) == &table && !api_service_managed_host(name, 2), "the host sees the supported HUD bridge");
    check(!api_service(name, 1) && !api_service(name, 0), "plugins cannot bind the HUD layout provider");
    check(before == caps::published, "the HUD bridge stays out of the capability report");
    alive.erase(12);
    check(!api_service_managed_host(name, 1), "a revoked HUD bridge is unavailable");
}

// kiln.internal.ui.memory: kiln.ui publishes it, the managed host reads it, plugins never.
void ui_memory_host_view() {
    using namespace kiln;
    constexpr char key[] = "kiln.internal.ui.memory";
    const KilnStr name{key, sizeof(key) - 1};
    const KilnServiceHeader table{16, 1};
    alive.insert(13);
    service_owner_add(13);
    check(api_register_service_services(13, name, &table) == KILN_OK, "a Kiln service publishes the card-memory table");
    check(api_service_managed_host(name, 1) == &table, "the host reads the card-memory table");
    check(!api_service(name, 1), "plugins cannot bind the card-memory table");
    alive.erase(13);
    check(!api_service_managed_host(name, 1), "a revoked card-memory table is unavailable");
}

// kiln.internal.ui.glyphs: kiln.ui publishes it, Kiln.Ui reads it, plugins never.
void ui_glyphs_host_view() {
    using namespace kiln;
    constexpr char key[] = "kiln.internal.ui.glyphs";
    const KilnStr name{key, sizeof(key) - 1};
    const KilnServiceHeader table{16, 1};
    alive.insert(13);
    service_owner_add(13);
    check(api_register_service_services(13, name, &table) == KILN_OK, "a Kiln service publishes the letters' table");
    check(api_service_managed_host(name, 1) == &table, "the managed services read the letters' table");
    check(!api_service(name, 1), "plugins cannot bind the letters' table");
    alive.erase(13);
    check(!api_service_managed_host(name, 1), "a revoked letters' table is unavailable");
}

// kiln.internal.tickstats (since 0.2.0-dev.32.9): the services' view only. kiln.internal.tickstats.host (since
// 0.2.0-dev.32.17): the managed host's view (Kiln.Host names its slowest handler of a step for worst.hostSlow) and, since
// 0.2.0-dev.32.25, the services' (kiln.content names a slow part of its Pre); never the plugins'. Nobody publishes either name.
void tickstats_views() {
    using namespace kiln;
    g_hooks = true;
    const KilnStr sections{KILN_TICKSTATS_INTERNAL_SERVICE, std::strlen(KILN_TICKSTATS_INTERNAL_SERVICE)};
    check(api_service_services(sections, 1) == &tick::internal_own, "the services' view resolves kiln.internal.tickstats");
    check(api_service_managed_host(sections, 1) == nullptr && api_service(sections, 1) == nullptr,
          "the managed host's and the plugins' views never resolve kiln.internal.tickstats");
    const KilnStr host{KILN_TICKSTATS_HOST_SERVICE, std::strlen(KILN_TICKSTATS_HOST_SERVICE)};
    check(std::string_view(KILN_TICKSTATS_HOST_SERVICE) == "kiln.internal.tickstats.host" && internal_name(sv(host)),
          "the host's tick-stats note has a Kiln-internal name");
    check(KILN_TICKSTATS_HOST_VERSION == 5u && sizeof(KilnTickStatsHostApi) == 88,
          "kiln.internal.tickstats.host is append-only v5 (88 bytes)");
    check(api_service_managed_host(host, 1) == &tick::host_own &&
              api_service_managed_host(host, KILN_TICKSTATS_HOST_VERSION) == &tick::host_own,
          "the managed host's view resolves kiln.internal.tickstats.host v1 to v5");
    check(api_service_managed_host(host, KILN_TICKSTATS_HOST_VERSION + 1) == nullptr, "...not for a later version");
    check(api_service_services(host, 1) == &tick::host_own &&
              api_service_services(host, KILN_TICKSTATS_HOST_VERSION) == &tick::host_own &&
              api_service_services(host, KILN_TICKSTATS_HOST_VERSION + 1) == nullptr,
          "the services' view resolves v1 to v3 (kiln.content's Pre parts, kiln.build's voxel save), not for a later version");
    check(api_service(host, 1) == nullptr && api_service(host, KILN_TICKSTATS_HOST_VERSION) == nullptr,
          "the plugins' view never resolves it");
    const KilnServiceHeader spoof{sizeof(KilnServiceHeader), 1};
    alive.insert(10);
    service_owner_add(10);
    last_log.clear();
    check(api_register_service_services(10, host, &spoof) == KILN_ERR_INVALID_ARGUMENT && last_log == "warn" &&
              api_register_service(2, host, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service_services(10, sections, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody publishes either name, not even a Kiln service owner");
    check(api_service_managed_host(host, 1) == &tick::host_own && api_service_services(host, 1) == &tick::host_own &&
              api_service(host, 1) == nullptr,
          "and the views still say the same after the attempts");
    const KilnStr post_gate{KILN_TICK_POST_INTERNAL_SERVICE, std::strlen(KILN_TICK_POST_INTERNAL_SERVICE)};
    check(internal_name(sv(post_gate)) && api_service_services(post_gate, 1) == &tick::post_own &&
              api_service_services(post_gate, 2) == nullptr,
          "the services' view resolves kiln.internal.tick.post (and rejects higher versions)");
    check(api_service(post_gate, 1) == nullptr && api_service_managed_host(post_gate, 1) == nullptr,
          "the plugins' and managed host's views never resolve kiln.internal.tick.post");
    last_log.clear();
    check(api_register_service_services(10, post_gate, &spoof) == KILN_ERR_INVALID_ARGUMENT && last_log == "warn" &&
              api_register_service(2, post_gate, &spoof) == KILN_ERR_INVALID_ARGUMENT,
          "nobody publishes kiln.internal.tick.post, not even a Kiln service owner");
    const KilnStr author{boot_svc::author_service, sizeof(boot_svc::author_service) - 1};
    check(sv(author) == "kiln.internal.boot.author" && api_service_services(author, 1) == &boot_svc::author_own &&
              !api_service_services(author, 2) && !api_service(author, 1) && !api_service_managed_host(author, 1),
          "only the services view can check an open boot author");
    check(api_register_service_services(10, author, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, author, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_service_services(author, 1) == &boot_svc::author_own,
          "nobody can publish or shadow the core's boot author check");
    // kiln.internal.client.aim (client_aim_internal.h): kiln.camera's AimToo reaches the local player's input camera
    // through the services' view only; a plugin, a managed mod or the managed host never does, and nobody publishes it.
    const KilnStr aim{KILN_CLIENT_AIM_INTERNAL_SERVICE, std::strlen(KILN_CLIENT_AIM_INTERNAL_SERVICE)};
    check(std::string_view(KILN_CLIENT_AIM_INTERNAL_SERVICE) == "kiln.internal.client.aim" && internal_name(sv(aim)) &&
              api_service_services(aim, 1) == &client_aim::aim_own && api_service_services(aim, 2) == nullptr,
          "the services' view resolves kiln.internal.client.aim v1 (and rejects higher versions)");
    check(api_service(aim, 1) == nullptr && api_service_managed_host(aim, 1) == nullptr,
          "the plugins' and managed host's views never resolve kiln.internal.client.aim");
    last_log.clear();
    check(api_register_service_services(10, aim, &spoof) == KILN_ERR_INVALID_ARGUMENT && last_log == "warn" &&
              api_register_service(2, aim, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_service_services(aim, 1) == &client_aim::aim_own,
          "nobody publishes or shadows kiln.internal.client.aim, not even a Kiln service owner");
    // kiln.internal.entry (entry_internal.h): Kiln's own services right before the game's entry point, and nobody else
    const KilnStr last{KILN_ENTRY_INTERNAL_SERVICE, std::strlen(KILN_ENTRY_INTERNAL_SERVICE)};
    check(std::string_view(KILN_ENTRY_INTERNAL_SERVICE) == "kiln.internal.entry" && internal_name(sv(last)) &&
              api_service_services(last, 1) == &entry::entry_own && api_service_services(last, 2) == nullptr,
          "the services' view resolves kiln.internal.entry v1 (and rejects higher versions)");
    check(api_service(last, 1) == nullptr && api_service_managed_host(last, 1) == nullptr,
          "the plugins' and managed host's views never resolve kiln.internal.entry");
    check(api_register_service_services(10, last, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_register_service(2, last, &spoof) == KILN_ERR_INVALID_ARGUMENT &&
              api_service_services(last, 1) == &entry::entry_own,
          "nobody publishes or shadows kiln.internal.entry, not even a Kiln service owner");
    alive.erase(10);
}

// Exercise the real reload state machine together with the actual registration
// and lookup paths. Only the DLL loader and the registry's owner set are fake.
void reload_published_services() {
    using namespace kiln;
    using namespace kiln::native_reload;
    static constexpr KilnStr name{"test.counter", 12}, extra{"test.second", 11};
    static const KilnServiceHeader old{sizeof old, 1}, next{sizeof next, 2};
    enum Scenario { Success, Fail, Incomplete, Decline, Pinned };
    for (const auto scenario : {Success, Fail, Incomplete, Decline, Pinned}) {
        g_published.clear();
        alive.insert(31);
        alive.insert(32);
        struct State {
            Scenario mode;
            int loads{}, prepares{}, resumes{};
            bool staged{}, hidden{}, reserved{}, exclusive{}, notified_early{}, restored{};
        } s{scenario};
        Env env{};
        env.services = &kServiceReload;
        env.ctx = &s;
        env.load_generation = [](void* p, std::string_view, uint32_t) {
            ++static_cast<State*>(p)->loads;
            LoadResult lr;
            lr.ok = true;
            lr.init_fn = [](const KilnNativeContext*) { return 0; };
            return lr;
        };
        env.create_owner = [](void*, std::string_view) -> KilnOwner { return 32; };
        env.call_prepare = [](void* p, KilnNativePrepareFn, char*, size_t) {
            auto& s = *static_cast<State*>(p);
            ++s.prepares;
            return CallOutcome{true, s.mode == Decline ? 1 : 0};
        };
        env.call_init = [](void* p, KilnNativeInitFn, const KilnNativeContext* ctx) {
            auto& s = *static_cast<State*>(p);
            const int before = caps::published;
            const bool added = api_register_service(ctx->owner, extra, &next) == KILN_OK;
            s.reserved = api_register_service(2, name, &next) == KILN_ERR_INVALID_ARGUMENT &&
                         api_register_service(2, extra, &next) == KILN_ERR_INVALID_ARGUMENT;
            if (s.mode != Incomplete) {
                s.staged = added && api_register_service(ctx->owner, name, &next) == KILN_OK;
                s.exclusive = api_register_service(ctx->owner, name, &next) == KILN_ERR_INVALID_ARGUMENT;
            }
            std::thread consumer([&] {
                s.hidden = !api_service(name, 1) && !api_service_services(extra, 1);
            });
            consumer.join();
            s.notified_early = caps::published != before;
            return CallOutcome{true, s.mode == Fail ? KILN_NATIVE_INIT_FAILED : KILN_NATIVE_INIT_OK};
        };
        env.retire_owner = [](void*, KilnOwner owner) { alive.erase(owner); };
        env.call_resume = [](void* p, KilnNativeResumeFn, const char*, unsigned long*) {
            auto& s = *static_cast<State*>(p);
            ++s.resumes;
            s.restored = api_service(name, 1) == &old;
            return true;
        };
        Engine engine(env);
        auto* first = engine.begin_initial_generation("counter", 31, nullptr, 1, 4096, {}, nullptr,
            [](char*, size_t) { return 0; }, nullptr, [](const char*) {});
        check(api_register_service(31, name, &old) == KILN_OK, "initial service publication");
        engine.commit_initial_generation(first);
        check(!api_service(name, 2), "an unsuccessful version query does not pin the old service");
        if (scenario == Pinned) check(api_service_managed_host(name, 1) == &old, "a consumer gets the original table");
        const int before = caps::published;
        std::string answer;
        const auto rc = engine.reload("counter", &answer);
        if (scenario == Pinned) {
            ModStatus status;
            check(rc == KILN_NATIVE_RELOAD_DECLINED && !s.loads && !s.prepares &&
                      engine.find_status("counter", &status) && status.last_answer == answer &&
                      status.last_result == rc && answer.find("test.counter") != std::string::npos &&
                      answer.find("restart") != std::string::npos && api_service(name, 1) == &old,
                  "a successful prior lookup pins the owner before loading and names the reason in the read");
            continue;
        }
        if (scenario == Decline) {
            check(rc == KILN_NATIVE_RELOAD_DECLINED && api_service(name, 1) == &old && !s.resumes,
                  "a prepare veto restores service lookup without resume");
            continue;
        }
        check(s.reserved && s.hidden && !s.notified_early, "names are reserved and private until the swap commits");
        if (scenario != Incomplete)
            check(s.staged && s.exclusive, "only the replacement can republish the old name, once");
        if (scenario == Success) {
            check(rc == KILN_NATIVE_RELOAD_OK && !alive.count(31) && api_service(name, 2) == &next &&
                      api_service(extra, 1) == &next && caps::published == before + 2,
                  "after commit the new owner serves both replacement and new tables");
        } else {
            check(rc == KILN_NATIVE_RELOAD_INIT_FAILED && s.resumes == 1 && s.restored &&
                      alive.count(31) && !alive.count(32) &&
                      api_service(name, 1) == &old && !api_service(extra, 1) && caps::published == before &&
                      api_register_service(2, extra, &old) == KILN_OK,
                  "failed or incomplete init restores the old table and releases new names without advertising them");
            if (scenario == Incomplete)
                check(answer.find("test.counter") != std::string::npos, "missing replacement names the service");
        }
    }
}

int main() {
    using namespace kiln;
    tickstats_views();
    internal_owners_views();
    internal_gate_views();
    registry_host_view();
    hud_panel_host_view();
    ui_memory_host_view();
    ui_glyphs_host_view();
    managed_host_view();
    body_physics_host_view();
    resource_rules_host_view();
    managed_names_resolve();
    launch_views();
    start_guard_views();
    native_reload_views();
    internal_launch_views();
    internal_hooks_views();
    const KilnServiceHeader table{sizeof(KilnServiceHeader), 1};
    const KilnStr internal{"kiln.internal.example", 21}, open{"kiln.example", 12};
    const KilnStr tickstats{KILN_TICKSTATS_INTERNAL_SERVICE, std::strlen(KILN_TICKSTATS_INTERNAL_SERVICE)};
    check(api_service_services(tickstats, 1) == &tick::internal_own && api_service_services(tickstats, 2) == nullptr,
          "the service view resolves only the supported core tick-stats table version");
    check(api_service(tickstats, 1) == nullptr && api_service_managed_host(tickstats, 1) == nullptr,
          "the tick-stats table is absent from public and managed-host views");
    // owner 1 = a service loaded from kiln/services, owner 2 = a plugin, owner 3 = a plugin-made owner
    service_owner_add(1);
    // Registration is split like lookup: the plugins' register_service refuses every internal name, whatever owner it
    // is handed (owner IDs are small sequential integers a plugin can guess); only the services' one may publish.
    check(api_register_service(2, internal, &table) == KILN_ERR_INVALID_ARGUMENT, "a plugin cannot publish an internal table");
    check(api_register_service(1, internal, &table) == KILN_ERR_INVALID_ARGUMENT,
          "the plugins' KilnApi refuses an internal table even with a service owner's ID");
    check(api_service_services(internal, 1) == nullptr, "a spoofed publication never reaches the services' lookup");
    check(api_register_service_services(2, internal, &table) == KILN_ERR_INVALID_ARGUMENT,
          "the services' KilnApi still checks the owner");
    check(api_register_service_services(3, internal, &table) == KILN_ERR_INVALID_ARGUMENT, "an owner_create owner cannot publish one");
    check(api_register_service_services(1, internal, &table) == KILN_OK, "a Kiln service publishes an internal table");
    check(api_register_service(1, internal, &table) == KILN_ERR_INVALID_ARGUMENT, "and nobody publishes it twice");
    check(api_register_service(2, open, &table) == KILN_OK, "public tables are unchanged for plugins");
    check(api_service(internal, 1) == nullptr, "the plugins' KilnApi never resolves an internal table");
    check(api_register_service(2, KilnStr{"kiln.internalized", 17}, &table) == KILN_OK, "only the dotted prefix is reserved");
    check(api_service_services(internal, 1) == &table, "the services' KilnApi resolves it");
    check(api_service_services(internal, 2) == nullptr, "min_version still applies");
    check(api_service(open, 1) == &table && api_service_services(open, 1) == &table, "public lookups agree");
    // The core's original-code table (kiln.internal.original-code) is resolved by the shroudtopia plugin through the
    // plugins' KilnApi: it is the one internal name every view resolves, ahead of anything published.
    const KilnStr original{compat::kOriginalCodeService, std::strlen(compat::kOriginalCodeService)};
    check(api_service(original, compat::kOriginalCodeVersion) == &compat::original &&
              api_service_services(original, 1) == &compat::original,
          "the core's original-code table resolves for plugins and services");
    check(api_service(original, compat::kOriginalCodeVersion + 1) == nullptr, "...not for a later version");
    check(api_register_service(2, original, &table) == KILN_ERR_INVALID_ARGUMENT, "a plugin cannot publish that name");
    check(api_service(original, 1) == &compat::original, "and the lookup still gives the core's table");
    check(caps::published == 2, "internal tables get no public capability row; public ones do");
    check(api_register_service_services(1, KilnStr{"kiln.svc-public", 15}, &table) == KILN_OK && caps::published == 3,
          "a service publishes public tables through its own KilnApi as before");
    // the build identity, constructed as in production (api.cpp build_stamp(): KILN_VERSION + KILN_BUILD)
    const std::string version = KILN_VERSION, stamped = std::string(KILN_VERSION) + "+20261115.ddb9bd4";
    std::string why;
    const KilnStr later{"kiln.internal.later", 19};
#ifdef KILN_TEST_UNSTAMPED
    check(build_stamp().empty(), "no build metadata: the core has no build identity");
    check(!service_stamp_trusted(version) && !service_stamp_trusted("") && !service_stamp_trusted(stamped),
          "without build metadata no DLL is trusted, not even one exporting the same version-only identity");
    check(!grant_internal(5, version, why) && why.find("without build metadata") != std::string::npos,
          "load_one's API selection refuses and says the core has no build metadata");
    check(plugin_stamp_warning("kiln-x.dll", version + "+20261114.8e0303a").empty() && plugin_stamp_warning("kiln-x.dll", "").empty(),
          "without build metadata no kiln/plugins DLL is named as another build's (the core trusts none)");
    check(api_register_service_services(5, later, &table) == KILN_ERR_INVALID_ARGUMENT && !api_service_services(later, 1),
          "the refused DLL's owner never became a service owner: no internal table through any KilnApi");
#else
    check(build_stamp() == stamped, "the core's identity is its version plus its build metadata");
    check(service_stamp_trusted(stamped), "a service of the core's build is trusted");
    check(!service_stamp_trusted(version), "a stale DLL from an unstamped build (version only) is not");
    check(!service_stamp_trusted(version + "+20261114.8e0303a"), "a stale service DLL from another build is not");
    check(!service_stamp_trusted(""), "a DLL without a stamp is not");
    check(!service_stamp_trusted(stamped + " "), "the stamp compares exactly");
    check(!grant_internal(6, version, why) && why.find("is not this core's") != std::string::npos &&
              api_register_service_services(6, later, &table) == KILN_ERR_INVALID_ARGUMENT,
          "a core-only rebuild over stale service DLLs: the stale DLL's owner gets no internal access");
    check(plugin_stamp_warning("kiln-x.dll", stamped).empty(), "a kiln/plugins DLL of this build: no warning");
    check(plugin_stamp_warning("kiln-x.dll", "").empty(), "a kiln/plugins DLL without a stamp (anyone's): no warning");
    check(plugin_stamp_warning("kiln-x.dll", version + "+20261114.8e0303a")
                  .find("kiln-x.dll: built with another Kiln (" + version + "+20261114.8e0303a; this core is " + stamped) == 0,
          "a kiln/plugins DLL of another Kiln build (an older install's leftover): load_one names it with both builds");
    check(why.find("an older install left in kiln/services") != std::string::npos &&
              why.find("stage kiln-core.dll and kiln/services from one build") != std::string::npos,
          "... and kiln.log says how to fix it (G8's lab r1: one stale build of the services turned the Gate's tables off)");
    check(grant_internal(5, stamped, why) && api_register_service_services(5, later, &table) == KILN_OK &&
              api_service_services(later, 1) == &table,
          "load_one's API selection grants this build's DLL a service owner that publishes internal tables");
#endif
    alive.erase(1);
    check(api_service_services(internal, 1) == nullptr, "a revoked service owner's table is gone");
    KilnApi plugins{}; plugins.size = sizeof plugins; plugins.abi_version = KILN_ABI_VERSION; plugins.service = &api_service;
    plugins.register_service = &api_register_service;
    plugins.log = &dummy_log; plugins.session = &dummy_session;
    const KilnApi services = services_api_from(plugins);
    KilnApi expected = plugins;
    expected.service = &api_service_services;
    expected.register_service = &api_register_service_services;
    expected.owner_create = &api_owner_create_service;
    check(std::memcmp(&services, &expected, sizeof services) == 0,
          "the services' KilnApi is the plugins' one with its own lookup, registration and owner_create");
    // A plugin hands its KilnApi a live service owner's ID for an unused internal name.
    alive.insert(4);
    service_owner_add(4);
    constexpr char name[] = "kiln.internal.from-plugin";
    const KilnStr forged{name, sizeof name - 1};
    check(plugins.register_service(4, forged, &table) == KILN_ERR_INVALID_ARGUMENT,
          "the plugins' slot refuses internal publication with a service owner's ID");
    check(services.service(forged, 1) == nullptr, "and the forged table never reaches service consumers");
    reload_published_services();
    std::printf("service access: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
