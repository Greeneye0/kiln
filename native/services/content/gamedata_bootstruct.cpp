// SPDX-License-Identifier: MIT
// kiln.content gamedata: the structural edits of a boot resource patch (gamedata_bootpatch.cpp), made in the copy of the
// resource kiln.assets serves before the patch's field writes:
//   "removeComponents": ["SpawnTime"]        a template's components it does without (the list keeps its order)
//   "addComponents": ["PickupItemZone", ...]  components of the game's types a template has not got, zeroed; the patch's
//                                             "set" fills their fields in ("PickupItemZone.lastAttempt.value")
//   "copyComponents": {"InventoryCraftingStock": "<template GUID>"}
//                                             a component copied whole from another template (its lists, strings,
//                                             optionals and variants with it): added, or the template's own replaced
//   "clear": ["noBuildZones"]                 a list (any element type) made empty
//   "remove": {"<list path>": {"where": {"configId": 1}}} / {"values": [3]}
//                                             the elements that match taken out (structs and variants by their members'
//                                             values, numbers by value), the others kept in their order (EMBER #22)
//   "replace": {"<list path>": {"values": [1, 2]}}
//                                             a list of scalars that holds exactly these values
//   "append": {"<list path>": {"values": [2.5, 3], "aboveLast": true}}
//                                             numbers (or enum members) added to the end of a list of scalars;
//                                             aboveLast: only values greater than the list's last (a sorted list stays sorted)
// The copy only grows: a moved list and a new component's data go behind the resource's own bytes (16-aligned), every
// offset involved is self-relative, and nothing the game's other data points at moves. The components list of a template
// stays sorted by type name, as the game's are (RegisterTemplateInfo; gamedata_clones.cpp add_components).
#include <algorithm>
#include <cctype>
#include <climits>
#include <cstdio>
#include <cstring>
#include <set>
#include <string>
#include <vector>

#include "gamedata.h"
#include "gamedata_copier.h"

namespace kc::gd {
namespace {

struct Var {
    std::string brief;
    uint32_t hash = 0, size = 0;
    int64_t data = 0;  // offset of the component's data in the copy; -1: a new one
};

size_t align16(size_t n) { return (n + 15) & ~size_t(15); }

// The template's component list (TemplateResource.components, BlobArray of BlobVariant {hash, rel, size}).
bool read_components(const TType* type, const uint8_t* b, size_t len, size_t* field_at, std::vector<Var>* vars, std::string* err) {
    const TField* cf = type ? type->field("components") : nullptr;
    if (!cf) return *err = "only a template (keen::ecs::TemplateResource) has components", false;
    *field_at = cf->offset;
    if (len < size_t{cf->offset} + 8) return *err = "the template's component list is not readable", false;
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, b + cf->offset, 4);
    std::memcpy(&count, b + cf->offset + 4, 4);
    const int64_t list_at = static_cast<int64_t>(cf->offset) + rel;
    if (count && (!rel || list_at < 0 || static_cast<uint64_t>(list_at) + count * 12ull > len || count > 4096))
        return *err = "the template's component list is not readable", false;
    vars->clear();
    for (uint32_t i = 0; i < count; ++i) {
        const size_t at = static_cast<size_t>(list_at) + i * 12ull;
        Var v;
        int32_t r = 0;
        std::memcpy(&v.hash, b + at, 4);
        std::memcpy(&r, b + at + 4, 4);
        std::memcpy(&v.size, b + at + 8, 4);
        const TType* t = type_hash(v.hash);
        v.brief = t ? t->brief : std::string();
        v.data = static_cast<int64_t>(at) + 4 + r;
        vars->push_back(std::move(v));
    }
    return true;
}
bool read_components(const TType* type, const std::vector<uint8_t>& b, size_t* field_at, std::vector<Var>* vars, std::string* err) {
    return read_components(type, b.data(), b.size(), field_at, vars, err);
}

// Writes the list `vars` behind the copy (16-aligned), new components' zeroed data after it, and points the field at it.
void write_components(size_t field_at, std::vector<Var>& vars, std::vector<uint8_t>* b) {
    std::stable_sort(vars.begin(), vars.end(), [](const Var& x, const Var& y) { return x.brief < y.brief; });
    const size_t list_at = align16(b->size());
    size_t data_at = align16(list_at + vars.size() * 12);
    size_t end = data_at;
    for (const Var& v : vars)
        if (v.data < 0) end = align16(end) + v.size;
    b->resize(align16(end), 0);
    for (size_t i = 0; i < vars.size(); ++i) {
        Var& v = vars[i];
        if (v.data < 0) {
            data_at = align16(data_at);
            v.data = static_cast<int64_t>(data_at);
            data_at += v.size;
        }
        const size_t at = list_at + i * 12;
        const int32_t r = static_cast<int32_t>(v.data - static_cast<int64_t>(at + 4));
        std::memcpy(b->data() + at, &v.hash, 4);
        std::memcpy(b->data() + at + 4, &r, 4);
        std::memcpy(b->data() + at + 8, &v.size, 4);
    }
    const int32_t rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(field_at));
    const uint32_t count = static_cast<uint32_t>(vars.size());
    std::memcpy(b->data() + field_at, &rel, 4);
    std::memcpy(b->data() + field_at + 4, &count, 4);
}

// What a template needs to exist at all (gamedata_clones.cpp remove_components): never removed.
bool essential(const std::string& brief, bool actor) {
    static const std::set<std::string> kept = {"CurrentTransform", "LastTransform", "Actor", "ActorInput", "NetworkActor", "Velocity", "Faction",
                                               "AnimationGraphResourceComponent2", "ServerAnimationGraphInput", "NetworkAnimationGraphInput",
                                               "ServerAnimationGraphComponent2", "ServerAnimationGraphSlotComponent"};
    return brief == "CurrentTransform" || (actor && kept.count(brief));
}

