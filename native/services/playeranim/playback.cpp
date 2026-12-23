// SPDX-License-Identifier: MIT
// gate: binder playerAnimation (actor locomotion states and exact owned sequence triggers on the server tick)
#include "playback.h"

#include <cstring>
#include <map>
#include <string_view>

#include "blob.h"
#include "states.h"
#include "../../core/src/entity_stamp.h"
#include "../../core/src/services/animation_sequences.h"
#include "../world/kiln_world_lifetime_internal.h"
#include "services/kiln_abilities.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_players.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace kpa::playback {
namespace {

const KilnApi* api;
const KilnWorldApi* world;
const KilnAbilitiesApi* abilities;
const KilnAssetsApi* assets;
const KilnPlayersApi* players;
const kiln::animation::Bridge* sequences_bridge;
KilnOwner owner;
struct Served {
    Guid id;
    uint32_t duration, state;  // 60 Hz ticks; the id of the state it enters
};
std::map<uint32_t, Served> sequences;  // populated in the resource-ready callback before the first world
uint32_t stop_id;

constexpr const char* kLocomotion = "keen::ecs::DynamicNetworkLocomotion";
constexpr const char* kActor = "keen::ecs::Actor";
constexpr const char* kInput = "keen::ecs::ActorInput";
constexpr const char* kRangedWeapon = "keen::ecs::RangedWeapon";
constexpr const char* kSequence = "keen::actor::ActorSequenceResource";
constexpr const char* kEvent = "keen::actor::SetAnimationEvent";
constexpr const char* kEnableAbility = "keen::actor::EnableAbilityEvent";
constexpr const char* kAbilityFlag = "keen::actor::AbilityFlag";

struct Layout {
    size_t size = 0, idle = 0, moving = 0;
    size_t actor_size = 0, input_size = 0, state = 0, playing = 0, active = 0, context = 0, context_size = 0;
    size_t id = 0, time = 0, call = 0;
    size_t ranged_size = 0, ranged_state = 0;
    uint64_t dead_mask = 0;
    uint64_t ranged_mask = 0;
    uint8_t active_mask = 0;
    uint8_t ranged_holster = 0;
} layout;

KilnStr str(std::string_view s) { return {s.data(), s.size()}; }

// Nonplayer actors: kiln.world's entity lifetime ledger (kiln.internal.world.lifetime, dev.33) gives each entity an
// incarnation, which kiln.world's entity_open then reports as the generation. Every write recaptures and compares it.
const KilnWorldLifetimeInternalApi* lifetime_table() {
    const auto* t = static_cast<const KilnWorldLifetimeInternalApi*>(
        api ? api->service(str(KILN_WORLD_LIFETIME_INTERNAL_SERVICE), KILN_WORLD_LIFETIME_INTERNAL_VERSION) : nullptr);
    return t && t->header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION &&
                   t->header.size >= offsetof(KilnWorldLifetimeInternalApi, ready) + sizeof(t->ready) && t->ready
               ? t
               : nullptr;
}

const char* actor_lifetime_refusal() {
    static thread_local char why[192];
    if (!world || !world->capabilities) return "kiln.world lacks the callbacks for actor capture";
    if (!(world->capabilities() & KILN_WORLD_CAP_ECS_READ)) return "actor capture requires world.ecs_read";
    const auto* t = lifetime_table();
    if (!t) return "kiln.world publishes no entity lifetime ledger (kiln.internal.world.lifetime)";
    why[0] = 0;
    if (t->ready(why, sizeof why) == KILN_OK) return nullptr;
    return why[0] ? why : "kiln.world's entity lifetime ledger does not cover the server world";
}

void report_actor_lifetime() {
    const char* refusal = actor_lifetime_refusal();
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) && caps->report)
        caps->report(owner, str("anim.nonplayer_identity"), refusal ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE,
                     refusal ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_NONE, str(refusal ? refusal : ""));
}

void KILN_CALL world_changed(const KilnCapRow* row, uint32_t, void*) {
    if (row && row->name.ptr && std::string_view(row->name.ptr, row->name.len) == "world.ecs_read")
        report_actor_lifetime();
}

