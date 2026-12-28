// SPDX-License-Identifier: MIT
// gate: binder visuals (the ground under a shaped body's feet: normals in the game's own ray results, lengthened for one call and put back)
// kiln.visuals body shapes: the feet of a body Kiln draws at another size (docs/re/character-editor-body.md 3.10). The
// game-free part, host-tested (tests/body_feet_test.cpp).
//
// The game's foot solvers bring the ground (a normal and a place for the collider and for each foot) into the character's
// space with the inverse of the drawn matrix, scale and all. A normal comes out divided by the drawn scale. The solver
// takes it for one unit long: over the game's own size level ground no longer counts as level, so the solver stays in
// where the game has it out, and lifts the soles; under it, slopes count as level; and every height is off by the scale.
// With the normals Kiln's height factor times as long going in, they come out as they do at the game's own size, and the
// heights in the character's own measure. The game's own scale of a creature stays the game's business.
#pragma once
#include <cstdint>
#include <cstring>

#include "body_scale_core.h"

namespace kbody {

// kiln-game-value: not a game value: the most feet of a creature whose ground is put right (one with more keeps the game's)
constexpr uint32_t kMaxPaws = 64;

// Offsets of the client build (sigdb/symbols/client.d/body-feet.json).
struct FeetLayout {
    uint32_t kind = 0, entity = 0, client_kind = 0;                  // the graph's instance: whose it is
    uint32_t ground = 0, left = 0, right = 0;                        // a biped's ray results: the three normals
    uint32_t paw_ground = 0, paws = 0, paw_stride = 0, paw_normal = 0;  // a creature's: the collider's, and a list by foot
    uint32_t paw_count = 0;                                          // the creature solver's settings
};

template <class T>
T read_at(const void* base, uint32_t at) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(base) + at, sizeof v);
    return v;
}

// Kiln's height factor of the body whose graph this is; 1 for everybody else. A game that hosts has a second instance of
// each character, for its server world: same entity id, the game's own size, not the client's kind.
inline float feet_factor(const Table& table, const FeetLayout& l, const void* instance) {
    if (!table.live() || read_at<uint8_t>(instance, l.kind) != l.client_kind) return 1.f;
    const uint32_t entity = read_at<uint32_t>(instance, l.entity);
    Factors f;
    return table.may_hold(entity) && table.find(entity, &f) ? f.height : 1.f;
}

// Makes normals longer until it goes, then puts back what was there, to the bit. One evaluation of one instance runs on
// one thread, and the rays that write these results run in another program.
class LongerNormals {
public:
    explicit LongerNormals(float factor) : factor_(factor) {}
    LongerNormals(const LongerNormals&) = delete;
    LongerNormals& operator=(const LongerNormals&) = delete;
    void add(uint8_t* normal) {
        Kept& k = kept_[count_++];
        k.at = normal;
        std::memcpy(k.was, normal, sizeof k.was);
        const float longer[3] = {k.was[0] * factor_, k.was[1] * factor_, k.was[2] * factor_};
        std::memcpy(normal, longer, sizeof longer);
    }
    ~LongerNormals() {
        while (count_) {
            const Kept& k = kept_[--count_];
            std::memcpy(k.at, k.was, sizeof k.was);
        }
    }

private:
    struct Kept {
        uint8_t* at;
        float was[3];
    };
    float factor_;
    uint32_t count_ = 0;
    Kept kept_[kMaxPaws + 1];
};

// Around the game's own call: a biped's ground, and a creature's.
template <class Call>
void with_level_feet(float factor, const FeetLayout& l, uint8_t* ground, Call&& call) {
    LongerNormals n(factor);
    for (const uint32_t at : {l.ground, l.left, l.right}) n.add(ground + at);
    call();
}
template <class Call>
void with_level_paws(float factor, const FeetLayout& l, const void* settings, uint8_t* ground, Call&& call) {
    const uint32_t count = read_at<uint32_t>(settings, l.paw_count);
    if (count > kMaxPaws) return call();
    LongerNormals n(factor);
    n.add(ground + l.paw_ground);
    uint8_t* const paws = count ? read_at<uint8_t*>(ground, l.paws) : nullptr;
    for (uint32_t i = 0; i < count; ++i) n.add(paws + i * l.paw_stride + l.paw_normal);
    call();
}

}  // namespace kbody
