// SPDX-License-Identifier: MIT
// kiln.ui.theme: the game's own UI art and sound events by the field names of its UI configuration. One worker reads the
// game's keen::FbUiBundle once (kiln.assets resource_read; the field offsets from the game's reflection, kiln.types, the
// way style.cpp reads the menu's colours), then for each path asked for: an art field's texture reference (`.image`, a
// keen::UiImageReference: the texture resource's GUID) and nine-slice border (`.border`, keen::UiBorder), whose pixels
// kiln.assets decodes (texture_rgba, the path the game's item icons take) into a kiln.ui image (image_load_rgba); a
// sound field's container GUID (keen::SoundContainerReference) for kiln.audio. Nothing of the game's is kept on disk or
// shipped; a field this build lacks is MISSING and the UI draws its flat fallback.
//
// The cache refuses no path. Paths: the kMaxPaths asked most recently are remembered; past them a new path makes Kiln
// forget the settled one asked longest ago, which is looked up again when asked (its picture stays, so it answers the same
// handle). Pictures (one per texture, variant and border, shared by the fields that name it) are kiln.ui reloadable images
// (image_registry.h): a picture whose handle an answer handed out keeps that handle for the session (KilnUiArt.image:
// "Kiln owns it for the session"); one no caller was handed can make room for a new one after a short wait at capacity;
// an unclaimed upload that got no descriptor set (never drawable) is freed and tried again. The share counts resident
// pictures (with a texture): at it, the picture drawn or asked about longest ago, if idle for a while, is parked (its
// texture goes, its handle, size, border and opaque bounds stay). A parked picture drawn (a held copy) or looked up again
// draws nothing for a moment while this worker decodes it again and refills the same handle (same size and pixels); a
// lookup answers LOADING meanwhile. Other images and retiring textures can fill the overlay before we reach our share.
// A missing field stays MISSING and a texture kiln.assets can never decode stays FAILED. Temporary failures (no room in
// the share or the overlay, a texture not readable yet, out of memory, no descriptor set) are FAILED for now and read
// again when asked after a wait that doubles. Images are freed only outside g_mu (style.cpp's
// image_free takes kiln.ui's image lock), and only ones no answer gave as READY; kiln.ui's calls (load, state, park,
// refill, peek, free) are never made under g_mu, and its wake comes outside its own lock.
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <compare>
#include <condition_variable>
#include <cstdio>
#include <cstring>
#include <deque>
#include <list>
#include <map>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

#include "game_art.h"
#include "image_budget.h"
#include "image_registry.h"
#include "look_palette.h"
#include "services/kiln_assets.h"
#include "services/kiln_types.h"
#include "theme.h"
#include "ui.h"

