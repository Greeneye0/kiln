// SPDX-License-Identifier: MIT
// kiln.content registry stage: the game's bytes through its reflection (model_bytes.h).
#include "model_bytes.h"

#include <cctype>
#include <charconv>
#include <cstdio>
#include <cstring>
#include <map>
#include <new>
#include <string_view>

#include "../gamedata.h"
#include "../resource_read.h"

namespace kc::rbytes {

namespace {
constexpr int kDepth = 24;  // node_json depth of one member (a drop table's groups nest up to 8)

// Codex R3-03: the budget's charges (Budget): a scalar's compact text as json::dump writes it (a float its shortest digits, never
// more than dump's), a key's quotes and colon, a container's brackets and commas (a list's before its first element)
size_t scalar_text(const nlohmann::json& v) {
    char b[32];
    switch (v.type()) {
        case nlohmann::json::value_t::boolean: return v.get<bool>() ? 4 : 5;
        case nlohmann::json::value_t::number_integer: return static_cast<size_t>(std::to_chars(b, b + sizeof b, v.get<int64_t>()).ptr - b);
        case nlohmann::json::value_t::number_unsigned: return static_cast<size_t>(std::to_chars(b, b + sizeof b, v.get<uint64_t>()).ptr - b);
        case nlohmann::json::value_t::number_float: {
            const auto r = std::to_chars(b, b + sizeof b, v.get<double>());
            return r.ec == std::errc() ? static_cast<size_t>(r.ptr - b) : 1;
        }
        case nlohmann::json::value_t::string: return v.get_ref<const std::string&>().size() + 2;
        default: return 4;  // null
    }
}
size_t text_size(const nlohmann::json& v) {
    if (!v.is_object() && !v.is_array()) return scalar_text(v);
    size_t n = 2 + (v.empty() ? 0 : v.size() - 1);
    if (v.is_object())
        for (auto it = v.begin(); it != v.end(); ++it) n += it.key().size() + 3 + text_size(it.value());
    else
        for (const nlohmann::json& x : v) n += text_size(x);
    return n;
}
bool take(Budget* b, size_t n) { return !b || b->take(n); }
bool spent(const Budget* b) { return b && b->over; }
size_t brackets(size_t n) { return 2 + (n ? n - 1 : 0); }  // a container of n values: its brackets and commas
nlohmann::json null_of(Budget* b) {  // a null made ("null")
    take(b, 4);
    return nullptr;
}
bool over(const std::string& what, std::string* why) {
    *why = (what.empty() ? std::string("the value") : what) + ": the value is more than the answer may still take";
    return false;
}

nlohmann::json plain(const gjson& g, Budget* b = nullptr) {
    if (spent(b)) return nullptr;
    switch (g.type()) {
        case gjson::value_t::object: {
            nlohmann::json o = nlohmann::json::object();
            if (!take(b, brackets(g.size()))) return nullptr;
            for (auto it = g.begin(); it != g.end(); ++it) {
                if (!take(b, it.key().size() + 3)) return nullptr;
                o[it.key()] = plain(it.value(), b);
                if (spent(b)) return nullptr;
            }
            return o;
        }
        case gjson::value_t::array: {
            nlohmann::json a = nlohmann::json::array();
            if (!take(b, brackets(g.size()))) return nullptr;
            for (const auto& x : g) {
                a.push_back(plain(x, b));
                if (spent(b)) return nullptr;
            }
            return a;
        }
        default: break;
    }
    nlohmann::json v;
    switch (g.type()) {
        case gjson::value_t::string: v = g.get<std::string>(); break;
        case gjson::value_t::boolean: v = g.get<bool>(); break;
        case gjson::value_t::number_integer: v = g.get<int64_t>(); break;
        case gjson::value_t::number_unsigned: v = g.get<uint64_t>(); break;
        case gjson::value_t::number_float: v = g.get<double>(); break;
        default: break;
    }
    return take(b, scalar_text(v)) ? v : nlohmann::json(nullptr);
}
gd::Node node_of(const Node& n) { return gd::Node{static_cast<const gd::TType*>(n.type), n.addr}; }

// Registry values are not dump summaries: byte arrays, including nested ones, are numbers, never "(N bytes)".
// Every byte read is guarded; buffer-backed nodes keep their owning span through member/element traversal.
bool inside(const Node& root, uintptr_t address, size_t count) {
    return root.size == 0 || (address >= root.begin && address - root.begin <= root.size && count <= root.size - (address - root.begin));
}
// inside the span, or in a block Kiln made for a configs header inside it (a pack's config add moved that header's array out of
// the resource, and the game reads the moved one: gd::config_add_bytes). A copy of a resource has no such header in its span, so
// its pointers out of it stay unreadable
bool contains(const Node& root, uintptr_t address, size_t count) {
    return inside(root, address, count) || gd::config_add_bytes(root.begin, root.size, address, count);
}
// Bound gd::read_resource_bytes / gd::resolve / gd::node_json to a buffer-backed Node's span (never suspends an outer
// scope when root.size == 0).
struct SpanScope {
    union Storage {
        gd::ResourceReadScope guard;
        Storage() {}
        ~Storage() {}
    } storage_;
    bool on_ = false;
    explicit SpanScope(const Node& root) : on_(root.size != 0) {
        if (on_) ::new (&storage_.guard) gd::ResourceReadScope(gd::ResourceReadScope::Span{root.begin, root.size}, &gd::config_add_bytes);
    }
    ~SpanScope() {
        if (on_) storage_.guard.~ResourceReadScope();
    }
    SpanScope(const SpanScope&) = delete;
    SpanScope& operator=(const SpanScope&) = delete;
};
nlohmann::json json_of(const gd::Node& n, int depth, const Node& root, bool typed = false, Budget* b = nullptr);

bool same_ci(std::string_view a, std::string_view b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        char x = a[i], y = b[i];
        if (x >= 'A' && x <= 'Z') x = static_cast<char>(x - 'A' + 'a');
        if (y >= 'A' && y <= 'Z') y = static_cast<char>(y - 'A' + 'a');
        if (x != y) return false;
    }
    return true;
}

const gd::TField* field_sv(const gd::TType* t, std::string_view name) {
    for (const gd::TField& f : t->fields)
        if (f.name == name) return &f;
    for (const gd::TField& f : t->fields)
        if (same_ci(f.name, name)) return &f;
    return nullptr;
}

bool parse_hex_u32(std::string_view s, uint32_t* out) {
    if (s.size() < 3 || s[0] != '0' || (s[1] != 'x' && s[1] != 'X')) return false;
    uint64_t v = 0;
    for (size_t i = 2; i < s.size(); ++i) {
        const char c = s[i];
        uint32_t d = 0;
        if (c >= '0' && c <= '9') d = static_cast<uint32_t>(c - '0');
        else if (c >= 'a' && c <= 'f') d = static_cast<uint32_t>(c - 'a' + 10);
        else if (c >= 'A' && c <= 'F') d = static_cast<uint32_t>(c - 'A' + 10);
        else return false;
        v = (v << 4) | d;
        if (v > 0xFFFFFFFFull) return false;
    }
    *out = static_cast<uint32_t>(v);
    return true;
}

gd::Node deref_fast(gd::Node n, const Node& root) {
    for (int i = 0; i < 6 && n.t; ++i) {
        if (n.t->kind == gd::K_TYPEDEF) {
            n.t = n.t->resolved();
            continue;
        }
        if (n.t->kind == gd::K_BLOBVAR) {
            if (!contains(root, n.addr, 12)) return gd::Node{};
            uint32_t h = 0, sz = 0;
            uintptr_t d = 0;
            if (!gd::blob_variant(n.addr, &h, &d, &sz) || !h) return gd::Node{};
            const gd::TType* vt = gd::type_hash(h);
            n = gd::Node{vt ? vt->resolved() : nullptr, d};
            continue;
        }
        if (n.t->kind == gd::K_BLOBOPT) {
            if (!contains(root, n.addr, 4)) return gd::Node{};
            int32_t rel = 0;
            if (!gd::read_resource_bytes(n.addr, &rel, 4) || !rel) return gd::Node{};
            const gd::TType* in = n.t->inner();
            n = gd::Node{in ? in->resolved() : nullptr, n.addr + static_cast<intptr_t>(rel)};
            continue;
        }
        break;
    }
    return n;
}

// Fast path for a plain dotted path (no '[', no '#'): walks reflected structs, template components and 0x configs without
// allocating path tokens, resolve states or vectors. Returns 1 = resolved (*out set; out->t == nullptr for an absent 0x config,
// matching gd::resolve's add_configs), 0 = absent, -1 = caller should fall back to gd::resolve.
int resolve_simple(const Node& at, const std::string& path, gd::Node* out) {
    if (path.empty() || path.find('[') != std::string::npos || path.find('#') != std::string::npos) return -1;
    gd::Node cur = node_of(at);
    bool in_config = false;
    uintptr_t config_addr = 0;
    bool first = true;
    size_t pos = 0;
    while (pos < path.size()) {
        if (path[pos] == '.') {
            ++pos;
            continue;
        }
        size_t end = path.find('.', pos);
        if (end == std::string::npos) end = path.size();
        const std::string_view seg(path.data() + pos, end - pos);
        pos = end;

        const gd::Node n = deref_fast(cur, at);
        if (!n.t) return 0;
        if (first && at.tmpl && !field_sv(n.t, seg)) {
            const gd::TField* comps = field_sv(n.t, "components");
            if (!comps) return -1;
            const gd::TType* ct = comps->type() ? comps->type()->resolved() : nullptr;
            if (!ct || ct->kind != gd::K_BLOBARRAY) return -1;
            const gd::TType* el = ct->inner() ? ct->inner()->resolved() : nullptr;
            if (!el || el->kind != gd::K_BLOBVAR) return -1;
            if (!contains(at, n.addr + comps->offset, 8)) return 0;
            uintptr_t d = 0;
            uint32_t c = 0;
            if (!gd::blob_array(n.addr + comps->offset, &d, &c)) return 0;
            const uint32_t es = el->size ? el->size : 12;
            const uint32_t lim = std::min(c, 100000u);
            if (c && (!d || lim > SIZE_MAX / es || !contains(at, d, static_cast<size_t>(lim) * es) ||
                      !gd::ResourceReadScope::contains(d, static_cast<size_t>(lim) * es)))
                return 0;
            bool found = false;
            for (uint32_t i = 0; i < lim; ++i) {
                const uintptr_t ea = d + static_cast<uintptr_t>(i) * es;
                uint32_t h = 0, sz = 0;
                uintptr_t vd = 0;
                if (!gd::blob_variant(ea, &h, &vd, &sz) || !h) continue;
                const gd::TType* vt = gd::type_hash(h);
                if (vt && same_ci(vt->brief, seg)) {
                    cur = gd::Node{el, ea};
                    found = true;
                    break;
                }
            }
            if (!found) return 0;
            first = false;
            continue;
        }
        if (n.t->name == "keen::impact::Configurations" && !field_sv(n.t, seg)) {
            uint32_t want_id = 0;
            if (!parse_hex_u32(seg, &want_id)) return -1;
            gd::Node last{};
            bool found = false;
            for (const char* arr : {"simple", "scaled"}) {
                const gd::TField* af = field_sv(n.t, arr);
                if (!af) continue;
                const gd::TType* art = af->type() ? af->type()->resolved() : nullptr;
                if (!art) continue;
                if (art->kind != gd::K_BLOBARRAY) return -1;
                const gd::TType* el = art->inner() ? art->inner()->resolved() : nullptr;
                if (!el) continue;
                if (!contains(at, n.addr + af->offset, 8)) continue;
                uintptr_t d = 0;
                uint32_t c = 0;
                if (!gd::blob_array(n.addr + af->offset, &d, &c)) continue;
                const uint32_t es = el->size ? el->size : 12;
                const uint32_t lim = std::min(c, 100000u);
                if (c && (!d || lim > SIZE_MAX / es || !contains(at, d, static_cast<size_t>(lim) * es) ||
                          !gd::ResourceReadScope::contains(d, static_cast<size_t>(lim) * es)))
                    continue;
                for (uint32_t i = 0; i < lim; ++i) {
                    const gd::Node cn = deref_fast(gd::Node{el, d + static_cast<uintptr_t>(i) * es}, at);
                    if (!cn.t) continue;
                    const gd::TField* idf = field_sv(cn.t, "configId");
                    uint32_t id = 0;
                    if (idf && contains(at, cn.addr + idf->offset, 4)) gd::read_resource_bytes(cn.addr + idf->offset, &id, 4);
                    if (id == want_id) last = cn, found = true;
                }
            }
            if (!found) {
                *out = gd::Node{};
                return 1;  // absent 0x config: gd::resolve returns an add_configs entry with node.t == nullptr (json null)
            }
            cur = last;
            in_config = true;
            config_addr = last.addr;
            first = false;
            continue;
        }
        if (n.t->kind != gd::K_STRUCT) return 0;
        const gd::TField* f = field_sv(n.t, seg);
        if (!f) return 0;
        cur = gd::Node{f->type(), n.addr + f->offset};
        first = false;
    }
    if (first) return -1;
    gd::Node n = deref_fast(cur, at);
    if (!n.t) return 0;
    if (in_config && n.t->kind == gd::K_STRUCT && config_addr == n.addr) {
        if (const gd::TField* v = field_sv(n.t, "value")) n = gd::Node{v->type(), n.addr + v->offset};
    }
    *out = n;
    return 1;
}

// Direct leaf decode to nlohmann::json (avoiding the intermediate gjson/ordered_json + plain() copy on every scalar).
nlohmann::json leaf_plain(const Field& f, const uint8_t* b, Budget* budget) {
    const KilnContentValue v = decode(f, b);
    switch (f.vt) {
        case KILN_CV_BOOL: {
            const bool val = v.i != 0;
            return take(budget, val ? 4 : 5) ? nlohmann::json(val) : nlohmann::json(nullptr);
        }
        case KILN_CV_INT:
            if (f.enum_kind == KILN_CONTENT_ENUM && f.en) {
                for (const auto& [name, x] : f.en->values)
                    if (x == v.i) return take(budget, name.size() + 2) ? nlohmann::json(name) : nlohmann::json(nullptr);
            }
            if (f.enum_kind == KILN_CONTENT_FLAGS && f.en) {
                nlohmann::json a = nlohmann::json::array();
                uint64_t rest = static_cast<uint64_t>(v.i);
                for (const auto& [name, x] : f.en->values)
                    if (x >= 0 && x < 64 && ((rest >> x) & 1)) {
                        a.push_back(name);
                        rest &= ~(1ull << x);
                    }
                if (rest) a.push_back(rest);
                if (!take(budget, brackets(a.size()))) return nullptr;
                for (const auto& x : a)
                    if (!take(budget, scalar_text(x))) return nullptr;
                return a;
            }
            if (!f.is_signed && f.bytes == 8) {
                nlohmann::json j = static_cast<uint64_t>(v.i);
                return take(budget, scalar_text(j)) ? j : nlohmann::json(nullptr);
            }
            {
                nlohmann::json j = v.i;
                return take(budget, scalar_text(j)) ? j : nlohmann::json(nullptr);
            }
        case KILN_CV_FLOAT:
        case KILN_CV_TIME: {
            nlohmann::json j = v.f;
            return take(budget, scalar_text(j)) ? j : nlohmann::json(nullptr);
        }
        case KILN_CV_GUID: {
            std::string s = ref_text(v.guid);
            return take(budget, s.size() + 2) ? nlohmann::json(std::move(s)) : nlohmann::json(nullptr);
        }
        default: return null_of(budget);
    }
}

// json_of's list t at n (Codex R4-02: elements hands each element over as it is made instead of a list of them): after begin(count),
// each element in order as json_of makes it inside the list (a byte list's bytes as numbers), to each. None: json_of makes no list of
// it (*none what it gives instead: nullptr, or a null where the depth is used up); Stopped: begin, each or the budget stopped it.
enum class List { Done, None, Stopped, Unreadable };
template <class Begin, class Each>
List list_of(const gd::Node& n, const gd::TType* t, int depth, const Node& root, bool typed, Budget* b, Begin begin, Each each, nlohmann::json* none, bool stream = false) {
    *none = nullptr;
    const gd::TType* el = t->inner() ? t->inner()->resolved() : nullptr;
    if (!el || !el->size) return List::None;
    uintptr_t data = n.addr;
    uint32_t count = t->count;
    if (t->kind == gd::K_BLOBARRAY && !gd::blob_array(n.addr, &data, &count)) return List::None;
    if (count > 65536 || (count && (!data || count > SIZE_MAX / el->size || !contains(root, data, static_cast<size_t>(count) * el->size)))) return List::None;
    if (el->kind != gd::K_U8 && depth <= 0) return *none = null_of(b), List::None;
    if (!begin(count)) return List::Stopped;
    if (el->kind == gd::K_U8) {
        std::vector<uint8_t> bytes(stream ? 0 : count);
        if (!stream && count && !gd::read_resource_bytes(data, bytes.data(), count)) return List::None;
        for (uint32_t i = 0; i < count; ++i) {
            uint8_t byte;
            if (stream) {
                if (!gd::read_resource_bytes(data + i, &byte, 1)) return i ? List::Unreadable : List::None;
            } else {
                byte = bytes[i];
            }
            if (!take(b, byte < 10 ? 1 : byte < 100 ? 2 : 3) || !each(nlohmann::json(byte))) return List::Stopped;
        }
        return List::Done;
    }
    for (uint32_t i = 0; i < count; ++i) {
        nlohmann::json v = json_of(gd::Node{el, data + static_cast<size_t>(i) * el->size}, depth - 1, root, typed, b);
        if (spent(b) || !each(std::move(v))) return List::Stopped;
    }
    return List::Done;
}
// dev.32 J1d: a struct as the object of its members and its qualified type ("$type"), a struct of one scalar too
nlohmann::json typed_object(const gd::Node& n, int depth, const Node& root, Budget* b) {
    const gd::TType* t = n.t ? n.t->resolved() : nullptr;
    if (!t || t->kind != gd::K_STRUCT || !contains(root, n.addr, t->size) || depth <= 0) return null_of(b);
    if (t->name == "keen::impact::Configurations") {
        nlohmann::json o = json_of(gd::Node{t, n.addr}, depth, root, true, b);
        if (spent(b) || !take(b, (o.empty() ? 0 : 1) + 8 + t->name.size() + 2)) return nullptr;  // ,"$type":"<name>"
        o["$type"] = t->name;
        return o;
    }
    nlohmann::json o = nlohmann::json::object();
    if (!take(b, brackets(t->fields.size() + 1) + 8 + t->name.size() + 2)) return nullptr;  // its members and "$type":"<name>"
    for (const gd::TField& f : t->fields) {
        if (!take(b, f.name.size() + 3)) return nullptr;
        o[f.name] = json_of(gd::Node{f.type(), n.addr + f.offset}, depth - 1, root, true, b);
        if (spent(b)) return nullptr;
    }
    o["$type"] = t->name;
    return o;
}

// Every value made is charged to b (Codex R3-03) as it is made: over it, nullptr from every level (the caller checks b->over).
nlohmann::json json_of(const gd::Node& n, int depth, const Node& root, bool typed, Budget* b) {
    if (spent(b)) return nullptr;
    const gd::TType* t = n.t ? n.t->resolved() : nullptr;
    if (!t || !contains(root, n.addr, t->size)) return null_of(b);
    if (typed && t->kind == gd::K_BLOBVAR) {  // dev.32 J1d: {"$type": <qualified>, members...}; an empty variant is null
        uint32_t hash = 0, size = 0;
        uintptr_t data = 0;
        const gd::TType* vt = gd::blob_variant(n.addr, &hash, &data, &size) && hash ? gd::type_hash(hash) : nullptr;
        const gd::TType* vr = vt ? vt->resolved() : nullptr;
        if (!vr || vr->kind != gd::K_STRUCT || !data) return null_of(b);
        return typed_object(gd::Node{vr, data}, depth - 1, root, b);
    }
    // a leaf first, as gd::node_json does: one-scalar structs (keen::ItemId, keen::HashKey32), GUIDs, enums read as values
    Field leaf;
    if (t->kind != gd::K_BLOBVAR && gd::leaf_of(n.t, &leaf)) {
        uint8_t bytes[16] = {};
        if (!gd::read_resource_bytes(n.addr + leaf.offset, bytes, leaf.bytes)) return null_of(b);
        return leaf_plain(leaf, bytes, b);
    }
    if (t->kind == gd::K_BLOBSTRING && depth > 0) {
        uintptr_t sd = 0;
        uint32_t sl = 0;
        std::string s = (gd::blob_array(n.addr, &sd, &sl) && (!sl || (sd && contains(root, sd, sl)))) ? gd::blob_string(n.addr) : std::string();
        return take(b, s.size() + 2) ? nlohmann::json(std::move(s)) : nlohmann::json(nullptr);
    }
    if (t->kind == gd::K_ARRAY || t->kind == gd::K_BLOBARRAY) {
        nlohmann::json a = nlohmann::json::array(), none;
        const List r = list_of(
            n, t, depth, root, typed, b,
            [&](uint32_t count) { return take(b, brackets(count)); },  // a long list's commas alone may be more than the answer has left
            [&](nlohmann::json&& v) {
                a.push_back(std::move(v));
                return true;
            },
            &none);
        return r == List::Done ? a : r == List::None ? none : nlohmann::json(nullptr);
    }
    if (t->kind == gd::K_STRUCT && t->name == "keen::impact::Configurations") {
        // dev.32 R2d (the raw map): every config by its id ("0x%08x"), never by a program's name for it (which differs per program
        // and needs the vocabulary): {"$config": <its type>, "value": ..., "$values": [an enum's names], "$scaled": true}
        nlohmann::json o = nlohmann::json::object();
        const std::vector<gd::ConfigAt> all = gd::configs_at(gd::Node{t, n.addr});
        std::map<uint32_t, size_t> last;  // attr-gear review: an id held twice (27235125: wands' 0x63d242a0, gliders' 0x9c371827) is its
        for (size_t i = 0; i < all.size(); ++i) last[all[i].id] = i;  // last copy, simple before scaled: the one a program reads (the
        for (size_t i = 0; i < all.size(); ++i) {                       // game's binder writes them in order) and kiln.gamedata's path names
            const gd::ConfigAt& c = all[i];
            if (last[c.id] != i) continue;
            char key[16];
            std::snprintf(key, sizeof key, "0x%08x", static_cast<unsigned>(c.id));
            const gd::TField* vf = c.node.t->field("value");
            nlohmann::json cell = {{"$config", c.brief}};
            if (c.scaled) {
                nlohmann::json v = nlohmann::json::object();
                for (const char* k : {"value", "scaleFactor", "function", "source"})
                    if (const gd::TField* sf = c.node.t->field(k)) v[k] = plain(gd::node_json(gd::Node{sf->type(), c.node.addr + sf->offset}, depth - 1));
                cell["value"] = std::move(v), cell["$scaled"] = true;
            } else {
                cell["value"] = vf ? plain(gd::node_json(gd::Node{vf->type(), c.node.addr + vf->offset}, depth - 1)) : nlohmann::json();
                const gd::TType* vt = vf && vf->type() ? vf->type()->resolved() : nullptr;
                if (vt && vt->kind == gd::K_ENUM && vt->en) {
                    nlohmann::json names = nlohmann::json::array();
                    for (const auto& [name, value] : vt->en->values) names.push_back(name);
                    cell["$values"] = std::move(names);
                }
            }
            if (!take(b, (o.empty() ? 2 : 1) + std::strlen(key) + 3 + text_size(cell))) return nullptr;  // a config's few values, once made
            o[key] = std::move(cell);
        }
        return take(b, o.empty() ? 2 : 0) ? o : nullptr;
    }
    if (t->kind == gd::K_STRUCT) {
        if (depth <= 0) return null_of(b);
        if (!take(b, brackets(t->fields.size()))) return nullptr;
        nlohmann::json o = nlohmann::json::object();
        for (const gd::TField& f : t->fields) {
            if (!take(b, f.name.size() + 3)) return nullptr;
            o[f.name] = json_of(gd::Node{f.type(), n.addr + f.offset}, depth - 1, root, typed, b);
            if (spent(b)) return nullptr;
        }
        return o;
    }
    return plain(gd::node_json(n, depth), b);
}
}  // namespace

