// SPDX-License-Identifier: MIT
// kiln.build: Shroud-removal jobs the fog VoxelWorld's 16-slot job queue drops (docs/re/build.md §19).
//
// The hosted server step's base-zone Shroud lift sync queues one "remove these fog voxel ids in this box" job per
// BuildZoneSystem zone on the fog VoxelWorld (build/FogJobPush). The queue is a SmallVector with 16 inline slots and no
// allocator, so with more than 16 Flame Altar zones (MFA, XHL, maxAltars) the 17th job onwards is dropped before
// VoxelWorld::update (build/VoxelWorldUpdate) frees a slot: the base check says "Flame protected area" while the Shroud
// there stays. kiln.build keeps each job the game dropped (Store::note) and pushes it again through the game's own
// FogJobPush while the queue has a free slot, before each update (Store::refill). Nothing changes while the queue
// never fills.
//
// Pure core: no Windows, no game memory. fog_jobs.cpp reads the game's queue and calls the game; tests/fog_jobs_test.cpp
// drives this with a model of the game's queue.
#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <deque>
#include <mutex>
#include <unordered_map>
#include <vector>

namespace kb::fogjobs {

// The sigdb captures of build.fog_job_overflow. The queue at world + jobs: {T* data (+0), u64 count (+count),
// u64 capacity (+capacity), grow callback (+0x18), tagged allocator (+0x20), T inline[16] (+0x28)}. A job is job_size
// bytes: i32 min[3] at +0, i32 max[3] (min + size) at +job_max, the chunk cursor, u64 mask[4] (fog voxel ids) at
// +job_mask. 27410447 / 27410843 and every earlier pinned build: 0x1aa0, 8, 0x10, 0x48, 0x0c, 0x28.
struct Layout {
    int64_t jobs = -1, count = -1, capacity = -1, job_size = -1, job_max = -1, job_mask = -1;

