// SPDX-License-Identifier: MIT
// kiln.build's RespectZones check of an edit's box (policy.cpp's zone_denies_box) over kiln.gameplay's own zone table.
// argv[1]: zone_box_cases.txt. No game, no Wine.
#include "../internal.h"
#include "zone_box_table.h"

#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <fstream>
#include <sstream>
#include <string>

namespace kb {
const KilnApi* g_api = nullptr;
const KilnGameplayApi* g_gameplay = nullptr;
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

constexpr uint32_t kEdit = KILN_GAMEPLAY_DENY_BUILD | KILN_GAMEPLAY_DENY_TERRAFORM;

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

void run_cases(const char* path, bool sphere) {
    kb::g_gameplay = zt::table(sphere);
    std::ifstream file(path);
    if (!file) {
        ++failed;
        std::printf("FAIL cannot read %s\n", path);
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
            const KilnGameplayZone z = parse_zone(in);
            ids.push_back(zt::add(z));
            if (!ids.back()) {
                ++failed;
                std::printf("FAIL %s: zone refused: %s\n", name.c_str(), line.c_str());
            }
        } else if (word == "e") {
            std::string expect;
            KilnVec3 lo{}, hi{};
            in >> expect >> lo.x >> lo.y >> lo.z >> hi.x >> hi.y >> hi.z;
            const size_t index = expect == "allow" ? 0 : std::stoul(expect.substr(5));
            const uint32_t want = index ? ids.at(index - 1) : 0;
            const uint32_t got = kb::zone_denies_box(zt::kVisitor, lo, hi, kEdit);
            ++checks;
            // without the sphere check (an older kiln.gameplay) only the 1 cm change holds: zones between the grid's
            // points are still missed, so a refusal is not required there
            const bool ok = sphere ? got == want : want != 0 || got == 0;
            if (!ok) {
                ++failed;
                std::printf("FAIL %s%s: %s -> %u (want %u)\n", name.c_str(), sphere ? "" : " [no sphere check]",
                            line.c_str(), got, want);
            }
        }
    }
    zt::clear();
    std::printf("zone box cases%s: %d\n", sphere ? "" : " [no sphere check]", cases);
}


// ---- what one check costs (zone queries asked, never time) ----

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

// queries asked for one box; `denied`: the answer expected; at most `bound` queries (0: exactly none)
long cost(const char* name, KilnVec3 lo, KilnVec3 hi, bool denied, long bound) {
    zt::reset_calls();
    kb::last_detail.clear();
    const uint32_t zone = kb::zone_denies_box(zt::kVisitor, lo, hi, kEdit);
    const long calls = zt::points + zt::spheres;
    ++checks;
    if ((zone != 0) != denied || calls > bound) {
        ++failed;
        std::printf("FAIL cost %s: zone %u, %ld queries (%s, at most %ld) %s\n", name, zone, calls,
                    denied ? "denied" : "allowed", bound, kb::last_detail.c_str());
    }
    std::printf("zone queries, %-44s %7ld (%ld spheres, %ld points)%s\n", name, calls, zt::spheres, zt::points,
                zone ? " refused" : "");
    return calls;
}

