// SPDX-License-Identifier: MIT
// kiln.content registry stage: composition and conflicts (compose.h).
#include "compose.h"
#include "knowledge_rewards.h"

#include "archive_journal.h"

#include <algorithm>
#include <cassert>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <deque>
#include <initializer_list>
#include <string_view>
#include <memory>
#include <tuple>
#include <unordered_map>
#include <unordered_set>

namespace kc::registry {

bool (*g_map_key_facts)(const std::string& registry, const std::string& map, const std::string& key, MapKeyFacts* out) = nullptr;
namespace {
// key_kinds' marker (in its value names) of a key that is Kiln's own number (g_map_key_facts): never a game enum's value name
const std::string kKilnValued = "\x01kiln-valued";
// key_kinds' marker of a key that is a mod attribute's id and the game's config both; the next value name is the refusal
const std::string kClash = "\x01kiln-clash";
}  // namespace

std::string report_value_text(const Value& v) {
    if (v.kind != Value::List) return v.text_of();
    return "list (" + std::to_string(v.list.size()) + " entries)";
}

const char* writer_kind_name(WriterKind k) {
    switch (k) {
        case WriterKind::ArchiveWriter: return "archiveWriter";
        case WriterKind::Drift: return "drift";
        case WriterKind::Runtime: return "runtimeWriter";
        case WriterKind::OldPatch: return "oldPatch";
        case WriterKind::OldPack: return "oldPack";
        case WriterKind::Code: return "code";
        case WriterKind::Check: return "check";
        default: return "registry";
    }
}

const char* certainty_name(Certainty c) {
    switch (c) {
        case Certainty::Named: return "named";
        case Certainty::BestEffort: return "bestEffort";
        default: return "certain";
    }
}

const char* line_kind_name(LineKind k) {
    switch (k) {
        case LineKind::Overridden: return "overridden";
        case LineKind::Composed: return "composed";
        case LineKind::ComposedOn: return "composedOn";
        case LineKind::Exclusive: return "exclusive";
        case LineKind::Dropped: return "dropped";
        default: return "yielded";
    }
}

namespace {

// One spelling per value as operator== sees it (1 and 1.0 are one number), for a hashed remove.
std::string value_key(const Value& v) {
    if (v.numeric()) {
        const double d = v.as_double() == 0 ? 0.0 : v.as_double();
        char buf[40];
        std::snprintf(buf, sizeof buf, "n%.17g", d);
        return buf;
    }
    switch (v.kind) {
        case Value::Bool: return v.b ? "b1" : "b0";
        case Value::Text: return "t" + v.t;
        case Value::List: return "l" + v.to_json().dump();
        case Value::Struct: return "s" + v.to_json().dump();
        default: return "z";
    }
}

// A list op on a list value. Flags (f->type Flags) stay a set in the schema's order: append adds names not there yet.
Value list_step(const ListOp op, const std::vector<Value>& values, const Value& v, const FieldSpec* f = nullptr) {
    std::vector<Value> l = v.kind == Value::List ? v.list : std::vector<Value>{};
    if (f && f->type == FieldType::Flags) {
        std::set<std::string> on;
        if (op != ListOp::Clear && op != ListOp::Replace)
            for (const Value& x : l) on.insert(x.t);
        if (op == ListOp::Replace || op == ListOp::Append)
            for (const Value& x : values) on.insert(x.t);
        if (op == ListOp::Remove)
            for (const Value& x : values) on.erase(x.t);
        std::vector<Value> names;
        for (const std::string& n : f->enum_values)
            if (on.count(n)) names.push_back(Value::text(n));
        return Value::of_list(std::move(names));
    }
    if (op == ListOp::Clear) l.clear();
    else if (op == ListOp::Replace) l = values;
    else if (op == ListOp::Append) l.insert(l.end(), values.begin(), values.end());
    else {
        std::unordered_set<std::string> gone;
        for (const Value& x : values) gone.insert(value_key(x));
        std::erase_if(l, [&](const Value& x) { return gone.count(value_key(x)) != 0; });
    }
    return Value::of_list(std::move(l));
}

// An element edit on a list value ("inputs[2].count", "inputs[*].count", "perks[1]"): op on that leaf (or that whole element) of
// the element(s), typed by el (the leaf's spec, or the element's). false + *why: refused (no such element, no number there,
// a result out of range).
bool element_step(const ElementRef& r, const Op& op, const FieldSpec& el, const Value& v, Value* next, std::string* why) {
    if (v.kind != Value::List) return *why = r.list + " has no list here", false;
    std::vector<Value> l = v.list;
    auto one = [&](Value& x) {
        Value* at = &x;
        Value fresh;
        size_t k = 0;
        if (!r.leaf.empty()) {
            if (x.kind != Value::Struct) return *why = r.list + ": its elements have no fields here", false;
            while (k < x.keys.size() && x.keys[k] < r.leaf) ++k;
            at = k < x.keys.size() && x.keys[k] == r.leaf ? &x.list[k] : &fresh;
        }
        if (op.relative() && !at->numeric()) return *why = el.name + " has no number to change here", false;
        Value nv;
        if (!op_result(op, *at, el, &nv, why)) return false;
        if (nv.numeric() && ((el.min && nv.as_double() < *el.min) || (el.max && nv.as_double() > *el.max)))
            return *why = el.name + ": the result " + nv.text_of() + " is outside the field's range", false;
        if (at != &fresh) {
            *at = std::move(nv);
        } else {  // a leaf the element did not have: in its sorted place
            x.keys.insert(x.keys.begin() + static_cast<std::ptrdiff_t>(k), r.leaf);
            x.list.insert(x.list.begin() + static_cast<std::ptrdiff_t>(k), std::move(nv));
        }
        return true;
    };
    if (r.all) {
        for (Value& x : l)
            if (!one(x)) return false;
    } else {
        if (r.index >= l.size()) return *why = r.list + " has no element " + std::to_string(r.index) + " here (it has " + std::to_string(l.size()) + ")", false;
        if (!one(l[r.index])) return false;
    }
    *next = Value::of_list(std::move(l));
    return true;
}

}  // namespace

bool map_cell(const Value& map, const std::string& key, std::string* kind, Value* value, std::vector<std::string>* values) {
    if (map.kind != Value::Struct) return false;
    const Value* cell = map.leaf(key);
    if (!cell || cell->kind != Value::Struct) return false;
    const Value* k = cell->leaf("kind");
    if (kind) *kind = k && k->kind == Value::Text ? k->t : "other";
    if (value) *value = cell->leaf("value") ? *cell->leaf("value") : Value{};
    if (values) {
        values->clear();
        if (const Value* vs = cell->leaf("values"))
            for (const Value& v : vs->list)
                if (v.kind == Value::Text) values->push_back(v.t);
    }
    return true;
}

void map_mark_named(Value* cell, const std::string& named) {
    if (cell->kind != Value::Struct || cell->leaf("field")) return;
    size_t at = 0;
    while (at < cell->keys.size() && cell->keys[at] < "field") ++at;
    cell->keys.insert(cell->keys.begin() + static_cast<std::ptrdiff_t>(at), "field");
    cell->list.insert(cell->list.begin() + static_cast<std::ptrdiff_t>(at), Value::text(named));
}

Value map_overlay(const Value& base_map, const std::string& map_field, const std::map<std::string, std::string>& covers,
                  const std::function<const Value*(const std::string& field)>& result_of) {
    Value out = base_map;
    if (out.kind != Value::Struct) return out;
    for (size_t i = 0; i < out.keys.size(); ++i) {
        Value& cell = out.list[i];
        if (cell.kind != Value::Struct) continue;
        const std::string place = map_field + "." + out.keys[i];
        const auto cov = covers.find(place);
        if (cov != covers.end()) map_mark_named(&cell, cov->second);
        const Value* now = result_of(cov != covers.end() ? cov->second : place);
        if (!now) continue;
        for (size_t k = 0; k < cell.keys.size(); ++k)
            if (cell.keys[k] == "value") cell.list[k] = *now;
    }
    return out;
}

bool evaluate(const std::vector<ChainRow>& rows, const Value& below, const FieldSpec& f, Value* out, std::string* why,
              const ChainRow** refused) {
    Value v = below;
    if (refused) *refused = nullptr;
    for (const ChainRow& r : rows) {
        Value next;
        bool ok;
        if (r.element.on) {
            if (!r.element_spec) {
                *why = f.name + ": the element's field specification is missing";
                ok = false;
            } else ok = element_step(r.element, r.op, *r.element_spec, v, &next, why);
        } else if (r.list != ListOp::None) {
            next = list_step(r.list, r.list_values, v, &f);
            ok = true;
        } else {
            const Value& base = r.op.base_game && r.game_base.kind != Value::None ? r.game_base : v;
            ok = op_result(r.op, base, f, &next, why);
        }
        if (!ok) {
            if (refused) *refused = &r;
            return false;
        }
        v = std::move(next);
    }
    *out = std::move(v);
    return true;
}

Value evaluate(const std::vector<ChainRow>& rows, const Value& below, const FieldSpec& f) {
    Value v = below;
    for (const ChainRow& r : rows) {
        if (r.element.on) {
            Value nv;
            std::string why;
            if (r.element_spec && element_step(r.element, r.op, *r.element_spec, v, &nv, &why)) v = std::move(nv);
            continue;
        }
        // "base": "game": the op on the game's value the stage saw, its result in this row's place
        if (r.op.base_game && r.list == ListOp::None) {
            v = apply_op(r.op, r.game_base.kind == Value::None ? v : r.game_base, f);
            continue;
        }
        v = r.list == ListOp::None ? apply_op(r.op, v, f) : list_step(r.list, r.list_values, v, &f);
    }
    return v;
}

namespace {

std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

struct EntryState {
    std::string id;
    std::set<std::string> traits;
    std::map<std::string, Value> base;
    bool removed = false;
    std::string removed_by, removed_in;
    bool added = false;  // a mod's entry: its raw members are its like entry's
    // G6: an older front-end's definition adopted as an entry (registry_entries.h, its batch's source "front-end:..."): reached by
    // its exact id or a glob that names its namespace ("<mod>:*"), never by one that names none ("*", "*icebox*" is game:*icebox*),
    // so an older mod's wildcard edit keeps the numbers it gave before the entry was adopted
    bool adopted = false;
    std::string like;
    bool retired = false;  // the ids ledger retired this id: never added again, never edited
    std::vector<std::string> archive;  // BaseModel::Entry::archive: the archive-writer packages that wrote it (a game entry only)
    std::map<std::string, std::set<std::string>> archive_fields;  // BaseModel::Entry::archive_fields: packages named per field
    std::map<std::string, std::string> covers;  // BaseModel::Entry::covers: raw map keys that are a named field's place here
    TextSlots texts;  // 32.37 lane G: an added entry's shown texts so far (EntryDefinition::texts)
    std::map<std::string, std::vector<std::string>> texts_by;
    GameTexts game_texts;  // 0.2.0-dev.33.3 F: a game entry's own texts so far (Result::game_texts)
    // The packages named on `field`, in run order: each whole-entry package, and each per-field one whose fields hold it.
    std::vector<std::pair<std::string, bool>> archive_for(const std::string& field) const {
        std::vector<std::pair<std::string, bool>> out;
        for (const std::string& who : archive) {
            const auto it = archive_fields.find(who);
            if (it == archive_fields.end()) out.emplace_back(who, false);
            else if (it->second.count(field)) out.emplace_back(who, true);
        }
        return out;
    }
};

// An archive-writer package's row of a field: what the archive holds, which is the base (D1). Never "another writer" for
// exclusive or yield (note_row), but the row a registry edit's line names when it is the one just below.
ChainRow archive_row(const std::string& who, const Value& base, bool by_field) {
    ChainRow r;
    r.kind = WriterKind::ArchiveWriter;
    r.who = who;
    r.archive_field = by_field;
    r.op.set = true;
    r.op.value = base;
    r.after = base;
    return r;
}

// Entry maps looked up by (registry, id) views: no string is copied to ask.
struct EntryKey {
    std::string_view registry, id;
};
struct EntryLess {
    using is_transparent = void;
    static std::pair<std::string_view, std::string_view> k(const EntryRef& e) { return {e.registry, e.id}; }
    static std::pair<std::string_view, std::string_view> k(const EntryKey& e) { return {e.registry, e.id}; }
    template <class A, class B>
    bool operator()(const A& a, const B& b) const { return k(a) < k(b); }
};

// The stage's state. A final's own view is an overlay over the post-alter state (parent): reads fall through, writes stay in
// the overlay, so a mod's final costs what it touches, not a copy of everything.
struct State {
    const State* parent = nullptr;
    std::map<std::string, std::vector<EntryState>> regs;  // the root's entries, in each registry's order
    std::map<EntryRef, size_t, EntryLess> at;             // the root's index into regs
    std::map<EntryRef, EntryState, EntryLess> over;       // an overlay's changed entries
    std::map<FieldRef, FieldOutcome> fields;              // this level's fields (an overlay: the ones it touched)

    const State* root() const {
        const State* r = this;
        while (r->parent) r = r->parent;
        return r;
    }
    const EntryState* entry(const std::string& reg, const std::string& id) const {
        if (parent) {
            const auto it = over.find(EntryKey{reg, id});
            return it != over.end() ? &it->second : parent->entry(reg, id);
        }
        const auto it = at.find(EntryKey{reg, id});
        return it == at.end() ? nullptr : &regs.find(reg)->second[it->second];
    }
    EntryState* entry(const std::string& reg, const std::string& id) {
        if (parent) {
            const auto it = over.find(EntryKey{reg, id});
            if (it != over.end()) return &it->second;
            const EntryState* p = parent->entry(reg, id);
            return p ? &over.emplace(EntryRef{reg, id}, *p).first->second : nullptr;
        }
        const auto it = at.find(EntryKey{reg, id});
        return it == at.end() ? nullptr : &regs.find(reg)->second[it->second];
    }
    // every entry of a registry, in its order, as this level sees it
    void each_entry(const std::string& reg, const std::function<void(const EntryState&)>& fn) const {
        if (parent) {
            parent->each_entry(reg, [&](const EntryState& e) {
                const auto it = over.find(EntryKey{reg, e.id});
                fn(it != over.end() ? it->second : e);
            });
            return;
        }
        if (const auto it = regs.find(reg); it != regs.end())
            for (const EntryState& e : it->second) fn(e);
    }
    const FieldOutcome* find_field(const FieldRef& f) const {
        const auto it = fields.find(f);
        if (it != fields.end()) return &it->second;
        return parent ? parent->find_field(f) : nullptr;
    }
    Value base_of(const FieldRef& f) const {
        const EntryState* e = entry(f.registry, f.id);
        if (!e) return {};
        const auto b = e->base.find(f.field);
        if (b != e->base.end()) return b->second;
        // a raw map's key (dev.32 R2d): its cell's value in the entry's map
        std::string m, k, kind;
        Value v;
        if (map_key_of(f.field, &m, &k))
            if (const auto mb = e->base.find(m); mb != e->base.end() && map_cell(mb->second, k, &kind, &v)) return v;
        return {};
    }
    Value current(const FieldRef& f) const {
        const FieldOutcome* fo = find_field(f);
        return fo ? fo->result : base_of(f);
    }
    FieldOutcome& touch(const FieldRef& f) {
        auto [it, fresh] = fields.try_emplace(f);
        if (fresh) {
            if (const FieldOutcome* p = parent ? parent->find_field(f) : nullptr) it->second = *p;
            else {
                it->second.result = it->second.base = base_of(f);
                // the packages that wrote the entry (or, from format 2's member paths, this field) before Kiln, below every
                // Kiln writer (archive_journal.h). The journal names the write, not the value: no package is the field's
                // winner (with no Kiln writer the archive's value, the base, stands)
                const EntryState* e = entry(f.registry, f.id);
                if (e && !e->added && it->second.base.kind != Value::None)
                    for (const auto& [who, by_field] : e->archive_for(f.field)) it->second.chain.push_back(archive_row(who, it->second.base, by_field));
            }
        }
        return it->second;
    }
    void add_entry(const std::string& reg, EntryState e) {  // the root only: entries are added in stage add
        auto& list = regs[reg];
        at[{reg, e.id}] = list.size();
        list.push_back(std::move(e));
    }

