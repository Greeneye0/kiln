// SPDX-License-Identifier: MIT
// Pure, portable lock-free native hold stack and last-slow snapshot for tick.cpp (kiln.internal.tickstats.host v2).
// Single writer (the server world's thread), lock-free bounded-retry seqlock readers (any thread, e.g. UI thread).
// All shared seqlock fields are std::atomic so concurrent reads and writes are C++20 data-race-free and TSan-clean.
#pragma once

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>

namespace kiln::tick::hold {

inline constexpr size_t kHoldNameCap = 64;   // 63 UTF-8 bytes + terminating NUL (matches stats::kHostSlowName)
inline constexpr size_t kHoldWordCount = (kHoldNameCap + 7u) / 8u;
inline constexpr uint32_t kHoldMaxDepth = 4;
inline constexpr unsigned kSeqlockMaxRetries = 32;

static_assert(std::atomic<uint64_t>::is_always_lock_free, "seqlock requires lock-free 64-bit atomics");
static_assert(std::atomic<uint32_t>::is_always_lock_free, "seqlock requires lock-free 32-bit atomics");

// Clamps `len` bytes of UTF-8 text in `src` to at most `max_bytes`, backing up past any split continuation bytes
// when truncation occurs so callers never observe partial UTF-8 sequences.
inline size_t utf8_clamp(const char* src, size_t len, size_t max_bytes) noexcept {
    if (!src || len == 0 || max_bytes == 0) return 0;
    if (len <= max_bytes) return len;
    size_t n = max_bytes;
    while (n > 0 && (static_cast<unsigned char>(src[n]) & 0xC0u) == 0x80u) --n;
    return n;
}

// Formats a cached native tick-subscriber hold label once at subscribe time (zero per-tick heap allocations).
inline std::string format_sub_hold_label(std::string_view owner_id) {
    std::string out;
    constexpr std::string_view kSvcPrefix = "service:";
    constexpr std::string_view kPlugPrefix = "plugin:";
    if (owner_id.empty()) {
        out = "kiln service kiln";
    } else if (owner_id.starts_with(kSvcPrefix) && owner_id.size() > kSvcPrefix.size()) {
        out = "kiln service ";
        out.append(owner_id.substr(kSvcPrefix.size()));
    } else if (owner_id.starts_with(kPlugPrefix) && owner_id.size() > kPlugPrefix.size()) {
        out = "kiln plugin ";
        out.append(owner_id.substr(kPlugPrefix.size()));
    } else {
        out = "kiln service ";
        out.append(owner_id);
    }
    const size_t n = utf8_clamp(out.data(), out.size(), kHoldNameCap - 1);
    out.resize(n);
    return out;
}

// Lock-free active native hold stack for the server world's thread.
// Single writer: enter(), leave(), unwind_to(), clear(), depth() MUST only be called on the server world's thread.
// Multi-reader: current() may be called concurrently from any thread (e.g. UI thread in HostedPause.Frame).
class NativeHoldState {
public:
    uint64_t enter(const char* name, size_t len) noexcept {
        if (!name || len == 0 || depth_ >= kHoldMaxDepth) return 0;
        const size_t n = utf8_clamp(name, len, kHoldNameCap - 1);
        if (n == 0) return 0;
        uint64_t tok = next_token_++;
        if (tok == 0) tok = next_token_++;
        Slot& slot = stack_[depth_++];
        slot.token = tok;
        slot.len = static_cast<uint32_t>(n);
        std::memcpy(slot.name, name, n);
        slot.name[n] = '\0';
        publish_top();
        return tok;
    }

    void leave(uint64_t token) noexcept {
        if (token == 0 || depth_ == 0 || stack_[depth_ - 1].token != token) return;
        --depth_;
        publish_top();
    }

    uint32_t depth() const noexcept { return depth_; }

    void unwind_to(uint32_t target_depth) noexcept {
        if (target_depth >= depth_) return;
        depth_ = target_depth;
        publish_top();
    }

    void clear() noexcept { unwind_to(0); }

