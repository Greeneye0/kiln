// SPDX-License-Identifier: MIT
// kiln.hooks' read_original and code_state: the exe file's code, and a record of exactly what Kiln's own detours and
// patches wrote over it. Kiln's writers of game code (hooks.cpp: patch, unpatch, write, revoke_owner; hooks_chain.cpp:
// install, revoke, revoke_owner, sweep) hold lock() while they read the old bytes, write and record what they wrote.
// Lock order: the chain or patch mutex, then this one. code_state takes only this one, and holds it for two guarded
// copies of the live bytes and the comparison: no callback, no log, no wait. hooks.json's foreignBefore and
// foreignOver are never used here.
// The same registry keeps the code ranges Kiln's own services protect for their engine calls (kiln.internal.hooks,
// ../hooks_protect_internal.h): every writer above asks protected_overlap_locked() under lock(), before it reads the old
// bytes or writes, and protect() checks that the ranges are still ORIGINAL, with no detour or patch recorded over them,
// under the same lock. An install and a protect that race therefore come in one order: the install lands and protect
// sees it, or protect lands and the install is refused. The undo paths (unpatch, revoke, revoke_owner) are not checked:
// they only touch bytes that have a record, and a range with a record is never protected.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <limits>
#include <mutex>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "../hooks_protect_internal.h"
#include "services/kiln_hooks.h"

namespace kiln::hooks::code {

#ifdef KILN_HOOKS_TEST_LOCK_PROBE
// Host tests only (hooks_v2_test.cpp; never defined for kiln-core): called by lock() before it takes the mutex, so a
// test that holds the lock knows the thread it watches has reached it and waits, instead of sleeping and hoping it has.
void test_lock_probe();
#endif
struct Image {
    uintptr_t base;
    size_t size;
    uintptr_t text;
    size_t text_size;
    bool (*file)(uintptr_t, uint8_t*, size_t);
    bool (*live)(uintptr_t, uint8_t*, size_t);
};
inline bool valid_range(const Image& image, uintptr_t address, size_t size) {
    // Subtraction-based bounds checks also refuse wraparound in malformed image metadata. The size limit comes first:
    // both members check the range before they allocate or read anything sized by it.
    const auto max = std::numeric_limits<uintptr_t>::max();
    return size && size <= KILN_HOOKS_CODE_RANGE_MAX && image.base && image.size <= max - image.base &&
        image.text >= image.base && image.text - image.base <= image.size &&
        image.text_size <= image.size - (image.text - image.base) && address >= image.text &&
        address - image.text < image.text_size && size <= image.text_size - (address - image.text);
}
inline KilnResult read_original(const Image& image, uintptr_t address, void* out, size_t size) {
    if (!out || !valid_range(image, address, size)) return KILN_ERR_INVALID_ARGUMENT;
    // Stage the whole copy: a short/unavailable file reader must not publish a partial result.
    std::vector<uint8_t> bytes(size);
    if (!image.file || !image.file(address, bytes.data(), size)) return KILN_ERR_UNAVAILABLE;
    std::memcpy(out, bytes.data(), size);
    return KILN_OK;
}

// File and live bytes from the same guarded read that produced FOREIGN. Only populated by the internal diagnostic.
struct ConflictSample {
    uintptr_t first = 0;
    std::vector<uint8_t> file, live;
};

// What protect() found, for the caller's log line.
struct ProtectOutcome {
    size_t added = 0, added_bytes = 0;  // ranges (and their bytes) newly protected
    uint32_t state = KILN_CODE_ORIGINAL; // KILN_ERR_UNAVAILABLE: the state of the first range that is not ORIGINAL
    uintptr_t address = 0;               // ... and its address (0 when no range was the reason)
    bool full = false;                   // KILN_ERR_UNAVAILABLE: the process-wide bounds would be passed
};

class Registry {
public:
    // A code range a Kiln service protects for an engine call (kiln.internal.hooks).
    struct Protection {
        uint64_t owner;
        uintptr_t address;
        size_t size;
        std::string reason;
        // Refusals of Kiln writers over this range, per requesting owner, for kiln.log's rate limit (under lock()): the
        // first 8 requesters count on their own, later ones share `others`.
        struct Requester {
            uint64_t owner = 0;
            uint64_t refused = 0;  // 0: a free slot
        };
        std::array<Requester, 8> requesters{};
        uint64_t others = 0;
    };
private:
    struct Replacement {
        uint64_t token;
        uintptr_t address;
        std::vector<uint8_t> original, installed;
        bool continuation;
    };
    std::mutex mutex_;
    std::vector<Replacement> replacements_;
    uint64_t next_token_ = 1;
    std::atomic<uint64_t> generation_{1};
    // Moves only when a record is added or removed (add_locked, remove_locked) or a patch's bytes go back, before the
    // writer changes the bytes: code_changes() below. generation_ also moves for observations, which a hosted runtime must not refetch for.
    std::atomic<uint64_t> changes_{1};
    // Only the last range asked about is kept, so a query for another range moves the generation (kiln_hooks.h says
    // so). A map of every range callers ever asked about would grow for the life of the process.
    uintptr_t observed_address_ = 0;
    size_t observed_size_ = 0;
    uint32_t observed_state_ = KILN_CODE_UNKNOWN;
    bool observed_readable_ = false;
    std::vector<uint8_t> observed_;
    std::vector<Protection> protections_;
    size_t protected_bytes_ = 0;

public:
    // A place a patch group holds (hooks.cpp): no other patch, group or new detour may take it, on or off.
    struct Reservation {
        uint64_t token;  // one per group: all of its places
        uintptr_t address;
        size_t size;
        std::string holder;  // the owner's name
        KilnOwner replacement = 0;  // this candidate alone may reuse a paused owner's reservation
    };

