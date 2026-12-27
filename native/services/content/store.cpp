// SPDX-License-Identifier: MIT
// gate: binder definitions (the layer store under the definitions kinds: slots, originals, bands, compare-before-write, checked stack / level code-byte guards)
// kiln.content: the layer store. Every changed field (or recipe list header) is a slot keyed by its address in game
// memory; the slot keeps the game's original bytes and one layer per owner. The newest layer (highest seq) wins;
// with no layer left the original comes back. Writes go out in batches (store_flush).
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <set>
#include <utility>

#include "content.h"
#include "drop_walk.h"
#include "pre_parts.h"
#include "resource_read.h"  // gd::note_moved_list: a recipe list moved into near memory
#if KC_GAMEDATA
#include "gamedata.h"
#endif

namespace kc {

namespace {
StoreMutex g_mu;
std::map<uintptr_t, Slot> g_slots;
// Secondary index (P2-4): owner -> slots holding at least one layer of that owner, avoiding full O(|g_slots|) scans.
std::unordered_map<KilnOwner, std::unordered_set<uintptr_t>> g_owner_slots;
uint32_t g_changed_count = 0;    // slots whose current bytes differ from original (store_changed in O(1))
std::vector<uintptr_t> g_dirty;  // the slots a flush writes, so that it costs what changed and not what the store holds
uint64_t g_gen = 0;              // +1 per change of any slot (store_generation)
uint64_t g_below_gen = 0;        // +1 per change of what a registry layer is computed over (store_below_generation)
std::atomic<uint64_t> g_eval_epoch{0};  // +1 under g_mu on every layer mutation, foreign mark, rollback, mark_evals or reset (store_eval_epoch)
// live-balance 4d: +1 per flush that changed a balance value (store_balance_revision); read without the lock, on any thread
std::atomic<uint64_t> g_balance_revision{0};
// host10s (0.2.0-dev.32.17): +1 per batch that changed the bytes a slot holds (store_value_revision); read without the lock
std::atomic<uint64_t> g_value_revision{0};
// 0.2.0-dev.33.39: +1 per batch that changed a buff definition, or a template or an item (store_buff_revision)
std::atomic<uint64_t> g_buff_defs_revision{0}, g_buff_keys_revision{0};
std::atomic<uint64_t> g_failed_flush_revision{0};  // invalidates definition-field memoization after a write did not land
std::atomic<bool> g_packs_stale{false};            // a data pack's value was counted on an edit that is not there any more (store_packs_stale)
std::atomic<StoreFlushFollower> g_follower{nullptr};  // resource_rules.cpp while an edited resource follows the rules (store_follow_flushes)
std::atomic<StoreTemplateFlagHook> g_template_flag_hook{nullptr};  // template_flags: mirrors changed TemplateResource flags into TemplateInfo
std::atomic<uint64_t> g_fold_scope_seq{0};  // monotonic StoreFoldCacheScope id so cached folds never leak across scopes
thread_local int t_fold_cache = 0;          // StoreFoldCacheScope nesting depth
thread_local uint64_t t_fold_scope = 0;     // active StoreFoldCacheScope id on this thread (0: none)

// Which of store_buff_revision's two parts a slot of this kind belongs to; add() once per batch.
struct BuffMoved {
    bool defs = false, keys = false;
    void note(uint32_t kind) {
#if KC_GAMEDATA
        defs = defs || kind == GD_KIND_BASE + KILN_GD_BUFFS;
        keys = keys || kind == GD_KIND_BASE + KILN_GD_TEMPLATES || kind == GD_KIND_BASE + KILN_GD_ITEMS || kind == KILN_CONTENT_ITEMS;
#else
        (void)kind;
#endif
    }
    void add() const {
        if (defs) g_buff_defs_revision.fetch_add(1, std::memory_order_acq_rel);
        if (keys) g_buff_keys_revision.fetch_add(1, std::memory_order_acq_rel);
    }
};

void owner_slots_add(KilnOwner owner, uintptr_t addr) {
    g_owner_slots[owner].insert(addr);
}
void owner_slots_remove(KilnOwner owner, uintptr_t addr) {
    if (const auto it = g_owner_slots.find(owner); it != g_owner_slots.end()) {
        it->second.erase(addr);
        if (it->second.empty()) g_owner_slots.erase(it);
    }
}
bool slot_has_owner(const Slot& s, KilnOwner owner) {
    for (const Layer& l : s.layers)
        if (l.owner == owner) return true;
    return false;
}
void set_slot_current(Slot& s, const uint8_t* now) {
    const bool was = std::memcmp(s.current, s.original, s.n) != 0;
    const bool is = std::memcmp(now, s.original, s.n) != 0;
    std::memcpy(s.current, now, s.n);
    if (was != is) g_changed_count += is ? 1u : static_cast<uint32_t>(-1);
}

// The slot at addr or the first after it, from `from` (a slot at or before addr): a few steps forward when addresses come in
// order and close together (a turn's slots: a table's fields side by side), else the map's own search.
std::map<uintptr_t, Slot>::iterator walk_to(std::map<uintptr_t, Slot>::iterator from, uintptr_t addr) {
    for (int steps = 0; from != g_slots.end() && steps < 8; ++steps, ++from)
        if (from->first >= addr) return from;
    return g_slots.lower_bound(addr);
}

// A dirty slot that was not put as a leaf value (StoreLeafPuts): a list header, a drop, an evaluation, a revert. Until the next
// flush, a path resolved through memory may lead elsewhere than the layers say (store_layout_pending; EMBER #3).
bool g_layout_pending = false;
thread_local int t_leaf_puts = 0;
uint64_t g_flushes = 0;  // store_flush calls that wrote or checked something (store_flush_count)

void mark(uintptr_t addr, Slot& s, bool leaf = false) {
    ++g_gen;
    if (!leaf) g_layout_pending = true;
    if (s.dirty) return;
    s.dirty = true;
    g_dirty.push_back(addr);
}
// Registry writes compare-before-write skipped (store_skipped): what is needed to name them later, one per slot.
struct SkippedRaw {
    uintptr_t addr;
    uint32_t kind, id;
    int32_t field, sub;
    std::string mod, source;
    bool revert;
    uint8_t n;
    uint8_t was[kSlotBytes];  // Kiln's last write there, before the other writer's
};
std::vector<SkippedRaw> g_skipped;

bool excluded(const Slot& s, const Layer& l) { return s.foreign && is_registry_layer_seq(l.seq); }
// The layer of owner on a slot that a put of seq replaces: one per owner, and the registry's own owner one more in the stack band
// (its generation-1 rows over its generation-0 rows and code). The content sync's owner has one in the sync band the same way (what
// its server sent) over its code layer (matchServer's put-back). No other owner puts layers there, so for every other owner this is
// exactly "the owner's layer", as before the Gate.
int layer_band(uint64_t seq) { return is_sync_seq(seq) ? 2 : is_stack_seq(seq) ? 1 : 0; }
bool same_layer(const Layer& x, KilnOwner owner, uint64_t seq) { return x.owner == owner && layer_band(x.seq) == layer_band(seq); }

// The originals of the store's slots, mirrored under a leaf lock (review4 NS1): a registry base decoded at first use holds
// the stage runner's lock and may not take g_mu (store -> runner is the lock order), but it must take Kiln's own writes
// back out of the resident bytes it decodes (store_pristine). Kept in step with g_slots: added with a slot, dropped with it.
std::mutex g_pristine_mu;  // leaf: nothing else is locked while it is held
struct Pristine {
    uint8_t n = 0;
    uint8_t bytes[kSlotBytes] = {};
};
std::map<uintptr_t, Pristine> g_pristine;
void pristine_put(uintptr_t addr, const Slot& s) {
    std::lock_guard lock(g_pristine_mu);
    Pristine& p = g_pristine[addr];
    p.n = s.n;
    std::memcpy(p.bytes, s.original, s.n);
}
void pristine_erase(uintptr_t addr) {
    std::lock_guard lock(g_pristine_mu);
    g_pristine.erase(addr);
}

// Field edits in place (store_edit), by the 8-byte word they lie in, a mask bit per byte.
struct PinWord {
    uint8_t mask = 0;
    uint8_t pin[8] = {}, under[8] = {};
};
std::map<uintptr_t, PinWord> g_pins;  // under g_mu: the bytes that lie over every layer, and what lies under the layers there
struct GameWord {
    uint8_t mask = 0;
    uint8_t game[8] = {};
};
std::map<uintptr_t, GameWord> g_edit_game;  // under g_pristine_mu: the game's own bytes of every edited one
EditWork g_edit_work;                       // under g_mu

// fn(i, word, b) for every byte addr + i in [addr, addr + n) that m holds, byte b of its word
template <class Words, class Fn>
void words_over(Words& m, uintptr_t addr, size_t n, Fn&& fn) {
    if (m.empty() || !n) return;
    for (auto it = m.lower_bound(addr & ~uintptr_t{7}); it != m.end() && it->first < addr + n; ++it)
        for (uint32_t b = 0; b < 8; ++b)
            if (const uintptr_t a = it->first + b; (it->second.mask >> b & 1) && a >= addr && a < addr + n) fn(static_cast<size_t>(a - addr), it->second, b);
}
bool under_pins(uintptr_t addr, size_t n, uint8_t* out) {  // memory's bytes there -> what lies under the layers; true: some was pinned
    bool any = false;
    words_over(g_pins, addr, n, [&](size_t i, PinWord& w, uint32_t b) { out[i] = w.under[b], any = true; });
    return any;
}
void over_pins(uintptr_t addr, size_t n, uint8_t* out) {
    words_over(g_pins, addr, n, [&](size_t i, PinWord& w, uint32_t b) { out[i] = w.pin[b]; });
}
void slot_pins(uintptr_t addr, Slot& s) {
    s.pins = 0;
    words_over(g_pins, addr, s.n, [&](size_t i, PinWord& w, uint32_t b) { s.pins |= static_cast<uint16_t>(1u << i), s.pin[i] = w.pin[b]; });
}
void put_pins(const Slot& s, uint8_t* v) {
    for (uint32_t i = 0; i < s.n; ++i)
        if (s.pins >> i & 1) v[i] = s.pin[i];
}
// A new slot's bytes: what lies under the layers there, and memory as it is (a pinned byte differs). false: not readable.
bool read_slot(uintptr_t addr, Slot& s) {
    if (!rd(addr, s.current, s.n)) return false;
    std::memcpy(s.original, s.current, s.n);
    under_pins(addr, s.n, s.original);
    slot_pins(addr, s);
    if (std::memcmp(s.current, s.original, s.n) != 0) ++g_changed_count;
    return true;
}
// No layer is left and memory holds what no layer gives: the slot can go.
bool at_rest(const Slot& s) {
    uint8_t rest[kSlotBytes];
    std::memcpy(rest, s.original, s.n);
    put_pins(s, rest);
    return s.layers.empty() && std::memcmp(s.current, rest, s.n) == 0;
}
void erase_slot(std::map<uintptr_t, Slot>::iterator it) {
    if (std::memcmp(it->second.current, it->second.original, it->second.n) != 0) --g_changed_count;
    pristine_erase(it->first);
    g_slots.erase(it);
}

// The slots holding an evaluated layer, by the entry they belong to: a formula's layer reads its entry's other fields, so
// another layer put on or taken off one of them flushes (evaluates) the entry's evaluated slots again.
std::map<std::pair<uint32_t, uint32_t>, std::set<uintptr_t>> g_evals;
void mark_entry_evals(uint32_t kind, uint32_t id, uintptr_t except);
bool has_eval_layer(const Slot& s) {  // one that reads its entry's other fields: below_only layers read the value below alone
    for (const Layer& l : s.layers)
        if (l.eval && !l.below_only) return true;
    return false;
}
void sync_eval_slot(uintptr_t addr, const Slot& s) {
    const auto key = std::make_pair(s.kind, s.id);
    if (has_eval_layer(s)) {
        g_evals[key].insert(addr);
    } else if (auto it = g_evals.find(key); it != g_evals.end()) {
        it->second.erase(addr);
        if (it->second.empty()) g_evals.erase(it);
    }
}

// The bytes the layers give, in seq order: a plain layer's bytes replace the value, an evaluated layer computes it from the
// value below (and keeps the result in its bytes, for conflicts and reports). Registry layers of a foreign slot are left out.
// below_registry: only the layers under the registry band (what a registry layer's value is computed over). below_stack: every
// layer under the stack band (what a stack-band layer is computed over: V_old, DESIGN 3.2). The bands are seq ranges and the
// layers are in seq order, so either is a prefix of the fold; with no stack-band layer the whole fold is today's. A field edit made
// while the world runs lies over all of them (store_edit).
thread_local int t_fold_depth = 0;  // an evaluated layer reading another slot's value (formulas): never in a cycle
thread_local int t_reader_eval = 0;  // store_effective_without_registry runs a reader's evaluation: another slot is read as inside a fold
struct ReaderEval {
    ReaderEval() { ++t_reader_eval; }
    ~ReaderEval() { --t_reader_eval; }
};
bool inside_eval() { return t_fold_depth > 0 || t_reader_eval > 0; }
enum class Below : uint8_t { All, Registry, Stack };
void fold(Slot& s, uint8_t* out, Below below = Below::All) {
    uint8_t v[kSlotBytes] = {};
    std::memcpy(v, s.original, s.n);
    struct Depth {
        Depth() { ++t_fold_depth; }
        ~Depth() { --t_fold_depth; }
    } depth;
    const uint64_t stop = below == Below::Registry ? kRegistrySeq : below == Below::Stack ? kStackSeq : 0;
    for (Layer& l : s.layers) {
        if (excluded(s, l)) continue;
        if (stop && l.seq >= stop) break;
        if (l.eval && t_fold_depth > 4) continue;  // a cycle of evaluated layers: the value below stands
        if (l.eval) {
            uint8_t r[kSlotBytes] = {};
            std::string why;
            if ((*l.eval)(v, s.n, r, &why)) std::memcpy(v, r, s.n);
            std::memcpy(l.bytes, v, s.n);
        } else {
            std::memcpy(v, l.bytes, s.n);
        }
    }
    if (below == Below::All && t_fold_depth == 1 && !t_reader_eval) put_pins(s, v);  // the slot's own value, not an evaluation's input
    std::memcpy(out, v, s.n);
}
bool has_registry_layer(const Slot& s) {
    for (const Layer& l : s.layers)
        if (is_registry_layer_seq(l.seq)) return true;
    return false;
}
std::unordered_map<KilnOwner, std::string> g_labels;
std::atomic<uint64_t> g_code_seq{0};
bool g_guard = false;
bool g_level_guard = false;

// Open content transactions (store_txn_*): every layer one owner had when it began, and the slot it was in.
struct TxnSlot {
    uint32_t kind = 0, id = 0;
    int32_t field = -1, sub = -1;
    uint8_t n = 0;
    uint8_t original[kSlotBytes] = {};
    Layer layer{};
};
struct Txn {
    KilnOwner owner = 0;
    std::map<uintptr_t, TxnSlot> slots;
    std::map<uintptr_t, TxnSlot> touched;  // includes new layers later reset inside the transaction
};
std::map<uint64_t, Txn> g_txns;
uint64_t g_txn_last = 0;
constexpr size_t kMaxTxns = 64;
void txns_forget(KilnOwner owner) {
    std::erase_if(g_txns, [&](const auto& t) { return t.second.owner == owner; });
}

// ---- timing ----
int64_t now_us() {
    return std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}
constexpr const char* kPhaseNames[PH_COUNT] = {
    "define", "define (locked)", "clone define", "clone register", "clone fields", "clone flush", "gamedata ready", "world sync",
    "sync items", "build clone", "kitbash", "world items", "resolve item", "map insert", "registry entry", "sync recipes",
    "build recipe", "workshop list", "crafted notes", "loot", "drop tables", "flush", "write batch", "near alloc", "apply json",
    "apply packs", "build registries", "drop table hook", "store scan", "is new", "own lists", "asset put", "game register",
    "build bytes", "status", "listing", "export", "texts", "sequence resource",
    "conflicts", "pack file", "missing items"};
struct PhaseStat {
    std::atomic<int64_t> us{0}, max_us{0};
    std::atomic<uint64_t> n{0};
};
PhaseStat g_phase[PH_COUNT];
thread_local Phase tl_phase = PH_COUNT;  // the innermost phase running on this thread
thread_local Phase tl_hold_phase = PH_COUNT;
thread_local int tl_depth = 0;
thread_local int64_t tl_since = 0;
thread_local bool tl_job = false;
thread_local bool tl_settle = false;  // fix-gate-writes: Gate writes of this thread wait (code_frontend.h)
std::atomic<void (*)()> g_settle{nullptr};
// Lock-free hold/wait accounting (P0-3/P2-5): avoids a secondary mutex acquisition on every outer StoreMutex::unlock().
// Packed max values store (duration_us << 8) | Phase so max duration and its phase update atomically.
std::atomic<uint64_t> g_holds{0};
std::atomic<int64_t> g_hold_total{0}, g_holds_over_100ms{0}, g_wait_max{0};
std::atomic<uint64_t> g_hold_max_packed{static_cast<uint64_t>(PH_COUNT)}, g_job_wait_max_packed{static_cast<uint64_t>(PH_COUNT)};
void note_max(std::atomic<int64_t>& m, int64_t v) {
    int64_t cur = m.load(std::memory_order_relaxed);
    while (v > cur && !m.compare_exchange_weak(cur, v, std::memory_order_relaxed)) {}
}
void note_max_packed(std::atomic<uint64_t>& dst, int64_t us, Phase phase) {
    const uint64_t u = us > 0 ? static_cast<uint64_t>(us) : 0;
    const uint64_t want = (u << 8) | static_cast<uint8_t>(phase);
    uint64_t cur = dst.load(std::memory_order_relaxed);
    while ((want >> 8) > (cur >> 8) && !dst.compare_exchange_weak(cur, want, std::memory_order_relaxed)) {}
}
}  // namespace

void store_settle_due(bool due, void (*settle)()) {
    tl_settle = due;
    if (settle) g_settle.store(settle, std::memory_order_relaxed);
}
bool store_settle_due() { return tl_settle; }
void store_settle_now() {
    if (tl_depth == 0 && tl_settle)
        if (const auto settle = g_settle.load(std::memory_order_relaxed)) settle();
}

void StoreMutex::lock() {
    if (tl_depth > 0) {
        m_.lock();
        ++tl_depth;
        return;
    }
    store_settle_now();  // fix-gate-writes: what waits lands before anything of this thread holds the lock (it takes and leaves the lock itself)
    if (m_.try_lock()) {
        ++acquisitions_;
        tl_since = now_us();
        tl_hold_phase = tl_phase;
        tl_depth = 1;
        return;
    }
    const int64_t t0 = now_us();
    m_.lock();
    ++acquisitions_;
    tl_since = now_us();
    tl_hold_phase = tl_phase;
    tl_depth = 1;
    const int64_t waited = tl_since - t0;
    pre_parts::t_store_wait_us += waited;  // a timed Pre part says how much of it was this wait (pre_parts.h)
    if (waited > 1000) {
        note_max(g_wait_max, waited);
        if (tl_job) note_max_packed(g_job_wait_max_packed, waited, tl_phase);
    }
}

bool StoreMutex::try_lock() {
    if (!m_.try_lock()) return false;
    if (tl_depth++ == 0) ++acquisitions_, tl_since = now_us(), tl_hold_phase = tl_phase;
    return true;
}

void StoreMutex::unlock() {
    if (--tl_depth == 0) {
        const int64_t held = now_us() - tl_since;
        g_holds.fetch_add(1, std::memory_order_relaxed);
        g_hold_total.fetch_add(held, std::memory_order_relaxed);
        if (held > 100000) g_holds_over_100ms.fetch_add(1, std::memory_order_relaxed);
        const uint64_t prev = g_hold_max_packed.load(std::memory_order_relaxed);
        if (held > 0 && static_cast<uint64_t>(held) > (prev >> 8))
            // the phase the hold started in, or, when it started outside any, the one it ended in
            note_max_packed(g_hold_max_packed, held, tl_hold_phase != PH_COUNT ? tl_hold_phase : tl_phase);
    }
    m_.unlock();
}

PhaseTimer::PhaseTimer(Phase p) : p_(p), outer_(tl_phase), t0_(now_us()) {
    tl_phase = p;
    // a hold that started outside any phase is credited to the first phase inside it
    if (tl_depth > 0 && tl_hold_phase == PH_COUNT) tl_hold_phase = p;
}

PhaseTimer::~PhaseTimer() {
    const int64_t d = now_us() - t0_;
    PhaseStat& s = g_phase[p_];
    s.us.fetch_add(d, std::memory_order_relaxed);
    s.n.fetch_add(1, std::memory_order_relaxed);
    note_max(s.max_us, d);
    tl_phase = outer_;
}

void timing_mark_job_thread(bool on) { tl_job = on; }

std::string timing_report(bool reset) {
    std::string out;
    char b[512];
    for (int i = 0; i < PH_COUNT; ++i) {
        PhaseStat& s = g_phase[i];
        const uint64_t n = reset ? s.n.exchange(0) : s.n.load();
        const int64_t us = reset ? s.us.exchange(0) : s.us.load();
        const int64_t mx = reset ? s.max_us.exchange(0) : s.max_us.load();
        if (!n) continue;
        std::snprintf(b, sizeof b, "%s%s %.0f ms / %llu (max %.1f)", out.empty() ? "" : ", ", kPhaseNames[i], us / 1000.0,
                      static_cast<unsigned long long>(n), mx / 1000.0);
        out += b;
    }
    return out;
}

std::string lock_report(bool reset) {
    std::string out;
    char b[512];
    const uint64_t holds = reset ? g_holds.exchange(0, std::memory_order_relaxed) : g_holds.load(std::memory_order_relaxed);
    const int64_t hold_total = reset ? g_hold_total.exchange(0, std::memory_order_relaxed) : g_hold_total.load(std::memory_order_relaxed);
    const int64_t over_100ms = reset ? g_holds_over_100ms.exchange(0, std::memory_order_relaxed) : g_holds_over_100ms.load(std::memory_order_relaxed);
    const int64_t wait_max = reset ? g_wait_max.exchange(0, std::memory_order_relaxed) : g_wait_max.load(std::memory_order_relaxed);
    const uint64_t hold_packed = reset ? g_hold_max_packed.exchange(static_cast<uint64_t>(PH_COUNT), std::memory_order_relaxed)
                                       : g_hold_max_packed.load(std::memory_order_relaxed);
    const uint64_t job_packed = reset ? g_job_wait_max_packed.exchange(static_cast<uint64_t>(PH_COUNT), std::memory_order_relaxed)
                                      : g_job_wait_max_packed.load(std::memory_order_relaxed);
    const int64_t hold_max = static_cast<int64_t>(hold_packed >> 8);
    const auto hold_phase = static_cast<Phase>(hold_packed & 0xffu);
    const int64_t job_wait_max = static_cast<int64_t>(job_packed >> 8);
    const auto job_phase = static_cast<Phase>(job_packed & 0xffu);
    std::snprintf(b, sizeof b, "%llu holds, %.0f ms in all, longest %.1f ms (%s), %lld over 100 ms; longest wait %.1f ms",
                  static_cast<unsigned long long>(holds), hold_total / 1000.0, hold_max / 1000.0,
                  hold_phase < PH_COUNT ? kPhaseNames[hold_phase] : "outside the timed phases",
                  static_cast<long long>(over_100ms), wait_max / 1000.0);
    out += b;
    std::snprintf(b, sizeof b, ", a job thread's longest %.1f ms (%s)", job_wait_max / 1000.0,
                  job_phase < PH_COUNT ? kPhaseNames[job_phase] : "-");
    out += b;
    return out;
}

StoreMutex& store_mutex() { return g_mu; }

StoreLeafPuts::StoreLeafPuts() { ++t_leaf_puts; }
StoreLeafPuts::~StoreLeafPuts() { --t_leaf_puts; }
StoreFoldCacheScope::StoreFoldCacheScope() {
    if (t_fold_cache++ == 0) t_fold_scope = g_fold_scope_seq.fetch_add(1, std::memory_order_relaxed) + 1;
}
StoreFoldCacheScope::~StoreFoldCacheScope() {
    if (--t_fold_cache == 0) t_fold_scope = 0;
}
bool store_layout_pending() {
    std::lock_guard lock(g_mu);
    return g_layout_pending;
}
uint64_t store_flush_count() {
    std::lock_guard lock(g_mu);
    return g_flushes;
}
bool store_locked_here() { return tl_depth > 0; }
uint64_t next_code_seq() { return kCodeSeq | ++g_code_seq; }

std::string owner_label(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    auto it = g_labels.find(owner);
    if (it != g_labels.end()) return it->second;
    char b[32];
    std::snprintf(b, sizeof b, "owner %llu", static_cast<unsigned long long>(owner));
    return b;
}
void set_owner_label(KilnOwner owner, const std::string& label) {
    std::lock_guard lock(g_mu);
    g_labels[owner] = label;
}

namespace {
thread_local std::string t_layer_mod;  // LayerModScope
}  // namespace

LayerModScope::LayerModScope(const std::string& mod) : prev_(std::exchange(t_layer_mod, mod)) {}
LayerModScope::~LayerModScope() { t_layer_mod = std::move(prev_); }

namespace {
bool put_layer(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t addr, uint8_t n,
               const uint8_t* bytes, std::shared_ptr<const LayerEval> eval, std::string source, const std::string* mod = nullptr,
               bool below_only = false) {
    if (n == 0 || n > kSlotBytes) return false;
    std::lock_guard lock(g_mu);
    auto [it, fresh] = g_slots.try_emplace(addr);
    Slot& s = it->second;
    if (fresh) {
        s.kind = kind, s.id = id, s.field = field, s.sub = sub, s.n = n;
        if (!read_slot(addr, s)) {
            g_slots.erase(it);
            return false;
        }
        pristine_put(addr, s);
    } else if (s.n != n) {
        return false;
    }
    for (auto& [tid, txn] : g_txns) {
        if (txn.owner != owner) continue;
        TxnSlot ts;
        ts.n = s.n;
        std::memcpy(ts.original, s.original, s.n);
        txn.touched.try_emplace(addr, std::move(ts));
    }
    auto l = std::find_if(s.layers.begin(), s.layers.end(), [&](const Layer& x) { return same_layer(x, owner, seq); });
    if (l == s.layers.end()) {
        s.layers.push_back(Layer{owner, seq, {}, source, {}, nullptr});
        s.layers_changed = true;
        l = s.layers.end() - 1;
    }
    const bool is_eval = static_cast<bool>(eval);
    l->seq = seq;
    l->source = std::move(source);
    l->mod = mod ? *mod : t_layer_mod;
    l->eval = std::move(eval);
    l->below_only = is_eval && below_only;
    if (bytes) std::memcpy(l->bytes, bytes, n);
    std::sort(s.layers.begin(), s.layers.end(), [](const Layer& a, const Layer& b) { return a.seq < b.seq; });
    owner_slots_add(owner, addr);
    if (is_registry_layer_seq(seq)) s.registry = true;
    else s.old_changed = true, ++g_below_gen;
    g_eval_epoch.fetch_add(1, std::memory_order_release);
    bool leaf = t_leaf_puts > 0 && !is_eval;
    // A list evaluated from the value below alone (a config add's), put inside StoreLeafPuts: a leaf when the slot gives the value it
    // holds, so a value of a config already in the list the game reads (the content sync's, another mod's) moves no path (EMBER #3)
    if (t_leaf_puts > 0 && below_only && !s.foreign) {
        uint8_t now[kSlotBytes] = {};
        fold(s, now);
        leaf = std::memcmp(now, s.current, n) == 0;
    }
    mark(addr, s, leaf);
    if (is_eval && !below_only) g_evals[{s.kind, s.id}].insert(addr);
    else {
        sync_eval_slot(addr, s);
        if (!is_eval) mark_entry_evals(s.kind, s.id, addr);
    }
    return true;
}

void mark_entry_evals(uint32_t kind, uint32_t id, uintptr_t except) {
    const auto it = g_evals.find({kind, id});
    if (it == g_evals.end()) return;
    for (uintptr_t a : it->second) {
        if (a == except) continue;
        const auto s = g_slots.find(a);
        if (s != g_slots.end()) mark(a, s->second);
    }
}
}  // namespace

bool store_put(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t addr,
               uint8_t n, const uint8_t* bytes, const std::string& source) {
    return put_layer(owner, seq, kind, id, field, sub, addr, n, bytes, nullptr, source);
}

bool store_put_eval(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t addr,
                    uint8_t n, LayerEval eval, const std::string& source) {
    if (!eval) return false;
    return put_layer(owner, seq, kind, id, field, sub, addr, n, nullptr, std::make_shared<const LayerEval>(std::move(eval)), source);
}

bool store_put_eval_below(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t addr,
                          uint8_t n, LayerEval eval, const std::string& source) {
    return put_layer(owner, seq, kind, id, field, sub, addr, n, nullptr, std::make_shared<const LayerEval>(std::move(eval)), source,
                     nullptr, true);
}

bool store_put_prepared(KilnOwner owner, uint64_t seq, uint32_t kind, uint32_t id, int32_t field, int32_t sub, uintptr_t addr,
                        uint8_t n, std::shared_ptr<const LayerEval> eval, std::string&& source, const std::string& mod) {
    if (!eval) return false;
    return put_layer(owner, seq, kind, id, field, sub, addr, n, nullptr, std::move(eval), std::move(source), &mod);
}

std::vector<uintptr_t> store_owner_slots(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    std::vector<uintptr_t> out;
    const auto oit = g_owner_slots.find(owner);
    if (oit == g_owner_slots.end()) return out;
    out.assign(oit->second.begin(), oit->second.end());
    std::sort(out.begin(), out.end());
    return out;
}

std::vector<std::pair<uintptr_t, uint8_t>> store_owner_bands(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    std::vector<std::pair<uintptr_t, uint8_t>> out;
    const auto oit = g_owner_slots.find(owner);
    if (oit == g_owner_slots.end()) return out;
    std::vector<uintptr_t> addrs(oit->second.begin(), oit->second.end());
    std::sort(addrs.begin(), addrs.end());
    out.reserve(addrs.size());
    auto at = g_slots.begin();
    for (uintptr_t addr : addrs) {
        auto it = walk_to(at, addr);
        if (it == g_slots.end() || it->first != addr) { at = it == g_slots.end() ? g_slots.begin() : it; continue; }
        at = it;
        uint8_t bands = 0;
        for (const Layer& l : it->second.layers)
            if (l.owner == owner) bands |= is_stack_seq(l.seq) ? 2 : 1;
        if (bands) out.emplace_back(addr, bands);
    }
    return out;
}

size_t store_skipped_count() {
    std::lock_guard lock(g_mu);
    return g_skipped.size();
}

std::vector<uintptr_t> store_skipped_since(size_t from) {
    std::lock_guard lock(g_mu);
    std::vector<uintptr_t> out;
    for (size_t i = from; i < g_skipped.size(); ++i) out.push_back(g_skipped[i].addr);
    return out;
}

namespace {
bool read_under(uintptr_t addr, uint8_t n, uint8_t* out) {  // memory without the pinned bytes: a place no layer lies on
    if (!rd(addr, out, n)) return false;
    under_pins(addr, n, out);
    return true;
}
bool input_below(uintptr_t addr, uint8_t n, uint8_t* out, bool* foreign, Below below) {
    if (n == 0 || n > kSlotBytes) return false;
    std::lock_guard lock(g_mu);
    *foreign = false;
    auto it = g_slots.find(addr);
    if (it == g_slots.end()) return read_under(addr, n, out);
    if (it->second.n != n) return false;
    *foreign = it->second.foreign;
    fold(it->second, out, below);
    return true;
}
}  // namespace

bool store_registry_input(uintptr_t addr, uint8_t n, uint8_t* out, bool* foreign) { return input_below(addr, n, out, foreign, Below::Registry); }
bool store_stack_input(uintptr_t addr, uint8_t n, uint8_t* out, bool* foreign) { return input_below(addr, n, out, foreign, Below::Stack); }

uint8_t store_slot_size(uintptr_t addr) {
    std::lock_guard lock(g_mu);
    const auto it = g_slots.find(addr);
    return it == g_slots.end() ? 0 : it->second.n;
}

size_t store_put_prepared_many(KilnOwner owner, std::vector<PreparedLayer>& layers, std::vector<std::shared_ptr<const LayerEval>>* released) {
    std::lock_guard lock(g_mu);
    std::vector<size_t> order(layers.size());
    for (size_t i = 0; i < order.size(); ++i) order[i] = i;
    // in address order (the slots' map is too, so the walk stays near the last slot found); one address twice: the later
    // put replaces the earlier, as two store_put_prepared calls would
    std::stable_sort(order.begin(), order.end(), [&](size_t a, size_t b) { return layers[a].addr < layers[b].addr; });
    size_t done = 0;
    auto at = g_slots.begin();
    std::map<std::pair<uint32_t, uint32_t>, std::set<uintptr_t>>::iterator evals = g_evals.end();
    std::unordered_set<uintptr_t>* owner_set = nullptr;
    for (size_t k : order) {
        PreparedLayer& p = layers[k];
        if (p.n == 0 || p.n > kSlotBytes || !p.eval) continue;
        auto it = walk_to(at, p.addr);
        if (it == g_slots.end() || it->first != p.addr) {
            Slot fresh;
            fresh.kind = p.kind, fresh.id = p.id, fresh.field = p.field, fresh.sub = p.sub, fresh.n = p.n;
            if (!read_slot(p.addr, fresh)) continue;
            it = g_slots.emplace_hint(it, p.addr, std::move(fresh));
            pristine_put(p.addr, it->second);
        } else if (it->second.n != p.n) {
            at = it;
            continue;
        }
        at = it;
        Slot& s = it->second;
        for (auto& [tid, txn] : g_txns) {
            if (txn.owner != owner) continue;
            TxnSlot ts;
            ts.n = s.n;
            std::memcpy(ts.original, s.original, s.n);
            txn.touched.try_emplace(p.addr, std::move(ts));
        }
        auto l = std::find_if(s.layers.begin(), s.layers.end(), [&](const Layer& x) { return same_layer(x, owner, p.seq); });
        if (l == s.layers.end()) {
            s.layers.push_back(Layer{owner, p.seq, {}, {}, {}, nullptr});
            s.layers_changed = true;
            l = s.layers.end() - 1;
        }
        l->seq = p.seq;
        std::swap(l->source, p.source);  // the layer's old source goes back with the caller's layers
        l->mod = p.mod;
        if (released && l->eval) released->push_back(std::move(l->eval));  // its last holder may be here: freed by the caller
        l->eval = std::move(p.eval);
        l->below_only = false;
        if (s.layers.size() > 1) std::sort(s.layers.begin(), s.layers.end(), [](const Layer& a, const Layer& b) { return a.seq < b.seq; });
        if (!owner_set) owner_set = &g_owner_slots[owner];
        owner_set->insert(p.addr);
        if (is_registry_layer_seq(p.seq)) s.registry = true;
        else s.old_changed = true, ++g_below_gen;
        if (p.gate) s.gate = true;
        mark(p.addr, s);
        if (evals == g_evals.end() || evals->first != std::make_pair(s.kind, s.id)) evals = g_evals.try_emplace({s.kind, s.id}).first;
        evals->second.insert(evals->second.end(), p.addr);  // in address order: at the set's end
        ++done;
    }
    if (done) g_eval_epoch.fetch_add(1, std::memory_order_release);
    return done;
}

uint64_t store_below_generation() {
    std::lock_guard lock(g_mu);
    return g_below_gen;
}

uint64_t store_eval_epoch() {
    return g_eval_epoch.load(std::memory_order_acquire);
}

bool store_effective(uintptr_t addr, uint8_t n, uint8_t* out) {
    if (n == 0 || n > kSlotBytes) return false;
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end()) return inside_eval() ? read_under(addr, n, out) : rd(addr, out, n);
    if (it->second.n != n) return false;
    const bool cache = t_fold_cache > 0 && !inside_eval();
    const uint64_t scope = cache ? t_fold_scope : 0;
    const uint64_t ep = cache ? g_eval_epoch.load(std::memory_order_relaxed) : 0;
    if (cache && scope != 0 && ep != 0 && it->second.fold_scope == scope && it->second.fold_epoch == ep) {
        std::memcpy(out, it->second.folded, n);
        return true;
    }
    fold(it->second, out);
    if (cache && scope != 0 && ep != 0 && g_eval_epoch.load(std::memory_order_relaxed) == ep) {
        std::memcpy(it->second.folded, out, n);
        it->second.fold_scope = scope;
        it->second.fold_epoch = ep;
    }
    return true;
}

