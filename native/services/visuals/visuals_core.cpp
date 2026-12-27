// SPDX-License-Identifier: MIT
// gate: binder visuals (immutable RCU override store, ResolveEquipmentVisuals override/mask application, and glider spawn substitution)
#include "visuals_core.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstring>

namespace kvis {

namespace {

// colors: the entry's colours when the caller passed some (set_ex / set_batch_ex), else nullptr. ex: the call carries
// colours at all; the v1 shapes refuse KILN_VISUAL_FLAG_COLORS.
bool validate_override(const KilnVisualOverride* entry, const KilnVisualColors* colors, bool ex) {
    if (!entry || entry->size < sizeof(KilnVisualOverride)) return false;
    if (entry->entity_id == 0) return false;
    if (entry->slot >= KILN_VISUAL_SLOT_COUNT) return false;
    if (entry->mode > KILN_VISUAL_KEEP) return false;
    if ((entry->flags & ~kAllVisualFlags) != 0) return false;
    if (entry->mode == KILN_VISUAL_ITEM && entry->item_id == 0) return false;
    if (entry->mode == KILN_VISUAL_KEEP && (entry->item_id != 0 || entry->slot == KILN_VISUAL_GLIDER)) return false;
    if ((entry->flags & KILN_VISUAL_FLAG_COLORS) != 0) {
        if (!ex || !colors || colors->reserved != 0) return false;
        if (entry->slot == KILN_VISUAL_GLIDER) return false;
        if (entry->mode != KILN_VISUAL_ITEM && entry->mode != KILN_VISUAL_KEEP) return false;
    }
    // Body (since 0.2.0-dev.33.17). Skin, eyebrows and eyes are a colour and nothing else: KEEP (or NONE), no dye or item flags.
    if (is_body_color_slot(entry->slot)) {
        if (entry->mode != KILN_VISUAL_KEEP && entry->mode != KILN_VISUAL_NONE) return false;
        constexpr uint32_t kItemFlags = KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_OVERRIDE_DYE |
                                        KILN_VISUAL_FLAG_CLEAR_DYE | KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS;
        if ((entry->flags & kItemFlags) != 0) return false;
    }
    // Hair and beard have no animation sets and take no dye (their colour is a gradient).
    if (is_body_style_slot(entry->slot) &&
        (entry->flags & (KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS | KILN_VISUAL_FLAG_OVERRIDE_DYE | KILN_VISUAL_FLAG_CLEAR_DYE)) != 0) {
        return false;
    }
    // Remaining 13 humanoid body parts (char-3-parts): ITEM or HIDE (or NONE) only; no KEEP, dyes, per-slot colours, or
    // animation-set flags (body slots take the character's single skin/eyebrow/eye colour set).
    if (is_body_part_slot(entry->slot)) {
        if (entry->mode == KILN_VISUAL_KEEP) return false;
        constexpr uint32_t kBodyPartForbidden = KILN_VISUAL_FLAG_OVERRIDE_DYE | KILN_VISUAL_FLAG_CLEAR_DYE |
                                                KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS | KILN_VISUAL_FLAG_COLORS;
        if ((entry->flags & kBodyPartForbidden) != 0) return false;
    }
    return true;
}

KilnVisualOverride normalized(const KilnVisualOverride& e) {
    KilnVisualOverride norm{};
    norm.size = sizeof(KilnVisualOverride);
    norm.entity_id = e.entity_id;
    norm.slot = e.slot;
    norm.mode = e.mode;
    norm.item_id = (e.mode == KILN_VISUAL_ITEM) ? e.item_id : 0u;
    norm.dye_item_id = ((e.mode == KILN_VISUAL_ITEM || e.mode == KILN_VISUAL_KEEP) && (e.flags & KILN_VISUAL_FLAG_OVERRIDE_DYE))
                           ? e.dye_item_id
                           : 0u;
    norm.flags = e.flags;
    norm.priority = e.priority;
    return norm;
}

// This thread's record of the colours its last ResolveEquipmentVisuals drew (see apply_preview_colors). Plain data, no
// destructor: a thread that never resolves a coloured slot pays nothing.
struct PreviewColorSlot {
    uint32_t    source;
    uint32_t    color[3];
    const void* item_info;
    const void* dye_item_info;
};
struct PreviewColorStash {
    const void*      array;      // the resolved span's data: null = nothing stashed
    uint32_t         entity;
    uint32_t         used_mask;  // bit j: slot j holds colours
    uint32_t         body_mask;  // bit k: body colour k (skin, eyebrow, eye) is the entity's (char-1b-body)
    uint32_t         body_color[3];
    PreviewColorSlot slots[kMaxEngineVisualSlots];
};
thread_local PreviewColorStash t_preview_stash;

bool preview_geometry_fits(const VisualLayout& l) {
    if (!l.preview_valid || l.preview_record_count == 0 || l.preview_record_count > kMaxEngineVisualSlots) return false;
    const uint32_t stride = l.preview_record_stride;
    if (stride == 0 || stride > kMaxPreviewRecordBytes) return false;
    if (static_cast<uint64_t>(l.preview_guid_off) + sizeof(VisualGuid) > stride) return false;
    if (static_cast<uint64_t>(l.preview_flag_off) + 1 > stride) return false;
    for (uint32_t i = 0; i < 3; ++i) {
        if (static_cast<uint64_t>(l.preview_color_off[i]) + sizeof(uint32_t) > stride) return false;
    }
    return true;
}

uint64_t steady_now_ms() {
    return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(
                                     std::chrono::steady_clock::now().time_since_epoch())
                                     .count());
}

void copy_override_into(const KilnVisualOverride& src, KilnVisualOverride* dst) {
    const uint32_t caller_size = dst->size;
    std::memcpy(dst, &src, sizeof(KilnVisualOverride));
    dst->size = caller_size;
}

void apply_dye_flags(const KilnVisualOverride& ov, const void* item_registry, const VisualMemOps& mem, GameVisualSlot* slot) {
    if ((ov.flags & KILN_VISUAL_FLAG_CLEAR_DYE) != 0) {
        slot->dye_palette_item_id = 0;
        slot->dye_item_info = nullptr;
    } else if ((ov.flags & KILN_VISUAL_FLAG_OVERRIDE_DYE) != 0) {
        if (ov.dye_item_id != 0) {
            const void* dye = nullptr;
            if (mem.item_registry_find(ov.dye_item_id, item_registry, &dye, mem.user) && dye) {
                slot->dye_palette_item_id = ov.dye_item_id;
                slot->dye_item_info = dye;
            } else {
                slot->dye_palette_item_id = 0;
                slot->dye_item_info = nullptr;
            }
        } else {
            slot->dye_palette_item_id = 0;
            slot->dye_item_info = nullptr;
        }
    }
}

// KILN_VISUAL_ITEM: the override item in place of the worn one. True when the slot now shows it.
bool apply_item_and_dye(const KilnVisualOverride& ov, const void* item_registry, const VisualMemOps& mem,
                        GameVisualSlot* slot, bool* touched) {
    if (!item_registry) return false;
    const bool has_existing = (slot->item_info != nullptr);
    if (!has_existing && (ov.flags & KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY) == 0) return false;

    const void* found = nullptr;
    if (!mem.item_registry_find(ov.item_id, item_registry, &found, mem.user) || !found) return false;

    slot->item_id = ov.item_id;
    slot->item_info = found;
    apply_dye_flags(ov, item_registry, mem, slot);
    *touched = true;
    return true;
}

// KILN_VISUAL_KEEP: the worn item stays; only its dye changes. True when the slot has an item to colour.
bool apply_keep(const KilnVisualOverride& ov, const void* item_registry, const VisualMemOps& mem, GameVisualSlot* slot,
                bool* touched) {
    if (!slot->item_info) return false;
    if ((ov.flags & (KILN_VISUAL_FLAG_CLEAR_DYE | KILN_VISUAL_FLAG_OVERRIDE_DYE)) != 0) {
        if ((ov.flags & KILN_VISUAL_FLAG_CLEAR_DYE) == 0 && !item_registry) return true;  // nothing to look the dye up in
        apply_dye_flags(ov, item_registry, mem, slot);
        *touched = true;
    }
    return true;
}

// KILN_VISUAL_FLAG_COLORS: the slot's dye pointer goes to Kiln's copy with the entry's colours (the dye id stays, for the
// game's previews: docs/re/building.md 3.2.1). The copy is made from the slot's dye, else from its item.
// True when the slot's dye pointer is now the copy.
bool apply_colors(const VisualLayout& layout, const VisualMemOps& mem, ColorCopies& copies, const KilnVisualColors& colors,
                  const void* item_registry, GameVisualSlot* slot, bool* touched) {
    const void* source = slot->dye_item_info ? slot->dye_item_info : slot->item_info;
    if (!source || !item_registry) return false;
    const void* copy = copies.acquire(layout, mem, colors, item_registry, source);
    if (!copy) return false;
    slot->dye_item_info = copy;
    *touched = true;
    return true;
}

// The skin, eyebrow and eye colours an entity's winners set (KEEP + COLORS on KILN_VISUAL_SKIN..EYE, colour 0 each): bit k of
// the result says colors[k] is set. The world's body colour tap and the preview's body tints use this one rule.
uint32_t body_color_winners(const EntityEffective& e, uint32_t colors[3]) {
    uint32_t want = 0;
    if (!e.has_body_colors) return 0;
    for (uint32_t k = 0; k < 3; ++k) {
        const uint32_t s = KILN_VISUAL_SKIN + k;
        if (!e.has_slot[s] || e.slots[s].mode != KILN_VISUAL_KEEP || (e.slots[s].flags & KILN_VISUAL_FLAG_COLORS) == 0) {
            continue;
        }
        colors[k] = e.colors[s].color0;
        want |= 1u << k;
    }
    return want;
}

// Leaves the entity's body tints for the preview's AppearancePrefix (char-1b-body): the stash's array is set by the caller.
void stash_preview_body(const VisualLayout& layout, const EntityEffective& ov) {
    PreviewColorStash& st = t_preview_stash;
    st.entity = ov.entity_id;
    st.body_mask = 0;
    if (!layout.preview_valid || layout.preview_body_count == 0) return;
    st.body_mask = body_color_winners(ov, st.body_color);
}

// Leaves the slot's colours for the preview's AppearancePrefix (only a slot the world now draws with the copy).
void stash_preview_color(const VisualLayout& layout, uint32_t source, uint32_t idx, const KilnVisualColors& colors, const GameVisualSlot& slot) {
    if (!layout.preview_valid || idx >= layout.preview_record_count || idx >= kMaxEngineVisualSlots) return;
    PreviewColorStash& st = t_preview_stash;
    PreviewColorSlot& d = st.slots[idx];
    d.source = source;
    d.color[0] = colors.color0;
    d.color[1] = colors.color1;
    d.color[2] = colors.color2;
    d.item_info = slot.item_info;
    d.dye_item_info = slot.dye_item_info;
    st.used_mask |= 1u << idx;
}

} // namespace

