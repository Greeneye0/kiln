// SPDX-License-Identifier: MIT
// kiln.content: villager combat bodies (since 0.2.0-dev.31.33; evidence and plan docs/re/villager-combat.md §4-§6, guide
// docs/kiln/services/villager-bodies.md). A mod names game villagers that can fight in this start; this header turns that
// into the resource patches of their templates, in the game's names, which stay here. Included by gamedata_bootpatch.cpp.
//
// One block (blocks/*.json "villagerCombat": {"<name>": {...}}, or VillagerCombatBlock staged in OnBoot, keyed
// "villagerCombat@<name>" in the patches collector):
//   {"villagers": ["game:townsfolk_male_villager_01_gunthergaleforth", ...]   creatures registry ids, at least one
//    "styles": ["swordAndShield", ...]   the moves his graph gets (kiln.playeranim's villager merge); default swordAndShield
//    "brain": "companion"}               the tuning premade (Kiln.Blocks AIs.*): companion (default), vukah, scavenger, heavy
// The 39 villager templates on the player's skeleton (graph 402df515), and NPC blocks based on one of them.
//
// The body of one villager template (patch()): the enemy brain and the components a hit needs, copied whole from the
// brain's own template (the companion premade: the necromancy gem's skeleton, a player ally that fights), the player's
// HitReactionBehavior, the client's HealthBar, and the player's Combat and Solid collider shapes added beside his own
// Interaction and Steering shapes ("$mergeColliders", an edit only this expansion makes). EnemyScaling is kept: an enemy
// template's Health holds no base values, so without it a body would start at 0 of 0 health, which the game's death
// program takes for a death (docs/re/villager-combat.md lab 2: 119/119 at level 1 with it). No loot, no XP source, no
// fall, oxygen or spawn-time components; his faction, home and his own components stay. The brain's switches: no roaming,
// awareness, flee, alarm, call for help, taunt, prowl, idle turns, cover search or interaction (their sequences are the
// skeleton's, which his graph does not have); Investigate stays on with useSuspiciousSequence and checkFriendHitDistance
// off (so hits from outside his 90-degree view cone turn him toward the attacker via PathWalker and Turn_* without
// skeleton sequences, noise wandering or nearby friend hits pulling him off post), never destroyed after a death sequence,
// never "guard me", and no Combat until a mod's order turns it on for him (Kiln never makes a villager fight by itself).
// ClientLocomotion.runSpeed is the Vukah's 4.5 (with villagers' 6.5 he plays Walk up to ~6.4 m/s; it moves Run only).
//
// Several blocks may name one villager (one mod or several): his template gets one patch, owned by the first mod that
// names him, with every block's styles; a second brain for him refuses the later mod (expand()).
#pragma once
#include <algorithm>
#include <cctype>
#include <map>
#include <string>
#include <vector>

