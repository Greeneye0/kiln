// SPDX-License-Identifier: MIT
// Kiln's voice-over and narration against a model of the game's voice-over manager (the real audio.cpp; the game layer is
// the model). The other host tests answer every read of the manager with "unreadable", so no line ever starts there. This
// one follows client 27410447 (enshrouded.exe, the functions by RVA):
//   0x1261c30 VoiceoverRequest   the pending line again: ignored; else pending, speaker and start are set
//   0x1262c50 VoiceoverUpdate    a playing line whose instance is gone: playing and the PENDING line are erased (also one
//                                asked for since); start set: the playing line stops (50 ms); then a pending line that
//                                does not play is started as soon as its resource is loaded
//   0x1261ca0 VoiceoverLorePush  one entry per line; mode 0 puts it (or moves it) to the front, 1 to the end, else drops it
//   0x1262d90 the lore update    playing entries behind the head stop (50 ms) and keep their dead instance; the head starts
//                                when it does not play; it is popped when its non-zero instance is gone
//   0x10982f0 SoundStop          frees the instance at once; only the voices fade
// Kiln's hook is on VoiceoverUpdate: pre, the update, post, then the lore update (0x12630e0).
#include <cstdio>
#include <map>
#include <string>
#include <vector>

#include "../audio.cpp"

namespace {
constexpr uint32_t kPending = 0x38, kSpeaker = 0x4c, kInstance = 0x50, kPlaying = 0x54, kStart = 0x58, kLore = 0x60, kStride = 0x48,
                   kMax = 16, kLoreCount = 0x4e0, kLanguage = 0x700, kLoreMode = 0x724;
alignas(16) uint8_t g_m[0x800];  // the manager
uint64_t g_now = 1000;

template <class T>
T& at(uint32_t o) { return *reinterpret_cast<T*>(g_m + o); }

// what the player hears: one row per started instance
struct Heard {
    uint8_t line;
    uint32_t instance;
    uint64_t from, to;  // to 0: still playing
    int64_t fade;       // of the stop that ended it, -1: none
};
std::vector<Heard> g_heard;
std::map<uint32_t, uint8_t> g_alive;         // instance -> line
std::map<uint8_t, uint64_t> g_loaded;        // line -> when its resource is there (no row: now)
std::map<uint8_t, uint64_t> g_length;        // line -> ms its instance lives (no row: until it is stopped)
uint32_t g_next_instance = 0x100001;

Heard* heard(uint32_t inst) {
    for (Heard& h : g_heard)
        if (h.instance == inst) return &h;
    return nullptr;
}
uint32_t start(const uint8_t* guid) {
    const uint32_t i = g_next_instance++;
    g_alive[i] = guid[0];
    g_heard.push_back({guid[0], i, g_now, 0, -1});
    return i;
}
void stop(uint32_t inst, int64_t fade) {
    if (!g_alive.erase(inst)) return;
    Heard* h = heard(inst);
    h->to = g_now;
    h->fade = fade;
}
bool loaded(uint8_t line) {
    auto it = g_loaded.find(line);
    return it == g_loaded.end() || g_now >= it->second;
}
bool zero(const uint8_t* g) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return false;
    return true;
}
uint8_t* entry_at(uint32_t i) { return g_m + kLore + i * kStride; }
uint32_t& e_instance(uint32_t i) { return *reinterpret_cast<uint32_t*>(entry_at(i) + 0x14); }
uint8_t& e_playing(uint32_t i) { return *(entry_at(i) + 0x18); }

