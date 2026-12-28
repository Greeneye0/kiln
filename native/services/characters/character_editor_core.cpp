// SPDX-License-Identifier: MIT
#include "character_editor_core.h"

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>

namespace kiln::chareditor {

namespace {

constexpr uint32_t kColorWhite = 0xffffffffu;            // ABGR white
constexpr uint32_t kColorGold = 0xff5eb4e6u;             // ABGR warm ember gold (#E6B45E)
constexpr uint32_t kColorTileBg = 0xcc24201cu;           // ABGR dark slate
constexpr uint32_t kColorTileFallback = 0xff35302au;     // ABGR neutral stone
constexpr uint32_t kColorTrackEmpty = 0xcc2e2924u;       // ABGR muted slider track
constexpr uint32_t kColorButtonBg = 0xe03d342bu;         // ABGR warm dark button
constexpr uint32_t kColorButtonDisabled = 0x8824201cu;   // ABGR muted disabled button
constexpr uint32_t kColorTextMuted = 0xff9aa4b0u;        // ABGR muted text
constexpr uint32_t kSliderSegments = 10u;

std::string copy_str(KilnStr s) {
    if (!s.ptr || s.len == 0) return {};
    const size_t n = std::min(s.len, kMaxTextLen);
    return std::string(s.ptr, n);
}

void write_fixed_str(char* dst, size_t cap, std::string_view s, uint16_t* out_len = nullptr) {
    if (!dst || cap == 0) return;
    const size_t n = std::min(cap - 1, s.size());
    if (n > 0) std::memcpy(dst, s.data(), n);
    dst[n] = '\0';
    if (out_len) *out_len = static_cast<uint16_t>(n);
}

uint32_t read_u32_le(const uint8_t* p) {
    uint32_t v = 0;
    std::memcpy(&v, p, sizeof(v));
    return v;
}

void write_u32_le(uint8_t* p, uint32_t v) { std::memcpy(p, &v, sizeof(v)); }

bool is_zero_guid(const uint8_t* p) {
    for (int i = 0; i < 16; ++i)
        if (p[i] != 0) return false;
    return true;
}

struct FrameGuard {
    UiOps& ops;
    uintptr_t h;
    explicit FrameGuard(UiOps& o, uintptr_t handle) : ops(o), h(handle) {}
    ~FrameGuard() {
        if (h) ops.end_frame(h);
    }
    FrameGuard(const FrameGuard&) = delete;
    FrameGuard& operator=(const FrameGuard&) = delete;
};

}  // namespace

float snap_slider(float raw, float min_v, float max_v, float step) noexcept {
    if (!std::isfinite(min_v)) min_v = 0.0f;
    if (!std::isfinite(max_v) || max_v < min_v) max_v = min_v;
    if (!std::isfinite(raw)) raw = min_v;
    float v = std::clamp(raw, min_v, max_v);
    if (std::isfinite(step) && step > 0.0f && max_v > min_v) {
        const float k = std::round((v - min_v) / step);
        v = std::clamp(min_v + k * step, min_v, max_v);
    }
    return v;
}

float step_slider(float cur, int delta, float min_v, float max_v, float step) noexcept {
    if (!std::isfinite(min_v)) min_v = 0.0f;
    if (!std::isfinite(max_v) || max_v <= min_v) return min_v;
    const float eff_step = (std::isfinite(step) && step > 0.0f) ? step : ((max_v - min_v) / static_cast<float>(kSliderSegments));
    return snap_slider(cur + static_cast<float>(delta) * eff_step, min_v, max_v, (std::isfinite(step) && step > 0.0f) ? step : 0.0f);
}

std::string format_slider_value(float v, float step) {
    char buf[32];
    if (!std::isfinite(v)) v = 0.0f;
    if (std::isfinite(step) && step >= 1.0f && std::fabs(step - std::round(step)) < 1e-4f) {
        std::snprintf(buf, sizeof(buf), "%.0f", static_cast<double>(std::round(v)));
    } else if (std::isfinite(step) && step >= 0.099f) {
        std::snprintf(buf, sizeof(buf), "%.1f", static_cast<double>(v));
    } else {
        std::snprintf(buf, sizeof(buf), "%.2f", static_cast<double>(v));
    }
    return std::string(buf);
}

Core::Core(Now now) : now_(now) {}

void Core::erase_owner_locked(KilnOwner owner, std::vector<uint64_t>* released_pool_keys) {
    tabs_.erase(std::remove_if(tabs_.begin(), tabs_.end(), [owner](const TabDef& t) { return t.owner == owner; }), tabs_.end());
    previews_.erase(std::remove_if(previews_.begin(), previews_.end(), [owner](const PreviewEntry& p) { return p.owner == owner; }),
                    previews_.end());
    if (released_pool_keys) {
        for (const auto& a : images_) {
            if (a.owner == owner && a.pool_key) released_pool_keys->push_back(a.pool_key);
        }
    }
    images_.erase(std::remove_if(images_.begin(), images_.end(), [owner](const ImageAsset& a) { return a.owner == owner; }),
                  images_.end());
    presets_.clear(&owner);
    // Retirement can beat the managed cancel. Its NOT_FOUND then promises a result, even for an unasked request.
    if (open_.id && open_.owner == owner && !open_.asked) end_open_locked(KILN_CHAR_EDITOR_OPEN_MOD_UNLOADED);
}

void Core::mark_owner_revoked(KilnOwner owner, std::vector<uint64_t>* released_pool_keys) {
    if (!owner) return;
    std::lock_guard lk(mu_);
    if (std::find(revoked_.begin(), revoked_.end(), owner) == revoked_.end()) revoked_.push_back(owner);
    erase_owner_locked(owner, released_pool_keys);
}

KilnResult Core::set_tab(KilnOwner owner, const KilnCharEditorTab* tab) {
    if (!owner || !tab || tab->size < sizeof(KilnCharEditorTab)) return KILN_ERR_INVALID_ARGUMENT;
    if (tab->tab_id == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (tab->row_count > 0 && !tab->rows) return KILN_ERR_INVALID_ARGUMENT;

    TabDef def;
    def.owner = owner;
    def.tab_id = tab->tab_id;
    def.modes = (tab->modes & KILN_CHAR_EDITOR_SHOW_BOTH)
                    ? (tab->modes & static_cast<uint32_t>(KILN_CHAR_EDITOR_SHOW_BOTH))
                    : static_cast<uint32_t>(KILN_CHAR_EDITOR_SHOW_BOTH);
    def.order = tab->order;
    def.icon = tab->icon < kVanillaTabCount ? tab->icon : static_cast<uint32_t>(KILN_CHAR_EDITOR_ICON_BODY);
    def.camera = tab->camera <= KILN_CHAR_EDITOR_CAM_EYES ? tab->camera : static_cast<uint32_t>(KILN_CHAR_EDITOR_CAM_DEFAULT);
    def.icon_image_key = tab->icon_image_key;
    def.title = copy_str(tab->title);
    if (def.title.empty()) def.title = "Custom";

    def.rows.reserve(tab->row_count);
    for (uint32_t i = 0; i < tab->row_count; ++i) {
        const KilnCharEditorRow& r = tab->rows[i];
        if (r.size < sizeof(KilnCharEditorRow)) return KILN_ERR_INVALID_ARGUMENT;
        if (r.kind < KILN_CHAR_EDITOR_ROW_LABEL || r.kind > KILN_CHAR_EDITOR_ROW_BUTTON) return KILN_ERR_INVALID_ARGUMENT;
        if (r.item_count > 0 && !r.items) return KILN_ERR_INVALID_ARGUMENT;
        RowDef rd;
        rd.kind = r.kind;
        rd.row_id = r.row_id;
        rd.label = copy_str(r.label);
        rd.color_rgba = r.color_rgba;
        rd.columns = r.columns;
        rd.tile_aspect = (std::isfinite(r.tile_aspect) && r.tile_aspect > 0.0f) ? std::clamp(r.tile_aspect, 0.4f, 2.5f) : 1.0f;
        rd.selected_index = r.selected_index;
        rd.min_value = std::isfinite(r.min_value) ? r.min_value : 0.0f;
        rd.max_value = (std::isfinite(r.max_value) && r.max_value >= rd.min_value) ? r.max_value : rd.min_value;
        rd.step = (std::isfinite(r.step) && r.step >= 0.0f) ? r.step : 0.0f;
        rd.value = snap_slider(r.value, rd.min_value, rd.max_value, rd.step);
        rd.checked = r.checked ? 1u : 0u;
        rd.flags = r.flags;
        rd.items.reserve(r.item_count);
        for (uint32_t j = 0; j < r.item_count; ++j) {
            const KilnCharEditorItem& it = r.items[j];
            if (it.size < sizeof(KilnCharEditorItem)) return KILN_ERR_INVALID_ARGUMENT;
            ItemDef id;
            id.color_rgba = it.color_rgba;
            id.image_key = it.image_key;
            id.label = copy_str(it.label);
            rd.items.push_back(std::move(id));
        }
        def.rows.push_back(std::move(rd));
    }

    std::lock_guard lk(mu_);
    if (std::find(revoked_.begin(), revoked_.end(), owner) != revoked_.end()) return KILN_ERR_REVOKED;
    for (auto& existing : tabs_) {
        if (existing.owner == owner && existing.tab_id == def.tab_id) {
            existing = std::move(def);
            return KILN_OK;
        }
    }
    tabs_.push_back(std::move(def));
    return KILN_OK;
}

KilnResult Core::remove_tab(KilnOwner owner, uint64_t tab_id) {
    if (!owner || tab_id == 0) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    const auto it = std::find_if(tabs_.begin(), tabs_.end(),
                                 [owner, tab_id](const TabDef& t) { return t.owner == owner && t.tab_id == tab_id; });
    if (it == tabs_.end()) return KILN_ERR_NOT_FOUND;
    tabs_.erase(it);
    return KILN_OK;
}

KilnResult Core::clear_owner(KilnOwner owner, std::vector<uint64_t>* released_pool_keys) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    erase_owner_locked(owner, released_pool_keys);
    return KILN_OK;
}

KilnResult Core::set_preview(KilnOwner owner, uint32_t layer, const KilnCharEditorPreview* preview) {
    if (!owner || layer > KILN_CHAR_EDITOR_PREVIEW_LAYER_EDITOR) return KILN_ERR_INVALID_ARGUMENT;
    if (preview && preview->size < sizeof(KilnCharEditorPreview)) return KILN_ERR_INVALID_ARGUMENT;

    std::lock_guard lk(mu_);
    if (std::find(revoked_.begin(), revoked_.end(), owner) != revoked_.end()) return KILN_ERR_REVOKED;
    previews_.erase(std::remove_if(previews_.begin(), previews_.end(),
                                   [owner, layer](const PreviewEntry& p) { return p.owner == owner && p.layer == layer; }),
                    previews_.end());
    if (preview && preview->flags != 0) {
        PreviewEntry e;
        e.owner = owner;
        e.layer = layer;
        e.seq = next_preview_seq_++;
        e.data = *preview;
        previews_.push_back(e);
    }
    return KILN_OK;
}

KilnResult Core::set_draft(const uint8_t* setup44) {
    if (!setup44) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    return set_draft_locked(setup44);
}

KilnResult Core::draft_preset(const uint8_t* setup44, uint64_t pick) {
    if (!setup44) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    return pick == presets_.pick() ? set_draft_locked(setup44) : KILN_ERR_NOT_FOUND;
}

KilnResult Core::set_draft_locked(const uint8_t* setup44) {
    if (mode_ == KILN_CHAR_EDITOR_MODE_NONE) return KILN_ERR_UNAVAILABLE;
    std::memcpy(pending_draft_.data(), setup44, KILN_CHAR_EDITOR_SETUP_BYTES);
    has_pending_draft_ = true;
    std::memcpy(draft_.data(), setup44, KILN_CHAR_EDITOR_SETUP_BYTES);
    return KILN_OK;
}

uint64_t Core::begin_pick(uint64_t key) {
    std::lock_guard lk(mu_);
    has_pending_draft_ = false;
    need_sync_vanilla_selections_ = false;
    return presets_.picked(key);
}

void Core::push_pick(uint32_t kind, uint64_t key, uint64_t pick) {
    std::lock_guard lk(mu_);
    KilnCharEditorEvent ev{};
    ev.size = sizeof(ev);
    ev.kind = kind;
    ev.mode = mode_;
    ev.tab_id = key;
    ev.row_id = pick;
    ev.slot = slot_;
    std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
    push_event_locked(ev);
}

KilnResult Core::supply_image(KilnOwner owner, uint64_t key, uint32_t width, uint32_t height, const uint8_t* rgba8,
                              uint32_t stride, uint64_t* out_pool_key, uint64_t* out_replaced_pool_key) {
    if (out_replaced_pool_key) *out_replaced_pool_key = 0;
    if (!owner || key == 0 || !rgba8 || width == 0 || height == 0 || width > kMaxImageDim || height > kMaxImageDim)
        return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t row_bytes = width * 4u;
    const uint32_t src_stride = stride == 0 ? row_bytes : stride;
    if (src_stride < row_bytes) return KILN_ERR_INVALID_ARGUMENT;
    const size_t total = static_cast<size_t>(row_bytes) * static_cast<size_t>(height);

    std::lock_guard lk(mu_);
    if (std::find(revoked_.begin(), revoked_.end(), owner) != revoked_.end()) return KILN_ERR_REVOKED;

    uint64_t owner_bytes = 0;
    ImageAsset* existing = nullptr;
    for (auto& a : images_) {
        if (a.owner == owner) {
            if (a.key == key) existing = &a;
            else owner_bytes += a.rgba8.size();
        }
    }
    if (owner_bytes + total > kMaxImageBytesPerOwner) return KILN_ERR_BUFFER_TOO_SMALL;

    std::vector<uint8_t> pixels(total);
    for (uint32_t y = 0; y < height; ++y) {
        std::memcpy(pixels.data() + static_cast<size_t>(y) * row_bytes, rgba8 + static_cast<size_t>(y) * src_stride, row_bytes);
    }

    if (existing) {
        existing->width = width;
        existing->height = height;
        existing->rgba8 = std::move(pixels);
        existing->needs_supply = true;
        if (out_replaced_pool_key) *out_replaced_pool_key = existing->pool_key;
        existing->pool_key = next_pool_key_++;  // fresh pool key because native_image keys are immutable
        if (out_pool_key) *out_pool_key = existing->pool_key;
        return KILN_OK;
    }

    ImageAsset asset;
    asset.owner = owner;
    asset.key = key;
    asset.pool_key = next_pool_key_++;
    asset.width = width;
    asset.height = height;
    asset.rgba8 = std::move(pixels);
    asset.needs_supply = true;
    if (out_pool_key) *out_pool_key = asset.pool_key;
    images_.push_back(std::move(asset));
    return KILN_OK;
}

KilnResult Core::release_image(KilnOwner owner, uint64_t key, uint64_t* out_pool_key) {
    if (!owner || key == 0) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    const auto it = std::find_if(images_.begin(), images_.end(),
                                 [owner, key](const ImageAsset& a) { return a.owner == owner && a.key == key; });
    if (it == images_.end()) {
        if (out_pool_key) *out_pool_key = 0;
        return KILN_OK;
    }
    if (out_pool_key) *out_pool_key = it->pool_key;
    images_.erase(it);
    return KILN_OK;
}

bool Core::has_pending_image_uploads(uint32_t current_epoch) {
    std::lock_guard lk(mu_);
    if (images_.empty()) return false;
    if (current_epoch != image_epoch_) return true;
    return std::any_of(images_.begin(), images_.end(), [](const ImageAsset& a) { return a.needs_supply; });
}

std::vector<ImageAsset> Core::take_pending_image_uploads(uint32_t current_epoch) {
    std::lock_guard lk(mu_);
    std::vector<ImageAsset> out;
    if (current_epoch != image_epoch_) {
        image_epoch_ = current_epoch;
        for (auto& a : images_) a.needs_supply = true;
    }
    for (auto& a : images_) {
        if (a.needs_supply) {
            a.needs_supply = false;
            out.push_back(a);
        }
    }
    return out;
}

uint64_t Core::lookup_image_pool_key(KilnOwner owner, uint64_t key) {
    if (!owner || key == 0) return 0;
    std::lock_guard lk(mu_);
    for (const auto& a : images_) {
        if (a.owner == owner && a.key == key) return a.pool_key;
    }
    return 0;
}

void Core::note_image_epoch_moved(uint32_t new_epoch) {
    std::lock_guard lk(mu_);
    if (new_epoch == image_epoch_) return;
    image_epoch_ = new_epoch;
    for (auto& a : images_) a.needs_supply = true;
}

void Core::push_event_locked(const KilnCharEditorEvent& ev) {
    if (events_.size() >= kMaxEvents) {
        // Never strand an accepted request or lose the owner of its screen. Prefer to drop a widget event.
        auto victim = std::find_if(events_.begin(), events_.end(), [](const auto& e) {
            return e.kind == KILN_CHAR_EDITOR_EV_ROW_ACTION || e.kind == KILN_CHAR_EDITOR_EV_TAB_CHANGED;
        });
        if (victim == events_.end()) {
            if (ev.kind == KILN_CHAR_EDITOR_EV_ROW_ACTION || ev.kind == KILN_CHAR_EDITOR_EV_TAB_CHANGED) return;
            victim = std::find_if(events_.begin(), events_.end(), [](const auto& e) {
                return e.kind != KILN_CHAR_EDITOR_EV_OPEN_RESULT && !e.tab_id;
            });
        }
        if (victim == events_.end()) return;
        events_.erase(victim);
    }
    events_.push_back(ev);
}

KilnResult Core::poll_events(KilnCharEditorEvent* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap > 0 && !out)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    const uint32_t n = static_cast<uint32_t>(std::min<size_t>(cap, events_.size()));
    for (uint32_t i = 0; i < n; ++i) {
        out[i] = events_.front();
        events_.pop_front();
    }
    *count = n;
    return KILN_OK;
}

