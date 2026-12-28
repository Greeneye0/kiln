// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's dynamic uncapped Solid and Fog VoxelStore multi-pool TLSF expansion)
// Implements Approach A / Variant A1 (docs/re/build.md §18):
//   - Zero upfront cost: VoxelData_* stays 64 MiB, Solid "Terraforming" starts at vanilla 38 MiB and Fog at 20 MiB.
//   - Per-instance 5-slot vtable override on the Solid VoxelStore's embedded TlsfAllocator and, since 0.2.0-dev.33.17
//     (KR-TC92, docs/re/build.md §19), the Fog VoxelStore's: clearing the Shroud writes there and a world with many large
//     Flame Altar areas fills its 20 MiB, after which the game drops the writes and Shroud stays. kiln/config/build.json
//     "fogStoreDynamic": false keeps the Fog store at its stock size. The HUD meter, the stats API and the vanilla-client
//     envelope stay Solid-only; Fog store events log as "fog store: ...".
//   - On-demand VirtualAlloc + tlsf_add_pool with adaptive OS headroom guard and optional voxelStoreMaxMiB ceiling.
//   - Leak-free VirtualFree(MEM_RELEASE) in TlsfAllocator::destroy Before-hook across unlimited world reloads.
//   - OS-headroom-relative HUD Voxels % meter via VoxelWorld::getUsedTerraformingBudget After-hook.
//   - Strict total lock order: g_reg_mu -> slot.grow_mu -> [self + tlsf.spinlock].
//   - One registry, one dispatch vtable and one pair of destroy hooks for every grown heap (store_growth.h): since
//     0.2.0-dev.33.17 the water simulation's heap is a third kind, attached and answered by water_store_dynamic.cpp.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <string>
#include <string_view>
#include <utility>

#include "game_functions/build.g.h"
#include "internal.h"
#include "nlohmann/json.hpp"
#include "store_growth.h"
#include "voxel_store_dynamic.h"

