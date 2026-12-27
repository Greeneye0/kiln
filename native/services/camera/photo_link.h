// SPDX-License-Identifier: MIT
// Private to the two resident client services. Only copied values cross the
// boundary. The renderer argument is borrowed for the current invocation.
#pragma once
#include "kiln_api.h"

namespace kphoto {
inline constexpr char service[] = "kiln.internal.camera.photo";
using Withdraw = void (*)(uint64_t);
struct Pin {
    uint64_t id{}, owner{}, lease{}, revision{};
    uint32_t session{}, player{};
    uint64_t plan{}, after{}, remaining_ms{};
};
struct View {
    int64_t position[3]{};
    float rotation[4]{}, scale[3]{};
    uint32_t padding{};
    float near_plane{}, far_plane{}, fov{};
    uint8_t kind{};
};
struct Cut {
    bool enabled{};
    float height{};
    double floor{};
    double point_x{}, point_z{};
    float rise_x{}, rise_z{};
    double floor_x{}, floor_z{};
    bool operator==(const Cut&) const = default;
};
struct Draw {
    View view{};
    float aspect{};
    uint64_t selection{}, frame{};
    Cut cut{};
};
// busy: the camera's lock was taken at this moment and nothing has withdrawn the photo. Ask again, it is no refusal.
enum class Hold : uint32_t { gone, held, busy };
struct Api {
    KilnServiceHeader header;
    bool (*reserve)(Pin&, Withdraw);
    Hold (*valid)(const Pin&, bool publish);
    void (*release)(uint64_t);
    bool (*selected)(const Pin&, uintptr_t renderer, Draw&);
    bool (*captured)(const Pin&, uintptr_t renderer, const Draw&);
    // The compute pipeline became usable, or the driver declined a variant.
    // This is advisory and never a condition for a cut or photo.
    void (*brick_status)(bool ready){};
};
} // namespace kphoto
