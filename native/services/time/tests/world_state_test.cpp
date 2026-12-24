// SPDX-License-Identifier: MIT
// Host test of the Gate's worldState kind (lane G9): the hub (world_state.cpp) over the REAL Gate core
// (native/core/src/services/gate_core.cpp) and the real actions store (gate_actions_store.cpp), with fake parts standing in
// for kiln.time, kiln.settings and kiln.spawn: the binder fakes of DESIGN 10.4 (write, read, hold, the game's change
// journaled, release, revert, a stale value: drifted), an unserved part, an old API's note under its caller and its
// removal, inline holds (ARM/DISARM), actions with checked arguments and receipts, noted actions counted per mod, the
// world key's persistence and a joined client's write. Run by test-world-state.sh (ASan/UBSan).
#include "../../../core/tests/gate_test_support.h"

#include "../world_state.h"
#include "../../../core/src/services/gate_actions_store.h"

using namespace gt;
using kiln::gate::Gate;
using kiln::worldstate::Hub;

namespace {

Gate* g_gate = nullptr;
kiln::gate::ActionStore* g_store = nullptr;

// kiln.internal.gate over the test's Gate (what gate_service.cpp publishes in kiln-core.dll)
const KilnGateInternalApi kGateTable = {
    {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION},
    sizeof(KilnGateKindDesc),
    sizeof(KilnGateBindWrite),
    [](KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) { return g_gate->register_kind(s, d, k, f); },
    [](KilnOwner s, uint32_t k) { return g_gate->unregister_kind(s, k); },
    [](KilnOwner o, uint32_t f, const KilnGateKey* k, const KilnContentValue* b, const KilnContentValue* a, uint32_t kind,
       KilnStr src) { return g_gate->note(o, f, k, b, a, kind, src); },
    [](uint32_t f, const KilnGateKey* k, const KilnContentValue* now, KilnStr who) { return g_gate->foreign(f, k, now, who); },
    [](KilnOwner o, KilnGateOwnerInfo* out) { return g_gate->owner_info(o, out); },
    [](uint64_t t, const KilnGateResult* r) { return g_gate->complete(t, r); },
    [](uint32_t k, uint64_t s) { return g_gate->run_holds(k, s); },
    [](KilnStr j) { return g_gate->set_mod_order(j); },
    [](uint32_t f, uint32_t m, KilnStr why) { return g_gate->set_mapping(f, m, why); },
    [](KilnOwner s, const KilnGateRawBackend* b) { return g_gate->register_raw(s, b); },
    [](KilnOwner s, const KilnGateFrameBackend* b) { return g_gate->register_frame(s, b); },
    [](KilnStr m, uint32_t p) { return g_gate->mod_reload(m, p); },
};
const KilnGateActionsInternalApi kActionsTable = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) { return g_store->record(r); },
};

// ---- fake parts ----
struct Clock {  // kiln.time's part: timeOfDay (s) and timeScale (inline pin)
    double tod = 21600, scale = 1;
    bool armed = false;
    double armed_at = -1;
    int arms = 0, disarms = 0, writes = 0;
    std::vector<uint32_t> binds;
};
struct Settings {  // kiln.settings' part
    std::map<std::string, double> v{{"settings.enemyDamageFactor", 1}, {"settings.pacifyAllEnemies", 0}};
    std::map<uint32_t, std::string> ids;
    std::vector<KilnOwner> write_owners;
    int writes = 0;
};
struct Spawner {  // kiln.spawn's part: spawn and destroy
    std::vector<std::string> ran;
    uint64_t next = 4711;
};

KilnContentValue cvf(double f) {
    KilnContentValue v = vf(f);
    v.i = static_cast<int64_t>(f);
    return v;
}
double val(const KilnContentValue& v) { return v.type == KILN_CV_FLOAT ? v.f : static_cast<double>(v.i); }

