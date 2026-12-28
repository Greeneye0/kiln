// SPDX-License-Identifier: MIT
// 33.41: an item a world refuses keeps its stacks as one whose mod is missing does (Def::kept in newcontent.cpp), on the host,
// over first_world_items_test.cpp's fake game with the real registration and registry back-end. The refusal is a real one: the
// mod gives its item a debuff, and the item it is like has none to build it from. The stand-in is the one Kiln.Content's
// MissingContent.cs defines, after the world's items went in and before the game reads the save.
//  - the stand-in is in the registry under the item's id, in the server's and in the client's world, and the listing shows it as
//    a placeholder with the item's own reason;
//  - the item takes its id back once it is repaired, in the same world and in the next one, and there is only ever one of them;
//  - a stand-in that was there before its mod (a client's menu) goes on standing in where the mod's item is refused;
//  - a version refused while the world has the one before it leaves that one alone;
//  - a refused item is in no drop and no recipe.
// Each case runs in a child process.
#define REFUSED_ITEMS_TEST
#include "first_world_items_test.cpp"

namespace {
constexpr KilnOwner kKiln = 8;  // who defines the stand-ins (the mod's items are owner 7's)
const char* const kGood = R"({"maxStack":7})";
const char* const kRefused = R"({"maxStack":7,"debuff":"game:burning"})";

std::string stand_in(const std::string& fields, std::string* state = nullptr, const char* base = fake::kBase) {
    std::string rep;
    const std::string def = std::string(R"({"guid":")") + kBlade + R"(","name":"Mod_Item","base":")" + base +
                            R"(","displayName":"[Missing: test-items:item]","description":"kept","registryId":"test-items:item",)" +
                            R"("placeholder":{"mod":"test-items","item":"Mod_Item"})" + fields + "}";
    if (kc::nc_define(kKiln, KILN_CONTENT_ITEMS, def, false, "test", &rep) != KILN_OK) return "not defined: " + rep;
    const auto r = nlohmann::json::parse(rep);
    if (state) *state = r.value("state", "");
    return r.value("warning", "");
}
const char* const kLastGood = R"(,"registryKind":"items","registryFields":{"maxStack":7})";

