// SPDX-License-Identifier: MIT
// Host test of the petState binder (../pet_state.h) under the real Gate core and G10's action store: reads of what Kiln.Pets
// and Kiln.Taming publish, the held taming refunds (a LIST field the binder keeps: list ops, the journal's list rows, the
// record G1b's save stages, the value handed back at a restart's load, a removed mod's revert), refusals, the key forms and
// Kiln.Pets' requests counted as noted actions. Run by test-pet-state.sh (ASan/UBSan). PETSTATE_RED=1: no binder.
#include <cstdlib>

#include "../../../core/tests/gate_test_support.h"
#include "../../../core/src/services/gate_actions_store.h"
#include "../pet_state.h"

using namespace gt;
using kcc::petstate::Binder;
using kiln::gate::Gate;

namespace {

kiln::gate::ActionStore* g_store = nullptr;
const KilnGateActionsInternalApi kActionsInternal = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};

constexpr const char* kPet = "0f8e1c2a-3b4d-4e5f-8a9b-0c1d2e3f4a5b";
constexpr const char* kAttempt = "c0ffee00-1111-4222-8333-444455556666";

struct Fixture {
    Core core;
    std::unique_ptr<Gate> g;
    std::unique_ptr<kiln::gate::ActionStore> store;
    Binder b;
    KilnOwner svc = 0;
    uint32_t kind = 0, first = 0;
    bool registered = false;
    uint64_t step = 0;
    Fixture() {
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env());
        core.gate = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            auto* f = static_cast<Fixture*>(u);
            std::lock_guard l(f->core.mu);
            auto it = f->core.ids.find(o);
            return it == f->core.ids.end() ? std::string() : it->second.substr(it->second.find(':') + 1);
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view n) { return static_cast<Fixture*>(u)->g->field_by_name(r, n); };
        env.now_us = [](void*) { return uint64_t{1000}; };
        env.log = [](void*, int, const char*) {};
        store = std::make_unique<kiln::gate::ActionStore>(env);
        g_store = store.get();
        svc = core.make("service:kiln-pets");
        if (!std::getenv("PETSTATE_RED")) {
            registered = g->register_kind(svc, &b.desc(), &kind, &first) == KILN_OK;
            if (registered) b.actions().attach(&kActionsInternal, svc, b.desc(), first);
        }
    }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
    uint32_t field(const char* n) { return first + b.index_of(n); }
    static KilnGateKey key(const char* guid) {
        uint64_t a = 0;
        kcc::petstate::key_of_text(guid, &a);
        return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_PET, a, 0};
    }
    uint64_t list(KilnOwner o, const char* guid, const std::string& ops, uint32_t removal = KILN_GATE_REMOVAL_KEEP) {
        KilnGateWrite w = wr(field("taming.heldRefunds"), key(guid), KilnContentValue{});
        w.json = ks(ops);
        w.removal = removal;
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    std::string refunds(const char* guid) {
        char buf[4096];
        size_t len = 0;
        const std::string ref = std::string("petState[pet:") + guid + "].taming.heldRefunds";
        if (g->read_json(svc, ks(ref), buf, sizeof buf, &len) != KILN_OK) return "?";
        return std::string(buf, len);
    }
    KilnContentValue read(const char* f, const char* guid) {
        KilnContentValue v{};
        const KilnGateKey k = key(guid);
        if (g->read(svc, field(f), &k, &v) != KILN_OK) v.type = 99;
        return v;
    }
};

const std::string kList = R"([{"item":"game:food_t2_dog_bait","taken":2,"owner":"0110000100abcdef.1f3e","definition":"tamer:hound","secondsLeft":3550}])";