void Core::fill_status(uint32_t avail_flags, std::string_view reason, KilnCharEditorStatus* out) {
    if (!out || out->size < sizeof(KilnCharEditorStatus)) return;
    std::lock_guard lk(mu_);
    out->size = sizeof(KilnCharEditorStatus);
    out->flags = avail_flags;
    out->tab_count = static_cast<uint32_t>(tabs_.size());
    out->mode = mode_;
    out->frames = frames_;
    write_fixed_str(out->reason, sizeof(out->reason), reason);
}

void Core::fill_state(uint32_t avail_flags, KilnCharEditorState* out) {
    if (!out || out->size < sizeof(KilnCharEditorState)) return;
    std::lock_guard lk(mu_);
    out->size = sizeof(KilnCharEditorState);
    out->mode = mode_;
    out->available = avail_flags;
    out->active_tab_index = active_tab_;
    out->active_mod_tab_id = active_mod_tab_id_;
    out->active_mod_tab_owner = active_mod_tab_owner_;
    out->slot = slot_;
    out->has_guid = has_guid_ ? 1u : 0u;
    std::memcpy(out->character_guid, guid_.data(), 16);
    std::memcpy(out->draft_setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
    write_fixed_str(out->name, sizeof(out->name), name_, &out->name_len);
}

bool Core::has_tabs_for_mode(uint32_t mode) {
    std::lock_guard lk(mu_);
    const uint32_t bit = mode == KILN_CHAR_EDITOR_MODE_CREATOR ? static_cast<uint32_t>(KILN_CHAR_EDITOR_SHOW_CREATOR)
                         : mode == KILN_CHAR_EDITOR_MODE_BARBER ? static_cast<uint32_t>(KILN_CHAR_EDITOR_SHOW_BARBER)
                                                                : 0u;
    if (!bit) return false;
    for (const auto& t : tabs_)
        if (t.modes & bit) return true;
    return false;
}

uint32_t Core::current_mode() {
    std::lock_guard lk(mu_);
    return mode_;
}

uint16_t Core::active_creator_slot() {
    std::lock_guard lk(mu_);
    return mode_ == KILN_CHAR_EDITOR_MODE_CREATOR ? slot_ : 0xffffu;
}

bool Core::has_active_preview() {
    std::lock_guard lk(mu_);
    return !previews_.empty();
}

EffectivePreview Core::effective_preview() {
    std::lock_guard lk(mu_);
    EffectivePreview eff{};
    if (previews_.empty()) return eff;

    // Sort by (layer ascending, seq ascending) so higher layer / later call overrides lower.
    std::vector<const PreviewEntry*> ordered;
    ordered.reserve(previews_.size());
    for (const auto& p : previews_) ordered.push_back(&p);
    std::sort(ordered.begin(), ordered.end(), [](const PreviewEntry* a, const PreviewEntry* b) {
        if (a->layer != b->layer) return a->layer < b->layer;
        return a->seq < b->seq;
    });

    for (const PreviewEntry* p : ordered) {
        const KilnCharEditorPreview& d = p->data;
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_LOOK) {
            eff.flags |= KILN_CHAR_EDITOR_PREVIEW_LOOK;
            std::memcpy(eff.setup.data(), d.setup, KILN_CHAR_EDITOR_SETUP_BYTES);
        }
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_SKIN_COLOR) {
            eff.flags |= KILN_CHAR_EDITOR_PREVIEW_SKIN_COLOR;
            eff.skin_abgr = rgba_to_abgr(d.skin_rgba);
        }
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_EYEBROW_COLOR) {
            eff.flags |= KILN_CHAR_EDITOR_PREVIEW_EYEBROW_COLOR;
            eff.eyebrow_abgr = rgba_to_abgr(d.eyebrow_rgba);
        }
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_EYE_COLOR) {
            eff.flags |= KILN_CHAR_EDITOR_PREVIEW_EYE_COLOR;
            eff.eye_abgr = rgba_to_abgr(d.eye_rgba);
        }
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_HAIR_HIDE) {
            eff.flags = (eff.flags & ~KILN_CHAR_EDITOR_PREVIEW_HAIR_ITEM) | KILN_CHAR_EDITOR_PREVIEW_HAIR_HIDE;
            eff.hair_item = 0;
        } else if (d.flags & KILN_CHAR_EDITOR_PREVIEW_HAIR_ITEM) {
            eff.flags = (eff.flags & ~KILN_CHAR_EDITOR_PREVIEW_HAIR_HIDE) | KILN_CHAR_EDITOR_PREVIEW_HAIR_ITEM;
            eff.hair_item = d.hair_item;
        }
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_HAIR_COLOR_ID) {
            eff.flags |= KILN_CHAR_EDITOR_PREVIEW_HAIR_COLOR_ID;
            eff.hair_color_id = d.hair_color_id;
        }
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_BEARD_HIDE) {
            eff.flags = (eff.flags & ~KILN_CHAR_EDITOR_PREVIEW_BEARD_ITEM) | KILN_CHAR_EDITOR_PREVIEW_BEARD_HIDE;
            eff.beard_item = 0;
        } else if (d.flags & KILN_CHAR_EDITOR_PREVIEW_BEARD_ITEM) {
            eff.flags = (eff.flags & ~KILN_CHAR_EDITOR_PREVIEW_BEARD_HIDE) | KILN_CHAR_EDITOR_PREVIEW_BEARD_ITEM;
            eff.beard_item = d.beard_item;
        }
        if (d.flags & KILN_CHAR_EDITOR_PREVIEW_BEARD_COLOR_ID) {
            eff.flags |= KILN_CHAR_EDITOR_PREVIEW_BEARD_COLOR_ID;
            eff.beard_color_id = d.beard_color_id;
        }
    }
    return eff;
}

