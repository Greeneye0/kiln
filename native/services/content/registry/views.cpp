// SPDX-License-Identifier: MIT
// kiln.content registry views: Kiln names over the game's reflection (views.h).
#include "views.h"

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <functional>
#include <unordered_map>

namespace kc::registry::views {

namespace {

std::string lower_text(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
bool alnum(char c) { return std::isalnum(static_cast<unsigned char>(c)) != 0; }
std::string hex8(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "%08x", static_cast<unsigned>(v));
    return b;
}
bool is_name(const std::string& s) {
    if (s.empty() || !std::islower(static_cast<unsigned char>(s[0]))) return false;
    return std::all_of(s.begin(), s.end(), [](char c) { return alnum(c); });
}
// A Kiln kind name: a Kiln name, or the clash form "<name>_<8 hex>" (dev.32 J1d).
bool is_kind_name(const std::string& s) {
    if (s.empty() || !std::islower(static_cast<unsigned char>(s[0]))) return false;
    return std::all_of(s.begin(), s.end(), [](char c) { return alnum(c) || c == '_'; });
}
// "a.b[].c" -> {"a", "b[]", "c"}; a segment may end with list brackets and kind selectors ("components[lifeTime]", dev.32 J1d)
bool valid_path(const std::string& p) {
    if (p.empty()) return false;
    size_t start = 0;
    while (start <= p.size()) {
        size_t dot = p.find('.', start);
        std::string seg = p.substr(start, dot == std::string::npos ? std::string::npos : dot - start);
        while (!seg.empty() && seg.back() == ']') {
            const size_t open = seg.rfind('[');
            if (open == std::string::npos) return false;
            const std::string in = seg.substr(open + 1, seg.size() - open - 2);
            if (!in.empty() && !is_kind_name(in)) return false;
            seg.resize(open);
        }
        if (!is_name(seg)) return false;
        if (dot == std::string::npos) break;
        start = dot + 1;
    }
    return true;
}

// A path's bracket contents in order, and the text between them: "a[x].b[].c" -> texts {"a", ".b", ".c"}, brackets {"x", ""}.
// false: an unclosed bracket.
bool split_brackets(const std::string& p, std::vector<std::string>* texts, std::vector<std::string>* brackets) {
    texts->assign(1, std::string());
    brackets->clear();
    for (size_t i = 0; i < p.size(); ++i) {
        if (p[i] != '[') {
            texts->back() += p[i];
            continue;
        }
        const size_t close = p.find(']', i);
        if (close == std::string::npos) return false;
        brackets->push_back(p.substr(i + 1, close - i - 1));
        texts->emplace_back();
        i = close;
    }
    return true;
}
std::string join_brackets(const std::vector<std::string>& texts, const std::vector<std::string>& brackets) {
    std::string out;
    for (size_t i = 0; i < texts.size(); ++i) {
        out += texts[i];
        if (i < brackets.size()) out += "[" + brackets[i] + "]";
    }
    return out;
}
bool all_digits(const std::string& s) {
    return !s.empty() && s.size() <= 9 && std::all_of(s.begin(), s.end(), [](char c) { return std::isdigit(static_cast<unsigned char>(c)) != 0; });
}
// "lifeTime#1" -> ("lifeTime", 1); "lifeTime" -> ("lifeTime", 0). false: a malformed "#".
bool kind_selector(const std::string& sel, std::string* name, uint32_t* nth) {
    const size_t h = sel.find('#');
    *name = sel.substr(0, h);
    *nth = 0;
    if (h == std::string::npos) return true;
    const std::string n = sel.substr(h + 1);
    if (!all_digits(n)) return false;
    *nth = static_cast<uint32_t>(std::stoul(n));
    return true;
}
// A type's last name ("keen::ecs::LifeTime" -> "LifeTime"; template arguments left out).
std::string brief_of(const std::string& qualified) {
    std::string q = qualified.substr(0, qualified.find('<'));
    const size_t c = q.rfind("::");
    return c == std::string::npos ? q : q.substr(c + 2);
}

const char* unread_reason(TypeKind k) {
    switch (k) {
        case TypeKind::Variant: return "a member that holds one of several kinds of value whose kinds Kiln cannot list on this game build";
        case TypeKind::Optional: return "an optional member: the generic view does not read it in this release";
        case TypeKind::Configs:
            return "a configuration list: the generic view does not read it; a registry field (items.manaCost and the like) or a data "
                   "pack's config names do";
        default: return "a member of a kind the generic view cannot read";
    }
}

// Unique Kiln names for a list of game names (members of one struct, values of one enum): the first holder keeps a name, a later
// one gets the next free number ("speed", "speed2").
std::vector<std::string> unique_names(const std::vector<std::string>& game, const char* fallback) {
    std::vector<std::string> out;
    std::set<std::string> used;
    for (size_t i = 0; i < game.size(); ++i) {
        std::string n = kiln_name(game[i]);
        if (n.empty()) n = std::string(fallback) + std::to_string(i);
        std::string m = n;
        for (int k = 2; used.count(m); ++k) m = n + std::to_string(k);
        used.insert(m);
        out.push_back(m);
    }
    return out;
}

struct Walk {
    View* v;
    std::map<std::string, std::string> prefix;  // game path of every node -> its Kiln path (alias renames move whole subtrees)
    void add(ViewField f) {
        if (v->fields.size() >= kMaxFields) {
            v->truncated = true;
            return;
        }
        v->fields.push_back(std::move(f));
    }
    static FieldKind leaf_kind(TypeKind k) {
        switch (k) {
            case TypeKind::Bool: return FieldKind::Bool;
            case TypeKind::Int: return FieldKind::Int;
            case TypeKind::Float: return FieldKind::Float;
            case TypeKind::Enum: return FieldKind::Enum;
            case TypeKind::Flags: return FieldKind::Flags;
            case TypeKind::Time: return FieldKind::Time;
            case TypeKind::Guid:
            case TypeKind::Text: return FieldKind::Text;
            case TypeKind::Ref: return FieldKind::Id;
            default: return FieldKind::Unread;
        }
    }
    void values_of(const TypeDesc& t, ViewField* f) {
        f->game_values = t.values;
        f->values = unique_names(t.values, "value");
    }
    void node(const TypeDesc& t, const std::string& kiln, const std::string& game, int depth) {
        if (v->truncated) return;
        prefix[game] = kiln;
        if (depth > kMaxDepth) {
            ViewField f;
            f.path = kiln, f.game = game, f.reason = "nested too deep for the generic view (more than 8 levels)";
            add(std::move(f));
            return;
        }
        if (t.kind == TypeKind::Struct) {
            std::vector<std::string> names;
            for (const auto& [n, _] : t.fields) names.push_back(n);
            const std::vector<std::string> kn = unique_names(names, "member");
            for (size_t i = 0; i < t.fields.size(); ++i) {
                const auto& [n, ft] = t.fields[i];
                if (!ft) continue;
                node(*ft, kiln.empty() ? kn[i] : kiln + "." + kn[i], game.empty() ? n : game + "." + n, depth + 1);
            }
            return;
        }
        ViewField f;
        f.path = kiln, f.game = game;
        if (t.kind == TypeKind::List) {
            f.kind = FieldKind::List;
            const TypeDesc* el = t.element.get();
            if (!el) {
                f.element = FieldKind::Unread, f.reason = unread_reason(TypeKind::Other);
            } else if (el->kind == TypeKind::Struct) {
                f.element = FieldKind::Struct;
            } else if (el->kind == TypeKind::List) {
                f.element = FieldKind::Unread, f.reason = "a list of lists: the generic view does not read it in this release";
            } else if (el->kind == TypeKind::Variant && !el->kinds.empty()) {
                f.element = FieldKind::Variant;  // dev.32 J1d: each element one of its kinds, a kind's fields in its catalog
                for (const auto& [type, hash] : el->kinds) f.kinds.push_back(Kind{"", type, hash});
            } else {
                f.element = leaf_kind(el->kind);
                if (f.element == FieldKind::Unread) f.reason = unread_reason(el->kind);
                if (el->kind == TypeKind::Enum || el->kind == TypeKind::Flags) values_of(*el, &f);
                if (el->kind == TypeKind::Ref) f.ref_type = el->target;
            }
            add(std::move(f));
            if (el && el->kind == TypeKind::Struct) node(*el, kiln + "[]", game + "[]", depth + 1);
            return;
        }
        f.kind = leaf_kind(t.kind);
        f.leaf_member = t.leaf_member;
        if (t.kind == TypeKind::Variant && !t.kinds.empty()) {
            f.kind = FieldKind::Variant;
            for (const auto& [type, hash] : t.kinds) f.kinds.push_back(Kind{"", type, hash});
        }
        if (f.kind == FieldKind::Unread) f.reason = unread_reason(t.kind);
        if (t.kind == TypeKind::Enum || t.kind == TypeKind::Flags) values_of(t, &f);
        if (t.kind == TypeKind::Ref) f.ref_type = t.target;
        add(std::move(f));
    }
};

// game path starts with prefix as a whole node ("a.b" covers "a.b", "a.b.c", "a.b[].c", not "a.bc")
bool under(const std::string& path, const std::string& prefix) {
    if (path.compare(0, prefix.size(), prefix) != 0) return false;
    return path.size() == prefix.size() || path[prefix.size()] == '.' || path[prefix.size()] == '[';
}

// Conversions whose Kiln value is the game's value: the same number or true/false (registrygen HINT_EXACT, KILN124). An enum's
// or flags' Kiln names are the registry's own, so those are covered but not the same value.
constexpr const char* kExactConvs[] = {"int", "float", "bool", "time"};

// dev.32 J1d: a registry row's path matched against a field's member path, bracket by bracket. The field's path is generic
// ("components[keen::ecs::Level].dataStorage[]"; a single variant member's kind "[=keen::X]" is no bracket of the walker's);
// the row's names indices and kinds ("components[keen::ecs::Level#0].dataStorage[2]", "[Level]" by its last name too). true:
// the row maps this field; *at is the field's Kiln path with the row's indices and kinds ("components[level].dataStorage[2]"),
// *whole when the row names the generic row itself (no index; every kind its first, which is what the selector names).
bool cover_match(const ViewField& f, const std::string& row, std::string* at, bool* whole) {
    std::vector<std::string> gt, gb, kt, kb, rt, rb;
    if (!split_brackets(f.game, &gt, &gb) || !split_brackets(f.path, &kt, &kb) || !split_brackets(row, &rt, &rb)) return false;
    if (gb.size() != kb.size()) return false;
    // the field's walker path: single variant kinds left out, the texts around them joined
    std::vector<std::string> wt{gt[0]}, wb;
    std::vector<size_t> of;  // walker bracket -> the field's bracket
    for (size_t i = 0; i < gb.size(); ++i) {
        if (!gb[i].empty() && gb[i][0] == '=') {
            wt.back() += gt[i + 1];
            continue;
        }
        wb.push_back(gb[i]), of.push_back(i), wt.push_back(gt[i + 1]);
    }
    // a row of one element of a list of leaves ("Level.dataStorage[0]"): the list's row with the element's index
    std::string element;
    if (rb.size() == wb.size() + 1 && f.kind == FieldKind::List && f.element != FieldKind::Struct && f.element != FieldKind::Variant &&
        rt.back().empty() && all_digits(rb.back())) {
        element = rb.back();
        rb.pop_back(), rt.pop_back();
    }
    // a leaf that is a struct of one scalar is named by its member in a row ("shape.radius" for the leaf "shape")
    if (!f.leaf_member.empty() && element.empty() && wt.size() == rt.size() && !wt.empty() && rt.back() == wt.back() + "." + f.leaf_member)
        rt.back() = wt.back();
    if (wb.size() != rb.size() || wt != rt) return false;
    *whole = element.empty();
    for (size_t j = 0; j < wb.size(); ++j) {
        const std::string& want = wb[j];
        const std::string& got = rb[j];
        std::string& k = kb[of[j]];
        if (want.empty()) {  // a list: the row's index, or every element (an array registry's "[]")
            if (got.empty()) continue;
            if (!all_digits(got)) return false;
            k = got, *whole = false;
            continue;
        }
        std::string name;
        uint32_t nth = 0;
        if (!kind_selector(got, &name, &nth)) return false;
        const bool same = name.find("::") != std::string::npos ? lower_text(name) == lower_text(want) : lower_text(name) == lower_text(brief_of(want));
        if (!same) return false;
        if (nth) k += "#" + std::to_string(nth), *whole = false;
    }
    *at = join_brackets(kt, kb) + (element.empty() ? "" : "[" + element + "]");
    return true;
}

// A template's row path from its root (the walker's Root::Template form: a first segment that is no member of the template is a
// component by its last name, "#k" for the k-th) as the member path the view's fields have ("components[Level#0].dataStorage[0]").
std::string row_path(const View& root, const std::string& path) {
    if (root.type != "keen::ecs::TemplateResource") return path;
    const size_t end = path.find_first_of(".[");
    const std::string first = path.substr(0, end);
    for (const ViewField& f : root.fields) {
        const size_t fe = f.game.find_first_of(".[");
        if (f.game.substr(0, fe) == first) return path;  // a member of the template itself
    }
    return "components[" + first + "]" + (end == std::string::npos ? "" : path.substr(end));
}

// review of J1d: a registry's entries are a view's entries (an edit through the view is that entry's edit) when the registry's ids
// are the view's: a resource registry of the view's type that names entries as the view does (its name member, the resource's own
// GUID, the view's unnamed form) over every resource of the type, or one keyed by the templates (impacts, creatures and storage
// take the id of Kiln's table of every template, which follows the same rule). Another registry over the type has ids of its own
// (items: clash suffixes from objectId, its own unnamed form and pins; abilities: named by their first sub-sequence; drops: by the
// templates that use them), so one id can name different entries in the two: its rows are no entries of the view.
// Kiln's table of every template (the registries' built-in "templates" source, model.cpp builtin()): impacts, creatures and storage
// are keyed by it, and the build record pins its ids under "templates|<guid>"
const map::EntrySource& templates_source() {
    static const map::EntrySource s = [] {
        map::EntrySource t;
        t.kind = map::EntryKind::Resource, t.resource_type = "keen::ecs::TemplateResource", t.name = "name", t.unnamed = "template_%.8s";
        return t;
    }();
    return s;
}
bool same_ids(const View& v, const map::EntrySource& s) {
    if (v.stable || s.kind != map::EntryKind::Resource || s.resource_type != v.type) return false;
    if (s.name != v.name_member || !s.guid.empty() || !s.name_from.empty() || !s.key_member.empty()) return false;
    if (s.unnamed != lower_text(v.name) + "_%.8s") return false;
    if (s.key == "templates") return v.type == "keen::ecs::TemplateResource";
    return s.key.empty() && s.with_component.empty();
}

// A member several rows name: the row that maps it one to one first, then a row whose own member it is (its first path), and
// only then a row that reads it as one input of a formula (itemLevelRange.minLevel is items.levels.min; the armor and power
// formulas only read it). Ties: registry, then field, in name order. A row that maps one element of a field (an index, a kind's
// k-th: dev.32 J1d) is one of the field's covers; a row of one configuration (impactConfig) names a config in a list the view
// does not read, not the list.
void cover(std::vector<ViewField>* fields, const View& root, const map::RegMap* rm) {
    if (!rm) return;
    std::vector<int> rank(fields->size(), 3);
    std::vector<std::map<std::string, int>> cover_rank(fields->size());
    for (const auto& [reg, m] : rm->registries) {
        // where the registry's row paths start in this type: its root, or the element of the array member holding its entries;
        // an "arrays" registry (randomLoot) has one such array per source, each of its own resource type (review-int)
        std::string base;
        bool here = false;
        if (m.entries.kind == map::EntryKind::Arrays) {
            for (const map::EntrySource& src : m.entries.sources)
                if (src.resource_type == root.type && !src.array.empty()) base = src.array + "[].", here = true;
        } else if (m.entries.resource_type == root.type) {
            base = m.entries.kind == map::EntryKind::Array ? m.entries.array + "[]." : "", here = true;
        }
        if (!here) continue;
        // the registry's entries are the view's: an edit of an entry's field through the view is that entry's edit (dev.32 J1d), when
        // its ids are the view's (review of J1d)
        const bool entry = same_ids(root, m.entries);
        for (const auto& [field, row] : m.rows) {
            if (field.find("[]") != std::string::npos) continue;  // element rows: their paths are from the list's element
            if (!row.config.empty()) continue;
            const bool exact = row.paths.size() == 1 && std::find(std::begin(kExactConvs), std::end(kExactConvs), row.conv) != std::end(kExactConvs);
            for (size_t k = 0; k < row.paths.size(); ++k) {
                const int r = exact ? 0 : k == 0 ? 1 : 2;
                const std::string path = row_path(root, base + row.paths[k]);
                for (size_t i = 0; i < fields->size(); ++i) {
                    ViewField& f = (*fields)[i];
                    std::string at;
                    bool whole = false;
                    if (!cover_match(f, path, &at, &whole)) continue;
                    if (whole) {
                        if (r >= rank[i]) continue;
                        f.covered_by = reg + "." + field, f.exact = exact, f.entry = entry, rank[i] = r;
                        continue;
                    }
                    const auto had = cover_rank[i].find(at);
                    if (had != cover_rank[i].end() && had->second <= r) continue;
                    cover_rank[i][at] = r;
                    auto it = std::find_if(f.covers.begin(), f.covers.end(), [&](const Cover& c) { return c.at == at; });
                    if (it == f.covers.end()) f.covers.push_back(Cover{at, "", false, false}), it = f.covers.end() - 1;
                    it->by = reg + "." + field, it->exact = exact, it->entry = entry;
                }
            }
        }
    }
}

// dev.32 J1d: the Kiln names of a variant field's kinds, as the catalog names views: the alias table's pins first (a pinned kind
// whose type this build lacks stays held, refused); a name one type alone derives (its last name, lower camel case) is its; a
// name two or more derive is none of theirs (each gets its namespaced form where only it derives that, else "<name>_<8 hex of its
// type hash>") and is refused naming them, so a game update that adds a type of the same last name never moves a name silently.
void name_kinds(ViewField* f, const std::string& view, const Aliases& aliases) {
    if (f->kinds.empty()) return;
    std::map<std::string, std::string> names;  // type -> Kiln name
    std::set<std::string> taken;
    const std::string place = view + "." + f->path;
    if (const auto v = aliases.kinds.find(view); v != aliases.kinds.end())
        if (const auto p = v->second.find(f->path); p != v->second.end())
            for (const auto& [kind, type] : p->second) {
                taken.insert(kind);
                if (std::any_of(f->kinds.begin(), f->kinds.end(), [&](const Kind& k) { return k.type == type; }) && !names.count(type))
                    names[type] = kind;
                else
                    f->kinds_refused[kind] = place + "[" + kind + "]: its game data is not on this game build (a Kiln update is needed)";
            }
    std::map<std::string, std::vector<const Kind*>> by_plain;
    std::map<std::string, size_t> namespaced_count;
    const auto namespaced = [](const std::string& type) {
        std::string q = type.substr(0, type.find('<')), joined;
        for (size_t start = 0;;) {
            const size_t c = q.find("::", start);
            const std::string part = q.substr(start, c == std::string::npos ? std::string::npos : c - start);
            if (c == std::string::npos) return kiln_name(joined + part);
            if (part != "keen" && !part.empty()) joined += part + "_";
            start = c + 2;
        }
    };
    for (const Kind& k : f->kinds) {
        if (names.count(k.type)) continue;
        std::string n = kiln_name(brief_of(k.type));
        if (n.empty()) n = "kind";
        by_plain[n].push_back(&k);
        const std::string ns = namespaced(k.type);
        if (!ns.empty() && ns != n) ++namespaced_count[ns];
    }
    for (const auto& [n, ks] : by_plain)
        if (ks.size() == 1 && !taken.count(n)) names[ks[0]->type] = n, taken.insert(n);
    for (const auto& [n, ks] : by_plain) {
        if (ks.size() == 1 && names.count(ks[0]->type)) continue;
        std::string list;
        for (const Kind* k : ks) {
            const std::string ns = namespaced(k->type);
            std::string m = !ns.empty() && ns != n && namespaced_count[ns] == 1 && !taken.count(ns) && !by_plain.count(ns) ? ns : n + "_" + hex8(k->hash);
            for (int i = 2; taken.count(m); ++i) m = n + "_" + hex8(k->hash) + "_" + std::to_string(i);
            names[k->type] = m, taken.insert(m);
            list += (list.empty() ? "" : ", ") + m;
        }
        if (ks.size() > 1 && !f->kinds_refused.count(n))
            f->kinds_refused[n] = place + "[" + n + "] names more than one kind of value on this game build (" + list + "): name one of those";
    }
    for (Kind& k : f->kinds) k.name = names[k.type];
    std::sort(f->kinds.begin(), f->kinds.end(), [](const Kind& a, const Kind& b) { return a.name < b.name; });
}

// The catalog a Kiln path's rows belong to: the part up to its last kind selector ("components[lifeTime]"), "" for the view's own.
std::string catalog_of(const std::string& kiln_path) {
    std::vector<std::string> texts, brackets;
    if (!split_brackets(kiln_path, &texts, &brackets)) return "";
    size_t last = brackets.size();
    for (size_t i = 0; i < brackets.size(); ++i)
        if (!brackets[i].empty() && !all_digits(brackets[i])) last = i;
    if (last == brackets.size()) return "";
    texts.resize(last + 1), brackets.resize(last + 1);
    std::string out;
    for (size_t i = 0; i <= last; ++i) out += texts[i] + "[" + brackets[i] + "]";
    return out;
}

FieldKind kind_of(FieldType t) {
    switch (t) {
        case FieldType::Int: return FieldKind::Int;
        case FieldType::Float: return FieldKind::Float;
        case FieldType::Bool: return FieldKind::Bool;
        case FieldType::Enum: return FieldKind::Enum;
        case FieldType::Id: return FieldKind::Id;
        case FieldType::List: return FieldKind::List;
        case FieldType::Flags: return FieldKind::Flags;
        case FieldType::Struct: return FieldKind::Struct;
        case FieldType::Map: return FieldKind::Struct;  // dev.32 R2d: a raw map reads as an object of its keys' cells
    }
    return FieldKind::Unread;
}

View stable_view(const RegistrySpec& r) {
    View v;
    v.name = r.name;
    v.stable = true;
    for (const auto& [path, spec] : r.fields) {
        ViewField f;
        f.path = path;
        f.kind = kind_of(spec.type);
        f.element = spec.type == FieldType::List ? kind_of(spec.element) : f.kind;
        f.values = spec.enum_values;
        f.ref = spec.ref;
        f.read_only = spec.read_only;
        f.map = spec.type == FieldType::Map;
        v.fields.push_back(std::move(f));
    }
    return v;
}

std::string id_name(const std::string& view) { return lower_text(view); }

}  // namespace

bool load_aliases(const json& doc, Aliases* out, std::vector<std::string>* errs) {
    *out = Aliases{};
    if (!doc.is_object() || !doc.contains("views") || doc["views"] != 1) {
        errs->push_back("regmap/views.json: \"views\" is not 1");
        return false;
    }
    bool ok = true;
    const auto rows = [&](const char* key, std::map<std::string, std::map<std::string, std::string>>* to) {
        if (!doc.contains(key)) return;
        if (!doc[key].is_object()) return errs->push_back(std::string("regmap/views.json: \"") + key + "\" is not an object"), void(ok = false);
        for (const auto& [view, fields] : doc[key].items()) {
            if (!fields.is_object()) {
                errs->push_back(std::string("regmap/views.json: ") + key + "." + view + " is not an object");
                ok = false;
                continue;
            }
            for (const auto& [field, value] : fields.items()) {
                if (!valid_path(field) || !value.is_string() || value.get<std::string>().empty()) {
                    errs->push_back(std::string("regmap/views.json: ") + key + "." + view + "." + field + " is not a Kiln field with a text value");
                    ok = false;
                    continue;
                }
                (*to)[view][field] = value.get<std::string>();
            }
        }
    };
    if (doc.contains("types")) {
        if (!doc["types"].is_object()) errs->push_back("regmap/views.json: \"types\" is not an object"), ok = false;
        else
            for (const auto& [view, type] : doc["types"].items()) {
                if (type.is_string() && !type.get<std::string>().empty()) out->types[view] = type.get<std::string>();
                else errs->push_back("regmap/views.json: types." + view + " is not a type"), ok = false;
            }
    }
    rows("fields", &out->fields);
    rows("removed", &out->removed);
    if (doc.contains("values")) {
        const json& vs = doc["values"];
        if (!vs.is_object()) errs->push_back("regmap/views.json: \"values\" is not an object"), ok = false;
        else
            for (const auto& [view, fields] : vs.items()) {
                if (!fields.is_object()) {
                    errs->push_back("regmap/views.json: values." + view + " is not an object"), ok = false;
                    continue;
                }
                for (const auto& [field, names] : fields.items()) {
                    const std::string where = "regmap/views.json: values." + view + "." + field;
                    if (!valid_path(field) || !names.is_object()) {
                        errs->push_back(where + " is not a Kiln field with its values"), ok = false;
                        continue;
                    }
                    std::set<std::string> games;
                    for (const auto& [kiln, game] : names.items()) {
                        if (kiln.empty() || kiln_name(kiln) != kiln || !game.is_string() || game.get<std::string>().empty()) {
                            errs->push_back(where + "." + kiln + " is not a Kiln value name with the game's value"), ok = false;
                            continue;
                        }
                        if (!games.insert(game.get<std::string>()).second) {
                            errs->push_back(where + ": two Kiln names for one value of the game"), ok = false;
                            continue;
                        }
                        out->values[view][field][kiln] = game.get<std::string>();
                    }
                }
            }
    }
    // dev.32 J1d: {"kinds": {"<view>": {"<variant field>": {"<kiln kind>": "<qualified type>"}}}}
    if (doc.contains("kinds")) {
        const json& ks = doc["kinds"];
        if (!ks.is_object()) errs->push_back("regmap/views.json: \"kinds\" is not an object"), ok = false;
        else
            for (const auto& [view, fields] : ks.items()) {
                if (!fields.is_object()) {
                    errs->push_back("regmap/views.json: kinds." + view + " is not an object"), ok = false;
                    continue;
                }
                for (const auto& [field, kinds] : fields.items()) {
                    const std::string where = "regmap/views.json: kinds." + view + "." + field;
                    if (!valid_path(field) || !kinds.is_object()) {
                        errs->push_back(where + " is not a Kiln field with its kinds"), ok = false;
                        continue;
                    }
                    std::set<std::string> types;
                    for (const auto& [kind, type] : kinds.items()) {
                        if (!is_kind_name(kind) || !type.is_string() || type.get<std::string>().empty()) {
                            errs->push_back(where + "." + kind + " is not a Kiln kind name with the game's type"), ok = false;
                            continue;
                        }
                        if (!types.insert(type.get<std::string>()).second) {
                            errs->push_back(where + ": two Kiln names for one kind of the game"), ok = false;
                            continue;
                        }
                        out->kinds[view][field][kind] = type.get<std::string>();
                    }
                }
            }
    }
    if (doc.contains("ids") && doc["ids"].is_object()) {
        const json& ids = doc["ids"];
        for (const char* key : {"pinned", "removed"})
            if (ids.contains(key) && ids[key].is_object())
                for (const auto& [k, v] : ids[key].items())
                    if (v.is_string()) (std::string(key) == "pinned" ? out->ids.pinned : out->ids.removed)[lower_text(k)] = v.get<std::string>();
    }
    return ok;
}

std::string kiln_name(const std::string& game) {
    std::string s = game;
    if (s.size() > 2 && (s[0] == 'm' || s[0] == 'M') && s[1] == '_') s = s.substr(2);
    std::string out;
    bool up = false;
    for (char c : s) {
        if (!alnum(c)) {
            up = !out.empty();
            continue;
        }
        if (out.empty()) out += static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
        else out += up ? static_cast<char>(std::toupper(static_cast<unsigned char>(c))) : c;
        up = false;
    }
    if (!out.empty() && std::isdigit(static_cast<unsigned char>(out[0]))) out = "n" + out;
    return out;
}

std::string view_name(const std::string& qualified, bool namespaced) {
    std::string q = qualified;
    const size_t lt = q.find('<');
    if (lt != std::string::npos) q = q.substr(0, lt);
    std::vector<std::string> parts;
    for (size_t start = 0;;) {
        const size_t c = q.find("::", start);
        parts.push_back(q.substr(start, c == std::string::npos ? std::string::npos : c - start));
        if (c == std::string::npos) break;
        start = c + 2;
    }
    std::string base = parts.back();
    if (base.size() > 8 && base.compare(base.size() - 8, 8, "Resource") == 0) base.resize(base.size() - 8);
    std::string joined;
    if (namespaced)
        for (size_t i = 0; i + 1 < parts.size(); ++i)
            if (parts[i] != "keen" && !parts[i].empty()) joined += parts[i] + "_";
    return kiln_name(joined + base);
}

const char* kind_name(FieldKind k) {
    switch (k) {
        case FieldKind::Int: return "int";
        case FieldKind::Float: return "float";
        case FieldKind::Bool: return "bool";
        case FieldKind::Enum: return "enum";
        case FieldKind::Flags: return "flags";
        case FieldKind::Time: return "time";
        case FieldKind::Id: return "id";
        case FieldKind::Text: return "text";
        case FieldKind::List: return "list";
        case FieldKind::Struct: return "struct";
        case FieldKind::Unread: return "unread";
        case FieldKind::Variant: return "variant";
    }
    return "unread";
}

const ViewField* View::field(const std::string& kiln_path) const {
    if (std::string map, key; map_key_of(kiln_path, &map, &key)) {
        for (const ViewField& f : fields)
            if (f.path == map && f.map) return &f;
        return nullptr;
    }
    const std::string p = kiln_path.find('[') == std::string::npos ? kiln_path : generic_path(kiln_path);
    for (const ViewField& f : fields)
        if (f.path == p) return &f;
    return nullptr;
}

namespace {

// The alias table's rows of one catalog (the view's own: prefix ""; a kind's: "components[lifeTime]", dev.32 J1d) over its
// derived fields: renames, removals, one name per field, value pins; then the kinds' names.
void finish(std::vector<ViewField>* fields, const std::map<std::string, std::string>& walked, const std::string& name,
            const std::string& prefix, const Aliases& aliases) {
    std::vector<ViewField>& fs = *fields;
    // the alias table: a pinned Kiln name follows its member (and moves the member's subtree), whatever the member is called now
    std::set<size_t> owned;  // fields whose name the alias table gives: they keep it
    const auto pins = aliases.fields.find(name);
    if (pins != aliases.fields.end()) {
        for (const auto& [kiln, game] : pins->second) {
            if (catalog_of(kiln) != prefix) continue;
            const auto from = walked.find(game);
            if (from == walked.end()) {
                ViewField f;
                f.path = kiln, f.game = game;
                f.reason = name + "." + kiln + " has no member on this game build (a Kiln update is needed)";
                owned.insert(fs.size());
                fs.push_back(std::move(f));
                continue;
            }
            const std::string old = from->second;
            for (size_t i = 0; i < fs.size(); ++i)
                if (!owned.count(i) && under(fs[i].game, game)) fs[i].path = kiln + fs[i].path.substr(old.size()), owned.insert(i);
        }
    }
    // a member a build removed: its Kiln name stays refused and is never given to another member
    const auto gone = aliases.removed.find(name);
    if (gone != aliases.removed.end())
        for (const auto& [kiln, build] : gone->second) {
            if (catalog_of(kiln) != prefix) continue;
            ViewField f;
            f.path = kiln, f.removed = true;
            f.reason = name + "." + kiln + " was removed by game build " + build;
            owned.insert(fs.size());
            fs.push_back(std::move(f));
        }
    // one name per field: an owned name holds; a derived field that has one already taken gets the next number
    std::set<std::string> used;
    for (size_t i : owned) used.insert(fs[i].path);
    for (size_t i = 0; i < fs.size(); ++i) {
        if (owned.count(i)) continue;
        ViewField& f = fs[i];
        std::string m = f.path;
        for (int k = 2; used.count(m); ++k) m = f.path + std::to_string(k);
        f.path = m;
        used.insert(m);
    }
    // the alias table's values: a pinned Kiln value name follows the game's value it names; every other value keeps its derived
    // name unless a pinned one holds it (then the next number), and a pinned name this build has no value for is held anyway
    const auto vpins = aliases.values.find(name);
    if (vpins != aliases.values.end())
        for (ViewField& f : fs) {
            const auto pins_of = vpins->second.find(f.path);
            if (pins_of == vpins->second.end() || f.game_values.empty()) continue;
            std::vector<bool> pinned(f.values.size(), false);
            std::set<std::string> taken;
            for (const auto& [kiln, game] : pins_of->second) {
                taken.insert(kiln);
                for (size_t i = 0; i < f.game_values.size() && i < f.values.size(); ++i)
                    if (f.game_values[i] == game) f.values[i] = kiln, pinned[i] = true;
            }
            for (size_t i = 0; i < f.values.size(); ++i) {
                if (pinned[i]) continue;
                const std::string base = f.values[i];
                std::string m = base;
                for (int k = 2; taken.count(m); ++k) m = base + std::to_string(k);
                f.values[i] = m;
                taken.insert(m);
            }
        }
    for (ViewField& f : fs) name_kinds(&f, name, aliases);
}

}  // namespace

View derive(const TypeDesc& root, const std::string& name, const Aliases& aliases, const map::RegMap* rm) {
    View v;
    v.name = name;
    v.type = root.name;
    v.type_hash = root.hash;
    for (const auto& [n, t] : root.fields)
        if (t && t->kind == TypeKind::Text && (n == "debugName" || (n == "name" && v.name_member.empty()))) v.name_member = n;
    Walk w{&v, {}};
    w.node(root, "", "", 0);
    finish(&v.fields, w.prefix, name, "", aliases);
    cover(&v.fields, v, rm);
    return v;
}

KindView derive_kind(const View& v, const ViewField& variant, const Kind& k, const TypeDesc& t, const Aliases& aliases, const map::RegMap* rm) {
    KindView kv;
    kv.view = v.name;
    kv.field = variant.path;
    kv.kind = k;
    kv.prefix = variant.path + "[" + k.name + "]";
    // a list's element of the kind is the walker's "[<type>#k]"; one member holding it is its own path, the kind a check ("=")
    kv.game_prefix = variant.game + (variant.kind == FieldKind::Variant ? "[=" : "[") + k.type + "]";
    View tmp;
    tmp.name = v.name, tmp.type = v.type;
    Walk w{&tmp, {}};
    if (t.kind == TypeKind::Struct) w.node(t, kv.prefix, kv.game_prefix, 1);
    finish(&tmp.fields, w.prefix, v.name, kv.prefix, aliases);
    cover(&tmp.fields, v, rm);
    kv.fields = std::move(tmp.fields);
    kv.truncated = tmp.truncated;
    return kv;
}

const ViewField* KindView::field_at(const std::string& kiln_generic) const {
    for (const ViewField& f : fields)
        if (f.path == kiln_generic) return &f;
    return nullptr;
}

const Kind* ViewField::kind_named(const std::string& name) const {
    for (const Kind& k : kinds)
        if (k.name == name) return &k;
    return nullptr;
}
const Kind* ViewField::kind_typed(const std::string& type) const {
    for (const Kind& k : kinds)
        if (k.type == type) return &k;
    return nullptr;
}

std::string kind_generic(const std::string& kiln_path) {
    std::vector<std::string> texts, brackets;
    if (!split_brackets(kiln_path, &texts, &brackets)) return kiln_path;
    for (std::string& b : brackets) {
        if (all_digits(b)) b.clear();
        else b = b.substr(0, b.find('#'));
    }
    return join_brackets(texts, brackets);
}

bool kind_selector_of(const std::string& selector, std::string* name, uint32_t* nth) { return kind_selector(selector, name, nth); }

bool last_kind(const std::string& generic, std::string* variant, std::string* kind, std::string* rest) {
    std::vector<std::string> texts, brackets;
    if (!split_brackets(generic, &texts, &brackets)) return false;
    size_t last = brackets.size();
    for (size_t i = 0; i < brackets.size(); ++i)
        if (!brackets[i].empty()) last = i;
    if (last == brackets.size()) return false;
    std::string v;
    for (size_t i = 0; i < last; ++i) v += texts[i] + "[" + brackets[i] + "]";
    *variant = v + texts[last];
    *kind = brackets[last];
    std::string r;
    for (size_t i = last + 1; i < texts.size(); ++i) r += texts[i] + (i < brackets.size() ? "[" + brackets[i] + "]" : "");
    *rest = !r.empty() && r[0] == '.' ? r.substr(1) : r;
    return true;
}

std::optional<std::string> concrete_game_path(const std::string& view, const ViewField& f, const std::string& kiln_path,
                                              std::vector<TypeCheck>* checks, std::string* why) {
    std::vector<std::string> kt, kb, gt, gb;
    if (!split_brackets(kiln_path, &kt, &kb) || !split_brackets(f.game, &gt, &gb))
        return *why = view + "." + kiln_path + ": an unclosed bracket", std::nullopt;
    if (kb.size() != gb.size()) return *why = view + " has no field " + kind_generic(kiln_path) + " on this game build", std::nullopt;
    std::string out = gt[0];
    for (size_t i = 0; i < gb.size(); ++i) {
        const std::string& k = kb[i];
        const std::string& g = gb[i];
        if (g.empty()) {  // a list: an index (none: the generic row itself is not one element)
            if (!all_digits(k))
                return *why = view + "." + kiln_path + ": an index is a whole number in brackets (" + view + ".list[2].field)", std::nullopt;
            out += "[" + k + "]";
        } else {
            std::string name;
            uint32_t nth = 0;
            if (!kind_selector(k, &name, &nth))
                return *why = view + "." + kiln_path + ": a kind is named by its Kiln name, the k-th one with #k (components[lifeTime#1])", std::nullopt;
            if (g[0] == '=') {  // one member holding the kind: the member is read, its kind checked
                if (nth) return *why = view + "." + kiln_path + ": one member holds one value; #" + std::to_string(nth) + " names none", std::nullopt;
                checks->push_back(TypeCheck{out, g.substr(1)});
            } else {
                out += "[" + g + "#" + std::to_string(nth) + "]";
            }
        }
        out += gt[i + 1];
    }
    return out;
}

const View* Catalog::find(const std::string& name) const {
    const auto it = by_name.find(name);
    return it == by_name.end() ? nullptr : &views[it->second];
}

std::string Catalog::why_not(const std::string& name) const {
    const auto it = refused.find(name);
    return it == refused.end() ? std::string() : it->second;
}

Catalog catalog(const Schema& schema, const std::vector<TypeDesc>& types, const Aliases& aliases, const map::RegMap* rm) {
    Catalog c;
    std::set<std::string> taken;
    for (const auto& [name, r] : schema.registries) {
        c.by_name[name] = c.views.size();
        c.views.push_back(stable_view(r));
        taken.insert(name);
    }
    std::vector<const TypeDesc*> order;
    for (const TypeDesc& t : types) order.push_back(&t);
    std::sort(order.begin(), order.end(), [](const TypeDesc* a, const TypeDesc* b) { return a->name < b->name; });
    std::map<std::string, std::string> names;  // type -> view
    std::map<std::string, std::string> holder;  // a name -> who holds it ("registry", "alias table")
    for (const std::string& r : taken) holder[r] = "registry";
    // the alias table's names first: a pinned name is its type's, and stays held when this build lacks that type (dev.32 J1b)
    for (const auto& [view, type] : aliases.types) {
        if (taken.count(view)) {
            c.notes.push_back("the alias table names " + view + ", a registry's name, for an advanced view: the row is not used");
            continue;
        }
        if (std::any_of(order.begin(), order.end(), [&](const TypeDesc* t) { return t->name == type; })) {
            if (names.count(type)) {
                c.notes.push_back("the alias table names one kind of game data twice (" + names[type] + ", " + view + "): " + view + " is not used");
                continue;
            }
            names[type] = view;
        } else {
            c.refused[view] = view + ": its game data is not on this game build (a Kiln update is needed)";
        }
        taken.insert(view), holder[view] = "alias table";
    }
    // the derived names: a name one type alone derives is that type's; a name two or more derive is none of theirs (a later build
    // that adds a type of the same short name never moves a name to another type silently), and is refused naming them
    std::map<std::string, std::vector<const TypeDesc*>> by_plain;
    std::map<std::string, size_t> namespaced_count;  // how many unnamed types derive each namespaced form
    for (const TypeDesc* t : order) {
        if (names.count(t->name)) continue;
        std::string n = view_name(t->name);
        if (n.empty()) n = "type";
        by_plain[n].push_back(t);
        const std::string ns = view_name(t->name, true);
        if (!ns.empty() && ns != n) ++namespaced_count[ns];
    }
    std::set<std::string> contested;
    for (const auto& [n, ts] : by_plain)
        if (ts.size() > 1 && !taken.count(n)) contested.insert(n);
    for (const auto& [n, ts] : by_plain)
        if (ts.size() == 1 && !taken.count(n)) names[ts[0]->name] = n, taken.insert(n);
    // the others: the namespaced form where exactly one type derives it and nothing holds it, else "<name>_<type hash>"
    for (const auto& [n, ts] : by_plain) {
        if (ts.size() == 1 && names.count(ts[0]->name)) continue;
        Catalog::Collision col;
        col.name = n;
        col.holder = holder.count(n) ? holder[n] : "";
        for (const TypeDesc* t : ts) {
            const std::string ns = view_name(t->name, true);
            std::string m = !ns.empty() && ns != n && namespaced_count[ns] == 1 && !taken.count(ns) && !by_plain.count(ns) ? ns
                                                                                                                        : n + "_" + hex8(t->hash);
            for (int k = 2; taken.count(m); ++k) m = n + "_" + hex8(t->hash) + "_" + std::to_string(k);
            names[t->name] = m;
            taken.insert(m);
            col.views.push_back(m);
        }
        if (contested.count(n)) {
            std::string list;
            for (const std::string& v : col.views) list += (list.empty() ? "" : ", ") + v;
            c.refused[n] = n + " names more than one kind of game data on this game build (" + list + "): name one of those";
        }
        c.collisions.push_back(std::move(col));
    }
    std::vector<std::pair<std::string, const TypeDesc*>> advanced;
    for (const TypeDesc* t : order) advanced.emplace_back(names[t->name], t);
    std::sort(advanced.begin(), advanced.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
    for (const auto& [n, t] : advanced) {
        c.by_name[n] = c.views.size();
        c.by_type[t->name] = n;
        c.views.push_back(derive(*t, n, aliases, rm));
    }
    for (View& v : c.views) {
        if (v.stable) {
            // dev.32 J1d: a resource registry's entries are the entries of its type's advanced view (impacts: templates)
            if (!rm) continue;
            const auto reg = rm->registries.find(v.name);
            if (reg != rm->registries.end() && reg->second.entries.kind == map::EntryKind::Resource)
                if (const auto it = c.by_type.find(reg->second.entries.resource_type); it != c.by_type.end())
                    if (const View* a = c.find(it->second); a && same_ids(*a, reg->second.entries)) v.entry_view = it->second;  // review of J1d
            continue;
        }
        for (ViewField& f : v.fields)
            if (!f.ref_type.empty()) {
                const auto it = c.by_type.find(f.ref_type);
                f.ref = it == c.by_type.end() ? "" : it->second;
            }
        mark_writable(&v.fields, schema);
        // review of J1d: the registry whose pins name this view's ids (one table, view_pins): Kiln's table of every template for the
        // template view, else a registry whose ids are the view's
        if (same_ids(v, templates_source())) {
            v.id_registry = "templates";
        } else if (rm) {
            for (const auto& [name, m] : rm->registries)
                if (m.entries.key.empty() && same_ids(v, m.entries)) {
                    v.id_registry = name;
                    break;
                }
        }
    }
    return c;
}

void mark_writable(std::vector<ViewField>* fields, const Schema& schema) {
    const auto takes = [&](const std::string& qualified) {
        const size_t dot = qualified.find('.');
        if (dot == std::string::npos) return false;
        const auto r = schema.registries.find(qualified.substr(0, dot));
        if (r == schema.registries.end()) return false;
        const auto f = r->second.fields.find(qualified.substr(dot + 1));
        return f != r->second.fields.end() && !f->second.read_only;
    };
    for (ViewField& f : *fields) {
        if (f.covered_by.empty() || f.kind == FieldKind::List || f.variant()) f.read_only = true;
        else f.read_only = !(f.exact && f.entry && takes(f.covered_by));
        for (Cover& c : f.covers) c.writable = c.exact && c.entry && takes(c.by);
    }
}

// fix-views-perf: what one read's conversions find once (Conv, views.h)
struct Conv::Impl {
    struct Member {
        const ViewField* f = nullptr;
        std::string key;                // the member's Kiln key in the element's object ("transform.positionX0")
        std::vector<std::string> segs;  // its member path below the element, by segment
    };
    // (the rows, the element's Kiln prefix) -> the element's member rows, in row order
    std::map<std::pair<const std::vector<ViewField>*, std::string>, std::vector<Member>> rows;
    std::unordered_map<const ViewField*, std::unordered_map<std::string, const Kind*>> kinds;  // a variant field's kinds by type
    std::map<const Kind*, const KindView*> catalogs;                                     // ... and their catalogs
    std::unordered_map<const ViewField*, const std::vector<Member>*> lists;               // a list of structs' element rows (by its row)

    // the rows below kiln_prefix / game_prefix that an element's object holds: a member the view can read, no element rows of
    // its own (a list's elements are their own rows)
    const std::vector<Member>& members(const std::vector<ViewField>& fields, const std::string& kiln_prefix, const std::string& game_prefix) {
        auto [it, fresh] = rows.try_emplace({&fields, kiln_prefix});
        if (!fresh) return it->second;
        for (const ViewField& f : fields) {
            if (f.path.compare(0, kiln_prefix.size(), kiln_prefix) != 0 || f.game.compare(0, game_prefix.size(), game_prefix) != 0) continue;
            std::string krest = f.path.substr(kiln_prefix.size()), grest = f.game.substr(game_prefix.size());
            if (krest.find('[') != std::string::npos || grest.find('[') != std::string::npos) continue;  // an element's own rows
            if (f.removed || f.kind == FieldKind::Unread || (f.kind == FieldKind::List && f.element == FieldKind::Unread)) continue;
            Member m;
            m.f = &f, m.key = std::move(krest);
            for (size_t start = 0;;) {
                const size_t dot = grest.find('.', start);
                m.segs.push_back(grest.substr(start, dot == std::string::npos ? std::string::npos : dot - start));
                if (dot == std::string::npos) break;
                start = dot + 1;
            }
            it->second.push_back(std::move(m));
        }
        return it->second;
    }
    // the element rows of a list of structs f (Codex R4-02: a list read one element at a time finds them once, not per element)
    const std::vector<Member>& list_members(const std::vector<ViewField>& fields, const ViewField& f) {
        auto [it, fresh] = lists.try_emplace(&f, nullptr);
        if (fresh) it->second = &members(fields, f.path + "[].", f.game + "[].");
        return *it->second;
    }
    const Kind* kind_typed(const ViewField& f, const std::string& type) {
        auto [it, fresh] = kinds.try_emplace(&f);
        if (fresh) {
            it->second.reserve(f.kinds.size());
            for (const Kind& k : f.kinds) it->second.emplace(k.type, &k);  // the first of a type, as ViewField::kind_typed
        }
        const auto k = it->second.find(type);
        return k == it->second.end() ? nullptr : k->second;
    }
};

Conv::Conv() : impl_(std::make_unique<Impl>()) {}
Conv::~Conv() = default;

const Kind* kind_typed(Conv* conv, const ViewField& f, const std::string& type) { return conv->impl()->kind_typed(f, type); }

namespace {

using CI = Conv::Impl;

std::optional<json> scalar(const std::string& view, const ViewField& f, FieldKind k, const json& g, const RefFn& refs, std::string* why) {
    const auto place = [&] { return view + "." + f.path; };  // named only when the value is refused
    switch (k) {
        case FieldKind::Int:
            if (g.is_number_integer() || g.is_number_unsigned()) return g;
            if (g.is_boolean()) return json(g.get<bool>() ? 1 : 0);
            break;
        case FieldKind::Float:
        case FieldKind::Time:
            if (g.is_number()) return json(g.get<double>());
            break;
        case FieldKind::Bool:
            if (g.is_boolean()) return g;
            if (g.is_number_integer() || g.is_number_unsigned()) return json(g.get<int64_t>() != 0);
            break;
        case FieldKind::Enum:
            if (g.is_string()) {
                const std::string& s = g.get_ref<const std::string&>();
                for (size_t i = 0; i < f.game_values.size() && i < f.values.size(); ++i)
                    if (f.game_values[i] == s) return json(f.values[i]);
                return *why = place() + ": the game holds a value Kiln has no name for on this build", std::nullopt;
            }
            if (g.is_number()) return *why = place() + ": the game holds a value Kiln has no name for on this build", std::nullopt;
            break;
        case FieldKind::Flags: {
            json a = json::array();
            if (!g.is_array()) break;
            for (const json& x : g) {
                bool found = false;
                if (x.is_string())
                    for (size_t i = 0; i < f.game_values.size() && i < f.values.size(); ++i)
                        if (f.game_values[i] == x.get_ref<const std::string&>()) a.push_back(f.values[i]), found = true;
                if (!found) return *why = place() + ": the game holds a flag Kiln has no name for on this build", std::nullopt;
            }
            return a;
        }
        case FieldKind::Id:
            if (g.is_string()) {
                const std::string& s = g.get_ref<const std::string&>();
                if (s == "none" || s.empty()) return json(nullptr);
                std::string l = lower_text(s);
                if (refs && !f.ref.empty())
                    if (auto id = refs(f.ref, l)) return json(std::move(*id));
                return json(std::move(l));
            }
            if (g.is_null()) return json(nullptr);
            break;
        case FieldKind::Text:
            if (g.is_string()) return g;
            if (g.is_null()) return json(nullptr);
            break;
        default:
            return *why = place() + ": " + (f.reason.empty() ? std::string("the generic view does not read it") : f.reason), std::nullopt;
    }
    return *why = place() + ": the game's value is not a " + kind_name(k) + " on this build", std::nullopt;
}

// The fields one element's members are read through: the view's own, or a kind's catalog (dev.32 J1d).
struct Rows {
    const std::string& view;
    const std::vector<ViewField>& fields;
};

// Codex R4-02: each value a conversion makes is charged to the budget as it is made, exactly the text json::dump writes of it
bool take(Budget* b, size_t n) { return !b || b->take(n); }
std::optional<json> charged(Budget* b, std::optional<json> v) {
    if (v && !take(b, text::value_text(*v, b ? b->left : SIZE_MAX))) return std::nullopt;
    return v;
}
const size_t kKindKey = text::string_text("$kind") + 1;  // "$kind":

std::optional<json> element(const Rows& rows, const std::vector<CI::Member>& members, const json& g, const RefFn& refs, std::string* why,
                            const KindFn& kinds, CI* cv, Budget* b);

// One variant's value (dev.32 J1d): the member JSON is {"$type": <qualified type>, members...} (null: an empty variant); the view
// gives the kind's fields as an object with "$kind", its Kiln name.
std::optional<json> variant(const std::string& view, const ViewField& f, const json& g, const RefFn& refs, std::string* why,
                            const KindFn& kinds, CI* cv, Budget* b) {
    if (g.is_null()) return take(b, 4) ? std::optional<json>(json(nullptr)) : std::nullopt;
    const auto type = g.is_object() ? g.find("$type") : g.end();
    if (!g.is_object() || type == g.end() || !type->is_string())
        return *why = view + "." + f.path + ": the game's value is not one of its kinds on this build", std::nullopt;
    const Kind* k = cv->kind_typed(f, type->get_ref<const std::string&>());
    if (!k) return *why = view + "." + f.path + ": the game holds a kind of value Kiln has no name for on this build", std::nullopt;
    const KindView* kv = nullptr;
    if (const auto it = cv->catalogs.find(k); it != cv->catalogs.end()) kv = it->second;
    else if ((kv = kinds ? kinds(f, *k, why) : nullptr)) cv->catalogs.emplace(k, kv);
    if (!kv) {
        if (why->empty()) *why = view + "." + f.path + "[" + k->name + "]: its fields cannot be listed here";
        return std::nullopt;
    }
    auto o = element(Rows{view, kv->fields}, cv->members(kv->fields, kv->prefix + ".", kv->game_prefix + "."), g, refs, why, kinds, cv, b);
    if (!o || !take(b, (o->empty() ? 0 : 1) + kKindKey + text::string_text(k->name))) return std::nullopt;
    (*o)["$kind"] = k->name;
    return o;
}

std::optional<json> value_of(const Rows& rows, const ViewField& f, const json& g, const RefFn& refs, std::string* why, const KindFn& kinds,
                             CI* cv, Budget* b);

// One element of a list field f (a struct as an element object, a variant, or a scalar).
std::optional<json> item_of(const Rows& rows, const ViewField& f, const json& x, const RefFn& refs, std::string* why, const KindFn& kinds, CI* cv,
                            Budget* b) {
    if (f.element == FieldKind::Struct) return element(rows, cv->list_members(rows.fields, f), x, refs, why, kinds, cv, b);
    if (f.element == FieldKind::Variant) return variant(rows.view, f, x, refs, why, kinds, cv, b);
    return charged(b, scalar(rows.view, f, f.element, x, refs, why));
}

// One value of a field: a leaf, a variant, or a list of either (a list of structs: element objects).
std::optional<json> value_of(const Rows& rows, const ViewField& f, const json& g, const RefFn& refs, std::string* why, const KindFn& kinds,
                             CI* cv, Budget* b) {
    if (f.kind == FieldKind::Variant) return variant(rows.view, f, g, refs, why, kinds, cv, b);
    if (f.kind != FieldKind::List) return charged(b, scalar(rows.view, f, f.kind, g, refs, why));
    if (!g.is_array()) return *why = rows.view + "." + f.path + ": the game's value is not a list on this build", std::nullopt;
    if (!take(b, 2)) return std::nullopt;  // its brackets, then each element and the comma before it as it is made
    json a = json::array();
    if (!b || g.size() <= b->left) a.get_ref<json::array_t&>().reserve(g.size());
    for (const json& x : g) {
        if (!a.empty() && !take(b, 1)) return std::nullopt;
        auto e = item_of(rows, f, x, refs, why, kinds, cv, b);
        if (!e) return std::nullopt;
        a.push_back(std::move(*e));
    }
    return a;
}

// A struct element (game member names) as an object with flat dotted Kiln keys, through the rows below prefix. A member the view
// cannot read (an optional, a configuration list, a list of lists) is left out of the object; the other members read.
std::optional<json> element(const Rows& rows, const std::vector<CI::Member>& members, const json& g, const RefFn& refs, std::string* why,
                            const KindFn& kinds, CI* cv, Budget* b) {
    if (!take(b, 2)) return std::nullopt;  // its braces, then each member, its key and the comma before it as it is made
    json o = json::object();
    for (const CI::Member& m : members) {
        // walk the element's members
        const json* cur = &g;
        bool ok = true;
        for (const std::string& seg : m.segs) {
            const auto it = cur->is_object() ? cur->find(seg) : cur->end();
            if (!cur->is_object() || it == cur->end()) {
                ok = false;
                break;
            }
            cur = &*it;
        }
        if (!ok) continue;
        if (!take(b, (o.empty() ? 0 : 1) + text::string_text(m.key) + 1)) return std::nullopt;
        auto val = value_of(rows, *m.f, *cur, refs, why, kinds, cv, b);
        if (!val) return std::nullopt;
        o[m.key] = std::move(*val);
    }
    return o;
}

}  // namespace

std::optional<json> kiln_value(const View& v, const ViewField& f, const json& game, const RefFn& refs, std::string* why, const KindFn& kinds,
                               Conv* conv, Budget* budget) {
    if (f.removed || f.kind == FieldKind::Unread) return *why = v.name + "." + f.path + ": " + f.reason, std::nullopt;
    if (f.kind == FieldKind::List && f.element == FieldKind::Unread) return *why = v.name + "." + f.path + ": " + f.reason, std::nullopt;
    if (conv) return value_of(Rows{v.name, v.fields}, f, game, refs, why, kinds, conv->impl(), budget);
    Conv own;
    return value_of(Rows{v.name, v.fields}, f, game, refs, why, kinds, own.impl(), budget);
}

std::optional<json> kind_value(const View& v, const KindView& kv, const ViewField& f, const json& game, const RefFn& refs,
                               std::string* why, const KindFn& kinds, Conv* conv, Budget* budget) {
    if (f.removed || f.kind == FieldKind::Unread) return *why = v.name + "." + f.path + ": " + f.reason, std::nullopt;
    if (f.kind == FieldKind::List && f.element == FieldKind::Unread) return *why = v.name + "." + f.path + ": " + f.reason, std::nullopt;
    if (conv) return value_of(Rows{v.name, kv.fields}, f, game, refs, why, kinds, conv->impl(), budget);
    Conv own;
    return value_of(Rows{v.name, kv.fields}, f, game, refs, why, kinds, own.impl(), budget);
}

std::optional<json> kind_object(const View& v, const KindView& kv, const json& game, const RefFn& refs, std::string* why, const KindFn& kinds,
                                Conv* conv, Budget* budget) {
    if (!game.is_object()) return *why = v.name + "." + kv.prefix + ": the game's value is not one of its kinds on this build", std::nullopt;
    std::optional<Conv> own;
    CI* cv = (conv ? conv : &own.emplace())->impl();
    auto o = element(Rows{v.name, kv.fields}, cv->members(kv.fields, kv.prefix + ".", kv.game_prefix + "."), game, refs, why, kinds, cv, budget);
    if (!o || !take(budget, (o->empty() ? 0 : 1) + kKindKey + text::string_text(kv.kind.name))) return std::nullopt;
    (*o)["$kind"] = kv.kind.name;
    return o;
}

std::optional<json> kiln_element(const View& v, const ViewField& f, const json& game, const RefFn& refs, std::string* why, const KindFn& kinds,
                                 Conv* conv, Budget* budget) {
    if (f.removed || f.kind != FieldKind::List || f.element == FieldKind::Unread) return *why = v.name + "." + f.path + ": " + f.reason, std::nullopt;
    return item_of(Rows{v.name, v.fields}, f, game, refs, why, kinds, conv->impl(), budget);
}

std::optional<json> kind_element(const View& v, const KindView& kv, const ViewField& f, const json& game, const RefFn& refs, std::string* why,
                                 const KindFn& kinds, Conv* conv, Budget* budget) {
    if (f.removed || f.kind != FieldKind::List || f.element == FieldKind::Unread) return *why = v.name + "." + f.path + ": " + f.reason, std::nullopt;
    return item_of(Rows{v.name, kv.fields}, f, game, refs, why, kinds, conv->impl(), budget);
}

std::optional<std::string> game_path(const View& v, const std::string& kiln_path, const ViewField** field, std::string* why) {
    // the indices, in order, and the path with "[]" in their places
    std::vector<std::string> idx;
    std::string generic;
    for (size_t i = 0; i < kiln_path.size(); ++i) {
        if (kiln_path[i] != '[') {
            generic += kiln_path[i];
            continue;
        }
        const size_t close = kiln_path.find(']', i);
        const std::string n = close == std::string::npos ? "" : kiln_path.substr(i + 1, close - i - 1);
        if (n.empty() || n.size() > 9 || !std::all_of(n.begin(), n.end(), [](char c) { return std::isdigit(static_cast<unsigned char>(c)) != 0; }))
            return *why = v.name + "." + kiln_path + ": an index is a whole number in brackets (" + v.name + ".list[2].field)", std::nullopt;
        idx.push_back(n);
        generic += "[]";
        i = close;
    }
    const ViewField* f = nullptr;
    for (const ViewField& x : v.fields)
        if (x.path == generic) f = &x;
    bool element_of_list = false;
    if (!f && generic.size() > 2 && generic.compare(generic.size() - 2, 2, "[]") == 0) {
        for (const ViewField& x : v.fields)
            if (x.path == generic.substr(0, generic.size() - 2) && x.kind == FieldKind::List && x.element != FieldKind::Struct) f = &x;
        element_of_list = f != nullptr;
    }
    if (!f) return *why = v.name + " has no field " + generic + " on this game build", std::nullopt;
    *field = f;
    if (f->removed || (f->kind == FieldKind::Unread && f->game.empty())) return *why = v.name + "." + f->path + ": " + f->reason, std::nullopt;
    std::string out;
    size_t k = 0;
    const std::string g = element_of_list ? f->game + "[]" : f->game;
    for (size_t i = 0; i < g.size(); ++i) {
        if (g.compare(i, 2, "[]") == 0 && k < idx.size()) {
            out += "[" + idx[k++] + "]";
            ++i;
        } else {
            out += g[i];
        }
    }
    return out;
}

namespace {
// review of J1d: the alias table's ids rows of one view under the view's name as written: load_aliases keeps their keys in lower
// case ("iteminfo|<guid>"), and assign_ids looks them up under "<view>|", so the rows of a view with capitals (itemInfo, npcDialog,
// actorSequence: most advanced views) never applied.
// One table: a view whose ids are a registry's (View::id_registry: the template view's are the "templates" table that impacts,
// creatures and storage are keyed by) takes that registry's pins and removals from the build record (rm->build.aliases, the
// registries' own), so a template keeps one id in the view and in those registries on every game build; the alias table's ids rows
// for such a view are not used, each named in *notes.
map::Aliases view_pins(const View& v, const Aliases& aliases, const map::RegMap* rm, std::vector<std::string>* notes) {
    map::Aliases out;
    const std::string mine = lower_text(v.name) + "|";
    const bool one_table = rm && !v.id_registry.empty();
    if (one_table) {
        const std::string theirs = v.id_registry + "|";
        for (const auto& [key, id] : rm->build.aliases.pinned)
            if (key.compare(0, theirs.size(), theirs) == 0) out.pinned[v.name + "|" + key.substr(theirs.size())] = id;
        for (const auto& [key, build] : rm->build.aliases.removed)
            if (key.compare(0, theirs.size(), theirs) == 0) out.removed[v.name + "|" + key.substr(theirs.size())] = build;
    }
    const auto take = [&](const char* list, const std::map<std::string, std::string>& rows, std::map<std::string, std::string>* to) {
        for (const auto& [key, value] : rows) {
            if (key.compare(0, mine.size(), mine) != 0) continue;
            if (!one_table) {
                (*to)[v.name + "|" + key.substr(mine.size())] = value;
            } else if (notes) {
                notes->push_back(std::string("regmap/views.json ids.") + list + "." + key + " is not used: " + v.name + "'s ids are the " +
                                 v.id_registry + " registry's, which the build record pins");
            }
        }
    };
    take("pinned", aliases.ids.pinned, &out.pinned);
    take("removed", aliases.ids.removed, &out.removed);
    return out;
}
}  // namespace

std::vector<std::string> ids(const View& v, const Aliases& aliases, const std::vector<map::GameEntry>& entries,
                             std::vector<std::string>* notes, const map::RegMap* rm) {
    map::EntrySource src;
    src.kind = map::EntryKind::Resource;
    src.resource_type = v.type;
    src.name = v.name_member;
    src.unnamed = id_name(v.name) + "_%.8s";
    return map::assign_ids(v.name, src, view_pins(v, aliases, rm, notes), entries, nullptr, notes);
}

std::vector<std::string> part_ids(const View& v, const Aliases& aliases, const std::vector<map::GameEntry>& entries,
                                  const std::vector<uint32_t>& parts, std::vector<std::string>* notes, const map::RegMap* rm) {
    if (std::all_of(parts.begin(), parts.end(), [](uint32_t p) { return p == 0; })) return ids(v, aliases, entries, notes, rm);
    // one game entry per resource: those listed with their part 0 in the listing's order (the ids a listing without parts gives),
    // then those listed without it, in the order of their first part
    std::map<std::string, size_t> resource;  // GUID -> its index in `named`
    std::vector<size_t> named;               // the listing's key that names each resource
    for (int pass = 0; pass < 2; ++pass)
        for (size_t i = 0; i < entries.size(); ++i) {
            const uint32_t p = i < parts.size() ? parts[i] : 0;
            if ((pass == 0) != (p == 0) || resource.count(lower_text(entries[i].guid))) continue;
            resource[lower_text(entries[i].guid)] = named.size();
            named.push_back(i);
        }
    std::vector<map::GameEntry> rs;
    for (size_t i : named) rs.push_back(entries[i]);
    const std::vector<std::string> rid = ids(v, aliases, rs, notes, rm);
    std::vector<std::string> out(entries.size());
    std::set<std::string> taken(rid.begin(), rid.end());
    for (size_t i = 0; i < entries.size(); ++i) {
        const size_t r = resource[lower_text(entries[i].guid)];
        const uint32_t p = i < parts.size() ? parts[i] : 0;
        if (p == 0) {
            out[i] = rid[r];
            continue;
        }
        const std::string& id = rid[r];
        const size_t tilde = id.find('~');
        const std::string name = tilde == std::string::npos ? id : id.substr(0, tilde), part = ".p" + std::to_string(p);
        std::string hex;
        for (char c : lower_text(entries[i].guid))
            if (c != '-') hex += c;
        if (hex.empty()) hex = "00000000";
        std::string m = name + part + (tilde == std::string::npos ? "" : id.substr(tilde));
        for (size_t n = 8; (taken.count(m) || !map::is_kiln_id(m)) && n <= std::max<size_t>(hex.size(), 8) + 4; n += 4)
            m = name + part + "~" + hex.substr(0, std::min(n, hex.size()));
        if (taken.count(m) || !map::is_kiln_id(m)) {  // never in practice: a 32-digit GUID suffix another entry holds
            m = "game:" + id_name(v.name) + "_" + hex.substr(0, std::min<size_t>(8, hex.size())) + part;
            for (int k = 2; taken.count(m); ++k) m = "game:" + id_name(v.name) + "_" + hex.substr(0, std::min<size_t>(8, hex.size())) + part + "_" + std::to_string(k);
        }
        taken.insert(m);
        out[i] = m;
    }
    return out;
}

bool selects(const std::string& selector, const std::string& id, const std::string& name) {
    if (selector.empty()) return false;
    if (selector == "*") return true;
    if (selector.find_first_of("*?") != std::string::npos) return glob_ci(selector, id);
    return lower_text(selector) == id || (!name.empty() && lower_text(selector) == lower_text(name));
}

json views_json(const Catalog& c, const std::map<std::string, size_t>& entry_counts, bool with_kinds) {
    json a = json::array();
    for (const View& v : c.views) {
        json o = {{"name", v.name}, {"tier", v.stable ? "stable" : "advanced"}, {"fields", v.fields.size()}};
        if (v.stable) o["registry"] = v.name;
        else o["type"] = hex8(v.type_hash);  // an identifier, never the type's name: two builds' catalogs compare by it
        if (!v.entry_view.empty()) o["entryView"] = v.entry_view;  // dev.32 J1d
        if (v.truncated) o["truncated"] = true;
        const auto it = entry_counts.find(v.name);
        if (it != entry_counts.end()) o["entries"] = it->second;
        if (with_kinds && v.parts > 1) o["parts"] = v.parts;  // review of J1d (G3b): its resources come in parts (views_check.py)
        if (with_kinds)  // dev.32 J1d: the kinds of its variant fields, by name with their type hashes (views_check.py)
            for (const ViewField& f : v.fields) {
                if (!f.variant()) continue;
                json ks = json::object();
                for (const Kind& k : f.kinds) ks[k.name] = hex8(k.hash);
                o["kinds"][f.path] = std::move(ks);
                for (const auto& [name, why] : f.kinds_refused) o["kindsRefused"][f.path][name] = why;
            }
        a.push_back(std::move(o));
    }
    json out = {{"format", 1}, {"views", std::move(a)}};
    if (!c.collisions.empty()) {
        json cs = json::array();
        for (const Catalog::Collision& x : c.collisions) {
            json o = {{"name", x.name}, {"views", x.views}};
            if (!x.holder.empty()) o["holder"] = x.holder;
            if (const std::string why = c.why_not(x.name); !why.empty()) o["refused"] = why;
            cs.push_back(std::move(o));
        }
        out["collisions"] = std::move(cs);
    }
    for (const auto& [name, why] : c.refused)
        if (std::none_of(c.collisions.begin(), c.collisions.end(), [&](const Catalog::Collision& x) { return x.name == name; }))
            out["refused"][name] = why;
    return out;
}

json field_json(const ViewField& f) {
    json o = {{"path", f.path}, {"type", kind_name(f.kind)}, {"readOnly", f.read_only}};
    if (f.kind == FieldKind::List) o["element"] = kind_name(f.element);
    if (!f.values.empty()) o["values"] = f.values;
    if (!f.ref.empty()) o["ref"] = f.ref;
    o["state"] = f.removed ? "removed" : (f.kind == FieldKind::Unread || (f.kind == FieldKind::List && f.element == FieldKind::Unread)) ? "unread" : "readable";
    if (!f.reason.empty()) o["reason"] = f.reason;
    if (!f.covered_by.empty()) {
        o["coveredBy"] = f.covered_by, o["exact"] = f.exact;
        if (f.entry) o["entry"] = true;
    }
    // dev.32 J1d
    if (f.variant()) {
        json ks = json::array();
        for (const Kind& k : f.kinds) ks.push_back(k.name);
        o["kinds"] = std::move(ks);
        if (!f.kinds_refused.empty()) o["kindsRefused"] = f.kinds_refused;
    }
    if (!f.covers.empty()) {
        json cs = json::array();
        for (const Cover& c : f.covers) {
            json x = {{"at", c.at}, {"by", c.by}, {"exact", c.exact}};
            if (c.entry) x["entry"] = true;
            if (c.writable) x["writable"] = true;
            cs.push_back(std::move(x));
        }
        o["covers"] = std::move(cs);
    }
    return o;
}

json fields_json(const View& v) {
    json a = json::array();
    for (const ViewField& f : v.fields) a.push_back(field_json(f));
    json out = {{"view", v.name}, {"tier", v.stable ? "stable" : "advanced"}, {"fields", std::move(a)}};
    if (v.truncated) out["truncated"] = true;
    return out;
}

json kind_fields_json(const KindView& kv) {
    json a = json::array();
    for (const ViewField& f : kv.fields) a.push_back(field_json(f));
    json out = {{"view", kv.view}, {"field", kv.field}, {"kind", kv.kind.name}, {"tier", "advanced"}, {"fields", std::move(a)}};
    if (kv.truncated) out["truncated"] = true;
    return out;
}

}  // namespace kc::registry::views
