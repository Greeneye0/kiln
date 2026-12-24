// SPDX-License-Identifier: MIT
// Host test of the edit IR's shapes the generated schema needs (registry/ir.cpp, registry/compose.cpp): lists whose elements
// have fields of their own (recipes.inputs {item, count}), element paths ("inputs[2].count", "inputs[*].count",
// "altarsPerFlameLevel[2]") that edit inside the list's own chain, flags (a set of the schema's names), field() reading
// "[3]" and "[*]" as "[]", and the data pack section {"add" | "alter" | "final": [edits]} lowered to IR batches.
#include <cstdio>
#include <string>
#include <tuple>

#include "../registry/compose.h"

using namespace kc::registry;

static int g_fail = 0, g_pass = 0;
static std::vector<std::string> g_op_warnings;
#define CHECK(cond, what)                                                       \
    do {                                                                        \
        if (cond) ++g_pass;                                                     \
        else {                                                                  \
            ++g_fail;                                                           \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, what);          \
        }                                                                       \
    } while (0)

static FieldSpec spec(const char* name, FieldType t, Applies a = Applies::Now) {
    FieldSpec f;
    f.name = name, f.type = t, f.applies = a;
    return f;
}

static Schema schema() {
    Schema s;
    RegistrySpec recipes;
    recipes.name = "recipes";
    FieldSpec inputs = spec("inputs", FieldType::List);
    inputs.max_items = 8;
    FieldSpec item = spec("inputs[].item", FieldType::Id);
    FieldSpec count = spec("inputs[].count", FieldType::Int);
    count.min = 1, count.max = 999;
    FieldSpec cat = spec("inputs[].category", FieldType::Int);
    cat.read_only = true;
    FieldSpec dur = spec("duration", FieldType::Float);
    dur.min = 0, dur.max = 3600;
    for (const FieldSpec& f : {inputs, item, count, cat, dur}) recipes.fields[f.name] = f;
    s.registries["recipes"] = recipes;
    RegistrySpec items;
    items.name = "items";
    FieldSpec tags = spec("tags", FieldType::Flags);
    tags.enum_values = {"storage", "fuel", "quest"};
    FieldSpec perks = spec("perks", FieldType::List);
    perks.element = FieldType::Id, perks.max_items = 3;
    for (const FieldSpec& f : {tags, perks}) items.fields[f.name] = f;
    s.registries["items"] = items;
    RegistrySpec bal;
    bal.name = "balance", bal.add = bal.remove = false;
    FieldSpec altars = spec("altarsPerFlameLevel", FieldType::List, Applies::Restart);
    altars.element = FieldType::Int, altars.min = 0, altars.max = 64;
    bal.fields[altars.name] = altars;
    s.registries["balance"] = bal;
    // drops.entries: an element whose count is a struct of its own (count.min, count.max) and whose item is given when it is made
    RegistrySpec drops;
    drops.name = "drops", drops.add = false;
    FieldSpec entries = spec("entries", FieldType::List);
    FieldSpec ditem = spec("entries[].item", FieldType::Id);
    ditem.read_only = true;
    FieldSpec cmin = spec("entries[].count.min", FieldType::Int), cmax = spec("entries[].count.max", FieldType::Int);
    cmin.min = cmax.min = 0, cmin.max = cmax.max = 1000;
    FieldSpec chance = spec("entries[].chance", FieldType::Float);
    chance.min = 0, chance.max = 1;
    for (const FieldSpec& f : {entries, ditem, cmin, cmax, chance}) drops.fields[f.name] = f;
    s.registries["drops"] = drops;
    link_elements(&s);
    return s;
}

static Value input(const char* item, int64_t count) {
    Value v;
    v.kind = Value::Struct;
    v.keys = {"count", "item"};
    v.list = {Value::integer(count), Value::text(item)};
    return v;
}

static BaseModel base() {
    BaseModel b;
    BaseModel::Entry r;
    r.id = "game:arrow";
    r.fields["inputs"] = Value::of_list({input("game:wood", 2), input("game:flint", 3)});
    r.fields["duration"] = Value::number(1.0);
    b.registries["recipes"] = {r};
    BaseModel::Entry it;
    it.id = "game:chest";
    it.fields["tags"] = Value::of_list({Value::text("storage")});
    it.fields["perks"] = Value::of_list({});
    b.registries["items"] = {it};
    BaseModel::Entry bal;
    bal.id = "game:balance";
    bal.fields["altarsPerFlameLevel"] = Value::of_list({Value::integer(1), Value::integer(2), Value::integer(3)});
    b.registries["balance"] = {bal};
    return b;
}

static Batch batch(const Schema& s, const std::string& mod, const std::string& stage, const std::string& edits, std::vector<Refusal>* refused = nullptr) {
    Batch b;
    std::vector<Refusal> r;
    std::string err;
    if (!parse_batch(R"({"ir": 1, "mod": ")" + mod + R"(", "stage": ")" + stage + R"(", "source": "t", "edits": )" + edits + "}", s, &b, &r, &err))
        std::printf("batch: %s\n", err.c_str());
    if (refused) *refused = r;
    else
        for (const Refusal& x : r) std::printf("unexpected refusal %s #%u: %s\n", x.mod.c_str(), x.n, x.reason.c_str());
    return b;
}

static ModInput mod(const std::string& id, std::vector<Batch> batches) {
    ModInput m;
    m.id = id;
    m.batches = std::move(batches);
    return m;
}

static Value result(const Result& r, const std::string& reg, const std::string& id, const std::string& field) {
    const auto it = r.fields.find({reg, id, field});
    return it == r.fields.end() ? Value{} : it->second.result;
}

static std::string counts(const Value& list) {
    std::string out;
    for (const Value& e : list.list)
        if (const Value* c = e.leaf("count")) out += (out.empty() ? "" : ",") + std::to_string(c->i);
    return out;
}

static std::string names(const Value& list) {
    std::string out;
    for (const Value& e : list.list) out += (out.empty() ? "" : ",") + e.t;
    return out;
}

static std::string alter(const std::string& reg, const std::string& id, const std::string& field, const std::string& opkey, const std::string& op) {
    return R"([{"registry": ")" + reg + R"(", "select": {"id": ")" + id + R"("}, "field": ")" + field + R"(", ")" + opkey + R"(": )" + op + "}]";
}