    bool valid() const noexcept {
        const auto qword = [](int64_t v, int64_t hi) { return v > 0 && v < hi && (v & 7) == 0; };
        return qword(jobs, 0x100000) && qword(count, 0x28) && qword(capacity, 0x28) && count != capacity &&
               job_size >= 0x30 && job_size <= 0x100 && (job_size & 7) == 0 && job_max >= 12 &&
               job_max + 12 <= job_size && job_mask >= job_max + 12 && job_mask + 32 <= job_size;
    }
};

constexpr size_t kMaxJobSize = 0x100;
// Jobs kept per world at most: the lift sync pushes one job per zone and a job replaces the kept jobs its box holds,
// so this only bounds a runaway caller (4096 * sizeof(Job) = 224 KiB, plus the deque's blocks).
constexpr size_t kMaxKeptPerWorld = 4096;

// What FogJobPush takes: the box (min, size) and the fog voxel ids to clear in it.
struct Job {
    std::array<int32_t, 3> min{};
    std::array<int32_t, 3> size{};
    std::array<uint64_t, 4> mask{};
    bool operator==(const Job&) const = default;
};

// The game's 32-bit sums (min + size): wraps like the game's add, without signed overflow.
inline int32_t add32(int32_t a, int32_t b) noexcept {
    return static_cast<int32_t>(static_cast<uint32_t>(a) + static_cast<uint32_t>(b));
}
inline std::array<int32_t, 3> max_of(const Job& j) noexcept {
    return {add32(j.min[0], j.size[0]), add32(j.min[1], j.size[1]), add32(j.min[2], j.size[2])};
}

// FogJobPush's dedup on 27410447 / 27410843: a queued job leaves the queue when the new job's box holds its box (its
// min >= the new min and its max <= the new min + size on every axis, signed). Kiln applies it to the jobs it keeps
// for every build: the earlier builds drop only an equal box, which this also drops.
inline bool holds(const Job& outer, const Job& inner) noexcept {
    const auto omax = max_of(outer), imax = max_of(inner);
    for (int a = 0; a < 3; ++a)
        if (inner.min[a] < outer.min[a] || imax[a] > omax[a]) return false;
    return true;
}

// Does running `outer` do all `inner` does: its box holds inner's box and its ids hold inner's ids?
inline bool covers(const Job& outer, const Job& inner) noexcept {
    for (int i = 0; i < 4; ++i)
        if ((outer.mask[i] & inner.mask[i]) != inner.mask[i]) return false;
    return holds(outer, inner);
}

// Is the job the game wrote at `entry` (layout.job_size bytes) this job? Its min, max and ids; the cursor is the game's.
inline bool entry_is(const uint8_t* entry, const Layout& l, const Job& j) noexcept {
    int32_t mn[3], mx[3];
    uint64_t ids[4];
    std::memcpy(mn, entry, sizeof mn);
    std::memcpy(mx, entry + l.job_max, sizeof mx);
    std::memcpy(ids, entry + l.job_mask, sizeof ids);
    const auto jmax = max_of(j);
    for (int a = 0; a < 3; ++a)
        if (mn[a] != j.min[a] || mx[a] != jmax[a]) return false;
    for (int i = 0; i < 4; ++i)
        if (ids[i] != j.mask[i]) return false;
    return true;
}

// The queue header as read: data, count, capacity.
struct Header {
    uint64_t data = 0, count = 0, capacity = 0;
    bool sane() const noexcept { return data != 0 && capacity != 0 && capacity <= (1u << 20) && count <= capacity; }
};

// What one try to push a kept job back gave.
enum class Push {
    Appended,  // the game queued it (it is the queue's last job)
    NoRoom,    // the queue is full: try again before a later update
    Failed,    // the call failed, or the game did not queue it although a slot was free: stop for good
};

// Game memory access, injected: read(address, out, n) -> bool (fog_jobs.cpp: seh_copy; the tests: a model's bytes).
template <typename Read>
bool read_header(const Layout& l, uintptr_t world, Header& h, Read&& read) {
    if (!world) return false;
    const uintptr_t q = world + static_cast<uintptr_t>(l.jobs);
    return read(q, &h.data, sizeof h.data) && read(q + static_cast<uintptr_t>(l.count), &h.count, sizeof h.count) &&
           read(q + static_cast<uintptr_t>(l.capacity), &h.capacity, sizeof h.capacity) && h.sane();
}

enum class Tail { Unreadable, Other, Job };

// Is j the queue's last job? Right after the game's push that is exactly "the game queued it": an append writes the
// queue's last slot, and a push the game drops removed no queued job (FogJobPush removes queued jobs only on the way to
// an append that fits), so no queued job equals j then (the new box holds an equal box). docs/re/build.md §19.
template <typename Read>
Tail tail(const Layout& l, uintptr_t world, const Job& j, Read&& read) {
    Header h;
    if (!read_header(l, world, h, read)) return Tail::Unreadable;
    if (h.count == 0) return Tail::Other;
    uint8_t entry[kMaxJobSize];
    const auto size = static_cast<uint64_t>(l.job_size);
    if (!read(static_cast<uintptr_t>(h.data + (h.count - 1) * size), entry, static_cast<size_t>(size)))
        return Tail::Unreadable;
    return entry_is(entry, l, j) ? Tail::Job : Tail::Other;
}

// One kept job back into the game's queue through call(world, const Job&) -> bool (the game's FogJobPush, unhooked).
// Only into a free slot: with one, the append always fits, so a job that is not then the queue's last job means the
// push is not the one sigdb described (Failed: the fix switches off).
template <typename Read, typename Call>
Push try_push(const Layout& l, uintptr_t world, const Job& j, Read&& read, Call&& call, uint64_t* capacity = nullptr) {
    Header h;
    if (!read_header(l, world, h, read)) return Push::Failed;
    if (capacity) *capacity = h.capacity;
    if (h.count >= h.capacity) return Push::NoRoom;
    if (!call(world, j)) return Push::Failed;
    return tail(l, world, j, read) == Tail::Job ? Push::Appended : Push::Failed;
}

struct NoteResult {
    bool kept = false;          // Kiln keeps the job: the game dropped it, or it is `shadowed`
    bool shadowed = false;      // the game queued it, but a kept job's box holds it and not all its ids: kept too
    bool lost = false;          // to keep, and this world already keeps kMaxKeptPerWorld jobs
    size_t superseded = 0;      // kept jobs the new job's box holds, forgotten (the game's dedup)
    bool drained = false;       // the game queued it and it superseded the last kept job of an announced overflow
    size_t episode_kept = 0, episode_requeued = 0;  // with drained: that overflow's (RefillResult's)
};

struct RefillResult {
    size_t requeued = 0;        // jobs this refill put back into the game's queue
    size_t left = 0;            // jobs still kept for the world
    bool announce = false;      // the first refill of an overflow: episode_kept jobs kept so far
    bool drained = false;       // the last kept job of the overflow went back: episode_requeued in all
    bool failed = false;        // a push came back Failed
    size_t episode_kept = 0, episode_requeued = 0;
};

struct Totals {
    uint64_t kept = 0, requeued = 0, superseded = 0, lost = 0, forgotten = 0;
};

// The jobs kept per world (VoxelWorld address). Every member may run on any thread; a world's own calls come from the
// thread that steps it (the game's push, update and destroy), others from other worlds' threads and the world stop.
class Store {
public:
    explicit Store(size_t max_per_world = kMaxKeptPerWorld) : max_(max_per_world ? max_per_world : 1) {}