void costs() {
    kb::g_gameplay = zt::table();
    zt::clear();
    cost("no zones", {0, 0, 0}, {64, 64, 64}, false, 2);
    zt::add(box_zone(500, 0, 500, 520, 20, 520));
    cost("64 m box, no zone near", {0, 0, 0}, {64, 64, 64}, false, 2);
    zt::clear();
    zt::add(box_zone(64, 0, 0, 96, 64, 64));
    cost("64 m box flush on a big zone's face", {0, 0, 0}, {64, 64, 64}, false, 32);
    cost("128 m x 128 m x 1 cell, flush below", {0, 0, 0}, {64, 0.5, 128}, false, 32);
    zt::clear();
    zt::add(box_zone(0, -40, 0, 64, 0, 64));
    cost("64 m box standing on a zone's top", {0, 0, 0}, {64, 64, 64}, false, 32);
    zt::clear();
    zt::add(box_zone(-10, -10, -10, 100, 100, 100));
    cost("64 m box wholly inside a zone", {0, 0, 0}, {64, 64, 64}, true, 4);
    zt::clear();
    for (int i = 0; i < 200; ++i) zt::add(box_zone(200 + i * 8.0, 0, 200, 204 + i * 8.0, 8, 204));
    cost("200 zones, none near", {0, 0, 0}, {64, 64, 64}, false, 2);
    zt::clear();
    for (int i = 0; i < 200; ++i) {
        const double x = (i % 20) * 6.0 - 28, z = (i / 20) * 12.0 - 28;
        if (x + 4 > 0 && x < 32 && z + 4 > 0 && z < 32) continue;  // none in the box
        zt::add(box_zone(x, 0, z, x + 4, 8, z + 4));
    }
    cost("200 zones round a 32 m box, none in it", {0, 0, 0}, {32, 8, 32}, false, 40000);
    // two zones flush at once: the parts along both faces are split, then decided by their corners
    zt::clear();
    zt::add(box_zone(-10, 0, 0, 0, 8, 8));
    zt::add(box_zone(8, 0, 0, 18, 8, 8));
    cost("8 m box filling the gap between two zones", {0, 0, 0}, {8, 8, 8}, false, 60000);
    zt::clear();
    zt::add(box_zone(0, -8, 0, 32, 0, 32));
    zt::add(box_zone(-8, 0, 0, 0, 16, 32));
    cost("8 m box in a corner of two zones", {0, 0, 0}, {8, 8, 8}, false, 30000);
    zt::clear();
    zt::add(box_zone(-32, -32, -32, 64, 64, 64, KILN_GAMEPLAY_ZONE_SMALLEST_WINS));
    zt::add(box_zone(0, 0, 0, 8, 8, 8, KILN_GAMEPLAY_ZONE_SMALLEST_WINS, true));
    cost("8 m plot in a town, filled to its faces", {0, 0, 0}, {8, 8, 8}, false, 60000);
    cost("the plot's middle", {2, 2, 2}, {6, 6, 6}, false, 4);
    cost("one cell out of the plot", {0, 0, 0}, {8.5, 8, 8}, true, 2000);
    zt::clear();
    zt::add(box_zone(-64, -64, -64, 128, 128, 128, KILN_GAMEPLAY_ZONE_SMALLEST_WINS));
    zt::add(box_zone(0, 0, 0, 16, 8, 16, KILN_GAMEPLAY_ZONE_SMALLEST_WINS, true));
    cost("16 x 8 x 16 m plot filled to its faces", {0, 0, 0}, {16, 8, 16}, false, kb::kZoneQueries);
    zt::clear();
    zt::add(box_zone(-64, -64, -64, 128, 128, 128, KILN_GAMEPLAY_ZONE_SMALLEST_WINS));
    zt::add(box_zone(0, 0, 0, 64, 16, 64, KILN_GAMEPLAY_ZONE_SMALLEST_WINS, true));
    cost("64 x 16 x 64 m plot filled to its faces", {0, 0, 0}, {64, 16, 64}, true, kb::kZoneQueries);
    cost("  the same, one cell clear of its faces", {0.5, 0.5, 0.5}, {63.5, 15.5, 63.5}, false, 40000);
    zt::clear();
    zt::add(box_zone(33.1, 3.1, 55.6, 33.3, 3.3, 55.8));
    cost("a 20 cm zone in an 80 m box", {0, 0, 0}, {80, 8, 80}, true, 1000);
    // the bound: a box this size filling the gap between two zones needs more queries than one edit may ask
    zt::clear();
    zt::add(box_zone(-10, 0, 0, 0, 256, 256));
    zt::add(box_zone(0.5, 0, 0, 10, 256, 256));
    cost("256 m x 256 m x 1 cell between two zones", {0, 0, 0}, {0.5, 256, 256}, true, kb::kZoneQueries);
    ++checks;
    if (kb::last_detail.find("too intricate") == std::string::npos) {
        ++failed;
        std::printf("FAIL the query bound's refusal says: %s\n", kb::last_detail.c_str());
    }
    // a shared budget: the second box of an edit gets what the first left
    zt::clear();
    zt::add(box_zone(64, 0, 0, 96, 64, 64));
    long left = 3;
    ++checks;
    if (kb::zone_denies_box(zt::kVisitor, {0, 0, 0}, {64, 64, 64}, kEdit, &left) != ~0u || left != 0) {
        ++failed;
        std::printf("FAIL an edit's query budget is shared (left %ld)\n", left);
    }
    // the box round a write_blocks call's blocks: one query per action when nothing is near
    zt::clear();
    zt::add(box_zone(500, 0, 500, 520, 20, 520));
    left = kb::kZoneQueries;
    ++checks;
    if (!kb::zone_box_clear(zt::kVisitor, {0, 0, 0}, {64, 64, 64}, kEdit, &left) || left != kb::kZoneQueries - 2) {
        ++failed;
        std::printf("FAIL zone_box_clear away from zones\n");
    }
    ++checks;
    if (kb::zone_box_clear(zt::kVisitor, {470, 0, 470}, {534, 64, 534}, kEdit, &left)) {
        ++failed;
        std::printf("FAIL zone_box_clear round a zone\n");
    }
    zt::clear();
}

