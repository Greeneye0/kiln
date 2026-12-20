// SPDX-License-Identifier: MIT
// Host test of kiln.internal.gate.net v1 (src/services/gate_net_service.cpp, gate_net_abi.h) on the Gate core's frozen
// multiplayer seams (src/services/gate_net_core.h over gate_host.h v1, with a stand-in of those calls). A client: while
// the channel is open the core's writes of server-owned fields become requests Kiln.Network takes (each a message 1
// body), the server's answer completes the ticket, a closed channel refuses what was not sent; view updates reach the
// client's Gate as set_view, an out-of-order one is refused. The server: an accepted request is queued under the
// accepting mod's owner with its source; a client's raw write is never accepted; each peer gets the holds of its
// interest set, rebuilt when the core's change serial moves. The log and the service registrar are stubs.
// Run by test-gate-net.sh (ASan/UBSan).
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "../src/services/gate_net.cpp"
#include "../src/services/gate_net_service.cpp"
#include "../src/services/gate_net_core.h"

namespace kiln {
namespace reg {
uint64_t revision = 1;
bool changed = false;
uint64_t version() { return revision; }
bool owner_alive(KilnOwner owner) {
    if (changed) ++revision;
    return owner == 42;
}
}  // namespace reg
namespace worldinfo {
uintptr_t world(uint32_t kind) { return kind == KILN_WORLD_CLIENT; }
}  // namespace worldinfo
namespace svc {
Registrar::Registrar(Service*) {}
}  // namespace svc
}  // namespace kiln

namespace {
using json = nlohmann::json;
int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    ok ? ++g_pass : ++g_fail;
}

// ---- a stand-in of the core (gate_host.h and the internal table's owner_info) ----
kiln::gate::RequestSink g_sink = nullptr;
void* g_sink_user = nullptr;
std::vector<std::pair<uint64_t, KilnGateResult>> g_completed;
struct Applied {
    KilnOwner owner;
    std::string ref, source;
    uint32_t kind;
    double value;
};
std::vector<Applied> g_applied;
std::vector<kiln::gate::Record> g_rows;
uint64_t g_core_serial = 1;
int g_record_passes = 0;
std::vector<std::pair<uint32_t, size_t>> g_set_views;  // field, holds

KilnResult KILN_CALL owner_info(KilnOwner owner, KilnGateOwnerInfo* out) {
    if (owner != 42) return KILN_ERR_NOT_FOUND;
    std::strcpy(out->mod, "client-mod");
    std::strcpy(out->label, "client-mod");
    return KILN_OK;
}
KilnResult KILN_CALL result_of(uint64_t ticket, KilnGateResult* out) {
    if (ticket != 9001) return KILN_ERR_NOT_FOUND;
    out->outcome = KILN_GATE_APPLIED;
    out->ticket = ticket;
    std::strcpy(out->reason, "");
    return KILN_OK;
}
KilnGateInternalApi g_internal{};
KilnGateApi g_public{};
}  // namespace

namespace kiln::gate {
const KilnGateApi* table() { return &g_public; }
const KilnGateInternalApi* table_internal() { return &g_internal; }
void set_request_sink(RequestSink fn, void* user) {
    g_sink = fn;
    g_sink_user = user;
}
void complete_request(uint64_t ticket, const KilnGateResult& r) { g_completed.emplace_back(ticket, r); }
KilnResult accepted_result(uint64_t ticket, KilnGateResult* out) { return result_of(ticket, out); }
KilnResult apply_request(KilnOwner accepting, const KilnGateWrite& w, std::string_view source, uint64_t* ticket) {
    g_applied.push_back({accepting, std::string(w.ref.ptr, w.ref.len), std::string(source), w.kind, w.value.f});
    *ticket = 9001;
    return KILN_OK;
}
void for_each_record(uint32_t world_kind, bool, const std::function<void(const Record&)>& fn) {
    if (world_kind != KILN_WORLD_SERVER) return;
    ++g_record_passes;
    for (const Record& r : g_rows) fn(r);
}
uint64_t change_serial(uint32_t) { return g_core_serial; }
uint32_t field_by_name(std::string_view registry, std::string_view field) {
    return registry == "creatureState" && field == "attributes.stamina" ? 41 : 0;
}
void set_view(uint32_t field, const KilnGateKey&, const std::vector<HoldView>& holds) { g_set_views.emplace_back(field, holds.size()); }
}  // namespace kiln::gate