    // After the game's push of `j` on `world`: forget the kept jobs j's box holds; keep j when the game dropped it.
    // A j the game queued is kept too when a kept job's box holds it but its ids do not hold j's: that older job's push,
    // later, would take j out of the game's queue (FogJobPush's dedup on 27410447 / 27410843) although the game queued j
    // after it, so j goes back after it (at worst j runs twice: a job only clears fog ids). With the ids held, the older
    // job does all j does. docs/re/build.md §19.
    NoteResult note(uintptr_t world, const Job& j, bool dropped) {
        NoteResult r;
        std::lock_guard lock(mu_);
        auto it = worlds_.find(world);
        if (it != worlds_.end()) {
            auto& q = it->second.jobs;
            const size_t before = q.size();
            for (auto k = q.begin(); k != q.end();) k = holds(j, *k) ? q.erase(k) : k + 1;
            r.superseded = before - q.size();
            if (r.superseded) {
                pending_.fetch_sub(r.superseded, std::memory_order_acq_rel);
                totals_.superseded += r.superseded;
            }
            if (!dropped) {
                for (const Job& k : q) {
                    if (holds(k, j) && !covers(k, j)) {
                        r.shadowed = dropped = true;
                        break;
                    }
                }
            }
            if (q.empty() && !dropped) {
                if (it->second.announced) {  // the overflow refill announced is over: no refill will say so
                    r.drained = true;
                    r.episode_kept = it->second.episode_kept;
                    r.episode_requeued = it->second.episode_requeued;
                }
                worlds_.erase(it);
                return r;
            }
        }
        if (!dropped) return r;
        if (it == worlds_.end()) it = worlds_.try_emplace(world).first;
        World& w = it->second;
        if (w.jobs.size() >= max_) {
            r.lost = true;
            ++totals_.lost;
            return r;
        }
        w.jobs.push_back(j);
        ++w.episode_kept;
        ++totals_.kept;
        pending_.fetch_add(1, std::memory_order_acq_rel);
        r.kept = true;
        return r;
    }

    // Before the game's update of `world`: push the kept jobs back, oldest first, while try_push says Appended.
    // try_push(const Job&) -> Push runs under the store's lock (it must not call back into the store).
    template <typename TryPush>
    RefillResult refill(uintptr_t world, TryPush&& try_push) {
        RefillResult r;
        std::lock_guard lock(mu_);
        auto it = worlds_.find(world);
        if (it == worlds_.end()) return r;
        World& w = it->second;
        if (!w.announced && !w.jobs.empty()) {
            w.announced = true;
            r.announce = true;
            r.episode_kept = w.episode_kept;
        }
        while (!w.jobs.empty()) {
            const Push p = try_push(static_cast<const Job&>(w.jobs.front()));
            if (p != Push::Appended) {
                r.failed = p == Push::Failed;
                break;
            }
            w.jobs.pop_front();
            ++w.episode_requeued;
            ++r.requeued;
            ++totals_.requeued;
            pending_.fetch_sub(1, std::memory_order_acq_rel);
        }
        r.left = w.jobs.size();
        if (w.jobs.empty()) {
            r.drained = w.announced;
            r.episode_kept = w.episode_kept;
            r.episode_requeued = w.episode_requeued;
            worlds_.erase(it);
        }
        return r;
    }

