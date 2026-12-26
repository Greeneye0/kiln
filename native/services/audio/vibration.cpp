// SPDX-License-Identifier: MIT
// gate: binder localAudio (kiln.audio's vibration event reads the game's sound request and container at the tap audio.soundPlay.vibration; client only)
// kiln.audio: the game's vibration sounds (kiln_audio.h subscribe_vibration; since 0.2.0-dev.32.37, mod API 0.2.56;
// kiln#251; evidence docs/re/pad-rumble.md). Enshrouded's controller vibration is sound-driven: SoundPlay (the sound
// system's start of one queued request, main thread) sends a container with gamepadVibration on, for a request flagged
// for the local pad, to a "gamepad vibration" output as well; the PC build never creates that output, so the game skips
// it. kiln.audio observes the moment right after that decision (tap audio.soundPlay.vibration, sigdb
// audio/SoundPlayVibration: before the output's test) and reports the sound to its subscribers: which clip the game
// would play there (the container's extraRumble clip, else the chosen entry's sound), the container's vibration
// intensity and distances, where it plays, and the clip's length and name from its loaded resource (kiln.assets).
//
// What it reads, all of this build's: the request's flags bit that skips the pad outputs, the entry's sound GUID, the
// container's extraRumble and intensity, and the request's position are the offsets the game's own code uses there,
// captured per build (sigdb audio/vib.*); hasPosition, minDistance and maxDistance of keen::SoundContainerResource and
// duration and debugName of keen::SoundResource come from the build's reflection (kiln.types) by name. A name the build
// lacks turns off only what needs it (no position, no length), said once in kiln.log.
//
// The tap is in only while someone listens (a subscriber of an owner the core revoked goes at the next event or the next
// client step, audio.cpp's drain: vibration_sweep, which also takes the tap out when nobody is left). Subscribers are
// called on the thread the game starts the sound on (expected to be its main thread, not yet seen in a live run: the
// sound system's start of a request; status_json's vibration.offMain counts calls on another thread) inside its sound
// call, in the order they
// subscribed; a structured exception in one removes it (logged). With nobody listening, a call through the tap (while it
// is being taken out) costs one atomic load.
//
// The listener: audio.cpp's client-step drain reads the local player's position each client-world step (hosting or
// joined) and publishes it here without a lock (vibration_listener, a sequence lock with one writer); each event carries
// it when it is at most kListenerMaxAgeMs old (KILN_AUDIO_VIBRATION_LISTENER), so a handler on any thread has it.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

#include "../owner_retire.h"
#include "audio.h"
#include "game_functions/audio.g.h"
#include "services/kiln_assets.h"
#include "services/kiln_types.h"

