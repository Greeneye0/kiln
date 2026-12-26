// SPDX-License-Identifier: MIT
// Host test of localPlayer.input on the Gate (v1-gate-local) on the REAL Gate core (src/services/gate_core.cpp), the real
// actions store (src/services/gate_actions_store.cpp) and the real kiln.client.game_input (src/services/client_game_input.cpp)
// over a fake game record, with the binder as the client registers it (src/services/client_gate_input.h):
//  - the catalog advertises input as pending with its arguments and receipt, and a request is pending first and completed
//    by the game's decision (the advertised flag against the actual completion);
//  - production keeps it unproven (gate:unproven with its reason, no play made); a test activation runs the binder;
//  - the mapper's refusals for what the schema cannot say, and the key-only request's;
//  - press, hold and release (a release finds its hold across whileUnfocused), select, selectAmmo, a refused-at-once step;
//  - a release always finishes its hold: with the play's 16 steps full (each hold keeps one), with the service's 64
//    subscriptions full (a release makes no play), after the owner is revoked, after the client session ended, and after
//    the Gate's result keep time read the hold UNCERTAIN;
//  - lost focus ends a hold; one play per (owner, whileUnfocused), ended when idle; a done that comes while its request's
//    handler still runs is answered by that handler; a play that ended under the binder is replaced once.
// Run by test-client-gate-input.sh (ASan/UBSan).
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <memory>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "gate_test_support.h"
#include "../src/gate_schema.g.h"
#include "../src/services/client_game_input.h"
#include "../src/services/client_gate.h"
#include "../src/services/client_gate_input.h"
#include "../src/services/gate_actions_store.h"

namespace {
using namespace gt;
namespace cg = kiln::clientgate;
namespace ci = kiln::clientgate::input;
namespace gs = kiln::gate::schema;
namespace gi = kiln::game_input;
namespace A = kiln::gate::actions;

bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }
size_t count_of(const std::string& s, const std::string& part) {
    size_t n = 0;
    for (size_t at = s.find(part); at != std::string::npos; at = s.find(part, at + part.size())) ++n;
    return n;
}

// ---- the Gate, as client_gate_test.cpp has it, with complete() for pending results ----
kiln::gate::Gate* g_real = nullptr;
kiln::gate::ActionStore* g_store = nullptr;
KilnResult KILN_CALL t_register_kind(KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) { return g_real->register_kind(s, d, k, f); }
KilnResult KILN_CALL t_unregister_kind(KilnOwner s, uint32_t k) { return g_real->unregister_kind(s, k); }
KilnResult KILN_CALL t_complete(uint64_t ticket, const KilnGateResult* r) { return g_real->complete(ticket, r); }
KilnGateInternalApi g_internal = [] {
    KilnGateInternalApi t{};
    t.header = {sizeof t, KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = &t_register_kind;
    t.unregister_kind = &t_unregister_kind;
    t.complete = &t_complete;
    return t;
}();
const KilnGateInternalApi* internal() { return g_real ? &g_internal : nullptr; }
void (*on_pending_record)() = nullptr;
bool before_record = false;
const KilnGateActionsInternalApi kActionsInternal = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult {
        const auto hook = r->outcome == KILN_GATE_PENDING ? on_pending_record : nullptr;
        if (hook && before_record) hook();
        const auto rc = g_store->record(r);
        if (hook && !before_record) hook();
        return rc;
    },
};

struct Side {
    Core core;
    std::unique_ptr<kiln::gate::Gate> g;
    std::unique_ptr<kiln::gate::ActionStore> store;
    KilnOwner svc = 0, mod = 0, other = 0;
    uint64_t step = 0;
    std::shared_ptr<std::atomic<kiln::gate::ActionDecision>> simulated;  // synthetic traffic in the history test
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
        env.now_us = [](void* u) { return static_cast<Side*>(u)->core.clock.load(); };
        env.log = [](void*, int, const char*) {};
        env.watch_action = [](void* u, uint64_t ticket) -> kiln::gate::ActionOutcome {
            auto& side = *static_cast<Side*>(u);
            if (side.simulated) return side.simulated;
            return side.g->watch_action(ticket);
        };
        store = std::make_unique<kiln::gate::ActionStore>(env);
        g_store = store.get();
        svc = core.make("service:kiln-client");
        mod = core.make("mod:keys");
        other = core.make("mod:other");
        g->world_started(KILN_WORLD_CLIENT, 3);
    }
    ~Side() { g_real = nullptr; }
    void turn() { g->turn(KILN_WORLD_CLIENT, ++step); }
    uint64_t write(KilnOwner o, const char* json) {
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = KILN_GATE_ACTION;
        w.ref = ks("localPlayer[world].input");
        w.json = ks(json);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    KilnGateResult result(uint64_t t) {
        KilnGateResult r{};
        r.size = sizeof r;
        if (g->result(t, &r) != KILN_OK) std::snprintf(r.reason, sizeof r.reason, "result() found nothing");
        return r;
    }
    // a request at the client turn: its ticket (its result is read once it is decided)
    uint64_t ask(KilnOwner o, const char* json) {
        const uint64_t t = write(o, json);
        turn();
        return t;
    }
    KilnGateResult act(KilnOwner o, const char* json) { return result(ask(o, json)); }
    std::string json_of(KilnResult (kiln::gate::ActionStore::*fn)(char*, size_t, size_t*)) {
        std::string buf(256 * 1024, '\0');
        size_t n = 0;
        if ((store.get()->*fn)(buf.data(), buf.size(), &n) != KILN_OK) return {};
        buf.resize(std::min(n, buf.size()));
        return buf;
    }
    std::string receipt(uint64_t ticket) {
        char buf[256]{};
        size_t n = 0;
        return store->receipt_json(ticket, buf, sizeof buf, &n) == KILN_OK ? std::string(buf, n) : std::string();
    }
    std::string records() { return json_of(&kiln::gate::ActionStore::records_json); }
    std::string catalog() { return json_of(&kiln::gate::ActionStore::catalog_json); }
};

