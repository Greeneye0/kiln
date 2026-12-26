// SPDX-License-Identifier: MIT
// gate: binder visuals (hidden body regions: the region files a player's cook wrote in the mods' assets/cooked are joined
// into one copy of each model they touch when the game's resources come up, and kiln.assets serves that copy)
// gate: raw-function body/InstanceLookup and body/InstanceSetBlendShapes (called from the parts stage on the client world's thread)
// Hidden body regions (the join and the blend list: body_regions_core.h).
//  - At resource readiness: every region file of every mod, grouped by model. The model's resource and renderData are read
//    as the game would get them, the patches and one blend shape a region are joined in, and the copy goes over what was
//    served. No game data ships with a mod: the files were made on this PC from this game's models, and one made from
//    another is left out. The key stays open: a mod that replaces the model later wins, kiln.assets' log names both, and
//    regions_refresh joins the regions into the new copy when it can.
//  - In the parts stage (body_places.cpp): for a slot whose model has such shapes, the instance's blend list gets the
//    game's own entries and, at weight 1, the shapes of the regions hidden on that character.
// A dedicated server has no models to draw.
#include "body_regions.h"

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <system_error>
#include <utility>
#include <vector>

#include "../assets/kiln_assets_internal.h"
#include "body_regions_core.h"
#include "kiln_game_enum.hpp"
#include "kiln_mod_files.hpp"
#include "seh.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_profile.h"

namespace fs = std::filesystem;

namespace kbr {
namespace {

constexpr char kCap[] = "visuals.body_regions";
constexpr uint32_t kRenderModelType = 0x177394c7u;  // FNV-1a-32("keen::RenderModel"), kiln.assets' type key
// kiln-game-value: not a game value: bounds on what is read from disk and from kiln.assets
constexpr size_t kMaxFiles = 4096, kMaxAllFiles = size_t{256} << 20, kMaxResource = size_t{1} << 20,
                 kMaxBlob = size_t{256} << 20;
constexpr uintptr_t kMinUser = 0x10000;  // kiln-game-value: not a game value: Win64 null-guard page floor
// kiln-game-value: not a game value: how often a model is joined again before Kiln leaves it to the mod that keeps replacing it
constexpr int kMaxJoins = 8;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
const KilnAssetsApi* g_assets = nullptr;
const KilnAssetsInternalApi* g_inside = nullptr;  // null: an older kiln.assets, nothing is joined again
std::vector<std::string> g_folders;  // written by regions_ready before the callback can run

struct Span {
    const void* data;
    uint64_t count;
};
struct Calls {
    void* (*lookup)(void* renderer, uint32_t handle) = nullptr;
    void (*blend)(void* renderer, uint32_t handle, const void* span) = nullptr;  // a Span of {GUID, f32}
} g_calls;
struct Constants {
    uint32_t count = 0, entries = 0;  // the instance's blend list
} g_cst;

struct Model {
    kpl::Guid guid;
    std::vector<kpl::Guid> shapes;
    std::vector<std::pair<kpl::Guid, kpl::Guid>> overlaps;
};
struct Published {
    std::vector<Model> models;
    std::vector<kpl::Guid> all;  // every shape Kiln added, to any model
    std::vector<std::pair<kpl::Guid, std::string>> from;  // whose it is (mod folders)
    std::string mods_of(const kpl::Guid& shape) const {
        for (const auto& [g, mods] : from)
            if (g == shape) return mods;
        return "?";
    }
};
std::atomic<const Published*> g_published{nullptr};  // of g_all_published
std::atomic<bool> g_on{false};
std::mutex g_said_mu;
std::set<std::pair<uint64_t, uint64_t>> g_said;  // overlapping pairs already warned about
std::set<std::pair<uint64_t, uint64_t>> g_over_said;  // shapes that found no room, under g_said_mu

// What was joined, for regions_refresh.
using Key = std::pair<uint64_t, uint64_t>;
struct File {
    Region region;
    std::string mod;  // its folder's name
};
struct Joins {
    Layout layout;
    std::vector<File> files;
    std::map<Key, std::vector<const File*>> by_model;
    std::map<Key, int> count;
    uint64_t registry = 0;  // kiln.assets' generation the join was last looked at in
};
std::mutex g_join_mu;  // the two below
std::unique_ptr<Joins> g_joins;
// Every one there was, never freed: the program's threads may still read the one before, and the last one at unload.
std::vector<std::unique_ptr<const Published>>& g_all_published = *new std::vector<std::unique_ptr<const Published>>;

void publish_locked(std::unique_ptr<const Published> p) {
    g_all_published.push_back(std::move(p));
    g_published.store(g_all_published.back().get(), std::memory_order_release);
}

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1});
}