int main() {
    const Schema s = schema();
    const BaseModel b = base();

    // An older path's numeric overflow is a per-entry/field refusal, not an unchanged successful writer.
    {
        OldWrite old;
        old.mod = "old", old.who = "old/content/a.json", old.field = {"recipes", "game:arrow", "duration"};
        old.op.mul = 1e308, old.op.add = 1e308;
        const Result r = compose(s, b, {old}, {});
        CHECK(r.refused.size() == 1 && r.refused[0].mod == "old" && r.refused[0].id == "game:arrow" &&
                  r.refused[0].field == "duration" && r.refused[0].reason.find("not a finite number") != std::string::npos,
              "an old write's overflow names its entry, field and reason");
    }

    // Value-only callers retain the base, but log an overflow once per field; reporting callers identify the failed row.
    {
        FieldSpec f = spec("overflow", FieldType::Int);
        Op op;
        op.mul = 1e18;
        set_op_warning_log([](const std::string& why) { g_op_warnings.push_back(why); });
        CHECK(apply_op(op, Value::integer(1), f) == Value::integer(1000000000000000000LL) && g_op_warnings.empty(),
              "a valid operation is unchanged and emits no warning");
        CHECK(apply_op(op, Value::integer(10), f) == Value::integer(10) && apply_op(op, Value::integer(20), f) == Value::integer(20),
              "a value-only overflow retains each base");
        CHECK(g_op_warnings.size() == 1 && g_op_warnings[0].find("more than a whole-number field holds") != std::string::npos,
              "a value-only overflow logs its reason once per field, not once per value");
        f.name = "another";
        apply_op(op, Value::integer(10), f);
        CHECK(g_op_warnings.size() == 2 && g_op_warnings[1].find("another") != std::string::npos, "another field has its own warning");
        set_op_warning_log(nullptr);
        std::vector<ChainRow> rows(2);
        rows[0].op = op, rows[0].mod = "overflow";
        rows[1].op.set = true, rows[1].op.value = Value::integer(1), rows[1].mod = "later";
        Value out = Value::integer(42);
        std::string why;
        const ChainRow* refused = nullptr;
        CHECK(!evaluate(rows, Value::integer(10), f, &out, &why, &refused) && refused == &rows[0] &&
                  why.find("more than a whole-number field holds") != std::string::npos && out == Value::integer(42),
              "checked evaluation names the overflowing row, not a later row, and leaves its output untouched");
    }

    // ---- field(): an element's index reads as [] ----
    {
        CHECK(generic_path("inputs[3].count") == "inputs[].count" && generic_path("inputs[*].count") == "inputs[].count" && generic_path("a[1][2]") == "a[][]",
              "generic_path");
        const RegistrySpec& r = *s.registry("recipes");
        CHECK(r.field("inputs[2].count") && r.field("inputs[2].count")->name == "inputs[].count" && r.field("inputs[*].item"), "field() finds a leaf by an indexed path");
        CHECK(r.field("inputs")->element == FieldType::Struct && r.field("inputs")->element_fields.size() == 3 && r.field("inputs")->element_field("count"),
              "link_elements: the list's element has its leaves");
        CHECK(!r.field("nothing[1].count"), "field(): no such list");
    }

    // ---- lists of elements with fields ----
    {
        std::vector<Refusal> rf;
        Batch x = batch(s, "a", "alter", R"([
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [{"item": "game:stone", "count": 4}]}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [{"item": "game:stone", "colour": 4}]}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [{"item": "game:stone", "count": 0}]}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [{"category": 3}]}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [5]}}
        ])", &rf);
        CHECK(x.edits.size() == 2 && rf.size() == 3, "an element is {leaf: value}: unknown leaves, out-of-range values and plain values refused; a read-only leaf is given in a new element");
        const Result r = compose(s, b, {}, {mod("a", {x})});
        const Value v = result(r, "recipes", "game:arrow", "inputs");
        CHECK(v.list.size() == 4 && counts(v) == "2,3,4" && v.list[2].leaf("item")->t == "game:stone" && v.list[3].leaf("category") && v.list[3].leaf("category")->i == 3,
              "appended elements with fields (a read-only leaf set when the element is made)");
    }

    // ---- element paths: inside the list's own chain ----
    {
        const Result one = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("recipes", "game:arrow", "inputs[1].count", "op", R"({"mul": 2})"))})});
        CHECK(counts(result(one, "recipes", "game:arrow", "inputs")) == "2,6" && one.refused.empty(), "inputs[1].count x2");
        CHECK(one.fields.count({"recipes", "game:arrow", "inputs"}) && one.fields.size() == 1, "an element edit is a row of the list's chain");
        const Result all = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", R"([{"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [{"item": "game:stone", "count": 4}]}}])")}),
                                              mod("b", {batch(s, "b", "alter", alter("recipes", "game:arrow", "inputs[*].count", "op", R"({"add": 1})"))})});
        CHECK(counts(result(all, "recipes", "game:arrow", "inputs")) == "3,4,5" && all.lines.size() == 1 && all.lines[0].kind == LineKind::Composed,
              "inputs[*].count +1 after another mod's append: every element, composed and reported");
        const Result far = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("recipes", "game:arrow", "inputs[5].count", "op", "7"))})});
        CHECK(far.refused.size() == 1 && far.refused[0].reason.find("no element 5") != std::string::npos, "an element that is not there refuses the edit");
        const Result high = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("recipes", "game:arrow", "inputs[*].count", "op", R"({"mul": 400})"))})});
        CHECK(high.refused.size() == 1 && high.fields.empty(), "a leaf's range holds for every element (all or nothing)");
        const Result whole = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("recipes", "game:arrow", "inputs[0]", "op", R"({"set": {"item": "game:iron", "count": 1}})"))})});
        const Value w = result(whole, "recipes", "game:arrow", "inputs");
        CHECK(w.list.size() == 2 && w.list[0].leaf("item")->t == "game:iron" && counts(w) == "1,3", "a whole element set with {set: {...}}");
        const Result alt = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("balance", "game:balance", "altarsPerFlameLevel[2]", "op", R"({"add": 10})"))})});
        const Value av = result(alt, "balance", "game:balance", "altarsPerFlameLevel");
        CHECK(av.list.size() == 3 && av.list[2].i == 13, "a plain list's element: a relative change with the list's range");
        std::vector<Refusal> rf;
        batch(s, "a", "alter", R"([
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[1].count", "list": {"clear": true}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[1].colour", "op": 1},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[1].category", "op": 1},
            {"registry": "balance", "select": {"id": "game:balance"}, "field": "altarsPerFlameLevel[1].count", "op": 1},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[0]", "op": {"item": "game:iron"}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[x].count", "op": 1},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "duration[1]", "op": 1},
            {"registry": "balance", "select": {"id": "game:balance"}, "field": "altarsPerFlameLevel[1]", "op": 99}
        ])", &rf);
        CHECK(rf.size() == 8, "element paths: a list op, an unknown or read-only leaf, a leaf of a plain list, a plain object, a bad index, a non-list, a value out of range: refused");
        std::vector<Refusal> rf2;
        Batch norm = batch(s, "a", "alter", alter("recipes", "game:arrow", "inputs[02].count", "op", "5"), &rf2);
        CHECK(norm.edits.size() == 1 && norm.edits[0].field == "inputs[2].count" && norm.edits[0].element.index == 2, "an element path is kept with a plain index");
    }

    // ---- flags: a set of the schema's names ----
    {
        const Result set = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("items", "game:chest", "tags", "op", R"(["Quest", "storage"])"))})});
        CHECK(names(result(set, "items", "game:chest", "tags")) == "storage,quest", "flags set: names in any case, held in the schema's order");
        std::vector<Refusal> rf;
        batch(s, "a", "alter", alter("items", "game:chest", "tags", "op", R"(["fuel", "FUEL"])") + "", &rf);
        CHECK(rf.size() == 1 && rf[0].reason.find("twice") != std::string::npos, "flags: a name twice is refused");
        std::vector<Refusal> rf2;
        batch(s, "a", "alter", alter("items", "game:chest", "tags", "op", R"({"mul": 2})"), &rf2);
        CHECK(rf2.size() == 1, "flags take no relative op");
        const Result un = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("items", "game:chest", "tags", "list", R"({"append": ["quest", "storage"]})"))}),
                                             mod("b", {batch(s, "b", "alter", alter("items", "game:chest", "tags", "list", R"({"append": ["fuel"]})"))}),
                                             mod("c", {batch(s, "c", "alter", alter("items", "game:chest", "tags", "list", R"({"remove": ["storage"]})"))})});
        CHECK(names(result(un, "items", "game:chest", "tags")) == "fuel,quest", "flags: appends are a union (each name once), remove takes out");
        const Result cl = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("items", "game:chest", "tags", "list", R"("clear")"))})});
        CHECK(result(cl, "items", "game:chest", "tags").list.empty(), "\"list\": \"clear\" (the section's short form)");
    }

    // ---- a plain list's whole value through op ----
    {
        const Result r = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter("items", "game:chest", "perks", "op", R"(["game:p1", "game:p2"])"))})});
        CHECK(names(result(r, "items", "game:chest", "perks")) == "game:p1,game:p2", "op with a list sets a list field whole");
        std::vector<Refusal> rf;
        batch(s, "a", "alter", alter("items", "game:chest", "perks", "op", R"(["game:p1", "game:p2", "game:p3", "game:p4"])"), &rf);
        CHECK(rf.size() == 1, "...within its size");
    }

    // ---- the data pack section {"add" | "alter" | "final": [edits]} ----
    {
        const json section = json::parse(R"({
            "final": [{"registry": "recipes", "select": {"id": "game:arrow"}, "field": "duration", "op": {"mul": 0.5}}],
            "add": [{"registry": "recipes", "entry": "add", "id": "pack:bolt", "like": "game:arrow"}],
            "alter": [{"registry": "recipes", "select": {"id": "pack:bolt"}, "field": "inputs[0].count", "op": 9},
                      {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "nope", "op": 1}]
        })");
        std::vector<Batch> out;
        std::vector<Refusal> rf;
        std::string err;
        const bool ok = lower_section(section, "pack", "1.0.0", "content/bolts.json", s, &out, &rf, &err);
        CHECK(ok && out.size() == 3 && out[0].stage == Stage::Add && out[1].stage == Stage::Alter && out[2].stage == Stage::Final, "one batch per stage, in stage order");
        CHECK(ok && out[1].mod == "pack" && out[1].source == "content/bolts.json" && out[1].mod_version == "1.0.0" && out[1].edits.size() == 1 && rf.size() == 1,
              "the batches carry mod, source and version; a bad edit is refused alone");
        if (ok) {
            const Result r = compose(s, b, {}, {mod("pack", out)});
            CHECK(r.added.size() == 1 && counts(result(r, "recipes", "pack:bolt", "inputs")) == "9,3" && result(r, "recipes", "game:arrow", "duration").d == 0.5,
                  "the lowered section composes: add, then alter of the new entry's element, then final");
        }
        std::vector<Batch> o2;
        CHECK(!lower_section(json::parse(R"({"later": []})"), "pack", "", "c", s, &o2, &rf, &err) && err.find("later") != std::string::npos, "an unknown stage refuses the section");
        CHECK(!lower_section(json::parse(R"({"alter": {}})"), "pack", "", "c", s, &o2, &rf, &err), "a stage is a list");
        CHECK(!lower_section(json::parse(R"({"alter": []})"), "game", "", "c", s, &o2, &rf, &err), "a section of a reserved mod id is refused");
        CHECK(lower_section(json::object(), "pack", "", "c", s, &o2, &rf, &err) && o2.empty(), "an empty section is no batch");
    }

    // ---- batch_json: the plan keeps a start's edits as IR that parse_batch reads back the same (registry-rollback) ----
    {
        const std::string alters = R"([
            {"n": 40, "registry": "recipes", "select": {"id": "game:arr*", "where": {"duration": ">=1"}, "has": ["t1"], "hasNot": ["old"]},
             "field": "duration", "op": {"mul": 0.5, "add": 1, "min": 0, "max": 60, "raiseOnly": true}, "exclusive": true},
            {"n": 70, "registry": "recipes", "select": {"id": "game:arrow"}, "field": "duration", "op": 2.5, "yield": true},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [{"item": "game:stone", "count": 4}]}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"remove": [{"item": "game:wood"}]}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"replace": []}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": "clear"},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[1].count", "op": {"mul": 2}},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[*].item", "op": "game:iron"},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs[0]", "op": {"set": {"item": "game:iron", "count": 1}}},
            {"registry": "items", "select": {"id": "game:chest"}, "field": "tags", "op": ["quest", "fuel"]},
            {"registry": "items", "select": {"id": "game:chest"}, "field": "tags", "list": {"append": ["storage"]}},
            {"registry": "items", "select": {"id": "game:chest"}, "field": "perks[1]", "op": "game:perk_a"},
            {"registry": "items", "entry": "remove", "select": {"id": "game:chest"}},
            {"registry": "balance", "select": {"id": "game:balance"}, "field": "altarsPerFlameLevel[2]", "op": {"add": 10}}])";
        const std::string adds = R"([{"n": 3, "registry": "recipes", "entry": "add", "id": "a:bolt", "like": "game:arrow",
                                      "fields": {"duration": 3, "inputs": [{"item": "game:stone", "count": 2}]}}])";
        Batch alter_b = batch(s, "a", "alter", alters), add_b = batch(s, "a", "add", adds);
        alter_b.mod_version = "1.2.3";
        CHECK(alter_b.edits.size() == 14 && add_b.edits.size() == 1, "the fixture parses whole");
        for (const Batch* b0 : {&alter_b, &add_b}) {
            const json doc = batch_json(*b0);
            Batch back;
            std::vector<Refusal> rf;
            std::string err;
            const bool ok = parse_batch(doc.dump(), s, &back, &rf, &err);
            CHECK(ok && rf.empty() && back.edits.size() == b0->edits.size(), ("batch_json reads back whole: " + err + " " + doc.dump().substr(0, 300)).c_str());
            CHECK(ok && back.mod == b0->mod && back.mod_version == b0->mod_version && back.stage == b0->stage && back.source == b0->source,
                  "mod, version, stage and source kept");
            CHECK(ok && batch_json(back) == doc, "a second trip writes the same document");
            for (size_t i = 0; ok && i < back.edits.size() && i < b0->edits.size(); ++i) {
                const Edit &x = b0->edits[i], &y = back.edits[i];
                CHECK(x.n == y.n && x.registry == y.registry && x.field == y.field && x.select.id == y.select.id && x.select.where == y.select.where &&
                          x.select.has == y.select.has && x.select.has_not == y.select.has_not && x.op.set == y.op.set && x.op.value == y.op.value &&
                          x.op.mul == y.op.mul && x.op.add == y.op.add && x.op.min == y.op.min && x.op.max == y.op.max && x.op.raise_only == y.op.raise_only &&
                          x.list == y.list && x.list_values == y.list_values && x.entry == y.entry && x.add_id == y.add_id && x.like == y.like &&
                          x.add_fields == y.add_fields && x.exclusive == y.exclusive && x.yield == y.yield && x.element.on == y.element.on,
                      ("edit " + std::to_string(i) + " is the same after the trip").c_str());
            }
        }
        const Result r1 = compose(s, b, {}, {mod("a", {alter_b})});
        Batch again;
        std::vector<Refusal> rf;
        std::string err;
        parse_batch(batch_json(alter_b).dump(), s, &again, &rf, &err);
        const Result r2 = compose(s, b, {}, {mod("a", {again})});
        CHECK(r1.fields.size() == r2.fields.size() && r1.refused.size() == r2.refused.size(), "the read-back batch composes the same");
        for (const auto& [ref, fo] : r1.fields) {
            const auto it = r2.fields.find(ref);
            CHECK(it != r2.fields.end() && it->second.result == fo.result, ("the same result for " + ref.text()).c_str());
        }
    }

    // ---- id migrations at run time (registry-rollback): a synthetic schema change, test fixture only (no real bump) ----
    // recipes 0.1.0 -> 0.2.0 renamed "time" to "craftTime", "ingredients" to "inputs", "ingredients[].amount" to "inputs[].count",
    // the entry game:old_arrow to game:arrow; 0.2.0 -> 0.3.0 renamed "craftTime" (0.2's interim name) on, and items 0.1.0 -> 0.2.0
    // renamed the entry game:stone_old to game:stone (a reference value a recipe edit names).
    {
        Schema m = s;
        RegistrySpec& rec = m.registries["recipes"];
        rec.version = "0.3.0";
        for (FieldSpec& leaf : rec.fields["inputs"].element_fields)
            if (leaf.name == "item") leaf.ref = "items";  // a reference leaf (the test schema leaves it unchecked elsewhere)
        rec.fields["inputs[].item"].ref = "items";
        rec.migrations = {{"0.1.0", "0.2.0", {{"game:old_arrow", "game:arrow"}}, {{"time", "craftTime"}, {"ingredients", "inputs"}, {"ingredients[].amount", "inputs[].count"}}},
                          {"0.2.0", "0.3.0", {}, {{"craftTime", "duration"}, {"duration", "nowhere"}}}};
        m.registries["items"].migrations = {{"0.1.0", "0.2.0", {{"game:stone_old", "game:stone"}}, {}}};
        const std::string old_edits = R"([
            {"registry": "recipes", "select": {"id": "game:old_arrow"}, "field": "time", "op": {"mul": 2}},
            {"registry": "recipes", "select": "game:old_arrow", "field": "ingredients[1].amount", "op": 5},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "ingredients", "list": {"append": [{"item": "game:stone_old", "count": 4}]}},
            {"registry": "recipes", "select": {"id": "game:old_*"}, "field": "craftTime", "op": {"add": 1}}])";
        Batch old_b;
        std::vector<Refusal> rf;
        std::string err;
        const bool ok = parse_batch(R"({"ir": 1, "mod": "a", "stage": "alter", "source": "content/old.json", "edits": )" + old_edits + "}", m, &old_b, &rf, &err);
        CHECK(ok && rf.empty() && old_b.edits.size() == 4, "an edit written for recipes 0.1.0 is read whole by the 0.3.0 schema");
        if (ok && old_b.edits.size() == 4) {
            CHECK(old_b.edits[0].field == "duration" && old_b.edits[0].select.id == "game:arrow", "time -> craftTime -> duration through both steps; the id too");
            CHECK(old_b.edits[1].field == "inputs[1].count" && old_b.edits[1].select.id == "game:arrow", "an element path: list and leaf renamed, the index kept");
            CHECK(old_b.edits[2].field == "inputs" && old_b.edits[2].list_values.size() == 1 && old_b.edits[2].list_values[0].leaf("item") &&
                      old_b.edits[2].list_values[0].leaf("item")->t == "game:stone", "a reference value is renamed by its own registry's step (items)");
            CHECK(old_b.edits[3].field == "duration" && old_b.edits[3].select.id == "game:old_*", "an edit written for 0.2.0 starts at its own step; a glob is never renamed");
        }
        bool said = false;
        for (const std::string& n : old_b.migrated) said = said || n.find("recipes.time -> recipes.duration (recipes schema 0.1.0 -> 0.3.0)") != std::string::npos;
        CHECK(said && old_b.migrated.size() >= 6, "each rename is noted for kiln.log and registry.json");
        // a field the running schema has is never renamed (old names are never reused, so a step naming one is a mistake)
        Batch cur;
        parse_batch(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": )" + alter("recipes", "game:arrow", "duration", "op", "4") + "}", m, &cur, &rf, &err);
        CHECK(cur.edits.size() == 1 && cur.edits[0].field == "duration" && cur.migrated.empty(), "a current name stays as it is");
        // the migrated batch composes exactly as the same edits written with the 0.3.0 names
        Batch new_b;
        parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "duration", "op": {"mul": 2}},
            {"registry": "recipes", "select": "game:arrow", "field": "inputs[1].count", "op": 5},
            {"registry": "recipes", "select": {"id": "game:arrow"}, "field": "inputs", "list": {"append": [{"item": "game:stone", "count": 4}]}}]})"), m, &new_b, &rf, &err);
        if (!old_b.edits.empty()) old_b.edits.pop_back();  // the glob edit has no counterpart below
        const Result a = compose(m, b, {}, {mod("a", {old_b})}), c = compose(m, b, {}, {mod("a", {new_b})});
        CHECK(!a.fields.empty() && a.fields.size() == c.fields.size() && a.refused.size() == c.refused.size(), "the same fields and refusals");
        for (const auto& [ref, fo] : a.fields) {
            const auto it = c.fields.find(ref);
            CHECK(it != c.fields.end() && it->second.result == fo.result, ("migrated and current edits give the same " + ref.text()).c_str());
        }
        // a data pack's section goes through the same reader
        std::vector<Batch> out;
        CHECK(lower_section(json::parse(R"({"alter": [{"registry": "recipes", "select": {"id": "game:old_arrow"}, "field": "time", "op": 3}]})"),
                            "pack", "1.0.0", "content/p.json", m, &out, &rf, &err) && out.size() == 1 && out[0].edits.size() == 1 &&
                  out[0].edits[0].field == "duration" && !out[0].migrated.empty(),
              "a data pack's registry section written for 0.1.0 is migrated too");
        // review: the rest of an edit's names go through the same steps
        {
            Schema mm = m;
            FieldSpec station = spec("station", FieldType::Id);
            station.ref = "items";
            mm.registries["recipes"].fields["station"] = station;
            Batch more;
            std::vector<Refusal> rf3;
            const bool ok3 = parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [
                {"registry": "recipes", "select": "game:arrow", "field": "ingredients", "list": {"append": [{"item": "game:stone_old", "amount": 4}]}},
                {"registry": "recipes", "select": {"id": "game:*", "where": {"time": ">=1"}}, "field": "time", "op": {"mul": 2}},
                {"registry": "recipes", "select": "game:arrow", "field": "station", "op": {"set": "game:stone_old"}},
                {"registry": "recipes", "select": "game:arrow", "field": "inputs[0]", "op": {"set": {"item": "game:stone_old", "amount": 2}}}]})"),
                                         mm, &more, &rf3, &err);
            std::string why3;
            for (const Refusal& x : rf3) why3 += " #" + std::to_string(x.n) + " " + x.reason;
            CHECK(ok3 && rf3.empty() && more.edits.size() == 4, ("an element's leaf, a where field and a set reference are renamed too:" + why3).c_str());
            if (ok3 && more.edits.size() == 4) {
                const Value* count = more.edits[0].list_values.empty() ? nullptr : more.edits[0].list_values[0].leaf("count");
                CHECK(more.edits[0].field == "inputs" && count && count->i == 4 && more.edits[0].list_values[0].leaf("item")->t == "game:stone",
                      "an appended element written with 0.1.0's leaf name (amount) is read as inputs[].count");
                CHECK(more.edits[1].select.where.is_object() && more.edits[1].select.where.contains("duration") && !more.edits[1].select.where.contains("time"),
                      "a where condition's field (time) is read as duration");
                CHECK(more.edits[2].op.set && more.edits[2].op.value.t == "game:stone", "a reference set with {\"set\": id} is renamed like a plain one");
                const Value& el = more.edits[3].op.value;
                CHECK(el.leaf("count") && el.leaf("count")->i == 2 && el.leaf("item") && el.leaf("item")->t == "game:stone", "a whole element set with old names");
            }
            // a mod that names one field twice, by its old and its new name: refused (which value it meant is unknown)
            Batch twice;
            std::vector<Refusal> rf4;
            parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "add", "edits": [
                {"registry": "recipes", "entry": "add", "id": "a:bolt", "like": "game:old_arrow", "fields": {"time": 3, "duration": 4}}]})"), mm, &twice, &rf4, &err);
            CHECK(twice.edits.empty() && rf4.size() == 1 && rf4[0].reason.find("names recipes.duration twice") != std::string::npos,
                  ("an add naming duration and its old name time is refused, not silently one of them: " + (rf4.empty() ? std::string("none") : rf4[0].reason)).c_str());
            Batch twice2;
            std::vector<Refusal> rf5;
            parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [
                {"registry": "recipes", "select": "game:arrow", "field": "inputs", "list": {"append": [{"item": "game:stone", "amount": 4, "count": 5}]}}]})"),
                        mm, &twice2, &rf5, &err);
            CHECK(twice2.edits.empty() && rf5.size() == 1 && rf5[0].reason.find("twice") != std::string::npos,
                  ("an element naming count and its old name amount is refused: " + (rf5.empty() ? std::string("none") : rf5[0].reason)).c_str());
        }
        // without migrations nothing is renamed: the unknown name is refused as before
        Batch plain;
        std::vector<Refusal> rf2;
        parse_batch(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": )" + alter("recipes", "game:arrow", "time", "op", "4") + "}", s, &plain, &rf2, &err);
        CHECK(plain.edits.empty() && rf2.size() == 1 && rf2[0].reason.find("no field \"time\"") != std::string::npos, "no migration: the old name is refused, with why");
    }

    // ---- EMBER Q2: other names of fields (a schema's aliases), read as the field always, with no step and no note ----
    {
        Schema m = s;
        m.registries["recipes"].aliases = {{"cookTime", "duration"}};
        Batch a;
        std::vector<Refusal> rf;
        std::string err;
        const bool ok = parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [
            {"registry": "recipes", "select": "game:arrow", "field": "cookTime", "op": {"mul": 2}},
            {"registry": "recipes", "select": {"id": "game:*", "where": {"cookTime": ">=1"}}, "field": "duration", "op": {"add": 1}}]})"),
                                    m, &a, &rf, &err);
        CHECK(ok && rf.empty() && a.edits.size() == 2 && a.edits[0].field == "duration", "an alias is read as its field (cookTime is duration)");
        CHECK(a.migrated.empty(), "an alias is no migration: nothing is noted, the edit names the field");
        CHECK(a.edits.size() == 2 && a.edits[1].select.where.is_object() && a.edits[1].select.where.contains("duration") &&
                  !a.edits[1].select.where.contains("cookTime"),
              "a where condition naming the alias names the field");
        Batch own;
        parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [
            {"registry": "recipes", "select": "game:arrow", "field": "duration", "op": {"mul": 2}}]})"), m, &own, &rf, &err);
        if (!a.edits.empty()) a.edits.pop_back();
        const Result x = compose(m, b, {}, {mod("a", {a})}), y = compose(m, b, {}, {mod("a", {own})});
        CHECK(!x.fields.empty() && x.fields.size() == y.fields.size(), "the alias's edit and the field's own give the same fields");
        for (const auto& [ref, fo] : x.fields) {
            const auto it = y.fields.find(ref);
            CHECK(it != y.fields.end() && it->second.result == fo.result && ref.field == "duration",
                  ("the same value under the field's name: " + ref.text()).c_str());
        }
        Batch twice;
        std::vector<Refusal> rf2;
        parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "add", "edits": [
            {"registry": "recipes", "entry": "add", "id": "a:bolt", "like": "game:arrow", "fields": {"cookTime": 3, "duration": 4}}]})"), m, &twice, &rf2, &err);
        CHECK(twice.edits.empty() && rf2.size() == 1 && rf2[0].reason.find("names recipes.duration twice") != std::string::npos &&
                  rf2[0].reason.find("another name of it") != std::string::npos,
              ("an add naming the field by both names is refused: " + (rf2.empty() ? std::string("none") : rf2[0].reason)).c_str());
        Batch plain;
        std::vector<Refusal> rf3;
        parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [
            {"registry": "recipes", "select": "game:arrow", "field": "cookTime", "op": 4}]})"), s, &plain, &rf3, &err);
        CHECK(plain.edits.empty() && rf3.size() == 1 && rf3[0].reason.find("no field \"cookTime\"") != std::string::npos,
              "a schema without the alias refuses the other name, with why");
    }

    // ---- rel322 review: every whole-number field refuses a fraction with not_exact, named at the edit's own place (the field's
    // name, an alias's field too; an element's leaf under its list), never rounded; whole floats and relative ops still read ----
    {
        Schema m = s;
        FieldSpec level = spec("xpCurve.levelMax", FieldType::Int, Applies::Restart);
        level.min = 1, level.max = 100000;
        m.registries["balance"].fields[level.name] = level;
        m.registries["balance"].aliases = {{"playerLevelMax", "xpCurve.levelMax"}};
        const std::string tail = " is a whole number; ";
        const std::pair<std::string, std::string> cases[] = {
            {R"({"registry": "balance", "select": "game:balance", "field": "xpCurve.levelMax", "op": 50.5})", "balance.xpCurve.levelMax of game:balance" + tail + "50.5"},
            {R"({"registry": "balance", "select": "game:balance", "field": "playerLevelMax", "op": 50.5})", "balance.xpCurve.levelMax of game:balance" + tail + "50.5"},
            {R"({"registry": "balance", "select": "game:balance", "field": "altarsPerFlameLevel", "op": [1, 2.5]})", "balance.altarsPerFlameLevel of game:balance" + tail + "2.5"},
            {R"({"registry": "balance", "select": "game:balance", "field": "altarsPerFlameLevel[2]", "op": 2.5})", "balance.altarsPerFlameLevel[2] of game:balance" + tail + "2.5"},
            {R"({"registry": "recipes", "select": "game:arrow", "field": "inputs", "op": [{"item": "game:wood", "count": 2.5}]})", "recipes.inputs[].count of game:arrow" + tail + "2.5"},
            {R"({"registry": "recipes", "select": "game:arrow", "field": "inputs", "list": {"append": [{"item": "game:stone", "count": 4.5}]}})", "recipes.inputs[].count of game:arrow" + tail + "4.5"},
            {R"({"registry": "recipes", "select": "game:arrow", "field": "inputs[1].count", "op": 3.5})", "recipes.inputs[1].count of game:arrow" + tail + "3.5"},
            {R"({"registry": "recipes", "select": "game:arrow", "field": "inputs[1]", "op": {"set": {"item": "game:flint", "count": 3.5}}})", "recipes.inputs[1].count of game:arrow" + tail + "3.5"},
            {R"({"registry": "drops", "select": "game:d", "field": "entries[0].count.min", "op": 1.5})", "drops.entries[0].count.min of game:d" + tail + "1.5"},
        };
        for (const auto& [edit, want] : cases) {
            Batch x;
            std::vector<Refusal> rf;
            std::string err;
            parse_batch(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [)" + edit + "]}", m, &x, &rf, &err);
            const std::string got = rf.size() == 1 ? rf[0].reason : "(" + std::to_string(rf.size()) + " refusals) " + err;
            CHECK(x.edits.empty() && got == "not_exact: " + want + " was not written", ("not_exact by its place: " + got + " | want " + want).c_str());
        }
        Batch ok;
        std::vector<Refusal> rf;
        std::string err;
        parse_batch(std::string(R"({"ir": 1, "mod": "a", "stage": "alter", "edits": [
            {"registry": "balance", "select": "game:balance", "field": "playerLevelMax", "op": 50.0},
            {"registry": "recipes", "select": "game:arrow", "field": "inputs[0].count", "op": {"mul": 1.5}},
            {"registry": "recipes", "select": "game:arrow", "field": "duration", "op": 2.5}]})"), m, &ok, &rf, &err);
        CHECK(rf.empty() && ok.edits.size() == 3 && ok.edits[0].op.value == Value::integer(50),
              "a whole float, a fractional relative op and a fractional float field all read");
    }

    // ---- api-shape (dev.32): an appended element's struct leaves nested, as the C# types and the docs show them ----
    {
        std::vector<Refusal> rf;
        const Batch nb = batch(s, "a", "alter", R"([
            {"registry": "drops", "select": "game:dt", "field": "entries", "list": {"append": [{"item": "game:x", "count": {"min": 1, "max": 3}, "chance": 0.5}]}},
            {"registry": "drops", "select": "game:dt", "field": "entries", "list": {"append": [{"item": "game:x", "count.min": 1, "count.max": 3, "chance": 0.5}]}},
            {"registry": "drops", "select": "game:dt", "field": "entries", "list": {"remove": [{"item": "game:x", "count": {"max": 3}}]}},
            {"registry": "drops", "select": "game:dt", "field": "entries[0]", "op": {"set": {"item": "game:y", "count": {"min": 2}}}}])", &rf);
        CHECK(rf.empty() && nb.edits.size() == 4, ("nested leaves parse in append, remove and a whole element's set: " + (rf.empty() ? std::string("ok") : rf[0].reason)).c_str());
        if (rf.empty() && nb.edits.size() == 4) {
            const Value& nested = nb.edits[0].list_values.at(0);
            const Value& dotted = nb.edits[1].list_values.at(0);
            CHECK(nested == dotted && nested.keys == std::vector<std::string>({"chance", "count.max", "count.min", "item"}),
                  "a nested element is the dotted one: the same leaves, keyed count.min / count.max, sorted");
            CHECK(nb.edits[2].list_values.at(0).leaf("count.max") && nb.edits[2].list_values.at(0).leaf("count.max")->i == 3, "a removal names a nested leaf");
            CHECK(nb.edits[3].op.value.leaf("count.min") && nb.edits[3].op.value.leaf("count.min")->i == 2, "a whole element's set takes nested leaves");
        }
        auto refused = [&](const char* edits, const char* why) {
            std::vector<Refusal> r;
            const Batch x = batch(s, "a", "alter", edits, &r);
            const bool ok = x.edits.empty() && r.size() == 1 && r[0].reason.find(why) != std::string::npos;
            if (!ok) std::printf("  refusal: %s\n", r.empty() ? "(none)" : r[0].reason.c_str());
            return ok;
        };
        CHECK(refused(R"([{"registry": "drops", "select": "game:dt", "field": "entries", "list": {"append": [{"item": "game:x", "count": {"min": 1}, "count.min": 2}]}}])", "twice"),
              "one leaf given nested and dotted is refused (which one it meant is unknown)");
        CHECK(refused(R"([{"registry": "drops", "select": "game:dt", "field": "entries", "list": {"append": [{"item": "game:x", "count": {"least": 1}}]}}])", "no field \"count.least\""),
              "a nested name the element does not have is refused by its dotted name");
        CHECK(refused(R"([{"registry": "drops", "select": "game:dt", "field": "entries", "list": {"append": [{"item": "game:x", "count": 2}]}}])", "no field \"count\""),
              "a struct given as a plain value is refused");
        CHECK(refused(R"([{"registry": "drops", "select": "game:dt", "field": "entries", "list": {"append": [{"item": "game:x", "count": {"min": 2000}}]}}])", "count.min: 2000"),
              "a nested leaf keeps its range");
        CHECK(refused(R"([{"registry": "recipes", "select": "game:arrow", "field": "inputs", "list": {"append": [{"item": {"id": "game:x"}, "count": 1}]}}])", "item: an id"),
              "an object where a leaf (no struct) belongs is that leaf's wrong value");
    }

    // ---- dev.32 R3c: a registry that takes no entry add or remove says why (the schema's entry.addDoc / removeDoc) ----
    {
        Schema m = s;
        RegistrySpec& bal = m.registries["balance"];
        bal.add_doc = "the table is the game's one balancing table";
        bal.remove_doc = "the game needs its one table";
        std::vector<Refusal> ra, rr;
        batch(m, "a", "add", R"([{"registry": "balance", "entry": "add", "id": "a:more", "like": "game:balance"}])", &ra);
        batch(m, "a", "alter", R"([{"registry": "balance", "entry": "remove", "select": {"id": "game:balance"}}])", &rr);
        CHECK(ra.size() == 1 && ra[0].reason.find("entries are not added to this registry") != std::string::npos &&
                  ra[0].reason.find("the game's one balancing table") != std::string::npos,
              ("an add names the registry's reason: " + (ra.empty() ? std::string("none") : ra[0].reason)).c_str());
        CHECK(rr.size() == 1 && rr[0].reason.find("entries are not removed from this registry") != std::string::npos &&
                  rr[0].reason.find("the game needs its one table") != std::string::npos,
              ("a remove names the registry's reason: " + (rr.empty() ? std::string("none") : rr[0].reason)).c_str());
        std::vector<Refusal> plain;
        batch(s, "a", "add", R"([{"registry": "balance", "entry": "add", "id": "a:more", "like": "game:balance"}])", &plain);
        CHECK(plain.size() == 1 && plain[0].reason == "balance: entries are not added to this registry", "without a reason the refusal is as before");
    }

    // 32.37 lane G: an added entry's shown name and description (per language), and an alter or final edit of them on entries a
    // mod added; a registry that takes none refuses them, and so does a game entry or one an older front-end defined
    {
        Schema t = s;
        t.registries["items"].texts = {"name", "description"};
        BaseModel tb = b;
        BaseModel::Entry pot;
        pot.id = "game:potion";
        pot.fields["tags"] = Value::of_list({});
        pot.fields["perks"] = Value::of_list({});
        tb.registries["items"].push_back(pot);
        // the IR: a text in every language, a per-language object (keys made lower case, '_' read as '-'), and the round trip
        const Batch add = batch(t, "a", "add", R"([{"registry": "items", "entry": "add", "id": "a:lance", "like": "game:chest",
            "name": {"en": "Frost Lance", "pt_BR": "Lanca"}, "description": "Cold."}])");
        CHECK(add.edits.size() == 1 && add.edits[0].texts.at("name").at("en") == "Frost Lance" && add.edits[0].texts.at("name").at("pt-br") == "Lanca" &&
                  add.edits[0].texts.at("description").at("*") == "Cold.", "an add's name per language and description in every language");
        const json round = batch_json(add)["edits"][0];
        CHECK(round["name"] == json::parse(R"({"en": "Frost Lance", "pt-br": "Lanca"})") && round["description"] == "Cold.",
              ("batch_json writes the texts back: " + round.dump()).c_str());
        Batch again;
        std::vector<Refusal> none;
        std::string err;
        CHECK(parse_batch(batch_json(add), t, &again, &none, &err) && none.empty() && again.edits[0].texts == add.edits[0].texts, "and reads them again");
        // refusals: a registry without texts, an empty text, a bad language key, a field next to texts, texts in stage add without an add
        for (const auto& [edits, stage, says] : std::vector<std::tuple<std::string, std::string, std::string>>{
                 {R"([{"registry": "recipes", "entry": "add", "id": "a:r", "like": "game:arrow", "name": "Bolt"}])", "add", "take no name"},
                 {R"([{"registry": "items", "entry": "add", "id": "a:x", "like": "game:chest", "name": ""}])", "add", "is empty"},
                 {R"([{"registry": "items", "entry": "add", "id": "a:x", "like": "game:chest", "name": {"e n": "x"}}])", "add", "is not a language key"},
                 {R"([{"registry": "items", "entry": "add", "id": "a:x", "like": "game:chest", "name": 3}])", "add", "is a text"},
                 {R"([{"registry": "items", "select": "a:x", "field": "tags", "op": [], "name": "x"}])", "alter", "has no \"field\""},
                 {R"([{"registry": "items", "select": "a:x", "name": "x", "exclusive": true}])", "alter", "has no \"exclusive\""},
                 {R"([{"registry": "items", "select": "a:x", "name": "x"}])", "add", "stage add adds entries"},
                 {R"([{"registry": "items", "entry": "remove", "select": "a:x", "name": "x"}])", "alter", "takes no \"name\""}}) {
            std::vector<Refusal> r;
            batch(t, "a", stage, edits, &r);
            CHECK(r.size() == 1 && r[0].reason.find(says) != std::string::npos, (says + ": " + (r.empty() ? std::string("none") : r[0].reason)).c_str());
        }
        // compose: the add's texts, a copy of it starts from them, another mod's alter replaces one language and adds one, a final edit
        // comes after; the mods that wrote each slot in order
        const Result r = compose(t, tb, {}, {
            mod("a", {add, batch(t, "a", "add", R"([{"registry": "items", "entry": "add", "id": "a:lance2", "like": "a:lance"}])")}),
            mod("b", {batch(t, "b", "alter", R"([{"registry": "items", "select": {"id": "a:lance"}, "name": {"en": "Ice Lance", "de": "Eislanze"}}])"),
                      batch(t, "b", "final", R"([{"registry": "items", "select": "a:*", "description": {"fr": "Froid."}}])")})});
        const auto d = r.definitions.find({"items", "a:lance"});
        CHECK(d != r.definitions.end() && d->second.texts.at("name") == TextSet({{"en", "Ice Lance"}, {"pt-br", "Lanca"}, {"de", "Eislanze"}}) &&
                  d->second.texts.at("description") == TextSet({{"*", "Cold."}, {"fr", "Froid."}}),
              "the alter's languages replace those languages, the rest stay; the final adds one");
        CHECK(d != r.definitions.end() && d->second.texts_by.at("name") == std::vector<std::string>({"a", "b"}) &&
                  d->second.texts_by.at("description") == std::vector<std::string>({"a", "b"}), "the writers of each slot, in order");
        const auto d2 = r.definitions.find({"items", "a:lance2"});
        CHECK(d2 != r.definitions.end() && d2->second.texts.at("name").at("en") == "Frost Lance" && d2->second.texts.at("description").count("fr"),
              "a copy of an added entry starts from its texts at its add (not the later alter), and the final's glob reaches it too");
        CHECK(d2 != r.definitions.end() && d2->second.texts_by.at("name") == std::vector<std::string>({"a"}) &&
                  d2->second.texts_by.at("description") == std::vector<std::string>({"a", "b"}),
              "and from their writers (registry.json's textsBy names who wrote what the copy shows)");
        // a game entry's texts are refused with the reason, the whole edit (the added entry it also selects keeps its texts)
        const Result g = compose(t, tb, {}, {mod("a", {add, batch(t, "a", "alter", R"([{"registry": "items", "select": "*", "name": "Thing"}])")})});
        bool game_refused = false;
        for (const Refusal& x : g.refused) game_refused |= x.reason.find("is a game entry") != std::string::npos;
        CHECK(game_refused && g.definitions.at({"items", "a:lance"}).texts.at("name").at("en") == "Frost Lance", "a game entry's texts are refused, whole");
        // 0.2.0-dev.33.3 F: "gameTexts" opts a texts edit in to ONE game entry by its exact id: its own texts (Result::game_texts), never
        // the shared tag's; a second game entry is untouched; a later mod's text of the same slot and language overrides (a line names
        // both), its other languages add; a mod's own entry takes it as a plain texts edit
        {
            BaseModel::Entry twin;
            twin.id = "game:potion_twin";
            twin.fields["tags"] = Value::of_list({});
            twin.fields["perks"] = Value::of_list({});
            BaseModel gb = tb;
            gb.registries["items"].push_back(twin);
            const Batch own = batch(t, "a", "alter", R"([{"registry": "items", "select": "game:potion", "gameTexts": true, "name": {"en": "Frost Draught"}}])");
            CHECK(own.edits.size() == 1 && own.edits[0].game_texts && own.edits[0].texts.at("name").at("en") == "Frost Draught", "gameTexts is read");
            const json again_json = batch_json(own)["edits"][0];
            CHECK(again_json.value("gameTexts", false) && again_json["name"] == json::parse(R"({"en": "Frost Draught"})"),
                  ("batch_json writes gameTexts back (the plan's fingerprint covers it): " + again_json.dump()).c_str());
            Batch back;
            std::vector<Refusal> none2;
            std::string err2;
            CHECK(parse_batch(batch_json(own), t, &back, &none2, &err2) && none2.empty() && back.edits[0].game_texts, "and reads it again");
            const Result gt = compose(t, gb, {}, {
                mod("a", {own}),
                mod("b", {batch(t, "b", "alter", R"([{"registry": "items", "select": "game:potion", "gameTexts": true,
                    "name": {"en": "Ice Draught", "de": "Eistrank"}, "description": "Cold."}])")}),
                mod("c", {batch(t, "c", "add", R"([{"registry": "items", "entry": "add", "id": "c:x", "like": "game:potion"}])"),
                          batch(t, "c", "alter", R"([{"registry": "items", "select": "c:x", "gameTexts": true, "name": "Mine"}])")})});
            const auto it = gt.game_texts.find({"items", "game:potion"});
            CHECK(it != gt.game_texts.end() && it->second.texts.at("name") == TextSet({{"en", "Ice Draught"}, {"de", "Eistrank"}}) &&
                      it->second.texts.at("description") == TextSet({{"*", "Cold."}}),
                  "the game entry's own texts: the later mod's English, its German and its description");
            CHECK(it != gt.game_texts.end() && it->second.by.at("name").at("en") == "b" && it->second.mods == std::vector<std::string>({"a", "b"}),
                  "who shows per slot and language; every mod that gave one, in load order");
            CHECK(!gt.game_texts.count({"items", "game:potion_twin"}), "the other game entry (which may share its tag) has none");
            bool line = false;
            for (const Line& l : gt.lines)
                line |= l.kind == LineKind::Overridden && l.winner == "b" && l.loser == "a" && l.text.find("game:potion's name in language en") != std::string::npos;
            CHECK(line, "an override line names both mods");
            bool refused_any = false;
            for (const Refusal& x : gt.refused) refused_any |= x.mod == "a" || x.mod == "b";
            CHECK(!refused_any, "nothing of a or b refused");
            CHECK(gt.definitions.count({"items", "c:x"}) && gt.definitions.at({"items", "c:x"}).texts.at("name").at("*") == "Mine" &&
                      !gt.game_texts.count({"items", "c:x"}),
                  "a mod's own entry takes gameTexts as its plain texts");
            // compose after (a pack reload): the established game texts stay
            const Result after = compose(t, gb, {}, {mod("a", {own})}, gt);
            CHECK(after.game_texts.count({"items", "game:potion"}), "a composition after the start keeps the game texts");
            CHECK(compose_after(t, gb, gt, {}).game_texts == gt.game_texts, "a later pass with no text edits preserves the GameStart plan");
            // refusals: a pattern, a where, traits, no text, an add or remove, a value that is no boolean
            for (const auto& [edits, says] : std::vector<std::pair<std::string, std::string>>{
                     {R"([{"registry": "items", "select": "game:pot*", "gameTexts": true, "name": "x"}])", "exact id"},
                     {R"([{"registry": "items", "select": "*", "gameTexts": true, "name": "x"}])", "exact id"},
                     {R"([{"registry": "items", "select": {"id": "game:potion", "where": {"tags": "x"}}, "gameTexts": true, "name": "x"}])", "exact id"},
                     {R"([{"registry": "items", "select": {"id": "game:potion", "has": ["t"]}, "gameTexts": true, "name": "x"}])", "exact id"},
                     {R"([{"registry": "items", "select": "game:potion", "gameTexts": false, "field": "tags", "op": []}])", "gives no text"},
                     {R"([{"registry": "items", "select": "game:potion", "gameTexts": true}])", "gives no text"},
                     {R"([{"registry": "items", "select": "game:potion", "gameTexts": true, "field": "tags", "op": []}])", "gives no text"},
                     {R"([{"registry": "items", "entry": "remove", "select": "game:potion", "gameTexts": true, "name": "x"}])", "not to an entry add"},
                     {R"([{"registry": "items", "select": "game:potion", "gameTexts": 1, "name": "x"}])", "is true or false"}}) {
                std::vector<Refusal> r;
                batch(t, "a", "alter", edits, &r);
                CHECK(r.size() == 1 && r[0].reason.find(says) != std::string::npos, (says + ": " + (r.empty() ? std::string("none") : r[0].reason)).c_str());
            }
            // without the opt-in a game entry's texts stay refused (the shared tag): the edit as before
            const Result plain_game = compose(t, gb, {}, {mod("a", {batch(t, "a", "alter", R"([{"registry": "items", "select": "game:potion", "name": "x"}])")})});
            bool still = false;
            for (const Refusal& x : plain_game.refused) still |= x.reason.find("is a game entry") != std::string::npos;
            CHECK(still && plain_game.game_texts.empty(), "without gameTexts a game entry's texts are refused as before");
        }
        // an add with no texts: none (the like entry's tag stays); the report lists them for one that has
        const Result plain = compose(t, tb, {}, {mod("a", {batch(t, "a", "add", R"([{"registry": "items", "entry": "add", "id": "a:plain", "like": "game:potion"}])")})});
        CHECK(plain.definitions.at({"items", "a:plain"}).texts.empty(), "an add without texts has none (it shows its like entry's)");

        // Lore notes (registry "lore"): texts alone, of any length; two mods on one note; a live change on top; an id the game
        // lacks names similar ones; an item's text still ends at 4,096 bytes
        {
            Schema ls = t;
            RegistrySpec lore;
            lore.name = "lore";
            lore.version = "0.1.0";
            lore.add = lore.remove = false;
            lore.texts = {"name", "description"};
            ls.registries["lore"] = lore;
            BaseModel lb = tb;
            BaseModel::Entry note1, note2;
            note1.id = "game:lore_1a2b3c4d";
            note2.id = "game:lore_1a2b3c4f";
            lb.registries["lore"] = {note1, note2};

            const auto shown = [](const Result& r, const char* slot, const char* language) -> std::string {
                const auto entry = r.game_texts.find({"lore", "game:lore_1a2b3c4d"});
                if (entry == r.game_texts.end()) return "(no entry)";
                const auto texts = entry->second.texts.find(slot);
                if (texts == entry->second.texts.end()) return "(no slot)";
                const auto text = texts->second.find(language);
                return text == texts->second.end() ? "(no language)" : text->second;
            };
            const auto by = [](const Result& r, const char* slot, const char* language) -> std::string {
                const auto entry = r.game_texts.find({"lore", "game:lore_1a2b3c4d"});
                if (entry == r.game_texts.end()) return "(no entry)";
                const auto mods = entry->second.by.find(slot);
                if (mods == entry->second.by.end()) return "(no slot)";
                const auto who = mods->second.find(language);
                return who == mods->second.end() ? "(no language)" : who->second;
            };

            const std::string long_body(20000, 'L');
            const std::string first = json::array({{{"registry", "lore"}, {"select", "game:lore_1a2b3c4d"}, {"gameTexts", true},
                                                    {"name", {{"en", "First Title"}, {"de", "Erster Titel"}}},
                                                    {"description", {{"en", long_body}}}}})
                                          .dump();
            std::vector<Refusal> long_ref;
            const Batch mod_a = batch(ls, "mod-a", "alter", first, &long_ref);
            CHECK(long_ref.empty() && mod_a.edits.size() == 1,
                  ("a lore text takes 20,000 characters: " + (long_ref.empty() ? std::string("ok") : long_ref[0].reason)).c_str());
            const Batch mod_b = batch(ls, "mod-b", "alter",
                R"([{"registry":"lore","select":"game:lore_1a2b3c4d","gameTexts":true,"name":{"en":"Second Title"}}])");
            const Result lr = compose(ls, lb, {}, {mod("mod-a", {mod_a}), mod("mod-b", {mod_b})});
            CHECK(shown(lr, "name", "en") == "Second Title" && by(lr, "name", "en") == "mod-b", "two mods: the later one's English");
            CHECK(shown(lr, "name", "de") == "Erster Titel" && by(lr, "name", "de") == "mod-a",
                  "a language only one of them gives keeps that mod's text");
            CHECK(shown(lr, "description", "en") == long_body && by(lr, "description", "en") == "mod-a", "the long body is whole");

            const Batch live = batch(ls, "mod-c", "alter",
                R"([{"registry":"lore","select":"game:lore_1a2b3c4d","gameTexts":true,"name":{"en":"Live Title"}}])");
            const Result after = compose_after(ls, lb, lr, {mod("mod-c", {live})});
            CHECK(shown(after, "name", "en") == "Live Title" && by(after, "name", "en") == "mod-c" &&
                      shown(after, "name", "de") == "Erster Titel" && shown(after, "description", "en") == long_body,
                  "a live change goes over this start's texts, language by language");

            // a text without a language is every language's: a later mod's shows to the players whose language an earlier mod named too
            const Batch every = batch(ls, "mod-d", "alter",
                R"([{"registry":"lore","select":"game:lore_1a2b3c4d","gameTexts":true,"name":"One Title"}])");
            const Result er = compose(ls, lb, {}, {mod("mod-a", {mod_a}), mod("mod-d", {every})});
            const auto told = [](const Result& r, const std::string& language) {
                return std::count_if(r.lines.begin(), r.lines.end(), [&](const Line& l) {
                    return l.kind == LineKind::Overridden && l.winner == "mod-d" && l.loser == "mod-a" &&
                           l.text.find("in language " + language + " was mod-a's") != std::string::npos;
                });
            };
            CHECK(shown(er, "name", "*") == "One Title" && by(er, "name", "*") == "mod-d" && shown(er, "name", "en") == "(no language)" &&
                      shown(er, "name", "de") == "(no language)" && by(er, "name", "en") == "(no language)",
                  "a later plain title replaces an earlier mod's languages");
            CHECK(told(er, "en") == 1 && told(er, "de") == 1, "and the report names both titles that no longer show");
            CHECK(shown(er, "description", "en") == long_body, "the text it does not give stays the earlier mod's");
            const Result ea = compose_after(ls, lb, lr, {mod("mod-d", {every})});
            CHECK(shown(ea, "name", "*") == "One Title" && shown(ea, "name", "de") == "(no language)", "a live one does so too");

            const Batch bad_id = batch(ls, "mod-a", "alter",
                R"([{"registry":"lore","select":"game:lore_1a2b3c4e","gameTexts":true,"name":"Missing"}])");
            const Result br = compose(ls, lb, {}, {mod("mod-a", {bad_id})});
            CHECK(br.game_texts.empty() && br.refused.size() == 1 && br.refused[0].reason.find("game:lore_1a2b3c4d") != std::string::npos,
                  ("an unknown lore id names similar ones: " + (br.refused.empty() ? std::string("(none)") : br.refused[0].reason)).c_str());

            const std::string item_long = json::array({{{"registry", "items"}, {"select", "game:potion"}, {"gameTexts", true},
                                                        {"name", std::string(4097, 'n')}}})
                                              .dump();
            std::vector<Refusal> item_ref;
            batch(ls, "mod-a", "alter", item_long, &item_ref);
            CHECK(item_ref.size() == 1 && item_ref[0].reason.find("4096") != std::string::npos,
                  ("an item's text is still at most 4,096 bytes: " + (item_ref.empty() ? std::string("accepted") : item_ref[0].reason)).c_str());
        }

        // 1.0: a later plain string ("*") replaces what earlier mods gave in any language in items, perks and buffs too
        // (both stock gameTexts entries and mod-added entries), while a language object changes only the languages it names
        {
            Schema ms = t;
            BaseModel mb = tb;
            for (const char* extra : {"perks", "buffs"}) {
                RegistrySpec spec;
                spec.name = extra;
                spec.version = "1.0.0";
                spec.add = true;
                spec.remove = false;
                spec.texts = {"name", "description"};
                ms.registries[extra] = spec;
            }
            BaseModel::Entry perk_e, buff_e;
            perk_e.id = "game:perk_frost";
            buff_e.id = "game:buff_chill";
            mb.registries["perks"] = {perk_e};
            mb.registries["buffs"] = {buff_e};

            const std::vector<std::pair<std::string, std::string>> targets = {
                {"items", "game:potion"},
                {"perks", "game:perk_frost"},
                {"buffs", "game:buff_chill"},
            };
            for (const auto& [reg, game_id] : targets) {
                const auto stock = [&](const char* mod_id, const json& name_val, const json& desc_val = nullptr) {
                    json e = {{"registry", reg}, {"select", game_id}, {"gameTexts", true}, {"name", name_val}};
                    if (!desc_val.is_null()) e["description"] = desc_val;
                    return batch(ms, mod_id, "alter", json::array({e}).dump());
                };
                const Batch ma = stock("mod-a", {{"en", "First"}, {"de", "Erster"}}, {{"en", "Long desc"}});
                const Batch mb_plain = stock("mod-b", "One Name");
                const Batch mc_obj = stock("mod-c", {{"de", "Nur Deutsch"}});

                const Result r_plain = compose(ms, mb, {}, {mod("mod-a", {ma}), mod("mod-b", {mb_plain})});
                const auto gt = r_plain.game_texts.find({reg, game_id});
                const auto told = [&](const std::string& lang) {
                    return std::count_if(r_plain.lines.begin(), r_plain.lines.end(), [&](const Line& l) {
                        return l.kind == LineKind::Overridden && l.winner == "mod-b" && l.loser == "mod-a" &&
                               l.field.registry == reg && l.text.find("in language " + lang + " was mod-a's") != std::string::npos;
                    });
                };
                using ByMap = std::map<std::string, std::string>;
                CHECK(gt != r_plain.game_texts.end() && gt->second.texts.at("name") == TextSet({{"*", "One Name"}}) &&
                          gt->second.by.at("name") == ByMap({{"*", "mod-b"}}) &&
                          gt->second.texts.at("description") == TextSet({{"en", "Long desc"}}),
                      (reg + ": a later plain string replaces earlier mods' languages on a stock entry").c_str());
                CHECK(told("en") == 1 && told("de") == 1,
                      (reg + ": override report names both replaced languages").c_str());

                const Result r_obj = compose(ms, mb, {}, {mod("mod-a", {ma}), mod("mod-b", {mb_plain}), mod("mod-c", {mc_obj})});
                const auto gto = r_obj.game_texts.find({reg, game_id});
                CHECK(gto != r_obj.game_texts.end() &&
                          gto->second.texts.at("name") == TextSet({{"*", "One Name"}, {"de", "Nur Deutsch"}}) &&
                          gto->second.by.at("name").at("*") == "mod-b" && gto->second.by.at("name").at("de") == "mod-c",
                      (reg + ": a later object replaces only the language it names").c_str());

                // added entries follow the same rule
                const std::string added_id = "mod-a:own";
                const Batch add_own = batch(ms, "mod-a", "add",
                    json::array({{{"registry", reg}, {"entry", "add"}, {"id", added_id}, {"like", game_id},
                                  {"name", {{"en", "Added En"}, {"de", "Added De"}}}, {"description", {{"en", "Added Desc"}}}}}).dump());
                const Batch alt_plain = batch(ms, "mod-b", "alter",
                    json::array({{{"registry", reg}, {"select", added_id}, {"name", "Plain Added"}}}).dump());
                const Batch alt_obj = batch(ms, "mod-c", "alter",
                    json::array({{{"registry", reg}, {"select", added_id}, {"name", {{"fr", "Ajoute"}}}}}).dump());
                const Result ra_plain = compose(ms, mb, {}, {mod("mod-a", {add_own}), mod("mod-b", {alt_plain})});
                const auto da = ra_plain.definitions.find({reg, added_id});
                CHECK(da != ra_plain.definitions.end() && da->second.texts.at("name") == TextSet({{"*", "Plain Added"}}) &&
                          da->second.texts.at("description") == TextSet({{"en", "Added Desc"}}),
                      (reg + ": a later plain string replaces earlier languages on an added entry").c_str());
                const Result ra_obj = compose(ms, mb, {}, {mod("mod-a", {add_own}), mod("mod-b", {alt_plain}), mod("mod-c", {alt_obj})});
                const auto dao = ra_obj.definitions.find({reg, added_id});
                CHECK(dao != ra_obj.definitions.end() &&
                          dao->second.texts.at("name") == TextSet({{"*", "Plain Added"}, {"fr", "Ajoute"}}),
                      (reg + ": a later object on an added entry changes only the language it names").c_str());
            }
        }
    }

    // Codex R4-02: a value's text as to_json().dump() writes it, counted without making it (a registry's read refuses a value longer
    // than its caller may take before it writes any of it), exactly, and no further than its limit: a long list stops at the element
    // that goes over
    {
        std::vector<Value> items;
        for (int k = 0; k < 100000; ++k) items.push_back(Value::integer(k));
        Value inner;
        inner.kind = Value::Struct, inner.keys = {"a \"key\"", "b"}, inner.list = {Value::number(2.0), Value::text("t\u00e9\n")};
        const std::vector<Value> values = {Value::integer(-42), Value::number(1.5), Value::number(2.0), Value::number(1e+20), Value::number(0.1),
                                           Value::number(-0.0), Value::boolean(true), Value::boolean(false), Value::text("a \"q\"\t\u0001"), Value{},
                                           Value::of_list({Value::integer(1), inner, Value::of_list({})}), inner, Value::of_list(items)};
        for (const Value& v : values) {
            const size_t n = v.to_json().dump().size();
            CHECK(text_size(v) == n, ("text_size is dump's: " + std::to_string(text_size(v)) + " for " + std::to_string(n)).c_str());
            CHECK(text_size(v, n) == n && text_size(v, n - 1) == n, "within its limit, and one more than a limit it goes over");
        }
        size_t visited = 0;
        CHECK(text_size(Value::of_list(items), 1000, &visited) == 1001 && visited < 300, ("a long list stops where it goes over: " + std::to_string(visited) + " values").c_str());
    }

    std::printf("registry-ir-test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
