// SPDX-License-Identifier: MIT
// gate: binder definitions (pure layout verification and slab-chained overflow manager for the ECS template span arena, #272)
#pragma once

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <mutex>
#include <new>
#include <string>
#include <unordered_map>
#include <vector>

#ifdef _WIN32
#include <windows.h>
#endif

struct KilnApi;
using KilnOwner = uint64_t;

namespace kc::gd::span_arena {

// Per-build offsets and sizes of the world's inline template span arena
// (SmallDynamicArray<ComponentSpanEntry, inline_cap> inside TemplateStorage = storage + tmpl_array).
// Every field is captured from the running exe via sigdb feature gamedata.template_span_layout.
struct Layout {
    int64_t tmpl_array = 0;          // gamedata/tmpl.array: storage -> TemplateStorage
    int64_t span_arena = 0;          // gamedata/span.arena: storage -> componentSpans
    int64_t tmplres_comp_count = 0;  // gamedata/tmplres.comp_count: TemplateResource -> components.count (u32)
    int64_t sarr_count = 0;          // gamedata/sarr.count: array.count
    int64_t sarr_cap = 0;            // gamedata/sarr.cap: array.capacity
    int64_t sarr_grow = 0;           // gamedata/sarr.grow: array.changeCapacity
    int64_t sarr_alloc = 0;          // gamedata/sarr.alloc: array.allocatorAndFlags
    int64_t sarr_inline_buf = 0;     // gamedata/sarr.inline_buf: array.inlineStorage
    int64_t entry_shift = 0;         // gamedata/span.entry_shift: log2(sizeof(ComponentSpanEntry))
    int64_t inline_cap = 0;          // gamedata/span.inline_cap: inline element capacity checked by SpanArenaSetCapacity
    int64_t ts_span_arena = 0;       // gamedata/ts.span_arena: TemplateStorage -> componentSpans
    int64_t ts_span_grow = 0;        // gamedata/ts.span_grow: TemplateStorage -> componentSpans.changeCapacity
    int64_t ts_span_alloc = 0;       // gamedata/ts.span_alloc: TemplateStorage -> componentSpans.allocatorAndFlags

    size_t entry_size() const noexcept {
        return (entry_shift >= 0 && entry_shift < 16) ? (size_t{1} << static_cast<unsigned>(entry_shift)) : 0;
    }