bool store_effective_without_registry(uintptr_t addr, uint8_t n, const LayerEval* registry, uint8_t* out, const LayerEval* stack) {
    if (n == 0 || n > kSlotBytes) return false;
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end()) return rd(addr, out, n);
    Slot& s = it->second;
    if (s.n != n) return false;
    if (s.foreign) return rd(addr, out, n);  // another writer owns it for this world: its bytes are what a reader sees
    uint8_t v[kSlotBytes] = {};
    std::memcpy(v, s.original, n);
    bool applied = false, stacked = false;
    auto apply_registry = [&] {
        if (applied) return;
        applied = true;
        uint8_t r[kSlotBytes] = {};
        std::string why;
        const ReaderEval reading;
        if (registry && *registry && (*registry)(v, n, r, &why)) std::memcpy(v, r, n);
    };
    // the stack band (generation-1 rows) over everything below it, code included (DESIGN 3.2); replaced the same way
    auto apply_stack = [&] {
        if (stacked) return;
        stacked = true;
        uint8_t r[kSlotBytes] = {};
        std::string why;
        const ReaderEval reading;
        if (stack && *stack && (*stack)(v, n, r, &why)) std::memcpy(v, r, n);
    };
    for (const Layer& l : s.layers) {
        if (is_registry_layer_seq(l.seq)) continue;  // the registry's own layers are replaced by the reader's evaluations
        if (l.seq >= kRegistrySeq) apply_registry();  // code above the registry band still wins
        if (is_sync_seq(l.seq)) apply_stack();         // what the server sent wins over both
        if (l.eval) {
            uint8_t r[kSlotBytes] = {};
            std::string why;
            const ReaderEval reading;
            if ((*l.eval)(v, n, r, &why)) std::memcpy(v, r, n);
        } else {
            std::memcpy(v, l.bytes, n);
        }
    }
    apply_registry();
    apply_stack();
    put_pins(s, v);
    std::memcpy(out, v, n);
    return true;
}

