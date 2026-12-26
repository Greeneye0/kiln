// SPDX-License-Identifier: MIT
// kiln.content gamedata: boot resource copies (blocks/*.json "resourceCopies", ResourceCopyBlock in Mod.OnBoot).
// Pure helpers (no game access): deterministic UUIDv5 derivation matching Kiln.Blocks' BlockIds / VfxId.Named,
// registry-list-only type classification, client-only resource types, and read-back state JSON (kiln_resource_copies.h).
#pragma once

#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

#include "nlohmann/json.hpp"

namespace kc::rescopy {

constexpr char kKind[] = "resourceCopies";
constexpr char kPrefix[] = "resourceCopies@";
constexpr char kVfxType[] = "keen::VfxResource";
// kiln-game-value: kiln.types VfxResource.gpuResourceData count, the same format as vfx/data_store.h (kResourceHead).
constexpr size_t kVfxDataBytesOffset = 0x30;

// Deterministic UUIDv5 matching managed/services/Kiln.Vfx/Vfx.cs (VfxId.Named) and native/services/vfx/cook/ids.cpp (block_id):
// namespace 6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77, SHA-1(ns || "<mod>:<kind>:<name>"), game/.NET GUID byte order.
inline void sha1(const uint8_t* data, size_t len, uint8_t out[20]) {
    uint32_t h[5] = {0x67452301u, 0xEFCDAB89u, 0x98BADCFEu, 0x10325476u, 0xC3D2E1F0u};
    std::vector<uint8_t> m(data, data + len);
    m.push_back(0x80);
    while (m.size() % 64 != 56) m.push_back(0);
    const uint64_t bits = static_cast<uint64_t>(len) * 8;
    for (int i = 7; i >= 0; --i) m.push_back(static_cast<uint8_t>(bits >> (i * 8)));
    auto rol = [](uint32_t x, int n) { return (x << n) | (x >> (32 - n)); };
    for (size_t o = 0; o < m.size(); o += 64) {
        uint32_t w[80];
        for (int t = 0; t < 16; ++t)
            w[t] = (uint32_t{m[o + t * 4]} << 24) | (uint32_t{m[o + t * 4 + 1]} << 16) | (uint32_t{m[o + t * 4 + 2]} << 8) | uint32_t{m[o + t * 4 + 3]};
        for (int t = 16; t < 80; ++t) w[t] = rol(w[t - 3] ^ w[t - 8] ^ w[t - 14] ^ w[t - 16], 1);
        uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4];
        for (int t = 0; t < 80; ++t) {
            uint32_t f, k;
            if (t < 20) f = (b & c) | (~b & d), k = 0x5A827999u;
            else if (t < 40) f = b ^ c ^ d, k = 0x6ED9EBA1u;
            else if (t < 60) f = (b & c) | (b & d) | (c & d), k = 0x8F1BBCDCu;
            else f = b ^ c ^ d, k = 0xCA62C1D6u;
            const uint32_t x = rol(a, 5) + f + e + k + w[t];
            e = d;
            d = c;
            c = rol(b, 30);
            b = a;
            a = x;
        }
        h[0] += a;
        h[1] += b;
        h[2] += c;
        h[3] += d;
        h[4] += e;
    }
    for (int i = 0; i < 5; ++i)
        for (int j = 0; j < 4; ++j) out[i * 4 + j] = static_cast<uint8_t>(h[i] >> (24 - j * 8));
}

inline void derive_guid(std::string_view mod, std::string_view name, std::string_view type, uint8_t out[16]) {
    // kiln-game-value: not a game value: Kiln's UUIDv5 namespace, shared with VfxId.Named.
    static constexpr uint8_t ns[16] = {0x6f, 0x6d, 0x2a, 0x44, 0x53, 0xc1, 0x5c, 0x52, 0x9d, 0x51, 0x0a, 0x3c, 0x6e, 0x1f, 0x2b, 0x77};
    const std::string kind = type == kVfxType ? "vfx" : "resourceCopy";
    std::vector<uint8_t> all(ns, ns + 16);
    all.insert(all.end(), mod.begin(), mod.end());
    all.push_back(':');
    all.insert(all.end(), kind.begin(), kind.end());
    all.push_back(':');
    all.insert(all.end(), name.begin(), name.end());
    uint8_t d[20];
    sha1(all.data(), all.size(), d);
    d[6] = static_cast<uint8_t>((d[6] & 0x0f) | 0x50);
    d[8] = static_cast<uint8_t>((d[8] & 0x3f) | 0x80);
    static constexpr uint8_t order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    for (int i = 0; i < 16; ++i) out[i] = d[order[i]];
}

