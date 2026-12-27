// SPDX-License-Identifier: MIT
// kiln.audio's own volume fades and the volume read, and the pitch of a playing sound (the real audio.cpp; the game layer
// stubbed, the fade clock injected).
// The game's SoundSetVolume never reads its fade argument (docs/re/audio.md, "SoundSetVolume's fade"), so kiln.audio steps
// set_volume's fade and play's fade_in_ns itself: each drain hands the game the fade's value for the time with a fade of 0.
// What this proves on the host: the values handed to the game (start, every step, the exact end), a set_volume during a
// fade going on from where the fade stood, the fade state dropped when the sound ends, is stopped, its world ends or its
// owner unloads, the same curve at 30, 60 and 144 drains a second and at uneven frames, and volume() reading each point.
// What it cannot prove: what a player hears (the mixer; end-phase lab).
#include <cstdio>
#include <map>
#include <string>
#include <vector>

#include "../audio.cpp"

namespace {
uint64_t g_ms = 1000;        // now_ms
uint64_t g_ns = 5'000'000'000;  // the fade clock
uint64_t test_clock() { return g_ns; }

struct Call {
    uint32_t instance;
    float volume;
    int64_t fade;
    uint64_t at;  // fade clock ns
};
std::vector<Call> g_calls;                    // SoundSetVolume
std::vector<std::pair<uint32_t, int64_t>> g_stops;  // SoundStop
std::map<uint32_t, bool> g_alive;
std::map<uint8_t, float> g_start_volume;      // cue[0] -> PlayParams.volume
struct PitchCall {
    uint32_t instance;
    float pitch;
};
std::vector<PitchCall> g_pitches;  // what reached the sound's voices
bool g_voice_ready = true;         // false: the take still loads, the instance has no voice yet
uint32_t g_next_instance = 0x200001;
}  // namespace

namespace kau {
VoLayout VL;
Have H;
std::atomic<uintptr_t> g_sys{0x1000};
std::atomic<uint32_t> g_scenes[KILN_AUDIO_SCENES];
std::atomic<uint32_t> g_listeners[KILN_AUDIO_SCENES];
std::atomic<bool> g_scenes_ok{true};
std::atomic<uint32_t> g_main_thread{0};
ProbeThread g_probe_threads[kProbeThreads];
std::atomic<uint64_t> g_probe_calls{0}, g_probe_off_main{0};
std::atomic<uint64_t> g_probe_first_ms{0};
void alog(int, const char*, ...) {}
int64_t m_to_fixed(double m) { return static_cast<int64_t>(m * 4294967296.0); }
double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
uint64_t now_ms() { return g_ms; }
bool game_init() { return true; }
bool g_sound_start(uint32_t, const uint8_t guid[16], const PlayParams* p, uint32_t* out) {
    *out = g_next_instance++;
    g_alive[*out] = true;
    g_start_volume[guid[0]] = p->volume;
    return true;
}
bool g_sound_stop(uint32_t inst, int64_t fade) {
    g_stops.emplace_back(inst, fade);
    g_alive.erase(inst);
    return true;
}
bool g_sound_set_volume(uint32_t inst, float v, int64_t fade) {
    g_calls.push_back({inst, v, fade, g_ns});
    return true;
}
extern std::vector<double> g_moved;
bool g_sound_set_position(uint32_t, const int64_t at[3]) {
    g_moved.push_back(double(at[0]) / 4294967296.0);
    return true;
}
bool g_sound_set_pitch(uint32_t inst, float pitch) {
    if (!g_voice_ready) return false;
    g_pitches.push_back({inst, pitch});
    return true;
}
bool g_sound_is_playing(uint32_t inst, bool* out) { return *out = inst && g_alive.count(inst), inst != 0; }
KilnVec3 g_entity_at{};
bool g_entity_there = false;
std::vector<double> g_moved;  // SoundSetPosition's x in metres
bool g_entity_position(uintptr_t, KilnEntity, KilnVec3* out) {
    if (g_entity_there) *out = g_entity_at;
    return g_entity_there;
}
bool g_vo_request(uintptr_t, const uint8_t[16], KilnEntity) { return true; }
bool g_vo_set_position(uintptr_t, const int64_t[3]) { return true; }
bool g_lore_push(uintptr_t, const uint8_t[16], uint32_t, uint32_t) { return true; }
#ifdef KILN_AUDIO_MIXER_TEST
bool g_read(uintptr_t address, void* out, size_t len) {
    std::memcpy(out, reinterpret_cast<const void*>(address), len);
    return true;
}
#else
bool g_read(uintptr_t, void*, size_t) { return false; }
#endif
}  // namespace kau