namespace kui {
namespace {

constexpr uint32_t kQuickTries = 4;    // four bundle probes 5 s apart (as style.cpp), then back off on demand
constexpr uint32_t kMaxSide = 2048;    // the chrome is at most 1024 a side; a bigger texture is decoded at a smaller mip
constexpr uint32_t kMaxTextureSide = 4096;  // texture_rgba and image_load_rgba (a mip may be twice the requested side)
// Paths remembered (Kiln's ~130, the pad glyphs and what mods ask for by art_path): past it a new path makes Kiln forget
// the settled path asked longest ago (logged once). A bound on memory, never a refusal.
constexpr size_t kMaxPaths = 4096;
// Resident pictures (with a texture) at once: the theme's share of the overlay's 960 images (shared with item icons and
// mods' images; Kiln's own art and pad glyphs take ~120). At it an idle picture is parked; with every resident picture in
// use, a new one is FAILED for now (logged once). Parked pictures keep only their records: no count limits them.
constexpr size_t kMaxImages = 384;
// A temporary failure is read again when asked kAgainMs after it, the wait doubling with each failure in a row up to
// kAgainMaxMs
constexpr uint64_t kAgainMs = 5000;
constexpr uint64_t kAgainMaxMs = 5 * 60 * 1000;
constexpr uint32_t kMaxLogged = 8;     // per-field log lines (missing, failed) before they stop
// A sound's entry is '~' + its path: never a valid art path, so a mod's art_path of a sound field cannot take its place
constexpr char kSoundMark = '~';

enum Kind : uint8_t { kArt, kSound };

// What a path answers
struct Answer {
    uint32_t state = KILN_UI_ART_LOADING;  // KILN_UI_ART_*
    KilnHandle image = 0;
    uint32_t w = 0, h = 0;
    float border[4] = {0, 0, 0, 0};
    uint8_t guid[16] = {};
};

// Paths in an order: g_entries' keys (an unordered_map's nodes never move)
using Order = std::list<const std::string*>;

struct Entry {
    Answer a;
    uint64_t again_at = 0;    // a temporary FAILED: asked at or after this, it is read again (0: none)
    KilnHandle retiring = 0;  // idle picture already displaced for this request, still charged until destruction
    Kind kind = kArt;
    uint8_t fails = 0;      // temporary failures in a row (the wait doubles)
    bool queued = false;    // in g_queue (being read: never forgotten), else settled in g_lru
    Order::iterator at;     // its place there
};

// Paths looked up without making a string (a widget asks every frame)
struct PathHash {
    using is_transparent = void;
    size_t operator()(std::string_view s) const { return std::hash<std::string_view>{}(s); }
};
std::mutex g_mu;
std::unordered_map<std::string, Entry, PathHash, std::equal_to<>> g_entries;
Order g_queue;                  // to read, oldest first (under g_mu)
Order g_lru;                    // settled, asked longest ago first: the first forgotten (under g_mu)
bool g_worker = false;          // a worker runs (under g_mu)
std::condition_variable g_idle; // orderly service exit only
std::atomic<bool> g_exiting{false};
bool g_stopped = false;         // overlay off or UI owner retired for the session (under g_mu)
int g_data = 0;                 // 0 not asked or delayed, 1 reading, 2 read, 3 permanently unavailable (under g_mu)
uint32_t g_tries = 0;
uint64_t g_retry_at = 0;
const char* g_note = "";        // literals only, including on allocation failure
std::atomic<uint32_t> g_logged_missing{0}, g_logged_failed{0};
bool g_paths_full_said = false, g_images_full_said = false, g_reload_full_said = false;  // under g_mu
uint64_t g_budget_again_at = 0;  // the overlay refused an image: no new picture is decoded before this (under g_mu)
// Pictures by texture, variant and nine-slice border: fields that share a picture (the pad families' d-pad and sticks)
// load it once; fields that share one with different borders (menu.tabHighlight, testParameters.testNineSliceTexture) get
// one image per border, so an image has exactly one border (nine_slice's default, art_border)
// Borders have already passed sane_border, so comparison is exact and signed zero compares equal.
// Forming the key on a poll also works without formatting or allocating a string.
struct TextureKey {
    std::array<uint8_t, 16> guid;
    art::Variant variant;
    std::array<float, 4> border;
    auto operator<=>(const TextureKey&) const = default;
};
TextureKey key_of(const Answer& a, art::Variant variant) {
    TextureKey key;
    std::memcpy(key.guid.data(), a.guid, sizeof a.guid);
    key.variant = variant;
    std::memcpy(key.border.data(), a.border, sizeof a.border);
    return key;
}
struct Picture {
    TextureKey key;
    uint32_t w = 0, h = 0;
    uint32_t level = 0;              // the min_side it was decoded at: a reload decodes the same pixels
    uint64_t claim_until = 0;        // give the first upload a chance before displacing it
    std::optional<uint64_t> failed_at;  // upload failed, waiting for worker cleanup
    size_t slot = kMaxImages;        // index in the resident share, or outside it when parked
    bool parked() const { return slot == kMaxImages; }
    bool given = false;              // an answer handed its handle out as READY: kept for the session
    bool want = false;               // drawn or asked about while parked: in g_reload
    uint8_t reload_fails = 0;        // reloads that failed in a row (the wait doubles)
    uint64_t reload_again_at = 0;    // no reload before this
    KilnHandle retiring = 0;         // as for a new path: do not displace a second picture while waiting
};
std::map<TextureKey, KilnHandle> g_by_texture;             // texture key -> image (under g_mu)
std::unordered_map<KilnHandle, Picture> g_pictures;        // image -> picture (under g_mu)
// Track the handles charged to the share. Admission under g_mu must not scan
// the session's parked records while a frame waits to look up or wake a picture.
std::array<KilnHandle, kMaxImages> g_slots{};
size_t g_resident = 0;
std::deque<KilnHandle> g_reload; // parked pictures wanted again, oldest first; each at most once (Picture::want)
bool g_reload_turn = false;      // the worker alternates reloads and new paths when both wait
bool g_failed_uploads = false;   // only the worker frees images, before taking more work
KilnHandle g_retry_free = 0;     // a free threw: still counts against the share until the worker retries it

// the worker's copy of the bundle and its reflection (worker only once read)
std::vector<uint8_t> g_bundle;
const KilnTypesApi* g_tp = nullptr;
const KilnType* g_type = nullptr;

// The core copies log messages into its queue. A second allocation failure while reporting the first
// must not escape the detached worker or cause it to fail the next request.
template <typename... Args>
void art_log(int level, const char* fmt, Args... args) noexcept {
    try {
        logf(level, fmt, args...);
    } catch (...) {
    }
}

void start_worker_locked();
bool release_image(KilnHandle image);
void art_wake(KilnHandle image) noexcept;

bool drawing() { return !g_exiting && overlay_draws() && !owner_gone(g_owner); }

void worker_idle_locked() {
    g_worker = false;
    g_idle.notify_all();
}

// Only the worker may remove the front request or release images. A caller observing cancellation
// marks unpublished images for that worker, even if there are no more queued paths to wake it.
bool active_locked() {
    if (!g_stopped) {
        if (drawing()) return true;
        g_stopped = true;
        const uint64_t now = now_ms();
        for (auto& [image, pic] : g_pictures) {
            pic.want = false;  // no reload after this
            if (pic.given) continue;
            pic.failed_at = now;
            g_failed_uploads = true;
        }
        g_reload.clear();
    }
    start_worker_locked();
    return false;
}

const KilnAssetsApi* assets() {
    return g_api ? static_cast<const KilnAssetsApi*>(g_api->service(KilnStr{KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1}, 1)) : nullptr;
}
const KilnTypesApi* types() {
    const auto* tp = g_api ? static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, 1)) : nullptr;
    if (!tp || tp->header.size < offsetof(KilnTypesApi, type_field) + sizeof(void*) || !tp->type_by_name || !tp->type_info || !tp->type_field)
        return nullptr;
    return tp;
}

// The wait before a temporary failure is read again: kAgainMs, doubling with each failure in a row.
uint64_t again_wait(uint32_t fails) {
    const uint32_t n = fails ? std::min<uint32_t>(fails - 1, 16) : 0;
    return std::min<uint64_t>(kAgainMaxMs, kAgainMs << n);
}

// Keep the queue for a late bundle, even after the initial probes. No timer or sleeping worker:
// the first poll past the deadline starts one shared read. Only malformed or unsupported data is final.
void delay_bundle_locked(const char* why) {
    g_data = 0;
    g_note = why;
    g_retry_at = now_ms() + again_wait(g_tries < kQuickTries ? 1 : g_tries - kQuickTries + 2);
    worker_idle_locked();
    if (g_tries == kQuickTries)
        art_log(KILN_LOG_WARN, "ui: the game's UI configuration is still unavailable (%s), retrying on later requests", why);
}

bool bundle_delayed_locked() { return g_data == 0 && g_tries >= kQuickTries; }

// A temporary FAILED answer (keeps what the field told: its border and texture)
void fail_for_now(Entry& en, uint64_t now) {
    en.retiring = 0;
    en.a.state = KILN_UI_ART_FAILED;
    en.a.image = 0;
    en.a.w = en.a.h = 0;
    en.fails = static_cast<uint8_t>(std::min<uint32_t>(en.fails + 1u, 255u));
    en.again_at = now + again_wait(en.fails);
}

// Every path still to read is settled MISSING (the configuration is not available): under g_mu.
void give_up_locked() {
    for (const std::string* k : g_queue) {
        Entry& en = g_entries.find(*k)->second;
        if (en.a.state == KILN_UI_ART_LOADING) en.a.state = KILN_UI_ART_MISSING;
        en.queued = false;
    }
    g_lru.splice(g_lru.end(), g_queue);
}

// The single worker takes a slot only after picture_room has made room. Keep
// the occupied prefix dense when giving a slot back. Neither operation allocates.
void take_slot_locked(KilnHandle image, Picture& p) {
    p.slot = g_resident;
    g_slots[g_resident++] = image;
}

void leave_slot_locked(Picture& p) {
    if (p.parked()) return;
    --g_resident;
    if (p.slot != g_resident) {
        g_slots[p.slot] = g_slots[g_resident];
        g_pictures.at(g_slots[p.slot]).slot = p.slot;
    }
    p.slot = kMaxImages;
}

