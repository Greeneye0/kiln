// SPDX-License-Identifier: MIT
// kiln.content, host test (sync-over-edits): what a joined client holds of a field its server sent when the client has the same mod.
// The server's side and the client's are two worlds of the same made-up game, one after the other: the mod "change" (built for the
// Gate) edits a game item and an item of its own the way Content.Apply does (code_frontend.cpp, then the pack code for the rest),
// the server's state is the real export (packs.cpp export_changes_json), and the client applies it as the content sync does
// (packs.cpp apply_pack in the band sync_seq_base gives, the owner "server sync"). Real store, registry and Gate front end.
//   - a relative edit, an absolute one that differs (another local config) and an equal one, of a game item and of the mod's own;
//   - leaving, a reload of the mod while joined, a server value that changes while joined, another code write while joined;
//   - a field the server did not send stays the client's own, matchServer's put-backs included (as before).
#define KILN_GATE_WRITES_NO_MAIN
#include "gamedata_gate_writes_test.cpp"
#include "../refs.h"

namespace kc {
bool is_kitbash_key(const Schema&, const std::string&) { return false; }  // no references and no recipes in these documents
void kitbash(const Schema&, const std::string&, const nlohmann::ordered_json&, const ItemFind&, const std::vector<uintptr_t>&, KitbashOut*, uintptr_t) {}
bool nc_is_new(uint32_t, uint32_t) { return false; }
bool read_recipe_stacks(const Entry&, uint32_t, std::vector<KilnContentStack>*) { return false; }
void nc_pack_add(KilnOwner, uint32_t, const std::string&, const std::string&, ApplyResult*) { throw std::runtime_error("unexpected definition"); }
}  // namespace kc

