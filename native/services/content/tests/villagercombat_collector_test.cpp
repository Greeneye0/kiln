// SPDX-License-Identifier: MIT
// Villager combat bodies in the real resource-patch collector of gamedata_bootpatch.cpp (prepare), with fake boot and
// caps tables: the blocks become one resource patch per villager template only while kiln.combat's villager death guard
// row is on (fail closed), a bad block refuses its mod, "$mergeColliders" is an expansion's own edit. No game or Wine.
#include "../gamedata_bootpatch.cpp"
#include <cstdio>
#include <stdexcept>
#include <unistd.h>
namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
void logf(int, const char*, ...) {}
std::vector<std::filesystem::path> g_mod_dirs;
std::vector<std::filesystem::path> mod_folder_list() { return g_mod_dirs; }
// GUIDs: the text's FNV-1a in the first four bytes, so different GUIDs are different resources
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
std::map<std::string, std::string> g_guid_text;
bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36) return false;
    std::memset(out, 0, 16);
    const uint32_t h = fnv1a(s.data(), s.size());
    std::memcpy(out, &h, 4);
    g_guid_text[std::string(reinterpret_cast<const char*>(out), 16)] = s;
    return true;
}
std::string guid_text(const uint8_t* g) {
    auto it = g_guid_text.find(std::string(reinterpret_cast<const char*>(g), 16));
    return it == g_guid_text.end() ? "?" : it->second;
}
namespace gd {
TType tmpl, scalar, flags, component, settings, dynamic_state, f32, u32, state8;
std::map<std::string, const TType*> named = {{villagercombat::kTemplateType, &tmpl}};
std::map<std::string, const TType*> field_types;  // "<type>.<field>"
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return this == &settings ? &component : nullptr; }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
const TType* TField::type() const {
    const auto it = field_types.find(name);
    return it == field_types.end() ? nullptr : it->second;
}
const TType* type_named(const std::string& name) {
    const auto it = named.find(name);
    return it == named.end() ? nullptr : it->second;
}
bool leaf_of(const TType* t, Field* f) {
    f->bytes = 1;
    f->vt = KILN_CV_INT;
    if (t == &flags) f->enum_kind = KILN_CONTENT_FLAGS;
    return true;
}
gjson leaf_json(const Field&, const uint8_t*, bool) { return nullptr; }
bool resolve(Root, Node root, const std::string& path, std::vector<Resolved>* out, std::string*, bool*) {
    Resolved r{};
    r.path = path;
    r.node = {path == "Enemy01BehaviorState.enabledFeatures" ? &flags : &scalar, root.addr};
    out->push_back(r);
    return true;
}
bool parse_leaf(const Field&, const gjson&, const uint8_t*, uint8_t* out, bool*, std::string*) { *out = 1; return true; }
bool boot_remove_components(const TType*, const std::vector<std::string>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_add_components(const TType*, const std::vector<std::string>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
// The real component and collider edits have their own byte-level tests. Mark each edit on the compiler's copy.
bool boot_copy_components(const TType*, const std::vector<CopySource>& copies, std::vector<uint8_t>* bytes, size_t* n, std::string* err, size_t) {
    for (const auto& c : copies) {
        if (!c.data || !c.len) return *err = "missing " + c.brief, false;
        if (c.brief == "Health") bytes->at(1) = c.data[0];
        if (c.brief == "HitReactionBehavior") bytes->at(2) = c.data[0];
    }
    return *n = copies.size(), true;
}
bool boot_merge_colliders(const TType*, const MergeSource& src, std::vector<uint8_t>* bytes, size_t* n, std::string* err, size_t, size_t*) {
    if (!src.data || src.flags.empty()) return *err = "missing shapes", false;
    ++bytes->at(3);
    return *n = 1, true;
}
bool boot_clear(Root, const TType*, const std::string&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_remove(Root, const TType*, const std::string&, const gjson&, const std::vector<gjson>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }  // EMBER #22
bool boot_replace(Root, const TType*, const std::string&, const std::vector<gjson>&, std::vector<uint8_t>*, size_t* n, std::string*) { return *n = 0, true; }
bool boot_append(Root, const TType*, const std::string&, const std::vector<gjson>&, bool, std::vector<uint8_t>*, size_t* n, std::string*, size_t*) {
    return *n = 0, true;
}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;
using nlohmann::json;
int checks = 0;
KilnBootApiV1 boot{};
KilnAssetsApi asset{};
KilnCapsApi caps{};
KilnApi api{};
KilnBootIssueV1 issue{};
bool g_guard_up = true;
std::string guard_text;
std::map<std::string, std::pair<uint32_t, std::string>> rows;  // reported: name -> state, text
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why + " [" + issue.mod_id + "/" + issue.kind + "/" + issue.key + ": " + issue.reason + "]");
    ++checks;
}
std::string str(KilnStr s) { return std::string(s.ptr, s.len); }
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }
const void* KILN_CALL service(KilnStr name, uint32_t) {
    if (str(name) == KILN_BOOT_SERVICE) return &boot;
    if (str(name) == KILN_ASSETS_SERVICE) return &asset;
    if (str(name) == KILN_CAPS_SERVICE) return &caps;
    return nullptr;
}
json envelope(std::initializer_list<std::tuple<const char*, std::string, json>> docs) {
    json list = json::array(), owners = json::array();
    std::set<std::string> seen;
    for (const auto& [owner, key, doc] : docs) {
        list.push_back({{"owner", owner}, {"key", key}, {"document", doc}});
        if (seen.insert(owner).second) owners.push_back({{"id", owner}});
    }
    return {{"owners", owners}, {"collectors", {{"patches", list}}}};
}
// prepare; the plan (or null) and whether it was accepted
const BootPlan* plan_of = nullptr;
bool prepared(const json& ir) {
    const std::string text = ir.dump();
    KilnBootPrepareInputV1 in{sizeof(in), 1, 1, {text.data(), text.size()}};
    KilnBootPreparedV1 out{};
    out.size = sizeof(out);
    issue = {};
    issue.size = sizeof(issue);
    rows.clear();
    check(prepare_boot(nullptr, &in, &out, &issue) == KILN_OK, "collector result");
    static std::unique_ptr<const BootPlan, void (*)(const BootPlan*)> keep(nullptr, [](const BootPlan* p) { delete p; });
    keep.reset(out.ok ? static_cast<const BootPlan*>(out.plan) : nullptr);
    plan_of = keep.get();
    return out.ok;
}

