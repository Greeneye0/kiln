// SPDX-License-Identifier: MIT
// gate: binder creatureState (the attribute ids of creatureState.attributes, read from the game's resource)
// kiln.combat attributes: reads the game's attribute resource (keen::AttributeContainerResource) into groups of
// named attribute ids. Portable (no Windows headers), so tests/attr_test.cpp runs the same code on the resource bytes
// that tools/kfc extracts. Evidence: docs/re/combat.md "Attributes".
//
// The resource: `attributes` = BlobArray<BaseAttributeResource>. A group is the attributes of one component (Health,
// Stamina, Mana, BodyHeat, Oxygen, ...): BaseAttributeResource {HashKey32 type; BlobArray<HashKey32> ids;
// BlobArray<AttributeStructure> structure; BlobArray<string> debugNames}. ids[i], debugNames[i] and structure[i] are the
// same slot i of the component's dataStorage; ids[0] is the group's root id (the component's rootId). structure[i].
// calculation is the formula the game re-runs after a write: a BlobArray of u32 commands (op << 16 | argument), e.g.
// Stamina's slot 0 = [Load 0, Load 1, Load 2, Clamp]: current = clamp(current, Stamina_Min, Stamina_Max).
// A BlobArray is {s32 offset from the field's own address, u32 count}; a BlobString {s32 offset, u32 length}.
// The offsets and sizes below are the defaults of svn 1287369; the service replaces them with what kiln.types reflects.
#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