bool add_named(const char* fields, const char* more = "") {
    return define_text(std::string(R"({"guid":")") + kBlade + R"(","name":"Mod_Item","base":")" + fake::kBase +
                       R"(","displayName":"Star Gem","registryId":"test-items:item","registryKind":"items","registryFields":)" + fields + more + "}");
}
nlohmann::json listed() {
    for (const auto& e : nlohmann::json::parse(kc::nc_definitions_json()))
        if (e.value("name", "") == "Mod_Item") return e;
    return nlohmann::json::object();
}
std::string shown_name() {  // the text of the item's own name tag
    for (const auto& d : kc::g_defs) {
        if (d->id != id_of_text(kBlade)) continue;
        const auto* texts = kc::text_shard(d->tags[0]).load();
        const auto it = texts ? texts->find(d->tags[0]) : kc::TextMap::const_iterator{};
        if (texts && it != texts->end() && it->second->set.count("*")) return it->second->set.at("*");
    }
    return {};
}
// The item's name as Kiln's item names read it (item_definition_version, then item_definitions only where the version moved).
std::string row_name() {
    static uint64_t seen = 0;
    static std::string name;
    uint64_t now = 0;
    const uint32_t id = id_of_text(kBlade);
    if (kc::nc_item_definition_version_api(id, &now) != KILN_OK) return "no row";
    if (now == seen) return name;
    std::string text(1 << 16, 0);
    size_t len = 0;
    if (kc::nc_item_definitions_api(id, seen, text.data(), text.size(), &len, &seen) != KILN_OK) return "not read";
    const auto rows = nlohmann::json::parse(text.c_str());
    if (rows.size() != 1) return "rows: " + rows.dump();
    return name = rows[0].at("definition").value("displayName", "");
}
// The server's world comes up: its items, then the ready callback on its thread, where the stand-ins are defined.
void world_ready() {
    items_go_in(KILN_WORLD_SERVER, fake::server_world);
    kc::ready_world = fake::server_world;
}
// Another world in the same process, whose copy of the like item has other configs.
void next_world(const Like& like) {
    stop(KILN_WORLD_SERVER, fake::server_world, fake::server_session);
    kc::ready_world = 0;
    server_base = fake::make_item(fake::kBaseId, 0x5B, fake::kBase);
    give(server_base, like);
    fake::server_world += 0x1000, ++fake::server_session;
    fake::server_reg.make();
    fake::server_reg.put(fake::kBaseId, server_base);
    world_ready();
}
void is_the_item(const std::string& when) {
    const auto e = listed();
    check(in_server() != 0, when + ": the item is in the registry" + refusal());
    check(!e.value("placeholder", false) && !e.value("refused", false) && !e.contains("error") && e.value("state", "") == "registered",
          "it is the mod's own: " + e.dump().substr(0, 220));
    check(shown_name() == "Star Gem", "under its own name: " + shown_name());
    check(row_name() == "Star Gem", "also for Kiln's item names: " + row_name());
    check(kc::map_count(fake::server_reg.addr() + kc::E.items_map) == 2, "once (and the like item)");
}
void is_the_stand_in(const std::string& when) {
    const auto e = listed();
    check(in_server() != 0, when + ": its id is in the registry, the game keeps its stacks");
    check(e.value("placeholder", false) && e.value("refused", false) && e.value("state", "") == "registered",
          "the listing shows the stand-in: " + e.dump().substr(0, 220));
    const std::string error = e.value("error", "");
    check(error.find("items.debuff") != std::string::npos && error.find("a config its like item lacks") != std::string::npos,
          "with the item's own reason, which names the field: " + error);
    check(error.find("edit the item once it is added") != std::string::npos, "and what to do instead");
    check(shown_name() == "[Missing: test-items:item]", "under the stand-in's name: " + shown_name());
    check(row_name() == "[Missing: test-items:item]", "also for Kiln's item names: " + row_name());
    check(kc::map_count(fake::server_reg.addr() + kc::E.items_map) == 2, "once (and the like item)");
}

void case_refused_is_kept() {
    start({});
    check(add_named(kRefused), "a mod adds an item with a value its like item has no place for");
    world_ready();
    check(in_server() == 0 && listed().value("refused", false) && !listed().value("placeholder", false), "the world refuses it, and the listing says so");
    std::string state;
    const std::string why = stand_in(kLastGood, &state);
    check(why.empty() && state == "placeholder", "it gets a stand-in from its last good definition: " + state + " " + why);
    is_the_stand_in("the server's world");
    stand_in(kLastGood, &state);
    check(state == "unchanged", "the same stand-in again changes nothing: " + state);
    items_go_in(KILN_WORLD_CLIENT, fake::client_world);
    check(in_client() != 0, "a client's world of the same process has the stand-in too");
}

void case_row_is_named() {
    start({});
    check(add_named(R"({"maxStack":7,"attackSpeedShown":0.5})"), "a mod adds an item with a tooltip number its like item has no row for");
    world_ready();
    const std::string error = listed().value("error", "");
    check(in_server() == 0 && error.find("items.attackSpeedShown") != std::string::npos && error.find("a tooltip row its like item lacks") != std::string::npos &&
              error.find("edit the item once it is added") != std::string::npos,
          "the refusal names the field and what to do instead: " + error);
}

void case_repaired_in_the_same_world() {
    start({});
    add_named(kRefused);
    world_ready();
    stand_in(kLastGood);
    is_the_stand_in("refused");
    const uintptr_t was = in_server();
    check(add_named(kGood), "the mod is reloaded with the value repaired");
    is_the_item("repaired");
    check(in_server() != was, "it took the stand-in's place");
    check(add_named(kRefused), "and reloaded with the wrong value again");
    check(in_server() != 0 && !listed().value("placeholder", false) && shown_name() == "Star Gem",
          "the world keeps the version it has, no stand-in comes back over it: " + shown_name());
}

