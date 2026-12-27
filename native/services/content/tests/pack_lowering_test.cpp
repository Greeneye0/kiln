// SPDX-License-Identifier: MIT
// Host test (the Gate, lane G4; DESIGN 3.2): a data pack of a mod built for the Gate is that mod's registry edits
// (pack_lowering.h). The lowering of each section and value form (what becomes a raw path, a typed field, a list edit, and what
// stays a data pack rule with its reason), the IR it gives read back by the registry's own reader against the generated schema
// (no edit refused), the rest of the document byte for byte what the old path applies, and the edits composed with the stage's
// rules: the mod's rows are generation-1 Registry rows of the mod, on the Kiln field a member maps one to one (the raw cover) or
// on the member's own raw chain, stacking on the value beneath (an older mod's pack), whatever the load order.
#include <cmath>
#include <cstdio>
#include <string>

#include "../pack_lowering.h"
#include "../registry/compose.h"
#include "../registry/schema_ir.h"

using namespace kc;
using ojson = nlohmann::ordered_json;
using json = nlohmann::json;

static int g_fail = 0, g_pass = 0;
#define CHECK(cond, what)                                              \
    do {                                                               \
        if (cond) ++g_pass;                                            \
        else {                                                         \
            ++g_fail;                                                  \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, what);  \
        }                                                              \
    } while (0)

static packlow::Lowered low(const char* text, const std::string& mod = "gatemod") {
    return packlow::lower(ojson::parse(text), mod, "1.0.0", "content/" + mod + ".json");
}
static const json& edit(const packlow::Lowered& L, size_t i) {
    static const json none;
    return L.ir.is_object() && i < L.ir["edits"].size() ? L.ir["edits"][i] : none;
}
static bool kept_has(const packlow::Lowered& L, const std::string& part) {
    for (const std::string& k : L.kept)
        if (k.find(part) != std::string::npos) return true;
    return false;
}
// the IR as the registry reads it (the generated schema): every edit taken
static size_t accepted(const packlow::Lowered& L, std::string* first_refusal = nullptr) {
    if (L.ir.is_null()) return 0;
    static const registry::Schema schema = registry::generated_schema();
    registry::Batch b;
    std::vector<registry::Refusal> refused;
    std::string err;
    if (!registry::parse_batch(L.ir, schema, &b, &refused, &err)) {
        if (first_refusal) *first_refusal = err;
        return 0;
    }
    if (!refused.empty() && first_refusal) *first_refusal = "#" + std::to_string(refused[0].n) + ": " + refused[0].reason;
    return refused.empty() ? b.edits.size() : 0;
}

