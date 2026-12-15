// SPDX-License-Identifier: MIT
// gate: binder playerState (the server's character upload, spawn, knowledge replication and reply)
// gate: raw-function The original parser must run twice on the same slot. The worker writer and send path must fail closed even if managed code is unavailable. A normal observe/replace chain cannot make those guarantees.
#include "server_transport.h"
#include "server_wire.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_players.h"

#include <cstdio>
#include <memory>
#include <mutex>
#include <utility>

namespace server_characters {
namespace {
const KilnApi* api;
KilnOwner owner;
const KilnPlayersApi* players;
std::mutex startup;
std::atomic<KilnCharacterDispatch> active{};
std::atomic<const char*> unavailable{"Server character transport has not started."};

struct Layout {
    size_t slots, stride, count, name, account, character, is_new, spawn, state, flags, world;
    size_t knowledge_stride, knowledge_base, knowledge_ready, knowledge_full;
    size_t single, blocks, block_stride, block_valid;
} layout{};
struct Targets {
    uintptr_t start, parse, publish, write, send, spawn, scene, transform, decode, knowledge;
} targets{};
kiln::RawHook start_hook, parse_hook, publish_hook, write_hook, send_hook, spawn_hook, knowledge_hook;
Decoder decoder;
UploadResult result_format;
using SessionPtr = std::shared_ptr<Session>;
struct Binding {
    std::atomic<SessionPtr> session;
    std::atomic<SessionPtr> plan; // login response only, never eligible for capture or echo
    std::atomic<uint32_t> waiting{0};
    std::atomic<const Replication*> expected{nullptr};

