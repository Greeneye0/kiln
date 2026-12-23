// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the drawn place of a rider on their way, around client_entity_attachment)
// The game's side of rider_view.h: the component's layout, its list slot, the swap around the program and the table that
// Kiln.Gameplay hands the server's message to.
#include "rider_view.h"

#include <chrono>
#include <cstddef>
#include <cstring>
#include <string_view>

#include "ai_target_layout.h"
#include "world_internal.h"
#include "wraps.h"

namespace kw::rider_view {
namespace {

constexpr char kService[] = "kiln.internal.rider_view";

double steady() {
    return std::chrono::duration<double>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

Book g_book;
std::atomic<int32_t> g_slot{-1};      // EntityAttachment among the program's read names, while the wrap stands
std::atomic<bool> g_faulted{false};
bool g_layout = false, g_published = false, g_told_off = false;
int g_told = 0;                       // ways in kiln.log at Info in this client world; later ones are Debug
constexpr int kTold = 8;

void tell_off(const char* why) {
    if (std::exchange(g_told_off, true)) return;
    KW_W("rider_view: off (%s). Riders who are moved with a duration are drawn in the server's steps", why);
}

bool float_lanes(const KilnTypesApi* types, const aitarget::reflect::Type& type, std::string_view lanes) {
    using namespace aitarget::reflect;
    if (!type.handle || type.info.kind != KILN_TYPE_STRUCT || type.info.type_size != lanes.size() * 4) return false;
    for (size_t i = 0; i < lanes.size(); ++i) {
        Type lane;
        size_t at = 0;
        if (!field(types, type, lanes.substr(i, 1), &at, &lane) || at != i * 4 || !scalar(types, lane, KILN_TYPE_F32, 4))
            return false;
    }
    return true;
}

// EntityAttachment is { EntityId attachedToEntityId; Offset { float3 local, world; Quaternion } } on every known build.
bool layout_fits(const KilnTypesApi* types) {
    using namespace aitarget::reflect;
    if (!types || types->header.size < offsetof(KilnTypesApi, type_field) + sizeof(types->type_field) ||
        !types->type_by_name || !types->type_info || !types->type_field) return false;
    const Type attachment = named(types, "keen::ecs::EntityAttachment");
    Type id, offset, position, orientation;
    size_t id_at = 0, offset_at = 0, position_at = 0, orientation_at = 0;
    return attachment.handle && attachment.info.kind == KILN_TYPE_STRUCT && attachment.info.type_size == sizeof(Attachment) &&
        field(types, attachment, "attachedToEntityId", &id_at, &id) && id_at == offsetof(Attachment, parent) &&
        scalar(types, id, KILN_TYPE_U32, 4) &&
        field(types, attachment, "offset", &offset_at, &offset) && offset.info.kind == KILN_TYPE_STRUCT &&
        field(types, offset, "localOffset", &position_at, &position) && offset_at + position_at == offsetof(Attachment, local) &&
        float_lanes(types, position, "xyz") &&
        field(types, offset, "orientationOffset", &orientation_at, &orientation) &&
        offset_at + orientation_at == offsetof(Attachment, turn) &&
        float_lanes(types, orientation, "xyzw");
}

KilnResult KILN_CALL glide(uint32_t rider, uint32_t body, const Pose* to, float seconds) {
    if (!to) return KILN_ERR_INVALID_ARGUMENT;
    if (g_slot.load(std::memory_order_acquire) < 0 || g_faulted.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    return g_book.glide(rider, body, *to, seconds, clock()) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}

constexpr Table g_table{{sizeof(Table), 1}, &glide};

}  // namespace

double (*clock)() = &steady;

void Swaps::before(KilnGameSlice* slice, const uint64_t* iter, KilnEntity rider) {
    uint32_t size = 0;
    uint8_t writable = 0;
    void* place = game_slice_slot(slice, iter, KILN_GAME_LIST_READ, g_slot.load(std::memory_order_acquire), &size, &writable);
    if (!place || size != sizeof(Attachment)) return;
    Swap swap{place, {}, {}};
    if (!seh_copy(&swap.sent, place, sizeof swap.sent)) {
        g_faulted.store(true, std::memory_order_release);
        return;
    }
    Pose sent{}, drawn{};
    std::memcpy(sent.at, swap.sent.local, sizeof sent.at);
    std::memcpy(sent.turn, swap.sent.turn, sizeof sent.turn);
    if (!sound(sent) || !g_book.draw(rider, swap.sent.parent, sent, clock(), &drawn)) return;
    swap.drawn = swap.sent;
    std::memcpy(swap.drawn.local, drawn.at, sizeof drawn.at);
    std::memcpy(swap.drawn.turn, drawn.turn, sizeof drawn.turn);
    swaps_.push_back(swap);  // before the write: what is written is always put back
    if (!seh_copy(place, &swap.drawn, sizeof swap.drawn)) g_faulted.store(true, std::memory_order_release);
}

void Swaps::put_back() {
    for (const Swap& swap : swaps_) {
        Attachment now{};
        // Only what is still ours: the program doesn't write it, but nothing here may undo somebody else's change.
        if (!seh_copy(&now, swap.place, sizeof now) ||
            (std::memcmp(&now, &swap.drawn, sizeof now) == 0 && !seh_copy(swap.place, &swap.sent, sizeof swap.sent)))
            g_faulted.store(true, std::memory_order_release);
    }
    swaps_.clear();
}

bool drawing() {
    return g_book.count() && g_slot.load(std::memory_order_acquire) >= 0 && !g_faulted.load(std::memory_order_acquire);
}

void ready() {
    off();
    g_faulted.store(false, std::memory_order_release);
    g_told_off = false;
    g_layout = layout_fits(program_types());
    if (!g_layout) {
        tell_off("the game's EntityAttachment isn't the one Kiln knows");
        return;
    }
    if (!g_published) {
        g_published = g_api->register_service &&
            g_api->register_service(g_owner, kstr(kService), &g_table) == KILN_OK;
        if (!g_published) tell_off("its table could not be published");
    }
}

void session(int32_t program) {
    if (!g_layout || !g_published || g_faulted.load(std::memory_order_acquire)) return;
    KilnStr names[16]{};
    const int32_t count = std::min(game_program_list(KILN_WORLD_CLIENT, program, KILN_GAME_LIST_READ, names, 16), 16);
    for (int32_t i = 0; i < count; ++i) {
        const std::string_view name = sv(names[i]);
        if (name != "EntityAttachment" && name != "keen::ecs::EntityAttachment") continue;
        g_slot.store(i, std::memory_order_release);
        return;
    }
    tell_off("client_entity_attachment doesn't read EntityAttachment");
}

void tick() {
    if (g_faulted.load(std::memory_order_acquire) && g_slot.exchange(-1, std::memory_order_acq_rel) >= 0) {
        g_book.clear();
        tell_off("a fault while swapping a rider's offset");
    }
    for (const Drawn& way : g_book.take(clock())) {
        logf(g_told++ < kTold ? KILN_LOG_INFO : KILN_LOG_DEBUG,
             "rider_view: drew rider %u on %u on a way: %u frames in %.2f s, longest step between two frames %.1f cm "
                    "(as sent: %.1f cm)%s", way.rider, way.body, way.frames, way.seconds, way.step * 100, way.sent_step * 100,
             way.arrived ? "" : ", not to the end");
    }
}

void off() {
    g_slot.store(-1, std::memory_order_release);
    g_book.clear();
    g_told = 0;
}

}  // namespace kw::rider_view