    // Any thread: copies the current active hold label into `out` (up to `cap` bytes, NUL-terminated when space remains).
    // Returns bytes written (excluding NUL), or 0 when no hold is active, cap == 0, or retries are exhausted.
    size_t current(char* out, size_t cap) const noexcept {
        if (!out || cap == 0) return 0;
        for (unsigned attempt = 0; attempt < kSeqlockMaxRetries; ++attempt) {
            const uint64_t s1 = seq_.load(std::memory_order_acquire);
            if (s1 & 1u) continue;
            const uint32_t len = pub_len_.load(std::memory_order_relaxed);
            if (len >= kHoldNameCap) continue;
            uint64_t words[kHoldWordCount]{};
            const size_t nw = (len + 7u) / 8u;
            for (size_t i = 0; i < nw; ++i) words[i] = pub_words_[i].load(std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_acquire);
            const uint64_t s2 = seq_.load(std::memory_order_relaxed);
            if (s1 != s2) continue;
            if (len == 0) {
                out[0] = '\0';
                return 0;
            }
            char tmp[kHoldNameCap]{};
            std::memcpy(tmp, words, len);
            const size_t n = utf8_clamp(tmp, len, cap);
            if (n > 0) std::memcpy(out, tmp, n);
            if (n < cap) out[n] = '\0';
            return n;
        }
        out[0] = '\0';
        return 0;
    }

private:
    struct Slot {
        uint64_t token = 0;
        uint32_t len = 0;
        char name[kHoldNameCap] = {};
    };

    void publish_top() noexcept {
        const uint64_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_relaxed);
        std::atomic_thread_fence(std::memory_order_release);
        if (depth_ == 0) {
            pub_len_.store(0, std::memory_order_relaxed);
        } else {
            const Slot& top = stack_[depth_ - 1];
            const size_t n = top.len;
            pub_len_.store(static_cast<uint32_t>(n), std::memory_order_relaxed);
            uint64_t words[kHoldWordCount]{};
            if (n > 0) std::memcpy(words, top.name, n);
            const size_t nw = (n + 7u) / 8u;
            for (size_t i = 0; i < nw; ++i) pub_words_[i].store(words[i], std::memory_order_relaxed);
        }
        seq_.store(s + 2, std::memory_order_release);
    }

    Slot stack_[kHoldMaxDepth]{};
    uint32_t depth_ = 0;
    uint64_t next_token_ = 1;

    alignas(64) std::atomic<uint64_t> seq_{0};
    std::atomic<uint32_t> pub_len_{0};
    std::atomic<uint64_t> pub_words_[kHoldWordCount]{};
};

// RAII hold guard for tick.cpp's server-world Pre/Post dispatch.
// Also unwinds any leaked inner holds if the wrapped callback faulted under SEH.
struct HoldGuard {
    NativeHoldState& state;
    uint32_t saved_depth;
    uint64_t token;

    HoldGuard(NativeHoldState& st, const char* name, size_t len) noexcept
        : state(st), saved_depth(st.depth()), token(st.enter(name, len)) {}
    ~HoldGuard() noexcept { state.unwind_to(saved_depth); }

    HoldGuard(const HoldGuard&) = delete;
    HoldGuard& operator=(const HoldGuard&) = delete;
};

