// SPDX-License-Identifier: MIT
// gate: binder assets (it asks kiln.assets whether a model an effect names is there, and puts kiln.vfx's own effect again without it)
#include "model_missing.h"

#include <cstring>
#include <map>
#include <mutex>
#include <vector>

#include "core.h"
#include "model_particle.h"
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"

namespace kvx::mp {
namespace {

// VfxResource.models (docs/re/vfx.md 3.1): a BlobArray header (offset from the field, count) of VfxModelPatchPoint: u16 place in
// the particle data, u16 size, the model's GUID.
// kiln-game-value: kept: only bytes Kiln's own cook wrote with this layout (cook/build.cpp) are read; before it cooks, kiln.vfx compares the layout with the running build's keen::VfxResource (boot.cpp check_layouts, cook/fingerprint.cpp); the patch point is as the cook writes it
constexpr size_t kField = 0x3c, kPoint = 20, kPointGuid = 4;

uint32_t u32(const kvb::Bytes& b, size_t at) {
    uint32_t v = 0;
    std::memcpy(&v, b.data() + at, 4);
    return v;
}

// Where the patch points start, and how many; 0 for an array that is empty or leaves the bytes.
uint32_t points(const kvb::Bytes& b, size_t* at) {
    if (b.size() < kField + 8) return 0;
    const int64_t from = static_cast<int64_t>(kField) + static_cast<int32_t>(u32(b, kField));
    const uint64_t n = u32(b, kField + 4);
    if (from < static_cast<int64_t>(kField + 8) || static_cast<uint64_t>(from) > b.size() || n > (b.size() - static_cast<uint64_t>(from)) / kPoint) return 0;
    *at = static_cast<size_t>(from);
    return static_cast<uint32_t>(n);
}

kvb::Guid model_at(const kvb::Bytes& b, size_t point) {
    kvb::Guid g;
    std::memcpy(g.b, b.data() + point + kPointGuid, 16);
    return g;
}

struct Effect {
    std::string mod, what;
    kvb::Guid guid;
    kvb::Bytes data;
};
std::mutex g_mu;
std::vector<Effect> g_effects;  // this start's effects that name a model, until the resources start
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
std::function<void(const kvb::Guid&, const kvb::Bytes&)> g_changed;
bool g_watching = false;  // one callback a process: a boot profile may prepare the build more than once

template <class T>
const T* service(const KilnApi* api, const char* name, size_t bytes) {
    const auto* s = static_cast<const T*>(api->service(KilnStr{name, std::strlen(name)}, 1));
    return s && s->header.size >= bytes ? s : nullptr;
}

void check() {
    std::vector<Effect> effects;
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
    std::function<void(const kvb::Guid&, const kvb::Bytes&)> changed;
    {
        std::lock_guard lock(g_mu);
        effects.swap(g_effects);
        api = g_api, owner = g_owner, changed = g_changed;
    }
    const auto* assets = api ? service<KilnAssetsApi>(api, KILN_ASSETS_SERVICE, offsetof(KilnAssetsApi, when_resources_ready)) : nullptr;
    if (effects.empty() || !assets) return;

    std::map<kvb::Guid, std::string> named;  // each model and the effects that draw it
    for (const Effect& e : effects)
        for (const kvb::Guid& g : models_in(e.data)) {
            std::string& in = named[g];
            in += (in.empty() ? "" : ", ") + e.what;
        }
    std::set<kvb::Guid> missing;
    for (const auto& [g, in] : named) {
        KilnAssetKey k{};
        std::memcpy(k.guid, g.b, 16);
        k.type = kTypeModel;
        size_t n = 0;
        if (assets->resource_read(&k, nullptr, 0, &n) == KILN_ERR_NOT_FOUND) missing.insert(g);
    }
    const std::set<kvb::Guid> out = missing.empty() ? missing : gone(missing);
    KV_I("vfx: %zu model(s) drawn by the particles of %zu effect(s): %zu there when the game's resources start", named.size(), effects.size(),
         named.size() - missing.size());
    if (out.empty()) return;

    const auto* vfx = service<KilnAssetsVfxApi>(api, KILN_ASSETS_VFX_SERVICE, offsetof(KilnAssetsVfxApi, set_room_request));
    for (Effect& e : effects) {
        if (!take_out(&e.data, out)) continue;
        KilnAssetKey k{};
        std::memcpy(k.guid, e.guid.b, 16);
        k.type = kvb::kTypeVfx;
        const KilnResult rc = vfx && vfx->resource_put  // as boot.cpp put it
            ? vfx->resource_put(owner, KilnStr{e.mod.data(), e.mod.size()}, &k, e.data.data(), e.data.size(), KILN_ASSET_PUT_OVERRIDE)
            : assets->resource_put(owner, &k, e.data.data(), e.data.size(), KILN_ASSET_PUT_OVERRIDE);
        if (rc == KILN_OK) changed(e.guid, e.data);
        else KV_E("vfx: %s: kiln.assets refused the effect without its missing model (%d): playing it shows nothing, and the next world may not finish loading",
                  e.what.c_str(), static_cast<int>(rc));
    }
    for (const kvb::Guid& g : out)
        KV_W("vfx: model %s is not there (no mod that runs now and not the game has it): its particles draw nothing this session, in %s",
             kvb::guid_text(g).c_str(), named[g].c_str());
}

void KILN_CALL on_resources(void*) {
    try {
        check();
    } catch (...) {
        KV_W("vfx: the models that effects draw could not be checked (out of memory)");
    }
}

}  // namespace

std::set<kvb::Guid> models_in(const kvb::Bytes& vfx) {
    std::set<kvb::Guid> out;
    size_t at = 0;
    const uint32_t n = points(vfx, &at);
    for (uint32_t i = 0; i < n; ++i) out.insert(model_at(vfx, at + kPoint * i));
    return out;
}

size_t take_out(kvb::Bytes* vfx, const std::set<kvb::Guid>& models) {
    size_t at = 0;
    const uint32_t n = points(*vfx, &at);
    uint32_t kept = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const size_t from = at + kPoint * i, to = at + kPoint * kept;
        if (models.count(model_at(*vfx, from))) continue;
        if (to != from) std::memmove(vfx->data() + to, vfx->data() + from, kPoint);
        ++kept;
    }
    if (kept == n) return 0;
    std::memset(vfx->data() + at + kPoint * kept, 0, kPoint * (n - kept));
    if (!kept) std::memset(vfx->data() + kField, 0, 4);
    std::memcpy(vfx->data() + kField + 4, &kept, 4);
    return n - kept;
}

void served(const std::string& mod, const std::string& what, const kvb::Guid& guid, const kvb::Bytes& data) {
    if (models_in(data).empty()) return;
    std::lock_guard lock(g_mu);
    g_effects.push_back({mod, what, guid, data});
}

void unserved() {
    std::lock_guard lock(g_mu);
    g_effects.clear();
}

void check_served(const KilnApi* api, KilnOwner owner, std::function<void(const kvb::Guid&, const kvb::Bytes&)> changed) {
    {
        std::lock_guard lock(g_mu);
        g_api = api, g_owner = owner, g_changed = std::move(changed);
        if (g_effects.empty() || g_watching) return;
        g_watching = true;
    }
    const auto* assets = service<KilnAssetsApi>(api, KILN_ASSETS_SERVICE, offsetof(KilnAssetsApi, when_resources_ready) + sizeof(void*));
    if (assets && assets->when_resources_ready && assets->when_resources_ready(&on_resources, nullptr) == KILN_OK) return;
    KV_W("vfx: kiln.assets cannot say when the game's resources start: the models that effects draw are not checked");
    std::lock_guard lock(g_mu);
    g_watching = false;
    g_effects.clear();
}

}  // namespace kvx::mp
