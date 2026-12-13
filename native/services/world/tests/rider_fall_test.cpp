// SPDX-License-Identifier: MIT
#include "../rider_fall_book.h"
#include <cassert>
#include <cmath>
#include <limits>

using namespace kw::rider_fall;

namespace {

bool approx(float a, float b) { return std::fabs(a - b) <= 1e-6f; }

void test_book_fall_holds() {
    Book book;
    const Key first{4, 16, 0, 101};
    const Key same_slot{4, 16, 8, 102};
    const Key another{4, 15, 7, 103};
    float record{}, other_record{};
    const auto handle = book.begin(first);
    assert(handle && !book.begin(first) && !book.begin(same_slot));
    assert(book.begin(another));
    assert(book.valid(handle) && !book.arm(0, first, &record, 10));
    assert(book.arm(handle, first, &record, 10));
    assert(book.matches(16, 4, 101, &record, 10));
    assert(!book.matches(16, 5, 101, &record, 10));
    assert(!book.matches(16, 4, 102, &record, 10));
    assert(!book.matches(16, 4, 101, &other_record, 10));
    assert(!book.matches(16, 4, 101, &record, 11));
    assert(!book.arm(handle, same_slot, &record, 11));
    assert(!book.matches(15, 4, 103, &record, 10));
    assert(book.release(handle) && !book.valid(handle));
    assert(!book.matches(16, 4, 101, &record, 10));
    assert(!book.release(handle));
    const auto second = book.begin(same_slot);
    assert(second && second != handle && !book.arm(handle, first, &record, 11));
    assert(book.arm(second, same_slot, &record, 11));
    assert(book.matches(16, 4, 102, &record, 11));
    book.clear();
    assert(!book.valid(second) && !book.matches(16, 4, 102, &record, 11));
    assert(book.begin(same_slot) != second);
}

void test_target_bonus_initial_and_idempotent() {
    TargetBonusState state;
    float out = 123.0f;
    assert(!state.active && approx(state.delta, 0.0f));
    assert(!state.restore(0.0f, out));
    assert(approx(out, 123.0f));

    // Initial mount from default 0.0f baseline.
    assert(state.apply(0.0f, out));
    assert(state.active && approx(state.delta, MountedTargetBonusDelta) && approx(out, -2.0f));

    // Subsequent ticks are idempotent no-ops and never re-apply or overwrite out.
    out = 321.0f;
    assert(!state.apply(-2.0f, out));
    assert(!state.apply(-1.5f, out));
    assert(!state.apply(0.0f, out));
    assert(state.active && approx(state.delta, MountedTargetBonusDelta) && approx(out, 321.0f));

    // Restore on dismount subtracts the exact applied delta.
    assert(state.restore(-2.0f, out));
    assert(!state.active && approx(state.delta, 0.0f) && approx(out, 0.0f));

    // Second restore is a no-op.
    out = 456.0f;
    assert(!state.restore(0.0f, out));
    assert(approx(out, 456.0f));
}

void test_target_bonus_overlapping_buffs_no_stacking() {
    // Scenario A: buff starts (+0.5f) and expires (-0.5f) during ride (Enshrouded simpleAttributeBuff += / -=).
    {
        TargetBonusState state;
        float live = 0.0f;
        float out = 0.0f;
        assert(state.apply(live, out));
        live = out;
        assert(approx(live, -2.0f));

        // Buff applies += 0.5f mid-ride; next Pre must not re-subtract -2.0f.
        live += 0.5f;
        assert(!state.apply(live, out));
        assert(approx(live, -1.5f));

        // Buff expires -= 0.5f mid-ride; next Pre must not re-subtract -2.0f.
        live -= 0.5f;
        assert(!state.apply(live, out));
        assert(approx(live, -2.0f));

        // Dismount restores cleanly to 0.0f.
        assert(state.restore(live, out));
        live = out;
        assert(!state.active && approx(live, 0.0f));
    }

    // Scenario B: buff starts BEFORE mount (+0.5f), expires DURING mount (-0.5f).
    {
        TargetBonusState state;
        float live = 0.5f;
        float out = 0.0f;
        assert(state.apply(live, out));
        live = out;
        assert(approx(live, -1.5f));

        live -= 0.5f;
        assert(!state.apply(live, out));
        assert(approx(live, -2.0f));

        assert(state.restore(live, out));
        live = out;
        assert(!state.active && approx(live, 0.0f));
    }

    // Scenario C: buff starts DURING mount (+0.5f), expires AFTER dismount (-0.5f).
    {
        TargetBonusState state;
        float live = 0.0f;
        float out = 0.0f;
        assert(state.apply(live, out));
        live = out;
        assert(approx(live, -2.0f));

        live += 0.5f;
        assert(!state.apply(live, out));
        assert(approx(live, -1.5f));

        // Dismount removes only our -2.0f delta, keeping the active +0.5f buff.
        assert(state.restore(live, out));
        live = out;
        assert(!state.active && approx(live, 0.5f));

        // Buff expires after dismount, returning cleanly to 0.0f.
        live -= 0.5f;
        assert(approx(live, 0.0f));
    }

    // Scenario D: buff applies on the same tick as dismount (between Pre and release).
    {
        TargetBonusState state;
        float live = 0.0f;
        float out = 0.0f;
        assert(state.apply(live, out));
        live = out;
        live += 0.75f;
        assert(state.restore(live, out));
        live = out;
        assert(!state.active && approx(live, 0.75f));
        live -= 0.75f;
        assert(approx(live, 0.0f));
    }

    // Scenario E: multiple overlapping buffs on top of a passive stealth baseline (-0.5f).
    {
        TargetBonusState state;
        float live = -0.5f;
        float out = 0.0f;
        assert(state.apply(live, out));
        live = out;
        assert(approx(live, -2.5f));

        live += 1.0f;
        assert(!state.apply(live, out));
        live -= 0.25f;
        assert(!state.apply(live, out));
        live -= 1.0f;
        assert(!state.apply(live, out));
        assert(approx(live, -2.75f));

        assert(state.restore(live, out));
        live = out;
        assert(!state.active && approx(live, -0.75f));

        // Second buff expires after dismount -> back to -0.5f stealth baseline.
        live += 0.25f;
        assert(approx(live, -0.5f));
    }
}

void test_target_bonus_negative_stealth_baseline() {
    TargetBonusState state;
    float out = 0.0f;
    assert(state.apply(-1.25f, out));
    assert(state.active && approx(state.delta, MountedTargetBonusDelta) && approx(out, -3.25f));
    assert(!state.apply(-3.25f, out));
    assert(state.restore(-3.25f, out));
    assert(!state.active && approx(out, -1.25f));
}

void test_target_bonus_non_finite_rejection() {
    const float nan = std::numeric_limits<float>::quiet_NaN();
    const float pos_inf = std::numeric_limits<float>::infinity();
    const float neg_inf = -std::numeric_limits<float>::infinity();

    // Inactive state rejects non-finite inputs without activating.
    TargetBonusState inactive;
    float out = 42.0f;
    for (float bad : {nan, pos_inf, neg_inf}) {
        assert(!inactive.apply(bad, out));
        assert(!inactive.active && approx(inactive.delta, 0.0f) && approx(out, 42.0f));
    }

    // Active state rejects non-finite inputs without corrupting delta.
    TargetBonusState active;
    assert(active.apply(0.5f, out) && approx(out, -1.5f));
    out = 84.0f;
    for (float bad : {nan, pos_inf, neg_inf}) {
        assert(!active.apply(bad, out));
        assert(active.active && approx(active.delta, MountedTargetBonusDelta) && approx(out, 84.0f));
    }

    // Non-finite current value on restore deactivates and clears delta without writing.
    for (float bad : {nan, pos_inf, neg_inf}) {
        TargetBonusState s;
        assert(s.apply(0.0f, out));
        out = 55.0f;
        assert(!s.restore(bad, out));
        assert(!s.active && approx(s.delta, 0.0f) && approx(out, 55.0f));
    }
}

void test_book_target_bonus_integration() {
    Book book;
    const Key first{4, 16, 0, 101};
    const Key same_slot{4, 16, 8, 102};
    const Key another{4, 15, 7, 103};

    assert(book.find(0) == nullptr);
    const auto h1 = book.begin(first);
    const auto h2 = book.begin(another);
    assert(h1 && h2);

    const auto* hold1 = book.find(h1);
    assert(hold1 && !hold1->target_bonus.active);

    // Simulate delayed activation (e.g. component uninitialized at begin(), initialized at first Pre).
    float live_bonus_1 = -0.5f;
    TargetBonusState st1 = hold1->target_bonus;
    float desired = 0.0f;
    assert(st1.apply(live_bonus_1, desired));
    live_bonus_1 = desired;
    assert(approx(live_bonus_1, -2.5f));

    // Wrong handle or wrong key cannot mutate hold1's target bonus.
    assert(!book.set_target_bonus(0, first, st1));
    assert(!book.set_target_bonus(h1, same_slot, st1));
    assert(!book.set_target_bonus(h2, first, st1));
    assert(!book.find(h1)->target_bonus.active);

    // Matching handle and key commits state; other rider's slot stays independent.
    assert(book.set_target_bonus(h1, first, st1));
    assert(book.find(h1)->target_bonus.active);
    assert(approx(book.find(h1)->target_bonus.delta, MountedTargetBonusDelta));
    assert(!book.find(h2)->target_bonus.active);

    // Mid-ride buff adds +0.5f; Pre does not re-apply; release restores exact delta leaving +0.5f buff intact.
    live_bonus_1 += 0.5f;
    TargetBonusState pre_st = book.find(h1)->target_bonus;
    assert(!pre_st.apply(live_bonus_1, desired));

    TargetBonusState restore_st = book.find(h1)->target_bonus;
    float restored = 0.0f;
    assert(restore_st.restore(live_bonus_1, restored));
    live_bonus_1 = restored;
    assert(approx(live_bonus_1, 0.0f));
    assert(book.release(h1));
    assert(book.find(h1) == nullptr);
    assert(!book.at(first.entity).target_bonus.active);

    // Reusing the same player slot starts with a fresh inactive TargetBonusState; stale h1 cannot touch h3.
    const auto h3 = book.begin(same_slot);
    assert(h3 && h3 != h1);
    assert(book.find(h1) == nullptr);
    assert(book.find(h3) && !book.find(h3)->target_bonus.active);
    assert(!book.set_target_bonus(h1, first, st1));
    assert(!book.set_target_bonus(h1, same_slot, st1));
    assert(!book.find(h3)->target_bonus.active);

    // Activate on h3, then verify clear() wipes target bonus state and reuse starts fresh.
    TargetBonusState st3;
    assert(st3.apply(0.0f, desired) && approx(desired, -2.0f));
    assert(book.set_target_bonus(h3, same_slot, st3));
    assert(book.find(h3)->target_bonus.active);
    book.clear();
    assert(book.find(h3) == nullptr);
    assert(!book.at(same_slot.entity).target_bonus.active);
    const auto h4 = book.begin(same_slot);
    assert(h4 && h4 != h3);
    assert(book.find(h4) && !book.find(h4)->target_bonus.active);
    assert(approx(book.find(h4)->target_bonus.delta, 0.0f));
}

}  // namespace

int main() {
    test_book_fall_holds();
    test_target_bonus_initial_and_idempotent();
    test_target_bonus_overlapping_buffs_no_stacking();
    test_target_bonus_negative_stealth_baseline();
    test_target_bonus_non_finite_rejection();
    test_book_target_bonus_integration();
    return 0;
}
