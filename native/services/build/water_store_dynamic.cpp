// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's growth of the water heaps: the world's 190 MiB and a player's 40 MiB display; lab debug commands)
// The World Capacity "Water" row is the fill of one TLSF heap, "WaterData_Server" (190 MiB on every pinned build), which
// the server's water simulation lives in (docs/re/world.md "The water store"). Above 0.9 the game trims its water
// chunks; at the end it fails water adds, base water saves and loads, then takes its Fallback heap or its fatal
// out-of-memory error. Kiln grows the heap the way it grows building memory (0.2.0-dev.33.10) and the Fog store
// (0.2.0-dev.33.17), as a third kind in their registry (store_growth.h, StoreKind::Water):
//   - The WaterHeapCreate After-hook attaches that one heap; the shared dispatch vtable sends its alloc and free here.
//     Nothing is reserved up front; a full heap gets a VirtualAlloc'd pool added to its TLSF (32, 64, 128, then 256 MiB
//     steps), within the OS headroom guard and the optional waterStoreMaxMiB cap.
//   - When it cannot grow, the call goes back to the game unchanged: exactly what a full heap does without Kiln.
//   - The registry's TlsfAllocator::destroy hooks release the pools and put the game's vtable back.
//   - The WaterUsedBudget After-hook answers the fill over the room the heap can still reach, so the meter and the
//     game's own trim above 0.9 follow the grown heap.
//   - A player's own water display heap ("WaterData_Client", 40 MiB on every pinned client build) grows the same way:
//     the WaterDisplayCreate After-hook attaches it (StoreSide::Client, the same steps and OS headroom guard, no cap) on
//     a joined player's game and on the host's own game in a hosted world. The server sends each player all of its
//     water, so a grown server can send more than 40 MiB holds. The game's own answer to a full display heap: it drops
//     the chunks whose columns do not fit (that water does not show), puts the small chunk records in its Fallback heap,
//     and stops with its fatal out-of-memory error when that is full too (docs/re/world.md "A player's water display
//     memory").
//   - kiln.log says once, in plain words, when growth could not help a player's display (growth off, the free-memory
//     reserve reached, a game build Kiln cannot grow it on) or the game's own fixed 6 MiB buffer for water messages was
//     full (Kiln never grows that one).
// Lock order as the registry's: g_reg_mu -> slot.grow_mu -> [self + tlsf.spinlock].

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "game_functions/build.g.h"
#include "internal.h"
#include "nlohmann/json.hpp"
#include "services/kiln_net.h"
#include "services/kiln_queries.h"
#include "store_growth.h"
#include "water_store_dynamic.h"
#include "water_wake.h"

