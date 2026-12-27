// SPDX-License-Identifier: MIT
// gate: binder definitions (mirrors TemplateResource.farCulling and omitTransformReplication updates into live world TemplateInfo records)
// Layer 1 template replication-flag sync:
//   RegisterTemplateInfo copies TemplateResource+0x0a (farCulling) -> TemplateInfo+0xa5 and
//   TemplateResource+0x0b (omitTransformReplication) -> TemplateInfo+0xa7 once when a template is registered.
//   Later store writes (Kiln clone definition fields, CreatureBlock tweaks, data-pack rules, runtime gamedata
//   edits, reverts on unload/reload) mutate TemplateResource in place without refreshing TemplateInfo.
//   This module mirrors only actual changed flag bytes into each live world's TemplateInfo table, skipping
//   untouched templates and no-op writes so untouched templates keep exact game bytes.
#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

// Avoid <windows.h>: minwindef.h defines `near` to empty, colliding with local
// variables in gamedata_packs.cpp. <excpt.h> provides EXCEPTION_EXECUTE_HANDLER
// without macro pollution.
#if defined(_WIN32) && (defined(_MSC_VER) || defined(__clang__))
#include <excpt.h>
#endif

struct KilnApi;
using KilnOwner = uint64_t;

namespace kc::gd::template_flags {

using Guid = std::array<uint8_t, 16>;

constexpr uint8_t kFlagFarCulling = 1u << 0;
constexpr uint8_t kFlagOmitTransform = 1u << 1;

struct Change {
    Guid guid{};
    uint8_t mask = 0;           // kFlagFarCulling | kFlagOmitTransform
    uint8_t far_culling = 0;    // 0 or 1 when (mask & kFlagFarCulling)
    uint8_t omit_transform = 0; // 0 or 1 when (mask & kFlagOmitTransform)
};

struct Layout {
    int64_t world_storage = -1;
    int64_t tmpl_array = -1;
    int64_t tarr_count = -1;
    int64_t tarr_cap = -1;
    int64_t tinfo_size = -1;
    int64_t tinfo_always_relevant = -1;
    int64_t tinfo_far_culling = -1;
    int64_t tinfo_omit_transform = -1;
    int64_t tmplres_far_culling = -1;
    int64_t tmplres_omit_transform = -1;
    // Cross-check from kiln.types keen::ecs::TemplateResource (-1 when kiln.types was not checked).
    int64_t reflected_far_culling = -1;
    int64_t reflected_omit_transform = -1;

