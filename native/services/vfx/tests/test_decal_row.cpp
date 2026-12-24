// SPDX-License-Identifier: MIT
// Unit test for report_decals_row() extracted from native/services/vfx/boot.cpp.
#include <cstdint>
#include <cstdio>
#include <mutex>
#include <string>

#include "kiln_api.h"
#include "services/kiln_caps.h"

namespace {
struct Row {
    std::string off;
    uint32_t reason = KILN_CAP_REASON_NONE;
};
struct FakeApi {
    uint32_t current_side = KILN_SIDE_CLIENT;
    uint32_t side() const { return current_side; }
};
struct FakeModules {
    std::string grass_off;
};

FakeApi g_fake_api;
FakeApi* g_api = &g_fake_api;
Row g_registration_row;
std::mutex g_rows_mu;
bool g_rows_started = false;
std::mutex g_mu;
std::string g_skip_decals;
uint32_t g_skip_decals_reason = KILN_CAP_REASON_FAULTED;
FakeModules g_modules;

struct Reported {
    unsigned calls = 0;
    std::string name;
    Row row;
    std::string on;
} g_reported;

void report_row(const char* name, const Row& row, const char* on = nullptr) {
    ++g_reported.calls;
    g_reported.name = name ? name : "";
    g_reported.row = row;
    g_reported.on = on ? on : "";
}

#include "decal_row_impl.inc"

unsigned g_checks = 0, g_failures = 0;
void check(bool ok, const std::string& what) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::printf("FAIL %s\n", what.c_str());
    }
}
}  // namespace

int main() {
    // Not started yet: reports nothing.
    g_rows_started = false;
    report_decals_row();
    check(g_reported.calls == 0, "before rows start, report_decals_row does nothing");

    g_rows_started = true;
    g_registration_row = {};

    // Client, normal: names surfaces, following entities and grass flattening.
    g_fake_api.current_side = KILN_SIDE_CLIENT;
    g_skip_decals.clear();
    g_modules.grass_off.clear();
    report_decals_row();
    check(g_reported.calls == 1 && g_reported.name == "vfx.decals" && g_reported.row.off.empty() &&
              g_reported.on.find("surfaces") != std::string::npos &&
              g_reported.on.find("following") != std::string::npos &&
              g_reported.on.find("grass flattening") != std::string::npos,
          "client normal text describes surfaces, following entities and grass flattening: " + g_reported.on);

    // Client, grass flattening off: stays available, names the reason grass flattening is off.
    g_modules.grass_off = "grass slot changed";
    report_decals_row();
    check(g_reported.calls == 2 && g_reported.row.off.empty() &&
              g_reported.on.find("grass flattening is off: grass slot changed") != std::string::npos,
          "client grass-off text explains grass flattening is off: " + g_reported.on);
    g_modules.grass_off.clear();

    // Dedicated server: must NOT say the server builds them; says it builds no effects and relays to Kiln clients.
    g_fake_api.current_side = KILN_SIDE_SERVER;
    report_decals_row();
    check(g_reported.calls == 3 && g_reported.row.off.empty() &&
              g_reported.on.find("builds them") == std::string::npos &&
              g_reported.on.find("builds no effects") != std::string::npos &&
              g_reported.on.find("relays") != std::string::npos,
          "dedicated server text says server builds no effects and relays decal plays: " + g_reported.on);

    // Decals off via config / layout mismatch: unavailable with the reason.
    g_fake_api.current_side = KILN_SIDE_CLIENT;
    g_skip_decals = "kiln/config/vfx.json \"decals\": false";
    g_skip_decals_reason = KILN_CAP_REASON_POLICY;
    report_decals_row();
    check(g_reported.calls == 4 && !g_reported.row.off.empty() &&
              g_reported.row.reason == KILN_CAP_REASON_POLICY &&
              g_reported.row.off.find("kiln/config/vfx.json") != std::string::npos,
          "off state reports reason and policy code: " + g_reported.row.off);

    std::printf("decal row: %u checks, %u failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
