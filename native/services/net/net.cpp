// SPDX-License-Identifier: MIT
// gate: binder net (channel 12 of the game's connections, the Gameplay Ready gate, withholding from replication; the
// Gate's own channel kiln:gate rides it, DESIGN 2.6, 8.1 G1b)
// gate: raw-function epilogue jump target net/SessionReceiveExit for session receive budget; raw_detour on steam_api64.dll shutdown export
// kiln.net: Kiln frames between clients and the server over game channel 12 (docs/re/network.md,
// native/core/abi/services/kiln_net.h).
//
// Server role (dedicated server, or a client hosting a world):
//  - A mid-function hook right after ServerReceive's SyncSockets call (the GameServer is in r13 on the server exe, r15
//    in the client exe) drains channel 12 of every machine in the GameServer's 17 machine slots before the game's own
//    channel loop runs; the game therefore never sees a Kiln frame. Frames wait in an inbox until the next Pre of the
//    server world (same server frame, same thread).
//  - Pre: peers are refreshed from the machine slots and the player records, the lab transport is polled, then peer
//    events and frames are delivered to subscribers.
//  - send: SessionAlloc / copy / SessionCommit on the peer's socket, on the server thread. A frame the game refuses
//    for now (bandwidth budget) is retried in later frames for up to 2 s.
// Client role (game client):
//  - A hook on ClientReceive (GameClient update, main thread) drains channel 12 of the socket toward the server and
//    then sends Kiln's queued frames; the GameClient is alive for the duration of the call.
//  - Delivery in Pre of the client world (main thread); when no client-world step ran for a second (loading), the
//    hook delivers itself.
// The store for received messages (receive_store.h; docs/re/network.md "The store for received messages"): on a game client
// the session is made with 8 MiB for them instead of the game's 1 MiB (receive_store_hook.cpp), and the first of the game's
// lines about a refused message per world gets one warning with how long the main thread had not read (the receive hook).
// Clients without Kiln (kiln_net.h, docs/re/network.md "Vanilla clients"):
//  - Proof: a client sends KILN_NET_KNOCK frames while it loads and once more right before its Gameplay Ready.
//  - Gate: a hook on the machine login holds an unproven peer's Gameplay Ready; the receive hook lets it go on.
//  - Withholding: a hook on the function that queues an entity for a player keeps entities of Kiln-only templates
//    from a player until Kiln.Network clears it, and sends what it kept back once cleared. Clearing records which
//    Kiln-only templates exist at that moment (what the player's acknowledged content state covers); a template added
//    later (a hot load) is kept from that player until it is cleared again, at its next content ack.
//  - Client guard: a mid hook where the game's create path uses its template lookup drops a create of a template this
//    game lacks, along the game's own failure path.
// Entity holds (kiln.net.holds, kiln_net_holds.h, holds.h; since 0.2.0-dev.32.16): the same queue hook keeps one entity
// (and its children) from every player's game but the local machine's and the ones a hold names, whatever their Kiln; what
// it kept goes out from the player's own job once nothing keeps it.
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <vector>

#include "client_queue.h"
#include "client_watch.h"
#include "create_guard.h"
#include "game.h"
#include "health.h"
#include "holds.h"
#include "outbound.h"
#include "receive_store.h"
#include "receive_store_hook.h"
#include "kiln_api.h"
#include "lab.h"
#include "game_functions/net.g.h"
#include "nlohmann/json.hpp"
#include "services/kiln_assets.h"
#include "services/kiln_net.h"
#include "services/kiln_net_holds.h"
// Steam peer-to-peer messages (kiln_net.h, steam_messages.h)
#include "../../core/src/launch_internal.h"  // kiln.internal.launch (Kiln-internal, the core's own)
#include "../../core/src/reload_subscriptions.h"
#include "../../core/src/tickstats_internal.h"  // kiln.internal.tickstats (Kiln-internal, the core's own)
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"  // subscribe_owner_retiring: an owner's Steam leases close when it is revoked
#include "steam_messages.h"

namespace {

namespace gf = kiln::gate::functions;
using knet::L;
using knet::R;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
uintptr_t g_base = 0;
uint32_t g_side = 0;
bool g_server_role = false, g_client_role = false, g_have_players = false, g_can_kick = false;
bool g_can_disconnect = false;  // net.disconnect: the game's own session kick ends a peer the login failure can't reach
int g_gs_register = 13;
bool g_world_api = false;  // KilnApi has the client-support functions (subscribe_world_tick, ...)
std::atomic<bool> g_client_faulted{false};

struct NetSubs {
    gf::Subscription after_sync;
    gf::Subscription client_recv;
    gf::Subscription machine_login;   // server role: Gameplay Ready (net/MachineLogin)
    gf::Subscription enqueue;         // server role: an entity queued for a player (net/ReplicationEnqueue)
    gf::Subscription client_ready;    // client role: right before the game sends Gameplay Ready (net/ClientGameplayReady)
    gf::Subscription create_guard;    // client role: the create path's use of its template lookup (net/CreateTemplateCall)
    gf::Subscription create_miss;     // client role: the game's own branch for a template it lacks (net/CreateTemplateMiss)
    // The game's machine loops read channel 12 too and free what they find (no handler): Kiln reads it there instead
    // (session_io.h take_at_game_read, docs/re/network.md "The game's loops read channel 12 too").
    gf::Subscription client_take;     // client role: ClientReceive's machine-loop read call (net/ClientMachineRead)
    gf::Subscription server_take;     // server role: ServerReceive's machine-loop read call (net/ServerMachineRead)
    gf::Subscription recv_entry;      // net/SessionReceiveEntry: a call of the receive step begins (session thread)
    gf::Subscription recv_next;       // net/SessionReceiveNext: the loop is about to take its next packet (session thread)
};
NetSubs& subs() {
    static auto* s = new NetSubs;
    return *s;
}

struct BoolGuard {
    bool& flag;
    bool prev;
    explicit BoolGuard(bool& f) : flag(f), prev(f) { flag = true; }
    ~BoolGuard() { flag = prev; }
};
thread_local bool tl_bypass_machine_login = false;
thread_local bool tl_bypass_enqueue = false;
// Kiln's gate and withholding subscribe at these priorities. Their replays (the held Gameplay Ready, what a job kept
// back) go downstream of them, as the old hooks' original did: subscribers above Kiln's already saw the call once.
constexpr int32_t kGatePriority = 0;
constexpr int32_t kWithholdPriority = 0;
std::atomic<uint64_t> g_taken_client{0}, g_taken_server{0};  // frames Kiln read at the game's read (the game freed them before)

constexpr uint32_t kDefaultMaxFrame = 8000;  // channel 12 carries up to 8192 bytes per message
std::atomic<uint32_t> g_max_frame{kDefaultMaxFrame};
constexpr size_t kInboxFrames = 16384;
constexpr size_t kInboxBytes = 64u << 20;
constexpr size_t kOutboxFrames = 8192;
constexpr size_t kOutboxBytes = 32u << 20;
constexpr uint64_t kRetryMs = 2000;
constexpr double kPeerFramesPerSec = 2000, kPeerFrameBurst = 4000;
constexpr double kPeerBytesPerSec = 4.0 * 1024 * 1024, kPeerByteBurst = 8.0 * 1024 * 1024;
constexpr uint64_t kLabIdleMs = 60000;
// The game's own line when its shutdown begins (Ctrl+C, the console's quit): kiln.net sends nothing from then on.
constexpr std::string_view kShutdownLine = "Trigger gameflow shutdown";

constexpr uint8_t kKnock[4] = KILN_NET_KNOCK_INIT;
constexpr uint8_t kLoginGameplayReady = 2;               // keen::GameMessageLoginType::GameplayReady
constexpr uint32_t kTemplateType = 0x39768775u;          // FNV-1a of "keen::ecs::TemplateResource"
constexpr uint64_t kHoldCapMs = 30000;                   // Kiln.Network decides in seconds; this ends a hold if it can't
constexpr uint64_t kEndWaitMs = 10000;   // the session ends a kicked machine ~1 s after its kick; then its slot goes (DOWN)
constexpr uint8_t kEndTries = 2;         // session kicks sent for one refused peer before it counts as blocked
constexpr uint64_t kKnockMs[] = {1000, 3000};            // after the connection comes up; the last one goes with Gameplay Ready
constexpr int kMaxParents = 8;                           // parents walked when looking for a Kiln-only template
constexpr uint8_t kLabMagic[4] = {'K', 'L', 'A', 'B'};   // lab transport only: simulates what a vanilla peer does
constexpr uint8_t kLabVanilla = 'v', kLabGameplayReady = 'r';

// The local machine (slot 0) of a dedicated server or a hosted world is never gated: it is this process.
constexpr bool is_local_machine(KilnPeer peer) { return (peer & KILN_NET_PEER_LAB) == 0 && (peer & 0x7F) == 0; }

uint64_t now_ms() { return GetTickCount64(); }

void logf(int level, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(std::min(n, static_cast<int>(sizeof(buf) - 1)))});
}

std::string guid_text(const uint8_t g[16]);

struct Bucket {
    double frames = kPeerFrameBurst, bytes = kPeerByteBurst;
    uint64_t at = 0;
    bool take(size_t n) {
        const uint64_t t = now_ms();
        if (at) {
            const double dt = static_cast<double>(t - at) / 1000.0;
            frames = std::min(kPeerFrameBurst, frames + dt * kPeerFramesPerSec);
            bytes = std::min(kPeerByteBurst, bytes + dt * kPeerBytesPerSec);
        }
        at = t;
        if (frames < 1 || bytes < static_cast<double>(n)) return false;
        frames -= 1;
        bytes -= static_cast<double>(n);
        return true;
    }
};

using Guid16 = std::array<uint8_t, 16>;
using KnownTemplates = std::set<Guid16>;  // Kiln-only template GUIDs (game byte order)

struct Peer {
    KilnPeer id = 0;
    uint32_t transport = KILN_NET_TRANSPORT_GAME;
    uint64_t lab_key = 0;
    bool reported_up = false;
    bool logged_frame = false;
    bool bound = false;  // lab only: a lab peer standing in for the player of a free slot (lab_selftest BIND)
    int32_t machine = -1;  // lab only: the loopback fake's machine it stands for (lab_selftest BIND_MACHINE)
    uint8_t slot_flags = 0;
    knet::Record rec{};
    bool has_player = false;
    uint64_t up_ms = 0, last_rx_ms = 0;
    uint64_t rx_frames = 0, rx_bytes = 0, tx_frames = 0, tx_bytes = 0, dropped = 0;
    uint64_t refused = 0;  // frames the game refused or that waited too long (send failures)
    Bucket bucket;
    // The Kiln-only templates there were when it was last cleared (withhold_set off), and kiln.assets' count then.
    std::shared_ptr<const KnownTemplates> known;
    uint64_t known_count = 0;
};

struct Frame {
    KilnPeer peer;
    std::vector<uint8_t> data;
};

struct Sub {
    KilnHandle handle;
    KilnOwner owner;
    KilnNetFrameFn on_frame;
    KilnNetPeerFn on_peer;
    void* user;
    bool fresh_server;  // replay UP for server-role peers already up
    bool fresh_client;  // ... and for the server peer of the client role
};

std::mutex g_mu;  // everything below
std::map<KilnPeer, Peer> g_peers;         // server role (game + lab)
std::vector<Frame> g_inbox;               // server role
size_t g_inbox_bytes = 0;
std::vector<Sub> g_subs;
std::vector<std::pair<KilnPeer, uint32_t>> g_pending_events;  // server role, delivered in the next Pre
std::set<KilnPeer> g_proved;              // peers a frame came from: they have Kiln
std::map<KilnPeer, uint64_t> g_held;      // peers whose Gameplay Ready waits in the gate, since when
std::set<KilnPeer> g_let_in;              // Kiln.Network let them in (gate_release)
std::set<KilnPeer> g_refused;             // terminal until DOWN, even if sending the login failure faults
// A refused peer the login failure could not reach (docs/re/network.md "Ending a machine"): the game's own session kick
// ends it, or nothing can and it stays blocked (refused: never let in) until it leaves. Until DOWN, like g_refused.
struct Ending {
    uint64_t since = 0;    // the last session kick sent for it
    uint8_t tries = 0;     // session kicks sent
    bool blocked = false;  // nothing ended it: kick() answers at once from now on
};
std::map<KilnPeer, Ending> g_ending;
std::set<KilnPeer> g_cleared;             // peers Kiln-only entities go out to (withhold_set)
uint64_t g_next_handle = 1;
std::map<uint64_t, KilnPeer> g_lab_by_key;
uint32_t g_next_lab = 1;
uint16_t g_lab_port = 0;
std::atomic<uintptr_t> g_gs{0};
std::atomic<bool> g_server_seen{false};
bool g_can_hold = false, g_can_withhold = false;
int64_t g_world_storage = -1;
std::atomic<uint32_t> g_gate_mode{KILN_NET_GATE_OFF};
std::atomic<uint32_t> g_withheld_slots{0};    // read by the enqueue hook on the game's replication threads
std::atomic<uint32_t> g_resend_slots{0};      // slots whose kept-back entities are to go out, in their own job
std::atomic<uint64_t> g_withheld_total{0};
uint32_t g_test_slots = 0;                    // lab_selftest: slots forced to withhold
std::atomic<uint32_t> g_lab_kick_fail{0};     // lab_selftest KICK_FAIL: 1 the login failure fails, 2 the session kick too
// What a player's replication job kept back. Touched only when an entity is really kept back or sent, or when a new
// Kiln-only template exists that a cleared player hasn't acknowledged yet.
struct KeptBack {
    std::mutex mu;
    std::set<uint32_t> ids;
    std::shared_ptr<const KnownTemplates> known;  // cleared slots: the templates its player has (its peer's `known`)
    uint64_t newer = 0;                           // entities kept back since then for a template it hasn't acknowledged
    uint32_t first_entity = 0;                    // the first of those, and its template: logged in the next Pre
    Guid16 first_template{};
    bool note = false;
};
KeptBack g_kept[32];
// Cleared slots, and kiln.assets' Kiln-only template count when each one's `known` was taken. While the count now is the
// same, nothing is new to that player and the enqueue hook looks nothing up.
std::atomic<uint32_t> g_cleared_slots{0};
std::atomic<uint64_t> g_known_count[32];
// kiln.assets' Kiln-only template count, read at most once per step by the enqueue hook. Kiln adds templates on the tick
// thread (Pre or Post), when no job of the world runs; the step number moves in every Pre and in every receive step of
// the GameServer, so the first enqueue after a template was added reads the new count.
std::atomic<uint64_t> g_step{1}, g_count_step{0}, g_count{0};
constexpr size_t kMaxKeptBack = 65536;
// kiln.net.holds: g_holds is the queue hook's view (lock-free), g_hold_entries what was asked for (g_mu), g_hold_rows the
// rows g_holds was last given (g_mu): a slot a row no longer holds from gets what its job kept back.
knet::holds::Table g_holds;
knet::holds::Holds g_hold_entries;
std::vector<std::pair<uint32_t, uint32_t>> g_hold_rows;
std::atomic<uint64_t> g_hold_kept{0}, g_hold_sent{0};
constexpr uint8_t kStateInHeap = 8;           // the entity state's flag byte: it is in the player's heap (0x66922c)
std::atomic<const KilnAssetsApi*> g_assets{nullptr};

// client role
Peer g_server_peer;                       // id KILN_NET_PEER_SERVER
bool g_client_up = false;
uintptr_t g_client_conn = 0;              // socket pointer identifying the current connection
size_t g_knocks = 0;                      // timed knocks sent on this connection
bool g_knocked_ready = false;             // the knock that goes with Gameplay Ready was sent on this connection
bool g_client_heard = false;              // a frame came from the server on this connection
knet::CreateGuard g_guard;                // the creates of this connection Kiln or the game dropped, the templates this game lacks
uintptr_t g_create_resume = 0;            // the create path's failure branch
bool g_guid_in_xmm6 = false;              // client 26430625's reader: the create's GUID is in xmm6 at the call (no net/create.guid)
knet::ClientQueue g_client_queue(kInboxFrames, kInboxBytes);  // the server connection's UP, frames and DOWN, not delivered yet
std::deque<std::vector<uint8_t>> g_client_outbox;
size_t g_client_outbox_bytes = 0;
knet::ClientWatch g_client_watch;          // the game's receive step and the client world's Pres: when the server counts as gone
knet::rstore::DropWatch g_drop_watch;      // the game's line about a refused message, and how long the receive step was away

struct Counters {
    std::atomic<uint64_t> rx_frames{0}, rx_bytes{0}, tx_frames{0}, tx_bytes{0}, dropped{0}, send_failures{0}, drains{0},
        game_frames{0};
} C;

// The gate (nothing is sent once the game's shutdown begins, nor from the server world's stop to the next start) and the
// server role's retry queue (frames the game refused for now, in order, at most kOutboxFrames and kRetryMs old).
knet::Outbound g_out{kOutboxFrames, kRetryMs};

// The watch over the game's network session (health.h; docs/re/network.md "The receive livelock"): the packet pool read
// once per server frame (net.packet_pool), the game's trouble lines, Kiln's frames, the stall watchdog, the "net" section
// of the server world's tick-stats.jsonl line; and the receive budget on the session thread's receive step
// (net.receive_budget, dedicated server).
knet::health::Watch g_health;
knet::health::ReceiveBudget g_budget;
bool g_have_pool = false;
uintptr_t g_recv_exit = 0;    // net/SessionReceiveExit: the loop's own way out when no packet waits
std::atomic<bool> g_budget_on{false};
std::atomic<uint64_t> g_health_due_at{0};