// Canonical lowercase UUID string from game/.NET GUID bytes (independent of host test guid_text fakes).
inline std::string format_guid(const uint8_t g[16]) {
    char s[40];
    std::snprintf(s, sizeof s, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x",
                  g[3], g[2], g[1], g[0], g[5], g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return s;
}

// Resource types the game finds only through a registry list or singleton key (docs/re/content.md, docs/re/gamedata.md).
// Putting a standalone copy of one of these under a new GUID is invisible to the game; return a clear reason naming what
// to use instead, or nullptr for resource types the game resolves by GUID (keen::VfxResource, RenderMaterialResource,
// RenderModel, SoundResource, ImpactProgram, TemplateResource, DefaultInventoryResource, ...).
inline const char* registry_listed_reason(std::string_view type) {
    if (type == "keen::ItemInfo")
        return "found by the game only through ItemRegistryResource's item list; a copy under a new GUID is never loaded (define an item block or Content.DefineItem instead)";
    if (type == "keen::RecipeInfo")
        return "found by the game only through RecipeRegistryResource's recipe list; a copy under a new GUID is never loaded (define a recipe block or Content.DefineRecipe instead)";
    if (type == "keen::Perk")
        return "found by the game only through PerkRegistry (indexed from its perk list); a copy under a new GUID is never registered (define a perk block or clone a perk with Content.Clone instead)";
    if (type == "keen::actor::ActorSequenceResource")
        return "found by the game only through ActionSequenceRegistry (indexed from its sequence list); a copy under a new GUID is never registered (clone a sequence with Content.Clone instead)";
    if (type == "keen::BuffType" || type == "keen::BuffTypeCollectionResource")
        return "buffs are found only inside the single BuffTypeCollectionResource; a copy under a new GUID is never read (define a status block or clone a buff instead)";
    if (type == "keen::BalancingTable" || type == "keen::SkillTreeResource" || type == "keen::ItemRegistryResource" ||
        type == "keen::RecipeRegistryResource" || type == "keen::LootableItemsResource" ||
        type == "keen::DefaultLootLabelCollectionResource" || type == "keen::EnemyArsenalRegistryResource" ||
        type == "keen::GameKnowledgeResource" || type == "keen::LocaTagCollectionResource" ||
        type == "keen::FbUiBundle" || type == "keen::SceneResource" || type == "keen::WaterWorldResource")
        return "read by the game as a single table or registry list under one fixed key; a copy under a new GUID is never read (use resourcePatches to change the game's resource)";
    return nullptr;
}

// Resource types absent from a dedicated server's archive (docs/re/resources.md section 6, docs/re/vfx.md).
// On a dedicated server their copies are recorded for read-back and parameter layout resolution, and served on Kiln clients.
inline bool is_client_only_type(std::string_view type) {
    return type == "keen::VfxResource" || type == "keen::VfxMeshResource" || type == "keen::VfxCurveResource" ||
           type == "keen::VfxJointCollectionResource" || type == "keen::RenderMaterialResource" || type == "keen::RenderModel" ||
           type == "keen::RenderTextureResource" || type == "keen::RenderDecal" || type == "keen::UiTextureResource" ||
           type == "keen::SoundResource" || type == "keen::SoundContainerResource" || type == "keen::GpcResource" ||
           type == "keen::FbUiBundle";
}

// gpuResourceData byte count of a keen::VfxResource (for kiln.vfx's effect data store, data_store.h).
inline uint32_t vfx_data_bytes(const uint8_t* data, size_t len) {
    uint32_t bytes = 0;
    if (data && len >= kVfxDataBytesOffset + sizeof bytes) std::memcpy(&bytes, data + kVfxDataBytesOffset, sizeof bytes);
    return bytes;
}

// Read-back record of one boot resource copy (published via kiln.resource_copies v1).
struct Record {
    std::string mod, name, guid, base, type;
    uint32_t part = 0;
    bool personal = false;
    bool served = false;
    bool all_fields_fit = true;
    bool fallback = false;
    bool client_only = false;
    size_t changes = 0;
    uint32_t data_bytes = 0;
    std::string warning;
    std::string error;
};

// A copy of the published boot generation that is not made yet.
struct Planned {
    std::string mod, name, guid, type;
};

struct State {
    bool applied = false;
    std::vector<Record> copies;
    std::vector<Planned> planned;  // only until `applied`
};

inline nlohmann::json state_json(const State& st) {
    nlohmann::json arr = nlohmann::json::array();
    for (const Record& r : st.copies) {
        nlohmann::json item = {
            {"mod", r.mod},
            {"name", r.name},
            {"guid", r.guid},
            {"base", r.base},
            {"type", r.type},
            {"part", r.part},
            {"personal", r.personal},
            {"served", r.served},
            {"allFieldsFit", r.all_fields_fit},
            {"fallback", r.fallback},
            {"clientOnly", r.client_only},
            {"changes", r.changes},
            {"dataBytes", r.data_bytes},
        };
        if (!r.warning.empty()) item["warning"] = r.warning;
        if (!r.error.empty()) item["error"] = r.error;
        arr.push_back(std::move(item));
    }
    nlohmann::json out = {{"applied", st.applied}, {"copies", std::move(arr)}};
    for (const Planned& p : st.planned) out["planned"].push_back({{"mod", p.mod}, {"name", p.name}, {"guid", p.guid}, {"type", p.type}});
    return out;
}

}  // namespace kc::rescopy
