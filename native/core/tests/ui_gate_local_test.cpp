// SPDX-License-Identifier: MIT
// Host test of v1-gate-local's localUi and localRender actions on the REAL Gate core (src/services/gate_core.cpp) and the
// real actions store (src/services/gate_actions_store.cpp), with the handlers the services register
// (src/services/ui_gate_actions.h for kiln.ui.values in kiln-core, services/ui/gate_game_ui.h for kiln.ui) over fakes of
// kiln.ui.values' functions (sockets and the removal, whose own checks ui_values_test's gate_remove_tests run):
//  - provider and gemForge dispatch with the shipping mappings. gameUi remains a record only;
//  - provider: the handle as decimal text, its full 64 bits to the service (a JSON number would round it), every outcome
//    of the removal to its own answer, each refusal before anything changed;
//  - gemForge: the calling mod's mask to kiln.ui.values' sockets, the effective mask in the receipt, its refusals;
//  - gameUi: a request is refused in plain words (a record of Kiln's own lines).
// Run by test-ui-gate-local.sh (ASan/UBSan).
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "gate_test_support.h"
#include "../src/gate_schema.g.h"
#include "../src/services/client_gate.h"
#include "../src/services/gate_actions_store.h"
#include "../src/services/ui_gate_actions.h"
#include "../../services/ui/gate_game_ui.h"
#include "../../services/ui/gate_light_reach.h"

namespace {
using namespace gt;
namespace cg = kiln::clientgate;
namespace gs = kiln::gate::schema;
namespace ga = kiln::uivalues::gateact;
using kiln::uivalues::GateRemove;

bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }

kiln::gate::Gate* g_real = nullptr;
kiln::gate::ActionStore* g_store = nullptr;
KilnResult KILN_CALL t_register_kind(KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) { return g_real->register_kind(s, d, k, f); }
KilnResult KILN_CALL t_unregister_kind(KilnOwner s, uint32_t k) { return g_real->unregister_kind(s, k); }
KilnGateInternalApi g_internal = [] {
    KilnGateInternalApi t{};
    t.header = {sizeof t, KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = &t_register_kind;
    t.unregister_kind = &t_unregister_kind;
    return t;
}();
const KilnGateActionsInternalApi kActionsInternal = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};

struct Side {
    Core core;
    std::unique_ptr<kiln::gate::Gate> g;
    std::unique_ptr<kiln::gate::ActionStore> store;
    KilnOwner svc = 0, mod = 0, other = 0;
    uint64_t step = 0;
    Side() {
        core.side = KILN_SIDE_CLIENT;
        core.worlds[KILN_WORLD_SERVER] = false, core.worlds[KILN_WORLD_CLIENT] = true;
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<kiln::gate::Gate>(core.env());
        core.gate = g.get();
        g_real = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            const KilnResult rc = static_cast<Side*>(u)->g->owner_info(o, &info);
            return rc == KILN_OK || rc == KILN_ERR_REVOKED ? std::string(info.label) : std::string();
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view f) { return static_cast<Side*>(u)->g->field_by_name(r, f); };
        env.now_us = [](void*) -> uint64_t { return 1000; };
        env.log = [](void*, int, const char*) {};
        store = std::make_unique<kiln::gate::ActionStore>(env);
        g_store = store.get();
        svc = core.make("service:kiln-ui");
        mod = core.make("mod:panels");
        other = core.make("mod:other");
        g->world_started(KILN_WORLD_CLIENT, 1);
    }
    ~Side() { g_real = nullptr; }
    KilnGateResult act(KilnOwner o, const std::string& ref, const std::string& json) {
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = KILN_GATE_ACTION;
        w.ref = ks(ref);
        w.json = ks(json);
        uint64_t t = 0;
        KilnGateResult r{};
        r.size = sizeof r;
        if (g->write(o, &w, &t) != KILN_OK) return std::snprintf(r.reason, sizeof r.reason, "write() failed"), r;
        g->turn(KILN_WORLD_CLIENT, ++step);
        if (g->result(t, &r) != KILN_OK) std::snprintf(r.reason, sizeof r.reason, "result() found nothing");
        return r;
    }
    std::string json_of(KilnResult (kiln::gate::ActionStore::*fn)(char*, size_t, size_t*)) {
        std::string buf(256 * 1024, '\0');
        size_t n = 0;
        if ((store.get()->*fn)(buf.data(), buf.size(), &n) != KILN_OK) return {};
        buf.resize(std::min(n, buf.size()));
        return buf;
    }
    std::string records() { return json_of(&kiln::gate::ActionStore::records_json); }
    std::string catalog() { return json_of(&kiln::gate::ActionStore::catalog_json); }
};

