// SPDX-License-Identifier: MIT
// kiln.content, host test (dev.32 round 3, lane G6): mod-made entries through the registry (registry_entries.h). Entry add
// lowers into each registry's own definition back-end (kiln.gamedata clones for creatures, impacts, buffs, perks and abilities,
// kiln.skills nodes, an item's own random loot, a workshop of the mod's own), and older front-ends' definitions are adopted as
// registry entries at the stage's hand-over. registry_entries_g6_test.sh builds and runs it over registry_live_test.cpp's fakes.
#define main registry_live_baseline_main
#include "registry_live_test.cpp"
#undef main
#include "../registry_entries.h"
#include "../registry/entry_compat.h"
#include <optional>

using namespace kc;
namespace {
int g6_failures = 0, g6_checks = 0;
void g6(bool yes, const std::string& text) {
    ++g6_checks;
    if (!yes) { ++g6_failures; std::printf("FAIL %s\n", text.c_str()); }
}
using registry::json;
using registry::FieldSpec;
using registry::FieldType;
using registry::FieldOps;
using registry::Applies;

FieldSpec field(const char* name, FieldType type, Applies applies = Applies::Now, const char* ref = "") {
    FieldSpec f;
    f.name = name, f.type = type, f.applies = applies, f.ref = ref;
    f.ops = type == FieldType::List ? FieldOps::List : type == FieldType::Id || type == FieldType::Enum ? FieldOps::Set : FieldOps::Number;
    if (type == FieldType::Int) f.min = 0, f.max = 65535;
    return f;
}
std::shared_ptr<const registry::Schema> g6_schema() {
    registry::Schema s;
    auto reg = [&](const char* name) -> registry::RegistrySpec& { auto& r = s.registries[name]; r.name = name; r.add = true; return r; };
    reg("creatures").fields["level"] = field("level", FieldType::Int);
    s.registries["creatures"].fields["scale"] = field("scale", FieldType::Float);
    s.registries["creatures"].fields["size"] = field("size", FieldType::Int, Applies::Restart);
    reg("impacts").fields["lifetime"] = field("lifetime", FieldType::Float);
    reg("buffs").fields["magnitude"] = field("magnitude", FieldType::Float);
    reg("perks").fields["value"] = field("value", FieldType::Float);
    reg("abilities").fields["length"] = field("length", FieldType::Float);
    auto& skills = reg("skills");
    skills.fields["cost"] = field("cost", FieldType::Int);
    FieldSpec kind = field("kind", FieldType::Enum);
    kind.enum_values = {"root", "attribute", "active", "passive"};
    kind.read_only = true;
    skills.fields["kind"] = kind;
    FieldSpec links = field("links", FieldType::List, Applies::Restart, "skills");
    links.element = FieldType::Id;
    links.read_only = true;  // a game node's links: an added node is given its own (given_at_add)
    links.ops = FieldOps::None;
    skills.fields["links"] = links;
    reg("items").fields["maxStack"] = field("maxStack", FieldType::Int);
    s.registries["items"].fields["maxStack"].min = 1;
    auto& loot = reg("loot");
    loot.fields["stack.min"] = field("stack.min", FieldType::Int);
    loot.fields["stack.max"] = field("stack.max", FieldType::Int);
    FieldSpec sitem = field("item", FieldType::Id, Applies::Restart, "items");
    sitem.read_only = true, sitem.ops = FieldOps::None;
    reg("stations").fields["item"] = sitem;
    auto& recipes = reg("recipes");
    FieldSpec stack = field("inputs", FieldType::List);
    stack.element = FieldType::Struct;
    FieldSpec item = field("item", FieldType::Id, Applies::Now, "items");
    FieldSpec count = field("count", FieldType::Int);
    count.min = 1;
    stack.element_fields = {item, count};
    recipes.fields["inputs"] = stack;
    FieldSpec out = stack;
    out.name = "outputs";
    recipes.fields["outputs"] = out;
    FieldSpec ic = item; ic.name = "inputs[].item"; recipes.fields[ic.name] = ic;
    FieldSpec cc = count; cc.name = "inputs[].count"; recipes.fields[cc.name] = cc;
    FieldSpec oc = item; oc.name = "outputs[].item"; recipes.fields[oc.name] = oc;
    FieldSpec occ = count; occ.name = "outputs[].count"; recipes.fields[occ.name] = occ;
    FieldSpec rstation = field("station", FieldType::Id, Applies::Restart, "stations");
    rstation.read_only = true, rstation.ops = FieldOps::None;
    recipes.fields["station"] = rstation;
    reg("arsenals").add = false;
    auto& storage = reg("storage");
    storage.add = false;
    storage.fields["craftingStock"] = field("craftingStock", FieldType::Bool);
    storage.fields["craftingStock"].ops = FieldOps::Set;
    storage.fields["areaDeposit"] = field("areaDeposit", FieldType::Bool);
    storage.fields["areaDeposit"].ops = FieldOps::Set;
    FieldSpec water = field("water", FieldType::Bool, Applies::Restart);
    water.read_only = true, water.ops = FieldOps::None;
    storage.fields["water"] = water;
    return std::make_shared<const registry::Schema>(std::move(s));
}
constexpr const char* G6_WOLF = "aaaaaaaa-0000-4000-8000-000000000001";
constexpr const char* G6_BOLT = "aaaaaaaa-0000-4000-8000-000000000002";
constexpr const char* G6_PERK = "aaaaaaaa-0000-4000-8000-000000000003";
constexpr const char* G6_SEQ = "aaaaaaaa-0000-4000-8000-000000000004";
constexpr const char* G6_WOOD = "aaaaaaaa-0000-4000-8000-000000000005";
constexpr const char* G6_PLANK = "aaaaaaaa-0000-4000-8000-000000000006";
constexpr const char* G6_BENCH = "aaaaaaaa-0000-4000-8000-000000000007";
constexpr const char* G6_CHEST = "aaaaaaaa-0000-4000-8000-000000000008";
constexpr const char* G6_MAGIC = "aaaaaaaa-0000-4000-8000-000000000009";
std::string fake_guid(const std::string& registry, const std::string& id) {
    // a stable, distinct GUID per (registry, id), as model::added_guid's UUIDv5 is
    const uint32_t h = fnv1a(registry + ":" + id);
    char b[40];
    std::snprintf(b, sizeof b, "%08x-1111-5111-8111-%012x", h, static_cast<unsigned>(h ^ 0x5a5a5a5au));
    return b;
}
registry::BaseModel g6_base() {
    registry::BaseModel b;
    auto add = [&](const char* reg, const char* id, std::map<std::string, registry::Value> fields, std::set<std::string> traits = {}) {
        registry::BaseModel::Entry e;
        e.id = id, e.fields = std::move(fields), e.traits = std::move(traits);
        b.registries[reg].push_back(std::move(e));
    };
    add("creatures", "game:wolf", {{"level", registry::Value::integer(5)}, {"scale", registry::Value::number(1)}, {"size", registry::Value::integer(2)}}, {"wildlife"});
    add("impacts", "game:bolt", {{"lifetime", registry::Value::number(2)}});
    add("buffs", "game:buff_5f5d2f5c", {{"magnitude", registry::Value::number(-0.3)}});
    add("perks", "game:perk_poison", {{"value", registry::Value::number(0.1)}});
    add("abilities", "game:attack_throwstone", {{"length", registry::Value::number(1.5)}});
    add("skills", "game:skill_4475e8dd", {{"cost", registry::Value::integer(2)}, {"kind", registry::Value::text("passive")},
                                         {"links", registry::Value::of_list({registry::Value::text("game:skill_00000001")})}});
    add("skills", "game:skill_00000001", {{"cost", registry::Value::integer(0)}, {"kind", registry::Value::text("root")}});
    add("items", "game:wood", {{"maxStack", registry::Value::integer(10)}});
    add("items", "game:bench_item", {{"maxStack", registry::Value::integer(0)}});  // a game value outside Kiln's range (items.maxStack 1..)
    add("loot", "game:wood", {{"stack.min", registry::Value::integer(1)}, {"stack.max", registry::Value::integer(3)}});
    add("stations", "game:craftingstation_workbench", {{"item", registry::Value::text("game:bench_item")}});
    add("recipes", "game:plank_recipe", {{"station", registry::Value::text("game:craftingstation_workbench")}});
    add("storage", "game:prop_decoration_t1_storage_24", {{"craftingStock", registry::Value::boolean(false)}, {"water", registry::Value::boolean(false)}}, {"container"});
    add("storage", "game:prop_decoration_t1_storage_24_magic", {{"craftingStock", registry::Value::boolean(true)}, {"areaDeposit", registry::Value::boolean(true)}, {"water", registry::Value::boolean(false)}}, {"container"});
    add("storage", "game:prop_well", {{"craftingStock", registry::Value::boolean(false)}, {"water", registry::Value::boolean(true)}}, {});
    return b;
}
RegistryLive g6_live() {
    RegistryLive in;
    in.schema = g6_schema();
    in.regmap = std::make_shared<const registry::map::RegMap>();
    in.base = g6_base();
    in.ids = {{"creatures|game:wolf", G6_WOLF}, {"impacts|game:bolt", G6_BOLT}, {"perks|game:perk_poison", G6_PERK},
              {"abilities|game:attack_throwstone", G6_SEQ}, {"items|game:wood", G6_WOOD}, {"items|game:bench_item", G6_BENCH},
              {"recipes|game:plank_recipe", G6_PLANK}, {"loot|game:wood", G6_WOOD},
              {"storage|game:prop_decoration_t1_storage_24", G6_CHEST},
              {"storage|game:prop_decoration_t1_storage_24_magic", G6_MAGIC}};
    in.nums = {{"buffs|game:buff_5f5d2f5c", 0x5f5d2f5cu}, {"skills|game:skill_4475e8dd", 0x4475e8ddu}, {"skills|game:skill_00000001", 1u},
               {"stations|game:craftingstation_workbench", 0xbeef0001u}, {"stations|game:forge", 0xbeef0002u}, {"items|game:wood", 0x10u}, {"loot|game:wood", 0x10u}};
    in.added_guid = &fake_guid;
    in.pin_definition = [](const auto&, const auto&, auto*) { return true; };
    return in;
}
registry::ModInput g6_mod(const RegistryLive& in, const std::string& mod, const json& edits, const char* stage = "add", uint8_t generation = 0) {
    registry::ModInput m;
    m.id = mod;
    m.generation = generation;
    registry::Batch b;
    std::vector<registry::Refusal> refused;
    std::string why;
    g6(registry::parse_batch(json{{"ir", 1}, {"mod", mod}, {"stage", stage}, {"source", "content/g6.json"}, {"edits", edits}}, *in.schema, &b, &refused, &why) &&
           refused.empty(), "the fixture batch parses: " + why + (refused.empty() ? "" : " / " + refused.front().reason));
    m.batches.push_back(std::move(b));
    return m;
}
void compose_into(RegistryLive& in) { in.result = registry::compose(*in.schema, in.base, in.old, in.mods); }
std::string idof(const std::map<std::string, std::string>& m, const std::string& k) { const auto it = m.find(k); return it == m.end() ? std::string() : it->second; }
std::string sv(const json& j, const char* k) { return j.is_object() && j.contains(k) && j[k].is_string() ? j[k].get<std::string>() : std::string(); }
double nv(const json& j, const char* k) { return j.is_object() && j.contains(k) && j[k].is_number() ? j[k].get<double>() : -1; }
const json& at(const json& j, const char* k) { static const json none; return j.is_object() && j.contains(k) ? j[k] : none; }
bool refused_with(const registry::Result& r, const std::string& text) {
    return std::any_of(r.refused.begin(), r.refused.end(), [&](const auto& x) { return x.reason.find(text) != std::string::npos; });
}

void lowering() {
    RegistryLive in = g6_live();
    if (g_regmap) in.regmap = g_regmap;  // the committed mapping (items.maxStack is a proven row): what registryFields keeps
    in.mods = {g6_mod(in, "a", {
        {{"registry", "creatures"}, {"entry", "add"}, {"id", "a:frost_wolf"}, {"like", "game:wolf"}, {"fields", {{"level", 12}}}},
        {{"registry", "creatures"}, {"entry", "add"}, {"id", "a:frost_wolf2"}, {"like", "a:frost_wolf"}},
        {{"registry", "impacts"}, {"entry", "add"}, {"id", "a:bolt"}, {"like", "game:bolt"}},
        {{"registry", "buffs"}, {"entry", "add"}, {"id", "a:chill"}, {"like", "game:buff_5f5d2f5c"}, {"fields", {{"magnitude", -0.5}}}},
        {{"registry", "perks"}, {"entry", "add"}, {"id", "a:venom"}, {"like", "game:perk_poison"}},
        {{"registry", "abilities"}, {"entry", "add"}, {"id", "a:throw"}, {"like", "game:attack_throwstone"}},
        {{"registry", "skills"}, {"entry", "add"}, {"id", "a:node1"}, {"like", "game:skill_4475e8dd"}, {"fields", {{"cost", 3}}}},
        {{"registry", "skills"}, {"entry", "add"}, {"id", "a:node2"}, {"like", "game:skill_4475e8dd"},
         {"fields", {{"links", json::array({"game:skill_00000001", "a:node1"})}}}},
        {{"registry", "skills"}, {"entry", "add"}, {"id", "a:rootish"}, {"like", "game:skill_00000001"}},
        {{"registry", "items"}, {"entry", "add"}, {"id", "a:logs"}, {"like", "game:wood"}},
        {{"registry", "loot"}, {"entry", "add"}, {"id", "a:logs"}, {"like", "game:wood"}, {"fields", {{"stack.min", 2}, {"stack.max", 5}}}},
        {{"registry", "loot"}, {"entry", "add"}, {"id", "a:nothing"}, {"like", "game:wood"}},
        {{"registry", "items"}, {"entry", "add"}, {"id", "a:bench_item"}, {"like", "game:bench_item"}},
        {{"registry", "stations"}, {"entry", "add"}, {"id", "a:bench"}, {"like", "game:craftingstation_workbench"}, {"fields", {{"item", "a:bench_item"}}}},
        {{"registry", "stations"}, {"entry", "add"}, {"id", "a:bench_game"}, {"like", "game:craftingstation_workbench"}},
        {{"registry", "recipes"}, {"entry", "add"}, {"id", "a:plank"}, {"like", "game:plank_recipe"},
         {"fields", {{"inputs", json::array({{{"item", "game:wood"}, {"count", 2}}})}, {"outputs", json::array({{{"item", "a:logs"}, {"count", 1}}})}, {"station", "a:bench"}}}},
    })};
    compose_into(in);
    g6(in.result.definitions.size() == 16, "all sixteen adds compose (" + std::to_string(in.result.definitions.size()) + ")");
    // ids as prepare gives them before lowering
    for (const auto& [ref, d] : in.result.definitions) {
        const std::string guid = fake_guid(ref.registry == "loot" ? "items" : ref.registry, ref.id);
        uint8_t g[16];
        guid_parse(guid, g);
        in.ids[ref.registry + "|" + ref.id] = guid, in.nums[ref.registry + "|" + ref.id] = fnv1a(g, 16);
    }
    std::string why;
    auto lower = [&](const char* reg, const char* id) {
        why.clear();
        return registry_entry_definition({reg, id}, in.result.definitions.at({reg, id}), in, &why);
    };
    json c = lower("creatures", "a:frost_wolf");
    g6(c.is_object() && sv(c, "base") == G6_WOLF && sv(c, "guid") == fake_guid("creatures", "a:frost_wolf") && sv(c, "name") == "a.frost_wolf" &&
           at(c, "fields").empty(), "a creature lowers into a template clone of its like, under its stable GUID, its values left to the registry's rows: " + c.dump() + why);
    g6(lower("creatures", "a:frost_wolf2").is_null() && why.find("copy of a game entry") != std::string::npos,
       "a copy of an added creature is refused with its reason: " + why);
    g6(sv(lower("impacts", "a:bolt"), "base") == G6_BOLT, "an impact lowers into a template clone");
    json b = lower("buffs", "a:chill");
    g6(sv(b, "base") == "0x5f5d2f5c", "a buff's base is its 32-bit buff id (a buff has no GUID): " + b.dump());
    g6(sv(lower("perks", "a:venom"), "base") == G6_PERK && sv(lower("abilities", "a:throw"), "base") == G6_SEQ, "perks and abilities lower into clones");
    json n1 = lower("skills", "a:node1");
    g6(sv(n1, "like") == "0x4475e8dd" && at(n1, "from") == json::array({"0x00000001"}) && nv(n1, "cost") == 3,
       "an added skill node is like its game node, inherits its links and takes its cost: " + n1.dump() + why);
    json n2 = lower("skills", "a:node2");
    g6(at(n2, "from") == json::array({"0x00000001", idof(in.ids, "skills|a:node1")}) && at(n2, "registryDependencies").is_array(),
       "an added node's links name game nodes by id and added nodes by GUID: " + n2.dump() + why);
    g6(lower("skills", "a:rootish").is_null() && why.find("root") != std::string::npos, "a node like a root is refused: " + why);
    json item = lower("items", "a:logs");
    g6(at(item, "loot").is_object() && sv(at(item, "loot"), "like") == G6_WOOD && nv(at(item, "loot"), "stackSizeMin") == 2 && nv(at(item, "loot"), "stackSizeMax") == 5,
       "an added item carries its loot entry, like the like item, with its stack sizes: " + item.dump());
    g6(lower("loot", "a:logs").is_object(), "the loot entry lowers when its item is added: " + why);
    if (g_regmap) {
        g6(at(at(item, "registryFields"), "maxStack") == 10, "an inherited value in Kiln's range is the added item's stable value: " + item.dump());
        json bench = lower("items", "a:bench_item");
        g6(bench.is_object() && !at(bench, "registryFields").contains("maxStack"),
           "an inherited game value outside Kiln's range stays the base's bytes, never a refused initialization (lab: an item like the workbench): " + bench.dump());
    }
    g6(lower("loot", "a:nothing").is_null() && why.find("items add a:nothing") != std::string::npos, "a loot entry for an item nobody adds is refused: " + why);
    json st = lower("stations", "a:bench");
    g6(sv(st, "stationItem") == idof(in.ids, "items|a:bench_item") && sv(st, "base") == "0xbeef0001", "an added station names its item: " + st.dump() + why);
    g6(lower("stations", "a:bench_game").is_null() && why.find("stations.item") != std::string::npos, "an added station without an item of its own is refused: " + why);
    json r = lower("recipes", "a:plank");
    g6(sv(r, "station") == "workshop:" + fake_guid("stations", "a:bench") && sv(r, "stationItem") == idof(in.ids, "items|a:bench_item") &&
           !at(r, "registryFields").contains("station"),
       "a recipe at an added station is a recipe of the mod's own workshop: " + r.dump() + why);
    {
        bool station_dep = false, item_dep = false;
        for (const auto& dep : at(r, "registryDependencies")) station_dep |= dep == "stations|a:bench", item_dep |= dep == "items|a:bench_item";
        g6(!station_dep && item_dep, "its dependencies are kiln.content's own (the station's item), never the station, which no kiln.content definition is (lab): " + at(r, "registryDependencies").dump());
    }
    // a recipe at another game station names its workshop id
    auto other = in.result.definitions.at({"recipes", "a:plank"});
    other.constructor_values["station"] = registry::Value::text("game:forge");
    json r2 = registry_entry_definition({"recipes", "a:plank"}, other, in, &why);
    g6(sv(r2, "station") == "0xbeef0002", "a recipe at another game station names that workshop: " + r2.dump() + why);
    other.constructor_values["station"] = registry::Value::text("game:craftingstation_workbench");
    json r3 = registry_entry_definition({"recipes", "a:plank"}, other, in, &why);
    g6(r3.is_object() && !at(r3, "station").is_string(), "a recipe at its like recipe's own station says nothing of it (the copy keeps it): " + r3.dump() + why);
    g6(registry_entry_definition({"arsenals", "a:x"}, other, in, &why).is_null() && why.find("does not support entry add") != std::string::npos,
       "a registry without an entry back-end refuses");
}

// the stage's guard (unmapped.h) and the IR: an add reaches a registry whose schema has entry add; a read-only field is given at
// an add only where its back-end takes it (given_at_add)
void guarding() {
    RegistryLive in = g6_live();
    registry::Batch b;
    std::vector<registry::Refusal> refused;
    std::string why;
    g6(registry::parse_batch(json{{"ir", 1}, {"mod", "a"}, {"stage", "add"}, {"edits", {
        {{"registry", "creatures"}, {"entry", "add"}, {"id", "a:w"}, {"like", "game:wolf"}},
        {{"registry", "buffs"}, {"entry", "add"}, {"id", "a:b"}, {"like", "game:buff_5f5d2f5c"}},
    }}}, *in.schema, &b, &refused, &why) && refused.empty(), "creatures and buffs adds parse");
    registry::map::RegMap rm;
    registry::refuse_unmapped_edits(rm, *in.schema, &b, &refused, true);
    g6(b.edits.size() == 2 && refused.empty(), "the stage's guard keeps adds of every registry with entry add" + (refused.empty() ? std::string() : ": " + refused.front().reason));
    registry::Batch ro;
    refused.clear();
    registry::parse_batch(json{{"ir", 1}, {"mod", "a"}, {"stage", "add"}, {"edits", {
        {{"registry", "skills"}, {"entry", "add"}, {"id", "a:n"}, {"like", "game:skill_4475e8dd"}, {"fields", {{"kind", "attribute"}}}},
    }}}, *in.schema, &ro, &refused, &why);
    g6(ro.edits.empty() && refused.size() == 1 && refused.front().reason.find("skills.kind is read-only") != std::string::npos,
       "a read-only field that is no definition field is refused at an add: " + (refused.empty() ? std::string() : refused.front().reason));
    registry::Batch ar;
    refused.clear();
    registry::parse_batch(json{{"ir", 1}, {"mod", "a"}, {"stage", "add"}, {"edits", {
        {{"registry", "arsenals"}, {"entry", "add"}, {"id", "a:x"}, {"like", "game:x"}},
    }}}, *in.schema, &ar, &refused, &why);
    g6(ar.edits.empty() && refused.size() == 1, "a registry without entry add refuses an add");
    g6(registry::given_at_add("skills", "links") && registry::given_at_add("stations", "item") && registry::given_at_add("recipes", "station") &&
           !registry::given_at_add("skills", "kind") && !registry::given_at_add("items", "station"),
       "given_at_add names the three definition fields only");
}

// 32.37 lane G: an added item's, perk's and buff's shown texts lower into the body its back-end takes (kiln.content's item definition,
// kiln.gamedata's clone): "displayName" / "description" for every language, "texts" per language; without them the body says nothing
// (the clone keeps its like entry's loca tag); another mod's alter of them is in the body too
void texts_lowering() {
    RegistryLive in = g6_live();
    if (g_regmap) in.regmap = g_regmap;  // the committed mapping: items.configs is a mapped row (what made the body carry it)
    auto schema = std::make_shared<registry::Schema>(*in.schema);
    for (const char* r : {"items", "perks", "buffs"}) schema->registries[r].texts = {"name", "description"};
    // items.configs (a raw map, attr-gear R2): the like's whole map is inherited, never a registryFields value
    registry::FieldSpec configs = field("configs", FieldType::Map);
    configs.keys = "configId", configs.raw_tier = true;
    schema->registries["items"].fields["configs"] = configs;
    in.schema = schema;
    for (auto& e : in.base.registries["items"])
        if (e.id == "game:wood") {
            registry::Value cell;
            cell.kind = registry::Value::Struct, cell.keys = {"kind", "value"}, cell.list = {registry::Value::text("float"), registry::Value::number(0.5)};
            registry::Value map;
            map.kind = registry::Value::Struct, map.keys = {"0x765574f2"}, map.list = {cell};
            e.fields["configs"] = map;
        }
    in.mods = {g6_mod(in, "a", {
                   {{"registry", "items"}, {"entry", "add"}, {"id", "a:lance"}, {"like", "game:wood"},
                    {"name", {{"*", "Frost Lance"}, {"de", "Frostlanze"}}}, {"description", "A lance of ice."}},
                   {{"registry", "items"}, {"entry", "add"}, {"id", "a:plain"}, {"like", "game:wood"}},
                   {{"registry", "perks"}, {"entry", "add"}, {"id", "a:venom"}, {"like", "game:perk_poison"}, {"name", "Venom"}},
                   {{"registry", "buffs"}, {"entry", "add"}, {"id", "a:chill"}, {"like", "game:buff_5f5d2f5c"}, {"description", {{"en", "Cold."}}}}}),
               g6_mod(in, "b", {{{"registry", "items"}, {"select", "a:lance"}, {"name", {{"fr", "Lance de givre"}}}}}, "alter")};
    compose_into(in);
    for (const auto& [ref, d] : in.result.definitions) {
        const std::string guid = fake_guid(ref.registry, ref.id);
        uint8_t g[16];
        guid_parse(guid, g);
        in.ids[ref.registry + "|" + ref.id] = guid, in.nums[ref.registry + "|" + ref.id] = fnv1a(g, 16);
    }
    std::string why;
    auto lower = [&](const char* reg, const char* id) {
        why.clear();
        return registry_entry_definition({reg, id}, in.result.definitions.at({reg, id}), in, &why);
    };
    const json item = lower("items", "a:lance");
    g6(sv(item, "displayName") == "Frost Lance" && sv(item, "description") == "A lance of ice." &&
           at(item, "texts") == json::parse(R"({"de": {"name": "Frostlanze"}, "fr": {"name": "Lance de givre"}})"),
       "an added item's texts are kiln.content's displayName, description and texts per language, another mod's alter included: " + item.dump() + why);
    std::string mapped_why;
    const bool configs_mapped = in.regmap->mapping("items", "configs", &mapped_why) == registry::map::Mapping::Mapped;
    std::printf("texts_lowering: items.configs is %s in the regmap here\n", configs_mapped ? "mapped" : ("not mapped (" + mapped_why + ")").c_str());
    g6(!at(item, "registryFields").contains("configs"),
       "an added item's inherited raw map is no registryFields value (kiln.content refused it, and the item with it): " + at(item, "registryFields").dump());
    const json plain = lower("items", "a:plain");
    g6(plain.is_object() && !plain.contains("displayName") && !plain.contains("description") && !plain.contains("texts"),
       "an added item without texts says none (its clone keeps the like item's loca tags: the default name): " + plain.dump());
    const json perk = lower("perks", "a:venom");
    g6(sv(perk, "displayName") == "Venom" && !perk.contains("description"), "a perk clone takes its name: " + perk.dump() + why);
    const json buff = lower("buffs", "a:chill");
    g6(at(buff, "texts") == json::parse(R"({"en": {"description": "Cold."}})") && !buff.contains("displayName"),
       "a buff clone takes a description per language: " + buff.dump() + why);
    // the report lists them with their writers
    const json report = registry::report_json(*in.schema, in.result, registry::ReportMeta{});
    bool listed = false;
    for (const json& row : report["added"])
        if (row.value("id", "") == "a:lance")
            listed = row["texts"]["name"]["fr"] == "Lance de givre" && row["textsBy"]["name"] == json::array({"a", "b"});
    g6(listed, "registry.json's added row has the texts and who wrote them: " + report["added"].dump());
}

void preparing() {
    RegistryLive in = g6_live();
    in.mods = {g6_mod(in, "a", {
        {{"registry", "items"}, {"entry", "add"}, {"id", "a:logs"}, {"like", "game:wood"}},
        {{"registry", "loot"}, {"entry", "add"}, {"id", "a:logs"}, {"like", "game:wood"}},
        {{"registry", "creatures"}, {"entry", "add"}, {"id", "a:frost_wolf"}, {"like", "game:wolf"}},
        {{"registry", "creatures"}, {"entry", "add"}, {"id", "a:bad"}, {"like", "game:wolf"}},
    })};
    compose_into(in);
    std::map<registry::EntryRef, json> defined, pinned;
    in.define_entry = [&](const auto& ref, const auto& body, std::string* error) {
        if (ref.id == "a:bad") { *error = "injected clone refusal"; return false; }
        defined[ref] = body;
        return true;
    };
    in.pin_definition = [&](const auto& ref, const auto& body, auto*) { pinned[ref] = body; return true; };
    in.forget_entry = [&](const auto& ref) { defined.erase(ref); };
    registry_entries_prepare(&in);
    g6(idof(in.ids, "loot|a:logs") == idof(in.ids, "items|a:logs") && in.nums.count("loot|a:logs") && in.nums["loot|a:logs"] == in.nums["items|a:logs"],
       "a loot entry has its item's identity (loot ids are item ids)");
    g6(defined.count({"creatures", "a:frost_wolf"}) && defined.count({"loot", "a:logs"}) && defined.count({"items", "a:logs"}),
       "items, loot and creatures go through the definition adapter");
    g6(!in.result.definitions.count({"creatures", "a:bad"}) && refused_with(in.result, "injected clone refusal"),
       "a clone the back-end refuses is refused alone, named");
    g6(sv(pinned[{"loot", "a:logs"}], "guid") == idof(in.ids, "items|a:logs") && sv(pinned[{"loot", "a:logs"}], "base") == idof(in.ids, "items|a:logs"),
       "loot pins its item's identity only (review-gate-g6 F3: what it is like is no structure)");
    g6(in.entry_bodies.count({"items", "a:logs"}) && !in.entry_bodies.count({"creatures", "a:frost_wolf"}),
       "only kiln.content's own definitions keep copied effective values");
}

void adopting() {
    RegistryLive in = g6_live();
    // another mod edits the front-end clones by their Kiln ids at GameStart, before they are registry entries
    in.mods = {g6_mod(in, "b", {
        {{"registry", "creatures"}, {"select", "blocks:frost_wolf"}, {"field", "level"}, {"op", {{"set", 20}}}},
        {{"registry", "creatures"}, {"select", "blocks:frost_wolf"}, {"field", "size"}, {"op", {{"set", 4}}}},
        {{"registry", "buffs"}, {"select", "blocks:chill"}, {"field", "magnitude"}, {"op", {{"mul", 2}}}},
        {{"registry", "creatures"}, {"select", "*"}, {"field", "scale"}, {"op", {{"mul", 2}}}},
    }, "alter")};
    compose_into(in);
    g6(!in.result.fields.count({"creatures", "blocks:frost_wolf", "level"}), "before adoption the clone is no entry");
    std::vector<FrontEndEntry> defs = {
        {true, KILN_GD_TEMPLATES, "bbbbbbbb-0000-4000-8000-000000000001", "blocks.frost_wolf", G6_WOLF, "blocks", "kiln.gamedata define"},
        {true, KILN_GD_BUFFS, "bbbbbbbb-0000-4000-8000-000000000002", "blocks.Chill", "0x5f5d2f5c", "blocks", "kiln.gamedata define"},
        {true, KILN_GD_TEMPLATES, "bbbbbbbb-0000-4000-8000-000000000003", "Projectile_Bolt_Copy", "game_bolt_name_unknown", "blocks", "kiln.gamedata define"},
        {true, KILN_GD_PERKS, "bbbbbbbb-0000-4000-8000-000000000004", "perk_poison", "Perk_Poison", "zed", "kiln.gamedata define"},
        {true, KILN_GD_TEMPLATES, "bbbbbbbb-0000-4000-8000-000000000005", "frost_wolf", G6_BOLT, "blocks", "kiln.gamedata define"},
        {false, KILN_CONTENT_ITEMS, "bbbbbbbb-0000-4000-8000-000000000006", "Blocks.Sword", "wood", "blocks", "NewContent.Register"},
        {true, KILN_GD_BUFFS, "bbbbbbbb-0000-4000-8000-000000000007", "no.mod", "0x5f5d2f5c", "", "kiln.gamedata define"},
    };
    std::vector<std::string> notes;
    const size_t n = registry_entries_adopt(&in, defs, &notes);
    g6(n == 5, "five adoptions (" + std::to_string(n) + ")");
    auto def = [&](const char* reg, const char* id) { return in.result.definitions.find({reg, id}); };
    auto has_def = [&](const char* reg, const char* id) { return def(reg, id) != in.result.definitions.end(); };
    const auto wolf = def("creatures", "blocks:frost_wolf");
    g6(wolf != in.result.definitions.end() && wolf->second.like == "game:wolf" && wolf->second.source == "front-end:kiln.gamedata define" &&
           wolf->second.mod == "blocks" && wolf->second.traits.count("wildlife"),
       "a block's template clone is a creature entry of its mod, like its base, with its traits");
    g6(idof(in.ids, "creatures|blocks:frost_wolf") == "bbbbbbbb-0000-4000-8000-000000000001", "the entry has the clone's own GUID");
    g6(std::find(in.result.added.begin(), in.result.added.end(), registry::EntryRef{"creatures", "blocks:frost_wolf"}) != in.result.added.end(),
       "registry.json lists it as added");
    g6(idof(in.ids, "impacts|blocks:frost_wolf") == "bbbbbbbb-0000-4000-8000-000000000005", "a creature's clone is no impact (its base is none): the impact of that name is the bolt's clone");
    const auto lv = in.result.fields.find({"creatures", "blocks:frost_wolf", "level"});
    g6(lv != in.result.fields.end() && lv->second.result.as_double() == 20, "another mod's GameStart edit of it composes now");
    g6(!in.result.fields.count({"creatures", "blocks:frost_wolf", "size"}) && refused_with(in.result, "RestartRequired: creatures[blocks:frost_wolf].size"),
       "a restart field of an adopted entry is refused for the start, not reported applied");
    g6(!in.result.fields.count({"creatures", "blocks:frost_wolf", "scale"}) && in.result.fields.count({"creatures", "game:wolf", "scale"}),
       "an older mod's wildcard edit keeps its numbers: it reaches the game's creature, not the adopted clone (exact ids only)");
    const auto chill = def("buffs", "blocks:chill");
    g6(chill != in.result.definitions.end() && chill->second.like == "game:buff_5f5d2f5c", "a buff clone named by its base's buff id is adopted");
    const auto mag = in.result.fields.find({"buffs", "blocks:chill", "magnitude"});
    g6(mag != in.result.fields.end() && std::abs(mag->second.result.as_double() + 0.6) < 1e-9, "a relative edit composes on the like's value");
    g6(def("perks", "zed:perk_poison") != in.result.definitions.end(), "a perk named by its base's debug name is adopted; a mod without registry input gets one");
    g6(has_def("impacts", "blocks:frost_wolf") && def("impacts", "blocks:frost_wolf")->second.like == "game:bolt",
       "the bolt's clone named like the wolf's is an impact under the same Kiln id in its own registry");
    g6(def("items", "blocks:sword") != in.result.definitions.end(), "a NewContent.Register item is an items entry");
    g6(std::any_of(notes.begin(), notes.end(), [](const auto& x) { return x.find("Projectile_Bolt_Copy") != std::string::npos; }) == false,
       "a template whose base is in neither registry is left out without a note (it is no creature and no impact)");
    // prepare never defines an adopted entry again
    size_t calls = 0;
    in.define_entry = [&](const auto&, const auto&, auto*) { ++calls; return true; };
    registry_entries_prepare(&in);
    g6(calls == 0 && in.result.definitions.count({"creatures", "blocks:frost_wolf"}), "an adopted entry is never defined again by the registry");
    // the same hand-over again adopts nothing twice
    const size_t again = registry_entries_adopt(&in, defs, &notes);
    g6(again == 0, "a GUID that is already an entry is not adopted again (" + std::to_string(again) + ")");
    g6(front_end_id("blocks", "Blocks.Frost Wolf!") == "blocks:frost_wolf_" && front_end_id("a", "").empty(), "front-end ids are Kiln ids");
}

// GitHub #245: storage template clones (ContainerBlock / kiln.gamedata) adopt into the "storage" registry,
// are matched by exact id or a glob that names their namespace ("living-larder:*icebox*", "living-larder:*") with
// "has": ["container"] (a glob without a namespace, "*icebox*", stays a game-name glob and bare "*" keeps older mods'
// catch-all edits off adopted entries), support partial_base + late front_end_gen adoption in registry_live_publish(),
// and strip prior front-end batches on install_live_base without duplicate adds.
void storage_adoption() {
    RegistryLive in = g6_live();
    in.mods = {g6_mod(in, "packmod", {
        {{"registry", "storage"}, {"select", {{"id", "living-larder:*icebox*"}, {"has", json::array({"container"})}}}, {"field", "craftingStock"}, {"op", true}},
        {{"registry", "storage"}, {"select", {{"id", "living-larder:*icebox*"}, {"has", json::array({"container"})}}}, {"field", "areaDeposit"}, {"op", true}},
        {{"registry", "storage"}, {"select", {{"id", "living-larder:*"}, {"has", json::array({"container"})}}}, {"field", "craftingStock"}, {"op", true}},
        {{"registry", "storage"}, {"select", "*"}, {"field", "craftingStock"}, {"op", false}},
    }, "alter"), g6_mod(in, "oldmod", {
        // an older mod's game-name globs (D3: no namespace is game:...): never another mod's adopted entries
        {{"registry", "storage"}, {"select", "*icebox*"}, {"field", "areaDeposit"}, {"op", false}},
        {{"registry", "storage"}, {"select", "*storage_24*"}, {"field", "craftingStock"}, {"op", true}},
    }, "alter")};
    compose_into(in);
    g6(!in.result.fields.count({"storage", "living-larder:icebox.prop", "craftingStock"}), "before adoption the icebox is not in storage");

    std::vector<FrontEndEntry> defs = {
        {true, KILN_GD_TEMPLATES, "cccccccc-0000-4000-8000-000000000001", "living-larder.icebox.prop", G6_CHEST, "living-larder", "a block"},
        {true, KILN_GD_TEMPLATES, "cccccccc-0000-4000-8000-000000000002", "living-larder.crate.prop", G6_CHEST, "living-larder", "a block"},
        {true, KILN_GD_TEMPLATES, "cccccccc-0000-4000-8000-000000000003", "living-larder.storage_24_copy.prop", G6_CHEST, "living-larder", "a block"},
    };
    std::vector<std::string> notes;
    const size_t n = registry_entries_adopt(&in, defs, &notes);
    g6(n == 3, "three container templates adopted into storage (" + std::to_string(n) + ")");

    const auto icebox = in.result.definitions.find({"storage", "living-larder:icebox.prop"});
    g6(icebox != in.result.definitions.end() && icebox->second.like == "game:prop_decoration_t1_storage_24" &&
           icebox->second.traits.count("container") != 0 && icebox->second.mod == "living-larder",
       "adopted container block gets storage entry with base traits (container)");
    g6(idof(in.ids, "storage|living-larder:icebox.prop") == "cccccccc-0000-4000-8000-000000000001",
       "adopted storage entry carries the clone GUID");

    const auto ice_stock = in.result.fields.find({"storage", "living-larder:icebox.prop", "craftingStock"});
    const auto ice_dep = in.result.fields.find({"storage", "living-larder:icebox.prop", "areaDeposit"});
    const auto crate_stock = in.result.fields.find({"storage", "living-larder:crate.prop", "craftingStock"});
    const auto crate_dep = in.result.fields.find({"storage", "living-larder:crate.prop", "areaDeposit"});
    const auto magic_stock = in.result.fields.find({"storage", "game:prop_decoration_t1_storage_24_magic", "craftingStock"});
    g6(ice_stock != in.result.fields.end() && ice_stock->second.result.kind == registry::Value::Bool && ice_stock->second.result.b,
       "select { id: \"living-larder:*icebox*\", has: [\"container\"] } sets craftingStock=true on adopted container");
    g6(ice_dep != in.result.fields.end() && ice_dep->second.result.kind == registry::Value::Bool && ice_dep->second.result.b,
       "select { id: \"living-larder:*icebox*\", has: [\"container\"] } sets areaDeposit=true on adopted container");
    g6(crate_stock != in.result.fields.end() && crate_stock->second.result.kind == registry::Value::Bool && crate_stock->second.result.b,
       "select { id: \"living-larder:*\", has: [\"container\"] } matches adopted container");
    g6(crate_dep == in.result.fields.end(),
       "\"living-larder:*icebox*\" does not match living-larder:crate.prop");
    // a glob without a namespace is a game-name glob (D3): "*icebox*" and "*storage_24*" reach no adopted entry
    auto rows_of = [&](const char* id, const char* field, const char* mod) -> long {
        const auto f = in.result.fields.find({"storage", id, field});
        return f == in.result.fields.end() ? 0 : std::count_if(f->second.chain.begin(), f->second.chain.end(), [&](const auto& c) { return c.mod == mod; });
    };
    g6(magic_stock != in.result.fields.end() && rows_of("game:prop_decoration_t1_storage_24_magic", "craftingStock", "packmod") == 1 &&
           rows_of("game:prop_decoration_t1_storage_24_magic", "craftingStock", "oldmod") == 1,
       "bare \"*\" and the game-name glob \"*storage_24*\" still hit game entries");
    g6(rows_of("living-larder:icebox.prop", "areaDeposit", "oldmod") == 0 && ice_dep != in.result.fields.end() && ice_dep->second.result.b,
       "a game-name glob (\"*icebox*\") does not reach the adopted living-larder:icebox.prop");
    g6(rows_of("living-larder:storage_24_copy.prop", "craftingStock", "oldmod") == 0 && rows_of("living-larder:storage_24_copy.prop", "craftingStock", "packmod") == 1,
       "\"*storage_24*\" (game names) skips the adopted living-larder:storage_24_copy.prop; \"living-larder:*\" reaches it");
    g6(rows_of("game:prop_decoration_t1_storage_24", "craftingStock", "oldmod") == 1,
       "\"*storage_24*\" still selects the game's game:prop_decoration_t1_storage_24");

    // Live back-end: partial_base adoption + late front_end_gen adoption in registry_live_publish + install_live_base re-adopt.
    world();
    uint64_t fe_gen = 1;
    std::vector<FrontEndEntry> live_defs = {
        {true, KILN_GD_TEMPLATES, "cccccccc-0000-4000-8000-000000000010", "living-larder.early.prop", G6_CHEST, "living-larder", "a block"},
    };
    RegistryLive live = g6_live();
    live.partial_base = true;
    live.decoded = {"storage.craftingStock", "storage.areaDeposit"};
    live.mods = {g6_mod(live, "packmod", {
        {{"registry", "storage"}, {"select", {{"id", "living-larder:*icebox*"}, {"has", json::array({"container"})}}}, {"field", "craftingStock"}, {"op", true}},
    }, "alter")};
    {
        // A mod whose every edit was refused before the stage (no batch, no code): its refusal stays the cause a dangling reference names.
        registry::ModInput only_refused;
        only_refused.id = "refusedmod";
        registry::Refusal r;
        r.mod = "refusedmod", r.source = "content/g6.json", r.reason = "the IR reader refused it", r.entry = "storage|refusedmod:crate";
        only_refused.refused.push_back(r);
        live.mods.push_back(std::move(only_refused));
    }
    live.on_world_thread = [](uint32_t) { return true; };
    live.adopt = [&](RegistryLive* target) {
        std::vector<std::string> ln;
        return registry_entries_adopt(target, live_defs, &ln);
    };
    live.front_end_gen = [&]() { return fe_gen; };
    live.prepare = [](registry::stage::LiveData* out, std::string*) {
        RegistryLive full = g6_live();
        out->base = full.base;
        out->ids = full.ids;
        out->nums = full.nums;
        out->decoded = {"storage.craftingStock", "storage.areaDeposit"};
        out->result = registry::compose(*full.schema, full.base, {}, {});
        return true;
    };
    compose_into(live);
    registry_live_install(std::move(live));
    registry_live_world_begin();
    g6(g.in->result.definitions.count({"storage", "living-larder:early.prop"}) != 0,
       "partial_base start still adopts front-end definitions at world_begin");
    std::string early;
    g6(registry_live_entry_id("storage", "Not_Held_Yet", "0", &early) && early == "game:not_held_yet",
       "a base that waits: a code write of an entry it does not show yet goes by its name");
    g6(base_stock_container({"storage", "living-larder:early.prop", "craftingStock"}),
       "base_stock_container recognizes adopted storage entry's container trait");

    // Mark applied (as apply_packs does), then simulate BlocksStartup compiling blocks/icebox.json on step 3.
    registry_live_apply({}, g.in->schema.get());
    live_defs.push_back({true, KILN_GD_TEMPLATES, "cccccccc-0000-4000-8000-000000000011", "living-larder.icebox.prop", G6_CHEST, "living-larder", "a block"});
    ++fe_gen;
    registry_live_publish();
    const auto late_def = g.in->result.definitions.find({"storage", "living-larder:icebox.prop"});
    const auto late_stock = g.in->result.fields.find({"storage", "living-larder:icebox.prop", "craftingStock"});
    g6(late_def != g.in->result.definitions.end() && late_def->second.traits.count("container") != 0,
       "late front_end_gen mutation triggers adoption in registry_live_publish");
    g6(late_stock != g.in->result.fields.end() && late_stock->second.result.kind == registry::Value::Bool && late_stock->second.result.b,
       "late adopted container receives the start pack's storage.craftingStock=true edit");
    g6(base_stock_container({"storage", "living-larder:icebox.prop", "craftingStock"}),
       "base_stock_container returns true for late adopted container");

    // Upgrading partial_base -> full base strips prior front-end batches before re-adopting (zero duplicate-id refusals).
    g6(prepare_live_base(), "install_live_base upgrades partial_base cleanly");
    g6(!registry_live_entry_id("storage", "Not_Held_Yet", "0", &early), "the whole base holds no entry of it");
    g6(!g.in->partial_base && g.in->result.definitions.count({"storage", "living-larder:early.prop"}) &&
           g.in->result.definitions.count({"storage", "living-larder:icebox.prop"}),
       "install_live_base retains both adopted storage entries on full base");
    g6(!refused_with(g.in->result, "is taken"), "install_live_base re-adoption creates zero duplicate-id refusals");
    g6(std::any_of(g.in->mods.begin(), g.in->mods.end(), [](const registry::ModInput& m) { return m.id == "refusedmod" && m.refused.size() == 1; }),
       "install_live_base keeps a mod whose only input is a pre-stage refusal");
}
// J3c's open points: a copy the game reads in a slot's place (an item clone, a drop-table copy) carries the slot's stand-in as a
// layer of the same owner and band, so the replayed value follows the copy and its withdrawal takes it off the copy too
void following() {
    constexpr size_t FROM = 0x70000, TO = 0x70100, OWN = 0x70200;
    mem<uint32_t>(FROM, 10), mem<uint32_t>(TO, 10), mem<uint32_t>(OWN, 99);
    const KilnOwner standin = 0x7E62F001, pack = 0x7E62F002;
    const uint32_t replayed = 25;
    g6(store_put(standin, kStandInSeq, KILN_CONTENT_ITEMS, WOOD, 3, -1, A(FROM), 4, reinterpret_cast<const uint8_t*>(&replayed), "replay/replay.sf.x.json"),
       "a stand-in layer on the game's slot");
    const uint32_t clone_id = 0x991;
    g6(store_follow_stand_ins(A(FROM), A(TO), 4, &clone_id) == 1, "the copy takes the slot's stand-in");
    g6(store_follow_stand_ins(A(FROM), A(OWN), 4, &clone_id) == 0, "a copy whose own value differs keeps its own");
    g6(store_follow_stand_ins(A(TO + 0x40), A(OWN), 4) == 0, "a slot without a stand-in gives nothing");
    std::string err;
    store_flush(&err);
    g6(at<uint32_t>(TO) == 25 && at<uint32_t>(FROM) == 25 && at<uint32_t>(OWN) == 99, "the replayed value is on the copy as on the slot");
    uint8_t orig[4];
    g6(store_original(A(TO), 4, orig) && std::memcmp(orig, &replayed, 4) == 0, "a pack's op on the copy computes on the stand-in, as on the slot");
    const uint32_t doubled = 50;
    store_put(pack, kPackSeqFloor + 1, KILN_CONTENT_ITEMS, clone_id, 3, -1, A(TO), 4, reinterpret_cast<const uint8_t*>(&doubled), "content/x.json");
    store_drop_owner(standin);
    store_flush(&err);
    g6(at<uint32_t>(FROM) == 10 && at<uint32_t>(TO) == 50, "the withdrawal takes it off the copy too (the pack's layer stays)");
    store_drop_owner(pack);
    store_flush(&err);
    g6(at<uint32_t>(TO) == 10, "and the copy's game value is back without either");
}
// Adoption at a world's begin (on a dedicated server the mods' OnLoad, which defines most clones, runs after the stage's hand-over):
// the live back-end composes the adopted entries in before the world binds anything, once
void world_adoption() {
    world();  // (it clears g_stage_extra)
    g_stage_extra = [](RegistryLive& in) {
        in.adopt = [](RegistryLive* l) {
            std::vector<std::string> notes;
            return registry_entries_adopt(l, {{false, KILN_CONTENT_ITEMS, "0b0b0b0b-0000-4000-8000-000000000001", "x.Blade", guid_text(G2), "x", "NewContent.Register"}}, &notes);
        };
    };
    stage({});
    g6(!g.in->result.definitions.count({"items", "x:blade"}), "the hand-over adopts nothing itself");
    registry_live_world_begin();
    const auto d = g.in->result.definitions.find({"items", "x:blade"});
    g6(d != g.in->result.definitions.end() && d->second.like == "game:sword_t2" && g.stage_result->definitions.count({"items", "x:blade"}),
       "a world's begin adopts the front-end's item (like its base), in the live composition's result too");
    g6(g.kiln_by_guid.count("items|0b0b0b0b-0000-4000-8000-000000000001") && g.kiln_by_guid.at("items|0b0b0b0b-0000-4000-8000-000000000001") == "x:blade",
       "the live back-end's GUID index names it");
    const size_t added = g.in->result.added.size();
    registry_live_world_begin();
    g6(g.in->result.added.size() == added, "the next world's begin adopts it once");
    g_stage_extra = nullptr;
}

// join-steps-3336: a world's data packs apply right after its begin and their "add" lists define more, so the begin waits for them: one
// adoption and composition over the boot's, the OnLoads' and the packs' definitions, not one at each (about 0.6 s each in a big mod list)
void one_adoption() {
    world();
    uint64_t fe_gen = 1;
    size_t composed = 0;
    std::vector<FrontEndEntry> defs = {{false, KILN_CONTENT_ITEMS, "0b0b0b0b-0000-4000-8000-000000000001", "x.Blade", guid_text(G2), "x", "NewContent.Register"}};
    g_stage_extra = [&](RegistryLive& in) {
        in.adopt = [&](RegistryLive* l) {
            std::vector<std::string> notes;
            const size_t n = registry_entries_adopt(l, defs, &notes);
            composed += n != 0;
            return n;
        };
        in.front_end_gen = [&]() { return fe_gen; };
    };
    stage({});
    registry_live_world_begin(KILN_WORLD_SERVER, true);
    // apply_all_packs: a pack's "add" list, then the sections' hand-over and the publish
    defs.push_back({false, KILN_CONTENT_ITEMS, "0b0b0b0b-0000-4000-8000-000000000002", "x.Axe", guid_text(G2), "x", "content/x.json"});
    ++fe_gen;
    {
        std::lock_guard lock(store_mutex());
        registry_live_apply({}, g.in->schema.get());
    }
    registry_live_publish();
    g6(composed == 1, "one adoption for the world (" + std::to_string(composed) + ")");
    g6(g.in->result.definitions.count({"items", "x:blade"}) && g.in->result.definitions.count({"items", "x:axe"}) &&
           g.stage_result->definitions.count({"items", "x:axe"}) && g.kiln_by_guid.count("items|0b0b0b0b-0000-4000-8000-000000000002"),
       "with the boot's definition and the pack's in the composition the live changes compose over");
    // the next world: nothing new, nothing composed
    registry_live_world_stop();
    registry_live_world_begin(KILN_WORLD_SERVER, true);
    {
        std::lock_guard lock(store_mutex());
        registry_live_apply({}, g.in->schema.get());
    }
    registry_live_publish();
    g6(composed == 1, "the next world composes nothing again (" + std::to_string(composed) + ")");
    // a definition made after the packs (blocks compiled later) still comes in at the next publish
    defs.push_back({false, KILN_CONTENT_ITEMS, "0b0b0b0b-0000-4000-8000-000000000003", "x.Pick", guid_text(G2), "x", "a block"});
    ++fe_gen;
    registry_live_publish();
    g6(composed == 2 && g.in->result.definitions.count({"items", "x:pick"}), "a later definition is adopted as before");
    g_stage_extra = nullptr;
}

// A block arriving during a transaction must not turn the live layer into a permanent stage edit.
void adopt_during_live_change() {
    world();
    g_files.clear();
    uint64_t gen = 0;
    std::vector<FrontEndEntry> defs;
    g_stage_extra = [&](RegistryLive& in) {
        in.adopt = [&](RegistryLive* target) { return registry_entries_adopt(target, defs, nullptr); };
        in.front_end_gen = [&]() { return gen; };
    };
    stage({});
    g_stage_extra = nullptr;
    registry_live_world_begin();
    apply_registry_files({});
    uint64_t h = 0;
    RegistryLiveReply reply;
    const std::string ir = R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"game:material_t1_wood_logs","field":"maxStack","op":{"mul":3}}]})";
    g6(registry_live_begin(77, "change", KILN_REGISTRY_LIVE_MANUAL, &h) == KILN_OK &&
           registry_live_submit(77, h, ir, &reply, nullptr) == KILN_OK &&
           registry_live_commit(77, h, &reply) == KILN_OK && at<uint32_t>(WOOD_AT) == 30, "apply live multiplier before adoption");
    defs.push_back({false, KILN_CONTENT_ITEMS, "0b0b0b0b-0000-4000-8000-000000000021", "x.Late", guid_text(G2), "x", "a block"});
    ++gen;
    registry_live_publish();
    g6(g.stage_result->definitions.contains({"items", "x:late"}) &&
           !g.stage_result->fields.contains({"items", "game:material_t1_wood_logs", "maxStack"}), "adoption snapshots only the stage");
    g6(at<uint32_t>(WOOD_AT) == 30, "live multiplier applied exactly once after adoption");
    g6(registry_live_revert(77, h, &reply) == KILN_OK && at<uint32_t>(WOOD_AT) == 10, "reverting restores the original after adoption");
    registry_live_world_stop();
    defs.push_back({false, KILN_CONTENT_ITEMS, "0b0b0b0b-0000-4000-8000-000000000022", "x.Next", guid_text(G2), "x", "a block"});
    ++gen;
    registry_live_world_begin();
    apply_registry_files({});
    g6(g.stage_result->definitions.contains({"items", "x:next"}) && at<uint32_t>(WOOD_AT) == 10, "second world has no previous multiplier");
    registry_live_world_stop();
}

