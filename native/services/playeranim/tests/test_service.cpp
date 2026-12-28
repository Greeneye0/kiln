// SPDX-License-Identifier: MIT
// Execute the actual service lifecycle on the host, with fake assets/types/core tables, never a game process.
#include "../playeranim.cpp"

#include "../../../core/src/services/animation_sequences.h"
#include "../../world/kiln_world_lifetime_internal.h"
#include "services/kiln_abilities.h"
#include "services/kiln_players.h"
#include "services/kiln_world.h"

static_assert(std::string_view(kiln::animation::service).starts_with("kiln.internal."));
static_assert(sizeof(KilnPaTarget) == 32 && offsetof(KilnPaTarget, player_session) == 24);
#include <iostream>
#include <map>
#include <thread>

using namespace kpa;
namespace {
std::string root;
int callbacks = 0;
KilnAssetsApi assets{};
KilnBootApiV1 boot_api{};
std::map<std::string, uint64_t> boot_committed_mods;  // committed authors and their generation
// kiln.boot's other owners: (generation, state), e.g. KILN_BOOT_STATE_STAGED while the mod's OnBoot runs, or excluded
std::map<std::string, std::pair<uint64_t, uint32_t>> boot_owner_states;
// finish_owner(ACCEPT) closes the author while the public state is still STAGED.
std::string active_author = "a";
bool have_author_view = true;
bool KILN_CALL author_open(KilnStr mod, uint64_t generation) {
    const auto it = boot_owner_states.find(active_author);
    return std::string_view(mod.ptr, mod.len) == active_author && it != boot_owner_states.end() &&
           it->second.first == generation && it->second.second == KILN_BOOT_STATE_STAGED && !boot_committed_mods.contains(active_author);
}
kiln::boot_svc::AuthorApi author_view{{sizeof(kiln::boot_svc::AuthorApi), 1}, &author_open};
KilnApi api{};
KilnAssetsInternalApi internals{};
bool boot_throws = false;
KilnResult path(int32_t kind, char* out, size_t cap, size_t* n) {
    const std::string s = root + (kind == KILN_PATH_MODS ? "/mods" : "/state");
    *n = s.size();
    if (cap <= s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out, s.c_str(), s.size() + 1);
    return KILN_OK;
}
// As kiln.boot answers (boot_service.cpp b_owner_state): an id that takes no part is KILN_OK, NOT_PARTICIPATING.
KilnResult KILN_CALL boot_owner_state(KilnStr mod, KilnBootOwnerStateV1* out) {
    if (!mod.ptr || !out || out->size < sizeof(KilnBootOwnerStateV1)) return KILN_ERR_INVALID_ARGUMENT;
    const std::string id(mod.ptr, mod.len);
    out->generation = 0;
    out->state = KILN_BOOT_STATE_NOT_PARTICIPATING;
    if (const auto it = boot_committed_mods.find(id); it != boot_committed_mods.end()) {
        out->generation = it->second;
        out->state = KILN_BOOT_STATE_COMMITTED;
    } else if (const auto other = boot_owner_states.find(id); other != boot_owner_states.end()) {
        out->generation = other->second.first;
        out->state = other->second.second;
    }
    return KILN_OK;
}
// kiln.bodies: "mod|what|graph" of every request for more room
KilnBodiesApi bodies_api{};
std::vector<std::string> wants;
int bodies_looked_up = 0;
bool bodies_called_locked = false;
KilnResult KILN_CALL body_want(KilnStr mod, KilnStr what, const uint8_t graph[16]) {
    std::thread probe([] {
        if (std::unique_lock lock(kpa::g_mu, std::try_to_lock); !lock) bodies_called_locked = true;
    });
    probe.join();
    Guid g;
    std::memcpy(g.b.data(), graph, 16);
    wants.push_back(std::string(mod.ptr, mod.len) + "|" + std::string(what.ptr, what.len) + "|" + g.text());
    return KILN_OK;
}
const void* service(KilnStr name, uint32_t) {
    if (std::string_view(name.ptr, name.len) == KILN_BODIES_SERVICE) {
        ++bodies_looked_up;
        bodies_api.header = {sizeof bodies_api, KILN_BODIES_VERSION};
        bodies_api.want = &body_want;
        return &bodies_api;
    }
    const std::string_view n(name.ptr, name.len);
    if (n == "kiln.assets") return &assets;
    if (n == KILN_ASSETS_INTERNAL_SERVICE) return internals.registry_entry ? &internals : nullptr;
    if (n == KILN_BOOT_SERVICE && boot_throws) throw std::runtime_error("the disk is gone");
    if (n == KILN_BOOT_SERVICE) return &boot_api;
    if (n == kiln::boot_svc::author_service && have_author_view) return &author_view;
    return nullptr;
}
KilnResult ready(void(KILN_CALL* fn)(void*), void* user) {
    ++callbacks;
    fn(user);  // kiln.assets calls synchronously when already up; the callback must be able to take g_mu.
    return KILN_OK;
}
std::string logged;  // every kiln.log line since the last clear
void log(KilnOwner, int32_t, KilnStr s) {
    logged.append(s.ptr, s.len).push_back('\n');
    std::cout << std::string_view(s.ptr, s.len) << std::endl;
}
KilnTickFn watch_tick{};
KilnResult tick(KilnOwner, int32_t, KilnTickFn fn, void*, KilnHandle*) {
    watch_tick = fn;
    return KILN_OK;
}
uint32_t side() { return KILN_SIDE_SERVER; }

// The villager merge's lifecycle (villager_locked): a fake kiln.caps (the villagers.combat.body row, the reports), kiln.assets
// serving the synthetic villager and player graphs of gen_villager_cases.py, the bundled layouts as the types.
std::map<std::string, std::pair<uint32_t, std::string>> rows;  // reported: name -> (state, text)
bool body_row = false;
std::string body_names;
KilnResult caps_find(KilnStr name, KilnCapRow* out) {
    if (std::string_view(name.ptr, name.len) != "villagers.combat.body" || !body_row) return KILN_ERR_NOT_FOUND;
    out->state = KILN_CAP_AVAILABLE;
    out->text = {body_names.data(),body_names.size()};
    out->reason = KILN_CAP_REASON_NONE;
    return KILN_OK;
}
KilnResult caps_report(KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr text) {
    rows[std::string(name.ptr, name.len)] = {state, std::string(text.ptr, text.len)};
    return KILN_OK;
}
KilnCapsApi caps{};
// INT3: the asset registry's references kiln.playeranim declares (kiln.assets ref_declare)
std::vector<std::string> refs;
KilnResult ref_declare(KilnOwner, KilnStr json) {
    refs.emplace_back(json.ptr, json.len);
    return KILN_OK;
}
Bytes villager_bin, player_bin, merged_bin, put_bytes;
int reads = 0, puts = 0;
uint32_t put_flags = 0;
KilnResult put_rc = KILN_OK;
// The player merge's fixture (boot_state_graph_tests): a JointAnimation the game serves under every clip GUID but those in
// `unserved`, and the merged player graph kiln.assets was given.
Bytes clip_bin, player_put;
uint32_t clip_type = 0;
std::set<std::string> unserved;
int player_puts = 0;
KilnResult player_put_rc = KILN_OK;
std::string guid_of(const KilnAssetKey* k) {
    Guid g;
    std::memcpy(g.b.data(), k->guid, 16);
    return g.text();
}
Bytes slurp(const std::string& p);
std::string rig_dir;
size_t dependencies = 0;
bool fail_clip = false, skip_clip = false;
std::string served_key;
Bytes crafter_put, served_clip, original_crafter;
KilnResult res_read(const KilnAssetKey* k, void* buf, size_t cap, size_t* n) {
    ++reads;
    // the villager graph as served: what a put that was taken left there, else the game's
    const Bytes* b = guid_of(k) == kVillagerGraph ? (puts && put_rc == KILN_OK && !put_bytes.empty() ? &put_bytes : &villager_bin)
                     : guid_of(k) == kPlayerGraph ? &player_bin : nullptr;
    Bytes from_file;
    if (!original_crafter.empty() && guid_of(k) == kc::villagercombat::Blacksmith.graph) b = &original_crafter;
    if (!b && !rig_dir.empty()) {
        const auto key = guid_of(k) + "-" + std::to_string(k->type);
        from_file = key == served_key ? served_clip : slurp(rig_dir + "/" + key);
        if (!from_file.empty()) b = &from_file;
    }
    if (!b && clip_type && k->type == clip_type && !clip_bin.empty() && !unserved.contains(guid_of(k))) b = &clip_bin;
    if (!b) return KILN_ERR_NOT_FOUND;
    *n = b->size();
    if (!buf || cap < b->size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, b->data(), b->size());
    return KILN_OK;
}
KilnResult res_put(KilnOwner, const KilnAssetKey* k, const void* data, size_t len, uint32_t flags) {
    if (guid_of(k) == kPlayerGraph) {
        ++player_puts;
        if (flags != (KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN)) return KILN_ERR_INVALID_ARGUMENT;
        if (player_put_rc == KILN_OK) player_put.assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
        return player_put_rc;
    }
    if (!rig_dir.empty() && guid_of(k) != kVillagerGraph) {
        if (flags == (KILN_ASSET_PUT_NEW | KILN_ASSET_PUT_PIN) && crafter_put.empty()) {
            ++dependencies;
            if (dependencies == 3 && fail_clip) return KILN_ERR_INVALID_ARGUMENT;
            if (dependencies == 3 && skip_clip) return KILN_OK;
            served_key = guid_of(k) + "-" + std::to_string(k->type);
            served_clip.assign(static_cast<const uint8_t*>(data),static_cast<const uint8_t*>(data)+len);
            return KILN_OK;
        }
        if (guid_of(k) != kc::villagercombat::Blacksmith.graph || flags != (KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN))
            return KILN_ERR_INVALID_ARGUMENT;
        crafter_put.assign(static_cast<const uint8_t*>(data),static_cast<const uint8_t*>(data)+len);
        return KILN_OK;
    }
    ++puts;
    if (guid_of(k) != kVillagerGraph) return KILN_ERR_INVALID_ARGUMENT;
    put_flags = flags;
    put_bytes.assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
    return put_rc;
}
Bytes slurp(const std::string& p) {
    std::ifstream f(p, std::ios::binary);
    return Bytes(std::istreambuf_iterator<char>(f), {});
}
// One start of the villager merge alone: on_resources_ready with no player state to merge.
void villager_start() {
    g_started = false;
    g_state.store(KILN_PA_UNTOUCHED);
    g_vstate.store(KILN_PA_WAITING);
    g_voff_reason.clear();
    g_vhash = kZeroHash;
    g_ventered.clear();
    rows.clear();
    reads = puts = 0;
    put_bytes.clear();
    g_graphs.clear();
    g_vstates.clear();
    on_resources_ready(nullptr);
}
// kiln.assets' asset registry: the villager graph's entry. One served layer of a mod's, or `entry_layers`.
std::string entry_layers;
KilnResult mod_registry(const KilnAssetKey* key, char* out, size_t cap, size_t* n) {
    if (guid_of(key) != kVillagerGraph || key->type != fnv1a(kGraphType)) return KILN_ERR_NOT_FOUND;
    const std::string text = std::string(R"({"id":"game:animation/)") + kVillagerGraph + R"(","layers":[)" +
                             (entry_layers.empty() ? R"({"who":"kiln.assets","mod":"othermod","generation":1,"served":true})" : entry_layers) + "]}";
    *n = text.size();
    if (cap < text.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out, text.c_str(), text.size() + 1);
    return KILN_OK;
}
// graph_info of the villager graph: source, mod, hash (KILN_PA_SOURCE_* + 100 * the result when it fails).
struct Seen {
    uint32_t source;
    std::string mod, hash;
};
Seen seen_villager(const char* guid = kVillagerGraph) {
    Guid g;
    Guid::parse(guid, &g);
    KilnPaGraphInfo info{};
    info.size = sizeof info;
    if (const KilnResult rc = t_graph_info(g.b.data(), &info); rc != KILN_OK) return {100u * static_cast<uint32_t>(rc), "", ""};
    return {info.source, std::string(info.mod.ptr, info.mod.len), std::string(info.hash.ptr, info.hash.len)};
}
int enters_villager(uint32_t id) {
    Guid g;
    Guid::parse(kVillagerGraph, &g);
    uint32_t out = 9;
    return t_graph_enters(g.b.data(), id, &out) == KILN_OK ? static_cast<int>(out) : -1;
}
bool villager_state_tests(const std::string& cases, const std::string& types_json);
bool villager_tests(const std::string& cases, const std::string& types_json) {
    villager_bin = slurp(cases + "/v1.bin");
    player_bin = slurp(cases + "/p1.bin");
    merged_bin = slurp(cases + "/m1.bin");
    auto db = std::make_unique<TypeDb>();
    std::string why;
    const Bytes types_text = slurp(types_json);
    if (villager_bin.empty() || merged_bin.empty() || !TypeDb::from_json(std::string(types_text.begin(), types_text.end()), db.get(), &why)) {
        std::cout << "FAIL villager fixtures: " << why << std::endl;
        return false;
    }
    g_db = std::move(db);
    caps.header.size = sizeof caps;
    caps.find = caps_find;
    caps.report = caps_report;
    g_caps = &caps;
    assets.header.size = sizeof assets;
    assets.resource_read = res_read;
    assets.resource_put = res_put;
    g_assets = &assets;
    g_api = &api;
    api.service = service;
    internals.header.size = sizeof internals;
    g_cfg = Config{};
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };
    // Exercise publication even on a runner with no game archives. The asset
    // service may accept NEW and silently keep a different copy of the key.
    {
        Guid graph;
        Guid::parse(kc::villagercombat::Blacksmith.graph,&graph);
        rig_dir = cases;
        original_crafter = {1,2};
        CrafterMerge sample;
        sample.graph = {9,8};
        for (uint8_t i : {1,2,3}) {
            Guid id{};
            id.b[0] = i;
            sample.assets.push_back({id,fnv1a(kJointAnim),{i}});
        }
        auto refused = [&](const Bytes& original, const char* reason) {
            dependencies = 0;
            try { publish_crafter(graph,original,sample); }
            catch (const std::runtime_error& e) {
                return std::string_view(e.what()).find(reason) != std::string_view::npos &&
                       dependencies == 3 && crafter_put.empty();
            }
            return false;
        };
        skip_clip = true;
        say(refused(original_crafter,"did not serve"), "skip a private put and retain the original graph");
        skip_clip = false;
        say(refused({0,1},"changed during"), "retain a newer graph written during conversion");
        dependencies = 0;
        publish_crafter(graph,original_crafter,sample);
        say(dependencies == 3 && crafter_put == sample.graph, "publish only after all private resources are readable");
        original_crafter.clear();
        served_key.clear();
        served_clip.clear();
        crafter_put.clear();
        rig_dir.clear();
        dependencies = 0;
    }
    if (std::ifstream(cases + "/combat")) {
        auto game_graph = [&](const std::string& guid) { return slurp(cases + "/" + guid + "-" + std::to_string(fnv1a(kGraphType))); };
        const auto save_v = villager_bin, save_p = player_bin;
        rig_dir = cases;
        villager_bin = game_graph(kVillagerGraph);
        player_bin = game_graph(kPlayerGraph);
        body_row = true;
        body_names = "1 villager template(s) get a combat body: game:npc_workshop_blacksmith01";
        fail_clip = true;
        villager_start();
        say(dependencies == 3 && crafter_put.empty() && put_bytes == slurp(cases + "/combat"),
            "a refused dependency leaves the original crafter graph and other villagers intact");
        std::string failed = g_vcrafters;
        fail_clip = false;
        skip_clip = true;
        dependencies = 0;
        villager_start();
        say(dependencies == 3 && crafter_put.empty(), "a skipped private put cannot leave an incomplete graph");
        skip_clip = false;
        dependencies = 0;
        villager_start();
        say(dependencies > 200 && !crafter_put.empty() && crafter_put == slurp(cases + "/" + kc::villagercombat::Blacksmith.graph) &&
            t_villager_crafter_hash().len == 16 && failed != g_vcrafters && t_villager_legacy_hash().len == 16,
            "publish the blacksmith graph last with its own join fingerprint");
        body_names = "1 villager template(s) get a combat body: game:base_npc";
        dependencies = 0;
        crafter_put.clear();
        villager_start();
        say(dependencies == 0 && crafter_put.empty() && t_villager_crafter_hash().len == 0,
            "another villager does not opt in the blacksmith");
        body_names.clear();
        rig_dir.clear();
        villager_bin = save_v;
        player_bin = save_p;
    }
    // no bodies in this start: nothing read, nothing put, untouched and available
    body_row = false;
    villager_start();
    say(g_vstate == KILN_PA_UNTOUCHED && reads == 0 && puts == 0 && rows.count("anim.villager_states") && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE &&
            t_villager_enters(0x12345678) == 0 && std::string_view(t_villager_hash().ptr) == kZeroHash,
        "villager merge: no combat bodies, nothing read or put, the game's graph, row available");
    Seen now = seen_villager();
    say(now.source == KILN_PA_SOURCE_GAME && now.mod.empty() && now.hash == kZeroHash && enters_villager(fnv_guid_text(derive("game", "state", "Hit"))) == 0,
        "graph_info: the game's own villager graph, zero hash, without the hit state");
    say(seen_villager("11111111-2222-3333-4444-555555555555").source == 100u * KILN_ERR_NOT_FOUND, "graph_info: no such graph");
    g_vstate.store(KILN_PA_WAITING);
    say(seen_villager().source == 100u * KILN_ERR_UNAVAILABLE, "graph_info: unavailable before the resource service is up");
    // bodies: the merged graph is put once, pinned, the bytes the Python makes, and the lookup answers
    body_row = true;
    villager_start();
    const uint32_t hit = fnv_guid_text(derive("game", "state", "Hit"));
    say(g_vstate == KILN_PA_MERGED && puts == 1 && put_flags == (KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN) && put_bytes == merged_bin,
        "villager merge: bodies, the merged graph put once, pinned, byte for byte the reference's");
    say(t_villager_enters(hit) == 1 && t_villager_enters(0x12345678) == 0 && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE &&
            std::string_view(t_villager_hash().ptr, 16) == g_vreport["graphHash"].get<std::string>() && t_villager_state() == KILN_PA_MERGED,
        "villager merge: the lookup enters the hit state, the hash and the row");
    now = seen_villager();
    say(now.source == KILN_PA_SOURCE_KILN && now.mod.empty() && now.hash == g_vreport["graphHash"].get<std::string>() && enters_villager(hit) == 1 &&
            enters_villager(0x12345678) == 0,
        "graph_info: Kiln's merged graph, its hash, and graph_enters reads the served bytes");
    say(status_text().find("\"villager\"") != std::string::npos, "villager merge: status.json has the villager part");
    auto reported = [](bool expected) {
        const auto status = ojson::parse(status_text());
        return status.at("capability").at("reported") == expected &&
               status.at("villager").at("capability").at("reported") == expected;
    };
    report_row();
    say(reported(true), "status counts both accepted capability rows");
    caps.report = [](KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    report_row();
    report_villager_row();
    say(reported(false), "status clears both reported flags when kiln.caps refuses the rows");
    caps.report = caps_report;
    // kiln.assets refuses the put: off, the reason, the row unavailable, nothing entered
    put_rc = KILN_ERR_UNAVAILABLE;
    villager_start();
    say(g_vstate == KILN_PA_OFF && g_voff_reason.find("refused the merged villager graph") != std::string::npos &&
            rows["anim.villager_states"].first == KILN_CAP_UNAVAILABLE && t_villager_enters(hit) == 0,
        "villager merge: a refused put turns it off with the reason");
    internals.registry_entry = mod_registry;
    g_graphs.clear();
    now = seen_villager();
    say(now.source == KILN_PA_SOURCE_MOD && now.mod == "othermod" && now.hash == graph_hash(villager_bin),
        "graph_info: a graph a mod serves in its place, by name and hash");
    // Kiln's own layer over a mod's copy (a resource patch): Kiln's, made in that mod's
    const auto layered = [&](const char* layers) {
        entry_layers = layers;
        g_graphs.clear();
        now = seen_villager();
        entry_layers.clear();
        return now;
    };
    layered(R"({"who":"old","mod":"old","generation":0,"served":false,"state":"beneath"},{"who":"new","mod":"new","generation":1,"served":false,"state":"beneath"},)"
            R"({"who":"kiln.content","generation":1,"served":true},{"who":"late","mod":"late","generation":0,"served":false,"state":"beneath"})");
    say(now.source == KILN_PA_SOURCE_KILN && now.mod == "new" && now.hash == graph_hash(villager_bin),
        "graph_info: Kiln's changes in a mod's copy name the mod whose copy it is");
    layered(R"({"who":"kiln.content","generation":0,"served":true},{"who":"x","mod":"x","generation":1,"served":false,"state":"skipped: no such game key"})");
    say(now.source == KILN_PA_SOURCE_KILN && now.mod.empty(), "graph_info: a layer the game does not take is no copy under it");
    internals.registry_entry = nullptr;
    put_rc = KILN_OK;
    // a mod's own copy of the graph: the moves go into it where they fit it, and where they don't it is left as it is, by name
    const auto doc = ojson::parse(std::ifstream(cases + "/villager-cases.json"), nullptr, false);
    const auto case_file = [&](const char* name, const char* which) {
        for (const auto& c : doc["cases"])
            if (c["name"] == name) return slurp(cases + "/" + c[which].get<std::string>());
        return Bytes();
    };
    const Bytes games = villager_bin;
    villager_bin = case_file("native sprint", "villager");
    const Bytes theirs_merged = case_file("native sprint", "merged");
    internals.registry_entry = mod_registry;
    villager_start();
    now = seen_villager();
    say(!theirs_merged.empty() && theirs_merged != merged_bin && g_vstate == KILN_PA_MERGED && puts == 1 && put_bytes == theirs_merged &&
            now.source == KILN_PA_SOURCE_KILN && now.mod == "othermod" && g_vrow_text.find("mod othermod's copy") != std::string::npos,
        "villager merge: into a mod's copy of the graph, named in the row and by graph_info");
    villager_bin = case_file("Run state missing", "villager");
    villager_start();
    now = seen_villager();
    say(!villager_bin.empty() && g_vstate == KILN_PA_OFF && puts == 0 &&
            g_voff_reason.rfind("mod othermod replaces the villagers' graph (402df515) and Kiln's moves don't fit it: ", 0) == 0 &&
            now.source == KILN_PA_SOURCE_MOD && now.mod == "othermod" && now.hash == graph_hash(villager_bin),
        "villager merge: a mod's copy they don't fit is served as it is, and the reason names the mod");
    // a copy with Kiln's moves in it already (a cook's copy of the game's graph has them): served with them, not refused
    villager_bin = case_file("a copy that holds Kiln's moves and states of its own", "villager");
    logged.clear();
    villager_start();
    now = seen_villager();
    say(!villager_bin.empty() && g_vstate == KILN_PA_MERGED && puts == 1 && put_bytes == villager_bin && t_villager_enters(hit) == 1 &&
            now.source == KILN_PA_SOURCE_KILN && now.mod == "othermod" && g_vrow_text.find("mod othermod's copy") != std::string::npos,
        "villager merge: a mod's copy that has Kiln's moves already keeps them");
    say(logged.find("mod othermod replaces the villagers' graph (402df515): Kiln's moves are in that copy already") != std::string::npos &&
            logged.find("nested under") == std::string::npos,
        "villager merge: the log says that the copy had them");
    internals.registry_entry = nullptr;
    villager_bin = games;
    // the lab switch and the config switch fail closed
    g_cfg.test_villager_missing_field = "hierarchy";
    villager_start();
    say(g_vstate == KILN_PA_OFF && g_voff_reason.find("has no field hierarchy") != std::string::npos && puts == 0, "villager merge: the lab switch fails closed, nothing put");
    g_cfg = Config{};
    g_cfg.villager = false;
    villager_start();
    say(g_vstate == KILN_PA_OFF && reads == 0 && puts == 0 && rows["anim.villager_states"].first == KILN_CAP_UNAVAILABLE, "villager merge: \"villager\": false turns it off");
    g_cfg = Config{};
    g_caps = nullptr;
    g_assets = nullptr;
    g_db.reset();
    return all;
}

// Playback tests: pose sequences emit EnableAbilityEvent + SetAnimationEvent, fail closed when ability reflection is
// absent, and sequence_frame/sequence_change yield cleanly while RangedWeapon or InRangeCombat is active.
bool playback_tests() {
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };

    auto make_type = [](const char* name, uint32_t kind, uint32_t size, uint32_t align,
                        const char* inner = nullptr) {
        Type t;
        t.name = name;
        t.hash = fnv1a(name);
        t.kind = kind;
        t.size = size;
        t.align = align;
        if (inner) {
            t.inner = inner;
            t.has_inner = true;
        }
        return t;
    };
    auto add_field = [](Type& t, const char* name, const char* type, uint64_t off) {
        Field f;
        f.name = name;
        f.type = type;
        f.has_type = true;
        f.offset = off;
        t.fields.push_back(std::move(f));
        t.has_fields = true;
    };
    enum class BadLayout { None, Locomotion, Runtime, TriggerType, Playback, AbilityAlias, ActiveAlias, NoAim,
                           HolsterAlias, AbilityType, StateType, PlaybackType };
    auto build_db = [&](bool with_enable_event, bool with_primary_flag, bool with_holster = true,
                        BadLayout bad = BadLayout::None) {
        TypeDb db;
        db.add(make_type("keen::bool", K_BOOL, 1, 1));
        db.add(make_type("keen::uint8", K_U8, 1, 1));
        db.add(make_type("keen::uint32", K_U32, 4, 4));
        db.add(make_type("keen::int64", K_S64, 8, 8));
        db.add(make_type("keen::uint64", K_U64, 8, 8));
        db.add(make_type("keen::Guid", K_GUID, 16, 4));
        {
            auto t = make_type("keen::ecs::DynamicNetworkLocomotion", K_STRUCT, 8, 4);
            add_field(t, "currentIdleAnimation", "keen::uint32", 0);
            add_field(t, "currentWalkAnimation", "keen::uint32", bad == BadLayout::Locomotion ? 2 : 4);
            db.add(std::move(t));
        }
        db.add(make_type("keen::BlobString", K_BLOB_STRING, 8, 4));
        db.add(make_type("keen::BlobVariant", K_BLOB_VARIANT, 12, 4));
        db.add(make_type("keen::BlobArray<keen::BlobVariant>", K_BLOB_ARRAY, 8, 4, "keen::BlobVariant"));
        {
            auto t = make_type("keen::Time", K_STRUCT, 8, 8);
            add_field(t, "value", "keen::uint64", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::MajorDirection", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"Invalid", 0}};
            t.has_values = true;
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::AbilityFlag", K_ENUM, 1, 1, "keen::uint8");
            t.has_values = true;
            const std::vector<std::pair<const char*, uint64_t>> flags = {
                {"CanTriggerPrimary", 0}, {"CanTriggerHeavy", 1}, {"CanTriggerSecondary", 2},
                {"CanTriggerSpecialAbility", 3}, {"CanRangedCombatShoot", 4}, {"CanUseTool", 5},
                {"CanEvade", 6}, {"CanBlock", 7}, {"CanUseLongerStunParry", 8}, {"CanJump", 9},
                {"CanTriggerGlider", 10}, {"CanInteract", 11}, {"CanSprint", 12}, {"CanSneak", 13},
                {"CanStandUp", 14}, {"CanSit", 15}, {"CanClimb", 16}, {"CanTriggerStunBreak", 17},
                {"CanExternallyAbortSequence", 18}, {"CanAbortSequenceByDeath", 19}, {"CanShowHitReaction", 20},
                {"CanChangeCombatTargetOrHardLockCandidate", 21}, {"CanChangeVisceralTarget", 22},
                {"CanChangeInteractionTarget", 23}, {"CanChangeBuildingCursor", 24}, {"CanRecharge", 25},
                {"CanMove", 26}, {"CanRotate", 27}, {"CanCancel", 28},
            };
            for (const auto& [nm, val] : flags) {
                if (!with_primary_flag && std::string_view(nm) == "CanTriggerPrimary") continue;
                t.values.push_back({nm, bad == BadLayout::AbilityAlias && std::string_view(nm) == "CanMove" ? 0 : val});
            }
            db.add(std::move(t));
        }
        db.add(make_type("keen::Bitmask32<keen::actor::AbilityFlag>", K_BM32, 4, 4, "keen::actor::AbilityFlag"));
        db.add(make_type("keen::actor::AbilityMask", K_TYPEDEF, 4, 4, "keen::Bitmask32<keen::actor::AbilityFlag>"));
        {
            auto t = make_type("keen::ActionSequenceEvent", K_STRUCT, 16, 8);
            add_field(t, "time", "keen::Time", 0);
            add_field(t, "duration", "keen::Time", 8);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::SetAnimationEvent", K_STRUCT, 40, 8, "keen::ActionSequenceEvent");
            add_field(t, "animationName", "keen::Guid", 16);
            add_field(t, "retriggerAnimation", "keen::bool", 32);
            db.add(std::move(t));
        }
        if (with_enable_event) {
            auto t = make_type("keen::actor::EnableAbilityEvent", K_STRUCT, 24, 8, "keen::ActionSequenceEvent");
            add_field(t, "mask", bad == BadLayout::AbilityType ? "keen::uint32" : "keen::actor::AbilityMask", 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::SubSequence", K_STRUCT, 48, 8);
            add_field(t, "name", "keen::BlobString", 0);
            add_field(t, "length", "keen::Time", 8);
            add_field(t, "sourceSubSequenceId", "keen::Guid", 16);
            add_field(t, "majorDirection", "keen::actor::MajorDirection", 32);
            add_field(t, "events", "keen::BlobArray<keen::BlobVariant>", 40);
            db.add(std::move(t));
        }
        db.add(make_type("keen::BlobArray<keen::actor::SubSequence>", K_BLOB_ARRAY, 8, 4, "keen::actor::SubSequence"));
        {
            auto t = make_type("keen::actor::ActorSequenceResource", K_STRUCT, 24, 8);
            add_field(t, "resourceId", "keen::Guid", 0);
            add_field(t, "subSequences", "keen::BlobArray<keen::actor::SubSequence>", 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::StateFlag", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"Dead", 7}, {"InRangeCombat", 25}, {"InRangeCombatPreparing", 26}, {"InRangeCombatShooting", 27}};
            if (bad == BadLayout::NoAim) t.values.pop_back();
            t.has_values = true;
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::ActionSequenceFlags", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"IsActive", 0}};
            t.has_values = true;
            if (bad == BadLayout::ActiveAlias) t.values.push_back({"Other", t.values.front().value});
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ranged_weapon::State", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"Holster", 0}, {"Aim", 1}, {"AimAndCharge", 2}, {"Fire", 3}, {"FireEaseOut", 4}};
            if (bad == BadLayout::HolsterAlias) t.values.back().value = 0;
            if (!with_holster) t.values.erase(t.values.begin());
            t.has_values = true;
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ranged_weapon::StateMachine", K_STRUCT, 8, 8);
            add_field(t, "currentState", "keen::ranged_weapon::State", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ecs::RangedWeapon", K_STRUCT, 16, 8);
            add_field(t, "stateMachine", "keen::ranged_weapon::StateMachine", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::SequenceRuntimeId", K_STRUCT, 24, 8);
            add_field(t, "sequenceId", "keen::uint32", 0);
            add_field(t, "triggerTime", "keen::int64", 8);
            add_field(t, "callIndex", "keen::uint8", bad == BadLayout::Runtime ? 15 : 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::ActionSequenceTriggerContext", K_STRUCT, 24, 8);
            add_field(t, "sequenceRuntimeId", "keen::actor::SequenceRuntimeId", 0);
            db.add(std::move(t));
        }
        db.add(make_type("keen::Bitmask64<keen::actor::StateFlag>", K_BM64, 8, 8, "keen::actor::StateFlag"));
        db.add(make_type("keen::actor::StateMask", K_TYPEDEF, 8, 8, "keen::Bitmask64<keen::actor::StateFlag>"));
        db.add(make_type("keen::Bitmask8<keen::actor::ActionSequenceFlags>", K_BM8, 1, 1,
                         bad == BadLayout::PlaybackType ? "keen::actor::StateFlag" : "keen::actor::ActionSequenceFlags"));
        db.add(make_type("keen::actor::ActionSequenceState", K_TYPEDEF, 1, 1, "keen::Bitmask8<keen::actor::ActionSequenceFlags>"));
        {
            auto t = make_type("keen::actor::PlaybackContext", K_STRUCT, 8, 8);
            add_field(t, "state", "keen::actor::ActionSequenceState", bad == BadLayout::Playback ? 8 : 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::CurrentAction", K_STRUCT, 8, 8);
            add_field(t, "playbackContext", "keen::actor::PlaybackContext", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ecs::Actor", K_STRUCT, 48, 8);
            add_field(t, "currentState", bad == BadLayout::StateType ? "keen::uint64" : "keen::actor::StateMask", 0);
            add_field(t, "currentAction", "keen::actor::CurrentAction", 8);
            add_field(t, "sequenceRuntimeId", "keen::actor::SequenceRuntimeId", 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ecs::ActorInput", K_STRUCT, 24, 8);
            add_field(t, "triggerContext", bad == BadLayout::TriggerType ? "keen::actor::SequenceRuntimeId" :
                      "keen::actor::ActionSequenceTriggerContext", 0);
            db.add(std::move(t));
        }
        db.finish();
        return db;
    };

    static struct FakePlayback {
        std::map<uint32_t, Bytes> stored;
        std::vector<KilnAssetKey> listed;
        uint32_t last_played = 0, last_trigger = 0;
        uint8_t next_call = 1;
        uint32_t locomotion[2] = {10, 20};
        uint8_t actor_buf[48]{};
        uint8_t input_buf[24]{};
        uint8_t ranged_buf[16]{};
        bool has_ranged = true;
        uint32_t ranged_size = sizeof ranged_buf;
        uint64_t joined_step = 1;
        uint64_t live_account = 77;
        uint64_t session = 1;
        uint32_t generation = 1;
        uint32_t ecs = KILN_WORLD_CAP_ECS_READ;
        bool covered = true;
        KilnWorldLifetimeInternalApi lifetime{};
        KilnCapsApi caps{};
        KilnCapsChangedFn changed{};
        KilnApi api{};
        KilnAssetsApi assets{};
        KilnWorldApi world{};
        KilnPlayersApi players{};
        KilnAbilitiesApi abilities{};
        kiln::animation::Bridge bridge{};
    } fake;
    fake = {};

    fake.assets.header.size = sizeof fake.assets;
    fake.assets.resource_list = [](uint32_t, KilnAssetKey* out, size_t cap, size_t* count) -> KilnResult {
        *count = fake.listed.size();
        if (out) {
            const size_t n = std::min(cap, fake.listed.size());
            if (n) std::memcpy(out, fake.listed.data(), n * sizeof(KilnAssetKey));
        }
        return cap < *count ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    };
    fake.assets.resource_put = [](KilnOwner, const KilnAssetKey* k, const void* data, size_t len, uint32_t) -> KilnResult {
        const uint32_t id = fnv1a(k->guid, 16);
        fake.stored[id].assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
        fake.listed.push_back(*k);
        return KILN_OK;
    };
    fake.bridge.header.size = sizeof fake.bridge;
    fake.bridge.stage = [](const uint8_t[16]) -> KilnResult { return KILN_OK; };
    fake.bridge.ready = [](uint32_t, uintptr_t) -> bool { return true; };

    fake.caps.header.size = sizeof fake.caps;
    fake.caps.report = caps_report;
    fake.caps.subscribe = [](KilnOwner, KilnCapsChangedFn cb, void*, KilnHandle* out) -> KilnResult {
        fake.changed = cb;
        *out = 1;
        return KILN_OK;
    };
    fake.lifetime.header = {sizeof fake.lifetime, KILN_WORLD_LIFETIME_INTERNAL_VERSION};
    fake.lifetime.ready = [](char*, size_t) -> KilnResult { return fake.covered ? KILN_OK : KILN_ERR_UNAVAILABLE; };
    fake.world.header.size = sizeof fake.world;
    fake.world.capabilities = []() -> uint32_t { return fake.ecs; };
    fake.world.in_program = []() -> uint32_t { return 0; };
    fake.world.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity, KilnObjectRef* out) -> KilnResult {
        *out = {};
        out->session = fake.session;
        out->generation = fake.generation;
        out->layout_stamp = 1;
        return KILN_OK;
    };
    fake.world.game_program_find = [](uint32_t, KilnStr name) -> int32_t {
        return std::string_view(name.ptr, name.len) == "locomotion_animation" ? 1 : 0;
    };
    fake.world.game_program_contract = [](uint32_t, int32_t index, uint32_t* c, char*, uint32_t, uint32_t*) -> KilnResult {
        *c = index == 1 ? 0xd318945f : 0xbf5abdf2;
        return KILN_OK;
    };
    fake.world.component = [](KilnEntity, uint32_t type, uint32_t* size) -> const void* {
        if (type == fnv1a("keen::ecs::DynamicNetworkLocomotion")) {
            *size = sizeof fake.locomotion;
            return fake.locomotion;
        }
        if (type == fnv1a("keen::ecs::Actor")) { *size = sizeof fake.actor_buf; return fake.actor_buf; }
        if (type == fnv1a("keen::ecs::ActorInput")) { *size = sizeof fake.input_buf; return fake.input_buf; }
        if (type == fnv1a("keen::ecs::RangedWeapon") && fake.has_ranged) {
            *size = fake.ranged_size;
            return fake.ranged_buf;
        }
        *size = 0;
        return nullptr;
    };

    fake.players.header.size = sizeof fake.players;
    fake.players.get = [](KilnEntity e, KilnPlayer* out) -> KilnResult {
        out->entity = e;
        out->slot = e - 1;
        out->handle = 64 + out->slot;
        out->account_id = 77;
        out->joined_step = fake.joined_step;
        out->state = KILN_PLAYER_IN_GAME;
        out->flags = KILN_PLAYER_FROM_RECORDS;
        return KILN_OK;
    };
    fake.players.raw_slot = [](uint32_t slot, KilnPlayerSlotRaw* out) -> KilnResult {
        if (out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
        out->state = 3;
        out->entity = slot + 1;
        out->handle = 64 + slot;
        out->account_id = fake.live_account;
        return KILN_OK;
    };

    fake.abilities.header.size = sizeof fake.abilities;
    fake.abilities.sequence_play = [](KilnEntity, uint32_t seq, uint32_t trigger) -> KilnResult {
        fake.last_played = seq;
        fake.last_trigger = trigger;
        const int64_t when = 500;
        const uint8_t call = fake.next_call++;
        std::memcpy(fake.input_buf + 0, &seq, 4);
        std::memcpy(fake.input_buf + 8, &when, 8);
        std::memcpy(fake.input_buf + 16, &call, 1);
        return KILN_OK;
    };

    fake.api.on_tick_thread = []() -> bool { return true; };
    fake.api.server_world = []() -> uintptr_t { return 1; };
    fake.api.feature = [](KilnStr) -> bool { return true; };
    fake.api.log = log;
    fake.api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_WORLD_SERVICE) return &fake.world;
        if (n == KILN_WORLD_LIFETIME_INTERNAL_SERVICE) return &fake.lifetime;
        if (n == KILN_CAPS_SERVICE) return &fake.caps;
        if (n == KILN_PLAYERS_SERVICE) return &fake.players;
        if (n == KILN_ABILITIES_SERVICE) return &fake.abilities;
        if (n == kiln::animation::service) return &fake.bridge;
        return nullptr;
    };

    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    const TypeDb db = build_db(/*with_enable_event=*/true, /*with_primary_flag=*/true);
    playback::load_layouts(db);

    Guid stop_id, pose1_id, pose2_id, oneshot_id, anim_state;
    Guid::parse("11111111-1111-1111-1111-111111111111", &stop_id);
    Guid::parse("22222222-2222-2222-2222-222222222222", &pose1_id);
    Guid::parse("33333333-3333-3333-3333-333333333333", &pose2_id);
    Guid::parse("44444444-4444-4444-4444-444444444444", &oneshot_id);
    Guid::parse("55555555-5555-5555-5555-555555555555", &anim_state);

    const auto ready = fake.bridge.ready;
    fake.bridge.ready = nullptr;
    say(!playback::register_sequence(db, stop_id, {}, 6, "kiln.animation-stop") && fake.stored.empty(),
        "playback: a missing readiness callback prevents registration");
    fake.bridge.ready = ready;
    const auto list = fake.assets.resource_list;
    fake.assets.resource_list = [](uint32_t, KilnAssetKey*, size_t, size_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    say(!playback::register_sequence(db, stop_id, {}, 6, "kiln.animation-stop") && fake.stored.empty(),
        "playback: a failed registry size probe cannot publish a sequence");
    fake.assets.resource_list = list;
    const bool stop_ok = playback::register_sequence(db, stop_id, {}, 6, "kiln.animation-stop");
    const bool pose1_ok = playback::register_sequence(db, pose1_id, anim_state, 216'000, "test.saddle", /*allow_actions=*/true);
    const bool pose2_ok = playback::register_sequence(db, pose2_id, anim_state, 216'000, "test.saddle_trot", /*allow_actions=*/true);
    const bool oneshot_ok = playback::register_sequence(db, oneshot_id, anim_state, 60, "test.oneshot", /*allow_actions=*/false);
    say(stop_ok && pose1_ok && pose2_ok && oneshot_ok, "playback: stop, pose (allow_actions), and one-shot sequences register");

    // Decode pose1 bytes and verify EnableAbilityEvent + SetAnimationEvent
    bool pose_events_ok = false;
    if (pose1_ok) {
        const auto& bytes = fake.stored.at(fnv_guid(pose1_id));
        const Value decoded = Decoder(db).decode(db.get("keen::actor::ActorSequenceResource"), bytes);
        const auto& subs = decoded.at("subSequences").items;
        if (subs.size() == 1) {
            const auto& evs = subs[0].at("events").items;
            if (evs.size() == 2 && evs[0].k == VK::Variant && evs[0].s == "keen::actor::EnableAbilityEvent" &&
                evs[1].k == VK::Variant && evs[1].s == "keen::actor::SetAnimationEvent") {
                const uint64_t m = evs[0].items[0].at("mask").u;
                const uint64_t expected_combat =
                    (1ull << 0) | (1ull << 1) | (1ull << 2) | (1ull << 3) | (1ull << 4) | (1ull << 5) |
                    (1ull << 7) | (1ull << 14) | (1ull << 18) | (1ull << 19) | (1ull << 20) | (1ull << 21) |
                    (1ull << 22) | (1ull << 23) | (1ull << 24) | (1ull << 25);
                // 28, CanCancel: the right mouse button would stop the pose and never reach the aim
                const uint64_t forbidden =
                    (1ull << 6) | (1ull << 8) | (1ull << 9) | (1ull << 10) | (1ull << 11) | (1ull << 12) |
                    (1ull << 13) | (1ull << 15) | (1ull << 16) | (1ull << 17) | (1ull << 26) | (1ull << 27) |
                    (1ull << 28);
                const bool mask_exact = (m == expected_combat) && ((m & forbidden) == 0);
                const bool zero_time = evs[0].items[0].at("time").at("value").u == 0 &&
                                       evs[0].items[0].at("duration").at("value").u == 0;
                const bool anim_ok = evs[1].items[0].at("animationName").g == anim_state &&
                                     evs[1].items[0].at("retriggerAnimation").u == 1;
                pose_events_ok = mask_exact && zero_time && anim_ok;
            }
        }
    }
    say(pose_events_ok, "playback: pose sequence encodes exact combat/abort EnableAbilityEvent (excluding dodge/locomotion/climb) + SetAnimationEvent");

    // Decode one-shot bytes and verify ONLY SetAnimationEvent is emitted
    bool oneshot_events_ok = false;
    if (oneshot_ok) {
        const auto& bytes = fake.stored.at(fnv_guid(oneshot_id));
        const Value decoded = Decoder(db).decode(db.get("keen::actor::ActorSequenceResource"), bytes);
        const auto& evs = decoded.at("subSequences").items[0].at("events").items;
        oneshot_events_ok = evs.size() == 1 && evs[0].k == VK::Variant && evs[0].s == "keen::actor::SetAnimationEvent";
    }
    say(oneshot_events_ok, "playback: one-shot sequence (allow_actions=false) emits only SetAnimationEvent");

    // Fail-closed checks when EnableAbilityEvent or required AbilityFlag is missing
    {
        Guid bad1, bad2;
        Guid::parse("66666666-6666-6666-6666-666666666666", &bad1);
        Guid::parse("77777777-7777-7777-7777-777777777777", &bad2);
        const TypeDb no_ev = build_db(/*with_enable_event=*/false, /*with_primary_flag=*/true);
        const TypeDb no_primary = build_db(/*with_enable_event=*/true, /*with_primary_flag=*/false);
        const size_t before = fake.stored.size();
        const bool r1 = playback::register_sequence(no_ev, bad1, anim_state, 60, "test.bad1", /*allow_actions=*/true);
        const bool r2 = playback::register_sequence(no_primary, bad2, anim_state, 60, "test.bad2", /*allow_actions=*/true);
        say(!r1 && !r2 && fake.stored.size() == before,
            "playback: allow_actions fails closed if EnableAbilityEvent or CanTriggerPrimary is absent");
        const auto aliased = build_db(true, true, true, BadLayout::AbilityAlias);
        say(!playback::register_sequence(aliased, bad1, anim_state, 60, "test.alias", true) && fake.stored.size() == before,
            "playback: a combat ability sharing its bit with movement refuses the pose");
        const auto scalar = build_db(true, true, true, BadLayout::AbilityType);
        say(!playback::register_sequence(scalar, bad1, anim_state, 60, "test.scalar", true) && fake.stored.size() == before,
            "playback: a scalar in place of the ability mask refuses the pose");
    }

    // sequence_frame & sequence_change behavior across idle, active pose, direct swap, ranged Aim/FireEaseOut, and Holster
    KilnPaTarget target{};
    const auto component = fake.world.component;
    fake.world.component = nullptr;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    say(playback::capture(1, &target) == KILN_ERR_UNAVAILABLE, "playback: a missing world callback disables capture");
    auto identity = [] { return rows.at("anim.nonplayer_identity").first; };
    say(identity() == KILN_CAP_UNAVAILABLE, "playback: a missing world callback also holds nonplayer identity");
    fake.world.component = component;
    fake.ecs = 0;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    KilnPaTarget actor{};
    say(identity() == KILN_CAP_UNAVAILABLE && playback::capture(2048, &actor) == KILN_ERR_UNAVAILABLE,
        "playback: a ledger alone cannot qualify actor capture before world reads are ready");
    fake.ecs = KILN_WORLD_CAP_ECS_READ;
    KilnCapRow row{};
    row.size = sizeof row;
    row.name = {"world.ecs_read", sizeof("world.ecs_read") - 1};
    row.state = KILN_CAP_AVAILABLE;
    if (fake.changed) fake.changed(&row, KILN_CAP_CHANGE_SET, nullptr);
    say(identity() == KILN_CAP_AVAILABLE && playback::capture(2048, &actor) == KILN_OK,
        "playback: a later world ready callback qualifies the same binding");
    uint32_t a = 100, b = 200;
    auto write = [&] { return playback::locomotion(&actor, &a, &b, &a, &b); };
    ++fake.generation;
    say(write() == KILN_ECS_ERR_STALE, "playback: reuse of the actor id invalidates the old target");
    fake.generation = 0;
    KilnPaTarget other{};
    say(playback::capture(2048, &other) == KILN_ERR_UNAVAILABLE, "playback: no incarnation refuses capture");
    fake.generation = 1;
    ++fake.session;
    say(write() == KILN_ECS_ERR_STALE, "playback: switching worlds invalidates the old target");
    fake.session = 1;
    fake.covered = false;
    say(write() == KILN_ERR_UNAVAILABLE && playback::capture(2048, &other) == KILN_ERR_UNAVAILABLE &&
        playback::capture(1, &other) == KILN_OK && fake.locomotion[0] == 10 && fake.locomotion[1] == 20,
        "playback: ledger loss blocks actor writes even before world withdraws the row, players still work");
    fake.covered = true;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    say(identity() == KILN_CAP_AVAILABLE, "playback: a world already ready at bind qualifies actor capture");
    const bool cap_ok = playback::capture(1, &target) == KILN_OK;
    fake.players.header.size = offsetof(KilnPlayersApi, raw_slot);
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    say(playback::capture(1, &other) != KILN_OK && playback::capture(2048, &other) == KILN_OK,
        "playback: a short player table cannot qualify a login and leaves nonplayer identity intact");
    fake.players.header.size = sizeof fake.players;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    KilnPaFrame frame{};
    KilnPaSequence idle{}, queued{};
    const uint32_t p1 = fnv_guid(pose1_id), p2 = fnv_guid(pose2_id);

    uint32_t rest = 30, walk = 40;
    playback::load_layouts(build_db(true, true, true, BadLayout::Locomotion));
    say(playback::locomotion(&target, &rest, &walk, &rest, &walk) == KILN_ERR_UNAVAILABLE &&
        fake.locomotion[0] == 10 && fake.locomotion[1] == 20,
        "playback: overlapping locomotion fields refuse the exchange before writing");
    for (const auto malformed : {BadLayout::Runtime, BadLayout::TriggerType, BadLayout::Playback,
                                 BadLayout::ActiveAlias, BadLayout::NoAim, BadLayout::StateType, BadLayout::PlaybackType}) {
        playback::load_layouts(build_db(true, true, true, malformed));
        say(playback::sequence_frame(&target, &frame) == KILN_ERR_UNAVAILABLE,
            "playback: refuse ambiguous tickets, nested states and unavailable actor flags");
    }
    playback::load_layouts(db);
    say(playback::locomotion(&target, &rest, &walk, &rest, &walk) == KILN_OK && rest == 10 && walk == 20 &&
        fake.locomotion[0] == 30 && fake.locomotion[1] == 40,
        "playback: in-place locomotion exchange writes both requested values and returns the previous pair");
    fake.world.in_program = []() -> uint32_t { return 1; };
    say(playback::sequence_change(&target, 42, &idle, &queued) == KILN_ERR_WRONG_THREAD,
        "playback: reject in-program requests before consulting the boot registry");
    fake.world.in_program = []() -> uint32_t { return 0; };
    const bool idle_ok = cap_ok && playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 0 &&
                         playback::sequence_change(&target, p1, &idle, &queued) == KILN_OK && queued.id == p1;
    say(idle_ok, "playback: idle player reports playing=0 and starts saddle pose");

    KilnPaSequence cancel = queued;
    say(playback::sequence_change(&target, 0, &cancel, &cancel) == KILN_OK && !cancel.id &&
        playback::sequence_frame(&target, &frame) == KILN_OK && !frame.pending.id,
        "playback: an in-place ticket cancels its own pending trigger");

    fake.api.tick_info = [](KilnTickInfo* out) -> KilnResult {
        if (out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
        out->clock = 600;
        out->clock_period = 16'666'667;
        return KILN_OK;
    };
    int64_t now = -1;
    say(playback::clock_now(&now) == KILN_OK && now == 600 * int64_t{16'666'667} && playback::clock_now(nullptr) == KILN_ERR_INVALID_ARGUMENT,
        "playback: the server's clock is its tick times the tick's length");
    fake.world.in_program = []() -> uint32_t { return 1; };
    const bool wrong_place = playback::clock_now(&now) == KILN_ERR_WRONG_THREAD;
    fake.world.in_program = []() -> uint32_t { return 0; };
    fake.api.tick_info = nullptr;
    say(wrong_place && playback::clock_now(&now) == KILN_ERR_UNAVAILABLE, "playback: no clock inside a program, nor on a core that has none");
    say(playback::start_number(p1) == start_id(fnv_guid(anim_state)) && playback::start_number(12345) == 0,
        "playback: a served sequence knows the start number of the state it enters");

    // Simulate pose1 active on Actor, input cleared
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    fake.actor_buf[8] = 1;  // playbackContext.state = IsActive
    std::memcpy(fake.actor_buf + 16, &queued.id, 4);
    std::memcpy(fake.actor_buf + 24, &queued.time, 8);
    std::memcpy(fake.actor_buf + 32, &queued.call, 1);

    KilnPaSequence swapped{};
    const bool swap_ok = playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 1 &&
                         frame.active.id == p1 &&
                         playback::sequence_change(&target, p2, &queued, &swapped) == KILN_OK &&
                         swapped.id == p2 && fake.last_trigger == KILN_SEQUENCE_TRIGGER_ABORT_OVERRIDE;
    say(swap_ok, "playback: active pose swaps directly to next gait pose in one step");

    // Simulate Aim aborting pose (IsActive=0, stale runtime id still in Actor) while InRangeCombat is set
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    fake.actor_buf[8] = 0;  // IsActive = 0
    const uint64_t in_ranged = uint64_t{1} << 25;
    std::memcpy(fake.actor_buf + 0, &in_ranged, 8);
    KilnPaSequence ignored{};
    const bool aim_ok = playback::sequence_frame(&target, &frame) == KILN_OK &&
                        frame.playing == 1 && frame.active.id == 0 &&
                        playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT &&
                        playback::sequence_change(&target, 0, &queued, &ignored) == KILN_ECS_ERR_CONFLICT;
    say(aim_ok, "playback: InRangeCombat reports playing=1 with empty active ticket and blocks pose re-trigger");

    // Simulate FireEaseOut via RangedWeapon.stateMachine.currentState = 4 (even if StateFlag bits were cleared)
    const uint64_t zero64 = 0;
    std::memcpy(fake.actor_buf + 0, &zero64, 8);
    fake.ranged_buf[0] = 4;  // FireEaseOut
    const bool easeout_ok = playback::sequence_frame(&target, &frame) == KILN_OK &&
                            frame.playing == 1 && frame.active.id == 0 &&
                            playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT;
    say(easeout_ok, "playback: RangedWeapon FireEaseOut reports playing=1 and prevents FireEaseOut deadlock");

    // Simulate returning to Holster (0): pose resumes cleanly
    fake.ranged_buf[0] = 0;  // Holster
    KilnPaSequence resumed{};
    const bool holster_ok = playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 0 &&
                            playback::sequence_change(&target, p1, &idle, &resumed) == KILN_OK && resumed.id == p1;
    say(holster_ok, "playback: returning to Holster clears playing=0 and allows pose resume");

    // Simulate active pose coinciding with RangedWeapon Aim: direct swap must conflict, explicit stop still succeeds
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    fake.actor_buf[8] = 1;  // IsActive = 1
    std::memcpy(fake.actor_buf + 16, &resumed.id, 4);
    std::memcpy(fake.actor_buf + 24, &resumed.time, 8);
    std::memcpy(fake.actor_buf + 32, &resumed.call, 1);
    fake.ranged_buf[0] = 1;  // Aim
    KilnPaSequence stopped{};
    const bool swap_blocked_by_ranged =
        playback::sequence_change(&target, p2, &resumed, &ignored) == KILN_ECS_ERR_CONFLICT &&
        playback::sequence_change(&target, 0, &resumed, &stopped) == KILN_OK &&
        stopped.id == fnv_guid(stop_id);
    say(swap_blocked_by_ranged, "playback: direct swap conflicts while RangedWeapon is non-Holster, while stop still succeeds");

    // Simulate pending direct swap cancelled before engine consumes it while previous pose is still active:
    // clearing pending must succeed without stopping active, and an immediate stop/swap of previous must succeed.
    {
        std::memset(fake.input_buf, 0, sizeof fake.input_buf);
        std::memset(fake.actor_buf, 0, sizeof fake.actor_buf);
        fake.ranged_buf[0] = 0;
        KilnPaSequence s1{}, s2{}, cleared{}, s_stop{};
        bool pending_cancel_ok = playback::sequence_change(&target, p1, &idle, &s1) == KILN_OK && s1.id == p1;
        // s1 becomes active on Actor
        std::memset(fake.input_buf, 0, sizeof fake.input_buf);
        fake.actor_buf[8] = 1;
        std::memcpy(fake.actor_buf + 16, &s1.id, 4);
        std::memcpy(fake.actor_buf + 24, &s1.time, 8);
        std::memcpy(fake.actor_buf + 32, &s1.call, 1);
        // Queue direct swap s1 -> s2 (s2 is now pending in input_buf while s1 remains active in actor_buf)
        pending_cancel_ok = pending_cancel_ok && playback::sequence_change(&target, p2, &s1, &s2) == KILN_OK && s2.id == p2;
        // The live slot can change before the next Pre scan advances joined_step.
        ++fake.live_account;
        const auto lost = playback::sequence_change(&target, 0, &s2, &cleared);
        --fake.live_account;
        say(lost == KILN_ERR_NOT_FOUND && playback::sequence_frame(&target, &frame) == KILN_OK && frame.pending.id == p2,
            "playback: a stale roster cannot cancel a replacement player's pending animation");
        // The same player slot on a later join must not consume the previous connection's cancellation.
        ++fake.joined_step;
        const bool stale = playback::sequence_change(&target, 0, &s2, &cleared) == KILN_ECS_ERR_STALE;
        --fake.joined_step;
        say(stale && playback::sequence_frame(&target, &frame) == KILN_OK && frame.pending.id == p2,
            "playback: late cancellation never clears a rejoined rider's matching pending ticket");
        // Cancel pending s2: clears input_buf, leaves s1 active, then stopping s1 queues stop_id cleanly
        pending_cancel_ok = pending_cancel_ok &&
                            playback::sequence_change(&target, 0, &s2, &cleared) == KILN_OK && cleared.id == 0 &&
                            playback::sequence_frame(&target, &frame) == KILN_OK &&
                            frame.pending.id == 0 && frame.active.id == p1 && frame.playing == 1 &&
                            playback::sequence_change(&target, 0, &s1, &s_stop) == KILN_OK &&
                            s_stop.id == fnv_guid(stop_id);
        say(pending_cancel_ok, "playback: cancelling pending swap clears input and allows immediate stop of previous active pose");
    }

    // An existing component with unknown layout is not evidence that the native animation finished.
    for (bool missing_enum : {false, true}) {
        std::memset(fake.input_buf, 0, sizeof fake.input_buf);
        std::memset(fake.actor_buf, 0, sizeof fake.actor_buf);
        fake.ranged_buf[0] = 4;
        fake.ranged_size = missing_enum ? sizeof fake.ranged_buf : sizeof fake.ranged_buf - 1;
        if (missing_enum) playback::load_layouts(build_db(true, true, false));
        const auto call = fake.next_call;
        say(playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing && !frame.active.id &&
            playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT && fake.next_call == call,
            missing_enum ? "playback: missing Holster mapping blocks pose re-entry" :
                           "playback: mismatched animation component size blocks pose re-entry");
    }
    fake.ranged_size = sizeof fake.ranged_buf;
    fake.ranged_buf[0] = 0;
    playback::load_layouts(build_db(true, true, true, BadLayout::HolsterAlias));
    say(playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing &&
        playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT,
        "playback: Holster sharing the FireEaseOut value blocks pose re-entry");
    playback::load_layouts(db);

    // Simulate actor without RangedWeapon component (creatures / non-ranged actors)
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    std::memset(fake.actor_buf, 0, sizeof fake.actor_buf);
    fake.ranged_buf[0] = 4;  // ignored because has_ranged=false
    fake.has_ranged = false;
    KilnPaSequence no_ranged_queued{};
    const bool no_ranged_ok = playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 0 &&
                              playback::sequence_change(&target, p1, &idle, &no_ranged_queued) == KILN_OK &&
                              no_ranged_queued.id == p1;
    fake.has_ranged = true;
    say(no_ranged_ok, "playback: actors without RangedWeapon component report playing=0 and play cleanly");

    return all;
}

// ---- PlayerAnimStates.Define in OnBoot: define_json's playerState form ----

struct DefineAnswer {
    KilnResult rc;
    std::string status, reason;
    size_t len = 0;
};
DefineAnswer define_text(const std::string& text, size_t capacity = 4096) {
    std::string report(capacity, '\0');
    DefineAnswer a{};
    a.rc = t_define({text.data(), text.size()}, capacity ? report.data() : nullptr, capacity, &a.len);
    if (a.len && a.len <= capacity && a.rc != KILN_ERR_BUFFER_TOO_SMALL) {
        const auto j = ojson::parse(report.substr(0, a.len), nullptr, false);
        if (j.is_object()) {
            a.status = j.value("status", "");
            a.reason = j.value("reason", "");
        }
    }
    return a;
}
DefineAnswer define_json(const ojson& doc, size_t capacity = 4096) { return define_text(doc.dump(), capacity); }
// What Kiln.PlayerAnim's PlayerAnimStates.Define sends from the mod's OnBoot (PlayerAnimStates.BootDefinitionJson).
ojson boot_state(const ojson& definition, const ojson& generation = 7, const std::string& mod = "b", const std::string& name = "lunge") {
    return ojson{{"mod", mod}, {"generation", generation}, {"name", name}, {"playerState", definition}};
}
const ojson kLunge = {{"clip", "x"}, {"like", "SM_Main/Parry_FullBody"}, {"blendIn", 0.25}, {"loop", false}, {"speed", 1.5}};

// Staging: the author's generation is required and must be its OnBoot's (kiln.boot), the file's reader checks the definition
// at once, a name is declared once per start, and the window closes with the resource-ready callback. Nothing here touches a
// graph.
bool boot_state_staging_tests() {
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };
    g_boot_poses.clear();
    g_actor_sequences.clear();
    g_started = false;
    g_assets = &assets;
    g_cfg = Config{};
    g_api = &api;
    boot_api.header.size = sizeof boot_api;
    boot_api.owner_state = &boot_owner_state;
    boot_committed_mods.clear();
    // Only one staged author has an open frame at a time.
    active_author = "b";
    boot_owner_states = {{"b", {7, KILN_BOOT_STATE_STAGED}}, {"c", {7, KILN_BOOT_STATE_STAGED}}};
    const auto staged = [](const char* mod, const std::string& name) { return g_boot_poses.find({mod, name}); };

    // The refusal this work started from: the runtime form PlayerAnimStates.Define sent until now (no generation).
    const ojson runtime = {{"format", 1}, {"mod", "b"}, {"dir", root + "/mods/b"}, {"states", {{"lunge", kLunge}}}};
    say(define_json(runtime).rc == KILN_ERR_UNAVAILABLE && g_boot_poses.empty(),
        "define_json: the old runtime form (no generation) is still refused and stages nothing");
    ojson missing = boot_state(kLunge);
    missing.erase("generation");
    DefineAnswer a = define_json(missing);
    say(a.rc == KILN_ERR_UNAVAILABLE && a.status == "refused" && a.reason.find("OnBoot") != std::string::npos && g_boot_poses.empty(),
        "define_json: a state without its author's generation is refused with the reason");
    say(define_json(boot_state(kLunge, 0)).rc == KILN_ERR_INVALID_ARGUMENT && define_json(boot_state(kLunge, -1)).rc == KILN_ERR_INVALID_ARGUMENT &&
            define_json(boot_state(kLunge, 1.5)).rc == KILN_ERR_INVALID_ARGUMENT && define_json(boot_state(kLunge, "7")).rc == KILN_ERR_INVALID_ARGUMENT &&
            g_boot_poses.empty(),
        "define_json: a state's generation is a nonzero unsigned integer");

    a = define_json(boot_state(kLunge));
    say(a.rc == KILN_OK && a.status == "pending" && a.reason.empty() && g_boot_poses.size() == 1 && staged("b", "lunge") != g_boot_poses.end() &&
            staged("b", "lunge")->second.first == 7 && staged("b", "lunge")->second.second == kLunge,
        "define_json: a state from OnBoot is staged for its author's generation, pending, as the file writes it");
    say(define_json(boot_state(kLunge)).rc == KILN_OK && g_boot_poses.size() == 1, "define_json: the same state again is the same declaration");
    ojson faster = kLunge;
    faster["speed"] = 2.0;
    a = define_json(boot_state(faster));
    say(a.rc == KILN_ERR_INVALID_ARGUMENT && a.status == "refused" && a.reason.find("already declared") != std::string::npos &&
            staged("b", "lunge")->second.second == kLunge,
        "define_json: another definition under a staged name is refused and the first stays");
    a = define_json(boot_state(kLunge, 8));
    say(a.rc == KILN_ERR_INVALID_ARGUMENT && a.reason.find("generation 8 is not mod b's OnBoot") != std::string::npos &&
            staged("b", "lunge")->second.first == 7,
        "define_json: a stale generation cannot replace the staged declaration");
    const ojson pose = {{"mod", "b"}, {"generation", 7}, {"name", "lunge"},
                        {"pose", {{"clip", "p"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}}};
    const std::string pose_text = pose.dump();
    say(t_define({pose_text.data(), pose_text.size()}, nullptr, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT && !staged("b", "lunge")->second.second.contains("kind"),
        "define_json: DefinePose cannot take a staged state's name");
    ojson saddle = pose;
    saddle["name"] = "saddle";
    const std::string saddle_text = saddle.dump();
    const bool pose_ok = t_define({saddle_text.data(), saddle_text.size()}, nullptr, 0, nullptr) == KILN_OK;
    a = define_json(boot_state(kLunge, 7, "b", "saddle"));
    say(pose_ok && a.rc == KILN_ERR_INVALID_ARGUMENT && a.reason.find("already declared") != std::string::npos &&
            staged("b", "saddle")->second.second.value("kind", "") == "pose",
        "define_json: a state cannot take a staged pose's name (DefinePose, no report buffer, still stages)");
    active_author.clear();
    const auto closed = define_json(boot_state(kLunge, 7, "b", "closed"));
    active_author = "c";
    const auto foreign = define_json(boot_state(kLunge, 7, "b", "foreign"));
    say(closed.rc == KILN_ERR_INVALID_ARGUMENT && foreign.rc == KILN_ERR_INVALID_ARGUMENT &&
            define_json(saddle).rc == KILN_ERR_INVALID_ARGUMENT && g_boot_poses.size() == 2,
        "define_json: STAGED after finish_owner does not allow a late definition or a call in another mod's frame");
    a = define_json(boot_state(kLunge, 7, "c", "lunge"));
    say(a.rc == KILN_OK && g_boot_poses.size() == 3, "define_json: another mod's state of the same name is its own");
    active_author = "b";

    const auto check_view = [&] { return define_json(boot_state(kLunge, 7, "b", "view")).rc == KILN_ERR_UNAVAILABLE; };
    have_author_view = false;
    saddle["name"] = "oldpose";
    const ojson old_actor = {{"mod", "b"}, {"name", "oldactor"}, {"generation", 7}, {"duration", 60},
                             {"state", "55555555-5555-5555-5555-555555555555"}};
    const bool legacy = check_view() && define_json(saddle).rc == KILN_OK && define_json(old_actor).rc == KILN_OK;
    have_author_view = true;
    g_boot_poses.erase({"b", "oldpose"});
    g_actor_sequences.erase({"b", "oldactor"});
    const auto good_view = author_view;
    --author_view.header.size;
    const bool short_view = check_view();
    author_view = good_view;
    author_view.header.version = 0;
    const bool wrong_version = check_view();
    author_view = good_view;
    ++author_view.header.version;
    const bool future_version = check_view();
    author_view = good_view;
    author_view.open = nullptr;
    const bool no_open = check_view();
    author_view = good_view;
    say(legacy && short_view && wrong_version && future_version && no_open && !g_boot_poses.contains({"b", "view"}),
        "define_json: states need the exact private view version and a complete table, old cores still take poses and actor sequences");

    // Refused declarations take no name: a stale generation and a wrong definition leave "fresh" free for the valid one.
    const DefineAnswer stale = define_json(boot_state(kLunge, 6, "b", "fresh"));
    ojson broken = kLunge;
    broken["speed"] = 0;
    const DefineAnswer wrong_first = define_json(boot_state(broken, 7, "b", "fresh"));
    a = define_json(boot_state(kLunge, 7, "b", "fresh"));
    say(stale.rc == KILN_ERR_INVALID_ARGUMENT && wrong_first.rc == KILN_ERR_INVALID_ARGUMENT && a.rc == KILN_OK && staged("b", "fresh") != g_boot_poses.end() &&
            staged("b", "fresh")->second.first == 7 && staged("b", "fresh")->second.second == kLunge,
        "define_json: a refused stale generation or wrong definition does not poison the name for the valid one");
    // Only an author in its own OnBoot: kiln.boot's owner state decides, by the mod id the definition names.
    boot_committed_mods["d"] = 7;
    boot_owner_states["e"] = {7, KILN_BOOT_STATE_EXCLUDED_CALLBACK};
    const DefineAnswer committed = define_json(boot_state(kLunge, 7, "d")), excluded = define_json(boot_state(kLunge, 7, "e")),
                       absent = define_json(boot_state(kLunge, 7, "f"));
    boot_api.owner_state = nullptr;
    const DefineAnswer older_core = define_json(boot_state(kLunge, 7, "b", "older"));
    boot_api.owner_state = &boot_owner_state;
    say(committed.rc == KILN_ERR_INVALID_ARGUMENT && committed.reason.find("has finished its OnBoot") != std::string::npos &&
            excluded.rc == KILN_ERR_INVALID_ARGUMENT && excluded.reason.find("out of this start's boot generation") != std::string::npos &&
            absent.rc == KILN_ERR_INVALID_ARGUMENT && absent.reason.find("has no OnBoot") != std::string::npos &&
            older_core.rc == KILN_ERR_UNAVAILABLE && older_core.reason.find("kiln.boot cannot say") != std::string::npos &&
            staged("d", "lunge") == g_boot_poses.end() && staged("e", "lunge") == g_boot_poses.end() && staged("f", "lunge") == g_boot_poses.end() &&
            staged("b", "older") == g_boot_poses.end(),
        "define_json: a committed, excluded or absent author, or a core whose kiln.boot cannot say, stages nothing, with the reason");
    boot_committed_mods.erase("d");
    boot_owner_states.erase("e");

    // A wrong definition is refused at once, in the words of the file's reader, and stages nothing.
    const size_t before = g_boot_poses.size();
    const std::vector<std::pair<ojson, const char*>> wrong = {
        {{{"clip", "c"}, {"like", "a/b/c"}}, "State or Machine/State"},
        {{{"clip", "c"}, {"like", "Parry_FullBody"}, {"blendIn", -0.1}}, "blendIn"},
        {{{"clip", "c"}, {"like", "Parry_FullBody"}, {"speed", 0}}, "speed"},
        {{{"clip", "c"}, {"like", "Parry_FullBody"}, {"loop", "yes"}}, "loop"},
        {{{"clip", ""}, {"like", "Parry_FullBody"}}, "clip"},
        {{{"clip", "c"}}, "like"},
        {{{"clip", "c"}, {"like", "Parry_FullBody"}, {"mood", 1}}, "unknown keys"},
        {{{"clip", "c"}, {"like", "Parry_FullBody"}, {"kind", "pose"}}, "DefinePose"},
        {"not an object", "an object"},
    };
    bool refused = true;
    for (const auto& [definition, word] : wrong) {
        a = define_json(boot_state(definition, 7, "b", "wrong"));
        const bool ok = a.rc == KILN_ERR_INVALID_ARGUMENT && a.status == "refused" && a.reason.find(word) != std::string::npos;
        if (!ok) std::cout << "  wrong definition " << definition.dump() << ": rc " << a.rc << ", " << a.reason << std::endl;
        refused = refused && ok;
    }
    // DefinePlayerPose: a pose with more than one looping clip goes through the file's reader too.
    const auto pose_form = [](const char* name, ojson more) {
        ojson definition = {{"clip", "p"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}};
        definition.update(more);
        return ojson{{"mod", "b"}, {"generation", 7}, {"name", name}, {"pose", definition}};
    };
    const DefineAnswer once = define_json(pose_form("fall", {{"loop", false}})), timed = define_json(pose_form("swing", {{"timed", true}}));
    const bool kept = staged("b", "fall") != g_boot_poses.end() && staged("b", "fall")->second.second.value("loop", true) == false &&
                      staged("b", "swing") != g_boot_poses.end() && staged("b", "swing")->second.second.value("timed", false);
    const DefineAnswer both = define_json(pose_form("both", {{"loop", false}, {"timed", false}}));
    say(once.rc == KILN_OK && timed.rc == KILN_OK && kept && both.rc == KILN_ERR_INVALID_ARGUMENT && both.reason.find("timed") != std::string::npos &&
            staged("b", "both") == g_boot_poses.end(),
        "define_json: a pose that plays once and one on the server's clock are staged, a contradiction is refused with the reader's reason");
    const ojson part{{"from", 1}, {"to", 2}, {"speed", .5}};
    const auto section = pose_form("section", {{"loop", false}, {"part", part}});
    say(define_json(section).rc == KILN_OK && define_json(section).rc == KILN_OK &&
        define_json(pose_form("section", {{"loop", false}, {"part", {{"from", 1}, {"to", 2}, {"speed", 2}}}})).rc == KILN_ERR_INVALID_ARGUMENT &&
        define_json(pose_form("wrong", {{"loop", false}, {"part", {{"from", 1}, {"to", 1}, {"speed", .5}}}})).rc == KILN_ERR_INVALID_ARGUMENT &&
        define_json(pose_form("untimed", {{"part", part}})).rc == KILN_ERR_INVALID_ARGUMENT,
        "define_json: a clip part needs a clock and two different ends, and is part of the declaration");
    g_boot_poses.erase({"b", "section"});
    // DefineTimedSequence: a creature's sequence on the server's clock.
    const auto sequence_form = [](ojson more) {
        ojson definition = {{"mod", "b"}, {"generation", 7}, {"name", "buck"}, {"state", "55555555-5555-5555-5555-555555555555"}, {"duration", 60}};
        definition.update(more);
        return definition;
    };
    const DefineAnswer buck = define_json(sequence_form({{"timed", true}})), again = define_json(sequence_form({{"timed", true}})),
                       plain = define_json(sequence_form(ojson::object())), no_bool = define_json(sequence_form({{"name", "other"}, {"timed", 1}}));
    const auto def = g_actor_sequences.find({"b", "buck"});
    say(buck.rc == KILN_OK && again.rc == KILN_OK && def != g_actor_sequences.end() && def->second.timed && plain.rc == KILN_ERR_INVALID_ARGUMENT &&
            plain.reason.find("another definition") != std::string::npos && no_bool.rc == KILN_ERR_INVALID_ARGUMENT && !g_actor_sequences.contains({"b", "other"}),
        "define_json: a sequence on the server's clock is staged, and is another definition than one without");
    g_actor_sequences.erase({"b", "buck"});
    auto creature_part = part;
    creature_part["clip"] = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    creature_part["loop"] = true;
    say(define_json(sequence_form({{"timed", true}, {"part", creature_part}})).rc == KILN_OK &&
        define_json(sequence_form({{"name", "other"}, {"timed", true}})).rc == KILN_ERR_INVALID_ARGUMENT,
        "define_json: all sequences for one timed creature state agree on its part");
    g_actor_sequences.erase({"b", "buck"});
    creature_part.erase("to");
    const auto open_end = define_json(sequence_form({{"timed", true}, {"part", creature_part}}));
    const auto open_def = g_actor_sequences.find({"b", "buck"});
    say(open_end.rc == KILN_OK && open_def != g_actor_sequences.end() && open_def->second.part.from == 1 && open_def->second.part.to < 0,
        "define_json: a creature's clip part without a last second goes to the end of the clip");
    g_actor_sequences.erase({"b", "buck"});
    g_creature_timed = {9, 3, 9};
    use_numbers();
    const size_t counted = numbers::status().numbers;
    g_creature_timed.clear();
    use_numbers();
    say(counted == 2 && numbers::status().numbers == 0, "the starts of creatures' sequences are among the numbers without a merged graph");
    g_boot_poses.erase({"b", "fall"});
    g_boot_poses.erase({"b", "swing"});

    a = define_json(boot_state(kLunge, 7, "b", std::string(65, 'n')));
    refused = refused && a.rc == KILN_ERR_INVALID_ARGUMENT && a.reason.find("1 to 64") != std::string::npos;
    refused = refused && define_json(boot_state(kLunge, 7, "b", "x/y")).rc == KILN_ERR_INVALID_ARGUMENT &&
              define_json(boot_state(kLunge, 7, "B!", "z")).rc == KILN_ERR_INVALID_ARGUMENT;
    say(refused && g_boot_poses.size() == before, "define_json: a wrong state is refused at once with the reader's reason and stages nothing");
    const DefineAnswer long_blend = define_json(boot_state({{"clip", "c"}, {"like", "Parry_FullBody"}, {"blendIn", 9}}, 7, "b", "slow"));
    say(long_blend.rc == KILN_OK && staged("b", "slow") != g_boot_poses.end(), "define_json: blendIn above 5 s stages (warns at merge)");
    g_boot_poses.erase({"b", "slow"});

    // Use wire bytes. Building an object first would erase the repeated keys before the service saw them.
    for (const std::string& text : std::vector<std::string>{
             R"({"mod":"c","mod":"b","generation":7,"name":"repeat","playerState":{"clip":"x","like":"Parry_FullBody"}})",
             R"({"mod":"b","generation":6,"generation":7,"name":"repeat","playerState":{"clip":"x","like":"Parry_FullBody"}})",
             R"({"mod":"b","generation":7,"name":"repeat","playerState":{"clip":"","cl\u0069p":"x","like":"Parry_FullBody"}})"}) {
        auto answer = define_text(text);
        say(answer.rc == KILN_ERR_INVALID_ARGUMENT && answer.reason.find("given twice") != std::string::npos &&
                g_boot_poses.size() == before, "define_json: duplicate keys cannot change the author, generation or state");
    }
    ojson mixed = boot_state(kLunge, 7, "b", "repeat");
    mixed["pose"] = pose["pose"];
    const auto with_pose = define_json(mixed);
    mixed.erase("pose");
    mixed["duration"] = 60;
    const auto with_actor = define_json(mixed);
    const auto trailing = define_text(boot_state(kLunge, 7, "b", "repeat").dump() + '\0' + "{}");
    say(with_pose.rc == KILN_ERR_INVALID_ARGUMENT && with_actor.rc == KILN_ERR_INVALID_ARGUMENT &&
            trailing.rc == KILN_ERR_INVALID_ARGUMENT && g_boot_poses.size() == before,
        "define_json: a state cannot also declare a pose or sequence, or hide trailing data");
    say(define_json(boot_state(kLunge, 7, "b", "repeat")).rc == KILN_OK && g_boot_poses.size() == before + 1,
        "define_json: a corrected declaration can reuse the rejected name");

    // An unexpected error in a service table must not cross the C ABI or leave a partial answer.
    boot_api.owner_state = [](KilnStr, KilnBootOwnerStateV1*) -> KilnResult { throw std::runtime_error("owner lookup failed"); };
    a = define_json(boot_state(kLunge, 7, "b", "exception"));
    boot_api.owner_state = [](KilnStr, KilnBootOwnerStateV1*) -> KilnResult { throw 1; };
    const auto fault = define_json(boot_state(kLunge, 7, "b", "exception"));
    boot_api.owner_state = &boot_owner_state;
    say(a.rc == KILN_ERR_INTERNAL && !a.len && fault.rc == KILN_ERR_INTERNAL && !fault.len && staged("b", "exception") == g_boot_poses.end(),
        "define_json: an unexpected service exception is an internal error with no output or staging");

    // The report buffer: a short one stages nothing and gives the answer's length; the retry with that length stages once.
    char tiny[4] = {'?', '?', '?', '?'};
    size_t len = 0;
    const std::string quick = boot_state(kLunge, 7, "b", "quick").dump();
    const size_t count = g_boot_poses.size();
    const bool short_first = t_define({quick.data(), quick.size()}, tiny, sizeof tiny, &len) == KILN_ERR_BUFFER_TOO_SMALL && len > sizeof tiny &&
                             tiny[0] == '?' && staged("b", "quick") == g_boot_poses.end() && g_boot_poses.size() == count;
    std::string exact(len, '\0');
    size_t len2 = 0;
    const bool retried = t_define({quick.data(), quick.size()}, exact.data(), exact.size(), &len2) == KILN_OK && len2 == len &&
                         exact == R"({"status":"pending"})" && staged("b", "quick") != g_boot_poses.end() && g_boot_poses.size() == count + 1;
    const bool short_again = t_define({quick.data(), quick.size()}, tiny, sizeof tiny, &len) == KILN_ERR_BUFFER_TOO_SMALL && g_boot_poses.size() == count + 1;
    // A refusal answers the same way: the short call says how long the reason is, the retry gives it.
    const std::string bad = boot_state(broken, 7, "b", "bad").dump();
    const bool short_refusal = t_define({bad.data(), bad.size()}, tiny, sizeof tiny, &len) == KILN_ERR_BUFFER_TOO_SMALL && len > sizeof tiny;
    std::string reason_buf(len, '\0');
    const bool refusal_retry = t_define({bad.data(), bad.size()}, reason_buf.data(), reason_buf.size(), &len2) == KILN_ERR_INVALID_ARGUMENT &&
                               len2 == len && ojson::parse(reason_buf, nullptr, false).value("status", "") == "refused" &&
                               g_boot_poses.size() == count + 1;
    say(short_first && retried && short_again && short_refusal && refusal_retry,
        "define_json: a short report buffer stages nothing and gives the length; the retry with it stages once");
    const auto long_bad = boot_state({{"clip", "x"}, {"like", std::string(5000, 'x') + "/a/b"}}, 7, "b", "bad");
    const auto probe = define_json(long_bad);
    const auto full = define_json(long_bad, probe.len);
    say(probe.rc == KILN_ERR_BUFFER_TOO_SMALL && probe.len > 4096 && full.rc == KILN_ERR_INVALID_ARGUMENT &&
            full.len == probe.len && full.reason.find("State or Machine/State") != std::string::npos && g_boot_poses.size() == count + 1,
        "define_json: a long reader refusal fits exactly on retry without staging");

    // No count limit at staging: 600 states of one mod, then another mod's state, all stage (the merge decides the graph's room).
    boot_owner_states["many"] = {7, KILN_BOOT_STATE_STAGED};
    active_author = "many";
    bool many = true;
    for (int i = 0; i < 600; ++i) many = many && define_json(boot_state(kLunge, 7, "many", "s" + std::to_string(i))).rc == KILN_OK;
    active_author = "c";
    a = define_json(boot_state(kLunge, 7, "c", "after-many"));
    say(many && a.rc == KILN_OK && staged("c", "after-many") != g_boot_poses.end() && g_boot_poses.size() == count + 1 + 601,
        "define_json: a 513th and a 601st OnBoot state stage, and one mod's many states do not crowd out another mod's");
    // The same for define_json's actor sequences (ActorAnimations' OnBoot form): no staging count limit either.
    active_author = "many";
    bool sequences = true;
    for (int i = 0; i < 600; ++i) {
        const std::string seq = ojson{{"mod", "many"}, {"name", "q" + std::to_string(i)}, {"generation", 7}, {"duration", 60},
                                      {"state", "55555555-5555-5555-5555-555555555555"}}.dump();
        sequences = sequences && t_define({seq.data(), seq.size()}, nullptr, 0, nullptr) == KILN_OK;
    }
    const std::string other_seq = ojson{{"mod", "c"}, {"name", "q"}, {"generation", 7}, {"duration", 60}, {"state", "55555555-5555-5555-5555-555555555555"}}.dump();
    active_author = "c";
    say(sequences && t_define({other_seq.data(), other_seq.size()}, nullptr, 0, nullptr) == KILN_OK && g_actor_sequences.size() == 601,
        "define_json: a 513th actor sequence stages, and another mod's after 600 of one mod");
    for (auto it = g_boot_poses.begin(); it != g_boot_poses.end();) it = it->first.first == "many" ? g_boot_poses.erase(it) : std::next(it);
    g_boot_poses.erase({"c", "after-many"});
    g_actor_sequences.clear();
    boot_owner_states.erase("many");
    active_author = "b";

    // Input size: a definition past the old 4096-byte buffer (a long escaped clip reference) stages; nesting deeper than the
    // file's reader goes (kMaxJsonDepth) is refused before anything copies, compares or prints it.
    std::string long_clip;
    for (int i = 0; i < 1200; ++i) long_clip += "\xc3\xa9";  // U+00E9
    ojson long_def = kLunge;
    long_def["clip"] = long_clip;
    const std::string long_text = boot_state(long_def, 7, "b", "long").dump(-1, ' ', true);  // \u00e9 escapes: 6 bytes each
    size_t long_len = 0;
    std::string long_report(64, '\0');
    const bool long_ok = long_text.size() > 4096 &&
                         t_define({long_text.data(), long_text.size()}, long_report.data(), long_report.size(), &long_len) == KILN_OK &&
                         staged("b", "long") != g_boot_poses.end() && staged("b", "long")->second.second.at("clip") == long_clip;
    auto nested = [](int depth) {
        std::string deep = R"({"mod":"b","generation":7,"name":"deep","playerState":{"clip":"x","like":"Parry_FullBody","deep":)";
        for (int i = 0; i < depth; ++i) deep += "[";
        for (int i = 0; i < depth; ++i) deep += "]";
        return deep + "}}";
    };
    const std::string too_deep = nested(100'000), inside = nested(400);
    std::string deep_report(256, '\0');
    size_t deep_len = 0;
    const KilnResult deep_rc = t_define({too_deep.data(), too_deep.size()}, deep_report.data(), deep_report.size(), &deep_len);
    const bool deep_ok = deep_rc == KILN_ERR_INVALID_ARGUMENT && deep_report.substr(0, deep_len).find("deeper than 512") != std::string::npos;
    a = define_json(ojson::parse(inside));
    say(long_ok && deep_ok && a.rc == KILN_ERR_INVALID_ARGUMENT && a.reason.find("unknown keys deep") != std::string::npos &&
            staged("b", "deep") == g_boot_poses.end(),
        "define_json: no 4096-byte input limit; nesting past the reader's 512 levels is refused, within it the reader answers");
    g_boot_poses.erase({"b", "long"});

    // The window: closed once the game's resources came up (the merge ran), and when the merge is switched off.
    author_view.open = [](KilnStr, uint64_t) {
        std::lock_guard lock(g_mu);  // the service lookup must run outside the animation lock
        g_started = true;            // the resources callback won while the lookup was in progress
        return true;
    };
    a = define_json(boot_state(kLunge, 7, "b", "raced"));
    author_view = good_view;
    say(a.rc == KILN_ERR_UNAVAILABLE && staged("b", "raced") == g_boot_poses.end(),
        "define_json: when resources become ready during the author check the declaration is never staged");
    a = define_json(boot_state(kLunge, 7, "b", "late"));
    say(a.rc == KILN_ERR_UNAVAILABLE && a.reason.find("already merged") != std::string::npos && staged("b", "late") == g_boot_poses.end(),
        "define_json: after the resource-ready callback a state is refused: the graph is already merged");
    g_started = false;
    g_cfg.enabled = false;
    a = define_json(boot_state(kLunge, 7, "b", "late"));
    say(a.rc == KILN_ERR_UNAVAILABLE && a.reason.find("off") != std::string::npos && staged("b", "late") == g_boot_poses.end(),
        "define_json: a merge switched off refuses a state with the reason");
    g_cfg = Config{};
    g_assets = nullptr;
    a = define_json(boot_state(kLunge, 7, "b", "late"));
    say(a.rc == KILN_ERR_UNAVAILABLE && a.reason.find("kiln.assets") != std::string::npos && staged("b", "late") == g_boot_poses.end(),
        "define_json: without kiln.assets a state is refused with the reason");
    g_assets = &assets;
    g_boot_poses.clear();
    boot_owner_states.clear();
    return all;
}

// A JointAnimation of the synthetic player's skeleton (test_playergraph.py's HIER and JOINTS), 30 fps, 47 frames, looping.
Bytes joint_animation(const TypeDb& db) {
    const Type* t = db.get(kJointAnim);
    if (!t) return {};
    Bytes b(t->size, 0);
    const std::map<std::string, uint64_t> v = {{"hierarchyHash", 0x1122334455667788ull}, {"fps", 30}, {"frameCount", 47}, {"jointCount", 102}, {"flags", 1}};
    for (const Field* f : db.all_fields(t)) {
        const auto it = v.find(f->name);
        const Type* ft = db.resolve(f->t);
        if (it == v.end() || !ft || f->offset + ft->size > b.size() || ft->size > 8) continue;
        std::memcpy(b.data() + f->offset, &it->second, ft->size);
    }
    return b;
}

// Mods' states with "villagers" in the villagers' graph, on top of the combat merge (test_villager.cpp holds the merged bytes to the
// Python reference; here is what one start does with them).
bool villager_state_tests(const std::string& cases, const std::string& types_json) {
    villager_bin = slurp(cases + "/v1.bin");
    player_bin = slurp(cases + "/p1.bin");
    merged_bin = slurp(cases + "/m1.bin");
    auto db = std::make_unique<TypeDb>();
    std::string why;
    const Bytes types_text = slurp(types_json);
    if (merged_bin.empty() || !TypeDb::from_json(std::string(types_text.begin(), types_text.end()), db.get(), &why)) {
        std::cout << "FAIL villager state fixtures: " << why << std::endl;
        return false;
    }
    g_db = std::move(db);
    clip_bin = joint_animation(*g_db);
    clip_type = g_db->get(kJointAnim)->hash;
    unserved.clear();
    caps.header.size = sizeof caps;
    caps.find = caps_find;
    caps.report = caps_report;
    g_caps = &caps;
    assets.header.size = sizeof assets;
    assets.resource_read = res_read;
    assets.resource_put = res_put;
    g_assets = &assets;
    g_api = &api;
    g_cfg = Config{};
    g_folders.clear();
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };
    auto start = [&](const char* states, bool bodies) {
        g_mods.clear();
        g_mods.push_back(load_bytes(states, "m", std::string("both"), std::string("mod"), "player-states.json"));
        g_states.clear();
        body_row = bodies;
        put_rc = KILN_OK;
        villager_start();
    };
    auto status = [](const char* name) {
        const auto it = g_vstates.find({"m", name});
        return it == g_vstates.end() ? std::pair<uint32_t, std::string>{99, ""} : it->second;
    };
    const uint32_t swing = fnv_guid_text(derive("m", "state", "swing"));
    const char* two = R"({"format":1,"states":{"swing":{"clip":"a","like":"Attack_st1_01","villagers":true},)"
                      R"("run":{"clip":"a","like":"Run","villagers":true},"mine":{"clip":"a","like":"Attack_st1_01"}}})";
    start(two, true);
    say(g_vstate == KILN_PA_MERGED && puts == 1 && !put_bytes.empty() && put_bytes != merged_bin && t_villager_enters(swing) == 1 &&
            t_villager_enters(fnv_guid_text(derive("m", "state", "mine"))) == 0 && std::string_view(t_villager_hash().ptr, 16) == graph_hash(put_bytes) &&
            g_vreport["graphHash"] == graph_hash(put_bytes) && g_vreport["bytes"]["after"] == put_bytes.size(),
        "villager states: a mod's state is in the put graph over the combat merge, the hash is that graph's");
    say(status("swing").first == KILN_PA_LIVE && status("run").first == KILN_PA_REFUSED &&
            status("run").second.find("cannot be a neighbour in the villagers' graph") != std::string::npos && status("mine").first == 99 &&
            g_vreport["modStates"].size() == 2,
        "villager states: live, refused with the reason, and a state without the key is not asked");
    g_states = g_mods[0].states;
    keep_states();
    const auto kept = [](const char* name) {
        for (const KilnPaState& k : g_kept)
            if (std::string_view(k.name.ptr, k.name.len) == name) return k;
        return KilnPaState{};
    };
    say(kept("swing").villagers == 1 && kept("swing").villager_status == KILN_PA_LIVE && kept("run").villager_status == KILN_PA_REFUSED &&
            kept("run").villager_reason.len != 0 && kept("mine").villagers == 0 && kept("mine").villager_reason.len == 0,
        "villager states: the lookup gives each state's status in the villagers' graph");
    // The record grew from 112 through 120, 144 and 160 bytes. Never write beyond a caller's size.
    bool sizes = sizeof(KilnPaState) == 160;
    for (const uint32_t size : {112u, 120u, 144u, 160u, 168u}) {
        alignas(8) uint8_t room[176];
        std::memset(room, 0xEE, sizeof room);
        auto* out = reinterpret_cast<KilnPaState*>(room);
        out->size = size;
        KilnPaState all_of = kept("swing");
        all_of.size = size;
        const size_t given = std::min<size_t>(size, sizeof(KilnPaState));
        sizes = sizes && t_mod_state({"m", 1}, {"swing", 5}, out) == KILN_OK && std::memcmp(room, &all_of, given) == 0 &&
                std::all_of(room + given, room + sizeof room, [](uint8_t b) { return b == 0xEE; });
    }
    say(sizes, "villager states: an older or a newer caller's record is filled to its own size and not beyond");
    say(seen_villager().source == KILN_PA_SOURCE_KILN && enters_villager(swing) == 1, "villager states: graph_info and graph_enters see them");
    // no combat bodies: the merge runs for the states alone
    start(two, false);
    say(g_vstate == KILN_PA_MERGED && puts == 1 && t_villager_enters(swing) == 1 && status("swing").first == KILN_PA_LIVE,
        "villager states: without a combat body the graph is merged for them alone");
    logged.clear();
    start(R"({"format":1,"states":{"run":{"clip":"a","like":"Run","villagers":true}}})", false);
    say(g_vstate == KILN_PA_UNTOUCHED && puts == 0 && status("run").first == KILN_PA_REFUSED && t_villager_enters(swing) == 0 &&
            std::string_view(t_villager_hash().ptr) == kZeroHash && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE,
        "villager states: with every one refused and no combat body the game's graph stays");
    say(logged.find("none of the mods' villager states could be merged") != std::string::npos, "villager states: and kiln.log says why");
    start(R"({"format":1,"states":{"run":{"clip":"a","like":"Run","villagers":true}}})", true);
    say(g_vstate == KILN_PA_MERGED && puts == 1 && put_bytes == merged_bin, "villager states: with every one refused the combat merge is put unchanged");
    // the put refused, and the merge off by config: unavailable with the reason
    g_mods.clear();
    g_mods.push_back(load_bytes(two, "m", std::string("both"), std::string("mod"), "player-states.json"));
    put_rc = KILN_ERR_UNAVAILABLE;
    villager_start();
    say(g_vstate == KILN_PA_OFF && status("swing").first == KILN_PA_UNAVAILABLE && status("swing").second == g_voff_reason && t_villager_enters(swing) == 0,
        "villager states: a refused put leaves them unavailable with the reason");
    put_rc = KILN_OK;
    g_cfg.villager = false;
    villager_start();
    say(status("swing").first == KILN_PA_UNAVAILABLE && status("swing").second.find("\"villager\": false") != std::string::npos,
        "villager states: the config switch leaves them unavailable");
    g_cfg = Config{};
    // a pose on the server's clock, on a side that cannot count it: that side serves other bytes, but what a join compares is the
    // merge both sides made
    const char* clocked = R"({"format":1,"states":{"bow":{"kind":"pose","clip":"a","like":"Parry_FullBody","loop":false,"villagers":true}}})";
    {
        const auto doc = ojson::parse(std::ifstream(cases + "/villager-cases.json"), nullptr, false);
        const Bytes games = villager_bin;
        Bytes combat;
        for (const auto& c : doc["cases"])
            if (c["name"] == "a number node of its own") {
                villager_bin = slurp(cases + "/" + c["villager"].get<std::string>());
                combat = slurp(cases + "/" + c["merged"].get<std::string>());
            }
        start(clocked, true);
        const ClipFactsFn facts = [&](const std::string& guid) { return ServedFacts()(guid); };
        GraphSource src;
        src.bytes = &combat;
        const MergeResult both = merge(src, *g_db, g_mods, facts, nullptr, MergeGraph::Villagers);
        const std::string hash = both.graph ? graph_hash(*both.graph) : std::string();
        say(!numbers::can_count(&why) && status("bow").first == KILN_PA_LIVE && both.graph && put_bytes == without_clock(*both.graph, *g_db, both.states) &&
                put_bytes != *both.graph && std::string_view(t_villager_hash().ptr, 16) == hash && g_vreport["graphHash"] == hash,
            "villager states: without a clock other bytes are served, the hash is the merge's own");
        const Seen here = seen_villager();
        say(here.source == KILN_PA_SOURCE_KILN && here.hash == hash, "villager states: and graph_info knows Kiln's merge by them");
        villager_bin = games;
    }
    // the mods' part fails: Kiln's own moves are put all the same, and the states say why they are not there
    {
        const fs::path dir = fs::path(root) / "thrower";
        fs::create_directories(dir / "assets");
        std::ofstream(dir / "assets" / "assets.json") << "{}";
        g_folders = {dir.string()};
        boot_throws = true;
        start(two, true);
        boot_throws = false;
        g_folders.clear();
        say(g_vstate == KILN_PA_MERGED && puts == 1 && put_bytes == merged_bin && status("swing").first == KILN_PA_UNAVAILABLE &&
                status("swing").second.find("the disk is gone") != std::string::npos && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE,
            "villager states: a failure in the mods' part leaves the combat merge, and the states unavailable with the reason");
    }
    // the numbers a villagers' pose reads are put into actors' places, also when the player's graph is not merged
    g_state.store(KILN_PA_UNTOUCHED);
    start(R"({"format":1,"states":{"sway":{"kind":"pose","like":"Parry_FullBody","villagers":true,"blend":{"input":"side","clips":{"1":"a","-1":"b"}}}}})", true);
    g_states = g_mods[0].states;
    use_numbers();
    say(status("sway").first == KILN_PA_LIVE && numbers::status().numbers == 1 + g_creature_timed.size(), "villager states: a blending pose's number is one of the served ones");
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_vstates.clear();
    g_vstate.store(KILN_PA_WAITING);
    use_numbers();
    body_row = false;
    clip_bin.clear();
    clip_type = 0;
    g_caps = nullptr;
    g_assets = nullptr;
    g_db.reset();
    return all;
}

void(KILN_CALL* deferred_ready)(void*) = nullptr;
KilnResult defer_ready(void(KILN_CALL* fn)(void*), void*) {
    deferred_ready = fn;
    return KILN_OK;
}

// One start of the player merge on the host: on_ready reads the mod folders, then `on_boot` stands for the boot authors' OnBoot
// (define_json while the window is open and kiln.boot has them staged) and kiln.boot's commit, then the game's resource service comes up: the boot merge
// reads the synthetic player graph through kiln.assets, merges and puts it.
void player_start(const std::function<void()>& on_boot) {
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear(); g_changes.clear(); g_watched.clear();
    g_boot_poses.clear(); g_actor_sequences.clear(); boot_committed_mods.clear();
    // The callback selects the open author and models commit before the deferred resources callback.
    boot_owner_states = {{"b", {7, KILN_BOOT_STATE_STAGED}}, {"c", {7, KILN_BOOT_STATE_STAGED}}, {"ghost", {7, KILN_BOOT_STATE_STAGED}},
                         {"many", {7, KILN_BOOT_STATE_STAGED}}};
    g_started = false;
    g_state.store(KILN_PA_OFF);
    g_vstate.store(KILN_PA_WAITING);
    g_report = ojson::object();
    g_off_reason.clear();
    g_hash = kZeroHash;
    g_game_raw.clear();
    g_game.reset();
    g_game_why.clear();
    g_cfg = Config{};
    g_caps = nullptr;
    refs.clear();
    player_put.clear();
    player_puts = 0;
    deferred_ready = nullptr;
    assets.when_resources_ready = defer_ready;
    on_ready(nullptr);
    active_author = "b";
    on_boot();
    active_author.clear();
    if (deferred_ready) deferred_ready(nullptr);
}

void write_mod(const std::string& id, const char* states_json) {
    const std::string dir = root + "/mods/" + id;
    fs::create_directories(dir + "/assets");
    std::ofstream(dir + "/kiln.mod.json") << R"({"id":")" << id << R"(","side":"both","clients":"mod"})";
    if (states_json) std::ofstream(dir + "/assets/player-states.json") << states_json;
    else fs::remove(dir + "/assets/player-states.json");
}

// The graph fixture: a state from OnBoot reaches the actual merge of the synthetic player graph (tools/animcook's
// test_playergraph.Synth, written by gen_cases.py) on the bundled layouts, and the graph it puts is the one the same state in
// player-states.json gives. This is the merged graph's bytes; no game reads it and no animation plays here.
bool boot_state_graph_tests(const std::string& cases, const std::string& types_json) {
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };
    auto db = std::make_unique<TypeDb>();
    std::string why;
    const Bytes types_text = slurp(types_json);
    player_bin = slurp(cases + "/synth4.bin");
    if (player_bin.empty() || !TypeDb::from_json(std::string(types_text.begin(), types_text.end()), db.get(), &why) || !db->get(kJointAnim)) {
        std::cout << "FAIL boot state graph fixtures: " << why << std::endl;
        return false;
    }
    g_db = std::move(db);
    clip_bin = joint_animation(*g_db);
    clip_type = g_db->get(kJointAnim)->hash;
    unserved.clear();
    player_put_rc = KILN_OK;
    assets.header.size = sizeof assets;
    assets.resource_read = res_read;
    assets.resource_put = res_put;
    assets.ref_declare = ref_declare;
    api.service = service;
    g_api = &api;
    boot_api.header.size = sizeof boot_api;
    boot_api.owner_state = &boot_owner_state;
    fs::remove_all(root + "/mods");
    const std::string lunge_file = ojson{{"format", 1}, {"states", {{"lunge", kLunge}}}}.dump();
    auto lookup = [](const char* mod, const char* name) {
        KilnPaState s{};
        s.size = sizeof s;
        if (t_mod_state(KilnStr{mod, std::strlen(mod)}, KilnStr{name, std::strlen(name)}, &s) != KILN_OK) s.status = 99;
        return s;
    };
    auto reason = [](const KilnPaState& s) { return std::string(s.reason.ptr ? std::string_view(s.reason.ptr, s.reason.len) : std::string_view()); };
    const uint32_t lunge_id = fnv_guid_text(derive("b", "state", "lunge"));

    // A: the state in player-states.json (the path the Python reference checks byte for byte).
    write_mod("b", lunge_file.c_str());
    wants.clear();
    player_start([] { boot_owner_states.erase("b"); });  // a file-only mod, no boot author
    say(wants == std::vector<std::string>{"b|1 player state|" + player_graph_guid().text()},
        "graph fixture: a mod's live state asks for room for bodies on the player graph");
    say(!bodies_called_locked, "graph fixture: kiln.bodies can read player state while handling want");
    wants.clear();
    bodies_looked_up = 0;
    const Bytes from_file = player_put;
    const std::string file_hash = g_hash;
    say(g_state == KILN_PA_MERGED && player_puts == 1 && !from_file.empty() && lookup("b", "lunge").status == KILN_PA_LIVE,
        "graph fixture: the file's state is merged into the synthetic player graph");
    player_start([] { boot_owner_states["b"].second = KILN_BOOT_STATE_EXCLUDED_CALLBACK; });
    say(g_state == KILN_PA_UNTOUCHED && player_puts == 0 && lookup("b", "lunge").status == 99 && !g_watched.contains("b"),
        "graph fixture: even a failure before the first declaration excludes that author's file");
    say(wants.empty() && bodies_looked_up == 0, "graph fixture: no state in the graph: kiln.bodies is not even looked up");
    static KilnProfileApi profile{};
    static uint32_t mode;
    profile.header = {sizeof profile, KILN_PROFILE_VERSION};
    profile.mode = [] { return mode; };
    profile.dropins = [] { return mode == KILN_PROFILE_ACTIVE ? 1u : 0u; };
    profile.count = [](uint32_t) { return mode == KILN_PROFILE_ACTIVE ? 2u : 0u; };
    profile.get = [](uint32_t, uint32_t i, KilnProfileMod* mod) -> KilnResult {
        static const auto dir = root + "/mods/b";
        mod->id = i == 0 ? KilnStr{"b", 1} : KilnStr{"stale", 5};
        mod->enabled = i != 0;  // the stale profile entry names a folder whose real ID is disabled
        mod->path = {dir.data(), dir.size()};
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t v) -> const void* {
        if (std::string_view(name.ptr, name.len) == KILN_PROFILE_SERVICE) return &profile;
        return service(name, v);
    };
    write_mod("other", lunge_file.c_str());
    for (const auto m : {KILN_PROFILE_NO_MODS, KILN_PROFILE_INVALID, KILN_PROFILE_ACTIVE}) {
        mode = m;
        player_start([] { boot_owner_states.clear(); });
        say(lookup("b", "lunge").status == 99 && (m == KILN_PROFILE_ACTIVE
                ? lookup("other", "lunge").status == KILN_PA_LIVE : player_puts == 0 && g_kept.empty()),
            "graph fixture: drop-ins obey no-mods, invalid profiles and disabled profile IDs");
    }
    api.service = service;
    fs::remove_all(root + "/mods/other");

    // B: the same state from b's OnBoot, b having no player-states.json: the same graph, byte for byte.
    write_mod("b", nullptr);
    DefineAnswer staged{};
    player_start([&] {
        staged = define_json(boot_state(kLunge, 7));
        boot_committed_mods["b"] = 7;
    });
    KilnPaState s = lookup("b", "lunge");
    say(staged.rc == KILN_OK && staged.status == "pending" && g_state == KILN_PA_MERGED && player_puts == 1 && player_put == from_file && g_hash == file_hash,
        "graph fixture: a state from OnBoot puts the very graph its player-states.json twin puts");
    say(s.status == KILN_PA_LIVE && s.kind == KILN_PA_KIND_STATE && s.id == lunge_id && std::string_view(s.machine.ptr, s.machine.len) == "SM_Main" &&
            std::string_view(s.like.ptr, s.like.len) == "SM_Main/Parry_FullBody" && s.reason.len == 0,
        "graph fixture: the lookup has the OnBoot state live in SM_Main with its id");
    bool entered = false;
    try {
        const GameStates merged(*g_db, player_put);
        const auto found = merged.find("b.lunge");
        entered = found.size() == 1 && found[0]->machine == "SM_Main" && found[0]->kind == "state" &&
                  std::find(found[0]->ids.begin(), found[0]->ids.end(), lunge_id) != found[0]->ids.end();
    } catch (const std::exception& e) {
        std::cout << "  merged graph does not decode: " << e.what() << std::endl;
    }
    say(entered, "graph fixture: the put graph enters b.lunge on the state's id (FNV of GuidOf(b, lunge))");
    bool code_ref = false;
    for (const std::string& r : refs) {
        const auto j = ojson::parse(r, nullptr, false);
        code_ref = code_ref || (j.is_object() && j.value("id", "") == "b:animation/lunge" && j.value("source", "") == "code" && j.value("state", "") == "registered");
    }
    const auto status = ojson::parse(std::ifstream(root + "/state/playeranim/status.json"), nullptr, false);
    bool in_status = false;
    if (status.is_object() && status.contains("states"))
        for (const auto& e : status["states"]) in_status = in_status || (e.value("name", "") == "lunge" && e.value("status", "") == "live");
    say(code_ref && in_status && g_watched.contains("b"),
        "graph fixture: the OnBoot state is a code asset reference, live in status.json, and its author's unload is watched");
    DefineAnswer late = define_json(boot_state(kLunge, 7, "b", "late"));
    say(late.rc == KILN_ERR_UNAVAILABLE && late.reason.find("already merged") != std::string::npos && lookup("b", "late").status == 99,
        "graph fixture: a definition after the merge (a reload's OnLoad) is refused and the graph keeps what it had");

    std::ofstream(root + "/mods/b/kiln.mod.json") << R"({"id":"b", /* accepted by the boot reader */ "side":"both","clients":"mod","boot":true,})";
    player_start([&] {
        staged = define_json(boot_state(kLunge));
        boot_committed_mods["b"] = 7;
    });
    say(staged.status == "pending" && player_put == from_file && lookup("b", "lunge").status == KILN_PA_LIVE,
        "graph fixture: a boot manifest with inline comments and a trailing comma keeps the same author");
    write_mod("b", nullptr);

    // The definition's properties reach the graph: another speed is another graph.
    ojson slower = kLunge;
    slower["speed"] = 0.5;
    player_start([&] {
        define_json(boot_state(slower, 7));
        boot_committed_mods["b"] = 7;
    });
    say(g_state == KILN_PA_MERGED && !player_put.empty() && player_put != from_file && g_hash != file_hash,
        "graph fixture: the OnBoot definition's speed is in the graph it puts");

    // A pose declared from C# and its player-states.json twin. The text is what Kiln.PlayerAnim writes for
    // new PlayerAnimPose("walk") { Clip = "x", Sync = true } (PoseInputTests pins it). The service publishes a live pose's own
    // animation sequence too and leaves the pose out where it can't, as on this host: the merge is asked directly, with the
    // definitions the service read.
    const auto merged_now = [] {
        ClipFactsProvider::Game game;
        game.read = [](const Guid& g, uint32_t type, Bytes* out) { return read_resource(g, type, out); };
        game.has = [](const Guid& g, uint32_t type) { return has_resource(g, type); };
        ClipFactsProvider provider(*g_db, {}, [](const std::string&, Bytes*) { return false; }, game);
        GraphSource src;
        src.bytes = &player_bin;
        const MergeResult res = merge(src, *g_db, g_mods, [&](const std::string& guid) { return provider(guid); });
        return res.graph ? *res.graph : Bytes{};
    };
    const std::string from_csharp =
        R"({"mod":"b","generation":7,"name":"walk","pose":{"clip":"x","like":"SM_Main/Parry_FullBody","kind":"pose","blendIn":0,"sync":true}})";
    write_mod("b", R"({"format":1,"states":{"walk":{"clip":"x","like":"SM_Main/Parry_FullBody","kind":"pose","sync":true}}})");
    player_start([] { boot_owner_states.erase("b"); });
    const Bytes pose_file = merged_now();
    write_mod("b", nullptr);
    player_start([&] {
        staged = define_text(from_csharp);
        boot_committed_mods["b"] = 7;
    });
    const Bytes pose_code = merged_now();
    say(staged.status == "pending" && !pose_file.empty() && pose_code == pose_file,
        "graph fixture: a synced pose from C# merges to the very graph its player-states.json twin does");
    // The lookup says "sync"; a caller built before that field gets the record as it was, and nothing behind it is written.
    KilnPaState before{};
    before.size = offsetof(KilnPaState, sync);
    before.sync = 0xC0FFEEu;
    const KilnPaState now = lookup("b", "walk");
    say(now.sync == 1 && t_mod_state(KilnStr{"b", 1}, KilnStr{"walk", 4}, &before) == KILN_OK && before.status == now.status && before.id == now.id &&
            before.sync == 0xC0FFEEu && before.size == offsetof(KilnPaState, sync),
        "graph fixture: the lookup says a state is synced, to a caller that has the field");
    player_start([&] {
        define_text(std::string(from_csharp).replace(from_csharp.find(",\"sync\":true"), 12, ""));
        boot_committed_mods["b"] = 7;
    });
    const Bytes plain = merged_now();
    say(!plain.empty() && plain != pose_file && lookup("b", "walk").sync == 0, "graph fixture: without \"sync\" the same pose is another graph");

    const Bytes plain_graph = player_bin;
    player_bin = slurp(cases + "/synth4number.bin");
    player_start([&] {
        staged = define_text(R"({"mod":"b","generation":7,"name":"middle","pose":{"clip":"x","like":"SM_Main/Parry_FullBody","kind":"pose","loop":false,"part":{"from":1,"to":8,"speed":0.5}}})");
        boot_committed_mods["b"] = 7;
    });
    const auto middle = lookup("b", "middle");
    const auto middle_graph = merged_now();
    say(staged.rc == KILN_OK && !middle_graph.empty() && middle.clip_from == 1 && middle.clip_to == 47.f / 30 &&
        middle.clip_speed == .5f && middle.playback_flags == 3 && !g_mods.empty() && !g_mods.front().states.empty() &&
        !g_mods.front().states.front().warnings.empty(),
        "graph fixture: a part reads back its speed and the real end of the clip, and warns when To goes past it");
    player_start([&] {
        define_text(R"({"mod":"b","generation":7,"name":"middle","pose":{"clip":"x","like":"SM_Main/Parry_FullBody","kind":"pose","loop":false}})");
        boot_committed_mods["b"] = 7;
    });
    say(!middle_graph.empty() && middle_graph == merged_now(), "graph fixture: the same timed graph and clip bytes serve a part");
    player_bin = plain_graph;

    // Not committed: an author whose generation is another (stale) or absent (its OnBoot failed): nothing is merged.
    for (const int committed : {8, 0}) {
        player_start([&] {
            define_json(boot_state(kLunge, 7));
            if (committed) boot_committed_mods["b"] = static_cast<uint64_t>(committed);
            else boot_owner_states["b"].second = KILN_BOOT_STATE_EXCLUDED_CALLBACK;
        });
        say(g_state == KILN_PA_UNTOUCHED && player_puts == 0 && lookup("b", "lunge").status == 99,
            committed ? "graph fixture: a state of a stale generation is never merged" : "graph fixture: a state of an author that did not commit is never merged");
    }
    // An author with no mod folder of this start (a mod id no manifest names) is never merged.
    player_start([&] {
        active_author = "ghost";
        define_json(boot_state(kLunge, 7, "ghost"));
        boot_committed_mods["ghost"] = 7;
    });
    say(g_state == KILN_PA_UNTOUCHED && player_puts == 0 && lookup("ghost", "lunge").status == 99,
        "graph fixture: a committed author without a mod folder of this start is never merged");

    for (const auto* manifest : {R"({"id":"b","side":"server","clients":"mod"})", R"({"id":"b","side":"both","clients":"none"})"}) {
        std::ofstream(root + "/mods/b/kiln.mod.json") << manifest;
        player_start([&] {
            staged = define_json(boot_state(kLunge));
            boot_committed_mods["b"] = 7;
        });
        const auto denied = lookup("b", "lunge");
        say(staged.status == "pending" && denied.status == KILN_PA_REFUSED && reason(denied).find("on every player's game") != std::string::npos &&
                g_state == KILN_PA_UNTOUCHED && player_puts == 0,
            "graph fixture: OnBoot does not bypass the manifest's side and clients checks");
    }

    // The file wins a name both define: the graph is the file's.
    write_mod("b", lunge_file.c_str());
    logged.clear();
    player_start([&] {
        ojson other = kLunge;
        other["clip"] = "other";
        define_json(boot_state(other, 7));
        boot_committed_mods["b"] = 7;
    });
    say(player_put == from_file && lookup("b", "lunge").status == KILN_PA_LIVE && logged.find("b/lunge: OnBoot state shadowed by player-states.json") != std::string::npos,
        "graph fixture: player-states.json wins a name OnBoot also defines, and kiln.log says so");
    write_mod("b", nullptr);

    // A dropped author's definitions and files both stay out. Its one-sided resource cannot override
    // the surviving author's clip facts. The callback and collector results arrive after on_ready read the files.
    write_mod("c", lunge_file.c_str());
    const std::string c_manifest = root + "/mods/c/assets/assets.json";
    std::ofstream(c_manifest) << ojson{{"entries", {{{"kind", "resource"}, {"type", kJointAnim}, {"guid", derive("b", "clip", "x")},
                                                   {"side", "client"}, {"file", "client.bin"}}}}};
    for (const auto failed : {KILN_BOOT_STATE_EXCLUDED_CALLBACK, KILN_BOOT_STATE_EXCLUDED_DEPENDENCY, KILN_BOOT_STATE_REJECTED_PREPARE,
                              KILN_BOOT_STATE_GENERATION_ABORTED, KILN_BOOT_STATE_ACTIVATION_FAULT}) {
        player_start([&] {
            define_json(boot_state(kLunge, 7));
            active_author = "c";
            define_json(boot_state(kLunge, 7, "c"));
            boot_committed_mods["b"] = 7;
            boot_owner_states["c"].second = failed;
        });
        say(player_put == from_file && g_hash == file_hash && lookup("c", "lunge").status == 99 && !g_watched.contains("c") &&
                lookup("b", "lunge").status == KILN_PA_LIVE && refs.size() == 1,
            "graph fixture: excluded author's file, declaration and clip manifest all stay out");
    }
    fs::remove(c_manifest);
    std::ofstream(root + "/mods/c/.disabled") << "";
    player_start([&] {
        define_json(boot_state(kLunge, 7));
        boot_committed_mods["b"] = 7;
        boot_committed_mods["c"] = 7;
    });
    say(player_put == from_file && lookup("c", "lunge").status == 99, "graph fixture: a disabled drop-in never enters the merge");
    fs::remove(root + "/mods/c/.disabled");

    // One wrong state is refused with the merge's reason; the author's other state and another mod's same name stay live.
    write_mod("c", nullptr);
    player_start([&] {
        define_json(boot_state(kLunge, 7));
        define_json(boot_state({{"clip", "x"}, {"like", "NoSuchState"}}, 7, "b", "nowhere"));
        active_author = "c";
        define_json(boot_state(kLunge, 7, "c"));
        boot_committed_mods["b"] = 7;
        boot_committed_mods["c"] = 7;
    });
    const KilnPaState nowhere = lookup("b", "nowhere"), b_lunge = lookup("b", "lunge"), c_lunge = lookup("c", "lunge");
    say(g_state == KILN_PA_MERGED && b_lunge.status == KILN_PA_LIVE && c_lunge.status == KILN_PA_LIVE && b_lunge.id != c_lunge.id &&
            nowhere.status == KILN_PA_REFUSED && reason(nowhere).find("NoSuchState") != std::string::npos,
        "graph fixture: a wrong OnBoot state is refused with its reason; the others and another mod's same name are live");
    // A clip the game does not serve is refused at the merge, not at staging.
    Guid missing_clip;
    Guid::parse("99999999-9999-4999-8999-999999999999", &missing_clip);
    unserved.insert(missing_clip.text());
    player_start([&] {
        define_json(boot_state(kLunge, 7));
        define_json(boot_state({{"clip", missing_clip.text()}, {"like", "Parry_FullBody"}}, 7, "b", "unserved"));
        boot_committed_mods["b"] = 7;
    });
    const KilnPaState no_clip = lookup("b", "unserved");
    say(no_clip.status == KILN_PA_REFUSED && reason(no_clip).find("is not served") != std::string::npos && lookup("b", "lunge").status == KILN_PA_LIVE,
        "graph fixture: an OnBoot state whose clip is not served is refused with the reason");
    // A readable file can still fail admission by kiln.assets (a refused patch blob, for example).
    const std::string assets_dir = root + "/mods/b/assets/";
    std::ofstream(assets_dir + "assets.json") << ojson{{"entries", {{{"kind", "resource"}, {"guid", missing_clip.text()},
                                                                     {"type", kJointAnim}, {"file", "clip.bin"}}}}};
    auto with_manifest = [&] {
        define_json(boot_state(kLunge, 7));
        staged = define_json(boot_state({{"clip", missing_clip.text()}, {"like", "Parry_FullBody"}}, 7, "b", "listed"));
        boot_committed_mods["b"] = 7;
    };
    auto write_clip = [&](const Bytes& bytes) {
        std::ofstream(assets_dir + "clip.bin", std::ios::binary).write(reinterpret_cast<const char*>(bytes.data()), bytes.size());
    };
    write_clip(clip_bin);
    player_start(with_manifest);
    say(staged.status == "pending" && player_put == from_file && lookup("b", "listed").status == KILN_PA_REFUSED,
        "graph fixture: a manifest and a readable clip without a served resource cannot become live");
    unserved.clear();
    player_start(with_manifest);
    say(lookup("b", "listed").status == KILN_PA_LIVE && player_put != from_file,
        "graph fixture: a listed clip that is served can enter the graph on the next start");
    Bytes changed = clip_bin;
    for (const auto* field : g_db->all_fields(g_db->get(kJointAnim)))
        if (field->name == "frameCount") ++changed.at(field->offset);
    write_clip(changed);
    player_start(with_manifest);
    say(lookup("b", "listed").status == KILN_PA_REFUSED && player_put == from_file,
        "graph fixture: the manifest's clip facts must agree with the served header");
    // kiln.assets reads assets.json with comments anywhere and a UTF-8 BOM. A comment must not hide the entries from these
    // checks: a one-sided clip would then be live on the side that serves it only, and the two graphs would differ.
    const auto entry = ojson{{"kind", "resource"}, {"guid", missing_clip.text()}, {"type", kJointAnim}, {"file", "clip.bin"}};
    auto one_side = entry;
    one_side["side"] = "client";
    for (const auto& [open, close] : {std::pair{"{\"entries\":[", "]}"}, {"{/* clip */\"entries\":[", "]}"}, {"{\"entries\":[ // local\n", "]}"},
                                      {"\xEF\xBB\xBF{\"entries\":[", "]}"}}) {
        write_clip(changed);
        std::ofstream(assets_dir + "assets.json") << open << entry.dump() << close;
        player_start(with_manifest);
        say(lookup("b", "listed").status == KILN_PA_REFUSED && player_put == from_file,
            "graph fixture: a comment or BOM in assets.json does not hide conflicting clip facts");
        write_clip(clip_bin);
        std::ofstream(assets_dir + "assets.json") << open << one_side.dump() << close;
        player_start(with_manifest);
        say(lookup("b", "listed").status == KILN_PA_REFUSED && player_put == from_file,
            "graph fixture: a comment or BOM in assets.json does not hide a one-sided clip");
        std::ofstream(assets_dir + "assets.json") << open << entry.dump() << close;
        player_start(with_manifest);
        say(lookup("b", "listed").status == KILN_PA_LIVE, "graph fixture: a served clip stays usable beside a comment or BOM");
    }
    for (const auto* companion : {kRootMotion, kSequences}) {
        std::ofstream(assets_dir + "assets.json") << ojson{{"entries", {{{"kind", "resource"}, {"guid", missing_clip.text()},
                                                                         {"type", companion}, {"file", "extra.bin"}}}}};
        player_start(with_manifest);
        say(lookup("b", "listed").status == KILN_PA_REFUSED && player_put == from_file,
            "graph fixture: a manifest cannot add an unserved companion to a live clip");
    }
    fs::remove(assets_dir + "clip.bin");
    fs::remove(assets_dir + "assets.json");
    fs::remove_all(root + "/mods/c");

    // A refused stale generation and a refused wrong definition of b's "lunge" leave the name to b's valid definition.
    player_start([&] {
        define_json(boot_state(kLunge, 6));
        ojson broken = kLunge;
        broken["speed"] = 0;
        define_json(boot_state(broken, 7));
        define_json(boot_state(kLunge, 7));
        boot_committed_mods["b"] = 7;
    });
    say(g_state == KILN_PA_MERGED && player_put == from_file && lookup("b", "lunge").status == KILN_PA_LIVE,
        "graph fixture: refused stale and wrong declarations do not poison the valid one: the graph is its file twin's");

    // Past 512 OnBoot states: staging takes them all. The graph's room (kMaxGlobal global transitions per machine, nested
    // machines of kMaxGlobal states for a full-body machine; an overlay machine does not nest) is the merge's to decide, state
    // by state with its reason, in mod and name order. The synthetic SM_Staff_Overlay has 4 of 34: room for 30.
    write_mod("many", nullptr);
    std::vector<DefineAnswer> many_answers;
    const ojson overlay = {{"clip", "x"}, {"like", "SM_Staff_Overlay/Staff_A"}};
    player_start([&] {
        define_json(boot_state(kLunge, 7));
        active_author = "many";
        for (int i = 0; i < 520; ++i) many_answers.push_back(define_json(boot_state(kLunge, 7, "many", "s" + std::to_string(i))));
        for (int i = 0; i < 40; ++i) many_answers.push_back(define_json(boot_state(overlay, 7, "many", "o" + std::to_string(100 + i))));
        boot_committed_mods["b"] = 7;
        boot_committed_mods["many"] = 7;
    });
    size_t many_live = 0, many_room = 0, many_other = 0;
    for (int i = 0; i < 520; ++i) {
        const std::string name = "s" + std::to_string(i);
        const KilnPaState st = lookup("many", name.c_str());
        if (st.status == KILN_PA_LIVE) {
            ++many_live;
        } else if (st.status == KILN_PA_REFUSED && reason(st).find("machine SM_Main") != std::string::npos) {
            ++many_room;
        } else if (++many_other == 1) {
            std::cout << "  many/" << name << ": status " << st.status << ", " << reason(st) << std::endl;
        }
    }
    size_t ov_live = 0, ov_room = 0;
    for (int i = 0; i < 40; ++i) {
        const std::string name = "o" + std::to_string(100 + i);
        const KilnPaState st = lookup("many", name.c_str());
        if (st.status == KILN_PA_LIVE) ++ov_live;
        else if (st.status == KILN_PA_REFUSED && reason(st).find("machine SM_Staff_Overlay has room for 30 new states") != std::string::npos) ++ov_room;
        else if (++many_other == 1) std::cout << "  many/" << name << ": status " << st.status << ", " << reason(st) << std::endl;
    }
    const bool all_pending = many_answers.size() == 560 && std::all_of(many_answers.begin(), many_answers.end(), [](const DefineAnswer& x) {
        return x.rc == KILN_OK && x.status == "pending";
    });
    std::cout << "  mod many's OnBoot states: SM_Main " << many_live << " live, " << many_room << " refused for the machine's room; SM_Staff_Overlay "
              << ov_live << " live, " << ov_room << " refused for the machine's room" << std::endl;
    say(all_pending && g_state == KILN_PA_MERGED && lookup("b", "lunge").status == KILN_PA_LIVE && many_other == 0 && many_live == 520 && many_room == 0 &&
            ov_live == 30 && ov_room == 10,
        "graph fixture: 561 OnBoot states all stage; the merge alone decides the graph's room, state by state, with its reason");
    fs::remove_all(root + "/mods/many");

    // kiln.assets refuses the merged graph: the state is unavailable with the reason, the game's graph stays.
    player_put_rc = KILN_ERR_UNAVAILABLE;
    player_start([&] {
        define_json(boot_state(kLunge, 7));
        boot_committed_mods["b"] = 7;
    });
    s = lookup("b", "lunge");
    say(g_state == KILN_PA_OFF && player_puts == 1 && s.status == KILN_PA_UNAVAILABLE && reason(s).find("refused the merged graph") != std::string::npos,
        "graph fixture: a refused put makes the OnBoot state unavailable with the reason");
    player_put_rc = KILN_OK;
    player_start([&] {
        staged = define_json(boot_state(kLunge));
        boot_committed_mods["b"] = 7;
    });
    if (deferred_ready) deferred_ready(nullptr);
    say(staged.status == "pending" && lookup("b", "lunge").status == KILN_PA_LIVE && player_put == from_file && player_puts == 1,
        "graph fixture: the next start recovers after a refused put and a second callback cannot republish");

    fs::remove_all(root + "/mods");
    assets.when_resources_ready = ready;
    clip_bin.clear();
    clip_type = 0;
    player_bin.clear();
    g_db.reset();
    g_boot_poses.clear();
    boot_committed_mods.clear();
    boot_owner_states.clear();
    return all;
}
}
int main(int argc, char** argv) {
    if (argc != 2 && argc != 4 && argc != 5) return 2;
    root = argv[1];
    fs::remove_all(root);
    fs::create_directories(root + "/mods/a/assets");
    std::ofstream(root + "/mods/a/kiln.mod.json") << R"({"id":"a","side":"both","clients":"mod"})";
    std::ofstream(root + "/mods/a/assets/player-states.json") << R"({"format":1,"states":{"slash":{"clip":"slash","like":"Parry_FullBody"}}})";
    assets.header.size = sizeof assets;
    assets.when_resources_ready = ready;
    assets.resource_read = res_read;
    assets.resource_put = res_put;
    assets.ref_declare = ref_declare;
    api.path = path;
    api.service = service;
    api.log = log;
    api.subscribe_tick = tick;
    api.side = side;
    g_api = &api;
    g_assets = &assets;
    KilnTypesApi types{};
    types.header.size = sizeof types;
    g_types = &types;
    std::string why;
    uint32_t code = 0;
    const bool incomplete = !build_types(&why, &code) && code == KILN_CAP_REASON_SERVICE_MISSING;
    g_types = nullptr;
    std::cout << (incomplete ? "PASS" : "FAIL") << " boot layout loading refuses an incomplete type table" << std::endl;
    // kiln.boot: mod a is in its OnBoot at generation 1 (define_json takes an author's declaration only then).
    boot_api.header.size = sizeof boot_api;
    boot_api.owner_state = &boot_owner_state;
    boot_owner_states["a"] = {1, KILN_BOOT_STATE_STAGED};
    auto define = [](ojson generation, ojson duration) {
        const auto json = ojson{{"mod", "a"}, {"name", "idle"}, {"generation", generation}, {"duration", duration},
                                {"state", "55555555-5555-5555-5555-555555555555"}}.dump();
        return t_define({json.data(), json.size()}, nullptr, 0, nullptr);
    };
    const bool numbers = define(1, 0x1'0000'003cULL) == KILN_ERR_INVALID_ARGUMENT &&
                         define(1, 60.5) == KILN_ERR_INVALID_ARGUMENT &&
                         define(true, 60) == KILN_ERR_INVALID_ARGUMENT &&
                         define(-1, 60) == KILN_ERR_INVALID_ARGUMENT &&
                         define(1.5, 60) == KILN_ERR_INVALID_ARGUMENT && g_actor_sequences.empty() &&
                         define(1, 60) == KILN_OK && g_actor_sequences.size() == 1;
    std::cout << (numbers ? "PASS" : "FAIL") << " boot declarations require bounded integer ticks and unsigned generations" << std::endl;
    g_actor_sequences.clear();
    boot_committed_mods["a"] = 1;  // the file participates when resources become ready
    on_ready(nullptr);
    const bool ok = callbacks == 1 && g_started && g_state == KILN_PA_OFF && g_off_reason.find("kiln.types") != std::string::npos;
    std::cout << (ok ? "PASS" : "FAIL") << " synchronous assets-ready callback completes and publishes status" << std::endl;
    // INT3 (G12's seam): mod a's state is an asset reference of its own, a:animation/slash, in the player's graph
    bool ref = false;
    for (const std::string& r : refs) {
        const auto j = nlohmann::json::parse(r, nullptr, false);
        ref = ref || (j.is_object() && j.value("id", "") == "a:animation/slash" && j.value("kind", "") == "animation" &&
                      j.value("asset", "") == std::string("game:animation/") + kPlayerGraph && j.value("mod", "") == "a" &&
                      j.value("state", "").rfind("refused: ", 0) == 0);
    }
    std::cout << (ref ? "PASS" : "FAIL") << " a mod's player state is declared as the asset reference a:animation/slash" << std::endl;
    // A definition can quote the service's own words. Only a failure of the merge makes a state unavailable.
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear();
    g_started = false;
    std::ofstream(root + "/mods/a/assets/player-states.json") << R"({"format":1,"states":{
        "bad":{"clip":"x","like":"Parry_FullBody","kind":"pose","broken: the merge is off: key":1},
        "good":{"clip":"x","like":"Parry_FullBody","kind":"pose"}}})";
    logged.clear();
    on_ready(nullptr);
    const auto mixed_status = ojson::parse(status_text()).at("states");
    const bool mixed = g_kept.size() == 2 && g_kept[0].status == KILN_PA_REFUSED && g_kept[1].status == KILN_PA_UNAVAILABLE &&
        mixed_status.at(0).at("status") == "refused" && mixed_status.at(1).at("status") == "unavailable" &&
        logged.find("mod a, state bad: unknown keys broken: the merge is off: key") != std::string::npos &&
        logged.find("the game's graph is untouched, 1 state(s) unavailable") != std::string::npos;
    std::cout << (mixed ? "PASS" : "FAIL") << " individual refusals and merge failure agree across lookup, status and log" << std::endl;
    // A refused put takes back only the live state, leaving the definition error alone.
    if (g_states.size() == 2) {
        g_states[1].status = "live";
        g_states[1].merge_unavailable = false;
        take_back("put refused");
        keep_states();
    }
    const bool revoked = g_kept.size() == 2 && g_kept[0].status == KILN_PA_REFUSED && g_kept[1].status == KILN_PA_UNAVAILABLE &&
        std::string_view(g_kept[1].reason.ptr, g_kept[1].reason.len).ends_with("the merge is off: put refused");
    std::cout << (revoked ? "PASS" : "FAIL") << " taking back the graph preserves individual refusals" << std::endl;
    // A malformed definitions file must retain its named states as Refused in the public lookup.
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear();
    g_started = false; callbacks = 0;
    std::ofstream(root + "/mods/a/assets/player-states.json") << R"({"format":1,"states":{"slash":{"clip":"slash","like":"Parry_FullBody"},"guard": )";
    on_ready(nullptr);
    KilnPaState found{}; found.size = sizeof found;
    const bool malformed = t_mod_state(KilnStr{"a", 1}, KilnStr{"slash", 5}, &found) == KILN_OK &&
        found.status == KILN_PA_REFUSED && std::string_view(found.reason.ptr, found.reason.len).find("player-states.json") != std::string::npos &&
        g_row_text.find("no state in") == std::string::npos;
    std::cout << (malformed ? "PASS" : "FAIL") << " malformed definitions remain Refused through PlayerAnimStates lookup" << std::endl;
    const auto unreadable = refused_file("not json", "a", "player-states.json: invalid JSON");
    const bool sentinel = unreadable.states.size() == 1 && unreadable.states[0].name == "<file>" && unreadable.states[0].status == "refused";
    std::cout << (sentinel ? "PASS" : "FAIL") << " wholly unreadable file has a visible Refused file entry" << std::endl;
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear(); g_started = false;
    std::ofstream(root + "/mods/a/kiln.mod.json") << R"({"side":"both","clients":"mod"})";
    on_ready(nullptr);
    found.size = sizeof found;
    const bool manifest = t_mod_state(KilnStr{"a", 1}, KilnStr{"slash", 5}, &found) == KILN_OK && found.status == KILN_PA_REFUSED &&
        std::string_view(found.reason.ptr, found.reason.len).find("no \"id\"") != std::string::npos;
    std::cout << (manifest ? "PASS" : "FAIL") << " unreadable manifest uses folder identity and preserves the refusal" << std::endl;
    const bool villager = argc >= 4 ? villager_tests(argv[2], argv[3]) && villager_state_tests(argv[2], argv[3]) : true;
    const bool playback_ok = playback_tests();
    // Multiple OnBoot poses from one mod must fold into a single ModStates entry so Merger does not refuse them as duplicates.
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear();
    g_boot_poses.clear(); boot_committed_mods.clear();
    boot_api.header.size = sizeof boot_api;
    boot_api.owner_state = &boot_owner_state;
    g_api = &api;
    fs::create_directories(root + "/mods/wh");
    std::ofstream(root + "/mods/wh/kiln.mod.json") << R"({"id":"kiln-warhorse","side":"both","clients":"mod"})";
    g_folders.push_back(root + "/mods/wh");
    boot_committed_mods["kiln-warhorse"] = 1;
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_trot"}] = {1, {{"clip", "clip_b"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_gallop"}] = {1, {{"clip", "clip_c"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    auto no_facts = [](const std::string&) -> std::optional<ClipFacts> { return std::nullopt; };
    const MergeResult merged_3 = merge(GraphSource{}, TypeDb{}, g_mods, no_facts);
    bool multi_pose = g_mods.size() == 1 && g_mods[0].mod == "kiln-warhorse" && g_mods[0].states.size() == 3 &&
        merged_3.report.value("graph", "") == "off" && merged_3.states.size() == 3 &&
        std::all_of(merged_3.states.begin(), merged_3.states.end(), [](const State& st) {
            return st.merge_unavailable && st.reason && st.reason->find("given more than once") == std::string::npos;
        });
    // Coexistence with player-states.json: non-colliding OnBoot pose appends to the same ModStates, colliding name is shadowed.
    g_mods.clear(); g_boot_poses.clear();
    g_mods.push_back(load_bytes(R"({"format":1,"states":{"wave":{"clip":"clip_w","like":"Parry_FullBody"}}})",
        "kiln-warhorse", std::string("both"), std::string("mod"), "player-states.json"));
    g_boot_poses[{"kiln-warhorse", "wave"}] = {1, {{"clip", "clip_dup"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    multi_pose = multi_pose && g_mods.size() == 1 && g_mods[0].states.size() == 2 &&
        g_mods[0].states[0].name == "wave" && g_mods[0].states[1].name == "saddle";
    refs.clear();
    g_assets = &assets;
    g_states = merge(GraphSource{}, TypeDb{}, g_mods, no_facts).states;
    declare_state_refs();
    const auto source_for = [](const char* id) {
        for (const auto& text : refs) {
            const auto entry = ojson::parse(text);
            if (entry.at("id") == id) return entry.at("source").get<std::string>();
        }
        return std::string{};
    };
    const bool origins = source_for("kiln-warhorse:animation/wave") == "file:assets/player-states.json" &&
                         source_for("kiln-warhorse:animation/saddle") == "code";
    std::cout << (origins ? "PASS" : "FAIL") << " asset references keep file and OnBoot origins within one mod" << std::endl;
    // Coexistence with a malformed player-states.json (<file> sentinel): file refusal stays, OnBoot poses are not refused as duplicates.
    g_mods.clear(); g_boot_poses.clear();
    g_mods.push_back(refused_file("{ broken json", "kiln-warhorse", "not strict JSON"));
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_trot"}] = {1, {{"clip", "clip_b"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    const MergeResult merged_sentinel = merge(GraphSource{}, TypeDb{}, g_mods, no_facts);
    multi_pose = multi_pose && g_mods.size() == 1 && g_mods[0].states.size() == 3 &&
        merged_sentinel.report.value("graph", "") == "off" && merged_sentinel.states.size() == 3 &&
        !merged_sentinel.states[0].merge_unavailable && merged_sentinel.states[1].merge_unavailable && merged_sentinel.states[2].merge_unavailable &&
        merged_sentinel.states[0].name == "<file>" && merged_sentinel.states[0].reason &&
        merged_sentinel.states[0].reason->find("not strict JSON") != std::string::npos &&
        merged_sentinel.states[1].reason && merged_sentinel.states[1].reason->find("given more than once") == std::string::npos &&
        merged_sentinel.states[2].reason && merged_sentinel.states[2].reason->find("given more than once") == std::string::npos;
    // Duplicate player-states.json files remain separate so Merger still rejects them, while OnBoot poses fold into one source entry.
    g_mods.clear(); g_boot_poses.clear();
    g_mods.push_back(load_bytes(R"({"format":1,"states":{"a":{"clip":"c1","like":"Parry_FullBody"}}})",
        "kiln-warhorse", std::string("both"), std::string("mod"), "a/player-states.json"));
    g_mods.push_back(load_bytes(R"({"format":1,"states":{"b":{"clip":"c2","like":"Parry_FullBody"}}})",
        "kiln-warhorse", std::string("both"), std::string("mod"), "b/player-states.json"));
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_trot"}] = {1, {{"clip", "clip_b"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    const MergeResult merged_dup = merge(GraphSource{}, TypeDb{}, g_mods, no_facts);
    multi_pose = multi_pose && g_mods.size() == 3 && g_mods[2].states.size() == 2 &&
        merged_dup.report.value("graph", "") == "untouched" && merged_dup.states.size() == 4 &&
        std::all_of(merged_dup.states.begin(), merged_dup.states.end(), [](const State& st) {
            return st.reason && st.reason->find("mod kiln-warhorse is given more than once (OnBoot player pose, a/player-states.json, b/player-states.json)") != std::string::npos;
        });
    std::cout << (multi_pose ? "PASS" : "FAIL") << " multiple OnBoot poses from one mod merge into one ModStates entry" << std::endl;
    g_mods.clear(); g_boot_poses.clear(); boot_committed_mods.clear();
    g_started = false;
    g_caps = nullptr;
    auto both_off = [] {
        auto status = ojson::parse(std::ifstream(root + "/state/playeranim/status.json"));
        return status.at("state") == "off" && status.at("villager").at("state") == "off" &&
               status.at("villager").at("reason") == status.at("reason");
    };
    g_vstate.store(KILN_PA_WAITING);
    assets.when_resources_ready = [](void(KILN_CALL*)(void*), void*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    on_ready(nullptr);
    const bool persisted = both_off();
    std::cout << (persisted ? "PASS" : "FAIL") << " failed resource subscription writes both graph failures to status.json" << std::endl;
    const bool with_file = define(1, 60) == KILN_ERR_UNAVAILABLE && g_actor_sequences.empty();
    g_mods.clear();
    g_started = false;
    fs::remove(root + "/mods/a/assets/player-states.json");
    on_ready(nullptr);
    const bool closed = with_file && define(1, 60) == KILN_ERR_UNAVAILABLE && g_actor_sequences.empty();
    std::cout << (closed ? "PASS" : "FAIL") << " failed resource subscription closes boot declarations" << std::endl;
    g_started = false;
    g_vstate.store(KILN_PA_WAITING);
    assets.when_resources_ready = nullptr;
    on_ready(nullptr);
    const bool missing = both_off();
    std::cout << (missing ? "PASS" : "FAIL") << " missing resource callbacks write both graph failures to status.json" << std::endl;
    // No player-states.json anywhere. A committed pose still needs an unload notice.
    g_started = false;
    g_folders.clear(); g_dir_of.clear(); g_watched.clear(); g_states.clear(); g_errors.clear();
    watch_tick = nullptr;
    assets.when_resources_ready = ready;
    boot_committed_mods["kiln-warhorse"] = 1;
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}}};
    logged.clear();
    on_ready(nullptr);
    // the documented line (docs/kiln/modding/animations.md) that mods/tests/player-anim-test looks for
    const bool no_file_line = logged.find("playeranim: no mod defines a player state in a player-states.json: the game's graph is "
                                          "untouched unless a mod defines a player state or pose in OnBoot\n") != std::string::npos;
    std::cout << (no_file_line ? "PASS" : "FAIL") << " no player-states.json logs the documented line" << std::endl;
    g_mods_last = read_mods_state(R"({"pid":42,"mods":[{"id":"kiln-warhorse","state":"loaded"}]})", 42);
    const fs::path mods_file = root + "/state/mods.json";
    fs::create_directories(mods_file.parent_path());
    std::ofstream(mods_file) << R"({"pid":42,"mods":[]})";
    fs::last_write_time(mods_file, fs::file_time_type::clock::now() + std::chrono::seconds(1));
    if (watch_tick) watch_tick(nullptr, nullptr);
    const bool watched = g_changes.size() == 1 && g_changes[0].starts_with("mod kiln-warhorse is gone");
    std::cout << (watched ? "PASS" : "FAIL") << " OnBoot-only pose author unload is reported" << std::endl;
    // PlayerAnimStates.Define in OnBoot: staging, then (with the synthetic graph of gen_cases.py) the actual merge.
    const bool boot_staging = boot_state_staging_tests();
    bool boot_graph = true;
    if (argc == 5) boot_graph = boot_state_graph_tests(argv[4], argv[3]);
    else std::cout << "SKIP OnBoot state graph fixture: no gen_cases.py cases directory given" << std::endl;
    fs::remove_all(root);
    return persisted && missing && no_file_line && watched && incomplete && closed && numbers && ok && ref && malformed && sentinel && manifest &&
           villager && playback_ok && mixed && revoked && origins && multi_pose && boot_staging && boot_graph ? 0 : 1;
}