bool root_type(const std::string& type, const void** type_out, size_t* size_out, std::string* why) {
    const gd::TType* t = gd::type_named(type);
    const gd::TType* r = t ? t->resolved() : nullptr;
    if (!r || r->kind != gd::K_STRUCT) return *why = "this game build has no struct type " + type, false;
    *type_out = r;
    *size_out = r->size;
    return true;
}

bool root_with_type(const void* data, size_t len, const void* type, size_t type_size, bool tmpl, const std::string& type_name,
                    Node* out, std::string* why) {
    if (!type) return *why = "this game build has no struct type " + type_name, false;
    if (len < type_size) return *why = "the resource is " + std::to_string(len) + " bytes, which is not a " + type_name, false;
    *out = Node{type, reinterpret_cast<uintptr_t>(data), reinterpret_cast<uintptr_t>(data), len, tmpl};
    return true;
}

bool root(const void* data, size_t len, const std::string& type, Node* out, std::string* why) {
    const void* r = nullptr;
    size_t sz = 0;
    if (!root_type(type, &r, &sz, why)) return false;
    return root_with_type(data, len, r, sz, type == "keen::ecs::TemplateResource", type, out, why);
}

bool elements(const Node& at, const std::string& path, std::vector<Node>* out, std::string* why) {
    const SpanScope scope(at);
    out->clear();
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path + "[*]", &rs, &err) && !err.empty()) return *why = err, false;
    for (const gd::Resolved& r : rs) out->push_back(Node{r.node.t, r.node.addr, at.begin, at.size, false});
    return true;
}

