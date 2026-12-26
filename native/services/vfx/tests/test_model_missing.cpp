// SPDX-License-Identifier: MIT
// model_missing.{h,cpp}: a model nobody has when the game's resources start is taken out of the effects that name it. The real
// cook's effects and the real check; only kiln.assets is stood in for.
#include "../model_missing.h"

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../model_particle_core.h"
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"

namespace {

unsigned g_checks = 0, g_failures = 0;
#define CHECK(x)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(x)) ++g_failures, std::printf("FAIL line %d: %s\n", __LINE__, #x); \
    } while (0)

using kvb::Bytes;
using kvb::Guid;
using Models = std::set<Guid>;

Guid guid(uint8_t n) {
    Guid g;
    for (int i = 0; i < 16; ++i) g.b[i] = static_cast<uint8_t>(n * 16 + i);
    return g;
}
const Guid kRock = guid(1), kStone = guid(2), kGame = guid(3);

// ---- kiln.assets as far as the check uses it ----
struct Assets {
    std::map<Guid, Bytes> vfx;  // what is served
    std::map<Guid, std::string> mods;
    Models models{kGame};
    void (*ready)(void*) = nullptr;
    void* user = nullptr;
    int registrations = 0, puts = 0;
    KilnResult put = KILN_OK, watch = KILN_OK;
} a;
std::vector<std::string> g_log;
kvx::mp::Table g_used;
KilnAssetsApi g_assets{};
KilnAssetsVfxApi g_assets_vfx{};
KilnApi g_api{};

bool said(const std::string& text) {
    for (const std::string& l : g_log)
        if (l.find(text) != std::string::npos) return true;
    return false;
}

KilnResult KILN_CALL put(KilnOwner owner, KilnStr mod, const KilnAssetKey* k, const void* data, size_t n, uint32_t flags) {
    Guid g;
    std::memcpy(g.b, k->guid, 16);
    CHECK(owner == 7 && k->type == kvb::kTypeVfx && k->part == 0 && flags == KILN_ASSET_PUT_OVERRIDE && a.vfx.count(g) == 1);
    CHECK(std::string(mod.ptr, mod.len) == a.mods[g]);
    ++a.puts;
    if (a.put != KILN_OK) return a.put;
    a.vfx[g].assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + n);
    return KILN_OK;
}

void tables() {
    g_assets.header = {sizeof g_assets, 1};
    g_assets.when_resources_ready = [](void(KILN_CALL * fn)(void*), void* user) -> KilnResult {
        if (a.watch != KILN_OK) return a.watch;
        ++a.registrations;
        a.ready = fn, a.user = user;
        return KILN_OK;
    };
    g_assets.resource_read = [](const KilnAssetKey* k, void*, size_t cap, size_t* n) -> KilnResult {
        Guid g;
        std::memcpy(g.b, k->guid, 16);
        CHECK(k->type == 0x177394c7u && k->part == 0);
        if (!a.models.count(g)) return KILN_ERR_NOT_FOUND;
        *n = 300;
        return cap < 300 ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    };
    g_assets_vfx.header = {sizeof g_assets_vfx, 1};
    g_assets_vfx.resource_put = &put;
    g_api.size = sizeof g_api;
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string s(name.ptr, name.len);
        return s == KILN_ASSETS_SERVICE ? static_cast<const void*>(&g_assets) : s == KILN_ASSETS_VFX_SERVICE ? &g_assets_vfx : nullptr;
    };
}

