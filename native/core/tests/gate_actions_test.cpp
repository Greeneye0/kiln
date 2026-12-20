// SPDX-License-Identifier: MIT
// Host test of the Gate's actions framework (lane G10): a fake binder kind ("pawnState") with action fields served by
// kiln::gate::actions::Table (src/gate_actions.h) over the real Gate core (src/services/gate_core.cpp) and the real
// actions store (src/services/gate_actions_store.cpp): the catalog, arguments checked before a handler runs, receipts by
// ticket, PENDING then complete, noted calls of old APIs, per (action, mod) counts, a gone kind's actions leaving the
// catalog. Run by test-gate-actions.sh (ASan/UBSan).
#include "gate_test_support.h"

#include <chrono>

#include "../src/gate_actions.h"
#include "../src/services/gate_actions_store.h"

using namespace gt;
using kiln::gate::ActionStore;
using kiln::gate::Gate;
namespace A = kiln::gate::actions;

namespace {

// ---- what registrygen writes for an instance registry with actions (gate_schema.g.h), by hand here ----
const KilnGateActionArg kHealArgs[] = {
    {{"amount", 6}, KILN_GATE_ARG_NUMBER, KILN_GATE_ARG_REQUIRED, 0, 1000, {nullptr, 0}, {"health points", 13}},
    {{"silent", 6}, KILN_GATE_ARG_BOOL, 0, 1, 0, {nullptr, 0}, {nullptr, 0}},
};
const KilnGateActionArg kSpawnArgs[] = {
    {{"template", 8}, KILN_GATE_ARG_ID, KILN_GATE_ARG_REQUIRED, 1, 0, {nullptr, 0}, {nullptr, 0}},
    {{"at", 2}, KILN_GATE_ARG_VEC3, 0, 1, 0, {nullptr, 0}, {nullptr, 0}},
    {{"count", 5}, KILN_GATE_ARG_INT, 0, 1, 8, {nullptr, 0}, {nullptr, 0}},
};
const KilnGateActionArg kKickArgs[] = {
    {{"why", 3}, KILN_GATE_ARG_ENUM, KILN_GATE_ARG_REQUIRED, 1, 0, {"afk,cheat,full", 14}, {nullptr, 0}},
    {{"note", 4}, KILN_GATE_ARG_STRING, 0, 1, 0, {nullptr, 0}, {nullptr, 0}},
};
// field indexes: 0 hp (value), 1 heal, 2 spawn, 3 kick (actions)
const KilnGateActionDesc kPawnActions[] = {
    {sizeof(KilnGateActionDesc), 1, {"heal", 4}, {"Heals the pawn.", 15}, {R"({"health": "int"})", 18}, kHealArgs, 2,
     KILN_GATE_ACTION_F_RECEIPT},
    {sizeof(KilnGateActionDesc), 2, {"spawn", 5}, {"Spawns a pawn next to it.", 25}, {R"({"entity": "key"})", 17}, kSpawnArgs, 3,
     KILN_GATE_ACTION_F_PENDING | KILN_GATE_ACTION_F_RECEIPT},
    {sizeof(KilnGateActionDesc), 3, {"kick", 4}, {"Kicks.", 6}, {nullptr, 0}, kKickArgs, 2, 0},
};
enum : uint32_t { kActHeal = 0, kActSpawn = 1, kActKick = 2 };

// the store as kiln.internal.gate.actions (the service's tables, over a test store)
ActionStore* g_store = nullptr;
const KilnGateActionsInternalApi kInternal = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};

struct Pawns {
    std::map<uint64_t, int64_t> hp;
    std::vector<std::string> ran;  // handlers run: "heal 25"
    std::vector<KilnGateFieldDesc> descs;
    KilnGateKindDesc kind{};
    uint32_t kind_id = 0, first = 0;
    A::Table table{kPawnActions, 3};
    uint64_t pending_ticket = 0;
    KilnOwner pending_owner = 0;
    KilnGateKey pending_key{};

    void build() {
        descs = {Creatures::fd("hp", 1, 0, KILN_GATE_CADENCE_STEP, 0, 0, 100000),
                 Creatures::fd("heal", 1, 0, KILN_GATE_CADENCE_STEP, KILN_GATE_F_ACTION),
                 Creatures::fd("spawn", 1, 0, KILN_GATE_CADENCE_STEP, KILN_GATE_F_ACTION),
                 Creatures::fd("kick", 1, 0, KILN_GATE_CADENCE_STEP, KILN_GATE_F_ACTION)};
        kind = KilnGateKindDesc{};
        kind.size = sizeof kind;
        kind.space = KILN_GATE_SPACE_INST;
        kind.registry = ks("pawnState");
        kind.fields = descs.data();
        kind.field_count = static_cast<uint32_t>(descs.size());
        kind.key_kind = KILN_GATE_KEY_ENTITY;
        kind.world_kind = KILN_WORLD_SERVER;
        kind.side = KILN_SIDE_SERVER;
        kind.user = this;
        kind.resolve_key = [](void*, KilnStr t, KilnGateKey* out) -> KilnResult {
            unsigned long long a = 0, b = 0;
            if (std::sscanf(std::string(t.ptr, t.len).c_str(), "e:%llu.%llu", &a, &b) != 2) return KILN_ERR_NOT_FOUND;
            *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, a, b};
            return KILN_OK;
        };
        kind.key_alive = [](void* u, const KilnGateKey* k) -> int32_t { return static_cast<Pawns*>(u)->hp.count(k->a) ? 1 : 0; };
        kind.read = [](void* u, const KilnGateKey* k, uint32_t f, KilnContentValue* out) -> KilnResult {
            auto* p = static_cast<Pawns*>(u);
            if (f != 0 || !p->hp.count(k->a)) return KILN_ERR_NOT_FOUND;
            *out = vi(p->hp[k->a]);
            return KILN_OK;
        };
        kind.write = [](void* u, const KilnGateKey* k, const KilnGateBindWrite* w, KilnGateResult*) -> KilnResult {
            auto* p = static_cast<Pawns*>(u);
            if (w->field != 0) return KILN_ERR_INVALID_ARGUMENT;
            p->hp[k->a] = w->value.i;
            return KILN_OK;
        };
        // the binder's action callback forwards to its table
        kind.action = [](void* u, const KilnGateKey* k, const KilnGateBindWrite* w, KilnGateResult* out) -> KilnResult {
            return static_cast<Pawns*>(u)->table.dispatch(k, w, out);
        };
        table.on(kActHeal, [](void* u, A::Call& c) {
            auto* p = static_cast<Pawns*>(u);
            const double amount = c.args.number("amount");
            p->ran.push_back("heal " + std::to_string(static_cast<int>(amount)) + (c.args.flag("silent") ? " silent" : ""));
            c.before = vi(p->hp[c.key.a]);
            p->hp[c.key.a] += static_cast<int64_t>(amount);
            c.after = vi(p->hp[c.key.a]);
            c.applied(R"({"health":)" + std::to_string(p->hp[c.key.a]) + "}");
        }, this);
        table.on(kActSpawn, [](void* u, A::Call& c) {
            auto* p = static_cast<Pawns*>(u);
            const A::Vec3 at = c.args.vec3("at", A::Vec3{1, 2, 3});
            p->ran.push_back("spawn " + c.args.text("template") + " x" + std::to_string(c.args.integer("count", 1)) + " at " +
                             std::to_string(static_cast<int>(at.x)) + "," + std::to_string(static_cast<int>(at.y)) + "," +
                             std::to_string(static_cast<int>(at.z)));
            p->pending_ticket = c.w.ticket;
            p->pending_owner = c.w.owner;
            p->pending_key = c.key;
            c.pending();  // the game makes the entity during the next step
        }, this);
        table.on(kActKick, [](void* u, A::Call& c) {
            auto* p = static_cast<Pawns*>(u);
            p->ran.push_back("kick " + c.args.text("why"));
            if (c.args.text("why") == "full") c.refuse("gate:refused: the server is not full");
        }, this);
    }
    bool add(Gate& g, KilnOwner service) {
        build();
        if (g.register_kind(service, &kind, &kind_id, &first) != KILN_OK) return false;
        return table.attach(&kInternal, service, kind, first) == KILN_OK;
    }
    static KilnGateKey key(uint64_t e) { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, e, 1}; }
};

