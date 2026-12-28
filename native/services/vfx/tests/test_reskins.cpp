// SPDX-License-Identifier: MIT
// boot.cpp's actual reskin functions (included by run_shader.sh), with no Windows, game, or GPU.
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <set>
#include <stdexcept>
#include <vector>
#include "../cook/vfxcook.h"
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"

#define KV_I(...) ((void)0)
#define KV_W(...) ((void)0)
namespace fs = std::filesystem;
using kvb::Bytes;
static std::mutex g_mu;
static KilnApi api{};
static KilnAssetsApi assets{};
static const KilnApi* g_api = &api;
static const KilnAssetsApi* g_assets = &assets;
#include "reskin_impl.inc"

static void require(bool ok, const char* why) { if (!ok) throw std::runtime_error(why); }
static std::map<kvb::Guid, KilnOwner> served;
static std::set<KilnOwner> revoked;
static KilnOwner next_owner = 100;
static bool owner_failure = false;
static KilnOwner KILN_CALL create(KilnStr) { return owner_failure ? 0 : next_owner++; }
static KilnResult KILN_CALL post(KilnOwner o, KilnTaskFn, void*) { return revoked.count(o) ? KILN_ERR_REVOKED : KILN_OK; }
static KilnResult KILN_CALL put(KilnOwner o, const KilnAssetKey* key, const void*, size_t, uint32_t flags) {
    require(flags == KILN_ASSET_PUT_OVERRIDE, "reskins use override mode");
    kvb::Guid g; std::memcpy(g.b, key->guid, 16);
    served[g] = o;
    return KILN_OK;
}
static std::map<kvb::Guid, std::string> served_for;
static KilnResult KILN_CALL put_for(KilnOwner o, KilnStr mod, const KilnAssetKey* key, const void* d, size_t n, uint32_t flags) {
    kvb::Guid g; std::memcpy(g.b, key->guid, 16);
    served_for[g] = std::string(mod.ptr, mod.len);
    return put(o, key, d, n, flags);
}
static const void* KILN_CALL service(KilnStr name, uint32_t version) {
    static KilnAssetsVfxApi table{};
    table.header = {sizeof table, KILN_ASSETS_VFX_VERSION};
    table.resource_put = put_for;
    return std::string(name.ptr, name.len) == KILN_ASSETS_VFX_SERVICE && version == 1 ? &table : nullptr;
}
static KilnResult KILN_CALL remove(KilnOwner o, const KilnAssetKey* key) {
    kvb::Guid g; std::memcpy(g.b, key->guid, 16);
    if (served.count(g) && served[g] == o) served.erase(g);
    return KILN_OK;
}
static void tick() { for (int i = 0; i < 60; ++i) reskin_tick(nullptr, nullptr); }

