// SPDX-License-Identifier: MIT
// Run the generated register view through the production draw decision.
#include <cassert>
#include <cstdio>
#include <thread>

#include "attachment_visibility.h"
#include "game_functions/visuals.g.h"

using Tap = kiln::gate::functions::visuals::dynamicRenderModel::tap_attachmentHide;
using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;

int main() {
    kav::VisibilityPlan plan;
    KilnVisualsAttachmentHide row{};
    auto& a = row.attachment;
    a.size = sizeof a;
    a.child = 8000;
    a.parent = 5000;
    a.incarnation = 42;
    a.parent_incarnation = 43;
    a.flags = KILN_VISUALS_ATTACH_DYNAMIC;
    a.session = 72;
    a.template_guid[0] = 5;
    a.model_guid[0] = 1;
    a.model_guid[8] = 2;
    row.remaining_ms = 200;
    const auto now = Clock::now();
    auto set = [&](KilnOwner owner) { return plan.replace(owner, 3, 11, &row, 1, now); };
    auto clear = [&](KilnOwner owner) { return plan.replace(owner, 0, 0, nullptr, 0, now); };
    uint32_t child = a.child;
    bool live = true;
    uint8_t input[2]{};
    auto draw = [&](Clock::duration elapsed = 0ms, uint64_t hi = 2) {
        KilnRegisters regs{};
        regs.r14 = reinterpret_cast<uintptr_t>(&child);
        regs.rbx = 1;
        regs.rdi = hi;
        regs.rcx = reinterpret_cast<uintptr_t>(input);
        Tap::ModifyEvent ev(&regs, 0);
        plan.apply(ev, [&](void* ctx, uint32_t* out) {
            assert(ctx == &child && hi == 2);
            *out = child;
            return true;
        }, [&](uint32_t client, uint64_t world, const KilnVisualsAttachment& current) {
            return live && client == 3 && world == 11 && current.incarnation == 42;
        }, now + elapsed);
        ev.flush_(&regs);
        assert(regs.r14 == reinterpret_cast<uintptr_t>(&child) && regs.rbx == 1 && regs.rdi == hi);
        auto* result = reinterpret_cast<const uint8_t*>(regs.rcx);
        assert(result == input || result[0] == 1);
        return result != input;
    };
    assert(!draw());
    assert(set(0) == KILN_ERR_INVALID_ARGUMENT);
    assert(set(1) == KILN_OK && draw() && !draw(0ms, 3));
    assert(draw(199ms) && !draw(200ms));
    assert(!input[0] && !input[1]);
    ++child;
    assert(!draw());
    --child;
    live = false;
    assert(!draw());
    live = true;
    row.remaining_ms = 0;
    assert(set(1) == KILN_ERR_INVALID_ARGUMENT && draw());
    row.remaining_ms = 400;
    a.parent = 1;
    assert(set(1) == KILN_ERR_INVALID_ARGUMENT && draw());
    a.parent = 5000;
    assert(set(2) == KILN_OK && draw(300ms));
    input[1] = 1;  // engine changed its mind under the requests
    assert(clear(2) == KILN_OK && draw() && !draw(300ms));
    assert(clear(1) == KILN_OK && !draw() && input[1] && plan.empty());
    input[1] = 0;
    assert(set(3) == KILN_OK);
    // Disposed between identity check and redirect. Do not mask one more draw.
    KilnRegisters regs{};
    regs.rbx = 1;
    regs.rdi = 2;
    Tap::ModifyEvent ev(&regs, 0);
    plan.apply(ev, [&](void*, uint32_t* out) { *out = child; return true; },
               [&](auto...) { clear(3); return true; }, now);
    assert(ev.hide == nullptr);
    std::thread reader([&] { for (int j = 0; j < 20000; ++j) (void)draw(); });
    for (int i = 0; i < 800; ++i) {
        assert(set(1) == KILN_OK);
        assert(clear(1) == KILN_OK);
    }
    reader.join();
    assert(set(1) == KILN_OK && draw());
    plan.clear();
    assert(!draw() && !input[0] && !input[1]);

    // Multiple owners on the same child: early expiry of one owner leaves the other active,
    // and world-change or final expiry restores prior visibility (both visible and game-hidden).
    uint64_t active_world = 11;
    auto draw_world = [&](Clock::duration elapsed) {
        KilnRegisters r{};
        r.r14 = reinterpret_cast<uintptr_t>(&child);
        r.rbx = 1;
        r.rdi = 2;
        r.rcx = reinterpret_cast<uintptr_t>(input);
        Tap::ModifyEvent e(&r, 0);
        plan.apply(e, [&](void*, uint32_t* out) { *out = child; return true; },
                   [&](uint32_t c, uint64_t w, const KilnVisualsAttachment& cur) {
                       return c == 3 && w == active_world && cur.incarnation == 42;
                   }, now + elapsed);
        e.flush_(&r);
        return reinterpret_cast<const uint8_t*>(r.rcx) != input;
    };
    row.remaining_ms = 100;
    assert(plan.replace(10, 3, 11, &row, 1, now) == KILN_OK);
    row.remaining_ms = 300;
    assert(plan.replace(11, 3, 11, &row, 1, now) == KILN_OK);
    assert(draw_world(50ms));
    assert(draw_world(150ms)); // owner 10 expired, owner 11 still active
    active_world = 12;          // world changed -> restores prior visibility without mutating input
    input[0] = 0;
    input[1] = 1;
    assert(!draw_world(150ms) && input[0] == 0 && input[1] == 1);
    active_world = 11;
    assert(draw_world(299ms));
    assert(!draw_world(300ms) && input[0] == 0 && input[1] == 1); // expiry restores original input
    // Retiring owner 11 while owner 10 already expired leaves plan empty.
    assert(plan.replace(11, 0, 0, nullptr, 0, now + 150ms) == KILN_OK && plan.empty());
    a = {};
    a.size = sizeof a;
    a.flags = KILN_VISUALS_ATTACH_PLAYER_BACK;
    a.parent = 50;
    a.model_guid[0] = 1;
    a.model_guid[8] = 2;
    assert(!kav::valid_attachment(a)); // not a creature request
    assert(kav::back_slot("Chest") && !kav::back_slot("HandR") && !kav::back_slot("HandL"));
    assert(set(1) == KILN_OK);
    plan.apply(ev, [&](void*, uint32_t* out) { *out = child; return true; },
               [&](uint32_t, uint64_t, const auto& copy) { return copy.child == child && copy.parent == 50; }, now);
    assert(ev.hide != nullptr);
    a.child = child;
    assert(set(1) == KILN_ERR_INVALID_ARGUMENT);
    std::puts("attachment visibility: PASS");
}