constexpr char kGunther[] = "game:townsfolk_male_villager_01_gunthergaleforth";
constexpr char kGuntherGuid[] = "f3cc3b73-23b6-46a9-85bc-cabdfe509174";
constexpr char kHannah[] = "game:townsfolk_female_villager_01_hannahreed";
constexpr char kHannahGuid[] = "ac5e08e0-0bdb-4300-b7db-dad887c7f4c5";

const ResPatch* patch_of(const char* guid) {
    for (const ResPatch& rp : plan_of->resources)
        if (rp.guid == guid) return &rp;
    return nullptr;
}

void with_guard() {
    g_guard_up = true;
    check(prepared(envelope({{"living-legends", "villagerCombat@sidekicks", {{"villagers", {kGunther, kHannah}}, {"styles", {"swordAndShield"}}}}})),
          "a block with the guard on");
    const ResPatch* g = patch_of(kGuntherGuid);
    const ResPatch* h = patch_of(kHannahGuid);
    check(g && h && plan_of->resources.size() == 2, "one patch per villager template");
    check(g->tmpl && g->docs.size() == 1 && g->docs[0].mod == "living-legends" && g->docs[0].key == "villagerCombat@sidekicks/townsfolk_male_villager_01_gunthergaleforth",
          "owned by the mod, keyed by the block and the villager");
    std::string ops;
    size_t copied = 0;
    for (const StructOp& o : g->docs[0].ops) {
        ops += o.op;
        if (o.op == 'c') copied = o.names.size();
        if (o.op == 'm') check(o.names.size() == 1 && o.names[0] == "ColliderResourceComponent" && o.values.size() == 3, "the collider merge's op");
    }
    check(ops == "+cm", "an EnemySettings added, the copies and the collider merge (no removes): " + ops);
    for (const StructOp& o : g->docs[0].ops)
        if (o.op == '+') check(o.names == std::vector<std::string>{villagercombat::kSettings}, "only the chase leash's component is added");
    check(copied == 22, "20 brain components, hit reactions and an empty ranged weapon copied");
    bool target = false;
    bool features = false, never_destroyed = false, no_suspicious = false, no_friend_hit = false, run_speed = false;
    for (const Set& s : g->docs[0].sets) {
        features |= s.path == "Enemy01BehaviorState.enabledFeatures";
        never_destroyed |= s.path == "Enemy01BehaviorState.deathSetup.destroyAfterDeathSequenceDuration" && s.value == false;
        no_suspicious |= s.path == "Enemy01BehaviorState.investigateSetup.useSuspiciousSequence" && s.value == false;
        no_friend_hit |= s.path == "Enemy01BehaviorState.awarenessSetup.checkFriendHitDistance" && s.value == 0;
        target |= s.path == "RangedWeapon.shallPlayerTurnTowardsTarget" && s.value == true;
        run_speed |= s.path == "ClientLocomotion.runSpeed" && s.value == 4.5;
    }
    check(target, "a combat body aims at the selected target");
    check(features && never_destroyed && no_suspicious && no_friend_hit && run_speed,
          "the brain's switches, no suspicious sequence, no friend-hit investigate, and runSpeed are set");
    check(rows.count(villagercombat::kBodyRow) && rows[villagercombat::kBodyRow].first == KILN_CAP_AVAILABLE &&
              has(rows[villagercombat::kBodyRow].second, "2 villager template(s)"),
          "villagers.combat.body says which templates got a body");
    // two mods, the same villager, the same brain: one patch, the first mod's
    check(prepared(envelope({{"living-legends", "villagerCombat@sidekicks", {{"villagers", {kGunther}}}},
                             {"other", "villagerCombat@guards", {{"villagers", {kGunther}}, {"styles", {"hammer"}}}}})),
          "two blocks on one villager");
    check(plan_of->resources.size() == 1 && patch_of(kGuntherGuid)->docs.size() == 1 && patch_of(kGuntherGuid)->docs[0].mod == "living-legends",
          "his template gets one patch (the collider merge is made once)");
    // a second brain refuses the later mod
    check(!prepared(envelope({{"living-legends", "villagerCombat@sidekicks", {{"villagers", {kGunther}}}},
                              {"other", "villagerCombat@brutes", {{"villagers", {kGunther}}, {"brain", "vukah"}}}})) &&
              std::string(issue.mod_id) == "other" && std::string(issue.kind) == "villagerCombat" && std::string(issue.key) == "brutes" &&
              has(issue.reason, "living-legends"),
          "a second brain for one villager refuses the later mod");
    // a bad block refuses its mod, naming the block
    check(!prepared(envelope({{"living-legends", "villagerCombat@sidekicks", {{"villagers", {"game:npc_workshop_unknown"}}}}})) &&
              std::string(issue.mod_id) == "living-legends" && std::string(issue.key) == "sidekicks" && has(issue.reason, "game:npc_workshop_unknown"),
          "an unknown template refuses the mod");
    check(prepared(envelope({{"guards", "villagerCombat@post", {{"villagers", {"game:npc_workshop_blacksmith01"}}}}})) &&
              plan_of->resources.size() == 1, "a combat body for the blacksmith");
    // "$mergeColliders" is not a mod's own key
    check(!prepared(envelope({{"sneaky", "colliders", {{"resource", kGuntherGuid}, {"type", "keen::ecs::TemplateResource"}, {"set", {{"Faction.faction", "Player"}}},
                                                       {"$mergeColliders", {{"from", "c3db66d6-89a5-4a6c-a8e3-d9a1f6009812"}, {"isA", {"Combat"}}}}}}})) &&
              std::string(issue.mod_id) == "sneaky" && has(issue.reason, "unknown member \"$mergeColliders\""),
          "a resource patch of a mod cannot merge colliders");
    // a mod that removes his colliders conflicts with the body (the later mod is refused)
    check(!prepared(envelope({{"living-legends", "villagerCombat@sidekicks", {{"villagers", {kGunther}}}},
                              {"other", "bare", {{"resource", kGuntherGuid}, {"type", "keen::ecs::TemplateResource"}, {"removeComponents", {"ColliderResourceComponent"}}}}})),
          "a removal of the colliders a body adds to conflicts");
}

