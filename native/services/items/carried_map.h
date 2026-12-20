// SPDX-License-Identifier: MIT
// gate: binder inventoryState (carried pairs: which item entity a saved record came from or went to; no game memory)
// Carried pairs (kiln_items_storage.h "carried item pairs"): the pure part. storage.cpp observes the game's converters
// while a character is in scope and hands each conversion here by its place; this file decides the place from addresses
// alone and reconciles the conversions with the character's final records. Nothing here reads game memory, so the host
// test (tests/carried_map_test.cpp) runs every case on plain structs.
#pragma once
#include "storage_logic.h"
#include <cstdint>
#include <map>
#include <optional>
#include <set>
#include <vector>

namespace kitems::storage::carried {

// Where a converter wrote or read a record, from its address alone.
enum class Where : uint8_t {
    Outside = 0, // neither the character's optionals nor its record list (or not whole elements of them)
    Worn = 1,    // the owned-equipment optional `index`
    List = 2,    // element `index` of the character's record list
    Temp = 3,    // join only: outside the read list; the game's temporary list of worn records (matched by content)
};
struct Spot {
    Where where = Where::Outside;
    uint32_t index = 0;
};

// The addresses a capture or a join scope saw when its converter returned. `list_ptr`/`list_len` are the character's
// record list read at that moment (characters/struct.list: {ptr, length, capacity}), never kept past the call.
inline Spot capture_spot(const Layout& l, uintptr_t character, uintptr_t list_ptr, uint64_t list_len, uintptr_t record) {
    if (!character || !record || l.equip_stride <= 0 || l.record_stride <= 0)
        return {};
    const auto equip0 = character + static_cast<uintptr_t>(l.equip0);
    const auto stride = static_cast<uintptr_t>(l.equip_stride);
    if (record >= equip0 && record < equip0 + 16 * stride && (record - equip0) % stride == 0)
        return {Where::Worn, static_cast<uint32_t>((record - equip0) / stride)};
    const auto rs = static_cast<uintptr_t>(l.record_stride);
    if (list_ptr && list_len <= 248 && record >= list_ptr && record < list_ptr + list_len * rs && (record - list_ptr) % rs == 0)
        return {Where::List, static_cast<uint32_t>((record - list_ptr) / rs)};
    return {};
}
// A join converts records of the read character's list (main and backpack) in place, and the worn ones from a temporary
// list the join apply builds of the present optionals (characters/JoinApply's 16 present-append calls): those addresses
// say nothing about the ordinal, so the record's content decides it (reconcile_join).
inline Spot join_spot(const Layout& l, uintptr_t list_ptr, uint64_t list_len, uintptr_t record) {
    if (!record || l.record_stride <= 0)
        return {};
    const auto rs = static_cast<uintptr_t>(l.record_stride);
    if (list_ptr && list_len <= 248 && record >= list_ptr && record < list_ptr + list_len * rs && (record - list_ptr) % rs == 0)
        return {Where::List, static_cast<uint32_t>((record - list_ptr) / rs)};
    return {Where::Temp, 0};
}

// One conversion seen in scope.
struct Seen {
    Spot spot{};
    bool ok = false;     // the converter succeeded and its record was readable
    uint32_t entity = 0; // capture: the stack's item entity; join: the entity the converter built
    Record record{};     // the record as the converter wrote (capture) or read (join) it
};

inline uint64_t record_hash(const Record& r) {
    std::vector<uint8_t> b;
    if (!canonical_record(r, &b))
        return 0;
    return witness(b);
}
inline bool same_record(const Record& a, const Record& b) {
    return a.slot == b.slot && a.item == b.item && a.count == b.count && a.present == b.present && a.options == b.options;
}

struct Map {
    uint32_t flags = 0, reason = 0;
    std::vector<KilnCarriedPair> pairs;
};
inline Map refused(uint32_t reason) {
    Map m;
    m.flags = KIS_MAP_REFUSED;
    m.reason = reason;
    return m;
}
inline KilnCarriedPair pair_of(uint32_t place, uint32_t index, const Record& r, uint32_t entity, uint32_t flags = 0) {
    KilnCarriedPair p{};
    p.size = sizeof p;
    p.place = place;
    p.index = index;
    p.flags = flags;
    p.item = r.item;
    p.count = r.count;
    p.entity = entity;
    p.slot = r.slot;
    p.record = record_hash(r);
    return p;
}
// A list index of the final records as a place: the main pages' records first, then the backpack's (page_ranges_ok).
inline std::optional<std::pair<uint32_t, uint32_t>> list_place(const Inventory& inv, uint32_t index) {
    if (index < inv.main.size())
        return std::pair{uint32_t(KIS_PLACE_MAIN), index};
    if (index < inv.main.size() + inv.extra.size())
        return std::pair{uint32_t(KIS_PLACE_EXTRA), static_cast<uint32_t>(index - inv.main.size())};
    return std::nullopt;
}
inline const Record& list_record(const Inventory& inv, uint32_t index) {
    return index < inv.main.size() ? inv.main[index] : inv.extra[index - inv.main.size()];
}

// A capture: `saved` is the character the game captured (decoded after Capture returned), `seen` every RecordFromStack
// conversion inside that Capture, in call order. Complete only when each record of `saved` (worn and listed) came from
// exactly one successful conversion at its own place with the same record: the game converts every record it saves this
// way (the worn helper and the page walker), so a record without one, or one at two places, proves nothing.
inline Map reconcile_capture(const Inventory& saved, const std::vector<Seen>& seen, bool overflow) {
    if (overflow)
        return refused(KIS_MAP_REASON_OVERFLOW);
    std::map<uint32_t, const Seen*> worn, list;
    std::set<uint32_t> entities;
    for (const auto& s : seen) {
        if (s.entity && !entities.insert(s.entity).second)
            return refused(KIS_MAP_REASON_DUPLICATE);
        if (!s.ok)
            return refused(KIS_MAP_REASON_FAILED);
        if (s.spot.where == Where::Worn) {
            if (s.spot.index >= 16 || !worn.emplace(s.spot.index, &s).second)
                return refused(s.spot.index >= 16 ? KIS_MAP_REASON_OUTSIDE : KIS_MAP_REASON_DUPLICATE);
        } else if (s.spot.where == Where::List) {
            if (!list.emplace(s.spot.index, &s).second)
                return refused(KIS_MAP_REASON_DUPLICATE);
        } else
            return refused(KIS_MAP_REASON_OUTSIDE);
    }
    Map m;
    for (uint32_t i = 0; i < 16; ++i) {
        auto at = worn.find(i);
        if (!saved.equipment[i]) {
            if (at != worn.end())
                return refused(KIS_MAP_REASON_MISMATCH); // converted, then not saved there
            continue;
        }
        if (at == worn.end())
            return refused(KIS_MAP_REASON_INCOMPLETE);
        if (!same_record(at->second->record, *saved.equipment[i]))
            return refused(KIS_MAP_REASON_MISMATCH);
        m.pairs.push_back(pair_of(KIS_PLACE_WORN, i, *saved.equipment[i], at->second->entity));
    }
    const auto n = static_cast<uint32_t>(saved.main.size() + saved.extra.size());
    if (!list.empty() && list.rbegin()->first >= n)
        return refused(KIS_MAP_REASON_MISMATCH);
    for (uint32_t i = 0; i < n; ++i) {
        auto at = list.find(i);
        if (at == list.end())
            return refused(KIS_MAP_REASON_INCOMPLETE);
        const auto& r = list_record(saved, i);
        if (!same_record(at->second->record, r))
            return refused(KIS_MAP_REASON_MISMATCH);
        auto place = *list_place(saved, i);
        m.pairs.push_back(pair_of(place.first, place.second, r, at->second->entity));
    }
    m.flags = KIS_MAP_COMPLETE;
    return m;
}

// A join: `read` is the character the game read at this join (decoded at characters/Read), `seen` every PideFromRecord
// conversion inside that JoinApply. The game converts only records of items with an item entity, so a record without a
// conversion is normal: carried data can attach only where a conversion exists. A worn conversion names its ordinal by
// content: the one present optional with the same record (a capture's worn helper numbers the worn records' slot bytes,
// so two equal worn records need an edited save). Several matches mark the pair ambiguous and it proves nothing; none
// refuses the map.
inline Map reconcile_join(const Inventory& read, const std::vector<Seen>& seen, bool overflow, bool applied) {
    if (!applied)
        return refused(KIS_MAP_REASON_NOT_APPLIED);
    if (overflow)
        return refused(KIS_MAP_REASON_OVERFLOW);
    Map m;
    std::map<std::pair<uint32_t, uint32_t>, size_t> at;
    std::set<uint32_t> entities;
    for (const auto& s : seen) {
        if (s.entity && !entities.insert(s.entity).second)
            return refused(KIS_MAP_REASON_DUPLICATE);
        if (!s.ok || !s.entity)
            return refused(KIS_MAP_REASON_FAILED);
        uint32_t place = 0, index = 0, flags = 0;
        if (s.spot.where == Where::List) {
            auto p = list_place(read, s.spot.index);
            if (!p)
                return refused(KIS_MAP_REASON_OUTSIDE);
            if (!same_record(s.record, list_record(read, s.spot.index)))
                return refused(KIS_MAP_REASON_MISMATCH);
            place = p->first;
            index = p->second;
        } else if (s.spot.where == Where::Temp) {
            uint32_t matches = 0;
            for (uint32_t i = 0; i < 16; ++i)
                if (read.equipment[i] && same_record(*read.equipment[i], s.record)) {
                    if (!matches)
                        index = i;
                    ++matches;
                }
            if (!matches)
                return refused(KIS_MAP_REASON_OUTSIDE);
            place = KIS_PLACE_WORN;
            if (matches > 1)
                flags |= KIS_PAIR_AMBIGUOUS;
        } else
            return refused(KIS_MAP_REASON_OUTSIDE);
        if (!(flags & KIS_PAIR_AMBIGUOUS) && !at.emplace(std::pair{place, index}, m.pairs.size()).second)
            return refused(KIS_MAP_REASON_DUPLICATE);
        m.pairs.push_back(pair_of(place, index, s.record, s.entity, flags));
    }
    m.flags = KIS_MAP_COMPLETE;
    return m;
}

// The maps a run keeps: a capture's while its batch is held, a join's until its slot's next join. Bounded by the
// batches (16 x 16 captures) and the 16 player slots.
struct Stored {
    KilnCarriedMap head{};
    uint64_t epoch = 0;
    std::vector<std::pair<uint32_t, uint32_t>> stamps; // private to kiln.items: (entity, stamp) at conversion
    std::vector<KilnCarriedPair> pairs;
};
class Store {
    std::map<uint64_t, Stored> captures_; // by capture seq
    std::map<uint64_t, uint64_t> capture_tag_;
    std::map<uint32_t, Stored> joins_; // by player slot

