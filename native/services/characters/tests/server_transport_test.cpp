// SPDX-License-Identifier: MIT
// Drive the production transport and its actual detour handlers through a fake API. No exe, game, or Wine.
#include "../server_transport.h"
#include "../server_wire.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_players.h"

#include <cstdio>
#include <cstdlib>
#include <iterator>
#include <map>
#include <string>
#include <string_view>

namespace {
using namespace server_characters;
int checks;
#define CHECK(x) do { ++checks; if (!(x)) { std::printf("FAIL %d: %s\n", __LINE__, #x); std::abort(); } } while (0)
KilnApi host{};
KilnCapsApi caps{};
KilnHooksApi hooks{};
KilnPlayersApi players{};
bool verified = true, qualified = true, tick = true, feature = true, server = true, missing = false;
bool hooks_enabled = true, fail_build_info = false, unterminated_sha = false;
bool players_missing = false, hooks_missing = false, caps_missing = false;
bool bad_save_layout = false;
std::map<std::string, uint32_t> cap_rows;
int plans, fail_install, installs, revokes, swaps, saves, sends, writes, parses;
// Every qualified server and what its ParseUpload returns at +8 (docs/re/characters.md, "Server-held characters").
struct QualifiedBuild {
    const char* sha;
    UploadResult result;
};
constexpr QualifiedBuild builds[] = {
    {"c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f", UploadResult::IsNew},     // 26404334
    {"f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", UploadResult::IsNew},     // 26430253
    {"d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605", UploadResult::IsNew},     // 27054986
    {"3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956", UploadResult::IsNew},     // 27094742
    {"41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3", UploadResult::HasEntity}, // 27235125
    {"8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427", UploadResult::HasEntity}, // 27410843
};
constexpr char sha_unknown[] = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
const QualifiedBuild* build = std::end(builds) - 1;
struct CapReport {
    int calls = 0;
    uint32_t state = UINT32_MAX;
    uint32_t reason = UINT32_MAX;
    std::string text;
} cap_report{};
bool unknown_build, second_creator, missing_knowledge, bad_knowledge_layout;
bool fail_plan, keep_spawn, fail_save, final, invalid_swap, creator, advance, refuse, fail_second, pass_through;
uint32_t wanted_scene;
std::string last_log;
constexpr uint32_t Handle = 64;
std::array<std::array<uint8_t, 328>, 2> records{};
auto& record = records[0];
int upload_logs;
std::array<uint8_t, 32> save{};
Replication slot{};
Bytes original = {'S','2','B','H',2,0,0,0,9,1,6,0,0,0,'z',1,2,3};
Bytes held = {'S','2','B','H',2,0,0,0,9,0,6,0,0,0,9,10,11};
Bytes ids = {4,0,0,0, 3,0,0,0}, values = {8,0,0,0, 9,0,0,0};
const Bytes originalEntity = original, originalIds = ids, originalValues = values;
const size_t replySize = 15 + original.size() + ids.size() + values.size();
Bytes upload, replacement, echoed;
std::map<std::string, uintptr_t> symbols;
std::map<uintptr_t, void*> handlers;

std::string key(KilnStr s) { return std::string(s.ptr, s.len); }

template <typename T> void put(uint8_t* ptr, size_t offset, T value) {
    std::memcpy(ptr + offset, &value, sizeof value);
}

size_t decode(void* dst, size_t capacity, const void* src, size_t length) {
    if (!length || *static_cast<const uint8_t*>(src) != 'z' || length - 1 > capacity) return SIZE_MAX;
    std::memcpy(dst, static_cast<const uint8_t*>(src) + 1, length - 1);
    return length - 1;
}

void game_start(uint8_t*, uint32_t handle) { slot = {}; slot.handle = handle; slot.state = 1; }

Result* game_parse(Result* out, Replication* r) {
    ++parses;
    *out = {};
    // Each build returns its own meaning for both parses, independent of the wire byte.
    const bool entity = r->wire.data == upload.data() ? !creator : !second_creator;
    out->entity_flag = entity == (build->result == UploadResult::HasEntity);
    if (r->wire.data == upload.data()) {
        r->entity = {original.data(), original.size(), original.size()};
        r->ids = {ids.data(), 2, 2};
        r->values = {values.data(), 2, 2};
    } else {
        CHECK(r->wire.count == replacement.size());
        CHECK(std::memcmp(r->wire.data, replacement.data(), replacement.size()) == 0);
        if (fail_second) throw 1;
        r->entity = {held.data(), held.size(), held.size()};
        r->ids = r->values = {};
    }
    return out;
}

uint8_t* game_publish(uint8_t* result, void*, uint8_t*) {
    if (advance) {
        ++slot.generation;
        slot.final_save = final;
    }
    return result;
}

void game_write(Replication* r, void*, uint32_t version) {
    ++writes;
    if (pass_through) {
        CHECK(r == &slot && version == slot.version);
        return;
    }
    CHECK(r != &slot && r->mode == 2 && r->final_save == final && version == slot.version);
    CHECK(r->ids.count == 2 && r->values.count == 2);
    CHECK(!std::memcmp(r->ids.data, originalIds.data(), originalIds.size()) &&
          !std::memcmp(r->values.data, originalValues.data(), originalValues.size()));
    echoed.assign(r->entity.data, r->entity.data + r->entity.count);
}

// Model the vanilla channel-10 planner. Only a full request clears the player's preloaded map.
constexpr size_t KnowledgeStride = 0x110, PlayerReady = 0x1e, PlayerFull = 0x22;
std::array<uint8_t, KnowledgeStride * 2> replication{};
constexpr size_t Blocks = 0x98, Single = 0xd2, BlockStride = 0x90, BlockValid = 0x8a;
std::array<uint8_t, Single + 1> knowledge{};
std::array<uint8_t, BlockStride * 2> blocks{};
std::array<uint32_t, 2> local_quest{77, 88}, server_quest{0, 99};
int knowledge_updates, full_maps;
void game_knowledge(uint8_t* state, void* registry, uint32_t handle) {
    CHECK(state == replication.data() && registry == knowledge.data());
    const auto i = handle & 63;
    auto* player = state + i * KnowledgeStride;
    ++knowledge_updates;
    if (player[PlayerReady] && player[PlayerFull]) {
        CHECK(blocks[i * BlockStride + BlockValid]);
        local_quest[i] = server_quest[i];
        ++full_maps;
        player[PlayerFull] = 0;
    }
}

void game_send(Replication* r, void*, void*) { ++sends; CHECK(r == &slot); }

struct Spawn { uint8_t status; uint8_t rest[63]; };
Spawn* game_spawn(Spawn* result, uint8_t* p, uint8_t*) { result->status = p[320] == 1 ? 0 : 6; return result; }
uint32_t game_scene(void* world, uint32_t scene) {
    CHECK(world == &slot);
    return scene == 31 ? 5 : 0;
}
Spawn* game_transform(Spawn* result, uint8_t* p, uint8_t*) {
    CHECK(word(p + 20) == 5 && word(p + 112) == 31);
    result->status = 0;
    return result;
}

template <auto F> auto hook() { return reinterpret_cast<decltype(F)>(handlers.at(reinterpret_cast<uintptr_t>(F))); }

size_t dispatch(KilnCharacterExchange* e) {
    CHECK(e->size == sizeof *e && e->account == 33 && e->handle == slot.handle && e->id[0] == 42);
    if (e->operation == KILN_CHARACTER_PLAN_SPAWN) {
        ++plans;
        CHECK(!e->length && !e->replacement && !e->capacity && key(e->name) == "player");
        e->override_spawn = !keep_spawn;
        e->scene = wanted_scene;
        return !fail_plan;
    }
    const Bytes body(e->body, e->body + e->length);
    CHECK(canonical(body));
    if (e->operation == KILN_CHARACTER_SWAP) {
        ++swaps;
        CHECK(key(e->name) == "player" && word(body.data() + 2) == original.size() - 1);
        CHECK(body[15] == 0 && body[20] == 1);
        CHECK(word(body.data() + body.size() - 20) == 2);
        if (refuse) return 0;
        CHECK(e->capacity >= replacement.size());
        std::copy(replacement.begin(), replacement.end(), e->replacement);
        if (invalid_swap) e->replacement[0] = 1;
        e->override_spawn = !keep_spawn;
        e->scene = wanted_scene;
        return replacement.size();
    }
    CHECK(e->operation == KILN_CHARACTER_SAVE && e->final_save == final && !e->replacement && body == replacement);
    ++saves;
    return !fail_save;
}

void setup() {
    host.size = sizeof host;
    host.log = [](KilnOwner, int32_t, KilnStr msg) {
        last_log = key(msg);
        if (last_log.find("original S2BH") != std::string::npos) {
            ++upload_logs;
            CHECK(last_log.ends_with("original S2BH revision 6, 18 encoded bytes, 2 knowledge pairs."));
        }
    };
    host.build_info = [](KilnBuildInfo* b) -> KilnResult {
        if (fail_build_info) return KILN_ERR_UNAVAILABLE;
        if (unterminated_sha) {
            std::memset(b->exe_sha256, 'a', sizeof b->exe_sha256);
        } else {
            const char* sha = unknown_build ? sha_unknown : build->sha;
            std::memcpy(b->exe_sha256, sha, 65);
        }
        b->verified = verified;
        b->side = server ? KILN_SIDE_SERVER : KILN_SIDE_CLIENT;
        b->hooks_enabled = hooks_enabled;
        return KILN_OK;
    };
    host.feature = [](KilnStr n) { return key(n) == "characters.server" ? feature : qualified; };
    host.on_tick_thread = [] { return tick; };
    host.service = [](KilnStr n, uint32_t min_version) -> const void* {
        if (key(n) == KILN_PLAYERS_SERVICE) return players_missing ? nullptr : &players;
        if (key(n) == KILN_CAPS_SERVICE) return caps_missing ? nullptr : &caps;
        if (key(n) == KILN_HOOKS_SERVICE)
            return hooks_missing || hooks.header.version < min_version ? nullptr : &hooks;
        return nullptr;
    };
    caps.header = {sizeof caps, KILN_CAPS_VERSION};
    caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {
        auto it = cap_rows.find(key(name));
        if (it == cap_rows.end()) return KILN_ERR_NOT_FOUND;
        out->state = KILN_CAP_UNAVAILABLE;
        out->reason = it->second;
        out->text = {};
        return KILN_OK;
    };
    caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        CHECK(key(name) == "characters.server");
        ++cap_report.calls;
        cap_report.state = state;
        cap_report.reason = reason;
        cap_report.text = key(text);
        return KILN_OK;
    };
    players.header = {sizeof players, 1};
    players.status = [](KilnPlayersStatus* status) -> KilnResult {
        status->records = 1;
        status->server_players = reinterpret_cast<uintptr_t>(record.data());
        return KILN_OK;
    };
    hooks.header = {sizeof hooks, 2};
    hooks.raw_detour = [](KilnOwner, uintptr_t target, const KilnHookOrder*, void* fn, void** original_fn,
                          KilnHandle* h) -> KilnResult {
        if (++installs == fail_install) return KILN_ERR_UNAVAILABLE;
        *original_fn = reinterpret_cast<void*>(target);
        *h = installs;
        handlers[target] = fn;
        return KILN_OK;
    };
    hooks.revoke = [](KilnHandle) -> KilnResult { ++revokes; return KILN_OK; };
    symbols = {{"characters/StartUpload", uintptr_t(game_start)}, {"characters/ParseUpload", uintptr_t(game_parse)},
               {"characters/PlanKnowledge", uintptr_t(game_knowledge)},
               {"characters/WriteReply", uintptr_t(game_write)}, {"characters/SendReply", uintptr_t(game_send)},
               {"characters/DecodeEntity", uintptr_t(decode)}, {"saves/PublishCharacters", uintptr_t(game_publish)},
               {"characters/SelectSpawn", uintptr_t(game_spawn)}, {"characters/SpawnScene", uintptr_t(game_scene)},
               {"characters/SpawnTransform", uintptr_t(game_transform)}};
    host.symbol = [](KilnStr name, uintptr_t* ptr) -> KilnResult {
        if (missing_knowledge && key(name) == "characters/PlanKnowledge") return KILN_ERR_NOT_FOUND;
        if (missing && key(name) == "characters/SendReply") return KILN_ERR_NOT_FOUND;
        *ptr = symbols.at(key(name));
        return KILN_OK;
    };
    host.constant = [](KilnStr name, int64_t* dst) -> KilnResult {
        static const std::map<std::string, int> fields{
            {"characters/knowledge.stride", KnowledgeStride}, {"characters/knowledge.base", 0x10},
            {"characters/knowledge.ready", 0xe}, {"characters/knowledge.full", 0x12},
            {"players/know.blocks", Blocks}, {"players/know.single", Single},
            {"players/know.block_stride", BlockStride}, {"players/know.block_valid", BlockValid},
            {"labbot/save2.slots", 8}, {"players/rec.count", 2}, {"players/rec.stride", 328}, {"players/rec.name", 32},
            {"players/rec.account", 72}, {"characters/rec.character", 80}, {"characters/rec.is_new", 320},
            {"characters/rec.spawn", 20}, {"characters/gs.state", 16}, {"characters/state.flags", 24},
            {"characters/gs.world", 8}, {"labbot/save.handle", 8}, {"labbot/save.state", 12},
            {"labbot/save.version", 260}, {"labbot/save.final", 249}, {"labbot/save.upload", 272}};
        *dst = fields.at(key(name));
        if (bad_save_layout && key(name) == "labbot/save.upload") *dst = 0;
        if (bad_knowledge_layout && key(name) == "characters/knowledge.full") *dst = KnowledgeStride;
        return KILN_OK;
    };
    put(knowledge.data(), Blocks, blocks.data());
    blocks[BlockValid] = 1;
    put(save.data(), 8, &slot);
    put(save.data(), 16, save.data());
    put(record.data(), 0, Handle);
    put(record.data(), 32, KilnStr{"player", 6});
    put(record.data(), 72, uint64_t{33});
    record[80] = 42;
    replacement = Snapshot{held, {}, {}}.upload(decode);
    upload = {1,2,3}; // sentinel for the game's own compressed upload parser
}

