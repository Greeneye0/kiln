// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.build's kept collider shapes: a template resource's bytes are copied and compared, never written)
// Authored collider extents. Use kiln.gamedata's reflected, guarded template
// reader. No physics handle or renderer is needed. Shapes stay between calls (KeptColliders), checked against the
// template's resource bytes. See docs/re/build.md, "Prop collider boxes".
#pragma once
#include <array>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <string_view>
#include <utility>
#include <vector>
#include "nlohmann/json.hpp"
#include "services/kiln_assets.h"
#include "services/kiln_gamedata.h"
#include "prop_bounds_core.h"
#include "../visuals/model_ref_core.h"

namespace kpb {
struct Shape {
    enum Kind : int { BoxShape, Sphere, Capsule, Cylinder } kind{};
    float offset[3]{}, rotation[4]{}, half[3]{}, radius = 0, length = 0;
};

// known: `shapes` is the body, at the part's origin. bounded: every shape reads, but the template hangs them on another
// slot or has several modes, so only how far they can be from the part is known. Neither: nothing is known.
struct Collider {
    bool known = false;
    std::vector<Shape> shapes;
    bool bounded = false;
    double reach = 0;  // bounded: the furthest point of any shape, of any mode, from its slot; metres at scale 1
};

// The furthest point of a shape from the origin its offset is from, however the two are turned.
inline double shape_reach(const Shape& s) {
    const double at = std::hypot(double{s.offset[0]}, double{s.offset[1]}, double{s.offset[2]});
    if (s.kind == Shape::BoxShape) return at + std::hypot(double{s.half[0]}, double{s.half[1]}, double{s.half[2]});
    return at + std::fabs(double{s.length}) + s.radius;
}

// Gamedata decodes blob variants by their reflected names and includes the
// inherited offset and orientation. Reject the whole template on a bad part.
// Only a lone Root mode can be placed. Any other body that reads is bounded.
inline Collider decode_collider(std::string_view text) {
    using Json = nlohmann::json;
    auto num = [](const Json& a, float* p) {
        if (!a.is_number()) return false;
        const double v = a.get<double>();
        if (!std::isfinite(v) || std::fabs(v) > static_cast<double>(std::numeric_limits<float>::max())) return false;
        *p = static_cast<float>(v);
        return true;
    };
    auto xyz = [&](const Json& v, float* p) {
        for (int i = 0; i < 3; ++i)
            if (!num(v.at(i == 0 ? "x" : i == 1 ? "y" : "z"), &p[i])) return false;
        return true;
    };
    try {
        const auto root = Json::parse(text, nullptr, false);
        if (root.is_discarded() || root.at("type") != "keen::ecs::ColliderResourceComponent") return {};
        const auto& modes = root.at("value").at("colliders");
        if (!modes.is_array() || modes.empty()) return {};
        const bool placeable = modes.size() == 1 && modes[0].at("attachmentSlot") == "Root";
        Collider result{};
        result.known = placeable;
        result.bounded = !placeable;
        for (const auto& mode : modes) {
            const auto& shapes = mode.at("dataArray");
            if (!shapes.is_array()) return {};
            for (const auto& data : shapes) {
                Shape s{};
                const auto& rot = data.at("orientation");
                if (data.at("enabled") != true || !xyz(data.at("offset"), s.offset) || !xyz(rot, s.rotation) ||
                    !num(rot.at("w"), &s.rotation[3])) return {};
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
                    if (!num(radius, &s.radius) || s.radius < 0) return {};
                    if (s.kind != Shape::Sphere)
                        if (!num(shape.at("length"), &s.length)) return {};
                }
                if (placeable) result.shapes.push_back(s);
                else result.reach = std::max(result.reach, shape_reach(s));
            }
        }
        return result;
    } catch (const Json::exception&) {
        return {};
    }
}

// The template's kiln.gamedata entry: its resource in game memory. kiln.gamedata lands a data edit that still waits for
// the entry before it answers (its reads do).
inline bool find_template(const KilnGamedataApi* gd, const uint8_t* guid, KilnGdEntry* entry) {
    const auto id = kmr::fnv_guid(guid);
    char key[16]{};
    std::snprintf(key, sizeof key, "0x%08x", id);
    *entry = {};
    entry->size = sizeof *entry;
    return !kmr::guid_zero(guid) &&
           gd->find(KILN_GD_TEMPLATES, {key, std::strlen(key)}, entry) == KILN_OK &&
           entry->size >= sizeof *entry && entry->section == KILN_GD_TEMPLATES && entry->id == id &&
           !std::memcmp(guid, entry->guid, sizeof entry->guid);
}