// A picture leaves the cache under g_mu. The worker frees its image after unlocking. Back off displaced
// paths too, or two widgets can continuously replace each other's pending upload before either can draw.
void drop_picture_locked(KilnHandle image) {
    const auto pic = g_pictures.find(image);
    if (pic == g_pictures.end()) return;
    const uint64_t failed = pic->second.failed_at.value_or(now_ms());
    leave_slot_locked(pic->second);
    g_by_texture.erase(pic->second.key);
    g_pictures.erase(pic);
    for (auto& [path, en] : g_entries)
        if (!en.queued && en.a.image == image) fail_for_now(en, failed);
}

// Give new uploads one retry interval to be claimed. Otherwise two requests between frames can lose
// the last slot to deferred destruction on every retry. Monotonic handles put older registrations first.
// Only resident ones: dropping a parked picture frees no room.
KilnHandle oldest_unused_locked() {
    const uint64_t now = now_ms();
    KilnHandle oldest = 0;
    for (size_t i = 0; i < g_resident; ++i) {
        const KilnHandle h = g_slots[i];
        const Picture& p = g_pictures.at(h);
        if (!p.given && !p.want && now >= p.claim_until && (!oldest || h < oldest)) oldest = h;
    }
    return oldest;
}

// The share is full and no unclaimed picture can go: kiln.ui parks the picture of ours drawn or asked about longest
// ago, if it was idle long enough (image_registry.h). Worker only, outside g_mu. Zero: every resident picture is in use.
KilnHandle park_one() {
    const KilnHandle parked = image_park_idle(g_owner);
    if (!parked) return 0;
    std::lock_guard lk(g_mu);
    const auto it = g_pictures.find(parked);
    if (it == g_pictures.end() || it->second.parked()) return 0;
    leave_slot_locked(it->second);
    it->second.reload_fails = 0;
    return parked;
}

// A parked image gives up its art share immediately, but its descriptor can still
// be in flight. Wait on demand, without retaining decoded pixels or taking another
// victim. Any free slot will do, and a cancelled retirement is no longer a wait.
bool waiting_for_slot(KilnHandle retiring) {
    return retiring && !image_room() && image_peek(retiring).residency == imgreg::Residency::parking;
}

// Worker only. Check both the art share and the shared overlay. A refill during
// retirement already owns a slot. Probe before decoding to avoid work under sustained
// overcommit. Only after validation may we actually displace an image. Recheck then
// because a previously idle picture may have been drawn or claimed during the read.
// A null output means probe only. Otherwise return the displaced picture if its
// slot is still occupied, so consecutive displacements don't back off as errors.
bool picture_room(KilnHandle* retiring, bool owns_slot = false) {
    const bool overlay_full = !owns_slot && !image_room();
    KilnHandle drop = 0;
    {
        std::lock_guard lk(g_mu);
        if (!active_locked() || now_ms() < g_budget_again_at) return false;
        if (g_resident < kMaxImages && !overlay_full) return true;
        if (g_failed_uploads) return false;
        drop = oldest_unused_locked();
        if (retiring && drop) drop_picture_locked(drop);
    }
    if (!retiring) return drop || image_has_idle(g_owner);
    // Unclaimed preloads can be freed outright. If the descriptor still
    // counts, let this path retry after its usual claim interval. Do not
    // turn an expected release into a load failure for the whole overlay.
    if (drop) return release_image(drop) && (owns_slot || image_room());
    const KilnHandle parked = park_one();
    if (!parked) return false;
    if (owns_slot || image_room()) return true;
    *retiring = parked;
    return false;
}

// Already loaded by an alias. Share the registration, including while the upload is pending.
enum class Reuse { absent, retiring, loaded };
Reuse reuse_locked(Answer& e, const TextureKey& key) {
    const auto it = g_by_texture.find(key);
    if (it == g_by_texture.end()) return Reuse::absent;
    const Picture& p = g_pictures.at(it->second);
    if (p.failed_at) return Reuse::retiring;
    e.image = it->second;
    e.w = p.w;
    e.h = p.h;
    e.state = KILN_UI_ART_READY;
    return Reuse::loaded;
}

// image_free queues the image for the render thread and can run out of memory. Keep its slot until the
// registry accepts the release. Only one worker calls this, and it retries that slot before loading another.
bool release_image(KilnHandle image) {
    try {
        image_free(image);
        return true;
    } catch (...) {
        std::lock_guard lk(g_mu);
        g_retry_free = image;
        g_retry_at = now_ms() + kAgainMs;
        return false;
    }
}

// Reads the bundle: 2 read, 0 not listed yet (ask again), 3 not available; `why` when not read.
int read_bundle(const char*& why) {
    // A provider call may outlast the exit wait. Stop between calls, before
    // borrowing more game data or allocating the payload for a completed probe.
    if (!drawing()) return 0;
    const auto* tp = types();
    if (!tp) return why = "kiln.types unavailable", 3;
    if (!drawing()) return 0;
    const auto* a = assets();
    if (!a || a->header.size < offsetof(KilnAssetsApi, resource_list) + sizeof(void*) || !a->resource_list || !a->resource_read)
        return why = "kiln.assets unavailable", 3;
    static const char kBundle[] = "keen::FbUiBundle";
    if (!drawing()) return 0;
    const KilnType* bundle = tp->type_by_name(KilnStr{kBundle, sizeof(kBundle) - 1});
    if (!bundle) return why = "the game's reflection has no keen::FbUiBundle", 3;
    KilnTypeInfo bi{};
    bi.size = sizeof bi;
    if (!drawing()) return 0;
    if (tp->type_info(bundle, &bi) != KILN_OK) return why = "keen::FbUiBundle unreadable", 3;
    constexpr size_t kMaxBundleBytes = 16u << 20;
    KilnAssetKey keys[4]{};
    size_t n = 0;
    const uint32_t hash = bi.hash ? bi.hash : look::fnv1a(kBundle);
    if (!drawing()) return 0;
    auto listed = a->resource_list(hash, keys, std::size(keys), &n);
    // resource_list includes keys added by mods, after the game's own. A short
    // buffer returns the required count, without writing even the first key.
    if (listed == KILN_ERR_BUFFER_TOO_SMALL && n > std::size(keys) && n <= kMaxBundleBytes / sizeof(KilnAssetKey)) {
        if (!drawing()) return 0;
        std::vector<KilnAssetKey> all(n);
        if (!drawing()) return 0;
        listed = a->resource_list(hash, all.data(), all.size(), &n);
        if (listed == KILN_OK && n) keys[0] = all.front();
    }
    if (listed != KILN_OK || !n) return why = "no keen::FbUiBundle resource yet", 0;
    size_t len = 0;
    if (!drawing()) return 0;
    const auto probe = a->resource_read(&keys[0], nullptr, 0, &len);
    if (probe == KILN_ERR_NOT_FOUND || probe == KILN_ERR_INTERNAL) return why = "keen::FbUiBundle not readable yet", 0;
    if ((probe != KILN_ERR_BUFFER_TOO_SMALL && probe != KILN_OK) || !len || len < bi.type_size || len > kMaxBundleBytes)
        return why = "keen::FbUiBundle unreadable", 3;
    if (!drawing()) return 0;
    std::vector<uint8_t> res(len);
    if (!drawing()) return 0;
    const auto read = a->resource_read(&keys[0], res.data(), res.size(), &len);
    if (!drawing()) return 0;
    if (read == KILN_ERR_NOT_FOUND || read == KILN_ERR_INTERNAL || read == KILN_ERR_BUFFER_TOO_SMALL)
        return why = "keen::FbUiBundle not readable yet", 0;
    if (read != KILN_OK || !len || len < bi.type_size || len > res.size()) return why = "keen::FbUiBundle unreadable", 3;
    res.resize(len);
    g_bundle.swap(res);
    g_tp = tp;
    g_type = bundle;
    return 2;
}

