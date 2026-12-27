// SPDX-License-Identifier: MIT
#define KILN_TIME_HOST_TEST
#include "time.cpp"
#include <cstdlib>
#include <limits>
#include <thread>
#include <vector>

namespace {
int failures = 0;
void check(bool ok, const char* what) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", what); failures += !ok; }

// A WeatherSystemResource as the game lays it out (26430253): BlobArrays of layers (200 B) and phenomena (176 B) after
// the header, the layer's range at +0x12/+0x13, its nothing phenomenon at +0x18, names as BlobStrings.
struct FakeWeather {
    std::vector<uint8_t> b = std::vector<uint8_t>(8192, 0);
    WeatherTableOffsets o;
    FakeWeather() {
        o.res_layers = 0x5c; o.res_phenomena = 0x6c; o.layer_stride = 0xc8; o.phenomenon_stride = 0xb0;
        o.layer_first = 0x12; o.layer_count = 0x13; o.layer_nothing = 0x18; o.layer_phenomenon = 8;
        const uint32_t layers_at = 0x100, phen_at = 0x400, names_at = 0x1000;
        put32(o.res_layers, layers_at - o.res_layers); put32(o.res_layers + 4, 3);
        put32(o.res_phenomena, phen_at - o.res_phenomena); put32(o.res_phenomena + 4, 5);
        const uint8_t ranges[3][2] = {{0, 2}, {2, 1}, {5, 0}};  // clouds 0-1, rain 2, an empty layer; 3-4 in no range
        for (uint32_t l = 0; l < 3; ++l) {
            const uint32_t L = layers_at + l * 0xc8;
            b[L] = static_cast<uint8_t>(0xA0 + l);  // guid
            b[L + 0x10] = l == 1 ? 7 : 0xFF;
            b[L + 0x11] = 0xFF;
            b[L + 0x12] = ranges[l][0];
            b[L + 0x13] = ranges[l][1];
            putf(L + 0x18 + 0x28, l == 0 ? 0.0f : 1.0f);
        }
        const char* names[5] = {"clouds_few", "clouds_overcast", "rain", "debug_rain", "debug_blizzard"};
        uint32_t at_name = names_at;
        for (uint32_t i = 0; i < 5; ++i) {
            const uint32_t P = phen_at + i * 0xb0;
            b[P] = static_cast<uint8_t>(i + 1);
            const uint32_t len = static_cast<uint32_t>(std::strlen(names[i]));
            std::memcpy(&b[at_name], names[i], len);
            put32(P + 0x10, at_name - (P + 0x10));
            put32(P + 0x14, len);
            at_name += len + 3;
            putf(P + 0x28, i == 2 ? 0.3f : 1.0f);
            put64(P + 0x60, i == 1 ? 30000000000ll : 20000000000ll);  // despawn fade
            put64(P + 0x30, 120000000000ll);
            put64(P + 0x38, 300000000000ll);
            b[P + 0xa8] = i == 2 || i == 3 ? 1 : i == 4 ? 2 : 0;
        }
    }
    void put32(size_t at, uint32_t v) { std::memcpy(&b[at], &v, 4); }
    void put64(size_t at, int64_t v) { std::memcpy(&b[at], &v, 8); }
    void putf(size_t at, float v) { std::memcpy(&b[at], &v, 4); }
};

void weather_tests() {
    static_assert(sizeof(KilnTimeWeatherPhenomenon) == 112 && sizeof(KilnTimeWeatherLayer) == 72 &&
                  sizeof(KilnTimeWeatherRequest) == 24 && sizeof(KilnTimeWeatherResult) == 176,
                  "the v2 records keep their sizes (Kiln.Time mirrors them)");
    static_assert(offsetof(KilnTimeApi, weather_table) == offsetof(KilnTimeApi, time_scale_hold) + sizeof(void*) &&
                  offsetof(KilnTimeApi, weather_room) == offsetof(KilnTimeApi, weather_set) + sizeof(void*) &&
                  offsetof(KilnTimeApi, weather_changes) == 11 * sizeof(void*),  // v2's last member: 96 bytes with it (v3 after)
                  "v2 appends after time_scale_hold");
    static_assert(sizeof(KilnTimeWeatherChange) == 40 && offsetof(KilnTimeWeatherChange, seq) == 8 &&
                  offsetof(KilnTimeWeatherChange, now_ns) == 32, "the change record Kiln.Time mirrors");
    static_assert(offsetof(KilnTimeState, weather_choice_ready) == 6 && offsetof(KilnTimeState, hours) == 8,
                  "weather_choice_ready takes a reserved byte: the state keeps its layout");

    // The queue: a full one takes nothing and says so (a refusal for now, not "unavailable"); its room is exact.
    {
        struct Op { KilnOwner owner; int n; };
        WeatherQueue<Op> q;
        check(q.room() == 256, "an empty queue has room for 256");
        int pushed = 0;
        while (q.push({0, pushed}) == KILN_OK) ++pushed;
        check(pushed == 256 && q.room() == 0, "256 requests fit");
        check(q.push({0, 1}) == KILN_ERR_BUFFER_TOO_SMALL, "the 257th is refused as a full queue (KILN_ERR_BUFFER_TOO_SMALL)");
        check(q.take().size() == 256 && q.room() == 256, "the weather update takes them all");
        q.push({0, 1}); q.push({0, 2}); q.push({0, 3});
        std::vector<Op> old;
        q.expire([](Op x) { return x.n != 2; }, &old);
        check(old.size() == 2 && q.room() == 255, "expired requests leave the queue, the rest stay");
    }

    // A removed mod: its waiting requests leave the queue unrun, so the weather does not change for a mod that is gone.
    // Another mod's stay, in their order.
    {
        struct Op { KilnOwner owner; int n; };
        constexpr KilnOwner kept = 7101, removed = 7102;
        WeatherQueue<Op> q;
        q.push({kept, 1}); q.push({removed, 2}); q.push({kept, 3}); q.push({removed, 4});
        std::vector<Op> dropped;
        weather_drop_owner(q, removed, &dropped);
        const std::vector<Op> left = q.take();
        check(dropped.size() == 2 && dropped[0].n == 2 && dropped[1].n == 4, "a removed mod's waiting requests leave the queue unrun");
        check(left.size() == 2 && left[0].n == 1 && left[1].n == 3, "another mod's waiting requests stay, in their order");
        // The submitter already checked the owner, then the client thread retired it before the queue lock.
        std::thread observer([&] {
            kiln::retire::mark(removed);
            weather_drop_owner(q, removed, &dropped);
        });
        observer.join();
        check(q.push({removed, 5}) == KILN_ERR_REVOKED && q.room() == 256,
              "a request cannot enter the queue after the observer swept it");
    }

    // What a request leaves for the layer's next change: a release with now makes the game's coming roll Kiln's; a set
    // that follows on the layer supersedes it (its own change is recorded at once; the game's next roll is the game's).
    {
        WeatherMarks m;
        m.after_request(2, KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_NOW);
        check(m.take_resync(2) && m.kiln_next(2), "a release with now: the layer is taken as seen, the coming roll is Kiln's");
        m.after_request(2, KILN_TIME_WEATHER_HOLD);  // a timed or held set on the same layer, later in the queue
        check(!m.kiln_next(2), "a set after a release with now: the game's later natural roll is the game's, not Kiln's");
        m.after_request(3, KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_NOW);
        m.after_request(3, KILN_TIME_WEATHER_RELEASE);
        check(m.kiln_next(3), "a release without now after one with now: the coming roll is still Kiln's");
        m.after_reset(4);
        check(m.kiln_next(0) && m.kiln_next(3) && !m.kiln_next(4), "a reset: the next roll of every layer is Kiln's");
        m.after_request(1, 0);
        check(!m.kiln_next(1) && !m.take_resync(1), "a set after a reset supersedes it on that layer");
        m.roll_seen(0);
        check(!m.kiln_next(0), "the roll seen: the mark is spent");
    }

    // The changes, in order: A, B, A on one layer in one update are two changes; a restart (another instance) is one.
    {
        WeatherChanges c;
        check(!c.note(1, 2, 10, false, false, 100), "the first look at a layer only remembers it");
        check(!c.note(1, 2, 10, false, false, 110), "no change, no record");
        check(c.note(1, 3, 11, true, true, 120) && c.note(1, 2, 12, true, false, 120), "A then B then A: two records");
        check(c.note(1, 2, 13, false, false, 130), "the same phenomenon with a new instance (a restart) is a change");
        c.resync(1, -1, 0);
        check(!c.note(1, -1, 0, false, false, 131), "a layer Kiln emptied, taken as seen: no record of its own");
        check(c.note(1, 4, 14, true, false, 140), "the roll after it is the change");
        check(c.last_seq() == 4, "four changes, numbered in order");
        KilnTimeWeatherChange out[8]{};
        uint32_t n = 0;
        check(c.read(0, out, 8, sizeof out[0], &n) == KILN_OK && n == 4, "all four read back");
        check(out[0].seq == 1 && out[0].before == 2 && out[0].after == 3 && out[0].by_kiln == 1 && out[0].held == 1 &&
              out[1].before == 3 && out[1].after == 2 && out[1].held == 0, "first B (held, Kiln's), then A again");
        check(out[2].before == 2 && out[2].after == 2 && out[2].instance_before == 12 && out[2].instance_after == 13 &&
              out[2].by_kiln == 0, "the restart keeps its instances");
        check(out[3].before == -1 && out[3].after == 4 && out[3].now_ns == 140, "after an emptied layer, the roll");
        check(c.read(2, out, 1, sizeof out[0], &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 2 && out[0].seq == 3,
              "after a seq, oldest first; a short buffer says how many there are");
        check(c.read(0, out, 8, sizeof out[0] - 1, &n) == KILN_ERR_INVALID_ARGUMENT, "a record size below the v2 record is refused");
        c.forget();
        check(!c.note(1, 3, 20, false, false, 200) && c.last_seq() == 4, "a new world's first look only remembers");
        for (int i = 0; i < 600; ++i) c.note(0, i % 2, static_cast<uint32_t>(i), false, false, i);
        check(c.read(0, out, 1, sizeof out[0], &n) == KILN_ERR_BUFFER_TOO_SMALL && n == WeatherChanges::kKeep &&
              out[0].seq == c.last_seq() - WeatherChanges::kKeep + 1, "the newest 512 are kept: a slow reader sees a gap");
        check(!c.note(64, 1, 1, false, false, 0), "no layer past the table");
    }
    // 1.0: who made each change (weather_change_owner; WeatherChangedEvent.By)
    {
        WeatherChanges c;
        c.note(1, 2, 10, false, false, 1);          // the first look
        c.note(1, 3, 11, true, false, 2, 11);       // an owner's choice
        c.note(1, 4, 12, false, false, 3, 11);      // the game's own roll, whatever is passed
        KilnOwner by = 99;
        check(c.by_of(1, &by) == KILN_OK && by == 11, "a change names the owner whose request made it");
        check(c.by_of(2, &by) == KILN_OK && by == 0, "the game's own roll names none");
        by = 99;
        check(c.by_of(3, &by) == KILN_ERR_NOT_FOUND && by == 0 && c.by_of(0, &by) == KILN_ERR_NOT_FOUND, "no such change");
        check(c.by_of(1, nullptr) == KILN_ERR_INVALID_ARGUMENT, "a null owner is refused");
        for (int i = 0; i < 600; ++i) c.note(0, i % 2, static_cast<uint32_t>(i), true, false, i, 22);
        check(c.by_of(1, &by) == KILN_ERR_NOT_FOUND && c.by_of(c.last_seq(), &by) == KILN_OK && by == 22,
              "kept with the newest 512, and no longer");
        WeatherMarks m;
        m.after_request(0, KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_NOW, 33);
        m.after_reset(2, 44);
        check(m.next_by(0) == 44 && m.next_by(1) == 44, "the roll a reset asks for is the resetting owner's");
        m.after_request(1, KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_NOW, 33);
        check(m.next_by(1) == 33, "and the one a release with now asks for is the releasing owner's");
    }
    uint8_t c = 0;
    check(weather_choice(5, 5, 1, &c) && c == 0, "a phenomenon in the layer's range is its offset in the range");
    check(weather_choice(-1, 5, 1, &c) && c == 1, "nothing is the range's count");
    check(weather_choice(-1, 13, 0, &c) && c == 0, "nothing on a layer without phenomena");
    check(!weather_choice(6, 5, 1, &c) && !weather_choice(4, 5, 1, &c) && !weather_choice(-2, 5, 1, &c),
          "outside the range (the game's debug entries) is refused");
    check(weather_current(0, 9, 1) == 9 && weather_current(1, 9, 1) == -1 && weather_current(~0ull, 9, 1) == -2,
          "the layer's choice field reads as table index, nothing, or none");
    check(weather_request_flags_ok(0, 0) && weather_request_flags_ok(KILN_TIME_WEATHER_HOLD, 0) &&
          weather_request_flags_ok(KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_NOW, 0), "set, hold, release now");
    check(!weather_request_flags_ok(0, -1) && !weather_request_flags_ok(0x80, 0) &&
          !weather_request_flags_ok(KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_HOLD, 0) &&
          !weather_request_flags_ok(KILN_TIME_WEATHER_NOW, 0), "a negative duration and contradicting flags are refused");
    FakeWeather w;
    check(weather_layout_ok(w.o), "the 26430253 layout is accepted");
    WeatherTableOffsets bad = w.o;
    bad.phenomenon_stride = 0xb8;
    check(!weather_layout_ok(bad), "another phenomenon size switches choosing off (no field is guessed)");
    std::vector<uint8_t> table(8 * sizeof(KilnTimeWeatherPhenomenon));
    const uint32_t n = weather_fill_table(w.b.data(), w.o, table.data(), 8, sizeof(KilnTimeWeatherPhenomenon));
    auto at_t = [&](uint32_t i) { KilnTimeWeatherPhenomenon p; std::memcpy(&p, &table[i * sizeof p], sizeof p); return p; };
    check(n == 5, "the table has every phenomenon");
    check(std::strcmp(at_t(0).name, "clouds_few") == 0 && at_t(0).layer == 0 && std::strcmp(at_t(2).name, "rain") == 0 &&
          at_t(2).layer == 1 && at_t(2).effect == 1 && at_t(2).probability > 0.29f && at_t(2).probability < 0.31f,
          "names, layers, effect and weight come from the records");
    check(at_t(3).layer == 0xFF && at_t(4).layer == 0xFF && at_t(4).effect == 2, "entries in no range have no layer");
    check(at_t(1).duration_min_ns == 120000000000ll && at_t(1).duration_max_ns == 300000000000ll && at_t(1).guid[0] == 2,
          "durations and guid");
    check(weather_fill_table(w.b.data(), w.o, table.data(), 2, sizeof(KilnTimeWeatherPhenomenon)) == 5,
          "a short buffer still reports the table's size");
    KilnTimeWeatherLayer l{};
    check(weather_fill_layer(w.b.data(), w.o, 1, &l) && l.first == 2 && l.count == 1 && l.restrict_mask == 7 &&
          l.exclude_mask == 0xFF && l.guid[0] == 0xA1 && l.nothing_probability == 1.0f, "a layer's range, masks and nothing weight");
    check(!weather_fill_layer(w.b.data(), w.o, 3, &l), "no layer past the table");
    check(weather_fade(w.b.data(), w.o, 0, 1) == 30000000000ll && weather_fade(w.b.data(), w.o, 1, 0) == 20000000000ll,
          "the fade of the chosen phenomenon is added to a mod's duration");
    check(weather_fade(w.b.data(), w.o, 1, 1) == 0 && weather_fade(w.b.data(), w.o, 9, 0) == 0,
          "nothing (no fade in the fake) and a missing layer add nothing");
}

// The Gate's worldState (lane G9): a pin of the clock's speed (generation 1, ARM/DISARM) sits above the old API's hold
// (Time.SetSpeed: the old stack), and the time of day the Gate writes in seconds wraps into one day.
void gate_stack_tests() {
    reset_scale_state();
    float applied = -99;
    int calls = 0;
    auto apply = [&](float v) { applied = v; ++calls; return true; };
    check(effective_scale_hold() == -1, "no hold: the game decides");
    check(gate_scale_arm(5, apply) && applied == 5 && effective_scale_hold() == 5, "a Gate pin holds the clock at once");
    float request = 1;
    check(!scale_request(true, 5, &request) && request == 5, "while pinned the game's own speed changes are refused");
    calls = 0;
    check(change_scale(0, apply) && calls == 0 && g_scale_hold == 0 && effective_scale_hold() == 5,
          "an old Time.SetSpeed under a pin is kept beneath it (the clock stays at the pin)");
    check(change_scale(-1, apply) && calls == 0 && g_scale_hold == -1 && effective_scale_hold() == 5,
          "an old release under a pin changes nothing on the clock");
    change_scale(2, apply);
    calls = 0;
    check(gate_scale_disarm(apply) && calls == 1 && applied == 2 && effective_scale_hold() == 2,
          "the pin goes: the old hold beneath it comes back");
    check(gate_scale_arm(0, apply) && effective_scale_hold() == 0, "a second pin");
    change_scale(-1, apply);
    calls = 0;
    check(gate_scale_disarm(apply) && calls == 0 && effective_scale_hold() == -1,
          "the pin goes with no old hold: nothing applied (the Gate writes the value beneath), the game decides again");
    check(!gate_scale_arm(NAN, apply) && !gate_scale_arm(-1, apply) && !gate_scale_arm(1001, apply), "a pin takes 0..1000");
    check(!gate_scale_arm(3, [](float) { return false; }) && effective_scale_hold() == -1, "a failed game call arms nothing");
    gate_scale_arm(7, apply);
    scale_world_event(KILN_WORLD_STOPPING, 1, false);
    check(effective_scale_hold() == -1, "a stopped world ends the pin too (the Gate re-arms its saved holds at load)");
    check(tod_hours_of_seconds(43200) == 12 && tod_hours_of_seconds(90000) == 1 && tod_hours_of_seconds(-3600) == 23 &&
              tod_hours_of_seconds(86400) == 0,
          "seconds after midnight wrap into one day (add 3600 at 23:30 is 00:30)");
    check(tod_seconds_of_hours(12.5) == 45000, "and back to seconds");
}

// worldState.timeScale in the Gate's journal (review of G9): the speed is a float32, so the old setter's note, the game's
// own change and the binder's answers carry the shortest decimal a read gives (1.7, not 1.70000004768). The removal of a
// mod that set Time.SetSpeed(1.7) compares its note with a read: unequal, it was taken for the game's change ("drifted")
// and the mod's speed stayed. A request the hold turned into Kiln's own speed is no game change.
void gate_scale_journal_tests() {
    check(scale_value(1.7f) == 1.7 && scale_value(0.25f) == 0.25 && scale_value(5.0f) == 5.0 && scale_value(1.0f / 3.0f) != 1.0 / 3.0 &&
              static_cast<float>(scale_value(1.0f / 3.0f)) == 1.0f / 3.0f,
          "the clock's speed journals as its float32's shortest decimal (1.7f is 1.7) and round-trips");
    const ScaleNote n = scale_note(1.7f, 2.2f);
    check(n.before == 1.7 && n.after == 2.2, "Time.SetSpeed(2.2) after 1.7: noted 1.7 -> 2.2 (what a read gives)");
    check(scale_note(1.7f, -1.0f).after == 1.0, "a release is noted as the game's speed 1");
    double game = 0;
    check(scale_game_change(1.0f, 1.7f, -1.0f, &game) && game == 1.7, "the game's own change (players sleeping) journals 1.7");
    check(!scale_game_change(1.0f, 5.0f, 5.0f, &game), "a request the hold turned into Kiln's speed is no game change");
    check(!scale_game_change(1.7f, 1.7f, -1.0f, &game), "a request for the speed it already runs: none");
}

// v4 (0.2.0-dev.32.12): the game client's own clock, the client world's g38_daytime::Daytime (the object the HUD's
// player_daytime_ui reads and client_update_daytime writes every client step). The bytes as the game lays them out on
// every client build in sigdb (time/daytime.*: scale +0x20, counter +0x24, day start +0x28, night start +0x30, day
// length +0x38, night length +0x40, tod +0x48, is_day +0x58); the test takes them as data, as kiln.time takes sigdb's.
struct FakeDaytime {
    uint8_t b[0x70] = {};
    ClientClockFields f{};
    FakeDaytime() {
        f.scale = 0x20; f.counter = 0x24; f.day_start = 0x28; f.night_start = 0x30; f.day_length = 0x38;
        f.night_length = 0x40; f.tod = 0x48; f.is_day = 0x58;
    }
    void put64(int64_t at, int64_t v) { std::memcpy(&b[at], &v, 8); }
    void set(double hours, double day_start, double night_start, double day_s, double night_s, float scale, uint8_t day,
             uint32_t counter) {
        put64(f.tod, static_cast<int64_t>(hours * 3.6e12));
        put64(f.day_start, static_cast<int64_t>(day_start * 3.6e12));
        put64(f.night_start, static_cast<int64_t>(night_start * 3.6e12));
        put64(f.day_length, static_cast<int64_t>(day_s * 1e9));
        put64(f.night_length, static_cast<int64_t>(night_s * 1e9));
        std::memcpy(&b[f.scale], &scale, 4);
        std::memcpy(&b[f.counter], &counter, 4);
        b[f.is_day] = day;
    }
};

void local_clock_tests() {
    LocalClock local;
    KilnTimeClientState s{};
    s.hours = 6;
    s.day_start_hours = 6;
    s.night_start_hours = 22;
    s.day_length_s = 160;
    s.night_length_s = 40;
    int writes = 0;
    int64_t game = 1000000000000LL, sync = 10;
    const auto step = [&] {
        local.step(100, sync, game, s, 0.05, [&](int64_t to) { game = to; ++writes; return true; });
    };
    step();
    check(writes == 0 && !local.wanted(), "local clock: no writes without a request");
    KilnHandle a = 0, b = 0, later = 0;
    check(local.take(1001, NAN, &a) == KILN_ERR_INVALID_ARGUMENT &&
          local.take(1001, 24, &a) == KILN_ERR_INVALID_ARGUMENT, "local clock: hours are finite and below 24");
    check(local.take(1001, 12, &a) == KILN_OK && a, "local clock: noon hold");
    step();
    check(game == 1060000000000LL && writes == 1, "local clock: noon maps to 60 seconds into the day");
    s.hours = 12;
    step();
    auto view = local.view(s);
    check(view.shown_hours == 12 && view.true_hours == 6 && view.holder == 1001, "local clock: shown versus true");
    ++sync;
    game = 1200000000000LL;
    step();
    check(game == 1260000000000LL, "local clock: apply the shift to a fresh sync before the display recomputes");
    check(local.take(1002, 0, &b) == KILN_OK, "local clock: second owner");
    step();
    check(game == 1370000000000LL, "local clock: midnight, unequal lengths");
    s.hours = 0;
    local.retire(1002);
    step();
    check(game == 1260000000000LL, "local clock: retiring the newest reveals the earlier hour");
    s.hours = 12;
    check(local.take(1001, 12, &later) == KILN_OK && later != a &&
          local.drop(1001, a) == KILN_ERR_NOT_FOUND && local.drop(1002, later) == KILN_ERR_NOT_FOUND,
          "local clock: old or foreign lease cannot release its replacement");
    check(local.drop(1001, later) == KILN_OK, "local clock: release");
    step();
    check(game > 1260000000000LL && game < 1262000000000LL && local.view(s).catching_up,
          "local clock: advance toward the next day's true time without jumping back");
    for (int i = 0; i < 200 && local.wanted(); ++i) step();
    check(!local.wanted() && game == 1200000000000LL, "local clock: restores latest sync exactly at wrap");
    local.take(1003, 0, &a);
    step();
    check(local.close(100, sync, game, [&](int64_t to) { game = to; return true; }) && game == 1200000000000LL &&
          !local.wanted(), "local clock: world stop restores and drops leases");
    local.take(1004, 12, &a);
    step();
    game = 555;
    local.close(100, sync + 1, game, [&](int64_t to) { game = to; return true; });
    check(game == 555 && !local.wanted(), "local clock: never clobber a later sync");
}

void client_clock_tests() {
    static_assert(offsetof(KilnTimeApi, client_get) == offsetof(KilnTimeApi, set_time_scale_by) + sizeof(void*),
                  "v4 appends client_get after set_time_scale_by");
    static_assert(sizeof(KilnTimeClientState) == 160 && offsetof(KilnTimeClientState, is_day) == 4 &&
                  offsetof(KilnTimeClientState, game_client) == 5 &&
                  offsetof(KilnTimeClientState, hours) == 8 && offsetof(KilnTimeClientState, time_scale) == 48 &&
                  offsetof(KilnTimeClientState, change_counter) == 52 && offsetof(KilnTimeClientState, step) == 56 &&
                  offsetof(KilnTimeClientState, detail) == 64,
                  "the client record Kiln.Time mirrors");

    FakeDaytime d;
    d.set(19.5, 6.0, 18.0, 1800, 720, 1.0f, 0, 7);
    KilnTimeClientState s{};
    const char* why = client_clock_of(d.b, sizeof d.b, d.f, 42, &s);
    check(!why && s.hours == 19.5 && !s.is_day && s.day_start_hours == 6.0 && s.night_start_hours == 18.0 &&
              s.day_length_s == 1800 && s.night_length_s == 720 && s.time_scale == 1.0f && s.change_counter == 7 &&
              s.step == 42 && s.size == sizeof s && s.detail[0] == 0,
          "a joined client's clock at 19:30 (night, day 06:00-18:00, 30/12 min, scale 1, counter 7) reads as the HUD has it");
    d.set(9.25, 6.0, 22.0, 3600, 600, 20.0f, 1, 3);
    check(!client_clock_of(d.b, sizeof d.b, d.f, 43, &s) && s.hours == 9.25 && s.is_day == 1 && s.night_start_hours == 22.0 &&
              s.time_scale == 20.0f,
          "another server's settings (day 06:00-22:00, sleeping at 20x) come through as they are");

    // what is no clock yet: a client world before its first step or the server's first sync holds zeros
    FakeDaytime zero;
    KilnTimeClientState keep{};
    keep.hours = 5.0;
    why = client_clock_of(zero.b, sizeof zero.b, zero.f, 1, &keep);
    check(why && std::strstr(why, "no day phase") && keep.hours == 5.0, "an all-zero Daytime is no clock (no day phase yet); nothing written");
    d.set(24.0, 6.0, 18.0, 1800, 720, 1.0f, 0, 1);
    check(client_clock_of(d.b, sizeof d.b, d.f, 1, &keep) != nullptr, "a time of day of 24 h or more is refused");
    d.set(12.0, 6.0, 18.0, 0, 0, 1.0f, 1, 1);
    check(client_clock_of(d.b, sizeof d.b, d.f, 1, &keep) != nullptr, "no day and night lengths: refused");
    d.set(12.0, 6.0, 18.0, 1800, 720, NAN, 1, 1);
    check(client_clock_of(d.b, sizeof d.b, d.f, 1, &keep) != nullptr, "a speed that is not a number: refused");
    d.set(12.0, 6.0, 18.0, 1800, 720, 1.0f, 1, 1);
    d.put64(d.f.day_length, INT64_MAX);
    d.put64(d.f.night_length, 1);
    check(!client_clock_of(d.b, sizeof d.b, d.f, 1, &s), "positive lengths need no overflowing signed sum");
    d.set(12.0, 6.0, 18.0, 1800, 720, 1.0f, 2, 1);
    check(client_clock_of(d.b, sizeof d.b, d.f, 1, &s) != nullptr, "a non-boolean day flag is refused");
    d.set(12.0, 6.0, 18.0, 1800, 720, 1.0f, 1, 1);
    FakeDaytime far;
    far.f.is_day = 0x70;  // a layout that reaches past the copied object
    check(client_clock_of(d.b, sizeof d.b, far.f, 1, &keep) != nullptr && keep.hours == 5.0,
          "an offset past the copied bytes is refused, never read");

    // the copy readers get on any thread: the last good read of this client world, gone with the world
    ClientClock c;
    KilnTimeClientState out{};
    out.size = sizeof out;
    check(c.get(&out) == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "no client world") && out.game_client == 1,
          "before a client world ran: unavailable, and the detail says why (a game client: one can come)");
    d.set(19.5, 6.0, 18.0, 1800, 720, 1.0f, 0, 7);
    KilnTimeClientState fresh{};
    client_clock_of(d.b, sizeof d.b, d.f, 42, &fresh);
    c.publish(fresh);
    out = KilnTimeClientState{};
    out.size = sizeof out;
    check(c.get(&out) == KILN_OK && out.hours == 19.5 && out.step == 42 && out.detail[0] == 0, "a published read is what get returns");
    c.skip("the client world's clock has no day phase yet");
    check(c.get(&out) == KILN_OK && out.hours == 19.5 && out.step == 42,
          "a step without a good read keeps the last good one of the same world");
    check(c.get(&out, false) == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "world.lifecycle"),
          "losing the destroy hook invalidates an already published clock");
    check(c.get(&out) == KILN_ERR_UNAVAILABLE, "restoring lifecycle cannot resurrect the old copy");
    c.publish(fresh);
    check(c.get(&out) == KILN_OK, "after recovery a new good read can publish again");
    c.clear("the client world stopped");
    check(c.get(&out) == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "stopped"), "a stopped client world takes its clock along");
    c.skip("no g38_daytime::Daytime in the client world");
    check(c.get(&out) == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "Daytime"), "with no read yet the last skip is the detail");
    check(c.get(nullptr) == KILN_ERR_INVALID_ARGUMENT, "no record: invalid argument");
    ClientClock server;
    server.set_game_client(false);
    server.clear("not a game client: a dedicated server has no client world");
    check(server.get(&out) == KILN_ERR_UNAVAILABLE && out.game_client == 0 && std::strstr(out.detail, "dedicated server"),
          "a dedicated server says it never has one (game_client 0), so Kiln.Time can name the wrong side");
    KilnTimeClientState small{};
    small.size = 8;
    check(c.get(&small) == KILN_ERR_INVALID_ARGUMENT, "a record smaller than v4's: invalid argument");
    struct { KilnTimeClientState state; uint64_t tail; } extended{};
    extended.state.size = sizeof extended;
    extended.tail = UINT64_MAX;
    check(c.get(&extended.state) == KILN_ERR_UNAVAILABLE && extended.state.size == sizeof(KilnTimeClientState) &&
              extended.tail == UINT64_MAX, "a larger caller keeps its tail and learns the written prefix size");

    ClientClock concurrent;
    std::atomic<bool> done{false};
    std::thread writer([&] {
        for (uint32_t i = 1; i <= 20'000; ++i) {
            KilnTimeClientState next{};
            next.size = sizeof next;
            next.step = next.change_counter = i;
            next.hours = next.day_length_s = static_cast<double>(i);
            concurrent.publish(next);
        }
        done.store(true);
    });
    bool torn = false;
    do {
        out.size = sizeof out;
        if (concurrent.get(&out) == KILN_OK && (out.hours != out.step || out.day_length_s != out.step ||
                                               out.change_counter != out.step)) torn = true;
    } while (!done.load());
    writer.join();
    check(!torn && concurrent.get(&out) == KILN_OK && out.step == 20'000,
          "concurrent client reads observe one whole snapshot, never mixed fields");
}
}
// 1.0: a hold for each owner, of the clock's speed and of each weather layer. The newest wins; when it ends the one
// beneath comes back; a release or an unload ends only the caller's own.
void owner_hold_tests() {
    static_assert(offsetof(KilnTimeApi, time_scale_holder) == offsetof(KilnTimeApi, client_get) + sizeof(void*) &&
                  offsetof(KilnTimeApi, time_scale_held_by) == offsetof(KilnTimeApi, time_scale_holder) + sizeof(void*) &&
                  offsetof(KilnTimeApi, release_time_scales) == offsetof(KilnTimeApi, time_scale_held_by) + sizeof(void*) &&
                  offsetof(KilnTimeApi, weather_holder) == offsetof(KilnTimeApi, release_time_scales) + sizeof(void*) &&
                  offsetof(KilnTimeApi, weather_change_owner) == offsetof(KilnTimeApi, weather_holder) + sizeof(void*) &&
                  offsetof(KilnTimeApi, reset_weather_by) == offsetof(KilnTimeApi, weather_change_owner) + sizeof(void*),
                  "v5 appends the owner functions after client_get");
    static_assert(KILN_TIME_VERSION == 7u, "v5 is the holds with an owner, v6 the client weather, v7 local time");
    constexpr KilnOwner A = 11, B = 22, C = 33, D = 44;
    reset_scale_state();
    float applied = -99;
    int calls = 0;
    auto apply = [&](float v) { applied = v; ++calls; return true; };
    check(change_scale(0.5f, apply, A) && change_scale(3, apply, B) && applied == 3 && g_scale_hold == 3 && scale_holder() == B,
          "two owners hold the clock: the newest wins");
    check(scale_held_by(A) == 0.5f && scale_held_by(B) == 3 && scale_held_by(C) == -1, "each owner's own hold is read back");
    check(change_scale(-1, apply, B) && applied == 0.5f && g_scale_hold == 0.5f && scale_holder() == A,
          "the newest one's release brings the one beneath back");
    change_scale(3, apply, B);
    calls = 0;
    check(change_scale(-1, apply, C) && g_scale_hold == 3 && scale_held_by(A) == 0.5f && applied == 3,
          "a release by an owner that holds nothing ends no one else's");
    check(change_scale(-1, apply, A) && g_scale_hold == 3 && scale_holder() == B, "a release beneath the top ends the caller's only");
    change_scale(0.5f, apply, A);
    check(g_scale_hold == 0.5f && scale_holder() == A, "holding again makes it the newest");
    change_scale(3, apply, B);
    change_scale(3, apply, C);
    change_scale(0.5f, apply, A);  // three owners: B, C, A
    check(change_scale(-1, apply, C) && g_scale_hold == 0.5f && scale_held_by(B) == 3 && scale_held_by(C) == -1,
          "three owners, the middle one released: the newest stays");
    check(change_scale(-1, apply, A) && applied == 3 && scale_holder() == B, "... and the oldest comes back after it");
    change_scale(0.5f, apply, A);
    check(!change_scale(-1, [](float) { return false; }, A) && g_scale_hold == 0.5f && scale_held_by(A) == 0.5f,
          "a release the game refused keeps the hold");

    // an unload: its own hold goes, the one beneath is followed from the next step
    g_scale_retired = 0;
    check(retire_scale_hold(A) && g_scale_hold == 3 && scale_holder() == B && g_scale_retired.load() == A,
          "the newest owner is removed: the one beneath comes back");
    g_scale_retired = 0;
    change_scale(2, apply, C);
    check(retire_scale_hold(B) && g_scale_hold == 2 && !g_scale_retired.load(), "removing an owner beneath changes nothing on the clock");
    check(!retire_scale_hold(B) && !retire_scale_hold(D) && g_scale_hold == 2, "removing an owner that holds nothing: nothing");
    check(retire_scale_hold(C) && g_scale_hold == -1 && g_scale_retired.load() == C && scale_holder() == 0,
          "the last holder is removed: the game decides again, from the next step");

    // everyone's (admin tools)
    change_scale(0, apply, A);
    change_scale(7, apply, B);
    check(!release_all_scales([](float) { return false; }) && g_scale_hold == 7, "a refused release of all keeps them");
    check(release_all_scales(apply) && applied == 1 && g_scale_hold == -1 && scale_held_by(A) == -1 && scale_held_by(B) == -1,
          "release_time_scales ends every owner's");

    // under a Gate pin: the owners' holds are kept beneath it
    reset_scale_state();
    change_scale(0.5f, apply, A);
    gate_scale_arm(5, apply, C);
    calls = 0;
    change_scale(3, apply, B);
    check(calls == 0 && effective_scale_hold() == 5 && scale_holder() == C, "under a pin the pin's owner is the holder");
    check(retire_scale_hold(B) && g_scale_hold == 0.5f && effective_scale_hold() == 5, "a removal beneath the pin leaves the clock");
    check(gate_scale_disarm(apply) && applied == 0.5f && scale_holder() == A, "the pin goes: the newest hold that is left");
    check(release_all_scales(apply) && g_scale_hold == -1, "none left");

    // a removed owner takes no new hold (a call that raced its removal)
    kiln::retire::mark(D);
    change_scale(9, apply, D);
    check(g_scale_hold == -1 && scale_held_by(D) == -1, "no hold for a removed owner");
    reset_scale_state();

    // weather layers: the same, per layer
    constexpr uint32_t L = 2;
    clear_holds();
    weather_hold_set(L, A, 0, 10);
    weather_hold_set(L, B, 1, 11);
    weather_hold_set(L + 1, A, 2, 12);
    KilnOwner holder = 0;
    int32_t own = 0;
    weather_holder_of(L, A, &holder, &own);
    check(g_hold[L] == 1 && holder == B && own == 10, "two owners hold a layer: the newest wins, each reads its own");
    weather_holder_of(L, C, &holder, &own);
    check(holder == B && own == -2, "an owner that holds nothing there");
    check(weather_hold_release(L, C) == WeatherAfter::Other && g_hold[L] == 1 && g_reroll == 0,
          "a release by an owner that holds nothing changes nothing");
    check(weather_hold_release(L, B) == WeatherAfter::Beneath && g_hold[L] == 0 && g_reroll == (uint64_t{1} << L),
          "the newest release brings the hold beneath back at the next update");
    g_reroll = 0;
    weather_hold_set(L, B, 1, 11);
    check(weather_hold_release(L, A) == WeatherAfter::Other && g_hold[L] == 1 && g_hold[L + 1] == 2 && g_reroll == 0,
          "a release beneath the top, on its layer only");
    weather_hold_set(L, A, 0, 10);
    check(weather_hold_release(L, A, false) == WeatherAfter::Beneath && g_hold[L] == 1 && g_reroll == 0,
          "a timed choice of the owner runs its time before the hold beneath returns");
    weather_hold_set(L, A, 0, 10);
    check(retire_weather_holds(A) == 2 && g_hold[L] == 1 && g_hold[L + 1] == kNoHold && g_reroll == (uint64_t{1} << L),
          "an owner is removed: its holds alone, on every layer; the one beneath comes back");
    // what the ended hold chose is rolled away at once; a choice with a duration that runs over the holds is not
    int16_t from[kMaxWeatherLayers] = {};
    uint64_t forced = take_rerolls(from);
    check(forced == (uint64_t{1} << L) && g_reroll == 0 && reroll_due(forced, L, from, 0) && !reroll_due(forced, L, from, 3) &&
              !reroll_due(forced, L + 1, from, 0) && !reroll_due(forced, L, from, ~uint64_t{0}),
          "the hold beneath returns at once only where the ended hold's choice still runs");
    check(take_rerolls(from) == 0, "a reroll is taken once");
    weather_hold_set(L, C, 2, 12);
    weather_hold_set(L, A, 0, 10);
    weather_hold_release(L, A);
    weather_hold_release(L, C);
    forced = take_rerolls(from);
    check(g_hold[L] == 1 && reroll_due(forced, L, from, 0) && !reroll_due(forced, L, from, 2),
          "two holds end between two updates: the layer still runs the first one's choice");
    weather_hold_release_all(L);
    weather_holder_of(L, B, &holder, &own);
    check(g_hold[L] == kNoHold && holder == 0 && own == -2, "release of everyone's ends every hold of the layer");
    weather_hold_set(L, D, 1, 11);
    check(g_hold[L] == kNoHold, "no weather hold for a removed owner");
    weather_hold_set(L, B, 1, 11);
    clear_holds();
    check(g_hold[L] == kNoHold && g_reroll == 0, "a closed world ends them all");
    check(weather_request_flags_ok(KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_EVERYONE, 0) &&
              !weather_request_flags_ok(KILN_TIME_WEATHER_EVERYONE, 0) &&
              !weather_request_flags_ok(KILN_TIME_WEATHER_HOLD | KILN_TIME_WEATHER_EVERYONE, 0),
          "everyone's goes with a release only");
}

