// SPDX-License-Identifier: MIT
// The in-core service kiln.internal.gate.net (gate_net_abi.h) around gate_net.h. Its core seam: what the Gate core (G1a,
// gate_host.h) does for multiplayer, behind NetCore so a host test can stand in for it. Until the core attaches itself
// (set_core at its init) a null core answers: no request sink (writes of server-owned fields stay refused by the core),
// no holds to show, accept refused gate:unavailable.
#pragma once
#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "gate_net.h"
#include "gate_net_abi.h"

namespace kiln::gate_net {

struct NetCore {
    virtual ~NetCore() = default;
    // client: install (true) or remove the outbox as the core's request sink
    virtual void set_sink(bool on) = 0;
    // client: the server answered a request
    virtual void complete(uint64_t ticket, uint32_t outcome, const std::string& reason) = 0;
    // server: queue an accepted request under the accepting mod's owner
    virtual KilnResult apply(KilnOwner accepting, const Request& r, const std::string& source, uint64_t* ticket,
                             std::string& why) = 0;
    // server: a ticket's outcome now; false: unknown ticket
    virtual bool result(uint64_t ticket, uint32_t& outcome, std::string& reason) = 0;
    // server: a number that moves when the world's holds change, and the holds as view entries
    virtual uint64_t serial() = 0;
    virtual void holds(std::vector<Entry>& out) = 0;
    // client: one entry's holds as the server sent them (empty: gone)
    virtual void set_view(const Entry& e) = 0;
    // server: why a client may not ask the server for `ref` at all ("" when it may: also a ref this Gate does not
    // resolve, which the mods and the core's write decide)
    virtual std::string refusal(const std::string& /*ref*/) { return {}; }
};

void set_core(NetCore* core);
const KilnGateNetApi* table();
// The network sink registers this object as its context. The Gate reserves the
// original ticket and owner at admission, before calling the sink. Only these
// tickets can enter or leave the outbox. A stop, revoke or disconnect withdraws
// the reservation even if the sink is still preparing the request. No Gate
// calls, callbacks or other locks under this leaf.
struct ClientRequests {
    std::mutex mutex;
    std::map<uint64_t, KilnOwner> unsent;
};
inline ClientRequests client_requests;

KilnResult outbox_push(Request r);
bool channel_open();

}  // namespace kiln::gate_net