// ---- fakes of kiln.ui.values' functions ----
struct Fake {
    std::vector<std::pair<KilnOwner, uint32_t>> sockets;
    KilnResult sockets_rc = KILN_OK;
    uint32_t effective = 0;
    std::vector<std::pair<KilnOwner, KilnHandle>> removes;
    GateRemove remove = GateRemove::Removed;
};
Fake g_fake;
KilnResult fake_sockets_set(KilnOwner o, uint32_t mask) {
    g_fake.sockets.emplace_back(o, mask);
    return g_fake.sockets_rc;
}
uint32_t fake_sockets_effective() { return g_fake.effective; }
GateRemove fake_remove(KilnOwner o, KilnHandle h) {
    g_fake.removes.emplace_back(o, h);
    return g_fake.remove;
}
ga::Service g_service{&fake_sockets_set, &fake_sockets_effective, &fake_remove};

KilnResult KILN_CALL no_read(void*, uint32_t, const KilnGateKey&, KilnContentValue* out) { return *out = cg::vint(0), KILN_OK; }

KilnVfxApi g_vfx{};
KilnOwner g_last_light = 0;
KilnResult KILN_CALL set_light(KilnOwner owner, const uint8_t* id, float lo, float hi) {
    const uint8_t light[] = {0xd6,0xa0,0x6e,0x82,0x81,0x21,0xea,0x4f,0x8a,0xba,0x34,0x91,0xcd,0x40,0xc3,0x9d};
    g_last_light = owner;
    return !std::memcmp(id, light, 16) && lo == 42 && hi == 64 ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}
KilnResult KILN_CALL clear_light(KilnOwner owner, const uint8_t*) {
    if (g_last_light != owner) return KILN_ERR_NOT_FOUND;
    g_last_light = 0;
    return KILN_OK;
}
KilnResult KILN_CALL get_light(KilnOwner, const uint8_t*, KilnVfxCullingInfo* s) {
    if (s->size != sizeof *s) return KILN_ERR_INVALID_ARGUMENT;
    s->shown = {42,64};
    return KILN_OK;
}