// A body has an EnemySettings only where the running types say the leash and the brain's state can be used.
void settings_by_the_builds_types() {
    using namespace kc::gd;
    const auto were = named;
    std::string why;
    check(!body_settings(&why) && has(why, "EnemySettings"), "a build without the component: " + why);
    component.name = "keen::ecs::Component";
    settings.name = "keen::ecs::EnemySettings";
    settings.kind = dynamic_state.kind = K_STRUCT;
    f32.kind = K_F32;
    u32.kind = K_U32;
    f32.size = u32.size = 4;
    state8.size = 1;
    named["keen::ecs::EnemySettings"] = &settings;
    named["keen::ecs::DynamicEnemy01BehaviorState"] = &dynamic_state;
    check(!body_settings(&why) && has(why, "maxTargetDistanceToHomeZone"), "the component without the field: " + why);
    settings.fields.push_back({"maxTargetDistanceToHomeZone"});
    dynamic_state.fields.push_back({"state"});
    field_types["state"] = &state8;
    field_types["maxTargetDistanceToHomeZone"] = &u32;
    check(!body_settings(&why) && has(why, "float32"), "a field of another type: " + why);
    field_types["maxTargetDistanceToHomeZone"] = &f32;
    check(body_settings(&why), "this build's shape: " + why);
    field_types["state"] = &u32;
    check(!body_settings(&why) && has(why, "state"), "a state Kiln cannot read: " + why);
    named = were;
}