void case_other_worlds() {
    start({});
    add_named(kRefused);
    world_ready();
    stand_in(kLastGood);
    is_the_stand_in("first world");
    next_world({.debuff = true});  // this one can take it
    is_the_item("second world");
    next_world({});
    is_the_stand_in("third world, without anybody defining the stand-in again");
    next_world({.debuff = true});
    is_the_item("fourth world");
}

void case_accepted_then_refused() {
    start({.debuff = true});
    add_named(kRefused);
    world_ready();
    is_the_item("first world");
    next_world({});
    check(in_server() == 0, "the second world refuses it");
    check(stand_in(kLastGood).empty(), "it gets a stand-in");
    is_the_stand_in("second world");
}

void case_stand_in_came_first() {
    start({});
    std::string state;
    stand_in(kLastGood, &state);  // a client's menu: no world is up
    check(state == "placeholder", "a stand-in from the menu: " + state);
    check(add_named(kRefused), "then its mod loads");
    world_ready();
    is_the_stand_in("the mod's item is refused");
    check(add_named(kGood), "the mod is reloaded with the value repaired");
    is_the_item("repaired");
}

void case_running_version_stays() {
    start({});
    add_named(kGood);
    world_ready();
    const uintptr_t was = in_server();
    is_the_item("a good version");
    check(add_named(kRefused), "a reload with a wrong value");
    std::string state;
    stand_in(kLastGood, &state);
    check(state == "unchanged" && in_server() == was, "no stand-in takes the place of the version that runs: " + state);
    check(!listed().value("refused", false), "it does not count as refused");
}

void case_refused_stand_in() {
    start({});
    add_named(kRefused);
    world_ready();
    const std::string why = stand_in(kLastGood, nullptr, "Gone_Base");
    check(why.find("Gone_Base") != std::string::npos && in_server() == 0, "a stand-in like an item the game no longer has is refused as well, and says so: " + why);
    check(listed().value("refused", false) && !listed().value("placeholder", false), "the listing shows no stand-in then");
    check(stand_in(R"(,"registryKind":"items","registryFields":{"maxStack":7,"debuff":"game:burning"})").empty(),
          "one with the item's own wrong value is taken without that value");
    is_the_stand_in("the second stand-in");
}

void case_not_handed_out() {
    start({});
    check(add_named(kRefused, R"(,"drops":[{"table":"Some_Table","chance":1}])"), "a refused item that drops");
    kc::Def recipe;
    recipe.name = "Makes_It", recipe.outputs.push_back({.item = "Mod_Item"});
    world_ready();
    stand_in(kLastGood);
    is_the_stand_in("refused");
    auto& ws = kc::g_ws[KILN_WORLD_SERVER];
    check(kc::drop_adds().empty(), "its stand-in is in no drop");
    check(kc::makes_stand_in(ws, KILN_WORLD_SERVER, recipe), "and in no recipe");
    check(add_named(kGood, R"(,"drops":[{"table":"Some_Table","chance":1}])"), "repaired");
    check(kc::drop_adds().size() == 1 && !kc::makes_stand_in(ws, KILN_WORLD_SERVER, recipe), "the item is in both again");
}

void case_mod_goes() {
    start({});
    add_named(kRefused);
    world_ready();
    stand_in(kLastGood);
    kc::nc_undefine_owner(7);
    check(in_server() != 0, "the mod is unloaded: the stand-in stays where it is");
    next_world({.debuff = true});
    std::string state;
    stand_in(kLastGood, &state);
    check(in_server() != 0 && listed().value("placeholder", false) && !listed().value("refused", false),
          "in the next world it is an item whose mod is gone (" + state + "): " + listed().dump().substr(0, 220));
    check(kc::map_count(fake::server_reg.addr() + kc::E.items_map) == 2, "once (and the like item)");
}