bool store_below_registry(uintptr_t addr, uint8_t n, uint8_t* out) {
    if (n == 0 || n > kSlotBytes) return false;
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end()) return read_under(addr, n, out);
    if (it->second.n != n) return false;
    fold(it->second, out, Below::Registry);
    return true;
}

bool store_below_stack(uintptr_t addr, uint8_t n, uint8_t* out) {
    if (n == 0 || n > kSlotBytes) return false;
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end()) return read_under(addr, n, out);
    if (it->second.n != n) return false;
    fold(it->second, out, Below::Stack);
    return true;
}

void store_set_gate(uintptr_t addr) {
    std::lock_guard lock(g_mu);
    if (auto it = g_slots.find(addr); it != g_slots.end()) it->second.gate = true;
}

bool store_slot_copy(uintptr_t addr, Slot* out) {
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end()) return false;
    *out = it->second;
    return true;
}

uint64_t store_slot_signature(uintptr_t addr) {
    std::lock_guard lock(g_mu);
    const auto it = g_slots.find(addr);
    if (it == g_slots.end()) return 0;
    const Slot& s = it->second;
    uint64_t h = 1469598103934665603ull;
    auto mix = [&h](const void* p, size_t n) {
        for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 1099511628211ull;
    };
    const uint8_t foreign = s.foreign ? 1 : 0;
    mix(&foreign, 1);
    mix(s.current, s.n);
    for (const Layer& l : s.layers) {
        const uint8_t band = static_cast<uint8_t>(l.seq >> 62);  // pack, registry or code
        mix(&l.owner, sizeof l.owner);
        mix(&band, 1);
        mix(l.bytes, s.n);
        mix(l.source.data(), l.source.size());
        mix("\n", 1);
        mix(l.mod.data(), l.mod.size());
        mix("\n", 1);
    }
    return h ? h : 1;
}

