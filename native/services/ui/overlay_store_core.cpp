// SPDX-License-Identifier: MIT
// The whole-character overlay's images, table pages and bindless slots (overlay_store_core.h).
#include "overlay_store_core.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <new>

#define XXH_INLINE_ALL
#include "../../third_party/xxhash/xxhash.h"
#undef XXH_INLINE_ALL

namespace kui::ovstore {
namespace {
constexpr size_t kMaxPng = 64u << 20;      // as Ui.LoadImage (Class 3 OOM guard)
constexpr uint32_t kTestedMaxSide = 4096;  // tested side; larger images warn once up to kMaxSide
constexpr uint32_t kMaxSide = 16384;       // the most many graphics cards make (and the PNG reader, for a square one)
constexpr uint32_t kLinearSteps = 4096;

struct Srgb {
    std::array<float, 256> linear{};
    std::array<uint8_t, kLinearSteps + 1> encoded{};
    Srgb() {
        for (uint32_t i = 0; i < 256; ++i) {
            const float c = float(i) / 255.0f;
            linear[i] = c <= 0.04045f ? c / 12.92f : std::pow((c + 0.055f) / 1.055f, 2.4f);
        }
        for (uint32_t i = 0; i <= kLinearSteps; ++i) {
            const float l = float(i) / kLinearSteps;
            const float c = l <= 0.0031308f ? l * 12.92f : 1.055f * std::pow(l, 1.0f / 2.4f) - 0.055f;
            encoded[i] = uint8_t(std::lround(std::clamp(c, 0.0f, 1.0f) * 255.0f));
        }
    }
    uint8_t encode(float l) const { return encoded[uint32_t(std::clamp(l, 0.0f, 1.0f) * kLinearSteps + 0.5f)]; }
};
const Srgb& srgb() {
    static const Srgb s;
    return s;
}

// The rows of one level into the upload's mapping. A pitch of 0 (the game's answer with more than one level) means tight.
bool copy_rows(const Mapped& to, size_t at, const void* rows_from, uint32_t row, uint32_t rows) {
    const auto* from = static_cast<const uint8_t*>(rows_from);
    const uint64_t pitch = to.pitch ? to.pitch : row;
    if (pitch < row || at + pitch * (rows - 1) + row > to.bytes) return false;
    for (uint32_t y = 0; y < rows; ++y) std::memcpy(to.data + at + pitch * y, from + size_t{row} * y, row);
    return true;
}
}  // namespace

float Layer::strength(uint64_t now_ms) const {
    if (!fading(now_ms)) return to;
    if (now_ms <= start_ms) return from;
    return from + (to - from) * float(now_ms - start_ms) / float(fade_ms);
}

size_t Mips::offset(uint32_t level) const {
    size_t at = 0;
    for (uint32_t i = 0; i < level && i < levels; ++i) at += size_t{std::max(1u, w >> i)} * std::max(1u, h >> i) * 4;
    return at;
}

Mips build_mips(const uint8_t* rgba, uint32_t w, uint32_t h) {
    Mips m{w, h, 1, {}};
    for (uint32_t side = std::max(w, h); side > 1; side >>= 1) ++m.levels;
    m.bytes.resize(m.offset(m.levels));
    std::memcpy(m.bytes.data(), rgba, size_t{w} * h * 4);
    const Srgb& s = srgb();
    for (uint32_t level = 1; level < m.levels; ++level) {
        const uint32_t sw = std::max(1u, w >> (level - 1)), sh = std::max(1u, h >> (level - 1));
        const uint32_t dw = std::max(1u, w >> level), dh = std::max(1u, h >> level);
        const uint8_t* src = m.bytes.data() + m.offset(level - 1);
        uint8_t* dst = m.bytes.data() + m.offset(level);
        for (uint32_t y = 0; y < dh; ++y) {
            for (uint32_t x = 0; x < dw; ++x, dst += 4) {
                float alpha = 0, weighted[3] = {}, plain[3] = {};
                for (uint32_t k = 0; k < 4; ++k) {
                    const uint32_t sx = std::min(2 * x + (k & 1), sw - 1), sy = std::min(2 * y + (k >> 1), sh - 1);
                    const uint8_t* p = src + (size_t{sy} * sw + sx) * 4;
                    const float a = p[3] / 255.0f;
                    alpha += a;
                    for (int c = 0; c < 3; ++c) {
                        weighted[c] += s.linear[p[c]] * a;
                        plain[c] += s.linear[p[c]];
                    }
                }
                // colour by coverage: a transparent texel's colour must not darken its neighbours in a smaller level
                for (int c = 0; c < 3; ++c) dst[c] = s.encode(alpha > 0 ? weighted[c] / alpha : plain[c] / 4);
                dst[3] = uint8_t(std::lround(alpha / 4 * 255.0f));
            }
        }
    }
    return m;
}

void Core::set_available(bool on, const char* why) {
    std::lock_guard lk(mu_);
    avail_ = on && !off_;
    std::snprintf(why_, sizeof why_, "%s", off_ ? why_ : why ? why : "");
}

bool Core::available() const {
    std::lock_guard lk(mu_);
    return avail_;
}

void Core::say(int level, bool* once, const char* text) {
    if (*once) return;
    *once = true;
    e_.log(level, text);
}

void Core::fault_locked(const char* what) {
    if (off_) return;
    off_ = true;
    avail_ = false;
    fault_new_ = true;
    std::snprintf(why_, sizeof why_, "%s faulted: the overlay is off for this session", what);
}

bool Core::take_fault(char (&why)[160]) {
    std::lock_guard lk(mu_);
    if (!fault_new_) return false;
    fault_new_ = false;
    std::snprintf(why, sizeof why, "%s", why_);
    return true;
}

void Core::update_busy() {
    bool busy = !characters_.empty() || !releases_.empty() || !waiting_slots_.empty() ||
                textures_.size() > (white_ ? 1u : 0u);
    for (const Page& p : pages_) busy |= p.pending >= 0 || p.written < p.changed;
    busy_.store(busy && !off_, std::memory_order_release);
}

uint64_t Core::texture_locked(const Hash& hash, const void* png, size_t size, Mips&& mips) {
    if (const auto it = by_hash_.find(hash); it != by_hash_.end()) return it->second;
    const uint64_t id = ++next_id_;
    Texture& t = textures_[id];
    t.hash = hash;
    const auto* bytes = static_cast<const uint8_t*>(png);
    t.png.assign(bytes, bytes + size);
    t.mips = std::move(mips);
    by_hash_[hash] = id;
    return id;
}

void Core::white_locked() {
    if (white_) return;
    const uint8_t texel[4] = {255, 255, 255, 255};
    white_ = texture_locked(Hash{~0ull, ~0ull}, "", 0, build_mips(texel, 1, 1));
    textures_[white_].refs = 1;  // never released
}

KilnResult Core::image_create(KilnOwner owner, const void* png, size_t size, uint64_t* out) {
    if (!out || !png || size < 8 || size > kMaxPng) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    const XXH128_hash_t h = XXH3_128bits(png, size);
    const Hash hash{h.low64, h.high64};
    std::unique_lock lk(mu_);
    if (!avail_) return KILN_ERR_UNAVAILABLE;
    Mips mips;
    uint32_t decoded_w = 0, decoded_h = 0;
    if (!by_hash_.count(hash)) {
        lk.unlock();
        std::vector<uint8_t> rgba;
        uint32_t w = 0, height = 0;
        try {  // a small file can ask for a gigabyte
            if (!e_.decode(png, size, &rgba, &w, &height) || !w || !height || w > kMaxSide || height > kMaxSide ||
                rgba.size() < size_t{w} * height * 4)
                return KILN_ERR_INVALID_ARGUMENT;
            mips = build_mips(rgba.data(), w, height);
        } catch (const std::bad_alloc&) {
            return KILN_ERR_INTERNAL;
        }
        decoded_w = w;
        decoded_h = height;
        lk.lock();
        if (!avail_) return KILN_ERR_UNAVAILABLE;
    } else {
        const Texture& existing = textures_.at(by_hash_.at(hash));
        decoded_w = existing.mips.w;
        decoded_h = existing.mips.h;
    }
    bool warn_oversized = false;
    if ((decoded_w > kTestedMaxSide || decoded_h > kTestedMaxSide) && oversized_warned_.insert(owner).second) {
        warn_oversized = true;
    }
    const uint64_t id = texture_locked(hash, png, size, std::move(mips));
    Texture& t = textures_[id];
    ++t.refs;
    t.dead_since = t.unused_at = 0;
    *out = ++next_id_;
    handles_[*out] = {owner, id};
    for (Page& p : pages_) touch_locked(p);
    update_busy();
    lk.unlock();
    if (warn_oversized) {
        char msg[256];
        std::snprintf(msg, sizeof msg,
                      "ui: character overlay image %ux%u exceeds the tested %u px side (uses more VRAM and exceeds Vulkan's guaranteed 4096 px baseline); loading as asked",
                      decoded_w, decoded_h, kTestedMaxSide);
        e_.log(KILN_LOG_WARN, msg);
    }
    return KILN_OK;
}

void Core::unref_locked(uint64_t texture) {
    const auto it = textures_.find(texture);
    if (it == textures_.end() || --it->second.refs) return;
    Texture& t = it->second;
    if (t.st == St::queued || t.st == St::failed) {  // no image yet: nothing can read it
        by_hash_.erase(t.hash);
        textures_.erase(it);
        return;
    }
    t.dead_since = ++epoch_;
    t.unused_at = 0;
}

KilnResult Core::image_destroy(KilnOwner owner, uint64_t image) {
    std::lock_guard lk(mu_);
    const auto it = handles_.find(image);
    if (it == handles_.end() || it->second.owner != owner) return KILN_ERR_NOT_FOUND;
    const uint64_t texture = it->second.texture;
    handles_.erase(it);
    unref_locked(texture);
    for (Page& p : pages_) touch_locked(p);
    update_busy();
    return KILN_OK;
}

bool Core::owns(KilnOwner owner, uint64_t image) const {
    std::lock_guard lk(mu_);
    const auto it = handles_.find(image);
    return it != handles_.end() && it->second.owner == owner;
}

void Core::owner_retired(KilnOwner owner) {
    std::lock_guard lk(mu_);
    oversized_warned_.erase(owner);
    bool any = false;
    for (auto it = handles_.begin(); it != handles_.end();) {
        if (it->second.owner != owner) {
            ++it;
            continue;
        }
        const uint64_t texture = it->second.texture;
        it = handles_.erase(it);
        unref_locked(texture);
        any = true;
    }
    if (any)
        for (Page& p : pages_) touch_locked(p);
    update_busy();
}

void Core::release_rows_locked(Character& c, uint64_t next) {
    if (c.rows.empty()) return;
    Page& p = pages_[c.page];
    for (uint32_t row : c.rows) p.free.push_back({row, next + kRowMargin});
    c.rows.clear();
    touch_locked(p);
}

bool Core::take_rows_locked(Page& p, size_t count, uint64_t completed, std::vector<uint32_t>* rows) {
    size_t ready = 0;
    for (const FreeRow& f : p.free) ready += f.after <= completed;
    if (ready < count) return false;
    for (auto it = p.free.begin(); count; ) {
        if (it->after <= completed) {
            rows->push_back(it->row);
            it = p.free.erase(it);
            --count;
        } else {
            ++it;
        }
    }
    return true;
}

void Core::set(uint64_t key, std::vector<Layer> layers) {
    std::lock_guard lk(mu_);
    uint64_t next = 0, completed = 0;
    if (!e_.clock(&next, &completed)) next = completed = 0;
    if (layers.empty() || !avail_) {
        if (const auto it = characters_.find(key); it != characters_.end()) {
            release_rows_locked(it->second, next);
            characters_.erase(it);
            update_busy();
        }
        return;
    }
    white_locked();
    // every layer is drawn; past one page's 256 rows (2,560 layers on one character) the rest wait
    const size_t need = std::min<size_t>(kRows, (layers.size() + kLayersPerRow - 1) / kLayersPerRow);
    Character& c = characters_[key];
    if (c.rows.size() > need) {
        Page& p = pages_[c.page];
        for (size_t k = need; k < c.rows.size(); ++k) p.free.push_back({c.rows[k], next + kRowMargin});
        c.rows.resize(need);
    } else if (c.rows.size() < need &&
               (c.rows.empty() || !take_rows_locked(pages_[c.page], need - c.rows.size(), completed, &c.rows))) {
        release_rows_locked(c, next);
        uint32_t page = 0;
        while (page < pages_.size() && !take_rows_locked(pages_[page], need, completed, &c.rows)) ++page;
        if (page == pages_.size()) {
            pages_.emplace_back();
            for (uint32_t row = 0; row < kRows; ++row) pages_.back().free.push_back({row, 0});
            take_rows_locked(pages_.back(), need, completed, &c.rows);
        }
        c.page = page;
        c.changed = epoch_ + 1;  // the content that first holds its rows
    }
    c.layers = std::move(layers);
    touch_locked(pages_[c.page]);
    update_busy();
}

bool Core::ref(uint64_t key, uint32_t* slot, uint32_t* row) const {
    std::lock_guard lk(mu_);
    if (off_) return false;
    const auto it = characters_.find(key);
    if (it == characters_.end() || it->second.rows.empty()) return false;
    const Page& p = pages_[it->second.page];
    if (!p.has_slot || p.bound < 0 || p.ring[p.bound].epoch < it->second.changed) return false;
    *slot = p.slot;
    *row = it->second.rows[0];
    return true;
}

void Core::compose_locked(uint32_t page, uint64_t now_ms, std::vector<float>* out, bool* fading) const {
    out->assign(kTableFloats, 0.0f);
    *fading = false;
    auto texel = [&](uint32_t x, uint32_t row) { return out->data() + (size_t{row} * kRowTexels + x) * 4; };
    struct Drawn {
        const Layer* layer;
        uint32_t slot;
        float strength;
    };
    std::vector<Drawn> drawn;
    for (const auto& [key, c] : characters_) {
        if (c.page != page || c.rows.empty()) continue;
        drawn.clear();
        for (const Layer& l : c.layers) {
            uint64_t texture = white_;
            if (l.image) {
                const auto h = handles_.find(l.image);
                if (h == handles_.end()) continue;
                texture = h->second.texture;
            }
            const auto t = textures_.find(texture);
            if (t == textures_.end() || t->second.st != St::ready) continue;
            *fading |= l.fading(now_ms);
            const float strength = l.strength(now_ms);
            if (strength <= 0 || drawn.size() >= c.rows.size() * kLayersPerRow) continue;
            drawn.push_back({&l, t->second.slot, strength});
        }
        for (size_t r = 0; r < c.rows.size(); ++r) {
            float* head = texel(0, c.rows[r]);
            head[0] = r ? 0.0f : float(drawn.size());
            head[1] = float(c.rows[r + 1 < c.rows.size() ? r + 1 : r]);
        }
        for (size_t i = 0; i < drawn.size(); ++i) {
            const Layer& l = *drawn[i].layer;
            float* t = texel(1 + uint32_t(i % kLayersPerRow) * 3, c.rows[i / kLayersPerRow]);
            const float values[12] = {float(drawn[i].slot), drawn[i].strength, l.tile > 0 ? 1.0f / l.tile : 1.0f, l.softness,
                                      l.rgb[0], l.rgb[1], l.rgb[2], l.opacity,
                                      l.cover, l.roughness, l.spread && l.image ? 1.0f : 0.0f, 0.0f};
            std::memcpy(t, values, sizeof values);
        }
    }
}

void Core::forget_renderer_locked() {
    releases_.clear();
    free_slots_.clear();
    waiting_slots_.clear();
    slots_ = 0;
    full_ = false;
    full_until_ = no_image_until_ = 0;
    for (auto it = textures_.begin(); it != textures_.end();) {
        Texture& t = it->second;
        if (!t.refs) {
            by_hash_.erase(t.hash);
            it = textures_.erase(it);
            continue;
        }
        if (t.st != St::failed) t.st = St::queued;
        t.ref = {};
        t.has_slot = false;
        t.dead_since = t.unused_at = 0;
        ++it;
    }
    for (Page& p : pages_) {
        for (TableImage& image : p.ring) image = {};
        p.bound = p.pending = -1;
        p.has_slot = false;
        p.written = 0;
        touch_locked(p);
    }
}

void Core::pump(const Frame& f) {
    if (!busy()) return;
    if (!f.owner) {  // no renderer now: ui_frame must not bind through the last one's device
        std::lock_guard lk(mu_);
        frame_.device = 0;
        return;
    }
    struct TextureJob {
        uint64_t id = 0;
        Mips mips;
        std::vector<uint8_t> png;  // when the mips have to be made again
        ImageRef ref;
        uint32_t dropped = 0;
        bool allocated = false, copied = false, undecodable = false;
    };
    struct TableJob {
        uint32_t page = 0;
        int image = 0;
        ImageRef ref;
        bool made = false, copied = false, fading = false;
        uint64_t epoch = 0;
        std::vector<float> texels;
    };
    std::vector<Release> releases;
    std::vector<TextureJob> textures;
    std::vector<TableJob> tables;
    uint64_t next = 0, completed = 0;
    {
        std::lock_guard lk(mu_);
        if (off_) return;
        if (frame_.owner && frame_.owner != f.owner) forget_renderer_locked();
        frame_ = f;
        if (!e_.clock(&next, &completed)) return;
        for (auto it = releases_.begin(); it != releases_.end();) {
            if (completed >= it->after) {
                releases.push_back(*it);
                it = releases_.erase(it);
            } else {
                ++it;
            }
        }
        const bool may_make = next >= no_image_until_;
        if (may_make) {
            for (auto& [id, t] : textures_) {
                if (t.st != St::queued) continue;
                TextureJob j;
                j.id = id;
                if (t.mips.bytes.empty()) {
                    if (id == white_) {
                        const uint8_t texel[4] = {255, 255, 255, 255};
                        j.mips = build_mips(texel, 1, 1);
                    } else {
                        j.png = t.png;
                    }
                } else {
                    j.mips = std::move(t.mips);
                    t.mips = {};
                }
                textures.push_back(std::move(j));
            }
        }
        for (uint32_t i = 0; i < pages_.size(); ++i) {
            Page& p = pages_[i];
            if (p.pending >= 0) continue;
            const bool changed = p.written < p.changed;
            if (!changed && !(p.fading && f.now_ms - p.written_ms >= kFadeStepMs)) continue;
            int image = -1;
            for (int k = 0; k < int(kRing); ++k)
                if (k != p.bound && completed >= p.ring[k].last_use && (may_make || p.ring[k].made)) {
                    image = k;
                    break;
                }
            if (image < 0) continue;
            TableJob j;
            j.page = i;
            j.image = image;
            j.ref = p.ring[image].ref;
            j.made = p.ring[image].made;
            j.epoch = epoch_;
            compose_locked(i, f.now_ms, &j.texels, &j.fading);
            tables.push_back(std::move(j));
        }
    }

    const char* fault = nullptr;
    bool no_image = false, too_large = false, no_memory = false;
    for (Release& r : releases)
        if (!fault && r.owner == f.owner && e_.release(r.owner, &r.ref) == Call::faulted) fault = "releasing an image";
    for (TextureJob& j : textures) {
        if (fault) break;
        if (!j.png.empty()) {
            std::vector<uint8_t> rgba;
            uint32_t w = 0, h = 0;
            try {
                j.undecodable = !e_.decode(j.png.data(), j.png.size(), &rgba, &w, &h) || !w || !h || rgba.size() < size_t{w} * h * 4;
                if (!j.undecodable) j.mips = build_mips(rgba.data(), w, h);
            } catch (const std::bad_alloc&) {  // never into the game's render thread
                j.undecodable = no_memory = true;
            }
            if (j.undecodable) continue;
        }
        // one upload takes the whole chain: the largest levels go when it is over half the game's upload heap
        const Mips& m = j.mips;
        while (f.heap_limit && j.dropped + 1 < m.levels && m.bytes.size() - m.offset(j.dropped) > f.heap_limit / 2)
            ++j.dropped;
        too_large |= j.dropped != 0;
        const uint32_t w = std::max(1u, m.w >> j.dropped), h = std::max(1u, m.h >> j.dropped), levels = m.levels - j.dropped;
        const Call made = e_.allocate(f.owner, w, h, levels, kFormatSrgb, &j.ref);
        if (made == Call::faulted) fault = "making an image";
        if (made != Call::ok) {
            no_image = true;
            continue;
        }
        j.allocated = true;
        Mapped to;
        if (e_.upload(f.owner, j.ref, &to) == Call::faulted) {
            fault = "uploading an image";
            break;
        }
        j.copied = to.data != nullptr;
        size_t at = 0;
        for (uint32_t k = j.dropped; j.copied && k < m.levels; ++k) {
            const uint32_t lw = std::max(1u, m.w >> k), lh = std::max(1u, m.h >> k);
            // one level may have a pitch of its own; more are tight, one after another
            Mapped level = to;
            if (levels > 1) level.pitch = 0;
            j.copied = copy_rows(level, at, m.bytes.data() + m.offset(k), lw * 4, lh);
            at += size_t{lw} * lh * 4;
        }
    }
    for (TableJob& j : tables) {
        if (fault) break;
        if (!j.made) {
            const Call made = e_.allocate(f.owner, kRowTexels, kRows, 1, kFormatTable, &j.ref);
            if (made == Call::faulted) fault = "making a table image";
            if (made != Call::ok) {
                no_image = true;
                continue;
            }
            j.made = true;
        }
        Mapped to;
        if (e_.upload(f.owner, j.ref, &to) == Call::faulted) {
            fault = "uploading a table image";
            break;
        }
        j.copied = to.data && copy_rows(to, 0, j.texels.data(), kRowTexels * 16, kRows);
    }

    std::lock_guard lk(mu_);
    if (fault) fault_locked(fault);
    if (off_ || frame_.owner != f.owner) {
        update_busy();
        return;
    }
    if (no_image) {
        no_image_until_ = next + kRetryFrames;
        say(KILN_LOG_WARN, &no_image_said_, "ui: the game made no image for an overlay; trying again later");
    }
    if (too_large)
        say(KILN_LOG_WARN, &too_large_said_, "ui: an overlay image is too large for the game's upload heap; drawn smaller");
    if (no_memory)
        say(KILN_LOG_WARN, &no_memory_said_, "ui: there is not enough memory to unpack an overlay image; it is not drawn");
    bool copied = false, no_room = false;
    for (TextureJob& j : textures) {
        const auto it = textures_.find(j.id);
        if (it == textures_.end() || it->second.st != St::queued) {  // gone while it was uploading
            if (j.allocated) releases_.push_back({j.ref, f.owner, next + kUiLead});
            continue;
        }
        Texture& t = it->second;
        if (j.undecodable) {
            t.st = St::failed;
        } else if (j.copied) {
            t.ref = j.ref;
            t.st = St::uploaded;
            t.uploaded_at = next;
            copied = true;
        } else {
            // no image, or no room in the upload heap (the game queued the copy anyway): a new image next time
            if (j.allocated) {
                releases_.push_back({j.ref, f.owner, next + kUiLead});
                no_room = true;
            }
            t.mips = std::move(j.mips);
        }
    }
    // By frame, not by image: many at once may need several frames, and that is no heap that stays full.
    if (copied)
        copies_failed_ = 0;
    else if (no_room && ++copies_failed_ >= kCopyTries) {  // no new image every frame
        copies_failed_ = 0;
        no_image_until_ = next + kRetryFrames;
        say(KILN_LOG_WARN, &no_copy_said_, "ui: the game's upload heap has no room for an overlay image; trying again later");
    }
    for (TableJob& j : tables) {
        Page& p = pages_[j.page];
        TableImage& image = p.ring[j.image];
        image.ref = j.ref;
        image.made = j.made;
        if (!j.copied) continue;
        image.epoch = j.epoch;
        image.uploaded_at = next;
        p.pending = j.image;
        p.written = j.epoch;
        p.written_ms = f.now_ms;
        p.fading = j.fading;
    }
    update_busy();
}

bool Core::take_slot_locked(uint32_t* slot) {
    uint64_t next = 0, completed = 0;
    if (!e_.clock(&next, &completed)) return false;
    if (free_slots_.empty()) {
        if (next < full_until_) return false;
        uint32_t base = 0, got = 0;
        if (e_.range(frame_.device, kRangeSlots, &base, &got) == Call::faulted) {
            fault_locked("asking for bindless slots");
            return false;
        }
        if (!got) {
            full_ = true;
            full_until_ = next + kRetryFrames;
            say(KILN_LOG_WARN, &full_said_, "ui: the game's bindless table is full; new overlay images aren't drawn");
            return false;
        }
        full_ = false;
        for (uint32_t k = got; k; --k) free_slots_.push_back(base + k - 1);  // lowest first
        slots_ += got;
    }
    *slot = free_slots_.back();
    free_slots_.pop_back();
    return true;
}

void Core::ui_frame() {
    if (!busy()) return;
    std::lock_guard lk(mu_);
    if (off_ || !frame_.owner || !frame_.device) return;
    uint64_t next = 0, completed = 0;
    if (!e_.clock(&next, &completed)) return;
    auto bind = [&](uint32_t slot, const ImageRef& ref) {
        if (e_.bind(frame_.owner, slot, ref) != Call::faulted) return true;
        fault_locked("binding an image");
        return false;
    };
    // images whose copy has run get a slot
    bool arrived = false;
    for (auto it = textures_.begin(); it != textures_.end() && !off_;) {
        Texture& t = it->second;
        if (t.st == St::uploaded && !t.refs && completed >= t.uploaded_at) {  // destroyed before it was ever bound
            releases_.push_back({t.ref, frame_.owner, next});
            by_hash_.erase(t.hash);
            it = textures_.erase(it);
            continue;
        }
        if (t.st == St::uploaded && completed >= t.uploaded_at) {
            if (!t.has_slot && !take_slot_locked(&t.slot)) break;
            t.has_slot = true;
            if (!bind(t.slot, t.ref)) break;
            t.st = St::ready;
            arrived = true;
        }
        ++it;
    }
    if (arrived)
        for (Page& p : pages_) touch_locked(p);
    // table images whose copy has run take their page's slot over
    for (Page& p : pages_) {
        if (off_ || p.pending < 0 || completed < p.ring[p.pending].uploaded_at) continue;
        if (!p.has_slot && !take_slot_locked(&p.slot)) continue;
        p.has_slot = true;
        if (!bind(p.slot, p.ring[p.pending].ref)) break;
        if (p.bound >= 0) p.ring[p.bound].last_use = next + kUiLead;
        p.bound = p.pending;
        p.pending = -1;
    }
    // destroyed images: once no table in flight names one, its slot shows white and the image goes
    const auto white = textures_.find(white_);
    for (auto it = textures_.begin(); it != textures_.end() && !off_;) {
        Texture& t = it->second;
        if (t.refs || t.st != St::ready) {
            ++it;
            continue;
        }
        if (!t.unused_at) {
            bool named = false;
            for (const Page& p : pages_) {
                named |= p.bound >= 0 && p.ring[p.bound].epoch < t.dead_since;
                named |= p.pending >= 0 && p.ring[p.pending].epoch < t.dead_since;
            }
            if (!named) t.unused_at = next + kUiLead;
        } else if (completed >= t.unused_at && white != textures_.end() && white->second.st == St::ready) {
            if (!bind(t.slot, white->second.ref)) break;
            releases_.push_back({t.ref, frame_.owner, next + kUiLead});
            waiting_slots_.push_back({t.slot, next + kUiLead});
            by_hash_.erase(t.hash);
            it = textures_.erase(it);
            continue;
        }
        ++it;
    }
    for (auto it = waiting_slots_.begin(); it != waiting_slots_.end();) {
        if (completed >= it->after) {
            free_slots_.push_back(it->slot);
            it = waiting_slots_.erase(it);
        } else {
            ++it;
        }
    }
    update_busy();
}

Status Core::status() const {
    std::lock_guard lk(mu_);
    Status s;
    s.available = avail_;
    s.images = uint32_t(textures_.size() - (white_ ? 1 : 0));
    s.characters = uint32_t(characters_.size());
    s.pages = uint32_t(pages_.size());
    s.slots = slots_;
    s.table_full = full_;
    std::snprintf(s.why, sizeof s.why, "%s", why_);
    return s;
}

}  // namespace kui::ovstore
