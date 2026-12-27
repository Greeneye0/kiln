// SPDX-License-Identifier: MIT
// Production inline_caps() sliced from combat.cpp: verifies steady-state caching (zero kiln.caps lookups per step
// once reported) and immediate re-reporting on runtime fault or state transitions.
#include <atomic>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <string>

#include "kiln_api.h"
#include "services/kiln_caps.h"

namespace {
struct Layout {
    std::string why;
};
Layout g_inline_layout;
std::atomic<bool> g_inline_on{true};
std::atomic<bool> g_inline_faulted{false};
KilnOwner g_owner = 7;

int g_service_calls = 0;
int g_report_calls = 0;
uint32_t g_last_state = UINT32_MAX;
uint32_t g_last_reason = UINT32_MAX;
std::string g_last_text;
bool g_caps_present = false;
KilnCapsApi g_fake_caps{};
KilnApi g_fake_api{};
const KilnApi* g_api = &g_fake_api;

#include "inline_caps_under_test.h"
}  // namespace

int main() {
    int checks = 0, failures = 0;
    auto check = [&](bool ok, const char* what) {
        ++checks;
        if (!ok) {
            ++failures;
            std::printf("FAIL: %s\n", what);
        }
    };

    g_fake_caps.header.size = sizeof g_fake_caps;
    g_fake_caps.report = [](KilnOwner, KilnStr, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        ++g_report_calls;
        g_last_state = state;
        g_last_reason = reason;
        g_last_text.assign(text.ptr ? text.ptr : "", text.len);
        return KILN_OK;
    };
    g_fake_api.service = [](KilnStr, uint32_t) -> const void* {
        ++g_service_calls;
        return g_caps_present ? &g_fake_caps : nullptr;
    };

    // Before kiln.caps is registered: retries cleanly without crashing.
    inline_caps();
    check(g_service_calls == 1 && g_report_calls == 0, "absent kiln.caps retries cleanly");

    // Once kiln.caps is available: 100 steady steps perform exactly 1 service lookup and 1 report.
    g_caps_present = true;
    g_service_calls = 0;
    for (int i = 0; i < 100; ++i) inline_caps();
    check(g_service_calls == 1 && g_report_calls == 1 && g_last_state == KILN_CAP_AVAILABLE &&
              g_last_reason == KILN_CAP_REASON_NONE,
          "100 steady steps query kiln.caps once and report once");

    // Runtime switch off -> takes effect on the very next step without re-querying g_api->service.
    g_inline_layout.why = "hook disabled";
    g_inline_on.store(false, std::memory_order_release);
    inline_caps();
    check(g_service_calls == 1 && g_report_calls == 2 && g_last_state == KILN_CAP_UNAVAILABLE &&
              g_last_reason == KILN_CAP_REASON_SYMBOL_MISSING && g_last_text == "hook disabled",
          "turning inline hits off re-reports immediately on next step using cached caps");

    // Runtime switch back on -> takes effect on the very next step.
    g_inline_on.store(true, std::memory_order_release);
    inline_caps();
    check(g_service_calls == 1 && g_report_calls == 3 && g_last_state == KILN_CAP_AVAILABLE &&
              g_last_reason == KILN_CAP_REASON_NONE,
          "turning inline hits back on re-reports immediately on next step");

    // Worker fault -> takes effect on the very next step, then 100 steady faulted steps do 0 calls.
    g_inline_faulted.store(true, std::memory_order_release);
    inline_caps();
    check(g_service_calls == 1 && g_report_calls == 4 && g_last_state == KILN_CAP_UNAVAILABLE &&
              g_last_reason == KILN_CAP_REASON_FAULTED,
          "inline fault re-reports FAULTED immediately on next step");
    for (int i = 0; i < 100; ++i) inline_caps();
    check(g_service_calls == 1 && g_report_calls == 4, "100 faulted steady steps perform 0 extra calls");

    std::printf("inline_caps_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