// One mod's effects as the boot cook makes them; a model key "item:0x0000000N" is guid(N).
std::map<std::string, Bytes> cook(const std::string& effects) {
    kvb::ModInput mod;
    mod.id = "m";
    mod.side = "client";
    mod.clients = "mod";
    mod.documents.emplace_back("blocks/a.json", R"({"format":1,"vfx":)" + effects + "}");
    kvb::CookOptions opt;
    opt.model_of = [](const std::string& key, Guid* g, std::string*) {
        *g = guid(static_cast<uint8_t>(key.back() - '0'));
        return kvb::CookOptions::ModelAnswer::Known;
    };
    const kvb::CookResult r = kvb::cook_mods({mod}, opt);
    for (const std::string& e : r.errors) std::printf("cook: %s\n", e.c_str());
    std::map<std::string, Bytes> out;
    for (const kvb::BuiltBlock& b : r.blocks)
        for (const kvb::ServedResource& s : r.resources)
            if (s.type == kvb::kTypeVfx && s.guid == b.guid) out[b.name] = s.data;
    return out;
}
const char* const kEffects = R"({
    "rock":{"particles":[{"burst":1,"model":"item:0x00000001"}]},
    "both":{"particles":[{"burst":1,"model":"item:0x00000002"},{"burst":2,"model":"item:0x00000001"},{"burst":3,"model":"item:0x00000003"},
                         {"burst":4,"model":"item:0x00000001"}]},
    "game":{"particles":[{"burst":1,"model":"item:0x00000003"}]},
    "glow":{"particles":[{"burst":1}]}})";

uint32_t u32(const Bytes& b, size_t at) {
    uint32_t v = 0;
    std::memcpy(&v, &b[at], 4);
    return v;
}
void set32(Bytes& b, size_t at, uint32_t v) { std::memcpy(&b[at], &v, 4); }

// Each patch point as the game reads it: {its 16-bit place, its model}, in order.
std::vector<std::pair<uint32_t, Guid>> points(const Bytes& b) {
    std::vector<std::pair<uint32_t, Guid>> out;
    const size_t at = 0x3c + u32(b, 0x3c);
    for (uint32_t i = 0; i < u32(b, 0x40); ++i) {
        Guid g;
        std::memcpy(g.b, &b[at + 20 * i + 4], 16);
        out.emplace_back(u32(b, at + 20 * i), g);
    }
    return out;
}

void bytes() {
    using kvx::mp::models_in;
    using kvx::mp::take_out;
    const std::map<std::string, Bytes> fx = cook(kEffects);
    CHECK(fx.size() == 4);
    CHECK(models_in(fx.at("rock")) == Models{kRock} && models_in(fx.at("glow")).empty());
    CHECK((models_in(fx.at("both")) == Models{kRock, kStone, kGame}));

    // the only model: no patch point is left, and nothing else of the effect moved
    Bytes b = fx.at("rock");
    CHECK(take_out(&b, {kRock}) == 1 && models_in(b).empty() && u32(b, 0x3c) == 0 && u32(b, 0x40) == 0 && b.size() == fx.at("rock").size());
    {
        Bytes back = b;
        const size_t at = 0x3c + u32(fx.at("rock"), 0x3c);
        std::memcpy(&back[0x3c], &fx.at("rock")[0x3c], 8);
        std::memcpy(&back[at], &fx.at("rock")[at], 20);
        CHECK(back == fx.at("rock"));
    }
    // two of four: the others keep their own places and their order
    const auto was = points(fx.at("both"));
    CHECK(was.size() == 4);
    b = fx.at("both");
    CHECK(take_out(&b, {kRock, guid(9)}) == 2 && b.size() == fx.at("both").size());
    CHECK((points(b) == std::vector<std::pair<uint32_t, Guid>>{was[0], was[2]}));
    // nothing to take out: not a byte changes
    b = fx.at("both");
    CHECK(take_out(&b, {guid(9)}) == 0 && take_out(&b, {}) == 0 && b == fx.at("both"));
    // bytes that don't hold together are left as they are
    for (const auto& [field, value] : std::vector<std::pair<size_t, uint32_t>>{
             {0x40, 0x0fffffff}, {0x40, 0xffffffff}, {0x3c, 0x7fffffff}, {0x3c, 0x80000000}, {0x3c, static_cast<uint32_t>(-0x3d)}}) {
        Bytes bad = fx.at("rock");
        set32(bad, field, value);
        const Bytes before = bad;
        CHECK(models_in(bad).empty() && take_out(&bad, {kRock}) == 0 && bad == before);
    }
    for (const size_t n : {size_t{0}, size_t{0x3c}, size_t{0x43}}) {
        Bytes cut(fx.at("rock").begin(), fx.at("rock").begin() + static_cast<std::ptrdiff_t>(n));
        CHECK(models_in(cut).empty() && take_out(&cut, {kRock}) == 0);
    }
}

