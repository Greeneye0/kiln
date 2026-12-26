// SPDX-License-Identifier: MIT
// kiln.ui.input's wired DualSense backend (ui.pad_rumble.usb, ui.pad_touch; since 0.2.0-dev.33.3, kiln#271): plain logic,
// no Windows. dualsense.cpp is the HID transport (SetupAPI + hid.dll, loaded at run time); tests/dualsense_test.cpp runs
// this header on the host with a fake transport.
//
// What Kiln reads and writes, and why it is safe:
//  - Only a Sony (VID 054C) DualSense (PID 0CE6) or DualSense Edge (PID 0DF2) top-level collection with the gamepad usage
//    (page 1, usage 5) whose HID reports are the USB ones (input 64 bytes, output 48, report IDs included) is opened, and
//    only nonexclusively (it stays the game's DirectInput controller). A DualSense over Bluetooth (input 78, or a path on
//    the Bluetooth HID service) is never opened: writing its report 0x31 switches the controller to its extended mode and
//    DirectInput loses it. The device's USB parent is checked before a descriptor query, then the gamepad
//    usage, identity and report sizes are verified on the actual read/write handle before I/O.
//  - Output (rumble and triggers): report 0x02, 48 bytes, all zero but valid_flag0 = 0x03 (byte 1), the high-frequency
//    (right) motor at byte 3, the low-frequency (left) motor at byte 4 and valid_flag2 bit 0x04 (byte 39: the controller's
//    second compatible-vibration mode). That is the layout the issue (kiln#271) and Linux's hid-playstation driver use.
//    A report without the motor flags stops the motors (measured on a DualSense, firmware 0630). Kiln stops them that way,
//    because the controller ignores haptic audio after a report with the motor flags.
//    An adaptive trigger is 11 bytes: R2 at byte 11 with valid_flag0 bit 0x04, L2 at byte 22 with bit 0x08. A trigger
//    without its bit keeps its effect. But a report for the triggers alone would stop the motors, so each report sets the
//    motors and the triggers together (Manager::Output holds both).
//  - Input (touch): report 0x01, 64 bytes: the touchpad click is byte 10 bit 1; the first contact's byte 33 is its active
//    bit (bit 7, 0 = a finger is down) and number (bits 0-6); its X is 12 bits in byte 34 and the low nibble of byte 35
//    (0..1919). Those are the bytes the issue proves. Y (the high nibble of 35 and byte 36) and the second contact (37-40)
//    are not confirmed on a capture yet: Kiln reads neither, says so (contacts 1, no Y), and never makes them up.
//
// Controllers are four logical slots, XInput's user indexes. A slot a connected XInput controller has is XInput's (the
// game polls it there): a DualSense never takes it. Each DualSense takes the lowest free slot in the order of its device
// path (deterministic), and keeps it while it stays plugged in and no XInput controller arrives there (then it moves to
// the next free slot, or waits). Steam Input presents a controller it maps as an XInput controller; while Steam's overlay
// is in the game and an XInput controller is connected, a DualSense may be that controller, so Kiln leaves every DualSense
// to Steam (Occupied): one physical controller is never driven twice.
#pragma once
#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <deque>
#include <functional>
#include <optional>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "trigger_mix.h"

