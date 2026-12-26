// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the drawn place of a rider on their way, around client_entity_attachment)
// The game's side of rider_view.h and rider_seat.h: the component's layout, its list slot, the swap around the program and the
// table that Kiln.Gameplay hands the server's messages to.
#include "rider_view.h"
#include "rider_seat.h"
#include "rider_arrival.h"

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
Seats g_seats;
Arrivals g_arrivals;
std::atomic<int32_t> g_slot{-1};      // EntityAttachment among the program's read names, while the wrap stands
std::atomic<bool> g_faulted{false};
bool g_layout = false, g_published = false, g_told_off = false, g_far_warned = false;
int g_told = 0;                       // ways and seats in kiln.log at Info in this client world; later ones are Debug
constexpr int kTold = 8;

void tell_off(const char* why) {
    if (std::exchange(g_told_off, true)) return;
    KW_W("rider_view: off (%s). Riders on a way and on a slot of the mount are drawn in the server's steps", why);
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

bool stands() { return g_slot.load(std::memory_order_acquire) >= 0 && !g_faulted.load(std::memory_order_acquire); }

KilnResult KILN_CALL glide(uint32_t rider, uint32_t body, const Pose* to, float seconds) {
    if (!to) return KILN_ERR_INVALID_ARGUMENT;
    if (!stands()) return KILN_ERR_UNAVAILABLE;
    // On a slot the way is one with the mount at rest, and its end the new place. The way first: a frame drawn between the two
    // calls begins it at the old place.
    Pose from{};
    const bool seated = g_seats.base(rider, body, &from);
    if (!g_book.glide(rider, body, *to, seconds, clock(), seated ? &from : nullptr)) return KILN_ERR_INVALID_ARGUMENT;
    if (far_pose(*to) && !std::exchange(g_far_warned, true))
        KW_W("rider_view: offset (%.6g, %.6g, %.6g) m exceeds the tested +-1,000,000 m range; far offsets may lose float32 precision on screen",
             to->at[0], to->at[1], to->at[2]);
    if (seated) g_seats.rebase(rider, body, *to);
    return KILN_OK;
}

KilnResult KILN_CALL seat(uint32_t rider, uint32_t body, uint32_t slot, const Pose* rest, const Pose* base, float over) {
    if (!rest || !base) return KILN_ERR_INVALID_ARGUMENT;
    if (!stands()) return KILN_ERR_UNAVAILABLE;
    if (!g_seats.set(rider, body, slot, *rest, *base, over, clock())) return KILN_ERR_INVALID_ARGUMENT;
    if ((far_pose(*rest) || far_pose(*base)) && !std::exchange(g_far_warned, true))
        KW_W("rider_view: seat offset exceeds the tested +-1,000,000 m range; far offsets may lose float32 precision on screen");
    return KILN_OK;
}

KilnResult KILN_CALL ease(uint32_t child, uint32_t parent, uint64_t id, float seconds, float limit, uint32_t curve) {
    if (!child || !parent || child == parent || !id || !std::isfinite(seconds) || seconds < 0 ||
        !std::isfinite(limit) || limit < 0 || curve > 1) return KILN_ERR_INVALID_ARGUMENT;
    if (!stands()) return KILN_ERR_UNAVAILABLE;
    g_arrivals.tell(child, parent, id, seconds, limit, curve, clock());
    return KILN_OK;
}

KilnResult KILN_CALL arrival(uint32_t child, uint64_t id, Arrival* out) {
    if (!out || !child) return KILN_ERR_INVALID_ARGUMENT;
    if (!stands()) return KILN_ERR_UNAVAILABLE;
    *out = g_arrivals.read(child, id);
    return KILN_OK;
}

constexpr Table g_table{{sizeof(Table), 1}, &glide, &seat, &ease, &arrival};

}  // namespace

double (*clock)() = &steady;

void previous(uintptr_t world, TransformReader read) {
    if (g_arrivals.active() && stands()) g_arrivals.previous(world, read, clock());
}

void Swaps::before(KilnGameSlice* slice, const uint64_t* iter, KilnEntity rider, uintptr_t world, SlotReader place_of, TransformReader read) {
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
    if (!sound(sent)) return;
    const double now = clock();
    const uint32_t body = swap.sent.parent;
    uint32_t slot = Seats::kNone;
    Pose at{};
    bool changed = false;
    if (g_seats.count() && g_seats.asks(rider, body, sent, now, &slot, &at)) {
        const Pose base = at;
        g_book.draw(rider, body, base, now, &at);  // on a way too: that one is with the mount at rest
        Pose joint{};
        const bool read = slot != Seats::kNone && place_of(world, body, slot, &joint);
        changed = g_seats.draw(rider, slot, at, sent, read ? &joint : nullptr, now, &drawn);
    } else if (g_book.count()) {
        changed = g_book.draw(rider, body, sent, now, &drawn);
    }
    if (!changed) drawn = sent;
    if (g_arrivals.active() && g_arrivals.draw(rider, body, world, read, now, &drawn)) changed = true;
    if (!changed) return;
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
    return (g_book.count() || g_seats.count() || g_arrivals.active()) && stands();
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
        g_seats.clear();
        g_arrivals.clear();
        tell_off("a fault while swapping a rider's offset");
    }
    for (const Drawn& way : g_book.take(clock())) {
        logf(g_told++ < kTold ? KILN_LOG_INFO : KILN_LOG_DEBUG,
             "rider_view: drew rider %u on %u on a way: %u frames in %.2f s, longest step between two frames %.1f cm "
                    "(as sent: %.1f cm)%s", way.rider, way.body, way.frames, way.seconds, way.step * 100, way.sent_step * 100,
             way.arrived ? "" : ", not to the end");
    }
    for (const Sat& sat : g_seats.take(clock())) {
        logf(g_told++ < kTold ? KILN_LOG_INFO : KILN_LOG_DEBUG,
             "rider_view: drew rider %u on slot %u of %u: %u frames in %.1f s, at most %.1f cm from the server's place, %u frames "
             "in which the slot could not be read", sat.rider, sat.slot, sat.body, sat.frames, sat.seconds, sat.beside * 100,
             sat.blind);
    }
}

void off() {
    g_slot.store(-1, std::memory_order_release);
    g_book.clear();
    g_seats.clear();
    g_arrivals.clear();
    g_told = 0;
    g_far_warned = false;
}

}  // namespace kw::rider_view
