// SPDX-License-Identifier: MIT
// A mod's own marker kinds on the game's map (kiln.markers.map v5; GitHub issue 453). A kind is a marker type the game
// does not know: Kiln answers the game's own question for a type's record (markers.typeRecord) with a record made from
// the kind's base type, and adds the kind to the map filter's list after each client step. The game's filter keeps its
// hidden types in a list that is saved with the character, so a kind's choice never goes there: Kiln takes the player's
// click for a kind itself (markers.typeFilterSet) and follows the filter's "only this one" and "all" (typeFilterSolo,
// typeFilterReset). Pure parts here (tests/marker_kinds_test.cpp); docs/re/map.md, "The map filter's list".
#ifndef KILN_MARKERS_MARKER_KINDS_H
#define KILN_MARKERS_MARKER_KINDS_H
#include <array>
#include <atomic>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "catalog.h"
#include "kiln_api.h"
#include "services/kiln_markers_map.h"

namespace kmk {

using TypeRecord = std::array<uint8_t, kTypeRecordSize>;

struct Kind {
    uint32_t type = 0, base = 0;
    uint32_t flags = 0;  // KILN_MARKER_KIND_*, without LISTED
    float scale = 1;
    uint32_t rgba = 0, category = 0;
    bool on = true;
    std::array<uint8_t, 16> image{};
    KilnOwner owner = 0;
    std::string key, name;
    const TypeRecord* record = nullptr;  // never moved or freed: the map keeps pointers to a type's record
};

// All kinds at one moment. Immutable once published.
struct KindSet {
    std::vector<Kind> kinds;  // by type
    std::vector<std::pair<uint32_t, const TypeRecord*>> records;  // by type, also of the kinds that are gone
    const Kind* find(uint32_t type) const;
    const TypeRecord* record(uint32_t type) const;  // null: never a kind
};

// FNV-1a over the key's bytes, advancing past zero and occupied ids.
uint32_t kind_type_id(std::string_view key, const std::unordered_set<uint32_t>& taken);
// The record the game gets for a kind: the base type's with the kind's id, picture, size, dot, fog and filter fields.
TypeRecord kind_record(const Kind& k, const TypeRecord& base);

class Kinds {
public:
    KilnResult add(KilnOwner owner, const KilnMarkerKind& in, const Catalog& catalog, uint32_t* type);
    KilnResult remove(KilnOwner owner, uint32_t type);
    void drop(KilnOwner owner);  // retires the owner under add's lock
    KilnResult copy(KilnMarkerKind* out, uint32_t capacity, uint32_t* count) const;
    // One kind on or off; by_player goes to the callbacks. NOT_FOUND: no such kind.
    KilnResult set_on(uint32_t type, bool on, bool by_player);
    void solo(uint32_t type);  // the player's "only this one": every kind in the filter but that one is off
    void all_on();             // and "all"
    KilnResult subscribe(KilnOwner owner, KilnMarkerKindFilterFn fn, void* user);

    std::shared_ptr<const KindSet> get() const;
    uint64_t generation() const { return generation_.load(std::memory_order_acquire); }
    bool any() const { return any_.load(std::memory_order_relaxed); }
    bool has(uint32_t type) const;
    // The base type of a kind that is there or was: what its markers draw as without it. 0: never a kind.
    uint32_t base_of(uint32_t type) const;
    const TypeRecord* lookup(uint32_t type) const;
    bool can_solo(uint32_t type, bool enabled) const;
    void set_listed(std::vector<uint32_t> types);  // the step: which are in the filter's list now
    // Calls the owners' callbacks for the changes since the last call, on the caller's thread, without a lock.
    void deliver();

private:
    struct Change {
        uint32_t type;
        bool on, by_player;
    };
    struct Subscriber {
        KilnMarkerKindFilterFn fn;
        void* user;
    };
    struct Entry {
        Kind kind;
        uint64_t order;
    };
    bool switch_locked(Entry& e, bool on, bool by_player);
    void publish_locked();
    mutable std::mutex mu_;
    std::vector<Entry> kinds_;  // oldest first
    std::set<TypeRecord> records_;  // every record given out so far, each once
    struct Known {
        uint32_t base = 0, type = 0;
        const Known* next = nullptr;
        std::atomic<const TypeRecord*> record{nullptr};
    };
    // The draw sees only these append-only chains. Map nodes and records live as long as the hook.
    std::array<std::atomic<const Known*>, 256> buckets_{};
    std::map<uint32_t, Known> known_;  // by type, also the kinds that are gone
    std::unordered_map<std::string, uint32_t> ids_;  // key -> type, for the life of the process
    std::unordered_set<uint32_t> listed_;
    std::unordered_set<KilnOwner> retired_;
    std::unordered_map<KilnOwner, Subscriber> subscribers_;
    std::vector<Change> changes_;
    uint64_t next_ = 1;
    std::shared_ptr<const KindSet> set_ = std::make_shared<KindSet>();
    std::atomic<uint64_t> generation_{0};
    std::atomic<bool> any_{false}, changed_{false};
};

// ---- the filter's list ----------------------------------------------------------------------------------------------------
// {u32 type, u8 category, u8 on, 2 unused} each, a count byte apart from it, sorted by category (sigdb markers/filter.*).
struct FilterLayout {
    int64_t list = 0, count = 0;  // in the UI play data
    uint32_t capacity = 0, category = 0, on = 0;
    static constexpr uint32_t kEntry = 8;
};
enum class FilterState { Same, Changed, Refused };  // Refused: a count above the capacity, nothing written
// Puts the kinds that belong in the filter into the game's list, each after the last entry of its category, and takes
// out the ones that do not (`put`: the types an earlier call put in; updated). The game's own entries keep their order
// and bytes. Kinds the capacity has no room for stay out. *left_out: how many.
FilterState sync_filter(uint8_t* ui, const FilterLayout& layout, const KindSet& set, std::vector<uint32_t>* put,
                        uint32_t* left_out);

Kinds& marker_kinds();  // the process's (never destroyed)

// ---- the glue (marker_kinds.cpp; surfaces.cpp calls it on the client's main thread) ------------------------------------
void marker_kinds_setup();       // surfaces_ready: the guards and the capability row markers.kinds
bool marker_kinds_on();          // the game knows the kinds: their markers may carry the kind's type
bool marker_kinds_wanted();      // a kind is there, or an entry of one is still in the filter's list
// The end of a client step: takes the newest kinds, hooks the game at the first one, puts them into the filter's list.
// The caller holds the fault guard. True: the map's cached looks are old.
bool marker_kinds_step(uint8_t* ui);
void marker_kinds_reset();       // another world or UI object: the list starts without entries of ours
void marker_kinds_fault();       // the step faulted: off until the game restarts
const KindSet& marker_kinds_now();  // the kinds of the last step

}  // namespace kmk
#endif
