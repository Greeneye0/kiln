// SPDX-License-Identifier: MIT
// kiln#271 (0.2.0-dev.33.3): dualsense.cpp's start and scan loop on the host (extracted by tests/dualsense_test.sh) over the
// real Manager and a fake transport. Players without a wired DualSense and Wine/Proton players see no behaviour change:
// under Wine the Windows HID route is refused before any library, thread or capability probe, and without a wired
// DualSense the scan never asks XInput for occupancy (so the active controller and reconnect notices stay the game's
// polls). With one listed, XInput is probed before the device is placed.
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
static uint32_t input_probe_xinput(bool wired) {
    if (!wired) return g_probed = 0, 0u;
    ++g_probes;
    const uint32_t arrived = g_probe_answer & ~g_probed & ~g_polled;
    g_probed = g_probe_answer;
    return arrived;
}
static uint32_t input_xinput_connected_mask() { return g_polled | g_probed; }
static bool g_steam = false;
static bool steam_overlay() { return g_steam; }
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
static std::atomic<bool> g_wanted{false};
constexpr const char* kBluetoothHid = "KBT";
static std::string g_why;
static std::mutex g_focus_mu;
static bool g_foreground = true;
static ds::Manager* g_mgr = nullptr;

#include "dualsense_wine_why.inc"
#include "dualsense_attached.inc"
#include "dualsense_scan.inc"
#include "dualsense_start.inc"
#include "dualsense_place.inc"

static void reset() {
    if (g_mgr) g_mgr->shutdown();
    delete g_mgr;
    delete g_transport;
    g_mgr = nullptr;
    g_transport = nullptr;
    g_wake = g_thread = nullptr;
    g_state = 0;
    g_wanted = g_steam = false;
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

static ds::Device usb(const std::string& path) {
    ds::Device d;
    d.path = path;
    d.usb_parent = true;
    d.vid = ds::kSony;
    d.pid = ds::kDualSense;
    d.page = ds::kPageDesktop;
    d.usage = ds::kUsageGamepad;
    d.in_len = ds::kUsbInputLen;
    d.out_len = ds::kUsbOutputLen;
    return d;
}

int main() {
    // Wine/Proton: refused at attach and at the first rumble or touch call. No HID library, thread or probe.
    {
        g_wine = true;
        dualsense_attached();
        CHECK(g_rows.size() == 3 && g_rows[0].second.state == KILN_CAP_UNAVAILABLE &&
              g_rows[0].second.text.find("Wine") != std::string::npos);
        g_rows.clear();
        CHECK(!dualsense_start());
        CHECK(g_state == 2 && g_loads == 0 && g_threads == 0 && g_events == 0 && !g_mgr && g_probes == 0);
        CHECK(g_rows.size() == 3 && g_rows[2].first == "ui.pad_touch" && g_rows[2].second.state == KILN_CAP_UNAVAILABLE &&
              g_rows[2].second.reason == KILN_CAP_REASON_SERVICE_MISSING && g_rows[2].second.text.find("Wine") != std::string::npos);
        CHECK(!dualsense_start() && g_loads == 0);  // decided once
        g_wine = false;
        reset();
    }
    // Windows without a wired DualSense: the scan runs, but XInput is never probed. A controller the game has not
    // polled stays invisible to Kiln, exactly as before this backend.
    {
        dualsense_attached();
        CHECK(g_rows.size() == 3 && g_rows[0].second.state == KILN_CAP_PENDING);
        CHECK(dualsense_start() && g_state == 1 && g_threads == 1 && g_mgr);
        g_probe_answer = 1;  // an XInput pad the game has not polled yet
        g_probed = 1;        // and a stale mask from an earlier scan with a DualSense
        scan_thread(nullptr);
        CHECK(g_probes == 0 && g_probed == 0 && input_xinput_connected_mask() == 0 && g_opened.empty());
        reset();
    }
    // A wired DualSense listed: XInput is probed before placement, so the pad avoids an unpolled XInput slot.
    {
        CHECK(dualsense_start());
        g_devices = {usb("\\\\?\\hid#vid_054c&pid_0ce6#wired")};
        g_probe_answer = 1;
        scan_thread(nullptr);
        CHECK(g_probes == 1 && g_opened.size() == 1 && g_mgr->status(1) == ds::Slot::Ready &&
              g_mgr->status(0) == ds::Slot::Occupied);
        // Unplugged: the next scans probe while the old port retires, then stop probing and clear the mask.
        g_devices.clear();
        g_exit = false;
        scan_thread(nullptr);
        g_exit = false;
        scan_thread(nullptr);
        CHECK(g_mgr->open_ports() == 0 && g_probed == 0);
        reset();
    }
    // The game reads a DualSense: that alone starts the scan, on the UI thread, and the scan says which slot is its.
    {
        const std::string p = "\\\\?\\hid#vid_054c&pid_0ce6#wired";
        g_devices = {usb(p)};
        dualsense_after_frame();
        CHECK(g_state == 0);  // nobody reads one: no scan
        CHECK(dualsense_place("\\\\?\\hid#" + std::string(kBluetoothHid) + "#x", -1, 0) == ds::Manager::kNotServed && !g_wanted);
        CHECK(dualsense_place(p, -1, 0) == ds::Manager::kNoPlace && g_state == 0 && g_loads == 0);  // not on this thread
        dualsense_after_frame();
        CHECK(g_state == 1 && g_threads == 1 && dualsense_place(p, -1, 0) == ds::Manager::kNoPlace);  // no scan yet
        g_polled = 1;
        scan_thread(nullptr);
        CHECK(dualsense_place(p, -1, 0) == 1);
        g_steam = true;  // Steam's overlay came: its XInput pad may be this DualSense, also before the next scan
        CHECK(dualsense_place(p, 1, 0) == ds::Manager::kNoPlace);
        g_steam = false;
        CHECK(dualsense_place(p, 1, 0) == 1);
        reset();
    }
    // No scan here (Wine/Proton): the slot it has, else the lowest one nobody has; none while Steam may present it.
    {
        g_state = 2;
        CHECK(dualsense_place("p", -1, 0) == 0 && dualsense_place("p", -1, 0b0001) == 1 && dualsense_place("p", 2, 0) == 2);
        g_polled = 0b0001;
        CHECK(dualsense_place("p", 0, 0) == 1 && dualsense_place("p", -1, 0b0110) == 3);
        CHECK(dualsense_place("p", -1, 0b1110) == ds::Manager::kNoPlace);
        g_steam = true;
        CHECK(dualsense_place("p", 1, 0) == ds::Manager::kNoPlace);
        g_polled = 0;  // the overlay alone is no reason
        CHECK(dualsense_place("p", 1, 0) == 1);
        g_state = 3;  // after the exit
        CHECK(dualsense_place("p", 1, 0) == ds::Manager::kNoPlace);
        reset();
    }
    std::printf("dualsense_start_test: %d checks, %d failed\n", g_checks, g_fails);
    return g_fails ? EXIT_FAILURE : EXIT_SUCCESS;
}
