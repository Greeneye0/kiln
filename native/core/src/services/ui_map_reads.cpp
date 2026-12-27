// SPDX-License-Identifier: MIT
// gate: binder localMap (the game's world map as this client draws it: its marker filters and player arrows, client-owned
// kind localMap, schema/registry/localMap.json; DESIGN 8.1 G15)
// kiln.map since 1.0 (kiln#453 point 8; abi/services/kiln_map.h "map.filters"): the map's marker filters and the player
// arrows it draws, read when a mod asks and never by themselves. Nothing is hooked and nothing of the game is changed:
// the filters are the fixed table in the client's UI data; the arrows are built by the game's own markers/MapPlayers, as
// its map draw does each frame, into a list of Kiln's.
// Evidence: sigdb/symbols/client.d/map-reads.json (static only), docs/re/map.md section 17.
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <string>

#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {

constexpr const char* kFiltersRow = "map.filters";
constexpr const char* kPlayersRow = "map.players";

struct ReadSites {
    int64_t count = 0, list = 0, on = 0;
    uintptr_t players = 0;
};
ReadSites g_rs;  // map_reads_plan's (inst_mu)
std::atomic<bool> g_filters_on{false}, g_players_on{false};

// markers/MapPlayers' row and list (sigdb @map/Players.row pins the row's size and stores).
struct ArrowRow {
    uint8_t own;
    uint8_t pad0[7];
    int64_t pos[3];      // 32.32 fixed point, y up; 0 beside a marker
    float metres[4];     // x, y up, z: where the map draws it
    float offset[2];     // beside a marker, UI units
    uint8_t at_marker;
    uint8_t pad1[7];
};
// kiln-game-value: kept: sigdb @map/Players.row pins the row's size and stores on each build; without it map.players is off
static_assert(sizeof(ArrowRow) == 0x40 && offsetof(ArrowRow, pos) == 8 && offsetof(ArrowRow, metres) == 0x20 &&
              offsetof(ArrowRow, offset) == 0x30 && offsetof(ArrowRow, at_marker) == 0x38);
struct ArrowList {
    ArrowRow* rows;
    uint64_t count, capacity;
    bool (*grow)(ArrowList*, int64_t want, void*);  // the game asks when the list is full; false: the row is left out
};
bool no_more(ArrowList*, int64_t, void*) { return false; }

bool row_ok(const char* row) {
    std::string q;
    const bool ok = env().row_available && env().row_available(row) && env().qualified && env().qualified(row, &q);
    if (!ok) logf(KILN_LOG_INFO, "kiln.map: %s is off (%s)", row, q.empty() ? "it did not resolve on this build" : q.c_str());
    return ok;
}

KilnResult ready(const std::atomic<bool>& on) {
    if (!env().client_side || !env().client_side() || !map_native_ensure() || !on.load(std::memory_order_acquire))
        return KILN_ERR_UNAVAILABLE;
    return map_ui_thread() ? KILN_OK : KILN_ERR_WRONG_THREAD;
}

}  // namespace

// plan_map (inst_mu; nothing patched, now or later).
void map_reads_plan() {
    ReadSites s;
    g_filters_on = row_ok(kFiltersRow) && env().constant("map/filters.count", &s.count) &&
                   env().constant("map/filters.list", &s.list) && env().constant("map/filter.on", &s.on) && s.list > 0 &&
                   s.count == s.list + static_cast<int64_t>(KILN_MAP_FILTERS * sizeof(KilnMapFilter)) &&
                   s.on == static_cast<int64_t>(offsetof(KilnMapFilter, on));
    g_players_on = row_ok(kPlayersRow) && sig_symbol("markers/MapPlayers", &s.players) && env().call_game;
    g_rs = s;
}

void map_reads_reset_for_tests() {
    g_filters_on = g_players_on = false;
    g_rs = ReadSites{};
}

KilnResult KILN_CALL map_filters(KilnMapFilter* out, uint32_t cap, uint32_t* count) {
    try {
        if (count) *count = 0;
        if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
        if (const KilnResult rc = ready(g_filters_on); rc != KILN_OK) return rc;
        const uintptr_t play = map_play_data();
        std::array<KilnMapFilter, KILN_MAP_FILTERS> rows{};
        uint8_t n = 0;
        if (!play || !game_read(play + static_cast<uintptr_t>(g_rs.count), &n) || n > KILN_MAP_FILTERS ||
            !game_read(play + static_cast<uintptr_t>(g_rs.list), &rows))
            return KILN_ERR_NOT_FOUND;
        *count = n;
        for (uint32_t i = 0; i < std::min<uint32_t>(n, cap); ++i) {
            out[i] = rows[i];
            out[i].on = rows[i].on ? 1 : 0;
            out[i].reserved = 0;
        }
        return cap < n ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL map_players(KilnMapPlayer* out, uint32_t cap, uint32_t* count) {
    try {
        if (count) *count = 0;
        if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
        if (const KilnResult rc = ready(g_players_on); rc != KILN_OK) return rc;
        if (!map_play_data()) return KILN_ERR_NOT_FOUND;
        // the UI thread only: one buffer is enough, and the game's list holds no more than it is given
        alignas(16) static ArrowRow rows[KILN_MAP_PLAYERS];
        alignas(16) ArrowList list{rows, 0, KILN_MAP_PLAYERS, &no_more};
        uint64_t rax = 0;
        if (!env().call_game(g_rs.players, reinterpret_cast<uintptr_t>(&list), 0, &rax)) {
            g_players_on = false;
            logf(KILN_LOG_ERROR, "kiln.map: the game's list of player arrows faulted: map.players is off for this session");
            if (env().row_off) env().row_off(kPlayersRow, "building the world map's player arrows faulted (kiln.log)");
            return KILN_ERR_UNAVAILABLE;
        }
        uint32_t n = 0;
        for (uint64_t i = 0; i < std::min<uint64_t>(list.count, KILN_MAP_PLAYERS); ++i) {
            const ArrowRow& a = rows[i];
            KilnMapPlayer p{};
            if (a.own) p.flags |= KILN_MAP_PLAYER_OWN;
            if (a.at_marker) {
                p.flags |= KILN_MAP_PLAYER_AT_MARKER;
                p.offset_x = a.offset[0];
                p.offset_y = a.offset[1];
            }
            p.x = a.metres[0], p.y = a.metres[1], p.z = a.metres[2];  // what the draw uses; a marker's row has no other
            if (!std::isfinite(p.x) || !std::isfinite(p.y) || !std::isfinite(p.z)) continue;
            if (n < cap) out[n] = p;
            ++n;
        }
        *count = n;
        return cap < n ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

}  // namespace kiln::uivalues