// Reload strips every restart field. A subsequent adoption still owes the earlier clone's refusal.
void adopt_after_reload() {
    world();
    g.in = std::make_shared<RegistryLive>(g6_live());
    RegistryLive& in = *g.in;
    in.mods = {g6_mod(in, "b", {
        {{"registry", "creatures"}, {"select", "blocks:wolf"}, {"field", "size"}, {"op", 4}},
    }, "alter")};
    in.mods.front().batches.front().source = "code:b";
    compose_into(in);
    std::vector<FrontEndEntry> defs = {
        {true, KILN_GD_TEMPLATES, fake_guid("creatures", "blocks:wolf"), "blocks.wolf", G6_WOLF, "blocks", "kiln.gamedata define"},
    };
    const char* why = "RestartRequired: creatures[blocks:wolf].size";
    g6(registry_entries_adopt(&in, defs, nullptr) == 1 && refused_with(in.result, why), "first adoption refuses late restart field");
    snapshot_stage();
    recompose({});
    defs.push_back({false, KILN_CONTENT_ITEMS, fake_guid("items", "x:copy"), "x.copy", G6_WOOD, "x", "NewContent.Register"});
    g6(registry_entries_adopt(&in, defs, nullptr) == 1 && refused_with(in.result, why), "restart refusal restored after reload and another adoption");
}