// One line of a peer's Kiln traffic, for the peer's DOWN and the world's stop (what Kiln sent a peer that went bad).
void log_traffic(const Peer& p, const char* what) {
    logf(KILN_LOG_INFO, "net: peer 0x%x ('%s') %s: Kiln frames in %llu (%llu bytes), out %llu (%llu bytes), %llu dropped, %llu refused by the game",
         p.id, p.rec.name, what, static_cast<unsigned long long>(p.rx_frames), static_cast<unsigned long long>(p.rx_bytes),
         static_cast<unsigned long long>(p.tx_frames), static_cast<unsigned long long>(p.tx_bytes), static_cast<unsigned long long>(p.dropped),
         static_cast<unsigned long long>(p.refused));
}

std::vector<Sub> subs_snapshot() {
    std::lock_guard<std::mutex> lk(g_mu);
    return g_subs;
}

// ---------------------------------------------------------------------------------------------------------------
// Server role: drain (GameServer thread, inside ServerReceive)

struct DrainCtx {
    KilnPeer peer;
};

void sink_server_impl(const uint8_t* data, uint64_t size, DrainCtx* ctx);

// A slot's player is gone (or a lab test unbinds it): the slot's next player starts over.
void forget_slot(uint32_t slot) {
    if (slot >= 32) return;
    KeptBack& k = g_kept[slot];
    std::lock_guard<std::mutex> lk(k.mu);
    k.ids.clear();
    k.known.reset();
    k.newer = 0;
    k.note = false;
    g_known_count[slot].store(0, std::memory_order_release);
}

// kiln.net.holds: the rows of the hook's view from the holds and this world's players (a slot whose player is not known yet
// is held from). Returns the slots a row holds less from than before: what their jobs kept back is looked at again.
uint32_t recompute_holds_locked() {
    std::vector<knet::holds::Slot> slots;
    for (const auto& [id, p] : g_peers)
        if (p.has_player && p.rec.slot < 32 && (p.transport == KILN_NET_TRANSPORT_GAME || p.bound || is_local_machine(id)))
            slots.push_back({p.rec.slot, p.rec.entity, is_local_machine(id)});
    auto rows = knet::holds::rows(g_hold_entries, slots);
    if (rows == g_hold_rows) return 0;
    const uint32_t lost = knet::holds::lost(g_hold_rows, rows);
    g_holds.publish(rows);
    g_hold_rows = std::move(rows);
    return lost;
}

// Which player slots get no entities of Kiln-only templates: every remote player Kiln.Network hasn't cleared. A cleared
// player's slot gets the templates there were when it was cleared; entities of templates added since wait for its next
// clear (hk_enqueue).
void recompute_withheld_locked() {
    uint32_t mask = g_test_slots, cleared = 0, resend = 0;
    for (const auto& [id, p] : g_peers) {
        if (!p.has_player || is_local_machine(id) || p.rec.slot >= 32) continue;
        if (p.transport != KILN_NET_TRANSPORT_GAME && !p.bound) continue;
        const uint32_t slot = p.rec.slot, bit = 1u << slot;
        if (!g_cleared.count(id)) {
            mask |= bit;
            continue;
        }
        cleared |= bit;
        KeptBack& k = g_kept[slot];
        std::lock_guard<std::mutex> lk(k.mu);
        if (k.known == p.known) continue;
        // A newer clear: what was kept back for templates its player lacked goes out now.
        k.known = p.known;
        k.newer = 0;
        k.note = false;
        g_known_count[slot].store(p.known_count, std::memory_order_release);
        if (!k.ids.empty()) resend |= bit;
    }
    cleared &= ~mask;
    g_cleared_slots.store(cleared, std::memory_order_relaxed);
    // A slot no longer withheld sends what its job kept back. Release: a hook that sees the new mask sees the cleared slots.
    const uint32_t old = g_withheld_slots.exchange(mask, std::memory_order_acq_rel);
    resend |= old & ~mask;
    resend |= recompute_holds_locked();
    if (resend) g_resend_slots.fetch_or(resend, std::memory_order_relaxed);
}

// Every Kiln-only template there is now, and kiln.assets' count of them. nullptr when they can't be listed: the player
// is then taken to have every template, as before this check existed.
std::shared_ptr<const KnownTemplates> kiln_templates_now(const KilnAssetsApi* a, uint64_t* count) {
    *count = 0;
    if (!a) return std::make_shared<KnownTemplates>();
    // The count first: a template added while listing then counts as new to the player, never the other way round.
    *count = a->resource_new_count(kTemplateType);
    if (*count == 0) return std::make_shared<KnownTemplates>();
    size_t n = 0;
    a->resource_list(kTemplateType, nullptr, 0, &n);
    std::vector<KilnAssetKey> keys(n + 256);
    size_t got = 0;
    if (a->resource_list(kTemplateType, keys.data(), keys.size(), &got) != KILN_OK) {
        static std::atomic<int> warned{0};
        if (warned.fetch_add(1) == 0) logf(KILN_LOG_WARN, "net: kiln.assets didn't list the templates: a player is taken to have every Kiln-only template when it is cleared");
        return nullptr;
    }
    auto set = std::make_shared<KnownTemplates>();
    for (size_t i = 0; i < got && i < keys.size(); ++i) {
        if (a->resource_is_new(&keys[i]) != 1) continue;
        Guid16 g{};
        std::memcpy(g.data(), keys[i].guid, g.size());
        set->insert(g);
    }
    return set;
}

// A frame came from `peer`. Vanilla code never writes channel 12, so that peer has Kiln.
void note_proof_locked(KilnPeer peer) {
    if (!g_proved.insert(peer).second) return;
    logf(KILN_LOG_INFO, "net: peer 0x%x has Kiln (first frame on the channel)", peer);
}

// Whether `peer`'s Gameplay Ready goes on now; if not, it is held from here on. HOLD holds a peer without proof;
// HOLD_ALL holds every peer, and only Kiln.Network's release (or a kick, a lower mode, the time limit) ends it.
bool gate_admit_locked(KilnPeer peer) {
    if (g_refused.count(peer)) return false;
    const uint32_t mode = g_gate_mode.load(std::memory_order_relaxed);
    const bool proved = g_proved.count(peer) != 0;
    if (mode == KILN_NET_GATE_OFF || g_let_in.count(peer) || (mode == KILN_NET_GATE_HOLD && proved)) return true;
    g_held.emplace(peer, now_ms());
    if (proved)
        logf(KILN_LOG_INFO, "net: peer 0x%x (has Kiln) sent Gameplay Ready: held until Kiln.Network lets it in, it gets no world data for now", peer);
    else
        logf(KILN_LOG_INFO, "net: peer 0x%x sent Gameplay Ready with no proof of Kiln: held, it gets no world data for now", peer);
    return false;
}

// Called from inside the guarded read loop: never let a C++ exception reach that frame.
void sink_server(const uint8_t* data, uint64_t size, void* user) {
    try {
        sink_server_impl(data, size, static_cast<DrainCtx*>(user));
    } catch (...) {
        C.dropped.fetch_add(1, std::memory_order_relaxed);
    }
}

void sink_server_impl(const uint8_t* data, uint64_t size, DrainCtx* ctx) {
    C.game_frames.fetch_add(1, std::memory_order_relaxed);
    // From the game's shutdown (or the world's stop) on, a frame is read and freed but goes nowhere: nothing answers it.
    if (!g_out.server_open() || size == 0 || size > 65536) {
        C.dropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    // Plain-data copy into the inbox (no throw: reserve failures are caught by the caller's try).
    std::lock_guard<std::mutex> lk(g_mu);
    note_proof_locked(ctx->peer);
    if (size == sizeof(kKnock) && std::memcmp(data, kKnock, sizeof(kKnock)) == 0) return;  // the proof itself: nothing to deliver
    auto it = g_peers.find(ctx->peer);
    if (g_inbox.size() >= kInboxFrames || g_inbox_bytes + size > kInboxBytes) {
        C.dropped.fetch_add(1, std::memory_order_relaxed);
        if (it != g_peers.end()) it->second.dropped++;
        return;
    }
    if (it != g_peers.end() && !it->second.bucket.take(static_cast<size_t>(size))) {
        it->second.dropped++;
        C.dropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_inbox.push_back(Frame{ctx->peer, std::vector<uint8_t>(data, data + size)});
    g_inbox_bytes += static_cast<size_t>(size);
}

void flush_retry(uintptr_t gs);

// A lab peer leaves (DOWN in the next Pre), as a kick of it does.
void forget_lab_locked(KilnPeer peer) {
    auto it = g_peers.find(peer);
    if (it == g_peers.end()) return;
    g_lab_by_key.erase(it->second.lab_key);
    if (it->second.bound) forget_slot(it->second.rec.slot);
    g_peers.erase(it);
    g_proved.erase(peer);
    g_held.erase(peer);
    g_let_in.erase(peer);
    g_refused.erase(peer);
    g_ending.erase(peer);
    g_cleared.erase(peer);
    recompute_withheld_locked();
    g_pending_events.push_back({peer, KILN_NET_PEER_DOWN});
}

// The login failure: false when it is not on this build, it faulted, or the lab switch fails it.
bool send_login_failure(uintptr_t gs, KilnPeer peer, uint8_t reason) {
    if (g_lab_kick_fail.load(std::memory_order_relaxed) >= 1) return false;
    return g_can_kick && knet::login_failure(gs, peer, reason);
}

// `peer` is refused (in g_refused) and the login failure did not reach it (`why`). The game's own session kick ends it
// instead (net.disconnect): what an admin's kick does, on the GameServer thread; the session thread sends the machine its
// kick message and removes its connection about a second later, as for a peer that timed out. Without it, or when it
// faults, the peer stays blocked: g_refused keeps its Gameplay Ready out until it leaves. A lab peer has no machine: the
// session kick of one is forgetting it, as a kick of it is. Server thread, g_mu not held (calls the game).
// KILN_OK: on its way out; KILN_ERR_UNAVAILABLE / KILN_ERR_INTERNAL: blocked (logged once).
KilnResult end_refused(uintptr_t gs, KilnPeer peer, const char* why) {
    const bool lab = (peer & KILN_NET_PEER_LAB) != 0;
    const uint32_t lab_fail = g_lab_kick_fail.load(std::memory_order_relaxed);
    const bool can = g_can_disconnect && lab_fail < 2;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        auto it = g_ending.find(peer);
        if (it != g_ending.end()) {
            if (it->second.blocked) return can ? KILN_ERR_INTERNAL : KILN_ERR_UNAVAILABLE;
            if (now_ms() - it->second.since < kEndWaitMs) return KILN_OK;  // its session kick is under way
        }
    }
    const bool sent = can && peer != 0 && (lab || knet::session_kick(gs, peer));
    std::lock_guard<std::mutex> lk(g_mu);
    if (!lab && !g_peers.count(peer)) return KILN_ERR_NOT_FOUND;  // gone meanwhile
    if (sent) {
        Ending& e = g_ending[peer];
        e.since = now_ms();
        ++e.tries;
        g_held.erase(peer);
        g_let_in.erase(peer);
        logf(KILN_LOG_WARN, "net: %speer 0x%x: %s; ended through the game's own session kick instead (it leaves within about a second)",
             lab ? "lab " : "", peer, why);
        if (lab) forget_lab_locked(peer);
        return KILN_OK;
    }
    if (lab && !g_peers.count(peer)) return KILN_ERR_NOT_FOUND;
    g_ending[peer].blocked = true;
    logf(KILN_LOG_ERROR, "net: %speer 0x%x: %s, and %s: it stays connected but blocked (no world data) until it leaves",
         lab ? "lab " : "", peer, why,
         !g_can_disconnect ? "the game's session kick is not on this build (net.disconnect)"
         : lab_fail >= 2   ? "the session kick fails too (lab switch)"
                           : "the game's session kick faulted");
    return can ? KILN_ERR_INTERNAL : KILN_ERR_UNAVAILABLE;
}

// Ends holds, inside ServerReceive: the game processes the held Gameplay Ready just as if it had arrived now.
void gate_pump(uintptr_t gs) {
    // From the game's shutdown on, no held Gameplay Ready goes on and no login failure is sent: the world is ending.
    if (!g_out.server_open()) return;
    std::vector<KilnPeer> go, refuse;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (g_held.empty()) return;
        const uint64_t t = now_ms();
        const uint32_t mode = g_gate_mode.load(std::memory_order_relaxed);
        const bool off = mode == KILN_NET_GATE_OFF;
        for (auto it = g_held.begin(); it != g_held.end();) {
            const KilnPeer peer = it->first;
            if (g_refused.count(peer)) { ++it; continue; }
            // under HOLD_ALL proof does not end a hold: Kiln.Network decides each peer
            const char* why = mode != KILN_NET_GATE_HOLD_ALL && g_proved.count(peer) ? "it has Kiln"
                              : g_let_in.count(peer)                               ? "Kiln.Network let it in"
                              : off                                                ? "the gate is off"
                                                                                   : nullptr;
            if (why) {
                logf(KILN_LOG_INFO, "net: peer 0x%x goes on after %llu ms in the gate: %s", peer, static_cast<unsigned long long>(t - it->second), why);
                go.push_back(peer);
            } else if (t - it->second > kHoldCapMs) {
                logf(KILN_LOG_ERROR, "net: peer 0x%x was held for %llu s and Kiln.Network didn't decide: refusing it", peer, static_cast<unsigned long long>(kHoldCapMs / 1000));
                refuse.push_back(peer);
                g_refused.insert(peer);
            } else {
                ++it;
                continue;
            }
            g_let_in.erase(peer);
            it = g_held.erase(it);
        }
    }
    for (KilnPeer peer : go) {
        if (peer & KILN_NET_PEER_LAB) {
            logf(KILN_LOG_INFO, "net: lab peer 0x%x passed the gate", peer);
        } else {
            BoolGuard bypass(tl_bypass_machine_login);
            if (!subs().machine_login || !knet::machine_login(gs, peer, kLoginGameplayReady, kGatePriority)) {
                logf(KILN_LOG_ERROR, "net: processing the held Gameplay Ready of peer 0x%x faulted", peer);
            }
        }
    }
    for (KilnPeer peer : refuse) {
        if (peer & KILN_NET_PEER_LAB) {
            logf(KILN_LOG_INFO, "net: lab peer 0x%x refused by the gate's time limit", peer);
            if (g_lab_kick_fail.load(std::memory_order_relaxed) >= 1)
                end_refused(gs, peer, "the gate's time limit refused it and the login failure failed (lab switch)");
        } else if (!send_login_failure(gs, peer, 1)) {
            end_refused(gs, peer, g_lab_kick_fail.load(std::memory_order_relaxed) >= 1 ? "the gate's time limit refused it and the login failure failed (lab switch)"
                                  : g_can_kick ? "the gate's time limit refused it and sending the login failure faulted"
                                               : "the gate's time limit refused it and the login failure is not on this build");
        }
    }
}

void on_machine_login_before(gf::net::machineLogin::BeforeEvent& ev) {
    if (tl_bypass_machine_login) return;
    const auto* message = static_cast<const uint8_t*>(ev.message);
    if (message && *message == kLoginGameplayReady && !is_local_machine(ev.peer)) {
        std::lock_guard<std::mutex> lk(g_mu);
        if (!gate_admit_locked(ev.peer)) {
            ev.cancel();
            return;
        }
    }
}

// `id`, or a parent of it, has a template the game doesn't ship. Lock-free: kiln.assets answers from its snapshot.
bool entity_kiln_only(uintptr_t storage, uint32_t id, const KilnAssetsApi* a, bool* read = nullptr) {
    if (read) *read = false;
    KilnAssetKey key{};
    key.type = kTemplateType;
    for (int depth = 0; depth < kMaxParents && id != 0; ++depth) {
        uint32_t parent = 0;
        if (!knet::entity_template(storage, id, key.guid, &parent)) return false;
        if (read) *read = true;
        if (a->resource_is_new(&key) == 1) return true;
        id = parent;
    }
    return false;
}

bool keep(uintptr_t storage, uint8_t slot, uint32_t entity);

// Sends what this player's job kept back, from inside that job: the game's own thread and moment for this queue. An id
// with no state left has gone out of the player's relevance; if it comes back the game queues it again. An id something
// still keeps (keep(): withheld, a template added after the last clear, a hold) is kept back again.
void resend_kept_back(uintptr_t storage, uintptr_t player, uint8_t slot) {
    g_resend_slots.fetch_and(~(1u << slot), std::memory_order_relaxed);
    std::set<uint32_t> ids;
    {
        std::lock_guard<std::mutex> lk(g_kept[slot].mu);
        ids.swap(g_kept[slot].ids);
    }
    uint8_t options[0x20] = {};  // as the game's own re-queue of a changed entity (0x66914a)
    for (uint32_t id : ids) {
        uint8_t flags = 0;
        const uintptr_t state = knet::player_entity_state(player, id, &flags);
        if (!state || (flags & kStateInHeap) != 0 || keep(storage, slot, id)) continue;
        {
            BoolGuard bypass(tl_bypass_enqueue);
            (void)gf::net::replicationEnqueue::call_downstream(g_owner, kWithholdPriority, reinterpret_cast<void*>(storage),
                                                              reinterpret_cast<void*>(player), reinterpret_cast<void*>(state),
                                                              id, options);
        }
        g_hold_sent.fetch_add(1, std::memory_order_relaxed);
    }
}