KilnWorldStatePart clock_part(Clock* c, const char* prefix) {
    KilnWorldStatePart p{};
    p.size = sizeof p;
    p.prefix = ks(prefix);
    p.label = ks("kiln.time");
    p.user = c;
    p.bind = [](void*, KilnStr f, uint32_t* id) -> KilnResult {
        const std::string n(f.ptr, f.len);
        if (n == "timeOfDay") *id = 1;
        else if (n == "timeScale") *id = 2;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    p.read = [](void* u, uint32_t id, KilnContentValue* out) -> KilnResult {
        auto* c = static_cast<Clock*>(u);
        *out = cvf(id == 1 ? c->tod : c->scale);
        return KILN_OK;
    };
    p.write = [](void* u, uint32_t id, const KilnGateBindWrite* w, KilnGateResult* out) -> KilnResult {
        auto* c = static_cast<Clock*>(u);
        c->binds.push_back(w->bind);
        if (id == 2 && w->bind == KILN_GATE_BIND_ARM) {
            c->armed = true, c->armed_at = val(w->value), c->scale = val(w->value), ++c->arms;
        } else if (id == 2 && w->bind == KILN_GATE_BIND_DISARM) {
            c->armed = false, ++c->disarms;
        } else if (id == 1) {
            c->tod = val(w->value), ++c->writes;
        } else {
            c->scale = val(w->value), ++c->writes;
        }
        out->outcome = KILN_GATE_APPLIED;
        return KILN_OK;
    };
    return p;
}

KilnWorldStatePart settings_part(Settings* s) {
    KilnWorldStatePart p{};
    p.size = sizeof p;
    p.prefix = ks("settings.");
    p.label = ks("kiln.settings");
    p.user = s;
    p.bind = [](void* u, KilnStr f, uint32_t* id) -> KilnResult {
        auto* s = static_cast<Settings*>(u);
        const std::string n(f.ptr, f.len);
        if (!s->v.count(n)) return KILN_ERR_NOT_FOUND;  // a setting this build does not have stays unserved
        *id = static_cast<uint32_t>(s->ids.size() + 1);
        s->ids[*id] = n;
        return KILN_OK;
    };
    p.read = [](void* u, uint32_t id, KilnContentValue* out) -> KilnResult {
        auto* s = static_cast<Settings*>(u);
        *out = cvf(s->v[s->ids[id]]);
        return KILN_OK;
    };
    p.write = [](void* u, uint32_t id, const KilnGateBindWrite* w, KilnGateResult* out) -> KilnResult {
        auto* s = static_cast<Settings*>(u);
        s->v[s->ids[id]] = val(w->value);
        s->write_owners.push_back(w->owner);
        ++s->writes;
        out->outcome = KILN_GATE_APPLIED;
        return KILN_OK;
    };
    return p;
}

KilnWorldStatePart spawn_part(Spawner* s, const char* prefix) {
    KilnWorldStatePart p{};
    p.size = sizeof p;
    p.prefix = ks(prefix);
    p.label = ks("kiln.spawn");
    p.user = s;
    p.bind = [](void*, KilnStr f, uint32_t* id) -> KilnResult {
        const std::string n(f.ptr, f.len);
        if (n == "spawn") *id = 1;
        else if (n == "destroy") *id = 2;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    p.read = [](void*, uint32_t, KilnContentValue*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    p.write = [](void*, uint32_t, const KilnGateBindWrite*, KilnGateResult* out) -> KilnResult {
        out->outcome = KILN_GATE_REFUSED;
        return KILN_OK;
    };
    p.action = [](void* u, uint32_t id, const KilnGateBindWrite* w, char* receipt, size_t cap, KilnGateResult* out) -> KilnResult {
        auto* s = static_cast<Spawner*>(u);
        s->ran.push_back(std::string(id == 1 ? "spawn " : "destroy ") + std::string(w->json.ptr, w->json.len));
        if (id == 1) {
            std::snprintf(receipt, cap, "{\"entity\":\"e:%llu.1\"}", static_cast<unsigned long long>(s->next++));
            out->outcome = KILN_GATE_APPLIED;
        } else {
            out->outcome = KILN_GATE_REFUSED;
            std::snprintf(out->reason, sizeof out->reason, "gate:no_key: no such entity");
        }
        return KILN_OK;
    };
    return p;
}

const KilnGateKey kWorldKey{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0};

struct Fixture {
    Core core;
    std::unique_ptr<Gate> g;
    std::unique_ptr<kiln::gate::ActionStore> store;
    std::unique_ptr<Hub> hub;
    KilnOwner time_svc = 0, settings_svc = 0, spawn_svc = 0;
    uint64_t step = 0;
    explicit Fixture(bool start = true) {
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env(), kiln::gate::Config());
        core.gate = g.get();
        g_gate = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            const KilnResult rc = static_cast<Fixture*>(u)->g->owner_info(o, &info);
            return rc == KILN_OK || rc == KILN_ERR_REVOKED ? std::string(info.label) : std::string();
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view f) { return static_cast<Fixture*>(u)->g->field_by_name(r, f); };
        env.now_us = [](void*) -> uint64_t { return 1000; };
        env.log = [](void*, int, const char*) {};
        store = std::make_unique<kiln::gate::ActionStore>(env);
        g_store = store.get();
        time_svc = core.make("service:kiln-time");
        settings_svc = core.make("service:kiln-settings");
        spawn_svc = core.make("service:kiln-spawn");
        hub = std::make_unique<Hub>();
        if (start) check(hub->start(&kGateTable, &kActionsTable, time_svc) == KILN_OK, "the hub registers the worldState kind");
    }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
    uint32_t handle(const std::string& name) {
        KilnGateField f{};
        f.size = sizeof f;
        KilnGateKey k{};
        return g->resolve(ks("worldState[world]." + name), &f, &k) == KILN_OK ? f.id : 0;
    }
    uint64_t write(KilnOwner o, const std::string& name, KilnContentValue v, uint32_t op = KILN_GATE_OP_SET) {
        KilnGateWrite w = wr(handle(name), kWorldKey, v, op);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    uint64_t act(KilnOwner o, const std::string& name, const std::string& args) {
        KilnGateWrite w = wr(handle(name), kWorldKey, KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.json = ks(args);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    KilnHandle pin(KilnOwner o, const std::string& name, KilnContentValue v, uint32_t kind = KILN_GATE_PIN) {
        KilnGateHold h = hd(handle(name), kWorldKey, kind, v, v);
        KilnHandle out = 0;
        uint64_t t = 0;
        return g->hold(o, &h, &out, &t) == KILN_OK ? out : 0;
    }
    double read(const std::string& name) {
        KilnContentValue v{};
        return g->read(time_svc, handle(name), &kWorldKey, &v) == KILN_OK ? val(v) : -999;
    }
};

void test_kind() {
    Fixture f;
    check(f.hub->field_count() == 71, "71 fields: 60 values and 11 actions (spawn, destroy, build, terrain; zone, spawnRule, offer, inject, craft, collect, craftSource)");
    check(f.handle("timeOfDay") && f.handle("settings.enemyDamageFactor") && f.handle("weather.layer8") && f.handle("flameLevel") &&
              f.handle("spawn") && f.handle("terrain"),
          "every schema field resolves as worldState[world].<field>");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey key{};
    check(f.g->resolve(ks("worldState[world].timeScale"), &fd, &key) == KILN_OK && key.kind == KILN_GATE_KEY_WORLD &&
              fd.space == KILN_GATE_SPACE_INST && fd.cadence == KILN_GATE_CADENCE_INLINE && (fd.holds & (1u << KILN_GATE_PIN)),
          "timeScale: an instance field of key world, pinned inline");
    check(f.g->resolve(ks("worldState[moon].timeOfDay"), &fd, &key) != KILN_OK, "one key: the running world");
    check(f.hub->field("settings.pacifyAllEnemies") == f.hub->field("settings.pacifyAllEnemies") &&
              f.hub->gate_field(f.hub->field("timeOfDay") - 1) == f.handle("timeOfDay"),
          "the hub's field indexes map to the Gate's handles");
    Hub again;
    check(again.start(nullptr, nullptr, f.time_svc) == KILN_ERR_UNAVAILABLE, "no Gate: the kind is not there (and no crash)");
    char buf[32];
    size_t len = 0;
    KilnGateKey back{};
    check(Hub::persist_key(nullptr, &kWorldKey, buf, sizeof buf, &len) == KILN_OK && std::string(buf, len) == "world" &&
              Hub::match_key(nullptr, ks("world"), &back) == KILN_OK && back.kind == KILN_GATE_KEY_WORLD &&
              Hub::match_key(nullptr, ks("e:1.2"), &back) == KILN_ERR_NOT_FOUND,
          "the saved key is \"world\" and matches back (G1b's gate/ bundle)");
}

void test_unserved() {
    Fixture f;
    KilnOwner mod = f.core.make("mod:hard-mode");
    const uint64_t t = f.write(mod, "settings.enemyDamageFactor", vf(2));
    f.turn();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:no_binder") && has(r.reason, "kiln.settings"),
          "a field no part serves: refused (gate:unmapped: gate:no_binder) naming kiln.settings");
    const uint64_t a = f.act(mod, "spawn", R"({"template":"Wolf","position":[1,2,3]})");
    f.turn();
    const KilnGateResult ra = res(*f.g, a);
    check(ra.outcome == KILN_GATE_REFUSED && has(ra.reason, "kiln.spawn"), "an action no part serves: gate:no_binder naming kiln.spawn");
}

void test_clock_transaction() {
    Fixture f;
    struct HeldClock {
        int64_t absolute = 2 * 86400 + 7200;
        double scale = 2;
        bool legacy_hold = true;
        int forward_writes = 0;
    } clock;
    auto p = clock_part(nullptr, "timeOfDay");
    p.user = &clock;
    p.read = [](void* u, uint32_t id, KilnContentValue* v) -> KilnResult {
        const auto& c = *static_cast<HeldClock*>(u);
        *v = cvf(id == 1 ? static_cast<double>(c.absolute % 86400) : c.scale);
        return KILN_OK;
    };
    p.write = [](void* u, uint32_t id, const KilnGateBindWrite* w, KilnGateResult* out) -> KilnResult {
        auto& c = *static_cast<HeldClock*>(u);
        if (id == 1) {
            out->before = vi(c.absolute);  // the time binder's exact undo value
            if (w->bind == KILN_GATE_BIND_REVERT && w->value.type == KILN_CV_INT) {
                c.absolute = w->value.i;
            } else {
                const auto seconds = static_cast<int64_t>(val(w->value));
                c.absolute += (seconds - c.absolute % 86400 + 86400) % 86400;
                ++c.forward_writes;
            }
        } else if (w->bind == KILN_GATE_BIND_REVERT) {
            c.legacy_hold = false;
        } else if (c.legacy_hold) {
            out->outcome = KILN_GATE_CLAMPED;
            out->after = cvf(c.scale);
        }
        return KILN_OK;
    };
    KilnHandle part = 0;
    check(f.hub->attach(f.time_svc, &p, &part) == KILN_OK, "time of day is attached");
    p.prefix = ks("timeScale");
    check(f.hub->attach(f.time_svc, &p, &part) == KILN_OK, "time scale is attached");
    Creatures cr;
    cr.add(*f.g, f.time_svc);
    cr.spawn(1);
    cr.refuse_key = 1;
    const KilnOwner mod = f.core.make("mod:clock");
    const int64_t original = clock.absolute;
    for (double speed : {2.0, 3.0}) {
        uint64_t txn = 0, t = 0;
        f.g->txn_begin(mod, &txn);
        for (KilnGateWrite w : {wr(f.handle("timeScale"), kWorldKey, vf(speed)),
                                wr(f.handle("timeOfDay"), kWorldKey, vf(21600)),
                                wr(cr.field(0), Creatures::key(1), vi(101))}) {
            w.txn = txn;
            f.g->write(mod, &w, &t);
        }
        f.g->txn_commit(mod, txn, &t);
        f.turn();
        check(res(*f.g, t).outcome == KILN_GATE_REFUSED, "clock transaction refuses its failed member");
        check(clock.legacy_hold, "clock rollback preserves an older mod's speed hold");
        check(clock.absolute == original, "clock rollback preserves absolute time across a forward hour change");
    }
    check(clock.forward_writes == 2, "both clock writes went through the binder before the later refusal");
}

void test_once_and_read() {
    Fixture f;
    Clock c;
    Settings s;
    KilnWorldStatePart tp = clock_part(&c, "timeOfDay"), sp = clock_part(&c, "timeScale"), st = settings_part(&s);
    KilnHandle h1 = 0, h2 = 0, h3 = 0;
    check(f.hub->attach(f.time_svc, &tp, &h1) == KILN_OK && f.hub->attach(f.time_svc, &sp, &h2) == KILN_OK &&
              f.hub->attach(f.settings_svc, &st, &h3) == KILN_OK,
          "kiln.time and kiln.settings attach their parts");
    KilnHandle dup = 0;
    check(f.hub->attach(f.spawn_svc, &st, &dup) == KILN_ERR_INVALID_ARGUMENT, "a served field cannot be taken by another part");
    check(s.ids.size() == 2, "a setting the part does not have stays unserved (bind refused it)");
    KilnOwner mod = f.core.make("mod:hard-mode");
    const uint64_t t = f.write(mod, "settings.enemyDamageFactor", vf(3));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && s.v["settings.enemyDamageFactor"] == 3 && s.write_owners.back() == mod,
          "a ONCE write reaches kiln.settings at the turn, with the writer's owner (its difficulty bound)");
    check(f.read("settings.enemyDamageFactor") == 3, "read through the Gate: the live value");
    const std::string j = journal(*f.g, "worldState[world].settings.enemyDamageFactor");
    check(has(j, "hard-mode"), "the journal names the mod");
    const uint64_t later = f.write(mod, "timeOfDay", vf(3600), KILN_GATE_OP_ADD);
    f.turn();
    check(res(*f.g, later).outcome == KILN_GATE_APPLIED && c.tod == 21600 + 3600, "a relative write adds to the value at the turn");
    const uint64_t un = f.write(mod, "settings.pacifyAllEnemies", vb(true));
    f.turn();
    check(res(*f.g, un).outcome == KILN_GATE_APPLIED && s.v["settings.pacifyAllEnemies"] == 1, "a bool setting");
    check(f.hub->detach(f.spawn_svc, h3) == KILN_ERR_NOT_FOUND && f.hub->detach(f.settings_svc, h3) == KILN_OK,
          "only the part's own service detaches it");
    const uint64_t gone = f.write(mod, "settings.enemyDamageFactor", vf(4));
    f.turn();
    const KilnGateResult rg = res(*f.g, gone);
    check(rg.outcome == KILN_GATE_REFUSED && s.v["settings.enemyDamageFactor"] == 3, "detached: unserved again");
    const uint64_t ro = f.write(mod, "dayLength", vf(60));
    f.turn();
    check(res(*f.g, ro).outcome == KILN_GATE_REFUSED, "dayLength is read-only (write settings.dayTimeDuration)");
}

void test_holds() {
    Fixture f;
    Clock c;
    Settings s;
    KilnWorldStatePart sp = clock_part(&c, "timeScale"), st = settings_part(&s);
    KilnHandle h = 0;
    f.hub->attach(f.time_svc, &sp, &h);
    f.hub->attach(f.settings_svc, &st, &h);
    KilnOwner mod = f.core.make("mod:hard-mode");
    const KilnHandle pin = f.pin(mod, "settings.enemyDamageFactor", vf(2.5));
    f.turn();
    check(pin && s.v["settings.enemyDamageFactor"] == 2.5, "a pin of a setting applies at the next turn");
    s.v["settings.enemyDamageFactor"] = 1;  // the game's admin menu changes it
    f.turn();
    check(s.v["settings.enemyDamageFactor"] == 2.5, "the step hold puts it back at the next turn");
    check(has(journal(*f.g, "worldState[world].settings.enemyDamageFactor"), "game"), "the game's change is in the journal");
    check(f.g->release(mod, pin, KILN_GATE_REMOVAL_DEFAULT) == KILN_OK, "release");
    f.turn();
    check(s.v["settings.enemyDamageFactor"] == 1, "released: the value beneath the pin (the game's last change) comes back");
    // the clock's speed: an inline pin is ARMed in the part, DISARMed at release
    const KilnHandle sp0 = f.pin(mod, "timeScale", vf(0));
    f.turn();
    check(sp0 && c.armed && c.armed_at == 0 && c.arms == 1, "a pin of timeScale arms kiln.time's inline hold at 0");
    KilnOwner other = f.core.make("mod:fast-nights");
    const uint64_t once = f.write(other, "timeScale", vf(5));
    f.turn();
    const KilnGateResult ro = res(*f.g, once);
    check(ro.outcome == KILN_GATE_CLAMPED && c.scale == 0, "a write under the pin is clamped to it (holds above writes)");
    f.g->release(mod, sp0, KILN_GATE_REMOVAL_DEFAULT);
    f.turn();
    check(!c.armed && c.disarms == 1, "released: disarmed");
}

void test_note_and_removal() {
    Fixture f;
    Clock c;
    Settings s;
    KilnWorldStatePart st = settings_part(&s), sp = clock_part(&c, "timeScale");
    KilnHandle h = 0;
    f.hub->attach(f.settings_svc, &st, &h);
    f.hub->attach(f.time_svc, &sp, &h);
    // an old mod's Settings.Set: kiln.settings writes at once (byte for byte as before) and tells the journal who
    KilnOwner old = f.core.make("mod:old-settings");
    s.v["settings.enemyDamageFactor"] = 4;
    const KilnContentValue before = vf(1), after = vf(4);
    check(f.hub->note(old, f.hub->field("settings.enemyDamageFactor"), &before, &after, KILN_GATE_ONCE, ks("Settings.Set")) == KILN_OK,
          "a part notes an old API's write under its caller");
    f.turn();
    check(has(journal(*f.g, "worldState[world].settings.enemyDamageFactor"), "old-settings"), "the journal names the old mod");
    check(s.writes == 0, "a note writes nothing (the old API already wrote)");
    f.core.revoke(old);  // the mod is removed
    f.turn();
    f.turn();
    check(s.v["settings.enemyDamageFactor"] == 1 && s.writes == 1, "removed: its value is reverted (the field still held it)");
    check(has(report(*f.g), "reverted"), "the report says reverted");
    // a second old mod: the game changed the value after it, so nothing is reverted (drifted)
    KilnOwner old2 = f.core.make("mod:old-speed");
    const KilnContentValue b2 = vf(1), a2 = vf(3);
    c.scale = 3;
    f.hub->note(old2, f.hub->field("timeScale"), &b2, &a2, KILN_GATE_ONCE, ks("Time.SetSpeed"));
    f.turn();
    c.scale = 2;  // players slept: the game's own speed
    f.core.revoke(old2);
    f.turn();
    f.turn();
    check(c.scale == 2, "removed after the game changed it: kept (drifted), never overwritten");
    check(has(report(*f.g), "drifted"), "the report says drifted");
    const KilnContentValue now = vf(7);
    check(f.hub->foreign(f.hub->field("timeScale"), &now, ks("game")) == KILN_OK, "foreign() reaches the Gate");
    check(f.hub->note(old, 0, &before, &after, KILN_GATE_ONCE, ks("x")) == KILN_ERR_INVALID_ARGUMENT, "note of no field: refused");
    Fixture cold(false);
    check(cold.hub->note(old, 1, &before, &after, KILN_GATE_ONCE, ks("x")) == KILN_ERR_UNAVAILABLE, "no kind: a note is dropped quietly");
}

void test_actions() {
    Fixture f;
    Spawner sp;
    KilnWorldStatePart a = spawn_part(&sp, "spawn"), d = spawn_part(&sp, "destroy");
    KilnHandle h = 0;
    check(f.hub->attach(f.spawn_svc, &a, &h) == KILN_OK && f.hub->attach(f.spawn_svc, &d, &h) == KILN_OK, "kiln.spawn attaches its actions");
    KilnOwner mod = f.core.make("mod:raids");
    const uint64_t t = f.act(mod, "spawn", R"({"template":"Enemy_Wolf","position":[10,20,30],"level":5})");
    f.turn();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_APPLIED && sp.ran.size() == 1 && has(sp.ran[0], "Enemy_Wolf"), "spawn runs in the part at the turn");
    size_t len = 0;
    std::string receipt(256, '\0');
    check(f.store->receipt_json(t, receipt.data(), receipt.size(), &len) == KILN_OK && has(receipt, "e:4711.1"),
          "the receipt names the new entity");
    const uint64_t bad = f.act(mod, "spawn", R"({"position":[1,2,3]})");
    const uint64_t extra = f.act(mod, "spawn", R"({"template":"Wolf","position":[1,2,3],"colour":"red"})");
    f.turn();
    check(res(*f.g, bad).outcome == KILN_GATE_REFUSED && has(res(*f.g, extra).reason, "colour") && sp.ran.size() == 1,
          "arguments are checked against the schema before the part runs (required, unknown)");
    const uint64_t no = f.act(mod, "destroy", R"({"entity":"e:9.1"})");
    f.turn();
    check(res(*f.g, no).outcome == KILN_GATE_REFUSED && has(res(*f.g, no).reason, "gate:no_key"), "a refusal keeps the part's reason");
    // an old API's immediate spawn (Spawn.Spawn): noted, counted per (action, mod), nothing queued
    KilnOwner old = f.core.make("mod:old-raids");
    check(f.hub->noted(old, f.hub->field("spawn"), ks(R"({"template":"Enemy_Wolf"})"), ks(R"({"entity":"e:12.1"})"), ks("Spawn.Spawn")) == KILN_OK,
          "noted: an old API's spawn");
    f.turn();
    std::string rec(8192, '\0');
    f.store->records_json(rec.data(), rec.size(), &len);
    rec.resize(len);
    check(has(rec, R"("who":"old-raids","calls":1,"noted":1)") && sp.ran.size() == 2, "the records name the old mod; the part did not run again");
    check(f.hub->noted(old, f.hub->field("timeOfDay"), ks("{}"), ks("{}"), ks("x")) == KILN_ERR_INVALID_ARGUMENT,
          "noted() takes action fields only");
}

void test_client() {
    Fixture f;
    f.core.side = KILN_SIDE_CLIENT;
    f.core.worlds[KILN_WORLD_SERVER] = false;
    f.core.worlds[KILN_WORLD_CLIENT] = true;
    Clock c;
    KilnWorldStatePart tp = clock_part(&c, "timeOfDay");
    KilnHandle h = 0;
    f.hub->attach(f.time_svc, &tp, &h);
    KilnOwner mod = f.core.make("mod:client-mod");
    const uint64_t t = f.write(mod, "timeOfDay", vf(43200));
    f.turn();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:server_owned") && c.writes == 0,
          "a joined client's write: refused gate:server_owned (no request channel, no accepting mod), nothing written");
}