// ---- random zones and boxes against a slow exact answer ----

struct Rng {
    uint64_t s;
    uint64_t next() { s ^= s << 13; s ^= s >> 7; s ^= s << 17; return s; }
    double real(double lo, double hi) { return lo + (hi - lo) * double(next() >> 11) / double(1ull << 53); }
    int pick(int n) { return int(next() % uint64_t(n)); }
    double cells(int lo, int hi) { return (lo + pick(hi - lo + 1)) * 0.5; }
};

// does the zone's solid meet the box [lo, hi] (touching counts)?
bool meets(const KilnGameplayZone& z, const double lo[3], const double hi[3]) {
    const auto near = [&](int a, double v) { return std::clamp(v, lo[a], hi[a]); };
    if (z.shape == KILN_GAMEPLAY_ZONE_BOX)
        return lo[0] <= z.max.x && hi[0] >= z.min.x && lo[1] <= z.max.y && hi[1] >= z.min.y && lo[2] <= z.max.z &&
               hi[2] >= z.min.z;
    const double dx = near(0, z.center.x) - z.center.x, dz = near(2, z.center.z) - z.center.z;
    if (z.shape == KILN_GAMEPLAY_ZONE_SPHERE) {
        const double dy = near(1, z.center.y) - z.center.y;
        return dx * dx + dy * dy + dz * dz <= z.radius * z.radius;
    }
    return dx * dx + dz * dz <= z.radius * z.radius && lo[1] <= z.max.y && hi[1] >= z.min.y;
}

KilnGameplayZone random_zone(Rng& g, uint32_t flags, bool allowed, bool on_cells) {
    KilnGameplayZone z = box_zone(0, 0, 0, 0, 0, 0, flags, allowed);
    z.shape = g.pick(3) == 0 ? KILN_GAMEPLAY_ZONE_SPHERE : g.pick(2) ? KILN_GAMEPLAY_ZONE_CYLINDER : KILN_GAMEPLAY_ZONE_BOX;
    const double size = g.pick(3) == 0 ? g.real(0.05, 0.6) : g.real(0.5, 8);
    const double x = g.real(-4, 28), y = g.real(-4, 16), w = g.real(-4, 28);
    if (z.shape == KILN_GAMEPLAY_ZONE_BOX) {
        z.min = {x, y, w};
        z.max = {x + size, y + g.real(0.05, 8), w + g.real(0.05, 8)};
        if (on_cells) {
            z.min = {std::floor(x * 2) / 2, std::floor(y * 2) / 2, std::floor(w * 2) / 2};
            z.max = {z.min.x + g.cells(1, 16), z.min.y + g.cells(1, 16), z.min.z + g.cells(1, 16)};
        }
    } else {
        z.center = {x, y, w};
        z.radius = size;
        z.min = {0, y - g.real(0.05, 4), 0};
        z.max = {0, y + g.real(0.05, 4), 0};
    }
    return z;
}