    // The Advanced tier: the member at raw path key of an entry on this build, through the base model (once per place; an
    // added entry through its like entry). nullptr + *why: it does not resolve there.
    std::map<FieldRef, std::optional<RawMember>> raw_members;
    std::map<FieldRef, std::string> raw_why;
    bool cached_raw(const FieldRef& ref, const RawMember** m, std::string* why) const {
        if (const auto it = raw_members.find(ref); it != raw_members.end()) {
            *m = it->second ? &*it->second : nullptr;
            if (!it->second) *why = raw_why.at(ref);
            return true;
        }
        return parent && parent->cached_raw(ref, m, why);
    }
    const RawMember* raw_member(const BaseModel& b, const std::string& reg, const std::string& id, const std::string& key, std::string* why) {
        const FieldRef ref{reg, id, raw_field(key)};
        const RawMember* known = nullptr;
        if (cached_raw(ref, &known, why)) return known;
        std::optional<RawMember> m;
        std::string w;
        std::string game = id;  // the game entry whose data it is
        for (int hops = 0; hops < 64; ++hops) {
            const EntryState* e = entry(reg, game);
            if (!e || !e->added) break;
            if (e->like.empty()) {
                w = "an entry added without \"like\" has no game data for raw paths";
                game.clear();
                break;
            }
            game = e->like;
        }
        if (!game.empty()) {
            if (!b.raw) w = "this Kiln resolves no raw paths here";
            else if (!(m = b.raw(reg, game, key, &w)) && w.empty()) w = "no such member";
        }
        if (m) {
            if (EntryState* e = entry(reg, id)) e->base.try_emplace(ref.field, m->value);
        } else {
            raw_why[ref] = w;
            *why = w;
        }
        const auto& slot = raw_members[ref] = std::move(m);
        return slot ? &*slot : nullptr;
    }
};

class StateView final : public View {
public:
    // schema: a raw map's field reads as its map with the composed keys over it (dev.32 R2d)
    explicit StateView(const State& s, const Schema* schema = nullptr) : s_(s), schema_(schema) {}
    bool exists(const std::string& reg, const std::string& id) const override {
        const EntryState* e = s_.entry(reg, id);
        return e && !e->removed;
    }
    std::optional<Value> get(const FieldRef& f) const override {
        if (!exists(f.registry, f.id)) return std::nullopt;
        if (!is_raw_field(f.field) && (f.field.find('[') != std::string::npos || f.field.find(']') != std::string::npos)) {  // a raw path's own
            ElementRef elem;
            std::string err;
            if (!indexed_read_of(f.field, &elem, &err)) return std::nullopt;
            const auto list_v = get({f.registry, f.id, elem.list});
            if (!list_v) return std::nullopt;
            Value out;
            if (!extract_element(*list_v, elem, &out, &err)) return std::nullopt;
            return out;
        }
        if (const RegistrySpec* r = schema_ ? schema_->registry(f.registry) : nullptr)
            if (const auto it = r->fields.find(f.field); it != r->fields.end() && it->second.type == FieldType::Map) {
                const Value base = s_.base_of(f);
                if (base.kind == Value::None) return std::nullopt;
                return map_overlay(base, f.field, s_.entry(f.registry, f.id)->covers, [&](const std::string& field) -> const Value* {
                    const FieldOutcome* fo = s_.find_field({f.registry, f.id, field});
                    return fo ? &fo->result : nullptr;
                });
            }
        Value v = s_.current(f);
        if (std::string m, k; map_key_of(f.field, &m, &k)) {  // a raw map key that is a named field's place: that field's value
            const auto& covers = s_.entry(f.registry, f.id)->covers;
            if (const auto cov = covers.find(f.field); cov != covers.end()) v = s_.current({f.registry, f.id, cov->second});
        }
        if (v.kind == Value::None) return std::nullopt;
        return v;
    }
    std::vector<std::string> ids(const std::string& reg) const override {
        std::vector<std::string> out;
        s_.each_entry(reg, [&](const EntryState& e) {
            if (!e.removed) out.push_back(e.id);
        });
        return out;
    }
    bool has_trait(const std::string& reg, const std::string& id, const std::string& t) const override {
        const EntryState* e = s_.entry(reg, id);
        return e && e->traits.count(t);
    }

private:
    const State& s_;
    const Schema* schema_ = nullptr;
};

struct Ctx {
    const Schema& schema;
    Result& out;
    const BaseModel& base;
    // (registry, Kiln field) -> the raw keys behind it that Kiln converts (BaseModel::raw_cover): one place on two scales
    std::map<std::pair<std::string, std::string>, std::vector<std::string>> converted;
    // references: why an entry's add was refused (the cause a reference to it names), and who added each entry
    std::map<EntryRef, std::string> refused_add;
    struct Adder {
        std::string mod, source;
        uint32_t n = 0;
    };
    std::map<EntryRef, Adder> adders;
    // BaseModel::raw_cover with its keys as raw paths are keyed (cover_key)
    std::map<std::string, std::map<std::string, BaseModel::Cover>> cover;
    std::string failed_id;  // the entry an edit failed on, for its refusal's place (refuse() takes and clears it)
    // attr-gear R2: a raw map key's kind on the registry's entries that carry it ("<registry>|<map>|<key>" -> kind, enum names), the
    // kind an add of it takes on an entry that lacks it (a map that adds keys)
    std::map<std::string, std::pair<std::string, std::vector<std::string>>> key_kinds;
    bool preserve_removals = false; // later field-only turns cannot invalidate established drop-group exclusions
    std::set<std::string> protected_items;
    uint8_t generation = 0;  // the pass's generation (ModInput::generation): every Registry row of the pass carries it
    bool live = false;
    bool pending_reward_family = false;
    uint64_t reward_order = 0;
    std::set<EntryRef> game_text_refs{};  // 0.2.0-dev.33.3 F: entries a gameTexts edit reached (Result::game_texts)
    bool adopt_mini = false;              // compose_adopt: mini State holds adopted entries only; map key scan reads base
};
std::map<EntryRef, std::string> unsafe_item_removals(const Ctx& c, const State& s, const std::string& table_id = {});

// A "where" condition on one value: ">=1", "<=2", "!=x", "==x", ">1", "<1", or a plain value (equal; names ignore case).
bool cond_ok(const Value& v, const json& c) {
    if (c.is_boolean()) return v.kind == Value::Bool && v.b == c.get<bool>();
    if (c.is_number()) return v.numeric() && v.as_double() == c.get<double>();
    if (!c.is_string()) return false;
    const std::string s = c.get<std::string>();
    static const char* const ops[] = {">=", "<=", "!=", "==", ">", "<"};
    for (const char* op : ops) {
        const size_t n = std::char_traits<char>::length(op);
        if (s.compare(0, n, op) != 0) continue;
        const std::string rest = s.substr(n);
        char* end = nullptr;
        const double x = std::strtod(rest.c_str(), &end);
        const bool num = !rest.empty() && end && *end == 0 && v.numeric();
        const double a = v.as_double();
        if (n == 2 && op[0] == '>') return num && a >= x;
        if (n == 2 && op[0] == '<') return num && a <= x;
        if (op[0] == '>') return num && a > x;
        if (op[0] == '<') return num && a < x;
        const bool eq = num ? a == x : (v.kind == Value::Text && lower(v.t) == lower(rest));
        return op[0] == '=' ? eq : !eq;
    }
    return v.kind == Value::Text && lower(v.t) == lower(s);
}

// The entries a selector names on view v. false: refused (*why). An exact id another edit removed: *dropped_by, true.
bool select(const View& v, const Schema& schema, const State& s, const std::string& reg, const Selector& sel, std::vector<std::string>* ids,
            std::string* why, std::string* dropped_by) {
    ids->clear();
    if (sel.where.is_object())
        for (const auto& [k, c] : sel.where.items()) {
            if (k.find('[') != std::string::npos) return *why = "where: \"" + k + "\" is a field of a list's elements; where takes the entry's own fields", false;
            if (!schema.registry(reg)->field(k)) return *why = "where: " + reg + " has no field \"" + k + "\"", false;
        }
    // D3: the old debug-name forms keep working: "Material_T1_Wood_Logs" names "game:material_t1_wood_logs", and a glob without a
    // namespace is one of game names too ("*_Sword*" is "game:*_sword*"); only the bare "*" spans every namespace.
    // Kiln ids are lower case: an exact id selects without case, as a glob does.
    const bool upper = std::any_of(sel.id.begin(), sel.id.end(), [](char ch) { return ch >= 'A' && ch <= 'Z'; });
    const std::string id = sel.id.find(':') == std::string::npos && sel.id != "*" ? "game:" + lower(sel.id) : upper ? lower(sel.id) : sel.id;
    auto keep = [&](const std::string& e) {
        if (sel.except.count(e)) return false;
        if (sel.where.is_object())
            for (const auto& [k, c] : sel.where.items()) {
                const auto x = v.get({reg, e, k});
                if (!x || !cond_ok(*x, c)) return false;
            }
        for (const std::string& t : sel.has)
            if (!v.has_trait(reg, e, t)) return false;
        for (const std::string& t : sel.has_not)
            if (v.has_trait(reg, e, t)) return false;
        return true;
    };
    if (id.find_first_of("*?") == std::string::npos) {
        if (!v.exists(reg, id)) {
            const EntryState* e = s.entry(reg, id);
            if (e && !e->removed_in.empty()) return *why = id + " was removed by game build " + e->removed_in + "; this edit was not applied", false;
            if (e && e->retired) return *why = id + " is retired (ids are never reused); this edit was not applied", false;
            if (e && e->removed && !e->retired) return *dropped_by = e->removed_by, true;
            if (reg != "lore") return *why = "no entry " + id + " in " + reg, false;
            // A lore note's id is eight hexadecimal digits or an object's name: an unknown one is refused naming ids like it.
            auto edit_dist = [](const std::string& a, const std::string& b, size_t cap) -> size_t {
                if (a.size() > b.size() + cap || b.size() > a.size() + cap) return cap + 1;
                std::vector<size_t> prev(b.size() + 1), cur(b.size() + 1);
                for (size_t j = 0; j <= b.size(); ++j) prev[j] = j;
                for (size_t i = 0; i < a.size(); ++i) {
                    cur[0] = i + 1;
                    size_t row_min = cur[0];
                    for (size_t j = 0; j < b.size(); ++j) {
                        const size_t cost = a[i] == b[j] ? 0 : 1;
                        cur[j + 1] = std::min({prev[j + 1] + 1, cur[j] + 1, prev[j] + cost});
                        if (cur[j + 1] < row_min) row_min = cur[j + 1];
                    }
                    if (row_min > cap) return cap + 1;
                    prev.swap(cur);
                }
                return prev[b.size()];
            };
            const std::string needle = id.find(':') == std::string::npos ? id : id.substr(id.find(':') + 1);
            const size_t max_dist = std::max<size_t>(4, id.size() / 3);
            std::vector<std::pair<size_t, std::string>> near;
            size_t scanned = 0;
            const State* root = s.root();
            for (auto it = root->at.lower_bound(EntryKey{reg, ""});
                 it != root->at.end() && it->first.registry == reg && scanned < 8192; ++it, ++scanned) {
                const std::string& cand = it->first.id;
                if (!v.exists(reg, cand)) continue;
                const std::string cname = cand.find(':') == std::string::npos ? cand : cand.substr(cand.find(':') + 1);
                size_t score = edit_dist(id, cand, max_dist);
                if (!needle.empty() && cname.find(needle) != std::string::npos) score = std::min<size_t>(score, 1);
                if (score <= max_dist) near.emplace_back(score, cand);
            }
            std::sort(near.begin(), near.end());
            if (near.size() > 5) near.resize(5);
            std::string msg = "no entry " + id + " in " + reg;
            if (!near.empty()) {
                msg += "; similar: ";
                for (size_t i = 0; i < near.size(); ++i) msg += (i ? ", " : "") + near[i].second;
            }
            return *why = std::move(msg), false;
        }
        if (keep(id)) ids->push_back(id);
        return true;
    }
    // a glob: only the entries whose id starts with its literal part (ids are lower case), then in the registry's order.
    // G6 (#245): an adopted front-end entry is reached by a glob whose literal part names its namespace ("living-larder:*",
    // "living-larder:*icebox*"); a glob that names none ("*", "*:*") keeps the numbers an older mod's wildcard edit gave.
    const std::string prefix = id.substr(0, id.find_first_of("*?"));
    const bool catch_all = prefix.find(':') == std::string::npos;
    const State* root = s.root();
    std::vector<std::pair<size_t, const std::string*>> hits;
    for (auto it = root->at.lower_bound(EntryKey{reg, prefix}); it != root->at.end() && it->first.registry == reg && it->first.id.compare(0, prefix.size(), prefix) == 0; ++it)
        if (v.exists(reg, it->first.id) && glob_ci(id, it->first.id) && keep(it->first.id)) {
            if (catch_all)
                if (const EntryState* e = s.entry(reg, it->first.id); e && e->adopted) continue;
            hits.emplace_back(it->second, &it->first.id);
        }
    std::sort(hits.begin(), hits.end());
    ids->reserve(hits.size());
    for (const auto& [at, e] : hits) ids->push_back(*e);
    return true;
}

// The generation of the field's last Registry row (0 without one): a Check row the stage adds after the edits goes with it, so
// the live back-end evaluates the check in the band of the edit it checks (a generation-1 list edit's dangling reference is
// taken out above code, where that edit lies).
uint8_t top_generation(const FieldOutcome& fo) {
    for (auto it = fo.chain.rbegin(); it != fo.chain.rend(); ++it)
        if (it->kind == WriterKind::Registry) return it->generation;
    return 0;
}

// The game's value of a field (what "base": "game" computes on): its base with the rows of the archive's writers and the older
// boot patches over it, below every data pack, Content code and registry edit (a replayed package's stand-in counts as the
// archive's, D6) - the value a generation-0 data pack's op computes on.
Value game_value(const FieldOutcome* fo, const Value& base) {
    if (!fo) return base;
    Value v = base;
    for (const ChainRow& r : fo->chain) {
        if (r.kind == WriterKind::ArchiveWriter || r.kind == WriterKind::OldPatch || (r.kind == WriterKind::Registry && r.stand_in)) {
            v = r.after;
            continue;
        }
        break;
    }
    return v;
}

// The chain's summary (FieldOutcome::Summary) after its last row was pushed.
void note_row(FieldOutcome& fo) {
    const int k = static_cast<int>(fo.chain.size()) - 1;
    const ChainRow& r = fo.chain[static_cast<size_t>(k)];
    // its value is base (D1), or a replayed package's recorded value standing in for its archive write (D6): never "another
    // writer" for exclusive or yield
    if (r.kind == WriterKind::ArchiveWriter || r.stand_in) return;
    auto& sm = fo.summary;
    auto differs = [&](int at) {
        const ChainRow& l = fo.chain[static_cast<size_t>(at)];
        return l.mod.empty() || r.mod.empty() || l.mod != r.mod;
    };
    if (sm.last >= 0 && differs(sm.last)) sm.prev_other = sm.last;
    sm.last = k;
    if (r.exclusive) {
        if (sm.last_excl >= 0 && differs(sm.last_excl)) sm.prev_excl_other = sm.last_excl;
        sm.last_excl = k;
    }
}
void resummarize(FieldOutcome& fo) {
    std::vector<ChainRow> rows = std::move(fo.chain);
    fo.chain.clear();
    fo.summary = {};
    for (ChainRow& r : rows) {
        fo.chain.push_back(std::move(r));
        note_row(fo);
    }
}
// The latest row of another writer than mod (not the archive writer's; exclusive ones only, or all), or nullptr.
const ChainRow* other_row(const FieldOutcome* fo, const std::string& mod, bool exclusive) {
    if (!fo) return nullptr;
    const int i = exclusive ? fo->summary.last_excl : fo->summary.last, j = exclusive ? fo->summary.prev_excl_other : fo->summary.prev_other;
    if (i < 0) return nullptr;
    const ChainRow& r = fo->chain[static_cast<size_t>(i)];
    if (r.mod.empty() || r.mod != mod) return &r;
    return j < 0 ? nullptr : &fo->chain[static_cast<size_t>(j)];
}

// Text in one piece (conflict lines are many): no temporaries.
std::string cat(std::initializer_list<std::string_view> parts) {
    size_t n = 0;
    for (std::string_view p : parts) n += p.size();
    std::string s;
    s.reserve(n);
    for (std::string_view p : parts) s.append(p);
    return s;
}

// One write of an edit into one place: a Kiln field, or a raw member (the Advanced tier).
// The edit's op and values are shared by its targets (one per entry), never copied per entry.
struct Target {
    FieldRef ref;
    const FieldSpec* spec = nullptr;  // the schema's field, or the raw member's own spec on this build (both outlive the stage)
    const Op* edit_op = nullptr;      // the edit's op...
    Op own_op;                        // ...or a raw target's, typed for its member
    bool own = false;
    ListOp list = ListOp::None;
    const std::vector<Value>* list_values = nullptr;
    std::string raw;         // the raw path as written (an Advanced-tier write), else empty
    std::string raw_map;     // a raw map's key as the edit named it ("configs.0x765574f2", dev.32 R2d), else empty
    std::shared_ptr<const FieldSpec> own_spec;  // ...its spec for the key's kind on the entry (map_key_spec), when spec is it
    std::string conv_field;  // a raw member behind a Kiln field Kiln converts: that field (one place, two scales)
    const ElementRef* element = nullptr;  // an element edit of the list at ref ("inputs[2].count")
    ElementRef own_element;               // ...or a raw element of a covered list ("perkIds[2]" -> perks[2])
    bool own_el = false;
    std::string path;                     // ...as the edit names it
    std::shared_ptr<const FieldSpec> element_spec;  // ...its leaf's spec (or the plain element's)

