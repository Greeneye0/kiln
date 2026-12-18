// SPDX-License-Identifier: MIT
// Host tests of item_tags.h (since 0.2.0-dev.33.17, kiln#339): the layout from a fake kiln.types shaped as server
// 27410843's reflection (and 26430253's ItemInfo.sequences +0x544), the entry choice (sequence, special interaction, rank,
// trigger preference), the combo follow-up search, the tag list (order, repeats, empties, 8 at most), the ammunition order,
// broken data and the derivation cache (an edited item derived again), on synthetic ItemInfo and ActorSequenceResource
// bytes. With KILN_ITEMTAGS_DIR (<guid>.item / <guid>.seq extracted with
// tools/kfc from server 27410843) also the game's own sword, bow and arrow.
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iterator>
#include <string>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_types.h"
#include "item_tags.h"

static int g_fail = 0;
#define CHECK(c) do { if (!(c)) { ++g_fail; std::printf("FAIL line %d: %s\n", __LINE__, #c); } } while (0)

using kab::tags::Guid;
using kab::tags::How;

// ---------------------------------------------------------------------------------------------- fake kiln.types ----
struct FakeField { std::string name; const struct FakeType* type; uint64_t offset; };
struct FakeType {
    std::string qname;
    uint8_t kind;
    uint32_t size;
    const FakeType* inner = nullptr;  // struct: base; typedef, arrays: target / element
    std::vector<FakeField> fields;
};
static std::vector<FakeType*> g_types;
static FakeType* add_type(const char* q, uint8_t kind, uint32_t size, const FakeType* inner = nullptr) {
    auto* t = new FakeType{q, kind, size, inner, {}};
    g_types.push_back(t);
    return t;
}
static const FakeType* T(const KilnType* t) { return reinterpret_cast<const FakeType*>(t); }
static const KilnType* K(const FakeType* t) { return reinterpret_cast<const KilnType*>(t); }
static const KilnType* KILN_CALL f_type_by_name(KilnStr n) {
    for (auto* t : g_types)
        if (t->qname.size() == n.len && std::memcmp(t->qname.data(), n.ptr, n.len) == 0) return K(t);
    return nullptr;
}
static KilnResult KILN_CALL f_type_info(const KilnType* type, KilnTypeInfo* out) {
    if (!type || !out || out->size < sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
    const FakeType* t = T(type);
    out->qualified_name = KilnStr{t->qname.c_str(), t->qname.size()};
    out->type_size = t->size;
    out->kind = t->kind;
    out->hash = kab::tags::fnv1a(reinterpret_cast<const uint8_t*>(t->qname.data()), t->qname.size());
    out->field_count = static_cast<uint32_t>(t->fields.size());
    out->inner = K(t->inner);
    return KILN_OK;
}
static KilnResult KILN_CALL f_type_field(const KilnType* type, uint32_t i, KilnTypeField* out) {
    const FakeType* t = T(type);
    if (i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = KilnStr{t->fields[i].name.c_str(), t->fields[i].name.size()};
    out->type = K(t->fields[i].type);
    out->offset = t->fields[i].offset;
    return KILN_OK;
}
static KilnTypesApi g_api_types;
static FakeType *g_item, *g_iseq, *g_opp, *g_equip, *g_tag_blob, *g_tag_entry;

// Server 27410843's shapes (tools/kfc offline reflection; the same fields on all six mapped server builds, ItemInfo
// .sequences at +0x544 on 26404334 and 26430253).
static void build_types() {
    std::memset(&g_api_types, 0, sizeof g_api_types);
    g_api_types.header = KilnServiceHeader{sizeof(KilnTypesApi), KILN_TYPES_VERSION};
    g_api_types.type_by_name = &f_type_by_name;
    g_api_types.type_info = &f_type_info;
    g_api_types.type_field = &f_type_field;
    auto* u8 = add_type("keen::uint8", KILN_TYPE_U8, 1);
    auto* u16 = add_type("keen::uint16", KILN_TYPE_U16, 2);
    auto* u32 = add_type("keen::uint32", KILN_TYPE_U32, 4);
    auto* guid = add_type("keen::Guid", KILN_TYPE_GUID, 16);
    auto* tagref = add_type("keen::ecs::EntityTagReference", KILN_TYPE_TYPEDEF, 16, guid);
    g_tag_entry = add_type("keen::ecs::EntityTagReferenceEntry", KILN_TYPE_STRUCT, 16);
    g_tag_entry->fields = {{"tag", tagref, 0}};
    g_tag_blob = add_type("keen::BlobArray<keen::ecs::EntityTagReferenceEntry>", KILN_TYPE_BLOB_ARRAY, 8, g_tag_entry);
    auto* seqref = add_type("keen::actor::ActorSequenceReference", KILN_TYPE_TYPEDEF, 16, guid);
    auto* seqid = add_type("keen::actor::SequenceResourceId", KILN_TYPE_TYPEDEF, 4, u32);
    auto* trig = add_type("keen::actor::ActionSequenceTrigger", KILN_TYPE_ENUM, 2);
    auto* reqm = add_type("keen::SequenceRequirementMask", KILN_TYPE_BITMASK16, 2);
    auto* node = add_type("keen::skilltree_nodes::NodeReference", KILN_TYPE_TYPEDEF, 16, guid);
    auto* sit = add_type("keen::ecs::SpecialInteraction", KILN_TYPE_ENUM, 1);
    g_iseq = add_type("keen::ItemSequence", KILN_TYPE_STRUCT, 236);
    g_iseq->fields = {{"sequenceId", seqid, 0},        {"sequence", seqref, 4},          {"triggeredBy", trig, 0x14},
                      {"requirements", reqm, 0x16},    {"requiredSkill", node, 0x18},    {"forbiddenSkill", node, 0x28},
                      {"sequenceEntityTag", tagref, 0xB4}, {"specialInteractionType", sit, 0x38},
                      {"combinedEntityTags", g_tag_blob, 0xE4}};
    auto* seqs = add_type("keen::BlobArray<keen::ItemSequence>", KILN_TYPE_BLOB_ARRAY, 8, g_iseq);
    g_equip = add_type("keen::EquipmentSetup", KILN_TYPE_STRUCT, 1092);
    g_equip->fields = {{"slot", u8, 0}, {"itemSequencesEntityTag", tagref, 4}};
    g_item = add_type("keen::ItemInfo", KILN_TYPE_STRUCT, 2088);
    g_item->fields = {{"equipment", g_equip, 0x104}, {"sequences", seqs, 0x548}};
    auto* variant = add_type("keen::BlobVariant<keen::ActionSequenceEvent>", KILN_TYPE_BLOB_VARIANT, 12);
    auto* events = add_type("keen::BlobArray<keen::BlobVariant<keen::ActionSequenceEvent>>", KILN_TYPE_BLOB_ARRAY, 8, variant);
    auto* sres_base = add_type("keen::SequenceResource", KILN_TYPE_STRUCT, 32);
    sres_base->fields = {{"events", events, 0}};
    auto* sub = add_type("keen::actor::ActorSubSequenceResource", KILN_TYPE_STRUCT, 72, sres_base);  // events in the base
    sub->fields = {{"sourceSubSequenceId", guid, 48}};
    auto* subs = add_type("keen::BlobArray<keen::actor::ActorSubSequenceResource>", KILN_TYPE_BLOB_ARRAY, 8, sub);
    auto* sres = add_type("keen::actor::ActorSequenceResource", KILN_TYPE_STRUCT, 24);
    sres->fields = {{"resourceId", guid, 0}, {"subSequences", subs, 0x10}};
    auto* ev = add_type("keen::ActionSequenceEvent", KILN_TYPE_STRUCT, 0x60);
    auto* so = add_type("keen::actor::SetOpportunity", KILN_TYPE_STRUCT, 168, ev);
    so->fields = {{"triggeredBy", trig, 0x60}, {"requiredSkill", node, 0x64}};
    g_opp = add_type("keen::actor::SetActionOportunity", KILN_TYPE_STRUCT, 216, so);  // triggeredBy in the base
    g_opp->fields = {{"followUp", seqref, 0xA8}};
    (void)u16;
}

// ------------------------------------------------------------------------------------------- synthetic data ----
static Guid G(uint32_t n) {
    Guid g;
    std::memcpy(g.b, &n, 4);
    g.b[15] = 0x5A;
    return g;
}
static uint32_t id_of(const Guid& g) { return kab::tags::fnv1a(g.b, 16); }
constexpr uint16_t kPrimary = 1, kHeavy = 4, kParry = 9;
constexpr uint16_t kIsGrounded = 1u << 6, kIsAirborne = 1u << 7, kIsAboveTarget = 1u << 4;

struct EntrySpec {
    Guid seq;
    uint16_t trigger = kPrimary, req = 0;
    bool required = false, forbidden = false;
    std::vector<Guid> tags;
    uint32_t id = 0;   // sequenceId; 0: FNV-1a of seq (as the game bakes it)
    uint8_t sit = 0;   // specialInteractionType (5: ItemVsPropInteraction, the watering can's second Primary entry)
};
template <class V>
static void put(std::vector<uint8_t>& b, size_t at, const V& v) { std::memcpy(b.data() + at, &v, sizeof v); }
static void blob(std::vector<uint8_t>& b, size_t field, size_t at, uint32_t count) {
    put(b, field, static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(field)));
    put(b, field + 4, count);
}

// ItemInfo bytes: the struct, its entries, then each entry's tags.
static std::vector<uint8_t> item(const std::vector<EntrySpec>& es, const Guid& equip = Guid{}, size_t seqs_at = 0x548) {
    std::vector<uint8_t> b(2088 + es.size() * 236, 0);
    std::memcpy(b.data() + 0x104 + 4, equip.b, 16);
    blob(b, seqs_at, 2088, static_cast<uint32_t>(es.size()));
    for (size_t i = 0; i < es.size(); ++i) {
        const size_t e = 2088 + i * 236;
        const EntrySpec& x = es[i];
        put(b, e, x.id ? x.id : id_of(x.seq));
        std::memcpy(b.data() + e + 4, x.seq.b, 16);
        put(b, e + 0x14, x.trigger);
        put(b, e + 0x16, x.req);
        if (x.required) b[e + 0x18] = 1;
        if (x.forbidden) b[e + 0x28] = 1;
        b[e + 0x38] = x.sit;
        const size_t at = b.size();
        b.resize(b.size() + x.tags.size() * 16);
        for (size_t k = 0; k < x.tags.size(); ++k) std::memcpy(b.data() + at + k * 16, x.tags[k].b, 16);
        blob(b, e + 0xE4, at, static_cast<uint32_t>(x.tags.size()));
    }
    return b;
}

struct Opp { uint16_t trigger; Guid follow; };
// ActorSequenceResource bytes: sub-sequences, each with its opportunities (and one other event before them).
static std::vector<uint8_t> sequence(const std::vector<std::vector<Opp>>& subs) {
    std::vector<uint8_t> b(24 + subs.size() * 72, 0);
    blob(b, 0x10, 24, static_cast<uint32_t>(subs.size()));
    const uint32_t opp_hash = kab::tags::fnv1a(reinterpret_cast<const uint8_t*>("keen::actor::SetActionOportunity"), 32);
    for (size_t s = 0; s < subs.size(); ++s) {
        const size_t sub = 24 + s * 72, vars = b.size(), n = subs[s].size() + 1;
        b.resize(b.size() + n * 12);
        blob(b, sub, vars, static_cast<uint32_t>(n));
        for (size_t i = 0; i < n; ++i) {
            const size_t payload = b.size();
            b.resize(b.size() + 216, 0);
            const size_t v = vars + i * 12;
            put(b, v, i == 0 ? 0x12345678u : opp_hash);  // the first: another event type, skipped
            put(b, v + 4, static_cast<int32_t>(payload - (v + 4)));
            put(b, v + 8, 216u);
            if (i == 0) {
                put(b, payload + 0x60, kPrimary);  // looks like an opportunity's trigger, but is not one
                std::memcpy(b.data() + payload + 0xA8, G(0xDEAD).b, 16);
                continue;
            }
            put(b, payload + 0x60, subs[s][i - 1].trigger);
            std::memcpy(b.data() + payload + 0xA8, subs[s][i - 1].follow.b, 16);
        }
    }
    return b;
}

struct Seqs {
    std::vector<std::pair<Guid, std::vector<uint8_t>>> all;
    int reads = 0;
    void add(const Guid& g, const std::vector<std::vector<Opp>>& subs) { all.push_back({g, sequence(subs)}); }
    kab::tags::OpportunitiesOf of(const kab::tags::Layout& L) {
        return [this, &L](const Guid& g, std::vector<kab::tags::Opportunity>* out) {
            ++reads;
            for (auto& [k, bytes] : all)
                if (k == g) return kab::tags::opportunities(bytes.data(), bytes.size(), L, out);
            return false;
        };
    }
};

static kab::tags::Result run(const kab::tags::Layout& L, const std::vector<uint8_t>& used, uint32_t seq, Seqs* s = nullptr,
                             const std::vector<uint8_t>* ammo = nullptr, int32_t prefer = -1) {
    return kab::tags::derive(L, used.data(), used.size(), ammo ? ammo->data() : nullptr, ammo ? ammo->size() : 0, seq, prefer,
                             s ? s->of(L) : kab::tags::OpportunitiesOf{});
}
static bool tags_are(const kab::tags::Result& r, std::vector<Guid> want) {
    if (r.tags.count != want.size()) return false;
    for (size_t i = 0; i < want.size(); ++i)
        if (std::memcmp(r.tags.tag[i], want[i].b, 16) != 0) return false;
    return true;
}

// ------------------------------------------------------------------------------------------------------ tests ----
static void test_resolve() {
    kab::tags::Layout L;
    char why[200] = {};
    CHECK(kab::tags::resolve(&g_api_types, &L, why, sizeof why));
    CHECK(L.sequences == 0x548 && L.elem == 236 && L.seq_id == 0 && L.sequence == 4 && L.trigger == 0x14 && L.requirements == 0x16);
    CHECK(L.required == 0x18 && L.forbidden == 0x28 && L.tags == 0xE4 && L.tag_elem == 16 && L.equip_tag == 0x108);
    CHECK(L.sit == 0x38);
    CHECK(L.follow && L.subs == 0x10 && L.sub_elem == 72 && L.events == 0 && L.opp_size == 216 && L.opp_trigger == 0x60 &&
          L.follow_up == 0xA8);
    CHECK(L.opp_type == 0xF6C3E0B8u);  // the type hash of SetActionOportunity in the game's events
    CHECK(L.item_type == kab::tags::fnv1a(reinterpret_cast<const uint8_t*>("keen::ItemInfo"), 14));
    CHECK(L.seq_type == 0x9fd4a561u);  // abilities.cpp's kTypeActorSequence
    // 26404334 / 26430253: ItemInfo.sequences at +0x544, read from the reflection
    g_item->fields[1].offset = 0x544;
    CHECK(kab::tags::resolve(&g_api_types, &L, why, sizeof why) && L.sequences == 0x544);
    g_item->fields[1].offset = 0x548;
    // no equipment tag: still on, the ammunition path adds none
    g_equip->fields.pop_back();
    CHECK(kab::tags::resolve(&g_api_types, &L, why, sizeof why) && L.equip_tag == -1);
    g_equip->fields.push_back({"itemSequencesEntityTag", g_iseq->fields[6].type, 4});
    // no special interaction: still on, every entry ranks as a plain press
    {
        auto f7 = g_iseq->fields;
        g_iseq->fields.erase(g_iseq->fields.begin() + 7);
        CHECK(kab::tags::resolve(&g_api_types, &L, why, sizeof why) && L.sit == -1 && L.tags == 0xE4);
        g_iseq->fields = f7;
    }
    // no opportunities: still on, no follow-up search
    g_opp->fields.clear();
    CHECK(kab::tags::resolve(&g_api_types, &L, why, sizeof why) && !L.follow && L.tags == 0xE4);
    g_opp->fields = {{"followUp", g_iseq->fields[1].type, 0xA8}};
    // the item part is required
    auto f = g_iseq->fields;
    g_iseq->fields.pop_back();
    CHECK(!kab::tags::resolve(&g_api_types, &L, why, sizeof why) && std::strstr(why, "combinedEntityTags"));
    g_iseq->fields = f;
    g_iseq->fields.erase(g_iseq->fields.begin() + 3);
    CHECK(!kab::tags::resolve(&g_api_types, &L, why, sizeof why) && std::strstr(why, "requirements"));
    g_iseq->fields = f;
    g_tag_blob->inner = nullptr;  // tags of an unknown size
    CHECK(!kab::tags::resolve(&g_api_types, &L, why, sizeof why) && std::strstr(why, "combinedEntityTags"));
    g_tag_blob->inner = g_tag_entry;
    CHECK(!kab::tags::resolve(nullptr, &L, why, sizeof why) && std::strstr(why, "kiln.types"));
    CHECK(kab::tags::resolve(&g_api_types, &L, why, sizeof why) && L.tag_elem == 16);
}

static void test_entries() {
    kab::tags::Layout L;
    char why[200];
    kab::tags::resolve(&g_api_types, &L, why, sizeof why);
    const Guid A = G(1), B = G(2), C = G(3), T1 = G(0x71), T2 = G(0x72), T3 = G(0x73);

    // kiln#339's sword: the Heavy airborne entry (no tag) first in the list, the plain Primary one with the tag after it
    const auto sword = item({{A, kHeavy, kIsAirborne, false, true, {}}, {A, kPrimary, 0, false, false, {T1}},
                             {B, kHeavy, kIsGrounded, false, false, {T1}}});
    auto r = run(L, sword, id_of(A));
    CHECK(r.how == How::Entry && r.entry == 1 && tags_are(r, {T1}));  // the least demanding, not the first
    r = run(L, sword, id_of(B));
    CHECK(r.how == How::Entry && r.entry == 2 && tags_are(r, {T1}));
    r = run(L, sword, id_of(C));
    CHECK(r.how == How::None && r.tags.count == 0);  // nothing plays C (no follow-up data either)
    // equal demand: the first in the list
    auto two = item({{A, kPrimary, kIsGrounded, false, false, {T2}}, {A, kHeavy, kIsAirborne, false, false, {T3}}});
    r = run(L, two, id_of(A));
    CHECK(r.entry == 0 && tags_are(r, {T2}));
    // item_use's preference: a Primary entry ranks before a less demanding one of another trigger
    two = item({{A, kHeavy, 0, false, false, {T2}}, {A, kPrimary, kIsGrounded, true, false, {T3}}});
    CHECK(tags_are(run(L, two, id_of(A), nullptr, nullptr, kPrimary), {T3}) && tags_are(run(L, two, id_of(A)), {T2}));
    // a special interaction's entry (the watering can's ItemVsPropInteraction Primary) ranks after a plain one, before it in
    // the list or less demanding: the hand use's picker asks for none (0xb78b2)
    EntrySpec prop{A, kPrimary, 0, false, false, {T2}};
    prop.sit = 5;
    r = run(L, item({prop, {A, kPrimary, 0, false, false, {T3}}}), id_of(A));
    CHECK(r.entry == 1 && tags_are(r, {T3}));
    r = run(L, item({prop, {A, kPrimary, kIsGrounded, true, false, {T3}}}), id_of(A));
    CHECK(r.entry == 1 && tags_are(r, {T3}));
    r = run(L, item({prop}), id_of(A));  // the only entry for the sequence: it
    CHECK(r.entry == 0 && tags_are(r, {T2}));
    kab::tags::Layout no_sit = L;  // not in the reflection: the list's order
    no_sit.sit = -1;
    CHECK(run(no_sit, item({prop, {A, kPrimary, 0, false, false, {T3}}}), id_of(A)).entry == 0);
    // the entry by the baked sequenceId (another GUID's hash would not match)
    const auto by_id = item({{C, kPrimary, 0, false, false, {T3}, 0xABCDEF01u}});
    CHECK(tags_are(run(L, by_id, 0xABCDEF01u), {T3}) && tags_are(run(L, by_id, id_of(C)), {T3}));
    // the matching entry has no tags: none, and the search does not go on
    r = run(L, item({{A, kPrimary, 0, false, false, {}}}), id_of(A));
    CHECK(r.how == How::Entry && r.tags.count == 0);

    // the list: empties skipped, repeats once, 8 at most, in order
    std::vector<Guid> many = {T1, Guid{}, T2, T1, G(4), G(5), G(6), G(7), G(8), G(9), G(10)};
    r = run(L, item({{A, kPrimary, 0, false, false, many}}), id_of(A));
    CHECK(tags_are(r, {T1, T2, G(4), G(5), G(6), G(7), G(8), G(9)}));

    // broken data: no tags
    auto broken = sword;
    broken.resize(2088 + 100);  // the entries cut short
    CHECK(run(L, broken, id_of(A)).how == How::Unreadable);
    broken = sword;
    put(broken, 0x548, int32_t{-0x10000});  // the array points outside
    CHECK(run(L, broken, id_of(A)).how == How::Unreadable);
    broken = sword;
    put(broken, 2088 + 236 + 0xE4 + 4, uint32_t{100000});  // a tag count past the end
    CHECK(run(L, broken, id_of(A)).how == How::Unreadable);
    CHECK(kab::tags::derive(L, nullptr, 0, nullptr, 0, id_of(A), -1, {}).how == How::Unreadable);
    CHECK(run(L, item({}), id_of(A)).how == How::None);  // an item without entries
    // 26430253's ItemInfo.sequences +0x544
    g_item->fields[1].offset = 0x544;
    kab::tags::Layout old;
    kab::tags::resolve(&g_api_types, &old, why, sizeof why);
    g_item->fields[1].offset = 0x548;
    const auto sword_old = item({{A, kHeavy, kIsAirborne, false, true, {}}, {A, kPrimary, 0, false, false, {T1}}}, Guid{}, 0x544);
    CHECK(tags_are(run(old, sword_old, id_of(A)), {T1}));
}

static void test_follow_ups() {
    kab::tags::Layout L;
    char why[200];
    kab::tags::resolve(&g_api_types, &L, why, sizeof why);
    const Guid LC1 = G(0x11), LC2 = G(0x12), LC3 = G(0x13), HV = G(0x20), PARRY = G(0x30), RIPOSTE = G(0x31), FALL = G(0x40);
    const Guid T1 = G(0x71), T9 = G(0x79);
    // the sword's chain: LC1 -Primary-> LC2 -Primary-> LC3 -Primary-> LC1; Heavy -> HV everywhere; a parry's riposte
    const auto sword = item({{PARRY, kParry, 0, false, false, {}},
                             {FALL, kHeavy, kIsAboveTarget | kIsAirborne, true, false, {}},
                             {LC1, kPrimary, 0, false, false, {T1}},
                             {HV, kHeavy, kIsGrounded, false, false, {T9}},
                             {LC1, kHeavy, kIsAirborne, false, true, {}}});
    Seqs s;
    s.add(LC1, {{{kPrimary, LC2}, {kHeavy, HV}}});
    s.add(LC2, {{{kHeavy, HV}}, {{kPrimary, LC3}}});  // the opportunity in a second sub-sequence
    s.add(LC3, {{{kPrimary, LC1}, {kHeavy, HV}}});
    s.add(HV, {{{kHeavy, HV}}});
    s.add(PARRY, {{{kPrimary, RIPOSTE}}});
    auto r = run(L, sword, id_of(LC2), &s);
    CHECK(r.how == How::FollowUp && r.trigger == kPrimary && r.entry == 2 && tags_are(r, {T1}));
    r = run(L, sword, id_of(LC3), &s);  // two links from an opener
    CHECK(r.how == How::FollowUp && r.trigger == kPrimary && tags_are(r, {T1}));
    r = run(L, sword, id_of(RIPOSTE), &s);  // a parry's riposte: the Primary press's entry
    CHECK(r.how == How::FollowUp && tags_are(r, {T1}));
    r = run(L, sword, id_of(HV), &s);  // HV has its own entry: no search
    CHECK(r.how == How::Entry && r.entry == 3 && tags_are(r, {T9}));
    // a Heavy follow-up with no entry of its own: the least demanding Heavy entry (grounded, not the airborne skill one)
    Seqs s2 = s;
    const Guid HV2 = G(0x21);
    s2.all[0] = {LC1, sequence({{{kPrimary, LC2}, {kHeavy, HV2}}})};
    r = run(L, sword, id_of(HV2), &s2);
    CHECK(r.how == How::FollowUp && r.trigger == kHeavy && r.entry == 3 && tags_are(r, {T9}));
    // nothing hands over to it: none, the cycle ends the search
    s.reads = 0;
    r = run(L, sword, id_of(G(0x99)), &s);
    CHECK(r.how == How::None && r.tags.count == 0 && r.trigger == -1 && s.reads > 0 && s.reads <= 64);
    // breadth first: the nearest link wins. PARRY, first in the list, reaches X in two links by Primary; FALL, after it,
    // in one by Heavy (depth first in list order would say Primary)
    const Guid X = G(0x50), Y = G(0x51);
    Seqs s3;
    s3.add(PARRY, {{{kPrimary, Y}}});
    s3.add(Y, {{{kPrimary, X}}});
    s3.add(FALL, {{{kHeavy, X}}});
    r = run(L, sword, id_of(X), &s3);
    CHECK(r.how == How::FollowUp && r.trigger == kHeavy && tags_are(r, {T9}));
    // an opportunity whose trigger the item has no entry for: none
    Seqs s4;
    s4.add(LC1, {{{7 /* Evade */, X}}});
    CHECK(run(L, sword, id_of(X), &s4).how == How::None);
    // a long chain: past 8 links it is not found
    Seqs s5;
    Guid at = LC1;
    for (uint32_t i = 0; i < 10; ++i) {
        const Guid next = G(0x100 + i);
        s5.add(at, {{{kPrimary, next}}});
        at = next;
    }
    CHECK(run(L, sword, id_of(G(0x100 + 7)), &s5).how == How::FollowUp);  // 8 links from LC1
    CHECK(run(L, sword, id_of(G(0x100 + 8)), &s5).how == How::None);      // 9: past the search's depth
    // unreadable sequences are passed over
    Seqs s6;
    s6.add(LC1, {{{kPrimary, LC2}}});
    s6.all.push_back({PARRY, std::vector<uint8_t>(10, 0xFF)});
    CHECK(run(L, sword, id_of(LC2), &s6).how == How::FollowUp);
    // the follow-up's press is a plain one: not the special interaction's entry of the same trigger before it
    EntrySpec prop{G(0x90), kPrimary, 0, false, false, {G(0x91)}};
    prop.sit = 5;
    Seqs s7;
    s7.add(LC1, {{{kPrimary, LC2}}});
    r = run(L, item({prop, {LC1, kPrimary, kIsGrounded, false, false, {T1}}}), id_of(LC2), &s7);
    CHECK(r.how == How::FollowUp && r.trigger == kPrimary && r.entry == 1 && tags_are(r, {T1}));
    // no follow-up part in the reflection: no search
    kab::tags::Layout nf = L;
    nf.follow = false;
    CHECK(run(nf, sword, id_of(LC2), &s).how == How::None);
}

static void test_ammunition() {
    kab::tags::Layout L;
    char why[200];
    kab::tags::resolve(&g_api_types, &L, why, sizeof why);
    const Guid DRAW = G(0x60), SHOT = G(0x61), SPECIAL = G(0x62), EQ = G(0x80), BOW = G(0x81), ARROW = G(0x82), ARROW2 = G(0x83);
    const auto bow = item({{DRAW, kPrimary, 0, false, false, {BOW}}, {SHOT, kHeavy, 0, false, false, {BOW}}}, EQ);
    const auto arrow = item({{SHOT, kPrimary, 0, false, false, {ARROW, ARROW2}}});
    // the ranged trigger's order: the weapon's equipment tag, then the ammunition's entry
    auto r = run(L, bow, id_of(SHOT), nullptr, &arrow);
    CHECK(r.how == How::AmmoEntry && tags_are(r, {EQ, ARROW, ARROW2}));
    // the ammunition has no entry for it: the weapon's
    r = run(L, bow, id_of(DRAW), nullptr, &arrow);
    CHECK(r.how == How::Entry && tags_are(r, {EQ, BOW}));
    // without ammunition: the weapon's entry alone, no equipment tag (the hand use's)
    r = run(L, bow, id_of(SHOT));
    CHECK(r.how == How::Entry && tags_are(r, {BOW}));
    // repeats once
    const auto arrow_eq = item({{SHOT, kPrimary, 0, false, false, {EQ, ARROW}}});
    CHECK(tags_are(run(L, bow, id_of(SHOT), nullptr, &arrow_eq), {EQ, ARROW}));
    // a follow-up of the ammunition's chain
    Seqs s;
    s.add(SHOT, {{{kPrimary, SPECIAL}}});
    r = run(L, bow, id_of(SPECIAL), &s, &arrow);
    CHECK(r.how == How::AmmoFollowUp && tags_are(r, {EQ, ARROW, ARROW2}));
    // unreadable ammunition: no tags
    std::vector<uint8_t> junk(64, 0);
    CHECK(run(L, bow, id_of(SHOT), nullptr, &junk).how == How::Unreadable);
    // no equipment tag in the reflection
    kab::tags::Layout ne = L;
    ne.equip_tag = -1;
    CHECK(tags_are(run(ne, bow, id_of(SHOT), nullptr, &arrow), {ARROW, ARROW2}));
}

// The derivation cache (abilities.cpp used_item_tags: the items' bytes read at each call, their fingerprints checked).
static void test_cache() {
    kab::tags::Cache c;
    kab::use::EntityTags t;
    t.count = 1;
    std::memset(t.tag[0], 0x7C, 16);
    const kab::tags::Cache::Key k{1, 0, 2, -1};
    bool changed = true;
    CHECK(!c.find(k, 10, 0, &changed) && !changed);  // nothing yet
    c.put(k, 10, 0, t);
    const kab::use::EntityTags* got = c.find(k, 10, 0, &changed);
    CHECK(got && got->count == 1 && got->tag[0][0] == 0x7C && !changed);
    CHECK(!c.find(k, 11, 0, &changed) && changed);  // the item's bytes changed: derive again
    CHECK(!c.find(k, 10, 5, &changed) && changed);  // the ammunition's
    CHECK(!c.find(kab::tags::Cache::Key{1, 0, 2, 1}, 10, 0, &changed) && !changed);  // another preference: another key
    c.put(k, 11, 0, kab::use::EntityTags{});  // derived again: the new answer replaces the old one
    got = c.find(k, 11, 0);
    CHECK(got && got->count == 0 && !c.find(k, 10, 0) && c.size() == 1);
    for (uint32_t i = 0; i < kab::tags::Cache::kMax + 5; ++i) c.put(kab::tags::Cache::Key{100 + i, 0, 0, -1}, 1, 0, t);
    CHECK(c.size() > 0 && c.size() <= kab::tags::Cache::kMax);  // a full cache starts again
    c.clear();
    CHECK(c.size() == 0);
    const uint8_t a[4] = {1, 2, 3, 4}, b[4] = {1, 2, 3, 5};
    CHECK(kab::tags::fingerprint(a, 4) == kab::tags::fingerprint(a, 4) && kab::tags::fingerprint(a, 4) != kab::tags::fingerprint(b, 4));
    CHECK(kab::tags::fingerprint(a, 3) != kab::tags::fingerprint(a, 4));

    // a live registry edit (items.ability: the staff's Primary entry plays another sequence now) is seen at the next call
    kab::tags::Layout L;
    char why[200];
    kab::tags::resolve(&g_api_types, &L, why, sizeof why);
    const Guid A = G(1), B = G(2), T1 = G(0x71);
    const auto staff = item({{A, kPrimary, 0, false, false, {T1}}});
    auto edited = staff;
    put(edited, 2088, id_of(B));
    std::memcpy(edited.data() + 2088 + 4, B.b, 16);
    auto call = [&](const std::vector<uint8_t>& bytes, uint32_t seq) {  // used_item_tags' order
        const kab::tags::Cache::Key key{7, 0, seq, -1};
        const uint64_t fp = kab::tags::fingerprint(bytes.data(), bytes.size());
        if (const kab::use::EntityTags* hit = c.find(key, fp, 0)) return *hit;
        const kab::use::EntityTags tags = run(L, bytes, seq).tags;
        c.put(key, fp, 0, tags);
        return tags;
    };
    CHECK(call(staff, id_of(B)).count == 0 && call(staff, id_of(A)).count == 1);
    CHECK(call(edited, id_of(B)).count == 1 && call(edited, id_of(A)).count == 0);
    CHECK(call(staff, id_of(B)).count == 0);  // and back
}

// ----------------------------------------------------------------------------------- the game's own data ----
static Guid guid_of(const char* s) {
    // .NET order: the first three groups little-endian
    unsigned v[16];
    std::sscanf(s, "%2x%2x%2x%2x-%2x%2x-%2x%2x-%2x%2x-%2x%2x%2x%2x%2x%2x", &v[3], &v[2], &v[1], &v[0], &v[5], &v[4], &v[7],
                &v[6], &v[8], &v[9], &v[10], &v[11], &v[12], &v[13], &v[14], &v[15]);
    Guid g;
    for (int i = 0; i < 16; ++i) g.b[i] = static_cast<uint8_t>(v[i]);
    return g;
}
static std::string name_of(const Guid& g) {
    char buf[48];
    std::snprintf(buf, sizeof buf, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g.b[3], g.b[2], g.b[1],
                  g.b[0], g.b[5], g.b[4], g.b[7], g.b[6], g.b[8], g.b[9], g.b[10], g.b[11], g.b[12], g.b[13], g.b[14], g.b[15]);
    return buf;
}
static std::vector<uint8_t> read_file(const std::string& p) {
    std::ifstream f(p, std::ios::binary);
    return std::vector<uint8_t>(std::istreambuf_iterator<char>(f), {});
}

static void test_game_data() {
    const char* dir = std::getenv("KILN_ITEMTAGS_DIR");
    if (!dir) {
        std::printf("item_tags_test: KILN_ITEMTAGS_DIR not set, the game's own data is not checked\n");
        return;
    }
    kab::tags::Layout L;
    char why[200];
    CHECK(kab::tags::resolve(&g_api_types, &L, why, sizeof why));
    auto item_file = [&](const char* g) { return read_file(std::string(dir) + "/" + g + ".item"); };
    int reads = 0, found = 0;
    kab::tags::OpportunitiesOf of = [&](const Guid& g, std::vector<kab::tags::Opportunity>* out) {
        ++reads;
        const auto b = read_file(std::string(dir) + "/" + name_of(g) + ".seq");
        if (b.empty()) return false;
        ++found;
        return kab::tags::opportunities(b.data(), b.size(), L, out);
    };
    const Guid kSwordTag = guid_of("7c353e00-a12a-415b-8c2e-22f8df93ef1e");
    const auto sword = item_file("9e88713a-00c1-4876-9a4f-c03587bfb4aa");  // Weapon_T4_1H_Sword_01
    CHECK(sword.size() == 5405);
    CHECK(id_of(guid_of("9e88713a-00c1-4876-9a4f-c03587bfb4aa")) == 0xd0c477d9u);  // Kiln's item id: its itemId 3502536665
    struct Real { const char* seq; How how; uint32_t entry; int32_t trigger; std::vector<Guid> tags; const char* what; };
    const std::vector<Real> real = {
        // its own entries: 7 (Primary, no requirements, the tag) beside 10 (Heavy + IsAirborne + a forbidden skill, no tag)
        {"23542042-4376-4ded-afc9-5d99cfd95aff", How::Entry, 7, -1, {kSwordTag}, "LightChain1 (kiln#339's sequence)"},
        {"565411c6-b057-4997-ae4e-f95e9e0ff48a", How::Entry, 9, -1, {kSwordTag}, "the heavy attack"},
        {"48d4eab1-9c98-4434-8983-6de73cc58102", How::Entry, 2, -1, {}, "the plunge (its entry has no tag)"},
        // follow-ups: the tags of the entry for the press's trigger, as the game's follow-up copy gives them
        {"b28fd813-8918-4867-84d9-709d80e12202", How::FollowUp, 7, 1, {kSwordTag}, "LightChain2 (LightChain1's Primary follow-up)"},
        {"e9fdb3a1-dd67-4655-885f-83363bf88e50", How::FollowUp, 7, 1, {kSwordTag}, "LightChain3 (two links in)"},
        {"32e6512d-abd0-455a-b24b-af68561e2b96", How::FollowUp, 7, 1, {kSwordTag}, "the parry's riposte"},
        {"ca276aa2-335c-4593-8cd4-a85bd9ef9467", How::FollowUp, 7, 1, {kSwordTag}, "the block's attack"},
    };
    for (const Real& c : real) {
        reads = found = 0;
        const auto r = kab::tags::derive(L, sword.data(), sword.size(), nullptr, 0, id_of(guid_of(c.seq)), -1, of);
        const bool ok = r.how == c.how && r.entry == c.entry && r.trigger == c.trigger && tags_are(r, c.tags);
        CHECK(ok);
        CHECK(reads == found);  // every sequence the search read is in the extract: the answer is the full data's
        std::printf("item_tags_test: sword, %s: %u tag(s) from %s, entry %u, trigger %d, %d sequences read%s\n", c.what,
                    r.tags.count, kab::tags::how_name(r.how), r.entry, r.trigger, reads, ok ? "" : "  <-- WRONG");
    }
    // item_use's Primary preference changes nothing here
    const auto p = kab::tags::derive(L, sword.data(), sword.size(), nullptr, 0, id_of(guid_of(real[0].seq)), 1, of);
    CHECK(p.how == How::Entry && p.entry == 7 && tags_are(p, {kSwordTag}));

    // a villager's bow shot (docs/re/villager-ranged.md): Weapon_T2_2H_Bow_02 with Ammo_T4_Arrow_Bone_lvl27 playing the
    // arrow's Attack_Player_Ranged_Bow_Shoot: the bow's equipment tag, then the arrow's 5f69ab04, the tag its physical
    // arrow spawn requires
    const auto bow = item_file("08e0f13b-3119-45fb-a40f-146f821d86b2");
    const auto arrow = item_file("04bcae9b-c440-4fc5-854e-8f2335cd0bdc");
    const Guid kBowTag = guid_of("8494414e-c399-4b32-ac7b-24bdc61fec8d");
    CHECK(!bow.empty() && !arrow.empty());
    const auto r = kab::tags::derive(L, bow.data(), bow.size(), arrow.data(), arrow.size(),
                                     id_of(guid_of("ca6fdde3-8890-42d5-bf3f-1e216a87ceec")), -1, of);
    const bool ok = r.how == How::AmmoEntry && r.entry == 0 && tags_are(r, {kBowTag, guid_of("5f69ab04-2623-4a34-9765-cc521a918944")});
    CHECK(ok);
    std::printf("item_tags_test: bow with bone arrows, the shot: %u tag(s) from %s%s\n", r.tags.count, kab::tags::how_name(r.how),
                ok ? "" : "  <-- WRONG");
    // the bow's own Primary (the draw) with the arrows: the arrow has no entry for it, the bow's (its tag once)
    const auto d = kab::tags::derive(L, bow.data(), bow.size(), arrow.data(), arrow.size(),
                                     id_of(guid_of("07a47364-8c18-4763-84e8-c71f4a5a2c5b")), -1, of);
    CHECK(d.how == How::Entry && d.entry == 0 && tags_are(d, {kBowTag}));
}

int main() {
    build_types();
    test_resolve();
    test_entries();
    test_follow_ups();
    test_ammunition();
    test_cache();
    test_game_data();
    for (auto* t : g_types) delete t;
    g_types.clear();
    if (g_fail) {
        std::printf("item_tags_test: %d FAIL\n", g_fail);
        return 1;
    }
    std::printf("item_tags_test: PASS\n");
    return 0;
}
