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
    // since 1.0: petState's actions as Gate requests, served (the five mapped: the test's stand-in for a lab's proof)
    KilnGateInternalApi table{};
    void serve() {
        g_gate = g.get();
        g_epoch = 7;
        table = internal_table();
        b.serve(&table, &epoch_now);
        for (const char* a : {"summon", "dismiss", "command", "revive", "release"}) g->set_mapping(field(a), KILN_REGISTRY_MAPPED, ks(""));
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
        f.g->set_mapping(f.field("summon"), KILN_REGISTRY_MAPPED, ks(""));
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
    t = f.ask(m, "summon", pet, "{}");
    f.turn();
    g_epoch = 9;
    check(f.take().empty() && res(*f.g, t).outcome == KILN_GATE_DROPPED && has(res(*f.g, t).reason, "gate:stale_key"), "...or at the take");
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
    test_noted_requests();
    test_gate_request_applied();
    test_gate_request_refused_and_dropped();
    test_gate_request_late_answers();
    test_gate_request_checks();
    test_gate_request_lifecycle();
    return finish("pet_state_test");
}