// The offset of a dotted field path below the bundle and the size of the field's type, from the game's reflection (own
// fields, then base classes at offset 0, as style.cpp's field_offset walks). Worker only.
bool field_ref(const std::string& path, uint64_t* at_out, uint32_t* size_out) {
    uint64_t at = 0;
    const KilnType* t = g_type;
    size_t from = 0;
    for (;;) {
        const size_t dot = path.find('.', from);
        const std::string_view name(path.data() + from, (dot == std::string::npos ? path.size() : dot) - from);
        const KilnType* next = nullptr;
        bool found = false;
        int bases = 0;
        for (const KilnType* cur = t; cur && !found && bases < 16; ++bases) {
            if (g_exiting) return false;
            KilnTypeInfo info{};
            info.size = sizeof info;
            if (g_tp->type_info(cur, &info) != KILN_OK) return false;
            for (uint32_t i = 0; i < info.field_count && i < 4096; ++i) {
                if (g_exiting) return false;
                KilnTypeField f{};
                if (g_tp->type_field(cur, i, &f) != KILN_OK || !f.name.ptr || f.name.len != name.size()) continue;
                if (g_exiting) return false;  // the name is borrowed from the provider
                if (std::memcmp(f.name.ptr, name.data(), name.size()) == 0) {
                    at += f.offset;
                    next = f.type;
                    found = true;
                    break;
                }
            }
            cur = found ? nullptr : (info.kind == KILN_TYPE_STRUCT ? info.inner : nullptr);  // a base class sits at offset 0
        }
        if (!found || !next) return false;
        t = next;
        if (dot == std::string::npos) break;
        from = dot + 1;
    }
    KilnTypeInfo leaf{};
    leaf.size = sizeof leaf;
    if (g_exiting) return false;
    if (g_tp->type_info(t, &leaf) != KILN_OK) return false;
    *at_out = at;
    *size_out = leaf.type_size;
    return true;
}

// A field's bytes, only when the reflection gives it exactly `bytes` (a texture or sound reference 16, a border's side 4):
// a field whose type changed in a game update is missing, not read as something else.
bool field(const std::string& path, size_t bytes, void* out) {
    uint64_t at = 0;
    uint32_t size = 0;
    if (!field_ref(path, &at, &size) || size != bytes || at > g_bundle.size() || bytes > g_bundle.size() - at) return false;
    std::memcpy(out, g_bundle.data() + at, bytes);
    return true;
}

// A path's answer from the configuration; `again`: a temporary failure (read again later).
struct Resolved {
    Answer a;
    bool again = false;
    KilnHandle retiring = 0;
};

// Whether a texture_rgba failure may pass (asked again later): NOT_FOUND also answers before the game has opened its
// content index; an unsupported texture (INVALID_ARGUMENT) and resources off on this build (UNAVAILABLE) stay.
bool passes(KilnResult r) { return r != KILN_ERR_INVALID_ARGUMENT && r != KILN_ERR_UNAVAILABLE; }