struct Fixture {
    Side c;
    std::unique_ptr<cg::Kind> ui, render;
    explicit Fixture(bool activate) {
        g_fake = Fake{};
        cg::Callbacks cb;
        cb.read = &no_read;
        ui = std::make_unique<cg::Kind>(gs::kLocalUiRegistry, gs::kLocalUiFields, gs::kLocalUiFieldCount, gs::kLocalUiActions,
                                        gs::kLocalUiActionCount, gs::kLocalUiKey, KILN_WORLD_CLIENT, gs::kLocalUiSide, cb,
                                        KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
        render = std::make_unique<cg::Kind>(gs::kLocalRenderRegistry, gs::kLocalRenderFields, gs::kLocalRenderFieldCount,
                                            gs::kLocalRenderActions, gs::kLocalRenderActionCount, gs::kLocalRenderKey,
                                            KILN_WORLD_CLIENT, gs::kLocalRenderSide, cb,
                                            KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
        ui->table().on(gs::kLocalUiActGemForge, &ga::gem_forge, &g_service);
        ui->table().on(gs::kLocalUiActProvider, &ga::remove_provider, &g_service);
        render->table().on(gs::kLocalRenderActGameUi, &kui::gate_game_ui_request, nullptr);
        render->table().on(gs::kLocalRenderActSetLightReach, &kui::gate_set_light, &g_vfx);
        render->table().on(gs::kLocalRenderActClearLightReach, &kui::gate_clear_light, &g_vfx);
        check(ui->attach(&g_internal, &kActionsInternal, c.svc) && render->attach(&g_internal, &kActionsInternal, c.svc),
              "fixture: localUi and localRender register with their handlers");
        if (activate) c.g->set_mapping(render->field(gs::kLocalRenderFieldGameUi), 0, ks(""));
    }
    ~Fixture() {
        render.reset();
        ui.reset();
    }
    KilnGateResult provider(KilnOwner o, const std::string& json) { return c.act(o, "localUi[world].provider", json); }
    KilnGateResult gem(KilnOwner o, const std::string& json) { return c.act(o, "localUi[world].gemForge", json); }
};

std::string text(const KilnGateResult& r) { return "outcome " + std::to_string(r.outcome) + " " + r.reason; }
std::string entry_of(const std::string& cat, const std::string& action) {
    const size_t at = cat.find("{\"action\":\"" + action + "\"");
    if (at == std::string::npos) return {};
    const size_t next = cat.find("{\"action\":", at + 1);
    return cat.substr(at, next == std::string::npos ? std::string::npos : next - at);
}

void catalog_and_production() {
    Fixture f(false);
    const std::string cat = f.c.catalog();
    const std::string p = entry_of(cat, "localUi.provider"), g = entry_of(cat, "localUi.gemForge"),
                      u = entry_of(cat, "localRender.gameUi");
    check(has(p, R"("pending":false)") && has(p, R"("handle":{"type":"string","required":false)") && has(p, R"("removed":"bool")") &&
              has(p, R"("state":"proven")"),
          "catalog: provider takes its handle (text) and receipts removed (" + p.substr(0, 240) + ")");
    check(has(g, R"("pending":false)") && has(g, R"("categories":{"type":"int","required":false,"min":0,"max":16383)") &&
              has(g, R"("categories":"int")") && has(g, R"("effective":"int")") && has(g, R"("state":"proven")"),
          "catalog: gemForge takes its categories (0..16383) and receipts categories and effective (" + g.substr(0, 240) + ")");
    check(has(u, "a record of Kiln's own lines"), "catalog: gameUi's reason says it is a record (" + u.substr(0, 240) + ")");
    const KilnGateResult r = f.c.act(f.c.mod, "localRender[world].gameUi", "{}");
    check(r.outcome == KILN_GATE_REFUSED &&
              has(r.reason, "gate:unproven: a record of Kiln's own lines (kiln.ui puts them in at start); a request for them is refused"),
          "production: gameUi's refusal says in plain words it is a record (" + text(r) + ")");
}

void provider_requests() {
    Fixture f(false);
    // the handle's full 64 bits through decimal text (a double keeps 53)
    const KilnHandle h = (0x5576ull << 48) | 1;  // 6158109540475731969, rounds to ...968 as a double
    KilnGateResult r = f.provider(f.c.mod, R"({"handle":"6158109540475731969"})");
    check(r.outcome == KILN_GATE_APPLIED && g_fake.removes.size() == 1 && g_fake.removes[0].first == f.c.mod &&
              g_fake.removes[0].second == h && has(f.c.records(), R"("receipt":{"removed":true})"),
          "provider: the calling mod's own, removed, the exact 64-bit handle passed with its owner (" + text(r) + ")");
    check(static_cast<KilnHandle>(static_cast<double>(h)) != h, "provider: (a double would have changed this handle)");
    r = f.provider(f.c.mod, R"({"handle":"18446744073709551615"})");
    check(r.outcome == KILN_GATE_APPLIED && g_fake.removes.back().second == 18446744073709551615ull,
          "provider: the largest handle text parses exactly");
    // refused before the service: no handle, not decimal text, 0, overflow, a number
    const char* bad[] = {"{}", R"({"handle":""})", R"({"handle":"0"})", R"({"handle":"-1"})", R"({"handle":"12a"})",
                         R"({"handle":" 12"})", R"({"handle":"18446744073709551616"})", R"({"handle":"0x5576"})"};
    const size_t before = g_fake.removes.size();
    for (const char* j : bad) {
        r = f.provider(f.c.mod, j);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: provider:") && g_fake.removes.size() == before,
              std::string("provider: ") + j + " is refused gate:range before anything (" + text(r) + ")");
    }
    r = f.provider(f.c.mod, R"({"handle":6158109540475731969})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: provider: \"handle\" is string") && g_fake.removes.size() == before,
          "provider: a JSON number is refused by the schema (it could not keep the handle) (" + text(r) + ")");
    // every outcome of the removal
    const struct { GateRemove why; uint32_t outcome; const char* want; } cases[] = {
        {GateRemove::NotFound, KILN_GATE_REFUSED, "gate:refused: provider: no live UI provider has that handle"},
        {GateRemove::NotOwn, KILN_GATE_REFUSED, "gate:refused: provider: that UI provider is another mod's"},
        {GateRemove::NoDisposer, KILN_GATE_REFUSED, "gate:refused: provider: Kiln.Ui registered no provider in this game"},
        {GateRemove::Unbridged, KILN_GATE_REFUSED, "gate:refused: provider: Kiln.Ui keeps no registration of that handle"},
        {GateRemove::Faulted, KILN_GATE_REFUSED, "gate:refused: provider: Kiln.Ui's disposal faulted"},
        {GateRemove::Kept, KILN_GATE_REFUSED, "kiln.ui.values still has its provider"},
        {GateRemove::Raced, KILN_GATE_REFUSED, "gate:refused: provider: it was removed meanwhile"},
    };
    for (const auto& x : cases) {
        g_fake.remove = x.why;
        r = f.provider(f.c.other, R"({"handle":"6158109540475731970"})");
        check(r.outcome == x.outcome && has(r.reason, x.want) && g_fake.removes.back().first == f.c.other,
              std::string("provider: ") + x.want + " (" + text(r) + ")");
    }
}