namespace kui::ds {

inline constexpr uint16_t kSony = 0x054C;  // kiln-game-value: not a game value: Sony's USB vendor id
inline constexpr uint16_t kDualSense = 0x0CE6, kDualSenseEdge = 0x0DF2;  // kiln-game-value: not a game value: the USB product ids of Sony's DualSense and DualSense Edge
inline constexpr uint16_t kPageDesktop = 0x01, kUsageGamepad = 0x05;  // kiln-game-value: not a game value: USB HID usage page and usage (Generic Desktop, Gamepad)
inline constexpr uint16_t kUsbInputLen = 64, kUsbOutputLen = 48, kBtInputLen = 78;
inline constexpr uint8_t kUsbInputId = 0x01, kUsbOutputId = 0x02;  // kiln-game-value: not a game value: the DualSense's own USB report ids
inline constexpr int kSlots = 4;
inline constexpr uint16_t kTouchMaxX = 1919;      // the touchpad's X runs 0..1919 (1920 wide)
inline constexpr uint64_t kRetryMs = 5000;        // a device whose I/O failed is not opened again before this
inline constexpr size_t kFeedCap = 256;           // touch samples kept for readers

// What a slot has (kiln_ui_input.h KILN_UI_PAD_SLOT_*).
enum class Slot : uint32_t { Absent = 0, Ready = 1, Occupied = 2, Unsupported = 3, Bluetooth = 4, Disconnected = 5 };

// One HID top-level collection as the transport read it (its attributes and capabilities; nothing else is asked of it).
struct Device {
    std::string path;            // the interface path, lower case (the slot order)
    uint16_t vid = 0, pid = 0;   // HidD_GetAttributes
    uint16_t page = 0, usage = 0;          // HidP_GetCaps: the top-level collection
    uint16_t in_len = 0, out_len = 0;      // HidP_GetCaps: report byte lengths, report ID included
    bool usb_parent = false;  // a matching USB parent device instance, not inferred from report sizes
    bool bluetooth = false;      // the path is on the Bluetooth HID service ({00001124-0000-1000-8000-00805f9b34fb})
};

enum class Kind : uint8_t { Ignore, Usb, Bluetooth, Unsupported };

// Ignore: not Sony's, or not its gamepad collection: Kiln never opens it. Usb: a DualSense or DualSense Edge with the USB
// reports: served. Bluetooth: a DualSense over Bluetooth: named, never opened. Unsupported: another Sony gamepad (a
// DualShock 4) or a DualSense whose report lengths are neither: named, never opened.
inline Kind classify(const Device& d) {
    if (d.vid != kSony || d.page != kPageDesktop || d.usage != kUsageGamepad) return Kind::Ignore;
    if (d.pid != kDualSense && d.pid != kDualSenseEdge) return Kind::Unsupported;
    if (d.bluetooth || d.in_len == kBtInputLen) return Kind::Bluetooth;
    if (d.usb_parent && d.in_len == kUsbInputLen && d.out_len == kUsbOutputLen) return Kind::Usb;
    return Kind::Unsupported;
}

// SetupAPI supplies lower-case instance IDs here. A HID interface alone does not prove its bus.
// Only a matching USB parent permits even the zero-access descriptor query.
inline uint16_t usb_product(std::string_view parent) {
    if (!parent.starts_with("usb\\vid_054c&pid_")) return 0;
    parent.remove_prefix(sizeof("usb\\vid_054c&pid_") - 1);
    if (parent.size() < 5 || (parent[4] != '&' && parent[4] != '\\')) return 0;
    return parent.starts_with("0ce6") ? kDualSense : parent.starts_with("0df2") ? kDualSenseEdge : 0;
}

using Report = std::array<uint8_t, kUsbOutputLen>;

// The output report that sets both motors and the given triggers. With 0 for both motors it stops them. A trigger without a
// value keeps its effect: pass trigger::off() to release it.
inline Report usb_output(uint8_t low, uint8_t high, const trigger::Triggers& triggers = {}) {
    Report r{};
    r[0] = kUsbOutputId;
    if (low || high) {
        r[1] = 0x03;  // valid_flag0: compatible vibration + haptics select
        r[3] = high;  // the right (high-frequency) motor
        r[4] = low;   // the left (low-frequency) motor
        r[39] = 0x04; // valid_flag2: compatible vibration 2
    }
    const auto put = [&](trigger::Side side, uint8_t flag, size_t at) {
        const auto& bytes = triggers[static_cast<size_t>(side)];
        if (!bytes) return;
        r[1] |= flag;
        std::copy(bytes->begin(), bytes->end(), r.begin() + static_cast<ptrdiff_t>(at));
    };
    put(trigger::Side::R2, 0x04, 11);
    put(trigger::Side::L2, 0x08, 22);
    return r;
}

// 0..1 (clamped; not a number: 0) to a motor byte.
inline uint8_t motor_byte(float v) {
    if (!(v > 0.f)) return 0;
    if (v >= 1.f) return 255;
    return static_cast<uint8_t>(v * 255.f + 0.5f);
}

// The parts of one USB input report Kiln reads.
struct Input {
    bool click = false;      // the touchpad pressed down (byte 10 bit 1)
    bool active = false;     // the first contact: a finger is down (byte 33 bit 7 clear)
    uint8_t id = 0;          // its number (byte 33 bits 0-6): kept, not published (what it tracks is not confirmed)
    uint16_t x = 0;          // its X, 0..4095 as packed (0..1919 on the pad)
    bool moved = false;      // a stick off centre, a trigger pulled or a button held, the touchpad click included (the
                             // controller is in use); a finger resting on the pad is not
};

inline bool parse_usb(const uint8_t* r, size_t n, Input* out) {
    if (!r || n != kUsbInputLen || r[0] != kUsbInputId) return false;
    Input in;
    in.click = (r[10] & 0x02) != 0;
    in.active = (r[33] & 0x80) == 0;
    in.id = static_cast<uint8_t>(r[33] & 0x7F);
    in.x = static_cast<uint16_t>(r[34] | ((r[35] & 0x0F) << 8));
    // in use: as pad_slots.h settles XInput (the sticks' dead zone ~ 7849/32767 of the range, the trigger threshold 30)
    const auto off = [](uint8_t v) { return v < 128 - 31 || v > 128 + 31; };
    const bool hat = (r[8] & 0x0F) != 0x08;  // 8: the d-pad centred
    in.moved = off(r[1]) || off(r[2]) || off(r[3]) || off(r[4]) || r[5] >= 30 || r[6] >= 30 || hat || (r[8] & 0xF0) != 0 ||
               r[9] != 0 || (r[10] & 0x07) != 0;
    *out = in;
    return true;
}

// X on the pad, 0 (left edge) .. 1 (right edge).
inline float touch_x(uint16_t x) { return x >= kTouchMaxX ? 1.f : static_cast<float>(x) / static_cast<float>(kTouchMaxX); }

// ---- slots -----------------------------------------------------------------------------------------------------------

struct Present {
    std::string path;
    Kind kind = Kind::Ignore;
};

// The four slots: which device has each, and what each is. Not thread-safe (Manager holds its lock).
class Slots {
public:
    // One look at the devices (`present`: the non-Ignore ones, any order), XInput's connected slots (bit c) and whether
    // Steam Input may present a DualSense as one of them.
    void update(std::vector<Present> present, uint32_t xinput, bool steam) {
        std::sort(present.begin(), present.end(), [](const Present& a, const Present& b) {
            if ((a.kind == Kind::Usb) != (b.kind == Kind::Usb)) return a.kind == Kind::Usb;
            return a.path < b.path;
        });
        const auto find = [&](const std::string& p) -> const Present* {
            for (const Present& d : present)
                if (d.path == p) return &d;
            return nullptr;
        };
        // what left, and what XInput took
        for (int c = 0; c < kSlots; ++c) {
            S& s = s_[c];
            if (s.path.empty()) continue;
            const Present* d = find(s.path);
            if (!d) {
                s = S{};
                s.st = Slot::Disconnected;  // until another controller takes this slot
            } else if ((xinput & (1u << c)) || d->kind != Kind::Usb || s.kind != Kind::Usb) {
                s = S{};  // diagnostics take only the slots that remain after every usable device
            } else {
                s.kind = d->kind;
            }
        }
        // the ones without a slot, in path order: the lowest free slot
        unplaced_ = 0;
        for (const Present& d : present) {
            if (slot_of(d.path) >= 0) continue;
            int free = -1;
            for (int c = 0; c < kSlots && free < 0; ++c)
                if (!(xinput & (1u << c)) && s_[c].path.empty()) free = c;
            if (free < 0) {
                ++unplaced_;
                continue;
            }
            s_[free].path = d.path;
            s_[free].kind = d.kind;
        }
        for (int c = 0; c < kSlots; ++c) {
            S& s = s_[c];
            if (xinput & (1u << c)) s.st = Slot::Occupied;
            else if (s.path.empty()) s.st = s.st == Slot::Disconnected ? Slot::Disconnected : Slot::Absent;
            else if (s.kind == Kind::Usb) s.st = steam && xinput ? Slot::Occupied : Slot::Ready;
            else if (s.kind == Kind::Bluetooth) s.st = Slot::Bluetooth;
            else s.st = Slot::Unsupported;
            s.steam = !s.path.empty() && s.kind == Kind::Usb && steam && xinput;
        }
    }
    // The device here failed (its read ended with an error): the slot is Disconnected until the device is seen again.
    void failed(const std::string& path) {
        const int c = slot_of(path);
        if (c < 0) return;
        s_[c] = S{};
        s_[c].st = Slot::Disconnected;
    }
    int slot_of(const std::string& path) const {
        for (int c = 0; c < kSlots; ++c)
            if (!s_[c].path.empty() && s_[c].path == path) return c;
        return -1;
    }
    Slot status(int c) const { return c >= 0 && c < kSlots ? s_[c].st : Slot::Absent; }
    const std::string& path(int c) const {
        static const std::string none;
        return c >= 0 && c < kSlots ? s_[c].path : none;
    }
    bool steam(int c) const { return c >= 0 && c < kSlots && s_[c].steam; }
    Kind kind(int c) const { return c >= 0 && c < kSlots ? s_[c].kind : Kind::Ignore; }
    int unplaced() const { return unplaced_; }

private:
    struct S {
        std::string path;
        Kind kind = Kind::Ignore;
        Slot st = Slot::Absent;
        bool steam = false;
    };
    S s_[kSlots];
    int unplaced_ = 0;
};

// ---- the touch feed --------------------------------------------------------------------------------------------------

// kiln_ui_input.h KILN_UI_TOUCH_*
inline constexpr uint32_t kTouchReset = 1u;  // a release Kiln made (focus lost, a world change, unplugged, failed)
inline constexpr uint32_t kTouchGap = 2u;    // samples before this one were dropped (nobody read them in time)

struct Sample {
    uint32_t controller = 0;
    uint64_t seq = 0;
    uint64_t time_ms = 0;
    bool clicked = false, click_down = false, click_up = false;
    uint8_t contacts = 0;  // 1: contact 0 is filled
    bool active = false;
    uint8_t id = 0;
    float x = 0.f;
    uint32_t flags = 0;
    uint64_t released_at = 0;  // original click-up sequence if a world or focus reset folded it into a later lift
    bool motion = false;  // only the contact's X changed (a later move not read yet may merge into it)
};

// Samples for readers, oldest first: one per change of a controller's click, its contact or the contact's X. Edges are
// never merged; a move not read yet is merged into the move before it. Not thread-safe (Manager holds its lock).
class Feed {
public:
    // One report of the DualSense at slot c. Nothing is published while `quiet` (the game window is not in front).
    void report(int c, const Input& in, uint64_t now, bool quiet) {
        if (c < 0 || c >= kSlots) return;
        P& p = p_[c];
        p.phys_click = in.click;
        if (p.hold && !in.click) p.hold = false;  // the press held across a reset came up: the next one counts
        if (quiet) {
            if (in.click) p.hold = true;  // a press made while the game window is not in front is not the game's
            return;
        }
        const bool click = in.click && !p.hold;
        const bool active = in.active;
        const uint16_t x = active ? in.x : p.x;
        if (p.seen && click == p.click && active == p.active && x == p.x) return;
        const bool edge = !p.seen || click != p.click || active != p.active;
        Sample s;
        s.controller = static_cast<uint32_t>(c);
        s.time_ms = now;
        s.clicked = click;
        s.click_down = click && !p.click;
        s.click_up = !click && p.click;
        s.contacts = 1;
        s.active = active;
        s.id = in.id;
        s.x = touch_x(x);
        p.seen = true;
        p.click = click;
        p.active = active;
        p.x = x;
        ++published_[c];
        s.motion = !edge;
        if (!edge && !q_.empty()) {
            Sample& last = q_.back();
            if (last.controller == s.controller && last.motion && last.active == s.active && last.clicked == s.clicked &&
                last.seq > read_upto_) {
                last.x = s.x;
                last.id = s.id;
                last.time_ms = s.time_ms;
                return;
            }
        }
        push(s);
    }
    // Kiln lets go of what controller c holds (focus lost, a world change, unplugged, failed): a sample that releases a
    // held click and a finger, flagged RESET; a click still held stays up until it is released and pressed again.
    void reset(int c, uint64_t now) {
        if (c < 0 || c >= kSlots) return;
        P& p = p_[c];
        if (p.phys_click) p.hold = true;
        if (p.seen && (p.click || p.active)) {
            Sample s;
            s.controller = static_cast<uint32_t>(c);
            s.time_ms = now;
            s.click_up = p.click;
            s.contacts = 1;
            s.id = 0;
            s.x = touch_x(p.x);
            s.flags = kTouchReset;
            push(s);
            ++published_[c];
        }
        p.click = p.active = false;
    }
    void reset_all(uint64_t now) {
        // A UI frame may have been skipped. Do not replay a previous world's press, but keep the last
        // release per controller with its sequence so a reader that saw the press still gets the release.
        for (int c = 0; c < kSlots; ++c) reset(c, now);
        uint64_t release[kSlots]{}, up[kSlots]{};
        for (auto& s : q_) {
            if (s.click_up) up[s.controller] = s.seq;
            if (s.released_at) up[s.controller] = s.released_at;
            if (!s.clicked && !s.active) {
                s.flags |= kTouchReset;
                s.released_at = up[s.controller];
                release[s.controller] = s.seq;
            }
        }
        std::erase_if(q_, [&](const Sample& s) { return s.seq != release[s.controller]; });
    }
    // An open device moved slots. Its held click is still the same physical press.
    void hold_click(int c) { p_[c].phys_click = p_[c].hold = true; }
    // The device left slot c: its next sample is a first one again.
    void forget(int c, uint64_t now) {
        if (c < 0 || c >= kSlots) return;
        reset(c, now);
        const uint64_t n = published_[c];
        p_[c] = P{};
        published_[c] = n;
    }
    // Copies the samples after `after` (oldest first, at most `cap`); returns how many. GAP on the first when some after
    // `after` were dropped.
    size_t read(uint64_t after, Sample* out, size_t cap) {
        if (after > read_upto_) read_upto_ = after;
        size_t n = 0;
        for (const Sample& s : q_) {
            if (n >= cap) break;
            if (s.seq <= after) continue;
            out[n] = s;
            if (s.released_at > after) out[n].click_up = true;
            if (n == 0 && after < dropped_upto_) out[n].flags |= kTouchGap;
            ++n;
        }
        if (n && out[n - 1].seq > read_upto_) read_upto_ = out[n - 1].seq;
        return n;
    }
    uint64_t published(int c) const { return c >= 0 && c < kSlots ? published_[c] : 0; }
    uint64_t last_seq() const { return seq_; }
    size_t queued() const { return q_.size(); }

private:
    struct P {
        bool seen = false, click = false, active = false;
        uint16_t x = 0;
        bool phys_click = false;  // the last report's click
        bool hold = false;        // a click held across a reset: up until released
    };
    void push(Sample s) {
        s.seq = ++seq_;
        if (q_.size() >= kFeedCap) {
            dropped_upto_ = q_.front().seq;
            q_.pop_front();
        }
        q_.push_back(s);
    }
    P p_[kSlots];
    std::deque<Sample> q_;
    uint64_t seq_ = 0, read_upto_ = 0, dropped_upto_ = 0;
    uint64_t published_[kSlots] = {};
};

// ---- the manager: slots, open devices, rumble routing, the feed, over a transport ------------------------------------

// One open device (the transport's): it reads on a thread of its own and hands each report to Manager::on_report.
struct Port {
    virtual ~Port() = default;
    // Manager installs the token first. Starting a reader can immediately produce a report or a failure.
    virtual uint32_t start() { return 0; }
    // Writes one output report; 0 or the system's error. Never with the manager's lock held.
    virtual uint32_t write(const uint8_t* p, size_t n) = 0;
    // Cancels the pending read and waits for the reader: no on_report or on_failed of it after this returns. Never from
    // its own reader, never with the manager's lock held.
    virtual void stop() = 0;
};

struct Transport {
    virtual ~Transport() = default;
    // The HID collections that may be Sony's (the transport skips the others before opening anything); nullopt when
    // the listing itself failed, which says nothing about which devices are present.
    virtual std::optional<std::vector<Device>> enumerate() = 0;
    // Opens a Usb device nonexclusively for reading and writing; nullptr and *err when it cannot.
    virtual std::shared_ptr<Port> open(const Device& d, uint64_t token, uint32_t* err) = 0;
};

struct Precedence {
    uint32_t xinput = 0;
    bool overlay = false;
    bool steam() const { return overlay && xinput; }
    bool occupied(int c) const { return steam() || (xinput & (1u << c)); }
};

class Manager {
public:
    explicit Manager(Transport* t) : t_(t) {}

