// SPDX-License-Identifier: MIT
// gate: binder playerState (reads and tracked-writes PlayerState.playerStateMask gear visibility bits)
// Per-slot gear visibility (Helmet, UpperBody, LowerBody, Feet, Gloves): reads and tracked-writes the five
// Hide* bits of keen::ecs::PlayerState.playerStateMask through kiln.world's tracked-write program so engine
// replication marks PlayerState and unrelated gameplay bits are preserved inside the step.
#include <windows.h>

#include <array>
#include <atomic>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>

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
constexpr std::string_view kCapabilityRow = "players.gear_visibility";
constexpr uint64_t kCapRefreshEverySteps = 25;

KilnStr kstr(std::string_view s) { return {s.data(), s.size()}; }

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnPlayersApi* g_players = nullptr;
const KilnWorldApi* g_world = nullptr;

std::mutex g_mutex;
GearLayout g_layout{};
bool g_layout_settled = false;  // true once kiln.types had > 0 types and resolve ran
std::string g_layout_why;
uint32_t g_component_hash = 0;

uintptr_t g_server_world = 0;
uint64_t g_world_session = 0;
std::array<KilnPlayerInputSession, KILN_PLAYERS_MAX_SLOTS> g_sessions{};
std::array<std::array<uint64_t, kGearSlotCount>, KILN_PLAYERS_MAX_SLOTS> g_slot_write_seq{};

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
    std::array<uint64_t, kGearSlotCount> applied_seq{};
};

uint64_t g_next_job_id = 0;
std::unordered_map<uint64_t, std::unique_ptr<PendingJob>> g_pending;

void KILN_CALL noop_probe(void*) {}

bool world_writes_api_present() {
    return g_world &&
           g_world->header.size >= offsetof(KilnWorldApi, write_info) + sizeof(g_world->write_info) &&
           g_world->component && g_world->component_hash && g_world->write_submit && g_world->write_info &&
           g_world->capabilities && (g_world->capabilities() & KILN_WORLD_CAP_TRACKED_WRITES) != 0;
}

bool players_records_api_present() {
    return g_players &&
           g_players->header.size >= offsetof(KilnPlayersApi, raw_slot) + sizeof(g_players->raw_slot) &&
           g_players->raw_slot && g_players->get && g_api && g_api->feature(kstr("players.records"));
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
    std::array<int64_t, kGearSlotCount> raw_bits{};
    for (size_t i = 0; i < kGearSlotCount; ++i)
        raw_bits[i] = game_enum::value(t, kPlayerFlagsType, kGearSlots[i].flag_name);

    GearLayout resolved{};
    std::string why;
    if (!has_field) {
        why = "keen::ecs::PlayerState.playerStateMask is missing from the game's reflection";
    } else if (!mask_kind_ok) {
        why = "keen::ecs::PlayerState.playerStateMask is not Bitmask32<keen::ecs::PlayerFlags> on this build";
    } else if (validate_layout(comp_size, mask_off, mask_size, raw_bits, &resolved, &why)) {
        g_layout = resolved;
        g_layout_why.clear();
        if (g_world && g_world->component_hash) g_component_hash = g_world->component_hash(kstr(kComponentName));
    }
    if (!g_layout.valid) g_layout_why = std::move(why);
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
        cached.handle != raw.handle || cached.slot != slot || cached.entity != raw.entity)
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
    uint32_t comp_hash = 0;
    bool world_live = false;
    {
        std::lock_guard lock(g_mutex);
        resolve_layout_locked(&has_types, &types_pop);
        layout_ok = g_layout.valid;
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
        g_slot_write_seq = {};
    }
    report_capability();
}