namespace kb {
namespace {
namespace gf = kiln::gate::functions;
using namespace kb::vstore_dyn;

constexpr uint64_t kHudBudgetCacheMs = 2000ULL;
constexpr uint64_t kStatsBudgetCacheMs = 1000ULL;
constexpr uint64_t kExhaustedLogIntervalMs = 10000ULL;

Offsets g_off{};
Config g_cfg{};
std::atomic<bool> g_active{false};  // the Solid/Fog growth (voxelStoreDynamic); the registry itself: g_shared
std::atomic<int> g_shared{0};       // store_growth_install: 0 not yet, 1 on, -1 off (written in plugin main only)
const char* g_shared_why = nullptr; // why it is off (plugin main only)

std::mutex g_reg_mu;
std::array<InstanceSlot, kMaxTrackedInstances> g_slots{};
std::atomic<void*> g_orig_vtable_ptr{nullptr};
TlsfVtable g_dyn_vtable{};

// Cached OS memory budget (refreshed on demand for HUD / stats, queried live on actual pool expansion).
std::mutex g_os_cache_mu;
OsMemBudget g_os_cache{};
uint64_t g_os_cache_ms = 0;

OsMemBudget query_os_budget_live() noexcept {
    MEMORYSTATUSEX ms{};
    ms.dwLength = sizeof(ms);
    if (!GlobalMemoryStatusEx(&ms)) return {};
    return compute_os_budget(ms.ullTotalPhys, ms.ullAvailPhys, ms.ullAvailPageFile);
}

OsMemBudget query_os_budget_cached(uint64_t max_age_ms) noexcept {
    const uint64_t now = GetTickCount64();
    {
        std::lock_guard<std::mutex> lock(g_os_cache_mu);
        if (g_os_cache_ms != 0 && (now - g_os_cache_ms) < max_age_ms) {
            return g_os_cache;
        }
    }
    const OsMemBudget fresh = query_os_budget_live();
    {
        std::lock_guard<std::mutex> lock(g_os_cache_mu);
        g_os_cache = fresh;
        g_os_cache_ms = now;
    }
    return fresh;
}

void update_os_cache(const OsMemBudget& fresh) noexcept {
    std::lock_guard<std::mutex> lock(g_os_cache_mu);
    g_os_cache = fresh;
    g_os_cache_ms = GetTickCount64();
}

void yield_win_thread() noexcept { SwitchToThread(); }

using WinOps = StoreOps;

// Only a pinned slot may be dereferenced outside the registry lock.
InstanceSlot* pin_slot(void* alloc, SlotPin& pin) noexcept {
    if (!alloc) return nullptr;
    for (auto& slot : g_slots) {
        if (pin.acquire(slot, alloc)) return &slot;
    }
    return nullptr;
}

bool read_store_counters(const void* store, uint32_t& chunks_out, uint32_t& pending_mips_out) noexcept {
    chunks_out = 0;
    pending_mips_out = 0;
    if (!store) return false;
    const auto* base = static_cast<const uint8_t*>(store);
    const bool ok_chunks = seh_copy(&chunks_out, base + g_off.vstore_chunk_map + g_off.hmap_count, sizeof(chunks_out));
    const bool ok_mips = seh_copy(&pending_mips_out, base + g_off.vstore_mip_set + g_off.mip_set_count, sizeof(pending_mips_out));
    return ok_chunks && ok_mips;
}

bool read_allocator_stats(void* alloc, AllocatorStatsSnapshot& out) noexcept {
    out = {};
    if (!alloc) return false;
    out = snapshot_stats(alloc, g_off, yield_win_thread);
    return true;
}

void maybe_log_vanilla_exceeded(InstanceSlot& st, uint32_t pools, uint64_t true_physical,
                                uint32_t chunks, uint32_t pending_mips) noexcept {
    if (st.kind != StoreKind::Solid || st.side.load(std::memory_order_acquire) != StoreSide::Server) return;
    if (!is_over_vanilla_envelope(pools, chunks, true_physical, pending_mips)) return;
    if (!st.logged_vanilla_exceeded.exchange(true, std::memory_order_acq_rel)) {
        KB_W("voxel store: world exceeded vanilla limit (pools=%u, physical=%llu MiB, chunks=%u, pendingMips=%u); "
             "players without Kiln 0.2.0-dev.33.10+ cannot join without losing bases or smearing textures",
             pools, static_cast<unsigned long long>(true_physical >> 20), chunks, pending_mips);
    }
}

const char* deny_reason_text(const ExpandOutcome& r) noexcept {
    if (r.virtual_alloc_failed) return "VirtualAlloc failed";
    if (r.tlsf_add_pool_failed) return "tlsf_add_pool failed";
    switch (r.deny) {
        case PoolDeny::RequestTooLarge: return "single allocation exceeds 4 GiB TLSF limit";
        case PoolDeny::CapReached: return "configured voxelStoreMaxMiB ceiling reached";
        case PoolDeny::OsHeadroomExhausted: return "OS safe memory headroom exhausted";
        case PoolDeny::FrozenOrDestroying: return "allocator frozen or destroying";
        default: return "allocation still failed after expansion";
    }
}

bool in_main_image(uintptr_t addr) noexcept {
    static const std::pair<uintptr_t, uintptr_t> range = []() -> std::pair<uintptr_t, uintptr_t> {
        HMODULE mod = GetModuleHandleW(nullptr);
        if (!mod) return {0, 0};
        const auto base = reinterpret_cast<uintptr_t>(mod);
        IMAGE_DOS_HEADER dos{};
        if (!seh_copy(&dos, reinterpret_cast<const void*>(base), sizeof(dos)) || dos.e_magic != IMAGE_DOS_SIGNATURE)
            return {0, 0};
        IMAGE_NT_HEADERS64 nt{};
        if (!seh_copy(&nt, reinterpret_cast<const void*>(base + static_cast<uintptr_t>(dos.e_lfanew)), sizeof(nt)) ||
            nt.Signature != IMAGE_NT_SIGNATURE)
            return {0, 0};
        return {base, base + static_cast<uintptr_t>(nt.OptionalHeader.SizeOfImage)};
    }();
    return range.first != 0 && addr >= range.first && addr < range.second;
}

template <typename FnPtr>
bool slot_in_main_image(FnPtr fn) noexcept {
    uintptr_t addr = 0;
    static_assert(sizeof(fn) == sizeof(addr));
    std::memcpy(&addr, &fn, sizeof(addr));
    return addr != 0 && in_main_image(addr);
}

bool verify_five_slot_vtable(const TlsfVtable& vt) noexcept {
    return slot_in_main_image(vt.dtor) &&
           slot_in_main_image(vt.alloc) &&
           slot_in_main_image(vt.free) &&
           slot_in_main_image(vt.slot3) &&
           slot_in_main_image(vt.get_flags);
}

// Identifies Server vs Client Solid VoxelStore from parentAllocator's InlineString<64> name
// ("VoxelData_Server" vs "VoxelData_Client") after verifying parent is a TlsfAllocator, with session-state fallback.
StoreSide detect_store_side(const void* alloc, void* expected_tlsf_vt) noexcept {
    void* parent = nullptr;
    if (seh_copy(&parent, static_cast<const uint8_t*>(alloc) + g_off.tlsf_parent_alloc, sizeof(parent)) && parent) {
        void* parent_vt = nullptr;
        if (seh_copy(&parent_vt, parent, sizeof(parent_vt)) && parent_vt == expected_tlsf_vt) {
            const auto* pbytes = static_cast<const uint8_t*>(parent);
            const char* name_ptr = nullptr;
            uint64_t name_len = 0;
            const int64_t ptr_off = g_off.tlsf_heap + g_off.heap_name_ptr;
            const int64_t len_off = g_off.tlsf_heap + g_off.heap_name_len;
            if (seh_copy(&name_ptr, pbytes + ptr_off, sizeof(name_ptr)) &&
                seh_copy(&name_len, pbytes + len_off, sizeof(name_len)) &&
                name_ptr && name_len > 0 && name_len <= 64) {
                char buf[65]{};
                if (seh_copy(buf, name_ptr, static_cast<size_t>(name_len))) {
                    const std::string_view sv(buf, static_cast<size_t>(name_len));
                    if (sv.find("Server") != std::string_view::npos) return StoreSide::Server;
                    if (sv.find("Client") != std::string_view::npos) return StoreSide::Client;
                }
            }
        }
    }
    KilnSessionInfo session{};
    session.size = sizeof(session);
    if (g_api && g_api->session && g_api->session(&session) == KILN_OK &&
        session.state == KILN_SESSION_DEDICATED) {
        return StoreSide::Server;
    }
    return StoreSide::Unknown;
}

// ---- Vtable[1]: dynamic multi-pool TLSF alloc ----
void* KILN_VSTORE_VCALL kiln_dyn_tlsf_alloc(void* self, size_t size, size_t align, uint8_t flags, uint8_t tag) {
    SlotPin pin;
    InstanceSlot* st = pin_slot(self, pin);
    if (!st) return nullptr;  // stale dispatch after close: self may already have been released
    if (st->kind == StoreKind::Water) return water_store_alloc(*st, self, size, align, flags, tag);
    if (st->kind == StoreKind::Bodies) return body_store_alloc(*st, self, size, align, flags, tag);

    WinOps ops{};
    const ExpandOutcome r = dynamic_alloc_impl(*st, self, size, align, flags, tag, g_off, g_cfg, ops);

    if (r.expanded && st->kind == StoreKind::Fog) {
        AllocatorStatsSnapshot stats{};
        const bool have_stats = read_allocator_stats(self, stats);
        const uint32_t pools = have_stats && stats.pool_count > 0 ? stats.pool_count : r.new_pool_count;
        const uint64_t cap = have_stats && stats.total_capacity_bytes > 0 ? stats.total_capacity_bytes : r.new_capacity_bytes;
        KB_I("fog store: grew (side=%s, pools=%u, added=%llu MiB, capacity=%llu MiB, used=%llu MiB, osAvail=%llu MiB)",
             side_label(st->side.load(std::memory_order_acquire)), pools,
             static_cast<unsigned long long>(r.added_bytes >> 20), static_cast<unsigned long long>(cap >> 20),
             static_cast<unsigned long long>(stats.used_bytes >> 20),
             static_cast<unsigned long long>(r.os_avail_phys >> 20));
    } else if (r.expanded) {
        AllocatorStatsSnapshot stats{};
        const bool have_stats = read_allocator_stats(self, stats);
        uint32_t chunks = 0, pending_mips = 0;
        (void)read_store_counters(st->store_ptr.load(std::memory_order_acquire), chunks, pending_mips);
        const uint32_t pools = have_stats && stats.pool_count > 0 ? stats.pool_count : r.new_pool_count;
        const uint64_t cap = have_stats && stats.total_capacity_bytes > 0 ? stats.total_capacity_bytes : r.new_capacity_bytes;
        const uint64_t phys = have_stats
                                  ? compute_true_physical(stats.used_bytes, stats.live_alloc_count, pools)
                                  : 0ULL;
        KB_I("voxel store: expanded (side=%s, pools=%u, added=%llu MiB, capacity=%llu MiB, physical=%llu MiB, chunks=%u, osAvail=%llu MiB)",
             side_label(st->side.load(std::memory_order_acquire)), pools,
             static_cast<unsigned long long>(r.added_bytes >> 20),
             static_cast<unsigned long long>(cap >> 20), static_cast<unsigned long long>(phys >> 20),
             chunks, static_cast<unsigned long long>(r.os_avail_phys >> 20));
        maybe_log_vanilla_exceeded(*st, pools, phys, chunks, pending_mips);
    }

    if (!r.ptr && size > 0 && r.deny != PoolDeny::FrozenOrDestroying) {
        // Rate-limited ceiling log (never spam every tick under OOM).
        bool should_log = false, first = false;
        {
            std::lock_guard<std::mutex> lock(st->grow_mu);
            const uint64_t now = GetTickCount64();
            first = st->last_exhausted_log_ms == 0;
            if (first || (now - st->last_exhausted_log_ms) >= kExhaustedLogIntervalMs) {
                st->last_exhausted_log_ms = now;
                should_log = true;
            }
        }
        if (should_log) {
            AllocatorStatsSnapshot stats{};
            (void)read_allocator_stats(self, stats);
            // A capped fog store refuses every further write of a long Shroud lift: one warning a store, then debug.
            if (st->kind == StoreKind::Fog)
                logf(first ? KILN_LOG_WARN : KILN_LOG_DEBUG,
                     "fog store: could not grow (side=%s, reason=%s, req=%zu B, pools=%u, capacity=%llu MiB, osAvail=%llu "
                     "MiB): Shroud may stay over part of a Flame Altar area",
                     side_label(st->side.load(std::memory_order_acquire)), deny_reason_text(r), size, stats.pool_count,
                     static_cast<unsigned long long>(stats.total_capacity_bytes >> 20),
                     static_cast<unsigned long long>(r.os_avail_phys >> 20));
            else
                KB_W("voxel store: expansion capped/exhausted (side=%s, reason=%s, req=%zu B, pools=%u, capacity=%llu MiB, osAvail=%llu MiB)",
                     side_label(st->side.load(std::memory_order_acquire)), deny_reason_text(r), size, stats.pool_count,
                     static_cast<unsigned long long>(stats.total_capacity_bytes >> 20),
                     static_cast<unsigned long long>(r.os_avail_phys >> 20));
        }
    }

    return r.ptr;
}

// ---- Vtable[2]: primary fast-path + multi-pool safe TLSF free ----
void KILN_VSTORE_VCALL kiln_dyn_tlsf_free(void* self, void* ptr, uint8_t tag) {
    if (!ptr) return;
    SlotPin pin;
    InstanceSlot* st = pin_slot(self, pin);
    if (!st) return;
    if (st->kind == StoreKind::Water) return water_store_free(*st, self, ptr, tag);
    if (st->kind == StoreKind::Bodies) return body_store_free(*st, self, ptr, tag);
    WinOps ops{};
    dynamic_free_impl(*st, self, ptr, tag, g_off, ops);
}

// The registry half of every grown heap's attach (store_growth_attach): verify the TlsfAllocator, take a slot, give it
// the dispatch vtable. Needs the destroy hooks in place (store_growth_install) before the first.
StoreAttach attach_store(void* alloc, void* owner, StoreKind kind, StoreSide side, uint64_t expected_primary,
                         uint64_t* primary_out) noexcept {
    const auto* abytes = static_cast<const uint8_t*>(alloc);
    void* primary_ptr = nullptr;
    uint64_t primary_size = 0;
    void* control = nullptr;
    void* orig_vt_ptr = nullptr;
    TlsfVtable vt{};

    if (!alloc || !seh_copy(&primary_ptr, abytes + g_off.tlsf_primary_ptr, sizeof(primary_ptr)) ||
        !seh_copy(&primary_size, abytes + g_off.tlsf_primary_size, sizeof(primary_size)) ||
        !seh_copy(&control, abytes + g_off.tlsf_control, sizeof(control)) ||
        !seh_copy(&orig_vt_ptr, alloc, sizeof(orig_vt_ptr)) ||
        !primary_ptr || primary_size != expected_primary || !control || !orig_vt_ptr ||
        orig_vt_ptr == static_cast<void*>(&g_dyn_vtable)) {
        return StoreAttach::BadState;
    }
    if (primary_out) *primary_out = primary_size;
    if (!seh_copy(&vt, orig_vt_ptr, sizeof(vt)) || !verify_five_slot_vtable(vt)) return StoreAttach::BadVtable;

    std::lock_guard<std::mutex> reg_lock(g_reg_mu);
    void* original = g_orig_vtable_ptr.load(std::memory_order_relaxed);
    if (original != nullptr && original != orig_vt_ptr) return StoreAttach::VtableMismatch;

    // Already tracked?
    for (auto& slot : g_slots) {
        if (slot.alloc_ptr.load(std::memory_order_relaxed) == alloc) return StoreAttach::Tracked;
    }

    InstanceSlot* free_slot = nullptr;
    for (auto& slot : g_slots) {
        if (slot.alloc_ptr.load(std::memory_order_relaxed) == nullptr) {
            free_slot = &slot;
            break;
        }
    }
    if (!free_slot) return StoreAttach::Full;

    if (original == nullptr) {
        g_dyn_vtable = vt;
        g_dyn_vtable.alloc = &kiln_dyn_tlsf_alloc;
        g_dyn_vtable.free = &kiln_dyn_tlsf_free;
        g_orig_vtable_ptr.store(orig_vt_ptr, std::memory_order_release);
    }

    {
        std::lock_guard<std::mutex> grow_lock(free_slot->grow_mu);
        free_slot->store_ptr.store(owner, std::memory_order_relaxed);
        free_slot->orig_vt = vt;
        free_slot->primary_base = reinterpret_cast<uintptr_t>(primary_ptr);
        free_slot->primary_size = primary_size;
        free_slot->side.store(side, std::memory_order_relaxed);
        free_slot->kind = kind;
        free_slot->next_step = kMinStepBytes;
        free_slot->extra_pools_head = nullptr;
        free_slot->extra_pools_len = 0;
        free_slot->extra_pool_count.store(0u, std::memory_order_relaxed);
        free_slot->extra_pool_bytes.store(0ULL, std::memory_order_relaxed);
        free_slot->logged_vanilla_exceeded.store(false, std::memory_order_relaxed);
        free_slot->last_exhausted_log_ms = 0;
    }

    free_slot->publish(alloc);

    void* dyn_vt_ptr = static_cast<void*>(&g_dyn_vtable);
    if (!seh_copy(alloc, &dyn_vt_ptr, sizeof(dyn_vt_ptr))) {
        free_slot->close_and_drain(yield_win_thread);
        free_slot->alloc_ptr.store(nullptr, std::memory_order_release);
        free_slot->store_ptr.store(nullptr, std::memory_order_release);
        return StoreAttach::WriteFailed;
    }
    return StoreAttach::Attached;
}

// ---- Hook 1: VoxelStore::create (After) ----
void on_voxel_store_create_after(gf::build::voxelStoreCreate::AfterEvent& ev) {
    // A failed later subscription must never leave a live override without a destroy hook.
    if (!g_active.load(std::memory_order_acquire) || ev.unwinding() || ev.cancelled()) return;
    void* store = ev.result();
    if (!store || !ev.params) return;

    uint64_t terra_size = 0;
    if (!seh_copy(&terra_size, static_cast<const uint8_t*>(ev.params) + g_off.vstore_params_terraforming_size,
                  sizeof(terra_size))) {
        return;
    }
    // The Solid VoxelStore (38 MiB) and the Fog VoxelStore (20 MiB, unless "fogStoreDynamic" is off); no other store.
    StoreKind kind{};
    if (!store_kind_for(terra_size, kind) || (kind == StoreKind::Fog && !g_cfg.fog)) return;
    const char* const kind_name = store_kind_label(kind);

    void* alloc = static_cast<uint8_t*>(store) + g_off.vstore_alloc;
    void* orig_vt_ptr = nullptr;
    const StoreSide side = seh_copy(&orig_vt_ptr, alloc, sizeof(orig_vt_ptr)) && orig_vt_ptr
                               ? detect_store_side(alloc, orig_vt_ptr)
                               : StoreSide::Unknown;
    uint64_t primary_size = 0;
    switch (attach_store(alloc, store, kind, side, stock_size(kind), &primary_size)) {
        case StoreAttach::Attached:
            break;
        case StoreAttach::Tracked:
            return;
        case StoreAttach::BadState:
            KB_W("voxel store: skipped dynamic override (unexpected %s VoxelStore primary state)", kind_name);
            return;
        case StoreAttach::BadVtable:
            KB_W("voxel store: skipped dynamic override (%s: 5-slot TlsfAllocator vtable verification failed)", kind_name);
            return;
        case StoreAttach::VtableMismatch:
            KB_W("voxel store: skipped dynamic override (%s: TlsfAllocator vtable pointer mismatch)", kind_name);
            return;
        case StoreAttach::Full:
            KB_W("voxel store: skipped dynamic override (%s: instance registry full)", kind_name);
            return;
        case StoreAttach::WriteFailed:
            KB_W("voxel store: failed to write dynamic TlsfAllocator vtable (%s)", kind_name);
            return;
    }
    if (kind == StoreKind::Fog) {
        // Once a process at info level (each world load makes one a side): the support report's sign the fog store grows.
        static std::atomic<bool> said{false};
        logf(said.exchange(true, std::memory_order_relaxed) ? KILN_LOG_DEBUG : KILN_LOG_INFO,
             "fog store: Kiln grows it when it fills (side=%s, stock %llu MiB)", side_label(side),
             static_cast<unsigned long long>(primary_size >> 20));
    }
}

// ---- Hook 2: TlsfAllocator::destroy (Before) ----
void on_tlsf_allocator_destroy_before(gf::build::tlsfAllocatorDestroy::BeforeEvent& ev) {
    if (!ev.self) return;
    // Fast lock-free filter so ~70 other TlsfAllocator instances pay only kMaxTrackedInstances pointer compares.
    if (std::none_of(g_slots.begin(), g_slots.end(), [&](const auto& slot) {
            return slot.alloc_ptr.load(std::memory_order_acquire) == ev.self;
        })) return;

    DestroyOutcome outcome{};
    bool had_slot = false;
    uint32_t water_game_answers = 0;
    BodyStoreNotes body_notes{};
    {
        std::lock_guard<std::mutex> reg_lock(g_reg_mu);
        for (auto& slot : g_slots) {
            if (slot.alloc_ptr.load(std::memory_order_acquire) == ev.self) {
                WinOps ops{};
                outcome = dynamic_destroy_impl(slot, ev.self, g_off, ops);
                if (outcome.kind == StoreKind::Water) water_game_answers = water_store_closing(store_growth_index(slot));
                if (outcome.kind == StoreKind::Bodies) body_notes = body_store_closing(store_growth_index(slot));
                slot.alloc_ptr.store(nullptr, std::memory_order_release);
                slot.store_ptr.store(nullptr, std::memory_order_release);
                had_slot = true;
                break;
            }
        }
    }

    if (had_slot && outcome.kind == StoreKind::Water) {
        water_store_closed(outcome, water_game_answers);
    } else if (had_slot && outcome.kind == StoreKind::Bodies) {
        body_store_closed(outcome, body_notes);
    } else if (had_slot && outcome.kind == StoreKind::Fog) {
        // Nothing to say of a fog store that never grew (each world close would log one).
        if (outcome.released_pools)
            KB_I("fog store: released %zu pool(s) (side=%s)", outcome.released_pools, side_label(outcome.side));
    } else if (had_slot) {
        KB_I("voxel store: released %zu dynamic pool(s) (side=%s)",
             outcome.released_pools, side_label(outcome.side));
    }
}

// ---- Hook 3: VoxelWorld::getUsedTerraformingBudget (After) ----
void on_voxel_used_budget_after(gf::build::voxelUsedBudget::AfterEvent& ev) {
    if (ev.unwinding() || ev.cancelled() || !ev.voxelWorld) return;

    void* store = nullptr;
    if (!seh_copy(&store, static_cast<const uint8_t*>(ev.voxelWorld) + g_off.world_store, sizeof(store)) || !store) {
        return;
    }
    void* alloc = static_cast<uint8_t*>(store) + g_off.vstore_alloc;
    SlotPin pin;
    InstanceSlot* st = pin_slot(alloc, pin);
    if (!st || st->kind != StoreKind::Solid) return;  // the HUD's Voxels meter is the Solid store's

    AllocatorStatsSnapshot stats{};
    if (!read_allocator_stats(alloc, stats)) return;

    const OsMemBudget os = query_os_budget_cached(kHudBudgetCacheMs);
    const uint64_t true_phys = compute_true_physical(stats.used_bytes, stats.live_alloc_count, stats.pool_count);
    const float ratio = compute_hud_ratio(true_phys, stats.total_capacity_bytes, os.safe_headroom, g_cfg.max_bytes);
    ev.set_result(ratio);

    if (st->side.load(std::memory_order_acquire) == StoreSide::Server &&
        !st->logged_vanilla_exceeded.load(std::memory_order_relaxed)) {
        uint32_t chunks = 0, pending_mips = 0;
        if (read_store_counters(store, chunks, pending_mips)) {
            maybe_log_vanilla_exceeded(*st, stats.pool_count, true_phys, chunks, pending_mips);
        }
    }
}

Config load_config() {
    bool enabled = true, fog = true;
    uint64_t max_mib = 0;
    char path[1024];
    size_t len = 0;
    if (g_api && g_api->path && g_api->path(KILN_PATH_CONFIG, path, sizeof(path), &len) == KILN_OK && len < sizeof(path)) {
        std::ifstream file(std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(path), len)) / "build.json");
        if (file) {
            const auto doc = nlohmann::json::parse(file, nullptr, false);
            if (doc.is_object()) {
                if (doc.contains("voxelStoreDynamic") && doc["voxelStoreDynamic"].is_boolean()) {
                    enabled = doc["voxelStoreDynamic"].get<bool>();
                }
                if (doc.contains("fogStoreDynamic") && doc["fogStoreDynamic"].is_boolean()) {
                    fog = doc["fogStoreDynamic"].get<bool>();
                }
                if (doc.contains("voxelStoreMaxMiB") && doc["voxelStoreMaxMiB"].is_number()) {
                    const double raw = doc["voxelStoreMaxMiB"].get<double>();
                    if (raw > 0.0 && raw < 1e12) {
                        max_mib = static_cast<uint64_t>(raw);
                    }
                }
            }
        }
    }
    return normalize_config(enabled, max_mib, fog);
}

