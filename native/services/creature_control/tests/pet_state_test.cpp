// SPDX-License-Identifier: MIT
// Host test of the petState binder (../pet_state.h) under the real Gate core and G10's action store: reads of what Kiln.Pets
// and Kiln.Taming publish, the held taming refunds (a LIST field the binder keeps: list ops, the journal's list rows, the
// record G1b's save stages, the value handed back at a restart's load, a removed mod's revert), refusals, the key forms and
// Kiln.Pets' requests counted as noted actions, and (since 1.0) the five as Gate requests: checked at the turn, PENDING
// until Kiln.Pets takes and answers each once (take, answer), dropped when the world ends, the owner is revoked or nobody
// takes them. Run by test-pet-state.sh (ASan/UBSan). PETSTATE_RED=1: no binder.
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

// the Gate's internal table as kiln.pets gets it (owner_info, complete: what serve() uses)
kiln::gate::Gate* g_gate = nullptr;
KilnGateInternalApi internal_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.owner_info = [](KilnOwner o, KilnGateOwnerInfo* out) { return g_gate->owner_info(o, out); };
    t.complete = [](uint64_t tk, const KilnGateResult* r) { return g_gate->complete(tk, r); };
    return t;
}
uint64_t g_epoch = 7;  // the server world's session (0: none)
uint64_t epoch_now() { return g_epoch; }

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
        // as gate_actions_service.cpp: the Gate's one decision on a ticket settles its record and receipt
        env.watch_action = [](void* u, uint64_t t) { return static_cast<Fixture*>(u)->g->watch_action(t); };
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
    // since 1.0: petState's actions as Gate requests, served (the schema itself says they are proven)
    KilnGateInternalApi table{};
    void serve() {
        g_gate = g.get();
        g_epoch = 7;
        table = internal_table();
        b.serve(&table, &epoch_now);
    }
    uint64_t ask(KilnOwner o, const char* action, KilnGateKey k, const std::string& args) {
        KilnGateWrite w = wr(field(action), k, KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.json = ks(args);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    // Kiln.Pets' take at its tick: the JSON array ("" when nothing waits)
    std::string take(size_t cap = 1 << 16, KilnResult* rc = nullptr, size_t* need = nullptr) {
        std::string buf(cap, '\0');
        size_t len = 0;
        const KilnResult r = b.take(g_epoch, cap ? buf.data() : nullptr, cap, &len);
        if (rc) *rc = r;
        if (need) *need = len;
        buf.resize(r == KILN_OK ? len : 0);
        return buf;
    }
    void pre(int n = 1) {
        for (int i = 0; i < n; ++i) b.pre(g_epoch, ++step);
    }
    std::string records() {
        size_t len = 0;
        store->records_json(nullptr, 0, &len);
        std::string rec(len + 1, '\0');
        store->records_json(rec.data(), rec.size(), &len);
        rec.resize(len);
        return rec;
    }
    std::string receipt(uint64_t ticket) {  // "" : none (not answered, or the Gate took no answer)
        char buf[4096];
        size_t len = 0;
        return store->receipt_json(ticket, buf, sizeof buf, &len) == KILN_OK ? std::string(buf, len) : std::string();
    }
    KilnContentValue read(const char* f, const char* guid) {
        KilnContentValue v{};
        const KilnGateKey k = key(guid);
        if (g->read(svc, field(f), &k, &v) != KILN_OK) v.type = 99;
        return v;
    }
};

const std::string kList = R"([{"item":"game:food_t2_dog_bait","taken":2,"owner":"0110000100abcdef.1f3e","definition":"tamer:hound","secondsLeft":3550}])";

// a list's elements as a sorted bag (each element's JSON text): a put-back refund goes at the end, the list's order means nothing
std::vector<std::string> bag(const std::string& list) {
    std::vector<std::string> out;
    const nlohmann::json j = nlohmann::json::parse(list, nullptr, false);
    if (!j.is_array()) return {"<not a list: " + list + ">"};
    for (const auto& e : j) out.push_back(e.dump());
    std::sort(out.begin(), out.end());
    return out;
}
// a mod's new owner introduced to the Gate (Kiln.Host's owner_info when it makes it)
void introduce(Fixture& f, KilnOwner o) {
    KilnGateOwnerInfo info{};
    info.size = sizeof info;
    f.g->owner_info(o, &info);
}
void turns(Fixture& f, int n) {
    for (int i = 0; i < n; ++i) f.turn();
}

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
    {
        char jbuf[64] = {};
        size_t jlen = 0;
        const KilnResult jrc = f.g->read_json(f.core.make("mod:reader"), ks(std::string("petState[pet:") + kPet + "].order"),
                                              jbuf, sizeof jbuf, &jlen);
        check(jrc == KILN_OK && std::string(jbuf, jlen) == "\"stay\"",
              "petState.order read_json returns quoted schema name (got rc=" + std::to_string(jrc) + " " + std::string(jbuf, jlen) + ")");
    }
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

// ---- the held refunds by mod, each mod's own ops (REVIEW-3 of the player Gate, "Other lanes") ----
// They were kept per KilnOwner: the list before an owner's first op. A hot reload gives the mod a new owner and the Gate's list
// row goes to it (gate.md, reload grace), so the mod's later real removal found nothing of the new owner's and the old
// instance's list stayed, or, when the new instance wrote too, came back to the list before the new instance's first op. And a
// revert put back the whole list before that owner's first op, so other mods' later changes went with it.

const std::string kA = R"({"item":"0x0000a001","taken":1})", kB = R"({"item":"0x0000b002","taken":2})",
                  kC = R"({"item":"0x0000c003","taken":3})";
std::string set_of(std::initializer_list<std::string> e) {
    std::string s = R"({"set":[)";
    for (const std::string& x : e) s += (s.back() == '[' ? "" : ",") + x;
    return s + "]}";
}
std::string list_of(std::initializer_list<std::string> e) {
    std::string s = "[";
    for (const std::string& x : e) s += (s.size() == 1 ? "" : ",") + x;
    return s + "]";
}

void test_reload_then_removal() {
    Fixture f;
    f.serve();  // the binder asks the Gate which mod an owner is (owner_info)
    const KilnOwner o1 = f.core.make("mod:tamer");
    const uint64_t t = f.list(o1, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_REVERT);
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && bag(f.refunds(kAttempt)) == bag(list_of({kA})), "the mod's list is written");
    // a hot reload: the old instance goes, the new one appears and writes nothing
    f.g->mod_reload(ks("tamer"), KILN_GATE_RELOAD_BEGIN);
    f.core.revoke(o1);
    f.turn();
    const KilnOwner o2 = f.core.make("mod:tamer");
    introduce(f, o2);
    f.g->mod_reload(ks("tamer"), KILN_GATE_RELOAD_END);
    turns(f, 4);
    check(bag(f.refunds(kAttempt)) == bag(list_of({kA})), "the reload keeps the list (the Gate's row goes to the new owner)");
    // the mod's real removal
    f.core.revoke(o2);
    turns(f, 4);
    check(f.refunds(kAttempt) == "[]", "after a hot reload the mod's real removal reverts what the old instance changed: " + f.refunds(kAttempt));
    check(!has(report(*f.g), "changed nothing"), "the removal is reported reverted, not kept");
}