uint32_t store_mark_evals() {
    std::lock_guard lock(g_mu);
    g_eval_epoch.fetch_add(1, std::memory_order_release);
    uint32_t n = 0;
    for (const auto& [entry, addrs] : g_evals)
        for (uintptr_t addr : addrs)
            if (const auto s = g_slots.find(addr); s != g_slots.end() && has_eval_layer(s->second)) {
                mark(addr, s->second);
                ++n;
            }
    return n;
}

bool store_drop(KilnOwner owner, uintptr_t addr) {
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end()) return false;
    auto& ls = it->second.layers;
    const size_t before = ls.size();
    for (const Layer& x : ls)
        if (x.owner == owner && !is_registry_layer_seq(x.seq)) it->second.old_changed = true, ++g_below_gen;
    std::erase_if(ls, [&](const Layer& x) { return x.owner == owner; });
    if (ls.size() == before) return false;
    it->second.layers_changed = true;
    owner_slots_remove(owner, addr);
    sync_eval_slot(addr, it->second);
    g_eval_epoch.fetch_add(1, std::memory_order_release);
    mark(addr, it->second);
    mark_entry_evals(it->second.kind, it->second.id, addr);
    return true;
}

uint32_t store_drop_many(KilnOwner owner, const std::vector<uintptr_t>& addrs, std::vector<std::shared_ptr<const LayerEval>>* released) {
    std::lock_guard lock(g_mu);
    uint32_t n = 0;
    std::vector<uintptr_t> sorted = addrs;
    std::sort(sorted.begin(), sorted.end());
    std::set<std::pair<uint32_t, uint32_t>> entries;  // their evaluated slots flushed again once each, not once per dropped slot
    auto oit = g_owner_slots.find(owner);
    auto at = g_slots.begin();
    for (uintptr_t addr : sorted) {
        auto it = walk_to(at, addr);
        if (it == g_slots.end() || it->first != addr) { at = it == g_slots.end() ? g_slots.begin() : it; continue; }
        at = it;
        Slot& s = it->second;
        const size_t before = s.layers.size();
        for (Layer& x : s.layers) {
            if (x.owner != owner) continue;
            if (!is_registry_layer_seq(x.seq)) s.old_changed = true, ++g_below_gen;
            if (released && x.eval) released->push_back(std::move(x.eval));
        }
        std::erase_if(s.layers, [&](const Layer& x) { return x.owner == owner; });
        if (s.layers.size() == before) continue;
        s.layers_changed = true;
        if (oit != g_owner_slots.end()) oit->second.erase(addr);
        sync_eval_slot(addr, s);
        mark(addr, s);
        entries.insert({s.kind, s.id});
        ++n;
    }
    if (oit != g_owner_slots.end() && oit->second.empty()) g_owner_slots.erase(oit);
    if (n) g_eval_epoch.fetch_add(1, std::memory_order_release);
    // an entry's other evaluated slots (a formula reads its entry's fields): marked unless already dirty
    for (const auto& key : entries) {
        const auto ev = g_evals.find(key);
        if (ev == g_evals.end()) continue;
        for (uintptr_t a : ev->second) {
            const auto sl = g_slots.find(a);
            if (sl != g_slots.end() && !sl->second.dirty) mark(a, sl->second);
        }
    }
    return n;
}

uint32_t store_drop_band_many(KilnOwner owner, const std::vector<uintptr_t>& addrs, bool stack,
                              std::vector<std::shared_ptr<const LayerEval>>* released) {
    std::lock_guard lock(g_mu);
    uint32_t n = 0;
    auto oit = g_owner_slots.find(owner);
    for (uintptr_t addr : addrs) {
        auto it = g_slots.find(addr);
        if (it == g_slots.end()) continue;
        Slot& s = it->second;
        const size_t before = s.layers.size();
        for (Layer& x : s.layers) {
            if (x.owner != owner || is_stack_seq(x.seq) != stack) continue;
            if (!is_registry_layer_seq(x.seq)) s.old_changed = true, ++g_below_gen;
            if (released && x.eval) released->push_back(std::move(x.eval));
        }
        std::erase_if(s.layers, [&](const Layer& x) { return x.owner == owner && is_stack_seq(x.seq) == stack; });
        if (s.layers.size() == before) continue;
        s.layers_changed = true;
        if (oit != g_owner_slots.end() && !slot_has_owner(s, owner)) oit->second.erase(addr);
        sync_eval_slot(addr, s);
        mark(addr, s);
        mark_entry_evals(s.kind, s.id, addr);
        ++n;
    }
    if (oit != g_owner_slots.end() && oit->second.empty()) g_owner_slots.erase(oit);
    if (n) g_eval_epoch.fetch_add(1, std::memory_order_release);
    return n;
}

uint32_t store_drop_owner(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    txns_forget(owner);  // what an open transaction would put back went with the owner: its rollback restores nothing
    const auto oit = g_owner_slots.find(owner);
    if (oit == g_owner_slots.end()) return 0;
    std::vector<uintptr_t> addrs(oit->second.begin(), oit->second.end());
    g_owner_slots.erase(oit);
    std::sort(addrs.begin(), addrs.end());
    uint32_t n = 0;
    auto at = g_slots.begin();
    for (uintptr_t addr : addrs) {
        auto it = walk_to(at, addr);
        if (it == g_slots.end() || it->first != addr) { at = it == g_slots.end() ? g_slots.begin() : it; continue; }
        at = it;
        Slot& s = it->second;
        const size_t before = s.layers.size();
        for (const Layer& x : s.layers)
            if (x.owner == owner && !is_registry_layer_seq(x.seq)) s.old_changed = true, ++g_below_gen;
        std::erase_if(s.layers, [&](const Layer& x) { return x.owner == owner; });
        if (s.layers.size() != before) {
            s.layers_changed = true;
            sync_eval_slot(addr, s);
            mark(addr, s);
            mark_entry_evals(s.kind, s.id, addr);
            ++n;
        }
    }
    if (n) g_eval_epoch.fetch_add(1, std::memory_order_release);
    return n;
}

bool owner_has_layers(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    const auto it = g_owner_slots.find(owner);
    return it != g_owner_slots.end() && !it->second.empty();
}

std::vector<KilnOwner> store_owners() {
    std::lock_guard lock(g_mu);
    std::vector<KilnOwner> o;
    o.reserve(g_owner_slots.size());
    for (const auto& [owner, addrs] : g_owner_slots)
        if (!addrs.empty()) o.push_back(owner);
    std::sort(o.begin(), o.end());
    return o;
}

uint32_t store_reset(bool revert, std::string* error) {
    std::lock_guard lock(g_mu);
    store_edits_settle();  // a field edit made in this world lies under the next one's rules
    g_packs_stale.store(false, std::memory_order_release);
    ++g_below_gen;
    g_eval_epoch.fetch_add(1, std::memory_order_release);
    uint32_t n = 0;
    for (auto& [addr, s] : g_slots) {
        if (!s.layers.empty()) ++n;
        s.layers.clear();
        mark(addr, s);
    }
    g_owner_slots.clear();
    if (revert) store_flush(error);
    g_slots.clear();
    g_changed_count = 0;
    {
        std::lock_guard leaf(g_pristine_mu);
        g_pristine.clear();
    }
    g_dirty.clear();
    g_layout_pending = false;
    g_txns.clear();
    g_skipped.clear();
    g_evals.clear();
    g_value_revision.fetch_add(1, std::memory_order_acq_rel);  // the store holds nothing now (store_value_revision)
    BuffMoved{true, true}.add();
    return n;
}

bool store_has(uintptr_t addr) {
    std::lock_guard lock(g_mu);
    return g_slots.count(addr) != 0;
}

void store_originals(uintptr_t addr, size_t size, uint8_t* out) {
    std::lock_guard lock(g_mu);
    for (auto it = g_slots.lower_bound(addr); it != g_slots.end() && it->first < addr + size; ++it)
        if (it->first + it->second.n <= addr + size) std::memcpy(out + (it->first - addr), it->second.original, it->second.n);
    over_pins(addr, size, out);  // a field edit is no rule: a copy keeps it
}