namespace kau {
namespace gf = kiln::gate::functions;

namespace {

struct Sub {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    KilnAudioVibrationFn fn = nullptr;
    void* user = nullptr;
    std::atomic<bool> active{true};
    std::atomic<int> calls{0};  // calls in flight (the main thread's)
};

// the build's layout (resolve_layout)
struct Layout {
    int64_t skip = -1, entry_sound = -1, extra = -1, intensity = -1, position = -1, position_z = -1;
    // kiln.types (-1: the build lacks the name)
    int64_t has_position = -1, min_distance = -1, max_distance = -1;
    int64_t duration = -1, name = -1;
    uint32_t sound_type = 0;  // keen::SoundResource's type hash (kiln.assets' key)
    bool types_done = false;
};

// kiln-game-value: not a game value: Kiln's container token cache bound (well above the ~412 vibration containers)
constexpr size_t kMaxContainers = 16384;
std::mutex g_mu;  // g_subs, g_tap, g_next, g_containers, g_next_container, L.types_done
// One resident container can pick multiple clips and unrelated containers can play
// the same clip. Give the managed rumble handler an opaque nonzero token, never a game address.
std::unordered_map<const void*, uint32_t> g_containers;
uint32_t g_next_container = 0;
std::vector<std::shared_ptr<Sub>> g_subs;
gf::Subscription g_tap;
KilnHandle g_next = 0;
Layout L;
bool g_ok = false;  // the site and its constants resolved (game_init time)
std::atomic<uint64_t> g_seen{0}, g_reported{0}, g_off_main{0};
std::atomic<uint64_t> g_epoch_swept{0};
std::atomic<uint32_t> g_live{0};           // g_subs.size(), for the tap's quick test
std::atomic<bool> g_release_due{false};    // nobody left after a sweep inside the tap: vibration_sweep takes the tap out

// the listener (vibration_listener; one writer: the client-step drain)
constexpr uint64_t kListenerMaxAgeMs = 2000;
std::atomic<uint32_t> g_lseq{0};
std::atomic<double> g_lx{0}, g_ly{0}, g_lz{0};
std::atomic<uint64_t> g_lat{0};  // GetTickCount64 of the last position; 0: none
thread_local int t_dispatch = 0;
const KilnAssetsApi* g_assets_api = nullptr;

bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }

// A field of `type` in kiln.types: its offset (and the kind of its type, typedefs taken off); false: not on this build.
bool type_field(const KilnTypesApi* t, const char* type, const char* name, int64_t* offset, uint8_t* kind = nullptr) {
    if (!t || !t->type_by_name || !t->type_info || !t->type_field) return false;
    auto strip = [&](const KilnType* ty, KilnTypeInfo* info) -> const KilnType* {
        for (int i = 0; ty && i < 8; ++i) {
            *info = KilnTypeInfo{};
            info->size = sizeof *info;
            if (t->type_info(ty, info) != KILN_OK) return nullptr;
            if (info->kind != KILN_TYPE_TYPEDEF) return ty;
            ty = info->inner;
        }
        return nullptr;
    };
    KilnTypeInfo ti{};
    const KilnType* st = strip(t->type_by_name(KilnStr{type, std::strlen(type)}), &ti);
    if (!st || ti.kind != KILN_TYPE_STRUCT) return false;
    const size_t nlen = std::strlen(name);
    for (uint32_t i = 0; i < ti.field_count; ++i) {
        KilnTypeField f{};
        if (t->type_field(st, i, &f) != KILN_OK || !f.name.ptr || f.name.len != nlen || std::memcmp(f.name.ptr, name, nlen) != 0)
            continue;
        KilnTypeInfo fi{};
        if (!strip(f.type, &fi)) return false;
        *offset = static_cast<int64_t>(f.offset);
        if (kind) *kind = fi.kind;
        return true;
    }
    return false;
}

// kiln.types and kiln.assets load after kiln.audio: looked at with the first subscriber (under g_mu).
void resolve_types_locked() {
    if (L.types_done) return;
    L.types_done = true;
    const auto* t = static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1},
                                                                     KILN_TYPES_VERSION));
    if (t && t->header.size < offsetof(KilnTypesApi, type_field) + sizeof(void*)) t = nullptr;
    const bool pos = type_field(t, "keen::SoundContainerResource", "hasPosition", &L.has_position) &&
                     type_field(t, "keen::SoundContainerResource", "minDistance", &L.min_distance) &&
                     type_field(t, "keen::SoundContainerResource", "maxDistance", &L.max_distance);
    if (!pos) L.has_position = L.min_distance = L.max_distance = -1;
    uint8_t name_kind = 0;
    if (!type_field(t, "keen::SoundResource", "debugName", &L.name, &name_kind) || name_kind != KILN_TYPE_BLOB_STRING) L.name = -1;
    if (!type_field(t, "keen::SoundResource", "duration", &L.duration)) L.duration = -1;
    if (t) {
        KilnTypeInfo ti{};
        ti.size = sizeof ti;
        const KilnType* sr = t->type_by_name(KilnStr{"keen::SoundResource", sizeof("keen::SoundResource") - 1});
        if (sr && t->type_info(sr, &ti) == KILN_OK) L.sound_type = ti.hash;
    }
    g_assets_api = static_cast<const KilnAssetsApi*>(
        g_api->service(KilnStr{KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1}, KILN_ASSETS_VERSION));
    if (g_assets_api && (g_assets_api->header.size < offsetof(KilnAssetsApi, resource_data) + sizeof(void*) || !g_assets_api->resource_data))
        g_assets_api = nullptr;
    if (!pos) KA_W("audio: vibration: kiln.types lacks keen::SoundContainerResource's hasPosition/minDistance/maxDistance: events carry no position");
    if (!g_assets_api || !L.sound_type || L.duration < 0)
        KA_W("audio: vibration: no clip lengths (%s)", !g_assets_api ? "no kiln.assets" : "kiln.types lacks keen::SoundResource");
}

