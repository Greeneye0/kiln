// SPDX-License-Identifier: MIT
// gate: binder frame (server-world attachment component writes via the world program and command buffer)
#include <algorithm>
#include <mutex>
#include <span>
#include <string_view>
#include <utility>

#include "../../core/src/entity_stamp.h"
#include "../../core/src/owners_internal.h"
#include "../engine/include/kiln_engine_native.h"
#include "creature_visual.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "attachment_rider.h"
#include "lifetime_ledger.h"
#include "rider_departures.h"
#include "rider_mount_contact.h"
#include "rider_pairs.h"
#include "rider_rock_check.h"
#include "services/kiln_caps.h"
#include "services/kiln_types.h"
#include "world_internal.h"
#include "wraps.h"

namespace kw {
attachments::RiderAdmission rider_recovery_admission();
bool rider_hooks_wanted();
namespace attachments {
namespace {

constexpr uint32_t kServer = KILN_WORLD_SERVER;
constexpr std::string_view kRoot = "EntityAttachment";
constexpr std::string_view kSlot = "SlotAttachment";
constexpr std::string_view kServerSlot = "ServerSlotAttachment";
constexpr std::string_view kGraphSlots = "ServerAnimationGraphSlotComponent";
constexpr std::string_view kMovingPlatform = "MovingPlatform";
constexpr std::string_view kPlayer = "PlayerInput";
constexpr std::string_view kActor = "Actor";
constexpr std::string_view kTransform = "CurrentTransform";
constexpr std::string_view kTeleport = "Teleport";
constexpr std::string_view kPlayerState = "PlayerState";

KilnStr ks(std::string_view name) { return {name.data(), name.size()}; }

template<class T>
const T* table(std::string_view name, uint32_t version) {
    const auto* p = static_cast<const T*>(g_api->service(ks(name), version));
    return p && p->header.size >= sizeof(T) ? p : nullptr;
}

const KilnOwnersInternalApi* owners = nullptr;
const KilnCapsApi* caps = nullptr;
const KilnPlayersApi* players = nullptr;
uint32_t root_hash = 0, actor_hash = 0, transform_hash = 0, player_hash = 0, slot_hash = 0, server_slot_hash = 0;
uint32_t actor_size = 0, actor_state = 0;
uint32_t graph_slots_hash = 0, graph_slots_size = 0, graph_initialized = 0, moving_platform_hash = 0;
uint64_t dead_bit = 0;
// For a rider who is teleported away (call). Sizes of 0: not verified on this build.
uint32_t teleport_hash = 0, teleport_size = 0, player_state_hash = 0, player_state_size = 0, countdown_at = 0;
int64_t rider_hits = -1, hit_entity = -1, hit_stride = -1;  // the movement sweep's hit list (rider_mount_contact.h)
int64_t push_found = -1;                                    // the push rule's list of finds (the same header)
// For the low seats (rider_pairs.h): where a body's upward scale lies in CurrentTransform, and in the
// MovementColliderConfig of its movement step the two numbers that make the height of its collision shape.
int64_t body_scale_at = -1, shape_height = -1, shape_step = -1;
int64_t submerge_slot = -1, submerge_depth = -1;  // and the mount's depth in soft ground (rider_mount_contact.h)
KilnHandle program = 0;
int32_t root_slot = -1, point_slot = -1;
uint64_t checked_world = 0;
bool contract_present = false;
bool lifetime_qualified = false;
bool point_contract_present = false;
std::mutex work_mutex;
std::vector<Work> pending_work;
std::vector<Result> completed_work;

const KilnAttachmentSafetyApi* safety_table() {
    const auto* safety = table<KilnAttachmentSafetyApi>(KILN_ATTACHMENT_SAFETY_SERVICE, KILN_ATTACHMENT_SAFETY_VERSION);
    return safety && safety->begin && safety->valid && safety->update && safety->prepare_end && safety->complete_end
        ? safety : nullptr;
}

bool owner_alive(KilnOwner owner) {
    uint32_t flags = 0;
    return owner && owners && owners->grants(owner, &flags) == KILN_OK;
}

KilnResult open_entity(KilnEntity entity, uint64_t world, KilnObjectRef* out) {
    out->size = sizeof(*out);
    return t_entity_open(g_owner, g_owner, kServer, world, entity, out);
}

Component read(const KilnObjectRef& ref, uint32_t hash, void* out = nullptr, uint32_t capacity = 0,
               uint32_t* actual = nullptr) {
    uint32_t n = 0;
    const auto rc = t_ecs_snapshot(g_owner, &ref, hash, out, capacity, &n);
    if (actual) *actual = n;
    if (rc == KILN_ERR_NOT_FOUND) return Component::Absent;
    if (rc == KILN_OK || (!out && rc == KILN_ERR_BUFFER_TOO_SMALL)) return Component::Present;
    return Component::Unknown;
}

Identity player_session(KilnEntity entity, uint64_t& session) {
    if (!players || !players->status || !players->get) return Identity::Unknown;
    KilnPlayersStatus status{};
    status.size = sizeof status;
    if (players->status(&status) != KILN_OK || status.source != KILN_PLAYERS_SOURCE_RECORDS || !status.layout_ok ||
        status.world != g_api->world(kServer)) return Identity::Unknown;
    KilnPlayer player{};
    player.size = sizeof player;
    const auto result = players->get(entity, &player);
    if (result == KILN_ERR_NOT_FOUND) return Identity::Disconnected;
    if (result != KILN_OK || !(player.flags & KILN_PLAYER_FROM_RECORDS) || player.entity != entity ||
        !player.handle || player.slot + 1 != entity) return Identity::Unknown;
    if (player.state != KILN_PLAYER_IN_GAME) return Identity::Disconnected;
    session = kiln::entitystamp::player(player.handle, player.joined_step);
    return Identity::Alive;
}

class LiveGame final : public Game {
public:
    uint64_t world() override { return game_world_session(kServer); }

