// SPDX-License-Identifier: MIT
// kiln.content registry stage, host test: the registry line review's findings on the stage runner (out/registry-review,
// R1-R5, moved here). Harness as registry_stage_test.cpp. registry_stage_review_test.sh builds and runs it.
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <cstring>
#include <future>
#include <mutex>
#include <set>
#include <stdexcept>
#include <thread>

#include "../registry/boot_hooks.h"
#include "../registry/declared.h"
#include "../registry/schema_ir.h"
#include "../registry/stage.h"
#include "../registry/report_writer.h"
#include "../registry/stage_owner.h"

namespace kc {
std::string guid_text(const uint8_t g[16]);
bool guid_parse(const std::string& s, uint8_t out[16]);
namespace rbtest {
void balance_type();  // keen::BalancingTable {playerLevelCap u32 +0, skillPointsPerLevel u32 +4}, 8 bytes
}
}  // namespace kc

namespace {
using namespace kc::registry;
int checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++checks;
}
std::string g(int n) {
    char b[40];
    std::snprintf(b, sizeof b, "%08x-0000-4000-8000-%012x", n, n);
    return b;
}
KilnAssetKey key_of(const std::string& guid, const std::string& type) {
    KilnAssetKey k{};
    kc::guid_parse(guid, k.guid);
    k.type = kiln::boot_gd::fnv1a32(type);
    return k;
}
const char* kBalance = "82706b40-61b1-4b8f-8b23-dcec6971bda1";
const std::string kExe = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2";

struct TreeView final : kiln::boot_view::BaseView {
    std::map<std::string, json> values;
    std::map<std::string, std::vector<std::string>> types;
    std::set<std::string> served;
    bool released = false;
    const char* source() const override { return "live"; }
    bool ready(std::string*) override { return true; }
    std::string digest() override {
        std::string d;
        for (const std::string& s : served) d += s + values[s].dump();
        return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(d));
    }
    KilnResult tree(std::string_view q, size_t cap, size_t, uint64_t, std::string* out, size_t* req, size_t*, std::string* why) override {
        const std::string guid(q.substr(9, 36));
        const auto it = values.find(guid);
        if (it == values.end()) return *why = "none", KILN_ERR_NOT_FOUND;
        const std::string text = json{{"value", it->second}}.dump();
        if (text.size() + 1 > cap) return *req = text.size() + 1, KILN_ERR_BUFFER_TOO_SMALL;
        served.insert(guid);
        *out = text;
        return KILN_OK;
    }
    KilnResult bytes(const KilnAssetKey&, size_t, std::string*, std::string* why) override { return *why = "trees", KILN_ERR_UNAVAILABLE; }
    void release() override { released = true; }
    void add(const std::string& type, const std::string& guid, json v) {
        types[type].push_back(guid);
        values[guid] = std::move(v);
    }
};

TreeView world() {
    TreeView v;
    auto item = [&](int n, const std::string& name, int stack) {
        v.add("keen::ItemInfo", g(n), {{"itemId", 1000 + n}, {"objectId", g(n)}, {"debugName", name}, {"maxStackSize", stack}, {"rarity", "Common"},
                                       {"fuelSetup", {{"burnTime", 15.0}, {"isSet", true}}},
                                       {"damageSetup", {{"dmgMod", 0.0}, {"speedMod", 1.0}, {"isSet", false}}}, {"itemLevelRange", {{"minLevel", 1}, {"maxLevel", 1}}}});
    };
    item(1, "Material_T1_Wood_Logs", 10);
    item(2, "Plank", 20);
    json in = {{"itemStack", {{"item", 1001}, {"itemRef", g(1)}, {"count", 3}}}, {"inputItemCategory", {{"category", 0}, {"categoryRef", "none"}, {"count", 0}}}};
    v.add("keen::RecipeRegistryResource", g(100),
          {{"recipes", json::array({{{"debugName", "Craft_Planks"}, {"recipeGuid", g(101)}, {"recipeId", 5001}, {"input", json::array({in})},
                                     {"output", json::array({{{"item", 1002}, {"itemRef", g(2)}, {"count", 1}}})}, {"craftingDuration", 2.0}}})},
           {"inputCategories", json::array()}});
    v.add("keen::LootableItemsResource", g(200), {{"items", json::array({{{"itemId", 1002}, {"stackSizeMin", 1}, {"stackSizeMax", 2}}})}});
    v.add("keen::ecs::DefaultInventoryResource", g(300), {{"rootGroup", {{"stacks", json::array({{{"item", 1002}, {"itemRef", g(2)}, {"countMin", 1}, {"countMax", 1}, {"spawnProbability", 1.0}, {"weight", 1.0}}})}}}});
    v.add("keen::ecs::TemplateResource", g(400), {{"name", "Chest_A"}, {"components", json::array({{{"$type", "DefaultInventory"}, {"defaultInventory", g(300)}}})}});
    v.add("keen::BalancingTable", kBalance, {{"playerLevelCap", 50}, {"skillPointsPerLevel", 2}, {"genericWeaponSeed", 10.0}, {"powerCreepWeapon", 0.15},
                                             {"armorSetup", {{"offset", 23.0}, {"gradient", 15.0}}}});
    return v;
}

struct Files {
    std::map<std::string, std::string> data;
    std::string report;
    std::vector<std::string> log;
};

stage::Env env_of(TreeView* view, Files* files, const std::string& regmap_dir, std::vector<stage::Env::DataFile> (*data)(const Schema&)) {
    stage::Env e;
    e.side = "server", e.exe_sha256 = kExe, e.kiln_version = "0.2.0-test", e.pid = 7;
    e.now = [] { return std::string("2026-11-21T00:00:00Z"); };
    e.source = [view](std::string*) {
        return model::tree_source(*view, [view](const std::string& type, std::vector<KilnAssetKey>* out, std::string*) {
            for (const std::string& gu : view->types[type]) out->push_back(key_of(gu, type));
            return true;
        });
    };
    e.regmap = [regmap_dir](map::RegMap* out, std::vector<std::string>* errs) { return map::load_dir(regmap_dir, "server", kExe, out, errs); };
    e.data = data;
    e.folders = [] { return std::vector<std::pair<std::string, std::string>>{{"oldmod", "1.0.0"}, {"bigmod", "2.0.0"}, {"late", "1.0.0"}}; };
    e.write_report = [files](const std::string& t) { return files->report = t, true; };
    e.write_data = [files](const std::string& rel, const std::string& t) { return files->data[rel] = t, true; };
    e.read_data = [files](const std::string& rel) -> std::optional<std::string> {
        const auto it = files->data.find(rel);
        if (it == files->data.end()) return std::nullopt;
        return it->second;
    };
    e.log = [files](int level, const std::string& l) { files->log.push_back(std::to_string(level) + " " + l); };
    return e;
}

std::vector<stage::Env::DataFile> sections(const Schema& schema) {
    const std::string big = R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:plank"}, "field": "maxStack", "op": {"mul": 4}},
        {"registry": "items", "select": {"id": "game:plank"}, "field": "fuel.burnTime", "op": 30},
        {"registry": "balance", "select": {"id": "game:balance"}, "field": "levelCap", "op": 60},
        {"registry": "items", "entry": "remove", "select": {"id": "game:material_t1_wood_logs"}}]}})";
    const std::string late = R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:plank"}, "field": "maxStack", "op": {"mul": 2}}]}})";
    auto out = stage::read_sections("bigmod", "2.0.0", {{"content/b.json", big}, {"content/a.json", "{\"items\": {}}"}}, schema);
    auto l = stage::read_sections("late", "1.0.0", {{"content/x.json", late}}, schema);
    out.insert(out.end(), l.begin(), l.end());
    return out;
}

std::vector<boothook::OldDoc> old_patch() {
    boothook::OldDoc d;
    d.mod = "oldmod", d.key = "cap";
    d.res = key_of(kBalance, "keen::BalancingTable");
    d.type = "keen::BalancingTable";
    d.sets = {{"playerLevelCap", 55}, {"skillPointsPerLevel", {{"mul", 2}}}};
    return {d};
}

std::vector<stage::Env::DataFile> no_sections(const Schema&) { return {}; }
std::vector<stage::Env::DataFile> items_only(const Schema& schema) {
    return stage::read_sections("late", "1.0.0", {{"content/x.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:plank"}, "field": "maxStack", "op": {"mul": 2}}]}})"}}, schema);
}

// R1: a mod folder with a data section that Kiln.Host's load order does not name (Kiln.Host did not load it: wrong side,
// a missing dependency, an incompatible version) still has its registry edits applied. Data packs skip such a mod
// (content.cpp apply_packs -> order_packs); the stage runs it last instead.
void skipped_mod_data_applied(const std::string& dir) {
    TreeView view = world();
    Files files;
    stage::Runner r(env_of(&view, &files, dir, &sections));
    check(r.set_order(R"([{"mod":"bigmod","version":"2.0.0"}])") == KILN_OK, "set_order (Kiln.Host loaded bigmod only)");
    r.run({});
    r.finish({});
    const json rep = json::parse(files.report);
    bool late = false;
    for (const auto& o : rep["order"]) late = late || o["mod"] == "late";
    check(!late, "a mod Kiln.Host did not load is not in the stage: order = " + rep["order"].dump());
    check(rep.dump().find("\"result\":80") != std::string::npos, "maxStack is bigmod's x4 only (80), not x4 then late's x2 (160)");
    check(rep.dump().find("Kiln.Host did not load the mod on this side") != std::string::npos, "the skipped mod's file is named with the reason");
}

std::vector<stage::Env::DataFile> client_side(const Schema& schema) {
    auto out = items_only(schema);
    for (auto& f : out) f.side = "client";
    return out;
}
// R1b: without Kiln.Host's order (the folders'), a data mod for the other side is skipped and named
void other_side_mod_skipped(const std::string& dir) {
    TreeView view = world();
    Files files;
    stage::Runner r(env_of(&view, &files, dir, &client_side));
    r.run({});
    r.finish({});
    const json rep = json::parse(files.report);
    check(rep.dump().find("the mod is for the client side, this is the server") != std::string::npos, "the client mod is skipped with its reason");
    check(rep.dump().find("\"result\":40") == std::string::npos, "its maxStack edit is not applied");
}

std::vector<stage::Env::DataFile> server_side(const Schema& schema) {
    auto out = sections(schema);
    for (auto& f : out) f.side = "server";
    return out;
}
// R1c (recheck N1): on a game client Kiln.Host's registry order includes side "server" mods (RegistryHost's order resolves
// with hosted server mods on by default), because a hosted world's server runs in the client process. With Kiln.Host's
// order the stage decides by membership in that order only; the side check is for the folders' order (no .NET).
void hosting_client_keeps_ordered_server_mods(const std::string& dir) {
    TreeView view = world();
    Files files;
    stage::Env env = env_of(&view, &files, dir, &server_side);
    env.side = "client";
    stage::Runner r(std::move(env));
    check(r.set_order(R"([{"mod":"bigmod","version":"2.0.0"},{"mod":"late","version":"1.0.0"}])") == KILN_OK, "set_order: Kiln.Host's order on a client with hosted server mods");
    r.run({});
    r.finish({});
    const json rep = json::parse(files.report);
    check(rep.dump().find("\"result\":160") != std::string::npos,
          "the server mods Kiln.Host ordered apply on the client (maxStack x4 then x2 = 160); refused: " + rep["refused"].dump().substr(0, 400));
}

// R2: the id table of a build is written once, when it is missing; a later start with registry content (cache miss)
// overwrites it with only the registries that start decoded.
void id_table_overwritten(const std::string& dir) {
    TreeView view = world();
    Files files;
    { stage::Runner r(env_of(&view, &files, dir, &no_sections)); r.run({}); r.finish({}); }
    const std::string rel = "ids-server-" + kExe + ".json";
    const json first = json::parse(files.data.at(rel));
    check(first["registries"].contains("recipes") && first["registries"].contains("items"), "the first start writes the full table: " + first["registries"].dump().substr(0, 200));
    TreeView view2 = world();
    Files files2;
    files2.data = files.data;
    { stage::Runner r(env_of(&view2, &files2, dir, &items_only)); r.run({}); r.finish({}); }
    const json second = json::parse(files2.data.at(rel));
    std::string regs;
    for (auto it = second["registries"].begin(); it != second["registries"].end(); ++it) regs += it.key() + " ";
    check(second["registries"].contains("recipes"), "a later start keeps the full id table (registries now: " + regs + ")");
}

// The per-build id table is complete whatever starts first (ruling 2026-11-21 19:11: written once per build when missing,
// also without registry content): since the lazy start (5abb8783) the unused-start table left out the reference tables
// that only a decode of references listed (perks, input categories), and so did a start whose content needs no reference.
void id_table_lists_reference_tables(const std::string& dir) {
    auto with_refs = [] {
        TreeView v = world();
        v.add("keen::Perk", g(900), {{"debugName", "Perk_Strong"}});
        json& reg = v.values[g(100)];
        reg["inputCategories"] = json::array({{{"debugName", "Wood"}, {"inputCategoryId", 77}}});
        // dev.32: the stations (keyed by GUID) and the skill nodes (no GUID: "#<node id>") are schema registries too
        v.add("keen::WorkshopRegistryResource", g(500),
              {{"workshops", json::array({{{"isNpc", false}, {"workshopGuid", g(501)}, {"workshopId", 0x4da88f73}, {"item", 0}, {"itemRef", "none"}}})}});
        v.add("keen::SkillTreeResource", g(600), {{"nodes", json::array({{{"id", 0x4475e8dd}, {"costs", 3}, {"maxLevel", 0}}})}});
        return v;
    };
    const std::string rel = "ids-server-" + kExe + ".json";
    for (auto data : {&no_sections, &items_only}) {
        TreeView view = with_refs();
        Files files;
        { stage::Runner r(env_of(&view, &files, dir, data)); r.run({}); r.finish({}); }
        const json t = json::parse(files.data.at(rel));
        const std::string what = data == &no_sections ? "an unused start" : "a start whose content needs no reference";
        check(t["registries"].contains("perks") && t["registries"]["perks"].contains(g(900)),
              what + " lists the perks in the build's id table: " + t["registries"].dump().substr(0, 300));
        check(t["registries"].contains("inputCategories") && t["registries"]["inputCategories"].size() == 1,
              what + " lists the input categories in the build's id table: " + t["registries"].dump().substr(0, 300));
        check(t["registries"].contains("items") && t["registries"].contains("drops"), what + " keeps every schema registry");
        check(t["registries"].contains("stations") && t["registries"]["stations"].value(g(501), "") == "game:station_4da88f73" &&
                  t["registries"].contains("skills") && t["registries"]["skills"].value("#" + std::to_string(0x4475e8ddu), "") == "game:skill_4475e8dd",
              what + " lists the stations and the skill nodes: " + t["registries"].value("skills", json::object()).dump() + " " +
                  t["registries"].value("stations", json::object()).dump());
    }
}

// R3: a submit whose owner Kiln cannot bind (t_submit passes bound_mod(owner) == "" for a revoked or unknown owner, or an
// owner whose id is no mod id) is accepted under whatever mod the batch names.
void submit_unbound_owner(const std::string& dir) {
    TreeView view = world();
    Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint32_t a = 0, b = 0;
    std::string rep;
    const KilnResult rc = r.submit(77, "", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":{"id":"game:plank"},"field":"maxStack","op":1}]})", &a, &b, &rep);
    check(rc != KILN_OK, "a batch from an owner with no bound mod is refused (rc " + std::to_string(rc) + ", accepted " + std::to_string(a) + ")");
}

