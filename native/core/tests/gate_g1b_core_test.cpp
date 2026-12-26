// SPDX-License-Identifier: MIT
// Host test of G1b on the REAL Gate core (src/services/gate_core.cpp, G1a): the saved records' engine through its adapter
// (gate_save_core.h) and the multiplayer table through its adapter (gate_net_core.h, gate_net_service.cpp), with
// gate_host.h's functions routed to a real Gate as gate_service.cpp does, a fake creature binder (G1a's test support)
// and a stand-in for Kiln.Saves' keys.
//  - a save: a loaded mod's hold and an uninstalled mod's once write are staged as format 1 records;
//  - a restart: the hold is re-armed in the core and holds the field again, the uninstalled mod's value is reverted at
//    the next turn (compare-before-write), a failed mod's record is set aside, never applied (Q2), and the core's report
//    says so;
//  - the server: an accepted request is applied under the accepting mod's owner; the holds become view entries;
//  - a client: a write of a server-owned field goes to the outbox (a kiln:gate request), its answer completes the
//    ticket in the core; a server's view reaches the client's journal.
// Run by test-gate-save.sh (ASan/UBSan).
#include <barrier>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <memory>
#include <optional>
#include <string>
#include <vector>

#include "gate_test_support.h"
#include "services/kiln_registry.h"
#include "../src/gate_schema.g.h"
#include "../src/services/client_gate.h"
#include "nlohmann/json.hpp"
#include "../src/services/gate_save.cpp"
#include "../src/services/gate_net.cpp"
#include "../src/services/gate_net_service.cpp"
#include "../src/services/gate_save_core.h"

namespace kiln {
namespace svc {
Registrar::Registrar(Service*) {}
}  // namespace svc
}  // namespace kiln

namespace {
kiln::gate::Gate* g_real = nullptr;
gt::Core* g_core_env = nullptr;
KilnResult KILN_CALL t_result(uint64_t t, KilnGateResult* out) { return g_real->result(t, out); }
std::barrier<>* handoff = nullptr;
KilnResult KILN_CALL t_owner_info(KilnOwner o, KilnGateOwnerInfo* out) {
    const auto rc = g_real->owner_info(o, out);
    if (handoff) {
        handoff->arrive_and_wait();
        handoff->arrive_and_wait();
    }
    return rc;
}
KilnResult KILN_CALL t_resolve(KilnStr r, KilnGateField* f, KilnGateKey* k) { return g_real->resolve(r, f, k); }
KilnGateApi g_api{};
KilnGateInternalApi g_internal{};
}  // namespace

namespace kiln::reg {
uint64_t version() { return 1; }
bool owner_alive(KilnOwner owner) {
    std::lock_guard lock(g_core_env->mu);
    return g_core_env->ids.contains(owner);
}
}  // namespace kiln::reg
namespace kiln::worldinfo {
uintptr_t world(uint32_t kind) { return g_core_env->worlds[kind]; }
}  // namespace kiln::worldinfo

// gate_host.h over the real Gate (what gate_service.cpp does in kiln-core)
namespace kiln::gate {
const KilnGateApi* table() { return g_real ? &g_api : nullptr; }
const KilnGateInternalApi* table_internal() { return g_real ? &g_internal : nullptr; }
void for_each_record(uint32_t w, bool saved_only, const std::function<void(const Record&)>& fn) { g_real->for_each_record(w, saved_only, fn); }
KilnResult persist_key(uint32_t f, const KilnGateKey& k, std::string* out) { return g_real->persist_key(f, k, out); }
KilnResult match_key(uint32_t f, std::string_view p, KilnGateKey* out) { return g_real->match_key(f, p, out); }
int32_t key_alive(uint32_t f, const KilnGateKey& k) { return g_real->key_alive(f, k); }
uint32_t field_by_name(std::string_view r, std::string_view f) { return g_real->field_by_name(r, f); }
uint32_t field_by_lock_id(std::string_view r, uint32_t id) { return g_real->field_by_lock_id(r, id); }
uint32_t field_flags(uint32_t f) { return g_real->field_flags(f); }
ModState mod_state(std::string_view mod) { return g_real->mod_state(mod); }
std::optional<ModState> hosted_state(std::string_view mod) { return g_real->hosted_state(mod); }  // G5b
KilnResult restore(const Record& r, std::string* why) { return g_real->restore(r, why); }
KilnResult remove_absent(const Record& r) { return g_real->remove_absent(r); }
void report_unmatched(std::string_view r, std::string_view k, std::string_view m, std::string_view why) { g_real->report_unmatched(r, k, m, why); }
void set_request_sink(RequestSink fn, void* user) { g_real->set_request_sink(fn, user); }
void complete_request(uint64_t t, const KilnGateResult& r) { g_real->complete_request(t, r); }
KilnResult apply_request(KilnOwner a, const KilnGateWrite& w, std::string_view src, uint64_t* t) { return g_real->apply_request(a, w, src, t); }
KilnResult accepted_result(uint64_t t, KilnGateResult* out) { return g_real->accepted_result(t, out); }
uint64_t change_serial(uint32_t w) { return g_real->change_serial(w); }
void set_view(uint32_t f, const KilnGateKey& k, const std::vector<HoldView>& h) { g_real->set_view(f, k, h); }
}  // namespace kiln::gate