int main(int argc, char** argv) {
    require(argc == 2, "test_reskins OUTDIR");
    api.owner_create = create; api.post = post;
    assets.resource_put = put; assets.resource_remove = remove;
    kvb::Guid game;
    require(kvb::parse_guid("39745562-5d58-4749-bc64-582e5630324a", &game), "GUID");
    for (const char* mod : {"first", "second"}) {
        Reskin r; r.mod = mod; r.guid = game; r.order = g_reskins.size(); r.owner = reskin_owner_locked(mod);
        g_reskins.push_back(r);
        reskin_reconcile_locked(game);
    }
    const auto first = g_reskins[0].owner, second = g_reskins[1].owner;
    require(served[game] == first, "first mod wins, second stands by");
    require(reskin_attach_locked("first", game, 5) && reskin_attach_locked("second", game, 6), "attach both owners");
    revoked.insert(5); tick();
    require(g_reskins[0].released && served[game] == second, "revoking first promotes second");
    require(!reskin_attach_locked("first", game, 5) && served[game] == second, "revoked owner cannot resurrect a reskin");
    require(!reskin_attach_locked("first", game, 0), "zero owner cannot detach lifetime tracking");
    require(reskin_attach_locked("first", game, 7) && served[game] == first, "new owner reclaims first place");
    tick(); require(served[game] == first, "old owner's revocation cannot remove new owner's reskin");
    require(reskin_release_locked("first") == 1 && served[game] == second, "explicit unload promotes standby");
    require(reskin_release_locked("first") == 0, "explicit unload is idempotent");
    require(reskin_release_locked("second") == 1 && served.empty(), "last unload restores original serving");
    require(reskin_owner_locked("first") == first && next_owner == 102, "reloads reuse serving owners");
    require(served_for.empty(), "no table that names mods: kiln.assets' plain put");
    api.service = service;
    require(reskin_attach_locked("first", game, 8) && served[game] == first && served_for[game] == "first",
            "kiln.assets is told whose reskin it is, so it stands where that mod's own copies stand");
    require(reskin_attach_locked("second", game, 9) && reskin_release_locked("first") == 1 && served[game] == second && served_for[game] == "second",
            "the standby's too");
    require(reskin_release_locked("second") == 1 && served.empty(), "all released");
    api.service = nullptr;
    owner_failure = true;
    require(!reskin_owner_locked("failed") && !g_reskin_owners.count("failed"), "failed owner allocation is never cached as global owner zero");
    owner_failure = false;

    // Both edits of the same GUID consume only the game material's slot. No replacement
    // bytes may be served until the original can be read.
    kvb::ModInput a, b;
    a.id = "a";
    b.id = "b";
    const std::string prefix = R"({"materials":{"skin":{"edits":")" + kvb::guid_text(game) + R"(","subsurface":)";
    a.documents.emplace_back("skin", prefix + "true}}}");
    b.documents.emplace_back("skin", prefix + R"({"radius":2}}}})");
    kvb::CookOptions opt;
    opt.game_has_material = [game](const kvb::Guid& g) { return g == game; };
    auto result = kvb::cook_mods({a, b}, opt);
    require(result.errors.empty() && result.materials.size() == 2 && result.resources.size() == 2 && result.warnings.size() == 1,
            "two edits in load order, with a warning");
    require(!result.used_materials && !result.used_streamed_textures && result.blobs.empty(), "edits use only what they add");
    for (int i = 0; i < 2; ++i) {
        const auto& m = result.materials[i];
        const auto& s = result.resources[i];
        require(m.guid == game && s.guid == game && m.subsurface && m.edits && m.replaces && s.override && s.edit &&
                s.standby == (i != 0) && s.data.empty() && s.mod == m.mod, "deferred mod-owned edit");
    }
    require(result.resources[0].edit->word != result.resources[1].edit->word, "each has its own word");
    a.documents[0].second = prefix + "false}}}";
    result = kvb::cook_mods({a, b}, opt);
    require(result.resources.size() == 1 && !result.resources[0].standby && result.resources[0].mod == "b", "off takes no place");
    opt.game_has_material = [](const kvb::Guid&) { return false; };
    result = kvb::cook_mods({b}, opt);
    require(result.resources.empty() && result.materials.empty() && result.errors.at(0).find(".edits:") != std::string::npos, "original keys only");

    // A synthetic directory: original material, another type, and nonzero material part. No installed game files are read.
    const fs::path file = fs::path(argv[1]) / "keys.kfc";
    Bytes bytes(0x90 + 3 * 32, 0);
    std::memcpy(bytes.data(), "KFC4", 4);
    uint32_t rel = 0x30, count = 3;
    std::memcpy(bytes.data() + 0x60, &rel, 4); std::memcpy(bytes.data() + 0x64, &count, 4);
    for (int i = 0; i < 3; ++i) {
        auto* key = bytes.data() + 0x90 + i * 32;
        std::memcpy(key, game.b, 16); key[0] += i;
        const uint32_t type = i == 1 ? kvb::kTypeVfx : kvb::kTypeMaterial, part = i == 2 ? 1 : 0;
        std::memcpy(key + 16, &type, 4); std::memcpy(key + 20, &part, 4);
    }
    auto write = [&] { std::ofstream f(file, std::ios::binary); f.write(reinterpret_cast<const char*>(bytes.data()), bytes.size()); };
    std::set<kvb::Guid> keys;
    write(); require(kvb::read_game_materials(file.string(), &keys) && keys == std::set{game}, "only original material part zero is accepted");
    bytes.pop_back(); write(); require(!kvb::read_game_materials(file.string(), &keys) && keys.empty(), "truncated keys fail closed");
    rel = 0xffffffffu; std::memcpy(bytes.data() + 0x60, &rel, 4);
    write(); require(!kvb::read_game_materials(file.string(), &keys) && keys.empty(), "overflowing table offset fails closed");
    fs::remove(file);
    std::puts("reskins: original keys, load order, owner revocation, explicit release, standby and reload passed");
}
