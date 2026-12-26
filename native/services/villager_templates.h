// SPDX-License-Identifier: MIT
// Game template identities shared by the combat body collector and animation service.
#pragma once
#include <string_view>

namespace kc::villagercombat {

struct Crafter {
    const char* graph;
    const char* hierarchy;
};
inline constexpr Crafter Alchemist{"877330d5-0233-4d78-8047-ab6c8b7a9c2b", "9db724ff-422e-4468-9eec-9a925c611c29"};
inline constexpr Crafter Barber{"010aecef-a99a-4f9a-ac80-00e5b1dd2484", "dbb5ad22-9995-4520-b9e1-566d7b39f0e4"};
inline constexpr Crafter Bard{"42dda04f-9b53-45e7-b06f-39b2e57c623d", "ce482b0d-dfe0-4dfb-9d5d-90c30e8f0358"};
inline constexpr Crafter Blacksmith{"fe9b5722-e7be-4132-92c7-ad53279a5829", "219c23a2-49ff-4540-861f-c32d031078b9"};
inline constexpr Crafter Carpenter{"47d0ebb2-451b-4e55-bc8d-0824bbddb208", "40ce631e-ffa2-4a89-9bf8-7358c0b20b6c"};
inline constexpr Crafter Farmer{"75d71f93-fa53-4dae-bc1d-6fc665c2cdde", "05075b7c-457a-41f8-8373-0178ed5b0bf3"};
inline constexpr Crafter Hunter{"0022fed6-0380-4125-be31-ba8b5fdcbfcd", "f46c0d0d-2c8c-4189-8893-edb74832529c"};
inline constexpr Crafter cryptKeeper{"7e0ee54f-d486-48bc-85a6-236d8786ca45", "b2833a3d-8fd5-41f9-ad90-0dd83b87d76d"};
struct Villager {
    const char* id;    // creatures registry id: "game:" + the template's name in lower case
    const char* guid;  // the template
    const char* name;  // the template's name
    const Crafter* rig = nullptr;
};
// The first 39 villager templates on graph 402df515 and the player's skeleton 87b29df6 (kiln.creatures' catalog, kind 4).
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
    {"game:npc_workshop_alchemist01", "7456862b-53fe-4b94-8a75-d3079afc9323", "NPC_Workshop_Alchemist01", &Alchemist},
    {"game:npc_workshop_barber01", "f63dc05f-88ed-4f5a-9640-1d19d980bb37", "NPC_Workshop_Barber01", &Barber},
    {"game:npc_workshop_bard01", "23a61977-ae52-443d-ab6f-23826a2cda5a", "NPC_Workshop_Bard01", &Bard},
    {"game:npc_workshop_blacksmith01", "c313f0a8-ed2e-444e-8384-a540f6bbd98e", "NPC_Workshop_Blacksmith01", &Blacksmith},
    {"game:npc_workshop_blacksmith_8k_version2", "09782bbc-9f4c-4df0-b7b4-d3381ad53e44", "NPC_Workshop_Blacksmith_8k_Version2", &Blacksmith},
    {"game:npc_workshop_blacksmith_8k_version3", "cc15eebc-372f-4c02-8179-2b79f425b83f", "NPC_Workshop_Blacksmith_8k_Version3", &Blacksmith},
    {"game:npc_workshop_blacksmith_8k_version4", "03707fe1-845f-4a91-90d5-16e5016fc2a9", "NPC_Workshop_Blacksmith_8k_Version4", &Blacksmith},
    {"game:npc_workshop_blacksmith_8k_version5", "f6785012-13e7-4915-ab4b-a95a636fe9a8", "NPC_Workshop_Blacksmith_8k_Version5", &Blacksmith},
    {"game:npc_workshop_carpenter01", "8045836c-0647-4a0a-9a00-7d299b4599f8", "NPC_Workshop_Carpenter01", &Carpenter},
    {"game:npc_workshop_carpenter_8k_version2", "4e0c8632-d21c-4a11-a4d2-e84c7f31528d", "NPC_Workshop_Carpenter_8k_Version2", &Carpenter},
    {"game:npc_workshop_carpenter_8k_version3", "739ce872-4542-4ef6-8972-cfcd2bcc39f8", "NPC_Workshop_Carpenter_8k_Version3", &Carpenter},
    {"game:npc_workshop_carpenter_8k_version4", "944fc463-c3ef-4631-b49c-2703aa7671c3", "NPC_Workshop_Carpenter_8k_Version4", &Carpenter},
    {"game:npc_workshop_carpenter_8k_version5", "7c3ce31a-41dc-47fa-97a4-16426cae45d3", "NPC_Workshop_Carpenter_8k_Version5", &Carpenter},
    {"game:npc_workshop_farmer01", "1b533365-f465-42e0-a51f-7d66e9cf3659", "NPC_Workshop_Farmer01", &Farmer},
    {"game:npc_workshop_hunter01", "a6db3870-a426-494e-a203-64789389e7d7", "NPC_Workshop_Hunter01", &Hunter},
    {"game:npc_workshop_cryptkeeper01", "b61da3e5-b8f2-4933-84f8-48e7ecfcba39", "NPC_Workshop_cryptKeeper01", &cryptKeeper},
    {"game:_deprecated_npc_workshop_alchemist_knowledgetest", "65b59a27-1c1f-42f1-998b-b27c79ac281d", "_DEPRECATED_NPC_Workshop_Alchemist_knowledgeTest", &Alchemist},
    {"game:_deprecated_npc_workshop_blacksmith_8k", "b991d804-31c0-4ca8-afc8-e155265ed596", "_DEPRECATED_NPC_Workshop_Blacksmith_8k", &Blacksmith},
    {"game:_deprecated_npc_workshop_carpenter_8k", "5c23593b-6d51-4b53-9d5b-40dc8fa33e64", "_DEPRECATED_NPC_Workshop_Carpenter_8k", &Carpenter},
};

// Same list as the managed body read. A clone names its base by GUID in the second column.
inline bool requested(std::string_view outcome, const Villager& v) {
    const size_t prefix = outcome.find(": ");
    if (prefix == outcome.npos) return false;
    outcome.remove_prefix(prefix + 2);
    while (!outcome.empty()) {
        const auto next = outcome.find(", ");
        const auto entry = outcome.substr(0, next);
        const auto slash = entry.find('/');
        if (slash == entry.npos ? entry == v.id : entry.substr(slash + 1, entry.find('/', slash + 1) - slash - 1) == v.guid) return true;
        if (next == outcome.npos) break;
        outcome.remove_prefix(next + 2);
    }
    return false;
}

}  // namespace kc::villagercombat
