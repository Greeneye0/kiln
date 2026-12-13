// SPDX-License-Identifier: MIT
// kiln#271 (0.2.0-dev.33): dualsense.cpp's start and scan loop on the host (extracted by tests/dualsense_test.sh) over the
// real Manager and a fake transport. Wine/Proton players see no behaviour change: under Wine the Windows HID route is
// refused before any library, thread or capability probe.
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "../dualsense.h"
#include "services/kiln_caps.h"

static int g_fails = 0, g_checks = 0;
#define CHECK(c)                                                                \
    do {                                                                        \
        ++g_checks;                                                             \
        if (!(c)) {                                                             \
            ++g_fails;                                                          \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);            \
        }                                                                       \
    } while (0)

namespace kui {
using DWORD = uint32_t;
using HANDLE = void*;
#define WINAPI
#define FALSE false
#define logf(...) ((void)0)
constexpr DWORD kScanMs = 1000;

// ---- the process around dualsense.cpp ----
static bool g_wine = false;
[[maybe_unused]] static bool under_wine() { return g_wine; }
static bool input_attached() { return true; }
static uint64_t GetTickCount64() { return 100; }
static int g_threads = 0, g_events = 0, g_loads = 0;
static HANDLE CreateEventW(void*, bool, bool, void*) { return ++g_events, reinterpret_cast<HANDLE>(1); }
static HANDLE CreateThread(void*, size_t, DWORD (*)(void*), void*, DWORD, void*) {
    return ++g_threads, reinterpret_cast<HANDLE>(2);
}
static void CloseHandle(HANDLE) {}
static std::atomic<bool> g_exit{false};
static void WaitForSingleObject(HANDLE, DWORD) { g_exit = true; }  // one scan per call of scan_thread

struct Row {
    unsigned state, reason;
    std::string text;
};
static std::vector<std::pair<std::string, Row>> g_rows;
static void report_row(const char* name, unsigned state, unsigned reason, const std::string& text) {
    g_rows.push_back({name, {state, reason, text}});
}
static void report_rows() {}

// XInput as input.cpp sees it: the game's polls, and the probe dualsense.cpp may ask for.
static uint32_t g_polled = 0, g_probe_answer = 0, g_probed = 0;
static int g_probes = 0;
static uint32_t input_probe_xinput(bool wired = true) {
    if (!wired) return g_probed = 0, 0u;
    ++g_probes;
    const uint32_t arrived = g_probe_answer & ~g_probed & ~g_polled;
    g_probed = g_probe_answer;
    return arrived;
}
static uint32_t input_xinput_connected_mask() { return g_polled | g_probed; }
static bool steam_overlay() { return false; }
static void dualsense_devices_changed() {}
static void rumble_pad_connected(uint32_t) {}
static void input_pad_moved(uint32_t) {}
[[maybe_unused]] static const char* dualsense_slot_name(uint32_t) { return "slot"; }

struct FakePort final : ds::Port {
    uint32_t write(const uint8_t*, size_t) override { return 0; }
    void stop() override {}
};

struct Hid {
    bool load(std::string*) { return ++g_loads, true; }
    void release_failed_start() {}
};

static std::vector<ds::Device> g_devices;
static std::vector<std::string> g_opened;
struct WinTransport final : ds::Transport {
    explicit WinTransport(const Hid&) {}
    decltype(std::declval<ds::Transport&>().enumerate()) enumerate() override { return g_devices; }
    std::shared_ptr<ds::Port> open(const ds::Device& d, uint64_t, uint32_t*) override {
        g_opened.push_back(d.path);
        return std::make_shared<FakePort>();
    }
};

// dualsense.cpp's state
static std::mutex g_start_mu;
static Hid g_hid;
static WinTransport* g_transport = nullptr;
static HANDLE g_wake = nullptr, g_thread = nullptr;
static std::atomic<int> g_state{0};
static std::string g_why;
static std::mutex g_focus_mu;
static bool g_foreground = true;
static ds::Manager* g_mgr = nullptr;

#include "dualsense_wine_why.inc"
#include "dualsense_attached.inc"
#include "dualsense_scan.inc"
#include "dualsense_start.inc"

static void reset() {
    if (g_mgr) g_mgr->shutdown();
    delete g_mgr;
    delete g_transport;
    g_mgr = nullptr;
    g_transport = nullptr;
    g_wake = g_thread = nullptr;
    g_state = 0;
    g_exit = false;
    g_why.clear();
    g_rows.clear();
    g_devices.clear();
    g_opened.clear();
    g_polled = g_probe_answer = g_probed = 0;
    g_probes = g_threads = g_events = g_loads = 0;
}
}  // namespace kui

using namespace kui;

int main() {
    // Wine/Proton: refused at attach and at the first rumble or touch call. No HID library, thread or probe.
    {
        g_wine = true;
        dualsense_attached();
        CHECK(g_rows.size() == 2 && g_rows[0].second.state == KILN_CAP_UNAVAILABLE &&
              g_rows[0].second.text.find("Wine") != std::string::npos);
        g_rows.clear();
        CHECK(!dualsense_start());
        CHECK(g_state == 2 && g_loads == 0 && g_threads == 0 && g_events == 0 && !g_mgr && g_probes == 0);
        CHECK(g_rows.size() == 2 && g_rows[1].first == "ui.pad_touch" && g_rows[1].second.state == KILN_CAP_UNAVAILABLE &&
              g_rows[1].second.reason == KILN_CAP_REASON_SERVICE_MISSING && g_rows[1].second.text.find("Wine") != std::string::npos);
        CHECK(!dualsense_start() && g_loads == 0);  // decided once
        g_wine = false;
        reset();
    }
    std::printf("dualsense_start_test: %d checks, %d failed\n", g_checks, g_fails);
    return g_fails ? EXIT_FAILURE : EXIT_SUCCESS;
}
