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
    check(sizeof(KilnRulesPlayer) == 100 && offsetof(KilnRulesPlayer, dig_radius) == 76 &&
              offsetof(KilnRulesPlayer, rake_radius) == 80 && offsetof(KilnRulesPlayer, overgrowth_radius) == 84 &&
              offsetof(KilnRulesPlayer, decay_radius) == 88,
          "ABI appends the four tool radius factors after the 76-byte layout (0.2.0-dev.32.16)");
    check(offsetof(KilnRulesPlayer, flight_vertical_speed) == 92 && offsetof(KilnRulesPlayer, flight_vertical_sprint) == 96,
          "ABI appends the flight's vertical speed and sprint factor after the 92-byte layout (0.2.0-dev.33.23)");
    check(sizeof(KilnRulesStatus) == 280 && offsetof(KilnRulesStatus, tools_scaled) == 256 &&
              offsetof(KilnRulesStatus, tools_skipped) == 264 && offsetof(KilnRulesStatus, mine_any) == 272,
          "the status appends the tool tuning counters after the 256-byte layout");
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
            KILN_RULES_FLIGHT_ON};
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

    std::printf("rules guards: %d failure(s)\n", failures);
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}
