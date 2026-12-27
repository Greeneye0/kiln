// SPDX-License-Identifier: MIT
// Host fixtures for the input copy, event observer and action consumers. All frame pointers are live host memory.
#include <cassert>
#include <cstdio>
#include "../../items/tests/gf_test_shim.h"
#include "../player_input.cpp"
#include "../action_holds.cpp"

namespace gf = kiln::gate::functions;
namespace input = kiln::playerstate::input;
namespace holds = kiln::actionholds;

struct KilnType { uint32_t kind, size, count; };

namespace {
constexpr uint64_t Jump = 1ull << 32, Sprint = 1ull << 33, Glide = 1ull << 34, Other = 1ull << 35;
constexpr uint64_t Block = 1ull << 40, Arm = 1ull << 41;
constexpr uint32_t Buttons = KILN_PLAYER_INPUT_JUMP | KILN_PLAYER_INPUT_SPRINT;
struct Controls {
    float move[2]{0.5f, 0};
    uint64_t digital{};
    uint8_t mode{};  // keen::InputMode: 0 keyboard and mouse, 1 a controller
} controls[2];
struct Storage { uint8_t kind = KILN_WORLD_SERVER; uint32_t clock = 100; };
struct World { uintptr_t pad{}; Storage storage; } world;
uint64_t step = 10, written = step;
bool missing = false;
uint64_t live_account = 7;
KilnApi api{};
KilnPlayersApi players{};
KilnWorldApi components{};
KilnLabBotApi lab{};
KilnWorldEventFn lifecycle{};
std::string_view view(KilnStr s) { return {s.ptr, s.len}; }
uintptr_t addr(const void* p) { return reinterpret_cast<uintptr_t>(p); }

void setup() {
    gf_test_shim::bind();
    players.header.size = sizeof players;
    players.get = [](KilnEntity entity, KilnPlayer* out) -> KilnResult {
        out->state = KILN_PLAYER_IN_GAME;
        out->flags = KILN_PLAYER_FROM_RECORDS;
        out->slot = entity - 1;
        out->handle = 64 + out->slot;
        out->entity = entity;
        out->joined_step = 1;
        out->account_id = 7;
        return KILN_OK;
    };
    players.raw_slot = [](uint32_t slot, KilnPlayerSlotRaw* out) -> KilnResult {
        out->state = 3;
        out->entity = slot + 1;
        out->handle = 64 + slot;
        out->peer = 128 + slot;
        out->account_id = live_account;
        return KILN_OK;
    };
    components.header.size = sizeof components;
    components.component_hash = [](KilnStr name) { return view(name) == "PlayerInput" ? 42u : 0u; };
    components.component = [](KilnEntity entity, uint32_t hash, uint32_t* size) -> const void* {
        assert(entity >= 1 && entity <= 2 && hash == 42);
        if (missing) return nullptr;
        *size = sizeof(Controls);
        return &controls[entity - 1];
    };
    lab.header.size = sizeof lab;
    lab.list = [](KilnLabBotInfo* out, uint32_t cap, uint32_t* count) -> KilnResult {
        assert(cap);
        out->entity = 2;
        out->machine = 129;
        *count = 1;
        return KILN_OK;
    };
    lab.drive_sample = [](KilnEntity entity, uint32_t connection, KilnLabBotDriveSample* out) -> KilnResult {
        assert(entity == 2 && connection == 65);
        out->producer_step = written;
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        if (view(name) == KILN_PLAYERS_SERVICE) return &players;
        if (view(name) == KILN_WORLD_SERVICE) return &components;
        if (view(name) == KILN_LABBOT_SERVICE) return &lab;
        return nullptr;
    };
    api.feature = [](KilnStr name) { return view(name) != "players.input_capture"; };
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        if (view(name) == "world.storage") *out = offsetof(World, storage);
        else if (view(name) == "storage.clock") *out = offsetof(Storage, clock);
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void*, KilnHandle* out) -> KilnResult {
        lifecycle = fn;
        *out = 1;
        return KILN_OK;
    };
    api.world = [](uint32_t) { return addr(&world); };
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_SERVER; };
    api.tick_info = [](KilnTickInfo* out) -> KilnResult {
        out->world_kind = KILN_WORLD_SERVER;
        out->step = step;
        return KILN_OK;
    };
    api.session = [](KilnSessionInfo* out) -> KilnResult {
        out->state = KILN_SESSION_HOST;
        out->worlds[KILN_WORLD_SERVER] = addr(&world);
        out->sessions[KILN_WORLD_SERVER] = 1;
        return KILN_OK;
    };
}