namespace kb {
namespace {
namespace gf = kiln::gate::functions;
using namespace kb::vstore_dyn;
using namespace kb::wstore_dyn;

static_assert(kPeerNone == KILN_NET_PEER_NONE);
static_assert(kPeerServer == KILN_NET_PEER_SERVER);
static_assert(kPeerLabBit == KILN_NET_PEER_LAB);
static_assert(kPeerTransportGame == KILN_NET_TRANSPORT_GAME);
static_assert(kPeerHasPlayer == KILN_NET_PEER_HAS_PLAYER);
static_assert(kPeerProved == KILN_NET_PEER_PROVED);
static_assert(kPeerHeld == KILN_NET_PEER_HELD);
static_assert(kPeerRefused == KILN_NET_PEER_REFUSED);
static_assert(kPeerEnding == KILN_NET_PEER_ENDING);
static_assert(kPeerBlocked == KILN_NET_PEER_BLOCKED);

constexpr uint64_t kMeterBudgetCacheMs = 2000ULL;
constexpr uint64_t kCannotGrowLogIntervalMs = 10000ULL;

WaterOffsets g_woff{};
water_wake::Offsets g_wake{};  // lab only (waterstore, waterwatch)
WaterConfig g_wcfg{};
Config g_cfg{};
std::atomic<bool> g_active{false};
std::atomic<bool> g_vanilla_in_world{false};   // at least one non-Kiln player is in the world (state 3)
std::atomic<uint32_t> g_vanilla_count{0};      // last polled count of non-Kiln players in the world
std::atomic<bool> g_vanilla_net_warned{false}; // once-per-run warning when kiln.net server role is unavailable

bool vanilla_cap_active() noexcept { return g_wcfg.cap_for_vanilla && g_vanilla_in_world.load(std::memory_order_acquire); }
InstanceSlot* pin_water(SlotPin& pin) noexcept;

// A player's display heap (the client exe only; written in plugin main before the hook is subscribed).
Config g_dcfg{};             // display_engine_config: waterStoreDynamic, no cap
uint64_t g_display_size = 0;  // build/water.display_size (40 MiB on every pinned client build)
std::atomic<bool> g_display_active{false};
std::atomic<DisplayGrowth> g_display_growth{DisplayGrowth::Unavailable};
std::atomic<bool> g_display_reserve{false};  // a display heap's growth stopped at the OS free-memory reserve

const Offsets& off() noexcept { return store_growth_offsets(); }

// Per slot, beside the engine's state: what the logs and the debug channel need.
struct SlotNotes {
    std::atomic<void*> sim{nullptr};          // the last simulation the meter hook saw on this heap
    std::atomic<bool> load_logged{false};     // the used/capacity line at load
    std::atomic<bool> fallback_warned{false}; // the game served a call from its Fallback heap
    std::atomic<uint32_t> game_answers{0};    // calls Kiln handed back to the game (could not grow)
    std::atomic<float> last_game_ratio{0.f};  // what the game computed at the last meter call
    std::atomic<float> last_kiln_ratio{0.f};  // what Kiln answered
};
// Indexed as the registry's slots; reset when the slot closes (water_store_closing), so a new world's start at zero.
std::array<SlotNotes, kMaxTrackedInstances> g_notes{};
KilnHandle g_tick = 0;
void watch_step(uint64_t step);             // lab only (waterwatch), below
bool watching() noexcept;

SlotNotes& notes_of(const InstanceSlot& st) noexcept { return g_notes[store_growth_index(st)]; }

// A player's display heap (StoreSide::Client) rather than the world's (StoreSide::Server).
bool is_display(const InstanceSlot& st) noexcept { return st.side.load(std::memory_order_acquire) == StoreSide::Client; }
const char* prefix_of(const InstanceSlot& st) noexcept { return is_display(st) ? "water display" : "water store"; }

// The heap is the world's: a dedicated server's, or the game client's that hosts the world (the exe's identity, known
// from the start, unlike the session state while a world is still being made).
const char* host_label() noexcept {
    if (!g_api || !g_api->side) return "unknown host";
    return g_api->side() == KILN_SIDE_SERVER ? "dedicated" : "hosted";
}

// A display heap's game: "hosting" when this process also runs the world (its world heap is open here, or the session
// says so; a hosted world makes its heap before its host's own game connects), else "joined".
const char* display_label() noexcept {
    for (size_t i = 0; i < kMaxTrackedInstances; ++i) {
        InstanceSlot& slot = store_growth_slot(i);
        SlotPin pin;
        void* alloc = slot.alloc_ptr.load(std::memory_order_acquire);
        if (pin.acquire(slot, alloc) && slot.kind == StoreKind::Water &&
            slot.side.load(std::memory_order_acquire) == StoreSide::Server)
            return "hosting";
    }
    if (g_api && g_api->size >= offsetof(KilnApi, session) + sizeof(g_api->session) && g_api->session) {
        KilnSessionInfo s{};
        s.size = sizeof s;
        if (g_api->session(&s) == KILN_OK && s.state == KILN_SESSION_HOST) return "hosting";
    }
    return "joined";
}

const char* deny_text(const ExpandOutcome& r, bool vanilla_cap = false) noexcept {
    if (r.virtual_alloc_failed) return "VirtualAlloc failed";
    if (r.tlsf_add_pool_failed) return "tlsf_add_pool failed";
    switch (r.deny) {
        case PoolDeny::RequestTooLarge: return "one allocation above the 4 GiB a TLSF pool holds";
        case PoolDeny::CapReached:
            return vanilla_cap ? "held at the game's own size while a player without Kiln is in the world (waterStoreCapForVanilla)"
                               : "waterStoreMaxMiB reached";
        case PoolDeny::OsHeadroomExhausted: return "OS memory headroom used up";
        case PoolDeny::FrozenOrDestroying: return "heap frozen or closing";
        default: return "the call still failed after growing";
    }
}

// ---- a player's display: the plain lines, once until the game restarts ----
// Said only where Kiln's growth did not help (display_full_note): growth off, an unmapped game build, the free-memory
// reserve, a heap Kiln could not grow, or the game's own fixed 6 MiB message buffer or message queue (never grown).
std::atomic<bool> g_display_full_said{false};
std::atomic<bool> g_message_full_said{false};
std::atomic<bool> g_queue_full_said{false};

void say_display_note(DisplayNote note, const char* detail = nullptr) noexcept {
    if (note == DisplayNote::None) return;
    if (note == DisplayNote::MessageBuffer) {
        if (g_message_full_said.exchange(true, std::memory_order_acq_rel)) return;
        KB_W("water display: this game skipped some water updates from the server: the game's own 6 MiB buffer for them "
             "was full (its line \"Declined Message. Message data allocator is full\"). Kiln does not grow that buffer, so "
             "some water may not show here until it changes or you rejoin (said once until the game restarts)");
        return;
    }
    if (note == DisplayNote::MessageQueue) {
        if (g_queue_full_said.exchange(true, std::memory_order_acq_rel)) return;
        KB_W("water display: this game skipped some water updates from the server: the game's own queue for them was full "
             "(its line \"Declined Message. Message queue is full\"). Kiln does not grow that queue, so some water may look "
             "out of date here until it changes or you rejoin (said once until the game restarts)");
        return;
    }
    if (g_display_full_said.exchange(true, std::memory_order_acq_rel)) return;
    const char* why = "Kiln could not grow it";
    const char* advice = "The server's owner can cap the server's water with \"waterStoreMaxMiB\" in kiln/config/build.json.";
    switch (note) {
        case DisplayNote::GrowthOff:
            why = "Kiln's growth of it is off (\"waterStoreDynamic\": false in kiln/config/build.json)";
            advice = "Set \"waterStoreDynamic\" back to true, or ask the server's owner to cap the server's water with "
                     "\"waterStoreMaxMiB\".";
            break;
        case DisplayNote::Unmapped:
            why = "Kiln cannot grow it on this game build";
            advice = "Update Kiln, or ask the server's owner to cap the server's water with \"waterStoreMaxMiB\".";
            break;
        case DisplayNote::ReserveReached:
            why = "Kiln stopped growing it to keep this PC's free-memory reserve";
            advice = "Closing other programs gives it room; the server's owner can also cap the server's water with "
                     "\"waterStoreMaxMiB\".";
            break;
        default:
            break;
    }
    KB_W("water display: this game's water display memory is full and %s%s%s%s. The game now answers as it does without "
         "Kiln: some water may not show here, the game keeps small pieces in its own spare memory, and if that spare memory "
         "runs out too the game stops with an out-of-memory error. %s (said once until the game restarts)",
         why, detail ? " (" : "", detail ? detail : "", detail ? ")" : "", advice);
}

// The engine's Ops for the water heap: the registry's, plus the line before the game answers a call Kiln could not
// grow for (water_alloc_impl): rate-limited, and never for a nested call (its outer frame holds grow_mu).
struct WaterOps {
    StoreOps base{};
    bool vanilla_cap = false;
    OsMemBudget query_os_budget() noexcept { return base.query_os_budget(); }
    void* virtual_alloc(uint64_t bytes) noexcept { return base.virtual_alloc(bytes); }
    void virtual_free(void* mem) noexcept { base.virtual_free(mem); }
    void* tlsf_add_pool(void* control, void* mem, uint64_t bytes) noexcept { return base.tlsf_add_pool(control, mem, bytes); }
    bool tlsf_free(void* control, void* ptr) noexcept { return base.tlsf_free(control, ptr); }
    void (*yield_thread)() noexcept = &store_growth_yield;

