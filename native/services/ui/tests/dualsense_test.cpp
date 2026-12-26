// SPDX-License-Identifier: MIT
// kiln#271 (0.2.0-dev.33.3): kiln.ui.input's wired DualSense backend (dualsense.h) on the host with a fake HID transport:
// which devices are opened (only wired DualSense / DualSense Edge gamepad collections; Bluetooth, other Sony controllers
// and other vendors never), the rumble report's bytes, the input report's touch bytes (click, first contact's active bit
// and X; no Y, no second contact), slot assignment (path order, XInput first, sticky, moves, Steam Input), the touch
// feed's edges, merges, resets and gaps, hotplug, failed I/O and retry, remapping, two pads, focus, a world change,
// shutdown and the crash stop. Built and run by tests/dualsense_test.sh (g++, sanitizers).
#include <atomic>
#include <cmath>
#include <cstring>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <set>
#include <latch>
#include <thread>

#include "../../../core/tests/latch_wait.h"
#include "../dualsense.h"
#include "../rumble_mix.h"
#include "services/kiln_ui_input.h"

using namespace kui::ds;

namespace kui {
// Run the actual dispatcher with a failed work allocation. A game-frame caller must never do device I/O.
namespace dispatch {
using PTP_WORK = void*;
static PTP_WORK g_work = nullptr;
static std::mutex g_mu;
static bool g_exited = false;
static std::atomic<bool> g_queued{false};
static int inline_writes = 0, deferred = 0;
static void on_work() {}
static PTP_WORK CreateThreadpoolWork(void (*)(), void*, void*) { return nullptr; }
static void SubmitThreadpoolWork(PTP_WORK) { ++deferred; }
[[maybe_unused]] static void pass() { ++inline_writes; }
[[maybe_unused]] static void fallback_work() {}
[[maybe_unused]] static bool TrySubmitThreadpoolCallback(void (*)(), void*, void*) { ++deferred; return true; }
#define logf(...) ((void)0)
#include "rumble_kick.inc"
#undef logf
}  // namespace dispatch
static std::mutex g_mu;
static rumble::Mix g_mix;
static rumble::Sent g_sent;
static trigger::Mix g_trigger_mix;
static trigger::Sent g_trigger_sent;
static uint64_t g_sets[4] = {11};
static uint32_t g_last_result[4] = {};
static uint64_t GetTickCount64() { return 100; }
static bool xinput_loaded = false;
static void* set_state_fn() { return xinput_loaded ? &g_mix : nullptr; }
static std::atomic<int> g_state{0};
static bool dualsense_start() { return g_state == 1; }
static bool dualsense_running() { return g_state == 1; }
static uint32_t generation = 1;
static uint32_t own_world_generation() { return generation; }
static bool dualsense_served() { return true; }
static Manager* active_manager = nullptr;
static uint32_t dualsense_slot(uint32_t c) {
    return active_manager ? static_cast<uint32_t>(active_manager->status(c)) : static_cast<uint32_t>(KILN_UI_PAD_SLOT_READY);
}
static uint32_t input_xinput_connected_mask() { return 0; }
#include "rumble_state.inc"

using DWORD = uint32_t;
using SetStateFn = void*;
static constexpr DWORD ERROR_SUCCESS = 0, ERROR_GEN_FAILURE = 31, ERROR_DEVICE_NOT_CONNECTED = 1167;
static std::mutex g_io;
static std::atomic<SetStateFn> g_last_fn{};
static std::atomic<uint32_t> g_xinput_running{0};
static std::atomic<bool> g_any_running{};
static bool g_muted = false, g_failed_said = false, g_exited = false;
static unsigned xinput_writes = 0, xinput_writes_to[4] = {};
static rumble::Motors xinput_last[4] = {};
static DWORD call_set(SetStateFn, uint32_t c, rumble::Motors m) {
    ++xinput_writes_to[c & 3];
    xinput_last[c & 3] = m;
    return ++xinput_writes, 0;
}
static bool dualsense_output(uint32_t c, float low, float high, const trigger::Triggers& t, uint32_t* result) {
    return active_manager->output(c, low, high, t, result);
}
static void dualsense_focus(bool fg) { active_manager->focus(fg, GetTickCount64()); }
static constexpr uint32_t kFadeStepMs = 25;
static void schedule_locked(uint64_t) {}
static void make_crash_filter() {}
static bool owner_gone(KilnOwner) { return false; }
static uint32_t input_rumble_active_pad() { return 0; }
void pass();
static bool hold_work = false;
static void kick() { if (!hold_work) pass(); }
#define logf(...) ((void)0)
#include "rumble_pass.inc"
#undef logf
static void dualsense_crash_zero() { active_manager->crash_zero(); }
#define WINAPI
#include "rumble_crash.inc"
#undef WINAPI

// Capability changes synchronously invoke native subscribers. A subscriber can start discovery.
static constexpr unsigned KILN_CAP_PENDING = 0, KILN_CAP_REASON_SESSION = 1;
static std::mutex g_start_mu;
static int reentrant_reports = 0;
static constexpr unsigned KILN_CAP_AVAILABLE = 1, KILN_CAP_REASON_NONE = 0;
static constexpr unsigned KILN_CAP_UNAVAILABLE = 2, KILN_CAP_REASON_SERVICE_MISSING = 3;
static bool under_wine() { return false; }  // dualsense_start_test.cpp covers Wine
#include "dualsense_wine_why.inc"
static std::atomic<uint32_t> g_caps_said{0xFFFFFFFFu};
static std::string last_reason;
static void report_row(const char*, unsigned, unsigned, const std::string& text) {
    last_reason = text;
    std::thread subscriber([] {
        std::unique_lock lk(g_start_mu, std::try_to_lock);
        if (lk) ++reentrant_reports;
    });
    subscriber.join();
}
#include "dualsense_attached.inc"
static std::atomic<bool> g_exit{false};
static Manager* g_mgr = nullptr;
#include "dualsense_world.inc"
static constexpr int g_wake = 1, g_thread = 2, kExitWaitMs = 1000;
static void SetEvent(int) {}
static void WaitForSingleObject(int, int) { g_mgr->rescan(0, false, 1); }
#include "dualsense_exit.inc"
#include "dualsense_touch_read.inc"
#include "dualsense_report_rows.inc"
}  // namespace kui

// kiln_ui_input.h's numbers and layouts are dualsense.h's and Kiln.Ui's (UiNative.RumbleState, TouchStatus, TouchSample)
static_assert(static_cast<uint32_t>(Slot::Absent) == KILN_UI_PAD_SLOT_ABSENT && static_cast<uint32_t>(Slot::Ready) == KILN_UI_PAD_SLOT_READY &&
                  static_cast<uint32_t>(Slot::Occupied) == KILN_UI_PAD_SLOT_OCCUPIED &&
                  static_cast<uint32_t>(Slot::Unsupported) == KILN_UI_PAD_SLOT_UNSUPPORTED &&
                  static_cast<uint32_t>(Slot::Bluetooth) == KILN_UI_PAD_SLOT_BLUETOOTH &&
                  static_cast<uint32_t>(Slot::Disconnected) == KILN_UI_PAD_SLOT_DISCONNECTED,
              "KILN_UI_PAD_SLOT_* are ds::Slot");
static_assert(kTouchReset == KILN_UI_TOUCH_RESET && kTouchGap == KILN_UI_TOUCH_GAP, "KILN_UI_TOUCH_*");
static_assert(sizeof(KilnUiRumbleState) == 40 && offsetof(KilnUiRumbleState, backend) == KILN_UI_RUMBLE_STATE_V1_SIZE &&
                  offsetof(KilnUiRumbleState, slot) == 36,
              "KilnUiRumbleState: 32 bytes as before, backend and slot appended");
static_assert(sizeof(KilnUiTouchStatus) == 32 && offsetof(KilnUiTouchStatus, samples) == 24, "KilnUiTouchStatus");
static_assert(sizeof(KilnUiTouchContact) == 12 && offsetof(KilnUiTouchContact, x) == 4 && offsetof(KilnUiTouchContact, reserved2) == 8,
              "KilnUiTouchContact");
static_assert(sizeof(KilnUiTouchSample) == 56 && offsetof(KilnUiTouchSample, seq) == 8 && offsetof(KilnUiTouchSample, time_ms) == 16 &&
                  offsetof(KilnUiTouchSample, clicked) == 24 && offsetof(KilnUiTouchSample, flags) == 28 &&
                  offsetof(KilnUiTouchSample, contact) == 32,
              "KilnUiTouchSample");
static_assert(sizeof(KilnUiInputApi) == sizeof(KilnServiceHeader) + 26 * sizeof(void*) &&
                  offsetof(KilnUiInputApi, trigger_get) == sizeof(KilnServiceHeader) + 25 * sizeof(void*) &&
                  offsetof(KilnUiInputApi, touch_status) == sizeof(KilnServiceHeader) + 11 * sizeof(void*) &&
                  offsetof(KilnUiInputApi, share_take) == sizeof(KilnServiceHeader) + 13 * sizeof(void*) &&
                  offsetof(KilnUiInputApi, trigger_play) == sizeof(KilnServiceHeader) + 18 * sizeof(void*) &&
                  offsetof(KilnUiInputApi, game_trigger_listen) == sizeof(KilnServiceHeader) + 22 * sizeof(void*),
              "kiln.ui.input: touch_status and touch_read appended after game_rumble, then the shares and the triggers");

static int g_fails = 0, g_checks = 0;
#define CHECK(c)                                                                \
    do {                                                                        \
        ++g_checks;                                                             \
        if (!(c)) {                                                             \
            ++g_fails;                                                          \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);            \
        }                                                                       \
    } while (0)

static Device usb(const std::string& path, uint16_t pid = kDualSense) {
    Device d;
    d.path = path;
    d.usb_parent = true;
    d.vid = kSony;
    d.pid = pid;
    d.page = kPageDesktop;
    d.usage = kUsageGamepad;
    d.in_len = kUsbInputLen;
    d.out_len = kUsbOutputLen;
    return d;
}

static Device bluetooth(const std::string& path) {
    Device d = usb(path);
    d.in_len = kBtInputLen;
    d.out_len = 547;
    d.bluetooth = true;
    return d;
}

// a USB input report 0x01: sticks centred, d-pad centred, nothing pressed, no finger
static std::array<uint8_t, kUsbInputLen> report() {
    std::array<uint8_t, kUsbInputLen> r{};
    r[0] = kUsbInputId;
    r[1] = r[2] = r[3] = r[4] = 128;
    r[8] = 0x08;
    r[33] = 0x80;  // contact 0 not active (active-low)
    r[37] = 0x80;  // contact 1 not active
    return r;
}

static std::array<uint8_t, kUsbInputLen> touch(bool click, bool finger, uint16_t x, uint8_t id = 3, uint8_t y_bits = 0xA) {
    auto r = report();
    if (click) r[10] |= 0x02;
    r[33] = static_cast<uint8_t>((finger ? 0x00 : 0x80) | (id & 0x7F));
    r[34] = static_cast<uint8_t>(x & 0xFF);
    r[35] = static_cast<uint8_t>(((x >> 8) & 0x0F) | (y_bits << 4));  // Y's low nibble: never read
    r[36] = 0x77;                                                     // Y's high byte: never read
    return r;
}