void report(uint32_t state, uint32_t reason, const char* text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(kCap), state, reason, ks(text));
}

std::string hex(const kpl::Guid& g) {
    uint8_t bytes[16];
    g.put(bytes);
    char out[33];
    for (int i = 0; i < 16; ++i) std::snprintf(out + i * 2, 3, "%02x", bytes[i]);
    return std::string(out, 32);
}

fs::path to_path(const std::string& utf8) { return fs::path(std::u8string(utf8.begin(), utf8.end())); }
std::string to_utf8(const fs::path& p) {
    const auto s = p.u8string();
    return std::string(s.begin(), s.end());
}

// The mod folders in load order: the host's index, else the profile's mods and kiln/mods, as the other services do.
std::vector<std::string> mod_folders() {
    std::vector<std::string> out;
    if (kiln::mod_files::read_strings(g_api, out)) return out;
    const auto* prof = static_cast<const KilnProfileApi*>(g_api->service(ks("kiln.profile"), 1));
    bool dropins = true;
    if (prof && prof->header.size >= sizeof *prof) {
        const uint32_t mode = prof->mode();
        if (mode == KILN_PROFILE_NO_MODS || mode == KILN_PROFILE_INVALID) return out;
        for (uint32_t i = 0, n = prof->count(KILN_PROFILE_KIND_KILN); i < n; ++i) {
            KilnProfileMod m{};
            m.size = sizeof m;
            if (prof->get(KILN_PROFILE_KIND_KILN, i, &m) == KILN_OK && m.enabled && m.path.len) out.emplace_back(m.path.ptr, m.path.len);
        }
        dropins = (prof->dropins() & (1u << KILN_PROFILE_KIND_KILN)) != 0;
    }
    size_t length = 0;
    if (!dropins || !g_api->path) return out;
    g_api->path(KILN_PATH_MODS, nullptr, 0, &length);
    std::vector<char> text(length + 1);
    if (!length || g_api->path(KILN_PATH_MODS, text.data(), text.size(), &length) != KILN_OK || length >= text.size()) return out;
    std::error_code ec;
    std::vector<std::string> found;
    for (auto it = fs::directory_iterator(to_path(std::string(text.data(), length)), ec); !ec && it != fs::directory_iterator();
         it.increment(ec)) {
        std::error_code e2;
        if (it->is_directory(e2) && !fs::exists(it->path() / ".disabled", e2)) found.push_back(to_utf8(it->path()));
    }
    std::sort(found.begin(), found.end());
    for (std::string& f : found)
        if (std::find(out.begin(), out.end(), f) == out.end()) out.push_back(std::move(f));
    return out;
}

// Every <mod>/assets/cooked/*.region that reads as one, in load order then by name.
std::vector<File> read_files() {
    std::vector<File> out;
    size_t total = 0;
    for (const std::string& folder : g_folders) {
        std::error_code ec;
        std::vector<fs::path> found;
        for (auto it = fs::directory_iterator(to_path(folder) / "assets" / "cooked", ec); !ec && it != fs::directory_iterator();
             it.increment(ec)) {
            std::error_code e2;
            if (it->path().extension() == ".region" && !it->is_symlink(e2) && it->is_regular_file(e2)) found.push_back(it->path());
        }
        std::sort(found.begin(), found.end());
        for (const fs::path& path : found) {
            std::error_code e2;
            const auto size = fs::file_size(path, e2);
            if (e2 || size > kMaxFile || out.size() >= kMaxFiles || total + size > kMaxAllFiles) {
                logf(KILN_LOG_WARN, "visuals: region file not read (too large, or too many of them): %s", to_utf8(path).c_str());
                continue;
            }
            Bytes bytes(static_cast<size_t>(size));
            std::ifstream in(path, std::ios::binary);
            if (!in || (size && !in.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(size)))) {
                logf(KILN_LOG_WARN, "visuals: region file could not be read: %s", to_utf8(path).c_str());
                continue;
            }
            Region r;
            const char* why = "";
            if (!parse(bytes.data(), bytes.size(), &r, &why)) {
                logf(KILN_LOG_WARN, "visuals: region file left out (%s): %s", why, to_utf8(path).c_str());
                continue;
            }
            total += bytes.size();
            out.push_back({std::move(r), to_utf8(to_path(folder).filename())});
        }
    }
    return out;
}

