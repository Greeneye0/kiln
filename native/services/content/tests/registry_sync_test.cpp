// SPDX-License-Identifier: MIT
// Real registry transactions -> layered store -> ContentSync's production export, over synthetic game memory.
// The wire/application half is ContentJoinTests.Registry_layers_resync_without_rejoining.
#define main registry_live_suite_main
#include "registry_live_test.cpp"
#undef main

namespace kc {
void sync_balance_world(uintptr_t resident);
ApplyResult sync_balance_apply(KilnOwner owner, const std::string& json);
void sync_item_world(uint32_t id, uintptr_t at);
bool sync_real_gd_ui_scale(uint8_t format, double v, int64_t* out);  // gamedata_packs.cpp's own (registry_sync_gamedata.cpp)
std::string ref_text(const uint8_t g[16]) { return guid_text(g); }
bool read_recipe_stacks(const Entry& e, uint32_t which, std::vector<KilnContentStack>* out) {
    const uintptr_t header = e.addr + (which == KILN_CONTENT_INPUTS ? RL.input : RL.output);
    int32_t offset = 0; uint32_t count = 0;
    if (!rdv(header, offset) || !rdv(header + 4, count) || count > 256) return false;
    out->clear();
    for (uint32_t i = 0; i < count; ++i) {
        const uintptr_t p = header + offset + i * (which == KILN_CONTENT_INPUTS ? RL.in_stride : RL.out_stride);
        KilnContentStack s{};
        if (which == KILN_CONTENT_INPUTS) {
            if (!rdv(p + RL.in_item, s.item) || !rdv(p + RL.in_count, s.count) || !rdv(p + RL.in_cat, s.category)) return false;
        } else if (!rdv(p + RL.out_item, s.item) || !rdv(p + RL.out_count, s.count)) return false;
        out->push_back(s);
    }
    return true;
}
} // namespace kc

