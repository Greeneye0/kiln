// SPDX-License-Identifier: MIT
// kiln-emf host tests: a stand-in for kiln.types (no game) that answers what native/core/abi/kiln_game_enum.hpp asks:
// a struct's own fields and size, a type's size, an enum's values, by qualified name. The game numbers and layouts
// kiln-emf reads by name since 0.2.0-dev.32.16 come from here in the tests, so a test can rename, renumber or drop one.
// A struct can name a base class (Catalog::derive: KilnTypeInfo.inner, as the game's reflection lists most event
// fields on a base, e.g. HitCandidate : HitEvent : BaseHitEvent); none by default.
#pragma once
#include <cstring>
#include <map>
#include <string>
#include <utility>
#include <vector>

#include "services/kiln_types.h"

namespace fake_game_types {

struct Type {
    std::string qname;
    uint32_t size = 0;
    uint8_t kind = KILN_TYPE_STRUCT;
    std::vector<std::pair<std::string, uint64_t>> fields;  // name, offset (each field's type: a u8 of `width` bytes)
    std::vector<uint32_t> widths;
    std::vector<std::pair<std::string, int64_t>> values;  // an enum's
};

struct Catalog {
    std::map<std::string, Type> types;
    std::map<uint32_t, Type> scalars;  // the field types, by width
    std::map<std::string, std::string> bases;  // a struct's base class, by qualified name (KilnTypeInfo.inner)
    std::vector<std::string> events;           // the game's list of event types, by qualified name (each one in `types`)
    Type& add_struct(const std::string& qname, uint32_t size, std::vector<std::pair<std::string, uint64_t>> fields,
                     std::vector<uint32_t> widths = {}) {
        Type& t = types[qname];
        t = Type{qname, size, KILN_TYPE_STRUCT, std::move(fields), std::move(widths), {}};
        t.widths.resize(t.fields.size(), 1);
        for (uint32_t w : t.widths) scalars[w] = Type{"w" + std::to_string(w), w, KILN_TYPE_U8, {}, {}, {}};
        return t;
    }
    Type& add_enum(const std::string& qname, std::vector<std::pair<std::string, int64_t>> values) {
        Type& t = types[qname];
        t = Type{qname, 1, KILN_TYPE_ENUM, {}, {}, std::move(values)};
        return t;
    }
    void drop(const std::string& qname) { types.erase(qname); }
    // `qname`'s base class is `base` (the fields of `base` are not `qname`'s own; a base sits at offset 0).
    void derive(const std::string& qname, const std::string& base) { bases[qname] = base; }
};

inline Catalog* current = nullptr;

inline const Type* of(const KilnType* h) {
    if (!current || !h) return nullptr;
    for (auto& [n, t] : current->types)
        if (reinterpret_cast<const KilnType*>(&t) == h) return &t;
    for (auto& [w, t] : current->scalars)
        if (reinterpret_cast<const KilnType*>(&t) == h) return &t;
    return nullptr;
}
inline KilnStr ks(const std::string& s) { return {s.data(), s.size()}; }

inline const KilnType* KILN_CALL type_by_name(KilnStr name) {
    if (!current || !name.ptr) return nullptr;
    auto it = current->types.find(std::string(name.ptr, name.len));
    return it == current->types.end() ? nullptr : reinterpret_cast<const KilnType*>(&it->second);
}
inline uint32_t KILN_CALL event_type_count() { return current ? static_cast<uint32_t>(current->events.size()) : 0; }
inline const KilnType* KILN_CALL event_type_at(uint32_t i) {
    return i < event_type_count() ? type_by_name(ks(current->events[i])) : nullptr;
}
inline KilnResult KILN_CALL type_info(const KilnType* h, KilnTypeInfo* out) {
    const Type* t = of(h);
    if (!out || out->size < sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
    if (!t) return KILN_ERR_NOT_FOUND;
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    out->name = out->qualified_name = ks(t->qname);
    out->type_size = t->size;
    out->kind = t->kind;
    out->field_count = static_cast<uint32_t>(t->kind == KILN_TYPE_ENUM ? t->values.size() : t->fields.size());
    if (t->kind == KILN_TYPE_STRUCT) {
        const auto base = current->bases.find(t->qname);
        const auto bt = base == current->bases.end() ? current->types.end() : current->types.find(base->second);
        if (bt != current->types.end()) out->inner = reinterpret_cast<const KilnType*>(&bt->second);
    }
    return KILN_OK;
}
inline KilnResult KILN_CALL type_field(const KilnType* h, uint32_t i, KilnTypeField* out) {
    const Type* t = of(h);
    if (!out || !t || t->kind != KILN_TYPE_STRUCT || i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = ks(t->fields[i].first);
    out->type = reinterpret_cast<const KilnType*>(&current->scalars.at(t->widths[i]));
    out->offset = t->fields[i].second;
    return KILN_OK;
}
inline KilnResult KILN_CALL type_enum(const KilnType* h, uint32_t i, KilnStr* name, int64_t* value) {
    const Type* t = of(h);
    if (!t || t->kind != KILN_TYPE_ENUM || i >= t->values.size() || !name || !value) return KILN_ERR_NOT_FOUND;
    *name = ks(t->values[i].first);
    *value = t->values[i].second;
    return KILN_OK;
}

// A kiln.types table over `catalog` (the members kiln_game_enum.hpp calls, and the event list).
inline KilnTypesApi api(Catalog* catalog) {
    current = catalog;
    KilnTypesApi a{};
    a.header = {sizeof a, KILN_TYPES_VERSION};
    a.type_by_name = &type_by_name;
    a.type_info = &type_info;
    a.type_field = &type_field;
    a.type_enum = &type_enum;
    a.event_type_count = &event_type_count;
    a.event_type_at = &event_type_at;
    return a;
}

// keen::enemy01::State and keen::FactionType as every build Kiln has a record of has them (clients 26430625, 27054636,
// 27063612, 27093864; servers 26430253, 27054986, 27094742), shifted by `shift` to stand for a game that renumbered them.
inline void add_enemy_states(Catalog& c, int64_t shift = 0) {
    std::vector<std::pair<std::string, int64_t>> s = {
        {"Idle", 2}, {"Combat", 6}, {"ControlledByAttack", 14}, {"Roaming", 15}, {"Falling", 18}, {"Hit", 19},
        {"Guard", 20}, {"Landing", 22}, {"BlockProjectile", 23}, {"Circling", 26}, {"Stunned", 29}};
    for (auto& [n, v] : s) v += shift;
    c.add_enum("keen::enemy01::State", std::move(s));
    c.add_enum("keen::FactionType", {{"Player", 7 + shift}, {"PlayerAlly", 11 + shift}});
}
// keen::BuffType (the fields kiln-emf reads, with their sizes) and keen::BuffTypeCollectionResource as every build Kiln has
// a record of has them; `shift` moves every BuffType field that far and grows the record by it (a game that added a
// field in front).
inline void add_buff_types(Catalog& c, uint64_t shift = 0) {
    std::vector<std::pair<std::string, uint64_t>> f = {
        {"buffTypeId", 0},       {"slot", 4},          {"applyType", 5},           {"defaultLifeTime", 8},
        {"name", 0x10},          {"description", 0x20}, {"isFoodPoison", 0x30},     {"hideInUi", 0x31},
        {"showAsTag", 0x32},     {"despawnOnDeath", 0x49}, {"isSaved", 0x4a},       {"factionExcludeMask", 0x5c},
        {"onTimeout", 0x88},     {"onTimeoutIsSet", 0x98}};
    for (auto& [n, o] : f) o += shift;
    c.add_struct("keen::BuffType", static_cast<uint32_t>(0xb8 + shift), std::move(f), {4, 1, 1, 8, 16, 16, 1, 1, 1, 1, 1, 2, 16, 1});
    c.add_struct("keen::BuffTypeCollectionResource", 0x20, {{"buffMap", 0}, {"buffs", 0x18}}, {0x18, 8});
}
inline uint64_t field_of(Catalog& c, const std::string& type, const std::string& name) {
    for (auto& [n, o] : c.types.at(type).fields)
        if (n == name) return o;
    return ~uint64_t{0};
}

inline int64_t value_of(Catalog& c, const std::string& type, const std::string& name) {
    for (auto& [n, v] : c.types.at(type).values)
        if (n == name) return v;
    return -1;
}

}  // namespace fake_game_types
