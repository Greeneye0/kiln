// SPDX-License-Identifier: MIT
// kiln.stations' live crafting-stock overlay (0.2.0-dev.32.3, cstock-live step 1): the logic without game memory, for
// basestock.cpp (the game side) and the host test tests/basestock_test.cpp. Evidence: out/research/rcstock/ANSWER.md and
// docs/re/stations.md section 16.1.
//
// The game rebuilds each base's crafting-stock list (list A: the ids of every entity whose archetype holds
// InventoryCraftingStock, placed by position through AddToBaseStock) every frame, and every reader takes that list as it
// stands. A template's crafting stock set after boot (kiln.internal.basestock) is applied there, right after the rebuild:
//  - plan(): per world, a value makes an overlay entry only when it differs from the world's own component (the template
//    info's component set): a template that holds it and is set false goes to `remove`, one that lacks it and is set true to
//    `add`; every other value (unchanged, or a template the world does not have) makes none;
//  - run(): the pass after the rebuild. Each base's list A loses the entities of `remove` templates (compact(), in place,
//    the order kept); the base's own count after that is the game's (Mark::game). Then each cached entity of an `add`
//    template that is still alive with that template and not listed yet goes through the game's AddToBaseStock: it lands
//    in the base whose zone holds it (0x1f: none), after the game's entries; AddToBaseStock never checks for a duplicate,
//    so the pass does. A list that cannot grow (0x27) ends the pass as it ends the game's rebuild. An add that leaves a list
//    longer than kMaxList (4096, the craft adapter's limit) is taken back: the overlay never makes a list Kiln's own
//    payment would leave to the game;
//  - one placed container (since 1.0): a value by entity goes before its template's, both ways, in the same pass;
//  - guard_count(): the area deposit reads every entry's InventoryCraftingStock without a null check, so its view of a list
//    the pass added to is cut back to the game's entries (Kiln's come last). A container the overlay adds takes no area
//    deposits, unless it is a placed one that was given them: those stand first among Kiln's entries, inside the view, and
//    the two reads of the deposit's loop are answered for them (basestock.cpp).
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <map>
#include <utility>
#include <vector>

#include "basestock_internal.h"
#include "kiln_api.h"
#include "services/kiln_hooks.h"