// client_weather's copy (v6): the last sample, and a revision that goes up only when a reader would see something else
void client_weather_tests() {
    static_assert(offsetof(KilnTimeApi, client_weather) == offsetof(KilnTimeApi, reset_weather_by) + sizeof(void*),
                  "v6 appends client_weather after v5's last member");
    static_assert(offsetof(KilnTimeApi, set_local) == offsetof(KilnTimeApi, client_weather) + sizeof(void*));
    static_assert(sizeof(KilnTimeApi) == offsetof(KilnTimeApi, get_local) + sizeof(void*) && sizeof(KilnTimeLocalState) == 48);
    static_assert(sizeof(KilnTimeClientWeather) == 124, "the record Kiln.Time mirrors");
    ClientWeatherCopy w;
    KilnTimeClientWeather out{};
    out.size = sizeof out;
    check(w.get(&out) == KILN_ERR_UNAVAILABLE && out.game_client == 1 && out.revision == 0 && std::strstr(out.detail, "no client world"),
          "before a client world ran: unavailable, revision 0, and why");
    const float dry[4] = {1.0f, 0.0f, 0.0f, 0.0f};
    w.publish(dry);
    auto read = [&] {
        out = KilnTimeClientWeather{};
        out.size = sizeof out;
        return w.get(&out);
    };
    check(read() == KILN_OK && out.clear == 1.0f && out.revision == 1 && out.detail[0] == 0, "the first sample is revision 1");
    const float drizzle[4] = {0.995f, 0.005f, 0.0f, 0.0f};
    w.publish(drizzle);
    check(read() == KILN_OK && out.rain == 0.005f && out.revision == 1, "a move under 0.01 is readable and keeps the revision");
    const float drizzle2[4] = {0.989f, 0.011f, 0.0f, 0.0f};
    w.publish(drizzle2);
    check(read() == KILN_OK && out.revision == 2, "small moves add up against the last revision's values");
    const float nearly[4] = {0.0f, 0.0f, 0.4999f, 0.5001f};
    const float other[4] = {0.0f, 0.0f, 0.5001f, 0.4999f};
    w.publish(nearly);
    check(read() == KILN_OK && out.revision == 3, "snow and blizzard");
    w.publish(other);
    check(read() == KILN_OK && out.revision == 4 && out.snow > out.blizzard, "another strongest kind is a change, however small");
    w.clear("no local player yet");
    check(read() == KILN_ERR_UNAVAILABLE && out.revision == 5 && out.clear == 0.0f && std::strstr(out.detail, "local player"),
          "the read stopping is a change, and the weights are zero");
    w.clear("the client world stopped");
    check(read() == KILN_ERR_UNAVAILABLE && out.revision == 5, "still stopped: no new revision");
    w.publish(dry);
    check(read() == KILN_OK && out.revision == 6, "the read starting again is a change");
    const float bad[4] = {std::numeric_limits<float>::quiet_NaN(), 0.0f, 0.0f, 0.0f};
    w.publish(bad);
    check(read() == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "not one kiln.time reads"), "a sample that is not a number is refused");
    const float big[4] = {0.0f, 2.0f, 0.0f, 0.0f};
    w.publish(big);
    check(read() == KILN_ERR_UNAVAILABLE, "a share over 1 is refused");
    w.publish(dry);
    check(w.get(&out, false) == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "world.lifecycle"),
          "losing the destroy hook invalidates the sample");
    check(w.get(nullptr) == KILN_ERR_INVALID_ARGUMENT, "no record: invalid argument");
    KilnTimeClientWeather small{};
    small.size = 8;
    check(w.get(&small) == KILN_ERR_INVALID_ARGUMENT, "a record smaller than v6's: invalid argument");
    // nothing is sampled before somebody uses it; a status row only looks
    ClientWeatherCopy unused;
    auto look = [&](ClientWeatherCopy& copy, uint8_t only) {
        out = KilnTimeClientWeather{};
        out.size = sizeof out;
        out.look_only = only;
        return copy.get(&out);
    };
    check(look(unused, 1) == KILN_ERR_UNAVAILABLE && !unused.wanted() && std::strstr(out.detail, "no mod reads it yet"),
          "a look says that nobody uses it, and starts nothing");
    check(look(unused, 0) == KILN_ERR_UNAVAILABLE && unused.wanted() && std::strstr(out.detail, "no client world"),
          "a mod's first read starts it");
    check(look(unused, 1) == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "no client world"), "then the look has the reason");
    ClientWeatherCopy cannot;
    cannot.never("this game build cannot");
    check(look(cannot, 1) == KILN_ERR_UNAVAILABLE && std::strstr(out.detail, "this game build cannot"),
          "a build without the read says so, used or not");
    ClientWeatherCopy server;
    server.set_game_client(false);
    server.clear("not a game client: a dedicated server has no local player");
    check(server.get(&out) == KILN_ERR_UNAVAILABLE && out.game_client == 0, "a dedicated server says it has no local player");
}

