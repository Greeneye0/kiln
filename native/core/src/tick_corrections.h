// SPDX-License-Identifier: MIT
// Pure, portable rollback correction measurement for a hosted world (kiln.internal.tickstats.host v5).
//
// In a hosted world, the game client's prediction world runs ahead of the server world on the main thread
// (16.67 ms fixed step). Before each prediction SimStep for tick T, the game's reconciliation (client 0xa2ed30)
// overwrites any entity with an arrived server state for tick T - 1 into the prediction storage. Comparing the
// local player's position at prediction Pre(T) against the predicted position recorded at prediction Post(T - 1)
// therefore yields the exact server-vs-predicted correction distance for tick T - 1, without adding new game hooks.
//
// Threading (TSan-clean):
//  - ServerStepRing: single writer (server world's thread, at the end of server_step), lock-free bounded-retry
//    seqlock reader (prediction thread, only when a correction exceeds kThresholdM). Every shared field is atomic.
//  - PredictionTracker: owned exclusively by the prediction world's thread (no locks).
//  - CorrectionAccumulator: rare writes (prediction thread, only when dist > kThresholdM), rare take-and-reset
//    reads (server thread, ~1 Hz in PredictionWatch) with a fast-path atomic pending check.
#pragma once

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string_view>

#include "tick_hold.h"

namespace kiln::tick::corrections {

inline constexpr float kThresholdM = 0.25f;       // corrections strictly above this distance are counted
inline constexpr double kWindowMs = 500.0;        // half second before the correction
inline constexpr size_t kPredRing = 64;           // > game's 32-slot prediction snapshot ring
inline constexpr size_t kServerSteps = 64;        // > 1 s at 60 Hz, > 2.5 s at 25 Hz
inline constexpr size_t kNameCap = hold::kHoldNameCap;  // 63 UTF-8 bytes + NUL
inline constexpr size_t kWordCount = hold::kHoldWordCount;
inline constexpr unsigned kSeqlockMaxRetries = hold::kSeqlockMaxRetries;
inline constexpr int64_t kMaxCoordFixed = int64_t{1} << 52;  // +/- 1,048,576 m sanity bound

static_assert((kPredRing & (kPredRing - 1)) == 0, "kPredRing must be a power of two");
static_assert((kServerSteps & (kServerSteps - 1)) == 0, "kServerSteps must be a power of two");

constexpr uint32_t fnv1a_32(const char* s) noexcept {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}

inline constexpr uint32_t kTeleportCountHash = fnv1a_32("keen::ecs::TeleportCount");

// Sanity check on 32.32 fixed-point world coordinates (keen::WorldPosition: 3 x int64_t).
inline bool coords_sane(const int64_t pos[3]) noexcept {
    for (int i = 0; i < 3; ++i)
        if (pos[i] < -kMaxCoordFixed || pos[i] > kMaxCoordFixed) return false;
    return true;
}

// Exact Euclidean distance in metres between two 32.32 fixed-point positions.
inline double distance_m(const int64_t a[3], const int64_t b[3]) noexcept {
    const double dx = std::ldexp(static_cast<double>(a[0] - b[0]), -32);
    const double dy = std::ldexp(static_cast<double>(a[1] - b[1]), -32);
    const double dz = std::ldexp(static_cast<double>(a[2] - b[2]), -32);
    return std::sqrt(dx * dx + dy * dy + dz * dz);
}

// Per-step slowest handler recorded on the server thread (e.g. from Kiln.Host's PreTiming or note_slow).
struct StepTop {
    float ms = 0.0f;
    uint32_t len = 0;
    char name[kNameCap] = {};

    void clear() noexcept {
        ms = 0.0f;
        len = 0;
        name[0] = '\0';
    }

    void note(const char* src, size_t n, float elapsed_ms) noexcept {
        if (!src || n == 0 || !(elapsed_ms > ms) || !std::isfinite(elapsed_ms)) return;
        const size_t clamped = hold::utf8_clamp(src, n, kNameCap - 1);
        if (clamped == 0) return;
        std::memcpy(name, src, clamped);
        name[clamped] = '\0';
        len = static_cast<uint32_t>(clamped);
        ms = elapsed_ms;
    }
};

// One named part of a server step chosen as its dominant contributor.
struct Dominant {
    float ms = 0.0f;
    uint32_t len = 0;
    char name[kNameCap] = {};