void request(const uint8_t* guid, uint32_t speaker) {
    if (!std::memcmp(g_m + kPending, guid, 16)) return;
    std::memcpy(g_m + kPending, guid, 16);
    at<uint32_t>(kSpeaker) = speaker;
    at<uint8_t>(kStart) = 1;
}
void erase_entry(uint32_t i) {
    std::memmove(entry_at(i), entry_at(i + 1), (at<uint8_t>(kLoreCount) - 1 - i) * kStride);
    --at<uint8_t>(kLoreCount);
}
void insert_front(const uint8_t* e) {
    uint8_t& n = at<uint8_t>(kLoreCount);
    if (n == kMax) n = kMax - 1;
    std::memmove(entry_at(1), entry_at(0), n * kStride);
    std::memcpy(entry_at(0), e, kStride);
    ++n;
}
void lore_push(const uint8_t* guid) {
    uint8_t& n = at<uint8_t>(kLoreCount);
    int found = -1;
    for (uint32_t i = 0; i < n && found < 0; ++i)
        if (!std::memcmp(entry_at(i), guid, 16)) found = static_cast<int>(i);
    uint8_t e[kStride] = {};
    std::memcpy(e, guid, 16);
    if (at<uint8_t>(kLoreMode) == 0) {
        if (found >= 0) {
            std::memcpy(e, entry_at(static_cast<uint32_t>(found)), kStride);
            erase_entry(static_cast<uint32_t>(found));
        }
        insert_front(e);
    } else if (at<uint8_t>(kLoreMode) == 1 && found < 0 && n < kMax) {
        std::memcpy(entry_at(n), e, kStride);
        ++n;
    }
}
void voiceover_update() {
    if (at<uint8_t>(kPlaying) && !g_alive.count(at<uint32_t>(kInstance))) {
        at<uint8_t>(kPlaying) = 0;
        std::memset(g_m + kPending, 0, 16);
    }
    const bool none = zero(g_m + kPending);
    if ((none || at<uint8_t>(kStart)) && at<uint8_t>(kPlaying)) {
        stop(at<uint32_t>(kInstance), 50'000'000);
        at<uint8_t>(kPlaying) = 0;
    }
    if (none) {
        at<uint32_t>(kSpeaker) = 0;
        return;
    }
    if (!at<uint8_t>(kPlaying) && loaded(g_m[kPending])) {
        at<uint32_t>(kInstance) = start(g_m + kPending);
        at<uint8_t>(kPlaying) = 1;
    }
}
void lore_update() {
    for (uint32_t i = 1; i < at<uint8_t>(kLoreCount); ++i)
        if (e_playing(i)) stop(e_instance(i), 50'000'000), e_playing(i) = 0;
    if (!at<uint8_t>(kLoreCount)) return;
    if (e_playing(0)) {
        if (!g_alive.count(e_instance(0)) && e_instance(0)) erase_entry(0);
    } else if (loaded(entry_at(0)[0])) {
        e_instance(0) = start(entry_at(0));
        e_playing(0) = 1;
    }
}
// one frame of the game: the manager's tick with Kiln's hook, then the sound system ends what has played out
void frame() {
    kau::on_vo_update_pre(reinterpret_cast<uintptr_t>(g_m));
    voiceover_update();
    kau::on_vo_update_post(reinterpret_cast<uintptr_t>(g_m));
    lore_update();
    at<uint8_t>(kStart) = 0;
    g_now += 16;
    for (auto it = g_alive.begin(); it != g_alive.end();) {
        Heard* h = heard(it->first);
        auto len = g_length.find(it->second);
        if (len == g_length.end() || g_now - h->from < len->second) {
            ++it;
            continue;
        }
        h->to = g_now;
        it = g_alive.erase(it);
    }
}
void frames(int n) {
    while (n--) frame();
}
int starts(uint8_t line) {
    int n = 0;
    for (const Heard& h : g_heard) n += h.line == line;
    return n;
}
bool sounding(uint8_t line) {
    for (const auto& [i, l] : g_alive)
        if (l == line) return true;
    return false;
}
const Heard* last(uint8_t line) {
    const Heard* out = nullptr;
    for (const Heard& h : g_heard)
        if (h.line == line) out = &h;
    return out;
}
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
int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }
double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
uint64_t now_ms() { return g_now; }
bool game_init() { return true; }
bool g_sound_start(uint32_t, const uint8_t guid[16], const PlayParams*, uint32_t* out) { return *out = start(guid), true; }
bool g_sound_stop(uint32_t inst, int64_t fade) { return stop(inst, fade), true; }
bool g_sound_set_volume(uint32_t, float, int64_t) { return true; }
bool g_sound_set_position(uint32_t, const int64_t[3]) { return true; }
bool g_sound_is_playing(uint32_t inst, bool* out) { return *out = inst && g_alive.count(inst), inst != 0; }  // as game.cpp: no call for 0
bool g_entity_position(uintptr_t, KilnEntity, KilnVec3*) { return false; }
bool g_vo_request(uintptr_t, const uint8_t guid[16], KilnEntity speaker) { return request(guid, speaker), true; }
bool g_vo_set_position(uintptr_t, const int64_t[3]) { return true; }
bool g_lore_push(uintptr_t, const uint8_t guid[16], uint32_t, uint32_t) { return lore_push(guid), true; }
bool g_read(uintptr_t a, void* out, size_t n) {
    const auto base = reinterpret_cast<uintptr_t>(g_m);
    if (a < base || a + n > base + sizeof g_m) return false;
    return std::memcpy(out, reinterpret_cast<const void*>(a), n), true;
}
}  // namespace kau

