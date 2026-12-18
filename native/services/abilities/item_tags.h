// SPDX-License-Identifier: MIT
// kiln.abilities: the entity tags of a used item's trigger (since 0.2.0-dev.33.17, kiln#339; docs/re/abilities.md "The
// entity tags of an item's trigger"). Portable (no Windows headers): tests/item_tags_test.cpp runs it on synthetic
// ItemInfo and sequence bytes against a fake kiln.types; abilities.cpp's used_item_tags() reads the game's resources
// through kiln.assets and hands them here.
//
// A weapon's attack sequence gates its hits on the trigger's entity tags (ActionSequenceTriggerContext.entityTags, 8
// tags): Weapon_T4_1H_Sword_01's Attack_Player_1H_Single_LightChain1 runs its damage event only with the sword's own tag
// (kiln#339: 0 hits of 71 swings without it). The game puts the tags there when it triggers an item's sequence
// (server 27410843):
//  - the hand use (0xb7470, the player's attack and item use) picks the item's sequence entry (0x164110: the entries of
//    ItemInfo.sequences with the pressed trigger; an entry whose requiredSkill is not unlocked, whose forbiddenSkill is,
//    or whose requirement bits fail is out; of the rest the one with the most satisfied conditions, the first on a tie),
//    triggers it (0x379e0 / 0x37b60) and adds the entry's combinedEntityTags (0xb7d33..0xb7d6b through 0x373b0: each tag
//    not already there into the first free of the 8). Then player-only extras (0xb7d70..0xb7e77).
//  - the ranged trigger (0xd9960) picks the entry from the ammunition item first and the weapon second (0x210f10),
//    triggers it (0x37900 at 0xdb180), clears the tags (0xdb4df), adds the weapon's ItemInfo.equipment
//    .itemSequencesEntityTag (0xdb4f0..0xdb508), then the entry's combinedEntityTags (0xdb50d..0xdb544). Then a
//    state-dependent constant and the sequence's chain-variation tag.
//  - a combo follow-up (0x35f90): a press during a sequence copies the press's own trigger context (0x364b9..0x36555),
//    tags included, into the follow-up slot and puts the follow-up's sequence id in it (0x365d1): the follow-up plays
//    with the tags of the item's entry for the press's trigger.
// combinedEntityTags is the entry's sequenceEntityTag, its extraSequenceEntityTags and the item's equipment tag, baked
// (213 of the game's 6724 entries have a tag only there), so it is the list read here.
//
// What Kiln does for a sequence played with a used item (item_use, sequence_play_used), players and NPCs alike, from the
// data alone (no skill, no state: the call names the sequence, not an input):
//  1. the entry: the used item's entry whose sequence is the one played (sequenceId, or FNV-1a of its sequence GUID).
//     With ammunition the ammunition's entry first, then the weapon's (the ranged trigger's order). Of several: an entry
//     without a specialInteractionType first (the hand use's picker is called with none, 0xb78b2: a plain press), then
//     the least demanding (fewest requirement bits, required and forbidden skills), then the first: the plain attack
//     beside an airborne or skill variant of the same sequence. item_use ranks entries with trigger Primary first (it is
//     a Primary use). The game's picker takes the most satisfied entry instead, which needs the actor's state; for a
//     standing actor (grounded, with or without a target or skills) the two give the same tags on every item of server
//     27410843 (4,386 items), so the difference is only an airborne or dodging actor's (docs/re/abilities.md).
//  2. no entry for the sequence: a combo follow-up. The chains from the item's entries' sequences are searched breadth
//     first (at most 8 links deep, 64 sequences read) for a SetActionOportunity whose followUp is the sequence; its
//     trigger picks the entry (the same rank among the entries with that trigger, ammunition first). On server 27410843
//     no follow-up is reached through two triggers whose entries carry different tags, so the search order never
//     changes the answer there.
//  3. the tags: with ammunition the weapon's equipment tag first, then the entry's combinedEntityTags (the ranged
//     trigger's order); without, the entry's combinedEntityTags (the hand use's). Empty and repeated tags are skipped,
//     8 at most (the game's 0x373b0 drops a ninth). No entry found: no tags (as before).
// Not copied: the player-only extras of the hand use, the ranged trigger's state constant and chain-variation tag, the
// follow-up's state tags (0x3639b..0x364a2): they depend on the player's input and state, not on the item.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <tuple>
#include <utility>
#include <vector>

