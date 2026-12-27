// SPDX-License-Identifier: MIT
// Host unit test (ASan/UBSan + TSan) for explicitly-saved buff clone capture (gamedata_buff_capture.h,
// 0.2.0-dev.33.39): explicit-save decision rule (including registry-added empty Def.fields, clone-of-a-clone
// inheritance, and live edit withdrawal), filtered BuffTypeCollectionResource header layout and lookup,
// CaptureSwapState at CapturesDone -> Capture, placeholder/orphan exclusion, >16 saved Buff
// policy/capture agreement with gamedata_buff_slots.h, and concurrent TSan swap safety.
#include <algorithm>
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "../gamedata_buff_capture.h"
#include "../gamedata_buff_slots.h"

namespace {

int g_pass = 0, g_fail = 0;

void check(bool cond, const char* what) {
    if (cond) {
        ++g_pass;
    } else {
        ++g_fail;
        std::fprintf(stderr, "FAIL: %s\n", what);
    }
}

namespace bc = kc::gd::buff_capture;
namespace bs = kc::gd::buff_slots;
using json = nlohmann::json;

// Matches keen::BuffType (0xb8 bytes) + keen::BuffTypeCollectionResource (0x20 bytes).
constexpr uint32_t kBuffSize = 0xB8;
constexpr uint32_t kSavedOff = 0x4A;
constexpr uint32_t kSlotOff = 0x04;
constexpr uint32_t kHideUiOff = 0x31;
constexpr uint32_t kShowTagOff = 0x32;
constexpr uint32_t kSameGemOff = 0x33;
constexpr uint32_t kColorOff = 0x44;
constexpr uint32_t kHideDurOff = 0x48;

bs::Layout make_layout() {
    bs::Layout l{};
    l.container_size = 472;
    l.food_off = 0x00;
    l.buffs_off = 0x30;
    l.debuffs_off = 0xF0;
    l.rested_off = 0x1B0;
    l.terrain_off = 0x1BC;
    l.extended_food_off = 0x1D0;
    l.row_stride = 12;
    l.row_type_off = 4;
    l.row_cleansed_off = 8;
    l.window_count = 16;
    l.window_bytes = 192;
    l.buff_type_size = kBuffSize;
    l.bt_id_off = 0;
    l.bt_slot_off = kSlotOff;
    l.bt_hide_ui_off = kHideUiOff;
    l.bt_show_tag_off = kShowTagOff;
    l.bt_same_gem_off = kSameGemOff;
    l.bt_color_off = kColorOff;
    l.bt_hide_dur_off = kHideDurOff;
    l.bt_saved_off = kSavedOff;
    l.group_buff = 1;
    l.coll_entries_off = 0x00;
    l.coll_keys_off = 0x08;
    l.coll_values_off = 0x10;
    l.coll_buffs_off = 0x18;
    l.world_storage = 0x100;
    l.storage_kind = 0x10;
    return l;
}

struct Arena {
    alignas(64) std::vector<uint8_t> mem;
    size_t used = 0;
    explicit Arena(size_t cap) : mem(cap, 0) {}
    uint8_t* alloc(size_t n) {
        const size_t at = (used + 15) & ~size_t(15);
        if (at + n > mem.size()) return nullptr;
        used = at + n;
        std::memset(mem.data() + at, 0, n);
        return mem.data() + at;
    }
};

struct FakeBuffMirror {
    Arena arena{4u << 20};
    uint32_t game_n = 0;
    uint32_t cap = 0;
    uint8_t* array = nullptr;
    uintptr_t orig_coll = 0;
    std::vector<uint32_t> ids;

    void init(uint32_t n_game, uint32_t room) {
        game_n = n_game;
        cap = n_game + room;
        array = arena.alloc(size_t{cap} * kBuffSize);
        orig_coll = reinterpret_cast<uintptr_t>(arena.alloc(0x2000));
        ids.clear();
        for (uint32_t i = 0; i < n_game; ++i) {
            const uint32_t id = 0x10000001u + i;
            ids.push_back(id);
            write_record(i, id, /*slot=*/(i % 2 == 0) ? 1 : 2, /*saved=*/(i % 2 == 0));
        }
    }