void gates() {
    KilnStr message{};
    uint32_t enabled = 0;
    auto blocked = [&](const char* why, uint32_t expected_reason, bool identities = true, bool simulated = false) {
        cap_report = {};
        initialize(&host, 1, identities, simulated);
        CHECK(availability(&message, &enabled) == KILN_ERR_UNAVAILABLE && !enabled);
        CHECK(key(message).find(why) != std::string::npos && enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 0);
        CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
              cap_report.reason == expected_reason && cap_report.text == key(message));
    };
    fail_build_info = true; blocked("Cannot identify", KILN_CAP_REASON_FAULTED); fail_build_info = false;
    verified = false; blocked("unverified", KILN_CAP_REASON_POLICY); verified = true;
    hooks_enabled = false; blocked("game hooks", KILN_CAP_REASON_POLICY); hooks_enabled = true;
    qualified = false; blocked("qualified", KILN_CAP_REASON_POLICY); qualified = true;
    unknown_build = true; blocked("parser result", KILN_CAP_REASON_POLICY); unknown_build = false;
    unterminated_sha = true; blocked("parser result", KILN_CAP_REASON_POLICY); unterminated_sha = false;
    feature = false; blocked("switch", KILN_CAP_REASON_SYMBOL_MISSING);
    cap_rows["characters.server"] = KILN_CAP_REASON_POLICY;
    blocked("switch", KILN_CAP_REASON_POLICY);
    cap_rows["characters.server"] = KILN_CAP_REASON_CONFLICT;
    blocked("switch", KILN_CAP_REASON_CONFLICT);
    cap_rows.clear();
    feature = true;
    server = false; blocked("dedicated", KILN_CAP_REASON_WRONG_SIDE); server = true;
    blocked("identity tracking", KILN_CAP_REASON_SYMBOL_MISSING, false, false);
    cap_rows["characters.id"] = KILN_CAP_REASON_POLICY;
    blocked("identity tracking", KILN_CAP_REASON_POLICY, false, false);
    cap_rows.clear();
    cap_rows["tick"] = KILN_CAP_REASON_FAULTED;
    blocked("identity tracking", KILN_CAP_REASON_FAULTED, false, false);
    cap_rows.clear();
    blocked("identity tracking", KILN_CAP_REASON_POLICY, false, true);
    missing = true; blocked("symbol", KILN_CAP_REASON_SYMBOL_MISSING); missing = false;
    bad_save_layout = true; blocked("player record layout", KILN_CAP_REASON_SYMBOL_MISSING); bad_save_layout = false;
    bad_knowledge_layout = true; blocked("knowledge replication layout", KILN_CAP_REASON_SYMBOL_MISSING); bad_knowledge_layout = false;
    missing_knowledge = true; blocked("symbol", KILN_CAP_REASON_SYMBOL_MISSING); missing_knowledge = false;
    // Missing or older kiln.caps must never block qualification or crash reporting.
    caps_missing = true;
    initialize(&host, 1, true);
    CHECK(availability(&message, &enabled) == KILN_OK && !enabled);
    caps_missing = false;
    caps.header.size = sizeof(KilnServiceHeader);
    initialize(&host, 1, true);
    CHECK(availability(&message, &enabled) == KILN_OK && !enabled);
    caps.header.size = sizeof caps;
    for (const auto& qualified_build : builds) {
        build = &qualified_build;
        cap_report = {};
        initialize(&host, 1, true);
        CHECK(availability(&message, &enabled) == KILN_OK && !enabled && installs == 0);
        CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_AVAILABLE &&
              cap_report.reason == KILN_CAP_REASON_NONE && cap_report.text.empty());
    }
    players_missing = true;
    cap_report = {};
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 0);
    CHECK(availability(&message, &enabled) == KILN_ERR_UNAVAILABLE && !enabled);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_SERVICE_MISSING && cap_report.text == key(message));
    // A retry after a latched transport refusal stays refused without reinstalling or clearing the refusal.
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 0 && cap_report.calls == 1);
    players_missing = false;
    initialize(&host, 1, true);
    players.header.size = sizeof(KilnServiceHeader);
    cap_report = {};
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 0);
    CHECK(availability(&message, &enabled) == KILN_ERR_UNAVAILABLE && !enabled);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_SERVICE_OLDER && cap_report.text == key(message));
    players.header.size = sizeof players;
    initialize(&host, 1, true);
    auto saved_status = players.status;
    players.status = nullptr;
    cap_report = {};
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 0);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_SERVICE_OLDER);
    players.status = saved_status;
    initialize(&host, 1, true);
    hooks_missing = true;
    cap_report = {};
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 0);
    CHECK(availability(&message, &enabled) == KILN_ERR_UNAVAILABLE && !enabled);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_SERVICE_MISSING && cap_report.text == key(message));
    hooks_missing = false;
    initialize(&host, 1, true);
    hooks.header.version = 1;
    cap_report = {};
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 0);
    CHECK(availability(&message, &enabled) == KILN_ERR_UNAVAILABLE && !enabled);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_SERVICE_OLDER && cap_report.text == key(message));
    hooks.header.version = 2;
    initialize(&host, 1, true);
    CHECK(availability(&message, &enabled) == KILN_OK && !enabled && installs == 0);
    fail_install = 7;
    cap_report = {};
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && revokes == 6);
    CHECK(availability(&message, &enabled) == KILN_ERR_UNAVAILABLE && !enabled);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_FAULTED && cap_report.text == key(message));
    // Re-enabling without re-initialization stays refused and leaves the faulted capability intact.
    CHECK(enable(dispatch) == KILN_ERR_UNAVAILABLE && installs == 7 && cap_report.calls == 1);
    // An in-flight handler after rollback must still call the unmodified game function.
    pass_through = true;
    hook<game_start>()(save.data(), Handle);
    Spawn location{};
    CHECK(hook<game_spawn>()(&location, record.data(), save.data())->status == 6);
    slot.state = 3;
    slot.version = 7;
    hook<game_write>()(&slot, nullptr, slot.version);
    hook<game_send>()(&slot, nullptr, nullptr);
    CHECK(writes == 1 && sends == 1 && !swaps && !saves);
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    CHECK(knowledge_updates == 1 && !full_maps && !replication[PlayerFull]);
    pass_through = false;
    writes = sends = 0;
    // Even if kiln.caps appeared after initialize(), enable() reports AVAILABLE once hooks are live.
    caps_missing = true;
    cap_report = {};
    initialize(&host, 1, true);
    CHECK(cap_report.calls == 0);
    caps_missing = false;
    fail_install = 0;
    CHECK(enable(dispatch) == KILN_OK && installs == 14);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_AVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_NONE && cap_report.text.empty());
    // Idempotent re-enable, null dispatch, and conflicting dispatch must keep the live transport and AVAILABLE row.
    auto other_dispatch = +[](KilnCharacterExchange*) -> size_t { return 0; };
    cap_report = {};
    CHECK(enable(dispatch) == KILN_OK && installs == 14 && cap_report.calls == 0);
    CHECK(enable(nullptr) == KILN_ERR_INVALID_ARGUMENT && cap_report.calls == 0);
    CHECK(enable(other_dispatch) == KILN_ERR_UNAVAILABLE && cap_report.calls == 0);
    CHECK(availability(&message, &enabled) == KILN_OK && enabled);
    // Re-initializing to a refused state while active must revoke hooks and clear enabled before reporting UNAVAILABLE.
    unknown_build = true;
    cap_report = {};
    initialize(&host, 1, true);
    CHECK(revokes == 13 && availability(&message, &enabled) == KILN_ERR_UNAVAILABLE && !enabled);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_UNAVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_POLICY && cap_report.text == key(message));
    unknown_build = false;
    cap_report = {};
    initialize(&host, 1, true);
    CHECK(cap_report.calls == 1 && cap_report.state == KILN_CAP_AVAILABLE &&
          cap_report.reason == KILN_CAP_REASON_NONE);
    CHECK(enable(dispatch) == KILN_OK && installs == 21);
    CHECK(availability(&message, &enabled) == KILN_OK && enabled);
}

