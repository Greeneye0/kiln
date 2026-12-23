// SPDX-License-Identifier: MIT
// gate: binder localAudio (kiln.audio's game-sound event: notes whose sound the game's FX calls start, and lets a
// subscriber change the volume of the sound about to start; client only)
// kiln.audio: the sounds the game starts (kiln_audio.h subscribe_game_sound; since 0.2.0-dev.33.28; docs/re/audio.md).
// A sound of the world (steps, hooves, hits, what an animation plays) goes FX sound function -> FxStart -> SoundStart.
// SoundStart is given the cue, the place and the volume only; whose sound it is is known above it:
//  - audio.fxSoundAt, a sound at a place: the first field of its params is the source entity, which the FX entry does
//    not keep.
//  - audio.fxSoundAttached, a sound on an entity: the source entity (its second argument) and the entity it sits on.
//  - audio.clipEvents, the game's notifier-event update: what starts inside it comes from an animation's events.
//  - vfx.fxStart, the FX entry being started. FxUpdate calls it again for a start that did not work, with no FX sound
//    function above it, so what was learned is kept by entry (checked by cue and start time: entries are reused).
//  - audio.soundStart, the sound itself: subscribers are called here and may write the volume into the game's own
//    PlayParams. Kiln's own starts go past this link (call_downstream).
// A start with none of that above it (interface, music, ambience) is reported without an entity.
// The links are in only while someone listens. Subscribers run on the thread the game starts the sound on, inside its
// call, in the order they subscribed; a structured exception in one removes it.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

#include "../owner_retire.h"
#include "audio.h"
#include "game_functions/audio.g.h"
#include "game_functions/vfx.g.h"