    bool valid() const noexcept {
        if (world_storage < 0 || tmpl_array < 0 || tarr_count < 0 || tarr_cap < 0) return false;
        if (tinfo_size < 32 || tinfo_size > 4096) return false;
        if (tinfo_always_relevant < 16 || tinfo_always_relevant >= tinfo_size) return false;
        if (tinfo_far_culling < 16 || tinfo_far_culling >= tinfo_size) return false;
        if (tinfo_omit_transform < 16 || tinfo_omit_transform >= tinfo_size) return false;
        if (tinfo_always_relevant == tinfo_far_culling || tinfo_always_relevant == tinfo_omit_transform ||
            tinfo_far_culling == tinfo_omit_transform)
            return false;
        if (tmplres_far_culling < 0 || tmplres_omit_transform < 0 || tmplres_far_culling == tmplres_omit_transform)
            return false;
        if (reflected_far_culling >= 0 && reflected_far_culling != tmplres_far_culling) return false;
        if (reflected_omit_transform >= 0 && reflected_omit_transform != tmplres_omit_transform) return false;
        return true;
    }
};

using LogFn = void (*)(const char* msg, size_t len, void* user) noexcept;

struct MemoryOps {
    bool (*read)(uintptr_t addr, void* dst, size_t n, void* user) noexcept = nullptr;
    bool (*write)(uintptr_t addr, const void* src, size_t n, void* user) noexcept = nullptr;
    void* user = nullptr;
};

struct GuidHash {
    size_t operator()(const Guid& g) const noexcept {
        uint64_t a = 0, b = 0;
        std::memcpy(&a, g.data(), 8);
        std::memcpy(&b, g.data() + 8, 8);
        return static_cast<size_t>(a ^ (b * 0x9E3779B97F4A7C15ull));
    }
};

namespace detail {
#if defined(_WIN32) && (defined(_MSC_VER) || defined(__clang__))
__declspec(noinline) inline bool seh_read(uintptr_t addr, void* dst, size_t n) noexcept {
    __try {
        if (n == 1) {
            *static_cast<uint8_t*>(dst) = *reinterpret_cast<const volatile uint8_t*>(addr);
        } else {
            std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
__declspec(noinline) inline bool seh_write(uintptr_t addr, const void* src, size_t n) noexcept {
    __try {
        if (n == 1) {
            *reinterpret_cast<volatile uint8_t*>(addr) = *static_cast<const uint8_t*>(src);
        } else {
            std::memcpy(reinterpret_cast<void*>(addr), src, n);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
#endif
}  // namespace detail

inline bool default_read(uintptr_t addr, void* dst, size_t n, void*) noexcept {
    if (!addr || !dst || !n) return false;
#if defined(_WIN32) && (defined(_MSC_VER) || defined(__clang__))
    return detail::seh_read(addr, dst, n);
#else
    if (n == 1) {
        *static_cast<uint8_t*>(dst) =
            std::atomic_ref<uint8_t>(*reinterpret_cast<uint8_t*>(addr)).load(std::memory_order_acquire);
    } else {
        std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
    }
    return true;
#endif
}

inline bool default_write(uintptr_t addr, const void* src, size_t n, void*) noexcept {
    if (!addr || !src || !n) return false;
#if defined(_WIN32) && (defined(_MSC_VER) || defined(__clang__))
    return detail::seh_write(addr, src, n);
#else
    if (n == 1) {
        std::atomic_ref<uint8_t>(*reinterpret_cast<uint8_t*>(addr))
            .store(*static_cast<const uint8_t*>(src), std::memory_order_release);
    } else {
        std::memcpy(reinterpret_cast<void*>(addr), src, n);
    }
    return true;
#endif
}

class Manager {
public:
    static constexpr uint64_t kMaxTemplates = 1048576;

    void configure(const Layout& lay, LogFn log = nullptr, void* log_user = nullptr,
                   MemoryOps mem = {&default_read, &default_write, nullptr}) noexcept {
        drop_client();
        std::lock_guard lock(mu_);
        log_ = log;
        log_user_ = log_user;
        mem_ = mem.read && mem.write ? mem : MemoryOps{&default_read, &default_write, nullptr};
        faulted_.store(false, std::memory_order_release);
        fault_logged_ = false;
        caches_.clear();
        if (!lay.valid()) {
            lay_ = Layout{};
            ready_.store(false, std::memory_order_release);
            why_ = "TemplateInfo replication-flag layout verification failed";
            emit_once(why_);
            return;
        }
        lay_ = lay;
        why_.clear();
        ready_.store(true, std::memory_order_release);
    }

    void set_unavailable(const char* why, LogFn log = nullptr, void* log_user = nullptr) noexcept {
        drop_client();
        std::lock_guard lock(mu_);
        log_ = log;
        log_user_ = log_user;
        lay_ = Layout{};
        ready_.store(false, std::memory_order_release);
        why_ = why && *why ? why : "unavailable";
        caches_.clear();
    }

    bool ready() const noexcept {
        return ready_.load(std::memory_order_acquire) && !faulted_.load(std::memory_order_acquire);
    }

    bool faulted() const noexcept { return faulted_.load(std::memory_order_acquire); }

    std::string reason() const {
        std::lock_guard lock(mu_);
        return why_;
    }

    bool resource_flag_offsets(int64_t* far_off, int64_t* omit_off) const noexcept {
        if (!ready()) return false;
        std::lock_guard lock(mu_);
        if (!ready()) return false;
        if (far_off) *far_off = lay_.tmplres_far_culling;
        if (omit_off) *omit_off = lay_.tmplres_omit_transform;
        return true;
    }

    // Mirrors `changes` into `world`'s TemplateInfo array. Returns how many individual flag bytes actually changed.
    // Never touches templates not in `changes`, and skips writing bytes that already hold the target value.
    size_t sync_world(uintptr_t world, const Change* changes, size_t count) noexcept {
        if (!world || !changes || !count || !ready()) return 0;
        std::lock_guard lock(mu_);
        if (!ready()) return 0;
        uintptr_t storage = 0, data = 0;
        uint64_t tcount = 0, tcap = 0;
        if (!read_world_table_locked(world, &storage, &data, &tcount, &tcap)) return 0;

        WorldCache& cache = caches_[world];
        if (!refresh_cache_locked(cache, storage, data, tcount)) return 0;

        size_t written = 0;
        for (size_t i = 0; i < count; ++i) {
            const Change& ch = changes[i];
            if (!(ch.mask & (kFlagFarCulling | kFlagOmitTransform))) continue;
            uintptr_t info = lookup_verified_locked(cache, ch.guid);
            if (!info) continue;
            if (ch.mask & kFlagFarCulling) {
                const uint8_t want = ch.far_culling ? 1u : 0u;
                const uintptr_t at = info + static_cast<uintptr_t>(lay_.tinfo_far_culling);
                uint8_t cur = 0;
                if (!mem_.read(at, &cur, 1, mem_.user)) {
                    note_fault_locked("reading TemplateInfo.farCulling faulted");
                    return written;
                }
                if (cur != want) {
                    if (!mem_.write(at, &want, 1, mem_.user)) {
                        note_fault_locked("writing TemplateInfo.farCulling faulted");
                        return written;
                    }
                    ++written;
                }
            }
            if (ch.mask & kFlagOmitTransform) {
                const uint8_t want = ch.omit_transform ? 1u : 0u;
                const uintptr_t at = info + static_cast<uintptr_t>(lay_.tinfo_omit_transform);
                uint8_t cur = 0;
                if (!mem_.read(at, &cur, 1, mem_.user)) {
                    note_fault_locked("reading TemplateInfo.omitTransformReplication faulted");
                    return written;
                }
                if (cur != want) {
                    if (!mem_.write(at, &want, 1, mem_.user)) {
                        note_fault_locked("writing TemplateInfo.omitTransformReplication faulted");
                        return written;
                    }
                    ++written;
                }
            }
        }
        return written;
    }

    // Coalesces flag changes to apply on a hosted client world on its own Pre tick.
    void queue_client(const Change* changes, size_t count) {
        if (!changes || !count || !ready()) return;
        std::lock_guard lock(client_mu_);
        for (size_t i = 0; i < count; ++i) {
            const Change& ch = changes[i];
            const uint8_t m = ch.mask & (kFlagFarCulling | kFlagOmitTransform);
            if (!m) continue;
            Change& dst = pending_client_[ch.guid];
            dst.guid = ch.guid;
            dst.mask |= m;
            if (m & kFlagFarCulling) dst.far_culling = ch.far_culling ? 1u : 0u;
            if (m & kFlagOmitTransform) dst.omit_transform = ch.omit_transform ? 1u : 0u;
        }
        if (!pending_client_.empty()) has_pending_client_.store(true, std::memory_order_release);
    }

    bool has_pending_client() const noexcept {
        return has_pending_client_.load(std::memory_order_acquire) && ready();
    }

    size_t flush_client(uintptr_t client_world) {
        if (!client_world || !ready()) return 0;
        // Wait until the client world's TemplateInfo array is populated before draining queued changes;
        // otherwise an early flush before templates register would silently discard pending mirrors.
        {
            std::lock_guard lock(mu_);
            uintptr_t storage = 0, data = 0;
            uint64_t tcount = 0, tcap = 0;
            if (!ready() || !read_world_table_locked(client_world, &storage, &data, &tcount, &tcap)) return 0;
        }
        std::vector<Change> batch;
        {
            std::lock_guard lock(client_mu_);
            if (pending_client_.empty()) {
                has_pending_client_.store(false, std::memory_order_release);
                return 0;
            }
            batch.reserve(pending_client_.size());
            for (const auto& [g, ch] : pending_client_) batch.push_back(ch);
            pending_client_.clear();
            has_pending_client_.store(false, std::memory_order_release);
        }
        return sync_world(client_world, batch.data(), batch.size());
    }

    void forget_world(uintptr_t world) {
        if (!world) return;
        std::lock_guard lock(mu_);
        caches_.erase(world);
    }

    void reset_worlds() {
        drop_client();
        std::lock_guard lock(mu_);
        caches_.clear();
    }

    void reset_for_test() {
        reset_worlds();
        std::lock_guard lock(mu_);
        lay_ = Layout{};
        ready_.store(false, std::memory_order_release);
        faulted_.store(false, std::memory_order_release);
        fault_logged_ = false;
        why_.clear();
        log_ = nullptr;
        log_user_ = nullptr;
        mem_ = {&default_read, &default_write, nullptr};
    }

private:
    struct WorldCache {
        uintptr_t storage = 0;
        uintptr_t data = 0;
        uint64_t count = 0;
        std::unordered_map<Guid, uintptr_t, GuidHash> by_guid;
    };

    void drop_client() noexcept {
        std::lock_guard lock(client_mu_);  // guards pending_client_; never held together with mu_
        pending_client_.clear();
        has_pending_client_.store(false, std::memory_order_release);
    }

    template <typename T>
    bool read_val(uintptr_t addr, T* out) const noexcept {
        return mem_.read(addr, out, sizeof(T), mem_.user);
    }

    bool read_world_table_locked(uintptr_t world, uintptr_t* storage, uintptr_t* data, uint64_t* tcount,
                                 uint64_t* tcap) const noexcept {
        if (!read_val(world + static_cast<uintptr_t>(lay_.world_storage), storage) || !*storage) return false;
        const uintptr_t arr = *storage + static_cast<uintptr_t>(lay_.tmpl_array);
        if (!read_val(arr, data) || !read_val(arr + static_cast<uintptr_t>(lay_.tarr_count), tcount) ||
            !read_val(arr + static_cast<uintptr_t>(lay_.tarr_cap), tcap)) {
            return false;
        }
        return *data && *tcount && *tcount <= *tcap && *tcap <= kMaxTemplates;
    }

    bool refresh_cache_locked(WorldCache& c, uintptr_t storage, uintptr_t data, uint64_t count) {
        const bool rebuild = (c.storage != storage || c.data != data || count < c.count);
        if (rebuild) {
            c.storage = storage;
            c.data = data;
            c.count = 0;
            c.by_guid.clear();
            c.by_guid.reserve(static_cast<size_t>(count));
        }
        const uint64_t stride = static_cast<uint64_t>(lay_.tinfo_size);
        for (uint64_t i = c.count; i < count; ++i) {
            const uintptr_t info = data + static_cast<uintptr_t>(i * stride);
            Guid g{};
            if (!mem_.read(info, g.data(), g.size(), mem_.user)) {
                c.count = i;
                return false;
            }
            c.by_guid[g] = info;
        }
        c.count = count;
        return true;
    }

    uintptr_t lookup_verified_locked(WorldCache& c, const Guid& guid) {
        const auto it = c.by_guid.find(guid);
        if (it == c.by_guid.end()) return 0;
        Guid live{};
        if (mem_.read(it->second, live.data(), live.size(), mem_.user) && live == guid) return it->second;
        // Table moved or mutated unexpectedly; force one rebuild and re-verify.
        const uintptr_t data = c.data;
        const uint64_t count = c.count;
        const uintptr_t storage = c.storage;
        c.count = 0;
        c.data = 0;
        if (!refresh_cache_locked(c, storage, data, count)) return 0;
        const auto it2 = c.by_guid.find(guid);
        if (it2 == c.by_guid.end()) return 0;
        return mem_.read(it2->second, live.data(), live.size(), mem_.user) && live == guid ? it2->second : 0;
    }

    void emit_once(const std::string& msg) noexcept {
        if (!fault_logged_ && log_ && !msg.empty()) {
            fault_logged_ = true;
            log_(msg.data(), msg.size(), log_user_);
        }
    }

    void note_fault_locked(const char* why) noexcept {
        faulted_.store(true, std::memory_order_release);
        why_ = why;
        emit_once(why_);
    }

    mutable std::mutex mu_;
    std::mutex client_mu_;
    Layout lay_{};
    LogFn log_ = nullptr;
    void* log_user_ = nullptr;
    MemoryOps mem_{&default_read, &default_write, nullptr};
    std::atomic<bool> ready_{false};
    std::atomic<bool> faulted_{false};
    bool fault_logged_ = false;
    std::string why_;
    std::unordered_map<uintptr_t, WorldCache> caches_;
    std::unordered_map<Guid, Change, GuidHash> pending_client_;
    std::atomic<bool> has_pending_client_{false};
};

inline Manager& global() noexcept {
    static auto* m = new Manager;
    return *m;
}

struct ArmBridge {
    using Fn = bool (*)(const KilnApi*, KilnOwner) noexcept;
    std::atomic<Fn> arm_fn{nullptr};
};

inline ArmBridge& arm_bridge() noexcept {
    static auto* b = new ArmBridge;
    return *b;
}

inline bool arm(const KilnApi* api, KilnOwner owner) noexcept {
    const auto fn = arm_bridge().arm_fn.load(std::memory_order_acquire);
    return fn ? fn(api, owner) : false;
}

inline bool active() noexcept { return global().ready(); }

inline size_t sync_world(uintptr_t world, const Change* changes, size_t count) noexcept {
    return global().sync_world(world, changes, count);
}

inline void queue_client(const Change* changes, size_t count) { global().queue_client(changes, count); }

inline bool has_pending_client() noexcept { return global().has_pending_client(); }

inline size_t flush_client(uintptr_t client_world) { return global().flush_client(client_world); }

inline void forget_world(uintptr_t world) { global().forget_world(world); }

inline void reset_worlds() { global().reset_worlds(); }

// Mirrors live resource_rules / Overrides edits on keen::ecs::TemplateResource that touch farCulling or
// omitTransformReplication into `world` (and queues for a hosted client world when `queue_for_client` is true).
// Reads the effective byte from `home + offset` via `read_mem`, so store layers and reverts are both respected.
inline size_t sync_resource_spans(const uint8_t guid[16], uintptr_t home, size_t home_size,
                                  const std::map<uint32_t, uint32_t>& spans, uintptr_t world, bool queue_for_client,
                                  bool (*read_mem)(uintptr_t, void*, size_t)) noexcept {
    if (!guid || !home || !world || !read_mem || spans.empty() || !active()) return 0;
    int64_t far_off = -1, omit_off = -1;
    if (!global().resource_flag_offsets(&far_off, &omit_off)) return 0;
    auto touches = [&](int64_t off) -> bool {
        if (off < 0 || static_cast<size_t>(off) >= home_size) return false;
        const uint64_t u = static_cast<uint64_t>(off);
        for (const auto& [at, sz] : spans) {
            if (u >= at && u < static_cast<uint64_t>(at) + sz) return true;
        }
        return false;
    };
    Change ch{};
    std::memcpy(ch.guid.data(), guid, 16);
    if (touches(far_off)) {
        uint8_t v = 0;
        if (read_mem(home + static_cast<uintptr_t>(far_off), &v, 1)) {
            ch.mask |= kFlagFarCulling;
            ch.far_culling = v ? 1u : 0u;
        }
    }
    if (touches(omit_off)) {
        uint8_t v = 0;
        if (read_mem(home + static_cast<uintptr_t>(omit_off), &v, 1)) {
            ch.mask |= kFlagOmitTransform;
            ch.omit_transform = v ? 1u : 0u;
        }
    }
    if (!ch.mask) return 0;
    const size_t n = sync_world(world, &ch, 1);
    if (queue_for_client) queue_client(&ch, 1);
    return n;
}

}  // namespace kc::gd::template_flags
