// SPDX-License-Identifier: MIT
// kiln.gameplay's zone table for zone_box_test.cpp: zones.cpp itself, with gameplay.cpp's box table entry.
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

long calls = 0;
uint32_t looked = 0, pieces = 0, tests = 0;
bool found = false;
KilnVec3 asked_lo{}, asked_hi{}, at{};
void reset_calls() { calls = 0; }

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

// gameplay.cpp's t_zone_box
uint32_t KILN_CALL t_zone_box(KilnEntity actor, KilnVec3 lo, KilnVec3 hi, uint32_t actions) {
    kg::ZoneBoxWork work;
    const uint32_t zone = kg::zone_box_check(actor, lo, hi, actions, &work);
    ++calls;
    looked = work.zones, pieces = work.pieces, tests = work.tests, found = work.found, at = work.at;
    asked_lo = lo, asked_hi = hi;
    return zone;
}

std::vector<uint32_t> g_added;

}  // namespace

const KilnZoneBoxApi* table() {
    static KilnPlayersApi players{};
    players.list = &list;
    kg::zones_set_players_service(&players);
    static const KilnZoneBoxApi api{{sizeof(KilnZoneBoxApi), KILN_ZONE_BOX_VERSION}, &t_zone_box};
    return &api;
}

uint32_t zone_at(KilnEntity player, KilnVec3 p, uint32_t action) {
    uint32_t zone = 0;
    return kg::zone_denies(player, p, action, &zone) ? zone : 0;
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
