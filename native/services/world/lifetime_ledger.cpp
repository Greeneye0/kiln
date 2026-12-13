// SPDX-License-Identifier: MIT
// The writer side of kiln.world's entity lifetime ledger (lifetime_ledger.h has the rules).
#include "lifetime_ledger.h"

#include <cstdlib>
#include <new>
#include <thread>

namespace kw::lifetime {
namespace {

constexpr size_t kHeader = (sizeof(Ledger::Array) + alignof(Ledger::Slot) - 1) / alignof(Ledger::Slot) * alignof(Ledger::Slot);

// Link the allocation into the header itself. A throwing allocation for bookkeeping
// would strand the writer lock and the odd sequence counter when memory runs out.
const Ledger::Array* make_array(Ledger::Array*& head, uint64_t cap) noexcept {
    void* block = std::calloc(1, kHeader + cap * sizeof(Ledger::Slot));
    if (!block) return nullptr;
    auto* slots = reinterpret_cast<Ledger::Slot*>(static_cast<unsigned char*>(block) + kHeader);
    for (uint64_t i = 0; i < cap; ++i) ::new (static_cast<void*>(slots + i)) Ledger::Slot;
    auto* a = ::new (block) Ledger::Array;
    a->cap = cap;
    a->slots = slots;
    a->previous = head;
    head = a;
    return a;
}

}  // namespace

Ledger::Ledger() = default;

Ledger::~Ledger() {
    while (arrays_) {
        auto* block = arrays_;
        arrays_ = block->previous;
        std::free(block);
    }
}

void Ledger::lock() noexcept {
    for (unsigned spins = 0; lock_.test_and_set(std::memory_order_acquire); ++spins)
        if (spins > 64) std::this_thread::yield();
}

void Ledger::unlock() noexcept { lock_.clear(std::memory_order_release); }

// The sequence counter of a seqlock, without fences (ThreadSanitizer models none): odd while the tables change. Every
// slot store is a release store, so a reader whose acquire load sees one also sees the odd value before it (and then
// retries); the even value's release store publishes all of them to a reader that starts after it.
void Ledger::write_begin() noexcept { seq_.store(seq_.load(std::memory_order_relaxed) + 1, std::memory_order_relaxed); }

void Ledger::write_end() noexcept { seq_.store(seq_.load(std::memory_order_relaxed) + 1, std::memory_order_release); }

Ledger::Table* Ledger::table_for(uintptr_t storage, bool create) {
    for (Table& t : tables_)
        if (t.storage.load(std::memory_order_relaxed) == storage) return &t;
    if (!create) return nullptr;
    for (Table& t : tables_) {
        if (t.storage.load(std::memory_order_relaxed)) continue;
        if (!t.array.load(std::memory_order_relaxed)) {
            const Array* a = make_array(arrays_, kInitialCap);
            if (!a) return nullptr;
            t.array.store(a, std::memory_order_release);
        }
        t.used = 0;
        t.storage.store(storage, std::memory_order_release);
        ++stats_.storages;
        return &t;
    }
    return nullptr;  // more storages than kStorages: the caller forgets everything and starts over
}

// Linear probing with backward-shift deletion: no tombstones, so a probe ends at the first empty slot.
bool Ledger::erase(Table& t, uint32_t id, uintptr_t* record) {
    const Array* a = t.array.load(std::memory_order_relaxed);
    if (!a) return false;
    const uint64_t mask = a->cap - 1;
    uint64_t i = home(id, a->cap);
    for (uint64_t n = 0;; ++n, i = (i + 1) & mask) {
        if (n >= a->cap || a->slots[i].serial.load(std::memory_order_relaxed) == kNone) return false;
        if (a->slots[i].id.load(std::memory_order_relaxed) == id) break;
    }
    if (record) *record = a->slots[i].record.load(std::memory_order_relaxed);
    uint64_t hole = i;
    for (uint64_t j = (i + 1) & mask; j != hole; j = (j + 1) & mask) {
        Slot& s = a->slots[j];
        const uint32_t sv = s.serial.load(std::memory_order_relaxed);
        if (sv == kNone) break;
        const uint64_t k = home(s.id.load(std::memory_order_relaxed), a->cap);
        // the entry at j may move to the hole when its home is not cyclically within (hole, j]
        const bool stays = hole <= j ? (hole < k && k <= j) : (hole < k || k <= j);
        if (stays) continue;
        Slot& h = a->slots[hole];
        h.id.store(s.id.load(std::memory_order_relaxed), std::memory_order_release);
        h.record.store(s.record.load(std::memory_order_relaxed), std::memory_order_release);
        h.serial.store(sv, std::memory_order_release);
        hole = j;
    }
    Slot& h = a->slots[hole];
    h.serial.store(kNone, std::memory_order_release);
    h.id.store(0, std::memory_order_release);
    h.record.store(0, std::memory_order_release);
    --t.used;
    --stats_.entries;
    return true;
}

bool Ledger::put(Table& t, uint32_t id, uint32_t serial, uintptr_t record) {
    const Array* a = t.array.load(std::memory_order_relaxed);
    if (!a) return false;
    if ((t.used + 1) * 2 > a->cap) {
        if (!grow(t)) return false;
        a = t.array.load(std::memory_order_relaxed);
    }
    const uint64_t mask = a->cap - 1;
    uint64_t i = home(id, a->cap);
    for (uint64_t n = 0; n < a->cap; ++n, i = (i + 1) & mask) {
        Slot& s = a->slots[i];
        const uint32_t sv = s.serial.load(std::memory_order_relaxed);
        if (sv != kNone && s.id.load(std::memory_order_relaxed) != id) continue;
        if (sv == kNone) {
            ++t.used;
            ++stats_.entries;
        }
        s.id.store(id, std::memory_order_release);
        s.record.store(record, std::memory_order_release);
        s.serial.store(serial, std::memory_order_release);
        return true;
    }
    return false;
}

bool Ledger::grow(Table& t) {
    const Array* old = t.array.load(std::memory_order_relaxed);
    const uint64_t cap = old->cap * 2;
    if (cap > kMaxCap) return false;
    const Array* fresh = make_array(arrays_, cap);
    if (!fresh) return false;
    const Array* a = fresh;
    const uint64_t mask = cap - 1;
    for (uint64_t i = 0; i < old->cap; ++i) {
        const uint32_t sv = old->slots[i].serial.load(std::memory_order_relaxed);
        if (sv == kNone) continue;
        const uint32_t id = old->slots[i].id.load(std::memory_order_relaxed);
        uint64_t j = home(id, cap);
        while (a->slots[j].serial.load(std::memory_order_relaxed) != kNone) j = (j + 1) & mask;
        a->slots[j].id.store(id, std::memory_order_release);
        a->slots[j].record.store(old->slots[i].record.load(std::memory_order_relaxed), std::memory_order_release);
        a->slots[j].serial.store(sv, std::memory_order_release);
    }
    t.array.store(fresh, std::memory_order_release);
    return true;
}

void Ledger::forget(Table& t) {
    if (const Array* a = t.array.load(std::memory_order_relaxed)) {
        for (uint64_t i = 0; i < a->cap; ++i) {
            if (a->slots[i].serial.load(std::memory_order_relaxed) == kNone) continue;
            a->slots[i].serial.store(kNone, std::memory_order_release);
            a->slots[i].id.store(0, std::memory_order_release);
            a->slots[i].record.store(0, std::memory_order_release);
        }
    }
    stats_.entries -= t.used;
    --stats_.storages;
    t.used = 0;
    t.storage.store(0, std::memory_order_release);
}

void Ledger::forget_all() {
    for (Table& t : tables_)
        if (t.storage.load(std::memory_order_relaxed)) forget(t);
}

void Ledger::storage_stopped(uintptr_t storage, bool server) {
    if (!storage) return;
    lock();
    Table* t = table_for(storage, false);
    if (t || server) {
        write_begin();
        if (t) forget(*t);
        // Only server births use expected_epoch. A client stop must not discard
        // a server birth, nor may a surviving table admit a late server return.
        if (server || !stats_.storages) {
            if (!stats_.storages) ++stats_.invalidations;
            stats_.epoch = epoch_.fetch_add(1, std::memory_order_acq_rel) + 1;
            if (active()) reason_.store(server ? "the server world stopped" : "the last tracked world stopped",
                                        std::memory_order_release);
        }
        write_end();
    }
    unlock();
}

void Ledger::start(uint32_t first) {
    lock();
    if (!started_.load(std::memory_order_relaxed)) {
        next_serial_ = first ? first : 1;
        stats_.epoch = epoch_.fetch_add(1, std::memory_order_acq_rel) + 1;
        started_.store(true, std::memory_order_release);
        active_.store(true, std::memory_order_release);
    }
    unlock();
}

void Ledger::before_insert(uintptr_t storage, uint32_t id) {
    if (!active()) return;
    lock();
    if (Table* t = table_for(storage, false)) {
        write_begin();
        erase(*t, id, nullptr);
        write_end();
    }
    unlock();
}

void Ledger::inserted(uintptr_t storage, uint32_t id, uintptr_t record, bool fresh, uint32_t expected_epoch) {
    // A stopped table keeps its allocation for reuse. Zero names that free
    // slot, never a storage into which a birth may be recorded.
    if (!storage || !id || !active()) return;
    lock();
    // An in-flight emplace from before a stop cannot enroll into a reused world address.
    if (expected_epoch && expected_epoch != epoch_.load(std::memory_order_relaxed)) {
        unlock();
        return;
    }
    write_begin();
    Table* t = table_for(storage, record != 0);
    if (!t && record && stats_.storages == kStorages) {
        // A storage beyond kStorages: the ledger cannot tell which old one ended, so it forgets everything.
        forget_all();
        ++stats_.invalidations;
        stats_.epoch = epoch_.fetch_add(1, std::memory_order_acq_rel) + 1;
        reason_.store("more entity storages than the ledger tracks", std::memory_order_release);
        t = table_for(storage, true);
    }
    if (!t && record) ++stats_.unrecorded;
    if (t) erase(*t, id, nullptr);  // no record, or put() fails: the id keeps no incarnation
    if (t && record) {
        if (next_serial_ > kLastSerial || next_serial_ == kNone) {
            active_.store(false, std::memory_order_release);
            reason_.store("the incarnation serials ran out", std::memory_order_release);
        } else if (put(*t, id, next_serial_, record)) {
            stats_.last_serial = next_serial_++;
            ++(fresh ? stats_.births : stats_.rebirths);
        } else {
            ++stats_.unrecorded;
        }
    }
    write_end();
    unlock();
}

void Ledger::retiring(uintptr_t storage, uint32_t id, uintptr_t record) {
    if (!active()) return;
    lock();
    Table* t = table_for(storage, false);
    uintptr_t was = 0;
    bool had = false;
    if (t) {
        write_begin();
        had = erase(*t, id, &was);
        write_end();
    }
    if (!had) ++stats_.unknown;
    else if (was != record) ++stats_.mismatched;
    else ++stats_.retirements;
    unlock();
}

void Ledger::invalidate(const char* why) {
    lock();
    write_begin();
    forget_all();
    write_end();
    ++stats_.invalidations;
    stats_.epoch = epoch_.fetch_add(1, std::memory_order_acq_rel) + 1;
    reason_.store(why ? why : "", std::memory_order_release);
    unlock();
}

void Ledger::suspend(const char* why) {
    lock();
    active_.store(false, std::memory_order_release);
    reason_.store(why ? why : "", std::memory_order_release);
    unlock();
}

Ledger& ledger() {
    static Ledger* const l = new Ledger;  // never destroyed: a game thread may still be inside a detour at unload
    return *l;
}

Stats Ledger::stats() const {
    auto* self = const_cast<Ledger*>(this);
    self->lock();
    Stats s = stats_;
    s.started = started_.load(std::memory_order_relaxed);
    s.active = active_.load(std::memory_order_relaxed);
    s.epoch = epoch_.load(std::memory_order_relaxed);
    self->unlock();
    return s;
}

}  // namespace kw::lifetime