bool has(const Node& at, const std::string& path, std::string* why) {
    if (path.empty()) return true;
    const SpanScope scope(at);
    gd::Node fast;
    const int rc = resolve_simple(at, path, &fast);
    if (rc == 1) return true;
    if (rc == 0) {
        if (why) *why = path + ": nothing there";
        return false;
    }
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path, &rs, &err) || rs.empty()) {
        if (why) *why = err.empty() ? path + ": nothing there" : err;
        return false;
    }
    return true;
}

bool list_size(const Node& at, const std::string& path, size_t* count_out, std::string* why) {
    const SpanScope scope(at);
    gd::Node n{};
    size_t resolved_count = 0;
    if (path.empty()) {
        n = deref_fast(node_of(at), at);
        resolved_count = 1;
    } else {
        const int rc = resolve_simple(at, path, &n);
        if (rc == 1) {
            resolved_count = 1;
        } else if (rc == 0) {
            if (why) *why = path + ": nothing there";
            return false;
        } else {
            std::vector<gd::Resolved> rs;
            std::string err;
            if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path, &rs, &err) || rs.empty()) {
                if (why) *why = err.empty() ? path + ": nothing there" : err;
                return false;
            }
            resolved_count = rs.size();
            n = rs[0].node;
        }
    }
    if (resolved_count > 1) {
        *count_out = resolved_count;
        return true;
    }
    const gd::TType* t = n.t ? n.t->resolved() : nullptr;
    if (!t || !contains(at, n.addr, t->size)) return false;
    Field leaf;
    if (t->kind != gd::K_BLOBVAR && gd::leaf_of(n.t, &leaf)) {
        if (leaf.vt == KILN_CV_INT && leaf.enum_kind == KILN_CONTENT_FLAGS && leaf.en) {
            uint8_t bytes[16] = {};
            if (!contains(at, n.addr + leaf.offset, leaf.bytes) || !gd::read_resource_bytes(n.addr + leaf.offset, bytes, leaf.bytes))
                return false;
            *count_out = leaf_plain(leaf, bytes, nullptr).size();
            return true;
        }
        return false;
    }
    if (t->kind != gd::K_ARRAY && t->kind != gd::K_BLOBARRAY) return false;
    const gd::TType* el = t->inner() ? t->inner()->resolved() : nullptr;
    if (!el || !el->size) return false;
    uintptr_t data = n.addr;
    uint32_t count = t->count;
    if (t->kind == gd::K_BLOBARRAY && !gd::blob_array(n.addr, &data, &count)) return false;
    if (count > 65536 || (count && (!data || count > SIZE_MAX / el->size || !contains(at, data, static_cast<size_t>(count) * el->size))))
        return false;
    *count_out = count;
    return true;
}