bool layout_of(const KilnTypesApi* t, Layout* l) {
    bool ok = true;
    const auto need = [&](const char* type, const char* name, uint32_t bytes, uint32_t* out) {
        uint64_t offset = 0;
        uint32_t size = 0;
        if (!kiln::game_enum::field(t, type, name, &offset, &size) || size != bytes || offset > 0xffff) ok = false;
        *out = static_cast<uint32_t>(offset);
    };
    constexpr const char* kModel = "keen::RenderModel";
    constexpr const char* kMesh = "keen::RenderModelMesh";
    constexpr const char* kLod = "keen::RenderModelLod";
    // kiln-game-value: kiln.types keen::RenderModel: blob arrays of 8 bytes, renderData (keen::ResourceContentReference) + .hash (16-byte ContentHash), Range32 sections
    need(kModel, "meshes", 8, &l->meshes);
    need(kModel, "lods", 8, &l->lods);
    need(kModel, "blendShapes", 8, &l->shapes);
    need(kModel, "blendShapeMask", 4, &l->shape_mask);
    uint64_t render_data = 0, render_hash = 0;
    uint32_t render_data_size = 0, render_hash_size = 0;
    if (!kiln::game_enum::field(t, kModel, "renderData", &render_data, &render_data_size) ||
        !kiln::game_enum::field(t, "keen::ResourceContentReference", "hash", &render_hash, &render_hash_size) ||
        render_hash_size != 16 || render_hash + 16 > render_data_size || render_data + render_hash > 0xffff)
        ok = false;
    l->render_hash = static_cast<uint32_t>(render_data + render_hash);
    need(kModel, "indexData", 8, &l->index_data);
    need(kModel, "meshletData", 8, &l->meshlet_data);
    need(kModel, "vertexData", 8, &l->vertex_data);
    need(kModel, "skinningData", 8, &l->skinning_data);
    need(kModel, "blendShapeData", 8, &l->blend_data);
    need(kMesh, "vertexCount", 4, &l->vertex_count);
    need(kMesh, "indexOffset", 4, &l->index_offset);
    need(kMesh, "indexCount", 4, &l->index_count);
    need(kMesh, "vertexDataByteOffset", 4, &l->vertex_offset);
    need(kMesh, "blendShapeByteOffset", 4, &l->blend_offset);
    need(kMesh, "skinVertexOffset", 4, &l->skin_offset);
    need(kMesh, "vertexFormat", 1, &l->format);
    need(kMesh, "vertexStride", 1, &l->stride);
    need(kMesh, "clothMeshIndex", 1, &l->cloth);
    need(kMesh, "positionQuantization", 1, &l->quantization);
    need(kLod, "meshOffset", 4, &l->lod_first);
    need(kLod, "meshCount", 4, &l->lod_count);
    l->model_size = kiln::game_enum::type_size(t, kModel);
    l->mesh_size = kiln::game_enum::type_size(t, kMesh);
    l->lod_size = kiln::game_enum::type_size(t, kLod);
    const int64_t pntct = kiln::game_enum::value(t, "keen::RenderVertexFormat", "PNTCT");
    const int64_t x21 = kiln::game_enum::value(t, "keen::VertexPositionQuantization", "x21y21z21_unorm");
    l->pntct = static_cast<uint32_t>(pntct);
    l->x21 = static_cast<uint32_t>(x21);
    return ok && l->model_size && l->mesh_size && l->lod_size && pntct >= 0 && x21 >= 0;
}

KilnAssetKey key_of(const kpl::Guid& model) {
    KilnAssetKey key{};
    model.put(key.guid);
    key.type = kRenderModelType;
    return key;
}

// The mods of some region files, or of the one shape of them, ", " between them.
std::string mods_in(const std::vector<const File*>& files, const kpl::Guid* shape = nullptr) {
    std::set<std::string> mods;
    for (const File* f : files)
        if (!shape || f->region.shape == *shape) mods.insert(f->mod);
    std::string out;
    for (const std::string& m : mods) out += (out.empty() ? "" : ", ") + m;
    return out;
}