namespace {
KilnStr S(const std::string& s) { return KilnStr{s.data(), s.size()}; }

kiln::gate::Record held(uint64_t entity, const char* mod, double lo) {
    kiln::gate::Record r;
    r.world_kind = KILN_WORLD_SERVER;
    r.field = 41;
    r.key = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, entity, 1};
    r.registry = "creatureState";
    r.field_name = "attributes.stamina";
    r.mod = mod;
    r.label = mod;
    r.generation = 1;
    r.hold = true;
    r.hold_kind = KILN_GATE_MIN;
    r.lo.type = KILN_CV_FLOAT;
    r.lo.f = lo;
    return r;
}
}  // namespace

int main() {
    using namespace kiln::gate_net;
    g_internal.owner_info = &owner_info;
    HostNetCore core;
    set_core(&core);
    const KilnGateNetApi* t = table();
    check(t->layout_size == sizeof(KilnGateNetApi) && t->header.version == KILN_GATE_NET_VERSION, "table: kiln.internal.gate.net v1");

    // ---- a client ----
    check(g_sink == nullptr, "client: no sink while the channel is closed (the core refuses gate:server_owned)");
    t->client_channel(1);
    check(g_sink != nullptr, "client: the channel opens: the core's writes of server-owned fields become requests");
    auto submit = [](KilnOwner owner, const KilnGateWrite& w, std::string_view ref, uint64_t ticket) {
        // Stand in for Gate::send_request's reservation around the real adapter.
        client_requests.unsent.emplace(ticket, owner);
        const auto rc = g_sink(owner, w, ref, ticket, g_sink_user);
        if (rc != KILN_OK) client_requests.unsent.erase(ticket);
        return rc;
    };
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_ONCE;
    w.value.type = KILN_CV_FLOAT;
    w.value.f = 75;
    static const std::string kPotion = "potion";
    w.source = S(kPotion);
    w.flags = KILN_GATE_SESSION | KILN_GATE_NOW;  // NOW never travels
    check(submit(42, w, "creatureState[e:4711.3].attributes.stamina", 501) == KILN_OK, "client: the sink queues a request");
    check(submit(7, w, "creatureState[e:4711.3].attributes.stamina", 502) == KILN_ERR_INVALID_ARGUMENT,
          "client: a write whose owner names no mod is refused (the server could not name it)");
    size_t len = 0;
    check(t->take_requests(nullptr, 0, &len) == KILN_ERR_BUFFER_TOO_SMALL && len > 0, "client: take_requests says how much");
    std::string buf(len, '\0');
    kiln::reg::changed = true;
    check(t->take_requests(buf.data(), buf.size(), &len) == KILN_ERR_UNAVAILABLE && !len &&
              t->request_result(501, KILN_GATE_APPLIED, S("")) == KILN_ERR_NOT_FOUND,
          "boundary: registry changes during validation defer handoff without consuming a request");
    kiln::reg::changed = false;
    check(t->take_requests(buf.data(), buf.size(), &len) == KILN_OK, "client: the requests are taken with a larger buffer");
    const json list = json::parse(buf.substr(0, len));
    Request r;
    std::string why;
    check(list.size() == 1 && decode_request(list[0].get<std::string>(), r, why) && r.ticket == 501 && r.mod == "client-mod" &&
              r.value.f == 75 && r.flags == KILN_GATE_SESSION && r.source == "potion",
          "client: a request names its ticket, ref, value, mod and source; NOW is not sent");
    t->request_result(501, KILN_GATE_APPLIED, S(""));
    check(g_completed.size() == 1 && g_completed[0].first == 501 && g_completed[0].second.outcome == KILN_GATE_APPLIED,
          "client: the server's answer completes the ticket");
    check(t->request_result(501, KILN_GATE_APPLIED, S("")) == KILN_ERR_NOT_FOUND && t->request_result(999, KILN_GATE_APPLIED, S("")) == KILN_ERR_NOT_FOUND &&
              g_completed.size() == 1,
          "client: an answer twice, or to a request this game never sent, is not taken");
    submit(42, w, "creatureState[e:4711.3].attributes.stamina", 504);
    t->take_requests(buf.data(), buf.size(), &len);  // 504 is sent, not answered
    submit(42, w, "creatureState[e:4711.3].attributes.stamina", 503);
    t->client_channel(0);
    check(g_sink == nullptr && g_completed.size() == 3 && g_completed[1].first == 503 && g_completed[1].second.outcome == KILN_GATE_REFUSED &&
              std::string(g_completed[1].second.reason).rfind("gate:no_channel", 0) == 0,
          "client: the channel closes: what was not sent is refused gate:no_channel, the sink goes");
    check(g_completed[2].first == 504 && g_completed[2].second.outcome == KILN_GATE_UNCERTAIN &&
              std::string(g_completed[2].second.reason).rfind("gate:uncertain", 0) == 0,
          "client: what was sent and not answered is uncertain (the server may have applied it)");

    // The label limit falls inside a UTF-8 code point. Only an unencodable request is refused locally.
    t->client_channel(1);
    const std::string prefix = std::string(kMaxSourceBytes - 3, 'a') + "é";
    const std::string localized = prefix + "猫";
    const std::string latin1 = "caf\xe9";
    w.source = S(localized);
    submit(42, w, "test[world].field", 601);
    w.source = S(latin1);
    submit(42, w, "test[world].field", 602);
    w.source = S(kPotion);
    submit(42, w, "test[world].field", 603);
    const auto before_batch = g_completed.size();
    bool batch_ok = false;
    try {
        if (t->take_requests(nullptr, 0, &len) == KILN_ERR_BUFFER_TOO_SMALL) {
            buf.resize(len);
            if (t->take_requests(buf.data(), buf.size(), &len) == KILN_OK) {
                auto batch = json::parse(buf);
                Request first, second;
                batch_ok = batch.size() == 2 && decode_request(batch[0].get<std::string>(), first, why) &&
                           first.ticket == 601 && first.source == prefix && decode_request(batch[1].get<std::string>(), second, why) &&
                           second.ticket == 603 && t->request_result(601, KILN_GATE_APPLIED, S("")) == KILN_OK &&
                           t->request_result(603, KILN_GATE_APPLIED, S("")) == KILN_OK;
            }
        }
    } catch (const json::exception&) {
        // An encoding error must stay within the request that caused it.
    }
    check(batch_ok && g_completed.size() == before_batch + 3 && g_completed[before_batch].first == 602 &&
              g_completed[before_batch].second.outcome == KILN_GATE_REFUSED,
          "client: localized and ordinary requests complete; a non-UTF-8 label only refuses its own ticket");
    t->client_channel(0);

    // ---- the server ----
    char reason[160];
    uint64_t ticket = 0;
    const std::string req = list[0].get<std::string>();
    check(t->accept(1234, S(req), S("client:76561198000000000 via guard-mod"), &ticket, reason, sizeof reason) == KILN_OK &&
              ticket == 9001 && g_applied.size() == 1 && g_applied[0].owner == 1234 &&
              g_applied[0].source == "client:76561198000000000 via guard-mod" && g_applied[0].value == 75,
          "server: an accepted request is queued under the accepting mod's owner with its source");
    json raw = json::parse(req);
    raw["kind"] = KILN_GATE_RAW_WRITE;
    check(t->accept(1234, S(raw.dump()), S("x"), &ticket, reason, sizeof reason) == KILN_ERR_INVALID_ARGUMENT &&
              std::string(reason).rfind("gate:request", 0) == 0 && g_applied.size() == 1,
          "server: a client's raw write is never accepted");
    uint32_t outcome = 0;
    check(t->result(9001, &outcome, reason, sizeof reason) == KILN_OK && outcome == KILN_GATE_APPLIED &&
              t->result(1, &outcome, reason, sizeof reason) == KILN_ERR_NOT_FOUND,
          "server: a ticket's outcome");

    g_rows = {held(4711, "my-mod", 50), held(4712, "other", 10)};
    uint64_t serial = 0;
    std::string keys(4096, '\0');
    check(t->view_keys(&serial, keys.data(), keys.size(), &len) == KILN_OK && json::parse(keys.substr(0, len)).size() == 2 &&
              serial == 1,
          "server: the keys with holds");
    std::string out(64 * 1024, '\0');
    const std::string interest = "[[1,4711,1]]";
    check(t->view_next(7, S(interest), 65536, KILN_GATE_NET_RESET, out.data(), out.size(), &len) == KILN_OK,
          "server: a join's reset");
    const json first = json::parse(out.substr(0, len));
    check(first["reset"] == true && first["set"].size() == 1 && first["set"][0]["h"][0]["m"] == "my-mod",
          "server: the peer gets the holds of its interest set only");
    const int passes = g_record_passes;
    check(t->view_next(7, S(interest), 4096, 0, out.data(), out.size(), &len) == KILN_OK && len == 0 && g_record_passes == passes,
          "server: nothing changed (the serial did not move): nothing sent, nothing rebuilt");
    g_rows[0].lo.f = 60;
    ++g_core_serial;
    check(t->view_next(7, S(interest), 4096, 0, out.data(), out.size(), &len) == KILN_OK && len > 0 &&
              json::parse(out.substr(0, len))["set"][0]["h"][0]["lo"] == 60.0,
          "server: the serial moved: the changed hold goes");
    g_rows[0].lo.f = 70;
    ++g_core_serial;
    check(t->view_next(7, S(interest), 4096, 0, out.data(), 8, &len) == KILN_ERR_BUFFER_TOO_SMALL &&
              t->view_next(7, S(interest), 4096, 0, out.data(), out.size(), &len) == KILN_OK &&
              json::parse(out.substr(0, len))["set"][0]["h"][0]["lo"] == 70.0,
          "server: an update that did not fit the buffer is kept for the next call");
    check(t->view_next(7, S("{}"), 4096, 0, out.data(), out.size(), &len) == KILN_ERR_INVALID_ARGUMENT, "server: a bad interest list is refused");
    t->view_forget(7);

    // ---- the client's views ----
    Views v;
    v.update({Entry{"creatureState", "attributes.stamina", Key{KILN_GATE_KEY_ENTITY, 4711, 1}, {Hold{"my-mod", "my-mod", KILN_GATE_MIN, {}, {}, 1}}},
              Entry{"worldState", "notOnThisClient", Key{KILN_GATE_KEY_WORLD, 0, 0}, {Hold{"my-mod", "my-mod", KILN_GATE_PIN, {}, {}, 1}}}});
    const std::string up = v.next(1, {Key{KILN_GATE_KEY_ENTITY, 4711, 1}, Key{KILN_GATE_KEY_WORLD, 0, 0}}, 65536, true);
    check(t->view_apply(S(up), reason, sizeof reason) == KILN_OK && g_set_views.size() == 1 && g_set_views[0].first == 41 && g_set_views[0].second == 1,
          "client: an update reaches the client's Gate (a field this client lacks is left out)");
    v.update({});
    v.next(1, {}, 4096, false);  // an update the client never gets
    v.update({Entry{"creatureState", "attributes.stamina", Key{KILN_GATE_KEY_ENTITY, 4711, 1}, {Hold{"x", "x", KILN_GATE_MIN, {}, {}, 1}}}});
    const std::string late = v.next(1, {Key{KILN_GATE_KEY_ENTITY, 4711, 1}}, 4096, false);
    check(t->view_apply(S(late), reason, sizeof reason) == KILN_ERR_INVALID_ARGUMENT && std::string(reason).find("follows") != std::string::npos,
          "client: an update after a lost one is refused (Kiln.Network asks for a reset)");
    g_set_views.clear();
    check(t->view_clear() == KILN_OK && g_set_views.size() == 1 && g_set_views[0].second == 0, "client: the connection goes: its views are cleared");
    set_core(nullptr);
    std::printf("gate_net_service_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