    uint32_t add_clone(uint32_t id, uint8_t slot, bool saved) {
        const uint32_t idx = static_cast<uint32_t>(ids.size());
        ids.push_back(id);
        write_record(idx, id, slot, saved);
        return idx;
    }

    void write_record(uint32_t idx, uint32_t id, uint8_t slot, bool saved) {
        uint8_t* r = array + size_t{idx} * kBuffSize;
        std::memset(r, 0, kBuffSize);
        std::memcpy(r, &id, 4);
        r[kSlotOff] = slot;
        r[kSavedOff] = saved ? 1 : 0;
    }

    void set_saved(uint32_t idx, bool saved) {
        array[size_t{idx} * kBuffSize + kSavedOff] = saved ? 1 : 0;
    }

    bool get_saved(uint32_t idx) const {
        return array[size_t{idx} * kBuffSize + kSavedOff] != 0;
    }

    bc::CaptureHeaderLayout header_layout() const {
        return bc::CaptureHeaderLayout{0x20, 0x00, 0x08, 0x10, 0x18, 64, kBuffSize, 0, kSavedOff};
    }

    bool build_capture(const std::vector<uint32_t>& saveable_slots, uintptr_t* out_hdr, uint64_t* out_bytes = nullptr,
                       std::string* err = nullptr) {
        std::vector<uint8_t> flags(game_n);
        for (uint32_t i = 0; i < game_n; ++i) flags[i] = get_saved(i);
        return bc::build_filtered_header(
            header_layout(), flags, static_cast<uint32_t>(ids.size()), ids,
            saveable_slots, [&](size_t n) -> void* { return arena.alloc(n); }, out_hdr, out_bytes, err);
    }
};

kc::Slot make_slot(bool orig_saved, std::initializer_list<std::pair<KilnOwner, std::pair<uint64_t, uint8_t>>> layers,
                   bool foreign = false) {
    kc::Slot s{};
    s.n = 1;
    s.original[0] = orig_saved ? 1 : 0;
    s.current[0] = orig_saved ? 1 : 0;
    s.foreign = foreign;
    for (const auto& [owner, sv] : layers) {
        kc::Layer l{};
        l.owner = owner;
        l.seq = sv.first;
        l.bytes[0] = sv.second;
        s.layers.push_back(l);
        if (!(foreign && kc::is_registry_layer_seq(l.seq))) s.current[0] = sv.second;
    }
    return s;
}

void test_explicit_save_decision_rule() {
    constexpr KilnOwner kDefs = 10;
    constexpr KilnOwner kReg = 20;
    constexpr KilnOwner kPack = 30;
    constexpr KilnOwner kCode = 40;
    constexpr uint64_t kRegSeq = kc::kRegistrySeq + 1;
    constexpr uint64_t kStackSeq = kc::kStackSeq + 1;

    // 1. Key recognition (case-insensitive, matching TType::field).
    check(bc::is_saved_field_key("isSaved"), "key isSaved matches");
    check(bc::is_saved_field_key("issaved"), "key issaved matches");
    check(bc::is_saved_field_key("ISSAVED"), "key ISSAVED matches");
    check(!bc::is_saved_field_key("isSave"), "prefix isSave does not match");
    check(!bc::is_saved_field_key("despawnOnDeath"), "other key does not match");

    // 2. Def.fields parsing (explicit true, {"set": true}, numeric 1 vs false/reset/mul/garbage).
    check(bc::def_fields_sets_is_saved_true(json{{"isSaved", true}}), "Def.fields isSaved:true");
    check(bc::def_fields_sets_is_saved_true(json{{"issaved", true}}), "Def.fields case-insensitive issaved:true");
    check(bc::def_fields_sets_is_saved_true(json{{"isSaved", 1}}), "Def.fields isSaved:1");
    check(bc::def_fields_sets_is_saved_true(json{{"isSaved", {{"set", true}}}}), "Def.fields isSaved:{set:true}");
    check(!bc::def_fields_sets_is_saved_true(json{{"isSaved", false}}), "Def.fields isSaved:false is not true");
    check(!bc::def_fields_sets_is_saved_true(json{{"isSaved", 0}}), "Def.fields isSaved:0 is not true");
    check(!bc::def_fields_sets_is_saved_true(json{{"isSaved", {{"reset", true}}}}), "Def.fields isSaved:{reset:true} is not explicit");
    check(!bc::def_fields_sets_is_saved_true(json{{"isSaved", {{"mul", 1}}}}), "Def.fields isSaved:{mul:1} is not explicit");
    check(!bc::def_fields_sets_is_saved_true(json{{"isSaved", "yes"}}), "Def.fields invalid string is not explicit");
    check(!bc::def_fields_sets_is_saved_true(json::object()), "empty Def.fields is not explicit");

    // 3. Explicit true in Def.fields (unsaved base AND already-saved base) -> SAVED.
    {
        const auto fields = json{{"isSaved", true}};
        const auto slot_unsaved_base = make_slot(false, {{kDefs, {1, 1}}});
        const auto slot_saved_base = make_slot(true, {{kDefs, {1, 1}}});
        check(bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(fields),
                                  bc::slot_has_explicit_saved_layer(slot_unsaved_base, kDefs),
                                  slot_unsaved_base.current[0] != 0),
              "explicit isSaved:true on unsaved base saves");
        check(bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(fields),
                                  bc::slot_has_explicit_saved_layer(slot_saved_base, kDefs),
                                  slot_saved_base.current[0] != 0),
              "explicit isSaved:true on already-saved base saves");
    }

    // 4. Inherited true from game saved base (empty Def.fields, no non-defs layer) -> NOT saved.
    {
        const auto empty = json::object();
        const auto slot = make_slot(true, {});
        check(!bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(empty),
                                   bc::slot_has_explicit_saved_layer(slot, kDefs), slot.current[0] != 0),
              "inherited isSaved:true from game base stays unsaved");
    }

    // 5. Explicit false on a saved base -> NOT saved (and explicit true later overridden to false -> NOT saved).
    {
        const auto f_false = json{{"isSaved", false}};
        const auto s_false = make_slot(true, {{kDefs, {1, 0}}});
        check(!bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(f_false),
                                   bc::slot_has_explicit_saved_layer(s_false, kDefs), s_false.current[0] != 0),
              "explicit isSaved:false on saved base stays unsaved");

        const auto f_true = json{{"isSaved", true}};
        const auto s_overridden = make_slot(false, {{kDefs, {1, 1}}, {kCode, {2, 0}}});
        check(!bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(f_true),
                                   bc::slot_has_explicit_saved_layer(s_overridden, kDefs),
                                   s_overridden.current[0] != 0),
              "explicit isSaved:true overridden to false by later mod stays unsaved");
    }

    // 6. FROM-1PO #1: Registry-added clone (Def.fields == {}), value comes as registry_owner() layer.
    {
        const auto empty = json::object();
        // Registry add passed saved:true (even when base was already saved: store keeps the layer).
        const auto s_reg_saved = make_slot(true, {{kReg, {kRegSeq, 1}}});
        check(bc::slot_has_explicit_saved_layer(s_reg_saved, kDefs),
              "registry_owner layer counts as explicit even when equal to original");
        check(bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(empty),
                                  bc::slot_has_explicit_saved_layer(s_reg_saved, kDefs), s_reg_saved.current[0] != 0),
              "FROM-1PO #1: registry-added clone with saved:true layer saves");

        // Registry add did NOT pass saved (inherited from saved base -> no registry layer).
        const auto s_reg_inherited = make_slot(true, {});
        check(!bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(empty),
                                   bc::slot_has_explicit_saved_layer(s_reg_inherited, kDefs),
                                   s_reg_inherited.current[0] != 0),
              "FROM-1PO #1: registry-added clone without saved layer stays unsaved");

        // Foreign slot skips registry layers: skipped registry layer does not make an inherited clone save.
        const auto s_foreign = make_slot(true, {{kReg, {kRegSeq, 1}}, {kReg, {kStackSeq, 1}}}, /*foreign=*/true);
        check(!bc::slot_has_explicit_saved_layer(s_foreign, kDefs),
              "skipped registry layers on a foreign slot do not mark explicit");
    }

    // 7. FROM-1PO #2 & #3: Clone of a clone (apply_fields writes ancestor's isSaved:true under g_defs_owner).
    {
        // Parent set isSaved:true; child's own Def.fields is empty, so only g_defs_owner has a layer on child.
        const auto child_inherited_fields = json{{"defaultLifeTime", 120}};
        const auto s_child_inherited = make_slot(false, {{kDefs, {1, 1}}});
        check(!bc::slot_has_explicit_saved_layer(s_child_inherited, kDefs),
              "g_defs_owner layer alone is ignored by slot_has_explicit_saved_layer");
        check(!bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(child_inherited_fields),
                                   bc::slot_has_explicit_saved_layer(s_child_inherited, kDefs),
                                   s_child_inherited.current[0] != 0),
              "FROM-1PO #2: clone of an explicitly-saved clone without its own isSaved stays unsaved");

        // Child ALSO explicitly sets isSaved:true in its own Def.fields -> saves.
        const auto child_explicit_fields = json{{"isSaved", true}};
        check(bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(child_explicit_fields),
                                  bc::slot_has_explicit_saved_layer(s_child_inherited, kDefs),
                                  s_child_inherited.current[0] != 0),
              "FROM-1PO #3: clone of a clone that sets isSaved:true in its own Def.fields saves");
    }

    // 8. FROM-1PO #4: Live edit taken back while game runs (pack/code/registry layer added, then dropped).
    {
        const auto empty = json::object();
        // Inherited clone of saved base gets explicit layer from pack/code -> saves.
        auto s = make_slot(true, {{kPack, {5, 1}}});
        check(bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(empty),
                                  bc::slot_has_explicit_saved_layer(s, kDefs), s.current[0] != 0),
              "FROM-1PO #4: live pack/code layer setting isSaved:true makes inherited clone save");
        // Layer withdrawn (slot.layers now empty; original byte still 1) -> stops saving!
        s.layers.clear();
        check(!bc::clone_will_save(false, false, bc::def_fields_sets_is_saved_true(empty),
                                   bc::slot_has_explicit_saved_layer(s, kDefs), s.current[0] != 0),
              "FROM-1PO #4: withdrawing the live layer returns inherited clone to unsaved");
    }

    // 9. Placeholder and orphan are NEVER saved, even with explicit fields/layers and byte=1.
    {
        const auto f_true = json{{"isSaved", true}};
        const auto s = make_slot(true, {{kCode, {9, 1}}});
        check(!bc::clone_will_save(/*placeholder=*/true, false, bc::def_fields_sets_is_saved_true(f_true),
                                   bc::slot_has_explicit_saved_layer(s, kDefs), true),
              "placeholder clone never saves");
        check(!bc::clone_will_save(false, /*orphan=*/true, bc::def_fields_sets_is_saved_true(f_true),
                                   bc::slot_has_explicit_saved_layer(s, kDefs), true),
              "orphaned clone never saves");
    }

    // 10. Game buff edited in BOTH directions.
    check(bc::game_buff_will_save(true), "game buff with live isSaved=1 saves");
    check(!bc::game_buff_will_save(false), "game buff with live isSaved=0 does not save");
}