bool constant(const char* name, int64_t& dst) noexcept {
    return g_api && g_api->constant && g_api->constant(kstr(name), &dst) == KILN_OK;
}

// The VoxelStore's own fields; the TlsfAllocator's are resolve_tlsf_offsets' (store_growth_install).
bool resolve_voxel_offsets(Offsets& out) noexcept {
    const auto cst = constant;
    return cst("build/world.store", out.world_store) &&
           cst("build/vstore.alloc", out.vstore_alloc) &&
           cst("build/vstore_params.terraforming_size", out.vstore_params_terraforming_size) &&
           cst("build/vstore.chunk_map", out.vstore_chunk_map) &&
           cst("content/hmap.count", out.hmap_count) &&
           cst("build/vstore.mip_set", out.vstore_mip_set) &&
           cst("build/mip_set.count", out.mip_set_count);
}

bool resolve_tlsf_offsets(Offsets& out) noexcept {
    const auto cst = constant;
    const bool ok =
        cst("build/tlsf.heap", out.tlsf_heap) &&
        cst("build/tlsf.parent_alloc", out.tlsf_parent_alloc) &&
        cst("build/tlsf.spinlock", out.tlsf_spinlock) &&
        cst("build/tlsf.primary_ptr", out.tlsf_primary_ptr) &&
        cst("build/tlsf.primary_size", out.tlsf_primary_size) &&
        cst("build/tlsf.control", out.tlsf_control) &&
        cst("build/tlsf.stats_live_count", out.tlsf_stats_live_count) &&
        cst("build/tlsf.stats_used", out.tlsf_stats_used) &&
        cst("build/tlsf.is_frozen", out.tlsf_is_frozen) &&
        cst("build/tlsf.flags", out.tlsf_flags) &&
        cst("build/heap.name_ptr", out.heap_name_ptr) &&
        cst("build/heap.name_len", out.heap_name_len) &&
        cst("build/heap.pool_count", out.heap_pool_count) &&
        cst("build/heap.peak_pools", out.heap_peak_pools) &&
        cst("build/heap.committed", out.heap_committed) &&
        cst("build/heap.peak_committed", out.heap_peak_committed) &&
        cst("build/heap.capacity", out.heap_capacity);
    return ok && out.tlsf_valid();
}

}  // namespace

