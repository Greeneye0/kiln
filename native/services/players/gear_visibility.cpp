// SPDX-License-Identifier: MIT
// gate: binder playerState (reads and tracked-writes PlayerState.playerStateMask gear visibility bits)
// Per-slot gear visibility (Helmet, UpperBody, LowerBody, Feet, Gloves): reads and tracked-writes the five
// Hide* bits of keen::ecs::PlayerState.playerStateMask through kiln.world's tracked-write program.
// Tracking metadata describes the component. Only the requested flags are checked at server readback.
// The game copies the player's own Hide settings (PlayerInput.fromClientSettings.flags, sent by the client) into those
// bits every step, so a write alone is undone at once for a player with a client. Since 0.2.0-dev.33.4 the slots of a
// write are also held in the server's copy of those settings (hold_point, after the game's input copy).
#include <windows.h>

#include <array>
#include <atomic>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "../../core/src/owners_internal.h"
#include "gear_visibility.h"
#include "gear_visibility_logic.h"
#include "kiln_game_enum.hpp"
#include "playerstate.h"
#include "services/kiln_caps.h"
#include "services/kiln_players.h"
#include "services/kiln_world.h"

namespace kiln::playerstate::gear {
namespace {

constexpr std::string_view kPlayerStateType = "keen::ecs::PlayerState";
constexpr std::string_view kPlayerFlagsType = "keen::ecs::PlayerFlags";
constexpr std::string_view kMaskField = "playerStateMask";
constexpr std::string_view kComponentName = "PlayerState";
constexpr std::string_view kPlayerInputType = "keen::ecs::PlayerInput";
constexpr std::string_view kClientSettingsType = "keen::ecs::ClientPlayerSettings";
constexpr std::string_view kSettingFlagsType = "keen::ecs::PlayerSettingFlags";
constexpr std::string_view kSettingsField = "fromClientSettings";
constexpr std::string_view kSettingsFlagsField = "flags";
constexpr std::string_view kCapabilityRow = "players.gear_visibility";
constexpr uint64_t kCapRefreshEverySteps = 25;

KilnStr kstr(std::string_view s) { return {s.data(), s.size()}; }

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnPlayersApi* g_players = nullptr;
const KilnWorldApi* g_world = nullptr;
bool g_write_hooks_failed = false;
const KilnOwnersInternalApi* g_owners = nullptr;

std::mutex g_mutex;
GearLayout g_layout{};
bool g_layout_settled = false;  // true once kiln.types had > 0 types and resolve ran
std::string g_layout_why;
uint32_t g_component_hash = 0;

uintptr_t g_server_world = 0;
uint64_t g_world_session = 0;
std::array<KilnPlayerInputSession, KILN_PLAYERS_MAX_SLOTS> g_sessions{};
uint64_t g_pre = 0;

// The hold (see the header comment): PlayerInput.fromClientSettings.flags' layout, and per player slot what is held.
SettingsLayout g_settings{};
std::string g_settings_why;
bool g_hold_point = false;  // playerstate.cpp subscribed the point after the game's input copy (set_hold_point)
std::array<SettingsHold, KILN_PLAYERS_MAX_SLOTS> g_holds{};
std::atomic<bool> g_holds_active{false};  // any hold set: the hook costs one load while none is

struct PendingJob {
    uint64_t id = 0;
    KilnOwner caller_owner = 0;
    KilnEntity entity = 0;
    KilnPlayerInputSession session{};
    uint32_t mask = 0;
    uint32_t requested = 0;
    KilnPlayerGearWriteFn callback = nullptr;
    void* user = nullptr;