    // The world is being destroyed: its kept jobs go (a later world at the same address must never get them).
    size_t forget(uintptr_t world) {
        std::lock_guard lock(mu_);
        auto it = worlds_.find(world);
        if (it == worlds_.end()) return 0;
        const size_t n = it->second.jobs.size();
        pending_.fetch_sub(n, std::memory_order_acq_rel);
        totals_.forgotten += n;
        worlds_.erase(it);
        return n;
    }

    // The server world stops, or the fix switches off: every kept job goes.
    size_t clear() {
        std::lock_guard lock(mu_);
        size_t n = 0;
        for (const auto& [_, w] : worlds_) n += w.jobs.size();
        pending_.fetch_sub(n, std::memory_order_acq_rel);
        totals_.forgotten += n;
        worlds_.clear();
        return n;
    }

    // Jobs kept over all worlds (lock-free: the update hook's fast path).
    size_t pending() const noexcept { return pending_.load(std::memory_order_acquire); }

    size_t kept(uintptr_t world) const {
        std::lock_guard lock(mu_);
        auto it = worlds_.find(world);
        return it == worlds_.end() ? 0 : it->second.jobs.size();
    }
    std::vector<Job> snapshot(uintptr_t world) const {
        std::lock_guard lock(mu_);
        auto it = worlds_.find(world);
        return it == worlds_.end() ? std::vector<Job>{} : std::vector<Job>(it->second.jobs.begin(), it->second.jobs.end());
    }
    size_t worlds() const {
        std::lock_guard lock(mu_);
        return worlds_.size();
    }
    Totals totals() const {
        std::lock_guard lock(mu_);
        return totals_;
    }

private:
    struct World {
        std::deque<Job> jobs;
        size_t episode_kept = 0, episode_requeued = 0;
        bool announced = false;
    };
    mutable std::mutex mu_;
    std::unordered_map<uintptr_t, World> worlds_;
    std::atomic<size_t> pending_{0};
    Totals totals_;
    size_t max_;
};

// ---- The fog VoxelWorld's store (0.2.0-dev.33.17, KR-TC92; docs/re/build.md §19) ----
// The jobs clear fog by writing into the fog VoxelWorld's store ([fog world + build/world.store] + build/vstore.alloc): a
// 20 MiB TLSF arena the 33.10 expansion left at its stock size. A write it cannot hold is dropped without a word
// (VoxelStore::insert, docs/re/build.md §17). Since 33.17 the expansion grows it too (unless "fogStoreDynamic" is off,
// or the store was not one it could take over); the 90% warning is for an arena that cannot grow. kiln.build reads the
// arena's AllocatorStats (build/AllocatorGetStats) and says how full it is, and how many jobs the lift had: after a
// lift's jobs drain (the world load's push-all, with the arena's peak), once a minute while they run (when the numbers
// moved), and a warning once per fog world past 90% and once when an allocation went to the game's fallback heap (only
// allocations that may fall back do: an insert's allocation may not, so a write the full arena refused is not counted
// anywhere). The watch rides the fog queue fix's hooks, so "fogJobOverflow": false switches it off too.

// What AllocatorGetStats says of the arena, in bytes.
struct StoreUse {
    uint64_t used = 0, peak = 0, capacity = 0, fallback = 0;
    uint32_t allocations = 0, fallback_allocations = 0;
    bool grows = false;  // Kiln grows this arena when it fills (voxel_store_dynamic, "fogStoreDynamic"): no 90% warning