inline Collider read_collider(const KilnGamedataApi* gd, uint32_t id) {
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

// A template's shapes, kept between calls. Nothing announces a change of a template's data (kiln.gamedata has no change
// event, and another loader may write game memory itself), so an entry is used only while the template's resource still
// holds the bytes it was read from, at the address kiln.gamedata reads it at. A collider's values and list headers all
// lie inside that resource, so a data edit, its revert, a waiting Gate write, a clone's fields or a new world's other
// data changes those bytes. A bounded answer is kept like a known one; a fully unknown one never is. Tick thread only.
class KeptColliders {
public:
    using Copy = bool (*)(void* dst, const void* src, size_t n);  // a guarded read of game memory

    explicit KeptColliders(Copy copy) : copy_(copy) {}

    // The entries of an earlier world are dropped (nothing would check wrong against them; this frees them).
    void world(uint64_t session) {
        if (session != session_) entries_.clear();
        session_ = session;
    }

    // `assets` may be null: then nothing is kept and every call reads again.
    Collider read(const KilnGamedataApi* gd, const KilnAssetsApi* assets, const uint8_t* guid) {
        KilnGdEntry entry{};
        if (!find_template(gd, guid, &entry)) return {};
        std::array<uint8_t, 16> key{};
        std::memcpy(key.data(), guid, key.size());
        if (const auto it = entries_.find(key); it != entries_.end()) {
            if (it->second.address == entry.address && holds(entry.address, it->second.bytes)) return it->second.collider;
            entries_.erase(it);
        }
        // Copied before the read, compared after it: an entry never pairs an answer with other bytes.
        auto bytes = resource(assets, guid, entry.address);
        Collider c = read_collider(gd, entry.id);
        if ((c.known || c.bounded) && !bytes.empty() && holds(entry.address, bytes))
            entries_.emplace(key, Entry{entry.address, std::move(bytes), c});
        return c;
    }

private:
    struct Entry {
        uint64_t address = 0;
        std::vector<uint8_t> bytes;
        Collider collider;
    };

    // The template's whole resource, only when kiln.assets serves it at the address kiln.gamedata reads (else its size is
    // unknown: an override put after the world started).
    std::vector<uint8_t> resource(const KilnAssetsApi* assets, const uint8_t* guid, uint64_t address) const {
        if (!assets || assets->header.size < offsetof(KilnAssetsApi, resource_data) + sizeof assets->resource_data ||
            !assets->resource_data) return {};
        KilnAssetKey key{};
        std::memcpy(key.guid, guid, sizeof key.guid);
        key.type = type_hash("keen::ecs::TemplateResource");
        const void* data = nullptr;
        size_t size = 0;
        if (assets->resource_data(&key, &data, &size) != KILN_OK || !data || !size || size > kLargest ||
            reinterpret_cast<uintptr_t>(data) != address) return {};
        std::vector<uint8_t> bytes(size);
        if (!copy_(bytes.data(), data, size)) return {};
        return bytes;
    }

    bool holds(uint64_t address, const std::vector<uint8_t>& bytes) {
        now_.resize(bytes.size());
        return copy_(now_.data(), reinterpret_cast<const void*>(static_cast<uintptr_t>(address)), bytes.size()) &&
               !std::memcmp(now_.data(), bytes.data(), bytes.size());
    }

    // FNV-1a-32 of a qualified type name (KilnAssetKey.type).
    static constexpr uint32_t type_hash(std::string_view name) {
        uint32_t h = 0x811c9dc5u;
        for (unsigned char c : name) h = (h ^ c) * 0x01000193u;
        return h;
    }

    static constexpr size_t kLargest = size_t{1} << 20;
    Copy copy_;
    uint64_t session_ = 0;
    std::map<std::array<uint8_t, 16>, Entry> entries_;
    std::vector<uint8_t> now_;
};

// Where a slot can be from the origin of its part, in metres at scale 1. A margin, far past the models that carry such
// colliders (docs/re/build.md, "Prop collider boxes").
// kiln-game-value: not a game value: Kiln's own margin over the models measured on Hotfix 9
inline constexpr double kSlotReach = 10.0;

// The cube around a part that holds a bounded collider, wherever on the body its slot is and however it is turned. The
// widest scale axis counts: a slot sits in the model's frame, where each axis may be scaled.
inline bool reach_box(double reach, const Pose& pose, Box* out) {
    if (!valid_pose(pose)) return false;
    const double r = (kSlotReach + reach) * std::max({std::fabs(double{pose.scale[0]}), std::fabs(double{pose.scale[1]}),
                                                      std::fabs(double{pose.scale[2]})});
    for (int a = 0; a < 3; ++a) out->min[a] = pose.pos[a] - r, out->max[a] = pose.pos[a] + r;
    return finite3(out->min) && finite3(out->max);
}

// Box and sphere centres are offsets from the part origin. The axial
// shapes run from the offset along their rotated local +Y by a signed length.
// The game's collider pose uses scale.x uniformly, including the offset.
inline bool shape_box(const Shape& s, const Pose& pose, Box* out) {
    if (!valid_pose(pose)) return false;
    const Rotation part(pose.rot), local(s.rotation);
    if (!std::isfinite(local.norm2) || local.norm2 <= 1e-12) return false;
    for (float c : s.offset)
        if (!std::isfinite(c)) return false;
    if (s.kind == Shape::BoxShape) {
        for (float h : s.half)
            if (!std::isfinite(h)) return false;
    } else if (s.kind == Shape::Sphere || s.kind == Shape::Capsule || s.kind == Shape::Cylinder) {
        if (!std::isfinite(s.radius) || s.radius < 0 ||
            (s.kind != Shape::Sphere && !std::isfinite(s.length))) return false;
    } else {
        return false;
    }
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
    return finite3(out->min) && finite3(out->max) &&
           out->min[0] <= out->max[0] && out->min[1] <= out->max[1] && out->min[2] <= out->max[2];
}

}  // namespace kpb
