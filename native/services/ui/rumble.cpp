// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (XInputSetState of the XInput library the game loaded and a chained unhandled-exception filter that stops the motors: OS controller calls, no game memory or game function)
// kiln.ui.input's controller rumble (kiln_ui_input.h rumble_play .. game_rumble; since 0.2.0-dev.32.37, mod API 0.2.56;
// kiln#251). Enshrouded on PC never sets the controllers' motors (its vibration is sound-driven and its PC build has
// that output off, docs/re/pad-rumble.md), so Kiln does: rumble_mix.h keeps the effects and what each controller's
// motors run at; this file calls XInputSetState when that changes (a play, a stop, an end, a fade's step, the game
// window losing or getting back the foreground, a controller plugged in again).
//
// Which XInputSetState: the export of the XInput library the game's polls go through (input.cpp xinput_poll; before the
// first poll, or with the overlay's drawing off and so no XInput hook, the first of xinput1_4, xinput1_3 and xinput9_1_0
// loaded, the game's own order), looked up at each pass and called at its entry. A hook there (Steam Input's, which maps
// its virtual pads, or another loader's) gets Kiln's call as it gets the game's polls. Kiln never hooks XInputSetState.
//
// Threads: a call (rumble_play, rumble_stop, ...) changes the effects under g_mu and hands the device writes to a
// thread-pool work item. If allocation fails, kick() tries a one-shot callback. No frame caller waits for a
// device write (including a call into Steam). A pass (pass()) holds g_io for
// the whole of it, so passes run one at a time and every pass sends what the effects ask for at its start: two changes
// never reach a pad out of order. g_mu is never held across XInputSetState. A thread-pool timer wakes a pass at the next
// change by itself (rumble_mix.h next_change: an end, or every kFadeStepMs while a fade runs).
//
// Motors stop: when every effect on a controller ended; while the game window is not the foreground application
// (WM_ACTIVATEAPP 0, input.cpp; they come back with it); when the game window is destroyed and at Kiln's exit
// (rumble_exit: both wait for the writes); and when the game crashes while a motor runs or a trigger has an effect (a chained
// unhandled-exception filter, made with the first of either, stops affected controllers from a thread of its own, waiting at
// most kCrashStopWaitMs, then hands the crash on). A process ended from outside (TerminateProcess, a kill, __fastfail) leaves
// the motors as they were: what the controller's driver or Steam does then is theirs (docs/re/pad-rumble.md).
//
// A wired DualSense (since 0.2.0-dev.33.3, ui.pad_rumble.usb; kiln#271): a slot dualsense.cpp serves gets its motors as a HID
// output report there (dualsense_output) instead of XInputSetState; every other slot is XInput's as before. The same
// effects, mixing, focus mute, window and exit stops and the crash stop (dualsense_crash_zero) apply to it.
//
// Its adaptive triggers (trigger_play .. trigger_state, kiln#401; trigger_mix.h) are sent in the same pass, because one
// report sets both the motors and the triggers. The rules for focus, window and exit are those of the motors. An XInput
// controller has no adaptive triggers, so on its slot the effects have no result.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <mutex>
#include <optional>

#include "rumble_mix.h"
#include "ui.h"