struct Fixture {
    Core core;
    std::unique_ptr<Gate> g;
    std::unique_ptr<ActionStore> store;
    Pawns pw;
    KilnOwner svc = 0;
    uint64_t step = 0;
    explicit Fixture(bool connected = false) {  // connected: the store asks the Gate how a ticket ended, as in kiln-core
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env(), kiln::gate::Config());
        core.gate = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            const KilnResult rc = static_cast<Fixture*>(u)->g->owner_info(o, &info);
            return rc == KILN_OK || rc == KILN_ERR_REVOKED ? std::string(info.label) : std::string();
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view f) { return static_cast<Fixture*>(u)->g->field_by_name(r, f); };
        env.now_us = [](void* u) { return static_cast<Fixture*>(u)->core.clock.load(); };
        if (connected) env.watch_action = [](void* u, uint64_t t) { return static_cast<Fixture*>(u)->g->watch_action(t); };
        env.log = [](void* u, int, const char* t) {
            auto* f = static_cast<Fixture*>(u);
            std::lock_guard l(f->core.log_mu);
            f->core.log.emplace_back(t);
        };
        store = std::make_unique<ActionStore>(env);
        g_store = store.get();
        svc = core.make("service:kiln-pawns");
        pw.hp[1] = 50;
        pw.hp[2] = 70;
        check(pw.add(*g, svc), "the binder registers its kind and attaches its actions");
    }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
    KilnOwner mod(const std::string& id) { return core.make("mod:" + id); }
    uint64_t act(KilnOwner o, uint32_t index, uint64_t ent, const std::string& args) {
        KilnGateWrite w = wr(pw.table.field_of(index), Pawns::key(ent), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.json = ks(args);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    std::string receipt(uint64_t t) {
        size_t len = 0;
        if (store->receipt_json(t, nullptr, 0, &len) == KILN_ERR_NOT_FOUND) return "<none>";
        std::string s(len + 1, '\0');
        store->receipt_json(t, s.data(), s.size(), &len);
        s.resize(len);
        return s;
    }
    std::string text(KilnResult (ActionStore::*m)(char*, size_t, size_t*)) {
        size_t len = 0;
        (store.get()->*m)(nullptr, 0, &len);
        std::string s(len + 1, '\0');
        (store.get()->*m)(s.data(), s.size(), &len);
        s.resize(len);
        return s;
    }
};

void test_catalog() {
    Fixture f;
    const std::string cat = f.text(&ActionStore::catalog_json);
    check(has(cat, R"("action":"pawnState.heal","ref":"pawnState[<entity>].heal")"), "catalog: the action and its ref form");
    check(has(cat, R"("amount":{"type":"number","required":true,"min":0,"max":1000,"doc":"health points"})"),
          "catalog: an argument's type, required, range and doc");
    check(has(cat, R"("why":{"type":"enum","required":true,"values":["afk","cheat","full"]})"), "catalog: an enum's values");
    check(has(cat, R"("pending":true,"receipt":{"entity":"key"})"), "catalog: pending and the receipt's fields");
    check(!has(cat, R"("action":"pawnState.hp")"), "catalog: a value field is not an action");
    KilnGateActionInfo info{};
    info.size = sizeof info;
    check(f.store->find(ks("pawnState.spawn"), 0, &info) == KILN_OK && info.field == f.pw.table.field_of(kActSpawn) &&
              info.arg_count == 3 && A::sv(info.args[1].name) == "at" && info.args[1].type == KILN_GATE_ARG_VEC3 &&
              (info.flags & KILN_GATE_ACTION_F_PENDING) && info.key_kind == KILN_GATE_KEY_ENTITY,
          "find by name: field handle, arguments, flags, key");
    KilnGateActionInfo by{};
    by.size = sizeof by;
    check(f.store->find(KilnStr{nullptr, 0}, f.pw.table.field_of(kActKick), &by) == KILN_OK && A::sv(by.name) == "kick",
          "find by field handle");
    check(f.store->find(ks("pawnState.hp"), 0, &by) == KILN_ERR_NOT_FOUND, "find: a value field is no action");
    // a descriptor naming a value field as an action is refused, loudly
    const KilnGateActionDesc bad[] = {{sizeof(KilnGateActionDesc), 0, {"hp", 2}, {nullptr, 0}, {nullptr, 0}, nullptr, 0, 0}};
    check(f.store->register_actions(f.svc, &f.pw.kind, f.pw.first, bad, 1) == KILN_ERR_INVALID_ARGUMENT &&
              f.core.logged("not a KILN_GATE_F_ACTION field"),
          "register_actions: a value field as an action is refused and logged");
    check(f.store->catalog_size() == 3, "a refused registration leaves the registry's actions as they were");
    // the kind goes (its service revoked / unregistered): its actions leave the catalog
    f.g->unregister_kind(f.svc, f.pw.kind_id);
    check(f.store->catalog_size() == 0 && !has(f.text(&ActionStore::catalog_json), "pawnState"), "a gone kind's actions leave the catalog");
}

void test_queued_calls() {
    Fixture f;
    const KilnOwner m = f.mod("medic"), k = f.mod("bouncer");
    const uint64_t t1 = f.act(m, kActHeal, 1, R"({"amount": 25})");
    check(t1 != 0 && f.pw.ran.empty(), "an action is queued, not run at the call");
    f.turn();
    check(f.pw.ran.size() == 1 && f.pw.ran[0] == "heal 25" && f.pw.hp[1] == 75, "at the turn: the handler ran with its arguments");
    const KilnGateResult r1 = res(*f.g, t1);
    check(r1.outcome == KILN_GATE_APPLIED && r1.before.i == 50 && r1.after.i == 75, "its result: APPLIED with before/after");
    check(f.receipt(t1) == R"({"health":75})", "its receipt by ticket: " + f.receipt(t1));
    // the arguments are checked before any handler runs: each refused with gate:range, the handler never called
    const struct { const char* args; const char* why; } bad[] = {
        {R"({})", "\"amount\" is required"},
        {R"({"amount": "lots"})", "\"amount\" is number"},
        {R"({"amount": 5000})", "in [0, 1000]"},
        {R"({"amount": 5, "power": 9})", "no argument \"power\""},
        {R"([1,2])", "one JSON object"},
        {R"({"amount": 5, "silent": 1})", "\"silent\" is bool"},
        {"not json", "not JSON"},
    };
    std::vector<uint64_t> ts;
    for (const auto& b : bad) ts.push_back(f.act(m, kActHeal, 1, b.args));
    const uint64_t tk = f.act(k, kActKick, 2, R"({"why": "rude"})");
    const uint64_t ts1 = f.act(k, kActSpawn, 2, R"({"template": "wolf"})");
    const uint64_t ts2 = f.act(k, kActSpawn, 2, R"({"template": "game:wolf", "at": [1, 2], "count": 3})");
    const uint64_t ts3 = f.act(k, kActSpawn, 2, R"({"template": "game:wolf", "count": 2.5})");
    f.pw.ran.clear();
    f.turn();
    check(f.pw.ran.empty(), "no handler ran for a call with bad arguments");
    for (size_t i = 0; i < ts.size(); ++i) {
        const KilnGateResult r = res(*f.g, ts[i]);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: heal: ") && has(r.reason, bad[i].why),
              std::string("bad arguments ") + bad[i].args + ": REFUSED (" + r.reason + ")");
    }
    check(has(res(*f.g, tk).reason, "one of afk,cheat,full"), "an enum argument outside its values: refused");
    check(has(res(*f.g, ts1).reason, "a Kiln id"), "an id argument without its namespace: refused");
    check(has(res(*f.g, ts2).reason, "[x, y, z]"), "a vec3 of two numbers: refused");
    check(has(res(*f.g, ts3).reason, "a whole number"), "an int argument with a fraction: refused");
    check(f.receipt(ts[0]) == "<none>", "a refused call has no receipt");
    // a handler's own refusal
    const uint64_t tf = f.act(k, kActKick, 2, R"({"why": "full", "note": "x"})");
    const uint64_t ta = f.act(k, kActKick, 2, R"({"why": "afk"})");
    f.turn();
    check(res(*f.g, tf).outcome == KILN_GATE_REFUSED && has(res(*f.g, tf).reason, "gate:refused: the server is not full"),
          "a handler's refusal is the call's result");
    check(res(*f.g, ta).outcome == KILN_GATE_APPLIED && f.receipt(ta) == "<none>", "an action without a receipt: APPLIED, no receipt");
    // a stale key: dropped by the core before the binder (no record of a call that never reached it)
    const uint64_t tg = f.act(m, kActHeal, 9, R"({"amount": 1})");
    f.turn();
    check(res(*f.g, tg).outcome == KILN_GATE_DROPPED, "a call on a key that names nothing: DROPPED");
    const std::string rec = f.text(&ActionStore::records_json);
    check(has(rec, R"({"action":"pawnState.heal","who":"medic","calls":8,"noted":0,"refused":7,"pending":0,)"),
          "records: per (action, mod) calls and refusals");
    check(has(rec, R"({"action":"pawnState.kick","who":"bouncer","calls":3,"noted":0,"refused":2,)"), "records: another mod's action");
    check(has(rec, R"("action":"pawnState.heal","key":"e:1.1","who":"medic","outcome":"applied","arguments":{"amount":25},"receipt":{"health":75})"),
          "records: the recent ring names key, mod, arguments and receipt");
}