int member_variants(const Node& at, const std::string& list_path, const std::string& type_sel, nlohmann::json* out, std::string* why) {
    if (list_path.empty() || type_sel.empty() || std::isdigit(static_cast<unsigned char>(type_sel[0]))) return -1;
    const SpanScope scope(at);
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), list_path, &rs, &err) || rs.empty())
        return *why = err.empty() ? list_path + ": nothing there" : err, 0;
    if (rs.size() != 1) return -1;
    const gd::Node n = rs[0].node;
    const gd::TType* t = n.t ? n.t->resolved() : nullptr;
    if (!t || !contains(at, n.addr, t->size)) return -1;
    Field leaf;
    if (t->kind != gd::K_BLOBVAR && gd::leaf_of(n.t, &leaf)) return -1;
    if (t->kind != gd::K_ARRAY && t->kind != gd::K_BLOBARRAY) return -1;
    const gd::TType* el = t->inner() ? t->inner()->resolved() : nullptr;
    if (!el || !el->size || el->kind != gd::K_BLOBVAR) return -1;
    uintptr_t data = n.addr;
    uint32_t count = t->count;
    if (t->kind == gd::K_BLOBARRAY && !gd::blob_array(n.addr, &data, &count)) return -1;
    if (count > 65536 || (count && (!data || count > SIZE_MAX / el->size || !contains(at, data, static_cast<size_t>(count) * el->size))))
        return -1;
    const bool want_qual = type_sel.find("::") != std::string::npos;
    const size_t want_ns = type_sel.rfind("::");
    const std::string_view want_last = want_ns == std::string::npos ? std::string_view(type_sel) : std::string_view(type_sel).substr(want_ns + 2);
    nlohmann::json all = nlohmann::json::array();
    for (uint32_t i = 0; i < count; ++i) {
        const uintptr_t ea = data + static_cast<size_t>(i) * el->size;
        uint32_t hash = 0, size = 0;
        uintptr_t vd = 0;
        if (!gd::blob_variant(ea, &hash, &vd, &size) || !hash || !vd) continue;
        const gd::TType* vt = gd::type_hash(hash);
        const gd::TType* vr = vt ? vt->resolved() : nullptr;
        if (!vr || vr->kind != gd::K_STRUCT || !contains(at, vd, vr->size)) continue;
        const size_t t_ns = vr->name.rfind("::");
        const bool both = want_qual && t_ns != std::string::npos;
        const std::string_view t_last = t_ns == std::string::npos ? std::string_view(vr->name) : std::string_view(vr->name).substr(t_ns + 2);
        if (both ? same_ci(vr->name, type_sel) : same_ci(t_last, want_last))
            all.push_back(typed_object(gd::Node{vr, vd}, kDepth - 2, at, nullptr));
    }
    *out = std::move(all);
    return 1;
}

