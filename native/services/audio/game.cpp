// SPDX-License-Identifier: MIT
// gate: binder localAudio (Keen's sound system, scenes and voice-over manager: kiln.audio plays for the client-owned
// kind localAudio, schema/registry/localAudio.json; sound replacement is an asset layer, G12; DESIGN 8.1 G15)
// kiln.audio, the game layer: symbols from sigdb/symbols/client.d/audio.json, three raw kiln.hooks links and SEH-guarded calls
// into Keen's sound system (docs/re/audio.md section 3).
//  - SoundScenesInit (post): runs once at start-up from the client state machine with (scene table, SoundSystem*,
//    reverb id); after it the table holds the u32 scene ids [7] and listener ids [7] (keen::SoundSceneType order).
//  - SoundStart (probe, pass-through): counts the game's own calls per thread (the one-thread rule: all sound calls
//    on the main thread), and learns the SoundSystem pointer should the boot hook have missed it. Kiln's own calls go
//    past it (call_downstream) and are not counted. It counts for a window (audio.h kProbeWindowMs from the game's
//    first sound, the 30 s summary's), then unsubscribes so later sounds take no probe; KILN_AUDIO_PROBE=0 turns it
//    off, any other value keeps it all session.
//  - VoiceoverUpdate (pre + post): the voice-over manager's per-frame update (main thread, in game). Kiln runs its
//    voice-over and narration requests right before it, with the manager the game passes (never a stored pointer),
//    and reads the result right after.
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>

#include "audio.h"
#include "game_functions/audio.g.h"
#include "game_functions/world.g.h"