// The per-step cost through the hub (DESIGN 9.1): the seven number settings of the fake part pinned (step holds; the bool takes a pin of true or false only), and an idle turn.
void test_cost() {
    Fixture f;
    Settings s;
    for (const char* n : {"settings.playerHealthFactor", "settings.playerManaFactor", "settings.playerStaminaFactor",
                          "settings.enemyHealthFactor", "settings.bossDamageFactor", "settings.threatBonus"})
        s.v[n] = 1;
    KilnWorldStatePart st = settings_part(&s);
    KilnHandle h = 0;
    f.hub->attach(f.settings_svc, &st, &h);
    KilnOwner mod = f.core.make("mod:hard-mode");
    using clk = std::chrono::steady_clock;
    auto t0 = clk::now();
    for (int i = 0; i < 2000; ++i) f.turn();
    const double idle = std::chrono::duration<double, std::micro>(clk::now() - t0).count() / 2000;
    int pins = 0;
    for (const auto& kv : s.v) pins += f.pin(mod, kv.first, vf(1.5)) ? 1 : 0;
    f.turn();
    t0 = clk::now();
    for (int i = 0; i < 2000; ++i) f.turn();
    const double held = std::chrono::duration<double, std::micro>(clk::now() - t0).count() / 2000;
    std::printf("  cost: idle turn %.2f us; %d settings pinned (step holds through the hub) %.2f us per turn (ASan build)\n", idle,
                pins, held);
    check(pins == 7 && held < 1500, "the per-step cost of " + std::to_string(pins) + " held settings stays inside the hold budget");
}