namespace kc::attr {

struct Layout {
    uint32_t container_attrs = 0;                      // AttributeContainerResource.attributes
    uint32_t elem_size = 28;                           // BaseAttributeResource
    uint32_t off_type = 0, off_ids = 4, off_structure = 0xC, off_names = 0x14;
    uint32_t id_size = 4, name_size = 8;               // HashKey32, keen::string (a BlobString)
    uint32_t st_size = 16, st_calc = 8;                // AttributeStructure, .calculation
    uint32_t cmd_size = 4;                             // AttributeCommand
    uint32_t op_load = 2, op_clamp = 12;               // keen::AttributeOps Load, Clamp
    // since 0.2.0-dev.32.11 (max health): LoadRef, Add, ScaleToNewMax; max_ops_known false = kiln.types did not name them
    uint32_t op_loadref = 3, op_add = 6, op_scale = 13;
    bool max_ops_known = true;
    // Optional Shroud time requires Push, Substract, Max and Add, independently of max health.
    uint32_t op_push = 5, op_sub = 7, op_max = 15;
    bool shroud_ops_known = true;
};

struct Attr {
    std::string name;
    uint32_t id = 0;
};

struct Group {
    uint32_t type = 0;                     // BaseAttributeResource.type: FNV-1a of "sint32", "uint32" or "float32" (since 0.2.0-dev.32.37)
    std::vector<Attr> attrs;               // slot order
    std::vector<uint32_t> first_formula;   // structure[0].calculation: the current value's formula
    std::vector<std::vector<uint32_t>> formulas;  // structure[i].calculation of every slot (since 0.2.0-dev.32.11)
    bool exact_structure = true;  // one structure record per attribute
    uint32_t root() const { return attrs.empty() ? 0 : attrs[0].id; }
    const std::string& root_name() const { return attrs[0].name; }
    int slot_of(std::string_view name) const {
        for (size_t i = 0; i < attrs.size(); ++i)
            if (attrs[i].name == name) return static_cast<int>(i);
        return -1;
    }
};

namespace detail {
template <class T>
inline bool rd(const uint8_t* d, size_t n, size_t off, T* out) {
    if (off > n || n - off < sizeof(T)) return false;
    std::memcpy(out, d + off, sizeof(T));
    return true;
}
// A BlobArray field at `field`: where its elements start and how many. false when it does not fit the buffer.
inline bool blob(const uint8_t* d, size_t n, size_t field, uint32_t elem, size_t* start, uint32_t* count) {
    int32_t rel = 0;
    uint32_t c = 0;
    if (!rd(d, n, field, &rel) || !rd(d, n, field + 4, &c)) return false;
    if (c == 0) {
        *start = 0, *count = 0;
        return true;
    }
    const int64_t at = static_cast<int64_t>(field) + rel;
    if (at < 0 || static_cast<uint64_t>(at) > n || elem == 0 || c > (n - static_cast<size_t>(at)) / elem) return false;
    *start = static_cast<size_t>(at), *count = c;
    return true;
}
}  // namespace detail

inline bool parse_group(const uint8_t* d, size_t n, const Layout& L, uint32_t g, size_t base, Group* out, std::string* why) {
    using detail::blob;
    using detail::rd;
    size_t ids = 0, names = 0, structure = 0;
    uint32_t id_count = 0, name_count = 0, st_count = 0;
    if (!blob(d, n, base + L.off_ids, L.id_size, &ids, &id_count) ||
        !blob(d, n, base + L.off_names, L.name_size, &names, &name_count) ||
        !blob(d, n, base + L.off_structure, L.st_size, &structure, &st_count))
        return *why = "group " + std::to_string(g) + ": an array is outside the resource", false;
    if (id_count == 0 || id_count != name_count || id_count > 255)
        return *why = "group " + std::to_string(g) + ": ids and names differ in number", false;
    Group grp;
    grp.exact_structure = st_count == id_count;
    if (!rd(d, n, base + L.off_type, &grp.type)) return *why = "group " + std::to_string(g) + ": its type is outside the resource", false;
    for (uint32_t i = 0; i < id_count; ++i) {
        Attr a;
        if (!rd(d, n, ids + static_cast<size_t>(i) * L.id_size, &a.id)) return *why = "an id is outside the resource", false;
        const size_t field = names + static_cast<size_t>(i) * L.name_size;
        int32_t rel = 0;
        uint32_t len = 0;
        if (!rd(d, n, field, &rel) || !rd(d, n, field + 4, &len)) return *why = "a name is outside the resource", false;
        const int64_t at = static_cast<int64_t>(field) + rel;
        if (at < 0 || static_cast<uint64_t>(at) > n || len > 256 || len > n - static_cast<size_t>(at))
            return *why = "a name is outside the resource", false;
        a.name.assign(reinterpret_cast<const char*>(d + at), len);
        grp.attrs.push_back(std::move(a));
    }
    // every slot's formula (structure[i] describes slot i); [0] is the current value's
    for (uint32_t k = 0; k < st_count && k < id_count; ++k) {
        size_t calc = 0;
        uint32_t calc_count = 0;
        if (!blob(d, n, structure + static_cast<size_t>(k) * L.st_size + L.st_calc, L.cmd_size, &calc, &calc_count)) {
            if (k == 0) return *why = "a formula is outside the resource", false;
            break;  // a later slot's formula: only the maximum's modifier needs it (it then stays off)
        }
        std::vector<uint32_t> f;
        for (uint32_t i = 0; i < calc_count; ++i) {
            uint32_t cmd = 0;
            rd(d, n, calc + static_cast<size_t>(i) * L.cmd_size, &cmd);
            f.push_back(cmd);
        }
        grp.formulas.push_back(std::move(f));
    }
    if (!grp.formulas.empty()) grp.first_formula = grp.formulas[0];
    *out = std::move(grp);
    return true;
}

// Identify a malformed optional group through an independently readable root id or name. Otherwise keep the
// parser's original failure, since it may be one of the five required groups.
inline bool fog_root(const uint8_t* d, size_t n, const Layout& L, size_t base) {
    size_t at = 0;
    uint32_t count = 0, id = 0, len = 0;
    int32_t rel = 0;
    if (detail::blob(d, n, base + L.off_ids, L.id_size, &at, &count) && count && detail::rd(d, n, at, &id) &&
        id == 0x6951df16u) return true;
    if (!detail::blob(d, n, base + L.off_names, L.name_size, &at, &count) || !count ||
        !detail::rd(d, n, at, &rel) || !detail::rd(d, n, at + 4, &len)) return false;
    constexpr std::string_view root = "FogResistance";
    const int64_t start = static_cast<int64_t>(at) + rel;
    return len == root.size() && start >= 0 && static_cast<uint64_t>(start) <= n && len <= n - size_t(start) &&
           !std::memcmp(d + start, root.data(), len);
}

// Strict by default. The live resolver may discard a damaged, identifiable FogResistance group only.
inline bool parse_container(const uint8_t* d, size_t n, const Layout& L, std::vector<Group>* out, std::string* why,
                            bool* skipped_fog = nullptr) {
    if (skipped_fog) *skipped_fog = false;
    out->clear();
    size_t groups = 0;
    uint32_t group_count = 0;
    if (!detail::blob(d, n, L.container_attrs, L.elem_size, &groups, &group_count))
        return *why = "the group array is outside the resource", false;
    for (uint32_t g = 0; g < group_count; ++g) {
        const size_t base = groups + static_cast<size_t>(g) * L.elem_size;
        Group grp;
        if (!parse_group(d, n, L, g, base, &grp, why)) {
            if (!skipped_fog || !fog_root(d, n, L, base)) return false;
            *skipped_fog = true;
            continue;
        }
        out->push_back(std::move(grp));
    }
    return true;
}

// ---- kiln.attributes (since 0.2.0-dev.32.37): any attribute by id ----
// The value types of BaseAttributeResource.type, FNV-1a of the type's name; the numbers are KILN_ATTRIBUTE_* (kiln_attributes.h).
inline constexpr uint32_t kTypeSint32 = 0x9859f31eu, kTypeUint32 = 0x32940becu, kTypeFloat32 = 0xe89f7410u;
inline uint8_t value_type(uint32_t type_hash) {
    switch (type_hash) {
    case kTypeSint32: return 0;
    case kTypeUint32: return 1;
    case kTypeFloat32: return 2;
    default: return 0xFF;
    }
}
// A slot's four bytes as a number by its group's value type (an unknown type reads as a signed integer).
inline double value_of(uint32_t bits, uint8_t type) {
    if (type == 1) return static_cast<double>(bits);
    if (type == 2) {
        float f = 0;
        std::memcpy(&f, &bits, sizeof f);
        return static_cast<double>(f);
    }
    int32_t i = 0;
    std::memcpy(&i, &bits, sizeof i);
    return static_cast<double>(i);
}
// FNV-1a-32 of a text: a component type's hash is that of its qualified name ("keen::ecs::" + the group's root).
inline uint32_t fnv1a(std::string_view s) {
    uint32_t h = 0x811c9dc5u;
    for (const char c : s) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}

// Every attribute's place, by id: its group (an index into the groups it was built from) and slot, sorted by id so a read
// finds it by a binary search instead of the game's AttrFind and a scan of the groups. kiln.combat builds it once from the
// resource and keeps only the entries the game's registry agrees with (combat.cpp resolve_attributes). Since 0.2.0-dev.32.37.
struct IndexEntry {
    uint32_t id = 0;
    uint16_t group = 0;
    uint16_t slot = 0;
};
inline std::vector<IndexEntry> build_index(const std::vector<Group>& groups) {
    std::vector<IndexEntry> out;
    for (size_t g = 0; g < groups.size() && g <= 0xFFFF; ++g)
        for (size_t i = 0; i < groups[g].attrs.size(); ++i)
            out.push_back(IndexEntry{groups[g].attrs[i].id, static_cast<uint16_t>(g), static_cast<uint16_t>(i)});
    // stable: an id listed twice (never in the game's data) keeps its first place
    std::stable_sort(out.begin(), out.end(), [](const IndexEntry& a, const IndexEntry& b) { return a.id < b.id; });
    out.erase(std::unique(out.begin(), out.end(), [](const IndexEntry& a, const IndexEntry& b) { return a.id == b.id; }), out.end());
    return out;
}
inline const IndexEntry* find_in_index(const std::vector<IndexEntry>& index, uint32_t id) {
    const auto it = std::lower_bound(index.begin(), index.end(), id, [](const IndexEntry& e, uint32_t v) { return e.id < v; });
    return it != index.end() && it->id == id ? &*it : nullptr;
}

// Required pairs. The optional Shroud pair qualifies independently (shroud_time.h). The names are the attribute resource's debug names.
struct KindSpec {
    uint32_t kind;
    const char* root;  // the group's first attribute, which is also the component's name (keen::ecs::<root>)
};
inline constexpr KindSpec kKinds[] = {
    {1, "Health"}, {2, "Stamina"}, {3, "Mana"}, {4, "BodyHeat"}, {5, "Oxygen"},
};

struct Pair {
    uint32_t kind = 0;
    std::string root;
    uint32_t root_id = 0;
    uint32_t cur_id = 0, min_id = 0, max_id = 0;
    int cur_slot = 0, min_slot = -1, max_slot = -1;
    bool game_clamp = false;            // the current value's formula is Clamp(current, min, max)
    std::vector<Attr> attrs;            // every attribute of the component, in slot order (slot = index)
    std::vector<uint32_t> max_formula;  // the maximum's own formula (structure[max_slot]), since 0.2.0-dev.32.11
};

// The pair of `spec` in the parsed groups: the group whose first attribute is `root`, with its `<root>_Min` and
// `<root>_Max`. game_clamp is true when the group's first formula is exactly [Load cur, Load min, Load max, Clamp].
inline bool resolve_pair(const std::vector<Group>& groups, const KindSpec& spec, const Layout& L, Pair* out, std::string* why) {
    for (const Group& g : groups) {
        if (g.attrs.empty() || g.attrs[0].name != spec.root) continue;
        Pair p;
        p.kind = spec.kind;
        p.root = spec.root;
        p.root_id = g.root();
        p.cur_id = g.attrs[0].id;
        p.cur_slot = 0;
        p.attrs = g.attrs;
        const int mx = g.slot_of(std::string(spec.root) + "_Max");
        const int mn = g.slot_of(std::string(spec.root) + "_Min");
        if (mx < 0) return *why = std::string(spec.root) + ": no maximum attribute", false;
        p.max_slot = mx, p.max_id = g.attrs[mx].id;
        if (mn >= 0) p.min_slot = mn, p.min_id = g.attrs[mn].id;
        if (static_cast<size_t>(mx) < g.formulas.size()) p.max_formula = g.formulas[mx];
        const auto& f = g.first_formula;
        auto cmd = [&](uint32_t op, int slot) { return (op << 16) | static_cast<uint32_t>(slot & 0xFFFF); };
        p.game_clamp = f.size() == 4 && f[0] == cmd(L.op_load, 0) && mn >= 0 && f[1] == cmd(L.op_load, mn) &&
                       f[2] == cmd(L.op_load, mx) && (f[3] >> 16) == L.op_clamp;
        *out = p;
        return true;
    }
    return *why = std::string(spec.root) + ": no such attribute group", false;
}

// ---- the maximum's modifier (since 0.2.0-dev.32.11, Combat.RaiseMaxHealth) ----
// The game raises a maximum with an attribute of its own: food, rings and armour add to `<root>_Max_Adder` (their
// applyAttributeValue / revertApplyAttributeValue pair), and the maximum's formula adds it to `<root>_Max_Base`. Health on
// server 27054986: Health_Max = [LoadRef 0, Load 1, Load 7, Load 2, Load 3, Add, ScaleToNewMax], i.e. base + adder, with the
// current value moved to keep its share of the range when the maximum changes (docs/re/combat.md "Maximum health").
struct MaxBonus {
    int base_slot = -1, adder_slot = -1;
    uint32_t base_id = 0, adder_id = 0;
    bool keeps_share = false;  // the formula ends in ScaleToNewMax of the current value: a full creature stays full
};

// The slots of `p`'s maximum when its formula is exactly base + adder: [Load base, Load adder, Add] (either order), alone or
// inside [LoadRef current, Load min, Load max, <that>, ScaleToNewMax]. Anything else (a multiplied or clamped adder, another
// slot, unknown ops) is refused with `why`: a Kiln share of the adder would not be one point of maximum per point.
inline bool resolve_max_bonus(const Pair& p, const Layout& L, MaxBonus* out, std::string* why) {
    if (!L.max_ops_known) return *why = "keen::AttributeOps has no LoadRef / Add / ScaleToNewMax", false;
    auto slot_of = [&](const std::string& name) {
        for (size_t i = 0; i < p.attrs.size(); ++i)
            if (p.attrs[i].name == name) return static_cast<int>(i);
        return -1;
    };
    const int base = slot_of(p.root + "_Max_Base"), adder = slot_of(p.root + "_Max_Adder");
    if (base < 0 || adder < 0) return *why = p.root + ": no " + p.root + (base < 0 ? "_Max_Base" : "_Max_Adder") + " attribute", false;
    if (p.max_slot < 0 || base == p.max_slot || adder == p.max_slot || base == adder) return *why = p.root + ": the maximum's slots overlap", false;
    auto cmd = [](uint32_t op, int arg) { return op << 16 | (static_cast<uint32_t>(arg) & 0xFFFF); };
    const std::vector<uint32_t>& f = p.max_formula;
    auto sum_at = [&](size_t i) {
        if (f.size() < i + 3 || (f[i + 2] >> 16) != L.op_add) return false;
        return (f[i] == cmd(L.op_load, base) && f[i + 1] == cmd(L.op_load, adder)) ||
               (f[i] == cmd(L.op_load, adder) && f[i + 1] == cmd(L.op_load, base));
    };
    bool share = false;
    if (f.size() == 3 && sum_at(0)) {
        share = false;
    } else if (f.size() == 7 && p.min_slot >= 0 && f[0] == cmd(L.op_loadref, p.cur_slot) && f[1] == cmd(L.op_load, p.min_slot) &&
               f[2] == cmd(L.op_load, p.max_slot) && sum_at(3) && (f[6] >> 16) == L.op_scale) {
        share = true;
    } else {
        return *why = p.root + "_Max's formula is not " + p.root + "_Max_Base + " + p.root + "_Max_Adder (" + std::to_string(f.size()) +
                      " commands)", false;
    }
    out->base_slot = base, out->adder_slot = adder;
    out->base_id = p.attrs[base].id, out->adder_id = p.attrs[adder].id;
    out->keeps_share = share;
    return true;
}

}  // namespace kc::attr