    void cannot_grow(InstanceSlot& st, const ExpandOutcome& r, size_t size) noexcept {
        notes_of(st).game_answers.fetch_add(1, std::memory_order_relaxed);
        if (size == 0 || r.deny == PoolDeny::FrozenOrDestroying) return;
        const bool display = is_display(st);
        if (display && r.deny == PoolDeny::OsHeadroomExhausted) g_display_reserve.store(true, std::memory_order_release);
        {
            std::lock_guard<std::mutex> lock(st.grow_mu);
            const uint64_t now = GetTickCount64();
            if (st.last_exhausted_log_ms != 0 && (now - st.last_exhausted_log_ms) < kCannotGrowLogIntervalMs) return;
            st.last_exhausted_log_ms = now;
        }
        const char* why = deny_text(r, !display && vanilla_cap);
        KB_W("%s: full and Kiln could not grow it (%s; request %zu B, %u pool(s) added, %llu MiB added, osAvail "
             "%llu MiB); the game answers as without Kiln (%s)",
             prefix_of(st), why, size, st.extra_pool_count.load(std::memory_order_relaxed),
             static_cast<unsigned long long>(st.extra_pool_bytes.load(std::memory_order_relaxed) >> 20),
             static_cast<unsigned long long>(r.os_avail_phys >> 20),
             display ? "that water not shown, or its Fallback heap, then its out-of-memory error"
                     : "its Fallback heap, no water, or its out-of-memory error");
        if (display)
            say_display_note(r.deny == PoolDeny::OsHeadroomExhausted ? DisplayNote::ReserveReached : DisplayNote::CouldNotGrow,
                             r.deny == PoolDeny::OsHeadroomExhausted ? nullptr : why);
    }
};

// The heap's own name (its TLSF heap's InlineString<64>); empty when unreadable.
struct HeapName {
    char text[65]{};
    size_t len = 0;
    std::string_view view() const noexcept { return {text, len}; }
};
HeapName heap_name(const void* alloc) noexcept {
    HeapName out{};
    const auto* a = static_cast<const uint8_t*>(alloc);
    const char* name_ptr = nullptr;
    uint64_t name_len = 0;
    if (!seh_copy(&name_ptr, a + off().tlsf_heap + off().heap_name_ptr, sizeof(name_ptr)) ||
        !seh_copy(&name_len, a + off().tlsf_heap + off().heap_name_len, sizeof(name_len)) || !name_ptr ||
        name_len == 0 || name_len > 64 || !seh_copy(out.text, name_ptr, static_cast<size_t>(name_len)))
        return {};
    out.len = static_cast<size_t>(name_len);
    return out;
}

// The sub-heap's capacity (the TLSF the simulation carves out of the heap whole).
uint64_t sub_capacity(const void* sim) noexcept {
    uint64_t cap = 0;
    if (sim)
        (void)seh_copy(&cap, static_cast<const uint8_t*>(sim) + g_woff.sim_subheap + off().abs_capacity(), sizeof(cap));
    return cap;
}

void maybe_warn_past_stock(InstanceSlot& st, const AllocatorStatsSnapshot& stats) noexcept {
    if (stats.used_bytes <= st.primary_size) return;
    if (!st.logged_vanilla_exceeded.exchange(true, std::memory_order_acq_rel)) {
        KB_W("water store: this world's water now needs more than the game's own %llu MiB heap (used %llu MiB of "
             "%llu MiB); a server without Kiln's water growth (Kiln before 0.2.0-dev.33.17, waterStoreDynamic off, "
             "or no Kiln) runs the same water with its heap full",
             static_cast<unsigned long long>(st.primary_size >> 20),
             static_cast<unsigned long long>(stats.used_bytes >> 20),
             static_cast<unsigned long long>(stats.total_capacity_bytes >> 20));
    }
}

// ---- WaterHeapCreate (After): attach the heap to the registry ----
void on_water_heap_create_after(gf::build::waterHeapCreate::AfterEvent& ev) {
    if (!g_active.load(std::memory_order_acquire) || ev.unwinding() || ev.cancelled()) return;
    void* handle = ev.result();
    if (!handle) return;
    void* alloc = static_cast<uint8_t*>(handle) + g_woff.heap_alloc;
    const uint64_t stock = static_cast<uint64_t>(g_woff.heap_size);
    uint64_t primary_size = 0;
    (void)seh_copy(&primary_size, static_cast<const uint8_t*>(alloc) + off().tlsf_primary_size, sizeof(primary_size));
    const HeapName name = heap_name(alloc);
    if (!is_server_water_heap(primary_size, stock, name.view())) {
        KB_W("water store: not growing this world's water (heap \"%s\" of %llu MiB, expected \"%.*s\" of %llu MiB)",
             name.text, static_cast<unsigned long long>(primary_size >> 20),
             static_cast<int>(kServerHeapName.size()), kServerHeapName.data(), static_cast<unsigned long long>(stock >> 20));
        return;
    }
    const char* why = nullptr;
    switch (store_growth_attach(alloc, handle, StoreKind::Water, StoreSide::Server, stock)) {
        case StoreAttach::Attached:
            KB_I("water store: Kiln grows this world's water heap when it fills (%s, stock %llu MiB)", host_label(),
                 static_cast<unsigned long long>(stock >> 20));
            return;
        case StoreAttach::Tracked:
            return;
        case StoreAttach::BadState: why = "unexpected heap state"; break;
        case StoreAttach::BadVtable: why = "its allocator's vtable is not the expected 5 slots"; break;
        case StoreAttach::VtableMismatch: why = "another allocator vtable than the grown stores'"; break;
        case StoreAttach::Full: why = "the registry of grown heaps is full"; break;
        case StoreAttach::WriteFailed: why = "could not set its allocator"; break;
    }
    KB_W("water store: not growing this world's water (%s)", why ? why : "unknown");
}

// ---- WaterDisplayCreate (After): attach a player's display heap (a joined player's game, or the host's own) ----
// The game's object holds its TlsfAllocator at +0 (C:0x1137570 on 27410447); its teardown ends in
// TlsfAllocator::destroy, where the registry releases the pools and puts the game's vtable back.
void on_water_display_create_after(gf::build::waterDisplayCreate::AfterEvent& ev) {
    if (!g_display_active.load(std::memory_order_acquire) || ev.unwinding() || ev.cancelled()) return;
    void* alloc = ev.result();
    if (!alloc) return;
    uint64_t primary_size = 0;
    (void)seh_copy(&primary_size, static_cast<const uint8_t*>(alloc) + off().tlsf_primary_size, sizeof(primary_size));
    const HeapName name = heap_name(alloc);
    if (!is_display_water_heap(primary_size, g_display_size, name.view())) {
        KB_W("water display: not growing this game's water display memory (heap \"%s\" of %llu MiB, expected \"%.*s\" of "
             "%llu MiB)",
             name.text, static_cast<unsigned long long>(primary_size >> 20), static_cast<int>(kDisplayHeapName.size()),
             kDisplayHeapName.data(), static_cast<unsigned long long>(g_display_size >> 20));
        g_display_growth.store(DisplayGrowth::Unavailable, std::memory_order_release);
        return;
    }
    const char* why = nullptr;
    switch (store_growth_attach(alloc, alloc, StoreKind::Water, StoreSide::Client, g_display_size)) {
        case StoreAttach::Attached: {
            // Info the first time in a run; each later connect at debug (a joined player reconnects often).
            static std::atomic<bool> said{false};
            const int level = said.exchange(true, std::memory_order_acq_rel) ? KILN_LOG_DEBUG : KILN_LOG_INFO;
            logf(level, "water display: Kiln grows this game's water display memory when it fills (%s, stock %llu MiB)",
                 display_label(), static_cast<unsigned long long>(g_display_size >> 20));
            g_display_growth.store(DisplayGrowth::On, std::memory_order_release);
            return;
        }
        case StoreAttach::Tracked:
            return;
        case StoreAttach::BadState: why = "unexpected heap state"; break;
        case StoreAttach::BadVtable: why = "its allocator's vtable is not the expected 5 slots"; break;
        case StoreAttach::VtableMismatch: why = "another allocator vtable than the grown stores'"; break;
        case StoreAttach::Full: why = "the registry of grown heaps is full"; break;
        case StoreAttach::WriteFailed: why = "could not set its allocator"; break;
    }
    g_display_growth.store(DisplayGrowth::Unavailable, std::memory_order_release);
    KB_W("water display: not growing this game's water display memory (%s)", why ? why : "unknown");
}

// ---- WaterUsedBudget (After): the meter and the game's own trim follow the grown heap ----
void on_water_used_budget_after(gf::build::waterUsedBudget::AfterEvent& ev) {
    if (ev.unwinding() || ev.cancelled() || !ev.simulation) return;
    void* alloc = nullptr;
    if (!seh_copy(&alloc, static_cast<const uint8_t*>(ev.simulation) + g_woff.sim_heap, sizeof(alloc)) || !alloc)
        return;
    SlotPin pin;
    InstanceSlot* st = store_growth_pin(alloc, pin);
    if (!st || st->kind != StoreKind::Water || is_display(*st)) return;
    const AllocatorStatsSnapshot stats = snapshot_stats(alloc, off(), &store_growth_yield);
    const OsMemBudget os = store_growth_os_budget(kMeterBudgetCacheMs);
    const float ratio = effective_water_meter_ratio(stats.used_bytes, stats.total_capacity_bytes, sub_capacity(ev.simulation),
                                                    os.safe_headroom, g_cfg.max_bytes, st->primary_size, vanilla_cap_active());
    SlotNotes& notes = notes_of(*st);
    notes.sim.store(ev.simulation, std::memory_order_release);
    notes.last_game_ratio.store(ev.result(), std::memory_order_relaxed);
    notes.last_kiln_ratio.store(ratio, std::memory_order_relaxed);
    ev.set_result(ratio);
    maybe_warn_past_stock(*st, stats);
}

// Polls kiln.net on the tick thread (only when waterStoreCapForVanilla is true and a world water heap is open) to detect
// remote non-Kiln players currently in the world (player record state 3, where water replication is active).
void poll_vanilla_peers() noexcept {
    SlotPin pin;
    InstanceSlot* st = pin_water(pin);
    if (!st) {
        g_vanilla_count.store(0, std::memory_order_relaxed);
        g_vanilla_in_world.store(false, std::memory_order_release);
        return;
    }
    const auto* net = g_api && g_api->service
                          ? static_cast<const KilnNetApi*>(g_api->service(kstr(KILN_NET_SERVICE), KILN_NET_VERSION))
                          : nullptr;
    bool net_ok = net && net->header.size >= offsetof(KilnNetApi, peers) + sizeof(net->peers) && net->peers;
    if (net_ok && net->status) {
        KilnNetStatus nst{};
        nst.size = sizeof nst;
        if (net->status(&nst) == KILN_OK && (nst.roles & KILN_NET_ROLE_SERVER) == 0) net_ok = false;
    }
    if (!net_ok) {
        if (world_running() && !g_vanilla_net_warned.exchange(true, std::memory_order_acq_rel)) {
            KB_W("water store: waterStoreCapForVanilla is on, but kiln.net cannot list this world's players, so Kiln "
                 "cannot tell who plays without Kiln: the water heap grows as usual");
        }
        g_vanilla_count.store(0, std::memory_order_relaxed);
        g_vanilla_in_world.store(false, std::memory_order_release);
        return;
    }
    std::array<KilnNetPeerInfo, 32> buf{};
    uint32_t total = 0;
    KilnResult rc = net->peers(buf.data(), static_cast<uint32_t>(buf.size()), &total);
    const KilnNetPeerInfo* list = buf.data();
    uint32_t n = std::min<uint32_t>(total, static_cast<uint32_t>(buf.size()));
    std::vector<KilnNetPeerInfo> big;
    if (rc == KILN_ERR_BUFFER_TOO_SMALL && total > buf.size()) {
        try {
            big.resize(total);
        } catch (...) {
            return;
        }
        uint32_t total2 = 0;
        rc = net->peers(big.data(), total, &total2);
        list = big.data();
        n = std::min<uint32_t>(total2, total);
    }
    if (rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) return;
    uint32_t vanilla = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const PeerSnapshot snap{list[i].peer, list[i].transport, list[i].flags, list[i].record_state};
        if (is_vanilla_in_world(snap)) ++vanilla;
    }
    g_vanilla_count.store(vanilla, std::memory_order_relaxed);
    const bool now = vanilla > 0;
    const bool prev = g_vanilla_in_world.exchange(now, std::memory_order_acq_rel);
    if (now && !prev) {
        const uint32_t pools = st->extra_pool_count.load(std::memory_order_relaxed);
        if (pools == 0) {
            KB_I("water store: %u player(s) without Kiln in the world: the water heap stays at the game's own %llu MiB "
                 "until none is left, as on a server without Kiln (waterStoreCapForVanilla)",
                 vanilla, static_cast<unsigned long long>(st->primary_size >> 20));
        } else {
            void* alloc = st->alloc_ptr.load(std::memory_order_acquire);
            const AllocatorStatsSnapshot stats = alloc ? snapshot_stats(alloc, off(), &store_growth_yield)
                                                       : AllocatorStatsSnapshot{};
            KB_W("water store: %u player(s) without Kiln joined after the water heap had grown to %llu MiB (%llu MiB used, "
                 "%u pool(s)): it grows no more while they are in, and the Water row counts against the game's own %llu "
                 "MiB again, so the game puts far water to sleep and the row can read full. The water already there is "
                 "still sent to them; the added memory stays until the world closes (waterStoreCapForVanilla)",
                 vanilla, static_cast<unsigned long long>(stats.total_capacity_bytes >> 20),
                 static_cast<unsigned long long>(stats.used_bytes >> 20), pools,
                 static_cast<unsigned long long>(st->primary_size >> 20));
        }
    } else if (!now && prev) {
        KB_I("water store: no player without Kiln is in the world now: the water heap grows again when it fills "
             "(waterStoreCapForVanilla)");
    }
}

// The used/capacity line once a world is running (tick thread, every 64 steps until said) and vanilla-cap peer polling
// (every 8 steps when waterStoreCapForVanilla is true).
void KILN_CALL on_tick(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    if (watching()) watch_step(tick->step);
    if (g_wcfg.cap_for_vanilla && (tick->step & 7) == 0) poll_vanilla_peers();
    if ((tick->step & 63) != 0) return;
    for (size_t i = 0; i < kMaxTrackedInstances; ++i) {
        InstanceSlot& slot = store_growth_slot(i);
        SlotPin pin;
        void* alloc = slot.alloc_ptr.load(std::memory_order_acquire);
        if (!pin.acquire(slot, alloc) || slot.kind != StoreKind::Water || is_display(slot)) continue;
        SlotNotes& notes = g_notes[i];
        void* sim = notes.sim.load(std::memory_order_acquire);
        if (notes.load_logged.load(std::memory_order_relaxed) || !sim || !world_running()) continue;
        notes.load_logged.store(true, std::memory_order_relaxed);
        const AllocatorStatsSnapshot stats = snapshot_stats(alloc, off(), &store_growth_yield);
        KB_I("water store: world loaded, water uses %llu MiB of %llu MiB (the game's own meter %.1f%%, Kiln's %.1f%%; %u "
             "pool(s) added)",
             static_cast<unsigned long long>(stats.used_bytes >> 20),
             static_cast<unsigned long long>(stats.total_capacity_bytes >> 20),
             100.0 * game_water_ratio(stats.used_bytes, slot.primary_size, sub_capacity(sim)),
             100.0 * notes.last_kiln_ratio.load(std::memory_order_relaxed),
             slot.extra_pool_count.load(std::memory_order_relaxed));
    }
}

// kiln/config/build.json's water fields, as written ("waterStoreMaxMiB" in MiB; normalize_water_config at install).
struct RawWaterConfig {
    bool enabled = true;
    uint64_t max_mib = 0;
    bool cap_for_vanilla = false;
};

RawWaterConfig load_config() {
    bool enabled = true;
    uint64_t max_mib = 0;
    bool cap_for_vanilla = false;
    char path[1024];
    size_t len = 0;
    if (g_api && g_api->path && g_api->path(KILN_PATH_CONFIG, path, sizeof(path), &len) == KILN_OK && len < sizeof(path)) {
        std::ifstream file(std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(path), len)) / "build.json");
        if (file) {
            const auto doc = nlohmann::json::parse(file, nullptr, false);
            if (doc.is_object()) {
                if (doc.contains("waterStoreDynamic") && doc["waterStoreDynamic"].is_boolean())
                    enabled = doc["waterStoreDynamic"].get<bool>();
                if (doc.contains("waterStoreMaxMiB") && doc["waterStoreMaxMiB"].is_number())
                    max_mib = max_mib_from_json(doc["waterStoreMaxMiB"].get<double>());
                if (doc.contains("waterStoreCapForVanilla") && doc["waterStoreCapForVanilla"].is_boolean())
                    cap_for_vanilla = doc["waterStoreCapForVanilla"].get<bool>();
            }
        }
    }
    return RawWaterConfig{enabled, max_mib, cap_for_vanilla};
}