void test_reload_new_instance_writes() {
    Fixture f;
    f.serve();
    const KilnOwner o1 = f.core.make("mod:tamer");
    f.list(o1, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_REVERT);
    f.turn();
    f.g->mod_reload(ks("tamer"), KILN_GATE_RELOAD_BEGIN);
    f.core.revoke(o1);
    f.turn();
    const KilnOwner o2 = f.core.make("mod:tamer");
    introduce(f, o2);
    const uint64_t t = f.list(o2, kAttempt, set_of({kA, kB}), KILN_GATE_REMOVAL_REVERT);  // the new instance writes in the reload
    f.turn();
    f.g->mod_reload(ks("tamer"), KILN_GATE_RELOAD_END);
    turns(f, 4);
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && bag(f.refunds(kAttempt)) == bag(list_of({kA, kB})),
          "the new instance's list is written");
    f.core.revoke(o2);
    turns(f, 4);
    check(f.refunds(kAttempt) == "[]",
          "the real removal puts back the list before the mod's first op (the old instance's), not before the new instance's: " +
              f.refunds(kAttempt));
}

void test_two_mods_revert() {
    {
        // alpha gives a, beta gives b later: alpha's removal takes a and leaves b; beta's then takes b
        Fixture f;
        f.serve();
        const KilnOwner a = f.core.make("mod:alpha"), b = f.core.make("mod:beta");
        f.list(a, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.list(b, kAttempt, set_of({kA, kB}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.core.revoke(a);
        turns(f, 4);
        check(bag(f.refunds(kAttempt)) == bag(list_of({kB})),
              "one mod's removal takes back its own ops only: another mod's later change stays (" + f.refunds(kAttempt) + ")");
        f.core.revoke(b);
        turns(f, 4);
        check(f.refunds(kAttempt) == "[]", "...and the other's removal then takes back its own: " + f.refunds(kAttempt));
    }
    {
        // the other order: beta goes first, alpha's a stays; then alpha's removal takes it
        Fixture f;
        f.serve();
        const KilnOwner a = f.core.make("mod:alpha"), b = f.core.make("mod:beta");
        f.list(a, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.list(b, kAttempt, set_of({kA, kB}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.core.revoke(b);
        turns(f, 4);
        check(bag(f.refunds(kAttempt)) == bag(list_of({kA})), "the later mod's removal leaves the earlier one's list: " + f.refunds(kAttempt));
        f.core.revoke(a);
        turns(f, 4);
        check(f.refunds(kAttempt) == "[]", "...and its removal then reverts to the list before both: " + f.refunds(kAttempt));
    }
    {
        // beta takes out what alpha gave: alpha's removal leaves it out, and beta's removal does not give back alpha's element
        Fixture f;
        f.serve();
        const KilnOwner a = f.core.make("mod:alpha"), b = f.core.make("mod:beta");
        f.list(a, kAttempt, set_of({kA, kC}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.list(b, kAttempt, set_of({kC}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.core.revoke(a);
        turns(f, 4);
        check(f.refunds(kAttempt) == "[]", "alpha's removal takes c; a stays out (beta took it): " + f.refunds(kAttempt));
        f.core.revoke(b);
        turns(f, 4);
        check(f.refunds(kAttempt) == "[]", "beta's removal gives back nothing of a removed mod's: " + f.refunds(kAttempt));
    }
    {
        // beta takes out an element that was there before any mod: its removal puts that one back, alpha's later one stays
        Fixture f;
        f.serve();
        const KilnOwner a = f.core.make("mod:alpha"), b = f.core.make("mod:beta"), base = f.core.make("mod:first");
        f.list(base, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_KEEP);  // kept at its removal: plain data from then on
        f.turn();
        f.core.revoke(base);
        turns(f, 4);
        f.list(b, kAttempt, R"({"clear":true})", KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.list(a, kAttempt, set_of({kC}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.core.revoke(b);
        turns(f, 4);
        check(bag(f.refunds(kAttempt)) == bag(list_of({kA, kC})), "beta's removal puts back what it took, alpha's c stays: " + f.refunds(kAttempt));
    }
}

// A saved taming.heldRefunds as a 0.1.0 world's gate/ bundle has it (the record by field name and ids.lock id 9, the whole
// list, Kiln.Taming's element shape): it loads as before, and the loaded mod's ops of the new session revert to it
void test_saved_010_list_loads() {
    const std::string saved010 =
        R"([{"item":"0x1a2b3c4d","taken":2,"requested":2,"kind":"StackTake","request":"11111111-2222-4333-8444-555555555555",)"
        R"("attempt":"c0ffee00-1111-4222-8333-444455556666","steamId":76561198000000001,"character":"99999999-8888-4777-8666-555555555555",)"
        R"("definition":"tamer:hound","secondsLeft":3550.5}])";
    Fixture f;
    f.serve();
    f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
    const KilnOwner o = f.core.make("mod:tamer");
    introduce(f, o);
    kiln::gate::Record r;
    r.world_kind = KILN_WORLD_SERVER;
    r.field = f.field("taming.heldRefunds");
    r.key = Fixture::key(kAttempt);
    r.registry = "petState", r.field_name = "taming.heldRefunds", r.lock_id = 9;
    r.mod = "tamer", r.label = "tamer";
    r.removal = KILN_GATE_REMOVAL_REVERT;
    r.base_json = "[]", r.last_json = saved010;
    r.since = 1;
    std::string why;
    check(f.g->restore(r, &why) == KILN_OK, "a 0.1.0 record of the held refunds is restored (" + why + ")");
    f.turn();
    check(f.refunds(kAttempt) == nlohmann::json::parse(saved010).dump(), "the saved 0.1.0 list loads as it was: " + f.refunds(kAttempt));
    // the loaded mod's op of this session, then its real removal: what it changed in this session goes, the loaded list stays
    const nlohmann::json loaded = nlohmann::json::parse(saved010);
    const uint64_t t = f.list(o, kAttempt, set_of({loaded[0].dump(), kB}), KILN_GATE_REMOVAL_REVERT);
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && bag(f.refunds(kAttempt)).size() == 2, "the loaded mod adds one");
    f.core.revoke(o);
    turns(f, 4);
    check(f.refunds(kAttempt) == loaded.dump(), "its removal takes back this session's op, the loaded list stays: " + f.refunds(kAttempt));
}

// ---- review 1 of the held refunds by mod ----

// Two reloads of one mod, a second mod and a Keep mod on one list: each Revert removal takes back its own mod's ops only
// (both instances' after two reloads), and the kept mod's element stays
void test_two_reloads_and_keep() {
    const std::string kD = R"({"item":"0x0000d004","taken":4})";
    Fixture f;
    f.serve();
    KilnOwner a = f.core.make("mod:alpha");
    const KilnOwner b = f.core.make("mod:beta"), k = f.core.make("mod:keeper");
    f.list(a, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_REVERT);
    f.turn();
    f.list(b, kAttempt, set_of({kA, kB}), KILN_GATE_REMOVAL_REVERT);
    f.turn();
    f.list(k, kAttempt, set_of({kA, kB, kD}), KILN_GATE_REMOVAL_KEEP);
    f.turn();
    for (int i = 0; i < 2; ++i) {  // alpha hot-reloaded twice; the second new instance writes in its reload
        f.g->mod_reload(ks("alpha"), KILN_GATE_RELOAD_BEGIN);
        f.core.revoke(a);
        f.turn();
        a = f.core.make("mod:alpha");
        introduce(f, a);
        if (i == 1) f.list(a, kAttempt, set_of({kA, kB, kD, kC}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.g->mod_reload(ks("alpha"), KILN_GATE_RELOAD_END);
        turns(f, 4);
    }
    check(bag(f.refunds(kAttempt)) == bag(list_of({kA, kB, kC, kD})), "two reloads keep the list: " + f.refunds(kAttempt));
    f.core.revoke(k);
    turns(f, 4);
    check(bag(f.refunds(kAttempt)) == bag(list_of({kA, kB, kC, kD})), "the Keep mod's removal changes nothing: " + f.refunds(kAttempt));
    f.core.revoke(b);
    turns(f, 4);
    check(bag(f.refunds(kAttempt)) == bag(list_of({kA, kC, kD})), "beta's removal takes its b only: " + f.refunds(kAttempt));
    f.core.revoke(a);
    turns(f, 4);
    check(bag(f.refunds(kAttempt)) == bag(list_of({kD})),
          "alpha's real removal after two reloads takes a and c (both instances'), the kept d stays: " + f.refunds(kAttempt));
}

// A mod whose list has an element again that another mod took asks for it to be there, not for one more: the other mod's
// removal puts back what it took, and the list then holds it once (each element is one paid receipt: two would be refunded
// twice). Delta counts made it two.
void test_put_back_no_second_copy() {
    for (int order = 0; order < 2; ++order) {
        Fixture f;
        f.serve();
        const KilnOwner first = f.core.make("mod:first"), a = f.core.make("mod:alpha"), b = f.core.make("mod:beta");
        f.list(first, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_KEEP);  // there before alpha and beta: kept at its removal
        f.turn();
        f.core.revoke(first);
        turns(f, 4);
        f.list(b, kAttempt, R"({"clear":true})", KILN_GATE_REMOVAL_REVERT);  // beta takes a
        f.turn();
        f.list(a, kAttempt, set_of({kA}), KILN_GATE_REMOVAL_REVERT);  // alpha's list has a again
        f.turn();
        f.core.revoke(order == 0 ? b : a);
        turns(f, 4);
        if (order == 0)
            check(bag(f.refunds(kAttempt)) == bag(list_of({kA})),
                  "beta's removal puts a back, alpha's list has it too: the list holds it once, not twice: " + f.refunds(kAttempt));
        else
            check(f.refunds(kAttempt) == "[]", "alpha's removal takes its a back out, beta's take stays: " + f.refunds(kAttempt));
        f.core.revoke(order == 0 ? a : b);
        turns(f, 4);
        check(bag(f.refunds(kAttempt)) == bag(list_of({kA})), "both removed: the list before their ops: " + f.refunds(kAttempt));
    }
}

// The Gate reads (and saves) a list of 65,535 bytes at most (bread_json, read_json: 64 KiB with its NUL). The binder took a
// list of exactly 65,536 bytes, at a write and at a removal's put-back: APPLIED, but the Gate could neither read nor save it.
std::string gate_list(Fixture& f, const char* guid, KilnResult* rc) {
    std::string buf(1 << 17, '\0');
    size_t len = 0;
    *rc = f.g->read_json(f.svc, ks(std::string("petState[pet:") + guid + "].taming.heldRefunds"), buf.data(), buf.size(), &len);
    buf.resize(*rc == KILN_OK ? len : 0);
    return buf;
}
std::string padded(const char* name, size_t n) { return std::string(R"({")") + name + R"(":")" + std::string(n, 'x') + R"("})"; }

void test_list_bounds() {
    for (const size_t total : {size_t{65535}, size_t{65536}}) {
        // a removal's put-back of `total` bytes: [x, e] = 19 + 32000 + the rest
        Fixture f;
        f.serve();
        const KilnOwner first = f.core.make("mod:first"), a = f.core.make("mod:alpha"), b = f.core.make("mod:beta");
        const std::string e = padded("p", 32000), x = padded("q", total - 19 - 32000);
        f.list(first, kAttempt, set_of({e}), KILN_GATE_REMOVAL_KEEP);
        f.turn();
        f.core.revoke(first);
        turns(f, 4);
        f.list(b, kAttempt, R"({"clear":true})", KILN_GATE_REMOVAL_REVERT);  // beta takes e
        f.turn();
        f.list(a, kAttempt, set_of({x}), KILN_GATE_REMOVAL_REVERT);
        f.turn();
        f.core.revoke(b);  // its removal puts e back beside x
        turns(f, 4);
        KilnResult rc = KILN_OK;
        const std::string now = gate_list(f, kAttempt, &rc);
        if (total == 65535)
            check(rc == KILN_OK && now.size() == 65535 && bag(now) == bag(list_of({x, e})), "a put-back of 65,535 bytes: e is back, and the Gate reads it");
        else
            check(rc == KILN_OK && bag(now) == bag(list_of({x})) && has(report(*f.g), "gate:range"),
                  "a put-back of 64 KiB is refused (kept: gate:range) and the list stays one the Gate reads (rc " + std::to_string(rc) + ")");
    }
    // a write whose list, as the binder keeps it (1e9 written out as 1000000000.0), is exactly 64 KiB, its list ops under 64 KiB
    Fixture f;
    f.serve();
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
// list it reads there as that world's own holds) and pets, and the second world's Gate row saved the first world's list as
// the list before Kiln.Taming's first op. The rows start anew with each server world, as the Gate's own cells do.
void new_world(Fixture& f, uint64_t session) {
    f.g->world_stopping(KILN_WORLD_SERVER);
    g_epoch = 0;  // the main menu: no server world
    f.g->world_started(KILN_WORLD_SERVER, session);
    g_epoch = session;
}

void test_new_world_starts_fresh() {
    Fixture f;
    f.serve();  // server world session 7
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
    const size_t before_refusal = f.b.rows();
    // a key with no row yet, an element that is no object
    const uint64_t refused = f.list(tamer, "0badbeef-0000-4000-8000-000000000001", R"({"set":[5]})");
    f.turn();
    check(res(*f.g, refused).outcome == KILN_GATE_REFUSED && f.b.rows() == before_refusal,
          "a refused write leaves no row behind (rows " + std::to_string(f.b.rows()) + ", were " + std::to_string(before_refusal) + ")");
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
    check(res(*f.g, late).outcome == KILN_GATE_REFUSED && f.refunds(kAttempt) == nlohmann::json::parse(kList).dump(),
          "a late write of an older session is refused and the newer world keeps its list: " + f.refunds(kAttempt));
    check(published && f.read("level", kPet).type == 99, "a late document of an older session goes nowhere: no pet in the newer world");
}

// ---- 1.0, R2-4 F3: the list the session's load handed back, kept per row for Kiln.Taming (kiln.internal.pets.state) ----
// Kiln.Saves queues the load's restore from its native Pre, and Kiln.Taming writes its list later in the same step (a mod's
// Pre): the Gate's turn applies the restore, then the write, which replaces the whole list. The field never shows the saved
// list; the binder's copy of it does, for the whole session, and only for it.

// a saved held-refunds record of mod "tamer" (Keep, as Kiln.Taming writes) for a key
kiln::gate::Record held_record(Fixture& f, const char* guid, const std::string& list, const char* mod = "tamer") {
    kiln::gate::Record r;
    r.world_kind = KILN_WORLD_SERVER;
    r.field = f.field("taming.heldRefunds");
    r.key = Fixture::key(guid);
    r.registry = "petState", r.field_name = "taming.heldRefunds", r.lock_id = 9;
    r.mod = mod, r.label = mod;
    r.removal = KILN_GATE_REMOVAL_KEEP;
    r.base_json = "[]", r.last_json = list;
    r.since = 1;
    return r;
}
// the binder's saved copy for a key ("<none>": NOT_FOUND)
std::string saved_of(Fixture& f, const char* guid, KilnResult* rc = nullptr, size_t cap = 1 << 17, size_t* need = nullptr) {
    std::string buf(cap, '\0');
    size_t len = 0;
    const KilnResult r = f.b.saved_list(Fixture::key(guid).a, cap ? buf.data() : nullptr, cap, &len);
    if (rc) *rc = r;
    if (need) *need = len;
    return r == KILN_OK ? buf.substr(0, len) : r == KILN_ERR_NOT_FOUND ? "<none>" : "<rc " + std::to_string(r) + ">";
}
constexpr const char* kOther = "0badbeef-0000-4000-8000-000000000002";
constexpr const char* kEmpty = "0badbeef-0000-4000-8000-000000000003";

void test_saved_list_kept_per_row() {
    const std::string saved = list_of({kA, kB});
    {
        Fixture f;  // no session known (serve() not called: kiln.pets serves no world): none, ever
        f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
        std::string why;
        f.g->restore(held_record(f, kAttempt, saved), &why);
        f.turn();
        check(f.refunds(kAttempt) == nlohmann::json::parse(saved).dump() && saved_of(f, kAttempt) == "<none>",
              "without a server world session the binder keeps no saved copy to give: " + saved_of(f, kAttempt));
    }
    Fixture f;
    f.serve();  // server world session 7
    f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"},{"mod":"other","gate":1,"state":"loaded"}])"));
    const KilnOwner tamer = f.core.make("mod:tamer");
    introduce(f, tamer);
    check(saved_of(f, kAttempt) == "<none>", "before the load: none yet");
    // the load's restore and Kiln.Taming's write of the same step, in one turn: the restore first, then the write
    std::string why;
    check(f.g->restore(held_record(f, kAttempt, saved), &why) == KILN_OK, "the load queues the saved list (" + why + ")");
    const uint64_t t = f.list(tamer, kAttempt, set_of({kC}));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.refunds(kAttempt) == nlohmann::json::parse(list_of({kC})).dump(),
          "the write of the same turn replaced the whole list: the field never shows the saved one: " + f.refunds(kAttempt));
    check(saved_of(f, kAttempt) == nlohmann::json::parse(saved).dump(), "the binder kept the load's list for the row: " + saved_of(f, kAttempt));
    // kept whatever is written later, and only for its own row
    f.list(tamer, kAttempt, R"({"clear":true})");
    f.turn();
    check(f.refunds(kAttempt) == "[]" && saved_of(f, kAttempt) == nlohmann::json::parse(saved).dump(), "a later clear leaves the saved copy as it was");
    f.list(tamer, kOther, set_of({kA}));
    f.turn();
    check(saved_of(f, kOther) == "<none>", "another row Kiln.Taming wrote but no save handed back: none");
    // an empty saved list is a saved list: "[]"
    check(f.g->restore(held_record(f, kEmpty, "[]"), &why) == KILN_OK, "an empty saved list is queued too (" + why + ")");
    f.turn();
    check(saved_of(f, kEmpty) == "[]", "an empty saved list comes back as []: " + saved_of(f, kEmpty));
    // a later saved list of the same key in the session (another mod's record of it) replaces the copy
    check(f.g->restore(held_record(f, kAttempt, list_of({kB}), "other"), &why) == KILN_OK, "another record of the key (" + why + ")");
    f.turn();
    check(saved_of(f, kAttempt) == nlohmann::json::parse(list_of({kB})).dump(), "a later saved list of the key replaces the copy: " + saved_of(f, kAttempt));
    // the buffer: too small answers the length, writes nothing
    KilnResult rc = KILN_OK;
    size_t need = 0;
    const std::string want = nlohmann::json::parse(list_of({kB})).dump();
    saved_of(f, kAttempt, &rc, want.size(), &need);
    check(rc == KILN_ERR_BUFFER_TOO_SMALL && need == want.size(), "a buffer without room for the NUL: BUFFER_TOO_SMALL with the length");
    saved_of(f, kAttempt, &rc, 0, &need);
    check(rc == KILN_ERR_BUFFER_TOO_SMALL && need == want.size(), "no buffer: the length");
    // a published "gone" of the key never drops a row that holds a saved copy (the held refunds outlive their attempt): this
    // row has no list and no mod's ops, only the copy
    check(f.b.publish(std::string(R"({"gone":[")") + kEmpty + R"("]})", &why) && saved_of(f, kEmpty) == "[]",
          "a row whose saved copy came stays when its record is gone: " + saved_of(f, kEmpty));
}

void test_saved_list_sessions() {
    const std::string saved = list_of({kA});
    Fixture f;
    f.serve();  // session 7
    f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
    std::string why;
    f.g->restore(held_record(f, kAttempt, saved), &why);
    f.turn();
    const std::string want = nlohmann::json::parse(saved).dump();
    check(saved_of(f, kAttempt) == want, "session 7's load: its saved copy");
    // the world is being destroyed: no session for a moment. Nothing is cleared, and there is no session to answer for
    g_epoch = 0;
    check(saved_of(f, kAttempt) == "<none>", "session 0 answers none");
    g_epoch = 7;
    check(saved_of(f, kAttempt) == want, "session 0 cleared nothing: session 7's copy is still there");
    // a host's next world: its rows start anew, the copy with them
    new_world(f, 8);
    check(saved_of(f, kAttempt) == "<none>", "a new session starts without the old world's saved copy: " + saved_of(f, kAttempt));
    f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
    f.g->restore(held_record(f, kAttempt, list_of({kB})), &why);
    f.turn();
    const std::string want8 = nlohmann::json::parse(list_of({kB})).dump();
    check(saved_of(f, kAttempt) == want8, "session 8's own load: its copy");
    // a call that read the session before the newer one began comes late: it clears nothing, and answers none
    g_epoch = 7;
    check(saved_of(f, kAttempt) == "<none>", "a late call of an older session answers none");
    g_epoch = 8;
    check(saved_of(f, kAttempt) == want8, "an older session cleared nothing: " + saved_of(f, kAttempt));
}

void test_saved_list_bound() {
    Fixture f;
    f.serve();
    f.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
    auto list = [](size_t n) { return std::string(R"([{"n":1,"p":")") + std::string(n, 'x') + R"("}])"; };
    const size_t base = list(0).size();
    const std::string at = list(65536 - base), under = list(65535 - base);
    check(nlohmann::json::parse(at).dump().size() == 65536 && nlohmann::json::parse(under).dump().size() == 65535, "the test's lists: 64 KiB, one byte less");
    std::string why;
    f.g->restore(held_record(f, kAttempt, at), &why);
    f.turn();
    check(saved_of(f, kAttempt) == "<none>" && f.refunds(kAttempt) == "[]",
          "a saved list of 64 KiB is refused at the load, as every list (gate:range): no copy, the field unchanged");
    f.g->restore(held_record(f, kAttempt, under), &why);
    f.turn();
    KilnResult rc = KILN_OK;
    const std::string got = saved_of(f, kAttempt, &rc);
    check(rc == KILN_OK && got.size() == 65535 && got == nlohmann::json::parse(under).dump(), "one byte less is kept and read back whole");
}

// ---- review 2: past the books of what mods' removals take back ----

std::vector<std::string> g_logged;
void log_line(const char* line) { g_logged.emplace_back(line); }

// Another mod that keeps rewriting Kiln.Taming's list with Revert filled the books of what removals take back (65,536
// elements, memory): Kiln.Taming's next write was refused, so its newest hold went unsaved. Past the books a write now goes
// to the list, with one kiln.log line per mod and list; what it changed past them stays at its mod's removal, and what was
// kept before is still put back.
void test_held_books_full() {
    Fixture f;
    f.serve();
    g_logged.clear();
    f.b.log_to(&log_line);
    const KilnOwner tamer = f.core.make("mod:tamer"), churn = f.core.make("mod:churn");
    const std::string t = kA, u = kB, v = kC, d = R"({"item":"0x0000d004","taken":4})";
    f.list(tamer, kAttempt, set_of({t}));  // Kiln.Taming's hold (Keep)
    f.turn();
    // churn writes elements of its own over the list, Kiln.Taming writes its own back: each of churn's is kept (churn gave
    // it, Kiln.Taming took it), with t, until the books hold 65,536
    size_t books = 1, n = 0;
    bool written = true;
    while (books < 65536) {
        std::string ops = R"({"set":[)";
        size_t in = 0;
        for (; books + in < 65536 && ops.size() < 60000; ++in) ops += (in ? "," : "") + std::string(R"({"c":)") + std::to_string(n++) + "}";
        ops += "]}";
        const uint64_t c = f.list(churn, kAttempt, ops, KILN_GATE_REMOVAL_REVERT);
        f.turn();
        const uint64_t k = f.list(tamer, kAttempt, set_of({t}));
        f.turn();
        written = written && res(*f.g, c).outcome == KILN_GATE_APPLIED && res(*f.g, k).outcome == KILN_GATE_APPLIED;
        books += in;
    }
    check(written && f.refunds(kAttempt) == list_of({t}) && g_logged.empty(), "up to the books' 65,536 every write goes, nothing is logged");
    // Kiln.Taming's newest hold: an element more than the books hold
    const uint64_t w = f.list(tamer, kAttempt, set_of({t, u}));
    f.turn();
    const KilnGateResult r = res(*f.g, w);
    check(r.outcome == KILN_GATE_APPLIED && bag(f.refunds(kAttempt)) == bag(list_of({t, u})),
          "past the books Kiln.Taming's newest hold is written: " + std::string(r.reason));
    const std::string key = "petState[pet:" + std::to_string(Fixture::key(kAttempt).a) + "].taming.heldRefunds";
    check(g_logged.size() == 1 && has(g_logged[0], "tamer") && has(g_logged[0], key), "one kiln.log line names the mod and the list: " +
                                                                                           (g_logged.empty() ? std::string("none") : g_logged[0]));
    // churn past the books too: it takes t (kept before) and gives v, then d; one line for churn, once
    f.list(churn, kAttempt, set_of({u, v}), KILN_GATE_REMOVAL_REVERT);
    f.turn();
    f.list(churn, kAttempt, set_of({u, v, d}), KILN_GATE_REMOVAL_REVERT);
    f.turn();
    check(g_logged.size() == 2 && has(g_logged[1], "churn") && has(g_logged[1], key), "one line for churn, once");
    f.core.revoke(churn);
    turns(f, 4);
    check(bag(f.refunds(kAttempt)) == bag(list_of({t, u, v, d})),
          "churn's removal puts t back (kept before the books were full); what it gave past them stays: " + f.refunds(kAttempt));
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
    check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "gate:unavailable"),
          "a Gate call of summon while Kiln.Pets serves nothing: unavailable");
}

// ---- since 1.0: petState's five actions as Gate requests ----

const std::string kReq = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";

// pending at the turn, taken once by Kiln.Pets (its JSON: ticket, action, asking owner, the full pet id, the checked request),
// answered once: the Gate's result and one call in the action records (never also noted)
void test_gate_request_applied() {
    Fixture f;
    f.serve();
    check(f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"(","summoned":false}]})", nullptr), "a pet is published");
    const KilnOwner m = f.core.make("mod:kennel");
    check(f.take().empty(), "nothing waits: an empty take (Kiln.Pets is the taker from now on)");
    const uint64_t t = f.ask(m, "summon", Fixture::key(kPet), R"({"request":{"requestId":")" + kReq + R"(","expectedStateRevision":3}})");
    check(t != 0, "a summon is asked through the Gate");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "at its turn the summon is PENDING (Kiln.Pets runs it)");
    check(f.b.waiting() == 1 && f.b.taken() == 0, "one request waits for Kiln.Pets");
    const std::string got = f.take();
    const nlohmann::json j = nlohmann::json::parse(got, nullptr, false);
    check(j.is_array() && j.size() == 1, "Kiln.Pets takes it: " + got);
    if (j.is_array() && j.size() == 1) {
        const nlohmann::json& e = j[0];
        check(e["ticket"] == std::to_string(t) && e["action"] == "summon" && e["owner"] == std::to_string(m), "its ticket, action and asking mod");
        check(!e.contains("client"), "a direct Gate call runs without a client ticket");
        check(e["pet"] == kPet, "the pet's full id (the key named it alone)");
        check(e["request"]["requestId"] == kReq && e["request"]["expectedStateRevision"] == "3", "the checked request: " + e["request"].dump());
    }
    check(f.take().empty() && f.b.waiting() == 0 && f.b.taken() == 1, "handed out once");
    check(f.b.answer(t, KILN_GATE_APPLIED, R"({"requestId":")" + kReq + R"(","result":"Ok","stateRevision":4})", "") == KILN_OK, "Kiln.Pets answers it");
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_APPLIED, "the Gate's result: applied (" + std::string(r.reason) + ")");
    check(f.b.answer(t, KILN_GATE_APPLIED, "", "") == KILN_ERR_NOT_FOUND && f.b.taken() == 0, "answered once: a second answer is NOT_FOUND");
    const std::string rec = f.records();
    check(has(rec, R"("action":"petState.summon","who":"kennel","calls":1,"noted":0,"refused":0,"pending":0)"), "one Gate call, settled, never noted: " + rec);
    check(has(rec, R"("outcome":"applied")") && has(rec, R"("stateRevision":4)"), "its completion record carries the receipt");

    KilnGateWrite w = wr(f.field("summon"), Fixture::key(kPet), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks("{}");
    uint64_t client = 0;
    check(f.g->apply_request(m, w, "client:7 via kennel", &client) == KILN_OK && client, "accepted client action");
    f.turn();
    const auto batch = nlohmann::json::parse(f.take(), nullptr, false);
    check(batch.is_array() && batch.size() == 1 && batch[0].value("client", false) && batch[0]["ticket"] == std::to_string(client),
          "the take identifies an accepted client action by the server ticket");
    check(f.b.answer(client, KILN_GATE_APPLIED, "{}", "") == KILN_OK, "client action settles");
}

// Kiln.Pets refuses (its request's own reason) or drops (the world ended under it): the Gate's result says so
void test_gate_request_refused_and_dropped() {
    Fixture f;
    f.serve();
    f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"("}]})", nullptr);
    const KilnOwner m = f.core.make("mod:kennel");
    f.take();
    const uint64_t a = f.ask(m, "dismiss", Fixture::key(kPet), "{}");
    const uint64_t b = f.ask(m, "release", Fixture::key(kPet), "{}");
    f.turn();
    check(f.b.waiting() == 2, "two requests wait");
    const nlohmann::json j = nlohmann::json::parse(f.take(), nullptr, false);
    check(j.is_array() && j.size() == 2 && j[0]["ticket"] == std::to_string(a) && j[1]["ticket"] == std::to_string(b), "taken oldest first");
    check(j.is_array() && j.size() == 2 && j[0]["request"].empty(), "no request members: none sent (Kiln.Pets makes a request id)");
    check(f.b.answer(a, KILN_GATE_REFUSED, "", "gate:refused: NotOwner: the pet is another character's") == KILN_OK, "a refusal");
    check(res(*f.g, a).outcome == KILN_GATE_REFUSED && has(res(*f.g, a).reason, "NotOwner"), "refused with Kiln.Pets' reason");
    check(f.b.answer(b, 99, "", "") == KILN_ERR_INVALID_ARGUMENT && f.b.taken() == 1, "no such outcome: refused, the call stays taken");
    check(f.b.answer(b, KILN_GATE_DROPPED, "[1]", "") == KILN_ERR_INVALID_ARGUMENT, "a receipt is a JSON object");
    check(f.b.answer(b, KILN_GATE_DROPPED, "", "") == KILN_OK && res(*f.g, b).outcome == KILN_GATE_DROPPED && has(res(*f.g, b).reason, "gate:stale_key"),
          "dropped (the world moved on)");
    check(f.b.answer(12345, KILN_GATE_APPLIED, "", "") == KILN_ERR_NOT_FOUND, "a ticket never handed out: NOT_FOUND");
}

// The Gate's one decision on a ticket is its record's and receipt's too, whenever Kiln.Pets answers: after the world it was
// asked in ended (a revive whose cost settled late: dropped, with the cost), or after the Gate gave the call up (uncertain:
// the late answer is not taken, and no receipt says otherwise)
void test_gate_request_late_answers() {
    Fixture f;
    f.serve();
    f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"(","downed":true}]})", nullptr);
    const KilnOwner m = f.core.make("mod:kennel");
    f.take();
    const uint64_t ended = f.ask(m, "revive", Fixture::key(kPet), "{}");
    f.turn();
    check(has(f.take(), std::to_string(ended)), "the revive is handed out");
    check(f.receipt(ended).empty() && has(f.records(), R"("pending":1)"), "no receipt before its answer: " + f.records());
    f.g->world_stopping(KILN_WORLD_SERVER);
    g_epoch = 8;
    f.g->world_started(KILN_WORLD_SERVER, 8);
    f.pre();
    check(f.b.taken() == 1 && res(*f.g, ended).outcome == KILN_GATE_PENDING, "handed out: its answer is Kiln.Pets', not the new world's Pre");
    const std::string paid = R"({"result":"WorldEnded","costs":[{"item":77,"requested":3,"taken":3,"state":"committed"}]})";
    check(f.b.answer(ended, KILN_GATE_DROPPED, paid, "gate:stale_key: WorldEnded: the server world ended after its cost was taken") == KILN_OK,
          "answered in the next world");
    check(res(*f.g, ended).outcome == KILN_GATE_DROPPED && f.receipt(ended) == paid, "dropped, and the receipt holds the cost: " + f.receipt(ended));
    check(has(f.records(), R"("action":"petState.revive","who":"kennel","calls":1,"noted":0,"refused":1,"pending":0)"), "one call, settled: " + f.records());

    // petState's rows are the new world's now: Kiln.Pets publishes the pet again once its owner's records are read there
    f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"("}]})", nullptr);
    const uint64_t lost = f.ask(m, "dismiss", Fixture::key(kPet), "{}");
    f.turn();
    check(has(f.take(), std::to_string(lost)), "a dismiss is handed out");
    f.core.clock += 601ull * 1000 * 1000;  // the Gate keeps a pending call 10 minutes
    f.turn();
    f.turn();
    check(res(*f.g, lost).outcome == KILN_GATE_UNCERTAIN, "never answered: uncertain");
    check(f.b.answer(lost, KILN_GATE_APPLIED, R"({"result":"Ok"})", "") == KILN_ERR_NOT_FOUND, "a later answer is not taken");
    check(f.receipt(lost).empty() && f.b.taken() == 0, "and leaves no receipt");
    check(has(f.records(), R"("action":"petState.dismiss","who":"kennel","calls":1,"noted":0,"refused":0,"pending":0)") &&
              has(f.records(), R"("outcome":"uncertain")"), "its record says the same: " + f.records());
}