    // A call of the game that mods wrap by name (hooks_chain.h install_call): a patch or a patch group over it would
    // silently stop every wrapper, so those writers refuse it. New detours may still take it (they chain).
    struct WrappedCall {
        uintptr_t address;
        std::string who;  // the wrappers' owners
    };

private:
    std::vector<Reservation> reservations_;
    std::vector<WrappedCall> wrapped_calls_;

    // [a, a + n) and [b, b + m) share a byte (n, m nonzero); never forms a + n or b + m, so no wraparound.
    static bool overlaps(uintptr_t a, size_t n, uintptr_t b, size_t m) { return a >= b ? a - b < m : b - a < n; }
    // lock() held: a Kiln detour or patch is recorded over some byte of [address, address + size).
    bool recorded_locked(uintptr_t address, size_t size) const {
        for (const Replacement& x : replacements_)
            if (!x.installed.empty() && overlaps(address, size, x.address, x.installed.size())) return true;
        return false;
    }

    uint32_t classify(uintptr_t address, const uint8_t* file, const uint8_t* live, size_t size, uintptr_t* first_foreign = nullptr) const {
        bool managed = false, foreign = false;
        for (size_t i = 0; i < size; ++i) {
            if (live[i] == file[i]) continue;
            const uintptr_t at = address + i;
            uint8_t value = live[i];
            // Unwind overlapping managed layers, newest first. An entry's range alone cannot bless foreign bytes
            // written over it, or a foreign prologue that Kiln's trampoline merely chained over.
            for (auto it = replacements_.rbegin(); it != replacements_.rend(); ++it) {
                if (at < it->address || at - it->address >= it->installed.size()) continue;
                if (!it->continuation || it->original.size() != it->installed.size()) return KILN_CODE_UNKNOWN;
                const size_t offset = at - it->address;
                if (value != it->installed[offset]) break;
                value = it->original[offset];
            }
            if (value == file[i]) managed = true;
            else {
                if (!foreign && first_foreign) *first_foreign = at;
                foreign = true;
            }
        }
        return foreign ? KILN_CODE_FOREIGN : managed ? KILN_CODE_MANAGED : KILN_CODE_ORIGINAL;
    }
public:
    auto lock() {
#ifdef KILN_HOOKS_TEST_LOCK_PROBE
        test_lock_probe();
#endif
        return std::unique_lock(mutex_);
    }
    // Writers call these ONLY while holding lock(), including the physical write. Prepare all allocations before
    // changing code. Tokens are never reused; a detour's fact lives as long as its bytes are over the function (mostly the
    // process: hooks_chain.cpp take_off).
    // A writer records a change BEFORE it writes the bytes, and removes the record BEFORE it writes the old bytes back
    // (both moves changes_ first): a hosted runtime that copied live bytes and then sees changes_ unmoved knows the list
    // it holds covers every byte it copied (code_changes() below).
    uint64_t add_locked(uintptr_t address, const std::vector<uint8_t>& original,
                        const std::vector<uint8_t>& installed, bool continuation) {
        const auto token = next_token_++;
        replacements_.push_back({token, address, original, installed, continuation});
        touch_locked();
        changes_moved_locked();
        return token;
    }
    void remove_locked(uint64_t token) {
        const auto it = std::find_if(replacements_.begin(), replacements_.end(),
                                    [=](const auto& r) { return r.token == token; });
        if (it != replacements_.end()) {
            replacements_.erase(it);
            touch_locked();
            changes_moved_locked();
        }
    }
    // lock() held: whether a Kiln detour or patch is recorded over some byte of [address, address + size).
    bool recorded_over_locked(uintptr_t address, size_t size) const { return recorded_locked(address, size); }
    // The same without the record `own` (0: none is left out), for a writer whose own change is there.
    bool other_record_over_locked(uintptr_t address, size_t size, uint64_t own) const {
        for (const Replacement& x : replacements_)
            if (x.token != own && !x.installed.empty() && overlaps(address, size, x.address, x.installed.size())) return true;
        return false;
    }
    // Patch groups' places (lock() held). reserve_locked adds one place of the group `token` (new_token_locked()).
    uint64_t new_token_locked() { return next_token_++; }
    void reserve_locked(uint64_t token, uintptr_t address, size_t size, const std::string& holder) {
        reservations_.push_back({token, address, size, holder});
    }
    void release_reservations_locked(uint64_t token) {
        reservations_.erase(std::remove_if(reservations_.begin(), reservations_.end(),
                                           [=](const Reservation& r) { return r.token == token; }),
                            reservations_.end());
    }
    void allow_replacement_locked(uint64_t token, KilnOwner replacement) {
        for (Reservation& r : reservations_)
            if (r.token == token) r.replacement = replacement;
    }
    const Reservation* reserved_overlap_locked(uintptr_t address, size_t size, KilnOwner writer = 0) const {
        if (!size) return nullptr;
        for (const Reservation& r : reservations_)
            if ((!writer || writer != r.replacement) && overlaps(address, size, r.address, r.size)) return &r;
        return nullptr;
    }
    // Wrapped calls (lock() held). A call's five bytes are listed while it has a wrapper.
    void wrap_call_locked(uintptr_t address, const std::string& who) {
        for (WrappedCall& w : wrapped_calls_)
            if (w.address == address) {
                w.who = who;
                return;
            }
        wrapped_calls_.push_back({address, who});
    }
    void unwrap_call_locked(uintptr_t address) {
        wrapped_calls_.erase(std::remove_if(wrapped_calls_.begin(), wrapped_calls_.end(),
                                            [=](const WrappedCall& w) { return w.address == address; }),
                             wrapped_calls_.end());
    }
    const WrappedCall* wrapped_overlap_locked(uintptr_t address, size_t size) const {
        if (!size) return nullptr;
        for (const WrappedCall& w : wrapped_calls_)
            if (overlaps(address, size, w.address, 5)) return &w;
        return nullptr;
    }
    // lock() held: how many bytes the Kiln detour or patch recorded at exactly `address` writes (the longest when
    // several are; 0: none). kiln.gate.functions' overlap refusal uses it for hooks already installed.
    size_t installed_len_at_locked(uintptr_t address) const {
        size_t n = 0;
        for (const Replacement& x : replacements_)
            if (x.address == address && x.installed.size() > n) n = x.installed.size();
        return n;
    }
    // The fence keeps the writer's bytes after the move for a reader on another thread (changes() fences too).
    void changes_moved_locked() {
        changes_.fetch_add(1, std::memory_order_relaxed);
        std::atomic_thread_fence(std::memory_order_seq_cst);
    }
    void touch_locked() { generation_.fetch_add(1, std::memory_order_relaxed); }
    // Diagnostics only (hooks_foreign.h; lock() held): the offset of the first byte of [address, address + size) that
    // differs from the file's and is not Kiln's own doing, or `size` when every difference is. A byte is Kiln's own doing
    // when unwinding the detours and patches recorded over it (newest first, as classify does) gives the file's byte back;
    // an unknown or incomplete record cannot explain a byte, so it must not hide a foreign patch overlapping it.
    // A neighbouring call-site hook (the game's `call` at X, Kiln's detour at X + 5) leaves no foreign byte at X.
    size_t first_foreign_locked(uintptr_t address, const uint8_t* file, const uint8_t* live, size_t size) const {
        for (size_t i = 0; i < size; ++i) {
            if (live[i] == file[i]) continue;
            const uintptr_t at = address + i;
            uint8_t value = live[i];
            for (auto it = replacements_.rbegin(); it != replacements_.rend(); ++it) {
                if (at < it->address || at - it->address >= it->installed.size()) continue;
                if (!it->continuation || it->original.size() != it->installed.size()) return i;
                const size_t offset = at - it->address;
                if (value != it->installed[offset]) break;
                value = it->original[offset];
            }
            if (value != file[i]) return i;
        }
        return size;
    }
    // Dispatch cannot take a mutex. Disabling a faulted link changes no physical replacement facts; it only
    // invalidates cached ownership observations. Its later sweep publishes the new chain under lock().
    void note_chain_fault() { generation_.fetch_add(1, std::memory_order_relaxed); }

