// SPDX-License-Identifier: MIT
// Host tests for kiln.playerstate's per-slot gear visibility pure logic and ABI layout (ASan/UBSan).
#include "../gear_visibility_logic.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <string>
#include <vector>

static int checks = 0, failures = 0;
#define CHECK(x)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(x)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
        }                                                            \
    } while (0)

using namespace kiln::playerstate::gear;

static_assert(sizeof(KilnPlayerGearVisibility) == 16);
static_assert(alignof(KilnPlayerGearVisibility) == 4);
static_assert(offsetof(KilnPlayerGearVisibility, size) == 0);
static_assert(offsetof(KilnPlayerGearVisibility, world) == 4);
static_assert(offsetof(KilnPlayerGearVisibility, known) == 8);
static_assert(offsetof(KilnPlayerGearVisibility, hidden) == 12);

static_assert(sizeof(KilnPlayerGearWriteResult) == 56);
static_assert(alignof(KilnPlayerGearWriteResult) == 8);
static_assert(offsetof(KilnPlayerGearWriteResult, size) == 0);
static_assert(offsetof(KilnPlayerGearWriteResult, status) == 4);
static_assert(offsetof(KilnPlayerGearWriteResult, entity) == 8);
static_assert(offsetof(KilnPlayerGearWriteResult, mask) == 12);
static_assert(offsetof(KilnPlayerGearWriteResult, requested) == 16);
static_assert(offsetof(KilnPlayerGearWriteResult, before_hidden) == 20);
static_assert(offsetof(KilnPlayerGearWriteResult, after_hidden) == 24);
static_assert(offsetof(KilnPlayerGearWriteResult, flags) == 28);
static_assert(offsetof(KilnPlayerGearWriteResult, steps) == 32);
static_assert(offsetof(KilnPlayerGearWriteResult, reason) == 40);

static_assert(offsetof(KilnPlayerStateApi, gear_visibility) == offsetof(KilnPlayerStateApi, read_input) + sizeof(void*));
static_assert(offsetof(KilnPlayerStateApi, set_gear_visibility) == offsetof(KilnPlayerStateApi, gear_visibility) + sizeof(void*));

