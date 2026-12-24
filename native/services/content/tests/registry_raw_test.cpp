// SPDX-License-Identifier: MIT
// Host test of the edit IR's Advanced tier (owner decision D5): raw member paths in registry edits (registry/ir.cpp's reader,
// registry/compose.cpp's per-entry resolution), and the conflict lines the report needs (exclusive, certainty). The IR's
// published example (schema/examples/registry-ir.json, argv[1]) is read by the same reader, so the JSON Schema and the
// native reader agree on it.
#include <cstdio>
#include <fstream>
#include <sstream>
#include <algorithm>
#include <string>

#include "../registry/compose.h"

using namespace kc::registry;

static int g_fail = 0, g_pass = 0;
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

static Schema schema(bool raw_items = true) {
    Schema s;
    RegistrySpec items;
    items.name = "items", items.version = "1.0.0", items.raw = raw_items;
    FieldSpec ms = spec("maxStack", FieldType::Int, Applies::WorldLoad);
    ms.min = 1, ms.max = 65535;
    FieldSpec pw = spec("power", FieldType::Float);
    pw.min = 0, pw.max = 100000;
    FieldSpec perks = spec("perks", FieldType::List);
    perks.element = FieldType::Id, perks.max_items = 3;
    FieldSpec rarity = spec("rarity", FieldType::Enum);
    rarity.enum_values = {"Common", "Uncommon", "Rare", "Epic", "Legendary"};
    for (const FieldSpec& f : {ms, pw, perks, rarity}) items.fields[f.name] = f;
    s.registries["items"] = items;
    RegistrySpec bal;
    bal.name = "balance", bal.version = "1.0.0", bal.add = bal.remove = false;  // raw not allowed here
    FieldSpec cap = spec("levelCap", FieldType::Int, Applies::Restart);
    cap.min = 1, cap.max = 100;
    bal.fields[cap.name] = cap;
    s.registries["balance"] = bal;
    return s;
}

static const std::string kSword = "game:weapon_t1_sword", kAxe = "game:weapon_t1_axe", kLogs = "game:material_t1_wood_logs";

// The game's members as S5's model would resolve them: weapons have damageSetup (float), every item has maxStackSize (u16,
// a Kiln field's member), rarity (an enum), itemId (an identity, read-only) and a u8 tier; materials have no damageSetup.
static BaseModel base() {
    BaseModel b;
    auto item = [](const std::string& id, int64_t stack) {
        BaseModel::Entry e;
        e.id = id;
        e.fields["maxStack"] = Value::integer(stack);
        e.fields["power"] = Value::number(10);
        e.fields["perks"] = Value::of_list({});
        return e;
    };
    b.registries["items"] = {item(kSword, 1), item(kAxe, 1), item(kLogs, 10)};
    BaseModel::Entry bal;
    bal.id = "game:balance";
    bal.fields["levelCap"] = Value::integer(50);
    b.registries["balance"] = {bal};
    b.raw = [](const std::string& reg, const std::string& id, const std::string& key, std::string* why) -> std::optional<RawMember> {
        if (reg != "items") return *why = "no raw members in " + reg, std::nullopt;
        RawMember m;
        if (key == "damagesetup.dmgmod") {
            if (id.find("weapon") == std::string::npos) return *why = "keen::ItemInfo of " + id + " has no damageSetup on this build", std::nullopt;
            m.spec = spec("damageSetup.dmgMod", FieldType::Float);
            m.value = Value::number(1.0);
            return m;
        }
        if (key == "maxstacksize") {
            m.spec = spec("maxStackSize", FieldType::Int, Applies::WorldLoad);
            m.spec.min = 0, m.spec.max = 65535;
            m.value = Value::integer(id == kLogs ? 10 : 1);
            return m;
        }
        if (key == "modes[0].weight") {  // a member inside a list: the path has brackets of its own
            m.spec = spec("modes[0].weight", FieldType::Float);
            m.value = Value::number(2.0);
            return m;
        }
        if (key == "tier") {
            m.spec = spec("tier", FieldType::Int);
            m.spec.min = 0, m.spec.max = 255;
            m.value = Value::integer(1);
            return m;
        }
        if (key == "itemid") {
            m.spec = spec("itemId", FieldType::Int);
            m.spec.read_only = true;
            m.value = Value::integer(42);
            return m;
        }
        if (key == "rarityoverride") {
            m.spec = spec("rarityOverride", FieldType::Enum);
            m.spec.enum_values = {"None", "Common", "Legendary"};
            m.value = Value::text("None");
            return m;
        }
        if (key == "openenum") {  // decoded tree without reflection enum table: enum_values stays empty until write time
            m.spec = spec("openEnum", FieldType::Enum);
            m.spec.open_enum = true;
            m.value = Value::text("Default");
            return m;
        }
        if (key == "closedenum") {  // empty enum_values without open_enum (e.g. a non-raw schema enum): never accepts strings
            m.spec = spec("closedEnum", FieldType::Enum);
            m.value = Value::text("Default");
            return m;
        }
        if (key == "damagesetup.power") {  // the member behind Kiln's power (converted through gear's formula)
            m.spec = spec("damageSetup.power", FieldType::Float);
            m.value = Value::number(3.0);
            return m;
        }
        return *why = "keen::ItemInfo has no member " + key + " on this build", std::nullopt;
    };
    b.raw_cover["items"]["maxstacksize"] = {"maxStack", false};
    b.raw_cover["items"]["damagesetup.power"] = {"power", true};
    return b;
}