const Field* field(const TypeDb& db, const Type* t, std::string_view name) {
    for (const auto* f : db.all_fields(db.resolve(t)))
        if (f->name == name) return f;
    return nullptr;
}

// Called after offset has bounded both ranges to a reflected component.
bool separate(size_t a, size_t len_a, size_t b, size_t len_b) {
    return a + len_a <= b || b + len_b <= a;
}

// A flag is usable only if both its name and its numeric value are unambiguous.
// An alias could enable locomotion in a pose or let us overwrite another active action.
bool enum_value(const Type* t, std::string_view name, uint64_t* result) {
    if (!t || t->kind != K_ENUM) return false;
    const EnumValue* found = nullptr;
    for (const auto& value : t->values) {
        if (value.name != name) continue;
        if (found) return false;
        found = &value;
    }
    if (!found) return false;
    for (const auto& value : t->values)
        if (&value != found && value.value == found->value) return false;
    *result = found->value;
    return true;
}

uint64_t bit(const TypeDb& db, const char* type, const char* name) {
    uint64_t index;
    return enum_value(db.get(type), name, &index) && index < 64 ? uint64_t{1} << index : 0;
}

// A matching byte width alone does not bind the field to the flags we looked up.
const Type* flag_mask(const TypeDb& db, const char* name, uint32_t kind, size_t width, const char* flags) {
    const auto* mask = db.resolve(db.get(name));
    const auto* values = db.get(flags);
    return mask && mask->kind == kind && mask->size == width && values && values->kind == K_ENUM &&
           db.resolve(mask->inner_t) == values ? mask : nullptr;
}

bool pose_ability_mask(const TypeDb& db, size_t mask_bytes, uint64_t* out) {
    if (mask_bytes == 0 || mask_bytes > 8) return false;
    const uint64_t limit = mask_bytes == 8 ? ~uint64_t{0} : (uint64_t{1} << (mask_bytes * 8)) - 1;
    // Required combat and cancellation abilities: without these, bows/staves/wands/melee cannot trigger or abort a pose.
    // Deliberately exclude locomotion, posture, dodge, glider, climb, and interact flags (CanEvade, CanJump,
    // CanTriggerGlider, CanInteract, CanSprint, CanSneak, CanSit, CanClimb, CanMove, CanRotate): HasAbility checks
    // playbackContext.abilityMask alone for most of them, RideSeats does not hold Dodge, and StartSequence sets
    // AbortViaMovement by default (which makes CanMove abort poses on any move input).
    // No CanCancel either (outside a sequence a player has it only on a wall, to let go): the right mouse button writes CancelAction beside
    // Block, and with it the game stopped the pose and used up Block in one step, so a posed player (a rider) could not aim with that button.
    constexpr const char* required[] = {
        "CanTriggerPrimary",
        "CanTriggerHeavy",
        "CanTriggerSecondary",
        "CanTriggerSpecialAbility",
        "CanExternallyAbortSequence",
    };
    constexpr const char* additional[] = {
        "CanRangedCombatShoot",
        "CanUseTool",
        "CanBlock",
        "CanStandUp",
        "CanAbortSequenceByDeath",
        "CanShowHitReaction",
        "CanChangeCombatTargetOrHardLockCandidate",
        "CanChangeVisceralTarget",
        "CanChangeInteractionTarget",
        "CanChangeBuildingCursor",
        "CanRecharge",
    };
    uint64_t mask = 0;
    for (const char* name : required) {
        const uint64_t b = bit(db, kAbilityFlag, name);
        if (!b || (b & ~limit)) return false;
        mask |= b;
    }
    for (const char* name : additional) {
        const uint64_t b = bit(db, kAbilityFlag, name);
        if (b && !(b & ~limit)) mask |= b;
    }
    *out = mask;
    return true;
}

bool program(std::string_view name, uint32_t qualified, uint64_t session, uint64_t& accepted) {
    if (accepted == session) return true;
    const int32_t index = world->game_program_find(KILN_WORLD_SERVER, str(name));
    uint32_t contract = 0, len = 0;
    if (index < 0) return false;
    const auto rc = world->game_program_contract(KILN_WORLD_SERVER, index, &contract, nullptr, 0, &len);
    if ((rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) || contract != qualified) return false;
    accepted = session;
    return true;
}