// ---- the one adoption gives what the two gave ----
// Everything of a composition a world or a client can tell apart: ids, numbers, the entries (which base, whose, from where), every
// field's value and writers, what was refused. Not in it: the order the entries are listed in.
std::string all_of(const RegistryLive& in, const registry::Result& r) {
    std::string out;
    for (const auto& [k, v] : in.ids) out += "id " + k + "=" + v + "\n";
    for (const auto& [k, v] : in.nums) out += "num " + k + "=" + std::to_string(v) + "\n";
    for (const auto& [ref, d] : r.definitions) {
        out += "entry " + ref.registry + "|" + ref.id + " like " + d.like + " base " + d.base + " mod " + d.mod + " from " + d.source;
        for (const auto& [f, v] : d.values) out += " " + f + "=" + v.text_of();
        for (const auto& t : d.traits) out += " #" + t;
        out += "\n";
    }
    for (const auto& [ref, fo] : r.fields) {
        out += "field " + ref.text() + "=" + fo.result.text_of() + " base " + fo.base.text_of();
        for (const auto& row : fo.chain) out += " <" + row.mod + "|" + row.source;
        out += "\n";
    }
    std::set<std::string> added, refused;
    for (const auto& ref : r.added) added.insert(ref.registry + "|" + ref.id);
    for (const auto& x : r.refused) refused.insert(x.mod + "|" + x.source + "|" + x.registry + "|" + x.id + "|" + x.field + "|" + x.reason);
    for (const auto& x : added) out += "added " + x + "\n";
    for (const auto& x : refused) out += "refused " + x + "\n";
    return out;
}
std::string first_difference(const std::string& a, const std::string& b) {
    std::istringstream x(a), y(b);
    for (std::string l, m;;) {
        const bool more = bool(std::getline(x, l)), other = bool(std::getline(y, m));
        if (!more && !other) return "none";
        if (l != m || more != other) return "\"" + (more ? l : "(end)") + "\" / \"" + (other ? m : "(end)") + "\"";
    }
}
void one_adoption_gives_what_two_gave() {
    const std::string parent = "dddddddd-0000-4000-8000-000000000003";
    uint8_t g16[16]{};
    guid_parse(parent, g16);
    char hex[16];
    std::snprintf(hex, sizeof hex, "0x%08x", fnv1a(g16, 16));
    // in definition order. Hard cases: a pack's item in the earlier place of the placeholder it took over wants the id of the code's; a
    // code's item whose base is defined after it; packs' items built on a code's item, by GUID and by number
    const std::vector<FrontEndEntry> all = {
        {false, KILN_CONTENT_ITEMS, "dddddddd-0000-4000-8000-000000000001", "Blade", "wood", "x", "a data pack's definition"},
        {false, KILN_CONTENT_ITEMS, "dddddddd-0000-4000-8000-000000000002", "x.Child", parent, "x", "NewContent.Register"},
        {false, KILN_CONTENT_ITEMS, parent, "x.Blade", "wood", "x", "NewContent.Register"},
        {true, KILN_GD_TEMPLATES, "dddddddd-0000-4000-8000-000000000004", "x.wolf", G6_WOLF, "x", "kiln.gamedata define"},
        {false, KILN_CONTENT_ITEMS, "dddddddd-0000-4000-8000-000000000005", "a.OfTheirs", parent, "a", "a data pack's definition"},
        {false, KILN_CONTENT_ITEMS, "dddddddd-0000-4000-8000-000000000006", "a.ByNumber", hex, "a", "a data pack's definition"},
        {true, KILN_GD_TEMPLATES, "dddddddd-0000-4000-8000-000000000007", "a.wolf", G6_WOLF, "a", "a data pack's add list"},
        {true, KILN_GD_BUFFS, "dddddddd-0000-4000-8000-000000000008", "chill", "0x5f5d2f5c", "x", "a data pack's add list"},
        {false, KILN_CONTENT_ITEMS, "dddddddd-0000-4000-8000-000000000009", "a.Nothing", "no such item", "a", "a data pack's definition"},
    };
    std::vector<FrontEndEntry> code;
    for (const auto& d : all) if (d.what.rfind(kPackFrontEnd, 0) != 0) code.push_back(d);
    auto start = [] {
        RegistryLive in = g6_live();
        in.mods = {g6_mod(in, "b", {
            {{"registry", "items"}, {"select", "x:blade"}, {"field", "maxStack"}, {"op", {{"set", 7}}}},
            {{"registry", "items"}, {"select", "a:oftheirs"}, {"field", "maxStack"}, {"op", {{"set", 9}}}},
            {{"registry", "creatures"}, {"select", "x:wolf"}, {"field", "size"}, {"op", {{"set", 4}}}},
            {{"registry", "creatures"}, {"select", "a:*"}, {"field", "level"}, {"op", {{"set", 30}}}},
            {{"registry", "buffs"}, {"select", "x:chill"}, {"field", "magnitude"}, {"op", {{"mul", 2}}}},
        }, "alter")};
        compose_into(in);
        return in;
    };
    std::vector<std::string> notes;
    RegistryLive two = start(), one = start();
    const size_t before = registry_entries_adopt(&two, code, &notes), after = registry_entries_adopt(&two, all, &notes);
    const size_t once = registry_entries_adopt(&one, all, &notes);
    g6(before == 2 && after == 6 && once == before + after,
       "the one adoption takes as many as the two: " + std::to_string(before) + " + " + std::to_string(after) + " / " + std::to_string(once));
    const std::string a = all_of(two, two.result), b = all_of(one, one.result);
    g6(a == b, "ids, numbers, entries, fields and refusals are those of the two adoptions: " + first_difference(a, b));
    g6(idof(one.ids, "items|x:blade") == parent && idof(one.ids, "items|x:blade-dddddddd") == "dddddddd-0000-4000-8000-000000000001",
       "of two definitions that want one id the code's has it");
    g6(one.result.definitions.count({"items", "x:child"}) && one.result.definitions.count({"items", "a:oftheirs"}) && one.result.definitions.count({"items", "a:bynumber"}),
       "an entry whose base is a mod's, defined before or after it, is one");
}