void without_guard() {
    g_guard_up = false;
    guard_text = "the hit detour did not resolve";
    check(prepared(envelope({{"living-legends", "villagerCombat@sidekicks", {{"villagers", {kGunther}}}}})), "the start goes on without the guard");
    check(plan_of->resources.empty(), "fail closed: no villager gets a combat body");
    check(rows.count(villagercombat::kBodyRow) && rows[villagercombat::kBodyRow].first == KILN_CAP_UNAVAILABLE &&
              has(rows[villagercombat::kBodyRow].second, "the hit detour did not resolve"),
          "villagers.combat.body says why");
    // the mod's own resource patches still apply
    check(prepared(envelope({{"living-legends", "villagerCombat@sidekicks", {{"villagers", {kGunther}}}},
                             {"living-legends", "other", {{"resource", kHannahGuid}, {"type", "keen::ecs::TemplateResource"}, {"set", {{"Faction.faction", "Player"}}}}}})) &&
              plan_of->resources.size() == 1 && plan_of->resources[0].guid == kHannahGuid,
          "only the bodies are left out");
    g_guard_up = true;
}

void npc_blocks() {
    g_guard_up = true;
    const auto ir = json::parse(R"({"owners":[{"id":"village"}]})");
    const std::string fisher = "NPC_Workshop_Fisher_Trader";
    const json index = {{"village:watch", {{"template", fisher}, {"combat", {{"brain","heavy"},{"styles",{"hammer"}}}}}},
                        {"village:other", {{"template", fisher}}}};
    bootpack::npc_blocks = index.dump();
    check(prepared(ir) && plan_of->clones.size() == 1 && plan_of->resources.empty(), "only a clone patch");
    check(plan_of->clones.count("village:watch") && old_docs(plan_of).empty(), "no registry write or sibling copy");
    check(has(rows.at(villagercombat::kBodyRow).second, "village:watch/e7666cd3-e530-4f9d-9586-519e4ab969dc/heavy/hammer"), "join outcome");
    check(bootpack::npc_blocks.empty(), "index consumed");
    static int puts = 0;
    static uint8_t player = 41, brain = 66;
    asset.resource_data = [](const KilnAssetKey* key, const void** p, size_t* n) -> KilnResult {
        *p = guid_text(key->guid) == villagercombat::kPlayerTemplate ? &player : &brain;
        return *n = 1, KILN_OK;
    };
    asset.resource_put = [](KilnOwner, const KilnAssetKey*, const void*, size_t, uint32_t) -> KilnResult { ++puts; return KILN_OK; };
    boot.active_plan = [](KilnStr, uint64_t*) -> const void* { return plan_of; };
    gd::tmpl.kind = gd::K_STRUCT;
    gd::tmpl.size = 4;
    apply(nullptr);
    player = brain = 0;  // the pre-write snapshot must be used
    const uint8_t original[4] = {};
    const uint8_t* result = nullptr;
    size_t len = 0;
    KilnStr error{};
    auto copy = [&](const std::string& id, const uint8_t* base) {
        return kc_npc_combat_v1({id.data(), id.size()}, base, original, sizeof original, &result, &len, &error);
    };
    const auto* source = plan_of->clones.at("village:watch").res.guid;
    check(copy("village:watch", source) == KILN_OK && len == 4 && result[0] == 1 && result[1] == 66 &&
        result[2] == 41 && result[3] == 1, "sets, brain and hit reaction copied and colliders merged once");
    check(!puts && !original[0] && !original[1] && !original[2] && !original[3], "no resource_put or base mutation");
    check(copy("village:other", source) == KILN_ERR_NOT_FOUND && !result && !len, "sibling uses ordinary clone path");
    const uint8_t wrong[16] = {};
    check(copy("village:watch", wrong) == KILN_ERR_UNAVAILABLE && !result, "source id mismatch fails closed");
    g_guard_up = false;
    check(copy("village:watch", source) == KILN_ERR_UNAVAILABLE && !result, "guard rechecked at publication");
    bootpack::npc_blocks = index.dump();
    check(prepared(ir) && plan_of->clones.empty() && plan_of->resources.empty(), "guard off leaves all clones untouched");
    // apply with a published plan that has no clones clears previously captured donor snapshots.
    apply(nullptr);
    check(g_clone_sources.load() == nullptr, "empty clone plan clears captured donor snapshots");
    // A later refusal while the guard is off must not leave a stale villagers.combat.body row behind.
    {
        auto failing = envelope({{"village", "bad-patch", {{"resource", "not-a-guid"}, {"type", "keen::ItemInfo"}, {"set", {{"a", 1}}}}}});
        bootpack::npc_blocks = index.dump();
        check(!prepared(failing) && !rows.count(villagercombat::kBodyRow), "refused prepare does not publish guard-off body row");
    }
    g_guard_up = true;
    check(prepared(ir) && plan_of->clones.empty(), "a second prepare cannot revive an old block index");
    for (const auto& bad : {json{{"brain","still"}}, json{{"brain",nullptr}}, json{{"styles",nullptr}}, json{{"styles",json::array()}}, json{{"villagers",{kHannah}}}, json(false)}) {
        auto invalid = index;
        invalid["village:watch"]["combat"] = bad;
        bootpack::npc_blocks = invalid.dump();
        check(!prepared(ir) && has(issue.key, "watch") && strncmp(issue.mod_id, "village", 7) == 0, "invalid inline combat");
    }
    bootpack::npc_blocks = R"({"no-colon":{"template":"NPC_Workshop_Fisher_Trader"}})";
    check(!prepared(ir) && has(issue.reason, "malformed NPC block index"), "malformed index key without colon refused");
    const auto foreign = envelope({{"guard", "villagerCombat@post", {{"villagers", {"village:other"}}}}});
    bootpack::npc_blocks = index.dump();
    check(prepared(foreign) && plan_of->clones.size() == 1 && plan_of->clones.count("village:other") &&
        plan_of->resources.empty(), "another mod can name a passive villager block");
    // Two clones of the same base villager in one block get distinct clone plans and keys.
    const auto two_clones = envelope({{"guard", "villagerCombat@post", {{"villagers", {"village:watch", "village:other"}}, {"brain", "heavy"}}}});
    auto two_owners = two_clones;
    two_owners["owners"].push_back({{"id", "village"}});
    bootpack::npc_blocks = index.dump();
    check(prepared(two_owners) && plan_of->clones.size() == 2 &&
        plan_of->clones.at("village:watch").docs[0].key != plan_of->clones.at("village:other").docs[0].key,
        "two clones of the same base get distinct clone plans and keys");
    check(!prepared(foreign) && has(issue.reason, "NPC block"), "missing target is refused");
    auto conflict = envelope({{"guard", "villagerCombat@post", {{"villagers", {"village:watch"}}, {"brain","vukah"}}}});
    conflict["owners"].push_back({{"id", "village"}});
    bootpack::npc_blocks = index.dump();
    check(!prepared(conflict) && std::string(issue.mod_id) == "guard" && has(issue.reason, "heavy"),
          "a conflicting external request cannot exclude the block owner");
    auto crafter = index;
    crafter["village:other"]["template"] = "NPC_Workshop_Blacksmith01";
    bootpack::npc_blocks = crafter.dump();
    check(prepared(foreign) && !plan_of->clones.empty(), "a clone on the blacksmith skeleton");
    auto both = envelope({{"village", "villagerCombat@also", {{"villagers", {"game:npc_workshop_fisher_trader"}}, {"brain","heavy"}}}});
    bootpack::npc_blocks = index.dump();
    check(prepared(both) && plan_of->clones.empty() && plan_of->resources.size() == 1, "already patched base inherited once");
    both["collectors"]["patches"][0]["document"]["brain"] = "companion";
    bootpack::npc_blocks = index.dump();
    check(!prepared(both) && has(issue.reason, "inherits") && std::string(issue.key) == "npcs.watch.combat",
          "two brains for the same clone refused with the block's own key");
}