double scalar_of(const Field& f, const uint8_t* p) {
    switch (f.bytes) {
        case 1: return f.vt == KILN_CV_BOOL ? (p[0] ? 1 : 0) : f.is_signed ? static_cast<int8_t>(p[0]) : p[0];
        case 2: { uint16_t v; std::memcpy(&v, p, 2); return f.is_signed ? static_cast<int16_t>(v) : v; }
        case 4: {
            if (f.vt == KILN_CV_FLOAT) { float v; std::memcpy(&v, p, 4); return v; }
            uint32_t v; std::memcpy(&v, p, 4); return f.is_signed ? static_cast<int32_t>(v) : v;
        }
        case 8: {
            if (f.vt == KILN_CV_FLOAT) { double v; std::memcpy(&v, p, 8); return v; }
            uint64_t v; std::memcpy(&v, p, 8); return f.is_signed ? static_cast<double>(static_cast<int64_t>(v)) : static_cast<double>(v);
        }
        default: return 0;
    }
}

// The list a "clear", "replace" or "append" path names: one BlobArray inside the copy. *where: its offset in the copy.
bool one_list(Root kind, const TType* root, const std::string& op, const std::string& path, const std::vector<uint8_t>& bytes, size_t* where,
              const TType** list, std::string* err) {
    std::vector<Resolved> rs;
    std::string why;
    const uintptr_t base = reinterpret_cast<uintptr_t>(bytes.data());
    if (!resolve(kind, Node{root, base}, path, &rs, &why) || rs.size() != 1 || !rs[0].node.t)
        return *err = "\"" + op + "\": " + path + ": " + (why.empty() ? "it is not one list of the resource" : why), false;
    *list = rs[0].node.t;
    if ((*list)->kind != K_BLOBARRAY) return *err = "\"" + op + "\": " + path + " is not a list", false;
    if (rs[0].node.addr < base || rs[0].node.addr + 8 > base + bytes.size())
        return *err = "\"" + op + "\": " + path + " lies outside the resource's own bytes", false;
    *where = rs[0].node.addr - base;
    return true;
}

// ---- "$mergeColliders" (villager combat bodies, villagercombat.hpp) ----
// The layout of keen::ecs::ColliderResourceComponent as the game's reflection names it: colliders (one entry per collider
// mode of keen::ecs::ColliderModeSetup), each with its shapes (dataArray: variants deriving from keen::ecs::ColliderData,
// whose flags.isA says what a shape is), its combined flags, physics setup, attachment slot and Jolt objects (each a group of
// shapes by index). Every offset and size is read by name; a type or member that is not there, or not of the kind the
// merge reads, refuses the merge instead of guessing.
struct ColliderLayout {
    const TType* comp = nullptr;
    uint32_t colliders = 0;  // ColliderResourceComponent.colliders (BlobArray<ColliderResourceData>)
    uint32_t entry_size = 0;
    uint32_t data_array = 0, combined = 0, physics = 0, physics_size = 0, slot = 0, slot_size = 0, jolt = 0;
    uint32_t jolt_size = 0, jolt_index = 0;  // JoltObjectSetup and its shapeIndexList (BlobArray<u8>)
    uint32_t shape_flags = 0;                // ColliderData.flags
    uint32_t is_a = 0, check = 0;            // ColliderFlagData.isA / .checkAgainst
    uint32_t mask_size = 0;                  // bytes of one mask (1, 2 or 4)
    Field mask;                              // the mask as a leaf (flag names parse through it)
};

bool member(const TType* t, const char* name, uint32_t* offset, const TType** type, std::string* err) {
    const TField* f = t ? t->field(name) : nullptr;
    const TType* ft = f && f->type() ? f->type()->resolved() : nullptr;
    if (!f || !ft) return *err = (t ? t->name : std::string("a type")) + " has no member " + name + " on this game build", false;
    *offset = f->offset;
    if (type) *type = ft;
    return true;
}

bool collider_layout(ColliderLayout* L, std::string* err) {
    std::string why;
    L->comp = component_type("ColliderResourceComponent", &why);
    if (!L->comp) return *err = why, false;
    const TType *list = nullptr, *entry = nullptr, *shapes = nullptr, *jolt = nullptr, *flags = nullptr, *mask = nullptr, *t = nullptr;
    if (!member(L->comp, "colliders", &L->colliders, &list, err)) return false;
    entry = list->kind == K_BLOBARRAY && list->inner() ? list->inner()->resolved() : nullptr;
    if (!entry || entry->kind != K_STRUCT || !entry->size) return *err = "ColliderResourceComponent.colliders is not a list of structs on this game build", false;
    L->entry_size = entry->size;
    if (!member(entry, "dataArray", &L->data_array, &shapes, err) || !member(entry, "combinedFlags", &L->combined, &flags, err) ||
        !member(entry, "physicsSetup", &L->physics, &t, err))
        return false;
    L->physics_size = t->size;
    if (!member(entry, "attachmentSlot", &L->slot, &t, err)) return false;
    L->slot_size = t->size;
    if (!member(entry, "joltObjects", &L->jolt, &jolt, err)) return false;
    const TType* var = shapes->kind == K_BLOBARRAY && shapes->inner() ? shapes->inner()->resolved() : nullptr;
    if (!var || var->kind != K_BLOBVAR) return *err = "ColliderResourceData.dataArray is not a list of variants on this game build", false;
    const TType* jo = jolt->kind == K_BLOBARRAY && jolt->inner() ? jolt->inner()->resolved() : nullptr;
    if (!jo || jo->kind != K_STRUCT || !jo->size) return *err = "ColliderResourceData.joltObjects is not a list of structs on this game build", false;
    L->jolt_size = jo->size;
    if (!member(jo, "shapeIndexList", &L->jolt_index, &t, err)) return false;
    const TType* ix = t->kind == K_BLOBARRAY && t->inner() ? t->inner()->resolved() : nullptr;
    if (!ix || ix->size != 1) return *err = "JoltObjectSetup.shapeIndexList is not a list of bytes on this game build", false;
    const TType* base = type_named("keen::ecs::ColliderData");
    if (!base || !member(base->resolved(), "flags", &L->shape_flags, nullptr, err)) return *err = "this game build has no keen::ecs::ColliderData.flags", false;
    if (!member(flags, "isA", &L->is_a, &mask, err) || !member(flags, "checkAgainst", &L->check, nullptr, err)) return false;
    if (!leaf_of(mask, &L->mask) || (L->mask.bytes != 1 && L->mask.bytes != 2 && L->mask.bytes != 4))
        return *err = "ColliderFlagData.isA is not a flag set of 1, 2 or 4 bytes on this game build", false;
    L->mask_size = L->mask.bytes;
    if (L->data_array + 8 > L->entry_size || L->jolt + 8 > L->entry_size || L->physics + L->physics_size > L->entry_size ||
        L->slot + L->slot_size > L->entry_size || L->combined + std::max(L->is_a, L->check) + L->mask_size > L->entry_size ||
        L->jolt_index + 8 > L->jolt_size)
        return *err = "ColliderResourceData's members do not fit its size on this game build", false;
    return true;
}