const EntityEffective* Snapshot::find(uint32_t entity_id) const {
    auto it = std::lower_bound(entities.begin(), entities.end(), entity_id,
                               [](const EntityEffective& e, uint32_t id) { return e.entity_id < id; });
    if (it == entities.end() || it->entity_id != entity_id) return nullptr;
    return &(*it);
}

size_t RawEntryKeyHash::operator()(const RawEntryKey& k) const noexcept {
    uint64_t h = static_cast<uint64_t>(k.owner) * 0x9e3779b97f4a7c15ULL;
    h ^= static_cast<uint64_t>(k.entity_id) + 0x517cc1b727220a95ULL + (h << 6) + (h >> 2);
    h ^= (static_cast<uint64_t>(k.slot) << 1) | (k.local_preview ? 1ULL : 0ULL);
    h ^= h >> 30;
    h *= 0xbf58476d1ce4e5b9ULL;
    h ^= h >> 27;
    return static_cast<size_t>(h);
}

bool wins_over(KilnOwner owner_a, const KilnVisualOverride& a, KilnOwner owner_b, const KilnVisualOverride& b) {
    const bool a_preview = (a.flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW) != 0;
    const bool b_preview = (b.flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW) != 0;
    if (a_preview != b_preview) return a_preview;
    const bool a_base = (a.flags & KILN_VISUAL_FLAG_BASE_LAYER) != 0;
    const bool b_base = (b.flags & KILN_VISUAL_FLAG_BASE_LAYER) != 0;
    if (a_base != b_base) return b_base;
    if (a.priority != b.priority) return a.priority > b.priority;
    return owner_a > owner_b;
}

// ---- ColorCopies ----

size_t ColorCopies::KeyHash::operator()(const Key& k) const noexcept {
    uint64_t h = static_cast<uint64_t>(k.c0) * 0x9e3779b97f4a7c15ULL;
    h ^= (static_cast<uint64_t>(k.c1) << 32 | k.c2) + 0x517cc1b727220a95ULL + (h << 6) + (h >> 2);
    h ^= static_cast<uint64_t>(reinterpret_cast<uintptr_t>(k.registry)) * 0xbf58476d1ce4e5b9ULL;
    h ^= h >> 31;
    return static_cast<size_t>(h);
}

ColorCopies::ColorCopies() : clock_(&steady_now_ms) {}

ColorCopies::~ColorCopies() { reset(); }

void ColorCopies::set_clock(ClockFn fn) { clock_.store(fn ? fn : &steady_now_ms, std::memory_order_release); }

const void* ColorCopies::acquire(const VisualLayout& layout, const VisualMemOps& mem, const KilnVisualColors& colors,
                                 const void* registry, const void* source) {
    if (!layout.colors_valid || !source || !mem.copy_in || layout.item_info_size == 0 ||
        layout.item_info_size > kMaxItemInfoBytes) {
        return nullptr;
    }
    for (uint32_t i = 0; i < 3; ++i) {
        if (static_cast<uint64_t>(layout.color_off[i]) + sizeof(uint32_t) > layout.item_info_size) return nullptr;
    }
    if (layout.color_is_set_off >= layout.item_info_size) return nullptr;

    const Key key{colors.color0, colors.color1, colors.color2, registry};
    std::lock_guard<std::mutex> lk(mu_);
    // The clock is read under the lock, so every thread's "now" is in lock order; the comparisons saturate besides (a
    // copy another render thread used after this "now" must never look unused: it is about to be read).
    const uint64_t now = clock_.load(std::memory_order_acquire)();
    if (now > last_reclaim_ms_ && now - last_reclaim_ms_ >= kColorCopyReclaimEveryMs) reclaim_locked(now);
    auto it = copies_.find(key);
    if (it != copies_.end()) {
        if (now > it->second.last_used_ms) it->second.last_used_ms = now;
        return it->second.bytes;
    }
    if (copies_.size() >= kMaxColorCopies) {
        hit_cap_ = true;
        refused_.fetch_add(1, std::memory_order_relaxed);
        return nullptr;
    }
    auto* bytes = new (std::nothrow) uint8_t[layout.item_info_size];
    if (!bytes) return nullptr;
    if (!mem.copy_in(reinterpret_cast<uintptr_t>(source), bytes, layout.item_info_size, mem.user)) {
        delete[] bytes;
        return nullptr;
    }
    const uint32_t values[3] = {colors.color0, colors.color1, colors.color2};
    for (uint32_t i = 0; i < 3; ++i) std::memcpy(bytes + layout.color_off[i], &values[i], sizeof(uint32_t));
    bytes[layout.color_is_set_off] = 1;
    copies_.emplace(key, Copy{bytes, now});
    return bytes;
}

void ColorCopies::reclaim_locked(uint64_t now) {
    if (now > last_reclaim_ms_) last_reclaim_ms_ = now;
    for (auto it = copies_.begin(); it != copies_.end();) {
        if (now > it->second.last_used_ms && now - it->second.last_used_ms > kColorCopyGraceMs) {
            delete[] it->second.bytes;
            it = copies_.erase(it);
        } else {
            ++it;
        }
    }
    if (copies_.size() < kMaxColorCopies) hit_cap_ = false;
}

void ColorCopies::reclaim() {
    std::lock_guard<std::mutex> lk(mu_);
    reclaim_locked(clock_.load(std::memory_order_acquire)());
}

void ColorCopies::reset() {
    std::lock_guard<std::mutex> lk(mu_);
    for (auto& [k, c] : copies_) delete[] c.bytes;
    copies_.clear();
    hit_cap_ = false;
    refused_.store(0, std::memory_order_relaxed);
    cap_reported_ = false;
    last_cap_report_ms_ = 0;
}