// The same over a whole world load: begin, packs, publish, the way it was (two adoptions) and the way it is (one).
void one_adoption_same_world() {
    const uint8_t blade[16] = {0x0b, 0x0b, 0x0b, 0x0b, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, 1}, axe[16] = {0x0b, 0x0b, 0x0b, 0x0b, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, 2};
    constexpr uint32_t kBladeAt = 0x60000, kAxeAt = 0x60400;
    auto load = [&](bool packs_follow, size_t* composed, std::vector<uint8_t>* bytes) {
        world();
        Registry& I = g_regs[KILN_CONTENT_ITEMS];
        add_entry(I, fnv1a(blade, 16), "x.Blade", kBladeAt, blade);
        add_entry(I, fnv1a(axe, 16), "x.Axe", kAxeAt, axe);
        mem<uint32_t>(kBladeAt, 3), mem<uint32_t>(kAxeAt, 4);
        uint64_t fe_gen = 1;
        std::vector<FrontEndEntry> defs = {{false, KILN_CONTENT_ITEMS, guid_text(blade), "x.Blade", guid_text(G2), "x", "NewContent.Register"}};
        g_stage_extra = [&](RegistryLive& in) {
            in.adopt = [&](RegistryLive* l) {
                std::vector<std::string> notes;
                const size_t n = registry_entries_adopt(l, defs, &notes);
                *composed += n != 0;
                return n;
            };
            in.front_end_gen = [&]() { return fe_gen; };
        };
        registry::Batch edits;
        std::vector<registry::Refusal> refused;
        std::string why;
        g6(registry::parse_batch(json{{"ir", 1}, {"mod", "y"}, {"stage", "alter"}, {"source", "code"}, {"edits", {
               {{"registry", "items"}, {"select", "x:blade"}, {"field", "maxStack"}, {"op", {{"set", 77}}}},
               {{"registry", "items"}, {"select", "x:axe"}, {"field", "maxStack"}, {"op", {{"set", 88}}}},
               {{"registry", "items"}, {"select", "game:sword_t2"}, {"field", "maxStack"}, {"op", {{"set", 5}}}},
               {{"registry", "items"}, {"select", "x:none"}, {"field", "maxStack"}, {"op", {{"set", 5}}}}}}}, registry_schema(), &edits, &refused, &why), "the edits parse: " + why);
        // the mod's own pack: its registry section edits the item its "add" list defines, and the one its code defines
        g_files["x/content/x.json"] = R"({"registry": {"alter": [{"registry": "items", "select": "x:axe", "field": "rarity", "op": "epic"},
            {"registry": "items", "select": "x:blade", "field": "rarity", "op": "rare"}]}})";
        const std::vector<PackFile> files = files_of({{"x", "x/content/x.json"}});
        stage(files, {edits});
        registry_live_world_begin(KILN_WORLD_SERVER, packs_follow);
        defs.push_back({false, KILN_CONTENT_ITEMS, guid_text(axe), "x.Axe", guid_text(G2), "x", "a data pack's definition"});
        ++fe_gen;
        apply_registry_files(files);
        g_files.erase("x/content/x.json");
        g6(at<uint32_t>(kBladeAt) == 77 && at<uint32_t>(kAxeAt) == 88 && at<uint32_t>(kBladeAt + 4) == 2 && at<uint32_t>(kAxeAt + 4) == 3,
           "both items have the other mod's edit and their own pack's in the world");
        bytes->assign(reinterpret_cast<const uint8_t*>(g_arena), reinterpret_cast<const uint8_t*>(g_arena) + sizeof g_arena);
        const std::string out = all_of(*g.in, g.in->result) + "\nstage\n" + all_of(*g.in, *g.stage_result);
        registry_live_world_stop();
        g_stage_extra = nullptr;
        return out;
    };
    size_t two = 0, one = 0;
    std::vector<uint8_t> was, is;
    const std::string a = load(false, &two, &was), b = load(true, &one, &is);
    g6(two == 2 && one == 1, "two compositions before, one now (" + std::to_string(two) + ", " + std::to_string(one) + ")");
    g6(a == b, "the world's registries are the same: " + first_difference(a, b));
    g6(was == is, "and so is every byte the game reads");
}