KilnResult phase() {
    if (!api || !world) return KILN_ERR_UNAVAILABLE;
    if (!api->on_tick_thread() || world->in_program() || !api->server_world()) return KILN_ERR_WRONG_THREAD;
    return KILN_OK;
}

KilnResult checked(const KilnPaTarget* target) {
    if (!target) return KILN_ERR_INVALID_ARGUMENT;
    KilnPaTarget now{};
    const auto rc = capture(target->entity, &now);
    if (rc != KILN_OK) return rc;
    return now.session == target->session && now.generation == target->generation && now.layout == target->layout &&
           now.player_session == target->player_session ? KILN_OK : KILN_ECS_ERR_STALE;
}

uint8_t* component(KilnEntity e, const char* type, size_t expected) {
    uint32_t size = 0;
    const auto* data = static_cast<const uint8_t*>(world->component(e, fnv1a(type), &size));
    return size == expected ? const_cast<uint8_t*>(data) : nullptr;
}

template<class T> T load(const uint8_t* data, size_t at) {
    T value{};
    std::memcpy(&value, data + at, sizeof value);
    return value;
}

template<class T> void store(uint8_t* data, size_t at, T value) { std::memcpy(data + at, &value, sizeof value); }

bool same(const KilnPaSequence& a, const KilnPaSequence& b) {
    return a.id == b.id && a.time == b.time && a.call == b.call;
}

KilnPaSequence ticket(const uint8_t* runtime) {
    return {load<uint32_t>(runtime, layout.id), load<uint8_t>(runtime, layout.call), load<int64_t>(runtime, layout.time)};
}

bool is_ranged_busy(KilnEntity entity, uint64_t state_flags) {
    if ((state_flags & layout.ranged_mask) != 0) return true;
    uint32_t size = 0;
    const auto* ranged = static_cast<const uint8_t*>(world->component(entity, fnv1a(kRangedWeapon), &size));
    if (!ranged) return false;  // actors without this component can play as usual
    // A present component must positively report Holster before a pose can take over.
    // The actor flags can already be clear while the native animation is easing out.
    return !layout.ranged_size || size != layout.ranged_size ||
           load<uint8_t>(ranged, layout.ranged_state) != layout.ranged_holster;
}

bool registered(uint32_t id) {
    const auto live_world = api->server_world();
    return stop_id && sequences_bridge && live_world && sequences_bridge->ready(stop_id, live_world) &&
           (id == stop_id || sequences_bridge->ready(id, live_world));
}
}  // namespace

KilnResult still(const KilnPaTarget* target) { return checked(target); }

int64_t clock() {
    KilnTickInfo info{};
    info.size = sizeof info;
    return api && api->tick_info && api->tick_info(&info) == KILN_OK && info.clock_period > 0 ? info.clock_period * static_cast<int64_t>(info.clock) : 0;
}