namespace {
using namespace gt;
namespace gs = kiln::gate_save;

// Kiln.Saves' keys, standing in: a creature is "t:wolf@<id>" (its place, matched back to the same id after the restart)
struct Keys final : gs::Host {
    bool waiting = false;
    bool persist(const std::string&, const gs::Key& live, std::string& text) override {
        if (live.kind != KILN_GATE_KEY_ENTITY) return false;
        text = "t:wolf@" + std::to_string(live.a);
        return true;
    }
    gs::Match match(const std::string&, const std::string& text, gs::Key& live, std::string&) override {
        if (waiting) return gs::Match::Waiting;
        unsigned long long a = 0;
        if (std::sscanf(text.c_str(), "t:wolf@%llu", &a) != 1) return gs::Match::NoMatcher;
        live = gs::Key{KILN_GATE_KEY_ENTITY, a, 1};
        return gs::Match::Matched;
    }
    gs::OwnerState owner_state(const std::string&) override { return gs::OwnerState::Unknown; }  // the core's order rows decide here
};

// a world: the core, its Gate and the creature binder with ids.lock ids on its fields (health 1, stamina 7)
struct World {
    Core core;
    std::unique_ptr<kiln::gate::Gate> g;
    Creatures cr;
    KilnOwner svc = 0;
    uint64_t step = 0;
    // restore: buffs (a list) and level are values the binder keeps itself (KILN_GATE_F_RESTORE: nothing the game saves),
    // with ids.lock ids 9 and 4
    explicit World(uint32_t side = KILN_SIDE_SERVER, bool restore = false) {
        core.side = side;
        if (side == KILN_SIDE_CLIENT) {  // a joined client: its own world only (a hosting one writes the server's itself)
            core.worlds[KILN_WORLD_SERVER] = false;
            core.worlds[KILN_WORLD_CLIENT] = true;
        }
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<kiln::gate::Gate>(core.env());
        core.gate = g.get();
        g_real = g.get();
        g_core_env = &core;
        svc = core.make("service:kiln-combat");
        cr.build();
        cr.descs[0].lock_id = 1;
        cr.descs[1].lock_id = 7;
        if (restore) {
            cr.descs[3].lock_id = 4;
            cr.descs[3].flags |= KILN_GATE_F_RESTORE;
            cr.descs[5].lock_id = 9;
            cr.descs[5].flags |= KILN_GATE_F_RESTORE;
        }
        g->register_kind(svc, &cr.kind, &cr.kind_id, &cr.first);
        for (uint64_t i = 1; i <= 8; ++i) cr.spawn(i);
    }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
};

std::vector<uint64_t> take_tickets(const KilnGateNetApi* net) {
    char buf[8192];
    size_t len = 0;
    if (net->take_requests(buf, sizeof buf, &len) != KILN_OK) return std::vector<uint64_t>{0};
    std::vector<uint64_t> tickets;
    for (const auto& row : nlohmann::json::parse(buf, buf + len))
        tickets.push_back(nlohmann::json::parse(row.get<std::string>()).at("ticket").get<uint64_t>());
    return tickets;
}

// Test the shipping entity key formatter and a temporary refusal on this Gate alone.
void request_keys() {
    namespace schema = kiln::gate::schema;
    World c(KILN_SIDE_CLIENT);
    auto& gate = *c.g;
    const auto* net = kiln::gate_net::table();
    const auto owner = c.core.make("mod:author");
    const auto acceptor = c.core.make("mod:acceptor");
    KilnGateInternalApi api = g_internal;
    api.kind_desc_size = sizeof(KilnGateKindDesc);
    api.bind_write_size = sizeof(KilnGateBindWrite);
    api.register_kind = [](KilnOwner svc, const KilnGateKindDesc* desc, uint32_t* kind, uint32_t* first) {
        return g_real->register_kind(svc, desc, kind, first);
    };
    kiln::clientgate::Kind markers(schema::kPlayerMarkersRegistry, schema::kPlayerMarkersFields, schema::kPlayerMarkersFieldCount,
        schema::kPlayerMarkersActions, schema::kPlayerMarkersActionCount, schema::kPlayerMarkersKey,
        KILN_WORLD_SERVER, schema::kPlayerMarkersSide, {});
    struct Calls { unsigned count = 0; KilnOwner owner = 0; KilnGateKey key{}; } calls;
    markers.table().on(schema::kPlayerMarkersActSuppress, [](void* u, kiln::gate::actions::Call& call) {
        auto& seen = *static_cast<Calls*>(u);
        ++seen.count;
        seen.owner = call.w.owner;
        seen.key = call.key;
        call.applied();
    }, &calls);
    check(markers.attach(&api, nullptr, c.svc), "keys: registered unchanged playerMarkers kind");
    gate.world_started(KILN_WORLD_CLIENT, 1);
    auto w = wr(markers.field(schema::kPlayerMarkersFieldSuppress), KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_HOLDER, 100, 0},
                vi(0), KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks(R"({"key":"camp"})");
    uint64_t t = 0;
    c.core.worlds[KILN_WORLD_SERVER] = true;
    gate.world_started(KILN_WORLD_SERVER, 1);
    check(gate.write(owner, &w, &t) == KILN_OK && t, "keys: submitted holder as a local recipient");
    c.turn();
    const auto local = res(gate, t);
    check(local.outcome == KILN_GATE_REFUSED && has(local.reason, "gate:no_key") && !calls.count,
          "keys: a holder is no local entity recipient");
    gate.world_stopping(KILN_WORLD_SERVER);
    c.core.worlds[KILN_WORLD_SERVER] = false;
    net->client_channel(1);
    std::vector<std::string> notices;
    KilnHandle sub = 0;
    gate.subscribe(owner, 1u << KILN_GATE_REFUSED, [](const KilnGateResult*, KilnStr ref, void* user) {
        static_cast<std::vector<std::string>*>(user)->emplace_back(ref.ptr, ref.len);
    }, &notices, &sub);
    auto take = [&] {
        char buf[4096];
        size_t len = 0;
        if (net->take_requests(buf, sizeof buf, &len) != KILN_OK) return nlohmann::json();
        return nlohmann::json::parse(buf, buf + len);
    };
    for (bool explicit_request : {false, true}) {
        const auto rc = explicit_request ? gate.request(owner, &w, &t) : gate.write(owner, &w, &t);
        const auto result = res(gate, t);
        const auto wrong = take();
        check(rc == KILN_OK && t && result.field == w.field && result.outcome == KILN_GATE_REFUSED &&
                  has(result.reason, "gate:no_key"), "keys: a joined holder is refused before encoding");
        check(wrong.is_array() && wrong.empty(), "keys: holder must leave an empty outbox, got " + wrong.dump());
    }
    gate.turn(KILN_WORLD_CLIENT, 1);
    check(notices == std::vector<std::string>(2, "playerMarkers.suppress"),
          "keys: the client gets both refusals without inventing an entity ref");
    w.field = markers.field(schema::kPlayerMarkersFieldSend);
    check(gate.write(owner, &w, &t) == KILN_OK && has(res(gate, t).reason, "gate:no_key") && take().empty(),
          "keys: send also refuses a holder before encoding");
    gate.turn(KILN_WORLD_CLIENT, 2);
    check(gate.set_mapping(w.field, KILN_REGISTRY_UNPROVEN, ks("test mapping")) == KILN_OK,
          "keys: simulate a build where the action is unavailable");
    check(gate.write(owner, &w, &t) == KILN_OK && has(res(gate, t).reason, "gate:unproven") && take_tickets(net).empty(),
          "keys: the unproven mapping still takes precedence");
    notices.clear();
    w.key = kiln::clientgate::entity(100);
    check(gate.request(owner, &w, &t) == KILN_OK && has(res(gate, t).reason, "gate:unproven") &&
              res(gate, t).outcome == KILN_GATE_REFUSED, "keys: a valid recipient cannot bypass an unproven mapping");
    gate.turn(KILN_WORLD_CLIENT, 3);
    check(notices == std::vector<std::string>{"playerMarkers.send", "playerMarkers[e:100].send"},
          "keys: both mapping refusals reach the joined client with honest refs");
    notices.clear();
    gate.unsubscribe(sub);
    w.field = markers.field(schema::kPlayerMarkersFieldSuppress);
    w.key.a = (1ull << 32) + 100;
    check(gate.request(owner, &w, &t) == KILN_OK && has(res(gate, t).reason, "gate:no_key") && take().empty(),
          "keys: an unrepresentable entity cannot reach the outbox");
    w.key = kiln::clientgate::entity(100);
    check(gate.write(owner, &w, &t) == KILN_OK && t, "keys: a joined entity can still request the action");
    const auto batch = take();
    check(batch.size() == 1 && nlohmann::json::parse(batch[0].get<std::string>()).at("ref") == "playerMarkers[e:100].suppress",
          "keys: only the real entity request leaves the outbox");
    if (batch.size() == 1) {
        const auto wire = batch[0].get<std::string>();
        char why[160]{};
        c.core.worlds[KILN_WORLD_SERVER] = true;
        gate.world_started(KILN_WORLD_SERVER, 2);
        uint64_t accepted = 0;
        check(net->accept(acceptor, ks(wire), ks("client via acceptor"), &accepted, why, sizeof why) == KILN_OK && accepted,
              "keys: explicit acceptance under the server mod");
        c.turn();
        check(res(gate, accepted).outcome == KILN_GATE_APPLIED && calls.count == 1 && calls.owner == acceptor &&
                  calls.key.kind == KILN_GATE_KEY_ENTITY && calls.key.a == 100 && !calls.key.b,
              "keys: exactly one accepted entity action reaches the handler");
        KilnGateResult expired{};
        expired.size = sizeof expired;
        check(res(gate, accepted).outcome == KILN_GATE_APPLIED && gate.result(accepted, &expired) == KILN_ERR_NOT_FOUND,
              "reply: two public reads consume the accepted ticket");
        uint32_t outcome = 0;
        check(net->result(accepted, &outcome, why, sizeof why) == KILN_OK && outcome == KILN_GATE_APPLIED &&
                  gate.result(accepted, &expired) == KILN_ERR_NOT_FOUND,
              "reply: the network still sees the actual answer after public reads");
        check(net->request_result(t, KILN_GATE_APPLIED, ks("")) == KILN_OK && res(gate, t).outcome == KILN_GATE_APPLIED,
              "keys: the reply belongs to the valid client ticket");
    }
    net->client_channel(0);
}

void request_world_key() {
    World c(KILN_SIDE_CLIENT);
    auto& gate = *c.g;
    const auto* net = kiln::gate_net::table();
    const auto owner = c.core.make("mod:author");
    const auto acceptor = c.core.make("mod:acceptor");
    // chat, ecs and repl use a WORLD action with a resolver and no formatter.
    unsigned calls = 0;
    WorldState world;
    world.build();
    world.kind.user = &calls;
    world.kind.read = [](void*, const KilnGateKey*, uint32_t, KilnContentValue*) -> KilnResult {
        return KILN_ERR_INVALID_ARGUMENT;
    };
    world.kind.write = nullptr;
    world.kind.registry = ks("chat");
    world.descs[0] = Creatures::fd("say", 1, 0, KILN_GATE_CADENCE_STEP, KILN_GATE_F_ACTION);
    world.kind.resolve_key = [](void*, KilnStr text, KilnGateKey* key) -> KilnResult {
        if (std::string_view(text.ptr, text.len) != "world") return KILN_ERR_NOT_FOUND;
        *key = kiln::clientgate::world_key();
        return KILN_OK;
    };
    world.kind.action = [](void* u, const KilnGateKey* key, const KilnGateBindWrite*, KilnGateResult*) -> KilnResult {
        if (key->kind != KILN_GATE_KEY_WORLD) return KILN_ERR_NOT_FOUND;
        ++*static_cast<unsigned*>(u);
        return KILN_OK;
    };
    check(gate.register_kind(c.svc, &world.kind, &world.kind_id, &world.first) == KILN_OK, "keys: world action registered");
    gate.world_started(KILN_WORLD_CLIENT, 1);
    net->client_channel(1);
    auto w = wr(world.first, {}, vi(0), KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks("{}");
    uint64_t a = 0, b = 0;
    gate.write(owner, &w, &a);
    w.field = 0;
    w.ref = ks("chat.say");
    gate.request(owner, &w, &b);
    char buf[4096];
    size_t n = 0;
    check(a && b && net->take_requests(buf, sizeof buf, &n) == KILN_OK, "keys: both world shorthand requests taken");
    const auto batch = nlohmann::json::parse(buf, buf + n);
    c.core.worlds[KILN_WORLD_SERVER] = true;
    gate.world_started(KILN_WORLD_SERVER, 1);
    std::vector<uint64_t> accepted;
    for (const auto& row : batch) {
        const auto wire = row.get<std::string>();
        check(nlohmann::json::parse(wire).at("ref") == "chat[world].say", "keys: world shorthand encodes as world");
        char why[160]{};
        uint64_t t = 0;
        if (net->accept(acceptor, ks(wire), ks("client via acceptor"), &t, why, sizeof why) == KILN_OK)
            accepted.push_back(t);
    }
    c.turn();
    check(accepted.size() == 2 && calls == 2, "keys: both world requests resolve and run once after acceptance");
    net->client_channel(0);
}

void request_definition_keys() {
    World c(KILN_SIDE_CLIENT);
    auto& gate = *c.g;
    const auto* net = kiln::gate_net::table();
    const auto owner = c.core.make("mod:author");
    Items items, defs;
    items.add(gate, c.svc);
    KilnGateField field{};
    field.size = sizeof field;
    KilnGateKey key{};
    check(gate.resolve(ks("items[game:wood].maxStack"), &field, &key) == KILN_OK && key.a == 1,
          "keys: Gate interned the first definition");
    // Like registry_live, this binder numbers its own ids from one.
    std::string id = "game:stone";
    defs.build();
    defs.kind.registry = ks("defs");
    defs.kind.user = &id;
    defs.kind.write = nullptr;
    defs.kind.resolve_key = [](void* u, KilnStr text, KilnGateKey* out) -> KilnResult {
        if (std::string_view(text.ptr, text.len) != *static_cast<std::string*>(u)) return KILN_ERR_NOT_FOUND;
        *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ID, 1, 0};
        return KILN_OK;
    };
    defs.kind.format_key = [](void* u, const KilnGateKey* k, char* buf, size_t cap, size_t* len) -> KilnResult {
        if (k->a != 1) return KILN_ERR_NOT_FOUND;
        const auto& name = *static_cast<std::string*>(u);
        *len = name.size();
        if (cap <= *len) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, name.c_str(), *len + 1);
        return KILN_OK;
    };
    check(gate.register_kind(c.svc, &defs.kind, &defs.kind_id, &defs.first) == KILN_OK, "keys: binder has its own ids");
    gate.world_started(KILN_WORLD_CLIENT, 1);
    net->client_channel(1);
    for (int i = 0; i < 2; ++i) {
        if (i) id += std::string(260, 'a');
        const std::string ref = "defs[" + id + "].maxStack";
        auto w = wr(0, {}, vi(30));
        w.ref = ks(ref);
        uint64_t t = 0;
        char buf[4096];
        size_t n = 0;
        check(gate.request(owner, &w, &t) == KILN_OK && t && net->take_requests(buf, sizeof buf, &n) == KILN_OK,
              "keys: requested a binder definition");
        const auto batch = nlohmann::json::parse(buf, buf + n);
        check(batch.size() == 1 && nlohmann::json::parse(batch[0].get<std::string>()).at("ref") == ref,
              "keys: the complete binder id survives a colliding Gate id");
    }
    auto bad = wr(defs.first, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ID, 99, 0}, vi(30));
    uint64_t t = 0;
    check(gate.write(owner, &bad, &t) == KILN_OK && res(gate, t).outcome == KILN_GATE_REFUSED &&
              take_tickets(net).empty(), "keys: a failed formatter cannot turn a diagnostic string into another id");
    net->client_channel(0);
}