uint32_t mask_at(const uint8_t* p, uint32_t n) {
    uint32_t v = 0;
    std::memcpy(&v, p, n);
    return v;
}
void mask_put(uint8_t* p, uint32_t n, uint32_t v) { std::memcpy(p, &v, n); }

// A list {i32 rel, u32 count} at `at` of `b` (rel from `at`): where its elements are, -1 when empty. false: not readable.
bool list_at(const uint8_t* b, size_t len, size_t at, size_t es, int64_t* data, uint32_t* count) {
    if (at + 8 > len) return false;
    int32_t rel = 0;
    std::memcpy(&rel, b + at, 4);
    std::memcpy(count, b + at + 4, 4);
    if (!rel || !*count) return *data = -1, *count = 0, true;
    *data = static_cast<int64_t>(at) + rel;
    return *data >= 0 && *count <= 65536 && static_cast<uint64_t>(*data) + uint64_t{*count} * es <= len;
}
void list_put(std::vector<uint8_t>* b, size_t at, size_t data, uint32_t count) {
    const int32_t rel = count ? static_cast<int32_t>(static_cast<int64_t>(data) - static_cast<int64_t>(at)) : 0;
    std::memcpy(b->data() + at, &rel, 4);
    std::memcpy(b->data() + at + 4, &count, 4);
}
// n zeroed bytes behind the copy (16-aligned), counted against the budget; *at: where they are.
bool grow(std::vector<uint8_t>* b, size_t n, size_t* budget, size_t* at, std::string* err) {
    const size_t start = align16(b->size()), end = align16(start + n);
    if (end - b->size() > *budget) return *err = "the patched template would be over its size cap", false;
    *budget -= end - b->size();
    *at = start;
    b->resize(end, 0);
    return true;
}

}  // namespace