// A float32 game value reads back as its shortest decimal: a hold of 1.7 is not a change every step (lab hold2: 145 game
// changes of a 1.7 pin before this)
void test_float_values() {
    check(kiln_worldstate_float_value(1.7f) == 1.7 && kiln_worldstate_float_value(0.25f) == 0.25 &&
              kiln_worldstate_float_value(3.0f) == 3.0 && kiln_worldstate_float_value(1000.0f) == 1000.0,
          "float32 factors read back as the decimals mods write (1.7, 0.25, 3, 1000)");
    const float third = 1.0f / 3.0f;
    check(static_cast<float>(kiln_worldstate_float_value(third)) == third, "and every float32 round-trips");
}

// An optional argument sent as null is left out (G10's parse() takes null as "not given", GateActions.Of may send it):
// the part gets the checked arguments without it. The parts read them with nlohmann's value(), which throws on a null
// member, and a throw inside the Gate turn marks the whole worldState kind failed (every field gate:no_binder).
void test_action_nulls() {
    Fixture f;
    Spawner sp;
    KilnWorldStatePart a = spawn_part(&sp, "spawn");
    KilnHandle h = 0;
    f.hub->attach(f.spawn_svc, &a, &h);
    KilnOwner mod = f.core.make("mod:raids");
    const uint64_t t = f.act(mod, "spawn", R"({"template":"Enemy_Wolf","position":[1,2,3],"yaw":null,"level":null,"tag":null})");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && sp.ran.size() == 1, "a spawn with null optional arguments runs");
    check(sp.ran.size() == 1 && !has(sp.ran[0], "null") && !has(sp.ran[0], "level") && has(sp.ran[0], "Enemy_Wolf"),
          "the part gets the arguments without the null ones (" + (sp.ran.empty() ? std::string() : sp.ran[0]) + ")");
}

