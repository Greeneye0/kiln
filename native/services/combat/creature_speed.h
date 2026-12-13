// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat.speed's creature attack speed: Kiln's own per-creature rates applied inside the
// game's sequence clock and graph code; the rates are Kiln.CreatureAttackSpeed's values, not game data a mod writes)
// kiln.combat.speed's creature attack speed without the game (header-only: tests/creature_speed_test.cpp checks the same code on the
// host). Since 0.2.0-dev.33 (lane api-cadence). Evidence and design: docs/kiln/services/creature-attack-speed.md.
//
// What it decides, on the same three sites as the players' action speed (no new detour):
//  - the sequence clock (speed/SeqClock): a creature's step is scaled when the creature has a rate (a row of the
//    authority's table), its body is the one the row was made for (kiln.world's lifetime ledger: the incarnation captured
//    when the mod set the rate), and the sequence it runs now is one of its arsenal's attack sequences (the attack
//    index: the sequence ids, FNV-1a-32 of each attack's ActorSequenceResource GUID, read from kiln.creatures'
//    arsenal_info). Every other sequence (hit reactions, stuns, deaths, emotes, anything unknown) runs at 1; so does
//    standalone locomotion. The whole graph advances together during an attack, including blended motion.
//  - the graph binding and evaluation (speed/GraphBind, speed/GraphEval): the creature's graph instance follows the rate
//    its clock recorded in this step or the previous one (as for players);
//  - presentation (a game client's client world): a creature's sequence is scaled only when its replicated runtime id
//    {sequence id, trigger time} equals an attack instance the authority scaled (the in-process authority's records on a
//    host, the server's relayed instances on a joined client). The managed relay matches the viewer's creation
//    tick before publishing here. A reused id can repeat a runtime key. Local serials never travel.
// The classification is cached per creature with the instance it was made for (sequence id, trigger time, the table's
// generation, the incarnation) and made again on any transition.
//
// Threads: the tables are written on a world's thread outside its programs (the authority table and its sweep in the
// server world's Pre, the remote instances and the presentation sweep in the client world's Pre); the hooks read them on
// the game's workers. Every shared word is an atomic; the tables publish through sequence counters, the records through a
// per-slot sequence counter. Bounded: no allocation, no lock and no wait on a hook path.
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <map>
#include <string_view>
#include <vector>

#include "speed_core.h"
#include "services/kiln_spawn.h"  // KilnGuid