bool boot_merge_colliders(const TType* type, const MergeSource& src, std::vector<uint8_t>* bytes, size_t* added, std::string* err,
                          size_t max_bytes, size_t* skipped) {
    *added = 0;
    if (skipped) *skipped = 0;
    const std::string label = "\"$mergeColliders\" from " + src.from;
    if (!src.data) return *err = label + ": " + (src.why.empty() ? "MissingResource: this game build has no template " + src.from : src.why), false;
    ColliderLayout L;
    std::string why;
    if (!collider_layout(&L, &why)) return *err = label + ": " + why, false;
    // the flags whose shapes are added, as a mask of the game's collider flags
    uint32_t want = 0;
    {
        uint8_t out[16] = {};
        const uint8_t zero[16] = {};
        bool reset = false;
        gjson names = gjson::array();
        for (const std::string& f : src.flags) names.push_back(f);
        if (!parse_leaf(L.mask, names, zero, out, &reset, &why)) return *err = label + ": " + why, false;
        want = mask_at(out, L.mask_size);
        if (!want) return *err = label + ": no collider flag to merge", false;
    }
    size_t field_at = 0, src_field = 0;
    std::vector<Var> vars, src_vars;
    if (!read_components(type, *bytes, &field_at, &vars, &why)) return *err = label + ": " + why, false;
    if (!read_components(type, src.data, src.len, &src_field, &src_vars, &why)) return *err = label + ": the template " + src.from + ": " + why, false;
    auto find = [](const std::vector<Var>& v) { return std::find_if(v.begin(), v.end(), [](const Var& x) { return x.brief == "ColliderResourceComponent"; }); };
    const auto mine = find(vars);
    const auto theirs = find(src_vars);
    if (mine == vars.end()) return *err = label + ": the template has no ColliderResourceComponent to add shapes to", false;
    if (theirs == src_vars.end()) return *err = label + ": the template " + src.from + " has no ColliderResourceComponent", false;
    if (mine->data < 0 || mine->size < L.comp->size || static_cast<uint64_t>(mine->data) + mine->size > bytes->size() || theirs->data < 0 ||
        theirs->size < L.comp->size || static_cast<uint64_t>(theirs->data) + theirs->size > src.len)
        return *err = label + ": a ColliderResourceComponent is not readable", false;
    const size_t was = bytes->size();
    size_t budget = max_bytes > was ? max_bytes - was : 0;
    struct Undo {
        std::vector<uint8_t>* b;
        size_t n;
        bool keep = false;
        ~Undo() { if (!keep) b->resize(n); }
    } undo{bytes, was};
    int64_t dst_entries = 0, src_entries = 0;
    uint32_t dst_n = 0, src_n = 0;
    const size_t dst_list = static_cast<size_t>(mine->data) + L.colliders, src_list = static_cast<size_t>(theirs->data) + L.colliders;
    if (!list_at(bytes->data(), bytes->size(), dst_list, L.entry_size, &dst_entries, &dst_n) ||
        !list_at(src.data, src.len, src_list, L.entry_size, &src_entries, &src_n))
        return *err = label + ": a collider list is not readable", false;
    // an entry's old header array stays where it is (unused once replaced) and its shapes' data too: the copy only grows
    const uint32_t n = std::min(dst_n, src_n);
    size_t skipped_slots = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const size_t D = static_cast<size_t>(dst_entries) + size_t{i} * L.entry_size;
        const size_t S = static_cast<size_t>(src_entries) + size_t{i} * L.entry_size;
        // the source entry's shapes with a wanted flag
        int64_t s_shapes = 0, d_shapes = 0, s_jolt = 0, d_jolt = 0;
        uint32_t s_count = 0, d_count = 0, s_jcount = 0, d_jcount = 0;
        if (!list_at(src.data, src.len, S + L.data_array, 12, &s_shapes, &s_count) || !list_at(src.data, src.len, S + L.jolt, L.jolt_size, &s_jolt, &s_jcount) ||
            !list_at(bytes->data(), bytes->size(), D + L.data_array, 12, &d_shapes, &d_count) ||
            !list_at(bytes->data(), bytes->size(), D + L.jolt, L.jolt_size, &d_jolt, &d_jcount))
            return *err = label + ": colliders[" + std::to_string(i) + "] is not readable", false;
        struct Shape {
            uint32_t hash = 0, size = 0;
            int64_t data = -1;
            uint32_t is_a = 0, check = 0;
        };
        auto shape_of = [&](const uint8_t* b, size_t len, int64_t headers, uint32_t k, Shape* s) {
            const size_t h = static_cast<size_t>(headers) + size_t{k} * 12;
            int32_t rel = 0;
            std::memcpy(&s->hash, b + h, 4);
            std::memcpy(&rel, b + h + 4, 4);
            std::memcpy(&s->size, b + h + 8, 4);
            s->data = static_cast<int64_t>(h) + 4 + rel;
            const uint64_t need = uint64_t{L.shape_flags} + std::max(L.is_a, L.check) + L.mask_size;
            if (!s->hash || s->data < 0 || s->size < need || static_cast<uint64_t>(s->data) + s->size > len) return false;
            const TType* vt = type_hash(s->hash);
            const TField* f = vt ? vt->resolved()->field("flags") : nullptr;
            if (!vt || !f || f->offset != L.shape_flags) return false;  // not a shape deriving from ColliderData
            s->is_a = mask_at(b + s->data + L.shape_flags + L.is_a, L.mask_size);
            s->check = mask_at(b + s->data + L.shape_flags + L.check, L.mask_size);
            return true;
        };
        std::vector<Shape> mine_shapes(d_count), picked;
        std::vector<int> remap(s_count, -1);  // a source shape's index -> its index in the merged entry
        for (uint32_t k = 0; k < d_count; ++k)
            if (!shape_of(bytes->data(), bytes->size(), d_shapes, k, &mine_shapes[k]))
                return *err = label + ": a shape of colliders[" + std::to_string(i) + "] is not a collider shape", false;
        for (uint32_t k = 0; k < s_count; ++k) {
            Shape s;
            if (!shape_of(src.data, src.len, s_shapes, k, &s))
                return *err = label + ": a shape of " + src.from + "'s colliders[" + std::to_string(i) + "] is not a collider shape", false;
            if (!(s.is_a & want)) continue;
            // already there (this merge made before, or the game's own): the same bytes are not added twice
            int same = -1;
            for (uint32_t m = 0; m < d_count && same < 0; ++m)
                if (mine_shapes[m].hash == s.hash && mine_shapes[m].size == s.size &&
                    std::memcmp(bytes->data() + mine_shapes[m].data, src.data + s.data, s.size) == 0)
                    same = static_cast<int>(m);
            if (same >= 0) {
                remap[k] = same;
                continue;
            }
            remap[k] = static_cast<int>(d_count + picked.size());
            picked.push_back(s);
        }
        if (picked.empty()) continue;
        uint32_t d_slot = 0, s_slot = 0;
        std::memcpy(&d_slot, bytes->data() + D + L.slot, std::min<uint32_t>(L.slot_size, 4));
        std::memcpy(&s_slot, src.data + S + L.slot, std::min<uint32_t>(L.slot_size, 4));
        if (d_count && d_slot != s_slot) {  // shapes on another bone of this mode: not this entry's
            ++skipped_slots;
            continue;
        }
        if (d_count + picked.size() > 255) return *err = label + ": colliders[" + std::to_string(i) + "] would hold more than 255 shapes", false;
        // the merged header array: his shapes (their data where it is), then the copies
        size_t headers = 0;
        if (!grow(bytes, (d_count + picked.size()) * 12, &budget, &headers, &why)) return *err = label + ": " + why, false;
        for (uint32_t k = 0; k < d_count; ++k) {
            const size_t h = headers + size_t{k} * 12;
            const int32_t rel = static_cast<int32_t>(mine_shapes[k].data - static_cast<int64_t>(h + 4));
            std::memcpy(bytes->data() + h, &mine_shapes[k].hash, 4);
            std::memcpy(bytes->data() + h + 4, &rel, 4);
            std::memcpy(bytes->data() + h + 8, &mine_shapes[k].size, 4);
        }
        uint32_t or_is_a = 0, or_check = 0;
        for (size_t k = 0; k < picked.size(); ++k) {
            const Shape& s = picked[k];
            Copier cp{src.data, src.len, bytes, &why, &budget};
            size_t at = 0;
            if (!cp.place(s.data, s.size, &at, "a collider shape") || !cp.fix(type_hash(s.hash), s.data, at, at + s.size, 0))
                return *err = label + ": " + why, false;
            const size_t h = headers + (d_count + k) * 12;
            const int32_t rel = static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(h + 4));
            std::memcpy(bytes->data() + h, &s.hash, 4);
            std::memcpy(bytes->data() + h + 4, &rel, 4);
            std::memcpy(bytes->data() + h + 8, &s.size, 4);
            or_is_a |= s.is_a, or_check |= s.check;
        }
        // the Jolt objects: his (moved, their index lists where they are), then the source's whose shapes are all here
        std::vector<std::pair<int64_t, std::vector<uint8_t>>> take;  // source object, its index list in the merged entry
        for (uint32_t j = 0; j < s_jcount; ++j) {
            const size_t J = static_cast<size_t>(s_jolt) + size_t{j} * L.jolt_size;
            int64_t ix = 0;
            uint32_t ic = 0;
            if (!list_at(src.data, src.len, J + L.jolt_index, 1, &ix, &ic)) return *err = label + ": a Jolt object of " + src.from + " is not readable", false;
            std::vector<uint8_t> mapped;
            bool all = ic > 0, fresh = false;
            for (uint32_t q = 0; q < ic && all; ++q) {
                const uint8_t k = src.data[ix + q];
                if (k >= s_count || remap[k] < 0) all = false;
                else {
                    mapped.push_back(static_cast<uint8_t>(remap[k]));
                    fresh |= remap[k] >= static_cast<int>(d_count);
                }
            }
            if (all && fresh) take.emplace_back(static_cast<int64_t>(J), std::move(mapped));
        }
        size_t objects = 0;
        const uint32_t jtotal = d_jcount + static_cast<uint32_t>(take.size());
        if (jtotal && !grow(bytes, size_t{jtotal} * L.jolt_size, &budget, &objects, &why)) return *err = label + ": " + why, false;
        for (uint32_t j = 0; j < d_jcount; ++j) {
            const size_t from = static_cast<size_t>(d_jolt) + size_t{j} * L.jolt_size, to = objects + size_t{j} * L.jolt_size;
            std::memcpy(bytes->data() + to, bytes->data() + from, L.jolt_size);
            int64_t ix = 0;
            uint32_t ic = 0;
            if (!list_at(bytes->data(), bytes->size(), from + L.jolt_index, 1, &ix, &ic)) return *err = label + ": a Jolt object is not readable", false;
            list_put(bytes, to + L.jolt_index, ic ? static_cast<size_t>(ix) : 0, ic);
        }
        for (size_t j = 0; j < take.size(); ++j) {
            const size_t to = objects + (d_jcount + j) * L.jolt_size;
            std::memcpy(bytes->data() + to, src.data + take[j].first, L.jolt_size);
            size_t list = 0;
            if (!grow(bytes, take[j].second.size(), &budget, &list, &why)) return *err = label + ": " + why, false;
            std::memcpy(bytes->data() + list, take[j].second.data(), take[j].second.size());
            list_put(bytes, to + L.jolt_index, list, static_cast<uint32_t>(take[j].second.size()));
        }
        // the entry: its lists, its combined flags; an entry that had no shape takes the source's physics and bone
        list_put(bytes, D + L.data_array, headers, d_count + static_cast<uint32_t>(picked.size()));
        list_put(bytes, D + L.jolt, jtotal ? objects : 0, jtotal);
        uint8_t* cf = bytes->data() + D + L.combined;
        mask_put(cf + L.is_a, L.mask_size, mask_at(cf + L.is_a, L.mask_size) | or_is_a);
        mask_put(cf + L.check, L.mask_size, mask_at(cf + L.check, L.mask_size) | or_check);
        if (!d_count) {
            std::memcpy(bytes->data() + D + L.physics, src.data + S + L.physics, L.physics_size);
            std::memcpy(bytes->data() + D + L.slot, src.data + S + L.slot, L.slot_size);
        }
        *added += picked.size();
    }
    if (skipped) *skipped = skipped_slots;
    undo.keep = true;
    return true;
}