void test_publish_and_read() {
    Fixture f;
    check(f.registered, "kiln.pets' petState kind registers with the Gate");
    std::string why;
    check(f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"(","summoned":true,"order":1,"downed":false,"level":7,"health":90,"healthMax":120}],)" +
                          R"("attempts":[{"id":")" + kAttempt + R"(","progress":1,"steps":3}]})",
                      &why),
          "Kiln.Pets and Kiln.Taming publish a pet and an attempt");
    check(f.read("summoned", kPet).i == 1 && f.read("order", kPet).i == 1 && f.read("level", kPet).i == 7 &&
              f.read("health", kPet).i == 90 && f.read("healthMax", kPet).i == 120,
          "petState reads what Kiln.Pets published (summoned, stay, level 7, health 90/120)");
    check(f.read("taming.progress", kAttempt).i == 1 && f.read("taming.steps", kAttempt).i == 3, "an attempt's progress and steps (1 of 3)");
    check(f.read("summoned", kAttempt).type == 99, "an attempt has no pet fields (not found)");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey k{};
    check(f.g->resolve(ks(std::string("petState[pet:") + kPet + "].level"), &fd, &k) == KILN_OK && k.a == Fixture::key(kPet).a,
          "petState[pet:<guid>] resolves to the folded key");
    char text[64];
    size_t n = 0;
    f.b.desc().format_key(f.b.desc().user, &k, text, sizeof text, &n);
    check(std::string(text, n) == "pet:" + std::to_string(k.a), "its text form is pet:<a> (G1b's persistent key)");
    check(f.g->resolve(ks("petState[pet:" + std::to_string(k.a) + "].level"), &fd, &k) == KILN_OK && k.a == Fixture::key(kPet).a,
          "pet:<a> resolves back to the same key");
    check(!f.b.publish("[1]", &why) && !f.b.publish(R"({"pets":[{"summoned":true}]})", &why), "a document that is not one is refused");
    f.b.publish(std::string(R"({"gone":[")") + kPet + R"("]})", &why);
    check(f.read("level", kPet).type == 99, "a pet that is gone reads nothing");
}

void test_held_refunds() {
    Fixture f;
    const KilnOwner tamer = f.core.make("mod:tamer");
    const uint64_t t = f.list(tamer, kAttempt, R"({"set":)" + kList + "}");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.refunds(kAttempt) == nlohmann::json::parse(kList).dump(),
          "Kiln.Taming's held refunds are written as the taming mod's list (APPLIED) and read back");
    // G1b's save stages it: a list row with the list before and after the mod's op
    bool staged = false;
    f.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& r) {
        if (r.field_name == "taming.heldRefunds" && r.mod == "tamer" && r.last_json == nlohmann::json::parse(kList).dump() &&
            r.base_json == "[]" && r.removal == KILN_GATE_REMOVAL_KEEP)
            staged = true;
    });
    check(staged, "the save stages it: a saved list row of the mod (base [], last the list, KEEP)");
    // refusals
    const uint64_t bad = f.list(tamer, kAttempt, R"({"push":[1]})");
    const uint64_t ro = [&] {
        KilnGateWrite w = wr(f.field("level"), Fixture::key(kPet), vi(3));
        uint64_t x = 0;
        f.g->write(tamer, &w, &x);
        return x;
    }();
    f.turn();
    check(res(*f.g, bad).outcome == KILN_GATE_REFUSED && has(res(*f.g, bad).reason, "list ops"), "an unknown list op: REFUSED");
    check(res(*f.g, ro).outcome == KILN_GATE_REFUSED && has(res(*f.g, ro).reason, "gate:read_only"), "a published pet field is read only");
    const uint64_t clr = f.list(tamer, kAttempt, R"({"clear":true})");
    f.turn();
    check(res(*f.g, clr).outcome == KILN_GATE_APPLIED && f.refunds(kAttempt) == "[]", "clear: the refunds were given back");
}