// what is refused at the turn, before anything waits: the request's members, the key's record, the pet the request names
void test_gate_request_checks() {
    Fixture f;
    f.serve();
    // a second id folding to kPet's key (pet ids and tame attempts share the key space): the key alone is ambiguous
    uint64_t lo = 0, hi = 0;
    kcc::petstate::guid_words(kPet, &lo, &hi);
    const uint64_t hi2 = hi + 1, lo2 = lo ^ (hi * 0x9E3779B97F4A7C15ull) ^ (hi2 * 0x9E3779B97F4A7C15ull);
    const std::string twin = kcc::petstate::guid_text(lo2, hi2);
    check(kcc::petstate::fold(lo2, hi2) == kcc::petstate::fold(lo, hi) && twin != kPet, "two ids fold to one key");
    check(kcc::petstate::guid_text(lo, hi) == kPet, "guid_text is guid_words' inverse");
    f.b.publish(std::string(R"({"attempts":[{"id":")") + kAttempt + R"(","progress":1,"steps":3}]})", nullptr);
    const KilnOwner m = f.core.make("mod:kennel");
    // a taming mod's held-refund record (Kiln.Taming's RecordOf: a GUID key of its own, no pet, no attempt)
    constexpr const char* kHold = "5eed0000-aaaa-4bbb-8ccc-dddddddddddd";
    check(f.list(m, kHold, R"({"set":[{"item":"game:food_t2_dog_bait","taken":1}]})") != 0, "a held refund is written");
    f.turn();
    check(f.refunds(kHold) != "[]", "the held-refund record exists");
    f.take();
    struct Case {
        const char* action;
        KilnGateKey key;
        std::string args, token, what;
    };
    const KilnGateKey pet = Fixture::key(kPet);
    const std::vector<Case> cases = {
        {"summon", pet, "{}", "gate:no_key", "a pet nobody published"},
        {"summon", Fixture::key(kAttempt), "{}", "tame attempt", "a tame attempt's key"},
        {"summon", Fixture::key(kHold), "{}", "gate:no_key", "a held-refund record's key"},
        {"summon", pet, R"({"request":5})", "gate:range", "a request that is no object"},
        {"summon", pet, R"({"request":{"colour":"red"}})", "gate:range", "an unknown member"},
        {"summon", pet, R"({"request":{"requestId":"nope"}})", "gate:range", "a request id that is no GUID"},
        {"summon", pet, R"({"request":{"requestId":"00000000-0000-0000-0000-000000000000"}})", "gate:range", "an empty request id"},
        {"summon", pet, R"({"request":{"expectedStateRevision":-1}})", "gate:range", "a negative revision"},
        {"summon", pet, R"({"request":{"order":"stay"}})", "gate:range", "an order on a summon"},
        {"command", pet, R"({"request":{}})", "gate:range", "a command without its order"},
        {"command", pet, R"({"request":{"order":"dance"}})", "gate:range", "no such order"},
        {"command", pet, R"({"request":{"order":"attack"}})", "gate:range", "an attack without a target"},
        {"command", pet, R"({"request":{"order":"stay","target":"e:5"}})", "gate:range", "a target without an attack"},
        {"command", pet, R"({"request":{"order":"attack","target":"5"}})", "gate:range", "a target that is no entity"},
        {"summon", pet, std::string(R"({"request":{"pet":")") + kAttempt + R"("}})", "gate:range", "request.pet of another key"},
    };
    std::vector<uint64_t> tickets;
    for (const Case& c : cases) tickets.push_back(f.ask(m, c.action, c.key, c.args));
    f.turn();
    for (size_t i = 0; i < cases.size(); ++i) {
        const KilnGateResult r = res(*f.g, tickets[i]);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, cases[i].token), cases[i].what + ": " + r.reason);
    }
    check(f.b.waiting() == 0 && f.take().empty(), "nothing refused waits for Kiln.Pets");
    // the twin published too: the key alone names two pets; naming one in the request picks it
    f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"("},{"id":")" + twin + R"("}]})", nullptr);
    const uint64_t amb = f.ask(m, "summon", pet, "{}");
    const uint64_t named = f.ask(m, "summon", pet, std::string(R"({"request":{"pet":")") + twin + R"("}})");
    const uint64_t attack = f.ask(m, "command", pet, std::string(R"({"request":{"pet":")") + kPet + R"(","order":"attack","target":"e:42.9"}})");
    f.turn();
    check(res(*f.g, amb).outcome == KILN_GATE_REFUSED && has(res(*f.g, amb).reason, "more than one record"), "an ambiguous key is refused");
    check(res(*f.g, named).outcome == KILN_GATE_PENDING && res(*f.g, attack).outcome == KILN_GATE_PENDING, "the named pet's requests wait");
    const nlohmann::json j = nlohmann::json::parse(f.take(), nullptr, false);
    check(j.is_array() && j.size() == 2 && j[0]["pet"] == twin && j[1]["pet"] == kPet, "each with the pet the request named");
    check(j.is_array() && j.size() == 2 && j[1]["request"]["order"] == "attack" && j[1]["request"]["target"] == "e:42.9", "the attack's order and target");
    check(j.is_array() && j.size() == 2 && !j[0]["request"].contains("pet"), "request.pet is the take's pet, not a request member");
    // a released pet's key is gone: no_key again (its record left the roster)
    check(f.b.answer(named, KILN_GATE_REFUSED, "", "gate:refused: test") == KILN_OK, "answered");
    check(f.b.answer(attack, KILN_GATE_REFUSED, "", "gate:refused: test") == KILN_OK, "answered");
    f.b.publish(std::string(R"({"gone":[")") + kPet + R"("]})", nullptr);
    const uint64_t gone = f.ask(m, "summon", pet, "{}");
    // a release asked again: its key names no pet any more, naming the pet reaches Kiln.Pets (which kept its answer)
    const uint64_t bare = f.ask(m, "release", pet, R"({"request":{"requestId":")" + kReq + R"("}})");
    const uint64_t full = f.ask(m, "release", pet, R"({"request":{"requestId":")" + kReq + R"(","pet":")" + kPet + R"("}})");
    f.turn();
    check(res(*f.g, gone).outcome == KILN_GATE_REFUSED && has(res(*f.g, gone).reason, "gate:no_key"), "a pet that went: no_key");
    check(res(*f.g, bare).outcome == KILN_GATE_REFUSED && has(res(*f.g, bare).reason, "gate:no_key"), "its release asked again by key: no_key");
    const nlohmann::json r = nlohmann::json::parse(f.take(), nullptr, false);
    check(res(*f.g, full).outcome == KILN_GATE_PENDING && r.is_array() && r.size() == 1 && r[0]["pet"] == kPet && r[0]["request"]["requestId"] == kReq,
          "...by request.pet: handed to Kiln.Pets with its request id");
}

// no taker (Kiln.Pets' managed service is not running), no server world, the world ending, the owner revoked, nobody taking
void test_gate_request_lifecycle() {
    {
        Fixture f;
        f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"("}]})", nullptr);
        const uint64_t t = f.ask(f.core.make("mod:kennel"), "summon", Fixture::key(kPet), "{}");
        f.turn();
        check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "gate:unavailable"), "not served: unavailable");
    }
    Fixture f;
    f.serve();
    f.b.publish(std::string(R"({"pets":[{"id":")") + kPet + R"("}]})", nullptr);
    const KilnOwner m = f.core.make("mod:kennel");
    const KilnGateKey pet = Fixture::key(kPet);
    uint64_t t = f.ask(m, "summon", pet, "{}");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "takes no Gate requests"), "never taken by Kiln.Pets: unavailable");
    f.take();
    g_epoch = 0;
    t = f.ask(m, "summon", pet, "{}");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "gate:no_world"), "no server world: no_world");
    g_epoch = 7;
    // the world ends before Kiln.Pets takes it: dropped at the next Pre (and a take of the new world hands nothing out)
    t = f.ask(m, "summon", pet, "{}");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "pending");
    g_epoch = 8;
    f.pre();
    check(res(*f.g, t).outcome == KILN_GATE_DROPPED && has(res(*f.g, t).reason, "gate:stale_key"), "the world ended: dropped at the Pre");
    // petState's rows are each world's: Kiln.Pets publishes the pet again in the new world (its owner's records read there)
    const std::string again = std::string(R"({"pets":[{"id":")") + kPet + R"("}]})";
    f.b.publish(again, nullptr);
    t = f.ask(m, "summon", pet, "{}");
    f.turn();
    g_epoch = 9;
    check(f.take().empty() && res(*f.g, t).outcome == KILN_GATE_DROPPED && has(res(*f.g, t).reason, "gate:stale_key"), "...or at the take");
    f.b.publish(again, nullptr);
    // the asking mod revoked (removed, reloaded) before the take: dropped, never handed to Kiln.Pets
    t = f.ask(m, "release", pet, "{}");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "pending");
    f.core.revoke(m);
    check(f.take().empty() && f.b.taken() == 0, "a revoked owner's request is not taken");
    const KilnGateResult rv = res(*f.g, t);  // a settled result reads twice at most
    check(rv.outcome == KILN_GATE_DROPPED && has(rv.reason, "gate:revoked"), "dropped: revoked (" + std::string(rv.reason) + ")");
    // nobody takes for 600 Pres: dropped; then new requests are refused until a take
    const KilnOwner m2 = f.core.make("mod:kennel");
    t = f.ask(m2, "summon", pet, "{}");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "pending");
    f.pre(600);
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "600 Pres: still waiting");
    f.pre();
    check(res(*f.g, t).outcome == KILN_GATE_DROPPED && has(res(*f.g, t).reason, "gate:unavailable"), "601: dropped, Kiln.Pets took nothing");
    t = f.ask(m2, "summon", pet, "{}");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "takes no Gate requests"), "then refused until Kiln.Pets takes again");
    // a buffer too small for the oldest: BUFFER_TOO_SMALL with the size, nothing handed out
    f.take();
    t = f.ask(m2, "summon", pet, "{}");
    f.turn();
    KilnResult rc = KILN_OK;
    size_t need = 0;
    check(f.take(8, &rc, &need).empty() && rc == KILN_ERR_BUFFER_TOO_SMALL && need > 8 && f.b.waiting() == 1, "too small: the size, kept");
    const std::string got = f.take(need + 1, &rc);  // the text and its NUL
    check(rc == KILN_OK && has(got, std::to_string(t)) && f.b.taken() == 1, "that size takes it");
    check(f.b.answer(t, KILN_GATE_APPLIED, "", "") == KILN_OK && res(*f.g, t).outcome == KILN_GATE_APPLIED, "and it is answered");
}

}  // namespace

int main() {
    test_publish_and_read();
    test_held_refunds();
    test_restart_restores();
    test_reload_then_removal();
    test_reload_new_instance_writes();
    test_two_mods_revert();
    test_saved_010_list_loads();
    test_two_reloads_and_keep();
    test_put_back_no_second_copy();
    test_list_bounds();
    test_new_world_starts_fresh();
    test_saved_list_kept_per_row();
    test_saved_list_sessions();
    test_saved_list_bound();
    test_held_books_full();
    test_noted_requests();
    test_gate_request_applied();
    test_gate_request_refused_and_dropped();
    test_gate_request_late_answers();
    test_gate_request_checks();
    test_gate_request_lifecycle();
    return finish("pet_state_test");
}
