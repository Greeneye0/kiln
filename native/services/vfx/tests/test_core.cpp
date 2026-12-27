// SPDX-License-Identifier: MIT
// kiln.vfx: the queue and the guard's logic on a host compiler, against the simulated game. tests/run.sh builds and runs it.
//   test_core [guids [resources]]   local data, never in the repo: real VFX GUIDs, one per line in .NET text form (the map rule over
//   them), and real VfxResource bytes with their expected numbers (test_real_resources)
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iterator>
#include <mutex>
#include <random>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "../game.h"

static std::mutex g_log_mu;
static std::vector<std::pair<int, std::string>> g_log;  // every line kiln.vfx wrote, with its level
static std::atomic<uint64_t> g_ms_ahead{0};  // moves kiln.vfx's clock forward

namespace kvx {
void vlog(int level, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (std::getenv("VFX_TEST_LOG")) std::printf("  log[%d] %s\n", level, buf);
    std::lock_guard lk(g_log_mu);
    g_log.emplace_back(level, buf);
}
uint32_t thread_id() { return 7; }
uint64_t now_ms() {
    return g_ms_ahead + std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}
}  // namespace kvx

using namespace kvx;

static int g_pass = 0, g_fail = 0;
static void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    (ok ? g_pass : g_fail)++;
}

static KilnVfxPlay at(const uint8_t g[16], int64_t life = 0) {
    KilnVfxPlay p{};
    p.size = sizeof p;
    p.flags = KILN_VFX_AT;
    std::memcpy(p.vfx, g, 16);
    p.position = KilnVec3{10, 20, 30};
    p.lifetime_ns = life;
    return p;
}

static KilnVfxInfo info(KilnVfx h) {
    KilnVfxInfo i{};
    i.size = sizeof i;
    core_info(h, &i);
    return i;
}

static KilnVfxStatus status() {
    KilnVfxStatus s{};
    s.size = sizeof s;
    core_status(&s);
    return s;
}

static void ticks(int n, int sleep_ms = 0) {
    for (int i = 0; i < n; ++i) {
        sim_update();
        if (sleep_ms) std::this_thread::sleep_for(std::chrono::milliseconds(sleep_ms));
    }
}

static bool parse_guid(const std::string& s, uint8_t out[16]) {  // .NET text -> game byte order
    unsigned v[16];
    if (std::sscanf(s.c_str(), "%2x%2x%2x%2x-%2x%2x-%2x%2x-%2x%2x-%2x%2x%2x%2x%2x%2x", &v[3], &v[2], &v[1], &v[0], &v[5], &v[4], &v[7], &v[6], &v[8],
                    &v[9], &v[10], &v[11], &v[12], &v[13], &v[14], &v[15]) != 16)
        return false;
    for (int i = 0; i < 16; ++i) out[i] = static_cast<uint8_t>(v[i]);
    return true;
}

static void test_map_rules() {
    MapView empty;
    uint8_t g[16] = {1};
    check(map_find(empty, g) == -1, "map: no system yet reads as not ready");
    check(!map_valid(empty), "map: an empty view is not valid");

    // a small map with a collision chain
    std::vector<uint64_t> bits(1, 0), keys(16 * 2, 0);
    auto put = [&](const uint8_t* k) {
        uint64_t k0, k1;
        std::memcpy(&k0, k, 8);
        std::memcpy(&k1, k + 8, 8);
        uint64_t i = k0 & 0xffffffffu & 15;
        while ((bits[0] >> i) & 1) i = i + 1 < 16 ? i + 1 : 0;
        bits[0] |= 1ull << i;
        keys[i * 2] = k0;
        keys[i * 2 + 1] = k1;
    };
    uint8_t a[16] = {0x0f}, b[16] = {0x1f}, c[16] = {0x2f}, d[16] = {0x3f};  // all hash to slot 15, wrap to 0, 1
    put(a), put(b), put(c);
    MapView v;
    v.count = 3;
    v.capacity = 16;
    v.bits = bits.data();
    v.keys = keys.data();
    check(map_valid(v), "map: bit count equals the count field");
    check(map_find(v, a) == 1 && map_find(v, b) == 1 && map_find(v, c) == 1, "map: finds keys through a chain that wraps");
    check(map_find(v, d) == 0, "map: a key that hashes into the chain but is not there: unknown");
    uint8_t zero[16] = {};
    check(map_find(v, zero) == 0, "map: the empty GUID is unknown");
    MapView wrong = v;
    wrong.count = 4;
    check(!map_valid(wrong), "map: a count that disagrees with the bits is not valid");
    wrong = v;
    wrong.capacity = 17;
    check(!map_valid(wrong), "map: a capacity that is no power of two is not valid");
    wrong = v;
    wrong.count = 17;
    check(map_find(wrong, a) == -1 && map_slot(wrong, a) == -1,
          "map: lookup rejects count beyond capacity before reading keys");
    wrong = v;
    wrong.capacity = (1ull << 32) + 16;
    check(map_find(wrong, a) == -1 && map_slot(wrong, a) == -1,
          "map: lookup rejects corrupt huge capacity before reading keys");
    // a full map must end
    std::vector<uint64_t> fb(1, 0xffffull), fk(32, 0);
    MapView full;
    full.count = 16;
    full.capacity = 16;
    full.bits = fb.data();
    full.keys = fk.data();
    check(map_find(full, d) == 0, "map: a full map without the key ends with unknown");
}

// Real VfxResource bytes against numbers from the same data read through tools/kfc: "<file> <kill> <duration> <lifetime>" per line.
static void test_real_resources(const char* path) {
    std::ifstream f(path);
    std::string file;
    uint32_t kill;
    float duration, lifetime;
    size_t n = 0, good = 0;
    while (f >> file >> kill >> duration >> lifetime) {
        std::ifstream b(file, std::ios::binary);
        std::vector<uint8_t> bytes((std::istreambuf_iterator<char>(b)), std::istreambuf_iterator<char>());
        if (bytes.size() < 216) continue;
        VfxLengths v;
        read_lengths(bytes.data(), ResLayout{}, &v);
        ++n;
        if (v.kill_seconds == kill && v.duration == duration && v.lifetime == lifetime) ++good;
        else std::printf("  %s: read %u %g %g, want %u %g %g\n", file.c_str(), v.kill_seconds, v.duration, v.lifetime, kill, duration, lifetime);
    }
    std::printf("INFO %zu real VfxResources from %s\n", n, path);
    check(n > 0 && good == n, "real resources: kill time, duration and lifetime read as tools/kfc reads them");
}

static void test_real_guids(const char* path) {
    std::ifstream f(path);
    std::vector<std::array<uint8_t, 16>> all;
    std::string line;
    while (std::getline(f, line)) {
        std::array<uint8_t, 16> g;
        if (parse_guid(line, g.data())) all.push_back(g);
    }
    std::printf("INFO %zu real VFX GUIDs from %s\n", all.size(), path);
    const uint64_t cap = 4096;  // VFX capacity 2,048 at the game's load factor
    std::vector<uint64_t> bits(cap / 64, 0), keys(cap * 2, 0);
    for (auto& g : all) {
        uint64_t k0, k1;
        std::memcpy(&k0, g.data(), 8);
        std::memcpy(&k1, g.data() + 8, 8);
        uint64_t i = k0 & 0xffffffffu & (cap - 1);
        while ((bits[i >> 6] >> (i & 63)) & 1) i = i + 1 < cap ? i + 1 : 0;
        bits[i >> 6] |= 1ull << (i & 63);
        keys[i * 2] = k0;
        keys[i * 2 + 1] = k1;
    }
    MapView v;
    v.count = all.size();
    v.capacity = cap;
    v.bits = bits.data();
    v.keys = keys.data();
    check(map_valid(v), "real set: the map validates");
    size_t found = 0;
    for (auto& g : all) found += map_find(v, g.data()) == 1;
    check(found == all.size(), "real set: every registered GUID passes the guard");
    std::mt19937_64 rng(1234);
    size_t refused = 0;
    const size_t tries = 100000;
    for (size_t t = 0; t < tries; ++t) {
        uint8_t g[16];
        uint64_t a = rng(), b = rng();
        std::memcpy(g, &a, 8);
        std::memcpy(g + 8, &b, 8);
        refused += map_find(v, g) == 0;
    }
    check(refused == tries, "real set: 100,000 random GUIDs are all refused");
    // flip one bit of each real GUID: same slot neighbourhood, different key
    size_t near = 0;
    for (auto& g : all) {
        auto x = g;
        x[15] ^= 1;
        near += map_find(v, x.data()) == 0;
    }
    check(near == all.size(), "real set: every real GUID with one bit flipped is refused");
}

