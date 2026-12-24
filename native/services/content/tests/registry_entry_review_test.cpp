// SPDX-License-Identifier: MIT
#define main registry_live_baseline_main
#include "registry_live_test.cpp"
#undef main
#include <thread>

namespace {
int review_checks = 0, review_failures = 0;
void expect(bool ok, const char* message) {
    ++review_checks;
    if (!ok) { ++review_failures; std::printf("FAIL %s\n", message); }
}
void publish_clone(const std::vector<PackFile>& files) {
    stage(files);
    RegistryLive in = *g.in;
    in.added_guid = [](const auto&, const auto&) { return "12345678-1234-5678-9123-123456789abc"; };
    in.pin_definition = [](const auto&, const auto&, auto*) { return true; };
    in.define_entry = [](const auto&, const auto&, auto*) { return true; };
    registry_entries_prepare(&in);
    const auto body = in.entry_bodies.at({"items", "a:logs"});
    Entry clone = *reg(KILN_CONTENT_ITEMS).get(WOOD);
    clone.id = in.nums.at("items|a:logs"); clone.addr = A(0x41000); guid_parse(body.at("guid"), clone.guid);
    registry_live_install(std::move(in));
    std::memcpy(reinterpret_cast<void*>(clone.addr), reinterpret_cast<const void*>(reg(KILN_CONTENT_ITEMS).get(WOOD)->addr), 0x100);
    std::string why;
    if (!registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", body.at("registryFields"), &why)) throw std::runtime_error(why);
    auto& items = reg(KILN_CONTENT_ITEMS);
    items.by_id[clone.id] = static_cast<uint32_t>(items.entries.size()); items.entries.push_back(clone);
}
void baseline_cases() {
    const auto files = files_of({{"a", "a/content/entries.json"}});
    for (const char* phase : {"alter", "final"}) {
        world(); g_files.clear();
        g_files["a/content/entries.json"] = std::string(R"({"registry":{"add":[{"registry":"items","entry":"add","id":"a:logs","like":"game:material_t1_wood_logs"}],")") + phase + R"(":[{"registry":"items","select":"a:logs","field":"maxStack","op":{"mul":2}}]}})";
        publish_clone(files);
        expect(at<uint32_t>(0x41000) == 10, "constructor keeps the inherited Add baseline, not a pending Alter/Final result");
        std::string value;
        expect(registry_live_read("items", "a:logs", "maxStack", &value) == KILN_OK && value == "20", "pre-world stable read retains the composed effective view");
        registry_live_world_begin(); apply_registry_files(files);
        expect(at<uint32_t>(0x41000) == 20, "relative Alter/Final is applied exactly once to native clone bytes");
        expect(registry_live_read("items", "a:logs", "maxStack", &value) == KILN_OK && value == "20", "world stable read matches one relative application");
        registry::json recorded;
        g.in->record_entry = [&](const auto&, const auto& fields) { recorded = fields; };
        apply_registry_files(files);
        expect(recorded.value("maxStack", 0) == 20, "persisted/synced definition exports the effective value separately from its constructor");
        g_files["a/content/entries.json"] = R"({"registry":{"add":[{"registry":"items","entry":"add","id":"a:logs","like":"game:material_t1_wood_logs"}]}})";
        apply_registry_files(files);
        expect(at<uint32_t>(0x41000) == 10 && registry_live_read("items", "a:logs", "maxStack", &value) == KILN_OK && value == "10", "removing Alter/Final on pack reload restores inherited native and stable values");
        expect(recorded.value("maxStack", 0) == 10, "reload also restores the persisted effective baseline");
    }
    world(); g_files.clear();
    g_files["a/content/entries.json"] = R"({"registry":{"add":[{"registry":"items","entry":"add","id":"a:logs","like":"game:material_t1_wood_logs","fields":{"maxStack":14}}],"alter":[{"registry":"items","select":"a:logs","field":"maxStack","op":{"mul":2}}],"final":[{"registry":"items","select":"a:logs","field":"maxStack","op":{"add":3}}]}})";
    publish_clone(files);
    expect(at<uint32_t>(0x41000) == 14, "explicit Add overrides belong to the constructor before later stages");
    registry_live_world_begin(); apply_registry_files(files);
    expect(at<uint32_t>(0x41000) == 31, "explicit Add override plus Alter and Final each take effect once");
    g_files["a/content/entries.json"] = R"({"registry":{"add":[{"registry":"items","entry":"add","id":"a:logs","like":"game:material_t1_wood_logs","fields":{"maxStack":14}}]}})";
    apply_registry_files(files);
    expect(at<uint32_t>(0x41000) == 14, "reload retains the explicit Add override after removing later stages");
}
// recipes.unlock is a client-only field (side client, joinedClient localOnly): the server's record of an added recipe never
// has it (the server leaves the field alone), a game client's has it beside the fields both sides own.
void recipe_baseline_case(const std::string& side) {
    world(); g_files.clear(); const auto files = files_of({{"a", "a/content/recipe.json"}});
    g_files["a/content/recipe.json"] = R"({"registry":{"add":[{"registry":"recipes","entry":"add","id":"a:recipe","like":"game:plank_recipe","fields":{"duration":4}}],"alter":[{"registry":"recipes","select":"a:recipe","field":"duration","op":{"mul":2}}]}})";
    stage(files);
    if (side == "client") {  // as registry_live_transactions_test's fresh_client_live
        auto client = std::make_shared<registry::map::RegMap>(*g.in->regmap);
        client->side = "client";
        g.in->regmap = std::move(client);
    }
    RegistryLive in = *g.in;
    in.added_guid = [](const auto&, const auto&) { return "12345678-1234-5678-9123-123456789abc"; };
    in.pin_definition = [](const auto&, const auto&, auto*) { return true; };
    in.define_entry = [](const auto&, const auto&, auto*) { return true; };
    registry_entries_prepare(&in);
    const auto body = in.entry_bodies.at({"recipes", "a:recipe"});
    Entry clone = *reg(KILN_CONTENT_RECIPES).get(PLANK);
    clone.id = in.nums.at("recipes|a:recipe"); clone.addr = A(0x43000); guid_parse(body.at("guid"), clone.guid);
    std::memcpy(reinterpret_cast<void*>(clone.addr), reinterpret_cast<const void*>(reg(KILN_CONTENT_RECIPES).get(PLANK)->addr), 0x300);
    mem<int64_t>(0x43000, static_cast<int64_t>(body.at("duration").get<double>() * 1e9));
    registry_live_install(std::move(in));
    auto& recipes = reg(KILN_CONTENT_RECIPES); recipes.by_id[clone.id] = static_cast<uint32_t>(recipes.entries.size()); recipes.entries.push_back(clone);
    registry::json recorded;
    g.in->record_entry = [&](const auto& ref, const auto& fields) { if (ref.registry == "recipes") recorded = fields; };
    registry_live_world_begin(); apply_registry_files(files);
    expect(at<int64_t>(0x43000) == 8'000'000'000ll, "recipe relative edits apply once over the explicit Add constructor");
    expect(recorded.value("duration", 0.0) == 8 && recorded.contains("inputs") && recorded.contains("outputs"),
           ("recipe save/sync fields include effective constructor-owned values and stable references (" + side + ")").c_str());
    expect(recorded.contains("unlock") == (side == "client"),
           ("recipe save/sync fields follow the client-only unlock: on the client's record only (" + side + ")").c_str());
    g_files["a/content/recipe.json"] = R"({"registry":{"add":[{"registry":"recipes","entry":"add","id":"a:recipe","like":"game:plank_recipe","fields":{"duration":4}}]}})";
    apply_registry_files(files);
    expect(at<int64_t>(0x43000) == 4'000'000'000ll && recorded.value("duration", 0.0) == 4,
           ("recipe reload restores both native and exported Add-only baselines (" + side + ")").c_str());
}
void lazy_case() {
    world(); stage({}); RegistryLive lazy = *g.in;
    lazy.base = {}; lazy.ids.clear(); lazy.nums.clear();
    bool prepared = false, outside_lock = false;
    lazy.prepare = [&](registry::stage::LiveData* data, std::string*) {
        prepared = true;
        std::thread probe([&] { outside_lock = store_mutex().try_lock(); if (outside_lock) store_mutex().unlock(); });
        probe.join();
        data->base = base(); data->ids["perks|game:perk_a"] = guid_text(P1); data->nums["perks|game:perk_a"] = 0x901; return true;
    };
    registry_live_install(std::move(lazy));
    Entry clone = *reg(KILN_CONTENT_ITEMS).get(WOOD); clone.addr = A(0x41000);
    std::memcpy(reinterpret_cast<void*>(clone.addr), reinterpret_cast<const void*>(reg(KILN_CONTENT_ITEMS).get(WOOD)->addr), 0x100);
    std::string why;
    expect(registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"maxStack", 27}, {"perks", registry::json::array()}}, &why) && !prepared,
           "ordinary warm construction with no perk refs does not prepare the copied base");
    {
        std::lock_guard lock(store_mutex());
        expect(!registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"perks", {"game:perk_a"}}}, &why) && !prepared && why.find("store lock") != std::string::npos,
               "recursive registration defers cold identity work without decoding under the store lock");
    }
    registry_live_world_begin();
    g.in->on_world_thread = [](uint32_t) { return false; };
    expect(!registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"perks", {"game:perk_a"}}}, &why) && !prepared,
           "wrong-thread identity preparation is refused before construction");
    g.in->on_world_thread = [](uint32_t) { return true; };
    const bool restored = registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"perks", {"game:perk_a"}}}, &why);
    expect(restored && prepared, "missing-mod nonempty perk refs trigger lazy identity preparation before construction");
    expect(outside_lock, "cold identity decoding leaves the store mutex available to other threads");
    // a stand-in's recorded values can name a perk of its gone mod: refused as a whole, so newcontent.cpp then gives it the others
    expect(!registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"maxStack", 31}, {"perks", {"gone:fire"}}}, &why) &&
               why.find("the perk gone:fire is not known") != std::string::npos,
           "a perk nothing defines refuses the values with a named cause");
    expect(registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"maxStack", 31}}, &why) && at<uint32_t>(0x41000) == 31,
           "the other values go in without it");
    bool again = false;
    g.in->prepare = [&](registry::stage::LiveData*, std::string*) { again = true; return false; };
    expect(registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"perks", {"game:perk_a"}}}, &why) && !again,
           "already prepared perk identities do not trigger another decode");
    expect(!registry_live_initialize_entry(KILN_CONTENT_ITEMS, clone, "a:logs", {{"perks", {"game:missing_perk"}}}, &why) && again && why.find("could not be prepared") != std::string::npos,
           "failed identity preparation refuses the placeholder with a named cause");
}
void drop_case() {
    for (uint32_t point : {1u, 2u, 3u, 4u}) for (const char* phase : {"alter", "final"})
    for (const char* field : {"entries[1].weight", "entries[1].chance", "entries[1].count.max", "entries[*].weight"}) {
    world(); add_drop_table(); stage({}); RegistryLive in = *g.in;
    auto& table = in.base.registries.at("drops").front(); table.drop_groups = {{0,2}};
    auto& survivor = table.fields.at("entries").list[1];
    survivor.list[static_cast<size_t>(std::find(survivor.keys.begin(), survivor.keys.end(), "item") - survivor.keys.begin())] = registry::Value::text("game:sword_t2");
    mem<uint32_t>(0x31040 + 0x10, SWORD);
    registry::ModInput mod; mod.id = "hide"; registry::Batch removal; std::vector<registry::Refusal> refused; std::string why;
    registry::parse_batch(std::string(R"({"ir":1,"mod":"hide","stage":"alter","edits":[{"registry":"items","entry":"remove","select":"game:material_t1_wood_logs"}]})"), *in.schema, &removal, &refused, &why);
    mod.batches = {removal}; in.mods = {mod}; in.result = registry::compose(*in.schema, in.base, {}, in.mods);
    registry_live_install(std::move(in)); registry_live_world_begin(); apply_registry_files({});
    uint64_t handle = 0; RegistryLiveReply reply;
    registry_live_begin(91, "editor", point, &handle);
    const registry::json ir = {{"ir", 1}, {"mod", "editor"}, {"stage", phase}, {"edits", {
        {{"registry", "drops"}, {"select", "game:dt_wolf"}, {"field", field}, {"op", 0}},
        {{"registry", "items"}, {"select", "game:material_stone"}, {"field", "maxStack"}, {"op", 77}}
    }}};
    registry_live_submit(91, handle, ir.dump(), &reply, nullptr);
    registry_live_commit(91, handle, &reply);
    expect(registry_live_result()->removed.size() == 3 && at<float>(0x31000 + 0x20) == 0 && at<float>(0x31040 + 0x20) > 0, "later field edits preserve an established removal and at least one viable candidate");
    expect(reply.refused > 0 && at<uint32_t>(STONE_AT) == 77, "unsafe field target is refused while unrelated Manual/automatic field edits retain existing semantics");
    expect(at<uint32_t>(0x31018) > 0 && at<uint32_t>(0x31058) > 0 && at<float>(0x31040 + 0x1c) > 0,
           "chance/count refusals leave a viable native survivor and physical count slots intact");
    }
    auto copied = g.in->base;
    auto other = copied.registries.at("drops").front(); other.id = "game:dt_other";
    other.fields.at("entries").list[0] = other.fields.at("entries").list[1];
    copied.registries["drops"].push_back(other);
    const auto previous = registry::compose(*g.in->schema, copied, {}, g.in->mods);
    registry::ModInput editor; editor.id = "editor";
    registry::Batch batch; batch.mod = editor.id; batch.stage = registry::Stage::Alter; batch.source = "review fixture";
    registry::Edit replace; replace.n = 1; replace.registry = "drops"; replace.select.id = "game:dt_wolf"; replace.field = "entries";
    replace.list = registry::ListOp::Replace;
    replace.list_values = previous.fields.at({"drops", "game:dt_wolf", "entries"}).result.list;
    auto& stack = replace.list_values[1];
    stack.list[static_cast<size_t>(std::find(stack.keys.begin(), stack.keys.end(), "weight") - stack.keys.begin())] = registry::Value::number(0);
    batch.edits = {replace}; editor.batches = {batch};
    const auto replaced = registry::compose_after(*g.in->schema, copied, previous, {editor});
    expect(replaced.removed == previous.removed && replaced.refused.size() > previous.refused.size() &&
           replaced.fields.at({"drops", "game:dt_wolf", "entries"}).result == previous.fields.at({"drops", "game:dt_wolf", "entries"}).result,
           "whole-list replacement cannot bypass established-removal viability");
    replace.list = registry::ListOp::None; replace.list_values.clear(); replace.select.id = "game:*"; replace.per_entry = true;
    replace.element = {true, "entries", false, 1, "weight"}; replace.op.set = true; replace.op.value = registry::Value::number(0);
    batch.edits = {replace}; editor.batches = {batch};
    const auto selected = registry::compose_after(*g.in->schema, copied, previous, {editor});
    expect(selected.refused.size() > previous.refused.size() && selected.fields.at({"drops", "game:dt_wolf", "entries"}).result.list[1].leaf("weight")->as_double() > 0 &&
           selected.fields.at({"drops", "game:dt_other", "entries"}).result.list[1].leaf("weight")->as_double() == 0,
           "per-entry selection refuses the unsafe target without losing an unrelated safe table edit");
    world(); add_drop_table(); g_files.clear();
    const auto files = files_of({{"hide", "hide/content/drop.json"}});
    g_files["hide/content/drop.json"] = R"({"registry":{"alter":[{"registry":"items","entry":"remove","select":"game:material_t1_wood_logs"}]}})";
    stage(files); RegistryLive reload = *g.in;
    auto& reloaded_table = reload.base.registries.at("drops").front(); reloaded_table.drop_groups = {{0,2}};
    auto& reloaded_survivor = reloaded_table.fields.at("entries").list[1];
    reloaded_survivor.list[static_cast<size_t>(std::find(reloaded_survivor.keys.begin(), reloaded_survivor.keys.end(), "item") - reloaded_survivor.keys.begin())] = registry::Value::text("game:sword_t2");
    mem<uint32_t>(0x31040 + 0x10, SWORD);
    reload.result = registry::compose(*reload.schema, reload.base, {}, reload.mods);
    registry_live_install(std::move(reload)); registry_live_world_begin(); apply_registry_files(files);
    g_files["hide/content/drop.json"] = R"({"registry":{"alter":[{"registry":"items","entry":"remove","select":"game:material_t1_wood_logs"},{"registry":"drops","select":"game:dt_wolf","field":"entries[1].weight","op":0},{"registry":"items","select":"game:material_stone","field":"maxStack","op":77}]}})";
    apply_registry_files(files);
    expect(registry_live_result()->removed.size() == 3 && at<float>(0x31000 + 0x20) == 0 && at<float>(0x31040 + 0x20) > 0 && at<uint32_t>(STONE_AT) == 77,
           "pack reload refuses an unsafe new field target while retaining established removals and unrelated fields");
}
// review-gate-g13 R9 (G13 INT3): a declared registry's entries are Kiln's (registry/declared.h): an entry another mod adds to one
// is no game entry: the live install neither defines it in the game nor refuses it ("busy-hands:workshops does not support
// entry add"), and the world's load does not ask the content store whether it registered.
registry::Schema with_declared(registry::Schema sc) {
    registry::RegistrySpec ws;
    ws.name = "busy-hands:workshops", ws.add = true;
    registry::FieldSpec speed;
    speed.name = "speed", speed.type = registry::FieldType::Float, speed.min = 0.0, speed.max = 100.0;
    speed.ops = registry::FieldOps::Number, speed.applies = registry::Applies::Now;
    ws.fields["speed"] = speed;
    sc.registries[ws.name] = ws;
    return sc;
}
// review-gate-g11b: items.toolWear is Kiln's value (no game member: kiln.items holds it, G11b), so it is no part of an added item's
// constructor (the clone's bytes, its registryFields). Every item's base has the game's 1 (model.cpp decodes conv toolWear as 1),
// so an added item inherited it, and binding it while the clone is still private (kiln.items knows no such item yet; here no
// kiln.items at all) refused the whole entry: no registry-added item registered once the row is proven. The add's own rows still
// bind live, over the published item (the alter edit below: refused for that field only, the item stays).
void tool_wear_case() {
    world(); g_files.clear();
    const auto files = files_of({{"a", "a/content/entries.json"}});
    g_files["a/content/entries.json"] =
        R"({"registry":{"add":[{"registry":"items","entry":"add","id":"a:logs","like":"game:material_t1_wood_logs"}],)"
        R"("alter":[{"registry":"items","select":"a:logs","field":"toolWear","op":3}]}})";
    g_stage_extra = [](RegistryLive& in) {
        for (auto& e : in.base.registries["items"]) e.fields["toolWear"] = registry::Value::integer(1);
        in.decoded.insert("items.toolWear");
    };
    stage(files);
    {
        RegistryLive in = *g.in;
        in.added_guid = [](const auto&, const auto&) { return "12345678-1234-5678-9123-123456789abc"; };
        in.pin_definition = [](const auto&, const auto&, auto*) { return true; };
        in.define_entry = [](const auto&, const auto&, auto*) { return true; };
        registry_entries_prepare(&in);
        const auto fields = in.entry_bodies.at({"items", "a:logs"}).at("registryFields");
        expect(fields.contains("maxStack") && !fields.contains("toolWear"), "an added item's constructor carries its bytes' fields, not Kiln's tool wear");
        if (fields.contains("toolWear")) std::printf("  registryFields: %s\n", fields.dump().c_str());
    }
    std::string why;
    try { publish_clone(files); } catch (const std::exception& e) { why = e.what(); }
    expect(why.empty(), "an added item registers with the game's tool wear inherited");
    if (!why.empty()) std::printf("  the clone's initialization: %s\n", why.c_str());
    if (why.empty()) {
        registry_live_world_begin(); apply_registry_files(files);
        expect(reported("items[a:logs].toolWear: tool wear per use is not available here") && at<uint32_t>(0x41000) == 10,
               "the add's tool wear edit binds live: refused for that field alone, the item stays");
    }
    g_stage_extra = {};
}
void declared_case() {
    world(); g_files.clear(); stage({});
    RegistryLive in = *g.in;
    in.schema = std::make_shared<const registry::Schema>(with_declared(*in.schema));
    registry::Batch b; std::vector<registry::Refusal> refusals; std::string why;
    expect(registry::parse_batch(std::string(R"({"ir":1,"mod":"faster-saws","stage":"add","edits":[{"registry":"busy-hands:workshops","entry":"add","id":"faster-saws:kiln-saw","fields":{"speed":3}}]})"),
                                 *in.schema, &b, &refusals, &why), "setup: the add reads");
    registry::ModInput m; m.id = "faster-saws"; m.batches = {b};
    in.mods = {m};
    in.result = registry::compose(*in.schema, in.base, in.old, in.mods);
    const registry::EntryRef ref{"busy-hands:workshops", "faster-saws:kiln-saw"};
    expect(in.result.definitions.count(ref) == 1, "setup: the add composes");
    int defined = 0;
    in.added_guid = [](const auto&, const auto&) { return "12345678-1234-5678-9123-123456789abc"; };
    in.pin_definition = [](const auto&, const auto&, auto*) { return true; };
    in.define_entry = [&](const auto&, const auto&, auto*) { ++defined; return true; };
    registry_entries_prepare(&in);
    expect(in.result.definitions.count(ref) == 1 && in.pre_refused.empty(), "R9: the live install keeps a declared registry's added entry");
    expect(defined == 0 && in.entry_bodies.empty(), "R9: and defines nothing of it in the game");
    in.entry_registered = [](const registry::EntryRef& r, std::string* error) { *error = "not in the content store"; return r.registry == "items" || r.registry == "recipes"; };
    registry_live_install(std::move(in)); registry_live_world_begin(); apply_registry_files({});
    const auto result = registry_live_result();
    expect(result && std::find(result->added.begin(), result->added.end(), ref) != result->added.end() &&
               std::none_of(result->refused.begin(), result->refused.end(), [](const registry::Refusal& x) { return x.registry == "busy-hands:workshops"; }),
           "R9: the world's load keeps it (the content store is asked of game entries only)");
    // review-gate-g13 R10 (G13 INT3): a live change of a declared registry through kiln.registry.live is refused with where it
    // goes (kiln.registry.declared change), not as a restart ("the base did not read busy-hands:workshops.speed at start")
    uint64_t handle = 0; RegistryLiveReply reply; std::string text;
    expect(registry_live_begin(95, "faster-saws", 4, &handle) == KILN_OK, "setup: a live change");
    registry_live_submit(95, handle, R"({"ir":1,"mod":"faster-saws","stage":"alter","edits":[{"registry":"busy-hands:workshops","select":"faster-saws:kiln-saw","field":"speed","op":5}]})", &reply, &text);
    expect(reply.refused == 1 && text.find("kiln.registry.declared") != std::string::npos, ("R10: a declared registry's live edit is refused with where it goes: " + text).c_str());
    expect(text.find("RestartRequired") == std::string::npos, "R10: not as a restart");
    registry_live_revert(95, handle, &reply);
}
}
int main(int argc, char** argv) {
    g_registry_stack_guard = &fake_guard;  // the host has no game code to patch: the guard as on a build that has it
    std::vector<std::string> errors; g_regmap = std::make_shared<registry::map::RegMap>();
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errors)) return 2;
    const std::string which = argc > 1 ? argv[1] : "all";
    if (which == "all" || which == "baseline") baseline_cases();
    if (which == "all" || which == "recipe") recipe_baseline_case("server"), recipe_baseline_case("client");
    if (which == "all" || which == "lazy") lazy_case();
    if (which == "all" || which == "drop") drop_case();
    if (which == "all" || which == "declared") declared_case();  // review-gate-g13 R9, R10
    if (which == "all" || which == "toolwear") tool_wear_case();  // review-gate-g11b
    std::printf("registry-entry-review: %d checks, %d failed\n", review_checks, review_failures);
    return review_failures ? 1 : 0;
}