void other_client_base(const Like& like) {
    client_base = fake::make_item(fake::kBaseId, 0x5B, fake::kBase);
    give(client_base, like);
    fake::client_reg.make();
    fake::client_reg.put(fake::kBaseId, client_base);
}

void case_client_takes_it() {
    start({});
    other_client_base({.debuff = true});
    add_named(kRefused);
    world_ready();
    items_go_in(KILN_WORLD_CLIENT, fake::client_world);
    check(in_client() && !in_server() && listed().value("refused", false), "the client's success cannot clear the server's refusal");
    const auto local = in_client();
    stand_in(kLastGood);
    is_the_stand_in("the server still needs a stand-in before the save");
    items_go_in(KILN_WORLD_CLIENT, fake::client_world);
    check(in_client() == local, "the client keeps its own accepted clone");
}

void case_only_client_refuses() {
    start({.debuff = true});
    other_client_base({});
    stand_in(kLastGood);  // from a local world's record, before its mod
    add_named(kRefused);
    world_ready();
    is_the_item("the server took it");
    const auto old = in_server();
    items_go_in(KILN_WORLD_CLIENT, fake::client_world);
    check(in_client() && in_server() == old, "only the client needs a stand-in");
    is_the_item("the client cannot rename the server's item or change its listing");
    std::string why;
    check(kc::nc_registry_registered(KILN_CONTENT_ITEMS, "test-items:item", &why), "the entry is registered in the active server world");
}

// A player in somebody's server: only the client's world, and the server sent the stand-in.
void case_joined_client() {
    start({});
    add_named(kRefused);
    items_go_in(KILN_WORLD_CLIENT, fake::client_world);
    kc::ready_world = fake::client_world;
    check(in_client() == 0 && listed().value("refused", false), "the joined player's world refuses the mod's item");
    check(stand_in(kLastGood).empty() && in_client() != 0, "the stand-in is in it");
    check(shown_name() == "[Missing: test-items:item]" && row_name() == "[Missing: test-items:item]",
          "under the stand-in's name, for the game and for Kiln's item names: " + shown_name() + " / " + row_name());
    check(add_named(kGood) && in_client() != 0, "the item is right again");
    check(shown_name() == "Star Gem" && row_name() == "Star Gem", "and has its own name back in both: " + shown_name() + " / " + row_name());
}

void case_rollback_to_kept() {
    start({});
    add_named(kRefused);
    world_ready();
    stand_in(kLastGood);
    const auto before = kc::nc_export_fingerprint();
    const auto clone = in_server();
    kc::nc_pack_mark(7);
    std::string rep;
    const auto replacement = std::string(R"({"guid":")") + kBlade + R"(","name":"Mod_Item","base":")" + fake::kBase +
                             R"(","displayName":"Provisional","drops":[{"table":"Some_Table","chance":1}]})";
    check(kc::nc_define(7, KILN_CONTENT_ITEMS, replacement, true, "pack", &rep) == KILN_OK && in_server() != clone,
          "the pack temporarily takes the stand-in's place");
    check(kc::nc_pack_rollback(7) == 1, "the pack throws");
    kc::nc_pack_unmark();
    check(in_server() == clone && kc::nc_export_fingerprint() == before, "the original clone and sync body return");
    is_the_stand_in("rollback");
    check(add_named(kGood), "a later repair");
    is_the_item("repaired after rollback");
}

void case_owner_of_stand_in_goes() {
    start({});
    add_named(kRefused);
    world_ready();
    stand_in(kLastGood);
    const auto before = kc::nc_export_fingerprint();
    kc::nc_undefine_owner(kKiln);
    is_the_stand_in("the registered stand-in survives its owner until replaced");
    check(kc::nc_export_fingerprint() == before, "the refused definition is not exported in its place");
    check(add_named(kGood), "its mod repairs the item");
    is_the_item("the item can still return");
}