void test_filtered_header_and_game_buff_edits() {
    const auto layout = make_layout();
    const auto mem = bs::default_memory_ops();
    FakeBuffMirror m;
    m.init(/*n_game=*/16, /*room=*/64);

    // Game buffs: even indices (0,2,...,14) start saved=true; odd indices (1,3,...,15) start saved=false.
    // Edit game buff 0: true -> false; edit game buff 1: false -> true.
    m.set_saved(0, false);
    m.set_saved(1, true);

    // Add clones:
    //  slot 16: Debuff clone explicitly isSaved=true
    //  slot 17: Buff clone explicitly isSaved=true
    //  slot 18: Debuff clone inherited isSaved=true (byte in record is 1, excluded from saveable list!)
    //  slot 19: Buff clone explicit isSaved=false (excluded)
    //  slot 20: Placeholder clone (byte=0, excluded)
    constexpr uint32_t kDebuffExplicit = 0xCAFE0001u;
    constexpr uint32_t kBuffExplicit = 0xCAFE0002u;
    constexpr uint32_t kDebuffInherited = 0xCAFE0003u;
    constexpr uint32_t kBuffExplicitFalse = 0xCAFE0004u;
    constexpr uint32_t kPlaceholder = 0xCAFE0005u;
    constexpr uint32_t kUnknown = 0xDEAD9999u;

    const uint32_t s_deb_exp = m.add_clone(kDebuffExplicit, /*Debuff=*/2, true);
    const uint32_t s_buf_exp = m.add_clone(kBuffExplicit, /*Buff=*/1, true);
    (void)m.add_clone(kDebuffInherited, /*Debuff=*/2, true);
    (void)m.add_clone(kBuffExplicitFalse, /*Buff=*/1, false);
    (void)m.add_clone(kPlaceholder, /*Debuff=*/2, false);

    uintptr_t hdr = 0;
    uint64_t hdr_bytes = 0;
    std::string err;
    check(m.build_capture({s_deb_exp, s_buf_exp}, &hdr, &hdr_bytes, &err),
          "build_filtered_header succeeds for explicit clones");
    check(hdr != 0 && hdr_bytes > 0, "filtered capture header allocated");

    // Verify CaptureOne lookup (exact bit-for-bit model in capture_type_is_saved) on the filtered header:
    bool rd_err = false;
    check(!bs::capture_type_is_saved(hdr, m.ids[0], layout, mem, &rd_err) && !rd_err,
          "game buff edited true->false is NOT saved");
    check(bs::capture_type_is_saved(hdr, m.ids[1], layout, mem, &rd_err) && !rd_err,
          "game buff edited false->true IS saved");
    check(bs::capture_type_is_saved(hdr, m.ids[2], layout, mem, &rd_err) && !rd_err,
          "unedited game saved buff IS saved");
    check(!bs::capture_type_is_saved(hdr, m.ids[3], layout, mem, &rd_err) && !rd_err,
          "unedited game unsaved buff is NOT saved");
    check(bs::capture_type_is_saved(hdr, kDebuffExplicit, layout, mem, &rd_err) && !rd_err,
          "explicitly-saved Debuff clone IS saved in filtered header");
    check(bs::capture_type_is_saved(hdr, kBuffExplicit, layout, mem, &rd_err) && !rd_err,
          "explicitly-saved Buff clone IS saved in filtered header");
    check(!bs::capture_type_is_saved(hdr, kDebuffInherited, layout, mem, &rd_err) && !rd_err,
          "inherited-true Debuff clone is SKIPPED in filtered header even though record byte is 1");
    check(!bs::capture_type_is_saved(hdr, kBuffExplicitFalse, layout, mem, &rd_err) && !rd_err,
          "explicit-false Buff clone is SKIPPED in filtered header");
    check(!bs::capture_type_is_saved(hdr, kPlaceholder, layout, mem, &rd_err) && !rd_err,
          "placeholder clone is SKIPPED in filtered header");
    check(!bs::capture_type_is_saved(hdr, kUnknown, layout, mem, &rd_err) && !rd_err,
          "unknown buff id is SKIPPED in filtered header without error");

    // Later writes to BM.array cannot change an in-flight capture.
    m.set_saved(0, true);
    m.set_saved(1, false);
    check(!bs::capture_type_is_saved(hdr, m.ids[0], layout, mem) && bs::capture_type_is_saved(hdr, m.ids[1], layout, mem),
          "snapshot isolates an in-flight capture from subsequent edits");
    check(m.build_capture({s_deb_exp, s_buf_exp}, &hdr), "build fresh snapshot");
    check(bs::capture_type_is_saved(hdr, m.ids[0], layout, mem, &rd_err) && !rd_err,
          "game buff reverted false->true saves in the next snapshot");
    check(!bs::capture_type_is_saved(hdr, m.ids[1], layout, mem, &rd_err) && !rd_err,
          "game buff reverted true->false stops saving in the next snapshot");

    // Bad slot index (>= total or < game_n) is rejected cleanly.
    uintptr_t bad_hdr = 0;
    check(!m.build_capture({0}, &bad_hdr, nullptr, &err), "clone slot below game_n rejected");
    check(!m.build_capture({999}, &bad_hdr, nullptr, &err), "out-of-range clone slot rejected");
}