namespace kc::speed::creature {

// ---- arithmetic: any finite positive rate; the product saturates to the domain the game's time arithmetic keeps ----
// Not a balance limit (the players' 0.5..10 does not apply here): below kRateFloor a step's time rounds to the 1 ns floor
// anyway, above kRateCeil one step would be more than a day of sequence time.
constexpr float kRateFloor = 1e-6f;
constexpr float kRateCeil = 1e6f;
inline bool usable_rate(float r) { return std::isfinite(r) && r > 0.0f; }
inline float saturate(float r) { return std::clamp(r, kRateFloor, kRateCeil); }

constexpr uint32_t kMaxRows = 1024;      // creatures with a rate at once (KILN_CREATURE_SPEED_ROWS_MAX)
constexpr uint32_t kMaxAttacks = 256;    // attack sequences of one creature's arsenal (an arsenal index is a byte)
constexpr uint32_t kMaxPool = kMaxRows * kMaxAttacks;  // every accepted body can have a distinct full arsenal
constexpr uint32_t kCountBits = 9, kCountMask = (1u << kCountBits) - 1;
static_assert(kMaxAttacks <= kCountMask && kMaxPool <= (1u << (32 - kCountBits)));
constexpr int kReadTries = 64;           // a hook's bound on retries against a writer: then the game's timing, counted

inline uint32_t fnv1a(const uint8_t* p, size_t n) {
    uint32_t h = 0x811c9dc5u;
    for (size_t i = 0; i < n; ++i) h = (h ^ p[i]) * 0x01000193u;
    return h;
}

// ---- the attack index: kiln.creatures' arsenal_info JSON -> the attacks' sequence ids ----
// guid_text (native/services/creatures/catalog.cpp) writes the first three groups little-endian; this reads them back
// into the 16 bytes the game stores, so FNV-1a over them is the game's sequence id.
inline int hex_digit(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}
inline bool guid_from_text(std::string_view s, uint8_t out[16]) {
    if (s.size() != 36 || s[8] != '-' || s[13] != '-' || s[18] != '-' || s[23] != '-') return false;
    uint8_t text[16];
    size_t k = 0;
    for (size_t i = 0; i < s.size() && k < 16;) {
        if (s[i] == '-') {
            ++i;
            continue;
        }
        const int hi = hex_digit(s[i]), lo = i + 1 < s.size() ? hex_digit(s[i + 1]) : -1;
        if (hi < 0 || lo < 0) return false;
        text[k++] = static_cast<uint8_t>(hi << 4 | lo);
        i += 2;
    }
    if (k != 16) return false;
    // text order: g[3] g[2] g[1] g[0] - g[5] g[4] - g[7] g[6] - g[8] g[9] - g[10..15]
    const uint8_t order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    for (size_t i = 0; i < 16; ++i) out[order[i]] = text[i];
    return true;
}

// The sequence ids of the "attacks" array's "sequence" values, sorted and distinct (zero GUIDs left out). false: the text
// has no top-level attacks array or is cut off. Strings, escapes and nesting are followed, so a "sequence" anywhere else
// (a rule's, a problem text, a nested object) is never read.
inline bool attack_sequences(std::string_view j, std::vector<uint32_t>* out) {
    out->clear();
    const auto skip_ws = [&](size_t i) {
        while (i < j.size() && (j[i] == ' ' || j[i] == '\n' || j[i] == '\r' || j[i] == '\t')) ++i;
        return i;
    };
    // the end of the string starting at i (j[i] == '"'): the index of its closing quote, npos when cut off
    const auto string_end = [&](size_t i) {
        for (++i; i < j.size(); ++i) {
            if (j[i] == '\\') ++i;
            else if (j[i] == '"') return i;
        }
        return std::string_view::npos;
    };
    // a key at i: the string's text and the index just past its ':' (npos: not a key)
    const auto key = [&](size_t i, std::string_view* text) {
        const size_t e = string_end(i);
        if (e == std::string_view::npos) return std::string_view::npos;
        *text = j.substr(i + 1, e - i - 1);
        const size_t c = skip_ws(e + 1);
        return c < j.size() && j[c] == ':' ? skip_ws(c + 1) : std::string_view::npos;
    };
    size_t i = 0, attacks = std::string_view::npos;
    int depth = 0;
    while (i < j.size()) {
        const char c = j[i];
        if (c == '"') {
            std::string_view k;
            const size_t v = depth == 1 ? key(i, &k) : std::string_view::npos;
            if (v != std::string_view::npos && k == "attacks") {
                attacks = v;
                break;
            }
            const size_t e = string_end(i);
            if (e == std::string_view::npos) return false;
            i = e + 1;
            continue;
        }
        if (c == '{' || c == '[') ++depth;
        else if (c == '}' || c == ']') --depth;
        ++i;
    }
    if (attacks == std::string_view::npos || attacks >= j.size() || j[attacks] != '[') return false;
    // the array: its objects at depth 2, their keys there
    depth = 0;
    for (i = attacks; i < j.size();) {
        const char c = j[i];
        if (c == '"') {
            std::string_view k;
            const size_t v = depth == 2 ? key(i, &k) : std::string_view::npos;
            if (v != std::string_view::npos && k == "sequence" && v < j.size() && j[v] == '"') {
                const size_t e = string_end(v);
                if (e == std::string_view::npos) return false;
                uint8_t g[16];
                if (guid_from_text(j.substr(v + 1, e - v - 1), g)) {
                    bool zero = true;
                    for (uint8_t b : g) zero &= b == 0;
                    if (!zero) out->push_back(fnv1a(g, 16));
                }
                i = e + 1;
                continue;
            }
            const size_t e = string_end(i);
            if (e == std::string_view::npos) return false;
            i = e + 1;
            continue;
        }
        if (c == '{' || c == '[') {
            ++depth;
        } else if (c == '}' || c == ']') {
            if (--depth == 0) {
                std::sort(out->begin(), out->end());
                out->erase(std::unique(out->begin(), out->end()), out->end());
                return true;
            }
        }
        ++i;
    }
    out->clear();
    return false;  // cut off
}

// ---- the authority's table: creature -> {incarnation, rate, attack sequence ids}; a sparse snapshot ----
// Replaced whole on the server world's thread outside programs (set_creature_rates, the arsenal refresh); read by the hooks.
// A sequence lock publishes it: a reader sees the old or the new table, never a mix, and gives up after kReadTries.
struct RowInput {
    uint32_t entity = 0, incarnation = 0;
    float rate = 1.0f;
    std::vector<uint32_t> attacks;  // sorted, distinct sequence ids (empty: the arsenal is not known; nothing is an attack)
    bool attacks_known = false;
    KilnGuid arsenal{};  // tick-side cache key, never consulted by the hooks
};

struct Hit {
    uint32_t incarnation = 0;
    float rate = 1.0f;
    bool attack = false;   // the sequence id is one of the row's attacks
    uint32_t generation = 0;
};

class CreatureTable {
public:
    // Replaces every row (validated by the caller: entity not a player and distinct, incarnation != 0, rate valid). Rows
    // past kMaxRows are dropped (counted); a row's attacks past kMaxAttacks too; rows of the same arsenal share their ids.
    // Returns how many rows went in.
    uint32_t replace(const RowInput* rows, uint32_t count) {
        uint32_t n = 0, pool = 0;
        std::map<std::vector<uint32_t>, std::pair<uint32_t, uint32_t>> shared;
        std::vector<uint32_t> order(count);
        for (uint32_t i = 0; i < count; ++i) order[i] = i;
        std::sort(order.begin(), order.end(), [&](uint32_t a, uint32_t b) { return rows[a].entity < rows[b].entity; });
        dropped_ = 0;
        scratch_pool_.clear();
        for (uint32_t k = 0; k < count; ++k) {
            const RowInput& in = rows[order[k]];
            if (n >= kMaxRows) {
                ++dropped_;
                continue;
            }
            std::vector<uint32_t> ids = in.attacks;
            if (ids.size() > kMaxAttacks) ids.resize(kMaxAttacks);
            uint32_t off = 0, cnt = 0;
            if (!ids.empty()) {
                auto it = shared.find(ids);
                if (it != shared.end()) {
                    off = it->second.first, cnt = it->second.second;
                } else {
                    off = pool, cnt = static_cast<uint32_t>(ids.size());
                    scratch_pool_.insert(scratch_pool_.end(), ids.begin(), ids.end());
                    pool += cnt;
                    shared.emplace(ids, std::make_pair(off, cnt));
                }
            }
            scratch_[n++] = Row{in.entity, in.incarnation, saturate(in.rate), off, cnt};
        }
        publish(n, pool);
        return n;
    }