KilnResult KILN_CALL clock_now(int64_t* now) {
    if (!now) return KILN_ERR_INVALID_ARGUMENT;
    if (const auto rc = phase(); rc != KILN_OK) return rc;
    *now = clock();
    return *now > 0 ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

uint32_t start_number(uint32_t sequence) {
    const auto it = sequences.find(sequence);
    return it == sequences.end() ? 0 : start_id(it->second.state);
}

bool active_sequence(const uint8_t* actor, size_t size, KilnPaSequence* out) {
    if (!layout.actor_size || size != layout.actor_size || !(load<uint8_t>(actor, layout.playing) & layout.active_mask)) return false;
    *out = ticket(actor + layout.active);
    return true;
}

void bind(const KilnApi* a, KilnOwner o, const KilnAssetsApi* store, const KilnTypesApi*) {
    api = a;
    owner = o;
    assets = store;
    players = static_cast<const KilnPlayersApi*>(a->service(str(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    if (players && (players->header.size < offsetof(KilnPlayersApi, raw_slot) + sizeof(players->raw_slot) ||
                    !players->get || !players->raw_slot)) players = nullptr;
    world = static_cast<const KilnWorldApi*>(a->service(str(KILN_WORLD_SERVICE), KILN_WORLD_VERSION));
    if (world && (world->header.size < offsetof(KilnWorldApi, entity_open) + sizeof(world->entity_open) ||
                  !world->in_program || !world->entity_open || !world->component ||
                  !world->game_program_find || !world->game_program_contract)) world = nullptr;
    abilities = static_cast<const KilnAbilitiesApi*>(a->service(str(KILN_ABILITIES_SERVICE), KILN_ABILITIES_VERSION));
    if (abilities && (abilities->header.size < offsetof(KilnAbilitiesApi, sequence_play) + sizeof(abilities->sequence_play) ||
                      !abilities->sequence_play))
        abilities = nullptr;
    // on_ready runs in module order. The world table and ledger can already be published
    // while the ECS reader is still waiting for its own on_ready. Recheck its actual bit
    // when that decision arrives. World withdraws dependent rows on ledger suspension.
    if (world && world->capabilities && !(world->capabilities() & KILN_WORLD_CAP_ECS_READ)) {
        const auto* caps = static_cast<const KilnCapsApi*>(api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
        KilnHandle handle{};
        if (caps && caps->header.size >= offsetof(KilnCapsApi, subscribe) + sizeof(caps->subscribe) && caps->subscribe)
            caps->subscribe(owner, &world_changed, nullptr, &handle);
    }
    report_actor_lifetime();
}

void load_layouts(const TypeDb& db) {
    layout = {};
    const auto* loco = db.get(kLocomotion);
    if (loco && offset(db, loco, "currentIdleAnimation", 4, &layout.idle) &&
        offset(db, loco, "currentWalkAnimation", 4, &layout.moving) && separate(layout.idle, 4, layout.moving, 4))
        layout.size = loco->size;

    const auto* actor = db.get(kActor);
    const auto* input = db.get(kInput);
    const auto* context = db.get("keen::actor::ActionSequenceTriggerContext");
    const auto* runtime = db.get("keen::actor::SequenceRuntimeId");
    layout.dead_mask = bit(db, "keen::actor::StateFlag", "Dead");
    const auto aiming = bit(db, "keen::actor::StateFlag", "InRangeCombat");
    const auto preparing = bit(db, "keen::actor::StateFlag", "InRangeCombatPreparing");
    const auto shooting = bit(db, "keen::actor::StateFlag", "InRangeCombatShooting");
    if (!aiming || !preparing || !shooting) return;
    layout.ranged_mask = aiming | preparing | shooting;
    const auto* ranged = db.get(kRangedWeapon);
    const auto* ranged_enum = db.get("keen::ranged_weapon::State");
    uint64_t holster;
    const auto* machine = field(db, ranged, "stateMachine");
    const auto* current = machine ? field(db, machine->t, "currentState") : nullptr;
    if (ranged && current && db.resolve(current->t) == ranged_enum &&
        enum_value(ranged_enum, "Holster", &holster) && holster <= 255 &&
        offset(db, ranged, "stateMachine.currentState", 1, &layout.ranged_state)) {
        layout.ranged_size = ranged->size;
        layout.ranged_holster = static_cast<uint8_t>(holster);
    }
    const auto active = bit(db, "keen::actor::ActionSequenceFlags", "IsActive");
    if (!actor || !input || !context || !runtime || !layout.dead_mask || !active || active > 128) return;
    const auto* state = flag_mask(db, "keen::actor::StateMask", K_BM64, 8, "keen::actor::StateFlag");
    const auto* action = flag_mask(db, "keen::actor::ActionSequenceState", K_BM8, 1, "keen::actor::ActionSequenceFlags");
    if (!state || !action || !offset(db, actor, "currentState", 8, &layout.state, state) ||
        !offset(db, actor, "currentAction.playbackContext.state", 1, &layout.playing, action) ||
        !offset(db, actor, "sequenceRuntimeId", runtime->size, &layout.active, runtime) ||
        !separate(layout.state, 8, layout.playing, 1) ||
        !separate(layout.state, 8, layout.active, runtime->size) ||
        !separate(layout.playing, 1, layout.active, runtime->size) ||
        !offset(db, input, "triggerContext", context->size, &layout.context, context) ||
        !offset(db, context, "sequenceRuntimeId", runtime->size, &layout.id, runtime) || layout.id != 0 ||
        !offset(db, runtime, "sequenceId", 4, &layout.id) ||
        !offset(db, runtime, "triggerTime", 8, &layout.time) ||
        !offset(db, runtime, "callIndex", 1, &layout.call) ||
        !separate(layout.id, 4, layout.time, 8) || !separate(layout.id, 4, layout.call, 1) ||
        !separate(layout.time, 8, layout.call, 1)) return;
    layout.actor_size = actor->size;
    layout.input_size = input->size;
    layout.context_size = context->size;
    layout.active_mask = static_cast<uint8_t>(active);
}

bool register_sequence(const TypeDb& db, const Guid& id, const Guid& state, uint32_t duration, std::string_view name,
                       bool allow_actions) {
    if (!assets || assets->header.size < offsetof(KilnAssetsApi, resource_list) + sizeof(assets->resource_list) ||
        !assets->resource_put || !assets->resource_list || !api || id.zero() || duration == 0 || duration > 216'000)
        return false;
    if (!sequences_bridge)
        sequences_bridge = static_cast<const kiln::animation::Bridge*>(api->service(str(kiln::animation::service), 1));
    if (!sequences_bridge || sequences_bridge->header.size < sizeof(kiln::animation::Bridge) ||
        !sequences_bridge->stage || !sequences_bridge->ready) return false;
    const auto* root = db.get(kSequence);
    const auto* seqs = field(db, root, "subSequences");
    const auto* st = seqs ? db.resolve(seqs->t) : nullptr;
    const auto* sub = st ? db.resolve(st->inner_t) : nullptr;
    const auto* event_array = field(db, sub, "events");
    const auto* ev = db.get(kEvent);
    if (!root || !st || st->kind != K_BLOB_ARRAY || !sub || !event_array || !ev ||
        !field(db, root, "resourceId") || !field(db, sub, "name") || !field(db, sub, "length") ||
        !field(db, sub, "sourceSubSequenceId") || !field(db, sub, "majorDirection") ||
        !field(db, ev, "animationName") || !field(db, ev, "duration") || !field(db, ev, "retriggerAnimation"))
        return false;
    uint64_t ability_mask = 0;
    if (!state.zero() && allow_actions) {
        const auto* enable = db.get(kEnableAbility);
        const auto* mask_type = flag_mask(db, "keen::actor::AbilityMask", K_BM32, 4, kAbilityFlag);
        size_t mask_offset;
        if (!enable || !mask_type || !offset(db, enable, "mask", mask_type->size, &mask_offset, mask_type) ||
            !pose_ability_mask(db, mask_type->size, &ability_mask))
            return false;
    }
    const uint32_t hash = fnv_guid(id);
    if (hash == stop_id && stop_id && state.zero()) return true;  // L11 and player poses share a stop resource
    if (hash == 0 || hash == stop_id || sequences.contains(hash)) return false;
    // The game's registry uses 32-bit ids, even when kiln.assets would accept the full GUID.
    size_t count = 0;
    const auto probe = assets->resource_list(fnv1a(kSequence), nullptr, 0, &count);
    if ((probe != KILN_OK && (probe != KILN_ERR_BUFFER_TOO_SMALL || !count)) || count > 65'536) return false;
    std::vector<KilnAssetKey> keys(count);
    if (count && (assets->resource_list(fnv1a(kSequence), keys.data(), keys.size(), &count) != KILN_OK ||
                  count != keys.size())) return false;
    for (const auto& key : keys)
        if (fnv1a(key.guid, 16) == hash) return false;

    auto sequence = Value::strukt();
    auto action = Value::strukt();
    const uint64_t ns = (uint64_t{duration} * 1'000'000'000) / 60;
    action.set("length", Value::hk(ns));
    action.set("name", Value::text(std::string(name)));
    action.set("sourceSubSequenceId", Value::guid(id));
    // External triggers carry no major direction.
    action.set("majorDirection", Value::text("Invalid"));
    if (!state.zero()) {
        std::vector<Value> events;
        if (allow_actions) {
            Value enable_variant;
            enable_variant.k = VK::Variant;
            enable_variant.s = kEnableAbility;
            auto enable_event = Value::strukt();
            enable_event.set("mask", Value::integer(ability_mask));
            enable_variant.items.emplace_back(std::move(enable_event));
            events.emplace_back(std::move(enable_variant));
        }
        Value variant;
        variant.k = VK::Variant;
        variant.s = kEvent;
        auto event = Value::strukt();
        event.set("duration", Value::hk(ns));
        event.set("animationName", Value::guid(state));
        event.set("retriggerAnimation", Value::boolean(true));
        variant.items.emplace_back(std::move(event));
        events.emplace_back(std::move(variant));
        action.set("events", Value::list(std::move(events)));
    }
    sequence.set("resourceId", Value::guid(id));
    sequence.set("subSequences", Value::list({std::move(action)}));
    const auto bytes = Encoder(db).encode(root, sequence);
    KilnAssetKey key{};
    std::memcpy(key.guid, id.b.data(), id.b.size());
    key.type = fnv1a(kSequence);
    if (assets->resource_put(owner, &key, bytes.data(), bytes.size(), KILN_ASSET_PUT_NEW | KILN_ASSET_PUT_PIN) != KILN_OK)
        return false;
    if (sequences_bridge->stage(key.guid) != KILN_OK) return false;
    if (state.zero()) stop_id = hash;
    else sequences.emplace(hash, Served{id, duration, fnv_guid(state)});
    return true;
}

KilnResult KILN_CALL capture(KilnEntity entity, KilnPaTarget* target) {
    if (!target || !entity) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = phase(); rc != KILN_OK) return rc;
    // Every write and its cleanup recaptures. Only the lifetime ledger's incarnation distinguishes two actors under one
    // id, even with the same layout and animation state.
    const bool actor = entity > kiln::entitystamp::kMaxPlayerId;
    if (actor && actor_lifetime_refusal()) return KILN_ERR_UNAVAILABLE;
    KilnObjectRef result{};
    if (auto rc = world->entity_open(owner, owner, KILN_WORLD_SERVER, 0, entity, &result); rc != KILN_OK) return rc;
    if (!result.session || !result.layout_stamp) return KILN_ERR_UNAVAILABLE;
    // No incarnation (an actor from before the ledger covered the world, or forgotten): nothing can tell it from a later
    // actor under the id.
    if (actor && result.generation == 0) return KILN_ERR_UNAVAILABLE;
    uint64_t player_session = 0;
    if (entity <= kiln::entitystamp::kMaxPlayerId) {
        KilnPlayer player{};
        player.size = sizeof(player);
        if (!players || players->get(entity, &player) != KILN_OK ||
            !(player.flags & KILN_PLAYER_FROM_RECORDS) || player.entity != entity ||
            player.state != KILN_PLAYER_IN_GAME || !player.handle)
            return KILN_ERR_NOT_FOUND;
        // get() is the last Pre scan. A slot may already belong to a different
        // connection before joined_step advances, including during cleanup.
        KilnPlayerSlotRaw live{};
        live.size = sizeof live;
        if (auto rc = players->raw_slot(player.slot, &live); rc != KILN_OK) return rc;
        if (live.state != 3 || live.entity != entity || live.handle != player.handle || live.account_id != player.account_id)
            return KILN_ERR_NOT_FOUND;
        player_session = kiln::entitystamp::player(player.handle, player.joined_step);
    }
    *target = {entity, result.generation, result.session, result.layout_stamp, player_session};
    return KILN_OK;
}

KilnResult KILN_CALL locomotion(const KilnPaTarget* target, uint32_t* idle, uint32_t* moving,
                               const uint32_t* new_idle, const uint32_t* new_moving) {
    if (!idle || !moving || bool(new_idle) != bool(new_moving)) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = checked(target); rc != KILN_OK) return rc;
    // Verified descriptor for the builds with this data path. No raw write on a different descriptor.
    static uint64_t qualified_session = 0;
    if (!layout.size || !program("locomotion_animation", 0xd318945f, target->session, qualified_session)) return KILN_ERR_UNAVAILABLE;
    auto* loco = component(target->entity, kLocomotion, layout.size);
    if (!loco) return KILN_ERR_NOT_FOUND;
    const auto previous_idle = load<uint32_t>(loco, layout.idle);
    const auto previous_moving = load<uint32_t>(loco, layout.moving);
    if (new_idle) {
        store(loco, layout.idle, *new_idle);
        store(loco, layout.moving, *new_moving);
    }
    *idle = previous_idle;
    *moving = previous_moving;
    return KILN_OK;
}

KilnResult KILN_CALL sequence_asset(const uint8_t guid[16], uint32_t* duration) {
    if (!guid || !duration) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = phase(); rc != KILN_OK) return rc;
    if (!stop_id) return KILN_ERR_UNAVAILABLE;
    const auto it = sequences.find(fnv1a(guid, 16));
    if (it == sequences.end() || std::memcmp(it->second.id.b.data(), guid, 16)) return KILN_ERR_NOT_FOUND;
    if (!registered(it->first)) return KILN_ERR_UNAVAILABLE;
    *duration = it->second.duration;
    return KILN_OK;
}

KilnResult KILN_CALL sequence_frame(const KilnPaTarget* target, KilnPaFrame* frame) {
    if (!frame) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = checked(target); rc != KILN_OK) return rc;
    static uint64_t qualified_session = 0;
    if (!layout.input_size || !abilities || !api->feature(str("abilities.sequences")) ||
        !program("actor_animation", 0xbf5abdf2, target->session, qualified_session)) return KILN_ERR_UNAVAILABLE;
    const auto* input = component(target->entity, kInput, layout.input_size);
    const auto* actor = component(target->entity, kActor, layout.actor_size);
    if (!input || !actor) return KILN_ERR_NOT_FOUND;
    const uint64_t state_flags = load<uint64_t>(actor, layout.state);
    const bool seq_active = (load<uint8_t>(actor, layout.playing) & layout.active_mask) != 0;
    const bool ranged_busy = is_ranged_busy(target->entity, state_flags);
    *frame = {};
    frame->active = seq_active ? ticket(actor + layout.active) : KilnPaSequence{};
    frame->pending = ticket(input + layout.context);
    frame->dead = (state_flags & layout.dead_mask) != 0;
    frame->playing = (seq_active || ranged_busy) ? 1u : 0u;
    return KILN_OK;
}

KilnResult KILN_CALL sequence_change(const KilnPaTarget* target, uint32_t sequence, const KilnPaSequence* expected,
                                     KilnPaSequence* queued) {
    if (!target || !expected || !queued || (!sequence && !expected->id)) return KILN_ERR_INVALID_ARGUMENT;
    // Resource readiness populates the registry before the first server tick.
    if (auto rc = phase(); rc != KILN_OK) return rc;
    if (!stop_id || (sequence && !sequences.contains(sequence)) || (expected->id && !sequences.contains(expected->id)))
        return KILN_ERR_INVALID_ARGUMENT;
    KilnPaFrame frame{};
    if (auto rc = sequence_frame(target, &frame); rc != KILN_OK) return rc;
    auto* input = component(target->entity, kInput, layout.input_size);
    const auto* actor = component(target->entity, kActor, layout.actor_size);
    if (!input || !actor) return KILN_ERR_NOT_FOUND;
    if (!sequence && expected->id && same(frame.pending, *expected)) {
        // The game's clear-input step clears the same context, leaving the call counter alone.
        std::memset(input + layout.context, 0, layout.context_size);
        if (!frame.playing || !same(frame.active, *expected)) {
            *queued = {};
            return KILN_OK;
        }
        frame.pending = {};
    }
    if (frame.pending.id || frame.dead) return KILN_ECS_ERR_CONFLICT;
    if (sequence && is_ranged_busy(target->entity, load<uint64_t>(actor, layout.state)))
        return KILN_ECS_ERR_CONFLICT;
    if (expected->id ? !same(frame.active, *expected) || !frame.playing : frame.playing)
        return KILN_ECS_ERR_CONFLICT;
    const uint32_t requested = sequence ? sequence : stop_id;
    if (!registered(requested)) return KILN_ERR_UNAVAILABLE;
    if (auto rc = abilities->sequence_play(target->entity, requested, KILN_SEQUENCE_TRIGGER_ABORT_OVERRIDE); rc != KILN_OK)
        return rc;
    const auto result = ticket(input + layout.context);
    if (result.id != requested) return KILN_ERR_INTERNAL;
    *queued = result;
    return KILN_OK;
}

}  // namespace kpa::playback