void test_swap_adapter_safety() {
    bc::CaptureSwapState swap;
    bc::CaptureSwapState::Pin pin;
    constexpr uintptr_t kOrig = 0x10000000ull;
    constexpr uintptr_t kHdr = 0x20000000ull;
    constexpr uintptr_t kOther = 0x30000000ull;

    // 1. Table not ready: R8 stays untouched.
    KilnRegisters regs{};
    regs.r8 = kOrig;
    regs.r12 = kOrig;
    swap.on_mid(&regs, pin);
    check(regs.r8 == kOrig && regs.r12 == kOrig && swap.swaps() == 0 && swap.passthrough() == 1,
          "table not ready keeps original R8 untouched");

    // 2. Zero saveable clones (orig known, hdr == 0): keeps original R8 untouched.
    swap.publish(kOrig, 0);
    regs.r8 = kOrig;
    swap.on_mid(&regs, pin);
    check(regs.r8 == kOrig && swap.swaps() == 0 && swap.passthrough() == 2,
          "zero saveable clones keeps original R8 untouched");

    // 3. Ready with active capture header: swaps R8 ONLY when R8 == orig, never touches R12.
    swap.publish(kOrig, kHdr);
    regs.r8 = kOrig;
    regs.r12 = kOrig;
    swap.on_mid(&regs, pin);
    check(regs.r8 == kHdr && regs.r12 == kOrig && swap.swaps() == 1,
          "active capture header swaps R8 to capture header while preserving R12");

    regs.r8 = kOrig;
    swap.on_mid(&regs, pin);
    check(regs.r8 == kOrig && pin.busy, "a nested capture cannot displace the outer table");
    pin.after(kHdr);

    // 4. Unexpected R8 pointer (does not match original resource): keeps R8 untouched!
    regs.r8 = kOther;
    regs.r12 = kOther;
    swap.on_mid(&regs, pin);
    check(regs.r8 == kOther && regs.r12 == kOther && swap.unexpected_r8() == 1,
          "unexpected R8 pointer is not swapped");

    // 5. Clear (world reset): returns to passthrough immediately.
    swap.clear();
    regs.r8 = kOrig;
    swap.on_mid(&regs, pin);
    check(regs.r8 == kOrig && swap.swaps() == 1, "clear returns immediately to passthrough");
}

