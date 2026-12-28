// SPDX-License-Identifier: MIT
// gate: binder definitions (128-row player Buff room: verifies sigdb+reflection layout and original hook bytes, installs mid hooks, builds policy snapshots, syncs live players, publishes kiln.internal.buff_room v1)
// gate: raw-function mid2_checked hooks on verified BuffContainer/BuffType sites and symbol lookups for their addresses and branch targets
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_set>
#include <vector>

#include "game_functions/characters.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "gamedata.h"
#include "gamedata_buff_slots.h"
#include "gamedata_template_room.h"
#include "kiln_game_enum.hpp"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_players.h"

namespace kc::gd::buff_slots {
namespace {

namespace gf = kiln::gate::functions;

constexpr char kCapRow[] = "gamedata.expanded_buff_slots";
constexpr char kFeature[] = "gamedata.buff_slots_layout";

struct RuntimeState {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
    const KilnHooksApi* hooks = nullptr;

    Layout layout{};
    HookSites sites{};
    uint32_t buff_container_hash = 0;
    int64_t record_stride = 0;

    Manager* manager = nullptr;      // lives for the process once layout verifies
    MidAdapter* adapter = nullptr;   // lives for the process once layout verifies

    std::vector<KilnHandle> installed_hooks;
    gf::Subscription capture_after_sub;
    bool armed = false;
    bool service_registered = false;
    bool warned_off = false;

    std::atomic<bool> policy_dirty{true};       // a world came or went: everything is read again at once
    std::atomic<bool> content_changed{false};   // the game's records changed in a way the revisions below do not count
    uint64_t clone_changes = UINT64_MAX, defs_revision = UINT64_MAX, keys_revision = UINT64_MAX;
    uint64_t policy_retry = 0;
    KeyScan key_scan;
    PolicyKeys keys;