// kiln.assets' Kiln-only template count as of this step (see g_step).
uint64_t kiln_template_count(const KilnAssetsApi* a) {
    const uint64_t step = g_step.load(std::memory_order_acquire);
    if (g_count_step.load(std::memory_order_acquire) != step) {
        g_count.store(a->resource_new_count(kTemplateType), std::memory_order_relaxed);
        g_count_step.store(step, std::memory_order_release);
    }
    return g_count.load(std::memory_order_relaxed);
}

// `id`, or a parent of it, has a Kiln-only template that isn't in `known` (nullptr: every template is known). The first
// such template goes to *guid.
bool entity_has_unknown(uintptr_t storage, uint32_t id, const KilnAssetsApi* a, const KnownTemplates* known, Guid16* guid) {
    if (!known) return false;
    KilnAssetKey key{};
    key.type = kTemplateType;
    for (int depth = 0; depth < kMaxParents && id != 0; ++depth) {
        uint32_t parent = 0;
        if (!knet::entity_template(storage, id, key.guid, &parent)) return false;
        if (a->resource_is_new(&key) == 1) {
            std::memcpy(guid->data(), key.guid, guid->size());
            if (!known->count(*guid)) return true;
        }
        id = parent;
    }
    return false;
}

// A cleared player's slot, after a Kiln-only template was added: keeps the entity back if its template (or a parent's)
// came after the player's last clear. Its content ack brings that template's definition; the clear that follows sends it.
bool keep_back_newer(uintptr_t storage, uint32_t entity, const KilnAssetsApi* a, uint8_t slot) {
    KeptBack& k = g_kept[slot];
    std::shared_ptr<const KnownTemplates> known;
    {
        std::lock_guard<std::mutex> lk(k.mu);
        known = k.known;
    }
    Guid16 g{};
    if (!entity_has_unknown(storage, entity, a, known.get(), &g)) return false;
    std::lock_guard<std::mutex> lk(k.mu);
    if (k.known != known) return false;  // cleared again meanwhile: what it knows now includes this template
    g_withheld_total.fetch_add(1, std::memory_order_relaxed);
    if (k.ids.size() < kMaxKeptBack) k.ids.insert(entity);
    if (k.newer++ == 0) {
        k.first_entity = entity;
        k.first_template = g;
        k.note = true;
    }
    return true;
}

// Whether `entity` stays out of `slot`'s queue now; a kept one is remembered for the slot's job to send later. Withheld
// slots keep Kiln-only templates, cleared ones the templates added after their clear, and every slot what a hold keeps
// from it (holds.h: the entity or a parent held from the slot).
bool keep(uintptr_t storage, uint8_t slot, uint32_t entity) {
    const uint32_t slots = g_withheld_slots.load(std::memory_order_acquire);
    if (((slots >> slot) & 1) != 0) {
        const KilnAssetsApi* a = g_assets.load(std::memory_order_acquire);
        if (a && entity_kiln_only(storage, entity, a)) {
            g_withheld_total.fetch_add(1, std::memory_order_relaxed);
            std::lock_guard<std::mutex> lk(g_kept[slot].mu);
            if (g_kept[slot].ids.size() < kMaxKeptBack) g_kept[slot].ids.insert(entity);
            return true;
        }
    } else if (((g_cleared_slots.load(std::memory_order_relaxed) >> slot) & 1) != 0) {
        const KilnAssetsApi* a = g_assets.load(std::memory_order_acquire);
        if (a && kiln_template_count(a) != g_known_count[slot].load(std::memory_order_acquire) && keep_back_newer(storage, entity, a, slot))
            return true;
    }
    const auto parent = [storage](uint32_t id, uint32_t* p) {
        uint8_t guid[16];
        return knet::entity_template(storage, id, guid, p);
    };
    if (knet::holds::held(g_holds, entity, slot, parent)) {
        g_hold_kept.fetch_add(1, std::memory_order_relaxed);
        std::lock_guard<std::mutex> lk(g_kept[slot].mu);
        if (g_kept[slot].ids.size() < kMaxKeptBack) g_kept[slot].ids.insert(entity);
        return true;
    }
    return false;
}

// The game's only way into a player's replication queue (0x6691a0: storage, the player's replication object, the
// entity's state for that player, the entity, options). Runs on the game's replication threads, per changed entity.
// For a cleared peer this is a few loads and the call while no Kiln-only template was added since its clear; after one
// was, it looks up the entity's template until the peer is cleared again.
// With a hold in the world, each push for any slot also walks the entity's parents in the hold table (keep()).
void on_enqueue_before(gf::net::replicationEnqueue::BeforeEvent& ev) {
    if (tl_bypass_enqueue) return;
    const auto storage = reinterpret_cast<uintptr_t>(ev.storage);
    const auto player = reinterpret_cast<uintptr_t>(ev.player);
    const uint32_t slots = g_withheld_slots.load(std::memory_order_acquire);
    const uint32_t cleared = g_cleared_slots.load(std::memory_order_relaxed);
    const uint32_t resend = g_resend_slots.load(std::memory_order_relaxed);
    if ((slots | cleared | resend | g_holds.slots()) != 0) {
        // The object's first byte is the player's slot (0x67d3e1 compares it with entity id - 1 to find the player's own entity).
        const uint8_t slot = *reinterpret_cast<const uint8_t*>(player);
        if (slot < 32) {
            // What the job kept back goes out (keep() looks at each id again): a hold let go, or the slot cleared.
            if (((resend >> slot) & 1) != 0) resend_kept_back(storage, player, slot);
            if (keep(storage, slot, ev.entity)) {
                ev.cancel();
                return;
            }
        }
    }
}

// Logs, from the tick thread, the first entity kept from a cleared player for a template added after its clear.
void note_kept_newer() {
    for (uint32_t slot = 0; slot < 32; ++slot) {
        KeptBack& k = g_kept[slot];
        uint32_t entity = 0;
        Guid16 g{};
        {
            std::lock_guard<std::mutex> lk(k.mu);
            if (!k.note) continue;
            k.note = false;
            entity = k.first_entity;
            g = k.first_template;
        }
        KilnPeer peer = 0;
        {
            std::lock_guard<std::mutex> lk(g_mu);
            for (const auto& [id, p] : g_peers)
                if (p.has_player && p.rec.slot == slot && (p.transport == KILN_NET_TRANSPORT_GAME || p.bound)) peer = id;
        }
        logf(KILN_LOG_INFO, "net: peer 0x%x (slot %u): entity %u of the Kiln template %s, added after its last content ack, waits for its next one",
             peer, slot, entity, guid_text(g.data()).c_str());
    }
}

// Once per server frame (GameServer thread, inside ServerReceive): the packet pool and Kiln's own frame counters into the
// watch (health.h). Four guarded pointer reads and five counter reads; nothing is allocated.
void sample_health(uintptr_t gs) {
    const uint64_t now = now_ms();
    if (g_have_pool) {
        knet::PacketPool p{};
        if (knet::read_packet_pool(gs, &p)) g_health.pool(knet::health::PoolSample{p.used, p.peak, p.capacity, p.stride, p.allocs}, now);
    }
    knet::health::KilnTraffic t;
    t.sent = C.tx_frames.load(std::memory_order_relaxed);
    t.bytes = C.tx_bytes.load(std::memory_order_relaxed);
    t.refused = C.send_failures.load(std::memory_order_relaxed);
    t.dropped = C.dropped.load(std::memory_order_relaxed);
    t.queued = g_out.pending();
    g_health.kiln(t);
}

void drain_server(uintptr_t gs) {
    if (!gs) return;
    g_step.fetch_add(1, std::memory_order_acq_rel);  // see g_step
    // After the server world's stop (until the next one starts) this GameServer is going away: its channel 12 is still
    // read and freed below, but it is not taken as the one to send on.
    const bool world_down = g_out.server_world_down();
    if (!world_down) {
        g_gs.store(gs, std::memory_order_relaxed);
        if (!g_server_seen.exchange(true)) logf(KILN_LOG_INFO, "net: GameServer at %p (server role ready)", reinterpret_cast<void*>(gs));
    }
    C.drains.fetch_add(1, std::memory_order_relaxed);
    knet::MachineSlot slots[32];
    const int n = knet::read_machine_slots(gs, slots, 32);
    for (int i = 0; i < n; ++i) {
        if (!slots[i].peer) continue;
        uintptr_t session = 0;
        const uintptr_t socket = knet::server_socket(gs, slots[i].peer, &session);
        if (!socket) continue;
        DrainCtx ctx{slots[i].peer};
        try {
            if (knet::drain(session, socket, &sink_server, &ctx) < 0) {
                static std::atomic<int> faults{0};
                if (faults.fetch_add(1) < 5) logf(KILN_LOG_ERROR, "net: draining machine 0x%x faulted", slots[i].peer);
            }
        } catch (...) {
            C.dropped.fetch_add(1);
        }
    }
    sample_health(gs);
    if (world_down) return;
    flush_retry(gs);
    gate_pump(gs);
}

void on_after_sync(const gf::net::serverReceive::tap_syncReturn::Event& ev) {
    const uintptr_t gs = reinterpret_cast<uintptr_t>(g_gs_register == 15 ? ev.gameServerR15 : ev.gameServerR13);
    drain_server(gs);
}

// A taken frame: logged the first time and every 1000th (each one was lost to the game's free before 0.2.0-dev.32).
void note_taken(std::atomic<uint64_t>& count, int taken, const char* where) {
    if (taken <= 0) return;
    const uint64_t before = count.fetch_add(static_cast<uint64_t>(taken), std::memory_order_relaxed);
    if (before == 0 || before / 1000 != (before + taken) / 1000)
        logf(KILN_LOG_INFO, "net: %llu Kiln frame(s) so far came while the game's %s loop ran: Kiln read them there (the game used to free them unread)",
             static_cast<unsigned long long>(before + taken), where);
}

// ServerReceive's machine loop, at its SessionRead call (net/ServerMachineRead; the pattern fixes the registers): rdx the
// session, r8 the socket of channel r14 / 8, r9d the machine. Kiln's channel: Kiln reads what waits (into the inbox, as
// its drain after SyncSockets does) and the game reads no socket, so nothing of Kiln's reaches the game's "invalid
// machine message" free. Server thread, inside the game's loop: only the game's own read and free are called.
void on_server_take(gf::net::serverReceive::tap_machineRead::ModifyEvent& ev) {
    if (ev.channelOffset != static_cast<uint64_t>(L.channel) * 8) return;
    try {
        DrainCtx dc{static_cast<KilnPeer>(ev.machine)};
        int taken = 0;
        const uintptr_t next = knet::take_at_read(reinterpret_cast<uintptr_t>(ev.session),
                                                  reinterpret_cast<uintptr_t>(ev.socket), true, &sink_server, &dc, &taken);
        ev.socket = reinterpret_cast<void*>(next);
        note_taken(g_taken_server, taken, "server");
    } catch (...) {
        C.dropped.fetch_add(1, std::memory_order_relaxed);
    }
}

// The receive budget (health.h ReceiveBudget; docs/re/network.md "The receive livelock"). The session thread's receive step
// (net/SessionReceiveLoop) takes and handles received packets until none waits, and the session sends only after it
// returns: when packets come in at least as fast as it handles them, it never returns and the session never sends again.
// These two mid hooks end a call after 512 packets or 25 ms (at least 64 packets), at the top of a turn, where no packet is
// held, along the loop's own way out (net/SessionReceiveExit, the epilogue it takes when nothing waits). Session thread;
// they touch no game memory and call nothing.
double qpc_ms() {
    static const double freq = [] {
        LARGE_INTEGER f;
        QueryPerformanceFrequency(&f);
        return static_cast<double>(f.QuadPart);
    }();
    LARGE_INTEGER c;
    QueryPerformanceCounter(&c);
    return static_cast<double>(c.QuadPart) * 1000.0 / freq;
}
void on_recv_entry(const gf::net::sessionReceiveLoop::tap_entry::Event&) { g_budget.begin(qpc_ms()); }
void on_recv_next(gf::net::sessionReceiveLoop::tap_next::ModifyEvent& ev) {
    if (g_budget.next(qpc_ms())) ev.nextIp = reinterpret_cast<void*>(g_recv_exit);
}

// ---------------------------------------------------------------------------------------------------------------
// Server role: send

// Frames kiln.net dropped, for kiln.log (outbound.h DropLog): every drop is in a line, at most one line a second per peer. They
// were counted only before (Network.Status.SendFailures), so a mod's lost message left no trace (EMBER #2).
knet::DropLog g_drop_log{1000};

// The lines due now (any thread, without g_mu).
void log_drops() {
    const auto lines = g_drop_log.due(now_ms());
    if (lines.empty()) return;
    std::vector<std::string> names;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        for (const auto& l : lines) {
            const auto it = g_peers.find(l.peer);
            names.emplace_back(l.peer == KILN_NET_PEER_SERVER ? "server" : it != g_peers.end() ? it->second.rec.name : "?");
        }
    }
    for (size_t i = 0; i < lines.size(); ++i)
        logf(KILN_LOG_WARN, "net: %zu Kiln frame(s) to %s0x%x ('%s') dropped: the game took none of them in %llu ms, the connection had no "
             "socket any more, or the frame was too big for it (%llu dropped for this peer so far); a mod message among them does not arrive",
             lines[i].frames, lines[i].peer == KILN_NET_PEER_SERVER ? "the server " : "peer ", lines[i].peer, names[i].c_str(),
             static_cast<unsigned long long>(kRetryMs), static_cast<unsigned long long>(lines[i].total));
}

// A frame the game refused or that waited too long: counted for its peer.
void note_refused(KilnPeer peer) {
    g_drop_log.add(peer);
    C.send_failures.fetch_add(1, std::memory_order_relaxed);
    std::lock_guard<std::mutex> lk(g_mu);
    auto it = g_peers.find(peer);
    if (it != g_peers.end()) {
        it->second.dropped++;
        it->second.refused++;
    }
}

void note_sent(KilnPeer peer, size_t len) {
    C.tx_frames.fetch_add(1, std::memory_order_relaxed);
    C.tx_bytes.fetch_add(len, std::memory_order_relaxed);
    std::lock_guard<std::mutex> lk(g_mu);
    auto it = g_peers.find(peer);
    if (it != g_peers.end()) {
        it->second.tx_frames++;
        it->second.tx_bytes += len;
    }
}

