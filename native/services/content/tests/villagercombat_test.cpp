// SPDX-License-Identifier: MIT
// Villager combat bodies (villagercombat.hpp): a "villagerCombat" block read, checked and expanded into the resource
// patches of the villager templates it names. Pure: no game, no Wine.
#include <cstdio>
#include <stdexcept>
#include <string>

#include "nlohmann/json.hpp"
#include "../villagercombat.hpp"

namespace {
using nlohmann::json;
using namespace kc::villagercombat;
int checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++checks;
}
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }

constexpr char kGunther[] = "game:townsfolk_male_villager_01_gunthergaleforth";
constexpr char kGuntherGuid[] = "f3cc3b73-23b6-46a9-85bc-cabdfe509174";
constexpr char kHannah[] = "game:townsfolk_female_villager_01_hannahreed";
constexpr char kCompanion[] = "10f892be-2374-4d31-ae27-85e0a36f3853";  // Player_Companion_Skeleton_Melee_GemOfNecromancy
constexpr char kVukah[] = "d5d05217-52dc-467a-9192-26b4f661d8d9";      // Enemy_Vukah_Melee
constexpr char kPlayerGuid[] = "c3db66d6-89a5-4a6c-a8e3-d9a1f6009812";  // 1_Player

Body parsed(const json& doc, const std::string& mod = "living-legends", const std::string& name = "sidekicks") {
    Body b;
    b.mod = mod, b.name = name;
    std::string err;
    check(parse(doc, &b, &err), "parse refused " + doc.dump() + ": " + err);
    return b;
}
std::string refused(const json& doc) {
    Body b;
    std::string err;
    check(!parse(doc, &b, &err), "parse accepted " + doc.dump());
    check(!err.empty(), "a refusal says why");
    return err;
}

void table() {
    size_t n = 0;
    for (const Villager& v : kVillagers) {
        ++n;
        check(std::string(v.id).rfind("game:", 0) == 0, std::string(v.id) + ": ids are creatures registry ids, game:<template name>");
        check(std::string(v.guid).size() == 36, std::string(v.id) + ": a template GUID");
    }
    check(n == 58, "39 player-skeleton templates and 19 using the eight crafters' graphs");
    check(find_villager(kGunther) && std::string(find_villager(kGunther)->guid) == kGuntherGuid, "Gunther by his id");
    check(find_villager("game:Townsfolk_Male_villager_01_GuntherGaleforth") != nullptr, "ids are matched without case");
    check(find_villager("game:npc_workshop_blacksmith01") != nullptr, "a crafter by id");
}

void parsing() {
    Body b = parsed({{"villagers", {kGunther, kHannah}}, {"styles", {"swordAndShield", "greatsword"}}, {"brain", "companion"}});
    check(b.villagers.size() == 2 && std::string(b.villagers[0]->guid) == kGuntherGuid, "two villagers, in order");
    check(b.styles.size() == 2 && b.styles[0] == "swordAndShield" && b.styles[1] == "greatsword", "the styles, as written");
    check(b.brain == "companion", "the brain");
    // defaults, as VillagerCombatBlock's
    b = parsed({{"villagers", {kGunther}}});
    check(b.styles.size() == 1 && b.styles[0] == "swordAndShield", "the default style is sword and shield");
    check(b.brain == "companion", "the default brain is the companion's");
    // the managed block's enum names come camelCase; any case is read
    b = parsed({{"villagers", {kGunther}}, {"styles", {"DualDaggers", "unarmed", "HAMMER"}}, {"format", 1}});
    check(b.styles[0] == "dualDaggers" && b.styles[1] == "unarmed" && b.styles[2] == "hammer", "styles in their canonical names");
    // refusals, each naming the member
    check(has(refused(json::array()), "an object"), "not an object");
    check(has(refused(json::object()), "villagers"), "no villagers");
    check(has(refused({{"villagers", json::array()}}), "at least one"), "an empty list");
    check(has(refused({{"villagers", kGunther}}), "a list"), "villagers is a list");
    check(has(refused({{"villagers", {kGunther, kGunther}}}), "twice"), "a villager named twice");
    check(has(refused({{"villagers", {"game:nobody"}}}), "game:nobody"), "an unknown villager is named");
    for (const auto& v : kVillagers) {
        std::string why;
        check(parse({{"villagers", {v.id}}, {"styles", {"unarmed", "swordAndShield", "hammer", "dualDaggers", "greatsword"}}}, &b, &why),
              std::string("all combat styles on ") + v.id);
    }
    check(has(refused({{"villagers", {"legends:gunther"}}}), "Kiln NPC block"), "an absent Kiln NPC block");
    Clones clones;
    check(add_clone(clones, "legends:gunther", "NPC_Workshop_Fisher_Trader"), "a game villager block");
    check(add_clone(clones, "legends:byguid", "e7666cd3-e530-4f9d-9586-519e4ab969dc"), "a game villager block by GUID");
    check(add_clone(clones, "legends:other", "NPC_Workshop_Blacksmith01"), "a dedicated skeleton");
    check(!add_clone(clones, "legends:bad,block", "NPC_Workshop_Fisher_Trader"), "no ambiguous outcome ids");
    std::string err;
    check(parse({{"villagers", {"legends:gunther","legends:byguid","game:npc_workshop_fisher_trader"}}}, &b, &err, &clones) &&
              b.villagers.size() == 3 && b.villagers[0] != b.villagers[1] && b.villagers[0] != b.villagers[2], "separate clone identity");
    check(key_of(b, *b.villagers[0]) != key_of(b, *b.villagers[1]) &&
              has(key_of(b, *b.villagers[0]), "/legends:gunther") && has(key_of(b, *b.villagers[1]), "/legends:byguid"),
          "distinct keys for sibling clones of the same game villager");
    check(has(refused({{"villagers", {42}}}), "id"), "a villager is an id string");
    check(has(refused({{"villagers", {kGunther}}, {"styles", {"bow"}}}), "bow"), "an unknown style");
    check(has(refused({{"villagers", {kGunther}}, {"styles", json::array()}}), "styles"), "no styles");
    check(has(refused({{"villagers", {kGunther}}, {"styles", {"hammer", "Hammer"}}}), "twice"), "a style twice");
    check(has(refused({{"villagers", {kGunther}}, {"brain", "still"}}), "still"), "a brain that does not fight");
    check(has(refused({{"villagers", {kGunther}}, {"brain", 3}}), "brain"), "a brain is a name");
    check(has(refused({{"villagers", {kGunther}}, {"villager", kGunther}}), "\"villager\""), "an unknown member");
}