static void items_and_kept() {
    // BigStacks' rule: a member path one to one, an op, a glob of debug names
    {
        const auto L = low(R"({"format": 1, "items": {"Material_*": {"maxStackSize": {"mul": 4, "max": 9999, "raiseOnly": true}}}})");
        CHECK(L.edits == 1 && edit(L, 0)["registry"] == "items" && edit(L, 0)["select"]["id"] == "Material_*", "items: one edit of the items registry, the selector as written");
        CHECK(edit(L, 0)["raw"]["maxStackSize"] == json({{"mul", 4.0}, {"max", 9999.0}, {"raiseOnly", true}}), "the member path is a raw path, its op as written");
        CHECK(L.ir["mod"] == "gatemod" && L.ir["stage"] == "alter" && L.ir["source"] == "content/gatemod.json", "the mod's own alter batch, named by its file");
        CHECK(!L.rest.contains("items") && L.rest["format"] == 1 && L.kept.empty(), "nothing of it stays for the old path");
        std::string why;
        CHECK(accepted(L, &why) == 1, ("the registry's reader takes it: " + why).c_str());
    }
    // the forms with no registry form stay rules of the old path, each with its reason; the rest of a rule goes
    {
        const auto L = low(R"({"items": {
            "0x1234abcd": {"maxStackSize": 5},
            "4711": {"maxStackSize": 6},
            "Wood": {"@where": {"maxStackSize": ">=1"}, "maxStackSize": 7},
            "add": [{"id": "x"}],
            "Stone": {"@refs": true, "icon": "item:Wood", "visualModel": "item:Wood", "uiTag": "2f4b6c00-1111-2222-3333-444455556666",
                      "flags": ["A", "B"], "rarity": {"reset": true}, "list[*].x": 1, "odd": {"x": 1}, "maxStackSize": 8, "rarityLevel": "Epic"},
            "Odd Name": {"maxStackSize": 9}},
            "drops": {"*": {"count": {"mul": 2}}},
            "templates": {"T_*": {"a.b": 1}},
            "options": {"stackGuard": true}})");
        CHECK(L.edits == 2, "two values become edits (Stone's maxStackSize and its enum name)");
        CHECK(edit(L, 0)["select"]["id"] == "Stone" && edit(L, 0)["raw"]["maxStackSize"] == 8 && edit(L, 1)["raw"]["rarityLevel"] == "Epic",
              "Stone's plain values: an integer and a name");
        CHECK(kept_has(L, "items 0x1234abcd: stays a data pack rule") && kept_has(L, "items 4711:") && kept_has(L, "game's number"),
              "a selector by the game's number stays, and says why");
        CHECK(kept_has(L, "items Wood:") && kept_has(L, "@where names the game's members"), "an @where rule stays whole");
        CHECK(kept_has(L, "items add:") && kept_has(L, "definition"), "new entries stay (the registry's add is G6's)");
        CHECK(kept_has(L, "items Stone.icon:") && kept_has(L, "items Stone.visualModel:") && kept_has(L, "items Stone.uiTag:"), "references stay (kitbash)");
        CHECK(kept_has(L, "items Stone.flags:") && kept_has(L, "items Stone.rarity:") && kept_has(L, "items Stone.list[*].x:") && kept_has(L, "items Stone.odd:"),
              "a list, a reset, a \"*\" path and an object that is no op stay");
        CHECK(kept_has(L, "items Odd Name:") && kept_has(L, "drops: stays") && kept_has(L, "templates: stays"), "a name a Kiln id cannot be, the drops and templates sections stay");
        const ojson& r = L.rest["items"];
        CHECK(r.contains("0x1234abcd") && r.contains("4711") && r.contains("Wood") && r["Wood"].contains("@where") && r.contains("add") && r.contains("Odd Name"),
              "the rules that stay are in the rest as written");
        CHECK(r["Stone"].contains("@refs") && r["Stone"].contains("icon") && !r["Stone"].contains("maxStackSize") && !r["Stone"].contains("rarityLevel"),
              "Stone keeps its @refs with the keys that stay, without the ones that became edits");
        CHECK(L.rest["drops"] == ojson::parse(R"({"*": {"count": {"mul": 2}}})") && L.rest["templates"].contains("T_*") && L.rest["options"]["stackGuard"] == true,
              "the sections it does not read pass through untouched");
        std::string why;
        CHECK(accepted(L, &why) == 2, ("the registry's reader takes them: " + why).c_str());
    }
    // a document of nothing it reads: the rest is the document byte for byte, no IR (also what a mod built before the Gate never meets)
    {
        const char* text = R"({"format": 1, "drops": {"T": {"chance": 0.5}}, "registry": {"alter": []}, "gearRules": {"socketChance": [0, 0, 0, 0, 1]}, "comment": "x"})";
        const auto L = low(text);
        CHECK(L.ir.is_null() && L.edits == 0 && L.rest.dump() == ojson::parse(text).dump(), "no IR, and the rest is the document as it was");
    }
    // the lowering is a function of the text: the same IR every time (the section's hash at the start and at each world's load)
    {
        const char* text = R"({"items": {"B": {"maxStackSize": 2}, "A": {"maxStackSize": 1}}, "loot": {"A": {"stackSizeMin": 1}}})";
        CHECK(low(text).ir.dump() == low(text).ir.dump(), "the same text gives the same IR");
        CHECK(edit(low(text), 0)["select"]["id"] == "B" && edit(low(text), 1)["select"]["id"] == "A", "rules keep the file's order (a later rule wins, as in the pack)");
    }
}