    // Written inside on_world_change (under g_mutex) and read in on_world_result.
    bool applied = false;
    bool stale_session = false;
    bool out_of_range = false;
    uint32_t before_hidden = 0;
    uint32_t after_hidden = 0;
    uint64_t applied_pre = 0;
    bool awaiting_check = false;
    uint32_t tracking_flags = 0;
    uint32_t steps = 0;
    bool held = false;  // the slots were also set in the hold on the player's own Hide settings
};

uint64_t g_next_job_id = 0;
std::unordered_map<uint64_t, std::unique_ptr<PendingJob>> g_pending;

// kiln.world queues this request under the service so that cleanup always runs. Check the original
// owner separately. The core registry is thread safe and the probe touches no game memory.
bool caller_alive(KilnOwner owner) {
    uint32_t grants = 0;
    return !owner || (g_owners && g_owners->grants(owner, &grants) == KILN_OK);
}

bool has_program_check() {
    return g_world && g_world->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(g_world->in_program) &&
           g_world->in_program;
}

bool world_writes_api_present() {
    return !g_write_hooks_failed && has_program_check() &&
           g_world->component && g_world->component_hash && g_world->write_submit && g_world->write_info &&
           g_world->capabilities && (g_world->capabilities() & KILN_WORLD_CAP_TRACKED_WRITES) != 0;
}

bool players_records_api_present() {
    return g_players &&
           g_players->header.size >= offsetof(KilnPlayersApi, raw_slot) + sizeof(g_players->raw_slot) &&
           g_players->raw_slot && g_players->get && g_api && g_api->feature(kstr("players.records"));
}

// Resolves PlayerInput.fromClientSettings.flags and the five PlayerSettingFlags.Hide* bits by name via kiln.types.
// A build without them keeps the writes as they were: no hold, and the result says so (no HELD flag).
void resolve_settings_locked(const KilnTypesApi* t) {
    g_settings = {};
    g_settings_why.clear();
    uint64_t settings_off = 0, flags_off = 0;
    uint32_t settings_size = 0, flags_size = 0;
    const uint32_t input_size = game_enum::type_size(t, kPlayerInputType);
    if (!game_enum::field(t, kPlayerInputType, kSettingsField, &settings_off, &settings_size) ||
        !game_enum::field(t, kClientSettingsType, kSettingsFlagsField, &flags_off, &flags_size)) {
        g_settings_why = "keen::ecs::PlayerInput.fromClientSettings.flags is missing from the game's reflection";
        return;
    }
    std::array<int64_t, kGearSlotCount> bits{};
    for (size_t i = 0; i < kGearSlots.size(); ++i) bits[i] = game_enum::value(t, kSettingFlagsType, kGearSlots[i].flag_name);
    SettingsLayout resolved{};
    if (validate_settings_layout(input_size, settings_off, settings_size, flags_off, flags_size, bits, &resolved, &g_settings_why))
        g_settings = resolved;
}

// Resolves PlayerState.playerStateMask and all five PlayerFlags.Hide* bits by name via kiln.types.
// Retries while kiln.types has not populated its type table yet; settles permanently once types > 0.
void resolve_layout_locked(bool* has_types_service, bool* types_populated) {
    const KilnTypesApi* t = game_enum::types(g_api);
    const bool has_t = t != nullptr;
    if (has_types_service) *has_types_service = has_t;
    if (!has_t) {
        if (types_populated) *types_populated = false;
        return;
    }
    const bool populated = t->type_count && t->type_count() > 0;
    if (types_populated) *types_populated = populated;
    if (!populated || g_layout_settled) return;

    const uint32_t comp_size = game_enum::type_size(t, kPlayerStateType);
    uint64_t mask_off = 0;
    uint32_t mask_size = 0;
    bool mask_kind_ok = false;
    bool has_field = false;
    if (const KilnType* st = t->type_by_name(kstr(kPlayerStateType)); st && t->type_field) {
        auto strip = [&](const KilnType* ty, KilnTypeInfo* info) -> const KilnType* {
            for (int i = 0; ty && i < 8; ++i) {
                *info = KilnTypeInfo{};
                info->size = sizeof *info;
                if (t->type_info(ty, info) != KILN_OK) return nullptr;
                if (info->kind != KILN_TYPE_TYPEDEF) return ty;
                ty = info->inner;
            }
            return nullptr;
        };
        KilnTypeInfo si{};
        if (const KilnType* resolved_st = strip(st, &si); resolved_st && si.kind == KILN_TYPE_STRUCT) {
            const KilnType* flags_ty = t->type_by_name(kstr(kPlayerFlagsType));
            for (uint32_t i = 0; i < si.field_count; ++i) {
                KilnTypeField f{};
                if (t->type_field(resolved_st, i, &f) != KILN_OK || !f.name.ptr || f.name.len != kMaskField.size() ||
                    std::memcmp(f.name.ptr, kMaskField.data(), kMaskField.size()) != 0)
                    continue;
                KilnTypeInfo fi{};
                if (strip(f.type, &fi)) {
                    has_field = true;
                    mask_off = f.offset;
                    mask_size = fi.type_size;
                    mask_kind_ok = fi.kind == KILN_TYPE_BITMASK32 && flags_ty && fi.inner == flags_ty;
                }
                break;
            }
        }
    }
    // A distinct name for each slot is insufficient if the build aliases a gameplay flag to
    // one of those bits. Count every enum entry, including names unknown to this version.
    std::array<int64_t, kGearSlotCount> raw_bits{};
    raw_bits.fill(-1);
    std::array<uint32_t, 32> uses{};
    const KilnType* flags = t->type_by_name(kstr(kPlayerFlagsType));
    KilnTypeInfo fi{};
    fi.size = sizeof fi;
    bool enum_ok = flags && t->type_info(flags, &fi) == KILN_OK && fi.kind == KILN_TYPE_ENUM;
    for (uint32_t i = 0; enum_ok && i < fi.field_count; ++i) {
        KilnStr name{};
        int64_t bit = -1;
        if (t->type_enum(flags, i, &name, &bit) != KILN_OK || !name.ptr) {
            enum_ok = false;
            break;
        }
        if (bit >= 0 && bit < 32) ++uses[static_cast<size_t>(bit)];
        for (size_t slot = 0; slot < kGearSlots.size(); ++slot) {
            if (std::string_view(name.ptr, name.len) != kGearSlots[slot].flag_name) continue;
            if (raw_bits[slot] != -1 || bit < 0 || bit >= 32) enum_ok = false;
            raw_bits[slot] = bit;
        }
    }
    for (const auto bit : raw_bits) {
        if (bit >= 0 && bit < 32 && uses[static_cast<size_t>(bit)] != 1) enum_ok = false;
    }

    GearLayout resolved{};
    std::string why;
    if (!has_field) {
        why = "keen::ecs::PlayerState.playerStateMask is missing from the game's reflection";
    } else if (!mask_kind_ok) {
        why = "keen::ecs::PlayerState.playerStateMask is not Bitmask32<keen::ecs::PlayerFlags> on this build";
    } else if (!enum_ok) {
        why = "keen::ecs::PlayerFlags could not be read or a gear flag has an ambiguous bit";
    } else if (validate_layout(comp_size, mask_off, mask_size, raw_bits, &resolved, &why)) {
        g_layout = resolved;
        g_layout_why.clear();
        if (has_program_check() && g_world->component_hash) g_component_hash = g_world->component_hash(kstr(kComponentName));
    }
    if (!g_layout.valid) g_layout_why = std::move(why);
    resolve_settings_locked(t);
    g_layout_settled = true;
}

GearLayout current_layout(std::string* why = nullptr) {
    std::lock_guard lock(g_mutex);
    resolve_layout_locked(nullptr, nullptr);
    if (why) *why = g_layout_why;
    return g_layout;
}

// Reads the exact live server connection for `entity` from kiln.players (server tick thread only).
KilnResult query_live_session(KilnEntity entity, uint64_t world_session, KilnPlayerInputSession* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    if (!entity || entity > KILN_PLAYERS_MAX_SLOTS) return KILN_ERR_NOT_FOUND;
    if (!players_records_api_present()) return KILN_ERR_UNAVAILABLE;
    if (!world_session) return KILN_ERR_NOT_FOUND;

    const uint32_t slot = entity - 1;
    KilnPlayerSlotRaw raw{};
    raw.size = sizeof raw;
    const KilnResult r_raw = g_players->raw_slot(slot, &raw);
    if (r_raw == KILN_ERR_INVALID_ARGUMENT) return KILN_ERR_NOT_FOUND;
    if (r_raw != KILN_OK) return r_raw;
    // kiln-game-value: kept: raw player record state 3 = InGame, matching player_input.cpp:128
    constexpr uint32_t kRawInGame = 3;
    if (raw.state != kRawInGame || raw.entity != entity || !raw.handle || (raw.handle & 63u) != slot)
        return KILN_ERR_NOT_FOUND;

    KilnPlayer cached{};
    cached.size = sizeof cached;
    const KilnResult r_get = g_players->get(entity, &cached);
    if (r_get != KILN_OK) return r_get;
    if (!(cached.flags & KILN_PLAYER_FROM_RECORDS) || cached.state != KILN_PLAYER_IN_GAME ||
        cached.handle != raw.handle || cached.account_id != raw.account_id || cached.slot != slot || cached.entity != raw.entity)
        return KILN_ERR_NOT_FOUND;

    *out = {world_session, cached.joined_step, entity, raw.handle, raw.peer, 0};
    return KILN_OK;
}

void refresh_sessions_server_pre() {
    uint64_t ws = 0;
    bool need_scan = false;
    {
        std::lock_guard lock(g_mutex);
        ws = g_world_session;
        need_scan = ws != 0 && !g_pending.empty();
    }
    if (!need_scan) return;

    std::array<KilnPlayerInputSession, KILN_PLAYERS_MAX_SLOTS> next{};
    for (uint32_t slot = 0; slot < KILN_PLAYERS_MAX_SLOTS; ++slot) {
        KilnPlayerInputSession s{};
        if (query_live_session(slot + 1, ws, &s) == KILN_OK) next[slot] = s;
    }
    std::lock_guard lock(g_mutex);
    if (g_world_session == ws) g_sessions = next;
}

void report_capability() {
    if (!g_api) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report) return;