// R4: kiln_registry.h: subscribe_ready's fn "runs at START ... and at each WORLDLOAD". Only START is delivered.
void worldload_ready_event(const std::string& dir) {
    TreeView view = world();
    Files files;
    stage::Runner r(env_of(&view, &files, dir, &sections));
    std::function<void(const Result&, bool)> live_report;
    const Result* live_result = nullptr;
    r.set_live([&](const stage::LiveHandoff& h) { live_report = h.report, live_result = h.result; });
    std::vector<stage::Phase> seen;
    uint64_t h = 0;
    check(r.subscribe_ready(5, [&](stage::Phase p, uint64_t) { seen.push_back(p); return true; }, &h) == KILN_OK, "subscribe_ready");
    r.run({});
    r.finish({});
    live_report(*live_result, true);  // the live back-end applied the live fields at a world load
    check(r.phase() == stage::Phase::WorldLoad, "phase worldLoad");
    check(seen.size() == 2 && seen[1] == stage::Phase::WorldLoad, "the ready callback saw START and WORLDLOAD (saw " + std::to_string(seen.size()) + " event(s))");
    const auto generation = r.generation();
    Result late = *live_result;
    late.fields.at({"items", "game:plank", "maxStack"}).result = Value::integer(42);
    live_report(late, false);
    std::string value;
    check(r.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "42", "a late refresh updates the resolved view");
    check(r.generation() == generation && seen.size() == 2, "a late refresh keeps the generation and sends no ready event");
}
// Owner 11-26 (registry-followups review Q1): a live report's JSON and state/registry.json are made off the publishing (world
// tick) thread. With env.post_report set, a live publish only queues; report_json() is already the newest report; the
// writer writes the newest report once, however many publishes queued before it ran.
void live_report_written_off_thread(const std::string& dir) {
    TreeView view = world();
    Files files;
    auto env = env_of(&view, &files, dir, &sections);
    std::vector<std::function<void()>> posted;
    std::thread::id writer;
    env.post_report = [&](std::function<void()> fn) { posted.push_back(std::move(fn)); };
    int writes = 0;
    auto write = env.write_report;
    env.write_report = [&, write](const std::string& t) { ++writes; writer = std::this_thread::get_id(); return write(t); };
    stage::Runner r(env);
    std::function<void(const Result&, bool)> live_report;
    const Result* live_result = nullptr;
    r.set_live([&](const stage::LiveHandoff& h) { live_report = h.report, live_result = h.result; });
    r.run({});
    r.finish({});
    const std::string start_file = files.report;
    check(writes == 1 && posted.empty() && json::parse(start_file)["phase"] == "start", "the start's report is written at once");
    live_report(*live_result, true);
    Result late = *live_result;
    late.fields.at({"items", "game:plank", "maxStack"}).result = Value::integer(42);
    live_report(late, false);
    check(writes == 1 && files.report == start_file, "a live publish neither builds nor writes state/registry.json on its thread (" + std::to_string(writes) + " write(s))");
    check(posted.size() == 2, "each live publish queues the writer (" + std::to_string(posted.size()) + ")");
    std::string text;
    check(r.report_json(&text) == KILN_OK && json::parse(text)["phase"] == "worldLoad" && json::parse(text)["generation"] == r.generation(),
          "report_json gives the newest report before the writer ran");
    std::thread([&] { for (auto& fn : posted) fn(); }).join();
    check(writes == 2, "the writer writes the newest report once for two queued publishes (" + std::to_string(writes) + " write(s))");
    check(writer != std::this_thread::get_id(), "state/registry.json is written on the writer's thread");
    check(json::parse(files.report)["phase"] == "worldLoad" && json::parse(files.report)["generation"] == r.generation(),
          "the file holds the newest report");
    std::string again;
    check(r.report_json(&again) == KILN_OK && json::parse(again) == json::parse(files.report), "report_json and the file agree after the writer ran");
}
// The service's writer (registry/report_writer.h, Env.post_report in stage_service.cpp): a real thread, the newest report.
void report_writer_thread(const std::string& dir) {
    TreeView view = world();
    Files files;
    auto env = env_of(&view, &files, dir, &sections);
    kc::registry::ReportWriter writer;
    std::mutex mu;
    std::set<std::thread::id> threads;
    int writes = 0;
    env.post_report = [&](std::function<void()> fn) { writer.post(std::move(fn)); };
    auto write = env.write_report;
    env.write_report = [&, write](const std::string& t) {
        std::lock_guard l(mu);
        ++writes, threads.insert(std::this_thread::get_id());
        return write(t);
    };
    stage::Runner r(env);
    std::function<void(const Result&, bool)> live_report;
    const Result* live_result = nullptr;
    r.set_live([&](const stage::LiveHandoff& h) { live_report = h.report, live_result = h.result; });
    r.run({});
    r.finish({});
    live_report(*live_result, true);
    for (int i = 0; i < 20; ++i) live_report(*live_result, false);
    writer.wait_idle();
    std::lock_guard l(mu);
    check(writes >= 2 && writes <= 22, "the writer wrote the live reports (" + std::to_string(writes) + " write(s) for 21 publishes)");
    check(threads.size() == 2 && threads.count(std::this_thread::get_id()), "the start's report on the stage thread, the live ones on the writer's");
    check(json::parse(files.report)["phase"] == "worldLoad" && json::parse(files.report)["generation"] == r.generation(), "the file holds the newest report");
}
// Review of Q1 (11-26): the writer makes the report's text outside the runner's lock. The tick takes that lock every step
// (kiln.registry status with a runtime author: counts, generation), for reads and for the next publish, so it must never
// wait while the writer dumps a large report (host bench: 51 ms at 10,000 fields, 87 ms at 40,000). The best of three runs
// keeps a descheduled poller from failing it; held, every run waits about the whole dump.
void live_report_text_outside_the_lock(const std::string& dir) {
    using clk = std::chrono::steady_clock;
    auto ms_since = [](clk::time_point t) { return std::chrono::duration<double, std::milli>(clk::now() - t).count(); };
    TreeView view = world();
    Files files;
    auto env = env_of(&view, &files, dir, &sections);
    std::vector<std::function<void()>> posted;
    env.post_report = [&](std::function<void()> fn) { posted.push_back(std::move(fn)); };
    stage::Runner r(env);
    std::function<void(Result, bool)> live_report;
    const Result* live_result = nullptr;
    r.set_live([&](const stage::LiveHandoff& h) { live_report = h.report, live_result = h.result; });
    r.run({});
    r.finish({});
    Result big = *live_result;
    for (int i = 0; i < 3000; ++i) {  // code writers over every field, as BigStacks-like mods write: a report of several MB
        FieldOutcome fo;
        fo.base = Value::integer(20);
        for (int k = 0; k < 4; ++k) {
            ChainRow c;
            c.kind = WriterKind::Code, c.mod = "writer" + std::to_string(k), c.who = c.mod + ": " + std::string(400, 'x');
            c.op.set = true, c.op.value = c.after = Value::integer(100 + k);
            fo.chain.push_back(std::move(c));
        }
        fo.result = Value::integer(103), fo.winner = "writer3";
        big.fields[{"items", "game:item_" + std::to_string(i), "maxStack"}] = std::move(fo);
    }
    const json doc = report_json(generated_schema(), big, {});
    const auto t = clk::now();
    const size_t bytes = doc.dump().size();
    const double dump_ms = ms_since(t);
    double best = 1e9;
    for (int run = 0; run < 3; ++run) {
        posted.clear();
        live_report(big, false);
        std::atomic<bool> done{false};
        std::thread writer([&] {
            for (auto& fn : posted) fn();
            done = true;
        });
        double longest = 0;
        while (!done) {
            const auto g0 = clk::now();
            (void)r.generation();
            longest = std::max(longest, ms_since(g0));
        }
        writer.join();
        best = std::min(best, longest);
    }
    check(posted.size() == 1 && json::parse(files.report)["generation"] == r.generation(), "the writer wrote the big report");
    check(best < dump_ms / 3, "a runner call on the tick waits " + std::to_string(best) + " ms while the writer dumps a " +
                                  std::to_string(bytes / 1024) + " KB report (its dump: " + std::to_string(dump_ms) + " ms)");
}
// Review of Q1: a byte that is not UTF-8 in a live report (a code writer's label as a plugin gave it) used to throw from
// nlohmann's dump on the publishing thread; now report_json (the kiln.registry C ABI getter, Kiln.Host's reload replies)
// would throw it across the C boundary, and the writer would leave registry.json stale. The report is still made and
// written, the byte replaced (U+FFFD).
void live_report_bad_utf8(const std::string& dir) {
    TreeView view = world();
    Files files;
    auto env = env_of(&view, &files, dir, &sections);
    std::vector<std::function<void()>> posted;
    env.post_report = [&](std::function<void()> fn) { posted.push_back(std::move(fn)); };
    stage::Runner r(env);
    std::function<void(Result, bool)> live_report;
    const Result* live_result = nullptr;
    r.set_live([&](const stage::LiveHandoff& h) { live_report = h.report, live_result = h.result; });
    r.run({});
    r.finish({});
    Result late = *live_result;
    ChainRow c;
    c.kind = WriterKind::Code, c.mod = "plugin", c.who = "plugin: stacks \xff\xfe x4";
    c.op.set = true, c.op.value = c.after = Value::integer(80);
    late.fields.at({"items", "game:plank", "maxStack"}).chain.push_back(c);
    live_report(late, true);
    std::string text;
    KilnResult rc = KILN_ERR_UNAVAILABLE;
    try {
        rc = r.report_json(&text);
    } catch (const std::exception& e) {
        check(false, std::string("report_json throws: ") + e.what());
    }
    check(rc == KILN_OK && text.find("stacks \xEF\xBF\xBD\xEF\xBF\xBD x4") != std::string::npos, "report_json has the report, the bytes replaced");
    try {
        for (auto& fn : posted) fn();
    } catch (const std::exception& e) {
        check(false, std::string("the writer throws: ") + e.what());
    }
    check(json::parse(files.report)["generation"] == r.generation() && files.report.find("\xEF\xBF\xBD") != std::string::npos,
          "registry.json holds the newest report, the bytes replaced");
}
// Review of Q1: the service's writer thread is never joined (a DLL detach at exit never waits), so a report it has not
// written when the process ends (a server stopped right after a late rebuild or a pack reload) would be lost; kiln.content's
// exit step (KilnPluginInfo.on_unload, stage_service.cpp flush_reports) waits for it, bounded.
void report_writer_flush() {
    kc::registry::ReportWriter writer;
    std::mutex mu;
    std::condition_variable cv;
    bool release = false;
    int ran = 0;
    writer.post([&] {
        std::unique_lock l(mu);
        cv.wait(l, [&] { return release; });
        ++ran;
    });
    check(!writer.flush(std::chrono::milliseconds(50)), "flush gives up after its time while a write runs");
    writer.post([&] {
        std::lock_guard l(mu);
        ++ran;
    });
    {
        std::lock_guard l(mu);
        release = true;
    }
    cv.notify_all();
    check(writer.flush(std::chrono::seconds(30)), "flush returns once the running and the pending write are done");
    {
        std::lock_guard l(mu);
        check(ran == 2, "both writes ran before flush returned (" + std::to_string(ran) + ")");
    }

    // Both completed and displaced job captures must be destroyed outside ReportWriter::mu_ (calling writer.runs() in
    // the destructor deadlocks immediately if mu_ is held).
    struct Probe {
        kc::registry::ReportWriter* w;
        std::atomic<int>* destroyed;
        Probe(kc::registry::ReportWriter* w, std::atomic<int>* d) : w(w), destroyed(d) {}
        Probe(const Probe&) = delete;
        ~Probe() {
            (void)w->runs();
            destroyed->fetch_add(1, std::memory_order_acq_rel);
        }
    };
    std::atomic<int> destroyed{0};
    {
        std::lock_guard l2(mu);
        release = false;
    }
    writer.post([&] {
        std::unique_lock l2(mu);
        cv.wait(l2, [&] { return release; });
    });
    auto p_displaced = std::make_shared<Probe>(&writer, &destroyed);
    auto p_completed = std::make_shared<Probe>(&writer, &destroyed);
    writer.post([p = std::move(p_displaced)] {}, kc::registry::ReportWriter::Job::Plan);
    writer.post([p = std::move(p_completed)] {}, kc::registry::ReportWriter::Job::Plan);
    check(destroyed.load(std::memory_order_acquire) == 1, "displaced job capture destroyed outside ReportWriter::mu_");
    {
        std::lock_guard l2(mu);
        release = true;
    }
    cv.notify_all();
    check(writer.flush(std::chrono::seconds(30)), "flush returns after completed job capture destroyed outside ReportWriter::mu_");
    check(destroyed.load(std::memory_order_acquire) == 2, "completed job capture destroyed outside ReportWriter::mu_");
}
Files warm_id_table(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner runner(env_of(&view, &files, dir, &no_sections));
    runner.run({}); runner.finish({});
    return files;
}
void unused_live_base_is_lazy(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    auto source = env.source; int opens = 0;
    env.source = [&](std::string* why) { ++opens; return source(why); };
    stage::Runner runner(std::move(env)); stage::LiveHandoff live;
    runner.set_live([&](const stage::LiveHandoff& handoff) { live = handoff; });
    runner.run({}); runner.finish({});
    check(opens == 0 && live.base->registries.empty() && live.decoded->empty(),
          "without registry users and with the build's id table, startup neither opens nor fully decodes the archive");
    check(bool(live.prepare), "an unused registry still supports explicit first-use preparation");
    stage::LiveData a, b; std::string whyA, whyB; bool okA = false, okB = false;
    std::thread one([&] { okA = live.prepare(&a, &whyA); });
    std::thread two([&] { okB = live.prepare(&b, &whyB); });
    one.join(); two.join();
    check(okA && okB && opens == 1 && !a.ids.empty() && a.ids == b.ids,
          "concurrent first-use requests share one serialized archive preparation");
    check(a.decoded.count("items.maxStack") && a.base.registries.at("items").size() == 2,
          "the lazy copied model includes stable fields and ids for native/manual users");
    // stage-raw-uaf: the snapshot points into no destroyed model; its raw resolver owns what it reads (ASan: no use after free)
    std::string why;
    check(a.base.raw && !a.base.raw("items", "game:plank", "damagesetup.dmgmod", &why) && why == "not read in this start",
          "the stable live snapshot's raw resolver answers after its model is gone: " + why);
}
// stage-raw-uaf: an eager start's base keeps the raw resolver its model gave it (fill: BaseModel::raw). That model is run()'s own
// and is gone when the stage returns, and the live back-end composes the stage's raw edits again over the handed-over base: an
// older front-end's entry adopted at a world's start (registry_entries_adopt: an add batch, then compose over in.base, a copy of
// the handoff's), a live change. A raw path that is no Kiln field's member resolves through that resolver then, so it must own
// what it reads (it read the destroyed model: ASan heap-use-after-free) and give what the stage's composition gave.
std::vector<stage::Env::DataFile> raw_sections(const Schema& schema) {
    return stage::read_sections("late", "1.0.0", {{"content/x.json", R"({"registry": {"alter": [
        {"registry": "items", "select": {"id": "game:plank"}, "raw": {"kilnTestOnly.unmapped": 9}}]}})"}}, schema);
}
void eager_base_raw_outlives_the_model(const std::string& dir) {
    TreeView view = world();
    for (int n : {1, 2}) view.values[g(n)]["kilnTestOnly"] = {{"unmapped", 7}};  // a member no regmap row names
    Files files;
    auto env = env_of(&view, &files, dir, &raw_sections);
    env.prepare_live = true;  // as kiln-content.dll: a start with registry content decodes the whole base at the stage
    stage::LiveHandoff live;
    BaseModel base;  // as the live back-end takes it (stage_service.cpp set_live: in.base = *h.base)
    std::vector<ModInput> mods;
    Result staged;
    {
        stage::Runner runner(std::move(env));
        runner.set_live([&](const stage::LiveHandoff& h) { live = h; base = *h.base; mods = *h.inputs; staged = *h.result; });
        runner.run({});
        runner.finish({});
        check(live.base && !live.prepare && base.raw, "an eager start hands over its whole base with the raw resolver its model gave it");
        const FieldRef ref{"items", "game:plank", raw_field("kilntestonly.unmapped")};
        const auto it = staged.fields.find(ref);
        check(it != staged.fields.end() && it->second.result == Value::integer(9) && staged.refused.empty(),
              "the stage composed the raw edit of a member no Kiln field names: " + files.report.substr(0, 400));
        // an older front-end's entry adopted at the world's start, and a raw edit of it, resolved through its like entry
        std::vector<Batch> front;
        std::vector<Refusal> refused;
        std::string err;
        check(lower_section(json::parse(R"({"add": [{"registry": "items", "entry": "add", "id": "front:blade", "like": "game:plank"}],
            "alter": [{"registry": "items", "select": {"id": "front:blade"}, "raw": {"kilnTestOnly.unmapped": {"add": 4}}}]})"),
                            "front", "1.0.0", "front-end:test", *live.schema, &front, &refused, &err) && refused.empty(),
              "the adopted entry's batches: " + err);
        ModInput adopted;
        adopted.id = "front", adopted.batches = std::move(front);
        mods.push_back(std::move(adopted));
        const Result again = compose(*live.schema, base, *live.old, mods);
        std::string refusals;
        for (const Refusal& x : again.refused) refusals += x.reason + "; ";
        const auto plank = again.fields.find(ref);
        check(plank != again.fields.end() && plank->second.result == Value::integer(9) && plank->second.chain.size() == it->second.chain.size() &&
                  plank->second.chain.back().mod == "late" && plank->second.raw == it->second.raw,
              "the recompose gives the stage's raw edit as the stage composed it");
        const auto blade = again.fields.find({"items", "front:blade", raw_field("kilntestonly.unmapped")});
        check(again.refused.empty() && blade != again.fields.end() && blade->second.result == Value::integer(11),
              "the adopted entry's raw edit resolves through its like entry (7 + 4): " + refusals);
    }
    // the runner is gone too: the copy still resolves on its own
    std::string why;
    const auto member = base.raw("items", "game:material_t1_wood_logs", "kilntestonly.unmapped", &why);
    check(member && member->value == Value::integer(7), "the base's resolver outlives the runner: " + why);
    check(!base.raw("items", "game:nothing", "kilntestonly.unmapped", &why) && why == "no game entry game:nothing", "a missing entry: " + why);
    check(!base.raw("items", "game:plank", "rarity", &why) && why == "not read in this start", "a member the start did not read: " + why);
    check(!base.raw("nosuch", "game:plank", "rarity", &why) && why == "no game data was read for nosuch", "a registry not read: " + why);
}
// stage-raw-uaf (coordinator 12-02): a boot document of a mod built for the Gate that sets a member no Kiln field names is its
// mod's raw edit (boot_bridge.cpp gate_edits), taken in after the stage's base read (take_document_edits -> top_up). A start
// whose base came from the base cache had no raw resolver on it (top_up's read gave one to its own part only), so the edit was
// refused there ("this Kiln resolves no raw paths here") while the start that decoded the base applied it: both compose it alike.
void gate_document_raw_edit_over_the_base_cache(const std::string& dir) {
    const std::string order = R"([{"mod":"late","version":"1.0.0","registry":true},{"mod":"gatemod","version":"1.0.0"}])";
    boothook::OldDoc doc;
    doc.mod = "gatemod", doc.key = "tuning", doc.res = key_of(kBalance, "keen::BalancingTable"), doc.type = "keen::BalancingTable";
    doc.sets = {{"kilnTestOnly.unmapped", {{"add", 4}}}};
    doc.generation = 1;
    struct Run {
        Result result;
        bool hit = false;
    };
    auto start = [&](Files& files) {
        TreeView view = world();
        view.values[kBalance]["kilnTestOnly"] = {{"unmapped", 7}};  // a member no regmap row names
        auto env = env_of(&view, &files, dir, &items_only);
        env.prepare_live = true;
        Run out;
        stage::Runner runner(std::move(env));
        check(runner.set_order(order) == KILN_OK, "the order");
        runner.set_live([&](const stage::LiveHandoff& h) { out.result = *h.result; });
        runner.run([doc](model::Model& m) { return boothook::old_writes({doc}, m); });
        runner.finish({});
        for (const std::string& line : files.log) out.hit = out.hit || line.find("the cache holds") != std::string::npos;
        return out;
    };
    Files first;
    const Run decoded = start(first);
    Files second;
    second.data = first.data;
    const Run cached = start(second);
    check(!decoded.hit && cached.hit, "the first start decodes the base, the second reads the base cache");
    const FieldRef ref{"balance", "game:balance", raw_field("kilntestonly.unmapped")};
    auto applied = [&](const Run& r, const std::string& what) {
        std::string refusals;
        for (const Refusal& x : r.result.refused) refusals += x.reason + "; ";
        const auto it = r.result.fields.find(ref);
        check(it != r.result.fields.end() && it->second.result == Value::integer(11) && r.result.refused.empty(),
              what + ": the Gate document's raw edit applies (7 + 4): " + refusals);
        return it->second;
    };
    const FieldOutcome a = applied(decoded, "a decoded base"), b = applied(cached, "the base cache");
    check(a.raw == b.raw && a.chain.size() == b.chain.size() && b.chain.back().mod == "gatemod" && b.chain.back().source == a.chain.back().source,
          "both starts compose it alike");
}
// stage-raw-uaf (coordinator 12-02, part 3): the same Gate document's raw edit applies on every start kind (a decoded base, the
// base cache, a data-only start whose whole base waits for a first use), at that first use (prepare_live composes the start's
// edits again over a model of its own), and at a live recomposition after it, when no model that read anything is left.
void gate_document_raw_edit_on_every_start_kind(const std::string& dir) {
    boothook::OldDoc doc;
    doc.mod = "gatemod", doc.key = "tuning", doc.res = key_of(kBalance, "keen::BalancingTable"), doc.type = "keen::BalancingTable";
    doc.sets = {{"kilnTestOnly.unmapped", {{"add", 4}}}};
    doc.generation = 1;
    const FieldRef ref{"balance", "game:balance", raw_field("kilntestonly.unmapped")};
    auto applied = [&](const Result& r, const std::string& what) {
        std::string refusals;
        for (const Refusal& x : r.refused) refusals += x.reason + "; ";
        const auto it = r.fields.find(ref);
        check(it != r.fields.end() && it->second.result == Value::integer(11) && r.refused.empty() && it->second.chain.back().mod == "gatemod",
              what + ": the Gate document's raw edit applies (7 + 4): " + refusals);
    };
    // what the live back-end keeps (stage_service.cpp set_live copies it), to compose again once the runner and its models are gone
    struct Kept {
        Schema schema;
        BaseModel base;
        std::vector<OldWrite> old;
        std::vector<ModInput> inputs;
    };
    auto start = [&](Files& files, bool user, const std::string& kind) {
        TreeView view = world();
        view.values[kBalance]["kilnTestOnly"] = {{"unmapped", 7}};  // a member no regmap row names
        auto env = env_of(&view, &files, dir, &items_only);
        env.prepare_live = true;
        Kept kept;
        stage::Runner runner(std::move(env));
        check(runner.set_order(user ? R"([{"mod":"late","version":"1.0.0","registry":true},{"mod":"gatemod","version":"1.0.0"}])"
                                    : R"([{"mod":"late","version":"1.0.0"},{"mod":"gatemod","version":"1.0.0"}])") == KILN_OK, "the order");
        stage::LiveHandoff live;
        runner.set_live([&](const stage::LiveHandoff& h) {
            live = h;
            kept = {*h.schema, *h.base, *h.old, *h.inputs};
            applied(*h.result, kind + ", the stage");
        });
        runner.run([doc](model::Model& m) { return boothook::old_writes({doc}, m); });
        runner.finish({});
        bool hit = false, data_only = false;
        for (const std::string& line : files.log) {
            hit = hit || line.find("the cache holds") != std::string::npos;
            data_only = data_only || line.find("a data-only start") != std::string::npos;
        }
        if (kind == "a decoded base") check(user && !hit && !live.partial_base, kind + ": the start decodes its whole base");
        if (kind == "the base cache") check(user && hit && !live.partial_base, kind + ": the start reads the base cache");
        if (kind == "a data-only start") {
            check(!user && data_only && live.partial_base && bool(live.prepare), kind + ": its whole base waits for a first use");
            stage::LiveData data;
            std::string why;
            check(live.prepare(&data, &why), kind + ": the first use prepares the whole base: " + why);
            applied(data.result, kind + ", its first use");
            kept.base = data.base, kept.old = data.old;
        }
        return kept;
    };
    Files first;
    Files second;
    std::vector<Kept> all;
    all.push_back(start(first, true, "a decoded base"));
    second.data = first.data;
    all.push_back(start(second, true, "the base cache"));
    Files third = warm_id_table(dir);  // the build's id table is there: a start without a registry user is data-only
    all.push_back(start(third, false, "a data-only start"));
    // a live recomposition (an older front-end's entry adopted at a world's start, a live change): over the kept base, every model gone
    const char* kinds[] = {"a decoded base", "the base cache", "a data-only start"};
    for (size_t i = 0; i < all.size(); ++i) applied(compose(all[i].schema, all[i].base, all[i].old, all[i].inputs), std::string(kinds[i]) + ", a live recompose");
}
// review4 NS1: when Kiln.Host names a mod whose code uses the registry API, the stage decodes the stable base at
// resources-ready (before kiln.content writes packs into resident resource pages), even with no stage edits.
void registry_users_decode_at_the_stage(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    auto source = env.source; int opens = 0;
    env.source = [&](std::string* why) { ++opens; return source(why); };
    stage::Runner runner(std::move(env)); stage::LiveHandoff live;
    check(runner.set_order(R"([{"mod":"plain","version":"1.0.0"},{"mod":"author","version":"1.0.0","registry":true}])") == KILN_OK,
          "the order may flag registry users");
    runner.set_live([&](const stage::LiveHandoff& handoff) { live = handoff; });
    runner.run({}); runner.finish({});
    check(opens == 1 && !live.base->registries.empty() && live.decoded->count("items.maxStack"),
          "a declared registry user makes the stage decode the full stable base at resources-ready");
    check(!live.prepare, "no lazy first-use decode remains to read bytes Kiln wrote later");
    std::string value;
    check(runner.read(0, "items", "game:material_t1_wood_logs", "maxStack", &value) == KILN_OK && value == "10" && opens == 1,
          "reads use the stage's base without opening the archive again");
}
// J1b: a mod that reads registry views (Kiln.Host's "views": true) gets its first registry read from a base the stage decoded at
// resources-ready, as a registry user's (review4 NS1), never from a decode on its own thread (the tick, in the dev.32 lab: 7.2 s,
// and 12.2 s waiting for a worker that decoded during the game's load); what it reads is what a first-use preparation gives.
// TM2 (owner, review of J1b): a mod whose manifest says "views": "advanced" reads only advanced views, which never need the
// registry's values: the order says "views": "advanced", the stage decodes nothing at resources-ready for it, finish() posts no warm,
// and kiln.log names the mod once
void advanced_view_readers_prepare_nothing(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    int opened = 0;
    auto source = env.source;
    env.source = [&](std::string* why) { ++opened; return source(why); };
    std::thread worker;
    int posts = 0;
    env.post_work = [&](std::function<void()> fn) { ++posts; worker = std::thread(std::move(fn)); };
    std::vector<std::string> log;
    env.log = [&](int, const std::string& l) { log.push_back(l); };
    stage::Runner runner(std::move(env));
    check(runner.set_order(R"([{"mod":"plain","version":"1.0.0"},{"mod":"lister","version":"1.0.0","views":"advanced"}])") == KILN_OK,
          "the order may say a mod reads advanced views only");
    runner.run({});
    check(opened == 0, "no base decode at resources-ready for an advanced-only reader (" + std::to_string(opened) + ")");
    runner.finish({});
    check(posts == 0 && !worker.joinable(), "finish() posts no warm for it");
    bool named = false;
    for (const std::string& l : log) named = named || (l.find("lister") != std::string::npos && l.find("advanced") != std::string::npos);
    check(named, "kiln.log names the mod that reads advanced views only");
    if (worker.joinable()) worker.join();
}

