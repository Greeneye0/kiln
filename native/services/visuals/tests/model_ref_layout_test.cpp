// SPDX-License-Identifier: MIT
// Exercise the production layout discovery and byte reader against the cooker's reflection snapshot.
#include <cassert>
#include <fstream>
#include <nlohmann/json.hpp>
#include "../model_ref.cpp"

bool kvis::seh::copy_in(uintptr_t addr, void* dst, size_t n) {
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
}

namespace {
using Json = nlohmann::json;
Json types;
KilnTypesApi reflection{};
KilnGamedataApi data{};
KilnAssetsApi assets{};
std::vector<uint8_t> bytes;
const KilnModelRefApi* resolver = nullptr;

const KilnType* lookup(std::string_view name) {
    for (const auto& t : types)
        if (t.at("name").get_ref<const std::string&>() == name) return reinterpret_cast<const KilnType*>(&t);
    return nullptr;
}

const void* service(KilnStr key, uint32_t) {
    const std::string_view name(key.ptr, key.len);
    if (name == KILN_TYPES_SERVICE) return &reflection;
    if (name == KILN_GAMEDATA_SERVICE) return &data;
    if (name == KILN_ASSETS_SERVICE) return &assets;
    return nullptr;
}
}  // namespace

int main(int argc, char** argv) {
    assert(argc == 2);
    types = Json::parse(std::ifstream(argv[1])).at("types");
    reflection.header = {sizeof reflection, KILN_TYPES_VERSION};
    reflection.type_by_name = [](KilnStr n) { return lookup({n.ptr, n.len}); };
    reflection.type_info = [](const KilnType* t, KilnTypeInfo* info) -> KilnResult {
        const auto& j = *reinterpret_cast<const Json*>(t);
        info->kind = j.at("kind");
        info->type_size = j.at("size");
        info->field_count = j.at("count");
        if (info->kind == KILN_TYPE_TYPEDEF) info->inner = lookup(j.at("inner").get<std::string>());
        return KILN_OK;
    };
    reflection.type_field = [](const KilnType* t, uint32_t i, KilnTypeField* f) -> KilnResult {
        const auto& j = reinterpret_cast<const Json*>(t)->at("fields").at(i);
        const auto& name = j.at("name").get_ref<const std::string&>();
        *f = {{name.data(), name.size()}, lookup(j.at("type").get<std::string>()), j.at("offset").get<uint64_t>()};
        return KILN_OK;
    };
    reflection.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    api.side = [] { return uint32_t{KILN_SIDE_CLIENT}; };
    api.register_service = [](KilnOwner, KilnStr, const void* table) -> KilnResult {
        resolver = static_cast<const KilnModelRefApi*>(table);
        return KILN_OK;
    };
    assert(kmr::model_ref_register(&api, 1) == KILN_OK);
    KilnModelRefStatus status{};
    status.size = sizeof status;
    assert(resolver->status(&status) == KILN_OK);
    if (!status.layout_ok) std::fprintf(stderr, "RenderModel reflection: %s\n", status.detail);
    assert(status.layout_ok);
    data.header = {sizeof data, KILN_GAMEDATA_VERSION};
    data.find = [](uint32_t, KilnStr, KilnGdEntry* e) -> KilnResult { e->guid[0] = 5; return KILN_OK; };
    data.get = [](uint32_t, uint32_t, KilnStr, KilnContentValue* v, KilnContentValue*) -> KilnResult {
        v->type = KILN_CV_GUID;
        v->guid[0] = 7;
        return KILN_OK;
    };
    assets.header = {sizeof assets, KILN_ASSETS_VERSION};
    assets.resource_data = [](const KilnAssetKey* key, const void** p, size_t* len) -> KilnResult {
        assert(key->guid[0] == 7 && key->type == reinterpret_cast<const Json*>(lookup("keen::RenderModel"))->at("hash"));
        *p = bytes.data();
        *len = bytes.size();
        return KILN_OK;
    };
    // A padded model box. The fourth float in either vector is not a coordinate.
    bytes.resize(352 + 56 + 12 + 20);
    const float bounds[] = {-3, -2, -1, -999, 4, 5, 6, 999};
    std::memcpy(bytes.data() + 16, bounds, sizeof bounds);
    auto put = [](size_t at, uint32_t value) { std::memcpy(bytes.data() + at, &value, 4); };
    put(108, 352 - 108); put(112, 1); put(352 + 20, 3); put(352 + 28, 3);
    put(116, 408 - 116); put(120, 1); put(408 + 4, 1);
    put(92, 420 - 92); put(96, 1);
    KilnModelRef ref{};
    ref.size = sizeof ref;
    ref.kind = KILN_MODEL_REF_TEMPLATE;
    ref.template_guid[0] = 5;
    KilnModelDescriptor d{};
    d.size = sizeof d;
    assert(resolver->resolve(&ref, &d) == KILN_OK && !d.reason && (d.flags & KILN_MODEL_HAS_GEOMETRY));
    for (int i = 0; i < 3; ++i)
        assert(d.local_min[i] == bounds[i] && d.local_max[i] == bounds[i + 4]);
    std::puts("model-ref reflection and padded box: PASS");
}