// Lock-free snapshot of the slowest note_slow recorded on the most recently completed server step.
// Single writer (server world's thread at server_step end), multi-reader (any thread).
class LastSlowState {
public:
    void publish(const char* name, size_t len, float ms) noexcept {
        const size_t n = (name && ms > 0.0f && std::isfinite(ms)) ? utf8_clamp(name, len, kHoldNameCap - 1) : 0;
        if (n == 0) {
            if (pub_len_.load(std::memory_order_relaxed) == 0) return;  // fast path: already empty (zero stores)
            const uint64_t s = seq_.load(std::memory_order_relaxed);
            seq_.store(s + 1, std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_release);
            pub_len_.store(0, std::memory_order_relaxed);
            pub_ms_bits_.store(0, std::memory_order_relaxed);
            seq_.store(s + 2, std::memory_order_release);
            return;
        }
        uint32_t ms_bits = 0;
        std::memcpy(&ms_bits, &ms, sizeof ms_bits);
        uint64_t words[kHoldWordCount]{};
        std::memcpy(words, name, n);
        const size_t nw = (n + 7u) / 8u;
        const uint64_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_relaxed);
        std::atomic_thread_fence(std::memory_order_release);
        pub_len_.store(static_cast<uint32_t>(n), std::memory_order_relaxed);
        pub_ms_bits_.store(ms_bits, std::memory_order_relaxed);
        for (size_t i = 0; i < nw; ++i) pub_words_[i].store(words[i], std::memory_order_relaxed);
        seq_.store(s + 2, std::memory_order_release);
    }

    // Updates the published snapshot when `ms` is strictly slower than the currently published value (single writer).
    // Used when note_slow is called on the server world's thread between server_step() calls (e.g. voxel_save in
    // serverSaveTick after SimStep returns).
    void note(const char* name, size_t len, float ms) noexcept {
        if (!name || len == 0 || !(ms > 0.0f) || !std::isfinite(ms)) return;
        float cur_ms = 0.0f;
        if (pub_len_.load(std::memory_order_relaxed) != 0) {
            const uint32_t cur_bits = pub_ms_bits_.load(std::memory_order_relaxed);
            std::memcpy(&cur_ms, &cur_bits, sizeof cur_ms);
        }
        if (!(ms > cur_ms)) return;
        const size_t n = utf8_clamp(name, len, kHoldNameCap - 1);
        if (n == 0) return;
        publish(name, n, ms);
    }

    void clear() noexcept { publish(nullptr, 0, 0.0f); }

    // Reads the slowest note_slow from the most recently completed server step, and when called on the server world's
    // thread also considers `cur_*` from the current in-progress step (so a pre-Host native Pre stall is seen by
    // HostedPause.Stepped on that same step).
    size_t read_for_thread(bool on_server_thread, const char* cur_name, size_t cur_len, float cur_ms,
                           char* out, size_t cap, float* ms_out) const noexcept {
        if (ms_out) *ms_out = 0.0f;
        if (!out || cap == 0) return 0;
        out[0] = '\0';

        char best_name[kHoldNameCap]{};
        size_t best_len = 0;
        float best_ms = 0.0f;

        read_snapshot(best_name, best_len, best_ms);

        if (on_server_thread && cur_name && cur_len > 0 && std::isfinite(cur_ms) && cur_ms > best_ms) {
            const size_t n = utf8_clamp(cur_name, cur_len, kHoldNameCap - 1);
            if (n > 0) {
                std::memcpy(best_name, cur_name, n);
                best_name[n] = '\0';
                best_len = n;
                best_ms = cur_ms;
            }
        }

        if (!(best_ms > 0.0f) || !std::isfinite(best_ms) || best_len == 0) return 0;
        const size_t n = utf8_clamp(best_name, best_len, cap);
        if (n == 0) return 0;
        std::memcpy(out, best_name, n);
        if (n < cap) out[n] = '\0';
        if (ms_out) *ms_out = best_ms;
        return n;
    }

private:
    bool read_snapshot(char (&dst)[kHoldNameCap], size_t& len_out, float& ms_out) const noexcept {
        len_out = 0;
        ms_out = 0.0f;
        for (unsigned attempt = 0; attempt < kSeqlockMaxRetries; ++attempt) {
            const uint64_t s1 = seq_.load(std::memory_order_acquire);
            if (s1 & 1u) continue;
            const uint32_t len = pub_len_.load(std::memory_order_relaxed);
            const uint32_t ms_bits = pub_ms_bits_.load(std::memory_order_relaxed);
            if (len >= kHoldNameCap) continue;
            uint64_t words[kHoldWordCount]{};
            const size_t nw = (len + 7u) / 8u;
            for (size_t i = 0; i < nw; ++i) words[i] = pub_words_[i].load(std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_acquire);
            const uint64_t s2 = seq_.load(std::memory_order_relaxed);
            if (s1 != s2) continue;
            float ms = 0.0f;
            std::memcpy(&ms, &ms_bits, sizeof ms);
            if (!(ms > 0.0f) || !std::isfinite(ms) || len == 0) return false;
            std::memcpy(dst, words, len);
            dst[len] = '\0';
            len_out = len;
            ms_out = ms;
            return true;
        }
        return false;
    }

    alignas(64) std::atomic<uint64_t> seq_{0};
    std::atomic<uint32_t> pub_len_{0};
    std::atomic<uint32_t> pub_ms_bits_{0};
    std::atomic<uint64_t> pub_words_[kHoldWordCount]{};
};

}  // namespace kiln::tick::hold