static void gear_recipes_others() {
    {
        const auto L = low(R"({"gear": {"Sword_*": {"power": 30, "speed": {"mul": 1.1}, "levels": [5, 7], "armor": {"fog": 12, "physical": 30},
            "damage": {"fire": 0.5}, "rarity": "Epic", "rolled": false, "socket": true, "maxStack": 1, "block": 0.5, "staminaCost": 4,
            "perks": ["P"], "recipe": {"inputs": {"mul": 2}}, "durabilityMod": 1.5}}})");
        auto field = [&](const std::string& f) -> json {
            for (const json& e : L.ir["edits"])
                if (e.value("field", "") == f) return e["op"];
            return json();
        };
        CHECK(field("power") == 30 && field("speed") == json({{"mul", 1.1}}) && field("levels.min") == 5 && field("levels.max") == 7,
              "gear: power, speed and levels are the items registry's typed fields");
        CHECK(field("armor.shroud") == 12 && field("armor.physical") == 30 && field("damage.fire") == 0.5, "armour and damage kinds (fog is shroud)");
        CHECK(field("rarity") == "epic" && field("rolled") == false && field("socket") == true && field("maxStack") == 1 && field("block") == 0.5 &&
              field("staminaCost") == 4, "rarity by its Kiln name, the flags and numbers");
        bool raw = false;
        for (const json& e : L.ir["edits"]) raw = raw || (e.contains("raw") && e["raw"].contains("durabilityMod"));
        CHECK(raw, "a gear rule's own item path is a raw path, as in items");
        CHECK(kept_has(L, "gear Sword_*.perks:") && kept_has(L, "gear Sword_*.recipe:") && L.rest["gear"]["Sword_*"].contains("perks") &&
              L.rest["gear"]["Sword_*"].contains("recipe") && !L.rest["gear"]["Sword_*"].contains("power"), "perks and the recipe part stay for the old path");
        std::string why;
        CHECK(accepted(L, &why) == L.edits && L.edits == 14, ("the registry's reader takes all 14: " + why).c_str());
    }
    {
        const auto L = low(R"({"recipes": {"Planks": {"craftingDuration": 5, "inputs": [{"item": "Material_T1_Wood_Logs", "count": 3}, {"item": "mymod:nail"}],
                                                       "outputs": {"mul": 2, "max": 99999}},
                                            "Bench": {"inputs": [{"category": "0x10", "count": 2}]}}})");
        CHECK(edit(L, 0)["raw"]["craftingDuration"] == 5, "a recipe's member path is a raw path");
        CHECK(edit(L, 1)["field"] == "inputs" && edit(L, 1)["list"]["replace"] ==
                  json::parse(R"([{"item": "game:material_t1_wood_logs", "count": 3}, {"item": "mymod:nail", "count": 1}])"),
              "a list of inputs replaces the registry's list, item names as Kiln ids, a count of 1 when none");
        CHECK(edit(L, 2)["field"] == "outputs[*].count" && edit(L, 2)["op"] == json({{"mul", 2.0}, {"min", 1.0}, {"max", 65535.0}}),
              "a list's op scales every element's count, clamped to 1..65535 as the pack clamps it");
        CHECK(kept_has(L, "recipes Bench.inputs:") && kept_has(L, "category") && L.rest["recipes"]["Bench"].contains("inputs") && !L.rest["recipes"].contains("Planks"),
              "an input by category number stays");
        std::string why;
        CHECK(accepted(L, &why) == 3, ("the registry's reader takes them: " + why).c_str());
    }
    {
        const auto L = low(R"({"loot": {"Material_*": {"stackSizeMax": {"mul": 2}}}, "itemdata": {"Ring_A": {"impactValues.ManaCost": 3}},
                               "perks": {"Perk_A": {"value": 2}}, "arsenals": {"Ars_A": {"attacks[0].cooldown": 1.5}}, "buffs": {"B": {"x": 1}}, "skills": {"S": {"x": 1}}})");
        CHECK(edit(L, 0)["registry"] == "loot" && edit(L, 1)["registry"] == "items" && edit(L, 2)["registry"] == "perks" && edit(L, 3)["registry"] == "arsenals",
              "loot, itemdata, perks and arsenals rules are raw edits of their registries");
        CHECK(kept_has(L, "buffs: stays") && kept_has(L, "skills: stays") && L.rest.contains("buffs") && L.rest.contains("skills"),
              "buffs and skills (registries without a raw tier) stay");
        std::string why;
        CHECK(accepted(L, &why) == 4, ("the registry's reader takes them: " + why).c_str());
    }
    CHECK(packlow::kiln_id_of("Material_T1_Wood_Logs") == "game:material_t1_wood_logs" && packlow::kiln_id_of("MyMod:Nail") == "mymod:nail",
          "an item name is the Kiln id the stage reads it as (D3)");
}