namespace kau {
namespace gf = kiln::gate::functions;

VoLayout VL;
Have H;
std::atomic<uintptr_t> g_sys{0};
std::atomic<uint32_t> g_scenes[KILN_AUDIO_SCENES];
std::atomic<uint32_t> g_listeners[KILN_AUDIO_SCENES];
std::atomic<bool> g_scenes_ok{false};
std::atomic<uint32_t> g_main_thread{0};
ProbeThread g_probe_threads[kProbeThreads];
std::atomic<uint64_t> g_probe_calls{0}, g_probe_off_main{0};
std::atomic<uint64_t> g_probe_first_ms{0};

namespace {

// Where an instance keeps its voices' ids: the main one and two more (the pad's), as SoundSetPosition reads them.
int64_t g_voice_at[3] = {-1, -1, -1};

struct HaveFns {
    bool vo_request = false;
    bool vo_set_position = false;
    bool lore_push = false;
} F;

std::atomic<KilnHandle> g_probe_sub{0};
bool g_probe_keep = false;

void unsub_probe() {
    const KilnHandle h = g_probe_sub.exchange(0, std::memory_order_acq_rel);
    if (h) {
        if (const auto* a = gf::bound(); a && a->unsubscribe) a->unsubscribe(h);
    }
}

struct BoolGuard {
    bool& flag;
    bool prev;
    explicit BoolGuard(bool& f) noexcept : flag(f), prev(f) { flag = true; }
    ~BoolGuard() noexcept { flag = prev; }
    BoolGuard(const BoolGuard&) = delete;
    BoolGuard& operator=(const BoolGuard&) = delete;
};

struct VoOuter {
    bool active = false;
    void* mgr = nullptr;
    uintptr_t caller = 0;
};

thread_local bool t_kiln_sound_start = false;
thread_local VoOuter t_vo_outer{};

bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

// ---- guarded game calls & SEH helpers (no C++ objects with destructors in __try frames) ----
bool seh_start(void* sys, uint32_t scene, const uint8_t* guid, const PlayParams* p, uint32_t* out) {
    // Past Kiln's probe (priority 0) and every link outside it, as the old probe link's continuation: Kiln's own
    // sounds are not counted as the game's, and another mod's SoundStart hook sees the game's calls only.
    auto r = gf::audio::soundStart::call_downstream(g_owner, 0, sys, 0, scene, const_cast<uint8_t*>(guid),
                                                    const_cast<PlayParams*>(p));
    __try {
        *out = r.ok() ? r.value : 0;
        return r.ok();
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_stop(void* sys, uint32_t inst, int64_t fade) {
    return gf::audio::soundStop::call(g_owner, sys, inst, fade).ok();
}
bool seh_volume(void* sys, uint32_t inst, float v, int64_t fade) {
    return gf::audio::soundSetVolume::call(g_owner, sys, inst, v, fade).ok();
}
bool seh_position(void* sys, uint32_t inst, const int64_t* pos) {
    return gf::audio::soundSetPosition::call(g_owner, sys, inst, const_cast<int64_t*>(pos)).ok();
}
// The game keeps one pitch per voice and its setter takes the voice's id, so the instance is looked up first (the same
// lookup SoundSetVolume does). No voice yet: the take still loads.
bool seh_pitch(void* sys, uint32_t inst, float pitch) {
    auto r = gf::audio::instanceLookup::call(g_owner, sys, inst);
    const auto* at = r.ok() ? static_cast<const uint8_t*>(r.value) : nullptr;
    if (!at) return false;
    uint32_t voice[3] = {};
    __try {
        for (int i = 0; i < 3; ++i) std::memcpy(&voice[i], at + g_voice_at[i], sizeof(uint32_t));
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
    bool any = false;
    for (const uint32_t id : voice) any = (id && gf::audio::voiceSetPitch::call(g_owner, sys, id, pitch).ok()) || any;
    return any;
}
bool seh_playing(void* sys, uint32_t inst, bool* out) {
    auto r = gf::audio::soundIsPlaying::call(g_owner, sys, inst);
    __try {
        *out = r.ok() && r.value;
        return r.ok();
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_transform(uintptr_t world, uint32_t e, int64_t out[3]) {
    auto r = gf::world::getEntityTransform::call(g_owner, reinterpret_cast<void*>(world), e);
    const auto* t = r.ok() ? static_cast<const int64_t*>(r.value) : nullptr;
    if (!t) return false;
    __try {
        out[0] = t[0];
        out[1] = t[1];
        out[2] = t[2];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_vo_request(uintptr_t mgr, const uint8_t* guid, uint32_t speaker) {
    return gf::audio::voiceoverRequest::call(g_owner, reinterpret_cast<void*>(mgr), const_cast<uint8_t*>(guid),
                                             speaker, 0)
        .ok();
}
bool seh_vo_position(uintptr_t mgr, const int64_t* pos) {
    return gf::audio::voiceoverSetPosition::call(g_owner, reinterpret_cast<void*>(mgr), const_cast<int64_t*>(pos))
        .ok();
}
bool seh_lore(uintptr_t mgr, const uint8_t* guid, uint32_t name, uint32_t desc) {
    return gf::audio::voiceoverLorePush::call(g_owner, reinterpret_cast<void*>(mgr), const_cast<uint8_t*>(guid),
                                              name, desc, 0)
        .ok();
}
bool seh_read(uintptr_t a, void* out, size_t n) {
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(a), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- hooks ----
void on_scenes_init_after(const gf::audio::soundScenesInit::AfterEvent& ev) {
    if (ev.cancelled()) return;
    uint32_t t[2 * KILN_AUDIO_SCENES] = {};
    if (!ev.sceneTable || !seh_read(reinterpret_cast<uintptr_t>(ev.sceneTable), t, sizeof t)) {
        KA_W("audio: SoundScenesInit ran but its table could not be read; sounds stay unavailable");
        return;
    }
    g_sys.store(reinterpret_cast<uintptr_t>(ev.soundSystem), std::memory_order_release);
    for (int i = 0; i < KILN_AUDIO_SCENES; ++i) {
        g_scenes[i].store(t[i], std::memory_order_relaxed);
        g_listeners[i].store(t[KILN_AUDIO_SCENES + i], std::memory_order_relaxed);
    }
    g_scenes_ok.store(ev.soundSystem != nullptr && t[KILN_AUDIO_SCENE_UI] != 0 && t[KILN_AUDIO_SCENE_GAME] != 0,
                      std::memory_order_release);
    on_scenes_captured();
}

void on_sound_start_before(gf::audio::soundStart::BeforeEvent& ev) {
    if (t_kiln_sound_start) return;  // Kiln's own calls are not counted as the game's
    const DWORD tid = GetCurrentThreadId();
    g_probe_calls.fetch_add(1, std::memory_order_relaxed);
    uint64_t first = g_probe_first_ms.load(std::memory_order_relaxed);
    if (first == 0) {
        const uint64_t now = now_ms();
        if (g_probe_first_ms.compare_exchange_strong(first, now, std::memory_order_relaxed)) first = now;
    }
    const uint32_t main = g_main_thread.load(std::memory_order_relaxed);
    if (main && tid != main) g_probe_off_main.fetch_add(1, std::memory_order_relaxed);
    for (auto& slot : g_probe_threads) {
        uint32_t id = slot.id.load(std::memory_order_relaxed);
        if (id == tid) {
            slot.calls.fetch_add(1, std::memory_order_relaxed);
            break;
        }
        if (id == 0) {
            uint32_t expected = 0;
            if (slot.id.compare_exchange_strong(expected, tid, std::memory_order_relaxed) || expected == tid) {
                slot.calls.fetch_add(1, std::memory_order_relaxed);
                if (expected == 0)
                    KA_I("audio: the game calls SoundStart on thread %lu%s (scene %u)", tid,
                         main == 0 ? " (main thread not seen yet)" : tid == main ? " (main thread)" : " (NOT the main thread)",
                         ev.scene);
                break;
            }
        }
    }
    if (ev.soundSystem && !g_sys.load(std::memory_order_relaxed)) {
        uintptr_t none = 0;
        if (g_sys.compare_exchange_strong(none, reinterpret_cast<uintptr_t>(ev.soundSystem)))
            KA_W("audio: sound system 0x%llx learned from a SoundStart call (the boot hook did not run)",
                 static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(ev.soundSystem)));
    }
    // the window is over (and the sound system known): later sounds take no probe (the counters keep the window's)
    if (probe_window_over(g_probe_keep, g_sys.load(std::memory_order_acquire) != 0, first, now_ms())) unsub_probe();
}

void on_vo_update_before(gf::audio::voiceoverUpdate::BeforeEvent& ev) {
    if (t_vo_outer.active || !ev.voManager) return;
    t_vo_outer = VoOuter{true, ev.voManager, ev.caller()};
    on_vo_update_pre(reinterpret_cast<uintptr_t>(ev.voManager));
}

void on_vo_update_after(const gf::audio::voiceoverUpdate::AfterEvent& ev) {
    if (!t_vo_outer.active || t_vo_outer.mgr != ev.voManager || t_vo_outer.caller != ev.caller()) return;
    t_vo_outer = VoOuter{};
    if (!ev.cancelled() && ev.voManager) on_vo_update_post(reinterpret_cast<uintptr_t>(ev.voManager));
}

}  // namespace

void alog(int level, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n <= 0 || !g_api) return;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n < static_cast<int>(sizeof(buf)) ? n : sizeof(buf) - 1)});
}

int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }
double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
uint64_t now_ms() { return GetTickCount64(); }

bool game_init() {
    if (!feat("audio.play")) {
        KA_W("audio: feature audio.play is off on this game build (sigdb client.d/audio.json); kiln.audio unavailable");
        return false;
    }
    if (!gf::audio::soundStart::is_resolved() || !gf::audio::soundStop::is_resolved() ||
        !gf::audio::soundSetVolume::is_resolved() || !gf::audio::soundSetPosition::is_resolved() ||
        !gf::audio::soundIsPlaying::is_resolved() || !gf::audio::soundScenesInit::is_resolved()) {
        KA_W("audio: a sound symbol is missing although audio.play is on; kiln.audio unavailable");
        return false;
    }
    auto scenes_sub = gf::audio::soundScenesInit::after(g_owner, &on_scenes_init_after, 0, 0, "audio/SoundScenesInit");
    if (!scenes_sub) {
        KA_W("audio: could not hook SoundScenesInit; kiln.audio unavailable");
        return false;
    }
    scenes_sub.detach();
    H.play = true;

    const char* probe_env = std::getenv("KILN_AUDIO_PROBE");
    g_probe_keep = probe_env_keep(probe_env);
    if (!probe_env_off(probe_env)) {
        auto probe_sub = gf::audio::soundStart::before(g_owner, &on_sound_start_before, 0, 0, "audio/SoundStart");
        if (probe_sub) {
            g_probe_sub.store(probe_sub.release(), std::memory_order_release);
            H.probe = true;
        } else {
            KA_W("audio: SoundStart probe not installed (the game's thread statistics stay empty)");
        }
    }

    if (gf::world::getEntityTransform::is_resolved()) {
        H.transform = true;
    } else {
        KA_W("audio: GetEntityTransform missing: PlayOn (follow an entity) plays at the start position only");
    }

    // set_pitch: the game's per-voice pitch setter, which its own code never calls.
    H.pitch = feat("audio.pitch") && gf::audio::voiceSetPitch::is_resolved() && gf::audio::instanceLookup::is_resolved() &&
              cst("audio/inst.voice", &g_voice_at[0]) && cst("audio/inst.voice2", &g_voice_at[1]) &&
              cst("audio/inst.voice3", &g_voice_at[2]);
    if (!H.pitch) KA_W("audio: feature audio.pitch is off: Sound.SetPitch unavailable");

    // Voice-over manager (dialogue channel) and the lore queue (narration).
    const bool vo = feat("audio.voiceover") && gf::audio::voiceoverRequest::is_resolved() &&
                    gf::audio::voiceoverSetPosition::is_resolved() && gf::audio::voiceoverUpdate::is_resolved() &&
                    cst("audio/vo.sys", &VL.sys) && cst("audio/vo.scene", &VL.scene) &&
                    cst("audio/vo.position", &VL.position) && cst("audio/vo.pending", &VL.pending) &&
                    cst("audio/vo.speaker", &VL.speaker) && cst("audio/vo.instance", &VL.instance) &&
                    cst("audio/vo.playing", &VL.playing) && cst("audio/vo.start", &VL.start) &&
                    cst("audio/vo.language", &VL.language) && cst("audio/vo.volume", &VL.volume);
    const bool lore = vo && feat("audio.narration") && gf::audio::voiceoverLorePush::is_resolved() &&
                      cst("audio/vo.lore_count", &VL.lore_count) && cst("audio/vo.lore_mode", &VL.lore_mode) &&
                      cst("audio/vo.lore_stride", &VL.lore_stride) && cst("audio/vo.lore_max", &VL.lore_max) &&
                      cst("audio/vo.lore_scene", &VL.lore_scene) &&
                      cst("audio/vo.lore_head_playing", &VL.lore_head_playing) &&
                      cst("audio/vo.lore_head_instance", &VL.lore_head_instance);
    if (vo) {
        F.vo_request = true;
        F.vo_set_position = true;
        if (lore) F.lore_push = true;
        // Subscribe after before before so an in-flight call can never leave t_vo_outer unmatched
        // (and failure rollback unsubscribes before before after).
        auto vo_after = gf::audio::voiceoverUpdate::after(g_owner, &on_vo_update_after, 0, 0, "audio/VoiceoverUpdate");
        auto vo_before =
            vo_after ? gf::audio::voiceoverUpdate::before(g_owner, &on_vo_update_before, 0, 0, "audio/VoiceoverUpdate")
                     : gf::Subscription{};
        if (vo_after && vo_before) {
            vo_after.detach();
            vo_before.detach();
            H.voiceover = true;
            H.narration = lore && VL.lore_stride > 0 && VL.lore_max > 0 && VL.lore_count > VL.lore_max * VL.lore_stride;
        } else {
            F.vo_request = false;
            F.vo_set_position = false;
            F.lore_push = false;
            KA_W("audio: could not hook VoiceoverUpdate: voice-over and narration unavailable");
        }
    } else {
        KA_W("audio: feature audio.voiceover is off: Voiceover.Play / Narrate unavailable");
    }
    if (H.voiceover && !H.narration) KA_W("audio: feature audio.narration is off: Voiceover.Narrate unavailable");
    vibration_init();  // the game's vibration sounds (kiln#251): hooked only while someone listens
    game_sounds_init();  // the game's own sound starts: hooked only while someone listens
    return true;
}

bool g_sound_start(uint32_t scene_id, const uint8_t guid[16], const PlayParams* p, uint32_t* out) {
    const uintptr_t sys = g_sys.load(std::memory_order_acquire);
    if (!sys) return false;
    BoolGuard guard(t_kiln_sound_start);
    return seh_start(reinterpret_cast<void*>(sys), scene_id, guid, p, out);
}
bool g_sound_stop(uint32_t instance, int64_t fade_ns) {
    const uintptr_t sys = g_sys.load(std::memory_order_acquire);
    return sys && instance && seh_stop(reinterpret_cast<void*>(sys), instance, fade_ns);
}
bool g_sound_set_volume(uint32_t instance, float volume, int64_t fade_ns) {
    const uintptr_t sys = g_sys.load(std::memory_order_acquire);
    return sys && instance && seh_volume(reinterpret_cast<void*>(sys), instance, volume, fade_ns);
}
bool g_sound_set_position(uint32_t instance, const int64_t pos[3]) {
    const uintptr_t sys = g_sys.load(std::memory_order_acquire);
    return sys && instance && seh_position(reinterpret_cast<void*>(sys), instance, pos);
}
bool g_sound_set_pitch(uint32_t instance, float pitch) {
    const uintptr_t sys = g_sys.load(std::memory_order_acquire);
    return H.pitch && sys && instance && seh_pitch(reinterpret_cast<void*>(sys), instance, pitch);
}
bool g_sound_is_playing(uint32_t instance, bool* out) {
    const uintptr_t sys = g_sys.load(std::memory_order_acquire);
    *out = false;
    return sys && instance && seh_playing(reinterpret_cast<void*>(sys), instance, out);
}
bool g_entity_position(uintptr_t world, KilnEntity entity, KilnVec3* out) {
    if (!H.transform || !world || !entity) return false;
    int64_t p[3];
    if (!seh_transform(world, entity, p)) return false;
    out->x = fixed_to_m(p[0]);
    out->y = fixed_to_m(p[1]);
    out->z = fixed_to_m(p[2]);
    // a sane world position (the map is a few km; anything else is not a transform)
    return std::fabs(out->x) < 1e6 && std::fabs(out->y) < 1e6 && std::fabs(out->z) < 1e6;
}
bool g_vo_request(uintptr_t mgr, const uint8_t guid[16], KilnEntity speaker) {
    return F.vo_request && mgr && seh_vo_request(mgr, guid, speaker);
}
bool g_vo_set_position(uintptr_t mgr, const int64_t pos[3]) {
    return F.vo_set_position && mgr && seh_vo_position(mgr, pos);
}
bool g_lore_push(uintptr_t mgr, const uint8_t guid[16], uint32_t name, uint32_t desc) {
    return F.lore_push && mgr && seh_lore(mgr, guid, name, desc);
}
bool g_read(uintptr_t addr, void* out, size_t n) { return addr && seh_read(addr, out, n); }

}  // namespace kau
