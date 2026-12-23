// SPDX-License-Identifier: MIT
// gate: exempt offline cook (bytes of a GpcResource handed in: a file, a fixture, or kiln.assets' resident copy that boot.cpp reads)
// The particle modules' descriptor bindings per game build (vfxcook.h, "the modules' descriptor bindings"; docs/kiln/services/vfx-cook.md,
// "Binding layouts"). What each layout is comes from bindings.json, measured from each build's own vfx/vfx.gpc; nothing here names a
// build. The record layout of the gpc is the one the reflection fingerprint checks (keen::GpcResource, GpcDescriptorSetLayoutResource,
// GpcDescriptorSetBindingResource in expected_layouts()).
#include <algorithm>
#include <cctype>
#include <cstdio>
#include <cstring>

#include "vfxcook.h"

#if defined(__clang__)
#pragma clang diagnostic ignored "-Wc23-extensions"
#endif

namespace kvb {
namespace {

const unsigned char kData[] = {
#embed "bindings.json"
};

template <class T>
T rd(const uint8_t* p) {
    T v;
    std::memcpy(&v, p, sizeof v);
    return v;
}

std::string hex8(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "%08x", v);
    return b;
}

bool parse_hex8(const ojson& v, uint32_t* out) {
    if (!v.is_string()) return false;
    const std::string s = v.get<std::string>();
    if (s.size() != 8 || !std::all_of(s.begin(), s.end(), [](char c) { return std::isxdigit(static_cast<unsigned char>(c)) != 0; })) return false;
    *out = static_cast<uint32_t>(std::stoul(s, nullptr, 16));
    return true;
}

std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

// SPIR-V
constexpr uint32_t kMagic = 0x07230203, kOpDecorate = 71, kOpDecorationGroup = 73, kOpGroupDecorate = 74;
constexpr uint32_t kDecorationBinding = 33, kDecorationDescriptorSet = 34;

// Calls fn(word index of the instruction, opcode, word count) for each instruction. false: not whole SPIR-V.
template <class F>
bool each_instruction(const uint8_t* p, size_t size, F&& fn) {
    if (!p || size < 20 || size % 4 || rd<uint32_t>(p) != kMagic) return false;
    const size_t n = size / 4;
    for (size_t i = 5; i < n;) {
        const uint32_t w = rd<uint32_t>(p + i * 4), wc = w >> 16;
        if (wc == 0 || i + wc > n) return false;
        fn(i, w & 0xffff, wc);
        i += wc;
    }
    return true;
}

std::string known_list(const BindingLayouts& all) {
    std::string s;
    for (const BindingLayout& l : all.layouts) s += (s.empty() ? "" : ", ") + hex8(l.hash);
    return s.empty() ? "none" : s;
}

}  // namespace

// ---- the game's list ---------------------------------------------------------------------------------------------------------------

bool read_gpc_bindings(const uint8_t* gpc, size_t len, const std::string& layout, std::vector<GpcBinding>* out) {
    // GpcResource: descriptorSetLayouts BlobArray at +0x28. GpcDescriptorSetLayoutResource (28 B): debugName at +0, bindings at +0x0c.
    // GpcDescriptorSetBindingResource (24 B): debugName at +0, type u8 at +8, arraySizeOrBufferStride u32 at +0x10.
    // A BlobArray (and a string) is {i32 offset from the field itself, u32 count}.
    out->clear();
    if (!gpc) return false;
    auto arr = [&](size_t field, size_t stride, size_t* at, uint32_t* n) {
        if (field + 8 > len) return false;
        const int32_t rel = rd<int32_t>(gpc + field);
        *n = rd<uint32_t>(gpc + field + 4);
        if (*n == 0) {
            *at = 0;
            return true;
        }
        const int64_t a = static_cast<int64_t>(field) + rel;
        if (a < 0 || static_cast<uint64_t>(a) + uint64_t{*n} * stride > len) return false;
        *at = static_cast<size_t>(a);
        return true;
    };
    size_t layouts = 0;
    uint32_t nl = 0;
    if (!arr(0x28, 28, &layouts, &nl)) return false;
    for (uint32_t i = 0; i < nl; ++i) {
        const size_t l = layouts + size_t{i} * 28;
        size_t name = 0;
        uint32_t name_len = 0;
        if (!arr(l, 1, &name, &name_len)) return false;
        if (name_len != layout.size() || std::memcmp(gpc + name, layout.data(), name_len) != 0) continue;
        size_t b = 0;
        uint32_t nb = 0;
        if (!arr(l + 0x0c, 24, &b, &nb)) return false;
        std::vector<GpcBinding> list;
        list.reserve(nb);
        for (uint32_t k = 0; k < nb; ++k) {
            const size_t e = b + size_t{k} * 24;
            size_t en = 0;
            uint32_t el = 0;
            if (!arr(e, 1, &en, &el)) return false;
            list.push_back(GpcBinding{std::string(reinterpret_cast<const char*>(gpc + en), el), gpc[e + 8], rd<uint32_t>(gpc + e + 0x10)});
        }
        *out = std::move(list);
        return true;
    }
    return false;
}