const json& member(const json& doc, const char* k) {
    check(doc.contains(k), std::string("the patch has ") + k);
    return doc[k];
}

void patching() {
    Body b = parsed({{"villagers", {kGunther}}});
    const json p = patch(b, *b.villagers[0]);
    check(p["resource"] == kGuntherGuid && p["type"] == "keen::ecs::TemplateResource", "a patch of Gunther's template");
    const json& copy = member(p, "copyComponents");
    for (const char* c : {"Enemy01BehaviorState", "EnemyArsenalReference", "Aggro", "ClearPathToTarget", "FleeSensor", "Health", "NetworkHealth",
                          "Stamina", "NetworkStamina", "Level", "NetworkLevel", "EnemyScaling", "NetworkEnemy", "CombatFlags", "DamageSusceptibility",
                          "DamageMod", "Strength", "Dexterity", "Intelligence", "HealthBar"})
        check(copy.contains(c) && copy[c] == kCompanion, std::string(c) + " comes from the companion's template");
    check(copy.contains("HitReactionBehavior") && copy["HitReactionBehavior"] == kPlayerGuid, "the player's hit reactions");
    check(copy.contains("RangedWeapon") && copy["RangedWeapon"] == kPlayerGuid &&
              p.at("set").at("RangedWeapon.shallPlayerTurnTowardsTarget") == true,
          "combat bodies aim the game's projectile at SelectedTargets");
    check(!copy.contains("PlayerInput") && !copy.contains("ServerCursor") && !copy.contains("NetworkRangedWeapon"),
          "no player input, cursor or new network component");
    for (const char* c : {"RandomLoot", "RandomLootContainer", "ExperienceSource", "FallDamage", "Oxygen", "OxygenState", "SpawnTime", "Faction",
                          "ColliderResourceComponent", "CurrentTransform", "LifeTime", "PacifiedState"})
        check(!copy.contains(c), std::string("no ") + c + ": no loot, no XP, no falls or drowning; his own colliders and side stay");
    const json& merge = member(p, kMergeColliders);
    check(merge["from"] == kPlayerGuid, "Combat and Solid shapes come from the player's colliders");
    check(merge["isA"] == json({"Combat", "Solid", "BlockCamera"}), "only Combat, Solid and BlockCamera shapes are added beside his own");
    // the chase leash's home: a zeroed EnemySettings (0: no limit), which kiln.creatures fills per villager (KILN_CF_LEASH)
    check(member(p, "addComponents") == json({"EnemySettings"}) && !copy.contains("EnemySettings"), "an EnemySettings of his own, zeroed");
    for (const auto& [path, value] : member(p, "set").items()) check(path.rfind("EnemySettings", 0) != 0, "the body sets no chase leash itself: " + path);
    const json& set = member(p, "set");
    check(set["Enemy01BehaviorState.enabledFeatures"] == json({"UseThreatSystem", "Move", "Rotate", "ReturnHome", "Run", "Investigate"}),
          "Investigate stays on so hits from outside the 90-degree cone turn him toward the attacker (Awareness stays off); no roaming, flee, alarm, taunt, prowl or interaction, and no Combat until a mod's order");
    check(set["Enemy01BehaviorState.investigateSetup.useSuspiciousSequence"] == false,
          "no suspicious sequence in Investigate (skips sub-state 1, uses PathWalker and Turn_* states present in graph 402df515)");
    check(set["Enemy01BehaviorState.awarenessSetup.checkFriendHitDistance"] == 0,
          "friend hits do not set Investigate's urgent flag while Awareness is off");
    check(set["Enemy01BehaviorState.deathSetup.destroyAfterDeathSequenceDuration"] == false, "the enemy brain never destroys him after a death");
    check(set["Enemy01BehaviorState.guardSetup.canGuardPlayer"] == false, "no \"guard me\"");
    check(set["Enemy01BehaviorState.dodgingSetup.isEnabled"] == false && set["Enemy01BehaviorState.flankingSetup.isEnabled"] == false,
          "no dodges or flanks (their sequences are the skeleton's)");
    check(set["ClientLocomotion.runSpeed"] == 4.5, "runSpeed matches combat enemies (above 2.3 m/s villager walk, below 7.5 m/s run)");
    check(!set.contains("Enemy01BehaviorState.homeZoneSetup.radius"), "where his walk home ends is his posts' to say");
    // heavy: the Vukah's brain; the 40 m of AIs.Heavy are an NPC block's leash, nothing of the body
    b = parsed({{"villagers", {kGunther}}, {"brain", "heavy"}});
    const json h = patch(b, *b.villagers[0]);
    check(h["copyComponents"]["Enemy01BehaviorState"] == kVukah, "heavy is the Vukah's brain");
    check(h["set"] == set, "and nothing more is set on it");
    check(h["copyComponents"]["HitReactionBehavior"] == kPlayerGuid, "the player's hit reactions whatever the brain");
    check(key_of(b, *b.villagers[0]) == std::string(kPrefix) + "sidekicks/townsfolk_male_villager_01_gunthergaleforth", "the patch's key");
    // a build whose types have no such component: the same body without it
    json with = h;
    with.erase("addComponents");
    check(patch(b, *b.villagers[0], false) == with, "without the component the rest of the body is the same");
}