namespace kui {
namespace {

constexpr uint32_t kFadeStepMs = 25;  // a fade's motors step 40 times a second
constexpr uint32_t kNeverCalled = 0xFFFFFFFFu;
constexpr DWORD kCrashStopWaitMs = 250;

const wchar_t* const kDlls[3] = {L"xinput1_4.dll", L"xinput1_3.dll", L"xinput9_1_0.dll"};

struct Vibration {  // XINPUT_VIBRATION
    WORD left, right;
};
using SetStateFn = DWORD(WINAPI*)(DWORD, Vibration*);

std::mutex g_io;  // one pass at a time (held across XInputSetState); taken before g_mu, never inside it
std::mutex g_mu;  // the effects and what was sent; never held across XInputSetState
rumble::Mix g_mix;    // under g_mu
rumble::Sent g_sent;  // under g_mu
trigger::Mix g_trigger_mix;    // under g_mu
trigger::Sent g_trigger_sent;  // under g_mu
uint32_t g_last_result[rumble::kControllers] = {kNeverCalled, kNeverCalled, kNeverCalled, kNeverCalled};  // under g_mu
uint64_t g_sets[rumble::kControllers] = {};  // under g_mu
PTP_TIMER g_timer = nullptr;                 // under g_mu
PTP_WORK g_work = nullptr;                   // under g_mu; made once, never closed (the process is ending at exit)
bool g_exited = false;                       // under g_mu: rumble_exit ran; nothing starts again
bool g_muted = false;                        // under g_mu: the game window is not the foreground application
bool g_failed_said = false;                  // under g_mu
std::atomic<bool> g_queued{false};           // a pass is submitted and has not started yet

std::atomic<uint32_t> g_game_on{0};
std::atomic<float> g_game_strength{1.f};

// the crash stop (crash_filter): set once, read in the filter without a lock
std::atomic<SetStateFn> g_last_fn{nullptr};  // the XInputSetState the last pass called (no loader lock in a crash)
std::atomic<uint32_t> g_xinput_running{0};   // slots on which Kiln may have left XInput motors running
std::atomic<bool> g_any_running{false};      // a motor was last set above 0, or a trigger may play an effect
std::atomic<bool> g_filter_made{false}, g_crash_stopped{false};
std::atomic<LPTOP_LEVEL_EXCEPTION_FILTER> g_prev_filter{nullptr};  // the filter that was there before Kiln's

void CALLBACK on_timer(PTP_CALLBACK_INSTANCE, void*, PTP_TIMER);

// The XInputSetState to call now (see the top); nullptr when no XInput library is loaded.
SetStateFn set_state_fn() {
    const int polled = input_xinput_poll_dll();
    auto from = [](const wchar_t* dll) -> SetStateFn {
        HMODULE m = GetModuleHandleW(dll);
        return m ? reinterpret_cast<SetStateFn>(reinterpret_cast<void*>(GetProcAddress(m, "XInputSetState"))) : nullptr;
    };
    if (polled >= 0 && polled < 3)
        if (SetStateFn f = from(kDlls[polled])) return f;
    for (const wchar_t* dll : kDlls)
        if (SetStateFn f = from(dll)) return f;
    return nullptr;
}

DWORD call_set(SetStateFn f, uint32_t c, rumble::Motors m) {
    Vibration v{rumble::speed(m.low), rumble::speed(m.high)};
    __try {
        return f(c, &v);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return ERROR_GEN_FAILURE;
    }
}

DWORD WINAPI crash_stop(void*) {
    const auto slots = g_xinput_running.load(std::memory_order_acquire);
    if (SetStateFn f = g_last_fn.load(std::memory_order_acquire))
        for (uint32_t c = 0; c < rumble::kControllers; ++c)
            if (slots & (1u << c)) call_set(f, c, {});
    dualsense_crash_zero();  // a wired DualSense's motors and triggers too
    return 0;
}

// The game crashed (an exception nobody handled): stop our motors and release our triggers, then the
// filter that was there before (the game's crash handling, Windows' when none) decides. The writes run on a thread of their
// own: the crashing thread may hold a lock XInput needs, so it waits for them at most kCrashStopWaitMs.
LONG WINAPI crash_filter(EXCEPTION_POINTERS* ep) {
    if (g_any_running.load(std::memory_order_acquire) && !g_crash_stopped.exchange(true)) {
        if (HANDLE t = CreateThread(nullptr, 64 * 1024, &crash_stop, nullptr, 0, nullptr)) {
            WaitForSingleObject(t, kCrashStopWaitMs);
            CloseHandle(t);
        }
    }
    const LPTOP_LEVEL_EXCEPTION_FILTER prev = g_prev_filter.load(std::memory_order_acquire);
    return prev ? prev(ep) : EXCEPTION_CONTINUE_SEARCH;
}

void make_crash_filter() {
    if (g_filter_made.exchange(true)) return;
    // made with the first motor set above 0 or the first trigger effect (not at start-up): it then sits over the game's own
    // filter
    g_prev_filter.store(SetUnhandledExceptionFilter(&crash_filter), std::memory_order_release);
}

// The time of the next change that needs no call: an effect ends, or a fade continues. 0: no such change. Under g_mu.
uint64_t next_change_locked(uint64_t now) {
    if (g_exited) return 0;
    const uint64_t motors = g_mix.next_change(now, kFadeStepMs);
    uint64_t triggers = g_trigger_mix.next_end();
    // When another mod's held effect takes over there may be no further calls, fades or expiries.
    if (g_trigger_sent.needs_retry() && (!triggers || triggers > now + 1000)) triggers = now + 1000;
    if (!motors) return triggers;
    if (!triggers) return motors;
    return std::min(motors, triggers);
}

// The timer for the next change by itself. Under g_mu.
void schedule_locked(uint64_t now) {
    const uint64_t next = next_change_locked(now);
    if (!g_timer) {
        if (!next) return;
        g_timer = CreateThreadpoolTimer(&on_timer, nullptr, nullptr);
        if (!g_timer) {
            logf(KILN_LOG_WARN, "ui: rumble: no thread-pool timer (%lu): effects end at the next rumble call",
                 static_cast<unsigned long>(GetLastError()));
            return;
        }
    }
    if (!next) {
        SetThreadpoolTimer(g_timer, nullptr, 0, 0);  // nothing ends by itself: no wake
        return;
    }
    // relative due time in 100 ns units (negative)
    const uint64_t wait_ms = next > now ? next - now : 1;
    ULARGE_INTEGER due;
    due.QuadPart = static_cast<ULONGLONG>(-static_cast<LONGLONG>(wait_ms * 10000));
    FILETIME ft;
    ft.dwLowDateTime = due.LowPart;
    ft.dwHighDateTime = due.HighPart;
    SetThreadpoolTimer(g_timer, &ft, 0, 1);
}

// One pass: ends what ended, sends what changed (each controller's motors: the strongest effect, 0 while muted; each
// trigger: the newest effect, none while muted), records the answers, sets the timer. Never called with g_mu held.
void pass() {
    std::lock_guard io(g_io);
    struct Send {
        uint32_t c;
        rumble::Motors m;
        trigger::Triggers t;
        bool motors;  // the motors changed; false: only the triggers changed, so XInput needs no call
        DWORD result;
        uint64_t generation, trigger_generation;
        bool done;   // XInputSetState or a wired DualSense took it
        bool wired;  // a wired DualSense took it, so the triggers were sent too
    } todo[rumble::kControllers];
    uint32_t n = 0;
    {
        std::lock_guard lk(g_mu);
        const uint64_t now = GetTickCount64();
        g_mix.expire(now);
        g_trigger_mix.expire(now);
        for (uint32_t c = 0; c < rumble::kControllers; ++c) {
            const rumble::Motors m = g_muted ? rumble::Motors{} : g_mix.motors(c, now);
            const trigger::Triggers t = g_muted ? trigger::Triggers{} : g_trigger_mix.triggers(c, now);
            const bool motors = g_sent.differs(c, m);
            if (motors || g_trigger_sent.differs(c, t))
                todo[n++] = {c, m, t, motors, ERROR_GEN_FAILURE, g_sent.generation(c), g_trigger_sent.generation(c), false, false};
        }
        schedule_locked(now);
    }
    if (!n) return;
    SetStateFn f = nullptr;
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t r = 0;
        if (dualsense_output(todo[i].c, todo[i].m.low, todo[i].m.high, todo[i].t, &r)) {  // a wired DualSense has this slot
            todo[i].result = r;
            todo[i].done = todo[i].wired = true;
        } else if (todo[i].motors && (f || (f = set_state_fn()))) {
            g_last_fn.store(f, std::memory_order_release);
            const uint32_t bit = 1u << todo[i].c;
            const bool start = rumble::speed(todo[i].m.low) || rumble::speed(todo[i].m.high);
            if (start) g_xinput_running.fetch_or(bit, std::memory_order_release);
            todo[i].result = call_set(f, todo[i].c, todo[i].m);
            if ((!start && todo[i].result == ERROR_SUCCESS) || todo[i].result == ERROR_DEVICE_NOT_CONNECTED)
                g_xinput_running.fetch_and(~bit, std::memory_order_release);
            todo[i].done = true;
        }
    }
    bool running = false;
    {
        std::lock_guard lk(g_mu);
        for (uint32_t i = 0; i < n; ++i) {
            const Send& s = todo[i];
            if (s.done) {
                if (s.motors) {
                    ++g_sets[s.c];
                    g_last_result[s.c] = s.result;
                }
                if (s.result != ERROR_SUCCESS && s.result != ERROR_DEVICE_NOT_CONNECTED && !g_failed_said) {
                    g_failed_said = true;
                    logf(KILN_LOG_WARN, "ui: rumble: controller %u's %s: answered %lu (said once)", s.c,
                         s.motors ? "motors" : "triggers",
                         static_cast<unsigned long>(s.result));
                }
            }
            if (s.motors) g_sent.complete(s.c, s.generation, s.m, s.done && s.result == ERROR_SUCCESS);
            // Without a wired DualSense on this slot nothing was sent. Record that no trigger plays, so that a crash has
            // nothing to release here. rumble_pad_connected starts a new pass when a DualSense connects.
            if (s.wired) g_trigger_sent.complete(s.c, s.trigger_generation, s.t, s.result == ERROR_SUCCESS);
            else g_trigger_sent.complete(s.c, s.trigger_generation, {}, true);
        }
        running = g_sent.any_running() || g_trigger_sent.any_playing();
        if (g_trigger_sent.needs_retry()) schedule_locked(GetTickCount64());
    }
    g_any_running.store(running, std::memory_order_release);
    if (running) make_crash_filter();
}

void CALLBACK on_timer(PTP_CALLBACK_INSTANCE, void*, PTP_TIMER) { pass(); }

void CALLBACK on_work(PTP_CALLBACK_INSTANCE, void*, PTP_WORK) {
    g_queued.store(false, std::memory_order_seq_cst);  // a change after this submits again; one before is in this pass
    pass();
}

void CALLBACK fallback_work(PTP_CALLBACK_INSTANCE instance, void* context) { on_work(instance, context, nullptr); }

// The exit and window teardown paths have their own synchronous final pass.
void kick() {
    PTP_WORK w = nullptr;
    {
        std::lock_guard lk(g_mu);
        if (g_exited) return;
        if (!g_work) g_work = CreateThreadpoolWork(&on_work, nullptr, nullptr);
        w = g_work;
    }
    if (g_queued.exchange(true, std::memory_order_seq_cst)) return;
    if (w) SubmitThreadpoolWork(w);
    else if (!TrySubmitThreadpoolCallback(&fallback_work, nullptr, nullptr)) {
        g_queued.store(false, std::memory_order_seq_cst);
        logf(KILN_LOG_WARN, "ui: Windows could not queue controller output. Kiln will retry on the next change.");
    }
}

}  // namespace