bool read_gpc_bindings(const uint8_t* gpc, size_t len, std::vector<GpcBinding>* out) {
    return read_gpc_bindings(gpc, len, "VfxUpdateDescriptorSetLayout", out);
}

uint32_t binding_hash(const std::vector<GpcBinding>& list) {
    uint32_t h = 0x811c9dc5u;
    auto mix = [&](const void* p, size_t n) {
        const uint8_t* c = static_cast<const uint8_t*>(p);
        for (size_t k = 0; k < n; ++k) h = (h ^ c[k]) * 0x01000193u;
    };
    for (const GpcBinding& b : list) {
        mix(b.name.data(), b.name.size());
        mix("\0", 1);
        mix(&b.type, 1);
        uint8_t s[4];
        std::memcpy(s, &b.stride, 4);  // little-endian, as the resource stores it
        mix(s, 4);
    }
    return h;
}

bool binding_hash_of_gpc(const uint8_t* gpc, size_t len, uint32_t* out, uint32_t* count) {
    std::vector<GpcBinding> list;
    if (!read_gpc_bindings(gpc, len, &list)) return false;
    *out = binding_hash(list);
    *count = static_cast<uint32_t>(list.size());
    return true;
}

// ---- bindings.json -----------------------------------------------------------------------------------------------------------------

const BindingLayout* BindingLayouts::find(uint32_t hash) const {
    for (const BindingLayout& l : layouts)
        if (l.hash == hash) return &l;
    return nullptr;
}

const BindingLayout* BindingLayouts::for_build(const std::string& exe_sha256, bool* listed) const {
    if (listed) *listed = false;
    if (const auto it = builds.find(lower(exe_sha256)); it != builds.end())
        if (const BindingLayout* l = find(it->second)) {
            if (listed) *listed = true;
            return l;
        }
    return layouts.empty() ? nullptr : &layouts.back();
}