namespace {
using namespace kau;
int g_pass = 0, g_fail = 0;
void check(bool ok, const std::string& what) {
    if (ok) ++g_pass;
    else ++g_fail, std::printf("FAIL %s\n", what.c_str());
}
struct Line {
    uint8_t g[16];
    explicit Line(uint8_t id) {
        for (int i = 0; i < 16; ++i) g[i] = static_cast<uint8_t>(id + i);
    }
};
constexpr KilnOwner kModA = 41, kModB = 42;
constexpr int64_t kMs = 1'000'000;
const Line A(0x10), B(0x30), C(0x50);
KilnSound play(const Line& l, KilnOwner owner = kModA) { return api_voiceover_play(owner, l.g, 0, nullptr); }
KilnSound narrate(const Line& l, KilnOwner owner = kModA) { return api_narrate(owner, l.g, 0, 0); }
uint32_t reason(KilnSound h) {
    auto it = g_entries.find(h);
    return it == g_entries.end() ? 0xffffffffu : it->second.reason;
}
std::string told(KilnSound h) { return " (state " + std::to_string(api_state(h)) + ", " + reason_text(reason(h)) + ")"; }

// a fresh client world with a fresh manager
void fresh(uint32_t lore_mode) {
    static uint32_t session = 0;
    KilnWorldEvent w{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, session, 0x1000};
    on_world(&w, nullptr);
    std::memset(g_m, 0, sizeof g_m);
    at<uint32_t>(kLanguage) = 1;
    at<uint8_t>(kLoreMode) = static_cast<uint8_t>(lore_mode);
    g_alive.clear();
    g_heard.clear();
    g_loaded.clear();
    g_length.clear();
    g_entries.clear();
    g_live = 0;
    g_vo_current = 0;
    w.event = KILN_WORLD_STARTED;
    w.session = ++session;
    on_world(&w, nullptr);
    g_now += 5000;
}

// ---- a served voice-over resource whose cue may not exist ----
uint8_t g_cue[16];
bool g_cue_exists = true;
KilnResult KILN_CALL f_read(const KilnAssetKey* k, void* out, size_t cap, size_t* n) {
    if (k->type == kVoiceoverType) {
        *n = 92;
        if (cap < 92) return KILN_OK;
        std::memset(out, 0, 92);
        for (int i = 0; i < 5; ++i) std::memcpy(static_cast<uint8_t*>(out) + i * 16, g_cue, 16);
        return KILN_OK;
    }
    return g_cue_exists && !std::memcmp(k->guid, g_cue, 16) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL f_list(uint32_t, KilnAssetKey* out, size_t cap, size_t* n) {
    *n = 2000;
    for (size_t i = 0; out && i < cap && i < 2000; ++i) {
        out[i] = {};
        std::memcpy(out[i].guid, &i, 4);
        out[i].guid[15] = 0xee;
    }
    return KILN_OK;
}

void dialogue() {
    // the model itself: a line plays, ends by itself, and another replaces it
    fresh(1);
    g_length[A.g[0]] = 200;
    KilnSound a = play(A);
    frame();
    check(api_state(a) == KILN_SOUND_PLAYING && sounding(A.g[0]), "a line plays in the update that asked for it" + told(a));
    frames(20);
    check(reason(a) == KILN_AUDIO_END_FINISHED && starts(A.g[0]) == 1, "... and reads finished when it has played" + told(a));
    a = play(B);
    frame();
    KilnSound b = play(C);
    frame();
    check(reason(a) == KILN_AUDIO_END_REPLACED && !sounding(B.g[0]) && sounding(C.g[0]) && api_state(b) == KILN_SOUND_PLAYING,
          "a second line replaces the first" + told(b));

    // a line stopped before its resource is there must never be heard
    for (const int how : {0, 1, 2}) {
        fresh(1);
        const char* by = how == 0 ? "Sound.Stop" : how == 1 ? "Voiceover.Stop" : "the mod's unloading";
        const KilnOwner owner = 50 + static_cast<KilnOwner>(how);
        g_loaded[A.g[0]] = g_now + 500;
        a = play(A, owner);
        frames(3);
        check(api_state(a) == KILN_SOUND_PENDING && !starts(A.g[0]), "a line waits for its resource" + told(a));
        if (how == 0) api_stop(a, 0);
        else if (how == 1) api_voiceover_stop(0);
        else owner_retiring(owner, nullptr);
        frames(60);
        check(reason(a) == KILN_AUDIO_END_STOPPED && !starts(A.g[0]),
              std::string("a line ended by ") + by + " while its resource loads is never heard, started " + std::to_string(starts(A.g[0])) + " times");
        b = play(A);
        frames(2);
        check(api_state(b) == KILN_SOUND_PLAYING && starts(A.g[0]) == 1, std::string("... and can be asked for again after ") + by + told(b));
    }

    // a stop keeps its fade
    fresh(1);
    a = play(A);
    frames(2);
    api_stop(a, 400 * kMs);
    frames(3);
    check(!sounding(A.g[0]) && last(A.g[0])->fade == 400 * kMs && starts(A.g[0]) == 1, "a playing line stops with the caller's fade");

    // stop and play before the manager's next update: the next line of a talk, and the same line again
    for (const bool same : {false, true}) {
        fresh(1);
        a = play(A);
        frames(4);
        api_stop(a, 30 * kMs);
        const Line& next = same ? A : B;
        b = play(next);
        frames(4);
        check(reason(a) == KILN_AUDIO_END_STOPPED && api_state(b) == KILN_SOUND_PLAYING && sounding(next.g[0]) && starts(next.g[0]) == (same ? 2 : 1),
              std::string("Stop, then Play of ") + (same ? "the same" : "another") + " line in one frame plays it" + told(b));
        check(heard(0x0) == nullptr && g_alive.size() == 1, "... and only that line sounds");
    }
    // the line ends by itself just before the update that hands over the next one
    fresh(1);
    g_length[A.g[0]] = 160;
    a = play(A);
    do frame();
    while (sounding(A.g[0]));
    b = play(B);
    frames(4);
    check(api_state(b) == KILN_SOUND_PLAYING && sounding(B.g[0]), "a line asked for as the last one runs out plays" + told(b));
    // two lines after a stop, in one frame: the last one wins, as without a stop
    fresh(1);
    a = play(A);
    frames(2);
    api_stop(a, 0);
    b = play(B);
    const KilnSound c = play(C);
    frames(4);
    check(api_state(c) == KILN_SOUND_PLAYING && !sounding(B.g[0]) && final_state(api_state(b)), "two lines after a stop: the last one plays" + told(c));
    // a stop of a line that waits for that update
    fresh(1);
    a = play(A);
    frames(2);
    api_stop(a, 0);
    b = play(B);
    frame();
    api_voiceover_stop(0);
    frames(4);
    check(reason(b) == KILN_AUDIO_END_STOPPED && !starts(B.g[0]), "Voiceover.Stop also ends a line that still waits" + told(b));
    // the world stops while a line waits
    fresh(1);
    a = play(A);
    frames(2);
    api_stop(a, 0);
    b = play(B);
    frame();
    KilnWorldEvent w{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 0, 0x1000};
    on_world(&w, nullptr);
    frames(3);
    check(reason(b) == KILN_AUDIO_END_WORLD_ENDED && !starts(B.g[0]), "a waiting line ends with its world" + told(b));
    // the game's own line has taken the channel: a stop of Kiln's leaves it alone
    fresh(1);
    a = play(A);
    frames(2);
    request(C.g, 7);
    api_stop(a, 0);
    frames(3);
    check(sounding(C.g[0]) && !sounding(A.g[0]) && final_state(api_state(a)), "stopping a line the game has replaced leaves the game's line");
}

void narration(uint32_t mode) {
    const std::string m = mode ? "queue mode: " : "play-now mode: ";
    fresh(mode);
    g_length[A.g[0]] = 200;
    KilnSound a = narrate(A);
    frames(3);
    check(api_state(a) == KILN_SOUND_PLAYING && sounding(A.g[0]), m + "a narration plays" + told(a));
    frames(20);
    check(reason(a) == KILN_AUDIO_END_FINISHED && starts(A.g[0]) == 1 && !at<uint8_t>(kLoreCount), m + "... once, and leaves the queue" + told(a));

    // stop and narrate before the manager's next update
    for (const bool same : {false, true}) {
        fresh(mode);
        a = narrate(A);
        frames(4);
        api_stop(a, 30 * kMs);
        const Line& next = same ? A : B;
        g_length[next.g[0]] = 200;
        const KilnSound b = narrate(next);
        frames(5);
        check(api_state(b) == KILN_SOUND_PLAYING && sounding(next.g[0]),
              m + "Stop, then Narrate of " + (same ? "the same" : "another") + " line in one frame plays it" + told(b));
        frames(30);
        check(starts(A.g[0]) == (same ? 2 : 1) && g_alive.empty() && !at<uint8_t>(kLoreCount) && reason(b) == KILN_AUDIO_END_FINISHED,
              m + "... and the stopped line does not come back, line 1 started " + std::to_string(starts(A.g[0])) + " times, " +
                  std::to_string(at<uint8_t>(kLoreCount)) + " left in the queue");
    }

    // two mods narrate one line: the game keeps one entry for both
    for (const bool unload : {false, true}) {
        fresh(mode);
        const KilnOwner gone = 60 + mode * 2 + unload;
        a = narrate(A, gone);
        const KilnSound b = narrate(A, kModB);
        frames(4);
        if (unload) owner_retiring(gone, nullptr);
        else api_stop(a, 0);
        frames(4);
        check(reason(a) == KILN_AUDIO_END_STOPPED && api_state(b) == KILN_SOUND_PLAYING && sounding(A.g[0]) && starts(A.g[0]) == 1,
              m + "one mod's " + (unload ? "unloading" : "stop") + " does not cut the line another mod narrates" + told(b));
        api_stop(b, 0);
        frames(4);
        check(reason(b) == KILN_AUDIO_END_STOPPED && g_alive.empty() && !at<uint8_t>(kLoreCount), m + "... the last one's stop does" + told(b));
    }

    // a line stopped while another is heard
    fresh(mode);
    a = narrate(A);
    frames(4);
    const KilnSound b = narrate(B);
    frames(4);
    const bool a_first = mode == 1;  // play now: B interrupted A, which waits behind it with the instance it had
    const KilnSound front = a_first ? a : b, back = a_first ? b : a;
    const uint8_t back_line = (a_first ? B : A).g[0];
    const int before = starts(back_line);
    check(sounding((a_first ? A : B).g[0]) && !sounding(back_line), m + "two narrations: one is heard, one waits");
    api_stop(back, 0);
    frames(4);
    check(api_state(back) == KILN_SOUND_STOPPED && sounding((a_first ? A : B).g[0]), m + "stopping the waiting one leaves the other");
    api_stop(front, 0);
    frames(12);
    const Heard* h = last(back_line);
    check(g_alive.empty() && !at<uint8_t>(kLoreCount) && (starts(back_line) == before || h->to - h->from <= 48),
          m + "the stopped one ends as it comes to the head, it is not played out" + told(back));
}

void missing_cue() {
    const KilnAssetsApi assets = [] {
        KilnAssetsApi t{};
        t.header = {sizeof t, 1};
        t.resource_read = &f_read;
        t.resource_list = &f_list;
        return t;
    }();
    g_assets = &assets;
    std::memcpy(g_cue, B.g, 16);
    for (const bool exists : {true, false}) {
        g_cue_exists = exists;
        g_now += 10000;
        fresh(1);
        const KilnSound line = play(A), lore = narrate(C);
        frames(4);
        if (exists) {
            check(api_state(line) == KILN_SOUND_PLAYING && api_state(lore) == KILN_SOUND_PLAYING, "lines whose cue exists play" + told(line) + told(lore));
            continue;
        }
        check(reason(line) == KILN_AUDIO_END_NOT_FOUND && !starts(A.g[0]), "a line whose cue nobody has fails NotFound" + told(line));
        check(reason(lore) == KILN_AUDIO_END_NOT_FOUND && !at<uint8_t>(kLoreCount),
              "a narration whose cue nobody has never enters the lore queue, where it would hold the game's lore for good" + told(lore));
    }
    g_assets = nullptr;
}
}  // namespace

int main() {
    VL.sys = 0x10, VL.scene = 0x18, VL.lore_scene = 0x1c, VL.position = 0x20, VL.pending = kPending, VL.speaker = kSpeaker, VL.instance = kInstance;
    VL.playing = kPlaying, VL.start = kStart, VL.language = kLanguage, VL.volume = 0x708, VL.lore_count = kLoreCount, VL.lore_mode = kLoreMode;
    VL.lore_stride = kStride, VL.lore_max = kMax, VL.lore_head_playing = 0x78, VL.lore_head_instance = 0x74;
    H.voiceover = H.narration = true;
    for (int i = 0; i < KILN_AUDIO_SCENES; ++i) g_scenes[i] = static_cast<uint32_t>(i + 1);
    KilnApi api{};
    api.size = sizeof api;
    g_api = &api;
    dialogue();
    narration(1);
    narration(0);
    missing_cue();
    std::printf("audio voice_manager_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
