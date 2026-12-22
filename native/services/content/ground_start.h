// SPDX-License-Identifier: MIT
// gate: binder definitions (repoints a startsOnGround template clone's DynamicFlying runtime default entry to a static NotFlying block in RegisterTemplateInfo, DESIGN.md 4.5)
#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <limits>
#include <mutex>
#include <unordered_set>

#ifdef _WIN32
#include <windows.h>
#endif

struct KilnApi;
using KilnOwner = uint64_t;

namespace kc::gd::ground_start {

// kiln-game-value: kiln.types keen::ecs::DynamicFlying (32-byte runtime component verified against kiln.types)
inline constexpr size_t kBlockSize = 32;
// kiln-game-value: sigdb gamedata/tmplinfo.dyn_span_shift (log2 of 16-byte ComponentSpanEntry)
inline constexpr int64_t kExpectedSpanShift = 4;
// kiln-game-value: sigdb gamedata/tmplinfo.dyn_span_shift (1 << 4 = 16-byte ComponentSpanEntry)
inline constexpr size_t kEntrySize = 16;
// kiln-game-value: sigdb @gamedata/RegisterTemplateInfo.dynamic_default (u16 typeIndex at +0, data pointer at +8)
inline constexpr size_t kEntryDataOffset = 8;
inline constexpr uint64_t kMaxSpanEntries = 4096;
inline constexpr uint64_t kMaxMapCap = 1ull << 20;
inline constexpr int64_t kMaxDynSpansOffset = 0x1000;

struct Layout {
    int64_t dyn_spans = -1;            // gamedata/tmplinfo.dyn_spans: TemplateInfo -> dynamic SpanSlice {data, count}
    int64_t dyn_span_shift = -1;       // gamedata/tmplinfo.dyn_span_shift: log2(sizeof(ComponentSpanEntry))
    int64_t reg_components = -1;       // world/registry.components: storage -> dynamic HashMap<u32, u16>
    int64_t reg_templates = -1;        // world/registry.templates: storage -> template HashMap<u32, u16> (optional)
    int64_t hm_bits = -1;              // content/hmap.bits
    int64_t hm_cap = -1;               // content/hmap.capacity
    int64_t hm_keys = -1;              // content/hmap.keys
    int64_t hm_values = -1;            // content/hmap.values
    int64_t hm_count = -1;             // content/hmap.count
    uint32_t dynamic_flying_hash = 0;  // kiln.types keen::ecs::DynamicFlying hash
    uint32_t flying_hash = 0;          // kiln.types keen::ecs::Flying hash (optional cross-check)
    uint32_t dynamic_flying_size = 0;  // kiln.types keen::ecs::DynamicFlying size (must be kBlockSize)
    uint32_t state_offset = 0;         // kiln.types keen::ecs::DynamicFlying.state offset
    uint32_t state_size = 0;           // kiln.types keen::ecs::DynamicFlying.state size (must be 1)
    uint8_t state_none = 0;            // kiln.types keen::ecs::FlyingState::None
    uint8_t state_not_flying = 0;      // kiln.types keen::ecs::FlyingState::NotFlying