KilnResult rumble_play(KilnOwner owner, const KilnUiRumble* r, KilnHandle* out) {
    if (out) *out = 0;
    if (!r || !out || r->size < sizeof(KilnUiRumble)) return KILN_ERR_INVALID_ARGUMENT;
    if (r->controller > 3 && r->controller != KILN_UI_PAD_ACTIVE) return KILN_ERR_INVALID_ARGUMENT;
    if (!std::isfinite(r->low) || !std::isfinite(r->high)) return KILN_ERR_INVALID_ARGUMENT;
    if (r->flags & ~static_cast<uint32_t>(KILN_UI_RUMBLE_FADE)) return KILN_ERR_INVALID_ARGUMENT;
    if ((r->flags & KILN_UI_RUMBLE_FADE) && r->duration_ms == 0) return KILN_ERR_INVALID_ARGUMENT;
    const bool xinput = set_state_fn() != nullptr;
    dualsense_start();  // the wired DualSense backend starts with the first rumble (a client with its window)
    const uint32_t c = r->controller == KILN_UI_PAD_ACTIVE ? input_rumble_active_pad() : r->controller;
    const bool wired = dualsense_slot(c) == KILN_UI_PAD_SLOT_READY;  // an open port on a different slot cannot take this effect
    {
        std::lock_guard lk(g_mu);
        // A mod can unload during the lookups. Check under the lock that also removes its effects.
        if (owner_gone(owner)) return KILN_ERR_REVOKED;
        if ((!xinput && !wired) || g_exited) return KILN_ERR_UNAVAILABLE;
        *out = g_mix.play(owner, c, r->low, r->high, GetTickCount64(), r->duration_ms, r->flags);
    }
    kick();
    return KILN_OK;
}

