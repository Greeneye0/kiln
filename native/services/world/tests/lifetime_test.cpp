// SPDX-License-Identifier: MIT
// Host test: kiln.world's entity lifetime ledger (lifetime_ledger.h/.cpp) on its own, driven as the hooks drive it
// (lifetime.cpp): ABA reuse of a numeric id, the invalidation epoch, late enrollment, records the ledger did not mint
// for, the table's growth and deletion under colliding ids, more storages than it tracks, the end of the serials, and
// readers racing writers (ThreadSanitizer: no torn answer, never another id's incarnation, never a serial reused).
#include "lifetime_ledger.h"

#include <atomic>
#include <cstdio>
#include <latch>
#include <map>
#include <string>
#include <thread>
#include <vector>

using kw::lifetime::Ledger;
using Answer = kw::lifetime::Ledger::Answer;

#ifdef KILN_TEST_CALLOC
static bool fail_allocation = false;
extern "C" void* __real_calloc(size_t, size_t);
extern "C" void* __wrap_calloc(size_t count, size_t size) {
    return fail_allocation ? nullptr : __real_calloc(count, size);
}
#endif

namespace {
int checks = 0, failures = 0;
void check(bool ok, const std::string& what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::printf("FAIL %s\n", what.c_str());
    }
}

constexpr uintptr_t kStorage = 0x7000'0000'1000, kOther = 0x7000'0000'9000;

uint32_t now(const Ledger& l, uint32_t id, uintptr_t record = 0, uintptr_t storage = kStorage) {
    uint32_t s = 0;
    return l.lookup(storage, id, record, &s) == Answer::Enrolled ? s : 0;
}
void birth(Ledger& l, uint32_t id, uintptr_t record, uintptr_t storage = kStorage, bool fresh = true) {
    l.before_insert(storage, id);
    l.inserted(storage, id, record, fresh);
}

void basics() {
    Ledger l;
    uint32_t s = 7;
    check(l.lookup(kStorage, 5000, 0, &s) == Answer::Inactive && s == 0, "not started: inactive, no serial");
    birth(l, 5000, 0x100);
    check(!l.started() && l.stats().births == 0, "not started: births are not recorded");

    // Late enrollment: what was there before start is not enrolled; the ledger runs (Unenrolled, not Inactive).
    l.start();
    check(l.started() && l.active() && l.epoch() == 1, "started: active, epoch 1");
    check(l.lookup(kStorage, 5000, 0x100, &s) == Answer::Unenrolled && s == 0,
          "late enrollment: an entity from before start has no incarnation");
    check(l.lookup(kStorage, 0, 0, &s) == Answer::Unenrolled && l.lookup(0, 5000, 0, &s) == Answer::Unenrolled,
          "id 0 and storage 0 have none");
    l.retiring(kStorage, 5000, 0x100);
    check(l.stats().unknown == 1, "retiring an entity from before start is counted as unknown");

    // A birth: an incarnation, checked against the mapped record.
    birth(l, 5000, 0x200);
    const uint32_t a = now(l, 5000);
    check(a != 0 && now(l, 5000, 0x200) == a, "a birth mints an incarnation (with or without the record check)");
    check(l.lookup(kStorage, 5000, 0x300, &s) == Answer::Unenrolled, "another mapped record: unenrolled");
    check(l.lookup(kOther, 5000, 0, &s) == Answer::Unenrolled, "another storage: unenrolled");

    // ABA: retired, then the same id gets a new record (even at the same address, as the engine's pooled records can).
    l.retiring(kStorage, 5000, 0x200);
    check(now(l, 5000) == 0, "retired: the incarnation ends synchronously, before the erase");
    birth(l, 5000, 0x200);
    const uint32_t b = now(l, 5000, 0x200);
    check(b != 0 && b != a && b > a, "ABA reuse at the same record address: a new, larger incarnation");

    // An update in place (the emplace found the id): a rebirth.
    birth(l, 5000, 0x200, kStorage, false);
    const uint32_t c = now(l, 5000, 0x200);
    check(c > b && l.stats().rebirths == 1, "an update in place mints again (a rebirth)");
    // An emplace that leaves no record (pool exhausted): no incarnation.
    birth(l, 5000, 0);
    check(now(l, 5000) == 0, "an emplace with no record leaves the id without an incarnation");
    // The window between the emplace and its record: before_insert ended the old incarnation.
    birth(l, 5001, 0x400);
    l.before_insert(kStorage, 5001);
    check(now(l, 5001) == 0, "between the emplace and its result: no incarnation");
    l.inserted(kStorage, 5001, 0x400, true);
    check(now(l, 5001) != 0, "after the result: a new one");

    // The invalidation epoch.
    birth(l, 5002, 0x500);
    const uint32_t d = now(l, 5002), e0 = l.epoch();
    l.invalidate("test: lost a record");
    check(l.epoch() == e0 + 1 && now(l, 5001) == 0 && now(l, 5002) == 0 && l.stats().entries == 0 &&
              std::string(l.reason()) == "test: lost a record",
          "invalidation: epoch + 1, every incarnation forgotten, the reason kept");
    birth(l, 5002, 0x500);
    check(now(l, 5002) > d, "after the invalidation: never an earlier serial again");

    // A retirement of a record the incarnation was not minted for still ends it (fail closed), and is counted.
    birth(l, 5003, 0x600);
    l.retiring(kStorage, 5003, 0x601);
    check(now(l, 5003) == 0 && l.stats().mismatched == 1, "a retirement of another record ends the incarnation");

    // Suspension: inactive for good.
    l.suspend("test: suspended");
    check(l.lookup(kStorage, 5002, 0, &s) == Answer::Inactive && l.started() && !l.active(), "suspended: inactive");
    birth(l, 5004, 0x700);
    check(l.lookup(kStorage, 5004, 0, &s) == Answer::Inactive, "suspended: births are not recorded");
}

