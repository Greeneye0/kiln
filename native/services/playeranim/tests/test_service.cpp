// SPDX-License-Identifier: MIT
// Execute the actual service lifecycle on the host, with fake assets/types/core tables, never a game process.
#include "../playeranim.cpp"

#include "../../../core/src/services/animation_sequences.h"

static_assert(std::string_view(kiln::animation::service).starts_with("kiln.internal."));
static_assert(sizeof(KilnPaTarget) == 32 && offsetof(KilnPaTarget, player_session) == 24);
#include <iostream>
#include <map>

using namespace kpa;
namespace {
std::string root;
int callbacks = 0;
KilnAssetsApi assets{};
KilnApi api{};
KilnResult path(int32_t kind, char* out, size_t cap, size_t* n) {
    const std::string s = root + (kind == KILN_PATH_MODS ? "/mods" : "/state");
    *n = s.size();
    if (cap <= s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out, s.c_str(), s.size() + 1);
    return KILN_OK;
}
const void* service(KilnStr name, uint32_t) {
    return std::string_view(name.ptr, name.len) == "kiln.assets" ? &assets : nullptr;
}
KilnResult ready(void(KILN_CALL* fn)(void*), void* user) {
    ++callbacks;
    fn(user);  // kiln.assets calls synchronously when already up; the callback must be able to take g_mu.
    return KILN_OK;
}
void log(KilnOwner, int32_t, KilnStr s) { std::cout << std::string_view(s.ptr, s.len) << std::endl; }
KilnResult tick(KilnOwner, int32_t, KilnTickFn, void*, KilnHandle*) { return KILN_OK; }
uint32_t side() { return KILN_SIDE_SERVER; }

// The villager merge's lifecycle (villager_locked): a fake kiln.caps (the villagers.combat.body row, the reports), kiln.assets
// serving the synthetic villager and player graphs of gen_villager_cases.py, the bundled layouts as the types.
std::map<std::string, std::pair<uint32_t, std::string>> rows;  // reported: name -> (state, text)
bool body_row = false;
KilnResult caps_find(KilnStr name, KilnCapRow* out) {
    if (std::string_view(name.ptr, name.len) != "villagers.combat.body" || !body_row) return KILN_ERR_NOT_FOUND;
    out->state = KILN_CAP_AVAILABLE;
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
std::string guid_of(const KilnAssetKey* k) {
    Guid g;
    std::memcpy(g.b.data(), k->guid, 16);
    return g.text();
}
KilnResult res_read(const KilnAssetKey* k, void* buf, size_t cap, size_t* n) {
    ++reads;
    const Bytes* b = guid_of(k) == kVillagerGraph ? &villager_bin : guid_of(k) == kPlayerGraph ? &player_bin : nullptr;
    if (!b) return KILN_ERR_NOT_FOUND;
    *n = b->size();
    if (!buf || cap < b->size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, b->data(), b->size());
    return KILN_OK;
}
KilnResult res_put(KilnOwner, const KilnAssetKey* k, const void* data, size_t len, uint32_t flags) {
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
    on_resources_ready(nullptr);
}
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
    g_cfg = Config{};
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };
    // no bodies in this start: nothing read, nothing put, untouched and available
    body_row = false;
    villager_start();
    say(g_vstate == KILN_PA_UNTOUCHED && reads == 0 && puts == 0 && rows.count("anim.villager_states") && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE &&
            t_villager_enters(0x12345678) == 0 && std::string_view(t_villager_hash().ptr) == kZeroHash,
        "villager merge: no combat bodies, nothing read or put, the game's graph, row available");
    // bodies: the merged graph is put once, pinned, the bytes the Python makes, and the lookup answers
    body_row = true;
    villager_start();
    const uint32_t hit = fnv_guid_text(derive("game", "state", "Hit"));
    say(g_vstate == KILN_PA_MERGED && puts == 1 && put_flags == (KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN) && put_bytes == merged_bin,
        "villager merge: bodies, the merged graph put once, pinned, byte for byte the reference's");
    say(t_villager_enters(hit) == 1 && t_villager_enters(0x12345678) == 0 && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE &&
            std::string_view(t_villager_hash().ptr, 16) == g_vreport["graphHash"].get<std::string>() && t_villager_state() == KILN_PA_MERGED,
        "villager merge: the lookup enters the hit state, the hash and the row");
    say(status_text().find("\"villager\"") != std::string::npos, "villager merge: status.json has the villager part");
    // kiln.assets refuses the put: off, the reason, the row unavailable, nothing entered
    put_rc = KILN_ERR_UNAVAILABLE;
    villager_start();
    say(g_vstate == KILN_PA_OFF && g_voff_reason.find("refused the merged villager graph") != std::string::npos &&
            rows["anim.villager_states"].first == KILN_CAP_UNAVAILABLE && t_villager_enters(hit) == 0,
        "villager merge: a refused put turns it off with the reason");
    put_rc = KILN_OK;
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
}
int main(int argc, char** argv) {
    if (argc != 2 && argc != 4) return 2;
    root = argv[1];
    fs::remove_all(root);
    fs::create_directories(root + "/mods/a/assets");
    std::ofstream(root + "/mods/a/kiln.mod.json") << R"({"id":"a","side":"both","clients":"mod"})";
    std::ofstream(root + "/mods/a/assets/player-states.json") << R"({"format":1,"states":{"slash":{"clip":"slash","like":"Parry_FullBody"}}})";
    assets.header.size = sizeof assets;
    assets.when_resources_ready = ready;
    assets.ref_declare = ref_declare;
    api.path = path;
    api.service = service;
    api.log = log;
    api.subscribe_tick = tick;
    api.side = side;
    g_api = &api;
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
    const bool villager = argc == 4 ? villager_tests(argv[2], argv[3]) : true;
    fs::remove_all(root);
    return ok && ref && malformed && sentinel && manifest && villager ? 0 : 1;
}