    bool has_types = false;
    bool types_pop = false;
    bool layout_ok = false;
    std::string layout_why;
    uint32_t comp_hash = 0, reflected_size = 0;
    bool world_live = false;
    {
        std::lock_guard lock(g_mutex);
        resolve_layout_locked(&has_types, &types_pop);
        layout_ok = g_layout.valid;
        reflected_size = g_layout.component_size;
        layout_why = g_layout_why;
        comp_hash = g_component_hash;
        world_live = g_server_world != 0 && g_world_session != 0;
    }

    const bool has_writes = world_writes_api_present();
    const bool has_records = players_records_api_present();
    uint32_t write_state = KILN_WORLD_WRITES_OFF;
    std::string write_why;
    if (has_writes && comp_hash != 0) {
        KilnWorldWriteInfo info{};
        info.size = sizeof info;
        if (g_world->write_info(kstr(KILN_PLAYERS_SERVICE), comp_hash, &info) == KILN_OK) {
            write_state = info.state;
            if (info.flags & KILN_WORLD_INFO_NOT_READY) write_state = KILN_WORLD_WRITES_PENDING;
            if (info.component_size && info.component_size != reflected_size) {
                layout_ok = false;
                layout_why = "the world catalog disagrees with the reflected PlayerState size";
            }
            switch (write_state) {
                case KILN_WORLD_WRITES_NOT_DECLARED:
                case KILN_WORLD_WRITES_NOT_LISTED:
                    write_why = "kiln.players did not declare PlayerState for tracked writes before the server world started";
                    break;
                case KILN_WORLD_WRITES_UNKNOWN:
                    write_why = "this game build's server world has no PlayerState component";
                    break;
                case KILN_WORLD_WRITES_OVER_LIMIT:
                    write_why = "kiln.world's tracked-write program reached its component limit before PlayerState";
                    break;
                case KILN_WORLD_WRITES_OFF:
                    write_why = "kiln.world tracked writes are off on this server world";
                    break;
                case KILN_WORLD_WRITES_LIST_REFUSED:
                    write_why = "kiln.players' tracked-write declaration was refused";
                    break;
                default:
                    break;
            }
        }
    }