    // Whole percent of the capacity in use, rounded down; 0 while the capacity is unknown.
    uint32_t percent() const noexcept {
        if (!capacity) return 0;
        const long double p = static_cast<long double>(used) * 100.0L / static_cast<long double>(capacity);
        return p >= 999.0L ? 999u : static_cast<uint32_t>(p);
    }
    // At least 90% of the capacity in use.
    bool high() const noexcept { return capacity && used >= capacity - capacity / 10; }
    bool operator==(const StoreUse&) const = default;
};

// What one look at the arena asks the caller to say.
struct StoreSay {
    enum class Line : uint8_t { None, Drained, Running };
    Line line = Line::None;     // an info line: the jobs drained, or still run
    uint64_t jobs = 0;          // with a line: jobs the game pushed in this lift so far
    bool quiet = false;         // with a line: past kLinesLogged in this process, say it at debug level
    bool warn_high = false;     // the first look at 90% or more for this fog world
    bool warn_fallback = false; // the first look with allocations in the game's fallback heap for this fog world
};

// When to look at the arena and what to say. One fog world's update thread drives it (StoreWatch is not locked).
// pushed: the game's Shroud lift jobs so far in this process (a running count; Kiln's own re-queues are not in it). A
// lift is the jobs from the first push after an idle look to the next idle look: the world load's push-all, an altar
// placed or grown, a zone change a mod makes. Its line says how many jobs it had, so a change that lifts nothing shows
// as no line at all.
class StoreWatch {
public:
    static constexpr uint64_t kLookMs = 1000;      // while jobs run: a look a second at most (the 90% warning)
    static constexpr uint64_t kRunningMs = 60000;  // while jobs run: an info line a minute at most
    static constexpr uint32_t kLinesLogged = 64;   // info lines a process; later ones at debug level

    // Should the caller look at the arena in this update? busy: the world has jobs queued or kept.
    bool due(bool busy, uint64_t now_ms, uint64_t pushed) const noexcept {
        return busy != busy_ || pushed != pushed_ || (busy && now_ms - last_look_ms_ >= kLookMs);
    }

    // The look due() asked for: what to say.
    StoreSay see(bool busy, uint64_t now_ms, const StoreUse& u, uint64_t pushed) noexcept {
        StoreSay s;
        const bool started = !busy_ && (busy || pushed != pushed_);  // pushes since the last (idle) look
        if (started) lift_from_ = pushed_;
        if (busy && !busy_) {
            last_line_ms_ = now_ms;  // the first running line comes a minute into the jobs
            said_ = u;
        } else if (busy && now_ms - last_line_ms_ >= kRunningMs) {
            last_line_ms_ = now_ms;
            if (!(u == said_)) s.line = StoreSay::Line::Running;  // jobs that wait for terrain move nothing: no line
        } else if (!busy && (busy_ || started)) {
            s.line = StoreSay::Line::Drained;  // also a lift whose jobs all ran between two looks
        }
        if (s.line != StoreSay::Line::None) {
            said_ = u;
            s.jobs = pushed - lift_from_;
            s.quiet = lines_ >= kLinesLogged;
            if (!s.quiet) ++lines_;
        }
        if (u.high() && !u.grows && !warned_high_) warned_high_ = s.warn_high = true;
        if ((u.fallback_allocations || u.fallback) && !warned_fallback_) warned_fallback_ = s.warn_fallback = true;
        busy_ = busy;
        pushed_ = pushed;
        last_look_ms_ = now_ms;
        return s;
    }

    // The fog world is gone (destroyed, or the server world stopped): the next one starts idle, with its own warnings.
    // The push count runs on (the new world's first pushes may already be in it).
    void forget() noexcept {
        busy_ = false;
        said_ = {};
        warned_high_ = warned_fallback_ = false;
        lift_from_ = pushed_;
    }

    bool busy() const noexcept { return busy_; }

private:
    bool busy_ = false;
    uint64_t last_look_ms_ = 0, last_line_ms_ = 0;
    uint64_t pushed_ = 0, lift_from_ = 0;
    StoreUse said_{};
    uint32_t lines_ = 0;
    bool warned_high_ = false, warned_fallback_ = false;
};

}  // namespace kb::fogjobs