// True when the game gets a copy with at least one of the regions from now on.
bool join_model(const Layout& l, const kpl::Guid& guid, const std::vector<const File*>& files, Published* out) {
    const KilnAssetKey key = key_of(guid);
    const std::string name = hex(guid);
    size_t len = 0;
    KilnResult rc = g_assets->resource_read(&key, nullptr, 0, &len);
    if (rc != KILN_ERR_BUFFER_TOO_SMALL || !len || len > kMaxResource) {
        logf(KILN_LOG_INFO, "visuals: model %s of a region file (%s) is not in this game (%d)", name.c_str(),
             mods_in(files).c_str(), static_cast<int>(rc));
        return false;
    }
    Bytes model(len);
    rc = g_assets->resource_read(&key, model.data(), model.size(), &len);
    if (rc != KILN_OK || len != model.size() || model.size() < l.render_hash + sizeof(KilnContentHash)) {
        logf(KILN_LOG_WARN, "visuals: model %s could not be read for its hidden regions (%d)", name.c_str(), static_cast<int>(rc));
        return false;
    }
    KilnContentHash hash{};
    std::memcpy(&hash, model.data() + l.render_hash, sizeof hash);
    if (!hash.size || hash.size > kMaxBlob) return false;
    Bytes blob(hash.size);
    size_t got = 0;
    rc = g_assets->blob_read(&hash, blob.data(), blob.size(), &got);
    if (rc != KILN_OK || got != blob.size()) {
        logf(KILN_LOG_WARN, "visuals: model %s: its vertex data could not be read (%d)", name.c_str(), static_cast<int>(rc));
        return false;
    }
    Joined joined;
    std::vector<std::string> left;
    std::string why;
    std::vector<const Region*> regions;
    for (const File* f : files) regions.push_back(&f->region);
    const bool ok = join(l, model, blob, regions, &joined, &left, &why);
    for (const std::string& s : left) {
        std::string mods;
        for (const File* f : files)
            if (mods.empty() && s.find(hex(f->region.shape)) != std::string::npos) mods = mods_in(files, &f->region.shape);
        logf(KILN_LOG_WARN, "visuals: a hidden region of model %s (%s) is left out: %s", name.c_str(), mods.c_str(), s.c_str());
    }
    if (!ok) {
        logf(KILN_LOG_WARN, "visuals: hidden regions of model %s (%s) are not added: %s", name.c_str(), mods_in(files).c_str(),
             why.c_str());
        return false;
    }
    KilnContentHash made{};
    rc = g_assets->blob_add(g_owner, joined.blob.data(), joined.blob.size(), &made);
    if (rc == KILN_OK) {
        std::memcpy(joined.model.data() + l.render_hash, &made, sizeof made);
        // not pinned: a mod may replace the model later, and kiln.assets then names it and these mods
        const std::string mods = mods_in(files);
        if (g_inside) g_inside->composed_by(&key, KilnStr{mods.data(), mods.size()}, KILN_ASSETS_AGAIN_NEXT_WORLD);
        rc = g_assets->resource_put(g_owner, &key, joined.model.data(), joined.model.size(), KILN_ASSET_PUT_OVERRIDE);
    }
    if (rc != KILN_OK) {
        logf(KILN_LOG_WARN, "visuals: hidden regions of model %s (%s) are not added: kiln.assets refused the copy (%d)", name.c_str(),
             mods_in(files).c_str(), static_cast<int>(rc));
        return false;
    }
    for (const kpl::Guid& s : joined.shapes) out->from.emplace_back(s, mods_in(files, &s));
    out->all.insert(out->all.end(), joined.shapes.begin(), joined.shapes.end());
    out->models.push_back({guid, std::move(joined.shapes), std::move(joined.overlaps)});
    return true;
}

void join_all() {
    auto joins = std::make_unique<Joins>();
    joins->files = read_files();
    if (joins->files.empty()) return;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t || !layout_of(t, &joins->layout)) {
        regions_fail("the game's reflection does not have RenderModel as Kiln knows it on this build");
        return;
    }
    for (const File& f : joins->files) joins->by_model[{f.region.model.lo, f.region.model.hi}].push_back(&f);
    auto out = std::make_unique<Published>();
    for (const auto& [model, list] : joins->by_model)
        (void)join_model(joins->layout, kpl::Guid{model.first, model.second}, list, out.get());
    const size_t models = out->models.size(), shapes = out->all.size();
    logf(KILN_LOG_INFO, "visuals: hidden body regions: %zu shape(s) added to %zu model(s) from %zu region file(s)", shapes,
         models, joins->files.size());
    if (!models) return;
    std::lock_guard lock(g_join_mu);
    publish_locked(std::move(out));
    if (!g_inside) return;
    joins->registry = g_inside->registry_generation();
    g_joins = std::move(joins);
}