    bool accepts(const Replication& r) const {
        return r.handle && waiting.load() == r.handle && expected.load() == &r && r.state == 2;
    }
};
std::array<Binding, KILN_PLAYERS_MAX_SLOTS> bindings;

KilnStr str(const char* text) { return {text, std::strlen(text)}; }

void report(int level, uint32_t handle, const char* message) {
    char buf[384];
    std::snprintf(buf, sizeof buf, "server-characters: handle 0x%x: %s", handle, message);
    api->log(owner, level, str(buf));
}

bool address(const char* key, uintptr_t& address) {
    return api->symbol(str(key), &address) == KILN_OK && address;
}

bool field(const char* name, size_t& dst) {
    int64_t n = 0;
    if (api->constant(str(name), &n) != KILN_OK || n < 0) return false;
    dst = static_cast<size_t>(n);
    return true;
}

bool matches(const char* name, size_t offset) {
    size_t value = 0;
    return field(name, value) && value == offset;
}

std::string_view bounded(const char* text, size_t max_len) {
    const auto* end = static_cast<const char*>(std::memchr(text, '\0', max_len));
    return {text, end ? static_cast<size_t>(end - text) : max_len};
}

const KilnCapsApi* caps_api() {
    if (!api || !api->service) return nullptr;
    return static_cast<const KilnCapsApi*>(api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
}

void report_capability(uint32_t state, uint32_t reason, const char* text) {
    const auto* caps = caps_api();
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report) return;
    caps->report(owner, str("characters.server"), state, reason, text ? str(text) : KilnStr{});
}

uint32_t inherited_reason(const char* name, uint32_t fallback) {
    const auto* caps = caps_api();
    if (!caps || caps->header.size < offsetof(KilnCapsApi, find) + sizeof(caps->find) || !caps->find) return fallback;
    KilnCapRow row{};
    row.size = sizeof row;
    if (caps->find(str(name), &row) == KILN_OK && row.state == KILN_CAP_UNAVAILABLE &&
        row.reason != KILN_CAP_REASON_NONE && row.reason != KILN_CAP_REASON_UNKNOWN)
        return row.reason;
    return fallback;
}

void revoke_hooks() {
    send_hook.revoke();
    write_hook.revoke();
    publish_hook.revoke();
    start_hook.revoke();
    spawn_hook.revoke();
    knowledge_hook.revoke();
    parse_hook.revoke();
}

const char* qualify(bool identities, bool simulated, uint32_t& reason) {
    KilnBuildInfo build{};
    build.size = sizeof build;
    if (!api || !api->build_info || !api->feature || !api->constant || !api->symbol || api->build_info(&build) != KILN_OK) {
        reason = KILN_CAP_REASON_FAULTED;
        return "Cannot identify the dedicated server build.";
    }
    const bool feature = api->feature(str("characters.server"));
    const bool qualified = api->feature(str("qualified/characters.server"));
    if (auto why = refusal(build, identities, feature, qualified)) {
        if (build.side != KILN_SIDE_SERVER) reason = KILN_CAP_REASON_WRONG_SIDE;
        else if (!build.verified || !build.hooks_enabled) reason = KILN_CAP_REASON_POLICY;
        else if (!identities) {
            if (simulated) reason = KILN_CAP_REASON_POLICY;
            else {
                reason = inherited_reason("characters.id", KILN_CAP_REASON_UNKNOWN);
                if (reason == KILN_CAP_REASON_UNKNOWN) reason = inherited_reason("tick", KILN_CAP_REASON_SYMBOL_MISSING);
            }
        } else if (!feature) reason = inherited_reason("characters.server", KILN_CAP_REASON_SYMBOL_MISSING);
        else reason = KILN_CAP_REASON_POLICY;
        return why;
    }
    result_format = upload_result(bounded(build.exe_sha256, sizeof build.exe_sha256));
    if (result_format == UploadResult::Unknown) {
        reason = KILN_CAP_REASON_POLICY;
        return "Unknown character parser result format on this server build.";
    }
    if (!field("labbot/save2.slots", layout.slots) || !field("players/rec.stride", layout.stride) ||
        !field("players/rec.count", layout.count) || !field("players/rec.name", layout.name) ||
        !field("players/rec.account", layout.account) || !field("characters/rec.character", layout.character) ||
        !field("characters/rec.is_new", layout.is_new) || !field("characters/rec.spawn", layout.spawn) ||
        !field("characters/gs.state", layout.state) || !field("characters/state.flags", layout.flags) ||
        !field("characters/gs.world", layout.world) || !layout.count || layout.count > bindings.size() ||
        layout.name + sizeof(KilnStr) > layout.stride || layout.account + 8 > layout.stride ||
        layout.character + 36 > layout.stride || layout.is_new >= layout.stride || layout.spawn + 4 > layout.stride ||
        !matches("labbot/save.handle", offsetof(Replication, handle)) ||
        !matches("labbot/save.state", offsetof(Replication, state)) ||
        !matches("labbot/save.version", offsetof(Replication, version)) ||
        !matches("labbot/save.final", offsetof(Replication, final_sent)) ||
        !matches("labbot/save.upload", offsetof(Replication, wire))) {
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        return "The server character save or player record layout does not match this build.";
    }
    if (!field("characters/knowledge.stride", layout.knowledge_stride) ||
        !field("characters/knowledge.base", layout.knowledge_base) ||
        !field("characters/knowledge.ready", layout.knowledge_ready) ||
        !field("characters/knowledge.full", layout.knowledge_full) ||
        !field("players/know.single", layout.single) || !field("players/know.blocks", layout.blocks) ||
        !field("players/know.block_stride", layout.block_stride) || !field("players/know.block_valid", layout.block_valid) ||
        layout.knowledge_base >= layout.knowledge_stride || layout.knowledge_ready >= layout.knowledge_full ||
        layout.knowledge_full >= layout.knowledge_stride - layout.knowledge_base || layout.block_valid >= layout.block_stride) {
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        return "The player knowledge replication layout does not match this build.";
    }
    if (!address("characters/StartUpload", targets.start) || !address("characters/ParseUpload", targets.parse) ||
        !address("saves/PublishCharacters", targets.publish) || !address("characters/WriteReply", targets.write) ||
        !address("characters/SendReply", targets.send) || !address("characters/SelectSpawn", targets.spawn) ||
        !address("characters/SpawnScene", targets.scene) || !address("characters/SpawnTransform", targets.transform) ||
        !address("characters/PlanKnowledge", targets.knowledge) || !address("characters/DecodeEntity", targets.decode)) {
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        return "Missing a required server character symbol.";
    }
    decoder = reinterpret_cast<Decoder>(targets.decode);
    reason = KILN_CAP_REASON_NONE;
    return nullptr;
}

template <typename T> T read(const uint8_t* base, size_t offset = 0) {
    T value;
    std::memcpy(&value, base + offset, sizeof value);
    return value;
}

size_t index(uint32_t handle) { return handle & (KILN_PLAYERS_MAX_SLOTS - 1); }

SessionPtr binding(const Replication& r) {
    auto session = bindings[index(r.handle)].session.load();
    return session && session->owns(r) ? session : nullptr;
}

void start(uint8_t* save, uint32_t handle) {
    if (active.load()) {
        auto& b = bindings[index(handle)];
        b.session.store(nullptr); // also retires an interrupted connection with no final ack
        b.plan.store(nullptr);
        b.expected.store(read<Replication*>(save, layout.slots + index(handle) * sizeof(void*)));
        b.waiting.store(handle);
        report(KILN_LOG_INFO, handle, "login started, awaiting character upload.");
    }
    start_hook.call<void>(save, handle);
}

const char* identity(Session& s, KilnStr& name, char (&storage)[KILN_PLAYERS_NAME_MAX]) {
    KilnPlayersStatus status{};
    status.size = sizeof status;
    const auto i = index(s.handle);
    if (!s.handle || i >= layout.count || players->status(&status) != KILN_OK || !status.records || !status.server_players)
        return "Upload refused, no live server player records.";
    const auto* record = reinterpret_cast<const uint8_t*>(status.server_players) + i * layout.stride;
    if (read<uint32_t>(record) != s.handle) return "Upload refused, the player slot changed.";
    if (read<uint8_t>(record, layout.is_new))
        return "Login record marks a new character. Save it locally once before joining this server.";
    s.account = read<uint64_t>(record, layout.account);
    std::memcpy(s.id.data(), record + layout.character, s.id.size());
    if (!s.account || s.id == decltype(s.id){}) return "Upload refused, missing account or character identity.";
    const KilnStr username = read<KilnStr>(record, layout.name);
    if (username.len && username.len < 4096 && username.ptr) {
        auto n = std::min(username.len, sizeof storage - 1);
        std::memcpy(storage, username.ptr, n);
        name = {storage, n};
    }
    return nullptr;
}

// The game parser reads this span synchronously, copying the entity and knowledge to its own allocations.
// Even on an exception the connection's receive allocation and capacity must be restored unchanged.
struct ScopedInput {
    Buffer& wire;
    Buffer prior;
    ScopedInput(Buffer& w, const Bytes& replacement) : wire(w), prior(w) {
        wire = {replacement.data(), replacement.size(), replacement.size()};
    }
    ~ScopedInput() { wire = prior; }
};

const char* swap(KilnCharacterDispatch dispatch, Result* result, Replication& r) {
    if (!saved_entity(*result, result_format))
        return "Parser reported a creator-only upload. Save the character locally once before joining this server.";
    if (!api->on_tick_thread()) return "Upload refused outside the server tick thread.";
    auto& b = bindings[index(r.handle)];
    if (!b.accepts(r)) return "Unbound or duplicate character upload refused.";
    auto s = std::make_shared<Session>();
    s->slot = reinterpret_cast<uintptr_t>(&r);
    s->handle = r.handle;
    char storage[KILN_PLAYERS_NAME_MAX]{};
    KilnStr name{};
    if (auto why = identity(*s, name, storage)) return why;
    const auto planned = b.plan.load();
    if (planned && (!planned->owns(r) || planned->account != s->account || planned->id != s->id))
        return "Upload refused, character identity changed after spawn selection.";
    if (!s->original.copy(r)) return "Unsupported character entity or knowledge span.";
    char description[128];
    std::snprintf(description, sizeof description, "original S2BH revision %u, %zu encoded bytes, %zu knowledge pairs.",
                  word(s->original.entity.data() + 10), s->original.entity.size(), s->original.ids.size() / sizeof(uint32_t));
    report(KILN_LOG_INFO, s->handle, description);
    // The plain fallback must fit even when the outer upload was compressed.
    if (s->original.reply_size() > r.wire.capacity) return "Character too large for the full private reply.";
    const auto original = s->original.upload(decoder);
    if (original.empty()) return "Unable to expand the character entity.";
    Bytes replacement(MaxBody);
    auto e = s->exchange(original, KILN_CHARACTER_SWAP);
    e.name = name;
    e.replacement = replacement.data();
    e.capacity = replacement.size();
    size_t size = dispatch(&e);
    if (!size || size > replacement.size()) return "The server profile refused this upload.";
    replacement.resize(size);
    if (!canonical(replacement)) return "Invalid server-held character. Upload refused.";
    if (!b.accepts(r) || !s->owns(r)) return "The connection changed while creating a character.";
    s->override_spawn = e.override_spawn != 0;
    s->scene = e.scene;
    if (planned && (planned->override_spawn != s->override_spawn || planned->scene != s->scene))
        return "Upload refused, profile spawn changed after the login response.";
    {
        ScopedInput input(r.wire, replacement);
        parse_hook.call<Result*>(result, &r);
    }
    if (!saved_entity(*result, result_format)) return "The game refused the server-held character.";
    if (!b.accepts(r) || !s->owns(r)) return "The connection changed while creating a character.";
    b.session.store(std::move(s));
    b.plan.store(nullptr);
    b.waiting.store(0);
    return nullptr;
}

Result* parse(Result* result, Replication* r) {
    auto dispatch = active.load();
    if (!dispatch) return parse_hook.call<Result*>(result, r);
    auto handle = r->handle;
    auto& b = bindings[index(handle)];
    // Parsing writes directly into R. Reject late or duplicate calls before overwriting a live slot.
    if (!b.accepts(*r)) {
        result->refuse();
        report(KILN_LOG_ERROR, handle, "Unbound or duplicate character upload refused.");
        return result;
    }
    report(KILN_LOG_INFO, handle, "complete upload received, parsing before server character swap.");
    auto* parsed = parse_hook.call<Result*>(result, r);
    const char* why = "The game rejected the character upload.";
    if (!parsed->error) {
        try {
            why = swap(dispatch, parsed, *r);
            if (!why) {
                report(KILN_LOG_INFO, r->handle, "server character loaded, private echo bound.");
                return parsed;
            }
        } catch (...) {
            why = "Character upload could not be isolated. Join refused.";
        }
        parsed->refuse();
    }
    report(KILN_LOG_ERROR, handle, why);
    b.waiting.compare_exchange_strong(handle, 0);
    return parsed;
}

bool capture(KilnCharacterDispatch dispatch, const Session& s, const Replication& r) {
    if (!api->on_tick_thread()) return false;
    Snapshot real;
    if (!real.copy(r)) return false;
    const auto body = real.upload(decoder);
    if (body.empty()) return false;
    auto e = s.exchange(body, KILN_CHARACTER_SAVE);
    e.final_save = r.final_save;
    return dispatch(&e) == 1;
}

// This is the tick-side publication, after the ECS worker. A generation advances only for
// slots updated by this save. Never persist a previous generation again for an absent player.
uint8_t* publish(uint8_t* out, void* context, uint8_t* save) {
    auto dispatch = active.load();
    if (!dispatch) return publish_hook.call<uint8_t*>(out, context, save);
    std::array<uint32_t, KILN_PLAYERS_MAX_SLOTS> before{};
    std::array<SessionPtr, KILN_PLAYERS_MAX_SLOTS> sessions{};
    auto slot = [save](size_t i) { return read<Replication*>(save, layout.slots + i * sizeof(void*)); };
    try {
        for (size_t i = 0; i < layout.count; ++i) {
            auto s = bindings[i].session.load();
            if (!s) continue;
            auto* r = slot(i);
            if (!r || !s->owns(*r)) continue;
            before[i] = r->generation;
            sessions[i] = std::move(s);
        }
    } catch (...) {
        report(KILN_LOG_ERROR, 0, "Unable to enumerate server character saves.");
    }
    auto* result = publish_hook.call<uint8_t*>(out, context, save);
    for (size_t i = 0; i < layout.count; ++i) {
        const auto& s = sessions[i];
        if (!s) continue;
        try {
            auto* r = slot(i);
            if (!r || !s->owns(*r) || s != bindings[i].session.load() || before[i] == r->generation) continue;
            if (capture(dispatch, *s, *r)) {
                report(KILN_LOG_INFO, s->handle, r->final_save ? "final server character saved." : "server character saved.");
                continue;
            }
        } catch (...) {}
        report(KILN_LOG_ERROR, s->handle, "Server character save failed. Keeping the last good snapshot and the private echo.");
    }
    return result;
}

// Both worker paths call this writer, including compression fallback. It consumes the supplied
// character synchronously. No managed call on a worker, no pointer into the live character.
void write(Replication* r, void* stream, uint32_t version) {
    if (!active.load()) return write_hook.call<void>(r, stream, version);
    const auto s = binding(*r);
    if (!s || !version || version != r->version) return; // send() also blocks the unbound version
    auto original = s->original.reply(r->final_save);
    write_hook.call<void>(&original, stream, version);
    r->full = 1;
    s->echoed.store(version, std::memory_order_release);
}

// Only state 3 sends payload. Other states service the upload acknowledgement and the final
// reply timeout. The game's version, final bit and cursor drive every chunk and every retry.
void send(Replication* r, void* peer, void* channel) {
    if (active.load() && r->state == 3) {
        auto s = binding(*r);
        if (!s || !s->may_send(*r) || !r->full) {
            report(KILN_LOG_ERROR, r->handle, "Blocked a character reply without a matching private echo.");
            return;
        }
        if (r->final_sent && !read<uint32_t>(r->cursor))
            report(KILN_LOG_INFO, r->handle, "sending original character for final acknowledgement.");
    }
    send_hook.call<void>(r, peer, channel);
}

// Channel 10 has its own baseline. The client starts with its local knowledge and ordinary
// deltas cannot remove those keys. Request one full player map, even when the map is empty.
void request_knowledge(uint8_t* state, const uint8_t* registry, uint32_t handle) {
    const auto i = index(handle);
    if (i >= layout.count || !state || !registry) return;
    const auto s = bindings[i].session.load();
    if (!s || s->handle != handle || !s->knowledge_pending) return;
    // The game's full path walks the map unconditionally. Wait for both the load
    // notification and a valid per-player block, never the single-player alias.
    auto* player = state + i * layout.knowledge_stride + layout.knowledge_base;
    if (!player[layout.knowledge_ready] || registry[layout.single]) return;
    const auto* blocks = read<const uint8_t*>(registry, layout.blocks);
    if (!blocks || !blocks[i * layout.block_stride + layout.block_valid]) return;
    player[layout.knowledge_full] = 1;
    s->knowledge_pending = false;
    report(KILN_LOG_INFO, handle, "requested full player knowledge on channel 10.");
}

void plan_knowledge(uint8_t* state, void* registry, uint32_t handle) {
    if (active.load() && api->on_tick_thread()) request_knowledge(state, static_cast<const uint8_t*>(registry), handle);
    knowledge_hook.call<void>(state, registry, handle);
}

struct SpawnResult {
    uint8_t status;
    uint8_t rest[63];
};
using SpawnTransform = SpawnResult* (*)(SpawnResult*, uint8_t*, uint8_t*);
using Scene = uint32_t (*)(void*, uint32_t);

// State 1 must send a spawn position for the client to finish login and upload its save.
// Plan only the spawn here. No character bytes or server save are available until ParseUpload.
const char* plan_spawn(KilnCharacterDispatch dispatch, Binding& b, uint32_t handle, SessionPtr& s) {
    if (!api->on_tick_thread()) return "Spawn selection refused outside the server tick thread.";
    auto candidate = std::make_shared<Session>();
    candidate->slot = reinterpret_cast<uintptr_t>(b.expected.load());
    candidate->handle = handle;
    char storage[KILN_PLAYERS_NAME_MAX]{};
    KilnStr name{};
    if (auto why = identity(*candidate, name, storage)) return why;
    auto e = candidate->exchange({}, KILN_CHARACTER_PLAN_SPAWN);
    e.name = name;
    if (dispatch(&e) != 1) return "Profile spawn selection refused before upload.";
    if (b.waiting.load() != handle || candidate->slot != reinterpret_cast<uintptr_t>(b.expected.load()))
        return "The connection changed during spawn selection.";
    candidate->override_spawn = e.override_spawn != 0;
    candidate->scene = e.scene;
    b.plan.store(candidate);
    s = std::move(candidate);
    report(KILN_LOG_INFO, handle, !s->override_spawn ? "pre-upload spawn selected from known_users." :
        s->scene ? "pre-upload profile scene selected." : "pre-upload default start selected.");
    return nullptr;
}

SpawnResult* spawn(SpawnResult* out, uint8_t* record, uint8_t* server) {
    auto dispatch = active.load();
    if (!dispatch) return spawn_hook.call<SpawnResult*>(out, record, server);
    auto handle = read<uint32_t>(record);
    auto& b = bindings[index(handle)];
    auto s = b.session.load();
    if (!s && handle && b.waiting.load() == handle) {
        s = b.plan.load();
        if (!s) {
            const char* why = "Unable to plan spawn before upload.";
            try { why = plan_spawn(dispatch, b, handle, s); } catch (...) {}
            if (why) {
                report(KILN_LOG_ERROR, handle, why);
                b.waiting.compare_exchange_strong(handle, 0);
                *out = {};
                out->status = 31;
                return out;
            }
        }
    }
    if (!s || s->handle != handle) {
        *out = {};
        out->status = 31;
        return out;
    }
    if (!s->override_spawn) return spawn_hook.call<SpawnResult*>(out, record, server);
    // Preserve isNewCharacter for all other readers, in particular the entity loader. Only
    // SelectSpawn should take the new-character branch, bypassing the previous known_users entry.
    if (!s->scene) {
        struct Restore {
            uint8_t& value;
            uint8_t old;
            ~Restore() { value = old; }
        } restore{record[layout.is_new], record[layout.is_new]};
        record[layout.is_new] = 1;
        return spawn_hook.call<SpawnResult*>(out, record, server);
    }
    // A supplied scene bypasses SelectSpawn. Respect the readiness test in its prologue.
    const auto* state = read<const uint8_t*>(server, layout.state);
    auto* world = read<void*>(server, layout.world);
    if (!state || !(state[layout.flags] & 2) || !world) {
        *out = {};
        out->status = 1;
        return out;
    }
    const auto entity = reinterpret_cast<Scene>(targets.scene)(world, s->scene);
    if (!entity) {
        *out = {};
        out->status = 31;
        report(KILN_LOG_ERROR, handle, "Profile spawn point is unavailable on this world.");
        return out;
    }
    std::memcpy(record + layout.spawn, &entity, sizeof entity);
    std::memcpy(record + layout.character + 32, &s->scene, sizeof s->scene);
    return reinterpret_cast<SpawnTransform>(targets.transform)(out, record, server);
}
} // namespace

void initialize(const KilnApi* a, KilnOwner o, bool identities, bool simulated) {
    std::lock_guard lock(startup);
    if (active.exchange(nullptr)) {
        revoke_hooks();
        for (auto& b : bindings) {
            b.session.store(nullptr);
            b.plan.store(nullptr);
            b.waiting.store(0);
            b.expected.store(nullptr);
        }
    }
    api = a;
    owner = o;
    players = nullptr;
    uint32_t reason = KILN_CAP_REASON_NONE;
    const char* why = qualify(identities, simulated, reason);
    unavailable.store(why);
    report_capability(why ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE,
                      why ? reason : static_cast<uint32_t>(KILN_CAP_REASON_NONE), why);
}

KilnResult KILN_CALL availability(KilnStr* reason, uint32_t* enabled) {
    if (!reason || !enabled) return KILN_ERR_INVALID_ARGUMENT;
    const char* why = unavailable.load();
    *reason = why ? str(why) : KilnStr{};
    *enabled = active.load() != nullptr;
    return why ? KILN_ERR_UNAVAILABLE : KILN_OK;
}

KilnResult KILN_CALL enable(KilnCharacterDispatch dispatch) {
    if (!dispatch) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(startup);
    if (unavailable.load()) return KILN_ERR_UNAVAILABLE;
    if (auto existing = active.load()) return dispatch == existing ? KILN_OK : KILN_ERR_UNAVAILABLE;
    players = static_cast<const KilnPlayersApi*>(api->service(str(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    if (!players || players->header.size < sizeof(KilnPlayersApi) || !players->status) {
        const char* why = "Server characters require the matching kiln.players service.";
        unavailable.store(why);
        report_capability(KILN_CAP_UNAVAILABLE,
                          players ? KILN_CAP_REASON_SERVICE_OLDER : KILN_CAP_REASON_SERVICE_MISSING, why);
        return KILN_ERR_UNAVAILABLE;
    }
    if (!kiln::hooks_v2(api)) {
        const bool older = api && api->service && api->service(str(KILN_HOOKS_SERVICE), 1) != nullptr;
        const char* why = "Server characters require the kiln.hooks v2 service.";
        unavailable.store(why);
        report_capability(KILN_CAP_UNAVAILABLE,
                          older ? KILN_CAP_REASON_SERVICE_OLDER : KILN_CAP_REASON_SERVICE_MISSING, why);
        return KILN_ERR_UNAVAILABLE;
    }
    struct Link {
        kiln::RawHook& hook;
        uintptr_t target;
        void* handler;
        const char* name;
    };
    Link links[] = {
        {send_hook, targets.send, reinterpret_cast<void*>(&send), "characters/SendReply"},
        {write_hook, targets.write, reinterpret_cast<void*>(&write), "characters/WriteReply"},
        {publish_hook, targets.publish, reinterpret_cast<void*>(&publish), "saves/PublishCharacters"},
        {start_hook, targets.start, reinterpret_cast<void*>(&start), "characters/StartUpload"},
        {spawn_hook, targets.spawn, reinterpret_cast<void*>(&spawn), "characters/SelectSpawn"},
        {knowledge_hook, targets.knowledge, reinterpret_cast<void*>(&plan_knowledge), "characters/PlanKnowledge"},
        {parse_hook, targets.parse, reinterpret_cast<void*>(&parse), "characters/ParseUpload"},
    };
    for (auto& link : links) {
        if (!link.hook.install(api, owner, link.target, link.handler, link.name)) {
            report(KILN_LOG_ERROR, 0, link.name);
            revoke_hooks();
            const char* why = "Cannot install the complete server character transport. Check kiln.log for the failed hook.";
            unavailable.store(why);
            report_capability(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
            return KILN_ERR_UNAVAILABLE;
        }
    }
    active.store(dispatch);
    report_capability(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, nullptr);
    return KILN_OK;
}
} // namespace server_characters