    void set(const char* src, size_t n, float elapsed_ms) noexcept {
        const size_t clamped = (src && n > 0) ? hold::utf8_clamp(src, n, kNameCap - 1) : 0;
        if (clamped > 0) std::memcpy(name, src, clamped);
        name[clamped] = '\0';
        len = static_cast<uint32_t>(clamped);
        ms = std::isfinite(elapsed_ms) && elapsed_ms > 0.0f ? elapsed_ms : 0.0f;
    }
};

// Picks the dominant part of one completed server step:
//   - game step (SimStep),
//   - game world jobs (WaitWorldJobs),
//   - slowest non-host native subscriber (using its pre-formatted hold_label),
//   - managed host (Pre or Post), naming the slowest managed handler when reported via StepTop (even < 50 ms).
// If a specific native/host slow part (e.g. kiln.content callbacks) reported via note_slow took at least as long as
// half of the winning bucket (or exceeded it directly), that finer name wins.
inline Dominant pick_dominant(float step_ms, float wait_ms, float native_ms, std::string_view native_label,
                              float host_ms, const StepTop& step_top, const char* host_slow_name, size_t host_slow_len,
                              float host_slow_ms) noexcept {
    Dominant out{};
    enum class Bucket { Game, Wait, Native, Host };
    Bucket winner = Bucket::Game;
    float best_bucket = step_ms;
    if (wait_ms > best_bucket) {
        best_bucket = wait_ms;
        winner = Bucket::Wait;
    }
    if (native_ms > best_bucket && !native_label.empty()) {
        best_bucket = native_ms;
        winner = Bucket::Native;
    }
    if (host_ms > best_bucket) {
        best_bucket = host_ms;
        winner = Bucket::Host;
    }

    if (winner == Bucket::Host) {
        if (step_top.len > 0 && step_top.ms > 0.0f) {
            out.set(step_top.name, step_top.len, step_top.ms);
        } else {
            constexpr std::string_view kHost = "kiln service host";
            out.set(kHost.data(), kHost.size(), host_ms);
        }
    } else if (winner == Bucket::Native) {
        out.set(native_label.data(), native_label.size(), native_ms);
    } else if (winner == Bucket::Wait) {
        constexpr std::string_view kWait = "game world jobs";
        out.set(kWait.data(), kWait.size(), wait_ms);
    } else {
        constexpr std::string_view kGame = "game step";
        out.set(kGame.data(), kGame.size(), step_ms);
    }

    // A finer-grained note_slow (e.g. a native service sub-part like kiln.content callbacks, or a >= 50 ms handler)
    // refines a winning native/host bucket when it explains most of that bucket or beats the recorded time outright.
    if (host_slow_name && host_slow_len > 0 && std::isfinite(host_slow_ms) && host_slow_ms > 0.0f) {
        if (host_slow_ms > out.ms ||
            (winner == Bucket::Native && host_slow_ms >= native_ms * 0.5f && host_slow_ms <= native_ms * 1.1f)) {
            out.set(host_slow_name, host_slow_len, host_slow_ms);
        }
    }
    return out;
}

// Snapshot returned by ServerStepRing::longest_before.
struct StepSample {
    double end_ms = 0.0;
    float total_ms = 0.0f;
    float gap_ms = 0.0f;  // largest non-paused server step interval across the queried window
    float top_ms = 0.0f;
    uint32_t name_len = 0;
    char name[kNameCap] = {};
};

// Lock-free recent server-step ring buffer. Single writer (server thread), multi-reader (prediction thread).
class ServerStepRing {
public:
    void record(double end_ms, float total_ms, float gap_ms, float top_ms, const char* name, size_t len) noexcept {
        if (!std::isfinite(end_ms) || !std::isfinite(total_ms) || total_ms < 0.0f) return;
        const float clean_gap = (std::isfinite(gap_ms) && gap_ms > 0.0f) ? gap_ms : 0.0f;
        const float clean_top = (std::isfinite(top_ms) && top_ms > 0.0f) ? top_ms : 0.0f;
        const size_t n = (name && len > 0) ? hold::utf8_clamp(name, len, kNameCap - 1) : 0;

        uint64_t end_bits = 0;
        uint32_t total_bits = 0, gap_bits = 0, top_bits = 0;
        std::memcpy(&end_bits, &end_ms, sizeof end_bits);
        std::memcpy(&total_bits, &total_ms, sizeof total_bits);
        std::memcpy(&gap_bits, &clean_gap, sizeof gap_bits);
        std::memcpy(&top_bits, &clean_top, sizeof top_bits);
        uint64_t words[kWordCount]{};
        if (n > 0) std::memcpy(words, name, n);
        const size_t nw = (n + 7u) / 8u;

        Slot& s = slots_[write_idx_++ & (kServerSteps - 1)];
        const uint64_t seq = s.seq.load(std::memory_order_relaxed);
        s.seq.store(seq + 1, std::memory_order_relaxed);
        std::atomic_thread_fence(std::memory_order_release);
        s.end_ms_bits.store(end_bits, std::memory_order_relaxed);
        s.total_ms_bits.store(total_bits, std::memory_order_relaxed);
        s.gap_ms_bits.store(gap_bits, std::memory_order_relaxed);
        s.top_ms_bits.store(top_bits, std::memory_order_relaxed);
        s.name_len.store(static_cast<uint32_t>(n), std::memory_order_relaxed);
        for (size_t i = 0; i < nw; ++i) s.name_words[i].store(words[i], std::memory_order_relaxed);
        s.seq.store(seq + 2, std::memory_order_release);
    }