// The lowered edits composed with the stage's rules over a base: generation-1 rows of the mod, stacking on what is beneath.
static void composed() {
    using namespace kc::registry;
    Schema s;
    RegistrySpec items;
    items.name = "items";
    items.raw = true;
    FieldSpec ms;
    ms.name = "maxStack", ms.type = FieldType::Int, ms.min = 1, ms.max = 65535, ms.applies = Applies::WorldLoad;
    items.fields[ms.name] = ms;
    s.registries["items"] = items;
    const std::string logs = "game:material_t1_wood_logs";
    BaseModel b;
    BaseModel::Entry e;
    e.id = logs;
    e.fields["maxStack"] = Value::integer(250);
    b.registries["items"] = {e};
    b.raw_cover["items"]["maxStackSize"] = {"maxStack", false};
    b.raw = [](const std::string&, const std::string&, const std::string& key, std::string* why) -> std::optional<RawMember> {
        if (key != "durabilitymod") return *why = "no such member", std::nullopt;
        RawMember m;
        m.spec.name = "durabilityMod", m.spec.type = FieldType::Float, m.spec.applies = Applies::WorldLoad;
        m.value = Value::number(1.0);
        return m;
    };
    auto batch_of = [&](const char* text, const std::string& mod) {
        const auto L = low(text, mod);
        Batch out;
        std::vector<Refusal> r;
        std::string err;
        parse_batch(L.ir, s, &out, &r, &err);
        return out;
    };
    auto old_pack = [&](const std::string& mod, Op op) {
        OldWrite w;
        w.kind = WriterKind::OldPack;
        w.mod = mod, w.who = mod + ": content/" + mod + ".json";
        w.field = {"items", logs, "maxStack"};
        w.op = op;
        return w;
    };
    Op x4;
    x4.mul = 4, x4.max = 9999, x4.raise_only = true;
    Op set2000;
    set2000.set = true, set2000.value = Value::integer(2000);
    const char* bigstacks = R"({"items": {"Material_*": {"maxStackSize": {"mul": 4, "max": 9999, "raiseOnly": true}, "durabilityMod": {"mul": 2}}}})";
    // BigStacks rebuilt for the Gate over an older mod's pack of 2000: 2000 x 4 (DESIGN 3.4), its row the mod's, generation 1
    {
        ModInput m;
        m.id = "bigstacks", m.generation = 1, m.batches = {batch_of(bigstacks, "bigstacks")};
        const Result r = compose(s, b, {old_pack("registry-mixed-test", set2000)}, {m});
        const auto it = r.fields.find({"items", logs, "maxStack"});
        CHECK(it != r.fields.end() && it->second.result.as_double() == 8000, "a generation-1 pack's x4 stacks on the older pack's 2000: 8000");
        const ChainRow* last = it == r.fields.end() || it->second.chain.empty() ? nullptr : &it->second.chain.back();
        CHECK(last && last->kind == WriterKind::Registry && last->mod == "bigstacks" && last->generation == 1 && last->source == "content/bigstacks.json",
              "its row is a Registry row of the mod, generation 1, named by its file");
        CHECK(last && last->raw == "maxStackSize", "on the Kiln field the member maps one to one (the raw cover), the path it wrote kept");
        const auto raw = r.fields.find({"items", logs, "raw:durabilitymod"});
        CHECK(raw != r.fields.end() && raw->second.result.as_double() == 2.0 && !raw->second.chain.empty() && raw->second.chain.back().generation == 1,
              "a member no Kiln field covers is the raw fallback: its own chain, resolved on this build");
        CHECK(r.refused.empty(), "nothing refused");
    }
    // an older BigStacks (its pack, game-value base) under a generation-1 pack of 2000: 2000, whatever the load order
    {
        ModInput m;
        m.id = "newpack", m.generation = 1, m.batches = {batch_of(R"({"items": {"Material_T1_Wood_Logs": {"maxStackSize": 2000}}})", "newpack")};
        const Result r = compose(s, b, {old_pack("bigstacks", x4)}, {m});
        CHECK(r.fields.at({"items", logs, "maxStack"}).result.as_double() == 2000, "a generation-1 pack's value lies above an older mod's pack: 2000");
    }
    // a member that does not resolve on this build is refused for that entry, loudly, never written blind
    {
        ModInput m;
        m.id = "gatemod", m.generation = 1, m.batches = {batch_of(R"({"items": {"Material_T1_Wood_Logs": {"noSuchMember": 3}}})", "gatemod")};
        const Result r = compose(s, b, {}, {m});
        CHECK(r.refused.size() == 1 && r.refused[0].mod == "gatemod" && r.refused[0].reason.find("does not resolve") != std::string::npos,
              "an unresolved raw path is refused for its entry, with the reason");
    }
}

// Review of G4: the buffs and skills sections of a Gate mod's pack are their registries' edits too. Those registries take no raw path,
// so a member is the Kiln field it is one to one (FieldOf: registry_one_to_one over the stage's regmap; a fake here), a buff or
// skill node by its 0x id (or a decimal one) is its Kiln id game:buff_<8 hex> / game:skill_<8 hex>, and what has no such form
// stays a rule with its reason (an "item:<ability>" node, a member no Kiln field is, a new entry).
static void buffs_and_skills() {
    const packlow::FieldOf fake = [](const std::string& reg, const std::string& path, const json& v, std::string* field, json* kiln, std::string* why) {
        if (reg == "buffs" && path == "defaultLifeTime") return *field = "duration", *kiln = v, true;
        if (reg == "buffs" && path == "applyType") {
            if (!v.is_string()) return *why = "buffs.stacking takes a name", false;
            if (v == "Replace") return *field = "stacking", *kiln = "replace", true;
            return *why = "no such name", false;
        }
        if (reg == "skills" && path == "costs") return *field = "cost", *kiln = v, true;
        return *why = "no Kiln field of " + reg + " is the member " + path + " one to one on this game build", false;
    };
    const char* text = R"({"buffs": {"0xCDBE9C80": {"defaultLifeTime": {"mul": 2}, "applyType": "Replace", "slot": "Debuff"},
                                      "buff_00000001": {"defaultLifeTime": 5},
                                      "add": [{"guid": "c7a1e5d2-49b6-4f80-a3d1-2e6b9f0c4a58", "name": "Kiln_Sample", "base": "0x5f425faf"}]},
                           "skills": {"0x4475e8dd": {"costs": 0}, "item:Ability_DoubleJump": {"costs": 1}, "17": {"costs": 3}}})";
    const auto L = packlow::lower(ojson::parse(text), "gatemod", "1.0.0", "content/gatemod.json", fake);
    CHECK(L.edits == 5, ("five values become edits: " + L.ir.dump()).c_str());
    bool dur = false, stack = false, named = false, cost = false, dec = false;
    for (size_t i = 0; i < L.edits; ++i) {
        const json& e = edit(L, i);
        dur = dur || (e["registry"] == "buffs" && e["select"]["id"] == "game:buff_cdbe9c80" && e["field"] == "duration" && e["op"] == json({{"mul", 2.0}}));
        stack = stack || (e["select"]["id"] == "game:buff_cdbe9c80" && e["field"] == "stacking" && e["op"] == "replace");
        named = named || (e["select"]["id"] == "buff_00000001" && e["field"] == "duration" && e["op"] == 5);
        cost = cost || (e["registry"] == "skills" && e["select"]["id"] == "game:skill_4475e8dd" && e["field"] == "cost" && e["op"] == 0);
        dec = dec || (e["select"]["id"] == "game:skill_00000011" && e["op"] == 3);
    }
    CHECK(dur && stack && named && cost && dec, "a buff by its 0x id (its Kiln id), its name, a skill node by 0x and decimal ids: each member its field");
    CHECK(kept_has(L, "buffs 0xCDBE9C80.slot: stays") && kept_has(L, "skills item:Ability_DoubleJump: stays") && kept_has(L, "buffs add: stays"),
          "a member no Kiln field is one to one, a node named by its ability item, a new buff: each stays, named");
    CHECK(L.rest["buffs"] == ojson::parse(R"({"0xCDBE9C80": {"slot": "Debuff"}, "add": [{"guid": "c7a1e5d2-49b6-4f80-a3d1-2e6b9f0c4a58", "name": "Kiln_Sample", "base": "0x5f425faf"}]})") &&
              L.rest["skills"] == ojson::parse(R"({"item:Ability_DoubleJump": {"costs": 1}})"),
          ("the old path applies only what stays: " + L.rest.dump()).c_str());
    std::string why;
    CHECK(accepted(L, &why) == 5, ("the registry's reader takes every edit: " + why).c_str());
    // without the stage's regmap (no registry this start): the sections stay whole, said
    const auto none = packlow::lower(ojson::parse(text), "gatemod", "1.0.0", "content/gatemod.json");
    CHECK(none.edits == 0 && kept_has(none, "buffs: stays") && kept_has(none, "skills: stays") && none.rest == ojson::parse(text),
          "no FieldOf: buffs and skills stay rules, named");
    // templates and sequences name the registry form to use
    const auto t = low(R"({"templates": {"T": {"a.b": 1}}, "sequences": {"S": {"length": 2}}})");
    CHECK(kept_has(t, "templates: stays") && kept_has(t, "add with \"like\"") && kept_has(t, "Advanced tier's raw entry") && kept_has(t, "sequences: stays"),
          "templates and sequences: the registry's add with like (new ones), the Advanced tier's raw entry (members)");
}