void view_readers_decode_at_the_stage(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    std::mutex mu;
    std::vector<std::thread::id> openers;
    auto source = env.source;
    env.source = [&](std::string* why) {
        { std::lock_guard l(mu); openers.push_back(std::this_thread::get_id()); }
        return source(why);
    };
    std::thread worker;
    int posts = 0;
    env.post_work = [&](std::function<void()> fn) { ++posts; worker = std::thread(std::move(fn)); };
    stage::Runner runner(std::move(env)); stage::LiveHandoff live;
    check(runner.set_order(R"([{"mod":"plain","version":"1.0.0"},{"mod":"reader","version":"1.0.0","views":true}])") == KILN_OK,
          "the order may flag mods that read registry views");
    bool full_at_handoff = false;  // the handoff's maps are the runner's (copied by the live installer then)
    runner.set_live([&](const stage::LiveHandoff& handoff) { live = handoff, full_at_handoff = !handoff.base->registries.empty() && !handoff.prepare; });
    runner.run({});
    check(openers.size() == 1 && openers[0] == std::this_thread::get_id(), "a view reader makes the stage decode the base at resources-ready");
    runner.finish({});
    check(full_at_handoff && posts == 0 && !worker.joinable(), "nothing is left to prepare later: no first-use decode, nothing posted");
    const std::string wood = "game:material_t1_wood_logs";
    std::string value;
    check(runner.read(2, "items", wood, "maxStack", &value) == KILN_OK && value == "10" && openers.size() == 1,
          "the first resolved read finds the prepared base: no decode on the caller's thread");
    runner.warm();
    check(posts == 0, "warm() has nothing to prepare");
    // the same answers as a start whose first reader prepared the base itself
    TreeView cold_view = world(); Files cold_files = warm_id_table(dir);
    auto cold_env = env_of(&cold_view, &cold_files, dir, &no_sections); cold_env.prepare_live = true;
    stage::Runner cold(std::move(cold_env));
    cold.set_order(R"([{"mod":"plain","version":"1.0.0"},{"mod":"reader","version":"1.0.0"}])");  // the same order, no reader flag
    cold.run({}); cold.finish({});
    for (const char* f : {"maxStack", "rarity", "levels.min"}) {
        std::string a, b;
        const KilnResult ra = runner.read(2, "items", wood, f, &a), rb = cold.read(2, "items", wood, f, &b);
        check(ra == rb && a == b, std::string("items.") + f + " reads the same warm and cold (" + a + " / " + b + ")");
    }
    std::string sa, sb, ja, jb;
    check(runner.select(2, "items", "\"*\"", &sa) == KILN_OK && cold.select(2, "items", "\"*\"", &sb) == KILN_OK && sa == sb, "select gives the same ids");
    runner.report_json(&ja); cold.report_json(&jb);
    auto strip = [](std::string t) { json j = json::parse(t); j.erase("written"), j.erase("base"); return j.dump(); };  // base: where it was read
    check(strip(ja) == strip(jb), "registry.json is the same");
}
// review of J1d: the view service's catalog (every view's fields, built at its first call: 98-204 ms in the J1d lab) is built on
// Kiln's worker at the end of a start whose order names a mod that reads registry views ("views": true, or "advanced"), so a first
// call from the tick (an edit through a view runs in Registries.Change, on the tick) finds it built; a start without one asks
// nothing; an order without the flag never asks
void view_readers_warm_the_view_catalog(const std::string& dir) {
    for (const char* order : {R"([{"mod":"plain","version":"1.0.0"},{"mod":"reader","version":"1.0.0","views":true}])",
                              R"([{"mod":"plain","version":"1.0.0"},{"mod":"lister","version":"1.0.0","views":"advanced"}])",
                              R"([{"mod":"plain","version":"1.0.0"},{"mod":"other","version":"1.0.0"}])"}) {
        TreeView view = world(); Files files = warm_id_table(dir);
        auto env = env_of(&view, &files, dir, &no_sections);
        env.prepare_live = true;
        int warms = 0;
        env.warm_views = [&] { ++warms; };
        std::thread worker;
        env.post_work = [&](std::function<void()> fn) { worker = std::thread(std::move(fn)); };
        stage::Runner runner(std::move(env));
        check(runner.set_order(order) == KILN_OK, "the order");
        runner.run({});
        check(warms == 0, "nothing before the start's end");
        runner.finish({});
        const bool reads = std::string(order).find("views") != std::string::npos;
        check(warms == (reads ? 1 : 0), std::string("the end of the start asks for the view catalog ") + (reads ? "once" : "never") + " (" +
                                            std::to_string(warms) + "): " + order);
        if (worker.joinable()) worker.join();
    }
}
// J1b: without a flagged reader the stage posts nothing (a start nobody reads costs nothing); warm() (the view service's first
// call) posts the preparation then, once; without env.post_work it does nothing and a first use prepares as before.
void warm_on_request(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    int opens = 0, posts = 0;
    auto source = env.source;
    env.source = [&](std::string* why) { ++opens; return source(why); };
    std::thread worker;
    env.post_work = [&](std::function<void()> fn) { ++posts; worker = std::thread(std::move(fn)); };
    stage::Runner runner(std::move(env));
    runner.warm();
    check(posts == 0, "warm() before the stage ran posts nothing");
    runner.run({}); runner.finish({});
    check(posts == 0 && opens == 0, "a start with no view reader posts nothing at its end");
    runner.warm();
    check(posts == 1, "warm() posts the preparation");
    worker.join();
    runner.warm();
    check(posts == 1 && opens == 1, "once prepared, warm() posts nothing more");
    std::string value;
    check(runner.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "20" && opens == 1, "the read takes the prepared base");
    TreeView plain_view = world(); Files plain_files = warm_id_table(dir);
    auto plain_env = env_of(&plain_view, &plain_files, dir, &no_sections); plain_env.prepare_live = true;
    stage::Runner plain(std::move(plain_env)); plain.run({}); plain.finish({});
    plain.warm();
    check(plain.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "20", "without a worker the first use prepares as before");
}
// base3 (J1b x G2): a data-only start (G2) keeps its edits for its first use, which composes them over the whole base. The warm the
// view service asks for (J1b, P106) declined there ("a start with edits"), so the first registry read of such a start decoded the
// whole base on its caller's thread (the tick) after all; it prepares that base, with the start's edits, on Kiln's worker.
std::vector<stage::Env::DataFile> data_only_sections(const Schema& schema) {
    auto out = stage::read_sections("newmod", "1.0.0", {{"content/n.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:plank"}, "field": "maxStack", "op": 100}]}})"}}, schema);
    auto o = stage::read_sections("oldmod", "1.0.0", {{"content/o.json", R"({"registry": {"alter": [{"registry": "items", "select": {"id": "game:plank"}, "field": "maxStack", "op": 50}]}})"}}, schema);
    out.insert(out.end(), o.begin(), o.end());
    return out;
}
void data_only_start_warms_on_request(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &data_only_sections);
    env.prepare_live = true;
    int opens = 0, posts = 0;
    auto source = env.source;
    env.source = [&](std::string* why) { ++opens; return source(why); };
    std::thread worker;
    env.post_work = [&](std::function<void()> fn) { ++posts; worker = std::thread(std::move(fn)); };
    stage::Runner runner(std::move(env));
    check(runner.set_order(R"([{"mod":"newmod","version":"1.0.0"},{"mod":"oldmod","version":"1.0.0"}])") == KILN_OK, "the order");
    stage::LiveHandoff live;
    runner.set_live([&](const stage::LiveHandoff& h) { live = h; });
    runner.run({}); runner.finish({});
    bool said = false;
    for (const std::string& l : files.log) said = said || l.find("a data-only start") != std::string::npos;
    check(said && live.partial_base, "a data-only start: its base is partial, the whole one waits for a first use");
    const int at_start = opens;
    runner.warm();
    check(posts == 1, "warm() posts the whole base's preparation for a data-only start too (" + std::to_string(posts) + " posted)");
    if (worker.joinable()) worker.join();
    bool prepared = false;
    for (const std::string& l : files.log) prepared = prepared || l.find("the base was prepared on Kiln's worker") != std::string::npos;
    // (a data-only start keeps a source for its first use, opened at the stage before any boot writer wrote: the worker reads it)
    check(prepared && opens == at_start, "the worker prepared the whole base from the source the start kept");
    std::string value;
    check(runner.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "50" && opens == at_start,
          "the first read takes the prepared base with the start's edits (oldmod's 50 after newmod's 100): " + value);
    std::string mapped;
    check(runner.read(2, "items", "game:material_t1_wood_logs", "maxStack", &mapped) == KILN_OK && mapped == "10",
          "and a field the start's edits never read is there (the whole base): " + mapped);
}
// review of J1b: the view service asks for a warm once, at its first call after the stage (phase start). A first call that lands
// in the live handoff (the installer copying the runner's maps, right after phase start) must still get the base prepared on the
// worker: warm() declined there, and nothing asked again, so the first stable read decoded on its caller's thread after all.
void warm_during_the_live_handoff(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    int opens = 0, posts = 0;
    std::thread::id opener;
    auto source = env.source;
    env.source = [&](std::string* why) { ++opens, opener = std::this_thread::get_id(); return source(why); };
    std::thread worker;
    env.post_work = [&](std::function<void()> fn) { ++posts; worker = std::thread(std::move(fn)); };
    stage::Runner runner(std::move(env));
    bool handed = false;
    runner.set_live([&](const stage::LiveHandoff&) { handed = true; runner.warm(); });  // the view service's first call, meanwhile
    runner.run({}); runner.finish({});
    if (worker.joinable()) worker.join();
    check(handed && posts == 1, "a warm asked for during the live handoff is posted (posts " + std::to_string(posts) + ")");
    check(opens == 1 && opener != std::this_thread::get_id(), "the worker prepared the base once the handoff was over");
    std::string value;
    check(runner.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "20" && opens == 1,
          "the first read takes the prepared base: no decode on the caller's thread");
    runner.warm();
    check(posts == 1, "warm() still posts at most once per start");
}
// J1b: a base preparation in progress (seconds on the game's data) holds back no other runner call: it decodes outside the
// runner's lock. A second first user waits for it and reads the same base (one preparation).
void preparation_holds_back_no_other_call(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections); env.prepare_live = true;
    std::mutex mu;
    std::condition_variable cv;
    bool inside = false, go = false;
    int opens = 0;
    auto source = env.source;
    env.source = [&](std::string* why) {
        {
            std::unique_lock l(mu);
            ++opens, inside = true;
            cv.notify_all();
            cv.wait(l, [&] { return go; });
        }
        return source(why);
    };
    stage::Runner runner(std::move(env));
    runner.run({}); runner.finish({});
    const std::string wood = "game:material_t1_wood_logs";
    std::string first, second;
    KilnResult rc1 = KILN_ERR_UNAVAILABLE, rc2 = KILN_ERR_UNAVAILABLE;
    std::thread a([&] { rc1 = runner.read(2, "items", wood, "maxStack", &first); });
    { std::unique_lock l(mu); cv.wait(l, [&] { return inside; }); }
    auto other = std::async(std::launch::async, [&] {
        std::string report;
        stage::Runner::FieldInfo fi;
        return runner.report_json(&report) == KILN_OK && runner.field_info("items.maxStack", &fi) && runner.counts().refused == 0;
    });
    const bool answered = other.wait_for(std::chrono::seconds(5)) == std::future_status::ready;
    std::thread b([&] { rc2 = runner.read(2, "items", wood, "maxStack", &second); });
    { std::lock_guard l(mu); go = true; cv.notify_all(); }
    a.join(); b.join();
    const bool ok = other.get();
    check(answered && ok, "registry.json, a field's mapping and the counts answered while the base was being prepared");
    check(rc1 == KILN_OK && rc2 == KILN_OK && first == "10" && second == "10" && opens == 1,
          "both first readers read the one preparation (" + std::to_string(opens) + " source opened)");
}
// 0.2.0-dev.32.17 (player report: kiln-settings' first resolved read on the tick waited 15.8 s for the base at load): a read on a
// thread that steps a world never prepares the deferred base or waits for its preparation. Before the base is ready it is refused
// at once (UNAVAILABLE), preparing() says so (kiln.registry's status flag PREPARING), and the preparation is posted to Kiln's
// worker, once; other threads still wait for it; once it is ready the world's thread reads the values. Without a worker, a world's
// thread prepares the base as before (nothing could prepare it for it).
void world_thread_reads_never_wait_for_the_base(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    std::mutex mu;
    std::condition_variable cv;
    bool inside = false, go = false;
    int opens = 0, posts = 0;
    auto source = env.source;
    env.source = [&](std::string* why) {  // the base's decode, held until the test lets it go (a slow drive)
        {
            std::unique_lock l(mu);
            ++opens, inside = true;
            cv.notify_all();
            cv.wait(l, [&] { return go; });
        }
        return source(why);
    };
    std::thread worker;
    env.post_work = [&](std::function<void()> fn) { ++posts; worker = std::thread(std::move(fn)); };
    std::atomic<std::thread::id> world_thread{};
    env.on_world_thread = [&] { return world_thread.load() == std::this_thread::get_id(); };
    stage::Runner runner(std::move(env));
    check(!runner.preparing(), "before the stage nothing is being prepared");
    runner.run({}); runner.finish({});
    check(runner.preparing() && posts == 0 && opens == 0, "after a start that read no registry values, its base waits (preparing, nothing posted)");
    const std::string wood = "game:material_t1_wood_logs";
    // the "tick": a thread of its own marked as a world's; it must be back at once, whatever the decode does
    std::atomic<int> tick_rc{-1}, tick_select_rc{-1};
    std::atomic<bool> tick_back{false};
    std::thread tick([&] {
        world_thread.store(std::this_thread::get_id());
        std::string v, ids;
        tick_rc.store(runner.read(2, "items", wood, "maxStack", &v));
        tick_select_rc.store(runner.select(0, "items", "\"*\"", &ids));
        tick_back.store(true);
    });
    bool back = false;
    for (int i = 0; i < 200 && !back; ++i) {  // 2 s: the world's thread never waits for the decode
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
        back = tick_back.load();
    }
    { std::unique_lock l(mu); cv.wait_for(l, std::chrono::seconds(5), [&] { return inside; }); }
    check(back, "a read and a select on a world's thread returned while the base was still being decoded");
    check(tick_rc.load() == KILN_ERR_UNAVAILABLE && tick_select_rc.load() == KILN_ERR_UNAVAILABLE,
          "both are refused UNAVAILABLE (not ready)");
    check(posts == 1 && inside && runner.preparing(), "the refused read posted the preparation, once; it is under way (preparing)");
    // another (non-world) thread waits for the preparation and reads the one base
    std::string waited;
    KilnResult waited_rc = KILN_ERR_INTERNAL;
    std::thread reader([&] { waited_rc = runner.read(2, "items", wood, "maxStack", &waited); });
    { std::lock_guard l(mu); go = true; cv.notify_all(); }
    tick.join();
    if (worker.joinable()) worker.join();
    reader.join();
    check(waited_rc == KILN_OK && waited == "10" && opens == 1, "a read off the worlds' threads waited for that preparation (one decode)");
    check(!runner.preparing(), "preparing clears once the base is ready");
    std::string after;
    KilnResult after_rc = KILN_ERR_INTERNAL;
    std::thread tick2([&] {
        world_thread.store(std::this_thread::get_id());
        after_rc = runner.read(2, "items", wood, "maxStack", &after);
    });
    tick2.join();
    check(after_rc == KILN_OK && after == "10" && posts == 1, "once ready, a world's thread reads the values (nothing posted again)");
    // no worker: a world's thread prepares the base itself, as before (nothing else could)
    TreeView plain_view = world(); Files plain_files = warm_id_table(dir);
    auto plain_env = env_of(&plain_view, &plain_files, dir, &no_sections);
    plain_env.prepare_live = true;
    plain_env.on_world_thread = [] { return true; };
    stage::Runner plain(std::move(plain_env));
    plain.run({}); plain.finish({});
    std::string value;
    check(!plain.preparing() && plain.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "20",
          "without a worker the world's thread prepares as before (and nothing is flagged preparing)");
}
// A preparation on the worker that fails clears preparing (kiln.log says why); a world's thread is refused from then on, a read off
// the worlds' threads still tries to prepare the base itself, as before.
void failed_preparation_clears_preparing(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    int opens = 0;
    auto source = env.source;
    env.source = [&](std::string* why) -> std::unique_ptr<model::Source> {
        if (++opens == 1) return *why = "the archive is not readable now", nullptr;  // the worker's attempt fails
        return source(why);
    };
    std::thread worker;
    env.post_work = [&](std::function<void()> fn) { worker = std::thread(std::move(fn)); };
    std::atomic<std::thread::id> world_thread{};
    env.on_world_thread = [&] { return world_thread.load() == std::this_thread::get_id(); };
    stage::Runner runner(std::move(env));
    runner.run({}); runner.finish({});
    KilnResult first = KILN_ERR_INTERNAL, again = KILN_ERR_INTERNAL;
    std::string v;
    std::thread tick([&] {
        world_thread.store(std::this_thread::get_id());
        first = runner.read(2, "items", "game:plank", "maxStack", &v);
    });
    tick.join();
    if (worker.joinable()) worker.join();
    bool said = false;
    for (const std::string& l : files.log) said = said || l.find("the base could not be prepared ahead of the first registry read") != std::string::npos;
    check(first == KILN_ERR_UNAVAILABLE && said && !runner.preparing(), "the worker's failed preparation is said and clears preparing");
    std::thread tick2([&] {
        world_thread.store(std::this_thread::get_id());
        again = runner.read(2, "items", "game:plank", "maxStack", &v);
    });
    tick2.join();
    check(again == KILN_ERR_UNAVAILABLE && opens == 1, "a world's thread is still refused (it never decodes)");
    std::this_thread::sleep_for(std::chrono::milliseconds(1100)); // retry backoff, never a sleep on the world thread
    std::thread retry([&] {
        world_thread.store(std::this_thread::get_id());
        again = runner.read(2, "items", "game:plank", "maxStack", &v);
    });
    retry.join();
    if (worker.joinable()) worker.join();
    check(opens == 2 && !runner.preparing(), "a later world read retries a failed preparation on the worker");
    check(runner.read(2, "items", "game:plank", "maxStack", &v) == KILN_OK && v == "20" && opens == 2,
          "after recovery the prepared base is available without an off-world first reader");
}
// G2 (start speed, owner 11-27): a start whose mods' code uses the registry API reads the whole base (the live back-end may read
// or change any of it), so its order names such a mod; a data-only start reads only what its edits change, under its own cache
// (registry_stage_test data_only_start_reads_what_it_changes).
void full_live_base_uses_cache(const std::string& dir) {
    const std::string user = R"([{"mod":"late","version":"1.0.0","registry":true}])";
    TreeView view = world(); Files files;
    auto env = env_of(&view, &files, dir, &items_only); env.prepare_live = true;
    { stage::Runner runner(std::move(env)); runner.set_order(user); runner.run({}); runner.finish({}); }
    bool cached = false;
    for (const auto& [path, text] : files.data) cached |= path.rfind("cache/", 0) == 0;
    check(cached, "a full stable-field model is cached, not decoded on every registry start");
    TreeView again = world(); Files second; second.data = files.data;
    auto next = env_of(&again, &second, dir, &items_only); next.prepare_live = true;
    { stage::Runner runner(std::move(next)); runner.set_order(user); runner.run({}); runner.finish({}); }
    bool hit = false;
    for (const auto& line : second.log) hit |= line.find("the cache holds") != std::string::npos;
    check(hit, "a second full decode with matching resources/listings uses the cache");
    TreeView changed = world(); changed.values[g(1)]["maxStackSize"] = 41;
    Files third; third.data = files.data;
    auto last = env_of(&changed, &third, dir, &items_only); last.prepare_live = true;
    stage::Runner runner(std::move(last)); runner.set_order(user); runner.run({}); runner.finish({});
    std::string value;
    check(runner.read(0, "items", "game:material_t1_wood_logs", "maxStack", &value) == KILN_OK && value == "41",
          "changed resource bytes invalidate the full-model cache");
}
void entry_backend_admission_and_inherited_reads(const std::string& dir) {
    TreeView view = world(); Files files;
    auto env = env_of(&view, &files, dir, &no_sections);
    env.entry_support = [](const auto&, bool, auto*) { return true; };
    env.data = [](const Schema& schema) { return stage::read_sections("late", "1", {{"content/entries.json", R"({"registry":{"add":[{"registry":"items","entry":"add","id":"late:plank","like":"game:plank"}],"alter":[{"registry":"recipes","entry":"remove","select":"game:craft_planks"},{"registry":"loot","entry":"remove","select":"game:plank"}]}})"}}, schema); };
    stage::Runner runner(std::move(env)); runner.run({}); runner.finish({});
    const auto report = json::parse(files.report);
    check(report["added"].size() == 1 && report["removed"].size() == 2 && report["refused"].empty(), "the installed entry backend admits supported GameStart operations");
    std::string value;
    check(runner.read(2, "items", "late:plank", "maxStack", &value) == KILN_OK && value == "20", "stage resolved reads expose inherited fields of a new stable id");
}
void cache_without_entry_metadata_is_rejected(const std::string& dir) {
    const std::string user = R"([{"mod":"late","version":"1.0.0","registry":true}])";  // the whole base (full_live_base_uses_cache)
    TreeView first = world(); Files files;
    auto env = env_of(&first, &files, dir, &items_only); env.prepare_live = true;
    { stage::Runner runner(std::move(env)); runner.set_order(user); runner.run({}); runner.finish({}); }
    for (auto& [path, text] : files.data) if (path.starts_with("cache/")) {
        text = R"({"format":1,"base":{"registries":{}}})";  // legacy JSON cache without entryMetadata / KBC1 header
    }
    TreeView second = world(); Files again; again.data = files.data;
    auto next = env_of(&second, &again, dir, &items_only); next.prepare_live = true;
    { stage::Runner runner(std::move(next)); runner.set_order(user); runner.run({}); runner.finish({}); }
    bool hit = false;
    for (const auto& line : again.log) hit |= line.find("the cache holds") != std::string::npos;
    check(!hit, "a cached base without entry/group metadata is never reused");
}
void lazy_base_waits_for_live_handoff(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections); env.prepare_live = true;
    stage::Runner runner(std::move(env)); KilnResult during = KILN_OK;
    runner.set_live([&](const stage::LiveHandoff& handoff) {
        std::string value;
        std::thread reader([&] { during = runner.read(0, "items", "game:material_t1_wood_logs", "maxStack", &value); });
        reader.join();
        check(during == KILN_ERR_UNAVAILABLE && handoff.base->registries.empty(),
              "a polling reader cannot mutate the base while the live installer copies its handoff");
    });
    runner.run({}); runner.finish({});
    std::string value;
    check(runner.read(0, "items", "game:material_t1_wood_logs", "maxStack", &value) == KILN_OK && value == "10",
          "a reader can prepare the base after installation completes");
}
void full_live_cache_keeps_boot_targets(const std::string& dir) {
    TreeView first = world(); Files files;
    auto env = env_of(&first, &files, dir, &sections); env.prepare_live = true;
    { stage::Runner runner(std::move(env)); auto boot = runner.run({});
      check(!boot.empty(), "a fresh full decode locates the restart-field resource"); runner.finish({}); }
    TreeView second = world(); Files again; again.data = files.data;
    auto next = env_of(&second, &again, dir, &sections); next.prepare_live = true;
    stage::Runner runner(std::move(next)); auto boot = runner.run({});
    check(!boot.empty() && !boot[0].fields.empty() && boot[0].fields[0].field.registry == "balance",
          "a full-model cache hit still locates restart-field resources for the boot writer");
    runner.finish({});
}
void lazy_base_keeps_pre_patch_resource_bytes(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections); env.prepare_live = true;
    env.write_data = {}; // this fixture mutates the view's backing after the frozen copy; do not persist its synthetic digest
    stage::Runner runner(std::move(env)); stage::LiveHandoff live;
    runner.set_live([&](const stage::LiveHandoff& handoff) { live = handoff; });
    auto calls = std::make_shared<int>(0);
    stage::Runner::OldWritesFn old = [calls](model::Model&) {
        ++*calls;
        OldWrite write; write.kind = WriterKind::OldPatch; write.mod = "old"; write.who = "old/stack";
        write.field = {"items", "game:material_t1_wood_logs", "maxStack"}; write.op.mul = 2;
        return std::vector<OldWrite>{write};
    };
    runner.run(old, {{key_of(g(1), "keen::ItemInfo"), "keen::ItemInfo"}}); runner.finish({});
    check(*calls == 0 && live.base->registries.empty(), "unused startup freezes only old writers' resources without a full model decode");
    view.values[g(1)]["maxStackSize"] = 20; // the legacy boot writer now patches its resource
    stage::LiveData data; std::string why;
    check(live.prepare && live.prepare(&data, &why), "a first use can prepare the kept pre-patch source");
    check(*calls == 1 && data.result.fields.at({"items", "game:material_t1_wood_logs", "maxStack"}).result == Value::integer(20),
          "the legacy multiplier is composed and attributed once, not twice over its already-patched resource");
    std::string value;
    check(runner.read(0, "items", "game:material_t1_wood_logs", "maxStack", &value) == KILN_OK && value == "10",
          "the lazy base still holds the pre-patch value");
    check(runner.read(2, "items", "game:material_t1_wood_logs", "maxStack", &value) == KILN_OK && value == "20",
          "the resolved lazy view includes the named legacy writer");
}
// A source that says which of its kind are still held (not released, not destroyed) and what each read.
struct HeldSources {
    std::set<model::Source*> held;
};
class Recording : public model::Source {
   public:
    Recording(std::unique_ptr<model::Source> in, std::shared_ptr<HeldSources> held) : in_(std::move(in)), held_(std::move(held)) { held_->held.insert(this); }
    ~Recording() override { held_->held.erase(this); }
    const char* name() const override { return in_->name(); }
    bool list(const std::string& type, std::vector<KilnAssetKey>* out, std::string* why) override { return in_->list(type, out, why); }
    bool count(const model::Place& p, size_t* n, std::string* why) override { return in_->count(p, n, why); }
    bool member(const model::Place& p, const std::string& path, json* out, std::string* why) override { return in_->member(p, path, out, why); }
    EnumLookup enum_names(const model::Place& p, const std::string& path, std::vector<std::string>* out) override { return in_->enum_names(p, path, out); }
    std::string digest() override { return in_->digest(); }
    std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const override { return in_->keys_read(); }
    bool touch(const KilnAssetKey& key, const std::string& type, std::string* why) override { return in_->touch(key, type, why); }
    void release() override { in_->release(); held_->held.erase(this); }

