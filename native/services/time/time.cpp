// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.time's part: the clock and the weather; its old setters are front-ends that note their callers)
// gate: raw-function weather.sampleAt is called by address on the client's own update: the Gate's typed call is for the tick thread.
// kiln.time: time of day on the server world, a weather re-roll, and (v2) choosing the weather.
//
// Game objects (docs/re/time.md):
//  - g38_daytime::Daytime (0x70 B, one per world; the server's is authoritative). It stores an anchor {ecsTime,
//    gameTime, timeScale} and a change counter; the time of day is derived from game time once per sim step by the
//    server_update_daytime program. Kiln captures the object when the game calls setTimeOfDay on it, which it does
//    while creating the server game (07:00) and again when it loads the savegame (the saved time).
//  - The GameServer's ServerInfo sender copies the anchor into ServerInfoMessage.daytimeSync whenever the counter
//    differs from the value it sent last (GameServer+0x17C4): that is how a change reaches clients. Kiln hooks the
//    sender only to observe that.
//  - WeatherSystem (server, mode 0): layers {nextPhenomenonTime, currentPhenomenon, currentInstance, previousInstance}.
//    Kiln captures it from WeatherSystem_update, which the GameServer frame calls after the sim step.
// Everything that writes runs on the tick thread (Pre or Post): the Daytime readers and the weather update run in
// the same thread's frame, before (programs inside the step) or after (weather) Kiln's handlers, never concurrently.
// v4 (since 0.2.0-dev.32.12): on a game client, the client world's own Daytime (client_update_daytime advances it every
// client step from the server's sync; the HUD reads it) is copied at the end of each client-world step on the
// main thread, for client_get: a joined client's time of day, a vanilla server's too.
#ifndef KILN_TIME_HOST_TEST
#include <windows.h>
#include <intrin.h>
#endif

#include <atomic>
#include <climits>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <shared_mutex>
#include <utility>
#include <vector>

#include "kiln_api.h"
#ifndef KILN_TIME_HOST_TEST
#include "game_functions/settings.g.h"
#include "game_functions/time.g.h"
#include "game_functions/weather.g.h"
#include "game_functions/world.g.h"
#include "world_state.h"
#include "wind.h"  // kiln.wind, a table of its own
#endif
#include "../client_reads_internal.h"
#include "../owner_retire.h"
#include "services/kiln_time.h"
#include "local_clock.h"
#ifndef KILN_TIME_HOST_TEST
#include "services/kiln_client.h"
#endif
#include "include/kiln_worldstate.h"  // kiln_worldstate_float_value (portable)
#include "../play_clock.h"

namespace {

// A hold for each owner (1.0): Time.SetSpeed and a held weather layer are one entry per owner. The newest wins; when it
// ends (released, or its owner revoked: a mod unloading) the one beneath comes back. Owner 0: callers that name none
// (Kiln's own, a native caller of the old setters).
template <class V>
struct OwnerHolds {
    struct Entry {
        KilnOwner owner;
        V value;
    };
    std::vector<Entry> list;  // oldest first: the last one wins
    const Entry* top() const { return list.empty() ? nullptr : &list.back(); }
    const Entry* of(KilnOwner owner) const {
        for (const Entry& e : list)
            if (e.owner == owner) return &e;
        return nullptr;
    }
    const Entry* top_without(KilnOwner owner) const {  // the one that comes back when this owner's hold ends
        for (size_t i = list.size(); i-- > 0;)
            if (list[i].owner != owner) return &list[i];
        return nullptr;
    }
    bool erase(KilnOwner owner) {
        return std::erase_if(list, [owner](const Entry& e) { return e.owner == owner; }) != 0;
    }
    void set(KilnOwner owner, const V& value) {
        erase(owner);
        list.push_back({owner, value});
    }
};
std::mutex g_holds_mu;  // the stacks below; never held while calling the game

// Session state for the bound server clock; negative means the game decides, including sleep acceleration.
OwnerHolds<float> g_speed_holds;
std::atomic<float> g_scale_hold{-1.0f};  // the top of g_speed_holds (-1: none), for reads without the lock
// The holder's owner went and the speed to follow changed: the next Pre applies it (0: nothing to follow).
std::atomic<KilnOwner> g_scale_retired{0};
std::atomic<KilnOwner> g_gate_scale_owner{0};
std::atomic<uint64_t> g_scale_refused{0};
std::atomic<bool> g_scale_logged_refusal{false};
// The Gate's pin of worldState.timeScale (lane G9; generation 1, inline cadence: ARM/DISARM). It sits above the old API's
// holds (g_scale_hold, the newest Time.SetSpeed: the old stack, DESIGN 2.4); the clock follows the top one. Negative: none.
std::atomic<float> g_gate_scale{-1.0f};

bool valid_scale(float scale) { return std::isfinite(scale) && scale <= 1000.0f; }

// The speed the clock is held at (-1: the game decides): the Gate's pin, else the old hold.
float effective_scale_hold() {
    const float g = g_gate_scale.load();
    return g >= 0.0f ? g : g_scale_hold.load();
}

void reset_scale_state() {
    {
        std::lock_guard lock(g_holds_mu);
        g_speed_holds.list.clear();
        g_scale_hold.store(-1.0f);
    }
    g_scale_retired.store(0);
    g_gate_scale_owner.store(0);
    g_gate_scale.store(-1.0f);
    g_scale_refused.store(0);
    g_scale_logged_refusal.store(false);
}

void scale_world_event(uint32_t event, uint64_t session, bool closed) {
    if (event == KILN_WORLD_STOPPING || (event == KILN_WORLD_STARTED && session > 1 && !closed)) reset_scale_state();
}

// Publish a hold only after the game accepted the change. Failed changes/releases preserve the previous state.
// The old API's holds (Time.SetSpeed, set_time_scale), one per owner: `scale` < 0 ends this owner's alone, and the clock
// takes the newest that is left. Under a Gate pin they are kept beneath it, and the clock stays at the pin.
template <typename Apply>
bool change_scale(float scale, Apply apply, KilnOwner owner = 0) {
    if (!valid_scale(scale)) return false;
    float target = scale;  // the newest wins
    if (scale < 0.0f) {
        std::lock_guard lock(g_holds_mu);
        const auto* next = g_speed_holds.top_without(owner);
        target = next ? next->value : -1.0f;
    }
    const bool pinned = g_gate_scale.load() >= 0.0f;
    if (!pinned && !(target < 0.0f && g_scale_hold.load() < 0.0f) && !apply(target < 0.0f ? 1.0f : target)) return false;
    {
        std::lock_guard lock(g_holds_mu);
        if (scale < 0.0f) g_speed_holds.erase(owner);
        else if (!kiln::retire::gone(owner)) g_speed_holds.set(owner, scale);  // under the lock: no hold for a removed owner
        g_scale_hold.store(g_speed_holds.top() ? g_speed_holds.top()->value : -1.0f);
    }
    g_scale_logged_refusal.store(false);
    g_scale_refused.store(0);
    return true;
}

// release_time_scales: every owner's hold ends (admin tools). A Gate pin stays.
template <typename Apply>
bool release_all_scales(Apply apply) {
    if (g_gate_scale.load() < 0.0f && g_scale_hold.load() >= 0.0f && !apply(1.0f)) return false;
    {
        std::lock_guard lock(g_holds_mu);
        g_speed_holds.list.clear();
        g_scale_hold.store(-1.0f);
    }
    g_scale_logged_refusal.store(false);
    g_scale_refused.store(0);
    return true;
}

// The owner is gone (a mod unloaded): its hold goes, no game call here (the next Pre follows). True: it held one.
bool retire_scale_hold(KilnOwner owner) {
    std::lock_guard lock(g_holds_mu);
    const float before = g_scale_hold.load();
    if (!g_speed_holds.erase(owner)) return false;
    const float now = g_speed_holds.top() ? g_speed_holds.top()->value : -1.0f;
    g_scale_hold.store(now);
    if (now != before) g_scale_retired.store(owner);
    return true;
}

// Who the clock's held speed comes from: the Gate pin's mod, else the newest holder's (0: none, or one that names none).
KilnOwner scale_holder() {
    if (g_gate_scale.load() >= 0.0f) return g_gate_scale_owner.load();
    std::lock_guard lock(g_holds_mu);
    return g_speed_holds.top() ? g_speed_holds.top()->owner : 0;
}

// What this owner holds itself (-1: nothing).
float scale_held_by(KilnOwner owner) {
    std::lock_guard lock(g_holds_mu);
    const auto* e = g_speed_holds.of(owner);
    return e ? e->value : -1.0f;
}

// The Gate's pin (BIND_ARM of worldState.timeScale): the clock runs at it from now on. False: not 0..1000, or the game's
// call failed (nothing armed).
template <typename Apply>
bool gate_scale_arm(float scale, Apply apply, KilnOwner owner = 0) {
    if (!std::isfinite(scale) || scale < 0.0f || scale > 1000.0f) return false;
    if (effective_scale_hold() != scale && !apply(scale)) return false;
    g_gate_scale.store(scale);
    g_gate_scale_owner.store(owner);
    g_scale_logged_refusal.store(false);
    g_scale_refused.store(0);
    return true;
}

// The pin goes (BIND_DISARM): the old hold beneath it comes back; with none the game decides again (the Gate then writes the
// value beneath the pin itself, when the field still holds what the pin left).
template <typename Apply>
bool gate_scale_disarm(Apply apply) {
    g_gate_scale.store(-1.0f);
    g_gate_scale_owner.store(0);
    const float old = g_scale_hold.load();
    return old < 0.0f || apply(old);
}

// Sleep may ask for a different speed on every step. Do not re-anchor/bump the sync counter while already held.
bool scale_request(bool server, float current, float* requested) {
    const float hold = effective_scale_hold();
    if (!server || hold < 0.0f) return true;
    *requested = hold;
    return current != hold;
}

// worldState.timeScale in the Gate's journal (review of G9): the game keeps the speed as a float32, and the Gate compares
// a note, the game's change and a read of the field: all three carry the shortest decimal a read gives (1.7, not
// 1.70000004768). A Time.SetSpeed(1.7) noted with the float's long value was taken for the game's change at its mod's
// removal ("drifted") and its speed stayed.
double scale_value(float f) { return kiln_worldstate_float_value(f); }
struct ScaleNote {
    double before, after;
};
// an old setter's change (a release: the game's speed, 1)
ScaleNote scale_note(float before, float scale) { return {scale_value(before), scale < 0.0f ? 1.0 : scale_value(scale)}; }
// The daytime speed setter's call: the speed the game itself chose (players sleeping) for the journal. False: Kiln holds the
// clock (the request became Kiln's own speed: no game change), or the speed stays.
bool scale_game_change(float current, float requested, float hold, double* out) {
    if (hold >= 0.0f || requested == current) return false;
    *out = scale_value(requested);
    return true;
}

// worldState.timeOfDay is seconds after midnight; kiln.time sets hours (wrapped into one day).
double tod_hours_of_seconds(double s) {
    double h = std::fmod(s / 3600.0, 24.0);
    if (h < 0) h += 24.0;
    return h >= 24.0 ? 0.0 : h;
}
double tod_seconds_of_hours(double h) { return h * 3600.0; }

// ---- choosing the weather (v2, since 0.2.0-dev.27; docs/re/time.md "Choosing the weather"): what needs no game call --

// Where the game's WeatherSystemResource keeps its tables (captured from the start of a phenomenon: sigdb
// @time.weather_table) and the layer state's current-phenomenon field.
struct WeatherTableOffsets {
    int64_t res_layers = -1, res_phenomena = -1, layer_stride = -1, phenomenon_stride = -1, layer_first = -1,
            layer_count = -1, layer_nothing = -1, layer_phenomenon = -1;
};
// Fields of the two records that no code Kiln captures reads (the reflected layouts of WeatherSystemPhenomenonResource,
// 176 bytes, and WeatherSystemLayerResource, 200 bytes; kfc `types --show`). Used only while the captured strides are
// those sizes.
constexpr int64_t kPhenGuid = 0x00, kPhenName = 0x10, kPhenProbability = 0x28, kPhenFlags = 0x2c, kPhenDurMin = 0x30,
                  kPhenDurMax = 0x38, kPhenDespawnFade = 0x60, kPhenEffect = 0xa8, kLayerGuid = 0x00, kLayerRestrict = 0x10,
                  kLayerExclude = 0x11;
constexpr int16_t kNoHold = INT16_MIN;
constexpr uint32_t kMaxWeatherLayers = 64;

bool weather_layout_ok(const WeatherTableOffsets& o) {
    return o.phenomenon_stride == 0xb0 && o.layer_stride == 0xc8 && o.layer_nothing == 0x18 && o.layer_first >= 0x10 &&
           o.layer_first < 0x18 && o.layer_count == o.layer_first + 1 && o.res_layers > 0 && o.res_layers < 0x100 &&
           o.res_phenomena > 0 && o.res_phenomena < 0x100 && o.layer_phenomenon > 0 && o.layer_phenomenon < 0x18;
}

// A BlobArray / BlobString field {i32 offset from the field, u32 count}: its first element, or null when empty.
const uint8_t* blob_at(const uint8_t* field, uint32_t* count) {
    int32_t rel = 0;
    std::memcpy(&rel, field, 4);
    std::memcpy(count, field + 4, 4);
    return rel && *count ? field + rel : nullptr;
}

// The game's choice byte for a request: a table index inside the layer's range, or -1 for the layer's "nothing" (the
// choice equal to the range's count). False for anything else.
bool weather_choice(int32_t phenomenon, uint8_t first, uint8_t count, uint8_t* choice) {
    if (phenomenon == -1) {
        *choice = count;
        return true;
    }
    if (phenomenon < first || phenomenon >= first + count) return false;
    *choice = static_cast<uint8_t>(phenomenon - first);
    return true;
}

// What a layer runs from its current-phenomenon field (the choice, stored as a qword): a table index, -1 for nothing,
// -2 when no choice is stored (after a reset, before the roll).
int32_t weather_current(uint64_t raw, uint8_t first, uint8_t count) {
    if (raw < count) return first + static_cast<int32_t>(raw);
    if (raw == count) return -1;
    return -2;
}

// The phenomenon table of a resource into `out` (`cap` records, `stride` bytes apart). Returns the table's size.
uint32_t weather_fill_table(const uint8_t* res, const WeatherTableOffsets& o, uint8_t* out, uint32_t cap, uint32_t stride) {
    uint32_t nl = 0, np = 0;
    const uint8_t* layers = blob_at(res + o.res_layers, &nl);
    const uint8_t* phen = blob_at(res + o.res_phenomena, &np);
    if (!phen) return 0;
    for (uint32_t i = 0; i < np && i < cap; ++i) {
        const uint8_t* p = phen + static_cast<uint64_t>(i) * o.phenomenon_stride;
        KilnTimeWeatherPhenomenon r{};
        r.size = sizeof r;
        r.index = static_cast<uint16_t>(i);
        r.layer = 0xFF;
        for (uint32_t l = 0; layers && l < nl && l < kMaxWeatherLayers; ++l) {
            const uint8_t* L = layers + static_cast<uint64_t>(l) * o.layer_stride;
            if (i >= L[o.layer_first] && i < static_cast<uint32_t>(L[o.layer_first]) + L[o.layer_count]) {
                r.layer = static_cast<uint8_t>(l);
                break;
            }
        }
        std::memcpy(r.guid, p + kPhenGuid, 16);
        std::memcpy(&r.probability, p + kPhenProbability, 4);
        std::memcpy(&r.flags, p + kPhenFlags, 4);
        std::memcpy(&r.duration_min_ns, p + kPhenDurMin, 8);
        std::memcpy(&r.duration_max_ns, p + kPhenDurMax, 8);
        r.effect = p[kPhenEffect];
        uint32_t len = 0;
        if (const uint8_t* name = blob_at(p + kPhenName, &len)) {
            const uint32_t n = len < sizeof r.name - 1 ? len : static_cast<uint32_t>(sizeof r.name - 1);
            std::memcpy(r.name, name, n);
        }
        std::memcpy(out + static_cast<uint64_t>(i) * stride, &r, sizeof r);
    }
    return np;
}

// The table's part of a layer's record (range, masks, guid, the weight of nothing). False: no such layer.
bool weather_fill_layer(const uint8_t* res, const WeatherTableOffsets& o, uint32_t i, KilnTimeWeatherLayer* l) {
    uint32_t nl = 0;
    const uint8_t* layers = blob_at(res + o.res_layers, &nl);
    if (!layers || i >= nl) return false;
    const uint8_t* L = layers + static_cast<uint64_t>(i) * o.layer_stride;
    l->index = static_cast<uint8_t>(i);
    l->first = L[o.layer_first];
    l->count = L[o.layer_count];
    l->restrict_mask = L[kLayerRestrict];
    l->exclude_mask = L[kLayerExclude];
    std::memcpy(l->guid, L + kLayerGuid, 16);
    std::memcpy(&l->nothing_probability, L + o.layer_nothing + kPhenProbability, 4);
    return true;
}

// The despawn fade time of the phenomenon a choice starts (the layer's nothing for choice == count). The game rolls the
// layer's next phenomenon that long before the end of a run (next = now + duration - fade), so Kiln adds it to a mod's
// duration: the layer is rolled again `duration` after the start, and the fade-out follows.
int64_t weather_fade(const uint8_t* res, const WeatherTableOffsets& o, uint32_t layer, uint8_t choice) {
    uint32_t nl = 0, np = 0;
    const uint8_t* layers = blob_at(res + o.res_layers, &nl);
    const uint8_t* phen = blob_at(res + o.res_phenomena, &np);
    if (!layers || layer >= nl) return 0;
    const uint8_t* L = layers + static_cast<uint64_t>(layer) * o.layer_stride;
    const uint8_t* rec = nullptr;
    if (choice == L[o.layer_count]) rec = L + o.layer_nothing;
    else if (phen && static_cast<uint32_t>(L[o.layer_first]) + choice < np)
        rec = phen + static_cast<uint64_t>(L[o.layer_first] + choice) * o.phenomenon_stride;
    int64_t fade = 0;
    if (rec) std::memcpy(&fade, rec + kPhenDespawnFade, 8);
    return fade > 0 && fade < 3'600'000'000'000ll ? fade : 0;
}

bool weather_request_flags_ok(uint32_t flags, int64_t duration) {
    if (flags & ~(KILN_TIME_WEATHER_HOLD | KILN_TIME_WEATHER_RELEASE | KILN_TIME_WEATHER_NOW | KILN_TIME_WEATHER_EVERYONE))
        return false;
    if ((flags & KILN_TIME_WEATHER_EVERYONE) && !(flags & KILN_TIME_WEATHER_RELEASE)) return false;
    if (duration < 0) return false;
    if (flags & KILN_TIME_WEATHER_RELEASE) return !(flags & KILN_TIME_WEATHER_HOLD);
    return !(flags & KILN_TIME_WEATHER_NOW);
}

// The held weather, one hold per owner and layer (as the speed). choice: the offset in the layer's range the roll starts;
// phenomenon: the same as a table index (or nothing), for reads without the game's table. g_hold is the top of each
// stack, what the held roll follows; g_gate_hold (the Gate's pins) lies above it.
struct WeatherPick {
    int16_t choice;
    int32_t phenomenon;
};
OwnerHolds<WeatherPick> g_weather_holds[kMaxWeatherLayers];
std::atomic<int16_t> g_hold[kMaxWeatherLayers];
std::atomic<int16_t> g_gate_hold[kMaxWeatherLayers];
std::atomic<KilnOwner> g_gate_weather_owner[kMaxWeatherLayers];
std::atomic<uint64_t> g_reroll{0};  // layers whose holder went and the hold beneath comes back: rolled at the next update
int16_t g_reroll_from[kMaxWeatherLayers];  // under g_holds_mu: the choice of the hold that ended, which the layer ran
int16_t effective_hold(uint32_t layer) {
    const int16_t g = g_gate_hold[layer].load();
    return g != kNoHold ? g : g_hold[layer].load();
}

void weather_top_locked(uint32_t layer) {
    const auto* t = g_weather_holds[layer].top();
    g_hold[layer].store(t ? t->value.choice : kNoHold);
}

void weather_hold_set(uint32_t layer, KilnOwner owner, int16_t choice, int32_t phenomenon) {
    std::lock_guard lock(g_holds_mu);
    if (kiln::retire::gone(owner)) return;  // under the lock: no hold for a removed owner
    g_weather_holds[layer].set(owner, {choice, phenomenon});
    weather_top_locked(layer);
}

// After one owner's hold on a layer ended. Free: nobody holds the layer. Beneath: the ended hold was the one followed,
// and the one beneath it comes back (at the next update). Other: another owner's hold is followed as before.
enum class WeatherAfter : uint8_t { Free, Beneath, Other };
// reroll false: the caller's own timed choice runs its time first, then the roll follows the hold beneath
WeatherAfter weather_hold_release(uint32_t layer, KilnOwner owner, bool reroll = true) {
    std::lock_guard lock(g_holds_mu);
    auto& h = g_weather_holds[layer];
    const auto* top = h.top();
    const bool was_top = top && top->owner == owner;
    const int16_t ended = was_top ? top->value.choice : kNoHold;
    h.erase(owner);
    weather_top_locked(layer);
    if (!h.top()) return WeatherAfter::Free;
    if (!was_top) return WeatherAfter::Other;
    if (reroll && g_gate_hold[layer].load() == kNoHold) {
        const uint64_t bit = uint64_t{1} << layer;
        if (!(g_reroll.fetch_or(bit) & bit)) g_reroll_from[layer] = ended;  // several ended since the last update: the first one's runs
    }
    return WeatherAfter::Beneath;
}

// The layers to roll before their time, and what each ran for the hold that ended (the weather update; no lock when none).
uint64_t take_rerolls(int16_t (&from)[kMaxWeatherLayers]) {
    if (!g_reroll.load()) return 0;
    std::lock_guard lock(g_holds_mu);
    std::copy(std::begin(g_reroll_from), std::end(g_reroll_from), from);
    return g_reroll.exchange(0);
}

// Rolled before its time: the layer still runs what the ended hold chose. Anything else there is a choice with a duration
// (another owner's, over the holds): it runs its time, and its end follows the hold that is left.
bool reroll_due(uint64_t forced, uint32_t layer, const int16_t* from, uint64_t current) {
    return ((forced >> layer) & 1) && from[layer] >= 0 && current == static_cast<uint64_t>(from[layer]);
}

void weather_hold_release_all(uint32_t layer) {
    std::lock_guard lock(g_holds_mu);
    g_weather_holds[layer].list.clear();
    weather_top_locked(layer);
}

// The owner is gone: its holds on every layer go. Returns how many it had.
uint32_t retire_weather_holds(KilnOwner owner) {
    uint32_t n = 0;
    for (uint32_t i = 0; i < kMaxWeatherLayers; ++i) {
        {
            std::lock_guard lock(g_holds_mu);
            if (!g_weather_holds[i].of(owner)) continue;
        }
        weather_hold_release(i, owner);
        ++n;
    }
    return n;
}

// Who the layer's hold comes from (0: nobody, or a caller that names none), and what `owner` itself holds there (a table
// index, KILN_TIME_WEATHER_NOTHING, or -2: nothing of its own).
void weather_holder_of(uint32_t layer, KilnOwner owner, KilnOwner* holder, int32_t* own) {
    std::lock_guard lock(g_holds_mu);
    const auto* top = g_weather_holds[layer].top();
    *holder = g_gate_hold[layer].load() != kNoHold ? g_gate_weather_owner[layer].load() : top ? top->owner : 0;
    const auto* mine = g_weather_holds[layer].of(owner);
    *own = mine ? mine->value.phenomenon : -2;
}

void clear_holds() {
    std::lock_guard lock(g_holds_mu);
    for (uint32_t i = 0; i < kMaxWeatherLayers; ++i) {
        g_weather_holds[i].list.clear();
        g_hold[i].store(kNoHold);
        g_gate_hold[i].store(kNoHold);
        g_gate_weather_owner[i].store(0);
    }
    g_reroll.store(0);
}

constexpr uint32_t kWeatherQueueMax = 256;

// The ordered changes of what each layer runs (KilnTimeWeatherChange, WeatherChangedEvent). The weather update looks at
// the layers before, between and after Kiln's requests and the game's roll; each difference from what it saw last is
// one record, so A then B then A in one update is two changes, and a restart (the same phenomenon, another instance)
// is one. Any thread (one lock; the update and the tick thread never hold it while calling the game).
class WeatherChanges {
public:
    static constexpr int32_t kUnseen = INT32_MIN;
    static constexpr size_t kKeep = 512;