// An old member's call without an owner (kiln.spawn's spawn, kiln.build's write: "the members above count under kiln.spawn
// itself", kiln_spawn.h) counts under the service whose part serves the field, not under kiln-time (the hub's own owner).
void test_ownerless_calls() {
    Fixture f;
    Spawner sp;
    Settings s;
    KilnWorldStatePart a = spawn_part(&sp, "spawn"), st = settings_part(&s);
    KilnHandle h = 0;
    f.hub->attach(f.spawn_svc, &a, &h);
    f.hub->attach(f.settings_svc, &st, &h);
    check(f.hub->noted(0, f.hub->field("spawn"), ks(R"({"template":"Enemy_Wolf"})"), ks(R"({"entity":"e:12"})"),
                       ks("kiln.spawn spawn (a caller without an owner)")) == KILN_OK,
          "an ownerless old spawn is noted");
    f.turn();
    std::string rec(8192, '\0');
    size_t len = 0;
    f.store->records_json(rec.data(), rec.size(), &len);
    rec.resize(len);
    check(has(rec, R"("who":"kiln.spawn")") && !has(rec, R"("who":"kiln.time")"), "it counts under kiln.spawn, whose part serves spawn: " + rec.substr(0, 160));
    const KilnContentValue before = vf(1), after = vf(2);
    f.hub->note(0, f.hub->field("settings.enemyDamageFactor"), &before, &after, KILN_GATE_ONCE, ks("Settings.Set"));
    f.turn();
    const std::string j = journal(*f.g, "worldState[world].settings.enemyDamageFactor");
    check(has(j, R"("who":"kiln.settings")") && !has(j, R"("who":"kiln.time")"), "an ownerless setting's note is kiln.settings': " + j.substr(0, 160));
}