bool boot_remove_components(const TType* type, const std::vector<std::string>& names, std::vector<uint8_t>* bytes, size_t* removed,
                            std::string* err) {
    *removed = 0;
    if (names.empty()) return true;
    size_t field_at = 0;
    std::vector<Var> vars;
    if (!read_components(type, *bytes, &field_at, &vars, err)) return false;
    const bool actor = std::any_of(vars.begin(), vars.end(), [](const Var& v) { return v.brief == "Actor"; });
    for (const std::string& n : names)
        if (essential(n, actor)) return *err = "\"removeComponents\": " + n + " is what " + (actor ? "an actor" : "any entity") + " needs to live", false;
    const size_t before = vars.size();
    vars.erase(std::remove_if(vars.begin(), vars.end(), [&](const Var& v) { return std::find(names.begin(), names.end(), v.brief) != names.end(); }),
               vars.end());
    *removed = before - vars.size();
    if (!*removed) return true;  // the template has none of them: nothing to change
    // the list keeps its place: entries close up, their data stays where it is (unused)
    int32_t rel = 0;
    std::memcpy(&rel, bytes->data() + field_at, 4);
    const size_t list_at = static_cast<size_t>(static_cast<int64_t>(field_at) + rel);
    for (size_t i = 0; i < vars.size(); ++i) {
        const size_t at = list_at + i * 12;
        const int32_t r = static_cast<int32_t>(vars[i].data - static_cast<int64_t>(at + 4));
        std::memcpy(bytes->data() + at, &vars[i].hash, 4);
        std::memcpy(bytes->data() + at + 4, &r, 4);
        std::memcpy(bytes->data() + at + 8, &vars[i].size, 4);
    }
    const uint32_t left = static_cast<uint32_t>(vars.size());
    std::memcpy(bytes->data() + field_at + 4, &left, 4);
    return true;
}

bool boot_add_components(const TType* type, const std::vector<std::string>& names, std::vector<uint8_t>* bytes, size_t* added,
                         std::string* err) {
    *added = 0;
    if (names.empty()) return true;
    size_t field_at = 0;
    std::vector<Var> vars;
    if (!read_components(type, *bytes, &field_at, &vars, err)) return false;
    for (const std::string& brief : names) {
        if (std::any_of(vars.begin(), vars.end(), [&](const Var& v) { return v.brief == brief; })) continue;  // it has one: kept as it is
        std::string why;
        const TType* t = component_type(brief, &why);
        if (!t) return *err = "\"addComponents\": " + why, false;
        if (!t->size || t->size > 65536) return *err = "\"addComponents\": \"" + brief + "\" has an unusable size", false;
        vars.push_back({brief, t->hash, t->size, -1});
        ++*added;
    }
    if (*added) write_components(field_at, vars, bytes);
    return true;
}

