// SPDX-License-Identifier: MIT
#include "../kiln_vfx_subsurface_internal.h"

#include <cassert>
#include <cstdio>
#include <thread>
#include <vector>

namespace {
using namespace kvx::subsurface;
uint32_t last, reason;
std::string text;
State* reenter = nullptr;
KilnResult KILN_CALL report(KilnOwner owner, KilnStr key, uint32_t state, uint32_t why, KilnStr words) {
    assert(owner == 42 && std::string(key.ptr, key.len) == "vfx.subsurface");
    if (reenter && state == KILN_CAP_AVAILABLE)
        reenter->report(KILN_VFX_SUBSURFACE_OFF, KILN_CAP_REASON_NONE, "driver refused");
    last = state;
    reason = why;
    text.assign(words.ptr, words.len);
    return KILN_OK;
}
}  // namespace

int main() {
    struct Material { int mod, name, guid; bool replaces, subsurface; };
    struct Replacement { int mod, name, guid; bool served, waiting = false; };
    std::vector<Material> materials{{1, 1, 4, false, false}, {1, 2, 5, true, true}, {2, 3, 5, true, false}};
    std::vector<Replacement> replacements{{1, 2, 5, false}, {2, 3, 5, true}};
    assert(served_count(materials, replacements) == 0);
    materials.push_back({2, 4, 7, false, true});
    assert(served_count(materials, replacements) == 1);
    materials[2].subsurface = true;
    assert(served_count(materials, replacements) == 2);

    // Edits wait for the original bytes. Shader creation may precede that callback.
    replacements = {{1, 2, 5, false, true}, {2, 3, 5, false, true}};
    materials[0].subsurface = materials[3].subsurface = false;
    assert(served_count(materials, replacements) == 1);
    materials[1].subsurface = false;
    assert(served_count(materials, replacements) == 0);  // standby edit only
    replacements[0].waiting = replacements[1].waiting = false;
    assert(served_count(materials, replacements) == 0);  // neither original was usable
    replacements[1].served = true;
    assert(served_count(materials, replacements) == 1);

    KilnCapsApi caps{};
    caps.header.size = sizeof caps;
    caps.report = &report;
    State empty, absent, disabled, active;
    empty.start(&caps, 42);
    assert(empty.wanted() == 0 && last == KILN_CAP_PENDING);
    empty.publish(0, true);
    empty.report(KILN_VFX_SUBSURFACE_RUNS, 0, "");
    assert(last == KILN_CAP_UNAVAILABLE && text.find("No material") != std::string::npos);
    absent.start(&caps, 42);
    absent.publish(2, false);
    assert(!absent.wanted() && reason == KILN_CAP_REASON_SERVICE_MISSING);
    disabled.start(&caps, 42);
    disabled.report(KILN_VFX_SUBSURFACE_OFF, KILN_CAP_REASON_POLICY, "overlay off");
    disabled.publish(2, true);
    disabled.report(KILN_VFX_SUBSURFACE_RUNS, 0, "");
    assert(last == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_POLICY && text == "overlay off");
    active.start(&caps, 42);
    active.publish(2, true);
    assert(active.wanted() == 2 && last == KILN_CAP_UNAVAILABLE);
    active.report(KILN_VFX_SUBSURFACE_PATCHED, 0, "");
    assert(last == KILN_CAP_UNAVAILABLE);
    active.report(KILN_VFX_SUBSURFACE_RUNS, 0, "");
    active.report(KILN_VFX_SUBSURFACE_PATCHED, 0, "");
    assert(last == KILN_CAP_AVAILABLE && reason == KILN_CAP_REASON_NONE);
    State concurrent;
    concurrent.start(&caps, 42);
    concurrent.publish(1, true);
    reenter = &concurrent;
    std::vector<std::thread> threads;
    for (int i = 0; i < 7; ++i)
        threads.emplace_back([&] {
            concurrent.report(KILN_VFX_SUBSURFACE_PATCHED, 0, "");
            concurrent.report(KILN_VFX_SUBSURFACE_RUNS, 0, "");
        });
    for (auto& thread : threads) thread.join();
    concurrent.report(KILN_VFX_SUBSURFACE_OFF, KILN_CAP_REASON_POLICY, "second reason");
    assert(last == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_FAULTED && text == "driver refused");
    std::puts("subsurface state: served count, missing UI, policy, pipeline, seven threads and reentrant reports passed");
}