namespace {
using namespace kau;
int g_pass = 0, g_fail = 0;
void check(bool ok, const std::string& what) {
    if (ok) ++g_pass;
    else ++g_fail, std::printf("FAIL %s\n", what.c_str());
}
bool near(double a, double b, double eps = 1e-5) { return a - b < eps && b - a < eps; }
constexpr KilnOwner kMod = 31, kOther = 32;
constexpr int64_t kMs = 1'000'000;

void reset() {
    g_entries.clear();
    g_live = 0;
    g_music_slot = 0;
    g_calls.clear();
    g_stops.clear();
    g_alive.clear();
    g_start_volume.clear();
    g_pitches.clear();
    g_voice_ready = true;
}
KilnSound play(uint8_t cue, float volume, int64_t fade_in = 0, uint32_t scene = KILN_AUDIO_SCENE_UI, uint32_t flags = 0,
               KilnOwner owner = kMod) {
    KilnAudioPlay p{};
    p.size = sizeof p;
    p.cue[0] = cue;
    p.scene = scene;
    p.flags = flags;
    p.volume = volume;
    p.fade_in_ns = fade_in;
    return api_play(owner, &p);
}
void drain_at(uint64_t ns) {  // one drain (a UI frame) at fade-clock time ns
    g_ns = ns;
    g_ms = ns / kMs;
    on_ui_frame(0, nullptr);
}
std::vector<Call> calls_of(KilnSound h) {
    std::vector<Call> out;
    const uint32_t inst = g_entries[h].instance;
    for (const Call& c : g_calls)
        if (c.instance == inst) out.push_back(c);
    return out;
}
float vol(KilnSound h, KilnResult* rc = nullptr) {
    float v = -1.f;
    const KilnResult r = api_volume(h, &v);
    if (rc) *rc = r;
    return r == KILN_OK ? v : -1.f;
}
// The linear fade: from `from` at `start` to `to` over `len`.
double ramp(double from, double to, uint64_t start, int64_t len, uint64_t at) {
    if (at <= start) return from;
    if (at - start >= static_cast<uint64_t>(len)) return to;
    return from + (to - from) * static_cast<double>(at - start) / static_cast<double>(len);
}

// A fade-in at play: silent at the start, then the drains' values on the line, the target exactly at the end and no call
// after it.
void fade_in_at_play() {
    reset();
    const uint64_t t0 = 10'000'000'000;
    g_ns = t0;
    const KilnSound h = play(1, 0.8f, 1000 * kMs);
    check(vol(h) == 0.f, "a pending sound with a fade-in reads 0 (it starts silent)");
    drain_at(t0);  // starts it
    check(api_state(h) == KILN_SOUND_PLAYING, "the sound starts");
    check(g_start_volume[1] == 0.f, "SoundStart gets volume 0 with a fade-in");
    check(g_calls.empty(), "nothing else is handed to the game at the start");
    drain_at(t0 + 250 * kMs);
    drain_at(t0 + 500 * kMs);
    check(near(vol(h), 0.4), "half way: volume() reads 0.4 (got " + std::to_string(vol(h)) + ")");
    drain_at(t0 + 999 * kMs);
    drain_at(t0 + 1000 * kMs);
    drain_at(t0 + 1500 * kMs);
    drain_at(t0 + 2000 * kMs);
    const auto c = calls_of(h);
    check(c.size() == 4, "one call per drain that moved it, then none (got " + std::to_string(c.size()) + ")");
    bool on_line = true, no_game_fade = true;
    for (const Call& x : c) {
        on_line &= near(x.volume, ramp(0, 0.8, t0, 1000 * kMs, x.at));
        no_game_fade &= x.fade == 0;
    }
    check(on_line, "every value handed to the game is on the 0 -> 0.8 line for its time");
    check(no_game_fade, "the game is handed a fade of 0 (its own fade argument is ignored anyway)");
    check(!c.empty() && c.back().volume == 0.8f && c.back().at == t0 + 1000 * kMs, "the fade ends on the target exactly");
    check(vol(h) == 0.8f && g_entries[h].fade_ns == 0, "after the fade: volume() reads the target and no fade runs");
    check((g_entries[h].info_flags & KILN_AUDIO_INFO_FADE_IN) != 0, "info still says it faded in");
}

// set_volume with a fade on a playing sound, read back at once and at each point; without a fade: at once.
void set_volume_fades() {
    reset();
    const uint64_t t0 = 20'000'000'000;
    g_ns = t0;
    const KilnSound h = play(2, 1.f);
    drain_at(t0);
    check(g_start_volume[2] == 1.f && vol(h) == 1.f, "a sound without a fade-in starts at its volume and reads it");
    g_ns = t0 + 100 * kMs;
    check(api_set_volume(h, 0.2f, 2000 * kMs) == KILN_OK, "set_volume with a 2 s fade");
    check(vol(h) == 1.f, "read at once: the fade's start (the volume it stood at)");
    drain_at(t0 + 1100 * kMs);
    check(near(vol(h), 0.6), "half way through the fade: 0.6 (got " + std::to_string(vol(h)) + ")");
    check(!calls_of(h).empty() && near(calls_of(h).back().volume, 0.6), "and the game has 0.6");
    drain_at(t0 + 2100 * kMs);
    check(calls_of(h).back().volume == 0.2f && vol(h) == 0.2f, "the end: 0.2 exactly");
    const size_t n = calls_of(h).size();
    drain_at(t0 + 3000 * kMs);
    check(calls_of(h).size() == n, "no call once the fade is over");
    g_ns = t0 + 3100 * kMs;
    api_set_volume(h, 0.7f, 0);
    check(vol(h) == 0.7f, "set_volume without a fade reads the new volume at once");
    drain_at(t0 + 3110 * kMs);
    check(calls_of(h).back().volume == 0.7f && calls_of(h).back().fade == 0, "and the next drain hands it to the game");
    api_set_volume(h, 0.7f, 500 * kMs);
    drain_at(t0 + 3200 * kMs);
    check(calls_of(h).size() == n + 1, "the same volume again (with a fade) moves nothing and calls nothing");
    check(api_set_volume(h, NAN, 0) == KILN_ERR_INVALID_ARGUMENT, "a volume that is not finite is refused");
    api_set_volume(h, 3.f, 0);
    check(vol(h) == 1.f, "a volume over 1 is clamped to 1");
}

// A new set_volume during a fade starts from the fade's current point.
void set_volume_mid_fade() {
    reset();
    const uint64_t t0 = 30'000'000'000;
    g_ns = t0;
    const KilnSound h = play(3, 1.f);
    drain_at(t0);
    api_set_volume(h, 0.f, 1000 * kMs);  // 1 -> 0 over 1 s
    drain_at(t0 + 500 * kMs);           // at 0.5
    g_ns = t0 + 500 * kMs;
    api_set_volume(h, 1.f, 1000 * kMs);  // back up from 0.5
    check(near(vol(h), 0.5), "the new fade starts where the old one stood (0.5)");
    drain_at(t0 + 1000 * kMs);
    check(near(vol(h), 0.75) && near(calls_of(h).back().volume, 0.75), "half way back: 0.75, not the old fade's 0.0");
    drain_at(t0 + 1500 * kMs);
    check(calls_of(h).back().volume == 1.f, "and it ends at the new target");
    // set during a fade-in: cut where the fade-in stood
    const KilnSound m = play(4, 1.f, 1000 * kMs);
    drain_at(t0 + 2000 * kMs);  // starts at 0
    drain_at(t0 + 2250 * kMs);  // 0.25
    g_ns = t0 + 2250 * kMs;
    api_set_volume(m, 0.25f, 0);  // hold here
    drain_at(t0 + 2500 * kMs);
    drain_at(t0 + 3500 * kMs);
    check(vol(m) == 0.25f && calls_of(m).back().volume == 0.25f, "a set_volume without a fade during a fade-in holds it there");
    // set on a pending sound: where it starts (or fades in to)
    const KilnSound p = play(5, 1.f, 1000 * kMs);
    api_set_volume(p, 0.5f, 400 * kMs);
    check(vol(p) == 0.f, "a pending sound with a fade-in still reads 0 after a set");
    drain_at(t0 + 4000 * kMs);
    drain_at(t0 + 5000 * kMs);
    check(calls_of(p).back().volume == 0.5f, "its fade-in goes to the volume set while it was pending");
    const KilnSound q = play(6, 1.f);
    api_set_volume(q, 0.3f, 400 * kMs);
    check(vol(q) == 0.3f, "a pending sound reads the volume it will start at");
    drain_at(t0 + 5100 * kMs);
    check(g_start_volume[6] == 0.3f && calls_of(q).empty(), "and starts at it, nothing to fade from");
}

// A sound that ends, is stopped, loses its world or its owner mid-fade: its fade state goes, the game gets no more steps,
// the stop keeps the game's own fade, and volume() reads nothing.
void ends_mid_fade() {
    reset();
    const uint64_t t0 = 40'000'000'000;
    g_ns = t0;
    const KilnSound a = play(10, 1.f, 2000 * kMs);                                    // ends by itself
    const KilnSound b = play(11, 1.f, 2000 * kMs);                                    // stopped
    const KilnSound c = play(12, 1.f, 2000 * kMs, KILN_AUDIO_SCENE_GAME, KILN_AUDIO_AT);  // its world ends
    const KilnSound d = play(13, 1.f, 2000 * kMs, KILN_AUDIO_SCENE_UI, 0, kOther);   // its owner unloads
    const KilnSound e = play(14, 1.f, 2000 * kMs);                                    // goes on
    drain_at(t0);
    drain_at(t0 + 500 * kMs);
    g_alive.erase(g_entries[a].instance);  // the one-shot ran out
    g_ns = t0 + 600 * kMs;
    api_stop(b, 80 * kMs);
    KilnResult rc = KILN_OK;
    vol(b, &rc);
    check(rc == KILN_ERR_NOT_FOUND, "a stop asked for: volume() reads nothing at once");
    KilnWorldEvent w{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, 0x1000};
    on_world(&w, nullptr);
    owner_retiring(kOther, nullptr);
    vol(d, &rc);
    check(rc == KILN_ERR_NOT_FOUND, "an unloading owner's sound reads nothing at once (a late call from the mod)");
    std::map<KilnSound, size_t> before;
    for (KilnSound h : {a, b, c, d, e}) before[h] = calls_of(h).size();
    drain_at(t0 + 700 * kMs);
    for (KilnSound h : {a, b, c, d}) {
        check(final_state(g_entries[h].state), "#" + std::to_string(h) + " has ended");
        check(g_entries[h].fade_ns == 0, "#" + std::to_string(h) + " dropped its fade");
        check(calls_of(h).size() == before[h], "#" + std::to_string(h) + " got no step in the drain that ended it");
        vol(h, &rc);
        check(rc == KILN_ERR_NOT_FOUND, "#" + std::to_string(h) + " reads nothing once ended");
    }
    bool b_fade = false, d_fade = false;
    for (const auto& [inst, fade] : g_stops) {
        b_fade |= inst == g_entries[b].instance && fade == 80 * kMs;
        d_fade |= inst == g_entries[d].instance && fade == 50 * kMs;
    }
    check(b_fade, "the stop keeps its own fade (the game's SoundStop)");
    check(d_fade, "the unloading owner's sound stops with the 50 ms unload fade");
    check(g_entries[c].reason == KILN_AUDIO_END_WORLD_ENDED, "the world sound ended with its world");
    drain_at(t0 + 3000 * kMs);
    for (KilnSound h : {a, b, c, d}) check(calls_of(h).size() == before[h], "#" + std::to_string(h) + " is never stepped again");
    check(calls_of(e).back().volume == 1.f && api_state(e) == KILN_SOUND_PLAYING, "the other sound finished its fade-in");
    // replaced in the music slot mid-fade
    const KilnSound m1 = play(15, 1.f, 1000 * kMs, KILN_AUDIO_SCENE_MUSIC, KILN_AUDIO_MUSIC_SLOT);
    drain_at(t0 + 4000 * kMs);
    drain_at(t0 + 4200 * kMs);
    const KilnSound m2 = play(16, 1.f, 1000 * kMs, KILN_AUDIO_SCENE_MUSIC, KILN_AUDIO_MUSIC_SLOT);
    drain_at(t0 + 4300 * kMs);
    const size_t n1 = calls_of(m1).size();
    drain_at(t0 + 4600 * kMs);
    check(g_entries[m1].reason == KILN_AUDIO_END_REPLACED && g_entries[m1].fade_ns == 0 && calls_of(m1).size() == n1,
          "a track replaced in the music slot mid-fade drops its fade");
    check(near(vol(m2), 0.3), "the new track fades in (0.3 at 300 ms)");
}

// The same fade drained at 30, 60 and 144 frames a second and at uneven frames: every value is on the line for its time,
// so the curve does not depend on the frame rate; only how many steps there are does.
size_t run_at(const std::vector<uint64_t>& frames_ns, bool* on_line, float* mid) {
    reset();
    const uint64_t t0 = 50'000'000'000;
    g_ns = t0;
    const KilnSound h = play(20, 0.9f);
    drain_at(t0);
    g_ns = t0 + 10 * kMs;
    api_set_volume(h, 0.1f, 1500 * kMs);
    *on_line = true;
    for (uint64_t f : frames_ns) {
        drain_at(t0 + 10 * kMs + f);
        if (f == 750 * kMs) *mid = vol(h);
    }
    const auto c = calls_of(h);
    for (const Call& x : c) *on_line &= near(x.volume, ramp(0.9, 0.1, t0 + 10 * kMs, 1500 * kMs, x.at));
    *on_line &= !c.empty() && c.back().volume == 0.1f;
    return c.size();
}
void frame_rate_independent() {
    std::vector<size_t> steps;
    std::vector<float> mids;
    for (double hz : {30.0, 60.0, 144.0}) {
        std::vector<uint64_t> f;
        for (double t = 0; t <= 2.0; t += 1.0 / hz) f.push_back(static_cast<uint64_t>(t * 1e9));
        f.push_back(750 * kMs);
        std::sort(f.begin(), f.end());
        bool ok = false;
        float mid = -1;
        steps.push_back(run_at(f, &ok, &mid));
        mids.push_back(mid);
        check(ok, "at " + std::to_string(static_cast<int>(hz)) + " drains a second every value is on the line");
    }
    std::vector<uint64_t> uneven;  // hitches: 5, 40, 3, 90, 16 ms ... and a 400 ms stall
    uint64_t t = 0;
    const uint64_t gaps[] = {5, 40, 3, 90, 16, 400, 7, 33};
    for (int i = 0; t < 2000 * kMs; ++i) uneven.push_back(t += gaps[i % 8] * kMs);
    uneven.push_back(750 * kMs);
    std::sort(uneven.begin(), uneven.end());
    bool ok = false;
    float mid = -1;
    steps.push_back(run_at(uneven, &ok, &mid));
    mids.push_back(mid);
    check(ok, "at uneven frames (stalls included) every value is on the line");
    bool same_mid = true;
    for (float m : mids) same_mid &= near(m, 0.5);
    check(same_mid, "the read half way through is 0.5 at every frame rate");
    check(steps[0] < steps[1] && steps[1] < steps[2], "more drains a second give more (smaller) steps, not another curve");
}

void reads() {
    reset();
    g_ns = 60'000'000'000;
    KilnResult rc = KILN_OK;
    vol(0, &rc);
    check(rc == KILN_ERR_NOT_FOUND, "handle 0 reads nothing");
    vol(999999, &rc);
    check(rc == KILN_ERR_NOT_FOUND, "an unknown handle reads nothing");
    const KilnSound h = play(30, 0.6f);
    check(api_volume(h, nullptr) == KILN_ERR_INVALID_ARGUMENT, "out NULL is refused");
    H.voiceover = true;
    H.narration = true;
    KilnWorldEvent w{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 7, 0x1000};
    on_world(&w, nullptr);
    const uint8_t line[16] = {0x40};
    const KilnSound vo = api_voiceover_play(kMod, line, 0, nullptr);
    check(vo != 0, "a voice-over line is queued");
    vol(vo, &rc);
    check(rc == KILN_ERR_UNAVAILABLE, "a voice-over line has no volume of its own (the player's setting)");
    check(api_set_volume(vo, 0.5f, 0) == KILN_ERR_UNAVAILABLE, "and set_volume refuses it, as before");
    check(kTable.volume == &api_volume && kTable.header.size == sizeof(KilnAudioApi) && offsetof(KilnAudioApi, volume) == 120,
          "the table carries volume, appended after unsubscribe_vibration");
}

// ---- pitch (since 0.2.0-dev.33.28): the playback speed of a playing sound, stepped like the volume ----
std::vector<float> pitches_of(KilnSound h) {
    std::vector<float> out;
    const uint32_t inst = g_entries[h].instance;
    for (const PitchCall& c : g_pitches)
        if (c.instance == inst) out.push_back(c.pitch);
    return out;
}
float pit(KilnSound h, KilnResult* rc = nullptr) {
    float v = -1.f;
    const KilnResult r = api_pitch(h, &v);
    if (rc) *rc = r;
    return r == KILN_OK ? v : -1.f;
}

void pitch_set_and_fade() {
    reset();
    H.pitch = true;
    const uint64_t t0 = 70'000'000'000;
    g_ns = t0;
    const KilnSound h = play(50, 1.f);
    drain_at(t0);
    check(pitches_of(h).empty() && pit(h) == 0.f,
          "no pitch was set: nothing is handed to the game and pitch() reads 0 (the cue's own)");
    check(api_set_pitch(h, 1.5f, 0) == KILN_OK && pit(h) == 1.5f, "set_pitch without a fade reads at once");
    drain_at(t0 + 16 * kMs);
    drain_at(t0 + 32 * kMs);
    check(pitches_of(h) == std::vector<float>{1.5f, 1.5f},
          "every drain hands the game the pitch (a loop's next take starts at the cue's own)");

    g_ns = t0 + 40 * kMs;
    api_set_pitch(h, 0.5f, 1000 * kMs);
    drain_at(t0 + 540 * kMs);
    check(near(pit(h), 1.0) && near(pitches_of(h).back(), 1.0), "half way from 1.5 to 0.5 is 1.0, read and handed over");
    drain_at(t0 + 2000 * kMs);
    check(pit(h) == 0.5f && pitches_of(h).back() == 0.5f, "the fade ends on the target exactly");

    g_ns = t0 + 2000 * kMs;
    api_set_pitch(h, 1.5f, 1000 * kMs);  // 0.5 -> 1.5
    g_ns = t0 + 2500 * kMs;
    api_set_pitch(h, 2.f, 1000 * kMs);  // cut at 1.0, on to 2
    drain_at(t0 + 3000 * kMs);
    check(near(pit(h), 1.5), "a set during a fade goes on from where the fade stood");
}

void pitch_first_fade_and_pending() {
    reset();
    H.pitch = true;
    uint64_t t0 = 80'000'000'000;
    g_ns = t0;
    const KilnSound h = play(51, 1.f);
    drain_at(t0);
    g_ns = t0 + 10 * kMs;
    api_set_pitch(h, 2.f, 1000 * kMs);
    drain_at(t0 + 510 * kMs);
    check(near(pit(h), 1.5), "the first fade of a sound starts from 1, the pitch as recorded");

    reset();
    t0 = 90'000'000'000;
    g_ns = t0;
    g_voice_ready = false;
    const KilnSound p = play(52, 1.f);
    check(api_set_pitch(p, 1.25f, 500 * kMs) == KILN_OK && pit(p) == 1.25f,
          "a pending sound starts at the pitch set (nothing to fade from)");
    drain_at(t0);  // started; the take still loads, so no voice yet
    check(g_pitches.empty(), "no voice yet: nothing reaches the game");
    g_voice_ready = true;
    drain_at(t0 + 16 * kMs);
    check(pitches_of(p) == std::vector<float>{1.25f}, "the drain after the voice started hands it the pitch");
}

// A relayed loop on a creature this client doesn't have yet (just spawned): it plays where the creature was and follows it
// once it is there.
void follows_an_entity_that_comes_later() {
    reset();
    const uint64_t t0 = 110'000'000'000;
    KilnWorldEvent w{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 11, 0x1000};
    on_world(&w, nullptr);
    const auto step = [&](uint64_t ns) {
        g_ns = ns;
        g_ms = ns / kMs;
        drain(true, 0x1000);
    };
    const auto on = [&](uint8_t cue) {
        KilnAudioPlay p{};
        p.size = sizeof p;
        p.cue[0] = cue;
        p.scene = KILN_AUDIO_SCENE_GAME;
        p.flags = KILN_AUDIO_FOLLOW | KILN_AUDIO_AT | KILN_AUDIO_VERIFY;
        p.entity = 0x500;
        p.position = {100, 0, 0};
        p.verify_radius = 10;
        p.volume = 1.f;
        return api_play(kMod, &p);
    };
    g_entity_there = false;
    g_moved.clear();
    const KilnSound h = on(60);
    KilnAudioPlay edge{};
    edge.size = sizeof edge;
    edge.flags = KILN_AUDIO_AT;
    edge.cue[0] = 62;
    edge.position = {0, 0x1p31, 0};
    check(!api_play(kMod, &edge), "play refuses a finite position outside signed 32.32");
    edge.position = {0, 0, -0x1p31 - 1};
    check(api_set_position(h, &edge.position) == KILN_ERR_INVALID_ARGUMENT, "an invalid move leaves follow intact");
    step(t0);
    check(api_state(h) == KILN_SOUND_PLAYING && !g_entries[h].following, "it starts at the place sent");
    g_entity_there = true;
    g_entity_at = {150, 0, 0};
    step(t0 + 16 * kMs);
    check(!g_entries[h].following && g_moved.empty(), "an entity of that id far away is not followed");
    g_entity_at = {104, 0, 0};
    step(t0 + 32 * kMs);
    g_entity_at = {160, 0, 0};
    step(t0 + 48 * kMs);
    check(g_moved == std::vector<double>{104, 160} && g_entries[h].info_flags & KILN_AUDIO_INFO_FOLLOWING &&
              !(g_entries[h].info_flags & KILN_AUDIO_INFO_UNMATCHED), "once it is near the sound goes with it");

    g_entity_there = false;
    g_moved.clear();
    const KilnSound put = on(61);
    step(t0 + 64 * kMs);
    const KilnVec3 there{104, 0, 0};
    api_set_position(put, &there);
    g_entity_there = true;
    g_entity_at = {105, 0, 0};
    step(t0 + 80 * kMs);
    step(t0 + 96 * kMs);
    check(!g_entries[put].following && g_moved == std::vector<double>{104}, "a sound that was given a place stays there");
    g_entity_there = false;
}

void pitch_edges() {
    reset();
    H.pitch = true;
    const uint64_t t0 = 100'000'000'000;
    g_ns = t0;
    const KilnSound h = play(53, 1.f);
    drain_at(t0);
    check(api_set_pitch(h, NAN, 0) == KILN_ERR_INVALID_ARGUMENT && api_set_pitch(h, 0.f, 0) == KILN_ERR_INVALID_ARGUMENT &&
              api_set_pitch(h, -1.f, 0) == KILN_ERR_INVALID_ARGUMENT &&
              api_set_pitch(h, INFINITY, 0) == KILN_ERR_INVALID_ARGUMENT,
          "a pitch that is not a number above 0 is refused");
    api_set_pitch(h, 100.f, 0);
    check(pit(h) == 16.f, "clamped to 16 (the mixer decodes that many times as much)");
    api_set_pitch(h, 0.001f, 0);
    check(pit(h) == 0.01f, "clamped to 0.01, the game's own floor");
    check(api_pitch(h, nullptr) == KILN_ERR_INVALID_ARGUMENT, "out NULL is refused");
    KilnResult rc = KILN_OK;
    pit(999999, &rc);
    check(rc == KILN_ERR_NOT_FOUND && api_set_pitch(999999, 1.f, 0) == KILN_ERR_NOT_FOUND, "an unknown handle");

    api_stop(h, 0);
    pit(h, &rc);
    check(rc == KILN_ERR_NOT_FOUND, "a stop asked for: pitch() reads nothing at once");
    g_pitches.clear();
    drain_at(t0 + 16 * kMs);
    check(api_set_pitch(h, 2.f, 0) == KILN_OK && g_pitches.empty(), "a stopped sound is handed nothing more");

    const KilnSound g = play(54, 1.f);
    drain_at(t0 + 32 * kMs);
    api_set_pitch(g, 2.f, 0);
    g_alive.erase(g_entries[g].instance);  // the game ended it
    g_pitches.clear();
    drain_at(t0 + 48 * kMs);
    check(g_pitches.empty(), "a sound the game ended is handed nothing");

    H.voiceover = true;
    H.narration = true;
    KilnWorldEvent w{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 9, 0x1000};
    on_world(&w, nullptr);
    const uint8_t line[16] = {0x41};
    const KilnSound vo = api_voiceover_play(kMod, line, 0, nullptr);
    pit(vo, &rc);
    check(vo != 0 && rc == KILN_ERR_UNAVAILABLE && api_set_pitch(vo, 2.f, 0) == KILN_ERR_UNAVAILABLE,
          "a voice-over line's pitch is the manager's");

    const KilnSound q = play(55, 1.f);
    H.pitch = false;
    check(api_set_pitch(q, 2.f, 0) == KILN_ERR_UNAVAILABLE, "a game build without the pitch setter says so");
    H.pitch = true;
    check(kTable.set_pitch != nullptr && kTable.pitch == &api_pitch &&
              offsetof(KilnAudioApi, set_pitch) == 128 && offsetof(KilnAudioApi, pitch) == 136,
          "the table carries set_pitch and pitch, appended after volume");
}
}  // namespace