// Resolves one path (worker, outside the lock). For art: the texture's pixels into a kiln.ui image.
Resolved resolve(const std::string& asked, Kind kind) {
    Resolved r;
    Answer& e = r.a;
    if (kind == kSound) {  // '~' + the field's path
        const std::string path = asked.size() > 1 && asked[0] == kSoundMark ? asked.substr(1) : asked;
        e.state = field(path, 16, e.guid) && !art::empty_guid(e.guid) ? KILN_UI_ART_READY : KILN_UI_ART_MISSING;
        return r;
    }
    std::string_view field_part;
    const art::Variant variant = art::variant_of(asked, &field_part);
    const std::string path(field_part);
    if (!field(path + ".image", 16, e.guid) || art::empty_guid(e.guid)) {
        e.state = KILN_UI_ART_MISSING;
        return r;
    }
    float b[4] = {0, 0, 0, 0};
    if (field(path + ".border.left", 4, &b[0]) && field(path + ".border.top", 4, &b[1]) && field(path + ".border.right", 4, &b[2]) &&
        field(path + ".border.bottom", 4, &b[3]) && art::sane_border(b))
        std::memcpy(e.border, b, sizeof b);
    if (!drawing()) return r;
    const auto* a = assets();
    if (!a || a->header.size < offsetof(KilnAssetsApi, texture_rgba) + sizeof(void*) || !a->texture_rgba) {
        e.state = KILN_UI_ART_FAILED;
        return r;
    }
    const TextureKey texture_key = key_of(e, variant);
    auto for_now = [&r]() -> Resolved& {
        r.a.state = KILN_UI_ART_FAILED;
        r.again = true;
        return r;
    };
    {
        std::lock_guard lk(g_mu);
        const auto existing = reuse_locked(e, texture_key);
        if (existing == Reuse::loaded) return r;
        if (existing == Reuse::retiring) return for_now();
    }
    if (!picture_room(nullptr)) {
        std::lock_guard lk(g_mu);
        if (!g_images_full_said) {
            g_images_full_said = true;
            art_log(KILN_LOG_WARN, "ui: no room for another UI picture (%zu resident). %s will be retried when asked later",
                    g_resident, path.c_str());
        }
        return for_now();
    }
    KilnAssetKey key{};
    std::memcpy(key.guid, e.guid, 16);
    key.type = KILN_ASSET_TYPE_UI_TEXTURE;
    uint32_t w = 0, h = 0;
    if (!drawing()) return for_now();
    const KilnResult probe = a->texture_rgba(&key, 0, nullptr, 0, &w, &h);
    if (!drawing()) return for_now();
    if ((probe != KILN_OK && probe != KILN_ERR_BUFFER_TOO_SMALL) || !w || !h || w > kMaxTextureSide || h > kMaxTextureSide) {
        const bool again = probe != KILN_OK && probe != KILN_ERR_BUFFER_TOO_SMALL && passes(probe);
        const uint32_t n = g_logged_failed.fetch_add(1);
        if (n < kMaxLogged)
            art_log(KILN_LOG_WARN, "ui: the game's UI art %s (%s) could not be read (%d)%s%s", path.c_str(), art::guid_text(e.guid).c_str(),
                    static_cast<int>(probe), again ? "; tried again when asked later" : "",
                    n + 1 == kMaxLogged ? "; later ones are not logged (kiln.ui.theme status counts them)" : "");
        if (again) return for_now();
        e.state = KILN_UI_ART_FAILED;
        return r;
    }
    uint32_t min_side = 0;
    if (w > kMaxSide || h > kMaxSide) {  // a smaller level of a big texture
        min_side = kMaxSide;
        const KilnResult level = a->texture_rgba(&key, min_side, nullptr, 0, &w, &h);
        if (!drawing()) return for_now();
        if (level != KILN_ERR_BUFFER_TOO_SMALL || !w || !h || w > kMaxTextureSide || h > kMaxTextureSide) {
            if (level != KILN_OK && level != KILN_ERR_BUFFER_TOO_SMALL && passes(level)) return for_now();
            e.state = KILN_UI_ART_FAILED;
            return r;
        }
    }
    std::vector<uint8_t> rgba(static_cast<size_t>(w) * h * 4);  // out of memory: work() makes it FAILED for now
    if (!drawing()) return for_now();
    const KilnResult read = a->texture_rgba(&key, min_side, rgba.data(), rgba.size(), &w, &h);
    if (read != KILN_OK) {
        if (passes(read)) return for_now();
        e.state = KILN_UI_ART_FAILED;
        return r;
    }
    if (!w || !h || w > kMaxTextureSide || h > kMaxTextureSide || static_cast<size_t>(w) * h > rgba.size() / 4) {
        e.state = KILN_UI_ART_FAILED;
        return r;
    }
    if (!drawing()) return for_now();
    art::apply_variant(variant, rgba.data(), static_cast<size_t>(w) * h);
    if (!picture_room(&r.retiring)) return for_now();
    if (!drawing()) return for_now();
    const KilnHandle image = image_load_rgba_reloadable(g_owner, rgba.data(), w, h, &art_wake);
    if (!image) {  // A retiring texture still counts until the renderer releases it. Never take a second victim.
        {
            std::lock_guard lk(g_mu);
            g_budget_again_at = now_ms() + kAgainMs;
        }
        if (g_logged_failed.fetch_add(1) < kMaxLogged)
            art_log(KILN_LOG_WARN, "ui: the game's UI art %s was not taken as an overlay image (the image budget): tried again when "
                                   "asked later", path.c_str());
        return for_now();
    }
    try {
        std::unique_lock lk(g_mu);
        if (!active_locked()) {
            lk.unlock();
            release_image(image);
            return for_now();
        }
        Picture p;
        p.key = texture_key;
        p.w = w, p.h = h;
        p.level = min_side;
        p.claim_until = now_ms() + kAgainMs;
        const auto pic = g_pictures.emplace(image, std::move(p)).first;
        try {
            g_by_texture[texture_key] = image;
        } catch (...) {
            g_pictures.erase(image);
            throw;
        }
        take_slot_locked(image, pic->second);
    } catch (...) {  // out of memory keeping it: nobody was handed it
        release_image(image);
        throw;
    }
    e.image = image;
    e.w = w;
    e.h = h;
    e.state = KILN_UI_ART_READY;
    return r;
}

// A parked picture's reload failed for now: tried again when it is next wanted after a wait that doubles. Under g_mu.
void reload_later_locked(Picture& p, uint64_t now) {
    p.retiring = 0;
    p.want = false;
    p.reload_fails = static_cast<uint8_t>(std::min<uint32_t>(p.reload_fails + 1u, 255u));
    p.reload_again_at = now + again_wait(p.reload_fails);
}