    // Called for a slot whose DualSense came, went or moved (rumble.cpp sends its motors again), and for a slot whose
    // DualSense is in use (input.cpp's active controller). Set before the first rescan; called without the lock.
    std::function<void(int)> on_slot_changed;
    std::function<void(int)> on_moved;
    // Recheck XInput after slow enumeration, opening or a queued write. Never called under mu_.
    std::function<Precedence()> precedence;
    // Asks XInput which slots are taken (input.cpp's capabilities probe) only while a wired DualSense is listed or open
    // (`wired`); without one it forgets earlier probes, so the game's own polls alone decide routing. Returns slots no
    // poll has announced and refreshes *xinput. Called by rescan after each listing, never under mu_ or output_.
    std::function<uint32_t(bool wired, uint32_t* xinput)> probe;

    // One look at the devices: XInput's connected slots (bit c), Steam Input's presence, now.
    void rescan(uint32_t xinput, bool steam, uint64_t now, uint32_t unannounced = 0) {
        {
            std::lock_guard lk(mu_);
            if (stopped_) return;
        }
        // A failed listing is not an unplug: keep the last good one (rescan runs on one thread).
        if (auto listed = t_->enumerate()) listed_ = std::move(*listed);
        const std::vector<Device>& devs = listed_;
        if (probe) {
            const auto usb = [](const Device& d) { return classify(d) == Kind::Usb; };
            bool wired = std::any_of(devs.begin(), devs.end(), usb);
            if (!wired) {
                std::lock_guard lk(mu_);
                wired = !ports_.empty();  // still retiring the port of a pad that left
            }
            unannounced |= probe(wired, &xinput);
        }
        std::unique_lock output(output_);  // finish a previously routed write before retiring its slot
        // A poll or Steam takeover can race the scan while it waits for an earlier write. Retire that route
        // before repeating its combined motor and trigger report. Only this scan and shutdown change the port list.
        if (precedence && !ports_.empty()) {
            const auto current = precedence();
            xinput |= current.xinput;
            steam = steam || current.overlay;
        }
        std::vector<std::shared_ptr<Port>> close;
        std::vector<std::pair<Device, uint64_t>> open;
        std::vector<int> changed;
        {
            std::lock_guard lk(mu_);
            if (stopped_) return;  // enumeration can outlive the scan thread's exit wait
            std::vector<Present> present;
            enumerated_usb_.clear();
            for (const Device& d : devs) {
                const Kind k = classify(d);
                if (k == Kind::Ignore) continue;
                present.push_back({d.path, k});
                if (k == Kind::Usb) enumerated_usb_.insert(d.path);
            }
            std::string before[kSlots];
            Slot before_st[kSlots];
            for (int c = 0; c < kSlots; ++c) before[c] = slots_.path(c), before_st[c] = slots_.status(c);
            slots_.update(present, xinput, steam);
            // The poll hook normally announces XInput connections. A probe can be the only evidence of a new
            // controller. Notify the mixer once, after any displaced USB output has been stopped.
            // Steam may map a running USB controller to a different XInput slot. Reapply
            // that slot only after the direct USB route has sent its last zero.
            if (steam && !ports_.empty()) unannounced |= xinput;
            for (int c = 0; c < kSlots; ++c)
                if ((xinput & unannounced & (1u << c)) || before[c] != slots_.path(c) ||
                    (before_st[c] != slots_.status(c) && (!before[c].empty() || !slots_.path(c).empty()))) {
                    changed.push_back(c);
                    if (!before[c].empty()) feed_.forget(c, now);
                }
            // ports of devices that are not Ready any more (gone, left to Steam, failed) close; a device that moved to
            // another slot stops what the old slot's effects asked (the new slot's are sent again: on_slot_changed)
            for (auto it = ports_.begin(); it != ports_.end();) {
                const int c = slots_.slot_of(it->path);
                if (c < 0 || slots_.status(c) != Slot::Ready || it->failed) {
                    release(*it);  // before it closes
                    close.push_back(it->port);
                    it = ports_.erase(it);
                } else {
                    if (c != it->slot && (it->controls[8] & 0x02)) feed_.hold_click(c);
                    const Output& o = outputs_[it->path];
                    if (c != it->slot) {
                        release(*it);
                    } else if (o.stop_pending() || o.low || o.high) {
                        // A DualSense stops its motors about 4.9 s after a report (measured with firmware 0630), so a
                        // running motor needs the report again in each scan.
                        resend(*it);
                    }
                    it->slot = c;
                    ++it;
                }
            }
            // devices that are Ready without a port
            for (const Device& d : devs) {
                const int c = slots_.slot_of(d.path);
                if (c < 0 || slots_.status(c) != Slot::Ready || port_of(d.path) || classify(d) != Kind::Usb) continue;
                if (std::any_of(open.begin(), open.end(), [&](const auto& item) { return item.first.path == d.path; })) continue;
                const auto f = failed_at_.find(d.path);
                if (f != failed_at_.end() && (now < f->second || now - f->second < kRetryMs)) continue;
                open.emplace_back(d, ++token_);
            }
        }
        flush();
        output.unlock();  // never join a reader that could be waiting to report failure under output_
        for (auto& p : close) p->stop();
        for (auto& [d, token] : open) {
            int c;
            {
                // Joining a previous reader or opening another port can outlive shutdown.
                std::lock_guard lk(mu_);
                if (stopped_) return;
                c = slots_.slot_of(d.path);
            }
            if (c < 0 || (precedence && precedence().occupied(c))) continue;
            uint32_t err = 0;
            std::shared_ptr<Port> p = t_->open(d, token, &err);
            if (p && precedence && precedence().occupied(c)) continue;
            std::lock_guard lk(mu_);
            if (stopped_) return;  // an open in flight must not start a reader after shutdown
            if (p) {
                ports_.push_back({d.path, token, p, false, c});
                // The reader starts under mu_ and cannot deliver into an unregistered or partially started port.
                err = p->start();
                if (!err) {
                    // A reader start never proves a new press, whatever the scans saw before (Steam, all slots taken,
                    // a failed read, a missed or failed listing, a replug): a click already down comes up first.
                    feed_.hold_click(c);
                    ports_.back().controls[8] = 0x02;  // held until a report says otherwise, also across a slot move
                    failed_at_.erase(d.path);
                    if (std::find(changed.begin(), changed.end(), c) == changed.end()) changed.push_back(c);
                    continue;
                }
                ports_.pop_back();
            }
            failed_at_[d.path] = now;
            last_error_ = err;
        }
        resend_opened(open);
        for (int c : changed)
            if (on_slot_changed) on_slot_changed(c);
    }

