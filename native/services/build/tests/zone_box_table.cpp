// SPDX-License-Identifier: MIT
// kiln.gameplay's zone table for zone_box_test.cpp: zones.cpp itself, with gameplay.cpp's two table entries.
#include "../../gameplay/zones.cpp"

#include "zone_box_table.h"

namespace kg {
void logf(int, const char*, ...) {}
bool hooks_denies(uint32_t, KilnOwner) { return true; }
bool build_request(KilnOwner) { return true; }
bool build_installed() { return true; }
std::string build_reason() { return ""; }
}  // namespace kg

namespace zt {

long points = 0, spheres = 0;
void reset_calls() { points = spheres = 0; }

namespace {

KilnResult KILN_CALL list(uint32_t, KilnPlayer* out, uint32_t cap, uint32_t* n) {
    *n = 2;
    if (cap < 2) return KILN_ERR_BUFFER_TOO_SMALL;
    out[0] = KilnPlayer{};
    out[0].entity = kOwner, out[0].steam_id = kOwnerSteam;
    out[1] = KilnPlayer{};
    out[1].entity = kVisitor, out[1].steam_id = kVisitorSteam;
    return KILN_OK;
}

// gameplay.cpp's t_zone_denies and t_zone_denies_sphere
bool KILN_CALL t_zone_denies(KilnEntity player, KilnVec3 pos, uint32_t action, uint32_t* out_zone) {
    ++points;
    return kg::zone_denies(player, pos, action, out_zone);
}
bool KILN_CALL t_zone_denies_sphere(KilnEntity player, KilnVec3 center, double radius, uint32_t action, uint32_t* out_zone) {
    ++spheres;
    const uint32_t z = kg::zone_check_sphere(player, center, radius, action);
    if (out_zone) *out_zone = z == kg::kZoneUndecided ? 0 : z;
    return z != 0;
}

std::vector<uint32_t> g_added;

}  // namespace

const KilnGameplayApi* table(bool sphere) {
    static KilnGameplayApi api{};
    static KilnPlayersApi players{};
    players.list = &list;
    kg::zones_set_players_service(&players);
    api = {};
    api.header.size = sphere ? sizeof api : offsetof(KilnGameplayApi, zone_denies_sphere);
    api.zone_denies = &t_zone_denies;
    api.zone_denies_sphere = &t_zone_denies_sphere;  // past the header's size on an older table: must not be read
    return &api;
}

uint32_t add(const KilnGameplayZone& zone) {
    uint32_t id = 0;
    if (kg::zone_add(7, &zone, &id) != KILN_OK) return 0;
    g_added.push_back(id);
    kg::zones_refresh();
    return id;
}

void clear() {
    for (uint32_t id : g_added) kg::zone_remove(id);
    g_added.clear();
    kg::zones_refresh();
    kg::zones_retire();
}

}  // namespace zt