    bool available() override {
        return contract_present && checked_world && checked_world == world() && ecs_prod_available() &&
               g_api->feature(ks("world.programs")) && g_api->feature(ks("world.queue"));
    }

    bool point_ready(Key key, uint32_t index) override {
        if (!point_contract_present || key.world != world() || index >= kSlotCount) return false;
        KilnObjectRef ref{};
        if (open_entity(key.entity, key.world, &ref) != KILN_OK || ref.generation != key.generation) return false;
        std::array<uint8_t, 4096> slots;
        uint32_t size = 0;
        if (read(ref, graph_slots_hash, slots.data(), graph_slots_size, &size) != Component::Present ||
            size != graph_slots_size) return false;
        uint64_t initialized = 0;
        std::memcpy(&initialized, slots.data() + graph_initialized, sizeof initialized);
        return (initialized & (uint64_t{1} << index)) != 0;
    }

    // The exact admitted rider (attachment_rider.h): a real player or, on a marked lab, a kiln.labbot bot. Admission
    // takes the sources open now; a bound rider is checked against its own source only.
    bool rider_ready(Key key, AdmittedRider& rider, bool worker) override {
        return admitted_rider(key, rider.bound() || worker ? RiderAdmission{} : rider_recovery_admission(), lab_bots(g_api),
                              rider_players(g_api), worker ? nullptr : rider_player_state(g_api), &rider, worker);
    }

    bool owner_alive(KilnOwner owner) override { return attachments::owner_alive(owner); }

    const KilnAttachmentSafetyApi* safety() override { return safety_table(); }

    bool invoke(KilnAttachmentWatchFn callback, uint32_t phase, const State& state, void* user) override {
        __try {
            return callback(phase, &state, user);
        } __except (1) {
            return false;
        }
    }

    void warn(const char* message) override { KW_W("%s", message); }

    bool body_scale(Key key, float* scale) override {
        uint32_t size = 0;
        if (body_scale_at < 0 || key.world != world()) return false;
        const auto* transform = static_cast<const uint8_t*>(component(key.entity, transform_hash, &size));
        return transform && static_cast<uint64_t>(body_scale_at) + sizeof *scale <= size &&
               seh_copy(scale, transform + body_scale_at, sizeof *scale);
    }

    // The game returns a rider home when its countdown outside the playable area is over, and, where Kiln can't keep it
    // from that (rider_rock_check.h), when their head is in rock. Neither ends a ride. Without the countdown only a
    // teleport asked for through kiln.world can be told from these.
    Call call(Key key) override {
        Call out;
        KilnObjectRef ref{};
        if (!teleport_size || key.world != world() || open_entity(key.entity, key.world, &ref) != KILN_OK ||
            ref.generation != key.generation) return out;
        std::array<uint8_t, 4096> bytes;
        uint32_t size = 0;
        int64_t countdown = 0;  // ns left; the game sets it back to its full time inside the playable area
        if (player_state_size &&
            read(ref, player_state_hash, bytes.data(), player_state_size, &size) == Component::Present &&
            size == player_state_size)
            std::memcpy(&countdown, bytes.data() + countdown_at, sizeof countdown);
        out.returning = countdown <= 0 || !rock_check::holds();
        out.teleport = read(ref, teleport_hash, bytes.data(), teleport_size, &size) == Component::Present &&
                       size == teleport_size && !bytes[L.tp_applied];
        out.kiln = out.teleport && teleport_pushed(key.entity);
        return out;
    }

    Body inspect(Key key) override {
        Body body;
        if (key.world != world()) {
            body.identity = Identity::Gone;
            return body;
        }
        KilnObjectRef ref{};
        const auto opened = open_entity(key.entity, key.world, &ref);
        if (entity_replaced(opened, ref, key.generation)) {
            body.identity = Identity::Gone;
            return body;
        }
        if (opened != KILN_OK) return body;

        const bool player_slot = key.entity <= kiln::entitystamp::kMaxPlayerId;
        if (player_slot) {
            uint64_t session = 0;
            const Identity result = player_session(key.entity, session);
            if (result != Identity::Alive || session != key.player_session) {
                body.identity = result == Identity::Alive ? Identity::Disconnected : result;
                return body;
            }
        } else if (key.player_session) {
            return body;
        }
        body.identity = Identity::Alive;

        uint32_t size = 0;
        body.root = read(ref, root_hash, &body.bytes, sizeof(body.bytes), &size);
        if (body.root == Component::Present && size != sizeof(body.bytes)) body.root = Component::Unknown;

        const auto player = read(ref, player_hash);
        const auto transform = read(ref, transform_hash, nullptr, 0, &size);
        body.has_transform = transform == Component::Present && size == 56;
        const auto slot = read(ref, slot_hash);
        body.slot_link = slot == Component::Present;
        if (point_slot >= 0) {
            SlotComponent component{};
            body.point = read(ref, server_slot_hash, &component, sizeof component, &size);
            if (body.point == Component::Present && size == sizeof component) body.slot = component.recipe;
            else if (body.point == Component::Present) body.point = Component::Unknown;
            // Unreadable exclusion state also disables this child for point admission.
            body.moving_platform = read(ref, moving_platform_hash) != Component::Absent;
        } else {
            const auto status = read(ref, server_slot_hash);
            body.slot_link |= status == Component::Present;
            if (status == Component::Unknown) body.point = Component::Unknown;
        }
        std::array<uint8_t, 4096> actor;
        const auto has_actor = read(ref, actor_hash, actor.data(), actor_size, &size);
        if (has_actor == Component::Present) {
            if (size != actor_size) return body;
            uint64_t flags = 0;
            std::memcpy(&flags, actor.data() + actor_state, sizeof(flags));
            body.dead = (flags & dead_bit) != 0;
        }
        body.known = player != Component::Unknown && transform != Component::Unknown &&
            slot != Component::Unknown && body.point != Component::Unknown && has_actor != Component::Unknown;
        body.player = player_slot || player == Component::Present;
        return body;
    }
};

LiveGame game;
Lifecycle lifecycle(game);

namespace gf = kiln::gate::functions;
constexpr const char* kVisualLayoutMissing =
    "the visual create and destroy commands, graph template read or DespawnLink layouts did not verify on this build";
constexpr const char* kVisualSlotsMissing =
    "requires the verified server animated slot programs and layouts (attachments.slot)";
CreatureVisuals visuals;
bool visual_layout_ready = false;
bool visual_ready = false;
uint32_t link_hash = 0, in_range_hash = 0, transient_hash = 0, graph_hash = 0;

// Same parented create as kiln.visuals. A render-only child has no server transform,
// so use the world ledger and template UUID, never a position or a spawn marker.
struct VisualHost {
    KilnProgramCtx* ctx = nullptr;

