// SPDX-License-Identifier: MIT
// Host test of the saved records' engine on the Gate core's frozen seams (src/services/gate_save_core.h over
// src/services/gate_host.h, G1a v1): a stand-in of kiln::gate's persistence calls records what the adapter asks. Staging
// takes the core's saved rows (not SESSION ones, not fields without an ids.lock id), a load restores a loaded mod's hold
// with the field handle of its ids.lock id, parks nothing in the core for a failed mod (Q2: set aside, reported), and
// hands an uninstalled mod's row to remove_absent (queued: compare-before-write at the next turn); the binder's
// persist_key/match_key answer for keys Kiln.Saves does not match. Run by test-gate-save.sh (ASan/UBSan).
#include <cstdio>
#include <cstring>
#include <map>
#include <optional>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "../src/services/gate_save.cpp"
#include "../src/services/gate_save_core.h"

namespace {
int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    ok ? ++g_pass : ++g_fail;
}

// ---- a stand-in of the core's seams (gate_host.h) ----
std::vector<kiln::gate::Record> g_rows;
std::map<std::string, uint32_t> g_fields{{"creatureState/attributes.stamina", 41}, {"worldState/timeScale", 52}, {"petState/taming.heldRefunds", 63}};
std::map<std::string, uint32_t> g_lock{{"creatureState/7", 41}, {"worldState/2", 52}, {"petState/11", 63}};
std::map<uint32_t, uint32_t> g_flags{{63, KILN_GATE_F_RESTORE | KILN_GATE_F_LIST}};
std::map<std::string, kiln::gate::ModState> g_mods;
std::vector<kiln::gate::Record> g_restored, g_removed;
std::vector<std::string> g_unmatched;
std::string g_persisted = "pet:9";
}  // namespace

namespace kiln::gate {
void for_each_record(uint32_t world_kind, bool saved_only, const std::function<void(const Record&)>& fn) {
    if (world_kind != KILN_WORLD_SERVER || !saved_only) return;
    for (const Record& r : g_rows) fn(r);
}
KilnResult persist_key(uint32_t field, const KilnGateKey& key, std::string* out) {
    if (field != 52 || key.kind != KILN_GATE_KEY_PET) return KILN_ERR_UNAVAILABLE;
    *out = g_persisted;
    return KILN_OK;
}
KilnResult match_key(uint32_t field, std::string_view persisted, KilnGateKey* out) {
    if (field != 52) return KILN_ERR_UNAVAILABLE;
    if (persisted != "pet:9") return KILN_ERR_NOT_FOUND;
    *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_PET, 9, 0};
    return KILN_OK;
}
int32_t key_alive(uint32_t, const KilnGateKey&) { return 1; }
uint32_t field_by_name(std::string_view registry, std::string_view field) {
    auto it = g_fields.find(std::string(registry) + "/" + std::string(field));
    return it == g_fields.end() ? 0 : it->second;
}
uint32_t field_by_lock_id(std::string_view registry, uint32_t lock_id) {
    auto it = g_lock.find(std::string(registry) + "/" + std::to_string(lock_id));
    return it == g_lock.end() ? 0 : it->second;
}
uint32_t field_flags(uint32_t field) {
    auto it = g_flags.find(field);
    return it == g_flags.end() ? 0 : it->second;
}
ModState mod_state(std::string_view mod) {
    auto it = g_mods.find(std::string(mod));
    return it == g_mods.end() ? ModState::Absent : it->second;
}
std::map<std::string, ModState> g_hosted;  // G5b: what kiln-emf's bound packages say
std::optional<ModState> hosted_state(std::string_view mod) {
    auto it = g_hosted.find(std::string(mod));
    return it == g_hosted.end() ? std::nullopt : std::optional<ModState>(it->second);
}
KilnResult restore(const Record& r, std::string*) {
    g_restored.push_back(r);
    return KILN_OK;
}
KilnResult park(const Record&) { return KILN_OK; }
KilnResult remove_absent(const Record& r) {
    g_removed.push_back(r);
    return KILN_OK;
}
void report_unmatched(std::string_view registry, std::string_view key, std::string_view mod, std::string_view why) {
    g_unmatched.push_back(std::string(registry) + "|" + std::string(key) + "|" + std::string(mod) + "|" + std::string(why));
}
}  // namespace kiln::gate