    // A report of the device opened with `token` (its reader's thread).
    void on_report(uint64_t token, const uint8_t* r, size_t n, uint64_t now) {
        Input in;
        if (!parse_usb(r, n, &in)) return;
        int c = -1;
        {
            std::lock_guard lk(mu_);
            PortRec* p = port_by_token(token);
            if (!p || p->failed) return;
            c = slots_.slot_of(p->path);
            if (c < 0) return;
            ++reports_[c];
            feed_.report(c, in, now, quiet_);
            // Compare controls only. The USB report counter, a finger and idle stick noise are not new input.
            std::array<uint8_t, 9> controls{r[1], r[2], r[3], r[4], r[5], r[6], r[8], r[9], uint8_t(r[10] & 7)};
            for (size_t i = 0; i < 4; ++i)
                if (controls[i] >= 97 && controls[i] <= 159) controls[i] = 128;
            for (size_t i = 4; i < 6; ++i)
                if (controls[i] < 30) controls[i] = 0;
            if (std::exchange(p->controls, controls) == controls || quiet_) return;
            if (in.moved) moved_token_ = token;
        }
        if (in.moved && on_moved) on_moved(c);
    }

    // The reader of `token` ended with an error (unplugged, a failed read): the slot is Disconnected, what it held is let
    // go, and the device is not opened again before kRetryMs. Its port is stopped at the next rescan.
    void on_failed(uint64_t token, uint32_t err, uint64_t now) {
        std::unique_lock output(output_);
        int c = -1;
        {
            std::lock_guard lk(mu_);
            PortRec* p = port_by_token(token);
            if (!p || p->failed) return;
            release(*p);  // a failed read need not mean the motors are gone
            p->failed = true;
            last_error_ = err;
            failed_at_[p->path] = now;
            c = slots_.slot_of(p->path);
            if (c >= 0) feed_.forget(c, now);
            slots_.failed(p->path);
        }
        flush();
        output.unlock();
        if (c >= 0 && on_slot_changed) on_slot_changed(c);
    }

