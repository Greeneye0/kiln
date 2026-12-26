// SPDX-License-Identifier: MIT
// Script the game side of the actual queue, with a separately stepped mixer.
#define KILN_AUDIO_MIXER_TEST
#define main existing_fade_suite
#include "fade_test.cpp"
#undef main

// Drive the production hook bodies through the generated Win64 frame wrappers. The host models the
// game's list of admitted voices and its cache, independently of the producer's instance map.
namespace {
namespace gf = kiln::gate::functions;
struct TestVoice { uint32_t id, flags, clip; int64_t since; };
struct TestBus { TestVoice** list; uint64_t count; };
struct Mixer { TestBus music; uint64_t capacity; int** cache; };
int retained = 0;
KilnResult KILN_CALL mixer_call(KilnOwner, uint32_t function, KilnCallFrame* frame) {
    auto mixer = gf::detail::read_arg<Mixer*, 0>(frame);
    if (function == gf::audio::busLookup::kStableId) gf::detail::write_ret(frame, &mixer->music);
    else if (function == gf::audio::cacheIndex::kStableId)
        gf::detail::write_ret(frame, uint64_t(*gf::detail::read_arg<uint32_t*, 1>(frame)));
    else if (function == gf::audio::retainSample::kStableId) ++retained;
    else if (function == gf::audio::releaseSample::kStableId) --retained;
    else return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

void exercise_hooks() {
    using namespace kau;
    KilnGateFunctionsApi gate{};
    gate.header.size = sizeof gate;
    gate.call = &mixer_call;
    gf::bind(&gate);
    auto& l = mix::L;
    l.clip = offsetof(TestVoice, clip);
    l.started = offsetof(TestVoice, since);
    l.flags = offsetof(TestVoice, flags);
    l.list = offsetof(TestBus, list);
    l.count = offsetof(TestBus, count);
    l.capacity = offsetof(Mixer, capacity);
    l.values = offsetof(Mixer, cache);
    l.command_voice = 4;
    l.command_bus = 8;
    int ok = 4, loading = 1;
    int* cache[] = {nullptr, &ok, &loading};
    TestVoice game{1, 0, 1, 50}, later{2, 0, 1, 60}, mod{3, 0, 1, 70}, instrument{4, 0, 0, 80},
        created{5, 0, 0x70000003, 90}, second{6, 0, 2, 100};
    TestVoice* voices[] = {&game, &later, &mod, &instrument, &created, &second};
    Mixer mixer{{voices, 1}, 3, cache};
    auto plan = std::make_shared<mix::Plan>();
    plan->music = 22;
    plan->mods = {3};
    mix::plan.store(plan);
    auto render = [&] {
        KilnCallFrame frame{};
        KilnGameFuncCall call{};
        call.frame = &frame;
        gf::detail::write_arg<0>(&frame, &mixer);
        mix::on_loads(gf::audio::updateLoads::AfterEvent{&call});
    };
    auto gain = [&](TestVoice& v) {
        KilnCallFrame frame{};
        uint64_t stack[3]{};
        frame.stack = stack;
        KilnGameFuncCall call{};
        call.frame = &frame;
        gf::detail::write_arg<2>(&frame, &v);
        gf::detail::write_arg<6>(&frame, .8f);
        gf::audio::mixVoice::BeforeEvent ev{&call};
        mix::on_voice(ev);
        ev.flush_();
        return ev.cancelled() ? -1.f : gf::detail::read_arg<float, 6>(&frame);
    };
    mix::multiplier = .5f;
    render();
    check(near(gain(game), .4) && mix::tracks.size() == 1, "existing voice gain multiplied");
    mixer.music.count = 5;
    render();
    check(near(gain(later), .4) && mix::tracks.size() == 2, "Music bus refresh picks up new track");
    check(near(gain(mod), .8) && near(gain(instrument), .8) && near(gain(created), .8), "exclusions at the hook");
    // The mod stopped its music with a fade: its handle has ended, the voice still sounds on the bus.
    auto stopped = std::make_shared<mix::Plan>();
    stopped->music = 22;
    mix::plan.store(stopped);
    render();
    render();
    check(near(gain(mod), .8) && mix::tracks.size() == 2, "a mod's voice fading out stays the mod's");
    mix::plan.store(plan);
    mix::multiplier = 0;
    check(gain(game) == 0, "silence never cancels the game's voice");
    auto b = std::make_shared<mix::Batch>(2);
    auto pin = std::make_shared<mix::Pin>();
    pin->samples = {1, 2};
    plan->pins.push_back(pin);
    plan->batches.push_back(b);
    b->deadline = fade_clock() + 1'000'000'000;
    for (auto& layer : b->layers) {
        KilnCallFrame frame{};
        KilnGameFuncCall call{};
        call.frame = &frame;
        uint32_t cmd[] = {2, &layer == &b->layers[0] ? mod.id : second.id, 22};
        gf::detail::write_arg<1>(&frame, &cmd[0]);
        gf::audio::queueAudio::BeforeEvent ev{&call};
        mix::arming = &layer;
        mix::on_queue(ev);
        mix::arming = nullptr;
        render();
        check(gain(mod) == -1, "even a render between producer commands holds the first voice");
    }
    mixer.music.count = 6;
    b->stage = mix::Waiting;
    render();
    check(gain(mod) == -1 && gain(second) == -1 && pin->state == 1 && retained == 2, "pending take holds admission");
    loading = 4;
    render();
    check(gain(mod) >= 0 && gain(second) >= 0 && pin->state == 2 && retained == 2, "same pass plus retained takes");
    b->stage = mix::Cancelled;
    render();
    check(gain(mod) == -1 && gain(second) == -1, "group stop gates both while individual stops drain");
    {
        const auto until = fade_clock() + kNoMixerNs;
        mix::Batch stop(1);
        stop.retire = mix::pass.load() + 2;
        stop.retire_by = until;
        check(!step_batch(stop, true, 0), "a stop waits for the mixer to take it");
        g_ns = until;
        check(step_batch(stop, true, 0), "a stop is dropped when no mixer takes it");
    }
    pin->ending = true;
    render();
    check(retained == 0 && pin->released, "last release returns both references exactly once");
    mix::multiplier = 1;
    check(near(gain(game), .8), "normal gain restored on the same voice");
    mix::disable();
    check(near(gain(mod), .8), "a later subscription cannot inherit paused voices from the previous block");
    gf::bind(nullptr);
}
} // namespace

int main() {
    for (int i = 0; i < KILN_AUDIO_SCENES; ++i) g_scenes[i] = i + 1;
    fade_clock = &test_clock;
    reset();
    drain_at(0);
    check(!mix::listening(), "no mixer hooks without a user");
    mix::fake = true;
    const auto a = kTable.hold_music(77, .4f, 1000 * kMs, 500 * kMs, 0, 0);
    drain_at(500 * kMs);
    check(a && near(mix::gain(), .7), "already playing at half fade");
    check(near(mix::scale(22, true, false), .7), "new game music follows the same curve");
    check(near(mix::scale(22, false, false), 1), "ambience and instruments unaffected");
    check(near(mix::scale(23, true, true), 1), "mod's own Music scene voice unaffected");
    auto b = kTable.hold_music(88, 0, 0, 0, 0, 0);
    drain_at(600 * kMs);
    check(b && mix::gain() == 0, "quietest wins");
    owner_retiring(88, nullptr);
    drain_at(700 * kMs);
    check(near(mix::gain(), .4), "revocation leaves the other hold");
    KilnWorldEvent leave{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 7, 0};
    on_world(&leave, nullptr);
    drain_at(950 * kMs);
    check(near(mix::gain(), .7), "leaving returns the music with the requested fade");
    drain_at(1200 * kMs);
    check(near(mix::gain(), 1), "fully restored");
    auto c = kTable.hold_music(77, 0, 0, 0, 100 * kMs, 1);
    on_world(&leave, nullptr);
    drain_at(1250 * kMs);
    check(kTable.music_held(c) && mix::gain() == 0, "menu opt-in");
    drain_at(1300 * kMs);
    check(!kTable.music_held(c) && mix::gain() == 1, "deadline");

    KilnAudioPlay req[3]{};
    KilnSound ids[3]{};
    for (int i = 0; i < 3; ++i) {
        req[i].size = sizeof(KilnAudioPlay);
        req[i].cue[0] = 5 - i;
        req[i].volume = .5f;
    }
    auto submit = [&](int64_t wait) {
        check(kTable.play_group(77, req, 3, wait, ids) == KILN_OK, "submitted");
        drain_at(g_ns + kMs);
    };
    submit(500 * kMs);
    check(g_entries[ids[0]].instance + 1 == g_entries[ids[1]].instance &&
          g_entries[ids[1]].instance + 1 == g_entries[ids[2]].instance &&
          g_entries[ids[0]].guid[0] == 5, "start in list order");
    mix::simulate({4, 0, 4});
    check(mix::blocked_count() == 3, "one missing take freezes every cursor");
    mix::simulate({4, 4, 4});
    drain_at(g_ns + kMs);
    check(mix::blocked_count() == 0 && api_state(ids[2]) == KILN_SOUND_PLAYING, "one mixer pass releases all three");
    api_set_volume(ids[1], .2f, 0);
    drain_at(g_ns + kMs);
    check(near(vol(ids[0]), .5) && near(vol(ids[1]), .2), "one layer changes");
    kTable.stop_group(ids[0]);
    drain_at(g_ns + kMs);
    check(g_alive.empty() && api_state(ids[0]) == KILN_SOUND_STOPPED && api_state(ids[2]) == KILN_SOUND_STOPPED,
          "stop all");
    submit(500 * kMs);
    mix::simulate({4, 4, 4});
    drain_at(g_ns + kMs);
    g_stops.clear();
    for (auto id : ids) api_stop(id, 1000 * kMs);
    kTable.stop_group(ids[0]);
    drain_at(g_ns + kMs);
    kTable.stop_group(ids[0]);
    drain_at(g_ns + kMs);
    check(g_stops.size() == 3 && std::all_of(g_stops.begin(), g_stops.end(), [](auto& s) { return s.second == 1000 * kMs; }),
          "letting go of a group does not cut the fade it was stopped with");
    submit(500 * kMs);
    const auto waiting = g_entries[ids[1]].instance;
    api_set_volume(ids[1], .1f, 0);
    const KilnVec3 moved{7, 0, 0};
    check(api_set_position(ids[1], &moved) == KILN_OK, "a waiting layer takes a place");
    g_moved.clear();
    drain_at(g_ns + kMs);
    check(!g_calls.empty() && g_calls.back().instance == waiting && near(g_calls.back().volume, .1) &&
          g_moved.size() == 1 && near(g_moved[0], 7), "changes reach a waiting layer before the mixer lets it go");
    kTable.stop_group(ids[0]);
    drain_at(g_ns + kMs);
    submit(0);
    mix::simulate({4, 0, 4});
    drain_at(g_ns + kMs);
    check(g_alive.empty() && g_entries[ids[1]].reason == KILN_AUDIO_END_TIMEOUT, "fail fast names unloaded layer");
    submit(500 * kMs);
    mix::simulate({4, -1, 4});
    mix::simulate({4, -1, 4});
    drain_at(g_ns + kMs);
    check(g_alive.empty() && g_entries[ids[1]].reason == KILN_AUDIO_END_REFUSED, "refused layer rolls the others back");
    submit(500 * kMs);
    mix::simulate({4, 4, 3});
    drain_at(g_ns + kMs);
    check(g_alive.empty() && g_entries[ids[2]].reason == KILN_AUDIO_END_NOT_FOUND, "missing sample names third layer");
    submit(100 * kMs);
    mix::simulate({4, 1, 4});
    drain_at(g_ns + 110 * kMs);
    mix::simulate({4, 1, 4});
    drain_at(g_ns + kMs);
    check(g_alive.empty() && g_entries[ids[1]].reason == KILN_AUDIO_END_TIMEOUT, "bounded wait names the loading layer");
    submit(100 * kMs); // no mixer pass at all: no output device
    drain_at(g_ns + 1500 * kMs);
    check(api_state(ids[0]) == KILN_SOUND_PENDING, "a slow mixer gets time to decide");
    drain_at(g_ns + 1000 * kMs);
    check(g_alive.empty() && g_entries[ids[0]].reason == KILN_AUDIO_END_NO_SYSTEM && final_state(g_entries[ids[2]].state) &&
          !mix::active, "without a mixer the group fails instead of waiting for ever");
    submit(500 * kMs);
    kTable.stop_group(ids[0]);
    mix::simulate({4, 4, 4});
    check(mix::blocked_count() == 3, "stop racing readiness cancels a pending start");
    drain_at(g_ns + kMs);
    check(g_alive.empty() && !mix::active, "cancel releases the last mixer user");
    {
        const uint8_t cue[16]{9};
        const auto sys = g_sys.exchange(0); // a mod's load runs before the game has its sound system
        const auto early = kTable.preload(77, cue);
        drain_at(g_ns + kMs);
        check(early && kTable.load_state(early) == 1, "a preload waits for the sound system");
        g_sys = sys;
        drain_at(g_ns + kMs);
        check(kTable.load_state(early) == 0, "then a cue nobody has reads missing");
        kTable.release_preload(early);
        drain_at(g_ns + kMs);
    }
    {
        check(kTable.music_read(nullptr, nullptr, 0) == 0, "reading the tracks");
        drain_at(g_ns + 2000 * kMs);
        check(mix::active, "a mod that looks every two seconds keeps the list alive");
        drain_at(g_ns + 4000 * kMs);
        check(!mix::active, "the hooks go when nobody looks any more");
    }
    exercise_hooks();
    std::printf("audio music_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