void KILN_CALL on_resources_ready(void*) {
    if (!g_on.load(std::memory_order_acquire)) return;
    try {
        join_all();
    } catch (const std::exception& e) {
        regions_fail(e.what());
    }
}

bool resolve() {
    if (!g_api->feature || !g_api->feature(ks("qualified/visuals.body_places_blend")) || !g_api->symbol || !g_api->constant)
        return false;
    const auto sym = [](const char* name, auto* out) {
        uintptr_t at = 0;
        if (g_api->symbol(ks(name), &at) != KILN_OK || !at) return false;
        *out = reinterpret_cast<std::remove_pointer_t<decltype(out)>>(at);
        return true;
    };
    const auto cst = [](const char* name, uint32_t* out) {
        int64_t v = -1;
        if (g_api->constant(ks(name), &v) != KILN_OK || v <= 0 || v > 0x10000) return false;
        *out = static_cast<uint32_t>(v);
        return true;
    };
    return sym("body/InstanceLookup", &g_calls.lookup) && sym("body/InstanceSetBlendShapes", &g_calls.blend) &&
           cst("body/instance.blend_count", &g_cst.count) && cst("body/instance.blend_entries", &g_cst.entries);
}

bool has(const std::vector<kpl::Guid>& list, const kpl::Guid& g) { return std::find(list.begin(), list.end(), g) != list.end(); }

void warn_overlap(const Published& p, const Model& m, const std::vector<kpl::Guid>& raised) {
    for (const auto& [a, b] : m.overlaps) {
        if (!has(raised, a) || !has(raised, b)) continue;
        std::lock_guard lock(g_said_mu);
        if (g_said.emplace(a.lo, b.lo).second)
            logf(KILN_LOG_WARN, "visuals: two hidden regions (shape %s of %s, shape %s of %s) overlap on one character and add up "
                                "wrongly", hex(a).c_str(), p.mods_of(a).c_str(), hex(b).c_str(), p.mods_of(b).c_str());
    }
}

}  // namespace

void regions_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

void regions_ready(const KilnCapsApi* caps, bool drawn) {
    g_caps = caps;
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only; a server accepts the calls");
        return;
    }
    if (caps && kiln_caps_held(caps, ks(kCap))) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
        return;
    }
    if (!drawn) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
               "parts in mods' places are not drawn here, and their stage hides the regions");
        return;
    }
    if (!resolve()) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "this game build's blend shape list isn't verified");
        return;
    }
    const auto* assets = static_cast<const KilnAssetsApi*>(g_api->service(ks(KILN_ASSETS_SERVICE), KILN_ASSETS_VERSION));
    if (!assets || assets->header.size < offsetof(KilnAssetsApi, when_resources_ready) + sizeof(void*) ||
        !assets->when_resources_ready || !assets->resource_read || !assets->resource_put || !assets->blob_read ||
        !assets->blob_add) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "kiln.assets or its resource callbacks are unavailable");
        return;
    }
    g_assets = assets;
    const auto* inside =
        static_cast<const KilnAssetsInternalApi*>(g_api->service(ks(KILN_ASSETS_INTERNAL_SERVICE), KILN_ASSETS_INTERNAL_VERSION));
    if (inside && inside->header.size >= offsetof(KilnAssetsInternalApi, serves) + sizeof inside->serves &&
        inside->registry_generation && inside->composed_by && inside->serves)
        g_inside = inside;
    try {
        g_folders = mod_folders();
    } catch (const std::exception& e) {
        logf(KILN_LOG_WARN, "visuals: the mod folders could not be listed for region files: %s", e.what());
    }
    g_on.store(true, std::memory_order_release);
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    // at once, on this thread, when the resources are up already
    if (assets->when_resources_ready(&on_resources_ready, nullptr) != KILN_OK)
        regions_fail("kiln.assets has no resource service on this build");
}

void regions_unload() { g_on.store(false, std::memory_order_release); }