    // The row of `entity` and whether `sequence` is one of its attacks. false: no row (or a writer kept the table busy:
    // *busy set, the game's timing this time). Any thread, bounded.
    bool find(uint32_t entity, uint32_t sequence, Hit* out, bool* busy = nullptr) const {
        if (busy) *busy = false;
        if (!entity || !n_.load(std::memory_order_relaxed)) return false;
        for (int tries = 0; tries < kReadTries; ++tries) {
            const uint32_t s1 = seq_.load(std::memory_order_acquire);
            if (s1 & 1u) continue;
            const uint32_t n = std::min(n_.load(std::memory_order_acquire), kMaxRows);
            uint32_t lo = 0, hi = n;
            bool found = false;
            Hit h;
            while (lo < hi) {
                const uint32_t mid = lo + (hi - lo) / 2;
                const uint64_t id = ids_[mid].load(std::memory_order_acquire);
                const uint32_t e = static_cast<uint32_t>(id >> 32);
                if (e == entity) {
                    const uint64_t v = vals_[mid].load(std::memory_order_acquire);
                    h.incarnation = static_cast<uint32_t>(id);
                    h.rate = from_bits(static_cast<uint32_t>(v >> 32));
                    const uint32_t off = static_cast<uint32_t>(v) >> kCountBits, cnt = static_cast<uint32_t>(v) & kCountMask;
                    uint32_t a = 0, b = std::min(cnt, kMaxAttacks);
                    while (a < b && off + a < kMaxPool) {
                        const uint32_t m = a + (b - a) / 2;
                        const uint32_t x = pool_[off + m].load(std::memory_order_acquire);
                        if (x == sequence) {
                            h.attack = true;
                            break;
                        }
                        if (x < sequence) a = m + 1;
                        else b = m;
                    }
                    found = true;
                    break;
                }
                if (e < entity) lo = mid + 1;
                else hi = mid;
            }
            if (seq_.load(std::memory_order_relaxed) != s1) continue;
            h.generation = s1 >> 1;
            if (found) *out = h;
            return found;
        }
        if (busy) *busy = true;
        return false;
    }

    bool any() const { return n_.load(std::memory_order_relaxed) != 0; }
    uint32_t size() const { return n_.load(std::memory_order_relaxed); }
    uint32_t dropped() const { return dropped_; }
    // + 1 per replace (the classification cache's key)
    uint32_t generation() const { return seq_.load(std::memory_order_acquire) >> 1; }

    // Row i (the writer's thread): entity, incarnation, rate and attack count.
    void at(uint32_t i, uint32_t* entity, uint32_t* incarnation, float* rate, uint32_t* attacks) const {
        const uint64_t id = ids_[i].load(std::memory_order_relaxed), v = vals_[i].load(std::memory_order_relaxed);
        *entity = static_cast<uint32_t>(id >> 32), *incarnation = static_cast<uint32_t>(id);
        *rate = from_bits(static_cast<uint32_t>(v >> 32)), *attacks = static_cast<uint32_t>(v) & kCountMask;
    }

private:
    struct Row {
        uint32_t entity, incarnation;
        float rate;
        uint32_t off, cnt;
    };
    void publish(uint32_t n, uint32_t pool) {
        const uint32_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_relaxed);
        for (uint32_t i = 0; i < pool; ++i) pool_[i].store(scratch_pool_[i], std::memory_order_release);
        for (uint32_t i = 0; i < n; ++i) {
            const Row& r = scratch_[i];
            ids_[i].store(static_cast<uint64_t>(r.entity) << 32 | r.incarnation, std::memory_order_release);
            vals_[i].store(static_cast<uint64_t>(bits(r.rate)) << 32 | (r.off << kCountBits) | r.cnt,
                           std::memory_order_release);
        }
        n_.store(n, std::memory_order_release);
        seq_.store(s + 2, std::memory_order_release);
    }
    std::atomic<uint32_t> seq_{0}, n_{0};
    std::atomic<uint64_t> ids_[kMaxRows] = {};   // entity << 32 | incarnation, sorted by entity
    std::atomic<uint64_t> vals_[kMaxRows] = {};  // rate bits << 32 | pool offset << 16 | attack count
    std::atomic<uint32_t> pool_[kMaxPool] = {};
    Row scratch_[kMaxRows];
    std::vector<uint32_t> scratch_pool_;  // writer only, grows with the distinct attack lists
    uint32_t dropped_ = 0;
};

// ---- per run (authority or presentation) and creature: the classified instance, its rate and the step it was seen ----
// Open addressing keyed by entity. A hook claims an empty slot (compare-exchange) and writes only its own creature's slot
// (one entity per program slice); the world's Pre frees slots no step touched lately (sweep). A per-slot sequence counter
// keeps a reader from pairing one creature's instance with another's rate.
struct Instance {
    uint32_t entity = 0, sequence = 0;
    int64_t trigger = 0;
    float rate = 1.0f;
    uint32_t incarnation = 0;  // authority only, never serialized
    uint32_t version = 0;      // slot publication observed by the graph binder
};

class Records {
public:
    static constexpr uint32_t kSlots = 4096;
    static constexpr uint32_t kProbe = 64;

    struct Cache {
        uint32_t sequence = 0, incarnation = 0, generation = 0;
        int64_t trigger = 0;
        float rate = 1.0f;
        bool valid = false;
    };

