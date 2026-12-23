// SPDX-License-Identifier: MIT
// Link the real game-sound implementation beside the other tests (as vibration_test.cpp does) and drive what its links
// tell it, without installing them: whose sound a start is, and what a subscriber may change.
#include <cstdio>
#include <limits>

#include "../audio.h"
#define __except(condition) catch (...)
#include "../game_sounds.cpp"

namespace {

struct Heard {
    std::vector<KilnAudioGameSound> sounds;
    float write = -1.0f;  // >= 0 or NaN: the volume to write
    bool fail = false;
};

void hear(KilnAudioGameSound* s, void* user) {
    auto* h = static_cast<Heard*>(user);
    h->sounds.push_back(*s);
    if (h->fail) throw 1;
    if (h->write != -1.0f) s->volume = h->write;
}

std::shared_ptr<kau::Listener> add(Heard* h, KilnOwner owner) {
    auto l = std::make_shared<kau::Listener>();
    l->handle = ++kau::g_next;
    l->owner = owner;
    l->fn = &hear;
    l->user = h;
    std::lock_guard lk(kau::g_mu);
    kau::g_listening.push_back(l);
    kau::g_count.store(static_cast<uint32_t>(kau::g_listening.size()), std::memory_order_release);
    return l;
}

bool fail(const char* what) {
    std::fprintf(stderr, "game sounds: %s\n", what);
    return false;
}

}  // namespace

bool game_sounds_test() {
    using namespace kau;
    constexpr uint32_t kWorld = 77;
    const uint32_t scene_before = g_scenes[KILN_AUDIO_SCENE_GAME].load();
    g_scenes[KILN_AUDIO_SCENE_GAME] = kWorld;
    const uint8_t cue[16] = {5, 6}, other[16] = {9};
    int entry_a = 0, entry_b = 0;  // only their addresses
    PlayParams p{};
    p.pos[0] = int64_t{3} << 32;
    p.pos[2] = int64_t{-2} << 32;
    p.volume = 0.5f;

    // the contract without a build's sites
    KilnHandle h = 123;
    if (game_sound_subscribe(1, nullptr, nullptr, nullptr) != KILN_ERR_UNAVAILABLE) return fail("asking answers UNAVAILABLE");
    if (game_sound_subscribe(1, &hear, nullptr, nullptr) != KILN_ERR_INVALID_ARGUMENT) return fail("fn without out");
    if (game_sound_subscribe(1, &hear, nullptr, &h) != KILN_ERR_UNAVAILABLE || h != 0) return fail("no sites: UNAVAILABLE");
    if (game_sound_unsubscribe(4242) != KILN_ERR_NOT_FOUND) return fail("unknown subscription");

    Heard first, second;
    const auto one = add(&first, 1);
    const auto two = add(&second, 2);

    // a sound at a place: the source entity, the place, the scene; nothing attached, no animation
    first.write = 0.0f;
    play_enter(42, 0);
    fx_enter(&entry_a, cue, 100);
    sound_starting(kWorld, cue, &p);
    fx_leave();
    play_leave();
    if (first.sounds.size() != 1 || second.sounds.size() != 1) return fail("both subscribers hear the start");
    const KilnAudioGameSound at = first.sounds[0];
    if (at.size != sizeof at || at.size != 64 || at.entity != 42 || at.attached != 0 ||
        at.scene != KILN_AUDIO_SCENE_GAME || at.flags != KILN_AUDIO_GAME_SOUND_POSITIONAL || at.volume != 0.5f ||
        at.position.x != 3.0 || at.position.y != 0.0 || at.position.z != -2.0 || at.cue[0] != 5 || at.cue[1] != 6)
        return fail("whose sound at a place, where and in which scene");
    if (second.sounds[0].volume != 0.0f || p.volume != 0.0f) return fail("0 silences, and the next subscriber sees it");

    // on an entity: the source, else the entity it sits on; inside the notifier events it is an animation's
    first.write = -1.0f;
    p = PlayParams{};
    p.volume = 0.5f;
    events_enter();
    play_enter(7, 9);
    fx_enter(&entry_a, cue, 200);
    sound_starting(kWorld, cue, &p);
    fx_leave();
    play_leave();
    play_enter(0, 9);
    fx_enter(&entry_b, other, 201);
    sound_starting(kWorld + 1, other, &p);
    fx_leave();
    play_leave();
    events_leave();
    const KilnAudioGameSound on = first.sounds[1], sits = first.sounds[2];
    if (on.entity != 7 || on.attached != 9 || on.flags != KILN_AUDIO_GAME_SOUND_ANIMATION)
        return fail("a source and the entity it is attached to, from an animation");
    if (sits.entity != 9 || sits.attached != 9 || sits.scene != KILN_AUDIO_NO_SCENE)
        return fail("no source: the entity it sits on; an unknown scene");
    if (p.volume != 0.5f) return fail("nobody wrote: the game's volume stays");

    // FxUpdate tries an entry again, with no FX sound function above it: what was learned holds
    fx_enter(&entry_a, cue, 200);
    sound_starting(kWorld, cue, &p);
    fx_leave();
    if (first.sounds.back().entity != 7 || !(first.sounds.back().flags & KILN_AUDIO_GAME_SOUND_ANIMATION))
        return fail("a later try of the same entry keeps whose it is");
    fx_enter(&entry_a, cue, 999);  // the same entry, another start
    sound_starting(kWorld, cue, &p);
    fx_leave();
    fx_enter(&entry_b, cue, 201);  // the same entry, another cue
    sound_starting(kWorld, cue, &p);
    fx_leave();
    const size_t n = first.sounds.size();
    if (first.sounds[n - 2].entity != 0 || first.sounds[n - 1].entity != 0) return fail("a reused entry names nobody");

    // a start with nothing above it, and one after the FX start ended
    sound_starting(kWorld, cue, &p);
    if (first.sounds.back().entity != 0 || first.sounds.back().flags != 0) return fail("an interface sound names nobody");

    // raising: never past the game's own range; not a number: ignored
    first.write = 5.0f;
    p.volume = 0.5f;
    sound_starting(kWorld, cue, &p);
    if (p.volume != 1.0f) return fail("raised to 1 at most");
    first.write = std::numeric_limits<float>::quiet_NaN();
    p.volume = 0.25f;
    sound_starting(kWorld, cue, &p);
    if (p.volume != 0.25f || second.sounds.back().volume != 0.25f) return fail("NaN is not a volume");
    first.write = -2.0f;
    sound_starting(kWorld, cue, &p);
    if (p.volume != 0.0f) return fail("below 0 is silence");
    first.write = -1.0f;

    // a subscriber that faults is removed, the others go on
    first.fail = true;
    p.volume = 0.5f;
    second.write = 0.125f;
    sound_starting(kWorld, cue, &p);
    if (g_listening.size() != 1 || p.volume != 0.125f) return fail("the faulting subscriber goes, the next one decides");

    // a revoked owner is not called again, and then nobody listens
    kiln::retire::mark(2);
    const size_t before = second.sounds.size();
    sound_starting(kWorld, cue, &p);
    if (second.sounds.size() != before || !g_listening.empty()) return fail("a revoked owner is not called");
    game_sounds_sweep();
    const GameSoundStats st = game_sounds_status();
    if (st.available || st.hooked || st.subscribers != 0 || st.named == 0 || st.animation == 0) return fail("status");
    g_scenes[KILN_AUDIO_SCENE_GAME] = scene_before;
    return true;
}