// Review of G4 (its lab C, again on the review's head: a 25.8 s whole base decode for gate-pack-test's one rule): a raw path makes
// the stage read the whole base (a raw member is resolved per entry), so a member a Kiln field is one to one on this build
// (FieldOf, the stage's regmap) is lowered to that field's edit, as the raw cover would make it at compose: the start then
// reads only items.maxStack (a data-only start). Without FieldOf (a host without the stage's regmap) it stays the raw path.
static void one_to_one_members_are_fields() {
    const packlow::FieldOf fake = [](const std::string& reg, const std::string& path, const json& v, std::string* field, json* kiln, std::string* why) {
        if (reg == "items" && path == "maxStackSize") return *field = "maxStack", *kiln = v, true;
        return *why = "no Kiln field of " + reg + " is the member " + path + " one to one", false;
    };
    const char* text = R"({"items": {"Material_T1_Wood_Logs": {"maxStackSize": {"mul": 2}, "damageSetup.dmgMod": 1.5}}})";
    const auto L = packlow::lower(ojson::parse(text), "gatemod", "1.0.0", "content/gatemod.json", fake);
    CHECK(L.edits == 2 && edit(L, 0).value("field", json()) == "maxStack" && edit(L, 0).value("op", json()) == json({{"mul", 2.0}}) &&
              !edit(L, 0).contains("raw"),
          ("a one-to-one member is its field's edit: " + L.ir.dump()).c_str());
    CHECK(edit(L, 1).value("raw", json::object()).value("damageSetup.dmgMod", json()) == 1.5, "any other member stays its raw path");
    std::string why;
    CHECK(accepted(L, &why) == 2, ("the registry's reader takes both: " + why).c_str());
}