void store_pristine(uintptr_t addr, size_t size, uint8_t* bytes) {
    std::lock_guard lock(g_pristine_mu);
    for (auto it = g_pristine.lower_bound(addr); it != g_pristine.end() && it->first < addr + size; ++it)
        if (it->first + it->second.n <= addr + size) std::memcpy(bytes + (it->first - addr), it->second.bytes, it->second.n);
    words_over(g_edit_game, addr, size, [&](size_t i, GameWord& w, uint32_t b) { bytes[i] = w.game[b]; });  // and the game's, not a field edit's
}

void store_layered(uintptr_t addr, size_t size, const std::function<void(uintptr_t, uint8_t, const uint8_t*)>& fn) {
    std::lock_guard lock(g_mu);
    for (auto it = g_slots.lower_bound(addr); it != g_slots.end() && it->first < addr + size; ++it)
        if (!it->second.layers.empty() && it->first + it->second.n <= addr + size) fn(it->first, it->second.n, it->second.current);
}

void store_follow_flushes(StoreFlushFollower follower) { g_follower.store(follower, std::memory_order_relaxed); }
void store_set_template_flag_hook(StoreTemplateFlagHook hook) { g_template_flag_hook.store(hook, std::memory_order_release); }

bool store_original(uintptr_t addr, uint8_t n, uint8_t* out) {
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end() && n <= kSlotBytes) {  // no layer yet, a field edit over the layers: what a rule's op is computed on lies under it
        uint8_t now[kSlotBytes] = {};
        if (g_pins.empty() || !rd(addr, now, n) || !under_pins(addr, n, now)) return false;
        std::memcpy(out, now, n);
        return true;
    }
    if (it == g_slots.end() || it->second.n != n) return false;
    std::memcpy(out, it->second.original, n);
    // J3c: a replayed package's stand-in stands where its archive value stood, below every pack (content.h kStandInSeq)
    for (const Layer& l : it->second.layers) {
        if (l.seq >= kPackSeqFloor) break;
        if (is_standin_seq(l.seq) && !l.eval) std::memcpy(out, l.bytes, n);
    }
    return true;
}

bool store_game_original(uintptr_t addr, uint8_t n, uint8_t* out) {
    std::lock_guard lock(g_mu);
    auto it = g_slots.find(addr);
    if (it == g_slots.end() || it->second.n != n) return false;
    std::memcpy(out, it->second.original, n);
    return true;
}

size_t store_follow_stand_ins(uintptr_t from, uintptr_t to, uint8_t n, const uint32_t* id) {
    std::lock_guard lock(g_mu);
    const auto it = g_slots.find(from);
    if (from == to || it == g_slots.end() || it->second.n != n || n > kSlotBytes) return 0;
    std::vector<Layer> stand;
    for (const Layer& l : it->second.layers)
        if (is_standin_seq(l.seq)) stand.push_back(l);
    if (stand.empty()) return 0;
    // the copy's own value: its slot's original if it has one, else its bytes now; a value its definition set is its own
    uint8_t own[kSlotBytes] = {};
    if (const auto t = g_slots.find(to); t != g_slots.end() && t->second.n == n) std::memcpy(own, t->second.original, n);
    else if (!rd(to, own, n)) return 0;
    if (std::memcmp(own, it->second.original, n) != 0) return 0;
    const Slot& src = it->second;
    size_t put = 0;
    for (const Layer& l : stand)
        if (put_layer(l.owner, l.seq, src.kind, id ? *id : src.id, src.field, src.sub, to, n, l.eval ? nullptr : l.bytes, l.eval, l.source, l.mod.empty() ? nullptr : &l.mod)) ++put;
    return put;
}

namespace {
// Compare-before-write: memory (now) is not what Kiln last wrote on a slot of the registry's, so another writer owns it for this world.
bool found_foreign(uintptr_t addr, Slot& s, const uint8_t* now) {
    if (std::memcmp(now, s.current, s.n) == 0) return false;
    std::string mod, source;
    bool revert = true;
    for (const Layer& l : s.layers)
        if (is_registry_layer_seq(l.seq)) mod = l.mod, source = l.source, revert = false;
    if (revert)  // the dropped layer is gone: name the slot only
        mod.clear();
    g_skipped.push_back(SkippedRaw{addr, s.kind, s.id, s.field, s.sub, mod, source, revert, s.n, {}});
    std::memcpy(g_skipped.back().was, s.current, s.n);
    s.foreign = true, ++g_below_gen;
    g_eval_epoch.fetch_add(1, std::memory_order_release);
    std::memcpy(s.foreign_was, s.current, s.n);  // sfi R3: a run-time writer is named over Kiln's last write
    set_slot_current(s, now);
    return true;
}
}  // namespace

size_t store_flush(std::string* error) { return store_flush_checked(error, nullptr); }

size_t store_flush_checked(std::string* error, std::vector<uintptr_t>* unwritten) {
    PhaseTimer pt(PH_FLUSH);
    std::lock_guard lock(g_mu);
    // the flush's writes; gate slots (store_set_gate) apart: the ones that close (to all zero) go first, the ones that open last
    std::vector<Write> writes, closing, opening;
    struct DirtySlot {
        std::map<uintptr_t, Slot>::iterator it;
        bool wrote = false;
        bool cbw_read = false;
        uint8_t want[kSlotBytes] = {};
        uint8_t cbw_now[kSlotBytes] = {};
    };
    std::vector<DirtySlot> dirty;
    dirty.reserve(g_dirty.size());
    std::sort(g_dirty.begin(), g_dirty.end());  // found in the map's order: a walk near the last slot found, not across it
    {
        auto at = g_slots.begin();
        for (uintptr_t a : g_dirty) {
            auto it = walk_to(at, a);
            if (it == g_slots.end() || it->first != a) { at = it == g_slots.end() ? g_slots.begin() : it; continue; }
            at = it;
            if (it->second.dirty) dirty.push_back(DirtySlot{it});
        }
    }
    g_dirty.clear();
    g_layout_pending = false;  // every dirty slot is written below (or found refused): memory holds the layers' values
    if (!dirty.empty()) ++g_flushes;
    bool values_moved = false;  // host10s: a slot's bytes changed in this batch (store_value_revision)
    BuffMoved buff_moved;       // the same for what the player Buff room reads (store_buff_revision)
    for (auto& d : dirty) {
        const uintptr_t addr = d.it->first;
        Slot& s = d.it->second;
        const bool cache = t_fold_cache > 0 && t_fold_depth == 0;
        const uint64_t scope = cache ? t_fold_scope : 0;
        const uint64_t fold_ep = cache ? g_eval_epoch.load(std::memory_order_relaxed) : 0;
        if (cache && scope != 0 && fold_ep != 0 && s.fold_scope == scope && s.fold_epoch == fold_ep)
            std::memcpy(d.want, s.folded, s.n);
        else fold(s, d.want);
        // compare-before-write: a registry write (or a registry layer's revert) is made only over what Kiln last wrote there
        if ((s.registry || has_registry_layer(s)) && !s.foreign) {
            if (rd(addr, d.cbw_now, s.n)) {
                d.cbw_read = true;
                if (found_foreign(addr, s, d.cbw_now)) {
                    values_moved = true;  // the slot holds another writer's value now (store_value_revision)
                    buff_moved.note(s.kind);
                    fold(s, d.want);  // the registry's layers left out: what an older path's own change in this flush writes (today's behaviour)
                }
            }
        }
        s.registry = has_registry_layer(s);
        // a slot that stays with another writer is written only for a change of an older path's layer (today's behaviour)
        const bool skip_foreign = s.foreign && !s.old_changed;
        s.old_changed = false;
        if (!skip_foreign && std::memcmp(d.want, s.current, s.n) != 0) {
            d.wrote = true;
            Write w{addr, s.n, {}};
            std::memcpy(w.bytes, d.want, s.n);
            if (!s.gate) writes.push_back(w);
            else (std::all_of(d.want, d.want + s.n, [](uint8_t b) { return b == 0; }) ? closing : opening).push_back(w);
        }
    }
    uintptr_t failed = 0;
    size_t done = 0;
    const size_t total_writes = writes.size() + closing.size() + opening.size();
    if (closing.empty() && opening.empty()) {
        if (!writes.empty()) {
            PhaseTimer wt(PH_WRITE_BATCH);
            done = write_batch(writes, &failed);
        }
    } else {
        // Three batches, so a game thread that reads a gate and then what it gates never sees it open over values it was not
        // opened with. An entry whose gate did not close, or one of whose other writes did not land, is held: its later writes
        // are not made (they stay unwritten, and the caller sees them fail), so it is never left open over a half-write.
        std::set<std::pair<uint32_t, uint32_t>> held;
        auto entry_of = [](uintptr_t a) { const Slot& s = g_slots.at(a); return std::make_pair(s.kind, s.id); };
        auto run = [&](const std::vector<Write>& ws, bool check_held) {
            std::vector<Write> go;
            for (const Write& w : ws)
                if (!held.count(entry_of(w.addr))) go.push_back(w);
                else if (!failed) failed = w.addr;
            if (!go.empty()) {
                PhaseTimer wt(PH_WRITE_BATCH);
                uintptr_t f = 0;
                done += write_batch(go, &f);
                if (f && !failed) failed = f;
            }
            if (check_held)
                for (const Write& w : ws) {
                    uint8_t now[kSlotBytes] = {};
                    if (!rd(w.addr, now, w.n) || std::memcmp(now, w.bytes, w.n) != 0) held.insert(entry_of(w.addr));
                }
        };
        run(closing, true);
        run(writes, true);
        run(opening, false);
    }
    if (failed) g_failed_flush_revision.fetch_add(1, std::memory_order_acq_rel);
    if (failed && error) {
        char b[96];
        std::snprintf(b, sizeof b, "%zu of %zu writes failed (first at %p)", total_writes - done, total_writes,
                      reinterpret_cast<void*>(failed));
        *error = b;
    }
    // Single post-batch readback pass (P2-5): populates unwritten (review4 NM1) and updates s.current / guards in one rd() per slot.
#if KC_GAMEDATA
    bool balance_changed = false, durability_changed = false;  // kiln.progression's leaves, kiln.items' (live-balance 4c)
    bool balance_moved = false;  // any balance leaf (live-balance 4d: content sync's revision)
#endif
    const Registry& items = reg(KILN_CONTENT_ITEMS);
    const Field* max_stack = items.schema.find("maxStackSize");
    const Field* max_level = items.schema.find("itemLevelRange.maxLevel");
    // resource_rules.cpp: the slots whose bytes changed, while an edited resource follows the rules (else no list is made)
    const StoreFlushFollower follower = g_follower.load(std::memory_order_relaxed);
    std::vector<uintptr_t> moved;
#if KC_GAMEDATA
    const StoreTemplateFlagHook tmpl_flag_hook = g_template_flag_hook.load(std::memory_order_relaxed);
    std::vector<StoreTemplateFlagWrite> tmpl_flag_writes;
#endif
    for (auto& d : dirty) {
        Slot& s = d.it->second;
        uint8_t now[kSlotBytes] = {};
        bool ok = false;
        if (total_writes == 0 && d.cbw_read) {
            std::memcpy(now, d.cbw_now, s.n);
            ok = true;
        } else {
            ok = rd(d.it->first, now, s.n);
        }
        if (unwritten && d.wrote && (!ok || std::memcmp(now, d.want, s.n) != 0)) unwritten->push_back(d.it->first);
        if (follower && ok && std::memcmp(s.current, now, s.n) != 0) moved.push_back(d.it->first);
        if (ok) {
#if KC_GAMEDATA
            if (s.kind == GD_KIND_BASE + KILN_GD_BALANCE && std::memcmp(s.current, now, s.n) != 0) {
                balance_moved = true;
                if (gd_balance_progression_field(s.field)) balance_changed = true;
                if (gd_balance_items_field(s.field)) durability_changed = true;
            }
            if (tmpl_flag_hook && s.kind == GD_KIND_BASE + KILN_GD_TEMPLATES && s.n == 1 && std::memcmp(s.current, now, 1) != 0) {
                tmpl_flag_writes.push_back(StoreTemplateFlagWrite{s.id, s.field, now[0]});
            }
#endif
            if (std::memcmp(s.current, now, s.n) != 0) values_moved = true, buff_moved.note(s.kind);
            set_slot_current(s, now);
        }
#if KC_GAMEDATA
        if (s.layers_changed && s.kind == GD_KIND_BASE + KILN_GD_BUFFS) buff_moved.defs = true;
#endif
        s.layers_changed = false;
        s.dirty = false;
        if (max_stack && s.kind == KILN_CONTENT_ITEMS && s.field >= 0 && &items.schema.fields[static_cast<size_t>(s.field)] == max_stack)
            guard_maybe(*max_stack, s.kind, s.original, s.current);
        if (max_level && s.kind == KILN_CONTENT_ITEMS && s.field >= 0 && &items.schema.fields[static_cast<size_t>(s.field)] == max_level)
            level_guard_maybe(*max_level, s.original, s.current);
        // a slot that is clean and back to the original goes (only a written slot can have become so)
        if (at_rest(s)) erase_slot(d.it);
    }
    if (!dirty.empty()) ++g_gen;
    if (values_moved) g_value_revision.fetch_add(1, std::memory_order_acq_rel);  // once per batch, after every slot landed
    buff_moved.add();
    if (!moved.empty()) follower(moved.data(), moved.size());  // edited copies of resources take the rules' new values
#if KC_GAMEDATA
    // All leaves have landed before consumers re-read the pair. No-op, failed and unrelated writes never notify.
    if (balance_moved) g_balance_revision.fetch_add(1, std::memory_order_acq_rel);  // once per batch, every leaf landed
    if (balance_changed) gd_section_written(KILN_GD_BALANCE);
    if (durability_changed) gd_balance_items_written();  // once per batch, after all of it, as above
    if (!tmpl_flag_writes.empty()) tmpl_flag_hook(tmpl_flag_writes.data(), tmpl_flag_writes.size());
#endif
    return done;
}