    KilnResult code_state(const Image& image, uintptr_t address, size_t size, uint32_t* state, uint64_t* generation,
                          ConflictSample* conflict = nullptr) {
        if (!state || !generation || !valid_range(image, address, size)) return KILN_ERR_INVALID_ARGUMENT;
        std::vector<uint8_t> file(size), live(size), second(size);
        if (!image.file || !image.file(address, file.data(), size)) return KILN_ERR_UNAVAILABLE;
        auto guard = lock();
        const bool readable = image.live && image.live(address, live.data(), size) &&
            image.live(address, second.data(), size) && live == second;
        uintptr_t changed = 0;
        const uint32_t result = readable ? classify(address, file.data(), live.data(), size, conflict ? &changed : nullptr)
                                         : KILN_CODE_UNKNOWN;
        if (conflict) {
            *conflict = {};
            if (result == KILN_CODE_FOREIGN) *conflict = {changed, std::move(file), live};
        }
        if (observed_address_ != address || observed_size_ != size || observed_readable_ != readable ||
            observed_state_ != result || (readable && observed_ != live)) touch_locked();
        observed_address_ = address;
        observed_size_ = size;
        observed_readable_ = readable;
        observed_state_ = result;
        if (readable) observed_ = std::move(live);
        else observed_.clear();
        *state = result;
        *generation = generation_.load(std::memory_order_relaxed);
        return KILN_OK;
    }