// What does not wait for the packs: a partial base (its adoption may read the whole base, never under the packs' lock) and a definition
// that names an entry not adopted yet. And a joined world nobody may see yet (content.cpp ready_now).
void adoption_that_does_not_wait() {
    world();
    size_t adoptions = 0;
    bool under_lock = false;
    g_stage_extra = [&](RegistryLive& in) {
        in.adopt = [&](RegistryLive* l) -> size_t {
            ++adoptions;
            under_lock = store_locked_here();
            l->ids["abilities|x:cast"] = "0b0b0b0b-0000-4000-8000-000000000009";
            return 1;
        };
    };
    stage({});
    g.in->partial_base = true;
    registry_live_world_begin(KILN_WORLD_SERVER, true);
    g6(adoptions == 1 && !g.adopt_due, "a partial base adopts at the world's begin");
    g.in->partial_base = false;
    g.in->ids.erase("abilities|x:cast");
    registry_live_world_begin(KILN_WORLD_SERVER, true);
    g6(adoptions == 1 && g.adopt_due, "a whole one waits for the packs");
    {
        std::lock_guard lock(store_mutex());
        g6(!names_unknown_entry(json{{"maxStack", 5}, {"perks", {"game:perk_a", "#guid:00"}}, {"note", "plain"}}), "values without a mod's entry wait");
        g6(names_unknown_entry(json{{"perks", {"game:perk_a", "x:leech"}}}) && names_unknown_entry(json{{"ability", "x:cast"}}), "a mod's entry nobody knows does not");
    }
    std::string why;
    Entry entry = *g_regs[KILN_CONTENT_ITEMS].get(SWORD);
    registry_live_initialize_entry(KILN_CONTENT_ITEMS, entry, "x:new", json{{"ability", "x:cast"}}, &why, &g_regs[KILN_CONTENT_ITEMS].schema);
    g6(adoptions == 2 && !g.adopt_due && !names_unknown_entry(json{{"ability", "x:cast"}}), "a definition naming one adopts first: " + why);
    g_ready_waits.store(true);
    g6(registry_live_status().world == 0 && !registry_live_build_report(), "a joined world that waits for its callbacks is none yet for the host");
    g6(registry_live_world() == 0, "nor for a stable view, which reads the composed values until then");
    g_ready_waits.store(false);
    g6(registry_live_status().world != 0, "and is one after them");
    g6(registry_live_world() == registry_live_status().world, "for a stable view too");
    registry_live_world_stop();
    g_stage_extra = nullptr;
}