KilnResult send_game(KilnPeer to, const uint8_t* data, uint32_t len, bool queue_on_fail) {
    if (!g_out.server_open()) return KILN_ERR_UNAVAILABLE;  // the game's shutdown began, or the server world stopped
    const uintptr_t gs = g_gs.load(std::memory_order_relaxed);
    if (!gs) return KILN_ERR_UNAVAILABLE;
    uintptr_t session = 0;
    const uintptr_t socket = knet::server_socket(gs, to, &session);
    if (!socket) return KILN_ERR_NOT_FOUND;
    uint64_t cap = 0;
    const uint32_t st = knet::send(session, socket, data, len, &cap);
    if (st == 0) {
        note_sent(to, len);
        return KILN_OK;
    }
    if (st == 0xFE) {
        if (cap >= 1024 && cap < g_max_frame.load()) {
            g_max_frame.store(static_cast<uint32_t>(cap & ~3ull));
            logf(KILN_LOG_WARN, "net: channel socket capacity is %llu bytes; max frame lowered", static_cast<unsigned long long>(cap));
        }
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    if (queue_on_fail) {
        const auto q = g_out.queue(to, data, len, now_ms());
        if (q == knet::Outbound::Queued::Yes) return KILN_OK;
        if (q == knet::Outbound::Queued::Closed) return KILN_ERR_UNAVAILABLE;
    }
    note_refused(to);
    static std::atomic<int> logged{0};
    if (logged.fetch_add(1) < 10) logf(KILN_LOG_WARN, "net: the game refused a frame to 0x%x (status %u)", to, st);
    return KILN_ERR_INTERNAL;
}

// Frames the game refused for now, in order, on the server thread (outbound.h: bounded, dropped once the gate closes).
void flush_retry(uintptr_t gs) {
    if (!gs || g_out.pending() == 0) {
        log_drops();  // what an earlier flush dropped within a second of its last line
        return;
    }
    const auto send = [gs](uint32_t peer, const uint8_t* data, size_t len) {
        uintptr_t session = 0;
        const uintptr_t socket = knet::server_socket(gs, peer, &session);
        if (!socket) return knet::Outbound::Sent::Never;
        uint64_t cap = 0;
        if (knet::send(session, socket, data, static_cast<uint32_t>(len), &cap) != 0) return knet::Outbound::Sent::Later;
        note_sent(peer, len);
        return knet::Outbound::Sent::Ok;
    };
    g_out.flush(now_ms(), send, [](uint32_t peer) { note_refused(peer); });
    log_drops();
}

// ---------------------------------------------------------------------------------------------------------------
// Server role: Pre (peers, lab, delivery)

struct Event {
    KilnPeer peer;
    uint32_t kind;
};

void poll_lab(std::vector<Event>& events) {
    if (!knet::lab::is_open()) return;
    static uint8_t buf[65536];
    for (int i = 0; i < 1024; ++i) {
        uint64_t from = 0;
        const int n = knet::lab::recv(buf, sizeof(buf), &from);
        if (n <= 0) break;
        std::lock_guard<std::mutex> lk(g_mu);
        KilnPeer id;
        auto k = g_lab_by_key.find(from);
        if (k == g_lab_by_key.end()) {
            id = KILN_NET_PEER_LAB | g_next_lab++;
            g_lab_by_key[from] = id;
            Peer p;
            p.id = id;
            p.transport = KILN_NET_TRANSPORT_LAB;
            p.lab_key = from;
            p.up_ms = now_ms();
            std::snprintf(p.rec.name, sizeof(p.rec.name), "lab-%u", id & 0xFFFF);
            p.rec.slot = 0xFFFFFFFFu;
            g_peers[id] = p;
            events.push_back({id, KILN_NET_PEER_UP});
            logf(KILN_LOG_INFO, "net: lab peer 0x%x up (%s)", id, knet::lab::describe(from).c_str());
        } else {
            id = k->second;
        }
        Peer& p = g_peers[id];
        p.last_rx_ms = now_ms();
        if (n == 5 && std::memcmp(buf, kLabMagic, sizeof(kLabMagic)) == 0) {
            // Lab only: what a vanilla peer does. It sends nothing on the channel, so this is no proof.
            if (buf[4] == kLabGameplayReady && gate_admit_locked(id)) logf(KILN_LOG_INFO, "net: lab peer 0x%x passed the gate", id);
            continue;
        }
        note_proof_locked(id);
        if (n == sizeof(kKnock) && std::memcmp(buf, kKnock, sizeof(kKnock)) == 0) continue;
        if (!g_out.server_open() || static_cast<size_t>(n) > 65535 || g_inbox.size() >= kInboxFrames ||
            !p.bucket.take(static_cast<size_t>(n))) {
            p.dropped++;
            C.dropped.fetch_add(1);
            continue;
        }
        g_inbox.push_back(Frame{id, std::vector<uint8_t>(buf, buf + n)});
        g_inbox_bytes += static_cast<size_t>(n);
    }
    // forget idle lab peers
    std::lock_guard<std::mutex> lk(g_mu);
    const uint64_t t = now_ms();
    for (auto it = g_peers.begin(); it != g_peers.end();) {
        if (it->second.transport == KILN_NET_TRANSPORT_LAB && t - std::max(it->second.last_rx_ms, it->second.up_ms) > kLabIdleMs) {
            events.push_back({it->first, KILN_NET_PEER_DOWN});
            logf(KILN_LOG_INFO, "net: lab peer 0x%x idle for %llu s: down", it->first, kLabIdleMs / 1000);
            g_lab_by_key.erase(it->second.lab_key);
            g_proved.erase(it->first);
            g_held.erase(it->first);
            g_let_in.erase(it->first);
            g_refused.erase(it->first);
            g_ending.erase(it->first);
            g_cleared.erase(it->first);
            if (it->second.bound) forget_slot(it->second.rec.slot);
            it = g_peers.erase(it);
            recompute_withheld_locked();
        } else {
            ++it;
        }
    }
}

void refresh_game_peers(std::vector<Event>& events) {
    const uintptr_t gs = g_gs.load(std::memory_order_relaxed);
    if (!gs) return;
    knet::MachineSlot slots[32];
    const int n = knet::read_machine_slots(gs, slots, 32);
    if (n < 0) return;
    knet::Record recs[64];
    const int nr = g_have_players ? knet::read_records(gs, recs, 64) : -1;
    std::lock_guard<std::mutex> lk(g_mu);
    std::map<KilnPeer, knet::MachineSlot> live;
    for (int i = 0; i < n; ++i)
        if (slots[i].peer) live[slots[i].peer] = slots[i];
    for (auto it = g_peers.begin(); it != g_peers.end();) {
        if (it->second.transport == KILN_NET_TRANSPORT_GAME && !live.count(it->first)) {
            events.push_back({it->first, KILN_NET_PEER_DOWN});
            log_traffic(it->second, "down");
            if (const auto l = g_drop_log.take(it->first); l.frames)
                logf(KILN_LOG_WARN, "net: %zu more Kiln frame(s) to peer 0x%x ('%s') dropped before it went (%llu in all)", l.frames, it->first,
                     it->second.rec.name, static_cast<unsigned long long>(l.total));
            g_held.erase(it->first);
            g_let_in.erase(it->first);
            g_refused.erase(it->first);
            g_ending.erase(it->first);
            g_cleared.erase(it->first);
            if (it->second.has_player) forget_slot(it->second.rec.slot);  // the slot's next player starts over
            it = g_peers.erase(it);
        } else {
            ++it;
        }
    }
    for (auto& [peer, slot] : live) {
        auto it = g_peers.find(peer);
        if (it == g_peers.end()) {
            Peer p;
            p.id = peer;
            p.up_ms = now_ms();
            p.rec.slot = 0xFFFFFFFFu;
            it = g_peers.emplace(peer, p).first;
            events.push_back({peer, KILN_NET_PEER_UP});
            logf(KILN_LOG_INFO, "net: peer 0x%x up (machine slot %u, flags 0x%x)", peer, peer & 0x7F, slot.flags);
        }
        Peer& p = it->second;
        p.slot_flags = slot.flags;
        bool found = false;
        for (int r = 0; r < nr; ++r) {
            if (recs[r].connection != 0 && recs[r].peer == peer) {
                const bool had = p.has_player;
                p.rec = recs[r];
                if (p.rec.entity == 0) p.rec.entity = recs[r].slot + 1;
                p.has_player = true;
                found = true;
                if (!had) logf(KILN_LOG_INFO, "net: peer 0x%x is player '%s' (slot %u, state %u)", peer, p.rec.name, p.rec.slot, p.rec.state);
                break;
            }
        }
        if (!found) p.has_player = false;
    }
    // A proof can come before the peer is in g_peers; it ends with the machine.
    for (auto it = g_proved.begin(); it != g_proved.end();)
        it = ((*it & KILN_NET_PEER_LAB) == 0 && !live.count(*it)) ? g_proved.erase(it) : std::next(it);
    // A held connection can disappear before Pre reports its UP. Its refusal still ends with that machine.
    for (auto it = g_refused.begin(); it != g_refused.end();)
        it = ((*it & KILN_NET_PEER_LAB) == 0 && !live.count(*it)) ? g_refused.erase(it) : std::next(it);
    for (auto it = g_ending.begin(); it != g_ending.end();)
        it = ((it->first & KILN_NET_PEER_LAB) == 0 && !live.count(it->first)) ? g_ending.erase(it) : std::next(it);
    recompute_withheld_locked();
}

void deliver(const std::vector<Event>& events, std::vector<Frame>& frames, bool client) {
    auto subs = subs_snapshot();
    // replay UP for subscribers that joined late
    std::vector<KilnPeer> up;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        bool any_fresh = false;
        for (auto& s : g_subs)
            if (client ? s.fresh_client : s.fresh_server) any_fresh = true;
        if (any_fresh) {
            if (client) {
                if (g_client_up) up.push_back(KILN_NET_PEER_SERVER);
            } else {
                for (auto& [id, p] : g_peers)
                    if (p.reported_up) up.push_back(id);
            }
        }
    }
    for (auto& s : subs) {
        if (!(client ? s.fresh_client : s.fresh_server) || !s.on_peer) continue;
        for (KilnPeer p : up) s.on_peer(p, KILN_NET_PEER_UP, s.user);
    }
    {
        std::lock_guard<std::mutex> lk(g_mu);
        for (auto& s : g_subs) (client ? s.fresh_client : s.fresh_server) = false;
    }
    for (const auto& e : events)
        if (e.kind == KILN_NET_PEER_UP)
            for (auto& s : subs)
                if (s.on_peer) s.on_peer(e.peer, e.kind, s.user);
    {
        std::lock_guard<std::mutex> lk(g_mu);
        for (const auto& e : events)
            if (e.kind == KILN_NET_PEER_UP && !client) {
                auto it = g_peers.find(e.peer);
                if (it != g_peers.end()) it->second.reported_up = true;
            }
    }
    for (auto& f : frames) {
        C.rx_frames.fetch_add(1, std::memory_order_relaxed);
        C.rx_bytes.fetch_add(f.data.size(), std::memory_order_relaxed);
        {
            std::lock_guard<std::mutex> lk(g_mu);
            Peer* p = nullptr;
            if (client) {
                p = &g_server_peer;
            } else {
                auto it = g_peers.find(f.peer);
                if (it != g_peers.end()) p = &it->second;
            }
            if (!p) continue;  // peer went away before delivery
            p->rx_frames++;
            p->rx_bytes += f.data.size();
            if (!p->logged_frame) {
                p->logged_frame = true;
                logf(KILN_LOG_INFO, "net: first frame from peer 0x%x (%zu bytes)", f.peer, f.data.size());
            }
        }
        for (auto& s : subs)
            if (s.on_frame) s.on_frame(f.peer, f.data.data(), static_cast<uint32_t>(f.data.size()), s.user);
    }
    for (const auto& e : events)
        if (e.kind == KILN_NET_PEER_DOWN)
            for (auto& s : subs)
                if (s.on_peer) s.on_peer(e.peer, e.kind, s.user);
}

// kiln.assets may load after kiln.net. Nothing can be Kiln-only without it: every new template goes through it.
const KilnAssetsApi* assets_api() {
    if (const KilnAssetsApi* a = g_assets.load(std::memory_order_acquire)) return a;
    const auto* a = static_cast<const KilnAssetsApi*>(g_api->service(KilnStr{KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1}, 1));
    if (!a || a->header.size < offsetof(KilnAssetsApi, resource_new_count) + sizeof(void*)) return nullptr;
    g_assets.store(a, std::memory_order_release);
    return a;
}

// A game peer the session kick should have ended is still here kEndWaitMs later: one more session kick, then it counts
// as blocked (it stays refused, never let in, until it leaves). Tick thread, after the refresh.
void watch_ending(uintptr_t gs) {
    std::vector<KilnPeer> again;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (g_ending.empty()) return;
        const uint64_t t = now_ms();
        for (auto& [peer, e] : g_ending) {
            if (e.blocked || (peer & KILN_NET_PEER_LAB) || !g_peers.count(peer) || t - e.since < kEndWaitMs) continue;
            if (e.tries < kEndTries) {
                again.push_back(peer);
                continue;
            }
            e.blocked = true;
            logf(KILN_LOG_ERROR, "net: peer 0x%x is still connected %llu s after the game's session kick: it stays blocked (no world data) until it leaves",
                 peer, static_cast<unsigned long long>((t - e.since) / 1000));
        }
    }
    for (KilnPeer peer : again) end_refused(gs, peer, "still connected after the game's session kick");
}

// The stall watchdog's lines (health.h Watch::due), at most every half second, on the tick thread.
void health_due() {
    const uint64_t now = now_ms();
    if (now < g_health_due_at.load(std::memory_order_relaxed)) return;
    g_health_due_at.store(now + 500, std::memory_order_relaxed);
    for (const std::string& line : g_health.due(now, g_budget_on.load(std::memory_order_relaxed)))
        logf(line.find("sends again") != std::string::npos ? KILN_LOG_INFO : KILN_LOG_WARN, "%s", line.c_str());
}

void KILN_CALL on_server_pre(const KilnTickInfo*, void*) {
    g_step.fetch_add(1, std::memory_order_acq_rel);  // see g_step
    assets_api();
    note_kept_newer();
    health_due();
    std::vector<Event> events;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        for (auto& [p, k] : g_pending_events) events.push_back({p, k});
        g_pending_events.clear();
    }
    refresh_game_peers(events);
    watch_ending(g_gs.load(std::memory_order_relaxed));
    poll_lab(events);
    flush_retry(g_gs.load(std::memory_order_relaxed));
    std::vector<Frame> frames;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        frames.swap(g_inbox);
        g_inbox_bytes = 0;
    }
    deliver(events, frames, false);
}

// ---------------------------------------------------------------------------------------------------------------
// Client role

void sink_client_impl(const uint8_t* data, uint64_t size);
void sink_client(const uint8_t* data, uint64_t size, void*) {
    try {
        sink_client_impl(data, size);
    } catch (...) {
        C.dropped.fetch_add(1, std::memory_order_relaxed);
    }
}

void sink_client_impl(const uint8_t* data, uint64_t size) {
    C.game_frames.fetch_add(1, std::memory_order_relaxed);
    if (!g_out.client_open() || size == 0 || size > 65536) {  // after the game's shutdown: read and freed, delivered nowhere
        C.dropped.fetch_add(1);
        return;
    }
    std::lock_guard<std::mutex> lk(g_mu);
    g_client_heard = true;
    if (!g_client_queue.push(data, static_cast<size_t>(size))) {
        C.dropped.fetch_add(1);
        g_server_peer.dropped++;
    }
}

void client_set_up(bool up, uintptr_t conn) {
    std::lock_guard<std::mutex> lk(g_mu);
    if (up && g_client_up && conn == g_client_conn) return;
    if (g_client_up && (!up || conn != g_client_conn)) {
        g_client_queue.closed();  // after the frames that still wait: they are this connection's
        g_client_outbox.clear();
        g_client_outbox_bytes = 0;
        g_client_up = false;
        logf(KILN_LOG_INFO, "net: connection to the server closed");
    }
    if (up) {
        g_client_up = true;
        g_client_conn = conn;
        g_server_peer = Peer{};
        g_server_peer.id = KILN_NET_PEER_SERVER;
        g_server_peer.up_ms = now_ms();
        g_server_peer.rec.slot = 0xFFFFFFFFu;
        std::snprintf(g_server_peer.rec.name, sizeof(g_server_peer.rec.name), "server");
        g_knocks = 0;
        g_knocked_ready = false;
        g_client_heard = false;
        g_guard.reset();
        g_client_queue.opened();
        logf(KILN_LOG_INFO, "net: connected to a server (channel socket %p)", reinterpret_cast<void*>(conn));
    }
}

void client_deliver() {
    if (g_client_faulted.load()) return;
    std::vector<knet::ClientTurn> turns;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        turns = g_client_queue.take();
    }
    if (turns.empty()) turns.emplace_back();  // a subscriber that came late still gets the UP
    // A DOWN followed by an UP (reconnect) must not deliver the old connection's frames after the UP: each connection's
    // part on its own, in the order they came (client_queue.h).
    for (auto& t : turns) {
        std::vector<Event> up, down;
        if (t.up) up.push_back({KILN_NET_PEER_SERVER, KILN_NET_PEER_UP});
        if (t.down) down.push_back({KILN_NET_PEER_SERVER, KILN_NET_PEER_DOWN});
        std::vector<Frame> frames, none;
        for (auto& f : t.frames) frames.push_back(Frame{KILN_NET_PEER_SERVER, std::move(f)});
        try {
            deliver(up, frames, true);
        } catch (...) {  // a native subscriber's fault: the others still hear that the connection ended
            if (t.down) deliver(down, none, true);
            throw;
        }
        if (t.down) deliver(down, none, true);
    }
}

void client_flush(uintptr_t session, uintptr_t socket) {
    if (!g_out.client_open()) {  // the game's shutdown began: nothing more goes to the server
        std::lock_guard<std::mutex> lk(g_mu);
        g_client_outbox.clear();
        g_client_outbox_bytes = 0;
        return;
    }
    for (int i = 0; i < 4096; ++i) {
        std::vector<uint8_t> f;
        {
            std::lock_guard<std::mutex> lk(g_mu);
            if (g_client_outbox.empty()) return;
            f = std::move(g_client_outbox.front());
            g_client_outbox.pop_front();
            g_client_outbox_bytes -= f.size();
        }
        uint64_t cap = 0;
        const uint32_t st = knet::send(session, socket, f.data(), static_cast<uint32_t>(f.size()), &cap);
        if (st == 0) {
            C.tx_frames.fetch_add(1);
            C.tx_bytes.fetch_add(f.size());
            std::lock_guard<std::mutex> lk(g_mu);
            g_server_peer.tx_frames++;
            g_server_peer.tx_bytes += f.size();
            continue;
        }
        if (st == 0xFE) {
            C.send_failures.fetch_add(1);
            g_drop_log.add(KILN_NET_PEER_SERVER);  // in kiln.log at the next client Pre
            if (cap >= 1024 && cap < g_max_frame.load()) g_max_frame.store(static_cast<uint32_t>(cap & ~3ull));
            continue;  // too big: drop it
        }
        // budget or transient: put it back and try next frame
        std::lock_guard<std::mutex> lk(g_mu);
        g_client_outbox.push_front(std::move(f));
        g_client_outbox_bytes += g_client_outbox.front().size();
        return;
    }
}

void client_queue_knock_locked() {
    g_client_outbox.emplace_back(kKnock, kKnock + sizeof(kKnock));
    g_client_outbox_bytes += sizeof(kKnock);
}

// The proof while the client loads: bounded, because a vanilla server logs one warning per frame on this channel.
void client_knock_on_time() {
    std::lock_guard<std::mutex> lk(g_mu);
    if (!g_out.client_open() || !g_client_up || g_client_heard || g_knocks >= std::size(kKnockMs)) return;
    if (now_ms() - g_server_peer.up_ms < kKnockMs[g_knocks]) return;
    ++g_knocks;
    client_queue_knock_locked();
}