// pack-own-items (32.11, found with Flamebound Ledger 0.8.x): a Gate mod's rule naming its OWN added item. The stage reads a debug
// name as game:<lower case>, and the item is a registry entry only from each world's begin (adopted as <mod>:<name>), so a lowered
// edit was refused for every value ("no entry game:kiln-storage-terminal.flamebound-ledger in items") and the old path had lost
// the rule: the Ledger's placement collider and jolt hash never applied. Such a rule stays a data pack rule of the old path, named.
static const char* const kLedger = R"({"format": 1,
    "templates": {"add": [{"guid": "31608ff9-34ff-5999-b35b-61d0db83b609", "name": "kiln-storage-terminal.flamebound-ledger.prop",
                           "base": "item:Prop_Storage_24_T1_Box", "fields": {"InventorySetup.genericSlotCount": 1}}]},
    "items": {"add": [{"guid": "67bc03c8-e4dd-5dc6-817c-9f4847ff481a", "name": "kiln-storage-terminal.flamebound-ledger", "base": "Prop_Storage_24_T1_Box",
                       "fields": {"equipment.buildZoneRequired": true, "equipment.placementAABBmax.y": 0.688}},
                      {"guid": "36ec7667-756c-5058-9a0c-9f3130a36d24", "name": "kiln-storage-terminal.ledger-page", "base": "Material_T4_Paper"}]},
    "itemdata": {"kiln-storage-terminal.flamebound-ledger": {
        "equipment.placementColliders[0].dataArray[0].offset.x": 0,
        "equipment.placementColliders[0].dataArray[0].shape.halfSize.x": 0.438,
        "equipment.placementColliders[0].dataArray[0].offset.y": 0.347,
        "equipment.placementColliders[0].dataArray[0].shape.halfSize.y": 0.341,
        "equipment.placementColliders[0].dataArray[0].offset.z": 0.03,
        "equipment.placementColliders[0].dataArray[0].shape.halfSize.z": 0.308,
        "equipment.placementColliders[0].joltObjects[0].hash": 3894202687}},
    "recipes": {"add": [{"guid": "641cf44f-668f-57e5-a39a-1a0eddc6ff2a", "name": "kiln-storage-terminal.flamebound-ledger.recipe", "station": "0xc86873f9",
                         "inputs": [{"item": "Material_T4_Paper", "count": 6}], "outputs": [{"item": "kiln-storage-terminal.flamebound-ledger", "count": 1}]}]}})";

static bool selects(const packlow::Lowered& L, const std::string& id) {
    if (!L.ir.is_object()) return false;
    for (const json& e : L.ir["edits"])
        if (e["select"]["id"] == id) return true;
    return false;
}

