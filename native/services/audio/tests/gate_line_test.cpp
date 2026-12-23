// SPDX-License-Identifier: MIT
// localAudio's voiceover and narrate actions (v1-gate-media) on the real audio.cpp, the game layer stubbed: the handlers
// attach_gate() registers, driven through the kind's action callback as the Gate's turn calls it (cg::Kind -> Table::dispatch
// over the generated descriptors), with kiln.internal.gate and kiln.internal.gate.actions faked so every record is seen.
//  - a request reaches kiln.audio's voiceover_play / narrate with the values the old call passes for the same inputs (its
//    left-out arguments are the old call's defaults), under the calling mod, and is recorded once (the old t_* entries are
//    noted once, as before);
//  - a request without its line, or with a line that is no GUID, null, a wrong type or an unknown argument, is refused
//    gate:range and the service is never called; the feature off, the mod unloading and a full service are refused with
//    their own tokens;
//  - a line a request started is the mod's like any other: localAudio.stop and the mod's unloading end it.
#include <cstdio>
#include <string>
#include <vector>

#include "../audio.cpp"

namespace kau {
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
void alog(int, const char*, ...) {}
int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }
double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
uint64_t now_ms() { return 1000; }
bool game_init() { return true; }
uint32_t t_next_instance = 1;
std::vector<uint8_t> t_vo_requests;  // the first GUID byte of each line the game was asked for
bool g_sound_start(uint32_t, const uint8_t[16], const PlayParams*, uint32_t* out) { return *out = t_next_instance++, true; }
bool g_sound_stop(uint32_t, int64_t) { return true; }
bool g_sound_set_volume(uint32_t, float, int64_t) { return true; }
bool g_sound_set_position(uint32_t, const int64_t[3]) { return true; }
bool g_sound_set_pitch(uint32_t, float) { return true; }
bool g_sound_is_playing(uint32_t, bool* out) { return *out = true, true; }
bool g_entity_position(uintptr_t, KilnEntity, KilnVec3*) { return false; }
bool g_vo_request(uintptr_t, const uint8_t guid[16], KilnEntity) { return t_vo_requests.push_back(guid[0]), true; }
bool g_vo_set_position(uintptr_t, const int64_t[3]) { return true; }
bool g_lore_push(uintptr_t, const uint8_t[16], uint32_t, uint32_t) { return true; }
bool g_read(uintptr_t, void*, size_t) { return false; }
}  // namespace kau

namespace {
int g_pass = 0, g_fail = 0;
void check(bool ok, const std::string& what) {
    if (ok) ++g_pass;
    else ++g_fail, std::printf("FAIL %s\n", what.c_str());
}
bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }

// the Gate's side, faked
struct Rec {
    uint32_t field, outcome, flags;
    KilnOwner owner;
    uint64_t ticket;
    std::string args, receipt, reason, source;
};
std::vector<Rec> g_recs;
KilnGateKindDesc g_kind{};
constexpr uint32_t kFirst = 500;
KilnResult KILN_CALL f_register_kind(KilnOwner, const KilnGateKindDesc* d, uint32_t* kind, uint32_t* first) {
    g_kind = *d;
    *kind = 1;
    *first = kFirst;
    return KILN_OK;
}
KilnResult KILN_CALL f_unregister_kind(KilnOwner, uint32_t) { return KILN_OK; }
std::string text(KilnStr s) { return s.len ? std::string(s.ptr, s.len) : std::string(); }
KilnGateInternalApi gate_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof t, KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = &f_register_kind;
    t.unregister_kind = &f_unregister_kind;
    return t;
}
const KilnGateInternalApi kGate = gate_table();
const KilnGateActionsInternalApi kActs = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner, const KilnGateKindDesc*, uint32_t, const KilnGateActionDesc*, uint32_t) -> KilnResult { return KILN_OK; },
    [](const KilnGateActionRecord* r) -> KilnResult {
        g_recs.push_back(Rec{r->field, r->outcome, r->flags, r->owner, r->ticket, text(r->arguments), text(r->receipt), text(r->reason),
                             text(r->source)});
        return KILN_OK;
    },
};
const void* KILN_CALL f_service(KilnStr name, uint32_t) {
    const std::string n = text(name);
    if (n == KILN_GATE_INTERNAL_SERVICE) return &kGate;
    if (n == KILN_GATE_ACTIONS_INTERNAL_SERVICE) return &kActs;
    return nullptr;
}