void test_over_16_saved_buffs_with_buff_slots() {
    const auto layout = make_layout();
    const auto mem = bs::default_memory_ops();
    FakeBuffMirror m;
    m.init(/*n_game=*/10, /*room=*/64);  // 5 game saved Buffs at even indices 0,2,4,6,8

    // Build 10 inherited-true Buff clones (record byte = 1, NOT in capture header)
    // and 20 explicitly-saved Buff clones (record byte = 1, IN capture header).
    std::vector<uint32_t> inherited_ids;
    std::vector<uint32_t> explicit_ids;
    std::vector<uint32_t> saveable_slots;
    for (uint32_t i = 0; i < 10; ++i) {
        const uint32_t id = 0xA0000001u + i;
        m.add_clone(id, /*Buff=*/1, true);
        inherited_ids.push_back(id);
    }
    for (uint32_t i = 0; i < 20; ++i) {
        const uint32_t id = 0xB0000001u + i;
        saveable_slots.push_back(m.add_clone(id, /*Buff=*/1, true));
        explicit_ids.push_back(id);
    }

    uintptr_t capture_hdr = 0;
    std::string err;
    check(m.build_capture(saveable_slots, &capture_hdr, nullptr, &err),
          "filtered header built for >16 saved Buffs test");

    // PolicySnapshot uses the EXACT SAME effective saveability (game saved + explicit clones only = 25, NOT 35!).
    auto pol = std::make_shared<bs::PolicySnapshot>();
    pol->valid = true;
    pol->group_buff = 1;
    for (uint32_t i = 0; i < m.game_n; ++i) {
        bs::BuffMeta bm{};
        bm.type_id = m.ids[i];
        bm.slot = (i % 2 == 0) ? 1 : 2;
        bm.known = true;
        bm.is_saved = m.get_saved(i);
        pol->by_id[bm.type_id] = bm;
    }
    for (uint32_t id : inherited_ids) {
        bs::BuffMeta bm{};
        bm.type_id = id;
        bm.slot = 1;
        bm.known = true;
        bm.is_saved = false;  // inherited-only: NOT saved
        bm.hide_in_ui = true;
        pol->by_id[id] = bm;
    }
    for (uint32_t id : explicit_ids) {
        bs::BuffMeta bm{};
        bm.type_id = id;
        bm.slot = 1;
        bm.known = true;
        bm.is_saved = true;   // explicitly saved
        pol->by_id[id] = bm;
    }

    // Set up Manager with a single player holding all 35 Buff rows:
    //  Window (0..15): 10 inherited-true clones + 6 explicit clones
    //  Bank (0..18):   14 explicit clones + 5 game saved Buffs
    std::array<uint8_t, 512> fake_world{};
    std::array<uint8_t, 512> fake_container{};
    const uintptr_t world = reinterpret_cast<uintptr_t>(fake_world.data());
    const uintptr_t storage = world + static_cast<uintptr_t>(layout.world_storage);
    fake_world[static_cast<size_t>(layout.world_storage + layout.storage_kind)] = 0;
    const uintptr_t cont = reinterpret_cast<uintptr_t>(fake_container.data());

    bs::Manager mgr(layout, mem);
    mgr.set_active(true);
    mgr.set_policy(pol);
    mgr.begin_world(world, storage);

    bs::PlayerRecord pr{1, 0x101, 42, cont};
    mgr.sync_players(world, &pr, 1);

    // Populate 16 window rows directly in BuffContainer + 19 bank rows via FindSlot.
    auto* win = reinterpret_cast<bs::BuffRow*>(cont + static_cast<size_t>(layout.buffs_off));
    uint32_t ent = 500;
    for (uint32_t i = 0; i < 10; ++i) win[i] = bs::BuffRow{ent++, inherited_ids[i], 0};
    for (uint32_t i = 0; i < 6; ++i) win[10 + i] = bs::BuffRow{ent++, explicit_ids[i], 0};

    std::array<uint8_t, kBuffSize> bt{};
    bt[kSlotOff] = 1;
    auto push_bank = [&](uint32_t id) {
        std::memcpy(bt.data(), &id, 4);
        const auto o = mgr.on_find_slot(storage, /*target_entity=*/1, cont, reinterpret_cast<uintptr_t>(bt.data()),
                                        /*has_forced=*/false, 0, /*read_only=*/false, 0x1000, 1);
        check(o.action == bs::LookupAction::Handled && o.result.status == bs::kFindSlotOk && o.result.slot != nullptr,
              "bank slot allocated for >16 saved Buffs test");
        if (o.result.slot) {
            o.result.slot->entity = ent++;
            o.result.slot->type = id;
            o.result.slot->state = 0;
        }
    };
    for (uint32_t i = 6; i < 20; ++i) push_bank(explicit_ids[i]);
    for (uint32_t i = 0; i < m.game_n; i += 2) push_bank(m.ids[i]);

    // Check KilnBuffRoomBudget.saved agrees with effective saveability (25, NOT 35!).
    KilnBuffRoomBudget budget{};
    budget.size = sizeof budget;
    check(mgr.service_budget(1, cont, true, true, &budget) == KILN_OK, "service_budget ok");
    check(budget.used == 35 && budget.saved == 25 && budget.saved_over == 9,
          "budget counts 25 effectively-saved Buffs (20 explicit + 5 game) and ignores 10 inherited-true clones");

    // Now run on_capture_buffs using the filtered capture_hdr (just as CapturesDone -> BuffCaptureCall provides):
    const auto cap = mgr.on_capture_buffs(world, 1, cont, cont + static_cast<uintptr_t>(layout.buffs_off),
                                          capture_hdr, /*food_status=*/0, /*caller_rsp=*/0x2000, /*caller_tid=*/1,
                                          /*entity_ref=*/0xABCD);
    check(cap.redirect && cap.scratch_ptr != nullptr, "on_capture_buffs redirects to scratch");
    check(cap.saved_total == 25 && cap.saved_over == 9,
          "on_capture_buffs reports 25 saved total and 9 saved_over with filtered capture header");

    // Verify all 16 scratch slots are saveable (6 window explicit + 10 bank explicit/game), 0 inherited-true!
    uint32_t captured_explicit_or_game = 0, captured_inherited = 0;
    for (uint32_t i = 0; i < bs::kWindow; ++i) {
        const uint32_t tid = cap.scratch_ptr ? cap.scratch_ptr[i].type : 0;
        if (!tid) continue;
        if (std::find(inherited_ids.begin(), inherited_ids.end(), tid) != inherited_ids.end()) ++captured_inherited;
        else if (bs::capture_type_is_saved(capture_hdr, tid, layout, mem)) ++captured_explicit_or_game;
    }
    check(captured_explicit_or_game == 16 && captured_inherited == 0,
          "capture scratch holds exactly 16 saveable Buffs (explicit + game) and 0 inherited-true clones");
    mgr.on_capture_after(world, 1, 0xABCD);
}