// A blocks file's "villagerCombat" section: read as a staged block is; a name both have stays the file's.
void block_files() {
    namespace fs = std::filesystem;
    const char* base = std::getenv("KILN_OUT");
    const fs::path root = fs::path(base ? base : fs::temp_directory_path().string()) / "content-tests" / ("vc-mods-" + std::to_string(::getpid()));
    fs::remove_all(root);
    fs::create_directories(root / "legends" / "blocks");
    auto put = [](const fs::path& p, const std::string& s) { std::ofstream(p, std::ios::binary) << s; };
    put(root / "legends" / "kiln.mod.json", R"({"id": "legends", "boot": true})");
    put(root / "legends" / "blocks" / "combat.json",
        std::string("{ // a comment\n \"format\": 1, \"villagerCombat\": {\"sidekicks\": {\"villagers\": [\"") + kHannah + "\"],},},}");
    g_mod_dirs = {root / "legends"};
    std::vector<kiln::boot::Doc> rules, bodies;
    auto patches = file_docs(nullptr, &rules, &bodies);
    check(patches.empty() && rules.empty() && bodies.size() == 1 && bodies[0].owner == "legends" && bodies[0].key == "villagerCombat@sidekicks",
          "the file's block, keyed as a staged one");
    check(prepared(envelope({{"legends", "villagerCombat@sidekicks", {{"villagers", {kGunther}}}}})) && plan_of->resources.size() == 1 &&
              plan_of->resources[0].guid == kHannahGuid,
          "the file's block wins over the staged one of the same name");
    g_mod_dirs.clear();
    fs::remove_all(root);
}
}  // namespace

int main() {
    try {
        boot.header.size = sizeof(boot);
        asset.header.size = sizeof(asset);
        asset.when_resources_ready = [](void(KILN_CALL*)(void*), void*) -> KilnResult { return KILN_OK; };
        asset.resource_data = [](const KilnAssetKey*, const void**, size_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
        asset.resource_put = [](KilnOwner, const KilnAssetKey*, const void*, size_t, uint32_t) -> KilnResult { return KILN_OK; };
        caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr text) -> KilnResult {
            rows[str(name)] = {state, str(text)};
            return KILN_OK;
        };
        caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {
            if (str(name) != villagercombat::kGuardRow) return KILN_ERR_NOT_FOUND;
            out->state = g_guard_up ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE;
            out->text = KilnStr{guard_text.data(), guard_text.size()};
            return KILN_OK;
        };
        api.service = &service;
        g_api = &api;
        with_guard();
        settings_by_the_builds_types();
        without_guard();
        block_files();
        npc_blocks();
    } catch (const std::exception& e) {
        std::printf("villagercombat-collector-test: FAIL %s (after %d checks)\n", e.what(), checks);
        return 1;
    }
    std::printf("villagercombat-collector-test: %d checks passed\n", checks);
}
