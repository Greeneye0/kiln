// SPDX-License-Identifier: MIT
// The Gate in multiplayer (gate_net_service.h) on the Gate core (G1a, gate_host.h v1): NetCore over kiln::gate's
// multiplayer calls. Header-only: gate_net_service.cpp attaches it once the core's implementation is in the tree;
// test-gate-net.sh checks it against the frozen gate_host.h with a stand-in of those calls.
// Views come from the server world's hold rows (for_each_record carries the registry and field names a client needs; the
// handles are per process), and change_serial says when to rebuild them.
#pragma once
#include <cstring>
#include <map>

#include "gate_host.h"
#include "gate_net_service.h"

namespace kiln::gate_net {

class HostNetCore final : public NetCore {
public:
    explicit HostNetCore(uint32_t world_kind = KILN_WORLD_SERVER) : world_(world_kind) {}

    // The core hands a client's write of a server-owned field here (gate_host.h RequestSink).
    static KilnResult sink(KilnOwner owner, const KilnGateWrite& w, std::string_view ref, uint64_t ticket, void*) {
        Request r;
        r.ticket = ticket;
        r.ref = std::string(ref);
        r.kind = w.kind;
        r.op = w.op;
        r.value = w.value;
        if (w.json.ptr) r.json.assign(w.json.ptr, w.json.len);
        r.removal = w.removal;
        r.flags = w.flags & (KILN_GATE_SESSION | KILN_GATE_VERIFY);
        if (w.source.ptr) r.source = utf8_prefix({w.source.ptr, w.source.len}, kMaxSourceBytes);
        if (const KilnGateInternalApi* t = gate::table_internal()) {
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            if (t->owner_info(owner, &info) == KILN_OK) r.mod = info.mod;
        }
        if (r.mod.empty() || r.ref.empty() || r.ref.size() > kMaxRefBytes) return KILN_ERR_INVALID_ARGUMENT;  // the server could not name it
        return outbox_push(std::move(r));
    }

    void set_sink(bool on) override { gate::set_request_sink(on ? &HostNetCore::sink : nullptr, on ? &client_requests : nullptr); }

    void complete(uint64_t ticket, uint32_t outcome, const std::string& reason) override {
        KilnGateResult res{};
        res.size = sizeof res;
        res.outcome = outcome;
        res.ticket = ticket;
        std::strncpy(res.reason, reason.c_str(), sizeof res.reason - 1);
        gate::complete_request(ticket, res);
    }

    KilnResult apply(KilnOwner accepting, const Request& r, const std::string& source, uint64_t* ticket, std::string& why) override {
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = r.kind;
        w.field = 0;
        w.op = r.op;
        w.ref = KilnStr{r.ref.data(), r.ref.size()};
        w.key.size = sizeof(KilnGateKey);
        w.value = r.value;
        w.json = KilnStr{r.json.data(), r.json.size()};
        w.removal = r.removal;
        w.flags = r.flags;
        w.source = KilnStr{source.data(), source.size()};
        const KilnResult rc = gate::apply_request(accepting, w, source, ticket);
        if (rc != KILN_OK) why = "gate:refused: the server's Gate did not take it (error " + std::to_string(rc) + ")";
        return rc;
    }

    bool result(uint64_t ticket, uint32_t& outcome, std::string& reason) override {
        const KilnGateApi* t = gate::table();
        if (!t) return false;
        KilnGateResult res{};
        res.size = sizeof res;
        if (t->result(ticket, &res) != KILN_OK) return false;
        outcome = res.outcome;
        reason.assign(res.reason, strnlen(res.reason, sizeof res.reason));
        return true;
    }

    // A client-owned kind's field (G15: camera, UI, local visuals) lives in each client's own Gate: no server mod can make
    // the server write it, so a client's request for it is refused before the mods see it (review of G1b)
    std::string refusal(const std::string& ref) override {
        const KilnGateApi* t = gate::table();
        if (!t || !t->resolve) return {};
        KilnGateField f{};
        f.size = sizeof f;
        if (t->resolve(KilnStr{ref.data(), ref.size()}, &f, nullptr) != KILN_OK) return {};  // the mods and the core decide
        if (!(f.flags & KILN_GATE_F_CLIENT_OWNED) && f.side != KILN_SIDE_CLIENT) return {};
        return "gate:client_owned: " + ref.substr(0, 96) + " lives in each client's own Gate (a client mod writes it there)";
    }

    uint64_t serial() override { return gate::change_serial(world_); }

    void holds(std::vector<Entry>& out) override {
        out.clear();
        std::map<std::string, size_t> at;
        gate::for_each_record(world_, false, [&](const gate::Record& g) {
            if (!g.hold) return;
            const Key k{g.key.kind, g.key.a, g.key.b};
            const std::string id = entry_id(g.registry, g.field_name, k);
            auto it = at.find(id);
            if (it == at.end()) {
                it = at.emplace(id, out.size()).first;
                out.push_back(Entry{g.registry, g.field_name, k, {}});
            }
            Hold h;
            h.mod = g.mod;
            h.label = g.label;
            h.kind = g.hold_kind;
            h.lo = g.lo;
            h.hi = g.hi;
            h.generation = g.generation;
            out[it->second].holds.push_back(std::move(h));
        });
    }

    void set_view(const Entry& e) override {
        const uint32_t field = gate::field_by_name(e.registry, e.field);
        if (!field) return;  // a field this client's build does not have: nothing to show it on
        std::vector<gate::HoldView> hv;
        for (const Hold& h : e.holds) {
            gate::HoldView v;
            v.field = field;
            v.key = KilnGateKey{sizeof(KilnGateKey), e.key.kind, e.key.a, e.key.b};
            v.mod = h.mod;
            v.label = h.label;
            v.hold_kind = h.kind;
            v.lo = h.lo;
            v.hi = h.hi;
            v.generation = h.generation;
            hv.push_back(std::move(v));
        }
        gate::set_view(field, KilnGateKey{sizeof(KilnGateKey), e.key.kind, e.key.a, e.key.b}, hv);
    }

private:
    uint32_t world_;
};

}  // namespace kiln::gate_net