struct FakePort final : Port {
    std::vector<std::vector<uint8_t>> writes;
    uint32_t write_result = 0, start_result = 0;
    uint32_t start() override { return start_result; }
    bool stopped = false;
    int stops = 0;
    std::function<void()> before_write, before_stop;
    uint32_t write(const uint8_t* p, size_t n) override {
        if (before_write) before_write();
        writes.emplace_back(p, p + n);
        return write_result;
    }
    void stop() override {
        if (before_stop) before_stop();
        stopped = true;
        ++stops;
    }
};

struct FakeTransport final : Transport {
    std::vector<Device> devices;
    std::vector<std::string> opened;              // every open, in order
    std::map<std::string, std::shared_ptr<FakePort>> ports;  // the last port of each path
    std::map<std::string, uint64_t> tokens;
    std::function<void()> before_open;
    bool fail_start = false;
    std::set<std::string> refuse;                 // open fails (error 5)
    bool fail_list = false;                       // the device listing itself failed
    std::optional<std::vector<Device>> enumerate() override {
        if (fail_list) return std::nullopt;
        return devices;
    }
    std::shared_ptr<Port> open(const Device& d, uint64_t token, uint32_t* err) override {
        if (before_open) before_open();
        opened.push_back(d.path);
        if (refuse.count(d.path)) {
            *err = 5;
            return nullptr;
        }
        auto p = std::make_shared<FakePort>();
        if (fail_start) p->start_result = 8;
        ports[d.path] = p;
        tokens[d.path] = token;
        return p;
    }
};

// The newest published sample's number (0 with none).
static uint64_t newest(Manager& m) {
    Sample s[64];
    for (uint64_t after = 0;;) {
        const size_t n = m.read(after, s, std::size(s));
        if (!n) return after;
        after = s[n - 1].seq;
    }
}

namespace trigger = kui::trigger;
using trigger::off;
static const trigger::Bytes kStiff = *trigger::resistance(0, 8), kClick = *trigger::weapon(2, 5, 4), kBuzz = *trigger::vibration(0, 2, 30);

// one report's trigger part: `flags` are byte 1's trigger bits, then the bytes of a trigger
static uint8_t trigger_flags(const std::vector<uint8_t>& w) { return w[1] & 0x0C; }
static bool r2_is(const std::vector<uint8_t>& w, const trigger::Bytes& b) {
    return (w[1] & 0x04) && std::equal(b.begin(), b.end(), w.begin() + 11);
}
static bool l2_is(const std::vector<uint8_t>& w, const trigger::Bytes& b) {
    return (w[1] & 0x08) && std::equal(b.begin(), b.end(), w.begin() + 22);
}
static trigger::Triggers l2(const trigger::Bytes& b) { return {b, std::nullopt}; }
static trigger::Triggers r2(const trigger::Bytes& b) { return {std::nullopt, b}; }

static bool is_zero_report(const std::vector<uint8_t>& w) {
    const auto z = usb_output(0, 0);
    return w.size() == z.size() && std::equal(w.begin(), w.end(), z.begin());
}