   private:
    std::unique_ptr<model::Source> in_;
    std::shared_ptr<HeldSources> held_;
};
// review4 nit: the first start of a new game build with a frozen boot writer writes the id ledger, which reads every
// resource; the source kept for the first-use decode holds only the frozen writers' resources, not the ledger's reads.
void ledger_reads_are_not_kept_for_first_use(const std::string& dir) {
    TreeView view = world(); Files files;  // no id table for this build yet
    auto env = env_of(&view, &files, dir, &no_sections); env.prepare_live = true;
    env.write_data = [&files](const std::string& rel, const std::string& t) {  // the ledger, not the synthetic cache digest
        if (rel.rfind("ids-", 0) == 0) files.data[rel] = t;
        return true;
    };
    auto held = std::make_shared<HeldSources>();
    auto source = env.source;
    env.source = [source, held](std::string* why) -> std::unique_ptr<model::Source> {
        auto s = source(why);
        return s ? std::make_unique<Recording>(std::move(s), held) : nullptr;
    };
    stage::Runner runner(std::move(env)); stage::LiveHandoff live;
    runner.set_live([&](const stage::LiveHandoff& handoff) { live = handoff; });
    stage::Runner::OldWritesFn old = [](model::Model&) {
        OldWrite write; write.kind = WriterKind::OldPatch; write.mod = "old"; write.who = "old/stack";
        write.field = {"items", "game:material_t1_wood_logs", "maxStack"}; write.op.mul = 2;
        return std::vector<OldWrite>{write};
    };
    const KilnAssetKey frozen = key_of(g(1), "keen::ItemInfo");
    runner.run(old, {{frozen, "keen::ItemInfo"}}); runner.finish({});
    check(files.data.count("ids-server-" + kExe + ".json"), "the first start of the build writes the id ledger");
    size_t reads = 0;
    for (model::Source* s : held->held) reads += s->keys_read().size();
    check(held->held.size() == 1 && reads == 1, "the source kept for first use holds the frozen resource only: " + std::to_string(held->held.size()) +
                                                     " sources, " + std::to_string(reads) + " resources");
    view.values[g(1)]["maxStackSize"] = 20;  // the legacy boot writer patches its resource
    stage::LiveData data; std::string why;
    check(live.prepare && live.prepare(&data, &why) && data.result.fields.at({"items", "game:material_t1_wood_logs", "maxStack"}).result == Value::integer(20),
          "the first use still composes over the frozen pre-patch bytes (10 x2 = 20, not 40): " + why);
}
// review4 nit (NS1 edge): a registry user's stage that cannot read the base cannot freeze the old boot writers' resources
// either; the first use then refuses, with that reason, rather than decode their patched bytes as the game's.
void flagged_stage_without_a_base_refuses_first_use(const std::string& dir) {
    TreeView view = world(); Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections); env.prepare_live = true;
    env.write_data = {};
    auto source = env.source; int opens = 0;
    env.source = [&opens, source](std::string* why) -> std::unique_ptr<model::Source> {
        if (++opens == 1) { *why = "the archive view is not open"; return nullptr; }
        return source(why);
    };
    stage::Runner runner(std::move(env)); stage::LiveHandoff live;
    runner.set_order(R"([{"mod":"author","version":"1.0.0","registry":true}])");
    runner.set_live([&](const stage::LiveHandoff& handoff) { live = handoff; });
    auto calls = std::make_shared<int>(0);
    stage::Runner::OldWritesFn old = [calls](model::Model&) {
        ++*calls;
        OldWrite write; write.kind = WriterKind::OldPatch; write.mod = "old"; write.who = "old/stack";
        write.field = {"items", "game:material_t1_wood_logs", "maxStack"}; write.op.mul = 2;
        return std::vector<OldWrite>{write};
    };
    runner.run(old, {{key_of(g(1), "keen::ItemInfo"), "keen::ItemInfo"}}); runner.finish({});
    view.values[g(1)]["maxStackSize"] = 20;  // the legacy boot writer patched its resource
    stage::LiveData data; std::string why;
    const bool prepared = live.prepare && live.prepare(&data, &why);
    check(!prepared && why.find("could not be read at the stage") != std::string::npos,
          "the first use refuses with the reason instead of reading the patched bytes: " +
              (prepared ? "prepared, maxStack " + data.result.fields.at({"items", "game:material_t1_wood_logs", "maxStack"}).result.to_json().dump() : why));
}
void transaction_snapshot_is_not_worldload(const std::string& dir) {
    TreeView view = world();
    Files files;
    stage::Runner r(env_of(&view, &files, dir, &sections));
    stage::LiveHandoff live;
    r.set_live([&](const stage::LiveHandoff& h) { live = h; });
    std::vector<stage::Phase> seen;
    uint64_t handle = 0;
    r.subscribe_ready(5, [&](stage::Phase phase, uint64_t) { seen.push_back(phase); return true; }, &handle);
    r.run({}); r.finish({});
    check(bool(live.changed), "the live handoff has a transaction snapshot publisher");
    auto generation = r.generation();
    live.changed(*live.result, false);
    check(r.generation() == generation + 1 && r.phase() == stage::Phase::Start && seen.size() == 1,
          "a pre-world transaction advances the snapshot generation without WORLDLOAD");
    check(json::parse(files.report)["phase"] == "start", "the pre-world report does not claim a world loaded");
    live.report(*live.result, true);
    generation = r.generation();
    live.changed(*live.result, true);
    check(r.generation() == generation + 1 && seen.size() == 2,
          "an in-world transaction advances the generation without another ready event");
    check(json::parse(files.report)["phase"] == "worldLoad", "an in-world transaction preserves world report metadata");
}