void serial_end() {
    Ledger l;
    l.start(kw::lifetime::kLastSerial - 1);
    birth(l, 9001, 0x10);
    birth(l, 9002, 0x20);
    check(now(l, 9001) == kw::lifetime::kLastSerial - 1 && now(l, 9002) == kw::lifetime::kLastSerial,
          "the last two serials are minted");
    birth(l, 9003, 0x30);
    uint32_t s = 0;
    check(!l.active() && l.lookup(kStorage, 9001, 0, &s) == Answer::Inactive &&
              std::string(l.reason()) == "the incarnation serials ran out",
          "past the last serial: suspended, nothing answers");
}

void storages() {
    Ledger l;
    l.start();
    birth(l, 42, 0x123);
    l.storage_stopped(kStorage);
    birth(l, 43, 0x456, 0);
    birth(l, 44, 0x789, kOther);
    check(!now(l, 43, 0, kOther) && l.stats().entries == 1, "a null storage cannot seed a recycled table");
    l.storage_stopped(kOther);
    for (uintptr_t i = 0; i < kw::lifetime::kStorages; ++i) birth(l, 100, 0x1000 + i, kStorage + i * 0x10000);
    check(l.stats().storages == kw::lifetime::kStorages && now(l, 100, 0, kStorage) != 0, "one table per storage");
    const uint32_t e0 = l.epoch();
    birth(l, 100, 0x2000, kOther + 0x100000);
    check(l.epoch() == e0 + 1 && now(l, 100, 0, kStorage) == 0 && now(l, 100, 0x2000, kOther + 0x100000) != 0,
          "one storage more than tracked: everything forgotten, the new storage's birth recorded");
}

#ifdef KILN_TEST_CALLOC
void allocation_failure() {
    Ledger l;
    l.start();
    birth(l, 1, 0x500);
    const auto first = now(l, 1);
    const auto epoch = l.epoch();
    fail_allocation = true;
    birth(l, 2, 0x600, kOther);
    fail_allocation = false;
    check(first && now(l, 1) == first && l.epoch() == epoch, "allocation failure preserves unrelated incarnations");
    check(!now(l, 2, 0, kOther) && l.stats().unrecorded == 1, "the failed birth is counted and stays unenrolled");
    birth(l, 2, 0x600, kOther);
    check(now(l, 2, 0, kOther) > first, "a later birth can allocate and record again");
}
#endif