namespace {
using namespace kiln::gate_save;

struct FakeHost final : kiln::gate_save::Host {
    bool persist(const std::string&, const Key& live, std::string& text) override {
        if (live.kind != KILN_GATE_KEY_ENTITY) return false;  // pets: the binder's
        text = "t:wolf@1.0,2.0,3.0";
        return true;
    }
    Match match(const std::string&, const std::string& text, Key& live, std::string&) override {
        if (text == "t:wolf@1.0,2.0,3.0") {
            live = Key{KILN_GATE_KEY_ENTITY, 4711, 0};
            return Match::Matched;
        }
        if (text == "pet:77") {
            live = Key{KILN_GATE_KEY_PET, 77, 0};
            return Match::Matched;
        }
        return Match::NoMatcher;
    }
    OwnerState owner_state(const std::string&) override { return OwnerState::Unknown; }
};

KilnContentValue F(double v) {
    KilnContentValue c{};
    c.type = KILN_CV_FLOAT;
    c.f = v;
    return c;
}

kiln::gate::Record row(const char* registry, const char* field, uint32_t lock, KilnGateKey key, const char* mod, bool hold) {
    kiln::gate::Record r;
    r.world_kind = KILN_WORLD_SERVER;
    r.field = kiln::gate::field_by_lock_id(registry, lock);
    r.key = key;
    r.registry = registry;
    r.field_name = field;
    r.lock_id = lock;
    r.mod = mod;
    r.label = mod;
    r.generation = KILN_GATE_GEN_STACK;
    r.hold = hold;
    r.hold_kind = hold ? KILN_GATE_MIN : 0;
    r.lo = F(50);
    r.cadence = KILN_GATE_CADENCE_STEP;
    r.base = F(120);
    r.last = F(120);
    r.since = 900;
    r.game_count = 3;
    r.game_last = F(31);
    r.game_step = 905;
    return r;
}
}  // namespace