    // Sets both motors and both triggers. True: a DualSense has this slot, or the send must wait during a takeover by Steam;
    // *result is 0 or the system's error. False: use XInput.
    bool output(int c, float low, float high, const trigger::Triggers& triggers, uint32_t* result) {
        std::lock_guard output(output_);
        const uint8_t l = motor_byte(low), h = motor_byte(high);
        const bool motors = l || h, effects = trigger::any(triggers);
        const bool rumble = low > 0 || high > 0;  // true also for a strength that rounds to motor byte 0
        const auto priority = precedence && (rumble || effects) ? precedence() : Precedence{};
        std::shared_ptr<Port> port;
        std::string path;
        uint32_t refused = 0;
        {
            std::lock_guard lk(mu_);
            if (slots_.status(c) != Slot::Ready) {
                if (!rumble || !priority.overlay || ports_.empty()) return false;
                // Steam can present a running USB pad at a slot no poll or probe has reported yet. While its overlay is
                // loaded, hold every XInput start until a scan has retired direct output (a stop always passes).
                *result = 1167;
                return true;
            }
            PortRec* p = port_of(slots_.path(c));
            if (!p || p->failed) {
                *result = 1167;  // ERROR_DEVICE_NOT_CONNECTED
                return true;
            }
            if (motors || effects) {
                if (priority.occupied(c)) refused = 1167;
                else if (quiet_) refused = 995;  // ERROR_OPERATION_ABORTED: the window lost focus after this pass was queued
            }
            Output& o = outputs_[p->path];
            if (!motors && !effects && !o.used) {
                // The mixer may owe the previous occupant of this slot a stop. This pad has never played anything.
                *result = 0;
                return true;
            }
            if (refused) {
                // Nothing may start now. If the caller wants no motor, send the pending stops at once. If it does, write
                // nothing, because every report also sets the motors: they keep their last values, and the next scan releases
                // the triggers. The caller sends its effects again after this error.
                o.set(motors ? o.low : 0, motors ? o.high : 0, {});
                if (motors || !o.stop_pending()) {
                    *result = refused;
                    return true;
                }
            } else {
                o.set(l, h, triggers);
            }
            port = p->port;
            path = p->path;
        }
        *result = send(path, *port);
        if (refused) *result = refused;
        return true;
    }