namespace kitems::basestock {

constexpr uint64_t kMaxList = 4096;   // stations_logic.h kMaxCraftStock: a longer list A is left to the game by Kiln's payment
constexpr uint64_t kCacheEvery = 30;  // steps between rebuilds of the added templates' entity cache (about 0.5 s)
constexpr uint32_t kMaxValues = 1024; // templates holding a value at once (the storage registry has some 600 entries)
constexpr uint32_t kMaxBases = 16;    // KILN_STATIONS_MAX_BASES, the game's own limit
constexpr uint32_t kMaxPlaced = 4096; // placed containers with a value of their own (since 1.0)
constexpr uint32_t kMaxCached = 8192; // entities of added templates one world's cache holds
constexpr size_t kRecordSize = 0x40;  // the collector's record AddToBaseStock reads: u32 id, pad, CurrentTransform (56 bytes)
constexpr uint32_t kComponentBits = 640;  // the template info's component set: 0x50 bytes
// AddToBaseStock's error byte
constexpr uint8_t kAdded = 0, kNoBase = 0x1f, kListFull = 0x27;

struct Guid {
    uint8_t b[16];
};
inline bool operator==(const Guid& a, const Guid& b) { return std::memcmp(a.b, b.b, 16) == 0; }
inline bool operator<(const Guid& a, const Guid& b) { return std::memcmp(a.b, b.b, 16) < 0; }
inline bool guid_zero(const Guid& g) {
    for (uint8_t x : g.b)
        if (x) return false;
    return true;
}

// ---- kiln.internal.basestock's values: per template, the effective crafting stock (0 / 1) ----
class Values {
public:
    explicit Values(uint32_t capacity = kMaxValues) : capacity_(capacity) {}
    // -1 drops the template's value; an unchanged value changes nothing (the version stays)
    KilnResult set(const Guid& g, int32_t value) {
        if (guid_zero(g) || value < -1 || value > 1) return KILN_ERR_INVALID_ARGUMENT;
        const auto it = m_.find(g);
        if (value < 0) {
            if (it == m_.end()) return KILN_OK;
            m_.erase(it);
            ++version_;
            return KILN_OK;
        }
        if (it != m_.end()) {
            if (it->second != value) it->second = static_cast<int8_t>(value), ++version_;
            return KILN_OK;
        }
        if (m_.size() >= capacity_) return KILN_ERR_BUFFER_TOO_SMALL;
        m_.emplace(g, static_cast<int8_t>(value));
        ++version_;
        return KILN_OK;
    }
    void clear() {
        if (m_.empty()) return;
        m_.clear();
        ++version_;
    }
    uint64_t version() const { return version_; }
    size_t size() const { return m_.size(); }
    int32_t value(const Guid& g) const {
        const auto it = m_.find(g);
        return it == m_.end() ? -1 : it->second;
    }
    std::vector<std::pair<Guid, int8_t>> list() const { return {m_.begin(), m_.end()}; }  // sorted by the GUID's bytes

private:
    std::map<Guid, int8_t> m_;
    uint32_t capacity_;
    uint64_t version_ = 0;
};

// ---- one placed container's own values (since 1.0), by entity: they go before its template's ----
struct Placed {
    int8_t stock = -1;    // crafting stock: -1 as its template, 0 no, 1 yes
    int8_t deposit = -1;  // the area deposit: the same
    uint32_t incarnation = 0;
};
class PlacedValues {
public:
    explicit PlacedValues(uint32_t capacity = kMaxPlaced) : capacity_(capacity) {}
    KilnResult set(uint32_t entity, int32_t stock, int32_t deposit, uint32_t incarnation = 0) {
        if (!entity || stock < -1 || stock > 1 || deposit < -1 || deposit > 1) return KILN_ERR_INVALID_ARGUMENT;
        const Placed now{static_cast<int8_t>(stock), static_cast<int8_t>(deposit), incarnation};
        const auto it = m_.find(entity);
        if (stock < 0 && deposit < 0) {
            if (it != m_.end()) m_.erase(it), ++version_;
            return KILN_OK;
        }
        if (it != m_.end()) {
            if (it->second.stock != now.stock || it->second.deposit != now.deposit || it->second.incarnation != incarnation)
                it->second = now, ++version_;
            return KILN_OK;
        }
        if (m_.size() >= capacity_) return KILN_ERR_BUFFER_TOO_SMALL;
        m_.emplace(entity, now);
        ++version_;
        return KILN_OK;
    }
    void clear() {
        if (m_.empty()) return;
        m_.clear();
        ++version_;
    }
    template<class Current>
    void prune(Current current) {
        for (auto it = m_.begin(); it != m_.end();) {
            const uint32_t stamp = it->second.incarnation;
            const uint32_t now = stamp ? current(it->first) : 0;
            if (now && now != stamp) it = m_.erase(it), ++version_;
            else ++it;
        }
    }
    int32_t stock(uint32_t entity, uint32_t stamp = 0) const {
        const auto it = m_.find(entity);
        return it == m_.end() || (it->second.incarnation && it->second.incarnation != stamp) ? -1 : it->second.stock;
    }
    int32_t deposit(uint32_t entity, uint32_t stamp = 0) const {
        const auto it = m_.find(entity);
        return it == m_.end() || (it->second.incarnation && it->second.incarnation != stamp) ? -1 : it->second.deposit;
    }
    uint64_t version() const { return version_; }
    const std::map<uint32_t, Placed>& all() const { return m_; }

private:
    std::map<uint32_t, Placed> m_;
    uint32_t capacity_;
    uint64_t version_ = 0;
};

// ---- one world's overlay entries ----
// What a world's template says: found (the world has it), its template info, whether its component set holds
// InventoryCraftingStock (the bit the world's entities of it are created with).
struct Facts {
    bool found = false;
    uintptr_t info = 0;
    bool has = false;
};
struct Sets {
    std::vector<uintptr_t> add, remove;  // template infos, sorted and unique
    std::vector<Guid> add_guids, remove_guids;  // the same templates by GUID, sorted (step 3: the server's lists for its clients)
    std::vector<uint32_t> add_entities, remove_entities;  // placed containers with a value of their own, sorted
    std::vector<uint32_t> deposit_entities;               // placed containers given area deposits, sorted
    uint32_t unknown = 0;                // values of templates this world does not have
    uint32_t unchanged = 0;              // values equal to the world's own component (no entry)
    uint32_t refused = 0;                // templates made crafting stock while the area deposit's guard cannot go in
    bool empty() const { return add.empty() && remove.empty() && add_entities.empty() && remove_entities.empty(); }
    bool any_add() const { return !add.empty() || !add_entities.empty(); }
    bool any_remove() const { return !remove.empty() || !remove_entities.empty(); }
    static bool in(const std::vector<uint32_t>& v, uint32_t id) { return std::binary_search(v.begin(), v.end(), id); }
    // what counts for one entity of this template: its own value, else its template's
    bool takes_out(uint32_t id, uintptr_t t) const { return in(remove_entities, id) || (removes(t) && !in(add_entities, id)); }
    bool brings_in(uint32_t id, uintptr_t t) const { return t && !in(remove_entities, id) && (in(add_entities, id) || adds(t)); }
    bool adds(uintptr_t t) const { return t && std::binary_search(add.begin(), add.end(), t); }
    bool removes(uintptr_t t) const { return t && std::binary_search(remove.begin(), remove.end(), t); }
};
inline void sort_unique(std::vector<uintptr_t>* v) {
    std::sort(v->begin(), v->end());
    v->erase(std::unique(v->begin(), v->end()), v->end());
}
// resolve(guid) -> Facts, for this world. adds: the area deposit's guard can go in (else an add entry is refused, counted)
template <class Resolve>
Sets plan(const std::vector<std::pair<Guid, int8_t>>& values, Resolve resolve, bool adds = true) {
    Sets s;
    for (const auto& [g, v] : values) {
        if (v < 0) continue;
        const Facts f = resolve(g);
        if (!f.found || !f.info) {
            ++s.unknown;
            continue;
        }
        if ((v != 0) == f.has) {
            ++s.unchanged;
            continue;
        }
        if (v && !adds) {
            ++s.refused;
            continue;
        }
        (v ? s.add : s.remove).push_back(f.info);
        (v ? s.add_guids : s.remove_guids).push_back(g);
    }
    sort_unique(&s.add);
    sort_unique(&s.remove);
    for (auto* v : {&s.add_guids, &s.remove_guids}) {
        std::sort(v->begin(), v->end());
        v->erase(std::unique(v->begin(), v->end()), v->end());
    }
    return s;
}

// The placed containers' values into a world's sets. adds: as plan()'s.
inline void plan_placed(const std::map<uint32_t, Placed>& placed, bool adds, Sets* s) {
    for (const auto& [entity, v] : placed) {  // by entity: the lists come out sorted
        if (v.stock == 0) {
            s->remove_entities.push_back(entity);
            continue;
        }
        if (adds && v.deposit == 1) s->deposit_entities.push_back(entity);  // its template may have been made crafting stock too
        if (v.stock != 1) continue;
        if (!adds) {
            ++s->refused;
            continue;
        }
        s->add_entities.push_back(entity);
    }
}

// ---- step 3 (kiln:craftstock): a joined Kiln client's values from the server's lists ----
// The server sends the templates its world's overlay adds and takes out; the client plans them against its own world's
// templates (each world has its own template table), so a template its own start already made crafting stock makes no entry.
constexpr uint32_t kMaxListGuids = kMaxValues;  // GUIDs per list in one message (kiln_stations.h KILN_STATIONS_MAX_BASE_STOCK)
// add -> 1, remove -> 0, sorted and unique; a GUID in both lists is left out (*dropped counts them), as an all-zero one is.
inline std::vector<std::pair<Guid, int8_t>> remote_values(const std::vector<Guid>& add, const std::vector<Guid>& remove, uint32_t* dropped) {
    std::map<Guid, int8_t> m;
    std::vector<Guid> conflict;
    for (const Guid& g : add)
        if (!guid_zero(g)) m[g] = 1;
    for (const Guid& g : remove) {
        if (guid_zero(g)) continue;
        const auto it = m.find(g);
        if (it != m.end() && it->second == 1) conflict.push_back(g);
        else m[g] = 0;
    }
    std::sort(conflict.begin(), conflict.end());
    conflict.erase(std::unique(conflict.begin(), conflict.end()), conflict.end());
    for (const Guid& g : conflict) m.erase(g);
    if (dropped) *dropped = static_cast<uint32_t>(conflict.size());
    return {m.begin(), m.end()};
}

// ---- list A ----
// Drops, in place and in order, the ids whose template is a `remove` one, or that are taken out themselves; an id whose template cannot be read stays (the
// game listed it). Returns the new count.
template <class TemplateOf>
uint64_t compact(uint32_t* ids, uint64_t n, const Sets& s, TemplateOf template_of) {
    if (!s.any_remove()) return n;
    uint64_t w = 0;
    for (uint64_t r = 0; r < n; ++r) {
        const uint32_t id = ids[r];
        if (s.takes_out(id, s.remove.empty() ? 0 : template_of(id))) continue;
        if (w != r) ids[w] = id;
        ++w;
    }
    return w;
}
// An add that leaves a list longer than this is taken back (Kiln's craft adapter leaves a longer list to the game).
inline bool within_limit(uint64_t count_after) { return count_after <= kMaxList; }

// ---- the area deposit's guard ----
// One base's list A after the pass: where its ids are (the list may have grown into a new array), the count the area deposit
// may see (the game's own, and Kiln's placed containers that take deposits, right after them) and the count with all of
// Kiln's entries.
struct Mark {
    uint64_t list = 0, game = 0, total = 0;  // game: what the area deposit may see
};
// The count the area deposit may see of the view {ptr, count} BaseStockForPlayer handed it: a list the pass added to is cut
// back to the game's entries; any other view (the game's refusal, another module's list) is left as it is.
inline uint64_t guard_count(uint64_t ptr, uint64_t count, const Mark* marks, uint32_t n) {
    if (!ptr || !marks) return count;
    for (uint32_t i = 0; i < n; ++i)
        if (marks[i].list == ptr) return marks[i].total > marks[i].game ? std::min(count, marks[i].game) : count;
    return count;
}

// ---- the stand-down: code another module patched ----
// One dependency's code state as kiln.hooks' code_state answered it (rc, state).
struct Dep {
    const char* name;
    uint32_t state;
    KilnResult rc;
    bool guard = false;  // part of the area deposit's guard (BaseStockForPlayer, the deposit's call), not of the pass
};
// The first dependency whose live code is neither the exe file's nor kiln.hooks' own (another module's hook or patch, e.g.
// Cross-Base Storage's or Unified Tweaks Live's), or could not be read: -1 when there is none.
inline int first_refused(const Dep* deps, uint32_t n) {
    for (uint32_t i = 0; i < n; ++i)
        if (deps[i].rc != KILN_OK || (deps[i].state != KILN_CODE_ORIGINAL && deps[i].state != KILN_CODE_MANAGED))
            return static_cast<int>(i);
    return -1;
}
// Follow-up B (research section 4.3): only the guard's code refused (Unified Tweaks Live inside BaseStockForPlayer, another
// module at the deposit's call) keeps removals working and refuses adds; RebuildBaseStock or AddToBaseStock refused stands
// everything down. `first` names the dependency the verdict rests on (the first core one when the core is refused).
enum class Verdict : uint8_t { Ok, RemovalsOnly, StandDown };
struct CodeVerdict {
    Verdict verdict = Verdict::Ok;
    int first = -1;
};
inline CodeVerdict code_verdict(const Dep* deps, uint32_t n) {
    CodeVerdict v;
    for (uint32_t i = 0; i < n; ++i) {
        if (first_refused(&deps[i], 1) < 0) continue;
        if (!deps[i].guard) return {Verdict::StandDown, static_cast<int>(i)};
        if (v.verdict == Verdict::Ok) v = {Verdict::RemovalsOnly, static_cast<int>(i)};
    }
    return v;
}
// kiln.internal.basestock's status (basestock_internal.h) and what it allows: set() takes a value while the overlay can apply
// it (a drop always); a template made crafting stock applies only while the guard can go in; removals while the pass can run.
inline bool set_accepts(uint32_t status, int32_t value) {
    return value < 0 || (status != KILN_BASESTOCK_UNAVAILABLE && status != KILN_BASESTOCK_STOOD_DOWN);
}
inline bool adds_apply(uint32_t status) { return status == KILN_BASESTOCK_READY || status == KILN_BASESTOCK_ACTIVE; }
inline bool removals_apply(uint32_t status) { return adds_apply(status) || status == KILN_BASESTOCK_REMOVALS_ONLY; }

// ---- the checked code ranges, from the loaded image's own .pdata (0.2.0-dev.32.3 follow-up A) ----
// kiln.hooks' code-state check needs each range's length. They come from the image's RUNTIME_FUNCTION entries (the function's
// primary entry and the contiguous fragments whose unwind info chains back to it), not from numbers fixed for one build. The
// sigdb patterns of each function reach as far as the build's stations/<function>Reach symbol (since 0.2.0-dev.32.16; the
// end of the farthest pattern, basestock_sigdb_test.py): an extent shorter than that disagrees with the pattern. The area
// deposit's range is the AreaDepositStockRet pattern's own, stations/AreaDepositStockCall .. stations/AreaDepositStockEnd,
// with the hooked return inside it, and must lie inside one function.
struct RuntimeFunction {
    uint32_t begin, end, unwind;  // RVAs, as IMAGE_RUNTIME_FUNCTION_ENTRY
};
static_assert(sizeof(RuntimeFunction) == 12, "IMAGE_RUNTIME_FUNCTION_ENTRY");
constexpr uint8_t kUnwChainInfo = 0x4;   // UNW_FLAG_CHAININFO: the fragment continues the function its chained entry names
constexpr uint32_t kMaxFragments = 64;
// How far a function's patterns reach: its reach symbol minus its start, within what kiln.hooks checks at once.
inline bool pattern_reach(uintptr_t fn, uintptr_t end, uint32_t* reach) {
    if (!fn || !end || end <= fn || end - fn > KILN_HOOKS_CODE_RANGE_MAX) return false;
    *reach = static_cast<uint32_t>(end - fn);
    return true;
}
// The area deposit's checked call range [call, end): the hooked return lies inside it.
struct CallRange {
    uintptr_t at = 0;
    size_t size = 0;
};
inline bool deposit_range(uintptr_t call, uintptr_t ret, uintptr_t end, CallRange* out) {
    if (!call || !(call < ret && ret < end) || end - call > KILN_HOOKS_CODE_RANGE_MAX) return false;
    *out = {call, static_cast<size_t>(end - call)};
    return true;
}
struct Extent {
    bool ok = false;
    uint32_t size = 0;
    const char* why = nullptr;
};
// Img: uint32_t count(); bool entry(i, RuntimeFunction*); bool read(rva, void*, n). The table is sorted by begin.
// The index of the entry holding rva (begin <= rva < end), or -1.
template <class Img>
int64_t entry_at(const Img& img, uint32_t rva, RuntimeFunction* out) {
    uint32_t lo = 0, hi = img.count();
    while (lo < hi) {
        const uint32_t mid = lo + (hi - lo) / 2;
        RuntimeFunction e{};
        if (!img.entry(mid, &e)) return -1;
        if (e.end <= rva) lo = mid + 1;
        else if (e.begin > rva) hi = mid;
        else {
            *out = e;
            return mid;
        }
    }
    return -1;
}
// The primary entry's begin of a fragment (its chain followed), 0 when it cannot be read.
template <class Img>
uint32_t root_of(const Img& img, RuntimeFunction e) {
    for (uint32_t step = 0; step < 8; ++step) {
        if (e.unwind & 1u) {  // RUNTIME_FUNCTION_INDIRECT: the field names the entry whose unwind data this fragment uses
            if (!img.read(e.unwind & ~1u, &e, sizeof e)) return 0;
            continue;
        }
        uint8_t head[4] = {};
        if (!img.read(e.unwind, head, sizeof head)) return 0;
        if (!((head[0] >> 3) & kUnwChainInfo)) return e.begin;
        const uint32_t at = e.unwind + 4 + ((head[2] + 1u) & ~1u) * 2;
        if (!img.read(at, &e, sizeof e)) return 0;
    }
    return 0;
}
template <class Img>
Extent function_extent(const Img& img, uint32_t rva, uint32_t reach) {
    RuntimeFunction e{};
    const int64_t i = entry_at(img, rva, &e);
    if (i < 0 || e.begin != rva) return {false, 0, "no .pdata entry starts at the function"};
    if (root_of(img, e) != rva) return {false, 0, "the address is inside a function, not at its start (.pdata)"};
    uint32_t end = e.end;
    for (uint32_t j = static_cast<uint32_t>(i) + 1, n = 0; j < img.count() && n < kMaxFragments; ++j, ++n) {
        RuntimeFunction f{};
        if (!img.entry(j, &f) || f.begin != end || root_of(img, f) != rva) break;
        end = f.end;
    }
    const uint32_t size = end - rva;
    if (size < reach) return {false, size, "the function is shorter than its sigdb pattern reaches (.pdata)"};
    if (size > KILN_HOOKS_CODE_RANGE_MAX) return {false, size, "the function is longer than kiln.hooks checks at once (.pdata)"};
    return {true, size, nullptr};
}
// Every byte of [lo, hi) lies in fragments of one function.
template <class Img>
bool range_in_function(const Img& img, uint32_t lo, uint32_t hi) {
    if (hi <= lo) return false;
    RuntimeFunction e{};
    int64_t i = entry_at(img, lo, &e);
    if (i < 0) return false;
    const uint32_t root = root_of(img, e);
    if (!root) return false;
    for (uint32_t n = 0; e.end < hi; ++n) {
        RuntimeFunction f{};
        if (n >= kMaxFragments || !img.entry(static_cast<uint32_t>(++i), &f) || f.begin != e.end || root_of(img, f) != root) return false;
        e = f;
    }
    return true;
}

// ---- the entity cache's cadence: rebuilt when a set changed, and every kCacheEvery steps ----
inline bool cache_due(uint64_t step, uint64_t last, bool dirty) {
    return dirty || last == 0 || step < last || step - last >= kCacheEvery;
}

// ---- the pass after the game's rebuild ----
struct Pass {
    uint32_t removed = 0;     // ids taken off list A (templates taken out)
    uint32_t added = 0;       // ids appended (templates made crafting stock)
    uint32_t duplicates = 0;  // cached ids already listed (the game's own, or added before in this pass)
    uint32_t stale = 0;       // cached ids gone, or of a template no longer added
    uint32_t outside = 0;     // in no base (AddToBaseStock's 0x1f)
    uint32_t limited = 0;     // adds taken back: the list would pass kMaxList
    bool full = false;        // a list could not grow (0x27): the pass stopped there
    bool long_list = false;   // the game's own list of a base is longer than kMaxList
};
// Env: uint32_t bases(); bool list(i, uint32_t** ids, uint64_t* n); void set_count(i, n); void game_count(i, n) (the base's
// own count once its removals are done: the caller's marks if the pass stops on a fault); uintptr_t template_of(id);
// bool record(id, uint8_t rec[kRecordSize]); uint8_t add(const uint8_t* rec) (AddToBaseStock's error byte).
// marks: kMaxBases entries; *nmarks: the bases read. adds: the area deposit's guard is in (false: removals only, whatever
// the add set says: it may have been planned before the guard went off). deposits: the area deposit's two reads are answered
// for the placed containers that take deposits (false: none of Kiln's entries is in its view).
template <class Env>
Pass run(Env& env, const Sets& s, const std::vector<uint32_t>& cache, Mark* marks, uint32_t* nmarks, bool adds = true,
         bool deposits = false) {
    Pass p;
    *nmarks = 0;
    const uint32_t nb = std::min(env.bases(), kMaxBases);
    uint64_t game[kMaxBases] = {};
    std::vector<uint32_t> listed;
    for (uint32_t i = 0; i < nb; ++i) {
        uint32_t* ids = nullptr;
        uint64_t n = 0;
        if (!env.list(i, &ids, &n) || (n && !ids)) return p;  // unreadable: the game's lists stay as they are
        if (n > kMaxList) p.long_list = true;
        const uint64_t kept = compact(ids, n, s, [&](uint32_t id) { return env.template_of(id); });
        if (kept != n) {
            env.set_count(i, kept);
            p.removed += static_cast<uint32_t>(n - kept);
        }
        game[i] = kept;
        env.game_count(i, kept);
        if (adds && s.any_add()) listed.insert(listed.end(), ids, ids + kept);
    }
    if (adds && s.any_add() && !cache.empty()) {
        std::sort(listed.begin(), listed.end());
        uint8_t rec[kRecordSize];
        const auto bring = [&](uint32_t id) {  // false: a list is full, the pass stops
            const auto at = std::lower_bound(listed.begin(), listed.end(), id);
            if (at != listed.end() && *at == id) {
                ++p.duplicates;
                return true;
            }
            if (!s.brings_in(id, env.template_of(id)) || !env.record(id, rec)) {
                ++p.stale;
                return true;
            }
            uint64_t before[kMaxBases] = {};
            for (uint32_t i = 0; i < nb; ++i) {
                uint32_t* ids = nullptr;
                env.list(i, &ids, &before[i]);
            }
            const uint8_t err = env.add(rec);
            if (err == kListFull) {
                p.full = true;
                return false;
            }
            if (err != kAdded) {
                ++p.outside;
                return true;
            }
            bool kept = false;
            for (uint32_t i = 0; i < nb; ++i) {
                uint32_t* ids = nullptr;
                uint64_t n = 0;
                env.list(i, &ids, &n);
                if (n == before[i]) continue;
                if (within_limit(n)) {
                    kept = true;
                } else {
                    env.set_count(i, before[i]);  // taken back: the id went last
                    ++p.limited;
                }
                break;
            }
            if (!kept) return true;
            ++p.added;
            listed.insert(std::lower_bound(listed.begin(), listed.end(), id), id);
            return true;
        };
        const auto takes = [&](uint32_t id) { return deposits && Sets::in(s.deposit_entities, id); };
        bool room = true;
        if (deposits && !s.deposit_entities.empty()) {
            for (size_t i = 0; room && i < cache.size(); ++i)
                if (takes(cache[i])) room = bring(cache[i]);
            for (uint32_t i = 0; i < nb; ++i) {
                uint32_t* ids = nullptr;
                env.list(i, &ids, &game[i]);
            }
        }
        for (size_t i = 0; room && i < cache.size(); ++i)
            if (!takes(cache[i])) room = bring(cache[i]);
    }
    for (uint32_t i = 0; i < nb; ++i) {
        uint32_t* ids = nullptr;
        uint64_t n = 0;
        env.list(i, &ids, &n);
        marks[i] = Mark{reinterpret_cast<uint64_t>(ids), game[i], n};
    }
    *nmarks = nb;
    return p;
}

}  // namespace kitems::basestock