    bool valid() const noexcept {
        constexpr int64_t kWord = static_cast<int64_t>(sizeof(uint64_t));
        constexpr int64_t kMaxStorageOff = 0x10000000;
        constexpr int64_t kMaxInlineCap = 1ll << 24;
        if (tmpl_array <= 0 || tmpl_array > kMaxStorageOff || (tmpl_array % kWord) != 0) return false;
        if (span_arena <= tmpl_array || span_arena > kMaxStorageOff || (span_arena % kWord) != 0) return false;
        if (ts_span_arena != span_arena - tmpl_array) return false;
        // {data, count, cap, grow, alloc} must be five contiguous 64-bit words followed by inlineStorage.
        if (sarr_count != kWord || sarr_cap != sarr_count + kWord || sarr_grow != sarr_cap + kWord ||
            sarr_alloc != sarr_grow + kWord || sarr_inline_buf != sarr_alloc + kWord)
            return false;
        if (ts_span_grow != ts_span_arena + sarr_grow || ts_span_alloc != ts_span_arena + sarr_alloc) return false;
        if (entry_shift < 3 || entry_shift > 6) return false;
        if (inline_cap < 16 || inline_cap > kMaxInlineCap) return false;
        if (static_cast<uint64_t>(inline_cap) > (std::numeric_limits<size_t>::max() >> static_cast<unsigned>(entry_shift)))
            return false;
        if (tmplres_comp_count < 0 || tmplres_comp_count > 256 || (tmplres_comp_count % 4) != 0) return false;
        return true;
    }
};

// Guarded memory operations (SEH-protected on Windows; injectable in host tests).
struct MemoryOps {
    bool (*read)(uintptr_t addr, void* dst, size_t n, void* user) = nullptr;
    bool (*write)(uintptr_t addr, const void* src, size_t n, void* user) = nullptr;
    void* user = nullptr;
};

// Backing slab allocator (VirtualAlloc/VirtualFree on Windows; aligned operator new/delete on host tests).
struct SlabAllocator {
    void* (*alloc)(size_t bytes, size_t align, void* user) = nullptr;
    void (*free)(void* ptr, size_t bytes, size_t align, void* user) = nullptr;
    void* user = nullptr;
};

#if defined(_MSC_VER) || (defined(__clang__) && defined(_WIN32))
#define KC_SPAN_NOINLINE __declspec(noinline)
#else
#define KC_SPAN_NOINLINE
#endif

namespace detail {
KC_SPAN_NOINLINE inline bool default_read(uintptr_t addr, void* dst, size_t n, void*) {
    if (!addr || !dst) return false;
#ifdef _WIN32
    __try {
        std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    return true;
#endif
}

KC_SPAN_NOINLINE inline bool default_write(uintptr_t addr, const void* src, size_t n, void*) {
    // Publish one aligned word at a time. A variable-length memcpy can store the tail before the pointer.
    if (!addr || !src || n != sizeof(uint64_t) || addr % alignof(uint64_t)) return false;
#ifdef _WIN32
    uint64_t word;
    std::memcpy(&word, src, sizeof word);
    __try {
        *reinterpret_cast<volatile uint64_t*>(addr) = word;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    std::memcpy(reinterpret_cast<void*>(addr), src, n);
    return true;
#endif
}

inline void* default_alloc(size_t bytes, size_t align, void*) {
    if (!bytes) return nullptr;
#ifdef _WIN32
    (void)align;
    return VirtualAlloc(nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
#else
    const size_t a = std::max<size_t>(align, alignof(std::max_align_t));
    void* p = ::operator new(bytes, std::align_val_t{a}, std::nothrow);
    if (p) std::memset(p, 0, bytes);
    return p;
#endif
}

inline void default_free(void* ptr, size_t bytes, size_t align, void*) {
    if (!ptr) return;
#ifdef _WIN32
    (void)bytes;
    (void)align;
    VirtualFree(ptr, 0, MEM_RELEASE);
#else
    (void)bytes;
    const size_t a = std::max<size_t>(align, alignof(std::max_align_t));
    ::operator delete(ptr, std::align_val_t{a});
#endif
}
}  // namespace detail

inline MemoryOps default_memory_ops() noexcept { return {&detail::default_read, &detail::default_write, nullptr}; }
inline SlabAllocator default_slab_allocator() noexcept { return {&detail::default_alloc, &detail::default_free, nullptr}; }

enum class EnsureResult {
    OkFast,      // existing inline buffer or current Kiln slab already has enough room (no mutation)
    OkSwitched,  // allocated a new Kiln-owned slab and switched arena header to it
    NoOp,        // arena already has an allocator set (managed externally; left untouched)
    Refused,     // unreadable, foreign relocation, oversized component count, OOM or failed publication
};

struct EnsureOutcome {
    EnsureResult result = EnsureResult::Refused;
    uintptr_t storage = 0;
    uint64_t prior_used = 0;
    uint64_t prior_cap = 0;
    uint64_t new_cap = 0;
    size_t slab_index = 0;
    std::string detail;
};

struct Stats {
    size_t active_worlds = 0;
    size_t live_slabs = 0;
    uint64_t total_overflows = 0;
    uint64_t total_freed_slabs = 0;
    uint64_t oom_failures = 0;
    uint64_t foreign_skips = 0;
    uint64_t invalid_skips = 0;
};

// Manages Kiln-owned overflow slabs for one or more concurrent worlds (hosted server + client, or dedicated server).
//
// Invariant: every overflow slab has capacity <= layout_.inline_cap and leaves arena->alloc == 0.
// Earlier buffers (the game's inline storage and any previous Kiln slabs) are never moved or freed while the world
// lives, so every TemplateInfo+0x78 / +0x88 span pointer handed out by RegisterTemplateInfo remains valid.
// At world teardown DestroyTemplateStorage calls SpanArenaSetCapacity(arena, 0, false), which takes the verified
// inline-reset fast path (oldCap <= inline_cap && (alloc & 1) == 0) without freeing arena->data; our post-dtor hook
// then releases every Kiln slab owned by that storage.
class Manager {
   public:
    static constexpr uint64_t kDefaultSlabCap = 65536;

    explicit Manager(const Layout& layout, uint64_t default_slab_cap = kDefaultSlabCap,
                     MemoryOps mem = default_memory_ops(), SlabAllocator alloc = default_slab_allocator())
        : layout_(layout),
          default_slab_cap_(default_slab_cap ? default_slab_cap : kDefaultSlabCap),
          mem_(mem),
          alloc_(alloc) {}

    // Never frees slabs on static destruction if a world was never torn down; callers release via release_storage().
    ~Manager() = default;
    Manager(const Manager&) = delete;
    Manager& operator=(const Manager&) = delete;

    const Layout& layout() const noexcept { return layout_; }

    // Checks headroom and, when the current buffer cannot fit the worst-case 2 * components span entries for this
    // RegisterTemplateInfo call, switches the arena header to a fresh Kiln-owned slab.
    // The common path (room available in the current buffer) is lock-free and allocates nothing.
    EnsureOutcome ensure_room(uintptr_t holder, uintptr_t data) {
        EnsureOutcome out{};
        if (!layout_.valid() || !holder || !data) {
            out.detail = "invalid layout or null argument";
            return out;
        }
        uintptr_t storage = 0;
        if (!mem_.read(holder, &storage, sizeof storage, mem_.user) || !storage) {
            out.detail = "world template storage pointer is unreadable";
            return out;
        }
        out.storage = storage;
        uint32_t comp_count = 0;
        if (!mem_.read(data + static_cast<uintptr_t>(layout_.tmplres_comp_count), &comp_count, sizeof comp_count, mem_.user)) {
            out.detail = "template resource component count is unreadable";
            return out;
        }
        if (comp_count == 0) {
            out.result = EnsureResult::OkFast;
            return out;
        }
        // RegisterTemplateInfo emits at most 1 dynamic entry + 1 template entry per element of TemplateResource.components.
        const uint64_t needed = static_cast<uint64_t>(comp_count) * 2ull;
        const uintptr_t arena = storage + static_cast<uintptr_t>(layout_.span_arena);
        ArenaHeader hdr{};
        if (!mem_.read(arena, &hdr, sizeof hdr, mem_.user)) {
            out.detail = "template span arena header is unreadable";
            return out;
        }
        out.prior_used = hdr.count;
        out.prior_cap = hdr.cap;
        if (hdr.alloc != 0 && hdr.count <= hdr.cap && (!hdr.cap || hdr.data)) {
            out.result = EnsureResult::NoOp;
            return out;
        }
        const uint64_t inline_cap = static_cast<uint64_t>(layout_.inline_cap);
        if (!hdr.data || !hdr.cap || hdr.cap > inline_cap || hdr.count > hdr.cap) {
            invalid_skips_.fetch_add(1, std::memory_order_relaxed);
            out.detail = "template span arena header is outside expected bounds";
            return out;
        }
        // Fast path: room already available, no lock and no allocation.
        if (hdr.cap - hdr.count >= needed) {
            out.result = EnsureResult::OkFast;
            return out;
        }
        // Slow path: need a fresh slab. Refuse impossible single-template sizes that would break cap <= inline_cap.
        if (needed > inline_cap) {
            invalid_skips_.fetch_add(1, std::memory_order_relaxed);
            out.detail = "template needs " + std::to_string(needed) + " span entries, exceeding slab limit " +
                         std::to_string(inline_cap);
            return out;
        }
        if (!hdr.grow) {
            foreign_skips_.fetch_add(1, std::memory_order_relaxed);
            out.detail = "template span arena has no grow callback";
            return out;
        }

        const uintptr_t inline_ptr = arena + static_cast<uintptr_t>(layout_.sarr_inline_buf);
        const uint64_t base_cap = std::min<uint64_t>(default_slab_cap_, inline_cap);
        const uint64_t slab_cap = std::min<uint64_t>(inline_cap, std::max<uint64_t>(base_cap, needed));
        const size_t entry_sz = layout_.entry_size();
        // If a later word faults, the original registration can still run with the old capacity on the new pointer.
        const uint64_t backing_cap = std::max(hdr.cap, slab_cap);
        const size_t slab_bytes = static_cast<size_t>(backing_cap) << static_cast<unsigned>(layout_.entry_shift);
        const size_t slab_align = std::max<size_t>(16, entry_sz);

        // Validate arena ownership before allocating memory.
        {
            std::lock_guard lock(mu_);
            if (!owns_current_buffer_locked(storage, inline_ptr, inline_cap, hdr)) {
                foreign_skips_.fetch_add(1, std::memory_order_relaxed);
                out.detail = "template span arena buffer is neither inline storage nor a Kiln slab";
                return out;
            }
        }

        void* slab_mem = alloc_.alloc(slab_bytes, slab_align, alloc_.user);
        if (!slab_mem) {
            oom_failures_.fetch_add(1, std::memory_order_relaxed);
            out.detail = "out of memory allocating " + std::to_string(slab_bytes) + "-byte template span slab";
            return out;
        }

        std::lock_guard lock(mu_);
        // Re-verify header under mutex before publishing the slab.
        if (!mem_.read(arena, &hdr, sizeof hdr, mem_.user)) {
            alloc_.free(slab_mem, slab_bytes, slab_align, alloc_.user);
            out.detail = "template span arena header became unreadable";
            return out;
        }
        out.prior_used = hdr.count;
        out.prior_cap = hdr.cap;
        if (hdr.alloc != 0 && hdr.count <= hdr.cap && (!hdr.cap || hdr.data)) {
            alloc_.free(slab_mem, slab_bytes, slab_align, alloc_.user);
            out.result = EnsureResult::NoOp;
            return out;
        }
        if (hdr.data && hdr.cap <= inline_cap && hdr.count <= hdr.cap && hdr.cap - hdr.count >= needed) {
            alloc_.free(slab_mem, slab_bytes, slab_align, alloc_.user);
            out.result = EnsureResult::OkFast;
            return out;
        }
        if (!hdr.data || !hdr.grow || hdr.count > hdr.cap || hdr.cap > backing_cap ||
            !owns_current_buffer_locked(storage, inline_ptr, inline_cap, hdr)) {
            alloc_.free(slab_mem, slab_bytes, slab_align, alloc_.user);
            foreign_skips_.fetch_add(1, std::memory_order_relaxed);
            out.detail = "template span arena buffer changed before slab switch";
            return out;
        }

        // Book ownership before publishing. Neither map insertion nor vector growth may throw after the game has
        // a pointer into the slab. The previous active slab stays current until the whole header is in place.
        try {
            worlds_[storage].slabs.push_back({slab_mem, slab_bytes, slab_align, slab_cap});
        } catch (const std::bad_alloc&) {
            const auto it = worlds_.find(storage);
            if (it != worlds_.end() && it->second.slabs.empty()) worlds_.erase(it);
            alloc_.free(slab_mem, slab_bytes, slab_align, alloc_.user);
            oom_failures_.fetch_add(1, std::memory_order_relaxed);
            out.detail = "out of memory tracking template span slab";
            return out;
        }
        auto it = worlds_.find(storage);
        WorldSlabs& ws = it->second;

        // Registration is serialized per storage. Switch the pointer before resetting the count so a fault
        // cannot send the next registration back to the start of a live buffer. Shrink the capacity last.
        const uintptr_t next = reinterpret_cast<uintptr_t>(slab_mem);
        const uintptr_t count_at = arena + static_cast<uintptr_t>(layout_.sarr_count);
        const uintptr_t cap_at = arena + static_cast<uintptr_t>(layout_.sarr_cap);
        auto write_word = [&](uintptr_t addr, uint64_t value) {
            return mem_.write(addr, &value, sizeof value, mem_.user);
        };
        if (!write_word(arena, next) || !write_word(count_at, 0) || !write_word(cap_at, slab_cap)) {
            // Undo in reverse order. Only restore the old pointer if its capacity and used prefix are intact.
            // A guarded write can report failure even though its word landed, so verify before continuing.
            auto restore = [&](uintptr_t addr, uint64_t value) {
                uint64_t seen = 0;
                if (mem_.read(addr, &seen, sizeof seen, mem_.user) && seen == value) return true;
                write_word(addr, value);
                return mem_.read(addr, &seen, sizeof seen, mem_.user) && seen == value;
            };
            if (restore(cap_at, hdr.cap) && restore(count_at, hdr.count) && restore(arena, hdr.data)) {
                ws.slabs.pop_back();
                if (ws.slabs.empty()) worlds_.erase(it);
                alloc_.free(slab_mem, slab_bytes, slab_align, alloc_.user);
            } else {
                // Retain uncertain ownership through teardown. If the new buffer is live, it can spill again.
                ArenaHeader seen{};
                if (mem_.read(arena, &seen, sizeof seen, mem_.user) && seen.data == next &&
                    seen.count <= seen.cap && seen.cap <= backing_cap) {
                    ws.current_slab = next;
                    ws.current_cap = seen.cap;
                }
            }
            out.detail = "failed writing template span arena header";
            return out;
        }

        ws.current_slab = next;
        ws.current_cap = slab_cap;
        ws.prior_used += hdr.count;
        ++total_overflows_;

        out.result = EnsureResult::OkSwitched;
        out.new_cap = slab_cap;
        out.slab_index = ws.slabs.size();
        return out;
    }

    // Frees all Kiln-owned overflow slabs associated with TemplateStorage `ts` (= storage + tmpl_array).
    // Must run only AFTER DestroyTemplateStorage has completed.
    size_t release_storage(uintptr_t ts) {
        if (!layout_.valid() || ts < static_cast<uintptr_t>(layout_.tmpl_array)) return 0;
        const uintptr_t storage = ts - static_cast<uintptr_t>(layout_.tmpl_array);
        std::vector<Slab> to_free;
        {
            std::lock_guard lock(mu_);
            const auto it = worlds_.find(storage);
            if (it == worlds_.end()) return 0;
            // call_original_frame reports that the continuation ran. A later hook can skip the destructor
            // or change its argument. Only its verified reset of this arena proves the spans can be retired.
            ArenaHeader after{};
            if (!mem_.read(storage + static_cast<uintptr_t>(layout_.span_arena), &after, sizeof after, mem_.user) ||
                after.data || after.count || after.cap || after.grow || after.alloc)
                return 0;
            to_free = std::move(it->second.slabs);
            worlds_.erase(it);
            total_freed_slabs_ += to_free.size();
        }
        for (const Slab& s : to_free) alloc_.free(s.ptr, s.bytes, s.align, alloc_.user);
        return to_free.size();
    }

    Stats stats() const {
        std::lock_guard lock(mu_);
        Stats s{};
        s.active_worlds = worlds_.size();
        for (const auto& [_, ws] : worlds_) s.live_slabs += ws.slabs.size();
        s.total_overflows = total_overflows_;
        s.total_freed_slabs = total_freed_slabs_;
        s.oom_failures = oom_failures_.load(std::memory_order_relaxed);
        s.foreign_skips = foreign_skips_.load(std::memory_order_relaxed);
        s.invalid_skips = invalid_skips_.load(std::memory_order_relaxed);
        return s;
    }

   private:
    struct ArenaHeader {
        uintptr_t data = 0;
        uint64_t count = 0;
        uint64_t cap = 0;
        uintptr_t grow = 0;
        uint64_t alloc = 0;
    };
    // kiln-game-value: sigdb gamedata/sarr.inline_buf (verified contiguous 5-word SmallDynamicArray header)
    static_assert(sizeof(ArenaHeader) == 5 * sizeof(uint64_t));

    struct Slab {
        void* ptr = nullptr;
        size_t bytes = 0;
        size_t align = 0;
        uint64_t cap = 0;
    };

    struct WorldSlabs {
        std::vector<Slab> slabs;
        uintptr_t current_slab = 0;
        uint64_t current_cap = 0;
        uint64_t prior_used = 0;
    };

    bool owns_current_buffer_locked(uintptr_t storage, uintptr_t inline_ptr, uint64_t inline_cap,
                                    const ArenaHeader& hdr) const {
        if (hdr.data == inline_ptr && hdr.cap == inline_cap) return true;
        const auto it = worlds_.find(storage);
        return it != worlds_.end() && hdr.data == it->second.current_slab && hdr.cap == it->second.current_cap;
    }

    Layout layout_{};
    uint64_t default_slab_cap_ = kDefaultSlabCap;
    MemoryOps mem_{};
    SlabAllocator alloc_{};
    mutable std::mutex mu_;
    std::unordered_map<uintptr_t, WorldSlabs> worlds_;
    uint64_t total_overflows_ = 0;
    uint64_t total_freed_slabs_ = 0;
    std::atomic<uint64_t> oom_failures_{0};
    std::atomic<uint64_t> foreign_skips_{0};
    std::atomic<uint64_t> invalid_skips_{0};
};

// Cross-TU runtime bridge (inline storage so single-TU host tests that include gamedata_clones.cpp
// without linking gamedata_span_arena.cpp still build cleanly).
struct RuntimeBridge {
    std::atomic<bool> active{false};
    using PrepareFn = bool (*)(uintptr_t holder, uintptr_t data, std::string* err);
    std::atomic<PrepareFn> prepare{nullptr};
};

inline RuntimeBridge& runtime_bridge() noexcept {
    static RuntimeBridge b;
    return b;
}

inline bool active() noexcept { return runtime_bridge().active.load(std::memory_order_acquire); }

// Called by gamedata_clones.cpp before calling RegisterTemplateInfo for a runtime clone.
// When overflow is active, pre-switches to an overflow slab if needed (and refuses cleanly on OOM).
// When overflow is inactive but the span arena offsets are known, refuses cleanly if the arena is full.
inline bool prepare_for_runtime_clone(uintptr_t holder, uintptr_t data, std::string* err) {
    if (const auto fn = runtime_bridge().prepare.load(std::memory_order_acquire)) return fn(holder, data, err);
    return true;
}

// Arms the RegisterTemplateInfo + DestroyTemplateStorage overflow hooks (gamedata_span_arena.cpp).
// Called once from content.cpp registry_ready(), before any world loads.
void arm(const KilnApi* api, KilnOwner owner);

}  // namespace kc::gd::span_arena