void expanding() {
    std::vector<Body> bodies = {parsed({{"villagers", {kGunther, kHannah}}}, "living-legends", "sidekicks"),
                                parsed({{"villagers", {kHannah}}, {"styles", {"hammer"}}}, "other", "guards")};
    std::vector<Expanded> out;
    Refusal r;
    check(expand(bodies, &out, &r), "two bodies with the same brain: " + r.why);
    check(out.size() == 2, "one patch per template, also when two blocks name it (the collider merge is made once)");
    check(out[0].mod == "living-legends" && out[0].doc["resource"] == kGuntherGuid, "the first block's mod owns the patch");
    check(out[1].mod == "living-legends" && has(out[1].key, "hannahreed"), "Hannah's patch is the first naming mod's too");
    check(out[1].styles == std::vector<std::string>({"swordAndShield", "hammer"}), "the styles of every block naming him, in order");
    check(out[0].doc.contains("addComponents") && out[1].doc.contains("addComponents"), "each with an EnemySettings");
    std::vector<Expanded> plain;
    check(expand(bodies, &plain, &r, false) && plain.size() == 2 && !plain[0].doc.contains("addComponents") && !plain[1].doc.contains("addComponents"),
          "none of them on a build without it");
    // a different brain for one villager: the later mod is refused, naming the earlier
    bodies.push_back(parsed({{"villagers", {kGunther}}, {"brain", "vukah"}}, "third", "brutes"));
    out.clear();
    check(!expand(bodies, &out, &r), "two brains for one villager");
    check(r.mod == "third" && r.name == "brutes" && has(r.why, "living-legends") && has(r.why, "companion"), "the later mod is refused: " + r.why);
}
}  // namespace

int main() {
    try {
        table();
        parsing();
        patching();
        expanding();
    } catch (const std::exception& e) {
        std::printf("villagercombat-test: FAIL %s (after %d checks)\n", e.what(), checks);
        return 1;
    }
    std::printf("villagercombat-test: %d checks passed\n", checks);
}