    void focus(bool foreground, uint64_t now) {
        std::lock_guard lk(mu_);
        if (quiet_ == !foreground) return;
        quiet_ = !foreground;
        if (quiet_) feed_.reset_all(now);
    }
    void world(uint64_t now) {
        std::lock_guard lk(mu_);
        feed_.reset_all(now);
    }

    size_t read(uint64_t after, Sample* out, size_t cap) {
        std::lock_guard lk(mu_);
        return feed_.read(after, out, cap);
    }

    Slot status(int c) const {
        std::lock_guard lk(mu_);
        const Slot s = slots_.status(c);
        if (s != Slot::Ready) return s;
        for (const auto& p : ports_)
            if (p.slot == c && !p.failed) return Slot::Ready;
        return Slot::Disconnected;  // enumerated, but still opening or in retry backoff
    }
    // The slot whose controller the device at `path` is, for its input (dinput_pad.cpp): kNoPlace while no scan has placed
    // it or while it is left to Steam, kNotServed when it is not a wired DualSense. Its motors need not be open yet.
    static constexpr int kNoPlace = -1, kNotServed = -2;
    int place(const std::string& path) const {
        std::lock_guard lk(mu_);
        const int c = slots_.slot_of(path);
        if (c < 0) return kNoPlace;
        if (slots_.kind(c) != Kind::Usb) return kNotServed;
        return slots_.steam(c) ? kNoPlace : c;
    }
    // A slot may have changed occupants since the last report. Follow the open device,
    // never a new controller which happened to be assigned its old number.
    int active_slot() const {
        std::lock_guard lk(mu_);
        for (const auto& p : ports_)
            if (p.token == moved_token_ && !p.failed) return p.slot;
        return -1;
    }
    bool steam(int c) const {
        std::lock_guard lk(mu_);
        return slots_.steam(c);
    }
    uint64_t published(int c) const {
        std::lock_guard lk(mu_);
        return feed_.published(c);
    }
    uint64_t reports(int c) const {
        std::lock_guard lk(mu_);
        return c >= 0 && c < kSlots ? reports_[c] : 0;
    }
    bool wired_present() const {
        std::lock_guard lk(mu_);
        return !enumerated_usb_.empty();
    }
    size_t open_ports() const {
        std::lock_guard lk(mu_);
        return ports_.size();
    }
    uint32_t last_error() const {
        std::lock_guard lk(mu_);
        return last_error_;
    }