// R6: the live handoff keeps what a hot reload must not lose (review finding 6): the refusals made outside compose, the restart
// fields as the boot back-end wrote them, and the stage's mapping check
void handoff_keeps_outside_refusals(const std::string& dir) {
    TreeView view = world();
    Files files;
    auto env = env_of(&view, &files, dir, &sections);
    auto base_rm = env.regmap;
    env.regmap = [base_rm](map::RegMap* rm, std::vector<std::string>* errs) {
        if (!base_rm(rm, errs)) return false;
        auto& row = rm->registries.at("items").rows.at("fuel.burnTime");
        row.state = map::RowState::Unproven;
        row.reason = "synthetic unproven";
        return true;
    };
    stage::Runner r(std::move(env));
    stage::LiveHandoff got;
    r.set_live([&](const stage::LiveHandoff& h) { got = h; });
    const auto boot = r.run({});
    r.finish({{boot.at(0).fields.at(0).field, true, Value::integer(60), ""}});
    check(got.pre_refused && !got.pre_refused->empty(), "the handoff names the refusals made outside compose");
    bool unproven = false;
    for (const Refusal& x : *got.pre_refused) unproven = unproven || x.reason.find("Unproven") != std::string::npos;
    check(unproven, "among them the unproven field's");
    check(got.boot_fields && got.boot_fields->count({"balance", "game:balance", "levelCap"}) &&
              got.boot_fields->at({"balance", "game:balance", "levelCap"}).result == Value::integer(60), "the handoff has levelCap as the boot back-end wrote it");
    check(static_cast<bool>(got.check), "and the mapping check");
    Batch b;
    std::vector<Refusal> rf;
    std::string err;
    parse_batch(std::string(R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":{"id":"game:plank"},"field":"fuel.burnTime","op":30}]})"), generated_schema(), &b, &rf, &err);
    got.check(&b, &rf);
    check(b.edits.empty() && !rf.empty(), "the check refuses a reloaded unproven edit");
}

// R5: the base cache's check touches only the resources the first decode read and compares their digest; the type
// listings (one resource per item, template, drop table) are in neither. A resource added to a listed type with the same
// exe, Kiln and regmap (another archive writer's new item) is a cache hit, and the stage's base, ids and globs miss it.
void cache_misses_added_resource(const std::string& dir) {
    TreeView view = world();
    Files files;
    { stage::Runner r(env_of(&view, &files, dir, &items_only)); r.run({}); r.finish({}); }
    bool cached = false;
    for (const auto& [k, v] : files.data) cached = cached || k.rfind("cache/", 0) == 0;
    check(cached, "the first start wrote the base cache");
    TreeView view2 = world();
    view2.add("keen::ItemInfo", g(3), {{"itemId", 1003}, {"objectId", g(3)}, {"debugName", "Hammer"}, {"maxStackSize", 5}, {"rarity", "Common"},
                                       {"damageSetup", {{"dmgMod", 0.0}, {"speedMod", 1.0}, {"isSet", false}}}, {"itemLevelRange", {{"minLevel", 1}, {"maxLevel", 1}}}});
    Files files2;
    files2.data = files.data;
    stage::Runner r2(env_of(&view2, &files2, dir, &items_only));
    r2.run({});
    r2.finish({});
    bool hit = false;
    for (const std::string& l : files2.log) hit = hit || l.find("the cache holds") != std::string::npos;
    std::string out;
    r2.select(0, "items", "\"game:*\"", &out);
    check(out.find("game:hammer") != std::string::npos, std::string("a new item resource is in the base (cache ") + (hit ? "hit" : "miss") + "; base items: " + out + ")");
}
// P2 lifecycle: revocation removes only that owner's queued work, even without a stage subscription.
void revoked_queue(const std::string& dir) {
    TreeView view = world();
    Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    const std::string gone = R"({"ir":1,"mod":"bigmod","stage":"alter","source":"gone-queue","edits":[
        {"registry":"items","select":"game:plank","field":"maxStack","op":99},
        {"registry":"items","select":"game:plank","field":"notAField","op":1}]})";
    const std::string kept = R"({"ir":1,"mod":"bigmod","stage":"alter","source":"kept-queue","edits":[
        {"registry":"items","select":"game:plank","field":"maxStack","op":{"mul":2}}]})";
    check(r.submit(77, "bigmod", gone, nullptr, nullptr, nullptr) == KILN_OK, "queue gone owner");
    check(r.submit(78, "bigmod", kept, nullptr, nullptr, nullptr) == KILN_OK, "queue live owner of the same mod");
    r.owner_gone(77);
    r.owner_gone(77);  // idempotent
    size_t warnings = 0;
    for (const auto& line : files.log)
        if (line.find("bigmod") != std::string::npos && line.find("owner 77") != std::string::npos &&
            line.find("1 queued batch") != std::string::npos && line.find("2 edit") != std::string::npos) ++warnings;
    check(warnings == 1, "one immediate warning names the mod, owner and dropped counts, even after repeated revoke");
    r.run({}); r.finish({});
    std::string value;
    const KilnResult rc = r.read(2, "items", "game:plank", "maxStack", &value);
    check(rc == KILN_OK && value == "40", "revocation drops the dead owner's queue, not the live owner's (got " + value + ")");
    check(r.counts().refused == 1 && files.report.find("queued batch") != std::string::npos,
          "discarding accepted queued work leaves a revocation diagnostic in the report");
    check(files.report.find("notAField") == std::string::npos, "the dead owner's original parse refusals go with its queued batch");
}