namespace {
// member's and member_typed's walk: the node at path, or several (a "[*]" path: a list of them), each made by one(node); Codex R3-03:
// over the budget, false and nothing kept
template <class One>
bool member_of(const Node& at, const std::string& path, nlohmann::json* out, std::string* why, Budget* b, One one) {
    const SpanScope scope(at);
    if (path.empty()) {
        nlohmann::json v = one(node_of(at));
        if (spent(b)) return over("the resource", why);
        return *out = std::move(v), true;
    }
    gd::Node fast;
    if (resolve_simple(at, path, &fast) == 1) {
        nlohmann::json v = one(fast);
        if (spent(b)) return over(path, why);
        *out = std::move(v);
        return true;
    }
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path, &rs, &err) || rs.empty())
        return *why = err.empty() ? path + ": nothing there" : err, false;
    nlohmann::json v;
    if (rs.size() == 1) {
        v = one(rs[0].node);
    } else if (take(b, brackets(rs.size()))) {
        v = nlohmann::json::array();
        for (const gd::Resolved& r : rs) {
            v.push_back(one(r.node));
            if (spent(b)) break;
        }
    }
    if (spent(b)) return over(path, why);
    *out = std::move(v);
    return true;
}
}  // namespace

bool member(const Node& at, const std::string& path, nlohmann::json* out, std::string* why, Budget* budget) {
    return member_of(at, path, out, why, budget, [&](const gd::Node& n) { return json_of(n, kDepth, at, false, budget); });
}