// kiln: a client world replaced without a STOPPING (tick.cpp begin_world): the old world's sounds end at the next drain, as
// at a STOPPING; a sound asked for in the new world is not taken with them
void world_replaced_without_stopping() {
    reset();
    const uint64_t t0 = 130'000'000'000;
    const auto step = [&](uint64_t ns) {
        g_ns = ns;
        g_ms = ns / kMs;
        drain(true, 0x1000);
    };
    KilnWorldEvent w{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 19, 0x1000};
    on_world(&w, nullptr);
    step(t0);  // the menu
    w.event = KILN_WORLD_STARTED, w.session = 20;
    on_world(&w, nullptr);
    const KilnSound world_sound = play(70, 1.f, 0, KILN_AUDIO_SCENE_GAME, KILN_AUDIO_AT);
    const KilnSound ui_sound = play(71, 1.f);
    step(t0 + 16 * kMs);
    step(t0 + 32 * kMs);
    check(api_state(world_sound) == KILN_SOUND_PLAYING && api_state(ui_sound) == KILN_SOUND_PLAYING, "both play in world 20");
    w.session = 21;  // world 21 replaces 20 without a STOPPING
    on_world(&w, nullptr);
    KilnAudioPlay p{};
    p.size = sizeof p;
    p.cue[0] = 72;
    p.scene = KILN_AUDIO_SCENE_GAME;
    p.flags = KILN_AUDIO_FOLLOW | KILN_AUDIO_AT;
    p.entity = 0x600;
    p.volume = 1.f;
    g_entity_there = false;
    const KilnSound fresh = api_play(kMod, &p);
    step(t0 + 48 * kMs);
    check(final_state(g_entries[world_sound].state) && g_entries[world_sound].reason == KILN_AUDIO_END_WORLD_ENDED,
          "the old world's sound ended with it");
    check(api_state(ui_sound) == KILN_SOUND_PLAYING, "a UI sound goes on, as at a STOPPING");
    check(g_entries[fresh].reason != KILN_AUDIO_END_WORLD_ENDED && api_state(fresh) == KILN_SOUND_PLAYING,
          "a following sound asked for in world 21 starts");
    w.event = KILN_WORLD_STOPPING;
    w.kind = KILN_WORLD_SERVER;
    on_world(&w, nullptr);
    step(t0 + 64 * kMs);
    check(api_state(fresh) == KILN_SOUND_PLAYING, "the host's server stopping leaves the client alone");
    const KilnSound pending = play(73, 1.f, 0, KILN_AUDIO_SCENE_AMBIENCE, KILN_AUDIO_AT);
    w.kind = KILN_WORLD_CLIENT;
    on_world(&w, nullptr);
    w.event = KILN_WORLD_STARTED, w.session = 22;
    on_world(&w, nullptr);  // no drain at the menu this time
    const KilnSound next = api_play(kMod, &p);
    step(t0 + 80 * kMs);
    check(g_entries[fresh].reason == KILN_AUDIO_END_WORLD_ENDED && api_state(ui_sound) == KILN_SOUND_PLAYING,
          "the old game sound stops and the UI sound continues");
    check(g_entries[pending].reason == KILN_AUDIO_END_WORLD_ENDED && !g_start_volume.count(73),
          "the old ambience never starts in the new world");
    check(api_state(next) == KILN_SOUND_PLAYING, "the first sound after a quick restart belongs to the new world");
}

int main() {
    for (int i = 0; i < KILN_AUDIO_SCENES; ++i) g_scenes[i] = static_cast<uint32_t>(i + 1);
    fade_clock = &test_clock;
    fade_in_at_play();
    set_volume_fades();
    set_volume_mid_fade();
    ends_mid_fade();
    frame_rate_independent();
    reads();
    pitch_set_and_fade();
    pitch_first_fade_and_pending();
    pitch_edges();
    follows_an_entity_that_comes_later();
    world_replaced_without_stopping();
    std::printf("audio fade_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
