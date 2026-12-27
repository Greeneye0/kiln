// SPDX-License-Identifier: MIT
// Estimate how much sky the client's camera can see. Both inputs are read-only Kiln tables.
// A field and a vault may have the same histogram, especially after the moon has been dimmed.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>

#include "services/kiln_camera.h"
#include "services/kiln_queries.h"

namespace knl {

class Sky {
    // Five lines through the client's loaded terrain and building blocks. The off-centre
    // lines can see through an open side of a doorway even while the centre is covered.
    static float visible(const KilnQueriesCellsApi& cells, KilnOwner owner, const KilnCameraVisual& view) {
        KilnQueryCastRequest ray{};
        ray.size = sizeof ray;
        ray.world = KILN_WORLD_CLIENT;
        ray.from = {view.pose.position[0], view.pose.position[1], view.pose.position[2]};
        ray.shape = KILN_QUERY_SHAPE_BALL;
        constexpr double sides[][2] = {{0, 0}, {24, 0}, {-24, 0}, {0, 24}, {0, -24}};
        unsigned clear = 0;
        for (const auto& side : sides) {
            ray.to = {ray.from.x + side[0], ray.from.y + 32, ray.from.z + side[1]};
            KilnQueryCastResult out{};
            out.size = sizeof out;
            if (cells.cast(owner, &ray, &out) != KILN_OK || !out.ok || out.inside) return -1;
            if (!out.hit) ++clear;
        }
        return static_cast<float>(clear) / 5;
    }

    uint64_t next_ = 0, last_ = 0, good_ = 0;
    uint32_t world_ = 0;
    float target_ = -1, shown_ = -1;

public:
    // One per screen, under the caller's lock. Only take a fresh sample eight times a second. Blend
    // the open fraction between samples, with about a quarter second of smoothing. Keep
    // short gaps in loaded terrain from changing the limit at all.
    float sample(const KilnCameraApi* camera, const KilnQueriesCellsApi* cells, KilnOwner owner, uint64_t now) {
        if (!camera || !cells) return -1;
        if (now >= next_) {
            next_ = now + 125;
            KilnCameraVisual view{};
            view.size = sizeof view;
            uint32_t reason = 0;
            float open = -1;
            if (camera->get_visual(&view, &reason) == KILN_OK && view.valid && view.local_generation) {
                if (world_ != view.local_generation) {
                    world_ = view.local_generation;
                    target_ = shown_ = -1;
                }
                open = visible(*cells, owner, view);
            }
            if (open >= 0) {
                target_ = open;
                good_ = now;
            } else if (now - good_ > 500) {
                target_ = -1;
            }
        }
        const float dt = static_cast<float>(std::min<uint64_t>(now - last_, 100));
        last_ = now;
        const float want = target_ < 0 ? 1.0f : target_;
        if (shown_ < 0) shown_ = want;
        shown_ += (want - shown_) * (1 - std::exp(-dt / 250));
        if (std::fabs(want - shown_) < 0.001f) {
            // Keep the outdoor value to ease from when the view returns after a long gap.
            shown_ = want;
            return target_;
        }
        return shown_;
    }
};

}  // namespace knl