bool parse_binding_layouts(const std::string& text, BindingLayouts* out, std::string* why) {
    *out = BindingLayouts{};
    BindingLayouts r;
    auto fail = [&](const std::string& w) {
        *why = w;
        return false;
    };
    ojson doc;
    try {
        doc = ojson::parse(text);
    } catch (const std::exception& e) {
        return fail(std::string("not JSON: ") + e.what());
    }
    if (!doc.is_object() || !doc.contains("format") || doc["format"] != 1) return fail("format is not 1");
    if (!doc.contains("madeFor") || !parse_hex8(doc["madeFor"], &r.made_for)) return fail("madeFor is not a hash of 8 hex digits");
    if (!doc.contains("layouts") || !doc["layouts"].is_array() || doc["layouts"].empty()) return fail("no layouts");
    for (const ojson& l : doc["layouts"]) {
        BindingLayout L;
        if (!l.is_object() || !l.contains("hash") || !parse_hex8(l["hash"], &L.hash)) return fail("a layout without a hash of 8 hex digits");
        const std::string h = hex8(L.hash);
        if (r.find(L.hash)) return fail("layout " + h + " is listed twice");
        if (!l.contains("count") || !l["count"].is_number_unsigned() || l["count"].get<uint64_t>() == 0 || l["count"].get<uint64_t>() > 4096)
            return fail("layout " + h + ": count is not 1..4096");
        L.count = static_cast<uint32_t>(l["count"].get<uint64_t>());
        if (l.contains("seen") && l["seen"].is_string()) L.seen = l["seen"].get<std::string>();
        if (!l.contains("sets") || !l["sets"].is_array() || l["sets"].empty()) return fail("layout " + h + ": no sets");
        for (const ojson& set : l["sets"]) {
            if (!set.is_object() || !set.contains("set") || !set["set"].is_number_unsigned() || set["set"].get<uint64_t>() > UINT32_MAX)
                return fail("layout " + h + ": a set without its number");
            const uint32_t number = static_cast<uint32_t>(set["set"].get<uint64_t>());
            const std::string where = "layout " + h + " set " + std::to_string(number);
            if (L.sets.count(number)) return fail(where + " is listed twice");
            if (!set.contains("layout") || !set["layout"].is_string() || set["layout"].get<std::string>().empty())
                return fail(where + ": no descriptor-set layout name");
            BindingSet S;
            S.layout = set["layout"].get<std::string>();
            if (number == 1 && S.layout != "VfxUpdateDescriptorSetLayout") return fail(where + ": not the list the hash keys");
            if (!set.contains("bindings") || !set["bindings"].is_array() || set["bindings"].empty()) return fail(where + ": no bindings");
            std::set<uint32_t> taken;
            for (const ojson& slot : set["bindings"]) {
                if (!slot.is_object() || !slot.contains("name") || !slot["name"].is_string() || slot["name"].get<std::string>().empty() ||
                    !slot.contains("binding") || !slot["binding"].is_number_unsigned() || slot["binding"].get<uint64_t>() > UINT32_MAX ||
                    !slot.contains("type") || !slot["type"].is_number_unsigned() || slot["type"].get<uint64_t>() > 255 ||
                    !slot.contains("stride") || !slot["stride"].is_number_unsigned() || slot["stride"].get<uint64_t>() > UINT32_MAX)
                    return fail(where + ": each binding needs a number, name, type (0..255) and stride");
                BindingSlot s{slot["name"].get<std::string>(), static_cast<uint8_t>(slot["type"].get<uint64_t>()),
                              static_cast<uint32_t>(slot["stride"].get<uint64_t>()), static_cast<uint32_t>(slot["binding"].get<uint64_t>())};
                if (number == 1 && s.binding >= L.count) return fail(where + " binding " + std::to_string(s.binding) + " is above its count");
                if (!taken.insert(s.binding).second) return fail(where + " binding " + std::to_string(s.binding) + " is listed twice");
                if (!S.slots.emplace(s.name, s).second) return fail(where + ": " + s.name + " is listed twice");
            }
            L.sets.emplace(number, std::move(S));
        }
        if (!L.sets.count(1)) return fail("layout " + h + ": no set 1");
        r.layouts.push_back(std::move(L));
    }
    const BindingLayout* made = r.find(r.made_for);
    if (!made) return fail("madeFor " + hex8(r.made_for) + " is no listed layout");
    std::set<std::pair<uint32_t, uint32_t>> used, declared;
    const ModuleInfo& hooked = linkable_sprite();
    for (const ModuleInfo* m : {&starter_module(Module::Emitter), &starter_module(Module::Sprite), &starter_module(Module::Light), &starter_module(Module::Model),
                                &starter_module(Module::Decal), &starter_module(Module::DecalGrass), &hooked})
        for (const auto& sb : module_bindings(m->data, m->size)) used.insert(sb);
    for (const auto& [number, set] : made->sets)
        for (const auto& [name, slot] : set.slots) declared.emplace(number, slot.binding);
    if (declared != used) return fail("madeFor's per-set contract does not cover exactly the committed modules' bindings");
    for (const BindingLayout& L : r.layouts) {
        if (L.sets.size() != made->sets.size()) return fail("layout " + hex8(L.hash) + ": used sets differ from madeFor");
        for (const auto& [number, set] : made->sets) {
            const auto it = L.sets.find(number);
            const std::string where = "layout " + hex8(L.hash) + " set " + std::to_string(number);
            if (it == L.sets.end() || it->second.slots.size() != set.slots.size()) return fail(where + ": used bindings differ from madeFor");
            for (const auto& [name, slot] : set.slots)
                if (!it->second.slots.count(name)) return fail(where + ": no " + name);
        }
    }
    if (doc.contains("builds")) {
        if (!doc["builds"].is_array()) return fail("builds is not a list");
        for (const ojson& b : doc["builds"]) {
            uint32_t h = 0;
            if (!b.is_object() || !b.contains("exe") || !b["exe"].is_string()) return fail("a build without its exe's sha256");
            const std::string exe = lower(b["exe"].get<std::string>());
            if (exe.size() != 64 || !std::all_of(exe.begin(), exe.end(), [](char c) { return std::isxdigit(static_cast<unsigned char>(c)) != 0; }))
                return fail("build " + exe + ": exe is not a sha256");
            if (!b.contains("layout") || !parse_hex8(b["layout"], &h) || !r.find(h)) return fail("build " + exe + ": its layout is not listed");
            if (!r.builds.emplace(exe, h).second) return fail("build " + exe + " is listed twice");
        }
    }
    *out = std::move(r);
    return true;
}