static Batch batch(const Schema& s, const std::string& mod, const std::string& stage, const std::string& edits, std::vector<Refusal>* refused = nullptr) {
    Batch b;
    std::vector<Refusal> r;
    std::string err;
    const bool ok = parse_batch(std::string(R"({"ir": 1, "mod": ")") + mod + R"(", "stage": ")" + stage + R"(", "source": "content/t.json", "edits": )" + edits + "}", s, &b, &r, &err);
    if (!ok) std::printf("batch: %s\n", err.c_str());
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

static int lines(const Result& r, LineKind k) {
    int n = 0;
    for (const Line& l : r.lines) n += l.kind == k;
    return n;
}

static const Line* line(const Result& r, LineKind k) {
    for (const Line& l : r.lines)
        if (l.kind == k) return &l;
    return nullptr;
}

static bool refused_with(const Result& r, const std::string& mod, const char* text) {
    for (const Refusal& x : r.refused)
        if (x.mod == mod && x.reason.find(text) != std::string::npos) return true;
    return false;
}

static std::string alter_raw(const std::string& id, const std::string& raw, const std::string& extra = "") {
    return R"([{"registry": "items", "select": {"id": ")" + id + R"("}, "raw": )" + raw + extra + "}]";
}

// ---- dev.32 R2d: a raw map (buffs.configs) ----
// buffs: magnitude (the one Sint32 or float config), tick.interval (the time its program waits on), configs (the raw map). The
// burn carries 0x765574f2 (its tick, time 0.9), 0xfe2ff8bc (its magnitude, sint32 3), 0x33333333 (sint32 7, no named field) and
// a buff reference 0x5adb2644; the shock carries 0xe21b4b72 (its tick, time 0.2), 0x11111111 (an enum: Small of None, Small,
// Big) and 0xc24ecbbb (float 0.5).
static Schema map_schema() {
    Schema s;
    RegistrySpec buffs;
    buffs.name = "buffs", buffs.version = "0.1.2", buffs.add = buffs.remove = false;
    FieldSpec mag = spec("magnitude", FieldType::Float);
    mag.min = -1000000, mag.max = 1000000, mag.ops = FieldOps::Number;
    FieldSpec tick = spec("tick.interval", FieldType::Float);
    tick.min = 0, tick.max = 3600, tick.ops = FieldOps::Number;
    FieldSpec dur = spec("duration", FieldType::Float);
    dur.min = 0, dur.max = 86400, dur.ops = FieldOps::Number;
    FieldSpec configs = spec("configs", FieldType::Map);
    configs.keys = "configId", configs.raw_tier = true, configs.ops = FieldOps::Number;
    for (const FieldSpec& f : {mag, tick, dur, configs}) buffs.fields[f.name] = f;
    s.registries["buffs"] = buffs;
    return s;
}

static Value cell(const char* kind, Value v, std::vector<std::string> values = {}) {
    Value c;
    c.kind = Value::Struct;
    c.keys = {"kind", "value"};
    c.list = {Value::text(kind), std::move(v)};
    if (!values.empty()) {
        std::vector<Value> vs;
        for (const std::string& n : values) vs.push_back(Value::text(n));
        c.keys.push_back("values"), c.list.push_back(Value::of_list(std::move(vs)));
    }
    return c;
}

static Value configs(std::vector<std::pair<std::string, Value>> cells) {
    std::sort(cells.begin(), cells.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
    Value m;
    m.kind = Value::Struct;
    for (auto& [k, c] : cells) m.keys.push_back(k), m.list.push_back(std::move(c));
    return m;
}

static const std::string kBurn = "game:buff_burn", kShock = "game:buff_shock";

static BaseModel map_base() {
    BaseModel b;
    BaseModel::Entry burn;
    burn.id = kBurn;
    burn.fields["magnitude"] = Value::number(3);
    burn.fields["tick.interval"] = Value::number(0.9);
    burn.fields["duration"] = Value::number(5);
    burn.fields["configs"] = configs({{"0x765574f2", cell("time", Value::number(0.9))}, {"0xfe2ff8bc", cell("sint32", Value::integer(3))},
                                      {"0x33333333", cell("sint32", Value::integer(7))}, {"0x5adb2644", cell("reference", Value::text("game:buff_x"))}});
    burn.covers = {{"configs.0xfe2ff8bc", "magnitude"}, {"configs.0x765574f2", "tick.interval"}};
    BaseModel::Entry shock;
    shock.id = kShock;
    shock.fields["tick.interval"] = Value::number(0.2);
    shock.fields["duration"] = Value::number(3);
    shock.fields["configs"] = configs({{"0xe21b4b72", cell("time", Value::number(0.2))}, {"0x11111111", cell("enum", Value::text("Small"), {"None", "Small", "Big"})},
                                       {"0xc24ecbbb", cell("float", Value::number(0.5))}});
    shock.covers = {{"configs.0xe21b4b72", "tick.interval"}};
    b.registries["buffs"] = {burn, shock};
    return b;
}

static std::string medit(const std::string& id, const std::string& key, const std::string& op, const std::string& more = "") {
    return R"({"registry": "buffs", "select": {"id": ")" + id + R"("}, "field": "configs.)" + key + R"(", "op": )" + op + more + "}";
}
static std::string nedit(const std::string& id, const std::string& field, const std::string& op, const std::string& more = "") {
    return R"({"registry": "buffs", "select": {"id": ")" + id + R"("}, "field": ")" + field + R"(", "op": )" + op + more + "}";
}

int main(int argc, char** argv) {
    const Schema s = schema();
    const BaseModel b = base();
    const std::string dmg = raw_field("damagesetup.dmgmod");

    // ---- raw_key: one spelling per place ----
    {
        std::string k, err;
        CHECK(raw_key("DamageSetup.DmgMod", &k, &err) && k == "damagesetup.dmgmod", "raw_key: member names lower-case");
        CHECK(raw_key("a.B[03].c[0]", &k, &err) && k == "a.b[3].c[0]", "raw_key: indices as plain numbers");
        CHECK(raw_key("_x9.y_[12][4]", &k, &err) && k == "_x9.y_[12][4]", "raw_key: underscores, digits after the first letter, nested indices");
        for (const char* bad : {"", "a..b", ".a", "a.", "a[x]", "a.*", "a[*]", "1abc", "a[]", "a[1", "[0]", "a b", "a.b-c", "a[99999999999]"}) {
            err.clear();
            const bool ok = raw_key(bad, &k, &err);
            CHECK(!ok && !err.empty(), (std::string("raw_key refuses \"") + bad + "\"").c_str());
        }
    }

    // ---- a callback reads a changed raw member by its path, also one with an index in it (no element of a Kiln list) ----
    {
        std::optional<Value> plain, inside;
        ModInput reader;
        reader.id = "z";
        reader.code = [&](Stage st, const View& v, Batch*) {
            if (st != Stage::Final) return;
            plain = v.get({"items", kSword, dmg});
            inside = v.get({"items", kSword, raw_field("modes[0].weight")});
        };
        const Result r = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.dmgMod": 1.5, "modes[0].weight": {"mul": 2}})"))}), reader});
        CHECK(r.refused.empty() && result(r, "items", kSword, raw_field("modes[0].weight")).as_double() == 4, "a raw path through a list composes as any other");
        CHECK(plain && plain->as_double() == 1.5, "Final reads the raw member another mod changed");
        CHECK(inside && inside->as_double() == 4, "and one whose path goes through a list");
    }

    // ---- the IR's checks for raw edits ----
    {
        std::vector<Refusal> r;
        Batch x = batch(s, "a", "alter", R"([
            {"registry": "items", "select": {"id": "game:weapon_*"}, "raw": {"damageSetup.dmgMod": 1.5, "Perks[02]": {"set": "game:perk_x"}}},
            {"registry": "balance", "select": {"id": "game:balance"}, "raw": {"levelCap": 60}},
            {"registry": "items", "select": {"id": "x"}, "field": "power", "op": 1, "raw": {"a": 1}},
            {"registry": "items", "select": {"id": "x"}, "raw": {}},
            {"registry": "items", "select": {"id": "x"}, "raw": [1]},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a..b": 1}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"DamageSetup.DmgMod": 1, "damageSetup.dmgMod": 2}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a": [1, 2]}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a": {"mul": "x"}}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a": {"min": 5, "max": 2}}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a": {"pow": 2}}},
            {"registry": "items", "raw": {"a": 1}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a": {"set": [1]}}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a": null}},
            {"registry": "items", "entry": "remove", "select": {"id": "x"}, "raw": {"a": 1}},
            {"registry": "items", "select": {"id": "x"}, "raw": {"a": {"mul": 2, "raiseOnly": true}}, "exclusive": true}
        ])", &r);
        CHECK(x.edits.size() == 2, "IR raw: two good edits kept");
        if (x.edits.size() == 2) {
            const Edit& e = x.edits[0];
            CHECK(e.raw.size() == 2 && e.field.empty(), "IR raw: both paths of the first edit kept, no Kiln field");
            const RawWrite* dm = nullptr;
            const RawWrite* pk = nullptr;
            for (const RawWrite& w : e.raw) (w.key == "damagesetup.dmgmod" ? dm : pk) = &w;
            CHECK(dm && dm->path == "damageSetup.dmgMod" && dm->op == 1.5, "IR raw: a path keeps its spelling and gets its key; the value is kept for the member's type");
            CHECK(pk && pk->key == "perks[2]" && pk->path == "Perks[02]", "IR raw: an index path");
            CHECK(x.edits[1].exclusive && x.edits[1].raw.size() == 1, "IR raw: exclusive with a relative raw op");
        }
        auto has = [&](uint32_t n, const char* text) {
            for (const Refusal& f : r)
                if (f.n == n && f.reason.find(text) != std::string::npos) return true;
            return false;
        };
        CHECK(r.size() == 14, "IR raw: fourteen edits refused, each on its own");
        CHECK(has(1, "not allowed") && has(1, "balance[game:balance]") && has(1, "\"levelCap\"") && has(1, "use its Kiln fields"),
              "IR raw: a registry whose schema does not allow raw paths refuses them by registry, entry and path");
        CHECK(has(2, "one or the other"), "IR raw: raw together with field/op is refused");
        CHECK(has(3, "at least one"), "IR raw: an empty raw object is refused");
        CHECK(has(4, "\"raw\" is"), "IR raw: raw must be an object of paths");
        CHECK(has(5, "a..b"), "IR raw: a bad path is refused and named");
        CHECK(has(6, "one place"), "IR raw: two spellings of one place in one edit are refused");
        CHECK(has(7, "plain value"), "IR raw: a list value is refused (lists go through Kiln fields)");
        CHECK(has(8, "takes a number"), "IR raw: a relative op takes numbers");
        CHECK(has(9, "min must not be greater than max"), "IR raw: min > max is refused");
        CHECK(has(10, "unknown operation"), "IR raw: an unknown op is refused");
        CHECK(has(11, "select"), "IR raw: a raw edit names its entries");
        CHECK(has(12, "plain value"), "IR raw: set takes a plain value");
        CHECK(has(13, "plain value"), "IR raw: null is not a value");
        CHECK(has(14, "one or the other"), "IR raw: raw on an entry remove is refused");
        std::vector<Refusal> r2;
        batch(s, "a", "add", R"([{"registry": "items", "select": {"id": "x"}, "raw": {"a": 1}}])", &r2);
        CHECK(r2.size() == 1 && r2[0].reason.find("alter or final") != std::string::npos, "IR raw: stage add takes no raw edit");
        std::string many = "{";
        for (int i = 0; i < 33; ++i) many += (i ? ", " : "") + std::string("\"m") + std::to_string(i) + "\": 1";
        many += "}";
        std::vector<Refusal> r3;
        batch(s, "a", "alter", R"([{"registry": "items", "select": {"id": "x"}, "raw": )" + many + "}]", &r3);
        CHECK(r3.size() == 1 && r3[0].reason.find("32") != std::string::npos, "IR raw: at most 32 paths in one edit");
        std::vector<Refusal> r4;
        batch(schema(false), "a", "alter", R"([{"registry": "items", "select": {"id": "x"}, "raw": {"a": 1}}])", &r4);
        CHECK(r4.size() == 1 && r4[0].reason.find("Advanced") != std::string::npos, "IR raw: the refusal names the Advanced tier");
        const std::string huge_id(4096, 'x'), huge_path(4096, 'a');
        std::vector<Refusal> r5;
        batch(s, "a", "alter",
              json::array({{{"registry", "balance"}, {"select", huge_id}, {"raw", {{huge_path, 1}}}},
                           {{"registry", "items"}, {"select", "game:weapon_t1_sword"}, {"raw", {{huge_path, 1}}}}})
                  .dump(),
              &r5);
        CHECK(r5.size() == 2 && r5[0].reason.size() < 512 && r5[0].field.size() <= 260 && r5[0].id.size() <= 260 &&
                  r5[1].reason.size() < 512 && r5[1].field.size() <= 260,
              "IR raw: oversized select and raw path stay bounded in refusal reason and field");
    }

    // ---- composition: a raw path resolved per entry, typed by the member, composed like a field ----
    {
        const Result r = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.dmgMod": 1.5})"))})});
        CHECK(r.refused.empty() && result(r, "items", kSword, dmg).d == 1.5, "a raw set on a member that resolves");
        const auto it = r.fields.find({"items", kSword, dmg});
        CHECK(it != r.fields.end() && it->second.raw == "damageSetup.dmgMod" && it->second.raw_spec && it->second.raw_spec->type == FieldType::Float &&
                  it->second.base.d == 1.0 && it->second.chain.size() == 1 && it->second.chain[0].raw == "damageSetup.dmgMod",
              "the raw chain keeps the path as written, the member's spec, the base and the row");
        const Result st = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw("game:weapon_*", R"({"damageSetup.dmgMod": {"mul": 2}})"))}),
                                             mod("b", {batch(s, "b", "alter", alter_raw(kSword, R"({"DamageSetup.DmgMod": {"mul": 3}})"))})});
        CHECK(result(st, "items", kSword, dmg).d == 6.0 && result(st, "items", kAxe, dmg).d == 2.0 && lines(st, LineKind::Composed) == 1,
              "relative raw edits stack across mods, whatever the spelling of the path");
        const Result glob = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw("*", R"({"damageSetup.dmgMod": 2})"))})});
        CHECK(glob.fields.empty() && glob.refused.size() == 1 && refused_with(glob, "a", "does not resolve") && refused_with(glob, "a", "damageSetup.dmgMod") &&
                  refused_with(glob, "a", kLogs.c_str()),
              "one entry whose member does not resolve refuses the whole edit, naming the entry and the path (never a blind write)");
        BaseModel none = b;
        none.raw = nullptr;
        const Result off = compose(s, none, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.dmgMod": 2})"))})});
        CHECK(off.fields.empty() && off.refused.size() == 1, "without the model's raw lookup no raw path resolves");
        const Result types = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", R"([
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"tier": 1.5}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"tier": 300}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"tier": {"mul": 1000}}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"itemId": 7}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"rarityOverride": "legendary"}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"rarityOverride": {"mul": 2}}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"tier": 3, "nope.nothing": 1}}
        ])")})});
        CHECK(refused_with(types, "a", "whole number"), "a raw value is checked against the member's type");
        CHECK(refused_with(types, "a", "outside"), "a raw value is checked against the member's range (a u8)");
        CHECK(refused_with(types, "a", "read-only"), "a read-only member (an identity) is refused");
        CHECK(refused_with(types, "a", "works on numbers"), "a relative op on an enum member is refused");
        CHECK(result(types, "items", kSword, raw_field("rarityoverride")).t == "Legendary", "an enum member takes a name in any case, kept in the game's spelling");
        CHECK(result(types, "items", kSword, raw_field("tier")).kind == Value::None, "an edit with one path that does not resolve writes none of its paths");
        CHECK(types.refused.size() == 6, "six of the seven raw edits refused");
        const Result open_enum = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", R"([
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"openEnum": "Hard"}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"openEnum": ""}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"openEnum": 2}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"openEnum": {"mul": 2}}},
            {"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "raw": {"closedEnum": "Hard"}}
        ])")})});
        CHECK(result(open_enum, "items", kSword, raw_field("openenum")).t == "Hard" && open_enum.refused.size() == 4,
              "an unreflected raw enum accepts another non-empty name (checked on write) while refusing empty, numeric, relative, or non-open empty-enum ops");
    }

    // ---- a raw path that is a Kiln field's member: one place, one chain ----
    {
        const Result r = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kLogs, R"({"maxStackSize": 100})"))}),
                                            mod("b", {batch(s, "b", "alter", R"([{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": {"mul": 2}}])")})});
        CHECK(result(r, "items", kLogs, "maxStack").i == 200 && r.fields.count({"items", kLogs, raw_field("maxstacksize")}) == 0,
              "a raw edit of a covered member joins the Kiln field's chain");
        const auto& chain = r.fields.at({"items", kLogs, "maxStack"}).chain;
        CHECK(chain.size() == 2 && chain[0].raw == "maxStackSize" && chain[1].raw.empty() && lines(r, LineKind::ComposedOn) == 1,
              "the chain shows the raw row, and the field edit composes on it (reported)");
        const Result rev = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", R"([{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 50}])")}),
                                              mod("b", {batch(s, "b", "alter", alter_raw(kLogs, R"({"maxStackSize": 70})"))})});
        CHECK(result(rev, "items", kLogs, "maxStack").i == 70 && lines(rev, LineKind::Overridden) == 1, "a raw edit after a field edit on one place overrides it, reported");
        const Result range = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kLogs, R"({"maxStackSize": 0})"))})});
        CHECK(range.refused.size() == 1 && refused_with(range, "a", "outside"), "a covered raw edit is checked against the Kiln field's range");
    }

    // ---- a raw path behind a field Kiln converts (one place, two scales; work-bb's D1 ruling): a value wins over the other
    // scale's writers, reported; a relative change (no conversion known here) is refused ----
    {
        const std::string pw_edit = R"([{"registry": "items", "select": {"id": "game:weapon_t1_sword"}, "field": "power", "op": 50}])";
        const FieldRef pw{"items", kSword, "power"}, dp{"items", kSword, raw_field("damagesetup.power")};
        const Result r = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", pw_edit)}),
                                            mod("b", {batch(s, "b", "alter", alter_raw(kSword, R"({"damageSetup.power": 2})"))})});
        const Line* ov = line(r, LineKind::Overridden);
        CHECK(r.refused.empty() && result(r, "items", kSword, raw_field("damagesetup.power")).d == 2 && !r.fields.count(pw) && ov && ov->winner == "b" && ov->loser == "a",
              "a raw value over a field edit of the converted place wins; the field's chain goes; reported");
        const Result rel = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", pw_edit)}),
                                              mod("b", {batch(s, "b", "alter", alter_raw(kSword, R"({"damageSetup.power": {"mul": 2}})"))})});
        CHECK(result(rel, "items", kSword, "power").d == 50 && rel.refused.size() == 1 && refused_with(rel, "b", "no conversion") && lines(rel, LineKind::Exclusive) == 1,
              "a relative raw change over the converted field is refused and reported");
        const Result rev = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.power": 2})"))}),
                                              mod("b", {batch(s, "b", "alter", pw_edit)})});
        CHECK(result(rev, "items", kSword, "power").d == 50 && !rev.fields.count(dp) && rev.refused.empty(), "...and the other way round: the later field value wins");
        const Result own = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", pw_edit), batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.power": 2})"))})});
        CHECK(own.refused.empty() && result(own, "items", kSword, raw_field("damagesetup.power")).d == 2 && !own.fields.count(pw), "one mod's later value wins over its own");
        OldWrite pack;
        pack.kind = WriterKind::OldPack, pack.mod = "old", pack.who = "old: content/a.json", pack.field = pw;
        pack.op.set = true, pack.op.value = Value::number(40);
        const Result old = compose(s, b, {pack}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.power": 2})"))})});
        CHECK(old.refused.empty() && result(old, "items", kSword, raw_field("damagesetup.power")).d == 2 && !old.fields.count(pw) && line(old, LineKind::Overridden),
              "a raw value over an old path's write of the converted field wins, reported (D1)");
        const Result oldrel = compose(s, b, {pack}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.power": {"add": 1}})"))})});
        CHECK(oldrel.refused.size() == 1 && result(oldrel, "items", kSword, "power").d == 40, "a relative raw change over an old write of the converted field is refused; the old write stays");
        const Result alone = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.power": 2})"))})});
        CHECK(alone.refused.empty() && result(alone, "items", kSword, raw_field("damagesetup.power")).d == 2,
              "with no writer of the field there, the raw edit applies (the Advanced tier works while the names hold)");
    }

    // ---- the edit rules hold for raw paths: exclusive, yield, final, old paths below ----
    {
        const Result ex = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.dmgMod": 2})", R"(, "exclusive": true)"))}),
                                             mod("b", {batch(s, "b", "alter", alter_raw(kSword, R"({"damageSetup.dmgMod": 3})"))})});
        CHECK(result(ex, "items", kSword, dmg).d == 2 && ex.refused.size() == 1 && refused_with(ex, "b", "exclusive"), "exclusive on a raw path");
        const Line* l = line(ex, LineKind::Exclusive);
        CHECK(l && l->winner == "a" && l->loser == "b" && l->certainty == Certainty::Certain, "an exclusive refusal is a conflict line too (winner, loser, certain)");
        const Result y = compose(s, b, {}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.dmgMod": 2})"))}),
                                            mod("b", {batch(s, "b", "alter", alter_raw("game:weapon_*", R"({"damageSetup.dmgMod": 5})", R"(, "yield": true)"))})});
        CHECK(result(y, "items", kSword, dmg).d == 2 && result(y, "items", kAxe, dmg).d == 5 && lines(y, LineKind::Yielded) == 1, "yield on a raw path");
        const Result fin = compose(s, b, {}, {mod("a", {batch(s, "a", "final", alter_raw(kSword, R"({"damageSetup.dmgMod": {"add": 1}})"))}),
                                              mod("b", {batch(s, "b", "final", alter_raw(kSword, R"({"damageSetup.dmgMod": {"mul": 4}})"))})});
        CHECK(result(fin, "items", kSword, dmg).d == 8 && fin.refused.empty(), "raw edits in final: composed after every final, in load order");
        OldWrite old;
        old.kind = WriterKind::OldPack, old.mod = "old", old.who = "old: content/a.json", old.field = {"items", kSword, dmg};
        old.op.set = true, old.op.value = Value::number(3);
        const Result on = compose(s, b, {old}, {mod("a", {batch(s, "a", "alter", alter_raw(kSword, R"({"damageSetup.dmgMod": {"mul": 2}})"))})});
        CHECK(result(on, "items", kSword, dmg).d == 6 && on.refused.empty() && lines(on, LineKind::ComposedOn) == 1,
              "an old path's write of a raw member lies below; a relative raw edit composes on it");
        const Result add = compose(s, b, {}, {mod("a", {batch(s, "a", "add", R"([{"registry": "items", "entry": "add", "id": "a:blade", "like": "game:weapon_t1_sword"}])"),
                                                        batch(s, "a", "alter", alter_raw("a:blade", R"({"damageSetup.dmgMod": 4})"))})});
        CHECK(add.refused.empty() && result(add, "items", "a:blade", dmg).d == 4, "an added entry resolves raw members through its like entry");
        const Result bare = compose(s, b, {}, {mod("a", {batch(s, "a", "add", R"([{"registry": "items", "entry": "add", "id": "a:thing"}])"),
                                                         batch(s, "a", "alter", alter_raw("a:thing", R"({"damageSetup.dmgMod": 4})"))})});
        CHECK(bare.refused.size() == 1 && refused_with(bare, "a", "like"), "an added entry without like has no game member to write");
    }

    // ---- certainty: a conflict with an archive-writer package is named, not certain ----
    {
        OldWrite sf;
        sf.kind = WriterKind::ArchiveWriter, sf.who = "shroudforge:betterstacks", sf.field = {"items", kLogs, "maxStack"};
        sf.op.set = true, sf.op.value = Value::integer(20);
        const Result r = compose(s, b, {sf}, {mod("a", {batch(s, "a", "alter", R"([{"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": "maxStack", "op": 30}])")})});
        const Line* l = line(r, LineKind::Overridden);
        CHECK(l && l->certainty == Certainty::Named && l->loser == "shroudforge:betterstacks", "an override of an archive-writer value is named");
        CHECK(std::string(certainty_name(Certainty::Certain)) == "certain" && std::string(certainty_name(Certainty::Named)) == "named" &&
                  std::string(certainty_name(Certainty::BestEffort)) == "bestEffort",
              "certainty names (registry.json)");
    }

    // ---- dev.32 R2d: a raw map (buffs.configs): one key per edit, typed per entry by the config's own kind ----
    {
        const Schema ms = map_schema();
        const BaseModel mb = map_base();
        // the IR: a key is 0x and 8 hex digits, kept lower case; never the whole map, never a list op, never a config's name
        std::vector<Refusal> rf;
        Batch x = batch(ms, "a", "alter", "[" + medit(kBurn, "0x765574F2", "0.5") + "]", &rf);
        CHECK(rf.empty() && x.edits.size() == 1 && x.edits[0].map_key && x.edits[0].field == "configs.0x765574f2" && x.edits[0].map_op == json(0.5),
              "a raw map key edit: one key, written lower case, its op kept as written");
        batch(ms, "a", "alter", "[" + nedit(kBurn, "configs", "{}") + "," + medit(kBurn, "0x7655", "1") + "," + nedit(kBurn, "configs.InitialWaitTime", "1") + "," +
                                    R"({"registry": "buffs", "select": {"id": "game:buff_burn"}, "field": "configs.0x765574f2", "list": {"clear": true}})" + "," +
                                    medit(kBurn, "0x765574f2", R"({"mul": 2, "times": 3})") + "]", &rf);
        CHECK(rf.size() == 5 && rf[0].reason.find("one key") != std::string::npos && rf[1].reason.find("0x and 8 hex digits") != std::string::npos &&
                  rf[2].reason.find("config id") != std::string::npos,
              "refused: the whole map, a short key, a config's name for a key, a list op, an unknown op");
        // review of lane modattr-equip: items.configs names a mod attribute's bonus by the attribute's key, resolved at load to the id
        // Attributes.Define gives it (test vectors: the ids Kiln.Combat logged for the lab mod modattr-equip-edits' focus and echo)
        {
            std::string key;
            uint32_t id = 0;
            CHECK(mod_attribute_id("modattr-equip-edits:focus", 0) == 0x756ae0dbu && mod_attribute_id("modattr-equip-edits:echo", 0) == 0xb7542956u,
                  "a mod attribute's id is Kiln.Combat's (the lab's logged ids)");
            CHECK(mod_attribute_id("modattr-equip-edits:focus", 1) == 0x3f6fba92u && mod_attribute_id("modattr-equip-edits:focus", 2) == 0x50875234u &&
                      mod_attribute_id("modattr-equip-edits:focus", 3) == 0x9c88f84bu,
                  "its slots' ids (base, multiplier, adder)");
            CHECK(mod_attribute_key("modattr-equip-edits:focus:base", &key, &id) && id == 0x3f6fba92u && key == "modattr-equip-edits:focus:base" &&
                      mod_attribute_key("Modattr-Equip-Edits:Echo", &key, &id) && id == 0xb7542956u && key == "modattr-equip-edits:echo" &&
                      mod_attribute_key("modattr-equip-edits:focus:adder", &key, &id) && id == 0x756ae0dbu && key == "modattr-equip-edits:focus" &&
                      mod_attribute_key("modattr-equip-edits:focus:multiplier", &key, &id) && id == 0x50875234u,
                  "a key in any case; :adder is the value's own id (as Stat.Of and EquipBonus.Of name it)");
            for (const char* bad : {"echo", "mod:", ":echo", "mod:1echo", "mod:echo:value", "a:b:c:d", "mod echo:x", "mod:ec ho", "m/x:echo"})
                CHECK(!mod_attribute_key(bad, nullptr, nullptr), std::string("not a mod attribute key: ") + bad);
            CHECK(named_mod_attribute(0x3f6fba92u, &key) && key == "modattr-equip-edits:focus:base" && !named_mod_attribute(0x12345678u, nullptr),
                  "the ids a key named are noted (the composition and the binder ask)");
            Schema is = ms;
            RegistrySpec items;
            items.name = "items", items.version = "0.1.10", items.add = items.remove = false;
            FieldSpec ic = spec("configs", FieldType::Map);
            ic.keys = "configId", ic.raw_tier = true, ic.adds_keys = true, ic.ops = FieldOps::Number;
            items.fields[ic.name] = ic;
            is.registries["items"] = items;
            auto iedit = [](const std::string& field, const std::string& op) {
                return R"({"registry": "items", "select": {"id": "game:material_t1_wood_logs"}, "field": ")" + field + R"(", "op": )" + op + "}";
            };
            std::vector<Refusal> ir;
            const Batch named = batch(is, "a", "alter", "[" + iedit("configs.modattr-equip-edits:echo", "0.1") + "," +
                                                            iedit("configs.my.mod:echo.v2:base", R"({"add": 1})") + "," +
                                                            iedit("configs.0xB7542956", "0.2") + "]", &ir);
            CHECK(ir.empty() && named.edits.size() == 3 && named.edits[0].map_key && named.edits[0].field == "configs.0xb7542956" &&
                      named.edits[1].field == "configs.0x" + [] {
                          char h[16];
                          std::snprintf(h, sizeof h, "%08x", mod_attribute_id("my.mod:echo.v2", 1));
                          return std::string(h);
                      }() && named.edits[2].field == "configs.0xb7542956",
                  "items.configs.<mod>:<name>[:slot] is the key of the attribute's id (a mod and a name with dots too); the hex form still works");
            batch(is, "a", "alter", "[" + iedit("configs.mymod:echo:value", "1") + "," + iedit("configs.mymod:Echo:x:y", "1") + "," + iedit("configs.mymod:", "1") + "]", &ir);
            CHECK(ir.size() == 3 && ir[0].reason.find("mod attribute's key is <mod>:<name>") != std::string::npos,
                  "a malformed mod attribute key is refused in words");
            std::vector<Refusal> br;
            batch(ms, "a", "alter", "[" + medit(kBurn, "mymod:echo", "1") + "]", &br);
            CHECK(br.size() == 1 && br[0].reason.find("config id") != std::string::npos && br[0].reason.find("mod attribute") == std::string::npos,
                  "another registry's configs map takes config ids only");
        }
        const json doc = batch_json(x);
        Batch back;
        std::string err;
        CHECK(parse_batch(doc.dump(), ms, &back, &rf, &err) && back.edits.size() == 1 && back.edits[0].map_key && back.edits[0].field == "configs.0x765574f2" &&
                  batch_json(back) == doc,
              "batch_json keeps a raw map key edit (the plan a rollback starts on)");
        CHECK(generic_path("configs.0x765574f2") == "configs" && ms.registry("buffs")->field("configs.0x765574f2") &&
                  ms.registry("buffs")->field("configs.0x765574f2")->type == FieldType::Map && !ms.registry("buffs")->field("configs.0xnope"),
              "field() and generic_path read a key place as its map");
        // review: a key place belongs to a raw map only; after a named field it is no field at all (never that named field, never a
        // chain of its own that registry.json would call a raw map key)
        CHECK(!ms.registry("buffs")->field("magnitude.0xfe2ff8bc") && !ms.registry("buffs")->field("tick.interval.0x765574f2") &&
                  !ms.registry("buffs")->field("duration.0x12345678"),
              "field() reads no named field through a key place");
        std::vector<Refusal> nk;
        const Batch named_key = batch(ms, "a", "alter", "[" + nedit(kBurn, "magnitude.0xfe2ff8bc", "5") + "," + nedit(kBurn, "tick.interval.0x765574f2", "0.5") + "," +
                                                      nedit(kBurn, "duration.0x12345678", R"({"mul": 2})") + "]", &nk);
        CHECK(named_key.edits.empty() && nk.size() == 3 && nk[0].reason.find("no field") != std::string::npos &&
                  nk[1].reason.find("no field") != std::string::npos && nk[2].reason.find("no field") != std::string::npos,
              "an edit of \"<named field>.0x<8 hex>\" is refused: the field does not exist (it is not that named field)");

        // its own chain, typed by the key's kind on that entry
        Result r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kShock, "0xc24ecbbb", R"({"mul": 3})") + "," + medit(kBurn, "0x33333333", "8") + "," +
                                                                         medit(kShock, "0x11111111", R"("Big")") + "]")})});
        auto chain = [&](const Result& rr, const std::string& id, const std::string& field) -> const FieldOutcome* {
            const auto it = rr.fields.find({"buffs", id, field});
            return it == rr.fields.end() ? nullptr : &it->second;
        };
        const FieldOutcome* f1 = chain(r, kShock, "configs.0xc24ecbbb");
        const FieldOutcome* f2 = chain(r, kBurn, "configs.0x33333333");
        const FieldOutcome* f3 = chain(r, kShock, "configs.0x11111111");
        CHECK(r.refused.empty() && f1 && f1->result.as_double() == 1.5 && f1->base.as_double() == 0.5 && f1->raw_spec && f1->raw_spec->type == FieldType::Float,
              "a float config x3: its own chain, its base the record's value, its spec the key's kind");
        CHECK(f2 && f2->result.as_double() == 8 && f3 && f3->result.t == "Big" && f3->raw_spec && f3->raw_spec->type == FieldType::Enum &&
                  !chain(r, kBurn, "configs") && !chain(r, kShock, "configs"),
              "a sint32 and an enum config set; no chain of the whole map");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kShock, "0x11111111", R"({"mul": 2})") + "]")})});
        CHECK(r.refused.size() == 1 && r.refused[0].reason.find("plain value") != std::string::npos, "an enum config takes a value only");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kShock, "0x11111111", R"("Huge")") + "]")})});
        CHECK(r.refused.size() == 1 && r.refused[0].id == kShock, "an enum config takes one of its own values (the game's names)");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kBurn, "0x5adb2644", R"("game:buff_y")") + "]")})});
        CHECK(r.refused.size() == 1 && r.refused[0].reason.find("read, not written") != std::string::npos && r.fields.empty(), "a reference config is read, never written");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit("game:buff_*", "0x765574f2", "0.5") + "]")})});
        CHECK(r.refused.size() == 1 && r.refused[0].id == kShock && r.refused[0].reason.find("carries no config 0x765574f2") != std::string::npos && r.fields.empty(),
              "a selection with an entry that does not carry the key: refused whole at the stage (all or nothing), naming that entry");
        Batch pe = batch(ms, "a", "alter", "[" + medit("game:buff_*", "0x765574f2", "0.5") + "]");
        pe.edits[0].per_entry = true;
        r = compose(ms, mb, {}, {mod("a", {pe})});
        CHECK(r.refused.size() == 1 && r.refused[0].id == kShock && chain(r, kBurn, "tick.interval") && chain(r, kBurn, "tick.interval")->result.as_double() == 0.5,
              "at an entry point the entry without the key alone is refused, the others take it");

        // one value with a named field: a key that is the entry's magnitude or tick interval joins that field's chain, both orders
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + nedit(kBurn, "magnitude", "5") + "]")}),
                                 mod("b", {batch(ms, "b", "alter", "[" + medit(kBurn, "0xfe2ff8bc", "6") + "]")})});
        const FieldOutcome* m1 = chain(r, kBurn, "magnitude");
        CHECK(m1 && m1->chain.size() == 2 && m1->chain[0].mod == "a" && m1->chain[0].raw_map.empty() && m1->chain[1].mod == "b" &&
                  m1->chain[1].raw_map == "configs.0xfe2ff8bc" && m1->result.as_double() == 6 && m1->winner == "b" && !chain(r, kBurn, "configs.0xfe2ff8bc"),
              "named, then raw: one chain (the named field's), the raw row says its key, the later one wins");
        CHECK(r.lines.size() == 1 && r.lines[0].kind == LineKind::Overridden && r.lines[0].winner == "b" && r.lines[0].loser == "a" &&
                  r.lines[0].text.find("configs.0xfe2ff8bc") != std::string::npos,
              "...and one conflict line between the two mods, naming the key");
        r = compose(ms, mb, {}, {mod("b", {batch(ms, "b", "alter", "[" + medit(kBurn, "0xfe2ff8bc", "6") + "]")}),
                                 mod("a", {batch(ms, "a", "alter", "[" + nedit(kBurn, "magnitude", "5") + "]")})});
        const FieldOutcome* m2 = chain(r, kBurn, "magnitude");
        CHECK(m2 && m2->chain.size() == 2 && m2->chain[0].raw_map == "configs.0xfe2ff8bc" && m2->result.as_double() == 5 && m2->winner == "a" &&
                  r.lines.size() == 1 && r.lines[0].winner == "a" && r.lines[0].loser == "b",
              "raw, then named: the same one chain, the named edit wins as the later one");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kBurn, "0xfe2ff8bc", R"({"mul": 2})") + "]")}),
                                 mod("b", {batch(ms, "b", "alter", "[" + nedit(kBurn, "magnitude", R"({"add": 1})") + "]")})});
        CHECK(chain(r, kBurn, "magnitude") && chain(r, kBurn, "magnitude")->result.as_double() == 7 && r.lines.size() == 1 && r.lines[0].kind == LineKind::Composed,
              "relative ops on the two names stack as on one field: 3 x2 +1 = 7");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + nedit(kBurn, "magnitude", "5", R"(, "exclusive": true)") + "]")}),
                                 mod("b", {batch(ms, "b", "alter", "[" + medit(kBurn, "0xfe2ff8bc", "6") + "]")})});
        CHECK(r.refused.size() == 1 && r.refused[0].mod == "b" && chain(r, kBurn, "magnitude")->result.as_double() == 5,
              "an exclusive named edit refuses the raw key's edit of the same place");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kShock, "0xe21b4b72", "0.5") + "]")})});
        CHECK(chain(r, kShock, "tick.interval") && chain(r, kShock, "tick.interval")->result.as_double() == 0.5 && !chain(r, kShock, "configs.0xe21b4b72"),
              "a key that is the entry's tick interval joins tick.interval");

        // a callback's view of the map: the composed keys over the record, a named field's place with that field's value
        Value seen;
        ModInput reader;
        reader.id = "c";
        reader.code = [&](Stage st, const View& v, Batch*) {
            if (st == Stage::Final)
                if (auto got = v.get({"buffs", kBurn, "configs"})) seen = *got;
        };
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + nedit(kBurn, "magnitude", "5") + "," + medit(kBurn, "0x33333333", "9") + "]")}), reader});
        std::string kind;
        Value v1, v2, v3;
        CHECK(map_cell(seen, "0xfe2ff8bc", &kind, &v1) && v1.as_double() == 5 && kind == "sint32" && map_cell(seen, "0x33333333", nullptr, &v2) && v2.as_double() == 9 &&
                  map_cell(seen, "0x765574f2", nullptr, &v3) && v3.as_double() == 0.9,
              "a read of the map shows the named field's value at its key, a key's own edit, and untouched keys as the record holds them");
        const Value* c1 = seen.leaf("0xfe2ff8bc");
        const Value* c2 = seen.leaf("0x33333333");
        const Value* c3 = seen.leaf("0x765574f2");
        CHECK(c1 && c1->leaf("field") && c1->leaf("field")->t == "magnitude" && c3 && c3->leaf("field") && c3->leaf("field")->t == "tick.interval" &&
                  c2 && !c2->leaf("field") && c1->keys.front() == "field",
              "review: a key that is a named field's place says which (\"field\"), a key of its own says none (its leaves kept sorted)");
    }

    // ---- attr-gear R2: a raw map that adds keys (items.configs): a key the entry lacks takes an absolute value, typed by its kind on
    // the registry's entries that carry it (else a number); a relative op has no number there; a named field's place is that field ----
    {
        Schema ms = map_schema();
        ms.registries["buffs"].fields["configs"].adds_keys = true;
        BaseModel mb = map_base();
        mb.registries["buffs"][0].covers["configs.0x44444444"] = "duration";  // the model covers an absent key a named row names
        auto chain = [](const Result& rr, const std::string& id, const std::string& field) -> const FieldOutcome* {
            const auto it = rr.fields.find({"buffs", id, field});
            return it == rr.fields.end() ? nullptr : &it->second;
        };
        Result r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kBurn, "0xc24ecbbb", "0.25") + "," + medit(kBurn, "0x11111111", R"("Big")") + "," +
                                                                         medit(kBurn, "0x99999999", "2") + "," + medit(kBurn, "0x44444444", "9") + "]")})});
        const FieldOutcome* f1 = chain(r, kBurn, "configs.0xc24ecbbb");
        const FieldOutcome* f2 = chain(r, kBurn, "configs.0x11111111");
        const FieldOutcome* f3 = chain(r, kBurn, "configs.0x99999999");
        const FieldOutcome* d = chain(r, kBurn, "duration");
        CHECK(r.refused.empty() && f1 && f1->result.as_double() == 0.25 && f1->base.kind == Value::None && f1->raw_spec && f1->raw_spec->type == FieldType::Float,
              "an absent key takes a value: its own chain over no value, typed by the kind another entry carries it with (float)");
        CHECK(f2 && f2->result.t == "Big" && f2->raw_spec && f2->raw_spec->type == FieldType::Enum, "an absent enum key takes one of the names another entry gives");
        CHECK(f3 && f3->result.as_double() == 2 && f3->raw_spec && f3->raw_spec->type == FieldType::Float, "a key no entry carries is a number");
        CHECK(d && d->result.as_double() == 9 && !d->chain.empty() && d->chain.back().raw_map == "configs.0x44444444" && !chain(r, kBurn, "configs.0x44444444"),
              "an absent key a named field covers is that field (one chain)");
        r = compose(ms, mb, {}, {mod("a", {batch(ms, "a", "alter", "[" + medit(kBurn, "0xc24ecbbb", R"({"mul": 2})") + "]")})});
        CHECK(r.refused.size() == 1 && r.refused[0].reason.find("has no number to change here") != std::string::npos && !chain(r, kBurn, "configs.0xc24ecbbb"),
              "a relative op on an absent key: no number to change, refused");
        r = compose(map_schema(), mb, {}, {mod("a", {batch(map_schema(), "a", "alter", "[" + medit(kBurn, "0xc24ecbbb", "0.25") + "]")})});
        CHECK(r.refused.size() == 1 && r.refused[0].reason.find("adds none") != std::string::npos, "a map that adds no keys still refuses one the entry lacks");
    }

    // ---- attr-gear: a field one value with another (BaseModel::same_as, regmap sameAs) composes in that field's chain ----
    {
        BaseModel ab = map_base();
        ab.same_as["buffs"]["tick.interval"] = "duration";
        const Schema ms = map_schema();
        Result r = compose(ms, ab, {}, {mod("a", {batch(ms, "a", "alter", "[" + nedit(kBurn, "duration", "4") + "]")}),
                                       mod("b", {batch(ms, "b", "alter", "[" + nedit(kBurn, "tick.interval", "6") + "]")})});
        const auto it = r.fields.find({"buffs", kBurn, "duration"});
        CHECK(it != r.fields.end() && it->second.result.as_double() == 6 && it->second.chain.size() >= 2 && it->second.chain.back().raw_map == "tick.interval" &&
                  !r.fields.count({"buffs", kBurn, "tick.interval"}),
              "the later edit, named by the other field, wins in one chain that names it");
        CHECK(std::any_of(r.lines.begin(), r.lines.end(), [](const Line& l) { return l.text.find("(as tick.interval)") != std::string::npos; }) ||
                  std::any_of(r.lines.begin(), r.lines.end(), [](const Line& l) { return l.raw_map == "tick.interval"; }),
              "Conflicts names the field the edit used");
    }

    // ---- the published IR example reads with the native reader, every edit taken ----
    if (argc > 1) {
        std::ifstream in(argv[1]);
        std::stringstream text;
        text << in.rdbuf();
        Schema ex = schema();
        RegistrySpec recipes;
        recipes.name = "recipes", recipes.version = "1.0.0";
        FieldSpec dur = spec("duration", FieldType::Float);
        dur.min = 0, dur.max = 3600;
        recipes.fields[dur.name] = dur;
        ex.registries["recipes"] = recipes;
        Batch x;
        std::vector<Refusal> r;
        std::string err;
        const bool ok = parse_batch(text.str(), ex, &x, &r, &err);
        CHECK(ok && r.empty() && x.edits.size() >= 6, (std::string("schema/examples/registry-ir.json reads with every edit taken: ") + err +
                                                       (r.empty() ? "" : " / " + r[0].reason)).c_str());
    } else {
        CHECK(false, "argv[1]: the path of schema/examples/registry-ir.json");
    }

    std::printf("registry-raw-test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
