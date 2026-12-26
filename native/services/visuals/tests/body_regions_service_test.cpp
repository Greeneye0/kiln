// SPDX-License-Identifier: MIT
// The hidden regions service (body_regions.cpp) against fake core services: it finds the region files in the mods' folders,
// reads the model and its blob through kiln.assets, puts the joined copy over what was served, joins again into the copy a
// mod puts there later, and sets a slot instance's blend list.
// The game's side (the instance, its lookup and its setter) is a fake that keeps the list as the instance does.
// Run: body_regions_service_test <data directory> <scratch directory>.
#include <unistd.h>

#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <map>
#include <nlohmann/json.hpp>
#include <string>
#include <vector>

#include "body_regions.h"
#include "body_regions_core.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"

#include "../../assets/kiln_assets_internal.h"

namespace fs = std::filesystem;

namespace kvis::seh {
bool copy_in(uintptr_t addr, void* dst, size_t n) {
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}
bool run_guarded(void (*fn)(void*), void* ctx, Fault* fault) {
    try {
        fn(ctx);
        return true;
    } catch (...) {
        *fault = {0xc0000005u, 0};
        return false;
    }
}
}  // namespace kvis::seh

static int failures = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #c); \
            ++failures;                                             \
        }                                                           \
    } while (0)

using Bytes = std::vector<uint8_t>;