bool member_typed(const Node& at, const std::string& path, nlohmann::json* out, std::string* why, bool object, Budget* budget) {
    return member_of(at, path, out, why, budget, [&](const gd::Node& n) {
        const gd::TType* t = n.t ? n.t->resolved() : nullptr;
        if (object && t && t->kind == gd::K_STRUCT) return typed_object(n, kDepth, at, budget);
        return json_of(n, kDepth, at, true, budget);
    });
}

namespace {
// column's walk (Codex R4-02: the streaming column shares it): after begin(count), each element's member to each, in the list's order.
// false + *why (each's false: *why "")
template <class Begin, class Each>
bool column_of(const Node& at, const std::string& list, const std::string& rest, std::string* why, Budget* budget, Begin begin, Each emit) {
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), list, &rs, &err) || rs.size() != 1)
        return *why = err.empty() ? list + ": nothing there" : err, false;
    const gd::TType* t = rs[0].node.t ? rs[0].node.t->resolved() : nullptr;
    if (!t || (t->kind != gd::K_ARRAY && t->kind != gd::K_BLOBARRAY)) return *why = list + " is not a list", false;
    const gd::TType* el = t->inner() ? t->inner()->resolved() : nullptr;
    if (!el || !el->size) return *why = list + ": its elements cannot be read", false;
    uintptr_t data = rs[0].node.addr;
    uint32_t count = t->count;
    if (t->kind == gd::K_BLOBARRAY && !gd::blob_array(rs[0].node.addr, &data, &count)) return *why = list + " is not readable", false;
    if (count > (1u << 20) || (count && (!data || count > SIZE_MAX / el->size || !contains(at, data, static_cast<size_t>(count) * el->size))))
        return *why = list + ": its elements are outside the resource", false;
    // Codex R3-03: the column's commas first (a million elements' are a megabyte), then each value as it is made: one longer than
    // the answer has left stops at the element that goes over, never decoded whole
    if (!begin(count)) return over(list, why);
    std::vector<std::string> segs;  // the member path below each element, once
    for (size_t start = 0; !rest.empty() && rest != "$type";) {
        const size_t dot = rest.find('.', start);
        segs.push_back(rest.substr(start, dot == std::string::npos ? std::string::npos : dot - start));
        if (dot == std::string::npos) break;
        start = dot + 1;
    }
    // the member below a struct element through struct members only is at one offset with one type in every element: found once,
    // and a leaf's decoder once (each element then reads its bytes; no type look-ups per element)
    const gd::TType* mt = nullptr;
    size_t off = 0;
    Field leaf;
    bool is_leaf = false;
    if (el->kind == gd::K_STRUCT && rest != "$type") {
        const gd::TType* cur = el;
        for (size_t k = 0; cur && k < segs.size(); ++k) {
            const gd::TType* r = cur->resolved();
            const gd::TField* f = r && r->kind == gd::K_STRUCT ? r->field(segs[k]) : nullptr;
            if (!f) {
                cur = nullptr;
                break;
            }
            off += f->offset, cur = f->type();
        }
        const gd::TType* r = cur ? cur->resolved() : nullptr;
        if (r && r->size <= el->size && off <= el->size - r->size) {
            mt = cur;
            is_leaf = r->kind != gd::K_BLOBVAR && gd::leaf_of(mt, &leaf) && leaf.bytes <= 16;
        }
    }
    for (uint32_t i = 0; i < count && !spent(budget); ++i) {
        gd::Node n{el, data + static_cast<size_t>(i) * el->size};
        nlohmann::json v;
        if (mt) {
            if (!is_leaf) {
                v = json_of(gd::Node{mt, n.addr + off}, kDepth, at, true, budget);
            } else {
                uint8_t b[16] = {};  // as gd::node_json reads a leaf
                v = gd::read_resource_bytes(n.addr + off + leaf.offset, b, leaf.bytes) ? plain(gd::leaf_json(leaf, b), budget) : null_of(budget);
            }
        } else if (rest == "$type") {  // a variant element's kind: its qualified type
            uint32_t hash = 0, size = 0;
            uintptr_t d = 0;
            const gd::TType* vt = el->kind == gd::K_BLOBVAR && gd::blob_variant(n.addr, &hash, &d, &size) && hash ? gd::type_hash(hash) : nullptr;
            v = vt && take(budget, vt->name.size() + 2) ? nlohmann::json(vt->name) : null_of(vt ? nullptr : budget);
        } else {
            bool ok = true;
            for (const std::string& seg : segs)
                if (!(ok = gd::member_node(n, seg, &n))) break;
            v = ok ? json_of(n, kDepth, at, true, budget) : null_of(budget);  // the member's JSON as the whole list's element holds it
        }
        if (spent(budget)) break;
        if (!emit(std::move(v))) return why->clear(), false;
    }
    if (spent(budget)) return over(list, why);
    return true;
}
}  // namespace