int main() {
    std::vector<std::string> errors;
    g_regmap = std::make_shared<registry::map::RegMap>();
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errors)) return 1;
    try {
        world(); g_files.clear(); stage({});
        registry_live_world_begin(); apply_registry_files({});
        auto change = [](uint64_t owner, uint32_t point, int value) {
            uint64_t h = 0; RegistryLiveReply reply;
            check(registry_live_begin(owner, "sync", point, &h) == KILN_OK, "begin registry entry point");
            const auto ir = registry::json{{"ir", 1}, {"mod", "sync"}, {"stage", "alter"}, {"edits", registry::json::array({
                {{"registry", "items"}, {"select", "game:material_t1_wood_logs"}, {"field", "maxStack"}, {"op", value}},
                {{"registry", "recipes"}, {"select", "game:plank_recipe"}, {"field", "duration"}, {"op", value / 10.0}}
            })}}.dump();
            check(registry_live_submit(owner, h, ir, &reply, nullptr) == KILN_OK, "submit registry edits");
            check(registry_live_commit(owner, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit registry edits");
            return h;
        };
        auto snapshot = [](int value) {
            uint32_t fields = 0;
            const auto doc = registry::json::parse(export_changes_json(0, &fields));
            check(fields == 2, "both registry fields exported");
            check(doc["items"]["0x00000111"]["maxStackSize"] == value, "registry item layer reaches native sync export");
            check(doc["recipes"]["0x00000333"]["craftingDuration"] == value / 10.0, "registry recipe layer reaches native sync export");
        };
        auto first = change(77, 2, 90); // WorldLoad
        snapshot(90);
        auto later = change(88, 3, 120); // HotReload, client already joined
        snapshot(120);
        RegistryLiveReply reply;
        check(registry_live_revert(88, later, &reply) == KILN_OK, "remove later edit"); snapshot(90);
        check(registry_live_revert(77, first, &reply) == KILN_OK, "remove original edit");
        uint32_t fields = 99;
        auto empty = registry::json::parse(export_changes_json(0, &fields));
        check(fields == 0 && !empty.contains("items") && !empty.contains("recipes"), "removed registry edits leave no exported residue");
        // The real gd_value_slot records metadata, real gd_export emits it, and real gd_pack_sections applies it to a
        // separate client's resident table. Only the game's reflection/path facade is synthetic (registry_sync_gamedata.cpp).
        world();
        constexpr size_t server_at = 0x58000, client_at = 0x64000, asset_at = 0x68000;
        constexpr const char* guid = "82706b40-61b1-4b8f-8b23-dcec6971bda1";
        auto schema = std::make_shared<registry::Schema>(registry_schema());
        auto maps = std::make_shared<registry::map::RegMap>(*g_regmap);
        for (const char* field : {"levelCap", "xpPerLevel"}) {
            schema->registries.at("balance").fields.at(field).applies = registry::Applies::Now;
            maps->registries.at("balance").rows.at(field).backend = registry::map::Backend::Live;
        }
        RegistryLive balance;
        balance.schema = schema, balance.regmap = maps;
        balance.on_world_thread = [](uint32_t) { return true; };
        registry::BaseModel::Entry base_balance;
        base_balance.id = "game:balance";
        base_balance.fields["levelCap"] = registry::Value::integer(10);
        std::vector<registry::Value> xp;
        for (uint32_t i = 0; i < 5; ++i) {
            mem<uint32_t>(server_at + 0x1d8 + 4 * i, 100 * (i + 1));
            xp.push_back(registry::Value::integer(100 * (i + 1)));
        }
        mem<uint32_t>(server_at + 0x10, 10);
        base_balance.fields["xpPerLevel"] = registry::Value::of_list(std::move(xp));
        balance.base.registries["balance"] = {base_balance};
        balance.ids["balance|game:balance"] = guid;
        balance.decoded = {"balance.levelCap", "balance.xpPerLevel"};
        balance.result = registry::compose(*schema, balance.base, {}, {});
        balance.report = [](const registry::Result&, bool) {};
        registry_live_install(std::move(balance));
        sync_balance_world(A(server_at));
        registry_live_world_begin();
        uint64_t h = 0;
        check(registry_live_begin(77, "sync", 4, &h) == KILN_OK, "begin balance registry edit");
        check(registry_live_submit(77, h, R"({"ir":1,"mod":"sync","stage":"alter","edits":[
            {"registry":"balance","select":"game:balance","field":"levelCap","op":60},
            {"registry":"balance","select":"game:balance","field":"xpPerLevel[2]","op":1234}]})", &reply, nullptr) == KILN_OK,
            "submit balance scalar and scalar-list edit");
        check(registry_live_commit(77, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "commit balance edit: " + reply.reason);
        auto wire = registry::json::parse(export_changes_json(KILN_CONTENT_EXPORT_GAMEDATA, &fields));
        check(fields == 2 && wire["balance"][guid]["playerLevelCap"] == 60 && wire["balance"][guid]["experienceNeedPerLevel[2]"] == 1234,
              "real gd_export sends the resource GUID and per-leaf game member paths: " + wire.dump());
        check(!wire["balance"][guid].contains("levelCap") && !wire["balance"][guid].contains("xpPerLevel[2]"), "no registry vocabulary on the wire");
        registry_live_revert(77, h, &reply);
        auto removed = registry::json::parse(export_changes_json(KILN_CONTENT_EXPORT_GAMEDATA, &fields));
        check(fields == 0 && !removed.contains("balance"), "removing the registry edits exports no balance residue");
        store_reset(false, nullptr);
        for (uint32_t i = 0; i < 5; ++i) mem<uint32_t>(client_at + 0x1d8 + 4 * i, 100 * (i + 1));
        mem<uint32_t>(client_at + 0x10, 10), mem<uint32_t>(client_at + 0xb4, 3);
        mem<uint32_t>(asset_at + 0x10, 99), mem<uint32_t>(asset_at + 0x1e0, 9999);
        sync_balance_world(A(client_at));
        set_owner_label(99, "server sync");
        const auto result = sync_balance_apply(99, wire.dump());
        check(result.errors.empty() && result.applied == 2 && at<uint32_t>(client_at + 0x10) == 60 && at<uint32_t>(client_at + 0x1e0) == 1234,
              "the client applies the exported scalar and indexed leaf to its own resident bytes");
        check(at<uint32_t>(asset_at + 0x10) == 99 && at<uint32_t>(asset_at + 0x1e0) == 9999, "the client's separate asset override is not written");
        store_drop_owner(99); store_flush(nullptr);
        check(at<uint32_t>(client_at + 0x10) == 10 && at<uint32_t>(client_at + 0x1e0) == 300, "a server removal restores the client");
        registry::json local = {{"balance", {{guid, {{"skillPointsPerLevel", 9}}}}}};
        check(sync_balance_apply(CODE, local.dump()).applied == 1 && at<uint32_t>(client_at + 0xb4) == 9, "the client's local balance edit");
        // The exact reset shape AddResets creates for MatchServer (covered on the managed helper too).
        wire["balance"][guid]["skillPointsPerLevel"] = {{"mul", 1}};
        check(sync_balance_apply(99, wire.dump()).applied == 3 && at<uint32_t>(client_at + 0xb4) == 3,
              "MatchServer resets the client-only balance value to the game's original");
        store_drop_owner(99); store_flush(nullptr);
        check(at<uint32_t>(client_at + 0x10) == 10 && at<uint32_t>(client_at + 0x1e0) == 300 && at<uint32_t>(client_at + 0xb4) == 9,
              "leaving reverts the server owner and restores the local balance layer");
        // sync-over-edits: a mod built for the Gate on both sides edits a world table relatively. The server's state counts once and lies
        // over the client's own edits, whatever they are; what only the client changed stays, and leaving brings its own values back.
        store_drop_owner(CODE); store_flush(nullptr);
        auto table_edit = [&](const std::string& level_cap, const std::string& xp) {
            for (uint32_t i = 0; i < 5; ++i) mem<uint32_t>(client_at + 0x1d8 + 4 * i, 100 * (i + 1));
            mem<uint32_t>(client_at + 0x10, 10);
            registry_live_world_begin();
            uint64_t edit = 0;
            check(registry_live_begin(77, "sync", 4, &edit) == KILN_OK && registry_live_submit(77, edit, R"({"ir":1,"mod":"sync","stage":"alter","edits":[
                      {"registry":"balance","select":"game:balance","field":"levelCap","op":)" + level_cap +
                      R"(},{"registry":"balance","select":"game:balance","field":")" + xp + "}]}", &reply, nullptr) == KILN_OK &&
                      registry_live_commit(77, edit, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied,
                  "the world table edit lands: " + reply.reason);
            return edit;
        };
        auto table = [&] {
            std::string t = std::to_string(at<uint32_t>(client_at + 0x10)) + ":";
            for (uint32_t i = 0; i < 5; ++i) t += " " + std::to_string(at<uint32_t>(client_at + 0x1d8 + 4 * i));
            return t;
        };
        auto two_sides = [&](const std::string& cap, const std::string& xp, const std::string& client_cap, const std::string& client_xp,
                             const std::string& joined, const std::string& what) {
            const auto there = table_edit(cap, xp);
            const auto state = export_changes_json(KILN_CONTENT_EXPORT_GAMEDATA, &fields);
            registry_live_revert(77, there, &reply);
            store_reset(false, nullptr);
            const auto here = table_edit(client_cap, client_xp);
            const std::string own = table();
            const auto r = sync_balance_apply(99, state);
            check(r.errors.empty() && table() == joined, what + ": the client has " + table() + ", want " + joined);
            store_drop_owner(99); store_flush(nullptr);
            check(table() == own, what + ", left: " + table() + ", own values " + own);
            registry_live_revert(77, here, &reply);
            store_reset(false, nullptr);
        };
        registry_live_revert(77, h, &reply);
        store_reset(false, nullptr);
        g.in->generations["sync"] = 1;  // built for the Gate
        two_sides(R"({"mul":2})", R"(xpPerLevel[1]","op":{"mul":2})", R"({"mul":2})", R"(xpPerLevel[1]","op":{"mul":2})", "20: 100 400 300 400 500",
                  "a world table, mul 2 on both sides");
        two_sides(R"({"mul":3})", R"(xpPerLevel[*]","op":{"mul":2})", "77", R"(xpPerLevel[*]","op":{"mul":5})", "30: 200 400 600 800 1000",
                  "a world table, another local config");
        two_sides(R"({"mul":2})", R"(xpPerLevel[1]","op":{"mul":2})", R"({"mul":2})", R"(xpPerLevel[4]","op":7)", "20: 100 400 300 400 7",
                  "a level only the client changed stays its own");
        // An item's perks from an older mod's itemdata rule or a GameDataEntry write: the state names the slots that differ from the game's
        // (here one), and the client's list is the server's whole, not the server's first perk before the client's second
        sync_item_world(WOOD, A(WOOD_AT));
        auto perks = [&] {
            std::string t;
            for (size_t i = 0; i < 3; ++i)
                t += (i ? " " : "") + guid_text(g_arena + WOOD_AT + 0x30 + 16 * i).substr(0, 8) + "/" + std::to_string(at<uint32_t>(WOOD_AT + 0x80 + 4 * i) != 0);
            return t;
        };
        std::memcpy(g_arena + WOOD_AT + 0x30, P1, 16), mem<uint32_t>(WOOD_AT + 0x80, 0x901);
        std::memset(g_arena + WOOD_AT + 0x40, 0, 64), std::memset(g_arena + WOOD_AT + 0x84, 0, 16);
        const std::string item = "0x00000111", p1 = guid_text(P1), p2 = guid_text(P2);
        const auto rule = [&](registry::json slots) { slots["@refs"] = true; return registry::json{{"itemdata", {{item, slots}}}}.dump(); };
        check(sync_balance_apply(CODE, rule({{"perkReferences[0]", p2}, {"perkReferences[1]", p1}})).errors.empty(), "the client's own two perks");
        const std::string own_perks = perks();
        const auto sent = sync_balance_apply(99, rule({{"perkReferences[0]", p2}}));
        const std::string none = guid_text(std::array<uint8_t, 16>{}.data()).substr(0, 8) + "/0";
        check(sent.errors.empty() && perks() == p2.substr(0, 8) + "/1 " + none + " " + none, "the server's one perk, no second: " + perks());
        // one item's perks in two parts of a state (a slot is named by the service that wrote it first on the server): the later part leaves
        // what the earlier one set
        store_drop_owner(99); store_flush(nullptr);
        const auto part1 = sync_balance_apply(99, rule({{"perkReferences[0]", p2}})), part2 = sync_balance_apply(99, rule({{"perkReferences[2]", p2}}));
        check(part1.errors.empty() && part2.errors.empty() && perks() == p2.substr(0, 8) + "/1 " + none + " " + p2.substr(0, 8) + "/1",
              "the server's perks sent in two parts: " + perks());
        store_drop_owner(99); store_flush(nullptr);
        check(perks() == own_perks, "left: the client's own perks: " + perks() + ", " + own_perks);
        // attr-gear: a tooltip row's number from its config's value by the row's format (kiln.gamedata's own ui_scale), as the game's
        // data holds them (client 27234833): a fishing sword's -350 ms Stamina Regeneration Delay row holds -350 (DurationMilliseconds
        // x1, it was x1000), Draw Speed 1.0 s is 1000 ms, a wand's Overcharge 0.12 is 12 %, Parry Power 0.7 shows 1
        int64_t shown = 0;
        check(sync_real_gd_ui_scale(3, -350, &shown) && shown == -350, "DurationMilliseconds rows hold the config's ms as is");
        check(sync_real_gd_ui_scale(2, 1.0, &shown) && shown == 1000, "Duration rows show the config's seconds in ms");
        check(sync_real_gd_ui_scale(1, 0.12, &shown) && shown == 12, "Percentage rows x100");
        check(sync_real_gd_ui_scale(0, 0.7, &shown) && shown == 1, "Normal rows round");
        std::printf("registry-sync-test: %d checks passed\n", checks);
        return 0;
    } catch (const std::exception& e) { std::printf("registry-sync-test: FAIL %s (%d checks passed)\n", e.what(), checks); return 1; }
}