    // ---- Kiln's own changes, for a hosted runtime that reads the exe file's code (OriginalCodeApi v3) ----
    // The number that moves before a writer changes or puts back bytes it records (add_locked, remove_locked). Any
    // thread, no lock: ShroudForge asks it after every copy of live code it compares (fork abi/runtime_host.h).
    uint64_t changes() const {
        std::atomic_thread_fence(std::memory_order_seq_cst);  // after the caller's copy of the live bytes
        return changes_.load(std::memory_order_seq_cst);
    }
    // The changes Kiln's records leave in the image's .text now, as the fork's abi/runtime_host.h code_changes list:
    // records `uint32 rva, uint32 size, original[size], installed[size]` (little-endian, rva from image.base), sorted,
    // not overlapping. Written to `out` only when `capacity` holds all of it; returns the bytes it takes. *generation:
    // changes() of this list. The records are copied under lock(), so a change a writer is making is finished first.
    // One listed change is one Kiln change, judged whole by ShroudForge (it reads it as the file's bytes only when all
    // of it holds Kiln's bytes over the file's): records that overlap make one change together, neighbours that only
    // touch stay apart. Per byte, the records over it are unwound newest first as classify() does: installed is the
    // newest record's byte, original the oldest's, and every older record's installed byte must be the newer one's
    // original. A byte Kiln's records leave as it was stays inside its change (original equal to installed), so ShroudForge
    // never sees part of a Kiln jump next to file bytes. A change is left out whole when one of its bytes cannot be
    // explained (something wrote between two records, or a record is no continuation or its sizes differ: classify()
    // cannot explain it either) or lies outside .text (a hook in an opened module).
    size_t code_changes(const Image& image, uint8_t* out, size_t capacity, uint64_t* generation) {
        std::vector<Replacement> records;
        uint64_t seen = 0;
        {
            auto guard = lock();
            records = replacements_;
            seen = changes_.load(std::memory_order_seq_cst);
        }
        if (generation) *generation = seen;
        // The changes: the records' spans, overlapping ones merged (a merged span has no gap).
        struct Span {
            uintptr_t begin, end;
        };
        std::vector<Span> spans;
        for (const Replacement& r : records)
            if (!r.installed.empty()) spans.push_back({r.address, r.address + r.installed.size()});
        std::sort(spans.begin(), spans.end(), [](const Span& a, const Span& b) { return a.begin < b.begin; });
        std::vector<Span> changes;
        for (const Span& sp : spans) {
            if (!changes.empty() && sp.begin < changes.back().end) changes.back().end = (std::max)(changes.back().end, sp.end);
            else changes.push_back(sp);
        }
        std::vector<uint8_t> list, original, installed;
        for (const Span& c : changes) {
            original.clear();
            installed.clear();
            bool known = true;
            for (uintptr_t at = c.begin; at < c.end && known; ++at) {
                if (!valid_range(image, at, 1) || at - image.base > std::numeric_limits<uint32_t>::max()) {
                    known = false;
                    break;
                }
                bool first = true;
                uint8_t top = 0, value = 0;
                for (auto it = records.rbegin(); it != records.rend(); ++it) {
                    if (at < it->address || at - it->address >= it->installed.size()) continue;
                    if (!it->continuation || it->original.size() != it->installed.size()) { known = false; break; }
                    const size_t offset = at - it->address;
                    if (first) {
                        top = value = it->installed[offset], first = false;
                    } else if (value != it->installed[offset]) {
                        known = false;
                        break;
                    }
                    value = it->original[offset];
                }
                if (first) known = false;  // not reached: a merged span has no gap
                original.push_back(value);
                installed.push_back(top);
            }
            if (!known) continue;
            const auto rva = static_cast<uint32_t>(c.begin - image.base);
            const auto size = static_cast<uint32_t>(c.end - c.begin);
            for (const uint32_t v : {rva, size})
                for (int k = 0; k < 4; ++k) list.push_back(static_cast<uint8_t>(v >> (8 * k)));
            list.insert(list.end(), original.begin(), original.end());
            list.insert(list.end(), installed.begin(), installed.end());
        }
        if (out && list.size() <= capacity) std::copy(list.begin(), list.end(), out);
        return list.size();
    }