KilnResult rumble_stop(KilnHandle h) {
    if (!h) return KILN_ERR_NOT_FOUND;
    bool live = false;
    {
        std::lock_guard lk(g_mu);
        live = g_mix.playing(h, GetTickCount64());
        if (g_mix.stop(h) < 0) return KILN_ERR_NOT_FOUND;  // nothing changed
    }
    kick();
    return live ? KILN_OK : KILN_ERR_NOT_FOUND;
}

uint32_t rumble_stop_owner(KilnOwner owner) {
    if (!owner) return 0;
    size_t n = 0;
    {
        std::lock_guard lk(g_mu);
        g_mix.expire(GetTickCount64());
        n = g_mix.stop_owner(owner);
    }
    if (n) kick();
    return static_cast<uint32_t>(n);
}

KilnResult trigger_play(KilnOwner owner, const KilnUiTrigger* t, KilnHandle* out) {
    if (out) *out = 0;
    if (!t || !out || t->size < sizeof(KilnUiTrigger)) return KILN_ERR_INVALID_ARGUMENT;
    if (t->controller > 3 && t->controller != KILN_UI_PAD_ACTIVE) return KILN_ERR_INVALID_ARGUMENT;
    if (t->trigger > KILN_UI_TRIGGER_R2) return KILN_ERR_INVALID_ARGUMENT;
    std::optional<trigger::Bytes> bytes;
    if (t->effect == KILN_UI_TRIGGER_RESISTANCE) bytes = trigger::resistance(t->start, t->strength);
    else if (t->effect == KILN_UI_TRIGGER_WEAPON) bytes = trigger::weapon(t->start, t->end, t->strength);
    else if (t->effect == KILN_UI_TRIGGER_VIBRATION) bytes = trigger::vibration(t->start, t->strength, t->hz);
    if (!bytes) return KILN_ERR_INVALID_ARGUMENT;
    if (t->effect == KILN_UI_TRIGGER_WEAPON && (t->start < 2 || t->end > 8)) {
        static std::atomic<bool> warned{false};
        if (!warned.exchange(true))
            logf(KILN_LOG_WARN, "ui: DualSense weapon effect uses zones outside 2 to 8. Some controllers may ignore it.");
    }
    const bool served = dualsense_start();  // true also without a DualSense: the effect then waits for one
    const uint32_t c = t->controller == KILN_UI_PAD_ACTIVE ? input_rumble_active_pad() : t->controller;
    {
        std::lock_guard lk(g_mu);
        // The mod can unload during the calls above. Its effects are removed under this lock, so check here.
        if (owner_gone(owner)) return KILN_ERR_REVOKED;
        if (!served || g_exited) return KILN_ERR_UNAVAILABLE;
        KilnUiTrigger request = *t;
        request.size = sizeof request;
        request.controller = c;
        if (request.effect != KILN_UI_TRIGGER_WEAPON) request.end = 0;
        if (request.effect != KILN_UI_TRIGGER_VIBRATION) request.hz = 0;
        *out = g_trigger_mix.play(owner, request, *bytes, GetTickCount64(), own_world_generation());
    }
    kick();
    return KILN_OK;
}