void random_cases() {
    kb::g_gameplay = zt::table();
    Rng g{0x1dea5eedbadc0deull};
    int compared = 0, denied = 0, most = 0;
    for (int set = 0; set < 1500; ++set) {
        zt::clear();
        const bool ranked = set % 3 == 2, on_cells = set % 2 == 0;
        std::vector<KilnGameplayZone> zones;
        const int n = 1 + g.pick(6);
        for (int i = 0; i < n; ++i) {
            const bool flagged = ranked && g.pick(3) != 0;
            zones.push_back(random_zone(g, flagged ? KILN_GAMEPLAY_ZONE_SMALLEST_WINS : 0, flagged && g.pick(2), on_cells));
            zt::add(zones.back());
        }
        const KilnVec3 lo{g.cells(0, 40), g.cells(0, 16), g.cells(0, 40)};
        const KilnVec3 hi{lo.x + g.cells(1, 24), lo.y + g.cells(1, 12), lo.z + g.cells(1, 24)};
        const double outer_lo[3] = {lo.x, lo.y, lo.z}, outer_hi[3] = {hi.x, hi.y, hi.z};
        const double inner_lo[3] = {lo.x + 0.01, lo.y + 0.01, lo.z + 0.01}, inner_hi[3] = {hi.x - 0.01, hi.y - 0.01, hi.z - 0.01};
        bool must = false, may = false;
        if (!ranked) {
            for (const auto& z : zones) {
                must = must || meets(z, inner_lo, inner_hi);
                may = may || meets(z, outer_lo, outer_hi);
            }
        } else {  // smallest wins: the points of a 0.1 m lattice (a denied one must refuse; else either answer)
            may = true;
            const auto along = [](double a, double b, int i, int steps) { return a + (b - a) * i / steps; };
            const int nx = int((inner_hi[0] - inner_lo[0]) / 0.1) + 1, ny = int((inner_hi[1] - inner_lo[1]) / 0.1) + 1,
                      nz = int((inner_hi[2] - inner_lo[2]) / 0.1) + 1;
            if (double(nx) * ny * nz > 400000) continue;
            for (int i = 0; i <= nx && !must; ++i)
                for (int j = 0; j <= ny && !must; ++j)
                    for (int k = 0; k <= nz && !must; ++k) {
                        const KilnVec3 p{along(inner_lo[0], inner_hi[0], i, nx), along(inner_lo[1], inner_hi[1], j, ny),
                                         along(inner_lo[2], inner_hi[2], k, nz)};
                        uint32_t zone = 0;
                        must = kb::g_gameplay->zone_denies(zt::kVisitor, p, KILN_GAMEPLAY_DENY_BUILD, &zone);
                    }
        }
        zt::reset_calls();
        const uint32_t got = kb::zone_denies_box(zt::kVisitor, lo, hi, kEdit);
        most = std::max(most, int(zt::points + zt::spheres));
        ++compared, ++checks;
        denied += got != 0;
        if ((must && !got) || (!may && got)) {
            ++failed;
            std::printf("FAIL random set %d%s: box %g %g %g .. %g %g %g -> %u, exact says %s\n", set, ranked ? " ranked" : "",
                        lo.x, lo.y, lo.z, hi.x, hi.y, hi.z, got, must ? "denied" : "allowed");
        }
    }
    zt::clear();
    std::printf("zone box random: %d boxes, %d refused, at most %d queries\n", compared, denied, most);
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        std::printf("usage: zone_box_test <zone_box_cases.txt>\n");
        return 2;
    }
    run_cases(argv[1], true);
    run_cases(argv[1], false);  // an older kiln.gameplay: the grid, with the 1 cm change
    costs();
    random_cases();
    std::printf("zone box: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