    // The cache of `entity` (its own writer's thread).
    Cache cached(uint32_t entity) const {
        Cache c;
        const Slot* s = find(entity);
        if (!s) return c;
        c.valid = s->cached.load(std::memory_order_relaxed) != 0;
        c.sequence = s->sequence.load(std::memory_order_relaxed);
        c.trigger = s->trigger.load(std::memory_order_relaxed);
        c.incarnation = s->incarnation.load(std::memory_order_relaxed);
        c.generation = s->generation.load(std::memory_order_relaxed);
        c.rate = from_bits(s->rate.load(std::memory_order_relaxed));
        return c;
    }

    // The step's record of `entity` (its own writer's thread). A rate of 1 for a creature without a slot claims none.
    // false: no room (the creature keeps the game's timing; counted by the caller).
    bool put(uint32_t entity, const Cache& c, uint32_t step) {
        if (!entity) return false;
        Slot* s = find(entity);
        if (!s) {
            if (c.rate == 1.0f) return true;
            s = claim(entity);
            if (!s) return false;
        }
        const uint32_t v = s->ver.load(std::memory_order_relaxed);
        s->ver.store(v + 1, std::memory_order_relaxed);
        s->sequence.store(c.sequence, std::memory_order_release);
        s->trigger.store(c.trigger, std::memory_order_release);
        s->incarnation.store(c.incarnation, std::memory_order_release);
        s->generation.store(c.generation, std::memory_order_release);
        s->rate.store(bits(c.rate), std::memory_order_release);
        s->cached.store(c.valid ? 1u : 0u, std::memory_order_release);
        s->step.store(step, std::memory_order_release);
        s->touched.store(1, std::memory_order_relaxed);
        s->ver.store(v + 2, std::memory_order_release);
        return true;
    }

    // The rate recorded for `entity` in this step or the previous one of the same world, else 1 (the graph binding).
    float recent(uint32_t entity, uint32_t step) const {
        Instance in;
        uint32_t at = 0;
        if (!read(entity, &in, &at)) return 1.0f;
        return step - at <= 1u ? in.rate : 1.0f;
    }

    // The instance `entity` runs now at a rate other than 1, if any (the authority's records: the relay and a host's
    // presentation). Any thread.
    bool instance(uint32_t entity, Instance* out, const uint32_t* step = nullptr) const {
        uint32_t at = 0;
        Instance in;
        if (!read(entity, &in, &at) || in.rate == 1.0f || !in.sequence) return false;
        if (step && *step - at > 1u) return false;
        *out = in;
        return true;
    }

    // Every scaled instance (the relay; the writers' world is outside its programs). Returns how many there are; up to
    // cap copied, in entity order.
    template <class Keep>
    uint32_t instances(Instance* out, uint32_t cap, Keep keep) const {
        std::vector<Instance> all;
        for (const Slot& s : slots_) {
            const uint32_t e = s.key.load(std::memory_order_acquire);
            if (!e) continue;
            Instance in;
            if (instance(e, &in) && keep(in)) all.push_back(in);
        }
        std::sort(all.begin(), all.end(), [](const Instance& a, const Instance& b) { return a.entity < b.entity; });
        for (uint32_t i = 0; i < all.size() && i < cap && out; ++i) out[i] = all[i];
        return static_cast<uint32_t>(all.size());
    }

    // The world's Pre, outside its programs (one thread): frees the slots of creatures no step recorded through more
    // than `max_idle` sweeps, and those `drop` names. Counted in sweeps, not steps: no clock of the world is assumed.
    // Returns how many were freed.
    template <class Drop>
    uint32_t sweep(uint32_t max_idle, Drop drop) {
        uint32_t freed = 0;
        for (Slot& s : slots_) {
            const uint32_t e = s.key.load(std::memory_order_relaxed);
            if (!e) continue;
            if (s.touched.exchange(0, std::memory_order_relaxed)) s.idle = 0;
            else ++s.idle;
            if (s.idle <= max_idle && !drop(e)) continue;
            s.idle = 0;
            const uint32_t v = s.ver.load(std::memory_order_relaxed);
            s.ver.store(v + 1, std::memory_order_relaxed);
            s.rate.store(kOneBits, std::memory_order_release);
            s.sequence.store(0, std::memory_order_release);
            s.trigger.store(0, std::memory_order_release);
            s.cached.store(0, std::memory_order_release);
            s.key.store(0, std::memory_order_release);
            s.ver.store(v + 2, std::memory_order_release);
            ++freed;
        }
        return freed;
    }

    // Everything goes (a world stopped). The writers' world is outside its programs.
    void clear() {
        sweep(0, [](uint32_t) { return true; });
    }