#include "item_use.h"

namespace kab::tags {

struct Guid {
    uint8_t b[16] = {};
    bool empty() const {
        for (uint8_t x : b)
            if (x) return false;
        return true;
    }
    bool operator==(const Guid& o) const { return std::memcmp(b, o.b, 16) == 0; }
};

inline uint32_t fnv1a(const uint8_t* p, size_t n) {
    uint32_t h = 0x811C9DC5u;
    for (size_t i = 0; i < n; ++i) h = (h ^ p[i]) * 0x01000193u;
    return h;
}

// Every offset, size and hash the derivation reads, from this build's reflection (kiln.types).
struct Layout {
    uint32_t item_type = 0;  // keen::ItemInfo's type hash: the KilnAssetKey type of an item's resource
    uint32_t seq_type = 0;   // keen::actor::ActorSequenceResource's
    // ItemInfo
    uint32_t sequences = 0;  // .sequences (BlobArray<ItemSequence>)
    int64_t equip_tag = -1;  // .equipment.itemSequencesEntityTag (16 bytes); -1: not in the reflection (no equipment tag)
    // ItemSequence (elem bytes)
    uint32_t elem = 0, seq_id = 0, sequence = 0, trigger = 0, requirements = 0, required = 0, forbidden = 0;
    uint32_t tags = 0, tag_elem = 0;  // .combinedEntityTags (BlobArray<EntityTagReferenceEntry>), its element size
    int64_t sit = -1;  // .specialInteractionType (1 byte); -1: not in the reflection (every entry ranks as a plain press)
    // the follow-up search: ActorSequenceResource.subSequences, ActorSubSequenceResource.events, SetActionOportunity
    uint32_t subs = 0, sub_elem = 0, events = 0, opp_type = 0, opp_size = 0, opp_trigger = 0, follow_up = 0;
    bool follow = false;  // the follow-up search's part resolved (without it: entries of the sequence itself only)
};

namespace detail {
inline const KilnType* type_of(const KilnTypesApi* t, const char* name, KilnTypeInfo* info) {
    return use::strip(t, t->type_by_name(use::kstr(name)), info);
}
// The element size of an array field (BlobArray, StaticArray: the field's type's inner type); 0 when unknown.
inline uint32_t elem_of(const KilnTypesApi* t, const KilnType* field_type) {
    KilnTypeInfo ti{}, ei{};
    if (!use::strip(t, field_type, &ti) || !ti.inner || !use::strip(t, ti.inner, &ei)) return 0;
    return ei.type_size;
}
}  // namespace detail

// Fills *L from kiln.types. False with a reason when the item part is missing (the follow-up part is optional).
inline bool resolve(const KilnTypesApi* t, Layout* L, char* why, size_t cap) {
    *L = Layout{};
    if (!t || !t->type_by_name || !t->type_info || !t->type_field) return std::snprintf(why, cap, "kiln.types is not loaded"), false;
    KilnTypeInfo item{}, iseq{}, sres{}, ssub{}, opp{};
    const char* IS = "keen::ItemSequence";
    if (!detail::type_of(t, "keen::ItemInfo", &item) || !detail::type_of(t, IS, &iseq) || item.kind != KILN_TYPE_STRUCT ||
        iseq.kind != KILN_TYPE_STRUCT || !item.hash || !iseq.type_size)
        return std::snprintf(why, cap, "keen::ItemInfo or keen::ItemSequence is not in this build's reflection"), false;
    L->item_type = item.hash;
    L->elem = iseq.type_size;
    uint32_t n = 0;
    const KilnType* ft = nullptr;
    const int64_t seqs = use::field_path(t, "keen::ItemInfo", "sequences", &n, &ft);
    if (seqs < 0 || n != 8 || detail::elem_of(t, ft) != L->elem)
        return std::snprintf(why, cap, "ItemInfo.sequences is not in this build's reflection"), false;
    L->sequences = static_cast<uint32_t>(seqs);
    struct Want {
        const char* name;
        uint32_t size;
        uint32_t* out;
    };
    const Want want[] = {{"sequenceId", 4, &L->seq_id},     {"sequence", 16, &L->sequence},
                         {"triggeredBy", 2, &L->trigger},   {"requirements", 2, &L->requirements},
                         {"requiredSkill", 16, &L->required}, {"forbiddenSkill", 16, &L->forbidden}};
    for (const Want& w : want) {
        const int64_t off = use::field_path(t, IS, w.name, &n);
        if (off < 0 || n != w.size || static_cast<uint64_t>(off) + w.size > L->elem)
            return std::snprintf(why, cap, "ItemSequence.%s is not in this build's reflection", w.name), false;
        *w.out = static_cast<uint32_t>(off);
    }
    const int64_t tags = use::field_path(t, IS, "combinedEntityTags", &n, &ft);
    L->tag_elem = detail::elem_of(t, ft);
    if (tags < 0 || n != 8 || static_cast<uint64_t>(tags) + 8 > L->elem || L->tag_elem < 16)
        return std::snprintf(why, cap, "ItemSequence.combinedEntityTags is not in this build's reflection"), false;
    L->tags = static_cast<uint32_t>(tags);
    // the entry's special interaction (a plain press has none): optional
    const int64_t sit = use::field_path(t, IS, "specialInteractionType", &n);
    L->sit = sit >= 0 && n == 1 && static_cast<uint64_t>(sit) + 1 <= L->elem ? sit : -1;
    // the weapon's equipment tag (the ranged trigger's first tag): optional
    const int64_t eq = use::field_path(t, "keen::ItemInfo", "equipment.itemSequencesEntityTag", &n);
    L->equip_tag = eq >= 0 && n == 16 && static_cast<uint64_t>(eq) + 16 <= item.type_size ? eq : -1;
    // the follow-up search: optional
    const char* SO = "keen::actor::SetActionOportunity";
    uint32_t ns = 0, ne = 0, nt = 0, nf = 0;
    const KilnType* st = nullptr;
    const int64_t subs = use::field_path(t, "keen::actor::ActorSequenceResource", "subSequences", &ns, &st);
    const int64_t events = use::field_path(t, "keen::actor::ActorSubSequenceResource", "events", &ne);
    const int64_t trig = use::field_path(t, SO, "triggeredBy", &nt);
    const int64_t fu = use::field_path(t, SO, "followUp", &nf);
    if (detail::type_of(t, "keen::actor::ActorSequenceResource", &sres) && detail::type_of(t, "keen::actor::ActorSubSequenceResource", &ssub) &&
        detail::type_of(t, SO, &opp) && sres.hash && opp.hash && subs >= 0 && ns == 8 && detail::elem_of(t, st) == ssub.type_size &&
        events >= 0 && ne == 8 && static_cast<uint64_t>(events) + 8 <= ssub.type_size && trig >= 0 && nt == 2 && fu >= 0 && nf == 16 &&
        static_cast<uint64_t>(trig) + 2 <= opp.type_size && static_cast<uint64_t>(fu) + 16 <= opp.type_size) {
        L->seq_type = sres.hash;
        L->subs = static_cast<uint32_t>(subs), L->sub_elem = ssub.type_size, L->events = static_cast<uint32_t>(events);
        L->opp_type = opp.hash, L->opp_size = opp.type_size;
        L->opp_trigger = static_cast<uint32_t>(trig), L->follow_up = static_cast<uint32_t>(fu);
        L->follow = true;
    }
    return true;
}

namespace detail {
template <class T>
inline bool rd(const uint8_t* d, size_t n, size_t off, T* out) {
    if (off > n || n - off < sizeof(T)) return false;
    std::memcpy(out, d + off, sizeof(T));
    return true;
}
inline bool guid(const uint8_t* d, size_t n, size_t off, Guid* g) { return rd(d, n, off, &g->b); }
// a BlobArray at `field`: {s32 offset from the field, u32 count}
inline bool blob(const uint8_t* d, size_t n, size_t field, uint32_t elem, size_t* start, uint32_t* count) {
    int32_t rel = 0;
    uint32_t c = 0;
    if (!rd(d, n, field, &rel) || !rd(d, n, field + 4, &c)) return false;
    if (!c) return *start = 0, *count = 0, true;
    const int64_t at = static_cast<int64_t>(field) + rel;
    if (at < 0 || static_cast<uint64_t>(at) > n || !elem || c > (n - static_cast<size_t>(at)) / elem) return false;
    return *start = static_cast<size_t>(at), *count = c, true;
}
inline uint32_t bits(uint16_t v) {
    uint32_t c = 0;
    for (; v; v &= static_cast<uint16_t>(v - 1)) ++c;
    return c;
}
}  // namespace detail

// One ItemInfo.sequences entry.
struct Entry {
    uint32_t index = 0;  // its place in the list
    uint32_t id = 0;     // sequenceId
    Guid sequence;
    uint16_t trigger = 0, requirements = 0;
    uint8_t sit = 0;                           // specialInteractionType (0: none, a plain press)
    bool required = false, forbidden = false;  // a requiredSkill / forbiddenSkill is set
    std::vector<Guid> tags;                    // combinedEntityTags
    // how much the entry asks of the actor: its requirement bits and skill gates
    uint32_t demand() const { return detail::bits(requirements) + (required ? 1 : 0) + (forbidden ? 1 : 0); }
    // the played sequence: Kiln's sequence id is FNV-1a of the sequence's GUID, the game's sequenceId the same key
    bool plays(uint32_t seq) const { return seq && (id == seq || (!sequence.empty() && fnv1a(sequence.b, 16) == seq)); }
};

// An item's entries (ItemInfo bytes). false: a shape this does not know (the item gets no tags).
inline bool entries(const uint8_t* d, size_t n, const Layout& L, std::vector<Entry>* out) {
    out->clear();
    if (!L.elem) return false;
    size_t at = 0;
    uint32_t count = 0;
    if (!detail::blob(d, n, L.sequences, L.elem, &at, &count) || count > 4096) return false;
    for (uint32_t i = 0; i < count; ++i) {
        const size_t e = at + static_cast<size_t>(i) * L.elem;
        Entry x;
        x.index = i;
        Guid rs, fs;
        if (!detail::rd(d, n, e + L.seq_id, &x.id) || !detail::guid(d, n, e + L.sequence, &x.sequence) ||
            !detail::rd(d, n, e + L.trigger, &x.trigger) || !detail::rd(d, n, e + L.requirements, &x.requirements) ||
            !detail::guid(d, n, e + L.required, &rs) || !detail::guid(d, n, e + L.forbidden, &fs) ||
            (L.sit >= 0 && !detail::rd(d, n, e + static_cast<size_t>(L.sit), &x.sit)))
            return false;
        x.required = !rs.empty(), x.forbidden = !fs.empty();
        size_t ts = 0;
        uint32_t tc = 0;
        if (!detail::blob(d, n, e + L.tags, L.tag_elem, &ts, &tc) || tc > 64) return false;
        for (uint32_t k = 0; k < tc; ++k) {
            Guid g;
            if (!detail::guid(d, n, ts + static_cast<size_t>(k) * L.tag_elem, &g)) return false;
            x.tags.push_back(g);
        }
        out->push_back(std::move(x));
    }
    return true;
}

// The weapon's equipment tag (ItemInfo.equipment.itemSequencesEntityTag); empty when none or not in the reflection.
inline Guid equipment_tag(const uint8_t* d, size_t n, const Layout& L) {
    Guid g;
    if (L.equip_tag >= 0) detail::guid(d, n, static_cast<size_t>(L.equip_tag), &g);
    return g;
}

// The best of the entries `match` accepts: `prefer`'s trigger first (-1: none), then one without a special interaction
// (the hand use's plain press), then the least demanding, then the first.
template <class Match>
inline const Entry* best(const std::vector<Entry>& es, int32_t prefer, Match match) {
    const Entry* b = nullptr;
    auto rank = [&](const Entry& e) {
        return std::make_tuple(prefer >= 0 && e.trigger != prefer ? 1u : 0u, e.sit != 0 ? 1u : 0u, e.demand());
    };
    for (const Entry& e : es)
        if (match(e) && (!b || rank(e) < rank(*b))) b = &e;
    return b;
}
inline const Entry* for_sequence(const std::vector<Entry>& es, uint32_t seq, int32_t prefer = -1) {
    return best(es, prefer, [&](const Entry& e) { return e.plays(seq); });
}
inline const Entry* for_trigger(const std::vector<Entry>& es, uint16_t trigger) {
    return best(es, -1, [&](const Entry& e) { return e.trigger == trigger && !e.sequence.empty(); });
}

// A sequence's SetActionOportunity events (every sub-sequence, in order): their trigger and follow-up.
struct Opportunity {
    uint16_t trigger = 0;
    Guid follow_up;
};
inline bool opportunities(const uint8_t* d, size_t n, const Layout& L, std::vector<Opportunity>* out) {
    out->clear();
    if (!L.follow) return false;
    size_t subs = 0;
    uint32_t nsub = 0;
    if (!detail::blob(d, n, L.subs, L.sub_elem, &subs, &nsub) || nsub > 256) return false;
    for (uint32_t s = 0; s < nsub; ++s) {
        size_t events = 0;
        uint32_t nev = 0;
        if (!detail::blob(d, n, subs + static_cast<size_t>(s) * L.sub_elem + L.events, 12, &events, &nev)) return false;
        for (uint32_t i = 0; i < nev; ++i) {
            // a BlobVariant: {u32 type hash, s32 offset from the offset field, u32 size}
            const size_t v = events + static_cast<size_t>(i) * 12;
            uint32_t hash = 0, size = 0;
            int32_t rel = 0;
            if (!detail::rd(d, n, v, &hash) || !detail::rd(d, n, v + 4, &rel) || !detail::rd(d, n, v + 8, &size)) return false;
            if (hash != L.opp_type) continue;
            const int64_t at = static_cast<int64_t>(v + 4) + rel;
            if (at < 0 || static_cast<uint64_t>(at) > n || n - static_cast<size_t>(at) < L.opp_size || size < L.opp_size) return false;
            Opportunity o;
            detail::rd(d, n, static_cast<size_t>(at) + L.opp_trigger, &o.trigger);
            detail::guid(d, n, static_cast<size_t>(at) + L.follow_up, &o.follow_up);
            if (!o.follow_up.empty()) out->push_back(o);
        }
    }
    return true;
}

// A sequence's opportunities by its GUID (false: not found or unreadable: the search does not go on from it).
using OpportunitiesOf = std::function<bool(const Guid&, std::vector<Opportunity>*)>;

// The trigger of the first opportunity that hands over to `seq` in the chains from `starts`, breadth first (the links
// nearest an opener first, list order within a sequence); -1 when none within max_depth links and max_reads sequences.
inline int32_t follow_trigger(const std::vector<Guid>& starts, uint32_t seq, const OpportunitiesOf& of, uint32_t max_depth = 8,
                              uint32_t max_reads = 64) {
    std::vector<Guid> seen, level;
    for (const Guid& g : starts)
        if (!g.empty() && std::find(seen.begin(), seen.end(), g) == seen.end()) seen.push_back(g), level.push_back(g);
    uint32_t reads = 0;
    std::vector<Opportunity> ops;
    for (uint32_t depth = 0; depth < max_depth && !level.empty(); ++depth) {
        std::vector<Guid> next;
        for (const Guid& g : level) {
            if (reads++ >= max_reads) return -1;
            if (!of(g, &ops)) continue;
            for (const Opportunity& o : ops)
                if (fnv1a(o.follow_up.b, 16) == seq) return o.trigger;
            for (const Opportunity& o : ops)
                if (std::find(seen.begin(), seen.end(), o.follow_up) == seen.end()) seen.push_back(o.follow_up), next.push_back(o.follow_up);
        }
        level = std::move(next);
    }
    return -1;
}

// How the tags were found (kiln.log).
enum class How : uint8_t { None, Entry, AmmoEntry, FollowUp, AmmoFollowUp, Unreadable };
inline const char* how_name(How h) {
    switch (h) {
        case How::Entry: return "the item's entry for the sequence";
        case How::AmmoEntry: return "the ammunition's entry for the sequence";
        case How::FollowUp: return "a combo follow-up: the item's entry for the opportunity's trigger";
        case How::AmmoFollowUp: return "a combo follow-up: the ammunition's entry for the opportunity's trigger";
        case How::Unreadable: return "the item's data could not be read";
        default: return "no entry of the item plays the sequence";
    }
}

struct Result {
    use::EntityTags tags;
    How how = How::None;
    uint32_t entry = 0;   // the entry's index (How Entry .. AmmoFollowUp)
    int32_t trigger = -1; // the follow-up's trigger
};

// Each tag not already there into the next free place, empty ones skipped, at most the context's places (0x373b0).
inline void add(use::EntityTags* t, const Guid& g) {
    if (g.empty() || t->count >= use::EntityTags::kMax) return;
    for (uint32_t i = 0; i < t->count; ++i)
        if (std::memcmp(t->tag[i], g.b, 16) == 0) return;
    std::memcpy(t->tag[t->count++], g.b, 16);
}

// The tags of `used` (ItemInfo bytes) playing `seq`, with `ammo` (ItemInfo bytes, null: none) as its ammunition. prefer:
// the trigger whose entries rank first (item_use: Primary; -1: none).
inline Result derive(const Layout& L, const uint8_t* used, size_t used_n, const uint8_t* ammo, size_t ammo_n, uint32_t seq,
                     int32_t prefer, const OpportunitiesOf& of) {
    Result r;
    std::vector<Entry> ue, ae;
    if (!used || !entries(used, used_n, L, &ue) || (ammo && !entries(ammo, ammo_n, L, &ae))) return r.how = How::Unreadable, r;
    const Entry* e = nullptr;
    if (ammo && (e = for_sequence(ae, seq, prefer))) r.how = How::AmmoEntry;
    else if ((e = for_sequence(ue, seq, prefer))) r.how = How::Entry;
    if (!e && L.follow && of) {
        std::vector<Guid> starts;
        for (const Entry& x : ae) starts.push_back(x.sequence);
        for (const Entry& x : ue) starts.push_back(x.sequence);
        const int32_t t = follow_trigger(starts, seq, of);
        if (t >= 0) {
            r.trigger = t;
            if (ammo && (e = for_trigger(ae, static_cast<uint16_t>(t)))) r.how = How::AmmoFollowUp;
            else if ((e = for_trigger(ue, static_cast<uint16_t>(t)))) r.how = How::FollowUp;
        }
    }
    if (!e) return r.how = How::None, r;
    r.entry = e->index;
    if (ammo) add(&r.tags, equipment_tag(used, used_n, L));
    for (const Guid& g : e->tags) add(&r.tags, g);
    return r;
}

// 64-bit FNV-1a of an item's bytes, its length mixed in: how the cache below sees that an item changed since its
// derivation. kiln.assets has no change event for a resource, and an item's sequence entries can change while a world
// runs (a kiln.content live registry edit such as items.ability, a loaded scalar write, a new layer).
inline uint64_t fingerprint(const uint8_t* p, size_t n) {
    uint64_t h = 0xCBF29CE484222325ull;
    for (size_t i = 0; i < n; ++i) h = (h ^ p[i]) * 0x100000001B3ull;
    return (h ^ static_cast<uint64_t>(n)) * 0x100000001B3ull;
}

// Derivations by (used item, ammunition, sequence, preference), each good while both items' bytes have the fingerprints
// it was derived from. One thread (abilities.cpp: the tick thread); abilities.cpp also clears it when a server world
// stops, as the sequences a follow-up search read are not fingerprinted.
class Cache {
public:
    static constexpr size_t kMax = 4096;  // a full cache starts again
    using Key = std::tuple<uint32_t, uint32_t, uint32_t, int32_t>;
    // The tags derived for these bytes; null when there are none (*changed: the key was derived from other bytes).
    const use::EntityTags* find(const Key& k, uint64_t used_fp, uint64_t ammo_fp, bool* changed = nullptr) const {
        const auto it = map_.find(k);
        const bool same = it != map_.end() && it->second.used_fp == used_fp && it->second.ammo_fp == ammo_fp;
        if (changed) *changed = it != map_.end() && !same;
        return same ? &it->second.tags : nullptr;
    }
    void put(const Key& k, uint64_t used_fp, uint64_t ammo_fp, const use::EntityTags& tags) {
        if (map_.size() >= kMax && !map_.count(k)) map_.clear();
        map_.insert_or_assign(k, Slot{used_fp, ammo_fp, tags});
    }
    void clear() { map_.clear(); }
    size_t size() const { return map_.size(); }

private:
    struct Slot {
        uint64_t used_fp = 0, ammo_fp = 0;
        use::EntityTags tags;
    };
    std::map<Key, Slot> map_;
};

}  // namespace kab::tags