namespace gs = kiln::gate::schema;
constexpr KilnOwner kMod = 21, kOther = 22, kGone = 23;
uint64_t g_ticket = 0;

// one Gate call at the client turn, as the core makes it: the kind's action callback with the action's field
KilnGateResult act(KilnOwner owner, uint32_t action, const std::string& json) {
    KilnGateBindWrite w{};
    w.size = sizeof w;
    w.bind = KILN_GATE_BIND_ACTION;
    w.field = gs::kLocalAudioActions[action].field;
    w.owner = owner;
    w.ticket = ++g_ticket;
    w.step = 7;
    w.json = KilnStr{json.data(), json.size()};
    KilnGateKey key{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0};
    KilnGateResult out{};
    out.size = sizeof out;
    g_kind.action(g_kind.user, &key, &w, &out);
    return out;
}
const kau::Entry* entry(KilnSound h) {
    auto it = kau::g_entries.find(h);
    return it == kau::g_entries.end() ? nullptr : &it->second;
}
bool same(const kau::Entry* a, const kau::Entry* b) {
    return a && b && a->owner == b->owner && a->kind == b->kind && std::memcmp(a->guid, b->guid, 16) == 0 && a->scene == b->scene &&
           a->entity == b->entity && a->req_flags == b->req_flags && a->position.x == b->position.x && a->position.y == b->position.y &&
           a->position.z == b->position.z && a->name_loca == b->name_loca && a->desc_loca == b->desc_loca && a->state == b->state;
}
const char* kLine = "00112233-4455-6677-8899-aabbccddeeff";  // GUID bytes in the game's order start 0x33
}  // namespace