    uint32_t used() const {
        uint32_t n = 0;
        for (const Slot& s : slots_) n += s.key.load(std::memory_order_relaxed) != 0;
        return n;
    }

private:
    struct Slot {
        std::atomic<uint32_t> key{0};  // entity, 0: free
        std::atomic<uint32_t> ver{0};
        std::atomic<uint32_t> sequence{0}, incarnation{0}, generation{0}, cached{0};
        std::atomic<int64_t> trigger{0};
        std::atomic<uint32_t> rate{kOneBits};
        std::atomic<uint32_t> step{0};
        std::atomic<uint32_t> touched{0};  // put since the last sweep
        uint32_t idle = 0;                 // sweeps without a put (the sweeping thread's alone)
    };
    static uint32_t hash(uint32_t e) { return (e * 0x9E3779B1u) >> 20; }  // 12 bits: kSlots
    const Slot* find(uint32_t e) const {
        const uint32_t h = hash(e);
        for (uint32_t i = 0; i < kProbe; ++i) {
            const Slot& s = slots_[(h + i) & (kSlots - 1)];
            const auto key = s.key.load(std::memory_order_acquire);
            if (key == e) return &s;
            // A swept slot has a nonzero version. Only a never-used slot ends a probe chain.
            if (!key && !s.ver.load(std::memory_order_acquire)) return nullptr;
        }
        return nullptr;
    }
    Slot* find(uint32_t e) { return const_cast<Slot*>(static_cast<const Records*>(this)->find(e)); }
    Slot* claim(uint32_t e) {
        const uint32_t h = hash(e);
        for (uint32_t i = 0; i < kProbe; ++i) {
            Slot& s = slots_[(h + i) & (kSlots - 1)];
            uint32_t expected = 0;
            if (s.key.load(std::memory_order_relaxed) == 0 && s.key.compare_exchange_strong(expected, e, std::memory_order_acq_rel))
                return &s;
            if (expected == e) return &s;
        }
        return nullptr;
    }
    bool read(uint32_t entity, Instance* out, uint32_t* step) const {
        const Slot* s = find(entity);
        if (!s) return false;
        for (int tries = 0; tries < kReadTries; ++tries) {
            const uint32_t v1 = s->ver.load(std::memory_order_acquire);
            if (v1 & 1u) continue;
            Instance in;
            in.version = v1;
            in.entity = s->key.load(std::memory_order_acquire);
            in.incarnation = s->incarnation.load(std::memory_order_acquire);
            in.sequence = s->sequence.load(std::memory_order_acquire);
            in.trigger = s->trigger.load(std::memory_order_acquire);
            in.rate = from_bits(s->rate.load(std::memory_order_acquire));
            const uint32_t at = s->step.load(std::memory_order_acquire);
            if (s->ver.load(std::memory_order_relaxed) != v1) continue;
            if (in.entity != entity) return false;  // freed and taken by another creature meanwhile
            *out = in;
            *step = at;
            return true;
        }
        return false;
    }
    Slot slots_[kSlots];
};

// ---- a joined client: the server's scaled instances (kiln:speed CreatureInstances), replaced whole on its main thread ----
class RemoteInstances {
public:
    static constexpr uint32_t kMax = 4096;

    // Replaces every instance (entity and sequence nonzero, rate valid; rows past kMax dropped). Returns how many went in.
    uint32_t replace(const Instance* rows, uint32_t count) {
        uint32_t n = 0;
        for (uint32_t i = 0; i < count && n < kMax; ++i)
            if (rows[i].entity && rows[i].sequence && usable_rate(rows[i].rate) && rows[i].rate != 1.0f) scratch_[n++] = rows[i];
        std::sort(scratch_, scratch_ + n, [](const Instance& a, const Instance& b) {
            return a.entity != b.entity ? a.entity < b.entity : a.sequence != b.sequence ? a.sequence < b.sequence : a.trigger < b.trigger;
        });
        const uint32_t s = seq_.load(std::memory_order_relaxed);
        seq_.store(s + 1, std::memory_order_relaxed);
        for (uint32_t i = 0; i < n; ++i) {
            key_[i].store(static_cast<uint64_t>(scratch_[i].entity) << 32 | scratch_[i].sequence, std::memory_order_release);
            trig_[i].store(scratch_[i].trigger, std::memory_order_release);
            rate_[i].store((static_cast<uint64_t>(scratch_[i].incarnation) << 32) | bits(saturate(scratch_[i].rate)),
                           std::memory_order_release);
        }
        n_.store(n, std::memory_order_release);
        seq_.store(s + 2, std::memory_order_release);
        return n;
    }

    // The rate of exactly this instance, 1 when the server named none. Any thread, bounded.
    float rate(uint32_t entity, uint32_t sequence, int64_t trigger, uint32_t* incarnation = nullptr) const {
        if (!n_.load(std::memory_order_relaxed)) return 1.0f;
        const uint64_t k = static_cast<uint64_t>(entity) << 32 | sequence;
        for (int tries = 0; tries < kReadTries; ++tries) {
            const uint32_t s1 = seq_.load(std::memory_order_acquire);
            if (s1 & 1u) continue;
            const uint32_t n = std::min(n_.load(std::memory_order_acquire), kMax);
            uint32_t lo = 0, hi = n;
            while (lo < hi) {  // lower bound of the complete instance key
                const uint32_t mid = lo + (hi - lo) / 2;
                const uint64_t id = key_[mid].load(std::memory_order_acquire);
                if (id < k || (id == k && trig_[mid].load(std::memory_order_acquire) < trigger)) lo = mid + 1;
                else hi = mid;
            }
            uint64_t r = kOneBits;
            if (lo < n && key_[lo].load(std::memory_order_acquire) == k && trig_[lo].load(std::memory_order_acquire) == trigger)
                r = rate_[lo].load(std::memory_order_acquire);
            if (seq_.load(std::memory_order_relaxed) != s1) continue;
            if (incarnation) *incarnation = static_cast<uint32_t>(r >> 32);
            return from_bits(static_cast<uint32_t>(r));
        }
        return 1.0f;
    }

    bool any() const { return n_.load(std::memory_order_relaxed) != 0; }
    uint32_t size() const { return n_.load(std::memory_order_relaxed); }
    uint32_t generation() const { return seq_.load(std::memory_order_acquire) >> 1; }

private:
    std::atomic<uint32_t> seq_{0}, n_{0};
    std::atomic<uint64_t> key_[kMax] = {};
    std::atomic<int64_t> trig_[kMax] = {};
    std::atomic<uint64_t> rate_[kMax] = {};  // local host incarnation (zero for joined playback) and rate
    Instance scratch_[kMax];
};