void Core::clear_editor_previews_locked(bool also_creator_visuals) {
    previews_.erase(std::remove_if(previews_.begin(), previews_.end(),
                                   [also_creator_visuals](const PreviewEntry& p) {
                                       return p.layer == KILN_CHAR_EDITOR_PREVIEW_LAYER_EDITOR ||
                                              (also_creator_visuals && p.layer == KILN_CHAR_EDITOR_PREVIEW_LAYER_VISUALS);
                                   }),
                    previews_.end());
    has_pending_draft_ = false;
    need_sync_vanilla_selections_ = false;
}

void Core::on_creator_begin(uint16_t slot, const uint8_t guid[16], const uint8_t setup[44], std::string_view name) {
    std::lock_guard lk(mu_);
    clear_editor_previews_locked(true);
    mode_ = KILN_CHAR_EDITOR_MODE_CREATOR;
    slot_ = slot;
    has_guid_ = guid && !is_zero_guid(guid);
    if (guid) std::memcpy(guid_.data(), guid, 16);
    else guid_.fill(0);
    if (setup) std::memcpy(draft_.data(), setup, KILN_CHAR_EDITOR_SETUP_BYTES);
    else draft_.fill(0);
    name_ = std::string(name.substr(0, kMaxTextLen));
    active_tab_ = 0;
    active_mod_tab_id_ = 0;
    active_mod_tab_owner_ = 0;
    barber_applied_ = false;

    KilnCharEditorEvent ev{};
    ev.size = sizeof(ev);
    ev.kind = KILN_CHAR_EDITOR_EV_OPENED;
    ev.row_id = presets_.picked(0);
    ev.mode = KILN_CHAR_EDITOR_MODE_CREATOR;
    ev.slot = slot_;
    ev.has_guid = has_guid_ ? 1u : 0u;
    std::memcpy(ev.character_guid, guid_.data(), 16);
    std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
    write_fixed_str(ev.name, sizeof(ev.name), name_, &ev.name_len);
    push_event_locked(ev);
}

