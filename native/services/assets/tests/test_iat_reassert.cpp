// SPDX-License-Identifier: MIT
// 0.2.0-dev.33.13: iat_reassert.h, the decision kiln.assets makes for each import slot it hooked, just before the game makes
// its async IO queue (hooks.cpp reassert_content_imports). Ours: nothing. PutBack (exactly the kernel32 export Kiln looked up
// itself, as Ultimate ASI Loader writes back): Kiln's hook calls on through that export, then goes back into the slot.
// Foreign (anything else, a null slot included): never written, however often it is checked, so a DLL that hooked after
// Kiln and calls on to Kiln's hook never ends up in a loop with it.
#include "../iat_reassert.h"

#include <iostream>
#include <string>
#include <vector>

namespace {
int failures = 0;
void check(bool ok, const std::string& what) {
    std::cout << (ok ? "PASS " : "FAIL ") << what << "\n";
    if (!ok) ++failures;
}

using Fn = int (*)(int);
Fn g_slot = nullptr;  // the game exe's import slot
Fn g_next = nullptr;  // what Kiln's hook calls on through (hooks.cpp g_CreateFileW ...)
int g_depth = 0;      // calls in flight: a loop between two hooks never returns

int system_fn(int x) { return x + 1; }  // Windows' own function (the export Kiln looked up)
int kiln_hook(int x) {
    if (++g_depth > 8) return -1000;  // a loop: give up
    const int r = g_next(x) + 100;
    --g_depth;
    return r;
}
int ual_saved_fn(int x) { return system_fn(x) + 10; }  // UAL's own hook, in the slot before Kiln's (Kiln's g_next at boot)
int chaining_fn(int x) {                               // a DLL that hooked after Kiln: it calls on to Kiln's hook
    if (++g_depth > 8) return -1000;
    const int r = kiln_hook(x) + 1000;
    --g_depth;
    return r;
}
const void* P(Fn f) { return reinterpret_cast<const void*>(f); }
}  // namespace

int main() {
    using ka::SlotState;
    const void* hook = P(&kiln_hook);
    const void* sys = P(&system_fn);

    // check_slot: what the slot holds
    check(ka::check_slot(hook, hook, sys) == SlotState::Ours, "slot.ours: Kiln's hook in the slot");
    check(ka::check_slot(sys, hook, sys) == SlotState::PutBack, "slot.put_back: exactly the export Kiln looked up in kernel32");
    check(ka::check_slot(P(&ual_saved_fn), hook, sys) == SlotState::Foreign, "slot.foreign: another DLL's function");
    check(ka::check_slot(P(&chaining_fn), hook, sys) == SlotState::Foreign, "slot.foreign: a DLL that hooked after Kiln");
    check(ka::check_slot(nullptr, hook, sys) == SlotState::Foreign, "slot.null: an empty slot is foreign (never written)");
    check(ka::check_slot(sys, hook, nullptr) == SlotState::Foreign,
          "slot.no_export: without Kiln's own lookup nothing counts as put back");
    check(ka::check_slot(nullptr, nullptr, nullptr) == SlotState::Foreign, "slot.null: nothing known, nothing written");
    check(std::string(ka::slot_state_name(SlotState::PutBack)) == "put back", "slot.name: put back");

    // reassert_slot, put back: UAL loaded before Kiln (Kiln's hook calls on through UAL's), then wrote Windows' own
    // function back over Kiln's hook. `next` becomes the export before the slot is written, so Kiln's hook never runs
    // through UAL's (possibly gone) hook again.
    g_slot = &system_fn;
    g_next = &ual_saved_fn;
    std::vector<std::string> order;
    auto write = [&](void* v) {
        order.push_back(g_next == &system_fn ? "next, then slot" : "slot before next");
        g_slot = reinterpret_cast<Fn>(v);
        return true;
    };
    check(g_slot(1) == 2, "put_back.before: the game's call skips Kiln's hook (Windows' own function)");
    ka::SlotResult r = ka::reassert_slot(P(g_slot), &kiln_hook, &system_fn, &g_next, write);
    check(r.state == SlotState::PutBack && r.written && g_slot == &kiln_hook && g_next == &system_fn,
          "put_back: Kiln's hook back in the slot, calling on through Windows' own function");
    check(order == std::vector<std::string>{"next, then slot"}, "put_back: `next` is set before the slot is written");
    check(g_slot(1) == 102 && g_depth == 0, "put_back.after: the game's call runs Kiln's hook, then Windows' own function");

    // Ours: checked again, nothing changes
    order.clear();
    r = ka::reassert_slot(P(g_slot), &kiln_hook, &system_fn, &g_next, write);
    check(r.state == SlotState::Ours && !r.written && order.empty() && g_slot == &kiln_hook && g_next == &system_fn,
          "ours: nothing written, `next` kept");

    // Foreign: never re-patched, however often it is checked. A DLL that hooked after Kiln calls on to Kiln's hook, which
    // calls Windows' own: overwriting it, or pointing Kiln's hook at it, would lose it or loop.
    g_slot = &chaining_fn;
    for (int i = 0; i < 3; ++i) {
        r = ka::reassert_slot(P(g_slot), &kiln_hook, &system_fn, &g_next, write);
        check(r.state == SlotState::Foreign && !r.written, "foreign: left alone, pass " + std::to_string(i + 1));
    }
    check(order.empty() && g_slot == &chaining_fn && g_next == &system_fn, "foreign: never re-patched, `next` untouched");
    check(g_slot(1) == 1102 && g_depth == 0, "foreign: the chain still ends (the DLL, Kiln's hook, Windows' own)");

    // a null slot: never written
    g_slot = nullptr;
    r = ka::reassert_slot(nullptr, &kiln_hook, &system_fn, &g_next, write);
    check(r.state == SlotState::Foreign && !r.written && order.empty() && g_slot == nullptr, "null: never written");

    // put back, but the slot refuses the write: `next` is Windows' own (what the slot holds), the failure is reported
    g_slot = &system_fn;
    g_next = &ual_saved_fn;
    r = ka::reassert_slot(P(g_slot), &kiln_hook, &system_fn, &g_next, [](void*) { return false; });
    check(r.state == SlotState::PutBack && !r.written && g_slot == &system_fn && g_next == &system_fn,
          "put_back.refused: reported, `next` still Windows' own, the slot as it was");

    return failures ? 1 : 0;
}