bool resolve_water_offsets() noexcept {
    auto cst = [](const char* name, int64_t& dst) noexcept {
        return g_api && g_api->constant && g_api->constant(kstr(name), &dst) == KILN_OK;
    };
    const bool ok = cst("build/water.heap_alloc", g_woff.heap_alloc) && cst("build/water.heap_size", g_woff.heap_size) &&
                    cst("build/water.sim_heap", g_woff.sim_heap) && cst("build/water.sim_subheap", g_woff.sim_subheap);
    // Lab only (waterstore): the trim radius.
    if (!cst("build/water.sim_world", g_woff.sim_world) || !cst("build/water.trim_radius", g_woff.trim_radius))
        g_woff.sim_world = g_woff.trim_radius = -1;
    // Lab only (waterstore, waterwatch): the sleeping chunks and their wakes. Each may be missing on its own.
    g_wake.sim_world = g_woff.sim_world;
    const std::pair<const char*, int64_t*> wake[] = {
        {"build/water.wake_requests", &g_wake.requests}, {"build/water.wake_failed", &g_wake.failed},
        {"build/water.active_chunks", &g_wake.active},   {"build/water.stored_chunks", &g_wake.stored},
        {"build/water.reload_scenes", &g_wake.reload},   {"build/water.sim_mode", &g_wake.mode}};
    for (const auto& [name, at] : wake)
        if (!cst(name, *at)) *at = -1;
    return ok && g_woff.valid();
}

