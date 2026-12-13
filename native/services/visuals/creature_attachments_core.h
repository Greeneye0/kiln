// SPDX-License-Identifier: MIT
// The pure parts of kiln.visuals' creature attachments (creature_attachments.cpp): which direct child of a creature is a
// rigid visual attachment, the slot catalog read from kiln.types' keen::AttachmentSlot, and the component hash. No game,
// no Windows: the host test (tests/creature_attachments_test.cpp) drives every branch.
#pragma once
#include <array>
#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>

#include "services/kiln_model_ref.h"
#include "services/kiln_visuals.h"

namespace kav {

// FNV-1a-32 of the qualified name: the engine's component hash (keen::ecs::SlotAttachment 0x09561436 in the type dump).
constexpr uint32_t fnv1a(std::string_view s, uint32_t h = 0x811c9dc5u) {
    for (char c : s) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}
constexpr uint32_t ecs_hash(std::string_view name) { return fnv1a(name, fnv1a("keen::ecs::")); }

// What Kiln read about one direct child of the creature.
struct ChildFacts {
    bool has_template = false;   // kiln.spawn named its template
    bool combat_helper = false;  // it carries CombatFlags or DamageSusceptibility (a hit zone or weak spot)
    int slot_component = 0;      // 0 none, 1 ServerSlotAttachment, 2 SlotAttachment
    bool resolved = false;       // kiln.internal.model_ref answered KILN_OK for its template
    uint32_t model_flags = 0;    // KilnModelDescriptor.flags
    uint32_t model_reason = 0;   // KilnModelDescriptor.reason
};

enum class Verdict { List, Skip, Fail };

struct Classified {
    Verdict verdict = Verdict::Skip;
    uint32_t flags = 0;   // KILN_VISUALS_ATTACH_RIGID, SERVER_SLOT (List)
    uint32_t reason = 0;  // KILN_VISUALS_ATTACH_* (Fail)
};

// An unreadable slot child cannot prove that the list is empty or that the model is rigid.
inline Classified classify(const ChildFacts& f) {
    if (f.slot_component == 0 || f.combat_helper) return {};
    constexpr Classified unknown{Verdict::Fail, 0, KILN_VISUALS_ATTACH_MODEL};
    if (!f.has_template || !f.resolved || f.model_reason != KILN_MODEL_REASON_NONE) return unknown;
    if (f.model_flags & (KILN_MODEL_NO_MODEL | KILN_MODEL_NO_RESOURCE)) return {};
    constexpr uint32_t required = KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS;
    if ((f.model_flags & required) != required) return unknown;
    if (f.model_flags & (KILN_MODEL_SKINNED | KILN_MODEL_EMPTY)) return {};
    if (!(f.model_flags & KILN_MODEL_HAS_GEOMETRY)) return unknown;
    return {Verdict::List, KILN_VISUALS_ATTACH_RIGID |
              (f.slot_component == 1 ? static_cast<uint32_t>(KILN_VISUALS_ATTACH_SERVER_SLOT) : 0u), 0};
}

// keen::AttachmentSlot (a u8 enum): value -> name, from kiln.types on the running build.
struct SlotCatalog {
    std::array<std::string, 256> names{};
    uint32_t count = 0;

    void add(int64_t value, std::string_view name) {
        // The reflected Count sentinel follows the last selectable slot.
        if (value < 0 || value > 255 || name.empty() || name == "Count" || !names[static_cast<size_t>(value)].empty()) return;
        names[static_cast<size_t>(value)] = std::string(name);
        ++count;
    }
    // The slot's name into out (NUL-terminated, cut to cap - 1); false for a value the catalog does not name.
    bool point(uint32_t slot, char* out, size_t cap) const {
        if (slot > 255 || names[slot].empty() || cap == 0) return false;
        const size_t n = names[slot].size() < cap - 1 ? names[slot].size() : cap - 1;
        std::memcpy(out, names[slot].data(), n);
        out[n] = '\0';
        return true;
    }
};

// A NUL-terminated copy of s into a fixed array.
template <size_t N>
inline void copy_text(char (&out)[N], std::string_view s) {
    const size_t n = s.size() < N - 1 ? s.size() : N - 1;
    std::memcpy(out, s.data(), n);
    out[n] = '\0';
}

}  // namespace kav