// The game is about to send Gameplay Ready (0x86d9f0; called until it has). The proof goes first, in this call, so a
// slow load can't put Gameplay Ready ahead of it; the server reads channel 12 before the game's own channels.
void on_client_ready(const gf::net::clientGameplayReady::tap_entry::Event& ev) {
    if (g_client_faulted.load()) return;
    const auto gc = reinterpret_cast<uintptr_t>(ev.gameClient);
    try {
        uintptr_t session = 0, set = 0;
        const uintptr_t socket = knet::client_socket(gc, &session, &set);
        if (!socket) return;
        client_set_up(true, socket);
        {
            std::lock_guard<std::mutex> lk(g_mu);
            if (g_knocked_ready) return;
            g_knocked_ready = true;
            client_queue_knock_locked();
        }
        client_flush(session, socket);
    } catch (...) {
        if (!g_client_faulted.exchange(true))
            logf(KILN_LOG_ERROR, "net: exception preparing Gameplay Ready; Kiln client networking disabled until restart");
    }
}

std::string guid_text(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5], g[4], g[7],
                  g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}

// The create's template at the guard's hooks, where this build keeps it: the reader's frame (rbp + net/create.guid, readers
// since client 27054636), or xmm6 at the call on client 26430625's reader (net/CreateTemplateMiss's first strategy pins
// both: the load into xmm6 and nothing writing it before the call). Null where neither: the guard works without it, only
// its log lines cannot name the template.
const knet::TemplateGuid* create_guid(uintptr_t rbp, const KilnXmm* xmm6, knet::TemplateGuid* out) {
    if (L.create_guid >= 0) {
        std::memcpy(out->data(), reinterpret_cast<const void*>(rbp + L.create_guid), out->size());
        return out;
    }
    if (xmm6 && g_guid_in_xmm6) {
        std::memcpy(out->data(), xmm6->bytes, out->size());
        return out;
    }
    return nullptr;
}

std::string guid_name(const knet::TemplateGuid* guid) {
    return guid ? guid_text(guid->data()) : std::string("(unnamed on this build)");
}

// Diagnostics: the first entity of each Kiln-only template this game creates from the server, with the TemplateInfo it found (compare
// kiln.content's "registered in the client world: TemplateInfo ..." line), once per template in this process: whether a
// placed Kiln prop reached this client at all.
std::set<std::array<uint8_t, 16>> g_kiln_created;
void note_kiln_create(uintptr_t rbp, void* template_info, const knet::TemplateGuid& guid) {
    const KilnAssetsApi* a = assets_api();
    if (!a) return;
    KilnAssetKey key{};
    std::memcpy(key.guid, guid.data(), sizeof key.guid);
    key.type = kTemplateType;
    if (a->resource_is_new(&key) != 1) return;
    std::lock_guard<std::mutex> lk(g_mu);
    if (g_kiln_created.size() >= 4096 || !g_kiln_created.insert(guid).second) return;
    logf(KILN_LOG_INFO, "net: this game creates entity %u of the Kiln template %s (TemplateInfo %p; first of that template)",
         *reinterpret_cast<const uint32_t*>(rbp + L.create_entity), guid_text(key.guid).c_str(), template_info);
}

void tell_missing(const knet::TemplateGuid* guid, uint32_t entity) {
    logf(KILN_LOG_WARN, "net: this game has no template %s, which the server uses: its entities aren't created here (first: %u). A server mod you don't have adds it.",
         guid_name(guid).c_str(), entity);
}

// The game's create path right before it uses its template lookup (net/CreateTemplateCall: C 0x961d07, C2 0x96848a), the
// only call of it a message can make fail while the entity doesn't exist yet: r14 is the TemplateInfo. On client 26430625's
// reader it is 0 on a miss, and the game doesn't test it; readers since 27054636 drop a miss on their own branch first
// (on_create_game_drop), so r14 is a template here. On every entity create, so the usual case is one test; a lock and a
// set lookup once something was dropped on this connection.
// Dropping resumes at the branch the game takes when that call fails (@net.create_guard_shape): it frees what the call's
// argument set up and returns an empty result, and its caller then discards the message (C 0x9c70ee).
void on_create_template(gf::net::createEntityReader::tap_templateCall::ModifyEvent& ev) {
    const bool found = ev.templateInfo != nullptr;
    const auto rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    knet::TemplateGuid g{};
    const knet::TemplateGuid* guid = create_guid(rbp, &ev.templateGuidXmm, &g);
    if (found && guid) note_kiln_create(rbp, ev.templateInfo, *guid);
    if (found && g_guard.quiet()) return;
    const uint32_t entity = *reinterpret_cast<const uint32_t*>(rbp + L.create_entity);
    const uint32_t parent = *reinterpret_cast<const uint32_t*>(rbp + L.create_parent);
    bool first = false;
    if (!g_guard.at_call(found, entity, parent, guid, &first)) return;
    if (first) tell_missing(guid, entity);
    ev.nextIp = reinterpret_cast<void*>(g_create_resume);
}

// Readers since client 27054636: the game's own branch for a create whose template it lacks (net/CreateTemplateMiss; C2
// 0x968400). The game writes its line ("Could not find entity template ...") and returns an empty result by itself; Kiln
// only reads here, to name the server mod's template once and to drop that create's children at the call, as on the
// older reader. Rare: only creates of a template this game lacks come here.
void on_create_game_drop(const gf::net::createEntityReader::tap_templateMiss::Event& ev) {
    const auto rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    knet::TemplateGuid g{};
    const knet::TemplateGuid* guid = create_guid(rbp, nullptr, &g);
    const uint32_t entity = *reinterpret_cast<const uint32_t*>(rbp + L.create_entity);
    bool first = false;
    g_guard.game_dropped(entity, guid, &first);
    if (first) tell_missing(guid, entity);
}

// The longest Kiln step that ended on this thread within the last age_ms (the core's tickstats.host v4; none: 0).
size_t slow_step(float age_ms, char* out, size_t cap, float* ms) {
    static const KilnTickStatsHostApi* const table = [] {
        const auto* t = static_cast<const KilnTickStatsHostApi*>(g_api->service(
            KilnStr{KILN_TICKSTATS_HOST_SERVICE, std::strlen(KILN_TICKSTATS_HOST_SERVICE)}, 4u));
        return t && t->header.size >= offsetof(KilnTickStatsHostApi, slow_within) + sizeof(t->slow_within) ? t : nullptr;
    }();
    return table && table->slow_within ? table->slow_within(age_ms, out, cap, ms) : 0;
}

// The game refused a received message since the last step: the one warning of this world (receive_store.h). The receive
// hook's thread is the game's main thread, so the wait it saw and the Kiln steps noted here are that thread's.
void store_drop_step(uint64_t now, uintptr_t gc) {
    uint64_t held = 0, since = 0;
    if (!g_drop_watch.step(now, gc, &held, &since)) return;
    try {
        char part[64];
        float part_ms = 0;
        const size_t n = held ? slow_step(static_cast<float>(now - since), part, sizeof part, &part_ms) : 0;
        logf(KILN_LOG_WARN, "%s", knet::rstore::drop_warning(knet::rstore::store_size(), held, std::string_view(part, n), part_ms).c_str());
    } catch (...) {  // a warning is not worth the client role
    }
}

// ClientReceive's machine loop, at its first SessionRead call of a channel (net/ClientMachineRead; the pattern fixes the
// registers): rdx the session, r8 the server machine's socket of channel rsi. Kiln's channel: Kiln reads what came since
// its drain at the start of this call (the session thread queues while the loop works the voxel and ECS channels, most of
// all while the world loads) and the game reads no socket, so its loop frees nothing of Kiln's. Main thread.
void on_client_take(gf::net::clientReceive::tap_machineRead::ModifyEvent& ev) {
    if (ev.channel != static_cast<uint64_t>(L.channel) || g_client_faulted.load(std::memory_order_relaxed)) return;
    try {
        int taken = 0;
        const uintptr_t next = knet::take_at_read(reinterpret_cast<uintptr_t>(ev.session),
                                                  reinterpret_cast<uintptr_t>(ev.socket), true, &sink_client, nullptr, &taken);
        ev.socket = reinterpret_cast<void*>(next);
        note_taken(g_taken_client, taken, "client");
    } catch (...) {
        C.dropped.fetch_add(1, std::memory_order_relaxed);
    }
}

void on_client_receive_before(gf::net::clientReceive::BeforeEvent& ev) {
    if (g_client_faulted.load()) return;
    const auto gc = reinterpret_cast<uintptr_t>(ev.gameClient);
    const uint64_t stepped = now_ms();
    g_client_watch.receive(stepped);
    store_drop_step(stepped, gc);
    uintptr_t session = 0, set = 0;
    const uintptr_t socket = knet::client_socket(gc, &session, &set);
    try {
        if (socket) {
            client_set_up(true, socket);
            C.drains.fetch_add(1, std::memory_order_relaxed);
            if (knet::drain(session, socket, &sink_client, nullptr) < 0) {
                static std::atomic<int> faults{0};
                if (faults.fetch_add(1) < 5) logf(KILN_LOG_ERROR, "net: draining the server socket faulted");
            }
        } else {
            client_set_up(false, 0);
        }
        // No client-world step for a while (loading screens): deliver from here, on the main thread.
        if (now_ms() - g_client_watch.last_pre() > 1000) client_deliver();
        if (socket) {
            client_knock_on_time();
            client_flush(session, socket);
        }
    } catch (...) {
        // Includes hardware faults in subscribers delivered while no client-world tick is running.
        if (!g_client_faulted.exchange(true))
            logf(KILN_LOG_ERROR, "net: exception in ClientReceive; Kiln client networking disabled until restart");
    }
}

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    if (g_client_faulted.load()) return;
    // a silence of the game's receive step while the world steps is a closed connection; a Pre long after this thread was last
    // seen (held: a joined world's first step, KR-36MA) starts it over, up to kMaxSilentMs in all (client_watch.h)
    uint64_t held = 0, now = now_ms();
    const bool silent = g_client_watch.pre(now, g_client_up, &held);
    if (!g_server_role) log_drops();  // a joined game's (a hosting one logs from its server role)
    if (held > knet::ClientWatch::kSilentMs && g_client_up && !silent) {
        static std::atomic<int> said{0};
        if (said.fetch_add(1, std::memory_order_relaxed) < 5)
            logf(KILN_LOG_INFO, "net: this game's thread was held %llu ms before its world's step (no receive step could run): not counted as "
                 "the server's silence, the connection stays", static_cast<unsigned long long>(held));
    }
    if (silent) {
        logf(KILN_LOG_INFO, "net: no receive step toward the server for %llu ms while this game's world stepped: connection taken as closed",
             static_cast<unsigned long long>(g_client_watch.silence(now)));
        client_set_up(false, 0);
    }
    client_deliver();
}

// The server world stops (`dropped`: frames that were waiting for the game, now dropped): every peer ends with it.
void server_stopped(size_t dropped) {
    std::vector<Event> events;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        for (const auto& [peer, p] : g_peers) {
            events.push_back({peer, KILN_NET_PEER_DOWN});
            if (!is_local_machine(peer)) log_traffic(p, "ends with the server world");
        }
        if (dropped) logf(KILN_LOG_INFO, "net: the server world stops: %zu frame(s) that waited for the game dropped; nothing is sent until the next world starts", dropped);
        g_peers.clear();
        g_lab_by_key.clear();
        g_pending_events.clear();
        g_inbox.clear();
        g_inbox_bytes = 0;
        g_proved.clear();
        g_held.clear();
        g_let_in.clear();
        g_refused.clear();
        g_ending.clear();
        g_cleared.clear();
        for (uint32_t slot = 0; slot < 32; ++slot) forget_slot(slot);
        recompute_withheld_locked();
        g_gs.store(0);
        g_server_seen.store(false);
    }
    std::vector<Frame> frames;
    deliver(events, frames, false);
}

void KILN_CALL on_world_event(const KilnWorldEvent* ev, void*) {
    if (ev && ev->event == KILN_WORLD_STOPPING && ev->kind == KILN_WORLD_SERVER) {
        server_stopped(g_out.server_world_stopped());
        // entity holds name this world's ids: they mean nothing in the next one
        std::lock_guard<std::mutex> lk(g_mu);
        g_hold_entries.clear();
        g_hold_rows.clear();
        g_holds.publish({});
    }
    if (ev && ev->event == KILN_WORLD_STARTED && ev->kind == KILN_WORLD_SERVER) g_out.server_world_started();
    if (ev && ev->event == KILN_WORLD_STOPPING && ev->kind == KILN_WORLD_CLIENT) {
        g_drop_watch.world_stopped();
        // The world is whole until every subscriber of this event ran, so a handler may still look at it. What came in this
        // last step is delivered here, then the connection's end: no Pre of this world follows.
        g_client_watch.world_stopped();
        client_set_up(false, 0);
        try {
            client_deliver();
        } catch (...) {
            if (!g_client_faulted.exchange(true))
                logf(KILN_LOG_ERROR, "net: exception as the client world stops; Kiln client networking disabled until restart");
        }
    }
}

// The game's shutdown line (Kiln's log thread, possibly late): the gate closes for good, in both roles. What waits is
// dropped; channel 12 is still read and freed (the game never holds a Kiln frame), and nothing answers it.
void KILN_CALL on_game_log(int32_t, KilnStr text, void*) {
    if (!text.ptr) return;
    // A received message found no room (a client's line; said in the receive step, on the game's main thread).
    if (g_side == 1 && knet::rstore::is_drop_line(std::string_view(text.ptr, text.len))) {
        g_drop_watch.dropped();
        return;
    }
    // The game's own network trouble lines (health.h classify) go into the watch: the "net" section of tick-stats.jsonl and
    // the stall watchdog count them. Server role only (a client's game log has its own lines).
    if (g_server_role) {
        const auto g = knet::health::classify(std::string_view(text.ptr, text.len));
        if (g != knet::health::GameLine::None) {
            g_health.line(g, now_ms());
            return;
        }
    }
    if (std::string_view(text.ptr, text.len).find(kShutdownLine) == std::string_view::npos) return;
    size_t dropped = 0;
    if (!g_out.begin_shutdown(&dropped)) return;
    size_t client = 0;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        client = g_client_outbox.size();
        g_client_outbox.clear();
        g_client_outbox_bytes = 0;
    }
    C.dropped.fetch_add(dropped + client, std::memory_order_relaxed);
    logf(KILN_LOG_INFO, "net: the game began its shutdown: kiln.net sends nothing more, to any peer (%zu frame(s) that waited dropped); "
         "channel 12 is still read and freed, and nothing answers it", dropped + client);
}

// ---------------------------------------------------------------------------------------------------------------
// Table

void fill_info(const Peer& p, KilnNetPeerInfo* out) {
    std::memset(out, 0, sizeof(*out));
    out->size = sizeof(KilnNetPeerInfo);
    out->peer = p.id;
    out->transport = p.transport;
    out->flags = (p.has_player ? KILN_NET_PEER_HAS_PLAYER : 0u) | ((p.slot_flags & 1) ? KILN_NET_PEER_LOGGED_IN : 0u) |
                 (g_proved.count(p.id) ? KILN_NET_PEER_PROVED : 0u) | (g_held.count(p.id) ? KILN_NET_PEER_HELD : 0u);
    if (p.has_player && p.rec.slot < 32 && ((g_withheld_slots.load(std::memory_order_relaxed) >> p.rec.slot) & 1) != 0)
        out->flags |= KILN_NET_PEER_WITHHELD;
    if (g_refused.count(p.id)) out->flags |= KILN_NET_PEER_REFUSED;
    if (auto e = g_ending.find(p.id); e != g_ending.end()) {
        // Blocked means kept out of the world: a player already in it (record state 3 and on) is only refused.
        const bool in_world = p.has_player && p.rec.state >= 3;
        if (!e->second.blocked) out->flags |= KILN_NET_PEER_ENDING;
        else if (g_refused.count(p.id) && !in_world) out->flags |= KILN_NET_PEER_BLOCKED;
    }
    out->entity = p.has_player ? p.rec.entity : 0;
    out->slot = p.has_player ? p.rec.slot : 0xFFFFFFFFu;
    out->connection = p.has_player ? p.rec.connection : 0;
    out->record_state = p.has_player ? p.rec.state : 0;
    out->account = p.has_player ? p.rec.account : 0;
    out->up_ms = p.up_ms;
    out->rx_frames = p.rx_frames;
    out->rx_bytes = p.rx_bytes;
    out->tx_frames = p.tx_frames;
    out->tx_bytes = p.tx_bytes;
    out->dropped = p.dropped;
    std::snprintf(out->name, sizeof(out->name), "%s", p.rec.name);
}

KilnResult KILN_CALL t_status(KilnNetStatus* out) {
    if (!out || out->size < sizeof(KilnNetStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof(*out));
    out->size = sizeof(KilnNetStatus);
    out->roles = (g_server_role ? KILN_NET_ROLE_SERVER : 0u) |
                 (g_client_role && !g_client_faulted.load() ? KILN_NET_ROLE_CLIENT : 0u);
    out->server_ready = g_server_seen.load() ? 1 : 0;
    out->lab = knet::lab::is_open() ? 1 : 0;
    out->channel = static_cast<uint32_t>(L.channel);
    out->max_frame = g_max_frame.load();
    out->lab_port = knet::lab::is_open() ? g_lab_port : 0;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        out->client_ready = g_client_up && !g_client_faulted.load() ? 1 : 0;
        out->peers = static_cast<uint32_t>(g_peers.size()) + (g_client_up ? 1u : 0u);
        out->subscribers = static_cast<uint32_t>(g_subs.size());
    }
    out->rx_frames = C.rx_frames;
    out->rx_bytes = C.rx_bytes;
    out->tx_frames = C.tx_frames;
    out->tx_bytes = C.tx_bytes;
    out->dropped = C.dropped;
    out->send_failures = C.send_failures;
    out->drains = C.drains;
    out->game_frames_seen = C.game_frames;
    return KILN_OK;
}