void Core::on_creator_finish(uint16_t slot, const uint8_t guid[16], bool has_guid, const uint8_t setup[44], bool has_setup,
                             std::string_view name) {
    std::lock_guard lk(mu_);
    KilnCharEditorEvent ev{};
    ev.size = sizeof(ev);
    ev.kind = KILN_CHAR_EDITOR_EV_FINISHED;
    ev.mode = KILN_CHAR_EDITOR_MODE_CREATOR;
    ev.applied = 1u;
    ev.slot = (slot != 0xffffu) ? slot : slot_;
    if (has_guid && guid && !is_zero_guid(guid)) {
        ev.has_guid = 1u;
        std::memcpy(ev.character_guid, guid, 16);
    } else if (has_guid_) {
        ev.has_guid = 1u;
        std::memcpy(ev.character_guid, guid_.data(), 16);
    }
    if (has_setup && setup) std::memcpy(ev.setup, setup, KILN_CHAR_EDITOR_SETUP_BYTES);
    else std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
    const std::string_view final_name = !name.empty() ? name : std::string_view(name_);
    write_fixed_str(ev.name, sizeof(ev.name), final_name, &ev.name_len);
    push_event_locked(ev);

    clear_editor_previews_locked(true);
    mode_ = KILN_CHAR_EDITOR_MODE_NONE;
    slot_ = 0xffffu;
    has_guid_ = false;
    guid_.fill(0);
    active_tab_ = 0;
    active_mod_tab_id_ = 0;
    active_mod_tab_owner_ = 0;
}

void Core::on_creator_cancel(uint16_t slot, const uint8_t guid[16], bool has_guid) {
    std::lock_guard lk(mu_);
    if (mode_ != KILN_CHAR_EDITOR_MODE_CREATOR) return;
    if (slot != 0xffffu && slot_ != 0xffffu && slot != slot_) return;

    KilnCharEditorEvent ev{};
    ev.size = sizeof(ev);
    ev.kind = KILN_CHAR_EDITOR_EV_CANCELLED;
    ev.mode = KILN_CHAR_EDITOR_MODE_CREATOR;
    ev.applied = 0u;
    ev.slot = slot_;
    if (has_guid && guid && !is_zero_guid(guid)) {
        ev.has_guid = 1u;
        std::memcpy(ev.character_guid, guid, 16);
    } else if (has_guid_) {
        ev.has_guid = 1u;
        std::memcpy(ev.character_guid, guid_.data(), 16);
    }
    std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
    write_fixed_str(ev.name, sizeof(ev.name), name_, &ev.name_len);
    push_event_locked(ev);

    clear_editor_previews_locked(true);
    mode_ = KILN_CHAR_EDITOR_MODE_NONE;
    slot_ = 0xffffu;
    has_guid_ = false;
    guid_.fill(0);
    active_tab_ = 0;
    active_mod_tab_id_ = 0;
    active_mod_tab_owner_ = 0;
}

void Core::on_barber_page(const uint8_t draft_b[44], uint64_t ui_frame) {
    std::lock_guard lk(mu_);
    const bool opening = (mode_ != KILN_CHAR_EDITOR_MODE_BARBER);
    if (opening) {
        clear_editor_previews_locked(false);
        mode_ = KILN_CHAR_EDITOR_MODE_BARBER;
        slot_ = 0xffffu;
        has_guid_ = false;
        guid_.fill(0);
        name_.clear();
        active_tab_ = 0;
        active_mod_tab_id_ = 0;
        active_mod_tab_owner_ = 0;
        barber_applied_ = false;
    }
    if (draft_b) std::memcpy(draft_.data(), draft_b, KILN_CHAR_EDITOR_SETUP_BYTES);
    last_frame_seen_ = ui_frame;
    if (opening) push_barber_opened_locked();
}

void Core::push_barber_opened_locked() {
    const bool ours = open_.id && open_.asked;
    opener_ = ours ? open_.owner : 0;
    opener_id_ = ours ? open_.id : 0;
    KilnCharEditorEvent ev{};
    ev.size = sizeof(ev);
    ev.kind = KILN_CHAR_EDITOR_EV_OPENED;
    ev.row_id = presets_.picked(0);
    ev.mode = KILN_CHAR_EDITOR_MODE_BARBER;
    ev.owner = opener_;
    ev.tab_id = opener_id_;
    ev.slot = 0xffffu;
    std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
    push_event_locked(ev);
    if (ours) end_open_locked(KILN_CHAR_EDITOR_OPEN_SHOWN);
}

// ---- Opening the barber screen ----

KilnResult Core::request_open(KilnOwner owner, uint64_t* out_id, uint32_t session) {
    if (!owner || !out_id) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    if (open_disabled_) return KILN_ERR_UNAVAILABLE;
    if (std::find(revoked_.begin(), revoked_.end(), owner) != revoked_.end()) return KILN_ERR_REVOKED;
    // At most one old close and one request's opened/result/close can still arrive. Keep space even when a
    // whole burst of Busy results arrives between polls. Unrelated UI events in these slots are evictable.
    if (events_.size() >= kMaxEvents - 4) return KILN_ERR_BUFFER_TOO_SMALL;
    const uint64_t id = next_open_id_++;
    *out_id = id;
    if (open_.id) {  // answered like every other refusal: by its result event
        KilnCharEditorEvent ev{};
        ev.size = sizeof(ev);
        ev.kind = KILN_CHAR_EDITOR_EV_OPEN_RESULT;
        ev.owner = owner;
        ev.tab_id = id;
        ev.tab_index = KILN_CHAR_EDITOR_OPEN_BUSY;
        push_event_locked(ev);
        return KILN_OK;
    }
    open_ = {};
    open_.id = id;
    open_.owner = owner;
    open_.session = session;
    open_.started = now_();
    if (session) open_waiting_.store(true, std::memory_order_relaxed);
    else end_open_locked(KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD);
    return KILN_OK;
}

KilnResult Core::cancel_open(KilnOwner owner, uint64_t id) {
    if (!owner || !id) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(mu_);
    if (open_.id != id || open_.owner != owner || open_.asked) return KILN_ERR_NOT_FOUND;
    open_ = {};
    open_waiting_.store(false, std::memory_order_relaxed);
    return KILN_OK;
}

void Core::end_open_locked(uint32_t why) {
    if (!open_.id) return;
    KilnCharEditorEvent ev{};
    ev.size = sizeof(ev);
    ev.kind = KILN_CHAR_EDITOR_EV_OPEN_RESULT;
    ev.owner = open_.owner;
    ev.tab_id = open_.id;
    ev.tab_index = why;
    open_ = {};
    open_waiting_.store(false, std::memory_order_relaxed);
    push_event_locked(ev);
}

void Core::disable_open() {
    std::lock_guard lk(mu_);
    open_disabled_ = true;
    end_open_locked(KILN_CHAR_EDITOR_OPEN_UNAVAILABLE);
}

void Core::check_open_world(uint32_t session) {
    std::lock_guard lk(mu_);
    if (open_.id && session != open_.session) end_open_locked(KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD);
}

void Core::open_rejected(uint64_t id) {
    std::lock_guard lk(mu_);
    if (open_.id == id) end_open_locked(KILN_CHAR_EDITOR_OPEN_NOT_SEEN);
}