    // ---- protected ranges (kiln.internal.hooks, ../hooks_protect_internal.h) ----
    // Writers call this ONLY while holding lock(), before they read the old bytes or write: the protection that
    // [address, address + size) overlaps, or nullptr. Adjacent ranges do not overlap; size 0 overlaps nothing.
    Protection* protected_overlap_locked(uintptr_t address, size_t size) {
        if (!size) return nullptr;
        for (Protection& p : protections_)
            if (overlaps(address, size, p.address, p.size)) return &p;
        return nullptr;
    }
    // A writer refused over `p` (lock() held): how many times `requester` has been refused over it, this one included.
    static uint64_t count_refusal_locked(Protection& p, uint64_t requester) {
        for (auto& r : p.requesters)
            if (r.refused && r.owner == requester) return ++r.refused;
        for (auto& r : p.requesters)
            if (!r.refused) {
                r.owner = requester;
                return r.refused = 1;
            }
        return ++p.others;
    }
    // Writers log the 1st, 2nd, 4th, 8th, ... refusal of one requester over one protected range: a mod that retries a
    // refused hook every tick cannot flood kiln.log.
    static bool log_refusal(uint64_t count) { return count && !(count & (count - 1)); }
    // The tail of a logged refusal from the 2nd one on (empty for the 1st).
    static std::string refusal_tail(uint64_t count) {
        return count > 1 ? " [refusal " + std::to_string(count) + " of this owner over this range; logged at 1, 2, 4, 8, ...]"
                         : std::string();
    }