void test_restart_restores() {
    // the first session: a held refund, staged by the save
    kiln::gate::Record saved;
    {
        Fixture f;
        const KilnOwner tamer = f.core.make("mod:tamer");
        f.list(tamer, kAttempt, R"({"set":)" + kList + "}");
        f.turn();
        f.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& r) {
            if (r.field_name == "taming.heldRefunds") saved = r;
        });
    }
    check(!saved.last_json.empty(), "a record to load");
    // a restart: a new process, an empty binder; G1b's load restores the record of the loaded mod
    Fixture f;
    f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
    check(f.refunds(kAttempt) == "[]", "after the restart the binder has nothing of its own");
    kiln::gate::Record r = saved;
    r.field = f.field("taming.heldRefunds");
    std::string why;
    check(f.g->restore(r, &why) == KILN_OK, "G1b restores the record (the mod loaded)");
    f.turn();
    check(f.refunds(kAttempt) == nlohmann::json::parse(kList).dump(),
          "the held refund is back after the restart: the Gate handed the saved list to the binder (F_RESTORE)");
    // the mod is removed: its row reverts to the list before its first op (the saved base)
    Fixture d;
    kiln::gate::Record rr = saved;
    rr.field = d.field("taming.heldRefunds");
    rr.removal = KILN_GATE_REMOVAL_REVERT;
    d.g->restore(rr, &why);
    d.turn();
    kiln::gate::Record gone = saved;
    gone.field = d.field("taming.heldRefunds");
    gone.removal = KILN_GATE_REMOVAL_REVERT;
    d.g->remove_absent(gone);
    for (int i = 0; i < 2; ++i) d.turn();
    check(d.refunds(kAttempt) == "[]", "an uninstalled mod's held refunds revert to the saved base ([])");
}

// The Gate reads (and saves) a list of 65,535 bytes at most (bread_json, read_json: 64 KiB with its NUL). The binder took a
// list of exactly 65,536 bytes at a write: APPLIED, but the Gate could neither read it back nor save it.
std::string gate_list(Fixture& f, const char* guid, KilnResult* rc) {
    std::string buf(1 << 17, '\0');
    size_t len = 0;
    *rc = f.g->read_json(f.svc, ks(std::string("petState[pet:") + guid + "].taming.heldRefunds"), buf.data(), buf.size(), &len);
    buf.resize(*rc == KILN_OK ? len : 0);
    return buf;
}