KilnResult trigger_get(KilnHandle handle, KilnUiTrigger* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    const auto* request = g_trigger_mix.get(handle, GetTickCount64());
    if (!request) return KILN_ERR_NOT_FOUND;
    *out = *request;
    return KILN_OK;
}

void trigger_world_changed(uint32_t generation) {
    {
        std::lock_guard lk(g_mu);
        if (!g_trigger_mix.end_world(generation)) return;
    }
    kick();
}

KilnResult trigger_stop(KilnHandle h) {
    {
        std::lock_guard lk(g_mu);
        g_trigger_mix.expire(GetTickCount64());  // an ended effect is NOT_FOUND, even if the timer did not remove it yet
        if (!g_trigger_mix.stop(h)) return KILN_ERR_NOT_FOUND;
    }
    kick();
    return KILN_OK;
}

uint32_t trigger_stop_owner(KilnOwner owner) {
    if (!owner) return 0;
    size_t n = 0;
    {
        std::lock_guard lk(g_mu);
        g_trigger_mix.expire(GetTickCount64());
        n = g_trigger_mix.stop_owner(owner);
    }
    if (n) kick();
    return static_cast<uint32_t>(n);
}

KilnResult trigger_state(uint32_t controller, KilnUiTriggerState* out) {
    if (!out || out->size < sizeof(KilnUiTriggerState) || controller > 3) return KILN_ERR_INVALID_ARGUMENT;
    const bool served = dualsense_start();
    const uint32_t slot = dualsense_slot(controller);
    const bool ready = slot == KILN_UI_PAD_SLOT_READY;
    const bool xinput = (input_xinput_connected_mask() & (1u << controller)) != 0;
    out->controller = controller;
    out->backend = ready ? KILN_UI_PAD_BACKEND_DUALSENSE_USB : KILN_UI_PAD_BACKEND_NONE;
    out->slot = slot;
    if (xinput && !ready) out->slot = KILN_UI_PAD_SLOT_OCCUPIED;
    std::lock_guard lk(g_mu);
    const trigger::Triggers playing = g_trigger_sent.playing(controller);
    out->effects = g_trigger_mix.count(controller, GetTickCount64());
    out->playing = 0;
    for (uint32_t side = 0; side < playing.size(); ++side)
        if (playing[side]) out->playing |= 1u << side;
    return served ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

void rumble_owner_retired(KilnOwner owner) { rumble_stop_owner(owner); trigger_stop_owner(owner); }

KilnResult rumble_state(uint32_t controller, KilnUiRumbleState* out) {
    if (!out || out->size < KILN_UI_RUMBLE_STATE_V1_SIZE || controller > 3) return KILN_ERR_INVALID_ARGUMENT;
    const bool xinput = set_state_fn() != nullptr;
    dualsense_start();
    const bool wired = dualsense_served();
    // where this slot's rumble goes (since 0.2.0-dev.33.3): a wired DualSense Kiln serves, else a connected XInput
    // controller, else nothing (the slot says what is there)
    const uint32_t slot = dualsense_slot(controller);
    const bool xinput_here = xinput && (input_xinput_connected_mask() & (1u << controller)) != 0;
    uint32_t backend = KILN_UI_PAD_BACKEND_NONE, state = slot;
    if (slot == KILN_UI_PAD_SLOT_READY) backend = KILN_UI_PAD_BACKEND_DUALSENSE_USB;
    else if (xinput_here) backend = KILN_UI_PAD_BACKEND_XINPUT, state = KILN_UI_PAD_SLOT_READY;
    else if (slot == KILN_UI_PAD_SLOT_OCCUPIED) state = KILN_UI_PAD_SLOT_OCCUPIED;  // Steam Input has the DualSense
    std::lock_guard lk(g_mu);
    const rumble::Motors m = g_sent.last(controller);
    out->controller = controller;
    out->low = m.low;
    out->high = m.high;
    out->effects = g_mix.count(controller, GetTickCount64());
    out->last_result = g_last_result[controller];
    out->sets = g_sets[controller];
    if (out->size >= sizeof(KilnUiRumbleState)) {
        out->backend = backend;
        out->slot = state;
    }
    return xinput || wired ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

KilnResult rumble_set_game(uint32_t on, float strength) {
    if (!std::isfinite(strength)) return KILN_ERR_INVALID_ARGUMENT;
    g_game_strength.store(strength < 0.f ? 0.f : strength > 2.f ? 2.f : strength, std::memory_order_relaxed);
    g_game_on.store(on ? 1u : 0u, std::memory_order_release);
    return KILN_OK;
}

uint32_t rumble_game(float* strength) {
    if (strength) *strength = g_game_strength.load(std::memory_order_relaxed);
    return g_game_on.load(std::memory_order_acquire);
}

void rumble_focus(bool foreground) {
    dualsense_focus(foreground);  // no touch samples while another application is in front
    {
        std::lock_guard lk(g_mu);
        if (g_muted == !foreground) return;
        g_muted = !foreground;
        // A USB rescan can silence the pad before the queued mute pass has updated our record.
        // Reconcile both parts of the report, even if the requested mix hasn't changed.
        if (foreground) {
            for (uint32_t c = 0; c < rumble::kControllers; ++c) {
                g_sent.forget(c);
                g_trigger_sent.forget(c);
            }
        }
    }
    kick();
}

void rumble_window_gone() {
    dualsense_focus(false);
    {
        std::lock_guard lk(g_mu);
        g_muted = true;
    }
    pass();  // here, at once: the process may end before a thread-pool pass would run
}

void rumble_pad_connected(uint32_t controller) {
    if (controller >= rumble::kControllers) return;
    {
        std::lock_guard lk(g_mu);
        g_sent.forget(controller);
        g_trigger_sent.forget(controller);
    }
    kick();
}

void rumble_flush() {
    PTP_WORK w = nullptr;
    {
        std::lock_guard lk(g_mu);
        w = g_work;
    }
    if (w) WaitForThreadpoolWorkCallbacks(w, FALSE);
}

void rumble_exit() {
    {
        std::lock_guard lk(g_mu);
        g_exited = true;
        g_mix.stop_owner(0);
        g_trigger_mix.stop_owner(0);
        if (g_timer) SetThreadpoolTimer(g_timer, nullptr, 0, 0);  // not waited for or closed: the process is ending
    }
    rumble_flush();  // a pass already submitted ends first
    pass();          // every running motor to 0 and every trigger released, here
    dualsense_exit();  // then its reads are cancelled
}

}  // namespace kui