void join(bool accepted, size_t capacity = replySize) {
    Result result{};
    hook<game_start>()(save.data(), Handle);
    slot.state = 2;
    slot.wire = {upload.data(), upload.size(), capacity};
    CHECK(hook<game_parse>()(&result, &slot) == &result && (result.error == 0) == accepted);
    CHECK(slot.wire.data == upload.data() && slot.wire.count == upload.size() && slot.wire.capacity == capacity);
    // The game's caller reads the byte next, so it must arrive with that build's own meaning.
    if (accepted) CHECK(result.entity_flag == (build->result == UploadResult::HasEntity) &&
                        slot.entity.data == held.data() && slot.ids.count == 0 && slot.values.count == 0);
}

void login_before_upload() {
    // A real client waits for a successful SelectSpawn response before it sends its saved entity.
    Spawn location{};
    Result result{};
    auto choose = [&] { return hook<game_spawn>()(&location, record.data(), save.data())->status; };
    auto upload_now = [&] {
        slot.state = 2;
        slot.wire = {upload.data(), upload.size(), replySize};
        return hook<game_parse>()(&result, &slot)->error;
    };
    hook<game_start>()(save.data(), Handle);
    CHECK(choose() == 0 && !record[320]);
    CHECK(choose() == 0 && plans == 1 && !swaps && !saves && !parses);
    // A plan never authorizes a server reply or a save.
    slot.state = 3;
    slot.version = 1;
    hook<game_write>()(&slot, nullptr, 1);
    hook<game_send>()(&slot, nullptr, nullptr);
    CHECK(!writes && !sends);
    replication[PlayerReady] = 1;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    CHECK(!full_maps); // a spawn plan alone does not authorize a map replacement
    CHECK(!upload_now() && plans == 1 && swaps == 1 && parses == 2 && upload_logs == 1);
    replication[PlayerReady] = 0;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    CHECK(!full_maps && !replication[PlayerFull]); // defer until the loaded character is ready
    replication[PlayerReady] = 1;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle + 64);
    CHECK(!full_maps); // stale generation, same slot
    tick = false;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    tick = true;
    blocks[BlockValid] = 0;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    blocks[BlockValid] = 1;
    knowledge[Single] = 1;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    knowledge[Single] = 0;
    CHECK(!full_maps && local_quest[0] == 77 && !replication[PlayerFull]);
    const auto before = replication;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    CHECK(full_maps == 1 && replication == before && !local_quest[0] && local_quest[1] == 88);
    CHECK(last_log.find("full player knowledge") != std::string::npos);
    local_quest[0] = 55;
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    CHECK(full_maps == 1 && replication == before && local_quest[0] == 55); // deltas resume
    CHECK(choose() == 0 && plans == 1);

    hook<game_start>()(save.data(), Handle);
    fail_plan = true;
    CHECK(choose() == 31 && plans == 2 && upload_now() && swaps == 1);
    fail_plan = false;
    hook<game_start>()(save.data(), Handle);
    keep_spawn = true;
    CHECK(choose() == 6 && plans == 3); // vanilla chooser sees original login flag
    keep_spawn = false;
    hook<game_start>()(save.data(), Handle);
    CHECK(choose() == 0 && plans == 4);
    record[81] = 1;
    CHECK(upload_now() && swaps == 1); // the account and full character ID must still match
    record[81] = 0;
    hook<game_start>()(save.data(), Handle);
    wanted_scene = 31;
    CHECK(choose() == 1 && plans == 5);
    save[24] = 2;
    CHECK(choose() == 0 && plans == 5);
    wanted_scene = 34;
    CHECK(upload_now() && swaps == 2); // never accept a different spawn after the login response
    wanted_scene = 0;
    save[24] = 0;
    swaps = parses = 0;
}