namespace {
constexpr KilnOwner SYNC = 99;
const std::string kWood = "Material_T1_Wood_Logs", kOwn = "change.zone-0";
std::string doc_of(const std::string& item, const std::string& path, const std::string& op) {
    return "{\"items\": {\"" + item + "\": {\"" + path + "\": " + op + "}}}";
}
std::string both(const std::string& op) { return "{\"items\": {\"" + kWood + "\": {\"maxStackSize\": " + op + "}, \"" + kOwn + "\": {\"maxStackSize\": " + op + "}}}"; }
// Content.Apply of a mod built for the Gate (content.cpp t_apply_json): its one-to-one values are registry edits, the rest its code
void content_apply(KilnOwner owner, const std::string& mod, const std::string& text) {
    std::lock_guard lock(store_mutex());
    codefront::ojson rest;
    size_t edits = 0;
    std::vector<std::string> kept;
    codefront::apply(owner, mod, codefront::ojson::parse(text), &rest, &edits, &kept);
    ApplyResult r;
    check(apply_pack(owner, 0, rest.dump(), mod, &r) && r.errors.empty(), "the mod's document applies: " + (r.errors.empty() ? "" : r.errors[0]));
}
std::string serve(const std::string& mod_doc) {  // the server: its world, the mod's edits, the state it sends
    own_world(1);
    if (!mod_doc.empty()) content_apply(77, "change", mod_doc);
    codefront::settle();
    uint32_t n = 0;
    return export_changes_json(0, &n);
}
void client(const std::string& mod_doc) {  // the client's world with its own mods, not joined yet
    own_world(1);
    set_owner_label(SYNC, "server sync");
    if (!mod_doc.empty()) content_apply(77, "change", mod_doc);
    codefront::settle();
}
void sync(const std::string& state, const std::string& source = "server sync") {  // ContentSync.Apply's native half
    ApplyResult r;
    static const bool before = std::getenv("KILN_SYNC_AS_CODE") != nullptr;  // the proof: the state as one more code layer, as up to 33.27
    check(apply_pack(SYNC, before ? 0 : sync_seq_base(SYNC, source), state, source, &r) && r.errors.empty() && r.warnings.empty() && r.applied > 0,
          "the state applies: " + (!r.errors.empty() ? r.errors[0] : !r.warnings.empty() ? r.warnings[0] : std::to_string(r.applied) + " value(s)"));
}
void take_off() {  // ContentSync.Leave, and the first step of every Apply
    store_drop_owner(SYNC);
    store_flush(nullptr);
}
uint32_t wood() { return at<uint32_t>(WOOD_AT); }
uint32_t own() { return at<uint32_t>(OWN_AT); }
int g_wrong = 0;
void same(const std::string& what, uint32_t server, uint32_t now) {
    ++checks;
    if (server != now) ++g_wrong;
    std::printf("  %-66s server %3u, client %3u%s\n", what.c_str(), server, now, server == now ? "" : "   <-- WRONG");
}

void the_four_cases() {
    const std::tuple<const char*, std::string, std::string> cases[] = {
        {"mul 2 on both sides", R"({"mul": 2})", R"({"mul": 2})"},
        {"an absolute value that differs (local config)", "30", "70"},
        {"an equal absolute value", "30", "30"},
        {"mul 2 on the server, mul 3 on the client", R"({"mul": 2})", R"({"mul": 3})"},
    };
    for (const auto& [name, there, here] : cases) {
        const std::string state = serve(both(there));
        const uint32_t sw = wood(), so = own();
        client(both(here));
        const uint32_t cw = wood(), co = own();
        sync(state);
        same(std::string("a game item, ") + name, sw, wood());
        same(std::string("the mod's own item, ") + name, so, own());
        take_off();
        same(std::string("left the server, ") + name + ": own values back", cw, wood());
        same("  and of the mod's own item", co, own());
    }
}

// The mod's own item by its Kiln id through the registry itself (Registry.Edit), which 33.27 takes too
void registry_edit(const std::string& op) {
    uint64_t h = 0;
    RegistryLiveReply reply;
    const std::string ir = R"({"ir":1,"mod":"change","stage":"alter","edits":[{"registry":"items","select":"change:zone-0","field":"maxStack","op":)" + op + "}]}";
    check(registry_live_begin(77, "change", 4, &h) == KILN_OK && registry_live_submit(77, h, ir, &reply, nullptr) == KILN_OK &&
              registry_live_commit(77, h, &reply) == KILN_OK && reply.outcome == RegistryLiveOutcome::Applied, "the registry edit lands: " + reply.reason);
}
void own_item_by_registry_id() {
    own_world(1);
    registry_edit(R"({"mul": 2})");
    uint32_t n = 0;
    const std::string state = export_changes_json(0, &n);
    const uint32_t server = own();
    client("");
    registry_edit(R"({"mul": 2})");
    sync(state);
    same("the mod's own item, a registry edit mul 2 on both sides", server, own());
    take_off();
    same("left the server", 20, own());
}

void while_joined() {
    g_registry_now_ms = [] { return g_now; };
    const std::string twice = serve(both(R"({"mul": 2})")), thrice = serve(both(R"({"mul": 3})"));
    client(both(R"({"mul": 2})"));
    sync(twice);
    // the mod is loaded again: its edits go and come back, the server's state is not sent again
    codefront::forget(77);
    store_flush(nullptr);
    same("the mod taken out while joined: the server's value", 20, wood());
    content_apply(77, "change", both(R"({"mul": 2})"));
    codefront::settle();
    same("the mod loaded again while joined", 20, wood());
    same("  its own item", 20, own());
    // the server's value changes: a new state
    take_off(), sync(thrice);
    same("the server's value changes while joined", 30, wood());
    same("  its own item", 30, own());
    // the mod's next write of the field on the client (its own copy of the server's code runs)
    content_apply(77, "change", both("55"));
    codefront::settle();
    same("the client's mod writes the field while joined", 30, wood());
    // and code of a mod that isn't built for the Gate, later than the state
    ApplyResult r;
    apply_pack(500, 0, both("44"), "older mod", &r);
    same("an older mod's code writes it while joined", 30, wood());
    take_off(), sync(twice);  // (the game's value moves, so the later-writes look builds registry.json again)
    same("the server's value changes again, over both writes", 20, wood());
    // what the client's code reads and registry.json says is what the game holds
    std::string read;
    const KilnResult rc = registry_live_read("items", "game:material_t1_wood_logs", "maxStack", &read, "change");
    check(rc == KILN_OK && read == "20",
          "a pass of the client's mod reads the server's value beneath its own row: " + read);
    for (int tick = 0; tick < 4; ++tick) g_now += 20000, registry_live_publish();  // the pending report goes out first, then the look
    const auto row = json_field({"items", "game:material_t1_wood_logs", "maxStack"});
    const auto& w = row["writers"];
    const auto lines = std::count_if(g_last_report.lines.begin(), g_last_report.lines.end(), [](const registry::Line& l) {
        return l.field.id == "game:material_t1_wood_logs" && l.text.find("the server's value 20 lies over change's 55") != std::string::npos; });
    check(row["result"] == 20 && w.size() == 3 && w[0]["value"] == 44 && w[1]["mod"] == "change" && w[1]["value"] == 55 && w[2]["value"] == 20 && lines == 1,
          "registry.json: the older mod's code, the mod's edit, the server's row last, and one line that it lies over the mod's (" +
              std::to_string(lines) + "): " + row.dump());
    take_off();
    same("left: what the client's mods last wrote", 55, wood());
    store_drop_owner(500), store_flush(nullptr);
}

void not_sent() {
    const std::string state = serve(doc_of(kWood, "maxStackSize", "30"));
    client("{\"items\": {\"" + kWood + "\": {\"rarity\": \"Epic\"}, \"" + kOwn + "\": {\"maxStackSize\": 70}}}");
    sync(state);
    same("a field only the client changed (another field of the item)", 3, at<uint32_t>(WOOD_AT + 4));
    same("an item only the client changed", 70, own());
    same("the field the server sent", 30, wood());
    // matchServer's put-back of what only this game changed is no value of the server's: where it lay before
    sync(R"({"items": {"Material_T1_Wood_Logs": {"rarity": {"mul": 1}}}})", "server sync: put back");
    same("matchServer's put-back leaves a Gate mod's client-only edit, as before", 3, at<uint32_t>(WOOD_AT + 4));
    take_off();
    same("left: its own again", 3, at<uint32_t>(WOOD_AT + 4));
}
}  // namespace

int main() {
    std::vector<std::string> errs;
    g_regmap = std::make_shared<registry::map::RegMap>();
    if (!registry::map::load_dir(KILN_REGMAP_DIR, "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", g_regmap.get(), &errs)) return 2;
    kc::g_api = &g_fake_api;
    kc::gd_boot();
    int failed = 0;
    for (auto& [name, fn] : std::initializer_list<std::pair<const char*, void (*)()>>{
             {"the_four_cases", the_four_cases}, {"own_item_by_registry_id", own_item_by_registry_id}, {"while_joined", while_joined}, {"not_sent", not_sent}}) {
        const int before = g_wrong;
        std::printf("%s\n", name);
        try {
            fn();
        } catch (const std::exception& e) {
            ++failed;
            std::printf("FAIL %s: %s\n", name, e.what());
            continue;
        }
        if (g_wrong != before) ++failed;
        std::printf("%s %s\n", g_wrong == before ? "ok  " : "FAIL", name);
    }
    std::printf("sync-over-edits: %d checks, %d wrong value(s), %d failed test(s)\n", checks, g_wrong, failed);
    return failed ? 1 : 0;
}