bool boot_append(Root kind, const TType* root, const std::string& path, const std::vector<gjson>& values, bool above_last,
                 std::vector<uint8_t>* bytes, size_t* appended, std::string* err, size_t* first) {
    *appended = 0;
    std::vector<Resolved> rs;
    std::string why;
    const uintptr_t base = reinterpret_cast<uintptr_t>(bytes->data());
    if (!resolve(kind, Node{root, base}, path, &rs, &why) || rs.size() != 1 || !rs[0].node.t)
        return *err = "\"append\": " + path + ": " + (why.empty() ? "it is not one list of the resource" : why), false;
    const TType* list = rs[0].node.t;
    const TType* el = list->kind == K_BLOBARRAY && list->inner() ? list->inner()->resolved() : nullptr;
    Field f;
    if (!el || !leaf_of(el, &f) || f.ref || f.vt == KILN_CV_GUID || !f.bytes || f.bytes > 8)
        return *err = "\"append\": " + path + " is not a list of numbers, bools or enum members", false;
    if (rs[0].node.addr < base || rs[0].node.addr + 8 > base + bytes->size())
        return *err = "\"append\": " + path + " lies outside the resource's own bytes", false;
    const size_t where = rs[0].node.addr - base;
    const size_t el_size = el->size ? el->size : f.bytes;
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, bytes->data() + where, 4);
    std::memcpy(&count, bytes->data() + where + 4, 4);
    const int64_t old_at = static_cast<int64_t>(where) + rel;
    if (count && (!rel || old_at < 0 || static_cast<uint64_t>(old_at) + count * el_size > bytes->size()))
        return *err = "\"append\": " + path + ": the list is not readable", false;
    if (first) *first = rel ? count : 0;
    // the new elements' bytes, in order
    std::vector<std::vector<uint8_t>> add;
    bool have_last = count > 0;
    double last = have_last ? scalar_of(f, bytes->data() + old_at + (count - 1) * el_size) : 0;
    const std::vector<uint8_t> zero(16, 0);
    for (const gjson& v : values) {
        uint8_t out[16] = {};
        bool reset = false;
        if (v.is_object()) return *err = "\"append\": " + path + ": a value is a number, a bool or an enum member's name", false;
        if (!parse_leaf(f, v, zero.data(), out, &reset, &why)) return *err = "\"append\": " + path + ": " + why, false;
        const double x = scalar_of(f, out);
        if (above_last && have_last && !(x > last)) continue;
        add.emplace_back(out, out + f.bytes);
        last = x;
        have_last = true;
    }
    if (add.empty()) return true;
    if (count + add.size() > 1000000) return *err = "\"append\": " + path + ": the list would be too long", false;
    const size_t list_at = align16(bytes->size());
    bytes->resize(align16(list_at + (count + add.size()) * el_size), 0);
    if (count) std::memmove(bytes->data() + list_at, bytes->data() + old_at, count * el_size);
    for (size_t i = 0; i < add.size(); ++i) std::memcpy(bytes->data() + list_at + (count + i) * el_size, add[i].data(), add[i].size());
    const int32_t new_rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where));
    const uint32_t new_count = count + static_cast<uint32_t>(add.size());
    std::memcpy(bytes->data() + where, &new_rel, 4);
    std::memcpy(bytes->data() + where + 4, &new_count, 4);
    *appended = add.size();
    return true;
}

bool boot_clear(Root kind, const TType* root, const std::string& path, std::vector<uint8_t>* bytes, size_t* cleared, std::string* err) {
    *cleared = 0;
    size_t where = 0;
    const TType* list = nullptr;
    if (!one_list(kind, root, "clear", path, *bytes, &where, &list, err)) return false;
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, bytes->data() + where, 4);
    std::memcpy(&count, bytes->data() + where + 4, 4);
    if (!rel || !count) return true;  // empty already
    const int32_t zero = 0;
    std::memcpy(bytes->data() + where, &zero, 4);
    std::memcpy(bytes->data() + where + 4, &zero, 4);
    *cleared = count;
    return true;
}

bool boot_replace(Root kind, const TType* root, const std::string& path, const std::vector<gjson>& values, std::vector<uint8_t>* bytes,
                  size_t* written, std::string* err) {
    *written = 0;
    size_t where = 0;
    const TType* list = nullptr;
    if (!one_list(kind, root, "replace", path, *bytes, &where, &list, err)) return false;
    const TType* el = list->inner() ? list->inner()->resolved() : nullptr;
    Field f;
    if (!el || !leaf_of(el, &f) || f.ref || f.vt == KILN_CV_GUID || !f.bytes || f.bytes > 8)
        return *err = "\"replace\": " + path + " is not a list of numbers, bools or enum members", false;
    if (values.empty() || values.size() > 1000000) return *err = "\"replace\": " + path + ": no values, or too many", false;
    const size_t el_size = el->size ? el->size : f.bytes;
    std::vector<std::vector<uint8_t>> out;
    const std::vector<uint8_t> zero(16, 0);
    std::string why;
    for (const gjson& v : values) {
        uint8_t b[16] = {};
        bool reset = false;
        if (v.is_object()) return *err = "\"replace\": " + path + ": a value is a number, a bool or an enum member's name", false;
        if (!parse_leaf(f, v, zero.data(), b, &reset, &why)) return *err = "\"replace\": " + path + ": " + why, false;
        out.emplace_back(b, b + f.bytes);
    }
    const size_t list_at = align16(bytes->size());
    bytes->resize(align16(list_at + out.size() * el_size), 0);
    for (size_t i = 0; i < out.size(); ++i) std::memcpy(bytes->data() + list_at + i * el_size, out[i].data(), out[i].size());
    const int32_t rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where));
    const uint32_t count = static_cast<uint32_t>(out.size());
    std::memcpy(bytes->data() + where, &rel, 4);
    std::memcpy(bytes->data() + where + 4, &count, 4);
    *written = out.size();
    return true;
}