void case_name_reused() {
    start({});
    check(define_text(std::string(R"({"guid":")") + kBlade + R"(","name":"Renamed","base":"Gone_Base"})"), "the mod renamed its item");
    world_ready();
    stand_in(kLastGood);  // the previous version's name is Mod_Item
    check(define_text(std::string(R"({"guid":")") + kTool + R"(","name":"Mod_Item","base":")" + fake::kBase + R"("})"),
          "a new item uses its old name");
    check(fake::server_reg.get(id_of_text(kTool)) != 0, "a stand-in cannot reserve a name against a real item");
}

void case_name_after_repair() {
    start({});
    add_named(kRefused);
    world_ready();
    stand_in(kLastGood);
    check(define_text(std::string(R"({"guid":")") + kBlade + R"(","name":"Renamed","base":")" + fake::kBase + R"("})"), "the mod repairs and renames its item");
    check(define_text(std::string(R"({"guid":")") + kTool + R"(","name":"Mod_Item","base":")" + fake::kBase + R"("})"), "another item takes its old name");
    check(fake::server_reg.get(id_of_text(kTool)) != 0, "the departed stand-in left the name free");
}

void case_kept_base() {
    start({});
    stand_in(kLastGood);
    add_named(kRefused);
    check(define_text(std::string(R"({"guid":")") + kTool + R"(","name":"Second","base":"Mod_Item","placeholder":{"mod":"gone"}})"),
          "a second missing item's base is the first");
    world_ready();
    check(in_server() && fake::server_reg.get(id_of_text(kTool)), "both stand-ins are in before the save, without another definition");
}

void case_recipe_of_game_item() {
    start({});
    check(define_text(std::string(R"({"guid":")") + kBlade + R"(","name":")" + fake::kBase + R"(","base":"Gone_Base"})"), "a refused item uses a game name");
    world_ready();
    stand_in(kLastGood, nullptr, "0x0ba5e001");
    check(in_server() != 0, "the item has a stand-in by id");
    kc::Def recipe;
    recipe.outputs.push_back({.item = fake::kBase});
    auto& ws = kc::g_ws[KILN_WORLD_SERVER];
    check(!kc::makes_stand_in(ws, KILN_WORLD_SERVER, recipe), "a recipe for the game item stays on its station");
    recipe.outputs[0].item = kBlade;
    check(kc::makes_stand_in(ws, KILN_WORLD_SERVER, recipe), "the GUID still names the stand-in");
}
}  // namespace

int main() {
    const std::pair<const char*, void (*)()> cases[] = {
        {"a refused item is kept", &case_refused_is_kept},
        {"a tooltip row the like item lacks: the refusal names the field", &case_row_is_named},
        {"repaired in the same world", &case_repaired_in_the_same_world},
        {"other worlds of the process", &case_other_worlds},
        {"taken by one world, refused by the next", &case_accepted_then_refused},
        {"the stand-in came before the mod", &case_stand_in_came_first},
        {"a version refused while the one before runs", &case_running_version_stays},
        {"a stand-in that is refused too", &case_refused_stand_in},
        {"no drops, no recipes", &case_not_handed_out},
        {"the mod goes", &case_mod_goes},
        {"accepted by the client only", &case_client_takes_it},
        {"refused by the client only", &case_only_client_refuses},
        {"a joined player's world", &case_joined_client},
        {"a pack rolls back to a stand-in", &case_rollback_to_kept},
        {"the owner of the stand-in goes", &case_owner_of_stand_in_goes},
        {"another item takes the old name", &case_name_reused},
        {"the name is free after repair too", &case_name_after_repair},
        {"the base of a stand-in is a refused item", &case_kept_base},
        {"the recipe names a game item", &case_recipe_of_game_item},
    };
    return run_cases("refused-items-test", cases, std::size(cases));
}