    // Server thread only (e.g. new world started): marks every slot empty so an old session's steps never leak.
    void clear() noexcept {
        for (Slot& s : slots_) {
            const uint64_t seq = s.seq.load(std::memory_order_relaxed);
            if (seq == 0 && s.end_ms_bits.load(std::memory_order_relaxed) == 0) continue;
            s.seq.store(seq + 1, std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_release);
            s.end_ms_bits.store(0, std::memory_order_relaxed);
            s.total_ms_bits.store(0, std::memory_order_relaxed);
            s.gap_ms_bits.store(0, std::memory_order_relaxed);
            s.top_ms_bits.store(0, std::memory_order_relaxed);
            s.name_len.store(0, std::memory_order_relaxed);
            s.seq.store(seq + 2, std::memory_order_release);
        }
        write_idx_ = 0;
    }

    // Any thread: finds the longest server step (by total_ms) that ended in [now_ms - window_ms, now_ms + 2.0],
    // plus the largest non-paused server step gap seen in that same window.
    bool longest_before(double now_ms, double window_ms, StepSample* out) const noexcept {
        if (!out) return false;
        *out = StepSample{};
        if (!std::isfinite(now_ms) || !std::isfinite(window_ms) || window_ms <= 0.0) return false;
        const double lo = now_ms - window_ms;
        const double hi = now_ms + 2.0;  // small margin for concurrent server step ending at the same instant
        bool found = false;
        float max_gap = 0.0f;

        for (const Slot& s : slots_) {
            StepSample cand{};
            if (!read_slot(s, cand)) continue;
            if (cand.end_ms < lo || cand.end_ms > hi) continue;
            if (cand.gap_ms > max_gap) max_gap = cand.gap_ms;
            if (!found || cand.total_ms > out->total_ms) {
                *out = cand;
                found = true;
            }
        }
        if (found) out->gap_ms = max_gap;
        return found;
    }

private:
    struct alignas(64) Slot {
        std::atomic<uint64_t> seq{0};
        std::atomic<uint64_t> end_ms_bits{0};
        std::atomic<uint32_t> total_ms_bits{0};
        std::atomic<uint32_t> gap_ms_bits{0};
        std::atomic<uint32_t> top_ms_bits{0};
        std::atomic<uint32_t> name_len{0};
        std::atomic<uint64_t> name_words[kWordCount]{};
    };