// ---- the game input service over a fake game (as client_game_input_test.cpp) ----
std::atomic<int64_t> g_now{1'000'000'000};
int64_t fake_clock() { return g_now.load(std::memory_order_relaxed); }
constexpr uint64_t B(int n) { return uint64_t{1} << n; }
constexpr gi::Bits kBits{0, 1, 2, 3, 5, 6, 7, 30, 31, 32, 50, 51, 52, 55, 53, 9, 10, 11};  // client 26430625 + SpecialAbility
constexpr uint64_t kBlock = B(30), kJump = B(32);
constexpr uint32_t kStick = 0x2b8;
constexpr uint32_t kActionbar = 0x5a4, kAmmo = 0x5a6;  // the two selection inputs, two bytes each: isAbsolute, the selection
uint32_t g_ammo = 0;  // the ammunition's field in the next fixture's layout; 0: a build without it
gi::Layout play_layout() {
    gi::Layout l{};
    l.digital = 936;
    l.play = 0x3da8;
    l.held = 0x14f68;
    l.step = 0xe17e9c;
    l.period = 0xe17e80;
    l.actionbar = kActionbar;
    gi::make_layout(kBits, &l);
    l.ammo = g_ammo;  // after make_layout, which takes it from the build's bits
    l.stick = kStick;
    return l;
}
struct FakeGame {
    std::vector<uint8_t> record = std::vector<uint8_t>(1536);
    std::vector<uint8_t> input = std::vector<uint8_t>(0x3db0);
    std::vector<uint8_t> play = std::vector<uint8_t>(0x14f70);
    std::vector<uint8_t> world = std::vector<uint8_t>(0x10);
    uintptr_t rec() const { return reinterpret_cast<uintptr_t>(record.data()); }
    uintptr_t in() const { return reinterpret_cast<uintptr_t>(input.data()); }
    uintptr_t w() const { return reinterpret_cast<uintptr_t>(world.data()) - 0xe17e80; }
    uint64_t digital() const { uint64_t v; std::memcpy(&v, record.data() + 936, 8); return v; }
    void set_digital(uint64_t v) { std::memcpy(record.data() + 936, &v, 8); }
    FakeGame() {
        const uintptr_t p = reinterpret_cast<uintptr_t>(play.data());
        std::memcpy(input.data() + 0x3da8, &p, sizeof p);
        const int64_t period = 16'666'666;
        std::memcpy(world.data(), &period, 8);
    }
};
FakeGame* g_game = nullptr;
bool fake_read(void* dst, uintptr_t src, size_t n) { return src ? (std::memcpy(dst, reinterpret_cast<const void*>(src), n), true) : false; }
bool fake_write(uintptr_t dst, const void* src, size_t n) { return dst ? (std::memcpy(reinterpret_cast<void*>(dst), src, n), true) : false; }
bool fake_ranged(uintptr_t, KilnEntity, gi::Ranged*) { return false; }
bool fake_item(uint32_t, gi::ItemFacts*) { return false; }
bool fake_call(KilnGameInputFn fn, KilnGameInputSample* s, void* user) { return fn(s, user), true; }
bool fake_cond(KilnGameInputCondFn fn, const KilnGameInputSample* s, void* user, bool* out) { return *out = fn(s, user), true; }
const gi::Game kGame{&fake_read, &fake_write, &fake_ranged, &fake_item, &fake_call, &fake_cond};
constexpr KilnEntity kPlayer = 4242;
uint32_t g_version = 100;
uint32_t g_session = 3;
std::atomic<uint32_t> g_live{3};
std::set<KilnOwner> g_dead;
bool alive(KilnOwner o) { return !g_dead.count(o); }
gi::Env env() { return {true, true, g_live.load(), &alive}; }
gi::Install installer(gi::Layout* l, const char**) { return *l = play_layout(), gi::Install::Bound; }
const gi::GateFacts kOpen{true, true, gi::kHudInGame, false, true};
const gi::GateFacts kUnfocused{true, true, gi::kHudInGame, false, false};

// one sample of the game's writer and the input message that sends it
void sample() {
    g_game->set_digital(0);
    gi::observe({g_game->rec(), g_game->in(), g_game->w(), kPlayer, g_session, ++g_version}, kGame);
    gi::message(g_game->rec(), kPlayer, g_version, g_session, kGame);
    g_now.fetch_add(16'000'000);
}
uint64_t sample_digital() {  // the word the game's message sent at one sample
    g_game->set_digital(0);
    gi::observe({g_game->rec(), g_game->in(), g_game->w(), kPlayer, g_session, ++g_version}, kGame);
    const uint64_t d = g_game->digital();
    gi::message(g_game->rec(), kPlayer, g_version, g_session, kGame);
    g_now.fetch_add(16'000'000);
    return d;
}

int g_plays_made = 0, g_steps = 0, g_unsubscribes = 0;
KilnHandle g_last_play = 0;
KilnResult s_play(KilnOwner o, uint32_t f, KilnGameInputDoneFn d, KilnHandle* out) {
    ++g_plays_made;
    const KilnResult rc = gi::play(env(), o, f, d, out);
    g_last_play = *out;
    return rc;
}
KilnResult s_step(KilnHandle p, const KilnGameInputStep* st, void* u, KilnGameInputResult* out) {
    ++g_steps;
    return gi::play_step(env(), p, st, u, out);
}
KilnResult s_unsubscribe(KilnHandle h) {
    ++g_unsubscribes;
    return gi::unsubscribe(h);
}

KilnResult KILN_CALL no_read(void*, uint32_t, const KilnGateKey&, KilnContentValue* out) { return *out = cg::vint(0), KILN_OK; }

// one scenario: a fresh service and Gate, localPlayer registered with its binder
struct Fixture {
    FakeGame game;
    Side c;
    std::unique_ptr<cg::Kind> kind;
    std::unique_ptr<ci::Plays> plays;
    explicit Fixture(bool activate = true, ci::Plays::Service svc = {&s_play, &s_step, &s_unsubscribe, &alive}) {
        gi::reset_for_tests();
        gi::set_clock_for_tests(&fake_clock);
        g_game = &game;
        g_version = 100;
        g_session = 3;
        g_live = 3;
        g_dead.clear();
        g_plays_made = g_steps = g_unsubscribes = 0;
        gi::actionbar_unbound(nullptr);
        gi::stick_unbound(nullptr);
        gi::set_installer(&installer);
        KilnGameInputSample s{};
        s.size = sizeof s;
        gi::last(env(), &s, nullptr);  // installs
        gi::publish_gate(kOpen);
        cg::Callbacks cb;
        cb.read = &no_read;
        kind = std::make_unique<cg::Kind>(gs::kLocalPlayerRegistry, gs::kLocalPlayerFields, gs::kLocalPlayerFieldCount,
                                          gs::kLocalPlayerActions, gs::kLocalPlayerActionCount, gs::kLocalPlayerKey,
                                          KILN_WORLD_CLIENT, gs::kLocalPlayerSide, cb,
                                          KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
        plays = std::make_unique<ci::Plays>(svc, &kind->table(), &internal);
        kind->table().on(gs::kLocalPlayerActInput, &ci::Plays::handler, plays.get());
        check(kind->attach(&g_internal, &kActionsInternal, c.svc), "fixture: localPlayer registers with its binder");
        if (activate) c.g->set_mapping(kind->field(gs::kLocalPlayerFieldInput), 0, ks(""));
        sample();  // a sample of the live session: the player a step plays for
    }
    ~Fixture() {
        plays.reset();
        kind.reset();
        gi::reset_for_tests();
        g_game = nullptr;
    }
    // samples until the binder has nothing open (at most n)
    void settle(int n = 64) {
        for (int i = 0; i < n && plays->open(); ++i) sample();
    }
};

std::string text(const KilnGateResult& r) { return "outcome " + std::to_string(r.outcome) + " " + r.reason; }

// ---- the catalog: advertised pending, its arguments and receipt; production refuses first ----
void catalog_and_production() {
    Fixture f(false);
    const std::string cat = f.c.catalog();
    const size_t at = cat.find("{\"action\":\"localPlayer.input\"");
    const size_t next = at == std::string::npos ? at : cat.find("{\"action\":", at + 1);
    const std::string e = at == std::string::npos ? "" : cat.substr(at, next == std::string::npos ? std::string::npos : next - at);
    check(has(e, R"("pending":true)") && has(e, R"("step":{"type":"enum","required":false,"values":["press","hold","release","select","selectAmmo"])") &&
              has(e, R"("action":{"type":"enum","required":false,"values":["primaryAttack","secondaryAttack","block","dodge","jump","interact","sneak","sprint","special","glide","secondaryButton"])") &&
              has(e, R"("samples":{"type":"int","required":false,"min":1,"max":36000,)") &&
              has(e, R"("directionX":{"type":"number","required":false,"min":-1,"max":1,)") &&
              has(e, R"("slot":{"type":"int","required":false,"min":-128,"max":127,)") && has(e, R"("whileUnfocused":{"type":"bool")") &&
              has(e, R"("samples":"int")") && has(e, R"("unchecked":"bool")") && has(e, R"("firstSequence":"int")") &&
              has(e, R"("lastSequence":"int")") && has(e, R"("state":"unproven")"),
          "catalog: input is advertised pending, with its arguments (none required on the wire) and receipt (" + e.substr(0, 300) + ")");
    const KilnGateResult r = f.c.act(f.c.mod, R"({"step": "press", "action": "jump"})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:unproven: a Gate request plays the step through kiln.client.game_input") &&
              g_plays_made == 0 && g_steps == 0,
          "production: input is refused gate:unproven with its reason, no play made (" + text(r) + ")");
}

// ---- the mapper: what the schema cannot say ----
void mapper_refusals() {
    Fixture f;
    const struct { const char* json; const char* want; } cases[] = {
        {"{}", R"(gate:range: input: "step" is needed (press, hold, release, select or selectAmmo))"},
        {R"({"step": "press"})", R"(gate:range: input: "action" is needed for a press)"},
        {R"({"step": "hold", "action": "jump", "samples": 3})", R"(gate:range: input: "samples" is a press's)"},
        {R"({"step": "press", "action": "dodge", "directionX": 0.5})", "gate:range: input: directionX and directionY come together"},
        {R"({"step": "release", "action": "dodge", "directionX": 0, "directionY": 1})", "gate:range: input: a direction is a press's or a hold's"},
        {R"({"step": "select"})", R"(gate:range: input: "slot" is needed for a select)"},
        {R"({"step": "select", "slot": 1, "action": "jump"})", "gate:range: input: a select takes no \"action\""},
        {R"({"step": "select", "slot": 0, "relative": true})", "gate:range: input: a relative select's slot is a step"},
        {R"({"step": "select", "slot": -1})", R"(gate:range: input: "slot" is 0..127)"},
        {R"({"step": "press", "action": "jump", "slot": 2})", R"(gate:range: input: "slot" and "relative" are a select's or a selectAmmo's)"},
        {R"({"step": "selectAmmo"})", R"(gate:range: input: "slot" is needed for a selectAmmo)"},
        {R"({"step": "selectAmmo", "slot": 1, "action": "primaryAttack"})", "gate:range: input: a selectAmmo takes no \"action\""},
        {R"({"step": "selectAmmo", "slot": 0, "relative": true})", "gate:range: input: a relative selectAmmo's slot is a step"},
        {R"({"step": "selectAmmo", "slot": -1})", R"(gate:range: input: "slot" is 0..127)"},
        {R"({"step": "selectAmmo", "slot": 128})", R"(gate:range: input: "slot" is int in [-128, 127])"},
        {R"({"step": "selectAmmo", "slot": 1, "samples": 2})", R"(gate:range: input: "samples" is a press's)"},
        {R"({"step": "selectAmmo", "slot": 1, "directionX": 0, "directionY": 1})", "gate:range: input: a direction is a press's or a hold's"},
        {R"({"step": "press", "action": "fly"})", R"(gate:range: input: "action" is enum: one of)"},
        {R"({"step": "press", "action": "jump", "samples": 36001})", R"(gate:range: input: "samples" is int in [1, 36000])"},
        {R"({"step": "press", "action": "jump", "keys": 1})", "gate:range: input: no argument \"keys\""},
    };
    for (const auto& x : cases) {
        const KilnGateResult r = f.c.act(f.c.mod, x.json);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, x.want) && g_plays_made == 0 && g_steps == 0,
              std::string("mapper: ") + x.json + " is refused at once, nothing played (" + text(r) + ")");
    }
    // the mapper alone: the request's own step
    ci::Request q;
    std::string why;
    A::Args a;
    check(A::parse(gs::kLocalPlayerActions[gs::kLocalPlayerActInput],
                   R"({"step": "press", "action": "dodge", "samples": 5, "directionX": -1, "directionY": 0.5, "whileUnfocused": true})", &a, &why) &&
              ci::step_from_args(a, &q, &why) && q.step.kind == KILN_GAME_STEP_PRESS && q.step.action == KILN_GAME_ACTION_DODGE &&
              q.step.samples == 5 && q.step.flags == KILN_GAME_STEP_STICK && q.step.stick_x == -1.0f && q.step.stick_y == 0.5f && q.unfocused,
          "mapper: a press with the stick and whileUnfocused: the service's step " + why);
    check(A::parse(gs::kLocalPlayerActions[gs::kLocalPlayerActInput], R"({"step": "select", "slot": -1, "relative": true})", &a, &why) &&
              ci::step_from_args(a, &q, &why) && q.step.kind == KILN_GAME_STEP_SELECT && q.step.slot == -1 &&
              q.step.flags == KILN_GAME_STEP_RELATIVE && q.step.action == 0 && !q.unfocused,
          "mapper: a relative select: a step of -1");
    check(A::parse(gs::kLocalPlayerActions[gs::kLocalPlayerActInput], R"({"step": "selectAmmo", "slot": 3})", &a, &why) &&
              ci::step_from_args(a, &q, &why) && q.step.kind == KILN_GAME_STEP_SELECT_AMMO && q.step.slot == 3 && !q.step.flags &&
              q.step.action == 0 && q.step.samples == 0 &&
              A::parse(gs::kLocalPlayerActions[gs::kLocalPlayerActInput], R"({"step": "selectAmmo", "slot": -128, "relative": true})", &a, &why) &&
              ci::step_from_args(a, &q, &why) && q.step.kind == KILN_GAME_STEP_SELECT_AMMO && q.step.slot == -128 &&
              q.step.flags == KILN_GAME_STEP_RELATIVE,
          "mapper: selectAmmo: a place in the item's list, or a step");
    check(A::parse(gs::kLocalPlayerActions[gs::kLocalPlayerActInput], R"({"step": "press", "action": "special"})", &a, &why) &&
              ci::step_from_args(a, &q, &why) && q.step.action == KILN_GAME_ACTION_SPECIAL && q.step.samples == 1,
          "mapper: a press is one sample when samples is left out");
}

