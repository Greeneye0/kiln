// SPDX-License-Identifier: MIT
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <map>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <vector>
#include "../cook/vfxcook.h"
#include "../held.h"
#include "../ledger.h"
#include <type_traits>
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"
#include "services/kiln_caps.h"
#include "../../assets/kiln_assets_internal.h"
#define KV_I(...) ((void)0)
#define KV_W(...) ((void)0)
#define KV_E(...) ((void)0)
#define KV_D(...) ((void)0)
static unsigned refusals = 0, mp_forgets = 0;
static const char* fingerprint = "ok";
static void set_status(const char*, const std::string&, const kvb::CookResult*) {}
static void refuse_required(bool, bool, const std::string&) { ++refusals; }
void build_forget();
namespace kvx::mp {
void forget() { ++mp_forgets; }
static std::vector<std::string> served_effects;  // the effects serve() hands on to the check for missing models
static void served(const std::string&, const std::string& what, const kvb::Guid&, const kvb::Bytes&) { served_effects.push_back(what); }
}
static unsigned surface_forgets = 0, surface_offs = 0;
namespace kvx::surface {  // surface.cpp's row: here only that a failed build says so and a forget clears the module
void forget() { ++surface_forgets; }
void publish(const std::vector<uint8_t>& m, uint32_t, uint32_t, uint32_t off_reason, const std::string&) { surface_offs += m.empty() && off_reason != 0; }
}
// boot.cpp tells the effect texture pool what it served (texture_pool_hook.h): a taken-back build must clear it
static unsigned pool_clears = 0;
namespace texpool { struct None {}; static void set_mods(const std::vector<None>& textures) { pool_clears += textures.empty(); } }
// and the effect data store's plan (data_store_hook.h)
static unsigned store_clears = 0;
namespace datastore { struct None {}; static void set_mods(const std::vector<None>& effects) { store_clears += effects.empty(); } }
namespace ledger = kvx::ledger;  // boot.cpp's code is in namespace kvx; here it is included at file scope
using kvx::BuildFailure;
#include "boot_build_impl.inc"
static unsigned failures = 0, subscriptions = 0, checks = 0;
static int fail_type = 0;
static std::set<KilnOwner> resources, blobs;
static void check(bool b, const char* why) { ++checks; if (!b) { ++failures; std::printf("FAIL %s\n", why); } }
static void (KILN_CALL* ready)(void*);
static unsigned reads;
static bool throw_read;
static kvb::Bytes original, served;
static KilnResult KILN_CALL when_ready(void(KILN_CALL* fn)(void*), void*) { ready = fn; return KILN_OK; }
static KilnResult KILN_CALL read_material(const KilnAssetKey* key, void* data, size_t cap, size_t* n) {
    ++reads;
    if (throw_read) throw std::runtime_error("material unavailable");
    if (key->type != kvb::kTypeMaterial || original.empty() || cap < original.size()) return KILN_ERR_NOT_FOUND;
    std::memcpy(data, original.data(), original.size());
    *n = original.size();
    return KILN_OK;
}
static KilnResult KILN_CALL put(KilnOwner o, const KilnAssetKey* k, const void* data, size_t len, uint32_t) {
    if (k->type == kvb::kTypeMaterial && len) {
        const auto* p = static_cast<const uint8_t*>(data);
        served.assign(p, p + len);
    }
    if (k->type == static_cast<uint32_t>(fail_type)) return KILN_ERR_UNAVAILABLE;
    resources.insert(o); return KILN_OK;
}
static KilnResult KILN_CALL blob(KilnOwner o, const KilnContentHash*, const void*, size_t) { blobs.insert(o); return KILN_OK; }
static kvb::Bytes payload{1, 2, 3};
// kiln.internal.assets, as far as serving asks it: whose effect each served blob is
static std::vector<std::string> accounted;
static void KILN_CALL blob_for(KilnOwner, KilnStr mod, const KilnContentHash*) { accounted.emplace_back(mod.ptr, mod.len); }
static KilnAssetsInternalApi inside{};
static const void* KILN_CALL service(KilnStr name, uint32_t) {
    return std::string(name.ptr, name.len) == KILN_ASSETS_INTERNAL_SERVICE ? &inside : nullptr;
}
static KilnResult KILN_CALL read(const KilnContentHash*, void* out, size_t, size_t* n) { std::memcpy(out, payload.data(), payload.size()); *n = payload.size(); return KILN_OK; }
static void KILN_CALL revert(KilnOwner o) { resources.erase(o); blobs.erase(o); }
static KilnOwner KILN_CALL owner(KilnStr) { return 2; }
static KilnResult KILN_CALL post(KilnOwner, KilnTaskFn, void*) { return KILN_OK; }
static KilnResult KILN_CALL remove(KilnOwner, const KilnAssetKey*) { return KILN_OK; }
static KilnResult KILN_CALL subscribe(KilnOwner, int32_t, KilnTickFn, void*, KilnHandle* h) { *h = ++subscriptions; return KILN_OK; }
// Exercise the actual late-check/refusal path. The binding decoder has its own fixture tests; here only its verdict is faked.
enum class ResourceRead { Missing, Null, Throws, Found };
static ResourceRead resource_read = ResourceRead::Found;
static bool bindings_ok = true, decal_slots_ok = true, grass_slots_ok = true;
static unsigned decal_rows = 0;  // times the late check reported the vfx.decals row
static void report_decals_row() { ++decal_rows; }
static unsigned resource_reads = 0;
static KilnResult KILN_CALL resource_data(const KilnAssetKey*, const void** p, size_t* n) {
    ++resource_reads;
    if (resource_read == ResourceRead::Throws) throw std::runtime_error("resource read failed");
    if (resource_read == ResourceRead::Missing) return KILN_ERR_UNAVAILABLE;
    *p = resource_read == ResourceRead::Null ? nullptr : payload.data();
    *n = payload.size();
    return KILN_OK;
}
namespace kvb {
Guid vfx_gpc_guid() { return {}; }
const BindingLayouts& binding_layouts() { static const BindingLayouts layouts; return layouts; }
BindingCheck check_bindings(const BindingLayouts&, uint32_t, const uint8_t*, size_t) {
    BindingCheck c; c.ok = bindings_ok; c.why = "fixture verdict"; c.decals_ok = bindings_ok && decal_slots_ok;
    c.grass_ok = c.decals_ok && grass_slots_ok; return c;
}
}
static void check_own_data() {}
static void observe_registry(void*) {}
// material.cpp is here for its edits. This test builds no map, so nothing of texture.cpp may be called.
namespace kvb {
RawImage solid_image(uint8_t, uint8_t, uint8_t, uint8_t) { std::abort(); }
RawImage resize_image(const RawImage&, uint32_t, uint32_t) { std::abort(); }
void multiply_srgb(RawImage*, const float[3]) { std::abort(); }
void premultiply_srgb(RawImage*) { std::abort(); }
uint8_t linear_to_srgb_byte(float) { std::abort(); }
EncodedChain encode_chain(const RawImage&, uint8_t, const TextureCache&) { std::abort(); }
}  // namespace kvb
#include "late_check_impl.inc"
template<class F> bool required_serve(F fn, const kvb::CookResult& r, const kiln::boot::Input& input) {
    if constexpr (std::is_invocable_v<F, const kvb::CookResult&, const kiln::boot::Input*, std::vector<BuildFailure>*>) return fn(r, &input, nullptr);
    else if constexpr (std::is_invocable_v<F, const kvb::CookResult&, const kiln::boot::Input*>) return fn(r, &input);
    else return fn(r);
}
int main() {
    KilnApi api{}; api.owner_create = owner; api.post = post; api.subscribe_tick = subscribe;
    KilnAssetsApi assets{}; assets.resource_put = put; assets.resource_remove = remove;
    assets.blob_override = blob; assets.blob_read = read; assets.revert_owner = revert;
    inside.header = {sizeof(KilnAssetsInternalApi), KILN_ASSETS_INTERNAL_VERSION}; inside.blob_for = blob_for; api.service = service;
    g_api = &api; g_assets = &assets; g_self = 1;
    kvb::CookResult r;
    kvb::ServedBlob b; b.data = payload; b.hash = kvb::content_hash(payload.data(), payload.size()); r.blobs.push_back(b);
    b.mod = "required-vfx"; r.blobs.push_back(b);
    kvb::ServedResource res; res.type = kvb::kTypeVfx; res.data = payload; res.mod = "required-vfx"; r.resources.push_back(res);
    kiln::boot::Input required; required.required.insert("reskin");
    fail_type = kvb::kTypeVfx;
    check(!required_serve(&serve, r, required), "a refused VFX resource must fail the build");
    std::vector<BuildFailure> serving_failures;
    check(serve(r, nullptr, &serving_failures) && serving_failures.size() == 1 &&
          serving_failures.front().mod == "required-vfx", "ordinary serving retains the originating mod for its required prepare");
    check(kvx::mp::served_effects.empty(), "an effect kiln.assets refused is not looked at again");
    check(accounted == std::vector<std::string>(2, "required-vfx"), "each serve counts the mod's blob for it, and Kiln's own for none");
    build_serve(r, &required);
    check(refusals == 1, "failed serving reaches the required-participant refusal check");
    check(surface_offs == 1 && surface_forgets >= 1, "failed serving drops the surface module and its row says why");
    check(resources.empty() && blobs.empty(), "failed serving rolls back before returning");
    const unsigned clears = pool_clears, stores = store_clears;
    build_forget(); check(resources.empty() && blobs.empty(), "rollback removes all served data");
    check(pool_clears == clears + 1, "rollback takes the mods' textures out of the effect texture pool's plan");
    check(store_clears == stores + 1, "and their effects out of the effect data store's");
    fail_type = kvb::kTypeVfx;
    res.type = kvb::kTypeMaterial; res.override = true; res.mod = "reskin"; r.resources.push_back(res);
    check(serve(r), "ordinary on_ready retains its per-VFX fallback");
    build_forget();
    fail_type = kvb::kTypeMaterial;
    check(!required_serve(&serve, r, required), "a refused required reskin must fail the build");
    build_forget();
    check(serve(r), "optional reskin retains the original-material fallback");
    build_forget();
    fail_type = 0;
    for (int round = 0; round < 3; ++round) {
        kvx::mp::served_effects.clear();
        check(serve(r), "retry serves its resources");
        check(kvx::mp::served_effects.size() == 1, "each effect kiln.assets took goes to the check for missing models");
        subscribe_reskins(&api, 1);
        g_material_records[{"reskin", "m"}] = {};
        g_file_records.put("texture", {});
        g_reskin_watch.store(true); g_late_done.store(false); g_off.store(true);
        const unsigned forgets_before = mp_forgets;
        build_forget();
        check(mp_forgets == forgets_before + 1, "rollback clears queued model-particle keys");
        check(resources.empty() && blobs.empty() && g_reskins.empty() && g_material_records.empty() && g_file_records.by_key.empty(), "rollback clears reskins, material and file records");
        check(!g_reskin_watch && g_late_done && !g_off, "rollback clears late and owner-watch flags");
    }
    check(subscriptions == 1, "reprepare registers only one lifetime reskin tick");
    check(g_reskin_owners.size() == 1, "reprepare reuses reskin owner");
    {
        served.clear();
        assets.header.size = sizeof assets;
        assets.resource_read = read_material;
        assets.when_resources_ready = when_ready;
        kvb::RenderMaterial base;
        base.effect = kvb::kEffectPbr;
        base.signature = kvb::kPbrSignature;
        base.flags = 0x46;
        base.data.resize(kvb::kPbrBlockSize, 0x05);
        base.debug_name = "head";
        base.images.resize(3);
        base.images[0].data_offset = kvb::kPbrAlbedoMap;
        base.images[1].data_offset = kvb::kPbrNormalMap;
        base.images[2].data_offset = kvb::kPbrParamsMap;
        base.images[0].texture.debug_name = "original";
        base.images[1].texture.ranges.push_back({3, 40});
        base.feedbacks.push_back({kvb::kPbrLayerFeedback, {0, 1, 2}});
        original = kvb::write_material(base);
        const auto word = kvb::subsurface::material_word({}, false);
        kvb::ServedResource one;
        one.type = kvb::kTypeMaterial;
        one.override = true;
        one.mod = "one";
        one.edit = kvb::MaterialEdit{word, {}};
        auto two = one;
        two.mod = "two";
        two.edit->word |= kvb::subsurface::kWordHasMap;
        auto& image = two.edit->image.emplace();
        image.data_offset = kvb::kPbrTranslucencyMap;
        image.texture.debug_name = "thickness";
        kvb::CookResult edits;
        edits.resources = {one, two};
        check(serve(edits) && ready && !reads && served.empty(), "no partial override before the resources are ready");
        ready(nullptr);
        auto expected = original;
        expected[40 + 0xf3] |= 128;
        std::memcpy(expected.data() + 40 + 0x8c, &word, 4);
        check(reads == 1 && served == expected, "one read, exactly the word and flag changed");
        check(reskin_release_locked("one") == 1 && served != expected, "the mapped edit takes over");
        kvb::RenderMaterial mapped;
        std::string why;
        check(kvb::read_material(served.data(), served.size(), &mapped, &why) && mapped.images.size() == 4 &&
              mapped.images.back().data_offset == 0xa4 && mapped.images.back().texture.content.sort == 3,
              "the new image goes last and gets the right sort key");
        auto modified = base;
        modified.data[0xf3] |= 128;
        std::memcpy(modified.data.data() + 0x8c, &two.edit->word, 4);
        std::memcpy(modified.data.data() + 0xa0, &kvb::subsurface::kMapStrength, 4);
        std::memset(modified.data.data() + 0xa4, 0, 4);
        modified.images.push_back(image);
        modified.images.back().texture.content.sort = 3;
        check(served == kvb::write_material(modified), "all other bytes, including both original arrays, stay the same");
        check(reskin_attach_locked("one", one.guid, 3) && served == expected && reads == 1, "reload reuses the original edit");
        build_forget();
        original = served = kvb::write_material(modified);
        auto swap = *two.edit;
        swap.image->texture.debug_name = "swap";
        why.clear();
        check(kvb::apply_material_edit(original, swap, &served, &why), "can replace an existing thickness image");
        modified.images.back().texture.debug_name = "swap";
        check(served == kvb::write_material(modified), "no duplicate image");
        auto full = base;
        full.images.resize(8);
        full.feedbacks[0].images = {0, 1, 2, 3, 4, 5, 6, 7};
        check(kvb::apply_material_edit(kvb::write_material(full), swap, &served, &why) &&
              kvb::read_material(served.data(), served.size(), &mapped, &why) && mapped.images.size() == 9 &&
              mapped.feedbacks[0].images == full.feedbacks[0].images, "the ninth image adds nothing to a full feedback list");
        full.feedbacks[0].images.push_back(0);
        check(!kvb::apply_material_edit(kvb::write_material(full), swap, &served, &why) && why.find("8") != std::string::npos,
              "never forward a surface with more than eight feedback entries");
        modified.effect = 9;
        check(!kvb::apply_material_edit(kvb::write_material(modified), swap, &served, &why) && !why.empty(), "non-Pbr keeps the original");
        base.data[0xf0] |= 64;
        why.clear();
        check(kvb::apply_material_edit(kvb::write_material(base), swap, &served, &why) && !why.empty(), "brushed surfaces warn");
        served.clear();
        original.clear();
        check(serve(edits), "edits accepted before read");
        ready(nullptr);
        check(served.empty() && resources.empty(), "no original means nothing published");
        reskin_release_locked("one");
        reskin_attach_locked("one", one.guid, 4);
        check(resources.empty(), "reload cannot publish a skipped edit");
        build_forget();
        kvb::ServedResource whole = one;
        whole.edit.reset();
        whole.data = {7, 8};
        edits.resources = {whole, two};
        check(serve(edits) && served.empty(), "whole replacement also waits when another mod edits the key");
        ready(nullptr);
        check(served == whole.data, "missing original does not block a whole replacement");
        build_forget();
        served.clear();
        check(serve(edits), "prepare with a failing reader");
        throw_read = true;
        ready(nullptr);
        throw_read = false;
        check(served == whole.data, "an exception reading an edit must not suppress a whole replacement");
        build_forget();
        served.clear();
        check(serve(edits), "prepare once more");
        build_forget();
        ready(nullptr);
        check(served.empty(), "a callback after rollback serves nothing");
        assets.when_resources_ready = nullptr;
        check(serve(edits) && served == whole.data, "unavailable resource callback leaves the other mod's replacement intact");
        build_forget();
    }
    assets.resource_data = resource_data;
    kvb::Guid cooked{}, vanilla{}; vanilla.b[0] = 1;
    g_built[cooked] = {};
    for (ResourceRead mode : {ResourceRead::Missing, ResourceRead::Null, ResourceRead::Throws, ResourceRead::Found}) {
        resource_read = mode; bindings_ok = false; g_off.store(false); g_late_done.store(false);
        const unsigned before = resource_reads;
        build_on_update(nullptr);
        check(g_late_done && g_off, "an unavailable, null, throwing, or mismatched list fails closed");
        check(build_refuses(cooked.b), "an unchecked or mismatched layout refuses Kiln's VFX");
        check(!build_refuses(vanilla.b), "a failed binding check leaves game VFX alone");
        build_on_update(nullptr);
        check(resource_reads == before + 1, "the late check retains its once-per-session policy");
    }
    resource_read = ResourceRead::Found; bindings_ok = true; g_off.store(false); g_late_done.store(false);
    build_on_update(nullptr);
    check(g_late_done && !g_off && !build_refuses(cooked.b), "a verified layout admits Kiln's VFX");
    check(!g_decals_off && decal_rows == 0, "matching decal slots leave the decal row alone");
    // only the decal list's slots changed: the effects that draw decals are refused, the others still play
    kvb::Guid with_decals{}; with_decals.b[0] = 2;
    g_built[with_decals].decals = true;
    decal_slots_ok = false; g_late_done.store(false);
    build_on_update(nullptr);
    check(!g_off && g_decals_off && decal_rows == 1, "changed decal slots turn off decals alone and report their row");
    check(build_refuses(with_decals.b) && !build_refuses(cooked.b), "only the effects with decals are refused");
    check(!g_skip_decals.empty() && g_skip_decals_reason == KILN_CAP_REASON_FAULTED, "the row has its reason");
    // only the grass list's slots changed: decals stay, the effects whose decals flatten grass are refused,
    // and vfx.decals refreshes its text to report grass flattening is off
    kvb::Guid flattening{}; flattening.b[0] = 3;
    g_built[flattening].decals = g_built[flattening].grass = true;
    g_decals_off.store(false); g_skip_decals.clear(); decal_slots_ok = true; grass_slots_ok = false; g_late_done.store(false);
    build_on_update(nullptr);
    check(!g_off && !g_decals_off && g_grass_off && decal_rows == 2, "changed grass slots turn off flattening alone and refresh the decals row text");
    check(build_refuses(flattening.b) && !build_refuses(with_decals.b) && !build_refuses(cooked.b), "only the effects that flatten are refused");
    check(!g_modules.grass_off.empty() && g_skip_decals.empty(), "definitions from code build without flattening");
    std::printf("boot build: %u checks, %u failures\n", checks, failures); return failures ? 1 : 0;
}