int main() {
    // 1. Layout validation: standard layout and moved/renumbered layouts both resolve cleanly.
    GearLayout std_layout{};
    std::string why;
    CHECK(validate_layout(104, 52, 4, {20, 21, 22, 23, 24}, &std_layout, &why));
    CHECK(std_layout.valid);
    CHECK(why.empty());
    CHECK(std_layout.all_bits_mask == ((1u << 20) | (1u << 21) | (1u << 22) | (1u << 23) | (1u << 24)));

    // Renumbered bits and moved offset on a hypothetical future game update.
    GearLayout moved{};
    CHECK(validate_layout(128, 72, 4, {31, 3, 17, 0, 29}, &moved, &why));
    CHECK(moved.valid && moved.mask_offset == 72);

    // Fail-closed layout checks: missing component, wrong size, out-of-bounds offset, missing/high/duplicate bit.
    GearLayout bad{};
    CHECK(!validate_layout(0, 52, 4, {20, 21, 22, 23, 24}, &bad, &why) && !bad.valid && !why.empty());
    CHECK(!validate_layout(104, 52, 2, {20, 21, 22, 23, 24}, &bad, &why) && !bad.valid);
    CHECK(!validate_layout(104, 52, 8, {20, 21, 22, 23, 24}, &bad, &why) && !bad.valid);
    CHECK(!validate_layout(54, 52, 4, {20, 21, 22, 23, 24}, &bad, &why) && !bad.valid);
    CHECK(!validate_layout(104, 104, 4, {20, 21, 22, 23, 24}, &bad, &why) && !bad.valid);
    CHECK(!validate_layout(104, 52, 4, {-1, 21, 22, 23, 24}, &bad, &why) && !bad.valid && why.find("HideHelmet") != std::string::npos);
    CHECK(!validate_layout(104, 52, 4, {20, 21, 32, 23, 24}, &bad, &why) && !bad.valid && why.find("HideLowerbodyArmour") != std::string::npos);
    CHECK(!validate_layout(104, 52, 4, {20, 21, 22, 21, 24}, &bad, &why) && !bad.valid && why.find("HideFeetArmour") != std::string::npos);

    // 2. Mask validation.
    CHECK(!valid_slot_mask(0));
    CHECK(valid_slot_mask(KILN_GEAR_SLOT_HELMET));
    CHECK(valid_slot_mask(KILN_GEAR_SLOT_ALL));
    CHECK(!valid_slot_mask(1u << 5));
    CHECK(!valid_slot_mask(KILN_GEAR_SLOT_ALL | (1u << 31)));
    CHECK(valid_hidden_value(0));
    CHECK(valid_hidden_value(KILN_GEAR_SLOT_ALL));
    CHECK(!valid_hidden_value(1u << 5));

    // 3. Per-slot hide/show preserving EVERY unrelated bit (low 0..19, high 25..31, and untouched hide slots).
    const uint32_t unrelated = 0xFE0FFFFFu;  // every bit except 20..24 set!
    CHECK(extract_hidden(std_layout, unrelated) == 0u);

    // Toggle each of the 5 slots individually on and off while verifying unrelated bits stay untouched.
    uint32_t word = unrelated;
    for (size_t i = 0; i < kGearSlotCount; ++i) {
        const uint32_t slot = kGearSlots[i].abi_bit;
        const uint32_t hidden_word = apply_hidden(std_layout, word, slot, slot);
        CHECK((hidden_word & ~std_layout.all_bits_mask) == unrelated);
        CHECK(extract_hidden(std_layout, hidden_word) == slot);

        const uint32_t shown_word = apply_hidden(std_layout, hidden_word, slot, 0u);
        CHECK(shown_word == unrelated);
        CHECK(extract_hidden(std_layout, shown_word) == 0u);
    }

    // Batch mixed hide/show: start with Helmet + LowerBody hidden; hide Gloves & show Helmet in one op, leaving LowerBody alone.
    const uint32_t initial = unrelated | (1u << 20) | (1u << 22);
    const uint32_t batch_mask = KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES;
    const uint32_t batch_req = KILN_GEAR_SLOT_GLOVES;  // show Helmet, hide Gloves
    const uint32_t after_batch = apply_hidden(std_layout, initial, batch_mask, batch_req);
    CHECK((after_batch & ~std_layout.all_bits_mask) == unrelated);
    CHECK(extract_hidden(std_layout, after_batch) == (KILN_GEAR_SLOT_LOWER_BODY | KILN_GEAR_SLOT_GLOVES));

    // Also verify moved/renumbered layout preserves unrelated bits identically.
    const uint32_t moved_unrelated = ~moved.all_bits_mask;
    const uint32_t moved_all_hidden = apply_hidden(moved, moved_unrelated, KILN_GEAR_SLOT_ALL, KILN_GEAR_SLOT_ALL);
    CHECK(moved_all_hidden == 0xFFFFFFFFu);
    CHECK(extract_hidden(moved, moved_all_hidden) == KILN_GEAR_SLOT_ALL);
    const uint32_t moved_show_feet = apply_hidden(moved, moved_all_hidden, KILN_GEAR_SLOT_FEET, 0u);
    CHECK((moved_show_feet & ~moved.all_bits_mask) == moved_unrelated);
    CHECK(extract_hidden(moved, moved_show_feet) == (KILN_GEAR_SLOT_ALL & ~KILN_GEAR_SLOT_FEET));

    // 4. Component buffer read-modify-write preserves all surrounding bytes and detects no-op / truncation.
    std::vector<uint8_t> comp(104, 0xA5);
    std::memcpy(comp.data() + 52, &initial, sizeof initial);
    const std::vector<uint8_t> before_comp = comp;
    uint32_t b_hid = 99, a_hid = 99;
    bool changed = false;

    // Idempotent no-op: requesting Helmet hidden when already hidden changes nothing.
    CHECK(apply_component_bytes(std_layout, comp.data(), static_cast<uint32_t>(comp.size()),
                                KILN_GEAR_SLOT_HELMET, KILN_GEAR_SLOT_HELMET, &b_hid, &a_hid, &changed));
    CHECK(!changed);
    CHECK(b_hid == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_LOWER_BODY));
    CHECK(a_hid == b_hid);
    CHECK(comp == before_comp);

    // Real change: modify only bytes 52..55.
    CHECK(apply_component_bytes(std_layout, comp.data(), static_cast<uint32_t>(comp.size()),
                                KILN_GEAR_SLOT_UPPER_BODY | KILN_GEAR_SLOT_FEET, KILN_GEAR_SLOT_UPPER_BODY,
                                &b_hid, &a_hid, &changed));
    CHECK(changed);
    CHECK(b_hid == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_LOWER_BODY));
    CHECK(a_hid == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_UPPER_BODY | KILN_GEAR_SLOT_LOWER_BODY));
    for (size_t i = 0; i < comp.size(); ++i) {
        if (i >= 52 && i < 56) continue;
        CHECK(comp[i] == 0xA5);
    }

    // Truncated component fails closed without modifying buffer.
    std::vector<uint8_t> small(55, 0x5A);
    const std::vector<uint8_t> small_orig = small;
    CHECK(!apply_component_bytes(std_layout, small.data(), static_cast<uint32_t>(small.size()),
                                 KILN_GEAR_SLOT_HELMET, KILN_GEAR_SLOT_HELMET, &b_hid, &a_hid, &changed));
    CHECK(small == small_orig);

    // 5. Per-bit kept verification ignores unrelated PlayerState gameplay flag changes.
    // Suppose Helmet was hidden, then in the next step IsSprinting (bit 13) and CanTriggerGlider (bit 6) flipped:
    const uint32_t next_step_raw = (1u << 20) | (1u << 13) | (1u << 6);
    CHECK(verify_kept_bits(std_layout, next_step_raw, KILN_GEAR_SLOT_HELMET, KILN_GEAR_SLOT_HELMET));
    // If a game program overwrote HideHelmet back to 0, verify_kept_bits catches it:
    CHECK(!verify_kept_bits(std_layout, (1u << 13) | (1u << 6), KILN_GEAR_SLOT_HELMET, KILN_GEAR_SLOT_HELMET));
    // Multi-slot partial overwrite is also caught:
    CHECK(!verify_kept_bits(std_layout, (1u << 20), KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES,
                            KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES));

    // 6. Session identity checks catch world replacement, slot reuse, connection/peer/join-step changes, and empty sessions.
    const KilnPlayerInputSession s1{10, 500, 1, 0x40, 0x9001, 0};
    CHECK(same_session(s1, s1));
    CHECK(!same_session(s1, KilnPlayerInputSession{11, 500, 1, 0x40, 0x9001, 0}));  // new world session
    CHECK(!same_session(s1, KilnPlayerInputSession{10, 501, 1, 0x40, 0x9001, 0}));  // rejoined later
    CHECK(!same_session(s1, KilnPlayerInputSession{10, 500, 2, 0x40, 0x9001, 0}));  // different entity
    CHECK(!same_session(s1, KilnPlayerInputSession{10, 500, 1, 0x80, 0x9001, 0}));  // new connection generation
    CHECK(!same_session(s1, KilnPlayerInputSession{10, 500, 1, 0x40, 0x9002, 0}));  // different peer
    CHECK(!same_session(KilnPlayerInputSession{}, KilnPlayerInputSession{}));        // zero session never matches

    // 7. Status and tracking flag mapping.
    CHECK(map_write_status(KILN_WORLD_WRITE_DONE, false, false) == KILN_GEAR_WRITE_WRITTEN);
    CHECK(map_write_status(KILN_WORLD_WRITE_UNCHANGED, false, false) == KILN_GEAR_WRITE_UNCHANGED);
    CHECK(map_write_status(KILN_WORLD_WRITE_REFUSED, true, false) == KILN_GEAR_WRITE_STALE_SESSION);
    CHECK(map_write_status(KILN_WORLD_WRITE_REFUSED, false, true) == KILN_GEAR_WRITE_OUT_OF_RANGE);
    CHECK(map_write_status(KILN_WORLD_WRITE_NO_COMPONENT, false, false) == KILN_GEAR_WRITE_NO_COMPONENT);
    CHECK(map_write_status(KILN_WORLD_WRITE_FAULTED, false, false) == KILN_GEAR_WRITE_FAULTED);
    CHECK(map_write_status(KILN_WORLD_WRITE_DROPPED, false, false) == KILN_GEAR_WRITE_DROPPED);
    CHECK(map_write_status(KILN_WORLD_WRITE_NOT_DECLARED, false, false) == KILN_GEAR_WRITE_DROPPED);

    // Tracking flags map BITS_KNOWN/SAVED/REPLICATED, never whole-component CHECKED/KEPT.
    const uint32_t tf = map_tracking_flags(KILN_WORLD_WROTE_BITS_KNOWN | KILN_WORLD_WROTE_REPLICATED |
                                           KILN_WORLD_WROTE_CHECKED | KILN_WORLD_WROTE_KEPT);
    CHECK(tf == (KILN_GEAR_FLAG_BITS_KNOWN | KILN_GEAR_FLAG_REPLICATED));

    // 8. Capability row derivation.
    CHECK(capability_row(false, true, true, true, true, "", true, KILN_WORLD_WRITES_READY, "").state == KILN_CAP_UNAVAILABLE);
    CHECK(capability_row(true, false, true, true, true, "", true, KILN_WORLD_WRITES_READY, "").state == KILN_CAP_UNAVAILABLE);
    CHECK(capability_row(true, true, false, false, false, "", true, KILN_WORLD_WRITES_READY, "").state == KILN_CAP_UNAVAILABLE);
    CHECK(capability_row(true, true, true, false, false, "", false, KILN_WORLD_WRITES_PENDING, "").state == KILN_CAP_PENDING);
    CHECK(capability_row(true, true, true, true, false, "missing HideHelmet", true, KILN_WORLD_WRITES_READY, "").state == KILN_CAP_UNAVAILABLE);
    CHECK(capability_row(true, true, true, true, true, "", false, KILN_WORLD_WRITES_READY, "").state == KILN_CAP_PENDING);
    CHECK(capability_row(true, true, true, true, true, "", true, KILN_WORLD_WRITES_PENDING, "").state == KILN_CAP_PENDING);
    CHECK(capability_row(true, true, true, true, true, "", true, KILN_WORLD_WRITES_OVER_LIMIT, "full").state == KILN_CAP_UNAVAILABLE);
    CHECK(capability_row(true, true, true, true, true, "", true, KILN_WORLD_WRITES_READY, "").state == KILN_CAP_AVAILABLE);

    std::printf("gear_visibility_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