// ---- press: pending, then applied at the game's decision; advertised pending == actual completion ----
void press() {
    Fixture f;
    const uint64_t t = f.c.ask(f.c.mod, R"({"step": "press", "action": "jump"})");
    KilnGateResult r = f.c.result(t);
    check(r.outcome == KILN_GATE_PENDING && f.plays->open() == 1 && f.plays->plays() == 1 && g_plays_made == 1,
          "press: pending after the turn, as the catalog advertises (" + text(r) + ")");
    const uint64_t down = sample_digital();
    check(down == kJump, "press: the game's message sends jump down");
    r = f.c.result(t);
    check(r.outcome == KILN_GATE_PENDING, "press: still pending while down");
    const uint64_t up = sample_digital();
    r = f.c.result(t);
    const std::string rec = f.c.records();
    check(up == 0 && r.outcome == KILN_GATE_APPLIED && f.plays->open() == 0 && f.plays->plays() == 0,
          "press: up at the next sample, applied when the game took it; the idle play ends (" + text(r) + ")");
    check(has(rec, R"("samples":2,"unchecked":false})") && count_of(rec, R"("ticket":)") == 1 && !has(rec, R"("outcome":"pending")") &&
              has(rec, R"("outcome":"applied")") && has(rec, R"("arguments":{"action":"jump","step":"press"})"),
          "press: one record of the call, with its arguments, completed applied with its receipt (" + rec.substr(rec.find("\"recent\"")) + ")");
    sample();
    check(gi::subscriptions_for_tests() == 0 && g_unsubscribes == 1, "press: the ended play is out of the service's 64");
    char buf[256]{};
    size_t n = 0;
    check(f.kind->table().complete(internal(), t, gs::kLocalPlayerActInput, f.c.mod, cg::world_key(), r.step,
                                   KILN_GATE_APPLIED, "{}", {}) == KILN_ERR_NOT_FOUND &&
              f.c.records() == rec && f.c.store->receipt_json(t, buf, sizeof buf, &n) == KILN_OK &&
              has(std::string(buf, n), R"("samples":2)"),
          "press: a repeated completion cannot count another call or overwrite its receipt");
    // a second request makes a new play
    const uint64_t t2 = f.c.ask(f.c.mod, R"({"step": "press", "action": "jump", "samples": 3})");
    f.settle();
    r = f.c.result(t2);
    check(r.outcome == KILN_GATE_APPLIED && g_plays_made == 2 && count_of(f.c.records(), R"("samples":4,"unchecked")") == 1,
          "press: three samples down and the up one; a new play (" + text(r) + ")");
}