void test_concurrent_swap_tsan() {
    const auto layout = make_layout();
    const auto mem = bs::default_memory_ops();
    FakeBuffMirror m;
    m.init(/*n_game=*/8, /*room=*/16);
    const uint32_t s1 = m.add_clone(0xCAFE1001u, 2, true);
    const uint32_t s2 = m.add_clone(0xCAFE1002u, 1, true);
    uintptr_t h1 = 0, h2 = 0;
    check(m.build_capture({s1}, &h1) && m.build_capture({s1, s2}, &h2), "tsan headers built");

    bc::CaptureSwapState swap;
    swap.publish(m.orig_coll, h1);

    std::atomic<bool> stop{false};
    std::atomic<int> started{0};
    std::atomic<uint64_t> bad{0};
    auto reader = [&] {
        bc::CaptureSwapState::Pin pin;
        started.fetch_add(1, std::memory_order_release);
        uint64_t iters = 0;
        while (!stop.load(std::memory_order_acquire) || iters < 500) {
            ++iters;
            KilnRegisters regs{};
            regs.r8 = m.orig_coll;
            regs.r12 = m.orig_coll;
            swap.on_mid(&regs, pin);
            pin.after(regs.r8);
            if (regs.r12 != m.orig_coll) bad.fetch_add(1, std::memory_order_relaxed);
            if (regs.r8 != m.orig_coll && regs.r8 != h1 && regs.r8 != h2) bad.fetch_add(1, std::memory_order_relaxed);
            if (regs.r8 == h1 || regs.r8 == h2) {
                bool err = false;
                if (!bs::capture_type_is_saved(regs.r8, 0xCAFE1001u, layout, mem, &err) || err)
                    bad.fetch_add(1, std::memory_order_relaxed);
            }
        }
    };

    std::thread t1(reader), t2(reader);
    while (started.load(std::memory_order_acquire) < 2) std::this_thread::yield();
    for (int i = 0; i < 10000; ++i) {
        if (i % 3 == 0) swap.publish(m.orig_coll, h1);
        else if (i % 3 == 1) swap.publish(m.orig_coll, h2);
        else swap.publish(m.orig_coll + 1, h2 + 1);  // a mismatched pair would leak a third address
    }
    swap.publish(m.orig_coll, h2);
    stop.store(true, std::memory_order_release);
    t1.join();
    t2.join();
    check(bad.load() == 0 && swap.swaps() > 0, "concurrent CaptureSwapState publish + read is race-free");
}

}  // namespace

int main() {
    test_explicit_save_decision_rule();
    test_filtered_header_and_game_buff_edits();
    test_swap_adapter_safety();
    test_over_16_saved_buffs_with_buff_slots();
    test_concurrent_swap_tsan();
    std::printf("gamedata_buff_capture_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