namespace kc::villagercombat {

constexpr char kKind[] = "villagerCombat";     // the boot kind (blocks/*.json section, BootDefinitions)
constexpr char kPrefix[] = "villagerCombat@";  // a block's document key in the patches collector: "villagerCombat@<name>"
constexpr char kMergeColliders[] = "$mergeColliders";  // the collider union of an expanded patch (never a mod's own key)
constexpr char kGuardRow[] = "combat.villager_guard";  // kiln.combat's death guard: without it no body is published
constexpr char kBodyRow[] = "villagers.combat.body";   // this start's bodies (reported by the patches collector)
constexpr char kTemplateType[] = "keen::ecs::TemplateResource";
constexpr char kSettings[] = "EnemySettings";  // the optional component enemy01 reads a chase leash from
constexpr char kPlayerTemplate[] = "c3db66d6-89a5-4a6c-a8e3-d9a1f6009812";  // 1_Player: collider shapes, hit reactions

struct Villager {
    const char* id;    // creatures registry id: "game:" + the template's name in lower case
    const char* guid;  // the template
    const char* name;  // the template's name
};
// The 39 villager templates on graph 402df515 and the player's skeleton 87b29df6 (kiln.creatures' catalog, kind 4).
inline constexpr Villager kVillagers[] = {
    {"game:base_npc", "3ab20e24-b9a5-4f64-96bf-f748bf66d6cb", "Base_NPC"},
    {"game:base_npc_crafting_assistants", "f8be3063-09c9-442e-ae3c-a007cba73d83", "Base_NPC_Crafting_Assistants"},
    {"game:base_npc_player_equipment_slots", "1f0db5f7-7a4d-4849-8b0c-7949911c1168", "Base_NPC_Player_Equipment_Slots"},
    {"game:base_npc_townfolk", "8f86c68d-363a-4c6f-91c9-91c35056bbeb", "Base_NPC_Townfolk"},
    {"game:base_npc_workshop", "86add079-eaa8-471c-8000-c38e33dacbbd", "Base_NPC_Workshop"},
    {"game:base_npc_workshop_wth_inventory", "bb1a4e10-c913-487b-9ebe-47b6fd32a8c0", "Base_NPC_Workshop_wth_Inventory"},
    {"game:_deprecated_npc_workshop_alchemist01_backup", "1eb7fdbc-4f44-41be-833c-7f299befb0c2", "_DEPRECATED_NPC_Workshop_Alchemist01_Backup"},
    {"game:_deprecated_npc_workshop_alchemist_8k", "4d7be21b-7817-42d5-b957-8e5b455469aa", "_DEPRECATED_NPC_Workshop_Alchemist_8k"},
    {"game:npc_workshop_alchemist_8k_version2", "ddd39ee9-6d9f-4568-a806-4f9696713dfc", "NPC_Workshop_Alchemist_8k_Version2"},
    {"game:npc_workshop_alchemist_8k_version3", "e857d114-0adb-4c7e-a5bc-e1c1eb1bd358", "NPC_Workshop_Alchemist_8k_Version3"},
    {"game:npc_workshop_alchemist_8k_version4", "8e83e16f-1e02-4b91-8f8a-02aab715f8bb", "NPC_Workshop_Alchemist_8k_Version4"},
    {"game:npc_workshop_alchemist_8k_version5", "1e547c26-c1f8-49e6-8dd3-da5338c19dab", "NPC_Workshop_Alchemist_8k_Version5"},
    {"game:npc_workshop_alchemist_assistant_01", "27e2fb44-4975-4b61-988d-c7b4e16ed325", "NPC_Workshop_Alchemist_Assistant_01"},
    {"game:npc_workshop_ancientresearcher_lorainecrim", "35afe333-75a0-45ec-90d4-5abddb08fdc5", "NPC_Workshop_ancientResearcher_LoraineCrim"},
    {"game:npc_workshop_bard_assistant_01", "ff6cd2cf-b566-482c-ba14-075d1a918b3d", "NPC_Workshop_Bard_Assistant_01"},
    {"game:npc_workshop_blacksmith_assistant_01", "04d42ed2-beb4-4013-8f10-5d63efae2015", "NPC_Workshop_Blacksmith_Assistant_01"},
    {"game:npc_workshop_carpenter_assistant_01", "31ff0824-2c28-4934-a236-d3aa5c0306b9", "NPC_Workshop_Carpenter_Assistant_01"},
    {"game:npc_workshop_chinesenewyear_trader", "877ab652-90f8-45da-8865-70e4e0fedc57", "NPC_Workshop_ChineseNewYear_Trader"},
    {"game:npc_workshop_cryptkeeper_assistant_01", "aa51d579-d35f-433e-be91-d4f7133d62c5", "NPC_Workshop_cryptKeeper_Assistant_01"},
    {"game:npc_workshop_farmer_assistant_01", "a6bab01b-a848-4645-84fb-6ae22b532eb0", "NPC_Workshop_Farmer_Assistant_01"},
    {"game:npc_workshop_fisher_trader", "e7666cd3-e530-4f9d-9586-519e4ab969dc", "NPC_Workshop_Fisher_Trader"},
    {"game:npc_workshop_hunter_assistant_01", "e3736dff-0ad2-47fc-903c-66c1775836e8", "NPC_Workshop_Hunter_Assistant_01"},
    {"game:npc_workshop_townsfolk_test_01", "dbf61cb6-68af-4f00-9de8-9be65edbfc8b", "NPC_Workshop_townsfolk_test_01"},
    {"game:test_townsfolk_female_01", "e413c5e8-5555-45fe-a776-3075d7081cbd", "test_Townsfolk_Female_01"},
    {"game:test_townsfolk_female_02", "cffcaf28-142b-47bb-b385-647fece4f984", "test_Townsfolk_Female_02"},
    {"game:test_townsfolk_female_03", "2a1de535-c633-439c-abbb-78b31f4ca6c1", "test_Townsfolk_Female_03"},
    {"game:test_townsfolk_male_01", "8bd1dac4-91a5-4287-93c1-7481a4211fce", "test_Townsfolk_Male_01"},
    {"game:test_townsfolk_male_02", "5a6266dc-0339-445a-8f96-53b446a96533", "test_Townsfolk_Male_02"},
    {"game:test_townsfolk_male_03", "2a8818f4-2a65-41de-9538-808a426110db", "test_Townsfolk_Male_03"},
    {"game:townsfolk_female_villager_01_hannahreed", "ac5e08e0-0bdb-4300-b7db-dad887c7f4c5", "Townsfolk_Female_villager_01_HannahReed"},
    {"game:townsfolk_female_villager_02_mariannereed", "cbd5d62a-6d98-4dd2-9191-9cf40d0439b7", "Townsfolk_Female_villager_02_MarianneReed"},
    {"game:townsfolk_female_villager_03_gabriellefairburn", "6051343d-b1c5-4808-b7f2-d289b372b253", "Townsfolk_Female_villager_03_GabrielleFairburn"},
    {"game:townsfolk_female_villager_04_kaoriconway", "c07a9bae-55cb-40f7-9122-110af9ad5830", "Townsfolk_Female_villager_04_KaoriConway"},
    {"game:townsfolk_male_villager_01_gunthergaleforth", "f3cc3b73-23b6-46a9-85bc-cabdfe509174", "Townsfolk_Male_villager_01_GuntherGaleforth"},
    {"game:townsfolk_male_villager_02_ramonejones", "fe2ce3af-e771-4179-9450-f2dee8d21209", "Townsfolk_Male_villager_02_RamoneJones"},
    {"game:townsfolk_male_villager_03_oscargodwin", "fd891f44-670d-468d-b900-e89183bd707e", "Townsfolk_Male_villager_03_OscarGodwin"},
    {"game:townsfolk_male_villager_04_antongodwin", "fd4f51df-9a4a-4822-b762-c0344f03926f", "Townsfolk_Male_villager_04_AntonGodwin"},
    {"game:townsfolk_male_villager_05_robertgibson", "13472018-9ec8-479c-a4b2-317c1c56c4c2", "Townsfolk_Male_villager_05_RobertGibson"},
    {"game:townsfolk_male_villager_06_hugovanderhall", "bfac95dd-ed74-4dc0-a252-c1c837f53fbb", "Townsfolk_Male_villager_06_HugoVanderhall"},
};
// The villagers with skeletons of their own (the crafters and their 8k copies): phase 2, refused with that reason.
inline constexpr const char* kOwnSkeleton[] = {
    "game:_deprecated_npc_workshop_alchemist_knowledgetest", "game:_deprecated_npc_workshop_blacksmith_8k", "game:_deprecated_npc_workshop_carpenter_8k",
    "game:npc_workshop_alchemist01", "game:npc_workshop_barber01", "game:npc_workshop_bard01", "game:npc_workshop_blacksmith01",
    "game:npc_workshop_blacksmith_8k_version2", "game:npc_workshop_blacksmith_8k_version3", "game:npc_workshop_blacksmith_8k_version4",
    "game:npc_workshop_blacksmith_8k_version5", "game:npc_workshop_carpenter01", "game:npc_workshop_carpenter_8k_version2",
    "game:npc_workshop_carpenter_8k_version3", "game:npc_workshop_carpenter_8k_version4", "game:npc_workshop_carpenter_8k_version5",
    "game:npc_workshop_cryptkeeper01", "game:npc_workshop_farmer01", "game:npc_workshop_hunter01",
};

// VillagerFightStyle's members, as Kiln.Blocks writes them (camelCase).
inline constexpr const char* kStyles[] = {"unarmed", "swordAndShield", "greatsword", "hammer", "dualDaggers"};

// A brain: the template its enemy brain and combat components are copied from (an AIs.* premade's). heavy is the Vukah's: what
// AIs.Heavy changes on it (its 40 m leash) is an NPC block's to ask for (ai), on him alone. Before 1.0 the heavy body had those
// 40 m as its homeZoneSetup.radius, which is only where a walk home ends, and which every post of an order sets itself.
struct Brain {
    const char* key;
    const char* source;       // template GUID
    const char* source_name;  // for messages
};
inline constexpr Brain kBrains[] = {
    {"companion", "10f892be-2374-4d31-ae27-85e0a36f3853", "Player_Companion_Skeleton_Melee_GemOfNecromancy"},
    {"vukah", "d5d05217-52dc-467a-9192-26b4f661d8d9", "Enemy_Vukah_Melee"},
    {"scavenger", "53bf33ac-f81a-4874-9f0c-7c23daf4e24e", "Enemy_Scavenger_Melee01"},
    {"heavy", "d5d05217-52dc-467a-9192-26b4f661d8d9", "Enemy_Vukah_Melee"},
};
// Copied whole from the brain's template: the enemy brain, what a hit needs (Health, CombatFlags, susceptibility, the
// damage attributes) and how health and level come about (Level, EnemyScaling), with their network copies; the client's
// health bar.
inline constexpr const char* kBrainComponents[] = {
    "Enemy01BehaviorState", "EnemyArsenalReference", "Aggro", "ClearPathToTarget", "FleeSensor", "NetworkEnemy",
    "Health", "NetworkHealth", "Stamina", "NetworkStamina", "Level", "NetworkLevel", "EnemyScaling",
    "CombatFlags", "DamageSusceptibility", "DamageMod", "Strength", "Dexterity", "Intelligence", "HealthBar",
};
// The enemy brain's features a villager's template keeps (keen::ecs::EnemyFeature names): he moves, turns, runs, uses the
// threat system, goes back to his home zone and investigates hits from outside his 90-degree view cone (with Awareness,
// investigateSetup.useSuspiciousSequence and awarenessSetup.checkFriendHitDistance off, so noises and nearby friend hits
// do not pull him off post and no skeleton sequence plays).
// Combat is not one of them: Kiln never makes a villager fight by itself, so his brain fights only once a mod's order
// turns Combat on for him alone (kiln.creatures' per-creature features, the FEATURES_ON layer). Everything else stays off.
inline constexpr const char* kFeatures[] = {"UseThreatSystem", "Move", "Rotate", "ReturnHome", "Run", "Investigate"};
// The player's collider flags whose shapes are added beside his own.
inline constexpr const char* kMergeFlags[] = {"Combat", "Solid", "BlockCamera"};

struct Body {
    std::string mod, name;  // the block
    std::vector<const Villager*> villagers;
    std::vector<std::string> styles;
    std::string brain = "companion";
};
struct Expanded {
    std::string mod, name, key;  // the first mod and block naming the villager; "villagerCombat@<name>/<template or clone id>"
    const Villager* villager = nullptr;
    std::vector<std::string> styles;  // of every block naming him, in order, once each
    nlohmann::json doc;               // the resource patch
    std::string brain;
};
struct Refusal {
    std::string mod, name, why;
};

inline std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

inline const Villager* find_villager(const std::string& id) {
    const std::string l = lower(id);
    for (const Villager& v : kVillagers)
        if (l == v.id) return &v;
    return nullptr;
}

inline const Brain* find_brain(const std::string& key) {
    for (const Brain& b : kBrains)
        if (key == b.key) return &b;
    return nullptr;
}

inline std::string brain_list() {
    std::string s;
    for (const Brain& b : kBrains) s += (s.empty() ? "" : ", ") + std::string(b.key);
    return s;
}

// Stable addresses for parse/expand. Each clone has its own identity but reads its game source's bytes.
using Clones = std::map<std::string, Villager>;

inline const Villager* find_villager_source(const std::string& source) {
    if (const auto* v = find_villager("game:" + source)) return v;
    const std::string l = lower(source);
    for (const Villager& v : kVillagers)
        if (l == v.guid) return &v;
    return nullptr;
}

inline bool add_clone(Clones& clones, const std::string& id, const std::string& source) {
    const auto colon = id.find(':');
    if (!colon || colon == std::string::npos || colon + 1 == id.size() || lower(id.substr(0, colon)) == "game") return false;
    for (size_t i = 0; i < id.size(); ++i) {
        const char c = id[i];
        if (i != colon && !std::isalnum(static_cast<unsigned char>(c)) && c != '-' && c != '_' && c != '.') return false;
    }
    const auto* v = find_villager_source(source);
    if (!v) return false;
    auto [it, fresh] = clones.emplace(id, *v);
    it->second.id = it->first.c_str();
    return fresh;
}

// One block's document; false + *err (naming the member) when it is not one.
inline bool parse(const nlohmann::json& doc, Body* b, std::string* err, const Clones* clones = nullptr) {
    *b = Body{b->mod, b->name, {}, {}, "companion"};
    if (!doc.is_object())
        return *err = "a villager combat block is an object: {\"villagers\": [\"game:<villager>\", ...], \"styles\": [\"swordAndShield\", ...], "
                      "\"brain\": \"companion\"}",
               false;
    bool styled = false;
    for (const auto& [k, v] : doc.items()) {
        if (k == "format" || k == "comment" || v.is_null()) continue;
        if (k == "villagers") {
            if (!v.is_array()) return *err = "\"villagers\" is a list of villager ids (\"game:townsfolk_male_villager_01_gunthergaleforth\")", false;
            for (const auto& e : v) {
                if (!e.is_string()) return *err = "\"villagers\": " + e.dump() + " is not a villager id (\"game:<template name>\")", false;
                const std::string id = e.get<std::string>();
                const Villager* found = find_villager(id);
                if (!found && clones) {
                    const auto it = clones->find(id);
                    if (it != clones->end()) found = &it->second;
                }
                if (!found) {
                    const std::string l = lower(id);
                    for (const char* own : kOwnSkeleton)
                        if (l == own)
                            return *err = "\"villagers\": " + id + " is a crafter with a skeleton of their own: crafters get combat bodies in a later "
                                                                   "phase (this build has the 39 villagers on the player's skeleton)",
                                   false;
                    if (l.rfind("game:", 0) != 0 && l.find(':') != std::string::npos && l.find(':') > 0)
                        return *err = "\"villagers\": " + id + " needs an enabled Kiln NPC block cloned from a game villager on the player's skeleton "
                                                               "(mod:originalBlockName, using was after a rename)",
                               false;
                    return *err = "\"villagers\": " + id + " is not one of the 39 game villagers that can fight in this build (ids are \"game:\" and the "
                                                           "template's name, as game:townsfolk_male_villager_01_gunthergaleforth)",
                           false;
                }
                if (std::find(b->villagers.begin(), b->villagers.end(), found) != b->villagers.end())
                    return *err = "\"villagers\": " + id + " is named twice", false;
                b->villagers.push_back(found);
            }
        } else if (k == "styles") {
            styled = true;
            if (!v.is_array() || v.empty()) return *err = "\"styles\" is a list of at least one fight style (unarmed, swordAndShield, greatsword, hammer, dualDaggers)", false;
            for (const auto& e : v) {
                const std::string s = e.is_string() ? lower(e.get<std::string>()) : std::string();
                const char* known = nullptr;
                for (const char* st : kStyles)
                    if (s == lower(st)) known = st;
                if (!known)
                    return *err = "\"styles\": " + e.dump() + " is not a fight style of this build (unarmed, swordAndShield, greatsword, hammer, dualDaggers; "
                                                              "ranged and magic come later)",
                           false;
                if (std::find(b->styles.begin(), b->styles.end(), known) != b->styles.end()) return *err = "\"styles\": " + std::string(known) + " is named twice", false;
                b->styles.push_back(known);
            }
        } else if (k == "brain") {
            if (!v.is_string()) return *err = "\"brain\" is a tuning premade's name (" + brain_list() + ")", false;
            const std::string s = lower(v.get<std::string>());
            if (!find_brain(s))
                return *err = "\"brain\": \"" + v.get<std::string>() + "\" is not a brain a villager fights with (" + brain_list() +
                                  "; \"still\" does not fight)",
                       false;
            b->brain = s;
        } else {
            return *err = "unknown member \"" + k + "\" (villagers, styles, brain)", false;
        }
    }
    if (b->villagers.empty()) return *err = "\"villagers\" names at least one villager", false;
    if (!styled) b->styles.push_back("swordAndShield");
    return true;
}

inline std::string key_of(const Body& b, const Villager& v) {
    const std::string id(v.id);
    return std::string(kPrefix) + b.name + "/" + (id.rfind("game:", 0) == 0 ? lower(v.name) : id);
}

// The resource patch that gives one villager template its combat body. settings: the running build has EnemySettings as the
// chase leash needs it (else the body is the same without one, and kiln.creatures refuses the game's leash on him).
inline nlohmann::json patch(const Body& b, const Villager& v, bool settings = true) {
    const Brain* brain = find_brain(b.brain);
    if (!brain) brain = &kBrains[0];
    nlohmann::json copy = nlohmann::json::object();
    for (const char* c : kBrainComponents) copy[c] = brain->source;
    copy["HitReactionBehavior"] = kPlayerTemplate;
    // The spawn event uses the combat target when the shooter's RangedWeapon asks it
    // to turn. Use the game's empty, holstered component. The item and ammo still have
    // to come from this actor's inventory. See docs/re/villager-ranged.md.
    copy["RangedWeapon"] = kPlayerTemplate;
    nlohmann::json features = nlohmann::json::array();
    for (const char* f : kFeatures) features.push_back(f);
    nlohmann::json set = {
        {"Enemy01BehaviorState.enabledFeatures", features},
        {"Enemy01BehaviorState.investigateSetup.useSuspiciousSequence", false},
        {"Enemy01BehaviorState.awarenessSetup.checkFriendHitDistance", 0},
        {"Enemy01BehaviorState.deathSetup.destroyAfterDeathSequenceDuration", false},
        {"Enemy01BehaviorState.guardSetup.canGuardPlayer", false},
        {"Enemy01BehaviorState.dodgingSetup.isEnabled", false},
        {"Enemy01BehaviorState.flankingSetup.isEnabled", false},
        {"RangedWeapon.shallPlayerTurnTowardsTarget", true},
        {"ClientLocomotion.runSpeed", 4.5},
    };
    nlohmann::json flags = nlohmann::json::array();
    for (const char* f : kMergeFlags) flags.push_back(f);
    nlohmann::json p = {{"resource", v.guid},
                        {"type", kTemplateType},
                        {"copyComponents", copy},
                        {kMergeColliders, {{"from", kPlayerTemplate}, {"isA", flags}}},
                        {"set", set}};
    // Zeroed, so no limit until kiln.creatures sets one for him (KILN_CF_LEASH). The game's spawners give theirs the same
    // way; enemy01 also copies its feature masks when it first runs, which kiln.creatures' layers outlast (layers.cpp).
    if (settings) p["addComponents"] = {kSettings};
    return p;
}

// Every block's villagers, one patch per template. false + *r: a second brain for a villager (the later mod is refused).
inline bool expand(const std::vector<Body>& bodies, std::vector<Expanded>* out, Refusal* r, bool settings = true) {
    out->clear();
    for (const Body& b : bodies) {
        for (const Villager* v : b.villagers) {
            auto it = std::find_if(out->begin(), out->end(), [&](const Expanded& e) { return e.villager == v; });
            if (it == out->end()) {
                out->push_back({b.mod, b.name, key_of(b, *v), v, b.styles, patch(b, *v, settings), b.brain});
                continue;
            }
            const std::string& had = it->brain;
            if (had != b.brain) {
                *r = {b.mod, b.name,
                      std::string(v->id) + " fights with the brain \"" + had + "\" of mod " + it->mod + "'s villager combat block already; one villager has one "
                                           "brain in a start (this block asks for \"" + b.brain + "\"); the later mod is refused"};
                return false;
            }
            for (const std::string& s : b.styles)
                if (std::find(it->styles.begin(), it->styles.end(), s) == it->styles.end()) it->styles.push_back(s);
        }
    }
    return true;
}

}  // namespace kc::villagercombat