// ---- hold and release, across whileUnfocused ----
void hold_release() {
    Fixture f;
    const uint64_t h = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block", "whileUnfocused": true})");
    for (int i = 0; i < 3; ++i) check(sample_digital() == kBlock, "hold: block down at every sample");
    check(f.c.result(h).outcome == KILN_GATE_PENDING, "hold: pending while down");
    const uint64_t rel = f.c.ask(f.c.mod, R"({"step": "release", "action": "block"})");
    check(f.c.result(rel).outcome == KILN_GATE_PENDING && g_plays_made == 1,
          "release: without whileUnfocused it goes to the play holding block (no new play)");
    const uint64_t up = sample_digital();
    const KilnGateResult rh = f.c.result(h), rr = f.c.result(rel);
    check(up == 0 && rh.outcome == KILN_GATE_APPLIED && rr.outcome == KILN_GATE_APPLIED && f.plays->open() == 0,
          "hold, release: block up at the release's sample, both applied (" + text(rh) + "; " + text(rr) + ")");
    // a release of nothing held: refused at once, no play
    const KilnGateResult none = f.c.act(f.c.mod, R"({"step": "release", "action": "block"})");
    check(none.outcome == KILN_GATE_REFUSED && has(none.reason, "gate:refused: input: the calling mod does not hold the action down") &&
              g_plays_made == 1,
          "release: of nothing held, refused at once (" + text(none) + ")");
    // another mod cannot release this mod's hold
    const uint64_t h2 = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block"})");
    const KilnGateResult theirs = f.c.act(f.c.other, R"({"step": "release", "action": "block"})");
    check(theirs.outcome == KILN_GATE_REFUSED && sample_digital() == kBlock,
          "release: another mod's release does not find this mod's hold (" + text(theirs) + ")");
    f.c.ask(f.c.mod, R"({"step": "release", "action": "block"})");
    f.settle();
    check(f.c.result(h2).outcome == KILN_GATE_APPLIED, "release: its own mod's release ends it");
}