// Decodes a parked picture again and refills its own handle (worker, outside g_mu; never throws: a failure is a retry
// later). The same texture, level and variant give the same pixels; kiln.ui refuses any other size or pixels, so the
// handle can never show another picture.
void reload_body(KilnHandle image) {
    TextureKey key{};
    KilnHandle retiring = 0;
    uint32_t level = 0, pw = 0, ph = 0;
    {
        std::lock_guard lk(g_mu);
        const auto it = g_pictures.find(image);
        if (it == g_pictures.end() || !it->second.want) return;
        if (!active_locked()) return;  // stopped: its want was cleared
        key = it->second.key;
        retiring = it->second.retiring;
        level = it->second.level;
        pw = it->second.w, ph = it->second.h;
    }
    auto settle = [image](auto&& f) {
        std::lock_guard lk(g_mu);
        const auto it = g_pictures.find(image);
        if (it != g_pictures.end()) f(it->second);
    };
    const imgreg::Peek peek = image_peek(image);
    if (peek.residency == imgreg::Residency::unknown) return settle([](Picture& p) { p.want = false; });
    if (peek.residency == imgreg::Residency::resident) {
        if (peek.state != img::kFailed) return settle([](Picture& p) { p.want = false; });  // drawable, or uploading
        // its upload got no descriptor set: its texture goes back, and it is reloaded once the wait has passed
        const bool parked = image_park_failed(image);
        return settle([parked](Picture& p) {
            if (parked) leave_slot_locked(p);
            reload_later_locked(p, now_ms());
        });
    }
    {
        if (!drawing()) return settle([](Picture& p) { p.want = false; });
        if (waiting_for_slot(retiring)) return settle([](Picture& p) { p.want = false; });
        const auto* a = assets();
        bool again = false;
        {
            std::lock_guard lk(g_mu);
            again = now_ms() < g_budget_again_at;  // the overlay refused an image a moment ago
        }
        if (again || !a || a->header.size < offsetof(KilnAssetsApi, texture_rgba) + sizeof(void*) || !a->texture_rgba)
            return settle([](Picture& p) { reload_later_locked(p, now_ms()); });
        const bool owns_slot = peek.residency == imgreg::Residency::parking;
        if (!picture_room(nullptr, owns_slot)) {
            std::lock_guard lk(g_mu);
            if (!g_reload_full_said) {
                g_reload_full_said = true;
                art_log(KILN_LOG_WARN, "ui: no room to reload a UI picture (%zu resident), retrying on later draws", g_resident);
            }
            const auto it = g_pictures.find(image);
            if (it != g_pictures.end()) reload_later_locked(it->second, now_ms());
            return;
        }
        KilnAssetKey k{};
        std::memcpy(k.guid, key.guid.data(), 16);
        k.type = KILN_ASSET_TYPE_UI_TEXTURE;
        uint32_t w = pw, h = ph;
        std::vector<uint8_t> rgba(static_cast<size_t>(pw) * ph * 4);
        if (!drawing()) return settle([](Picture& p) { p.want = false; });
        const KilnResult read = a->texture_rgba(&k, level, rgba.data(), rgba.size(), &w, &h);
        if (!drawing()) return settle([](Picture& p) { p.want = false; });
        if (read != KILN_OK || w != pw || h != ph) {
            // Even an incompatible override can go away. Never replace a published
            // picture, but allow a later request to recover its original pixels.
            if ((read == KILN_OK || read == KILN_ERR_BUFFER_TOO_SMALL || !passes(read)) && g_logged_failed.fetch_add(1) < kMaxLogged)
                art_log(KILN_LOG_WARN, "ui: the game's UI art %s cannot be read the same again (%d, %ux%u): its handle draws nothing",
                        art::guid_text(key.guid.data()).c_str(), static_cast<int>(read), w, h);
            return settle([](Picture& p) { reload_later_locked(p, now_ms()); });
        }
        art::apply_variant(key.variant, rgba.data(), static_cast<size_t>(w) * h);
        if (!drawing()) return settle([](Picture& p) { p.want = false; });
        // A resource override can change the pixels without changing the GUID or dimensions.
        // Validate before taking a victim. The registry checks again at admission.
        const bool same = imgreg::digest(rgba.data(), rgba.size()) == peek.digest;
        retiring = 0;
        if (same && !picture_room(&retiring, owns_slot)) return settle([retiring](Picture& p) {
            p.retiring = retiring;
            if (retiring) p.want = false;  // the registry already spaces wakes by kWakeGapMs
            else reload_later_locked(p, now_ms());
        });
        if (!drawing()) return settle([](Picture& p) { p.want = false; });
        const imgreg::Refill done = same ? image_refill_rgba(image, rgba.data(), w, h) : imgreg::Refill::mismatch;
        std::lock_guard lk(g_mu);
        const auto it = g_pictures.find(image);
        if (it == g_pictures.end()) return;
        Picture& p = it->second;
        switch (done) {
            case imgreg::Refill::ok:
                if (p.parked()) take_slot_locked(image, p);
                p.retiring = 0;
                p.reload_again_at = 0;
                p.want = false;
                break;
            case imgreg::Refill::room:  // the overlay's images are full: none decoded for a while
                g_budget_again_at = now_ms() + kAgainMs;
                reload_later_locked(p, now_ms());
                break;
            case imgreg::Refill::mismatch:
            case imgreg::Refill::unsupported:
                reload_later_locked(p, now_ms());
                if (g_logged_failed.fetch_add(1) < kMaxLogged)
                    art_log(KILN_LOG_WARN, "ui: the game's UI art %s decoded differently than before: its handle draws nothing",
                            art::guid_text(key.guid.data()).c_str());
                break;
            case imgreg::Refill::unknown:
                p.want = false;
                break;
        }
    }
}
void reload_picture(KilnHandle image) noexcept {
    try {
        reload_body(image);
    } catch (...) {  // out of memory decoding: tried again when next wanted, after the wait
        try {
            std::lock_guard lk(g_mu);
            const auto it = g_pictures.find(image);
            if (it != g_pictures.end()) reload_later_locked(it->second, now_ms());
        } catch (...) {
        }
    }
}

// kiln.ui's wake (image_registry.h): a parked picture (or one whose upload failed) was drawn or asked about. Any thread,
// outside kiln.ui's image lock; queues one reload (the worker's), never decodes here.
void art_wake(KilnHandle image) noexcept {
    try {
        std::lock_guard lk(g_mu);
        if (!active_locked()) return;
        const auto it = g_pictures.find(image);
        if (it == g_pictures.end()) return;
        Picture& p = it->second;
        // Bound the worker backlog like path requests, independent of how many
        // handles the session retains. A later draw can wake an overflowed image.
        if (!p.want && !p.failed_at && now_ms() >= p.reload_again_at && g_reload.size() < kMaxPaths) {
            g_reload.push_back(image);
            p.want = true;
        }
        start_worker_locked();
    } catch (...) {  // out of memory queuing it: a later draw tells again
    }
}

void work_loop();

// The worker (a detached thread: an exception leaving it would end the game). A failed allocation reading the
// configuration retries like a bundle not listed yet. One while reading a picture makes that field FAILED for now.
void work() {
    for (;;) {
        try {
            work_loop();
            return;
        } catch (...) {
            std::lock_guard lk(g_mu);
            if (g_bundle.empty()) {
                delay_bundle_locked("out of memory reading it");
                return;
            }
            if (g_logged_failed.fetch_add(1) < kMaxLogged)
                art_log(KILN_LOG_WARN, "ui: the game's UI art %s could not be read (out of memory): its flat fallback is drawn until "
                                       "it is asked again later", g_queue.empty() ? "?" : g_queue.front()->c_str());
            if (!g_queue.empty()) {
                Entry& en = g_entries.find(*g_queue.front())->second;
                fail_for_now(en, now_ms());
                g_lru.splice(g_lru.end(), g_queue, en.at);
                en.queued = false;
            }
        }
    }
}