uint64_t Core::open_step(const OpenView& v, uint32_t session) {
    std::lock_guard lk(mu_);
    if (!open_.id) return 0;
    if (open_.session != session || (v.readable && !v.in_play)) {
        end_open_locked(KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD);
        return 0;
    }
    if (open_.asked) return 0;
    if (!v.readable) {
        open_.obstacle = KILN_CHAR_EDITOR_OPEN_UNAVAILABLE;
        return 0;
    }
    if (v.hud == 0 || v.hud == v.no_ui) {
        open_.obstacle = KILN_CHAR_EDITOR_OPEN_HUD_HIDDEN;
        return 0;
    }
    // Wait a little: the chat a command was typed in closes in a frame or two, and the last barber screen's close is seen
    // some frames late (an open before that would not be told from it).
    if (v.hud != v.in_game || mode_ != KILN_CHAR_EDITOR_MODE_NONE) {
        open_.obstacle = KILN_CHAR_EDITOR_OPEN_OTHER_SCREEN;
        return 0;
    }
    open_.asked = true;
    open_.frames = 0;
    open_.started = now_();
    open_.obstacle = KILN_CHAR_EDITOR_OPEN_NOT_SEEN;
    return open_.id;
}

void Core::keep_barber_alive(uint64_t ui_frame) {
    std::lock_guard lk(mu_);
    if (mode_ == KILN_CHAR_EDITOR_MODE_BARBER) last_frame_seen_ = ui_frame;
}

void Core::on_barber_apply(const uint8_t draft_b[44]) {
    std::lock_guard lk(mu_);
    if (mode_ != KILN_CHAR_EDITOR_MODE_BARBER) return;
    barber_applied_ = true;
    if (draft_b) std::memcpy(draft_.data(), draft_b, KILN_CHAR_EDITOR_SETUP_BYTES);
}

void Core::on_customization_page(uint32_t mode, const uint8_t draft_b[44], std::string_view name, uint32_t current_tab,
                                 uint64_t ui_frame) {
    std::lock_guard lk(mu_);
    ++frames_;
    last_frame_seen_ = ui_frame;
    if (mode == KILN_CHAR_EDITOR_MODE_CREATOR && mode_ != KILN_CHAR_EDITOR_MODE_CREATOR) {
        // Fallback open if BeginNewCharacter fired before the plugin attached
        clear_editor_previews_locked(true);
        mode_ = KILN_CHAR_EDITOR_MODE_CREATOR;
        barber_applied_ = false;
        if (draft_b) std::memcpy(draft_.data(), draft_b, KILN_CHAR_EDITOR_SETUP_BYTES);
        if (!name.empty()) name_ = std::string(name.substr(0, kMaxTextLen));
        KilnCharEditorEvent ev{};
        ev.size = sizeof(ev);
        ev.kind = KILN_CHAR_EDITOR_EV_OPENED;
        ev.row_id = presets_.picked(0);
        ev.mode = KILN_CHAR_EDITOR_MODE_CREATOR;
        ev.slot = slot_;
        ev.has_guid = has_guid_ ? 1u : 0u;
        std::memcpy(ev.character_guid, guid_.data(), 16);
        std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
        write_fixed_str(ev.name, sizeof(ev.name), name_, &ev.name_len);
        push_event_locked(ev);
    } else if (mode == KILN_CHAR_EDITOR_MODE_BARBER && mode_ != KILN_CHAR_EDITOR_MODE_BARBER) {
        clear_editor_previews_locked(false);
        mode_ = KILN_CHAR_EDITOR_MODE_BARBER;
        barber_applied_ = false;
        if (draft_b) std::memcpy(draft_.data(), draft_b, KILN_CHAR_EDITOR_SETUP_BYTES);
        push_barber_opened_locked();
    }

    if (draft_b) std::memcpy(draft_.data(), draft_b, KILN_CHAR_EDITOR_SETUP_BYTES);
    if (!name.empty()) name_ = std::string(name.substr(0, kMaxTextLen));

    KilnOwner mod_owner = 0;
    uint64_t mod_tab_id = 0;
    if (current_tab >= kVanillaTabCount) {
        const auto slots = compute_slots_locked(mode);
        for (const auto& s : slots) {
            if (s.slot_index == current_tab) {
                mod_owner = s.owner;
                mod_tab_id = s.tab_id;
                break;
            }
        }
    }
    if (current_tab != active_tab_ || mod_tab_id != active_mod_tab_id_ || mod_owner != active_mod_tab_owner_) {
        active_tab_ = current_tab;
        active_mod_tab_owner_ = mod_owner;
        active_mod_tab_id_ = mod_tab_id;
        KilnCharEditorEvent ev{};
        ev.size = sizeof(ev);
        ev.kind = KILN_CHAR_EDITOR_EV_TAB_CHANGED;
        ev.mode = mode_;
        ev.tab_index = current_tab;
        ev.owner = mod_owner;
        ev.tab_id = mod_tab_id;
        push_event_locked(ev);
    }
}