    static bool read_slot(const Slot& s, StepSample& out) noexcept {
        for (unsigned attempt = 0; attempt < kSeqlockMaxRetries; ++attempt) {
            const uint64_t s1 = s.seq.load(std::memory_order_acquire);
            if (s1 == 0 || (s1 & 1u)) continue;
            const uint64_t end_bits = s.end_ms_bits.load(std::memory_order_relaxed);
            const uint32_t total_bits = s.total_ms_bits.load(std::memory_order_relaxed);
            const uint32_t gap_bits = s.gap_ms_bits.load(std::memory_order_relaxed);
            const uint32_t top_bits = s.top_ms_bits.load(std::memory_order_relaxed);
            const uint32_t len = s.name_len.load(std::memory_order_relaxed);
            if (len >= kNameCap) continue;
            uint64_t words[kWordCount]{};
            const size_t nw = (len + 7u) / 8u;
            for (size_t i = 0; i < nw; ++i) words[i] = s.name_words[i].load(std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_acquire);
            const uint64_t s2 = s.seq.load(std::memory_order_relaxed);
            if (s1 != s2) continue;

            double end_ms = 0.0;
            float total_ms = 0.0f, gap_ms = 0.0f, top_ms = 0.0f;
            std::memcpy(&end_ms, &end_bits, sizeof end_ms);
            std::memcpy(&total_ms, &total_bits, sizeof total_ms);
            std::memcpy(&gap_ms, &gap_bits, sizeof gap_ms);
            std::memcpy(&top_ms, &top_bits, sizeof top_ms);
            if (end_ms <= 0.0 || !std::isfinite(end_ms) || !std::isfinite(total_ms)) return false;

            out.end_ms = end_ms;
            out.total_ms = total_ms;
            out.gap_ms = std::isfinite(gap_ms) ? gap_ms : 0.0f;
            out.top_ms = std::isfinite(top_ms) ? top_ms : 0.0f;
            out.name_len = len;
            if (len > 0) std::memcpy(out.name, words, len);
            out.name[len] = '\0';
            return true;
        }
        return false;
    }

    Slot slots_[kServerSteps]{};
    uint32_t write_idx_ = 0;  // server thread only
};

// Accumulated correction summary drained by PredictionWatch (~1 Hz on server thread).
struct CorrectionSummary {
    uint32_t count = 0;
    float max_m = 0.0f;
    float server_step_ms = 0.0f;
    float server_gap_ms = 0.0f;
    float handler_ms = 0.0f;
    uint32_t handler_len = 0;
    char handler[kNameCap] = {};
};

class CorrectionAccumulator {
public:
    void record(float dist_m, const StepSample* step) noexcept {
        if (!std::isfinite(dist_m) || !(dist_m > kThresholdM)) return;
        std::lock_guard lock(mu_);
        ++cur_.count;
        if (dist_m > cur_.max_m) {
            cur_.max_m = dist_m;
            if (step) {
                cur_.server_step_ms = step->total_ms;
                cur_.server_gap_ms = step->gap_ms;
                cur_.handler_ms = step->top_ms;
                cur_.handler_len = step->name_len;
                if (step->name_len > 0) std::memcpy(cur_.handler, step->name, step->name_len);
                cur_.handler[step->name_len] = '\0';
            } else {
                cur_.server_step_ms = 0.0f;
                cur_.server_gap_ms = 0.0f;
                cur_.handler_ms = 0.0f;
                cur_.handler_len = 0;
                cur_.handler[0] = '\0';
            }
        }
        pending_.store(cur_.count, std::memory_order_release);
    }

    // Fast path when no correction > kThresholdM occurred: single atomic load, no lock.
    CorrectionSummary take() noexcept {
        if (pending_.load(std::memory_order_acquire) == 0) return CorrectionSummary{};
        std::lock_guard lock(mu_);
        CorrectionSummary out = cur_;
        cur_ = CorrectionSummary{};
        pending_.store(0, std::memory_order_release);
        return out;
    }

    void clear() noexcept {
        if (pending_.load(std::memory_order_acquire) == 0) return;
        std::lock_guard lock(mu_);
        cur_ = CorrectionSummary{};
        pending_.store(0, std::memory_order_release);
    }

private:
    std::atomic<uint32_t> pending_{0};
    std::mutex mu_;
    CorrectionSummary cur_{};
};

// Prediction-thread-only tracker of predicted local-player positions per tick.
// Records post-SimStep predicted position for tick T, and compares pre-SimStep position of tick T + 1
// (which 0xa2ed30 has overwritten with server state for tick T when one arrived) against ring[T].
class PredictionTracker {
public:
    void reset() noexcept {
        for (PredSlot& s : ring_) s = PredSlot{};
        last_entity_ = 0;
        last_teleports_ = 0;
        has_last_teleports_ = false;
    }