// ids as registry_entries_prepare gives them (an added entry's stable GUID; a loot entry has its item's)
void prepared_ids(RegistryLive& in) {
    for (const auto& [ref, d] : in.result.definitions) {
        const std::string guid = fake_guid(ref.registry == "loot" ? "items" : ref.registry, ref.id);
        uint8_t g[16];
        guid_parse(guid, g);
        in.ids[ref.registry + "|" + ref.id] = guid, in.nums[ref.registry + "|" + ref.id] = fnv1a(g, 16);
    }
}

// review-gate-g6 F1: an added station is a station of the mod's own that a player places. Its item (one the registry adds) places a
// template of its own, a copy of what the like station's item places, whose Crafting and CraftingInteraction run and show the mod's
// workshop, and the recipes at it are listed in the like station's menu (as Kiln.Blocks' stations do, PropCompiler). Before, nothing
// placed that workshop: the item placed its like's building, which runs the game's workshop, so no station ever offered the recipes.
void stations_placed() {
    RegistryLive in = g6_live();
    {
        registry::BaseModel::Entry npc;
        npc.id = "game:npc_crafter_smith", npc.fields = {{"item", registry::Value::text("game:wood")}, {"npc", registry::Value::boolean(true)}};
        in.base.registries["stations"].push_back(std::move(npc));
        in.nums["stations|game:npc_crafter_smith"] = 0xbeef0003u;
    }
    in.mods = {g6_mod(in, "a", {
        {{"registry", "items"}, {"entry", "add"}, {"id", "a:bench_item"}, {"like", "game:bench_item"}},
        {{"registry", "items"}, {"entry", "add"}, {"id", "a:stall_item"}, {"like", "game:bench_item"}},
        {{"registry", "stations"}, {"entry", "add"}, {"id", "a:bench"}, {"like", "game:craftingstation_workbench"}, {"fields", {{"item", "a:bench_item"}}}},
        {{"registry", "stations"}, {"entry", "add"}, {"id", "a:bench2"}, {"like", "game:craftingstation_workbench"}, {"fields", {{"item", "a:bench_item"}}}},
        {{"registry", "stations"}, {"entry", "add"}, {"id", "a:stall"}, {"like", "game:npc_crafter_smith"}, {"fields", {{"item", "a:stall_item"}}}},
        {{"registry", "recipes"}, {"entry", "add"}, {"id", "a:plank"}, {"like", "game:plank_recipe"},
         {"fields", {{"inputs", json::array({{{"item", "game:wood"}, {"count", 2}}})}, {"outputs", json::array({{{"item", "game:wood"}, {"count", 1}}})}, {"station", "a:bench"}}}},
    })};
    compose_into(in);
    prepared_ids(in);
    std::string why;
    auto lower = [&](const char* reg, const char* id) {
        why.clear();
        const auto d = in.result.definitions.find({reg, id});
        return d == in.result.definitions.end() ? json() : registry_entry_definition({reg, id}, d->second, in, &why);
    };
    uint8_t g[16]{};
    guid_parse(fake_guid("stations", "a:bench"), g);
    const double workshop = fnv1a(g, 16);
    const std::string placed = fake_guid("stations.placed", "a:bench");
    json st = lower("stations", "a:bench");
    const json& p = at(st, "placed");
    g6(sv(p, "guid") == placed && sv(p, "name") == "a.bench.station" && sv(p, "base") == std::string("item:") + G6_BENCH &&
           nv(at(p, "fields"), "Crafting.workshopId") == workshop && nv(at(p, "fields"), "CraftingInteraction.workshopId") == workshop,
       "an added station's placed form is a template of its own, a copy of what its like station's item places, running and showing the mod's workshop: " +
           st.dump() + why);
    json item = lower("items", "a:bench_item");
    g6(sv(at(item, "refs"), "equipment.placedEntity") == placed, "the station's item places that template: " + item.dump() + why);
    json r = lower("recipes", "a:plank");
    g6(sv(r, "station") == "workshop:" + fake_guid("stations", "a:bench") && sv(r, "menu") == "0xbeef0001",
       "a recipe at the added station is listed in its like station's menu (a player's game gives the workshop a menu of its own like it): " + r.dump() + why);
    g6(lower("stations", "a:bench2").is_null() && why.find("places a:bench") != std::string::npos, "one item places one station: " + why);
    g6(lower("stations", "a:stall").is_null() && why.find("villager") != std::string::npos, "a villager's station is no like of a station a player places: " + why);
    {
        // a station refused at its lowering takes nothing of its item: prepare refuses it, composes again and defines the item anew
        RegistryLive p = g6_live();
        p.base.registries["stations"] = in.base.registries["stations"];
        p.nums["stations|game:npc_crafter_smith"] = 0xbeef0003u;
        p.mods = {g6_mod(p, "a", {
            {{"registry", "items"}, {"entry", "add"}, {"id", "a:stall_item"}, {"like", "game:bench_item"}},
            {{"registry", "stations"}, {"entry", "add"}, {"id", "a:stall"}, {"like", "game:npc_crafter_smith"}, {"fields", {{"item", "a:stall_item"}}}},
        })};
        compose_into(p);
        std::map<registry::EntryRef, json> defined;
        p.define_entry = [&](const auto& ref, const auto& body, auto*) { defined[ref] = body; return true; };
        p.forget_entry = [&](const auto& ref) { defined.erase(ref); };
        registry_entries_prepare(&p);
        g6(!p.result.definitions.count({"stations", "a:stall"}) && defined.count({"items", "a:stall_item"}) &&
               !at(defined[{"items", "a:stall_item"}], "refs").is_object(),
           "an item whose station is refused places what its like places: " + defined[{"items", "a:stall_item"}].dump());
    }
    auto adopted = in.result.definitions.at({"items", "a:bench_item"});
    adopted.source = "front-end:NewContent.Register";
    in.result.definitions[{"items", "a:bench_item"}] = adopted;
    g6(lower("stations", "a:bench").is_null() && why.find("no item the registry adds") != std::string::npos,
       "an older front-end's item keeps what it places: no station of the registry's: " + why);
}

// review-gate-g6 F2: an added skill node is its mod's in kiln.skills (the native slots go by mod: mods with few nodes first, then by
// mod id, so one mod's nodes never move for another's). Before, every registry node was defined with no mod: one nameless group
// of all mods' registry nodes, so a node of one mod moved when another mod added or dropped one (a save migration for its players).
void skills_owned() {
    RegistryLive in = g6_live();
    in.mods = {g6_mod(in, "a", {{{"registry", "skills"}, {"entry", "add"}, {"id", "a:node1"}, {"like", "game:skill_4475e8dd"}}})};
    compose_into(in);
    prepared_ids(in);
    std::string why;
    json n = registry_entry_definition({"skills", "a:node1"}, in.result.definitions.at({"skills", "a:node1"}), in, &why);
    g6(sv(n, "mod") == "a", "an added node names its mod for kiln.skills: " + n.dump() + why);
    const json doc = registry_skills_document(n);
    const json& nodes = at(doc, "nodes");
    g6(sv(doc, "mod") == "a" && doc.value("cache", true) == false && nodes.is_array() && nodes.size() == 1 && sv(nodes[0], "guid") == sv(n, "guid") &&
           !nodes[0].contains("registryId") && !nodes[0].contains("mod"),
       "kiln.skills is given the node as its mod's, out of its cache of code definitions (the registry defines it at every start): " + doc.dump());
}