void Core::on_ui_frame_tick(uint64_t ui_frame) {
    std::lock_guard lk(mu_);
    // The first tick can be the very frame of the request or call. Allow 30 more and at least one second per wait.
    if (open_.id && ++open_.frames > KILN_CHAR_EDITOR_OPEN_FRAMES &&
        now_() - open_.started >= std::chrono::seconds(1)) end_open_locked(open_.obstacle);
    if (mode_ == KILN_CHAR_EDITOR_MODE_BARBER && ui_frame >= last_frame_seen_ + kBarberGoneFrames) {
        KilnCharEditorEvent ev{};
        ev.size = sizeof(ev);
        ev.kind = barber_applied_ ? KILN_CHAR_EDITOR_EV_FINISHED : KILN_CHAR_EDITOR_EV_CANCELLED;
        ev.mode = KILN_CHAR_EDITOR_MODE_BARBER;
        ev.applied = barber_applied_ ? 1u : 0u;
        ev.owner = opener_;
        ev.tab_id = opener_id_;
        ev.slot = 0xffffu;
        std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
        push_event_locked(ev);

        clear_editor_previews_locked(false);
        mode_ = KILN_CHAR_EDITOR_MODE_NONE;
        barber_applied_ = false;
        opener_ = 0;
        opener_id_ = 0;
        active_tab_ = 0;
        active_mod_tab_id_ = 0;
        active_mod_tab_owner_ = 0;
    } else if (mode_ == KILN_CHAR_EDITOR_MODE_CREATOR && last_frame_seen_ > 0 && ui_frame >= last_frame_seen_ + kCreatorGoneFrames) {
        // Safety fallback if creator exited without Finish/Cancel save hooks firing
        KilnCharEditorEvent ev{};
        ev.size = sizeof(ev);
        ev.kind = KILN_CHAR_EDITOR_EV_CANCELLED;
        ev.mode = KILN_CHAR_EDITOR_MODE_CREATOR;
        ev.applied = 0u;
        ev.slot = slot_;
        ev.has_guid = has_guid_ ? 1u : 0u;
        std::memcpy(ev.character_guid, guid_.data(), 16);
        std::memcpy(ev.setup, draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
        write_fixed_str(ev.name, sizeof(ev.name), name_, &ev.name_len);
        push_event_locked(ev);

        clear_editor_previews_locked(true);
        mode_ = KILN_CHAR_EDITOR_MODE_NONE;
        slot_ = 0xffffu;
        has_guid_ = false;
        guid_.fill(0);
        active_tab_ = 0;
        active_mod_tab_id_ = 0;
        active_mod_tab_owner_ = 0;
    }
}

bool Core::consume_pending_draft(uint8_t out_setup44[44]) {
    std::lock_guard lk(mu_);
    if (!has_pending_draft_) return false;
    std::memcpy(out_setup44, pending_draft_.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
    has_pending_draft_ = false;
    need_sync_vanilla_selections_ = true;
    return true;
}

bool Core::take_sync_vanilla_selections_flag() {
    std::lock_guard lk(mu_);
    const bool v = need_sync_vanilla_selections_;
    need_sync_vanilla_selections_ = false;
    return v;
}

std::vector<const TabDef*> Core::sorted_tabs_for_mode_locked(uint32_t mode) const {
    const uint32_t bit = mode == KILN_CHAR_EDITOR_MODE_CREATOR ? static_cast<uint32_t>(KILN_CHAR_EDITOR_SHOW_CREATOR)
                         : mode == KILN_CHAR_EDITOR_MODE_BARBER ? static_cast<uint32_t>(KILN_CHAR_EDITOR_SHOW_BARBER)
                                                                : 0u;
    std::vector<const TabDef*> out;
    if (!bit) return out;
    for (const auto& t : tabs_) {
        if (t.modes & bit) out.push_back(&t);
    }
    std::sort(out.begin(), out.end(), [](const TabDef* a, const TabDef* b) {
        if (a->order != b->order) return a->order < b->order;
        if (a->owner != b->owner) return a->owner < b->owner;
        return a->tab_id < b->tab_id;
    });
    return out;
}

std::vector<SlotAssignment> Core::compute_slots_locked(uint32_t mode) const {
    const auto visible = sorted_tabs_for_mode_locked(mode);
    std::vector<SlotAssignment> slots;
    if (visible.empty()) return slots;
    if (visible.size() <= kMaxDirectModTabs) {
        slots.reserve(visible.size());
        for (size_t i = 0; i < visible.size(); ++i) {
            SlotAssignment s;
            s.slot_index = kVanillaTabCount + static_cast<uint32_t>(i);
            s.icon = visible[i]->icon;
            s.camera = visible[i]->camera;
            s.owner = visible[i]->owner;
            s.tab_id = visible[i]->tab_id;
            s.icon_image_key = visible[i]->icon_image_key;
            s.title = visible[i]->title;
            slots.push_back(std::move(s));
        }
        return slots;
    }
    // > 6 mod tabs: first 5 direct in slots 10..14, slot 15 is the overflow pager holding visible[5..]
    slots.reserve(kMaxDirectModTabs);
    for (size_t i = 0; i < kMaxDirectModTabs - 1; ++i) {
        SlotAssignment s;
        s.slot_index = kVanillaTabCount + static_cast<uint32_t>(i);
        s.icon = visible[i]->icon;
        s.camera = visible[i]->camera;
        s.owner = visible[i]->owner;
        s.tab_id = visible[i]->tab_id;
        s.icon_image_key = visible[i]->icon_image_key;
        s.title = visible[i]->title;
        slots.push_back(std::move(s));
    }
    const size_t extra_idx = std::min<size_t>(overflow_selected_, visible.size() - (kMaxDirectModTabs - 1));
    const TabDef& active_extra = *visible[(kMaxDirectModTabs - 1) + extra_idx];
    SlotAssignment pager;
    pager.is_overflow_pager = true;
    pager.slot_index = kVanillaTabCount + (kMaxDirectModTabs - 1);  // 15
    pager.icon = active_extra.icon;
    pager.camera = active_extra.camera;
    pager.owner = active_extra.owner;
    pager.tab_id = active_extra.tab_id;
    pager.icon_image_key = active_extra.icon_image_key;
    pager.title = "More";
    slots.push_back(std::move(pager));
    return slots;
}

std::vector<SlotAssignment> Core::compute_slots(uint32_t mode) {
    std::lock_guard lk(mu_);
    return compute_slots_locked(mode);
}

bool Core::build_tab_bar(uint32_t mode, const TabBarEntryRaw* vanilla, size_t vanilla_count,
                         std::vector<TabBarEntryRaw>* out_entries, std::vector<std::string>* out_label_storage) {
    if (!out_entries || !out_label_storage) return false;
    const auto slots = compute_slots(mode);
    if (slots.empty()) return false;

    out_entries->clear();
    out_label_storage->clear();
    const size_t vc = std::min<size_t>(vanilla_count, kVanillaTabCount);
    out_entries->reserve(vc + slots.size());
    out_label_storage->reserve(slots.size());

    for (size_t i = 0; i < vc; ++i) out_entries->push_back(vanilla[i]);

    // Store all label strings first so pointers never invalidate on reallocation.
    for (const auto& s : slots) out_label_storage->push_back(s.title);

    for (size_t i = 0; i < slots.size(); ++i) {
        const SlotAssignment& s = slots[i];
        TabBarEntryRaw entry{};
        entry.tab_index = static_cast<uint8_t>(s.slot_index);
        // Copy vanilla UiTexture matching requested icon index (fallback to entry 0).
        if (vc > 0) {
            const TabBarEntryRaw* src = &vanilla[0];
            for (size_t j = 0; j < vc; ++j) {
                if (vanilla[j].tab_index == s.icon) {
                    src = &vanilla[j];
                    break;
                }
            }
            if (src == &vanilla[0] && s.icon < vc) src = &vanilla[s.icon];
            std::memcpy(entry.icon, src->icon, sizeof(entry.icon));
        }
        const std::string& lbl = (*out_label_storage)[i];
        entry.label.ptr = lbl.c_str();
        entry.label.len = lbl.size();
        entry.label.hash = fnv1a64(lbl);
        out_entries->push_back(entry);
    }
    return true;
}

bool Core::slot_icon_image(uint32_t mode, uint32_t tab_index, KilnOwner* out_owner, uint64_t* out_image_key) {
    if (tab_index < kVanillaTabCount) return false;
    std::lock_guard lk(mu_);
    const auto slots = compute_slots_locked(mode);
    for (const auto& s : slots) {
        if (s.slot_index == tab_index && s.icon_image_key != 0) {
            if (out_owner) *out_owner = s.owner;
            if (out_image_key) *out_image_key = s.icon_image_key;
            return true;
        }
    }
    return false;
}

uint32_t Core::slot_camera(uint32_t mode, uint32_t tab_index) {
    if (tab_index < kVanillaTabCount) return KILN_CHAR_EDITOR_CAM_DEFAULT;
    std::lock_guard lk(mu_);
    const auto slots = compute_slots_locked(mode);
    for (const auto& s : slots) {
        if (s.slot_index == tab_index) return s.camera;
    }
    return KILN_CHAR_EDITOR_CAM_DEFAULT;
}

uint64_t Core::clamp_tab_index(uint32_t mode, uint64_t current_tab) {
    if (current_tab < kVanillaTabCount) return current_tab;
    std::lock_guard lk(mu_);
    const uint64_t max_tab = kVanillaTabCount + std::min<size_t>(sorted_tabs_for_mode_locked(mode).size(), kMaxDirectModTabs);
    if (current_tab >= max_tab) return fallback_tab_index(mode);  // Name (9) in Creation, Body (0) in Barber
    return current_tab;
}

void Core::render_tab_body(const TabDef& tab, uint32_t mode, UiOps& ops, std::vector<KilnCharEditorEvent>& out_events) {
    ops.draw_text(tab.title, kColorGold, false, false);

    uint64_t widget_id = 0x4b494c4e00000000ull ^ (tab.tab_id << 16);
    for (size_t ri = 0; ri < tab.rows.size(); ++ri) {
        const RowDef& row = tab.rows[ri];
        const bool disabled = (row.flags & KILN_CHAR_EDITOR_ROW_DISABLED) != 0;
        const bool small_text = (row.flags & KILN_CHAR_EDITOR_ROW_SMALL) != 0;
        const uint32_t row_abgr = row.color_rgba ? rgba_to_abgr(row.color_rgba) : (disabled ? kColorTextMuted : kColorWhite);

        switch (row.kind) {
            case KILN_CHAR_EDITOR_ROW_LABEL: {
                if (!row.label.empty()) ops.draw_text(row.label, row_abgr, small_text, false);
                break;
            }
            case KILN_CHAR_EDITOR_ROW_SWATCHES: {
                if (!row.label.empty()) ops.draw_text(row.label, kColorWhite, true, false);
                const uint32_t cols = row.columns ? std::clamp(row.columns, 1u, 16u) : 8u;
                FrameGuard grid(ops, ops.begin_grid(cols, 6.0f, 6.0f));
                if (!grid.h) break;
                for (size_t i = 0; i < row.items.size(); ++i) {
                    const ItemDef& it = row.items[i];
                    const bool selected = static_cast<int32_t>(i) == row.selected_index;
                    FrameGuard cell(ops, ops.begin_child(++widget_id, 36.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (!cell.h) continue;
                    if (selected) ops.fill_rect(cell.h, kColorWhite, 1.0f);
                    {
                        const float inset = selected ? 3.0f : 1.0f;
                        FrameGuard inner(ops, ops.begin_child(++widget_id, 0.0f, inset, inset, inset, inset));
                        if (inner.h) {
                            ops.fill_rect(inner.h, it.color_rgba ? rgba_to_abgr(it.color_rgba) : kColorTileFallback, 1.0f);
                        }
                    }
                    if (!disabled && ops.click_test(cell.h)) {
                        KilnCharEditorEvent ev{};
                        ev.size = sizeof(ev);
                        ev.kind = KILN_CHAR_EDITOR_EV_ROW_ACTION;
                        ev.mode = mode;
                        ev.owner = tab.owner;
                        ev.tab_id = tab.tab_id;
                        ev.row_id = row.row_id;
                        ev.item_index = static_cast<int32_t>(i);
                        out_events.push_back(ev);
                    }
                }
                break;
            }
            case KILN_CHAR_EDITOR_ROW_TILES: {
                if (!row.label.empty()) ops.draw_text(row.label, kColorWhite, true, false);
                const uint32_t cols = row.columns ? std::clamp(row.columns, 1u, 10u) : 4u;
                const float tile_h = 72.0f * row.tile_aspect;
                FrameGuard grid(ops, ops.begin_grid(cols, 8.0f, 8.0f));
                if (!grid.h) break;
                for (size_t i = 0; i < row.items.size(); ++i) {
                    const ItemDef& it = row.items[i];
                    const bool selected = static_cast<int32_t>(i) == row.selected_index;
                    FrameGuard cell(ops, ops.begin_child(++widget_id, tile_h, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (!cell.h) continue;
                    ops.fill_rect(cell.h, selected ? kColorGold : kColorTileBg, 1.0f);
                    {
                        const float inset = selected ? 3.0f : 2.0f;
                        FrameGuard inner(ops, ops.begin_child(++widget_id, 0.0f, inset, inset, inset, inset));
                        if (inner.h) {
                            bool drew_img = false;
                            if (it.image_key != 0) {
                                const uint32_t ui_id = ops.resolve_image(tab.owner, it.image_key, inner.h);
                                if (ui_id != 0) drew_img = ops.draw_image(inner.h, ui_id, kColorWhite, 1.0f);
                            }
                            if (!drew_img) {
                                ops.fill_rect(inner.h, it.color_rgba ? rgba_to_abgr(it.color_rgba) : kColorTileFallback, 1.0f);
                            }
                            if (!it.label.empty()) {
                                ops.draw_text(it.label, kColorWhite, true, true);
                            }
                        }
                    }
                    if (!disabled && ops.click_test(cell.h)) {
                        KilnCharEditorEvent ev{};
                        ev.size = sizeof(ev);
                        ev.kind = KILN_CHAR_EDITOR_EV_ROW_ACTION;
                        ev.mode = mode;
                        ev.owner = tab.owner;
                        ev.tab_id = tab.tab_id;
                        ev.row_id = row.row_id;
                        ev.item_index = static_cast<int32_t>(i);
                        out_events.push_back(ev);
                    }
                }
                break;
            }
            case KILN_CHAR_EDITOR_ROW_SLIDER: {
                const std::string header = row.label.empty()
                                               ? format_slider_value(row.value, row.step)
                                               : (row.label + ": " + format_slider_value(row.value, row.step));
                ops.draw_text(header, disabled ? kColorTextMuted : kColorWhite, true, false);
                FrameGuard bar(ops, ops.begin_grid(kSliderSegments + 2u, 2.0f, 0.0f));
                if (!bar.h) break;
                const float range = row.max_value - row.min_value;
                const float frac = range > 0.0f ? std::clamp((row.value - row.min_value) / range, 0.0f, 1.0f) : 0.0f;
                const uint32_t filled = static_cast<uint32_t>(std::round(frac * static_cast<float>(kSliderSegments)));
                bool changed = false;
                float new_val = row.value;

                // Minus button
                {
                    FrameGuard minus(ops, ops.begin_child(++widget_id, 28.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (minus.h) {
                        ops.fill_rect(minus.h, disabled ? kColorButtonDisabled : kColorButtonBg, 1.0f);
                        ops.draw_text("-", disabled ? kColorTextMuted : kColorWhite, true, true);
                        if (!disabled && ops.click_test(minus.h)) {
                            new_val = step_slider(row.value, -1, row.min_value, row.max_value, row.step);
                            changed = true;
                        }
                    }
                }
                // 10 clickable track segments
                for (uint32_t s = 0; s < kSliderSegments; ++s) {
                    FrameGuard seg(ops, ops.begin_child(++widget_id, 28.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (!seg.h) continue;
                    const uint32_t fill_col = (s < filled) ? (row.color_rgba ? rgba_to_abgr(row.color_rgba) : kColorGold)
                                                           : kColorTrackEmpty;
                    ops.fill_rect(seg.h, fill_col, 1.0f);
                    if (!disabled && ops.click_test(seg.h)) {
                        const float t = static_cast<float>(s + 1u) / static_cast<float>(kSliderSegments);
                        new_val = snap_slider(row.min_value + t * range, row.min_value, row.max_value, row.step);
                        changed = true;
                    }
                }
                // Plus button
                {
                    FrameGuard plus(ops, ops.begin_child(++widget_id, 28.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (plus.h) {
                        ops.fill_rect(plus.h, disabled ? kColorButtonDisabled : kColorButtonBg, 1.0f);
                        ops.draw_text("+", disabled ? kColorTextMuted : kColorWhite, true, true);
                        if (!disabled && ops.click_test(plus.h)) {
                            new_val = step_slider(row.value, +1, row.min_value, row.max_value, row.step);
                            changed = true;
                        }
                    }
                }
                if (changed) {
                    KilnCharEditorEvent ev{};
                    ev.size = sizeof(ev);
                    ev.kind = KILN_CHAR_EDITOR_EV_ROW_ACTION;
                    ev.mode = mode;
                    ev.owner = tab.owner;
                    ev.tab_id = tab.tab_id;
                    ev.row_id = row.row_id;
                    ev.item_index = -1;
                    ev.slider_value = new_val;
                    out_events.push_back(ev);
                }
                break;
            }
            case KILN_CHAR_EDITOR_ROW_TOGGLE: {
                FrameGuard grid(ops, ops.begin_grid(2u, 8.0f, 0.0f));
                if (!grid.h) break;
                {
                    FrameGuard left(ops, ops.begin_child(++widget_id, 32.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (left.h && !row.label.empty()) ops.draw_text(row.label, disabled ? kColorTextMuted : kColorWhite, false, false);
                }
                {
                    FrameGuard right(ops, ops.begin_child(++widget_id, 32.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (right.h) {
                        const uint32_t bg = disabled ? kColorButtonDisabled : (row.checked ? kColorGold : kColorButtonBg);
                        ops.fill_rect(right.h, bg, 1.0f);
                        ops.draw_text(row.checked ? "ON" : "OFF", disabled ? kColorTextMuted : kColorWhite, true, true);
                        if (!disabled && ops.click_test(right.h)) {
                            KilnCharEditorEvent ev{};
                            ev.size = sizeof(ev);
                            ev.kind = KILN_CHAR_EDITOR_EV_ROW_ACTION;
                            ev.mode = mode;
                            ev.owner = tab.owner;
                            ev.tab_id = tab.tab_id;
                            ev.row_id = row.row_id;
                            ev.item_index = -1;
                            ev.toggle_value = row.checked ? 0u : 1u;
                            out_events.push_back(ev);
                        }
                    }
                }
                break;
            }
            case KILN_CHAR_EDITOR_ROW_BUTTON: {
                FrameGuard btn(ops, ops.begin_child(++widget_id, 34.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                if (!btn.h) break;
                const uint32_t bg = disabled ? kColorButtonDisabled : (row.color_rgba ? rgba_to_abgr(row.color_rgba) : kColorButtonBg);
                ops.fill_rect(btn.h, bg, 1.0f);
                if (!row.label.empty()) ops.draw_text(row.label, disabled ? kColorTextMuted : kColorWhite, false, true);
                if (!disabled && ops.click_test(btn.h)) {
                    KilnCharEditorEvent ev{};
                    ev.size = sizeof(ev);
                    ev.kind = KILN_CHAR_EDITOR_EV_ROW_ACTION;
                    ev.mode = mode;
                    ev.owner = tab.owner;
                    ev.tab_id = tab.tab_id;
                    ev.row_id = row.row_id;
                    ev.item_index = -1;
                    out_events.push_back(ev);
                }
                break;
            }
            default:
                break;
        }
    }
}

bool Core::render_slot(uint32_t mode, uint32_t tab_index, UiOps& ops) {
    if (tab_index < kVanillaTabCount) return false;
    const size_t rel = static_cast<size_t>(tab_index - kVanillaTabCount);
    // Copy only the tab(s) this slot draws (the widgets run unlocked): one tab for a direct slot, the extra tabs for
    // the overflow pager (it can switch tabs on this frame's click).
    std::vector<TabDef> drawn;
    bool pager = false;
    uint32_t overflow_sel = 0;
    {
        std::lock_guard lk(mu_);
        const auto visible = sorted_tabs_for_mode_locked(mode);
        if (visible.empty()) return false;
        overflow_sel = overflow_selected_;
        if (visible.size() <= kMaxDirectModTabs) {
            if (rel < visible.size()) drawn.push_back(*visible[rel]);
        } else if (rel < kMaxDirectModTabs - 1) {
            drawn.push_back(*visible[rel]);
        } else {
            pager = true;
            drawn.reserve(visible.size() - (kMaxDirectModTabs - 1));
            for (size_t i = kMaxDirectModTabs - 1; i < visible.size(); ++i) drawn.push_back(*visible[i]);
        }
    }

    std::vector<KilnCharEditorEvent> generated;
    uint32_t new_overflow_sel = overflow_sel;

    FrameGuard root(ops, ops.begin_vstack(10.0f));
    if (!root.h) return true;

    if (!pager) {
        if (drawn.empty()) return true;
        render_tab_body(drawn[0], mode, ops, generated);
    } else {
        // Slot 15 overflow pager: render tab selector pills for visible[5..] then the selected tab's body.
        const size_t extra_count = drawn.size();
        if (new_overflow_sel >= extra_count) new_overflow_sel = 0;
        {
            const uint32_t cols = static_cast<uint32_t>(std::min<size_t>(extra_count, 4u));
            FrameGuard bar(ops, ops.begin_grid(cols, 6.0f, 6.0f));
            if (bar.h) {
                for (size_t i = 0; i < extra_count; ++i) {
                    FrameGuard pill(ops, ops.begin_child(0x4b494c4effff0000ull + i, 30.0f, 0.0f, 0.0f, 0.0f, 0.0f));
                    if (!pill.h) continue;
                    ops.fill_rect(pill.h, (i == new_overflow_sel) ? kColorGold : kColorButtonBg, 1.0f);
                    ops.draw_text(drawn[i].title, kColorWhite, true, true);
                    if (ops.click_test(pill.h)) new_overflow_sel = static_cast<uint32_t>(i);
                }
            }
        }
        render_tab_body(drawn[new_overflow_sel], mode, ops, generated);
    }

    if (!generated.empty() || new_overflow_sel != overflow_sel) {
        std::lock_guard lk(mu_);
        overflow_selected_ = new_overflow_sel;
        for (const auto& ev : generated) {
            // Update local row state immediately so toggles/sliders/selections feel responsive next frame
            for (auto& t : tabs_) {
                if (t.owner != ev.owner || t.tab_id != ev.tab_id) continue;
                for (auto& r : t.rows) {
                    if (r.row_id != ev.row_id) continue;
                    if (r.kind == KILN_CHAR_EDITOR_ROW_SWATCHES || r.kind == KILN_CHAR_EDITOR_ROW_TILES) {
                        r.selected_index = ev.item_index;
                    } else if (r.kind == KILN_CHAR_EDITOR_ROW_TOGGLE) {
                        r.checked = ev.toggle_value ? 1u : 0u;
                    } else if (r.kind == KILN_CHAR_EDITOR_ROW_SLIDER) {
                        r.value = ev.slider_value;
                    }
                    break;
                }
                break;
            }
            push_event_locked(ev);
        }
    }
    return true;
}

bool Core::compose_preview_before(const uint8_t* setup_in, uint8_t setup_out[44], bool* preset_changed, uint32_t* out_preset_id,
                                  bool* out_hair_override, uint32_t* out_hair_item, bool* out_hair_hide, bool* out_beard_override,
                                  uint32_t* out_beard_item, bool* out_beard_hide) {
    if (preset_changed) *preset_changed = false;
    if (out_preset_id) *out_preset_id = 0;
    if (out_hair_override) *out_hair_override = false;
    if (out_hair_item) *out_hair_item = 0;
    if (out_hair_hide) *out_hair_hide = false;
    if (out_beard_override) *out_beard_override = false;
    if (out_beard_item) *out_beard_item = 0;
    if (out_beard_hide) *out_beard_hide = false;

    const EffectivePreview eff = effective_preview();
    if (eff.flags == 0 || !setup_in || !setup_out) return false;

    std::memcpy(setup_out, setup_in, KILN_CHAR_EDITOR_SETUP_BYTES);
    bool modified = false;
    const uint32_t orig_preset = read_u32_le(setup_in + kSetupPresetOff);

    if (eff.flags & KILN_CHAR_EDITOR_PREVIEW_LOOK) {
        std::memcpy(setup_out, eff.setup.data(), KILN_CHAR_EDITOR_SETUP_BYTES);
        const uint32_t new_preset = read_u32_le(setup_out + kSetupPresetOff);
        if (new_preset != 0 && new_preset != orig_preset) {
            if (preset_changed) *preset_changed = true;
            if (out_preset_id) *out_preset_id = new_preset;
        }
        modified = true;
    }
    if (eff.flags & KILN_CHAR_EDITOR_PREVIEW_HAIR_HIDE) {
        write_u32_le(setup_out + kSetupHairOff, 0u);
        if (out_hair_override) *out_hair_override = true;
        if (out_hair_hide) *out_hair_hide = true;
        modified = true;
    } else if (eff.flags & KILN_CHAR_EDITOR_PREVIEW_HAIR_ITEM) {
        write_u32_le(setup_out + kSetupHairOff, eff.hair_item);
        if (out_hair_override) *out_hair_override = true;
        if (out_hair_item) *out_hair_item = eff.hair_item;
        modified = true;
    }
    if (eff.flags & KILN_CHAR_EDITOR_PREVIEW_HAIR_COLOR_ID) {
        write_u32_le(setup_out + kSetupHairColorOff, eff.hair_color_id);
        modified = true;
    }
    if (eff.flags & KILN_CHAR_EDITOR_PREVIEW_BEARD_HIDE) {
        write_u32_le(setup_out + kSetupBeardOff, 0u);
        if (out_beard_override) *out_beard_override = true;
        if (out_beard_hide) *out_beard_hide = true;
        modified = true;
    } else if (eff.flags & KILN_CHAR_EDITOR_PREVIEW_BEARD_ITEM) {
        write_u32_le(setup_out + kSetupBeardOff, eff.beard_item);
        if (out_beard_override) *out_beard_override = true;
        if (out_beard_item) *out_beard_item = eff.beard_item;
        modified = true;
    }
    if (eff.flags & KILN_CHAR_EDITOR_PREVIEW_BEARD_COLOR_ID) {
        write_u32_le(setup_out + kSetupBeardColorOff, eff.beard_color_id);
        modified = true;
    }
    return modified;
}

void Core::apply_preview_after(uint8_t* records_base, const PreviewRecordLayout& layout) {
    if (!records_base) return;
    const EffectivePreview eff = effective_preview();
    const bool has_skin = (eff.flags & KILN_CHAR_EDITOR_PREVIEW_SKIN_COLOR) != 0;
    const bool has_eyebrow = (eff.flags & KILN_CHAR_EDITOR_PREVIEW_EYEBROW_COLOR) != 0;
    const bool has_eye = (eff.flags & KILN_CHAR_EDITOR_PREVIEW_EYE_COLOR) != 0;
    if (!has_skin && !has_eyebrow && !has_eye) return;

    const uint32_t last = std::min(layout.body_last, layout.slot_count > 0 ? layout.slot_count - 1 : 0u);
    for (uint32_t i = 0; i <= last; ++i) {
        uint8_t* rec = records_base + static_cast<size_t>(i) * layout.stride;
        uint8_t* cursor = rec + layout.base;
        const uint8_t* guid = cursor + layout.guid_disp;
        if (is_zero_guid(guid)) continue;
        if (has_skin) write_u32_le(cursor + layout.color0_disp, eff.skin_abgr);
        if (has_eyebrow) write_u32_le(cursor + layout.color1_disp, eff.eyebrow_abgr);
        if (has_eye) write_u32_le(cursor, eff.eye_abgr);
        cursor[layout.flag_disp] = 1u;
    }
}

uint32_t Core::resolve_preview_gradient_color(uint8_t slot, uint8_t hair_slot, uint8_t beard_slot) {
    const EffectivePreview eff = effective_preview();
    if (slot == hair_slot && (eff.flags & KILN_CHAR_EDITOR_PREVIEW_HAIR_COLOR_ID)) return eff.hair_color_id;
    if (slot == beard_slot && (eff.flags & KILN_CHAR_EDITOR_PREVIEW_BEARD_COLOR_ID)) return eff.beard_color_id;
    return 0u;
}

}  // namespace kiln::chareditor
