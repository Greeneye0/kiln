// SPDX-License-Identifier: MIT
// kiln.world's entity lifetime ledger (world.entity_incarnation, dev.33): the incarnation of each numeric entity id,
// kept from the engine's own two lifetime points and nothing else:
//   - birth: the entity map's emplace (sigdb world/EntityMapEmplace), the only way a record gets into a storage's entity
//     map (CreateEntity, and the grid/delta applier's create-or-update). Every emplace that leaves a record under an id
//     mints a new incarnation for it, an update in place too (a rebirth: handles from before refuse);
//   - retirement: the lower retirement routine (sigdb world/EntityRetire), which every destroy path calls before the
//     record leaves the map (DestroyEntity, the grid deserializer, the delta loader, world shutdown). The id's
//     incarnation ends there, synchronously, before the routine's own teardown runs.
// An incarnation is a serial from one counter for the whole process lifetime of the ledger: never 0, never repeated,
// so a handle (id, incarnation) names one engine record's life and nothing after it. 0 is "no incarnation": an id the
// ledger never saw born since coverage began (present before the hooks went in, or forgotten), and such an entity
// refuses every write that needs its identity. Anything the ledger cannot account for forgets more, never less:
//   - a retired or emplaced record whose id cannot be read: every incarnation is forgotten (invalidate, epoch + 1);
//   - a birth that cannot be recorded (the table cannot grow): that id stays without an incarnation;
//   - the serial counter's end (kLastSerial): the ledger stops answering for good (suspended: callers refuse).
// Portable: no Windows and no KilnApi here (lifetime.cpp has the hooks; tests/lifetime_test.cpp the host tests).
//
// Threads: the writers (the hooks, on whatever game thread runs them) serialize on a spin lock and publish through a
// sequence counter. lookup() takes no lock, allocates nothing, never waits and is bounded: it is safe inside the
// engine's write gate hold (tests/lint_hold.py checks this header). A lookup that keeps meeting writers gives up
// (Busy): the caller refuses this time, it never guesses; the entity reads answer unreadable (try again), not stale.
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>

namespace kw::lifetime {

constexpr uint32_t kNone = 0;                  // no incarnation
constexpr uint32_t kLastSerial = 0xFFFFFFF0u;  // the last serial minted; past it the ledger suspends
constexpr size_t kStorages = 4;                // storages tracked at once (a dedicated server has one)
constexpr int kReadTries = 1024;               // lookup's bound on retries against writers (each odd one pauses)

enum class Answer : uint32_t {
    Inactive = 0,    // the ledger does not run (never started, or suspended): it makes no claim
    Enrolled = 1,    // the id has the incarnation *serial now
    Unenrolled = 2,  // the ledger runs and the id has no incarnation (no birth seen, or the record is another one)
    Busy = 3,        // writers kept changing the ledger through every retry: no answer
};

struct Stats {
    uint64_t births = 0;          // emplaces that minted an incarnation for a new record
    uint64_t rebirths = 0;        // emplaces that found the id there (an update in place): minted again
    uint64_t retirements = 0;     // retirements that ended an incarnation
    uint64_t unknown = 0;         // retirements of an id without an incarnation (born before coverage, or forgotten)
    uint64_t mismatched = 0;      // retirements whose record was not the one the incarnation was minted for
    uint64_t unrecorded = 0;      // births that could not be recorded (the id stays without an incarnation)
    uint64_t invalidations = 0;   // times everything was forgotten
    uint64_t entries = 0;         // incarnations held now
    uint32_t epoch = 0;           // + 1 at start and at every invalidation
    uint32_t last_serial = 0;     // the last incarnation minted (0: none)
    uint32_t storages = 0;        // storages with a table now
    bool started = false, active = false;
};

class Ledger {
public:
    using Answer = lifetime::Answer;
    Ledger();
    ~Ledger();
    Ledger(const Ledger&) = delete;
    Ledger& operator=(const Ledger&) = delete;

    // ---- writers: any thread, serialized inside (may allocate; never inside an engine gate hold) ----
    // Coverage begins (the hooks are in): the ledger answers from now on. Epoch + 1. Serials start at `first` (> 0),
    // so a ledger made again in one process (kiln.world reloaded) does not hand out its predecessor's serials early.
    void start(uint32_t first = 1);
    // The emplace of `id` into `storage`'s entity map is about to run: the id's incarnation ends now (the map may hold
    // a new record under it before inserted() runs).
    void before_insert(uintptr_t storage, uint32_t id);
    // The emplace returned: `record` (0: none) is under `id` now; `fresh` is the emplace's own "inserted" answer.
    // A record mints a new incarnation, fresh or not; no record leaves the id without one.
    void inserted(uintptr_t storage, uint32_t id, uintptr_t record, bool fresh, uint32_t expected_epoch = 0);
    // The lower retirement routine is about to tear down `record` (its id read from it): the incarnation ends.
    void retiring(uintptr_t storage, uint32_t id, uintptr_t record);
    // A world has stopped. Other storages can still be live in a hosting client.
    // A server stop also fences births still in flight, even before the first table allocation.
    void storage_stopped(uintptr_t storage, bool server = false);
    // Something the ledger cannot account for happened (`why`: a static string): forget every incarnation, epoch + 1.
    void invalidate(const char* why);
    // Stop answering for good (`why`: a static string): lookup() says Inactive from now on.
    void suspend(const char* why);