    std::mutex status_mu;
    uint32_t reason = KILN_BUFF_ROOM_REASON_NOT_READY;
    std::string detail = "waiting for boot verification";
};

RuntimeState& rt() {
    static auto* s = new RuntimeState;  // outlives static destruction while hooks may still exist
    return *s;
}

KilnStr ks(const char* s) { return {s, std::strlen(s)}; }

// Single raw symbol lookup helper (keeps tools/gate/functions_raw.tsv ceiling at symbol_lookup 1).
bool resolve_sym(const KilnApi* api, const char* name, uintptr_t* out) {
    if (!api || !api->symbol || !out) return false;
    *out = 0;
    return api->symbol(ks(name), out) == KILN_OK && *out != 0;
}

bool resolve_const(const KilnApi* api, const char* name, int64_t* out) {
    if (!api || !api->constant || !out) return false;
    return api->constant(ks(name), out) == KILN_OK;
}

void report_cap(const KilnApi* api, KilnOwner owner, uint32_t cap_reason, const std::string& text) {
    if (!api || !api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report) return;
    caps->report(owner, ks(kCapRow), cap_reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 cap_reason, KilnStr{text.data(), text.size()});
}

void set_status(uint32_t room_reason, uint32_t cap_reason, const std::string& text, bool warn_once = false) {
    RuntimeState& s = rt();
    bool log_warn = false;
    {
        std::lock_guard lock(s.status_mu);
        s.reason = room_reason;
        s.detail = text;
        if (warn_once && !s.warned_off) {
            s.warned_off = true;
            log_warn = true;
        }
    }
    if (s.manager) s.manager->set_active(room_reason == KILN_BUFF_ROOM_REASON_NONE, room_reason);
    report_cap(s.api, s.owner, cap_reason, text);
    if (log_warn) LOGW("gamedata: expanded_buff_slots off (%s), keeping 16 Buff slots per player", text.c_str());
}

// ---- AdapterEnv callbacks -----------------------------------------------------------------------------------------
uintptr_t env_job_storage(uintptr_t job, void*) {
    if (!job || !gf::items::jobStorage::is_resolved()) return 0;
    const auto r = gf::items::jobStorage::call(rt().owner, reinterpret_cast<void*>(job));
    return (r.ok() && r.value) ? reinterpret_cast<uintptr_t>(r.value) : 0;
}

uint32_t env_current_entity(uintptr_t program_ctx, void*) {
    if (!program_ctx || !gf::world::currentEntityId::is_resolved()) return 0;
    uint32_t id = 0;
    const auto r = gf::world::currentEntityId::call(rt().owner, reinterpret_cast<void*>(program_ctx), &id);
    return r.ok() ? id : 0;
}

uint32_t env_current_tid(void*) { return static_cast<uint32_t>(GetCurrentThreadId()); }

// ---- SEH-guarded mid-hook trampolines (first 8 sites) -------------------------------------------------------------
void KILN_CALL hk_apply_find_call(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_apply_find_call(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_can_use_find_call(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_can_use_find_call(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_remove_mid(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_remove_mid(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_update_exit(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_update_exit(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_applied_event(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_applied_event(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_has_mid(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_has_mid(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_lock_mid(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_lock_mid(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_attempt_mid(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_attempt_mid(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void KILN_CALL hk_capture_mid(KilnRegisters* regs, void*) {
    MidAdapter* a = rt().adapter;
    if (!a) return;
    __try {
        a->on_capture_mid(regs);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

void on_capture_after_event(gf::characters::capture::AfterEvent& ev) {
    RuntimeState& s = rt();
    if (!s.manager || !ev.entityRef) return;
    const uintptr_t ref = reinterpret_cast<uintptr_t>(ev.entityRef);
    uint32_t entity = 0;
    uintptr_t world = 0;
    const auto mem = default_memory_ops();
    // kiln-game-value: sigdb gamedata/BuffCaptureOne (EntityRef: entity id at +0, world at +8)
    if (!mem.read(ref, &entity, sizeof entity, mem.user) || !mem.read(ref + 8u, &world, sizeof world, mem.user)) return;
    s.manager->on_capture_after(world, entity, ref);
}

// ---- Layout + reflection + original-code verification -------------------------------------------------------------
const KilnType* strip_typedefs(const KilnTypesApi* t, const KilnType* ty, KilnTypeInfo* out_info) {
    if (!t || !ty || !out_info) return nullptr;
    for (int i = 0; ty && i < 8; ++i) {
        *out_info = KilnTypeInfo{};
        out_info->size = sizeof *out_info;
        if (t->type_info(ty, out_info) != KILN_OK) return nullptr;
        if (out_info->kind != KILN_TYPE_TYPEDEF) return ty;
        ty = out_info->inner;
    }
    return nullptr;
}

bool struct_field_info(const KilnTypesApi* t, const KilnType* st, std::string_view name, int64_t* off_out,
                       const KilnType** type_out = nullptr) {
    if (!t || !st || !t->type_field) return false;
    KilnTypeInfo ti{};
    st = strip_typedefs(t, st, &ti);
    if (!st || ti.kind != KILN_TYPE_STRUCT) return false;
    for (uint32_t i = 0; i < ti.field_count; ++i) {
        KilnTypeField f{};
        if (t->type_field(st, i, &f) == KILN_OK && f.name.ptr && f.name.len == name.size() &&
            std::memcmp(f.name.ptr, name.data(), name.size()) == 0) {
            if (off_out) *off_out = static_cast<int64_t>(f.offset);
            if (type_out) *type_out = f.type;
            return true;
        }
    }
    return false;
}

bool read_layout_and_sites(const KilnApi* api, Layout* l, HookSites* s, uintptr_t* find_slot_out, uint32_t* hash_out,
                           bool* missing_types_svc, std::string* why) {
    *missing_types_svc = false;
    if (!api || !api->feature || !api->feature(ks(kFeature))) {
        *why = "sigdb feature gamedata.buff_slots_layout did not resolve on this game build";
        return false;
    }

    int64_t miss = -1, off_plus_type = -1, off_plus_cleansed = -1, debuffs_type_off = -1;
    int64_t sig_bt_size = -1, sig_bt_slot = -1, sig_bt_saved = -1, sig_coll_buffs = -1;
    int64_t canuse_frame = -1;

    const bool got_consts =
        resolve_const(api, "world.storage", &l->world_storage) &&
        resolve_const(api, "storage.kind", &l->storage_kind) &&
        resolve_const(api, "gamedata/buffs.miss", &miss) &&
        resolve_const(api, "gamedata/buffs.bt_slot_off", &sig_bt_slot) &&
        resolve_const(api, "gamedata/buffs.off", &l->buffs_off) &&
        resolve_const(api, "gamedata/buffs.debuffs_off", &l->debuffs_off) &&
        resolve_const(api, "gamedata/buffs.rested_off", &l->rested_off) &&
        resolve_const(api, "gamedata/buffs.terrain_off", &l->terrain_off) &&
        resolve_const(api, "gamedata/buffs.extended_food_off", &l->extended_food_off) &&
        resolve_const(api, "gamedata/buffs.count", &l->window_count) &&
        resolve_const(api, "gamedata/buffs.window_bytes", &l->window_bytes) &&
        resolve_const(api, "gamedata/buffs.stride", &l->row_stride) &&
        resolve_const(api, "gamedata/buffs.type_off", &l->row_type_off) &&
        resolve_const(api, "gamedata/buffs.cleansed_off", &l->row_cleansed_off) &&
        resolve_const(api, "gamedata/buffs.off_plus_type", &off_plus_type) &&
        resolve_const(api, "gamedata/buffs.off_plus_cleansed", &off_plus_cleansed) &&
        resolve_const(api, "gamedata/buffs.debuffs_type_off", &debuffs_type_off) &&
        resolve_const(api, "gamedata/buffs.coll_buffs_off", &sig_coll_buffs) &&
        resolve_const(api, "gamedata/buffs.bt_size", &sig_bt_size) &&
        resolve_const(api, "gamedata/buffs.bt_saved_off", &sig_bt_saved) &&
        resolve_const(api, "gamedata/buff_apply.ctx_off", &s->apply_ctx_off) &&
        resolve_const(api, "gamedata/buff_canuse.frame", &canuse_frame) &&
        resolve_const(api, "gamedata/buff_canuse.ctx_off", &s->canuse_ctx_off) &&
        resolve_const(api, "gamedata/buff_update.cont_off", &s->update_cont_off) &&
        resolve_const(api, "gamedata/buff_update.ctx_off", &s->update_ctx_off) &&
        resolve_const(api, "gamedata/buff_event.count_off", &s->event_count_off) &&
        resolve_const(api, "gamedata/buff_has.vm_ctx_off", &s->has_vm_ctx_off) &&
        resolve_const(api, "gamedata/buff_capture.cont_off", &s->capture_cont_off) &&
        resolve_const(api, "gamedata/buff_capture.status_off", &s->capture_status_off) &&
        resolve_const(api, "gamedata/buff_capture.reg_off", &s->capture_reg_off);
    if (!got_consts) {
        *why = "missing sigdb constant(s) for gamedata.buff_slots_layout";
        return false;
    }

    if (miss != static_cast<int64_t>(kFindSlotMiss) ||
        off_plus_type != l->buffs_off + l->row_type_off ||
        off_plus_cleansed != l->buffs_off + l->row_cleansed_off ||
        debuffs_type_off != l->debuffs_off + l->row_type_off) {
        *why = "sigdb BuffContainer arithmetic invariants disagree on this build";
        return false;
    }
    s->canuse_ret_off = canuse_frame + 8;  // kiln-game-value: sigdb gamedata/BuffCanUse (sub rsp, frame + push rdi)

    // Cross-check every reflected struct/field/enum against sigdb using kiln.types (static .rdata catalog, ready at on_ready).
    const KilnTypesApi* types = kiln::game_enum::types(api);
    if (!types || !types->type_field) {
        *missing_types_svc = true;
        *why = "kiln.types is unavailable";
        return false;
    }

    KilnTypeInfo ti_cont{}, ti_inst{}, ti_bt{}, ti_coll{};
    const KilnType* t_cont = strip_typedefs(types, types->type_by_name(ks("keen::ecs::BuffContainer")), &ti_cont);
    const KilnType* t_inst = strip_typedefs(types, types->type_by_name(ks("keen::ecs::BuffInstance")), &ti_inst);
    const KilnType* t_bt = strip_typedefs(types, types->type_by_name(ks("keen::BuffType")), &ti_bt);
    const KilnType* t_coll = strip_typedefs(types, types->type_by_name(ks("keen::BuffTypeCollectionResource")), &ti_coll);
    if (!t_cont || ti_cont.kind != KILN_TYPE_STRUCT || !ti_cont.hash ||
        !t_inst || ti_inst.kind != KILN_TYPE_STRUCT ||
        !t_bt || ti_bt.kind != KILN_TYPE_STRUCT ||
        !t_coll || ti_coll.kind != KILN_TYPE_STRUCT) {
        *why = "required Buff reflection types are absent from kiln.types on this build";
        return false;
    }

    int64_t f_food = -1, f_buffs = -1, f_debuffs = -1, f_rested = -1, f_terrain = -1, f_ext_food = -1;
    int64_t f_ent = -1, f_type = -1, f_clean = -1;
    if (!struct_field_info(types, t_cont, "foodBuffs", &f_food) ||
        !struct_field_info(types, t_cont, "genericBuffs", &f_buffs) ||
        !struct_field_info(types, t_cont, "genericDebuffs", &f_debuffs) ||
        !struct_field_info(types, t_cont, "restedBuff", &f_rested) ||
        !struct_field_info(types, t_cont, "terrainDebuff", &f_terrain) ||
        !struct_field_info(types, t_cont, "extendedFoodBuffSlots", &f_ext_food) ||
        !struct_field_info(types, t_inst, "buffEntityId", &f_ent) ||
        !struct_field_info(types, t_inst, "typeId", &f_type) ||
        !struct_field_info(types, t_inst, "cleansed", &f_clean)) {
        *why = "required BuffContainer/BuffInstance reflection fields are absent";
        return false;
    }
    l->container_size = ti_cont.type_size;
    l->food_off = f_food;
    if (f_buffs != l->buffs_off || f_debuffs != l->debuffs_off ||
        f_rested != l->rested_off || f_terrain != l->terrain_off ||
        f_ext_food != l->extended_food_off || static_cast<int64_t>(ti_inst.type_size) != l->row_stride ||
        f_ent != 0 || f_type != l->row_type_off || f_clean != l->row_cleansed_off) {
        *why = "reflected BuffContainer/BuffInstance offsets disagree with sigdb";
        return false;
    }

    if (!struct_field_info(types, t_bt, "buffTypeId", &l->bt_id_off) ||
        !struct_field_info(types, t_bt, "slot", &l->bt_slot_off) ||
        !struct_field_info(types, t_bt, "hideInUi", &l->bt_hide_ui_off) ||
        !struct_field_info(types, t_bt, "showAsTag", &l->bt_show_tag_off) ||
        !struct_field_info(types, t_bt, "requiresSameGemForDisplay", &l->bt_same_gem_off) ||
        !struct_field_info(types, t_bt, "color", &l->bt_color_off) ||
        !struct_field_info(types, t_bt, "hideDurationInUi", &l->bt_hide_dur_off) ||
        !struct_field_info(types, t_bt, "isSaved", &l->bt_saved_off)) {
        *why = "required keen::BuffType reflection fields are absent";
        return false;
    }
    l->buff_type_size = ti_bt.type_size;
    if (l->buff_type_size != sig_bt_size || l->bt_slot_off != sig_bt_slot || l->bt_saved_off != sig_bt_saved) {
        *why = "reflected keen::BuffType layout disagrees with sigdb";
        return false;
    }
    l->group_buff = kiln::game_enum::value(types, "keen::BuffSlotType", "Buff");
    if (l->group_buff < 0) {
        *why = "keen::BuffSlotType::Buff enum value not found in kiln.types";
        return false;
    }

    int64_t f_map = -1, f_cbuffs = -1, f_entries = -1, f_keys = -1, f_values = -1;
    const KilnType* t_map = nullptr;
    if (!struct_field_info(types, t_coll, "buffMap", &f_map, &t_map) ||
        !struct_field_info(types, t_coll, "buffs", &f_cbuffs) ||
        !struct_field_info(types, t_map, "entries", &f_entries) ||
        !struct_field_info(types, t_map, "keys", &f_keys) ||
        !struct_field_info(types, t_map, "values", &f_values)) {
        *why = "required keen::BuffTypeCollectionResource fields are absent";
        return false;
    }
    l->coll_entries_off = f_map + f_entries;
    l->coll_keys_off = f_map + f_keys;
    l->coll_values_off = f_map + f_values;
    l->coll_buffs_off = f_cbuffs;
    if (l->coll_buffs_off != sig_coll_buffs) {
        *why = "reflected BuffTypeCollectionResource.buffs offset disagrees with sigdb";
        return false;
    }

    if (!l->valid()) {
        *why = "BuffContainer/BuffType layout failed invariant check";
        return false;
    }

    uintptr_t call_a = 0, call_b = 0;
    const bool got_syms =
        resolve_sym(api, "gamedata/BuffFindSlot", find_slot_out) &&
        resolve_sym(api, "gamedata/BuffApplyFindCall", &s->apply_find_call) &&
        resolve_sym(api, "gamedata/BuffCanUseFindCall", &s->canuse_find_call) &&
        resolve_sym(api, "gamedata/BuffCanUseCallA", &call_a) &&
        resolve_sym(api, "gamedata/BuffCanUseCallB", &call_b) &&
        resolve_sym(api, "gamedata/BuffRemoveMid", &s->remove_mid) &&
        resolve_sym(api, "gamedata/BuffUpdateExit", &s->update_exit) &&
        resolve_sym(api, "gamedata/BuffUpdateBody", &s->update_body) &&
        resolve_sym(api, "gamedata/BuffAppliedEvent", &s->applied_event) &&
        resolve_sym(api, "gamedata/BuffHasMid", &s->has_mid) &&
        resolve_sym(api, "gamedata/BuffHasHit", &s->has_hit) &&
        resolve_sym(api, "gamedata/BuffLockMid", &s->lock_mid) &&
        resolve_sym(api, "gamedata/BuffLockHit", &s->lock_hit) &&
        resolve_sym(api, "gamedata/BuffAttemptMid", &s->attempt_mid) &&
        resolve_sym(api, "gamedata/BuffAttemptHit", &s->attempt_hit) &&
        resolve_sym(api, "gamedata/BuffCaptureMid", &s->capture_mid);
    if (!got_syms) {
        *why = "one or more Buff hook symbols did not resolve on this build";
        return false;
    }
    s->canuse_ret_a = call_a + 5u;  // kiln-game-value: sigdb gamedata/BuffCanUseCallA (5-byte CALL)
    s->canuse_ret_b = call_b + 5u;  // kiln-game-value: sigdb gamedata/BuffCanUseCallB (5-byte CALL)
    // kiln-game-value: sigdb rules/BuffConsumed. Both verified actor_apply_buff paths return from
    // the consuming ApplyBuffCore call 0x46 bytes after InventoryRemoveItems. Optional diagnostics.
    uintptr_t consumed = 0;
    if (resolve_sym(api, "rules/BuffConsumed", &consumed)) s->consume_ret = consumed + 0x46;  // kiln-game-value: sigdb rules/BuffConsumed, Apply returns at 77141 / 265591
    KilnBuildInfo build{};
    build.size = sizeof build;
    if (!api->build_info || api->build_info(&build) != KILN_OK || !s->valid_all(build)) {
        *why = "Buff hooks need a verified build, enabled hooks and all validated sites";
        return false;
    }

    *hash_out = ti_cont.hash;
    return true;
}

bool code_state_is(const KilnHooksApi* hooks, uintptr_t address, size_t size, uint32_t expected) {
    uint32_t st = KILN_CODE_UNKNOWN;
    uint64_t gen = 0;
    return hooks && hooks->code_state && hooks->code_state(address, size, &st, &gen) == KILN_OK && st == expected;
}

int32_t read_i32(const uint8_t* p) {
    int32_t v = 0;
    std::memcpy(&v, p, sizeof v);
    return v;
}

bool verify_call_site(const KilnHooksApi* hooks, uintptr_t site, uintptr_t target, const char* label,
                      std::string* why) {
    uint8_t code[5]{};
    // kiln-game-value: sigdb gamedata/BuffApplyFindCall (5-byte E8 CALL + 16-byte post-call window must be original)
    if (hooks->read_original(site, code, sizeof code) != KILN_OK || code[0] != 0xE8u) {
        *why = std::string(label) + ": original bytes are not a 5-byte CALL";
        return false;
    }
    // kiln-game-value: not a game value: x86-64 E8 rel32 displacement sits at byte +1 of a 5-byte CALL
    const uintptr_t dest = site + 5u + static_cast<intptr_t>(read_i32(code + 1));
    if (dest != target) {
        *why = std::string(label) + ": CALL target does not match gamedata/BuffFindSlot";
        return false;
    }
    if (!code_state_is(hooks, site, 21u, KILN_CODE_ORIGINAL)) {
        *why = std::string(label) + ": site or post-call instruction is not original code";
        return false;
    }
    return true;
}

bool verify_original_sites(const KilnHooksApi* hooks, const Layout& l, const HookSites& s, uintptr_t find_slot,
                           std::string* why) {
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, code_state) + sizeof(hooks->code_state) ||
        !hooks->read_original || !hooks->code_state || !hooks->mid2_checked || !hooks->revoke) {
        *why = "kiln.hooks lacks mid2_checked, read_original, code_state or revoke";
        return false;
    }
    if (!verify_call_site(hooks, s.apply_find_call, find_slot, "BuffApplyFindCall", why) ||
        !verify_call_site(hooks, s.canuse_find_call, find_slot, "BuffCanUseFindCall", why)) {
        return false;
    }

    // Hook 3: BuffRemoveMid (16B clean room: mov rax, r9; lea rcx, [r10+debuffs_type_off]; nop6)
    {
        uint8_t b[16]{};
        // kiln-game-value: sigdb gamedata/BuffRemoveMid
        if (hooks->read_original(s.remove_mid, b, sizeof b) != KILN_OK ||
            std::memcmp(b, "\x49\x8B\xC1\x49\x8D\x8A", 6) != 0 ||
            read_i32(b + 6) != l.debuffs_off + l.row_type_off ||
            std::memcmp(b + 10, "\x66\x0F\x1F\x44\x00\x00", 6) != 0 ||
            !code_state_is(hooks, s.remove_mid, sizeof b, KILN_CODE_ORIGINAL)) {
            *why = "BuffRemoveMid original bytes or code_state check failed";
            return false;
        }
    }

    // Hook 4: BuffUpdateExit (29B clean room + preceding JNE back to BuffUpdateBody)
    {
        uint8_t b[31]{};
        // kiln-game-value: sigdb gamedata/BuffUpdateExit
        if (hooks->read_original(s.update_exit - 2u, b, sizeof b) != KILN_OK || b[0] != 0x75u ||
            s.update_exit + static_cast<intptr_t>(static_cast<int8_t>(b[1])) != s.update_body ||
            std::memcmp(b + 2, "\x48\x8B\x74\x24", 4) != 0 || b[6] != static_cast<uint8_t>(s.update_cont_off) ||
            std::memcmp(b + 7, "\x45\x0A\xFD\x4C\x8B\x64\x24", 7) != 0 ||
            b[14] != static_cast<uint8_t>(s.update_ctx_off) ||
            std::memcmp(b + 15, "\x45\x32\xED\x48\x81\xC6", 6) != 0 || read_i32(b + 21) != l.debuffs_off ||
            std::memcmp(b + 25, "\x41\xBE", 2) != 0 || read_i32(b + 27) != l.window_count ||
            !code_state_is(hooks, s.update_exit, 29u, KILN_CODE_ORIGINAL)) {
            *why = "BuffUpdateExit original bytes or loop target check failed";
            return false;
        }
    }

    // Hook 5: BuffAppliedEvent (38B clean room: test edx, edx; je +0x49; sub edx, 1; je +0x39)
    {
        uint8_t b[9]{};
        // kiln-game-value: sigdb gamedata/BuffAppliedEvent
        if (hooks->read_original(s.applied_event, b, sizeof b) != KILN_OK ||
            std::memcmp(b, "\x85\xD2\x74\x49\x83\xEA\x01\x74\x39", 9) != 0 ||
            !code_state_is(hooks, s.applied_event, 38u, KILN_CODE_ORIGINAL)) {
            *why = "BuffAppliedEvent original bytes or code_state check failed";
            return false;
        }
    }

    // Hook 6: BuffHasMid (17B clean room: mov r8, rax; test rax, rax; je +0x70; xor edx, edx; lea rcx, [rax+debuffs_type_off])
    {
        uint8_t b[17]{};
        // kiln-game-value: sigdb gamedata/BuffHasMid
        if (hooks->read_original(s.has_mid, b, sizeof b) != KILN_OK ||
            std::memcmp(b, "\x4C\x8B\xC0\x48\x85\xC0\x74\x70\x33\xD2\x48\x8D\x88", 13) != 0 ||
            read_i32(b + 13) != l.debuffs_off + l.row_type_off ||
            !code_state_is(hooks, s.has_mid, sizeof b, KILN_CODE_ORIGINAL)) {
            *why = "BuffHasMid original bytes or code_state check failed";
            return false;
        }
    }

    // Hook 7: BuffLockMid (19B clean room: lea r9, [rdx+off]; lea r10, [r9+window_bytes]; mov rax, r9; cmp r9, r10; je)
    {
        uint8_t b[19]{};
        // kiln-game-value: sigdb gamedata/BuffLockMid
        if (hooks->read_original(s.lock_mid, b, sizeof b) != KILN_OK ||
            std::memcmp(b, "\x4C\x8D\x4A", 3) != 0 || b[3] != static_cast<uint8_t>(l.buffs_off) ||
            std::memcmp(b + 4, "\x4D\x8D\x91", 3) != 0 || read_i32(b + 7) != l.window_bytes ||
            std::memcmp(b + 11, "\x49\x8B\xC1\x4D\x3B\xCA\x74\x0F", 8) != 0 ||
            !code_state_is(hooks, s.lock_mid, sizeof b, KILN_CODE_ORIGINAL)) {
            *why = "BuffLockMid original bytes or code_state check failed";
            return false;
        }
    }

    // Hook 8: BuffAttemptMid (20B clean room: lea rcx, [rax+off]; lea r8, [rcx+window_bytes]; cmp rcx, r8; je; nop4)
    {
        uint8_t b[20]{};
        // kiln-game-value: sigdb gamedata/BuffAttemptMid
        if (hooks->read_original(s.attempt_mid, b, sizeof b) != KILN_OK ||
            std::memcmp(b, "\x48\x8D\x48", 3) != 0 || b[3] != static_cast<uint8_t>(l.buffs_off) ||
            std::memcmp(b + 4, "\x4C\x8D\x81", 3) != 0 || read_i32(b + 7) != l.window_bytes ||
            std::memcmp(b + 11, "\x49\x3B\xC8\x74\x16\x0F\x1F\x40\x00", 9) != 0 ||
            !code_state_is(hooks, s.attempt_mid, sizeof b, KILN_CODE_ORIGINAL)) {
            *why = "BuffAttemptMid original bytes or code_state check failed";
            return false;
        }
    }

    // Hook 9: BuffCaptureMid (18B clean room: lea r12, [r13+window_bytes]; cmp r13, r12; je; mov ecx, eax; nop4)
    {
        uint8_t b[18]{};
        // kiln-game-value: sigdb gamedata/BuffCaptureMid
        if (hooks->read_original(s.capture_mid, b, sizeof b) != KILN_OK ||
            std::memcmp(b, "\x4D\x8D\xA5", 3) != 0 || read_i32(b + 3) != l.window_bytes ||
            std::memcmp(b + 7, "\x4D\x3B\xEC\x74\x5B\x8B\xC8\x0F\x1F\x40\x00", 11) != 0 ||
            !code_state_is(hooks, s.capture_mid, sizeof b, KILN_CODE_ORIGINAL)) {
            *why = "BuffCaptureMid original bytes or code_state check failed";
            return false;
        }
    }

    return true;
}

void revoke_all_hooks() {
    RuntimeState& s = rt();
    s.capture_after_sub.reset();
    if (s.hooks && s.hooks->revoke) {
        for (KilnHandle h : s.installed_hooks) {
            if (h) s.hooks->revoke(h);
        }
    }
    s.installed_hooks.clear();
}

bool install_all_nine_hooks(const KilnHooksApi* hooks, KilnOwner owner, const HookSites& s, std::string* why) {
    struct Entry {
        uintptr_t target;
        const char* label;
        KilnMidFn fn;
        bool check_post_call_5b;
    };
    const Entry entries[] = {
        {s.apply_find_call, "content/BuffApplyFindCall", &hk_apply_find_call, true},
        {s.canuse_find_call, "content/BuffCanUseFindCall", &hk_can_use_find_call, true},
        {s.remove_mid, "content/BuffRemoveMid", &hk_remove_mid, false},
        {s.update_exit, "content/BuffUpdateExit", &hk_update_exit, false},
        {s.applied_event, "content/BuffAppliedEvent", &hk_applied_event, false},
        {s.has_mid, "content/BuffHasMid", &hk_has_mid, false},
        {s.lock_mid, "content/BuffLockMid", &hk_lock_mid, false},
        {s.attempt_mid, "content/BuffAttemptMid", &hk_attempt_mid, false},
        {s.capture_mid, "content/BuffCaptureMid", &hk_capture_mid, false},
    };
    RuntimeState& st = rt();
    for (const Entry& e : entries) {
        KilnHookOrder order{};
        order.size = sizeof order;
        order.label = ks(e.label);
        KilnHandle handle = 0;
        uint32_t unchecked = 0;
        const KilnResult rc = hooks->mid2_checked(owner, e.target, &order, e.fn, nullptr, &handle, &unchecked);
        if (rc != KILN_OK || !handle) {
            revoke_all_hooks();
            *why = std::string(e.label) + " hook install failed (rc=" + std::to_string(rc) +
                   ", unchecked=" + std::to_string(unchecked) + ")";
            return false;
        }
        st.installed_hooks.push_back(handle);
        // Critical safety check for 5-byte CALL sites: if a 14-byte far jump overwrote site+5,
        // skipping the CALL via RIP = site+5 would jump into patch bytes. Revoke everything immediately!
        if (e.check_post_call_5b && !code_state_is(hooks, e.target + 5u, 16u, KILN_CODE_ORIGINAL)) {
            revoke_all_hooks();
            *why = std::string(e.label) + ": post-CALL instruction at site+5 was overwritten (no 5-byte near jump)";
            return false;
        }
    }
    st.capture_after_sub = gf::characters::capture::after(owner, &on_capture_after_event, 0, 0, "content/BuffCaptureAfter");
    if (!st.capture_after_sub.ok()) {
        revoke_all_hooks();
        *why = "characters/Capture after subscription failed";
        return false;
    }
    return true;
}

// ---- Policy snapshot builder (runs on Pre / world ready, never inside game jobs) ----------------------------------
bool nonzero_guid(const uint8_t g[16]) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return true;
    return false;
}

// Where the templates' and items' records name a buff (store_mutex held).
struct KeyFields {
    uintptr_t comps = 0, lock_enabled = 0, lock_id = 0, lock_ref = 0, item_buff = 0;
    uint32_t comp_size = 0, lock_hash = 0, lock_size = 0;
};

bool resolve_key_fields(KeyFields* out, std::string* why) {
    const GRegistry& R_items = greg(KILN_GD_ITEMS);
    const GRegistry& R_tmpls = greg(KILN_GD_TEMPLATES);
    if (!greg(KILN_GD_BUFFS).available || !R_items.available || !R_tmpls.available) {
        *why = "gamedata buffs/items/templates registries are not ready";
        return false;
    }

    // 1. Resolve InteractionLock reflection fields (for enabled buff-lock keys).
    const TType* t_lock = type_named("keen::ecs::InteractionLock");
    const TField* f_comps = R_tmpls.type ? R_tmpls.type->field("components") : nullptr;
    const TType* t_comps = f_comps && f_comps->type() ? f_comps->type()->resolved() : nullptr;
    const TType* t_comp_el = t_comps ? t_comps->inner() : nullptr;
    const TField* f_lock_en = t_lock ? t_lock->field("enableBuffLock") : nullptr;
    const TField* f_lock_bl = t_lock ? t_lock->field("buffLock") : nullptr;
    const TType* t_bl = f_lock_bl && f_lock_bl->type() ? f_lock_bl->type()->resolved() : nullptr;
    const TField* f_bl_ref = t_bl ? t_bl->field("buff") : nullptr;
    const TField* f_bl_id = t_bl ? t_bl->field("buffId") : nullptr;
    if (!t_lock || !f_comps || !t_comp_el || !t_comp_el->size || !f_lock_en || !f_lock_bl || !f_bl_ref || !f_bl_id) {
        *why = "InteractionLock reflection fields are incomplete";
        return false;
    }

    // 2. Resolve ItemInfo.equipment.appliedBuff reflection fields (for item preflight keys).
    const TField* f_equip = R_items.type ? R_items.type->field("equipment") : nullptr;
    const TType* t_equip = f_equip && f_equip->type() ? f_equip->type()->resolved() : nullptr;
    const TField* f_applied_buff = t_equip ? t_equip->field("appliedBuff") : nullptr;
    if (!f_equip || !f_applied_buff) {
        *why = "ItemInfo.equipment.appliedBuff reflection fields are incomplete";
        return false;
    }
    out->comps = f_comps->offset;
    out->comp_size = t_comp_el->size;
    out->lock_hash = t_lock->hash;
    out->lock_size = t_lock->size;
    out->lock_enabled = f_lock_en->offset;
    out->lock_id = static_cast<uintptr_t>(f_lock_bl->offset) + f_bl_id->offset;
    out->lock_ref = static_cast<uintptr_t>(f_lock_bl->offset) + f_bl_ref->offset;
    out->item_buff = static_cast<uintptr_t>(f_equip->offset) + f_applied_buff->offset;
    return true;
}

// Every enabled InteractionLock buff key of one template.
void template_keys(const KeyFields& f, uintptr_t addr, std::unordered_set<uint32_t>& keys) {
    uintptr_t data = 0;
    uint32_t n = 0;
    if (!addr || !blob_array(addr + f.comps, &data, &n)) return;
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t vhash = 0;
        uintptr_t vdata = 0;
        uint32_t vsize = 0;
        if (!blob_variant(data + static_cast<uintptr_t>(i) * f.comp_size, &vhash, &vdata, &vsize)) continue;
        if (vhash != f.lock_hash || !vdata || vsize < f.lock_size) continue;
        uint8_t en = 0;
        if (!rdv(vdata + f.lock_enabled, en) || !en) continue;
        uint32_t bid = 0;
        if (rdv(vdata + f.lock_id, bid) && bid) keys.insert(bid);
        uint8_t guid[16]{};
        if (rd(vdata + f.lock_ref, guid, sizeof guid) && nonzero_guid(guid)) keys.insert(fnv1a(guid, sizeof guid));
    }
}

// The ItemInfo.equipment.appliedBuff preflight key of one item.
void item_key(const KeyFields& f, uintptr_t addr, std::unordered_set<uint32_t>& keys) {
    uint8_t guid[16]{};
    if (addr && rd(addr + f.item_buff, guid, sizeof guid) && nonzero_guid(guid)) keys.insert(fnv1a(guid, sizeof guid));
}

// One part of a pass over the templates, then the items (store_mutex held). True: s.keys may have changed.
bool scan_keys(size_t budget, std::string* why) {
    RuntimeState& s = rt();
    KeyFields f;
    if (s.key_scan.idle() || !resolve_key_fields(&f, why)) return false;
    const auto& templates = greg(KILN_GD_TEMPLATES).entries;
    const auto& items = greg(KILN_GD_ITEMS).entries;
    // a list that grew or shrank under a pass has another pass asked for (its change counts): here only no entry past the end
    const bool ended = s.key_scan.step(
        budget, [&] { return templates.size() + items.size(); },
        [&](size_t i, PolicyKeys& keys) {
            if (i < templates.size()) template_keys(f, templates[i].addr, keys.interaction);
            else if (i - templates.size() < items.size()) item_key(f, items[i - templates.size()].addr, keys.preflight);
        });
    if (!ended) return false;
    PolicyKeys now = s.key_scan.take();
    if (now == s.keys) return false;
    s.keys = std::move(now);
    return true;
}

// The effective BuffType metadata of every registered BuffType (base + clones + runtime edits), with the keys read last
// (store_mutex held).
std::shared_ptr<PolicySnapshot> build_policy_snapshot(const Layout& l, const PolicyKeys& keys) {
    auto snap = std::make_shared<PolicySnapshot>();
    snap->group_buff = static_cast<uint8_t>(l.group_buff);
    const GRegistry& R_buffs = greg(KILN_GD_BUFFS);
    const auto saved_clones = saved_buff_clones_locked(snap->placeholders);
    snap->by_id.reserve(R_buffs.entries.size());
    for (const GEntry& be : R_buffs.entries) {
        if (!be.addr) continue;
        uint32_t tid = 0;
        uint8_t slot = 0xFFu, hide = 0, tag = 0, same_gem = 0, hide_dur = 0, saved = 0;
        uint32_t color = 0;
        if (!rdv(be.addr + static_cast<uintptr_t>(l.bt_id_off), tid) || !tid) continue;
        if (!rdv(be.addr + static_cast<uintptr_t>(l.bt_slot_off), slot) ||
            !rdv(be.addr + static_cast<uintptr_t>(l.bt_hide_ui_off), hide) ||
            !rdv(be.addr + static_cast<uintptr_t>(l.bt_show_tag_off), tag) ||
            !rdv(be.addr + static_cast<uintptr_t>(l.bt_same_gem_off), same_gem) ||
            !rdv(be.addr + static_cast<uintptr_t>(l.bt_color_off), color) ||
            !rdv(be.addr + static_cast<uintptr_t>(l.bt_hide_dur_off), hide_dur) ||
            !rdv(be.addr + static_cast<uintptr_t>(l.bt_saved_off), saved)) {
            snap->why = "unreadable BuffType record while building policy snapshot";
            return snap;
        }
        BuffMeta m{};
        m.type_id = tid;
        m.slot = slot;
        m.known = true;
        m.is_saved = be.clone ? saved_clones.contains(tid) : saved != 0;
        m.placeholder = be.clone && m.is_saved && snap->placeholders.contains(tid);
        m.hide_in_ui = (hide != 0);
        m.show_as_tag = (tag != 0);
        m.requires_same_gem = (same_gem != 0);
        m.has_color = (color != 0);
        m.hide_duration_in_ui = (hide_dur != 0);
        m.interaction_key = keys.interaction.count(tid) != 0;
        m.preflight_key = keys.preflight.count(tid) != 0;
        snap->by_id[tid] = m;
    }

    if (snap->by_id.empty()) {
        snap->why = "no BuffType definitions found in gamedata buffs registry";
        return snap;
    }

    snap->valid = true;
    return snap;
}

// ---- Server player & BuffContainer lookup -------------------------------------------------------------------------
uintptr_t read_buff_container(uintptr_t world, uint32_t entity) {
    RuntimeState& s = rt();
    if (!world || !entity || !s.buff_container_hash || !gf::world::getComponent::is_resolved()) return 0;
    struct Slice {
        void* ptr;
        uint64_t size;
    } slice{};
    if (!gf::world::getComponent::call(s.owner, &slice, reinterpret_cast<void*>(world), s.buff_container_hash, entity)
             .ok()) {
        return 0;
    }
    if (!slice.ptr || slice.size != static_cast<uint64_t>(s.layout.container_size)) return 0;
    return reinterpret_cast<uintptr_t>(slice.ptr);
}

const KilnPlayersApi* players_api() {
    RuntimeState& s = rt();
    if (!s.api || !s.api->service) return nullptr;
    return static_cast<const KilnPlayersApi*>(s.api->service(ks(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
}

bool player_exists_live(uintptr_t world, uint32_t player, uintptr_t* container_out) {
    if (container_out) *container_out = 0;
    if (!Manager::is_player_entity(player)) return false;
    const uintptr_t c = read_buff_container(world, player);
    if (container_out) *container_out = c;
    if (c != 0) return true;
    if (const KilnPlayersApi* pa = players_api(); pa && pa->get) {
        KilnPlayer kp{};
        kp.size = sizeof kp;
        if (pa->get(player, &kp) == KILN_OK) return true;
    }
    return false;
}

void sync_live_players(uintptr_t world) {
    RuntimeState& s = rt();
    if (!s.manager || !world) return;
    const KilnPlayersApi* pa = players_api();
    KilnPlayersStatus st{};
    st.size = sizeof st;
    if (!pa || !pa->status || !pa->raw_slot || pa->status(&st) != KILN_OK || !st.records ||
        st.world != world || !st.server_players || !st.slots || st.slots > KILN_PLAYERS_MAX_SLOTS) return;
    const auto stride = static_cast<size_t>(s.record_stride);
    s.manager->set_player_records(st.server_players, stride, st.slots);
    std::array<PlayerRecord, KILN_PLAYERS_MAX_SLOTS> records{};
    size_t n = 0;
    for (uint32_t slot = 0; slot < st.slots; ++slot) {
        KilnPlayerSlotRaw live{};
        live.size = sizeof live;
        if (pa->raw_slot(slot, &live) != KILN_OK) return;  // don't retire banks after a partial scan
        if (!live.handle || (live.entity && live.entity != slot + 1)) continue;
        if (!live.entity) live.entity = slot + 1;
        records[n++] = {live.entity, live.handle, live.account_id, read_buff_container(world, live.entity)};
    }
    s.manager->sync_players(world, records.data(), n);
}

// What a step of a running world looks at besides the buffs: a full pass takes 9 to 16 ms on a server, so it goes on for one
// to two seconds instead. Until it ends the buffs keep the keys known before.
constexpr size_t kKeysPerStep = 256;

void refresh_policy_if_needed() {
    RuntimeState& s = rt();
    if (!s.manager) return;
    const auto now = s.manager->step();
    const uint64_t clones = clones_export_changes(), defs = store_buff_revision(false), keys = store_buff_revision(true);
    const bool told = s.content_changed.exchange(false, std::memory_order_acq_rel);
    const bool changed = told || clones != s.clone_changes || defs != s.defs_revision || keys != s.keys_revision;
    const bool full = s.policy_dirty.exchange(false, std::memory_order_acq_rel) ||
                      (s.policy_retry && (changed || now >= s.policy_retry));
    if (told || clones != s.clone_changes || keys != s.keys_revision) s.key_scan.want();
    s.clone_changes = clones, s.defs_revision = defs, s.keys_revision = keys;
    if (!full && !changed && s.key_scan.idle()) return;

    std::shared_ptr<PolicySnapshot> snap;
    {
        std::lock_guard lock(store_mutex());
        std::string why;
        if (full) s.key_scan.reset(), s.key_scan.want();
        const bool other_keys = scan_keys(full ? SIZE_MAX : kKeysPerStep, &why);
        if (!full && !changed && !other_keys) return;
        if (full && !s.key_scan.idle()) {
            snap = std::make_shared<PolicySnapshot>();
            snap->group_buff = static_cast<uint8_t>(s.layout.group_buff);
            snap->why = why;
            s.key_scan.reset();  // the retry reads everything
        } else {
            snap = build_policy_snapshot(s.layout, s.keys);
        }
    }
    s.manager->set_policy(snap);
    if (!snap->valid && !s.policy_retry) {
        LOGW("gamedata: Buff room policy snapshot incomplete (%s); %s, retrying",
             snap->why.c_str(), s.manager->active() ? "keeping the live policy" : "holding expansion");
    }
    s.policy_retry = snap->valid ? 0 : now + 300;
}

// ---- Bridge callbacks (world lifecycle + Pre + content changes) ---------------------------------------------------
void on_world_ready_impl(uintptr_t world, uint32_t kind) {
    RuntimeState& s = rt();
    if (!s.manager || kind != KILN_WORLD_SERVER || !world) return;
    const uintptr_t storage = world + static_cast<uintptr_t>(s.layout.world_storage);
    s.policy_retry = 0;
    s.manager->begin_world(world, storage);
    s.manager->set_player_records(0, static_cast<size_t>(s.record_stride), 0);
    s.policy_dirty.store(true, std::memory_order_release);
    refresh_policy_if_needed();
    sync_live_players(world);
}

void on_world_reset_impl() {
    RuntimeState& s = rt();
    if (!s.manager) return;
    s.manager->end_world();
    s.policy_dirty.store(true, std::memory_order_release);
}

void on_pre_tick_impl(uint64_t step) {
    RuntimeState& s = rt();
    if (!s.manager || !s.api || !s.api->world) return;
    const uintptr_t world = s.manager->server_world();
    if (!world || s.api->world(KILN_WORLD_SERVER) != world) return;
    s.manager->set_step(step);
    static_assert(KILN_PLAYERS_MAX_SLOTS <= 64);
    auto warnings = s.manager->take_client_key_warnings();
    for (uint32_t player = 1; warnings; ++player, warnings >>= 1)
        if (warnings & 1)
            LOGW("gamedata: player %u has more than 16 Buff effects used by item or interaction checks. "
                 "Their game cannot see all of them and can refuse an action.", player);
    refresh_policy_if_needed();
    sync_live_players(world);
}

void on_content_changed_impl() { rt().content_changed.store(true, std::memory_order_release); }

// ---- kiln.internal.buff_room v1 service ---------------------------------------------------------------------------
int32_t KILN_CALL svc_rows(uint32_t player, KilnBuffRoomRow* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap > 0 && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    RuntimeState& s = rt();
    if (!s.manager) return KILN_ERR_UNAVAILABLE;
    const uintptr_t world = (s.api && s.api->world) ? s.api->world(KILN_WORLD_SERVER) : 0;
    if (!world) return KILN_ERR_UNAVAILABLE;
    const bool exists = player_exists_live(world, player, nullptr);
    return s.manager->service_rows(player, exists, out, cap, count);
}

int32_t KILN_CALL svc_budget(uint32_t player, KilnBuffRoomBudget* out) {
    if (!out || out->size < sizeof(KilnBuffRoomBudget)) return KILN_ERR_INVALID_ARGUMENT;
    RuntimeState& s = rt();
    const uintptr_t world = (s.api && s.api->world) ? s.api->world(KILN_WORLD_SERVER) : 0;
    if (!s.manager) {
        const uint32_t caller_size = out->size;
        std::memset(out, 0, sizeof(KilnBuffRoomBudget));
        out->size = caller_size;
        out->active = 0;
        out->capacity = kWindow;
        if (!world) {
            out->reason = KILN_BUFF_ROOM_REASON_WORLD;
            return KILN_OK;
        }
        uint32_t r = KILN_BUFF_ROOM_REASON_NOT_READY;
        {
            std::lock_guard lock(s.status_mu);
            r = s.reason;
        }
        out->reason = r;
        uintptr_t container = 0;
        if (!player_exists_live(world, player, &container)) return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    }
    uintptr_t container = 0;
    const bool exists = world ? player_exists_live(world, player, &container) : false;
    return s.manager->service_budget(player, container, world != 0, exists, out);
}

int32_t KILN_CALL svc_contains(uint32_t player, uint32_t type) {
    RuntimeState& s = rt();
    if (!s.manager || !type) return 0;
    return s.manager->service_contains(player, type);
}

int32_t KILN_CALL svc_take_refusals(KilnBuffRoomRefusal* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap > 0 && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    RuntimeState& s = rt();
    if (!s.manager) return KILN_OK;
    return s.manager->service_take_refusals(out, cap, count);
}

const KilnBuffRoomV1 kService = {
    sizeof(KilnBuffRoomV1),
    KILN_BUFF_ROOM_VERSION,
    &svc_rows,
    &svc_budget,
    &svc_contains,
    &svc_take_refusals,
};

}  // namespace

void boot() {
    RuntimeState& s = rt();
    s.api = g_api;
    s.owner = g_owner;
    if (s.service_registered || !g_api || !g_api->register_service) return;
    if (const KilnResult rc = g_api->register_service(g_owner, ks(KILN_BUFF_ROOM_SERVICE), &kService); rc != KILN_OK) {
        LOGW("gamedata: registering %s failed (rc %d)", KILN_BUFF_ROOM_SERVICE, rc);
        return;
    }
    s.service_registered = true;
}

void arm(const KilnApi* api, KilnOwner owner) {
    RuntimeState& s = rt();
    if (s.armed || !api) return;
    s.armed = true;
    s.api = api;
    s.owner = owner;
    s.hooks = kiln::hooks_v2(api);

    // Respect policy hold before installing any hooks.
    const auto* caps = static_cast<const KilnCapsApi*>(api->service ? api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION) : nullptr);
    if (caps && kiln_caps_held(caps, ks(kCapRow))) {
        set_status(KILN_BUFF_ROOM_REASON_CONFIG, KILN_CAP_REASON_POLICY, "held by capability policy", true);
        return;
    }

    uintptr_t find_slot = 0;
    bool missing_types_svc = false;
    std::string why;
    if (!read_layout_and_sites(api, &s.layout, &s.sites, &find_slot, &s.buff_container_hash, &missing_types_svc, &why)) {
        set_status(KILN_BUFF_ROOM_REASON_BUILD,
                   missing_types_svc ? KILN_CAP_REASON_SERVICE_MISSING : KILN_CAP_REASON_SYMBOL_MISSING, why, true);
        return;
    }
    if (!resolve_const(api, "players/rec.stride", &s.record_stride) || s.record_stride < 4) {
        set_status(KILN_BUFF_ROOM_REASON_BUILD, KILN_CAP_REASON_SYMBOL_MISSING, "missing player record stride", true);
        return;
    }
    if (!gf::items::jobStorage::is_resolved() || !gf::world::currentEntityId::is_resolved() ||
        !gf::world::getComponent::is_resolved() || !gf::characters::capture::is_resolved()) {
        set_status(KILN_BUFF_ROOM_REASON_BUILD, KILN_CAP_REASON_SYMBOL_MISSING,
                   "required game_functions bindings (jobStorage/currentEntityId/getComponent/characters.capture) are not resolved",
                   true);
        return;
    }
    if (!verify_original_sites(s.hooks, s.layout, s.sites, find_slot, &why)) {
        set_status(KILN_BUFF_ROOM_REASON_HOOK, KILN_CAP_REASON_SYMBOL_MISSING, why, true);
        return;
    }

    s.manager = new Manager(s.layout);
    const AdapterEnv env{&env_job_storage, &env_current_entity, &env_current_tid, nullptr};
    s.adapter = new MidAdapter(*s.manager, s.sites, env);

    // Wire lifecycle bridge so world ready/reset/Pre/content changes feed the manager.
    bridge().world_ready.store(&on_world_ready_impl, std::memory_order_release);
    bridge().world_reset.store(&on_world_reset_impl, std::memory_order_release);
    bridge().pre_tick.store(&on_pre_tick_impl, std::memory_order_release);
    bridge().content_changed.store(&on_content_changed_impl, std::memory_order_release);
    buff_slots_content_changed_fn().store(&on_content_changed_impl, std::memory_order_release);

    if (!install_all_nine_hooks(s.hooks, owner, s.sites, &why)) {
        set_status(KILN_BUFF_ROOM_REASON_HOOK, KILN_CAP_REASON_FAULTED, why, true);
        return;
    }

    if (api->world) {
        if (const uintptr_t w = api->world(KILN_WORLD_SERVER)) on_world_ready_impl(w, KILN_WORLD_SERVER);
    }

    if (!template_room::expanded_room()) {
        set_status(KILN_BUFF_ROOM_REASON_CONFIG, KILN_CAP_REASON_POLICY,
                   "\"expandedRoom\" is false in kiln/config/content.json (keeping 16 Buff slots with refusal diagnostics)",
                   true);
        return;
    }

    set_status(KILN_BUFF_ROOM_REASON_NONE, KILN_CAP_REASON_NONE,
               "128 simultaneous generic Buff rows per player (16 physical window + 112 bank)", false);
    LOGI("gamedata: player Buff room armed: 128 Buff slots per player (16 window + 112 bank)");
}

}  // namespace kc::gd::buff_slots