static void own_added_entries() {
    const std::string mod = "kiln-storage-terminal";
    const ojson doc = ojson::parse(kLedger);
    // the Ledger's own pack, as 0.8.1 ships it
    {
        const auto L = packlow::lower(doc, mod, "0.8.1", "content/ledger.json");
        CHECK(L.edits == 0 && L.ir.is_null(), ("no registry edit names the Ledger by its debug name (game:<lower case> is no entry): " + L.ir.dump()).c_str());
        CHECK(kept_has(L, "itemdata kiln-storage-terminal.flamebound-ledger: stays a data pack rule") &&
                  kept_has(L, "kiln-storage-terminal's own added item (\"kiln-storage-terminal.flamebound-ledger\")"),
              "the rule stays a data pack rule of the old path, named in the report with why");
        CHECK(L.rest.value("itemdata", ojson()) == doc["itemdata"] && L.rest.value("items", ojson()) == doc["items"] && L.rest.value("recipes", ojson()) == doc["recipes"] &&
                  L.rest.value("templates", ojson()) == doc["templates"],
              "the old path applies the whole rule, all 7 values, beside the adds");
    }
    // any case, the other own sections, and a glob inside the mod's own names
    {
        ojson d = doc;
        d["itemdata"] = ojson::parse(R"({"Kiln-Storage-Terminal.Flamebound-Ledger": {"equipment.placementAABBmin.y": 0.006}})");
        d["items"]["kiln-storage-terminal.ledger-page"] = ojson::parse(R"({"maxStackSize": 50})");
        d["gear"] = ojson::parse(R"({"kiln-storage-terminal.ledger-page": {"maxStack": 50}})");
        d["loot"] = ojson::parse(R"({"kiln-storage-terminal.ledger-page": {"stackSizeMax": 3}})");
        d["recipes"]["kiln-storage-terminal.flamebound-ledger.recipe"] = ojson::parse(R"({"craftingDuration": 3})");
        d["recipes"]["Some_Game_Recipe"] = ojson::parse(R"({"craftingDuration": 4, "outputs": [{"item": "kiln-storage-terminal.ledger-page", "count": 2}]})");
        d["perks"] = ojson::parse(R"({"kiln-storage-terminal.*": {"value": 2}})");
        d["arsenals"] = ojson::parse(R"({"kiln-storage-terminal.ledger-*": {"x": 1}, "add": [{"name": "kiln-storage-terminal.ledger-arsenal"}]})");
        const auto L = packlow::lower(d, mod, "0.8.1", "content/ledger.json");
        CHECK(kept_has(L, "itemdata Kiln-Storage-Terminal.Flamebound-Ledger: stays") && kept_has(L, "items kiln-storage-terminal.ledger-page: stays") &&
                  kept_has(L, "gear kiln-storage-terminal.ledger-page: stays") && kept_has(L, "loot kiln-storage-terminal.ledger-page: stays") &&
                  kept_has(L, "recipes kiln-storage-terminal.flamebound-ledger.recipe: stays") && kept_has(L, "own added recipe"),
              "any case; items, gear, loot (an item's) and an own recipe stay, named");
        CHECK(kept_has(L, "recipes Some_Game_Recipe.outputs: stays") && kept_has(L, "own added item (\"kiln-storage-terminal.ledger-page\")") &&
                  L.rest.value("recipes", ojson::object()).value("Some_Game_Recipe", ojson()) == ojson::parse(R"({"outputs": [{"item": "kiln-storage-terminal.ledger-page", "count": 2}]})"),
              "a game recipe's list naming an own added item stays (its Kiln id would be game:<lower case>)");
        CHECK(kept_has(L, "arsenals kiln-storage-terminal.ledger-*: stays") && !kept_has(L, "perks kiln-storage-terminal.*: stays"),
              "a glob inside the mod's names that matches an own entry of the registry stays; one that matches none is lowered as before");
        CHECK(L.edits == 2 && selects(L, "Some_Game_Recipe") && selects(L, "kiln-storage-terminal.*"),
              ("only the game recipe's own member and the perks glob become edits: " + L.ir.dump()).c_str());
        std::string why;
        CHECK(accepted(L, &why) == 2, ("the registry's reader takes them: " + why).c_str());
    }
    // never a game entry: a game name, a game glob, and "*" (they may match the mod's items on the old path; the registry's band is theirs)
    {
        ojson d = doc;
        d["itemdata"] = ojson::parse(R"({"Prop_Storage_24_T1_Box": {"equipment.buildZoneRequired": true}, "*": {"x": 1}, "Prop_*": {"y": 2},
                                         "kiln-storage-terminal:flamebound-ledger": {"z": 3}})");
        const auto L = packlow::lower(d, mod, "0.8.1", "content/ledger.json");
        CHECK(L.edits == 4 && selects(L, "Prop_Storage_24_T1_Box") && selects(L, "*") && selects(L, "Prop_*") && selects(L, "kiln-storage-terminal:flamebound-ledger") &&
                  !L.rest.contains("itemdata"),
              ("a game entry, a game glob, \"*\" and a Kiln id selector are lowered as before: " + L.ir.dump()).c_str());
    }
    // An add name outside the mod's namespace must not move an existing game selector to the old band.
    {
        const ojson d = ojson::parse(R"({"items": {"add": [{"name": "Material_T1_Wood_Logs"}, {"name": "gatemod.Thing"}],
                                      "Material_T1_Wood_Logs": {"maxStackSize": 25}, "Gatemod.Thing": {"maxStackSize": 9},
                                      "gatemod.Th?ng": {"maxStackSize": 8}},
                                       "recipes": {"Game_Recipe": {"inputs": [{"item": "Material_T1_Wood_Logs", "count": 2}],
                                                                      "outputs": [{"item": "Gatemod.Thing", "count": 1}]}}})");
        const auto L = packlow::lower(d, "gatemod", "1.0.0", "content/names.json");
        CHECK(L.edits == 2 && selects(L, "Material_T1_Wood_Logs") && selects(L, "Game_Recipe") &&
                  !L.rest["items"].contains("Material_T1_Wood_Logs") && !L.rest["recipes"]["Game_Recipe"].contains("inputs"),
              "an unprefixed add name leaves the game selector and recipe input lowered exactly as before");
        CHECK(kept_has(L, "items Gatemod.Thing: stays") && kept_has(L, "items gatemod.Th?ng: stays") &&
                  kept_has(L, "recipes Game_Recipe.outputs: stays"),
              "a prefixed exact own name, own-name glob and recipe output stay (any case)");
    }
    // An own-name glob with many stars is matched in time linear in the name: the start never hangs on a pack's selector
    // (a backtracking match takes hours for this one against a 40-letter name).
    {
        const ojson d = ojson::parse(R"({"items": {"add": [{"name": "gatemod.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}],
                                      "gatemod.*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b": {"maxStackSize": 8}}})");
        const auto L = packlow::lower(d, "gatemod", "1.0.0", "content/stars.json");
        CHECK(L.edits == 1 && !kept_has(L, "*a*b: stays"), "a many-star own-name glob that matches no own entry is lowered as before, and in time");
    }
    // A prefixed glob is kept whole, not split: on the old path it can also match game entries in that namespace.
    {
        ojson d = doc;
        d["itemdata"] = ojson::parse(R"({"kiln-storage-terminal.ledger-*": {"maxStackSize": 12}})");
        const auto L = packlow::lower(d, mod, "0.8.1", "content/ledger.json");
        CHECK(L.edits == 0 && L.rest["itemdata"] == d["itemdata"] && kept_has(L, "itemdata kiln-storage-terminal.ledger-*: stays"),
              "an own-name glob is kept whole for old-path matching, including any matching game entries");
    }
    // a mod's adds in another of its documents (packs.cpp merges every document of the mod): the same
    {
        const ojson rules = ojson::parse(R"({"itemdata": {"kiln-storage-terminal.flamebound-ledger": {"equipment.placementAABBmin.y": 0.006}}})");
        const packlow::Added added = packlow::added_names(doc);
        CHECK(added.count("items") && added.at("items").count("kiln-storage-terminal.flamebound-ledger") && added.count("recipes") &&
                  added.at("recipes").count("kiln-storage-terminal.flamebound-ledger.recipe") && !added.count("templates"),
              "added_names: the add lists' names per registry, lower case (templates is no registry)");
        const auto with = packlow::lower(rules, mod, "0.8.1", "content/rules.json", {}, &added);
        CHECK(with.edits == 0 && kept_has(with, "own added item") && with.rest == rules, "a rule of another document of the mod stays, named");
        packlow::Added none;
        const auto other = packlow::lower(rules, "othermod", "1.0.0", "content/othermod.json", {}, &none);
        CHECK(other.edits == 1 && selects(other, "kiln-storage-terminal.flamebound-ledger") && other.kept.empty(),
              "another mod naming the Ledger by its debug name: lowered as before (it is not that mod's own entry)");
    }
}

