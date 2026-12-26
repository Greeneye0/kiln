// SPDX-License-Identifier: MIT
// kiln.content, host test (1.0): creatures.visibilityRange written live over real store, IR, composition and regmap
// (every build row ok), wired to a fake kiln.world.relevance v1 service:
//   - unset reads 0 (game's own rule);
//   - setting a value in metres (including large values > 400 m: no cap of Kiln's own) writes to kiln.world.relevance
//     and reads back the same value;
//   - a negative value is refused;
//   - when a block/owner already set a visibility range on the template, reading creatures.visibilityRange sees it,
//     a relative registry edit builds over it, setting 0 overrides to game's own rule, and reverting clears the
//     registry override (-1.0f) so the block's value returns;
//   - world stop clears sent registry values (-1.0f);
//   - when world.relevance_range is unavailable, writes are refused cleanly with a clear reason.
#define main registry_live_baseline_main
#include "registry_live_test.cpp"
#undef main
#include "services/kiln_registry_live.h"
#include "services/kiln_world_relevance.h"

namespace {

constexpr uint32_t DRG = 0xd4a60001u, WOLF = 0x701f0002u;
constexpr size_t DRG_AT = 0x62000, WOLF_AT = 0x63000;
const uint8_t DRG_G[16] = {0xda, 0x01, 0x02, 0x03, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15};
const uint8_t WOLF_G[16] = {0x70, 0x1f, 0x02, 0x03, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15};

struct FakeVisState {
    bool avail = true;
    KilnResult set_rc = KILN_OK;
    std::map<std::array<uint8_t, 16>, float> block_ranges;
    std::map<std::array<uint8_t, 16>, float> reg_ranges;  // >= 0 means active registry override
    std::vector<std::tuple<std::array<uint8_t, 16>, float, KilnOwner>> calls;
} g_fv;

size_t g_vr_cells = 0;
double* arena_vis_range_cell() { return reinterpret_cast<double*>(g_arena + 0x7F900 + 8 * g_vr_cells++); }

uint32_t fv_available() { return g_fv.avail ? 1u : 0u; }
KilnResult fv_set_registry(const uint8_t guid[16], float meters, KilnOwner owner) {
    std::array<uint8_t, 16> k{};
    std::memcpy(k.data(), guid, 16);
    g_fv.calls.emplace_back(k, meters, owner);
    if (g_fv.set_rc != KILN_OK) return g_fv.set_rc;
    if (meters < 0.0f) g_fv.reg_ranges.erase(k);
    else g_fv.reg_ranges[k] = meters;
    return KILN_OK;
}
KilnResult fv_get_template(const uint8_t guid[16], KilnWorldRelevanceTemplateInfo* out) {
    if (!guid || !out || out->size < sizeof(KilnWorldRelevanceTemplateInfo)) return KILN_ERR_INVALID_ARGUMENT;
    std::array<uint8_t, 16> k{};
    std::memcpy(k.data(), guid, 16);
    out->range_meters = 0.0f;
    out->registry_meters = 0.0f;
    out->has_registry = 0;
    out->owner_layers = 0;
    out->owner_meters = 0.0f;
    if (auto it = g_fv.block_ranges.find(k); it != g_fv.block_ranges.end()) {
        out->owner_layers = 1;
        out->owner_meters = it->second;
        out->range_meters = it->second;
    }
    if (auto it = g_fv.reg_ranges.find(k); it != g_fv.reg_ranges.end()) {
        out->range_meters = it->second;
        out->registry_meters = it->second;
        out->has_registry = 1;
    }
    return KILN_OK;
}

const KilnWorldRelevanceApi kFakeVis = {
    {sizeof(KilnWorldRelevanceApi), KILN_WORLD_RELEVANCE_VERSION},
    &fv_available,
    nullptr,
    nullptr,
    &fv_set_registry,
    &fv_get_template,
    nullptr,
    nullptr,
};

void sections() {
    GdSectionFake& T = g_gd_sections[KILN_GD_TEMPLATES];
    T = GdSectionFake{};
    for (auto [id, at, g, name] : {std::tuple{DRG, DRG_AT, DRG_G, "Creature_Sky_Wyvern"},
                                   std::tuple{WOLF, WOLF_AT, WOLF_G, "Creature_Wolf_01"}}) {
        Entry e;
        e.id = id, e.addr = A(at), e.name = name;
        std::memcpy(e.guid, g, 16);
        T.entries[guid_text(g)] = e;
    }
}

registry::BaseModel cbase() {
    registry::BaseModel b = base();
    registry::BaseModel::Entry drg, wolf;
    drg.id = "game:creature_sky_wyvern";
    drg.fields["visibilityRange"] = registry::Value::number(0);
    wolf.id = "game:creature_wolf_01";
    wolf.fields["visibilityRange"] = registry::Value::number(0);
    b.registries["creatures"].push_back(drg);
    b.registries["creatures"].push_back(wolf);
    return b;
}

void fresh() {
    world();
    sections();
    g_fv = FakeVisState{};
    g_vis_range.clear();
    g_vis_range_due = false;
    g_vr_cells = 0;
    g_vis_range_api = [] { return &kFakeVis; };
    g_vis_range_cell = &arena_vis_range_cell;

    const registry::Schema& sc = registry_schema();
    RegistryLive in;
    in.schema = std::make_shared<const registry::Schema>(sc);
    in.on_world_thread = [](uint32_t) { return true; };
    in.regmap = g_regmap;
    in.base = cbase();
    in.result = registry::compose(sc, in.base, {}, {});
    in.report = [](const registry::Result& r, bool) { g_last_report = r, ++g_reports; };
    in.ids["creatures|game:creature_sky_wyvern"] = guid_text(DRG_G);
    in.ids["creatures|game:creature_wolf_01"] = guid_text(WOLF_G);
    in.decoded.insert("creatures.visibilityRange");
    registry_live_install(std::move(in));
    registry_live_world_begin(KILN_WORLD_SERVER);
}

std::string doc_of(const std::string& mod, const std::string& edits) {
    return "{\"ir\":1,\"mod\":\"" + mod + "\",\"stage\":\"alter\",\"edits\":" + edits + "}";
}
uint64_t change(KilnOwner owner, const std::string& mod, const std::string& edits, RegistryLiveReply* reply) {
    uint64_t h = 0;
    check(registry_live_begin(owner, mod, 4, &h) == KILN_OK, "begin");
    check(registry_live_submit(owner, h, doc_of(mod, edits), reply, nullptr) == KILN_OK, "submit");
    registry_live_commit(owner, h, reply);
    return h;
}
double read_vr(const std::string& id) {
    std::string v;
    check(registry_live_read("creatures", id, "visibilityRange", &v) == KILN_OK, "read visibilityRange for " + id);
    return std::stod(v);
}

const std::string drg_sel = R"("registry":"creatures","select":"game:creature_sky_wyvern",)";
const std::string wolf_sel = R"("registry":"creatures","select":"game:creature_wolf_01",)";

std::array<uint8_t, 16> arr(const uint8_t g[16]) {
    std::array<uint8_t, 16> a{};
    std::memcpy(a.data(), g, 16);
    return a;
}

void set_readback_large_and_revert() {
    fresh();
    check(read_vr("game:creature_sky_wyvern") == 0.0, "unset reads 0");

    RegistryLiveReply reply;
    const auto h1 = change(71, "mod.sky", "[{" + drg_sel + R"("field":"visibilityRange","op":350}])", &reply);
    check(reply.outcome == RegistryLiveOutcome::Applied, "350 m applied: " + reply.reason);
    check(g_fv.reg_ranges.count(arr(DRG_G)) && g_fv.reg_ranges[arr(DRG_G)] == 350.0f, "sent 350 to kiln.world.relevance");
    check(read_vr("game:creature_sky_wyvern") == 350.0, "read back 350");

    // Large value (> 400 m): no cap of Kiln's own.
    RegistryLiveReply r_big;
    const auto h2 = change(72, "mod.far", "[{" + wolf_sel + R"("field":"visibilityRange","op":2500}])", &r_big);
    check(r_big.outcome == RegistryLiveOutcome::Applied, "2500 m accepted without cap: " + r_big.reason);
    check(g_fv.reg_ranges[arr(WOLF_G)] == 2500.0f, "sent 2500 m unmodified");
    check(read_vr("game:creature_wolf_01") == 2500.0, "read back 2500");

    // Negative value refused.
    RegistryLiveReply r_neg;
    change(73, "mod.bad", "[{" + drg_sel + R"("field":"visibilityRange","op":-10}])", &r_neg);
    check(r_neg.outcome != RegistryLiveOutcome::Applied, "negative refused");
    check(g_fv.reg_ranges[arr(DRG_G)] == 350.0f, "negative did not clobber 350");

    // Revert restores unset (-1.0f sentinel to kiln.world.relevance).
    registry_live_revert(71, h1, &reply);
    check(g_fv.reg_ranges.count(arr(DRG_G)) == 0, "revert cleared registry override");
    check(read_vr("game:creature_sky_wyvern") == 0.0, "read back 0 after revert");

    // World stop clears remaining active registry override.
    registry_live_world_stop();
    check(g_fv.reg_ranges.count(arr(WOLF_G)) == 0, "world stop cleared active registry override");
    (void)h2;
}

void block_base_override_and_revert() {
    fresh();
    // Simulate CreatureBlock.VisibilityRange = 280 already installed on the template.
    g_fv.block_ranges[arr(DRG_G)] = 280.0f;
    check(read_vr("game:creature_sky_wyvern") == 280.0, "read sees block range when no registry edit");

    // Relative registry edit (+120) builds on top of the block's 280 -> 400.
    RegistryLiveReply r1;
    const auto h1 = change(81, "mod.tweak", "[{" + drg_sel + R"("field":"visibilityRange","op":{"add":120}}])", &r1);
    check(r1.outcome == RegistryLiveOutcome::Applied, "add over block applied: " + r1.reason);
    check(g_fv.reg_ranges[arr(DRG_G)] == 400.0f, "relative add produced 400");
    check(read_vr("game:creature_sky_wyvern") == 400.0, "read back 400");

    // Setting 0 explicitly overrides the block back to the game's own rule.
    RegistryLiveReply r2;
    const auto h2 = change(82, "mod.reset", "[{" + drg_sel + R"("field":"visibilityRange","op":0}])", &r2);
    check(r2.outcome == RegistryLiveOutcome::Applied, "0 override applied: " + r2.reason);
    check(g_fv.reg_ranges.count(arr(DRG_G)) && g_fv.reg_ranges[arr(DRG_G)] == 0.0f, "0 passed to kiln.world.relevance");
    check(read_vr("game:creature_sky_wyvern") == 0.0, "read back 0");

    // Reverting 0 restores h1's relative add over the block's 280 -> 400 (not 0 + 120!).
    registry_live_revert(82, h2, &r2);
    check(g_fv.reg_ranges[arr(DRG_G)] == 400.0f, "reverting 0 restores 400 (280 + 120)");
    check(read_vr("game:creature_sky_wyvern") == 400.0, "read back 400 after reverting 0");

    // Reverting h1 restores the block's 280.
    registry_live_revert(81, h1, &r1);
    check(g_fv.reg_ranges.count(arr(DRG_G)) == 0, "both reverted -> registry override cleared");
    check(read_vr("game:creature_sky_wyvern") == 280.0, "block's 280 visible again");
}

void unavailable_refused() {
    fresh();
    g_fv.avail = false;
    RegistryLiveReply r;
    change(91, "mod.sky", "[{" + drg_sel + R"("field":"visibilityRange","op":300}])", &r);
    check(r.outcome != RegistryLiveOutcome::Applied, "unavailable refused");
    check(r.reason.find("world.relevance_range") != std::string::npos, "reason names capability: " + r.reason);
    check(g_fv.calls.empty(), "set_registry not called when unavailable");
}

}  // namespace

int main() {
    std::vector<std::string> errs;
    g_regmap = std::make_shared<registry::map::RegMap>();
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errs)) return 2;
    int failed = 0;
    const std::pair<const char*, void (*)()> tests[] = {
        {"set_readback_large_and_revert", set_readback_large_and_revert},
        {"block_base_override_and_revert", block_base_override_and_revert},
        {"unavailable_refused", unavailable_refused},
    };
    for (const auto& [name, fn] : tests) {
        try {
            fn();
        } catch (const std::exception& e) {
            ++failed;
            std::printf("registry-live-visibility-test: FAIL %s: %s\n", name, e.what());
        }
    }
    g_vis_range_api = &vis_range_service;
    g_vis_range_cell = &heap_vis_range_cell;
    std::printf("registry-live-visibility-test: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