    bool valid() const noexcept {
        constexpr int64_t kWord = static_cast<int64_t>(sizeof(uint64_t));
        if (dyn_spans <= 0 || dyn_spans > kMaxDynSpansOffset || (dyn_spans % kWord) != 0) return false;
        if (dyn_span_shift != kExpectedSpanShift) return false;
        if (reg_components < 0 || (reg_components % kWord) != 0) return false;
        if (reg_templates >= 0 && (reg_templates % kWord) != 0) return false;
        if (hm_bits < 0 || hm_cap < 0 || hm_keys < 0 || hm_values < 0 || hm_count < 0) return false;
        if (dynamic_flying_hash == 0 || dynamic_flying_size != kBlockSize) return false;
        if (state_size != 1 || state_offset >= kBlockSize) return false;
        if (state_not_flying == state_none) return false;
        return true;
    }
};

struct MemoryOps {
    bool (*read)(uintptr_t addr, void* dst, size_t n, void* user) noexcept = nullptr;
    bool (*write)(uintptr_t addr, const void* src, size_t n, void* user) noexcept = nullptr;
    void* user = nullptr;
};

using LogFn = void (*)(const char* msg, size_t len, void* user) noexcept;

enum class Outcome {
    Skipped,
    Applied,
    AlreadyApplied,
    Refused,
};

#if defined(_MSC_VER) || (defined(__clang__) && defined(_WIN32))
#define KC_GS_NOINLINE __declspec(noinline)
#else
#define KC_GS_NOINLINE
#endif

namespace detail {

KC_GS_NOINLINE inline bool seh_read_impl(uintptr_t addr, void* dst, size_t n) {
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

KC_GS_NOINLINE inline bool seh_write_u64_impl(uintptr_t addr, const void* src, size_t n) {
    if (!addr || !src || n != sizeof(uint64_t) || (addr % alignof(uint64_t)) != 0) return false;
#ifdef _WIN32
    uint64_t word = 0;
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

inline bool default_read(uintptr_t addr, void* dst, size_t n, void*) noexcept { return seh_read_impl(addr, dst, n); }
inline bool default_write(uintptr_t addr, const void* src, size_t n, void*) noexcept {
    return seh_write_u64_impl(addr, src, n);
}

using GuidKey = std::array<uint8_t, 16>;

struct GuidHash {
    size_t operator()(const GuidKey& g) const noexcept {
        uint64_t a = 0, b = 0;
        std::memcpy(&a, g.data(), 8);
        std::memcpy(&b, g.data() + 8, 8);
        return std::hash<uint64_t>{}(a ^ (b * 0x9E3779B97F4A7C15ull));
    }
};

}  // namespace detail

inline MemoryOps default_memory_ops() noexcept { return {&detail::default_read, &detail::default_write, nullptr}; }

// Manages the process-wide static 32-byte DynamicFlying NotFlying block and the set of template GUIDs
// whose definitions requested startsOnGround: true.
//
// Detour-path guarantees (wants_guid_ptr, apply):
//   - No heap allocation, no exceptions, no lock the game or gamedata_clones could already hold.
//   - Templates without the key pay one atomic load (when no clone uses startsOnGround) or one leaf-locked hash lookup.
//   - Before the single 8-byte pointer write: verifies layout, component index, exactly one matching DynamicFlying entry,
//     32 readable bytes with state == None; otherwise leaves everything untouched and logs at most once per process.
class Controller {
   public:
    Controller() = default;
    ~Controller() = default;
    Controller(const Controller&) = delete;
    Controller& operator=(const Controller&) = delete;

    void configure(const Layout& layout, LogFn log = nullptr, void* log_user = nullptr,
                   MemoryOps mem = default_memory_ops()) noexcept {
        std::lock_guard lock(cfg_mu_);
        log_ = log;
        log_user_ = log_user;
        mem_ = (mem.read && mem.write) ? mem : default_memory_ops();
        custom_mem_.store(mem_.read != &detail::default_read, std::memory_order_release);
        layout_ = layout;
        if (layout_.valid()) {
            unavail_reason_ = nullptr;
            configured_.store(true, std::memory_order_release);
        } else {
            unavail_reason_ = "DynamicFlying or template dynamic-span layout failed validation";
            configured_.store(false, std::memory_order_release);
        }
    }

    void set_unavailable(const char* why, LogFn log = nullptr, void* log_user = nullptr) noexcept {
        std::lock_guard lock(cfg_mu_);
        if (log) {
            log_ = log;
            log_user_ = log_user;
        }
        unavail_reason_ = why;
        configured_.store(false, std::memory_order_release);
    }

    bool ready() const noexcept { return configured_.load(std::memory_order_acquire); }

    bool mark(const uint8_t guid[16], bool wanted) noexcept {
        if (!guid) return false;
        detail::GuidKey key{};
        std::memcpy(key.data(), guid, 16);
        try {
            std::lock_guard lock(guid_mu_);
            if (wanted)
                guids_.insert(key);
            else
                guids_.erase(key);
            guid_count_.store(guids_.size(), std::memory_order_release);
            return true;
        } catch (...) {
            return false;
        }
    }

    bool wants_guid(const uint8_t guid[16]) const noexcept {
        if (!guid || guid_count_.load(std::memory_order_acquire) == 0) return false;
        detail::GuidKey key{};
        std::memcpy(key.data(), guid, 16);
        std::lock_guard lock(guid_mu_);
        return guids_.find(key) != guids_.end();
    }

    bool wants_guid_ptr(uintptr_t guid_ptr) const noexcept {
        if (!guid_ptr || guid_count_.load(std::memory_order_acquire) == 0) return false;
        detail::GuidKey key{};
        bool read_ok = false;
        if (!custom_mem_.load(std::memory_order_acquire)) {
            read_ok = detail::default_read(guid_ptr, key.data(), key.size(), nullptr);
        } else {
            MemoryOps mem{};
            {
                std::lock_guard lock(cfg_mu_);
                mem = mem_;
            }
            read_ok = mem.read(guid_ptr, key.data(), key.size(), mem.user);
        }
        if (!read_ok) return false;
        std::lock_guard lock(guid_mu_);
        return guids_.find(key) != guids_.end();
    }

    Outcome apply(uintptr_t holder, uintptr_t template_info) noexcept {
        Layout l{};
        MemoryOps mem{};
        const char* unavail = nullptr;
        {
            std::lock_guard lock(cfg_mu_);
            if (!configured_.load(std::memory_order_relaxed) || !layout_.valid()) {
                unavail = unavail_reason_ ? unavail_reason_ : "template dynamic-span layout is unavailable";
            } else {
                l = layout_;
                mem = mem_;
            }
        }
        if (unavail) {
            warn_once(unavail);
            return Outcome::Refused;
        }
        if (!holder || !template_info) {
            warn_once("RegisterTemplateInfo returned no TemplateInfo or null storage holder");
            return Outcome::Refused;
        }

        uintptr_t storage = 0;
        if (!mem.read(holder, &storage, sizeof storage, mem.user) || !storage) {
            warn_once("world template storage pointer is unreadable");
            return Outcome::Refused;
        }

        uint16_t target_idx = 0;
        const char* idx_err = nullptr;
        if (!resolve_type_index(l, mem, storage, &target_idx, &idx_err)) {
            warn_once(idx_err);
            return Outcome::Refused;
        }

        struct SpanSlice {
            uintptr_t data = 0;
            uint64_t count = 0;
        };
        // kiln-game-value: sigdb @gamedata/RegisterTemplateInfo.dynamic_spans (16-byte {data, count} slice written by movups)
        static_assert(sizeof(SpanSlice) == 16);

        const uint64_t span_off = static_cast<uint64_t>(l.dyn_spans);
        if (template_info > UINTPTR_MAX - span_off || template_info + span_off > UINTPTR_MAX - sizeof(SpanSlice)) {
            warn_once("TemplateInfo dynamic span address overflow");
            return Outcome::Refused;
        }
        SpanSlice span{};
        if (!mem.read(template_info + static_cast<uintptr_t>(span_off), &span, sizeof span, mem.user)) {
            warn_once("TemplateInfo dynamic span header is unreadable");
            return Outcome::Refused;
        }
        if (!span.data || span.count == 0 || span.count > kMaxSpanEntries ||
            span.data > UINTPTR_MAX - span.count * kEntrySize) {
            warn_once("TemplateInfo dynamic span is empty or out of bounds");
            return Outcome::Refused;
        }

        struct SpanEntry {
            uint16_t type_index = 0;
            uint16_t pad[3] = {};
            uintptr_t data_ptr = 0;
        };
        static_assert(sizeof(SpanEntry) == kEntrySize);
        static_assert(offsetof(SpanEntry, data_ptr) == kEntryDataOffset);

        uint64_t matches = 0;
        uint64_t match_index = 0;
        uintptr_t match_data_ptr = 0;
        for (uint64_t i = 0; i < span.count; ++i) {
            SpanEntry entry{};
            if (!mem.read(span.data + static_cast<uintptr_t>(i * kEntrySize), &entry, sizeof entry, mem.user)) {
                warn_once("TemplateInfo dynamic span entry is unreadable");
                return Outcome::Refused;
            }
            if (entry.type_index == target_idx) {
                ++matches;
                match_index = i;
                match_data_ptr = entry.data_ptr;
            }
        }
        if (matches == 0) {
            warn_once("template has no DynamicFlying entry");
            return Outcome::Refused;
        }
        if (matches > 1) {
            warn_once("template has multiple DynamicFlying entries");
            return Outcome::Refused;
        }

        const uintptr_t our_block = reinterpret_cast<uintptr_t>(block_);
        if (block_ready_.load(std::memory_order_acquire) && match_data_ptr == our_block) {
            return Outcome::AlreadyApplied;
        }

        if (!match_data_ptr || match_data_ptr > UINTPTR_MAX - kBlockSize) {
            warn_once("DynamicFlying default pointer is null or out of bounds");
            return Outcome::Refused;
        }
        uint8_t current[kBlockSize]{};
        if (!mem.read(match_data_ptr, current, sizeof current, mem.user)) {
            warn_once("DynamicFlying default value is unreadable");
            return Outcome::Refused;
        }
        if (current[l.state_offset] != l.state_none) {
            warn_once("DynamicFlying default state is not None");
            return Outcome::Refused;
        }

        uint8_t want[kBlockSize]{};
        std::memcpy(want, current, kBlockSize);
        want[l.state_offset] = l.state_not_flying;

        if (!block_ready_.load(std::memory_order_acquire)) {
            std::lock_guard lock(block_mu_);
            if (!block_ready_.load(std::memory_order_relaxed)) {
                std::memcpy(block_, want, kBlockSize);
                block_ready_.store(true, std::memory_order_release);
            }
        }
        if (std::memcmp(block_, want, kBlockSize) != 0) {
            warn_once("DynamicFlying default bytes differ from process default");
            return Outcome::Refused;
        }

        const uintptr_t ptr_slot = span.data + static_cast<uintptr_t>(match_index * kEntrySize + kEntryDataOffset);
        if (!mem.write(ptr_slot, &our_block, sizeof our_block, mem.user)) {
            warn_once("could not write DynamicFlying entry pointer");
            return Outcome::Refused;
        }
        return Outcome::Applied;
    }

    const uint8_t* block() const noexcept { return block_ready_.load(std::memory_order_acquire) ? block_ : nullptr; }

    // Host tests only: clears configuration, GUIDs and one-shot warning state. Never used in production.
    void reset_for_test() noexcept {
        {
            std::lock_guard lock(cfg_mu_);
            configured_.store(false, std::memory_order_release);
            layout_ = Layout{};
            unavail_reason_ = nullptr;
            log_ = nullptr;
            log_user_ = nullptr;
            mem_ = default_memory_ops();
            custom_mem_.store(false, std::memory_order_release);
        }
        {
            std::lock_guard lock(guid_mu_);
            guids_.clear();
            guid_count_.store(0, std::memory_order_release);
        }
        {
            std::lock_guard lock(block_mu_);
            block_ready_.store(false, std::memory_order_release);
            std::memset(block_, 0, sizeof block_);
        }
        warned_.clear(std::memory_order_release);
    }

   private:
    template <typename T>
    static bool read_at(const MemoryOps& mem, uintptr_t base, uint64_t off, T& out) noexcept {
        if (!base || off > UINTPTR_MAX - base || base + off > UINTPTR_MAX - sizeof(T)) return false;
        return mem.read(base + static_cast<uintptr_t>(off), &out, sizeof out, mem.user);
    }

    static bool lookup_component_index(const Layout& l, const MemoryOps& mem, uintptr_t map, uint32_t hash,
                                       uint16_t* out_idx, bool* map_error) noexcept {
        *map_error = false;
        uint32_t count = 0;
        uint64_t cap = 0;
        uintptr_t bits = 0, keys = 0, values = 0;
        if (!map || !read_at(mem, map, static_cast<uint64_t>(l.hm_count), count) ||
            !read_at(mem, map, static_cast<uint64_t>(l.hm_cap), cap)) {
            *map_error = true;
            return false;
        }
        if (count == 0) return false;
        if (cap == 0 || (cap & (cap - 1)) != 0 || cap > kMaxMapCap || count > cap) {
            *map_error = true;
            return false;
        }
        if (!read_at(mem, map, static_cast<uint64_t>(l.hm_bits), bits) || !bits ||
            !read_at(mem, map, static_cast<uint64_t>(l.hm_keys), keys) || !keys ||
            !read_at(mem, map, static_cast<uint64_t>(l.hm_values), values) || !values) {
            *map_error = true;
            return false;
        }
        const uint64_t word_count = (cap + 63) / 64;
        if (bits > UINTPTR_MAX - word_count * sizeof(uint64_t) || keys > UINTPTR_MAX - cap * sizeof(uint32_t) ||
            values > UINTPTR_MAX - cap * sizeof(uint16_t)) {
            *map_error = true;
            return false;
        }
        uint64_t slot = static_cast<uint64_t>(hash) & (cap - 1);
        for (uint64_t probe = 0; probe < cap; ++probe) {
            uint64_t word = 0;
            if (!read_at(mem, bits, (slot >> 6) * sizeof(uint64_t), word)) {
                *map_error = true;
                return false;
            }
            if (((word >> (slot & 63)) & 1ull) == 0) return false;
            uint32_t key = 0;
            if (!read_at(mem, keys, slot * sizeof(uint32_t), key)) {
                *map_error = true;
                return false;
            }
            if (key == hash) {
                uint16_t idx = 0;
                if (!read_at(mem, values, slot * sizeof(uint16_t), idx)) {
                    *map_error = true;
                    return false;
                }
                *out_idx = idx;
                return true;
            }
            slot = (slot + 1) & (cap - 1);
        }
        return false;
    }

    static bool resolve_type_index(const Layout& l, const MemoryOps& mem, uintptr_t storage, uint16_t* out_idx,
                                   const char** err_why) noexcept {
        if (storage > UINTPTR_MAX - static_cast<uint64_t>(l.reg_components)) {
            *err_why = "world dynamic component map address overflow";
            return false;
        }
        bool dyn_err = false;
        uint16_t dyn_idx = 0;
        const bool have_dyn = lookup_component_index(
            l, mem, storage + static_cast<uintptr_t>(l.reg_components), l.dynamic_flying_hash, &dyn_idx, &dyn_err);
        if (dyn_err) {
            *err_why = "world dynamic component map is unreadable";
            return false;
        }
        if (l.reg_templates >= 0 && l.flying_hash != 0) {
            if (storage > UINTPTR_MAX - static_cast<uint64_t>(l.reg_templates)) {
                *err_why = "world template component map address overflow";
                return false;
            }
            bool tpl_err = false;
            uint16_t tpl_idx = 0;
            const bool have_tpl = lookup_component_index(
                l, mem, storage + static_cast<uintptr_t>(l.reg_templates), l.flying_hash, &tpl_idx, &tpl_err);
            if (tpl_err) {
                *err_why = "world template component map is unreadable";
                return false;
            }
            if (have_dyn && have_tpl) {
                if (dyn_idx != tpl_idx) {
                    *err_why = "Flying and DynamicFlying disagree on component index";
                    return false;
                }
                *out_idx = dyn_idx;
                return true;
            }
            if (have_dyn) {
                *out_idx = dyn_idx;
                return true;
            }
            if (have_tpl) {
                *out_idx = tpl_idx;
                return true;
            }
        } else if (have_dyn) {
            *out_idx = dyn_idx;
            return true;
        }
        *err_why = "DynamicFlying is not registered in this world";
        return false;
    }

    void warn_once(const char* detail) noexcept {
        if (warned_.test_and_set(std::memory_order_relaxed)) return;
        LogFn fn = nullptr;
        void* user = nullptr;
        {
            std::lock_guard lock(cfg_mu_);
            fn = log_;
            user = log_user_;
        }
        if (!fn) return;
        char buf[256];
        const int n = std::snprintf(
            buf, sizeof buf,
            "gamedata: startsOnGround skipped (%s): creatures that can fly may start in the air",
            detail && *detail ? detail : "unexpected layout");
        if (n > 0) {
            const size_t len = static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1;
            fn(buf, len, user);
        }
    }

    mutable std::mutex cfg_mu_;
    std::atomic<bool> configured_{false};
    Layout layout_{};
    const char* unavail_reason_ = nullptr;
    LogFn log_ = nullptr;
    void* log_user_ = nullptr;
    MemoryOps mem_ = default_memory_ops();
    std::atomic<bool> custom_mem_{false};

    mutable std::mutex guid_mu_;
    std::unordered_set<detail::GuidKey, detail::GuidHash> guids_;
    std::atomic<size_t> guid_count_{0};

    std::mutex block_mu_;
    std::atomic<bool> block_ready_{false};
    alignas(16) uint8_t block_[kBlockSize]{};

    std::atomic_flag warned_{};
};

// Process-wide singleton Controller: intentionally leaked so the 32-byte block lives as long as the
// process, is owned by no mod, and is never freed.
inline Controller& global() noexcept {
    static auto* c = new Controller;
    return *c;
}

inline bool mark(const uint8_t guid[16], bool wanted) noexcept { return global().mark(guid, wanted); }
inline bool wants_guid_ptr(uintptr_t guid_ptr) noexcept { return global().wants_guid_ptr(guid_ptr); }
inline bool wants_guid(const uint8_t guid[16]) noexcept { return global().wants_guid(guid); }
inline Outcome after_register(uintptr_t holder, uintptr_t template_info) noexcept {
    return global().apply(holder, template_info);
}

// Cross-TU bridge so single-TU host tests that include gamedata_span_arena.cpp without linking
// ground_start.cpp still compile and link cleanly.
struct ArmBridge {
    using ArmFn = bool (*)(const KilnApi* api, KilnOwner owner) noexcept;
    std::atomic<ArmFn> arm_fn{nullptr};
};

inline ArmBridge& arm_bridge() noexcept {
    static ArmBridge b;
    return b;
}

inline bool arm(const KilnApi* api, KilnOwner owner) noexcept {
    if (const auto fn = arm_bridge().arm_fn.load(std::memory_order_acquire)) return fn(api, owner);
    return false;
}

}  // namespace kc::gd::ground_start