namespace {
// The self-relative offsets inside a value's own bytes at `at` (a list's, a string's, an optional's, a variant's), after the value
// moved by `delta` bytes: each made to point where it pointed before. What they point at does not move, so nothing below them is
// walked. A kind it does not know is refused, never guessed (as Copier::fix).
bool relocate(const TType* t, std::vector<uint8_t>* b, size_t at, int64_t delta, int depth, std::string* err) {
    const TType* r = t ? t->resolved() : nullptr;
    if (!r) return *err = "a member of a type the game's reflection does not name", false;
    if (depth > 32) return *err = r->name + " is nested too deep to move", false;
    if (at > b->size() || b->size() - at < r->size) return *err = r->name + " lies outside the resource's bytes", false;
    auto shift = [&](size_t slot) {
        int32_t rel = 0;
        std::memcpy(&rel, b->data() + slot, 4);
        if (!rel) return true;  // empty: nothing to point at
        const int64_t moved = static_cast<int64_t>(rel) - delta;
        if (moved < INT32_MIN || moved > INT32_MAX) return *err = r->name + ": its data is too far away to point at from the new place", false;
        const int32_t v = static_cast<int32_t>(moved);
        std::memcpy(b->data() + slot, &v, 4);
        return true;
    };
    const uint32_t k = r->kind;
    if ((k >= K_BOOL && k <= K_BM64) || k == K_REF || k == K_GUID) return true;  // plain bytes
    switch (k) {
        case K_STRUCT:
            for (const TField& f : r->fields)
                if (!relocate(f.type(), b, at + f.offset, delta, depth + 1, err)) return false;
            return true;
        case K_ARRAY: {
            const TType* el = r->inner() ? r->inner()->resolved() : nullptr;
            const uint32_t es = el && el->size ? el->size : (r->count ? r->size / r->count : 0);
            if (r->count && !es) return *err = r->name + ": the size of its elements is not known", false;
            for (uint32_t i = 0; i < r->count; ++i)
                if (!relocate(el, b, at + size_t{i} * es, delta, depth + 1, err)) return false;
            return true;
        }
        case K_BLOBARRAY:
        case K_BLOBSTRING:
        case K_BLOBOPT: return shift(at);
        case K_BLOBVAR: return shift(at + 4);
        default: {
            char kind[16];
            std::snprintf(kind, sizeof kind, "0x%02x", k);
            return *err = r->name + " is of a kind (" + kind + ") a list's element cannot be moved with", false;
        }
    }
}

// The member `name` ("a.b": through structs; a variant on the way is followed to the value it holds) of the value of type t at
// `at` in b: its type and place. false: it has none (*why says so).
bool member_place(const TType* t, const std::vector<uint8_t>& b, size_t at, const std::string& name, const TType** out, size_t* place, std::string* why) {
    const TType* cur = t ? t->resolved() : nullptr;
    size_t pos = 0;
    while (true) {
        if (cur && cur->kind == K_BLOBVAR) {  // the value the variant holds
            uint32_t hash = 0;
            int32_t rel = 0;
            if (at + 12 > b.size()) return *why = "a variant lies outside the resource's bytes", false;
            std::memcpy(&hash, b.data() + at, 4);
            std::memcpy(&rel, b.data() + at + 4, 4);
            const TType* vt = hash ? type_hash(hash) : nullptr;
            const int64_t data = static_cast<int64_t>(at) + 4 + rel;
            if (!vt || !rel || data < 0 || static_cast<uint64_t>(data) >= b.size()) return *why = "the variant holds no value Kiln can read", false;
            cur = vt->resolved(), at = static_cast<size_t>(data);
        }
        if (pos >= name.size()) break;
        const size_t dot = name.find('.', pos);
        const std::string part = name.substr(pos, dot == std::string::npos ? std::string::npos : dot - pos);
        const TField* f = cur && cur->kind == K_STRUCT ? cur->field(part) : nullptr;
        if (!f || !f->type()) return *why = (cur ? cur->name : std::string("the element")) + " has no member " + part, false;
        cur = f->type()->resolved(), at += f->offset;
        if (dot == std::string::npos) break;
        pos = dot + 1;
    }
    if (!cur || at > b.size() || b.size() - at < cur->size) return *why = name + " lies outside the resource's bytes", false;
    *out = cur, *place = at;
    return true;
}

// A variant's type by its last name, without case ("$type" in a where: "SimpleConfig", "keen::impact::SimpleConfig")
bool variant_is(const std::vector<uint8_t>& b, size_t at, const std::string& want) {
    if (at + 4 > b.size()) return false;
    uint32_t hash = 0;
    std::memcpy(&hash, b.data() + at, 4);
    const TType* vt = hash ? type_hash(hash) : nullptr;
    if (!vt) return false;
    auto last = [](std::string n) {
        if (const size_t ns = n.rfind("::"); ns != std::string::npos) n = n.substr(ns + 2);
        for (char& c : n) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
        return n;
    };
    return last(vt->name) == last(want);
}
}  // namespace

