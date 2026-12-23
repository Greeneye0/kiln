// SPDX-License-Identifier: MIT
// kiln.content registry views: kiln.registry.view bound to the game (view_service.h): the type list from kiln.types, the
// resources from kiln.assets, the members through the game's reflection (rbytes) under kiln.content's store lock, the
// registries through the stage's runner, the alias table from <game>/kiln/regmap/views.json. Registered by bind_service.
#include <windows.h>

#include <algorithm>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>

#include "../content.h"
#include "../fog_live.h"
#include "../registry_live.h"
#include "declared.h"
#include "model_bytes.h"
#include "services/kiln_registry.h"
#include "services/kiln_types.h"
#include "stage.h"
#include "view_service.h"
#include "view_snapshot.h"

namespace kc::registry::views {

namespace {

const KilnAssetsApi* assets() {
    const auto* a = g_api ? static_cast<const KilnAssetsApi*>(g_api->service(KilnStr{KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1}, 1)) : nullptr;
    return a && a->header.size >= offsetof(KilnAssetsApi, resource_data) + sizeof(void*) && a->resource_data && a->resource_list ? a : nullptr;
}
const KilnTypesApi* types() {
    const auto* t = g_api ? static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, 1)) : nullptr;
    return t && t->type_count && t->type_at && t->type_info ? t : nullptr;
}
std::string kiln_dir() {
    char b[1024];
    size_t n = 0;
    if (!g_api || g_api->path(KILN_PATH_KILN, b, sizeof b, &n) != KILN_OK) return {};
    return std::string(b, n);
}
// the active build pack's regmap folder (KILN_PATH_PACK, since 0.2.0-dev.32.15), empty without one (or an older core)
std::string pack_regmap_dir() {
    char b[1024];
    size_t n = 0;
    if (!g_api || g_api->path(KILN_PATH_PACK, b, sizeof b, &n) != KILN_OK || !n) return {};
    return std::string(b, n) + "\\regmap";
}
std::string text(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }

bool list_keys(uint32_t type, std::vector<KilnAssetKey>* out) {
    out->clear();
    const KilnAssetsApi* a = assets();
    if (!a) return false;
    size_t n = 0;
    if (a->resource_list(type, nullptr, 0, &n) != KILN_OK && n == 0) return true;
    std::vector<KilnAssetKey> keys(n);
    size_t got = 0;
    if (n && a->resource_list(type, keys.data(), keys.size(), &got) != KILN_OK) return false;
    keys.resize(std::min(got, keys.size()));
    *out = std::move(keys);  // every part (review of J1d, G3b: a world scene's chunks are its parts; part 0 keeps the resource's id)
    return true;
}

ResourceSpan borrow_resource(const KilnAssetsApi& a, const KilnAssetKey& key, std::string* why) {
    ResourceSpan span;
    if (a.resource_data(&key, &span.data, &span.size) != KILN_OK || !span.data)
        return *why = "the resource is not resident", ResourceSpan{};
    return span;
}