bool ColorCopies::poll_cap_refusals(uint64_t* out_refused) {
    if (refused_.load(std::memory_order_relaxed) == 0) return false;
    std::lock_guard<std::mutex> lk(mu_);
    const uint64_t now = clock_.load(std::memory_order_acquire)();
    // Inside the window (a clock read older than the last report counts as inside): hold the refusals back, they stay counted.
    if (cap_reported_ && (now < last_cap_report_ms_ || now - last_cap_report_ms_ < kColorCopyCapLogEveryMs)) return false;
    const uint64_t refused = refused_.exchange(0, std::memory_order_relaxed);
    if (refused == 0) return false;
    cap_reported_ = true;
    last_cap_report_ms_ = now;
    if (out_refused) *out_refused = refused;
    return true;
}

size_t ColorCopies::count() const {
    std::lock_guard<std::mutex> lk(mu_);
    return copies_.size();
}

bool ColorCopies::hit_cap() const {
    std::lock_guard<std::mutex> lk(mu_);
    return hit_cap_;
}

Store::ReadGuard::ReadGuard(const Store* s) : store_(s), snap_(nullptr), slot_(0) {
    uint32_t idx = store_->hazard_cursor_.fetch_add(1, std::memory_order_relaxed) % kHazardSlots;
    for (;;) {
        uintptr_t expected = 0;
        if (store_->hazards_[idx].compare_exchange_strong(expected, static_cast<uintptr_t>(1),
                                                          std::memory_order_acq_rel, std::memory_order_relaxed)) {
            slot_ = idx;
            break;
        }
        idx = (idx + 1) % kHazardSlots;
    }

    for (;;) {
        const Snapshot* p = store_->snapshot_.load(std::memory_order_seq_cst);
        store_->hazards_[slot_].store(reinterpret_cast<uintptr_t>(p), std::memory_order_seq_cst);
        if (store_->snapshot_.load(std::memory_order_seq_cst) == p) {
            snap_ = p;
            break;
        }
    }
}

Store::ReadGuard::~ReadGuard() {
    store_->hazards_[slot_].store(0, std::memory_order_release);
}

Store::Store() {
    std::snprintf(detail_, sizeof(detail_), "initialized");
    snapshot_.store(new Snapshot(), std::memory_order_release);
}

Store::~Store() {
    const Snapshot* cur = snapshot_.exchange(nullptr, std::memory_order_acq_rel);
    delete cur;
    for (const Snapshot* r : retired_) {
        delete r;
    }
    retired_.clear();
}

void Store::reclaim_retired_locked() {
    size_t write = 0;
    for (size_t i = 0; i < retired_.size(); ++i) {
        const Snapshot* r = retired_[i];
        const uintptr_t target = reinterpret_cast<uintptr_t>(r);
        bool in_use = false;
        for (uint32_t h = 0; h < kHazardSlots; ++h) {
            if (hazards_[h].load(std::memory_order_seq_cst) == target) {
                in_use = true;
                break;
            }
        }
        if (!in_use) {
            delete r;
        } else {
            retired_[write++] = r;
        }
    }
    retired_.resize(write);
}

void Store::rebuild_and_publish_locked() {
    colors_.reclaim();  // copies the old overrides no longer need go a few seconds after the last frame drew them
    auto* next = new Snapshot();
    next->active_entries = static_cast<uint32_t>(entries_.size());

    struct Winner {
        bool               set = false;
        KilnOwner          owner = 0;
        KilnVisualOverride ov{};
        KilnVisualColors   colors{};

        void offer(KilnOwner o, const KilnVisualOverride& d, const KilnVisualColors& c) {
            if (set && !wins_over(o, d, owner, ov)) return;
            set = true;
            owner = o;
            ov = d;
            colors = c;
        }
    };
    // Hair and beard (since 0.2.0-dev.33.17) layer their style and their colour apart: the best entry with an item or hiding
    // gives the style, the best entry with colours the colour. So a recolour keeps the hairstyle a lower entry shows (Kiln's
    // look overlay is a base-layer item) and a hairstyle keeps a lower entry's colour. Other slots have one winner.
    struct BodyStyle {
        Winner style;  // ITEM or HIDE
        Winner color;  // KILN_VISUAL_FLAG_COLORS, not HIDE
    };
    struct Group {
        Winner    slots[KILN_VISUAL_SLOT_COUNT];
        Winner    server_glider;
        BodyStyle body[2];  // [0] hair, [1] beard
    };
    std::unordered_map<uint32_t, Group> grouped;
    for (const auto& [k, v] : entries_) {
        auto& g = grouped[k.entity_id];
        if (k.slot == KILN_VISUAL_GLIDER && !(v.data.flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW))
            g.server_glider.offer(k.owner, v.data, v.colors);
        if (is_body_style_slot(k.slot)) {
            BodyStyle& b = g.body[k.slot == KILN_VISUAL_HAIR ? 0 : 1];
            if (v.data.mode == KILN_VISUAL_ITEM || v.data.mode == KILN_VISUAL_HIDE) b.style.offer(k.owner, v.data, v.colors);
            if (v.data.mode != KILN_VISUAL_HIDE && (v.data.flags & KILN_VISUAL_FLAG_COLORS) != 0) b.color.offer(k.owner, v.data, v.colors);
        }
        g.slots[k.slot].offer(k.owner, v.data, v.colors);
    }
    for (auto& [entity_id, g] : grouped) {
        for (uint32_t k = 0; k < 2; ++k) {
            const BodyStyle& b = g.body[k];
            Winner& w = g.slots[k == 0 ? KILN_VISUAL_HAIR : KILN_VISUAL_BEARD];
            if (b.style.set) {
                w = b.style;
                if (w.ov.mode == KILN_VISUAL_HIDE) continue;  // nothing drawn: no colour
                if (b.color.set) {
                    w.ov.flags |= KILN_VISUAL_FLAG_COLORS;
                    w.colors = b.color.colors;
                } else {
                    w.ov.flags &= ~static_cast<uint32_t>(KILN_VISUAL_FLAG_COLORS);
                    w.colors = KilnVisualColors{};
                }
            } else if (b.color.set) {
                w = b.color;
            }
        }
    }

    next->entities.reserve(grouped.size());
    for (const auto& [entity_id, g] : grouped) {
        const auto& arr = g.slots;
        EntityEffective eff{};
        eff.entity_id = entity_id;
        if (g.server_glider.set && g.server_glider.ov.mode == KILN_VISUAL_ITEM)
            eff.server_glider = g.server_glider.ov.item_id;
        for (uint32_t s = 0; s < KILN_VISUAL_SLOT_COUNT; ++s) {
            if (arr[s].set) {
                eff.has_slot[s] = 1;
                eff.slots[s] = arr[s].ov;
                eff.colors[s] = arr[s].colors;
                const uint32_t mode = arr[s].ov.mode;
                const bool colored = (arr[s].ov.flags & KILN_VISUAL_FLAG_COLORS) != 0;
                if (s < kVisualEqSlotCount) {
                    eff.has_any_equipment = true;
                } else if (is_body_style_slot(s)) {
                    // an item or a hide goes through ResolveEquipmentVisuals; a gradient through the worker's tap
                    if (mode == KILN_VISUAL_ITEM || mode == KILN_VISUAL_HIDE) eff.has_any_equipment = true;
                    if (s == KILN_VISUAL_HAIR && mode == KILN_VISUAL_ITEM) eff.has_body_mask_item = true;
                    if (colored && mode != KILN_VISUAL_HIDE && arr[s].colors.color1 != 0) eff.has_hair_colors = true;
                } else if (is_body_color_slot(s)) {
                    if (colored && mode == KILN_VISUAL_KEEP) eff.has_body_colors = true;
                } else if (is_body_part_slot(s)) {
                    if (mode == KILN_VISUAL_ITEM || mode == KILN_VISUAL_HIDE) eff.has_any_equipment = true;
                    if (mode == KILN_VISUAL_ITEM) eff.has_body_mask_item = true;
                }
            }
        }
        if (eff.has_body_colors) ++next->body_color_entities;
        if (eff.has_hair_colors) ++next->hair_color_entities;
        if (eff.has_body_mask_item) ++next->body_mask_entities;
        next->entities.push_back(eff);
    }
    std::sort(next->entities.begin(), next->entities.end(),
              [](const EntityEffective& a, const EntityEffective& b) { return a.entity_id < b.entity_id; });
    next->active_entities = static_cast<uint32_t>(next->entities.size());

    const Snapshot* old = snapshot_.exchange(next, std::memory_order_seq_cst);
    active_count_.store(next->active_entries, std::memory_order_release);
    body_color_entities_.store(next->body_color_entities, std::memory_order_release);
    hair_color_entities_.store(next->hair_color_entities, std::memory_order_release);
    body_mask_entities_.store(next->body_mask_entities, std::memory_order_release);
    if (old) retired_.push_back(old);
    reclaim_retired_locked();
}