void gem_forge_requests() {
    Fixture f(false);
    // Service outputs are supplied by the fixture. ui_values_gate_remove_test.inc
    // checks the actual masks, including Weapons, replacement, clear and retirement.
    g_fake.effective = 1;
    KilnGateResult r = f.gem(f.c.mod, R"({"categories":5})");
    check(r.outcome == KILN_GATE_APPLIED && g_fake.sockets.size() == 1 && g_fake.sockets[0].first == f.c.mod &&
              g_fake.sockets[0].second == 5 && has(f.c.records(), R"("receipt":{"categories":5,"effective":1})"),
          "gemForge: the calling mod's mask set, the effective mask in the receipt (" + text(r) + ")");
    g_fake.effective = 3;
    r = f.gem(f.c.other, R"({"categories":2})");
    check(r.outcome == KILN_GATE_APPLIED && g_fake.sockets.back().first == f.c.other &&
              has(f.c.records(), R"("receipt":{"categories":2,"effective":3})"),
          "gemForge: another mod's mask is its own; the receipt shows them together");
    g_fake.effective = 2;
    r = f.gem(f.c.mod, R"({"categories":0})");
    check(r.outcome == KILN_GATE_APPLIED && g_fake.sockets.back().second == 0 &&
              has(f.c.records(), R"("receipt":{"categories":0,"effective":2})"), "gemForge: 0 takes the calling mod's back");
    const size_t before = g_fake.sockets.size();
    r = f.gem(f.c.mod, "{}");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: gemForge: \"categories\" is needed") && g_fake.sockets.size() == before,
          "gemForge: without categories: refused before anything (" + text(r) + ")");
    r = f.gem(f.c.mod, R"({"categories":16384})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: gemForge: \"categories\" is int in [0, 16383]") &&
              g_fake.sockets.size() == before,
          "gemForge: a bit past 13: refused by the schema (" + text(r) + ")");
    g_fake.sockets_rc = KILN_ERR_UNAVAILABLE;
    r = f.gem(f.c.mod, R"({"categories":1})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:unavailable: gemForge:"), "gemForge: sockets off here: unavailable");
    g_fake.sockets_rc = KILN_ERR_REVOKED;
    r = f.gem(f.c.mod, R"({"categories":1})");
    check(r.outcome == KILN_GATE_DROPPED && has(r.reason, "gate:revoked"), "gemForge: a revoked owner: dropped");
    g_fake.sockets_rc = KILN_ERR_INVALID_ARGUMENT;
    r = f.gem(f.c.mod, R"({"categories":1})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: gemForge:"), "gemForge: the service's own refusal: range");
}