void lifecycle() {
    creator = true; join(false); creator = false;
    CHECK(!swaps && last_log.find("creator-only") != std::string::npos);
    record[320] = 1; join(false); record[320] = 0;
    CHECK(!swaps && last_log.find("Login record") != std::string::npos);
    tick = false; join(false); tick = true;
    CHECK(!swaps);
    join(false, replySize - 1);
    CHECK(!swaps && last_log.find("reply") != std::string::npos);
    refuse = true; join(false); refuse = false;
    invalid_swap = true; join(false); invalid_swap = false;
    fail_second = true; join(false); fail_second = false;
    second_creator = true; join(false); second_creator = false;
    CHECK(last_log.find("server-held") != std::string::npos);
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    CHECK(full_maps == 1 && local_quest[0] == 55); // a failed replacement never arms a refresh
    int prior = parses;
    hook<game_start>()(save.data(), Handle);
    slot.state = 2;
    slot.wire = {upload.data(), upload.size(), replySize};
    Result result{};
    auto other = slot;
    CHECK(hook<game_parse>()(&result, &other)->error && parses == prior); // right handle, wrong slot
    other.handle += 64;
    CHECK(hook<game_parse>()(&result, &other)->error && parses == prior); // late generation
    CHECK(!hook<game_parse>()(&result, &slot)->error && parses == prior + 2);
    CHECK(hook<game_parse>()(&result, &slot)->error && parses == prior + 2 && slot.entity.data == held.data());
    hook<game_knowledge>()(replication.data(), knowledge.data(), Handle);
    CHECK(full_maps == 2); // a new visit gets a new baseline
    // Reuse every game buffer before the worker runs. The echo must still carry the untouched upload.
    original.back() ^= 1;
    ids[0] ^= 1;
    values[0] ^= 1;
    Spawn location{};
    CHECK(hook<game_spawn>()(&location, record.data(), save.data())->status == 0 && !record[320]);
    uint8_t status = 0;
    hook<game_publish>()(&status, nullptr, save.data());
    CHECK(!saves);
    advance = true;
    for (int i = 1; i <= 2; ++i) {
        final = fail_save = i == 2;
        hook<game_publish>()(&status, nullptr, save.data());
        CHECK(saves == i);
        if (fail_save) CHECK(last_log.find("save failed") != std::string::npos);
        slot.version = i;
        slot.final_sent = final;
        slot.state = 3;
        hook<game_write>()(&slot, nullptr, i + 1); // stale/mismatched version
        CHECK(writes == 2 * (i - 1));
        hook<game_send>()(&slot, nullptr, nullptr);
        CHECK(sends == (i - 1) * 2); // no payload for a version not encoded with the original
        hook<game_write>()(&slot, nullptr, i);
        CHECK(writes == 2 * i - 1 && echoed == originalEntity && slot.full && slot.entity.data == held.data());
        hook<game_write>()(&slot, nullptr, i); // compression fallback
        CHECK(writes == 2 * i && echoed == originalEntity && slot.full);
        slot.full = 0;
        hook<game_send>()(&slot, nullptr, nullptr);
        CHECK(sends == 2 * (i - 1)); // no deltas, including on the final reply
        slot.full = 1;
        hook<game_send>()(&slot, nullptr, nullptr);
        hook<game_send>()(&slot, nullptr, nullptr);
        CHECK(sends == i * 2);
    }
    slot.state = 4;
    hook<game_send>()(&slot, nullptr, nullptr);
    CHECK(sends == 5);
    auto copy = slot;
    copy.state = 3;
    hook<game_send>()(&copy, nullptr, nullptr);
    CHECK(sends == 5);
    hook<game_start>()(save.data(), Handle + 64);
    slot.version = 2;
    slot.state = 3;
    hook<game_write>()(&slot, nullptr, 2);
    hook<game_send>()(&slot, nullptr, nullptr);
    CHECK(sends == 5 && writes == 4);
    original = originalEntity;
    ids = originalIds;
    values = originalValues;
    wanted_scene = 31; join(true);
    CHECK(hook<game_spawn>()(&location, record.data(), save.data())->status == 1);
    save[24] = 2;
    put(save.data(), 8, static_cast<Replication*>(nullptr));
    CHECK(hook<game_spawn>()(&location, record.data(), save.data())->status == 1);
    put(save.data(), 8, &slot);
    CHECK(hook<game_spawn>()(&location, record.data(), save.data())->status == 0);
    wanted_scene = 34; join(true);
    CHECK(hook<game_spawn>()(&location, record.data(), save.data())->status == 31);
    // Per-connection upload/save/spawn refusals must never flip the server transport capability unavailable.
    KilnStr msg{};
    uint32_t enabled = 0;
    CHECK(availability(&msg, &enabled) == KILN_OK && enabled && cap_report.state == KILN_CAP_AVAILABLE);
}