    // A layer as it is now. The first look at a layer (or after forget) only remembers it. True: a change was recorded.
    // `by`: the owner whose request made Kiln's change (kept only with by_kiln; weather_change_owner reads it).
    bool note(uint32_t layer, int32_t phen, uint32_t instance, bool by_kiln, bool held, int64_t now, KilnOwner by = 0) {
        if (layer >= kMaxWeatherLayers) return false;
        std::lock_guard lock(mu_);
        Seen& was = seen_[layer];
        const bool first = was.phen == kUnseen;
        const Seen before = was;
        was = {phen, instance};
        if (first || (before.phen == phen && before.instance == instance)) return false;
        KilnTimeWeatherChange c{};
        c.size = sizeof c;
        c.layer = static_cast<uint8_t>(layer);
        c.by_kiln = by_kiln ? 1 : 0;
        c.held = held ? 1 : 0;
        c.seq = ++seq_;
        c.before = before.phen;
        c.after = phen;
        c.instance_before = before.instance;
        c.instance_after = instance;
        c.now_ns = now;
        ring_.push_back(c);
        by_.push_back(by_kiln ? by : 0);
        if (ring_.size() > kKeep) {
            const auto over = static_cast<std::ptrdiff_t>(ring_.size() - kKeep);
            ring_.erase(ring_.begin(), ring_.begin() + over);
            by_.erase(by_.begin(), by_.begin() + over);
        }
        return true;
    }

    // Takes the layer's state as seen without a record (Kiln emptied it and the game rolls it next: that roll is the change).
    void resync(uint32_t layer, int32_t phen, uint32_t instance) {
        if (layer >= kMaxWeatherLayers) return;
        std::lock_guard lock(mu_);
        if (seen_[layer].phen != kUnseen) seen_[layer] = {phen, instance};
    }

    // The world closed: the next world's first look only remembers.
    void forget() {
        std::lock_guard lock(mu_);
        for (Seen& x : seen_) x = {};
    }

    uint64_t last_seq() {
        std::lock_guard lock(mu_);
        return seq_;
    }

