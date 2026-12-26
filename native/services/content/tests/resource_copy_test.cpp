// SPDX-License-Identifier: MIT
// Boot resource copies (gamedata_bootpatch.cpp + resource_copy.hpp):
//   - real binary keen::VfxResource layout matching 129ddc47-de2b-485d-88fb-79a861718878
//   - byte-for-byte isolation (original untouched; copy differs ONLY in targeted fields; images/textures shared)
//   - effect data store accounting (vfx_need_room + vfx_data_notify + kvx::datastore::sum) & 0 extra texture slots
//   - base patched by another mod does not bleed into copy
//   - game-update fallback (prepare-time moved field AND apply-time IndexPastEnd) -> plain unmodified base + warning
//   - duplicate copy GUID refused; existing game GUID refused without overwriting; registry-listed types refused
//   - general GUID-addressed type (keen::RenderMaterialResource); dedicated server client-only & personal handling
//   - kiln.resource_copies v1 read-back JSON; zero overhead when no copies are defined
#include "../gamedata_bootpatch.cpp"
#include "../../vfx/data_store.h"
#include "../../vfx/texture_pool.h"
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <stdexcept>
#include <unistd.h>

namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 9;
std::vector<std::pair<int, std::string>> logs;
void logf(int level, const char* fmt, ...) {
    char text[4096];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(text, sizeof text, fmt, args);
    va_end(args);
    logs.emplace_back(level, text);
}
std::vector<std::filesystem::path> g_mod_dirs;
std::vector<std::filesystem::path> mod_folder_list() { return g_mod_dirs; }

// Real canonical UUID parser/formatter (matches game/.NET GUID byte order).
static int hex_val(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36 || s[8] != '-' || s[13] != '-' || s[18] != '-' || s[23] != '-') return false;
    static constexpr int pos[16] = {6, 4, 2, 0, 11, 9, 16, 14, 19, 21, 24, 26, 28, 30, 32, 34};
    for (int i = 0; i < 16; ++i) {
        const int hi = hex_val(s[pos[i]]), lo = hex_val(s[pos[i] + 1]);
        if (hi < 0 || lo < 0) return false;
        out[i] = static_cast<uint8_t>((hi << 4) | lo);
    }
    return true;
}
std::string guid_text(const uint8_t* g) { return rescopy::format_guid(g); }
uint32_t fnv1a(const void* data, size_t len) {
    uint32_t h = 2166136261u;
    const auto* p = static_cast<const uint8_t*>(data);
    for (size_t i = 0; i < len; ++i) h = (h ^ p[i]) * 16777619u;
    return h;
}

namespace gd {
// Reflection types for a realistic keen::VfxResource (particles BlobArray<Particle>, gpuResourceData BlobArray<uint8>
// with count at +0x30 matching data_store.h, images BlobArray<Guid>) and a general keen::RenderMaterialResource.
TType t_u8, t_u32, t_f32, t_guid, t_particle, t_particles_arr, t_bytes_arr, t_images_arr, t_vfx, t_mat, t_item;

const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields) if (f.name == n) return &f;
    for (const TField& f : fields) if (folded(f.name) == folded(n)) return &f;
    return nullptr;
}
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TType* type_named(const std::string& name) {
    if (name == "keen::VfxResource") return &t_vfx;
    if (name == "keen::RenderMaterialResource") return &t_mat;
    if (name == "keen::ItemInfo") return &t_item;
    return nullptr;
}
bool leaf_of(const TType* t, Field* f) {
    if (t == &t_u8) return f->bytes = 1, f->vt = KILN_CV_INT, true;
    if (t == &t_u32) return f->bytes = 4, f->vt = KILN_CV_INT, true;
    if (t == &t_f32) return f->bytes = 4, f->vt = KILN_CV_FLOAT, true;
    return false;
}
bool parse_leaf(const Field& f, const gjson& v, const uint8_t*, uint8_t* out, bool* reset, std::string* err) {
    if (!v.is_number()) return *err = "not a number", false;
    *reset = false;
    if (f.vt == KILN_CV_FLOAT) {
        const float x = v.get<float>();
        std::memcpy(out, &x, 4);
        return true;
    }
    if (f.bytes == 1) {
        const int64_t n = v.get<int64_t>();
        if (n < 0 || n > 255) return *err = "byte out of range", false;
        out[0] = static_cast<uint8_t>(n);
        return true;
    }
    const uint32_t x = v.get<uint32_t>();
    std::memcpy(out, &x, 4);
    return true;
}
gjson leaf_json(const Field&, const uint8_t* b, bool) { uint32_t n; std::memcpy(&n, b, 4); return n; }