void reflected_buttons() {
    static KilnType raw{KILN_TYPE_STRUCT, 40, 2}, client{KILN_TYPE_STRUCT, 32, 3};
    static KilnType input_mode{KILN_TYPE_ENUM, 1, 2};
    static KilnType camera{KILN_TYPE_STRUCT, 16, 1}, quat{KILN_TYPE_STRUCT, 16, 0}, stick{KILN_TYPE_STRUCT, 8, 0};
    static KilnType digital{KILN_TYPE_TYPEDEF, 8, 0}, mask{KILN_TYPE_BITMASK64, 8, 0}, other{KILN_TYPE_ENUM, 1, 9};
    static KilnType consumed{KILN_TYPE_STRUCT, 8, 1}, consumer{KILN_TYPE_STRUCT, 8, 1};
    static KilnType word{KILN_TYPE_U64, 8, 0}, buttons{KILN_TYPE_ENUM, 1, 11};
    static const KilnType *raw_bits = &digital, *logical_bits = &digital, *mask_enum = &buttons;
    static const KilnType *axes = &stick, *rotation = &quat, *from = &client;
    static bool alias = false;
    static uint64_t digital_offset = 8;
    static KilnTypesApi types{};
    types.header.size = sizeof types;
    types.type_by_name = [](KilnStr name) -> const KilnType* {
        if (view(name) == input::PlayerInputType) return &raw;
        if (view(name) == input::ClientInputType) return &client;
        if (view(name) == input::ButtonType) return &buttons;
        if (view(name) == input::CameraType) return &camera;
        if (view(name) == "keen::Quaternion") return &quat;
        if (view(name) == "keen::float2") return &stick;
        if (view(name) == "keen::ecs::PlayerDigitalInput") return &digital;
        if (view(name) == "keen::ecs::ServerConsumedPlayerInput") return &consumed;
        if (view(name) == "keen::InputMode") return &input_mode;
        return nullptr;
    };
    types.type_info = [](const KilnType* type, KilnTypeInfo* info) -> KilnResult {
        if (!type) return KILN_ERR_NOT_FOUND;
        info->kind = type->kind;
        info->type_size = type->size;
        info->field_count = type->count;
        info->inner = type == &digital ? &mask : type == &mask ? mask_enum : nullptr;
        return KILN_OK;
    };
    types.type_field = [](const KilnType* type, uint32_t i, KilnTypeField* out) -> KilnResult {
        if (type == &raw && !i) { out->name = input::str("fromClient"); out->type = from; }
        else if (type == &raw) { out->name = input::str("fromClientInputMode"); out->offset = 32; out->type = &input_mode; }
        else if (type == &client) {
            out->name = input::str(i == 2 ? "camera" : i ? "digitalInput" : "movementStick");
            out->offset = i == 2 ? 16 : i ? digital_offset : 0;
            out->type = i == 2 ? &camera : i ? raw_bits : axes;
        } else if (type == &camera) { out->name = input::str("orientation"); out->type = rotation; }
        else if (type == &consumed) { out->name = input::str("inputConsumer"); out->type = &consumer; }
        else if (type == &consumer) { out->name = input::str("logicalStates"); out->type = logical_bits; }
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    types.type_enum = [](const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        if (type == &input_mode) {
            if (i >= 2) return KILN_ERR_NOT_FOUND;
            *name = input::str(i ? "Gamepad" : "KeyboardMouse");
            *value = i;
            return KILN_OK;
        }
        constexpr const char* names[]{"Jump", "Sprint", "Sneak", "Evade", "Glider", "DiveAscend", "DiveDescend", "Walk", "Other",
                                      "Block", "RangedCombatArm"};
        if (i >= std::size(names)) return KILN_ERR_NOT_FOUND;
        *name = input::str(names[i]);
        *value = alias && i == 8 ? 0 : i;
        return KILN_OK;
    };
    KilnApi reflection{};
    reflection.service = [](KilnStr name, uint32_t) -> const void* {
        return view(name) == KILN_TYPES_SERVICE ? &types : nullptr;
    };
    reflection.constant = [](KilnStr, int64_t* out) -> KilnResult { *out = 8; return KILN_OK; };
    input::g_api = holds::g_api = &reflection;
    for (bool duplicate : {false, true}) {
        alias = duplicate;
        input::g_layout = {};
        input::resolve_layout();
        holds::FrameLayout layout{};
        assert(holds::bind_frame_layout(layout));
        assert(layout.dodge && layout.glide && (input::g_layout.fields & KILN_PLAYER_INPUT_SPRINT));
        assert(bool(input::g_layout.fields & KILN_PLAYER_INPUT_JUMP) == !duplicate);
        assert(bool(layout.move) == !duplicate);
    }
    // The field names, widths, offsets and enum entries still match. Their declared types must match too.
    alias = false;
    const auto mapped = [](uint32_t expected, bool admit_holds) {
        input::g_layout = {};
        input::resolve_layout();
        holds::FrameLayout layout{};
        const bool bound = holds::bind_frame_layout(layout);
        if (input::g_layout.fields == expected && bound == admit_holds) return true;
        std::fprintf(stderr, "input fields %u (expected %u), holds %d (expected %d)\n",
                     input::g_layout.fields, expected, bound, admit_holds);
        return false;
    };
    constexpr uint32_t analog = KILN_PLAYER_INPUT_MOVE | KILN_PLAYER_INPUT_LOOK;
    constexpr uint32_t all = analog | kiln::playerstate::InputHistory::Buttons;
    assert(mapped(all, true));
    raw_bits = &word;
    bool valid = mapped(analog, false);
    raw_bits = &digital;
    mask_enum = &other;
    valid &= mapped(analog, false);
    mask_enum = &buttons;
    logical_bits = &word;
    valid &= mapped(all, false);
    logical_bits = &digital;
    axes = &word;
    valid &= mapped(all & ~KILN_PLAYER_INPUT_MOVE, true);
    axes = &stick;
    rotation = &camera;
    valid &= mapped(all & ~KILN_PLAYER_INPUT_LOOK, true);
    rotation = &quat;
    KilnType unrelated{KILN_TYPE_STRUCT, 32, 0};
    from = &unrelated;
    valid &= mapped(0, false);
    from = &client;
    assert(valid);
    // Both fields still fit the enclosing record, but the same bytes cannot
    // be both the second movement axis and a set of pressed buttons.
    alias = false;
    digital_offset = 4;
    input::g_layout = {};
    input::resolve_layout();
    assert(!(input::g_layout.fields & (KILN_PLAYER_INPUT_MOVE | kiln::playerstate::InputHistory::Buttons)));
    holds::FrameLayout overlapping{};
    assert(!holds::bind_frame_layout(overlapping));
    input::g_layout = {};
    input::g_api = holds::g_api = &api;
}

// The server's read of the second button: Block with keyboard and mouse, the aim trigger on a controller.
void second_button() {
    constexpr uint32_t Second = KILN_PLAYER_INPUT_SECONDARY_BUTTON;
    input::g_layout.fields |= Second;
    input::g_fields.store(input::g_layout.fields);
    input::g_layout.mode = offsetof(Controls, mode);
    input::g_layout.keyboard_mouse = 0;
    input::g_layout.block_bit = Block;
    input::g_layout.arm_bit = Arm;
    for (const uint8_t mode : {uint8_t{0}, uint8_t{1}})
        for (const uint64_t keys : {uint64_t{0}, Block, Arm, Block | Arm}) {
            controls[0].mode = mode;
            controls[0].digital = keys;
            kiln::playerstate::InputValues got{};
            assert(input::component_input(1, 0, got));
            const bool down = keys & (mode ? Arm : Block);
            if (!(got.fields & Second) || bool(got.held & Second) != down) {
                std::fprintf(stderr, "second button: mode %u keys %llx: held %u\n", mode,
                             static_cast<unsigned long long>(keys), got.held);
                std::abort();
            }
        }
}

void capture() {
    unsigned deliveries = 0;
    auto deliver = gf::gameplay::deliverEvents::set_fake([&](void* storage, uint64_t a, uint64_t b, uint64_t c) {
        assert(storage == &world.storage && a == 4 && b == 5 && c == 6);
        ++deliveries;
        return uint64_t{99};
    });
    input::g_api = &api;
    input::g_owner = 7;
    input::g_layout.fields = KILN_PLAYER_INPUT_MOVE | Buttons;
    input::g_layout.digital = offsetof(Controls, digital);
    input::g_layout.digital_bits = {Jump, Sprint, 0};
    gf_test_shim::state().fail_nth_sub = 1;
    input::install();
    assert(!input::fields());
    gf_test_shim::state().fail_nth_sub = 0;
    input::install();
    assert(input::fields() == input::g_layout.fields);
    KilnWorldEvent start{sizeof start, KILN_WORLD_STARTED, KILN_WORLD_SERVER, 1, addr(&world)};
    lifecycle(&start, nullptr);
    KilnPlayerInputSession sessions[2]{};
    assert(input::session(1, &sessions[0]) == KILN_OK && input::session(2, &sessions[1]) == KILN_OK);
    auto read = [&](int i) {
        KilnPlayerInputSample sample{};
        sample.size = sizeof sample;
        assert(input::read(&sessions[i], &sample) == KILN_OK);
        return sample;
    };
    auto frame = [&](uint64_t keys, uintptr_t storage = addr(&world.storage), uintptr_t destination = addr(&controls[0])) {
        written = ++step;
        ++world.storage.clock;
        for (auto& control : controls) control.digital = keys;
        KilnRegisters r{};
        r.r14 = storage;
        r.rbx = 1;
        r.r15 = world.storage.clock;
        r.rsi = addr(&world.storage.clock);
        r.rsp = addr(&destination);
        input::on_applied(r);
        const auto before = deliveries;
        const auto result = gf::gameplay::deliverEvents::invoke_for_test(&world.storage, 4, 5, 6);
        assert(result.ok() && result.value == 99 && deliveries == before + 1);
    };
    frame(0);
    frame(Jump | Sprint);
    assert(read(0).source == KILN_PLAYER_INPUT_REPLICATED && read(1).source == KILN_PLAYER_INPUT_SYNTHETIC);
    for (int i : {0, 1}) assert(read(i).pressed == Buttons && read(i).move[0] == 0.5f);
    // Between a record change and the next roster scan, the previous connection must not see held input.
    live_account = 8;
    KilnPlayerInputSession pending{};
    assert(input::session(1, &pending) == KILN_ERR_NOT_FOUND);
    assert(read(0).status == KILN_PLAYER_INPUT_STALE && !read(0).held);
    live_account = 7;
    const auto accepted = step;
    frame(0, addr(&world));
    frame(0, 0);
    frame(0, addr(&world.storage), addr(&controls[1]));
    assert(read(0).sample_step == accepted && read(0).held == Buttons);
    frame(Jump | Sprint);
    missing = true;
    frame(Jump | Sprint);
    for (int i : {0, 1}) {
        const auto lost = read(i);
        assert(lost.status == KILN_PLAYER_INPUT_UNAVAILABLE && lost.sample_step == step);
        assert(!lost.fields && !lost.held && !lost.pressed && !lost.released && !lost.move[0]);
    }
    missing = false;
    frame(Jump | Sprint);
    for (int i : {0, 1}) assert(read(i).status == KILN_PLAYER_INPUT_FRESH && !read(i).held);
    frame(0);
    for (int i : {0, 1}) assert(!read(i).released);
    frame(Jump);
    for (int i : {0, 1}) assert(read(i).pressed == KILN_PLAYER_INPUT_JUMP);
    step += 2;
    const auto result = gf::gameplay::deliverEvents::invoke_for_test(&world.storage, 4, 5, 6);
    assert(result.ok() && result.value == 99 && read(1).status == KILN_PLAYER_INPUT_STALE);
    assert(read(0).status == KILN_PLAYER_INPUT_FRESH);
    written = step;
    input::capture_synthetic(0);
    assert(read(1).status == KILN_PLAYER_INPUT_STALE);
}

void consumers() {
    constexpr uint64_t Evade = 1ull << 36, Undo = 1ull << 37, Primary = 1ull << 38, Context = 1ull << 39;
    struct Cursor { uint32_t building; uint8_t dismantle; } cursor{};
    KilnOwnersInternalApi owners{};
    owners.grants = [](KilnOwner, uint32_t* out) -> KilnResult { *out = 1; return KILN_OK; };
    KilnClientApi client{};
    client.state = [](KilnClientState* out) -> KilnResult {
        out->session = KILN_SESSION_HOST;
        out->local_player = 1;
        return KILN_OK;
    };
    holds::g_api = &api;
    holds::g_owner = 7;
    holds::g_players = &players;
    holds::g_owners = &owners;
    holds::g_client = &client;
    holds::g_installed = holds::All;
    holds::g_storage_kind = offsetof(Storage, kind);
    holds::g_world_storage = offsetof(World, storage);
    holds::g_layout.digital_input = offsetof(Controls, digital);
    holds::g_layout.consumed_slot = sizeof(uintptr_t);
    holds::g_layout.move = Jump | Sprint;
    holds::g_layout.glide = Glide;
    holds::g_layout.dodge = Evade;
    holds::g_layout.cursor_slot = 2 * sizeof(uintptr_t);
    holds::g_layout.dismantle_method = offsetof(Cursor, dismantle);
    holds::g_layout.building = Undo;
    holds::g_layout.building_primary = Primary;
    holds::g_layout.building_context = Context;
    holds::g_layout.edges = Jump | Glide | Evade | Undo | Primary | Context;
    const auto* storage = reinterpret_cast<const uint8_t*>(&world.storage);
    uintptr_t job = addr(&storage);
    KilnEntity entity = 1;
    bool resolved = true;
    unsigned calls = 0;
    auto current = gf::world::currentEntityId::set_fake([&](void* ctx, void* out) {
        assert(ctx == &job);
        ++calls;
        *static_cast<KilnEntity*>(out) = entity;
        return resolved ? out : nullptr;
    });
    auto frame = [&](uint64_t raw, uint64_t expected, bool move, bool glide) {
        Controls physical{{1, 0}, raw};
        uint64_t logical = raw;
        uintptr_t slots[]{addr(&physical), addr(&logical), addr(&cursor)};
        KilnRegisters r{};
        r.rbx = r.r13 = addr(&job);
        r.rbp = addr(slots);
        r.xmm0.bytes[0] = r.xmm2.bytes[0] = 1;
        r.rcx = 0x101;
        holds::on_frame(r);
        holds::on_movement(r);
        holds::on_glider(r);
        assert(physical.digital == raw && logical == expected);
        assert(r.xmm0.bytes[0] == move && r.xmm2.bytes[0] == move);
        assert(r.rcx == (glide ? 0x101u : 0x100u));
    };
    constexpr auto all = Jump | Sprint | Glide | Other;
    frame(all, all, true, true);
    assert(!calls);
    const auto stamp = kiln::entitystamp::player(64, 1);
    uint32_t machine = 0;
    KilnPlayer cached{};
    assert(holds::current_player(1, cached) && holds::player_machine(cached, machine));
    live_account = 8;
    assert(!holds::player_machine(cached, machine));
    live_account = 7;
    KilnHandle both = 0, glide = 0;
    KilnWorldApi phases{};
    holds::g_world = &phases;
    assert(holds::acquire(11, 1, stamp, holds::Move, &both) == KILN_ERR_WRONG_THREAD && !both);
    phases.in_program = []() -> uint32_t { return 1; };
    assert(holds::acquire(11, 1, stamp, holds::Move, &both) == KILN_ERR_WRONG_THREAD && !both);
    phases.in_program = []() -> uint32_t { return 0; };
    assert(holds::acquire(11, 1, stamp, holds::Move | holds::Glide, &both) == KILN_OK);
    assert(holds::acquire(22, 1, stamp, holds::Glide, &glide) == KILN_OK);
    // A host has no remote projection to validate its slot. Its live record still has to match the roster.
    live_account = 8;
    uint32_t installed = 1;
    assert(holds::is_installed(11, both, &installed) == KILN_OK && !installed);
    KilnHandle stale = 0;
    assert(holds::acquire(11, 1, stamp, holds::Move, &stale) == KILN_ERR_NOT_FOUND && !stale);
    live_account = 7;
    assert(holds::is_installed(11, both, &installed) == KILN_OK && installed);
    resolved = false;
    frame(all, all, true, true);
    resolved = true;
    frame(all, Other, false, false);
    entity = 2;
    frame(all, all, true, true);
    entity = 1;
    assert(holds::release(22, both) == KILN_ERR_INVALID_ARGUMENT);
    assert(holds::release(11, both) == KILN_OK && holds::release(11, both) == KILN_OK);
    frame(all, Sprint | Other, true, false);
    // kiln.rules' NoGlider hooks the same instruction (playerHolds/GliderHint is rules/GliderAllowed). Both only ever
    // turn cl, the game's "may open the glider", into "no": either order gives the same answer, and when one of the two
    // ends the other's "no" stands (falls_hook_test.cpp has the NoGlider side).
    auto glider = [&](uintptr_t rcx) {
        KilnRegisters r{};
        r.rbx = addr(&job);
        r.rcx = rcx;
        holds::on_glider(r);
        return r.rcx;
    };
    assert(glider(0xabcd01) == 0xabcd00 && glider(0xabcd00) == 0xabcd00);  // held: after NoGlider's "no" too
    holds::on_owner_retiring(22, nullptr);
    assert(glider(0xabcd01) == 0xabcd01 && glider(0xabcd00) == 0xabcd00);  // released: NoGlider's "no" stands
    frame(all, Sprint | Other, true, true);
    frame(0, 0, true, true);
    assert(!holds::g_active.load());
    frame(all, all, true, true);

    // Primary and contextual keys also perform ordinary actions outside the building cursor.
    constexpr auto actions = Primary | Context | Evade | Undo;
    KilnHandle build = 0, dodge = 0;
    assert(holds::acquire(11, 1, stamp, holds::Build, &build) == KILN_OK);
    assert(holds::acquire(22, 1, stamp, holds::Dodge, &dodge) == KILN_OK);
    frame(actions, Primary | Context, true, true);
    cursor.building = 1;
    frame(actions, Context, true, true);
    cursor.dismantle = 1;
    frame(actions, 0, true, true);
    assert(holds::release(22, dodge) == KILN_OK);
    frame(actions, 0, true, true);
    frame(0, 0, true, true);
    frame(actions, Evade, true, true);
    assert(holds::release(11, build) == KILN_OK);
    frame(0, 0, true, true);
    frame(actions, actions, true, true);

    // 1.0 extended gates: Attack, Cast, Block (LetFinish vs Cut), UseItem, and Cut cancellation
    constexpr uint64_t BlockBit = 1ull << 30;
    holds::g_layout.block = BlockBit;
    holds::g_layout.edges |= BlockBit;
    holds::g_layout.pcas_ctx = 0;
    holds::g_layout.pcas_consumed = 8;
    holds::g_layout.pcas_actor = 16;
    holds::g_layout.pcas_actor_input = 24;
    holds::g_layout.pcas_item_reg = 32;
    holds::g_layout.actor_pb_state = 0;
    holds::g_layout.actor_trigger_type = 2;
    holds::g_layout.actor_used_item = 4;
    holds::g_layout.item_slot = 0;
    holds::g_layout.weapon_type = 0;
    holds::g_layout.has_ranged_layout = true;
    holds::g_layout.has_item_slot = true;
    holds::g_layout.has_actor_layout = true;
    holds::g_cut_installed = true;
    holds::g_consumable_skip = 0x1001;
    holds::g_weapon_skip = 0x1002;
    holds::g_special_ability_skip = 0x1003;

    struct FakeActor { uint8_t state; uint8_t pad; uint16_t trigger; uint32_t item_id; } actor{};
    struct FakeItem { uint8_t slot; } sword{1}, potion{36}, spell{7};
    uint64_t pcas_logical = 0;
    static void* fake_ai_ptr = nullptr;
    static int cancel_calls = 0;
    int fake_ai_obj = 0;
    fake_ai_ptr = &fake_ai_obj;
    holds::g_actor_slot_get = [](void* slot) -> void* { return *static_cast<void**>(slot); };
    holds::g_actor_input_write = [](void* slot) -> void* { return *static_cast<void**>(slot); };
    holds::g_cancel_action = [](void* ai) {
        assert(ai == fake_ai_ptr);
        ++cancel_calls;
    };
    int fake_reg = 0;
    auto item_find = gf::content::itemRegistryFind::set_fake([&](uint32_t id, void* reg) -> void* {
        assert(reg == &fake_reg);
        if (id == 100) return &sword;
        if (id == 200) return &potion;
        if (id == 300) return &spell;
        return nullptr;
    });
    uintptr_t pcas_frame[5]{addr(&job), addr(&pcas_logical), addr(&actor), addr(&fake_ai_obj), addr(&fake_reg)};

    // ConsumableStart skipped only when UseItem is held
    KilnHandle use_hold = 0;
    assert(holds::acquire_ex(11, 1, stamp, holds::UseItem, KILN_PLAYER_HOLD_FLAG_NONE, &use_hold) == KILN_OK);
    {
        KilnRegisters r{};
        r.rbp = addr(pcas_frame);
        r.rip = 0x500;
        holds::on_consumable_start(r);
        assert(r.rip == holds::g_consumable_skip);
        // WeaponStart with sword is NOT skipped by UseItem hold
        r.rip = 0x500;
        r.rsi = addr(&sword);
        holds::on_weapon_start(r);
        assert(r.rip == 0x500);
    }
    assert(holds::release(11, use_hold) == KILN_OK);

    // Block LetFinish: active block continues; non-blocking clears Block logical bit; Cut cancels active block
    KilnHandle blk_let = 0;
    assert(holds::acquire_ex(11, 1, stamp, holds::Block, KILN_PLAYER_HOLD_FLAG_NONE, &blk_let) == KILN_OK);
    {
        actor = {1, 0, holds::g_layout.trigger_ids.block, 0};  // already blocking
        pcas_logical = BlockBit | Other;
        KilnRegisters r{};
        r.rbp = addr(pcas_frame);
        cancel_calls = 0;
        holds::on_action_cut(r);
        assert(pcas_logical == (BlockBit | Other) && cancel_calls == 0);  // LetFinish preserves active block

        actor = {0, 0, 0, 0};  // not blocking -> new block suppressed
        pcas_logical = BlockBit | Other;
        holds::on_action_cut(r);
        assert(pcas_logical == Other && cancel_calls == 0);
    }
    assert(holds::release(11, blk_let) == KILN_OK);

    // Cut: cancels running Attack/Cast/Block/UseItem, NEVER cancels HitReaction (20), forces Ranged holster
    KilnHandle cut_all = 0;
    assert(holds::acquire_ex(11, 1, stamp, holds::All, KILN_PLAYER_HOLD_FLAG_CUT_RUNNING, &cut_all) == KILN_OK);
    {
        KilnRegisters r{};
        r.rbp = addr(pcas_frame);
        cancel_calls = 0;
        actor = {1, 0, holds::g_layout.trigger_ids.primary, 100};  // melee swing -> cancelled
        holds::on_action_cut(r);
        assert(cancel_calls == 1);

        actor = {1, 0, holds::g_layout.trigger_ids.primary, 200};  // consumable -> cancelled
        holds::on_action_cut(r);
        assert(cancel_calls == 2);

        actor = {1, 0, 20, 0};  // HitReaction (LongStun stagger) -> NEVER cancelled!
        holds::on_action_cut(r);
        assert(cancel_calls == 2);

        // RangedUpdate with Staff + Cut -> forces holster (r14b = 1) and clears input
        uint8_t ranged_state = holds::g_layout.ranged_ids.state_aim_and_charge;
        uint8_t ranged_in[4] = {1, 1, 1, 1};
        uint8_t weapon_params = holds::g_layout.ranged_ids.staff;
        KilnRegisters rr{};
        rr.r12 = addr(&job);
        rr.rcx = addr(&ranged_state);
        rr.rdx = addr(ranged_in);
        rr.r8 = addr(&weapon_params);
        rr.r14 = 0;
        holds::on_ranged(rr);
        assert((rr.r14 & 0xff) == 1 && ranged_in[0] == 0 && ranged_in[1] == 0);

        r.rip = 0x600;
        holds::on_special_ability(r);
        assert(r.rip == holds::g_special_ability_skip);
    }
    assert(holds::release(11, cut_all) == KILN_OK);

    // The special ability is Attack's, also after a staff was the last ranged weapon.
    for (const uint32_t held : {holds::Cast, holds::Attack}) {
        KilnHandle one = 0;
        assert(holds::acquire_ex(11, 1, stamp, held, KILN_PLAYER_HOLD_FLAG_NONE, &one) == KILN_OK);
        KilnRegisters r{};
        r.rbp = addr(pcas_frame);
        r.rip = 0x600;
        holds::on_special_ability(r);
        assert(r.rip == (held == holds::Attack ? holds::g_special_ability_skip : 0x600));
        assert(holds::release(11, one) == KILN_OK);
    }

    // A block turned away by one let-finish hold is not remembered by the next one.
    for (int round = 0; round < 2; ++round) {
        KilnHandle one = 0;
        assert(holds::acquire_ex(11, 1, stamp, holds::Block, KILN_PLAYER_HOLD_FLAG_NONE, &one) == KILN_OK);
        for (auto& kind : holds::g_keys) assert(!kind[0].block_blocked);
        actor = {0, 0, 0, 0};
        pcas_logical = BlockBit | Other;
        KilnRegisters r{};
        r.rbp = addr(pcas_frame);
        holds::on_action_cut(r);
        assert(pcas_logical == Other);
        assert(holds::release(11, one) == KILN_OK);
    }
    // A remote player whose own game is still connecting: the server holds at once, and that game gets the same hold
    // when it is ready. A hold their game has to take part in is refused until then.
    {
        static uint32_t peer = 0;
        holds::g_client = nullptr;  // a dedicated server: nobody is local
        holds::g_peer_mask.store([](KilnEntity, uint32_t) -> uint32_t { return peer; });
        KilnHandle attack = 0, move = 0;
        assert(holds::acquire_ex(11, 1, stamp, holds::Move, KILN_PLAYER_HOLD_FLAG_NONE, &move) == KILN_ERR_UNAVAILABLE && !move);
        assert(holds::acquire_ex(11, 1, stamp, holds::Attack, KILN_PLAYER_HOLD_FLAG_CUT_RUNNING, &attack) == KILN_OK);
        assert(holds::is_installed(11, attack, &installed) == KILN_OK && installed);  // the server's own gate is all there is
        holds::g_bridge.store(33);
        peer = holds::All;
        uint64_t of_world = 0, newest = 0;
        uint32_t cut = 0;
        assert(holds::server_state_ex(33, 1, stamp, machine, &of_world, &newest, &cut) == holds::Attack);
        assert(of_world == 1 && newest == attack && cut == holds::Attack);
        assert(holds::is_installed(11, attack, &installed) == KILN_OK && !installed);  // theirs has not said so yet
        assert(holds::server_confirm(33, 1, stamp, machine, of_world, newest, holds::Attack) == KILN_OK);
        assert(holds::is_installed(11, attack, &installed) == KILN_OK && installed);
        assert(holds::release(11, attack) == KILN_OK);
        holds::g_bridge.store(0);
        holds::g_peer_mask.store(nullptr);
        holds::g_client = &client;
    }
    // Clean up any rearming state from Block
    frame(0, 0, true, true);
    assert(!holds::g_active.load());
}
} // namespace

int main() {
    setup();
    reflected_buttons();
    consumers();
    capture();
    second_button();
    std::puts("input callback checks passed");
}