// Vfx.Usage: a snapshot of the last update, its peaks, and nothing where no world updates.
static void test_usage(const uint8_t known[16]) {
    auto use = [] {
        KilnVfxUsage u{};
        u.size = sizeof u;
        const KilnResult r = core_usage(&u);
        check(r == KILN_OK && u.size == sizeof u, "usage: known after an update");
        return u;
    };
    KilnVfxUsage u{};
    u.size = sizeof u;
    u.effects = 77;
    core_world_ended();
    check(core_usage(&u) == KILN_ERR_UNAVAILABLE && u.effects == 77, "usage: nothing without a world, out untouched");
    check(core_usage(nullptr) == KILN_ERR_INVALID_ARGUMENT, "usage: NULL");
    u.size = 4;
    check(core_usage(&u) == KILN_ERR_INVALID_ARGUMENT, "usage: too small");
    ticks(2);
    const uint32_t before = use().effects;
    check(use().effects_peak == before, "usage: the peak starts with the world, from what Kiln read");
    KilnVfx h[3];
    for (KilnVfx& one : h) {
        KilnVfxPlay p = at(known);
        one = core_play(5, &p);
    }
    ticks(3);
    const KilnVfxUsage playing = use();
    check(playing.effects == before + 3 && playing.instances >= 3 && playing.simulating == playing.instances,
          "usage: three plays are three effects with instances");
    check(playing.effects_max == 8192 && playing.instances_max == 8192 && playing.simulating_max == 1024, "usage: the pools' sizes");
    core_stop_owner(5, 1);
    ticks(3);
    const KilnVfxUsage after = use();
    check(after.effects == before && after.instances_peak >= playing.instances && after.simulating_peak >= playing.simulating &&
              after.effects_peak == playing.effects,
          "usage: the counts fall, the peaks stay");
    core_world_ended();
    ticks(1);
    check(use().effects_peak == before, "usage: reusing the controller does not carry the peak into another world");
    std::this_thread::sleep_for(std::chrono::milliseconds(2200));
    u.size = sizeof u;
    check(core_usage(&u) == KILN_ERR_UNAVAILABLE, "usage: stale after two seconds without an update");
}

// The numbers as a running game has them, and every one that does not fit answers nothing.
static void test_pool_use() {
    PoolRead r;
    r.live = 312, r.chunks = 1, r.chunk = 8192, r.inst = 290, r.inst_cap = 8192, r.sim = 41, r.sim_cap = 1024;
    PoolUse u;
    check(pool_use(r, &u) && u.effects == 312 && u.effects_max == 8192 && u.instances == 290 && u.instances_max == 8192 &&
              u.simulating == 41 && u.simulating_max == 1024,
          "pools: read as they are");
    PoolRead full = r;
    full.live = 8192, full.inst = 8192, full.sim = 1024;
    check(pool_use(full, &u), "pools: full ones are answered too");
    const auto refused = [&r](auto change) {
        PoolRead x = r;
        change(x);
        PoolUse out;
        out.effects = 77;
        return !pool_use(x, &out) && out.effects == 77;
    };
    check(refused([](PoolRead& x) { x.chunks = 0; }) && refused([](PoolRead& x) { x.chunk = 0; }) &&
              refused([](PoolRead& x) { x.chunks = 1ull << 40, x.chunk = 1ull << 40; }) && refused([](PoolRead& x) { x.live = 8193; }) &&
              refused([](PoolRead& x) { x.inst_cap = 0; }) && refused([](PoolRead& x) { x.inst = 8193; }) &&
              refused([](PoolRead& x) { x.sim_cap = 0; }) && refused([](PoolRead& x) { x.sim_cap = 8193; }) &&
              refused([](PoolRead& x) { x.sim = 1025; }),
          "pools: a number that does not fit answers nothing, out untouched");
}