static Bytes file(const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return Bytes((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}
static void write(const fs::path& path, const void* data, size_t n) {
    std::ofstream out(path, std::ios::binary | std::ios::trunc);
    out.write(static_cast<const char*>(data), static_cast<std::streamsize>(n));
}

// ---- kiln.types: the fields the service asks for, as the game's reflection has them ----

struct FakeField {
    const char* name;
    uint32_t offset, size;
};
struct FakeType {
    const char* name;
    uint8_t kind;
    uint32_t size;
    std::vector<FakeField> fields;
    std::vector<std::pair<const char*, int64_t>> values;
};
static const std::vector<FakeType> kTypes = {
    {"keen::RenderModel", KILN_TYPE_STRUCT, 352,
     {{"meshes", 108, 8}, {"lods", 116, 8}, {"blendShapes", 144, 8}, {"blendShapeMask", 152, 4}, {"renderData", 272, 32},
      {"indexData", 304, 8}, {"meshletData", 312, 8}, {"vertexData", 320, 8}, {"skinningData", 328, 8}, {"blendShapeData", 336, 8}}, {}},
    {"keen::ResourceContentReference", KILN_TYPE_STRUCT, 32, {{"hash", 0, 16}}, {}},
    {"keen::RenderModelMesh", KILN_TYPE_STRUCT, 56,
     {{"vertexCount", 20, 4}, {"indexOffset", 24, 4}, {"indexCount", 28, 4}, {"vertexDataByteOffset", 40, 4},
      {"blendShapeByteOffset", 44, 4}, {"skinVertexOffset", 48, 4}, {"vertexFormat", 52, 1}, {"vertexStride", 53, 1},
      {"clothMeshIndex", 54, 1}, {"positionQuantization", 55, 1}}, {}},
    {"keen::RenderModelLod", KILN_TYPE_STRUCT, 12, {{"meshOffset", 0, 4}, {"meshCount", 4, 4}}, {}},
    {"keen::RenderVertexFormat", KILN_TYPE_ENUM, 1, {}, {{"P", 0}, {"PNTCT", 4}}},
    {"keen::VertexPositionQuantization", KILN_TYPE_ENUM, 1, {}, {{"none", 0}, {"x21y21z21_unorm", 1}}},
};
// a field's type is told by its size alone: entries 1..32 of this array
static char g_leaf[33];
static const KilnType* handle(const FakeType& t) { return reinterpret_cast<const KilnType*>(&t); }
static KilnTypesApi g_types{};
static nlohmann::json g_fixture_types;
static bool g_use_fixture = false;

static const KilnType* fixture_lookup(std::string_view name) {
    for (const auto& t : g_fixture_types)
        if (t.at("name").get_ref<const std::string&>() == name) return reinterpret_cast<const KilnType*>(&t);
    return nullptr;
}

static void types_setup() {
    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = [](KilnStr name) -> const KilnType* {
        if (g_use_fixture) return fixture_lookup({name.ptr, name.len});
        for (const FakeType& t : kTypes)
            if (std::string_view(t.name) == std::string_view(name.ptr, name.len)) return handle(t);
        return nullptr;
    };
    g_types.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
        if (g_use_fixture) {
            const auto& j = *reinterpret_cast<const nlohmann::json*>(type);
            out->kind = j.at("kind");
            out->type_size = j.at("size");
            out->field_count = j.at("count");
            if (!j.at("inner").is_null()) out->inner = fixture_lookup(j.at("inner").get<std::string>());
            return KILN_OK;
        }
        const char* p = reinterpret_cast<const char*>(type);
        if (p >= g_leaf && p < g_leaf + sizeof g_leaf) {
            out->kind = KILN_TYPE_U32;
            out->type_size = static_cast<uint32_t>(p - g_leaf);
            return KILN_OK;
        }
        const auto* t = reinterpret_cast<const FakeType*>(type);
        out->kind = t->kind;
        out->type_size = t->size;
        out->field_count = static_cast<uint32_t>(t->kind == KILN_TYPE_ENUM ? t->values.size() : t->fields.size());
        return KILN_OK;
    };
    g_types.type_field = [](const KilnType* type, uint32_t i, KilnTypeField* out) -> KilnResult {
        if (g_use_fixture) {
            const auto& fields = reinterpret_cast<const nlohmann::json*>(type)->at("fields");
            if (i >= fields.size()) return KILN_ERR_NOT_FOUND;
            const auto& j = fields.at(i);
            const auto& name = j.at("name").get_ref<const std::string&>();
            out->name = {name.data(), name.size()};
            out->offset = j.at("offset").get<uint64_t>();
            out->type = fixture_lookup(j.at("type").get<std::string>());
            return KILN_OK;
        }
        const auto* t = reinterpret_cast<const FakeType*>(type);
        if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
        out->name = {t->fields[i].name, std::strlen(t->fields[i].name)};
        out->offset = t->fields[i].offset;
        out->type = reinterpret_cast<const KilnType*>(g_leaf + t->fields[i].size);
        return KILN_OK;
    };
    g_types.type_enum = [](const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        if (g_use_fixture) {
            const auto& vals = reinterpret_cast<const nlohmann::json*>(type)->at("values");
            if (i >= vals.size()) return KILN_ERR_NOT_FOUND;
            const auto& j = vals.at(i);
            const auto& n = j.at("name").get_ref<const std::string&>();
            *name = {n.data(), n.size()};
            *value = j.at("value").get<int64_t>();
            return KILN_OK;
        }
        const auto* t = reinterpret_cast<const FakeType*>(type);
        if (i >= t->values.size()) return KILN_ERR_NOT_FOUND;
        *name = {t->values[i].first, std::strlen(t->values[i].first)};
        *value = t->values[i].second;
        return KILN_OK;
    };
}

// ---- kiln.assets: one model and its blob; what is put and added ----

static Bytes g_model, g_blob, g_put, g_added;
static uint8_t g_model_guid[16];
static uint32_t g_put_flags = 0, g_puts = 0;
static KilnAssetsApi g_assets{};
// kiln.internal.assets: whose copy is served, as the store answers it; `g_model` is what a read gives
static uint64_t g_generation = 1;
static bool g_ours = false;
static std::string g_composed;
static KilnAssetsInternalApi g_inside{};
// a mod's own copy of the model is served from now on
static void mod_puts(const Bytes& model) {
    g_model = model;
    g_ours = false;
    ++g_generation;
}

static KilnResult copy_out(const Bytes& from, void* to, size_t cap, size_t* len) {
    if (len) *len = from.size();
    if (cap < from.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(to, from.data(), from.size());
    return KILN_OK;
}

static void assets_setup() {
    g_assets.header = {sizeof g_assets, KILN_ASSETS_VERSION};
    g_assets.resource_read = [](const KilnAssetKey* k, void* b, size_t c, size_t* n) -> KilnResult {
        if (std::memcmp(k->guid, g_model_guid, 16) != 0 || k->type != 0x177394c7u) return KILN_ERR_NOT_FOUND;
        return copy_out(g_model, b, c, n);
    };
    g_assets.resource_put = [](KilnOwner, const KilnAssetKey*, const void* d, size_t n, uint32_t flags) -> KilnResult {
        g_put.assign(static_cast<const uint8_t*>(d), static_cast<const uint8_t*>(d) + n);
        g_put_flags = flags;
        ++g_puts;
        g_ours = true;
        ++g_generation;
        return KILN_OK;
    };
    g_assets.blob_read = [](const KilnContentHash* h, void* b, size_t c, size_t* n) -> KilnResult {
        if (h->size != g_blob.size()) return KILN_ERR_NOT_FOUND;
        return copy_out(g_blob, b, c, n);
    };
    g_assets.blob_add = [](KilnOwner, const void* d, size_t n, KilnContentHash* out) -> KilnResult {
        g_added.assign(static_cast<const uint8_t*>(d), static_cast<const uint8_t*>(d) + n);
        *out = {static_cast<uint32_t>(n), 0x11111111u, 0x22222222u, 0x33333333u};
        return KILN_OK;
    };
    g_assets.when_resources_ready = [](void(KILN_CALL * fn)(void*), void* user) -> KilnResult {
        fn(user);
        return KILN_OK;
    };
}

static void inside_setup() {
    g_inside.header = {sizeof g_inside, KILN_ASSETS_INTERNAL_VERSION};
    g_inside.registry_generation = [] { return g_generation; };
    g_inside.composed_by = [](const KilnAssetKey*, KilnStr mods, uint32_t) { g_composed.assign(mods.ptr, mods.len); };
    g_inside.serves = [](KilnOwner owner, const KilnAssetKey*) -> uint32_t { return owner == 7 && g_ours; };
}
static size_t times(const std::string& log, const char* text) {
    size_t n = 0;
    for (size_t at = log.find(text); at != std::string::npos; at = log.find(text, at + 1)) ++n;
    return n;
}

// ---- the game's instance: count byte behind 4 entries of 20 bytes, as sigdb finds them ----

constexpr uint32_t kEntries = 0x14c, kCount = 0x19c;
static std::map<uint32_t, std::vector<uint8_t>> g_instances;
static int g_sets = 0;
static bool g_blend_fault = false;
struct Span {
    const void* data;
    uint64_t count;
};
static void* fake_lookup(void*, uint32_t h) {
    const auto it = g_instances.find(h);
    return it == g_instances.end() ? nullptr : it->second.data();
}
static void fake_blend(void*, uint32_t h, const void* span) {
    if (g_blend_fault) throw 1;
    const auto* s = static_cast<const Span*>(span);
    ++g_sets;
    auto& i = g_instances.at(h);
    i[kCount] = static_cast<uint8_t>(s->count);
    std::memcpy(i.data() + kEntries, s->data, s->count * sizeof(kbr::Blend));
}

// ---- the core ----

static std::string g_state_dir, g_log;
static uint32_t g_cap_state = 99, g_cap_reason = 99;
static KilnCapsApi g_caps{};

static KilnApi api_setup() {
    KilnApi a{};
    a.size = sizeof a;
    a.log = [](KilnOwner, int32_t, KilnStr t) { g_log.append(t.ptr, t.len).push_back('\n'); };
    a.feature = [](KilnStr) { return true; };
    a.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    a.path = [](int32_t kind, char* b, size_t c, size_t* n) -> KilnResult {
        if (kind != KILN_PATH_STATE) return KILN_ERR_NOT_FOUND;
        *n = g_state_dir.size();
        if (c <= g_state_dir.size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(b, g_state_dir.c_str(), g_state_dir.size() + 1);
        return KILN_OK;
    };
    a.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == "body/InstanceLookup") *out = reinterpret_cast<uintptr_t>(&fake_lookup);
        else if (n == "body/InstanceSetBlendShapes") *out = reinterpret_cast<uintptr_t>(&fake_blend);
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    a.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == "body/instance.blend_count") *out = kCount;
        else if (n == "body/instance.blend_entries") *out = kEntries;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    a.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_ASSETS_SERVICE) return &g_assets;
        if (n == KILN_ASSETS_INTERNAL_SERVICE) return &g_inside;
        if (n == KILN_TYPES_SERVICE) return &g_types;
        return nullptr;
    };
    return a;
}