void KILN_CALL on_server_pre(const KilnTickInfo* tick, void*) {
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
    if (!same_session(job.session, g_sessions[slot])) {
        job.stale_session = true;
        return false;
    }
    if (!data || g_layout.mask_offset > size || g_layout.mask_size > size - g_layout.mask_offset) {
        job.out_of_range = true;
        return false;
    }

    bool changed = false;
    if (!apply_component_bytes(g_layout, static_cast<uint8_t*>(data), size, job.mask, job.requested,
                               &job.before_hidden, &job.after_hidden, &changed)) {
        job.out_of_range = true;
        return false;
    }
    job.applied = true;
    if (changed) {
        for (size_t i = 0; i < kGearSlotCount; ++i) {
            if ((job.mask & kGearSlots[i].abi_bit) != 0) ++g_slot_write_seq[slot][i];
        }
    }
    job.applied_seq = g_slot_write_seq[slot];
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
    bool superseded = false;
    {
        std::lock_guard lock(g_mutex);
        const auto it = g_pending.find(job_id);
        if (it == g_pending.end()) return;
        job = std::move(it->second);
        g_pending.erase(it);
        layout = g_layout;
        world_session = g_world_session;
        comp_hash = g_component_hash;
        if (job->entity >= 1 && job->entity <= KILN_PLAYERS_MAX_SLOTS && job->applied) {
            const uint32_t slot = job->entity - 1;
            for (size_t i = 0; i < kGearSlotCount; ++i) {
                if ((job->mask & kGearSlots[i].abi_bit) != 0 &&
                    g_slot_write_seq[slot][i] != job->applied_seq[i]) {
                    superseded = true;
                    break;
                }
            }
        }
    }
    if (!job || !job->callback) return;
    if (job->caller_owner != 0 && g_api && g_api->post &&
        g_api->post(job->caller_owner, &noop_probe, nullptr) == KILN_ERR_REVOKED) {
        return;
    }

    KilnPlayerGearWriteResult out{};
    out.size = sizeof out;
    out.entity = job->entity;
    out.mask = job->mask;
    out.requested = job->requested & job->mask;
    out.status = wr ? map_write_status(wr->status, job->stale_session, job->out_of_range) : KILN_GEAR_WRITE_DROPPED;
    out.flags = wr ? map_tracking_flags(wr->flags) : 0u;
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

    // Per-bit verification one step later: checks ONLY our requested hide bits, not unrelated PlayerState bytes.
    if (out.status == KILN_GEAR_WRITE_WRITTEN && wr && (wr->flags & KILN_WORLD_WROTE_CHECKED) != 0 &&
        !superseded && layout.valid && g_world && g_world->component && comp_hash != 0 &&
        g_api && g_api->on_world_thread(KILN_WORLD_SERVER) && world_session != 0) {
        KilnPlayerInputSession live{};
        if (query_live_session(job->entity, world_session, &live) == KILN_OK && same_session(job->session, live)) {
            uint32_t comp_size = 0;
            const void* comp = g_world->component(job->entity, comp_hash, &comp_size);
            uint32_t live_raw = 0;
            if (comp && layout.mask_offset <= comp_size && layout.mask_size <= comp_size - layout.mask_offset &&
                read_u32_guarded(static_cast<const uint8_t*>(comp) + layout.mask_offset, &live_raw)) {
                out.flags |= KILN_GEAR_FLAG_CHECKED;
                if (verify_kept_bits(layout, live_raw, job->mask, job->requested)) out.flags |= KILN_GEAR_FLAG_KEPT;
            }
        }
    }

    std::string reason;
    if (out.status == KILN_GEAR_WRITE_STALE_SESSION) {
        reason = "that player session ended or the slot changed hands before the gear visibility write ran";
    } else if (out.status == KILN_GEAR_WRITE_OUT_OF_RANGE) {
        reason = "the live PlayerState component is smaller than the reflected playerStateMask field";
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
    g_players = static_cast<const KilnPlayersApi*>(api->service(kstr(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    g_world = static_cast<const KilnWorldApi*>(api->service(kstr(KILN_WORLD_SERVICE), 1));
    if (g_world && g_world->component_hash) {
        std::lock_guard lock(g_mutex);
        g_component_hash = g_world->component_hash(kstr(kComponentName));
    }
    KilnHandle world_sub = 0;
    (void)api->subscribe_world(owner, &on_world_event, nullptr, &world_sub);
    KilnHandle tick_sub = 0;
    (void)api->subscribe_world_tick(owner, KILN_WORLD_SERVER, KILN_TICK_PRE, &on_server_pre, nullptr, &tick_sub);
    report_capability();
}

KilnResult KILN_CALL read(KilnEntity entity, KilnPlayerGearVisibility* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t out_size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = out_size;
    if (!entity || !g_api) return KILN_ERR_INVALID_ARGUMENT;

    const GearLayout layout = current_layout();
    if (!layout.valid) return KILN_ERR_UNAVAILABLE;

    uint32_t raw_mask = 0;
    uint32_t world_kind = KILN_PLAYERSTATE_SERVER;
    const KilnResult rc = read_player_state_mask(entity, layout.mask_offset, &raw_mask, &world_kind);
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

    const GearLayout layout = current_layout();
    if (!layout.valid || !world_writes_api_present() || !players_records_api_present()) return KILN_ERR_UNAVAILABLE;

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
        info.state != KILN_WORLD_WRITES_READY) {
        return KILN_ERR_UNAVAILABLE;
    }

    KilnPlayerInputSession live{};
    const KilnResult r_sess = query_live_session(entity, world_session, &live);
    if (r_sess != KILN_OK) return r_sess;
    if (session && !same_session(*session, live)) return KILN_ERR_NOT_FOUND;

    auto job = std::make_unique<PendingJob>();
    uint64_t job_id = 0;
    {
        std::lock_guard lock(g_mutex);
        if (g_world_session != world_session) return KILN_ERR_UNAVAILABLE;
        job_id = ++g_next_job_id;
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
        g_pending.erase(job_id);
        return rc;
    }
    if (ticket) *ticket = world_ticket;
    return KILN_OK;
}

}  // namespace kiln::playerstate::gear