    // ---- readers: any thread; no lock, no allocation, no wait, bounded (safe inside the engine's gate hold) ----
    // The incarnation of `id` in `storage` now. `record` != 0 must be the record the engine's map holds under the id
    // now (read by the caller): an incarnation minted for another record answers Unenrolled.
    Answer lookup(uintptr_t storage, uint32_t id, uintptr_t record, uint32_t* serial) const noexcept;
    bool started() const noexcept { return started_.load(std::memory_order_acquire); }
    bool active() const noexcept { return active_.load(std::memory_order_acquire); }
    uint32_t epoch() const noexcept { return epoch_.load(std::memory_order_acquire); }
    // The reason of the last invalidation or of the suspension (a static string, "" when none).
    const char* reason() const noexcept { return reason_.load(std::memory_order_acquire); }
    Stats stats() const;

    // Host tests only: a writer's section held open (readers then answer Busy), and closed again.
    void test_hold_writer(bool hold) noexcept { hold ? write_begin() : write_end(); }

    // ---- the table (public for the host tests' white-box checks only) ----
    struct Slot {
        std::atomic<uint32_t> id{0};
        std::atomic<uint32_t> serial{0};  // 0: empty
        std::atomic<uint64_t> record{0};
    };
    struct Array {
        uint64_t cap = 0;  // a power of two
        Slot* slots = nullptr;
        Array* previous = nullptr;  // writer-owned list, reclaimed only at destruction
    };
    struct Table {
        std::atomic<uintptr_t> storage{0};  // 0: unused
        std::atomic<const Array*> array{nullptr};
        uint64_t used = 0;  // writers only
    };
    static constexpr uint64_t kInitialCap = uint64_t{1} << 14;
    static constexpr uint64_t kMaxCap = uint64_t{1} << 22;  // at half load, twice the profile's 1048576 entities
    static uint64_t home(uint32_t id, uint64_t cap) noexcept {
        uint64_t h = id;
        h ^= h >> 16;
        h *= 0x45d9f3bu;
        h ^= h >> 16;
        h *= 0x45d9f3bu;
        h ^= h >> 16;
        return h & (cap - 1);
    }

private:
    void lock() noexcept;
    void unlock() noexcept;
    void write_begin() noexcept;
    void write_end() noexcept;
    Table* table_for(uintptr_t storage, bool create);
    bool erase(Table& t, uint32_t id, uintptr_t* record);  // writers, inside write_begin/end
    bool put(Table& t, uint32_t id, uint32_t serial, uintptr_t record);
    bool grow(Table& t);
    void forget(Table& t);
    void forget_all();

    std::atomic_flag lock_ = ATOMIC_FLAG_INIT;
    std::atomic<uint64_t> seq_{0};  // odd while a writer changes the tables
    std::atomic<bool> started_{false}, active_{false};
    std::atomic<uint32_t> epoch_{0};
    std::atomic<const char*> reason_{""};
    Table tables_[kStorages];
    uint32_t next_serial_ = 1;  // writers only
    Stats stats_{};              // writers only (stats() copies it under the lock)
    Array* arrays_ = nullptr;    // every array ever published (a reader may hold an old one)
};

// A spin-wait hint for the reader's retries (x86 PAUSE): bounded, never a lock or a sleep (hold-safe).
inline void relax() noexcept {
#if defined(__x86_64__) || defined(_M_X64) || defined(__i386__) || defined(_M_IX86)
    __builtin_ia32_pause();
#endif
}

// kiln.world's one ledger (lifetime.cpp drives it, the entity reads ask it). Never destroyed.
Ledger& ledger();

// ---- lookup: inline so that the hold-safe readers (ecs_lookup.cpp) need nothing else of this file's .cpp ----
inline Ledger::Answer Ledger::lookup(uintptr_t storage, uint32_t id, uintptr_t record, uint32_t* serial) const noexcept {
    if (serial) *serial = kNone;
    if (!active_.load(std::memory_order_acquire)) return Answer::Inactive;
    if (!storage || !id) return Answer::Unenrolled;
    for (int attempt = 0; attempt < kReadTries; ++attempt) {
        const uint64_t s1 = seq_.load(std::memory_order_acquire);
        if (s1 & 1) {
            relax();  // a writer's section is a few hundred instructions: let it finish (no lock, no sleep)
            continue;
        }
        uint32_t found = kNone;
        uint64_t at = 0;
        for (const Table& t : tables_) {
            if (t.storage.load(std::memory_order_acquire) != storage) continue;
            const Array* a = t.array.load(std::memory_order_acquire);  // published whole (its cap and slots first)
            if (!a || !a->cap) break;
            const uint64_t mask = a->cap - 1;
            uint64_t i = home(id, a->cap);
            for (uint64_t n = 0; n < a->cap; ++n, i = (i + 1) & mask) {
                const uint32_t sv = a->slots[i].serial.load(std::memory_order_acquire);
                if (sv == kNone) break;
                if (a->slots[i].id.load(std::memory_order_acquire) == id) {
                    found = sv;
                    at = a->slots[i].record.load(std::memory_order_acquire);
                    break;
                }
            }
            break;
        }
        if (seq_.load(std::memory_order_relaxed) != s1) continue;  // after the acquire loads above (no fence: TSan)
        if (!active_.load(std::memory_order_acquire)) return Answer::Inactive;
        if (found == kNone || (record && at != record)) return Answer::Unenrolled;
        if (serial) *serial = found;
        return Answer::Enrolled;
    }
    return Answer::Busy;
}

}  // namespace kw::lifetime