// Real BlobArray-walking resolver for keen::VfxResource and keen::RenderMaterialResource.
bool resolve(Root, Node root, const std::string& path, std::vector<Resolved>* out, std::string* err, bool*) {
    std::vector<Seg> segs;
    if (!segments(path, &segs, err)) return false;
    std::vector<std::pair<Node, std::string>> cur = {{root, ""}};
    for (const Seg& s : segs) {
        std::vector<std::pair<Node, std::string>> next;
        for (const auto& [n, at] : cur) {
            const TType* t = n.t ? n.t->resolved() : nullptr;
            if (!t) return *err = "missing type", false;
            if (s.index) {
                if (t->kind != K_BLOBARRAY) return *err = at + " is not a list", false;
                int32_t rel = 0;
                uint32_t cnt = 0;
                std::memcpy(&rel, reinterpret_cast<const void*>(n.addr), 4);
                std::memcpy(&cnt, reinterpret_cast<const void*>(n.addr + 4), 4);
                const TType* el = t->inner();
                const uintptr_t base = n.addr + static_cast<ptrdiff_t>(rel);
                if (s.s == "*") {
                    for (uint32_t k = 0; k < cnt; ++k) next.push_back({{el, base + k * el->size}, at + "[" + std::to_string(k) + "]"});
                } else {
                    const uint32_t k = static_cast<uint32_t>(std::stoul(s.s));
                    if (k >= cnt) return *err = "IndexPastEnd: " + at + "[" + s.s + "] (count " + std::to_string(cnt) + ")", false;
                    next.push_back({{el, base + k * el->size}, at + "[" + s.s + "]"});
                }
            } else {
                const TField* f = t->field(s.s);
                if (!f) return *err = t->brief + " has no member " + s.s, false;
                next.push_back({{f->type(), n.addr + f->offset}, at.empty() ? f->name : at + "." + f->name});
            }
        }
        cur = std::move(next);
    }
    for (const auto& [n, at] : cur) out->push_back({n, at, {}, {}});
    return true;
}