void second_player() {
    // A valid first slot must never stand in for the second player's map.
    constexpr uint32_t other = Handle + 1;
    records[1] = record;
    put(records[1].data(), 0, other);
    put(save.data(), 16, &slot);
    hook<game_start>()(save.data(), other);
    slot.state = 2;
    slot.wire = {upload.data(), upload.size(), replySize};
    Result result{};
    CHECK(!hook<game_parse>()(&result, &slot)->error);
    local_quest[0] = 11;
    replication[KnowledgeStride + PlayerReady] = 1;
    const auto before = replication;
    hook<game_knowledge>()(replication.data(), knowledge.data(), other);
    CHECK(full_maps == 2 && local_quest[1] == 88 && replication == before);
    blocks[BlockStride + BlockValid] = 1;
    hook<game_knowledge>()(replication.data(), knowledge.data(), other);
    CHECK(full_maps == 3 && local_quest[0] == 11 && local_quest[1] == 99 && replication == before);
    // Preserve the game's own later full requests.
    replication[KnowledgeStride + PlayerFull] = 1;
    hook<game_knowledge>()(replication.data(), knowledge.data(), other);
    CHECK(full_maps == 4 && replication == before);
}

// 27410843 was qualified but had no parser result, so every join on that server was refused. Drive the real handlers
// on each qualified build: a saved character joins, and creator choices are refused before and after the swap.
void every_build() {
    for (const auto& qualified_build : builds) {
        build = &qualified_build;
        initialize(&host, 1, true);
        KilnStr message{};
        uint32_t enabled = 0;
        // Each new build starts a new transport. Its predecessor's hooks have been revoked.
        CHECK(availability(&message, &enabled) == KILN_OK && !enabled);
        CHECK(enable(dispatch) == KILN_OK);
        CHECK(availability(&message, &enabled) == KILN_OK && enabled);
        swaps = 0;
        join(true);
        CHECK(swaps == 1 && last_log.find("private echo bound") != std::string::npos);
        creator = true; join(false); creator = false;
        CHECK(swaps == 1 && last_log.find("creator-only") != std::string::npos);
        second_creator = true; join(false); second_creator = false;
        CHECK(swaps == 2 && last_log.find("server-held") != std::string::npos);
    }
}