namespace {
struct Committed {
    BindingLayouts layouts;
    std::string error;
    Committed() {
        if (!parse_binding_layouts(std::string(reinterpret_cast<const char*>(kData), sizeof kData), &layouts, &error))
            error = "cook/bindings.json: " + error;
    }
};
const Committed& committed() {
    static const Committed c;
    return c;
}

// The set-1 bindings of `of` that no module in `besides` (nor a particle module) uses.
std::set<uint32_t> set1_beyond(const ModuleInfo& of, std::initializer_list<Module> besides) {
    std::set<std::pair<uint32_t, uint32_t>> others;
    const ModuleInfo& hooked = linkable_sprite();
    std::vector<const ModuleInfo*> rest = {&starter_module(Module::Emitter), &starter_module(Module::Sprite), &starter_module(Module::Light),
                                           &starter_module(Module::Model), &hooked};
    for (Module m : besides) rest.push_back(&starter_module(m));
    for (const ModuleInfo* m : rest)
        for (const auto& sb : module_bindings(m->data, m->size)) others.insert(sb);
    std::set<uint32_t> out;
    for (const auto& sb : module_bindings(of.data, of.size))
        if (sb.first == 1 && !others.count(sb)) out.insert(sb.second);
    return out;
}

// The set-1 bindings only the decal modules use: a change to one of them turns off decals, never the particles.
const std::set<uint32_t>& decal_only_bindings() {
    static const std::set<uint32_t> only = [] {
        std::set<uint32_t> out = set1_beyond(starter_module(Module::Decal), {});
        out.merge(set1_beyond(starter_module(Module::DecalGrass), {}));
        return out;
    }();
    return only;
}

// Of those, the grass list's, which kiln_decal does not use: a change to one turns off flattening grass only.
const std::set<uint32_t>& grass_only_bindings() {
    static const std::set<uint32_t> only = set1_beyond(starter_module(Module::DecalGrass), {Module::Decal});
    return only;
}
}  // namespace

const BindingLayouts& binding_layouts() { return committed().layouts; }
const std::string& binding_layouts_error() { return committed().error; }

// ---- the modules for a layout ----------------------------------------------------------------------------------------------------

std::vector<std::pair<uint32_t, uint32_t>> module_bindings(const uint8_t* spv, size_t size) {
    std::map<uint32_t, std::pair<int64_t, int64_t>> by_id;  // id -> (set, binding), -1 = not decorated
    each_instruction(spv, size, [&](size_t i, uint32_t op, uint32_t wc) {
        if (op != kOpDecorate || wc < 4) return;
        const uint32_t id = rd<uint32_t>(spv + (i + 1) * 4), dec = rd<uint32_t>(spv + (i + 2) * 4), v = rd<uint32_t>(spv + (i + 3) * 4);
        auto& e = by_id.try_emplace(id, std::pair<int64_t, int64_t>{-1, -1}).first->second;
        if (dec == kDecorationDescriptorSet) e.first = v;
        if (dec == kDecorationBinding) e.second = v;
    });
    std::vector<std::pair<uint32_t, uint32_t>> out;
    for (const auto& [id, sb] : by_id)
        if (sb.first >= 0 && sb.second >= 0) out.emplace_back(static_cast<uint32_t>(sb.first), static_cast<uint32_t>(sb.second));
    return out;
}

bool move_bindings(Bytes* spv, const std::map<uint32_t, uint32_t>& moves, const std::set<uint32_t>& slots, std::string* why) {
    std::set<uint32_t> set1;
    bool groups = false;
    const bool whole = each_instruction(spv->data(), spv->size(), [&](size_t i, uint32_t op, uint32_t wc) {
        groups = groups || op == kOpDecorationGroup || op == kOpGroupDecorate;
        if (op == kOpDecorate && wc >= 4 && rd<uint32_t>(spv->data() + (i + 2) * 4) == kDecorationDescriptorSet &&
            rd<uint32_t>(spv->data() + (i + 3) * 4) == 1)
            set1.insert(rd<uint32_t>(spv->data() + (i + 1) * 4));
    });
    if (!whole) {
        *why = "not whole SPIR-V";
        return false;
    }
    if (groups) {
        *why = "it has decoration groups";
        return false;
    }
    std::string bad;
    each_instruction(spv->data(), spv->size(), [&](size_t i, uint32_t op, uint32_t wc) {
        if (op != kOpDecorate || wc < 4 || rd<uint32_t>(spv->data() + (i + 2) * 4) != kDecorationBinding) return;
        if (!set1.count(rd<uint32_t>(spv->data() + (i + 1) * 4))) return;
        uint8_t* at = spv->data() + (i + 3) * 4;
        const uint32_t n = rd<uint32_t>(at);
        if (!slots.count(n)) {
            if (bad.empty()) bad = "it binds set 1 binding " + std::to_string(n) + ", which is no slot of bindings.json";
            return;
        }
        if (const auto it = moves.find(n); it != moves.end()) std::memcpy(at, &it->second, 4);
    });
    if (!bad.empty()) {
        *why = bad;
        return false;
    }
    return true;
}