void revoked_only_queue(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    check(r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":"game:plank","field":"maxStack","op":99}]})",
                   nullptr, nullptr, nullptr) == KILN_OK, "queue the only input");
    r.owner_gone(77); r.run({}); r.finish({});
    check(r.counts().edits == 0 && r.counts().refused == 1 && files.report.find("queued batch") != std::string::npos,
          "a completely emptied queue still reports why its accepted input disappeared");
}

void revoked_registration(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    r.owner_gone(77);
    uint64_t h = 0;
    check(r.subscribe_stage(77, "bigmod", [](Stage, const View&) { return true; }, &h) == KILN_ERR_REVOKED, "a revoked stage subscriber is refused");
    check(r.subscribe_ready(77, [](stage::Phase, uint64_t) { return true; }, &h) == KILN_ERR_REVOKED, "a revoked ready subscriber is refused");
    uint32_t a = 99;
    check(r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[]})", &a, nullptr, nullptr) == KILN_ERR_REVOKED && a == 0,
          "a revoked submit returns REVOKED and takes no edits");
}

void ready_snapshot_revoke(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint64_t first = 0, second = 0; int calls = 0;
    r.subscribe_ready(1, [&](stage::Phase, uint64_t) { r.owner_gone(2); return true; }, &first);
    r.subscribe_ready(2, [&](stage::Phase, uint64_t) { ++calls; return true; }, &second);
    r.run({}); r.finish({});
    check(calls == 0, "a ready dispatch snapshot must not call an owner revoked by an earlier callback");
    check(r.unsubscribe(second) == KILN_ERR_NOT_FOUND, "revocation removes the ready subscription");
}

void ready_snapshot_unsubscribe(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint64_t first = 0, second = 0; int calls = 0;
    r.subscribe_ready(1, [&](stage::Phase, uint64_t) { r.unsubscribe(second); return true; }, &first);
    r.subscribe_ready(2, [&](stage::Phase, uint64_t) { ++calls; return true; }, &second);
    r.run({}); r.finish({});
    check(calls == 0, "a ready snapshot rechecks unsubscribe before dispatch");
}

void stage_self_revoke(const std::string& dir, Stage turn) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint64_t h = 0; int calls = 0;
    r.subscribe_stage(77, "bigmod", [&](Stage s, const View&) {
        if (s != turn) return true;
        ++calls;
        const std::string ir = std::string(R"({"ir":1,"mod":"bigmod","stage":")") + stage_name(s) + R"(","edits":[
            {"registry":"items","select":"game:plank","field":"maxStack","op":99}]})";
        check(r.submit(77, "bigmod", ir, nullptr, nullptr, nullptr) == KILN_OK, "in-flight submit before revocation");
        r.owner_gone(77);
        return true;
    }, &h);
    r.run({}); r.finish({});
    std::string value;
    const KilnResult rc = r.read(2, "items", "game:plank", "maxStack", &value);
    check(rc == KILN_OK && value == "20", "self-revoke drops the uncommitted callback turn (got " + value + ")");
    check(calls == 1, "no later stage calls the revoked owner");
    check(files.report.find("revoked") != std::string::npos, "the dropped turn is reported");
}

void ready_fault_removed(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &sections));
    std::function<void(const Result&, bool)> publish;
    Result result;
    r.set_live([&](const stage::LiveHandoff& h) { publish = h.report; result = *h.result; });
    int calls = 0; uint64_t h = 0;
    r.subscribe_ready(77, [&](stage::Phase, uint64_t) { ++calls; return false; }, &h);
    r.run({}); r.finish({});
    publish(result, true);
    check(calls == 1, "a faulted ready callback is removed, not called at world load");
    check(r.unsubscribe(h) == KILN_ERR_NOT_FOUND, "the faulted ready handle is gone");
}
KilnOwnerRetiringFn retiring_fn = nullptr;
void* retiring_user = nullptr;
KilnResult KILN_CALL fake_retiring(KilnOwner observer, KilnOwnerRetiringFn fn, void* user, KilnHandle* out) {
    check(observer == 42, "the observer belongs to the content service");
    retiring_fn = fn; retiring_user = user; *out = 7;
    return KILN_OK;
}
KilnResult KILN_CALL refuse_retiring(KilnOwner, KilnOwnerRetiringFn, void*, KilnHandle*) { return KILN_ERR_REVOKED; }

void owner_notification_bridge(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    KilnHooksApi hooks{};
    check(stage::bind_owner_cleanup(nullptr, 42, &r) == KILN_ERR_UNAVAILABLE, "no lifecycle service fails closed");
    hooks.header.size = offsetof(KilnHooksApi, subscribe_owner_retiring);
    hooks.subscribe_owner_retiring = &fake_retiring;
    check(stage::bind_owner_cleanup(&hooks, 42, &r) == KILN_ERR_UNAVAILABLE, "an older table is never called past its size");
    hooks.header.size = sizeof hooks;
    hooks.subscribe_owner_retiring = &refuse_retiring;
    check(stage::bind_owner_cleanup(&hooks, 42, &r) == KILN_ERR_REVOKED, "lifecycle registration refusal is propagated");
    hooks.subscribe_owner_retiring = &fake_retiring;
    check(stage::bind_owner_cleanup(&hooks, 42, &r) == KILN_OK && retiring_fn && retiring_user == &r, "the real binding keeps the runner as its user");
    uint64_t h = 0; int calls = 0;
    r.subscribe_stage(77, "bigmod", [&](Stage, const View&) { ++calls; return true; }, &h);
    r.subscribe_ready(77, [&](stage::Phase, uint64_t) { ++calls; return true; }, &h);
    r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":"game:plank","field":"maxStack","op":99}]})", nullptr, nullptr, nullptr);
    retiring_fn(77, retiring_user);  // the callback the core receives, not a direct call to owner_gone
    r.run({}); r.finish({});
    check(calls == 0 && r.counts().edits == 0, "the core notification drops queued work and both callback kinds");
}

void core_dead_before_notification(const std::string& dir) {
    TreeView view = world(); Files files;
    bool alive = true;
    auto env = env_of(&view, &files, dir, &no_sections);
    env.owner_alive = [&](uint64_t) { return alive; };
    stage::Runner r(std::move(env));
    uint64_t h = 0; int calls = 0;
    r.subscribe_stage(77, "bigmod", [&](Stage, const View&) { ++calls; return true; }, &h);
    r.subscribe_ready(77, [&](stage::Phase, uint64_t) { ++calls; return true; }, &h);
    r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":"game:plank","field":"maxStack","op":99}]})", nullptr, nullptr, nullptr);
    alive = false;  // core marked dead; another retiring observer can still be running before ours
    check(r.subscribe_ready(77, [](stage::Phase, uint64_t) { return true; }, &h) == KILN_ERR_REVOKED, "core liveness is checked on admission");
    r.run({}); r.finish({});
    check(calls == 0 && r.counts().edits == 0, "dead owners are not dispatched or drained while notification is pending");
    check(files.report.find("queued batch") != std::string::npos, "core-dead queued work is diagnosed even before retirement notification");
}

void worldload_snapshot_revoke(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &sections));
    Result result; std::function<void(const Result&, bool)> publish;
    r.set_live([&](const stage::LiveHandoff& h) { result = *h.result; publish = h.report; });
    uint64_t h = 0; int calls = 0;
    r.subscribe_ready(1, [&](stage::Phase p, uint64_t) { if (p == stage::Phase::WorldLoad) r.owner_gone(2); return true; }, &h);
    r.subscribe_ready(2, [&](stage::Phase, uint64_t) { ++calls; return true; }, &h);
    r.run({}); r.finish({});
    check(calls == 1, "both owners see START while alive");
    publish(result, true);
    check(calls == 1, "WORLDLOAD rechecks owner revocation in its dispatch snapshot too");
    r.owner_gone(1);
    publish(result, true);  // revocation does not discard already committed stage edits
    check(r.counts().edits != 0, "committed registry edits remain after subscriber revocation");
}
// Callback lifetime/replay: cancelled turns retain neither edits nor executable author state.
void callback_cancellation_is_not_replayed(const std::string& dir, int mode) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint64_t handle = 0; int calls = 0;
    r.subscribe_stage(77, "bigmod", [&](Stage s, const View&) {
        ++calls;
        if (s != Stage::Alter) return true;
        check(r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":"game:plank","field":"maxStack","op":{"add":5}}]})",
                       nullptr, nullptr, nullptr) == KILN_OK, "submit a valid turn before cancellation");
        if (mode == 0) return false;
        if (mode == 1) r.owner_gone(77);
        else { std::thread retiring([&] { r.owner_gone(77); }); retiring.join(); }
        return true;
    }, &handle);
    std::vector<ModInput> kept; BaseModel base;
    r.set_live([&](const stage::LiveHandoff& h) { kept = *h.inputs; base = *h.base; });
    r.run({}); r.finish({});
    std::string value;
    check(r.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "20", "cancelled turn leaves the start value untouched");
    check(calls == 2 && r.unsubscribe(handle) == KILN_ERR_NOT_FOUND, "fault/revoke removes the later final turn");
    const auto replay = compose(generated_schema(), base, {}, kept);
    const auto field = replay.fields.find({"items", "game:plank", "maxStack"});
    check(field == replay.fields.end() || field->second.result == Value::integer(20), "faulted or revoked turns are absent from live replay");
    for (const auto& mod : kept) {
        check(!mod.code, "the handoff keeps no function into the author");
        for (const auto& batch : mod.batches) check(batch.edits.empty(), "no cancelled callback edit was recorded");
    }
}

void stage_cross_removal(const std::string& dir, bool revoke) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint64_t first = 0, second = 0; std::vector<Stage> calls;
    r.subscribe_stage(1, "oldmod", [&](Stage s, const View&) {
        if (s == Stage::Alter) {
            if (revoke) r.owner_gone(2);
            else check(r.unsubscribe(second) == KILN_OK, "an earlier stage callback unsubscribes a later one");
        }
        return true;
    }, &first);
    r.subscribe_stage(2, "bigmod", [&](Stage s, const View&) {
        calls.push_back(s);
        if (s == Stage::Alter)
            r.submit(2, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":"game:plank","field":"maxStack","op":99}]})", nullptr, nullptr, nullptr);
        return true;
    }, &second);
    r.run({}); r.finish({});
    check(calls == std::vector<Stage>{Stage::Add}, "a removed later subscriber gets neither alter nor final");
    std::string value;
    check(r.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "20", "the skipped stage subscriber cannot write");
}

void stage_self_unsubscribe(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint64_t handle = 0; std::vector<Stage> calls;
    r.subscribe_stage(77, "bigmod", [&](Stage s, const View&) {
        calls.push_back(s);
        if (s == Stage::Alter) {
            check(r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":"game:plank","field":"maxStack","op":{"add":5}}]})", nullptr, nullptr, nullptr) == KILN_OK, "self-unsubscribing turn submits");
            check(r.unsubscribe(handle) == KILN_OK, "a callback can unsubscribe itself");
        }
        return true;
    }, &handle);
    std::vector<ModInput> kept; BaseModel base;
    r.set_live([&](const stage::LiveHandoff& h) { kept = *h.inputs; base = *h.base; });
    r.run({}); r.finish({});
    check(calls == std::vector<Stage>{Stage::Add, Stage::Alter}, "self-unsubscribe removes final but does not revoke the in-flight turn");
    std::string value;
    check(r.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "25", "the successful in-flight turn stays");
    const auto replay = compose(generated_schema(), base, {}, kept);
    check(replay.fields.at({"items", "game:plank", "maxStack"}).result == Value::integer(25), "self-unsubscribe retains one successful replay, not zero or two");
}

void core_dead_admission_all(const std::string& dir) {
    TreeView view = world(); Files files;
    auto env = env_of(&view, &files, dir, &no_sections);
    env.owner_alive = [](uint64_t) { return false; };
    stage::Runner r(std::move(env));
    uint64_t h = 0; uint32_t accepted = 99;
    check(r.subscribe_stage(77, "bigmod", [](Stage, const View&) { return true; }, &h) == KILN_ERR_REVOKED, "stage admission checks the core before notification");
    check(r.subscribe_ready(77, [](stage::Phase, uint64_t) { return true; }, &h) == KILN_ERR_REVOKED, "ready admission checks the core before notification");
    check(r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[]})", &accepted, nullptr, nullptr) == KILN_ERR_REVOKED && accepted == 0,
          "submit admission checks the core before notification");
}

void cancelled_turn_keeps_other_owner_refusal(const std::string& dir) {
    for (bool revoke : {false, true}) {
        TreeView view = world(); Files files;
        stage::Runner r(env_of(&view, &files, dir, &no_sections));
        uint64_t handle = 0;
        r.subscribe_stage(77, "bigmod", [&](Stage s, const View&) {
            if (s != Stage::Alter) return true;
            check(r.submit(78, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","source":"other-owner","edits":[{"registry":"items","select":"game:plank","field":"notAField","op":99}]})", nullptr, nullptr, nullptr) == KILN_OK,
                  "a different live owner of the same mod submits a refusal");
            if (revoke) r.owner_gone(77);
            return revoke;
        }, &handle);
        r.run({}); r.finish({});
        check(files.report.find("other-owner") != std::string::npos && files.report.find("notAField") != std::string::npos,
              "fault and revoke both preserve the other live owner's refusal diagnostics");
    }
}

void callback_batches_survive_handoff(const std::string& dir) {
    TreeView view = world(); Files files;
    stage::Runner r(env_of(&view, &files, dir, &no_sections));
    uint64_t h = 0; int calls = 0;
    r.subscribe_stage(77, "bigmod", [&](Stage s, const View&) {
        if (s == Stage::Alter) {
            ++calls;
            check(r.submit(77, "bigmod", R"({"ir":1,"mod":"bigmod","stage":"alter","edits":[{"registry":"items","select":"game:plank","field":"maxStack","op":{"add":5}}]})", nullptr, nullptr, nullptr) == KILN_OK, "callback submit");
        }
        return true;
    }, &h);
    std::vector<ModInput> kept; BaseModel base;
    r.set_live([&](const stage::LiveHandoff& x) { kept = *x.inputs; base = *x.base; });
    r.run({}); r.finish({});
    std::string value;
    check(calls == 1 && r.read(2, "items", "game:plank", "maxStack", &value) == KILN_OK && value == "25", "start applies the relative callback once");
    size_t edits = 0;
    for (const auto& mod : kept) {
        check(!mod.code, "the successful handoff retains no author callback");
        for (const auto& batch : mod.batches) edits += batch.edits.size();
    }
    check(edits == 1, "exactly one successful callback edit is recorded");
    for (int repeat = 0; repeat < 2; ++repeat) {
        const Result replay = compose(generated_schema(), base, {}, kept);
        const auto it = replay.fields.find({"items", "game:plank", "maxStack"});
        check(it != replay.fields.end() && it->second.result == Value::integer(25), "replay applies the relative callback once without accumulating it");
    }
}