void wire() {
    for (const auto& [sha, expected] : builds) {
        const auto format = upload_result(sha);
        CHECK(format == expected);
        Result saved{}, created{};
        saved.entity_flag = format == UploadResult::HasEntity;
        created.entity_flag = !saved.entity_flag;
        CHECK(saved_entity(saved, format) && !saved_entity(created, format));
        saved.error = 9;
        CHECK(!saved_entity(saved, format));
        created.entity_flag = 2;
        CHECK(!saved_entity(created, format));
        // Only the whole SHA-256 names a build.
        std::string near = sha;
        near.back() = near.back() == '0' ? '1' : '0';
        CHECK(upload_result(near) == UploadResult::Unknown);
        CHECK(upload_result(std::string_view(sha).substr(0, 63)) == UploadResult::Unknown);
        CHECK(upload_result(std::string(sha) + "0") == UploadResult::Unknown);
    }
    CHECK(upload_result("") == UploadResult::Unknown && upload_result(sha_unknown) == UploadResult::Unknown);
    CHECK(upload_result("8FBC801BCBE6645CF0A37F8F98A7D9352E475506BB7118640F55E9037814A427") == UploadResult::Unknown);
    Result saved{};
    saved.entity_flag = 2;
    CHECK(!saved_entity(saved, UploadResult::HasEntity));
    saved.entity_flag = 1;
    CHECK(!saved_entity(saved, UploadResult::Unknown) && !saved_entity(Result{}, UploadResult::Unknown));
    // Malformed S2BH headers and canonical wire frames must refuse cleanly.
    CHECK(header(original) && header(held));
    for (size_t pos : {0u, 4u, 8u, 10u}) {
        Bytes bad_hdr = held;
        bad_hdr[pos] ^= 1;
        CHECK(!header(bad_hdr));
    }
    {
        Bytes bad_comp = held;
        bad_comp[9] = 2;
        CHECK(!header(bad_comp));
        Bytes compressed_body = replacement;
        compressed_body[6 + 9] = 1;
        CHECK(!canonical(compressed_body));
        Bytes creator_body = replacement;
        creator_body[0] = 1;
        CHECK(!canonical(creator_body));
        Bytes nonzero_pad = replacement;
        nonzero_pad[1] = 1;
        CHECK(!canonical(nonzero_pad));
    }
    CHECK(canonical(replacement));
    for (size_t i = 0; i < replacement.size(); ++i) CHECK(!canonical(View(replacement).first(i)));
    Bytes bad = replacement;
    bad.push_back(0);
    CHECK(!canonical(bad));
    bad = replacement;
    bad.back() = 1;
    CHECK(!canonical(bad));
    auto sample = Snapshot{original, ids, values};
    CHECK(sample.upload(nullptr).empty());
    auto body = sample.upload(decode);
    CHECK(canonical(body));
    body[20] = 0xff;
    CHECK(sample.entity == original);
    sample.entity.back() = 1;
    sample.entity[14] = 'x';
    CHECK(sample.upload(decode).empty());
    Replication malformed{};
    malformed.entity = {original.data(), original.size(), original.size()};
    malformed.ids = {ids.data(), 2, 1};
    malformed.values = {values.data(), 2, 2};
    CHECK(!sample.copy(malformed));
    malformed.ids = {ids.data(), 1, 2};
    CHECK(!sample.copy(malformed));
    malformed.ids = {ids.data(), MaxEntries + 1, MaxEntries + 1};
    malformed.values = malformed.ids;
    CHECK(!sample.copy(malformed));
}
} // namespace

int main() {
    std::setbuf(stdout, nullptr);
    setup();
    wire();
    gates();
    login_before_upload();
    lifecycle();
    second_player();
    every_build();
    std::printf("PASS dedicated character transport (%d checks)\n", checks);
}