    // For Kiln's exit: stops the motors and releases the triggers on every open device where Kiln used them, then stops every
    // port. A DualSense that Kiln only read gets no report.
    void shutdown() {
        std::unique_lock output(output_);
        std::vector<std::shared_ptr<Port>> close;
        {
            std::lock_guard lk(mu_);
            stopped_ = true;
            for (auto& p : ports_) {
                outputs_[p.path].clear();
                if (needs_final_stop(p)) writes_.push_back({p.path, p.port});
                close.push_back(p.port);
            }
            ports_.clear();
        }
        flush();
        output.unlock();
        for (auto& p : close) p->stop();
    }

    // The game crashed while a motor ran or a trigger had an effect (rumble.cpp's filter, on a thread of its own): stops both
    // on every open device where Kiln used them. If another thread holds a lock, this does nothing, because that thread may
    // be the one that crashed.
    void crash_zero() {
        // The faulting thread may own the port's write mutex. Every normal write holds output_ first.
        std::unique_lock output(output_, std::try_to_lock);
        if (!output.owns_lock()) return;
        std::vector<std::pair<std::shared_ptr<Port>, Report>> ports;
        {
            std::unique_lock lk(mu_, std::try_to_lock);
            if (!lk.owns_lock()) return;
            for (auto& p : ports_) {
                if (!needs_final_stop(p)) continue;
                Output o = outputs_.find(p.path)->second;
                o.clear();
                ports.emplace_back(p.port, o.report());
            }
        }
        for (auto& [port, r] : ports) port->write(r.data(), r.size());
    }

private:
    struct PortRec {
        std::string path;
        uint64_t token = 0;
        std::shared_ptr<Port> port;
        bool failed = false;
        int slot = -1;  // the slot it had at the last rescan
        std::array<uint8_t, 9> controls{};
    };
    // The output that one device must have now, and what may still run on it from earlier reports. Kept by device path, so
    // that a stop that failed is sent when the device is opened again.
    struct Output {
        uint8_t low = 0, high = 0;
        trigger::Triggers triggers{};
        bool used = false;           // Kiln ran a motor or set a trigger effect on this device before
        bool running = false;        // a motor may run: no stop was delivered since it started
        std::array<bool, 2> held{};  // by trigger::Side: it may have an effect, because no release was delivered since