// ---- Vfx.Move (since 0.2.0-dev.32.12): core_move, the game's VfxSetTransform at the update, and its refusals ----
static void test_move(const uint8_t known[16]) {
    auto same_pos = [](const WorldTransform& t, float x, float y, float z) {
        return t.pos[0] == m_to_fixed(x) && t.pos[1] == m_to_fixed(y) && t.pos[2] == m_to_fixed(z);
    };
    check((status().flags & KILN_VFX_HAS_MOVE) != 0, "move: the simulated game can move effects");

    // a pending play starts where it was moved, with the new rotation; nothing goes through VfxSetTransform
    auto p = at(known, -1);
    const KilnVfx a = core_play(1, &p);
    const KilnVec3 to1{5, 6, 7};
    const float turn[4] = {0, 2, 0, 0};  // normalised to (0, 1, 0, 0)
    const uint64_t moves0 = sim_moves();
    check(core_move(a, &to1, turn) == KILN_OK, "move: a pending play takes a move");
    ticks(1);
    const WorldTransform st = sim_last_start_transform();
    check(core_state(a) == KILN_VFX_PLAYING && same_pos(st, 5, 6, 7) && st.rot[1] == 1.f && st.rot[3] == 0.f && st.scale[0] == 1.f,
          "move: the pending play starts at the new place, turned (rotation normalised)");
    check(sim_moves() == moves0, "move: a play moved before its start needs no VfxSetTransform");

    // a playing one: VfxSetTransform at the next update, the last move wins, the rotation stays when none is given
    const KilnVec3 to2{-1.f, 2.5f, 1000.f}, to3{-2.f, 3.5f, 900.f};
    check(core_move(a, &to2, nullptr) == KILN_OK && core_move(a, &to3, nullptr) == KILN_OK, "move: a playing effect takes moves");
    check(sim_moves() == moves0, "move: nothing reaches the game before the FxController update");
    ticks(1);
    uint32_t inst = 0;
    WorldTransform mt{};
    sim_last_move(&inst, &mt);
    check(sim_moves() == moves0 + 1 && inst == info(a).instance && inst != 0, "move: one VfxSetTransform on the effect's instance");
    check(same_pos(mt, -2.f, 3.5f, 900.f) && mt.rot[1] == 1.f && mt.scale[0] == 1.f, "move: the last move wins, the rotation and the scale stay");
    check(info(a).position.x == -2.0 && info(a).position.z == 900.0, "move: Info reports the new position");
    ticks(2);
    check(sim_moves() == moves0 + 1, "move: applied once, not every update");

    // the game makes the entry a new instance (a retried start, culling): a moved entry is moved again, another one is not
    auto q = at(known, -1);
    const KilnVfx b = core_play(1, &q);
    ticks(1);
    sim_renew_instances();
    ticks(1);
    sim_last_move(&inst, &mt);
    check(sim_moves() == moves0 + 2 && inst == info(a).instance && same_pos(mt, -2.f, 3.5f, 900.f),
          "move: a new instance of a moved effect is moved to where it was moved; an unmoved one keeps the game's place");

    // refusals
    const KilnVec3 nan{std::nanf(""), 0, 0};
    check(core_move(a, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT && core_move(a, &nan, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "move: no position, or not finite: refused");
    for (double coordinate : {2147483648.0, -2147483649.0, 1e300}) {
        for (const KilnVec3 invalid : {KilnVec3{coordinate, 0, 0}, KilnVec3{0, coordinate, 0}, KilnVec3{0, 0, coordinate}}) {
            check(core_move(a, &invalid, nullptr) == KILN_ERR_INVALID_ARGUMENT,
                  "move: a finite position outside signed 32.32 is refused before conversion");
            auto bad = q;
            bad.position = invalid;
            check(!core_play(1, &bad), "play: the same out-of-range position is refused");
        }
    }
    check(info(a).position.x == to3.x && info(a).position.y == to3.y && info(a).position.z == to3.z,
          "move: a refused position leaves the live effect unchanged");
    check(core_move(987654, &to1, nullptr) == KILN_ERR_NOT_FOUND, "move: an unknown handle");
    core_stop(b, 0);
    check(core_move(b, &to1, nullptr) == KILN_ERR_NOT_FOUND, "move: a stopped effect is not moved");
    ticks(1);
    check(core_move(b, &to1, nullptr) == KILN_ERR_NOT_FOUND, "move: an ended effect is not moved");

    KilnVfxPlay on{};
    on.size = sizeof on;
    on.flags = KILN_VFX_ON;
    std::memcpy(on.vfx, known, 16);
    on.entity = kSimEntity;
    on.lifetime_ns = -1;
    const KilnVfx c = core_play(1, &on);
    check(core_move(c, &to1, nullptr) == KILN_ERR_INVALID_ARGUMENT, "move: an effect for an entity, not started yet: refused (it may attach)");
    ticks(1);
    check((info(c).flags & KILN_VFX_INFO_ATTACHED) && core_move(c, &to1, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "move: an attached effect follows its entity: refused");
    KilnVfxPlay verify = on;
    verify.flags |= KILN_VFX_AT | KILN_VFX_VERIFY;
    verify.position = KilnVec3{100, 2, 4};
    const KilnVfx d = core_play(1, &verify);
    ticks(1);
    const uint64_t before_d = sim_moves();
    check((info(d).flags & KILN_VFX_INFO_UNMATCHED) && core_move(d, &to1, nullptr) == KILN_OK, "move: a verified play that stayed at its position can move");
    ticks(1);
    check(sim_moves() == before_d + 1, "move: and it is moved");

    sim_set_can_move(false);
    check(!(status().flags & KILN_VFX_HAS_MOVE) && core_move(a, &to1, nullptr) == KILN_ERR_UNAVAILABLE,
          "move: a build without VfxSetTransform (vfx.move off): unavailable, the status says so");
    check((status().flags & KILN_VFX_HAS_PLAY) != 0, "move: effects still play there");
    sim_set_can_move(true);

    // A move queued while the entry still looks live must not touch an instance that expires before the next update.
    auto fleeting = at(known, 1);
    const KilnVfx ended = core_play(1, &fleeting);
    ticks(1);
    check(core_move(ended, &to1, nullptr) == KILN_OK, "move: queue a move before observing the effect's expiry");
    const uint64_t before_expiry = sim_moves();
    ticks(1);
    check(core_state(ended) == KILN_VFX_STOPPED && sim_moves() == before_expiry,
          "move: expiry is checked before applying the queued transform, so no dead instance is written");

    for (KilnVfx h : {a, c, d}) core_stop(h, 1);
    ticks(1);
}

// ---- a new instance of an effect gets the values set after its start again ----
static uint32_t fnv(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}
static float block_float(const uint32_t b[16], int byte) {
    float v;
    std::memcpy(&v, reinterpret_cast<const uint8_t*>(b) + byte, 4);
    return v;
}
static bool colour_at(const uint32_t b[16], int byte, const uint8_t c[4]) { return std::memcmp(reinterpret_cast<const uint8_t*>(b) + byte, c, 4) == 0; }
// the status JSON's "resent": how many new instances got the values set after their start again
static unsigned long long resent_count() {
    size_t n = 0;
    core_status_json(nullptr, 0, &n);
    std::vector<char> json(n + 1);
    if (core_status_json(json.data(), json.size(), &n) != KILN_OK) return ~0ull;
    const char* r = std::strstr(json.data(), "\"resent\":");
    return r ? std::strtoull(r + 9, nullptr, 10) : ~0ull;
}

static void test_resend(const uint8_t known2[16]) {
    const uint32_t kFloat = 0x90b5085du, kColor = 0x53039620u;
    const uint32_t duration = fnv("duration"), color = fnv("color"), radius = fnv("radius");
    const uint8_t magenta[4] = {0xff, 0x00, 0xff, 0xff}, blue[4] = {0x20, 0x40, 0xff, 0xff}, green[4] = {0x10, 0xc0, 0x10, 0xff};
    uint32_t game[16] = {};

    // the second simulated VFX: duration (float) at byte 0, 2 by default; color at byte 8, magenta by default
    auto p1 = at(known2, -1);
    const KilnVfx a = core_play(1, &p1);
    ticks(1);
    check(core_state(a) == KILN_VFX_PLAYING && sim_instance_block(info(a).instance, game) && block_float(game, 0) == 2.f &&
              colour_at(game, 8, magenta),
          "re-send: a play without parameters starts with the VFX's defaults");
    check(core_set_param(a, color, kColor, green, 4) == KILN_OK, "re-send: a set after the start");
    const float wrong = 9.f;
    check(core_set_param(a, radius, kFloat, &wrong, 4) == KILN_OK && core_set_param(a, duration, kColor, green, 4) == KILN_OK,
          "re-send: values the VFX does not take are still accepted (the game ignores them)");
    ticks(1);
    check(sim_instance_block(info(a).instance, game) && colour_at(game, 8, green) && block_float(game, 0) == 2.f,
          "re-send: the instance has the colour set after the start");

    // the game makes the entry a new instance (culling, a retried start): it starts from the start block, Kiln sends the later values again
    const uint32_t old_instance = info(a).instance;
    sim_renew_instances();
    check(!sim_instance_block(old_instance, game), "re-send: the old instance is gone");
    const float d5 = 5.f;
    check(core_set_param(a, duration, kFloat, &d5, 4) == KILN_OK, "re-send: a new set in the same update as the new instance");
    const uint64_t applied = sim_params_applied();
    ticks(1);
    const uint32_t renewed = info(a).instance;
    check(renewed != old_instance && renewed != 0, "re-send: Kiln sees the new instance");
    check(sim_instance_block(renewed, game) && colour_at(game, 8, green) && block_float(game, 0) == 5.f,
          "re-send: the colour set before the new instance and the duration set with it are both there");
    check(sim_params_applied() == applied + 2, "re-send: each value goes once: the colour again and the new duration (not what the VFX ignored)");
    ticks(2);
    check(sim_params_applied() == applied + 2, "re-send: nothing more at the next updates");

    // an effect nothing was set on after its start gets nothing again
    auto p2 = at(known2, -1);
    const KilnVfx b = core_play(1, &p2);
    ticks(1);
    const uint64_t before_b = sim_params_applied();
    sim_renew_instances();
    ticks(1);
    check(sim_params_applied() == before_b + 2 && sim_instance_block(info(b).instance, game) && colour_at(game, 8, magenta),
          "re-send: an effect nothing was set on after its start gets nothing again (only a's two later values)");

    // a value given before the start is in the start block: a new instance has it from there, it is not sent again
    auto p3 = at(known2, -1);
    p3.flags |= KILN_VFX_WAIT_GUID;
    const KilnVfx c = core_play(1, &p3);
    core_set_param(c, color, kColor, blue, 4);
    core_bind_guid(c, known2);
    ticks(1);
    check(sim_last_start_params().has == 1, "re-send: a value set while pending goes into the start block");
    const uint64_t before_c = sim_params_applied();
    sim_renew_instances();
    ticks(1);
    check(sim_params_applied() == before_c + 2 && sim_instance_block(info(c).instance, game) && colour_at(game, 8, blue),
          "re-send: the new instance has the start block's value, and only a's later values are sent");

    // a value set in the step of a soft stop still reaches the instance: its sprites live out their time with it
    auto p4 = at(known2, -1);
    const KilnVfx d = core_play(1, &p4);
    ticks(1);
    const float d0 = 0.f;
    const uint64_t before_soft = sim_params_applied();
    check(core_set_param(d, duration, kFloat, &d0, 4) == KILN_OK && core_stop(d, 0) == KILN_OK, "stop: a set and a soft stop in one step");
    ticks(1);
    check(sim_params_applied() == before_soft + 1 && info(d).state == KILN_VFX_STOPPED, "stop: the value of that step was sent, then the stop");
    auto p5 = at(known2, -1);
    const KilnVfx hard = core_play(1, &p5);
    ticks(1);
    const uint64_t before_hard = sim_params_applied();
    core_set_param(hard, duration, kFloat, &d0, 4);
    core_stop(hard, 1);
    ticks(1);
    check(sim_params_applied() == before_hard && info(hard).state == KILN_VFX_STOPPED, "stop: an immediate stop sends nothing more");

    // a stopped effect forgets its later values
    core_stop(a, 1);
    ticks(1);
    const uint64_t before_stop = sim_params_applied();
    sim_renew_instances();
    ticks(1);
    check(sim_params_applied() == before_stop, "re-send: nothing is sent for an effect that ended");

    // a start without an instance yet (an attachment the game resolves late): the first instance gets what was set meanwhile once,
    // from the queue, and that is no re-send; a new instance after it is one
    KilnVfxPlay late{};
    late.size = sizeof late;
    late.flags = KILN_VFX_ON;
    std::memcpy(late.vfx, known2, 16);
    late.entity = kSimEntityNoSlot;
    late.slot = 8;
    late.lifetime_ns = -1;
    const KilnVfx w = core_play(1, &late);
    ticks(1);
    check(core_state(w) == KILN_VFX_PLAYING && info(w).instance == 0, "re-send: a start without an instance yet");
    check(core_set_param(w, color, kColor, green, 4) == KILN_OK, "re-send: a set while it waits for its first instance");
    const unsigned long long resent0 = resent_count();
    const uint64_t applied_w = sim_params_applied();
    sim_give_instances();
    ticks(1);
    check(info(w).instance != 0 && sim_instance_block(info(w).instance, game) && colour_at(game, 8, green) && sim_params_applied() == applied_w + 1 &&
              resent_count() == resent0,
          "re-send: the first instance gets the value set while it waited once, and that is no re-send");
    sim_renew_instances();
    ticks(1);
    check(sim_params_applied() == applied_w + 2 && resent_count() == resent0 + 1 && sim_instance_block(info(w).instance, game) &&
              colour_at(game, 8, green),
          "re-send: a new instance after the first is a re-send, and gets the colour again");

    for (KilnVfx h : {b, c, w}) core_stop(h, 1);
    ticks(1);
}

// ---- reading a live effect's parameters back (since 0.2.0-dev.33.28): get_param and get_block from Kiln's copy of the block, and a new instance ----
static bool same_block(const uint32_t a[16], const uint32_t b[16]) { return std::memcmp(a, b, 64) == 0; }

static void test_param_reads(const uint8_t known[16], const uint8_t known2[16]) {
    const uint32_t kFloat = 0x90b5085du, kColor = 0x53039620u;
    const uint32_t duration = fnv("duration"), lifetime = fnv("lifetime"), color = fnv("color"), radius = fnv("radius");
    const uint8_t magenta[4] = {0xff, 0x00, 0xff, 0xff}, blue[4] = {0x20, 0x40, 0xff, 0xff}, green[4] = {0x10, 0xc0, 0x10, 0xff};
    float f = 0;
    uint8_t c[4] = {};
    uint32_t blk[16] = {}, game[16] = {};

    // a VFX with parameters played without any: Kiln's copy is the VFX's defaults (what VfxCreateInstance copies), the start block as before
    auto p1 = at(known2, -1);
    const KilnVfx a = core_play(1, &p1);
    ticks(1);
    check(core_state(a) == KILN_VFX_PLAYING && sim_last_start_params().has == 0, "reads: a play without parameters still starts without a block");
    check(core_get_block(a, blk) == KILN_OK && sim_instance_block(info(a).instance, game) && same_block(blk, game),
          "reads: no parameters given: get_block is the block the instance has, the VFX's defaults");
    check(core_get_param(a, duration, kFloat, &f, 4) == KILN_OK && f == 2.f, "reads: a default reads back (duration 2)");
    check(core_get_param(a, color, kColor, c, 4) == KILN_OK && std::memcmp(c, magenta, 4) == 0, "reads: a default colour reads back (magenta)");
    check(core_get_param(a, radius, kFloat, &f, 4) == KILN_ERR_NOT_FOUND, "reads: a name the VFX does not have: not found");
    check(core_get_param(a, color, kFloat, &f, 4) == KILN_ERR_NOT_FOUND, "reads: the right name, another type: not found");
    check(core_get_param(a, duration, kFloat, blk, 8) == KILN_ERR_NOT_FOUND, "reads: the right name and type, another size: not found");

    // Set after the start: the copy takes it at once; the game's instance has the same block after the next update
    check(core_set_param(a, color, kColor, green, 4) == KILN_OK, "reads: a set after the start");
    check(core_get_param(a, color, kColor, c, 4) == KILN_OK && std::memcmp(c, green, 4) == 0, "reads: Set reads back at once, before the update");
    const float d5 = 5.f, wrong = 9.f;
    check(core_set_param(a, radius, kFloat, &wrong, 4) == KILN_OK && core_set_param(a, duration, kColor, green, 4) == KILN_OK,
          "reads: values the VFX does not take are still accepted (the game ignores them)");
    check(core_get_param(a, duration, kFloat, &f, 4) == KILN_OK && f == 2.f && core_get_param(a, radius, kFloat, &f, 4) == KILN_ERR_NOT_FOUND,
          "reads: a name or type the VFX does not take leaves the copy as it was");
    ticks(1);
    check(core_get_block(a, blk) == KILN_OK && sim_instance_block(info(a).instance, game) && same_block(blk, game),
          "reads: after the update the game's instance block equals Kiln's copy");

    // the game makes the entry a new instance (culling, a retried start): it starts from the start block, Kiln sends the later values again
    const uint32_t old_instance = info(a).instance;
    sim_renew_instances();
    check(!sim_instance_block(old_instance, game), "re-send: the old instance is gone");
    check(core_set_param(a, duration, kFloat, &d5, 4) == KILN_OK, "re-send: a new set in the same update as the new instance");
    const uint64_t applied = sim_params_applied();
    ticks(1);
    const uint32_t renewed = info(a).instance;
    check(renewed != old_instance && renewed != 0, "re-send: Kiln sees the new instance");
    check(sim_instance_block(renewed, game) && core_get_block(a, blk) == KILN_OK && same_block(blk, game),
          "re-send: the new instance has every value set after the start again (its block equals Kiln's copy)");
    check(std::memcmp(reinterpret_cast<const uint8_t*>(game) + 8, green, 4) == 0 && block_float(game, 0) == 5.f,
          "re-send: the colour set before the new instance and the duration set with it are both there");
    check(sim_params_applied() == applied + 2, "re-send: each value goes once: the colour again and the new duration (not what the VFX ignored)");
    ticks(2);
    check(sim_params_applied() == applied + 2, "re-send: nothing more at the next updates");

    // an effect with nothing set after its start: a new instance gets nothing
    auto p2 = at(known2, -1);
    const KilnVfx b = core_play(1, &p2);
    ticks(1);
    const uint64_t before_b = sim_params_applied();
    sim_renew_instances();
    ticks(1);
    check(sim_params_applied() == before_b + 2 && core_get_block(b, blk) == KILN_OK && sim_instance_block(info(b).instance, game) && same_block(blk, game),
          "re-send: an effect nothing was set on after its start gets nothing again (only a's two later values)");

    // parameters given at play: in the start block and in the copy; pending reads answer what was set
    auto p3 = at(known2, -1);
    p3.flags |= KILN_VFX_WAIT_GUID;
    const KilnVfx h = core_play(1, &p3);
    const float life = 0.25f, other = 9.f;
    core_set_param(h, color, kColor, blue, 4);
    core_set_param(h, lifetime, kFloat, &life, 4);
    core_set_param(h, 0x11, kFloat, &other, 4);
    check(core_get_param(h, color, kColor, c, 4) == KILN_OK && std::memcmp(c, blue, 4) == 0, "pending: the last value set under the name reads back");
    check(core_get_param(h, 0x11, kFloat, &f, 4) == KILN_OK && f == other, "pending: also a name the VFX may not have (its layout is not known yet)");
    check(core_get_param(h, duration, kFloat, &f, 4) == KILN_ERR_NOT_FOUND, "pending: a name nothing was set under: not found (defaults come with the start)");
    check(core_get_param(h, color, kFloat, &f, 4) == KILN_ERR_NOT_FOUND, "pending: another type under that name: not found");
    check(core_get_block(h, blk) == KILN_ERR_NOT_FOUND, "pending: no block before the start");
    core_bind_guid(h, known2);
    ticks(1);
    const FxParams sb = sim_last_start_params();
    check(core_state(h) == KILN_VFX_PLAYING && sb.has == 1 && core_get_block(h, blk) == KILN_OK && same_block(blk, sb.data),
          "start: Kiln's copy is exactly the block the play started with");
    check(sim_instance_block(info(h).instance, game) && same_block(blk, game), "start: and the instance's block");
    check(core_get_param(h, color, kColor, c, 4) == KILN_OK && std::memcmp(c, blue, 4) == 0 && core_get_param(h, lifetime, kFloat, &f, 4) == KILN_OK &&
              f == life && core_get_param(h, duration, kFloat, &f, 4) == KILN_OK && f == 2.f,
          "start: the play's values read back, and the default of what it did not give");
    check(core_get_param(h, 0x11, kFloat, &f, 4) == KILN_ERR_NOT_FOUND, "start: once started, a name the VFX does not have is not found");

    // a VFX that describes no parameters: its block is its (empty) defaults, no name is found
    auto p4 = at(known, -1);
    const KilnVfx z = core_play(1, &p4);
    ticks(1);
    const uint32_t zeros[16] = {};
    check(core_get_block(z, blk) == KILN_OK && same_block(blk, zeros) && core_get_param(z, duration, kFloat, &f, 4) == KILN_ERR_NOT_FOUND,
          "no parameters: the block reads as the VFX's, every name is not found");

    // arguments and unknown handles
    check(core_get_param(a, color, kColor, nullptr, 4) == KILN_ERR_INVALID_ARGUMENT && core_get_param(a, color, kColor, c, 0) == KILN_ERR_INVALID_ARGUMENT &&
              core_get_param(a, color, kColor, blk, 17) == KILN_ERR_INVALID_ARGUMENT && core_get_block(a, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "reads: no out, size 0 or above 16: invalid");
    check(core_get_param(987654, color, kColor, c, 4) == KILN_ERR_NOT_FOUND && core_get_block(987654, blk) == KILN_ERR_NOT_FOUND, "reads: an unknown handle");

    // a stop: not found at once (it reads stopped), and after it ended
    core_stop(a, 0);
    check(core_get_param(a, color, kColor, c, 4) == KILN_ERR_NOT_FOUND && core_get_block(a, blk) == KILN_ERR_NOT_FOUND, "reads: a stop asked for: not found at once");
    ticks(1);
    check(core_state(a) == KILN_VFX_STOPPED && core_get_param(a, color, kColor, c, 4) == KILN_ERR_NOT_FOUND && core_get_block(a, blk) == KILN_ERR_NOT_FOUND,
          "reads: an ended effect: not found");

    // a build where the VFX's parameters can't be read: the effect plays, the reads say not found (nothing is invented)
    sim_resource_table(1);  // the second VFX's record is past the table: its resource is unreadable
    auto p5 = at(known2, -1);
    const KilnVfx u = core_play(1, &p5);
    const float r5 = 4.f;
    core_set_param(u, color, kColor, blue, 4);
    ticks(1);
    check(core_state(u) == KILN_VFX_PLAYING && core_get_block(u, blk) == KILN_ERR_NOT_FOUND && core_get_param(u, color, kColor, c, 4) == KILN_ERR_NOT_FOUND,
          "unreadable layout: the effect plays, its reads are not found");
    check(core_set_param(u, duration, kFloat, &r5, 4) == KILN_OK, "unreadable layout: Set still goes to the game");
    sim_resource_table(kSimKnown);

    // threads: sets and reads from three threads while updates and new instances happen; a read never sees half a value
    {
        auto pt = at(known2, -1);
        const KilnVfx t = core_play(1, &pt);
        ticks(1);
        const uint8_t even[4] = {};  // four equal bytes from the first read on: the VFX's own magenta has two kinds
        core_set_param(t, color, kColor, even, 4);
        std::atomic<bool> stop{false};
        std::atomic<int> torn{0}, reads{0}, last{0};
        std::thread setter([&] {
            for (int k = 1; !stop; ++k) {
                const uint8_t v[4] = {static_cast<uint8_t>(k), static_cast<uint8_t>(k), static_cast<uint8_t>(k), static_cast<uint8_t>(k)};
                core_set_param(t, color, kColor, v, 4);
                last = k;
            }
        });
        std::thread reader([&] {
            while (!stop) {
                uint8_t v[4];
                if (core_get_param(t, color, kColor, v, 4) == KILN_OK) {
                    if (v[0] != v[1] || v[1] != v[2] || v[2] != v[3]) ++torn;
                    ++reads;
                }
            }
        });
        std::thread blocks([&] {
            while (!stop) {
                uint32_t w[16];
                if (core_get_block(t, w) == KILN_OK) {
                    const auto* v = reinterpret_cast<const uint8_t*>(w) + 8;
                    if (v[0] != v[1] || v[1] != v[2] || v[2] != v[3]) ++torn;
                    ++reads;
                }
            }
        });
        for (int i = 0; i < 300; ++i) {
            ticks(1);
            if (i % 7 == 3) sim_renew_instances();
        }
        for (int w = 0; reads < 2 && w < 2000; ++w) std::this_thread::sleep_for(std::chrono::milliseconds(1));  // both readers ran
        stop = true;
        setter.join();
        reader.join();
        blocks.join();
        ticks(1);
        check(torn == 0 && reads > 0, "threads: concurrent sets and reads never see half a value");
        check(core_get_param(t, color, kColor, c, 4) == KILN_OK && c[0] == static_cast<uint8_t>(last.load()) && c[3] == static_cast<uint8_t>(last.load()),
              "threads: the last set wins");
        sim_renew_instances();
        ticks(1);
        check(core_get_block(t, blk) == KILN_OK && sim_instance_block(info(t).instance, game) && same_block(blk, game),
              "threads: after it all, a new instance still equals Kiln's copy");
        core_stop(t, 1);
    }

    for (KilnVfx k : {b, h, z, u}) core_stop(k, 1);
    ticks(1);
}

// ---- the effects' data store (data_store.h): the queue holds as many as the VFX table, preloads stop at what the store has room for,
// and the watch says when they are ready and what stays out ----
static int logged(const char* part, int level = -1) {
    std::lock_guard lk(g_log_mu);
    int n = 0;
    for (const auto& [l, line] : g_log) n += (level < 0 || l == level) && line.find(part) != std::string::npos;
    return n;
}

static void test_usage_warning() {
    const char* warning = "vfx: the game's effect pools";
    sim_set_usage_missing(true);
    ticks(599);
    core_world_ended();
    ticks(1);
    check(!logged(warning), "usage: a new world starts its own wait");
    ticks(599);
    check(logged(warning) == 1, "usage: one warning after 600 unreadable updates");
    sim_set_usage_missing(false);
    ticks(1);
    sim_set_usage_missing(true);
    ticks(605);
    check(logged(warning) == 1, "usage: no second warning after a good update");
    core_world_ended();
    ticks(600);
    check(logged(warning) == 2, "usage: another world can warn again");
    sim_set_usage_missing(false);
    ticks(1);
}

static std::array<uint8_t, 16> nth_guid(uint8_t family, uint32_t n) {
    std::array<uint8_t, 16> g{};
    g[0] = family, g[1] = static_cast<uint8_t>(n), g[2] = static_cast<uint8_t>(n >> 8), g[8] = 0x80, g[15] = 1;
    return g;
}

static void test_data_store(const uint8_t known2[16]) {
    // one effect is held already (the preload above), of 4 KiB: a size that is not known
    const uint64_t before = sim_preloads();
    for (uint32_t i = 0; i < 300; ++i) {
        const auto g = nth_guid(0xa0, i);
        sim_add_known(g.data());
        core_preload(g.data());
    }
    ticks(1);
    check(sim_preloads() == before + 300, "data store: 300 preloads before an update are 300 asked");
    check(logged("effect data: 301 effects stay loaded for the session (1204 KiB)") == 1, "data store: one line for what is held");

    sim_set_data_bytes(1024);
    sim_set_hold_limit(1214 * 1024);
    for (uint32_t i = 0; i < 20; ++i) {
        const auto g = nth_guid(0xb0, i);
        sim_add_known(g.data());
        core_preload(g.data());
    }
    ticks(1);
    check(sim_preloads() == before + 310, "data store: past the limit nothing is held");
    check(logged("effect data: 311 effects stay loaded for the session (1214 KiB), 10 load when they first play") == 1,
          "data store: what is not held is counted");

    sim_set_hold_limit(1215 * 1024);
    core_preload(known2);  // an effect of the game's own counts like a mod's
    const auto last = nth_guid(0xc0, 0);
    sim_add_known(last.data());
    core_preload(last.data());
    ticks(1);
    check(sim_preloads() == before + 311 && logged("effect data: 312 effects stay loaded for the session (1215 KiB), 11 load when they first play") == 1,
          "data store: a game effect that is held counts too");

    // the queue: as many as the larger VFX table has places (Kiln.Blocks preloads every registered effect in one update, up to 2,485 of
    // them), and one warning
    for (uint32_t i = 0; i < 2485; ++i) core_preload(nth_guid(0xd0, i).data());
    check(logged("VFX are waiting already") == 0, "data store: 2,485 preloads fit the queue");
    for (uint32_t i = 0; i < 1700; ++i) core_preload(nth_guid(0xd1, i).data());
    check(logged("vfx: preload: 4096 VFX are waiting already") == 1, "data store: a full queue is said once");
    ticks(1);
    check(logged("vfx: preload: unknown VFX") >= 4096, "data store: 4,096 were queued");

    // the watch: ready once nothing held is pending, then what is pending too long, by name
    datastore::Use use;
    use.size = 1024 * 1024, use.used = 400 * 1024, use.free = use.size - use.used, use.effects = 312, use.most = 312;
    use.pending[0] = uint64_t{1} << 1;  // known2, index 1
    sim_set_data_use(&use);
    g_ms_ahead += 1000;
    ticks(1);
    check(logged("are ready after") == 0, "data store: not ready while a held effect is pending");
    use.pending[0] = 0;
    use.pending[312 / 64] = uint64_t{1} << (312 % 64);  // the 11th of the second lot, which is not held
    sim_set_data_use(&use);
    g_ms_ahead += 1000;
    ticks(1);
    check(logged("effect data: all 312 are ready after ") == 1, "data store: ready");
    g_ms_ahead += 1600;
    ticks(1);
    check(logged("effect data: 'a game effect ") == 1 && logged("is not ready after 1.5 s") == 1, "data store: a pending effect is said");
    core_set_build_hooks(nullptr, nullptr, nullptr, [](const uint8_t*) { return std::string("more-spells:fire_burst"); });
    use.pending[313 / 64] |= uint64_t{1} << (313 % 64);
    sim_set_data_use(&use);
    g_ms_ahead += 1000;
    ticks(1);
    g_ms_ahead += 1600;
    ticks(1);
    check(logged("effect data: 'more-spells:fire_burst' is not ready after 1.5 s") == 1, "data store: with a built VFX's own name");

    // a full store: a warning; an effect that only waits is none
    use.idle = 0, use.used = use.size - 1024, use.free = 1024;
    use.pending[314 / 64] |= uint64_t{1} << (314 % 64);
    sim_set_data_use(&use);
    sim_set_data_missing(5 * 1024);
    g_ms_ahead += 1000;
    ticks(1);
    g_ms_ahead += 1600;
    ticks(1);
    check(logged("effect data: no room for 'more-spells:fire_burst' (5 KiB): the store's 1024 KiB are taken by 312 effects") >= 1 &&
              logged("effect data: no room", KILN_LOG_WARN) == logged("effect data: no room"),
          "data store: no room is a warning");
    check(logged("is not ready after 1.5 s", KILN_LOG_INFO) == logged("is not ready after 1.5 s"), "data store: waiting is none");

    // an effect that takes nothing in the store counts nothing
    sim_set_data_bytes(0);
    const uint64_t held = sim_preloads();
    const auto light = nth_guid(0xe0, 0);
    sim_add_known(light.data());
    core_preload(light.data());
    ticks(1);
    check(sim_preloads() == held + 1 && logged("effect data: 313 effects stay loaded for the session (1215 KiB)") == 1,
          "data store: a full limit does not keep out what takes nothing");

    core_set_build_hooks(nullptr, nullptr, nullptr);
    sim_set_data_use(nullptr);
    sim_set_data_missing(0);
    sim_set_data_bytes(-1);
    sim_set_hold_limit(UINT32_MAX);
}

int main(int argc, char** argv) {
    static_assert(sizeof(KilnVfxPlay) == 128 && sizeof(KilnVfxInfo) == 88 && sizeof(KilnVfxStatus) == 64);
    test_map_rules();
    if (argc > 1) test_real_guids(argv[1]);
    if (argc > 2) test_real_resources(argv[2]);

    uint8_t known[16], known2[16], zero[16] = {}, unknown[16] = {0xde, 0xad, 0xbe, 0xef, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12};
    sim_known_guid(0, known);
    sim_known_guid(1, known2);

    // ---- no game yet ----
    auto p0 = at(known);
    check(core_play(1, &p0) == 0, "no game: play returns none");
    check(core_is_registered(known) == -1, "no game: is_registered says not ready");
    KilnVfxStatus s0 = status();
    check(s0.flags == 0 && s0.updates == 0, "no game: status is all off");

    core_set_game(sim_game());
    KilnVfxStatus s1 = status();
    check((s1.flags & KILN_VFX_SIM) && (s1.flags & KILN_VFX_HAS_GUARD) && (s1.flags & KILN_VFX_HAS_PLAY) && s1.registered == kSimKnown, "sim: status");
    check(core_is_registered(known) == 1 && core_is_registered(unknown) == 0, "is_registered: known and unknown");
    {
        // the resource budget's reading (package 17a S2): the limit is half the slots, as the game's reserve makes 2 x the request
        Registry reg;
        check(sim_game()->registry(nullptr, &reg) && reg.count == kSimKnown && reg.slots == s1.map_capacity && reg.limit * 2ull == reg.slots &&
                  reg.init_state == 2,
              "sim: the registry reads count, slots, limit and state 2");
        check(!sim_game()->registry_missing() && !sim_game()->bytes_missing(), "sim: the budget's reads are there");
    }

    // ---- how long a one-shot runs ----
    VfxLengths len;
    len.kill_seconds = 10;
    check(one_shot_ns(len) == 10'000'000'000, "one-shot: the kill time of the resource");
    len.kill_seconds = 0;
    check(one_shot_ns(len) == kOneShotFallbackNs, "one-shot: a resource that says nothing: the fallback");
    len.duration = 2.f;
    len.lifetime = 1.5f;
    check(one_shot_ns(len) == 3'500'000'000, "one-shot: duration + lifetime when there is no kill time");
    len.kill_seconds = 2;
    check(one_shot_ns(len) == 3'500'000'000, "one-shot: duration + lifetime when longer than the kill time");
    len.kill_seconds = 30;
    check(one_shot_ns(len) == 30'000'000'000, "one-shot: the kill time when longer");
    len = VfxLengths{};
    len.duration = 0.1f;
    check(one_shot_ns(len) == 1'000'000'000, "one-shot: at least 1 s");
    len.kill_seconds = 3600;
    check(one_shot_ns(len) == 60'000'000'000, "one-shot: at most 60 s");

    auto p_len = at(known);
    const KilnVfx h_len = core_play(1, &p_len);
    check(info(h_len).lifetime_ns == 0, "one-shot: not settled before the start");
    ticks(1);
    check(info(h_len).lifetime_ns == 10'000'000'000, "one-shot: the game's resource gives 10 s");
    core_stop(h_len, 1);
    auto p_len2 = at(known2);
    const KilnVfx h_len2 = core_play(1, &p_len2);
    ticks(1);
    check(info(h_len2).lifetime_ns == 3'500'000'000, "one-shot: read from the resource's parameters: 3.5 s");
    core_stop(h_len2, 1);
    auto p_len3 = at(known, 123'000'000);
    const KilnVfx h_len3 = core_play(1, &p_len3);
    ticks(1);
    check(info(h_len3).lifetime_ns == 123'000'000, "a lifetime the caller gave stands");
    core_stop(h_len3, 1);
    auto p_len4 = at(known, -1);
    const KilnVfx h_len4 = core_play(1, &p_len4);
    ticks(1);
    check(info(h_len4).lifetime_ns < 0, "until stop stands");
    core_stop(h_len4, 1);
    ticks(1);

    // ---- a GUID that comes later ----
    KilnVfxPlay wait = at(zero);
    wait.flags |= KILN_VFX_WAIT_GUID;
    const KilnVfx h_w = core_play(1, &wait);
    check(h_w != 0, "a play waiting for its GUID gets a handle");
    ticks(2);
    check(core_state(h_w) == KILN_VFX_PENDING && info(h_w).fx_handle == 0, "it waits, and the game isn't called");
    check(core_bind_guid(h_w, known) == KILN_OK, "bind_guid");
    ticks(1);
    check(core_state(h_w) == KILN_VFX_PLAYING, "the update after the bind starts it");
    core_stop(h_w, 1);
    const KilnVfx h_w2 = core_play(1, &wait);
    core_bind_guid(h_w2, zero);
    check(core_state(h_w2) == KILN_VFX_FAILED && info(h_w2).reason == KILN_VFX_END_UNKNOWN_VFX, "bound to nothing: unknown");
    const KilnVfx h_w3 = core_play(1, &wait);
    core_bind_guid(h_w3, unknown);
    ticks(1);
    check(info(h_w3).reason == KILN_VFX_END_UNKNOWN_VFX, "bound to a GUID the game lacks: Kiln's check still applies");
    const KilnVfx h_w4 = core_play(1, &wait);
    core_stop(h_w4, 0);
    ticks(1);
    check(info(h_w4).reason == KILN_VFX_END_STOPPED, "a stop while it waits");
    check(core_bind_guid(999999, known) == KILN_ERR_NOT_FOUND, "bind_guid of an unknown handle");
    ticks(1);

    // ---- bad arguments ----
    KilnVfxPlay bad = at(known);
    bad.size = 8;
    check(core_play(1, &bad) == 0, "play: a short struct is refused");
    bad = at(zero);
    check(core_play(1, &bad) == 0, "play: the empty GUID is refused");
    bad = at(known);
    bad.flags = 0;
    check(core_play(1, &bad) == 0, "play: neither AT nor ON is refused");
    bad = at(known);
    bad.position.x = 1.0 / 0.0;
    check(core_play(1, &bad) == 0, "play: a position that is not finite is refused");
    bad = at(known);
    bad.flags = KILN_VFX_ON;
    bad.entity = kSimEntity;
    bad.slot = KILN_VFX_SLOTS;
    check(core_play(1, &bad) == 0, "play: a slot out of range is refused");

    // ---- a play goes pending, then playing, then ends ----
    auto p1 = at(known, 50'000'000);  // 50 ms
    const KilnVfx h1 = core_play(1, &p1);
    check(h1 != 0 && core_state(h1) == KILN_VFX_PENDING, "play: a handle at once, pending until the update");
    ticks(1);
    KilnVfxInfo i1 = info(h1);
    check(i1.state == KILN_VFX_PLAYING && i1.fx_handle != 0 && i1.instance != 0 && i1.thread == 7, "update: playing, with the game's handle");
    ticks(5, 20);
    i1 = info(h1);
    check(i1.state == KILN_VFX_STOPPED && i1.reason == KILN_VFX_END_FINISHED, "a lifetime that ran out reads finished");

    // ---- unknown GUID: Kiln's own check ----
    auto p2 = at(unknown);
    const KilnVfx h2 = core_play(1, &p2);
    check(h2 != 0, "an unknown GUID still gets a handle");
    ticks(1);
    KilnVfxInfo i2 = info(h2);
    check(i2.state == KILN_VFX_FAILED && i2.reason == KILN_VFX_END_UNKNOWN_VFX && i2.fx_handle == 0, "unknown GUID: failed, and the game was not called");
    check(status().refused == 0, "Kiln's check is not counted as a guard refusal");

    // ---- the guard in the game's path ----
    auto p3 = at(unknown, -1);
    p3.flags |= KILN_VFX_TEST_FX;
    const KilnVfx h3 = core_play(1, &p3);
    ticks(1);
    check(status().refused == 1, "guard at FxStart: refused, counted");
    KilnVfxInfo i3 = info(h3);
    check(i3.state == KILN_VFX_PLAYING, "guard at FxStart: the game's call returned a handle");
    ticks(1);
    i3 = info(h3);
    check(i3.state == KILN_VFX_STOPPED && i3.reason == KILN_VFX_END_FINISHED, "guard at FxStart: the emptied entry is gone at the next update, no retry for ever");

    KilnVfxPlay p4{};
    p4.size = sizeof p4;
    p4.flags = KILN_VFX_TEST_CREATE;
    std::memcpy(p4.vfx, unknown, 16);
    const KilnVfx h4 = core_play(1, &p4);
    ticks(1);
    check(status().refused == 2, "guard at VfxCreateInstance: refused, counted");
    check(info(h4).state == KILN_VFX_FAILED && info(h4).reason == KILN_VFX_END_UNKNOWN_VFX, "guard at VfxCreateInstance: the game's call returned 0");

    auto p5 = at(known);
    p5.flags |= KILN_VFX_TEST_FX;
    const KilnVfx h5 = core_play(1, &p5);
    ticks(1);
    check(info(h5).state == KILN_VFX_FAILED && info(h5).reason == KILN_VFX_END_REFUSED, "test flags are refused on a GUID the game knows");

    // ---- stop ----
    auto p6 = at(known, -1);
    const KilnVfx h6 = core_play(1, &p6);
    ticks(1);
    check(info(h6).state == KILN_VFX_PLAYING, "a loop plays");
    ticks(5);
    check(info(h6).state == KILN_VFX_PLAYING, "a loop keeps playing");
    check(core_stop(h6, 0) == KILN_OK && core_state(h6) == KILN_VFX_STOPPED, "stop: reads stopped at once");
    ticks(1);
    KilnVfxInfo i6 = info(h6);
    check(i6.state == KILN_VFX_STOPPED && i6.reason == KILN_VFX_END_STOPPED, "stop: done at the next update");
    check(core_stop(h6, 0) == KILN_OK, "stop again: no harm");
    check(core_stop(999999, 0) == KILN_ERR_NOT_FOUND, "stop of an unknown handle: not found");

    auto p7 = at(known, -1);
    const KilnVfx h7 = core_play(1, &p7);
    core_stop(h7, 0);
    ticks(1);
    check(info(h7).state == KILN_VFX_STOPPED && info(h7).fx_handle == 0, "a stop before the update: the game is never called");

    auto p8 = at(known, -1);
    const KilnVfx h8 = core_play(1, &p8);
    ticks(1);
    core_stop(h8, 1);
    ticks(1);
    check(info(h8).state == KILN_VFX_STOPPED, "an immediate stop");

    // ---- attached ----
    KilnVfxPlay on{};
    on.size = sizeof on;
    on.flags = KILN_VFX_ON;
    std::memcpy(on.vfx, known, 16);
    on.entity = kSimEntity;
    on.slot = 8;
    on.lifetime_ns = -1;
    const KilnVfx h9 = core_play(1, &on);
    ticks(1);
    KilnVfxInfo i9 = info(h9);
    check(i9.state == KILN_VFX_PLAYING && (i9.flags & KILN_VFX_INFO_ATTACHED) && i9.position.x == 1.0, "on an entity: attached");
    core_stop(h9, 0);
    ticks(1);

    KilnVfxPlay gone = on;
    gone.entity = 0x70000099;
    const KilnVfx h10 = core_play(1, &gone);
    ticks(1);
    check(info(h10).state == KILN_VFX_FAILED && info(h10).reason == KILN_VFX_END_ENTITY_GONE, "on an entity that does not exist: failed");

    KilnVfxPlay goes = on;
    goes.entity = kSimEntityGoes;
    const KilnVfx h11 = core_play(1, &goes);
    ticks(1);
    check(info(h11).state == KILN_VFX_PLAYING, "on an entity: playing while it lives");
    ticks(40);
    check(info(h11).state == KILN_VFX_STOPPED && info(h11).reason == KILN_VFX_END_ENTITY_GONE, "it ends when the entity goes");

    KilnVfxPlay noslot = on;
    noslot.entity = kSimEntityNoSlot;
    const KilnVfx h_ns = core_play(1, &noslot);
    ticks(2);
    check(info(h_ns).state == KILN_VFX_PLAYING && info(h_ns).instance == 0, "a slot that never resolves: held, no instance");
    const KilnVfx h_ns2 = core_play(1, &noslot);
    ticks(1);
    core_stop(h_ns2, 0);
    ticks(1);
    check(info(h_ns2).reason == KILN_VFX_END_STOPPED, "a stop of an entry without an instance");
    uint32_t leftover = 0;
    check(!sim_game()->lookup(Frame{sim_game(), 1}, info(h_ns2).fx_handle, &leftover), "the stop really released it: the FxController would retry for ever otherwise");
    std::this_thread::sleep_for(std::chrono::milliseconds(5100));
    ticks(1);
    check(info(h_ns).state == KILN_VFX_STOPPED && info(h_ns).reason == KILN_VFX_END_NO_INSTANCE, "no instance after 5 s: Kiln gives up and says why");
    check(!sim_game()->lookup(Frame{sim_game(), 1}, info(h_ns).fx_handle, &leftover), "and releases the entry");

    KilnVfxPlay verify = on;
    verify.flags |= KILN_VFX_AT | KILN_VFX_VERIFY;
    verify.position = KilnVec3{1, 2, 4};
    const KilnVfx h12 = core_play(1, &verify);
    ticks(1);
    check((info(h12).flags & KILN_VFX_INFO_ATTACHED) != 0, "verify: the entity stands where the server said: attached");
    core_stop(h12, 0);
    verify.position = KilnVec3{100, 2, 4};
    const KilnVfx h13 = core_play(1, &verify);
    ticks(1);
    KilnVfxInfo i13 = info(h13);
    check((i13.flags & KILN_VFX_INFO_UNMATCHED) && !(i13.flags & KILN_VFX_INFO_ATTACHED) && i13.state == KILN_VFX_PLAYING, "verify: it stands elsewhere: at the position, not attached");
    core_stop(h13, 0);
    verify.entity = 0x70000099;
    const KilnVfx h14 = core_play(1, &verify);
    ticks(1);
    check((info(h14).flags & KILN_VFX_INFO_UNMATCHED) && info(h14).state == KILN_VFX_PLAYING, "verify: no such entity: at the position");
    core_stop(h14, 0);
    ticks(1);

    check(KILN_VFX_HAS_STRICT_ATTACH == 64u && (status().flags & KILN_VFX_HAS_STRICT_ATTACH) != 0, "status: strict verified attachment advertised in the v1 table");
    // A persistent status can only play on the actual holder. A later snapshot gets another chance.
    KilnVfxPlay aura = verify;
    aura.flags = KILN_VFX_ON | KILN_VFX_VERIFY;
    const KilnVfx absent = core_play(1, &aura);
    aura.entity = kSimEntity;
    const KilnVfx elsewhere = core_play(1, &aura);
    aura.position = KilnVec3{1, 2, 4};
    const KilnVfx present = core_play(1, &aura);
    ticks(1);
    check(info(absent).state == KILN_VFX_FAILED && !info(absent).fx_handle, "status: no entity, no stationary effect");
    check(info(elsewhere).state == KILN_VFX_FAILED && !info(elsewhere).fx_handle, "status: a mismatched entity cannot leave a stationary effect");
    check((info(present).flags & KILN_VFX_INFO_ATTACHED) && info(present).state == KILN_VFX_PLAYING, "status: attach when the holder arrives");
    core_stop(absent, 1);
    core_stop(elsewhere, 1);
    core_stop(present, 1);
    ticks(1);

    // ---- parameters ----
    auto p15 = at(known, -1);
    const KilnVfx h15 = core_play(1, &p15);
    const float radius = 3.5f, radius2 = 7.f;
    check(core_set_param(h15, 0x11, 0x90b5085d, &radius, 4) == KILN_OK, "a parameter before the start is kept");
    check(core_set_param(h15, 0x11, 0x90b5085d, &radius2, 4) == KILN_OK, "a second value of the same name");
    uint8_t big[32] = {};
    check(core_set_param(h15, 0x22, 1, big, sizeof big) == KILN_ERR_INVALID_ARGUMENT, "a parameter over 16 B is refused");
    const uint64_t params_before = sim_params_applied();
    ticks(2);
    float got = 0;
    uint32_t got_hash = 0, got_type = 0;
    sim_last_param(&got_hash, &got_type, &got);
    check(sim_params_applied() == params_before + 1 && got_hash == 0x11 && got_type == 0x90b5085d && got == radius2, "the update applies it once, with the last value");
    check(sim_last_start_params().has == 0, "a VFX that describes no parameters starts without a block");
    core_stop(h15, 0);
    ticks(1);

    // ---- parameters the VFX describes: in the block it starts with, so what spawns at once has them ----
    {
        const uint32_t kFloat = 0x90b5085du, kColor = 0x53039620u;
        auto name = [](const char* s) {
            uint32_t h = 0x811c9dc5u;
            for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
            return h;
        };
        const uint8_t blue[4] = {0x20, 0x40, 0xff, 0xff};
        const float life = 0.25f, other = 9.f;
        // as Kiln.Vfx plays with parameters: held for its GUID, the values, then released
        auto p20 = at(known2, -1);
        p20.flags |= KILN_VFX_WAIT_GUID;
        const KilnVfx h20 = core_play(1, &p20);
        check(core_set_param(h20, name("color"), kColor, blue, 4) == KILN_OK && core_set_param(h20, name("lifetime"), kFloat, &life, 4) == KILN_OK &&
                  core_set_param(h20, 0x11, kFloat, &other, 4) == KILN_OK,
              "start block: three values queued on a held play");
        ticks(1);
        check(core_state(h20) == KILN_VFX_PENDING, "start block: a held play doesn't start before its release");
        check(core_bind_guid(h20, known2) == KILN_OK, "start block: released");
        const uint64_t applied = sim_params_applied();
        ticks(1);
        const FxParams b = sim_last_start_params();
        float duration = 0, lifetime = 0;
        std::memcpy(&duration, reinterpret_cast<const uint8_t*>(b.data) + 0, 4);
        std::memcpy(&lifetime, reinterpret_cast<const uint8_t*>(b.data) + 4, 4);
        check(core_state(h20) == KILN_VFX_PLAYING && b.has == 1, "start block: the VFX starts with a parameter block");
        check(std::memcmp(reinterpret_cast<const uint8_t*>(b.data) + 8, blue, 4) == 0 && lifetime == life, "start block: the colour and the lifetime are in it, where the VFX describes them");
        check(duration == 2.f, "start block: what wasn't given keeps the VFX's default");
        check(sim_params_applied() == applied, "start block: nothing went through VfxSetParameter at the start");
        ticks(1);
        uint32_t h = 0, t = 0;
        float v = 0;
        sim_last_param(&h, &t, &v);
        check(sim_params_applied() == applied + 1 && h == 0x11 && v == other, "start block: a name the VFX doesn't describe still goes to VfxSetParameter, once");
        core_stop(h20, 0);
        ticks(1);

        auto p21 = at(known2, -1);
        const KilnVfx h21 = core_play(1, &p21);
        core_set_param(h21, name("color"), kFloat, &life, 4);  // the right name, the wrong type
        ticks(1);
        check(sim_last_start_params().has == 0, "start block: a value of another type stays out of it");
        core_stop(h21, 0);
        ticks(1);

        uint8_t res[0x200] = {};
        const ResLayout l;
        const int32_t rel = 0x100 - static_cast<int32_t>(l.params);
        const uint32_t two = 2, hash = name("radius");
        std::memcpy(res + l.params, &rel, 4);
        std::memcpy(res + l.params + 4, &two, 4);
        uint8_t* d = res + 0x100;
        std::memcpy(d, &hash, 4), std::memcpy(d + 4, &kFloat, 4), d[8] = 60, d[9] = 4;            // the last word of the block
        std::memcpy(d + 12, &hash, 4), std::memcpy(d + 16, &kFloat, 4), d[20] = 62, d[21] = 4;    // past its end
        VfxParamLayout pl;
        read_params(res, l, &pl);
        check(pl.count == 1 && pl.slots[0].start == 60, "read_params: a description past the 64-byte block is left out");
        FxParams blk{};
        float back = 0;
        check(put_start_param(pl, hash, kFloat, &other, 4, &blk) && !put_start_param(pl, hash, kFloat, &other, 2, &blk) && !put_start_param(pl, hash, kColor, blue, 4, &blk),
              "put_start_param: the name, type and size must all match");
        std::memcpy(&back, reinterpret_cast<const uint8_t*>(blk.data) + 60, 4);
        check(back == other, "put_start_param: written where the description says");
    }

    // ---- owners ----
    auto p16 = at(known, -1);
    const KilnVfx h16 = core_play(5, &p16), h17 = core_play(5, &p16), h18 = core_play(6, &p16);
    ticks(1);
    check(core_stop_owner(5, 0) == 2, "stop_owner: stops that owner's handles");
    ticks(1);
    check(core_state(h16) == KILN_VFX_STOPPED && core_state(h17) == KILN_VFX_STOPPED && core_state(h18) == KILN_VFX_PLAYING, "another owner's keeps playing");

    // ---- a world ending ----
    auto p19 = at(known, -1);
    const KilnVfx h19 = core_play(6, &p19);
    core_world_ended();
    check(core_state(h18) == KILN_VFX_STOPPED && info(h18).reason == KILN_VFX_END_WORLD_ENDED, "world ended: a playing handle ends");
    check(core_state(h19) == KILN_VFX_FAILED && info(h19).reason == KILN_VFX_END_WORLD_ENDED, "world ended: a pending one fails");
    check((status().flags & KILN_VFX_CONTROLLER) == 0, "world ended: no controller until the next update");
    ticks(1);
    check((status().flags & KILN_VFX_CONTROLLER) != 0, "the next world's update: a controller again");

    // ---- no controller: a request waits, then times out ----
    core_world_ended();
    auto p20 = at(known);
    const KilnVfx h20 = core_play(1, &p20);
    check(core_state(h20) == KILN_VFX_PENDING, "no world: pending");
    ticks(1);
    check(core_state(h20) == KILN_VFX_PLAYING, "the next world's update: it starts");
    core_stop(h20, 1);
    ticks(1);

    // ---- many requests from threads ----
    std::vector<KilnVfx> many(400);
    std::vector<std::thread> ts;
    for (int t = 0; t < 4; ++t)
        ts.emplace_back([&, t] {
            auto p = at(known, -1);
            for (int i = 0; i < 100; ++i) many[t * 100 + i] = core_play(9, &p);
        });
    ticks(10);  // the update runs while requests come in
    for (auto& t : ts) t.join();
    ticks(10);
    size_t playing = 0;
    for (auto h : many) playing += core_state(h) == KILN_VFX_PLAYING;
    check(playing == many.size(), "400 requests from 4 threads, during updates: all play, at most 64 starts per update");
    check(status().live == 400, "live count");
    core_stop_owner(9, 1);
    ticks(1);
    check(status().live == 0, "all stopped: live count 0");

    // ---- too many ----
    auto p21 = at(known, -1);
    std::vector<KilnVfx> flood;
    for (int i = 0; i < 17000; ++i) {  // footprints and blood add up: room for thousands, and a bound on a mod that never stops
        const KilnVfx h = core_play(10, &p21);
        if (h) flood.push_back(h);
    }
    check(flood.size() == 16384, "the 16,385th live handle is refused");
    core_stop_owner(10, 1);
    ticks(30);
    check(status().live == 0, "the flood stops");

    // ---- status json ----
    char json[1 << 16];
    size_t n = 0;
    check(core_status_json(nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n > 0, "status_json: says what it needs");
    check(core_status_json(json, sizeof json, &n) == KILN_OK && std::strstr(json, "\"sim\":true") != nullptr, "status_json");

    {
        uint8_t bytes[16];
        std::memset(bytes, 0xab, sizeof bytes);
        sim_resource_table(1);
        check(!sim_game()->read_resource(nullptr, known2, bytes, sizeof bytes) && bytes[0] == 0xab,
              "resource walk refuses an index at table capacity before copying");
        sim_resource_table(2, true);
        check(!sim_game()->read_resource(nullptr, known2, bytes, sizeof bytes) && bytes[0] == 0xab,
              "resource walk refuses a table which shrinks between descriptor reads");
        sim_resource_table(kSimKnown);
        const MapView view = sim_game()->map(nullptr);
        const auto slot = map_slot(view, known2);
        const uint32_t prior = view.values[slot];
        const_cast<uint32_t*>(view.values)[slot] = UINT32_MAX;
        check(!sim_game()->read_resource(nullptr, known2, bytes, sizeof bytes) && bytes[0] == 0xab,
              "resource walk refuses a corrupt slot value without touching the record array");
        const_cast<uint32_t*>(view.values)[slot] = prior;
        check(!sim_game()->read_resource(nullptr, known2, bytes, (1u << 20)+1) && bytes[0] == 0xab,
              "resource walk refuses an oversized served size before copying");
    }
    // ---- preload ----
    check(core_preload(known) == KILN_OK && core_preload(known) == KILN_OK && core_preload(zero) == KILN_ERR_INVALID_ARGUMENT, "preload: queued, twice is no harm, empty refused");
    ticks(1);
    check(sim_preloads() == 1, "preload: the game is asked once");
    core_preload(unknown);
    ticks(1);
    check(sim_preloads() == 1, "preload of an unknown GUID: the game is not asked");

    // ---- a registered VFX the builder turned off, and its update hook ----
    static int build_updates = 0;
    core_set_build_hooks([](void*) { ++build_updates; }, [](const uint8_t*) { return true; }, nullptr);
    check(core_is_registered(known) == 0, "build hook: a refused VFX reads as unknown");
    auto p_off = at(known);
    const KilnVfx h_off = core_play(1, &p_off);
    ticks(1);
    check(info(h_off).state == KILN_VFX_FAILED && info(h_off).reason == KILN_VFX_END_UNKNOWN_VFX, "build hook: a refused VFX does not reach the game");
    check(build_updates > 0, "build hook: runs in the FxController update");
    core_set_build_hooks(nullptr, nullptr, nullptr);
    check(core_is_registered(known) == 1, "build hook: no hook, no refusal");

    // ---- how long a built one-shot runs: the builder knows; anything else keeps the rule ----
    core_set_build_hooks(nullptr, nullptr, [](const uint8_t* g) -> int64_t { return g[15] == 1 ? 917'000'000 : 0; });
    auto p_built = at(known);
    const KilnVfx h_built = core_play(1, &p_built);
    ticks(1);
    check(info(h_built).lifetime_ns == (known[15] == 1 ? 917'000'000 : 10'000'000'000), "built one-shot: the builder's length, below the 1 s floor of the rule");
    core_stop(h_built, 1);
    auto p_rule = at(known2);
    const KilnVfx h_rule = core_play(1, &p_rule);
    ticks(1);
    check(info(h_rule).lifetime_ns == 3'500'000'000, "not a built VFX: the resource's rule stands");
    core_stop(h_rule, 1);
    auto p_given = at(known, 123'000'000);
    const KilnVfx h_given = core_play(1, &p_given);
    ticks(1);
    check(info(h_given).lifetime_ns == 123'000'000, "built one-shot: a lifetime the caller gave stands");
    core_stop(h_given, 1);
    core_set_build_hooks(nullptr, nullptr, nullptr);

    test_usage(known);
    test_usage_warning();
    test_pool_use();
    test_move(known);
    test_resend(known2);
    test_param_reads(known, known2);
    test_data_store(known2);

    // kiln: a client world replaced without a STOPPING (the core's "the previous one stopped without a destroy event")
    // ends the old world's handles at the next STARTED, as its STOPPING would have
    check(!core_client_world_ends(KILN_WORLD_STARTED), "world events: the first client world starting ends nothing");
    check(core_client_world_ends(KILN_WORLD_STARTED), "world events: a second STARTED without a STOPPING ends the world before");
    check(core_client_world_ends(KILN_WORLD_STOPPING), "world events: STOPPING ends the world");
    check(!core_client_world_ends(KILN_WORLD_STARTED), "world events: STARTED after a STOPPING ends nothing more");
    check(core_client_world_ends(KILN_WORLD_STOPPING), "world events: the next STOPPING ends the world");
    std::printf("%d PASS, %d FAIL\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