// ---- the hooks' creature parts ----
// What the creature path reads of an ActionSequence (kiln.types by name at on_ready; the reviewed builds' values as
// defaults). -1: not readable on this build (the creature path stays off).
struct CLayout {
    int64_t seq_id = 0;           // triggerContext.sequenceRuntimeId.sequenceId (u32)
    int64_t trigger_time = 8;     // triggerContext.sequenceRuntimeId.triggerTime (keen::Time, int64 ns)
    int64_t trigger_type = 0x18;  // triggerContext.triggerType (u16)
    int32_t hit_reaction = -1, death = -1;  // keen::actor::ActionSequenceTrigger HitReaction, Death (-1: the build lacks them)
    uint64_t attack_triggers = 0;  // reflected attack and external launch routes, no reaction or movement routes
    bool ok() const {
        // Only the layouts qualified on both 1321983 builds. Named fields alone do not
        // prove a new offset is readable at the existing sequence tap.
        return attack_triggers && seq_id == 0 && trigger_time == 8 && trigger_type == 0x18 &&
               hit_reaction >= 0 && hit_reaction <= 0xffff &&
               death >= 0 && death <= 0xffff && hit_reaction != death;
    }
    bool excluded(const uint8_t* seq) const {
        uint16_t type = 0;
        std::memcpy(&type, seq + trigger_type, sizeof type);
        return type >= 64 || !(attack_triggers & (uint64_t{1} << type)) || type == hit_reaction || type == death;
    }
};

struct CCounters {
    std::atomic<uint64_t> authority{0};     // authority sequence steps scaled
    std::atomic<uint64_t> presentation{0};  // presentation sequence steps scaled
    std::atomic<uint64_t> graph{0};         // creature graph evaluations scaled
    std::atomic<uint64_t> kept{0};          // rated creatures' steps of a sequence that is no attack (or a hit / death)
    std::atomic<uint64_t> gone{0};          // steps of an id whose body is not the row's any more
    std::atomic<uint64_t> busy{0};          // a table or the ledger gave no answer: the game's timing that step
    std::atomic<uint64_t> full{0};          // no record slot was free: the game's timing
    std::atomic<uint64_t> unmarked{0};      // creature steps outside a wrap's mark (left alone)
};

// Creature jobs can trail the bind across an interruption, a publication or an id reuse.
// Bind the record, never a bare rate. One bounded reader and a nonblocking writer per slot.
// If another binder wins the same slot, the graph keeps game timing.
class CreatureBindings {
public:
    struct Record {
        uint32_t actor = 0, scope = 0, step = 0, version = 0, table = 0, remote = 0;
    };

    void put(uintptr_t instance, Record record, uint32_t now) {
        if (!instance) return;
        const uint32_t h = hash(instance);
        Slot* reuse = nullptr;
        uint32_t old_version = 0;
        for (uint32_t i = 0; i < kProbe; ++i) {
            Slot& s = slots_[(h + i) & (kSlots - 1)];
            const auto v = s.ver.load(std::memory_order_acquire);
            const auto key = s.key.load(std::memory_order_acquire);
            if (key == instance || !key) {
                if (key || record.actor) store(s, v, instance, record, now);
                return;
            }
            if (record.actor && !reuse) {
                const uint32_t age = now - s.stamp.load(std::memory_order_relaxed);
                if (age > Bindings::kReuseAgeMs && age < 0x80000000u) reuse = &s, old_version = v;
            }
        }
        if (reuse) store(*reuse, old_version, instance, record, now);
    }

    Record get(uintptr_t instance, uint32_t now) const {
        if (!instance) return {};
        const uint32_t h = hash(instance);
        for (uint32_t i = 0; i < kProbe; ++i) {
            const Slot& s = slots_[(h + i) & (kSlots - 1)];
            const auto v = s.ver.load(std::memory_order_acquire);
            const auto key = s.key.load(std::memory_order_acquire);
            if (!key) return {};
            if (key != instance) continue;
            if ((v & 1u) || now - s.stamp.load(std::memory_order_acquire) > Bindings::kMaxAgeMs) return {};
            Record r{s.actor.load(std::memory_order_acquire), s.scope.load(std::memory_order_acquire),
                     s.step.load(std::memory_order_acquire), s.version.load(std::memory_order_acquire),
                     s.table.load(std::memory_order_acquire), s.remote.load(std::memory_order_acquire)};
            return s.ver.load(std::memory_order_relaxed) == v ? r : Record{};
        }
        return {};
    }

private:
    static constexpr uint32_t kSlots = 8192, kProbe = 64;
    struct Slot {
        std::atomic<uintptr_t> key{0};
        std::atomic<uint32_t> ver{0}, stamp{0}, actor{0}, scope{0}, step{0}, version{0}, table{0}, remote{0};
    };
    static uint32_t hash(uintptr_t p) { return static_cast<uint32_t>((p >> 4) * 0x9E3779B97F4A7C15ull >> 40); }
    static void store(Slot& s, uint32_t v, uintptr_t key, Record r, uint32_t stamp) {
        if ((v & 1u) || !s.ver.compare_exchange_strong(v, v + 1, std::memory_order_acq_rel)) return;
        s.key.store(key, std::memory_order_release);
        s.actor.store(r.actor, std::memory_order_release);
        s.scope.store(r.scope, std::memory_order_release);
        s.step.store(r.step, std::memory_order_release);
        s.version.store(r.version, std::memory_order_release);
        s.table.store(r.table, std::memory_order_release);
        s.remote.store(r.remote, std::memory_order_release);
        s.stamp.store(stamp, std::memory_order_release);
        s.ver.store(v + 2, std::memory_order_release);
    }
    Slot slots_[kSlots];
};