        void set(uint8_t l, uint8_t h, const trigger::Triggers& t) {
            low = l, high = h, triggers = t;
            if (l || h) used = running = true;
            for (size_t i = 0; i < held.size(); ++i)
                if (t[i]) used = held[i] = true;
        }
        void clear() { set(0, 0, {}); }
        // True: a motor must stop or a trigger must be released, and the device has not received that yet.
        bool stop_pending() const {
            return (running && !low && !high) || (held[0] && !triggers[0]) || (held[1] && !triggers[1]);
        }
        Report report() const {
            trigger::Triggers t = triggers;
            for (size_t i = 0; i < held.size(); ++i)
                if (held[i] && !t[i]) t[i] = trigger::off();
            return usb_output(low, high, t);
        }
        // Call this after the device received report().
        void delivered() {
            running = low || high;
            for (size_t i = 0; i < held.size(); ++i) held[i] = triggers[i].has_value();
        }
    };
    struct Write {
        std::string path;
        std::shared_ptr<Port> port;
    };
    PortRec* port_of(const std::string& path) {
        for (auto& p : ports_)
            if (p.path == path) return &p;
        return nullptr;
    }
    PortRec* port_by_token(uint64_t token) {
        for (auto& p : ports_)
            if (p.token == token) return &p;
        return nullptr;
    }
    // True: send a last stop to this device at exit or after a crash. A failed port already got a stop when it failed, so it
    // needs one only if that was not delivered. Under mu_. Must not add to outputs_, because crash_zero calls it.
    bool needs_final_stop(const PortRec& p) const {
        const auto o = outputs_.find(p.path);
        return o != outputs_.end() && o->second.used && (!p.failed || o->second.stop_pending());
    }
    // Stops the motors and releases the triggers of this device at the next flush(). Under output_ and mu_.
    void release(const PortRec& p) {
        Output& o = outputs_[p.path];
        o.clear();
        if (o.stop_pending()) writes_.push_back({p.path, p.port});
    }
    // Sends the current output of this device again at the next flush(). While the game window is not in front nothing may
    // play, so the output is stopped instead. Under output_ and mu_.
    void resend(const PortRec& p) {
        if (quiet_) release(p);
        else writes_.push_back({p.path, p.port});
    }
    // Sends the stops that were pending when these devices were closed. Call this before on_slot_changed, which makes the
    // mixer send the effects of the slot again.
    void resend_opened(const std::vector<std::pair<Device, uint64_t>>& opened) {
        if (opened.empty()) return;  // the lock below can wait for a device write, and most scans open nothing
        std::lock_guard output(output_);
        {
            std::lock_guard lk(mu_);
            for (const auto& [d, token] : opened) {
                const PortRec* p = port_by_token(token);
                if (p && !p->failed && outputs_[p->path].stop_pending()) resend(*p);
            }
        }
        flush();
    }
    // Writes the current output of a device. Returns 0 or the system's error. A failed stop is tried once more at once, and
    // then by each scan, because the mixer sends nothing until its effects change. Under output_, so that the output can't
    // change during the write.
    uint32_t send(const std::string& path, Port& port) {
        Report r;
        bool stopping;
        {
            std::lock_guard lk(mu_);
            const Output& o = outputs_[path];
            r = o.report();
            stopping = o.stop_pending();
        }
        uint32_t err = port.write(r.data(), r.size());
        if (err && stopping) err = port.write(r.data(), r.size());
        if (!err) {
            std::lock_guard lk(mu_);
            outputs_[path].delivered();
        }
        return err;
    }
    // Sends the writes that were queued under mu_. Under output_, without mu_.
    void flush() {
        std::vector<Write> writes;
        {
            std::lock_guard lk(mu_);
            writes.swap(writes_);
        }
        for (auto& w : writes) send(w.path, *w.port);
    }

    Transport* t_;
    std::mutex output_;  // device writes and routing changes only, before mu_. No UI poll or mixer lock waits on it.
    mutable std::mutex mu_;
    Slots slots_;
    Feed feed_;
    std::vector<PortRec> ports_;
    std::vector<Write> writes_;  // queued for flush()
    uint64_t token_ = 0, moved_token_ = 0;
    bool stopped_ = false;  // final, including an in-flight scan
    bool quiet_ = false;  // the game window is not in front: no touch samples
    uint64_t reports_[kSlots] = {};
    uint32_t last_error_ = 0;
    std::map<std::string, Output> outputs_;  // by device path, also after the device left or was opened again
    std::set<std::string> enumerated_usb_;  // device presence outlives a reader or slot
    std::vector<Device> listed_;            // the last listing that succeeded (rescan's thread only)
    std::map<std::string, uint64_t> failed_at_;  // when a device's I/O last failed: not opened again before kRetryMs
};

}  // namespace kui::ds