// ---- select and a step refused at once ----
void select_and_unsupported() {
    Fixture f;
    const uint64_t s = f.c.ask(f.c.mod, R"({"step": "select", "slot": 2})");
    f.settle();
    KilnGateResult r = f.c.result(s);
    check(r.outcome == KILN_GATE_APPLIED, "select: the action bar's selection for one sample, applied (" + text(r) + ")");
    gi::stick_refused("off in a test");
    r = f.c.act(f.c.mod, R"({"step": "press", "action": "dodge", "directionX": 1, "directionY": 0})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:unavailable: input: not on this game build") && f.plays->open() == 0,
          "press: the stick off on this build: refused at once, unavailable (" + text(r) + ")");
    g_live = 0;
    r = f.c.act(f.c.mod, R"({"step": "press", "action": "jump"})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "no local player in a live client world") && f.plays->open() == 0,
          "press: no live session: refused at once (" + text(r) + ")");
    g_live = 4;  // the samples are another session's than the live one: no player for it, for a second
    const uint64_t w = f.c.ask(f.c.mod, R"({"step": "press", "action": "jump"})");
    for (int i = 0; i < 4; ++i) gi::client_step();
    check(f.plays->open() == 1, "press: no sample of the live session yet: it waits");
    g_now.fetch_add(1'000'000'000);
    gi::client_step();
    r = f.c.result(w);
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "no local player in a live client world") && f.plays->open() == 0,
          "press: and is refused when none comes for a second (" + text(r) + ")");
    g_live = 3;
}

// ---- selectAmmo (KILN_GAME_STEP_SELECT_AMMO, since 33.22): the ammunition's own field, never the action bar's ----
void select_ammo() {
    {
        Fixture f;
        const KilnGateResult r = f.c.act(f.c.mod, R"({"step": "selectAmmo", "slot": 1})");
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:unavailable: input: not on this game build") && f.plays->open() == 0,
              "selectAmmo: a build without the input: refused at once, unavailable (" + text(r) + ")");
    }
    g_ammo = kAmmo;
    {
        Fixture f;
        const struct { const char* json; uint8_t absolute, selection; } steps[] = {
            {R"({"step": "selectAmmo", "slot": 3})", 1, 3},
            {R"({"step": "selectAmmo", "slot": 0})", 1, 0},
            {R"({"step": "selectAmmo", "slot": -1, "relative": true})", 0, 0xff},
        };
        for (const auto& x : steps) {
            const uint64_t t = f.c.ask(f.c.mod, x.json);
            check(f.c.result(t).outcome == KILN_GATE_PENDING, std::string("selectAmmo: pending first: ") + x.json);
            uint8_t* rec = f.game.record.data();
            std::memset(rec + kActionbar, 0, 4);  // the game's own fill zeroes both selections
            f.game.set_digital(0);
            gi::observe({f.game.rec(), f.game.in(), f.game.w(), kPlayer, g_session, ++g_version}, kGame);
            check(rec[kAmmo] == x.absolute && rec[kAmmo + 1] == x.selection && !rec[kActionbar] && !rec[kActionbar + 1] && !f.game.digital(),
                  std::string("selectAmmo: the ammunition's field alone has it at the sample: ") + x.json);
            gi::message(f.game.rec(), kPlayer, g_version, g_session, kGame);
            const KilnGateResult r = f.c.result(t);
            check(r.outcome == KILN_GATE_APPLIED && has(f.c.receipt(t), R"("samples":1,"unchecked":false)") && f.plays->open() == 0,
                  std::string("selectAmmo: applied at the game's message: ") + x.json + " (" + text(r) + ")");
        }
    }
    g_ammo = 0;
}

// ---- lost focus ends a hold ----
void lost_focus() {
    Fixture f;
    const uint64_t h = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block"})");
    check(sample_digital() == kBlock, "focus: block down");
    gi::publish_gate(kUnfocused);
    const uint64_t d = sample_digital();
    const KilnGateResult r = f.c.result(h);
    check(d == 0 && r.outcome == KILN_GATE_REFUSED && has(r.reason, "the game window is not in the foreground") && f.plays->open() == 0,
          "focus: the window lost focus: block up, the hold refused with the gate (" + text(r) + ")");
    gi::publish_gate(kOpen);
    const KilnGateResult rel = f.c.act(f.c.mod, R"({"step": "release", "action": "block"})");
    check(rel.outcome == KILN_GATE_REFUSED && has(rel.reason, "does not hold"), "focus: a later release finds no hold (" + text(rel) + ")");
    // whileUnfocused keeps it down
    const uint64_t h2 = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block", "whileUnfocused": true})");
    gi::publish_gate(kUnfocused);
    check(sample_digital() == kBlock && f.c.result(h2).outcome == KILN_GATE_PENDING, "focus: a whileUnfocused hold stays down");
    f.c.ask(f.c.mod, R"({"step": "release", "action": "block"})");
    f.settle();
    check(f.c.result(h2).outcome == KILN_GATE_APPLIED, "focus: its release (without the flag) ends it unfocused");
    gi::publish_gate(kOpen);
}