int main() {
    const KilnGateKey wolf{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 4711, 3};
    const KilnGateKey pet{sizeof(KilnGateKey), KILN_GATE_KEY_PET, 9, 0};
    g_rows = {row("creatureState", "attributes.stamina", 7, wolf, "my-mod", true),
              row("worldState", "timeScale", 2, pet, "my-mod", false),
              row("worldState", "timeScale", 0, pet, "my-mod", false)};  // no ids.lock id: not saved
    kiln::gate::Record session = row("creatureState", "attributes.stamina", 7, wolf, "other", true);
    session.flags = KILN_GATE_SESSION;
    g_rows.push_back(session);

    HostCore core;
    FakeHost host;
    Engine e(core, host);
    e.set_kiln("test");
    const auto staged = e.stage(3011, 0);
    std::map<std::string, std::string> by(staged.begin(), staged.end());
    const Bundle cs = decode(by["creatureState"]).bundle, ws = decode(by["worldState"]).bundle;
    check(staged.size() == 2 && cs.records.size() == 1 && ws.records.size() == 1,
          "adapter: staging takes the core's saved rows (a SESSION row and a field without an ids.lock id are left out)");
    check(cs.records[0].key == "t:wolf@1.0,2.0,3.0" && cs.records[0].field == 7 && cs.records[0].hold == kHoldMin &&
              cs.records[0].lo.f == 50 && cs.records[0].game.count == 3 && cs.records[0].game.last.f == 31 &&
              cs.records[0].since == 3011,
          "adapter: a hold row becomes a format 1 record (Kiln.Saves' key, the ids.lock id, the bounds, the game's changes)");
    check(ws.records[0].key == "pet:9" && ws.records[0].kind == Kind::Once,
          "adapter: a key Kiln.Saves cannot persist goes to the binder's persist_key");

    // the next load: my-mod is loaded, gone-mod is not installed, failed-mod failed to load
    g_rows.clear();
    g_mods["my-mod"] = kiln::gate::ModState::Loaded;
    g_mods["failed-mod"] = kiln::gate::ModState::Failed;
    Bundle extra = ws;
    extra.records[0].owner = "gone-mod";
    Bundle failed = cs;
    failed.records[0].owner = "failed-mod";
    failed.records[0].name = "stamina";  // saved under an older name: the same ids.lock id
    e.load({{"creatureState", by["creatureState"]}, {"worldState", by["worldState"]}, {"worldState~1", encode(extra)},
            {"creatureState~1", encode(failed)}},
           3011, 0);
    check(g_restored.size() == 2, "adapter: a loaded mod's hold and once row are restored");
    const kiln::gate::Record* h = nullptr;
    for (const auto& r : g_restored)
        if (r.hold) h = &r;
    check(h && h->field == 41 && h->key.kind == KILN_GATE_KEY_ENTITY && h->key.a == 4711 && h->lock_id == 7 &&
              h->hold_kind == KILN_GATE_MIN && h->lo.f == 50 && h->base.f == 120 && h->mod == "my-mod" &&
              h->world_kind == KILN_WORLD_SERVER,
          "adapter: restore gets the field handle of the ids.lock id, the live key Kiln.Saves matched, the bounds and base");
    bool binder_key = false;
    for (const auto& r : g_restored) binder_key |= !r.hold && r.key.kind == KILN_GATE_KEY_PET && r.key.a == 9 && r.field == 52;
    check(binder_key, "adapter: a key Kiln.Saves does not match is matched by the binder's match_key");
    check(g_removed.size() == 1 && g_removed[0].mod == "gone-mod" && g_removed[0].last.f == 120,
          "adapter: an uninstalled mod's row goes to remove_absent (queued: compare-before-write at the next turn)");
    bool queued = false;
    const nlohmann::json rep = nlohmann::json::parse(e.report_json());
    for (const auto& r : rep["removed"]) queued |= r["what"] == "queued";
    check(queued, "adapter: the removal is reported as queued (the core's report says reverted, kept or drifted)");
    check(e.carried() == 1 && g_unmatched.size() == 1 && g_unmatched[0].find("failed-mod") != std::string::npos &&
              g_unmatched[0].find("owner_failed") != std::string::npos,
          "adapter: a failed mod's record stays with the engine (Q2) and is told to the core's report");
    check(core.owner_state("emf:big_stacks") == OwnerState::Unknown && core.owner_state("kiln.time") == OwnerState::Unknown &&
              core.owner_state("nobody") == OwnerState::Unknown && core.owner_state("my-mod") == OwnerState::Loaded &&
              core.owner_state("failed-mod") == OwnerState::Installed,
          "adapter: the order rows' loaded and failed count; their silence is no evidence (Kiln.Saves' lists say what is gone)");
    kiln::gate::g_hosted["emf:big_stacks"] = kiln::gate::ModState::Loaded;
    kiln::gate::g_hosted["emf:gone"] = kiln::gate::ModState::Absent;
    check(core.owner_state("emf:big_stacks") == OwnerState::Loaded && core.owner_state("emf:gone") == OwnerState::Absent &&
              core.owner_state("emf:other") == OwnerState::Unknown,
          "adapter (G5b): a hosted package kiln-emf bound is loaded, one it did not bind while it bound others is absent");
    kiln::gate::g_hosted.clear();
    Record unknown;
    unknown.field = 99;
    unknown.name = "x";
    bool known = false;
    check(core.migrate_record("creatureState", unknown, known) == Migration::Unknown, "adapter: an ids.lock id the core does not know is parked");

    // KILN_GATE_F_RESTORE + KEEP with an absent mod stays carried as owner_missing and is told to the core's report
    g_restored.clear();
    g_removed.clear();
    g_unmatched.clear();
    Bundle pet_bundle;
    pet_bundle.registry = "petState";
    pet_bundle.schema = "0.1.0";
    Record keep_refund;
    keep_refund.key = "pet:77";
    keep_refund.field = 11;
    keep_refund.name = "taming.heldRefunds";
    keep_refund.owner = "missing-tamer";
    keep_refund.kind = Kind::Once;
    keep_refund.removal = kRemovalKeep;
    keep_refund.base.list = "[]";
    keep_refund.last.list = R"([{"item":"0x1"}])";
    Record revert_refund = keep_refund;
    revert_refund.owner = "reverted-tamer";
    revert_refund.removal = kRemovalRevert;
    pet_bundle.records = {keep_refund, revert_refund};
    e.load({{"petState", encode(pet_bundle)}}, 3012, 0);
    check(g_removed.size() == 1 && g_removed[0].mod == "reverted-tamer",
          "adapter: KILN_GATE_F_RESTORE with REVERT still goes to remove_absent");
    check(e.carried() == 1 && g_unmatched.size() == 1 && g_unmatched[0].find("missing-tamer") != std::string::npos &&
              g_unmatched[0].find("owner_missing") != std::string::npos,
          "adapter: KILN_GATE_F_RESTORE with KEEP stays carried (owner_missing) and is reported to the core");
    std::printf("gate_save_core_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