// ============================================================================================= field edits ====
namespace {
// Another value lies under this slot's layers (a field edit made before the world was put, changed or given back while one runs).
void set_original(uintptr_t addr, Slot& s, const uint8_t* bytes) {
    const bool was = std::memcmp(s.current, s.original, s.n) != 0;
    std::memcpy(s.original, bytes, s.n);
    const bool is = std::memcmp(s.current, s.original, s.n) != 0;
    if (was != is) g_changed_count += is ? 1u : static_cast<uint32_t>(-1);
    ++g_below_gen;
    pristine_put(addr, s);
    for (auto& [id, t] : g_txns)  // a rollback that makes the slot again makes it over this value
        for (auto* slots : {&t.slots, &t.touched})
            if (const auto ts = slots->find(addr); ts != slots->end() && ts->second.n == s.n) std::memcpy(ts->second.original, bytes, s.n);
}
}  // namespace

bool store_edit(const std::vector<EditRange>& ranges, uintptr_t* failed, bool* dependent) {
    std::lock_guard lock(g_mu);
    if (failed) *failed = 0;
    for (const EditRange& r : ranges)
        if (!r.addr || r.n == 0 || r.n > kSlotBytes) return false;
    if (ranges.empty()) return true;
    {
        std::lock_guard leaf(g_pristine_mu);
        for (const EditRange& r : ranges)
            for (uint32_t i = 0; i < r.n; ++i) {
                const uintptr_t a = r.addr + i, word = a & ~uintptr_t{7};
                const uint32_t b = static_cast<uint32_t>(a & 7);
                if (r.edited >> i & 1) {
                    GameWord& w = g_edit_game[word];
                    w.mask |= static_cast<uint8_t>(1u << b), w.game[b] = r.game[i];
                } else if (const auto w = g_edit_game.find(word); w != g_edit_game.end()) {
                    w->second.mask &= static_cast<uint8_t>(~(1u << b));
                    if (!w->second.mask) g_edit_game.erase(w);
                }
            }
    }
    g_edit_work.ranges += ranges.size();
    std::vector<Write> writes;
    std::vector<uintptr_t> slots;  // each slot a range reaches into, once
    for (const EditRange& r : ranges) {
        for (uint32_t i = 0; i < r.n; ++i) {
            const uintptr_t a = r.addr + i, word = a & ~uintptr_t{7};
            const uint32_t b = static_cast<uint32_t>(a & 7);
            if (r.edited & r.pinned & (1u << i)) {
                PinWord& w = g_pins[word];
                w.mask |= static_cast<uint8_t>(1u << b), w.pin[b] = r.pin[i], w.under[b] = r.under[i];
            } else if (const auto w = g_pins.find(word); w != g_pins.end()) {
                w->second.mask &= static_cast<uint8_t>(~(1u << b));
                if (!w->second.mask) g_pins.erase(w);
            }
        }
        uint32_t covered = 0;
        for (auto it = g_slots.lower_bound(r.addr > kSlotBytes ? r.addr - kSlotBytes : 0); it != g_slots.end() && it->first < r.addr + r.n; ++it) {
            Slot& s = it->second;
            if (it->first + s.n <= r.addr) continue;
            uint8_t under[kSlotBytes];
            std::memcpy(under, s.original, s.n);
            for (uint32_t i = 0; i < s.n; ++i)
                if (const uintptr_t a = it->first + i; a >= r.addr && a < r.addr + r.n) covered |= 1u << (a - r.addr), under[i] = r.under[a - r.addr];
            if (std::memcmp(under, s.original, s.n) != 0) {
                set_original(it->first, s, under);
                // a data pack's "mul" or "add" was counted once, on what lay here when it went on (an evaluated layer counts itself again)
                for (const Layer& l : s.layers)
                    if (!l.eval && l.seq < kRegistrySeq && !is_standin_seq(l.seq)) g_packs_stale.store(true, std::memory_order_release);
                if (const auto ev = g_evals.find({s.kind, s.id}); ev != g_evals.end())
                    for (uintptr_t other : ev->second)
                        if (other != it->first && dependent) *dependent = true;
                mark_entry_evals(s.kind, s.id, it->first);
            }
            slot_pins(it->first, s);
            if (std::find(slots.begin(), slots.end(), it->first) == slots.end()) slots.push_back(it->first);
        }
        for (uint32_t i = 0; i < r.n; ++i) {  // the bytes no slot holds
            if (covered >> i & 1) continue;
            Write w{r.addr + i, 0, {}};
            for (; i < r.n && !(covered >> i & 1); ++i) w.bytes[w.n++] = (r.edited & r.pinned) >> i & 1 ? r.pin[i] : r.under[i];
            uint8_t now[kSlotBytes];
            if (!rd(w.addr, now, w.n) || std::memcmp(now, w.bytes, w.n) != 0) writes.push_back(w);
        }
    }
    if (!slots.empty()) g_eval_epoch.fetch_add(1, std::memory_order_release);
    const size_t raw = writes.size();
    bool moved = false;
    std::vector<Write> whole;  // each slot's value, in slots' order
    for (uintptr_t addr : slots) {
        Slot& s = g_slots.at(addr);
        uint8_t now[kSlotBytes] = {};
        if (rd(addr, now, s.n) && (s.registry || has_registry_layer(s)) && !s.foreign) moved = found_foreign(addr, s, now) || moved;
        Write w{addr, s.n, {}};
        fold(s, w.bytes);
        ++g_edit_work.slots;
        whole.push_back(w);
        if (std::memcmp(now, w.bytes, s.n) != 0) writes.push_back(w);
    }
    const std::vector<Write> want(writes.begin(), writes.begin() + static_cast<std::ptrdiff_t>(raw));
    g_edit_work.writes += writes.size();
    uintptr_t missed = 0;
    if (!writes.empty()) write_batch(writes, &missed);
    for (const Write& w : want) {  // read back, as a flush does
        uint8_t now[kSlotBytes] = {};
        if (!missed && (!rd(w.addr, now, w.n) || std::memcmp(now, w.bytes, w.n) != 0)) missed = w.addr;
    }
#if KC_GAMEDATA
    bool balance_moved = false;
    const StoreTemplateFlagHook tmpl_flag_hook = g_template_flag_hook.load(std::memory_order_relaxed);
    std::vector<StoreTemplateFlagWrite> tmpl_flag_writes;
#endif
    for (const Write& w : whole) {
        const uintptr_t addr = w.addr;
        const auto it = g_slots.find(addr);
        Slot& s = it->second;
        uint8_t now[kSlotBytes] = {};
        if (!rd(addr, now, s.n)) {
            if (!missed) missed = addr;
            continue;
        }
        if (!missed && std::memcmp(now, w.bytes, s.n) != 0) missed = addr;
        if (std::memcmp(now, s.current, s.n) != 0) {
            moved = true;
#if KC_GAMEDATA
            if (s.kind == GD_KIND_BASE + KILN_GD_BALANCE) balance_moved = true;
            if (tmpl_flag_hook && s.kind == GD_KIND_BASE + KILN_GD_TEMPLATES && s.n == 1)
                tmpl_flag_writes.push_back(StoreTemplateFlagWrite{s.id, s.field, now[0]});
#endif
        }
        set_slot_current(s, now);
        if (!s.dirty && at_rest(s)) erase_slot(it);
    }
    if (moved) {
        ++g_gen;
        g_value_revision.fetch_add(1, std::memory_order_acq_rel);
    }
#if KC_GAMEDATA
    if (balance_moved) g_balance_revision.fetch_add(1, std::memory_order_acq_rel);
    if (!tmpl_flag_writes.empty()) tmpl_flag_hook(tmpl_flag_writes.data(), tmpl_flag_writes.size());
#endif
    if (missed) {
        g_failed_flush_revision.fetch_add(1, std::memory_order_acq_rel);
        if (failed) *failed = missed;
        return false;
    }
    return true;
}

void store_edits_settle() {
    std::lock_guard lock(g_mu);
    if (g_pins.empty()) return;
    for (auto& [addr, s] : g_slots) {
        if (!s.pins) continue;
        uint8_t under[kSlotBytes];
        std::memcpy(under, s.original, s.n);
        put_pins(s, under);
        set_original(addr, s, under);
        s.pins = 0;
    }
    g_pins.clear();
    g_eval_epoch.fetch_add(1, std::memory_order_release);
}

void store_edits_forget(uintptr_t addr, size_t size) {
    std::lock_guard lock(g_mu);
    const auto cut = [&](auto& words) {
        for (auto it = words.lower_bound(addr & ~uintptr_t{7}); it != words.end() && it->first < addr + size;) {
            for (uint32_t b = 0; b < 8; ++b)
                if (const uintptr_t a = it->first + b; a >= addr && a < addr + size) it->second.mask &= static_cast<uint8_t>(~(1u << b));
            it = it->second.mask ? std::next(it) : words.erase(it);
        }
    };
    cut(g_pins);
    std::lock_guard leaf(g_pristine_mu);
    cut(g_edit_game);
}

void store_revert_range(uintptr_t addr, size_t size) {
    std::lock_guard lock(g_mu);
    std::vector<Write> writes;
    for (auto it = g_slots.lower_bound(addr); it != g_slots.end() && it->first < addr + size; ++it) {
        const Slot& s = it->second;
        if (it->first + s.n > addr + size || std::memcmp(s.current, s.original, s.n) == 0) continue;
        Write w{it->first, s.n, {}};
        std::memcpy(w.bytes, s.original, s.n);
        writes.push_back(w);
    }
    if (writes.empty()) return;
    uintptr_t failed = 0;
    write_batch(writes, &failed);
    for (const Write& w : writes)
        if (uint8_t now[kSlotBytes] = {}; rd(w.addr, now, w.n)) set_slot_current(g_slots.at(w.addr), now);
}

EditWork store_edit_work() {
    std::lock_guard lock(g_mu);
    return g_edit_work;
}

bool store_packs_stale(bool clear) {
    return clear ? g_packs_stale.exchange(false, std::memory_order_acq_rel) : g_packs_stale.load(std::memory_order_acquire);
}

void store_guard_item_edit(uint32_t offset, uint8_t n, const uint8_t* value, const uint8_t* game) {
    std::lock_guard lock(g_mu);
    const Registry& items = reg(KILN_CONTENT_ITEMS);
    if (const Field* f = items.schema.find("maxStackSize"); f && f->offset == offset && f->bytes == n) guard_maybe(*f, KILN_CONTENT_ITEMS, game, value);
    if (const Field* f = items.schema.find("itemLevelRange.maxLevel"); f && f->offset == offset && f->bytes == n) level_guard_maybe(*f, game, value);
}

uint64_t store_generation() {
    std::lock_guard lock(g_mu);
    return g_gen;
}