// review-gate-g6 F3: a loot entry is its item's random loot; what it is like (where and how it drops) is no structure any save holds,
// so a mod may change it. Before, the install-wide record pinned the like item as the loot entry's structural base: a mod that
// changed it had its loot refused at every later start ("use a new Kiln id": for loot, a new item, its saved copies lost).
void loot_pin() {
    std::optional<std::string> stored;
    auto start = [&](const char* item_like, const char* loot_like) {
        RegistryLive in = g6_live();
        registry::BaseModel::Entry other;
        other.id = "game:bench_item", other.fields = {{"stack.min", registry::Value::integer(1)}, {"stack.max", registry::Value::integer(1)}};
        in.base.registries["loot"].push_back(std::move(other));
        in.ids["loot|game:bench_item"] = G6_BENCH;
        in.mods = {g6_mod(in, "a", {
            {{"registry", "items"}, {"entry", "add"}, {"id", "a:logs"}, {"like", item_like}},
            {{"registry", "loot"}, {"entry", "add"}, {"id", "a:logs"}, {"like", loot_like}},
        })};
        compose_into(in);
        in.define_entry = [](const auto&, const auto&, auto*) { return true; };
        in.forget_entry = [](const auto&) {};
        in.pin_definition = [&](const registry::EntryRef& ref, const json& body, std::string* why) {
            return registry::pin_entry(stored, ref.id.substr(0, ref.id.find(':')), ref.id, ref.registry, body.value("guid", ""), body.value("base", ""),
                                       [&](const std::string& text) { stored = text; return true; }, why);
        };
        registry_entries_prepare(&in);
        return in;
    };
    const RegistryLive first = start("game:wood", "game:wood");
    g6(first.result.definitions.count({"loot", "a:logs"}) && first.result.definitions.count({"items", "a:logs"}), "the first start pins the item and its loot");
    const RegistryLive later = start("game:wood", "game:bench_item");
    g6(later.result.definitions.count({"loot", "a:logs"}) && !refused_with(later.result, "structural game base"),
       "a later start whose loot entry is like another item keeps it: " + (later.result.refused.empty() ? std::string() : later.result.refused.front().reason));
    const RegistryLive moved = start("game:bench_item", "game:wood");
    g6(!moved.result.definitions.count({"items", "a:logs"}) && refused_with(moved.result, "structural game base"),
       "the item's own base stays pinned (its saved copies are of it)");
}
}  // namespace

// G6b: a link added between two game nodes is given to kiln.skills for the tree it builds at the start (registry_skill_links), by
// the mod of the field's last row; a link the base has, one to an added node or a node's link with itself is none of them
void skill_links_at_start() {
    RegistryLive in = g6_live();
    auto schema = std::make_shared<registry::Schema>(*in.schema);
    auto& links = schema->registries["skills"].fields["links"];
    links.read_only = false, links.ops = FieldOps::List, links.applies = Applies::Now;  // writable since G6b
    in.schema = schema;
    in.nums["skills|game:skill_00000002"] = 2u;
    registry::BaseModel::Entry third;
    third.id = "game:skill_00000002", third.fields = {{"cost", registry::Value::integer(1)}, {"kind", registry::Value::text("passive")},
                                                      {"links", registry::Value::of_list({registry::Value::text("game:skill_00000001")})}};
    in.base.registries["skills"].push_back(third);
    in.mods = {g6_mod(in, "linker", {{{"registry", "skills"}, {"select", {{"id", "game:skill_4475e8dd"}}}, {"field", "links"},
                                      {"list", {{"append", json::array({"game:skill_00000002", "game:skill_00000001"})}}}}}, "alter")};
    compose_into(in);
    const auto docs = registry_skill_links(in);
    g6(docs.size() == 1 && docs.count("linker") && docs.at("linker") == json::array({{{"from", "0x00000002"}, {"to", "0x4475e8dd"}}}),
       "the start's tree gets the one new link, from the named node to the edited one, as the mod's: " + json(docs).dump());
    std::map<std::string, json> given;
    in.define_links = [&](const std::map<std::string, json>& d) { given = d; };
    in.define_entry = [](const auto&, const auto&, auto*) { return true; };
    registry_entries_prepare(&in);
    g6(given == docs, "the start's preparation hands them over (RegistryLive::define_links)");
}

// review-gate-g6b: a start whose mods add no entry (no definitions: the stage service used to call registry_entries_prepare only
// with some) still hands kiln.skills the links its mods add between game nodes; a start with neither hands over none
void skill_links_without_entries() {
    RegistryLive in = g6_live();
    auto schema = std::make_shared<registry::Schema>(*in.schema);
    auto& links = schema->registries["skills"].fields["links"];
    links.read_only = false, links.ops = FieldOps::List, links.applies = Applies::Now;
    in.schema = schema;
    in.nums["skills|game:skill_00000002"] = 2u;
    registry::BaseModel::Entry third;
    third.id = "game:skill_00000002", third.fields = {{"cost", registry::Value::integer(1)}, {"kind", registry::Value::text("passive")}};
    in.base.registries["skills"].push_back(third);
    in.mods = {g6_mod(in, "linker", {{{"registry", "skills"}, {"select", {{"id", "game:skill_4475e8dd"}}}, {"field", "links"},
                                      {"list", {{"append", json::array({"game:skill_00000002"})}}}}}, "alter")};
    compose_into(in);
    g6(in.result.definitions.empty(), "the start adds no entry");
    std::map<std::string, json> given;
    int calls = 0;
    in.define_links = [&](const std::map<std::string, json>& d) { given = d, ++calls; };
    in.define_entry = [](const auto&, const auto&, auto*) { return true; };
    registry_entries_start(&in);
    g6(calls == 1 && given.count("linker") && given.at("linker") == json::array({{{"from", "0x00000002"}, {"to", "0x4475e8dd"}}}),
       "its links between game nodes still go to kiln.skills for the start's tree: " + json(given).dump());
    in.mods.clear();
    compose_into(in);
    given = {{"stale", json::array()}}, calls = 0;
    registry_entries_start(&in);
    g6(calls == 1 && given.empty(), "a start with neither: kiln.skills is told there are none (a mod's earlier links are taken back)");
}

// review-gate-g6b: a link a start adds is its own mod's (the row that put it in the value), not the mod of the field's last row: kiln.skills
// holds it under that mod's owner and takes it back with that mod
void skill_links_by_their_mod() {
    RegistryLive in = g6_live();
    auto schema = std::make_shared<registry::Schema>(*in.schema);
    auto& links = schema->registries["skills"].fields["links"];
    links.read_only = false, links.ops = FieldOps::List, links.applies = Applies::Now;
    in.schema = schema;
    in.nums["skills|game:skill_00000002"] = 2u;
    registry::BaseModel::Entry third;
    third.id = "game:skill_00000002", third.fields = {{"cost", registry::Value::integer(1)}, {"kind", registry::Value::text("passive")}};
    in.base.registries["skills"].push_back(third);
    in.mods = {g6_mod(in, "linker", {{{"registry", "skills"}, {"select", {{"id", "game:skill_4475e8dd"}}}, {"field", "links"},
                                      {"list", {{"append", json::array({"game:skill_00000002"})}}}}}, "alter"),
               g6_mod(in, "cutter", {{{"registry", "skills"}, {"select", {{"id", "game:skill_4475e8dd"}}}, {"field", "links"},
                                      {"list", {{"remove", json::array({"game:skill_00000001"})}}}}}, "alter")};
    compose_into(in);
    const auto docs = registry_skill_links(in);
    g6(docs.size() == 1 && docs.count("linker") && docs.at("linker") == json::array({{{"from", "0x00000002"}, {"to", "0x4475e8dd"}}}),
       "the added link is linker's, though cutter's row is the field's last: " + json(docs).dump());
}

// kiln#198: drops add. A drop table of the mod's own: a copy of the like game table, served by kiln.assets as a new
// DefaultInventoryResource under the entry's stable GUID; the registry's rows on the entry are its values.
namespace fake_assets {
struct Put { KilnOwner owner; KilnAssetKey key; std::vector<uint8_t> bytes; uint32_t flags; };
std::vector<Put> puts;
std::vector<KilnAssetKey> removed;
std::map<std::string, std::vector<uint8_t>> game;  // GUID text -> the game's table bytes
std::string text(const uint8_t g[16]) { return guid_text(g); }
KilnResult KILN_CALL read(const KilnAssetKey* key, void* buffer, size_t capacity, size_t* out_len) {
    if (key->type != kDropTableResourceType) return KILN_ERR_NOT_FOUND;
    const auto it = game.find(text(key->guid));
    if (it == game.end()) return KILN_ERR_NOT_FOUND;
    *out_len = it->second.size();
    if (capacity < it->second.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, it->second.data(), it->second.size());
    return KILN_OK;
}
KilnResult KILN_CALL put(KilnOwner owner, const KilnAssetKey* key, const void* data, size_t len, uint32_t flags) {
    puts.push_back({owner, *key, std::vector<uint8_t>(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len), flags});
    return KILN_OK;
}
KilnResult KILN_CALL remove(KilnOwner, const KilnAssetKey* key) { removed.push_back(*key); return KILN_OK; }
int32_t KILN_CALL is_new(const KilnAssetKey* key) {
    for (const Put& p : puts)
        if (std::memcmp(p.key.guid, key->guid, 16) == 0 && p.key.type == key->type) return 1;
    return 0;
}
KilnAssetsApi api() {
    KilnAssetsApi a{};
    a.header.size = sizeof a;
    a.resource_read = &read, a.resource_put = &put, a.resource_remove = &remove, a.resource_is_new = &is_new;
    return a;
}
}  // namespace fake_assets