void Store::store_entry_locked(KilnOwner owner, const KilnVisualOverride& e, const KilnVisualColors* colors,
                               bool* changed) {
    const bool local_preview = (e.flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW) != 0;
    const RawEntryKey key{owner, e.entity_id, e.slot, local_preview};
    if (e.mode == KILN_VISUAL_NONE) {
        if (entries_.erase(key) > 0) *changed = true;
        return;
    }
    RawEntryValue v{};
    v.data = normalized(e);
    if ((e.flags & KILN_VISUAL_FLAG_COLORS) != 0 && colors) {
        v.colors = *colors;
        v.colors.reserved = 0;
    }
    entries_[key] = v;
    *changed = true;
}

KilnResult Store::set_one(KilnOwner owner, const KilnVisualOverride* entry, const KilnVisualColors* colors, bool ex) {
    if (!owner || !validate_override(entry, colors, ex)) return KILN_ERR_INVALID_ARGUMENT;

    std::lock_guard<std::mutex> lk(mu_);
    if (retired_owners_.count(owner)) return KILN_ERR_REVOKED;

    bool changed = false;
    store_entry_locked(owner, *entry, colors, &changed);
    if (changed) rebuild_and_publish_locked();
    return KILN_OK;
}

KilnResult Store::set_many(KilnOwner owner, const KilnVisualOverride* entries, const KilnVisualColors* colors,
                           uint32_t count, bool ex) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (count > 0 && !entries) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < count; ++i) {
        if (!validate_override(&entries[i], colors ? &colors[i] : nullptr, ex)) return KILN_ERR_INVALID_ARGUMENT;
    }

    std::lock_guard<std::mutex> lk(mu_);
    if (retired_owners_.count(owner)) return KILN_ERR_REVOKED;

    bool changed = false;
    for (uint32_t i = 0; i < count; ++i) store_entry_locked(owner, entries[i], colors ? &colors[i] : nullptr, &changed);

    if (changed) rebuild_and_publish_locked();
    return KILN_OK;
}

KilnResult Store::set(KilnOwner owner, const KilnVisualOverride* entry) { return set_one(owner, entry, nullptr, false); }

KilnResult Store::set_batch(KilnOwner owner, const KilnVisualOverride* entries, uint32_t count) {
    return set_many(owner, entries, nullptr, count, false);
}

KilnResult Store::set_ex(KilnOwner owner, const KilnVisualOverride* entry, const KilnVisualColors* colors) {
    return set_one(owner, entry, colors, true);
}

KilnResult Store::set_batch_ex(KilnOwner owner, const KilnVisualOverride* entries, const KilnVisualColors* colors,
                               uint32_t count) {
    return set_many(owner, entries, colors, count, true);
}

KilnResult Store::clear_slot(KilnOwner owner, uint32_t entity_id, uint32_t slot, uint32_t flags) {
    if (!owner || entity_id == 0 || slot >= KILN_VISUAL_SLOT_COUNT || (flags & ~kAllVisualFlags) != 0) {
        return KILN_ERR_INVALID_ARGUMENT;
    }

    std::lock_guard<std::mutex> lk(mu_);
    if (retired_owners_.count(owner)) return KILN_ERR_REVOKED;

    const bool local_preview = (flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW) != 0;
    const RawEntryKey key{owner, entity_id, slot, local_preview};
    if (entries_.erase(key) > 0) {
        rebuild_and_publish_locked();
    }
    return KILN_OK;
}

KilnResult Store::clear_entity(KilnOwner owner, uint32_t entity_id, uint32_t flags) {
    if (!owner || entity_id == 0 || (flags & ~kAllVisualFlags) != 0) {
        return KILN_ERR_INVALID_ARGUMENT;
    }

    std::lock_guard<std::mutex> lk(mu_);
    if (retired_owners_.count(owner)) return KILN_ERR_REVOKED;

    const bool local_preview = (flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW) != 0;
    bool changed = false;
    for (auto it = entries_.begin(); it != entries_.end();) {
        if (it->first.owner == owner && it->first.entity_id == entity_id && it->first.local_preview == local_preview) {
            it = entries_.erase(it);
            changed = true;
        } else {
            ++it;
        }
    }
    if (changed) rebuild_and_publish_locked();
    return KILN_OK;
}

KilnResult Store::clear_owner(KilnOwner owner) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;

    std::lock_guard<std::mutex> lk(mu_);
    if (retired_owners_.count(owner)) return KILN_ERR_REVOKED;

    bool changed = false;
    for (auto it = entries_.begin(); it != entries_.end();) {
        if (it->first.owner == owner) {
            it = entries_.erase(it);
            changed = true;
        } else {
            ++it;
        }
    }
    if (changed) rebuild_and_publish_locked();
    return KILN_OK;
}

void Store::retire_owner(KilnOwner owner) {
    if (!owner) return;
    std::lock_guard<std::mutex> lk(mu_);
    retired_owners_.insert(owner);
    bool changed = false;
    for (auto it = entries_.begin(); it != entries_.end();) {
        if (it->first.owner == owner) {
            it = entries_.erase(it);
            changed = true;
        } else {
            ++it;
        }
    }
    if (changed) rebuild_and_publish_locked();
}

void Store::reset_all() {
    std::lock_guard<std::mutex> lk(mu_);
    entries_.clear();
    retired_owners_.clear();
    rebuild_and_publish_locked();
}

bool Store::copy_entity_effective(uint32_t entity_id, EntityEffective* out) const {
    ReadGuard rg(this);
    const Snapshot* snap = rg.get();
    if (!snap) return false;
    const EntityEffective* found = snap->find(entity_id);
    if (!found) return false;
    *out = *found;
    return true;
}

bool Store::copy_effective_slot(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out,
                                KilnVisualColors* out_colors) const {
    if (slot >= KILN_VISUAL_SLOT_COUNT) return false;
    ReadGuard rg(this);
    const Snapshot* snap = rg.get();
    if (!snap) return false;
    const EntityEffective* found = snap->find(entity_id);
    if (!found || !found->has_slot[slot]) return false;
    *out = found->slots[slot];
    if (out_colors) *out_colors = found->colors[slot];
    return true;
}

KilnResult Store::get_effective(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out) const {
    if (!out || out->size < sizeof(KilnVisualOverride) || entity_id == 0 || slot >= KILN_VISUAL_SLOT_COUNT) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    const uint32_t caller_size = out->size;
    std::memset(out, 0, sizeof(KilnVisualOverride));
    out->size = caller_size;
    out->entity_id = entity_id;
    out->slot = slot;

    KilnVisualOverride found{};
    if (!copy_effective_slot(entity_id, slot, &found, nullptr)) {
        return KILN_ERR_NOT_FOUND;
    }
    copy_override_into(found, out);
    return KILN_OK;
}

KilnResult Store::get_effective_ex(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out,
                                   KilnVisualColors* out_colors) const {
    if (out_colors) *out_colors = KilnVisualColors{};
    if (!out || out->size < sizeof(KilnVisualOverride) || entity_id == 0 || slot >= KILN_VISUAL_SLOT_COUNT) {
        return KILN_ERR_INVALID_ARGUMENT;
    }
    const uint32_t caller_size = out->size;
    std::memset(out, 0, sizeof(KilnVisualOverride));
    out->size = caller_size;
    out->entity_id = entity_id;
    out->slot = slot;

    KilnVisualOverride found{};
    KilnVisualColors colors{};
    if (!copy_effective_slot(entity_id, slot, &found, &colors)) return KILN_ERR_NOT_FOUND;
    copy_override_into(found, out);
    if (out_colors) *out_colors = colors;
    return KILN_OK;
}

void Store::get_counts(uint32_t* out_entities, uint32_t* out_entries) const {
    ReadGuard rg(this);
    const Snapshot* snap = rg.get();
    if (out_entities) *out_entities = snap ? snap->active_entities : 0u;
    if (out_entries) *out_entries = snap ? snap->active_entries : 0u;
}

