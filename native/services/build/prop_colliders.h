// SPDX-License-Identifier: MIT
// Authored collider extents. Use kiln.gamedata's reflected, guarded template
// reader. No physics handle, game-memory pointer or renderer is needed.
// See docs/re/build.md, "Prop collider boxes".
#pragma once
#include <cstdio>
#include <cstring>
#include <string_view>
#include <vector>
#include "nlohmann/json.hpp"
#include "services/kiln_gamedata.h"
#include "prop_bounds_core.h"
#include "../visuals/model_ref_core.h"

namespace kpb {

struct Shape {
    enum Kind { BoxShape, Sphere, Capsule, Cylinder } kind{};
    float offset[3]{}, rotation[4]{}, half[3]{}, radius = 0, length = 0;
};

struct Collider {
    bool known = false;
    std::vector<Shape> shapes;
};

// Gamedata decodes blob variants by their reflected names and includes the
// inherited offset and orientation. Reject the whole template on a bad part.
inline Collider decode_collider(std::string_view text) {
    using Json = nlohmann::json;
    auto xyz = [](const Json& v, float* p) {
        for (int i = 0; i < 3; ++i) {
            const auto& a = v.at(i == 0 ? "x" : i == 1 ? "y" : "z");
            if (!a.is_number() || !std::isfinite(p[i] = a.get<float>())) return false;
        }
        return true;
    };
    try {
        const auto root = Json::parse(text, nullptr, false);
        if (root.is_discarded() || root.at("type") != "keen::ecs::ColliderResourceComponent") return {};
        const auto& modes = root.at("value").at("colliders");
        if (!modes.is_array() || modes.size() != 1 || modes[0].at("attachmentSlot") != "Root") return {};
        const auto& shapes = modes[0].at("dataArray");
        if (!shapes.is_array()) return {};
        Collider result{true, {}};
        for (const auto& data : shapes) {
            Shape s{};
            const auto& rot = data.at("orientation");
            if (data.at("enabled") != true || !xyz(data.at("offset"), s.offset) || !xyz(rot, s.rotation) ||
                !rot.at("w").is_number()) return {};
            s.rotation[3] = rot.at("w").get<float>();
            const Rotation orientation(s.rotation);
            if (!std::isfinite(orientation.norm2) || orientation.norm2 <= 1e-12) return {};
            const auto& shape = data.at("shape");
            const auto& kind = data.at("$type");
            if (kind == "BoxColliderData") {
                s.kind = Shape::BoxShape;
                if (!xyz(shape.at("halfSize"), s.half)) return {};
            } else {
                if (kind == "SphereColliderData") s.kind = Shape::Sphere;
                else if (kind == "CapsuleColliderData") s.kind = Shape::Capsule;
                else if (kind == "CylinderColliderData") s.kind = Shape::Cylinder;
                else return {};
                // Gamedata flattens a one-member scalar struct (sphere radius).
                const auto& radius = s.kind == Shape::Sphere && shape.is_number() ? shape : shape.at("radius");
                if (!radius.is_number()) return {};
                s.radius = radius.get<float>();
                if (s.kind != Shape::Sphere) {
                    if (!shape.at("length").is_number()) return {};
                    s.length = shape.at("length").get<float>();
                }
                if (!std::isfinite(s.radius) || s.radius < 0 || !std::isfinite(s.length)) return {};
            }
            result.shapes.push_back(s);
        }
        return result;
    } catch (const Json::exception&) {
        return {};
    }
}

inline Collider read_collider(const KilnGamedataApi* gd, const uint8_t* guid) {
    const auto id = kmr::fnv_guid(guid);
    char key[16]{};
    std::snprintf(key, sizeof key, "0x%08x", id);
    KilnGdEntry entry{};
    entry.size = sizeof entry;
    if (kmr::guid_zero(guid) ||
        gd->find(KILN_GD_TEMPLATES, {key, std::strlen(key)}, &entry) != KILN_OK ||
        entry.size < sizeof entry || entry.section != KILN_GD_TEMPLATES || entry.id != id ||
        std::memcmp(guid, entry.guid, sizeof entry.guid)) return {};
    constexpr std::string_view path = "ColliderResourceComponent";
    std::vector<char> buf(4096);
    for (int attempt = 0; attempt < 2; ++attempt) {
        size_t len = 0;
        const auto rc = gd->get_json(KILN_GD_TEMPLATES, id, {path.data(), path.size()}, buf.data(), buf.size(), &len);
        if (rc == KILN_ERR_BUFFER_TOO_SMALL && len >= buf.size() && len < (size_t{1} << 20)) {
            buf.resize(len + 1);
            continue;
        }
        if (len >= buf.size()) return {};
        const std::string_view text(buf.data(), len);
        // NOT_FOUND can also mean the template's components could not be read.
        if (rc == KILN_ERR_NOT_FOUND && text == R"({"error":"no component ColliderResourceComponent"})")
            return {true, {}};
        return rc == KILN_OK ? decode_collider(text) : Collider{};
    }
    return {};
}

// Box and sphere centres are offsets from the part origin. The axial
// shapes run from the offset along their rotated local +Y by a signed length.
// The game's collider pose uses scale.x uniformly, including the offset.
inline bool shape_box(const Shape& s, const Pose& pose, Box* out) {
    if (!valid_pose(pose)) return false;
    const Rotation part(pose.rot), local(s.rotation);
    const double scale = pose.scale[0];
    for (int a = 0; a < 3; ++a) {
        const double base = pose.pos[a] + scale * part.apply(a, s.offset[0], s.offset[1], s.offset[2]);
        auto axis = [&](int i) {
            return part.apply(a, local.m[0][i], local.m[1][i], local.m[2][i]) / local.norm2;
        };
        double low = base, high = base, reach = s.radius;
        if (s.kind == Shape::BoxShape) {
            // Signed half sizes generate the same eight corners. Compose the
            // rotations first so a rotated part does not inflate a local AABB.
            reach = 0;
            for (int i = 0; i < 3; ++i) reach += std::abs(axis(i) * s.half[i]);
        } else if (s.kind == Shape::Capsule || s.kind == Shape::Cylinder) {
            const double end = base + scale * axis(1) * s.length;
            low = std::min(base, end);
            high = std::max(base, end);
            if (s.kind == Shape::Cylinder) reach *= std::hypot(axis(0), axis(2));
        }
        out->min[a] = low - std::abs(scale) * reach;
        out->max[a] = high + std::abs(scale) * reach;
    }
    return finite3(out->min) && finite3(out->max);
}

}  // namespace kpb