void test_list_bound() {
    // a write whose list, as the binder keeps it (1e9 written out as 1000000000.0), is exactly 64 KiB, its list ops under 64 KiB
    Fixture f;
    const KilnOwner m = f.core.make("mod:tamer");
    auto op = [](size_t n) { return std::string(R"({"set":[{"n":1e9,"p":")") + std::string(n, 'x') + R"("}]})"; };
    const size_t base = nlohmann::json::parse(op(0))["set"].dump().size();
    const std::string at = op(65536 - base), under = op(65535 - base);
    check(at.size() <= 65536 && nlohmann::json::parse(at)["set"].dump().size() == 65536, "the test's ops: within the Gate's 64 KiB, a list of 64 KiB");
    const uint64_t t1 = f.list(m, kAttempt, at);
    f.turn();
    check(t1 && res(*f.g, t1).outcome == KILN_GATE_REFUSED && has(res(*f.g, t1).reason, "gate:range"), "a list of 64 KiB is refused (gate:range)");
    const uint64_t t2 = f.list(m, kAttempt, under);
    f.turn();
    KilnResult rc = KILN_OK;
    const std::string now = gate_list(f, kAttempt, &rc);
    check(t2 && res(*f.g, t2).outcome == KILN_GATE_APPLIED && rc == KILN_OK && now.size() == 65535, "one byte less is written and the Gate reads it");
}

// The binder lives as long as the process (kiln.pets' static). A host that left its world and hosted another in the same
// process kept the first world's rows: the second world read the first world's held refunds (Kiln.Taming's restore takes a
// list it reads there as that world's own holds, so a hold could be refunded twice) and pets, and the second world's Gate
// row saved the first world's list as the list before Kiln.Taming's first op. The rows start anew with each server world.
uint64_t g_epoch = 7;  // the server world's session (kiln.pets' server_epoch; 0: none)
uint64_t epoch_now() { return g_epoch; }
void new_world(Fixture& f, uint64_t session) {
    f.g->world_stopping(KILN_WORLD_SERVER);
    g_epoch = 0;  // the main menu: no server world
    f.g->world_started(KILN_WORLD_SERVER, session);
    g_epoch = session;
}

void test_new_world_starts_fresh() {
    Fixture f;
    g_epoch = 7;  // server world session 7
    f.b.epoch_from(&epoch_now);
    std::string why;
    const KilnOwner tamer = f.core.make("mod:tamer");
    f.list(tamer, kAttempt, R"({"set":)" + kList + "}");  // Kiln.Taming's list (Keep)
    f.turn();
    check(f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"(","level":7}]})", &why), "the first world publishes a pet");
    kiln::gate::Record saved;
    f.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& r) {
        if (r.field_name == "taming.heldRefunds") saved = r;
    });
    check(!saved.last_json.empty(), "the first world's save stages the list");
    g_epoch = 0;  // the world is being destroyed: no session for a moment
    check(f.refunds(kAttempt) == nlohmann::json::parse(kList).dump() && f.read("level", kPet).i == 7, "no server world for a moment: the rows stay");
    g_epoch = 7;
    new_world(f, 8);  // the host leaves and hosts another world
    check(f.refunds(kAttempt) == "[]", "the second world reads none of the first world's held refunds: " + f.refunds(kAttempt));
    check(f.read("level", kPet).type == 99, "nor the first world's pets");
    f.list(tamer, kAttempt, R"({"clear":true})");  // Kiln.Taming writes there
    f.turn();
    std::string base = "?";
    f.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& r) {
        if (r.field_name == "taming.heldRefunds") base = r.base_json;
    });
    check(base == "[]", "the second world's save holds nothing of the first world's list (its list before the mod's op): " + base);
    new_world(f, 9);  // the first world hosted again: its own save hands its list back
    f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
    check(f.g->restore(saved, &why) == KILN_OK, "the first world's record is restored (" + why + ")");
    f.turn();
    check(f.refunds(kAttempt) == nlohmann::json::parse(kList).dump(), "the first world again: its held refund is back: " + f.refunds(kAttempt));
    // a call that read the session before the newer one began (a reader on another thread) comes late: sessions only go
    // forward, so it starts nothing anew, and the newer world keeps its rows
    g_epoch = 8;
    const std::string late_read = f.refunds(kAttempt);
    g_epoch = 9;
    check(f.refunds(kAttempt) == nlohmann::json::parse(kList).dump(), "a late call of an older session clears nothing: " + f.refunds(kAttempt));
    // ...and it is a call of a world that ended: it reads nothing of the newer world, and its write or published pet never
    // goes into the newer world's rows (where they would stay for that world)
    check(late_read == "[]", "a late read of an older session reads none of the newer world's list: " + late_read);
    g_epoch = 8;
    const uint64_t late = f.list(tamer, kAttempt, R"({"clear":true})");
    f.turn();
    const bool published = f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"(","level":3}]})", &why);
    g_epoch = 9;
    check(late && res(*f.g, late).outcome == KILN_GATE_REFUSED && has(res(*f.g, late).reason, "gate:no_key") &&
              f.refunds(kAttempt) == nlohmann::json::parse(kList).dump(),
          "a late write of an older session is refused (gate:no_key) and the newer world keeps its list: " + f.refunds(kAttempt));
    check(published && f.read("level", kPet).type == 99, "a late document of an older session goes nowhere: no pet in the newer world");
}

void test_noted_requests() {
    Fixture f;
    const KilnOwner m = f.core.make("mod:kennel");
    f.b.actions().noted(m, kiln::gate::schema::kPetStateActSummon, Fixture::key(kPet), 3, R"({"request":{}})", "", "Pets.Summon");
    size_t len = 0;
    f.store->records_json(nullptr, 0, &len);
    std::string rec(len + 1, '\0');
    f.store->records_json(rec.data(), rec.size(), &len);
    rec.resize(len);
    check(has(rec, R"("action":"petState.summon","who":"kennel","calls":1,"noted":1)"), "a Kiln.Pets request is counted per mod (noted)");
    KilnGateWrite w = wr(f.field("summon"), Fixture::key(kPet), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
    uint64_t t = 0;
    f.g->write(m, &w, &t);
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "gate:unproven"), "a Gate call of summon: unproven");
}

}  // namespace

int main() {
    test_publish_and_read();
    test_held_refunds();
    test_restart_restores();
    test_list_bound();
    test_new_world_starts_fresh();
    test_noted_requests();
    return finish("pet_state_test");
}