bool store_growth_install(const char** why) noexcept {
    const char* reason = nullptr;
    try {
        if (g_shared.load(std::memory_order_relaxed) == 0) {
            g_shared.store(-1, std::memory_order_relaxed);
            if (!resolve_tlsf_offsets(g_off)) {
                reason = "sigdb field offsets missing or layout invariant failed";  // the voxel line's old words
            } else if (!gf::build::tlsfAllocatorDestroy::is_resolved() || !gf::build::tlsfAddPool::is_resolved() ||
                       !gf::build::tlsfFree::is_resolved()) {
                reason = "one or more gate functions unresolved";  // the voxel line's old words
            } else {
                auto sub_destroy = gf::build::tlsfAllocatorDestroy::before(
                    g_owner,
                    [](gf::build::tlsfAllocatorDestroy::BeforeEvent& ev) {
                        try {
                            on_tlsf_allocator_destroy_before(ev);
                        } catch (...) {
                        }
                    },
                    0, 0, "build/TlsfAllocatorDestroy");
                // Observe runs after destroyFixed, before the enclosing VoxelStore destructor (or the water handle's).
                auto sub_restore = gf::build::tlsfAllocatorDestroy::observe(
                    g_owner,
                    [](const gf::build::tlsfAllocatorDestroy::Event& ev) {
                        if (!ev.cancelled())
                            restore_after_destroy(ev.self, &g_dyn_vtable, g_orig_vtable_ptr.load(std::memory_order_acquire));
                    },
                    0, 0, "build/TlsfAllocatorDestroy");
                if (!sub_destroy || !sub_restore) {
                    reason = "could not hook build/TlsfAllocatorDestroy";
                } else {
                    (void)sub_destroy.detach();
                    (void)sub_restore.detach();
                    g_shared.store(1, std::memory_order_release);  // g_off's TlsfAllocator part is complete
                }
            }
            if (reason) g_shared_why = reason;
        }
    } catch (...) {
        g_shared.store(-1, std::memory_order_release);
        g_shared_why = "unexpected exception during install";
    }
    if (why) *why = g_shared_why;
    return g_shared.load(std::memory_order_acquire) == 1;
}