    // Cheap check before Pre reads the entity's transform: false when there is no matching prior tick to compare against.
    bool wants_pre(uint32_t entity, uint32_t clock) const noexcept {
        if (entity == 0 || entity != last_entity_) return false;
        const uint32_t prev_clock = clock - 1;
        const PredSlot& prev = ring_[prev_clock & (kPredRing - 1)];
        return prev.valid != 0 && prev.clock == prev_clock && prev.entity == entity;
    }

    // Called on the prediction thread right before SimStep(clock) when wants_pre(entity, clock) is true.
    // `read_tc(uint8_t* out)` is invoked lazily ONLY when dist > kThresholdM, so normal steps pay zero component reads.
    template <class ReadTcFn>
    void check_pre(uint32_t entity, uint32_t clock, const int64_t pos[3], ReadTcFn&& read_tc, double now_ms,
                   const ServerStepRing& srv, CorrectionAccumulator& acc) noexcept {
        if (entity == 0 || entity != last_entity_ || !coords_sane(pos)) return;
        const uint32_t prev_clock = clock - 1;
        const PredSlot& prev = ring_[prev_clock & (kPredRing - 1)];
        if (prev.valid == 0 || prev.clock != prev_clock || prev.entity != entity) return;
        // Fast path (~95%+ of steps): identical fixed-point bytes -> zero floating-point work.
        if (pos[0] == prev.pos[0] && pos[1] == prev.pos[1] && pos[2] == prev.pos[2]) return;

        const double dist = distance_m(pos, prev.pos);
        if (!std::isfinite(dist) || !(dist > static_cast<double>(kThresholdM))) return;

        uint8_t tc = 0;
        const bool has_tc = read_tc(&tc);
        if (has_tc && ((prev.valid == 2 && tc != prev.teleports) || (has_last_teleports_ && tc != last_teleports_))) {
            // Intentional teleport arrived from server: drop stale pre-teleport snapshots and do not count.
            clear_ring();
            last_teleports_ = tc;
            has_last_teleports_ = true;
            return;
        }

        StepSample step{};
        const bool has_step = srv.longest_before(now_ms, kWindowMs, &step);
        acc.record(static_cast<float>(dist), has_step ? &step : nullptr);
    }

    // True once this tracker already holds a TeleportCount baseline for `entity` (so steady-state Post skips GetComponent).
    bool has_teleports(uint32_t entity) const noexcept {
        return entity != 0 && entity == last_entity_ && has_last_teleports_;
    }

    // Called on the prediction thread right after SimStep(clock) completes.
    void record_post(uint32_t entity, uint32_t clock, const int64_t pos[3], bool has_tc, uint8_t tc) noexcept {
        if (entity == 0 || !coords_sane(pos)) return;
        if (entity != last_entity_) {
            reset();
            last_entity_ = entity;
        } else if (has_tc && has_last_teleports_ && tc != last_teleports_) {
            clear_ring();
        }
        if (has_tc) {
            last_teleports_ = tc;
            has_last_teleports_ = true;
        }
        PredSlot& slot = ring_[clock & (kPredRing - 1)];
        slot.clock = clock;
        slot.entity = entity;
        slot.pos[0] = pos[0];
        slot.pos[1] = pos[1];
        slot.pos[2] = pos[2];
        slot.teleports = has_last_teleports_ ? last_teleports_ : tc;
        slot.valid = has_last_teleports_ ? 2 : 1;
    }

private:
    struct PredSlot {
        uint32_t clock = 0;
        uint32_t entity = 0;
        int64_t pos[3] = {};
        uint8_t teleports = 0;
        uint8_t valid = 0;  // 0: empty, 1: valid without TeleportCount, 2: valid with TeleportCount
    };

    void clear_ring() noexcept {
        for (PredSlot& s : ring_) s.valid = 0;
    }

    PredSlot ring_[kPredRing]{};
    uint32_t last_entity_ = 0;
    uint8_t last_teleports_ = 0;
    bool has_last_teleports_ = false;
};

}  // namespace kiln::tick::corrections