static std::vector<kbr::Blend> list_of(uint32_t h) {
    const auto& i = g_instances.at(h);
    std::vector<kbr::Blend> out(i[kCount]);
    if (!out.empty()) std::memcpy(out.data(), i.data() + kEntries, out.size() * sizeof(kbr::Blend));
    return out;
}

static const char* g_faulted = nullptr;
static kvis::seh::Fault g_fault;
static bool apply(void* renderer, uint32_t handle, const uint8_t model[16], const std::vector<kpl::Guid>& wanted) {
    return kbr::regions_apply(renderer, handle, model, wanted, &g_faulted, &g_fault);
}

int main(int argc, char** argv) {
    if (argc < 3) return 2;
    const fs::path data = argv[1], scratch = fs::absolute(argv[2]);
    if (argc >= 4) {
        g_fixture_types = nlohmann::json::parse(std::ifstream(argv[3])).at("types");
        g_use_fixture = true;
    }
    g_model = file(data / "body_regions_head.model");
    g_blob = file(data / "body_regions_head.blob");
    const Bytes sides = file(data / "body_regions_head_sides.region"), top = file(data / "body_regions_head_top.region");
    CHECK(!g_model.empty() && !g_blob.empty() && !sides.empty() && !top.empty());
    if (failures) return 1;
    // the renderData hash at 272 says how long the blob is
    CHECK(kbr::u32(g_model.data() + 272) == g_blob.size());
    const kpl::Guid sides_shape = kpl::Guid::of(sides.data() + 24), top_shape = kpl::Guid::of(top.data() + 24);
    std::memcpy(g_model_guid, sides.data() + 8, 16);

    // two mods: the first has the sides, a broken file and one that is not a region file's name; the second has the top
    const fs::path one = scratch / "mod-one", two = scratch / "mod-two", cooked_one = one / "assets" / "cooked",
                   cooked_two = two / "assets" / "cooked", state = scratch / "state";
    fs::create_directories(cooked_one);
    fs::create_directories(cooked_two);
    fs::create_directories(state);
    write(cooked_one / "a.region", sides.data(), sides.size());
    write(cooked_one / "broken.region", sides.data(), 40);
    write(cooked_one / "top.other", top.data(), top.size());
    write(cooked_two / "b.region", top.data(), top.size());
    g_state_dir = state.string();
    const std::string index = "{\"format\":1,\"pid\":" + std::to_string(getpid()) + ",\"mods\":[{\"directory\":\"" + one.string() +
                              "\",\"source\":\"" + one.string() + "\"},{\"directory\":\"" + two.string() + "\",\"source\":\"" +
                              two.string() + "\"}]}";
    write(state / ("mod-files-" + std::to_string(getpid()) + ".json"), index.data(), index.size());

    types_setup();
    assets_setup();
    inside_setup();
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr, uint32_t s, uint32_t r, KilnStr) -> KilnResult {
        g_cap_state = s;
        g_cap_reason = r;
        return KILN_OK;
    };
    static const KilnApi api = api_setup();
    kbr::regions_init(&api, 7);
    CHECK(!kbr::regions_active());

    // a mod replaced the model before Kiln looked: its shape is another, so nothing is joined, and the line names whose
    // regions are missing
    const Bytes stock = g_model;
    Bytes reshaped = stock;
    reshaped[276] ^= 0xff;  // renderData's hash: other vertices
    g_model = reshaped;
    kbr::regions_ready(&g_caps, true);
    CHECK(!kbr::regions_active() && g_puts == 0);
    CHECK(g_log.find("(mod-one) is left out") != std::string::npos && g_log.find("(mod-two) is left out") != std::string::npos);
    g_model = stock;
    g_log.clear();
    kbr::regions_ready(&g_caps, true);

    // one copy of the model with both regions, over the game's, its blob hash in place; the key stays open for mods
    CHECK(g_cap_state == KILN_CAP_AVAILABLE);
    CHECK(kbr::regions_active());
    CHECK(g_puts == 1 && g_put_flags == KILN_ASSET_PUT_OVERRIDE);
    CHECK(g_composed == "mod-one, mod-two");
    CHECK(g_log.find("region file left out") != std::string::npos && g_log.find("broken.region") != std::string::npos);
    CHECK(g_log.find("2 shape(s) added to 1 model(s) from 2 region file(s)") != std::string::npos);
    CHECK(g_put.size() > g_model.size() && g_added.size() > g_blob.size());
    if (g_put.size() >= 280) {
        CHECK(kbr::u32(g_put.data() + 272) == g_added.size() && kbr::u32(g_put.data() + 276) == 0x11111111u);
        CHECK(kbr::u32(g_put.data() + 148) == 3);  // its own shape and the two
    }

    // ---- the slot's list ----
    void* const renderer = &g_sets;
    const kpl::Guid game{77, 88}, unknown{5, 5};
    g_instances[9].assign(0x1b0, 0);
    kbr::Blend own{};
    game.put(own.shape);
    own.weight = 0.5f;
    std::memcpy(g_instances[9].data() + kEntries, &own, sizeof own);
    g_instances[9][kCount] = 1;

    CHECK(apply(renderer, 9, g_model_guid, {top_shape, unknown}));
    auto list = list_of(9);
    CHECK(g_sets == 1 && list.size() == 2 && kpl::Guid::of(list[0].shape) == game && list[0].weight == 0.5f &&
          kpl::Guid::of(list[1].shape) == top_shape && list[1].weight == 1.0f);
    CHECK(apply(renderer, 9, g_model_guid, {top_shape}) && g_sets == 1);  // the same: nothing is set again
    CHECK(apply(renderer, 9, g_model_guid, {sides_shape, top_shape}) && g_sets == 2 && list_of(9).size() == 3);
    CHECK(!apply(renderer, 9, g_model_guid, {}) && g_sets == 3 && list_of(9).size() == 1);
    // no such instance, another model, a count the instance cannot have: nothing is written
    uint8_t other[16]{1};
    CHECK(!apply(renderer, 10, g_model_guid, {top_shape}));
    CHECK(!apply(renderer, 9, other, {top_shape}));
    g_instances[9][kCount] = 9;
    CHECK(!apply(renderer, 9, g_model_guid, {top_shape}) && g_sets == 3);

    // four of the game's own are raised already: the region stays visible, and the line names its mod, once
    for (uint8_t i = 0; i < 4; ++i) {
        kpl::Guid{100u + i, 1}.put(own.shape);
        std::memcpy(g_instances[9].data() + kEntries + i * sizeof own, &own, sizeof own);
    }
    g_instances[9][kCount] = 4;
    CHECK(!apply(renderer, 9, g_model_guid, {top_shape}) && g_sets == 3);
    CHECK(!apply(renderer, 9, g_model_guid, {top_shape}));
    CHECK(times(g_log, "a hidden region of mod-two") == 1 && times(g_log, "stays visible") == 1);
    g_instances[9][kCount] = 0;

    // ---- another mod replaces the model later ----
    kbr::regions_refresh();  // nothing changed since the join: nothing is read or put
    CHECK(g_puts == 1);
    ++g_generation;  // another resource changed
    kbr::regions_refresh();
    CHECK(g_puts == 1);
    // the same vertices (other materials, say): joined into the mod's copy
    Bytes painted = stock;
    painted[0] ^= 1;
    mod_puts(painted);
    g_composed.clear();
    kbr::regions_refresh();
    CHECK(g_puts == 2 && g_ours && g_composed == "mod-one, mod-two" && g_put[0] == painted[0]);
    CHECK(times(g_log, "comes from another copy now") == 1);
    CHECK(apply(renderer, 9, g_model_guid, {top_shape}));
    kbr::regions_refresh();
    CHECK(g_puts == 2);
    // a mod that puts its copy back each time wins in the end
    for (int i = 0; i < 20; ++i) {
        mod_puts(painted);
        kbr::regions_refresh();
    }
    CHECK(g_puts == 9 && !g_ours && !kbr::regions_active());
    CHECK(times(g_log, "another mod replaces model") == 1 && !apply(renderer, 9, g_model_guid, {top_shape}));
    // other vertices: the mod's copy stays as it is
    g_model = stock;
    kbr::regions_ready(&g_caps, true);
    CHECK(kbr::regions_active() && g_puts == 10);
    mod_puts(reshaped);
    kbr::regions_refresh();
    CHECK(g_puts == 10 && !g_ours && !kbr::regions_active() && times(g_log, "another mod replaces model") == 2);
    g_model = stock;
    kbr::regions_ready(&g_caps, true);

    // a fault in InstanceSetBlendShapes is handed to the stage, which turns both features off (body_places_stage_test.cpp)
    CHECK(!g_faulted);
    g_blend_fault = true;
    CHECK(!apply(renderer, 9, g_model_guid, {sides_shape}));
    g_blend_fault = false;
    CHECK(g_faulted && std::string(g_faulted) == "InstanceSetBlendShapes" && g_fault.code == 0xc0000005u);
    kbr::regions_fail("the game's InstanceSetBlendShapes faulted");
    CHECK(!kbr::regions_active() && g_cap_state == KILN_CAP_UNAVAILABLE && g_cap_reason == KILN_CAP_REASON_FAULTED);

    kbr::regions_unload();
    CHECK(!kbr::regions_active() && !apply(renderer, 9, g_model_guid, {top_shape}));

    // a server, and a side where parts are not drawn, read nothing
    kbr::regions_ready(&g_caps, false);
    CHECK(g_cap_state == KILN_CAP_UNAVAILABLE && g_cap_reason == KILN_CAP_REASON_SERVICE_MISSING && g_puts == 11);

    if (failures) std::printf("body_regions_service_test: %d failure(s)\n%s", failures, g_log.c_str());
    else std::printf("body_regions_service_test: ok\n");
    return failures ? 1 : 0;
}