// The registry removes an owner before dispatching its observers. The server thread
// publishes a new world before its STARTED callbacks. The client can run Pre in either gap.
void request_boundaries() {
    World c(KILN_SIDE_CLIENT);
    auto& gate = *c.g;
    const auto* net = kiln::gate_net::table();
    const auto client = KILN_WORLD_CLIENT, server = KILN_WORLD_SERVER;
    gate.world_started(client, 1);
    net->client_channel(1);
    const auto retired = c.core.make("mod:author");
    auto w = wr(c.cr.field(6), Creatures::key(1), vi(0), KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks("{}");
    auto ask = [&](KilnOwner mod) {
        uint64_t t = 0;
        return gate.request(mod, &w, &t) == KILN_OK ? t : 0;
    };
    const auto sent = ask(retired);
    check(take_tickets(net) == std::vector{sent}, "boundary: the old owner's first request was handed off");
    const auto old = ask(retired);
    size_t needed = 0;
    net->take_requests(nullptr, 0, &needed);
    c.core.ids.erase(retired);
    const auto author = c.core.make("mod:author");
    const auto fresh = ask(author);
    check(take_tickets(net) == std::vector{fresh} && res(gate, old).outcome == KILN_GATE_DROPPED,
          "boundary: sizing retry excludes a retired owner even before its Gate observer");
    gate.owner_revoked(retired);
    net->request_result(fresh, KILN_GATE_APPLIED, ks(""));

    // This request is still resolving its key when the client starts hosting.
    struct Resolving : Creatures { std::barrier<> pause{2}; } target;
    target.registry = "resolving";
    target.build();
    target.kind.resolve_key = [](void* u, KilnStr, KilnGateKey* key) -> KilnResult {
        auto& pause = static_cast<Resolving*>(static_cast<Creatures*>(u))->pause;
        pause.arrive_and_wait();
        pause.arrive_and_wait();
        *key = Creatures::key(1);
        return KILN_OK;
    };
    gate.register_kind(c.svc, &target.kind, &target.kind_id, &target.first);
    target.spawn(1);
    const auto queued = ask(author);
    uint64_t crossing = 0;
    std::thread writer([&] {
        auto text = w;
        text.field = 0;
        text.ref = ks("resolving[e:1.1].heal");
        gate.write(author, &text, &crossing);
    });
    target.pause.arrive_and_wait();
    c.core.worlds[server] = true;
    check(take_tickets(net).empty() && res(gate, queued).outcome == KILN_GATE_DROPPED,
          "boundary: the published local server closes the remote route before its STARTED observer");
    gate.world_started(server, 1);
    target.pause.arrive_and_wait();
    writer.join();
    const auto hosted = ask(author);
    gate.turn(server, 1);
    check(crossing && res(gate, crossing).outcome == KILN_GATE_DROPPED && target.calls.empty() &&
              res(gate, hosted).outcome == KILN_GATE_APPLIED && c.cr.calls.size() == 1,
          "boundary: a joined request cannot become a local action while resolving its key");
    // The real result still belongs to the original owner, field and wire ref,
    // even if both the mod and the binder have been replaced before delivery.
    gate.turn(client, 1);
    std::vector<std::string> heard;
    KilnHandle sub = 0, other = 0;
    auto record = [](const KilnGateResult*, KilnStr ref, void* u) {
        static_cast<std::vector<std::string>*>(u)->emplace_back(ref.ptr, ref.len);
    };
    gate.subscribe(author, 1u << KILN_GATE_APPLIED, record, &heard, &sub);
    gate.subscribe(author, KILN_GATE_NOTICE_ALL_OWNERS | (1u << KILN_GATE_APPLIED), record, &heard, &other);
    c.core.revoke(c.svc);
    Creatures replacement;
    replacement.add(gate, c.core.make("service:kiln-combat"));
    gate.world_started(client, 2);
    check(net->request_result(sent, KILN_GATE_APPLIED, ks("")) == KILN_OK && res(gate, sent).field == w.field &&
              res(gate, sent).outcome == KILN_GATE_APPLIED, "boundary: the real reply keeps the retired field handle");
    gate.turn(client, 2);
    check(heard == std::vector<std::string>{"creatureState[e:1.1].heal"},
          "boundary: only the all-owner observer gets the original ref after owner and binder replacement");
    gate.unsubscribe(sub);
    gate.unsubscribe(other);
    net->client_channel(0);
}

// Joined clients hand off to the real network service. Successful take_requests is the
// local point of no return. A size query or a call that did not fit leaves the work unsent.
void request_lifetimes() {
    World c(KILN_SIDE_CLIENT);
    auto& gate = *c.g;
    const auto* net = kiln::gate_net::table();
    const auto client = KILN_WORLD_CLIENT;
    gate.world_started(client, 1);
    net->client_channel(1);
    const auto author = c.core.make("mod:author");
    const auto other = c.core.make("mod:other");
    auto w = wr(c.cr.field(6), Creatures::key(1), vi(0), KILN_GATE_OP_SET, KILN_GATE_ACTION);
    w.json = ks("{}");
    auto submit = [&](KilnOwner owner, bool explicit_request = false) {
        uint64_t t = 0;
        const auto rc = explicit_request ? gate.request(owner, &w, &t) : gate.write(owner, &w, &t);
        return rc == KILN_OK ? t : 0;
    };
    auto drain = [&] { return take_tickets(net); };
    auto outcome = [&](uint64_t t, uint32_t expected) {
        const auto r = res(gate, t);
        return t && r.outcome == expected && r.ticket == t && (r.flags & KILN_GATE_RESULT_REQUEST) && r.field == w.field;
    };
    std::map<uint64_t, unsigned> notices;
    KilnHandle sub = 0;
    gate.subscribe(other, KILN_GATE_NOTICE_ALL_OWNERS | (1u << KILN_GATE_DROPPED) | (1u << KILN_GATE_APPLIED) |
                   (1u << KILN_GATE_UNCERTAIN) | (1u << KILN_GATE_REFUSED),
                   [](const KilnGateResult* r, KilnStr, void* u) {
                       ++(*static_cast<std::map<uint64_t, unsigned>*>(u))[r->ticket];
                   }, &notices, &sub);
    const auto sent = submit(author);
    gate.world_started(client, 1);
    gate.world_started(KILN_WORLD_PREDICTION, 1);
    gate.world_started(KILN_WORLD_PREDICTION, 2);
    net->client_channel(1);
    check(sent && drain() == std::vector{sent}, "outbox: same session, channel refresh and prediction turnover preserve a request");
    const auto a = submit(author), b = submit(other, true);
    size_t needed = 0;
    check(net->take_requests(nullptr, 0, &needed) == KILN_ERR_BUFFER_TOO_SMALL && needed > 2,
          "outbox: the sizing call leaves the requests unsent");
    gate.world_started(client, 2);
    check(outcome(a, KILN_GATE_DROPPED) && outcome(b, KILN_GATE_DROPPED),
          "outbox: replacement without STOPPING settles both owners before the next network tick");
    const auto fresh = submit(other);
    check(fresh && drain() == std::vector{fresh} && net->request_result(a, KILN_GATE_APPLIED, ks("")) == KILN_ERR_NOT_FOUND,
          "outbox: a larger buffer only returns new work and a dropped ticket cannot be answered");
    check(net->request_result(sent, KILN_GATE_APPLIED, ks("")) == KILN_OK && outcome(sent, KILN_GATE_APPLIED) &&
          net->request_result(sent, KILN_GATE_APPLIED, ks("")) == KILN_ERR_NOT_FOUND,
          "outbox: a sent request retains its original answer once while the connection stays open");
    const auto unsent = submit(author);
    net->client_channel(0);
    net->client_channel(1);
    check(outcome(fresh, KILN_GATE_UNCERTAIN) && outcome(unsent, KILN_GATE_REFUSED) && drain().empty() &&
          net->request_result(fresh, KILN_GATE_APPLIED, ks("")) == KILN_ERR_NOT_FOUND,
          "outbox: close and reopen settles unanswered vs unsent once and rejects late replies");
    check(outcome(sent, KILN_GATE_APPLIED) && outcome(unsent, KILN_GATE_REFUSED) && outcome(fresh, KILN_GATE_UNCERTAIN),
          "outbox: a second result read consumes the cached answers before notice delivery");
    gate.turn(client, 1);
    gate.turn(client, 2);
    check(notices.size() == 5 && notices[a] == 1 && notices[b] == 1 && notices[sent] == 1 &&
          notices[fresh] == 1 && notices[unsent] == 1, "outbox: one notice apiece for both drops, reply, disconnect and refusal");
    const auto stopping = submit(author, true);
    gate.world_stopping(client);
    check(outcome(stopping, KILN_GATE_DROPPED) && outcome(submit(other), KILN_GATE_REFUSED),
          "outbox: explicit stop settles outstanding work and a later stop subscriber cannot send");
    auto scalar = wr(c.cr.field(1), Creatures::key(1), vf(80));
    uint64_t late = 0;
    check(gate.request(other, &scalar, &late) == KILN_OK && res(gate, late).outcome == KILN_GATE_REFUSED,
          "outbox: a scalar request cannot enter the next session during STOPPING");
    const auto refused = submit(other);
    check(outcome(refused, KILN_GATE_REFUSED) && outcome(refused, KILN_GATE_REFUSED),
          "boundary: a stopped request is refused with its original ticket");
    gate.world_started(client, 3);
    gate.turn(client, 3);
    check(notices[refused] == 1, "boundary: a stopped request keeps its notice after both reads");
    gate.unsubscribe(sub);
    check(drain().empty(), "outbox: a restart cannot deliver pre-stop requests");

    // Pause after the sink looked up the owner but before it takes the outbox lock.
    for (int pass = 0; pass < 3; ++pass) {
        const auto sender = c.core.make("mod:writer");
        std::barrier pause(2);
        handoff = &pause;
        uint64_t t = 0;
        std::thread writer([&] { t = submit(sender, pass == 1); });
        pause.arrive_and_wait();
        if (pass == 0) gate.world_started(client, 4);
        if (pass == 1) {
            net->client_channel(0);
            net->client_channel(1);
        }
        if (pass == 2) c.core.revoke(sender);
        pause.arrive_and_wait();
        writer.join();
        handoff = nullptr;
        const auto valid = submit(other);
        const auto rows = drain();
        check(outcome(t, pass == 1 ? KILN_GATE_REFUSED : KILN_GATE_DROPPED) && valid && rows == std::vector{valid},
              "outbox: handoff cannot cross " + std::string(pass == 0 ? "world replacement" : pass == 1 ? "reconnect" : "revocation"));
        net->request_result(valid, KILN_GATE_APPLIED, ks(""));
    }
    const auto first = submit(other), revoked = submit(author);
    c.core.revoke(author);
    const auto last = submit(c.core.make("mod:author"));
    check(outcome(revoked, KILN_GATE_DROPPED) && first && last && drain() == std::vector{first, last},
          "outbox: retirement discards only its owner's work even if the same mod reloads");
    net->client_channel(0);
    net->client_channel(1);
    std::vector<uint64_t> full;
    for (size_t i = 0; i < kiln::gate_net::kOutboxLimit; ++i) full.push_back(submit(other));
    const auto overflow = submit(other);
    check(outcome(overflow, KILN_GATE_REFUSED) && has(res(gate, overflow).reason, "gate:queue_full"),
          "outbox: a genuinely full outbox refuses the extra request");
    gate.world_started(client, 5);
    const auto next = submit(other);
    check(std::all_of(full.begin(), full.end(), [&](auto t) { return outcome(t, KILN_GATE_DROPPED); }) &&
          next && drain() == std::vector{next}, "outbox: replacing a full queue frees its entire capacity before retry");
    check(net->request_result(next, KILN_GATE_PENDING, ks("")) == KILN_ERR_INVALID_ARGUMENT &&
          net->request_result(next, KILN_GATE_APPLIED, ks("")) == KILN_OK && outcome(next, KILN_GATE_APPLIED),
          "outbox: an intermediate answer cannot consume the only final receipt");
    const auto joined = submit(other);
    c.core.worlds[KILN_WORLD_SERVER] = true;
    gate.world_started(KILN_WORLD_SERVER, 1);
    const auto hosted = submit(other);
    gate.turn(KILN_WORLD_SERVER, 1);
    check(outcome(joined, KILN_GATE_DROPPED) && drain().empty() && res(gate, hosted).outcome == KILN_GATE_APPLIED &&
          c.cr.calls.size() == 1 && c.cr.calls.back().owner == other,
          "outbox: becoming the host ends remote work and applies fresh work locally once");
    net->client_channel(0);
}
}  // namespace