    KilnResult read(uint64_t after, KilnTimeWeatherChange* out, uint32_t cap, uint32_t item_size, uint32_t* count) {
        if (count) *count = 0;
        if (!count || (cap && !out) || item_size < sizeof(KilnTimeWeatherChange)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        uint32_t n = 0;
        for (const KilnTimeWeatherChange& c : ring_) {
            if (c.seq <= after) continue;
            if (n < cap) std::memcpy(reinterpret_cast<uint8_t*>(out) + static_cast<size_t>(n) * item_size, &c, sizeof c);
            ++n;
        }
        *count = n;
        return n > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    }

    // Who made change `seq`: the ring's seqs are one after another.
    KilnResult by_of(uint64_t seq, KilnOwner* out) {
        if (!out) return KILN_ERR_INVALID_ARGUMENT;
        *out = 0;
        std::lock_guard lock(mu_);
        if (ring_.empty() || seq < ring_.front().seq || seq > ring_.back().seq) return KILN_ERR_NOT_FOUND;
        *out = by_[static_cast<size_t>(seq - ring_.front().seq)];
        return KILN_OK;
    }

private:
    struct Seen {
        int32_t phen = kUnseen;
        uint32_t instance = 0;
    };
    std::mutex mu_;
    Seen seen_[kMaxWeatherLayers];
    std::vector<KilnTimeWeatherChange> ring_;
    std::vector<KilnOwner> by_;  // as ring_, one each
    uint64_t seq_ = 0;
};

// Per layer, what Kiln's requests leave for the layer's next recorded change. resync: Kiln emptied the layer (a release with
// now, a reset) and the game rolls it next: take the emptied state as seen, with no record of its own. kiln_next: that
// roll is Kiln's doing (WeatherChangedEvent.ByKiln). A request that sets the layer supersedes both: its own change is
// recorded at once, and the game's next roll of it is the game's own. A release without now leaves them as they are.
class WeatherMarks {
public:
    void after_request(uint32_t layer, uint32_t flags, KilnOwner by = 0) {
        if (layer >= kMaxWeatherLayers) return;
        if (!(flags & KILN_TIME_WEATHER_RELEASE)) {
            resync_[layer].store(false);
            kiln_next_[layer].store(false);
        } else if (flags & KILN_TIME_WEATHER_NOW) {
            resync_[layer].store(true);
            next_by_[layer].store(by);
            kiln_next_[layer].store(true);
        }
    }
    void after_reset(uint32_t layers, KilnOwner by = 0) {
        for (uint32_t i = 0; i < layers && i < kMaxWeatherLayers; ++i) {
            resync_[i].store(true);
            next_by_[i].store(by);
            kiln_next_[i].store(true);
        }
    }
    bool take_resync(uint32_t layer) { return layer < kMaxWeatherLayers && resync_[layer].exchange(false); }
    bool kiln_next(uint32_t layer) const { return layer < kMaxWeatherLayers && kiln_next_[layer].load(); }
    KilnOwner next_by(uint32_t layer) const { return layer < kMaxWeatherLayers ? next_by_[layer].load() : 0; }
    void roll_seen(uint32_t layer) {
        if (layer < kMaxWeatherLayers) kiln_next_[layer].store(false);
    }
    void clear() {
        for (auto& x : resync_) x.store(false);
        for (auto& x : kiln_next_) x.store(false);
    }

private:
    std::atomic<bool> resync_[kMaxWeatherLayers]{};
    std::atomic<bool> kiln_next_[kMaxWeatherLayers]{};
    std::atomic<KilnOwner> next_by_[kMaxWeatherLayers]{};
};

// The queue of weather_set requests: at most kWeatherQueueMax; a full queue takes nothing (a refusal for now).
template <class Op>
class WeatherQueue {
public:
    KilnResult push(const Op& op) {
        std::lock_guard lock(mu_);
        // Either the observer still has to sweep this queue, or it marked the owner before we got here.
        if (kiln::retire::gone(op.owner)) return KILN_ERR_REVOKED;
        if (ops_.size() >= kWeatherQueueMax) return KILN_ERR_BUFFER_TOO_SMALL;
        ops_.push_back(op);
        return KILN_OK;
    }
    uint32_t room() {
        std::lock_guard lock(mu_);
        return static_cast<uint32_t>(kWeatherQueueMax - ops_.size());
    }
    std::vector<Op> take() {
        std::vector<Op> v;
        std::lock_guard lock(mu_);
        v.swap(ops_);
        return v;
    }
    // Pre: the ones waiting longer than `older` end (out); the rest stay.
    template <class F>
    void expire(F&& too_old, std::vector<Op>* out) {
        std::lock_guard lock(mu_);
        for (auto it = ops_.begin(); it != ops_.end();) {
            if (!too_old(*it)) {
                ++it;
                continue;
            }
            out->push_back(*it);
            it = ops_.erase(it);
        }
    }

private:
    std::mutex mu_;
    std::vector<Op> ops_;
};

// A removed mod (owner_retire.h): its waiting requests leave the queue unrun (out), so the weather does not change for a
// mod that is gone. on_owner_retiring ends them as dropped: the next Pre still completes a Gate ticket, which is Kiln's.
template <class Op>
void weather_drop_owner(WeatherQueue<Op>& q, KilnOwner owner, std::vector<Op>* out) {
    q.expire([owner](const Op& op) { return op.owner == owner; }, out);
}

// ---- the game client's own clock (v4, since 0.2.0-dev.32.12; docs/re/time.md "The client's clock"): what needs no game
// memory. The client world's g38_daytime::Daytime is copied as bytes at the end of each client step; these turn the copy
// into a clock (offsets: sigdb's time/daytime.*, the server's names, which every client build resolves too).
struct ClientClockFields {
    int64_t tod = -1, day_start = -1, night_start = -1, day_length = -1, night_length = -1, scale = -1, is_day = -1,
            counter = -1;
};
constexpr int64_t kClientDayNs = 86'400'000'000'000;

// The clock in `bytes` (n of them, the Daytime from its start), read at the end of client step `step`. nullptr: *out holds
// it; else why it is no clock, and *out is untouched. A client world before its first step, or before the server's daytime
// sync reached it, holds no day phase: refused, never guessed.
const char* client_clock_of(const uint8_t* bytes, size_t n, const ClientClockFields& f, uint64_t step,
                            KilnTimeClientState* out) {
    const auto inside = [n](int64_t off, size_t w) { return off >= 0 && static_cast<uint64_t>(off) + w <= n; };
    if (!bytes || !inside(f.tod, 8) || !inside(f.day_start, 8) || !inside(f.night_start, 8) || !inside(f.day_length, 8) ||
        !inside(f.night_length, 8) || !inside(f.scale, 4) || !inside(f.is_day, 1) || !inside(f.counter, 4))
        return "the Daytime layout reaches past the copied object";
    const auto i64 = [bytes](int64_t off) { int64_t v; std::memcpy(&v, bytes + off, 8); return v; };
    const int64_t tod = i64(f.tod), day = i64(f.day_start), night = i64(f.night_start), dl = i64(f.day_length),
                  nl = i64(f.night_length);
    float scale;
    uint32_t counter;
    std::memcpy(&scale, bytes + f.scale, 4);
    std::memcpy(&counter, bytes + f.counter, 4);
    if (day < 0 || night > kClientDayNs || day >= night) return "the client world's clock has no day phase yet";
    if (tod < 0 || tod >= kClientDayNs) return "the client world's time of day is outside 0..24 h";
    if (dl < 0 || nl < 0 || (dl == 0 && nl == 0)) return "the client world's clock has no day and night lengths yet";
    if (!std::isfinite(scale) || scale < 0.0f) return "the client world's clock speed is not a speed";
    if (bytes[f.is_day] > 1) return "the client world's day phase flag is not a boolean";
    KilnTimeClientState s{};
    s.size = sizeof s;
    s.is_day = bytes[f.is_day] ? 1 : 0;
    s.hours = static_cast<double>(tod) / 3.6e12;
    s.day_start_hours = static_cast<double>(day) / 3.6e12;
    s.night_start_hours = static_cast<double>(night) / 3.6e12;
    s.day_length_s = static_cast<double>(dl) / 1e9;
    s.night_length_s = static_cast<double>(nl) / 1e9;
    s.time_scale = scale;
    s.change_counter = counter;
    s.step = step;
    *out = s;
    return nullptr;
}

// The copy client_get answers from (any thread): the last good read of the running client world, or why there is none.
// The client world's thread publishes or skips at the end of each step; its STARTED and STOPPING clear it.
class ClientClock {
public:
    // set once at the start (kiln_plugin_main): whether this process is a game client
    void set_game_client(bool on) { game_client_.store(on ? 1 : 0); }
    void publish(const KilnTimeClientState& s) {
        std::lock_guard lock(mu_);
        last_ = s;
        last_.detail[0] = 0;
        have_ = true;
    }
    // no good read at this step: a clock of this world stays; without one the reason is the detail
    void skip(const char* why) {
        std::lock_guard lock(mu_);
        std::snprintf(why_, sizeof why_, "%s", why);
    }
    void clear(const char* why) {
        std::lock_guard lock(mu_);
        clear_locked(why);
    }
    KilnResult get(KilnTimeClientState* out, bool lifecycle = true) {
        if (!out || out->size < sizeof(KilnTimeClientState)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        // The destroy hook can fault after a good copy. Without it, a stopped world is indistinguishable from a
        // running one between steps: never let that old copy become a current clock (even after the hook recovers).
        if (game_client_.load() && !lifecycle)
            clear_locked("world.lifecycle unavailable: cannot follow the client world's lifetime");
        if (have_) {
            *out = last_;
            out->game_client = game_client_.load();
            return KILN_OK;
        }
        *out = KilnTimeClientState{};
        out->size = sizeof *out;
        out->game_client = game_client_.load();
        std::snprintf(out->detail, sizeof out->detail, "%s", why_);
        return KILN_ERR_UNAVAILABLE;
    }

private:
    void clear_locked(const char* why) {
        have_ = false;
        last_ = KilnTimeClientState{};
        std::snprintf(why_, sizeof why_, "%s", why);
    }
    std::atomic<uint8_t> game_client_{1};
    std::mutex mu_;
    KilnTimeClientState last_{};
    bool have_ = false;
    char why_[96] = "no client world has run yet (the main menu, or loading)";
};

// The copy client_weather answers from (any thread): the last sample at the local player, and a revision that goes up
// only when a reader would see something else. Written from the client weather update; cleared with the client world.
// Nothing is sampled for it before its first user (wanted): Kiln.Host's word that an installed mod uses ClientWeather
// (client_reads_internal.h), or a call that is no mere look.
class ClientWeatherCopy {
public:
    void set_game_client(bool on) { game_client_.store(on ? 1 : 0); }
    void want() { wanted_.store(true, std::memory_order_release); }
    bool wanted() const { return wanted_.load(std::memory_order_acquire); }
    // weights: clear, rain, snow, blizzard, as the game's WeatherSample has them
    void publish(const float (&w)[4]) {
        for (const float v : w)
            if (!std::isfinite(v) || v < -0.001f || v > 1.001f) return clear("the game's weather sample is not one kiln.time reads");
        std::lock_guard lock(mu_);
        bool moved = !have_ || strongest(w) != strongest(seen_);
        for (int i = 0; i < 4 && !moved; ++i) moved = std::fabs(w[i] - seen_[i]) >= 0.01f;
        if (moved) {
            ++revision_;
            std::memcpy(seen_, w, sizeof seen_);
        }
        std::memcpy(last_, w, sizeof last_);
        have_ = true;
    }
    void clear(const char* why) {
        std::lock_guard lock(mu_);
        if (have_) ++revision_;
        have_ = false;
        std::snprintf(why_, sizeof why_, "%s", why);
    }
    // There will never be a read here (a server, a build without it): that reason is said whether somebody uses it or not.
    void never(const char* why) {
        clear(why);
        std::lock_guard lock(mu_);
        can_ = false;
    }
    KilnResult get(KilnTimeClientWeather* out, bool lifecycle = true) {
        if (!out || out->size < sizeof(KilnTimeClientWeather)) return KILN_ERR_INVALID_ARGUMENT;
        if (!out->look_only) want();
        const bool used = wanted();
        if (game_client_.load() && !lifecycle) clear("world.lifecycle unavailable: cannot follow the client world's lifetime");
        std::lock_guard lock(mu_);
        *out = KilnTimeClientWeather{};
        out->size = sizeof *out;
        out->revision = revision_;
        out->game_client = game_client_.load();
        if (!have_) {
            std::snprintf(out->detail, sizeof out->detail, "%s", used || !can_ ? why_ : "no mod reads it yet");
            return KILN_ERR_UNAVAILABLE;
        }
        out->clear = last_[0];
        out->rain = last_[1];
        out->snow = last_[2];
        out->blizzard = last_[3];
        return KILN_OK;
    }

private:
    static int strongest(const float (&w)[4]) {
        int best = 0;
        for (int i = 1; i < 4; ++i)
            if (w[i] > w[best]) best = i;
        return best;
    }
    std::atomic<uint8_t> game_client_{1};
    std::atomic<bool> wanted_{false};
    std::mutex mu_;
    bool can_ = true;
    float last_[4]{}, seen_[4]{};
    bool have_ = false;
    uint32_t revision_ = 0;
    char why_[96] = "no client world has run yet (the main menu, or loading)";
};

#ifndef KILN_TIME_HOST_TEST

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
uintptr_t g_base = 0;

constexpr double kNsPerHour = 3.6e12;
constexpr int64_t kDayNs = 86'400'000'000'000;

struct DaytimeOffsets {
    int64_t anchor_ecs = -1, anchor_game = -1, counter = -1, tod = -1, day_start = -1, night_start = -1,
            day_length = -1, night_length = -1, scale = -1, is_day = -1;
} D;
struct WeatherOffsets {
    int64_t mode = -1, layers = -1, count = -1, stride = -1, cur = -1, prev = -1;
} W;
int64_t g_gs_synced = -1, g_gs_server_game = -1, g_sg_daytime = -1;

namespace gf = kiln::gate::functions;

bool g_can_set = false, g_can_weather = false, g_can_probe = false, g_can_scale = false;
thread_local bool t_kiln_set_tod = false;
thread_local bool t_kiln_set_scale = false;
// STOPPING still owns the objects. Keep them alive until the last any-thread get has copied its fields.
std::shared_mutex g_clock_lifetime;
std::atomic<uint8_t*> g_daytime{nullptr};
std::atomic<uint8_t*> g_ws{nullptr};
std::atomic<uint8_t*> g_gs{nullptr};
std::atomic<uint32_t> g_synced{UINT32_MAX};
std::atomic<int64_t> g_pending_sync{-1};  // change counter Kiln set and wants to see in a ServerInfo message
std::atomic<int64_t> g_pending_since{0};  // GetTickCount64 when it was set
std::atomic<bool> g_reset_pending{false};  // log what the next weather update rolled
bool g_logged_state = false, g_logged_owner = false;
// The server world's own objects (its singletons), once a server world runs. A game client also runs a client world
// with a Daytime and a WeatherSystem of its own: only the server world's are kiln.time's. Bound at the first Pre of
// each server-world session (KilnApi.world + singleton), cleared when the game closes the world.
std::atomic<uint8_t*> g_server_daytime{nullptr}, g_server_ws{nullptr};
std::atomic<bool> g_need_bind{true};
bool g_ignored_logged = false;
// v4: the game client's own clock (the client world's Daytime), copied at the end of each client step on the main thread.
ClientClockFields g_client_fields;
ClientClock g_client_clock;
LocalClock g_local_time;
std::mutex g_local_transition;
bool g_local_cleanup = false;
std::atomic<bool> g_client_logged{false};  // the first clock of each client world is logged once

// client_weather: the client's own WeatherSystem (mode 1) sampled at the local player
ClientWeatherCopy g_client_weather;
bool g_can_client_weather = false;            // set once at the start
std::atomic<bool> g_client_weather_logged{false};
struct ClientPlayerPos {
    std::mutex mu;
    int64_t at[4]{};  // the game's 32.32 position; the fourth is padding
    bool ok = false;
} g_client_pos;
constexpr uint64_t kClientWeatherEveryMs = 250;
std::atomic<uint64_t> g_client_weather_next_ms{0};

void logf(int32_t level, const char* fmt, ...) {
    char buf[768];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (static_cast<size_t>(n) >= sizeof buf) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

template <typename T>
T& at(uint8_t* p, int64_t off) {
    return *reinterpret_cast<T*>(p + off);
}

// ---- guarded game calls via kiln.gate.functions (CallResult is trivially destructible) ----
bool g_call_game_time(uint8_t* d, int64_t now, int64_t* out) {
    const auto r = gf::time::getGameTime::call(g_owner, d, now);
    if (!r) return false;
    *out = r.value;
    return true;
}
bool g_call_game_to_tod(uint8_t* d, int64_t game, int64_t* out) {
    const auto r = gf::time::gameTimeToTod::call(g_owner, d, game);
    if (!r) return false;
    *out = r.value;
    return true;
}
bool g_call_tod_to_game(uint8_t* d, int64_t tod, int64_t* out) {
    const auto r = gf::time::todToGameTime::call(g_owner, d, tod);
    if (!r) return false;
    *out = r.value;
    return true;
}
bool g_call_remove(uint8_t* ws, uint32_t handle) {
    return static_cast<bool>(gf::time::weatherRemoveInstance::call(g_owner, ws, handle));
}
struct BoolGuard {
    bool& flag;
    bool prev;
    explicit BoolGuard(bool& f) noexcept : flag(f), prev(f) { flag = true; }
    ~BoolGuard() noexcept { flag = prev; }
    BoolGuard(const BoolGuard&) = delete;
    BoolGuard& operator=(const BoolGuard&) = delete;
};

// Kiln's own sets: the original past Kiln's subscribers (priority 0) and every link outside Kiln's, as the old kiln.hooks
// link's continuation did, so another mod's hook on the setter sees the game's calls only. The guards stay for a
// subscriber of Kiln's own below priority 0.
__declspec(noinline) bool g_call_set_scale(uint8_t* d, float scale, int64_t now) {
    BoolGuard guard(t_kiln_set_scale);
    return static_cast<bool>(gf::time::setTimeScale::call_downstream(g_owner, 0, d, scale, now));
}
void g_call_set_tod(uint8_t* d, int64_t tod, int64_t now) {
    BoolGuard guard(t_kiln_set_tod);
    gf::time::setTimeOfDay::call_downstream(g_owner, 0, d, tod, now);
}
bool g_read_u64(const void* p, uint64_t* out) {
    __try {
        *out = *static_cast<const volatile uint64_t*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool g_copy_bytes(void* out, const void* p, size_t n) {
    __try {
        std::memcpy(out, p, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

int64_t ecs_now() {
    KilnTickInfo t{};
    if (g_api->tick_info(&t) != KILN_OK || t.clock == 0) return 0;
    return t.clock_period * static_cast<int64_t>(t.clock);
}

double hours_of(int64_t ns) { return static_cast<double>(ns) / kNsPerHour; }

// ---- hooks ----
void on_set_time_of_day_after(gf::time::setTimeOfDay::AfterEvent& ev) {
    if (t_kiln_set_tod || ev.cancelled()) return;
    auto* daytime = static_cast<uint8_t*>(ev.daytime);
    const uintptr_t ret = ev.caller();
    uint8_t* server = g_server_daytime.load();
    if (server && daytime != server) {  // another world's Daytime (a client's own world): not kiln.time's
        if (!g_ignored_logged) {
            g_ignored_logged = true;
            logf(KILN_LOG_INFO, "time: setTimeOfDay(%.4f h) on Daytime %p from rva 0x%llx is not the server world's "
                 "(%p); ignored (a client's own world)", hours_of(ev.tod), ev.daytime,
                 static_cast<unsigned long long>(ret - g_base), static_cast<void*>(server));
        }
        return;
    }
    uint8_t* previous = g_daytime.exchange(daytime);
    logf(KILN_LOG_INFO, "time: game setTimeOfDay(%.4f h, ecs %lld) from rva 0x%llx; counter %u%s", hours_of(ev.tod),
         static_cast<long long>(ev.ecsTime), static_cast<unsigned long long>(ret - g_base),
         at<uint32_t>(daytime, D.counter), previous == daytime ? "" : " (Daytime object captured)");
}

// The game's daytime speed setter (re-anchors at now, sets the scale, bumps the change counter). Its one caller is the
// server's sleep program, which asks for the speed the sleepers want whenever the clock's speed differs from it.
// While Kiln holds a speed, that request is refused (the clock already runs at Kiln's speed), so the change counter
// does not move every step.
bool read_scale(uint8_t* daytime, float* scale) {
    __try { *scale = at<float>(daytime, D.scale); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

void gate_scale_foreign(double now);  // the game changed the clock's speed: the Gate's journal (if it keeps one)

struct ScaleFrame {
    void* daytime = nullptr;
    int64_t ecs_now = 0;
    uintptr_t caller = 0;
    float current = 0.0f;
    float asked = 0.0f;
};
constexpr uint32_t kTimeStackCap = 8;
thread_local ScaleFrame t_scale_stack[kTimeStackCap]{};
thread_local uint32_t t_scale_depth = 0;

void on_set_scale_before(gf::time::setTimeScale::BeforeEvent& ev) {
    auto* daytime = static_cast<uint8_t*>(ev.daytime);
    float current = 0;
    // Only the bound server singleton is authoritative. Before binding, a hosting client may have captured its
    // prediction world's Daytime; never hold that clock. An unreadable object follows the original game path.
    if (!t_kiln_set_scale && daytime && daytime == g_server_daytime.load() && read_scale(daytime, &current)) {
        float scale = ev.scale;
        if (!scale_request(true, current, &scale)) {
            g_scale_refused.fetch_add(1);
            if (!g_scale_logged_refusal.exchange(true))
                logf(KILN_LOG_INFO, "time: the game asked for a different clock speed; Kiln holds %.2f", current);
            ev.cancel();
            return;
        }
        ev.scale = scale;
        if (t_scale_depth < kTimeStackCap) {
            t_scale_stack[t_scale_depth++] = ScaleFrame{ev.daytime, ev.ecsNow, ev.caller(), current, scale};
        }
    }
}

void on_set_scale_after(gf::time::setTimeScale::AfterEvent& ev) {
    if (t_scale_depth == 0) return;
    const ScaleFrame& top = t_scale_stack[t_scale_depth - 1];
    if (top.daytime != ev.daytime || top.ecs_now != ev.ecsNow || top.caller != ev.caller()) return;
    const ScaleFrame frame = top;
    --t_scale_depth;
    if (ev.cancelled()) return;
    double game = 0;
    if (scale_game_change(frame.current, frame.asked, effective_scale_hold(), &game)) gate_scale_foreign(game);  // players sleeping
}

void on_weather_update_before(gf::time::weatherUpdate::BeforeEvent& ev) {
    auto* ws = static_cast<uint8_t*>(ev.weatherSystem);
    uint8_t* server = g_server_ws.load(std::memory_order_relaxed);
    if (g_ws.load(std::memory_order_relaxed) != ws && at<uint32_t>(ws, W.mode) == 0 && (!server || ws == server)) {
        g_ws.store(ws);
        uint64_t n = 0;
        g_read_u64(ws + W.count, &n);
        logf(KILN_LOG_INFO, "time: server WeatherSystem captured at %p (%llu layers)", static_cast<void*>(ws),
             static_cast<unsigned long long>(n));
    }
}

// The game's WeatherSample* SampleAt(out, ws, const WorldTransform*, now): four weights (docs/re/time.md "The weather
// at a place"). Called by address: the Gate's typed call is for the tick thread, and this runs on the client's own
// update, as the game's client code calls it. Mods' hooks on weather.sampleAt see it like the game's calls.
using SampleAtFn = float*(__fastcall*)(float* out, const void* ws, const int64_t* at, int64_t now);

bool seh_sample_weather(SampleAtFn fn, const void* ws, const int64_t* at, const uint8_t* when, float (&out)[4]) {
    __try {
        if (!when[8]) return false;  // the update's own "this time is valid" flag
        const int64_t now = *reinterpret_cast<const int64_t*>(when);
        fn(out, ws, at, now);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void sample_client_weather(const void* ws, const uint8_t* when) {
    const uint64_t now_ms = GetTickCount64();
    if (now_ms < g_client_weather_next_ms.load(std::memory_order_relaxed)) return;
    g_client_weather_next_ms.store(now_ms + kClientWeatherEveryMs, std::memory_order_relaxed);
    alignas(16) int64_t at_pos[4];
    {
        std::lock_guard lock(g_client_pos.mu);
        if (!g_client_pos.ok) return g_client_weather.clear("no local player yet");
        std::memcpy(at_pos, g_client_pos.at, sizeof at_pos);
    }
    const auto fn = reinterpret_cast<SampleAtFn>(gf::weather::sampleAt::address());
    alignas(16) float w[4]{};
    if (!fn || !when || !seh_sample_weather(fn, ws, at_pos, when, w))
        return g_client_weather.clear("the game's weather could not be sampled");
    g_client_weather.publish(w);
    if (!g_client_weather_logged.exchange(true))
        logf(KILN_LOG_INFO, "time: the local player's weather: clear %.2f, rain %.2f, snow %.2f, blizzard %.2f (client_weather)",
             w[0], w[1], w[2], w[3]);
}

void on_weather_update_after(gf::time::weatherUpdate::AfterEvent& ev) {
    if (ev.cancelled()) return;
    auto* ws = static_cast<uint8_t*>(ev.weatherSystem);
    if (g_can_client_weather && g_client_weather.wanted() && at<uint32_t>(ws, W.mode) == 1)
        sample_client_weather(ws, reinterpret_cast<const uint8_t*>(ev.a));
    if (g_reset_pending.load(std::memory_order_relaxed) && ws == g_ws.load(std::memory_order_relaxed)) {
        g_reset_pending.store(false);
        uint64_t layers_p = 0, n = 0;
        if (g_read_u64(ws + W.layers, &layers_p) && g_read_u64(ws + W.count, &n) && layers_p && n <= 64) {
            uint32_t rolled = 0, active = 0;
            int64_t soonest = INT64_MAX;
            for (uint64_t i = 0; i < n; ++i) {
                uint8_t* L = reinterpret_cast<uint8_t*>(layers_p) + i * static_cast<uint64_t>(W.stride);
                const int64_t next = at<int64_t>(L, 0);
                if (next != 0) ++rolled;
                if (at<uint32_t>(L, W.cur)) ++active;
                if (next > 0 && next < soonest) soonest = next;
            }
            logf(KILN_LOG_INFO, "time: weather update after the reset: %u of %llu layers rolled a new phenomenon "
                 "(%u with a live instance), next change at game time %lld ns", rolled,
                 static_cast<unsigned long long>(n), active, static_cast<long long>(soonest == INT64_MAX ? 0 : soonest));
        }
    }
}

void on_send_server_info_before(gf::settings::sendServerInfo::BeforeEvent& ev) {
    g_gs.store(static_cast<uint8_t*>(ev.gameServer), std::memory_order_relaxed);
}

void on_send_server_info_after(gf::settings::sendServerInfo::AfterEvent& ev) {
    if (ev.cancelled()) return;
    auto* gs = static_cast<uint8_t*>(ev.gameServer);
    const uint32_t sent = at<uint32_t>(gs, g_gs_synced);
    g_synced.store(sent, std::memory_order_relaxed);
    const int64_t want = g_pending_sync.load();
    if (want >= 0 && sent == static_cast<uint32_t>(want)) {
        g_pending_sync.store(-1);
        logf(KILN_LOG_INFO, "time: ServerInfo now carries daytime change %u (sent to clients %llu ms after the set)",
             sent, static_cast<unsigned long long>(GetTickCount64() - g_pending_since.load()));
    }
    if (!g_logged_owner) {
        g_logged_owner = true;
        uint64_t sg = 0, d = 0;
        if (g_read_u64(gs + g_gs_server_game, &sg) && sg && g_read_u64(reinterpret_cast<uint8_t*>(sg) + g_sg_daytime, &d))
            logf(KILN_LOG_INFO, "time: GameServer %p syncs Daytime %p (%s Kiln's), last sent counter %u",
                 static_cast<void*>(gs), reinterpret_cast<void*>(d),
                 reinterpret_cast<uint8_t*>(d) == g_daytime.load() ? "same as" : "DIFFERENT from", sent);
    }
}

// ---- choosing the weather (v2): the start of a phenomenon, called where the game rolls its layers ----
// WeatherUpdateLayers(ws, resource, now, params) runs in the GameServer frame after the sim step, on the tick thread.
// Kiln hooks it to know the resource and the weather clock, and to run what mods asked for right before the game's own
// roll: a choice ends the layer's instances and starts the chosen phenomenon the way the game's SetPhenomenon state
// does; a held layer whose time is up is rolled with Kiln's choice the way the game's roll does (the old instance
// fades as the previous one), so the game's roll then finds nothing to do on it.
WeatherTableOffsets WT;
struct OptTime {
    int64_t value;
    uint8_t has;
    uint8_t pad[7];
};
bool g_call_start(uint8_t* ws, uint8_t* res, int64_t now, uint64_t layer, uint8_t choice, const OptTime* duration) {
    return static_cast<bool>(gf::time::weatherStartPhenomenon::call(
        g_owner, ws, res, now, layer, choice, const_cast<OptTime*>(duration)));
}
bool g_can_choose = false;
std::atomic<bool> g_choose_broken{false};
std::atomic<uint8_t*> g_res{nullptr};
std::atomic<int64_t> g_weather_now{0};
std::atomic<uint64_t> g_step{0};
std::atomic<uint32_t> g_kiln_changes[kMaxWeatherLayers];
std::atomic<uint64_t> g_next_ticket{1};
std::atomic<uint64_t> g_held_rolls{0};
constexpr uint64_t kWeatherTimeoutMs = 10000;

struct WeatherOp {
    uint64_t ticket;
    KilnOwner owner;
    KilnTimeWeatherRequest r;
    uint8_t choice;
    uint64_t submitted;
    uint64_t at_ms = 0;  // kiln::play_clock when it was queued
    KilnTimeWeatherDoneFn done;
    void* user;
    // the Gate's worldState write (lane G9): a start that leaves the old holds alone (gen-1 writes lie beneath every hold);
    // gate_ticket: the Gate's PENDING ticket it completes (0: none)
    uint8_t gate;
    uint64_t gate_ticket;
};
void gate_weather_foreign(uint32_t layer, int32_t now_phen);  // a change the game made: the Gate's journal (if it keeps one)
std::mutex g_wmu;  // the finished list; never held while calling the game or a callback
WeatherQueue<WeatherOp> g_wq;
std::vector<std::pair<KilnTimeWeatherResult, WeatherOp>> g_wdone;
WeatherChanges g_changes;
WeatherMarks g_marks;

void gate_weather_note(const WeatherOp& op, int32_t before, int32_t after);

// Each layer's phenomenon and instance now (the weather update, or the tick thread outside it). Plain data only (SEH).
bool read_layer_states(uint8_t* ws, uint8_t* res, int32_t* phen, uint32_t* inst, uint32_t* count) {
    __try {
        const uint64_t layers_p = at<uint64_t>(ws, W.layers), n = at<uint64_t>(ws, W.count);
        *count = 0;
        for (uint32_t i = 0; layers_p && i < n && i < kMaxWeatherLayers; ++i) {
            KilnTimeWeatherLayer tl{};
            if (!weather_fill_layer(res, WT, i, &tl)) break;
            uint8_t* L = reinterpret_cast<uint8_t*>(layers_p) + static_cast<uint64_t>(i) * W.stride;
            phen[i] = weather_current(at<uint64_t>(L, WT.layer_phenomenon), tl.first, tl.count);
            inst[i] = at<uint32_t>(L, W.cur);
            *count = i + 1;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Records what changed since the last look. only < 0: every layer; else that one. kiln: Kiln's change, made by `by`'s
// request, or with held_roll by the owner whose hold each layer follows. With kiln_next the layers whose next roll is
// Kiln's doing count as Kiln's (the game's roll after a release now or a reset).
void note_layers(uint8_t* ws, uint8_t* res, int64_t now, int only, bool kiln, bool kiln_next, KilnOwner by = 0,
                 bool held_roll = false) {
    if (!g_can_choose) return;
    int32_t phen[kMaxWeatherLayers];
    uint32_t inst[kMaxWeatherLayers], n = 0;
    if (!read_layer_states(ws, res, phen, inst, &n)) return;
    for (uint32_t i = 0; i < n; ++i) {
        if (only >= 0 && static_cast<uint32_t>(only) != i) continue;
        if (g_marks.take_resync(i)) {
            g_changes.resync(i, phen[i], inst[i]);
            continue;
        }
        const bool by_kiln = kiln || (kiln_next && g_marks.kiln_next(i));
        KilnOwner maker = by;
        if (held_roll) {
            int32_t own = 0;
            weather_holder_of(i, 0, &maker, &own);
        } else if (!kiln && by_kiln) {
            maker = g_marks.next_by(i);
        }
        if (g_changes.note(i, phen[i], inst[i], by_kiln, effective_hold(i) != kNoHold, now, maker)) {
            if (kiln_next) g_marks.roll_seen(i);
            if (!by_kiln) gate_weather_foreign(i, phen[i]);
        }
    }
}

KilnTimeWeatherResult weather_result_of(const WeatherOp& op, int32_t status) {
    KilnTimeWeatherResult r{};
    r.size = sizeof r;
    r.status = status;
    r.ticket = op.ticket;
    r.layer = op.r.layer;
    r.flags = op.r.flags;
    r.current = -2;
    return r;
}

// The phenomenon's name for kiln.log (tick thread; the resource is the game's, read under SEH by the callers).
void phen_name(const uint8_t* res, int32_t index, char* out, size_t cap) {
    std::snprintf(out, cap, "%s", index == -1 ? "nothing" : index == -2 ? "none" : "?");
    if (index < 0) return;
    uint32_t np = 0, len = 0;
    const uint8_t* phen = blob_at(res + WT.res_phenomena, &np);
    if (!phen || static_cast<uint32_t>(index) >= np) return;
    if (const uint8_t* name = blob_at(phen + static_cast<uint64_t>(index) * WT.phenomenon_stride + kPhenName, &len))
        std::snprintf(out, cap, "%.*s", static_cast<int>(len < cap ? len : cap - 1), reinterpret_cast<const char*>(name));
}

// One queued request, inside the weather update. Plain data only (SEH).
// *marks: the request's flags as WeatherMarks takes them (a release that leaves another hold on the layer ends nothing now)
bool run_weather_op(uint8_t* ws, uint8_t* res, int64_t now, const WeatherOp& op, KilnTimeWeatherResult* r, char* log,
                    size_t logcap, uint32_t* marks) {
    __try {
        const uint64_t layers_p = at<uint64_t>(ws, W.layers), n = at<uint64_t>(ws, W.count);
        KilnTimeWeatherLayer tl{};
        if (!layers_p || op.r.layer >= n || op.r.layer >= kMaxWeatherLayers || !weather_fill_layer(res, WT, op.r.layer, &tl)) {
            r->status = KILN_TIME_WEATHER_DROPPED;
            std::snprintf(r->message, sizeof r->message, "layer %u is not in the running weather", op.r.layer);
            return true;
        }
        uint8_t* L = reinterpret_cast<uint8_t*>(layers_p) + static_cast<uint64_t>(op.r.layer) * W.stride;
        const uint32_t prev = at<uint32_t>(L, W.prev), cur = at<uint32_t>(L, W.cur);
        if (op.r.flags & KILN_TIME_WEATHER_RELEASE) {
            WeatherAfter after = WeatherAfter::Free;
            if (!op.gate) {  // the caller's own hold alone, unless it asked for everyone's
                if (op.r.flags & KILN_TIME_WEATHER_EVERYONE) weather_hold_release_all(op.r.layer);
                else after = weather_hold_release(op.r.layer, op.owner);
            }
            if (after != WeatherAfter::Free) *marks &= ~static_cast<uint32_t>(KILN_TIME_WEATHER_NOW);
            if (after == WeatherAfter::Free && (op.r.flags & KILN_TIME_WEATHER_NOW)) {  // what reset_weather does for one layer: the game rolls it now
                if (prev && !g_call_remove(ws, prev)) return false;
                if (cur && !g_call_remove(ws, cur)) return false;
                at<uint32_t>(L, W.prev) = 0;
                at<uint32_t>(L, W.cur) = 0;
                at<int64_t>(L, 0) = 0;
            }
            std::snprintf(log, logcap, "released%s", after == WeatherAfter::Beneath ? ", the hold beneath comes back"
                          : after == WeatherAfter::Other ? ", another hold stays"
                          : (op.r.flags & KILN_TIME_WEATHER_NOW) ? ", the game rolls it now" : "");
        } else {
            // the game's SetPhenomenon (0xa22f50 for a state configuration): both instances end, the layer is cleared,
            // then the start of a phenomenon with the choice and the optional override duration
            if (prev && !g_call_remove(ws, prev)) return false;
            if (cur && !g_call_remove(ws, cur)) return false;
            at<uint32_t>(L, W.prev) = 0;
            at<uint32_t>(L, W.cur) = 0;
            at<int64_t>(L, 0) = INT64_MIN;
            at<uint64_t>(L, WT.layer_phenomenon) = ~0ull;
            const int64_t asked = op.r.duration_ns > 0 ? op.r.duration_ns + weather_fade(res, WT, op.r.layer, op.choice) : 0;
            const OptTime duration{asked, static_cast<uint8_t>(asked > 0 ? 1 : 0), {}};
            if (!g_call_start(ws, res, now, op.r.layer, op.choice, &duration)) return false;
            if (!op.gate) {  // this choice replaces the caller's own hold, no one else's (none left for a caller that went)
                if (!(op.r.flags & KILN_TIME_WEATHER_HOLD)) weather_hold_release(op.r.layer, op.owner, false);
                else
                    weather_hold_set(op.r.layer, op.owner, static_cast<int16_t>(op.choice), op.r.phenomenon);
            }
            char name[64];
            phen_name(res, op.r.phenomenon, name, sizeof name);
            std::snprintf(log, logcap, "started %s (table %d) %s%s", name, op.r.phenomenon,
                          op.r.duration_ns > 0 ? "for the given time" : "for its own time",
                          (op.r.flags & KILN_TIME_WEATHER_HOLD) ? ", held until released" : "");
        }
        g_kiln_changes[op.r.layer].fetch_add(1);
        r->current = weather_current(at<uint64_t>(L, WT.layer_phenomenon), tl.first, tl.count);
        r->instance = at<uint32_t>(L, W.cur);
        r->next_ns = at<int64_t>(L, 0);
        r->now_ns = now;
        r->status = KILN_TIME_WEATHER_DONE;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Held layers whose time is up: the game's roll, with Kiln's choice. Returns the layers rolled; -1 on a fault.
// `forced`, `from` (take_rerolls): layers whose hold beneath comes back, rolled before their time is up
int roll_held(uint8_t* ws, uint8_t* res, int64_t now, uint64_t forced, const int16_t* from) {
    __try {
        const uint64_t layers_p = at<uint64_t>(ws, W.layers), n = at<uint64_t>(ws, W.count);
        int rolled = 0;
        for (uint64_t i = 0; layers_p && i < n && i < kMaxWeatherLayers; ++i) {
            const int16_t h = effective_hold(static_cast<uint32_t>(i));
            if (h == kNoHold) continue;
            uint8_t* L = reinterpret_cast<uint8_t*>(layers_p) + i * static_cast<uint64_t>(W.stride);
            if (at<int64_t>(L, 0) > now && !reroll_due(forced, static_cast<uint32_t>(i), from, at<uint64_t>(L, WT.layer_phenomenon))) continue;
            // as WeatherUpdateLayers when a layer's time is up: the previous instance ends, the current one becomes the
            // previous (it fades out by its own despawn time), then the start of the next phenomenon
            if (const uint32_t prev = at<uint32_t>(L, W.prev)) {
                if (!g_call_remove(ws, prev)) return -1;
            }
            at<uint32_t>(L, W.prev) = at<uint32_t>(L, W.cur);
            at<uint32_t>(L, W.cur) = 0;
            const OptTime none{0, 0, {}};
            if (!g_call_start(ws, res, now, i, static_cast<uint8_t>(h), &none)) return -1;
            g_kiln_changes[i].fetch_add(1);
            ++rolled;
        }
        return rolled;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

void weather_before_roll(uint8_t* ws, uint8_t* res, int64_t now) {
    note_layers(ws, res, now, -1, false, false);  // what changed outside the update (the game's weather states)
    std::vector<WeatherOp> ops = g_wq.take();
    for (const WeatherOp& op : ops) {
        KilnTimeWeatherResult r = weather_result_of(op, KILN_TIME_WEATHER_DONE);
        char log[160] = "";
        int32_t before = -2;
        uint32_t marks = op.r.flags;
        {
            int32_t phen[kMaxWeatherLayers];
            uint32_t inst[kMaxWeatherLayers], n = 0;
            if (op.r.layer < kMaxWeatherLayers && read_layer_states(ws, res, phen, inst, &n) && op.r.layer < n) before = phen[op.r.layer];
        }
        if (kiln::retire::gone(op.owner)) {  // removed after this update took the queue, before its request ran
            r.status = KILN_TIME_WEATHER_DROPPED;
            std::snprintf(r.message, sizeof r.message, "the mod that asked was removed");
        } else if (g_choose_broken.load()) {
            r.status = KILN_TIME_WEATHER_FAILED;
            std::snprintf(r.message, sizeof r.message, "choosing the weather was switched off (see kiln.log)");
        } else if (!run_weather_op(ws, res, now, op, &r, log, sizeof log, &marks)) {
            r.status = KILN_TIME_WEATHER_FAILED;
            std::snprintf(r.message, sizeof r.message, "the game's start of a phenomenon faulted");
            g_choose_broken.store(true);
            logf(KILN_LOG_ERROR, "time: the game's weather start faulted on layer %u; choosing the weather is off until a restart",
                 op.r.layer);
        } else if (r.status == KILN_TIME_WEATHER_DONE) {
            logf(KILN_LOG_INFO, "time: weather layer %u: %s; now runs %d (instance %u), next roll at game time %lld ns "
                 "(clock %lld ns)", op.r.layer, log, r.current, r.instance, static_cast<long long>(r.next_ns),
                 static_cast<long long>(now));
            g_marks.after_request(op.r.layer, marks, op.owner);
            note_layers(ws, res, now, static_cast<int>(op.r.layer), true, false, op.owner);
            // the old API's start (Time.SetWeather, weather_set): the Gate's journal names its caller (lane G9)
            if (!op.gate && !(op.r.flags & KILN_TIME_WEATHER_RELEASE)) gate_weather_note(op, before, r.current);
        }
        std::lock_guard lock(g_wmu);
        g_wdone.emplace_back(r, op);
    }
    if (g_choose_broken.load()) return;
    int16_t from[kMaxWeatherLayers] = {};
    const uint64_t forced = take_rerolls(from);
    const int rolled = roll_held(ws, res, now, forced, from);
    if (rolled < 0) {
        g_choose_broken.store(true);
        clear_holds();
        logf(KILN_LOG_ERROR, "time: a held weather roll faulted; holds dropped, choosing the weather is off until a restart");
    } else if (rolled > 0) {
        note_layers(ws, res, now, -1, true, false, 0, true);
        g_held_rolls.fetch_add(static_cast<uint64_t>(rolled));
        logf(KILN_LOG_INFO, "time: %d held weather layer(s) rolled with Kiln's choice at game time %lld ns", rolled,
             static_cast<long long>(now));
    }
}

struct LayersFrame {
    void* ws = nullptr;
    void* res = nullptr;
    int64_t now = 0;
    uintptr_t caller = 0;
};
thread_local LayersFrame t_layers_stack[kTimeStackCap]{};
thread_local uint32_t t_layers_depth = 0;

void on_weather_layers_before(gf::time::weatherUpdateLayers::BeforeEvent& ev) {
    auto* ws = static_cast<uint8_t*>(ev.weatherSystem);
    auto* res = static_cast<uint8_t*>(ev.weatherRes);
    if (ws && res && ws == g_ws.load(std::memory_order_relaxed)) {
        g_res.store(res, std::memory_order_relaxed);
        g_weather_now.store(ev.now, std::memory_order_relaxed);
        weather_before_roll(ws, res, ev.now);
        if (t_layers_depth < kTimeStackCap) {
            t_layers_stack[t_layers_depth++] = LayersFrame{ev.weatherSystem, ev.weatherRes, ev.now, ev.caller()};
        }
    }
}

void on_weather_layers_after(gf::time::weatherUpdateLayers::AfterEvent& ev) {
    if (t_layers_depth == 0) return;
    const LayersFrame& top = t_layers_stack[t_layers_depth - 1];
    if (top.ws != ev.weatherSystem || top.res != ev.weatherRes || top.now != ev.now || top.caller != ev.caller()) return;
    --t_layers_depth;
    if (ev.cancelled()) return;
    auto* ws = static_cast<uint8_t*>(ev.weatherSystem);
    auto* res = static_cast<uint8_t*>(ev.weatherRes);
    note_layers(ws, res, ev.now, -1, false, true);  // the game's roll (Kiln's when a release now or a reset asked for it)
}

// Tick thread (no weather update running): the game's records, read under SEH.
bool read_table(uint8_t* res, uint8_t* out, uint32_t cap, uint32_t stride, uint32_t* total) {
    __try {
        *total = weather_fill_table(res, WT, out, cap, stride);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_layers(uint8_t* ws, uint8_t* res, uint8_t* out, uint32_t cap, uint32_t stride, uint32_t* total) {
    __try {
        const uint64_t layers_p = at<uint64_t>(ws, W.layers), n = at<uint64_t>(ws, W.count);
        *total = static_cast<uint32_t>(n < kMaxWeatherLayers ? n : kMaxWeatherLayers);
        const int64_t now = g_weather_now.load();
        for (uint32_t i = 0; layers_p && i < *total && i < cap; ++i) {
            KilnTimeWeatherLayer l{};
            l.size = sizeof l;
            weather_fill_layer(res, WT, i, &l);
            uint8_t* L = reinterpret_cast<uint8_t*>(layers_p) + static_cast<uint64_t>(i) * W.stride;
            l.current = weather_current(at<uint64_t>(L, WT.layer_phenomenon), l.first, l.count);
            const int16_t h = effective_hold(i);
            l.held = h != kNoHold;
            l.held_phenomenon = h == kNoHold ? -2 : (h == l.count ? -1 : l.first + h);
            l.instance = at<uint32_t>(L, W.cur);
            l.kiln_changes = g_kiln_changes[i].load();
            l.next_ns = at<int64_t>(L, 0);
            l.now_ns = now;
            std::memcpy(out + static_cast<uint64_t>(i) * stride, &l, sizeof l);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool layer_of(uint8_t* res, uint32_t layer, KilnTimeWeatherLayer* l) {
    __try {
        return weather_fill_layer(res, WT, layer, l);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool weather_ready(uint8_t** ws, uint8_t** res) {
    *ws = g_ws.load();
    *res = g_res.load();
    return g_can_choose && !g_choose_broken.load() && *ws && *res;
}

KilnResult KILN_CALL weather_table(KilnTimeWeatherPhenomenon* out, uint32_t capacity, uint32_t item_size, uint32_t* out_count) {
    if (out_count) *out_count = 0;
    if ((capacity && !out) || item_size < sizeof(KilnTimeWeatherPhenomenon) || !out_count) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    uint8_t *ws = nullptr, *res = nullptr;
    if (!weather_ready(&ws, &res)) return KILN_ERR_UNAVAILABLE;
    uint32_t total = 0;
    if (!read_table(res, reinterpret_cast<uint8_t*>(out), capacity, item_size, &total)) return KILN_ERR_INTERNAL;
    *out_count = total;
    return total > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL weather_layers(KilnTimeWeatherLayer* out, uint32_t capacity, uint32_t item_size, uint32_t* out_count) {
    if (out_count) *out_count = 0;
    if ((capacity && !out) || item_size < sizeof(KilnTimeWeatherLayer) || !out_count) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    uint8_t *ws = nullptr, *res = nullptr;
    if (!weather_ready(&ws, &res)) return KILN_ERR_UNAVAILABLE;
    uint32_t total = 0;
    if (!read_layers(ws, res, reinterpret_cast<uint8_t*>(out), capacity, item_size, &total)) return KILN_ERR_INTERNAL;
    *out_count = total;
    return total > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL weather_set(KilnOwner owner, const KilnTimeWeatherRequest* r, KilnTimeWeatherDoneFn done, void* user,
                                 uint64_t* out_ticket) {
    if (out_ticket) *out_ticket = 0;
    if (!r || r->size < sizeof(KilnTimeWeatherRequest) || !weather_request_flags_ok(r->flags, r->duration_ns))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    uint8_t *ws = nullptr, *res = nullptr;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!weather_ready(&ws, &res)) return KILN_ERR_UNAVAILABLE;
    KilnTimeWeatherLayer l{};
    if (r->layer >= kMaxWeatherLayers || !layer_of(res, r->layer, &l)) return KILN_ERR_INVALID_ARGUMENT;
    WeatherOp op{};
    if (!(r->flags & KILN_TIME_WEATHER_RELEASE) && !weather_choice(r->phenomenon, l.first, l.count, &op.choice))
        return KILN_ERR_INVALID_ARGUMENT;
    op.ticket = g_next_ticket.fetch_add(1);
    op.owner = owner;
    op.r = *r;
    op.r.size = sizeof(KilnTimeWeatherRequest);
    op.submitted = g_step.load();
    op.at_ms = kiln::play_clock.ms();
    op.done = done;
    op.user = user;
    if (const KilnResult rc = g_wq.push(op); rc != KILN_OK) return rc;
    if (out_ticket) *out_ticket = op.ticket;
    return KILN_OK;
}

uint32_t KILN_CALL weather_room() { return g_wq.room(); }

uint64_t KILN_CALL weather_change_seq() { return g_changes.last_seq(); }

KilnResult KILN_CALL weather_changes(uint64_t after, KilnTimeWeatherChange* out, uint32_t capacity, uint32_t item_size,
                                     uint32_t* out_count) {
    return g_changes.read(after, out, capacity, item_size, out_count);
}

bool guarded_weather_done(KilnTimeWeatherDoneFn fn, const KilnTimeWeatherResult* r, void* user) {
    __try {
        fn(r, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void gate_weather_done(const WeatherOp& op, const KilnTimeWeatherResult& r);

// Pre: requests the weather never ran (no update for 10 s) end as dropped; finished ones go to their callbacks.
void weather_pre(uint64_t step) {
    g_step.store(step);
    std::vector<std::pair<KilnTimeWeatherResult, WeatherOp>> done;
    std::vector<WeatherOp> old;
    g_wq.expire([played = kiln::play_clock.ms()](const WeatherOp& op) { return played - op.at_ms > kWeatherTimeoutMs; }, &old);
    {
        std::lock_guard lock(g_wmu);
        for (const WeatherOp& op : old) {
            KilnTimeWeatherResult r = weather_result_of(op, KILN_TIME_WEATHER_DROPPED);
            std::snprintf(r.message, sizeof r.message, "the server's weather did not update for 10 s");
            g_wdone.emplace_back(r, op);
        }
        done.swap(g_wdone);
    }
    for (const auto& [r, op] : done) {
        if (op.gate) gate_weather_done(op, r);
        if (op.done && !kiln::retire::gone(op.owner) && !guarded_weather_done(op.done, &r, op.user))
            logf(KILN_LOG_ERROR, "time: a weather result callback (owner %llu) faulted; ignored",
                 static_cast<unsigned long long>(op.owner));
    }
}

// The server world closed: its weather objects are gone, holds end, waiting requests are dropped.
void weather_world_closed() {
    g_res.store(nullptr);
    clear_holds();
    g_changes.forget();
    g_marks.clear();
    const std::vector<WeatherOp> left = g_wq.take();
    std::lock_guard lock(g_wmu);
    for (const WeatherOp& op : left) {
        KilnTimeWeatherResult r = weather_result_of(op, KILN_TIME_WEATHER_DROPPED);
        std::snprintf(r.message, sizeof r.message, "the server world closed");
        g_wdone.emplace_back(r, op);
    }
}

// ---- table ----
KilnResult KILN_CALL get(KilnTimeState* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_lock lifetime(g_clock_lifetime);
    uint8_t* d = g_daytime.load();
    if (!d) return KILN_ERR_UNAVAILABLE;
    KilnTimeState s{};
    s.size = sizeof s;
    const int64_t now = ecs_now();
    int64_t game = 0, tod = 0;
    if (!g_call_game_time(d, now, &game) || !g_call_game_to_tod(d, game, &tod)) return KILN_ERR_INTERNAL;
    s.hours = hours_of(tod);
    s.hours_field = hours_of(at<int64_t>(d, D.tod));
    s.is_day = at<uint8_t>(d, D.is_day);
    s.day_start_hours = hours_of(at<int64_t>(d, D.day_start));
    s.night_start_hours = hours_of(at<int64_t>(d, D.night_start));
    s.day_length_s = static_cast<double>(at<int64_t>(d, D.day_length)) / 1e9;
    s.night_length_s = static_cast<double>(at<int64_t>(d, D.night_length)) / 1e9;
    s.time_scale = at<float>(d, D.scale);
    s.change_counter = at<uint32_t>(d, D.counter);
    s.ecs_time_ns = now;
    s.game_time_ns = game;
    s.anchor_ecs_ns = at<int64_t>(d, D.anchor_ecs);
    s.anchor_game_ns = at<int64_t>(d, D.anchor_game);
    s.synced_counter = g_synced.load();
    uint8_t* ws = g_ws.load();
    s.weather_available = (g_can_weather && ws) ? 1 : 0;
    s.weather_choice_ready = (g_can_choose && !g_choose_broken.load() && g_ws.load() && g_res.load()) ? 1 : 0;
    uint64_t layers = 0;
    if (ws) g_read_u64(ws + W.count, &layers);
    s.weather_layers = static_cast<uint32_t>(layers);
    *out = s;
    return KILN_OK;
}

// The write itself (the old setters and the Gate's worldState.timeOfDay): no journal here.
KilnResult apply_time_of_day(double hours, uint32_t mode, int64_t* undo_game = nullptr) {
    if (!std::isfinite(hours) || mode > KILN_TIME_SET_GAME) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    uint8_t* d = g_daytime.load();
    if (!d || !g_can_set) return KILN_ERR_UNAVAILABLE;
    double h = std::fmod(hours, 24.0);
    if (h < 0) h += 24.0;
    int64_t tod = std::llround(h * kNsPerHour);
    if (tod >= kDayNs || tod < 0) tod = 0;
    const int64_t now = ecs_now();
    int64_t before = 0;
    if (!g_call_game_time(d, now, &before)) return KILN_ERR_INTERNAL;
    const uint32_t counter_before = at<uint32_t>(d, D.counter);

    bool forward = mode == KILN_TIME_SET_FORWARD;
    const int64_t cycle = at<int64_t>(d, D.day_length) + at<int64_t>(d, D.night_length);
    int64_t target = 0;
    if (forward) {
        int64_t in_cycle = 0;
        if (cycle <= 0 || !g_call_tod_to_game(d, tod, &in_cycle) || in_cycle < 0 || in_cycle >= cycle) {
            if (undo_game) return KILN_ERR_UNAVAILABLE;  // only the re-anchor path has an exact transaction undo
            logf(KILN_LOG_WARN, "time: forward set impossible (cycle %lld ns, tod->game %lld); using the game's setTimeOfDay",
                 static_cast<long long>(cycle), static_cast<long long>(in_cycle));
            forward = false;
        } else {
            int64_t phase = before % cycle;
            if (phase < 0) phase += cycle;
            target = before - phase + in_cycle;
            if (target < before) target += cycle;
        }
    }
    if (forward) {
        if (undo_game) *undo_game = before;
        // What setTimeOfDay does, but keeping the game clock monotonic: re-anchor at (now, target) and bump the change
        // counter so the server re-sends the anchor to clients.
        at<int64_t>(d, D.anchor_ecs) = now;
        at<int64_t>(d, D.anchor_game) = target;
        ++at<uint32_t>(d, D.counter);
    } else {
        g_call_set_tod(d, tod, now);  // the original, without our logging hook
    }
    const uint32_t counter = at<uint32_t>(d, D.counter);
    g_pending_since.store(static_cast<int64_t>(GetTickCount64()));
    g_pending_sync.store(counter);
    int64_t after = 0, check = 0;
    g_call_game_time(d, now, &after);
    g_call_game_to_tod(d, after, &check);
    logf(KILN_LOG_INFO,
         "time: set %.4f h (%s): was %.4f h, now %.4f h; game time %lld -> %lld ns; counter %u -> %u; ecs %lld",
         h, forward ? "forward" : "game setTimeOfDay", hours_of(at<int64_t>(d, D.tod)), hours_of(check),
         static_cast<long long>(before), static_cast<long long>(after), counter_before, counter,
         static_cast<long long>(now));
    return KILN_OK;
}

// ---- the Gate's worldState (lane G9; docs/kiln/services/worldstate.md): the old setters are front-ends that keep their
// write at once (both generations, owner 11-28 via work-69) and tell the Gate's journal who wrote, under the caller's owner
// (v3 *_by) or kiln.time's own (v1/v2 callers name no owner) ----
KilnContentValue cv_float(double v) {
    KilnContentValue c{};
    c.type = KILN_CV_FLOAT;
    c.f = v;
    c.i = static_cast<int64_t>(v);
    return c;
}
KilnContentValue cv_int(int64_t v) {
    KilnContentValue c{};
    c.type = KILN_CV_INT;
    c.i = v;
    c.f = static_cast<double>(v);
    return c;
}
KilnContentValue cv_bool(bool v) {
    KilnContentValue c = cv_int(v ? 1 : 0);
    c.type = KILN_CV_BOOL;
    return c;
}
uint32_t g_f_tod = 0, g_f_scale = 0, g_f_layer0 = 0;  // hub field indexes + 1 (0: the hub has no such field)
constexpr uint32_t kGateLayers = 16;                   // worldState.weather.layer0 .. layer15

void gate_note(KilnOwner owner, uint32_t field, const KilnContentValue& before, const KilnContentValue& after, const char* source,
               uint32_t kind = KILN_GATE_ONCE) {
    if (!field) return;
    kiln::worldstate::hub().note(owner, field, &before, &after, kind, KilnStr{source, std::strlen(source)});
}

bool tod_seconds_now(double* out) {
    KilnTimeState s{};
    if (get(&s) != KILN_OK) return false;
    *out = tod_seconds_of_hours(s.hours);
    return true;
}

KilnResult set_tod_for(KilnOwner owner, double hours, uint32_t mode, const char* source) {
    double before = 0;
    const bool had = tod_seconds_now(&before);
    const KilnResult rc = apply_time_of_day(hours, mode);
    double after = 0;
    if (rc == KILN_OK && had && tod_seconds_now(&after)) gate_note(owner, g_f_tod, cv_float(before), cv_float(after), source);
    return rc;
}

KilnResult KILN_CALL set_time_of_day(double hours, uint32_t mode) {
    return set_tod_for(0, hours, mode, "kiln.time set_time_of_day (a caller without an owner)");
}
KilnResult KILN_CALL set_time_of_day_by(KilnOwner owner, double hours, uint32_t mode) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    return set_tod_for(owner, hours, mode, "Time.Set");
}

// Tick thread: the server world's Daytime runs at the held speed (after a load, a set, or Kiln's own change).
bool apply_scale_hold(uint8_t* d, float hold) {
    __try {
        if (at<float>(d, D.scale) == hold) return true;
        if (!g_call_set_scale(d, hold, ecs_now())) return false;
        g_pending_since.store(static_cast<int64_t>(GetTickCount64()));
        g_pending_sync.store(at<uint32_t>(d, D.counter));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

// The speed's journal row: the caller's action, not a write the Gate takes back. kiln.time gives a removed mod's hold back
// itself and the one beneath returns; a Gate revert to the value from before the mod would undo that.
// A plain Gate.Write of worldState.timeScale is not put back either when the last hold ends: the clock then runs at 1. By the
// Gate's rules a write is one write, not a hold, and the game's sleep program sets the speed it wants (1, faster while
// everyone sleeps) at its next run whenever the clock runs at another one, so that write was over long before
// (docs/re/time.md). A speed that must last is a hold: Time.SetSpeed or Gate.Hold.
void note_scale(KilnOwner owner, float before, const char* source) {
    const ScaleNote n = scale_note(before, g_scale_hold.load());  // the old stack's top, beneath any Gate pin
    gate_note(owner, g_f_scale, cv_float(n.before), cv_float(n.after), source, KILN_GATE_ACTION);
}

KilnResult set_scale_for(KilnOwner owner, float scale, const char* source) {
    if (!valid_scale(scale)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    uint8_t* d = g_server_daytime.load();
    if (!g_can_scale || !d) return KILN_ERR_UNAVAILABLE;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    float before = 0;
    const bool had = read_scale(d, &before);
    const bool nothing = scale < 0.0f && scale_held_by(owner) < 0.0f;  // a release of nothing is no write of the caller's
    if (!change_scale(scale, [d](float v) { return apply_scale_hold(d, v); }, owner)) return KILN_ERR_INTERNAL;
    if (had && !nothing) note_scale(owner, before, source);
    return KILN_OK;
}

KilnResult KILN_CALL set_time_scale(float scale) {
    return set_scale_for(0, scale, "kiln.time set_time_scale (a caller without an owner)");
}
KilnResult KILN_CALL set_time_scale_by(KilnOwner owner, float scale) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    return set_scale_for(owner, scale, "Time.SetSpeed");
}

float KILN_CALL time_scale_hold() { return g_can_scale ? effective_scale_hold() : -2.0f; }

// ---- v5: a hold for each owner ----
KilnResult KILN_CALL time_scale_holder(KilnOwner* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!g_can_scale) return KILN_ERR_UNAVAILABLE;
    if (effective_scale_hold() >= 0.0f) *out = scale_holder();
    return KILN_OK;
}
float KILN_CALL time_scale_held_by(KilnOwner owner) { return g_can_scale ? scale_held_by(owner) : -2.0f; }
KilnResult KILN_CALL release_time_scales(KilnOwner owner) {
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    uint8_t* d = g_server_daytime.load();
    if (!g_can_scale || !d) return KILN_ERR_UNAVAILABLE;
    float before = 0;
    const bool had = read_scale(d, &before) && g_scale_hold.load() >= 0.0f;
    if (!release_all_scales([d](float v) { return apply_scale_hold(d, v); })) return KILN_ERR_INTERNAL;
    if (had) note_scale(owner, before, "Time.ReleaseAllSpeed");
    return KILN_OK;
}
KilnResult KILN_CALL weather_holder(uint32_t layer, KilnOwner owner, KilnOwner* holder, int32_t* own) {
    if (holder) *holder = 0;
    if (own) *own = -2;
    if (layer >= kMaxWeatherLayers || !holder || !own) return KILN_ERR_INVALID_ARGUMENT;
    weather_holder_of(layer, owner, holder, own);
    return KILN_OK;
}

// kiln.hooks' owner-retiring path (any thread, no game call): a revoked owner's holds go, its alone. The clock follows
// at the next Pre, a weather layer at the next weather update.
void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    g_local_time.retire(owner);
    const bool speed = retire_scale_hold(owner);
    const uint32_t layers = retire_weather_holds(owner);
    std::vector<WeatherOp> waiting;
    weather_drop_owner(g_wq, owner, &waiting);
    if (!waiting.empty()) {
        std::lock_guard lock(g_wmu);
        for (const WeatherOp& op : waiting) {
            KilnTimeWeatherResult r = weather_result_of(op, KILN_TIME_WEATHER_DROPPED);
            std::snprintf(r.message, sizeof r.message, "the mod that asked was removed");
            g_wdone.emplace_back(r, op);  // the next Pre completes a Gate ticket; the mod's callback does not run (retire::gone)
        }
    }
    if (speed || layers || !waiting.empty())
        logf(KILN_LOG_INFO, "time: a removed owner's holds ended (clock speed: %s; weather layers: %u; waiting weather requests: %zu)",
             speed ? "yes" : "none", layers, waiting.size());
}

KilnResult KILN_CALL reset_weather_by(KilnOwner owner) {
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    uint8_t* ws = g_ws.load();
    if (!g_can_weather || !ws) return KILN_ERR_UNAVAILABLE;
    if (at<uint32_t>(ws, W.mode) != 0) return KILN_ERR_UNAVAILABLE;
    uint64_t layers_p = 0, n = 0;
    if (!g_read_u64(ws + W.layers, &layers_p) || !g_read_u64(ws + W.count, &n) || !layers_p) return KILN_ERR_INTERNAL;
    if (n > 64) return KILN_ERR_INTERNAL;  // not a sane layer list
    auto* layers = reinterpret_cast<uint8_t*>(layers_p);
    uint32_t removed = 0;
    for (uint64_t i = 0; i < n; ++i) {
        uint8_t* L = layers + i * static_cast<uint64_t>(W.stride);
        const uint32_t prev = at<uint32_t>(L, W.prev), cur = at<uint32_t>(L, W.cur);
        const int64_t next = at<int64_t>(L, 0);
        // removeInstance frees the slot and queues WeatherSyncRemoveInstanceMessage for every client tracker; it does
        // not clear the layer's handles, so do that here. Handle 0 is a no-op in the game.
        if (prev && g_call_remove(ws, prev)) ++removed;
        at<uint32_t>(L, W.prev) = 0;
        if (cur && g_call_remove(ws, cur)) ++removed;
        at<uint32_t>(L, W.cur) = 0;
        at<int64_t>(L, 0) = 0;  // nextPhenomenonTime: the next weather update re-rolls this layer
        if (i < kMaxWeatherLayers) g_kiln_changes[i].fetch_add(1);
        logf(KILN_LOG_DEBUG, "time: weather layer %llu: next %lld, current 0x%x, previous 0x%x -> re-roll",
             static_cast<unsigned long long>(i), static_cast<long long>(next), cur, prev);
    }
    // emptied here, outside the update: not a change of its own; the game's roll in the next update is (by Kiln)
    g_marks.after_reset(static_cast<uint32_t>(n), owner);
    g_reset_pending.store(true);
    logf(KILN_LOG_INFO, "time: weather reset: %llu layers re-roll, %u instances removed", static_cast<unsigned long long>(n),
         removed);
    return KILN_OK;
}

KilnResult KILN_CALL reset_weather() { return reset_weather_by(0); }

KilnResult KILN_CALL weather_change_owner(uint64_t seq, KilnOwner* out_owner) { return g_changes.by_of(seq, out_owner); }

// ---- the Gate's worldState: kiln.time's part (lane G9; docs/kiln/services/worldstate.md) ----
// timeOfDay, timeScale, dayLength, nightLength, isDay and weather.layer0..15 of the one worldState kind the hub
// (world_state.cpp) registers. Called on the tick thread at the Gate's turn (Pre) or where the hub's caller is.
enum : uint32_t { kPartTod = 1, kPartScale, kPartDayLen, kPartNightLen, kPartIsDay, kPartLayer = 100 };

void gate_refuse(KilnGateResult* out, const char* fmt, ...) {
    out->outcome = KILN_GATE_REFUSED;
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(out->reason, sizeof out->reason, fmt, ap);
    va_end(ap);
}

KilnResult KILN_CALL part_bind(void*, KilnStr f, uint32_t* id) {
    const std::string_view n(f.ptr, f.len);
    if (n == "timeOfDay") *id = kPartTod;
    else if (n == "timeScale") *id = kPartScale;
    else if (n == "dayLength") *id = kPartDayLen;
    else if (n == "nightLength") *id = kPartNightLen;
    else if (n == "isDay") *id = kPartIsDay;
    else if (n.starts_with("weather.layer")) {
        uint32_t layer = 0;
        const std::string_view digits = n.substr(13);
        if (digits.empty() || digits.size() > 2) return KILN_ERR_NOT_FOUND;
        for (char c : digits) {
            if (c < '0' || c > '9') return KILN_ERR_NOT_FOUND;
            layer = layer * 10 + static_cast<uint32_t>(c - '0');
        }
        if (layer >= kGateLayers) return KILN_ERR_NOT_FOUND;
        *id = kPartLayer + layer;
    } else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

// One layer's running phenomenon (a table index, -1 nothing) and its range; false: no such layer now. Tick thread.
bool gate_layer(uint32_t layer, int32_t* current, KilnTimeWeatherLayer* range, uint32_t* count) {
    uint8_t *ws = nullptr, *res = nullptr;
    if (!weather_ready(&ws, &res)) return false;
    KilnTimeWeatherLayer ls[kMaxWeatherLayers];
    uint32_t total = 0;
    if (!read_layers(ws, res, reinterpret_cast<uint8_t*>(ls), kMaxWeatherLayers, sizeof(KilnTimeWeatherLayer), &total)) return false;
    if (count) *count = total;
    if (layer >= total) return false;
    *current = ls[layer].current;
    if (range) *range = ls[layer];
    return true;
}

KilnResult KILN_CALL part_read(void*, uint32_t id, KilnContentValue* out) {
    if (id >= kPartLayer) {
        if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
        int32_t cur = -2;
        if (!gate_layer(id - kPartLayer, &cur, nullptr, nullptr) || cur < -1) return KILN_ERR_UNAVAILABLE;
        *out = cv_int(cur);
        return KILN_OK;
    }
    KilnTimeState st{};
    if (get(&st) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    switch (id) {
    case kPartTod: *out = cv_float(tod_seconds_of_hours(st.hours)); return KILN_OK;
    case kPartScale: *out = cv_float(kiln_worldstate_float_value(st.time_scale)); return KILN_OK;  // a float32 speed
    case kPartDayLen: *out = cv_float(st.day_length_s); return KILN_OK;
    case kPartNightLen: *out = cv_float(st.night_length_s); return KILN_OK;
    case kPartIsDay: *out = cv_bool(st.is_day != 0); return KILN_OK;
    default: return KILN_ERR_NOT_FOUND;
    }
}

double value_f(const KilnContentValue& v) { return v.type == KILN_CV_FLOAT || v.type == KILN_CV_TIME ? v.f : static_cast<double>(v.i); }

KilnResult gate_write_tod(const KilnGateBindWrite* w, KilnGateResult* out) {
    if (w->bind == KILN_GATE_BIND_ARM || w->bind == KILN_GATE_BIND_DISARM)
        return gate_refuse(out, "gate:read_only: timeOfDay takes no hold (hold timeScale at 0 to stop the sun)"), KILN_OK;
    if (!g_can_set || !g_daytime.load()) return gate_refuse(out, "gate:unmapped: kiln.time cannot set the time of day now (no server clock, or this game build)"), KILN_OK;
    const bool txn = (w->flags & KILN_GATE_BIND_F_TXN) != 0;
    if (txn && w->bind == KILN_GATE_BIND_REVERT) {
        uint8_t* d = g_daytime.load();
        if (!d || w->value.type != KILN_CV_INT || !g_api->on_tick_thread())
            return gate_refuse(out, "gate:txn: the original absolute clock cannot be restored"), KILN_OK;
        at<int64_t>(d, D.anchor_ecs) = ecs_now();
        at<int64_t>(d, D.anchor_game) = w->value.i;
        const uint32_t counter = ++at<uint32_t>(d, D.counter);
        g_pending_since.store(static_cast<int64_t>(GetTickCount64()));
        g_pending_sync.store(counter);
        out->outcome = KILN_GATE_APPLIED;
        return KILN_OK;
    }
    int64_t before = 0;
    const KilnResult rc = apply_time_of_day(tod_hours_of_seconds(value_f(w->value)), KILN_TIME_SET_FORWARD,
                                            txn ? &before : nullptr);
    if (rc != KILN_OK) return gate_refuse(out, "gate:refused: kiln.time could not set the time of day (%d)", rc), KILN_OK;
    if (txn) out->before = cv_int(before);
    double after = 0;
    out->outcome = KILN_GATE_APPLIED;
    if (tod_seconds_now(&after)) out->after = cv_float(after);
    return KILN_OK;
}

KilnResult gate_write_scale(const KilnGateBindWrite* w, KilnGateResult* out) {
    uint8_t* d = g_server_daytime.load();
    if (!g_can_scale || !d) return gate_refuse(out, "gate:unmapped: kiln.time cannot hold the clock's speed now (no server clock, or this game build)"), KILN_OK;
    auto apply = [d](float v) { return apply_scale_hold(d, v); };
    if (w->bind == KILN_GATE_BIND_ARM) {
        const double v = value_f(w->value);
        if (value_f(w->hi) != v) return gate_refuse(out, "gate:range: timeScale is held by a pin only"), KILN_OK;
        if (!gate_scale_arm(static_cast<float>(v), apply, w->owner)) return gate_refuse(out, "gate:refused: the game's speed setter failed"), KILN_OK;
        out->outcome = KILN_GATE_APPLIED;
        out->after = cv_float(scale_value(static_cast<float>(v)));
        logf(KILN_LOG_INFO, "time: the Gate pins the clock's speed at %.2f", v);
        return KILN_OK;
    }
    if (w->bind == KILN_GATE_BIND_DISARM) {
        if (!gate_scale_disarm(apply)) return gate_refuse(out, "gate:refused: the game's speed setter failed"), KILN_OK;
        out->outcome = KILN_GATE_APPLIED;
        logf(KILN_LOG_INFO, "time: the Gate's pin of the clock's speed ended (now %s)",
             g_scale_hold.load() >= 0.0f ? "the older hold" : "the game's");
        return KILN_OK;
    }
    const float v = static_cast<float>(value_f(w->value));
    float cur = 0;
    read_scale(d, &cur);
    const float held = effective_scale_hold();
    if (held >= 0.0f && held != v) {
        out->outcome = KILN_GATE_CLAMPED;
        out->after = cv_float(scale_value(held));
        std::snprintf(out->reason, sizeof out->reason, "gate:range: held at %.2f by %s", held,
                      g_gate_scale.load() >= 0.0f ? "a pin" : "a Time.SetSpeed hold");
        return KILN_OK;
    }
    if (cur != v && !g_call_set_scale(d, v, ecs_now())) return gate_refuse(out, "gate:refused: the game's speed setter faulted"), KILN_OK;
    g_pending_since.store(static_cast<int64_t>(GetTickCount64()));
    g_pending_sync.store(at<uint32_t>(d, D.counter));
    out->outcome = KILN_GATE_APPLIED;
    out->after = cv_float(scale_value(v));
    return KILN_OK;
}

KilnResult gate_write_layer(uint32_t layer, const KilnGateBindWrite* w, KilnGateResult* out) {
    if (!g_api->on_tick_thread()) return gate_refuse(out, "gate:wrong_thread: the weather is written on the tick thread"), KILN_OK;
    int32_t cur = -2;
    KilnTimeWeatherLayer l{};
    uint32_t total = 0;
    if (!gate_layer(layer, &cur, &l, &total)) {
        if (total) return gate_refuse(out, "gate:no_key: weather layer %u is not in this game build's weather (it has %u)", layer, total), KILN_OK;
        return gate_refuse(out, "gate:unmapped: the server's weather has not run yet in this world, or choosing it is off on this build"), KILN_OK;
    }
    if (w->bind == KILN_GATE_BIND_DISARM) {
        g_gate_hold[layer].store(kNoHold);
        g_gate_weather_owner[layer].store(0);
        out->outcome = KILN_GATE_APPLIED;
        return KILN_OK;
    }
    const int32_t v = static_cast<int32_t>(w->value.type == KILN_CV_FLOAT ? std::llround(w->value.f) : w->value.i);
    uint8_t choice = 0;
    if (!weather_choice(v, l.first, l.count, &choice))
        return gate_refuse(out, "gate:range: layer %u runs table indexes %u..%u or -1 (nothing)", layer, l.first,
                           l.count ? l.first + l.count - 1 : l.first), KILN_OK;
    const auto table_index = [&l](int16_t h) { return h == kNoHold ? -2 : (h == l.count ? -1 : l.first + h); };
    if (w->bind == KILN_GATE_BIND_ARM) {
        g_gate_hold[layer].store(static_cast<int16_t>(choice));
        g_gate_weather_owner[layer].store(w->owner);
    } else {
        const int16_t h = effective_hold(layer);
        if (h != kNoHold && table_index(h) != v) {
            out->outcome = KILN_GATE_CLAMPED;
            out->after = cv_int(table_index(h));
            std::snprintf(out->reason, sizeof out->reason, "gate:range: layer %u is held by %s", layer,
                          g_gate_hold[layer].load() != kNoHold ? "a pin" : "a Time.SetWeather hold");
            return KILN_OK;
        }
    }
    if (cur == v) {  // runs it already: nothing to start
        out->outcome = KILN_GATE_APPLIED;
        out->after = cv_int(v);
        return KILN_OK;
    }
    WeatherOp op{};
    op.ticket = g_next_ticket.fetch_add(1);
    op.owner = w->owner;
    op.r.size = sizeof op.r;
    op.r.layer = layer;
    op.r.phenomenon = v;
    op.choice = choice;
    op.submitted = g_step.load();
    op.at_ms = kiln::play_clock.ms();
    op.gate = 1;
    op.gate_ticket = w->bind == KILN_GATE_BIND_ARM ? 0 : w->ticket;
    const KilnResult rc = g_wq.push(op);
    if (rc == KILN_ERR_REVOKED) return gate_refuse(out, "gate:revoked: the mod that asked was removed"), KILN_OK;
    if (rc != KILN_OK) return gate_refuse(out, "gate:queue_full: 256 weather requests are waiting"), KILN_OK;
    if (op.gate_ticket) {
        out->outcome = KILN_GATE_PENDING;  // the start runs in the server's next weather update (after the sim step)
    } else {
        out->outcome = KILN_GATE_APPLIED;
        out->after = cv_int(v);
    }
    return KILN_OK;
}

KilnResult KILN_CALL part_write(void*, uint32_t id, const KilnGateBindWrite* w, KilnGateResult* out) {
    if (!w || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (id == kPartTod) return gate_write_tod(w, out);
    if (id == kPartScale) return gate_write_scale(w, out);
    if (id >= kPartLayer && id < kPartLayer + kGateLayers) return gate_write_layer(id - kPartLayer, w, out);
    return gate_refuse(out, "gate:read_only: this worldState field cannot be written"), KILN_OK;
}

// The Gate's weather starts are answered in the next Pre (the weather update ran them after the sim step).
void gate_weather_done(const WeatherOp& op, const KilnTimeWeatherResult& r) {
    if (!op.gate_ticket) return;
    KilnGateResult g{};
    g.size = sizeof g;
    g.ticket = op.gate_ticket;
    if (r.status == KILN_TIME_WEATHER_DONE) {
        g.outcome = KILN_GATE_APPLIED;
        g.after = cv_int(r.current);
    } else {
        g.outcome = r.status == KILN_TIME_WEATHER_DROPPED ? KILN_GATE_DROPPED : KILN_GATE_REFUSED;
        std::snprintf(g.reason, sizeof g.reason, "gate:refused: %s", r.message);
    }
    kiln::worldstate::hub().complete(op.gate_ticket, &g);
}

void gate_weather_note(const WeatherOp& op, int32_t before, int32_t after) {
    if (!g_f_layer0 || op.r.layer >= kGateLayers || before < -1 || after < -1) return;
    gate_note(op.owner, g_f_layer0 + op.r.layer, cv_int(before), cv_int(after), "Time.SetWeather");
}

void gate_weather_foreign(uint32_t layer, int32_t now_phen) {
    if (!g_f_layer0 || layer >= kGateLayers || now_phen < -1) return;
    const KilnContentValue v = cv_int(now_phen);
    kiln::worldstate::hub().foreign(g_f_layer0 + layer, &v, KilnStr{"game", 4});
}

void gate_scale_foreign(double now) {
    if (!g_f_scale) return;
    const KilnContentValue v = cv_float(now);
    kiln::worldstate::hub().foreign(g_f_scale, &v, KilnStr{"game", 4});
}

// kiln-time hosts the worldState kind (the hub) and publishes kiln.internal.worldstate; its own part serves the clock
// and the weather. Before the feature checks: the settings and the flame level go through the hub even on a build where
// the clock is off.
void start_world_state(const KilnApi* api, KilnOwner owner) {
    namespace ws = kiln::worldstate;
    const auto* gate = static_cast<const KilnGateInternalApi*>(
        api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
    const auto* actions = static_cast<const KilnGateActionsInternalApi*>(api->service(
        KilnStr{KILN_GATE_ACTIONS_INTERNAL_SERVICE, sizeof(KILN_GATE_ACTIONS_INTERNAL_SERVICE) - 1}, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    const KilnResult rc = ws::hub().start(gate, actions, owner);
    if (rc != KILN_OK) logf(KILN_LOG_WARN, "time: the Gate did not take the worldState kind (%d); its writes are off", rc);
    static const KilnWorldStatePart part = {sizeof(KilnWorldStatePart), 0, {"timeOfDay", 9}, {"kiln.time", 9}, nullptr,
                                            &part_bind, &part_read, &part_write};
    KilnHandle h = 0;
    // one part per field name: the clock's fields, then the weather layers
    for (const char* f : {"timeOfDay", "timeScale", "dayLength", "nightLength", "isDay", "weather."}) {
        KilnWorldStatePart p = part;
        p.prefix = KilnStr{f, std::strlen(f)};
        ws::hub().attach(owner, &p, &h);
    }
    g_f_tod = ws::hub().field("timeOfDay");
    g_f_scale = ws::hub().field("timeScale");
    g_f_layer0 = ws::hub().field("weather.layer0");
    if (api->register_service(owner, KilnStr{KILN_WORLDSTATE_INTERNAL_SERVICE, sizeof(KILN_WORLDSTATE_INTERNAL_SERVICE) - 1},
                              ws::table()) != KILN_OK)
        logf(KILN_LOG_WARN, "time: kiln.internal.worldstate was not published; only kiln.time's worldState fields are served");
    else if (ws::hub().started())
        logf(KILN_LOG_INFO, "time: worldState is a kind of the Gate (%u fields; kiln.time serves the clock and the weather)",
             ws::hub().field_count());
}

// First Pre of a server-world session: bind the world's own Daytime and WeatherSystem.
void bind_server_world() {
    g_need_bind.store(false);
    const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
    if (!world) return;
    auto* dt = reinterpret_cast<uint8_t*>(g_api->singleton(world, KilnStr{"g38_daytime::Daytime", 20}));
    auto* ws = reinterpret_cast<uint8_t*>(g_api->singleton(world, KilnStr{"WeatherSystem", 13}));
    g_server_ws.store(ws);
    if (ws && g_ws.load() && g_ws.load() != ws) g_ws.store(nullptr);  // the update hook re-captures the right one
    uint8_t* seen = g_daytime.load();
    if (dt) {
        g_server_daytime.store(dt);
        g_daytime.store(dt);
    }
    logf(KILN_LOG_INFO, "time: server world %p: Daytime %p (setTimeOfDay saw %p: %s), WeatherSystem %p", 
         reinterpret_cast<void*>(world), static_cast<void*>(dt), static_cast<void*>(seen),
         !dt ? "singleton not found, keeping it" : (seen == dt ? "same" : (seen ? "DIFFERENT, using the singleton" : "-")),
         static_cast<void*>(ws));
}

// The game closes the server world (a client leaving its hosted game): nothing of it may be used any more.
bool g_closed = false;  // tick thread: the last server world was closed with a STOPPING
// The tick's only write is the client singleton's game-time anchor. Do not bump the server's
// change counter. A sync or world transition that arrived after our sample wins.
bool set_client_anchor(uintptr_t d, int64_t sync, int64_t game, int64_t target) {
    if (!d || d == reinterpret_cast<uintptr_t>(g_server_daytime.load())) return false;
    __try {
        auto* p = reinterpret_cast<uint8_t*>(d);
        if (at<int64_t>(p, D.anchor_ecs) != sync || at<int64_t>(p, D.anchor_game) != game) return false;
        at<int64_t>(p, D.anchor_game) = target;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

void close_client_time(bool stopping) {
    uintptr_t d = 0;
    int64_t sync = 0, game = 0;
    if (stopping && g_local_time.wanted()) {
        const auto world = g_api->world(KILN_WORLD_CLIENT);
        if (world) d = g_api->singleton(world, KilnStr{"g38_daytime::Daytime", 20});
        if (d && (!g_copy_bytes(&sync, reinterpret_cast<void*>(d + D.anchor_ecs), 8) ||
                  !g_copy_bytes(&game, reinterpret_cast<void*>(d + D.anchor_game), 8))) d = 0;
    }
    g_local_time.close(d, sync, game, [&](int64_t to) { return set_client_anchor(d, sync, game, to); });
}

KilnResult KILN_CALL set_local(KilnOwner owner, double hour, KilnHandle* lease) {
    if (!owner || !lease || !std::isfinite(hour) || hour < 0 || hour >= 24) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_local_transition);
    KilnTimeClientState s{};
    s.size = sizeof s;
    if (!g_local_cleanup || !g_api->feature(KilnStr{"world.lifecycle", sizeof("world.lifecycle") - 1}) ||
        g_client_clock.get(&s) != KILN_OK || !s.game_client || !LocalClock::usable(s)) return KILN_ERR_UNAVAILABLE;
    return g_local_time.take(owner, hour, lease);
}
KilnResult KILN_CALL clear_local(KilnOwner owner, KilnHandle lease) { return g_local_time.drop(owner, lease); }
KilnResult KILN_CALL get_local(KilnTimeLocalState* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_local_transition);
    KilnTimeClientState s{};
    s.size = sizeof s;
    if (g_client_clock.get(&s, g_api->feature(KilnStr{"world.lifecycle", sizeof("world.lifecycle") - 1})) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    *out = g_local_time.view(s);
    return KILN_OK;
}

void release_clock() {
    std::unique_lock lock(g_clock_lifetime);
    g_daytime.store(nullptr);
    g_ws.store(nullptr);
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind == KILN_WORLD_CLIENT && (ev->event == KILN_WORLD_STARTED || ev->event == KILN_WORLD_STOPPING)) {
        std::lock_guard lock(g_local_transition);
        close_client_time(ev->event == KILN_WORLD_STOPPING);
        // another client world's clock must not show (STOPPING needs world.lifecycle; a new STARTED clears it too)
        g_client_clock.clear(ev->event == KILN_WORLD_STARTED ? "the client world has not finished a step yet"
                                                             : "the client world stopped (the main menu, or loading)");
        g_client_logged.store(false);
        {
            std::lock_guard lock(g_client_pos.mu);
            g_client_pos.ok = false;
        }
        g_client_weather.clear(ev->event == KILN_WORLD_STARTED ? "the client world has no weather sample yet"
                                                               : "the client world stopped (the main menu, or loading)");
        g_client_weather_logged.store(false);
        return;
    }
    if (ev->kind != KILN_WORLD_SERVER) return;
    scale_world_event(ev->event, ev->session, g_closed);
    if (ev->event == KILN_WORLD_STARTED) {
        const bool closed = g_closed;
        g_closed = false;
        if (ev->session > 1 && !closed) {  // no STOPPING was seen (no world-destroy hook): drop the old world's objects
            weather_world_closed();
            g_synced.store(UINT32_MAX);
            g_pending_sync.store(-1);
            g_logged_state = g_logged_owner = g_ignored_logged = false;
            release_clock();
            g_gs.store(nullptr);
            g_server_daytime.store(nullptr);
            g_server_ws.store(nullptr);
        }
        g_need_bind.store(true);
        return;
    }
    if (ev->event != KILN_WORLD_STOPPING) return;
    g_closed = true;
    weather_world_closed();
    release_clock();
    g_gs.store(nullptr);
    g_server_daytime.store(nullptr);
    g_server_ws.store(nullptr);
    g_synced.store(UINT32_MAX);
    g_pending_sync.store(-1);
    g_reset_pending.store(false);
    g_logged_state = g_logged_owner = g_ignored_logged = false;
    logf(KILN_LOG_INFO, "time: server world closed; Daytime and WeatherSystem released");
}

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    kiln::play_clock.tick();
    if (g_need_bind.load(std::memory_order_relaxed)) bind_server_world();
    weather_pre(tick->step);
    if (!g_logged_state) {
        KilnTimeState s{};
        if (get(&s) == KILN_OK) {
            g_logged_state = true;
            logf(KILN_LOG_INFO,
                 "time: Daytime %p: %.4f h (field %.4f h), %s, day %.2f-%.2f h, day %.0f s, night %.0f s, scale %.2f, "
                 "counter %u, game time %lld ns, ecs %lld ns",
                 static_cast<void*>(g_daytime.load()), s.hours, s.hours_field, s.is_day ? "day" : "night",
                 s.day_start_hours, s.night_start_hours, s.day_length_s, s.night_length_s, s.time_scale,
                 s.change_counter, static_cast<long long>(s.game_time_ns), static_cast<long long>(s.ecs_time_ns));
        }
    }
    // a removed mod's hold: the one beneath, or the game's speed. Taken before the speed is read: an owner that goes in
    // between (any thread) leaves its mark for the next Pre
    const KilnOwner retired = g_scale_retired.load(std::memory_order_acquire) ? g_scale_retired.exchange(0) : 0;
    const float hold = effective_scale_hold();
    if (hold >= 0.0f || retired) {
        if (uint8_t* d = g_server_daytime.load(); g_can_scale && d) {
            float before = 0;
            const bool had = retired && read_scale(d, &before);
            apply_scale_hold(d, hold >= 0.0f ? hold : 1.0f);
            // the Gate keeps what lies beneath its pins from these notes: it must not bring the removed mod's speed back.
            // In the removed owner's name: kiln.time set nothing, and Conflicts shows no removed mod
            if (had) note_scale(retired, before, "kiln.time: a removed mod's Time.SetSpeed ended");
        }
    }
    const int64_t want = g_pending_sync.load();
    if (want >= 0 && g_can_probe && GetTickCount64() - static_cast<uint64_t>(g_pending_since.load()) > 30000) {
        g_pending_sync.store(-1);
        logf(KILN_LOG_INFO, "time: no ServerInfo carried change %lld within 30 s (last sent %u; the server sends it "
             "when clients are connected)", static_cast<long long>(want), g_synced.load());
    }
}

// Where the local player is, for the weather sample. The client world's main thread, at the end of its step.
void note_client_player(uintptr_t world) {
    static const KilnClientApi* client = nullptr;  // main thread only
    if (!client)
        client = static_cast<const KilnClientApi*>(
            g_api->service(KilnStr{KILN_CLIENT_SERVICE, sizeof(KILN_CLIENT_SERVICE) - 1}, KILN_CLIENT_VERSION));
    int64_t at_pos[3]{};
    bool ok = false;
    KilnClientState cs{};
    cs.size = sizeof cs;
    if (world && client && client->state(&cs) == KILN_OK && cs.local_player) {
        auto r = gf::world::getEntityTransform::call(g_owner, reinterpret_cast<void*>(world), cs.local_player);
        const auto* t = r.ok() ? static_cast<const int64_t*>(r.value) : nullptr;
        ok = t && g_copy_bytes(at_pos, t, sizeof at_pos);
    }
    std::lock_guard lock(g_client_pos.mu);
    g_client_pos.ok = ok;
    if (ok) std::memcpy(g_client_pos.at, at_pos, sizeof at_pos);
}

// v4: the end of each client-world step (the game's main thread): copy the client world's Daytime. Reads only, under SEH;
// the game's own client_update_daytime wrote it inside the step.
void KILN_CALL on_client_post(const KilnTickInfo* tick, void*) {
    const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
    if (g_can_client_weather && g_client_weather.wanted()) {
        note_client_player(world);
        if (!world) g_client_weather.clear("no client world (the main menu, or loading)");
    }
    if (!world) return g_client_clock.clear("no client world (the main menu, or loading)");
    const uintptr_t d = g_api->singleton(world, KilnStr{"g38_daytime::Daytime", 20});
    if (!d) return g_client_clock.skip("the client world has no g38_daytime::Daytime (yet)");
    uint8_t bytes[256];
    const int64_t ends[] = {g_client_fields.tod + 8, g_client_fields.day_start + 8, g_client_fields.night_start + 8,
                            g_client_fields.day_length + 8, g_client_fields.night_length + 8, g_client_fields.scale + 4,
                            g_client_fields.is_day + 1, g_client_fields.counter + 4};
    int64_t n = 0;
    for (const int64_t e : ends) n = e > n ? e : n;
    if (n <= 0 || n > static_cast<int64_t>(sizeof bytes)) return g_client_clock.skip("the Daytime layout is not one kiln.time reads");
    if (!g_copy_bytes(bytes, reinterpret_cast<const void*>(d), static_cast<size_t>(n)))
        return g_client_clock.skip("the client world's Daytime could not be read");
    KilnTimeClientState s{};
    if (const char* why = client_clock_of(bytes, static_cast<size_t>(n), g_client_fields, tick ? tick->step : 0, &s))
        return g_client_clock.skip(why);
    if (g_local_time.wanted() && D.anchor_ecs >= 0 && D.anchor_game >= 0 &&
        D.anchor_ecs <= n - 8 && D.anchor_game <= n - 8) {
        int64_t sync = 0, game = 0;
        std::memcpy(&sync, bytes + D.anchor_ecs, 8);
        std::memcpy(&game, bytes + D.anchor_game, 8);
        std::lock_guard lock(g_local_transition);
        const double elapsed = tick && std::isfinite(tick->wall_delta_ms) && tick->wall_delta_ms > 0
            ? tick->wall_delta_ms * 0.001 : 1. / 60;
        g_local_time.step(d, sync, game, s, elapsed, [&](int64_t to) { return set_client_anchor(d, sync, game, to); });
        g_client_clock.publish(s);
    } else g_client_clock.publish(s);
    if (!g_client_logged.exchange(true)) {
        logf(KILN_LOG_INFO, "time: client world %p: Daytime %p: %.4f h, %s, day %.2f-%.2f h, day %.0f s, night %.0f s, "
             "scale %.2f, counter %u (the game client's own clock, client_get)", reinterpret_cast<void*>(world),
             reinterpret_cast<void*>(d), s.hours, s.is_day ? "day" : "night", s.day_start_hours, s.night_start_hours,
             s.day_length_s, s.night_length_s, s.time_scale, s.change_counter);
    }
}

KilnResult KILN_CALL client_get(KilnTimeClientState* out) {
    return g_client_clock.get(out, g_api->feature(KilnStr{"world.lifecycle", sizeof("world.lifecycle") - 1}));
}

KilnResult KILN_CALL client_weather(KilnTimeClientWeather* out) {
    return g_client_weather.get(out, g_api->feature(KilnStr{"world.lifecycle", sizeof("world.lifecycle") - 1}));
}

// Kiln.Host's (client_reads_internal.h): an installed mod uses ClientWeather.
void KILN_CALL demand_reads(uint32_t reads) {
    if (reads & KILN_CLIENT_READ_WEATHER) g_client_weather.want();
}
const KilnClientReadsApi kClientReads = {{sizeof(KilnClientReadsApi), KILN_CLIENT_READS_VERSION}, &demand_reads};

const KilnTimeApi kTable = {{sizeof(KilnTimeApi), KILN_TIME_VERSION}, &get, &set_time_of_day, &reset_weather,
                            &set_time_scale, &time_scale_hold, &weather_table, &weather_layers, &weather_set,
                            &weather_room, &weather_change_seq, &weather_changes, &set_time_of_day_by, &set_time_scale_by,
                            &client_get, &time_scale_holder, &time_scale_held_by, &release_time_scales,
                            &weather_holder, &weather_change_owner, &reset_weather_by, &client_weather,
                            &set_local, &clear_local, &get_local};

bool cst(const char* name, int64_t* out) {
    return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

#endif  // !KILN_TIME_HOST_TEST
}  // namespace

#ifndef KILN_TIME_HOST_TEST
extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    g_base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    info->id = KilnStr{KILN_TIME_SERVICE, sizeof(KILN_TIME_SERVICE) - 1};
    info->version = KilnStr{"7", 1};
    clear_holds();
    start_world_state(api, owner);
    g_local_cleanup = kiln::retire::attach(api, owner, &on_owner_retiring);
    if (!g_local_cleanup)
        logf(KILN_LOG_WARN, "time: this core does not say when a mod goes; its holds stay until released or the world closes");
    kiln::wind::start(api, owner);  // kiln.wind (the cloud drift, the weather at a place): on its own feature

    const uintptr_t set_fn = gf::time::setTimeOfDay::address();
    if (!feat("time.read") || !set_fn || !gf::time::getGameTime::is_resolved() ||
        !gf::time::gameTimeToTod::is_resolved() || !cst("time/daytime.anchor_ecs", &D.anchor_ecs) ||
        !cst("time/daytime.anchor_game", &D.anchor_game) || !cst("time/daytime.counter", &D.counter) ||
        !cst("time/daytime.tod", &D.tod) || !cst("time/daytime.day_start", &D.day_start) ||
        !cst("time/daytime.night_start", &D.night_start) || !cst("time/daytime.day_length", &D.day_length) ||
        !cst("time/daytime.night_length", &D.night_length) || !cst("time/daytime.scale", &D.scale) ||
        !cst("time/daytime.is_day", &D.is_day)) {
        logf(KILN_LOG_WARN, "time: feature time.read unavailable on this build; kiln.time is off (worldState's other parts stay)");
        return KILN_OK;
    }
    g_can_set = feat("time.set") && gf::time::todToGameTime::is_resolved();

    {
        auto sub = gf::time::setTimeOfDay::after(owner, &on_set_time_of_day_after, 0, 0, "time.setTimeOfDay");
        if (!sub) {
            logf(KILN_LOG_ERROR, "time: hooking setTimeOfDay at rva 0x%llx failed (%d)",
                 static_cast<unsigned long long>(set_fn - g_base), sub.status());
            return KILN_ERR_UNAVAILABLE;
        }
        sub.detach();
    }

    if (feat("time.weather") && gf::time::weatherUpdate::is_resolved() && gf::time::weatherRemoveInstance::is_resolved() &&
        cst("time/weather.mode", &W.mode) && cst("time/weather.layers", &W.layers) &&
        cst("time/weather.layer_count", &W.count) && cst("time/weather.layer_stride", &W.stride) &&
        cst("time/weather.layer_cur", &W.cur) && cst("time/weather.layer_prev", &W.prev)) {
        auto sub_a = gf::time::weatherUpdate::after(owner, &on_weather_update_after, 0, 0, "time.weatherUpdate");
        auto sub_b = sub_a ? gf::time::weatherUpdate::before(owner, &on_weather_update_before, 0, 0, "time.weatherUpdate")
                           : gf::Subscription{};
        if (sub_a && sub_b) {
            sub_a.detach();
            sub_b.detach();
            g_can_weather = true;
        } else {
            logf(KILN_LOG_ERROR, "time: hooking WeatherSystem_update failed (%d %d)", sub_b.status(), sub_a.status());
        }
    }
    // v2: choosing the weather (docs/re/time.md "Choosing the weather"): the layer update is hooked, the game's start of
    // a phenomenon called; the resource's layout must be the reflected one
    if (g_can_weather && feat("time.weather_choose") && gf::time::weatherUpdateLayers::is_resolved() &&
        gf::time::weatherStartPhenomenon::is_resolved() && cst("time/weather.res_layers", &WT.res_layers) &&
        cst("time/weather.res_phenomena", &WT.res_phenomena) && cst("time/weather.res_layer_stride", &WT.layer_stride) &&
        cst("time/weather.res_phenomenon_stride", &WT.phenomenon_stride) &&
        cst("time/weather.res_layer_first", &WT.layer_first) && cst("time/weather.res_layer_count", &WT.layer_count) &&
        cst("time/weather.res_layer_nothing", &WT.layer_nothing) &&
        cst("time/weather.layer_phenomenon", &WT.layer_phenomenon)) {
        if (!weather_layout_ok(WT)) {
            logf(KILN_LOG_WARN, "time: the weather table's layout differs from the reflected one (layer %lld B, phenomenon "
                 "%lld B, nothing at +0x%llx); choosing the weather is off", static_cast<long long>(WT.layer_stride),
                 static_cast<long long>(WT.phenomenon_stride), static_cast<unsigned long long>(WT.layer_nothing));
        } else {
            auto sub_a = gf::time::weatherUpdateLayers::after(owner, &on_weather_layers_after, 0, 0, "time.weatherUpdateLayers");
            auto sub_b = sub_a ? gf::time::weatherUpdateLayers::before(owner, &on_weather_layers_before, 0, 0, "time.weatherUpdateLayers")
                               : gf::Subscription{};
            if (sub_a && sub_b) {
                sub_a.detach();
                sub_b.detach();
                g_can_choose = true;
            } else {
                logf(KILN_LOG_ERROR, "time: hooking WeatherUpdateLayers failed (%d %d)", sub_b.status(), sub_a.status());
            }
        }
    }
    if (feat("time.scale") && gf::time::setTimeScale::is_resolved()) {
        auto sub_a = gf::time::setTimeScale::after(owner, &on_set_scale_after, 0, 0, "time.setTimeScale");
        auto sub_b = sub_a ? gf::time::setTimeScale::before(owner, &on_set_scale_before, 0, 0, "time.setTimeScale")
                           : gf::Subscription{};
        if (sub_a && sub_b) {
            sub_a.detach();
            sub_b.detach();
            g_can_scale = true;
        } else {
            logf(KILN_LOG_ERROR, "time: hooking setTimeScale failed (%d %d)", sub_b.status(), sub_a.status());
        }
    }
    if (feat("time.sync_probe") && gf::settings::sendServerInfo::is_resolved() && cst("time/gs.daytime_synced", &g_gs_synced) &&
        cst("time/gs.server_game", &g_gs_server_game) && cst("time/sg.daytime", &g_sg_daytime)) {
        auto sub_a = gf::settings::sendServerInfo::after(owner, &on_send_server_info_after, 0, 0, "time.sendServerInfo");
        auto sub_b = sub_a ? gf::settings::sendServerInfo::before(owner, &on_send_server_info_before, 0, 0, "time.sendServerInfo")
                           : gf::Subscription{};
        if (sub_a && sub_b) {
            sub_a.detach();
            sub_b.detach();
            g_can_probe = true;
        } else {
            logf(KILN_LOG_ERROR, "time: hooking SendServerInfo failed (%d %d)", sub_b.status(), sub_a.status());
        }
    }

    KilnHandle h = 0;
    const bool world_events = api->subscribe_world(owner, &on_world, nullptr, &h) == KILN_OK;
    api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    // v4: the game client's own clock (the same time/daytime.* offsets time.read resolved above)
    g_client_fields = ClientClockFields{D.tod, D.day_start, D.night_start, D.day_length, D.night_length, D.scale, D.is_day,
                                       D.counter};
    g_client_clock.set_game_client(api->side() == KILN_SIDE_CLIENT);
    g_client_weather.set_game_client(api->side() == KILN_SIDE_CLIENT);
    // client_weather: the weather update's hook (time.weather) sees the client's WeatherSystem too
    g_can_client_weather = api->side() == KILN_SIDE_CLIENT && g_can_weather && feat("weather.sample") &&
                           gf::weather::sampleAt::is_resolved() && gf::world::getEntityTransform::is_resolved() &&
                           feat("world.lifecycle") && world_events;
    if (api->side() != KILN_SIDE_CLIENT)
        g_client_weather.never("not a game client: a dedicated server has no local player (read Time.Weather there)");
    else if (!g_can_client_weather)
        g_client_weather.never("this game build or Kiln cannot sample the client's weather (features time.weather, "
                               "weather.sample, world.lifecycle)");
    if (api->side() != KILN_SIDE_CLIENT) {
        g_client_clock.clear("not a game client: a dedicated server has no client world (read Time.State there)");
    } else if (!feat("world.lifecycle")) {
        g_client_clock.clear("world.lifecycle unavailable: cannot follow the client world's lifetime");
    } else if (!world_events) {
        g_client_clock.clear("kiln.time could not follow the client world's lifetime");
    } else if (api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &on_client_post, nullptr, &h) != KILN_OK) {
        g_can_client_weather = false;
        g_client_weather.never("kiln.time could not follow the client world's steps");
        g_client_clock.clear("kiln.time could not follow the client world's steps");
        logf(KILN_LOG_WARN, "time: could not subscribe to client-world steps: the client's clock (client_get) is unavailable");
    }
    logf(KILN_LOG_INFO, "time: hooks on setTimeOfDay rva 0x%llx; set %s, weather %s, weather choice %s, sync probe %s, speed %s",
         static_cast<unsigned long long>(set_fn - g_base), g_can_set ? "on" : "off", g_can_weather ? "on" : "off",
         g_can_choose ? "on" : "off", g_can_probe ? "on" : "off", g_can_scale ? "on" : "off");
    if (api->side() == KILN_SIDE_CLIENT)
        api->register_service(owner, KilnStr{KILN_CLIENT_READS_TIME_SERVICE, sizeof(KILN_CLIENT_READS_TIME_SERVICE) - 1}, &kClientReads);
    return api->register_service(owner, KilnStr{KILN_TIME_SERVICE, sizeof(KILN_TIME_SERVICE) - 1}, &kTable);
}

#endif  // !KILN_TIME_HOST_TEST