    Identity rig(Key key, VisualRig& result) const {
        if (!visual_ready || !game.available() || key.player_session || !key.generation ||
            key.entity <= kiln::entitystamp::kMaxPlayerId || key.world != game.world()) return Identity::Gone;
        KilnObjectRef ref{};
        const auto opened = open_entity(key.entity, key.world, &ref);
        if (entity_replaced(opened, ref, key.generation)) return Identity::Gone;
        if (opened != KILN_OK) return Identity::Unknown;
        std::array<uint8_t, 4096> data;
        uint32_t size = 0;
        const auto actor = read(ref, actor_hash, data.data(), actor_size, &size);
        if (actor == Component::Unknown) return Identity::Unknown;
        if (actor != Component::Present || size != actor_size) return Identity::Gone;
        const auto player = read(ref, player_hash);
        if (player == Component::Unknown) return Identity::Unknown;
        if (player != Component::Absent) return Identity::Gone;
        uint64_t flags = 0;
        std::memcpy(&flags, data.data() + actor_state, sizeof flags);
        if (flags & dead_bit) return Identity::Gone;
        const auto initialized = read(ref, graph_slots_hash, data.data(), graph_slots_size, &size);
        if (initialized == Component::Unknown) return Identity::Unknown;
        if (initialized != Component::Present || size != graph_slots_size) return Identity::Gone;
        std::memcpy(&result.slots, data.data() + graph_initialized, sizeof result.slots);
        const void* graph = template_component(key.entity, graph_hash, &size);
        if (!graph || size < result.graph.size() || !seh_copy(result.graph.data(), graph, result.graph.size()))
            return Identity::Unknown;
        if (result.graph == VisualGuid{}) return Identity::Gone;
        result.key = key;
        return Identity::Alive;
    }

    Identity slots(KilnOwner owner, const VisualRig& expected, uint64_t& out) const {
        if (!owner_alive(owner)) return Identity::Gone;
        VisualRig live{};
        const auto state = rig(expected.key, live);
        if (state != Identity::Alive) return state;
        if (live.graph != expected.graph) return Identity::Gone;
        out = live.slots;
        return Identity::Alive;
    }

    uint32_t create(Key parent, const VisualGuid& model) const {
        void* queue = command_buffer(ctx);
        if (!queue) return 0;
        return create_visual(parent, model, link_hash, in_range_hash, transient_hash, [&](auto& spec) {
            uint32_t id = 0;
            const auto rc = gf::items::commandCreateEntity::call(g_owner, queue, &id, parent.entity, 0, &spec);
            return rc.ok() ? id : 0u;
        });
    }

    Identity identify(Key& key, Key parent, const VisualGuid& model) const {
        if (key.world != game.world() || key.entity <= kiln::entitystamp::kMaxPlayerId) return Identity::Gone;
        KilnObjectRef ref{};
        const auto rc = open_entity(key.entity, key.world, &ref);
        const auto identity = visual_identity(rc, ref.generation, key.generation);
        if (identity != Identity::Alive) return identity;
        if (!key.generation) {
            VisualGuid guid{};
            DeathLink link{};
            uint32_t size = 0;
            if (t_ecs_template_uuid(g_owner, &ref, guid.data()) != KILN_OK) return Identity::Unknown;
            const auto found = read(ref, link_hash, &link, sizeof link, &size);
            if (found == Component::Unknown) return Identity::Unknown;
            if (found != Component::Present || !matches_create(parent, model, guid, link, size)) return Identity::Gone;
            key.generation = ref.generation;
        }
        return Identity::Alive;
    }