// KR-4VGP: live publish() prepares (keep_game_texts, counts, saves_json, ReportJob) and destroys superseded
// Results outside Runner::mu; world-thread queries (generation, counts, report_number, preparing, phase,
// on_stage_thread, field_info, read, select, winner_of, report_json, set_hook_lines) never block on publish().
void publish_never_blocks_world_thread_queries(const std::string& dir) {
    TreeView view = world();
    Files files;
    std::mutex files_mu;
    std::mutex gate_mu;
    std::condition_variable gate_cv;
    bool arm_gate = false, parked = false, release_gate = false;
    ReportWriter writer;
    auto env = env_of(&view, &files, dir, &sections);
    env.write_report = [&](const std::string& t) {
        std::lock_guard lk(files_mu);
        files.report = t;
        return true;
    };
    env.write_data = [&](const std::string& rel, const std::string& t) {
        std::lock_guard lk(files_mu);
        files.data[rel] = t;
        return true;
    };
    env.read_data = [&](const std::string& rel) -> std::optional<std::string> {
        std::lock_guard lk(files_mu);
        const auto it = files.data.find(rel);
        return it == files.data.end() ? std::nullopt : std::optional<std::string>(it->second);
    };
    env.log = [&](int level, const std::string& l) {
        std::lock_guard lk(files_mu);
        files.log.push_back(std::to_string(level) + " " + l);
    };
    env.post_report = [&](std::function<void()> fn) { writer.post(std::move(fn)); };
    env.now = [&] {
        std::unique_lock lk(gate_mu);
        if (arm_gate && !parked) {
            parked = true;
            gate_cv.notify_all();
            gate_cv.wait(lk, [&] { return release_gate; });
        }
        return std::string("2026-12-16T12:00:00Z");
    };
    stage::Runner runner(std::move(env));
    stage::LiveHandoff live;
    Result base_result;
    runner.set_live([&](const stage::LiveHandoff& h) { live = h; base_result = *h.result; });
    runner.run({});
    runner.finish({});

    // Build a large Result (~2,500 fields + chains + lines + a lowered-stack save note) to stress prep & destruction.
    auto make_large = [&](int tag, int stack_val, size_t extra_fields, size_t extra_lines) {
        Result r = base_result;
        auto& plank = r.fields[{"items", "game:plank", "maxStack"}];
        plank.base = Value::integer(20);
        plank.result = Value::integer(stack_val);
        plank.winner = "mod" + std::to_string(tag);
        plank.chain.clear();
        ChainRow cr;
        cr.kind = WriterKind::Registry;
        cr.mod = plank.winner;
        cr.who = plank.winner;
        cr.source = "content/big.json";
        cr.op.set = true;
        cr.op.value = Value::integer(stack_val);
        cr.after = Value::integer(stack_val);
        plank.chain.push_back(std::move(cr));
        for (size_t i = 0; i < extra_fields; ++i) {
            FieldOutcome fo;
            fo.base = Value::integer(10);
            fo.result = Value::integer(100 + tag);
            fo.winner = "bulk";
            ChainRow c;
            c.kind = WriterKind::Registry;
            c.mod = "bulk";
            c.who = "bulk";
            c.source = "content/bulk.json";
            c.after = fo.result;
            fo.chain.push_back(std::move(c));
            r.fields[{"items", "game:synth_" + std::to_string(i), "maxStack"}] = std::move(fo);
        }
        r.lines.clear();
        for (size_t i = 0; i < extra_lines; ++i)
            r.lines.push_back({LineKind::Overridden, {"items", "game:synth_" + std::to_string(i), "maxStack"},
                               "bulk", "other", "synthetic line " + std::to_string(tag), Certainty::Certain});
        return r;
    };

    const uint64_t gen_before = runner.generation();
    const uint64_t rep_before = runner.report_number();
    const auto counts_before = runner.counts();
    Result parked_res = make_large(1, 5, 2500, 3);

    {
        std::lock_guard lk(gate_mu);
        arm_gate = true;
    }
    std::thread publisher([&] { live.report(parked_res, false); });
    {
        std::unique_lock lk(gate_mu);
        check(gate_cv.wait_for(lk, std::chrono::seconds(5), [&] { return parked; }),
              "publisher reached off-lock preparation gate");
    }

    // While publish() is parked inside preparation (holding publish_mu), every world-thread query and set_hook_lines
    // must complete immediately without blocking.
    const Line hook_line{LineKind::Overridden, {"items", "game:plank", "maxStack"}, "hookA", "hookB", "hook conflict", Certainty::Certain};
    auto queries = std::async(std::launch::async, [&] {
        stage::Runner::FieldInfo fi;
        std::string val, ids, rep;
        const bool ok_status =
            runner.generation() == gen_before &&
            runner.report_number() == rep_before &&
            runner.counts().edits == counts_before.edits &&
            runner.counts().refused == counts_before.refused &&
            runner.counts().conflicts == counts_before.conflicts &&
            !runner.preparing() &&
            runner.phase() == stage::Phase::Start &&
            !runner.on_stage_thread();
        const bool ok_reads =
            runner.field_info("items.maxStack", &fi) &&
            runner.read(2, "items", "game:plank", "maxStack", &val) == KILN_OK && val == "160" &&
            runner.select(2, "items", "\"*\"", &ids) == KILN_OK && ids.find("game:plank") != std::string::npos &&
            !runner.winner_of({"items", "game:plank", "maxStack"}).empty() &&
            runner.report_json(&rep) == KILN_OK && !rep.empty();
        runner.set_hook_lines({hook_line});
        const bool ok_hook =
            runner.report_number() == rep_before + 1 &&
            runner.counts().conflicts == counts_before.conflicts + 1;
        return ok_status && ok_reads && ok_hook;
    });
    check(queries.wait_for(std::chrono::seconds(2)) == std::future_status::ready && queries.get(),
          "world-thread queries and set_hook_lines completed without waiting on parked publish()");

    {
        std::lock_guard lk(gate_mu);
        release_gate = true;
    }
    gate_cv.notify_all();
    publisher.join();
    writer.wait_idle();

    // After publish() commits, state reflects BOTH parked_res AND the concurrent hook line.
    const auto counts_after = runner.counts();
    check(runner.generation() == gen_before, "non-application publish keeps generation");
    check(runner.report_number() == rep_before + 2, "both set_hook_lines and publish advanced report_number");
    check(counts_after.conflicts == 4, "published conflicts preserve concurrent hook line (3 + 1 = 4, got " +
                                           std::to_string(counts_after.conflicts) + ")");
    std::string plank_val, rep_after;
    check(runner.read(2, "items", "game:plank", "maxStack", &plank_val) == KILN_OK && plank_val == "5",
          "resolved read sees published maxStack 5 (got " + plank_val + ")");
    check(runner.report_json(&rep_after) == KILN_OK && rep_after.find("hook conflict") != std::string::npos &&
              rep_after.find("synthetic line 1") != std::string::npos,
          "report_json merges published result with concurrent hook line");

    // Multi-thread latency & consistency stress: publisher alternates two distinct large Results while two reader
    // threads (client + server world threads) hammer lock-free status queries and reads.
    const Result largeA = make_large(2, 40, 2000, 2);
    const Result largeB = make_large(3, 60, 2200, 5);
    const uint32_t editsA = static_cast<uint32_t>(largeA.added.size() + largeA.removed.size() + largeA.game_texts.size() +
                                                  largeA.fields.size());  // each synthetic + plank has 1 Registry row
    auto count_edits = [](const Result& r) {
        uint32_t e = static_cast<uint32_t>(r.added.size() + r.removed.size() + r.game_texts.size());
        for (const auto& [ref, f] : r.fields)
            for (const auto& c : f.chain) e += c.kind == WriterKind::Registry;
        return e;
    };
    const uint32_t exp_edits_0 = counts_after.edits;
    const uint32_t exp_edits_A = count_edits(largeA);
    const uint32_t exp_edits_B = count_edits(largeB);
    (void)editsA;
    std::atomic<bool> stop{false};
    std::atomic<bool> torn{false};
    std::atomic<bool> non_mono{false};
    std::atomic<uint64_t> max_poll_us{0};
    std::atomic<uint64_t> total_polls{0};
    auto reader_loop = [&] {
        uint64_t last_gen = 0, last_rep = 0;
        while (!stop.load(std::memory_order_acquire)) {
            const auto t0 = std::chrono::steady_clock::now();
            const uint64_t gen = runner.generation();
            const auto c = runner.counts();
            const uint64_t rep = runner.report_number();
            const auto dt = static_cast<uint64_t>(
                std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now() - t0).count());
            uint64_t prev_max = max_poll_us.load(std::memory_order_relaxed);
            while (dt > prev_max && !max_poll_us.compare_exchange_weak(prev_max, dt, std::memory_order_relaxed)) {}
            total_polls.fetch_add(1, std::memory_order_relaxed);
            if (gen < last_gen || rep < last_rep) non_mono.store(true, std::memory_order_relaxed);
            last_gen = gen;
            last_rep = rep;
            const bool valid =
                (c.edits == exp_edits_0 && c.conflicts == 4) ||
                (c.edits == exp_edits_A && c.conflicts == 3) ||
                (c.edits == exp_edits_B && c.conflicts == 6);
            if (!valid || c.failed) torn.store(true, std::memory_order_relaxed);
            std::string v;
            runner.read(2, "items", "game:plank", "maxStack", &v);
            (void)runner.winner_of({"items", "game:plank", "maxStack"});
        }
    };
    std::thread r1(reader_loop), r2(reader_loop);
    for (int i = 0; i < 12; ++i) live.report(i % 2 == 0 ? largeA : largeB, i % 4 == 0);
    stop.store(true, std::memory_order_release);
    r1.join();
    r2.join();
    writer.wait_idle();
    check(!torn.load(), "counts() snapshots never tear across concurrent large publishes");
    check(!non_mono.load(), "generation() and report_number() stay monotonic across concurrent publishes");
    check(total_polls.load() > 100, "world-thread readers completed high-rate lock-free polls (" +
                                        std::to_string(total_polls.load()) + ")");
    check(max_poll_us.load() < 50000, "lock-free status polls stayed well below 50 ms even under heavy publish load (max " +
                                          std::to_string(max_poll_us.load()) + " us)");
}

// KR-4VGP: concurrent publish() + write_live_report() + report_json() + read()/select()/winner_of() +
// set_hook_lines() + declared::Host on_recomposed republish preserve game_texts, game_texts refusals,
// saves_json (with deduplicated save logs), and counts with zero races.
void concurrent_publish_report_and_reads_parity(const std::string& dir) {
    TreeView view = world();
    Files files;
    std::mutex files_mu;
    declared::Host decl_host;
    std::vector<std::string> decl_errs;
    const json decl_doc = {
        {"registrySchema", 1}, {"registry", "bigmod:stats"}, {"declaredBy", "bigmod"}, {"backend", "binder"},
        {"version", "1.0.0"}, {"doc", "Bigmod stats."}, {"applies", "now"},
        {"fields", {{"power", {{"type", "int"}, {"min", 0}, {"max", 1000}, {"ops", "number"}, {"default", 10}}}}}};
    check(decl_host.declare(decl_doc, "bigmod", "registries/stats.json", 10, false, generated_schema(), &decl_errs) &&
              decl_errs.empty(),
          "declared binder registry registered cleanly" + (decl_errs.empty() ? std::string() : (": " + decl_errs.front())));

    ReportWriter writer;
    auto env = env_of(&view, &files, dir, &sections);
    env.declared = &decl_host;
    env.write_report = [&](const std::string& t) {
        std::lock_guard lk(files_mu);
        files.report = t;
        return true;
    };
    env.write_data = [&](const std::string& rel, const std::string& t) {
        std::lock_guard lk(files_mu);
        files.data[rel] = t;
        return true;
    };
    env.read_data = [&](const std::string& rel) -> std::optional<std::string> {
        std::lock_guard lk(files_mu);
        const auto it = files.data.find(rel);
        return it == files.data.end() ? std::nullopt : std::optional<std::string>(it->second);
    };
    env.log = [&](int level, const std::string& l) {
        std::lock_guard lk(files_mu);
        files.log.push_back(std::to_string(level) + " " + l);
    };
    env.post_report = [&](std::function<void()> fn) { writer.post(std::move(fn)); };

    stage::Runner runner(std::move(env));
    stage::LiveHandoff live;
    Result reconciled_start;
    runner.set_live([&](const stage::LiveHandoff& h) {
        live = h;
        reconciled_start = *h.result;
        // Simulate hand_game_texts reconciliation during installing_live == true: sets canonical game_texts + refusal.
        GameTexts gt;
        gt.texts["name"]["en"] = "Oak Plank";
        gt.mods.push_back("bigmod");
        reconciled_start.game_texts[{"items", "game:plank"}] = gt;
        Refusal gtr;
        gtr.mod = "late";
        gtr.source = "content/x.json";
        gtr.stage = Stage::Alter;
        gtr.registry = "items";
        gtr.id = "game:material_t1_wood_logs";
        gtr.field = "game_texts";
        gtr.reason = "game text slot refused at handoff";
        reconciled_start.refused.push_back(gtr);
        h.report(reconciled_start, false);
    });
    runner.run({});
    runner.finish({});
    writer.wait_idle();

    auto make_variant = [&](int stack_val, const std::string& winner_mod) {
        Result r = reconciled_start;
        // Inject bogus game_texts + bogus game_texts refusal to verify publish() always enforces the GameStart snapshot.
        r.game_texts.clear();
        GameTexts bogus;
        bogus.texts["name"]["en"] = "BOGUS OVERWRITE";
        bogus.mods.push_back("evil");
        r.game_texts[{"items", "game:plank"}] = bogus;
        std::erase_if(r.refused, [](const Refusal& x) { return x.field == "game_texts"; });
        auto& plank = r.fields[{"items", "game:plank", "maxStack"}];
        plank.base = Value::integer(20);
        plank.result = Value::integer(stack_val);  // < 20 triggers saves::notes (stackCut)
        plank.winner = winner_mod;
        plank.chain.clear();
        ChainRow c;
        c.kind = WriterKind::Registry;
        c.mod = winner_mod;
        c.who = winner_mod;
        c.source = "content/live.json";
        c.op.set = true;
        c.op.value = Value::integer(stack_val);
        c.after = Value::integer(stack_val);
        plank.chain.push_back(std::move(c));
        return r;
    };
    const Result varA = make_variant(5, "bigmod");
    const Result varB = make_variant(8, "late");
    const uint32_t expected_refused = static_cast<uint32_t>(refusal_count(reconciled_start.refused));

    std::atomic<bool> stop{false};
    std::atomic<bool> bad{false};
    std::string first_err;
    std::mutex err_mu;
    auto fail_with = [&](const std::string& msg) {
        bad.store(true, std::memory_order_relaxed);
        std::lock_guard lk(err_mu);
        if (first_err.empty()) first_err = msg;
    };

    // Thread 1: alternates live.report() and live.changed()
    std::thread t_pub([&] {
        for (int i = 0; i < 40; ++i) {
            if (i % 3 == 0) live.changed(i % 2 == 0 ? varA : varB, true);
            else live.report(i % 2 == 0 ? varA : varB, i % 5 == 0);
        }
    });
    // Thread 2: hammers lock-free status queries
    std::thread t_status([&] {
        uint64_t last_gen = 0, last_rep = 0;
        while (!stop.load(std::memory_order_acquire)) {
            const uint64_t g_now = runner.generation();
            const auto c = runner.counts();
            const uint64_t r_now = runner.report_number();
            if (g_now < last_gen) fail_with("generation decreased");
            if (r_now < last_rep) fail_with("report_number decreased");
            if (c.refused != expected_refused) fail_with("refused count lost game_texts refusal: " + std::to_string(c.refused));
            last_gen = g_now;
            last_rep = r_now;
        }
    });
    // Thread 3: concurrent report_json(), read(), select(), winner_of()
    std::thread t_read([&] {
        while (!stop.load(std::memory_order_acquire)) {
            std::string rep, val, ids;
            if (runner.report_json(&rep) != KILN_OK || rep.empty()) {
                fail_with("report_json failed");
                break;
            }
            if (rep.find("Oak Plank") == std::string::npos || rep.find("BOGUS OVERWRITE") != std::string::npos) {
                fail_with("report_json lost game_texts parity");
                break;
            }
            if (rep.find("game text slot refused at handoff") == std::string::npos) {
                fail_with("report_json lost game_texts refusal");
                break;
            }
            if (runner.read(2, "items", "game:plank", "maxStack", &val) != KILN_OK ||
                (val != "160" && val != "5" && val != "8")) {
                fail_with("unexpected plank maxStack: " + val);
                break;
            }
            if (runner.select(2, "items", "\"*\"", &ids) != KILN_OK || ids.find("game:plank") == std::string::npos) {
                fail_with("select failed: " + ids);
                break;
            }
            const std::string w = runner.winner_of({"items", "game:plank", "maxStack"});
            if (w != "late" && w != "bigmod") {
                fail_with("unexpected winner: " + w);
                break;
            }
        }
    });
    // Thread 4: concurrent set_hook_lines() + declared::Host::provide() triggering on_recomposed republish()
    std::thread t_hooks_decl([&] {
        const Line hl{LineKind::Overridden, {"items", "game:plank", "maxStack"}, "hook1", "hook2", "concurrent hook", Certainty::Certain};
        for (int i = 0; i < 30; ++i) {
            runner.set_hook_lines(i % 2 == 0 ? std::vector<Line>{hl} : std::vector<Line>{});
            std::string why;
            if (!decl_host.provide("bigmod:stats", "bigmod", false, {{"bigmod:hero", {{"power", 10 + i}}}}, &why))
                fail_with("declared provide failed: " + why);
        }
    });

    t_pub.join();
    t_hooks_decl.join();
    stop.store(true, std::memory_order_release);
    t_status.join();
    t_read.join();
    writer.wait_idle();

    check(!bad.load(), "concurrent publish/report/read/hooks/declared parity: " + first_err);

    // Final report_json and written file must both hold intact game_texts, game_texts refusal, and saves notes.
    std::string final_rep;
    check(runner.report_json(&final_rep) == KILN_OK, "final report_json succeeds");
    const json parsed = json::parse(final_rep);
    check(parsed.contains("saves") && parsed["saves"].is_array() && !parsed["saves"].empty(),
          "final report includes saves notes");
    check(final_rep.find("Oak Plank") != std::string::npos && final_rep.find("BOGUS OVERWRITE") == std::string::npos,
          "final report preserves reconciled game_texts");
    check(final_rep.find("game text slot refused at handoff") != std::string::npos,
          "final report preserves game_texts refusal");
    {
        std::lock_guard lk(files_mu);
        check(!files.report.empty() && files.report.find("Oak Plank") != std::string::npos &&
                  files.report.find("\"saves\"") != std::string::npos,
              "written state/registry.json matches final parity");
        // Verify each distinct saves log line was deduplicated (logged once even across 40+ publishes).
        std::map<std::string, int> save_line_counts;
        for (const std::string& l : files.log)
            if (l.find("registry: saves:") != std::string::npos) ++save_line_counts[l];
        check(!save_line_counts.empty(), "at least one saves note was logged");
        for (const auto& [line, n] : save_line_counts)
            check(n == 1, "saves log line logged exactly once (got " + std::to_string(n) + "): " + line);
    }
}