    if (!g_owners) {
        caps->report(g_owner, kstr(kCapabilityRow), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
                     kstr("cannot confirm the gear visibility caller is still loaded"));
        return;
    }
    const GearCapRow row = capability_row(has_writes, has_records, has_types, types_pop, layout_ok, layout_why,
                                          world_live, write_state, write_why);
    caps->report(g_owner, kstr(kCapabilityRow), row.state, row.reason, kstr(row.text));
}

void KILN_CALL on_world_event(const KilnWorldEvent* event, void*) {
    if (!event || event->kind != KILN_WORLD_SERVER) return;
    if (event->event != KILN_WORLD_STARTED && event->event != KILN_WORLD_STOPPING) return;
    {
        std::lock_guard lock(g_mutex);
        g_server_world = event->event == KILN_WORLD_STARTED ? event->world : 0;
        g_world_session = event->event == KILN_WORLD_STARTED ? event->session : 0;
        g_sessions = {};
        g_holds = {};  // a hold belongs to one world's connection
        g_holds_active.store(false);
    }
    report_capability();
}

void KILN_CALL on_world_result(const KilnWorldWriteResult* wr, void* user);

void KILN_CALL on_server_pre(const KilnTickInfo* tick, void*) {
    // A no-op leaves kiln.world's queue immediately. Keep only scalars until one more game
    // update has run. Count from the change callback so either ordering of Pre subscribers works.
    std::vector<std::pair<uint64_t, KilnWorldWriteResult>> due;
    {
        std::lock_guard lock(g_mutex);
        ++g_pre;
        for (const auto& [id, job] : g_pending) {
            const bool stale = job->session.world_session != g_world_session;
            if (!stale && (!job->awaiting_check || g_pre - job->applied_pre < 2)) continue;
            if (stale) job->stale_session = true;
            KilnWorldWriteResult r{};
            r.size = sizeof r;
            r.status = KILN_WORLD_WRITE_UNCHANGED;
            r.flags = job->tracking_flags;
            r.steps = job->steps + 1;
            due.emplace_back(id, r);
        }
    }
    for (auto& [id, r] : due) on_world_result(&r, reinterpret_cast<void*>(static_cast<uintptr_t>(id)));
    refresh_sessions_server_pre();
    if (tick && (tick->step == 1 || tick->step % kCapRefreshEverySteps == 0)) report_capability();
}

// Runs inside kiln_world_writes during the ECS sim step (possibly a game worker thread).
// Touches ONLY `data` and Kiln's own mutex-guarded session/layout state — never touches game memory.
bool KILN_CALL on_world_change(KilnEntity entity, void* data, uint32_t size, void* user) {
    const uint64_t job_id = reinterpret_cast<uintptr_t>(user);
    std::lock_guard lock(g_mutex);
    const auto it = g_pending.find(job_id);
    if (it == g_pending.end()) return false;
    PendingJob& job = *it->second;

    if (!g_layout.valid || entity != job.entity || entity == 0 || entity > KILN_PLAYERS_MAX_SLOTS) {
        job.stale_session = true;
        return false;
    }
    const uint32_t slot = entity - 1;
    if (!same_session(job.session, g_sessions[slot]) || !caller_alive(job.caller_owner)) {
        job.stale_session = true;
        return false;
    }
    if (!apply_component_bytes(g_layout, static_cast<uint8_t*>(data), size, job.mask, job.requested,
                               &job.before_hidden, &job.after_hidden, nullptr)) {
        job.out_of_range = true;
        return false;
    }
    job.applied = true;
    job.applied_pre = g_pre;
    return true;
}

bool read_u32_guarded(const void* src, uint32_t* out) {
    __try {
        std::memcpy(out, src, sizeof(*out));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Runs on the server tick thread in Pre when kiln.world delivers the tracked-write outcome.
void KILN_CALL on_world_result(const KilnWorldWriteResult* wr, void* user) {
    const uint64_t job_id = reinterpret_cast<uintptr_t>(user);
    std::unique_ptr<PendingJob> job;
    GearLayout layout{};
    uint64_t world_session = 0;
    uint32_t comp_hash = 0;
    {
        std::lock_guard lock(g_mutex);
        const auto it = g_pending.find(job_id);
        if (it == g_pending.end()) return;
        PendingJob& pending = *it->second;
        if (pending.session.world_session != g_world_session) pending.stale_session = true;
        if (wr && wr->status == KILN_WORLD_WRITE_UNCHANGED && pending.applied &&
            pending.session.world_session == g_world_session && g_pre - pending.applied_pre < 2) {
            pending.awaiting_check = true;
            pending.tracking_flags = wr->flags;
            pending.steps = wr->steps;
            return;
        }
        job = std::move(it->second);
        g_pending.erase(it);
        layout = g_layout;
        world_session = g_world_session;
        comp_hash = g_component_hash;
        // A request that did not apply (refused, dropped, faulted, out of range, its session gone) holds nothing of its
        // own: its slots leave the hold, except those a later request holds now. Before the caller check, so a request of
        // a mod that unloaded meanwhile is taken back too.
        const uint32_t status = wr ? map_write_status(wr->status, job->stale_session, job->out_of_range)
                                   : static_cast<uint32_t>(KILN_GEAR_WRITE_DROPPED);
        if (job->held && status != KILN_GEAR_WRITE_WRITTEN && status != KILN_GEAR_WRITE_UNCHANGED) {
            SettingsHold& hold = g_holds[job->entity - 1];
            if (same_session(hold.session, job->session)) release_hold(hold, job->mask, job->id);
            job->held = false;  // the result says HELD only for a request whose slots stay held
        }
    }
    if (!job->callback || !caller_alive(job->caller_owner)) return;

    KilnPlayerGearWriteResult out{};
    out.size = sizeof out;
    out.entity = job->entity;
    out.mask = job->mask;
    out.requested = job->requested & job->mask;
    out.status = wr ? map_write_status(wr->status, job->stale_session, job->out_of_range) : static_cast<uint32_t>(KILN_GEAR_WRITE_DROPPED);
    out.flags = wr ? map_tracking_flags(wr->flags) : 0u;
    if (job->held) out.flags |= KILN_GEAR_FLAG_HELD;
    out.steps = wr ? wr->steps : 0u;

    if (layout.valid && wr && wr->before && wr->after && wr->offset == 0 &&
        layout.mask_offset <= wr->length && layout.mask_size <= wr->length - layout.mask_offset) {
        uint32_t before_raw = 0, after_raw = 0;
        std::memcpy(&before_raw, static_cast<const uint8_t*>(wr->before) + layout.mask_offset, sizeof before_raw);
        std::memcpy(&after_raw, static_cast<const uint8_t*>(wr->after) + layout.mask_offset, sizeof after_raw);
        out.before_hidden = extract_hidden(layout, before_raw);
        out.after_hidden = extract_hidden(layout, after_raw);
        out.flags |= KILN_GEAR_FLAG_READ;
    } else if (job->applied) {
        out.before_hidden = job->before_hidden;
        out.after_hidden = job->after_hidden;
        out.flags |= KILN_GEAR_FLAG_READ;
    }

    // This is a check of the current flags, irrespective of which producer changed them. In
    // particular a later gear write can also replace some of the slots from an earlier batch.
    if (out.status == KILN_GEAR_WRITE_WRITTEN || out.status == KILN_GEAR_WRITE_UNCHANGED) {
        KilnPlayerInputSession live{};
        if (!world_session || !g_api->on_world_thread(KILN_WORLD_SERVER) ||
            query_live_session(job->entity, world_session, &live) != KILN_OK || !same_session(job->session, live)) {
            out.status = KILN_GEAR_WRITE_STALE_SESSION;
        } else if (layout.valid && wr && (out.status == KILN_GEAR_WRITE_UNCHANGED ||
                                         (wr->flags & KILN_WORLD_WROTE_CHECKED) != 0)) {
            uint32_t comp_size = 0;
            const void* comp = g_world->component(job->entity, comp_hash, &comp_size);
            uint32_t live_raw = 0;
            if (comp && comp_size == layout.component_size &&
                read_u32_guarded(static_cast<const uint8_t*>(comp) + layout.mask_offset, &live_raw)) {
                out.flags |= KILN_GEAR_FLAG_CHECKED;
                if (verify_kept_bits(layout, live_raw, job->mask, job->requested)) out.flags |= KILN_GEAR_FLAG_KEPT;
            }
        }
    }

    std::string reason;
    if (out.status == KILN_GEAR_WRITE_STALE_SESSION) {
        reason = "that player session ended or the slot changed hands before gear visibility readback";
    } else if (out.status == KILN_GEAR_WRITE_OUT_OF_RANGE) {
        reason = "the live PlayerState component does not match its reflected layout";
    } else if (out.status != KILN_GEAR_WRITE_WRITTEN && out.status != KILN_GEAR_WRITE_UNCHANGED &&
               wr && wr->reason.ptr && wr->reason.len > 0) {
        reason.assign(wr->reason.ptr, wr->reason.len);
    }
    out.reason = kstr(reason);
    job->callback(&out, job->user);
}

}  // namespace

void ready(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    g_owners = static_cast<const KilnOwnersInternalApi*>(api->service(kstr(KILN_OWNERS_INTERNAL_SERVICE), KILN_OWNERS_INTERNAL_VERSION));
    if (g_owners && (g_owners->header.size < sizeof *g_owners || !g_owners->grants)) g_owners = nullptr;
    g_players = static_cast<const KilnPlayersApi*>(api->service(kstr(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    g_world = static_cast<const KilnWorldApi*>(api->service(kstr(KILN_WORLD_SERVICE), 1));
    if (has_program_check() && g_world->component_hash) {
        std::lock_guard lock(g_mutex);
        g_component_hash = g_world->component_hash(kstr(kComponentName));
    }
    KilnHandle world_sub = 0;
    KilnHandle tick_sub = 0;
    if (api->subscribe_world(owner, &on_world_event, nullptr, &world_sub) != KILN_OK ||
        api->subscribe_world_tick(owner, KILN_WORLD_SERVER, KILN_TICK_PRE, &on_server_pre, nullptr, &tick_sub) != KILN_OK) {
        g_write_hooks_failed = true;  // Keep the phase check for reads even when writes are unavailable.
    }
    report_capability();
}

KilnResult KILN_CALL read(KilnEntity entity, KilnPlayerGearVisibility* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t out_size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = out_size;
    if (!entity || !g_api) return KILN_ERR_INVALID_ARGUMENT;
    if (!has_program_check()) return KILN_ERR_UNAVAILABLE;
    if (g_world->in_program()) return KILN_ERR_WRONG_THREAD;

    const GearLayout layout = current_layout();
    if (!layout.valid) return KILN_ERR_UNAVAILABLE;

    uint32_t raw_mask = 0;
    uint32_t world_kind = KILN_PLAYERSTATE_SERVER;
    const KilnResult rc = read_player_state_mask(entity, layout.component_size, layout.mask_offset, &raw_mask, &world_kind);
    if (rc != KILN_OK) return rc;

    out->world = world_kind;
    out->known = KILN_GEAR_SLOT_ALL;
    out->hidden = extract_hidden(layout, raw_mask);
    return KILN_OK;
}

KilnResult KILN_CALL write(KilnOwner owner, KilnEntity entity, const KilnPlayerInputSession* session,
                           uint32_t mask, uint32_t hidden, KilnPlayerGearWriteFn callback, void* user,
                           uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (!entity || entity > KILN_PLAYERS_MAX_SLOTS || !valid_slot_mask(mask) || !valid_hidden_value(hidden))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api) return KILN_ERR_UNAVAILABLE;

    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) {
        // On a joined client's main thread without a server world, report UNAVAILABLE (no server authority).
        if (g_api->on_world_thread(KILN_WORLD_CLIENT) && g_api->world(KILN_WORLD_SERVER) == 0)
            return KILN_ERR_UNAVAILABLE;
        return KILN_ERR_WRONG_THREAD;
    }

    if (!has_program_check()) return KILN_ERR_UNAVAILABLE;
    if (g_world->in_program()) return KILN_ERR_WRONG_THREAD;
    const GearLayout layout = current_layout();
    if (!layout.valid || !g_owners || !world_writes_api_present() || !players_records_api_present()) return KILN_ERR_UNAVAILABLE;

    uint64_t world_session = 0;
    uint32_t comp_hash = 0;
    {
        std::lock_guard lock(g_mutex);
        if (g_server_world == 0 || g_world_session == 0 || g_api->world(KILN_WORLD_SERVER) != g_server_world)
            return KILN_ERR_UNAVAILABLE;
        world_session = g_world_session;
        comp_hash = g_component_hash;
    }
    if (comp_hash == 0) return KILN_ERR_UNAVAILABLE;

    KilnWorldWriteInfo info{};
    info.size = sizeof info;
    if (g_world->write_info(kstr(KILN_PLAYERS_SERVICE), comp_hash, &info) != KILN_OK ||
        info.state != KILN_WORLD_WRITES_READY || (info.flags & KILN_WORLD_INFO_NOT_READY) ||
        (info.component_size && info.component_size != layout.component_size)) {
        return KILN_ERR_UNAVAILABLE;
    }

    KilnPlayerInputSession live{};
    const KilnResult r_sess = query_live_session(entity, world_session, &live);
    if (r_sess != KILN_OK) return r_sess;
    if (session && !same_session(*session, live)) return KILN_ERR_NOT_FOUND;
    if (!caller_alive(owner)) return KILN_ERR_REVOKED;

    auto job = std::make_unique<PendingJob>();
    uint64_t job_id = 0;
    SettingsHold hold_before{};
    {
        std::lock_guard lock(g_mutex);
        if (g_world_session != world_session) return KILN_ERR_UNAVAILABLE;
        // The tracked write below sets PlayerState once; the game puts the player's own Hide settings back every step.
        // Holding the slots in the server's copy of those settings (hold_point) is what makes the write last.
        job_id = ++g_next_job_id;
        if (g_settings.valid && g_hold_point) {
            SettingsHold& hold = g_holds[entity - 1];
            hold_before = hold;
            merge_hold(hold, live, mask, hidden & mask, job_id);
            g_holds_active.store(true);
            job->held = true;
        }
        job->id = job_id;
        job->caller_owner = owner;
        job->entity = entity;
        job->session = live;
        job->mask = mask;
        job->requested = hidden & mask;
        job->callback = callback;
        job->user = user;
        g_sessions[entity - 1] = live;
        g_pending.emplace(job_id, std::move(job));
    }

    KilnWorldWriteRequest req{};
    req.size = sizeof req;
    req.flags = KILN_WORLD_WRITE_VERIFY;
    req.entity = entity;
    req.component = comp_hash;
    req.change = &on_world_change;
    req.callback = &on_world_result;
    req.user = reinterpret_cast<void*>(static_cast<uintptr_t>(job_id));
    req.mod_id = kstr(KILN_PLAYERS_SERVICE);

    uint64_t world_ticket = 0;
    const KilnResult rc = g_world->write_submit(g_owner, &req, &world_ticket);
    if (rc != KILN_OK) {
        std::lock_guard lock(g_mutex);
        const auto it = g_pending.find(job_id);
        if (it != g_pending.end() && it->second->held && same_session(g_holds[entity - 1].session, live))
            g_holds[entity - 1] = hold_before;  // the request never ran: nothing of it stays held
        g_pending.erase(job_id);
        return rc;
    }
    if (ticket) *ticket = world_ticket;
    return KILN_OK;
}

KilnResult KILN_CALL release(KilnOwner owner, KilnEntity entity, const KilnPlayerInputSession* session, uint32_t mask) {
    if (!entity || entity > KILN_PLAYERS_MAX_SLOTS || !valid_slot_mask(mask)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_world_thread(KILN_WORLD_SERVER)) {
        if (g_api->on_world_thread(KILN_WORLD_CLIENT) && g_api->world(KILN_WORLD_SERVER) == 0) return KILN_ERR_UNAVAILABLE;
        return KILN_ERR_WRONG_THREAD;
    }
    if (!has_program_check()) return KILN_ERR_UNAVAILABLE;
    if (g_world->in_program()) return KILN_ERR_WRONG_THREAD;
    if (!players_records_api_present()) return KILN_ERR_UNAVAILABLE;
    if (!caller_alive(owner)) return KILN_ERR_REVOKED;
    uint64_t world_session = 0;
    {
        std::lock_guard lock(g_mutex);
        if (g_server_world == 0 || g_world_session == 0 || g_api->world(KILN_WORLD_SERVER) != g_server_world)
            return KILN_ERR_UNAVAILABLE;
        world_session = g_world_session;
    }
    KilnPlayerInputSession live{};
    const KilnResult r_sess = query_live_session(entity, world_session, &live);
    if (r_sess != KILN_OK) return r_sess;
    if (session && !same_session(*session, live)) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_mutex);
    if (g_world_session != world_session) return KILN_ERR_UNAVAILABLE;
    SettingsHold& hold = g_holds[entity - 1];
    // Nothing is written now: from the next step the game's input copy brings the player's own settings for these slots,
    // and its program copies them into PlayerState. A slot that is not held is already the player's.
    if (same_session(hold.session, live)) release_hold(hold, mask);
    return KILN_OK;
}

void set_hold_point(bool available) {
    std::lock_guard lock(g_mutex);
    g_hold_point = available;
}

bool holds_active() { return g_holds_active.load(std::memory_order_relaxed); }

namespace {
// Sets the held slots in one player's PlayerInput.fromClientSettings.flags; false if the memory could not be written.
bool patch_settings_guarded(uint8_t* flags, const SettingsLayout& layout, const SettingsHold& hold) {
    __try {
        uint16_t raw = 0;
        std::memcpy(&raw, flags, sizeof raw);
        if (hold_apply(layout, hold, &raw)) std::memcpy(flags, &raw, sizeof raw);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
}  // namespace

// The server world's thread, in DeliverEvents: after the game copied the clients' input into PlayerInput and before any
// program (the point playerstate.cpp holds client actions at). Puts every held slot back in each player's copy of the
// Hide settings, so the game's own copy into PlayerState (player_control_not_predicted) keeps what was asked.
void hold_point(uintptr_t world) {
    if (!holds_active() || !g_api) return;
    static_assert(KILN_PLAYERS_MAX_SLOTS <= 64, "one bit per player slot");
    uint64_t dropped = 0;  // entities whose settings could not be written; logged after the lock
    {
        std::lock_guard lock(g_mutex);
        if (!g_settings.valid || !g_hold_point || !world || world != g_server_world || !g_world_session) return;
        bool any = false;
        for (uint32_t slot = 0; slot < g_holds.size(); ++slot) {
            SettingsHold& hold = g_holds[slot];
            if (hold_empty(hold)) continue;
            const KilnEntity entity = slot + 1;
            KilnPlayerInputSession live{};
            if (query_live_session(entity, g_world_session, &live) != KILN_OK || !same_session(hold.session, live)) {
                hold = {};  // the player left or the slot changed hands: nothing of it carries to the next one
                continue;
            }
            uint64_t size = 0;
            uint8_t* input = playerstate::player_input_bytes(world, entity, &size);
            if (!input || size != g_settings.input_size) {
                any = true;  // not there this step (the entity is still joining): try again next step
                continue;
            }
            if (!patch_settings_guarded(input + g_settings.flags_offset, g_settings, hold)) {
                hold = {};  // the player's own settings decide again; the next request for this player tries anew
                dropped |= uint64_t{1} << slot;
                continue;
            }
            any = true;
        }
        g_holds_active.store(any);
    }
    if (!dropped || !g_api->log) return;
    for (uint32_t slot = 0; slot < 64; ++slot) {
        if ((dropped & (uint64_t{1} << slot)) == 0) continue;
        const std::string line = "playerstate: gear visibility: the Hide settings of player entity " +
                                 std::to_string(slot + 1) + " could not be written; Kiln stopped holding its slots";
        g_api->log(g_owner, KILN_LOG_WARN, KilnStr{line.data(), line.size()});
    }
}

}  // namespace kiln::playerstate::gear