void work_loop() {
    for (;;) {
        const std::string* front = nullptr;
        Kind kind = kArt;
        Resolved r;
        {
            std::unique_lock lk(g_mu);
            if (now_ms() < g_retry_at) {  // delayed bundle read or image release: a later ask restarts
                worker_idle_locked();
                return;
            }
            if (!g_queue.empty() && !active_locked()) give_up_locked();
            // Retire failed uploads here, never on the caller's frame thread. No new registration can race
            // the free. A failed release still occupies its slot, even though its aliases have been reset.
            KilnHandle release = g_retry_free;
            if (!release && g_failed_uploads) {
                const auto failed = std::find_if(g_pictures.begin(), g_pictures.end(), [](const auto& pic) {
                    return pic.second.failed_at.has_value();
                });
                if (failed == g_pictures.end()) g_failed_uploads = false;
                else {
                    release = failed->first;
                    drop_picture_locked(release);
                }
            }
            if (release) {
                g_retry_free = 0;
                lk.unlock();
                release_image(release);
                continue;
            }
            // Parked pictures wanted again and new paths take turns while both wait (neither starves the other).
            const bool paths = !g_queue.empty() && g_data != 3;
            if (!g_reload.empty() && (!paths || g_reload_turn)) {
                const KilnHandle wanted = g_reload.front();
                g_reload.pop_front();
                g_reload_turn = false;
                lk.unlock();
                reload_picture(wanted);
                continue;
            }
            if (!paths) {
                worker_idle_locked();
                return;
            }
            g_reload_turn = !g_reload.empty();
            front = g_queue.front();  // queued nodes are stable even during a rehash; only this worker removes them
            const Entry& en = g_entries.find(*front)->second;
            kind = en.kind;
            if (en.retiring) {
                r.a = en.a;
                r.retiring = en.retiring;
            }
        }
        const std::string& path = *front;
        if (g_bundle.empty()) {
            const char* why = "";
            int st;
            {
                std::lock_guard lk(g_mu);
                g_data = 1;
                g_tries = std::min(g_tries + 1, 255u);
            }
            st = read_bundle(why);
            std::lock_guard lk(g_mu);
            if (!active_locked()) {
                g_data = 3;
                g_note = "UI drawing stopped";
                continue;  // settle the cancelled queue without scheduling a retry
            }
            if (st == 2) {
                g_data = 2;
                g_note = "";
                art_log(KILN_LOG_INFO, "ui: the game's UI configuration was read for its art and sounds (%zu bytes)", g_bundle.size());
            } else if (st == 0) {
                delay_bundle_locked(why);
                return;
            } else {
                g_data = 3;
                g_note = why;
                give_up_locked();
                art_log(KILN_LOG_WARN, "ui: the game's UI configuration is not available (%s): Kiln's game-look UI draws flat and "
                                       "silent", why);
                worker_idle_locked();
                return;
            }
        }
        if (!drawing()) continue;
        if (!waiting_for_slot(r.retiring)) r = resolve(path, kind);
        std::lock_guard lk(g_mu);
        if (!active_locked()) continue;
        Entry& en = g_entries.find(path)->second;  // queued: never forgotten while it waited
        const uint64_t now = now_ms();
        en.a = r.a;
        en.retiring = r.retiring;
        if (r.retiring) {
            en.again_at = now + imgreg::kWakeGapMs;
        } else if (r.again) {
            fail_for_now(en, now);
        } else {
            // A registered image can still fail to upload. Retain its streak until it becomes drawable
            // (a handed-out picture is never dropped, so that entry will never need another retry).
            if (!en.a.image) en.fails = 0;
            en.again_at = 0;
        }
        g_lru.splice(g_lru.end(), g_queue, en.at);  // answered: settled, the last to be forgotten
        en.queued = false;
        const Answer& e = en.a;
        if (e.state == KILN_UI_ART_MISSING) {
            const uint32_t n = g_logged_missing.fetch_add(1);
            if (n < kMaxLogged)
                art_log(KILN_LOG_INFO, "ui: the game's UI configuration has no %s on this build: its flat fallback is drawn%s",
                        path.c_str() + (kind == kSound && path[0] == kSoundMark ? 1 : 0),
                        n + 1 == kMaxLogged ? "; later ones are not logged (kiln.ui.theme status counts them)" : "");
        }
    }
}

void start_worker_locked() {
    if (g_worker || g_exiting || (g_queue.empty() && g_reload.empty() && !g_failed_uploads && !g_retry_free) || now_ms() < g_retry_at || !g_api) return;
    try {
        std::thread(work).detach();
        g_worker = true;
    } catch (...) {  // no thread now: back off instead of trying again for each widget in this frame
        g_retry_at = now_ms() + kAgainMs;
    }
}

// Asks for a path (under g_mu): queues a new one, or one whose temporary failure has waited long enough, and makes sure a
// worker runs. A path asked before costs no allocation (a widget asks every frame). Past kMaxPaths the settled path asked
// longest ago is forgotten. Null when every remembered path is still being read: nothing is kept now (the caller answers
// LOADING; a later ask keeps it once the worker has answered some).
Entry* ask_locked(std::string_view key, Kind kind) {
    const auto it = g_entries.find(key);
    Entry* found = it == g_entries.end() ? nullptr : &it->second;
    if (found && !found->queued) {
        // A different alias may have succeeded during this path's retry delay. Use that image now
        // without queuing a read or bypassing the backoff on the actual work.
        if (found->again_at && kind == kArt && !art::empty_guid(found->a.guid) &&
            reuse_locked(found->a, key_of(found->a, art::variant_of(key, nullptr))) == Reuse::loaded) {
            found->retiring = 0;
            found->again_at = 0;
        }
        if (found->again_at && g_data != 3 && now_ms() >= found->again_at) {
            found->again_at = 0;  // read again; it answers FAILED until the worker has
            g_queue.splice(g_queue.end(), g_lru, found->at);
            found->queued = true;
        } else {
            g_lru.splice(g_lru.end(), g_lru, found->at);  // asked now: the last to be forgotten
        }
    } else if (!found) {
        if (g_entries.size() >= kMaxPaths) {
            if (g_lru.empty()) {
                start_worker_locked();  // a full queue can be asleep waiting for the bundle
                return nullptr;
            }
            const auto victim = g_entries.find(*g_lru.front());
            g_lru.pop_front();
            g_entries.erase(victim);  // its picture stays: asked again, it answers the same one
            if (!g_paths_full_said) {
                g_paths_full_said = true;
                art_log(KILN_LOG_INFO, "ui: kiln.ui.theme remembers the %zu fields of the game's UI configuration asked most recently: "
                                       "one asked before them is looked up again when asked (its picture stays)", kMaxPaths);
            }
        }
        const auto made = g_entries.emplace(std::string(key), Entry{}).first;
        found = &made->second;
        found->kind = kind;
        try {
            if (g_data == 3) {
                found->a.state = KILN_UI_ART_MISSING;
                found->at = g_lru.insert(g_lru.end(), &made->first);
            } else {
                found->at = g_queue.insert(g_queue.end(), &made->first);
                found->queued = true;
            }
        } catch (...) {  // out of memory placing it: not kept
            g_entries.erase(made);
            throw;
        }
    }
    start_worker_locked();
    return found;
}

// A sound's key: '~' + its path, made once.
const std::string& sound_key(uint32_t sound) {
    static const auto keys = [] {
        std::array<std::string, KILN_UI_SOUND_COUNT> k;
        for (uint32_t i = 0; i < KILN_UI_SOUND_COUNT; ++i) k[i] = std::string(1, kSoundMark) + art::kSoundPaths[i];
        return k;
    }();
    return keys[sound];
}

