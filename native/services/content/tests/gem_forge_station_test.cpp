// SPDX-License-Identifier: MIT
// The station "gem-forge" (gem_forge_station.h): what newcontent.cpp's define keeps of such a recipe, and that every other
// recipe stays exactly as it was given.
#include "../gem_forge_station.h"

#include <cstdint>
#include <cstdio>
#include <cstring>

#include "nlohmann/json.hpp"

static int fails = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
            ++fails;                                                \
        }                                                           \
    } while (0)

using json = nlohmann::json;
namespace gf = kc::gem_forge;

int main() {
    std::string err;
    // any other recipe: not a byte changes
    for (const char* text : {R"({"station":"hand"})", R"({"station":"0x4da88f73","menu":"0x1"})", R"({"base":"Craft_Planks"})",
                             R"({"station":"workshop:00000000-0000-4000-8000-000000000001","stationItem":"X"})",
                             R"({"station":"gem-forge-two"})", R"({"station":7})"}) {
        json j = json::parse(text);
        CHECK(gf::lower(j, &err) && err.empty());
        CHECK(j == json::parse(text));
    }
    // the forge: the shared workshop, the Workbench's tabs, the game's Gem Forge for the title; the rest is kept
    for (const char* name : {"gem-forge", "Gem-Forge"}) {
        json j = {{"station", name}, {"name", "Fx"}, {"menuGroup", "0x4da88f73/8c91ca52-be38-468c-ae74-bc6a5ffab28e"}};
        CHECK(gf::lower(j, &err));
        CHECK(j["station"] == gf::kWorkshop && j["menu"] == "0x4da88f73" && j["stationItem"] == "_Prop_T7_Player_GemForge");
        CHECK(j["name"] == "Fx" && j["menuGroup"].is_string() && j.size() == 5);
        // what is sent to a player's game is defined there again as it stands
        const json sent = j;
        CHECK(gf::lower(j, &err) && j == sent);
    }
    // the keys that belong to the shared workshop
    for (const char* k : {"menu", "stationItem", "npcWorkshop", "workshopNameTag"}) {
        json j = {{"station", "gem-forge"}, {k, "0x1"}};
        err.clear();
        CHECK(!gf::lower(j, &err));
        CHECK(err.find(k) != std::string::npos && err.find("gem-forge") != std::string::npos);
        CHECK(j["station"] == "gem-forge");
    }
    std::printf("gem_forge_station_test: %d failures\n", fails);
    return fails ? 1 : 0;
}