    const Op& op() const { return own ? own_op : *edit_op; }
    const std::vector<Value>& values() const {
        static const std::vector<Value> none;
        return list_values ? *list_values : none;
    }
    const ElementRef* elem() const { return own_el ? &own_element : element; }
};

bool absolute(const Target& t) { return t.elem() ? false : t.list == ListOp::None ? t.op().set : (t.list == ListOp::Clear || t.list == ListOp::Replace); }
bool absolute(const ChainRow& r) { return r.element.on ? false : r.list == ListOp::None ? r.op.set : (r.list == ListOp::Clear || r.list == ListOp::Replace); }
Certainty certainty_of(WriterKind k) {
    return k == WriterKind::ArchiveWriter || k == WriterKind::Runtime ? Certainty::Named
           : k == WriterKind::Drift                                    ? Certainty::BestEffort
                                                                       : Certainty::Certain;
}

// The place a target names, for messages: "items[game:x].maxStack", "items[game:x].damageSetup.dmgMod (raw)".
std::string place_text(const Target& t) {
    if (t.elem()) return t.ref.registry + "[" + t.ref.id + "]." + t.path;
    if (!t.raw_map.empty())  // dev.32 R2d: a raw map key, its own place or a named field's ("... magnitude (as configs.0x..., raw map)")
        return t.ref.field == t.raw_map ? t.ref.text() + " (raw map)"
               : is_map_key(t.raw_map) ? t.ref.text() + " (as " + t.raw_map + ", raw map)"
                                       : t.ref.text() + " (as " + t.raw_map + ")";  // attr-gear: a field one value with this one
    return t.raw.empty() || !is_raw_field(t.ref.field) ? t.ref.text() : t.ref.registry + "[" + t.ref.id + "]." + t.raw + " (raw)";
}

// The value an edit makes of cur. false: refused (*why).
bool next_value(const Target& t, const Value& cur, Value* next, std::string* why) {
    const FieldSpec& f = *t.spec;
    const size_t cap = f.max_items ? f.max_items : kMaxListValues;
    auto list_cap = [&]() {
        if (next->kind != Value::List) return true;
        if (next->list.size() > cap)
            return *why = f.name + " would hold " + std::to_string(next->list.size()) + " values; it holds at most " + std::to_string(cap) +
                          (f.max_items ? "" : " (the stage's cap for a list)"), false;
        if (f.ops == FieldOps::Indexed && f.fixed_length && next->list.size() != f.fixed_length)
            return *why = f.name + " holds exactly " + std::to_string(f.fixed_length) + " values", false;
        return true;
    };
    if (t.elem()) return element_step(*t.elem(), t.op(), *t.element_spec, cur, next, why);
    if (t.list == ListOp::None) {
        if (t.op().relative() && !cur.numeric()) return *why = f.name + " has no number to change here", false;
        if (!op_result(t.op(), cur, f, next, why)) return false;
        if (!list_cap()) return false;
        if (next->numeric() && ((f.min && next->as_double() < *f.min) || (f.max && next->as_double() > *f.max)))
            return *why = f.name + ": the result " + next->text_of() + " is outside the field's range", false;
        return true;
    }
    *next = list_step(t.list, t.values(), cur, &f);
    return list_cap();
}

struct Who {
    std::string mod, source;
    Stage stage;
};

// One edit's writes over its entries: all or nothing. report: false while a mod's final runs on its own scratch copy.
void refuse(Ctx& c, const Who& w, const Edit& e, const std::string& why);
bool apply_targets(Ctx& c, State& s, const Who& w, const Edit& e, const std::vector<Target>& ts, bool report, std::string* why) {
    struct Step {
        const Target* t = nullptr;
        Value next;
        bool yielded = false, line = false;
        LineKind kind = LineKind::Overridden;
        std::string other;
        Certainty certainty = Certainty::Certain;
        bool by_field = false;  // the archive-writer package below is named on this field (format 2), not the entry
        std::optional<FieldRef> supersede;  // the other scale's chain this absolute value overrides
        Value game;                         // "base": "game": the game's value the op computed on
        std::string other_raw_map;          // the row below wrote the field as a raw map key (dev.32 R2d)
        std::string over_who, over_place;
        Certainty over_cert = Certainty::Certain;
    };
    auto refuse_line = [&](const Target& t, const std::string& winner, Certainty cert, const std::string& text) {
        if (report) {
            c.out.lines.push_back({LineKind::Exclusive, t.ref, winner, w.mod, text, cert});
            c.out.lines.back().raw_map = t.raw_map;  // dev.32 R2d
        }
        *why = text;
        c.failed_id = t.ref.id;
        return false;
    };
    auto is_reward = [](const FieldRef& f) {
        return (f.registry == "knowledge" && f.field == "skillPoints") ||
               (f.registry == "balance" && !knowledge_rewards::family(f.field).empty());
    };
    const uint64_t reward_order = std::any_of(ts.begin(), ts.end(), [&](const auto& t) { return is_reward(t.ref); }) ? ++c.reward_order : 0;
    std::vector<Step> steps;
    // Fog has one target and no store slot to evaluate the Gate bands at binding.
    // When a legacy edit arrives below an existing stack, validate that stack over
    // its new input before changing the chain. Keep the normal claims and selectors.
    std::vector<Value> fog_stack;
    size_t refused_targets = 0;
    for (const Target& t : ts) {
        const bool ok = [&]() -> bool {
        // one place on two scales (a raw member behind a field Kiln converts). D1 (work-bb's ruling): an absolute value wins over
        // the other scale's writers, reported (their chain is superseded); a relative change would have to be converted
        // through the field's mapping, which composition does not know here: refused
        const ChainRow* scale = nullptr;
        std::string scale_place;
        FieldRef scale_ref;
        if (!t.conv_field.empty()) {
            scale_ref = {t.ref.registry, t.ref.id, t.conv_field};
            const FieldOutcome* o = s.find_field(scale_ref);
            if (o && !o->chain.empty()) scale = &o->chain.back(), scale_place = t.ref.registry + "." + t.conv_field;
        } else if (t.raw.empty()) {
            const auto conv = c.converted.find({t.ref.registry, t.ref.field});
            if (conv != c.converted.end())
                for (const std::string& key : conv->second) {
                    scale_ref = {t.ref.registry, t.ref.id, raw_field(key)};
                    const FieldOutcome* o = s.find_field(scale_ref);
                    if (!o || o->chain.empty()) continue;
                    scale = &o->chain.back(), scale_place = "raw path " + (o->raw.empty() ? key : o->raw);
                    break;
                }
        }
        Step st;
        st.t = &t;
        if (scale) {
            if (!absolute(t))
                return refuse_line(t, scale->who, certainty_of(scale->kind),
                                   "Conflict (one place, two scales): " + place_text(t) + " and " + scale_place + " are one place in the game, which Kiln converts " +
                                       "between them; " + scale->who + " writes " + scale_place + " there and no conversion of a relative change is known here: " +
                                       w.mod + "'s relative edit is refused (a value would win)");
            st.supersede = scale_ref;
            st.over_who = scale->who;
            st.over_place = scale_place;
            st.over_cert = certainty_of(scale->kind);
        }
        const FieldOutcome* fo = s.find_field(t.ref);
        const Value cur = fo ? fo->result : s.base_of(t.ref);
        // another writer: another mod's registry edit, an old path of another mod, an archive-writer package (the mod's own
        // older path is no conflict with itself)
        auto other = [&](const ChainRow& r) { return r.mod != w.mod || r.mod.empty(); };
        const ChainRow* prev = fo && !fo->chain.empty() ? &fo->chain.back() : nullptr;  // the row just before this edit
        ChainRow seed;  // a field not touched yet: its archive rows come with the touch, so the last package is the row below
        if (!fo)
            if (const EntryState* es = s.entry(t.ref.registry, t.ref.id); es && !es->added && cur.kind != Value::None)
                if (const auto named = es->archive_for(t.ref.field); !named.empty())
                    seed = archive_row(named.back().first, cur, named.back().second), prev = &seed;
        const ChainRow* last_other = other_row(fo, w.mod, false);  // the latest other writer that is not the archive writer (base, D1)
        const ChainRow* excl = other_row(fo, w.mod, true);         // the latest other writer whose edit is exclusive
        const bool earlier = last_other != nullptr;                // an earlier writer for yield: not the archive writer, not the mod itself
        if (e.yield && earlier) {
            st.yielded = true;
            steps.push_back(std::move(st));
            return true;
        }
        size_t above = 0;
        if (c.live && !c.generation && fo && prev && prev->generation && t.ref.registry == "fog" && ts.size() == 1) {
            size_t at = fo->chain.size();
            while (at && fo->chain[at - 1].generation) --at;
            above = fo->chain.size() - at;
            prev = at ? &fo->chain[at - 1] : nullptr;
        }
        const Value& below = above ? (prev ? prev->after : fo->base) : cur;
        if (t.op().base_game) st.game = game_value(fo, s.base_of(t.ref));  // "base": "game": the op on the game's value
        if (!next_value(t, t.op().base_game ? st.game : below, &st.next, why)) {
            // Reward families expand only once the complete startup chain and the served copy are known. Keep a
            // provisional row: a later family pack (even another generation's) can make this relative op valid.
            // Explicit game-base entry operations are not relative to that family layer.
            const bool family = t.ref.registry == "balance" && !knowledge_rewards::family(t.ref.field).empty();
            const bool entry = c.pending_reward_family && t.ref.registry == "knowledge" && t.ref.field == "skillPoints" && !t.op().base_game;
            if (!t.op().relative() || (!family && !entry)) return c.failed_id = t.ref.id, *why = t.ref.id + ": " + *why, false;
            st.next = cur;
            why->clear();
        }
        if (last_other && (e.exclusive || excl)) {
            const bool agreed = absolute(t) && absolute(*last_other) && st.next == cur;
            const ChainRow& named = e.exclusive ? *last_other : *excl;  // the conflict is with the exclusive edit
            if (!agreed)
                return refuse_line(t, named.who, certainty_of(named.kind),
                                   "Conflict (exclusive): " + named.who + (e.exclusive ? " also writes " : " wrote ") + place_text(t) +
                                       (e.exclusive ? "; the later edit is refused" : " exclusively; the later edit is refused"));
        }
        if (c.preserve_removals && t.ref.registry == "drops" && t.ref.field == "entries") {
            State candidate; candidate.parent = &s;
            candidate.touch(t.ref).result = st.next;
            const auto bad = unsafe_item_removals(c, candidate, t.ref.id);
            if (!bad.empty()) {
                c.failed_id = t.ref.id;
                *why = "drops " + t.ref.id + ": this field target would invalidate a safe drop group alongside removal of " +
                       bad.begin()->first.id + "; the field target was not applied and the established removal is retained";
                return false;
            }
        }
        if (above) {
            fog_stack.reserve(above);
            Target stacked;
            stacked.spec = t.spec;
            for (size_t i = fo->chain.size() - above; i < fo->chain.size(); ++i) {
                const ChainRow& row = fo->chain[i];
                stacked.edit_op = &row.op;
                const Value& value = fog_stack.empty() ? st.next : fog_stack.back();
                Value next;
                if (!next_value(stacked, row.op.base_game ? row.game_base : value, &next, why))
                    return c.failed_id = t.ref.id, *why = t.ref.id + ": " + row.who + " over this edit: " + *why, false;
                fog_stack.push_back(std::move(next));
            }
        }
        if (prev && other(*prev)) {  // a line when this edit follows another writer's (not after the mod's own)
            if (absolute(t) || (t.elem() && t.list == ListOp::None && t.op().set)) {  // an element's value set is a value too (D1)
                st.line = !(st.next == below);
                st.kind = LineKind::Overridden;
            } else {
                st.line = true;
                st.kind = absolute(*prev) ? LineKind::ComposedOn : LineKind::Composed;
            }
            st.other = prev->who;
            st.other_raw_map = prev->raw_map;
            st.certainty = certainty_of(prev->kind);
            st.by_field = prev->archive_field;
        }
        steps.push_back(std::move(st));
        return true;
        }();
        if (ok) continue;
        if (!e.per_entry) return false;
        // review4 NS6: this entry alone is refused (named), the edit goes on with the others
        refuse(c, w, e, *why);
        ++refused_targets;
    }
    if (e.per_entry && refused_targets && steps.empty()) return true;  // every entry was refused, each named already
    for (Step& st : steps) {
        const Target& t = *st.t;
        if (st.yielded) {
            if (report)
                c.out.lines.push_back({LineKind::Yielded, t.ref, "", w.mod, "yielded: " + place_text(t) + " was set by an earlier writer; " + w.mod + "'s edit is not applied there"});
            continue;
        }
        if (st.supersede) {  // the other scale's writers are overridden: their chain goes, the line says it
            if (report)
                c.out.lines.push_back({LineKind::Overridden, t.ref, w.mod, st.over_who,
                                       cat({place_text(t), ": ", w.mod, " sets ", report_value_text(st.next), " over ", st.over_who, "'s ", st.over_place,
                                            " (one place in the game on two scales; the later value wins)"}),
                                       st.over_cert});
            s.fields.erase(*st.supersede);
        }
        FieldOutcome& fo = s.touch(t.ref);
        if (is_raw_field(t.ref.field)) {
            if (fo.raw.empty()) fo.raw = t.raw;
            if (!fo.raw_spec) fo.raw_spec = std::make_shared<const FieldSpec>(*t.spec);
        } else if (t.own_spec && !fo.raw_spec) {  // a raw map key's chain (dev.32 R2d): the key's spec for its kind on the entry
            fo.raw_spec = t.own_spec;
        }
        Value before = fo.result;
        ChainRow r;
        r.kind = WriterKind::Registry;
        r.raw = t.raw;
        if (t.raw_map != t.ref.field) r.raw_map = t.raw_map;  // a raw map key that is this named field's place (dev.32 R2d)
        r.mod = r.who = w.mod;
        r.stage = w.stage;
        r.source = w.source;
        r.n = e.n;
        r.op = t.op();
        r.list = t.list;
        r.list_values = t.values();
        if (t.elem()) r.element = *t.elem(), r.element_spec = t.element_spec;
        r.exclusive = e.exclusive;
        r.stand_in = e.stand_in;
        r.generation = c.generation;
        r.live = c.live;
        if (is_reward(t.ref)) r.reward_order = reward_order;
        if (r.op.base_game) r.game_base = st.game;
        r.after = st.next;
        if (fog_stack.empty()) {
            fo.chain.push_back(std::move(r));
            note_row(fo);
            fo.result = st.next;
            fo.winner = w.mod;
        } else {
            const size_t at = fo.chain.size() - fog_stack.size();
            before = at ? fo.chain[at - 1].after : fo.base;
            fo.chain.insert(fo.chain.begin() + at, std::move(r));
            for (size_t i = 0; i < fog_stack.size(); ++i) fo.chain[at + 1 + i].after = std::move(fog_stack[i]);
            resummarize(fo);
            fo.result = fo.chain.back().after;
            fo.winner = fo.chain.back().who;
            const auto& upper = fo.chain[at + 1];
            const bool replaces = absolute(upper) || upper.op.base_game;
            if (report && upper.mod != w.mod && (!replaces || !(upper.after == st.next)))
                c.out.lines.push_back({replaces ? LineKind::Overridden : absolute(t) ? LineKind::ComposedOn : LineKind::Composed,
                                       t.ref, upper.who, w.mod, cat({place_text(t), ": ", upper.who, " (generation 1) ",
                                           replaces ? "sets its value over " : "composes on ", w.mod, "'s value: ",
                                           report_value_text(st.next), " -> ", report_value_text(upper.after)})});
        }
        if (report && st.line) {
            const std::string place = place_text(t), now = report_value_text(st.next);
            // dev.32 R2d: the row below wrote this named field as a raw map key: the line says so (one target, two names)
            const std::string was = report_value_text(before) + (st.other_raw_map.empty() ? "" : " (as " + st.other_raw_map + (is_map_key(st.other_raw_map) ? ", raw map)" : ")"));
            // an archive-writer package below: the journal names the entry's resource (format 1) or this field (format 2's
            // member paths), never the value it wrote (archive_journal.h)
            std::string text = st.certainty == Certainty::Named
                                   ? cat({place, ": ", archive_writer_label(st.other), st.by_field ? " wrote this field" : " wrote this entry",
                                          " in the game's archive before Kiln; ", w.mod, "'s edit wins (D1): ", was, " -> ", now})
                               : st.kind == LineKind::Overridden ? cat({place, ": ", w.mod, " sets ", now, " over ", st.other, "'s ", was, " (the later one wins)"})
                               : st.kind == LineKind::ComposedOn ? cat({place, ": ", w.mod, "'s change composed on ", st.other, "'s value: ", was, " -> ", now})
                                                                 : cat({place, ": ", w.mod, "'s change stacks on ", st.other, "'s: ", was, " -> ", now});
            c.out.lines.push_back({st.kind, t.ref, w.mod, st.other, std::move(text), st.certainty});
            c.out.lines.back().raw_map = !t.raw_map.empty() ? t.raw_map : st.other_raw_map;
        }
    }
    return true;
}

// A Kiln field edit's writes over its entries.
std::vector<Target> field_targets(const FieldSpec& f, const Edit& e, const std::vector<std::string>& ids) {
    std::vector<Target> ts;
    std::shared_ptr<FieldSpec> el;  // an element edit: f is the list; the leaf's spec, or the plain element's (one for all)
    if (e.element.on) {
        if (!e.element.leaf.empty()) {
            if (const FieldSpec* leaf = f.element_field(e.element.leaf)) el = std::make_shared<FieldSpec>(*leaf);
        } else {
            el = std::make_shared<FieldSpec>(f);
            el->type = f.element;
            el->element_fields.clear();
        }
        if (el) el->name = e.field;
    }
    ts.reserve(ids.size());
    for (const std::string& id : ids) {
        Target t;
        t.ref = {e.registry, id, e.element.on ? e.element.list : e.field};
        t.spec = &f;
        if (e.element.on) t.element = &e.element, t.path = e.field, t.element_spec = el;
        t.edit_op = &e.op;
        t.list = e.list;
        t.list_values = &e.list_values;
        ts.push_back(std::move(t));
    }
    return ts;
}

// One raw map key of one entry as a write (dev.32 R2d): the key's own chain, typed by its kind on the entry, or the named field
// whose place it is there (BaseModel::Entry::covers), typed by that field. false + *why: refused for this entry.
bool map_target(Ctx& c, State& s, const Edit& e, const std::string& id, Target* t, std::string* why) {
    std::string map, key, kind, err;
    map_key_of(e.field, &map, &key);
    const RegistrySpec* reg = c.schema.registry(e.registry);
    const FieldSpec* mf = reg ? reg->field(map) : nullptr;
    const EntryState* es = s.entry(e.registry, id);
    const std::string place = e.registry + "[" + id + "]." + e.field;
    Value cur;
    std::vector<std::string> values;
    // what the key is across the registry, once per composition: the kind of the entries that carry it, or Kiln's own number, or
    // a clash of a mod attribute's id with the game's config (review of lane modattr-equip: refused before anything is written)
    const std::string ck = e.registry + "|" + map + "|" + key;
    const bool items_configs = e.registry == "items" && map == "configs";
    auto classify = [&]() {
        if (auto kk = c.key_kinds.find(ck); kk != c.key_kinds.end()) return kk;
        std::pair<std::string, std::vector<std::string>> found{"float", {}};
        bool carried = false;
        if (c.adopt_mini) {
            if (const auto rr = c.base.registries.find(e.registry); rr != c.base.registries.end())
                for (const BaseModel::Entry& other : rr->second)
                    if (const auto om = other.fields.find(map); om != other.fields.end() && map_cell(om->second, key, &found.first, nullptr, &found.second)) {
                        carried = true;
                        break;
                    }
        } else if (const auto rr = s.root()->regs.find(e.registry); rr != s.root()->regs.end())
            for (const EntryState& other : rr->second)
                if (const auto om = other.base.find(map); om != other.base.end() && map_cell(om->second, key, &found.first, nullptr, &found.second)) {
                    carried = true;
                    break;
                }
        if (items_configs) {
            MapKeyFacts f;
            const bool known = g_map_key_facts && g_map_key_facts(e.registry, map, key, &f);
            const uint32_t kid = static_cast<uint32_t>(std::strtoul(key.c_str() + 2, nullptr, 16));
            std::string named;
            const bool is_named = named_mod_attribute(kid, &named);
            const bool mod = f.mod || is_named;
            const bool game = carried || (known && f.game == 1);
            if (mod && game)
                found.second = {kClash, key + " is the id of " + (is_named ? "the mod attribute " + named : std::string("a mod attribute a loaded mod defines")) +
                                            " and of a config of the game's (" + (carried ? "an item carries it" : "a game program declares it") +
                                            "): items.configs cannot tell the two apart, so Kiln changes neither; the attribute needs "
                                            "another name (Attributes.Define)"};
            // a mod attribute's id, or a key no item carries and no program declares (a mod attribute its mod defines later; while
            // the game's programs are unread, only a mod attribute's): Kiln's own number
            else if (!game && (mod || (known && f.game == 0))) found.second = {kKilnValued};
        }
        return c.key_kinds.emplace(ck, std::move(found)).first;
    };
    if (items_configs) {
        const auto kk = classify();
        if (kk->second.second.size() == 2 && kk->second.second[0] == kClash)
            return *why = place + ": " + kk->second.second[1] + "; this edit was not applied", false;
    }
    const auto mb = es ? es->base.find(map) : std::map<std::string, Value>::const_iterator{};
    if (!es || !mf || mb == es->base.end() || !map_cell(mb->second, key, &kind, &cur, &values)) {
        if (!es || !mf || !mf->adds_keys || mb == es->base.end())
            return *why = place + ": this " + (e.registry == "buffs" ? std::string("buff") : "entry") + " carries no config " + key +
                          " (a raw map edits the configs an entry has, it adds none); this edit was not applied", false;
        // attr-gear R2 (items.configs): a key the entry lacks is added by an absolute value (the entry's own value: none, so a
        // relative op has no number to change), typed by the key's kind on the registry's entries that carry it, else a number (the
        // live back-end builds the config from the game's data for the id and refuses what its storage does not hold)
        const auto kk = classify();
        kind = kk->second.first, values = kk->second.second, cur = Value{};
        if (values.size() == 1 && values[0] == kKilnValued) {
            values.clear();
            // it counts from 0 below the registry: relative edits compose over it, as over any number the entry has
            if (EntryState* own = s.entry(e.registry, id)) own->base.try_emplace(e.field, Value::number(0));
        }
    }
    t->raw_map = e.field;
    t->own = true;
    if (const auto cov = es->covers.find(e.field); cov != es->covers.end()) {  // one value with a named field: its chain
        const FieldSpec* nf = reg->field(cov->second);
        if (!nf || nf->read_only || nf->ops == FieldOps::None)
            return *why = place + " is " + e.registry + "." + cov->second + " on this entry, which takes no edit; this edit was not applied", false;
        t->ref = {e.registry, id, cov->second};
        t->spec = nf;
        if (!op_of(e.map_op, *nf, &t->own_op, &err)) return *why = place + " (" + e.registry + "." + cov->second + " on this entry): " + err, false;
        if (nf->ops == FieldOps::Set && t->own_op.relative()) return *why = place + " (" + e.registry + "." + cov->second + ") takes a value only", false;
        return true;
    }
    auto spec = std::make_shared<FieldSpec>(map_key_spec(e.field, kind, values, mf->applies));
    if (spec->read_only)
        return *why = place + ": a " + kind + " config is read, not written, in the raw map (kiln.gamedata's own paths edit it); this edit was not applied", false;
    t->ref = {e.registry, id, e.field};
    t->own_spec = spec;
    t->spec = spec.get();
    if (!op_of(e.map_op, *spec, &t->own_op, &err)) return *why = place + ": " + err, false;
    return true;
}

// A covered member as a cover key (BaseModel::raw_cover): the regmap may spell it as the game does ("maxStackSize"); the
// stage keys it like a raw path ("maxstacksize").
std::string cover_key(const std::string& k) {
    std::string key, err;
    return raw_key(k, &key, &err) ? key : lower(k);
}

// One raw path of one entry as a write: a covered member is its Kiln field's place (an element of a covered list is an
// element edit on that list's chain); any other member is resolved on this build and typed by its own spec. false + *why:
// refused.
bool raw_target(Ctx& c, State& s, const std::string& reg, const std::string& id, const RawWrite& rw, Target* t, std::string* why) {
    const auto covers = c.cover.find(reg);
    auto covered = [&](const std::string& key) -> const BaseModel::Cover* {
        if (covers == c.cover.end()) return nullptr;
        const auto k = covers->second.find(key);
        return k == covers->second.end() ? nullptr : &k->second;
    };
    const BaseModel::Cover* cover = covered(rw.key);
    t->raw = rw.path;
    std::string err;
    if (!cover)  // inside a covered member: "perkids[2]" in perkids, "list[1].x" in list
        for (size_t at = rw.key.find('['); at != std::string::npos; at = rw.key.find('[', at + 1)) {
            const BaseModel::Cover* outer = covered(rw.key.substr(0, at));
            if (!outer) continue;
            const FieldSpec* lf = c.schema.registry(reg)->field(outer->field);
            const size_t close = rw.key.find(']', at);
            const std::string rest = close == std::string::npos ? "" : rw.key.substr(close + 1);
            if (outer->converted || !lf || lf->type != FieldType::List || !rest.empty() || close == std::string::npos)
                return *why = id + ": raw path \"" + rw.path + "\" is inside Kiln field " + reg + "." + outer->field +
                              (outer->converted ? ", which Kiln converts" : "") + ": edit " + outer->field + " (an element: " + outer->field + "[n]) instead", false;
            if (lf->read_only || lf->ops == FieldOps::None) return *why = id + ": raw path \"" + rw.path + "\" is in " + reg + "." + outer->field + ", which is read-only", false;
            t->own_el = true;
            t->own_element.on = true;
            t->own_element.list = outer->field;
            t->own_element.index = static_cast<uint32_t>(std::stoul(rw.key.substr(at + 1, close - at - 1)));  // raw_key: at most 9 digits
            t->path = outer->field + "[" + std::to_string(t->own_element.index) + "]";
            auto el = std::make_shared<FieldSpec>(*lf);
            el->type = lf->element;
            el->element_fields.clear();
            el->name = t->path;
            if (el->type == FieldType::Struct) return *why = id + ": raw path \"" + rw.path + "\" is a whole element of " + reg + "." + outer->field + ": edit its fields instead", false;
            t->element_spec = el;
            t->ref = {reg, id, outer->field};
            t->spec = lf;
            t->own = true;
            if (!op_of(rw.op, *el, &t->own_op, &err)) return *why = id + ": raw path \"" + rw.path + "\" (" + t->path + "): " + err, false;
            return true;
        }
    if (cover && !cover->converted) {
        const FieldSpec* f = c.schema.registry(reg)->field(cover->field);
        if (!f) return *why = id + ": raw path \"" + rw.path + "\" maps to " + reg + "." + cover->field + ", which the schema does not have", false;
        if (f->read_only || f->ops == FieldOps::None) return *why = id + ": raw path \"" + rw.path + "\" is the member of " + reg + "." + cover->field + ", which is read-only", false;
        if (f->type == FieldType::List) return *why = id + ": raw path \"" + rw.path + "\" is the list " + reg + "." + cover->field + ": change it with list ops on that field", false;
        t->ref = {reg, id, cover->field};
        t->spec = f;
        t->own = true;
        if (!op_of(rw.op, *f, &t->own_op, &err)) return *why = id + ": raw path \"" + rw.path + "\" (" + reg + "." + cover->field + "): " + err, false;
        if (f->ops == FieldOps::Set && t->own_op.relative()) return *why = id + ": raw path \"" + rw.path + "\" (" + reg + "." + cover->field + ") takes a value only", false;
        return true;
    }
    const RawMember* m = s.raw_member(c.base, reg, id, rw.key, &err);
    if (!m)
        return *why = id + ": raw path \"" + rw.path + "\" does not resolve on this game build (" + err +
                      "); raw paths are the Advanced tier, checked per entry: this edit was not applied", false;
    if (m->spec.read_only) return *why = id + ": raw path \"" + rw.path + "\" is read-only on this game build", false;
    t->ref = {reg, id, raw_field(rw.key)};
    t->spec = &m->spec;
    if (cover) t->conv_field = cover->field;
    t->own = true;
    if (!op_of(rw.op, m->spec, &t->own_op, &err)) return *why = id + ": raw path \"" + rw.path + "\": " + err, false;
    return true;
}

// The place a refusal names: the registry, the entry (the one that failed, else an exact selector's, else an add's id), the
// Kiln field or raw path.
void refuse(Ctx& c, const Who& w, const Edit& e, const std::string& why) {
    Refusal r{w.mod, w.source, w.stage, e.n, why, "", e.registry, "", "", false};
    r.raw = !e.element.on && e.field.empty() && !e.raw.empty();
    r.field = e.element.on || !e.field.empty() ? e.field : r.raw ? e.raw.front().path : "";
    if (!c.failed_id.empty()) r.id = c.failed_id;
    else if (e.entry == EntryOp::Add) r.id = e.add_id;
    else if (!e.select.id.empty() && e.select.id.find_first_of("*?") == std::string::npos)
        r.id = e.select.id.find(':') == std::string::npos ? "game:" + lower(e.select.id) : lower(e.select.id);
    c.failed_id.clear();
    c.out.refused.push_back(std::move(r));
}

// A value a field can take (code batches bypass the IR reader's checks): its type, its range, a list's size.
bool value_fits(const Value& v, const FieldSpec& f, std::string* why, bool element = false) {
    const FieldType t = element ? f.element : f.type;
    auto range = [&](double d) {
        if (!std::isfinite(d)) return *why = f.name + ": not a finite number", false;
        if ((f.min && d < *f.min) || (f.max && d > *f.max)) return *why = f.name + ": " + v.text_of() + " is outside the field's range", false;
        return true;
    };
    switch (t) {
        case FieldType::Int:
            if (v.kind != Value::Int) return *why = f.name + ": a whole number is expected", false;
            return range(static_cast<double>(v.i));
        case FieldType::Float:
            if (!v.numeric()) return *why = f.name + ": a number is expected", false;
            return range(v.as_double());
        case FieldType::Bool:
            return v.kind == Value::Bool || (*why = f.name + ": true or false is expected", false);
        case FieldType::Enum:
            if (v.kind == Value::Text && ((f.enum_values.empty() && f.open_enum && !v.t.empty()) ||
                                          std::find(f.enum_values.begin(), f.enum_values.end(), v.t) != f.enum_values.end()))
                return true;
            return *why = f.name + ": one of the schema's names is expected", false;
        case FieldType::Id:
            if (v.kind == Value::None && f.optional) return true;  // an optional reference left empty
            return (v.kind == Value::Text && v.t.find(':') != std::string::npos) || (*why = f.name + ": an id is expected", false);
        case FieldType::Flags:
            if (v.kind != Value::List) return *why = f.name + ": a list of names is expected", false;
            for (const Value& x : v.list)
                if (x.kind != Value::Text || std::find(f.enum_values.begin(), f.enum_values.end(), x.t) == f.enum_values.end())
                    return *why = f.name + ": one of the schema's names is expected", false;
            return true;
        case FieldType::Struct:
            if (v.kind != Value::Struct) return *why = f.name + ": an element with fields is expected", false;
            for (size_t k = 0; k < v.keys.size(); ++k) {
                const FieldSpec* leaf = f.element_field(v.keys[k]);
                if (!leaf) return *why = f.name + ": an element has no field \"" + v.keys[k] + "\"", false;
                if (!value_fits(v.list[k], *leaf, why)) return false;
            }
            return true;
        default:
            if (element || v.kind != Value::List) return *why = f.name + ": a list is expected", false;
            if (f.max_items && v.list.size() > f.max_items)
                return *why = f.name + ": at most " + std::to_string(f.max_items) + " values, not " + std::to_string(v.list.size()), false;
            if (v.list.size() < f.min_items)
                return *why = f.name + ": at least " + std::to_string(f.min_items) + (f.min_items == 1 ? " value" : " values") + ", not " + std::to_string(v.list.size()), false;
            for (const Value& x : v.list)
                if (!value_fits(x, f, why, true)) return false;
            return true;
    }
}

// The field an edit's report lines name: its Kiln field, or its first raw path's chain.
std::string edit_field(const Edit& e) { return e.raw.empty() ? e.field : raw_field(e.raw.front().key); }

// 32.37 lane G: an alter or final edit of the shown texts of the entries it selects. Only an entry a mod added through the registry
// takes it (its definition carries the texts: the start's own, so a later entry point's edit is RestartRequired, registry_live.cpp): a
// game entry's texts are the game's loca tags, shared with whatever else names them, and an entry an older front-end defined (a
// block, NewContent.Register, kiln.gamedata define) has the texts its definition gives. All or nothing over the selection (an entry
// point's per-entry edit refuses that entry alone). A later edit's languages replace those languages of the slot; the others stay.
// A later text for every language ("*") replaces them all (both added entries and game entries): a language an earlier mod named
// is picked before "*".
void run_texts(Ctx& c, State& s, const Who& w, const Edit& e, const std::vector<std::string>* resolved) {
    const RegistrySpec* reg = c.schema.registry(e.registry);
    for (const auto& [slot, t] : e.texts)
        if (!reg->texts.count(slot)) return refuse(c, w, e, e.registry + ": its entries take no " + slot);
    std::vector<std::string> ids;
    if (resolved) {
        for (const std::string& id : *resolved)
            if (const EntryState* x = s.entry(e.registry, id); x && !x->removed) ids.push_back(id);
    } else {
        std::string why, dropped_by;
        if (!select(StateView(s, &c.schema), c.schema, s, e.registry, e.select, &ids, &why, &dropped_by)) return refuse(c, w, e, why);
        if (!dropped_by.empty()) return;
    }
    std::vector<std::string> take, take_game;
    for (const std::string& id : ids) {
        const EntryState* x = s.entry(e.registry, id);
        if (!x) continue;
        std::string why;
        if (!x->added && e.game_texts) {  // 0.2.0-dev.33.3 F: the opt-in by exact id (ir.cpp): this one game entry's own texts
            take_game.push_back(id);
            continue;
        }
        if (!x->added) why = e.registry + " " + id + " is a game entry: its name and description are the game's own texts (shared with what "
                             "else names them), which the registry does not change; add an entry like it with its own";
        else if (x->adopted) why = e.registry + " " + id + " was defined by an older front-end (a block, NewContent.Register, kiln.gamedata "
                                   "define): its name and description are its definition's; change them there";
        if (why.empty()) {
            take.push_back(id);
            continue;
        }
        c.failed_id = id;
        if (!e.per_entry) return refuse(c, w, e, why);
        refuse(c, w, e, why);
    }
    for (const std::string& id : take) {
        EntryState* x = s.entry(e.registry, id);
        for (const auto& [slot, t] : e.texts) {
            if (t.count("*")) x->texts[slot].clear();
            for (const auto& [lang, text] : t) x->texts[slot][lang] = text;
            x->texts_by[slot].push_back(w.mod);
        }
    }
    // 0.2.0-dev.33.3 F: a game entry's own texts. Another mod's text of the same slot and language is overridden (a conflict line
    // naming both); a mod's own earlier text is simply replaced.
    for (const std::string& id : take_game) {
        EntryState* x = s.entry(e.registry, id);
        GameTexts& g = x->game_texts;
        const auto overridden = [&](const std::string& slot, const std::string& lang, const std::string& who) {
            if (!who.empty() && who != w.mod)
                c.out.lines.push_back({LineKind::Overridden, {e.registry, id, slot}, w.mod, who,
                                       "overridden: " + e.registry + " " + id + "'s " + slot + " in language " + lang + " was " + who +
                                           "'s; " + w.mod + "'s shows (the later in load order)", Certainty::Certain, {}});
        };
        for (const auto& [slot, t] : e.texts) {
            if (t.count("*")) {
                std::erase_if(g.by[slot], [&](const auto& earlier) {
                    if (t.count(earlier.first)) return false;  // replaced below, language by language
                    overridden(slot, earlier.first, earlier.second);
                    return true;
                });
                g.texts[slot].clear();
            }
            for (const auto& [lang, text] : t) {
                std::string& who = g.by[slot][lang];
                overridden(slot, lang, who);
                g.texts[slot][lang] = text;
                who = w.mod;
            }
        }
        if (std::find(g.mods.begin(), g.mods.end(), w.mod) == g.mods.end()) g.mods.push_back(w.mod);
        c.game_text_refs.insert({e.registry, id});
    }
}

// One edit at its mod's turn on state s. resolved: the entries a final edit named on its mod's own copy (else resolved here).
void run_edit(Ctx& c, State& s, const Who& w, const Edit& e, bool report, const std::vector<std::string>* resolved) {
    const RegistrySpec* reg = c.schema.registry(e.registry);
    if (!reg) return refuse(c, w, e, "no registry \"" + e.registry + "\"");
    if (e.entry == EntryOp::Add) {  // all or nothing: the entry and every field it is given, or none of it
        if (w.stage != Stage::Add) return refuse(c, w, e, "an entry is added in stage add");
        if (e.add_id.rfind(w.mod + ":", 0) != 0) return refuse(c, w, e, "an added entry's id is \"" + w.mod + ":<name>\"");
        if (lower(e.add_id) != e.add_id) return refuse(c, w, e, "an added entry's id is lower case (Kiln ids are), not \"" + e.add_id + "\"");
        const std::string name = e.add_id.substr(w.mod.size() + 1);
        if (name.empty() || e.add_id.size() > 256 || !std::all_of(name.begin(), name.end(), [](unsigned char ch) {
                return (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '_' || ch == '-';
            })) return refuse(c, w, e, "an added entry's id is <mod>:<name>, at most 256 characters; name uses a-z, 0-9, '.', '_' or '-'");
        if (s.entry(e.registry, e.add_id)) return refuse(c, w, e, "the id " + e.add_id + " is taken (ids are never reused)");
        auto refuse_add = [&](const std::string& why) {  // a reference to this id names why it is not there
            c.refused_add.try_emplace({e.registry, e.add_id}, why);
            refuse(c, w, e, why);
        };
        // given: the entry's own field values (rows its back-ends write); defined: a read-only field its definition takes (G6,
        // given_at_add: an added recipe's station, an added station's item, an added node's links), the entry's own base value
        std::vector<std::pair<const FieldSpec*, Value>> given, defined;
        for (const auto& [k, v] : e.add_fields) {
            const FieldSpec* f = reg->field(k);
            std::string why;
            if (!f) return refuse_add(e.registry + " has no field \"" + k + "\"; the entry is not added");
            if (f->read_only && !given_at_add(e.registry, k)) return refuse_add(e.registry + "." + k + " is read-only; the entry is not added");
            if (!value_fits(v, *f, &why)) return refuse_add(why + "; the entry is not added");
            (f->read_only ? defined : given).emplace_back(f, v);
        }
        EntryState n;
        n.id = e.add_id;
        n.added = true;
        n.adopted = w.source.rfind("front-end:", 0) == 0;
        n.like = lower(e.like);
        if (!n.like.empty()) {
            const EntryState* l = s.entry(e.registry, n.like);
            if (!l || l->removed) return refuse_add("like: no entry " + e.like + " in " + e.registry);
            n.traits = l->traits;
            n.base = l->base;
            for (auto it = s.fields.lower_bound({e.registry, n.like, ""}); it != s.fields.end() && it->first.registry == e.registry && it->first.id == n.like; ++it)
                n.base[it->first.field] = it->second.result;
        }
        for (const auto& [f, v] : defined) n.base[f->name] = v;
        // 32.37 lane G: its shown texts (a copy of another added entry starts from that one's, as its values do)
        if (!n.like.empty())
            if (const EntryState* l = s.entry(e.registry, n.like); l && l->added && !l->adopted) n.texts = l->texts, n.texts_by = l->texts_by;
        for (const auto& [slot, t] : e.texts) {
            if (!reg->texts.count(slot)) return refuse_add(e.registry + ": its entries take no " + slot + "; the entry is not added");
            n.texts[slot] = t;
            n.texts_by[slot] = {w.mod};
        }
        s.add_entry(e.registry, std::move(n));
        if (report) c.out.added.push_back({e.registry, e.add_id});
        c.adders[{e.registry, e.add_id}] = {w.mod, w.source, e.n};
        for (const auto& [f, v] : given) {  // a fresh entry: no other writer, nothing to refuse
            Edit set;
            set.n = e.n;
            set.registry = e.registry;
            set.field = f->name;
            set.op.set = true;
            set.op.value = v;
            std::string why;
            apply_targets(c, s, w, set, field_targets(*f, set, {e.add_id}), report, &why);
        }
        return;
    }
    if (w.stage == Stage::Add) return refuse(c, w, e, "stage add adds entries; field edits belong in alter or final");
    if (e.entry == EntryOp::None && !e.texts.empty()) return run_texts(c, s, w, e, resolved);
    if (e.entry != EntryOp::Remove && e.raw.empty() && !reg->field(e.element.on ? e.element.list : e.field)) return refuse(c, w, e, e.registry + " has no field \"" + e.field + "\"");
    if (e.entry == EntryOp::None && e.raw.empty() && !e.map_key) {
        std::string why;
        if (!ops_allow(*reg->field(e.element.on ? e.element.list : e.field), e, &why)) return refuse(c, w, e, why);
    }
    if (e.element.on && !reg->field(e.element.list)->element_field(e.element.leaf) && !e.element.leaf.empty())
        return refuse(c, w, e, e.registry + "." + e.element.list + "'s elements have no field \"" + e.element.leaf + "\"");
    std::vector<std::string> ids;
    if (resolved) {  // a final edit: entries another mod's final removed since are dropped
        for (const std::string& id : *resolved) {
            const EntryState* x = s.entry(e.registry, id);
            if (x && !x->removed) ids.push_back(id);
            else if (x && report)
                c.out.lines.push_back({LineKind::Dropped, {e.registry, id, edit_field(e)}, x->removed_by, w.mod,
                                       "dropped: " + id + " was removed by " + x->removed_by + "; " + w.mod + "'s edit into it is not applied"});
        }
    } else {
        std::string why, dropped_by;
        if (!select(StateView(s, &c.schema), c.schema, s, e.registry, e.select, &ids, &why, &dropped_by)) return refuse(c, w, e, why);
        if (!dropped_by.empty()) {
            if (report)
                c.out.lines.push_back({LineKind::Dropped, {e.registry, e.select.id, edit_field(e)}, dropped_by, w.mod,
                                       "dropped: " + e.select.id + " was removed by " + dropped_by + "; " + w.mod + "'s edit into it is not applied"});
            return;
        }
    }
    if (e.entry == EntryOp::Remove) {
        for (const std::string& id : ids) {
            EntryState* x = s.entry(e.registry, id);
            if (!x || x->removed) continue;
            x->removed = true;
            x->removed_by = w.mod;
            if (report) {
                c.out.removed.push_back({e.registry, id});
                c.out.removals[{e.registry, id}] = {w.mod, w.source, w.stage, e.n, "hidden by " + w.mod};
            }
        }
        return;
    }
    std::vector<Target> ts;
    if (!e.raw.empty()) {  // the Advanced tier: every path of every entry resolves, or the edit is refused whole
        for (const std::string& id : ids)
            for (const RawWrite& rw : e.raw) {
                Target t;
                std::string why;
                if (!raw_target(c, s, e.registry, id, rw, &t, &why)) return c.failed_id = id, refuse(c, w, e, why);
                ts.push_back(std::move(t));
            }
    } else if (e.map_key) {  // dev.32 R2d: one key of each entry's raw map, typed per entry by the key's kind there
        for (const std::string& id : ids) {
            Target t;
            std::string why;
            if (map_target(c, s, e, id, &t, &why)) {
                ts.push_back(std::move(t));
                continue;
            }
            c.failed_id = id;
            if (!e.per_entry) return refuse(c, w, e, why);  // an edit is all or nothing over its selection
            refuse(c, w, e, why);                           // review4 NS6: an entry point's edit refuses this entry alone
        }
        if (ts.empty()) return;
    } else {
        ts = field_targets(*reg->field(e.element.on ? e.element.list : e.field), e, ids);
        // attr-gear: a field that is one value with another (regmap "sameAs": items.chargeTime and drawTime, arrowSpeed and
        // launch.speed) composes in that field's chain, as a raw map key that is a named field's place does (P113): the later edit
        // wins and Conflicts names both; the row keeps the name the edit used
        if (!e.element.on)
            if (const auto sa = c.base.same_as.find(e.registry); sa != c.base.same_as.end())
                if (const auto to = sa->second.find(e.field); to != sa->second.end())
                    if (const FieldSpec* pf = reg->field(to->second))
                        for (Target& t : ts) t.raw_map = e.field, t.ref.field = to->second, t.spec = pf;
    }
    std::string why;
    if (!apply_targets(c, s, w, e, ts, report, &why)) refuse(c, w, e, why);
}

// One mod's turn in a stage. Its code reads seen: the resolved view as of the end of the previous stage (never this stage's
// pending edits, its own included), so every mod's callback of one stage reads the same values, whatever the order.
void run_mod(Ctx& c, State& s, const ModInput& m, Stage stage, const State& seen) {
    std::string bad_id;
    if (!mod_id_ok(m.id, &bad_id)) {  // "game", "kiln", or no Kiln mod id: it mints no ids and edits nothing
        auto refuse_all = [&](const Batch& b) {
            for (const Edit& e : b.edits) refuse(c, {m.id, b.source, stage}, e, "mod id " + bad_id);
        };
        for (const Batch& b : m.batches)
            if (b.stage == stage) refuse_all(b);
        if (m.code) {
            Batch cb;
            cb.source = "code";
            m.code(stage, StateView(seen, &c.schema), &cb);
            refuse_all(cb);
        }
        return;
    }
    for (const Batch& b : m.batches) {
        if (b.stage != stage) continue;
        const Who w{m.id, b.source, stage};
        if (b.mod != m.id) {
            for (const Edit& e : b.edits) refuse(c, w, e, "a batch of mod " + b.mod + " in " + m.id + "'s place");
            continue;
        }
        for (const Edit& e : b.edits) run_edit(c, s, w, e, true, nullptr);
    }
    if (m.code) {
        Batch cb;
        cb.mod = m.id;
        cb.stage = stage;
        cb.source = "code";
        m.code(stage, StateView(seen, &c.schema), &cb);
        const Who w{m.id, cb.source, stage};
        for (const Edit& e : cb.edits) run_edit(c, s, w, e, true, nullptr);
    }
}

}  // namespace

namespace {

// ---- references (mod-dev feedback adopted for P1) ----
// An entry whose reference (an id field, a list of ids, an id leaf of a list's elements, into a registry of this schema)
// names a refused, removed, retired or missing entry is refused too, per entry, with the cause chain. Runs after the stage;
// a refusal can make another entry's reference bad, so it runs until nothing changes.

using Ref = std::pair<std::string, std::string>;  // the place in the value ("inputs[0].item"), the id as written

void refs_of(const Schema& schema, const FieldSpec& f, const Value& v, const std::string& path, std::vector<Ref>* out) {
    // "templates" (items.placedTemplate, creatures.favoriteBait): Kiln's table of every template, no schema registry; a mod's own template
    // is an entry of a template registry (kTemplateRegistries, why_gone)
    auto known = [&](const std::string& reg) { return !reg.empty() && (schema.registry(reg) || reg == "templates"); };
    if (f.type == FieldType::Id) {
        if (v.kind == Value::Text && known(f.ref)) out->emplace_back(path, v.t);
        return;
    }
    if (f.type != FieldType::List || v.kind != Value::List) return;
    for (size_t i = 0; i < v.list.size(); ++i) {
        const Value& x = v.list[i];
        const std::string at = path + "[" + std::to_string(i) + "]";
        if (f.element == FieldType::Id && x.kind == Value::Text && known(f.ref)) out->emplace_back(at, x.t);
        if (f.element == FieldType::Struct && x.kind == Value::Struct)
            for (size_t k = 0; k < x.keys.size(); ++k)
                if (const FieldSpec* leaf = f.element_field(x.keys[k]); leaf && leaf->type == FieldType::Id && x.list[k].kind == Value::Text && known(leaf->ref))
                    out->emplace_back(at + "." + x.keys[k], x.list[k].t);
    }
}

bool has_refs(const Schema& schema, const FieldSpec& f) {
    // "templates" (items.placedTemplate, creatures.favoriteBait): Kiln's table of every template, no schema registry; a mod's own template
    // is an entry of a template registry (kTemplateRegistries, why_gone)
    auto known = [&](const std::string& reg) { return !reg.empty() && (schema.registry(reg) || reg == "templates"); };
    if (f.type == FieldType::Id || (f.type == FieldType::List && f.element == FieldType::Id)) return known(f.ref);
    if (f.type == FieldType::List && f.element == FieldType::Struct)
        for (const FieldSpec& leaf : f.element_fields)
            if (leaf.type == FieldType::Id && known(leaf.ref)) return true;
    return false;
}

// The registry a reference at path points into (the field's, or its element leaf's).
std::string ref_registry(const FieldSpec& f, const std::string& path) {
    if (f.type != FieldType::List || f.element != FieldType::Struct) return f.ref;
    const size_t dot = path.rfind('.');
    const FieldSpec* leaf = dot == std::string::npos ? nullptr : f.element_field(path.substr(dot + 1));
    return leaf ? leaf->ref : std::string();
}

// "" when the entry is there (or cannot be judged here); else why not, as a reference to it says it. A game id this base
// has not got is S5's to judge (its model holds the game's data; this one may be partial), so only a mod's id counts as
// missing here.
std::string why_gone_in(const Ctx& c, const State& s, const std::string& reg, const std::string& id) {
    const std::string key = lower(id);
    const EntryState* e = s.entry(reg, key);
    const auto refused = c.refused_add.find({reg, key});
    if (!e) return refused != c.refused_add.end() ? "refused: " + refused->second : key.rfind("game:", 0) == 0 ? "" : "does not exist";
    if (!e->removed) return "";
    if (e->retired) return "is retired";
    if (!e->removed_in.empty()) return "was removed by game build " + e->removed_in;
    if (refused != c.refused_add.end()) return "refused: " + refused->second;
    return "was removed by " + e->removed_by;
}
// A reference's target gone, or "" when it stands. A "templates" reference also names an entry of the registries whose entries are
// templates (kTemplateRegistries): a mod's own template is an impacts, creatures or storage entry, never a templates one.
std::string why_gone(const Ctx& c, const State& s, const std::string& reg, const std::string& id) {
    const std::string why = why_gone_in(c, s, reg, id);
    if (why.empty() || reg != "templates") return why;
    const std::string key = lower(id);
    for (const char* r : kTemplateRegistries) {
        if (!s.entry(r, key) && !c.refused_add.count({r, key})) continue;
        return why_gone_in(c, s, r, id);  // the template's own registry says whether it stands
    }
    return why;
}

// One chain row over value v (its field's spec f). false + *why: it no longer applies there.
bool apply_row(const ChainRow& r, const Value& v, const FieldSpec& f, Value* out, std::string* why) {
    if (r.element.on) return r.element_spec && element_step(r.element, r.op, *r.element_spec, v, out, why);
    if (r.list != ListOp::None) return *out = list_step(r.list, r.list_values, v, &f), true;
    if (!op_result(r.op, v, f, out, why)) return false;
    return true;
}

// A cause text cut to fit (at most about 1 KiB with its prefix), keeping its first links and its root cause.
std::string bounded(const std::string& text, const std::string& root) {
    if (text.size() <= 700) return text;
    size_t cut = 480;
    while (cut > 0 && (static_cast<unsigned char>(text[cut]) & 0xC0) == 0x80) --cut;
    std::string r = root.size() > 300 ? root.substr(0, 300) : root;
    size_t rc = r.size();
    while (rc > 0 && rc < root.size() && (static_cast<unsigned char>(r[rc]) & 0xC0) == 0x80) --rc;
    return text.substr(0, cut) + " ... (root: " + r.substr(0, rc) + ")";
}

// An item removal is indivisible: do not hide its loot/recipes while leaving unsafe drop groups behind.
std::map<EntryRef, std::string> unsafe_item_removals(const Ctx& c, const State& s, const std::string& table_id) {
    std::set<std::string> hidden = c.protected_items;
    for (const auto& ref : c.out.removed) if (ref.registry == "items") hidden.insert(ref.id);
    std::map<EntryRef, std::string> bad;
    if (hidden.empty() || !c.schema.registry("drops")) return bad;
    if (!c.base.registries.count("drops")) {
        for (const auto& id : hidden) bad[{"items", id}] = "drop tables were not read for removal safety on this build";
        return bad;
    }
    for (const auto& table : c.base.registries.at("drops")) {
        if (!table_id.empty() && table.id != table_id) continue;
        const Value value = s.current({"drops", table.id, "entries"});
        if (value.kind != Value::List) continue;
        auto hidden_id = [&](const Value& entry) -> std::string {
            const auto* item = entry.leaf("item");
            return item && item->kind == Value::Text && hidden.count(item->t) ? item->t : "";
        };
        bool touched = std::any_of(value.list.begin(), value.list.end(), [&](const auto& entry) { return !hidden_id(entry).empty(); });
        if (!touched) continue;
        size_t covered = 0; bool valid = true;
        for (const auto& [first, count] : table.drop_groups) {
            if (first != covered || first > value.list.size() || count > value.list.size() - first) { valid = false; break; }
            covered += count;
        }
        if (!valid || table.drop_groups.empty() || covered != value.list.size()) {
            for (const auto& entry : value.list) if (const auto id = hidden_id(entry); !id.empty())
                bad[{"items", id}] = "drop grouping of " + table.id + " is not proven on this build";
            continue;
        }
        for (const auto& [first, count] : table.drop_groups) {
            std::set<std::string> removed;
            bool viable = false;
            for (size_t i = first; i < first + count; ++i) {
                const auto& entry = value.list[i];
                const auto id = hidden_id(entry);
                if (!id.empty()) { removed.insert(id); continue; }
                const auto* chance = entry.leaf("chance"); const auto* weight = entry.leaf("weight"); const auto* max = entry.leaf("count.max");
                viable = viable || (chance && weight && max && chance->as_double() > 0 && weight->as_double() > 0 && max->as_double() > 0);
            }
            if (!viable) for (const auto& id : removed)
                bad[{"items", id}] = "drop group of " + table.id + " would have nothing that can spawn with a positive weight; item removal was not applied";
        }
    }
    return bad;
}

void refuse_unsafe_item_removals(Ctx& c, State& s) {
    for (const auto& [ref, reason] : unsafe_item_removals(c, s)) {
        const auto removal = c.out.removals.find(ref);
        if (removal == c.out.removals.end()) continue;
        c.out.refused.push_back({removal->second.mod, removal->second.source, removal->second.stage, removal->second.n,
                                reason, "", ref.registry, ref.id, ""});
        if (auto* entry = s.entry(ref.registry, ref.id)) { entry->removed = false; entry->removed_by.clear(); }
        std::erase(c.out.removed, ref); c.out.removals.erase(removal);
    }
}

// A list that holds at least min_items values (difficultyUi's sliders, 0.2.0-dev.33.17: an empty slider draws nothing and its keys
// read a value from past the list) is held to it as every stage left it, not after each edit, so a clear and the appends that
// fill it again (C#'s Clear() then Append()) still compose. A list that ends shorter loses its last Kiln edits, newest first, until
// it holds enough again (or none is left: then the game's list stays), each refused and named; old paths are never refused here.
void refuse_short_lists(Ctx& c, State& s) {
    for (auto it = s.fields.begin(); it != s.fields.end();) {
        FieldOutcome& fo = it->second;
        const FieldRef& fr = it->first;
        const RegistrySpec* reg = c.schema.registry(fr.registry);
        const FieldSpec* f = reg && !is_raw_field(fr.field) ? reg->field(fr.field) : nullptr;
        const auto shorter = [&] { return fo.result.kind == Value::List && fo.result.list.size() < f->min_items; };
        if (!f || !f->min_items || !shorter()) { ++it; continue; }
        const size_t left = fo.result.list.size();
        std::set<std::string> dropped_mods;
        while (shorter() && !fo.chain.empty() && fo.chain.back().kind == WriterKind::Registry && !fo.chain.back().mod.empty()) {
            const ChainRow r = std::move(fo.chain.back());
            fo.chain.pop_back();
            fo.result = evaluate(fo.chain, fo.base, *f);
            dropped_mods.insert(r.mod);
            c.out.refused.push_back({r.mod, r.source, r.stage, r.n,
                                     fr.registry + "." + f->name + " would be left with " + std::to_string(left) + (left == 1 ? " value" : " values") +
                                         "; it holds at least " + std::to_string(f->min_items) + "; this edit was not applied",
                                     "", fr.registry, fr.id, f->name});
        }
        if (dropped_mods.empty()) { ++it; continue; }
        resummarize(fo);
        const auto last = std::find_if(fo.chain.rbegin(), fo.chain.rend(), [](const ChainRow& r) { return r.kind != WriterKind::ArchiveWriter; });
        fo.winner = last == fo.chain.rend() ? std::string() : last->who;
        std::erase_if(c.out.lines, [&](const Line& l) { return l.field == fr && (dropped_mods.count(l.winner) || dropped_mods.count(l.loser)); });
        it = last == fo.chain.rend() ? s.fields.erase(it) : std::next(it);
    }
}

void check_references(Ctx& c, State& s, bool fields_only = false) {
    std::map<std::string, std::vector<const FieldSpec*>> fields;  // registry -> its fields with references (lists, not leaf rows)
    for (const auto& [name, reg] : c.schema.registries)
        for (const auto& [fname, f] : reg.fields)
            if (fname.find("[]") == std::string::npos && has_refs(c.schema, f)) fields[name].push_back(&f);
    std::map<EntryRef, std::string> roots;  // a refused add's root cause
    // the bad references of a value: (place, id, why), and the ids alone
    auto bad_of = [&](const FieldSpec& f, const Value& v, std::vector<std::tuple<std::string, std::string, std::string>>* out) {
        std::vector<Ref> refs;
        refs_of(c.schema, f, v, f.name, &refs);
        for (const auto& [path, id] : refs) {
            const std::string why = why_gone(c, s, ref_registry(f, path), id);
            if (!why.empty()) out->emplace_back(path, id, why);
        }
    };
    auto bad_ids = [&](const FieldSpec& f, const Value& v) {
        std::vector<std::tuple<std::string, std::string, std::string>> b;
        bad_of(f, v, &b);
        std::set<std::string> ids;
        for (const auto& x : b) ids.insert(lower(std::get<1>(x)));
        return ids;
    };
    auto cause = [&](const FieldSpec& f, const std::tuple<std::string, std::string, std::string>& b, std::string* root) {
        const auto& [path, id, why] = b;
        const auto r = roots.find({ref_registry(f, path), lower(id)});
        *root = r != roots.end() ? r->second : id + " " + why;
        return bounded(path + " " + id + " " + why, *root);
    };
    // every entry with references once; then the entries naming one this check refused
    std::map<EntryRef, std::vector<EntryRef>> referrers;
    std::deque<EntryRef> work;
    std::set<EntryRef> queued;
    if (fields_only) {
        // Field-only turns cannot remove an entry or invalidate an untouched reference. Inspect their
        // accumulated touched reference fields, not every reference of every entry in the immutable base.
        for (const auto& [fr, outcome] : s.fields) {
            const auto* reg = c.schema.registry(fr.registry);
            const auto* field = reg ? reg->field(fr.field) : nullptr;
            const EntryRef entry{fr.registry, fr.id};
            if (field && has_refs(c.schema, *field) && queued.insert(entry).second) work.push_back(entry);
        }
    } else {
        for (const auto& [reg, spec] : c.schema.registries)
            s.each_entry(reg, [&](const EntryState& e) {
                if (e.removed) return;
                bool any = false;
                if (!e.like.empty()) {
                    referrers[{reg, e.like}].push_back({reg, e.id});
                    any = true;
                }
                if (reg == "loot" && c.schema.registry("items")) {
                    referrers[{"items", e.id}].push_back({reg, e.id});
                    any = true;
                }
                for (const FieldSpec* f : fields[reg]) {
                    std::vector<Ref> refs;
                    refs_of(c.schema, *f, s.current({reg, e.id, f->name}), f->name, &refs);
                    for (const auto& [path, id] : refs) {
                        const std::string target = ref_registry(*f, path);
                        referrers[{target, lower(id)}].push_back({reg, e.id});
                        // a mod's own template is an entry of a template registry: its refusal reaches this reference too
                        if (target == "templates")
                            for (const char* r : kTemplateRegistries) referrers[{r, lower(id)}].push_back({reg, e.id});
                    }
                    any = any || !refs.empty();
                }
                if (any && queued.insert({reg, e.id}).second) work.push_back({reg, e.id});
            });
    }
    auto enqueue_referrers = [&](const EntryRef& er) {
        if (const auto rs = referrers.find(er); rs != referrers.end())
            for (const EntryRef& by : rs->second)
                if (queued.insert(by).second) work.push_back(by);
    };
    auto refuse_added = [&](const EntryRef& er, EntryState& e, const Ctx::Adder& adder,
                            const std::string& why, const std::string& root, const std::string& field) {
        c.refused_add[er] = why;
        roots[er] = root;
        e.removed = true;
        e.removed_by = "refused";
        c.out.refused.push_back({adder.mod, adder.source, Stage::Add, adder.n, er.registry + " " + er.id + " refused: " + why,
                                 er.registry + "|" + er.id, er.registry, er.id, field});
        std::erase_if(c.out.added, [&](const EntryRef& a) { return a == er; });
        for (auto x = s.fields.lower_bound({er.registry, er.id, ""}); x != s.fields.end() && x->first.registry == er.registry && x->first.id == er.id;) x = s.fields.erase(x);
        std::erase_if(c.out.lines, [&](const Line& l) { return l.field.registry == er.registry && l.field.id == er.id; });
        enqueue_referrers(er);
    };
    while (!work.empty()) {
        const EntryRef er = work.front();
        work.pop_front();
        queued.erase(er);
        EntryState* e = s.entry(er.registry, er.id);
        if (!e || e->removed) continue;
        const auto adder = c.adders.find(er);
        // Clone bases and an item's loot row are identity dependencies, not editable schema fields.
        const EntryRef dependency = !e->like.empty() ? EntryRef{er.registry, e->like} : EntryRef{"items", er.id};
        if (!e->like.empty() || (er.registry == "loot" && c.schema.registry("items"))) {
            const std::string gone = why_gone(c, s, dependency.registry, dependency.id);
            if (!gone.empty()) {
                const auto root = roots.find(dependency);
                const std::string root_text = root == roots.end() ? dependency.id + " " + gone : root->second;
                const std::string why = bounded((e->like.empty() ? "item " : "like ") + dependency.id + " " + gone, root_text);
                if (adder != c.adders.end()) refuse_added(er, *e, adder->second, why, root_text, "");
                else {
                    e->removed = true; e->removed_by = "the reference check";
                    c.out.removed.push_back(er);
                    c.out.removals[er] = {"", "reference check", Stage::Alter, 0, why};
                    c.out.lines.push_back({LineKind::Dropped, {er.registry, er.id, ""}, "", "", er.registry + " " + er.id + " disabled: " + why});
                    enqueue_referrers(er);
                }
                continue;
            }
        }
        for (const FieldSpec* f : fields[er.registry]) {
            const FieldRef fr{er.registry, er.id, f->name};
            if (bad_ids(*f, s.current(fr)).empty()) continue;
            // 1: the registry edits that brought a bad reference in are taken out, here only (the entry's own add stands)
            if (auto it = s.fields.find(fr); it != s.fields.end()) {
                FieldOutcome& fo = it->second;
                std::vector<ChainRow> kept;
                std::set<std::string> dropped_mods;
                Value v = fo.base;
                for (ChainRow& r : fo.chain) {
                    const bool own_add = adder != c.adders.end() && r.kind == WriterKind::Registry && r.stage == Stage::Add && r.mod == adder->second.mod;
                    Value next;
                    std::string why;
                    if (r.kind != WriterKind::Registry || own_add) {
                        if (apply_row(r, v, *f, &next, &why)) v = next;
                        r.after = v;
                        kept.push_back(std::move(r));
                        continue;
                    }
                    const std::set<std::string> before = bad_ids(*f, v);
                    std::vector<std::tuple<std::string, std::string, std::string>> now;
                    const bool applies = apply_row(r, v, *f, &next, &why);
                    if (applies) {
                        bad_of(*f, next, &now);
                        std::erase_if(now, [&](const auto& x) { return before.count(lower(std::get<1>(x))) != 0; });
                    }
                    if (!applies || !now.empty()) {
                        std::string root;
                        c.out.refused.push_back({r.mod, r.source, r.stage, r.n,
                                                 er.registry + " " + er.id + ": " + (applies ? cause(*f, now.front(), &root) : why) + "; this edit was not applied there", "",
                                                 er.registry, er.id, f->name});
                        dropped_mods.insert(r.mod);
                        continue;
                    }
                    v = next;
                    r.after = v;
                    kept.push_back(std::move(r));
                }
                fo.chain = std::move(kept); // every row was moved, even when no newly introduced reference was refused
                if (!dropped_mods.empty()) {
                    resummarize(fo);
                    fo.result = v;
                    // the winner is the last Kiln writer left; archive-writer packages (named per entry) never are one, and
                    // a field only they are left on is no touched field any more
                    const auto last = std::find_if(fo.chain.rbegin(), fo.chain.rend(), [](const ChainRow& r) { return r.kind != WriterKind::ArchiveWriter; });
                    fo.winner = last == fo.chain.rend() ? std::string() : last->who;
                    // a conflict line naming an edit taken out no longer holds
                    std::erase_if(c.out.lines, [&](const Line& l) { return l.field == fr && (dropped_mods.count(l.winner) || dropped_mods.count(l.loser)); });
                    if (last == fo.chain.rend()) s.fields.erase(it);
                }
            }
            // 2: a game entry acts only on what the stage took away (an entry a mod removed, a retired id, one the game build
            // removed): in a registry whose entries are removed (hidden) it goes with it; in one whose entries are not, the
            // list elements naming it are taken out. A reference this base cannot judge (a game id it has not got) changes
            // nothing, and a refused mod entry never takes a game entry with it (only its own edits there are taken out, 1).
            if (adder == c.adders.end()) {
                std::vector<std::tuple<std::string, std::string, std::string>> gone;
                bad_of(*f, s.current(fr), &gone);
                std::erase_if(gone, [](const auto& x) { return std::get<2>(x).rfind("does not exist", 0) == 0 || std::get<2>(x).rfind("refused", 0) == 0; });
                if (gone.empty()) continue;
                std::string root;
                const std::string why = cause(*f, gone.front(), &root);
                if (er.registry == "drops" && f->name == "entries") {
                    // Physical slots never move. Check rows are last, so a later chance/weight edit cannot reactivate one.
                    auto& fo = s.touch(fr);
                    const Value current = fo.result;
                    const auto rows = fo.chain;
                    for (size_t i = 0; i < current.list.size(); ++i) {
                        const auto* item = current.list[i].leaf("item");
                        if (!item || item->kind != Value::Text || why_gone(c, s, "items", item->t).empty()) continue;
                        const auto removal = c.out.removals.find({"items", item->t});
                        const std::string remover = removal == c.out.removals.end() ? "the reference check" : removal->second.mod;
                        for (const char* leaf : {"chance", "weight"}) {
                            const FieldSpec* leaf_spec = f->element_field(leaf);
                            if (!leaf_spec) continue;
                            for (const auto& earlier : rows) {
                                if (earlier.kind != WriterKind::Registry) continue;
                                const bool targets = !earlier.element.on || ((earlier.element.all || earlier.element.index == i) && (earlier.element.leaf.empty() || earlier.element.leaf == leaf));
                                const auto* wanted = earlier.after.kind == Value::List && i < earlier.after.list.size() ? earlier.after.list[i].leaf(leaf) : nullptr;
                                if (!targets || !wanted || wanted->as_double() == 0) continue;
                                const std::string reason = er.registry + " " + er.id + " entries[" + std::to_string(i) + "]." + leaf + " conflicts with removal of " + item->t + " by " + remover + "; removal wins";
                                const bool seen = std::any_of(c.out.refused.begin(), c.out.refused.end(), [&](const auto& row) { return row.source == earlier.source && row.n == earlier.n && row.reason == reason; });
                                if (!seen) c.out.refused.push_back({earlier.mod, earlier.source, earlier.stage, earlier.n, reason, "", er.registry, er.id, f->name});
                            }
                            ChainRow row; row.kind = WriterKind::Check; row.mod = remover; row.who = "removal of " + item->t; row.generation = top_generation(fo);
                            row.source = "removal:" + item->t; row.element = {true, "entries", false, static_cast<uint32_t>(i), leaf};
                            row.element_spec = std::make_shared<const FieldSpec>(*leaf_spec); row.op.set = true; row.op.value = Value::number(0);
                            Value next; std::string error;
                            if (apply_row(row, fo.result, *f, &next, &error)) {
                                fo.result = row.after = next; fo.winner = row.who; fo.chain.push_back(std::move(row)); note_row(fo);
                            }
                        }
                    }
                    c.out.lines.push_back({LineKind::Dropped, fr, "", "", er.registry + " " + er.id + ": stacks naming " + why + " disabled (physical slots retained)"});
                    continue;
                }
                if (c.schema.registry(er.registry)->remove) {
                    e->removed = true;
                    e->removed_by = "the reference check";
                    c.out.removed.push_back(er);
                    c.out.removals[er] = {"", "reference check", Stage::Alter, 0, why};
                    c.out.lines.push_back({LineKind::Dropped, fr, "", "", cat({er.registry, " ", er.id, " removed: ", why})});
                    if (const auto rs = referrers.find(er); rs != referrers.end())
                        for (const EntryRef& by : rs->second)
                            if (queued.insert(by).second) work.push_back(by);
                    break;
                }
                const Value cur = s.current(fr);
                if (f->type != FieldType::List || cur.kind != Value::List) {
                    c.out.lines.push_back({LineKind::Dropped, fr, "", "", cat({er.registry, " ", er.id, " still names ", why, " (its entries are not removed; it is left as it is)"})});
                    continue;
                }
                std::set<size_t> drop;
                for (const auto& g : gone) {  // the element index in "inputs[3].item" / "perks[3]"
                    const std::string& path = std::get<0>(g);
                    const size_t open = path.find('[', f->name.size());
                    if (open != std::string::npos) drop.insert(std::stoul(path.substr(open + 1)));
                }
                ChainRow r;
                r.kind = WriterKind::Check;
                r.who = "the reference check";
                r.list = ListOp::Remove;
                std::vector<Value> kept;
                for (size_t i = 0; i < cur.list.size(); ++i) (drop.count(i) ? r.list_values : kept).push_back(cur.list[i]);
                r.after = Value::of_list(std::move(kept));
                FieldOutcome& fo = s.touch(fr);
                r.generation = top_generation(fo);
                fo.result = r.after;
                fo.winner = r.who;
                fo.chain.push_back(std::move(r));
                note_row(fo);
                c.out.lines.push_back({LineKind::Dropped, fr, "", "",
                                       cat({er.registry, " ", er.id, ": ", why, ": ", std::to_string(drop.size()), drop.size() == 1 ? " element" : " elements",
                                            " naming it taken out (its entries are not removed)"})});
                continue;
            }
            // 3: a mod's added entry still naming one is refused whole, and the entries naming it are looked at again
            std::vector<std::tuple<std::string, std::string, std::string>> still;
            bad_of(*f, s.current(fr), &still);
            if (still.empty()) continue;
            std::string root;
            const std::string why = cause(*f, still.front(), &root);
            refuse_added(er, *e, adder->second, why, root, f->name);
            break;
        }
    }
}

}  // namespace

// Immutable lookup/value state shared by later field-only turns; overlays copy only touched entries.
struct PreparedBase { State state; };

static State base_state(const BaseModel& base) {
    State s;
    for (const auto& [reg, entries] : base.registries)
        for (const BaseModel::Entry& e : entries) {
            // Kiln ids are lower case (D3); select()'s prefix walk relies on it, and S5's model hands them so
            assert(std::none_of(e.id.begin(), e.id.end(), [](char ch) { return ch >= 'A' && ch <= 'Z'; }) && "a base id with upper case");
            EntryState x;
            x.id = e.id;
            x.traits = e.traits;
            x.base = e.fields;
            x.removed_in = e.removed_in;
            x.removed = !e.removed_in.empty();
            x.removed_by = e.removed_in.empty() ? "" : "game build " + e.removed_in;
            x.archive = e.archive;
            x.archive_fields = e.archive_fields;
            x.covers = e.covers;
            s.add_entry(reg, std::move(x));
        }
    // retired ids ("<registry>|<id>") hold their place, removed: an add of one is refused as taken, an edit as missing
    for (const std::string& rid : base.retired) {
        const size_t bar = rid.find('|');
        if (bar == std::string::npos) continue;
        const std::string reg = rid.substr(0, bar), id = rid.substr(bar + 1);
        if (s.entry(reg, id)) continue;
        EntryState x;
        x.id = id;
        x.removed = x.retired = true;
        x.removed_by = "the ids ledger (retired)";
        s.add_entry(reg, std::move(x));
    }
    return s;
}

std::shared_ptr<const PreparedBase> prepare_base(const BaseModel& base, const Result* entries) {
    auto prepared = std::make_shared<PreparedBase>();
    prepared->state = base_state(base);
    if (entries) {
        for (const auto& [ref, definition] : entries->definitions) {
            if (prepared->state.entry(ref.registry, ref.id)) continue;
            EntryState entry; entry.id = ref.id; entry.added = true; entry.like = definition.like;
            entry.base = definition.constructor_values; entry.traits = definition.traits;
            prepared->state.add_entry(ref.registry, std::move(entry));
        }
        for (const auto& ref : entries->removed) if (auto* entry = prepared->state.entry(ref.registry, ref.id)) {
            entry->removed = true;
            const auto removal = entries->removals.find(ref);
            entry->removed_by = removal == entries->removals.end() ? "the reference check" : removal->second.mod;
        }
    }
    return prepared;
}

static void apply_old_write(const Schema& schema, const BaseModel& base, const Ctx& c, State& s, const OldWrite& given,
                            std::map<FieldRef, Value>& below_packs, Result* out) {
    if (given.batch) return;  // G4: a mod built for the Gate's boot document, its mod's edits (the stage took them)
    OldWrite w = given;
    const RegistrySpec* reg = schema.registry(w.field.registry);
    if (!reg || !s.entry(w.field.registry, w.field.id)) return;
    ElementRef el;  // an old write into an element of a covered list
    if (is_raw_field(w.field.field)) {  // a covered member is its Kiln field's place
        const std::string key = cover_key(w.field.field.substr(4));
        const auto covers = c.cover.find(w.field.registry);
        if (covers != c.cover.end()) {
            if (const auto k = covers->second.find(key); k != covers->second.end() && !k->second.converted) {
                w.field.field = k->second.field;
            } else if (const size_t at = key.find('['); at != std::string::npos && key.back() == ']' && key.find('[', at + 1) == std::string::npos) {
                const auto o = covers->second.find(key.substr(0, at));
                if (o != covers->second.end() && !o->second.converted) {
                    el.on = true, el.list = o->second.field, el.index = static_cast<uint32_t>(std::stoul(key.substr(at + 1, key.size() - at - 2)));
                    w.field.field = o->second.field;
                }
            }
        }
    }
    const FieldSpec* f = reg->field(w.field.field);
    const RawMember* m = nullptr;
    if (!f && is_raw_field(w.field.field)) {
        std::string why;
        if ((m = s.raw_member(base, w.field.registry, w.field.id, w.field.field.substr(4), &why))) f = &m->spec;
    }
    if (!f) return;
    FieldOutcome& fo = s.touch(w.field);
    if (m) {
        if (fo.raw.empty()) fo.raw = m->spec.name;
        if (!fo.raw_spec) fo.raw_spec = std::make_shared<const FieldSpec>(m->spec);
    }
    Value from = fo.result;
    if (w.kind == WriterKind::OldPack || w.kind == WriterKind::Code) from = below_packs.try_emplace(w.field, fo.result).first->second;
    ChainRow r;
    r.kind = w.kind;
    r.mod = w.mod;
    r.who = w.who;
    r.op = w.op;
    r.list = w.list;
    r.list_values = w.list_values;
    r.front = w.front;
    if (el.on) {  // an element row; one that does not apply there (no such element, a value out of range) is left out
        if (f->type != FieldType::List || f->element == FieldType::Struct) return;
        FieldSpec es = *f;
        es.type = f->element, es.element_fields.clear(), es.name = el.list + "[" + std::to_string(el.index) + "]";
        Value next;
        std::string why;
        if (!element_step(el, w.op, es, from, &next, &why)) return;
        r.element = el, r.element_spec = std::make_shared<const FieldSpec>(es), r.after = next;
    } else {
        if (w.list == ListOp::None) {
            std::string why;
            if (!op_result(w.op, from, *f, &r.after, &why)) {
                if (out) {
                    const bool raw = is_raw_field(w.field.field);
                    out->refused.push_back({w.mod, w.who, Stage::Alter, 0, w.field.text() + ": " + why, "",
                                            w.field.registry, w.field.id, raw ? w.field.field.substr(4) : w.field.field, raw});
                }
                return;
            }
        } else r.after = list_step(w.list, w.list_values, from, f);
    }
    fo.result = r.after;
    fo.winner = w.who;
    fo.chain.push_back(std::move(r));
    note_row(fo);
}

static Result compose_impl(const Schema& schema, const BaseModel& base, const std::vector<OldWrite>& old,
                           const std::vector<ModInput>& mods, const Result* previous, const State* prepared = nullptr,
                           const Result* established = nullptr) {
    Result out = previous ? *previous : Result{};
    Ctx c{schema, out, base, {}, {}, {}, {}, {}};
    c.live = previous != nullptr;
    const Result* protected_entries = previous ? previous : established;
    if (protected_entries) for (const auto& ref : protected_entries->removed)
        if (ref.registry == "items") c.protected_items.insert(ref.id);
    c.preserve_removals = !c.protected_items.empty();
    for (const auto& [reg, covers] : base.raw_cover)
        for (const auto& [key, cover] : covers) {
            const std::string k = cover_key(key);
            c.cover[reg][k] = cover;
            if (cover.converted) c.converted[{reg, cover.field}].push_back(k);
        }
    for (const ModInput& m : mods)  // refused before the stage: a reference to such an add names this as its cause
        for (const Refusal& x : m.refused)
            if (const size_t bar = x.entry.find('|'); bar != std::string::npos)
                c.refused_add.try_emplace({x.entry.substr(0, bar), lower(x.entry.substr(bar + 1))}, x.reason);
    State s;
    if (prepared) s.parent = prepared;
    else s = base_state(base);
    // D1: Kiln's older paths and the archive writer's packages lie below every registry edit, in the order they apply
    // (a raw member's chain too: "raw:<key>", when the member resolves on this build). Old data packs (and Content.* code)
    // are applied by the game's kiln.content as today: each one's relative op over the value below the packs (what the game
    // loaded: the archive writer's and old boot patches' result), the later one winning (packs.cpp parse_value); so two
    // packs' mul 2 and mul 3 give x3, not x6. Registry edits above them compose on the result.
    std::map<FieldRef, Value> below_packs;
    for (const OldWrite& given : old) apply_old_write(schema, base, c, s, given, below_packs, &out);
    if (previous) {
        out.game_texts = previous->game_texts;  // preserved across passes; live lore gameTexts compose on top
        for (const auto& [ref, gt] : previous->game_texts) {
            if (EntryState* entry = s.entry(ref.registry, ref.id)) entry->game_texts = gt;
            c.game_text_refs.insert(ref);
        }
        s.fields = previous->fields; // summaries travel with the chains: exclusive/yield stay exact
        for (const auto& [ref, definition] : previous->definitions) {
            if (!s.entry(ref.registry, ref.id) && !prepared) {
                EntryState entry; entry.id = ref.id; entry.added = true; entry.like = definition.like;
                entry.base = definition.constructor_values; entry.traits = definition.traits; s.add_entry(ref.registry, std::move(entry));
            }
            c.adders[ref] = {definition.mod, definition.source, definition.n};
        }
        for (const auto& ref : previous->removed) if (auto* entry = s.entry(ref.registry, ref.id)) {
            entry->removed = true;
            const auto removal = previous->removals.find(ref);
            entry->removed_by = removal == previous->removals.end() ? "the reference check" : removal->second.mod;
        }
    }
    c.pending_reward_family = std::any_of(mods.begin(), mods.end(), [](const auto& mod) {
        return mod.code || std::any_of(mod.batches.begin(), mod.batches.end(), [](const auto& batch) {
            return std::any_of(batch.edits.begin(), batch.edits.end(), [](const auto& e) {
                return e.registry == "balance" && !knowledge_rewards::family(e.field).empty();
            });
        });
    });
    std::map<EntryRef, std::map<std::string, Value>> constructors;
    // Adds first: every mod's, in load order, whatever its generation (review of G2). An added entry is a definition, not a layer:
    // like the game's own entries it is there for every mod's alter and final (an old addon that depends on a library rebuilt for
    // the Gate edits the library's entries as before), a like-copy is the entry as the add stage sees it (before any alter), and
    // the rows an add writes are the entry's own values, the base both stacks build on (generation 0: the live back-end binds them
    // below every layer, as before the Gate). Then the alter and final of each generation (DESIGN 3.2): generation 0 first, each in
    // load order. With no generation-1 mod this is the composition before the Gate, unchanged.
    {
        const bool any_code = std::any_of(mods.begin(), mods.end(), [](const ModInput& m) { return bool(m.code); });
        std::optional<State> seen;  // what code reads during this stage: the state as the previous stage left it
        if (any_code) seen = s;
        c.generation = 0;
        for (const ModInput& m : mods) run_mod(c, s, m, Stage::Add, seen ? *seen : s);
        if (!previous) for (const EntryRef& ref : out.added) {
            const auto* entry = s.entry(ref.registry, ref.id);
            if (!entry) continue;
            auto& values = constructors[ref]; values = entry->base;
            for (auto f = s.fields.lower_bound({ref.registry, ref.id, ""}); f != s.fields.end() && f->first.registry == ref.registry && f->first.id == ref.id; ++f)
                if (!is_raw_field(f->first.field) && !is_map_key(f->first.field)) values[f->first.field] = f->second.result;
        }
    }
    std::vector<const ModInput*> passes[2];
    for (const ModInput& m : mods) passes[m.generation ? 1 : 0].push_back(&m);
    if (passes[1].empty()) passes[0].clear(), std::transform(mods.begin(), mods.end(), std::back_inserter(passes[0]), [](const ModInput& m) { return &m; });
    for (uint8_t generation = 0; generation < 2; ++generation) {
        const std::vector<const ModInput*>& pass = passes[generation];
        if (pass.empty()) continue;
        c.generation = generation;
        const bool any_code = std::any_of(pass.begin(), pass.end(), [](const ModInput* m) { return bool(m->code); });
        {
            std::optional<State> seen;  // what code reads during this stage: the state as the previous stage left it
            if (any_code) seen = s;
            for (const ModInput* m : pass) run_mod(c, s, *m, Stage::Alter, seen ? *seen : s);
            if (!previous) refuse_unsafe_item_removals(c, s);
        }
        // final: each mod on its own overlay over the post-alter state (its data files' selectors see add+alter and its own final
        // edits, never another mod's; its code reads the post-alter view; the post-alter state is not changed until every final
        // ran); the entries it named are composed afterwards, in load order, with alter's rules
        struct Held {
            Who who;
            Edit edit;
            std::vector<std::string> ids;
            std::string dropped_by;
        };
        std::vector<Held> held;
        for (const ModInput* mp : pass) {
            const ModInput& m = *mp;
            const bool any = m.code || std::any_of(m.batches.begin(), m.batches.end(), [](const Batch& b) { return b.stage == Stage::Final; });
            if (!any) continue;
            std::string bad_id;
            if (!mod_id_ok(m.id, &bad_id)) {
                State scratch;
                scratch.parent = &s;
                run_mod(c, scratch, m, Stage::Final, s);  // refuses each of its edits
                continue;
            }
            State scratch;
            scratch.parent = &s;
            Result ignored;
            ignored.removed = out.removed;
            Ctx sc{schema, ignored, base, c.converted, {}, {}, c.cover, {}};
            // Later Final selectors must see the same fog layer order as the committed edits.
            sc.live = c.live;
            sc.generation = c.generation;
            sc.preserve_removals = c.preserve_removals;
            sc.pending_reward_family = c.pending_reward_family;
            sc.protected_items = c.protected_items;
            auto take = [&](const Who& w, const Edit& e, const std::string& batch_mod) {
                if (batch_mod != m.id) return refuse(c, w, e, "a batch of mod " + batch_mod + " in " + m.id + "'s place");
                if (e.entry == EntryOp::Add) return refuse(c, w, e, "an entry is added in stage add");
                const RegistrySpec* reg = schema.registry(e.registry);
                if (!reg) return refuse(c, w, e, "no registry \"" + e.registry + "\"");
                if (e.entry != EntryOp::Remove && e.raw.empty() && e.texts.empty() && !reg->field(e.element.on ? e.element.list : e.field))
                    return refuse(c, w, e, e.registry + " has no field \"" + e.field + "\"");
                std::vector<std::string> ids;
                std::string why, dropped_by;
                if (!select(StateView(scratch, &schema), schema, scratch, e.registry, e.select, &ids, &why, &dropped_by)) return refuse(c, w, e, why);
                held.push_back({w, e, ids, dropped_by});
                if (dropped_by.empty()) run_edit(sc, scratch, w, e, false, &ids);  // its own later reads see it
            };
            for (const Batch& b : m.batches)
                if (b.stage == Stage::Final)
                    for (const Edit& e : b.edits) take({m.id, b.source, Stage::Final}, e, b.mod);
            if (m.code) {
                Batch cb;
                cb.mod = m.id;
                cb.stage = Stage::Final;
                cb.source = "code";
                m.code(Stage::Final, StateView(s, &schema), &cb);  // the view as alter left it (never this stage's pending edits)
                for (const Edit& e : cb.edits) take({m.id, cb.source, Stage::Final}, e, cb.mod);
            }
        }
        for (const Held& h : held) {
            if (!h.dropped_by.empty()) {
                out.lines.push_back({LineKind::Dropped, {h.edit.registry, h.edit.select.id, edit_field(h.edit)}, h.dropped_by, h.who.mod,
                                     "dropped: " + h.edit.select.id + " was removed by " + h.dropped_by + "; " + h.who.mod + "'s edit into it is not applied"});
                continue;
            }
            run_edit(c, s, h.who, h.edit, true, &h.ids);
        }
    }
    c.generation = 0;
    if (!previous) refuse_unsafe_item_removals(c, s);
    refuse_short_lists(c, s);
    check_references(c, s, prepared != nullptr);
    // 0.2.0-dev.33.3 F: the game entries' own texts as every stage left them (a removed entry shows none)
    for (const EntryRef& ref : c.game_text_refs)
        if (const EntryState* x = s.entry(ref.registry, ref.id); x && !x->removed && !x->added && !x->game_texts.texts.empty())
            out.game_texts[ref] = x->game_texts;
    if (!previous) {
        for (const EntryRef& ref : out.added) {
            const EntryState* e = s.entry(ref.registry, ref.id);
            const auto adder = c.adders.find(ref);
            if (!e || adder == c.adders.end()) continue;
            EntryDefinition d;
            d.like = e->like; d.base = e->like;
            for (size_t hops = 0; hops < 64; ++hops) {
                const auto* parent = s.entry(ref.registry, d.base);
                if (!parent || !parent->added) break;
                d.base = parent->like;
            }
            d.mod = adder->second.mod; d.source = adder->second.source; d.n = adder->second.n;
            d.traits = e->traits;
            d.texts = e->texts;
            d.texts_by = e->texts_by;
            d.constructor_values = constructors.at(ref);
            d.values = e->base;
            for (auto f = s.fields.lower_bound({ref.registry, ref.id, ""}); f != s.fields.end() && f->first.registry == ref.registry && f->first.id == ref.id; ++f)
                if (!is_raw_field(f->first.field) && !is_map_key(f->first.field)) d.values[f->first.field] = f->second.result;
            out.definitions[ref] = std::move(d);
        }
    }
    out.fields = std::move(s.fields);
    return out;
}

Result compose(const Schema& schema, const BaseModel& base, const std::vector<OldWrite>& old, const std::vector<ModInput>& mods) {
    return compose_impl(schema, base, old, mods, nullptr);
}
Result compose(const Schema& schema, const BaseModel& base, const std::vector<OldWrite>& old,
               const std::vector<ModInput>& mods, const Result& established) {
    return compose_impl(schema, base, old, mods, nullptr, nullptr, &established);
}
Result compose_after(const Schema& schema, const BaseModel& base, const Result& previous, const std::vector<ModInput>& mods) {
    return compose_impl(schema, base, {}, mods, &previous);
}

Result compose_after(const Schema& schema, const BaseModel& base, const PreparedBase& prepared,
                     const Result& previous, const std::vector<ModInput>& mods) {
    return compose_impl(schema, base, {}, mods, &previous, &prepared.state);
}

namespace {

struct AdoptSvHash {
    using is_transparent = void;
    size_t operator()(std::string_view s) const noexcept { return std::hash<std::string_view>{}(s); }
};
struct AdoptSvEq {
    using is_transparent = void;
    bool operator()(std::string_view a, std::string_view b) const noexcept { return a == b; }
};
using AdoptStrSet = std::unordered_set<std::string, AdoptSvHash, AdoptSvEq>;

std::string normalize_select_id(const std::string& raw_id) {
    const bool upper = std::any_of(raw_id.begin(), raw_id.end(), [](char ch) { return ch >= 'A' && ch <= 'Z'; });
    return raw_id.find(':') == std::string::npos && raw_id != "*" ? "game:" + lower(raw_id) : upper ? lower(raw_id) : raw_id;
}

bool value_names_any(const Value& v, const AdoptStrSet& ids) {
    if (v.kind == Value::Text) {
        if (v.t.find(':') == std::string::npos) return false;
        const bool upper = std::any_of(v.t.begin(), v.t.end(), [](char ch) { return ch >= 'A' && ch <= 'Z'; });
        return upper ? ids.count(lower(v.t)) != 0 : ids.count(v.t) != 0;
    }
    if (v.kind == Value::List || v.kind == Value::Struct)
        for (const Value& x : v.list)
            if (value_names_any(x, ids)) return true;
    return false;
}

bool json_names_any(const json& j, const AdoptStrSet& ids) {
    if (j.is_string()) {
        const std::string& s = j.get_ref<const std::string&>();
        if (s.find(':') == std::string::npos) return false;
        const bool upper = std::any_of(s.begin(), s.end(), [](char ch) { return ch >= 'A' && ch <= 'Z'; });
        return upper ? ids.count(lower(s)) != 0 : ids.count(s) != 0;
    }
    if (j.is_array()) {
        for (const json& x : j)
            if (json_names_any(x, ids)) return true;
    } else if (j.is_object()) {
        for (auto it = j.begin(); it != j.end(); ++it)
            if (json_names_any(it.value(), ids)) return true;
    }
    return false;
}

bool edit_fails_before_select(const Schema& schema, const ModInput& m, const Batch& b, const Edit& e) {
    std::string bad_id;
    if (!mod_id_ok(m.id, &bad_id)) return true;
    if (b.mod != m.id) return true;
    if (e.entry == EntryOp::Add) return true;
    const RegistrySpec* reg = schema.registry(e.registry);
    if (!reg) return true;
    if (b.stage == Stage::Alter) {
        if (e.entry == EntryOp::None && !e.texts.empty()) {
            for (const auto& [slot, _] : e.texts)
                if (!reg->texts.count(slot)) return true;
        } else {
            const FieldSpec* f = e.entry != EntryOp::Remove && e.raw.empty() ? reg->field(e.element.on ? e.element.list : e.field) : nullptr;
            if (e.entry != EntryOp::Remove && e.raw.empty() && !f) return true;
            if (e.entry == EntryOp::None && e.raw.empty() && !e.map_key) {
                std::string why;
                if (!ops_allow(*f, e, &why)) return true;
            }
            if (e.element.on && !e.element.leaf.empty() && !reg->field(e.element.list)->element_field(e.element.leaf)) return true;
        }
    } else if (b.stage == Stage::Final) {
        if (e.entry != EntryOp::Remove && e.raw.empty() && e.texts.empty() && !reg->field(e.element.on ? e.element.list : e.field)) return true;
    }
    if (e.select.where.is_object()) {
        for (const auto& [k, _] : e.select.where.items())
            if (k.find('[') != std::string::npos || !reg->field(k)) return true;
    }
    return false;
}

bool is_final_take_refusal(const Refusal& r) {
    if (r.reason.rfind("mod id ", 0) == 0 || r.reason.rfind("a batch of mod ", 0) == 0 ||
        r.reason == "an entry is added in stage add" || r.reason.rfind("no registry \"", 0) == 0 ||
        r.reason.rfind("where: ", 0) == 0 || r.reason.rfind("no entry ", 0) == 0)
        return true;
    if (!r.registry.empty() && r.reason.rfind(r.registry + " has no field \"", 0) == 0) return true;
    if (r.reason.find(" was removed by game build ") != std::string::npos ||
        r.reason.find(" is retired (ids are never reused)") != std::string::npos)
        return true;
    return false;
}

}  // namespace

bool compose_adopt(const Schema& schema, const BaseModel& base, const std::vector<OldWrite>& old,
                   const std::vector<ModInput>& mods, const std::vector<EntryRef>& new_entries, Result* result,
                   size_t compose_refused_begin, size_t compose_refused_end,
                   std::vector<FieldRef>* newly_touched_fields, std::string* fallback_reason) {
    auto fail = [&](const char* why) {
        if (fallback_reason) *fallback_reason = why;
        return false;
    };
    if (!result || new_entries.empty()) return true;
    if (compose_refused_begin > compose_refused_end || compose_refused_end > result->refused.size())
        return fail("refused slice out of bounds");

    // Step A: compact hash indices over newly adopted entries + retired-id check.
    AdoptStrSet new_keys;
    AdoptStrSet new_ids;
    AdoptStrSet new_regs;
    new_keys.reserve(new_entries.size() * 2);
    new_ids.reserve(new_entries.size() * 2);
    std::unordered_map<std::string, std::unordered_map<std::string, std::vector<std::string>, AdoptSvHash, AdoptSvEq>, AdoptSvHash, AdoptSvEq> new_by_reg_ns;
    for (const EntryRef& er : new_entries) {
        const std::string key = er.registry + "|" + er.id;
        if (base.retired.count(key)) return fail("adopted id is retired");
        if (!new_keys.insert(key).second) return fail("duplicate adopted entry");
        new_ids.insert(er.id);
        new_regs.insert(er.registry);
        const size_t colon = er.id.find(':');
        if (colon == std::string::npos) return fail("adopted id lacks namespace");
        new_by_reg_ns[er.registry][er.id.substr(0, colon + 1)].push_back(er.id);
    }

    // A loot row depends on its item by identity, even with no explicit reference in an edit.
    for (const EntryRef& er : result->removed)
        if (er.registry == "loot" && new_keys.count("items|" + er.id)) return fail("adopted item may restore a loot row");

    // Step B: scan mods to validate preconditions, collect new Stage::Add edits in exact order, and find matching Alter/Final edits.
    struct NewAdd {
        size_t mi = 0, bi = 0, ei = 0;
        EntryRef ref;
        std::string like, mod, source;
        uint32_t n = 0;
    };
    struct MatchEdit {
        size_t mi = 0, bi = 0, ei = 0;
        uint8_t gen = 0;
        bool exact = false;
        std::string norm_id;
    };
    std::vector<NewAdd> new_adds;
    new_adds.reserve(new_entries.size());
    std::vector<EntryRef> merged_added;
    merged_added.reserve(result->added.size() + new_entries.size());
    std::vector<MatchEdit> matches;

    // Precompute non-game ids in base for any registry in new_regs (empty in real games; guards synthetic bases).
    std::unordered_map<std::string, std::vector<std::string_view>, AdoptSvHash, AdoptSvEq> base_non_game;
    for (const std::string& reg : new_regs) {
        if (const auto r = base.registries.find(reg); r != base.registries.end()) {
            for (const BaseModel::Entry& be : r->second)
                if (be.id.rfind("game:", 0) != 0) base_non_game[reg].push_back(be.id);
        }
    }

    for (size_t mi = 0; mi < mods.size(); ++mi) {
        const ModInput& m = mods[mi];
        if (m.code) return fail("mod has code callback");
        const uint8_t gen = m.generation ? 1 : 0;
        std::string bad_id;
        const bool m_ok = mod_id_ok(m.id, &bad_id);
        for (size_t bi = 0; bi < m.batches.size(); ++bi) {
            const Batch& b = m.batches[bi];
            if (b.stage == Stage::Add) {
                for (size_t ei = 0; ei < b.edits.size(); ++ei) {
                    const Edit& e = b.edits[ei];
                    if (e.entry != EntryOp::Add) continue;
                    const std::string key = e.registry + "|" + e.add_id;
                    const bool is_new = new_keys.count(key) != 0 && b.source.rfind("front-end:", 0) == 0 && m_ok && b.mod == m.id;
                    if (is_new) {
                        if (!e.add_fields.empty() || !e.texts.empty()) return fail("adopted add has fields or texts");
                        new_adds.push_back({mi, bi, ei, {e.registry, e.add_id}, lower(e.like), m.id, b.source, e.n});
                        merged_added.push_back({e.registry, e.add_id});
                    } else {
                        if (new_keys.count(key)) return fail("existing add collides with adopted id");
                        if (!e.like.empty() && new_keys.count(e.registry + "|" + lower(e.like)))
                            return fail("existing add likes adopted entry");
                        if (m_ok && b.mod == m.id) {
                            if (result->definitions.count({e.registry, e.add_id})) {
                                merged_added.push_back({e.registry, e.add_id});
                            } else {
                                // A previously refused add may now succeed if its reference/like was adopted.
                                return fail("previously refused add in mods");
                            }
                        }
                    }
                }
                continue;
            }
            // Alter / Final
            for (size_t ei = 0; ei < b.edits.size(); ++ei) {
                const Edit& e = b.edits[ei];
                // F4: any edit value referencing a newly adopted id may un-refuse an existing entry's edit in check_references.
                if (value_names_any(e.op.value, new_ids)) return fail("edit value references adopted entry");
                for (const Value& lv : e.list_values)
                    if (value_names_any(lv, new_ids)) return fail("edit list references adopted entry");
                if (e.map_key && json_names_any(e.map_op, new_ids)) return fail("map edit references adopted entry");
                for (const RawWrite& rw : e.raw)
                    if (json_names_any(rw.op, new_ids)) return fail("raw edit references adopted entry");
                if (e.select.where.is_object() && json_names_any(e.select.where, new_ids))
                    return fail("where condition references adopted entry");

                // Programs and mod attributes may have become known after the stage. map_target must
                // classify existing item configs again, even when adopting an unrelated registry.
                const bool config = e.map_key && e.registry == "items" && e.field.starts_with("configs.");
                if (!new_regs.count(e.registry) && !config) continue;
                const std::string norm = normalize_select_id(e.select.id);
                const size_t wild = norm.find_first_of("*?");
                bool matched = false;
                if (wild == std::string::npos) {
                    matched = new_keys.count(e.registry + "|" + norm) != 0;
                } else {
                    const std::string prefix = norm.substr(0, wild);
                    const size_t colon = prefix.find(':');
                    if (colon != std::string::npos) {
                        const std::string_view ns(prefix.data(), colon + 1);
                        if (const auto rm = new_by_reg_ns.find(e.registry); rm != new_by_reg_ns.end()) {
                            if (const auto nm = rm->second.find(ns); nm != rm->second.end()) {
                                for (const std::string& aid : nm->second) {
                                    if (aid.compare(0, prefix.size(), prefix) == 0 && glob_ci(norm, aid)) {
                                        matched = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (matched) {
                            // Q1: verify this namespaced glob cannot also match any pre-existing entry.
                            for (auto it = result->definitions.lower_bound(EntryRef{e.registry, prefix});
                                 it != result->definitions.end() && it->first.registry == e.registry &&
                                 it->first.id.compare(0, prefix.size(), prefix) == 0;
                                 ++it) {
                                if (glob_ci(norm, it->first.id)) return fail("glob matches both existing and adopted entries");
                            }
                            if (const auto bng = base_non_game.find(e.registry); bng != base_non_game.end()) {
                                for (std::string_view bid : bng->second)
                                    if (bid.size() >= prefix.size() && bid.compare(0, prefix.size(), prefix) == 0 &&
                                        glob_ci(norm, std::string(bid)))
                                        return fail("glob matches base non-game and adopted entries");
                            }
                        }
                    }
                }
                if (!matched) {
                    if (config) return fail("existing item config needs current attribute facts");
                    continue;
                }
                if (edit_fails_before_select(schema, m, b, e)) continue;
                if (e.entry == EntryOp::Remove) return fail("remove targets adopted entry");
                matches.push_back({mi, bi, ei, gen, wild == std::string::npos, norm});
            }
        }
    }
    if (new_adds.size() != new_entries.size()) return fail("adopted add edits mismatch");
    if (merged_added.size() != result->added.size() + new_entries.size()) return fail("added entries count mismatch");

    // Verify exact-ID matching edits' prior "no entry" refusals exist in result->refused[compose_refused_begin..compose_refused_end).
    std::vector<uint8_t> drop_prior(compose_refused_end - compose_refused_begin, 0);
    {
        struct EditKey {
            std::string_view mod, source;
            Stage stage;
            uint32_t n;
            auto operator<=>(const EditKey&) const = default;
        };
        std::set<EditKey> match_keys;
        for (const MatchEdit& me : matches) {
            const ModInput& m = mods[me.mi];
            const Batch& b = m.batches[me.bi];
            const Edit& e = b.edits[me.ei];
            if (!match_keys.emplace(EditKey{m.id, b.source, b.stage, e.n}).second)
                return fail("duplicate matching edit key");
            if (!me.exact) continue;
            const std::string want_reason = "no entry " + me.norm_id + " in " + e.registry;
            size_t found = SIZE_MAX;
            for (size_t i = compose_refused_begin; i < compose_refused_end; ++i) {
                if (drop_prior[i - compose_refused_begin]) continue;
                const Refusal& r = result->refused[i];
                if (r.mod == m.id && r.source == b.source && r.stage == b.stage && r.n == e.n &&
                    r.registry == e.registry && r.id == me.norm_id && r.reason == want_reason) {
                    if (found != SIZE_MAX) return fail("ambiguous prior no-entry refusal");
                    found = i;
                }
            }
            if (found == SIZE_MAX) return fail("expected prior no-entry refusal not found");
            drop_prior[found - compose_refused_begin] = 1;
        }
    }

    // Step C: resolve `like` base entries (only for registries in new_regs that have non-empty like) and replay OldWrites on touched likes.
    std::unordered_map<std::string, std::unordered_map<std::string_view, const BaseModel::Entry*, AdoptSvHash, AdoptSvEq>, AdoptSvHash, AdoptSvEq> base_idx;
    AdoptStrSet like_regs;
    for (const NewAdd& na : new_adds)
        if (!na.like.empty()) like_regs.insert(na.ref.registry);
    for (const std::string& reg : like_regs) {
        if (const auto r = base.registries.find(reg); r != base.registries.end()) {
            auto& m = base_idx[reg];
            m.reserve(r->second.size() * 2);
            for (const BaseModel::Entry& be : r->second) m.insert_or_assign(be.id, &be);  // last row wins, as in State::add_entry
        }
    }

    std::set<EntryRef> removed_set(result->removed.begin(), result->removed.end());
    std::vector<const BaseModel::Entry*> add_like_ptrs(new_adds.size(), nullptr);
    AdoptStrSet used_likes;
    for (size_t i = 0; i < new_adds.size(); ++i) {
        const NewAdd& na = new_adds[i];
        if (na.like.empty()) continue;
        const auto rm = base_idx.find(na.ref.registry);
        const auto it = rm == base_idx.end() ? decltype(rm->second.end()){} : rm->second.find(na.like);
        if (rm == base_idx.end() || it == rm->second.end()) return fail("adopted like missing from base");
        if (!it->second->removed_in.empty()) return fail("adopted like removed in game build");
        if (removed_set.count({na.ref.registry, na.like})) return fail("adopted like was removed");
        add_like_ptrs[i] = it->second;
        used_likes.insert(na.ref.registry + "|" + na.like);
    }

    Result mini;
    Ctx c{schema, mini, base, {}, {}, {}, {}, {}};
    c.adopt_mini = true;
    for (const std::string& reg : new_regs) {
        if (const auto rc = base.raw_cover.find(reg); rc != base.raw_cover.end()) {
            for (const auto& [key, cover] : rc->second) {
                const std::string k = cover_key(key);
                c.cover[reg][k] = cover;
                if (cover.converted) c.converted[{reg, cover.field}].push_back(k);
            }
        }
    }
    for (const ModInput& m : mods)
        for (const Refusal& x : m.refused)
            if (const size_t bar = x.entry.find('|'); bar != std::string::npos)
                c.refused_add.try_emplace({x.entry.substr(0, bar), lower(x.entry.substr(bar + 1))}, x.reason);

    // Replay OldWrites ONLY for `like` entries actually targeted by `old`.
    std::unordered_map<std::string, std::map<std::string, Value>, AdoptSvHash, AdoptSvEq> like_post_old;
    if (!old.empty() && !used_likes.empty()) {
        std::unordered_map<std::string, std::vector<const OldWrite*>, AdoptSvHash, AdoptSvEq> old_by_like;
        for (const OldWrite& ow : old) {
            if (ow.batch) continue;
            if (!like_regs.count(ow.field.registry)) continue;
            const std::string lk = ow.field.registry + "|" + ow.field.id;
            if (used_likes.count(lk)) old_by_like[lk].push_back(&ow);
        }
        for (const auto& [lk, writes] : old_by_like) {
            const size_t bar = lk.find('|');
            const std::string reg = lk.substr(0, bar), id = lk.substr(bar + 1);
            const BaseModel::Entry* be = base_idx.at(reg).at(id);
            State ls;
            EntryState es;
            es.id = be->id;
            es.traits = be->traits;
            es.base = be->fields;
            es.archive = be->archive;
            es.archive_fields = be->archive_fields;
            es.covers = be->covers;
            ls.add_entry(reg, std::move(es));
            std::map<FieldRef, Value> below_packs;
            for (const OldWrite* ow : writes) apply_old_write(schema, base, c, ls, *ow, below_packs, nullptr);
            auto merged = ls.entry(reg, id)->base;
            for (auto it = ls.fields.lower_bound({reg, id, ""}); it != ls.fields.end() && it->first.registry == reg && it->first.id == id; ++it)
                merged[it->first.field] = it->second.result;
            like_post_old.emplace(lk, std::move(merged));
        }
    }

    auto like_fields_of = [&](size_t i) -> const std::map<std::string, Value>* {
        if (!add_like_ptrs[i]) return nullptr;
        if (!like_post_old.empty()) {
            const std::string lk = new_adds[i].ref.registry + "|" + new_adds[i].like;
            if (const auto it = like_post_old.find(lk); it != like_post_old.end()) return &it->second;
        }
        return &add_like_ptrs[i]->fields;
    };

    // Step D: run Alter + Final ONLY on adopted entries that at least one matching edit can actually select.
    State s;
    std::vector<uint8_t> entry_touched(new_adds.size(), 0);
    std::map<EntryRef, std::map<std::string, Value>> saved_constructors;
    if (!matches.empty()) {
        // Track which registries have matching raw/map_key edits (only those can mutate EntryState::base after Stage::Add).
        AdoptStrSet base_mutating_regs;
        for (const MatchEdit& me : matches) {
            const Edit& e = mods[me.mi].batches[me.bi].edits[me.ei];
            if (!e.raw.empty() || e.map_key) base_mutating_regs.insert(e.registry);
        }
        // Mark only the adopted entries that at least one matching edit's registry + id/glob can hit.
        AdoptStrSet exact_targets;
        struct GlobPat {
            std::string_view reg;
            std::string_view prefix;
            const std::string* norm;
        };
        std::vector<GlobPat> glob_pats;
        for (const MatchEdit& me : matches) {
            const Edit& e = mods[me.mi].batches[me.bi].edits[me.ei];
            if (me.exact) {
                exact_targets.insert(e.registry + "|" + me.norm_id);
            } else {
                const size_t wild = me.norm_id.find_first_of("*?");
                glob_pats.push_back({e.registry, std::string_view(me.norm_id.data(), wild), &me.norm_id});
            }
        }
        for (size_t i = 0; i < new_adds.size(); ++i) {
            const NewAdd& na = new_adds[i];
            bool hit = exact_targets.count(na.ref.registry + "|" + na.ref.id) != 0;
            if (!hit) {
                for (const GlobPat& gp : glob_pats) {
                    if (gp.reg == na.ref.registry && na.ref.id.size() >= gp.prefix.size() &&
                        na.ref.id.compare(0, gp.prefix.size(), gp.prefix) == 0 && glob_ci(*gp.norm, na.ref.id)) {
                        hit = true;
                        break;
                    }
                }
            }
            if (!hit) continue;
            entry_touched[i] = 1;
            EntryState n;
            n.id = na.ref.id;
            n.added = true;
            n.adopted = true;
            n.like = na.like;
            if (add_like_ptrs[i]) {
                n.traits = add_like_ptrs[i]->traits;
                n.base = *like_fields_of(i);
            }
            if (base_mutating_regs.count(na.ref.registry)) saved_constructors[na.ref] = n.base;
            s.add_entry(na.ref.registry, std::move(n));
            c.adders[na.ref] = {na.mod, na.source, na.n};
        }
        // Group matching edits by (gen, stage) preserving exact (mi, bi, ei) order.
        for (uint8_t generation = 0; generation < 2; ++generation) {
            c.generation = generation;
            // Alter
            for (const MatchEdit& me : matches) {
                if (me.gen != generation) continue;
                const ModInput& m = mods[me.mi];
                const Batch& b = m.batches[me.bi];
                if (b.stage != Stage::Alter) continue;
                run_edit(c, s, {m.id, b.source, Stage::Alter}, b.edits[me.ei], true, nullptr);
            }
            // Final: per-mod scratch overlay over post-alter state, then held edits in load order.
            struct Held {
                Who who;
                Edit edit;
                std::vector<std::string> ids;
                std::string dropped_by;
            };
            std::vector<Held> held;
            size_t idx = 0;
            while (idx < matches.size()) {
                if (matches[idx].gen != generation || mods[matches[idx].mi].batches[matches[idx].bi].stage != Stage::Final) {
                    ++idx;
                    continue;
                }
                const size_t cur_mi = matches[idx].mi;
                const ModInput& m = mods[cur_mi];
                State scratch;
                scratch.parent = &s;
                Result ignored;
                Ctx sc{schema, ignored, base, c.converted, {}, {}, c.cover, {}};
                sc.generation = c.generation;
                sc.adopt_mini = true;
                while (idx < matches.size() && matches[idx].mi == cur_mi) {
                    const MatchEdit& me = matches[idx++];
                    if (me.gen != generation) continue;
                    const Batch& b = m.batches[me.bi];
                    if (b.stage != Stage::Final) continue;
                    const Edit& e = b.edits[me.ei];
                    const Who w{m.id, b.source, Stage::Final};
                    std::vector<std::string> ids;
                    std::string why, dropped_by;
                    if (!select(StateView(scratch, &schema), schema, scratch, e.registry, e.select, &ids, &why, &dropped_by)) {
                        refuse(c, w, e, why);
                        continue;
                    }
                    held.push_back({w, e, ids, dropped_by});
                    if (dropped_by.empty()) run_edit(sc, scratch, w, e, false, &ids);
                }
            }
            for (const Held& h : held) {
                if (!h.dropped_by.empty()) {
                    mini.lines.push_back({LineKind::Dropped, {h.edit.registry, h.edit.select.id, edit_field(h.edit)}, h.dropped_by, h.who.mod,
                                          "dropped: " + h.edit.select.id + " was removed by " + h.dropped_by + "; " + h.who.mod + "'s edit into it is not applied"});
                    continue;
                }
                run_edit(c, s, h.who, h.edit, true, &h.ids);
            }
        }
        c.generation = 0;
        refuse_short_lists(c, s);
    }

    // Step E: verify references on adopted entries only (if any reference is gone, fall back to full compose).
    {
        std::unordered_map<std::string, std::vector<const FieldSpec*>, AdoptSvHash, AdoptSvEq> ref_fields;
        AdoptStrSet target_regs;
        for (const std::string& reg : new_regs) {
            const RegistrySpec* rs = schema.registry(reg);
            if (!rs) continue;
            for (const auto& [fname, f] : rs->fields) {
                if (fname.find("[]") != std::string::npos || !has_refs(schema, f)) continue;
                ref_fields[reg].push_back(&f);
                auto add_target = [&](const std::string& tr) {
                    if (tr.empty()) return;
                    target_regs.insert(tr);
                    if (tr == "templates")
                        for (const char* kr : kTemplateRegistries) target_regs.insert(kr);
                };
                if (f.type == FieldType::Id || (f.type == FieldType::List && f.element == FieldType::Id)) add_target(f.ref);
                else if (f.type == FieldType::List && f.element == FieldType::Struct)
                    for (const FieldSpec& leaf : f.element_fields)
                        if (leaf.type == FieldType::Id) add_target(leaf.ref);
            }
        }
        if (!ref_fields.empty()) {
            AdoptStrSet gone_keys;
            for (const EntryRef& er : result->removed) gone_keys.insert(er.registry + "|" + er.id);
            for (const std::string& rid : base.retired) gone_keys.insert(rid);
            std::unordered_map<std::string, AdoptStrSet, AdoptSvHash, AdoptSvEq> target_base_non_game;
            for (const std::string& tr : target_regs) {
                if (const auto r = base.registries.find(tr); r != base.registries.end()) {
                    for (const BaseModel::Entry& be : r->second) {
                        if (!be.removed_in.empty()) gone_keys.insert(tr + "|" + be.id);
                        if (be.id.rfind("game:", 0) != 0) target_base_non_game[tr].insert(be.id);
                    }
                }
            }
            auto is_gone_in = [&](const std::string& reg, const std::string& id) -> bool {
                const std::string key = lower(id);
                const std::string rk = reg + "|" + key;
                if (gone_keys.count(rk)) return true;
                if (new_keys.count(rk)) return false;
                if (result->definitions.count({reg, key})) return false;
                if (key.rfind("game:", 0) == 0) {
                    if (c.refused_add.count({reg, key})) {
                        // A pre-stage refused add for a game: id only matters if the base doesn't hold it.
                        if (const auto r = base.registries.find(reg); r != base.registries.end())
                            for (const BaseModel::Entry& be : r->second)
                                if (be.id == key) return false;
                        return true;
                    }
                    return false;
                }
                if (const auto it = target_base_non_game.find(reg); it != target_base_non_game.end() && it->second.count(key)) return false;
                return true;
            };
            auto is_gone = [&](const std::string& reg, const std::string& id) -> bool {
                if (!is_gone_in(reg, id)) return false;
                if (reg != "templates") return true;
                const std::string key = lower(id);
                for (const char* kr : kTemplateRegistries) {
                    const std::string rk = std::string(kr) + "|" + key;
                    const bool known = new_keys.count(rk) || result->definitions.count({kr, key}) || gone_keys.count(rk) ||
                                       c.refused_add.count({kr, key}) ||
                                       (target_base_non_game.count(kr) && target_base_non_game[kr].count(key));
                    if (known) return is_gone_in(kr, id);
                }
                return true;
            };
            AdoptStrSet clean_likes;
            std::vector<Ref> refs;
            for (size_t i = 0; i < new_adds.size(); ++i) {
                const NewAdd& na = new_adds[i];
                const auto rfi = ref_fields.find(na.ref.registry);
                if (rfi == ref_fields.end()) continue;
                const bool has_field_edits = entry_touched[i] &&
                    s.fields.lower_bound({na.ref.registry, na.ref.id, ""}) != s.fields.end() &&
                    s.fields.lower_bound({na.ref.registry, na.ref.id, ""})->first.registry == na.ref.registry &&
                    s.fields.lower_bound({na.ref.registry, na.ref.id, ""})->first.id == na.ref.id;
                const std::string lk = na.ref.registry + "|" + na.like;
                if (!has_field_edits && !na.like.empty() && clean_likes.count(lk)) continue;
                const std::map<std::string, Value>* base_fields = entry_touched[i] ? &s.entry(na.ref.registry, na.ref.id)->base : like_fields_of(i);
                for (const FieldSpec* f : rfi->second) {
                    const Value* val = nullptr;
                    if (has_field_edits) {
                        if (const FieldOutcome* fo = s.find_field({na.ref.registry, na.ref.id, f->name})) val = &fo->result;
                    }
                    if (!val && base_fields) {
                        if (const auto bf = base_fields->find(f->name); bf != base_fields->end()) val = &bf->second;
                    }
                    if (!val) continue;
                    refs.clear();
                    refs_of(schema, *f, *val, f->name, &refs);
                    for (const auto& [path, target_id] : refs)
                        if (is_gone(ref_registry(*f, path), target_id)) return fail("adopted entry has bad reference");
                }
                if (!has_field_edits && !na.like.empty()) clean_likes.insert(lk);
            }
        }
    }

    // Step F: verify conflict lines and refusals can be merged in 100% exact order (BEFORE mutating *result).
    if (!mini.lines.empty() && !result->lines.empty()) return fail("conflict lines interleave");

    std::vector<Refusal> remaining_prior;
    remaining_prior.reserve(compose_refused_end - compose_refused_begin);
    for (size_t i = compose_refused_begin; i < compose_refused_end; ++i)
        if (!drop_prior[i - compose_refused_begin]) remaining_prior.push_back(result->refused[i]);

    std::vector<Refusal> merged_compose_refused;
    if (mini.refused.empty()) {
        merged_compose_refused = std::move(remaining_prior);
    } else if (remaining_prior.empty()) {
        merged_compose_refused = std::move(mini.refused);
    } else {
        // Rank every refusal by its exact execution phase and (mi, bi, ei) position in mods.
        struct RefKey {
            std::string_view mod, source;
            Stage stage;
            uint32_t n;
            auto operator<=>(const RefKey&) const = default;
        };
        struct Loc {
            uint8_t gen = 0;
            size_t mi = 0, bi = 0, ei = 0;
            bool dup = false;
        };
        std::map<RefKey, Loc> edit_loc;
        for (size_t mi = 0; mi < mods.size(); ++mi) {
            const ModInput& m = mods[mi];
            const uint8_t gen = m.generation ? 1 : 0;
            for (size_t bi = 0; bi < m.batches.size(); ++bi) {
                const Batch& b = m.batches[bi];
                for (size_t ei = 0; ei < b.edits.size(); ++ei) {
                    const auto [it, ins] = edit_loc.emplace(RefKey{m.id, b.source, b.stage, b.edits[ei].n}, Loc{gen, mi, bi, ei, false});
                    if (!ins) it->second.dup = true;
                }
            }
        }
        std::set<std::pair<std::string_view, std::string_view>> old_who;
        for (const OldWrite& ow : old)
            if (!ow.batch) old_who.emplace(ow.mod, ow.who);

        using OrderKey = std::tuple<uint8_t, size_t, size_t, size_t>;
        auto rank_of = [&](const Refusal& r, OrderKey* out_key) -> bool {
            if (r.reason.find("drop group") != std::string::npos ||
                r.reason.find("drop tables were not read") != std::string::npos)
                return false;
            if (r.reason.ends_with("; this edit was not applied there")) {
                *out_key = {9, 0, 0, 0};
                return true;
            }
            if (r.reason.find("conflicts with removal of ") != std::string::npos ||
                (!r.entry.empty() && r.reason.find(" refused: ") != std::string::npos)) {
                *out_key = {9, 0, 0, 0};
                return true;
            }
            if (r.reason.find(" would be left with ") != std::string::npos &&
                r.reason.find("; it holds at least ") != std::string::npos) {
                *out_key = {8, 0, 0, 0};
                return true;
            }
            const auto it = edit_loc.find(RefKey{r.mod, r.source, r.stage, r.n});
            const bool is_old = r.stage == Stage::Alter && r.n == 0 && old_who.count({r.mod, r.source}) != 0;
            if (it == edit_loc.end()) {
                if (!is_old) return false;
                *out_key = {0, 0, 0, 0};
                return true;
            }
            if (it->second.dup || is_old) return false;
            const Loc& loc = it->second;
            uint8_t phase = 1;
            if (r.stage == Stage::Add) phase = 1;
            else if (r.stage == Stage::Alter) phase = loc.gen ? 5 : 2;
            else phase = is_final_take_refusal(r) ? (loc.gen ? 6 : 3) : (loc.gen ? 7 : 4);
            *out_key = {phase, loc.mi, loc.bi, loc.ei};
            return true;
        };

        std::vector<OrderKey> prior_keys(remaining_prior.size()), mini_keys(mini.refused.size());
        bool prior_has_short = false, mini_has_short = false;
        for (size_t i = 0; i < remaining_prior.size(); ++i) {
            if (!rank_of(remaining_prior[i], &prior_keys[i])) return fail("prior refusal rank ambiguous");
            if (i > 0 && prior_keys[i] < prior_keys[i - 1]) return fail("prior refusals not monotonic");
            if (std::get<0>(prior_keys[i]) == 8) prior_has_short = true;
        }
        for (size_t i = 0; i < mini.refused.size(); ++i) {
            if (!rank_of(mini.refused[i], &mini_keys[i])) return fail("mini refusal rank ambiguous");
            if (i > 0 && mini_keys[i] < mini_keys[i - 1]) return fail("mini refusals not monotonic");
            if (std::get<0>(mini_keys[i]) == 8) mini_has_short = true;
            if (std::get<0>(mini_keys[i]) == 9) return fail("mini check_references refusal");
        }
        if (prior_has_short && mini_has_short) return fail("short-list refusals interleave");
        merged_compose_refused.reserve(remaining_prior.size() + mini.refused.size());
        size_t pi = 0, mi_idx = 0;
        while (pi < remaining_prior.size() && mi_idx < mini.refused.size()) {
            if (prior_keys[pi] <= mini_keys[mi_idx]) merged_compose_refused.push_back(std::move(remaining_prior[pi++]));
            else merged_compose_refused.push_back(std::move(mini.refused[mi_idx++]));
        }
        while (pi < remaining_prior.size()) merged_compose_refused.push_back(std::move(remaining_prior[pi++]));
        while (mi_idx < mini.refused.size()) merged_compose_refused.push_back(std::move(mini.refused[mi_idx++]));
    }

    // Step G: commit in-place to *result (zero fallbacks possible past this point).
    for (size_t i = 0; i < new_adds.size(); ++i) {
        const NewAdd& na = new_adds[i];
        EntryDefinition d;
        d.like = na.like;
        d.base = na.like;
        d.mod = na.mod;
        d.source = na.source;
        d.n = na.n;
        if (!entry_touched[i]) {
            if (add_like_ptrs[i]) {
                d.traits = add_like_ptrs[i]->traits;
                const auto* bf = like_fields_of(i);
                d.constructor_values = *bf;
                d.values = *bf;
            }
        } else {
            EntryState* e = s.entry(na.ref.registry, na.ref.id);
            d.traits = std::move(e->traits);
            d.texts = std::move(e->texts);
            d.texts_by = std::move(e->texts_by);
            if (const auto sc = saved_constructors.find(na.ref); sc != saved_constructors.end()) {
                d.constructor_values = std::move(sc->second);
                d.values = std::move(e->base);
            } else {
                d.constructor_values = e->base;
                d.values = std::move(e->base);
            }
            for (auto f = s.fields.lower_bound({na.ref.registry, na.ref.id, ""});
                 f != s.fields.end() && f->first.registry == na.ref.registry && f->first.id == na.ref.id; ++f)
                if (!is_raw_field(f->first.field) && !is_map_key(f->first.field)) d.values[f->first.field] = f->second.result;
        }
        result->definitions[na.ref] = std::move(d);
    }
    if (newly_touched_fields) {
        newly_touched_fields->clear();
        newly_touched_fields->reserve(s.fields.size());
    }
    for (auto& [fr, fo] : s.fields) {
        if (newly_touched_fields) newly_touched_fields->push_back(fr);
        result->fields[fr] = std::move(fo);
    }
    result->added = std::move(merged_added);
    if (!mini.lines.empty()) result->lines = std::move(mini.lines);
    {
        std::vector<Refusal> rebuilt;
        rebuilt.reserve(compose_refused_begin + merged_compose_refused.size() + (result->refused.size() - compose_refused_end));
        for (size_t i = 0; i < compose_refused_begin; ++i) rebuilt.push_back(std::move(result->refused[i]));
        for (Refusal& r : merged_compose_refused) rebuilt.push_back(std::move(r));
        for (size_t i = compose_refused_end; i < result->refused.size(); ++i) rebuilt.push_back(std::move(result->refused[i]));
        result->refused = std::move(rebuilt);
    }
    return true;
}

}  // namespace kc::registry