int main() {
    kui::dispatch::kick();
    CHECK(kui::dispatch::inline_writes == 0 && kui::dispatch::deferred == 1);
    kui::dispatch::g_exited = true;
    kui::dispatch::kick();
    CHECK(kui::dispatch::inline_writes == 0 && kui::dispatch::deferred == 1);
    kui::dualsense_attached();
    CHECK(kui::reentrant_reports == 3);
    {
        KilnUiTouchSample sample{};
        uint32_t n = 1;
        CHECK(kui::dualsense_touch_read(0, &sample, sizeof sample, 1, &n) == KILN_OK && n == 0);
        for (int state : {2, 3}) {
            kui::g_state = state;
            n = 1;
            CHECK(kui::dualsense_touch_read(0, &sample, sizeof sample, 1, &n) == KILN_ERR_UNAVAILABLE && n == 0);
        }
        kui::g_state = 0;
    }
    {
        KilnUiRumbleState s{};
        s.backend = s.slot = 0xfeedbeef;
        s.size = 31;
        CHECK(kui::rumble_state(0, &s) == KILN_ERR_INVALID_ARGUMENT && !s.sets);
        for (s.size = 32; s.size < 40; ++s.size) {
            s.sets = 0;
            CHECK(kui::rumble_state(0, &s) == KILN_OK && s.sets == 11);
            CHECK(s.backend == 0xfeedbeef && s.slot == 0xfeedbeef);
        }
        CHECK(kui::rumble_state(0, &s) == KILN_OK && s.backend == KILN_UI_PAD_BACKEND_DUALSENSE_USB &&
              s.slot == KILN_UI_PAD_SLOT_READY);
    }
    {
        // Production entry points -> mixer pass -> live Manager -> fake HID, with XInput also loaded.
        FakeTransport t;
        t.devices = {usb("wired")};
        Manager m(&t);
        m.rescan(0, false, 1);
        auto port = t.ports["wired"];
        kui::active_manager = &m;
        kui::xinput_loaded = true;
        KilnUiRumble effect{};
        effect.size = sizeof effect;
        effect.low = 1;
        KilnHandle a{}, b{};
        CHECK(kui::rumble_play(17, &effect, &a) == KILN_OK && port->writes.size() == 1 && port->writes.back()[4] == 255);
        effect.low = .5f;
        CHECK(kui::rumble_play(18, &effect, &b) == KILN_OK && port->writes.size() == 1);
        CHECK(kui::rumble_stop(a) == KILN_OK && port->writes.size() == 2 && port->writes.back()[4] == motor_byte(.5f));
        kui::rumble_focus(false);
        CHECK(is_zero_report(port->writes.back()));
        kui::rumble_focus(true);
        CHECK(port->writes.back()[4] == motor_byte(.5f));
        kui::rumble_owner_retired(18);
        CHECK(is_zero_report(port->writes.back()) && kui::rumble_stop(b) == KILN_ERR_NOT_FOUND);
        // A hotplug announcement invalidates the in-flight pass. Stop before the next pass still owes a zero.
        port->before_write = [] { kui::g_sent.forget(0); };
        CHECK(kui::rumble_play(17, &effect, &a) == KILN_OK && !is_zero_report(port->writes.back()));
        port->before_write = {};
        CHECK(kui::g_any_running.load());  // crash cleanup also covers a stale successful write
        CHECK(kui::rumble_stop(a) == KILN_OK && is_zero_report(port->writes.back()));
        CHECK(!kui::g_any_running.load());
        CHECK(kui::rumble_play(18, &effect, &b) == KILN_OK);
        kui::rumble_window_gone();
        CHECK(is_zero_report(port->writes.back()) && kui::xinput_writes == 0);
        kui::rumble_owner_retired(18);
        m.shutdown();
        kui::active_manager = nullptr;
        kui::xinput_loaded = false;
    }
    {
        // XInput/Steam can arrive while a scan is opening a device or before a queued motor pass.
        FakeTransport t;
        Manager m(&t);
        bool allowed = false;
        m.precedence = [&] { return Precedence{allowed ? 0u : 1u, false}; };
        t.devices = {usb("late")};
        m.rescan(0, false, 1);
        CHECK(t.opened.empty());
        allowed = true;
        t.before_open = [&] { allowed = false; };
        m.rescan(0, false, 2);
        CHECK(t.opened.size() == 1 && m.open_ports() == 0);
        t.before_open = {};
        allowed = true;
        m.rescan(0, false, 3);
        auto p = t.ports["late"];
        uint32_t result = 0;
        CHECK(m.output(0, 1, 1, {}, &result) && !result && p->writes.size() == 1);
        allowed = false;
        CHECK(m.output(0, 0, 1, {}, &result) && result == 1167 && p->writes.size() == 1);
        CHECK(m.output(0, 0, 0, {}, &result) && !result && is_zero_report(p->writes.back()));
        m.shutdown();
    }
    // Steam can take the controller after the scan polled XInput but before the repeat reaches the pad.
    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("takeover")};
        m.rescan(0, false, 1);
        auto& writes = t.ports["takeover"]->writes;
        uint32_t result = 0;
        CHECK(m.output(0, 0, 0, {}, &result) && !result && writes.empty());  // a new pad owes no stops
        CHECK(m.output(0, 1, 0, r2(kStiff), &result) && !result);
        m.precedence = [] { return Precedence{2, true}; };
        m.rescan(0, false, 2);
        CHECK(writes.size() == 2 && !writes.back()[4] && r2_is(writes.back(), off()));
        m.rescan(2, true, 3);
        CHECK(writes.size() == 2 && t.ports["takeover"]->stopped);
        m.shutdown();
    }
    // Simulate discovery finishing during the exit wait on the scanner.
    {
        FakeTransport t;
        t.devices = {usb("late")};
        Manager m(&t);
        kui::g_mgr = &m;
        kui::g_state = 1;
        kui::dualsense_exit();
        CHECK(kui::g_exit && t.opened.empty() && m.open_ports() == 0);
        kui::dualsense_exit();
        kui::g_mgr = nullptr;
    }
    // A pass can have captured a nonzero mix before focus loss and still be waiting on output_.
    {
        FakeTransport t;
        t.devices = {usb("background")};
        Manager m(&t);
        m.rescan(0, false, 1);
        m.focus(false, 2);
        uint32_t result = 0;
        CHECK(m.output(0, 1, 0, {}, &result) && result != 0 && t.ports["background"]->writes.empty());
        m.focus(true, 3);
        CHECK(m.output(0, 1, 0, {}, &result) && !result && t.ports["background"]->writes.size() == 1);
        m.shutdown();
    }
    // Keep crash cleanup armed when the final zero was not acknowledged.
    {
        FakeTransport t;
        t.devices = {usb("retry")};
        Manager m(&t);
        m.rescan(0, false, 1);
        kui::active_manager = &m;
        kui::rumble_focus(true);
        KilnUiRumble effect{};
        effect.size = sizeof effect;
        effect.low = 1;
        KilnHandle h{};
        CHECK(kui::rumble_play(17, &effect, &h) == KILN_OK);
        auto p = t.ports["retry"];
        p->write_result = 31;
        CHECK(kui::rumble_stop(h) == KILN_OK && kui::g_any_running.load());
        p->write_result = 0;
        const auto attempts = p->writes.size();
        kui::pass();
        CHECK(!kui::g_any_running.load() && p->writes.size() == attempts + 1 && is_zero_report(p->writes.back()));
        m.shutdown();
        kui::active_manager = nullptr;
    }
    // Steam presents the same running pad at another slot before the next scan.
    {
        FakeTransport t;
        t.devices = {usb("steam")};
        Manager m(&t);
        bool takeover = false;
        m.precedence = [&] { return Precedence{takeover ? 2u : 0u, true}; };
        m.rescan(0, true, 1);
        uint32_t result = 0;
        CHECK(m.output(0, 1, 0, {}, &result) && !result);
        takeover = true;
        // A false return here would allow the mixer to write through the virtual controller immediately.
        CHECK(m.output(1, 1, 0, {}, &result) && result == 1167);
        std::vector<int> changed;
        m.on_slot_changed = [&](int c) {
            CHECK(is_zero_report(t.ports["steam"]->writes.back()));
            changed.push_back(c);
        };
        m.rescan(2, true, 2);
        CHECK(std::count(changed.begin(), changed.end(), 1) == 1);
        CHECK(!m.output(1, 1, 0, {}, &result));
        m.shutdown();
    }
    // Steam's virtual pad can appear at another slot before any poll or probe reports it. Through the real
    // pass with an accepting XInput provider: no virtual start until the next scan retires direct USB output.
    {
        FakeTransport t;
        t.devices = {usb("direct")};
        Manager m(&t);
        uint32_t seen = 0;
        m.precedence = [&] { return Precedence{seen, true}; };
        m.rescan(0, true, 1);
        auto port = t.ports["direct"];
        kui::active_manager = &m;
        kui::xinput_loaded = true;
        const unsigned before = kui::xinput_writes_to[1];
        KilnUiRumble effect{};
        effect.size = sizeof effect;
        effect.controller = 1;
        effect.low = 1;
        KilnHandle h{};
        CHECK(kui::rumble_play(40, &effect, &h) == KILN_OK);
        CHECK(kui::xinput_writes_to[1] == before && port->writes.empty());
        uint32_t result = 0;
        CHECK(m.output(1, 0, 0, {}, &result) == false);  // a stop is never held back
        CHECK(m.output(1, 0, 0, l2(kStiff), &result) == false);  // also when the slot has a trigger effect
        seen = 2;
        m.on_slot_changed = [&](int c) {
            CHECK(port->stopped && port->writes.empty());  // direct output ended first, and never ran
            {
                std::lock_guard lk(kui::g_mu);
                kui::g_sent.forget(static_cast<uint32_t>(c));
            }
            kui::pass();
        };
        m.rescan(2, true, 2);
        CHECK(m.open_ports() == 0 && kui::xinput_writes_to[1] > before && kui::xinput_last[1].low > 0);  // the held start
        CHECK(kui::rumble_stop(h) == KILN_OK && kui::xinput_last[1].low == 0);
        m.on_slot_changed = {};
        m.shutdown();
        kui::active_manager = nullptr;
        kui::xinput_loaded = false;
    }
    // All four XInput slots are occupied. Arrival of an unplaced device changes the
    // capability reason even though none of the four slot statuses change.
    {
        FakeTransport t;
        Manager m(&t);
        kui::g_mgr = &m;
        m.rescan(15, false, 1);
        kui::report_rows();
        CHECK(kui::last_reason == "no wired DualSense connected");
        t.devices = {usb("waiting")};
        m.rescan(15, false, 2);
        kui::report_rows();
        CHECK(t.opened.empty() && kui::last_reason.find("no free controller slot") != std::string::npos);
        m.rescan(7, false, 3);
        kui::report_rows();
        CHECK(m.open_ports() == 1 && kui::last_reason.find("controller 3") != std::string::npos);
        m.shutdown();
        kui::g_mgr = nullptr;
    }
    // No new press across an interrupted reader, whether or not the scans kept seeing the device.
    enum class Interruption { Steam, AllSlotsTaken, ReadFailure };
    for (auto loss : {Interruption::Steam, Interruption::AllSlotsTaken, Interruption::ReadFailure}) {
        FakeTransport t;
        t.devices = {usb("borrowed")};
        Manager m(&t);
        m.rescan(0, false, 1);
        auto held = touch(true, true, 50);
        m.on_report(t.tokens["borrowed"], held.data(), held.size(), 2);
        if (loss == Interruption::ReadFailure) m.on_failed(t.tokens["borrowed"], 31, 2);
        m.rescan(loss == Interruption::Steam ? 2 : loss == Interruption::AllSlotsTaken ? 15 : 0,
                 loss == Interruption::Steam, 3);
        m.world(4);
        m.rescan(0, false, kRetryMs + 5);
        m.on_report(t.tokens["borrowed"], held.data(), held.size(), kRetryMs + 6);
        Sample out[8];
        const auto count = m.read(0, out, std::size(out));
        CHECK(count && std::none_of(out, out + count, [](const Sample& s) { return s.clicked || s.click_down; }));
        auto up = report();
        m.on_report(t.tokens["borrowed"], up.data(), up.size(), kRetryMs + 7);
        m.on_report(t.tokens["borrowed"], held.data(), held.size(), kRetryMs + 8);
        auto n = m.read(0, out, std::size(out));
        CHECK(n && out[n - 1].click_down);
        m.rescan(2, true, kRetryMs + 9);
        // A scan that misses the device (an incomplete listing looks the same) cannot prove a new press either.
        t.devices.clear();
        m.rescan(2, true, kRetryMs + 10);
        t.devices = {usb("borrowed")};
        m.rescan(0, false, kRetryMs + 11);
        const uint64_t reopened = newest(m);
        Sample tail[16];
        m.on_report(t.tokens["borrowed"], held.data(), held.size(), kRetryMs + 12);
        n = m.read(reopened, tail, std::size(tail));
        CHECK(std::none_of(tail, tail + n, [](const Sample& s) { return s.click_down || s.clicked; }));
        m.on_report(t.tokens["borrowed"], up.data(), up.size(), kRetryMs + 13);
        m.on_report(t.tokens["borrowed"], held.data(), held.size(), kRetryMs + 14);
        n = m.read(reopened, tail, std::size(tail));
        CHECK(n && tail[n - 1].click_down && tail[n - 1].time_ms == kRetryMs + 14);
        m.shutdown();
    }
    // A restarted reader can move slots before its first report. The release it waits for moves with it.
    {
        FakeTransport t;
        t.devices = {usb("moved")};
        Manager m(&t);
        m.rescan(0, false, 1);
        auto held = touch(true, true, 50);
        m.on_report(t.tokens["moved"], held.data(), held.size(), 2);
        m.on_failed(t.tokens["moved"], 31, 2);
        m.rescan(0, false, kRetryMs + 5);
        CHECK(m.status(0) == Slot::Ready);
        m.rescan(1, false, kRetryMs + 6);  // XInput takes slot 0 before the new reader's first report
        CHECK(m.status(1) == Slot::Ready);
        Sample out[16];
        const uint64_t from = newest(m);
        m.on_report(t.tokens["moved"], held.data(), held.size(), kRetryMs + 7);
        auto n = m.read(from, out, std::size(out));
        CHECK(std::none_of(out, out + n, [](const Sample& s) { return s.click_down || s.clicked; }));
        auto up = report();
        m.on_report(t.tokens["moved"], up.data(), up.size(), kRetryMs + 8);
        m.on_report(t.tokens["moved"], held.data(), held.size(), kRetryMs + 9);
        n = m.read(from, out, std::size(out));
        CHECK(n && out[n - 1].controller == 1 && out[n - 1].click_down);
        m.shutdown();
    }
    // A failed device listing is not evidence that a running controller left.
    {
        FakeTransport t;
        t.devices = {usb("listed")};
        Manager m(&t);
        m.rescan(0, false, 1);
        auto finger = touch(false, true, 300);
        m.on_report(t.tokens["listed"], finger.data(), finger.size(), 2);
        uint32_t result = 0;
        CHECK(m.output(0, 1, 0, {}, &result) && !result);
        Sample out[8];
        const auto before = m.read(0, out, std::size(out));
        t.fail_list = true;
        m.rescan(0, false, 3);
        t.fail_list = false;
        CHECK(!t.ports["listed"]->stopped && m.open_ports() == 1 && m.status(0) == Slot::Ready);
        const auto& writes = t.ports["listed"]->writes;  // the scan sends the running motor's report again, no stop
        CHECK(writes.size() == 2 && writes[1] == writes[0] && m.read(0, out, std::size(out)) == before);
        // XInput precedence still applies over the last good listing while listings keep failing.
        t.fail_list = true;
        m.rescan(1, true, 4);
        CHECK(t.ports["listed"]->stopped && m.open_ports() == 0);
        m.shutdown();
    }
    // ---- which devices: only a wired DualSense / Edge gamepad collection is served ----
    {
        CHECK(usb_product("usb\\vid_054c&pid_0ce6&mi_03\\id") == kDualSense);
        CHECK(usb_product("usb\\vid_054c&pid_0df2\\id") == kDualSenseEdge);
        CHECK(!usb_product("bthenum\\vid_054c&pid_0ce6\\id") && !usb_product("usb\\vid_054c&pid_0ce60\\id"));
        CHECK(!usb_product("usb\\vid_054c&pid_09cc\\id") && !usb_product("usb\\vid_045e&pid_0ce6\\id"));
        auto unknown = usb("unknown");
        unknown.usb_parent = false;
        CHECK(classify(unknown) == Kind::Unsupported);
        CHECK(classify(usb("a")) == Kind::Usb);
        CHECK(classify(usb("a", kDualSenseEdge)) == Kind::Usb);
        CHECK(classify(bluetooth("a")) == Kind::Bluetooth);
        Device bt_path = usb("a");
        bt_path.bluetooth = true;  // the Bluetooth HID service's path, whatever the lengths
        CHECK(classify(bt_path) == Kind::Bluetooth);
        Device bt_len = usb("a");
        bt_len.in_len = kBtInputLen;
        CHECK(classify(bt_len) == Kind::Bluetooth);
        CHECK(classify(usb("a", 0x09CC)) == Kind::Unsupported);  // a DualShock 4
        Device short_reports = usb("a");
        short_reports.in_len = 10;
        CHECK(classify(short_reports) == Kind::Unsupported);
        Device wrong_out = usb("a");
        wrong_out.out_len = 64;
        CHECK(classify(wrong_out) == Kind::Unsupported);
        Device vendor_page = usb("a");
        vendor_page.page = 0xFF00;  // another collection of the DualSense (not its gamepad)
        CHECK(classify(vendor_page) == Kind::Ignore);
        Device xbox = usb("a");
        xbox.vid = 0x045E;
        CHECK(classify(xbox) == Kind::Ignore);
        Device valve = usb("a");
        valve.vid = 0x28DE;
        CHECK(classify(valve) == Kind::Ignore);
        Device keyboard = usb("a");
        keyboard.usage = 0x06;
        CHECK(classify(keyboard) == Kind::Ignore);
    }

    // ---- the output report: 0x02, 48 bytes, 0x03 at 1, high at 3, low at 4, 0x04 at 39, everything else 0. The motor
    // flags are set when at least one motor runs, so a stop has none ----
    {
        const auto r = usb_output(0x40, 0xC0);
        CHECK(r.size() == 48 && r[0] == 0x02 && r[1] == 0x03 && r[3] == 0xC0 && r[4] == 0x40 && r[39] == 0x04);
        int others = 0;
        for (size_t i = 0; i < r.size(); ++i)
            if (i != 0 && i != 1 && i != 3 && i != 4 && i != 39 && r[i]) ++others;
        CHECK(others == 0);
        const auto stop = usb_output(0, 0), low = usb_output(1, 0), high = usb_output(0, 1);
        CHECK(stop[0] == 0x02 && std::count(stop.begin(), stop.end(), 0) == 47);
        CHECK(low[1] == 0x03 && low[39] == 0x04 && low[4] == 1 && high[1] == 0x03 && high[39] == 0x04 && high[3] == 1);
        CHECK(motor_byte(0.f) == 0 && motor_byte(1.f) == 255 && motor_byte(2.f) == 255 && motor_byte(-1.f) == 0 &&
              motor_byte(NAN) == 0 && motor_byte(0.5f) == 128);
    }
    // ---- a running motor's report is sent again at each scan: the controller stops its motors ~4.9 s after one (kiln#463) ----
    {
        FakeTransport t;
        t.devices = {usb("long")};
        Manager m(&t);
        m.rescan(0, false, 1000);
        auto& writes = t.ports["long"]->writes;
        uint32_t res = 0;
        m.rescan(0, false, 2000);
        CHECK(writes.empty());  // a controller Kiln never rumbled is not written to
        CHECK(m.output(0, 0.5f, 1.f, {}, &res) && !res && m.output(0, 0.25f, 0.f, {}, &res) && !res && writes.size() == 2);
        for (uint64_t now = 3000; now <= 12000; now += 1000) m.rescan(0, false, now);
        CHECK(writes.size() == 12 && std::all_of(writes.begin() + 2, writes.end(), [&](const auto& w) { return w == writes[1]; }));
        m.focus(false, 12100);  // another window in front: nothing starts a motor there
        m.rescan(0, false, 13000);
        CHECK(writes.size() == 13 && is_zero_report(writes.back()));  // the scan can beat the mute pass to the stop
        m.rescan(0, false, 13050);
        CHECK(writes.size() == 13);
        m.focus(true, 13100);
        CHECK(m.output(0, 0.25f, 0.f, {}, &res) && !res && writes.back() == writes[1]);  // focus pass
        t.ports["long"]->write_result = 31;  // a write that fails is tried again at the next scan
        m.rescan(0, false, 14000);
        t.ports["long"]->write_result = 0;
        m.rescan(0, false, 15000);
        CHECK(writes.size() == 16 && writes.back() == writes[1]);
        CHECK(m.output(0, 0.f, 0.f, {}, &res) && !res && is_zero_report(writes.back()));
        m.rescan(0, false, 16000);
        CHECK(writes.size() == 17);  // stopped: nothing more
        m.shutdown();
    }

    // ---- the triggers in it: R2 at 11 with 0x04, L2 at 22 with 0x08, the motors' bytes untouched ----
    {
        const std::vector<uint8_t> none(48, 0);
        const auto vec = [](const Report& r) { return std::vector<uint8_t>(r.begin(), r.end()); };
        const auto both = vec(usb_output(0x40, 0, trigger::Triggers{kClick, kBuzz}));
        CHECK(both[1] == 0x0F && both[4] == 0x40 && both[39] == 0x04 && l2_is(both, kClick) && r2_is(both, kBuzz));
        const auto left = vec(usb_output(0, 0, l2(kStiff)));
        CHECK(left[1] == 0x08 && left[39] == 0 && l2_is(left, kStiff) && std::equal(left.begin() + 2, left.begin() + 22, none.begin()));
        CHECK(std::equal(left.begin() + 33, left.end(), none.begin()));
        const auto right = vec(usb_output(0, 0, r2(kStiff)));
        CHECK(right[1] == 0x04 && r2_is(right, kStiff) && std::equal(right.begin() + 22, right.end(), none.begin()));
    }

    // ---- the input report: click byte 10 bit 1, contact 0 active-low at 33, X in 34 and 35's low nibble ----
    {
        Input in;
        auto r = touch(true, true, 0x37F, 5);
        CHECK(parse_usb(r.data(), r.size(), &in));
        CHECK(in.click && in.active && in.id == 5 && in.x == 0x37F && in.moved);  // a press: the controller is in use
        r = touch(false, false, 1919);
        CHECK(parse_usb(r.data(), r.size(), &in) && !in.click && !in.active && in.x == 1919);
        CHECK(!parse_usb(r.data(), 78, &in));  // never consume a Bluetooth length
        CHECK(!parse_usb(r.data(), 63, &in));      // short
        r[0] = 0x31;                               // a Bluetooth report id
        CHECK(!parse_usb(r.data(), r.size(), &in));
        CHECK(!parse_usb(nullptr, 64, &in));
        r = report();
        r[1] = 250;  // the left stick pushed
        CHECK(parse_usb(r.data(), r.size(), &in) && in.moved);
        r = report();
        r[1] = 128 + 20;  // inside the dead zone
        CHECK(parse_usb(r.data(), r.size(), &in) && !in.moved);
        r = report();
        r[8] = 0x28;  // cross held, d-pad centred
        CHECK(parse_usb(r.data(), r.size(), &in) && in.moved);
        r = report();
        r[8] = 0x02;  // d-pad right
        CHECK(parse_usb(r.data(), r.size(), &in) && in.moved);
        r = report();
        r[10] = 0x02;  // the touchpad click is a press on the controller: in use
        CHECK(parse_usb(r.data(), r.size(), &in) && in.moved && in.click);
        r = touch(false, true, 700);  // a finger resting on the pad alone is not
        CHECK(parse_usb(r.data(), r.size(), &in) && !in.moved && in.active);
        CHECK(touch_x(0) == 0.f && touch_x(1919) == 1.f && touch_x(4095) == 1.f && std::fabs(touch_x(960) - 0.50026f) < 1e-3f);
    }

    // ---- slots: path order, XInput first, sticky, moves, unplug, Steam Input, Bluetooth, too many ----
    {
        Slots s;
        s.update({{"b", Kind::Usb}, {"a", Kind::Usb}}, 0, false);
        CHECK(s.slot_of("a") == 0 && s.slot_of("b") == 1 && s.status(0) == Slot::Ready && s.status(1) == Slot::Ready);
        CHECK(s.status(2) == Slot::Absent);
        s.update({{"a", Kind::Usb}, {"b", Kind::Usb}}, 0b0001, false);  // XInput connects at 0: "a" moves
        CHECK(s.status(0) == Slot::Occupied && s.slot_of("b") == 1 && s.slot_of("a") == 2);
        s.update({{"a", Kind::Usb}, {"b", Kind::Usb}}, 0, false);  // XInput leaves: nobody moves back (sticky)
        CHECK(s.slot_of("b") == 1 && s.slot_of("a") == 2 && s.status(0) == Slot::Absent);
        s.update({{"a", Kind::Usb}}, 0, false);  // "b" unplugged
        CHECK(s.status(1) == Slot::Disconnected && s.slot_of("b") == -1 && s.slot_of("a") == 2);
        s.update({{"a", Kind::Usb}, {"c", Kind::Usb}}, 0, false);  // a new one takes the lowest free slot
        CHECK(s.slot_of("c") == 0 && s.status(1) == Slot::Disconnected);
        s.update({{"a", Kind::Usb}, {"c", Kind::Usb}}, 0b0010, true);  // Steam overlay + an XInput controller
        CHECK(s.status(0) == Slot::Occupied && s.steam(0) && s.status(2) == Slot::Occupied && s.steam(2) &&
              s.status(1) == Slot::Occupied && !s.steam(1));
        s.update({{"a", Kind::Usb}, {"c", Kind::Usb}}, 0, true);  // Steam overlay, no XInput controller: Kiln's
        CHECK(s.status(0) == Slot::Ready && s.status(2) == Slot::Ready && !s.steam(0));
        Slots t;
        t.update({{"x", Kind::Bluetooth}, {"y", Kind::Unsupported}, {"z", Kind::Usb}}, 0, false);
        CHECK(t.status(0) == Slot::Ready && t.status(1) == Slot::Bluetooth && t.status(2) == Slot::Unsupported);
        t.update({{"x", Kind::Bluetooth}, {"y", Kind::Unsupported}, {"z", Kind::Usb}}, 0b0111, false);
        CHECK(t.status(3) == Slot::Ready && t.slot_of("z") == 3 && t.unplaced() == 2);
        Slots full;
        full.update({{"1", Kind::Usb}, {"2", Kind::Usb}, {"3", Kind::Usb}, {"4", Kind::Usb}, {"5", Kind::Usb}}, 0, false);
        CHECK(full.unplaced() == 1 && full.slot_of("5") == -1 && full.status(3) == Slot::Ready);
        full.failed("2");
        CHECK(full.status(1) == Slot::Disconnected && full.slot_of("2") == -1);
    }

    // ---- the feed: edges in order, merged moves, resets, holds, quiet, gaps ----
    {
        Feed f;
        Sample out[300];
        Input in;
        in.click = true;  // press and release between two reads: both edges come, in order
        f.report(0, in, 10, false);
        in.click = false;
        f.report(0, in, 11, false);
        size_t n = f.read(0, out, 300);
        CHECK(n == 2 && out[0].click_down && out[0].clicked && out[1].click_up && !out[1].clicked && out[0].seq < out[1].seq);
        CHECK(out[0].contacts == 1 && !out[0].active);
        const uint64_t after = out[n - 1].seq;
        f.report(0, in, 12, false);  // nothing changed: nothing published
        CHECK(f.read(after, out, 300) == 0);
        in.active = true, in.x = 100, in.id = 7;  // a finger down: an edge
        f.report(0, in, 13, false);
        in.x = 200;  // moves not read yet merge into one
        f.report(0, in, 14, false);
        in.x = 300;
        f.report(0, in, 15, false);
        n = f.read(after, out, 300);
        CHECK(n == 2 && out[0].active && std::fabs(out[0].x - 100.f / 1919.f) < 1e-6f && out[0].id == 7 &&
              std::fabs(out[1].x - 300.f / 1919.f) < 1e-6f && out[1].time_ms == 15);
        const uint64_t after2 = out[n - 1].seq;
        in.x = 400;  // a move after a read is its own sample
        f.report(0, in, 16, false);
        in.active = false;  // the finger lifts: an edge, X kept
        f.report(0, in, 17, false);
        n = f.read(after2, out, 300);
        CHECK(n == 2 && std::fabs(out[0].x - 400.f / 1919.f) < 1e-6f && !out[1].active && std::fabs(out[1].x - 400.f / 1919.f) < 1e-6f);
        const uint64_t after3 = out[n - 1].seq;
        // a click held through a reset (focus lost, a world change): released by Kiln, up until released and pressed again
        in.click = true;
        f.report(0, in, 20, false);
        f.reset(0, 21);
        n = f.read(after3, out, 300);
        CHECK(n == 2 && out[0].click_down && out[1].click_up && (out[1].flags & kTouchReset) && !out[1].clicked);
        const uint64_t after4 = out[n - 1].seq;
        f.report(0, in, 22, false);  // still held: nothing (no new press)
        CHECK(f.read(after4, out, 300) == 0);
        in.click = false;
        f.report(0, in, 23, false);  // released: nothing to say (it was already up)
        CHECK(f.read(after4, out, 300) == 0);
        in.click = true;
        f.report(0, in, 24, false);  // pressed again: a new press
        n = f.read(after4, out, 300);
        CHECK(n == 1 && out[0].click_down);
        const uint64_t after5 = out[0].seq;
        // quiet (the game window not in front): nothing published; a press made then is held, not a press when back
        f.reset(0, 25);
        in.click = false;
        f.report(0, in, 26, true);
        in.click = true;
        f.report(0, in, 27, true);
        n = f.read(after5, out, 300);
        CHECK(n == 1 && (out[0].flags & kTouchReset));
        const uint64_t after6 = out[0].seq;
        f.report(0, in, 28, false);  // back in front, the press still held: not a press
        CHECK(f.read(after6, out, 300) == 0);
        // two controllers: their samples interleave in one order
        Input a, b;
        a.click = true;
        b.active = true;
        b.x = 50;
        f.report(1, a, 30, false);
        f.report(2, b, 31, false);
        n = f.read(after6, out, 300);
        CHECK(n == 2 && out[0].controller == 1 && out[1].controller == 2);
        // nobody reads: the oldest go, the first sample read after them says GAP
        Feed g;
        Input t;
        for (int i = 0; i < 600; ++i) {
            t.click = (i % 2) == 0;
            g.report(0, t, 100 + i, false);
        }
        CHECK(g.queued() == kFeedCap);
        n = g.read(0, out, 300);
        CHECK(n == kFeedCap && (out[0].flags & kTouchGap) && !(out[1].flags & kTouchGap));
        CHECK(g.read(out[n - 1].seq, out, 300) == 0);
        CHECK(g.published(0) == 600);
        // forget: the next sample of the slot is a first one again (a new device)
        Feed h;
        Input k;
        k.active = true, k.x = 10;
        h.report(3, k, 1, false);
        h.forget(3, 2);
        h.report(3, k, 3, false);
        n = h.read(0, out, 300);
        CHECK(n == 3 && out[0].active && (out[1].flags & kTouchReset) && !out[1].active && out[2].active);
    }

    // A failed read does not prove the output transport is gone. Retry an unacknowledged zero at retirement.
    for (bool exiting : {false, true}) {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("fault")};
        m.rescan(0, false, 1);
        auto p = t.ports["fault"];
        uint32_t result = 1;
        m.output(0, 1, 0, {}, &result);
        p->write_result = 31;
        m.on_failed(t.tokens["fault"], 31, 2);
        auto before = p->writes.size();
        p->write_result = 0;
        if (exiting) m.shutdown();
        else m.rescan(0, false, 3);
        CHECK(before == 3 && p->writes.size() == before + 1 && is_zero_report(p->writes.back()) && p->stopped);
        m.shutdown();
    }
    // Shutdown can occur after enumeration and before the next queued open, during retirement.
    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("one")};
        m.rescan(0, false, 1);
        uint32_t result = 0;
        m.output(0, 1, 0, {}, &result);
        t.devices = {usb("two")};
        t.ports["one"]->before_stop = [&] { m.on_failed(t.tokens["one"], 31, 3); m.shutdown(); };
        m.rescan(0, false, 2);
        CHECK(t.opened.size() == 1 && m.open_ports() == 0 && t.ports["one"]->stops == 1);
    }
    // A repeated interface listing cannot create a second reader or authorize an unqualified collection.
    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("same"), usb("same")};
        m.rescan(0, false, 1);
        CHECK(m.open_ports() == 1 && t.opened.size() == 1);
        m.shutdown();
    }
    // A slot change is not a physical release on the same open device.
    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("held")};
        m.rescan(0, false, 1);
        auto pressed = touch(true, false, 0), idle = report();
        const auto token = t.tokens["held"];
        m.on_report(token, idle.data(), idle.size(), 2);  // a reader's first report: a click must start up to count
        m.on_report(token, pressed.data(), pressed.size(), 2);
        m.world(3);
        m.rescan(1, false, 4);
        m.on_report(token, pressed.data(), pressed.size(), 5);
        Sample out[8];
        auto n = m.read(0, out, 8);
        CHECK(n == 2 && out[0].click_up && out[1].controller == 1 && !out[1].clicked && !out[1].click_down);
        auto released = report();
        m.on_report(token, released.data(), released.size(), 6);
        m.on_report(token, pressed.data(), pressed.size(), 7);
        n = m.read(0, out, 8);
        CHECK(n && out[n - 1].click_down);
        m.shutdown();
    }
    // A finger can stay on the touchpad through click-up, then lift before the UI reads either change.
    {
        Feed f;
        Input in;
        Sample out[8];
        in.click = in.active = true;
        f.report(0, in, 1, false);
        CHECK(f.read(0, out, 8) == 1 && out[0].click_down);
        in.click = false;
        f.report(0, in, 2, false);
        in.active = false;
        f.report(0, in, 3, false);
        f.reset_all(4);
        CHECK(f.read(1, out, 8) == 1 && out[0].click_up && (out[0].flags & kTouchReset) && !out[0].active);
        CHECK(f.read(2, out, 8) == 1 && !out[0].click_up);  // do not repeat an already observed click-up
    }
    // A slow device open can return after the scan thread exit wait.
    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("slow")};
        std::latch opening(1), resume(1);
        t.before_open = [&] { opening.count_down(); wait_seen(resume); };
        std::thread scan([&] { m.rescan(0, false, 1); });
        wait_seen(opening);
        m.shutdown();
        resume.count_down();
        scan.join();
        m.rescan(0, false, 2);
        CHECK(m.open_ports() == 0 && t.opened.size() == 1 && m.status(0) != Slot::Ready);
    }

    // A motor command in flight cannot arrive after the zero at slot retirement.
    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("race")};
        m.rescan(0, false, 1);
        auto p = t.ports["race"];
        std::latch writing(1), resume(1);
        std::atomic<bool> first{true};
        p->before_write = [&] { if (first.exchange(false)) { writing.count_down(); wait_seen(resume); } };
        uint32_t result = 1;
        std::thread send([&] { m.output(0, 1, 0, {}, &result); });
        wait_seen(writing);
        m.crash_zero();  // a crash while a write owns the port must not block or start a second write
        CHECK(p->writes.empty());
        std::thread move([&] { m.rescan(1, false, 2); });
        resume.count_down();
        move.join();
        send.join();
        CHECK(result == 0 && p->writes.size() == 2 && is_zero_report(p->writes.back()));
        m.shutdown();
    }

    // Menu, host A, menu, join, host B and back to A. Never flush an unread click into a new world.
    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("p")};
        m.rescan(0, false, 1);
        const auto press = touch(true, true, 200), up = touch(false, false, 200);
        Sample out[8];
        uint64_t seq = 0;
        for (uint64_t i = 0; i < 5; ++i) {
            m.on_report(t.tokens["p"], up.data(), up.size(), 10 * i + 2);
            m.on_report(t.tokens["p"], press.data(), press.size(), 10 * i + 3);
            m.world(10 * i + 4);
            CHECK(m.read(seq, out, 8) == 1 && (out[0].flags & kTouchReset) && out[0].click_up);
            seq = out[0].seq;
            m.on_report(t.tokens["p"], press.data(), press.size(), 10 * i + 5);
            CHECK(m.read(seq, out, 8) == 1 && !out[0].clicked && !out[0].click_down);
            seq = out[0].seq;
        }
        m.shutdown();
    }

    {
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("background")};
        m.focus(false, 1);  // first open follows a focus loss
        m.rescan(0, false, 2);
        const auto press = touch(true, true, 200);
        int moved = 0;
        m.on_moved = [&](int) { ++moved; };
        m.on_report(t.tokens["background"], press.data(), press.size(), 3);
        CHECK(m.published(0) == 0 && moved == 0);
        m.focus(true, 4);
        m.on_report(t.tokens["background"], press.data(), press.size(), 5);
        Sample out[8];
        CHECK(m.read(0, out, 8) == 1 && !out[0].click_down);
        m.shutdown();
    }
    // ---- the manager over a fake transport ----
    {
        // no DualSense at all: an XInput controller coming and going is XInput's own business (input.cpp re-sends its
        // motors): no slot change here (no second re-send, no "occupied" line), nothing opened, nothing served
        FakeTransport t;
        Manager m(&t);
        std::vector<int> changed;
        m.on_slot_changed = [&](int c) { changed.push_back(c); };
        m.rescan(0, false, 1000);
        m.rescan(0b0001, false, 1100);
        CHECK(m.status(0) == Slot::Occupied);
        m.rescan(0b0101, true, 1200);
        m.rescan(0, false, 1300);
        CHECK(changed.empty() && t.opened.empty() && m.open_ports() == 0);
        m.rescan(1, false, 1400, 1);  // drawing off, only the scan saw the controller arrive
        m.rescan(1, false, 1500);
        CHECK(changed == std::vector<int>{0});
        uint32_t res = 99;
        CHECK(!m.output(0, 1.f, 1.f, {}, &res) && res == 99);  // never routed here: XInput's
        m.shutdown();
    }
    {
        FakeTransport t;
        Manager m(&t);
        std::vector<int> changed, moved;
        m.on_slot_changed = [&](int c) { changed.push_back(c); };
        m.on_moved = [&](int c) { moved.push_back(c); };
        Device xbox = usb("\\\\?\\hid#vid_045e&pid_0b12#1");
        xbox.vid = 0x045E;
        t.devices = {usb("\\\\?\\hid#vid_054c&pid_0ce6#b"), bluetooth("\\\\?\\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#a"),
                     usb("\\\\?\\hid#vid_054c&pid_09cc#c", 0x09CC), xbox};
        m.rescan(0, false, 1000);
        // only the wired DualSense is opened; the Bluetooth one, the DualShock 4 and the Xbox controller never are
        CHECK(t.opened.size() == 1 && t.opened[0] == "\\\\?\\hid#vid_054c&pid_0ce6#b");
        const std::string ds1 = "\\\\?\\hid#vid_054c&pid_0ce6#b";
        CHECK(m.status(0) == Slot::Ready && m.status(1) == Slot::Unsupported && m.status(2) == Slot::Bluetooth);
        // The USB device gets the first slot, followed by diagnostics.
        CHECK(changed == (std::vector<int>{0, 1, 2}));
        uint32_t res = 99;
        CHECK(m.output(0, 0.5f, 1.f, {}, &res) && res == 0);
        const auto want = usb_output(128, 255);
        CHECK(t.ports[ds1]->writes.size() == 1 && t.ports[ds1]->writes[0] == std::vector<uint8_t>(want.begin(), want.end()));
        CHECK(!m.output(1, 1.f, 1.f, {}, &res) && !m.output(2, 1.f, 1.f, {}, &res) && !m.output(3, 1.f, 1.f, {}, &res));  // not routed: XInput's
        t.ports[ds1]->write_result = 31;  // a failed write is its answer
        CHECK(m.output(0, 0.f, 0.f, {}, &res) && res == 31);
        t.ports[ds1]->write_result = 0;
        const auto before_retry = t.ports[ds1]->writes.size();
        m.rescan(0, false, 1001);
        CHECK(t.ports[ds1]->writes.size() == before_retry + 1 && is_zero_report(t.ports[ds1]->writes.back()));
        CHECK(m.output(0, 0.2f, 0.f, {}, &res) && res == 0);  // running again
        // reports: the feed (by token) and the active controller
        auto r = touch(true, true, 500), idle = report();
        m.on_report(t.tokens[ds1], idle.data(), idle.size(), 1001);  // the reader's first report: nothing held
        const uint64_t base = newest(m);
        m.on_report(t.tokens[ds1], r.data(), r.size(), 1001);
        auto still = report();
        still[1] = 255;
        m.on_report(t.tokens[ds1], still.data(), still.size(), 1002);
        m.on_report(9999, r.data(), r.size(), 1003);  // an unknown token: nothing
        Sample out[16];
        size_t n = m.read(base, out, 16);
        CHECK(n == 2 && out[0].controller == 0 && out[0].click_down && out[0].active && out[1].click_up && !out[1].active);
        CHECK(moved == (std::vector<int>{0, 0}));  // the click, then the stick
        CHECK(m.published(0) == 3 && m.reports(0) == 3);
        ++still[7];  // the report counter advances while the stick is held
        m.on_report(t.tokens[ds1], still.data(), still.size(), 1003);
        CHECK(moved.size() == 2);
        const uint64_t seen = out[n - 1].seq;
        // focus lost: no samples until back, and a press made meanwhile is not a press when back
        m.focus(false, 1004);
        m.on_report(t.tokens[ds1], r.data(), r.size(), 1005);
        CHECK(m.read(seen, out, 16) == 0);
        m.focus(true, 1006);
        m.on_report(t.tokens[ds1], r.data(), r.size(), 1007);
        n = m.read(seen, out, 16);
        CHECK(n == 1 && !out[0].click_down && !out[0].clicked && out[0].active);  // the finger, not the held press
        auto lifted = touch(false, true, 500);
        m.on_report(t.tokens[ds1], lifted.data(), lifted.size(), 1008);  // the click comes up: nothing changed for readers
        CHECK(m.read(out[0].seq, out, 16) == 0);
        const uint64_t seen2 = out[0].seq;
        m.on_report(t.tokens[ds1], r.data(), r.size(), 1009);  // pressed in front: a press
        n = m.read(seen2, out, 16);
        CHECK(n == 1 && out[0].click_down);
        // a world change: what is held is let go (no click or finger carried into the next world)
        m.world(1010);
        n = m.read(out[0].seq, out, 16);
        CHECK(n == 1 && (out[0].flags & kTouchReset) && out[0].click_up && !out[0].active);
        // XInput arrives at slot 0: the DualSense moves to slot 1, its running motors stopped first
        changed.clear();
        CHECK(m.active_slot() == 0);
        const size_t w0 = t.ports[ds1]->writes.size();
        m.rescan(0b0001, false, 2000);
        CHECK(m.status(0) == Slot::Occupied && m.status(1) == Slot::Ready && t.opened.size() == 1);  // the same port
        CHECK(t.ports[ds1]->writes.size() == w0 + 1 && is_zero_report(t.ports[ds1]->writes.back()));
        CHECK(m.active_slot() == 1);  // the same controller, not the new XInput occupant
        CHECK(changed == (std::vector<int>{0, 1, 2, 3}));
        CHECK(!m.output(0, 1.f, 1.f, {}, &res) && m.output(1, 1.f, 0.f, {}, &res) && res == 0);
        // A DualSense Edge takes a diagnostic slot.
        const std::string ds2 = "\\\\?\\hid#vid_054c&pid_0df2#e";
        t.devices.push_back(usb(ds2, kDualSenseEdge));
        m.rescan(0b0001, false, 2100);
        CHECK(t.opened.size() == 2 && m.open_ports() == 2 && m.status(2) == Slot::Ready);
        // the DualSense unplugged: its running motors stopped before its port is; the Edge keeps its slot
        const size_t w1 = t.ports[ds1]->writes.size();
        t.devices.erase(t.devices.begin());  // ds1
        m.rescan(0b0001, false, 2200);
        CHECK(t.ports[ds1]->stopped && t.ports[ds1]->writes.size() == w1 + 1 && is_zero_report(t.ports[ds1]->writes.back()));
        CHECK(t.opened.size() == 2 && t.opened[1] == ds2 && m.status(2) == Slot::Ready);
        CHECK(m.active_slot() == -1);
        m.shutdown();
    }
    {
        // two wired pads: each its own slot, port and motors; reports go to their own slot
        FakeTransport t;
        Manager m(&t);
        const std::string a = "\\\\?\\hid#vid_054c&pid_0ce6#a", b = "\\\\?\\hid#vid_054c&pid_0ce6#b";
        t.devices = {usb(b), usb(a)};
        m.rescan(0, false, 1000);
        CHECK(m.status(0) == Slot::Ready && m.status(1) == Slot::Ready && t.opened.size() == 2);
        uint32_t res = 0;
        CHECK(m.output(0, 1.f, 0.f, {}, &res) && m.output(1, 0.f, 1.f, {}, &res));
        CHECK(t.ports[a]->writes.size() == 1 && t.ports[a]->writes[0][4] == 255 && t.ports[a]->writes[0][3] == 0);
        CHECK(t.ports[b]->writes.size() == 1 && t.ports[b]->writes[0][3] == 255 && t.ports[b]->writes[0][4] == 0);
        auto ra = touch(true, false, 0), rb = touch(false, true, 1919), idle = report();
        m.on_report(t.tokens[a], idle.data(), idle.size(), 1000);  // a's reader starts with the click up
        const uint64_t base = newest(m);
        m.on_report(t.tokens[b], rb.data(), rb.size(), 1001);
        m.on_report(t.tokens[a], ra.data(), ra.size(), 1002);
        Sample out[4];
        const size_t n = m.read(base, out, 4);
        CHECK(n == 2 && out[0].controller == 1 && out[0].active && out[0].x == 1.f && out[1].controller == 0 && out[1].click_down);
        m.shutdown();
    }
    {
        // failed I/O: Disconnected, not opened again for kRetryMs, then again; an open that fails waits the same
        FakeTransport t;
        Manager m(&t);
        const std::string p = "\\\\?\\hid#vid_054c&pid_0ce6#1";
        t.devices = {usb(p)};
        m.rescan(0, false, 1000);
        CHECK(m.status(0) == Slot::Ready && t.opened.size() == 1);
        auto held = touch(true, false, 0), idle = report();
        m.on_report(t.tokens[p], idle.data(), idle.size(), 1001);
        const uint64_t base = newest(m);
        m.on_report(t.tokens[p], held.data(), held.size(), 1001);
        uint32_t motor = 0;
        CHECK(m.output(0, 1.f, 0.f, {}, &motor));
        m.on_failed(t.tokens[p], 1167, 1002);
        CHECK(is_zero_report(t.ports[p]->writes.back()));
        CHECK(m.status(0) == Slot::Disconnected && m.last_error() == 1167);
        Sample out[8];
        const size_t n = m.read(base, out, 8);
        CHECK(n == 2 && out[1].click_up && (out[1].flags & kTouchReset));  // the held click is let go
        uint32_t res = 0;
        CHECK(!m.output(0, 1.f, 1.f, {}, &res));  // nothing routed to a failed device
        m.rescan(0, false, 2000);  // still listed, within kRetryMs: not opened again; its old port stopped
        CHECK(t.opened.size() == 1 && t.ports[p]->stopped && m.open_ports() == 0);
        CHECK(m.status(0) == Slot::Disconnected);  // no port during backoff
        CHECK(m.output(0, 1.f, 1.f, {}, &res) && res == 1167);
        int reconnected = 0;
        m.on_slot_changed = [&](int c) { if (m.status(c) == Slot::Ready) ++reconnected; };
        m.rescan(0, false, 1002 + kRetryMs);
        CHECK(reconnected == 1);  // retry success with unchanged descriptor re-sends the mix
        CHECK(t.opened.size() == 2 && m.open_ports() == 1);
        t.refuse.insert(p);
        m.on_failed(t.tokens[p], 31, 8000);
        m.rescan(0, false, 8000 + kRetryMs);
        CHECK(t.opened.size() == 3 && m.open_ports() == 0 && m.last_error() == 5);
        CHECK(m.status(0) == Slot::Disconnected);  // a failed open cannot advertise availability
        m.rescan(0, false, 8000 + kRetryMs + 1000);
        CHECK(t.opened.size() == 3);  // the refused open waits too
        t.refuse.clear();
        t.fail_start = true;
        m.rescan(0, false, 8000 + 2 * kRetryMs);
        CHECK(m.status(0) == Slot::Disconnected && m.open_ports() == 0 && m.last_error() == 8);
        m.shutdown();
    }
    {
        // a stop that was not delivered is sent once when the device is opened again
        FakeTransport t;
        Manager m(&t);
        const std::string p = "\\\\?\\hid#vid_054c&pid_0ce6#owed";
        t.devices = {usb(p)};
        m.rescan(0, false, 1000);
        uint32_t res = 0;
        CHECK(m.output(0, 1.f, 0.f, {}, &res) && !res);
        const auto old = t.ports[p];
        old->write_result = 31;
        m.on_failed(t.tokens[p], 1167, 1100);
        t.devices.clear();
        m.rescan(0, false, 1200);
        CHECK(old->stopped && m.open_ports() == 0);
        t.devices = {usb(p)};
        size_t at_change = 0;  // the reports the new port had when the slot's effects may be sent again
        m.on_slot_changed = [&](int) { at_change = t.ports[p]->writes.size(); };
        m.rescan(0, false, 1100 + kRetryMs);
        CHECK(t.ports[p] != old && t.ports[p]->writes.size() == 1 && is_zero_report(t.ports[p]->writes[0]) && at_change == 1);
        m.rescan(0, false, 1200 + kRetryMs);
        CHECK(t.ports[p]->writes.size() == 1);
        m.shutdown();
    }
    {
        // a DualSense stops its motors some seconds after a report, so each scan repeats the report while a motor runs
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("held")};
        m.rescan(0, false, 1000);
        const auto& w = t.ports["held"]->writes;
        uint32_t res = 0;
        CHECK(m.output(0, 0.5f, 0.f, r2(kStiff), &res) && !res && w.size() == 1);
        m.rescan(0, false, 2000);
        m.rescan(0, false, 3000);
        CHECK(w.size() == 3 && w[1] == w[0] && w[2] == w[0]);
        t.ports["held"]->write_result = 31;  // after a failed report the next scan sends it again
        m.rescan(0, false, 4000);
        t.ports["held"]->write_result = 0;
        const size_t failed = w.size();
        m.rescan(0, false, 5000);
        CHECK(w.size() == failed + 1 && w.back() == w[0]);
        CHECK(m.output(0, 0.f, 0.f, r2(kStiff), &res) && !res);  // a trigger effect needs no repeat
        size_t n = w.size();
        m.rescan(0, false, 6000);
        CHECK(w.size() == n);
        // the window loses focus and the scan runs before the mute pass: the scan stops the motor
        CHECK(m.output(0, 0.5f, 0.f, {}, &res) && !res);
        m.focus(false, 6500);
        n = w.size();
        m.rescan(0, false, 7000);
        m.rescan(0, false, 8000);
        CHECK(w.size() == n + 1 && is_zero_report(w.back()));
        m.shutdown();
    }
    {
        // the device is opened again with a stop pending, and a rumble starts before that stop is sent: only the rumble goes out
        FakeTransport t;
        Manager m(&t);
        const std::string p = "\\\\?\\hid#vid_054c&pid_0ce6#1", second = "\\\\?\\hid#vid_054c&pid_0ce6#2";
        t.devices = {usb(p)};
        m.rescan(0, false, 1000);
        uint32_t res = 0;
        CHECK(m.output(0, 1.f, 0.f, {}, &res) && !res);
        const auto old = t.ports[p];
        old->write_result = 31;
        m.on_failed(t.tokens[p], 1167, 1100);
        t.devices = {usb(p), usb(second)};
        t.before_open = [&] {
            if (t.ports[p] != old) CHECK(m.output(0, 0.f, 1.f, {}, &res) && !res);  // the second device opens: the first is ready
        };
        m.rescan(0, false, 1100 + kRetryMs);
        CHECK(t.ports[p] != old && t.ports[p]->writes.size() == 1 && t.ports[p]->writes[0][3] == 255);
        t.before_open = {};
        m.shutdown();
    }
    {
        // Steam Input: overlay + an XInput controller: every DualSense is left to Steam (its port closed, motors stopped)
        FakeTransport t;
        Manager m(&t);
        const std::string p = "\\\\?\\hid#vid_054c&pid_0ce6#s";
        t.devices = {usb(p)};
        m.rescan(0, true, 1000);  // the overlay, no XInput controller: Kiln's
        CHECK(m.status(0) == Slot::Ready && t.opened.size() == 1);
        uint32_t res = 0;
        CHECK(m.output(0, 1.f, 0.f, {}, &res));
        m.rescan(0b0010, true, 1100);  // Steam presents a controller at XInput 1
        CHECK(m.status(0) == Slot::Occupied && m.steam(0) && t.ports[p]->stopped && is_zero_report(t.ports[p]->writes.back()));
        CHECK(!m.output(0, 1.f, 0.f, {}, &res));
        m.rescan(0b0010, true, 1200);
        CHECK(t.opened.size() == 1);  // not opened while Steam has it
        CHECK(m.place(p) == Manager::kNoPlace);  // nor is its input Kiln's
        m.rescan(0, true, 1300);      // the XInput controller left: Kiln's again
        CHECK(t.opened.size() == 2 && m.status(0) == Slot::Ready);
        m.shutdown();
    }
    {
        // where the input of the DualSense at a path goes: its slot, also when its motors cannot be opened
        FakeTransport t;
        Manager m(&t);
        const std::string p = "\\\\?\\hid#vid_054c&pid_0ce6#i";
        CHECK(m.place(p) == Manager::kNoPlace);
        t.devices = {usb(p)};
        m.rescan(0b0001, false, 1000);
        CHECK(m.place(p) == 1 && m.place("other") == Manager::kNoPlace);
        m.rescan(0b0011, false, 1100);
        CHECK(m.place(p) == 2);
        t.devices[0].in_len = 78;  // Bluetooth's reports
        m.rescan(0, false, 1200);
        CHECK(m.place(p) == Manager::kNotServed);
        t.devices.clear();
        m.rescan(0, false, 1300);
        CHECK(m.place(p) == Manager::kNoPlace);
        m.shutdown();
    }
    {
        // shutdown and the crash stop: a zero report to every open device whose motors Kiln ran, nothing to the others,
        // then every port stopped
        FakeTransport t;
        Manager m(&t);
        const std::string ran = "\\\\?\\hid#vid_054c&pid_0ce6#1", quiet = "\\\\?\\hid#vid_054c&pid_0ce6#2";
        t.devices = {usb(ran), usb(quiet)};
        m.rescan(0, false, 1000);
        uint32_t done = 1;
        CHECK(m.output(0, 1.f, 0.f, {}, &done) && !done && m.output(0, 0.f, 0.f, {}, &done) && !done);
        CHECK(m.output(1, 0.f, 0.f, {}, &done) && !done);  // a stop alone runs nothing
        const size_t to_ran = t.ports[ran]->writes.size(), to_quiet = t.ports[quiet]->writes.size();
        m.crash_zero();
        CHECK(t.ports[ran]->writes.size() == to_ran + 1 && is_zero_report(t.ports[ran]->writes.back()));
        CHECK(t.ports[quiet]->writes.size() == to_quiet);
        // its reader failed and it was opened again: still the device Kiln ran
        m.on_failed(t.tokens[ran], 1, 1100);
        m.rescan(0, false, 1200);
        m.rescan(0, false, 1100 + kRetryMs + 1);
        CHECK(m.open_ports() == 2);
        const size_t again = t.ports[ran]->writes.size();
        m.shutdown();
        CHECK(t.ports[ran]->writes.size() == again + 1 && is_zero_report(t.ports[ran]->writes.back()));
        CHECK(t.ports[quiet]->writes.size() == to_quiet);
        for (auto& [path, port] : t.ports) CHECK(port->stopped);
        CHECK(m.open_ports() == 0);
        uint32_t res = 0;
        CHECK(m.output(0, 1.f, 1.f, {}, &res) && res == 1167);  // the slot is still Ready, nothing open: never written
        // nothing was ever written to an unknown device, nor to a Bluetooth one
        for (auto& [path, port] : t.ports) CHECK(path.find("054c") != std::string::npos);
    }
    {
        // motors and triggers in one report: neither ends the other; a release goes out once
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("both"), usb("other")};
        m.rescan(0, false, 1000);
        auto& w = t.ports["both"]->writes;
        uint32_t res = 1;
        CHECK(m.output(0, 1.f, 0.f, {}, &res) && !res && trigger_flags(w.back()) == 0);  // Kiln never set a trigger: no trigger bits
        CHECK(m.output(0, 1.f, 0.f, r2(kStiff), &res) && !res && w.back()[4] == 255 && w.back()[1] == 0x07 && r2_is(w.back(), kStiff));
        CHECK(m.output(0, 0.f, 0.f, r2(kStiff), &res) && !res && w.back()[1] == 0x04 && r2_is(w.back(), kStiff));
        CHECK(m.output(0, 0.f, 1.f, l2(kBuzz), &res) && !res && w.back()[3] == 255 && r2_is(w.back(), off()) && l2_is(w.back(), kBuzz));
        CHECK(m.output(0, 0.f, 1.f, l2(kBuzz), &res) && trigger_flags(w.back()) == 0x08);
        CHECK(m.output(0, 0.f, 0.f, {}, &res) && w.back()[1] == 0x08 && l2_is(w.back(), off()));
        CHECK(m.output(0, 0.f, 0.f, {}, &res) && is_zero_report(w.back()));
        const size_t n = w.size();
        m.rescan(0, false, 1100);
        CHECK(w.size() == n);  // no stop is pending
        m.shutdown();
        CHECK(t.ports["other"]->writes.empty());
    }
    {
        // a failed release while a motor runs, and a failed motor stop while a trigger has an effect: the scan sends it again
        // and does not change the other
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("retry")};
        m.rescan(0, false, 1000);
        auto port = t.ports["retry"];
        auto& w = port->writes;
        uint32_t res = 0;
        CHECK(m.output(0, 1.f, 0.f, r2(kStiff), &res) && !res);
        port->write_result = 31;
        size_t n = w.size();
        CHECK(m.output(0, 1.f, 0.f, {}, &res) && res == 31 && w.size() == n + 2);  // tried twice at once
        port->write_result = 0;
        m.rescan(0, false, 1100);
        CHECK(w.size() == n + 3 && r2_is(w.back(), off()) && w.back()[4] == 255);
        CHECK(m.output(0, 1.f, 0.f, l2(kClick), &res) && !res);
        port->write_result = 31;
        CHECK(m.output(0, 0.f, 0.f, l2(kClick), &res) && res == 31);
        port->write_result = 0;
        n = w.size();
        m.rescan(0, false, 1200);
        CHECK(w.size() == n + 1 && w.back()[1] == 0x08 && l2_is(w.back(), kClick));  // no motor bits: the motor stops
        m.rescan(0, false, 1300);
        CHECK(w.size() == n + 1);
        // no motor runs: a failed release is sent again on the same port too
        port->write_result = 31;
        CHECK(m.output(0, 0.f, 0.f, {}, &res) && res == 31);
        port->write_result = 0;
        n = w.size();
        m.rescan(0, false, 1400);
        CHECK(w.size() == n + 1 && w.back()[1] == 0x08 && l2_is(w.back(), off()));
        // a report that stops a motor and starts an effect fails, then the window loses focus: the retry only stops
        CHECK(m.output(0, 1.f, 0.f, {}, &res) && !res);
        port->write_result = 31;
        CHECK(m.output(0, 0.f, 0.f, l2(kStiff), &res) && res == 31);
        port->write_result = 0;
        m.focus(false, 1450);
        n = w.size();
        m.rescan(0, false, 1500);
        CHECK(w.size() == n + 1 && w.back()[1] == 0x08 && l2_is(w.back(), off()));
        m.focus(true, 1550);
        CHECK(m.output(0, 0.f, 0.f, l2(kStiff), &res) && !res);
        m.shutdown();
        CHECK(l2_is(w.back(), off()) && port->stopped);
    }
    {
        // a trigger is released when its controller changes slot, fails or is left to Steam, and when the game crashes
        const auto playing = [](FakeTransport& t, Manager& m) {
            t.devices = {usb("pad")};
            m.rescan(0, false, 1000);
            uint32_t res = 1;
            CHECK(m.output(0, 0.f, 0.f, trigger::Triggers{kStiff, kClick}, &res) && !res);
        };
        const auto released = [](const std::vector<uint8_t>& w) { return w[1] == 0x0C && l2_is(w, off()) && r2_is(w, off()); };
        uint32_t res = 0;
        {
            FakeTransport t;
            Manager m(&t);
            playing(t, m);
            auto& w = t.ports["pad"]->writes;
            m.rescan(0b0001, false, 1100);  // XInput takes the slot
            CHECK(m.status(1) == Slot::Ready && w.size() == 2 && released(w.back()));
            CHECK(!m.output(0, 0.f, 0.f, l2(kStiff), &res) && w.size() == 2);
            CHECK(m.output(1, 0.f, 0.f, l2(kStiff), &res) && !res && l2_is(w.back(), kStiff));
            m.crash_zero();
            CHECK(w.back()[1] == 0x08 && l2_is(w.back(), off()));
        }
        {
            FakeTransport t;
            Manager m(&t);
            playing(t, m);
            m.rescan(0b0010, true, 1100);
            CHECK(t.ports["pad"]->stopped && released(t.ports["pad"]->writes.back()));
        }
        {
            // a pad that was unplugged with an effect gets a release when it is opened again
            FakeTransport t;
            Manager m(&t);
            playing(t, m);
            const auto old = t.ports["pad"];
            old->write_result = 1167;
            m.on_failed(t.tokens["pad"], 1167, 1100);
            t.devices.clear();
            m.rescan(0, false, 1200);
            CHECK(old->stopped);
            t.devices = {usb("pad")};
            m.rescan(0, false, 1100 + kRetryMs);
            CHECK(t.ports["pad"] != old && t.ports["pad"]->writes.size() == 1 && released(t.ports["pad"]->writes[0]));
        }
    }
    {
        // refused while the window is not in front, or when an XInput controller takes the slot: no effect goes out, but a
        // pending stop does
        FakeTransport t;
        Manager m(&t);
        bool taken = false;
        m.precedence = [&] { return taken ? Precedence{0b0001, false} : Precedence{}; };
        t.devices = {usb("refuse")};
        m.rescan(0, false, 1000);
        auto& w = t.ports["refuse"]->writes;
        uint32_t res = 0;
        m.focus(false, 1001);
        CHECK(m.output(0, 0.f, 0.f, l2(kStiff), &res) && res == 995 && w.empty());
        m.focus(true, 1002);
        CHECK(m.output(0, 1.f, 0.f, l2(kStiff), &res) && !res && w.size() == 1);
        taken = true;
        CHECK(m.output(0, 1.f, 0.f, l2(kClick), &res) && res == 1167 && w.size() == 1);
        CHECK(m.output(0, 0.f, 0.f, l2(kClick), &res) && res == 1167 && w.size() == 2 && w[1][1] == 0x08 && l2_is(w[1], off()));
        CHECK(m.output(0, 0.f, 0.f, l2(kClick), &res) && res == 1167 && w.size() == 2);  // nothing to stop: no report
        // a release in a refused report with a motor is sent by the next scan, and the running motor continues
        taken = false;
        CHECK(m.output(0, 1.f, 0.f, l2(kStiff), &res) && !res && w.size() == 3);
        taken = true;
        CHECK(m.output(0, 0.5f, 0.f, {}, &res) && res == 1167 && w.size() == 3);
        taken = false;
        m.rescan(0, false, 1100);
        CHECK(w.size() == 4 && w[3][4] == 255 && l2_is(w[3], off()));
        m.shutdown();
    }
    {
        // the public functions -> the mixer -> one pass -> the report; an XInput controller gets no call for a trigger
        FakeTransport t;
        Manager m(&t);
        t.devices = {usb("public")};
        m.rescan(0, false, 1);
        auto& w = t.ports["public"]->writes;
        kui::active_manager = &m;
        kui::xinput_loaded = true;
        for (int c = 0; c < 4; ++c) kui::g_sent.forget(c), kui::g_trigger_sent.forget(c);
        KilnUiTrigger e{};
        e.size = sizeof e;
        e.trigger = KILN_UI_TRIGGER_R2;
        e.effect = KILN_UI_TRIGGER_WEAPON;
        e.start = 2, e.end = 5, e.strength = 4;
        KilnHandle a = 9, b = 0;
        kui::g_state = 0;
        CHECK(kui::trigger_play(31, &e, &a) == KILN_ERR_UNAVAILABLE && a == 0);
        kui::g_state = 1;
        CHECK(kui::trigger_play(31, &e, nullptr) == KILN_ERR_INVALID_ARGUMENT && kui::trigger_play(31, nullptr, &a) == KILN_ERR_INVALID_ARGUMENT);
        const auto refused = [&](auto change) {
            KilnUiTrigger bad = e;
            change(bad);
            return kui::trigger_play(31, &bad, &a) == KILN_ERR_INVALID_ARGUMENT && a == 0;
        };
        CHECK(refused([](auto& x) { --x.size; }) && refused([](auto& x) { x.controller = 4; }) && refused([](auto& x) { x.trigger = 2; }));
        CHECK(refused([](auto& x) { x.effect = 0; }) && refused([](auto& x) { x.effect = 4; }) && refused([](auto& x) { x.end = 10; }));
        CHECK(w.empty());
        const auto sets = kui::g_sets[0];
        CHECK(kui::trigger_play(31, &e, &a) == KILN_OK && a && w.size() == 1 && w[0][1] == 0x04 && r2_is(w[0], kClick));
        CHECK(kui::g_sets[0] == sets && kui::g_any_running.load());  // no motor write; a crash releases the trigger
        const auto before_crash = kui::xinput_writes;
        kui::crash_stop(nullptr);
        CHECK(kui::xinput_writes == before_crash && r2_is(w.back(), off()));
        KilnUiTriggerState s{};
        s.size = sizeof s;
        CHECK(kui::trigger_state(0, &s) == KILN_OK && s.effects == 1 && s.playing == 2 && s.backend == KILN_UI_PAD_BACKEND_DUALSENSE_USB);
        KilnUiRumble motor{};
        motor.size = sizeof motor;
        motor.high = 1;
        CHECK(kui::rumble_play(31, &motor, &b) == KILN_OK && w.back()[3] == 255 && r2_is(w.back(), kClick));
        // The scan sends the stop while the mute pass is queued. Focus returns before that pass runs.
        kui::hold_work = true;
        kui::rumble_focus(false);
        m.rescan(0, false, 50);
        CHECK(w.back()[1] == 0x04 && r2_is(w.back(), off()));
        kui::rumble_focus(true);
        kui::hold_work = false;
        kui::pass();
        CHECK(w.back()[3] == 255 && r2_is(w.back(), kClick));
        kui::rumble_focus(false);
        CHECK(w.back()[1] == 0x04 && r2_is(w.back(), off()) && !kui::g_any_running.load());  // the mute pass asked for the release
        kui::rumble_focus(true);
        CHECK(w.back()[3] == 255 && r2_is(w.back(), kClick));
        kui::rumble_owner_retired(31);  // both kinds of effect end with their owner
        CHECK(w[w.size() - 2][1] == 0x04 && r2_is(w[w.size() - 2], kClick) && w.back()[1] == 0x04 && r2_is(w.back(), off()));
        CHECK(kui::trigger_stop(a) == KILN_ERR_NOT_FOUND && !kui::g_any_running.load());
        // the timer: the nearest end of either kind
        CHECK(kui::next_change_locked(100) == 0);
        e.duration_ms = 300;
        CHECK(kui::trigger_play(32, &e, &a) == KILN_OK && kui::next_change_locked(100) == 400);
        motor.duration_ms = 200;
        CHECK(kui::rumble_play(32, &motor, &b) == KILN_OK && kui::next_change_locked(100) == 300);
        e.duration_ms = 50;
        CHECK(kui::trigger_play(32, &e, &a) == KILN_OK && kui::next_change_locked(100) == 150);
        // a failed write is not reported as playing
        t.ports["public"]->write_result = 31;
        e.trigger = KILN_UI_TRIGGER_L2;
        CHECK(kui::trigger_play(32, &e, &a) == KILN_OK && kui::trigger_state(0, &s) == KILN_OK && s.effects == 3 && s.playing == 0);
        t.ports["public"]->write_result = 0;
        e.trigger = KILN_UI_TRIGGER_R2;
        e.duration_ms = 0;
        kui::rumble_window_gone();  // at once, and both triggers
        CHECK(w.back()[1] == 0x0C && r2_is(w.back(), off()) && l2_is(w.back(), off()));
        kui::rumble_focus(true);
        kui::rumble_owner_retired(32);
        // A failed handoff from a newer effect to an older one needs a retry even without motors or another timer.
        CHECK(kui::trigger_play(33, &e, &a) == KILN_OK);
        e.effect = KILN_UI_TRIGGER_RESISTANCE;
        e.start = 0, e.strength = 8;
        CHECK(kui::trigger_play(34, &e, &b) == KILN_OK && r2_is(w.back(), kStiff));
        KilnUiTrigger read{};
        CHECK(kui::trigger_get(a, &read) == KILN_ERR_INVALID_ARGUMENT);
        read.size = sizeof read;
        CHECK(kui::trigger_get(a, &read) == KILN_OK && read.effect == KILN_UI_TRIGGER_WEAPON &&
              read.start == 2 && read.end == 5 && read.strength == 4 && read.trigger == KILN_UI_TRIGGER_R2 && !read.duration_ms);
        t.ports["public"]->write_result = 31;
        kui::rumble_owner_retired(34);
        CHECK(kui::trigger_get(b, &read) == KILN_ERR_NOT_FOUND);
        t.ports["public"]->write_result = 0;
        CHECK(kui::next_change_locked(100) > 100 && kui::next_change_locked(100) <= 1100);
        kui::pass();
        CHECK(r2_is(w.back(), kClick) && kui::trigger_state(0, &s) == KILN_OK && s.playing == 2 && s.effects == 1);
        // A first poll in the current world must keep its effects. Leaving ends even a held or waiting effect, never rumble.
        kui::g_mgr = &m;
        kui::dualsense_world_changed(kui::generation);
        CHECK(kui::trigger_state(0, &s) == KILN_OK && s.effects == 1);
        motor.duration_ms = 0;
        CHECK(kui::rumble_play(35, &motor, &b) == KILN_OK);
        e.controller = 1;
        CHECK(kui::trigger_play(33, &e, &b) == KILN_OK);
        CHECK(kui::trigger_get(b, &read) == KILN_OK && read.controller == 1 && read.strength == 8);
        ++kui::generation;
        kui::dualsense_world_changed(kui::generation);
        CHECK(kui::trigger_get(b, &read) == KILN_ERR_NOT_FOUND);
        CHECK(r2_is(w.back(), off()) && w.back()[3] == 255);
        CHECK(kui::trigger_state(0, &s) == KILN_OK && !s.effects && !s.playing && kui::trigger_stop(a) == KILN_ERR_NOT_FOUND);
        CHECK(kui::trigger_state(1, &s) == KILN_OK && !s.effects && kui::trigger_stop(b) == KILN_ERR_NOT_FOUND);
        kui::rumble_owner_retired(33);
        kui::rumble_owner_retired(35);
        kui::g_mgr = nullptr;
        e.effect = KILN_UI_TRIGGER_WEAPON;
        e.start = 2, e.strength = 4;
        // controller 1 has no DualSense: the effect waits, XInput is not called, nothing is tried again
        const auto calls = kui::xinput_writes;
        const size_t n = w.size();
        e.controller = 1;
        CHECK(kui::trigger_play(31, &e, &a) == KILN_OK && kui::xinput_writes == calls && w.size() == n);
        CHECK(!kui::g_any_running.load());  // no device plays it, so a crash has nothing to release
        CHECK(kui::trigger_state(1, &s) == KILN_OK && s.effects == 1 && s.playing == 0 && s.backend == KILN_UI_PAD_BACKEND_NONE);
        t.devices.push_back(usb("public2"));
        m.on_slot_changed = [](int c) { kui::rumble_pad_connected(static_cast<uint32_t>(c)); };
        m.rescan(0, false, 2);
        CHECK(t.ports["public2"]->writes.size() == 1 && r2_is(t.ports["public2"]->writes[0], kClick));  // a DualSense connected, and the waiting effect plays
        CHECK(kui::trigger_stop(a) == KILN_OK && r2_is(t.ports["public2"]->writes.back(), off()));
        CHECK(kui::trigger_stop_owner(31) == 0 && kui::trigger_stop_owner(0) == 0 && kui::xinput_writes == calls);
        m.on_slot_changed = {};
        m.shutdown();
        kui::active_manager = nullptr;
        kui::xinput_loaded = false;
        kui::g_state = 0;
    }
    std::printf("dualsense_test: %d checks, %d failed\n", g_checks, g_fails);
    return g_fails ? EXIT_FAILURE : EXIT_SUCCESS;
}