    // protect_code_ranges (the rules are in hooks_protect_internal.h). Every range is checked ORIGINAL under lock(),
    // with the live bytes read twice as code_state does, and with no Kiln detour or patch recorded over it; then all of
    // them are protected, or none. `alive` is asked under lock() too, and release_owner() takes it: an owner retiring
    // meanwhile either finds these ranges or this call finds the owner gone. Ranges this owner already protects are not
    // added again. It moves no generation (no code changes).
    KilnResult protect(const Image& image, uint64_t owner, const KilnCodeRange* requested, size_t n, std::string_view reason,
                       bool (*alive)(uint64_t), ProtectOutcome* out = nullptr) {
        ProtectOutcome o;
        const auto done = [&](KilnResult rc) {
            if (out) *out = o;
            return rc;
        };
        if (!owner || !requested || n == 0 || n > KILN_HOOKS_PROTECT_MAX_PER_CALL || reason.empty() ||
            reason.size() > KILN_HOOKS_PROTECT_REASON_MAX || !alive)
            return done(KILN_ERR_INVALID_ARGUMENT);
        // One copy of the caller's ranges: the checks, the reads and the protection all use the same values.
        std::array<KilnCodeRange, KILN_HOOKS_PROTECT_MAX_PER_CALL> copy{};
        std::copy_n(requested, n, copy.begin());
        const KilnCodeRange* const ranges = copy.data();
        size_t total = 0;
        for (size_t i = 0; i < n; ++i) {
            if (!valid_range(image, ranges[i].address, ranges[i].size) ||
                ranges[i].size > KILN_HOOKS_CODE_RANGE_MAX - total)
                return done(KILN_ERR_INVALID_ARGUMENT);
            total += ranges[i].size;
        }
        // Everything that allocates, and the file's bytes (never patched), before the lock.
        std::vector<uint8_t> file(total), live(total), second(total);
        for (size_t i = 0, at = 0; i < n; at += ranges[i].size, ++i)
            if (!image.file || !image.file(ranges[i].address, file.data() + at, ranges[i].size))
                return done(KILN_ERR_UNAVAILABLE);
        std::vector<Protection> fresh;
        fresh.reserve(n);
        for (size_t i = 0; i < n; ++i) fresh.push_back({owner, ranges[i].address, ranges[i].size, std::string(reason)});
        std::vector<bool> keep(n, false);
        auto guard = lock();
        if (!alive(owner)) return done(KILN_ERR_REVOKED);
        size_t kept = 0, kept_bytes = 0;
        for (size_t i = 0, at = 0; i < n; at += ranges[i].size, ++i) {
            const KilnCodeRange& r = ranges[i];
            const bool readable = image.live && image.live(r.address, live.data() + at, r.size) &&
                image.live(r.address, second.data() + at, r.size) &&
                !std::memcmp(live.data() + at, second.data() + at, r.size);
            uint32_t state = readable ? classify(r.address, file.data() + at, live.data() + at, r.size) : KILN_CODE_UNKNOWN;
            // A Kiln detour or patch recorded over the range counts even when the live bytes are the file's (a patch that
            // put the original back over another one): unpatch, revoke and revoke_owner are not checked, and undoing it
            // would change the code.
            // A patch group's place counts too: turning the group on would write over a protected range.
            if (state == KILN_CODE_ORIGINAL &&
                (recorded_locked(r.address, r.size) || reserved_overlap_locked(r.address, r.size)))
                state = KILN_CODE_MANAGED;
            if (state != KILN_CODE_ORIGINAL) {
                o.state = state;
                o.address = r.address;
                return done(KILN_ERR_UNAVAILABLE);
            }
            const auto same = [&](const Protection& p) { return p.owner == owner && p.address == r.address && p.size == r.size; };
            bool known = std::any_of(protections_.begin(), protections_.end(), same);
            for (size_t j = 0; j < i && !known; ++j) known = keep[j] && same(fresh[j]);
            if (known) continue;
            keep[i] = true;
            ++kept;
            kept_bytes += r.size;
        }
        if (kept > KILN_HOOKS_PROTECT_MAX_RANGES - protections_.size() ||
            kept_bytes > KILN_HOOKS_PROTECT_MAX_BYTES - protected_bytes_) {
            o.full = true;
            return done(KILN_ERR_UNAVAILABLE);
        }
        protections_.reserve(protections_.size() + kept);  // the only allocation under the lock; nothing changed yet
        for (size_t i = 0; i < n; ++i)
            if (keep[i]) protections_.push_back(std::move(fresh[i]));
        protected_bytes_ += kept_bytes;
        o.added = kept;
        o.added_bytes = kept_bytes;
        return done(KILN_OK);
    }

    // The owner retired: its protections go. Returns how many.
    size_t release_owner(uint64_t owner) {
        auto guard = lock();
        size_t released = 0;
        for (auto it = protections_.begin(); it != protections_.end();) {
            if (it->owner != owner) { ++it; continue; }
            protected_bytes_ -= it->size;
            it = protections_.erase(it);
            ++released;
        }
        return released;
    }

    size_t protected_count() {
        auto guard = lock();
        return protections_.size();
    }
    size_t protected_bytes() {
        auto guard = lock();
        return protected_bytes_;
    }
};
inline Registry& registry() {
    static auto& instance = *new Registry; // same lifetime as the registry's detours
    return instance;
}
} // namespace kiln::hooks::code