  public:
    void put_capture(uint64_t seq, uint64_t tag, Stored s) {
        s.head.kind = KIS_CARRIED_CAPTURE;
        s.head.seq = seq;
        s.head.tag = tag;
        s.head.pair_count = static_cast<uint32_t>(s.pairs.size());
        captures_[seq] = std::move(s);
        capture_tag_[seq] = tag;
        while (captures_.size() > 256) {
            capture_tag_.erase(captures_.begin()->first);
            captures_.erase(captures_.begin());
        }
    }
    // A released or dropped batch takes its captures' maps with it.
    template <class Live> void keep_batches(Live live) {
        for (auto i = captures_.begin(); i != captures_.end();)
            if (!live(capture_tag_[i->first])) {
                capture_tag_.erase(i->first);
                i = captures_.erase(i);
            } else
                ++i;
    }
    void put_join(uint32_t slot, Stored s) {
        s.head.kind = KIS_CARRIED_JOIN;
        s.head.pair_count = static_cast<uint32_t>(s.pairs.size());
        joins_[slot] = std::move(s);
    }
    void forget_join(uint32_t slot) { joins_.erase(slot); }
    const Stored* find(uint32_t kind, uint64_t id) const {
        if (kind == KIS_CARRIED_CAPTURE) {
            auto i = captures_.find(id);
            return i == captures_.end() ? nullptr : &i->second;
        }
        if (kind == KIS_CARRIED_JOIN)
            for (const auto& [slot, s] : joins_)
                if (s.head.join == id)
                    return &s;
        return nullptr;
    }
    void clear() {
        captures_.clear();
        capture_tag_.clear();
        joins_.clear();
    }
    size_t captures() const { return captures_.size(); }
};

// carried_map's copy-out: the same two-call contract as take_frozen.
inline KilnResult copy_out(const Stored& s, KilnCarriedMap* out, KilnCarriedPair* pairs, uint32_t capacity) {
    *out = s.head;
    out->size = sizeof *out;
    out->pair_count = static_cast<uint32_t>(s.pairs.size());
    if (capacity < s.pairs.size() || (!s.pairs.empty() && !pairs))
        return KILN_ERR_BUFFER_TOO_SMALL;
    if (!s.pairs.empty() && pairs[0].size != sizeof(KilnCarriedPair)) // the array's stride is v1's, always
        return KILN_ERR_INVALID_ARGUMENT;
    for (size_t i = 0; i < s.pairs.size(); ++i)
        pairs[i] = s.pairs[i];
    return KILN_OK;
}

} // namespace kitems::storage::carried