struct Shim {
    static KilnResult complete(uint64_t ticket, const KilnGateResult* r) { return g->complete(ticket, r); }
    static inline Gate* g = nullptr;
};

KilnGateInternalApi shim(Gate& g) {
    Shim::g = &g;
    KilnGateInternalApi gi{};
    gi.header = {sizeof gi, KILN_GATE_INTERNAL_VERSION};
    gi.complete = &Shim::complete;
    return gi;
}
const std::string kOneSpawn = R"({"action":"pawnState.spawn","who":"spawner","calls":1,"noted":0,"refused":0,"pending":0,)";

// Table::complete records its answer, then hands it to the Gate. Whoever sees the Gate's outcome finds the receipt: an
// answer the binder gives inside its handler (before dispatch recorded the call), and one after the keep time that the
// Gate's next turn had not ended yet
void test_answer_reaches_both(bool inline_answer) {
    Fixture f(true);
    const KilnOwner m = f.mod("spawner");
    KilnGateInternalApi gi = shim(*f.g);
    if (inline_answer)
        f.pw.table.on(kActSpawn, [](void* u, A::Call& c) {
            auto& f = *static_cast<Fixture*>(u);
            KilnGateInternalApi gi = shim(*f.g);
            check(f.pw.table.complete(&gi, c.w.ticket, kActSpawn, c.w.owner, c.key, c.w.step, KILN_GATE_APPLIED,
                                      R"({"entity":"e:9.1"})", "") == KILN_OK && f.receipt(c.w.ticket) == "<none>",
                  "inline: the Gate keeps the answer, its receipt is not public yet");
            check(f.pw.table.complete(&gi, c.w.ticket, kActSpawn, c.w.owner, c.key, c.w.step, KILN_GATE_REFUSED, "{}", "twice") ==
                      KILN_ERR_NOT_FOUND, "inline: a second answer is not taken");
            c.pending();
        }, &f);
    struct Reader { Fixture& f; bool kept; int calls = 0; } reader{f, inline_answer};  // past ten minutes the turn forgot the result
    KilnHandle sub = 0;
    f.g->subscribe(m, 1u << KILN_GATE_APPLIED, [](const KilnGateResult* r, KilnStr, void* u) {
        auto& reader = *static_cast<Reader*>(u);
        ++reader.calls;
        const auto read = [&] { return !reader.kept || res(*reader.f.g, r->ticket).outcome == KILN_GATE_APPLIED; };
        check(r->outcome == KILN_GATE_APPLIED && read() && read() && reader.f.receipt(r->ticket) == R"({"entity":"e:9.1"})" &&
                  has(reader.f.text(&ActionStore::records_json), kOneSpawn),
              "answer: its notice, after both public reads, finds the receipt and one call with nothing pending");
    }, &reader, &sub);
    const uint64_t t = f.act(m, kActSpawn, 1, R"({"template":"game:wolf"})");
    f.turn();
    if (!inline_answer) {
        f.core.clock.fetch_add(ActionStore::kKeepUs + 1);
        check(res(*f.g, t).outcome == KILN_GATE_PENDING && has(f.text(&ActionStore::records_json), R"("pending":1)") &&
                  f.pw.table.complete(&gi, t, kActSpawn, m, f.pw.pending_key, 2, KILN_GATE_APPLIED, R"({"entity":"e:9.1"})", "") == KILN_OK,
              "late: a report never ends a call the Gate still keeps pending");
    }
    f.turn();
    check(reader.calls == 1 && f.pw.table.complete(&gi, t, kActSpawn, m, Pawns::key(1), 3, KILN_GATE_APPLIED, "{}", "") == KILN_ERR_NOT_FOUND &&
              f.receipt(t) == R"({"entity":"e:9.1"})",
          "answer: one notice, and a repeated answer changes no receipt");
    f.g->unsubscribe(sub);
    f.core.clock.fetch_add(ActionStore::kKeepUs + 1);
    check(f.receipt(t) == "<none>", "answer: its receipt is kept ten minutes");
}