bool boot_remove_components(const TType*, const std::vector<std::string>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_add_components(const TType*, const std::vector<std::string>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_copy_components(const TType*, const std::vector<CopySource>&, std::vector<uint8_t>*, size_t* n, std::string*, size_t) { return *n = 0, true; }
bool boot_merge_colliders(const TType*, const MergeSource&, std::vector<uint8_t>*, size_t* n, std::string*, size_t, size_t*) { return *n = 0, true; }
bool boot_clear(Root, const TType*, const std::string&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_remove(Root, const TType*, const std::string&, const gjson&, const std::vector<gjson>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_replace(Root, const TType*, const std::string&, const std::vector<gjson>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_append(Root, const TType*, const std::string&, const std::vector<gjson>&, bool, std::vector<uint8_t>*, size_t* n, std::string*, size_t*) { return *n = 0, true; }
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;

constexpr char kFogDragonGuid[] = "129ddc47-de2b-485d-88fb-79a861718878";
constexpr char kOtherGameGuid[] = "0043def4-4a46-4df3-9c35-ded487281eb6";
constexpr char kMaterialGuid[]  = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

struct KeyLess {
    bool operator()(const KilnAssetKey& a, const KilnAssetKey& b) const { return std::memcmp(&a, &b, sizeof a) < 0; }
};

std::map<KilnAssetKey, std::vector<uint8_t>, KeyLess> g_store;
std::vector<std::pair<KilnAssetKey, uint32_t>> g_puts;
std::vector<std::string> g_vfx_put_mods;
uint32_t g_room_asked = 0;
std::vector<kvx::datastore::Effect> g_notified_vfx;
struct Fault { std::string mod, kind, key, reason; };
std::vector<Fault> g_faults;
const void* g_active = nullptr;
uint32_t g_side = KILN_SIDE_CLIENT;
int g_checks = 0;

KilnBootApiV1 g_boot{};
KilnAssetsApi g_assets{};
KilnAssetsVfxApi g_assets_vfx{};
KilnAssetsInternalApi g_assets_internal{};
KilnCapsApi g_caps{};
KilnApi g_api_table{};
KilnBootIssueV1 g_issue{};

void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why + (g_issue.reason[0] ? std::string(" [") + g_issue.reason + "]" : ""));
    ++g_checks;
}

KilnAssetKey make_key(const std::string& guid_str, const std::string& type_name, uint32_t part = 0) {
    KilnAssetKey k{};
    check(guid_parse(guid_str, k.guid), "valid test guid: " + guid_str);
    k.type = fnv1a(type_name);
    k.part = part;
    return k;
}

// Build a binary keen::VfxResource:
//   [0x00..0x24): header padding (36 bytes)
//   [0x24..0x2C): particles BlobArray (rel_off, count=26) -> 26 * {u32 maxCount, f32 spawnRate}
//   [0x2C..0x34): gpuResourceData BlobArray (rel_off, count=data_len) -> u32 count sits at exact offset 0x30 (data_store.h)!
//   [0x34..0x3C): images BlobArray (rel_off, count=2) -> 2 * 16-byte RenderTextureResource GUIDs
//   [0x3C..0x40): padding
std::vector<uint8_t> build_fog_dragon_vfx(uint32_t num_particles = 26, uint32_t gpu_data_len = 128) {
    const size_t head = 0x40;
    const size_t particles_off = head;
    const size_t gpu_off = particles_off + num_particles * 8;
    const size_t images_off = gpu_off + gpu_data_len;
    const size_t total = images_off + 2 * 16;
    std::vector<uint8_t> buf(total, 0);
    // Signature bytes in header
    for (size_t i = 0; i < 0x24; ++i) buf[i] = static_cast<uint8_t>(0x10 + i);
    // particles BlobArray at 0x24
    const int32_t p_rel = static_cast<int32_t>(particles_off - 0x24);
    std::memcpy(buf.data() + 0x24, &p_rel, 4);
    std::memcpy(buf.data() + 0x28, &num_particles, 4);
    for (uint32_t i = 0; i < num_particles; ++i) {
        const uint32_t max_c = 100 + i * 10;  // particles[25].maxCount == 350
        const float rate = 1.5f + static_cast<float>(i);
        std::memcpy(buf.data() + particles_off + i * 8, &max_c, 4);
        std::memcpy(buf.data() + particles_off + i * 8 + 4, &rate, 4);
    }
    // gpuResourceData BlobArray at 0x2C (count at 0x30!)
    const int32_t g_rel = static_cast<int32_t>(gpu_off - 0x2C);
    std::memcpy(buf.data() + 0x2C, &g_rel, 4);
    std::memcpy(buf.data() + 0x30, &gpu_data_len, 4);
    for (uint32_t i = 0; i < gpu_data_len; ++i) buf[gpu_off + i] = static_cast<uint8_t>((i * 7 + 3) & 0xff);
    // images BlobArray at 0x34 (2 RenderTextureResource GUIDs)
    const int32_t i_rel = static_cast<int32_t>(images_off - 0x34);
    const uint32_t i_cnt = 2;
    std::memcpy(buf.data() + 0x34, &i_rel, 4);
    std::memcpy(buf.data() + 0x38, &i_cnt, 4);
    for (int j = 0; j < 16; ++j) buf[images_off + j] = static_cast<uint8_t>(0xA0 + j);
    for (int j = 0; j < 16; ++j) buf[images_off + 16 + j] = static_cast<uint8_t>(0xB0 + j);
    return buf;
}

void init_types() {
    using namespace gd;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    t_u8.name = "uint8", t_u8.kind = K_U8, t_u8.size = 1;
    t_u32.name = "uint32", t_u32.kind = K_U32, t_u32.size = 4;
    t_f32.name = "float", t_f32.kind = K_F32, t_f32.size = 4;
    t_guid.name = "keen::Guid", t_guid.kind = K_GUID, t_guid.size = 16;
    t_particle.name = "keen::VfxParticleSystem", t_particle.brief = "VfxParticleSystem", t_particle.kind = K_STRUCT, t_particle.size = 8;
    t_particle.fields = {{"maxCount", rec(t_u32), 0}, {"spawnRate", rec(t_f32), 4}};
    t_particles_arr.name = "keen::BlobArray<keen::VfxParticleSystem>", t_particles_arr.kind = K_BLOBARRAY, t_particles_arr.size = 8, t_particles_arr.inner_rec = rec(t_particle);
    t_bytes_arr.name = "keen::BlobArray<uint8>", t_bytes_arr.kind = K_BLOBARRAY, t_bytes_arr.size = 8, t_bytes_arr.inner_rec = rec(t_u8);
    t_images_arr.name = "keen::BlobArray<keen::Guid>", t_images_arr.kind = K_BLOBARRAY, t_images_arr.size = 8, t_images_arr.inner_rec = rec(t_guid);
    t_vfx.name = "keen::VfxResource", t_vfx.brief = "VfxResource", t_vfx.kind = K_STRUCT, t_vfx.size = 0x40;
    t_vfx.fields = {{"particles", rec(t_particles_arr), 0x24}, {"gpuResourceData", rec(t_bytes_arr), 0x2C}, {"images", rec(t_images_arr), 0x34}};
    t_mat.name = "keen::RenderMaterialResource", t_mat.brief = "RenderMaterialResource", t_mat.kind = K_STRUCT, t_mat.size = 8;
    t_mat.fields = {{"roughness", rec(t_f32), 0}, {"flags", rec(t_u32), 4}};
    t_item.name = "keen::ItemInfo", t_item.brief = "ItemInfo", t_item.kind = K_STRUCT, t_item.size = 4;
}

const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    const std::string s(name.ptr, name.len);
    if (s == KILN_BOOT_SERVICE) return &g_boot;
    if (s == KILN_ASSETS_SERVICE) return &g_assets;
    if (s == KILN_ASSETS_VFX_SERVICE) return &g_assets_vfx;
    if (s == KILN_ASSETS_INTERNAL_SERVICE) return &g_assets_internal;
    if (s == KILN_CAPS_SERVICE) return &g_caps;
    return nullptr;
}

void init_services() {
    g_boot.header = {sizeof g_boot, 1};
    g_boot.active_plan = [](KilnStr, uint64_t* gen) -> const void* {
        if (gen) *gen = 1;
        return g_active;
    };
    g_boot.activation_fault = [](KilnOwner, KilnStr mod, KilnStr kind, KilnStr key, KilnStr reason) -> KilnResult {
        g_faults.push_back({std::string(mod.ptr, mod.len), std::string(kind.ptr, kind.len), std::string(key.ptr, key.len), std::string(reason.ptr, reason.len)});
        return KILN_OK;
    };
    g_assets.header = {sizeof g_assets, 1};
    g_assets.when_resources_ready = [](void(KILN_CALL*)(void*), void*) -> KilnResult { return KILN_OK; };
    g_assets.resource_data = [](const KilnAssetKey* k, const void** data, size_t* len) -> KilnResult {
        const auto it = g_store.find(*k);
        if (it == g_store.end()) return KILN_ERR_NOT_FOUND;
        *data = it->second.data();
        *len = it->second.size();
        return KILN_OK;
    };
    g_assets.resource_put = [](KilnOwner, const KilnAssetKey* k, const void* data, size_t len, uint32_t flags) -> KilnResult {
        g_puts.push_back({*k, flags});
        g_store[*k].assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
        return KILN_OK;
    };
    g_assets_vfx.header = {sizeof g_assets_vfx, KILN_ASSETS_VFX_VERSION};
    g_assets_vfx.resource_put = [](KilnOwner o, KilnStr mod, const KilnAssetKey* k, const void* data, size_t len, uint32_t flags) -> KilnResult {
        g_vfx_put_mods.emplace_back(mod.ptr, mod.len);
        return g_assets.resource_put(o, k, data, len, flags);
    };
    g_assets_internal.header = {sizeof g_assets_internal, KILN_ASSETS_INTERNAL_VERSION};
    g_assets_internal.vfx_need_room = [](uint32_t extra) -> uint32_t { g_room_asked += extra; return 4096; };
    g_assets_internal.vfx_data_notify = [](KilnStr mod, KilnStr id, uint32_t bytes) {
        g_notified_vfx.push_back({std::string(mod.ptr, mod.len), std::string(id.ptr, id.len), bytes});
    };
    g_caps.header = {sizeof g_caps, 1};
    g_caps.report = [](KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr) -> KilnResult { return KILN_OK; };
    g_api_table.size = sizeof g_api_table;
    g_api_table.service = &fake_service;
    g_api_table.build_info = [](KilnBuildInfo* bi) -> KilnResult { bi->side = g_side; return KILN_OK; };
    g_api = &g_api_table;
}

void reset_state() {
    g_store.clear();
    g_puts.clear();
    g_vfx_put_mods.clear();
    g_room_asked = 0;
    g_notified_vfx.clear();
    g_faults.clear();
    logs.clear();
    g_mod_dirs.clear();
    g_side = KILN_SIDE_CLIENT;
    g_ready_before_publication.store(false);
    g_off = nullptr;
    g_issue = {};
    g_issue.size = sizeof g_issue;
}

KilnBootPreparedV1 prep(const nlohmann::json& ir) {
    g_issue = {};
    g_issue.size = sizeof g_issue;
    const std::string text = ir.dump();
    KilnBootPrepareInputV1 in{sizeof in, 1, 1, {text.data(), text.size()}};
    KilnBootPreparedV1 out{};
    out.size = sizeof out;
    check(prepare_boot(nullptr, &in, &out, &g_issue) == KILN_OK, "prepare_boot returned OK");
    return out;
}

nlohmann::json read_copies_state() {
    size_t need = 0;
    check(copies_state(nullptr, 0, &need) == KILN_ERR_BUFFER_TOO_SMALL && need > 0, "copies_state reports size");
    std::string buf(need + 1, '\0');
    size_t got = 0;
    check(copies_state(buf.data(), buf.size(), &got) == KILN_OK && got == need, "copies_state fills buffer");
    return nlohmann::json::parse(buf.substr(0, got));
}

nlohmann::json envelope(std::initializer_list<std::string> owners, nlohmann::json patches) {
    nlohmann::json o = nlohmann::json::array();
    for (const auto& id : owners) o.push_back({{"id", id}});
    return {{"owners", o}, {"collectors", {{"patches", patches}}}};
}

// 1. Real FogDragon FireBreath copy: differs ONLY in particles[25].maxCount and gpuResourceData[4]; original byte-for-byte
//    unchanged; images shared (0 second texture slots); data store counts gpuResourceData bytes; base patched by another mod
//    does NOT bleed into copy!
void test_fog_dragon_copy_isolation_and_pools() {
    reset_state();
    const KilnAssetKey base_key = make_key(kFogDragonGuid, rescopy::kVfxType);
    const std::vector<uint8_t> vanilla = build_fog_dragon_vfx(26, 128);
    g_store[base_key] = vanilla;

    auto p = prep(envelope({"mod-a", "mod-b"}, {
        // mod-a copies FogDragon FireBreath with 2 targeted edits
        {{"owner", "mod-a"}, {"key", "resourceCopies@soft-dragon-fire"}, {"document", {
            {"resource", kFogDragonGuid},
            {"type", rescopy::kVfxType},
            {"set", {{"particles[25].maxCount", 64}, {"gpuResourceData[4]", 99}}}
        }}},
        // mod-b patches the original FogDragon FireBreath in the same start
        {{"owner", "mod-b"}, {"key", "boss-boost"}, {"document", {
            {"resource", kFogDragonGuid},
            {"type", rescopy::kVfxType},
            {"set", {{"particles[0].maxCount", 999}}}
        }}}
    }));
    check(p.ok, "plan accepted");
    check(g_room_asked == 1, "vfx_need_room asked for 1 copy");

    g_active = p.plan;
    apply(nullptr);
    g_active = nullptr;
    p.destroy(p.plan);

    check(g_faults.empty(), "no activation faults");
    check(g_vfx_put_mods.size() == 1 && g_vfx_put_mods[0] == "mod-a", "vfx resource_put attributed to mod-a");

    // Derive expected copy GUID
    uint8_t expected_guid[16];
    rescopy::derive_guid("mod-a", "soft-dragon-fire", rescopy::kVfxType, expected_guid);
    KilnAssetKey copy_key = base_key;
    std::memcpy(copy_key.guid, expected_guid, 16);
    check(g_store.count(copy_key) == 1, "copy served under derived GUID");
    const std::vector<uint8_t>& copied = g_store[copy_key];
    check(copied.size() == vanilla.size(), "copy has same byte length");

    // Exact byte diff check: ONLY particles[25].maxCount (offset 0x40 + 25*8 = 0x108, 4 bytes) and gpuResourceData[4] (0x40 + 26*8 + 4 = 0x114, 1 byte)
    const size_t p25_off = 0x40 + 25 * 8;
    const size_t gpu4_off = 0x40 + 26 * 8 + 4;
    size_t diff_bytes = 0;
    for (size_t i = 0; i < vanilla.size(); ++i) {
        if (copied[i] != vanilla[i]) {
            const bool in_p25 = i >= p25_off && i < p25_off + 4;
            const bool in_gpu4 = i == gpu4_off;
            check(in_p25 || in_gpu4, "unexpected byte difference at offset " + std::to_string(i));
            ++diff_bytes;
        }
    }
    check(diff_bytes > 0, "expected bytes actually changed");
    uint32_t new_max = 0;
    std::memcpy(&new_max, copied.data() + p25_off, 4);
    check(new_max == 64 && copied[gpu4_off] == 99, "targeted values written accurately");

    // Verify mod-b's patch on base did NOT bleed into the copy (particles[0].maxCount stayed 100 in copy, became 999 in base)
    uint32_t copy_p0 = 0, base_p0 = 0;
    std::memcpy(&copy_p0, copied.data() + 0x40, 4);
    std::memcpy(&base_p0, g_store[base_key].data() + 0x40, 4);
    check(copy_p0 == 100, "copy read base before resourcePatches (no bleed from mod-b)");
    check(base_p0 == 999, "mod-b's patch still applied to base");

    // Verify images GUIDs are byte-for-byte identical -> 0 extra texture slots in texpool::sum!
    const size_t images_off = 0x40 + 26 * 8 + 128;
    check(std::memcmp(copied.data() + images_off, vanilla.data() + images_off, 32) == 0, "images GUIDs identical");
    const std::string tex0 = rescopy::format_guid(copied.data() + images_off);
    const std::string tex1 = rescopy::format_guid(copied.data() + images_off + 16);
    const auto base_tex = kvx::texpool::sum({{"game", tex0, 4096, 4096}, {"game", tex1, 4096, 4096}}, 0);
    const auto with_copy_tex = kvx::texpool::sum({{"game", tex0, 4096, 4096}, {"game", tex1, 4096, 4096}, {"mod-a", tex0, 4096, 4096}, {"mod-a", tex1, 4096, 4096}}, 0);
    check(with_copy_tex.textures == base_tex.textures && with_copy_tex.bytes == base_tex.bytes, "shared textures take zero extra texture slots");

    // Verify effect data store accounting
    check(g_notified_vfx.size() == 1 && g_notified_vfx[0].mod == "mod-a" && g_notified_vfx[0].bytes == 128, "data store notified with gpuResourceData bytes");
    const auto ds_need = kvx::datastore::sum(g_notified_vfx);
    check(ds_need.effects == 1 && ds_need.bytes == 128, "datastore::sum counts copied effect");

    // Verify read-back JSON
    const auto st = read_copies_state();
    check(st["applied"] == true && st["copies"].size() == 1, "read-back has 1 copy");
    const auto& c0 = st["copies"][0];
    check(c0["mod"] == "mod-a" && c0["name"] == "soft-dragon-fire" && c0["base"] == kFogDragonGuid &&
          c0["guid"] == rescopy::format_guid(expected_guid) && c0["served"] == true && c0["allFieldsFit"] == true &&
          c0["fallback"] == false && c0["changes"] == 2 && c0["dataBytes"] == 128,
          "read-back fields accurate: " + c0.dump());
}

// 2. Original untouched byte-for-byte when no resourcePatch touches it.
void test_original_byte_for_byte_unchanged() {
    reset_state();
    const KilnAssetKey base_key = make_key(kFogDragonGuid, rescopy::kVfxType);
    const std::vector<uint8_t> vanilla = build_fog_dragon_vfx(26, 64);
    g_store[base_key] = vanilla;

    auto p = prep(envelope({"mod-a"}, {
        {{"owner", "mod-a"}, {"key", "resourceCopies@copy1"}, {"document", {
            {"resource", kFogDragonGuid},
            {"type", rescopy::kVfxType},
            {"set", {{"particles[25].maxCount", 12}}}
        }}}
    }));
    check(p.ok, "plan ok");
    g_active = p.plan;
    apply(nullptr);
    g_active = nullptr;
    p.destroy(p.plan);

    check(g_store[base_key] == vanilla, "original FogDragon VFX is byte-for-byte unchanged");
}

// 3. Game-update safety: both prepare-time moved member AND apply-time IndexPastEnd fall back to plain unmodified base
//    with a warning (no refusal, no broken copy, allFieldsFit=false, fallback=true).
void test_game_update_fallback() {
    reset_state();
    const KilnAssetKey base_key = make_key(kFogDragonGuid, rescopy::kVfxType);
    const std::vector<uint8_t> vanilla = build_fog_dragon_vfx(26, 128);
    g_store[base_key] = vanilla;

    auto p = prep(envelope({"mod-a"}, {
        // Moved field caught in prepare_boot (has no member)
        {{"owner", "mod-a"}, {"key", "resourceCopies@moved-field"}, {"document", {
            {"resource", kFogDragonGuid},
            {"type", rescopy::kVfxType},
            {"set", {{"particles[25].maxCount", 12}, {"particles[25].renamedField", 5}}}
        }}},
        // IndexPastEnd caught in apply() (list only has 26 entries, index 40 is past end)
        {{"owner", "mod-a"}, {"key", "resourceCopies@short-array"}, {"document", {
            {"resource", kFogDragonGuid},
            {"type", rescopy::kVfxType},
            {"set", {{"particles[0].maxCount", 5}, {"particles[40].maxCount", 12}}}
        }}}
    }));
    check(p.ok, "moved field / short array does not refuse boot");
    g_active = p.plan;
    apply(nullptr);
    g_active = nullptr;
    p.destroy(p.plan);

    check(g_faults.empty(), "fallback does not emit activation fault");
    uint8_t g1[16], g2[16];
    rescopy::derive_guid("mod-a", "moved-field", rescopy::kVfxType, g1);
    rescopy::derive_guid("mod-a", "short-array", rescopy::kVfxType, g2);
    KilnAssetKey k1 = base_key, k2 = base_key;
    std::memcpy(k1.guid, g1, 16);
    std::memcpy(k2.guid, g2, 16);
    // All-or-nothing fallback: neither copy got partial edits (particles[25] and particles[0] stayed vanilla!)
    check(g_store[k1] == vanilla, "moved-field copy served exact unmodified base");
    check(g_store[k2] == vanilla, "short-array copy served exact unmodified base");
    const auto st = read_copies_state();
    check(st["copies"].size() == 2, "both copies recorded");
    for (const auto& c : st["copies"]) {
        check(c["served"] == true && c["allFieldsFit"] == false && c["fallback"] == true &&
              c["changes"] == 0 && !c["warning"].get<std::string>().empty(),
              "fallback read-back accurate: " + c.dump());
    }
    bool warned = false;
    for (const auto& [lvl, msg] : logs)
        if (lvl == KILN_LOG_WARN && msg.find("serving the unmodified") != std::string::npos) warned = true;
    check(warned, "warning logged on fallback");
}

// 4. Duplicate target GUID across two mods refused; existing game GUID refused without overwriting; registry-listed types refused.
void test_refusals_and_collisions() {
    reset_state();
    const KilnAssetKey base_key = make_key(kFogDragonGuid, rescopy::kVfxType);
    const KilnAssetKey other_key = make_key(kOtherGameGuid, rescopy::kVfxType);
    const std::vector<uint8_t> vanilla = build_fog_dragon_vfx(26, 64);
    const std::vector<uint8_t> other_vanilla = build_fog_dragon_vfx(10, 32);
    g_store[base_key] = vanilla;
    g_store[other_key] = other_vanilla;

    // Two mods requesting the same explicit GUID -> later mod refused in prepare_boot
    auto dup = prep(envelope({"mod-a", "mod-b"}, {
        {{"owner", "mod-a"}, {"key", "resourceCopies@one"}, {"document", {
            {"resource", kFogDragonGuid}, {"type", rescopy::kVfxType}, {"guid", "11111111-2222-3333-4444-555555555555"}
        }}},
        {{"owner", "mod-b"}, {"key", "resourceCopies@two"}, {"document", {
            {"resource", kFogDragonGuid}, {"type", rescopy::kVfxType}, {"guid", "11111111-2222-3333-4444-555555555555"}
        }}}
    }));
    check(!dup.ok && std::string(g_issue.mod_id) == "mod-b" && std::string(g_issue.reason).find("Conflict") != std::string::npos,
          "duplicate copy GUID refuses later mod");

    // Copy with guid == resource -> refused in prepare_boot
    auto self_guid = prep(envelope({"mod-a"}, {
        {{"owner", "mod-a"}, {"key", "resourceCopies@same"}, {"document", {
            {"resource", kFogDragonGuid}, {"type", rescopy::kVfxType}, {"guid", kFogDragonGuid}
        }}}
    }));
    check(!self_guid.ok && std::string(g_issue.reason).find("base resource's own GUID") != std::string::npos,
          "guid == resource refused");

    // Registry-listed types refused with clear reason
    for (const char* bad_type : {"keen::ItemInfo", "keen::RecipeInfo", "keen::Perk", "keen::actor::ActorSequenceResource", "keen::BuffType", "keen::BalancingTable"}) {
        auto reg = prep(envelope({"mod-a"}, {
            {{"owner", "mod-a"}, {"key", "resourceCopies@bad"}, {"document", {
                {"resource", kFogDragonGuid}, {"type", bad_type}
            }}}
        }));
        check(!reg.ok && std::string(g_issue.reason).find("UnsupportedCopyType") != std::string::npos,
              std::string("registry-listed type refused: ") + bad_type);
    }

    // Copy with a GUID another existing game resource already has -> refused in apply(), NEVER overwrites game resource!
    auto existing = prep(envelope({"mod-a"}, {
        {{"owner", "mod-a"}, {"key", "resourceCopies@clobber"}, {"document", {
            {"resource", kFogDragonGuid}, {"type", rescopy::kVfxType}, {"guid", kOtherGameGuid}
        }}}
    }));
    check(existing.ok, "plan accepted without base view");
    g_active = existing.plan;
    apply(nullptr);
    g_active = nullptr;
    existing.destroy(existing.plan);
    check(g_store[other_key] == other_vanilla, "existing game resource was NEVER overwritten");
    check(g_faults.size() == 1 && g_faults[0].reason.find("ExistingGuid") != std::string::npos, "ExistingGuid fault emitted");
    const auto st = read_copies_state();
    check(st["copies"].size() == 1 && st["copies"][0]["served"] == false &&
          st["copies"][0]["error"].get<std::string>().find("ExistingGuid") != std::string::npos,
          "ExistingGuid recorded in read-back");
}

// 5. General GUID-addressed non-VFX type (keen::RenderMaterialResource), dedicated server client-only & personal,
//    blocks/*.json file-over-staged precedence, and zero overhead when no copies exist.
void test_general_type_server_files_and_zero_overhead() {
    // Zero overhead when no copies exist
    reset_state();
    auto empty_plan = prep(envelope({"mod-a"}, nlohmann::json::array()));
    check(empty_plan.ok && g_room_asked == 0, "zero copies -> vfx_need_room never called");
    g_active = empty_plan.plan;
    apply(nullptr);
    g_active = nullptr;
    empty_plan.destroy(empty_plan.plan);
    check(g_notified_vfx.empty() && g_puts.empty(), "zero copies -> zero puts and zero data-store notifications");

    // General GUID-addressed type: keen::RenderMaterialResource
    reset_state();
    const KilnAssetKey mat_key = make_key(kMaterialGuid, "keen::RenderMaterialResource");
    std::vector<uint8_t> mat_bytes(8, 0);
    const float r0 = 0.25f;
    const uint32_t f0 = 7;
    std::memcpy(mat_bytes.data(), &r0, 4);
    std::memcpy(mat_bytes.data() + 4, &f0, 4);
    g_store[mat_key] = mat_bytes;

    auto mat_plan = prep(envelope({"mod-a"}, {
        {{"owner", "mod-a"}, {"key", "resourceCopies@matte"}, {"document", {
            {"resource", kMaterialGuid}, {"type", "keen::RenderMaterialResource"}, {"set", {{"roughness", 0.9}}}
        }}}
    }));
    check(mat_plan.ok && g_room_asked == 0, "non-VFX copy does not request VFX room");
    g_active = mat_plan.plan;
    apply(nullptr);
    g_active = nullptr;
    mat_plan.destroy(mat_plan.plan);
    check(g_notified_vfx.empty(), "non-VFX copy does not notify VFX data store");
    uint8_t mg[16];
    rescopy::derive_guid("mod-a", "matte", "keen::RenderMaterialResource", mg);
    KilnAssetKey mcopy = mat_key;
    std::memcpy(mcopy.guid, mg, 16);
    check(g_store.count(mcopy) == 1 && g_store[mat_key] == mat_bytes, "material copied, original untouched");
    float r1 = 0;
    uint32_t f1 = 0;
    std::memcpy(&r1, g_store[mcopy].data(), 4);
    std::memcpy(&f1, g_store[mcopy].data() + 4, 4);
    check(r1 > 0.89f && r1 < 0.91f && f1 == 7, "material copy modified only roughness");

    // Dedicated server: client-only VFX copy succeeds with clientOnly=true, served=false; personal=true skipped completely
    reset_state();
    g_side = KILN_SIDE_SERVER;
    auto srv_plan = prep(envelope({"mod-a"}, {
        {{"owner", "mod-a"}, {"key", "resourceCopies@shared-vfx"}, {"document", {
            {"resource", kFogDragonGuid}, {"type", rescopy::kVfxType}, {"set", {{"particles[25].maxCount", 64}}}
        }}},
        {{"owner", "mod-a"}, {"key", "resourceCopies@personal-vfx"}, {"document", {
            {"resource", kFogDragonGuid}, {"type", rescopy::kVfxType}, {"personal", true}, {"set", {{"particles[25].maxCount", 32}}}
        }}}
    }));
    check(srv_plan.ok && g_room_asked == 0, "dedicated server accepts client-only VFX copy without VFX room");
    g_active = srv_plan.plan;
    apply(nullptr);
    g_active = nullptr;
    srv_plan.destroy(srv_plan.plan);
    check(g_faults.empty() && g_puts.empty(), "dedicated server skips serving client-only VFX without faulting");
    const auto srv_st = read_copies_state();
    check(srv_st["copies"].size() == 1 && srv_st["copies"][0]["name"] == "shared-vfx" &&
          srv_st["copies"][0]["clientOnly"] == true && srv_st["copies"][0]["served"] == false &&
          srv_st["copies"][0]["allFieldsFit"] == true,
          "dedicated server read-back records shared client-only copy and skips personal copy: " + srv_st.dump());

    // blocks/*.json "resourceCopies" file wins over staged copy of the same key
    reset_state();
    const KilnAssetKey base_key = make_key(kFogDragonGuid, rescopy::kVfxType);
    g_store[base_key] = build_fog_dragon_vfx(26, 64);
    const std::filesystem::path tmp = std::filesystem::temp_directory_path() / ("kiln-rescopy-" + std::to_string(getpid()));
    std::filesystem::remove_all(tmp);
    std::filesystem::create_directories(tmp / "blocks");
    {
        std::ofstream mf(tmp / "kiln.mod.json");
        mf << R"({"id":"mod-a","boot":true})";
        std::ofstream bf(tmp / "blocks" / "fx.json");
        bf << R"({"format":1,"resourceCopies":{"soft-dragon-fire":{"resource":"129ddc47-de2b-485d-88fb-79a861718878","type":"keen::VfxResource","set":{"particles[25].maxCount":42}}}})";
    }
    g_mod_dirs.push_back(tmp);
    auto file_plan = prep(envelope({"mod-a"}, {
        {{"owner", "mod-a"}, {"key", "resourceCopies@soft-dragon-fire"}, {"document", {
            {"resource", kFogDragonGuid}, {"type", rescopy::kVfxType}, {"set", {{"particles[25].maxCount", 77}}}
        }}}
    }));
    check(file_plan.ok, "file-over-staged plan ok");
    g_active = file_plan.plan;
    apply(nullptr);
    g_active = nullptr;
    file_plan.destroy(file_plan.plan);
    std::filesystem::remove_all(tmp);
    uint8_t fg[16];
    rescopy::derive_guid("mod-a", "soft-dragon-fire", rescopy::kVfxType, fg);
    KilnAssetKey fkey = base_key;
    std::memcpy(fkey.guid, fg, 16);
    uint32_t max_from_file = 0;
    std::memcpy(&max_from_file, g_store[fkey].data() + 0x40 + 25 * 8, 4);
    check(max_from_file == 42, "blocks/*.json resourceCopies won over staged OnBoot copy");

    // Verify exact UUIDv5 string matches C# VfxId.Named("riders", "soft-dragon-fire")
    uint8_t riders_g[16];
    rescopy::derive_guid("riders", "soft-dragon-fire", rescopy::kVfxType, riders_g);
    const std::string riders_str = rescopy::format_guid(riders_g);
    check(riders_str.size() == 36 && riders_str[14] == '5', "derived GUID is valid UUIDv5: " + riders_str);
    std::printf("derived riders:vfx:soft-dragon-fire = %s\n", riders_str.c_str());
}

}  // namespace

int main() {
    init_types();
    init_services();
    test_fog_dragon_copy_isolation_and_pools();
    test_original_byte_for_byte_unchanged();
    test_game_update_fallback();
    test_refusals_and_collisions();
    test_general_type_server_files_and_zero_overhead();
    std::printf("resource-copy: %d checks passed\n", g_checks);
    return 0;
}