uint64_t store_balance_revision() { return g_balance_revision.load(std::memory_order_acquire); }

uint64_t store_value_revision() { return g_value_revision.load(std::memory_order_acquire); }
uint64_t store_buff_revision(bool keys) { return (keys ? g_buff_keys_revision : g_buff_defs_revision).load(std::memory_order_acquire); }
void store_buff_edited(bool defs, bool keys) { BuffMoved{defs, keys}.add(); }
uint64_t store_failed_flush_revision() { return g_failed_flush_revision.load(std::memory_order_acquire); }

uint32_t store_changed() {
    std::lock_guard lock(g_mu);
    return g_changed_count;
}

void store_for_each(const std::function<void(uintptr_t, const Slot&)>& fn) {
    PhaseTimer pt(PH_STORE_SCAN);
    std::lock_guard lock(g_mu);
    for (auto& [addr, s] : g_slots) fn(addr, s);
}

// ============================================================================================= transactions ===
// A content transaction: every layer of one owner set aside at its start, so that what the owner writes in it can be
// taken back whole. Rollback puts back exactly the layers of the start (bytes, order, source), takes off every layer
// written since, writes the slots, then reads each of them back from memory: a slot whose bytes are not what its
// layers say, or a layer that is not the start's, makes the rollback unverified. Under g_mu (recursive) throughout.

bool store_txn_begin(KilnOwner owner, uint64_t* id) {
    std::lock_guard lock(g_mu);
    if (owner == 0 || g_txns.size() >= kMaxTxns) return false;
    for (auto& [tid, t] : g_txns)
        if (t.owner == owner) return false;
    Txn t;
    t.owner = owner;
    if (const auto oit = g_owner_slots.find(owner); oit != g_owner_slots.end())
        for (uintptr_t addr : oit->second) {
            const auto sl = g_slots.find(addr);
            if (sl == g_slots.end()) continue;
            const Slot& s = sl->second;
            for (const Layer& l : s.layers) {
                if (l.owner != owner) continue;
                TxnSlot ts;
                ts.kind = s.kind, ts.id = s.id, ts.field = s.field, ts.sub = s.sub, ts.n = s.n;
                std::memcpy(ts.original, s.original, s.n);
                ts.layer = l;
                t.slots.emplace(addr, std::move(ts));
                break;
            }
        }
    *id = ++g_txn_last;
    g_txns.emplace(*id, std::move(t));
    return true;
}

bool store_txn_commit(uint64_t id) {
    std::lock_guard lock(g_mu);
    return g_txns.erase(id) != 0;
}

TxnOutcome store_txn_rollback(uint64_t id, const std::function<void()>& settle, KilnOwner* owner_out, uint32_t* fields, std::string* why) {
    std::lock_guard lock(g_mu);
    auto it = g_txns.find(id);
    if (it == g_txns.end()) return TxnOutcome::Cancelled;
    const Txn t = std::move(it->second);
    g_txns.erase(it);
    const KilnOwner owner = t.owner;
    if (owner_out) *owner_out = owner;
    // every slot either side has a layer of the owner in, with the bytes it has when no layer is left
    struct Touched {
        uint8_t n = 0;
        uint8_t original[kSlotBytes] = {};
    };
    std::map<uintptr_t, Touched> touched;
    if (const auto oit = g_owner_slots.find(owner); oit != g_owner_slots.end())
        for (uintptr_t addr : oit->second)
            if (const auto sl = g_slots.find(addr); sl != g_slots.end()) {
                Touched& x = touched[addr];
                x.n = sl->second.n;
                std::memcpy(x.original, sl->second.original, sl->second.n);
            }
    for (auto& [addr, ts] : t.touched) {
        Touched& x = touched[addr];
        x.n = ts.n;
        std::memcpy(x.original, ts.original, ts.n);
    }
    for (auto& [addr, ts] : t.slots) {
        Touched& x = touched[addr];
        x.n = ts.n;
        std::memcpy(x.original, ts.original, ts.n);
    }
    std::string problem;
    uint32_t wrong = 0;
    uintptr_t first = 0;
    auto bad = [&](uintptr_t addr, const char* what) {
        if (wrong++ == 0) {
            first = addr;
            problem = what;
        }
    };
    // take off what was written since the start, put back what was there
    for (auto& [addr, x] : touched) {
        auto st = t.slots.find(addr);
        auto sl = g_slots.find(addr);
        if (st == t.slots.end()) {
            if (sl == g_slots.end()) continue;
            if (std::erase_if(sl->second.layers, [&](const Layer& l) { return l.owner == owner; })) sl->second.layers_changed = true;
            owner_slots_remove(owner, addr);
            sync_eval_slot(addr, sl->second);
            g_eval_epoch.fetch_add(1, std::memory_order_release);
            mark(addr, sl->second);
            continue;
        }
        const TxnSlot& ts = st->second;
        if (sl == g_slots.end()) {  // the slot went (the owner's layer was dropped, nothing else held it): as it was first made
            Slot s;
            s.kind = ts.kind, s.id = ts.id, s.field = ts.field, s.sub = ts.sub, s.n = ts.n;
            std::memcpy(s.original, ts.original, ts.n);
            if (!rd(addr, s.current, ts.n)) {
                bad(addr, "not readable");
                continue;
            }
            // what memory holds there now is what the store holds: a change if it is not the original (store_value_revision)
            if (std::memcmp(s.current, s.original, ts.n) != 0) {
                ++g_changed_count;
                g_value_revision.fetch_add(1, std::memory_order_acq_rel);
                BuffMoved moved;
                moved.note(s.kind), moved.add();
            }
            slot_pins(addr, s);
            sl = g_slots.emplace(addr, std::move(s)).first;
            pristine_put(addr, sl->second);
        } else if (sl->second.n != ts.n) {
            bad(addr, "a slot of another size");
            continue;
        }
        Slot& s = sl->second;
        std::erase_if(s.layers, [&](const Layer& l) { return l.owner == owner; });
        s.layers.push_back(ts.layer);
        s.layers_changed = true;
        owner_slots_add(owner, addr);
        sync_eval_slot(addr, s);
        if (!is_registry_layer_seq(ts.layer.seq)) ++g_below_gen;
        g_eval_epoch.fetch_add(1, std::memory_order_release);
        std::stable_sort(s.layers.begin(), s.layers.end(), [](const Layer& a, const Layer& b) { return a.seq < b.seq; });
        mark(addr, s);
    }
    std::string werr;
    store_flush(&werr);
    if (settle) settle();
    // read back: the owner's layers are the start's, and memory holds what the layers say
    for (auto& [addr, x] : touched) {
        auto st = t.slots.find(addr);
        auto sl = g_slots.find(addr);
        const Layer* mine = nullptr;
        if (sl != g_slots.end())
            for (const Layer& l : sl->second.layers)
                if (l.owner == owner) mine = &l;
        if (st != t.slots.end()) {
            // an evaluated layer is the one it had when it is the same evaluation (its bytes follow the value below, which other
            // owners may have changed meanwhile: a config add's list over a pack that went); memory is checked against the fold below
            const Layer& had = st->second.layer;
            if (!mine || mine->seq != had.seq || (had.eval ? mine->eval != had.eval : std::memcmp(mine->bytes, had.bytes, x.n) != 0)) {
                bad(addr, "the owner's layer is not the one it had");
                continue;
            }
        } else if (mine) {
            bad(addr, "a layer written in the transaction is still there");
            continue;
        }
        uint8_t folded[kSlotBytes] = {};
        if (sl != g_slots.end()) fold(sl->second, folded);
        else std::memcpy(folded, x.original, x.n), over_pins(addr, x.n, folded);
        const uint8_t* want = folded;
        uint8_t now[kSlotBytes] = {};
        if (!rd(addr, now, x.n)) bad(addr, "not readable");
        else if (std::memcmp(now, want, x.n) != 0) bad(addr, "memory does not hold what its layers say");
    }
    if (fields) *fields = static_cast<uint32_t>(touched.size());
    if (wrong == 0) return TxnOutcome::Restored;
    if (why) {
        char b[160];
        std::snprintf(b, sizeof b, "%u of %zu field(s) did not read back after the rollback (first at %p: %s)", wrong, touched.size(),
                      reinterpret_cast<void*>(first), problem.c_str());
        *why = b;
        if (!werr.empty()) *why += "; writing: " + werr;
    }
    return TxnOutcome::Unverified;
}

bool store_txn_open(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    for (auto& [tid, t] : g_txns)
        if (t.owner == owner) return true;
    return false;
}

namespace {
std::string slot_what(const Slot& s, std::string* field_out, const Field** f_out) {
#if KC_GAMEDATA
    if (s.kind >= GD_KIND_BASE) {
        *f_out = nullptr;
        return gd_slot_what(s, field_out);
    }
#endif
    const Registry& r = reg(s.kind);
    const Entry* e = r.get(s.id);
    std::string what = std::string(r.label) + " " + (e ? e->name : std::to_string(s.id));
    std::string field;
    *f_out = nullptr;
    if (s.field >= 0 && static_cast<size_t>(s.field) < r.schema.fields.size()) {
        *f_out = &r.schema.fields[static_cast<size_t>(s.field)];
        field = (*f_out)->path;
        if (s.kind == KILN_CONTENT_DROPS) field = "[" + std::to_string(s.sub) + "]." + field;
    } else {
        field = s.sub == kSubBlob ? "list" : s.sub == kSubUnlock ? "knowledgeRequirement" : s.sub == KILN_CONTENT_OUTPUTS ? "outputs" : "inputs";
    }
    *field_out = field;
    return what + "." + field;
}
std::string layer_value(const Slot& s, const Field* f, const uint8_t* bytes) {
#if KC_GAMEDATA
    if (s.kind >= GD_KIND_BASE) return gd_layer_value(s, bytes);
#endif
    if (!f) {
        uint32_t n = 0;
        std::memcpy(&n, bytes + 4, 4);
        return "list of " + std::to_string(n);
    }
    return show(*f, decode(*f, bytes));
}
}  // namespace

// The mod a layer belongs to: the one a shared owner put it for, else its owner's ("mod <id>" code, "pack <id>" data
// packs, "blocks:<id>" / "blocks:<id>:kind:<plan>" Kiln.Blocks, "boot:<id>"). Empty: Kiln's own, or not known. Under g_mu.
static std::string layer_mod(const Layer& l) {
    if (!l.mod.empty()) return l.mod;
    const auto it = g_labels.find(l.owner);
    if (it == g_labels.end()) return {};
    if (it->second.rfind("blocks:", 0) == 0) {
        static constexpr size_t kFrom = sizeof "blocks:" - 1;
        return it->second.substr(kFrom, it->second.find(':', kFrom) - kFrom);
    }
    for (const char* p : {"mod ", "pack ", "boot:", "bootpack:", "pending "})
        if (it->second.rfind(p, 0) == 0) return it->second.substr(std::strlen(p));
    return {};
}

// Two layers of one slot that disagree. A clone's definition and its own mod's later layers on it are not a conflict: they
// are one author's, the definition being the clone's starting value (a block writes none until a game VFX's name is known,
// then a rule writes that VFX). Between other layers, a mod's own pack and code included, a disagreement is reported.
namespace {
// The value the layers under layers[i] give (fold's value before it): the bytes of the last layer under it that the fold reads (an
// evaluated layer's hold its last result), else the original.
const uint8_t* value_under(const Slot& s, size_t i) {
    for (size_t k = i; k-- > 0;)
        if (!excluded(s, s.layers[k])) return s.layers[k].bytes;
    return s.original;
}
}  // namespace