// Many ids, colliding homes, deletions in every order: the table answers exactly what was born and not retired.
void table() {
    Ledger l;
    l.start();
    std::map<uint32_t, uint32_t> want;
    // ids that share a home in the initial table
    std::vector<uint32_t> same;
    for (uint32_t id = 1; same.size() < 40; ++id)
        if (Ledger::home(id, Ledger::kInitialCap) == Ledger::home(1, Ledger::kInitialCap)) same.push_back(id);
    for (uint32_t id : same) birth(l, id, id * 16), want[id] = now(l, id);
    for (size_t i = 0; i < same.size(); i += 3) l.retiring(kStorage, same[i], same[i] * 16), want.erase(same[i]);
    bool ok = true;
    for (uint32_t id : same) ok &= want.count(id) ? now(l, id, id * 16) == want[id] : now(l, id) == 0;
    check(ok, "colliding ids: deletions keep every other id findable");
    // growth past the initial capacity, then shrink by retirement
    for (uint32_t id = 100000; id < 100000 + 3 * Ledger::kInitialCap; ++id) birth(l, id, id * 16), want[id] = now(l, id);
    ok = true;
    for (const auto& [id, s] : want) ok &= now(l, id, id * 16) == s;
    check(ok && l.stats().entries == want.size(), "the table grows and keeps every incarnation");
    for (uint32_t id = 100000; id < 100000 + 3 * Ledger::kInitialCap; id += 2) l.retiring(kStorage, id, id * 16), want.erase(id);
    ok = true;
    for (uint32_t id = 100000; id < 100000 + 3 * Ledger::kInitialCap; ++id) ok &= want.count(id) ? now(l, id) == want[id] : now(l, id) == 0;
    check(ok && l.stats().entries == want.size(), "after half retired: exactly the rest");
    // serials are unique across all of it
    std::map<uint32_t, int> seen;
    for (const auto& [id, s] : want) ok &= ++seen[s] == 1;
    check(ok, "no serial twice");
}

// Readers race a writer that keeps destroying and creating ids (some at the same record address). A reader's Enrolled
// answer must be an incarnation minted for that id and record, and an id's answers never go backwards.
void race() {
    Ledger l;
    l.start();
    constexpr uint32_t kIds = 512, kRounds = 40000;
    std::vector<std::atomic<uint32_t>> owner(kRounds * 2 + 8);  // serial -> the id it was minted for
    std::vector<std::atomic<uint64_t>> rec_of(kRounds * 2 + 8); // serial -> its record
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> enrolled{0}, wrong{0}, backwards{0};
    std::atomic<uint32_t> next{1};
    std::latch first_birth{1}, initial_reads{2};
    auto writer = [&] {
        for (uint32_t r = 0; r < kRounds; ++r) {
            const uint32_t id = 1000 + (r * 7919u) % kIds;
            const uint64_t record = 0x10000 + (r % 3) * 0x100 + id;  // the same address comes back for an id
            const uint32_t serial = next.load();
            // what inserted() will mint, published before it can be seen
            owner[serial].store(id);
            rec_of[serial].store(record);
            l.retiring(kStorage, id, record);
            birth(l, id, record);
            if (now(l, id, record) == serial) next.fetch_add(1);
            else wrong.fetch_add(1);
            if (r % 9973 == 0) {
                l.invalidate("race: lost");
            }
            // Round zero invalidates the table. Let both readers see the next birth
            // before racing, even when the writer gets the entire first time slice.
            if (r == 1) {
                first_birth.count_down();
                initial_reads.wait();
            }
        }
        stop.store(true);
    };
    auto reader = [&] {
        std::vector<uint32_t> last(kIds, 0);
        bool first = true;
        first_birth.wait();
        while (!stop.load()) {
            for (uint32_t i = 0; i < kIds; ++i) {
                uint32_t s = 0;
                const auto a = l.lookup(kStorage, 1000 + i, 0, &s);
                if (a != Answer::Enrolled) continue;
                enrolled.fetch_add(1);
                if (s >= owner.size() || owner[s].load() != 1000 + i) wrong.fetch_add(1);
                if (s < last[i]) backwards.fetch_add(1);
                last[i] = s;
                uint32_t s2 = 0;
                const uint64_t r = s < rec_of.size() ? rec_of[s].load() : 0;
                if (l.lookup(kStorage, 1000 + i, r ^ 1, &s2) == Answer::Enrolled) wrong.fetch_add(1);
            }
            if (first) {
                initial_reads.count_down();
                first = false;
            }
        }
    };
    std::thread w(writer), r1(reader), r2(reader);
    w.join();
    r1.join();
    r2.join();
    check(wrong.load() == 0, "race: never another id's incarnation, never another record's (" + std::to_string(wrong.load()) + ")");
    check(backwards.load() == 0, "race: an id's incarnation never goes backwards");
    check(enrolled.load() > 0, "race: readers saw incarnations (" + std::to_string(enrolled.load()) + ")");
}

}  // namespace

int main() {
    basics();
    serial_end();
    storages();
#ifdef KILN_TEST_CALLOC
    allocation_failure();
#endif
    table();
    race();
    std::printf("lifetime: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
