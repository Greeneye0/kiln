// SPDX-License-Identifier: MIT
// Since 0.2.0-dev.32.3: the mods' recipes get the player knowledge object every recipe of the game has (Flags, expectedFlags
// 3: flag 0 seen, flag 1 crafted; no knowledge per flag, no XP, no world object), so the crafting menu's "new" mark clears on
// them (docs/re/quests.md "The crafting menu's new mark"). The real compiler and publisher over the synthetic resources of
// bootpack_memory_test.cpp: the one-pass build and the per-mod build's last layer, an id a mod or the game has, the cap.
// Since 0.2.0-dev.33.4 the same for the items kiln.content recorded: the player object the game's items have and the
// ItemKnowledge row, so the backpack's "new" diamond clears on an item no KnowledgeBlock tracks (kiln#254 follow-up).
#define main memory_regression_main
#include "quest_layout_fixture.h"
#include "bootpack_memory_test.cpp"
#undef main

#include <set>

namespace {
constexpr uint32_t kVanillaPlayer = 2;  // base(): the game's one player object
std::vector<uint32_t> ids_from(uint32_t first, size_t n) {
    std::vector<uint32_t> v;
    for (size_t i = 0; i < n; ++i) v.push_back(first + static_cast<uint32_t>(i));
    return v;
}
ModInput recipes_mod(const char* id, std::vector<uint32_t> recipes) {
    ModInput mod;
    mod.id = id;
    mod.recipes = std::move(recipes);
    return mod;
}
// The object the game has for each of its recipes (game data 5d9ef2f1: all 2,542 recipes alike).
bool recipe_shaped(const Bytes& b, uint32_t id) {
    const uint8_t* p = knowledge_find(b.data(), b.size(), true, id);
    if (!p || knowledge_find(b.data(), b.size(), false, id)) return false;
    uint32_t expected = 0, xp = 0;
    std::memcpy(&expected, p + 8, 4);
    std::memcpy(&xp, p + 0x10, 4);
    return p[5] == 0 && p[6] == 1 && p[7] == kFlags && expected == 3 && p[0xc] == 0 && xp == 0 && p[0x14] == 0;
}
size_t player_objects(const Bytes& b) {
    uint32_t w = 0, p = 0;
    return knowledge_counts(b.data(), b.size(), &w, &p) ? p : 0;
}

void one_pass_build() {
    Store store;
    const auto backend = store.backend();
    // a recipe of a mod, the game's own id, and the mod's recipe twice: one object, the game's left as it is
    const auto pack = compile_pack({recipes_mod("lumen", {0x00c0ffee, kVanillaPlayer, 0x00c0ffee})}, backend.game);
    CHECK(pack.ok && pack.any && pack.errors.empty() && pack.shared_failure.empty());
    CHECK(pack.knowledge.size() == 1);
    CHECK(recipe_shaped(pack.res_knowledge, 0x00c0ffee));
    CHECK(player_objects(pack.res_knowledge) == 2);
    CHECK(pack.manifest.contains("autoKnowledge") && pack.manifest["autoKnowledge"].value("objects", 0) == 1);
    CHECK(pack.manifest["mods"].empty());  // no mod's own content: no manifest entry, nothing that could fail a mod
    // the same id tracked by a mod (a KnowledgeBlock Craft): that mod's, with no error, once
    ModInput tracker;
    tracker.id = "tracker";
    tracker.documents = {ojson{{"knowledge", {{"track.r", {{"id", "0x00c0ffee"}, {"track", "craft"}}}}}}};
    const auto both = compile_pack({tracker, recipes_mod("lumen", {0x00c0ffee, 0x00c0ffef})}, backend.game);
    CHECK(both.ok && both.errors.empty());
    CHECK(both.knowledge.size() == 2);
    CHECK(both.manifest["autoKnowledge"].value("objects", 0) == 1);
    CHECK(recipe_shaped(both.res_knowledge, 0x00c0ffee) && recipe_shaped(both.res_knowledge, 0x00c0ffef));
    // no recipes: nothing is built (a game without mods' recipes keeps its own table)
    const auto none = compile_pack({recipes_mod("empty", {})}, backend.game);
    CHECK(!none.any && none.res_knowledge.empty());
    // the per-mod build's own compile leaves them to its last layer
    const auto per_mod = compile_pack({recipes_mod("lumen", {0x00c0ffee})}, backend.game, false);
    CHECK(!per_mod.any && per_mod.knowledge.empty());
}

void last_layer_of_the_per_mod_build() {
    Store store;
    const auto backend = store.backend();
    ModInput quests;  // a mod with its own knowledge, and recipes
    quests.id = "b-quests";
    quests.documents = {ojson{{"knowledge", {{"seen", {{"scope", "both"}}}}}}};
    quests.recipes = {0x0000b001};
    ModInput tracker;  // a later mod tracks the first mod's recipe itself
    tracker.id = "c-tracker";
    tracker.documents = {ojson{{"knowledge", {{"track.r", {{"id", "0x0000a001"}, {"track", "craft"}}}}}}};
    const auto result = bootpack::build({recipes_mod("a-recipes", {0x0000a001, 0x0000a002}), quests, tracker}, backend);
    CHECK(!result.stopped && result.errors.empty());
    std::vector<std::string> committed;
    for (const auto& applied : result.applied) committed.push_back(applied.mod);
    // a mod with only recipes has no layer of its own; the recipes' layer is last
    CHECK(committed == (std::vector<std::string>{"b-quests", "c-tracker", kAutoLayer}));
    CHECK(result.manifest.contains("autoKnowledge") && result.manifest["autoKnowledge"].value("objects", 0) == 2);
    CHECK(result.manifest["autoKnowledge"]["mods"] == (ojson{{"a-recipes", 1}, {"b-quests", 1}}));
    std::set<std::string> ids;
    for (const auto& m : result.manifest["mods"]) ids.insert(m.value("id", ""));
    CHECK(!ids.count(kAutoLayer));  // not a mod: never in the mods' list
    if (!store.layers.empty()) {
        const auto& b = store.layers.back().bytes;
        for (const uint32_t id : {0x0000a001u, 0x0000a002u, 0x0000b001u}) CHECK(recipe_shaped(b, id));
        CHECK(knowledge_find(b.data(), b.size(), false, derive_id("b-quests", "know", "seen")) != nullptr);
        CHECK(player_objects(b) == 1 + 1 + 3);  // the game's, b's own, and three recipes (a001 once: the tracker's)
    }
    for (auto it = result.applied.rbegin(); it != result.applied.rend(); ++it) {
        std::string why;
        CHECK(bootpack::withdraw(*it, backend, &why));
    }
    CHECK(store.layers.empty() && store.original == base());
}

void the_layer_never_stops_a_start() {
    // kiln.assets refuses the recipes' layer: a warning, the mods' layers stay, nothing stops
    Store store;
    auto backend = store.backend();
    const auto put = backend.put;
    uint64_t auto_owner = 0;
    const auto owner = backend.owner;
    backend.owner = [&](const std::string& mod) {
        const uint64_t o = owner(mod);
        if (mod == kAutoLayer) auto_owner = o;
        return o;
    };
    backend.put = [&](uint64_t o, const bootpack::Resource& r, std::string* why) {
        if (o == auto_owner) { *why = "refused here"; return false; }
        return put(o, r, why);
    };
    ModInput quests;
    quests.id = "quests";
    quests.documents = {ojson{{"knowledge", {{"seen", ojson::object()}}}}};
    quests.recipes = {0x00000d01};
    const auto result = bootpack::build({quests}, backend);
    CHECK(!result.stopped && result.errors.empty());
    CHECK(result.applied.size() == 1 && store.layers.size() == 1);
    bool warned = false;
    for (const auto& w : result.warnings) warned |= w.find(kAutoLayer) != std::string::npos && w.find("refused here") != std::string::npos;
    CHECK(warned);
    if (!store.layers.empty()) CHECK(!knowledge_find(store.layers.back().bytes.data(), store.layers.back().bytes.size(), true, 0x00000d01));

    // the game's table cannot be read: with only recipes, a warning in either build, never a shared failure or a stop
    Store bare;
    auto none = bare.backend();
    none.game.read = [](const Guid&, uint32_t, const uint8_t**, size_t*) { return false; };
    const auto stopped = bootpack::build({recipes_mod("only", {0x00000e01})}, none);
    CHECK(!stopped.stopped && stopped.errors.empty() && stopped.applied.empty());
    const auto one = compile_pack({recipes_mod("only", {0x00000e01})}, none.game);
    CHECK(one.shared_failure.empty() && !one.any && one.errors.empty() && !one.warnings.empty());
}

void table_size() {
    Store store;
    const auto backend = store.backend();
    // a large mod set fits: 2,000 recipes
    const auto big = compile_pack({recipes_mod("big", ids_from(0x00100000, 2000))}, backend.game);
    CHECK(big.ok && big.any && big.knowledge.size() == 2000 && big.warnings.empty());
    CHECK(player_objects(big.res_knowledge) == 2001);
    // over the cap: the player table stays at kAutoPlayerCap, one warning names who is left out and how many
    const size_t want = kAutoPlayerCap + 500;
    const auto over = compile_pack({recipes_mod("huge-a", ids_from(0x00200000, want - 600)), recipes_mod("huge-b", ids_from(0x00300000, 600))},
                                   backend.game);
    CHECK(over.ok && over.any);
    CHECK(player_objects(over.res_knowledge) == kAutoPlayerCap);
    const size_t left = want - (kAutoPlayerCap - 1);
    bool told = false;
    for (const auto& w : over.warnings)
        told |= w.find(std::to_string(left) + " recipe(s)") != std::string::npos && w.find("huge-b (" + std::to_string(left) + ")") != std::string::npos;
    CHECK(told);
    // the game's reservation warning does not count the recipes' objects (they hold a state only for recipes a player looked at)
    for (const auto& w : over.warnings) CHECK(w.find("reserves") == std::string::npos);
    // review: the one-pass build counts the mods' own player objects (not in the game's table yet) under the same cap
    ModInput own;
    own.id = "own";
    ojson known = ojson::object();
    for (int i = 0; i < 300; ++i) known["k" + std::to_string(i)] = ojson::object();
    own.documents = {ojson{{"knowledge", known}}};
    const auto capped = compile_pack({own, recipes_mod("many", ids_from(0x00400000, kAutoPlayerCap))}, backend.game);
    CHECK(capped.ok && capped.any && capped.errors.empty());
    CHECK(player_objects(capped.res_knowledge) == kAutoPlayerCap);
    CHECK(capped.manifest["autoKnowledge"].value("objects", 0) == static_cast<int>(kAutoPlayerCap) - 301);
    // the helper itself: an id taken by a mod, an id of the game's other map, 0
    std::vector<std::string> warnings;
    const Bytes b = base();
    const auto defs = auto_recipe_knowledge(b.data(), b.size(), {{"m", {0, 1, kVanillaPlayer, 7, 8}}}, {8}, &warnings);
    CHECK(defs.size() == 1 && defs.front().id == 7 && warnings.empty());  // 1 is the game's world object, 2 its player one
}
// ---- the tracked items' ItemKnowledge rows (since 0.2.0-dev.32.36, kiln#254) ----------------------------------------
// The game's ItemKnowledgeResource in small: two buckets, the rows of items 4 and 3 (the game's shape: Inspected locked).
Bytes items_base() {
    Bytes b(24);
    array(b, 0, 16, 2); put32(b, b.size() - 16, 0); put32(b, b.size() - 12, 1); put32(b, b.size() - 8, 1); put32(b, b.size() - 4, 1);
    array(b, 8, 8, 2); put32(b, b.size() - 8, 4); put32(b, b.size() - 4, 3);
    array(b, 16, 112, 2);
    const size_t rows = b.size() - 112;
    put32(b, rows, 4); b[rows + 4] = 0x10;
    put32(b, rows + 56, 3); b[rows + 56 + 4] = 0x18;
    return b;
}
// A mod that tracks items: (id, scope) pairs, "" for the default scope (both).
ModInput tracker_mod(const char* id, std::vector<std::pair<uint32_t, std::string>> items) {
    ModInput mod;
    mod.id = id;
    ojson knowledge = ojson::object();
    for (const auto& [item, scope] : items) {
        char text[16];
        std::snprintf(text, sizeof text, "0x%08x", item);
        ojson entry = {{"id", text}, {"track", "pickup"}};
        if (!scope.empty()) entry["scope"] = scope;
        knowledge[std::string("track.") + text] = entry;
    }
    mod.documents = {ojson{{"knowledge", knowledge}}};
    return mod;
}
// The game's common row: the item's id, Inspected (bit 4) locked, nothing else.
bool common_row(const Bytes& b, uint32_t id) {
    const uint8_t* row = item_knowledge_find(b.data(), b.size(), id);
    if (!row) return false;
    uint32_t key = 0;
    std::memcpy(&key, row, 4);
    return key == id && row[4] == 0x10 && std::all_of(row + 5, row + 56, [](uint8_t c) { return c == 0; });
}
const Bytes* last_items(const Store& store) {
    Guid items;
    parse_guid(kGuidItemKnowledge, &items);
    for (auto it = store.layers.rbegin(); it != store.layers.rend(); ++it)
        if (it->guid == items && it->type == kTypeItemKnowledge) return &it->bytes;
    return nullptr;
}

void item_rows_one_pass() {
    Store store;
    store.items_original = items_base();
    const auto backend = store.backend();
    // tracked in both scopes and per player: a row each; in the world only: none (no player object keeps the state); a row
    // the game has already (item 3): as it is
    const auto pack = compile_pack({tracker_mod("lantern", {{0x00be1700, ""}, {0x00be1701, "player"}, {0x00be1702, "world"}, {3, ""}})},
                                   backend.game);
    CHECK(pack.ok && pack.any && pack.errors.empty());
    CHECK(!pack.res_items.empty());
    CHECK(common_row(pack.res_items, 0x00be1700) && common_row(pack.res_items, 0x00be1701));
    CHECK(!item_knowledge_find(pack.res_items.data(), pack.res_items.size(), 0x00be1702));
    const uint8_t* game = item_knowledge_find(pack.res_items.data(), pack.res_items.size(), 3);
    CHECK(game && game[4] == 0x18);
    uint32_t rows = 0;
    CHECK(item_knowledge_count(pack.res_items.data(), pack.res_items.size(), &rows) && rows == 4);
    CHECK(pack.manifest.contains("autoItemKnowledge") && pack.manifest["autoItemKnowledge"] == (ojson{{"rows", 2}, {"mods", {{"lantern", 2}}}}));
    // the player objects the rows go with: the mod's own tracking, as before
    CHECK(knowledge_find(pack.res_knowledge.data(), pack.res_knowledge.size(), true, 0x00be1700));
    CHECK(knowledge_find(pack.res_knowledge.data(), pack.res_knowledge.size(), false, 0x00be1702));
    // a recipe tracked, recipes recorded, nothing tracked: no rows
    ModInput craft;
    craft.id = "craft";
    craft.documents = {ojson{{"knowledge", {{"track.r", {{"id", "0x00c0ffee"}, {"track", "craft"}}}}}}};
    const auto none = compile_pack({craft, recipes_mod("lumen", {0x00c0ffef})}, backend.game);
    CHECK(none.ok && none.any && none.res_items.empty() && !none.manifest.contains("autoItemKnowledge"));
    // a refused mod's items: no object, no row (the other mod's are built)
    ModInput broken = tracker_mod("broken", {{0x00be1800, ""}});
    broken.documents.push_back(ojson{{"knowledge", {{"bad", {{"type", "nonsense"}}}}}});
    const auto mixed = compile_pack({broken, tracker_mod("lantern", {{0x00be1700, ""}})}, backend.game);
    CHECK(!mixed.errors.empty() && mixed.any);
    CHECK(common_row(mixed.res_items, 0x00be1700) && !item_knowledge_find(mixed.res_items.data(), mixed.res_items.size(), 0x00be1800));
    // without the game's ItemKnowledgeResource: the knowledge as before, the rows a warning
    Store bare;
    const auto without = compile_pack({tracker_mod("lantern", {{0x00be1700, ""}})}, bare.backend().game);
    CHECK(without.ok && without.any && without.errors.empty() && without.shared_failure.empty() && without.res_items.empty());
    CHECK(knowledge_find(without.res_knowledge.data(), without.res_knowledge.size(), true, 0x00be1700));
    bool warned = false;
    for (const auto& w : without.warnings) warned |= w.find("auto item knowledge") != std::string::npos && w.find("backpack") != std::string::npos;
    CHECK(warned);
    // the per-mod build's own compile leaves the rows to its last layer
    const auto per_mod = compile_pack({tracker_mod("lantern", {{0x00be1700, ""}})}, backend.game, false);
    CHECK(per_mod.ok && per_mod.any && per_mod.res_items.empty());
    // the helper: the ids a mod's documents track with a player object
    CHECK(tracked_items(tracker_mod("t", {{9, ""}, {10, "world"}, {11, "player"}})) == (std::vector<uint32_t>{9, 11}));
}

// The client's item knowledge holds kItemRowCap items: a game table near it takes the first of the mods' rows, the rest keep
// the mark with one warning naming the mod. `rows` game rows in one bucket (ids 0x10000..), the common shape.
Bytes items_of(uint32_t rows) {
    Bytes b(24);
    array(b, 0, 8, 1); put32(b, b.size() - 8, 0); put32(b, b.size() - 4, rows);
    array(b, 8, size_t{4} * rows, rows);
    for (uint32_t i = 0; i < rows; ++i) put32(b, b.size() - size_t{4} * (rows - i), 0x10000 + i);
    array(b, 16, size_t{56} * rows, rows);
    for (uint32_t i = 0; i < rows; ++i) {
        const size_t row = b.size() - size_t{56} * (rows - i);
        put32(b, row, 0x10000 + i);
        b[row + 4] = 0x10;
    }
    return b;
}
void item_rows_cap() {
    Store store;
    store.items_original = items_of(kItemRowCap - 2);
    uint32_t rows = 0;
    CHECK(item_knowledge_count(store.items_original.data(), store.items_original.size(), &rows) && rows == kItemRowCap - 2);
    const auto pack = compile_pack({tracker_mod("lantern", {{0x00be1700, ""}, {0x00be1701, ""}, {0x00be1702, ""}})}, store.backend().game);
    CHECK(pack.ok && pack.errors.empty());
    CHECK(item_knowledge_count(pack.res_items.data(), pack.res_items.size(), &rows) && rows == kItemRowCap);
    CHECK(common_row(pack.res_items, 0x00be1700) && common_row(pack.res_items, 0x00be1701));
    CHECK(!item_knowledge_find(pack.res_items.data(), pack.res_items.size(), 0x00be1702));
    CHECK(pack.manifest["autoItemKnowledge"] == (ojson{{"rows", 2}, {"mods", {{"lantern", 2}}}}));
    size_t warned = 0;
    for (const auto& w : pack.warnings) warned += w.find("1 item(s) keep the backpack's") != std::string::npos && w.find("lantern (1)") != std::string::npos;
    CHECK(warned == 1);
    // a full table: no rows, the warning, the mod's knowledge as before
    Store full;
    full.items_original = items_of(kItemRowCap);
    const auto none = compile_pack({tracker_mod("lantern", {{0x00be1700, ""}})}, full.backend().game);
    CHECK(none.ok && none.any && none.errors.empty() && none.res_items.empty() && !none.manifest.contains("autoItemKnowledge"));
    CHECK(knowledge_find(none.res_knowledge.data(), none.res_knowledge.size(), true, 0x00be1700));
    warned = 0;
    for (const auto& w : none.warnings) warned += w.find("lantern (1)") != std::string::npos;
    CHECK(warned == 1);
}

void item_rows_last_layer() {
    Store store;
    store.items_original = items_base();
    const auto backend = store.backend();
    ModInput broken = tracker_mod("c-broken", {{0x00be1800, ""}});
    broken.documents.push_back(ojson{{"knowledge", {{"bad", {{"type", "nonsense"}}}}}});
    const auto result = bootpack::build({tracker_mod("a-lantern", {{0x00be1700, ""}, {0x00be1702, "world"}}), recipes_mod("b-recipes", {0x0000b001}),
                                         broken},
                                        backend);
    CHECK(!result.stopped);
    std::vector<std::string> committed;
    for (const auto& applied : result.applied) committed.push_back(applied.mod);
    CHECK(committed == (std::vector<std::string>{"a-lantern", kAutoLayer}));  // c-broken refused
    CHECK(result.item_rows == 1);
    CHECK(result.manifest.contains("autoItemKnowledge") && result.manifest["autoItemKnowledge"] == (ojson{{"rows", 1}, {"mods", {{"a-lantern", 1}}}}));
    const Bytes* items = last_items(store);
    CHECK(items != nullptr);
    if (items) {
        CHECK(common_row(*items, 0x00be1700));
        CHECK(!item_knowledge_find(items->data(), items->size(), 0x00be1702));  // world only
        CHECK(!item_knowledge_find(items->data(), items->size(), 0x00be1800));  // its mod was refused
        CHECK(item_knowledge_find(items->data(), items->size(), 3) && item_knowledge_find(items->data(), items->size(), 4));
    }
    // the recipes' objects are in the same layer
    if (!store.layers.empty()) {
        Guid knowledge;
        parse_guid(kGuidKnowledge, &knowledge);
        for (auto it = store.layers.rbegin(); it != store.layers.rend(); ++it)
            if (it->guid == knowledge) { CHECK(recipe_shaped(it->bytes, 0x0000b001)); break; }
    }
    for (auto it = result.applied.rbegin(); it != result.applied.rend(); ++it) {
        std::string why;
        CHECK(bootpack::withdraw(*it, backend, &why));
    }
    CHECK(store.layers.empty() && store.original == base() && store.items_original == items_base());

    // only tracked items (no recipe anywhere): the last layer runs for the rows alone
    Store alone;
    alone.items_original = items_base();
    const auto only = bootpack::build({tracker_mod("lantern", {{0x00be1700, ""}})}, alone.backend());
    CHECK(!only.stopped && only.errors.empty() && only.item_rows == 1);
    CHECK(only.applied.size() == 2 && only.applied.back().mod == kAutoLayer);
    CHECK(last_items(alone) && common_row(*last_items(alone), 0x00be1700));
    // without the game's ItemKnowledgeResource: the mod's own layer as before, the rows a warning, no stop
    Store bare;
    const auto without = bootpack::build({tracker_mod("lantern", {{0x00be1700, ""}})}, bare.backend());
    CHECK(!without.stopped && without.errors.empty() && without.item_rows == 0);
    CHECK(without.applied.size() == 1 && without.applied.front().mod == "lantern" && !last_items(bare));
    bool warned = false;
    for (const auto& w : without.warnings) warned |= w.find("auto item knowledge") != std::string::npos;
    CHECK(warned);
    // kiln.assets refuses the rows: a warning, the mod's layer stays
    Store refusing;
    refusing.items_original = items_base();
    auto rb = refusing.backend();
    const auto put = rb.put;
    rb.put = [&](uint64_t o, const bootpack::Resource& r, std::string* why) {
        if (r.type == kTypeItemKnowledge) { *why = "refused here"; return false; }
        return put(o, r, why);
    };
    const auto refused = bootpack::build({tracker_mod("lantern", {{0x00be1700, ""}})}, rb);
    CHECK(!refused.stopped && refused.errors.empty() && refused.item_rows == 0 && !last_items(refusing));
    CHECK(refused.applied.size() == 1 && refused.applied.front().mod == "lantern");
}

// ---- the recorded items: every item a mod registered, tracked or not (since 0.2.0-dev.33.4) ----------------------------
ModInput items_mod(const char* id, std::vector<uint32_t> items) {
    ModInput mod;
    mod.id = id;
    mod.items = std::move(items);
    return mod;
}
// The player object the game has for each of its items: Flags, every flag, one knowledge per flag, no XP, no world object.
bool item_shaped(const Bytes& b, uint32_t id) {
    const uint8_t* p = knowledge_find(b.data(), b.size(), true, id);
    if (!p || knowledge_find(b.data(), b.size(), false, id)) return false;
    uint32_t expected = 0, xp = 0;
    std::memcpy(&expected, p + 8, 4);
    std::memcpy(&xp, p + 0x10, 4);
    return p[5] == 0 && p[6] == 1 && p[7] == kFlags && expected == 0xFFFFu && p[0xc] == 1 && xp == 0 && p[0x14] == 0;
}

void recorded_items_one_pass() {
    Store store;
    store.items_original = items_base();
    const auto backend = store.backend();
    // two items nothing tracks, an id twice, 0: an object and a row for each of the two
    const auto pack = compile_pack({items_mod("lantern", {0x00be2000, 0x00be2001, 0x00be2000, 0})}, backend.game);
    CHECK(pack.ok && pack.any && pack.errors.empty() && pack.shared_failure.empty());
    CHECK(pack.knowledge.size() == 2);
    CHECK(item_shaped(pack.res_knowledge, 0x00be2000) && item_shaped(pack.res_knowledge, 0x00be2001));
    CHECK(player_objects(pack.res_knowledge) == 1 + 2);  // the game's, and the two items'
    CHECK(common_row(pack.res_items, 0x00be2000) && common_row(pack.res_items, 0x00be2001));
    CHECK(!item_knowledge_find(pack.res_items.data(), pack.res_items.size(), 0));
    uint32_t rows = 0;
    CHECK(item_knowledge_count(pack.res_items.data(), pack.res_items.size(), &rows) && rows == 4);  // the game's two and these two
    CHECK(pack.manifest["autoKnowledge"] == (ojson{{"objects", 2}, {"mods", {{"lantern", 2}}}, {"items", 2}}));
    CHECK(pack.manifest["autoItemKnowledge"] == (ojson{{"rows", 2}, {"mods", {{"lantern", 2}}}}));
    CHECK(pack.warnings.empty());
    // an id the game's table has already (its player object, id 2): that object is left as it is, not made twice
    const auto game = compile_pack({items_mod("lantern", {kVanillaPlayer, 0x00be2600})}, backend.game);
    CHECK(game.ok && game.knowledge.size() == 1 && item_shaped(game.res_knowledge, 0x00be2600) && player_objects(game.res_knowledge) == 1 + 1);
    // a mod's tracked item that is recorded too: the mod's own object, the one row
    ModInput tracker = tracker_mod("tracker", {{0x00be2100, ""}});
    ModInput both = tracker;
    both.items = {0x00be2100, 0x00be2101};
    const auto mixed = compile_pack({both}, backend.game);
    CHECK(mixed.ok && mixed.any && mixed.errors.empty());
    CHECK(knowledge_find(mixed.res_knowledge.data(), mixed.res_knowledge.size(), false, 0x00be2100) != nullptr);  // the tracking's world object
    CHECK(knowledge_find(mixed.res_knowledge.data(), mixed.res_knowledge.size(), true, 0x00be2100) != nullptr);
    CHECK(item_shaped(mixed.res_knowledge, 0x00be2101));
    CHECK(player_objects(mixed.res_knowledge) == 1 + 2);  // the game's, the tracking's, and the recorded item's
    CHECK(common_row(mixed.res_items, 0x00be2100) && common_row(mixed.res_items, 0x00be2101));
    CHECK(mixed.manifest["autoKnowledge"] == (ojson{{"objects", 1}, {"mods", {{"tracker", 1}}}, {"items", 1}}));
    CHECK(mixed.manifest["autoItemKnowledge"] == (ojson{{"rows", 2}, {"mods", {{"tracker", 2}}}}));
    // tracked in the world only: the mod chose no player state, so the record gives it none (no object, no row)
    const auto world = compile_pack({[&] { ModInput m = tracker_mod("worldy", {{0x00be2200, "world"}}); m.items = {0x00be2200}; return m; }()}, backend.game);
    CHECK(world.ok && world.any && world.errors.empty());
    CHECK(!knowledge_find(world.res_knowledge.data(), world.res_knowledge.size(), true, 0x00be2200));
    CHECK(world.res_items.empty() && !world.manifest.contains("autoItemKnowledge") && !world.manifest.contains("autoKnowledge"));
    // a recipe and an item with one id: one object (the recipes' first); the row still follows
    const auto clash = compile_pack({[&] { ModInput m = recipes_mod("both", {0x00be2300}); m.items = {0x00be2300, 0x00be2301}; return m; }()}, backend.game);
    CHECK(clash.ok && clash.errors.empty() && clash.knowledge.size() == 2);
    CHECK(recipe_shaped(clash.res_knowledge, 0x00be2300) && item_shaped(clash.res_knowledge, 0x00be2301));
    CHECK(common_row(clash.res_items, 0x00be2300) && common_row(clash.res_items, 0x00be2301));
    CHECK(clash.manifest["autoKnowledge"].value("objects", 0) == 2 && clash.manifest["autoKnowledge"].value("items", 0) == 1);
    // a mod of the game's own item rows (item 3 has its row: as it is) and one without a player object left alone
    const auto had = compile_pack({items_mod("lantern", {3, 0x00be2400})}, backend.game);
    const uint8_t* game_row = item_knowledge_find(had.res_items.data(), had.res_items.size(), 3);
    CHECK(had.ok && game_row && game_row[4] == 0x18 && common_row(had.res_items, 0x00be2400));
    // a mod's refused knowledge costs its recorded items nothing: they are Kiln's, not the mod's
    ModInput broken = items_mod("broken", {0x00be2500});
    broken.documents.push_back(ojson{{"knowledge", {{"bad", {{"type", "nonsense"}}}}}});
    const auto refused = compile_pack({broken, items_mod("lantern", {0x00be2501})}, backend.game);
    CHECK(!refused.errors.empty() && refused.any);
    CHECK(item_shaped(refused.res_knowledge, 0x00be2500) && item_shaped(refused.res_knowledge, 0x00be2501));
    CHECK(common_row(refused.res_items, 0x00be2500) && common_row(refused.res_items, 0x00be2501));
    // no items, nothing built
    const auto none = compile_pack({items_mod("empty", {})}, backend.game);
    CHECK(!none.any && none.res_knowledge.empty() && none.res_items.empty());
    // the per-mod build's own compile leaves them to its last layer
    const auto per_mod = compile_pack({items_mod("lantern", {0x00be2000})}, backend.game, false);
    CHECK(!per_mod.any && per_mod.knowledge.empty() && per_mod.res_items.empty());
    // the layer input: recorded items are objects' input and rows' input (a tracked item's row once); the rows' input lists every
    // mod's tracked items before any recorded one
    const ModInput layer = auto_layer_input({items_mod("lantern", {7}), both});
    CHECK(layer.auto_item_sets.size() == 2 && layer.auto_item_sets.back().second == (std::vector<uint32_t>{0x00be2100, 0x00be2101}));
    CHECK(layer.auto_items == (std::vector<std::pair<std::string, std::vector<uint32_t>>>{
                                  {"tracker", {0x00be2100}}, {"lantern", {7}}, {"tracker", {0x00be2100, 0x00be2101}}}));
    // without the game's ItemKnowledgeResource: the objects as before, the rows a warning
    Store bare;
    const auto without = compile_pack({items_mod("lantern", {0x00be2000})}, bare.backend().game);
    CHECK(without.ok && without.any && without.errors.empty() && without.res_items.empty());
    CHECK(item_shaped(without.res_knowledge, 0x00be2000));
    bool warned = false;
    for (const auto& w : without.warnings) warned |= w.find("auto item knowledge") != std::string::npos && w.find("backpack") != std::string::npos;
    CHECK(warned);
    // without the game's knowledge table: warnings, never a shared failure
    Store unread;
    auto no_table = unread.backend();
    no_table.game.read = [](const Guid&, uint32_t, const uint8_t**, size_t*) { return false; };
    const auto gone = compile_pack({items_mod("lantern", {0x00be2000})}, no_table.game);
    CHECK(gone.shared_failure.empty() && !gone.any && gone.errors.empty());
    warned = false;
    for (const auto& w : gone.warnings) warned |= w.find("the mods' items keep the backpack's") != std::string::npos;
    CHECK(warned);
}

void recorded_items_last_layer() {
    // a mod with only the record of its items: no layer of its own, the last layer is all that is built
    Store store;
    store.items_original = items_base();
    const auto backend = store.backend();
    ModInput quests;
    quests.id = "b-quests";
    quests.documents = {ojson{{"knowledge", {{"seen", {{"scope", "both"}}}}}}};
    quests.items = {0x00be3001};  // a mod with its own native content and items
    const auto result = bootpack::build({items_mod("a-items", {0x00be3000, 0x00be3002}), quests, recipes_mod("c-recipes", {0x00be3100})}, backend);
    CHECK(!result.stopped && result.errors.empty());
    std::vector<std::string> committed;
    for (const auto& applied : result.applied) committed.push_back(applied.mod);
    CHECK(committed == (std::vector<std::string>{"b-quests", kAutoLayer}));
    CHECK(result.item_rows == 3);
    CHECK(result.manifest["autoKnowledge"] == (ojson{{"objects", 4}, {"mods", {{"a-items", 2}, {"b-quests", 1}, {"c-recipes", 1}}}, {"items", 3}}));
    CHECK(result.manifest["autoItemKnowledge"] == (ojson{{"rows", 3}, {"mods", {{"a-items", 2}, {"b-quests", 1}}}}));
    CHECK(result.knowledge == 4 + 1);  // the layers' objects: b-quests' own, and the four of the last layer
    Guid knowledge;
    parse_guid(kGuidKnowledge, &knowledge);
    const Bytes* table = nullptr;
    for (auto it = store.layers.rbegin(); it != store.layers.rend(); ++it)
        if (it->guid == knowledge) { table = &it->bytes; break; }
    CHECK(table != nullptr);
    if (table) {
        for (const uint32_t id : {0x00be3000u, 0x00be3001u, 0x00be3002u}) CHECK(item_shaped(*table, id));
        CHECK(recipe_shaped(*table, 0x00be3100));
        CHECK(knowledge_find(table->data(), table->size(), false, derive_id("b-quests", "know", "seen")) != nullptr);
    }
    const Bytes* items = last_items(store);
    CHECK(items != nullptr);
    if (items) {
        for (const uint32_t id : {0x00be3000u, 0x00be3001u, 0x00be3002u}) CHECK(common_row(*items, id));
        CHECK(!item_knowledge_find(items->data(), items->size(), 0x00be3100));  // a recipe's id: no row
        CHECK(item_knowledge_find(items->data(), items->size(), 3) && item_knowledge_find(items->data(), items->size(), 4));
    }
    for (auto it = result.applied.rbegin(); it != result.applied.rend(); ++it) {
        std::string why;
        CHECK(bootpack::withdraw(*it, backend, &why));
    }
    CHECK(store.layers.empty() && store.original == base() && store.items_original == items_base());

    // only items (no recipe, nothing tracked, no native content): the layer runs for them alone
    Store alone;
    alone.items_original = items_base();
    const auto only = bootpack::build({items_mod("lantern", {0x00be3200})}, alone.backend());
    CHECK(!only.stopped && only.errors.empty() && only.item_rows == 1);
    CHECK(only.applied.size() == 1 && only.applied.front().mod == kAutoLayer);
    CHECK(last_items(alone) && common_row(*last_items(alone), 0x00be3200));
    // kiln.assets refuses the layer: warnings, no stop, no part of it left
    Store refusing;
    refusing.items_original = items_base();
    auto rb = refusing.backend();
    uint64_t auto_owner = 0;
    const auto owner = rb.owner;
    rb.owner = [&](const std::string& mod) {
        const uint64_t o = owner(mod);
        if (mod == kAutoLayer) auto_owner = o;
        return o;
    };
    const auto put = rb.put;
    rb.put = [&](uint64_t o, const bootpack::Resource& r, std::string* why) {
        if (o == auto_owner) { *why = "refused here"; return false; }
        return put(o, r, why);
    };
    const auto refused = bootpack::build({items_mod("lantern", {0x00be3200})}, rb);
    CHECK(!refused.stopped && refused.errors.empty() && refused.item_rows == 0 && refused.applied.empty() && refusing.layers.empty());
    bool warned = false;
    for (const auto& w : refused.warnings) warned |= w.find(kAutoLayer) != std::string::npos && w.find("refused here") != std::string::npos && w.find("items") != std::string::npos;
    CHECK(warned);
}

void recorded_items_cap() {
    Store store;
    store.items_original = items_base();
    const auto backend = store.backend();
    // the player table stays at kAutoPlayerCap: recipes first, then the items; the warning names who is left out
    const size_t recipes = kAutoPlayerCap - 1 - 3;  // the game's one object, three left for items
    const auto over = compile_pack({recipes_mod("recipes", ids_from(0x00500000, recipes)), items_mod("lantern-a", {0x00be4000, 0x00be4001}),
                                    items_mod("lantern-b", {0x00be4002, 0x00be4003})}, backend.game);
    CHECK(over.ok && over.any && over.errors.empty());
    CHECK(player_objects(over.res_knowledge) == kAutoPlayerCap);
    CHECK(item_shaped(over.res_knowledge, 0x00be4000) && item_shaped(over.res_knowledge, 0x00be4001) && item_shaped(over.res_knowledge, 0x00be4002));
    CHECK(!knowledge_find(over.res_knowledge.data(), over.res_knowledge.size(), true, 0x00be4003));
    CHECK(over.manifest["autoKnowledge"].value("objects", 0) == static_cast<int>(kAutoPlayerCap) - 1 && over.manifest["autoKnowledge"].value("items", 0) == 3);
    // the item that got no object has no row: the state a selection writes would not be kept
    CHECK(common_row(over.res_items, 0x00be4000) && common_row(over.res_items, 0x00be4002));
    CHECK(!item_knowledge_find(over.res_items.data(), over.res_items.size(), 0x00be4003));
    size_t told = 0;
    for (const auto& w : over.warnings)
        told += w.find("1 item(s) keep the backpack's \"new\" mark") != std::string::npos && w.find("lantern-b (1)") != std::string::npos;
    CHECK(told == 1);
    for (const auto& w : over.warnings) CHECK(w.find("recipe(s)") == std::string::npos);  // the recipes all fit
    // the helper: an id taken by a mod or a recipe, an id of the game's other map, 0, and the same id for two mods
    std::vector<std::string> warnings;
    const Bytes b = base();
    std::map<std::string, size_t> added;
    const auto defs = auto_item_knowledge(b.data(), b.size(), {{"m", {0, 1, kVanillaPlayer, 7, 8, 9}}, {"n", {9, 10}}}, {8}, &warnings, &added);
    CHECK(defs.size() == 3 && defs[0].id == 7 && defs[1].id == 9 && defs[2].id == 10 && warnings.empty());  // 1 is the game's world object, 2 its player one
    CHECK(added == (std::map<std::string, size_t>{{"m", 2}, {"n", 1}}));
    CHECK(defs[0].player && !defs[0].world && defs[0].separate && defs[0].player_flags == 0xFFFFu && defs[0].per_flag == 1 && defs[0].name == "m:item 0x00000007");
    // the recipes' helper is unchanged by the sharing: its object and its name
    const auto recipe = auto_recipe_knowledge(b.data(), b.size(), {{"m", {7}}}, {}, &warnings);
    CHECK(recipe.size() == 1 && recipe[0].player_flags == 3 && recipe[0].per_flag == 0 && recipe[0].name == "m:recipe 0x00000007");
    // the table does not read: a warning for the items, none for the rest
    const auto unread = auto_item_knowledge(nullptr, 0, {{"m", {7}}}, {}, &warnings);
    CHECK(unread.empty() && !warnings.empty() && warnings.back().find("the mods' items keep the backpack's") != std::string::npos);
    // two rows left under the client's cap: a later mod's tracked item keeps the row it had before the recorded items came, and
    // an earlier mod's untracked items take what is left (load order among them)
    Store near;
    near.items_original = items_of(kItemRowCap - 2);
    const auto rows_cap = compile_pack({items_mod("a-many", {0x00be5000, 0x00be5001, 0x00be5002}), tracker_mod("b-tracked", {{0x00be5100, ""}})},
                                       near.backend().game);
    CHECK(rows_cap.ok && rows_cap.errors.empty());
    CHECK(common_row(rows_cap.res_items, 0x00be5100) && common_row(rows_cap.res_items, 0x00be5000));
    CHECK(!item_knowledge_find(rows_cap.res_items.data(), rows_cap.res_items.size(), 0x00be5001) &&
          !item_knowledge_find(rows_cap.res_items.data(), rows_cap.res_items.size(), 0x00be5002));
    CHECK(rows_cap.manifest["autoItemKnowledge"] == (ojson{{"rows", 2}, {"mods", {{"a-many", 1}, {"b-tracked", 1}}}}));
    told = 0;
    for (const auto& w : rows_cap.warnings) told += w.find("2 item(s) keep the backpack's") != std::string::npos && w.find("left out: a-many (2)") != std::string::npos;
    CHECK(told == 1);
}
}  // namespace

int main() {
    quest_fixture::use();  // the game's quest layouts, as every supported build has them
    one_pass_build();
    last_layer_of_the_per_mod_build();
    the_layer_never_stops_a_start();
    table_size();
    item_rows_one_pass();
    item_rows_last_layer();
    item_rows_cap();
    recorded_items_one_pass();
    recorded_items_last_layer();
    recorded_items_cap();
    std::printf("auto knowledge: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