int main() {
    g_api.header = {sizeof g_api, KILN_GATE_VERSION};
    g_api.result = &t_result;
    g_api.resolve = &t_resolve;
    g_internal.header = {sizeof g_internal, KILN_GATE_INTERNAL_VERSION};
    g_internal.owner_info = &t_owner_info;

    // ---- a save ----
    std::vector<std::pair<std::string, std::string>> staged;
    {
        World w;
        w.g->set_mod_order(ks(R"([{"mod":"keep","gate":1,"state":"loaded"},{"mod":"gone","gate":1,"state":"loaded"}])"));
        const KilnOwner keep = w.core.make("mod:keep"), gone = w.core.make("mod:gone");
        KilnGateHold h = hd(w.cr.field(1), Creatures::key(1), KILN_GATE_MIN, vf(80));
        KilnHandle hh = 0;
        check(w.g->hold(keep, &h, &hh, nullptr) == KILN_OK, "core: keep holds stamina >= 80 on creature 1");
        KilnGateWrite wr1 = wr(w.cr.field(0), Creatures::key(2), vi(222));
        uint64_t t = 0;
        check(w.g->write(gone, &wr1, &t) == KILN_OK, "core: gone writes health 222 on creature 2 once");
        w.turn();
        check(w.cr.get(1).stamina == 80 && w.cr.get(2).health == 222, "core: both applied at the turn");
        gs::HostCore hc;
        Keys keys;
        gs::Engine e(hc, keys);
        e.set_kiln("test");
        staged = e.stage(3011, 0);
        const gs::Bundle b = staged.empty() ? gs::Bundle{} : gs::decode(staged[0].second).bundle;
        bool hold = false, once = false;
        for (const gs::Record& r : b.records) {
            hold |= r.kind == gs::Kind::Hold && r.owner == "keep" && r.key == "t:wolf@1" && r.field == 7 && r.name == "stamina" &&
                    r.hold == gs::kHoldMin && r.lo.f == 80 && r.base.f == 50;
            once |= r.kind == gs::Kind::Once && r.owner == "gone" && r.key == "t:wolf@2" && r.field == 1 && r.last.i == 222 && r.base.i == 100;
        }
        check(staged.size() == 1 && staged[0].first == "creatureState" && hold && once,
              "save: the core's hold and once rows staged as format 1 records (Kiln.Saves' keys, ids.lock ids, bounds, base, last)");
    }

    // Both keys appear while the final save is staging. The world stops before either queued operation runs.
    {
        World w;
        w.g->set_mod_order(ks(R"([{"mod":"keep","gate":1,"state":"loaded"}])"));
        gs::HostCore hc;
        Keys keys;
        gs::Engine e(hc, keys);
        keys.waiting = true;
        e.load(staged, 3011, 0);
        keys.waiting = false;
        const auto final_save = e.stage(3012, 1);
        const gs::Bundle b = final_save.empty() ? gs::Bundle{} : gs::decode(final_save.front().second).bundle;
        check(b.records.size() == 2, "final staging keeps both newly matched records until the turn takes them");
        w.g->world_stopping(KILN_WORLD_SERVER);
        w.g->world_started(KILN_WORLD_SERVER, 2);
        w.cr.ents[2].health = 222;
        e.load(final_save, 3012, 0);
        w.turn();
        check(w.g->stats(0).holds == 1 && w.cr.get(1).stamina == 80 && w.cr.get(2).health == 100,
              "the staged bundle re-arms exactly one hold and completes the absent owner's removal");
        const auto applied = e.stage(3013, 1);
        const gs::Bundle after = applied.empty() ? gs::Bundle{} : gs::decode(applied.front().second).bundle;
        check(after.records.size() == 1 && after.records.front().owner == "keep",
              "the next save contains the live hold once and omits the completed removal");
    }

    // ---- a restart: keep is loaded, gone is not installed, broken failed to load ----
    {
        World w;
        w.g->set_mod_order(ks(R"([{"mod":"keep","gate":1,"state":"loaded"},{"mod":"broken","gate":1,"state":"failed"}])"));
        {
            std::lock_guard l(w.cr.mu);
            w.cr.ents[2].health = 222;  // the game's save kept gone's value
        }
        gs::Bundle extra = gs::decode(staged[0].second).bundle;
        for (gs::Record& r : extra.records)
            if (r.owner == "keep") {
                r.owner = "broken";
                r.key = "t:wolf@3";
            }
        std::vector<gs::Record> only_broken;
        for (gs::Record& r : extra.records)
            if (r.owner == "broken") only_broken.push_back(r);
        extra.records = only_broken;
        gs::HostCore hc;
        Keys keys;
        gs::Engine e(hc, keys);
        e.load({{"creatureState", staged[0].second}, {"creatureState~1", gs::encode(extra)}}, 3011, 0);
        w.turn();
        check(w.cr.get(1).stamina == 80, "restart: keep's hold is re-armed in the core and holds the field");
        w.cr.ents[1].stamina = 10;  // the game lowers it
        w.turn();
        check(w.cr.get(1).stamina == 80, "restart: ... and the re-armed hold restores it at the next check");
        check(w.cr.get(2).health == 100, "restart: gone is not installed: its value reverted at the turn (compare-before-write)");
        check(w.cr.get(3).stamina == 50 && e.carried() == 1, "restart: broken failed to load: its hold set aside, never applied (Q2)");
        const std::string rep = report(*w.g);
        check(has(rep, R"("mod":"gone")") && has(rep, "reverted") && has(rep, "broken"),
              "restart: the core's report has the reverted row and the set-aside one");
        const auto again = e.stage(3012, 0);
        bool carried = false;
        for (const auto& [scope, text] : again)
            for (const gs::Record& r : gs::decode(text).bundle.records) carried |= r.owner == "broken" && r.parked == "owner_failed";
        check(carried, "restart: the next save keeps broken's record (set aside)");

        // ---- the server's side of kiln:gate on the real core ----
        const KilnOwner keep = w.core.make("mod:keep");
        const KilnGateNetApi* net = kiln::gate_net::table();
        const std::string req = kiln::gate_net::encode_request(
            kiln::gate_net::Request{77, "creatureState[e:2.1].health", KILN_GATE_ONCE, KILN_GATE_OP_SET, vi(300), "", 0, 0, "client-mod", "potion"});
        uint64_t ticket = 0;
        char why[160] = {};
        const std::string src = "client:76561198000000000 via keep";
        check(net->accept(keep, ks(req), ks(src), &ticket, why, sizeof why) == KILN_OK && ticket != 0, "server: an accepted request is queued in the core");
        uint32_t outcome = 0;
        check(net->result(ticket, &outcome, why, sizeof why) == KILN_OK && outcome == KILN_GATE_QUEUED &&
                  net->result(ticket, &outcome, why, sizeof why) == KILN_OK && outcome == KILN_GATE_QUEUED,
              "reply: polling an open request preserves its eventual answer");
        w.turn();
        check(w.cr.get(2).health == 300 && net->result(ticket, &outcome, why, sizeof why) == KILN_OK && outcome == KILN_GATE_APPLIED,
              "server: ... applied under the accepting mod's owner at the turn, its outcome APPLIED");
        KilnGateResult gone{};
        gone.size = sizeof gone;
        check(res(*w.g, ticket).outcome == KILN_GATE_APPLIED && res(*w.g, ticket).outcome == KILN_GATE_APPLIED &&
                  w.g->result(ticket, &gone) == KILN_ERR_NOT_FOUND,
              "reply: network polling leaves both public reads available");
        const auto missing = kiln::gate_net::encode_request(
            kiln::gate_net::Request{78, "creatureState[e:2.1].missing", KILN_GATE_ONCE, KILN_GATE_OP_SET, vi(20), "", 0, 0, "client-mod", ""});
        check(net->accept(keep, ks(missing), ks(src), &ticket, why, sizeof why) == KILN_OK &&
                  res(*w.g, ticket).outcome == KILN_GATE_REFUSED && res(*w.g, ticket).outcome == KILN_GATE_REFUSED &&
                  net->result(ticket, &outcome, why, sizeof why) == KILN_OK && outcome == KILN_GATE_REFUSED && has(why, "gate:unmapped"),
              "reply: an immediate refusal keeps its reason after both public reads");
        uint64_t serial = 0;
        std::string buf(4096, '\0');
        size_t len = 0;
        check(net->view_keys(&serial, buf.data(), buf.size(), &len) == KILN_OK && nlohmann::json::parse(buf.substr(0, len)).size() == 1,
              "server: the re-armed hold is the one key with a hold");
        std::string up(65536, '\0');
        const std::string interest = "[[1,1,1]]";
        check(net->view_next(9, ks(interest), 65536, KILN_GATE_NET_RESET, up.data(), up.size(), &len) == KILN_OK &&
                  has(up.substr(0, len), R"("m":"keep")") && has(up.substr(0, len), R"("f":"stamina")"),
              "server: a peer's join snapshot carries the hold (its mod, its field)");

        // a client-owned kind (G15: camera, UI) is each client's own: the server refuses a request for it before its mods
        Creatures cam;
        cam.registry = "cameraState";
        cam.side = KILN_SIDE_CLIENT;
        cam.world_kind = KILN_WORLD_CLIENT;
        cam.build();
        check(w.g->register_kind(w.svc, &cam.kind, &cam.kind_id, &cam.first) == KILN_OK, "server: a client-owned kind is known here too");
        char cw[160] = {};
        check(net->check(ks("cameraState[e:1.1].stamina"), cw, sizeof cw) == KILN_ERR_UNAVAILABLE && has(cw, "gate:client_owned"),
              "server: a request for a client-owned field is refused gate:client_owned before the mods see it");
        check(net->check(ks("creatureState[e:2.1].health"), cw, sizeof cw) == KILN_OK && cw[0] == 0,
              "server: a server-owned field goes on to the mods");
        check(net->check(ks("nosuch[e:1.1].x"), cw, sizeof cw) == KILN_OK, "server: a ref this Gate does not resolve is not refused there");
    }

    // ---- a list field and values a binder keeps itself, over a restart (G7's taming refunds, G8's lists) ----
    {
        std::vector<std::pair<std::string, std::string>> saved;
        {
            World w(KILN_SIDE_SERVER, true);
            w.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"},{"mod":"gone","gate":1,"state":"loaded"}])"));
            const KilnOwner tamer = w.core.make("mod:tamer"), gone = w.core.make("mod:gone");
            const std::string regen = R"(["regen"])", haste = R"(["haste"])";
            KilnGateWrite l1 = wr(w.cr.field(5), Creatures::key(4), KilnContentValue{});
            l1.json = ks(regen);
            KilnGateWrite l2 = wr(w.cr.field(5), Creatures::key(6), KilnContentValue{});
            l2.json = ks(haste);
            KilnGateWrite lv = wr(w.cr.field(3), Creatures::key(5), vi(7));
            KilnGateWrite hp = wr(w.cr.field(0), Creatures::key(7), vi(333));
            uint64_t t = 0;
            check(w.g->write(tamer, &l1, &t) == KILN_OK && w.g->write(gone, &l2, &t) == KILN_OK && w.g->write(tamer, &lv, &t) == KILN_OK &&
                      w.g->write(tamer, &hp, &t) == KILN_OK,
                  "lists: tamer's list op on creature 4, gone's on creature 6, tamer's level 7 on creature 5 and health 333 on 7");
            w.turn();
            check(w.cr.get(4).buffs == regen && w.cr.get(6).buffs == haste && w.cr.get(5).level == 7 && w.cr.get(7).health == 333,
                  "lists: all applied at the turn");
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.set_kiln("test");
            saved = e.stage(4000, 0);
            bool list = false, lvl = false, other = false;
            for (const auto& [scope, text] : saved)
                for (const gs::Record& r : gs::decode(text).bundle.records) {
                    list |= r.owner == "tamer" && r.key == "t:wolf@4" && r.field == 9 && r.kind == gs::Kind::Once && r.base.list == "[]" &&
                            r.last.list == regen;
                    other |= r.owner == "gone" && r.key == "t:wolf@6" && r.field == 9 && r.last.list == haste;
                    lvl |= r.owner == "tamer" && r.key == "t:wolf@5" && r.field == 4 && r.last.i == 7 && r.base.i == 1;
                }
            check(list && other, "lists: a list field's rows are staged with the list before the mod's first op and after its last");
            check(lvl, "lists: the binder-owned level's once row is staged");
        }
        {
            World w(KILN_SIDE_SERVER, true);  // a new process: the binder kept nothing (buffs [], level 1); the game kept health
            w.g->set_mod_order(ks(R"([{"mod":"tamer","gate":1,"state":"loaded"}])"));
            const KilnOwner tamer = w.core.make("mod:tamer");
            KilnGateWrite st = wr(w.cr.field(1), Creatures::key(8), vf(60));  // tamer's new instance is running (the Gate knows it)
            uint64_t t0 = 0;
            check(w.g->write(tamer, &st, &t0) == KILN_OK, "restart: tamer loaded and writes");
            {
                std::lock_guard l(w.cr.mu);
                w.cr.ents[6].buffs = R"([ "haste" ])";  // gone's list is still there (spaces: the binder's own text form)
                w.cr.ents[7].health = 333;             // the game's save kept tamer's health
            }
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.load(saved, 4000, 0);
            w.turn();
            size_t once_list = 0, once_level = 0, once_health = 0, revert_list = 0;
            {
                std::lock_guard l(w.cr.mu);
                for (const auto& c : w.cr.calls) {
                    once_list += c.bind == KILN_GATE_BIND_ONCE && c.field == 5 && c.a == 4 && (c.flags & KILN_GATE_BIND_F_SAVED) && c.json == R"(["regen"])";
                    once_level += c.bind == KILN_GATE_BIND_ONCE && c.field == 3 && c.a == 5 && (c.flags & KILN_GATE_BIND_F_SAVED) && c.value.i == 7;
                    once_health += c.bind == KILN_GATE_BIND_ONCE && c.field == 0;
                    revert_list += c.bind == KILN_GATE_BIND_REVERT && c.field == 5 && c.a == 6 && (c.flags & KILN_GATE_BIND_F_SAVED) && c.json == "[]";
                }
            }
            check(once_list == 1 && w.cr.get(4).buffs == R"(["regen"])",
                  "restart: tamer's saved list is written back to the binder that keeps it (BIND_ONCE, saved, the whole list)");
            check(once_level == 1 && w.cr.get(5).level == 7, "restart: tamer's binder-owned level 7 is written back (BIND_ONCE, saved)");
            check(once_health == 0 && w.cr.get(7).health == 333, "restart: a field the game saves is not written again (journal row only)");
            check(revert_list == 1 && w.cr.get(6).buffs == "[]",
                  "restart: gone is not installed: its list still held its value (compared as JSON), the list before it came back");
            const std::string rep = report(*w.g);
            check(has(rep, R"("mod":"gone")") && has(rep, "reverted"), "restart: the core's report has gone's reverted list");
            // the restored rows are the mod's journal rows again: the next save has them
            const auto again = e.stage(4001, 0);
            bool list = false, lvl = false;
            for (const auto& [scope, text] : again)
                for (const gs::Record& r : gs::decode(text).bundle.records) {
                    list |= r.owner == "tamer" && r.field == 9 && r.last.list == R"(["regen"])" && r.base.list == "[]";
                    lvl |= r.owner == "tamer" && r.field == 4 && r.last.i == 7;
                }
            check(list && lvl, "restart: the restored list and level rows are saved again");
            // tamer unloads: the restored level is reverted (compare-before-write) like any once row
            w.core.revoke(tamer);
            for (int i = 0; i < 40; ++i) w.turn();
            check(w.cr.get(5).level == 1, "restart: tamer removed later: its restored level reverts to the value before it");
        }
    }

    // ---- a KILN_GATE_F_RESTORE field with removal KEEP (e.g. taming.heldRefunds) of a missing mod stays set aside
    // (owner_missing, never dropped) across starts without that mod, while another loaded mod on the same field works
    // normally, and comes back when the missing mod returns ----
    {
        std::vector<std::pair<std::string, std::string>> saved1, saved2;
        const std::string refund_a = R"([{"item":"0x1","attempt":"a"}])";
        const std::string refund_b = R"([{"item":"0x2","attempt":"b"}])";
        {
            World w(KILN_SIDE_SERVER, true);
            w.g->set_mod_order(ks(R"([{"mod":"tamer-a","gate":1,"state":"loaded"},{"mod":"tamer-b","gate":1,"state":"loaded"}])"));
            const KilnOwner ta = w.core.make("mod:tamer-a"), tb = w.core.make("mod:tamer-b");
            KilnGateWrite wa = wr(w.cr.field(5), Creatures::key(4), KilnContentValue{});
            wa.json = ks(refund_a);
            wa.removal = KILN_GATE_REMOVAL_KEEP;
            KilnGateWrite wb = wr(w.cr.field(5), Creatures::key(6), KilnContentValue{});
            wb.json = ks(refund_b);
            wb.removal = KILN_GATE_REMOVAL_KEEP;
            uint64_t t = 0;
            check(w.g->write(ta, &wa, &t) == KILN_OK && w.g->write(tb, &wb, &t) == KILN_OK,
                  "restore-missing: both taming mods write KILN_GATE_F_RESTORE lists with KEEP");
            w.turn();
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.set_kiln("test");
            saved1 = e.stage(4100, 0);
        }
        // Start without tamer-b (tamer-a stays loaded), across multiple pumps past the 10-minute match window
        {
            World w(KILN_SIDE_SERVER, true);
            w.g->set_mod_order(ks(R"([{"mod":"tamer-a","gate":1,"state":"loaded"}])"));
            const KilnOwner ta = w.core.make("mod:tamer-a");
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            w.g->owner_info(ta, &info);
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.set_kiln("test");
            e.load(saved1, 4100, 0);
            w.turn();
            check(w.cr.get(4).buffs == refund_a && w.cr.get(6).buffs == "[]",
                  "restore-missing: only the loaded mod's list is restored; the missing mod's stays aside");
            check(e.carried() == 1, "restore-missing: the missing mod's KEEP restore record stays carried");
            const size_t rows_at_load = e.rows().size();
            e.pump(60 * 1000);
            e.pump(11 * 60 * 1000);
            check(e.carried() == 1 && e.rows().size() == rows_at_load,
                  "restore-missing: pumps past the match window neither drop it nor duplicate parked rows");
            const std::string rep = report(*w.g);
            check(has(rep, R"("mod":"tamer-b")") && has(rep, R"("outcome":"parked")") && has(rep, "owner_missing") &&
                      !has(rep, R"("mod":"tamer-b","ref":"creatureState[e:6.1].buffs","outcome":"kept")"),
                  "restore-missing: the core's report shows tamer-b parked as owner_missing, not kept/dropped");
            saved2 = e.stage(4101, 12 * 60 * 1000);
            bool saw_a = false, saw_b = false;
            for (const auto& [scope, text] : saved2)
                for (const gs::Record& r : gs::decode(text).bundle.records) {
                    saw_a |= r.owner == "tamer-a" && r.last.list == refund_a && r.parked.empty();
                    saw_b |= r.owner == "tamer-b" && r.last.list == refund_b && r.parked == "owner_missing" && r.missed == 0;
                }
            check(saw_a && saw_b,
                  "restore-missing: the save keeps tamer-a live and writes tamer-b back unchanged (owner_missing, missed 0)");
        }
        // Start with tamer-b back: its saved list is restored and it can write again
        {
            World w(KILN_SIDE_SERVER, true);
            w.g->set_mod_order(ks(R"([{"mod":"tamer-a","gate":1,"state":"loaded"},{"mod":"tamer-b","gate":1,"state":"loaded"}])"));
            const KilnOwner ta = w.core.make("mod:tamer-a"), tb = w.core.make("mod:tamer-b");
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            w.g->owner_info(ta, &info);
            w.g->owner_info(tb, &info);
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.load(saved2, 4101, 0);
            w.turn();
            check(e.carried() == 0 && w.cr.get(4).buffs == refund_a && w.cr.get(6).buffs == refund_b,
                  "restore-missing: when tamer-b returns, its saved list is restored once");
            KilnGateWrite clear = wr(w.cr.field(5), Creatures::key(6), KilnContentValue{});
            clear.json = ks("[]");
            clear.removal = KILN_GATE_REMOVAL_KEEP;
            uint64_t t = 0;
            check(w.g->write(tb, &clear, &t) == KILN_OK, "restore-missing: tamer-b can write again after return");
            w.turn();
            check(res(*w.g, t).outcome == KILN_GATE_APPLIED && w.cr.get(6).buffs == "[]",
                  "restore-missing: tamer-b's new write applies cleanly");
        }
    }

    // ---- a server stop: the mods unload before the final save (G9's lab1). A revoke while the session ends is no removal:
    // nothing is reverted or released, the final save stages the mods' records as live; the next load re-arms them (the
    // mod loads) or removes them (the mod was uninstalled meanwhile: D11 at the load) ----
    {
        std::vector<std::pair<std::string, std::string>> final_save;
        {
            World w;
            w.g->set_mod_order(ks(R"([{"mod":"lab","gate":1,"state":"loaded"}])"));
            const KilnOwner lab = w.core.make("mod:lab");
            KilnGateHold h = hd(w.cr.field(1), Creatures::key(1), KILN_GATE_PIN, vf(1.7));
            KilnHandle hh = 0;
            KilnGateWrite hp = wr(w.cr.field(0), Creatures::key(2), vi(300));
            uint64_t t = 0;
            check(w.g->hold(lab, &h, &hh, nullptr) == KILN_OK && w.g->write(lab, &hp, &t) == KILN_OK, "stop: lab pins stamina 1.7 and writes health 300");
            w.turn();
            w.g->session_ending(KILN_WORLD_SERVER);  // Kiln.Saves: the server is stopping (before the mods unload)
            w.core.revoke(lab);                      // Kiln.Host unloads it (server stopping)
            for (int i = 0; i < 40; ++i) w.turn();
            w.cr.ents[1].stamina = 9;                // the game changes it after the unload
            w.turn();
            const std::string rep = report(*w.g);
            bool removed = false;
            for (const char* o : {"reverted", "released", "kept", "drifted", "dropped"})
                removed |= has(rep, std::string(R"("outcome":")") + o + '"');
            check(w.cr.get(2).health == 300 && !removed,
                  "stop: the unload at a server stop reverts nothing and journals no removal");
            check(w.cr.get(1).stamina == 1.7, "stop: ... the hold stays armed to the end of the session");
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.set_kiln("test");
            final_save = e.stage(6000, 0);
            bool hold = false, once = false;
            for (const auto& [scope, text] : final_save)
                for (const gs::Record& r : gs::decode(text).bundle.records) {
                    hold |= r.owner == "lab" && r.kind == gs::Kind::Hold && r.key == "t:wolf@1" && r.lo.f == 1.7;
                    once |= r.owner == "lab" && r.kind == gs::Kind::Once && r.key == "t:wolf@2" && r.last.i == 300;
                }
            check(hold && once, "stop: the final save stages the unloaded mod's hold and once write as live records");
        }
        {
            World w;  // the restart, lab still installed: its pin is re-armed
            w.g->set_mod_order(ks(R"([{"mod":"lab","gate":1,"state":"loaded"}])"));
            {
                std::lock_guard l(w.cr.mu);
                w.cr.ents[2].health = 300;  // the game saved the health
            }
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.load(final_save, 6000, 0);
            w.turn();
            check(w.cr.get(1).stamina == 1.7 && w.cr.get(2).health == 300, "stop: after the restart the pin is re-armed and the write stays");
        }
        {
            World w;  // the restart, lab uninstalled meanwhile: D11 at the load
            w.g->set_mod_order(ks("[]"));
            {
                std::lock_guard l(w.cr.mu);
                w.cr.ents[2].health = 300;
            }
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.load(final_save, 6000, 0);
            w.turn();
            check(w.cr.get(2).health == 100 && has(report(*w.g), R"("outcome":"reverted")"),
                  "stop: ... uninstalled meanwhile: its write is reverted at the next load (D11)");
        }
        {
            World w;  // without the stop: an unload is a removal, as before
            const KilnOwner lab = w.core.make("mod:lab");
            KilnGateWrite hp = wr(w.cr.field(0), Creatures::key(2), vi(300));
            uint64_t t = 0;
            w.g->write(lab, &hp, &t);
            w.turn();
            w.core.revoke(lab);
            for (int i = 0; i < 40; ++i) w.turn();
            check(w.cr.get(2).health == 100, "stop: ... an unload in a running session still reverts (D11)");
        }
    }

    // ---- a hold on a character who leaves (key_alive 2, away): kept armed and unchecked, saved by the stop's final save,
    // re-armed after the restart while the character is still away, and holding again when the character joins (G8's
    // lab r2: the hold check dropped it as "the key names nothing now") ----
    {
        std::vector<std::pair<std::string, std::string>> final_save;
        {
            World w;
            w.g->set_mod_order(ks(R"([{"mod":"keep","gate":1,"state":"loaded"}])"));
            const KilnOwner keep = w.core.make("mod:keep");
            KilnGateHold h = hd(w.cr.field(1), Creatures::key(3), KILN_GATE_PIN, vf(1.7));
            KilnHandle hh = 0;
            check(w.g->hold(keep, &h, &hh, nullptr) == KILN_OK, "away: keep pins stamina 1.7 on character 3");
            w.turn();
            check(w.cr.get(3).stamina == 1.7, "away: ... applied while the character is here");
            {
                std::lock_guard l(w.cr.mu);
                w.cr.away.insert(3);  // the character leaves
            }
            for (int i = 0; i < 40; ++i) w.turn();
            size_t holds = 0;
            w.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& r) { holds += r.hold && r.key.a == 3; });
            check(holds == 1 && !has(report(*w.g), R"("outcome":"dropped)"), "away: the character left: its hold is kept, not dropped");
            w.g->session_ending(KILN_WORLD_SERVER);
            w.core.revoke(keep);
            for (int i = 0; i < 5; ++i) w.turn();
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.set_kiln("test");
            final_save = e.stage(7000, 0);
            bool staged = false;
            for (const auto& [scope, text] : final_save)
                for (const gs::Record& r : gs::decode(text).bundle.records) staged |= r.owner == "keep" && r.kind == gs::Kind::Hold && r.key == "t:wolf@3";
            check(staged, "away: the stop's final save has the away character's hold");
        }
        {
            World w;  // the restart: the character is not in game yet
            w.g->set_mod_order(ks(R"([{"mod":"keep","gate":1,"state":"loaded"}])"));
            const KilnOwner keep = w.core.make("mod:keep");
            KilnGateWrite st = wr(w.cr.field(1), Creatures::key(8), vf(60));
            uint64_t t0 = 0;
            w.g->write(keep, &st, &t0);  // keep is running
            {
                std::lock_guard l(w.cr.mu);
                w.cr.away.insert(3);
            }
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.load(final_save, 7000, 0);
            for (int i = 0; i < 40; ++i) w.turn();
            size_t holds = 0;
            w.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& r) { holds += r.hold && r.key.a == 3; });
            check(holds == 1 && !has(report(*w.g), R"("outcome":"dropped)"), "away: after the restart the hold is re-armed while the character is away");
            {
                std::lock_guard l(w.cr.mu);
                w.cr.away.erase(3);  // the character joins
                w.cr.ents[3].stamina = 9;
            }
            w.turn();
            check(w.cr.get(3).stamina == 1.7, "away: the character joins: the hold is back");
        }
    }

    // ---- READ-NATIVE A2: a hold a hot reload did not take again ended while its character was away: the stop's final save
    // marks what it left "released", and the next start, with the mod running, reverts it once the character joins instead
    // of giving it to the mod ----
    {
        std::vector<std::pair<std::string, std::string>> final_save;
        KilnGateOwnerInfo info{};
        info.size = sizeof info;
        {
            World w;
            w.g->set_mod_order(ks(R"([{"mod":"rel","gate":1,"state":"loaded"}])"));
            const KilnOwner r1 = w.core.make("mod:rel");
            KilnGateHold h = hd(w.cr.field(0), Creatures::key(3), KILN_GATE_MIN, vi(900));
            KilnHandle hh = 0;
            check(w.g->hold(r1, &h, &hh, nullptr) == KILN_OK, "released: rel raises character 3's health to 900");
            w.turn();
            {
                std::lock_guard l(w.cr.mu);
                w.cr.away.insert(3);  // the character leaves
            }
            w.g->mod_reload(ks("rel"), KILN_GATE_RELOAD_BEGIN);
            w.core.revoke(r1);
            w.turn();
            const KilnOwner r2 = w.core.make("mod:rel");
            w.g->owner_info(r2, &info);
            w.g->mod_reload(ks("rel"), KILN_GATE_RELOAD_END);
            for (int i = 0; i < 5; ++i) w.turn();  // the hold not taken again ends while the character is away
            w.g->session_ending(KILN_WORLD_SERVER);
            w.core.revoke(r2);
            for (int i = 0; i < 5; ++i) w.turn();
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.set_kiln("test");
            final_save = e.stage(7100, 0);
            bool marked = false;
            for (const auto& [scope, text] : final_save)
                for (const gs::Record& r : gs::decode(text).bundle.records)
                    marked |= r.owner == "rel" && r.kind == gs::Kind::Once && r.key == "t:wolf@3" && r.released && r.last.i == 900;
            check(marked, "released: the stop's final save has what the ended hold left, marked released");
        }
        {
            World w;  // the restart: the mod runs, the character is not in game yet
            w.g->set_mod_order(ks(R"([{"mod":"rel","gate":1,"state":"loaded"}])"));
            w.g->owner_info(w.core.make("mod:rel"), &info);
            {
                std::lock_guard l(w.cr.mu);
                w.cr.away.insert(3);
                w.cr.ents[3].health = 900;  // the game saved the value the hold left
            }
            gs::HostCore hc;
            Keys keys;
            gs::Engine e(hc, keys);
            e.load(final_save, 7100, 0);
            for (int i = 0; i < 40; ++i) w.turn();
            check(w.cr.get(3).health == 900 && e.carried() == 1, "released: after the restart it waits for the character, not adopted");
            {
                std::lock_guard l(w.cr.mu);
                w.cr.away.erase(3);  // the character joins
            }
            e.pump(1000);
            w.turn();
            check(w.cr.get(3).health == 100 && e.carried() == 0 &&
                      has(report(*w.g), R"("mod":"rel","ref":"creatureState[e:3.1].health","outcome":"reverted")"),
                  "released: ... reverted when the character joins, though its mod runs (900 -> 100)");
        }
    }

    // ---- an uninstalled mod's record whose key names nothing at the load (a character not in game) waits for it ----
    {
        World w;
        w.g->set_mod_order(ks("[]"));
        {
            std::lock_guard l(w.cr.mu);
            w.cr.ents.erase(6);  // not here now
        }
        gs::Bundle b;
        b.registry = "creatureState";
        b.schema = "0.1.0";
        gs::Record r;
        r.key = "t:wolf@6", r.field = 1, r.name = "health", r.owner = "gone2", r.generation = 1, r.kind = gs::Kind::Once;
        r.base.type = gs::kCvInt, r.base.i = 100, r.last.type = gs::kCvInt, r.last.i = 444;
        b.records = {r};
        gs::HostCore hc;
        Keys keys;
        gs::Engine e(hc, keys);
        e.load({{"creatureState", gs::encode(b)}}, 5000, 0);
        w.turn();
        check(!has(report(*w.g), R"("outcome":"dropped")") && e.carried() == 1,
              "removal: a key that names nothing now is not dropped: the removal waits");
        w.cr.spawn(6);
        w.cr.set_health(6, 444);
        e.pump(1000);
        w.turn();
        check(w.cr.get(6).health == 100 && e.carried() == 0 && has(report(*w.g), R"("mod":"gone2","ref":"creatureState[e:6.1].health","outcome":"reverted")"),
              "removal: ... reverted (compare-before-write) once the key names its thing");
    }

    // ---- a client: its Gate's writes of server-owned fields become requests; the server's views reach it ----
    {
        World c(KILN_SIDE_CLIENT);
        const KilnGateNetApi* net = kiln::gate_net::table();
        check(net->client_channel(1) == KILN_OK, "client: the channel opens (the outbox becomes the core's request sink)");
        const KilnOwner cm = c.core.make("mod:client-mod");
        KilnGateWrite w1 = wr(c.cr.field(1), Creatures::key(1), vf(75));
        uint64_t t = 0;
        const KilnResult rc = c.g->write(cm, &w1, &t);
        std::string buf(8192, '\0');
        size_t len = 0;
        net->take_requests(buf.data(), buf.size(), &len);
        const auto list = nlohmann::json::parse(buf.substr(0, len));
        kiln::gate_net::Request r;
        std::string why;
        const bool sent = rc == KILN_OK && list.size() == 1 && kiln::gate_net::decode_request(list[0].get<std::string>(), r, why);
        check(sent && r.ticket == t && r.mod == "client-mod" && r.value.f == 75 && has(r.ref, "stamina"),
              "client: a write of a server-owned field went to the outbox as a request (its ticket, mod, ref, value)");
        check(net->request_result(t, KILN_GATE_APPLIED, ks("")) == KILN_OK && res(*c.g, t).outcome == KILN_GATE_APPLIED,
              "client: the server's answer completes the ticket in the client's Gate");
        kiln::gate_net::Views v;
        kiln::gate_net::Hold h;
        h.mod = h.label = "srvmod";
        h.kind = KILN_GATE_PIN;
        h.lo = vf(9);
        v.update({kiln::gate_net::Entry{"creatureState", "stamina", kiln::gate_net::Key{KILN_GATE_KEY_ENTITY, 1, 1}, {h}}});
        const std::string upd = v.next(1, {kiln::gate_net::Key{KILN_GATE_KEY_ENTITY, 1, 1}}, 65536, true);
        char w2[160] = {};
        check(net->view_apply(ks(upd), w2, sizeof w2) == KILN_OK && has(journal(*c.g, "creatureState[e:1.1].stamina"), "srvmod"),
              "client: a view update reaches the client's Gate: the server's hold shows in its journal");
        net->client_channel(0);
    }
    request_lifetimes();
    request_boundaries();
    request_keys();
    request_world_key();
    request_definition_keys();
    kiln::gate_net::set_core(nullptr);
    g_real = nullptr;
    g_core_env = nullptr;
    return finish("gate_g1b_core_test");
}