const Offsets& store_growth_offsets() noexcept { return g_off; }

StoreAttach store_growth_attach(void* alloc, void* owner, StoreKind kind, StoreSide side,
                                uint64_t expected_primary) noexcept {
    if (g_shared.load(std::memory_order_acquire) != 1) return StoreAttach::BadState;
    return attach_store(alloc, owner, kind, side, expected_primary, nullptr);
}

InstanceSlot* store_growth_pin(void* alloc, SlotPin& pin) noexcept { return pin_slot(alloc, pin); }
InstanceSlot& store_growth_slot(size_t index) noexcept { return g_slots[index]; }
size_t store_growth_index(const InstanceSlot& st) noexcept { return static_cast<size_t>(&st - g_slots.data()); }
OsMemBudget store_growth_os_budget(uint64_t max_age_ms) noexcept { return query_os_budget_cached(max_age_ms); }
void store_growth_yield() noexcept { yield_win_thread(); }

OsMemBudget StoreOps::query_os_budget() noexcept {
    const OsMemBudget fresh = query_os_budget_live();
    update_os_cache(fresh);
    return fresh;
}
void* StoreOps::virtual_alloc(uint64_t bytes) noexcept {
    return VirtualAlloc(nullptr, static_cast<SIZE_T>(bytes), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
}
void StoreOps::virtual_free(void* base) noexcept {
    if (base) VirtualFree(base, 0, MEM_RELEASE);
}
void* StoreOps::tlsf_add_pool(void* control, void* mem, uint64_t bytes) noexcept {
    const auto res = gf::build::tlsfAddPool::call(g_owner, control, mem, bytes);
    return res.ok() ? res.value : nullptr;
}
bool StoreOps::tlsf_free(void* control, void* ptr) noexcept { return gf::build::tlsfFree::call(g_owner, control, ptr).ok(); }

void voxel_store_dynamic_install() {
    try {
        g_cfg = load_config();
        if (!g_cfg.enabled) {
            KB_I("voxel store: dynamic expansion off by kiln/config/build.json");
            return;
        }
        if (!g_api || !g_api->feature || !g_api->feature(kstr("build.voxel_store_dynamic"))) {
            KB_W("voxel store: dynamic expansion off (sigdb feature build.voxel_store_dynamic unavailable)");
            return;
        }
        if (!resolve_voxel_offsets(g_off)) {
            KB_W("voxel store: dynamic expansion off (sigdb field offsets missing or layout invariant failed)");
            return;
        }
        // The registry's TlsfAllocator offsets and destroy hooks (shared with the water heap's growth).
        const char* why = nullptr;
        if (!store_growth_install(&why)) {
            KB_W("voxel store: dynamic expansion off (%s)", why ? why : "grown heaps unavailable");
            return;
        }
        if (!g_off.valid()) {
            KB_W("voxel store: dynamic expansion off (sigdb field offsets missing or layout invariant failed)");
            return;
        }
        if (!gf::build::voxelStoreCreate::is_resolved() ||
            !gf::build::voxelUsedBudget::is_resolved() ||
            !gf::build::allocatorGetStats::is_resolved()) {
            KB_W("voxel store: dynamic expansion off (one or more gate functions unresolved)");
            return;
        }

        auto sub_create = gf::build::voxelStoreCreate::after(
            g_owner,
            [](gf::build::voxelStoreCreate::AfterEvent& ev) {
                try {
                    on_voxel_store_create_after(ev);
                } catch (...) {
                }
            },
            0, 0, "build/VoxelStoreCreate");
        if (!sub_create) {
            KB_W("voxel store: dynamic expansion off (could not hook build/VoxelStoreCreate)");
            return;
        }

        auto sub_budget = gf::build::voxelUsedBudget::after(
            g_owner,
            [](gf::build::voxelUsedBudget::AfterEvent& ev) {
                try {
                    on_voxel_used_budget_after(ev);
                } catch (...) {
                }
            },
            0, 0, "build/VoxelUsedBudget");
        if (!sub_budget) {
            KB_W("voxel store: dynamic expansion off (could not hook build/VoxelUsedBudget)");
            return;
        }

        (void)sub_create.detach();
        (void)sub_budget.detach();
        g_active.store(true, std::memory_order_release);

        const char* const fog = g_cfg.fog ? "Solid and Fog stores" : "Solid store; Fog store off by kiln/config/build.json";
        if (g_cfg.max_bytes == 0) {
            KB_I("voxel store: dynamic expansion on (uncapped; OS headroom guard active; %s)", fog);
        } else {
            KB_I("voxel store: dynamic expansion on (cap %llu MiB per store; %s)",
                 static_cast<unsigned long long>(g_cfg.max_bytes >> 20), fog);
        }
    } catch (...) {
        KB_W("voxel store: dynamic expansion off (unexpected exception during install)");
    }
}

bool voxel_store_dynamic_grows_fog(void* alloc) noexcept {
    if (!g_active.load(std::memory_order_acquire)) return false;
    SlotPin pin;
    const InstanceSlot* st = pin_slot(alloc, pin);
    return st && st->kind == StoreKind::Fog;
}

KilnResult voxel_store_stats_snapshot(KilnBuildVoxelStoreStats* out) {
    if (!out || out->size < sizeof(KilnBuildVoxelStoreStats)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t caller_size = out->size;
    std::memset(out, 0, sizeof(*out));
    out->size = caller_size;
    out->dynamic_enabled = g_active.load(std::memory_order_acquire) ? 1u : 0u;
    out->configured_max_bytes = g_cfg.max_bytes;

    const OsMemBudget os = query_os_budget_cached(kStatsBudgetCacheMs);
    out->os_safe_headroom = os.safe_headroom;
    out->os_total_phys = os.total_phys;
    out->os_avail_phys = os.avail_phys;

    if (!out->dynamic_enabled) return KILN_OK;

    // Cross-check live server VoxelStore pointer only if a slot's side was unknown at creation and we are on the tick thread.
    void* known_server_store = nullptr;
    auto resolve_server_store = [&]() noexcept -> void* {
        if (known_server_store || !tick_thread()) return known_server_store;
        if (const uintptr_t sw = server_world(); sw != 0 && g_api && g_api->singleton && L.grid_iface >= 0 &&
            L.wrapper_world >= 0 && g_off.world_store >= 0) {
            const uintptr_t grid = g_api->singleton(sw, kstr("ecs::VoxelGrid"));
            uint64_t wrapper = 0;
            uintptr_t vworld = 0;
            if (grid && seh_copy(&wrapper, reinterpret_cast<const void*>(grid + L.grid_iface), sizeof(wrapper)) &&
                wrapper && seh_copy(&vworld, reinterpret_cast<const void*>(wrapper + L.wrapper_world), sizeof(vworld)) &&
                vworld) {
                (void)seh_copy(&known_server_store, reinterpret_cast<const void*>(vworld + g_off.world_store),
                               sizeof(known_server_store));
            }
        }
        return known_server_store;
    };

    for (auto& slot : g_slots) {
        SlotPin pin;
        void* alloc = slot.alloc_ptr.load(std::memory_order_acquire);
        if (!pin.acquire(slot, alloc)) continue;
        void* store = slot.store_ptr.load(std::memory_order_acquire);
        if (!store) continue;

        if (slot.kind != StoreKind::Solid) continue;  // the stats API reports the Solid store

        StoreSide side = slot.side.load(std::memory_order_acquire);
        if (side == StoreSide::Unknown) {
            void* srv = resolve_server_store();
            if (srv && store == srv) {
                side = StoreSide::Server;
                slot.side.store(side, std::memory_order_release);
            }
        }
        if (side != StoreSide::Server && side != StoreSide::Client) continue;

        AllocatorStatsSnapshot stats{};
        if (!read_allocator_stats(alloc, stats)) continue;

        uint32_t chunks = 0, pending_mips = 0;
        (void)read_store_counters(store, chunks, pending_mips);
        const uint64_t true_phys = compute_true_physical(stats.used_bytes, stats.live_alloc_count, stats.pool_count);

        if (side == StoreSide::Server) {
            out->server_active = 1u;
            out->server_chunks = chunks;
            out->server_pool_count = stats.pool_count;
            out->server_pending_mips = pending_mips;
            out->server_used_payload = stats.used_bytes;
            out->server_true_physical = true_phys;
            out->server_capacity_bytes = stats.total_capacity_bytes;
            maybe_log_vanilla_exceeded(slot, stats.pool_count, true_phys, chunks, pending_mips);
        } else {
            out->client_active = 1u;
            out->client_chunks = chunks;
            out->client_pool_count = stats.pool_count;
            out->client_pending_mips = pending_mips;
            out->client_used_payload = stats.used_bytes;
            out->client_true_physical = true_phys;
            out->client_capacity_bytes = stats.total_capacity_bytes;
        }
    }
    return KILN_OK;
}

}  // namespace kb