// ---- a player's own water display memory: the game's lines Kiln's growth could not prevent ----
// The game logs a line when its display heap gives a null (a flowing chunk's columns or the chunk map's growth, both
// AllowNull: the game drops that chunk) and when its fixed 6 MiB message buffer or its message queue is full. kiln.log
// says each once (until the game restarts), with what it means for this game's state (display_full_note). Kiln's log
// thread (the game's log mirror), on the game client only: a dedicated server has no display heap.
KilnHandle g_client_log = 0;

void KILN_CALL on_game_log(int32_t, KilnStr text, void*) {
    if (!text.ptr || (g_display_full_said.load(std::memory_order_relaxed) &&
                      g_message_full_said.load(std::memory_order_relaxed) && g_queue_full_said.load(std::memory_order_relaxed)))
        return;
    const ClientWaterFull what = client_water_full(std::string_view(text.ptr, text.len));
    if (what == ClientWaterFull::None) return;
    say_display_note(display_full_note(what, g_display_growth.load(std::memory_order_acquire),
                                       g_display_reserve.load(std::memory_order_acquire)));
}

void client_watch_install() noexcept {
    if (!g_api || !g_api->side || g_api->side() == KILN_SIDE_SERVER || !g_api->subscribe_log) return;
    if (g_api->subscribe_log(g_owner, &on_game_log, nullptr, &g_client_log) != KILN_OK)
        KB_I("water display: the game's log is not readable here, so a full water display memory is not reported");
}

// ---- lab debug channel (debug.cpp) ----
// Which open heap a ballast belongs to: its allocator, and its slot's index and publication (a later world's heap can
// sit at the same address, in the same or another slot).
struct HeapId {
    void* alloc = nullptr;
    size_t slot = 0;
    uint64_t epoch = 0;
    bool operator==(const HeapId&) const = default;
};
HeapId heap_id(const InstanceSlot& st, void* alloc) noexcept {
    return {alloc, store_growth_index(st), st.lifetime.load(std::memory_order_acquire) / InstanceSlot::generation};
}

struct Ballast {
    HeapId heap{};
    std::vector<void*> blocks;
    uint64_t bytes = 0;
};
Ballast g_ballast;  // tick thread only

// The first open world water heap, pinned (never a player's display heap). Each slot is looked at under a pin of its
// own: a SlotPin holds one slot, so a Solid, Fog or display slot pinned on the way must not keep the caller's (it would
// refuse every later slot).
InstanceSlot* pin_water(SlotPin& pin) noexcept {
    auto world_water = [](const InstanceSlot& slot) noexcept { return slot.kind == StoreKind::Water && !is_display(slot); };
    for (size_t i = 0; i < kMaxTrackedInstances; ++i) {
        InstanceSlot& slot = store_growth_slot(i);
        void* alloc = slot.alloc_ptr.load(std::memory_order_acquire);
        bool water = false;
        {
            SlotPin probe;
            water = probe.acquire(slot, alloc) && world_water(slot);
        }
        if (water && pin.acquire(slot, alloc)) return world_water(slot) ? &slot : nullptr;
    }
    return nullptr;
}

// waterwatch: the wake counts once a server step (tick thread only), a line when they move, a total at the end.
struct WakeWatch {
    uint64_t until = 0;  // GetTickCount64 it ends at; 0: off
    uint32_t lines = 0;
    water_wake::Watch seen{};
};
WakeWatch g_watch;
bool watching() noexcept { return g_watch.until != 0; }
constexpr uint32_t kWatchLines = 400;

void say_wakes(const char* what, const water_wake::Counts& c) {
    KB_I("build debug: %s: mode %d, flowing %d, sleeping %d, wake requests %d, failed wakes %d (the game retries up to %d), "
         "scenes reloading %d",
         what, c.mode, c.active, c.stored, c.requests, c.failed, water_wake::kRetryLimit, c.reload);
}