// The Gate ends a ticket by its age since the call was asked; the store first sees it at the turn. An answer that never
// reached the Gate, none at all, or one after the end: no receipt, and the record says what the Gate says
void test_expiry_is_the_gates(bool lost_answer) {
    Fixture f(true);
    const KilnOwner m = f.mod("spawner");
    const uint64_t t = f.act(m, kActSpawn, 1, R"({"template":"game:wolf"})");
    f.core.clock.fetch_add(50'000);  // in the queue
    f.turn();
    KilnGateInternalApi gi = shim(*f.g);
    if (lost_answer) {  // the same outcome as the expiry's, so only who decided tells them apart
        gi.complete = [](uint64_t, const KilnGateResult*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
        check(f.pw.table.complete(&gi, t, kActSpawn, m, f.pw.pending_key, 2, KILN_GATE_UNCERTAIN, R"({"entity":"e:9.1"})", "lost") ==
                      KILN_ERR_UNAVAILABLE && res(*f.g, t).outcome == KILN_GATE_PENDING && f.receipt(t) == "<none>" &&
                  !has(f.text(&ActionStore::records_json), "e:9.1"),
              "expiry: an answer the Gate did not take stays private");
        gi = shim(*f.g);
    }
    f.core.clock.fetch_add(ActionStore::kKeepUs - 25'000);  // past the ticket's ten minutes, not past its record's
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_UNCERTAIN &&
              f.pw.table.complete(&gi, t, kActSpawn, m, f.pw.pending_key, 3, KILN_GATE_APPLIED, "{}", "") == KILN_ERR_NOT_FOUND &&
              f.receipt(t) == "<none>",
          "expiry: the Gate ended the ticket, a later answer has no receipt");
    const std::string rec = f.text(&ActionStore::records_json);
    check(has(rec, kOneSpawn) && has(rec, R"("outcome":"uncertain")") && !has(rec, "e:9.1"),
          "expiry: its one record is uncertain, nothing pending: " + rec.substr(0, 160));
}

// A handler that completes the call and then answers it at once after all: the Gate takes the handler's answer
void test_handler_answer_wins() {
    Fixture f(true);
    const KilnOwner m = f.mod("spawner");
    f.pw.table.on(kActSpawn, [](void* u, A::Call& c) {
        auto& f = *static_cast<Fixture*>(u);
        KilnGateInternalApi gi = shim(*f.g);
        f.pw.table.complete(&gi, c.w.ticket, kActSpawn, c.w.owner, c.key, c.w.step, KILN_GATE_REFUSED, R"({"entity":"none"})", "early");
        c.applied(R"({"entity":"e:9.1"})");
    }, &f);
    const uint64_t t = f.act(m, kActSpawn, 1, R"({"template":"game:wolf"})");
    f.turn();
    KilnGateInternalApi gi = shim(*f.g);
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.receipt(t) == R"({"entity":"e:9.1"})" &&
              has(f.text(&ActionStore::records_json), kOneSpawn) &&
              f.pw.table.complete(&gi, t, kActSpawn, m, Pawns::key(1), 2, KILN_GATE_REFUSED, "{}", "") == KILN_ERR_NOT_FOUND &&
              f.receipt(t) == R"({"entity":"e:9.1"})",
          "a handler's own answer stands over its early one, with its receipt");
}

// More calls waiting than the store keeps: the oldest is forgotten (uncertain), the others keep their answers
void test_open_bound() {
    Fixture f;
    const KilnOwner m = f.mod("spawner");
    KilnGateActionRecord r{};
    r.size = sizeof r;
    r.field = f.pw.table.field_of(kActSpawn);
    r.owner = m;
    r.key = Pawns::key(1);
    r.outcome = KILN_GATE_PENDING;
    bool all = true;
    for (uint64_t t = 1; t <= ActionStore::kReceipts + 1; ++t) r.ticket = t, all &= f.store->record(&r) == KILN_OK;
    r.outcome = KILN_GATE_APPLIED;
    r.flags = KILN_GATE_ACTION_COMPLETION;
    r.receipt = ks(R"({"entity":"e:9.1"})");
    r.ticket = 1;
    all &= f.store->record(&r) == KILN_ERR_NOT_FOUND;
    for (uint64_t t : {uint64_t{2}, uint64_t{ActionStore::kReceipts + 1}}) r.ticket = t, all &= f.store->record(&r) == KILN_OK;
    check(all && f.receipt(1) == "<none>" && f.receipt(2) != "<none>" && f.receipt(ActionStore::kReceipts + 1) != "<none>" &&
              has(f.text(&ActionStore::records_json), R"("calls":16385,"noted":0,"refused":0,"pending":16382)"),
          "bound: one call past 16,384 waiting forgets the oldest only");
}

// Past the bound the store forgets a call, the Gate does not: its ticket still reads PENDING, and its answer, when it
// comes, has the Gate's outcome and its receipt as any other call's
void test_forgotten_call_still_answers() {
    Fixture f(true);
    const KilnOwner m = f.mod("spawner");
    KilnGateInternalApi gi = shim(*f.g);
    const uint64_t first = f.act(m, kActSpawn, 1, R"({"template":"game:wolf"})");
    f.turn();
    bool all = first != 0;
    for (size_t i = 0; i < ActionStore::kReceipts; ++i) {
        all &= f.act(m, kActSpawn, 1, R"({"template":"game:wolf"})") != 0;
        if (i % 1024 == 1023) f.turn();
    }
    for (int i = 0; i < 64 && f.pw.ran.size() <= ActionStore::kReceipts; ++i) f.turn();
    check(all && f.pw.ran.size() == ActionStore::kReceipts + 1 &&
              has(f.text(&ActionStore::records_json), R"("calls":16385,"noted":0,"refused":0,"pending":16384)") &&
              res(*f.g, first).outcome == KILN_GATE_PENDING && f.receipt(first) == "<none>",
          "forgotten: the store let the oldest call go, its ticket still reads PENDING");
    check(f.pw.table.complete(&gi, first, kActSpawn, m, Pawns::key(1), 9, KILN_GATE_APPLIED, R"({"entity":"e:9.1"})", "") == KILN_OK &&
              res(*f.g, first).outcome == KILN_GATE_APPLIED && f.receipt(first) == R"({"entity":"e:9.1"})" &&
              has(f.text(&ActionStore::records_json), R"("calls":16385,"noted":0,"refused":0,)"),
          "forgotten: its answer still reaches the Gate, with its receipt, and is not another call");
}

// Every way an accepted request's action can end, in one fixture with the store connected: the Gate's result (read twice),
// the server's own reply (accepted_result), the notice, the recent row, the counts and the receipt all say the same, once
void test_every_reader_agrees() {
    enum End { Later, Inline, OtherThread, Expired, Revoked, WorldStopped, AtOnce };
    for (const End end : {Later, Inline, OtherThread, Expired, Revoked, WorldStopped, AtOnce}) {
        const std::string name = "readers " + std::to_string(end) + ": ";
        Fixture f(true);
        const KilnOwner acceptor = f.mod("acceptor"), watcher = f.mod("watcher");
        KilnGateInternalApi gi = shim(*f.g);
        const char* const made = R"({"entity":"e:9.1"})";
        if (end == Inline || end == AtOnce)
            f.pw.table.on(kActSpawn, [](void* u, A::Call& c) {
                auto& f = *static_cast<Fixture*>(u);
                if (c.args.text("template") == "game:none") return c.refuse("gate:refused: no such template");
                KilnGateInternalApi gi = shim(*f.g);
                f.pw.table.complete(&gi, c.w.ticket, kActSpawn, c.w.owner, c.key, c.w.step, KILN_GATE_APPLIED, R"({"entity":"e:9.1"})", "");
                c.pending();
            }, &f);
        struct Seen { int calls = 0; uint32_t outcome = 99; } seen;
        KilnHandle sub = 0;
        f.g->subscribe(watcher, 0x7fu | KILN_GATE_NOTICE_ALL_OWNERS, [](const KilnGateResult* r, KilnStr, void* u) {
            auto& seen = *static_cast<Seen*>(u);
            ++seen.calls, seen.outcome = r->outcome;
        }, &seen, &sub);
        KilnGateWrite w = wr(f.pw.table.field_of(kActSpawn), Pawns::key(1), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        const std::string args = end == AtOnce ? R"({"template":"game:none"})" : R"({"template":"game:wolf"})";
        w.json = ks(args);
        uint64_t t = 0;
        check(f.g->apply_request(acceptor, w, "client:1 via acceptor", &t) == KILN_OK && t, name + "accepted");
        f.turn();
        uint32_t want = KILN_GATE_APPLIED;
        std::string receipt = made;
        const auto answer = [&](uint32_t outcome, const char* text, const char* why) {
            return f.pw.table.complete(&gi, t, kActSpawn, acceptor, Pawns::key(1), 9, outcome, text, why);
        };
        KilnGateResult r{};
        r.size = sizeof r;
        if (end != Inline && end != AtOnce)
            check(f.g->accepted_result(t, &r) == KILN_OK && r.outcome == KILN_GATE_PENDING, name + "the server's reader waits");
        switch (end) {
        case Later: check(answer(KILN_GATE_APPLIED, made, "") == KILN_OK, name + "answered"); break;
        case OtherThread: {
            KilnResult rc = KILN_ERR_INTERNAL;
            std::thread th([&] { rc = answer(KILN_GATE_APPLIED, made, ""); });
            f.turn();
            th.join();
            check(rc == KILN_OK, name + "answered");
            break;
        }
        case Expired:
            f.core.clock.fetch_add(ActionStore::kKeepUs + 1);
            f.turn();
            check(answer(KILN_GATE_APPLIED, made, "") == KILN_ERR_NOT_FOUND, name + "too late");
            want = KILN_GATE_UNCERTAIN, receipt = "<none>";
            break;
        case Revoked:  // the game did it all the same: the truth is told
            f.core.revoke(acceptor);
            f.turn();
            check(answer(KILN_GATE_APPLIED, made, "") == KILN_OK, name + "answered");
            break;
        case WorldStopped:
            f.g->world_stopping(KILN_WORLD_SERVER);
            check(answer(KILN_GATE_DROPPED, "", "gate:stale_key: the world stopped") == KILN_OK, name + "answered");
            f.g->world_started(KILN_WORLD_SERVER, 2);
            want = KILN_GATE_DROPPED, receipt = "<none>";
            break;
        case AtOnce: want = KILN_GATE_REFUSED, receipt = "<none>"; break;
        case Inline: break;
        }
        f.turn();
        f.turn();
        check(seen.calls == 1 && seen.outcome == want, name + "one notice, " + std::to_string(seen.calls) + " came, outcome " + std::to_string(seen.outcome));
        const uint32_t one = res(*f.g, t).outcome, two = res(*f.g, t).outcome;
        check(one == want && two == want && f.g->result(t, &r) == KILN_ERR_NOT_FOUND, name + "two public reads, " + std::to_string(one) + " and " + std::to_string(two));
        check(f.g->accepted_result(t, &r) == KILN_OK && r.outcome == want && f.g->accepted_result(t, &r) == KILN_ERR_NOT_FOUND,
              name + "the server's reply once, after both public reads");
        static const char* const names[] = {"queued", "applied", "clamped", "refused", "dropped", "pending", "uncertain"};
        const std::string rec = f.text(&ActionStore::records_json);
        check(has(rec, std::string(R"("outcome":")") + names[want] + "\"") &&
                  has(rec, std::string(R"("calls":1,"noted":0,"refused":)") + (want == KILN_GATE_REFUSED || want == KILN_GATE_DROPPED ? "1" : "0") + R"(,"pending":0,)") &&
                  f.receipt(t) == receipt,
              name + "the record, its counts and the receipt say the same: " + rec.substr(0, 400) + " " + f.receipt(t));
        check(answer(KILN_GATE_REFUSED, "{}", "again") == KILN_ERR_NOT_FOUND && f.receipt(t) == receipt, name + "ended once");
    }
}

// Two threads answer one ticket: the first recorded answer is the one the Gate gives, with its receipt and reason
void test_two_answers_at_once() {
    Fixture f(true);
    const KilnOwner m = f.mod("spawner");
    static Fixture* fx;
    static uint64_t ticket;
    static KilnResult second;
    fx = &f, second = KILN_OK;
    ticket = f.act(m, kActSpawn, 1, R"({"template":"game:wolf"})");
    f.turn();
    KilnGateInternalApi gi = shim(*f.g);
    static std::atomic<bool> between;
    between = true;
    // the first answer is recorded, then its thread stops before it tells the Gate: the other thread's answer comes whole
    static KilnResult (*tell)(uint64_t, const KilnGateResult*);
    tell = gi.complete;
    gi.complete = [](uint64_t t, const KilnGateResult* r) -> KilnResult {
        if (between.exchange(false))
            std::thread([] {
                KilnGateInternalApi other = shim(*fx->g);
                second = fx->pw.table.complete(&other, ticket, kActSpawn, fx->pw.pending_owner, Pawns::key(1), 3, KILN_GATE_REFUSED,
                                               R"({"entity":"none"})", "gate:refused: second");
            }).join();
        return tell(t, r);
    };
    const KilnResult first = f.pw.table.complete(&gi, ticket, kActSpawn, m, Pawns::key(1), 2, KILN_GATE_APPLIED, R"({"entity":"e:9.1"})", "");
    const KilnGateResult r = res(*f.g, ticket);
    const std::string rec = f.text(&ActionStore::records_json);
    check(first == KILN_OK && second == KILN_ERR_NOT_FOUND && r.outcome == KILN_GATE_APPLIED && !r.reason[0] &&
              f.receipt(ticket) == R"({"entity":"e:9.1"})" && has(rec, kOneSpawn) && has(rec, R"("outcome":"applied")"),
          "two answers: the first one stands in the Gate, the record and the receipt (first " + std::to_string(first) + ", second " +
              std::to_string(second) + ", outcome " + std::to_string(r.outcome) + " " + r.reason + ", receipt " + f.receipt(ticket) + ")");
}

// An answer the store cannot place still belongs to the Gate: a store that forgot the call, with no word of the Gate's
void test_answer_the_store_cannot_place() {
    Fixture f;
    const KilnOwner m = f.mod("spawner");
    const uint64_t t = f.act(m, kActSpawn, 1, R"({"template":"game:wolf"})");
    f.turn();
    KilnGateActionRecord r{};
    r.size = sizeof r;
    r.field = f.pw.table.field_of(kActSpawn);
    r.owner = m;
    r.key = Pawns::key(1);
    r.outcome = KILN_GATE_PENDING;
    for (uint64_t i = 0; i < ActionStore::kReceipts; ++i) r.ticket = 1'000'000 + i, f.store->record(&r);
    KilnGateInternalApi gi = shim(*f.g);
    check(f.pw.table.complete(&gi, t, kActSpawn, m, Pawns::key(1), 2, KILN_GATE_APPLIED, "{}", "") == KILN_OK &&
              res(*f.g, t).outcome == KILN_GATE_APPLIED,
          "an answer the store forgot the call of still ends its ticket");
}

void test_pending_and_noted() {
    Fixture f;
    const KilnOwner m = f.mod("spawner");
    const uint64_t t = f.act(m, kActSpawn, 1, R"({"template": "game:wolf", "at": [4, 5, 6], "count": 2})");
    f.turn();
    check(f.pw.ran.size() == 1 && f.pw.ran[0] == "spawn game:wolf x2 at 4,5,6", "a pending action's handler ran: " +
          (f.pw.ran.empty() ? std::string("-") : f.pw.ran[0]));
    check(res(*f.g, t).outcome == KILN_GATE_PENDING && f.receipt(t) == "<none>", "PENDING, no receipt yet");
    check(has(f.text(&ActionStore::records_json), R"("calls":1,"noted":0,"refused":0,"pending":1)"), "records: one pending call");
    // the game made it a step later: the binder answers
    check(f.pw.table.complete(nullptr, t, kActSpawn, m, f.pw.pending_key, 2, KILN_GATE_APPLIED, "{}", "") ==
              KILN_ERR_INVALID_ARGUMENT,
          "complete without kiln.internal.gate: refused");
    Shim::g = f.g.get();
    KilnGateInternalApi gi{};
    gi.header = {sizeof gi, KILN_GATE_INTERNAL_VERSION};
    gi.complete = &Shim::complete;
    check(f.pw.table.complete(&gi, t, kActSpawn, m, f.pw.pending_key, f.step + 1, KILN_GATE_APPLIED, R"({"entity":"e:9.1"})", "") ==
              KILN_OK,
          "complete: answered");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.receipt(t) == R"({"entity":"e:9.1"})", "after complete: APPLIED with its receipt");
    const std::string rec = f.text(&ActionStore::records_json);
    check(has(rec, R"({"action":"pawnState.spawn","who":"spawner","calls":1,"noted":0,"refused":0,"pending":0,)"),
          "records: the answer is not another call; pending back to 0");
    check(has(rec, R"("outcome":"applied","arguments":{"at":[4,5,6],"count":2,"template":"game:wolf"},"receipt":{"entity":"e:9.1"})"),
          "records: the recent row answered in place");
    // an old API's immediate call (a generation-0 mod): noted, never queued, its numbers as today
    const KilnOwner old = f.mod("oldmedic");
    const size_t ran = f.pw.ran.size();
    f.pw.hp[2] += 10;  // what the old API did itself
    f.pw.table.noted(old, kActHeal, Pawns::key(2), f.step, R"({"amount":10})", R"({"health":80})", "Combat.Heal");
    f.turn();
    check(f.pw.ran.size() == ran && f.pw.hp[2] == 80, "a noted call runs no handler and changes nothing more");
    check(has(f.text(&ActionStore::records_json), R"({"action":"pawnState.heal","who":"oldmedic","calls":1,"noted":1,)"),
          "records: a noted call is counted for its mod");
    check(has(f.text(&ActionStore::records_json), R"("key":"e:2.1","who":"oldmedic","outcome":"applied","arguments":{"amount":10},"receipt":{"health":80},"reason":"","step":)"),
          "records: the noted call in the recent ring");
}

void test_bounds() {
    Fixture f;
    const KilnOwner m = f.mod("big");
    std::string huge = R"({"amount": 1, "silent": false})";
    huge.insert(1, std::string(70 * 1024, ' '));
    const uint64_t t = f.act(m, kActHeal, 1, huge);
    f.turn();
    // the core refuses a JSON text past 64 KiB at the call; the framework's own bound says why if one gets through
    check(t == 0 || has(res(*f.g, t).reason, "more than 64 KiB"), "arguments past 64 KiB: refused");
    KilnGateBindWrite bw{};
    bw.size = sizeof bw;
    bw.field = 1;
    bw.json = ks(huge);
    KilnGateResult out{};
    out.size = sizeof out;
    const KilnGateKey k1 = Pawns::key(1);
    f.pw.table.dispatch(&k1, &bw, &out);
    check(out.outcome == KILN_GATE_REFUSED && has(out.reason, "more than 64 KiB"), "the framework's bound: past 64 KiB refused");
    // the recent ring is bounded
    for (int i = 0; i < 300; ++i) f.act(m, kActKick, 1, R"({"why": "afk"})");
    f.turn();
    const std::string rec = f.text(&ActionStore::records_json);
    size_t rows = 0;
    for (size_t at = rec.find("\"ticket\":"); at != std::string::npos; at = rec.find("\"ticket\":", at + 1)) ++rows;
    check(rows == ActionStore::kRecent, "the recent ring keeps the last 256 calls (" + std::to_string(rows) + ")");
    check(has(rec, R"({"action":"pawnState.kick","who":"big","calls":300,)"), "counts keep every call");
}

// The catalog says which actions this build refuses (review of G10): an unproven action is listed with its state and
// reason, and a call of it is refused gate:unproven before any handler runs
void test_catalog_states() {
    Fixture f;
    Pawns locked;
    locked.build();
    locked.descs[3].mapping = KILN_REGISTRY_UNPROVEN;  // kick: no lab proof on this build
    locked.descs[3].reason = ks("gate:unproven: no lab proof of kick on this build");
    locked.kind.registry = ks("lockedPawnState");
    locked.kind.fields = locked.descs.data();
    locked.hp[1] = 50;
    check(f.g->register_kind(f.svc, &locked.kind, &locked.kind_id, &locked.first) == KILN_OK &&
              locked.table.attach(&kInternal, f.svc, locked.kind, locked.first) == KILN_OK,
          "a second kind with an unproven action registers");
    const std::string cat = f.text(&ActionStore::catalog_json);
    check(has(cat, R"("action":"pawnState.kick")") && has(cat, R"("receipt":{},"state":"proven","arguments")"),
          "catalog: a proven action says so");
    check(has(cat, R"("state":"unproven","reason":"gate:unproven: no lab proof of kick on this build")"),
          "catalog: an unproven action has its state and reason");
    KilnGateWrite w = wr(locked.table.field_of(kActKick), Pawns::key(1), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks(R"({"why": "afk"})");
    uint64_t t = 0;
    f.g->write(f.mod("bouncer"), &w, &t);
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_REFUSED && has(res(*f.g, t).reason, "gate:unproven") && locked.ran.empty(),
          "calling it: refused gate:unproven, no handler ran");
}

// The records keep each call's source label (review of G10, found by G9): an old API's noted call names the API it came
// through ("Combat.Heal"), a Gate call the label its mod gave
void test_records_keep_the_source() {
    Fixture f;
    const KilnOwner old = f.mod("oldmedic");
    f.pw.table.noted(old, kActHeal, Pawns::key(2), f.step, R"({"amount":10})", R"({"health":80})", "Combat.Heal");
    const KilnOwner m = f.mod("medic");
    KilnGateWrite w = wr(f.pw.table.field_of(kActHeal), Pawns::key(1), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks(R"({"amount": 5})");
    w.source = ks("medic bandage");
    uint64_t t = 0;
    f.g->write(m, &w, &t);
    f.turn();
    const std::string rec = f.text(&ActionStore::records_json);
    check(has(rec, R"("who":"oldmedic","outcome":"applied",)") && has(rec, R"("source":"Combat.Heal")"),
          "records: the noted call names the old API it came through");
    check(has(rec, R"("source":"medic bandage")"), "records: a Gate call keeps its mod's label");
}

// A handler that takes longer than the whole turn's budget (review of G10, found by G9: a spawn's template search ran 145
// ms inside the turn) is told once in kiln.log, and the records count it per (action, mod) with the longest time
void test_slow_handlers_are_named() {
    Fixture f;
    Pawns slow;
    slow.build();
    slow.kind.registry = ks("slowPawnState");
    slow.hp[1] = 50;
    slow.table.on(kActKick, [](void*, A::Call&) {
        const auto until = std::chrono::steady_clock::now() + std::chrono::milliseconds(3);
        while (std::chrono::steady_clock::now() < until) {
        }
    }, &slow);
    check(f.g->register_kind(f.svc, &slow.kind, &slow.kind_id, &slow.first) == KILN_OK &&
              slow.table.attach(&kInternal, f.svc, slow.kind, slow.first) == KILN_OK,
          "a kind with a slow handler registers");
    const KilnOwner m = f.mod("slowpoke");
    for (int i = 0; i < 2; ++i) {
        KilnGateWrite w = wr(slow.table.field_of(kActKick), Pawns::key(1), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.json = ks(R"({"why": "afk"})");
        uint64_t t = 0;
        f.g->write(m, &w, &t);
    }
    f.turn();
    f.turn();
    const std::string rec = f.text(&ActionStore::records_json);
    check(has(rec, R"({"action":"slowPawnState.kick","who":"slowpoke","calls":2,)") && has(rec, R"("slow":2,"maxUs":)"),
          "records: two calls past the turn's budget, with the longest");
    size_t told = 0;
    {
        std::lock_guard l(f.core.log_mu);
        for (const auto& line : f.core.log) told += line.find("slowPawnState.kick of slowpoke ran") != std::string::npos;
    }
    check(told == 1, "kiln.log names the slow action and its mod once");
}

// An action runs only with its kind's own key kind (review of G10, found by G15: the core checks key kinds for value
// writes, not for actions, so a write by field handle could carry any key): another kind's key, or an entity 0, is
// refused gate:no_key before any handler runs; a world-keyed kind takes a missing key as the world key
void test_actions_take_their_kinds_key() {
    Fixture f;
    const KilnOwner m = f.mod("keyless");
    auto call = [&](A::Table& table, uint32_t index, KilnGateKey key, const char* args) {
        KilnGateWrite w = wr(table.field_of(index), key, KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.json = ks(args);
        uint64_t t = 0;
        f.g->write(m, &w, &t);
        f.turn();
        return res(*f.g, t);
    };
    // an entity-keyed kind whose key_alive takes any key (as a binder of client things may): the framework checks the kind
    Pawns lax;
    lax.build();
    lax.kind.registry = ks("laxPawnState");
    lax.kind.key_alive = [](void*, const KilnGateKey*) -> int32_t { return 1; };
    check(f.g->register_kind(f.svc, &lax.kind, &lax.kind_id, &lax.first) == KILN_OK && lax.table.attach(&kInternal, f.svc, lax.kind, lax.first) == KILN_OK,
          "an entity kind with a lax key_alive registers");
    const KilnGateResult world = call(lax.table, kActKick, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 1, 0}, R"({"why": "afk"})");
    check(world.outcome == KILN_GATE_REFUSED && has(world.reason, "gate:no_key") && lax.ran.empty(),
          "an entity kind's action with another kind's key: refused gate:no_key, no handler ran");
    const KilnGateResult zero = call(lax.table, kActKick, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 0, 0}, R"({"why": "afk"})");
    check(zero.outcome == KILN_GATE_REFUSED && has(zero.reason, "gate:no_key") && lax.ran.empty(), "entity 0: refused gate:no_key");
    const KilnGateResult none = call(lax.table, kActKick, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_NONE, 0, 0}, R"({"why": "afk"})");
    check(none.outcome == KILN_GATE_REFUSED && has(none.reason, "gate:no_key") && lax.ran.empty(), "no key on an entity kind: refused gate:no_key");
    const KilnGateResult good = call(lax.table, kActKick, Pawns::key(1), R"({"why": "afk"})");
    check(good.outcome == KILN_GATE_APPLIED && lax.ran.size() == 1, "its own key kind runs");
    // a world-keyed kind: a missing key is the world key, an entity key is refused
    Pawns w;
    w.build();
    w.kind.registry = ks("worldPawnState");
    w.kind.key_kind = KILN_GATE_KEY_WORLD;
    w.kind.key_alive = [](void*, const KilnGateKey*) -> int32_t { return 1; };
    check(f.g->register_kind(f.svc, &w.kind, &w.kind_id, &w.first) == KILN_OK && w.table.attach(&kInternal, f.svc, w.kind, w.first) == KILN_OK,
          "a world-keyed kind registers");
    const KilnGateResult missing = call(w.table, kActKick, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_NONE, 0, 0}, R"({"why": "afk"})");
    check(missing.outcome == KILN_GATE_APPLIED && w.ran.size() == 1, "a world-keyed kind: a missing key is the world key (ran)");
    const KilnGateResult other = call(w.table, kActKick, Pawns::key(1), R"({"why": "afk"})");
    check(other.outcome == KILN_GATE_REFUSED && has(other.reason, "gate:no_key") && w.ran.size() == 1,
          "a world-keyed kind's action with an entity key: refused gate:no_key");
}

