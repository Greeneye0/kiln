// SPDX-License-Identifier: MIT
// Exercises the production rule publication, ABI input, Shroud floor and ray guard without a game or Windows.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"

#include <cstdlib>
#include <limits>
#include <thread>

namespace {
int failures = 0;
void check(bool ok, const char* text) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", text);
    if (!ok) ++failures;
}
bool same(const KilnRulesPlayer& a, const KilnRulesPlayer& b) { return std::memcmp(&a, &b, sizeof a) == 0; }
}

int main() {
    check(offsetof(KilnRulesPlayer, fall_speed) == 68 && offsetof(KilnRulesPlayer, active_altar_placement) == 72,
          "ABI appends scoped placement after the earlier 72-byte layout");
    check(offsetof(KilnRulesPlayer, air_jumps) == 100 && offsetof(KilnRulesPlayer, air_jump_speed) == 104 &&
              offsetof(KilnRulesPlayer, updrafts) == 108 && offsetof(KilnRulesPlayer, glide_min_speed) == 112 &&
              offsetof(KilnRulesPlayer, glide_dive_thrust) == 116 && offsetof(KilnRulesPlayer, glide_dive_max) == 120 &&
              offsetof(KilnRulesPlayer, glide_pull_up) == 124 && offsetof(KilnRulesPlayer, glide_turn) == 128 &&
              offsetof(KilnRulesPlayer, glide_options) == 132 && offsetof(KilnRulesPlayer, glide_turn_back) == 136 &&
              sizeof(KilnRulesPlayer) == 140,
          "ABI appends the jumps in the air, their speed, the updrafts and the glide's shape/turn after the 100-byte layout (1.0)");
    check(offsetof(KilnRulesPlayer, dig_radius) == 76 &&
              offsetof(KilnRulesPlayer, rake_radius) == 80 && offsetof(KilnRulesPlayer, overgrowth_radius) == 84 &&
              offsetof(KilnRulesPlayer, decay_radius) == 88,
          "ABI appends the four tool radius factors after the 76-byte layout (0.2.0-dev.32.16)");
    check(offsetof(KilnRulesPlayer, flight_vertical_speed) == 92 && offsetof(KilnRulesPlayer, flight_vertical_sprint) == 96,
          "ABI appends the flight's vertical speed and sprint factor after the 92-byte layout (0.2.0-dev.33.23)");
    check(sizeof(KilnRulesStatus) == 288 && offsetof(KilnRulesStatus, tools_scaled) == 256 &&
              offsetof(KilnRulesStatus, tools_skipped) == 264 && offsetof(KilnRulesStatus, mine_any) == 272 &&
              offsetof(KilnRulesStatus, hooks2) == 280,
          "the status appends the tool tuning counters after the 256-byte layout, hooks2 after the 280-byte one");
    check(KILN_RULES_MINE_ANY == 0x400000u && KILN_RULES_HOOK_TOOL_RADIUS == 0x4000000u && KILN_RULES_HOOK_MINE_ANY == 0x8000000u,
          "the tool tuning flag and hook bits take the next free bits");
    {  // since 0.2.0-dev.32.17: two lanes took 0x4000000 (LANDING, TOOL_RADIUS); every status hook bit is its own
        const uint32_t hooks[] = {KILN_RULES_HOOK_FLY, KILN_RULES_HOOK_CURSOR, KILN_RULES_HOOK_COSTS, KILN_RULES_HOOK_DIG,
            KILN_RULES_HOOK_ZONE, KILN_RULES_HOOK_SHROUD, KILN_RULES_HOOK_GLIDE, KILN_RULES_HOOK_MAP, KILN_RULES_HOOK_CRAFT,
            KILN_RULES_HOOK_CRAFT_UI, KILN_RULES_HOOK_CONSUME, KILN_RULES_HOOK_CONSUME_BUFF, KILN_RULES_HOOK_FLIGHT,
            KILN_RULES_HOOK_GLIDE_STEER, KILN_RULES_HOOK_NOCLIP, KILN_RULES_HOOK_PAYMENT, KILN_RULES_HOOK_CURSOR_OCCUPIED,
            KILN_RULES_HOOK_CURSOR_REPORTED, KILN_RULES_HOOK_PLAYER_COMPASS, KILN_RULES_HOOK_PLAYER_NAMEPLATE,
            KILN_RULES_HOOK_PLAYER_NEAR, KILN_RULES_HOOK_PLAYER_NEAR_EXTRA, KILN_RULES_HOOK_ACTIVE_ALTAR_PLACEMENT,
            KILN_RULES_HOOK_ACTIVE_ALTAR_REMOVAL, KILN_RULES_HOOK_NO_GLIDER, KILN_RULES_HOOK_FALL_SPEED,
            KILN_RULES_HOOK_TOOL_RADIUS, KILN_RULES_HOOK_MINE_ANY, KILN_RULES_HOOK_LANDING, KILN_RULES_HOOK_FLIGHT_KEY};
        uint32_t seen = 0;
        bool own = true;
        for (uint32_t h : hooks) {
            own = own && h != 0 && (h & (h - 1)) == 0 && (seen & h) == 0;
            seen |= h;
        }
        check(own && KILN_RULES_HOOK_LANDING == 0x10000000u,
              "every KilnRulesStatus.hooks bit is one bit of its own (the landing read takes 0x10000000)");
    }
    {  // since 0.2.0-dev.32.37: the flight key's two flag bits and its hook bit take the next free bits
        const uint32_t flags[] = {KILN_RULES_FLY_ANYWHERE, KILN_RULES_BUILD_OUTSIDE_BASES, KILN_RULES_IGNORE_NO_BUILD_ZONES,
            KILN_RULES_IGNORE_ENEMIES, KILN_RULES_IGNORE_SHROUD, KILN_RULES_IGNORE_BASE_PERMISSIONS, KILN_RULES_SHROUD_FREEZE,
            KILN_RULES_GLIDE_UNLIMITED, KILN_RULES_GLIDE_BOOST, KILN_RULES_FREE_CRAFTING, KILN_RULES_KEEP_CONSUMABLES,
            KILN_RULES_CHARACTER_FLIGHT, KILN_RULES_FLIGHT_BASE_ONLY, KILN_RULES_GLIDE_STEER, KILN_RULES_NOCLIP,
            KILN_RULES_IGNORE_TOO_FAR, KILN_RULES_IGNORE_OCCUPIED, KILN_RULES_IGNORE_SURFACE_ANGLE,
            KILN_RULES_IGNORE_TERRAIN_MATERIAL, KILN_RULES_IGNORE_WATER, KILN_RULES_NO_GLIDER,
            KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL, KILN_RULES_MINE_ANY, KILN_RULES_GLIDE_STRENGTH, KILN_RULES_FLIGHT_KEY,
            KILN_RULES_FLIGHT_ON, KILN_RULES_AIR_JUMPS};
        uint32_t seen = 0;
        bool own = true;
        for (uint32_t f : flags) {
            own = own && f != 0 && (f & (f - 1)) == 0 && (seen & f) == 0;
            seen |= f;
        }
        check(own && KILN_RULES_FLIGHT_KEY == 0x1000000u && KILN_RULES_FLIGHT_ON == 0x2000000u &&
                  KILN_RULES_HOOK_FLIGHT_KEY == 0x20000000u,
              "every KilnRulesPlayer.flags bit is one bit of its own (the flight key takes 0x1000000 and 0x2000000)");
    }
    KilnRulesPlayer input = kDefault, out;
    input.size = 24;
    input.glide_sink = 0;
    input.glide_climb = 99;
    check(read_in(&input, &out) && out.glide_sink == 1 && out.glide_climb == 0, "v1 ABI input keeps all new defaults");
    input.size = 48;
    check(read_in(&input, &out) && out.glide_sink == 0 && out.glide_climb == 0, "48-byte ABI input keeps climb default");
    input.glide_steer_limit = 60;
    check(read_in(&input, &out) && out.glide_steer_limit == 0, "48-byte ABI input has no steering limit");
    input.size = 56;
    input.flags = KILN_RULES_GLIDE_STEER;
    check(read_in(&input, &out) && out.glide_steer_limit == 60 && out.flags == KILN_RULES_GLIDE_STEER,
          "56-byte ABI input keeps the steering limit (the former reserved field)");
    input.size = 23;
    check(!read_in(&input, &out), "undersized ABI input refused");
    {  // since 0.2.0-dev.32.12: fall_speed (72 bytes); an older caller keeps the game's fall (1), not 0
        KilnRulesPlayer older = kDefault;
        older.fall_speed = 0;
        older.size = 68;
        check(read_in(&older, &out) && out.fall_speed == 1 && out.size == sizeof out, "68-byte ABI input keeps the game's fall speed");
        older.size = 24;
        check(read_in(&older, &out) && out.fall_speed == 1, "v1 ABI input keeps the game's fall speed");
        older.size = 72;
        older.fall_speed = 0.5f;
        check(read_in(&older, &out) && out.fall_speed == 0.5f, "72-byte ABI input carries the fall speed");
        check(is_default(kDefault) && kDefault.fall_speed == 1, "the default rules fall at the game's speed");
        auto f = kDefault;
        f.fall_speed = 0.5f;
        check(!is_default(f), "a fall speed other than 1 is a rule (the snapshot is not the defaults)");
        f.flags = KILN_RULES_NO_GLIDER;
        f.fall_speed = 1;
        check(!is_default(f), "NoGlider alone is a rule");
        const float given[] = {NAN, INFINITY, -1.0f, 0.0f, 0.25f, 50.0f};
        const float kept[] = {1.0f, 1.0f, 1.0f, 0.0f, 0.25f, 10.0f};
        bool all = true;
        for (int i = 0; i < 6; ++i) {
            f.fall_speed = given[i];
            store(g_local, &f);
            load(g_local, &out);
            all = all && out.fall_speed == kept[i];
        }
        check(all, "the fall speed is held natively: not finite or negative = the game's (1), at most 10, 0 = no falling");
        store(g_local, nullptr);
    }
    {  // since 0.2.0-dev.32.16: the tool radius factors (92 bytes) and MINE_ANY; an older caller keeps the game's radii
        KilnRulesPlayer older = kDefault;
        older.dig_radius = older.rake_radius = older.overgrowth_radius = older.decay_radius = 0;
        for (uint32_t size : {24u, 72u, 76u, 79u, 83u, 87u, 91u}) {
            older.size = size;
            const bool ok = read_in(&older, &out);
            const bool kept = out.dig_radius == (size >= 80 ? 0.0f : 1.0f) && out.rake_radius == (size >= 84 ? 0.0f : 1.0f) &&
                              out.overgrowth_radius == (size >= 88 ? 0.0f : 1.0f) && out.decay_radius == 1.0f;
            check(ok && kept, "an ABI input without a whole radius field keeps the game's radius (1)");
        }
        check(is_default(kDefault) && kDefault.dig_radius == 1 && kDefault.rake_radius == 1 && kDefault.overgrowth_radius == 1 &&
                  kDefault.decay_radius == 1,
              "the default rules use the game's radii");
        auto t = kDefault;
        t.rake_radius = 2;
        check(!is_default(t), "a radius other than 1 is a rule");
        t = kDefault;
        t.flags = KILN_RULES_MINE_ANY;
        check(!is_default(t), "MINE_ANY alone is a rule");
        const float given[] = {NAN, INFINITY, -1.0f, 0.0f, 0.1f, 2.5f, 9.0f};
        const float kept[] = {1.0f, 1.0f, 1.0f, 1.0f, 0.25f, 2.5f, 4.0f};
        bool all = true;
        for (int i = 0; i < 7; ++i) {
            t = kDefault;
            t.dig_radius = t.rake_radius = t.overgrowth_radius = t.decay_radius = given[i];
            store(g_players[5], &t);
            load(g_players[5], &out);
            all = all && out.dig_radius == kept[i] && out.rake_radius == kept[i] && out.overgrowth_radius == kept[i] &&
                  out.decay_radius == kept[i];
        }
        check(all, "the radii are held natively: not finite or not above 0 = the game's (1), else 0.25..4");
        check(kiln_rules_bridge::any_tool_radius(), "a live radius rule is seen lock-free");
        store(g_players[5], nullptr);
        check(!kiln_rules_bridge::any_tool_radius(), "and forgotten when the rule ends");
        t = kDefault;
        t.decay_radius = 3;
        store(g_players[6], &t);
        store(g_players[6], &t);  // the same rule again does not count twice
        t.decay_radius = 1;
        store(g_players[6], &t);
        check(!kiln_rules_bridge::any_tool_radius(), "the live count follows changes, not stores");
    }
    {  // since 0.2.0-dev.33.23: the flight's vertical speed and sprint factor (100 bytes); an older caller keeps 8 m/s, x2.5
        KilnRulesPlayer older = kDefault;
        older.flight_vertical_speed = older.flight_vertical_sprint = 0;
        bool kept = true;
        for (uint32_t size : {24u, 72u, 92u, 95u, 96u, 99u}) {
            older.size = size;
            kept = kept && read_in(&older, &out) && out.size == sizeof out &&
                   out.flight_vertical_speed == (size >= 96 ? 0.0f : flight_math::kClimb) &&
                   out.flight_vertical_sprint == flight_math::kFast;
        }
        check(kept, "an ABI input without a whole vertical speed field keeps 8 m/s and x2.5 (a whole one carries 0)");
        older.size = 100;
        older.flight_vertical_speed = 3, older.flight_vertical_sprint = 2;
        check(read_in(&older, &out) && out.flight_vertical_speed == 3 && out.flight_vertical_sprint == 2,
              "the 100-byte ABI input carries both values");
        check(is_default(kDefault) && kDefault.flight_vertical_speed == 8 && kDefault.flight_vertical_sprint == 2.5f,
              "the default rules fly up and down at 8 m/s, x2.5 with sprint (the speeds before the fields)");
        auto v = kDefault;
        v.flight_vertical_speed = 3;
        check(!is_default(v), "a vertical speed other than 8 is a rule");
        v = kDefault;
        v.flight_vertical_sprint = 1;
        check(!is_default(v), "a sprint factor other than 2.5 is a rule");
        const float given[] = {NAN, INFINITY, -INFINITY, -1.0f, -0.0f, 0.0f, 3.0f, 1e30f, std::numeric_limits<float>::max()};
        const float speed[] = {8.0f, 8.0f, 8.0f, 8.0f, 0.0f, 0.0f, 3.0f, 1e30f, std::numeric_limits<float>::max()};
        const float fast[] = {2.5f, 2.5f, 2.5f, 2.5f, 0.0f, 0.0f, 3.0f, 1e30f, std::numeric_limits<float>::max()};
        bool all = true;
        for (int i = 0; i < 9; ++i) {
            v = kDefault;
            v.flags = KILN_RULES_CHARACTER_FLIGHT;
            v.flight_vertical_speed = v.flight_vertical_sprint = given[i];
            store(g_players[7], &v);
            load(g_players[7], &out);
            all = all && out.flight_vertical_speed == speed[i] && out.flight_vertical_sprint == fast[i];
            store(g_local, &v);
            load(g_local, &out);
            all = all && out.flight_vertical_speed == speed[i] && out.flight_vertical_sprint == fast[i];
        }
        check(all, "the speeds are held natively: not finite or negative = 8 m/s (x2.5), 0 stays 0, no upper bound");
        store(g_players[7], nullptr);
        store(g_local, nullptr);
        v = kDefault;
        v.flight_vertical_speed = 3;  // set() reads in, then stores; get() reads the player's snapshot back
        KilnRulesPlayer got{};
        check(read_in(&v, &out) && (store(g_players[9], &out), player_rules(9, &got)) && got.flight_vertical_speed == 3 &&
                  got.flight_vertical_sprint == 2.5f,
              "a player's vertical speed reads back as set, the sprint factor as the default");
        store(g_players[9], nullptr);
        check(!player_rules(9, &got) && got.flight_vertical_speed == 8 && got.flight_vertical_sprint == 2.5f,
              "a player without rules reads 8 m/s and x2.5");
    }
    {  // since 1.0: jumps in the air and the speed of one from a fall (108 bytes); an older caller keeps the game's rule
        KilnRulesPlayer older = kDefault;
        older.flags = KILN_RULES_AIR_JUMPS;  // a flag without the fields: no jumps in the air at all
        older.air_jumps = 7, older.air_jump_speed = 9;
        bool kept = true;
        for (uint32_t size : {24u, 92u, 100u, 103u}) {
            older.size = size;
            kept = kept && read_in(&older, &out) && out.size == sizeof out && out.air_jumps == 0 && out.air_jump_speed == 0.0f;
        }
        check(kept, "an ABI input without the whole fields carries no jumps and no speed");
        older.size = 104;
        check(read_in(&older, &out) && out.air_jumps == 7 && out.air_jump_speed == 0.0f, "104 bytes carry the count alone");
        older.size = 108;
        check(read_in(&older, &out) && out.air_jumps == 7 && out.air_jump_speed == 9.0f, "108 bytes carry both");
        check(is_default(kDefault) && kDefault.air_jumps == 0 && kDefault.air_jump_speed == 0.0f,
              "the default rules leave the game's double jump");
        auto v = kDefault;
        v.flags = KILN_RULES_AIR_JUMPS;
        check(!is_default(v), "no jumps in the air at all is a rule (the flag with a count of 0)");
        v = kDefault;
        v.air_jump_speed = 6;
        check(!is_default(v), "a speed for a jump from a fall is a rule");
        v = kDefault;
        v.air_jumps = 3;  // without the flag the count means nothing
        store(g_players[7], &v);
        check(!load(g_players[7], &out) || out.air_jumps == 0, "a count without its flag is not kept");
        check(!kiln_rules_bridge::any_air(), "and places no hook");
        const float given[] = {NAN, INFINITY, -INFINITY, -1.0f, -0.0f, 0.0f, 6.0f, 1e30f};
        const float speed[] = {0, 0, 0, 0, 0, 0, 6.0f, 1e30f};
        bool all = true;
        for (int i = 0; i < 8; ++i) {
            v = kDefault;
            v.flags = KILN_RULES_AIR_JUMPS;
            v.air_jumps = 1000000;  // no upper bound here; air_math reads a high count as "never runs out"
            v.air_jump_speed = given[i];
            store(g_players[7], &v);
            all = all && load(g_players[7], &out) && out.air_jumps == 1000000 && out.air_jump_speed == speed[i];
        }
        check(all, "the speed is held natively: not finite or not above 0 = the game's own; no upper bound on either");
        check(kiln_rules_bridge::any_air(), "a live rule is seen lock-free");
        store(g_players[7], &v);  // the same rule again does not count twice
        v = kDefault;
        v.air_jump_speed = 6;  // the speed alone keeps the hooks
        store(g_players[7], &v);
        check(kiln_rules_bridge::any_air(), "a speed alone is live too");
        store(g_players[7], nullptr);
        check(!kiln_rules_bridge::any_air(), "and both are forgotten when the rule ends");

        kiln_rules_store::Store st;
        KilnRulesPlayer managed = kDefault, one = kDefault, two = kDefault, before{}, after{};
        managed.flags = KILN_RULES_AIR_JUMPS, managed.air_jumps = 2, managed.air_jump_speed = 4;
        one.flags = KILN_RULES_AIR_JUMPS, one.air_jumps = 5;
        two.flags = KILN_RULES_AIR_JUMPS, two.air_jumps = 1, two.air_jump_speed = 7;
        const uint32_t all_hooks = 0xFFFFFFFFu;
        auto snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, all_hooks);
        check(snap.air_jumps == 2 && snap.air_jump_speed == 4, "layers: the managed layer alone");
        st.set_native(10, 1, &one, all_hooks, &before, &after);
        st.set_native(20, 1, &two, all_hooks, &before, &after);
        check(after.air_jumps == 5 && after.air_jump_speed == 7, "layers: the most jumps and the fastest jump win");
        const KilnRulesExternal ext = st.get_external(1);
        check((ext.native_extra_mask & (KILN_RULES_EXT_AIR_JUMPS | KILN_RULES_EXT_AIR_JUMP_SPEED)) ==
                      (KILN_RULES_EXT_AIR_JUMPS | KILN_RULES_EXT_AIR_JUMP_SPEED) &&
                  ext.values.air_jumps == 5 && ext.values.air_jump_speed == 7,
              "layers: get_external reports the native layers' jumps");
        snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL & ~KILN_RULES_CLIENT_AIR_JUMPS, all_hooks);
        check(!(snap.flags & KILN_RULES_AIR_JUMPS) && snap.air_jumps == 0 && snap.air_jump_speed == 0,
              "a player whose game can't predict it gets the game's own double jump");
        snap = st.set_managed(1, &managed, 0u, all_hooks);
        check(!(snap.flags & KILN_RULES_AIR_JUMPS) && snap.air_jump_speed == 0, "a player without Kiln the same");
        KilnRulesPlayer none = kDefault;
        none.flags = KILN_RULES_AIR_JUMPS;
        kiln_rules_store::Store st2;
        snap = st2.set_managed(1, &none, KILN_RULES_CLIENT_ALL, all_hooks);
        check((snap.flags & KILN_RULES_AIR_JUMPS) && snap.air_jumps == 0, "layers: zero jumps alone stays a rule");
        st2.set_native(10, 1, &one, all_hooks, &before, &after);
        check(after.air_jumps == 5, "layers: another owner's higher count wins over zero");
    }
    {  // since 1.0 (140 bytes): the glider's turn factors (plain and while Back is held) and options (GlideTurn, with or without GlideSteer)
        KilnRulesPlayer older = kDefault;
        older.glide_turn = 2, older.glide_options = KILN_RULES_GLIDE_DIVE_ON_HELD | KILN_RULES_GLIDE_TURN_BACK_SET;
        older.glide_turn_back = 4;
        older.size = 128;
        check(read_in(&older, &out) && out.glide_turn == 0 && out.glide_options == 0 && out.glide_turn_back == 0,
              "128 bytes carry no turn, no options, and no back factor");
        older.size = 132;
        check(read_in(&older, &out) && out.glide_turn == 2 && out.glide_options == 0 && out.glide_turn_back == 0,
              "132 bytes carry the turn alone");
        older.size = 136;
        check(read_in(&older, &out) && out.glide_turn == 2 && out.glide_options == KILN_RULES_GLIDE_DIVE_ON_HELD &&
                  out.glide_turn_back == 0,
              "136 bytes carry turn and options, clearing back factor and its bit");
        older.size = sizeof older;
        check(read_in(&older, &out) && out.glide_turn == 2 &&
                  out.glide_options == (KILN_RULES_GLIDE_DIVE_ON_HELD | KILN_RULES_GLIDE_TURN_BACK_SET) &&
                  out.glide_turn_back == 4,
              "140 bytes carry all three");

        KilnRulesPlayer v = kDefault;
        v.glide_turn = NAN, v.glide_turn_back = INFINITY, v.glide_options = 0xFFFFFFFFu;
        store(g_local, &v);
        load(g_local, &out);
        check(out.glide_turn == 0 && out.glide_turn_back == 0 &&
                  out.glide_options == (KILN_RULES_GLIDE_DIVE_ON_HELD | KILN_RULES_GLIDE_PULL_UP_SET),
              "non-finite turn factors are none; unknown option bits are dropped");
        check(!kiln_rules_bridge::any_glide_turn() && kiln_rules_bridge::any_glide_dive(), "only what is asked for is live");
        v.glide_turn = 1.0f, v.glide_turn_back = 1.0f, v.glide_options = 0;
        store(g_local, &v);
        check(!kiln_rules_bridge::any_glide_turn() && !kiln_rules_bridge::any_glide_dive(), "factors of 1 are the game's: not live");
        v.glide_turn = 100000.0f, v.glide_turn_back = 0.0f;
        store(g_local, &v);
        load(g_local, &out);
        check(out.glide_turn == 100000.0f && kiln_rules_bridge::any_glide_turn(), "a large factor is taken as it is");
        v.glide_turn = 0.0f, v.glide_turn_back = 0.0f, v.glide_options = KILN_RULES_GLIDE_TURN_SET;
        store(g_local, &v);
        check(kiln_rules_bridge::any_glide_turn(), "a set 0 Factor is live without GlideSteer");
        v.glide_options = KILN_RULES_GLIDE_TURN_BACK_SET;
        store(g_local, &v);
        check(kiln_rules_bridge::any_glide_turn(), "a set 0 FactorWhileBack is live without GlideSteer");
        v.flags = 0, v.glide_turn = 2.0f, v.glide_turn_back = 3.0f, v.glide_options = KILN_RULES_GLIDE_DIVE_ON_HELD;
        store(g_local, &v);
        check(kiln_rules_bridge::any_glide_turn() && kiln_rules_bridge::any_glide_dive() && !is_default(v),
              "without GlideSteer, turn factors and dive still count and are not default");
        store(g_local, nullptr);

        kiln_rules_store::Store st;
        const uint32_t all_hooks = 0xFFFFFFFFu;
        KilnRulesPlayer managed = kDefault, one = kDefault, two = kDefault, before{}, after{};
        managed.glide_turn = 0.5f, managed.glide_turn_back = 2.0f;  // NO GLIDE_STEER
        auto snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, all_hooks);
        check(snap.glide_turn == 0.5f && snap.glide_turn_back == 2.0f &&
                  snap.glide_options == (KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET),
              "layers: turn and back factors live without GlideSteer");
        one.glide_turn = 3.0f, one.glide_turn_back = 1.5f;
        two.glide_turn_back = 4.0f, two.glide_options = KILN_RULES_GLIDE_DIVE_ON_HELD;
        st.set_native(10, 1, &one, all_hooks, &before, &after);
        st.set_native(20, 1, &two, all_hooks, &before, &after);
        constexpr uint32_t all_turn = KILN_RULES_GLIDE_DIVE_ON_HELD | KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET;
        check(after.glide_turn == 3.0f && after.glide_turn_back == 4.0f && after.glide_options == all_turn,
              "layers: largest plain and back factors merge separately, and dive ORs, without GlideSteer");
        const KilnRulesExternal ext = st.get_external(1);
        check((ext.native_extra_mask & KILN_RULES_EXT_GLIDE_TURN) != 0 && ext.values.glide_turn == 3.0f &&
                  ext.values.glide_turn_back == 4.0f && ext.values.glide_options == all_turn,
              "layers: get_external sets EXT_GLIDE_TURN and reports native turn, back factor, and dive without GlideSteer");
        snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL & ~KILN_RULES_CLIENT_GLIDE_TURN, all_hooks);
        check(snap.glide_turn == 0 && snap.glide_turn_back == 0 && snap.glide_options == KILN_RULES_GLIDE_DIVE_ON_HELD,
              "a game without the turn hook strips both plain and back factors and keeps dive");
        snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL & ~KILN_RULES_CLIENT_GLIDE_DIVE, all_hooks);
        check(snap.glide_turn == 3.0f && snap.glide_turn_back == 4.0f &&
                  snap.glide_options == (KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET),
              "the dive hook's strip keeps both turn factors");
        snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL & ~KILN_RULES_CLIENT_STEER, all_hooks);
        check(snap.glide_turn == 3.0f && snap.glide_turn_back == 4.0f && snap.glide_options == all_turn,
              "without CLIENT_STEER, GlideTurn and dive stay intact");
        snap = st.set_managed(1, &managed, 0u, all_hooks);
        check(snap.glide_turn == 0 && snap.glide_turn_back == 0 && snap.glide_options == 0,
              "a player without Kiln has none");
        // Gate turning GLIDE_STEER off leaves GlideTurn and dive intact
        double gate_after = 0;
        uint32_t gate_status = 0;
        KilnRulesPlayer gate_snap{};
        bool gate_changed = false;
        st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, all_hooks);
        st.set_gate_field(1, KILN_RULES_FIELD_GLIDE_STEER, true, false, 0.0, 0.0, all_hooks, &gate_after, &gate_status, &gate_snap,
                          &gate_changed);
        check(gate_snap.glide_turn == 3.0f && gate_snap.glide_turn_back == 4.0f && gate_snap.glide_options == all_turn,
              "Gate disabling GLIDE_STEER keeps GlideTurn factors and dive");
        // a rule set's 1 is a value: it beats an owner's slower factor, here as in the player's game
        kiln_rules_store::Store st2;
        managed.glide_turn = 1.0f, managed.glide_turn_back = 1.0f, one.glide_turn = 0.5f, one.glide_turn_back = 0.5f;
        st2.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, all_hooks);
        st2.set_native(10, 1, &one, all_hooks, &before, &after);
        check(after.glide_turn == 1.0f && after.glide_turn_back == 1.0f, "layers: a set factor of 1 wins over an owner's 0.5");
        // so are 0 (with its bit) and a number below 0; the largest still wins
        managed.glide_turn = -2.0f, managed.glide_turn_back = -3.0f, one.glide_turn = -1.0f, one.glide_turn_back = -1.5f;
        st2.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, all_hooks);
        st2.set_native(10, 1, &one, all_hooks, &before, &after);
        check(after.glide_turn == -1.0f && after.glide_turn_back == -1.5f &&
                  (after.glide_options & (KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET)) ==
                      (KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET),
              "layers: -1 over -2 and -1.5 over -3");
        one.glide_turn = 0.0f, one.glide_turn_back = 0.0f;
        st2.set_native(10, 1, &one, all_hooks, &before, &after);
        check(after.glide_turn == -2.0f && after.glide_turn_back == -3.0f, "layers: a 0 without its bit says nothing");
        one.glide_options = KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET;
        st2.set_native(10, 1, &one, all_hooks, &before, &after);
        check(after.glide_turn == 0.0f && after.glide_turn_back == 0.0f &&
                  (after.glide_options & (KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET)) ==
                      (KILN_RULES_GLIDE_TURN_SET | KILN_RULES_GLIDE_TURN_BACK_SET),
              "layers: set 0s win over negative values");
        one.glide_turn = NAN, one.glide_turn_back = NAN;
        st2.set_native(10, 1, &one, all_hooks, &before, &after);
        check(after.glide_turn == -2.0f && after.glide_turn_back == -3.0f, "layers: non-finite values are not set, with the bit too");
    }
    {  // since 1.0: the glide boost's shape (124 bytes): lowest speed and extra speed in a dive
        KilnRulesPlayer older = kDefault;
        older.flags = KILN_RULES_GLIDE_BOOST;
        older.glide_min_speed = 12, older.glide_dive_thrust = 10, older.glide_dive_max = 90;
        bool kept = true;
        for (uint32_t size : {24u, 100u, 112u}) {
            older.size = size;
            kept = kept && read_in(&older, &out) && out.glide_min_speed == 0 && out.glide_dive_thrust == 0 && out.glide_dive_max == 0;
        }
        check(kept, "an ABI input without the whole fields has no glide shape");
        older.size = 116;
        check(read_in(&older, &out) && out.glide_min_speed == 12 && out.glide_dive_thrust == 0, "116 bytes carry the lowest speed alone");
        older.glide_pull_up = 3, older.size = 124;
        check(read_in(&older, &out) && out.glide_pull_up == 0, "124 bytes carry no pull-up");
        older.size = sizeof older;
        check(read_in(&older, &out) && out.glide_pull_up == 3, "128 bytes carry the pull-up");
        check(read_in(&older, &out) && out.glide_min_speed == 12 && out.glide_dive_thrust == 10 && out.glide_dive_max == 90,
              "the current struct carries the whole shape");

        KilnRulesPlayer v = kDefault;
        v.flags = KILN_RULES_GLIDE_BOOST;
        v.glide_min_speed = 5000, v.glide_dive_thrust = NAN, v.glide_dive_max = -3;
        store(g_local, &v);
        load(g_local, &out);
        check(out.glide_min_speed == 120 && out.glide_dive_thrust == 0 && out.glide_dive_max == 0,
              "the shape is bounded like the boost: 120 m/s, and not a number or a negative is none");
        store(g_local, nullptr);

        kiln_rules_store::Store st;
        const uint32_t all_hooks = 0xFFFFFFFFu;
        KilnRulesPlayer managed = kDefault, one = kDefault, two = kDefault, before{}, after{};
        managed.flags = KILN_RULES_GLIDE_BOOST, managed.glide_min_speed = 8, managed.glide_dive_thrust = 4;
        one.flags = KILN_RULES_GLIDE_BOOST, one.glide_min_speed = 14, one.glide_dive_max = 40;
        two.flags = KILN_RULES_GLIDE_BOOST, two.glide_min_speed = 11, two.glide_dive_thrust = 9, two.glide_dive_max = 50;
        auto snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL, all_hooks);
        check(snap.glide_min_speed == 8 && snap.glide_dive_thrust == 4, "layers: the managed layer's shape");
        st.set_native(10, 1, &one, all_hooks, &before, &after);
        st.set_native(20, 1, &two, all_hooks, &before, &after);
        check(after.glide_min_speed == 14 && after.glide_dive_thrust == 9 && after.glide_dive_max == 50,
              "layers: of each value the largest wins");
        const KilnRulesExternal ext = st.get_external(1);
        check((ext.native_extra_mask & KILN_RULES_EXT_GLIDE_BOOST_PARAMS) && ext.values.glide_min_speed == 14 &&
                  ext.values.glide_dive_thrust == 9 && ext.values.glide_dive_max == 50,
              "layers: get_external reports the native layers' shape");
        snap = st.set_managed(1, &managed, KILN_RULES_CLIENT_ALL & ~KILN_RULES_CLIENT_GLIDE_SHAPE, all_hooks);
        check((snap.flags & KILN_RULES_GLIDE_BOOST) && snap.glide_min_speed == 0 && snap.glide_dive_thrust == 0 &&
                  snap.glide_dive_max == 0,
              "a player whose game can't predict the shape gets the boost without it");
        snap = st.set_managed(1, &managed, 0u, all_hooks);
        check(!(snap.flags & KILN_RULES_GLIDE_BOOST) && snap.glide_min_speed == 0, "a player without Kiln gets none of it");
        KilnRulesPlayer steered = kDefault, quick = kDefault;
        steered.flags = KILN_RULES_GLIDE_STEER, steered.glide_pull_up = 2;
        quick.flags = KILN_RULES_GLIDE_STEER, quick.glide_pull_up = 3;
        kiln_rules_store::Store st3;
        snap = st3.set_managed(1, &steered, KILN_RULES_CLIENT_ALL, all_hooks);
        check(snap.glide_pull_up == 2 && snap.glide_options == KILN_RULES_GLIDE_PULL_UP_SET, "layers: the managed layer's pull-up");
        st3.set_native(10, 1, &quick, all_hooks, &before, &after);
        check(after.glide_pull_up == 3, "layers: the largest pull-up wins");
        snap = st3.set_managed(1, &steered, KILN_RULES_CLIENT_ALL & ~KILN_RULES_CLIENT_GLIDE_SHAPE, all_hooks);
        check((snap.flags & KILN_RULES_GLIDE_STEER) && snap.glide_pull_up == 0 && snap.glide_options == 0,
              "a player whose game can't predict it steers at the game's rate");
        // a layer that sets no factor says nothing; a set 1, 0 or less is a value, and the largest wins, on the server as in
        // the player's game (GlideShapeTests.ANativeModsGlideValuesAreTheSameInThePlayersGame has the same cases)
        KilnRulesPlayer plain = kDefault, slow = kDefault;
        plain.flags = KILN_RULES_GLIDE_STEER, plain.glide_steer_limit = 85;
        slow.flags = KILN_RULES_GLIDE_STEER, slow.glide_steer_limit = 30, slow.glide_pull_up = 0.5f;
        kiln_rules_store::Store st4;
        st4.set_native(10, 1, &slow, all_hooks, &before, &after);
        check(after.glide_pull_up == 0.5f && after.glide_steer_limit == 30 && st4.get_external(1).values.glide_pull_up == 0.5f,
              "layers: a native mod's slower pull-up counts alone");
        st4.set_managed(1, &plain, KILN_RULES_CLIENT_ALL, all_hooks);
        check(st4.get_effective(1, all_hooks).glide_pull_up == 0.5f, "layers: and beside a rule set that names no factor");
        st4.set_native(20, 1, &plain, all_hooks, &before, &after);
        check(after.glide_pull_up == 0.5f && st4.get_external(1).values.glide_pull_up == 0.5f, "layers: and beside another native mod that names none");
        const auto pull = [&](KilnRulesPlayer& r, float factor, uint32_t options = 0) { r.glide_pull_up = factor, r.glide_options = options; };
        const auto joined = [&](float want) {
            st4.set_managed(1, &plain, KILN_RULES_CLIENT_ALL, all_hooks);
            st4.set_native(20, 1, nullptr, all_hooks, &before, &after);
            st4.set_native(10, 1, &slow, all_hooks, &before, &after);
            return after.glide_pull_up == want && (after.glide_options & KILN_RULES_GLIDE_PULL_UP_SET);
        };
        pull(plain, 1);
        check(joined(1), "layers: a rule set's 1 is a value, it wins over 0.5");
        pull(plain, 0, KILN_RULES_GLIDE_PULL_UP_SET), pull(slow, -1);
        check(joined(0), "layers: so is a set 0, over -1");
        pull(plain, -2);
        check(joined(-1), "layers: -1 over -2");
        pull(slow, 0);
        check(joined(-2), "layers: a pull-up of 0 without its bit says nothing");
        pull(slow, NAN, KILN_RULES_GLIDE_PULL_UP_SET);
        check(joined(-2), "layers: a pull-up that is no number is not set, with the bit too");
        // a rule set names every value: its zeros are no gaps for the defaults
        KilnRulesPlayer level = kDefault;
        level.flags = KILN_RULES_GLIDE_STEER | KILN_RULES_GLIDE_BOOST, level.glide_min_speed = 14;
        kiln_rules_store::Store st5;
        snap = st5.set_managed(1, &level, KILN_RULES_CLIENT_ALL, all_hooks);
        check(snap.glide_steer_limit == 0 && snap.glide_thrust == 0 && snap.glide_max_speed == 0 && snap.glide_min_speed == 14,
              "a rule set's level-at-most steering and its boost of a lowest speed alone stay as they are");
        st5.set_managed(1, nullptr, KILN_RULES_CLIENT_ALL, all_hooks);
        st5.set_native(10, 1, &level, all_hooks, &before, &after);
        check(after.glide_steer_limit == 85 && after.glide_thrust == 15 && after.glide_max_speed == 35 && after.glide_min_speed == 14,
              "a native mod that names none of the values gets the defaults");
        KilnRulesPlayer bare = kDefault;
        bare.glide_min_speed = 9, bare.glide_dive_thrust = 9;
        kiln_rules_store::Store st2;
        st2.set_managed(1, &bare, KILN_RULES_CLIENT_ALL, all_hooks);
        check(st2.get_effective(1, all_hooks).glide_min_speed == 0, "the shape without the boost is nothing");
    }
    {
        auto scoped = kDefault;
        scoped.active_altar_placement = KILN_RULES_ALTAR_IGNORE_TAME_ANIMAL_LIMIT;
        for (uint32_t size : {72, 73, 74, 75}) {
            scoped.size = size;
            check(read_in(&scoped, &out) && out.active_altar_placement == 0 && is_default(out),
                  "missing or partial scoped placement field reads as default");
        }
        scoped.size = sizeof scoped;
        check(read_in(&scoped, &out) && out.active_altar_placement == scoped.active_altar_placement && !is_default(out),
              "the native snapshot carries the complete scoped placement field");
        auto unknown = scoped;
        unknown.active_altar_placement = 1u << 31;
        check(read_in(&unknown, &out) && is_default(out), "unknown-only ABI input cannot reserve an extra entity slot");
        check(g_altar_slots.load() == 0, "no scoped snapshots are published before the first grant");
        scoped.active_altar_placement |= 1u << 31;
        store(g_local, &scoped);
        load(g_local, &out);
        check(out.active_altar_placement == KILN_RULES_ALTAR_IGNORE_TAME_ANIMAL_LIMIT, "native ignores unknown scoped bits");
        check(g_altar_slots.load() == 1, "a placement grant activates the scoped callbacks");
        scoped.active_altar_placement = 0;
        scoped.flags = KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL;
        store(g_local, &scoped);
        check(g_altar_slots.load() == 1, "replacing placement with removal keeps a single active snapshot");
        store(g_local, nullptr);
        check(g_altar_slots.load() == 0, "clearing the final grant returns both scoped callbacks to idle");
    }
    input = kDefault;
    input.flags = KILN_RULES_GLIDE_BOOST;
    input.glide_sink = NAN;
    input.glide_thrust = INFINITY;
    input.glide_max_speed = 10000;
    input.glide_lift = 10000;
    input.glide_coast = 10000;
    input.glide_climb = 10000;
    store(g_local, &input);
    load(g_local, &out);
    // every caller without GLIDE_STRENGTH (a native mod, a rule set at strength 1, an older Kiln.Rules): the bounds of
    // 0.2.0-dev.32.15 and before, 120 m/s and 100 m/s²
    check(out.glide_sink == 1 && out.glide_thrust == 0 && out.glide_max_speed == 120 && out.glide_lift == 100 &&
              out.glide_coast == 100 && out.glide_climb == 120,
          "native input rejects non-finite and bounds glide values (120 m/s, 100 m/s² without GLIDE_STRENGTH)");
    {
        // since 0.2.0-dev.32.17: GLIDE_STRENGTH (Kiln.Rules, a Creative boost strength over x1) raises the bounds x50
        check((KILN_RULES_GLIDE_STRENGTH & (KILN_RULES_GLIDE_BOOST | KILN_RULES_GLIDE_STEER | KILN_RULES_GLIDE_UNLIMITED |
                                            KILN_RULES_NO_GLIDER | KILN_RULES_IGNORE_ACTIVE_ALTAR_REMOVAL | 0x400000u)) == 0,
              "GLIDE_STRENGTH is a bit of its own (0x400000 is MINE_ANY's in 32.16)");
        KilnRulesPlayer strong = input;
        strong.flags |= KILN_RULES_GLIDE_STRENGTH;
        store(g_local, &strong);
        load(g_local, &out);
        check((out.flags & KILN_RULES_GLIDE_STRENGTH) && out.glide_sink == 1 && out.glide_thrust == 0 &&
                  out.glide_max_speed == 1750 && out.glide_lift == 5000 && out.glide_coast == 5000 && out.glide_climb == 1750,
              "GLIDE_STRENGTH: non-finite still rejected, the bounds x50 (1750 m/s, 5000 m/s²)");
        // the top strength's boost (x50 Creative's 15/35/0/8/15) passes with the flag ...
        KilnRulesPlayer top = strong;
        top.glide_sink = 0, top.glide_thrust = 750, top.glide_max_speed = 1750, top.glide_lift = 0, top.glide_coast = 400,
        top.glide_climb = 750;
        store(g_local, &top);
        load(g_local, &out);
        const bool kept_top = out.glide_thrust == 750 && out.glide_max_speed == 1750 && out.glide_coast == 400 && out.glide_climb == 750;
        // ... and the same values without it are held to the earlier bounds
        top.flags = KILN_RULES_GLIDE_BOOST;
        store(g_local, &top);
        load(g_local, &out);
        const bool held_top = out.glide_thrust == 100 && out.glide_max_speed == 120 && out.glide_coast == 100 && out.glide_climb == 120;
        check(kept_top && held_top, "the top strength's boost: as given with GLIDE_STRENGTH, held to 120 m/s and 100 m/s² without");
        top.glide_thrust = 15, top.glide_max_speed = 35, top.glide_coast = 8, top.glide_climb = 15;
        store(g_local, &top);
        load(g_local, &out);
        check(out.glide_thrust == 15 && out.glide_max_speed == 35 && out.glide_coast == 8 && out.glide_climb == 15,
              "today's boost is stored as given");
    }
    input.glide_steer_limit = 120;
    store(g_local, &input);
    load(g_local, &out);
    check(out.glide_steer_limit == 85, "the steering limit is held to 85 degrees natively");
    input.glide_steer_limit = NAN;
    store(g_local, &input);
    load(g_local, &out);
    const bool nan_zero = out.glide_steer_limit == 0;
    input.glide_steer_limit = -5;
    store(g_local, &input);
    load(g_local, &out);
    check(nan_zero && out.glide_steer_limit == 0, "a non-finite or negative steering limit is 0 (level at most)");
    store(g_local, nullptr);

    Slot slot;
    auto a = kDefault, b = kDefault;
    a.flags = KILN_RULES_GLIDE_BOOST;
    a.glide_sink = 0;
    a.glide_thrust = 15;
    a.glide_max_speed = 35;
    a.glide_climb = 15;
    b.flags = KILN_RULES_SHROUD_FREEZE;
    b.build_cost = 0;
    b.shroud_floor = 0.75f;
    std::atomic<bool> done{false}, mixed{false};
    std::thread writer([&] {
        for (int i = 0; i < 100000; ++i) store(slot, i & 1 ? &a : &b);
        done = true;
    });
    auto read = [&] {
        do {
            KilnRulesPlayer value;
            load(slot, &value);
            if (!same(value, a) && !same(value, b) && !same(value, kDefault)) mixed = true;
        } while (!done);
    };
    std::thread other(read);
    read();
    writer.join();
    other.join();
    store(slot, nullptr);
    check(!mixed, "concurrent readers always see a whole published rule set");
    {
        std::lock_guard lock(g_extra_mu);
        store(g_extra[0], &a);
        g_extra_ids[0] = 2000;
    }
    check(player_rules(2000, &out) && same(out, a), "extra entity rules read with their identity");
    {
        std::lock_guard lock(g_extra_mu);
        store(g_extra[0], &b);
        g_extra_ids[0] = 2001;
    }
    check(!player_rules(2000, &out) && same(out, kDefault), "reused extra slot never grants its new rules to the old entity");

    store(g_players[3], &b); // BuildCost 0
    check(storage_payment_free(100, 100, 3, 3), "storage payment: only the authorized actor's exact upgrade call is free");
    check(!storage_payment_free(101, 100, 3, 3), "storage payment: unrelated callers still pay");
    check(!storage_payment_free(100, 0, 3, 3), "storage payment: a missing callsite never waives payment");
    check(!storage_payment_free(100, 100, 4, 3) && !storage_payment_free(100, 100, 3, 4), "storage payment: another actor/owner cannot borrow free building");
    check(!storage_payment_free(100, 100, 0, 0), "storage payment: an absent operator cannot waive payment");
    b.build_cost = 0.25f;
    store(g_players[3], &b);
    check(!storage_payment_free(100, 100, 3, 3), "storage payment: a nonzero discounted cost still pays");
    store(g_players[3], nullptr);
    check(!storage_payment_free(100, 100, 3, 3), "storage payment: turning the rule off takes effect on the next payment");

    check(shroud_branch(3, 20, 100, 0.05f, false, 0.25) == 4, "deadly Shroud on a slow step holds before crossing the floor");
    check(shroud_branch(3, 80, 100, 0.05f, false, 0.25) == 3, "Shroud well above the floor keeps its own drain");
    check(shroud_branch(2, 20, 100, 0.05f, false, 30) == 4, "dangerous Shroud floor also handles huge step time");
    check(shroud_branch(3, 0, 100, 0, true, 0) == 1, "frozen zero timer takes recovery without a death check");
    check(shroud_branch(3, 50, 100, 0, true, 0) == 4, "frozen positive timer takes no-drain branch");
    check(shroud_branch(3, 20, 100, 0.05f, false, NAN) == 4, "unknown step time cannot drain through a floor");
    check(shroud_branch(3, INT32_MAX, INT32_MAX, 1, false, 0.25) == 4, "large Shroud attributes cannot overflow floor conversion");
    check(shroud_branch(1, 0, 100, 1, true, 1) == 1 && shroud_branch(4, 0, 100, 1, true, 1) == 4,
          "safe and unknown fog types are unchanged");

    const double player[3] = {3000, 800, 2000}, bad_player[3] = {NAN, INFINITY, NAN};
    float from[3] = {3000, 800, 2000}, to[3] = {3100, 810, 2100};
    float before[6];
    std::memcpy(before, from, sizeof from);
    std::memcpy(before + 3, to, sizeof to);
    check(!guard_ray(from, to, player) && std::memcmp(before, from, sizeof from) == 0 && std::memcmp(before + 3, to, sizeof to) == 0,
          "normal health-bar rays are bit-for-bit unchanged");
    to[0] = 4000; to[1] = 800; to[2] = 2000;
    check(!guard_ray(from, to, player), "a ray exactly 1 km long is unchanged");
    to[0] = 4001;
    check(guard_ray(from, to, player) && std::memcmp(from, to, sizeof from) == 0 && from[0] == 4001,
          "an overlong ray becomes zero-length at its valid end");
    from[0] = NAN; to[0] = INFINITY;
    check(guard_ray(from, to, player) && finite3(from) && std::memcmp(from, to, sizeof from) == 0 && from[0] == 3000,
          "two corrupt endpoints use the valid player position");
    from[0] = NAN; to[0] = INFINITY;
    check(guard_ray(from, to, bad_player) && finite3(from) && std::memcmp(from, to, sizeof from) == 0 && from[0] == 0,
          "corrupt endpoints and player still produce a finite zero-length ray");
    from[0] = std::numeric_limits<float>::max(); to[0] = -from[0];
    check(guard_ray(from, to, bad_player) && from[0] == 0 && finite3(from), "huge finite endpoints never become replacement positions");

    {
        // Active rule bitmask tracks every lazy hook kind accurately across multi-player overlap and clears to 0.
        store(g_local, nullptr);
        store(g_players[1], nullptr);
        store(g_players[2], nullptr);
        store(g_players[6], nullptr);
        {
            std::lock_guard lock(g_extra_mu);
            store(g_extra[0], nullptr);
            g_extra_ids[0] = 0;
        }
        check(g_active_rule_kinds.load() == 0u, "idle world has zero active rule kinds");
        auto r1 = kDefault, r2 = kDefault;
        r1.flags = KILN_RULES_FLY_ANYWHERE | KILN_RULES_BUILD_OUTSIDE_BASES | KILN_RULES_GLIDE_UNLIMITED |
                   KILN_RULES_GLIDE_BOOST | KILN_RULES_SHROUD_FREEZE | KILN_RULES_MINE_ANY;
        r1.glide_sink = 0.5f;
        r1.build_cost = 0.5f;
        r1.fall_speed = 0.5f;
        const uint32_t all_kinds = kRuleFly | kRuleZone | kRuleGlideSink | kRuleGlideStam | kRuleGlideStep |
                                   kRuleShroud | kRuleCosts | kRuleDig | kRuleFallSpeed;
        store(g_players[1], &r1);
        check(g_active_rule_kinds.load() == all_kinds, "setting all rule kinds activates every corresponding bit");
        r2.flags = KILN_RULES_FLY_ANYWHERE;
        r2.shroud_floor = 0.25f;
        r2.dig_damage = 2.0f;
        r2.build_refund = 0.5f;
        r2.glide_sink = 0.0f;
        store(g_players[2], &r2);
        store(g_players[1], nullptr);
        check(g_active_rule_kinds.load() == (kRuleFly | kRuleShroud | kRuleDig | kRuleCosts | kRuleGlideSink | kRuleGlideStep),
              "clearing player 1 keeps only kinds still held by player 2");
        store(g_players[2], nullptr);
        check(g_active_rule_kinds.load() == 0u, "clearing final player returns active rule kinds to zero");
    }

    {
        // Lock-free seqlock PlayerSample: 50ms raycast throttle, immediate server updates, reset, and multi-thread coherence.
        PlayerSample ps;
        double got[3] = {};
        int src = 0;
        uint64_t age = 0;
        check(!ps.read(got, &src, &age, 100), "empty PlayerSample reports no position");
        const double p1[3] = {100.0, 200.0, 300.0}, p2[3] = {400.0, 500.0, 600.0}, p3[3] = {700.0, 800.0, 900.0};
        ps.note(p1, 1, 1000);
        check(ps.read(got, &src, &age, 1010) && got[0] == 100.0 && src == 1 && age == 10,
              "first raycast sample is recorded immediately");
        ps.note(p2, 1, 1049);
        check(ps.read(got, &src, &age, 1049) && got[0] == 100.0 && age == 49,
              "raycast samples within 50ms window are throttled without overwriting");
        ps.note(p2, 1, 1050);
        check(ps.read(got, &src, &age, 1055) && got[0] == 400.0 && age == 5,
              "raycast sample at >= 50ms updates the snapshot");
        ps.note(p3, 2, 1055);
        check(ps.read(got, &src, &age, 1060) && got[0] == 700.0 && src == 2 && age == 5,
              "server-world sample bypasses raycast throttle");
        ps.reset();
        check(!ps.read(got, &src, &age, 1065), "reset clears PlayerSample");

        std::atomic<bool> stop{false}, coherent{true};
        std::thread writer([&] {
            for (uint64_t i = 1; i <= 2000; ++i) {
                const double v = static_cast<double>(i % 5000);
                const double pos[3] = {v, v + 1.0, v + 2.0};
                ps.note(pos, 2, 2000 + i);
            }
            stop.store(true, std::memory_order_release);
        });
        while (!stop.load(std::memory_order_acquire)) {
            double r[3] = {};
            int s = 0;
            uint64_t a = 0;
            if (ps.read(r, &s, &a, 5000)) {
                if (r[1] != r[0] + 1.0 || r[2] != r[0] + 2.0) coherent.store(false, std::memory_order_relaxed);
            }
        }
        writer.join();
        check(coherent.load(), "concurrent seqlock reads always observe coherent XYZ triples");

        // source 1's throttle runs against its own last sample, never the server world's
        ps.reset();
        ps.note(p1, 1, 3000);
        ps.note(p3, 2, 3010);
        ps.note(p2, 1, 3020);
        check(ps.read(got, &src, &age, 3020) && got[0] == 700.0 && src == 2, "a raycast 20 ms after the last raycast stays throttled");
        ps.note(p2, 1, 3050);
        check(ps.read(got, &src, &age, 3050) && got[0] == 400.0 && src == 1, "a raycast 50 ms after the last raycast lands");
        ps.note(p3, 2, 3090);
        ps.note(p1, 1, 3100);
        check(ps.read(got, &src, &age, 3100) && got[0] == 100.0 && src == 1,
              "a raycast 10 ms after a server sample but 50 ms after the last raycast lands (not throttled by the server's)");

        // a read that finds a writer every time says busy (no evidence), an empty sample is not busy
        bool busy = false;
        const uint64_t held = ps.seq.load();
        ps.seq.store(held + 1u);  // a writer in the middle of its stores
        check(!ps.read(got, &src, &age, 3100, &busy) && busy, "a sample held by a writer: false, busy");
        ps.seq.store(held);
        check(ps.read(got, &src, &age, 3100, &busy) && !busy && got[0] == 100.0, "released: the sample reads again, not busy");
        ps.reset();
        check(!ps.read(got, &src, &age, 3100, &busy) && !busy, "an empty sample: false, not busy");

        // two raycast writers, a server writer and resets against a reader: every read is one writer's whole sample
        std::atomic<int> running{4};
        std::atomic<bool> whole{true};
        auto ray_writer = [&](uint64_t base) {
            for (uint64_t i = 0; i < 3000; ++i) {
                const double v = static_cast<double>((base + i) % 1000);  // [0, 1000): the raycasts'
                const double pos[3] = {v, v + 1.0, v + 2.0};
                ps.note(pos, 1, 10000 + i * 60);
            }
            running.fetch_sub(1);
        };
        std::thread ray_a(ray_writer, 0), ray_b(ray_writer, 500);
        std::thread server([&] {
            for (uint64_t i = 0; i < 3000; ++i) {
                const double v = 2000.0 + static_cast<double>(i % 1000);  // [2000, 3000): the server world's
                const double pos[3] = {v, v + 1.0, v + 2.0};
                ps.note(pos, 2, 10000 + i * 60);
            }
            running.fetch_sub(1);
        });
        std::thread resets([&] {
            for (int i = 0; i < 300; ++i) {
                ps.reset();
                std::this_thread::yield();
            }
            running.fetch_sub(1);
        });
        while (running.load(std::memory_order_acquire) != 0) {
            double r[3] = {};
            int sr = 0;
            uint64_t a = 0;
            bool b = false;
            if (ps.read(r, &sr, &a, 1000000, &b)) {
                if (r[1] != r[0] + 1.0 || r[2] != r[0] + 2.0 || (r[0] >= 2000.0) != (sr == 2) || (sr != 1 && sr != 2))
                    whole.store(false, std::memory_order_relaxed);
            }
        }
        ray_a.join();
        ray_b.join();
        server.join();
        resets.join();
        check(whole.load(), "two raycast writers, a server writer and resets: every read is one whole sample with its source");
    }

    {
        // Unified layered rules store (kiln_rules_store::Store, kiln.internal.rules v1):
        // Precedence Managed < Native (per-owner) < Gate (per-field), server policy, native hook checks, client mask,
        // GlideBoost/GlideSteer default fill, hold invalidation on below change, and clean removal.
        namespace rs = kiln_rules_store;
        constexpr uint32_t kAllHooks = 0xFFFFFFFFu;
        rs::Store st;
        st.set_enforce_hooks(true);

        // 1. Default policy: allowIgnoreBasePermissions and allowNoClip are off by default; all other bools allowed.
        const uint64_t rev0 = st.external_revision();
        double after = -1.0;
        uint32_t status = 999;
        KilnRulesPlayer snap{};
        bool changed = true;
        check(st.set_gate_field(1, KILN_RULES_FIELD_NOCLIP, true, false, 1.0, 0.0, kAllHooks, &after, &status, &snap, &changed) ==
                      KILN_OK &&
                  status == KILN_RULES_GATE_POLICY_DENIED && after == 0.0 && !changed && st.external_revision() == rev0,
              "store: default policy denies Gate noclip=true without mutating layer or revision");
        check(st.set_gate_field(1, KILN_RULES_FIELD_IGNORE_BASE_PERMISSIONS, true, false, 1.0, 0.0, kAllHooks, &after, &status,
                                &snap, &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_POLICY_DENIED && after == 0.0 && !changed,
              "store: default policy denies Gate ignoreBasePermissions=true");

        // 2. Hook enforcement: turning on a bool whose native hook is absent refuses with HOOK_UNAVAILABLE.
        check(st.set_gate_field(1, KILN_RULES_FIELD_FLIGHT, true, false, 1.0, 0.0, kAllHooks & ~KILN_RULES_HOOK_FLIGHT, &after,
                                &status, &snap, &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_HOOK_UNAVAILABLE && after == 0.0 && !changed,
              "store: missing HOOK_FLIGHT refuses Gate rules.flight=true");
        check(st.set_gate_field(1, KILN_RULES_FIELD_FREE_CRAFTING, true, false, 1.0, 0.0, kAllHooks & ~KILN_RULES_HOOK_CRAFT,
                                &after, &status, &snap, &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_HOOK_UNAVAILABLE && after == 0.0 && !changed,
              "store: missing HOOK_CRAFT refuses Gate rules.freeCrafting=true");

        // 3. GlideBoost & GlideSteer via Gate auto-fill GlideBoostRule.Default (15/35/0/8/15) and GlideSteerRule.Default (85°).
        check(st.set_gate_field(1, KILN_RULES_FIELD_GLIDE_BOOST, true, false, 1.0, 0.0, kAllHooks, &after, &status, &snap,
                                &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_OK && after == 1.0 && changed,
              "store: Gate glideBoost=true succeeds");
        check(st.set_gate_field(1, KILN_RULES_FIELD_GLIDE_STEER, true, false, 1.0, 0.0, kAllHooks, &after, &status, &snap,
                                &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_OK && after == 1.0 && changed,
              "store: Gate glideSteer=true succeeds");
        KilnRulesPlayer eff = st.get_effective(1, kAllHooks);
        check((eff.flags & (KILN_RULES_GLIDE_BOOST | KILN_RULES_GLIDE_STEER)) ==
                      (KILN_RULES_GLIDE_BOOST | KILN_RULES_GLIDE_STEER) &&
                  eff.glide_thrust == 15.0f && eff.glide_max_speed == 35.0f && eff.glide_lift == 0.0f &&
                  eff.glide_coast == 8.0f && eff.glide_climb == 15.0f && eff.glide_steer_limit == 85.0f,
              "store: Gate glideBoost and glideSteer populate default parameters (15/35/0/8/15, 85 deg)");

        // A hook that failed when it was placed: the rules are put together without it at once, and Kiln.Rules hears of it.
        {
            rs::HookWatch watch;
            check(!watch.lost(0x3, 0x18) && !watch.lost(0x7, 0x18), "hook watch: the first look and a new hook are no loss");
            check(watch.lost(0x7, 0x10) && !watch.lost(0x7, 0x10), "hook watch: a hook of the second word that is gone, told once");
            check(watch.lost(0x5, 0x10), "hook watch: one of the first word");
            rs::Store lost;
            lost.set_enforce_hooks(true);
            const uint64_t rev = lost.external_revision();
            check(lost.hooks_lost(kAllHooks).empty() && lost.external_revision() == rev, "store: a lost hook nobody uses is no news");
            KilnRulesPlayer steer = kDefault;
            steer.flags = KILN_RULES_GLIDE_STEER | KILN_RULES_GLIDE_UNLIMITED, steer.glide_pull_up = 3, steer.glide_turn = 2,
            steer.glide_steer_limit = 85;
            lost.set_managed(1, &steer, KILN_RULES_CLIENT_ALL, kAllHooks);
            const auto same = lost.hooks_lost(kAllHooks);  // a hook of the second word: the store's own rules stand
            check(lost.external_revision() == rev + 1 && same.size() == 1 && same[0].second.glide_turn == 2,
                  "store: Kiln.Rules hears of a lost hook while somebody has rules");
            const auto without = lost.hooks_lost(kAllHooks & ~KILN_RULES_HOOK_GLIDE_STEER);
            check(lost.external_revision() == rev + 2 && without.size() == 1 && without[0].first == 1 &&
                      without[0].second.flags == KILN_RULES_GLIDE_UNLIMITED && without[0].second.glide_pull_up == 0 &&
                      without[0].second.glide_turn == 2 && without[0].second.glide_options == KILN_RULES_GLIDE_TURN_SET,
                  "store: without the steering hook the snapshot no longer steers, and keeps the rest");
        }

        // 4. Managed + Native (two owners) + Gate precedence and independent teardown.
        KilnRulesPlayer m = kDefault;
        m.flags = KILN_RULES_FLY_ANYWHERE | KILN_RULES_BUILD_OUTSIDE_BASES;
        m.build_cost = 0.5f;
        const uint64_t rev_before_managed = st.external_revision();
        snap = st.set_managed(1, &m, KILN_RULES_CLIENT_ALL, kAllHooks);
        check(st.external_revision() == rev_before_managed, "store: plain set_managed does not bump external_revision");
        eff = st.get_effective(1, kAllHooks);
        check((eff.flags & KILN_RULES_FLY_ANYWHERE) && (eff.flags & KILN_RULES_BUILD_OUTSIDE_BASES) &&
                  (eff.flags & KILN_RULES_GLIDE_BOOST) && eff.build_cost == 0.5f,
              "store: managed and Gate layers compose together on different fields");

        // Client prediction mask strips predicted flags from hook_snapshot while effective keeps authoritative values.
        snap = st.set_managed(1, &m, 0u, kAllHooks);  // vanilla client: no prediction bits
        eff = st.get_effective(1, kAllHooks);
        check((eff.flags & KILN_RULES_GLIDE_BOOST) != 0 && (snap.flags & KILN_RULES_GLIDE_BOOST) == 0 &&
                  (snap.flags & KILN_RULES_FLY_ANYWHERE) != 0,
              "store: client_mask strips predicted glide flags from hook_snapshot while effective retains them");
        snap = st.set_managed(1, &m, KILN_RULES_CLIENT_ALL, kAllHooks);
        check((snap.flags & KILN_RULES_GLIDE_BOOST) != 0, "store: restoring KILN_RULES_CLIENT_ALL restores predicted hook_snapshot");

        // Two native owners (10 and 20) layer above managed and below Gate.
        KilnRulesPlayer n1 = kDefault, n2 = kDefault, before{}, n_after{};
        n1.flags = KILN_RULES_IGNORE_ENEMIES;
        n1.build_cost = 0.25f;
        n2.flags = KILN_RULES_SHROUD_FREEZE;
        n2.dig_damage = 5.0f;
        st.set_native(10, 1, &n1, kAllHooks, &before, &n_after);
        st.set_native(20, 1, &n2, kAllHooks, &before, &n_after);
        eff = st.get_effective(1, kAllHooks);
        check((eff.flags & (KILN_RULES_FLY_ANYWHERE | KILN_RULES_IGNORE_ENEMIES | KILN_RULES_SHROUD_FREEZE |
                            KILN_RULES_GLIDE_BOOST)) ==
                      (KILN_RULES_FLY_ANYWHERE | KILN_RULES_IGNORE_ENEMIES | KILN_RULES_SHROUD_FREEZE |
                       KILN_RULES_GLIDE_BOOST) &&
                  eff.build_cost == 0.25f && eff.dig_damage == 5.0f,
              "store: Managed + Native(10) + Native(20) + Gate all compose cleanly");

        // Gate overrides managed/native true -> false on buildOutsideBases, and overrides buildCost to 0.75.
        st.set_gate_field(1, KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, true, false, 0.0, 1.0, kAllHooks, &after, &status, &snap,
                          &changed);
        st.set_gate_field(1, KILN_RULES_FIELD_BUILD_COST, true, false, 0.75, 0.25, kAllHooks, &after, &status, &snap, &changed);
        eff = st.get_effective(1, kAllHooks);
        const KilnRulesPlayer below = st.get_below_gate(1, kAllHooks);
        check(!(eff.flags & KILN_RULES_BUILD_OUTSIDE_BASES) && (below.flags & KILN_RULES_BUILD_OUTSIDE_BASES) &&
                  eff.build_cost == 0.75f && below.build_cost == 0.25f,
              "store: Gate overrides managed/native below while get_below_gate preserves them");

        // External inspection reports Gate override + Native contributions + lists entity 1.
        const KilnRulesExternal ext = st.get_external(1);
        KilnEntity listed[4]{};
        const uint32_t list_n = st.list_external_entities(listed, 4);
        check(list_n == 1 && listed[0] == 1 && (ext.gate_bool_mask & KILN_RULES_BUILD_OUTSIDE_BASES) &&
                  !(ext.flag_values & KILN_RULES_BUILD_OUTSIDE_BASES) && (ext.present_flags & KILN_RULES_IGNORE_ENEMIES) &&
                  (ext.flag_values & KILN_RULES_IGNORE_ENEMIES) && (ext.float_mask & 1u) && ext.values.build_cost == 0.75f &&
                  (ext.float_mask & 4u) && ext.values.dig_damage == 5.0f,
              "store: get_external and list_external_entities expose Native + Gate layers accurately");

        // Revoking native owner 10 removes only owner 10; owner 20, managed, and Gate remain.
        const auto revoked = st.revoke_owner(10, kAllHooks);
        eff = st.get_effective(1, kAllHooks);
        check(revoked.size() == 1 && !(eff.flags & KILN_RULES_IGNORE_ENEMIES) && (eff.flags & KILN_RULES_SHROUD_FREEZE) &&
                  (eff.flags & KILN_RULES_FLY_ANYWHERE) && eff.dig_damage == 5.0f &&
                  st.get_below_gate(1, kAllHooks).build_cost == 0.5f && eff.build_cost == 0.75f,
              "store: revoking native owner 10 removes only owner 10's layer");

        // 5. from_hold invalidation when below changes (vs ONCE staying intact when below changes).
        st.set_gate_field(1, KILN_RULES_FIELD_DIG_DAMAGE, true, true, 10.0, 5.0, kAllHooks, &after, &status, &snap, &changed);
        check(st.get_effective(1, kAllHooks).dig_damage == 10.0f &&
                  (st.get_gate_layer(1).hold_mask & (1u << KILN_RULES_FIELD_DIG_DAMAGE)),
              "store: Gate from_hold write sets hold_mask and effective digDamage=10");
        // Owner 20 goes -> below dig_damage changes 5.0 -> 1.0 -> from_hold digDamage drops, ONCE buildCost=0.75 stays!
        st.revoke_owner(20, kAllHooks);
        eff = st.get_effective(1, kAllHooks);
        check(eff.dig_damage == 1.0f && !(st.get_gate_layer(1).present_mask & (1u << KILN_RULES_FIELD_DIG_DAMAGE)) &&
                  eff.build_cost == 0.75f,
              "store: changing below invalidates from_hold Gate entry while keeping Gate ONCE intact");

        // 6. Policy clamping and live policy reload (including dropping denied Gate bools and NOCLIP_HOLD).
        KilnRulesPolicyNative pol = rs::default_policy();
        pol.allow_flags |= KILN_RULES_NOCLIP;
        pol.min_build_cost = 0.4f;
        pol.max_dig_damage = 8.0f;
        st.set_policy(&pol, kAllHooks);
        check(st.set_gate_field(1, KILN_RULES_FIELD_BUILD_COST, true, true, 0.1, 0.5, kAllHooks, &after, &status, &snap,
                                &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_POLICY_CLAMPED && after == static_cast<double>(0.4f),
              "store: buildCost below minBuildCost clamps with KILN_RULES_GATE_POLICY_CLAMPED");
        check(st.set_gate_field(1, KILN_RULES_FIELD_DIG_DAMAGE, true, false, 50.0, 1.0, kAllHooks, &after, &status, &snap,
                                &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_POLICY_CLAMPED && after == 8.0,
              "store: digDamage above maxDigDamage clamps with KILN_RULES_GATE_POLICY_CLAMPED");
        check(st.set_gate_field(1, KILN_RULES_FIELD_NOCLIP, true, false, 1.0, 0.0, kAllHooks, &after, &status, &snap,
                                &changed) == KILN_OK &&
                  status == KILN_RULES_GATE_OK && (st.get_effective(1, kAllHooks).flags & KILN_RULES_NOCLIP),
              "store: policy allowing NoClip permits Gate noclip=true");
        // Policy reloads back to allowNoClip=false -> effective NoClip turns off AND Gate layer drops the denied bool;
        // NOCLIP_HOLD in client_mask still keeps NoClip in hook_snapshot while NoClipTrack restores the body.
        pol.allow_flags &= ~KILN_RULES_NOCLIP;
        const auto pol_updates = st.set_policy(&pol, kAllHooks);
        check(!pol_updates.empty() && !(st.get_effective(1, kAllHooks).flags & KILN_RULES_NOCLIP) &&
                  !(st.get_gate_layer(1).present_mask & (1u << KILN_RULES_FIELD_NOCLIP)),
              "store: live policy reload disabling NoClip turns effective off and drops denied Gate true bool");
        snap = st.set_managed(1, &m, KILN_RULES_CLIENT_ALL | KILN_RULES_CLIENT_NOCLIP_HOLD, kAllHooks);
        check((snap.flags & KILN_RULES_NOCLIP) != 0 && !(st.get_effective(1, kAllHooks).flags & KILN_RULES_NOCLIP),
              "store: KILN_RULES_CLIENT_NOCLIP_HOLD keeps NoClip in hook_snapshot during restoration");

        // 7. clear_entity_session clears everything for entity 1 cleanly (for Leave / entity-id reuse).
        st.clear_entity_session(1);
        check(!st.has_entity(1) && rs::is_default(st.get_effective(1, kAllHooks)) && st.list_external_entities(listed, 4) == 0,
              "store: clear_entity_session wipes entity completely for clean entity-id reuse");

        // 8. set_gate_layer strips bools currently denied by policy so re-enabling policy later never resurrects them.
        pol.allow_flags &= ~KILN_RULES_NOCLIP;
        st.set_policy(&pol, kAllHooks);
        KilnRulesGateLayer gl{sizeof(KilnRulesGateLayer), (1u << KILN_RULES_FIELD_NOCLIP) | (1u << KILN_RULES_FIELD_FLY_ANYWHERE),
                              0u, (1u << KILN_RULES_FIELD_NOCLIP) | (1u << KILN_RULES_FIELD_FLY_ANYWHERE), 0u,
                              {1.0f, 1.0f, 1.0f}, {1.0f, 1.0f, 1.0f}, 202u};
        st.set_gate_layer(2, &gl, kAllHooks);
        pol.allow_flags |= KILN_RULES_NOCLIP;
        st.set_policy(&pol, kAllHooks);
        check((st.get_effective(2, kAllHooks).flags & KILN_RULES_NOCLIP) == 0 &&
                  (st.get_effective(2, kAllHooks).flags & KILN_RULES_FLY_ANYWHERE) != 0 &&
                  (st.get_gate_layer(2).present_mask & (1u << KILN_RULES_FIELD_NOCLIP)) == 0,
              "store: set_gate_layer strips policy-denied true bools so later policy re-enable never resurrects them");

        // 9. KILN_RULES_CLEAR_KEEP_GATE keeps projected Gate layer ONLY when incoming_handle matches owner_handle;
        //    stale/mismatched/untagged Gate layers are wiped so a departing player's rules never leak to a newcomer.
        KilnRulesPlayer m9 = kiln_rules_store::kDefault;
        m9.flags = KILN_RULES_IGNORE_ENEMIES;
        st.set_managed(2, &m9, KILN_RULES_CLIENT_ALL, kAllHooks);
        KilnRulesPlayer n9 = kiln_rules_store::kDefault;
        n9.flags = KILN_RULES_SHROUD_FREEZE;
        st.set_native(55, 2, &n9, kAllHooks, nullptr, nullptr);
        st.clear_entity_session(2, KILN_RULES_CLEAR_KEEP_GATE, kAllHooks, 202u);
        KilnRulesPlayer eff9{};
        check(st.try_get_effective(2, kAllHooks, &eff9) && (eff9.flags & KILN_RULES_FLY_ANYWHERE) != 0 &&
                  (eff9.flags & (KILN_RULES_IGNORE_ENEMIES | KILN_RULES_SHROUD_FREEZE)) == 0,
              "store: KILN_RULES_CLEAR_KEEP_GATE preserves Gate layer when incoming_handle matches owner_handle");
        // Mismatched incoming_handle (303 != 202) wipes player A's Gate layer so player B never inherits it.
        st.clear_entity_session(2, KILN_RULES_CLEAR_KEEP_GATE, kAllHooks, 303u);
        check(!st.try_get_effective(2, kAllHooks, &eff9),
              "store: KILN_RULES_CLEAR_KEEP_GATE wipes mismatched owner_handle Gate layer on entity replacement");
        // Untagged Gate layer (owner_handle == 0) is also wiped on KEEP_GATE.
        gl.owner_handle = 0u;
        st.set_gate_layer(2, &gl, kAllHooks);
        st.clear_entity_session(2, KILN_RULES_CLEAR_KEEP_GATE, kAllHooks, 303u);
        check(!st.try_get_effective(2, kAllHooks, &eff9),
              "store: KILN_RULES_CLEAR_KEEP_GATE wipes untagged (owner_handle == 0) Gate layer");
        st.clear_entity_session(2, KILN_RULES_CLEAR_ALL, kAllHooks);
        check(!st.try_get_effective(2, kAllHooks, &eff9), "store: empty try_get_effective returns false without map hit");
    }
    {  // Review-2 item 6: extreme buildCost/buildRefund counts stay signed-positive and digDamage never overflows to +Inf.
        bool clamped = false;
        const uint32_t c_max = kiln::rules::scale_material_count(64u, std::numeric_limits<float>::max(), &clamped);
        check(clamped && c_max == kiln::rules::kMaxMaterialCount && static_cast<int32_t>(c_max) > 0,
              "scale_material_count clamps FLT_MAX multiplier to signed-positive cap");
        const uint32_t c_bil = kiln::rules::scale_material_count(4u, 1.0e9f, &clamped);
        check(clamped && c_bil == kiln::rules::kMaxMaterialCount && static_cast<int32_t>(c_bil) > 0,
              "scale_material_count clamps 4e9 below INT32_MAX so signed conversion never turns negative");
        check(kiln::rules::scale_material_count(64u, 0.5f, &clamped) == 32u && !clamped,
              "scale_material_count preserves normal buildCost scaling");
        check(kiln::rules::scale_material_count(64u, 0.0f, &clamped) == 0u && !clamped &&
                  kiln::rules::scale_material_count(64u, std::numeric_limits<float>::quiet_NaN(), &clamped) == 0u,
              "scale_material_count turns zero or NaN multiplier into 0");

        const float d_max = kiln::rules::scale_terrain_damage(60.0f, std::numeric_limits<float>::max(), &clamped);
        check(clamped && std::isfinite(d_max) && d_max == kiln::rules::kMaxTerrainDamage,
              "scale_terrain_damage clamps 60 * FLT_MAX to finite cap instead of +Inf");
        check(kiln::rules::scale_terrain_damage(60.0f, 1000.0f, &clamped) == 60000.0f && !clamped &&
                  kiln::rules::scale_terrain_damage(60.0f, 0.0f, &clamped) == 0.0f && !clamped,
              "scale_terrain_damage preserves normal and zero multipliers");
        // kiln.rules keeps the largest float as it is: Kiln.Rules sends it for a factor past the float range
        KilnRulesPlayer big = kDefault, kept = kDefault;
        big.build_cost = big.build_refund = big.dig_damage = std::numeric_limits<float>::max();
        Slot slot;
        store(slot, &big);
        load(slot, &kept);
        check(kept.build_cost == std::numeric_limits<float>::max() && kept.dig_damage == std::numeric_limits<float>::max() &&
                  kept.build_refund == std::numeric_limits<float>::max(),
              "the store keeps the largest float a factor can be");
        store(slot, nullptr);
    }
    std::printf("rules guards: %d failure(s)\n", failures);
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}