// What a creature hook needs from the process (action_speed.cpp binds them; tests fake them).

struct CEnv {
    CreatureBindings* bindings = nullptr;
    const CreatureTable* table = nullptr;
    Records* authority = nullptr;             // the authority's records (server world)
    Records* presentation = nullptr;          // the client world's records
    const RemoteInstances* remote = nullptr;  // the instances the authority scaled, as the managed relay keeps them
    // kiln.world's ledger: 1 the body is exactly this incarnation, 0 another body or none, -1 no answer now
    int (*alive)(uint32_t entity, uint32_t incarnation) = nullptr;
    CLayout L{};
    bool presentation_on = false;             // the client sites and the client world's wraps are there
    bool active() const { return (table && table->any()) || (remote && remote->any()); }
};

// The step's elapsed time of a creature at the authority (sites 01/02 in a SERVER run). `seq` = the ActionSequence,
// `elapsed` = the step's ns, `step` = the world's. Returns the rate applied (1: none).
inline float authority_clock(uint32_t entity, const uint8_t* seq, int64_t* elapsed, uint32_t step, const CEnv& env, CCounters& c) {
    if (!env.table || !env.table->any() || !env.authority || !seq || !elapsed || !env.L.ok()) return 1.0f;
    uint32_t sequence = 0;
    int64_t trigger = 0;
    std::memcpy(&sequence, seq + env.L.seq_id, 4);
    std::memcpy(&trigger, seq + env.L.trigger_time, 8);
    if (env.L.excluded(seq)) {
        env.authority->put(entity, Records::Cache{}, step);
        c.kept.fetch_add(1, std::memory_order_relaxed);
        return 1.0f;
    }
    Hit hit;
    bool busy = false;
    if (!env.table->find(entity, sequence, &hit, &busy)) {
        if (busy) c.busy.fetch_add(1, std::memory_order_relaxed);
        // no row (any more): a record left from before goes to 1, so the graph stops following it
        env.authority->put(entity, Records::Cache{}, step);
        return 1.0f;
    }
    Records::Cache cache = env.authority->cached(entity);
    const bool same_instance = cache.valid && cache.sequence == sequence && cache.trigger == trigger &&
                               cache.incarnation == hit.incarnation && cache.generation == hit.generation;
    // A cached sequence never proves the body is still alive. A busy or unavailable ledger skips this step.
    const int alive = env.alive ? env.alive(entity, hit.incarnation) : -1;
    if (alive != 1) {
        (alive == 0 ? c.gone : c.busy).fetch_add(1, std::memory_order_relaxed);
        env.authority->put(entity, Records::Cache{}, step);
        return 1.0f;
    }
    float rate = 1.0f;
    if (same_instance) {
        rate = cache.rate;
    } else {
        rate = hit.attack && sequence != 0 ? hit.rate : 1.0f;
        cache.valid = true, cache.sequence = sequence, cache.trigger = trigger, cache.incarnation = hit.incarnation;
        cache.generation = hit.generation, cache.rate = rate;
    }
    if (!env.authority->put(entity, cache, step)) {
        c.full.fetch_add(1, std::memory_order_relaxed);
        return 1.0f;
    }
    if (rate == 1.0f) {
        c.kept.fetch_add(1, std::memory_order_relaxed);
        return 1.0f;
    }
    const int64_t before = *elapsed;
    *elapsed = scale_elapsed(*elapsed, rate);
    if (*elapsed != before) c.authority.fetch_add(1, std::memory_order_relaxed);
    return rate;
}

// An id can retire after the sequence ran, before a bind, the host viewer or a relay poll.
inline bool current(const CEnv& env, const Instance& in) {
    Hit hit;
    return env.table && env.table->find(in.entity, in.sequence, &hit) && hit.attack && hit.incarnation == in.incarnation &&
           hit.rate == in.rate && env.alive && env.alive(in.entity, in.incarnation) == 1;
}

inline float viewer_rate(const CEnv& env, uint32_t entity, uint32_t sequence, int64_t trigger) {
    const bool host = env.table && env.table->any();
    Instance in;
    if (host && env.authority && env.authority->instance(entity, &in) && in.sequence == sequence && in.trigger == trigger)
        return current(env, in) ? in.rate : 1.0f;
    // The host can still be watching a previous swing. Validate that swing's own
    // body, attack and rate independently of any newer attack of the same id.
    uint32_t body = 0;
    const auto rate = env.remote ? env.remote->rate(entity, sequence, trigger, &body) : 1.0f;
    if (!body) return host ? 1.0f : rate;
    return host && current(env, Instance{entity, sequence, trigger, rate, body}) ? rate : 1.0f;
}

// The same in the client world (site 01 in a CLIENT run): only an instance the authority scaled, matched exactly by
// {entity, sequence id, trigger time} (a host's own authority records first, then the relayed list).
inline float presentation_clock(uint32_t entity, const uint8_t* seq, int64_t* elapsed, uint32_t step, const CEnv& env, CCounters& c) {
    if (!env.presentation_on || !env.presentation || !seq || !elapsed || !env.L.ok()) return 1.0f;
    const bool host = env.authority && env.table && env.table->any();
    const bool remote = env.remote && env.remote->any();
    if (!host && !remote) return 1.0f;
    uint32_t sequence = 0;
    int64_t trigger = 0;
    std::memcpy(&sequence, seq + env.L.seq_id, 4);
    std::memcpy(&trigger, seq + env.L.trigger_time, 8);
    const float rate = sequence && !env.L.excluded(seq) ? viewer_rate(env, entity, sequence, trigger) : 1.0f;
    Records::Cache rec;
    rec.valid = true, rec.sequence = sequence, rec.trigger = trigger, rec.rate = rate;
    if (!env.presentation->put(entity, rec, step)) {
        c.full.fetch_add(1, std::memory_order_relaxed);
        return 1.0f;
    }
    if (rate == 1.0f) return 1.0f;
    const int64_t before = *elapsed;
    *elapsed = scale_elapsed(*elapsed, rate);
    if (*elapsed != before) c.presentation.fetch_add(1, std::memory_order_relaxed);
    return rate;
}

