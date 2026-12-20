// SPDX-License-Identifier: MIT
// kiln.internal.gate.net v1 (gate_net_abi.h): the Gate in multiplayer for Kiln.Network's channel kiln:gate.
// gate: exempt kiln record (Kiln's own channel payloads; no game memory)
#include "gate_net_service.h"

#include <algorithm>
#include <cstring>
#include <map>
#include <mutex>

#include "../registry.h"
#include "../worldinfo.h"
#include "gate_net_core.h"
#include "nlohmann/json.hpp"
#include "service.h"

namespace kiln::gate_net {
namespace {
using json = nlohmann::json;

struct NullCore final : NetCore {
    void set_sink(bool) override {}
    void complete(uint64_t, uint32_t, const std::string&) override {}
    KilnResult apply(KilnOwner, const Request&, const std::string&, uint64_t*, std::string& why) override {
        why = "gate:unavailable: no Gate core on this build";
        return KILN_ERR_UNAVAILABLE;
    }
    bool result(uint64_t, uint32_t&, std::string&) override { return false; }
    uint64_t serial() override { return 0; }
    void holds(std::vector<Entry>&) override {}
    void set_view(const Entry&) override {}
};

std::recursive_mutex g_mutex;  // table calls and adapter attachment
// Producers never need the table lock (a view call may be waiting for a Gate turn).
// Lock in order: table, outbox, reservations. Do not enter Gate with either queue lock.
std::mutex g_outbox_mutex;
NullCore g_null;
NetCore* g_core = &g_null;
Outbox g_outbox;
std::map<uint64_t, uint64_t> g_in_flight;  // client: tickets sent to the server, waiting for its answer (ticket -> order)
uint64_t g_sent = 0;
bool g_open = false;
Views g_views;
uint64_t g_serial = ~0ull;
ViewStore g_store;
std::map<uint32_t, std::string> g_kept;  // peer -> an update that did not fit the caller's buffer

KilnResult copy_out(const std::string& s, char* buf, size_t cap, size_t* len) {
    if (!len) return KILN_ERR_INVALID_ARGUMENT;
    *len = s.size();
    if (!buf || cap < s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!s.empty()) std::memcpy(buf, s.data(), s.size());
    return KILN_OK;
}
void copy_why(const std::string& s, char* buf, size_t cap) {
    if (!buf || cap == 0) return;
    const size_t n = std::min(cap - 1, s.size());
    std::memcpy(buf, s.data(), n);
    buf[n] = 0;
}
std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

// The Gate core's adapter, once the core runs: every table call goes through here
NetCore& core() {
    if (g_core == &g_null && gate::table()) {
        static HostNetCore host;
        g_core = &host;
        if (g_open) g_core->set_sink(true);
    }
    return *g_core;
}

void refresh_holds() {
    const uint64_t s = core().serial();
    if (s == g_serial && g_serial != ~0ull) return;
    std::vector<Entry> entries;
    core().holds(entries);
    g_views.update(std::move(entries));
    g_serial = s;
}

KilnResult KILN_CALL t_client_channel(uint32_t open) {
    std::map<uint64_t, KilnOwner> unsent;
    std::map<uint64_t, uint64_t> sent;
    NetCore* target;
    {
        std::lock_guard lock(g_mutex);
        target = &core();
        g_open = open != 0;
        target->set_sink(g_open);
        if (g_open) return KILN_OK;
        std::lock_guard queue(g_outbox_mutex);
        g_outbox.take();
        sent.swap(g_in_flight);
        std::lock_guard pending(client_requests.mutex);
        unsent.swap(client_requests.unsent);  // includes writers still inside the sink
    }
    // A completion can re-enter the table. The closed connection owns only the detached tickets.
    for (const auto& [ticket, owner] : unsent)
        target->complete(ticket, KILN_GATE_REFUSED, "gate:no_channel: the connection to the server closed before it was sent");
    for (const auto& [ticket, order] : sent)
        target->complete(ticket, KILN_GATE_UNCERTAIN, "gate:uncertain: the connection to the server closed before it answered");
    return KILN_OK;
}

KilnResult KILN_CALL t_take_requests(char* buf, size_t cap, size_t* len) {
    if (!len) return KILN_ERR_INVALID_ARGUMENT;
    std::unique_lock lock(g_mutex);
    NetCore& target = core();
    std::unique_lock queue(g_outbox_mutex);
    auto list = g_outbox.take();
    std::vector<uint64_t> invalid, retired, hosted;
    // A short buffer keeps valid rows reserved and in order. Rebuild the
    // encoded batch when any of its reservations goes away before handoff.
    std::unique_lock pending(client_requests.mutex);
    auto& unsent = client_requests.unsent;
    auto withdrawn = [&](const Request& r) { return !unsent.contains(r.ticket); };
    std::erase_if(list, withdrawn);
    std::string text;
    bool retry = false;
    for (;;) {
        std::map<KilnOwner, bool> live;
        for (const auto& r : list) live.emplace(unsent.at(r.ticket), false);
        pending.unlock();
        json a = json::array();
        std::erase_if(list, [&](const Request& r) {
            try {
                a.push_back(encode_request(r));
                return false;
            } catch (const json::type_error&) {
                invalid.push_back(r.ticket);
                return true;
            }
        });
        text = a.dump();
        // Registry erasure precedes the retiring callbacks. Check each exact
        // owner outside the reservation lock, after encoding. A revoke bumps
        // the registry revision under its lock before erasing the owner.
        const auto revision = reg::version();
        for (auto& [owner, alive] : live) alive = reg::owner_alive(owner);
        pending.lock();
        // A local server can start on another thread. Its world is published
        // before Gate's STARTED callback, even on its very first step.
        const bool hosting = worldinfo::server_world() != 0;
        std::erase_if(list, [&](const Request& r) {
            auto it = unsent.find(r.ticket);
            if (it == unsent.end()) return true;
            if (!hosting && live.at(it->second)) return false;
            (hosting ? hosted : retired).push_back(r.ticket);
            unsent.erase(it);
            return true;
        });
        // Never spin on unrelated registry edits on the client thread.
        // As with a short buffer, leave the valid FIFO for the next pass.
        retry = !list.empty() && revision != reg::version();
        if (retry || list.size() == a.size()) break;
    }
    std::erase_if(invalid, [&](uint64_t t) { return !unsent.erase(t); });
    *len = 0;
    const KilnResult rc = retry ? KILN_ERR_UNAVAILABLE : copy_out(text, buf, cap, len);
    if (rc != KILN_OK)
        for (Request& r : list) g_outbox.push(std::move(r));
    else
        for (const Request& r : list) {
            unsent.erase(r.ticket);
            g_in_flight[r.ticket] = ++g_sent;
        }
    pending.unlock();
    queue.unlock();
    lock.unlock();
    for (uint64_t ticket : retired)
        target.complete(ticket, KILN_GATE_DROPPED, "gate:revoked: its owner was revoked");
    for (uint64_t ticket : hosted)
        target.complete(ticket, KILN_GATE_DROPPED, "gate:stale_key: this client started hosting");
    for (uint64_t ticket : invalid)
        target.complete(ticket, KILN_GATE_REFUSED, "gate:request: the request contains text that is not UTF-8");
    return rc;
}

KilnResult KILN_CALL t_request_result(uint64_t ticket, uint32_t outcome, KilnStr reason) {
    if (ticket == 0 || outcome > KILN_GATE_UNCERTAIN || outcome == KILN_GATE_QUEUED || outcome == KILN_GATE_PENDING)
        return KILN_ERR_INVALID_ARGUMENT;
    std::unique_lock lock(g_mutex);
    if (!g_in_flight.erase(ticket)) return KILN_ERR_NOT_FOUND;  // not a request this game sent (or answered already)
    NetCore& target = core();
    lock.unlock();
    target.complete(ticket, outcome, std::string(sv(reason).substr(0, 159)));
    return KILN_OK;
}

KilnResult KILN_CALL t_view_apply(KilnStr update, char* why, size_t cap) {
    std::lock_guard lock(g_mutex);
    std::vector<Entry> changed;
    std::string w;
    if (!g_store.apply(sv(update), changed, w)) {
        copy_why(w, why, cap);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    for (const Entry& e : changed) core().set_view(e);
    copy_why("", why, cap);
    return KILN_OK;
}

KilnResult KILN_CALL t_view_clear() {
    std::lock_guard lock(g_mutex);
    std::vector<Entry> changed;
    g_store.clear(changed);
    for (const Entry& e : changed) core().set_view(e);
    return KILN_OK;
}

KilnResult KILN_CALL t_accept(KilnOwner accepting, KilnStr request, KilnStr source, uint64_t* ticket, char* why, size_t cap) {
    std::lock_guard lock(g_mutex);
    if (!ticket || accepting == 0) return KILN_ERR_INVALID_ARGUMENT;
    Request r;
    std::string w;
    if (!decode_request(sv(request), r, w)) {
        copy_why(w, why, cap);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    std::string src(utf8_prefix(sv(source), kMaxSourceBytes));
    const KilnResult rc = core().apply(accepting, r, src, ticket, w);
    copy_why(rc == KILN_OK ? std::string() : w, why, cap);
    return rc;
}

KilnResult KILN_CALL t_result(uint64_t ticket, uint32_t* outcome, char* reason, size_t cap) {
    std::lock_guard lock(g_mutex);
    if (!outcome) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    if (!core().result(ticket, *outcome, why)) return KILN_ERR_NOT_FOUND;
    copy_why(why, reason, cap);
    return KILN_OK;
}

KilnResult KILN_CALL t_view_keys(uint64_t* serial, char* buf, size_t cap, size_t* len) {
    std::lock_guard lock(g_mutex);
    refresh_holds();
    if (serial) *serial = g_serial;
    json a = json::array();
    for (const Key& k : g_views.keys()) a.push_back(json::array({k.kind, k.a, k.b}));
    return copy_out(a.dump(), buf, cap, len);
}

KilnResult KILN_CALL t_view_next(uint32_t peer, KilnStr interest, uint32_t budget, uint32_t flags, char* buf, size_t cap,
                                 size_t* len) {
    std::lock_guard lock(g_mutex);
    if (!len || peer == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (auto kept = g_kept.find(peer); kept != g_kept.end() && !(flags & KILN_GATE_NET_RESET)) {
        const KilnResult rc = copy_out(kept->second, buf, cap, len);
        if (rc == KILN_OK) g_kept.erase(kept);
        return rc;
    }
    g_kept.erase(peer);
    const json in = json::parse(sv(interest), nullptr, false);
    if (in.is_discarded() || !in.is_array()) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<Key> keys;
    for (const json& k : in) {
        if (!k.is_array() || k.size() != 3 || !k[0].is_number_unsigned() || !k[1].is_number_unsigned() || !k[2].is_number_unsigned())
            return KILN_ERR_INVALID_ARGUMENT;
        keys.push_back(Key{static_cast<uint32_t>(k[0].get<uint64_t>()), k[1].get<uint64_t>(), k[2].get<uint64_t>()});
    }
    refresh_holds();
    std::string update = g_views.next(peer, keys, budget, (flags & KILN_GATE_NET_RESET) != 0);
    const KilnResult rc = copy_out(update, buf, cap, len);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) g_kept[peer] = std::move(update);
    return rc;
}

KilnResult KILN_CALL t_view_forget(uint32_t peer) {
    std::lock_guard lock(g_mutex);
    g_views.forget(peer);
    g_kept.erase(peer);
    return KILN_OK;
}

KilnResult KILN_CALL t_check(KilnStr ref, char* why, size_t cap) {
    std::lock_guard lock(g_mutex);
    if (ref.len && !ref.ptr) return KILN_ERR_INVALID_ARGUMENT;
    const std::string w = core().refusal(std::string(sv(ref).substr(0, kMaxRefBytes)));
    copy_why(w, why, cap);
    return w.empty() ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

const KilnGateNetApi kTable = {{sizeof(KilnGateNetApi), KILN_GATE_NET_VERSION},
                               sizeof(KilnGateNetApi),
                               0,
                               &t_client_channel,
                               &t_take_requests,
                               &t_request_result,
                               &t_view_apply,
                               &t_view_clear,
                               &t_accept,
                               &t_result,
                               &t_view_keys,
                               &t_view_next,
                               &t_view_forget,
                               &t_check};
}  // namespace

void set_core(NetCore* core) {
    std::lock_guard lock(g_mutex);
    g_core = core ? core : &g_null;
    g_serial = ~0ull;
    if (g_open) g_core->set_sink(true);
}

const KilnGateNetApi* table() { return &kTable; }

KilnResult outbox_push(Request r) {
    std::lock_guard queue(g_outbox_mutex);
    std::lock_guard pending(client_requests.mutex);
    const auto& unsent = client_requests.unsent;
    if (!unsent.contains(r.ticket)) return KILN_ERR_UNAVAILABLE;
    if (g_outbox.size() == kOutboxLimit) {
        // A cancelled row must never deny a fresh request its slot.
        for (Request& row : g_outbox.take())
            if (unsent.contains(row.ticket)) g_outbox.push(std::move(row));
    }
    return g_outbox.push(std::move(r)) ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

bool channel_open() {
    std::lock_guard lock(g_mutex);
    return g_open;
}

}  // namespace kiln::gate_net

// In-core, Kiln-internal: kiln-saves.dll resolves it through the services' KilnApi and hands it to Kiln.Network (kiln_saves.h gate_table).
KILN_SERVICE(gate_net, KILN_GATE_NET_SERVICE, KILN_GATE_NET_VERSION, &kiln::gate_net::kTable, nullptr);