// A pending call answered with no reason at all (an empty string_view, whose data() is null): no memcpy from null (review
// of G10, found by G7 under UBSan; G7 passed "" as a workaround)
void test_complete_without_a_reason() {
    Fixture f;
    const KilnOwner m = f.mod("spawner");
    const uint64_t t = f.act(m, kActSpawn, 1, R"({"template": "game:wolf"})");
    f.turn();
    Shim::g = f.g.get();
    KilnGateInternalApi gi{};
    gi.header = {sizeof gi, KILN_GATE_INTERNAL_VERSION};
    gi.complete = &Shim::complete;
    check(f.pw.table.complete(&gi, t, kActSpawn, m, f.pw.pending_key, f.step + 1, KILN_GATE_APPLIED, R"({"entity":"e:9.1"})",
                              std::string_view{}) == KILN_OK,
          "complete with an empty reason (a null string_view)");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && res(*f.g, t).reason[0] == 0, "APPLIED, no reason");
}

// A pending call's answer after more than 256 other calls (the recent ring wrapped past it): still its answer, not another
// call (review of G10)
void test_pending_after_the_ring_wrapped() {
    Fixture f;
    const KilnOwner m = f.mod("spawner"), chatty = f.mod("chatty");
    const uint64_t t = f.act(m, kActSpawn, 1, R"({"template": "game:wolf", "at": [4, 5, 6], "count": 1})");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING, "the spawn is pending");
    for (int i = 0; i < 300; ++i)  // an old API's immediate calls meanwhile (chat lines, system switches...)
        f.pw.table.noted(chatty, kActHeal, Pawns::key(2), f.step, R"({"amount":1})", R"({"health":51})", "Combat.Heal");
    Shim::g = f.g.get();
    KilnGateInternalApi gi{};
    gi.header = {sizeof gi, KILN_GATE_INTERNAL_VERSION};
    gi.complete = &Shim::complete;
    check(f.pw.table.complete(&gi, t, kActSpawn, m, f.pw.pending_key, f.step + 3, KILN_GATE_APPLIED, R"({"entity":"e:9.1"})", "") == KILN_OK,
          "complete: answered three steps later");
    f.turn();
    const std::string rec = f.text(&ActionStore::records_json);
    check(has(rec, R"({"action":"pawnState.spawn","who":"spawner","calls":1,"noted":0,"refused":0,"pending":0,)"),
          "records: one call, no longer pending, after the ring wrapped: " +
              rec.substr(rec.find("pawnState.spawn") == std::string::npos ? 0 : rec.find("pawnState.spawn") - 11, 120));
    check(f.receipt(t) == R"({"entity":"e:9.1"})", "its receipt is kept");
}

}  // namespace

int main() {
    test_catalog();
    test_queued_calls();
    test_pending_and_noted();
    test_answer_reaches_both(true);
    test_answer_reaches_both(false);
    test_expiry_is_the_gates(true);
    test_expiry_is_the_gates(false);
    test_handler_answer_wins();
    test_open_bound();
    test_forgotten_call_still_answers();
    test_every_reader_agrees();
    test_two_answers_at_once();
    test_answer_the_store_cannot_place();
    test_bounds();
    test_pending_after_the_ring_wrapped();
    test_catalog_states();
    test_records_keep_the_source();
    test_slow_handlers_are_named();
    test_actions_take_their_kinds_key();
    test_complete_without_a_reason();
    return finish("gate_actions_test");
}