// ---- the game's memory (SEH-guarded; no C++ objects with destructors in __try frames) ----
bool read_request(const uint8_t* container, const uint8_t* entry, const uint8_t* request, KilnAudioVibration* v) {
    __try {
        std::memcpy(v->sound, entry + L.entry_sound, 16);
        const int32_t rel = *reinterpret_cast<const int32_t*>(container + L.extra);
        if (rel != 0) {  // BlobOptional: the extraRumble entry lies `rel` bytes from the field; its clip reference first
            std::memcpy(v->sound, container + L.extra + rel, 16);
            v->flags |= KILN_AUDIO_VIBRATION_EXTRA_RUMBLE;
        }
        v->intensity = *reinterpret_cast<const float*>(container + L.intensity);
        if (L.has_position >= 0 && container[L.has_position] != 0) {
            v->flags |= KILN_AUDIO_VIBRATION_POSITIONAL;
            v->min_distance = *reinterpret_cast<const float*>(container + L.min_distance);
            v->max_distance = *reinterpret_cast<const float*>(container + L.max_distance);
            const auto* xy = reinterpret_cast<const int64_t*>(request + L.position);
            v->position.x = fixed_to_m(xy[0]);
            v->position.y = fixed_to_m(xy[1]);
            v->position.z = fixed_to_m(*reinterpret_cast<const int64_t*>(request + L.position_z));
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The clip's length and name from its loaded resource (kiln.assets resource_data: the bytes as the game keeps them).
void read_clip(KilnAudioVibration* v) {
    if (!g_assets_api || !L.sound_type || L.duration < 0) return;
    KilnAssetKey key{};
    std::memcpy(key.guid, v->sound, 16);
    key.type = L.sound_type;
    const void* p = nullptr;
    size_t len = 0;
    if (g_assets_api->resource_data(&key, &p, &len) != KILN_OK || !p) return;
    const auto* b = static_cast<const uint8_t*>(p);
    __try {
        if (static_cast<size_t>(L.duration) + 8 <= len) {
            std::memcpy(&v->duration_ns, b + L.duration, 8);
            if (v->duration_ns < 0) v->duration_ns = 0;
            v->flags |= KILN_AUDIO_VIBRATION_DURATION;
        }
        if (L.name >= 0 && static_cast<size_t>(L.name) + 8 <= len) {  // BlobString {i32 rel, u32 length}
            int32_t rel = 0;
            uint32_t n = 0;
            std::memcpy(&rel, b + L.name, 4);
            std::memcpy(&n, b + L.name + 4, 4);
            const int64_t at = L.name + static_cast<int64_t>(rel);
            if (rel != 0 && at >= 0 && static_cast<uint64_t>(at) + n <= len) {
                const uint32_t m = n < sizeof v->name - 1 ? n : static_cast<uint32_t>(sizeof v->name - 1);
                std::memcpy(v->name, b + at, m);
                v->name[m] = 0;
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        v->name[0] = 0;
    }
}

bool call_sub(KilnAudioVibrationFn fn, const KilnAudioVibration* v, void* user) {
    __try {
        fn(v, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void remove_locked(const std::shared_ptr<Sub>& s) {
    s->active.store(false, std::memory_order_release);
    std::erase(g_subs, s);
    g_live.store(static_cast<uint32_t>(g_subs.size()), std::memory_order_release);
    if (g_subs.empty()) g_release_due.store(true, std::memory_order_release);
}

// Opaque nonzero token for a resident container. Monotonic across clears and bounded in memory. Under g_mu.
uint32_t container_token_locked(const void* container) {
    if (const auto it = g_containers.find(container); it != g_containers.end()) return it->second;
    if (g_containers.size() >= kMaxContainers) g_containers.clear();
    if (++g_next_container == 0) g_next_container = 1;  // 0 is reserved for older hosts without container tokens
    g_containers.emplace(container, g_next_container);
    return g_next_container;
}

// Removes the subscriptions of owners revoked since the last look. Under g_mu.
void sweep_locked() {
    const uint64_t e = kiln::retire::epoch();
    if (e == g_epoch_swept.load(std::memory_order_relaxed)) return;
    g_epoch_swept.store(e, std::memory_order_relaxed);
    std::vector<std::shared_ptr<Sub>> gone;
    for (const auto& s : g_subs)
        if (kiln::retire::gone(s->owner)) gone.push_back(s);
    for (const auto& s : gone) remove_locked(s);
}

// The local player's position for this event, when fresh.
bool read_listener(KilnVec3* out) {
    for (int i = 0; i < 4; ++i) {
        const uint32_t a = g_lseq.load(std::memory_order_acquire);
        if (a & 1u) continue;
        const uint64_t at = g_lat.load(std::memory_order_relaxed);
        const KilnVec3 p{g_lx.load(std::memory_order_relaxed), g_ly.load(std::memory_order_relaxed),
                         g_lz.load(std::memory_order_relaxed)};
        std::atomic_thread_fence(std::memory_order_acquire);
        if (g_lseq.load(std::memory_order_relaxed) != a) continue;
        if (!at || GetTickCount64() - at > kListenerMaxAgeMs) return false;
        *out = p;
        return true;
    }
    return false;
}

// The tap, when nobody listens any more (not from inside a dispatch: the tap is running), handed out to be dropped after
// g_mu is let go: dropping it may wait for a tap call in flight, and that call may be waiting for g_mu. Under g_mu.
gf::Subscription tap_release_locked() {
    if (g_subs.empty() && t_dispatch == 0) {
        g_containers.clear();
        g_release_due.store(false, std::memory_order_release);
        if (g_tap.ok()) return std::move(g_tap);
    }
    return gf::Subscription{};
}

void on_vibration(const gf::audio::soundPlay::tap_vibration::Event& ev) {
    if (g_live.load(std::memory_order_acquire) == 0) return;  // nobody listens (the tap is being taken out)
    g_seen.fetch_add(1, std::memory_order_relaxed);
    const uint32_t main = g_main_thread.load(std::memory_order_relaxed);
    if (main && GetCurrentThreadId() != main) g_off_main.fetch_add(1, std::memory_order_relaxed);
    if (static_cast<uint64_t>(L.skip) & ev.flags) return;  // the game's own "no pad output" (as it tests it next)
    if (!ev.container || !ev.entry || !ev.request) return;
    KilnAudioVibration v{};
    v.size = sizeof v;
    if (!read_request(static_cast<const uint8_t*>(ev.container), static_cast<const uint8_t*>(ev.entry),
                      static_cast<const uint8_t*>(ev.request), &v))
        return;
    read_clip(&v);
    if (read_listener(&v.listener)) v.flags |= KILN_AUDIO_VIBRATION_LISTENER;
    std::vector<std::shared_ptr<Sub>> subs;
    {
        std::lock_guard lk(g_mu);
        // owners the core revoked since the last sweep: their subscriptions end before anything is called
        sweep_locked();
        if (g_subs.empty()) {
            g_release_due.store(true, std::memory_order_release);  // not from inside the tap
            return;
        }
        v.reserved0 = container_token_locked(ev.container);
        subs = g_subs;
        for (const auto& s : subs) s->calls.fetch_add(1, std::memory_order_acq_rel);
    }
    g_reported.fetch_add(1, std::memory_order_relaxed);
    ++t_dispatch;
    for (const auto& s : subs) {
        if (s->active.load(std::memory_order_acquire) && !call_sub(s->fn, &v, s->user)) {
            KA_W("audio: vibration subscriber %llu (owner %llu) faulted: removed", static_cast<unsigned long long>(s->handle),
                 static_cast<unsigned long long>(s->owner));
            std::lock_guard lk(g_mu);
            remove_locked(s);
        }
        s->calls.fetch_sub(1, std::memory_order_acq_rel);
    }
    --t_dispatch;
}

}  // namespace

// game_init (game.cpp): whether this build has the site and its constants (feature audio.vibration).
bool vibration_init() {
    g_ok = g_api->feature(KilnStr{"audio.vibration", sizeof("audio.vibration") - 1}) &&
           gf::audio::soundPlay::tap_vibration::is_resolved() && cst("audio/vib.skip", &L.skip) &&
           cst("audio/vib.entry_sound", &L.entry_sound) && cst("audio/vib.extra", &L.extra) &&
           cst("audio/vib.intensity", &L.intensity) && cst("audio/vib.position", &L.position) &&
           cst("audio/vib.position_z", &L.position_z);
    if (!g_ok) KA_I("audio: the game's vibration site was not found on this build (feature audio.vibration): no vibration events");
    return g_ok;
}

KilnResult vibration_subscribe(KilnOwner owner, KilnAudioVibrationFn fn, void* user, KilnHandle* out) {
    if (!fn && !out) return g_ok ? KILN_OK : KILN_ERR_UNAVAILABLE;  // only asks: nothing subscribed, nothing hooked
    if (out) *out = 0;
    if (!fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lk(g_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    resolve_types_locked();
    if (!g_tap.ok()) {
        g_tap = gf::audio::soundPlay::tap_vibration::observe<&on_vibration>(g_owner, 0, 0, "audio/SoundPlayVibration");
        if (!g_tap.ok()) {
            KA_W("audio: hooking the game's vibration site failed (%d): no vibration events", static_cast<int>(g_tap.status()));
            return KILN_ERR_UNAVAILABLE;
        }
        KA_I("audio: vibration sounds observed (a subscriber)");
    }
    auto s = std::make_shared<Sub>();
    s->handle = ++g_next;
    s->owner = owner;
    s->fn = fn;
    s->user = user;
    g_subs.push_back(s);
    g_live.store(static_cast<uint32_t>(g_subs.size()), std::memory_order_release);
    g_release_due.store(false, std::memory_order_release);
    *out = s->handle;
    return KILN_OK;
}

void vibration_sweep() {
    if (!g_release_due.load(std::memory_order_acquire) && kiln::retire::epoch() == g_epoch_swept.load(std::memory_order_relaxed))
        return;
    gf::Subscription tap;
    {
        std::lock_guard lk(g_mu);
        sweep_locked();
        tap = tap_release_locked();
        if (!g_subs.empty() || !g_tap.ok()) g_release_due.store(false, std::memory_order_release);
    }
    if (tap.ok()) KA_I("audio: vibration sounds no longer observed (no subscriber)");
    tap = gf::Subscription{};  // outside g_mu: it may wait for a tap call in flight
}

void vibration_listener(bool ok, const KilnVec3& p) {
    g_lseq.fetch_add(1, std::memory_order_acq_rel);  // odd: being written
    std::atomic_thread_fence(std::memory_order_release);
    g_lx.store(p.x, std::memory_order_relaxed);
    g_ly.store(p.y, std::memory_order_relaxed);
    g_lz.store(p.z, std::memory_order_relaxed);
    g_lat.store(ok ? GetTickCount64() : 0, std::memory_order_relaxed);
    g_lseq.fetch_add(1, std::memory_order_release);
}

KilnResult vibration_unsubscribe(KilnHandle h) {
    std::shared_ptr<Sub> s;
    gf::Subscription tap;
    {
        std::lock_guard lk(g_mu);
        const auto it = std::find_if(g_subs.begin(), g_subs.end(), [&](const auto& x) { return x->handle == h; });
        if (it == g_subs.end()) return KILN_ERR_NOT_FOUND;
        s = *it;
        remove_locked(s);
        tap = tap_release_locked();
    }
    tap = gf::Subscription{};  // the game's site without Kiln's link when nobody listens
    // a call in flight on the main thread ends first (never waited for from inside a dispatch: that would be itself)
    if (t_dispatch == 0)
        while (s->calls.load(std::memory_order_acquire) != 0) std::this_thread::yield();
    return KILN_OK;
}

// status_json's "vibration" part
void vibration_status(bool* available, bool* hooked, uint32_t* subscribers, uint64_t* seen, uint64_t* reported, uint64_t* off_main) {
    std::lock_guard lk(g_mu);
    *available = g_ok;
    *hooked = g_tap.ok();
    *subscribers = static_cast<uint32_t>(g_subs.size());
    *seen = g_seen.load(std::memory_order_relaxed);
    *reported = g_reported.load(std::memory_order_relaxed);
    *off_main = g_off_main.load(std::memory_order_relaxed);
}

void read_track_name(const uint8_t* clip, char* name) {
    std::lock_guard lk(g_mu);
    resolve_types_locked();
    KilnAudioVibration v{};
    std::memcpy(v.sound, clip, 16);
    read_clip(&v);
    std::memcpy(name, v.name, sizeof v.name);
}
}  // namespace kau
