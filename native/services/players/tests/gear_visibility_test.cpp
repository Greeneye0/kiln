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
static_assert(offsetof(KilnPlayerStateApi, release_gear_visibility) == offsetof(KilnPlayerStateApi, set_gear_visibility) + sizeof(void*));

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

    // 9. The hold on the player's own Hide settings (PlayerInput.fromClientSettings.flags, PlayerSettingFlags 6..10).
    static_assert(KILN_GEAR_FLAG_HELD == (1u << 6) && KILN_GEAR_FLAG_HELD > KILN_GEAR_FLAG_READ);
    SettingsLayout sl{};
    // Server 27235125: PlayerInput 1480 B, fromClientSettings at 1460 (16 B), flags at +4 (2 B), Hide* bits 6..10.
    CHECK(validate_settings_layout(1480, 1460, 16, 4, 2, {6, 7, 8, 9, 10}, &sl, &why));
    CHECK(sl.valid && sl.input_size == 1480 && sl.flags_offset == 1464 && why.empty());
    SettingsLayout sbad{};
    CHECK(!validate_settings_layout(0, 1460, 16, 4, 2, {6, 7, 8, 9, 10}, &sbad, &why) && !sbad.valid && !why.empty());
    CHECK(!validate_settings_layout(1480, 1472, 16, 4, 2, {6, 7, 8, 9, 10}, &sbad, &why) && !sbad.valid);   // settings run past PlayerInput
    CHECK(!validate_settings_layout(1480, 1460, 0, 4, 2, {6, 7, 8, 9, 10}, &sbad, &why) && !sbad.valid);    // no settings struct
    CHECK(!validate_settings_layout(1480, 1460, 16, 4, 4, {6, 7, 8, 9, 10}, &sbad, &why) && !sbad.valid);   // flags is not 16 bits
    CHECK(!validate_settings_layout(1480, 1460, 16, 15, 2, {6, 7, 8, 9, 10}, &sbad, &why) && !sbad.valid);  // flags run past the struct
    CHECK(!validate_settings_layout(1480, 1460, 16, 4, 2, {-1, 7, 8, 9, 10}, &sbad, &why) && !sbad.valid);  // a name is missing
    CHECK(!validate_settings_layout(1480, 1460, 16, 4, 2, {6, 7, 16, 9, 10}, &sbad, &why) && !sbad.valid);  // outside 16 bits
    CHECK(!validate_settings_layout(1480, 1460, 16, 4, 2, {6, 7, 8, 7, 10}, &sbad, &why) && !sbad.valid);   // two share a bit

    // Every other setting bit stays as the client sent it: a client with sticky aim, auto loot and quick updraft on.
    const uint16_t client = static_cast<uint16_t>((1u << 0) | (1u << 5) | (1u << 11) | (1u << 12) | (1u << 13) | (1u << 14));
    CHECK(extract_settings_hidden(sl, client) == 0u);
    uint16_t raw = client;
    SettingsHold hold{};
    const KilnPlayerInputSession live{10, 500, 1, 0x40, 0x9001, 0};
    merge_hold(hold, live, KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES, KILN_GEAR_SLOT_HELMET);
    CHECK(hold.mask == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES) && hold.hidden == KILN_GEAR_SLOT_HELMET);
    CHECK(hold_apply(sl, hold, &raw));
    CHECK((raw & ~((1u << 6) | (1u << 10))) == client);                  // nothing but the held bits moved
    CHECK(extract_settings_hidden(sl, raw) == KILN_GEAR_SLOT_HELMET);    // helmet hidden, gloves shown
    CHECK(!hold_apply(sl, hold, &raw));                                   // held already: nothing to write
    // The client now has gloves hidden and helmet shown in its own menu: the hold still wins, for those two slots only.
    raw = static_cast<uint16_t>(client | (1u << 10) | (1u << 8));
    CHECK(hold_apply(sl, hold, &raw));
    CHECK(extract_settings_hidden(sl, raw) == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_LOWER_BODY));
    // A later request replaces its slot's earlier one and adds to the rest; a hold of another connection is replaced.
    merge_hold(hold, live, KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_FEET, KILN_GEAR_SLOT_FEET);
    CHECK(hold.mask == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES | KILN_GEAR_SLOT_FEET));
    CHECK(hold.hidden == KILN_GEAR_SLOT_FEET);
    const KilnPlayerInputSession other{10, 800, 1, 0x80, 0x9002, 0};
    merge_hold(hold, other, KILN_GEAR_SLOT_UPPER_BODY, KILN_GEAR_SLOT_UPPER_BODY);
    CHECK(hold.mask == KILN_GEAR_SLOT_UPPER_BODY && hold.hidden == KILN_GEAR_SLOT_UPPER_BODY && same_session(hold.session, other));
    // Nothing held, a build without the layout, or no word: nothing is written.
    uint16_t untouched = 0x5A5A;
    CHECK(!hold_apply(sl, SettingsHold{}, &untouched) && untouched == 0x5A5A);
    CHECK(!hold_apply(SettingsLayout{}, hold, &untouched) && untouched == 0x5A5A);
    CHECK(!hold_apply(sl, hold, nullptr));
    CHECK(hold_empty(SettingsHold{}) && !hold_empty(hold));
    // A renumbered build still maps by name (kiln.types), and keeps the other bits.
    SettingsLayout moved_sl{};
    CHECK(validate_settings_layout(1500, 1480, 16, 6, 2, {15, 0, 3, 9, 4}, &moved_sl, &why) && moved_sl.flags_offset == 1486);
    uint16_t m = 0;
    SettingsHold all{};
    merge_hold(all, live, KILN_GEAR_SLOT_ALL, KILN_GEAR_SLOT_ALL);
    CHECK(hold_apply(moved_sl, all, &m) && m == ((1u << 15) | 1u | (1u << 3) | (1u << 9) | (1u << 4)));
    CHECK(extract_settings_hidden(moved_sl, m) == KILN_GEAR_SLOT_ALL);

    // Each held slot remembers the request that holds it: a failed request takes back only what it still holds, and a
    // release (job 0) hands back every named slot. An emptied hold is reset.
    SettingsHold jobs{};
    merge_hold(jobs, live, KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES, KILN_GEAR_SLOT_HELMET, 1);
    merge_hold(jobs, live, KILN_GEAR_SLOT_GLOVES | KILN_GEAR_SLOT_FEET, KILN_GEAR_SLOT_ALL, 2);
    CHECK(jobs.mask == (KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES | KILN_GEAR_SLOT_FEET));
    CHECK(release_hold(jobs, KILN_GEAR_SLOT_HELMET | KILN_GEAR_SLOT_GLOVES, 1) == KILN_GEAR_SLOT_HELMET);
    CHECK(jobs.mask == (KILN_GEAR_SLOT_GLOVES | KILN_GEAR_SLOT_FEET) && jobs.hidden == (KILN_GEAR_SLOT_GLOVES | KILN_GEAR_SLOT_FEET));
    CHECK(release_hold(jobs, KILN_GEAR_SLOT_HELMET, 1) == 0u);          // nothing of request 1 is left
    CHECK(release_hold(jobs, KILN_GEAR_SLOT_FEET, 0) == KILN_GEAR_SLOT_FEET);
    CHECK(jobs.mask == KILN_GEAR_SLOT_GLOVES && jobs.hidden == KILN_GEAR_SLOT_GLOVES && same_session(jobs.session, live));
    CHECK(release_hold(jobs, KILN_GEAR_SLOT_ALL, 2) == KILN_GEAR_SLOT_GLOVES);
    CHECK(hold_empty(jobs) && jobs.session.world_session == 0);         // reset: no connection kept for an empty hold
    CHECK(release_hold(jobs, KILN_GEAR_SLOT_ALL, 0) == 0u && hold_empty(jobs));
    uint16_t after_release = client;
    CHECK(!hold_apply(sl, jobs, &after_release) && after_release == client);  // the client's own bits pass untouched

    std::printf("gear_visibility_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