// ---- a release finishes its hold with the play's steps full ----
void saturated_queue() {
    Fixture f;
    std::vector<uint64_t> presses;
    for (int i = 0; i < 14; ++i) presses.push_back(f.c.ask(f.c.mod, R"({"step": "press", "action": "jump"})"));
    const uint64_t h = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block"})");
    check(f.c.result(h).outcome == KILN_GATE_PENDING && f.plays->open() == 15, "queue: 14 presses and a hold queued (one step kept for its release)");
    const KilnGateResult full = f.c.act(f.c.mod, R"({"step": "press", "action": "jump"})");
    const KilnGateResult hold2 = f.c.act(f.c.mod, R"({"step": "hold", "action": "dodge"})");
    check(full.outcome == KILN_GATE_REFUSED && has(full.reason, "gate:queue_full: input:") && hold2.outcome == KILN_GATE_REFUSED &&
              f.plays->open() == 15,
          "queue: another press or hold is refused gate:queue_full first (" + text(full) + ")");
    const uint64_t rel = f.c.ask(f.c.mod, R"({"step": "release", "action": "block"})");
    check(f.c.result(rel).outcome == KILN_GATE_PENDING && f.plays->open() == 16, "queue: the release takes the kept 16th step");
    f.settle(128);
    bool all = true;
    for (uint64_t p : presses) all = all && f.c.result(p).outcome == KILN_GATE_APPLIED;
    const KilnGateResult rh = f.c.result(h), rr = f.c.result(rel);
    check(all && rh.outcome == KILN_GATE_APPLIED && rr.outcome == KILN_GATE_APPLIED && f.plays->open() == 0,
          "queue: every press, the hold and its release applied (" + text(rh) + "; " + text(rr) + ")");
}

// ---- a release makes no play: the service's 64 subscriptions full ----
KilnGameInputFn const kNoop = [](KilnGameInputSample*, void*) {};
void subscriptions_full() {
    Fixture f;
    std::vector<KilnHandle> fill;
    for (int i = 0; i < 63; ++i) {
        KilnHandle x = 0;
        if (gi::subscribe(env(), f.c.other, kNoop, nullptr, &x) == KILN_OK) fill.push_back(x);
    }
    const uint64_t h = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block"})");
    check(f.c.result(h).outcome == KILN_GATE_PENDING && gi::subscriptions_for_tests() == 64, "64: the hold's play is the 64th subscription");
    const KilnGateResult more = f.c.act(f.c.mod, R"({"step": "press", "action": "jump", "whileUnfocused": true})");
    check(more.outcome == KILN_GATE_REFUSED && has(more.reason, "gate:queue_full: input: kiln.client.game_input keeps 64 subscriptions"),
          "64: a request needing another play is refused (" + text(more) + ")");
    const uint64_t rel = f.c.ask(f.c.mod, R"({"step": "release", "action": "block", "whileUnfocused": true})");
    f.settle();
    check(f.c.result(rel).outcome == KILN_GATE_APPLIED && f.c.result(h).outcome == KILN_GATE_APPLIED,
          "64: the release still finishes the hold (it makes no play)");
    for (KilnHandle x : fill) gi::unsubscribe(x);
}

// ---- a revoked owner ----
void retire(Fixture& f) {
    // kiln.client.game_input's owner-retiring, as the service runs it: the binder first, then the service's silent end
    g_dead.insert(f.c.mod);
    f.c.core.revoke(f.c.mod);
    f.plays->owner_gone(f.c.mod);
    gi::owner_gone(f.c.mod);
}
void owner_revoked() {
    Fixture f;
    const uint64_t h = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block"})");
    check(sample_digital() == kBlock, "revoke: block down");
    retire(f);
    const KilnGateResult r = f.c.result(h);
    check(r.outcome == KILN_GATE_DROPPED && has(r.reason, "gate:revoked") && f.plays->open() == 0 && f.plays->plays() == 0,
          "revoke: the open hold is answered gate:revoked (" + text(r) + ")");
    check(sample_digital() == 0 && gi::subscriptions_for_tests() == 0, "revoke: block up at once, its play gone");
}

// Retirement between play admission and insertion into the service list. The owner lookup
// returns its earlier live snapshot after the retirement notifications have run.
Fixture* retiring = nullptr;
KilnResult retiring_play(KilnOwner o, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out) {
    auto e = env();
    e.owner_alive = [](KilnOwner owner) {
        const bool was_alive = alive(owner);
        retire(*retiring);
        return was_alive;
    };
    return gi::play(e, o, flags, done, out);
}

void retire_during_admission() {
    Fixture f(true, {&retiring_play, &s_step, &s_unsubscribe, &alive});
    retiring = &f;
    const auto r = f.c.act(f.c.mod, R"({"step":"hold","action":"block"})");
    retiring = nullptr;
    const uint64_t d = sample_digital();
    check(r.outcome == KILN_GATE_DROPPED && has(r.reason, "gate:revoked") && d == 0 &&
              !f.plays->open() && !gi::subscriptions_for_tests(),
          "retire: no orphaned hold after retirement during admission (" + text(r) + ", digital " + std::to_string(d) + ")");
}

// The provider has returned PENDING but the core has not yet published that result.
void retire_during_dispatch(bool before) {
    Fixture f;
    retiring = &f;
    before_record = before;
    on_pending_record = [] { retire(*retiring); };
    const auto r = f.c.act(f.c.mod, R"({"step":"hold","action":"block"})");
    on_pending_record = nullptr;
    retiring = nullptr;
    check(r.outcome == KILN_GATE_DROPPED && has(r.reason, "gate:revoked") &&
              !f.plays->open() && !gi::subscriptions_for_tests() && sample_digital() == 0 &&
              has(f.c.records(), R"("calls":1,"noted":0,"refused":1,"pending":0)"),
          "retire: completion at dispatch reaches both the ticket and the action record (" + text(r) + ")");
}