bool boot_remove(Root kind, const TType* root, const std::string& path, const gjson& where, const std::vector<gjson>& values,
                 std::vector<uint8_t>* bytes, size_t* removed, std::string* err) {
    *removed = 0;
    size_t where_at = 0;
    const TType* list = nullptr;
    if (!one_list(kind, root, "remove", path, *bytes, &where_at, &list, err)) return false;
    const TType* el = list->inner() ? list->inner()->resolved() : nullptr;
    if (!el || !el->size) return *err = "\"remove\": " + path + ": the size of its elements is not known", false;
    const bool by_members = el->kind == K_STRUCT || el->kind == K_BLOBVAR;
    const bool has_where = where.is_object() && !where.empty(), has_values = !values.empty();
    if (by_members && (!has_where || has_values))
        return *err = "\"remove\": " + path + " is a list of structs: name the elements by their members (\"where\": {\"<member>\": <value>})", false;
    Field leaf;
    if (!by_members && (!leaf_of(el, &leaf) || leaf.ref || leaf.vt == KILN_CV_GUID || !leaf.bytes || leaf.bytes > 8))
        return *err = "\"remove\": " + path + " is not a list of structs, numbers, bools or enum members", false;
    if (!by_members && (has_where || !has_values))
        return *err = "\"remove\": " + path + " is a list of numbers, bools or enum members: name the elements by value (\"values\": [...])", false;
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, bytes->data() + where_at, 4);
    std::memcpy(&count, bytes->data() + where_at + 4, 4);
    if (!rel || !count) return true;  // an empty list: nothing to take out
    const size_t es = el->size;
    const int64_t old_at = static_cast<int64_t>(where_at) + rel;
    if (old_at < 0 || static_cast<uint64_t>(old_at) + uint64_t{count} * es > bytes->size())
        return *err = "\"remove\": " + path + ": the list lies outside the resource's bytes", false;
    // the values to compare, parsed once for a list of scalars
    std::vector<std::vector<uint8_t>> wanted;
    const std::vector<uint8_t> zero(16, 0);
    std::string why;
    for (const gjson& v : values) {
        uint8_t out[16] = {};
        bool reset = false;
        if (v.is_object() || v.is_array() || !parse_leaf(leaf, v, zero.data(), out, &reset, &why))
            return *err = "\"remove\": " + path + ": " + (why.empty() ? "a value is a number, a bool or an enum member's name" : why), false;
        wanted.emplace_back(out, out + leaf.bytes);
    }
    std::vector<uint32_t> kept;
    for (uint32_t i = 0; i < count; ++i) {
        const size_t at = static_cast<size_t>(old_at) + size_t{i} * es;
        bool match = true;
        if (!by_members) {
            match = std::any_of(wanted.begin(), wanted.end(), [&](const std::vector<uint8_t>& w) { return std::memcmp(bytes->data() + at, w.data(), w.size()) == 0; });
        } else {
            for (auto it = where.begin(); match && it != where.end(); ++it) {
                const std::string& name = it.key();
                if (name == "$type") {
                    if (el->kind != K_BLOBVAR || !it.value().is_string())
                        return *err = "\"remove\": " + path + ": \"$type\" names the type a variant holds (a list of variants only)", false;
                    match = variant_is(*bytes, at, it.value().get<std::string>());
                    continue;
                }
                if (name.empty() || name.find_first_of("[]*") != std::string::npos || name.front() == '.' || name.back() == '.')
                    return *err = "\"remove\": " + path + ": a where member is a name, or names joined by dots, not \"" + name + "\"", false;
                const TType* mt = nullptr;
                size_t place = 0;
                if (!member_place(el, *bytes, at, name, &mt, &place, &why)) {
                    // a variant holds one of several types: one without the member is no match; a struct's members are its type's
                    if (el->kind == K_BLOBVAR) { match = false; continue; }
                    return *err = "\"remove\": " + path + ": " + why, false;
                }
                Field f;
                if (!leaf_of(mt, &f) || !f.bytes || f.bytes > 16)
                    return *err = "\"remove\": " + path + ": " + name + " is not a number, a bool, an enum member or a reference", false;
                uint8_t out[16] = {};
                bool reset = false;
                if (it.value().is_object() || it.value().is_array() || !parse_leaf(f, it.value(), zero.data(), out, &reset, &why))
                    return *err = "\"remove\": " + path + ": " + name + ": " + (why.empty() ? "a value is a plain value" : why), false;
                match = std::memcmp(bytes->data() + place, out, f.bytes) == 0;
            }
        }
        if (!match) kept.push_back(i);
    }
    if (kept.size() == count) return true;  // nothing matched
    const std::vector<uint8_t> before = *bytes;  // a refused move leaves the bytes as they were
    if (kept.empty()) {
        const int32_t zero32 = 0;
        std::memcpy(bytes->data() + where_at, &zero32, 4);
        std::memcpy(bytes->data() + where_at + 4, &zero32, 4);
        *removed = count;
        return true;
    }
    const size_t list_at = align16(bytes->size());
    bytes->resize(align16(list_at + kept.size() * es), 0);
    for (size_t j = 0; j < kept.size(); ++j) {
        const size_t from = static_cast<size_t>(old_at) + size_t{kept[j]} * es, to = list_at + j * es;
        std::memcpy(bytes->data() + to, bytes->data() + from, es);
        if (!relocate(el, bytes, to, static_cast<int64_t>(to) - static_cast<int64_t>(from), 0, &why)) {
            *bytes = before;
            return *err = "\"remove\": " + path + ": " + why, false;
        }
    }
    const int32_t new_rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where_at));
    const uint32_t new_count = static_cast<uint32_t>(kept.size());
    std::memcpy(bytes->data() + where_at, &new_rel, 4);
    std::memcpy(bytes->data() + where_at + 4, &new_count, 4);
    *removed = count - kept.size();
    return true;
}

bool boot_copy_components(const TType* type, const std::vector<CopySource>& copies, std::vector<uint8_t>* bytes, size_t* copied,
                          std::string* err, size_t max_bytes) {
    *copied = 0;
    if (copies.empty()) return true;
    size_t field_at = 0;
    std::vector<Var> vars;
    if (!read_components(type, *bytes, &field_at, &vars, err)) return false;
    const bool actor = std::any_of(vars.begin(), vars.end(), [](const Var& v) { return v.brief == "Actor"; });
    const size_t was = bytes->size();
    size_t budget = max_bytes > was ? max_bytes - was : 0;  // one budget for every component of the call
    struct Undo {  // a refused copy leaves the bytes as they were
        std::vector<uint8_t>* b;
        size_t n;
        bool keep = false;
        ~Undo() { if (!keep) b->resize(n); }
    } undo{bytes, was};
    for (const CopySource& c : copies) {
        const std::string label = "\"copyComponents\": " + c.brief;
        if (essential(c.brief, actor)) return *err = label + " is what " + (actor ? "an actor" : "any entity") + " needs to live: it is not copied over", false;
        std::string why;
        const TType* t = component_type(c.brief, &why);
        if (!t) return *err = "\"copyComponents\": " + why, false;
        if (!c.data) return *err = label + ": " + (c.why.empty() ? "MissingResource: this game build has no template " + c.from : c.why), false;
        size_t src_field = 0;
        std::vector<Var> src_vars;
        if (!read_components(type, c.data, c.len, &src_field, &src_vars, &why)) return *err = label + ": the template " + c.from + ": " + why, false;
        const auto s = std::find_if(src_vars.begin(), src_vars.end(), [&](const Var& v) { return v.brief == c.brief; });
        if (s == src_vars.end()) return *err = label + ": the template " + c.from + " has no " + c.brief, false;
        if (s->data < 0 || s->size < t->size || s->size > 65536 || static_cast<uint64_t>(s->data) + s->size > c.len)
            return *err = label + ": the " + c.brief + " of " + c.from + " is not readable", false;
        Copier cp{c.data, c.len, bytes, &why, &budget};
        size_t at = 0;
        if (!cp.place(s->data, s->size, &at, c.brief) || !cp.fix(t, s->data, at, at + s->size, 0)) return *err = label + " from " + c.from + ": " + why, false;
        const auto mine = std::find_if(vars.begin(), vars.end(), [&](const Var& v) { return v.brief == c.brief; });
        if (mine != vars.end()) {  // it has one: replaced by the copy (its old data stays where it is, unused)
            mine->hash = s->hash, mine->size = s->size, mine->data = static_cast<int64_t>(at);
        } else {
            vars.push_back({c.brief, s->hash, s->size, static_cast<int64_t>(at)});
        }
        ++*copied;
    }
    write_components(field_at, vars, bytes);
    undo.keep = true;
    return true;
}

}  // namespace kc::gd