// A spawn's level is checked where the Gate checks arguments: kiln.spawn refuses a level over 1000 (do_spawn), so the schema
// says 0..1000 and a level over it never reaches the part (it was 0..65535: refused later as "the spawn failed").
void test_spawn_level_range() {
    Fixture f;
    Spawner sp;
    KilnWorldStatePart a = spawn_part(&sp, "spawn");
    KilnHandle h = 0;
    f.hub->attach(f.spawn_svc, &a, &h);
    KilnOwner mod = f.core.make("mod:raids");
    const uint64_t hi = f.act(mod, "spawn", R"({"template":"Enemy_Wolf","position":[1,2,3],"level":1001})");
    const uint64_t ok = f.act(mod, "spawn", R"({"template":"Enemy_Wolf","position":[1,2,3],"level":1000})");
    f.turn();
    const KilnGateResult r = res(*f.g, hi);
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range") && has(r.reason, "level") && sp.ran.size() == 1 &&
              res(*f.g, ok).outcome == KILN_GATE_APPLIED,
          std::string("a level over 1000 is refused by the argument check, 1000 runs: ") + r.reason);
}

void test_restore_settings_after_attach() {
    Fixture f;
    Settings s;
    kiln::gate::Record rec{};
    rec.world_kind = KILN_WORLD_SERVER;
    rec.field = f.handle("settings.enemyDamageFactor");
    rec.registry = "worldState";
    rec.field_name = "settings.enemyDamageFactor";
    rec.mod = "hard-mode";
    rec.hold = true;
    rec.hold_kind = KILN_GATE_PIN;
    rec.lo = rec.hi = vf(2.5);
    rec.base = vf(1.0);
    rec.last = vf(2.5);
    rec.key = kWorldKey;
    std::string why;
    check(f.g->restore(rec, &why) == KILN_ERR_UNAVAILABLE && has(why, "gate:no_binder"),
          "settings restore before kiln.settings attaches is refused as gate:no_binder (" + why + ")");
    KilnWorldStatePart st = settings_part(&s);
    KilnHandle h = 0;
    check(f.hub->attach(f.settings_svc, &st, &h) == KILN_OK, "kiln.settings attaches in on_ready");
    why.clear();
    check(f.g->restore(rec, &why) == KILN_OK, "settings restore succeeds once kiln.settings attached (" + why + ")");
    f.turn();
    check(s.v["settings.enemyDamageFactor"] == 2.5, "restored 33.x worldState.settings pin applies at first turn");
}

}  // namespace

int main() {
    test_kind();
    test_unserved();
    test_clock_transaction();
    test_once_and_read();
    test_holds();
    test_note_and_removal();
    test_actions();
    test_client();
    test_cost();
    test_float_values();
    test_action_nulls();
    test_ownerless_calls();
    test_spawn_level_range();
    test_restore_settings_after_attach();
    return finish("world_state_test");
}