// unsubscribe is any thread's, and it ends a play's unfinished steps on that thread, under the service's list. The Gate's
// turn holds its world's lock while its handlers ask the service for plays and steps, so an answer from there must not wait
// for that turn: each would wait for the other, and the game would stand still.
void ended_by_another_thread_in_a_turn() {
    Fixture f;
    const uint64_t h = f.c.ask(f.c.mod, R"({"step":"hold","action":"block"})");
    static KilnHandle play;
    static std::atomic<bool> ended;
    static bool in_turn;
    static std::thread thread;
    play = g_last_play, ended = false, in_turn = false;
    on_pending_record = [] {
        thread = std::thread([] { gi::unsubscribe(play); ended = true; });
        for (int i = 0; i < 1000 && !ended; ++i) std::this_thread::sleep_for(std::chrono::milliseconds(1));
        in_turn = ended;
    };
    const uint64_t t = f.c.ask(f.c.other, R"({"step":"press","action":"jump"})");
    on_pending_record = nullptr;
    thread.join();
    check(in_turn, "another thread ends a play during the Gate's turn: it does not wait for the turn");
    f.settle();
    const KilnGateResult r = f.c.result(h);
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "its play ended first") && f.c.result(t).outcome == KILN_GATE_APPLIED &&
              has(f.c.records(), R"("who":"keys","calls":1,"noted":0,"refused":1,"pending":0)") && !f.plays->open(),
          "another thread ends a play: its step is answered, the turn's own request goes on (" + text(r) + ")");
}

// ---- the client session ended ----
void session_ended() {
    Fixture f;
    const uint64_t h = f.c.ask(f.c.mod, R"({"step": "hold", "action": "block"})");
    check(sample_digital() == kBlock, "session: block down");
    const uint64_t waiting = f.c.write(f.c.mod, R"({"step":"press","action":"jump"})");
    f.c.g->world_stopping(KILN_WORLD_CLIENT);
    gi::session_ended(3);
    check(f.c.result(waiting).outcome == KILN_GATE_DROPPED, "session: the Gate drops an undelivered press");
    f.c.g->world_started(KILN_WORLD_CLIENT, 4);
    KilnGateResult r = f.c.result(h);
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:refused: input: the client world ended") && f.plays->open() == 0,
          "session: the hold refused when the client world ended (" + text(r) + ")");
    r = f.c.act(f.c.mod, R"({"step": "release", "action": "block"})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "does not hold"), "session: a stale release finds no hold (" + text(r) + ")");
    g_live = 4;
    const uint64_t first = f.c.ask(f.c.mod, R"({"step": "press", "action": "jump"})");
    check(f.plays->open() == 1, "session: a request before the new session's first sample waits for it");
    g_session = 4;
    gi::publish_gate(kOpen);  // the service's next client world Pre
    check(sample_digital() == kJump, "session: and runs at that sample");
    f.settle();
    r = f.c.result(first);
    check(r.outcome == KILN_GATE_APPLIED, "session: applied (" + text(r) + ")");
    const uint64_t t = f.c.ask(f.c.mod, R"({"step": "press", "action": "jump"})");
    f.settle();
    r = f.c.result(t);
    check(r.outcome == KILN_GATE_APPLIED, "session: the new session plays (" + text(r) + ")");
}

// A hold can be the oldest open ticket while other requests are continually answered.
// The store's history limit counts live pending calls, not completed intervening calls.
void active_hold_after_history_wrap() {
    Fixture f;
    const uint64_t h = f.c.ask(f.c.mod, R"({"step":"hold","action":"block"})");
    check(sample_digital() == kBlock, "history: block down");
    KilnGateActionRecord call{};
    call.size = sizeof call;
    call.field = f.kind->field(gs::kLocalPlayerFieldInput);
    call.owner = f.c.other;
    call.key = cg::world_key();
    bool all = true;
    for (size_t i = 0; i < kiln::gate::ActionStore::kReceipts; ++i) {
        f.c.simulated = std::make_shared<std::atomic<kiln::gate::ActionDecision>>();
        call.ticket = UINT64_MAX - i;
        call.outcome = KILN_GATE_PENDING;
        call.flags = 0;
        all &= f.c.store->record(&call) == KILN_OK;
        call.outcome = KILN_GATE_APPLIED;
        call.flags = KILN_GATE_ACTION_COMPLETION;
        call.receipt = ks("{}");
        all &= f.c.store->record(&call) == KILN_OK;
        call.receipt = {};
        f.c.simulated->store({KILN_GATE_APPLIED, true});
    }
    f.c.simulated.reset();
    check(all && f.c.receipt(UINT64_MAX) == "{}", "history: completed an entire receipt ring behind a live hold");
    const uint64_t release = f.c.ask(f.c.mod, R"({"step":"release","action":"block"})");
    const uint64_t up = sample_digital();
    char buf[256];
    size_t n = 0;
    check(!up && f.c.result(h).outcome == KILN_GATE_APPLIED && f.c.result(release).outcome == KILN_GATE_APPLIED &&
              f.c.store->receipt_json(h, buf, sizeof buf, &n) == KILN_OK &&
              has(f.c.records(), R"("who":"keys","calls":2,"noted":0,"refused":0,"pending":0)"),
          "history: completed tickets do not evict a live hold or lose its receipt");
    check(f.c.receipt(UINT64_MAX).empty() && f.c.receipt(UINT64_MAX - 2) == "{}" &&
              has(f.c.records(), R"("who":"other","calls":16384,"noted":0,"refused":0,"pending":0)"),
          "history: the hold and release receipts rolled exactly two older answers out");
}

void early_answer(bool before) {
    Fixture f;
    before_record = before;
    on_pending_record = [] { sample(); sample(); };
    const auto t = f.c.ask(f.c.mod, R"({"step":"press","action":"jump"})");
    on_pending_record = nullptr;
    check(f.c.result(t).outcome == KILN_GATE_APPLIED && has(f.c.receipt(t), R"("samples":2)") &&
              has(f.c.records(), R"("calls":1,"noted":0,"refused":0,"pending":0)"),
          "publication: an answer during admission reaches both the ticket and its receipt once");
}