void watch_step(uint64_t step) {
    SlotPin pin;
    InstanceSlot* st = pin_water(pin);
    const void* sim = st ? notes_of(*st).sim.load(std::memory_order_acquire) : nullptr;
    const water_wake::Counts c = water_wake::read_counts(sim, g_wake, &seh_copy);
    if (g_watch.seen.add(c) && g_watch.lines < kWatchLines) {
        ++g_watch.lines;
        char what[48];
        std::snprintf(what, sizeof what, "water watch step %llu", static_cast<unsigned long long>(step));
        say_wakes(what, c);
    }
    if (GetTickCount64() < g_watch.until) return;
    const water_wake::Watch& w = g_watch.seen;
    KB_I("build debug: water watch done: %llu steps, at most %d failed wakes, %d wake requests, %d scenes reloading; %llu "
         "steps with a scene reloading, %llu over the retry limit (longest run %llu)",
         static_cast<unsigned long long>(w.samples), w.max_failed, w.max_requests, w.max_reload,
         static_cast<unsigned long long>(w.reloading), static_cast<unsigned long long>(w.over),
         static_cast<unsigned long long>(w.over_longest));
    g_watch = {};
}

void debug_store() {
    static constexpr const char* kGrowth[] = {"growth on", "growth off by config", "growth off (unmapped build)",
                                              "growth unavailable"};
    // The vanilla-cap part only when waterStoreCapForVanilla is on: with it off the line is the one before the switch.
    char vanilla_note[96] = "";
    if (g_wcfg.cap_for_vanilla)
        std::snprintf(vanilla_note, sizeof vanilla_note, ", waterStoreCapForVanilla %s (%u player(s) without Kiln)",
                      vanilla_cap_active() ? "holding at stock" : "on", g_vanilla_count.load(std::memory_order_relaxed));
    KB_I("build debug: water store %s, cap %llu MiB%s, %s; water display %s%s",
         g_active.load() ? "growth on" : "growth off", static_cast<unsigned long long>(g_cfg.max_bytes >> 20),
         vanilla_note, host_label(),
         g_api && g_api->side && g_api->side() == KILN_SIDE_SERVER
             ? "none (dedicated)"
             : kGrowth[std::min<size_t>(static_cast<size_t>(g_display_growth.load()), 3)],
         g_display_reserve.load() ? ", reserve reached" : "");
    for (size_t i = 0; i < kMaxTrackedInstances; ++i) {
        InstanceSlot& slot = store_growth_slot(i);
        SlotPin pin;
        void* alloc = slot.alloc_ptr.load(std::memory_order_acquire);
        if (!pin.acquire(slot, alloc) || slot.kind != StoreKind::Water) continue;
        const SlotNotes& notes = g_notes[i];
        if (is_display(slot)) {
            const AllocatorStatsSnapshot s = snapshot_stats(alloc, off(), &store_growth_yield);
            KB_I("build debug: water display heap %p (%s) used %llu KiB of %llu KiB (stock %llu KiB), live %u, pools %u "
                 "(+%u Kiln, %llu MiB), fallback %llu KiB in %u, game answers %u",
                 alloc, display_label(), static_cast<unsigned long long>(s.used_bytes >> 10),
                 static_cast<unsigned long long>(s.total_capacity_bytes >> 10),
                 static_cast<unsigned long long>(slot.primary_size >> 10), s.live_alloc_count, s.pool_count,
                 slot.extra_pool_count.load(), static_cast<unsigned long long>(slot.extra_pool_bytes.load() >> 20),
                 static_cast<unsigned long long>(s.fallback_used_bytes >> 10), s.fallback_live_count,
                 notes.game_answers.load());
            continue;
        }
        const AllocatorStatsSnapshot s = snapshot_stats(alloc, off(), &store_growth_yield);
        void* sim = notes.sim.load(std::memory_order_acquire);
        const uint64_t sub = sub_capacity(sim);
        int32_t radius = -1;
        uintptr_t world = 0;
        if (sim && g_woff.sim_world >= 0 &&
            seh_copy(&world, static_cast<const uint8_t*>(sim) + g_woff.sim_world, sizeof(world)) && world)
            (void)seh_copy(&radius, reinterpret_cast<const void*>(world + g_woff.trim_radius), sizeof(radius));
        KB_I("build debug: water heap %p used %llu KiB of %llu KiB (stock %llu KiB, sub %llu KiB), live %u, pools %u "
             "(+%u Kiln, %llu MiB), fallback %llu KiB in %u, game meter %.4f (stock heap %.4f), Kiln meter %.4f, trim "
             "radius %d, game answers %u, ballast %llu KiB",
             alloc, static_cast<unsigned long long>(s.used_bytes >> 10),
             static_cast<unsigned long long>(s.total_capacity_bytes >> 10),
             static_cast<unsigned long long>(slot.primary_size >> 10), static_cast<unsigned long long>(sub >> 10),
             s.live_alloc_count, s.pool_count, slot.extra_pool_count.load(),
             static_cast<unsigned long long>(slot.extra_pool_bytes.load() >> 20),
             static_cast<unsigned long long>(s.fallback_used_bytes >> 10), s.fallback_live_count,
             notes.last_game_ratio.load(), game_water_ratio(s.used_bytes, slot.primary_size, sub),
             notes.last_kiln_ratio.load(), radius, notes.game_answers.load(),
             static_cast<unsigned long long>(g_ballast.heap == heap_id(slot, alloc) ? g_ballast.bytes >> 10 : 0));
        say_wakes("water chunks", water_wake::read_counts(sim, g_wake, &seh_copy));
    }
    water_wake_debug();
}

// Ballast: blocks taken from the water heap through its own vtable (AllowNull, so a full heap answers null instead of
// its Fallback or fatal path), to bring the heap to its end without hours of real water. 0 gives them all back.
// A world closed with ballast held drops it with its heap (never freed into the next world's, even at the same address).
void debug_ballast(uint64_t mib, uint64_t block_kib) {
    SlotPin pin;
    InstanceSlot* st = pin_water(pin);
    if (!st) return KB_I("build debug: waterballast: no water heap");
    void* alloc = st->alloc_ptr.load(std::memory_order_acquire);
    const HeapId id = heap_id(*st, alloc);
    const TlsfVtable* vt = nullptr;
    if (!seh_copy(&vt, alloc, sizeof(vt)) || !vt) return KB_I("build debug: waterballast: unreadable vtable");
    if (g_ballast.heap.alloc && !(g_ballast.heap == id)) g_ballast = {};  // a closed world's: its heap is gone
    if (mib == 0) {
        for (void* p : g_ballast.blocks) vt->free(alloc, p, 0);
        KB_I("build debug: waterballast: gave back %zu block(s), %llu KiB", g_ballast.blocks.size(),
             static_cast<unsigned long long>(g_ballast.bytes >> 10));
        g_ballast = {};
        return;
    }
    g_ballast.heap = id;
    const uint64_t block = std::max<uint64_t>(block_kib, 4) << 10;
    uint64_t got = 0;
    bool refused = false;
    while (got < (mib << 20)) {
        void* p = vt->alloc(alloc, static_cast<size_t>(block), 16, kFlagAllowNull, 0);
        if (!p) {
            refused = true;
            break;
        }
        g_ballast.blocks.push_back(p);
        g_ballast.bytes += block;
        got += block;
    }
    KB_I("build debug: waterballast: took %llu KiB more in %llu KiB blocks (%s), holding %llu KiB",
         static_cast<unsigned long long>(got >> 10), static_cast<unsigned long long>(block >> 10),
         refused ? "the heap answered null" : "all granted", static_cast<unsigned long long>(g_ballast.bytes >> 10));
}

