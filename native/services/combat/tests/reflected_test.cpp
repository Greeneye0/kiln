// SPDX-License-Identifier: MIT
// kiln.combat's reflected layouts (reflected_hit.h, since 0.2.0-dev.32.16), on the host over a fake kiln.types: Kiln's
// WorldTransform view, the HitCandidate transforms a damage request writes and the HitEventFlags bits, as the reflection
// of every supported build has them (sigdb/types: client 26430625 .. server 27094742 agree). A name a build lacks or
// moves turns off only what reads it: the transform view, damage requests, or one flag bit; never the others.
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../reflected_hit.h"

using namespace kc;

static int g_fail = 0;
#define CHECK(cond)                                                          \
    do {                                                                     \
        if (!(cond)) {                                                       \
            ++g_fail;                                                        \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);      \
        }                                                                    \
    } while (0)

namespace fake {
struct Field {
    std::string name, type;
    uint64_t offset;
};
struct Value {
    std::string name;
    int64_t value;
};
struct Type {
    std::string qname;
    uint32_t size = 0;
    uint8_t kind = KILN_TYPE_STRUCT;
    std::string base;  // a struct's base class (KilnTypeInfo.inner)
    std::vector<Field> fields;
    std::vector<Value> values;
};
std::map<std::string, Type> g_types;
const KilnType* handle(const Type* t) { return reinterpret_cast<const KilnType*>(t); }
const Type* of(const KilnType* t) { return reinterpret_cast<const Type*>(t); }
const Type* find(const std::string& n) {
    auto it = g_types.find(n);
    return it == g_types.end() ? nullptr : &it->second;
}
const KilnType* KILN_CALL by_name(KilnStr n) { return handle(find(std::string(n.ptr, n.len))); }
KilnResult KILN_CALL info(const KilnType* type, KilnTypeInfo* out) {
    const Type* t = of(type);
    if (!t || !out || out->size < sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
    out->qualified_name = KilnStr{t->qname.data(), t->qname.size()};
    out->type_size = t->size;
    out->kind = t->kind;
    out->field_count = static_cast<uint32_t>(t->kind == KILN_TYPE_STRUCT ? t->fields.size() : t->values.size());
    out->inner = t->base.empty() ? nullptr : handle(find(t->base));
    return KILN_OK;
}
KilnResult KILN_CALL field(const KilnType* type, uint32_t i, KilnTypeField* out) {
    const Type* t = of(type);
    if (!t || t->kind != KILN_TYPE_STRUCT || i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    const Type* ft = find(t->fields[i].type);
    if (!ft) return KILN_ERR_NOT_FOUND;  // as the real service: a field whose type is not in the table is not listed
    out->name = KilnStr{t->fields[i].name.data(), t->fields[i].name.size()};
    out->type = handle(ft);
    out->offset = t->fields[i].offset;
    return KILN_OK;
}
KilnResult KILN_CALL value(const KilnType* type, uint32_t i, KilnStr* name, int64_t* v) {
    const Type* t = of(type);
    if (!t || i >= t->values.size()) return KILN_ERR_NOT_FOUND;
    *name = KilnStr{t->values[i].name.data(), t->values[i].name.size()};
    *v = t->values[i].value;
    return KILN_OK;
}
const KilnTypesApi* api() {
    static KilnTypesApi a = [] {
        KilnTypesApi x{};
        x.header.size = sizeof x;
        x.header.version = KILN_TYPES_VERSION;
        x.type_by_name = &by_name;
        x.type_info = &info;
        x.type_field = &field;
        x.type_enum = &value;
        return x;
    }();
    return &a;
}

// The reflection every supported build has (sigdb/types/*: the same on all 7): targetTransform two bases up.
void build() {
    g_types.clear();
    auto add = [](Type t) { g_types[t.qname] = std::move(t); };
    add({"float", 4, KILN_TYPE_F32, "", {}, {}});
    add({"keen::WorldPosition", 24, KILN_TYPE_STRUCT, "", {}, {}});
    add({"keen::float3", 12, KILN_TYPE_STRUCT, "", {}, {}});
    add({"keen::Quaternion", 16, KILN_TYPE_STRUCT, "", {{"x", "float", 0}, {"y", "float", 4}, {"z", "float", 8}, {"w", "float", 12}}, {}});
    add({"keen::WorldTransform", 56, KILN_TYPE_STRUCT, "",
         {{"position", "keen::WorldPosition", 0}, {"orientation", "keen::Quaternion", 24}, {"scale", "keen::float3", 40}}, {}});
    add({"keen::MaterialFeedbackId", 4, KILN_TYPE_STRUCT, "", {}, {}});
    add({"keen::ecs::BaseHitEvent", 0xA0, KILN_TYPE_STRUCT, "",
         {{"targetTransform", "keen::WorldTransform", 8}, {"position", "keen::float3", 0x6C},
          {"rootSourceId", "keen::ecs::EntityId", 0x90}, {"targetId", "keen::ecs::EntityId", 0x94},
          {"flags", "keen::uint32", 0x98}, {"materialA", "keen::MaterialFeedbackId", 0x64},
          {"materialB", "keen::MaterialFeedbackId", 0x68}}, {}});
    add({"keen::uint8", 1, KILN_TYPE_U8, "", {}, {}});
    add({"keen::ecs::HitEvent", 0xF8, KILN_TYPE_STRUCT, "keen::ecs::BaseHitEvent",
         {{"rootTargetId", "keen::ecs::EntityId", 0xA0}, {"sourceId", "keen::ecs::EntityId", 0xA4},
          {"staminaChange", "keen::uint32", 0xC0}, {"impactId", "keen::uint32", 0xD4},
          {"weaponCategory", "keen::uint32", 0xD8}, {"attackCategory", "keen::uint8", 0xDF}}, {}});
    add({"keen::ecs::ParryEvent", 24, KILN_TYPE_STRUCT, "",
         {{"attackerEntityId", "keen::ecs::EntityId", 8}, {"blockerEntityId", "keen::ecs::EntityId", 12},
          {"staminaDrain", "keen::uint32", 16}}, {}});
    add({"keen::ecs::HitCandidate", 0x150, KILN_TYPE_STRUCT, "keen::ecs::HitEvent", {{"sourceTransform", "keen::WorldTransform", 0x108}}, {}});
    add({"keen::ecs::HitEventFlags", 4, KILN_TYPE_BITMASK32, "", {},
         {{"WasBlocked", 0}, {"WasParried", 1}, {"WasBlockBroken", 2}, {"WasKillingBlow", 13}, {"WasHealing", 14}, {"ForceInterrupt", 23}}});
    add({"keen::ecs::EntityId", 4, KILN_TYPE_STRUCT, "", {}, {}});
    add({"keen::ecs::EntityDiedEvent", 16, KILN_TYPE_STRUCT, "", {{"deadEntityId", "keen::ecs::EntityId", 8}}, {}});
    add({"keen::ecs::RevivedPlayerEvent", 8, KILN_TYPE_STRUCT, "",
         {{"targetEntityId", "keen::ecs::EntityId", 0}, {"sourceEntityId", "keen::ecs::EntityId", 4}}, {}});
    add({"keen::uint32", 4, KILN_TYPE_U32, "", {}, {}});
    add({"keen::bool", 1, KILN_TYPE_BOOL, "", {}, {}});
    add({"keen::ecs::CombatFlags", 13, KILN_TYPE_STRUCT, "", {{"immune", "keen::bool", 0}, {"propagateHits", "keen::bool", 1}}, {}});
    add({"keen::ecs::ImpactHierarchy", 16, KILN_TYPE_STRUCT, "", {{"parentImpactId", "keen::ecs::EntityId", 0}}, {}});
    add({"keen::ecs::NetworkHealth", 8, KILN_TYPE_STRUCT, "", {{"health", "keen::uint32", 0}, {"healthMax", "keen::uint32", 4}}, {}});
}
void drop_value(const std::string& type, const std::string& name) {
    auto& v = g_types[type].values;
    for (auto it = v.begin(); it != v.end(); ++it)
        if (it->name == name) {
            v.erase(it);
            return;
        }
}
}  // namespace fake

struct Result {
    bool transform_ok;
    DamageLayout dl;
    HitBits bits;
    std::string why;
};
// what combat.cpp's resolve_reflected() decides, for a hit record of `size` bytes (combat.hits on)
static Result resolve(const KilnTypesApi* T, int64_t size = 0x150) {
    Result r{};
    std::string why;
    r.transform_ok = check_transform_layout(T, &why);
    r.bits = hit_bits(T);
    r.dl = check_damage_layout(T, r.transform_ok, size, &why);
    r.why = why;
    return r;
}
static bool all_bits(const HitBits& b) {
    return b.killing_blow == 0x2000 && b.healing == 0x4000 && b.force_interrupt == 0x800000;
}

int main() {
    // every supported build: everything on, the values Kiln compiled in before 0.2.0-dev.32.16
    fake::build();
    Result r = resolve(fake::api());
    CHECK(r.transform_ok && r.dl.ok && r.dl.target_transform == 0x8 && r.dl.source_transform == 0x108 && all_bits(r.bits));
    CHECK(damage_writable(r.dl, r.bits, false, false) && damage_writable(r.dl, r.bits, true, true));

    // no kiln.types: transforms, damage requests and the bits are off, with a reason
    r = resolve(nullptr);
    CHECK(!r.transform_ok && !r.dl.ok && !r.bits.killing_blow && !r.bits.healing && !r.bits.force_interrupt);
    CHECK(!r.why.empty() && !damage_writable(r.dl, r.bits, false, false));

    // the orientation moved: Kiln's transform view and damage requests off; the flag bits stay
    fake::build();
    fake::g_types["keen::WorldTransform"].fields[1].offset = 28;
    r = resolve(fake::api());
    CHECK(!r.transform_ok && !r.dl.ok && all_bits(r.bits));
    CHECK(r.why.find("WorldTransform") != std::string::npos);

    // a WorldTransform of another size: the same
    fake::build();
    fake::g_types["keen::WorldTransform"].size = 64;
    r = resolve(fake::api());
    CHECK(!r.transform_ok && !r.dl.ok && all_bits(r.bits));

    // the HitCandidate has no sourceTransform: damage requests off; the transform view (event positions) and the bits stay
    fake::build();
    fake::g_types["keen::ecs::HitCandidate"].fields.clear();
    r = resolve(fake::api());
    CHECK(r.transform_ok && !r.dl.ok && all_bits(r.bits));
    CHECK(r.why.find("sourceTransform") != std::string::npos);

    // the base chain lost (targetTransform not found): the same
    fake::build();
    fake::g_types["keen::ecs::HitEvent"].base.clear();
    r = resolve(fake::api());
    CHECK(r.transform_ok && !r.dl.ok && all_bits(r.bits));

    // a transform past the record's end (captured size), or one that is no WorldTransform: damage requests off
    fake::build();
    fake::g_types["keen::ecs::HitCandidate"].fields[0].offset = 0x120;
    r = resolve(fake::api());
    CHECK(r.transform_ok && !r.dl.ok);
    fake::build();
    r = resolve(fake::api(), 0x13F);
    CHECK(r.transform_ok && !r.dl.ok);
    fake::build();
    fake::g_types["keen::ecs::HitCandidate"].fields[0].type = "keen::Quaternion";
    r = resolve(fake::api());
    CHECK(r.transform_ok && !r.dl.ok);

    // WasHealing gone: heals refuse, damage and forced interrupts still write; the other bits stay
    fake::build();
    fake::drop_value("keen::ecs::HitEventFlags", "WasHealing");
    r = resolve(fake::api());
    CHECK(r.transform_ok && r.dl.ok && !r.bits.healing && r.bits.killing_blow == 0x2000 && r.bits.force_interrupt == 0x800000);
    CHECK(damage_writable(r.dl, r.bits, false, false) && damage_writable(r.dl, r.bits, false, true));
    CHECK(!damage_writable(r.dl, r.bits, true, false));

    // ForceInterrupt gone: only forced-interrupt requests refuse
    fake::build();
    fake::drop_value("keen::ecs::HitEventFlags", "ForceInterrupt");
    r = resolve(fake::api());
    CHECK(r.dl.ok && !r.bits.force_interrupt && r.bits.healing == 0x4000);
    CHECK(damage_writable(r.dl, r.bits, true, false) && !damage_writable(r.dl, r.bits, false, true));

    // renumbered (a game update): the bit follows the name
    fake::build();
    for (auto& v : fake::g_types["keen::ecs::HitEventFlags"].values)
        if (v.name == "WasKillingBlow") v.value = 15;
    r = resolve(fake::api());
    CHECK(r.bits.killing_blow == 0x8000);

    // EntityDiedEvent (the deaths program's queue records, since 0.2.0-dev.32.16): 16 bytes, deadEntityId +8 on every
    // supported build; missing, moved out of the record or no entity id: no death is read (combat.deaths alone)
    {
        constexpr int64_t kBlock = 256 - 8;  // the records a queue block of 1 << 8 bytes holds (evq.block_shift's least)
        int64_t rec = -1, at = -1;
        std::string why;
        fake::build();
        CHECK(died_layout(fake::api(), kBlock, &rec, &at, &why) && rec == 0x10 && at == 8);
        CHECK(!died_layout(nullptr, kBlock, &rec, &at, &why) && !why.empty());
        fake::g_types.erase("keen::ecs::EntityDiedEvent");
        CHECK(!died_layout(fake::api(), kBlock, &rec, &at, &why) && why.find("EntityDiedEvent") != std::string::npos);
        fake::build();
        fake::g_types["keen::ecs::EntityDiedEvent"].fields[0].offset = 14;  // past the record's end
        CHECK(!died_layout(fake::api(), kBlock, &rec, &at, &why));
        fake::build();
        fake::g_types["keen::ecs::EntityDiedEvent"].fields[0].type = "keen::Quaternion";  // no entity id
        CHECK(!died_layout(fake::api(), kBlock, &rec, &at, &why));
        fake::build();
        fake::g_types["keen::ecs::EntityDiedEvent"].size = 24;  // a bigger record: followed
        fake::g_types["keen::ecs::EntityDiedEvent"].fields[0].offset = 16;
        CHECK(died_layout(fake::api(), kBlock, &rec, &at, &why) && rec == 24 && at == 16);
        // a record no queue block can hold: refused before the walk could read past a block's end
        fake::g_types["keen::ecs::EntityDiedEvent"].size = kBlock + 8;
        CHECK(!died_layout(fake::api(), kBlock, &rec, &at, &why) && why.find("queue block") != std::string::npos);
        CHECK(died_layout(fake::api(), kBlock + 8, &rec, &at, &why) && rec == kBlock + 8);
        CHECK(!died_layout(fake::api(), -1, &rec, &at, &why));  // no block size: nothing is read
        // the hit transforms and bits are unaffected by any of this
        r = resolve(fake::api());
        CHECK(r.transform_ok && r.dl.ok && all_bits(r.bits));
    }

    // RevivedPlayerEvent (the revives program's queue records, since 0.2.0-dev.33.23): 8 bytes, targetEntityId +0 and
    // sourceEntityId +4 on every supported build; missing, moved out of the record or not an entity id: no revive is read
    // (combat.revives alone; deaths are unaffected)
    {
        constexpr int64_t kBlock = 256 - 8;
        int64_t rec = -1, target = -1, source = -1;
        std::string why;
        fake::build();
        CHECK(revived_layout(fake::api(), kBlock, &rec, &target, &source, &why) && rec == 8 && target == 0 && source == 4);
        CHECK(!revived_layout(nullptr, kBlock, &rec, &target, &source, &why) && !why.empty());
        fake::g_types.erase("keen::ecs::RevivedPlayerEvent");
        CHECK(!revived_layout(fake::api(), kBlock, &rec, &target, &source, &why) &&
              why.find("RevivedPlayerEvent") != std::string::npos);
        fake::build();
        fake::g_types["keen::ecs::RevivedPlayerEvent"].fields[1].offset = 6;  // past the record's end
        CHECK(!revived_layout(fake::api(), kBlock, &rec, &target, &source, &why));
        fake::build();
        fake::g_types["keen::ecs::RevivedPlayerEvent"].fields[0].type = "keen::Quaternion";  // no entity id
        CHECK(!revived_layout(fake::api(), kBlock, &rec, &target, &source, &why));
        fake::build();
        fake::g_types["keen::ecs::RevivedPlayerEvent"].fields.pop_back();  // no source: refused (the reviver is part of it)
        CHECK(!revived_layout(fake::api(), kBlock, &rec, &target, &source, &why));
        fake::build();
        fake::g_types["keen::ecs::RevivedPlayerEvent"].size = 16;  // a bigger record, moved fields: followed
        fake::g_types["keen::ecs::RevivedPlayerEvent"].fields[0].offset = 8;
        fake::g_types["keen::ecs::RevivedPlayerEvent"].fields[1].offset = 12;
        CHECK(revived_layout(fake::api(), kBlock, &rec, &target, &source, &why) && rec == 16 && target == 8 && source == 12);
        fake::g_types["keen::ecs::RevivedPlayerEvent"].size = kBlock + 8;  // no queue block holds it
        CHECK(!revived_layout(fake::api(), kBlock, &rec, &target, &source, &why) && why.find("queue block") != std::string::npos);
        CHECK(!revived_layout(fake::api(), -1, &rec, &target, &source, &why));
        // EntityDiedEvent is read the same as before
        fake::build();
        int64_t drec = -1, dat = -1;
        CHECK(died_layout(fake::api(), kBlock, &drec, &dat, &why) && drec == 0x10 && dat == 8);
    }

    // HitEvent and ParryEvent for the blocks and parries programs (since 0.2.0-dev.33.42): every supported build has the offsets of
    // the fake; one missing or strange field and no block is read (parries, deaths and revives are unaffected, and the other
    // way round); without WasBlockBroken blocks are still read
    {
        constexpr int64_t kBlock = 256 - 8;
        std::string why;
        BlockedLayout b;
        ParryLayout p;
        fake::build();
        CHECK(blocked_layout(fake::api(), kBlock, &b, &why));
        CHECK(b.rec == 248 && b.flags == 152 && b.root_target == 160 && b.target == 148 && b.root_source == 144 && b.source == 164);
        CHECK(b.stamina == 192 && b.impact == 212 && b.material_a == 100 && b.material_b == 104 && b.weapon == 216 && b.attack == 223);
        CHECK(b.position == 108 && b.blocked == 0x1 && b.broken == 0x4);
        CHECK(parry_layout(fake::api(), kBlock, &p, &why) && p.rec == 24 && p.attacker == 8 && p.blocker == 12 && p.stamina == 16);
        CHECK(!blocked_layout(nullptr, kBlock, &b, &why) && !parry_layout(nullptr, kBlock, &p, &why));
        CHECK(!blocked_layout(fake::api(), 100, &b, &why) && why.find("queue block") != std::string::npos);
        CHECK(!parry_layout(fake::api(), 16, &p, &why) && why.find("queue block") != std::string::npos);
        fake::drop_value("keen::ecs::HitEventFlags", "WasBlockBroken");
        CHECK(blocked_layout(fake::api(), kBlock, &b, &why) && b.blocked == 0x1 && b.broken == 0);
        fake::drop_value("keen::ecs::HitEventFlags", "WasBlocked");
        b = BlockedLayout{};
        CHECK(!blocked_layout(fake::api(), kBlock, &b, &why) && why.find("WasBlocked") != std::string::npos && b.rec == -1);
        fake::build();
        fake::g_types["keen::ecs::HitEvent"].fields[2].type = "keen::uint8";  // staminaChange of another size
        CHECK(!blocked_layout(fake::api(), kBlock, &b, &why) && why.find("staminaChange") != std::string::npos);
        CHECK(parry_layout(fake::api(), kBlock, &p, &why));
        fake::build();
        fake::g_types["keen::ecs::ParryEvent"].fields[2].offset = 22;  // past the record's end
        CHECK(!parry_layout(fake::api(), kBlock, &p, &why) && why.find("staminaDrain") != std::string::npos);
        fake::g_types.erase("keen::ecs::ParryEvent");
        CHECK(!parry_layout(fake::api(), kBlock, &p, &why) && blocked_layout(fake::api(), kBlock, &b, &why));
        fake::build();
    }

    // check_view (reflected_view.h, since 0.2.0-dev.32.16), as combat.cpp checks Kiln's NetworkHealth view for the
    // replicated health reads: every supported build matches; a size, a moved field, a field of another size, a missing
    // field or type, or no kiln.types: refused with the reason
    {
        struct View {
            uint32_t current, max;
        };
        const auto check = [](std::string* why) {
            return check_view(fake::api(), "keen::ecs::NetworkHealth", sizeof(View),
                              {{"health", offsetof(View, current), 4}, {"healthMax", offsetof(View, max), 4}}, why);
        };
        std::string why;
        fake::build();
        CHECK(check(&why) && why.empty());
        fake::g_types["keen::ecs::NetworkHealth"].size = 12;
        CHECK(!check(&why) && why.find("size") != std::string::npos);
        fake::build();
        fake::g_types["keen::ecs::NetworkHealth"].fields[1].offset = 8;
        why.clear();
        CHECK(!check(&why) && why.find("healthMax") != std::string::npos);
        fake::build();
        fake::g_types["keen::ecs::NetworkHealth"].fields[0].type = "keen::ecs::EntityDiedEvent";  // 16 bytes
        CHECK(!check(&why));
        fake::build();
        fake::g_types["keen::ecs::NetworkHealth"].fields.pop_back();
        CHECK(!check(&why));
        fake::build();
        fake::g_types.erase("keen::ecs::NetworkHealth");
        CHECK(!check(&why));
        CHECK(!check_view(nullptr, "keen::ecs::NetworkHealth", 8, {}, &why) && why == "kiln.types is not available");
        fake::build();
    }

    // How a hit goes on from a part of a creature to its parent (since 0.2.0-dev.33.31): a bool and an entity id, by name;
    // missing or of another size: off, and a held hit counts for its target and its root target
    {
        std::string why;
        fake::build();
        const PartLayout p = check_part_layout(fake::api(), &why);
        CHECK(p.ok && p.passes == 1 && p.parent == 0 && why.empty());
        fake::g_types["keen::ecs::CombatFlags"].fields[1].type = "keen::uint32";
        CHECK(!check_part_layout(fake::api(), &why).ok && why.find("propagateHits") != std::string::npos);
        fake::build();
        fake::g_types["keen::ecs::ImpactHierarchy"].fields[0].name = "parent";
        CHECK(!check_part_layout(fake::api(), &why).ok && why.find("parentImpactId") != std::string::npos);
        fake::build();
        fake::g_types.erase("keen::ecs::ImpactHierarchy");
        CHECK(!check_part_layout(fake::api(), &why).ok);
        CHECK(!check_part_layout(nullptr, &why).ok);
        fake::build();
    }

    // The materials a hit's sound and sparks go by (since 0.2.0-dev.33.28): materialA (what hit) +0x64 and materialB (what
    // was hit) +0x68 on every supported build, read by name; missing, of another size or past the record: neither read nor
    // written. A hit a listener leaves alone is not written.
    {
        std::string why;
        fake::build();
        MaterialLayout m = check_material_layout(fake::api(), 0x150, &why);
        CHECK(m.ok && m.a == 0x64 && m.b == 0x68 && why.empty());
        uint8_t rec[0x150];
        std::memset(rec, 0x5A, sizeof rec);
        const uint32_t blade = 0x1bfcab66, plate = 0x8c53e584, leather = 0x292c445f;
        std::memcpy(rec + 0x64, &blade, 4);
        std::memcpy(rec + 0x68, &leather, 4);
        uint32_t a = 7, b = 7;
        read_materials(rec, m, &a, &b);
        CHECK(a == blade && b == leather);
        CHECK(!write_materials(rec, m, a, b, a, b));
        CHECK(write_materials(rec, m, a, b, a, plate));
        read_materials(rec, m, &a, &b);
        CHECK(a == blade && b == plate);
        CHECK(rec[0x63] == 0x5A && rec[0x6C] == 0x5A);  // nothing beside the two words
        CHECK(write_materials(rec, m, a, b, 0, plate));  // one side alone: nothing known of what hit
        read_materials(rec, m, &a, &b);
        CHECK(a == 0 && b == plate);

        // another hit of the same impact, on another part (its event spoke of `blade` on `leather`): a side the listener left
        // alone keeps that hit's own material
        const uint32_t flesh = 0x66bd5f4d;
        std::memcpy(rec + 0x64, &blade, 4);
        std::memcpy(rec + 0x68, &flesh, 4);
        CHECK(!write_materials(rec, m, blade, leather, blade, leather));
        read_materials(rec, m, &a, &b);
        CHECK(a == blade && b == flesh);
        CHECK(write_materials(rec, m, blade, leather, 0, leather));
        read_materials(rec, m, &a, &b);
        CHECK(a == 0 && b == flesh);
        CHECK(write_materials(rec, m, blade, leather, blade, plate));
        read_materials(rec, m, &a, &b);
        CHECK(a == 0 && b == plate);

        // no layout: nothing is read (0, 0) and nothing written
        const MaterialLayout none;
        a = b = 7;
        read_materials(rec, none, &a, &b);
        CHECK(a == 0 && b == 0);
        uint8_t before[sizeof rec];
        std::memcpy(before, rec, sizeof rec);
        CHECK(!write_materials(rec, none, 0, 0, blade, leather) && !std::memcmp(before, rec, sizeof rec));

        CHECK(!check_material_layout(nullptr, 0x150, &why).ok && why == "kiln.types is not available");
        fake::build();
        fake::g_types["keen::ecs::BaseHitEvent"].fields.pop_back();  // no materialB: the pair is off
        why.clear();
        m = check_material_layout(fake::api(), 0x150, &why);
        CHECK(!m.ok && m.a < 0 && m.b < 0 && why.find("materialB") != std::string::npos);
        fake::build();
        fake::g_types["keen::MaterialFeedbackId"].size = 8;
        CHECK(!check_material_layout(fake::api(), 0x150, &why).ok);
        fake::build();
        CHECK(!check_material_layout(fake::api(), 0x68, &why).ok);  // materialB would lie past the record
        // the transforms and bits don't care
        fake::build();
        fake::g_types["keen::ecs::BaseHitEvent"].fields.pop_back();
        r = resolve(fake::api());
        CHECK(r.transform_ok && r.dl.ok && all_bits(r.bits));
    }

    std::printf("reflected_test: %s\n", g_fail ? "FAILED" : "ok");
    return g_fail ? 1 : 0;
}