// ---- the Gate's result keep time ----
void answer_before_prune() {
    Fixture f;
    const uint64_t h = f.c.ask(f.c.mod, R"({"step":"hold","action":"block"})");
    check(sample_digital() == kBlock, "before prune: block down");
    const uint64_t rel = f.c.ask(f.c.mod, R"({"step":"release","action":"block"})");
    // The game resumes at the input writer before another Gate turn can expire either ticket.
    f.c.core.clock.fetch_add(660'000'000);
    check(f.c.result(h).outcome == KILN_GATE_PENDING && has(f.c.records(), R"("pending":2)"),
          "before prune: both calls remain pending until the Gate decides them");
    const auto up = sample_digital();
    char buf[256];
    size_t n = 0;
    check(!up && f.c.result(h).outcome == KILN_GATE_APPLIED && f.c.result(rel).outcome == KILN_GATE_APPLIED &&
              f.c.store->receipt_json(h, buf, sizeof buf, &n) == KILN_OK && has(std::string(buf, n), R"("samples":2)") &&
              f.c.store->receipt_json(rel, buf, sizeof buf, &n) == KILN_OK && has(std::string(buf, n), R"("samples":1)") &&
              has(f.c.records(), R"("calls":2,"noted":0,"refused":0,"pending":0)"),
          "before prune: the Gate accepted both answers and each retained its own receipt");
}

void result_expiry(uint64_t queue_us = 0) {
    Fixture f;
    const uint64_t h = f.c.write(f.c.mod, R"({"step": "hold", "action": "block"})");
    // Ticket age starts at submission. The store first sees the request at dispatch.
    f.c.core.clock.fetch_add(queue_us);
    f.c.turn();
    check(sample_digital() == kBlock, "expiry: block down");
    // Both the actions store and the Gate age. A busy client also rolls past the recent records.
    for (size_t i = 0; i < kiln::gate::ActionStore::kRecent; ++i)
        f.kind->noted(f.c.other, gs::kLocalPlayerActInput, cg::world_key(), "kiln.client.game_input play");
    f.c.core.clock.fetch_add(queue_us ? 600'000'000 - queue_us / 2 : 660'000'000);  // past the ticket's ten minutes
    f.c.turn();
    KilnGateResult r = f.c.result(h);
    check(r.outcome == KILN_GATE_UNCERTAIN && has(r.reason, "gate:no_binder"),
          "expiry: a hold past the result keep time reads UNCERTAIN (" + text(r) + ")");
    check(sample_digital() == kBlock, "expiry: the hold itself stays down");
    check(has(f.c.records(), R"("who":"keys","calls":1,"noted":0,"refused":0,"pending":0)"),
          "expiry: the expired ticket no longer counts as pending even before release");
    const uint64_t rel = f.c.ask(f.c.mod, R"({"step": "release", "action": "block"})");
    const uint64_t up = sample_digital();
    r = f.c.result(rel);
    check(up == 0 && r.outcome == KILN_GATE_APPLIED && f.plays->open() == 0 && f.plays->plays() == 0,
          "expiry: its release still finds and ends it (" + text(r) + ")");
    const auto records = f.c.records();
    check(has(records, R"("who":"keys","calls":2,"noted":0,"refused":0,"pending":0)") &&
              has(records, R"("who":"other","calls":256,"noted":256)"),
          "expiry: only the hold and release count for keys (" + records.substr(0, 320) + ")");
    char buf[256];
    size_t n = 0;
    check(f.c.store->receipt_json(h, buf, sizeof buf, &n) == KILN_ERR_NOT_FOUND &&
              f.c.store->receipt_json(rel, buf, sizeof buf, &n) == KILN_OK &&
              f.c.result(h).outcome == KILN_GATE_UNCERTAIN,
          "expiry: only the release has a receipt, the old ticket stays uncertain");
}

// ---- reentrancy: a done inside play_step; a play that ended under the binder ----
KilnGameInputDoneFn g_fake_done = nullptr;
int g_fake_mode = 0;  // 0: done inside play_step; 1: NOT_FOUND once
int g_fake_calls = 0;
KilnResult fake_play(KilnOwner, uint32_t, KilnGameInputDoneFn d, KilnHandle* out) {
    g_fake_done = d;
    ++g_plays_made;
    *out = 900 + static_cast<KilnHandle>(g_plays_made);
    return KILN_OK;
}
KilnResult fake_step(KilnHandle, const KilnGameInputStep*, void* user, KilnGameInputResult* out) {
    ++g_fake_calls;
    if (g_fake_mode == 1 && g_fake_calls == 1) return KILN_ERR_NOT_FOUND;
    out->status = KILN_GAME_RESULT_QUEUED;
    if (g_fake_mode == 0) {
        KilnGameInputResult r{};
        r.size = sizeof r;
        r.status = KILN_GAME_RESULT_ACCEPTED;
        r.samples = 2;
        g_fake_done(&r, user);  // the service decided it before play_step returned
    }
    return KILN_OK;
}
KilnResult fake_unsubscribe(KilnHandle) { return ++g_unsubscribes, KILN_OK; }
void reentrant() {
    {
        Fixture f(true, {&fake_play, &fake_step, &fake_unsubscribe, &alive});
        g_fake_mode = 0;
        g_fake_calls = 0;
        const KilnGateResult r = f.c.act(f.c.mod, R"({"step": "press", "action": "jump"})");
        check(r.outcome == KILN_GATE_APPLIED && f.plays->open() == 0 && f.plays->plays() == 0 && g_unsubscribes == 1 &&
                  has(f.c.records(), R"("samples":2,"unchecked")"),
              "reentrant: a done inside play_step is answered by the handler itself, once (" + text(r) + ")");
    }
    {
        Fixture f(true, {&fake_play, &fake_step, &fake_unsubscribe, &alive});
        g_fake_mode = 1;
        g_fake_calls = 0;
        const KilnGateResult r = f.c.act(f.c.mod, R"({"step": "press", "action": "jump"})");
        check(r.outcome == KILN_GATE_PENDING && g_plays_made == 2 && g_fake_calls == 2 && f.plays->plays() == 1,
              "ended play: NOT_FOUND from play_step makes a new play once (" + text(r) + ")");
    }
}

}  // namespace

int main() {
    catalog_and_production();
    mapper_refusals();
    press();
    hold_release();
    select_and_unsupported();
    select_ammo();
    lost_focus();
    saturated_queue();
    subscriptions_full();
    owner_revoked();
    retire_during_admission();
    retire_during_dispatch(true);
    retire_during_dispatch(false);
    ended_by_another_thread_in_a_turn();
    session_ended();
    active_hold_after_history_wrap();
    early_answer(false);
    early_answer(true);
    answer_before_prune();
    result_expiry();
    result_expiry(50'000);
    reentrant();
    return finish("client_gate_input_test");
}