// Real water: the game's Add (kiln.queries water_add) on an n x n grid around (x, z).
void debug_fill(double x, double y, double z, uint32_t units, double radius, int n, double step) {
    const auto* q = static_cast<const KilnQueriesApi*>(g_api->service(kstr(KILN_QUERIES_SERVICE), KILN_QUERIES_VERSION));
    if (!q || q->header.size < offsetof(KilnQueriesApi, water_add) + sizeof(q->water_add) || !q->water_add)
        return KB_I("build debug: waterfill: kiln.queries water_add unavailable");
    n = std::clamp(n, 1, 200);
    uint32_t by_status[8]{};
    uint32_t refused = 0;
    uint64_t added = 0;
    for (int i = 0; i < n; ++i) {
        for (int j = 0; j < n; ++j) {
            KilnQueryWaterWriteRequest req{};
            req.size = sizeof req;
            req.at = KilnVec3{x + (i - n / 2) * step, y, z + (j - n / 2) * step};
            req.radius = radius;
            req.units = units;
            KilnQueryWaterWriteResult res{};
            res.size = sizeof res;
            if (q->water_add(g_owner, &req, &res) != KILN_OK) {
                ++refused;
                continue;
            }
            ++by_status[std::min<uint32_t>(res.status, 7)];
            added += res.units;
        }
    }
    KB_I("build debug: waterfill %d x %d at (%.1f, %.1f, %.1f) step %.1f: done %u, outside %u, notLoaded %u, noMemory %u, "
         "notReady %u, fault %u, refused %u, units added %llu",
         n, n, x, y, z, step, by_status[0], by_status[1], by_status[2], by_status[3], by_status[4], by_status[6],
         refused, static_cast<unsigned long long>(added));
}

}  // namespace

// ---- the shared vtable's Water slots (store_growth.h) ----
void* water_store_alloc(InstanceSlot& st, void* self, size_t size, size_t align, uint8_t flags, uint8_t tag) noexcept {
    WaterOps ops{};
    const bool display = is_display(st);
    const bool vcap = !display && vanilla_cap_active();
    ops.vanilla_cap = vcap && (g_cfg.max_bytes == 0 || g_cfg.max_bytes > st.primary_size);
    // With the switch off (or no player without Kiln in the world) this is the same g_cfg as before the switch existed.
    const Config cfg = display ? g_dcfg : vcap ? effective_world_config(g_wcfg, st.primary_size, true) : g_cfg;
    const WaterAllocOutcome r = water_alloc_impl(st, self, size, align, flags, tag, off(), cfg, ops);
    if (r.engine.expanded) {
        const AllocatorStatsSnapshot stats = snapshot_stats(self, off(), &store_growth_yield);
        KB_I("%s: grew (%s, %u pool(s) added, +%llu MiB, capacity %llu MiB, used %llu MiB, osAvail %llu MiB)",
             prefix_of(st), display ? display_label() : host_label(), st.extra_pool_count.load(std::memory_order_relaxed),
             static_cast<unsigned long long>(r.engine.added_bytes >> 20),
             static_cast<unsigned long long>(stats.total_capacity_bytes >> 20),
             static_cast<unsigned long long>(stats.used_bytes >> 20),
             static_cast<unsigned long long>(r.engine.os_avail_phys >> 20));
    }
    if (r.game_answered && r.ptr) {
        // In neither the heap nor a Kiln pool: the game's Fallback heap served it.
        auto* word = reinterpret_cast<uint32_t*>(static_cast<uint8_t*>(self) + off().tlsf_spinlock);
        acquire_tlsf_spinlock(word, &store_growth_yield);
        const bool fallback = route_free(reinterpret_cast<uintptr_t>(r.ptr), st.primary_base, st.primary_size,
                                         st.extra_pools_head) == FreeRoute::Game;
        release_tlsf_spinlock(word);
        if (fallback && !notes_of(st).fallback_warned.exchange(true, std::memory_order_acq_rel)) {
            if (display)
                KB_W("water display: the game's Fallback heap holds water display memory now (request %zu B); when that "
                     "fills too, the game stops with its out-of-memory error",
                     size);
            else
                KB_W("water store: the game's Fallback heap holds water memory now (request %zu B)", size);
        }
    }
    return r.ptr;
}

void water_store_free(InstanceSlot& st, void* self, void* ptr, uint8_t tag) noexcept {
    WaterOps ops{};
    (void)water_free_impl(st, self, ptr, tag, off(), ops);
}

uint32_t water_store_closing(size_t index) noexcept {
    if (index >= g_notes.size()) return 0;
    SlotNotes& notes = g_notes[index];
    notes.sim.store(nullptr, std::memory_order_release);
    notes.load_logged.store(false, std::memory_order_relaxed);
    notes.fallback_warned.store(false, std::memory_order_relaxed);
    notes.last_game_ratio.store(0.f, std::memory_order_relaxed);
    notes.last_kiln_ratio.store(0.f, std::memory_order_relaxed);
    return notes.game_answers.exchange(0u, std::memory_order_acq_rel);
}

void water_store_closed(const DestroyOutcome& out, uint32_t game_answers) noexcept {
    if (out.side == StoreSide::Client) {
        // A player's display heap closes once a world (leaving, or a disconnect). Its peak is the one figure that tells
        // a report whether the display ever came near full, so it is said even when Kiln never grew it.
        KB_I("water display: closed, held %llu MiB of %llu MiB at most, released %zu pool(s) (%llu MiB)%s",
             static_cast<unsigned long long>(out.peak_used_bytes >> 20),
             static_cast<unsigned long long>((out.primary_bytes + out.released_bytes) >> 20), out.released_pools,
             static_cast<unsigned long long>(out.released_bytes >> 20),
             game_answers ? "; the game answered some calls itself (Kiln could not grow)" : "");
        return;
    }
    g_vanilla_count.store(0, std::memory_order_relaxed);
    g_vanilla_in_world.store(false, std::memory_order_release);
    KB_I("water store: world closed, released %zu pool(s) (%llu MiB)%s", out.released_pools,
         static_cast<unsigned long long>(out.released_bytes >> 20),
         game_answers ? "; the game answered some calls itself (Kiln could not grow)" : "");
}