ModuleInfo ModuleSet::starter(Module m) const {
    const int i = static_cast<int>(m);
    const ModuleInfo& c = starter_module(m);
    if (code[i].empty()) return c;
    return ModuleInfo{c.name, code[i].data(), code[i].size(), hash[i]};
}

bool ModuleSet::apply(Bytes* linked, std::string* why) const {
    if (moves.empty()) return true;
    return move_bindings(linked, moves, slots, why);
}

bool module_set_for(const BindingLayouts& all, const BindingLayout& layout, ModuleSet* out, std::string* why) {
    *out = ModuleSet{};
    const BindingLayout* made = all.find(all.made_for);
    if (!made) {
        *why = "the layout the modules were made for is not listed";
        return false;
    }
    ModuleSet s;
    s.layout = layout.hash;
    std::set<std::pair<uint32_t, uint32_t>> declared;
    for (const auto& [number, set] : made->sets) {
        const auto target = layout.sets.find(number);
        for (const auto& [name, from] : set.slots) {
            const std::string where = "set " + std::to_string(number) + " binding " + std::to_string(from.binding) + " (" + name + ")";
            std::string bad;
            if (target == layout.sets.end() || target->second.layout != set.layout || !target->second.slots.count(name))
                bad = "layout " + hex8(layout.hash) + " does not hold " + where + " on the same descriptor-set layout";
            else if (const BindingSlot& to = target->second.slots.at(name);
                     to.type != from.type || to.stride != from.stride || (number != 1 && to.binding != from.binding))
                bad = "layout " + hex8(layout.hash) + " changed " + where + ": only set-1 binding numbers can be remapped";
            declared.emplace(number, from.binding);
            if (!bad.empty()) {
                if (number != 1 || !decal_only_bindings().count(from.binding)) {
                    *why = bad;
                    return false;
                }
                std::string& off = grass_only_bindings().count(from.binding) ? s.grass_off : s.decals_off;
                if (off.empty()) off = bad;
                continue;
            }
            const BindingSlot& to = target->second.slots.at(name);
            if (number == 1) {
                s.slots.insert(from.binding);
                if (to.binding != from.binding) s.moves[from.binding] = to.binding;
            }
        }
    }
    // Every descriptor of every module served must have a contract, not just the set-1 bindings that can be moved.
    const ModuleInfo& hooked = linkable_sprite();
    for (const ModuleInfo* m : {&starter_module(Module::Emitter), &starter_module(Module::Sprite), &starter_module(Module::Light), &starter_module(Module::Model),
                                &starter_module(Module::Decal), &starter_module(Module::DecalGrass), &hooked})
        for (const auto& [set, binding] : module_bindings(m->data, m->size))
            if (!declared.count({set, binding})) {
                *why = std::string(m->name) + " binds set " + std::to_string(set) + " binding " + std::to_string(binding) + ", which is no slot of bindings.json";
                return false;
            }
    if (!s.moves.empty())
        for (Module m : {Module::Emitter, Module::Sprite, Module::Light, Module::Model, Module::Decal, Module::DecalGrass}) {
            if (m == Module::Decal && !s.decals_off.empty()) continue;  // not served
            if (m == Module::DecalGrass && !(s.decals_off.empty() && s.grass_off.empty())) continue;
            const int i = static_cast<int>(m);
            const ModuleInfo& c = starter_module(m);
            s.code[i].assign(c.data, c.data + c.size);
            std::string w;
            if (!move_bindings(&s.code[i], s.moves, s.slots, &w) || !(w = check_module(s.code[i].data(), s.code[i].size())).empty()) {
                w = std::string(c.name) + ": " + w;
                if (m == Module::Decal || m == Module::DecalGrass) {  // decals alone, or their grass alone
                    (m == Module::Decal ? s.decals_off : s.grass_off) = w;
                    s.code[i].clear();
                    continue;
                }
                *why = w;
                return false;
            }
            s.hash[i] = content_hash(s.code[i].data(), s.code[i].size());
        }
    *out = std::move(s);
    return true;
}