    void destroy(Key child, Key parent) const {
        if (void* queue = command_buffer(ctx))
            (void)gf::items::cmdDestroyEntity::call(g_owner, queue, parent.entity, child.entity);
    }
};

SlotRecipe make_point(const Root& root, uint8_t slot) {
    return {root.local, root.world, root.rotation, 0, slot, 0, 0, root.parent};
}

void KILN_CALL update_program(KilnProgramCtx* context, uint64_t* iter, KilnEntity, void*) {
    VisualHost host{context};
    visuals.step(host);
    std::vector<Work> work;
    {
        std::lock_guard lock(work_mutex);
        if (pending_work.empty()) return;
        work.swap(pending_work);
    }
    std::vector<Result> results;
    results.reserve(work.size());
    for (const auto& op : work) {
        bool submitted = false;
        if (lifecycle.can_execute(op)) {
            const auto hash = op.point ? server_slot_hash : root_hash;
            switch (op.operation) {
                case Operation::Add: {
                    if (op.point) {
                        const SlotComponent data{make_point(op.after, op.after_slot), {}};
                        submitted = queue_add(context, op.child.entity, hash, &data, sizeof data) == KILN_OK;
                    } else {
                        submitted = queue_add(context, op.child.entity, hash, &op.after, sizeof op.after) == KILN_OK;
                    }
                    break;
                }
                case Operation::Write: {
                    uint32_t size = 0;
                    auto* bytes = write_other(context, iter[op.point ? point_slot : root_slot], op.child.entity, &size);
                    if (op.point) {
                        SlotRecipe current{};
                        const SlotRecipe after = make_point(op.after, op.after_slot);
                        if (bytes && size == sizeof(SlotComponent) && seh_copy(&current, bytes, sizeof current) &&
                            current == make_point(op.before, op.before_slot))
                            submitted = seh_copy(bytes, &after, sizeof after);
                    } else {
                        Root current{};
                        if (bytes && size == sizeof current && seh_copy(&current, bytes, size) && current == op.before)
                            submitted = seh_copy(bytes, &op.after, size);
                    }
                    break;
                }
                case Operation::Remove:
                    submitted = queue_remove(context, op.child.entity, hash) == KILN_OK;
                    break;
            }
        }
        results.push_back({op.handle, op.operation, submitted});
    }
    std::lock_guard lock(work_mutex);
    completed_work = std::move(results);
}

void report(std::string_view row, uint32_t state, uint32_t reason, std::string_view explanation) {
    if (caps) caps->report(g_owner, ks(row), state, reason, ks(explanation));
}

// A place of rider_mount_contact.h that stays unhooked. Its rows say whether the signatures were found: a row that says
// so and doesn't hold all the same is lowered.
void contact_missing(std::span<const char* const> rows, const char* text) {
    KW_W("%s", text);
    for (const char* row : rows)
        if (g_api->feature(ks(row)))
            report(row, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "its place in the game could not be hooked");
}

bool has_program_access(int32_t index, int32_t list, std::string_view component) {
    std::array<KilnStr, 16> names{};
    const int32_t count = game_program_list(kServer, index, list, names.data(), static_cast<uint32_t>(names.size()));
    if (count < 0 || static_cast<size_t>(count) > names.size()) return false;
    return std::any_of(names.begin(), names.begin() + count, [&](KilnStr entry) {
        if (!entry.ptr) return false;
        std::string_view name(entry.ptr, entry.len);
        if (name.starts_with("keen::ecs::")) name.remove_prefix(sizeof("keen::ecs::") - 1);
        return name == component;
    });
}

bool qualified_program(int32_t index, uint32_t flags) {
    KilnGameProgramInfo info{};
    info.size = sizeof info;
    return index >= 0 && game_program_info(kServer, index, &info) == KILN_OK &&
           (info.flags & KILN_GAME_PROGRAM_GAME) && !(info.flags & KILN_GAME_PROGRAM_NO_UPDATE) &&
           info.update_rva && info.desc_flags == flags;
}

bool qualified_root_program() {
    const int32_t index = game_program_find(kServer, ks("server_entity_attachment"));
    return qualified_program(index, KILN_PROGRAM_CHUNKED) &&
           has_program_access(index, KILN_GAME_LIST_READ, kRoot) &&
           has_program_access(index, KILN_GAME_LIST_WRITE, kTransform) &&
           has_program_access(index, KILN_GAME_LIST_OTHER_READ, kTransform);
}

bool qualified_point_programs() {
    const auto compute = game_program_find(kServer, ks("server_slot_attachment"));
    const auto write = game_program_find(kServer, ks("server_slot_attachment_write"));
    return qualified_program(compute, 0) && qualified_program(write, 0) &&
           has_program_access(compute, KILN_GAME_LIST_WRITE, kServerSlot) &&
           has_program_access(compute, KILN_GAME_LIST_OTHER_READ, kGraphSlots) &&
           has_program_access(compute, KILN_GAME_LIST_OTHER_READ, kTransform) &&
           has_program_access(write, KILN_GAME_LIST_WRITE, kServerSlot) &&
           has_program_access(write, KILN_GAME_LIST_WRITE, kTransform);
}

bool cap_ready(std::string_view name) {
    KilnCapRow row{};
    row.size = sizeof row;
    return caps && caps->find && caps->find(ks(name), &row) == KILN_OK && row.state == KILN_CAP_AVAILABLE;
}

bool refresh_lifetime() {
    if (!lifetime_qualified) return false;
    const char* why = lifetime_refusal();
    if (!why) return true;
    lifetime_qualified = contract_present = point_contract_present = visual_ready = false;
    report("attachments.root", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
    report("attachments.slot", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
    report("attachments.visuals", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
    return false;
}

// The teleport and the seat of a listed rider, inside the game's teleport program.
departures::Seat departing_seat(const departures::Rider& it) {
    uint32_t n = 0, m = 0;
    const uint32_t kind = it.point ? server_slot_hash : root_hash;
    auto* teleport = static_cast<uint8_t*>(const_cast<void*>(component_in_step(it.rider, teleport_hash, &n)));
    auto* seat = static_cast<uint8_t*>(const_cast<void*>(component_in_step(it.rider, kind, &m)));
    if (!teleport || n != teleport_size || !seat || m != (it.point ? sizeof(SlotComponent) : sizeof(Root))) return {};
    seat += it.point ? offsetof(SlotRecipe, parent) : offsetof(Root, parent);
    return {teleport + L.tp_applied, reinterpret_cast<KilnEntity*>(seat)};
}

// The riders a teleport may take off their seats in the step about to run. Without the places in the engine a rider is
// back on the seat after a teleport, as in 33.27.
void publish_departures(uint32_t clock) {
    std::vector<departures::Rider> riders;
    for (const Leaving& it : lifecycle.leaving(clock)) riders.push_back({it.child.entity, it.parent, it.point});
    departures::publish(riders, &departing_seat);
}

// The hooks on the movement step and the push rule for seated riders (rider_mount_contact.h); once for the process.
void arm_contact() {
    mount_contact::arm(g_owner, {&g_world, L.world_storage, L.storage_kind, L.actor_state, rider_hits,
                                 hit_entity, hit_stride, push_found, shape_height, shape_step, submerge_slot,
                                 submerge_depth},
                       &contact_missing);
}

void KILN_CALL pre(const KilnTickInfo* tick, void*) {
    const uint64_t world = game.world();
    if (refresh_lifetime() && world != checked_world) {
        checked_world = world;
        contract_present = false;
        if (world && program) {
            KilnProgramInfo info{};
            info.size = sizeof info;
            contract_present = program_info(program, &info) == KILN_OK && info.state == KILN_PROGRAM_ACTIVE &&
                               qualified_root_program();
        }
        if (contract_present) {
            report("attachments.root", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "root attachment is available in this world");
            contract_present = cap_ready("attachments.root");
        } else {
            report("attachments.root", world ? KILN_CAP_UNAVAILABLE : KILN_CAP_PENDING,
                   world ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SESSION,
                   world ? "the verified root attachment program is unavailable" : "waiting for the server world");
        }
        point_contract_present = contract_present && point_slot >= 0 && qualified_point_programs();
        report("attachments.slot", point_contract_present ? KILN_CAP_AVAILABLE : world ? KILN_CAP_UNAVAILABLE : KILN_CAP_PENDING,
               point_contract_present ? KILN_CAP_REASON_NONE : world ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SESSION,
               point_contract_present ? "server animated slots are available for non-player children" :
               world ? "the verified animated slot programs or layouts are unavailable" : "waiting for the server world");
        point_contract_present = point_contract_present && cap_ready("attachments.slot");
        const bool enabled = visual_layout_ready && point_contract_present;
        const bool slots_missing = visual_layout_ready || point_slot < 0;
        report("attachments.visuals", enabled ? KILN_CAP_AVAILABLE : world ? KILN_CAP_UNAVAILABLE : KILN_CAP_PENDING,
               enabled ? KILN_CAP_REASON_NONE : !world ? KILN_CAP_REASON_SESSION :
               slots_missing ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SYMBOL_MISSING,
               enabled ? "parented creature visual commands and animation slots are available" :
               !world ? "waiting for the server world" : slots_missing ? kVisualSlotsMissing : kVisualLayoutMissing);
    }
    visual_ready = visual_layout_ready && point_contract_present && cap_ready("attachments.slot") &&
        cap_ready("attachments.visuals");
    // A mod boards riders: the seat's hooks go in at the server's start, not in the first ride's step (rider_recovery.cpp).
    if (contract_present && rider_hooks_wanted()) arm_contact();
    if (lifecycle.idle()) {
        pairs::publish({});
        departures::publish({}, nullptr);
        return;
    }
    for (const KilnEntity rider : departures::gone()) {
        KW_I("attachments: rider %u was teleported away and left the seat", rider);
        lifecycle.left(rider);
    }
    std::vector<Result> results;
    {
        std::lock_guard lock(work_mutex);
        results.swap(completed_work);
    }
    auto work = lifecycle.advance(results);
    // Who sits on whom in the step about to run: read by the jobs of the movement step (rider_mount_contact.cpp).
    pairs::publish(lifecycle.seated());
    if (pairs::any()) arm_contact();
    publish_departures(tick->clock);
    std::lock_guard lock(work_mutex);
    pending_work = std::move(work);
}

void KILN_CALL on_world_event(const KilnWorldEvent* event, void*) {
    if (event->kind != kServer || event->event != KILN_WORLD_STOPPING) return;
    // The core drains this world's jobs before STOPPING. No later Pre is necessary to close its handles.
    checked_world = 0;
    contract_present = false;
    point_contract_present = false;
    {
        std::lock_guard lock(work_mutex);
        pending_work.clear();
        completed_work.clear();
    }
    visual_ready = false;
    visuals.world_stopping();
    lifecycle.world_stopping();
    pairs::publish({});
    departures::publish({}, nullptr);
    if (!refresh_lifetime()) return;
    report("attachments.visuals", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for the server world");
    report("attachments.root", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for the server world");
    report("attachments.slot", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for the server world");
}

bool type_info(const KilnTypesApi& types, const KilnType* type, KilnTypeInfo* out) {
    out->size = sizeof(*out);
    return type && types.type_info(type, out) == KILN_OK;
}

bool check_size(const KilnTypesApi& types, std::string_view name, uint32_t expected) {
    KilnTypeInfo info{};
    return type_info(types, types.type_by_name(ks(name)), &info) && info.type_size == expected;
}

bool find_field(const KilnTypesApi& types, std::string_view name, std::string_view field,
                uint32_t expected_size, uint32_t* offset) {
    const auto* type = types.type_by_name(ks(name));
    for (unsigned depth = 0; type && depth < 12; ++depth) {
        KilnTypeInfo info{};
        if (!type_info(types, type, &info)) return false;
        for (uint32_t i = 0; i < info.field_count; ++i) {
            KilnTypeField f{};
            if (types.type_field(type, i, &f) == KILN_OK && f.name.ptr && std::string_view(f.name.ptr, f.name.len) == field) {
                KilnTypeInfo member{};
                if (!type_info(types, f.type, &member) || member.type_size != expected_size) return false;
                *offset = f.offset;
                return true;
            }
        }
        type = info.inner;
    }
    return false;
}

bool check_field(const KilnTypesApi& types, std::string_view name, std::string_view field, uint32_t size, uint32_t offset) {
    uint32_t reflected = 0;
    return find_field(types, name, field, size, &reflected) && reflected == offset;
}

bool actor_layout(const KilnTypesApi& types) {
    KilnTypeInfo actor{};
    if (!type_info(types, types.type_by_name(ks("keen::ecs::Actor")), &actor) || actor.type_size < sizeof(uint64_t) ||
        actor.type_size > 4096 || !find_field(types, "keen::ecs::Actor", "currentState", sizeof(uint64_t), &actor_state) ||
        actor_state > actor.type_size - sizeof(uint64_t)) return false;
    actor_size = actor.type_size;

    const auto* state = types.type_by_name(ks("keen::actor::StateFlag"));
    KilnTypeInfo info{};
    if (!type_info(types, state, &info)) return false;
    for (uint32_t i = 0; i < info.field_count; ++i) {
        KilnStr name{};
        int64_t value = 0;
        if (types.type_enum(state, i, &name, &value) == KILN_OK && name.ptr &&
            std::string_view(name.ptr, name.len) == "Dead" && value >= 0 && value < 64) {
            dead_bit = uint64_t{1} << value;
            return true;
        }
    }
    return false;
}

// Without it no seat counts as low: on the ground the mount then collides with its riders as in 33.x.
void shape_layout(const KilnTypesApi& types) {
    constexpr std::string_view config = "keen::ecs::MovementColliderConfig";
    uint32_t height = 0, step = 0, transform = 0, scale = 0;
    if (find_field(types, config, "height", sizeof(float), &height) &&
        find_field(types, config, "maxStepHeightVoxels", sizeof(float), &step) &&
        find_field(types, "keen::ecs::CurrentTransform", "transform", 56, &transform) &&
        find_field(types, "keen::WorldTransform", "scale", 3 * sizeof(float), &scale)) {
        shape_height = height;
        shape_step = step;
        body_scale_at = int64_t{transform} + scale + sizeof(float);  // the scale's y
    }
    uint32_t depth = 0;
    if (find_field(types, "keen::ecs::ServerSubmerge", "submergeDepth", sizeof(float), &depth)) submerge_depth = depth;
}

// Without it a rider who is teleported is put back on the seat, as in 33.27.
void call_layout(const KilnTypesApi& types) {
    constexpr std::string_view teleport = "keen::ecs::Teleport", state = "keen::ecs::PlayerState";
    KilnTypeInfo info{};
    if (L.tp_applied < 0 || !type_info(types, types.type_by_name(ks(teleport)), &info) || info.type_size > 4096 ||
        !check_field(types, teleport, "applied", 1, static_cast<uint32_t>(L.tp_applied))) return;
    teleport_hash = component_hash(kTeleport);
    teleport_size = info.type_size;
    if (!type_info(types, types.type_by_name(ks(state)), &info) || info.type_size > 4096 ||
        !find_field(types, state, "outsideSafeZoneCountdown", sizeof(int64_t), &countdown_at)) return;
    player_state_hash = component_hash(kPlayerState);
    player_state_size = info.type_size;
}

bool root_layout(const KilnTypesApi& types) {
    constexpr std::string_view root = "keen::ecs::EntityAttachment", offset = "keen::ecs::Offset";
    return check_size(types, root, sizeof(Root)) &&
        check_field(types, root, "attachedToEntityId", 4, offsetof(Root, parent)) &&
        check_field(types, root, "offset", 40, offsetof(Root, local)) &&
        check_field(types, offset, "localOffset", 12, 0) &&
        check_field(types, offset, "worldOffset", 12, 12) &&
        check_field(types, offset, "orientationOffset", 16, 24) &&
        check_size(types, "keen::ecs::CurrentTransform", 56) &&
        types.type_by_name(ks("keen::ecs::PlayerInput")) &&
        types.type_by_name(ks("keen::ecs::SlotAttachment")) &&
        types.type_by_name(ks("keen::ecs::ServerSlotAttachment")) && actor_layout(types);
}

bool enum_is(const KilnTypesApi& types, std::string_view type, std::string_view item, int64_t expected) {
    const auto* handle = types.type_by_name(ks(type));
    KilnTypeInfo info{};
    if (!type_info(types, handle, &info) || info.type_size != 1) return false;
    for (uint32_t i = 0; i < info.field_count; ++i) {
        KilnStr name{};
        int64_t value = 0;
        if (types.type_enum(handle, i, &name, &value) == KILN_OK && name.ptr &&
            std::string_view(name.ptr, name.len) == item) return value == expected;
    }
    return false;
}

bool point_layout(const KilnTypesApi& types) {
    constexpr std::string_view point = "keen::ecs::ServerSlotAttachment";
    constexpr std::string_view graph = "keen::ecs::ServerAnimationGraphSlotComponent";
    KilnTypeInfo graph_info{};
    if (!type_info(types, types.type_by_name(ks(graph)), &graph_info) ||
        graph_info.type_size < sizeof(uint64_t) || graph_info.type_size > 4096 ||
        !find_field(types, graph, "slotsInitialized", sizeof(uint64_t), &graph_initialized) ||
        graph_initialized > graph_info.type_size - sizeof(uint64_t)) return false;
    graph_slots_size = graph_info.type_size;
    return check_size(types, point, sizeof(SlotComponent)) &&
        check_field(types, point, "offset", 40, offsetof(SlotRecipe, local)) &&
        check_field(types, point, "attachmentTarget", 1, offsetof(SlotRecipe, target)) &&
        check_field(types, point, "attachmentSlot", 1, offsetof(SlotRecipe, slot)) &&
        check_field(types, point, "ignoreOrientation", 1, offsetof(SlotRecipe, ignore_orientation)) &&
        check_field(types, point, "attachedToEntityId", 4, offsetof(SlotRecipe, parent)) &&
        (enum_is(types, "AttachmentTarget", "FirstValid", 0) ||
         enum_is(types, "keen::ecs::AttachmentTarget", "FirstValid", 0)) &&
        enum_is(types, "keen::AttachmentSlot", "Root", 0) &&
        enum_is(types, "keen::AttachmentSlot", "Generic19", kSlotCount - 1) &&
        types.type_by_name(ks("keen::ecs::MovingPlatform"));
}

bool tick() { return g_api->on_tick_thread() && !t_in_program; }

KilnResult KILN_CALL open(KilnOwner owner, KilnEntity entity, Key* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner_alive(owner)) return KILN_ERR_REVOKED;
    if (!out || !entity) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    const uint64_t world = game.world();
    if (!lifetime_qualified || !world || !ecs_prod_available()) return KILN_ERR_UNAVAILABLE;
    KilnObjectRef ref{};
    const auto rc = open_entity(entity, world, &ref);
    if (rc != KILN_OK) return rc;
    // kiln.world's lifetime ledger names no incarnation for it (an entity from before coverage, or forgotten): a key
    // could not tell it from a later entity under the id.
    if (ref.generation == lifetime::kNone) return KILN_ERR_UNAVAILABLE;
    uint64_t player = 0;
    if (entity <= kiln::entitystamp::kMaxPlayerId) {
        const Identity result = player_session(entity, player);
        if (result != Identity::Alive)
            return result == Identity::Disconnected ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
    }
    *out = {entity, ref.generation, ref.session, player};
    return KILN_OK;
}

KilnResult KILN_CALL attach(KilnOwner owner, const Request* request, State* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!request || request->size < sizeof(*request) || !out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    *out = lifecycle.attach(owner, *request);
    return KILN_OK;
}

KilnResult KILN_CALL update(KilnOwner owner, KilnHandle handle, const Offset* offset, State* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!offset || !out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    *out = lifecycle.update(owner, handle, *offset);
    return KILN_OK;
}

KilnResult KILN_CALL query(KilnOwner owner, KilnHandle handle, State* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!owner || !out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    const auto state = lifecycle.query(owner, handle);
    if (!owner_alive(owner) && state.state != KILN_ATTACH_ENDED && state.reason != KILN_ATTACH_STALE)
        return KILN_ERR_REVOKED;
    *out = state;
    return KILN_OK;
}

KilnResult KILN_CALL end(KilnOwner owner, KilnHandle handle, State* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    *out = lifecycle.end(owner, handle);
    return KILN_OK;
}

KilnResult KILN_CALL watch(KilnOwner owner, KilnAttachmentWatchFn callback, void* user, KilnHandle* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!out || !callback) return KILN_ERR_INVALID_ARGUMENT;
    if (!owner_alive(owner)) return KILN_ERR_REVOKED;
    *out = lifecycle.watch(owner, callback, user);
    return *out ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

KilnResult KILN_CALL unwatch(KilnOwner owner, KilnHandle handle) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    return lifecycle.unwatch(owner, handle) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL force_end(KilnOwner owner, KilnHandle handle, State* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!owner_alive(owner)) return KILN_ERR_REVOKED;
    *out = lifecycle.force_end(owner, handle);
    return KILN_OK;
}

KilnResult KILN_CALL end_as(KilnOwner owner, KilnHandle handle, uint32_t exit, State* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!out || out->size < sizeof(*out) || exit > KILN_ATTACH_EXIT_LET_GO) return KILN_ERR_INVALID_ARGUMENT;
    *out = lifecycle.end_as(owner, handle, exit);
    return KILN_OK;
}

KilnResult KILN_CALL observe_point(KilnEntity child, KilnAttachmentPointObservation* out) {
    if (!tick()) return KILN_ERR_WRONG_THREAD;
    if (!child || !out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    return lifecycle.observed_point(child, *out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL visual_probe(KilnOwner owner, KilnEntity entity, VisualRig* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    Key key{};
    const auto rc = open(owner, entity, &key);
    if (rc != KILN_OK) return rc;
    return VisualHost{}.rig(key, *out) == Identity::Alive ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

KilnHandle KILN_CALL visual_set(KilnOwner owner, const VisualRig* rig, const VisualGuid* model,
                                uint32_t slot, KilnHandle replace) {
    if (!tick() || !rig || !model || !cap_ready("attachments.visuals")) return 0;
    VisualHost host{};
    return visuals.set(host, owner, *rig, *model, slot, replace);
}

uint32_t KILN_CALL visual_status(KilnOwner owner, KilnHandle handle) {
    if (!tick() || !owner_alive(owner)) return KILN_ATTACH_ENDED;
    return visuals.status(owner, handle);
}

uint32_t KILN_CALL visual_remove(KilnOwner owner, KilnHandle handle) {
    return tick() && owner_alive(owner) && visuals.remove(owner, handle);
}

const VisualApi visual_api{
    {sizeof(VisualApi), 1}, &visual_probe, &visual_set, &visual_status, &visual_remove,
};

bool visual_layout(const KilnTypesApi& types) {
    constexpr std::string_view link = "keen::ecs::DespawnLink";
    link_hash = component_hash("DespawnLink");
    in_range_hash = component_hash("PlayerInRange");
    transient_hash = component_hash("DoNotSave");
    graph_hash = component_hash("AnimationGraphResourceComponent2");
    return F.entities && gf::items::commandCreateEntity::is_resolved() && gf::items::cmdDestroyEntity::is_resolved() &&
        gf::world::getTemplateComponent::is_resolved() &&
        check_size(types, link, sizeof(DeathLink)) &&
        check_field(types, link, "parentEntityId", 4, offsetof(DeathLink, parent)) &&
        check_field(types, link, "despawnOnDeath", 1, offsetof(DeathLink, on_death)) &&
        check_size(types, "keen::ecs::PlayerInRange", 1) &&
        check_size(types, "keen::ecs::DoNotSave", 1) &&
        check_field(types, "keen::ecs::AnimationGraphResourceComponent2", "animationGraph", sizeof(VisualGuid), 0);
}

const KilnAttachmentsApi api = {
    {sizeof(KilnAttachmentsApi), KILN_ATTACHMENTS_VERSION}, &open, &attach, &update, &query, &end, &watch, &unwatch, &force_end,
    &end_as,
};
const KilnAttachmentPointsApi point_api = {
    {sizeof(KilnAttachmentPointsApi), KILN_ATTACHMENT_POINTS_VERSION}, &observe_point,
};

}  // namespace
}  // namespace attachments

// Tick thread: this server world can seat a body (attachments.root).
bool attachments_root_ready() { return attachments::contract_present; }

void attachments_ready() {
    using namespace attachments;
    caps = table<KilnCapsApi>(KILN_CAPS_SERVICE, KILN_CAPS_VERSION);
    owners = table<KilnOwnersInternalApi>(KILN_OWNERS_INTERNAL_SERVICE, KILN_OWNERS_INTERNAL_VERSION);
    players = table<KilnPlayersApi>(KILN_PLAYERS_SERVICE, KILN_PLAYERS_VERSION);
    report("attachments.slot", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "waiting for verified animated slot types");
    report("attachments.visuals", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "waiting for verified visual commands");
    if (g_api->register_service(g_owner, ks(KILN_ATTACHMENTS_SERVICE), &api) != KILN_OK) return;
    g_api->register_service(g_owner, ks(KILN_ATTACHMENT_POINTS_SERVICE), &point_api);
    if (const char* reason = ::kw::lifetime_refusal()) {
        report("attachments.root", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, reason);
        report("attachments.slot", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, reason);
        report("attachments.visuals", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, reason);
        return;
    }
    lifetime_qualified = true;
    const auto constant = [](std::string_view name) {
        int64_t value = -1;
        return g_api->constant(ks(name), &value) == KILN_OK ? value : int64_t{-1};
    };
    rider_hits = constant("world/riderContact.hits");
    hit_entity = constant("queries/hit.entity");
    hit_stride = constant("queries/hit.stride");
    push_found = constant("world/riderContact.found");
    submerge_slot = constant("world/resolve.submerge");
    const auto* types = table<KilnTypesApi>(KILN_TYPES_SERVICE, KILN_TYPES_VERSION);
    if (!owners || !types || !F.programs || !F.queue || !F.write_other || !ecs_prod_available() || !root_layout(*types) ||
        !g_api->feature(ks("world.lifecycle")) || !g_api->feature(ks("tick.wait_jobs"))) {
        report("attachments.root", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
               "root attachment requires verified types, world commands, generations, and drained world lifecycle");
        report("attachments.visuals", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
               "creature visuals require root attachment's verified types, world commands and lifecycle");
        return;
    }
    root_hash = component_hash(kRoot);
    actor_hash = component_hash(kActor);
    transform_hash = component_hash(kTransform);
    player_hash = component_hash(kPlayer);
    slot_hash = component_hash(kSlot);
    server_slot_hash = component_hash(kServerSlot);
    graph_slots_hash = component_hash(kGraphSlots);
    moving_platform_hash = component_hash(kMovingPlatform);
    shape_layout(*types);
    call_layout(*types);

    const bool can_point = point_layout(*types);
    static const std::array write_names{ks(kRoot), ks(kServerSlot)};
    KilnProgramDesc desc{};
    desc.size = sizeof desc;
    desc.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    desc.name = ks("kiln_attachments");
    desc.other_write = {write_names.data(), can_point ? 2u : 1u, 0};
    desc.each = &update_program;
    KilnHandle subscription = 0, lifecycle_subscription = 0;
    if (register_program(g_owner, &desc, &program, false) == KILN_OK &&
        (root_slot = program_slot(program, KILN_SLOT_OTHER_WRITE, write_names[0])) >= 0 &&
        g_api->subscribe_world(g_owner, &on_world_event, nullptr, &lifecycle_subscription) == KILN_OK &&
        g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &pre, nullptr, &subscription) == KILN_OK) {
        visual_layout_ready = can_point && visual_layout(*types) &&
            g_api->register_service(g_owner, ks("kiln.internal.creature_visuals"), &visual_api) == KILN_OK;
        if (can_point) point_slot = program_slot(program, KILN_SLOT_OTHER_WRITE, write_names[1]);
        report("attachments.root", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for the server attachment program");
        if (visual_layout_ready)
            report("attachments.visuals", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for the server world");
        else if (can_point)
            report("attachments.visuals", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, kVisualLayoutMissing);
        else
            report("attachments.visuals", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, kVisualSlotsMissing);
    } else {
        report("attachments.root", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "could not register the attachment program");
        report("attachments.visuals", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "could not register the attachment program");
    }
}

}  // namespace kw