int main() {
    local_clock_tests();
    // An old caller's prefix has exactly the old layout; the added pointers never change get/set/weather offsets.
    struct OldApi { KilnServiceHeader header; decltype(KilnTimeApi::get) get;
        decltype(KilnTimeApi::set_time_of_day) set; decltype(KilnTimeApi::reset_weather) weather; };
    static_assert(sizeof(OldApi) == offsetof(KilnTimeApi, set_time_scale));
    static_assert(offsetof(OldApi, weather) == offsetof(KilnTimeApi, reset_weather));
    // v3 (the Gate, lane G9): the owner setters at the tail, after v2's last member
    static_assert(offsetof(KilnTimeApi, set_time_of_day_by) == offsetof(KilnTimeApi, weather_changes) + sizeof(void*) &&
                  offsetof(KilnTimeApi, set_time_scale_by) == offsetof(KilnTimeApi, set_time_of_day_by) + sizeof(void*),
                  "v3 appends set_time_of_day_by and set_time_scale_by after weather_changes (v4 after them)");
    check(!valid_scale(NAN) && !valid_scale(INFINITY) && !valid_scale(-INFINITY) && !valid_scale(1001), "scale rejects all non-finite and oversized values");
    check(valid_scale(-1) && valid_scale(0) && valid_scale(1000), "release, stopped and maximum scales accepted");
    reset_scale_state();
    float applied = -99;
    auto apply = [&](float v) { applied = v; return true; };
    check(change_scale(0, apply) && applied == 0 && g_scale_hold == 0, "stopped publishes only after a successful game call");
    float request = 100;
    check(!scale_request(true, 0, &request) && request == 0, "sleep cannot advance a stopped clock or bump its counter");
    request = 100;
    check(scale_request(false, 1, &request) && request == 100, "client/prediction world keeps the game's sleep speed");
    check(change_scale(28, apply) && g_scale_hold == 28, "fast cycle holds the requested speed");
    request = 100;
    check(!scale_request(true, 28, &request) && request == 28, "sleep cannot re-anchor an already-fast clock");
    check(!change_scale(0, [](float) { return false; }) && g_scale_hold == 28, "failed set preserves the previous hold");
    check(!change_scale(-1, [](float) { return false; }) && g_scale_hold == 28, "failed release preserves the previous hold");
    check(change_scale(-1, apply) && applied == 1 && g_scale_hold == -1, "normal releases at speed one and lets sleep take over");
    request = 100;
    check(scale_request(true, 1, &request) && request == 100, "sleep resumes after normal");
    change_scale(0, apply);
    g_scale_refused = 42;
    g_scale_logged_refusal = true;
    scale_world_event(KILN_WORLD_STOPPING, 1, false);
    check(g_scale_hold == -1 && g_scale_refused == 0 && !g_scale_logged_refusal, "stopping a world clears hold and refusal state");
    scale_world_event(KILN_WORLD_STARTED, 2, true);
    check(g_scale_hold == -1, "restarting after a stop keeps the new clock normal");
    change_scale(28, apply);
    scale_world_event(KILN_WORLD_STARTED, 3, false);
    check(g_scale_hold == -1, "a missed stop event cannot carry the hold into another world");
    std::atomic<bool> done{false}, bad{false};
    std::thread reader([&] { while (!done) { float v = g_scale_hold.load(); if (v != -1 && v != 0 && v != 28) bad = true; } });
    for (int i = 0; i < 100000; ++i) { change_scale(i & 1 ? 0 : 28, apply); reset_scale_state(); }
    done = true;
    reader.join();
    check(!bad, "concurrent hold reads observe only whole published values");
    weather_tests();
    gate_stack_tests();
    gate_scale_journal_tests();
    client_clock_tests();
    client_weather_tests();
    owner_hold_tests();
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}