bool column(const Node& at, const std::string& list, const std::string& rest, nlohmann::json* out, std::string* why, Budget* budget) {
    nlohmann::json a = nlohmann::json::array();
    const bool ok = column_of(
        at, list, rest, why, budget,
        [&](uint32_t count) {
            if (!take(budget, brackets(count))) return false;
            a.get_ref<nlohmann::json::array_t&>().reserve(count);
            return true;
        },
        [&](nlohmann::json&& v) {
            a.push_back(std::move(v));
            return true;
        });
    if (!ok) return false;
    *out = std::move(a);
    return true;
}

bool column(const Node& at, const std::string& list, const std::string& rest, const Each& each, std::string* why, Budget* budget) {
    return column_of(at, list, rest, why, budget, [](uint32_t) { return true; }, [&](nlohmann::json&& v) { return each(std::move(v)); });
}

bool elements(const Node& at, const std::string& path, const Each& each, nlohmann::json* out, bool* listed, std::string* why, Budget* budget) {
    *listed = false;
    std::vector<gd::Resolved> rs;
    std::string err;
    // a list member_typed reads as json_of's list at kDepth: each element made as it makes it there, handed over instead of kept
    if (!path.empty() && gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path, &rs, &err) && rs.size() == 1) {
        const gd::Node n = rs[0].node;
        const gd::TType* t = n.t ? n.t->resolved() : nullptr;
        Field leaf;
        if (t && (t->kind == gd::K_ARRAY || t->kind == gd::K_BLOBARRAY) && contains(at, n.addr, t->size) && !gd::leaf_of(n.t, &leaf)) {
            nlohmann::json none;
            const List r = list_of(n, t, kDepth, at, true, budget, [](uint32_t) { return true; }, [&](nlohmann::json&& v) { return each(std::move(v)); }, &none, true);
            if (r == List::Unreadable) return *why = path + " is not readable", false;
            if (r == List::Done) return *listed = true;
            if (r == List::None) return spent(budget) ? over(path, why) : (*out = std::move(none), true);
            return spent(budget) ? over(path, why) : (why->clear(), false);
        }
    }
    return member_typed(at, path, out, why, false, budget);  // no list here: the member as it is read
}