// A start: the effects served as boot.cpp serves them, then the game's resources start. Returns what changed() was told.
std::map<Guid, Bytes> start(const std::map<std::string, Bytes>& fx, bool taken_back = false) {
    a.vfx.clear(), a.mods.clear(), g_log.clear(), a.puts = 0;
    for (const auto& [name, data] : fx) {
        const Guid g = kvb::block_id("m", "vfx", name);
        a.vfx[g] = data, a.mods[g] = "m";
        kvx::mp::served("m", "m:" + name, g, data);
    }
    if (taken_back) kvx::mp::unserved();
    static std::map<Guid, Bytes> changed;
    changed.clear();
    kvx::mp::check_served(&g_api, 7, [](const Guid& g, const Bytes& b) { changed[g] = b; });
    CHECK(a.ready != nullptr);
    if (a.ready) a.ready(a.user);
    return changed;
}

void at_ready() {
    const std::map<std::string, Bytes> fx = cook(kEffects);
    const auto id = [](const char* name) { return kvb::block_id("m", "vfx", name); };
    const auto known = [](const Guid& g, bool late = false) { return kvx::mp::Answer{true, g, "", late}; };

    // every model is there: nothing is put again
    a.models = {kRock, kStone, kGame};
    CHECK(start(fx).empty() && a.puts == 0 && said("3 model(s)"));

    // one is not: it goes from both effects that name it and the rest stays; the next cook of this start is refused it
    a.models = {kStone, kGame};
    g_used = {{"item:0x00000001", known(kRock)}, {"item:0x00000002", known(kStone)}};
    std::map<Guid, Bytes> changed = start(fx);
    CHECK(changed.size() == 2 && a.puts == 2 && changed.count(id("rock")) && changed.count(id("both")));
    CHECK(kvx::mp::models_in(a.vfx[id("rock")]).empty() && (kvx::mp::models_in(a.vfx[id("both")]) == Models{kStone, kGame}));
    CHECK(a.vfx[id("game")] == fx.at("game") && a.vfx[id("glow")] == fx.at("glow"));
    CHECK(changed[id("rock")] == a.vfx[id("rock")] && changed[id("both")] == a.vfx[id("both")]);
    CHECK(said(kvb::guid_text(kRock)) && said("m:rock") && said("m:both") && !said("m:game") && !said(kvb::guid_text(kStone)));
    CHECK(!g_used.at("item:0x00000001").known && !g_used.at("item:0x00000001").why.empty() && g_used.at("item:0x00000002").known);

    // an earlier session saw it come later (a mod's code puts it): it stays in
    g_used = {{"item:0x00000001", known(kRock, true)}};
    CHECK(start(fx).empty() && a.puts == 0 && g_used.at("item:0x00000001").known);

    // kiln.assets refuses the changed effect: nobody is told of bytes that are not served
    g_used.clear();
    a.put = KILN_ERR_UNAVAILABLE;
    CHECK(start(fx).empty() && a.puts == 2 && a.vfx[id("rock")] == fx.at("rock") && said("refused"));
    a.put = KILN_OK;

    // a build that was taken back has nothing served to look at
    CHECK(start(fx, true).empty() && a.puts == 0);
    CHECK(a.registrations == 1);  // one callback a process, however often the build is prepared
}

}  // namespace

namespace kvx {
void vlog(int, const char* fmt, ...) {
    char line[2048];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(line, sizeof line, fmt, args);
    va_end(args);
    g_log.emplace_back(line);
}
namespace mp {
std::set<kvb::Guid> gone(const std::set<kvb::Guid>& missing) { return gone(&g_used, missing); }
}  // namespace mp
}  // namespace kvx

int main() {
    tables();
    bytes();
    at_ready();
    std::printf("models nobody has: %u checks, %u failed\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