namespace kau {
namespace gf = kiln::gate::functions;

namespace {

struct Listener {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    KilnAudioGameSoundFn fn = nullptr;
    void* user = nullptr;
    std::atomic<bool> active{true};
    std::atomic<int> calls{0};
};

struct Who {
    KilnEntity entity = 0, attached = 0;
    bool animation = false;
};

struct Kept {
    Who who;
    uint8_t cue[16] = {};
    int64_t started = 0;
};

// kiln-game-value: not a game value: Kiln's cap on remembered FX entries (they are reused from the game's pool)
constexpr size_t kMaxKept = 8192;

std::mutex g_mu;  // g_listening, g_links, g_next, g_kept
std::vector<std::shared_ptr<Listener>> g_listening;
std::vector<gf::Subscription> g_links;
std::unordered_map<const void*, Kept> g_kept;
KilnHandle g_next = 0;
bool g_ok = false;
int64_t g_cue_at = -1, g_started_at = -1;  // in an FX entry (sigdb audio/fx.*)
std::atomic<uint32_t> g_count{0};          // g_listening.size()
std::atomic<bool> g_release_due{false};
std::atomic<uint64_t> g_swept{0};
std::atomic<uint64_t> g_install{0};  // + 1 per install: what a thread noted before a release is stale
std::atomic<uint64_t> g_heard{0}, g_named{0}, g_animated{0}, g_elsewhere{0};

struct Notes {
    uint64_t install = 0;
    bool playing = false;  // inside an FX sound function
    Who play;
    bool starting = false;  // inside FxStart, and `start` is known
    Who start;
    uint32_t events = 0;  // inside the notifier-event update
};
thread_local Notes t_notes;
thread_local int t_dispatch = 0;

Notes& notes() {
    const uint64_t install = g_install.load(std::memory_order_acquire);
    if (t_notes.install != install) {
        t_notes = Notes{};
        t_notes.install = install;
    }
    return t_notes;
}

// ---- what the links tell (plain values, so the host test drives them) ----
void events_enter() { ++notes().events; }
void events_leave() {
    Notes& n = notes();
    if (n.events) --n.events;
}

void play_enter(KilnEntity source, KilnEntity attached) {
    Notes& n = notes();
    n.playing = true;
    n.play = Who{source ? source : attached, attached, n.events != 0};
}
void play_leave() { notes().playing = false; }

void fx_enter(const void* entry, const uint8_t cue[16], int64_t started) {
    Notes& n = notes();
    std::lock_guard lk(g_mu);
    if (n.playing) {
        if (g_kept.size() >= kMaxKept) g_kept.clear();
        Kept& k = g_kept[entry];
        k.who = n.play;
        std::memcpy(k.cue, cue, sizeof k.cue);
        k.started = started;
        n.start = n.play;
        n.starting = true;
        return;
    }
    const auto it = g_kept.find(entry);
    n.starting = it != g_kept.end() && it->second.started == started && std::memcmp(it->second.cue, cue, 16) == 0;
    if (n.starting) n.start = it->second.who;
    else if (it != g_kept.end()) g_kept.erase(it);  // the entry is another sound's now
}
void fx_leave() { notes().starting = false; }

// ---- the game's memory (SEH-guarded; no C++ objects with destructors in __try frames) ----
bool read_start(const void* cue, const PlayParams* p, KilnAudioGameSound* s) {
    __try {
        std::memcpy(s->cue, cue, sizeof s->cue);
        s->volume = p->volume;
        if (p->pos[0] || p->pos[1] || p->pos[2]) {
            s->flags |= KILN_AUDIO_GAME_SOUND_POSITIONAL;
            s->position = {fixed_to_m(p->pos[0]), fixed_to_m(p->pos[1]), fixed_to_m(p->pos[2])};
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool write_volume(PlayParams* p, float volume) {
    __try {
        p->volume = volume;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_listener(KilnAudioGameSoundFn fn, KilnAudioGameSound* s, void* user) {
    __try {
        fn(s, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void remove_locked(const std::shared_ptr<Listener>& l) {
    l->active.store(false, std::memory_order_release);
    std::erase(g_listening, l);
    g_count.store(static_cast<uint32_t>(g_listening.size()), std::memory_order_release);
    if (g_listening.empty()) g_release_due.store(true, std::memory_order_release);
}

// Removes the subscriptions of owners revoked since the last look. Under g_mu.
void sweep_locked() {
    const uint64_t e = kiln::retire::epoch();
    if (e == g_swept.load(std::memory_order_relaxed)) return;
    g_swept.store(e, std::memory_order_relaxed);
    std::vector<std::shared_ptr<Listener>> gone;
    for (const auto& l : g_listening)
        if (kiln::retire::gone(l->owner)) gone.push_back(l);
    for (const auto& l : gone) remove_locked(l);
}

// The links, when nobody listens any more (not from inside a dispatch: a link is running), handed out to be dropped
// after g_mu is let go: dropping one may wait for a call in flight, and that call may be waiting for g_mu. Under g_mu.
std::vector<gf::Subscription> release_locked() {
    std::vector<gf::Subscription> links;
    if (g_listening.empty() && t_dispatch == 0) {
        links.swap(g_links);
        g_kept.clear();
        g_release_due.store(false, std::memory_order_release);
    }
    return links;
}

uint32_t scene_index(uint32_t scene) {
    for (uint32_t i = 0; scene && i < KILN_AUDIO_SCENES; ++i)
        if (g_scenes[i].load(std::memory_order_relaxed) == scene) return i;
    return KILN_AUDIO_NO_SCENE;
}

void sound_starting(uint32_t scene, const void* cue, PlayParams* p) {
    if (g_count.load(std::memory_order_acquire) == 0 || !cue || !p) return;
    KilnAudioGameSound s{};
    s.size = sizeof s;
    if (!read_start(cue, p, &s)) return;
    s.scene = scene_index(scene);
    const Notes& n = notes();
    if (n.starting) {
        s.entity = n.start.entity;
        s.attached = n.start.attached;
        if (n.start.animation) s.flags |= KILN_AUDIO_GAME_SOUND_ANIMATION;
    }
    std::vector<std::shared_ptr<Listener>> listening;
    {
        std::lock_guard lk(g_mu);
        sweep_locked();  // owners revoked since the last look end before anything is called
        if (g_listening.empty()) return;
        listening = g_listening;
        for (const auto& l : listening) l->calls.fetch_add(1, std::memory_order_acq_rel);
    }
    g_heard.fetch_add(1, std::memory_order_relaxed);
    if (s.entity) g_named.fetch_add(1, std::memory_order_relaxed);
    if (s.flags & KILN_AUDIO_GAME_SOUND_ANIMATION) g_animated.fetch_add(1, std::memory_order_relaxed);
    const uint32_t main = g_main_thread.load(std::memory_order_relaxed);
    if (main && GetCurrentThreadId() != main) g_elsewhere.fetch_add(1, std::memory_order_relaxed);
    const float asked = s.volume;
    ++t_dispatch;
    for (const auto& l : listening) {
        KilnAudioGameSound seen = s;  // only the volume is the subscriber's to write
        if (l->active.load(std::memory_order_acquire)) {
            if (!call_listener(l->fn, &seen, l->user)) {
                KA_W("audio: game-sound subscriber %llu (owner %llu) faulted: removed",
                     static_cast<unsigned long long>(l->handle), static_cast<unsigned long long>(l->owner));
                std::lock_guard lk(g_mu);
                remove_locked(l);
            } else if (std::isfinite(seen.volume)) {
                s.volume = seen.volume;
            }
        }
        l->calls.fetch_sub(1, std::memory_order_acq_rel);
    }
    --t_dispatch;
    // never louder than the game's own range (0..1, or what it asked for itself)
    if (s.volume != asked) write_volume(p, std::clamp(s.volume, 0.0f, std::max(1.0f, asked)));
}

// ---- the links ----
void on_events_before(gf::audio::clipEvents::BeforeEvent&) { events_enter(); }
void on_events_after(const gf::audio::clipEvents::AfterEvent&) { events_leave(); }

void on_at_before(gf::audio::fxSoundAt::BeforeEvent& ev) {
    uint32_t source = 0;
    if (ev.params) g_read(reinterpret_cast<uintptr_t>(ev.params), &source, sizeof source);
    play_enter(source, 0);
}
void on_at_after(const gf::audio::fxSoundAt::AfterEvent&) { play_leave(); }

void on_attached_before(gf::audio::fxSoundAttached::BeforeEvent& ev) {
    uint32_t attached = 0;
    if (ev.attach) g_read(reinterpret_cast<uintptr_t>(ev.attach), &attached, sizeof attached);
    play_enter(ev.source, attached);
}
void on_attached_after(const gf::audio::fxSoundAttached::AfterEvent&) { play_leave(); }

void on_fx_before(gf::vfx::fxStart::BeforeEvent& ev) {
    const auto at = reinterpret_cast<uintptr_t>(ev.entry);
    uint8_t cue[16] = {};
    int64_t started = 0;
    if (!at || !g_read(at + static_cast<uintptr_t>(g_cue_at), cue, sizeof cue) ||
        !g_read(at + static_cast<uintptr_t>(g_started_at), &started, sizeof started)) {
        notes().starting = false;
        return;
    }
    fx_enter(ev.entry, cue, started);
}
void on_fx_after(const gf::vfx::fxStart::AfterEvent&) { fx_leave(); }

void on_start_before(gf::audio::soundStart::BeforeEvent& ev) {
    sound_starting(ev.scene, ev.guid, static_cast<PlayParams*>(ev.params));
}

// Under g_mu. false: a link did not take; `undo` holds those that did, for the caller to drop outside g_mu.
bool install_locked(std::vector<gf::Subscription>* undo) {
    if (!g_links.empty()) return true;
    g_install.fetch_add(1, std::memory_order_acq_rel);
    const auto keep = [](gf::Subscription link) {
        if (!link.ok()) return false;
        g_links.push_back(std::move(link));
        return true;
    };
    const bool ok =
        keep(gf::audio::clipEvents::before(g_owner, &on_events_before, 0, 0, "audio/NotifierEvents")) &&
        keep(gf::audio::clipEvents::after(g_owner, &on_events_after, 0, 0, "audio/NotifierEvents")) &&
        keep(gf::audio::fxSoundAt::before(g_owner, &on_at_before, 0, 0, "audio/FxSoundAt")) &&
        keep(gf::audio::fxSoundAt::after(g_owner, &on_at_after, 0, 0, "audio/FxSoundAt")) &&
        keep(gf::audio::fxSoundAttached::before(g_owner, &on_attached_before, 0, 0, "audio/FxSoundAttached")) &&
        keep(gf::audio::fxSoundAttached::after(g_owner, &on_attached_after, 0, 0, "audio/FxSoundAttached")) &&
        keep(gf::vfx::fxStart::before(g_owner, &on_fx_before, 0, 0, "audio/FxStart")) &&
        keep(gf::vfx::fxStart::after(g_owner, &on_fx_after, 0, 0, "audio/FxStart")) &&
        keep(gf::audio::soundStart::before(g_owner, &on_start_before, 0, 0, "audio/GameSound"));
    if (!ok) undo->swap(g_links);
    return ok;
}

}  // namespace

// game_init (game.cpp): whether this build has the sites and offsets (feature audio.game_sounds).
bool game_sounds_init() {
    const auto cst = [](const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; };
    g_ok = g_api->feature(KilnStr{"audio.game_sounds", sizeof("audio.game_sounds") - 1}) &&
           gf::audio::soundStart::is_resolved() && gf::audio::fxSoundAt::is_resolved() &&
           gf::audio::fxSoundAttached::is_resolved() && gf::audio::clipEvents::is_resolved() &&
           gf::vfx::fxStart::is_resolved() && cst("audio/fx.guid", &g_cue_at) && cst("audio/fx.start_time", &g_started_at);
    if (!g_ok) KA_I("audio: the game's sound sites were not found on this build (feature audio.game_sounds): no game-sound events");
    return g_ok;
}

KilnResult game_sound_subscribe(KilnOwner owner, KilnAudioGameSoundFn fn, void* user, KilnHandle* out) {
    if (!fn && !out) return g_ok ? KILN_OK : KILN_ERR_UNAVAILABLE;  // only asks: nothing subscribed, nothing hooked
    if (out) *out = 0;
    if (!fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ok) return KILN_ERR_UNAVAILABLE;
    std::vector<gf::Subscription> undo;  // dropped after g_mu (declared first: destroyed last)
    std::lock_guard lk(g_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    const bool fresh = g_links.empty();
    if (!install_locked(&undo)) {
        KA_W("audio: hooking the game's sound calls failed: no game-sound events");
        return KILN_ERR_UNAVAILABLE;
    }
    if (fresh) KA_I("audio: the game's sounds are reported (a subscriber)");
    auto l = std::make_shared<Listener>();
    l->handle = ++g_next;
    l->owner = owner;
    l->fn = fn;
    l->user = user;
    g_listening.push_back(l);
    g_count.store(static_cast<uint32_t>(g_listening.size()), std::memory_order_release);
    g_release_due.store(false, std::memory_order_release);
    *out = l->handle;
    return KILN_OK;
}

KilnResult game_sound_unsubscribe(KilnHandle h) {
    std::shared_ptr<Listener> l;
    std::vector<gf::Subscription> links;
    {
        std::lock_guard lk(g_mu);
        const auto it = std::find_if(g_listening.begin(), g_listening.end(), [&](const auto& x) { return x->handle == h; });
        if (it == g_listening.end()) return KILN_ERR_NOT_FOUND;
        l = *it;
        remove_locked(l);
        links = release_locked();
    }
    links.clear();
    // a call in flight ends first (never waited for from inside a dispatch: that would be itself)
    if (t_dispatch == 0)
        while (l->calls.load(std::memory_order_acquire) != 0) std::this_thread::yield();
    return KILN_OK;
}

// audio.cpp's drain (outside its g_mu): ends revoked owners' subscriptions and takes the links out when nobody is left.
void game_sounds_sweep() {
    if (!g_release_due.load(std::memory_order_acquire) && kiln::retire::epoch() == g_swept.load(std::memory_order_relaxed))
        return;
    std::vector<gf::Subscription> links;
    {
        std::lock_guard lk(g_mu);
        sweep_locked();
        links = release_locked();
        if (!g_listening.empty() || g_links.empty()) g_release_due.store(false, std::memory_order_release);
    }
    if (!links.empty()) KA_I("audio: the game's sounds are no longer reported (no subscriber)");
}

// status_json's "gameSounds" part
GameSoundStats game_sounds_status() {
    std::lock_guard lk(g_mu);
    return {g_ok,
            !g_links.empty(),
            static_cast<uint32_t>(g_listening.size()),
            g_heard.load(std::memory_order_relaxed),
            g_named.load(std::memory_order_relaxed),
            g_animated.load(std::memory_order_relaxed),
            g_elsewhere.load(std::memory_order_relaxed)};
}

}  // namespace kau