bool kinds(const Node& at, const std::string& path, std::unordered_map<std::string, uint32_t>* held, std::string* why) {
    held->clear();
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path, &rs, &err) || rs.size() != 1)
        return *why = err.empty() ? path + ": nothing there" : err, false;
    const gd::Node n = rs[0].node;
    const gd::TType* t = n.t ? n.t->resolved() : nullptr;
    if (!t || !contains(at, n.addr, t->size)) return *why = path + " is not readable", false;
    if (t->kind == gd::K_BLOBVAR) {  // as json_of's typed variant and typed_object make its "$type": a struct with its data
        uint32_t hash = 0, size = 0;
        uintptr_t data = 0;
        const gd::TType* vt = gd::blob_variant(n.addr, &hash, &data, &size) && hash ? gd::type_hash(hash) : nullptr;
        const gd::TType* vr = vt ? vt->resolved() : nullptr;
        if (vr && vr->kind == gd::K_STRUCT && data && contains(at, data, vr->size)) ++(*held)[vr->name];
        return true;
    }
    if (t->kind == gd::K_STRUCT) return ++(*held)[t->name], true;  // a struct the path names: its own type, as an object read gives it
    if (t->kind != gd::K_ARRAY && t->kind != gd::K_BLOBARRAY) return *why = path + " holds no kinds of value", false;
    const gd::TType* el = t->inner() ? t->inner()->resolved() : nullptr;
    if (!el || el->kind != gd::K_BLOBVAR || !el->size) return *why = path + " is not a list of kinds of value", false;
    uintptr_t data = n.addr;
    uint32_t count = t->count;
    if (t->kind == gd::K_BLOBARRAY && !gd::blob_array(n.addr, &data, &count)) return *why = path + " is not readable", false;
    if (count > (1u << 20) || (count && (!data || count > SIZE_MAX / el->size || !contains(at, data, static_cast<size_t>(count) * el->size))))
        return *why = path + ": its elements are outside the resource", false;
    // each element's tag as column's "$type" reads it, counted by type: one name a kind, made once at the end
    std::unordered_map<const gd::TType*, uint32_t> by;
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t hash = 0, size = 0;
        uintptr_t d = 0;
        if (gd::blob_variant(data + static_cast<size_t>(i) * el->size, &hash, &d, &size) && hash)
            if (const gd::TType* vt = gd::type_hash(hash)) ++by[vt];
    }
    for (const auto& [vt, k] : by) (*held)[vt->name] += k;
    return true;
}

bool identity(const std::string& name) { return gd::identity_field(name); }

bool span(const Node& at, const std::string& path, size_t* offset, size_t* size, std::string* why) {
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path, &rs, &err) || rs.size() != 1 || !rs[0].node.t)
        return *why = err.empty() ? path + ": not one member here" : err, false;
    const gd::TType* t = rs[0].node.t->resolved();
    if (!t || !t->size) return *why = path + ": its type has no size", false;
    if (!inside(at, rs[0].node.addr, t->size)) return *why = path + ": outside the resource's bytes", false;  // an offset into them
    *offset = rs[0].node.addr - at.begin;
    *size = t->size;
    return true;
}

bool enum_names(const Node& at, const std::string& path, std::vector<std::string>* out) {
    out->clear();
    if (path.empty()) return false;
    SpanScope scope(at);
    std::vector<gd::Resolved> rs;
    std::string err;
    if (!gd::resolve(at.tmpl ? gd::Root::Template : gd::Root::Plain, node_of(at), path, &rs, &err) || rs.size() != 1 || !rs[0].node.t)
        return false;
    Field leaf;
    if (!gd::leaf_of(rs[0].node.t, &leaf) || leaf.enum_kind != KILN_CONTENT_ENUM || !leaf.en || leaf.en->values.empty())
        return false;
    out->reserve(leaf.en->values.size());
    for (const auto& [name, _] : leaf.en->values)
        if (!name.empty()) out->push_back(name);
    return !out->empty();
}

}  // namespace kc::rbytes