// What the stage does with those edits. Before pack-own-items, the Ledger's 7 values were refused, each "no entry game:...";
// another mod's rule by the Ledger's debug name still is (name it by its Kiln id, kiln-storage-terminal:flamebound-ledger, which
// composes once the item is adopted at a world's begin, as another mod's add, through its like entry's raw member).
static void own_added_entries_composed() {
    using namespace kc::registry;
    Schema s;
    RegistrySpec items;
    items.name = "items";
    items.raw = true;
    FieldSpec ms;
    ms.name = "maxStack", ms.type = FieldType::Int, ms.min = 1, ms.max = 65535, ms.applies = Applies::WorldLoad;
    items.fields[ms.name] = ms;
    s.registries["items"] = items;
    BaseModel b;
    BaseModel::Entry box;
    box.id = "game:prop_storage_24_t1_box";
    box.fields["maxStack"] = Value::integer(1);
    b.registries["items"] = {box};
    b.raw = [](const std::string&, const std::string& id, const std::string& key, std::string* why) -> std::optional<RawMember> {
        if (id != "game:prop_storage_24_t1_box" || key != "equipment.placementaabbmin.y") return *why = "no such member", std::nullopt;
        RawMember m;
        m.spec.name = key, m.spec.type = FieldType::Float, m.spec.applies = Applies::Now;
        m.value = Value::number(0.0);
        return m;
    };
    auto batch_of = [&](const ojson& doc, const std::string& mod) {
        const auto L = packlow::lower(doc, mod, "1.0.0", "content/" + mod + ".json");
        Batch out;
        std::vector<Refusal> r;
        std::string err;
        if (!L.ir.is_null()) parse_batch(L.ir, s, &out, &r, &err);
        return out;
    };
    ModInput ledger;
    ledger.id = "kiln-storage-terminal", ledger.generation = 1, ledger.batches = {batch_of(ojson::parse(kLedger), ledger.id)};
    {
        const Result r = compose(s, b, {}, {ledger});
        CHECK(r.refused.empty(), ("the Ledger's own pack: nothing refused at the stage (" + (r.refused.empty() ? std::string() : r.refused[0].reason) + ")").c_str());
    }
    // another mod by the Ledger's debug name: refused, named; by its Kiln id, after the adoption (an add like the box): composed
    {
        ModInput other;
        other.id = "othermod", other.generation = 1;
        other.batches = {batch_of(ojson::parse(R"({"itemdata": {"kiln-storage-terminal.flamebound-ledger": {"equipment.placementAABBmin.y": 0.006}}})"), other.id)};
        Result r = compose(s, b, {}, {ledger, other});
        CHECK(r.refused.size() == 1 && r.refused[0].mod == "othermod" && r.refused[0].reason.find("no entry game:kiln-storage-terminal.flamebound-ledger in items") != std::string::npos,
              "another mod's rule by the Ledger's debug name is refused for that entry, with the reason");
        ModInput adopted = ledger;
        Batch add;
        add.mod = adopted.id, add.source = "front-end:a pack's add list", add.stage = Stage::Add;
        Edit e;
        e.registry = "items", e.entry = EntryOp::Add, e.add_id = "kiln-storage-terminal:flamebound-ledger", e.like = "game:prop_storage_24_t1_box";
        add.edits = {e};
        adopted.batches.insert(adopted.batches.begin(), add);
        other.batches = {batch_of(ojson::parse(R"({"itemdata": {"kiln-storage-terminal:flamebound-ledger": {"equipment.placementAABBmin.y": 0.006}}})"), other.id)};
        r = compose(s, b, {}, {adopted, other});
        const auto f = r.fields.find({"items", "kiln-storage-terminal:flamebound-ledger", "raw:equipment.placementaabbmin.y"});
        CHECK(r.refused.empty() && f != r.fields.end() && std::abs(f->second.result.as_double() - 0.006) < 1e-9 && f->second.chain.back().mod == "othermod",
              "by its Kiln id, once the item is an entry (adopted like its base), another mod's raw edit composes through the like entry's member");
    }
}

int main() {
    one_to_one_members_are_fields();
    buffs_and_skills();
    items_and_kept();
    gear_recipes_others();
    composed();
    own_added_entries();
    own_added_entries_composed();
    std::printf("pack-lowering: %d checks, %d failures\n", g_pass + g_fail, g_fail);
    return g_fail ? 1 : 0;
}