void drop_tables() {
    constexpr const char* GENTIAN_SEEDLING = "9d99804b-6349-440c-a457-1a9f79ca31a3";  // game:t5_plant_growth_yellow_gentian_seedling_0 (RE.md 1)
    uint32_t kind = 0;
    g6(registry_entry_backend("drops", &kind) == EntryBackend::DropTable && kind == KILN_CONTENT_DROPS,
       "drops has an entry back-end: a drop table of the mod's own (kiln#198)");
    RegistryLive in = g6_live();
    auto schema = std::make_shared<registry::Schema>(*in.schema);
    auto& drops = schema->registries["drops"];
    drops.name = "drops", drops.add = true;
    drops.fields["weight"] = field("weight", FieldType::Float);  // stands for the table's stacks (the schema's entries list)
    in.schema = schema;
    registry::BaseModel::Entry table;
    table.id = "game:t5_plant_growth_yellow_gentian_seedling_0";
    table.fields = {{"weight", registry::Value::number(100)}};
    in.base.registries["drops"].push_back(table);
    in.ids["drops|game:t5_plant_growth_yellow_gentian_seedling_0"] = "9D99804B-6349-440C-A457-1A9F79CA31A3";
    in.nums["drops|game:t5_plant_growth_yellow_gentian_seedling_0"] = 0x1234u;
    in.nums["drops|game:drops_noguid"] = 0x99u;
    registry::BaseModel::Entry noguid;
    noguid.id = "game:drops_noguid";
    in.base.registries["drops"].push_back(noguid);
    in.mods = {g6_mod(in, "nightcrops", {
        {{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:lily_seedling"}, {"like", "game:t5_plant_growth_yellow_gentian_seedling_0"}},
        {{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:lily_copy"}, {"like", "nightcrops:lily_seedling"}},
        {{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:nothing"}, {"like", "game:drops_noguid"}},
    })};
    compose_into(in);
    g6(in.result.definitions.size() == 3, "the three table adds compose (" + std::to_string(in.result.definitions.size()) + ")");
    for (const auto& [ref, d] : in.result.definitions) {
        const std::string guid = fake_guid(ref.registry, ref.id);
        uint8_t g[16];
        guid_parse(guid, g);
        in.ids[ref.registry + "|" + ref.id] = guid, in.nums[ref.registry + "|" + ref.id] = fnv1a(g, 16);
    }
    std::string why;
    auto lower = [&](const char* id) {
        why.clear();
        const auto d = in.result.definitions.find({"drops", id});
        return d == in.result.definitions.end() ? json() : registry_entry_definition({"drops", id}, d->second, in, &why);
    };
    const json t = lower("nightcrops:lily_seedling");
    g6(sv(t, "guid") == fake_guid("drops", "nightcrops:lily_seedling") && sv(t, "base") == GENTIAN_SEEDLING && sv(t, "registryId") == "nightcrops:lily_seedling" &&
           sv(t, "registryKind") == "drops",
       "an added table lowers into a copy of its like game table under its stable GUID: " + t.dump() + why);
    g6(lower("nightcrops:lily_copy").is_null() && why.find("copy of a game table") != std::string::npos, "a copy of an added table is refused with its reason: " + why);
    g6(lower("nightcrops:nothing").is_null() && why.find("no table GUID") != std::string::npos, "a like without a table GUID is refused: " + why);

    // the native back-end: kiln.assets serves the copy
    fake_assets::puts.clear(), fake_assets::removed.clear(), fake_assets::game.clear();
    std::vector<uint8_t> bytes(76);
    for (size_t i = 0; i < bytes.size(); ++i) bytes[i] = static_cast<uint8_t>(i * 7 + 1);
    fake_assets::game[GENTIAN_SEEDLING] = bytes;
    const KilnAssetsApi A = fake_assets::api();
    const KilnOwner owner = 0x51;
    g6(drop_table_put(&A, owner, t, &why) && fake_assets::puts.size() == 1, "the table is put: " + why);
    if (fake_assets::puts.size() == 1) {
        const auto& p = fake_assets::puts[0];
        g6(guid_text(p.key.guid) == fake_guid("drops", "nightcrops:lily_seedling") && p.key.type == 0x3eb1bc48u && p.key.part == 0 && p.bytes == bytes &&
               p.flags == KILN_ASSET_PUT_NEW && p.owner == owner,
           "as a new keen::ecs::DefaultInventoryResource under the entry's GUID, the like table's bytes as they are, by the entry's owner");
    }
    g6(drop_table_put(&A, owner, t, &why) && fake_assets::puts.size() == 1, "the same table again (a later start) is not put again");
    g6(drop_table_served(&A, sv(t, "guid"), &why), "a served table is registered: " + why);
    KilnAssetKey game_key{}, added_key{}, template_key{};
    guid_parse(GENTIAN_SEEDLING, game_key.guid), guid_parse(sv(t, "guid"), added_key.guid), guid_parse(sv(t, "guid"), template_key.guid);
    game_key.type = added_key.type = 0x3eb1bc48u, template_key.type = 0x12345678u;
    g6(drop_table_listed(&A, game_key) && !drop_table_listed(&A, added_key) && drop_table_listed(&A, template_key),
       "the base lists the game's tables, never one served as a mod's (an earlier start's put), and leaves other types alone");
    json gone = t;
    gone["base"] = "00000000-0000-4000-8000-0000000000ff";
    gone["guid"] = fake_guid("drops", "nightcrops:other");
    g6(!drop_table_put(&A, 0x52, gone, &why) && why.find("no drop table the game has") != std::string::npos && fake_assets::puts.size() == 1,
       "a like the game has no table of is refused, nothing put: " + why);
    g6(!drop_table_served(&A, sv(gone, "guid"), &why), "a table never put is not registered: " + why);
    KilnAssetsApi none{};
    g6(!drop_table_put(&none, owner, t, &why) && why.find("kiln.assets") != std::string::npos, "without kiln.assets' resources the add is refused: " + why);
    drop_table_take_back(&A, owner);
    g6(fake_assets::removed.size() == 1 && std::memcmp(fake_assets::removed[0].guid, added_key.guid, 16) == 0,
       "a table not added in a start comes off kiln.assets");
    g6(drop_table_put(&A, owner, t, &why) && fake_assets::puts.size() == 2, "and is put again when it is added again");

    // the start: the definition goes through the adapter and pins its identity (missing content: entry_compat)
    std::map<registry::EntryRef, json> defined, pinned;
    std::optional<std::string> stored;
    in.define_entry = [&](const auto& ref, const auto& body, std::string*) { defined[ref] = body; return true; };
    in.pin_definition = [&](const auto& ref, const auto& body, std::string* why) {
        pinned[ref] = body;
        return registry::pin_entry(stored, ref.id.substr(0, ref.id.find(':')), ref.id, ref.registry, body.value("guid", ""), body.value("base", ""),
                                   [&](const std::string& text) { stored = text; return true; }, why);
    };
    registry_entries_prepare(&in);
    const registry::EntryRef lily{"drops", "nightcrops:lily_seedling"};
    g6(defined.count(lily) && sv(pinned[lily], "guid") == fake_guid("drops", "nightcrops:lily_seedling") && sv(pinned[lily], "base") == GENTIAN_SEEDLING,
       "the added table is defined and pins its GUID and its like table");
    g6(!in.result.definitions.count({"drops", "nightcrops:lily_copy"}) && refused_with(in.result, "copy of a game table") &&
           in.result.definitions.count(lily),
       "a refused table is refused alone, named; the valid one stays");

    // kiln#198: an added drop table whose GameStart edits clear/replace its initial like stacks (Entries.Clear() + AppendNew(),
    // or list clear) lowers with clearStacks=true so drop_table_put serves an empty DefaultInventoryGroupResource (preserving
    // isSelector) without carrying phantom vanilla stacks into plant immediate_loot_action harvests.
    RegistryLive in_clr = g6_live();
    auto sc_clr = std::make_shared<registry::Schema>(*in_clr.schema);
    sc_clr->registries["drops"] = registry_schema().registries.at("drops");
    in_clr.schema = sc_clr;
    auto stru = [](std::vector<std::pair<std::string, registry::Value>> kv) {
        registry::Value x;
        x.kind = registry::Value::Struct;
        std::sort(kv.begin(), kv.end(), [](auto& a, auto& b) { return a.first < b.first; });
        for (auto& [k, v] : kv) x.keys.push_back(k), x.list.push_back(v);
        return x;
    };
    registry::BaseModel::Entry base_gentian;
    base_gentian.id = "game:t5_plant_growth_yellow_gentian_seedling_0";
    base_gentian.fields["entries"] = registry::Value::of_list({
        stru({{"chance", registry::Value::number(1.0)}, {"count.max", registry::Value::integer(1)},
              {"count.min", registry::Value::integer(1)}, {"item", registry::Value::text("game:wood")},
              {"weight", registry::Value::number(100.0)}}),
    });
    in_clr.base.registries["drops"].push_back(base_gentian);
    in_clr.ids["drops|game:t5_plant_growth_yellow_gentian_seedling_0"] = GENTIAN_SEEDLING;
    in_clr.nums["drops|game:t5_plant_growth_yellow_gentian_seedling_0"] = 0x1234u;
    in_clr.mods = {
        g6_mod(in_clr, "nightcrops", json::array({
            json{{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:lily_cleared"},
                 {"like", "game:t5_plant_growth_yellow_gentian_seedling_0"},
                 {"fields", {{"entries", json::array({json{{"item", "game:bench_item"}, {"count", {{"min", 2}, {"max", 3}}}, {"chance", 1.0}}})}}}},
            json{{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:lily_empty"},
                 {"like", "game:t5_plant_growth_yellow_gentian_seedling_0"}},
            json{{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:lily_kept"},
                 {"like", "game:t5_plant_growth_yellow_gentian_seedling_0"}},
            json{{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:lily_gen1_clear"},
                 {"like", "game:t5_plant_growth_yellow_gentian_seedling_0"}},
            json{{"registry", "drops"}, {"entry", "add"}, {"id", "nightcrops:lily_addlike_chance"},
                 {"like", "game:t5_plant_growth_yellow_gentian_seedling_0"},
                 {"fields", {{"entries", json::array({json{{"item", "game:wood"}, {"count", {{"min", 1}, {"max", 1}}}, {"chance", 0.5}, {"weight", 100.0}}})}}}},
        })),
        g6_mod(in_clr, "nightcrops", json::array({
            json{{"registry", "drops"}, {"select", {{"id", "nightcrops:lily_empty"}}}, {"field", "entries"}, {"list", "clear"}},
            json{{"registry", "drops"}, {"select", {{"id", "nightcrops:lily_kept"}}}, {"field", "entries[0].chance"}, {"op", 0.5}},
        }), "alter"),
        g6_mod(in_clr, "nightcrops_gen1", json::array({
            json{{"registry", "drops"}, {"select", {{"id", "nightcrops:lily_gen1_clear"}}}, {"field", "entries"}, {"list", "clear"}},
            json{{"registry", "drops"}, {"select", {{"id", "nightcrops:lily_gen1_clear"}}}, {"field", "entries"},
                 {"list", {{"append", json::array({json{{"item", "game:bench_item"}, {"count", {{"min", 2}, {"max", 3}}}, {"chance", 1.0}}})}}}},
        }), "alter", 1),
    };
    compose_into(in_clr);
    for (const auto& [ref, d] : in_clr.result.definitions) {
        const std::string guid = fake_guid(ref.registry, ref.id);
        uint8_t g[16];
        guid_parse(guid, g);
        in_clr.ids[ref.registry + "|" + ref.id] = guid, in_clr.nums[ref.registry + "|" + ref.id] = fnv1a(g, 16);
    }
    auto lower_clr = [&](const char* id) {
        why.clear();
        const auto d = in_clr.result.definitions.find({"drops", id});
        return d == in_clr.result.definitions.end() ? json() : registry_entry_definition({"drops", id}, d->second, in_clr, &why);
    };
    const json clr_def = lower_clr("nightcrops:lily_cleared");
    const json emp_def = lower_clr("nightcrops:lily_empty");
    const json kept_def = lower_clr("nightcrops:lily_kept");
    const json gen1_clr_def = lower_clr("nightcrops:lily_gen1_clear");
    const json addlike_chance_def = lower_clr("nightcrops:lily_addlike_chance");
    g6(clr_def.value("clearStacks", false), "added table replacing copied entries sets clearStacks: " + clr_def.dump());
    g6(emp_def.value("clearStacks", false), "added table cleared at GameStart sets clearStacks: " + emp_def.dump());
    g6(!kept_def.value("clearStacks", false), "added table keeping copied stack leaves clearStacks off: " + kept_def.dump());
    g6(gen1_clr_def.value("clearStacks", false), "generation-1 mod clearing added table at GameStart sets clearStacks: " + gen1_clr_def.dump());
    g6(!addlike_chance_def.value("clearStacks", false), "AddLike modifying only chance (whole-list set keeping base prefix) leaves clearStacks off: " + addlike_chance_def.dump());
    auto* saved_ts = g_registry_type_size;
    auto* saved_fo = g_registry_field_offset;
    g_registry_type_size = [](const char* q) -> uint32_t {
        if (std::string(q) == "keen::ecs::DefaultInventoryResource") return 36u;
        return std::string(q) == "keen::KnowledgeQueryData" ? 12u : 0u;
    };
    g_registry_field_offset = [](const char* q, const char* f) -> int64_t {
        const std::string t(q), m(f);
        if (t == "keen::ecs::DefaultInventoryResource" && m == "rootGroup") return 0;
        if (t == "keen::ecs::DefaultInventoryGroupResource" && m == "isSelector") return 0;
        return -1;
    };
    fake_assets::puts.clear();
    fake_assets::game[GENTIAN_SEEDLING] = bytes;
    fake_assets::game[GENTIAN_SEEDLING][0] = 0x01;  // isSelector byte preserved when clearing stacks
    g6(drop_table_put(&A, 0x61, clr_def, &why), "put cleared table: " + why);
    g6(drop_table_put(&A, 0x62, emp_def, &why), "put empty cleared table: " + why);
    g6(drop_table_put(&A, 0x63, kept_def, &why), "put kept table: " + why);
    g_registry_type_size = saved_ts;
    g_registry_field_offset = saved_fo;
    if (fake_assets::puts.size() == 3) {
        const auto& b0 = fake_assets::puts[0].bytes;
        const auto& b1 = fake_assets::puts[1].bytes;
        const auto& b2 = fake_assets::puts[2].bytes;
        bool z0 = b0.size() == 36 && std::all_of(b0.begin() + 4, b0.end(), [](uint8_t x) { return x == 0; });
        bool z1 = b1.size() == 36 && std::all_of(b1.begin() + 4, b1.end(), [](uint8_t x) { return x == 0; });
        g6(z0 && b0[0] == 0x01, "cleared added table puts 36-byte stack-free DefaultInventoryResource preserving isSelector");
        g6(z1 && b1[0] == 0x01, "empty cleared added table puts 36-byte stack-free DefaultInventoryResource preserving isSelector");
        g6(b2 == fake_assets::game[GENTIAN_SEEDLING], "kept added table still puts copied like table bytes verbatim");
    } else {
        g6(false, "expected 3 puts for clear/empty/kept tables, got " + std::to_string(fake_assets::puts.size()));
    }
}

int main() {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    {
        std::vector<std::string> errors;
        g_regmap = std::make_shared<registry::map::RegMap>();
        if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errors)) g_regmap.reset();
    }
    lowering();
    texts_lowering();
    guarding();
    preparing();
    adopting();
    storage_adoption();
    following();
    world_adoption();
    one_adoption();
    adopt_during_live_change();
    adopt_after_reload();
    one_adoption_gives_what_two_gave();
    one_adoption_same_world();
    adoption_that_does_not_wait();
    stations_placed();
    skills_owned();
    loot_pin();
    skill_links_at_start();
    skill_links_without_entries();
    skill_links_by_their_mod();
    drop_tables();
    std::printf("registry-entries-g6-test: %d checks, %d failed\n", g6_checks, g6_failures);
    return g6_failures ? 1 : 0;
}
