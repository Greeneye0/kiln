// SPDX-License-Identifier: MIT
// gate: binder playerState (observes the accepted player input copy and reads reflected controls)
// gate: raw-function players/InputApplied is a checked post-copy mid-site with a build-specific stack destination and no catalogued entry point
// Observes the server's accepted input copy before gameplay and publishes values scoped to a live connection.
#include <windows.h>

#include <array>
#include <atomic>
#include <cstring>

#include "../../core/src/player_input_bits.h"
#include "game_functions/gameplay.g.h"
#include "kiln_game_enum.hpp"
#include "kiln_hook.hpp"
#include "player_input.h"
#include "player_input_history.h"
#include "services/kiln_caps.h"
#include "services/kiln_labbot.h"
#include "services/kiln_world.h"

namespace kiln::playerstate::input {
namespace {

constexpr std::string_view PlayerInputType = "keen::ecs::PlayerInput";
constexpr std::string_view ClientInputType = "keen::ecs::ClientPlayerInputData";
constexpr std::string_view CameraType = "keen::ecs::ClientCamera";
constexpr std::string_view ButtonType = "keen::ecs::PlayerInputType";
constexpr struct Button {
    std::string_view name;
    uint32_t field;
    std::string_view row;
} Buttons[] = {{"Jump", KILN_PLAYER_INPUT_JUMP, "players.input.jump"},
               {"Sprint", KILN_PLAYER_INPUT_SPRINT, "players.input.sprint"},
               {"Sneak", KILN_PLAYER_INPUT_SNEAK, "players.input.sneak"}};

KilnStr str(std::string_view s) { return {s.data(), s.size()}; }

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnPlayersApi* g_players = nullptr;
const KilnWorldApi* g_components = nullptr;
const KilnLabBotApi* g_lab = nullptr;
kiln::MidHook2 g_applied;

struct Layout {
    uint32_t fields = 0, component_hash = 0;
    uint64_t move = 0, rotation = 0, digital = 0;
    std::array<uint64_t, std::size(Buttons)> digital_bits{};
    // the second button (not one bit: Block's with keyboard and mouse, the aim trigger's on a controller): the device's
    // byte in the component, its keyboard value and the two bits
    uint64_t mode = 0, block_bit = 0, arm_bit = 0;
    int64_t keyboard_mouse = -1;
} g_layout;

// The service table is published before on_ready. Its AnyThread field-mask reader also publishes
// the availability of the already-resolved, immutable input layout and producer tables.
std::atomic<uint32_t> g_fields{0};
uint64_t g_storage = 0, g_clock = 0;
uint64_t g_packet_clock = 0, g_stack_destination = 0;
uintptr_t g_world = 0;
uint64_t g_world_session = 0;
InputHistory g_history;

template <class T>
bool guarded_read(uintptr_t address, T& value) {
    __try {
        std::memcpy(&value, reinterpret_cast<const void*>(address), sizeof value);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool within(uint64_t offset, uint32_t bytes, uint32_t parent) {
    return bytes && offset <= parent && bytes <= parent - offset;
}

struct InputField {
    const KilnType* type = nullptr;
    uint64_t at = 0;
    uint32_t bytes = 0;
    bool overlaps(InputField b) const { return bytes && b.bytes && at < b.at + b.bytes && b.at < at + bytes; }
};

InputField input_field(const KilnTypesApi& types, const KilnType* record, std::string_view name) {
    KilnTypeInfo parent{};
    parent.size = sizeof parent;
    if (!record || types.type_info(record, &parent) != KILN_OK || parent.kind != KILN_TYPE_STRUCT) return {};
    for (uint32_t i = 0; i < parent.field_count; ++i) {
        KilnTypeField f{};
        if (types.type_field(record, i, &f) != KILN_OK || !f.name.ptr || std::string_view(f.name.ptr, f.name.len) != name) continue;
        KilnTypeInfo child{};
        child.size = sizeof child;
        if (!f.type || types.type_info(f.type, &child) != KILN_OK || !within(f.offset, child.type_size, parent.type_size)) return {};
        return {f.type, f.offset, child.type_size};
    }
    return {};
}

// Keep independent controls available. Protect the entire reflected extent of every neighbouring
// field, even when its type changed and the service can no longer interpret it.
bool resolve_offsets(const KilnTypesApi* t, Layout& layout) {
    if (!t || !t->type_field) return false;
    const auto client = input_field(*t, t->type_by_name(str(PlayerInputType)), "fromClient");
    if (!client.type || client.type != t->type_by_name(str(ClientInputType))) return false;
    const auto move = input_field(*t, client.type, "movementStick");
    const auto camera = input_field(*t, client.type, "camera");
    const auto digital = input_field(*t, client.type, "digitalInput");
    if (move.bytes == sizeof(InputValues::move) && move.type == t->type_by_name(str("keen::float2")) &&
        !move.overlaps(camera) && !move.overlaps(digital)) {
        layout.move = client.at + move.at;
        layout.fields |= KILN_PLAYER_INPUT_MOVE;
    }
    if (camera.type && camera.type == t->type_by_name(str(CameraType)) && !camera.overlaps(move) && !camera.overlaps(digital)) {
        const auto rotation = input_field(*t, camera.type, "orientation");
        if (rotation.bytes == sizeof(InputValues::rotation) && rotation.type == t->type_by_name(str("keen::Quaternion"))) {
            layout.rotation = client.at + camera.at + rotation.at;
            layout.fields |= KILN_PLAYER_INPUT_LOOK;
        }
    }
    if (!player_input_mask(*t, digital.type) || digital.overlaps(move) || digital.overlaps(camera)) return false;
    layout.digital = client.at + digital.at;
    return true;
}

void resolve_layout() {
    const KilnTypesApi* t = game_enum::types(g_api);
    if (resolve_offsets(t, g_layout)) {
        const auto* buttons = t->type_by_name(str(ButtonType));
        for (size_t i = 0; i < std::size(Buttons); ++i) {
            const auto index = player_input_index(*t, buttons, Buttons[i].name);
            g_layout.digital_bits[i] = index < 0 ? 0 : uint64_t{1} << index;
            if (g_layout.digital_bits[i]) g_layout.fields |= Buttons[i].field;
        }
        const auto block = player_input_index(*t, buttons, "Block"), arm = player_input_index(*t, buttons, "RangedCombatArm");
        const auto* input = t->type_by_name(str(PlayerInputType));
        const auto client = input_field(*t, input, "fromClient"), mode = input_field(*t, input, "fromClientInputMode");
        const auto keyboard = game_enum::value(t, "keen::InputMode", "KeyboardMouse");
        if (block >= 0 && arm >= 0 && keyboard >= 0 && mode.bytes == 1 && !mode.overlaps(client) &&
            mode.type == t->type_by_name(str("keen::InputMode"))) {
            g_layout.block_bit = uint64_t{1} << block;
            g_layout.arm_bit = uint64_t{1} << arm;
            g_layout.mode = mode.at;
            g_layout.keyboard_mouse = keyboard;
            g_layout.fields |= KILN_PLAYER_INPUT_SECONDARY_BUTTON;
        }
    }
}

void report(std::string_view row, bool on, uint32_t reason, std::string_view detail) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report) return;
    caps->report(g_owner, str(row), on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
        on ? uint32_t{KILN_CAP_REASON_NONE} : reason, on ? KilnStr{} : str(detail));
}

bool on_server() { return g_api->on_world_thread(KILN_WORLD_SERVER); }

bool current_world() {
    return fields() && on_server() && g_world && g_api->world(KILN_WORLD_SERVER) == g_world;
}

bool current_storage(uintptr_t storage) {
    return storage && current_world() && storage == g_world + g_storage;
}

KilnResult live_session(KilnEntity entity, KilnPlayerInputSession& session) {
    if (!entity || entity > KILN_PLAYERS_MAX_SLOTS) return KILN_ERR_NOT_FOUND;
    const uint32_t slot = entity - 1;
    KilnPlayerSlotRaw raw{};
    raw.size = sizeof raw;
    const auto result = g_players->raw_slot(slot, &raw);
    if (result == KILN_ERR_INVALID_ARGUMENT) return KILN_ERR_NOT_FOUND;
    if (result != KILN_OK) return result;
    // State 3 is the game's raw InGame record; the public enum contains a different, translated value.
    constexpr uint32_t InGame = 3;
    if (raw.state != InGame || raw.entity != entity || !raw.handle || (raw.handle & 63u) != slot)
        return KILN_ERR_NOT_FOUND;
    KilnPlayer cached{};
    cached.size = sizeof cached;
    const auto roster = g_players->get(entity, &cached);
    if (roster != KILN_OK) return roster;
    if (!(cached.flags & KILN_PLAYER_FROM_RECORDS) || cached.state != KILN_PLAYER_IN_GAME || cached.handle != raw.handle ||
        cached.account_id != raw.account_id || cached.slot != slot || cached.entity != raw.entity) return KILN_ERR_NOT_FOUND;
    session = {g_world_session, cached.joined_step, entity, raw.handle, raw.peer, 0};
    return KILN_OK;
}

void KILN_CALL on_world_event(const KilnWorldEvent* event, void*) {
    if (event->kind != KILN_WORLD_SERVER) return;
    if (event->event != KILN_WORLD_STARTED && event->event != KILN_WORLD_STOPPING) return;
    g_history.clear();
    g_world = event->event == KILN_WORLD_STARTED ? event->world : 0;
    g_world_session = event->event == KILN_WORLD_STARTED ? event->session : 0;
}

bool step_now(uint64_t& step) {
    KilnTickInfo info{};
    if (g_api->tick_info(&info) != KILN_OK || info.world_kind != KILN_WORLD_SERVER || !info.step) return false;
    step = info.step;
    return true;
}

bool component_input(KilnEntity entity, uintptr_t destination, InputValues& values) {
    uint32_t size = 0;
    const uintptr_t component = reinterpret_cast<uintptr_t>(g_components->component(entity, g_layout.component_hash, &size));
    // A confirmed write with no readable fields must break old holds, just like a short component.
    // A copy to a different known destination isn't this player's sample at all.
    if (!component) {
        values = {};
        return true;
    }
    if (destination && destination != component) return false;
    const uint32_t supported = fields();
    if ((supported & KILN_PLAYER_INPUT_MOVE) && within(g_layout.move, sizeof values.move, size) &&
        guarded_read(component + g_layout.move, values.move)) values.fields |= KILN_PLAYER_INPUT_MOVE;
    if ((supported & KILN_PLAYER_INPUT_LOOK) && within(g_layout.rotation, sizeof values.rotation, size) &&
        guarded_read(component + g_layout.rotation, values.rotation)) values.fields |= KILN_PLAYER_INPUT_LOOK;
    uint64_t held = 0;
    if ((supported & InputHistory::Buttons) && within(g_layout.digital, sizeof held, size) &&
        guarded_read(component + g_layout.digital, held)) {
        values.fields |= supported & InputHistory::Buttons & ~uint32_t{KILN_PLAYER_INPUT_SECONDARY_BUTTON};
        for (size_t i = 0; i < std::size(Buttons); ++i)
            if (held & g_layout.digital_bits[i]) values.held |= Buttons[i].field;
        uint8_t mode = 0;
        if ((supported & KILN_PLAYER_INPUT_SECONDARY_BUTTON) && within(g_layout.mode, sizeof mode, size) &&
            guarded_read(component + g_layout.mode, mode)) {
            values.fields |= KILN_PLAYER_INPUT_SECONDARY_BUTTON;
            if (held & (mode == g_layout.keyboard_mouse ? g_layout.block_bit : g_layout.arm_bit))
                values.held |= KILN_PLAYER_INPUT_SECONDARY_BUTTON;
        }
    }
    return true;
}

// The signature pins the post-copy point and the register producers. The game's queued, time-mapped packet step is
// relative to RSI, and R15D is the engine's current 60 Hz clock. Observe every accepted packet, including unchanged input.
void on_applied(KilnRegisters& registers) {
    if (!current_storage(registers.r14)) return;
    const auto entity = static_cast<KilnEntity>(registers.rbx);
    const auto clock = static_cast<uint32_t>(registers.r15);
    uint32_t packet_clock = 0;
    uint64_t step = 0;
    uintptr_t destination = 0;
    KilnPlayerInputSession session{};
    InputValues values;
    if (!guarded_read(registers.rsi + g_packet_clock, packet_clock) || clock - packet_clock > InputHistory::MaxAgeTicks ||
        !guarded_read(registers.rsp + g_stack_destination, destination) || !destination ||
        live_session(entity, session) != KILN_OK || !step_now(step) || !component_input(entity, destination, values)) return;
    g_history.observe(session, KILN_PLAYER_INPUT_REPLICATED, step, clock, packet_clock, values);
}

// Lab-only producer writes the same component in Pre and reports the exact step and connection of the write.
// Observe after InputApply and before programs. Missing or failed producer writes cannot renew an old sample.
void capture_synthetic(uintptr_t storage) {
    if (!current_storage(storage)) return;
    uint64_t step = 0;
    uint32_t clock = 0;
    if (!step_now(step) || !guarded_read(storage + g_clock, clock)) return;
    std::array<KilnLabBotInfo, KILN_LABBOT_MAX> bots{};
    for (auto& bot : bots) bot.size = sizeof bot;
    uint32_t count = 0;
    if (g_lab->list(bots.data(), static_cast<uint32_t>(bots.size()), &count) != KILN_OK) return;
    for (uint32_t i = 0; i < count && i < bots.size(); ++i) {
        const KilnEntity entity = bots[i].entity;
        KilnPlayerInputSession session{};
        if (live_session(entity, session) != KILN_OK || session.peer != bots[i].machine) continue;
        KilnLabBotDriveSample written{};
        written.size = sizeof written;
        if (g_lab->drive_sample(entity, session.connection, &written) != KILN_OK || written.producer_step != step) continue;
        InputValues values;
        if (component_input(entity, 0, values)) g_history.observe(session, KILN_PLAYER_INPUT_SYNTHETIC, step, clock, clock, values);
    }
}

void on_deliver(gate::functions::gameplay::deliverEvents::BeforeEvent& ev) {
    try {
        capture_synthetic(reinterpret_cast<uintptr_t>(ev.storage));
    } catch (...) {
        // A lab producer failure cannot prevent the game's event dispatch.
    }
}

bool read_constant(std::string_view name, uint64_t& value) {
    int64_t checked = 0;
    if (g_api->constant(str(name), &checked) != KILN_OK || checked <= 0) return false;
    value = static_cast<uint64_t>(checked);
    return true;
}

void install() {
    g_players = static_cast<const KilnPlayersApi*>(g_api->service(str(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    g_components = static_cast<const KilnWorldApi*>(g_api->service(str(KILN_WORLD_SERVICE), 1));
    if (!g_players || g_players->header.size < offsetof(KilnPlayersApi, raw_slot) + sizeof(g_players->raw_slot) ||
        !g_players->raw_slot || !g_players->get || !g_components ||
        g_components->header.size < offsetof(KilnWorldApi, component) + sizeof(g_components->component) ||
        !g_components->component || !g_components->component_hash) return;

    g_layout.component_hash = g_components->component_hash(str("PlayerInput"));
    if (!g_layout.fields || !g_layout.component_hash || !g_api->feature(str("world.lifecycle")) ||
        !g_api->feature(str("players.records")) || !g_api->feature(str("world.entities")) ||
        !read_constant("world.storage", g_storage) || !read_constant("storage.clock", g_clock)) return;
    KilnHandle lifecycle = 0;
    if (g_api->subscribe_world(g_owner, &on_world_event, nullptr, &lifecycle) != KILN_OK) return;

    uintptr_t address = 0;
    if (g_api->feature(str("players.input_capture")) &&
        read_constant("players/input_applied.packet_clock", g_packet_clock) && g_packet_clock <= 0x7f &&
        read_constant("players/input_applied.stack_destination", g_stack_destination) && g_stack_destination <= 0x7f &&
        g_api->symbol(str("players/InputApplied"), &address) == KILN_OK && address)
        g_applied.install_checked(g_api, g_owner, address, &on_applied, "players/InputApplied");

    g_lab = static_cast<const KilnLabBotApi*>(g_api->service(str(KILN_LABBOT_SERVICE), KILN_LABBOT_VERSION));
    bool synthetic = false;
    if (g_lab && g_lab->header.size >= offsetof(KilnLabBotApi, drive_sample) + sizeof(g_lab->drive_sample) &&
        g_lab->list && g_lab->drive_sample && g_api->feature(str("players.client_action_hold")) &&
        gate::functions::gameplay::deliverEvents::is_resolved()) {
        auto sub = gate::functions::gameplay::deliverEvents::before(g_owner, &on_deliver, -10, 0, "players/SyntheticInput");
        if (sub) synthetic = sub.detach() != 0;
    }
    if (g_applied || synthetic) g_fields.store(g_layout.fields, std::memory_order_release);
}
}  // namespace

bool digital_input_offset(const KilnTypesApi* types, size_t& offset) {
    Layout layout{};
    if (!resolve_offsets(types, layout)) return false;
    offset = layout.digital;
    return true;
}

void ready(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    resolve_layout();
    install();
    const uint32_t missing = KILN_CAP_REASON_SYMBOL_MISSING;
    const uint32_t failure = KILN_CAP_REASON_FAULTED;
    const bool capture_mapped = g_api->feature(str("players.input_capture"));
    report("players.input.replicated", static_cast<bool>(g_applied), capture_mapped ? failure : missing,
        capture_mapped ? "server input could not establish the capture hook, live connection records, or world lifecycle" :
                         "the accepted player input copy did not resolve on this build");
    const uint32_t supported = fields();
    report("players.input", supported != 0, g_layout.fields ? failure : missing,
        g_layout.fields ? "no server input producer is available" : "no typed fields resolved in PlayerInput");
    auto field = [&](std::string_view row, uint32_t flag, std::string_view detail) {
        const bool mapped = (g_layout.fields & flag) != 0;
        report(row, (supported & flag) != 0, mapped ? failure : missing, mapped ? "no server input producer is available" : detail);
    };
    field("players.input.move", KILN_PLAYER_INPUT_MOVE, "PlayerInput.fromClient.movementStick is missing, changed type or size, or overlaps another control");
    field("players.input.look", KILN_PLAYER_INPUT_LOOK, "PlayerInput.fromClient.camera.orientation is missing, changed type or size, or overlaps another control");
    for (const auto& button : Buttons)
        field(button.row, button.field, "PlayerInput.fromClient.digitalInput or a unique PlayerInputType bit did not resolve");
    field("players.input.secondary_button", KILN_PLAYER_INPUT_SECONDARY_BUTTON,
          "PlayerInput.fromClientInputMode, or the unique PlayerInputType bit Block or RangedCombatArm, did not resolve");
}

uint32_t KILN_CALL fields() { return g_fields.load(std::memory_order_acquire); }

uint32_t KILN_CALL movement_clock(uint32_t entity, uint32_t connection, uint64_t step, uint32_t clock) {
    return g_history.movement_clock(entity, connection, step, clock);
}

KilnResult KILN_CALL session(KilnEntity entity, KilnPlayerInputSession* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    if (!fields()) return KILN_ERR_UNAVAILABLE;
    if (!on_server()) return KILN_ERR_WRONG_THREAD;
    if (!current_world() || !g_world_session) return KILN_ERR_UNAVAILABLE;
    return live_session(entity, *out);
}

KilnResult KILN_CALL read(const KilnPlayerInputSession* session, KilnPlayerInputSample* out) {
    if (!session || !out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    out->size = sizeof *out;
    if (!fields()) return KILN_OK;
    if (!on_server()) return KILN_ERR_WRONG_THREAD;
    out->status = KILN_PLAYER_INPUT_STALE;
    if (!current_world() || !g_world_session) return KILN_OK;
    uint64_t step = 0;
    uint32_t clock = 0;
    if (!step_now(step) || !guarded_read(g_world + g_storage + g_clock, clock)) {
        out->status = KILN_PLAYER_INPUT_UNAVAILABLE;
        return KILN_OK;
    }
    out->read_step = step;
    if (session->world_session != g_world_session) return KILN_OK;
    KilnPlayerInputSession current{};
    const auto result = live_session(session->entity, current);
    if (result != KILN_OK && result != KILN_ERR_NOT_FOUND) out->status = KILN_PLAYER_INPUT_UNAVAILABLE;
    if (result == KILN_OK && session->connection == current.connection && session->peer == current.peer &&
        session->joined_step == current.joined_step) *out = g_history.read(*session, step, clock);
    return KILN_OK;
}

}  // namespace kiln::playerstate::input