// KR-4VGP R1 audit: installing_live is armed BEFORE Phase::Start is published (blocking prepare_live during the
// write_report -> live_() handoff window), and LiveHandoff's raw ids/nums/old/decoded pointers stay pinned and
// immutable even after deferred prepare_live() installs the full base.
void handoff_maps_pinned_and_prepare_blocked_until_handoff_done(const std::string& dir) {
    TreeView view = world();
    Files files = warm_id_table(dir);
    auto env = env_of(&view, &files, dir, &no_sections);
    env.prepare_live = true;
    std::unique_ptr<stage::Runner> runner;
    KilnResult during_write = KILN_OK;
    bool checked_write_window = false;
    auto orig_write = env.write_report;
    env.write_report = [&](const std::string& t) {
        if (!checked_write_window && runner) {
            checked_write_window = true;
            std::string v;
            // Inside write_report(), phase_ is already Phase::Start, BEFORE live_() has run:
            // prepare_live() MUST fail closed until live_() finishes so handoff maps cannot race or tear.
            std::thread reader([&] { during_write = runner->read(0, "items", "game:material_t1_wood_logs", "maxStack", &v); });
            reader.join();
        }
        return orig_write(t);
    };
    runner = std::make_unique<stage::Runner>(std::move(env));
    stage::LiveHandoff live;
    runner->set_live([&](const stage::LiveHandoff& h) { live = h; });
    runner->run({});
    runner->finish({});
    check(checked_write_window && during_write == KILN_ERR_UNAVAILABLE,
          "prepare_live is blocked during write_report before live_() completes");
    check(live.ids && live.nums && live.old && live.decoded && live.ids->empty() && live.decoded->empty(),
          "deferred handoff maps start empty");
    stage::LiveData full;
    std::string why;
    check(live.prepare && live.prepare(&full, &why) && !full.ids.empty() && !full.decoded.empty(),
          "deferred prepare_live succeeds after handoff: " + why);
    check(live.ids->empty() && live.nums->empty() && live.decoded->empty() && live.base->registries.empty(),
          "retained LiveHandoff raw pointers stay pinned and immutable after prepare_live");
}

// KR-4VGP R1 audit: destroying Runner while declared::Host::provide() fires on_recomposed -> publish()
// synchronizes cleanly via RepublishGate with zero use-after-free or data races.
void republish_gate_safe_during_runner_shutdown(const std::string& dir) {
    TreeView view = world();
    Files files;
    std::mutex files_mu;
    declared::Host decl_host;
    std::vector<std::string> decl_errs;
    const json decl_doc = {
        {"registrySchema", 1}, {"registry", "bigmod:gate"}, {"declaredBy", "bigmod"}, {"backend", "binder"},
        {"version", "1.0.0"}, {"doc", "Shutdown gate test."}, {"applies", "now"},
        {"fields", {{"power", {{"type", "int"}, {"min", 0}, {"max", 1000}, {"ops", "number"}, {"default", 10}}}}}};
    check(decl_host.declare(decl_doc, "bigmod", "registries/gate.json", 11, false, generated_schema(), &decl_errs) &&
              decl_errs.empty(),
          "declared gate test registry registered");

    auto env = env_of(&view, &files, dir, &sections);
    env.declared = &decl_host;
    env.write_report = [&](const std::string& t) {
        std::lock_guard lk(files_mu);
        files.report = t;
        return true;
    };
    env.write_data = [&](const std::string& rel, const std::string& t) {
        std::lock_guard lk(files_mu);
        files.data[rel] = t;
        return true;
    };
    env.read_data = [&](const std::string& rel) -> std::optional<std::string> {
        std::lock_guard lk(files_mu);
        const auto it = files.data.find(rel);
        return it == files.data.end() ? std::nullopt : std::optional<std::string>(it->second);
    };
    env.log = [&](int level, const std::string& l) {
        std::lock_guard lk(files_mu);
        files.log.push_back(std::to_string(level) + " " + l);
    };

    auto runner = std::make_unique<stage::Runner>(std::move(env));
    runner->run({});
    runner->finish({});

    std::atomic<bool> started{false};
    std::atomic<bool> stop{false};
    std::atomic<bool> failed{false};
    std::thread provider([&] {
        int v = 1;
        while (!stop.load(std::memory_order_acquire)) {
            std::string why;
            if (!decl_host.provide("bigmod:gate", "bigmod", false, {{"bigmod:hero", {{"power", (v++ % 500) + 1}}}}, &why)) {
                failed.store(true, std::memory_order_relaxed);
                break;
            }
            started.store(true, std::memory_order_release);
        }
    });
    while (!started.load(std::memory_order_acquire)) std::this_thread::yield();
    std::this_thread::sleep_for(std::chrono::milliseconds(5));
    // Destroy Runner while provider is actively firing on_recomposed -> publish().
    runner.reset();
    // Let provider run several more recomposes after Runner is gone.
    std::this_thread::sleep_for(std::chrono::milliseconds(10));
    stop.store(true, std::memory_order_release);
    provider.join();
    check(!failed.load(), "declared::Host::provide stayed clean across concurrent Runner destruction");
}
}  // namespace

int main(int argc, char** argv) {
    const std::string dir = argc > 1 ? argv[1] : "regmap";
    int failed = 0;
    const std::pair<const char*, std::function<void()>> groups[] = {
        {"R1 skipped_mod_data_applied", [&] { skipped_mod_data_applied(dir); }},
        {"R1b other_side_mod_skipped", [&] { other_side_mod_skipped(dir); }},
        {"R1c hosting_client_keeps_ordered_server_mods", [&] { hosting_client_keeps_ordered_server_mods(dir); }},
        {"R2 id_table_overwritten", [&] { id_table_overwritten(dir); }},
        {"R2b id_table_lists_reference_tables", [&] { id_table_lists_reference_tables(dir); }},
        {"R3 submit_unbound_owner", [&] { submit_unbound_owner(dir); }},
        {"R4 worldload_ready_event", [&] { worldload_ready_event(dir); }},
        {"P2 transaction_snapshot_is_not_worldload", [&] { transaction_snapshot_is_not_worldload(dir); }},
        {"Q1 live_report_written_off_thread", [&] { live_report_written_off_thread(dir); }},
        {"Q1 report_writer_thread", [&] { report_writer_thread(dir); }},
        {"Q1r live_report_text_outside_the_lock", [&] { live_report_text_outside_the_lock(dir); }},
        {"Q1r live_report_bad_utf8", [&] { live_report_bad_utf8(dir); }},
        {"Q1r report_writer_flush", [&] { report_writer_flush(); }},
        {"P2 unused_live_base_is_lazy", [&] { unused_live_base_is_lazy(dir); }},
        {"stage-raw-uaf eager_base_raw_outlives_the_model", [&] { eager_base_raw_outlives_the_model(dir); }},
        {"stage-raw-uaf gate_document_raw_edit_over_the_base_cache", [&] { gate_document_raw_edit_over_the_base_cache(dir); }},
        {"stage-raw-uaf gate_document_raw_edit_on_every_start_kind", [&] { gate_document_raw_edit_on_every_start_kind(dir); }},
        {"NS1 registry_users_decode_at_the_stage", [&] { registry_users_decode_at_the_stage(dir); }},
        {"J1b view_readers_decode_at_the_stage", [&] { view_readers_decode_at_the_stage(dir); }},
        {"review-j1d view_readers_warm_the_view_catalog", [&] { view_readers_warm_the_view_catalog(dir); }},
        {"TM2 advanced_view_readers_prepare_nothing", [&] { advanced_view_readers_prepare_nothing(dir); }},
        {"J1b warm_on_request", [&] { warm_on_request(dir); }},
        {"J1b review warm_during_the_live_handoff", [&] { warm_during_the_live_handoff(dir); }},
        {"base3 data_only_start_warms_on_request", [&] { data_only_start_warms_on_request(dir); }},
        {"J1b preparation_holds_back_no_other_call", [&] { preparation_holds_back_no_other_call(dir); }},
        {"freeze world_thread_reads_never_wait_for_the_base", [&] { world_thread_reads_never_wait_for_the_base(dir); }},
        {"freeze failed_preparation_clears_preparing", [&] { failed_preparation_clears_preparing(dir); }},
        {"P2 full_live_base_uses_cache", [&] { full_live_base_uses_cache(dir); }},
        {"P2 cache_without_entry_metadata_is_rejected", [&] { cache_without_entry_metadata_is_rejected(dir); }},
        {"P2 entry_backend_admission_and_inherited_reads", [&] { entry_backend_admission_and_inherited_reads(dir); }},
        {"P2 full_live_cache_keeps_boot_targets", [&] { full_live_cache_keeps_boot_targets(dir); }},
        {"P2 lazy_base_waits_for_live_handoff", [&] { lazy_base_waits_for_live_handoff(dir); }},
        {"P2 lazy_base_keeps_pre_patch_resource_bytes", [&] { lazy_base_keeps_pre_patch_resource_bytes(dir); }},
        {"nit ledger_reads_are_not_kept_for_first_use", [&] { ledger_reads_are_not_kept_for_first_use(dir); }},
        {"nit flagged_stage_without_a_base_refuses_first_use", [&] { flagged_stage_without_a_base_refuses_first_use(dir); }},
        {"R6 handoff_keeps_outside_refusals", [&] { handoff_keeps_outside_refusals(dir); }},
        {"R5 cache_misses_added_resource", [&] { cache_misses_added_resource(dir); }},
        {"P2 revoked_queue", [&] { revoked_queue(dir); }},
        {"P2 revoked_only_queue", [&] { revoked_only_queue(dir); }},
        {"P2 revoked_registration", [&] { revoked_registration(dir); }},
        {"P2 ready_snapshot_revoke", [&] { ready_snapshot_revoke(dir); }},
        {"P2 ready_snapshot_unsubscribe", [&] { ready_snapshot_unsubscribe(dir); }},
        {"P2 stage_self_revoke", [&] { stage_self_revoke(dir, Stage::Add); }},
        {"P2 stage_self_revoke_valid_edit", [&] { stage_self_revoke(dir, Stage::Alter); }},
        {"P2 ready_fault_removed", [&] { ready_fault_removed(dir); }},
        {"P2 owner_notification_bridge", [&] { owner_notification_bridge(dir); }},
        {"P2 core_dead_before_notification", [&] { core_dead_before_notification(dir); }},
        {"P2 worldload_snapshot_revoke", [&] { worldload_snapshot_revoke(dir); }},
        {"P2 callback_batches_survive_handoff", [&] { callback_batches_survive_handoff(dir); }},
        {"P2 faulted_callback_not_replayed", [&] { callback_cancellation_is_not_replayed(dir, 0); }},
        {"P2 revoked_callback_not_replayed", [&] { callback_cancellation_is_not_replayed(dir, 1); }},
        {"P2 concurrent_revoke_not_replayed", [&] { callback_cancellation_is_not_replayed(dir, 2); }},
        {"P2 stage_cross_unsubscribe", [&] { stage_cross_removal(dir, false); }},
        {"P2 stage_cross_revoke", [&] { stage_cross_removal(dir, true); }},
        {"P2 stage_self_unsubscribe", [&] { stage_self_unsubscribe(dir); }},
        {"P2 core_dead_admission_all", [&] { core_dead_admission_all(dir); }},
        {"P2 cancelled_turn_keeps_other_owner_refusal", [&] { cancelled_turn_keeps_other_owner_refusal(dir); }},
        {"KR-4VGP publish_never_blocks_world_thread_queries", [&] { publish_never_blocks_world_thread_queries(dir); }},
        {"KR-4VGP concurrent_publish_report_and_reads_parity", [&] { concurrent_publish_report_and_reads_parity(dir); }},
        {"KR-4VGP handoff_maps_pinned_and_prepare_blocked_until_handoff_done", [&] { handoff_maps_pinned_and_prepare_blocked_until_handoff_done(dir); }},
        {"KR-4VGP republish_gate_safe_during_runner_shutdown", [&] { republish_gate_safe_during_runner_shutdown(dir); }}};
    for (const auto& [name, fn] : groups) {
        try {
            fn();
            std::printf("registry-stage-review: PASS %s\n", name);
        } catch (const std::exception& e) {
            ++failed;
            std::printf("registry-stage-review: FAIL %s: %s\n", name, e.what());
        }
    }
    std::printf("registry-stage-review: %d check(s), %d failed group(s)\n", checks, failed);
    return failed ? 1 : 0;
}