void Store::set_hook_status(bool eq_installed, bool glider_installed, const char* detail) {
    std::lock_guard<std::mutex> lk(status_mu_);
    equipment_hook_installed_ = eq_installed;
    glider_hook_installed_ = glider_installed;
    if (detail) {
        std::snprintf(detail_, sizeof(detail_), "%s", detail);
    } else {
        detail_[0] = '\0';
    }
}

KilnResult Store::status(KilnVisualsStatus* out) const {
    if (!out || out->size < sizeof(KilnVisualsStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t caller_size = out->size;
    std::memset(out, 0, sizeof(KilnVisualsStatus));
    out->size = caller_size;

    get_counts(&out->active_entities, &out->active_entries);
    {
        std::lock_guard<std::mutex> lk(status_mu_);
        out->equipment_hook_installed = equipment_hook_installed_ ? 1u : 0u;
        out->glider_hook_installed = glider_hook_installed_ ? 1u : 0u;
        std::memcpy(out->detail, detail_, sizeof(out->detail));
        out->detail[sizeof(out->detail) - 1] = '\0';
    }
    return KILN_OK;
}

bool Store::prepare_equipment_visuals(const VisualLayout& layout, const VisualMemOps& mem,
                                      void* out_slots_ptr, uint32_t* in_out_hide_mask,
                                      uint32_t* opt_out_blend_mask, const void* params,
                                      EquipmentPending* out_pending) const {
    // Every resolve on this thread starts here (the BEFORE half): whatever an earlier one left for the preview is stale.
    t_preview_stash.array = nullptr;
    t_preview_stash.used_mask = 0;
    t_preview_stash.body_mask = 0;
    if (!out_pending) return false;
    out_pending->active = false;
    out_pending->body_only = false;
    out_pending->placed_only = false;
    out_pending->placed_hides = 0;
    out_pending->placed_fits = 0;
    out_pending->placed_entity = 0;
    const PlacedMasksFn placed_masks = placed_masks_.load(std::memory_order_acquire);
    if (!layout.equipment_valid || (active_count() == 0 && !placed_masks) || !mem.copy_in || !mem.copy_out ||
        !mem.current_entity_id || !mem.item_registry_find || !out_slots_ptr || !in_out_hide_mask || !params) {
        return false;
    }

    const void* ctx = nullptr;
    if (!mem.copy_in(reinterpret_cast<uintptr_t>(params), &ctx, sizeof(ctx), mem.user) || !ctx) {
        return false;
    }

    uint32_t entity_id = 0;
    if (!mem.current_entity_id(ctx, &entity_id, mem.user) || entity_id == 0) {
        return false;
    }

    const bool placed = placed_masks && placed_masks(entity_id, &out_pending->placed_hides, &out_pending->placed_fits,
                                                     placed_masks_user_);
    bool overridden = active_count() != 0 && copy_entity_effective(entity_id, &out_pending->ov);
    // An entity with only body tints still takes this resolve, for the preview's body records (the slots stay the game's).
    const bool body_tints = overridden && layout.preview_valid && layout.preview_body_count > 0 &&
                            out_pending->ov.has_body_colors;
    if (overridden && !out_pending->ov.has_any_equipment && !body_tints) overridden = false;
    if (!overridden && !placed) return false;
    out_pending->placed_entity = entity_id;
    out_pending->placed_only = !overridden;
    out_pending->body_only = overridden && !out_pending->ov.has_any_equipment;

    uint32_t orig_hide_mask = 0;
    if (!mem.copy_in(reinterpret_cast<uintptr_t>(in_out_hide_mask), &orig_hide_mask, sizeof(orig_hide_mask), mem.user)) {
        return false;
    }
    uint32_t orig_blend_mask = 0;
    if (opt_out_blend_mask &&
        !mem.copy_in(reinterpret_cast<uintptr_t>(opt_out_blend_mask), &orig_blend_mask, sizeof(orig_blend_mask), mem.user)) {
        return false;
    }

    out_pending->orig_hide_mask = orig_hide_mask;
    out_pending->orig_blend_mask = orig_blend_mask;
    out_pending->active = true;
    return true;
}

void Store::finish_equipment_visuals(const VisualLayout& layout, const VisualMemOps& mem,
                                     void* out_slots_ptr, uint32_t* in_out_hide_mask,
                                     uint32_t* opt_out_blend_mask, const void* params,
                                     const EquipmentPending& pending) const {
    if (!pending.active) return;
    const EntityEffective& ov = pending.ov;

    // The parts' own masks go on top of whatever the slots (the game's or the overrides') come to.
    const auto tell_added = [&](uint32_t worn) {
        if (placed_added_) placed_added_(pending.placed_entity, pending.placed_hides & ~worn, placed_masks_user_);
    };
    const auto placed_only_masks = [&] {
        uint32_t mask = 0;
        if (pending.placed_hides && mem.copy_in(reinterpret_cast<uintptr_t>(in_out_hide_mask), &mask, sizeof(mask), mem.user)) {
            tell_added(mask);
            mask |= pending.placed_hides;
            (void)mem.copy_out(reinterpret_cast<uintptr_t>(in_out_hide_mask), &mask, sizeof(mask), mem.user);
        }
        if (pending.placed_fits && opt_out_blend_mask &&
            mem.copy_in(reinterpret_cast<uintptr_t>(opt_out_blend_mask), &mask, sizeof(mask), mem.user)) {
            mask |= pending.placed_fits;
            (void)mem.copy_out(reinterpret_cast<uintptr_t>(opt_out_blend_mask), &mask, sizeof(mask), mem.user);
        }
    };
    if (pending.placed_only) {
        placed_only_masks();
        return;
    }

    GameVisualSpan span{};
    if (!mem.copy_in(reinterpret_cast<uintptr_t>(out_slots_ptr), &span, sizeof(span), mem.user)) return;
    if (!span.data || span.count < layout.slot_count || layout.slot_count == 0 || layout.slot_count > kMaxEngineVisualSlots) {
        return;
    }
    if (pending.body_only) {  // nothing to draw differently: only the preview's body tints
        if (layout.preview_valid) {
            t_preview_stash.array = span.data;
            stash_preview_body(layout, ov);
        }
        placed_only_masks();
        return;
    }

    const void* item_registry = nullptr;
    (void)mem.copy_in(reinterpret_cast<uintptr_t>(params) + layout.item_registry_param_off,
                      &item_registry, sizeof(item_registry), mem.user);

    GameVisualSlot slots[kMaxEngineVisualSlots]{};
    const size_t bytes = static_cast<size_t>(layout.slot_count) * sizeof(GameVisualSlot);
    if (!mem.copy_in(reinterpret_cast<uintptr_t>(span.data), slots, bytes, mem.user)) return;

    bool force_hide_shield = false;
    bool force_hide_main_hand = false;
    bool touched_slots = false;
    if (layout.preview_valid) {
        t_preview_stash.array = span.data;
        stash_preview_body(layout, ov);
    }

    for (uint32_t s = 0; s < kVisualEqSlotCount; ++s) {
        if (!ov.has_slot[s]) continue;
        const KilnVisualOverride& o = ov.slots[s];
        const uint32_t idx = layout.visual_slot_indices[s];
        if (idx >= layout.slot_count) continue;
        GameVisualSlot& entry = slots[idx];

        bool shows = false;
        if (o.mode == KILN_VISUAL_HIDE) {
            if (s <= KILN_VISUAL_FEET) {
                std::memset(&entry, 0, sizeof(entry));
                touched_slots = true;
            } else if (s == KILN_VISUAL_SHIELD) {
                force_hide_shield = true;
            } else if (s == KILN_VISUAL_MAIN_HAND) {
                force_hide_main_hand = true;
            }
        } else if (o.mode == KILN_VISUAL_ITEM) {
            shows = apply_item_and_dye(o, item_registry, mem, &entry, &touched_slots);
        } else if (o.mode == KILN_VISUAL_KEEP) {
            shows = apply_keep(o, item_registry, mem, &entry, &touched_slots);
        }
        if (shows && (o.flags & KILN_VISUAL_FLAG_COLORS) != 0 &&
            apply_colors(layout, mem, colors_, ov.colors[s], item_registry, &entry, &touched_slots)) {
            stash_preview_color(layout, s, idx, ov.colors[s], entry);
        }
    }

    // Hair and beard (since 0.2.0-dev.33.17): another style item, or none. Their colour is the worker's gradient tap's.
    if (layout.body_items_valid) {
        for (uint32_t k = 0; k < 2; ++k) {
            const uint32_t s = k == 0 ? KILN_VISUAL_HAIR : KILN_VISUAL_BEARD;
            if (!ov.has_slot[s]) continue;
            const KilnVisualOverride& o = ov.slots[s];
            const uint32_t idx = layout.body_slot_indices[k];
            if (idx >= layout.slot_count) continue;
            GameVisualSlot& entry = slots[idx];
            if (o.mode == KILN_VISUAL_HIDE) {
                std::memset(&entry, 0, sizeof(entry));
                touched_slots = true;
            } else if (o.mode == KILN_VISUAL_ITEM) {
                (void)apply_item_and_dye(o, item_registry, mem, &entry, &touched_slots);
            }
        }
    }

    // Remaining 13 humanoid body parts (since 0.2.0-dev.33.18, char-3-parts): replace a preset body part (or add into an empty
    // slot such as BodyPart_EyeBrow with APPLY_WHEN_EMPTY), or clear it on HIDE. Armour hiding and body-part hide/blend masks
    // are recomputed across all resolved slots right below.
    if (layout.body_parts_valid) {
        for (uint32_t k = 0; k < kBodyPartSlotCount; ++k) {
            const uint32_t s = KILN_VISUAL_BODY_HEAD + k;
            if (!ov.has_slot[s]) continue;
            const KilnVisualOverride& o = ov.slots[s];
            const uint32_t idx = layout.body_part_slot_indices[k];
            if (idx >= layout.slot_count) continue;
            GameVisualSlot& entry = slots[idx];
            if (o.mode == KILN_VISUAL_HIDE) {
                std::memset(&entry, 0, sizeof(entry));
                touched_slots = true;
            } else if (o.mode == KILN_VISUAL_ITEM) {
                (void)apply_item_and_dye(o, item_registry, mem, &entry, &touched_slots);
            }
        }
    }

    if (touched_slots) {
        if (!mem.copy_out(reinterpret_cast<uintptr_t>(span.data), slots, bytes, mem.user)) return;
    }

    uint32_t hide = pending.orig_hide_mask;
    uint32_t blend = pending.orig_blend_mask;
    for (uint32_t i = 0; i < layout.slot_count; ++i) {
        const uintptr_t info = reinterpret_cast<uintptr_t>(slots[i].item_info);
        if (!info) continue;
        uint32_t item_hide = 0;
        uint32_t item_blend = 0;
        if (mem.copy_in(info + layout.item_hide_mask_off, &item_hide, sizeof(item_hide), mem.user)) {
            hide |= item_hide;
        }
        if (mem.copy_in(info + layout.item_blend_shape_mask_off, &item_blend, sizeof(item_blend), mem.user)) {
            blend |= item_blend;
        }
    }

    if (force_hide_shield && layout.visual_slot_indices[KILN_VISUAL_SHIELD] < 32) {
        hide |= (1u << layout.visual_slot_indices[KILN_VISUAL_SHIELD]);
    }
    if (force_hide_main_hand && layout.visual_slot_indices[KILN_VISUAL_MAIN_HAND] < 32) {
        hide |= (1u << layout.visual_slot_indices[KILN_VISUAL_MAIN_HAND]);
    }

    if (pending.placed_hides) tell_added(hide);
    hide |= pending.placed_hides;
    blend |= pending.placed_fits;
    (void)mem.copy_out(reinterpret_cast<uintptr_t>(in_out_hide_mask), &hide, sizeof(hide), mem.user);
    if (opt_out_blend_mask) {
        (void)mem.copy_out(reinterpret_cast<uintptr_t>(opt_out_blend_mask), &blend, sizeof(blend), mem.user);
    }
}

uint32_t Store::apply_body_colors(const VisualLayout& layout, const BodyTapOps& ops, uintptr_t block, uintptr_t rbp,
                                  uintptr_t rsp) const {
    if (!layout.body_colors_valid || body_color_entities() == 0 || !ops.copy_in || !ops.copy_out ||
        !ops.current_entity_id || !block) {
        return 0;
    }
    // Only a row with a CharacterSetup gives its body slots these colours (the worker's own test).
    const void* setup = nullptr;
    if (!ops.copy_in(block + layout.worker_setup_off, &setup, sizeof(setup), ops.user) || !setup) return 0;
    const void* ctx = nullptr;
    if (!ops.copy_in(block, &ctx, sizeof(ctx), ops.user) || !ctx) return 0;
    uint32_t entity = 0;
    if (!ops.current_entity_id(ctx, &entity, ops.user) || entity == 0) return 0;

    uint32_t colors[3]{};
    uint32_t want = 0;
    {
        ReadGuard rg(this);
        const Snapshot* snap = rg.get();
        const EntityEffective* e = snap ? snap->find(entity) : nullptr;
        if (!e || !e->has_body_colors) return 0;
        want = body_color_winners(*e, colors);
    }
    const uintptr_t at[3] = {rbp + layout.worker_skin_local, rsp + layout.worker_eyebrow_local,
                             rsp + layout.worker_eye_local};
    uint32_t wrote = 0;
    for (uint32_t k = 0; k < 3; ++k) {
        if ((want & (1u << k)) != 0 && ops.copy_out(at[k], &colors[k], sizeof(uint32_t), ops.user)) wrote |= 1u << k;
    }
    return wrote;
}

bool Store::apply_hair_gradient(const VisualLayout& layout, const BodyTapOps& ops, uintptr_t block, uintptr_t rsp,
                                uint32_t* in_out_handle) const {
    if (!layout.hair_colors_valid || hair_color_entities() == 0 || !ops.copy_in || !ops.current_entity_id ||
        !ops.gradient_lookup || !block || !in_out_handle) {
        return false;
    }
    uint8_t engine_slot = 0;
    if (!ops.copy_in(rsp + layout.worker_slot_local, &engine_slot, sizeof(engine_slot), ops.user)) return false;
    uint32_t s = 0;
    if (engine_slot == layout.worker_hair_slot) {
        s = KILN_VISUAL_HAIR;
    } else if (engine_slot == layout.worker_beard_slot) {
        s = KILN_VISUAL_BEARD;
    } else {
        return false;
    }
    const void* ctx = nullptr;
    if (!ops.copy_in(block, &ctx, sizeof(ctx), ops.user) || !ctx) return false;
    uint32_t entity = 0;
    if (!ops.current_entity_id(ctx, &entity, ops.user) || entity == 0) return false;

    uint32_t color_id = 0;
    {
        ReadGuard rg(this);
        const Snapshot* snap = rg.get();
        const EntityEffective* e = snap ? snap->find(entity) : nullptr;
        if (!e || !e->has_hair_colors || !e->has_slot[s]) return false;
        const KilnVisualOverride& o = e->slots[s];
        if (o.mode == KILN_VISUAL_HIDE || (o.flags & KILN_VISUAL_FLAG_COLORS) == 0) return false;
        color_id = e->colors[s].color1;
    }
    if (color_id == 0) return false;
    const void* registry = nullptr;
    if (!ops.copy_in(block + layout.worker_gradients_off, &registry, sizeof(registry), ops.user) || !registry) return false;
    const uint32_t handle = ops.gradient_lookup(registry, color_id, ops.user);
    if (handle == 0) return false;  // that colour has no gradient here: the character's own stays
    *in_out_handle = handle;
    return true;
}

void Store::apply_equipment_visuals(const VisualLayout& layout, const VisualMemOps& mem,
                                  void* out_slots_ptr, uint32_t* in_out_hide_mask,
                                  uint32_t* opt_out_blend_mask, const void* params,
                                  ResolveEquipmentOrigFn call_orig, void* orig_user) const {
    if (!call_orig) return;
    EquipmentPending pending{};
    const bool ok = prepare_equipment_visuals(layout, mem, out_slots_ptr, in_out_hide_mask,
                                              opt_out_blend_mask, params, &pending);
    call_orig(out_slots_ptr, in_out_hide_mask, opt_out_blend_mask, params, orig_user);
    if (ok) {
        finish_equipment_visuals(layout, mem, out_slots_ptr, in_out_hide_mask,
                                 opt_out_blend_mask, params, pending);
    }
}

uint32_t apply_preview_colors(const Store& store, const VisualLayout& layout, const VisualMemOps& mem,
                              uintptr_t out_records, const void* selections) {
    PreviewColorStash& st = t_preview_stash;
    const void* const array = st.array;
    const uint32_t    mask = st.used_mask;
    uint32_t          body_mask = st.body_mask;
    st.array = nullptr;  // used once
    st.used_mask = 0;
    st.body_mask = 0;
    if (!array || (mask == 0 && body_mask == 0) || array != selections || !out_records || !mem.copy_in || !mem.copy_out ||
        !preview_geometry_fits(layout)) {
        return 0;
    }

    // The tick thread can clear an owner between the two hooks, even with the very same
    // selections and dye pointers. Check only this entity and only when the stash has colours.
    EntityEffective current{};
    if (!store.copy_entity_effective(st.entity, &current)) return 0;
    if (body_mask) {
        uint32_t colors[3]{};
        body_mask &= body_color_winners(current, colors);
        for (uint32_t k = 0; k < 3; ++k)
            if (st.body_color[k] != colors[k]) body_mask &= ~(1u << k);
    }
    uint32_t patched = 0;
    for (uint32_t j = 0; j < layout.preview_record_count; ++j) {
        if ((mask & (1u << j)) == 0) continue;
        const PreviewColorSlot& want = st.slots[j];
        const uint32_t s = want.source;
        const auto& colors = current.colors[s];
        if (!current.has_slot[s] || !(current.slots[s].flags & KILN_VISUAL_FLAG_COLORS) ||
            colors.color0 != want.color[0] || colors.color1 != want.color[1] || colors.color2 != want.color[2]) continue;

        // Still the item and the dye pointer the resolve left? (Something between the two calls may have changed the array.)
        GameVisualSlot now{};
        if (!mem.copy_in(reinterpret_cast<uintptr_t>(selections) + static_cast<uintptr_t>(j) * sizeof(GameVisualSlot), &now,
                         sizeof(now), mem.user)) {
            continue;
        }
        if (now.item_info != want.item_info || now.dye_item_info != want.dye_item_info) continue;

        // The record draws a model (the stock producer sets the colours byte only for one).
        const uintptr_t rec = out_records + static_cast<uintptr_t>(j) * layout.preview_record_stride;
        VisualGuid guid{};
        if (!mem.copy_in(rec + layout.preview_guid_off, guid.b, sizeof(guid.b), mem.user) || guid.is_zero()) continue;

        // Colours first, then the byte the consumer tests.
        bool ok = true;
        for (uint32_t i = 0; i < 3 && ok; ++i) {
            ok = mem.copy_out(rec + layout.preview_color_off[i], &want.color[i], sizeof(uint32_t), mem.user);
        }
        const uint8_t one = 1;
        if (ok && mem.copy_out(rec + layout.preview_flag_off, &one, sizeof(one), mem.user)) ++patched;
    }

    // Body tints (char-1b-body): the body records the producer gave the character's colours (a model, its flag set) take
    // the entity's skin, eyebrow and eye colours in place of the game's, each colour the entity sets and no other. A record
    // without the flag (no CharacterSetup) is left alone: setting it would draw the other colours from an empty record.
    const uint32_t body_count = std::min(layout.preview_body_count, layout.preview_record_count);
    for (uint32_t j = 0; body_mask != 0 && j < body_count; ++j) {
        if ((mask & (1u << j)) != 0) continue;  // an equipment colour already went there
        const uintptr_t rec = out_records + static_cast<uintptr_t>(j) * layout.preview_record_stride;
        VisualGuid guid{};
        uint8_t    flag = 0;
        if (!mem.copy_in(rec + layout.preview_guid_off, guid.b, sizeof(guid.b), mem.user) || guid.is_zero()) continue;
        if (!mem.copy_in(rec + layout.preview_flag_off, &flag, sizeof(flag), mem.user) || flag == 0) continue;
        bool ok = true;
        for (uint32_t k = 0; k < 3 && ok; ++k) {
            if ((body_mask & (1u << k)) == 0) continue;
            ok = mem.copy_out(rec + layout.preview_color_off[k], &st.body_color[k], sizeof(uint32_t), mem.user);
        }
        if (ok) ++patched;
    }
    return patched;
}

void discard_preview_colors() {
    t_preview_stash.array = nullptr;
    t_preview_stash.used_mask = 0;
    t_preview_stash.body_mask = 0;
}

void Store::apply_glider_spawn(const VisualLayout& layout, const VisualMemOps& mem,
                               uintptr_t rsi_iter, uintptr_t* in_out_rax_item_info) const {
    if (!layout.glider_valid || active_count() == 0 || !mem.copy_in || !mem.current_entity_id ||
        !mem.item_registry_find || !rsi_iter || !in_out_rax_item_info || !*in_out_rax_item_info) {
        return;
    }

    uint8_t equip_slot = 0;
    if (!mem.copy_in(*in_out_rax_item_info + layout.item_equip_slot_off, &equip_slot, sizeof(equip_slot), mem.user)) {
        return;
    }
    if (equip_slot != layout.glider_equip_slot) return;

    const void* ctx = nullptr;
    if (!mem.copy_in(rsi_iter, &ctx, sizeof(ctx), mem.user) || !ctx) return;

    uint32_t entity_id = 0;
    if (!mem.current_entity_id(ctx, &entity_id, mem.user) || entity_id == 0) return;

    uint32_t item_id = 0;
    {
        ReadGuard rg(this);
        const auto* snap = rg.get();
        const auto* found = snap ? snap->find(entity_id) : nullptr;
        if (!found || !found->server_glider) return;
        item_id = found->server_glider;
    }

    const void* item_registry = nullptr;
    if (!mem.copy_in(rsi_iter + layout.spawn_item_registry_off, &item_registry, sizeof(item_registry), mem.user) ||
        !item_registry) {
        return;
    }

    const void* sub_info = nullptr;
    if (!mem.item_registry_find(item_id, item_registry, &sub_info, mem.user) || !sub_info) return;

    uint64_t placed_guid[2]{};
    if (!mem.copy_in(reinterpret_cast<uintptr_t>(sub_info) + layout.item_placed_entity_off,
                     placed_guid, sizeof(placed_guid), mem.user)) {
        return;
    }
    if (placed_guid[0] == 0 && placed_guid[1] == 0) return;

    *in_out_rax_item_info = reinterpret_cast<uintptr_t>(sub_info);
}

void Store::copy_equipment_entities(std::vector<EntityEffective>* out) const {
    out->clear();
    ReadGuard rg(this);
    const Snapshot* snap = rg.get();
    if (!snap || snap->entities.empty()) return;
    out->reserve(snap->entities.size());
    for (const EntityEffective& e : snap->entities) {
        if (e.has_any_equipment) out->push_back(e);
    }
}

bool VisualGuid::operator==(const VisualGuid& o) const {
    return std::memcmp(b, o.b, sizeof(b)) == 0;
}

namespace {

bool inv_slot_has_item(const VisualLayout& layout, const EntityVisualOps& ops, uintptr_t inv_slot_addr) {
    if (!ops.read_inventory || !ops.copy_in || layout.inv_slot_stride == 0 || layout.inv_slot_count == 0) return false;
    uint32_t inv_entity = 0;
    uint8_t slot_index = 0;
    if (!ops.copy_in(inv_slot_addr + layout.slot_id_entity_off, &inv_entity, sizeof(inv_entity), ops.user)) return false;
    if (!ops.copy_in(inv_slot_addr + layout.slot_id_index_off, &slot_index, sizeof(slot_index), ops.user)) return false;
    if (inv_entity == 0 || slot_index >= layout.inv_slot_count) return false;

    uint32_t inv_sz = 0;
    const void* inv = ops.read_inventory(inv_entity, &inv_sz, ops.user);
    if (!inv || inv_sz < layout.inv_size) return false;

    const uintptr_t stack_addr = reinterpret_cast<uintptr_t>(inv) + layout.inv_slots_off +
                                 static_cast<uintptr_t>(slot_index) * layout.inv_slot_stride + layout.inv_slot_id_off;
    uint32_t item_id = 0;
    if (!ops.copy_in(stack_addr, &item_id, sizeof(item_id), ops.user)) return false;
    return item_id != 0;
}

bool holder_has_real_item(const VisualLayout& layout, const EntityVisualOps& ops, uint32_t holder_id, uint32_t slot) {
    if (!layout.slot_selection_valid || !ops.read_slot_selection || !ops.copy_in) return false;
    uint32_t sel_sz = 0;
    const void* sel = ops.read_slot_selection(holder_id, &sel_sz, ops.user);
    if (!sel || sel_sz < layout.slot_sel_size) return false;
    const uintptr_t base = reinterpret_cast<uintptr_t>(sel);

    if (slot == KILN_VISUAL_MAIN_HAND) {
        uint32_t item_id = 0;
        if (!ops.copy_in(base + layout.slot_sel_action_item_id_off, &item_id, sizeof(item_id), ops.user)) return false;
        return item_id != 0;
    }
    if (slot == KILN_VISUAL_SHIELD) {
        return inv_slot_has_item(layout, ops, base + layout.slot_sel_shield_off);
    }
    if (slot <= KILN_VISUAL_FEET) {
        return inv_slot_has_item(layout, ops, base + layout.slot_sel_vanity_off[slot]) ||
               inv_slot_has_item(layout, ops, base + layout.slot_sel_armour_off[slot]);
    }
    return false;
}

bool is_owned_visual_alive(const VisualLayout& layout, const EntityVisualOps& ops, uint32_t visual_id, uint32_t holder_id) {
    if (visual_id == 0 || !ops.read_despawn_link || !ops.copy_in) return false;
    uint32_t sz = 0;
    const void* dl = ops.read_despawn_link(visual_id, &sz, ops.user);
    if (!dl || sz < layout.despawn_link_parent_off + sizeof(uint32_t)) return false;
    uint32_t parent = 0;
    if (!ops.copy_in(reinterpret_cast<uintptr_t>(dl) + layout.despawn_link_parent_off, &parent, sizeof(parent), ops.user)) {
        return false;
    }
    return parent == holder_id;
}

} // namespace

void EntityVisualTracker::reset() {
    tracked_.clear();
    scratch_entities_.clear();
    last_session_ = 0;
    step_ = 0;
}

uint32_t EntityVisualTracker::spawned_entity_for(uint32_t holder_id, uint32_t slot) const {
    auto it = tracked_.find(TrackedKey{holder_id, slot});
    return it != tracked_.end() ? it->second.spawned_id : 0u;
}

void EntityVisualTracker::reconcile(const Store& store, const VisualLayout& layout, const EntityVisualOps& ops,
                                    const void* item_registry, uint64_t world_session) {
    if (world_session != last_session_) {
        tracked_.clear();
        last_session_ = world_session;
        step_ = 0;
    }
    ++step_;

    if (store.active_count() == 0 && tracked_.empty()) return;
    if (!layout.entity_visuals_valid || !item_registry || !ops.copy_in || !ops.item_registry_find ||
        !ops.read_ag_slots || !ops.read_despawn_link || !ops.create_visual_entity || !ops.destroy_visual_entity) {
        return;
    }

    store.copy_equipment_entities(&scratch_entities_);

    std::unordered_map<TrackedKey, DesiredVisual, TrackedKeyHash> desired;
    for (const EntityEffective& e : scratch_entities_) {
        const uint32_t holder = e.entity_id;

        // Entities carrying both Equipment and PlayerState are handled natively by the game's equipment_visuals.
        uint32_t eq_sz = 0;
        uint32_t ps_sz = 0;
        const bool has_equipment = ops.read_equipment && ops.read_equipment(holder, &eq_sz, ops.user) != nullptr;
        const bool has_player_state = ops.read_player_state && ops.read_player_state(holder, &ps_sz, ops.user) != nullptr;
        if (has_equipment && has_player_state) continue;

        // Require ServerAnimationGraphSlotComponent so the entity exists and exposes bone attachment slots.
        uint32_t ag_sz = 0;
        if (!ops.read_ag_slots(holder, &ag_sz, ops.user)) continue;

        // Respect Hide.isHidden when present on the holder.
        if (layout.hide_valid && ops.read_hide) {
            uint32_t hide_sz = 0;
            const void* hide_ptr = ops.read_hide(holder, &hide_sz, ops.user);
            if (hide_ptr && hide_sz >= layout.hide_is_hidden_off + sizeof(uint8_t)) {
                uint8_t hidden = 0;
                if (ops.copy_in(reinterpret_cast<uintptr_t>(hide_ptr) + layout.hide_is_hidden_off,
                                &hidden, sizeof(hidden), ops.user) && hidden != 0) {
                    continue;
                }
            }
        }

        for (uint32_t s = 0; s < kVisualEqSlotCount; ++s) {
            if (!e.has_slot[s]) continue;
            const KilnVisualOverride& ov = e.slots[s];
            if ((ov.flags & KILN_VISUAL_FLAG_LOCAL_PREVIEW) != 0) continue;
            if (ov.mode != KILN_VISUAL_ITEM || ov.item_id == 0) continue;
            if ((ov.flags & KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY) == 0 &&
                !holder_has_real_item(layout, ops, holder, s)) {
                continue;
            }

            const void* item_info = nullptr;
            if (!ops.item_registry_find(ov.item_id, item_registry, &item_info, ops.user) || !item_info) continue;

            uint8_t equip_slot = 0;
            if (!ops.copy_in(reinterpret_cast<uintptr_t>(item_info) + layout.item_equip_slot_off,
                             &equip_slot, sizeof(equip_slot), ops.user)) {
                continue;
            }
            // Reject EquipmentSlotType::Invalid (0) so saveable non-equipment world props are never spawned.
            if (equip_slot == layout.invalid_equip_slot) continue;

            VisualGuid guid{};
            if (!ops.copy_in(reinterpret_cast<uintptr_t>(item_info) + layout.item_visual_entity_off,
                             guid.b, sizeof(guid.b), ops.user)) {
                continue;
            }
            if (guid.is_zero()) continue;

            desired[TrackedKey{holder, s}] = DesiredVisual{ov.item_id, guid};
        }
    }

    // Pass 1: clean up removed/replaced visual entities and verify liveness of existing ones.
    for (auto it = tracked_.begin(); it != tracked_.end();) {
        const TrackedKey key = it->first;
        TrackedVisual& rec = it->second;
        auto dit = desired.find(key);
        // A refused destroy (the job's command buffer is full) keeps the record so the destroy is retried next step,
        // as the game's own equipment_visuals keeps its cached id; dropping it would orphan the entity on the holder.
        if (dit == desired.end()) {
            if (rec.spawned_id != 0 &&
                (step_ <= rec.created_step + 1 || is_owned_visual_alive(layout, ops, rec.spawned_id, key.holder_id)) &&
                !ops.destroy_visual_entity(key.holder_id, rec.spawned_id, ops.user)) {
                ++it;
                continue;
            }
            it = tracked_.erase(it);
            continue;
        }

        const DesiredVisual& want = dit->second;
        if (rec.guid != want.guid) {
            if (rec.spawned_id != 0 &&
                (step_ <= rec.created_step + 1 || is_owned_visual_alive(layout, ops, rec.spawned_id, key.holder_id)) &&
                !ops.destroy_visual_entity(key.holder_id, rec.spawned_id, ops.user)) {
                // Keep the old entity tracked (pass 2 skips it): no second weapon until its destroy is queued.
                ++it;
                continue;
            }
            rec = TrackedVisual{};
            rec.item_id = want.item_id;
            rec.guid = want.guid;
        } else {
            rec.item_id = want.item_id;
            if (!rec.failed && rec.spawned_id != 0 && step_ > rec.created_step) {
                if (is_owned_visual_alive(layout, ops, rec.spawned_id, key.holder_id)) {
                    rec.seen_alive = true;
                } else if (rec.seen_alive) {
                    rec.spawned_id = 0;
                    rec.seen_alive = false;
                    if (rec.attempts >= kMaxSpawnAttempts) rec.failed = true;
                } else if (step_ >= rec.created_step + 2) {
                    // Never materialized in the ECS (unknown template or engine refusal): stop retrying.
                    rec.spawned_id = 0;
                    rec.failed = true;
                }
            }
        }
        ++it;
    }

    // Pass 2: spawn missing visual entities.
    for (const auto& [key, want] : desired) {
        TrackedVisual& rec = tracked_[key];
        if (rec.spawned_id != 0 || rec.failed) continue;
        if (rec.attempts >= kMaxSpawnAttempts) {
            rec.failed = true;
            continue;
        }
        ++rec.attempts;
        rec.item_id = want.item_id;
        rec.guid = want.guid;
        const uint32_t new_id = ops.create_visual_entity(key.holder_id, want.guid, ops.user);
        if (new_id != 0) {
            rec.spawned_id = new_id;
            rec.created_step = step_;
            rec.seen_alive = false;
        } else if (rec.attempts >= kMaxSpawnAttempts) {
            rec.failed = true;
        }
    }
}

} // namespace kvis