// Called on a copy, outside g_mu. Sample the registry first, then claim the picture only if it
// still belongs to this cache. A false return means the overlay or its owner went away.
bool poll_picture(Answer& e, bool given) {
    const int32_t st = image_state(e.image);
    e.state = st == img::kReady ? KILN_UI_ART_READY : st == img::kWaiting ? KILN_UI_ART_LOADING : KILN_UI_ART_FAILED;
    if (given && drawing()) return true;  // already protected for the session

    std::lock_guard lk(g_mu);
    if (!active_locked()) return false;
    const auto pic = g_pictures.find(e.image);
    if (pic == g_pictures.end() || pic->second.failed_at) {
        e.state = KILN_UI_ART_FAILED;
    } else if (st == img::kReady) {
        pic->second.given = true;
    } else if (st != img::kWaiting && !pic->second.given) {
        const uint64_t now = now_ms();
        pic->second.failed_at = now;
        g_budget_again_at = std::max(g_budget_again_at, now + kAgainMs);
        g_failed_uploads = true;
        start_worker_locked();
    }
    return true;
}

}  // namespace

// Kiln's on_unload runs outside the renderer, before process teardown. Never
// start a new thread here. Let an in-flight read finish within a short wait,
// with admission closed even if the asset provider takes longer to return.
void art_exit() {
    g_exiting = true;
    std::unique_lock lk(g_mu);
    active_locked();
    if (g_worker) {
        g_idle.wait_for(lk, std::chrono::milliseconds(250), [] { return !g_worker; });
    } else if (g_failed_uploads || g_retry_free) {
        g_worker = true;
        lk.unlock();
        work();  // stopped: drains unclaimed registrations only
    }
}

KilnResult art_lookup(const char* path, size_t len, KilnUiArt* out) {
    if (!out || out->size < sizeof(KilnUiArt) || !path) return KILN_ERR_INVALID_ARGUMENT;
    const std::string_view p(path, len);
    if (!art::valid_path(p)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnUiArt));
    out->size = size;
    out->state = KILN_UI_ART_FAILED;
    Answer e;
    bool given = false;
    try {
        {
            std::lock_guard lk(g_mu);
            if (!active_locked()) return KILN_ERR_UNAVAILABLE;
            if (const Entry* en = ask_locked(p, kArt)) {
                e = en->a;
                if (e.state == KILN_UI_ART_READY) {
                    const Picture& pic = g_pictures.at(e.image);
                    if (pic.failed_at || (pic.parked() && now_ms() < pic.reload_again_at)) e.state = KILN_UI_ART_FAILED;
                    given = pic.given;
                }
            }  // else LOADING: every remembered path is still being read
            if (bundle_delayed_locked()) e.state = KILN_UI_ART_FAILED;
        }
        if (e.state == KILN_UI_ART_READY && !poll_picture(e, given)) return KILN_ERR_UNAVAILABLE;
    } catch (...) {  // allocation failure keeping the path or checking ownership: try again next time
        return KILN_OK;  // FAILED with no handle
    }
    out->state = e.state;
    if (e.state == KILN_UI_ART_READY) {
        out->image = e.image;
        out->width = e.w;
        out->height = e.h;
    }
    std::memcpy(out->border, e.border, sizeof e.border);
    std::memcpy(out->guid, e.guid, 16);
    return KILN_OK;
}

bool art_border(KilnHandle image, float border[4]) {
    if (!image) return false;
    std::lock_guard lk(g_mu);
    const auto it = g_pictures.find(image);  // one border per image (resolve's texture key holds it)
    if (it == g_pictures.end()) return false;
    const auto& b = it->second.key.border;
    if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0) return false;
    std::memcpy(border, b.data(), sizeof(float) * 4);
    return true;
}

bool sound_guid(uint32_t sound, uint8_t guid[16]) {
    if (sound >= KILN_UI_SOUND_COUNT) return false;
    Answer e;
    try {
        std::lock_guard lk(g_mu);
        if (!active_locked()) return false;
        const Entry* en = ask_locked(sound_key(sound), kSound);
        if (!en) return false;
        e = en->a;
    } catch (...) {
        return false;
    }
    if (e.state != KILN_UI_ART_READY) return false;
    std::memcpy(guid, e.guid, 16);
    return true;
}

void art_preload() {
    try {
        std::lock_guard lk(g_mu);
        if (!active_locked()) return;
        for (uint32_t s = 0; s < KILN_UI_SOUND_COUNT; ++s) ask_locked(sound_key(s), kSound);
        for (const char* p : art::kArtPaths) ask_locked(p, kArt);
    } catch (...) {  // out of memory: the first frames ask again
    }
}

// As a lookup answers (art_lookup): art_ready counts the fields whose picture kiln.ui published as drawable (its state at
// the last frame's begin), art_missing the missing and failed ones (a picture whose upload got no descriptor set too); a
// picture still uploading or parked answers LOADING and is in neither.
void art_status(KilnUiThemeStatus* out) {
    std::vector<KilnHandle> answered;  // the registered fields' pictures, asked of kiln.ui outside g_mu
    bool listed = true;
    {
        std::lock_guard lk(g_mu);
        const bool delayed = bundle_delayed_locked();
        out->data_state = static_cast<uint32_t>(g_data);
        if (!g_data && g_tries) out->data_state = delayed ? 3 : 1;
        try {
            answered.reserve(g_entries.size());
        } catch (...) {  // out of memory: the fields answered READY are counted as before
            listed = false;
        }
        for (const auto& [p, en] : g_entries) {
            const Answer& e = en.a;
            if (en.kind == kSound) {
                if (e.state == KILN_UI_ART_READY) ++out->sounds_found;
            } else if (e.state == KILN_UI_ART_READY) {
                const auto pic = g_pictures.find(e.image);
                if (pic == g_pictures.end() || pic->second.failed_at ||
                    (pic->second.parked() && now_ms() < pic->second.reload_again_at)) ++out->art_missing;
                else if (listed) answered.push_back(e.image);  // reserved: no allocation
                else ++out->art_ready;
            } else if (delayed || e.state != KILN_UI_ART_LOADING) {
                ++out->art_missing;
            }
        }
        std::snprintf(out->note, sizeof out->note, "%s", g_note);
    }
    for (const KilnHandle image : answered) {
        const imgreg::Peek peek = image_peek(image);
        if (peek.residency != imgreg::Residency::resident) continue;  // parked (LOADING), or freed meanwhile
        if (peek.state == img::kReady) ++out->art_ready;
        else if (peek.state == img::kFailed) ++out->art_missing;
    }
}

}  // namespace kui