int main() {
    using namespace kau;
    g_scenes_ok = true;
    g_sys = 0x1000;
    for (int i = 0; i < KILN_AUDIO_SCENES; ++i) g_scenes[i] = static_cast<uint32_t>(i + 1);
    H.voiceover = true;
    H.narration = true;

    KilnApi api{};
    api.size = sizeof api;
    api.service = &f_service;
    g_api = &api;
    attach_gate();
    check(gate_kind().attached() && g_kind.action != nullptr, "attach_gate registers localAudio with the (faked) Gate");
    uint8_t line[16];
    check(guid_bytes(kLine, line) && line[0] == 0x33, "the test's line is a GUID");
    const uint32_t fVoice = kFirst + gs::kLocalAudioActions[gs::kLocalAudioActVoiceover].field;
    const uint32_t fNarrate = kFirst + gs::kLocalAudioActions[gs::kLocalAudioActNarrate].field;

    // ---- voiceover: the old call and the request agree; one record each ----
    g_recs.clear();
    const KilnSound old = t_voiceover_play(kMod, line, 0, nullptr);
    check(old != 0 && g_recs.size() == 1 && (g_recs[0].flags & KILN_GATE_ACTION_NOTED) && g_recs[0].field == fVoice &&
              g_recs[0].owner == kMod && g_recs[0].receipt == "{\"sound\":" + std::to_string(old) + "}",
          "voiceover: the old call is noted once under its mod, its handle the receipt");
    g_recs.clear();
    const uint32_t live = g_live;
    KilnGateResult r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + "\"}");
    const KilnSound h = static_cast<KilnSound>(r.after.i);
    check(r.outcome == KILN_GATE_APPLIED && h != 0 && h != old && g_live == live + 1,
          std::string("voiceover: a request with its line only is applied, the handle in after (") + r.reason + ")");
    check(same(entry(h), entry(old)), "voiceover: ... and reaches voiceover_play as Voiceover.Play(line) does: no speaker, no position");
    check(g_recs.size() == 1 && !(g_recs[0].flags & KILN_GATE_ACTION_NOTED) && g_recs[0].field == fVoice && g_recs[0].owner == kMod &&
              g_recs[0].ticket == g_ticket && g_recs[0].outcome == KILN_GATE_APPLIED && g_recs[0].receipt == "{\"sound\":" + std::to_string(h) + "}",
          "voiceover: the request is recorded once (its ticket, its mod, the handle), never noted as well");
    const KilnVec3 at{100.5, 20, -3};
    const KilnSound old2 = t_voiceover_play(kMod, line, 77, &at);
    r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + R"(", "speaker": 77, "at": [100.5, 20, -3]})");
    check(r.outcome == KILN_GATE_APPLIED && same(entry(static_cast<KilnSound>(r.after.i)), entry(old2)) &&
              entry(old2)->req_flags == KILN_AUDIO_AT && entry(old2)->entity == 77,
          "voiceover: speaker and at reach the service as the old call's (speaker 77 at a place)");
    r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + R"(", "speaker": 0, "at": null})");
    check(r.outcome == KILN_GATE_APPLIED && same(entry(static_cast<KilnSound>(r.after.i)), entry(old)),
          "voiceover: speaker 0 and a null at are left out (as Voiceover.Play(line))");
    r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": "{)") + kLine + "}\"}");
    check(r.outcome == KILN_GATE_APPLIED, "voiceover: a braced GUID is a line, as play's cue");
    r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": "ffffffff-0000-0000-0000-000000000000", "line": ")") + kLine + "\"}");
    check(r.outcome == KILN_GATE_APPLIED && entry(static_cast<KilnSound>(r.after.i))->guid[0] == 0x33,
          "voiceover: a duplicated argument name: the last one counts (the framework's JSON reading)");

    // VoiceoverSetPosition takes signed 32.32 metres. Keep the exact
    // negative endpoint and the last representable double below +2^31.
    const KilnVec3 edge{-2147483648.0, 0, std::nextafter(2147483648.0, 0.0)};
    const KilnSound edge_line = t_voiceover_play(kMod, line, 0, &edge);
    r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + R"(", "at":[-2147483648,0,2147483647.9999998]})");
    check(edge_line && r.outcome == KILN_GATE_APPLIED && same(entry(edge_line), entry(static_cast<KilnSound>(r.after.i))),
          "voiceover accepts both edges of the signed 32.32 position");
    const KilnVec3 outside{0, 2147483648.0, 0};
    g_recs.clear();
    check(!t_voiceover_play(kMod, line, 0, &outside) && g_recs.size() == 1 && g_recs[0].outcome == KILN_GATE_REFUSED,
          "a direct line beyond signed 32.32 is refused once");

    // ---- refusals: the service never called ----
    struct Bad {
        const char* json;
        const char* needle;
        const char* what;
    };
    const Bad bad[] = {
        {"", "\"line\" is required", "no arguments (the key-only LocalAudio.Voiceover(key)'s {})"},
        {"{}", "\"line\" is required", "{}"},
        {R"({"line": null})", "\"line\" is required", "a null line"},
        {R"({"line": ""})", "\"line\" is a GUID", "an empty line"},
        {R"({"line": "00000000-0000-0000-0000-000000000000"})", "\"line\" is a GUID", "the zero GUID"},
        {R"({"line": "0011-22"})", "\"line\" is a GUID", "a short GUID"},
        {R"({"line": 5})", "\"line\" is string", "a number"},
        {R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "speaker": -1})", "\"speaker\" is int", "a speaker below 0"},
        {R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "speaker": 1.5})", "a whole number", "a fractional speaker"},
        {R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "at": [1, 2]})", "\"at\" is vec3", "an at of two numbers"},
        {R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "at": [2147483648, 0, 0]})", "32.32", "a positive overflow"},
        {R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "at": [0, 0, -2147483648.0000005]})", "32.32", "a negative overflow"},
        {R"({"line": "00112233-4455-6677-8899-aabbccddeeff", "volume": 1})", "no argument \"volume\"", "an unknown argument"},
        {"[1]", "one JSON object", "not an object"},
        {"{\"line\":", "not JSON", "malformed JSON"},
    };
    for (const Bad& b : bad) {
        g_recs.clear();
        const uint32_t before = g_live;
        r = act(kMod, gs::kLocalAudioActVoiceover, b.json);
        check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range") && has(r.reason, b.needle) && g_live == before &&
                  g_recs.size() == 1 && g_recs[0].outcome == KILN_GATE_REFUSED,
              std::string("voiceover: ") + b.what + " is refused gate:range, nothing played, one record (" + r.reason + ")");
    }
    H.voiceover = false;
    r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + "\"}");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:unavailable: audio.voiceover"),
          std::string("voiceover: the feature off on this build: gate:unavailable (") + r.reason + ")");
    H.voiceover = true;
    const uint32_t keep = g_live;
    g_live = 4096;
    r = act(kMod, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + "\"}");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:refused") && has(r.reason, "4096"),
          std::string("voiceover: 4096 sounds and lines live: gate:refused (") + r.reason + ")");
    g_live = keep;

    // ---- narrate ----
    g_recs.clear();
    const KilnSound n_old = t_narrate(kMod, line, 0, 0);
    r = act(kMod, gs::kLocalAudioActNarrate, std::string(R"({"line": ")") + kLine + "\"}");
    check(r.outcome == KILN_GATE_APPLIED && same(entry(static_cast<KilnSound>(r.after.i)), entry(n_old)) &&
              entry(n_old)->kind == KILN_AUDIO_KIND_NARRATION && entry(n_old)->scene == KILN_AUDIO_SCENE_LORE,
          std::string("narrate: a request with its line reaches narrate as Voiceover.Narrate(line) does (") + r.reason + ")");
    check(g_recs.size() == 2 && (g_recs[0].flags & KILN_GATE_ACTION_NOTED) && !(g_recs[1].flags & KILN_GATE_ACTION_NOTED) &&
              g_recs[0].field == fNarrate && g_recs[1].field == fNarrate && g_recs[1].owner == kMod,
          "narrate: the old call noted once, the request recorded once");
    const KilnSound n_old2 = t_narrate(kMod, line, 4000000000u, 12);
    r = act(kMod, gs::kLocalAudioActNarrate, std::string(R"({"line": ")") + kLine + R"(", "nameLoca": 4000000000, "descriptionLoca": 12})");
    check(r.outcome == KILN_GATE_APPLIED && same(entry(static_cast<KilnSound>(r.after.i)), entry(n_old2)) &&
              entry(n_old2)->name_loca == 4000000000u && entry(n_old2)->desc_loca == 12,
          "narrate: the loca tags reach the service as the old call's");
    r = act(kMod, gs::kLocalAudioActNarrate, std::string(R"({"line": ")") + kLine + R"(", "nameLoca": 0, "descriptionLoca": 0})");
    check(r.outcome == KILN_GATE_APPLIED && same(entry(static_cast<KilnSound>(r.after.i)), entry(n_old)), "narrate: loca tags 0 are none");
    r = act(kMod, gs::kLocalAudioActNarrate, "{}");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:range: narrate: \"line\" is required"),
          std::string("narrate: the key-only {} is refused gate:range (") + r.reason + ")");
    r = act(kMod, gs::kLocalAudioActNarrate, std::string(R"({"line": ")") + kLine + R"(", "nameLoca": 4294967296})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "nameLoca"), "narrate: a loca tag past 32 bits is refused (the schema)");
    r = act(kMod, gs::kLocalAudioActNarrate, std::string(R"({"line": ")") + kLine + R"(", "speaker": 3})");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "no argument \"speaker\""), "narrate: voiceover's arguments are not narrate's");
    H.narration = false;
    r = act(kMod, gs::kLocalAudioActNarrate, std::string(R"({"line": ")") + kLine + "\"}");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:unavailable: audio.narration"), "narrate: narration off: gate:unavailable");
    H.narration = true;

    // ---- a request's line is its mod's: stop and unloading end it, none is left behind ----
    r = act(kOther, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + "\"}");
    const KilnSound mine = static_cast<KilnSound>(r.after.i);
    check(r.outcome == KILN_GATE_APPLIED && entry(mine)->owner == kOther, "a request's line belongs to the calling mod");
    r = act(kOther, gs::kLocalAudioActStop, "{}");
    check(r.outcome == KILN_GATE_APPLIED && entry(mine)->stop_req, "localAudio.stop {} stops every line the mod's requests started");
    r = act(kGone, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + "\"}");
    const KilnSound gone_line = static_cast<KilnSound>(r.after.i);
    r = act(kGone, gs::kLocalAudioActNarrate, std::string(R"({"line": ")") + kLine + "\"}");
    const KilnSound gone_lore = static_cast<KilnSound>(r.after.i);
    check(gone_line && gone_lore, "a mod's request lines are queued");
    owner_retiring(kGone, nullptr);
    r = act(kGone, gs::kLocalAudioActVoiceover, std::string(R"({"line": ")") + kLine + "\"}");
    check(r.outcome == KILN_GATE_REFUSED && has(r.reason, "gate:revoked"), std::string("the unloading mod's request is refused gate:revoked (") + r.reason + ")");
    on_ui_frame(0, nullptr);
    t_vo_requests.clear();
    on_vo_update_pre(0x5000);
    check(api_state(gone_line) == KILN_SOUND_STOPPED && api_state(gone_lore) == KILN_SOUND_STOPPED && api_state(mine) == KILN_SOUND_STOPPED,
          "the unloading mod's request lines and the stopped one end at the next update, none left playing");
    size_t live_of_gone = 0;
    for (const auto& [id, e] : g_entries)
        if (e.owner == kGone && !final_state(e.state)) ++live_of_gone;
    check(live_of_gone == 0, "no live handle is left of the unloading mod");

    // A new client world can start without a destroy event for the old one
    // (tick.cpp begin_world). Neither entry path may play into the next world.
    KilnWorldEvent world{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 1, 0x1000};
    on_world(&world, nullptr);
    const auto voice = std::string(R"({"line":")") + kLine + "\"}";
    for (const bool stop : {true, false}) {
        g_recs.clear();
        const auto direct = t_voiceover_play(kMod, line, 77, nullptr);
        const auto lore = t_narrate(kMod, line, 0, 0);
        const auto request = act(kOther, gs::kLocalAudioActVoiceover, voice);
        const auto narration = act(kOther, gs::kLocalAudioActNarrate, voice);
        check(direct && lore && request.outcome == KILN_GATE_APPLIED && narration.outcome == KILN_GATE_APPLIED &&
                  g_recs.size() == 4, "four direct and Gate calls admitted before the world change");
        if (stop) {
            world.event = KILN_WORLD_STOPPING;
            on_world(&world, nullptr);
        }
        world.event = KILN_WORLD_STARTED;
        ++world.session;
        world.world += 0x1000;
        on_world(&world, nullptr);
        // The manager can update before another UI drain. A fresh request
        // must survive the drain even when STOPPING and STARTED were adjacent.
        const auto fresh = act(kOther, gs::kLocalAudioActVoiceover, voice);
        Entry racing;
        racing.owner = kMod;
        racing.kind = KILN_AUDIO_KIND_VOICEOVER;
        check(!add_entry(std::move(racing), world.session - 1), "a writer resuming at insertion with the old session is refused");
        on_vo_update_post(0x4000);
        check(api_state(fresh.after.i) == KILN_SOUND_PENDING, "an old manager's late Post cannot complete a fresh queued line");
        t_vo_requests.clear();
        on_vo_update_pre(0x5000);
        on_ui_frame(0, nullptr);
        for (KilnSound id : {direct, lore, KilnSound(request.after.i), KilnSound(narration.after.i)})
            check(entry(id) && entry(id)->reason == KILN_AUDIO_END_WORLD_ENDED && !entry(id)->pushed,
                  "the previous world's line ended before the manager update");
        check(t_vo_requests.size() == 1 && g_vo_current == fresh.after.i && g_recs.size() == 5,
              "only the fresh request reached the manager and no extra action was recorded");
    }

    // The direct table is callable on any thread, including from a later
    // stop subscriber. A frame drain does not start another client world.
    world.event = KILN_WORLD_STOPPING;
    on_world(&world, nullptr);
    on_ui_frame(0, nullptr);
    g_recs.clear();
    const auto late = t_voiceover_play(kMod, line, 77, nullptr);
    const auto late_lore = t_narrate(kOther, line, 0, 0);
    check(!late && !late_lore && g_vo_queue.empty(), "a late call cannot queue for the next voice manager");
    check(g_recs.size() == 2 && g_recs[0].outcome == KILN_GATE_REFUSED && g_recs[1].outcome == KILN_GATE_REFUSED,
          "one refusal per late table call");
    const auto stopped = act(kOther, gs::kLocalAudioActNarrate, voice);
    check(stopped.outcome == KILN_GATE_REFUSED && has(stopped.reason, "gate:no_world") && g_recs.size() == 3,
          "service reports a stopped client, not a capacity refusal");
    world.event = KILN_WORLD_STARTED;
    ++world.session;
    on_world(&world, nullptr);
    t_vo_requests.clear();
    on_vo_update_pre(0x6000);
    check(t_vo_requests.empty(), "no stale speaker reaches the new manager");
    const auto fresh = t_voiceover_play(kMod, line, 78, nullptr);
    on_vo_update_pre(0x6000);
    check(fresh && g_vo_current == fresh && t_vo_requests.size() == 1, "a new direct line reaches the fresh manager once");

    std::printf("audio gate_line_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