void regions_refresh() {
    if (!g_inside || !regions_active()) return;
    const uint64_t now = g_inside->registry_generation();
    std::lock_guard lock(g_join_mu);
    if (!g_joins || g_joins->registry == now) return;
    try {
        const Published* was = g_published.load(std::memory_order_acquire);
        auto next = std::make_unique<Published>();
        bool changed = false;
        for (const Model& m : was->models) {
            const KilnAssetKey key = key_of(m.guid);
            if (g_inside->serves(g_owner, &key)) {
                next->models.push_back(m);
                next->all.insert(next->all.end(), m.shapes.begin(), m.shapes.end());
                for (const kpl::Guid& s : m.shapes) next->from.emplace_back(s, was->mods_of(s));
                continue;
            }
            changed = true;
            const Key at{m.guid.lo, m.guid.hi};
            const std::vector<const File*>& files = g_joins->by_model.at(at);
            const std::string name = hex(m.guid), mods = mods_in(files);
            if (++g_joins->count[at] <= kMaxJoins && join_model(g_joins->layout, m.guid, files, next.get()))
                logf(KILN_LOG_INFO, "visuals: model %s comes from another copy now (a mod replaced it, or took its own back): the "
                                    "hidden regions of %s are added to that one too, from the next time the game loads the model",
                     name.c_str(), mods.c_str());
            else
                logf(KILN_LOG_WARN, "visuals: another mod replaces model %s, so the regions of %s are not hidden on it "
                                    "(kiln/state/registry.json has the mods that changed it)", name.c_str(), mods.c_str());
        }
        if (changed) publish_locked(std::move(next));
        g_joins->registry = g_inside->registry_generation();
    } catch (const std::exception& e) {
        g_joins->registry = now;
        logf(KILN_LOG_WARN, "visuals: the models with hidden regions could not be looked at again: %s", e.what());
    }
}

bool regions_active() {
    const Published* p = g_published.load(std::memory_order_acquire);
    return p && !p->models.empty() && g_on.load(std::memory_order_acquire);
}

void regions_fail(const char* why) {
    if (!g_on.exchange(false)) return;
    logf(KILN_LOG_WARN, "visuals: hidden body regions are off here: %s", why);
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

bool regions_apply(void* renderer, uint32_t handle, const uint8_t model[16], const std::vector<kpl::Guid>& wanted,
                   const char** faulted, kvis::seh::Fault* fault) {
    const Published* p = g_published.load(std::memory_order_acquire);
    if (!p || !renderer || !handle || !g_on.load(std::memory_order_acquire)) return false;
    const kpl::Guid guid = kpl::Guid::of(model);
    const auto m = std::find_if(p->models.begin(), p->models.end(), [&](const Model& x) { return x.guid == guid; });
    if (m == p->models.end()) return false;
    void* raw_inst = nullptr;
    if (!kvis::seh::guarded([&] { raw_inst = g_calls.lookup(renderer, handle); }, fault)) {
        *faulted = "InstanceLookup";
        return false;
    }
    const auto instance = reinterpret_cast<uintptr_t>(raw_inst);
    if (instance < kMinUser) return false;
    uint8_t count = 0;
    Blend have[kMaxRaised]{};
    if (!kvis::seh::copy_in(instance + g_cst.count, &count, sizeof count) || count > kMaxRaised ||
        (count && !kvis::seh::copy_in(instance + g_cst.entries, have, count * sizeof(Blend))))
        return false;  // not the list Kiln knows: nothing is written
    std::vector<kpl::Guid> mine;
    mine.reserve(wanted.size());
    for (const kpl::Guid& g : wanted)
        if (has(m->shapes, g)) mine.push_back(g);
    Blend list[kMaxRaised]{};
    bool over = false;
    const uint32_t n = raise(have, count, p->all, mine, list, &over);
    if (n != count || std::memcmp(list, have, n * sizeof(Blend)) != 0) {
        const Span entries{list, n};
        if (!kvis::seh::guarded([&] { g_calls.blend(renderer, handle, &entries); }, fault)) {
            *faulted = "InstanceSetBlendShapes";
            return false;
        }
    }
    if (over) {
        std::lock_guard lock(g_said_mu);
        for (const kpl::Guid& g : mine) {
            if (std::any_of(list, list + n, [&](const Blend& b) { return kpl::Guid::of(b.shape) == g; })) continue;
            if (g_over_said.emplace(g.lo, g.hi).second)
                logf(KILN_LOG_WARN, "visuals: a hidden region of %s (shape %s) stays visible on a character: the game raises at most 4 "
                                    "shapes on one model, its own included, and the ones before it took them",
                     p->mods_of(g).c_str(), hex(g).c_str());
        }
    }
    if (mine.size() > 1) warn_overlap(*p, *m, mine);
    return std::any_of(list, list + n, [&](const Blend& b) { return has(p->all, kpl::Guid::of(b.shape)); });
}

}  // namespace kbr