bool water_store_debug(const std::string& cmd, std::istringstream& in) {
    if (cmd == "waterstore") {
        debug_store();
    } else if (cmd == "waterwatch") {
        uint64_t seconds = 60;
        in >> seconds;
        g_watch = {};
        g_watch.until = GetTickCount64() + std::clamp<uint64_t>(seconds, 1, 7200) * 1000;
    } else if (cmd == "waterballast") {
        uint64_t mib = 0, kib = 1024;
        in >> mib >> kib;
        debug_ballast(mib, kib ? kib : 1024);
    } else if (cmd == "waterfill") {
        double x = 0, y = 0, z = 0, radius = 2, step = 4;
        uint32_t units = 256;
        int n = 1;
        in >> x >> y >> z >> units >> radius >> n >> step;
        debug_fill(x, y, z, units, radius, n, step);
    } else {
        return false;
    }
    return true;
}

namespace {

// The world's water heap (a dedicated server's, or the client's that hosts the world).
void world_install(const RawWaterConfig& raw) {
    if (!raw.enabled) {
        KB_I("water store: growth off by kiln/config/build.json (waterStoreDynamic)");
        return;
    }
    if (!g_api || !g_api->feature || !g_api->feature(kstr("build.water_store_dynamic"))) {
        KB_W("water store: growth off (sigdb feature build.water_store_dynamic unavailable)");
        return;
    }
    if (!resolve_water_offsets()) {
        KB_W("water store: growth off (sigdb water offsets missing)");
        return;
    }
    // The registry's TlsfAllocator offsets and destroy hooks (shared with the Solid and Fog stores' growth).
    const char* why = nullptr;
    if (!store_growth_install(&why)) {
        KB_W("water store: growth off (%s)", why ? why : "grown heaps unavailable");
        return;
    }
    g_wcfg = normalize_water_config(true, raw.max_mib, static_cast<uint64_t>(g_woff.heap_size), raw.cap_for_vanilla);
    // kiln.net names a peer's player and its in-world state only from the game's player records (net.players): without
    // them no peer ever counts as a player without Kiln, so the switch could never act. Said once; set before any hook.
    if (g_wcfg.cap_for_vanilla && !(g_api->feature && g_api->feature(kstr("net.players")))) {
        KB_W("water store: waterStoreCapForVanilla is on, but Kiln cannot read this game build's player list (net.players), "
             "so it cannot tell who plays without Kiln: the water heap grows as usual");
        g_wcfg.cap_for_vanilla = false;
    }
    g_cfg = engine_config(g_wcfg);
    if (!gf::build::waterHeapCreate::is_resolved() || !gf::build::waterUsedBudget::is_resolved()) {
        KB_W("water store: growth off (a gate function is unresolved)");
        return;
    }
    auto sub_create = gf::build::waterHeapCreate::after(
        g_owner,
        [](gf::build::waterHeapCreate::AfterEvent& ev) {
            try {
                on_water_heap_create_after(ev);
            } catch (...) {
            }
        },
        0, 0, "build/WaterHeapCreate");
    if (!sub_create) {
        KB_W("water store: growth off (could not hook build/WaterHeapCreate)");
        return;
    }
    auto sub_budget = gf::build::waterUsedBudget::after(
        g_owner,
        [](gf::build::waterUsedBudget::AfterEvent& ev) {
            try {
                on_water_used_budget_after(ev);
            } catch (...) {
            }
        },
        0, 0, "build/WaterUsedBudget");
    if (!sub_budget) {
        KB_W("water store: growth off (could not hook build/WaterUsedBudget)");
        return;
    }
    (void)sub_create.detach();
    (void)sub_budget.detach();
    if (g_api->subscribe_tick) (void)g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &on_tick, nullptr, &g_tick);
    if (g_wcfg.cap_for_vanilla && g_tick == 0)
        KB_W("water store: waterStoreCapForVanilla is on, but Kiln could not get a tick to watch who is in the world: the "
             "water heap grows as usual");
    g_active.store(true, std::memory_order_release);
    const char* vanilla_note =
        g_wcfg.cap_for_vanilla ? "; waterStoreCapForVanilla: held at the game's own size while a player without Kiln is in the world"
                               : "";
    if (g_cfg.max_bytes == 0)
        KB_I("water store: growth on (uncapped; OS headroom guard active%s)", vanilla_note);
    else
        KB_I("water store: growth on (cap %llu MiB%s)", static_cast<unsigned long long>(g_cfg.max_bytes >> 20), vanilla_note);
}

// A player's water display heap: the game client only (joined, or hosting: the host's own game has one too). The same
// switch as the world's heap; "waterStoreMaxMiB" does not apply (display_engine_config).
void display_install(const RawWaterConfig& raw) {
    if (!g_api || !g_api->side || g_api->side() == KILN_SIDE_SERVER) return;  // a dedicated server shows no water
    if (!raw.enabled) {
        g_display_growth.store(DisplayGrowth::OffByConfig, std::memory_order_release);
        KB_I("water display: growth off by kiln/config/build.json (waterStoreDynamic)");
        return;
    }
    int64_t size = 0;
    if (!g_api->feature || !g_api->feature(kstr("build.water_display_dynamic")) || !g_api->constant ||
        g_api->constant(kstr("build/water.display_size"), &size) != KILN_OK || size <= 0 ||
        !gf::build::waterDisplayCreate::is_resolved()) {
        g_display_growth.store(DisplayGrowth::Unmapped, std::memory_order_release);
        KB_W("water display: growth off on this game build (sigdb feature build.water_display_dynamic unavailable); this "
             "game keeps its own fixed water display memory");
        return;
    }
    const char* why = nullptr;
    if (!store_growth_install(&why)) {
        g_display_growth.store(DisplayGrowth::Unavailable, std::memory_order_release);
        KB_W("water display: growth off (%s)", why ? why : "grown heaps unavailable");
        return;
    }
    g_display_size = static_cast<uint64_t>(size);
    WaterConfig w{};
    w.enabled = true;
    g_dcfg = display_engine_config(w);
    auto sub = gf::build::waterDisplayCreate::after(
        g_owner,
        [](gf::build::waterDisplayCreate::AfterEvent& ev) {
            try {
                on_water_display_create_after(ev);
            } catch (...) {
            }
        },
        0, 0, "build/WaterDisplayCreate");
    if (!sub) {
        g_display_growth.store(DisplayGrowth::Unavailable, std::memory_order_release);
        KB_W("water display: growth off (could not hook build/WaterDisplayCreate)");
        return;
    }
    (void)sub.detach();
    g_display_growth.store(DisplayGrowth::On, std::memory_order_release);
    g_display_active.store(true, std::memory_order_release);
    KB_I("water display: growth on (stock %llu MiB; uncapped; OS headroom guard active)",
         static_cast<unsigned long long>(g_display_size >> 20));
}

}  // namespace

void water_store_dynamic_install() {
    // A player's game: one plain kiln.log line where Kiln's growth could not help its water display memory.
    client_watch_install();
    RawWaterConfig raw{};
    try {
        raw = load_config();
    } catch (...) {
    }
    try {
        world_install(raw);
    } catch (...) {
        KB_W("water store: growth off (unexpected exception during install)");
    }
    try {
        display_install(raw);
    } catch (...) {
        g_display_growth.store(DisplayGrowth::Unavailable, std::memory_order_release);
        KB_W("water display: growth off (unexpected exception during install)");
    }
}

}  // namespace kb