std::vector<Conflict> store_conflicts() {
    PhaseTimer pt(PH_CONFLICTS);
    std::lock_guard lock(g_mu);
    std::vector<Conflict> out;
    for (auto& [addr, s] : g_slots) {
        if (s.layers.size() < 2) continue;
        uint8_t scratch[kSlotBytes];
        fold(s, scratch);  // evaluated layers' bytes as they are now
        size_t top = s.layers.size();
        while (top > 0 && excluded(s, s.layers[top - 1])) --top;
        if (top < 2) continue;
        const Layer& win = s.layers[top - 1];
        const std::string win_mod = layer_mod(win);
        std::string field;
        const Field* f = nullptr;
        std::string what;
        for (size_t i = 0; i + 1 < top; ++i) {
            const Layer& l = s.layers[i];
            if (excluded(s, l)) continue;
            // a replayed package's stand-in (content.h kStandInSeq) stands for its archive value, the game's original: a layer over
            // it is no conflict with it, as none over the game's value is (the registry's report names it; review-j3c)
            if (is_standin_seq(l.seq)) continue;
            if (l.owner == win.owner || std::memcmp(l.bytes, win.bytes, s.n) == 0) continue;
            if ((!l.mod.empty() || !win.mod.empty()) && !win_mod.empty() && layer_mod(l) == win_mod) continue;
            // a configs list (config adds: each layer adds its configs after the list below): listed only where a config this layer
            // adds is not the one the game binds (another layer's copy of its id after it, a list put back above it), not where both apply
            if (s.sub == kGdSubAdd && s.n == 8)
                if (const auto lost = gd_list_add_lost; lost && !lost(addr, l.owner, value_under(s, i), l.bytes, scratch)) continue;
            if (what.empty()) what = slot_what(s, &field, &f);
            out.push_back(Conflict{what, win.source, l.source, layer_value(s, f, win.bytes), layer_value(s, f, l.bytes)});
        }
    }
    return out;
}

std::vector<StoreSkipped> store_skipped() {
    std::lock_guard lock(g_mu);
    std::vector<StoreSkipped> out;
    for (const SkippedRaw& r : g_skipped) {
        Slot s;
        s.kind = r.kind, s.id = r.id, s.field = r.field, s.sub = r.sub;
        std::string field;
        const Field* f = nullptr;
        StoreSkipped x;
        x.addr = r.addr, x.kind = r.kind, x.id = r.id, x.mod = r.mod, x.source = r.source, x.revert = r.revert, x.n = r.n;
        std::memcpy(x.was, r.was, sizeof x.was);
        x.what = slot_what(s, &field, &f);  // game debug and member names: diagnostics only, never a report row (P32)
        // the registry's report names the Kiln place instead (registry_live.cpp skipped_text)
        x.text = std::string("a slot Kiln wrote was written by another writer after Kiln's layer: Kiln's ") + (r.revert ? "revert" : "edit") + " not applied";
        out.push_back(std::move(x));
    }
    return out;
}

// ============================================================================================= values ===========

KilnContentValue current_value(const Entry& e, const Field& f) {
    uint8_t b[16] = {};
    rd(e.addr + f.offset, b, f.bytes);
    return decode(f, b);
}

KilnContentValue original_value(const Entry& e, const Field& f) {
    uint8_t b[16] = {};
    if (f.bytes > kSlotBytes || !store_original(e.addr + f.offset, f.bytes, b)) rd(e.addr + f.offset, b, f.bytes);
    return decode(f, b);
}

KilnResult set_field(KilnOwner owner, uint64_t seq, uint32_t kind, const Entry& e, const Field& f,
                     const KilnContentValue& v, const std::string& source, std::string* why, int32_t sub) {
    uint8_t b[8] = {};
    if (f.bytes > 8 || !encode(f, v, b, why)) return KILN_ERR_INVALID_ARGUMENT;
    const Registry& r = reg(kind);
    const int32_t index = static_cast<int32_t>(&f - r.schema.fields.data());
    StoreLeafPuts leaf;  // a schema field is a scalar: no path is resolved through it
    if (!store_put(owner, seq, kind, e.id, index, sub, e.addr + f.offset, f.bytes, b, source)) {
        if (why) *why = "the field is not readable";
        return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

KilnResult recipe_list_header(const Entry& e, uint32_t which, const std::vector<KilnContentStack>& stacks, uint8_t* hb,
                              std::string* why) {
    if (which > KILN_CONTENT_OUTPUTS || stacks.empty() || stacks.size() > 32) {
        *why = "a recipe list has 1..32 entries";
        return KILN_ERR_INVALID_ARGUMENT;
    }
    const Registry& items = reg(KILN_CONTENT_ITEMS);
    const bool in = which == KILN_CONTENT_INPUTS;
    const uint32_t stride = in ? RL.in_stride : RL.out_stride;
    std::vector<uint8_t> buf(stride * stacks.size(), 0);
    for (size_t i = 0; i < stacks.size(); ++i) {
        const KilnContentStack& s = stacks[i];
        uint8_t* p = buf.data() + i * stride;
        if (s.count == 0 || s.count > 65535) {
            *why = "recipe amounts are 1..65535";
            return KILN_ERR_INVALID_ARGUMENT;
        }
        if (s.item) {
            const Entry* it = items.get(s.item);
            if (!it) {
                char b[64];
                std::snprintf(b, sizeof b, "item 0x%08x is not in the item registry", s.item);
                *why = b;
                return KILN_ERR_NOT_FOUND;
            }
            std::memcpy(p + (in ? RL.in_item_ref : RL.out_item_ref), it->guid, 16);
            std::memcpy(p + (in ? RL.in_item : RL.out_item), &s.item, 4);
            std::memcpy(p + (in ? RL.in_count : RL.out_count), &s.count, 4);
        } else if (in && s.category) {
            auto c = g_category_guid.find(s.category);
            if (c == g_category_guid.end()) {
                char b[80];
                std::snprintf(b, sizeof b, "input category 0x%08x is not used by any recipe", s.category);
                *why = b;
                return KILN_ERR_NOT_FOUND;
            }
            std::memcpy(p + RL.in_cat_ref, c->second.data(), 16);
            std::memcpy(p + RL.in_cat, &s.category, 4);
            std::memcpy(p + RL.in_cat_count, &s.count, 4);
        } else {
            *why = in ? "an input needs an item or a category" : "an output needs an item";
            return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    const uintptr_t header = e.addr + (in ? RL.input : RL.output);
    auto* pool = static_cast<uint8_t*>(near_alloc(header, buf.size()));
    if (!pool) {
        *why = "no memory near the recipe data";
        return KILN_ERR_INTERNAL;
    }
    gd::note_moved_list(reinterpret_cast<uintptr_t>(pool), buf.size(), header);
    std::memcpy(pool, buf.data(), buf.size());
    const intptr_t rel = reinterpret_cast<intptr_t>(pool) - static_cast<intptr_t>(header);
    if (rel > INT32_MAX || rel < INT32_MIN) {
        *why = "recipe data out of reach";
        return KILN_ERR_INTERNAL;
    }
    const int32_t off = static_cast<int32_t>(rel);
    const uint32_t n = static_cast<uint32_t>(stacks.size());
    std::memcpy(hb, &off, 4);
    std::memcpy(hb + 4, &n, 4);
    return KILN_OK;
}

KilnResult set_recipe_stacks(KilnOwner owner, uint64_t seq, const Entry& e, uint32_t which,
                             const std::vector<KilnContentStack>& stacks, const std::string& source, std::string* why) {
    uint8_t hb[8];
    if (const KilnResult r = recipe_list_header(e, which, stacks, hb, why); r != KILN_OK) return r;
    const uintptr_t header = e.addr + (which == KILN_CONTENT_INPUTS ? RL.input : RL.output);
    if (!store_put(owner, seq, KILN_CONTENT_RECIPES, e.id, -1, static_cast<int32_t>(which), header, 8, hb, source)) {
        *why = "the recipe is not readable";
        return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

KilnResult set_drop_stacks(KilnOwner owner, uint64_t seq, const Entry& e, const std::vector<KilnContentStack>& stacks,
                           const std::string& source, std::string* why) {
    std::vector<DropStackRef> refs;
    drop_walk_legacy(e.addr, &refs);
    if (refs.size() != stacks.size()) {
        *why = "drop tables keep their stacks: give as many as stacks() returns";
        return KILN_ERR_INVALID_ARGUMENT;
    }
    const Schema& sc = reg(KILN_CONTENT_DROPS).schema;
    const Field* fmin = sc.find("countMin");
    const Field* fmax = sc.find("countMax");
    const Field* fch = sc.find("spawnProbability");
    const Field* fw = sc.find("weight");
    if (!fmin || !fmax || !fch || !fw) {
        *why = "drop-table fields missing";
        return KILN_ERR_UNAVAILABLE;
    }
    for (size_t i = 0; i < refs.size(); ++i) {
        KilnContentStack now{};
        read_drop_stack(refs[i].addr, refs[i].group, &now);
        const KilnContentStack& s = stacks[i];
        if (s.item != now.item) {
            *why = "drop tables keep their items (stack " + std::to_string(i) + ")";
            return KILN_ERR_INVALID_ARGUMENT;
        }
        if (s.count > s.count_max || s.count_max > 100000 || !(s.chance >= 0 && s.chance <= 1) || !(s.weight >= 0)) {
            *why = "stack " + std::to_string(i) + ": need countMin <= countMax <= 100000, chance 0..1, weight >= 0";
            return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    for (size_t i = 0; i < refs.size(); ++i) {
        KilnContentStack now{};
        read_drop_stack(refs[i].addr, refs[i].group, &now);
        const KilnContentStack& s = stacks[i];
        auto put = [&](const Field* f, const void* v) {
            const int32_t idx = static_cast<int32_t>(f - sc.fields.data());
            store_put(owner, seq, KILN_CONTENT_DROPS, e.id, idx, static_cast<int32_t>(i), refs[i].addr + f->offset, 4,
                      static_cast<const uint8_t*>(v), source);
        };
        // Only fields that differ from the original get a layer (or the owner's layer is dropped).
        uint8_t ob[4];
        auto handle = [&](const Field* f, const void* v) {
            const uintptr_t a = refs[i].addr + f->offset;
            if (!store_original(a, 4, ob)) rd(a, ob, 4);
            if (std::memcmp(ob, v, 4) == 0) store_drop(owner, a);
            else put(f, v);
        };
        handle(fmin, &s.count);
        handle(fmax, &s.count_max);
        handle(fch, &s.chance);
        handle(fw, &s.weight);
    }
    return KILN_OK;
}

// ============================================================================================= stack guard =====

bool guard_on() { return g_guard; }

bool guard_set(bool on, std::string* why) {
    if (!E.guard || !E.stack_clamp) {
        if (why) *why = "the stack guard is not available on this build";
        return false;
    }
    if (on == g_guard) return true;
    const bool ok = on ? patch_code_byte(E.stack_clamp, 0x76, 0xEB) : patch_code_byte(E.stack_clamp, 0xEB, 0x76);
    if (!ok) {
        if (why) *why = "the stack clamp's code is not what kiln.content expects";
        return false;
    }
    g_guard = on;
    LOGI("stack guard %s: the game %s cut stacks down to their item's max stack size", on ? "on" : "off",
         on ? "no longer" : "again");
    return true;
}

bool level_guard_on() { return g_level_guard; }

bool level_guard_set(bool on, std::string* why) {
    if (!E.level_guard || !E.level_clamp) {
        if (why) *why = "the item-level guard is not available on this build";
        return false;
    }
    if (on == g_level_guard) return true;
    // cmova ecx,eax -> cmova ecx,ecx: only the upper clamp changes, not perk migration or PideRebalanced.
    const bool ok = on ? patch_code_byte(E.level_clamp, 0xC8, 0xC9) : patch_code_byte(E.level_clamp, 0xC9, 0xC8);
    if (!ok) {
        if (why) *why = "the item-level clamp's code is not what kiln.content expects";
        return false;
    }
    g_level_guard = on;
    LOGI("level guard %s: the game %s cut existing item levels down to their item's max level", on ? "on" : "off",
         on ? "no longer" : "again");
    return true;
}

void level_guard_maybe(const Field& f, const uint8_t* orig, const uint8_t* now) {
    if (g_level_guard || !E.level_guard) return;
    if (decode(f, now).i > decode(f, orig).i) {
        std::string why;
        if (!level_guard_set(true, &why)) LOGW("level guard: %s (reverting a raised maximum item level later lowers saved items)", why.c_str());
    }
}

void guard_maybe(const Field& f, uint32_t kind, const uint8_t* orig, const uint8_t* now) {
    if (g_guard || kind != KILN_CONTENT_ITEMS || !E.guard) return;
    if (decode(f, now).i > decode(f, orig).i) {
        std::string why;
        if (!guard_set(true, &why)) LOGW("stack guard: %s (reverting a raised max stack size later cuts bigger stacks)", why.c_str());
    }
}

}  // namespace kc