ServiceEnv make_env() {
    ServiceEnv e;
    e.ready = [](std::string* why) {
        // A reentrant pack callback must not take a view lock while its caller still owns the store.
        if (store_locked_here()) return *why = "registry views are unavailable while this thread holds the content store lock", false;
        const auto p = stage::runner().phase();
        if (p == stage::Phase::Start || p == stage::Phase::WorldLoad) return assets() != nullptr || (*why = "kiln.assets does not serve the game's resources here", false);
        return *why = "the game's resources are not loaded yet (views open once Kiln's registry stage has run)", false;
    };
    e.resource_types = [](std::string* why) {
        std::vector<std::pair<std::string, uint32_t>> out;
        const KilnTypesApi* t = types();
        const KilnAssetsApi* a = assets();
        if (!t || !a) return *why = "the game's type list is not available here (kiln.types)", out;
        const uint32_t n = t->type_count();
        for (uint32_t i = 0; i < n; ++i) {
            KilnTypeInfo info{};
            info.size = sizeof info;
            const KilnType* type = t->type_at(i);
            if (!type || t->type_info(type, &info) != KILN_OK || info.kind != KILN_TYPE_STRUCT) continue;
            size_t count = 0;
            a->resource_list(info.hash, nullptr, 0, &count);
            if (count) out.emplace_back(text(info.qualified_name), info.hash);
        }
        return out;
    };
    e.describe = &describe_type;
    e.list = &list_keys;
    // INT3: a listing per registry generation while the type's count stays (resource_list without a buffer copies nothing)
    e.count = [](uint32_t type) -> size_t {
        const KilnAssetsApi* a = assets();
        size_t n = 0;
        if (a) a->resource_list(type, nullptr, 0, &n);
        return n;
    };
    e.generation = [] { return stage::runner().generation(); };
    // Codex R2-04: a kept answer's game data: the registry's report number (one more at each live publish: an edit, a world's
    // registry load) and the session's generation (it changes whenever a world starts or stops). Codex R3-04: and the live
    // registry's epoch, sampled under the store lock (registry_live_epoch takes it): a prepared Registry.Reauthor turn's install
    // moves it as it writes the bytes and owes its report to a later job, so the report number alone let a retry copy the answer
    // made before the turn
    e.revision = [](uint64_t* content, uint64_t* world, uint64_t* live) {
        *content = stage::runner().report_number();
        KilnSessionInfo si{};
        si.size = sizeof si;
        *world = g_api && g_api->session && g_api->session(&si) == KILN_OK ? si.generation : 0;
        *live = registry_live_epoch();
    };
    e.parts = [](uint32_t type) {
        std::vector<KilnAssetKey> keys;
        uint32_t n = 0;
        if (list_keys(type, &keys))
            for (const KilnAssetKey& k : keys) n = std::max(n, k.part + 1);
        return n;
    };
    // Codex R3-03: each read decodes no more than its budget (a batch's guard), the store lock held only that long
    e.member = [](const KilnAssetKey& key, const std::string& type, const std::string& path, json* out, std::string* why, Budget* budget) {
        const KilnAssetsApi* a = assets();
        if (!a) return *why = "kiln.assets is not available", false;
        std::lock_guard lock(store_mutex());  // never a half-written slot of a pack application
        const void* p = nullptr;
        size_t n = 0;
        if (a->resource_data(&key, &p, &n) != KILN_OK || !p) return *why = "the resource is not resident", false;
        rbytes::Node root;
        if (!rbytes::root(p, n, type, &root, why)) return false;
        return rbytes::member_typed(root, path, out, why, false, budget);  // dev.32 J1d: each variant with its type ("$type")
    };
    e.member_object = [](const KilnAssetKey& key, const std::string& type, const std::string& path, json* out, std::string* why, Budget* budget) {
        const KilnAssetsApi* a = assets();
        if (!a) return *why = "kiln.assets is not available", false;
        std::lock_guard lock(store_mutex());
        const void* p = nullptr;
        size_t n = 0;
        if (a->resource_data(&key, &p, &n) != KILN_OK || !p) return *why = "the resource is not resident", false;
        rbytes::Node root;
        if (!rbytes::root(p, n, type, &root, why)) return false;
        return rbytes::member_typed(root, path, out, why, true, budget);
    };
    // fix-views-perf: one member of every element of a list, each as the list read whole holds it (rbytes::column). Codex R4-02: each
    // handed over as it is made (a batch converts and charges it before the next is read)
    e.column = [](const KilnAssetKey& key, const std::string& type, const std::string& list, const std::string& rest, const Each& each,
                  std::string* why, Budget* budget) {
        const KilnAssetsApi* a = assets();
        if (!a) return *why = "kiln.assets is not available", StreamResult::Failed;
        const auto decode = [&](const rbytes::Node& root, const Each& emit, json*, bool*, std::string* error, Budget* guard) {
            return rbytes::column(root, list, rest, emit, error, guard);
        };
        json unused;
        bool listed = false;
        return stream_resource(store_mutex(), [&](auto* error) { return borrow_resource(*a, key, error); }, type, decode, each, &unused,
                               &listed, why, budget);
    };
    e.elements = [](const KilnAssetKey& key, const std::string& type, const std::string& path, const Each& each, json* out, bool* listed,
                    std::string* why, Budget* budget) {
        const KilnAssetsApi* a = assets();
        if (!a) return *why = "kiln.assets is not available", StreamResult::Failed;
        const auto decode = [&](const rbytes::Node& root, const Each& emit, json* value, bool* is_list, std::string* error, Budget* guard) {
            return rbytes::elements(root, path, emit, value, is_list, error, guard);
        };
        return stream_resource(store_mutex(), [&](auto* error) { return borrow_resource(*a, key, error); }, type, decode, each, out, listed, why,
                               budget);
    };
    // Codex R4-02: the kinds a member holds, from the variants' tags (rbytes::kinds)
    e.kinds = [](const KilnAssetKey& key, const std::string& type, const std::string& path, std::unordered_map<std::string, uint32_t>* held,
                 std::string* why) {
        const KilnAssetsApi* a = assets();
        if (!a) return *why = "kiln.assets is not available", false;
        std::lock_guard lock(store_mutex());
        const void* p = nullptr;
        size_t n = 0;
        if (a->resource_data(&key, &p, &n) != KILN_OK || !p) return *why = "the resource is not resident", false;
        rbytes::Node root;
        if (!rbytes::root(p, n, type, &root, why)) return false;
        return rbytes::kinds(root, path, held, why);
    };
    e.regmap = [](map::RegMap* out) {
        KilnBuildInfo bi{};
        bi.size = sizeof bi;
        std::string side = "server", exe;
        if (g_api && g_api->build_info && g_api->build_info(&bi) == KILN_OK) side = bi.side == KILN_SIDE_CLIENT ? "client" : "server", exe = bi.exe_sha256;
        std::vector<std::string> errs;
        return map::load_dir(kiln_dir() + "\\regmap", side, exe, pack_regmap_dir(), out, &errs);
    };
    e.aliases = [](Aliases* out, std::vector<std::string>* errs) {
        const std::string path = kiln_dir() + "\\regmap\\views.json";
        const std::filesystem::path p(std::u8string(path.begin(), path.end()));
        std::ifstream f(p, std::ios::binary);
        if (!f) return *out = Aliases{}, true;  // no table: every name is the derived one
        std::stringstream ss;
        ss << f.rdbuf();
        const json doc = json::parse(ss.str(), nullptr, false);
        return load_aliases(doc, out, errs);
    };
    e.registry_read = [](const std::string& r, const std::string& id, const std::string& f, std::string* out, size_t limit) -> KilnResult {
        if (!declared::is_declared_name(r) && r != "knowledge") {
            const uint64_t world = registry_live_status().world;
            if (world != 0) {
                std::string why;
                if (!stage::runner().ensure_live_for_read(&why)) {
                    if (!why.empty()) *out = std::move(why);
                    return KILN_ERR_UNAVAILABLE;
                }
                registry_live_ensure_base();
                std::string live;
                const KilnResult lrc = registry_live_read(r, id, f, &live, {}, world, nullptr, limit);
                if (lrc == KILN_OK) {
                    *out = std::move(live);
                    return KILN_OK;
                }
                if (lrc == KILN_ERR_BUFFER_TOO_SMALL || lrc == KILN_ERR_NOT_FOUND || lrc == KILN_ERR_INVALID_ARGUMENT ||
                    (lrc == KILN_ERR_UNAVAILABLE && !live.empty())) {
                    *out = std::move(live);
                    return lrc;
                }
            }
        }
        return stage::runner().read(KILN_REGISTRY_VIEW_RESOLVED, r, id, f, out, limit);  // Codex R4-02: measured before it is written
    };
    e.registry_select = [](const std::string& r, const std::string& sel, std::string* out) {
        return stage::runner().select(KILN_REGISTRY_VIEW_RESOLVED, r, sel, out);
    };
    e.registry_mapping = [](const std::string& q, std::string* state, std::string* reason) {
        stage::Runner::FieldInfo fi;
        if (!stage::runner().field_info(q, &fi)) return false;
        // field_info describes the boot writer. This view reads the resolved composition, including live height.
        if (fi.mapping == KILN_REGISTRY_UNPROVEN && q.starts_with("fog.") && fog_height_readable(q.substr(4))) {
            fi.mapping = KILN_REGISTRY_MAPPED;
            fi.reason.clear();
        }
        static const char* names[] = {"mapped", "unmapped", "unproven", "removed"};
        *state = fi.mapping < 4 ? names[fi.mapping] : "unmapped";
        *reason = fi.reason;
        return true;
    };
    e.warm = [] { stage::runner().warm(); };
    e.exported = [](const json& catalog) {  // per game build: <data>/content/registry/views-<side>-<exe sha256>.json
        KilnBuildInfo bi{};
        bi.size = sizeof bi;
        if (!g_api || !g_api->build_info || g_api->build_info(&bi) != KILN_OK || !bi.exe_sha256[0]) return;
        const std::string path = data_dir() + "\\content\\registry\\views-" + (bi.side == KILN_SIDE_CLIENT ? "client" : "server") + "-" +
                                 std::string(bi.exe_sha256) + ".json";
        const std::filesystem::path p(std::u8string(path.begin(), path.end()));
        json doc = catalog;
        doc["side"] = bi.side == KILN_SIDE_CLIENT ? "client" : "server", doc["exe"] = std::string(bi.exe_sha256);
        if (!write_catalog_file(p, doc.dump(1))) LOGW("registry view: %s could not be written", path.c_str());
    };
    e.log = [](int level, const std::string& line) {
        if (level > 0) LOGW("%s", line.c_str());
        else LOGI("%s", line.c_str());
    };
    return e;
}

}  // namespace

static Service* g_bound = nullptr;  // the service bind_view_service registered (review of J1d: warm_catalog)

void bind_view_service() {
    if (!g_api) return;
    static Service& service = *new Service(make_env());  // never destroyed: the table lives as long as the process
    g_bound = &service;
    const KilnResult rc = g_api->register_service(g_owner, KilnStr{KILN_REGISTRY_VIEW_SERVICE, sizeof(KILN_REGISTRY_VIEW_SERVICE) - 1},
                                                  view_table(&service));
    if (rc != KILN_OK) LOGW("registry: kiln.registry.view rc %d", rc);
}

void warm_catalog() {
    if (g_bound) g_bound->warm();
}

}  // namespace kc::registry::views
