// SPDX-License-Identifier: MIT
// kiln.build's RespectZones check of an edit's box (policy.cpp's zone_denies_box) over kiln.gameplay's own zone table and
// its exact box answer (zones.cpp's zone_box_check). argv[1]: zone_box_cases.txt. No game, no Wine.
#include "../internal.h"
#include "zone_box_table.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <fstream>
#include <limits>
#include <sstream>
#include <string>

namespace kb {
const KilnApi* g_api = nullptr;
const KilnZoneBoxApi* g_zone_box = nullptr;
Features F;
Layout L;
uintptr_t server_world() { return 123; }
bool tick_thread() { return true; }
bool seh_copy(void*, const void*, size_t) { return false; }
std::string last_detail;
void set_detail(const char* format, ...) {
    char b[256];
    va_list args;
    va_start(args, format);
    std::vsnprintf(b, sizeof b, format, args);
    va_end(args);
    last_detail = b;
}
}  // namespace kb

namespace {

int checks = 0, failed = 0;
#define CHECK(x, ...) \
    do {              \
        ++checks;     \
        if (!(x)) { ++failed; std::printf("FAIL %d: ", __LINE__); std::printf(__VA_ARGS__); std::printf("\n"); } \
    } while (0)

constexpr uint32_t kEdit = KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_TERRAFORM;
constexpr uint32_t kMaxTests = 50000 + 4 * 100;  // zones.cpp's bound with four zones in the box

// the reference: does zone_denies refuse one of the two actions at p? (and is `zone` one of the zones it names)
bool denied_at(KilnEntity player, KilnVec3 p, uint32_t zone = 0) {
    bool denied = false, named = false;
    for (uint32_t bit : {KILN_GAMEPLAY_DENY_BUILD, KILN_GAMEPLAY_DENY_TERRAFORM}) {
        const uint32_t z = zt::zone_at(player, p, bit);
        denied = denied || z;
        named = named || (z && z == zone);
    }
    return zone ? named : denied;
}

// the last refusal's witness lies in the box asked about, and zone_denies refuses there with the zone named
bool witnessed(KilnEntity player, uint32_t zone) {
    const KilnVec3 p = zt::at, a = zt::asked_lo, b = zt::asked_hi;
    return zt::found && p.x >= a.x && p.x <= b.x && p.y >= a.y && p.y <= b.y && p.z >= a.z && p.z <= b.z &&
           denied_at(player, p, zone);
}

KilnGameplayZone parse_zone(std::istringstream& in) {
    std::string shape, flags, deny;
    in >> shape >> flags >> deny;
    KilnGameplayZone z{};
    z.size = sizeof z;
    if (flags.find('r') != std::string::npos) z.flags |= KILN_GAMEPLAY_ZONE_SMALLEST_WINS;
    if (flags.find('a') != std::string::npos) z.allowed_steam_ids = &zt::kVisitorSteam, z.allowed_count = 1;
    if (deny.find('B') != std::string::npos) z.deny |= KILN_GAMEPLAY_DENY_BUILD;
    if (deny.find('T') != std::string::npos) z.deny |= KILN_GAMEPLAY_DENY_TERRAFORM;
    if (deny.find('I') != std::string::npos) z.deny |= KILN_GAMEPLAY_DENY_INTERACT;
    if (shape == "box") {
        z.shape = KILN_GAMEPLAY_ZONE_BOX;
        in >> z.min.x >> z.min.y >> z.min.z >> z.max.x >> z.max.y >> z.max.z;
    } else if (shape == "ball") {
        z.shape = KILN_GAMEPLAY_ZONE_SPHERE;
        in >> z.center.x >> z.center.y >> z.center.z >> z.radius;
    } else {
        z.shape = KILN_GAMEPLAY_ZONE_CYLINDER;
        in >> z.center.x >> z.center.z >> z.radius >> z.min.y >> z.max.y;
    }
    return z;
}

void run_cases(const char* path) {
    std::ifstream file(path);
    if (!file) {
        CHECK(false, "cannot read %s", path);
        return;
    }
    std::string line, name;
    std::vector<uint32_t> ids;
    int cases = 0;
    while (std::getline(file, line)) {
        std::istringstream in(line);
        std::string word;
        if (!(in >> word) || word[0] == '#') continue;
        if (word == "case") {
            in >> name;
            zt::clear();
            ids.clear();
            ++cases;
        } else if (word == "z") {
            ids.push_back(zt::add(parse_zone(in)));
            CHECK(ids.back(), "%s: zone refused: %s", name.c_str(), line.c_str());
        } else if (word == "e") {
            std::string expect;
            KilnVec3 lo{}, hi{};
            in >> expect >> lo.x >> lo.y >> lo.z >> hi.x >> hi.y >> hi.z;
            const size_t index = expect == "allow" ? 0 : std::stoul(expect.substr(5));
            const uint32_t want = index ? ids.at(index - 1) : 0;
            const uint32_t got = kb::zone_denies_box(zt::kVisitor, lo, hi, kEdit);
            CHECK(got == want, "%s: %s -> %u (want %u)", name.c_str(), line.c_str(), got, want);
            if (got && got == want)
                CHECK(witnessed(zt::kVisitor, got), "%s: %s: no point of the box backs the refusal", name.c_str(), line.c_str());
        }
    }
    zt::clear();
    std::printf("zone box cases: %d\n", cases);
}

// ---- what one check takes (zones looked at and pieces of the box examined, never time) ----

KilnGameplayZone box_zone(double x0, double y0, double z0, double x1, double y1, double z1, uint32_t flags = 0,
                          bool allowed = false) {
    KilnGameplayZone z{};
    z.size = sizeof z;
    z.deny = kEdit;
    z.shape = KILN_GAMEPLAY_ZONE_BOX;
    z.flags = flags;
    z.min = {x0, y0, z0};
    z.max = {x1, y1, z1};
    if (allowed) z.allowed_steam_ids = &zt::kVisitorSteam, z.allowed_count = 1;
    return z;
}
constexpr uint32_t kRanked = KILN_GAMEPLAY_ZONE_SMALLEST_WINS;
KilnGameplayZone town(double reach = 2000) { return box_zone(-reach, -reach, -reach, reach, reach, reach, kRanked); }
KilnGameplayZone plot(double x0, double y0, double z0, double x1, double y1, double z1) {
    return box_zone(x0, y0, z0, x1, y1, z1, kRanked, true);
}
KilnGameplayZone ball_plot(double x, double y, double z, double r) {
    KilnGameplayZone out = plot(0, 0, 0, 0, 0, 0);
    out.shape = KILN_GAMEPLAY_ZONE_SPHERE;
    out.center = {x, y, z};
    out.radius = r;
    return out;
}
KilnGameplayZone tower_floor(double r, double y0, double y1) {
    KilnGameplayZone out = plot(0, y0, 0, 0, y1, 0);
    out.shape = KILN_GAMEPLAY_ZONE_CYLINDER;
    out.radius = r;
    return out;
}

// one question: the answer expected, the zones looked at and at most `pieces` pieces
void work(const char* name, KilnVec3 lo, KilnVec3 hi, bool denied, uint32_t looked, uint32_t pieces) {
    zt::reset_calls();
    kb::last_detail.clear();
    const uint32_t zone = kb::zone_denies_box(zt::kVisitor, lo, hi, kEdit);
    CHECK((zone != 0) == denied && zt::calls == 1 && zt::looked == looked && zt::pieces <= pieces,
          "work %s: zone %u, %ld questions, %u zones, %u pieces %s", name, zone, zt::calls, zt::looked, zt::pieces,
          kb::last_detail.c_str());
    std::printf("zone box work, %-52s %4u zones %6u pieces %6u tests%s\n", name, zt::looked, zt::pieces, zt::tests,
                zone ? "  refused" : "");
}

void works() {
    zt::clear();
    work("no zones", {0, 0, 0}, {64, 64, 64}, false, 0, 0);
    for (int i = 0; i < 200; ++i) zt::add(box_zone(200 + i * 8.0, 0, 200, 204 + i * 8.0, 8, 204));
    work("200 zones, none near", {0, 0, 0}, {64, 64, 64}, false, 200, 0);
    zt::clear();
    for (int i = 0; i < 200; ++i)
        zt::add(box_zone(40 + (i % 20) * 6.0, 0, (i / 20) * 6.0, 44 + (i % 20) * 6.0, 8, 4 + (i / 20) * 6.0, i % 2 ? kRanked : 0));
    work("200 zones beside a 32 m box, none in it", {0, 0, 0}, {32, 8, 32}, false, 200, 0);
    zt::clear();
    zt::add(box_zone(64, 0, 0, 96, 64, 64));
    work("64 m box flush on a big zone's face", {0, 0, 0}, {64, 64, 64}, false, 1, 0);
    zt::clear();
    zt::add(box_zone(71.1, 3.2, 40.3, 71.35, 3.45, 40.55));
    work("a 25 cm zone beside a 60 m box", {0, 0, 0}, {60, 8, 60}, false, 1, 0);
    work("a 25 cm zone anywhere in an 80 m box", {0, 0, 0}, {80, 80, 80}, true, 1, 0);
    // a building plot of any size in a town, filled to its faces: one piece
    for (const double size : {0.5, 8.0, 64.0, 240.0, 1024.0}) {
        zt::clear();
        zt::add(town());
        zt::add(plot(0, 0, 0, size, size, size));
        char name[64];
        std::snprintf(name, sizeof name, "%g m plot, filled to its faces", size);
        work(name, {0, 0, 0}, {size, size, size}, false, 2, 1);
        if (size >= 8) work("  the same, one cell out of it", {0, 0, 0}, {size + 0.5, size, size}, true, 2, 3);
    }
    zt::clear();
    zt::add(town());
    zt::add(plot(0, 0, 0, 32, 16, 32));
    zt::add(plot(32, 0, 0, 64, 16, 32));
    work("two plots side by side, filled together", {0, 0, 0}, {64, 16, 32}, false, 3, 2);
    zt::clear();
    zt::add(town());
    for (int x = 0; x < 10; ++x)
        for (int z = 0; z < 10; ++z) zt::add(plot(x * 8, 0, z * 8, x * 8 + 8, 8, z * 8 + 8));
    work("10 x 10 plots in a town, filled together", {0, 0, 0}, {80, 8, 80}, false, 101, 300);
    zt::clear();
    zt::add(town());
    zt::add(ball_plot(0, 0, 0, 10));
    work("a dome plot, filled inside", {-5.5, -5.5, -5.5}, {5.5, 5.5, 5.5}, false, 2, 1);
    zt::clear();
    zt::add(town());
    zt::add(tower_floor(10, 0, 8));
    zt::add(tower_floor(10, 8, 16));
    work("two floors of a round tower, filled together", {-5, 1, -5}, {5, 15, 5}, false, 3, 3);
    zt::clear();
    zt::add(town());
    zt::add(ball_plot(10, 10, 10, 6));
    zt::add(ball_plot(16, 10, 10, 6));
    work("two domes that overlap, a box in both together", {9, 9, 9}, {17, 11, 11}, false, 3, 64);
    // the seam of two claims of one kind takes one piece, however little they share
    zt::clear();
    zt::add(town(5000));
    zt::add(ball_plot(10.01 - 1000, 2, 2, 1000));
    zt::add(ball_plot(9.99 + 1000, 2, 2, 1000));
    work("two domes sharing 2 cm over 4 m x 4 m", {7.7, 0, 0}, {12, 4, 4}, false, 3, 1);
    // a dome and a round claim too: over the box's height the dome is as good as upright
    const auto round_claim = [](double x, double z, double r) {
        KilnGameplayZone out = tower_floor(r, -50, 100);
        out.center = {x, 0, z};
        return out;
    };
    zt::clear();
    zt::add(town(5000));
    zt::add(ball_plot(10.01 - 1000, 2, 2, 1000));
    zt::add(round_claim(9.99 + 1000, 2, 1000));
    work("a dome and a round claim sharing 2 cm", {7.6, 0, 0}, {12, 4, 4}, false, 3, 1);
    // three that meet over one spot with `spare` metres each: the only seam that is still split into small pieces
    const auto meet = [&](bool domes, double r, double spare) {
        zt::clear();
        const uint32_t outer = zt::add(town(5000));
        for (int i = 0; i < 3; ++i) {
            const double way = 0.3 + 6.283185307 * i / 3, x = 0.137 + (r - spare) * std::cos(way), z = 0.211 + (r - spare) * std::sin(way);
            zt::add(domes ? ball_plot(x, 2, z, r) : round_claim(x, z, r));
        }
        return outer;
    };
    // the bound: three domes with 6 mm to spare
    meet(true, 1000, 0.006);
    work("three domes meeting with 6 mm to spare (the bound)", {-2, 0, -2}, {2, 4, 2}, true, 4, kMaxTests);
    CHECK(zt::tests >= kMaxTests && zt::tests < kMaxTests + 200 && kb::last_detail.find("too intricate") != std::string::npos,
          "the bound's refusal: %u tests, \"%s\"", zt::tests, kb::last_detail.c_str());
    // the leaf: half a millimetre to spare, so a piece gets to 1 cm undecided and is refused (naming the town)
    const uint32_t outer = meet(false, 20, 0.0005), got = kb::zone_denies_box(zt::kVisitor, {-1, 1, -1}, {1, 3, 1}, kEdit);
    CHECK(got == outer && !zt::found && zt::tests < kMaxTests, "an undecided leaf: %u, %u tests", got, zt::tests);
    zt::clear();
}

// ---- who is asking, and what cannot be asked ----

void actors() {
    zt::clear();
    zt::add(town());
    const uint32_t mine = zt::add(plot(0, 0, 0, 8, 8, 8));
    const KilnVec3 lo{0, 0, 0}, hi{8, 8, 8};
    CHECK(kb::zone_denies_box(zt::kVisitor, lo, hi, kEdit) == 0, "the plot's owner builds in it");
    CHECK(kb::zone_denies_box(zt::kOwner, lo, hi, kEdit) == mine, "another player is refused by the plot");
    CHECK(kb::zone_denies_box(KILN_GAMEPLAY_UNOWNED, lo, hi, kEdit) == mine, "nobody's edit is refused");
    CHECK(kb::zone_denies_box(5000, lo, hi, kEdit) == 0, "an entity that is no player passes, as zone_denies");
    CHECK(kb::zone_denies_box(zt::kOwner, lo, hi, 0) == 0, "no action, no question");
    const double nan = std::numeric_limits<double>::quiet_NaN();
    CHECK(zt::table()->check(zt::kVisitor, {nan, 0, 0}, {8, 8, 8}, kEdit) == KILN_ZONE_BOX_UNDECIDED, "NaN is undecided");
    CHECK(zt::table()->check(zt::kVisitor, {9, 0, 0}, {8, 8, 8}, kEdit) == KILN_ZONE_BOX_UNDECIDED, "inverted is undecided");
    zt::clear();
}

// ---- random zones and boxes against a slow exact answer ----

struct Rng {
    uint64_t s;
    uint64_t next() { s ^= s << 13; s ^= s >> 7; s ^= s << 17; return s; }
    double real(double lo, double hi) { return lo + (hi - lo) * double(next() >> 11) / double(1ull << 53); }
    int pick(int n) { return int(next() % uint64_t(n)); }
    double quarters(int lo, int hi) { return (lo + pick(hi - lo + 1)) * 0.25; }
};

// 1 to 7 zones, plain and SMALLEST_WINS, some allowing the visitor, some the same size as one before (a tie). With
// `boxes`, boxes on quarter metres; else any shape anywhere, from 5 cm up.
void random_zones(Rng& g, bool boxes) {
    std::vector<KilnGameplayZone> zones;
    const int n = 1 + g.pick(7);
    const bool ranked = g.pick(4) != 0;
    for (int i = 0; i < n; ++i) {
        const uint32_t flags = ranked && g.pick(4) != 0 ? kRanked : 0;
        const bool allowed = g.pick(2) == 0;
        KilnGameplayZone z = box_zone(0, 0, 0, 0, 0, 0, flags, allowed);
        if (i && g.pick(5) == 0) {
            const KilnGameplayZone& twin = zones[g.pick(i)];
            z.shape = twin.shape, z.center = twin.center, z.radius = twin.radius, z.min = twin.min, z.max = twin.max;
            if (z.shape == KILN_GAMEPLAY_ZONE_CYLINDER && g.pick(2)) {  // the same round, a lower floor of it
                z.max.y = g.real(twin.min.y, twin.max.y);
                z.min.y = g.real(twin.min.y, z.max.y);
            }
        } else if (boxes) {
            const bool big = g.pick(4) == 0;
            z.min = {g.quarters(-8, 24), g.quarters(-8, 16), g.quarters(-8, 24)};
            if (big) z.min = {-4, -4, -4};
            z.max = {z.min.x + (big ? 16 : g.quarters(1, 24)), z.min.y + (big ? 16 : g.quarters(1, 24)),
                     z.min.z + (big ? 16 : g.quarters(1, 24))};
        } else {
            z.shape = g.pick(3) == 0 ? KILN_GAMEPLAY_ZONE_SPHERE : g.pick(2) ? KILN_GAMEPLAY_ZONE_CYLINDER : KILN_GAMEPLAY_ZONE_BOX;
            const double size = g.pick(4) == 0 ? g.real(0.05, 0.6) : g.pick(3) == 0 ? g.real(6, 14) : g.real(0.5, 5);
            const double x = g.real(-2, 8), y = g.real(-2, 6), w = g.real(-2, 8);
            if (z.shape == KILN_GAMEPLAY_ZONE_BOX) {
                z.min = {x - size / 2, y - size / 2, w - size / 2};
                z.max = {x + g.real(0.05, size), y + g.real(0.05, size), w + g.real(0.05, size)};
            } else {
                z.center = {x, y, w};
                z.radius = size;
                z.min = {0, y - g.real(0.05, size + 1), 0};
                z.max = {0, y + g.real(0.05, size + 1), 0};
            }
        }
        zones.push_back(z);
        CHECK(zt::add(z), "random zone refused");
    }
}

// boxes on quarter metres: membership is constant inside each 0.25 m cell, so the cells' centres give the exact answer
void random_boxes() {
    Rng g{0x1dea5eedbadc0deull};
    int refused = 0;
    uint32_t most = 0;
    constexpr int sets = 2500;
    for (int set = 0; set < sets; ++set) {
        zt::clear();
        random_zones(g, true);
        const KilnVec3 lo{g.quarters(0, 16), g.quarters(0, 12), g.quarters(0, 16)};
        const int nx = 1 + g.pick(20), ny = 1 + g.pick(12), nz = 1 + g.pick(20);
        const KilnVec3 hi{lo.x + nx * 0.25, lo.y + ny * 0.25, lo.z + nz * 0.25};
        const KilnEntity player = g.pick(4) == 0 ? zt::kOwner : zt::kVisitor;
        bool exact = false;
        for (int i = 0; i < nx && !exact; ++i)
            for (int j = 0; j < ny && !exact; ++j)
                for (int k = 0; k < nz && !exact; ++k)
                    exact = denied_at(player, {lo.x + i * 0.25 + 0.125, lo.y + j * 0.25 + 0.125, lo.z + k * 0.25 + 0.125});
        const uint32_t got = kb::zone_denies_box(player, lo, hi, kEdit);
        most = std::max(most, zt::pieces);
        refused += got != 0;
        CHECK((got != 0) == exact, "random boxes %d: %g %g %g .. %g %g %g -> %u, exact says %s", set, lo.x, lo.y, lo.z, hi.x,
              hi.y, hi.z, got, exact ? "denied" : "allowed");
        if (got && exact) CHECK(witnessed(player, got), "random boxes %d: no point backs zone %u", set, got);
    }
    std::printf("zone box random, boxes: %d, %d refused, at most %u pieces\n", sets, refused, most);
}

// any shapes: a refusal must be backed by a point of the box; an allowed box must have none on a lattice or at random
void random_shapes() {
    Rng g{0x5eed0fdeadbeefull};
    int refused = 0, unshown = 0;  // refused without a point: the check could not decide
    uint32_t most = 0;
    constexpr int sets = 2500;
    for (int set = 0; set < sets; ++set) {
        zt::clear();
        random_zones(g, false);
        const KilnVec3 lo{g.quarters(0, 16), g.quarters(0, 12), g.quarters(0, 16)};
        const KilnVec3 hi{lo.x + g.quarters(1, 20), lo.y + g.quarters(1, 12), lo.z + g.quarters(1, 20)};
        const KilnEntity player = g.pick(4) == 0 ? zt::kOwner : zt::kVisitor;
        const uint32_t got = kb::zone_denies_box(player, lo, hi, kEdit);
        most = std::max(most, zt::pieces);
        if (got) {
            ++refused;
            if (got == KILN_ZONE_BOX_UNDECIDED || !zt::found) ++unshown;
            else CHECK(witnessed(player, got), "random shapes %d: no point backs zone %u", set, got);
            continue;
        }
        const double a[3] = {lo.x + 0.01, lo.y + 0.01, lo.z + 0.01}, b[3] = {hi.x - 0.01, hi.y - 0.01, hi.z - 0.01};
        int n[3];
        for (int i = 0; i < 3; ++i) n[i] = static_cast<int>((b[i] - a[i]) / 0.2) + 1;
        bool missed = false;
        KilnVec3 where{};
        for (int i = 0; i <= n[0] && !missed; ++i)
            for (int j = 0; j <= n[1] && !missed; ++j)
                for (int k = 0; k <= n[2] && !missed; ++k) {
                    where = {a[0] + (b[0] - a[0]) * i / n[0], a[1] + (b[1] - a[1]) * j / n[1], a[2] + (b[2] - a[2]) * k / n[2]};
                    missed = denied_at(player, where);
                }
        for (int i = 0; i < 2000 && !missed; ++i) {
            where = {g.real(a[0], b[0]), g.real(a[1], b[1]), g.real(a[2], b[2])};
            missed = denied_at(player, where);
        }
        CHECK(!missed, "random shapes %d: allowed, but denied at %.4f %.4f %.4f", set, where.x, where.y, where.z);
    }
    CHECK(!unshown, "%d of %d refused without a point", unshown, sets);
    std::printf("zone box random, shapes: %d, %d refused (%d without a point), at most %u pieces\n", sets, refused, unshown,
                most);
    zt::clear();
}

// a server's claims: a town, one to six round claims of 5 to 60 m in it that overlap a little round one spot, and digs of
// 0.5 to 8 m there. What the claims leave open has a corner where two of their edges cross, or one crosses the dig's:
// those points, nudged every way, at many heights, find it (a lattice misses a thin one).
void random_claims() {
    Rng g{0xc1a135eedull};
    int refused = 0;
    uint32_t most = 0;
    constexpr int sets = 4000;
    for (int set = 0; set < sets; ++set) {
        zt::clear();
        zt::add(town(300));
        struct Round { double x, y, z, r; bool ball; };
        std::vector<Round> claims;
        const int kinds = g.pick(3), n = 1 + g.pick(6);
        const double turn = g.real(0, 6.28), over = g.real(0, 1.5);
        for (int i = 0; i < n; ++i) {
            const double r = g.pick(2) ? g.real(5, 60) : 5 * (1 + g.pick(12)), way = turn + 6.2831853 * i / n;
            const Round c{(r - over) * std::cos(way), 4, (r - over) * std::sin(way), r, kinds == 2 ? g.pick(2) == 0 : kinds == 1};
            claims.push_back(c);
            KilnGameplayZone z = c.ball ? ball_plot(c.x, c.y, c.z, c.r) : tower_floor(c.r, -20, 40);
            z.center = {c.x, c.y, c.z};
            CHECK(zt::add(z), "claim refused");
        }
        const double w = g.real(0.25, 4), x = g.real(-2, 2), y = 4 + g.real(-2, 2), zc = g.real(-2, 2);
        const KilnVec3 lo{x - w, y - w, zc - w}, hi{x + w, y + w, zc + w};
        const uint32_t got = kb::zone_denies_box(zt::kVisitor, lo, hi, kEdit);
        most = std::max(most, zt::tests);
        refused += got != 0;
        if (got && zt::found) {
            CHECK(witnessed(zt::kVisitor, got), "random claims %d: no point backs zone %u", set, got);
            continue;
        }
        const double a[3] = {lo.x + 0.01, lo.y + 0.01, lo.z + 0.01}, b[3] = {hi.x - 0.01, hi.y - 0.01, hi.z - 0.01};
        bool open = false;
        KilnVec3 where{};
        const auto look = [&](double px, double py, double pz) {
            for (const double e : {0.0, 1e-5, 1e-3})
                for (int k = 0; k < 12 && !open; ++k) {
                    where = {std::clamp(px + e * std::cos(k * 0.5236), a[0], b[0]), py, std::clamp(pz + e * std::sin(k * 0.5236), a[2], b[2])};
                    open = denied_at(zt::kVisitor, where);
                }
        };
        for (int level = 0; level <= 16 && !open; ++level) {
            const double h = a[1] + (b[1] - a[1]) * level / 16;
            std::vector<std::array<double, 3>> cut;  // the claims at this height: x, z, radius
            for (const Round& c : claims)
                if (const double r2 = c.r * c.r - (c.ball ? (h - c.y) * (h - c.y) : 0); r2 > 0) cut.push_back({c.x, c.z, std::sqrt(r2)});
            for (const double px : {a[0], b[0]})
                for (const double pz : {a[2], b[2]}) look(px, h, pz);
            for (size_t i = 0; i < cut.size() && !open; ++i) {
                const auto [cx, cz, r] = cut[i];
                for (const double px : {a[0], b[0]})
                    if (const double q = r * r - (px - cx) * (px - cx); q >= 0) look(px, h, cz + std::sqrt(q)), look(px, h, cz - std::sqrt(q));
                for (const double pz : {a[2], b[2]})
                    if (const double q = r * r - (pz - cz) * (pz - cz); q >= 0) look(cx + std::sqrt(q), h, pz), look(cx - std::sqrt(q), h, pz);
                for (size_t j = i + 1; j < cut.size(); ++j) {
                    const double dx = cut[j][0] - cx, dz = cut[j][1] - cz, d = std::hypot(dx, dz);
                    const double along = (d * d + r * r - cut[j][2] * cut[j][2]) / (2 * d), q = r * r - along * along;
                    if (!(d > 0) || !(q >= 0)) continue;
                    const double s = std::sqrt(q);
                    for (const double e : {s, -s}) {
                        const double px = cx + (along * dx - e * dz) / d, pz = cz + (along * dz + e * dx) / d;
                        if (px > a[0] - 0.01 && px < b[0] + 0.01 && pz > a[2] - 0.01 && pz < b[2] + 0.01) look(px, h, pz);
                    }
                }
            }
        }
        CHECK((got != 0) == open, "random claims %d: %u, but %s (%.4f %.4f %.4f)", set, got,
              open ? "denied there" : "no point is denied", where.x, where.y, where.z);
    }
    std::printf("zone box random, claims: %d, %d refused, at most %u tests\n", sets, refused, most);
    zt::clear();
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        std::printf("usage: zone_box_test <zone_box_cases.txt>\n");
        return 2;
    }
    kb::g_zone_box = zt::table();
    run_cases(argv[1]);
    works();
    actors();
    random_boxes();
    random_shapes();
    random_claims();
    std::printf("zone box: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