KilnResult KILN_CALL t_subscribe(KilnOwner owner, KilnNetFrameFn on_frame, KilnNetPeerFn on_peer, void* user,
                                 KilnHandle* out) {
    if (!on_frame && !on_peer) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::mutex> lk(g_mu);
    const KilnHandle h = g_next_handle++;
    g_subs.push_back(Sub{h, owner, on_frame, on_peer, user, true, true});
    if (out) *out = h;
    return KILN_OK;
}

KilnResult KILN_CALL t_unsubscribe(KilnHandle handle) {
    std::lock_guard<std::mutex> lk(g_mu);
    auto it = std::find_if(g_subs.begin(), g_subs.end(), [&](const Sub& s) { return s.handle == handle; });
    if (it == g_subs.end()) return KILN_ERR_NOT_FOUND;
    g_subs.erase(it);
    return KILN_OK;
}

bool on_server_thread() {
    if (g_api->on_tick_thread()) return true;
    return g_world_api && g_api->on_world_thread(KILN_WORLD_SERVER);
}

KilnResult KILN_CALL t_send(KilnPeer to, const uint8_t* data, uint32_t len) {
    if (!data || len == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (len > g_max_frame.load()) return KILN_ERR_BUFFER_TOO_SMALL;
    if (to == KILN_NET_PEER_SERVER) {
        if (!g_client_role || g_client_faulted.load() || !g_out.client_open()) return KILN_ERR_UNAVAILABLE;
        std::lock_guard<std::mutex> lk(g_mu);
        if (!g_client_up) return KILN_ERR_NOT_FOUND;
        if (g_client_outbox.size() >= kOutboxFrames || g_client_outbox_bytes + len > kOutboxBytes) {
            g_server_peer.dropped++;
            C.dropped.fetch_add(1);
            return KILN_ERR_BUFFER_TOO_SMALL;
        }
        g_client_outbox.emplace_back(data, data + len);
        g_client_outbox_bytes += len;
        return KILN_OK;
    }
    if (to & KILN_NET_PEER_LAB) {
        if (!g_out.server_open()) return KILN_ERR_UNAVAILABLE;
        uint64_t key = 0;
        {
            std::lock_guard<std::mutex> lk(g_mu);
            auto it = g_peers.find(to);
            if (it == g_peers.end() || it->second.transport != KILN_NET_TRANSPORT_LAB) return KILN_ERR_NOT_FOUND;
            key = it->second.lab_key;
            it->second.tx_frames++;
            it->second.tx_bytes += len;
        }
        if (!knet::lab::send(key, data, len)) return KILN_ERR_INTERNAL;
        C.tx_frames.fetch_add(1);
        C.tx_bytes.fetch_add(len);
        return KILN_OK;
    }
    if (!g_server_role) return KILN_ERR_UNAVAILABLE;
    if (!on_server_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_out.server_open()) return KILN_ERR_UNAVAILABLE;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (!g_peers.count(to)) return KILN_ERR_NOT_FOUND;
    }
    if (g_out.pending_for(to)) {  // keep order behind frames already waiting (bounded: kOutboxFrames in all)
        const auto q = g_out.queue(to, data, len, now_ms());
        if (q == knet::Outbound::Queued::Yes) return KILN_OK;
        if (q == knet::Outbound::Queued::Closed) return KILN_ERR_UNAVAILABLE;
        note_refused(to);
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    return send_game(to, data, len, true);
}

KilnResult KILN_CALL t_peers(KilnNetPeerInfo* out, uint32_t capacity, uint32_t* count) {
    std::lock_guard<std::mutex> lk(g_mu);
    uint32_t n = 0;
    auto put = [&](const Peer& p) {
        if (out && n < capacity) fill_info(p, &out[n]);
        ++n;
    };
    if (g_client_up) put(g_server_peer);
    for (auto& [id, p] : g_peers) put(p);
    if (count) *count = n;
    return (out && n > capacity) ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL t_peer_info(KilnPeer peer, KilnNetPeerInfo* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::mutex> lk(g_mu);
    if (peer == KILN_NET_PEER_SERVER) {
        if (!g_client_up) return KILN_ERR_NOT_FOUND;
        fill_info(g_server_peer, out);
        return KILN_OK;
    }
    auto it = g_peers.find(peer);
    if (it == g_peers.end()) return KILN_ERR_NOT_FOUND;
    fill_info(it->second, out);
    return KILN_OK;
}

KilnResult KILN_CALL t_kick(KilnPeer peer, uint32_t reason) {
    if (peer & KILN_NET_PEER_LAB) {
        {
            std::lock_guard<std::mutex> lk(g_mu);
            if (!g_peers.count(peer)) return KILN_ERR_NOT_FOUND;
            if (g_lab_kick_fail.load(std::memory_order_relaxed) == 0) {
                forget_lab_locked(peer);
                logf(KILN_LOG_INFO, "net: lab peer 0x%x kicked (reason %u)", peer, reason);
                return KILN_OK;
            }
            g_refused.insert(peer);
        }
        return end_refused(0, peer, "the login failure failed (lab switch)");
    }
    if (!g_server_role) return KILN_ERR_UNAVAILABLE;
    if (!on_server_thread()) return KILN_ERR_WRONG_THREAD;
    {
        // Refused for good, whatever reaches it below: its Gameplay Ready is never processed while it is connected.
        std::lock_guard<std::mutex> lk(g_mu);
        if (!g_peers.count(peer)) return KILN_ERR_NOT_FOUND;
        g_refused.insert(peer);
    }
    const uintptr_t gs = g_gs.load();
    const bool ok = send_login_failure(gs, peer, static_cast<uint8_t>(reason > 5 ? 5 : reason));
    if (ok) {
        std::lock_guard<std::mutex> lk(g_mu);
        g_held.erase(peer);
        g_let_in.erase(peer);
        logf(KILN_LOG_INFO, "net: kick peer 0x%x reason %u: login failure sent", peer, reason);
        return KILN_OK;
    }
    return end_refused(gs, peer, g_lab_kick_fail.load(std::memory_order_relaxed) >= 1 ? "the login failure failed (lab switch)"
                                 : g_can_kick ? "sending the login failure faulted"
                                              : "the login failure is not on this build (net.kick)");
}

KilnResult KILN_CALL t_peer_of_entity(KilnEntity entity, KilnPeer* out) {
    if (!entity || !out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::mutex> lk(g_mu);
    for (auto& [id, p] : g_peers)
        if (p.has_player && p.rec.entity == entity) {
            *out = id;
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_gate_set(uint32_t mode) {
    if (mode != KILN_NET_GATE_OFF && mode != KILN_NET_GATE_HOLD && mode != KILN_NET_GATE_HOLD_ALL) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_server_role) return KILN_ERR_UNAVAILABLE;
    // A lab transport simulates peers without the game's hook, so it can use the gate on any build.
    if (!g_can_hold && !knet::lab::is_open()) return KILN_ERR_UNAVAILABLE;
    g_gate_mode.store(mode, std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL t_gate_info(KilnNetGateInfo* out) {
    if (!out || out->size < sizeof(KilnNetGateInfo)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof(*out));
    out->size = sizeof(KilnNetGateInfo);
    const KilnAssetsApi* a = assets_api();
    out->caps = ((g_can_hold || knet::lab::is_open()) ? KILN_NET_GATE_CAN_HOLD | KILN_NET_GATE_CAN_HOLD_ALL : 0u) |
                ((g_can_withhold && a) ? KILN_NET_GATE_CAN_WITHHOLD : 0u);
    out->mode = g_gate_mode.load(std::memory_order_relaxed);
    out->kiln_templates = a ? static_cast<uint32_t>(a->resource_new_count(kTemplateType)) : 0;
    out->withheld_slots = g_withheld_slots.load(std::memory_order_relaxed);
    out->withheld_entities = g_withheld_total.load(std::memory_order_relaxed);
    out->dropped_creates = g_guard.dropped_total();
    if (subs().create_guard) out->caps |= KILN_NET_GATE_CAN_GUARD;
    if (g_can_disconnect) out->caps |= KILN_NET_GATE_CAN_DISCONNECT;
    for (uint32_t slot = 0; slot < 32; ++slot) {
        std::lock_guard<std::mutex> k(g_kept[slot].mu);
        if (g_kept[slot].newer) out->newer_slots |= 1u << slot;
    }
    std::lock_guard<std::mutex> lk(g_mu);
    out->held = static_cast<uint32_t>(g_held.size());
    out->missing_templates = static_cast<uint32_t>(g_guard.missing_templates());
    return KILN_OK;
}

KilnResult KILN_CALL t_gate_release(KilnPeer peer) {
    std::lock_guard<std::mutex> lk(g_mu);
    if (!g_held.count(peer)) return KILN_ERR_NOT_FOUND;
    if (g_refused.count(peer)) return KILN_ERR_UNAVAILABLE;
    g_let_in.insert(peer);
    return KILN_OK;
}

int32_t KILN_CALL t_entity_withheld(KilnEntity entity) {
    const KilnAssetsApi* a = assets_api();
    const uintptr_t world = g_api->server_world();
    if (!a || !world || g_world_storage < 0) return -1;
    bool read = false;
    const bool kiln_only = entity_kiln_only(world + static_cast<uintptr_t>(g_world_storage), entity, a, &read);
    return read ? (kiln_only ? 1 : 0) : -1;
}

int32_t KILN_CALL t_template_kiln_only(const uint8_t guid[16]) {
    const KilnAssetsApi* a = assets_api();
    if (!a || !guid) return -1;
    KilnAssetKey key{};
    std::memcpy(key.guid, guid, sizeof(key.guid));
    key.type = kTemplateType;
    return a->resource_is_new(&key);
}

KilnResult KILN_CALL t_withhold_set(KilnPeer peer, uint32_t on) {
    // Clearing takes the Kiln-only templates there are now: Kiln.Network clears a Kiln client when its content state covers
    // them all. Each clear takes them again, and sends what was kept for templates that came after the one before.
    uint64_t count = 0;
    std::shared_ptr<const KnownTemplates> known;
    if (!on) known = kiln_templates_now(assets_api(), &count);
    std::lock_guard<std::mutex> lk(g_mu);
    if (on) {
        g_cleared.erase(peer);
    } else {
        g_cleared.insert(peer);
        if (auto it = g_peers.find(peer); it != g_peers.end()) {
            Peer& p = it->second;
            size_t kept = 0;
            uint64_t newer = 0;
            if (p.has_player && p.rec.slot < 32) {
                std::lock_guard<std::mutex> k(g_kept[p.rec.slot].mu);
                kept = g_kept[p.rec.slot].ids.size();
                newer = g_kept[p.rec.slot].newer;
            }
            if (p.known && count > p.known_count)
                logf(KILN_LOG_INFO, "net: peer 0x%x cleared again: %llu Kiln-only template(s), %llu added since its last clear; %zu kept-back entit%s out (%llu kept for those)",
                     peer, static_cast<unsigned long long>(count), static_cast<unsigned long long>(count - p.known_count), kept, kept == 1 ? "y goes" : "ies go",
                     static_cast<unsigned long long>(newer));
            p.known = known;
            p.known_count = count;
        }
    }
    recompute_withheld_locked();
    return KILN_OK;
}

// ---- kiln.net.holds (kiln_net_holds.h) ----
KilnResult KILN_CALL t_holds_status(KilnNetHoldsStatus* out) {
    if (!out || out->size < sizeof(KilnNetHoldsStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->available = g_can_withhold ? 1u : 0u;
    out->held_slots = g_holds.slots();
    out->kept = g_hold_kept.load(std::memory_order_relaxed);
    out->sent_later = g_hold_sent.load(std::memory_order_relaxed);
    if (!g_can_withhold)
        std::snprintf(out->detail, sizeof out->detail, "%s", "the game's replication queue is not hooked on this build (feature net.withhold)");
    std::lock_guard<std::mutex> lk(g_mu);
    out->entities = static_cast<uint32_t>(g_hold_entries.size());
    return KILN_OK;
}

KilnResult KILN_CALL t_hold(KilnEntity entity, const KilnEntity* seen_by, uint32_t count) {
    if (!entity || count > KILN_NET_HOLDS_SEEN_MAX || (count && !seen_by)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_can_withhold) return KILN_ERR_UNAVAILABLE;
    std::vector<uint32_t> seen(seen_by, seen_by + count);
    std::sort(seen.begin(), seen.end());
    seen.erase(std::unique(seen.begin(), seen.end()), seen.end());
    std::lock_guard<std::mutex> lk(g_mu);
    const auto it = g_hold_entries.find(entity);
    if (it == g_hold_entries.end() && g_hold_entries.size() >= KILN_NET_HOLDS_MAX) return KILN_ERR_BUFFER_TOO_SMALL;
    if (it != g_hold_entries.end() && it->second == seen) return KILN_OK;
    g_hold_entries[entity] = std::move(seen);
    recompute_withheld_locked();
    return KILN_OK;
}

KilnResult KILN_CALL t_release(KilnEntity entity) {
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_can_withhold) return KILN_ERR_UNAVAILABLE;
    std::lock_guard<std::mutex> lk(g_mu);
    if (!g_hold_entries.erase(entity)) return KILN_ERR_NOT_FOUND;
    recompute_withheld_locked();
    return KILN_OK;
}

const KilnNetHoldsApi kHoldsTable = {{sizeof(KilnNetHoldsApi), KILN_NET_HOLDS_VERSION}, &t_holds_status, &t_hold, &t_release};

// A player's replication object in `world`, as the game finds it (0x62b3ec, 0x6690e7): 0x125850 bytes per slot, at +8.
uintptr_t player_object(uintptr_t world, uint32_t slot) {
    uintptr_t base = 0;
    if (!knet::read_mem(world + 0x15fd2a8, &base, sizeof base) || !base) return 0;
    return base + slot * 0x125850ull + 8;
}

bool write_relevance_input(uintptr_t player, uint32_t entity) {
    __try {
        std::memset(reinterpret_cast<void*>(player + 0x8dba0), 0, 0x14);  // the step's list of newly relevant entities
        *reinterpret_cast<uint32_t*>(player + 0x8dba0) = entity;
        *reinterpret_cast<uint16_t*>(player + 0x92ba0) = 1;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

KilnResult KILN_CALL t_lab_selftest(uint32_t op, uint64_t a, uint64_t b, uint64_t* out) {
    if (!knet::lab::is_open() || !on_server_thread() || !out) return KILN_ERR_UNAVAILABLE;
    const uintptr_t world = g_api->server_world();
    if (!world) return KILN_ERR_UNAVAILABLE;
    *out = 0;
    switch (op) {
        case KILN_NET_SELFTEST_CREATE: {
            if (!subs().create_guard || !gf::net::createEntityReader::is_resolved()) return KILN_ERR_UNAVAILABLE;
            // The message as the writer lays it out (0x62c886): tick, entity, parent, GUID, u8, u16 data length.
            uint8_t m[0x40] = {};
            const uint32_t entity = static_cast<uint32_t>(b), parent = static_cast<uint32_t>(b >> 32);
            std::memcpy(m + 4, &entity, 4);
            std::memcpy(m + 8, &parent, 4);
            std::memcpy(m + 0xc, reinterpret_cast<const void*>(a), 16);
            const void* slice[2] = {m, reinterpret_cast<const void*>(sizeof(m))};
            uint64_t result[2] = {0xAAAA, 0xAAAA};
            const auto res = gf::net::createEntityReader::call(g_owner, result, reinterpret_cast<void*>(world), slice, 1, 0);
            if (!res.ok()) {
                logf(KILN_LOG_WARN, "net: lab_selftest: the create reader failed (status %d)", res.status);
                return KILN_ERR_INTERNAL;
            }
            *out = result[0];
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_SLOT: {
            const uintptr_t player = player_object(world, static_cast<uint32_t>(a));
            uint8_t first = 0xFF;
            if (!player || !knet::read_mem(player, &first, 1)) return KILN_ERR_NOT_FOUND;
            *out = first;
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_MASK: {
            std::lock_guard<std::mutex> lk(g_mu);
            g_test_slots = static_cast<uint32_t>(a);
            recompute_withheld_locked();
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_QUEUE: {
            if (!subs().enqueue || !gf::net::relevanceStep::is_resolved()) return KILN_ERR_UNAVAILABLE;
            const uintptr_t player = player_object(world, static_cast<uint32_t>(a));
            if (!player) return KILN_ERR_NOT_FOUND;
            g_step.fetch_add(1, std::memory_order_acq_rel);  // on the tick thread, not in a step's jobs: read kiln.assets' count anew
            // A free slot's byte is 0xFF: mark it taken, as the game does when a player joins. The lab never fills this slot.
            *reinterpret_cast<uint8_t*>(player) = static_cast<uint8_t>(a);
            if (!write_relevance_input(player, static_cast<uint32_t>(b)) ||
                !gf::net::relevanceStep::call(g_owner, reinterpret_cast<void*>(player), reinterpret_cast<void*>(world)).ok())
                return KILN_ERR_INTERNAL;
            knet::read_mem(player + 0x8f8, out, sizeof(*out));  // the heap's size (0x6692e0)
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_HEAP: {
            const uintptr_t player = player_object(world, static_cast<uint32_t>(a));
            if (!player || !knet::read_mem(player + 0x8f8, out, sizeof(*out))) return KILN_ERR_NOT_FOUND;
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_BIND: {
            const KilnPeer peer = static_cast<KilnPeer>(a);
            const uint32_t slot = static_cast<uint32_t>(b);
            if (!(peer & KILN_NET_PEER_LAB) || (slot >= 32 && slot != 0xFFFFFFFFu)) return KILN_ERR_INVALID_ARGUMENT;
            std::lock_guard<std::mutex> lk(g_mu);
            auto it = g_peers.find(peer);
            if (it == g_peers.end()) return KILN_ERR_NOT_FOUND;
            Peer& p = it->second;
            if (p.bound) forget_slot(p.rec.slot);
            p.bound = slot < 32;
            p.has_player = p.bound;
            p.rec.slot = slot;
            if (p.bound) forget_slot(slot);
            recompute_withheld_locked();
            logf(KILN_LOG_INFO, "net: lab peer 0x%x %s", peer, p.bound ? ("stands for the player of slot " + std::to_string(slot)).c_str() : "no longer stands for a player");
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_BIND_MACHINE: {
            const KilnPeer peer = static_cast<KilnPeer>(a);
            const uint32_t machine = static_cast<uint32_t>(b);
            const bool valid = machine < static_cast<uint32_t>(L.machine_count > 0 ? L.machine_count : 17);
            if ((peer && !(peer & KILN_NET_PEER_LAB)) || (!valid && !(peer && machine == 0xFFFFFFFFu))) return KILN_ERR_INVALID_ARGUMENT;
            std::lock_guard<std::mutex> lk(g_mu);
            if (peer) {
                auto it = g_peers.find(peer);
                if (it == g_peers.end()) return KILN_ERR_NOT_FOUND;
                for (auto& [id, other] : g_peers)
                    if (valid && other.machine == static_cast<int32_t>(machine)) other.machine = -1;  // one peer per machine
                it->second.machine = valid ? static_cast<int32_t>(machine) : -1;
                logf(KILN_LOG_INFO, "net: lab peer 0x%x %s", peer, valid ? ("stands for the fake player on machine " + std::to_string(machine)).c_str() : "no longer stands for a fake player");
            }
            for (const auto& [id, p] : g_peers)
                if (valid && p.machine == static_cast<int32_t>(machine)) {
                    *out = id;
                    break;
                }
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_KICK_FAIL: {
            if (a > 2) return KILN_ERR_INVALID_ARGUMENT;
            g_lab_kick_fail.store(static_cast<uint32_t>(a), std::memory_order_relaxed);
            logf(KILN_LOG_INFO, "net: lab switch: %s", a == 0 ? "kicks as usual" : a == 1 ? "the login failure fails" : "the login failure and the session kick fail");
            *out = g_can_disconnect ? 1 : 0;
            return KILN_OK;
        }
        case KILN_NET_SELFTEST_SESSION_KICK: {
            // Index 0 is the server's own machine: the session refuses it (the host) or finds no such machine (another
            // generation), and logs which. Never a remote machine.
            if ((a & 0x7F) != 0 || a > 0xFFFFFFFFull) return KILN_ERR_INVALID_ARGUMENT;
            if (!g_can_disconnect) return KILN_ERR_UNAVAILABLE;
            const uintptr_t gs = g_gs.load();
            if (!gs) return KILN_ERR_UNAVAILABLE;
            if (!knet::session_kick(gs, static_cast<uint32_t>(a))) return KILN_ERR_INTERNAL;
            logf(KILN_LOG_INFO, "net: lab_selftest: the game's session kick of machine %llu queued", static_cast<unsigned long long>(a));
            *out = 1;
            return KILN_OK;
        }
        default:
            return KILN_ERR_INVALID_ARGUMENT;
    }
}

// The table, the Steam peer-to-peer messages members appended (kiln_net.h)
const KilnNetApi kTable = {{sizeof(KilnNetApi), KILN_NET_VERSION}, &t_status, &t_subscribe, &t_unsubscribe,
                           &t_send, &t_peers, &t_peer_info, &t_kick, &t_peer_of_entity,
                           &t_gate_set, &t_gate_info, &t_gate_release, &t_entity_withheld, &t_template_kiln_only,
                           &t_withhold_set, &t_lab_selftest,
                           &knet::steam::st_status, &knet::steam::st_open, &knet::steam::st_close,
                           &knet::steam::st_maintain, &knet::steam::st_send, &knet::steam::st_receive,
                           &knet::steam::st_accept};

// ---------------------------------------------------------------------------------------------------------------
// Boot

bool sym(const char* name, uintptr_t* out) { return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

std::string api_path(int kind) {
    char b[1024];
    size_t n = 0;
    if (g_api->path(kind, b, sizeof b, &n) != KILN_OK) return {};
    return std::string(b, n);
}

uint16_t lab_port_from_config() {
    char env[32];
    const DWORD n = GetEnvironmentVariableA("KILN_NET_LAB_PORT", env, sizeof env);
    if (n > 0 && n < sizeof env) return static_cast<uint16_t>(std::strtoul(env, nullptr, 10));
    try {
        // KILN_PATH_CONFIG: the profile's configDir; an older core answers an error, then <kiln>/config
        std::string dir = api_path(KILN_PATH_CONFIG);
        if (dir.empty()) {
            const std::string kiln = api_path(KILN_PATH_KILN);
            if (kiln.empty()) return 0;
            dir = kiln + "\\config";
        }
        const std::filesystem::path p = std::filesystem::path(std::u8string(dir.begin(), dir.end())) / "network.json";
        std::ifstream f(p);
        if (!f) return 0;
        const auto j = nlohmann::json::parse(f, nullptr, false, true);
        if (j.is_object() && j.contains("labPort") && j["labPort"].is_number_unsigned())
            return static_cast<uint16_t>(j["labPort"].get<unsigned>());
    } catch (...) {
    }
    return 0;
}

// config/network.json "receiveBudget" (default true), or the environment's KILN_NET_RECEIVE_BUDGET=0: the switch of the
// receive budget, for a server owner who wants the game's own receive step back as it was.
bool receive_budget_wanted() {
    char env[8];
    const DWORD n = GetEnvironmentVariableA("KILN_NET_RECEIVE_BUDGET", env, sizeof env);
    if (n > 0 && n < sizeof env) return env[0] != '0';
    try {
        std::string dir = api_path(KILN_PATH_CONFIG);
        if (dir.empty()) {
            const std::string kiln = api_path(KILN_PATH_KILN);
            if (kiln.empty()) return true;
            dir = kiln + "\\config";
        }
        const std::filesystem::path p = std::filesystem::path(std::u8string(dir.begin(), dir.end())) / "network.json";
        std::ifstream f(p);
        if (!f) return true;
        const auto j = nlohmann::json::parse(f, nullptr, false, true);
        if (j.is_object() && j.contains("receiveBudget") && j["receiveBudget"].is_boolean()) return j["receiveBudget"].get<bool>();
    } catch (...) {
    }
    return true;
}

// config/network.json "receiveStore" (default true), or the environment's KILN_NET_RECEIVE_STORE=0: the switch of the
// larger store for received messages (receive_store.h), for a player who wants the game's own back.
bool receive_store_wanted() {
    char env[8];
    const DWORD n = GetEnvironmentVariableA("KILN_NET_RECEIVE_STORE", env, sizeof env);
    if (n > 0 && n < sizeof env) return env[0] != '0';
    try {
        std::string dir = api_path(KILN_PATH_CONFIG);
        if (dir.empty()) {
            const std::string kiln = api_path(KILN_PATH_KILN);
            if (kiln.empty()) return true;
            dir = kiln + "\\config";
        }
        const std::filesystem::path p = std::filesystem::path(std::u8string(dir.begin(), dir.end())) / "network.json";
        std::ifstream f(p);
        if (!f) return true;
        const auto j = nlohmann::json::parse(f, nullptr, false, true);
        if (j.is_object() && j.contains("receiveStore") && j["receiveStore"].is_boolean()) return j["receiveStore"].get<bool>();
    } catch (...) {
    }
    return true;
}

// The "net" section of the server world's tick-stats.jsonl line (kiln.internal.tickstats): the window since the last line.
// Tick thread, once a minute.
size_t KILN_CALL net_tick_section(char* out, size_t cap, void*) {
    try {
        g_health.budget(g_budget.take(), g_budget_on.load(std::memory_order_relaxed));
        const std::string s = g_health.section(now_ms());
        if (s.empty() || s.size() > cap) return 0;
        std::memcpy(out, s.data(), s.size());
        return s.size();
    } catch (...) {
        return 0;
    }
}

// The watch over the game's network session (health.h; docs/re/network.md "The receive livelock"), server role. Each piece
// fails soft and kiln.log says which are on: the packet pool reading (net.packet_pool), the receive budget
// (net.receive_budget, the dedicated server only) and the "net" section of tick-stats.jsonl.
void init_health() {
    g_have_pool = feat("net.packet_pool") && cst("net/gs.session", &L.gs_session) &&
                  cst("net/session.provider", &L.session_provider) && cst("net/provider.online", &L.provider_online) &&
                  cst("net/online.pool", &L.online_pool) && cst("net/pool.used", &L.pool_used) &&
                  cst("net/pool.peak", &L.pool_peak) && cst("net/pool.allocs", &L.pool_allocs) &&
                  cst("net/pool.capacity", &L.pool_capacity) && cst("net/pool.stride", &L.pool_stride);
    const char* budget = "not on this build (sigdb net.receive_budget)";
    uintptr_t next = 0, exit = 0;
    if (g_side != 0) {
        budget = "for the dedicated server only";
    } else if (!receive_budget_wanted()) {
        budget = "off (config/network.json \"receiveBudget\": false, or KILN_NET_RECEIVE_BUDGET=0)";
    } else if (feat("net.receive_budget") && !feat("qualified/net.receive_budget")) {
        // It sets rip on the game's session thread: matching patterns are not enough, the loop's locks and its free were
        // read on each exe its sigdb qualification names (server.d/net.json). Another build keeps the game's own step.
        budget = "off: not measured on this game build (sigdb net.receive_budget's qualification)";
    } else if (feat("net.receive_budget") && gf::net::sessionReceiveLoop::tap_entry::is_resolved() &&
               gf::net::sessionReceiveLoop::tap_next::is_resolved() && sym("net/SessionReceiveExit", &exit) && exit) {
        next = gf::net::sessionReceiveLoop::tap_next::address();
        g_recv_exit = exit;
        auto& s = subs();
        // The turn's hook only with the call's: without the start of each call the count would run across calls. Checked
        // installs (kChecked=true on both taps; kiln-net loads before the session thread starts, so nothing runs there).
        s.recv_entry = gf::net::sessionReceiveLoop::tap_entry::observe(g_owner, &on_recv_entry, 0, 0, "net/SessionReceiveEntry");
        if (s.recv_entry)
            s.recv_next = gf::net::sessionReceiveLoop::tap_next::modify(g_owner, &on_recv_next, 0, 0, "net/SessionReceiveNext");
        if (s.recv_entry && s.recv_next) {
            g_budget_on.store(true, std::memory_order_relaxed);
            budget = "on";
        } else {
            const KilnResult st = !s.recv_entry ? s.recv_entry.status() : s.recv_next.status();
            s.recv_next.reset();
            s.recv_entry.reset();
            logf(KILN_LOG_WARN, "net: the receive budget's hooks did not install (status %d)", st);
            budget = "off: its hooks did not install";
        }
    }
    bool section = false;
    const auto* ts = static_cast<const KilnTickStatsInternalApi*>(g_api->service(
        KilnStr{KILN_TICKSTATS_INTERNAL_SERVICE, sizeof(KILN_TICKSTATS_INTERNAL_SERVICE) - 1}, KILN_TICKSTATS_INTERNAL_VERSION));
    if (ts && ts->header.version == KILN_TICKSTATS_INTERNAL_VERSION &&
        ts->header.size >= offsetof(KilnTickStatsInternalApi, add_section) + sizeof ts->add_section && ts->add_section) {
        KilnHandle h = 0;
        section = ts->add_section(g_owner, "net", &net_tick_section, nullptr, &h) == KILN_OK;
    }
    logf(KILN_LOG_INFO, "net: session watch: packet pool reading %s, receive budget %s (512 packets or 25 ms a call, rva 0x%llx), "
         "tick-stats \"net\" section %s",
         g_have_pool ? "on" : "off (sigdb net.packet_pool)", budget,
         static_cast<unsigned long long>(g_budget_on.load() && next ? next - g_base : 0), section ? "on" : "off (no kiln.internal.tickstats)");
}

bool resolve_session_fns() {
    const bool ok = gf::net::sessionRead::is_resolved() && gf::net::sessionFree::is_resolved() &&
                    gf::net::sessionAlloc::is_resolved() && gf::net::sessionCommit::is_resolved() &&
                    gf::net::sessionAbort::is_resolved() && cst("net/channel", &L.channel);
    R.session_io = ok;
    return ok;
}

// The guard for a Kiln client (kiln_net.h). Fails soft: without it a client behaves as before, and says so.
// Two reader shapes (sigdb net/CreateTemplateMiss): client 26430625's falls into the template call on a miss, where Kiln
// drops it (miss == call); readers since 27054636 drop a miss on the game's own branch, where Kiln only learns of it, and
// the call drops that create's children. Both hooks or none on those readers: the call alone would never see a miss.
void init_create_guard() {
    const uintptr_t call = gf::net::createEntityReader::tap_templateCall::address();
    const uintptr_t miss = gf::net::createEntityReader::tap_templateMiss::address();
    auto& s = subs();
    if (feat("net.client_guard") && call && miss &&
        cst("net/create.entity", &L.create_entity) && cst("net/create.parent", &L.create_parent)) {
        if (!cst("net/create.guid", &L.create_guid)) L.create_guid = -1;  // only where the reader keeps it in its frame
        g_guid_in_xmm6 = miss == call;
        g_create_resume = call + 0x11;  // after the call and its test, which the pattern fixes: the failure branch
        if (miss == call || (s.create_miss = gf::net::createEntityReader::tap_templateMiss::observe(g_owner, &on_create_game_drop, 0, 0, "net/CreateTemplateMiss"))) {
            s.create_guard = gf::net::createEntityReader::tap_templateCall::modify(g_owner, &on_create_template, 0, 0, "net/CreateTemplateCall");
            if (!s.create_guard) s.create_miss.reset();
        } else {
            logf(KILN_LOG_WARN, "net: the game's branch for a template it lacks could not be hooked (status %d): no guard",
                 s.create_miss.status());
        }
        if (s.create_guard)
            logf(KILN_LOG_INFO, "net: guard on the game's create path: %s", miss == call
                     ? "a create of a template this game lacks is dropped, and its children"
                     : "the game drops a create of a template it lacks, Kiln names it and drops its children");
    }
    if (s.create_guard) return;
    // A build the guard isn't ported to: one whose reader tests the template itself (sigdb net.create_game_drops) drops
    // such a create on its own branch (no crash), but nothing names the server mod.
    if (feat("net.create_game_drops"))
        logf(KILN_LOG_INFO, "net: this game drops a create of a template it lacks by itself (its log: \"Could not find entity "
                            "template ...\"); Kiln's guard is not ported to this build: no line naming the server mod that adds it");
    else
        logf(KILN_LOG_WARN, "net: no guard on the game's create path on this build: a template this game lacks crashes it, as without Kiln");
}

// Fails soft, one piece at a time. Kiln clients don't need either piece; Kiln.Network reads the result (gate_info) and
// refuses vanilla clients rather than letting them crash when a piece is missing and something is at stake.
void init_vanilla_gate() {
    auto& s = subs();
    if (feat("net.gate") && gf::net::machineLogin::is_resolved()) {
        s.machine_login = gf::net::machineLogin::before(g_owner, &on_machine_login_before, kGatePriority, 0, "net/MachineLogin");
        g_can_hold = static_cast<bool>(s.machine_login);
    }
    cst("world.storage", &g_world_storage);
    if (feat("net.withhold") && gf::net::replicationEnqueue::is_resolved() && cst("spawn/storage.entity_map", &L.entity_map) &&
        cst("spawn/storage.entity_map_cap", &L.entity_map_cap) && cst("spawn/storage.entity_records", &L.entity_records) &&
        cst("spawn/record.parent", &L.rec_parent) && cst("spawn/record.template", &L.rec_template) && cst("spawn/record.id", &L.rec_id) &&
        cst("net/player.state_map", &L.player_state_map)) {
        s.enqueue = gf::net::replicationEnqueue::before(g_owner, &on_enqueue_before, kWithholdPriority, 0, "net/ReplicationEnqueue");
        g_can_withhold = static_cast<bool>(s.enqueue);
    }
    logf(g_can_hold && g_can_withhold ? KILN_LOG_INFO : KILN_LOG_WARN, "net: clients without Kiln: gate %s, withholding %s",
         g_can_hold ? "available" : "NOT available on this build", g_can_withhold ? "available" : "NOT available on this build");
}

bool init_server_role() {
    const char* feature = g_side == 0 ? "net.transport" : "net.host";
    const uintptr_t after = gf::net::serverReceive::tap_syncReturn::address();
    int64_t reg = 13;
    if (!feat(feature) || !after || !cst("net/gs.sockets", &L.gs_sockets) ||
        !cst("net/sockets.machines", &L.sockets_machines) || !cst("net/machine.stride", &L.machine_stride) ||
        !cst("net/machine.sockets", &L.machine_sockets) || !cst("net/gs.machines", &L.gs_machines) ||
        !cst("net/gs.machine_count", &L.machine_count) || !cst("net/after_sync.gs_register", &reg) ||
        (reg != 13 && reg != 15)) {
        logf(KILN_LOG_INFO, "net: feature %s is off on this build: no server role", feature);
        return false;
    }
    g_gs_register = static_cast<int>(reg);
    g_have_players = feat("net.players") && cst("net/gs.records", &L.gs_records) && cst("net/rec.stride", &L.rec_stride) &&
                     cst("net/rec.count", &L.rec_count) && cst("net/rec.state", &L.rec_state) &&
                     cst("net/rec.peer", &L.rec_peer) && cst("net/rec.account", &L.rec_account) &&
                     cst("net/rec.name", &L.rec_name) && cst("net/rec.entity", &L.rec_entity);
    g_can_kick = feat("net.kick") && gf::net::sendLoginResult::is_resolved();
    R.login_result = g_can_kick;
    // The dedicated server only: a hosted world (the client exe) keeps a refused peer blocked, as before.
    g_can_disconnect = g_side == 0 && feat("net.disconnect") && gf::net::sessionKickMachine::is_resolved() &&
                       cst("net/gs.session", &L.gs_session);
    R.session_kick = g_can_disconnect;
    auto& s = subs();
    s.after_sync = gf::net::serverReceive::tap_syncReturn::observe(g_owner, &on_after_sync, 0, 0, "net/SyncReturn");
    if (!s.after_sync) {
        logf(KILN_LOG_ERROR, "net: mid hook at rva 0x%llx failed (status %d): no server role",
             static_cast<unsigned long long>(after - g_base), s.after_sync.status());
        return false;
    }
    KilnHandle h = 0;
    if (g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &on_server_pre, nullptr, &h) != KILN_OK) {
        logf(KILN_LOG_WARN, "net: no server tick: frames cannot be delivered (server role off)");
        s.after_sync.reset();
        return false;
    }
    init_vanilla_gate();
    // Fails soft: without it the game's loop frees a Kiln frame that came after the drain above, as before 0.2.0-dev.32.
    if (feat(g_side == 0 ? "net.transport_take" : "net.host_take") && gf::net::serverReceive::tap_machineRead::is_resolved())
        s.server_take = gf::net::serverReceive::tap_machineRead::modify(g_owner, &on_server_take, 0, 0, "net/ServerMachineRead");
    if (!s.server_take)
        logf(KILN_LOG_WARN, "net: no hold on channel 12 in the game's machine loop on this build: a Kiln frame that arrives while the loop runs is freed by the game");
    init_health();
    logf(KILN_LOG_INFO, "net: server role on: after-sync hook rva 0x%llx (GameServer in r%d), channel %lld, players %s, kick %s, session kick %s, loop read %s",
         static_cast<unsigned long long>(after - g_base), g_gs_register, static_cast<long long>(L.channel),
         g_have_players ? "on" : "off", g_can_kick ? "on" : "off", g_can_disconnect ? "on" : "off", s.server_take ? "Kiln's" : "the game's");
    return true;
}

bool init_client_role() {
    const uintptr_t recv = gf::net::clientReceive::address();
    if (!feat("net.client") || !recv || !cst("net/gc.sockets", &L.gc_sockets) ||
        !cst("net/client.server_sockets", &L.client_server_sockets)) {
        logf(KILN_LOG_INFO, "net: feature net.client is off on this build: no client role");
        return false;
    }
    auto& s = subs();
    s.client_recv = gf::net::clientReceive::before(g_owner, &on_client_receive_before, 0, 0, "net/ClientReceive");
    if (!s.client_recv) {
        logf(KILN_LOG_ERROR, "net: hooking ClientReceive at rva 0x%llx failed: no client role", static_cast<unsigned long long>(recv - g_base));
        return false;
    }
    if (feat("net.client_ready") && gf::net::clientGameplayReady::tap_entry::is_resolved()) {
        s.client_ready = gf::net::clientGameplayReady::tap_entry::observe(g_owner, &on_client_ready, 0, 0, "net/ClientGameplayReady");
    }
    if (!s.client_ready) logf(KILN_LOG_WARN, "net: no hook on the client's Gameplay Ready on this build: the proof goes out on its timers only");
    init_create_guard();
    // Fails soft: without it the game's loop frees a Kiln frame that came after the drain, as before 0.2.0-dev.32.
    if (feat("net.client_take") && gf::net::clientReceive::tap_machineRead::is_resolved())
        s.client_take = gf::net::clientReceive::tap_machineRead::modify(g_owner, &on_client_take, 0, 0, "net/ClientMachineRead");
    if (!s.client_take)
        logf(KILN_LOG_WARN, "net: no hold on channel 12 in ClientReceive's loop on this build: a Kiln frame that arrives while the loop runs is freed by the game");
    bool ticks = false;
    if (g_world_api) {
        KilnHandle h = 0;
        ticks = g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) == KILN_OK;
    }
    logf(KILN_LOG_INFO, "net: client role on: ClientReceive rva 0x%llx, delivery on %s, loop read %s", static_cast<unsigned long long>(recv - g_base),
         ticks ? "the client world's Pre (main thread)" : "the receive hook (main thread)", s.client_take ? "Kiln's" : "the game's");
    return true;
}

// Steam peer-to-peer messages (kiln_net.h, steam_messages.h): exports, the designated owner, the admitted owners, an
// owner's leases closed when it is revoked, the capability row net.steam_messages and the exit flag
void* steam_lookup(const char* name, void* module) {
    return reinterpret_cast<void*>(GetProcAddress(static_cast<HMODULE>(module), name));
}
void steam_log(int level, const char* text) { logf(level, "%s", text); }

const KilnCapsApi* g_steam_caps = nullptr;
std::atomic<bool> g_steam_row_available{false};
void report_steam_row(uint32_t state, uint32_t reason, const char* text) {
    if (!g_steam_caps) return;
    static const char kName[] = "net.steam_messages";
    g_steam_caps->report(g_owner, KilnStr{kName, sizeof(kName) - 1}, state, reason, KilnStr{text, std::strlen(text)});
}
// On kiln.net's own ticks (server step, client world): the row turns available once a member found Steam ready. No
// Steam call here; the members never touch kiln.caps (its subscribers run on the reporting thread).
void KILN_CALL steam_row_tick(const KilnTickInfo*, void*) {
    if (g_steam_row_available.load(std::memory_order_relaxed) || !knet::steam::ready_seen()) return;
    if (g_steam_row_available.exchange(true)) return;
    report_steam_row(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
                     g_side == KILN_SIDE_SERVER ? "Steam networking messages resolved (GameServer interfaces)"
                                                : "Steam networking messages resolved (user interfaces)");
}

// The core's owner-retiring notification: the retiring owner's leases close (no Steam call, never waits).
void KILN_CALL on_steam_owner_retiring(KilnOwner owner, void*) { knet::steam::owner_retired(owner); }

void KILN_CALL on_native_reload(KilnOwner owner, uint32_t event, void*) {
    static std::vector<Sub> paused;
    std::lock_guard<std::mutex> lk(g_mu);
    kiln::reload_subscriptions(g_subs, paused, owner, event);
}

struct SteamShutdownCtx {
    const KilnHooksApi* hooks;
    const char* label;
};

// Raw detour on SteamGameServer_Shutdown / SteamAPI_Shutdown inside steam_api64.dll (no import-table change).
bool steam_detour_shutdown(void* target, void* detour, void** original, void* user) {
    const auto* ctx = static_cast<const SteamShutdownCtx*>(user);
    const KilnHooksApi* hooks = ctx ? ctx->hooks : nullptr;
    if (!hooks || hooks->header.version < 2 ||
        hooks->header.size < offsetof(KilnHooksApi, open_module) + sizeof(hooks->open_module) ||
        !hooks->open_module || !hooks->raw_detour)
        return false;
    KilnHooksModule mod{};
    mod.size = sizeof mod;
    static const char kSteamDll[] = "steam_api64.dll";
    if (hooks->open_module(g_owner, KilnStr{kSteamDll, sizeof(kSteamDll) - 1}, &mod) != KILN_OK) return false;
    KilnHookOrder order{};
    order.size = sizeof order;
    if (ctx->label) order.label = KilnStr{ctx->label, std::strlen(ctx->label)};
    KilnHandle handle = 0;
    return hooks->raw_detour(g_owner, reinterpret_cast<uintptr_t>(target), &order, detour, original, &handle) ==
           KILN_OK;
}

void init_steam_messages() {
    // steam_api64.dll is a static import of both game executables: it is loaded before Kiln, or not at all. Looked up
    // once, here; no member calls GetModuleHandle or GetProcAddress.
    const HMODULE module = GetModuleHandleW(L"steam_api64.dll");
    knet::steam::Config config;
    config.server = g_side == KILN_SIDE_SERVER;
    config.lookup = module ? &steam_lookup : nullptr;
    config.lookup_user = module;
    config.log = &steam_log;
    // kiln.internal.launch: the services' KilnApi resolves it for a kiln-net.dll of this core's build only; without it
    // no lease opens.
    const auto* launch = static_cast<const KilnLaunchInternalApi*>(
        g_api->service(KilnStr{KILN_LAUNCH_INTERNAL_SERVICE, sizeof(KILN_LAUNCH_INTERNAL_SERVICE) - 1},
                       KILN_LAUNCH_INTERNAL_VERSION));
    if (launch && launch->header.version == KILN_LAUNCH_INTERNAL_VERSION &&
        launch->header.size >= offsetof(KilnLaunchInternalApi, dialect_owner) + sizeof launch->dialect_owner)
        config.dialect_owner = launch->dialect_owner;
    // kiln.internal.owners: whether an owner is alive and what the managed host admitted it to (a C# mod's
    // "steamMessages": true). Without it only the designated owner opens a lease.
    const auto* owners = static_cast<const KilnOwnersInternalApi*>(
        g_api->service(KilnStr{KILN_OWNERS_INTERNAL_SERVICE, sizeof(KILN_OWNERS_INTERNAL_SERVICE) - 1},
                       KILN_OWNERS_INTERNAL_VERSION));
    if (owners && owners->header.version == KILN_OWNERS_INTERNAL_VERSION &&
        owners->header.size >= offsetof(KilnOwnersInternalApi, grants) + sizeof owners->grants)
        config.owner_grants = owners->grants;
    if (owners && owners->header.size >= sizeof *owners && owners->watch_reload)
        (void)owners->watch_reload(g_owner, &on_native_reload, nullptr);
    // A lease never outlives its owner: the core tells kiln.net when an owner is revoked (a mod unloading). Leases can
    // be opened whatever the exports say (open calls no Steam function), so this comes first; without the notification
    // steam_open opens nothing (Config::owners_watched).
    const KilnStr hooks_name{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1};
    const auto* hooks = static_cast<const KilnHooksApi*>(g_api->service(hooks_name, 1));
    KilnHandle observer = 0;
    config.owners_watched =
        hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) &&
        hooks->subscribe_owner_retiring &&
        hooks->subscribe_owner_retiring(g_owner, &on_steam_owner_retiring, nullptr, &observer) == KILN_OK;
    if (!config.owners_watched)
        logf(KILN_LOG_WARN, "net: steam messages: no owner-retiring notification here; no Steam message lease opens");
    const char* missing = nullptr;
    const knet::steam::Presence presence = knet::steam::init(config, &missing);
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof caps->report && caps->report) g_steam_caps = caps;
    char text[160];
    if (presence == knet::steam::Presence::NoModule) {
        report_steam_row(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "steam_api64.dll is not loaded in this process");
        logf(KILN_LOG_INFO, "net: steam messages: steam_api64.dll is not loaded in this process; no Steam messages");
        return;
    }
    if (presence == knet::steam::Presence::MissingExport) {
        std::snprintf(text, sizeof text, "steam_api64.dll has no %s", missing);
        report_steam_row(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, text);
        logf(KILN_LOG_WARN, "net: steam messages: %s; no Steam messages", text);
        return;
    }
    SteamShutdownCtx shutdown_ctx{hooks, config.server ? "net/SteamGameServer_Shutdown" : "net/SteamAPI_Shutdown"};
    const bool shutdown_watched = knet::steam::watch_shutdown(&steam_detour_shutdown, &shutdown_ctx);
    report_steam_row(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION,
                     "waits for Steam: available once a lease member finds it initialised");
    KilnHandle h = 0;
    g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &steam_row_tick, nullptr, &h);
    if (g_world_api && g_side == KILN_SIDE_CLIENT)
        g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &steam_row_tick, nullptr, &h);
    logf(KILN_LOG_INFO, "net: steam messages: %s exports found; leases open for the designated owner (%s) and for owners "
         "the managed host admitted (%s); Steam shutdown %s",
         config.server ? "GameServer" : "user", config.dialect_owner ? "kiln.internal.launch resolved" : "none here",
         config.owner_grants ? "kiln.internal.owners resolved" : "none here",
         shutdown_watched ? "watched" : "exit-only");
}

// Kiln's own exit step: every Steam messages member answers unavailable from now on and calls nothing. No
// UnregisterCallback (the game's SteamAPI_Shutdown may have run); the static callback object stays valid.
void KILN_CALL on_exit_steam(void*) {
    if (!knet::steam::close_for_exit(200))
        logf(KILN_LOG_WARN, "net: steam messages: a member call was still inside Steam at exit (gave up after 200 ms)");
}
}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, side)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    knet::set_owner(owner);
    g_base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    info->id = KilnStr{KILN_NET_SERVICE, sizeof(KILN_NET_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    g_world_api = api->size >= offsetof(KilnApi, session) + sizeof(void*);
    if (g_world_api) {
        g_side = api->side();
    } else {
        KilnBuildInfo bi{};
        bi.size = sizeof(bi);
        g_side = api->build_info(&bi) == KILN_OK ? bi.side : 0;
    }
    if (!resolve_session_fns()) {
        logf(KILN_LOG_WARN, "net: the game's session functions are unresolved on this build; kiln.net is off");
        return KILN_ERR_UNAVAILABLE;
    }
    int64_t mode = -1;
    if (!cst("net/channel.mode", &mode) || mode != 3) {
        logf(KILN_LOG_WARN, "net: game channel %lld is not 'reliable + large' (mode %lld) on this build; kiln.net is off",
             static_cast<long long>(L.channel), static_cast<long long>(mode));
        return KILN_ERR_UNAVAILABLE;
    }
    g_server_role = init_server_role();
    if (g_side == 1) g_client_role = init_client_role();
    if (g_server_role) {
        g_lab_port = lab_port_from_config();
        if (g_lab_port) {
            std::string err;
            if (knet::lab::open(g_lab_port, &err)) {
                logf(KILN_LOG_WARN, "net: LAB transport open on 127.0.0.1:%u (tests only; remove labPort on real servers)", g_lab_port);
                // The server exe has the same create reader, unused: lab_selftest runs the guard on the real function.
                if (g_side == 0) {
                    init_create_guard();
                }
            } else {
                logf(KILN_LOG_ERROR, "net: lab transport: %s", err.c_str());
            }
        }
    }
    if (!g_server_role && !g_client_role) return KILN_ERR_UNAVAILABLE;
    // Before the game's app makes its session (the entry point has not run yet): the store for received messages.
    if (g_side == 1)
        knet::rstore::install(g_api, g_owner, receive_store_wanted(), [](int level, const char* text) { logf(level, "%s", text); });
    if (g_world_api) {
        KilnHandle h = 0;
        g_api->subscribe_world(g_owner, &on_world_event, nullptr, &h);
    }
    // The game's shutdown line closes the gate (on_game_log). Without kiln.log's lines (an older core) the server world's
    // stop still closes the server role.
    if (api->size >= offsetof(KilnApi, subscribe_log) + sizeof(void*) && api->subscribe_log) {
        KilnHandle h = 0;
        if (api->subscribe_log(owner, &on_game_log, nullptr, &h) != KILN_OK)
            logf(KILN_LOG_WARN, "net: no game log lines here: the game's shutdown does not stop Kiln's frames before the world stops");
    }
    // Steam peer-to-peer messages: exports, owner and capability row now; the exit flag at exit
    init_steam_messages();
    if (info->size >= offsetof(KilnPluginInfo, on_unload) + sizeof(info->on_unload)) info->on_unload = &on_exit_steam;
    // Entity holds: a process that serves a world; status() says whether the queue hook is in
    if (g_server_role) api->register_service(owner, KilnStr{KILN_NET_HOLDS_SERVICE, sizeof(KILN_NET_HOLDS_SERVICE) - 1}, &kHoldsTable);
    return api->register_service(owner, KilnStr{KILN_NET_SERVICE, sizeof(KILN_NET_SERVICE) - 1}, &kTable);
}