// The graph binding's rate for a creature's graph (site 06): the run's record of this step or the previous one.
inline float graph_rate(uint8_t scope, uint32_t actor, uint32_t step, const CEnv& env, const uint32_t* version = nullptr) {
    if (!actor || is_player(actor)) return 1.0f;
    Instance in;
    if (scope == kAuthority && env.authority && env.authority->instance(actor, &in, &step) &&
        (!version || in.version == *version) && current(env, in))
        return in.rate;
    if (scope == kPresentation && env.presentation_on && env.presentation && env.presentation->instance(actor, &in, &step) &&
        (!version || in.version == *version) && viewer_rate(env, actor, in.sequence, in.trigger) == in.rate)
        return in.rate;
    return 1.0f;
}

// ---- the three hook bodies with creatures (action_speed.cpp's hk_seq, hk_bind, hk_eval call these) ----
// While no creature has a rate and no relayed instance is kept, each is exactly speed_core.h's player body. A player is
// always handed to that body unchanged (its bytes, records and counters are the players' alone).

// Sites 01/02.
inline void seq_clock_all(KilnRegisters& r, const Layout& L, const Env& env, Counters& c, const CEnv& ce, CCounters& cc,
                          SeqSeen* seen = nullptr) {
    if (!ce.active()) return seq_clock(r, L, env, c, seen);
    if (env.mark.program != kProgSim || env.mark.scope == kScopeNone) {
        if (env.rates->scaling()) return seq_clock(r, L, env, c, seen);  // the players' own count
        cc.unmarked.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    const uint32_t entity = env.entity_of(r.rbx);
    if (is_player(entity)) return seq_clock(r, L, env, c, seen, entity);
    if (!entity) return;
    const auto* seq = reinterpret_cast<const uint8_t*>(reg_by_index(r, L.seq_reg));
    auto* elapsed = reinterpret_cast<int64_t*>(r.rax);
    if (env.mark.scope == kAuthority) authority_clock(entity, seq, elapsed, env.mark.step, ce, cc);
    else if (env.mark.scope == kPresentation) presentation_clock(entity, seq, elapsed, env.mark.step, ce, cc);
    // prediction: a guest predicts its own player only; creatures keep the game's timing there
}

// Site 06.
inline void graph_bind_all(KilnRegisters& r, const Layout& L, const Env& env, const CEnv& ce) {
    if (!ce.active()) return graph_bind(r, L, env);
    if (env.mark.program != kProgGraph || env.mark.scope == kScopeNone || !r.rax) return;
    const int64_t slot = env.mark.scope == kPresentation ? L.client_actor : L.server_actor;
    if (!slot || !r.rbp) return;
    uint32_t actor = 0;
    std::memcpy(&actor, reinterpret_cast<const uint8_t*>(r.rbp) + slot, 4);
    // Rebinding the pointer to the other kind of actor clears its old entry, without allocating a slot.
    const bool player = is_player(actor);
    const float rate = player && env.rates->scaling() && run_allows(env.mark.scope, actor, env.local_player)
                           ? env.records->recent(env.mark.scope, actor, env.mark.step)
                           : 1.0f;
    env.bindings->put(r.rax, rate, env.now_ms);
    CreatureBindings::Record record;
    const auto scope = env.mark.scope;
    const auto* records = scope == kAuthority ? ce.authority : scope == kPresentation && ce.presentation_on ? ce.presentation : nullptr;
    if (!player && actor && records) {
        record.table = ce.table ? ce.table->generation() : 0;
        record.remote = scope == kPresentation && ce.remote ? ce.remote->generation() : 0;
        Instance in;
        if (records->instance(actor, &in, &env.mark.step)) {
            record.actor = actor, record.scope = scope, record.step = env.mark.step, record.version = in.version;
        }
    }
    ce.bindings->put(r.rax, record, env.now_ms);
}

// Site 09.
inline void graph_eval_all(KilnRegisters& r, const Env& env, Counters& c, const CEnv& ce, CCounters& cc) {
    if (!ce.active()) return graph_eval(r, env, c);
    if ((r.r8 & 0xFF) != 0) return;
    float rate = env.rates->scaling() ? env.bindings->get(r.rcx, env.now_ms) : 1.0f;
    const bool player = rate != 1.0f;
    if (!player) {
        const auto b = ce.bindings->get(r.rcx, env.now_ms);
        if (!b.actor || b.table != (ce.table ? ce.table->generation() : 0) ||
            (b.scope == kPresentation && b.remote != (ce.remote ? ce.remote->generation() : 0))) return;
        rate = graph_rate(static_cast<uint8_t>(b.scope), b.actor, b.step, ce, &b.version);
    }
    if (rate == 1.0f) return;
    float s;
    std::memcpy(&s, r.xmm3.bytes, 4);
    const float t = scale_delta(s, rate);
    if (bits(t) == bits(s)) return;
    std::memcpy(r.xmm3.bytes, &t, 4);
    (player ? c.graph : cc.graph).fetch_add(1, std::memory_order_relaxed);
}

}  // namespace kc::speed::creature