void light_requests() {
    Fixture f(false);
    g_vfx.header.size = offsetof(KilnVfxApi, get_culling);
    g_vfx.set_culling = &set_light;
    g_vfx.get_culling = &get_light;
    g_vfx.clear_culling = &clear_light;
    const auto reach = [&](const char* args) { return f.c.act(f.c.mod, "localRender[world].setLightReach", args); };
    KilnContentValue out{};
    check(reach(R"({"min":42,"max":64})").outcome == KILN_GATE_REFUSED && !g_last_light &&
          kui::gate_light_read(&g_vfx, 2, &out) == KILN_ERR_UNAVAILABLE, "light: short vfx table");
    g_vfx.header.size = sizeof g_vfx;
    check(reach(R"({"min":64,"max":42})").outcome == KILN_GATE_REFUSED && !g_last_light, "light: reversed");
    check(reach(R"({"min":42,"max":64})").outcome == KILN_GATE_APPLIED && g_last_light == f.c.mod,
          "light: forwards owner and light id");
    check(kui::gate_light_read(&g_vfx, 2, &out) == KILN_OK && out.f == 42 &&
          kui::gate_light_read(&g_vfx, 3, &out) == KILN_OK && out.f == 64, "light: renderer pair");
    check(f.c.act(f.c.mod, "localRender[world].clearLightReach", "{}").outcome == KILN_GATE_APPLIED && !g_last_light,
          "light: caller gives back reach");
}

void game_ui_request() {
    Fixture f(true);
    f.render->noted(0, gs::kLocalRenderActGameUi, cg::world_key(), "kiln.ui popup panels");
    const KilnGateResult r = f.c.act(f.c.mod, "localRender[world].gameUi", "{}");
    const auto rec = f.c.records();
    check(has(rec, R"("action":"localRender.gameUi","who":"kiln.ui","calls":1,"noted":1,"refused":0)") &&
              has(rec, R"("action":"localRender.gameUi","who":"panels","calls":1,"noted":0,"refused":1)") &&
              has(rec, R"("source":"kiln.ui popup panels")"),
          "gameUi: the service note stays separate from a refused request (" + rec.substr(0, 320) + ")");
    check(r.outcome == KILN_GATE_REFUSED &&
              has(r.reason, "gate:refused: gameUi: Kiln's own menu and popup lines are a record of what Kiln shows"),
          "gameUi: even activated, a request is refused in plain words (" + text(r) + ")");
}

}  // namespace

int main() {
    catalog_and_production();
    provider_requests();
    gem_forge_requests();
    game_ui_request();
    light_requests();
    return finish("ui_gate_local_test");
}