// ---- the late check ----------------------------------------------------------------------------------------------------------------

BindingCheck check_binding_lists(const BindingLayouts& all, uint32_t built_for, const std::map<uint32_t, std::vector<GpcBinding>>& lists) {
    BindingCheck c;
    const auto update = lists.find(1);
    if (update == lists.end()) {
        c.why = "set 1 VfxUpdateDescriptorSetLayout's binding list could not be read from vfx/vfx.gpc";
        return c;
    }
    c.found = true;
    c.hash = binding_hash(update->second);
    c.count = static_cast<uint32_t>(update->second.size());
    c.layout = all.find(c.hash);
    const std::string h = hex8(c.hash);
    if (all.layouts.empty()) {
        c.why = "Kiln's list of binding layouts is missing (" + (binding_layouts_error().empty() ? std::string("empty") : binding_layouts_error()) + ")";
        return c;
    }
    if (!c.layout) {
        c.why = "hash " + h + ", " + std::to_string(c.count) + " bindings: no layout Kiln knows (it knows " + known_list(all) + ")";
        return c;
    }
    const BindingLayout* built = all.find(built_for ? built_for : all.made_for);
    if (!built) {
        c.why = "Kiln's modules were built for " + hex8(built_for) + ", which its list does not hold";
        return c;
    }
    if (c.count != c.layout->count) {
        c.why = "layout " + h + " has " + std::to_string(c.count) + " bindings, Kiln's list says " + std::to_string(c.layout->count);
        return c;
    }
    // the decal slots by name, as made for: judged alone, the grass list's apart from the decal list's
    std::set<std::string> decal_slots, grass_slots;
    if (const BindingLayout* made = all.find(all.made_for))
        if (const auto it = made->sets.find(1); it != made->sets.end())
            for (const auto& [name, s] : it->second.slots)
                if (grass_only_bindings().count(s.binding)) grass_slots.insert(name);
                else if (decal_only_bindings().count(s.binding)) decal_slots.insert(name);
    for (const auto& [number, set] : c.layout->sets) {
        const auto served = built->sets.find(number);
        const auto actual = lists.find(number);
        for (const auto& [name, s] : set.slots) {
            const std::string where = "set " + std::to_string(number) + " binding " + std::to_string(s.binding) + " (" + name + ")";
            std::string bad;
            if (served == built->sets.end() || served->second.layout != set.layout || !served->second.slots.count(name) ||
                !(served->second.slots.at(name) == s))
                bad = where + " of this game's layout " + h + " differs from the modules built for " + hex8(built->hash) + " at start";
            else if (actual == lists.end())
                bad = where + ": " + set.layout + "'s binding list could not be read from vfx/vfx.gpc";
            else if (const auto& list = actual->second;
                     s.binding >= list.size() || list[s.binding].name != name || list[s.binding].type != s.type || list[s.binding].stride != s.stride)
                bad = where + " of layout " + h + " does not match the number, name, type and stride in bindings.json";
            if (bad.empty()) continue;
            if (number == 1 && (decal_slots.count(name) || grass_slots.count(name))) {
                std::string& off = decal_slots.count(name) ? c.decals_why : c.grass_why;
                if (off.empty()) off = bad;
                continue;
            }
            c.why = bad;
            return c;
        }
    }
    c.ok = true;
    c.decals_ok = c.decals_why.empty();
    c.grass_ok = c.decals_ok && c.grass_why.empty();
    return c;
}

BindingCheck check_bindings(const BindingLayouts& all, uint32_t built_for, const uint8_t* gpc, size_t len) {
    std::map<uint32_t, std::vector<GpcBinding>> lists;
    std::vector<GpcBinding> update;
    if (!read_gpc_bindings(gpc, len, &update)) return check_binding_lists(all, built_for, lists);
    const BindingLayout* layout = all.find(binding_hash(update));
    lists.emplace(1, std::move(update));
    if (layout)
        for (const auto& [number, set] : layout->sets) {
            if (number == 1) continue;
            std::vector<GpcBinding> list;
            if (read_gpc_bindings(gpc, len, set.layout, &list)) lists.emplace(number, std::move(list));
        }
    return check_binding_lists(all, built_for, lists);
}

}  // namespace kvb
