// SPDX-License-Identifier: MIT
// gate: binder vfx (VFX plays: per-call actions with their owner, stop_owner on revoke, D4; the client Gate's local-play kind is G15's)
// kiln.vfx: the queue. Requests from any thread become a handle in PENDING. The game is only called from core_update, which
// runs inside the game's own FxController update: the code that makes the game's VFX calls, with its access rights. Nothing
// in the VFX path takes a lock, so a call from anywhere else could corrupt its free lists (docs/re/vfx.md 4.1).
//
// An entry's life: PENDING -> (Kiln's check) -> FxPlayAt or FxPlayAttached -> PLAYING -> STOPPED, or FAILED if it never started.
// Each update asks the FxController whether it still holds each live handle, applies stop and parameter requests, and ends an
// attached effect whose entity is gone (the game leaves that to its own owner of the handle, here Kiln). In a hosting player's game a
// play on an entity that only the server's world has yet stays PENDING for a moment (kHostCopyMs, since 1.0).
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <iterator>
#include <limits>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "core.h"
#include "shaders/kiln_vfx_params.h"

namespace kvx {

namespace {

// Effects held at once, pending or playing. What one costs here: about 1 KB, and while it plays one lookup in the game's table each
// update. Footprints and blood add up to thousands; the number bounds a mod that plays without ever stopping. The game has its own
// pool for effects and sounds, which can fill first: such a play ends as StartFailed. (1,024 before 0.2.0-dev.33.37.)
constexpr uint32_t kMaxLive = 16384;
constexpr uint32_t kMaxStartsPerUpdate = 64;
constexpr uint64_t kPendingTimeoutMs = 10000;
// A hosting player's own server world has a new entity (an open wing) a few steps before their game's world gets its copy. A play on it
// waits this long for the copy: far more than the steps it takes, and short enough that no loop starts long after the mod asked for it.
constexpr uint64_t kHostCopyMs = 1000;
constexpr uint64_t kKeepFinishedMs = 60000;
constexpr uint64_t kNoInstanceMs = 5000;
constexpr int64_t kOneShotMinNs = 1'000'000'000;
constexpr int64_t kOneShotMaxNs = 60'000'000'000;  // the game's own one-shot wrappers cap at 60 s (0x2a0b10, 0x2a0b80)
constexpr uint32_t kFloatType = 0x90b5085du;       // DsTypeId of a float parameter (radius, duration, speed; [data])
constexpr int64_t kAgeEveryNs = 250'000'000;        // how often a decal effect's `age` is sent, about
constexpr float kDefaultVerifyRadius = 10.f;
constexpr size_t kMaxParams = 16, kMaxParamBytes = 16;
constexpr int kLogFirst = 40;  // info lines for the first N plays, ends, failures; then debug
constexpr size_t kMaxRefusalLines = 256;
constexpr size_t kMaxPreloads = datastore::kIndices;  // VFX waiting for the VFX system (core_preload): as many as its table has places

struct ParamOp {
    uint32_t hash, type;
    uint8_t size;
    uint8_t data[kMaxParamBytes];
};

struct Entry {
    KilnVfx id = 0;
    KilnOwner owner = 0;
    uint32_t flags = 0;
    uint32_t state = KILN_VFX_PENDING;
    uint32_t reason = KILN_VFX_END_NONE;
    uint32_t info_flags = 0;
    uint8_t guid[16] = {};
    KilnVec3 position{};
    float rotation[4] = {0, 0, 0, 1};
    float scale = 1.f;
    KilnEntity entity = 0;
    uint8_t slot = 0;
    float local[3] = {}, world[3] = {};
    float orot[4] = {0, 0, 0, 1};
    float verify_radius = kDefaultVerifyRadius;
    int64_t lifetime_ns = 0;  // 0 until start() settles the one-shot's length
    KilnVfxPlay given{};      // the play as the caller gave it, move's rotation over its own: info()'s tail (since 1.0)
    void* fxc = nullptr;
    uint32_t fx = 0;
    uint32_t instance = 0;
    uint32_t thread = 0;
    uint64_t queued_ms = 0, started_ms = 0, ended_ms = 0;
    uint64_t host_copy_ms = 0;  // since when it waits for a host's copy of its entity (kHostCopyMs); 0: it never did
    bool stop_req = false, stop_immediate = false;
    bool move_req = false;  // a move (core_move) waits for the next update with an instance
    bool moved = false;     // moved since its start: a new instance of the entry gets the moved transform too
    bool had_instance = false;  // an instance existed since the start: a fresh one after it is a new instance, not the first
    std::vector<ParamOp> params;  // the queue for the game: sent at the next update with an instance, then cleared
    // Kiln's copy of the 64-byte parameter block the effect plays with (get_param, get_block; since 0.2.0-dev.33.28). Only Kiln writes the block
    // of an instance it played after the start (docs/re/vfx.md 2.6), so the copy is exact: start() sets it to the block it passes, or
    // to the VFX's defaults when it passes none (what VfxCreateInstance copies), and each later value the VFX takes goes into it.
    VfxParamLayout layout;     // read at every start
    bool block_known = false;  // the layout was read: block holds what the effect plays with
    uint32_t block[16] = {};
    // A decal effect (1.0): the game is given no end time, because past the cull distance it destroys an instance that has one and only
    // parks one that has none. Kiln ends it, at end_game_ns of game time (0: no end of Kiln's).
    bool decal = false;
    int64_t end_game_ns = 0;
    // The play parameter `age`, the seconds into its life an effect of kiln-vfxcook's is: what it started with, when it started (game
    // time), and when a decal effect's is sent next.
    bool has_age = false;
    float start_age = 0.f;
    int64_t started_game_ns = 0, next_age_ns = 0;
    // The values the VFX took after its start, the last one per name, in the order they were last set. A new instance of the entry
    // starts from the start block, so it gets these again. At most one per slot of the layout.
    std::vector<ParamOp> later;
};

std::mutex g_mu;  // everything below
std::map<KilnVfx, Entry> g_entries;  // by id: requests start in call order
std::set<std::string> g_preload_done;
std::vector<std::string> g_preload_queue;    // in the order asked: the first ones get the room there is
std::set<std::string> g_preload_waiting;     // the same VFX, to find one
bool g_queue_full_said = false;
// What preloads hold in the effects' data store (data_store.h), and what did not fit it: counts of the session, as the references
// are never given back. g_held_indices: the held VFX's places in the system's table, for the watch.
uint32_t g_held = 0, g_later = 0;
uint64_t g_held_bytes = 0;
bool g_held_unsaid = false;
std::vector<uint32_t> g_held_indices;
datastore::Watch g_watch;
uint64_t g_watch_ms = 0;
KilnVfx g_next = 1;
uint32_t g_live = 0;
std::set<KilnOwner> g_live_warned, g_age_warned;
uint64_t g_played = 0, g_failed = 0, g_moves = 0, g_resent = 0;
int g_logged_plays = 0, g_logged_ends = 0, g_logged_fails = 0, g_logged_drops = 0;
uint64_t g_last_sweep = 0;
int64_t g_game_now = 0;  // the game time of the last update
bool g_said_no_game = false;

std::atomic<Game*> g_game{nullptr};
std::atomic<void*> g_fxc{nullptr};
std::atomic<uint32_t> g_thread{0};
std::atomic<uint64_t> g_updates{0};
std::atomic<bool> g_system_said{false};
std::atomic<bool> g_no_hold_said{false};
std::atomic<void (*)(void*)> g_build_update{nullptr};
std::atomic<bool (*)(const uint8_t*)> g_build_refuses{nullptr};
std::atomic<int64_t (*)(const uint8_t*, float)> g_build_one_shot{nullptr};
std::atomic<bool (*)(const uint8_t*)> g_build_has_decals{nullptr};
std::atomic<std::string (*)(const uint8_t*)> g_build_name{nullptr};
std::atomic<uint64_t> g_refused{0};

// Vfx.Usage's snapshot: what the last update read, with the peaks of the world Kiln keeps itself. g_usage_ms 0: none.
std::mutex g_usage_mu;
KilnVfxUsage g_usage{};
uint64_t g_usage_ms = 0;
constexpr uint32_t kUnreadSaid = 600;
uint32_t g_unread = 0;  // consecutive misses, capped at kUnreadSaid once this world has warned
constexpr uint64_t kUsageStaleMs = 2000;

}  // namespace

bool pool_use(const PoolRead& r, PoolUse* out) {
    constexpr uint64_t kMost = 1u << 20;
    if (!r.chunks || r.chunks > kMost || !r.chunk || r.chunk > kMost || r.chunks * r.chunk > kMost || r.live > r.chunks * r.chunk ||
        !r.inst_cap || r.inst_cap > kMost || r.inst > r.inst_cap || !r.sim_cap || r.sim_cap > r.inst_cap || r.sim > r.sim_cap)
        return false;
    out->effects = static_cast<uint32_t>(r.live);
    out->effects_max = static_cast<uint32_t>(r.chunks * r.chunk);
    out->instances = r.inst;
    out->instances_max = static_cast<uint32_t>(r.inst_cap);
    out->simulating = r.sim;
    out->simulating_max = static_cast<uint32_t>(r.sim_cap);
    return true;
}

namespace {
void* sample_usage(Game& game, void* fxc) {
    // A world end must clear the controller and its sample together, even when the next world reuses the address.
    std::lock_guard lk(g_usage_mu);
    void* prev = g_fxc.exchange(fxc, std::memory_order_acq_rel);
    if (prev != fxc) {
        g_usage = KilnVfxUsage{};
        g_unread = 0;
    }
    PoolUse u;
    const bool read = game.usage(fxc, &u, g_unread == kUnreadSaid - 1);
    if (g_unread < kUnreadSaid) g_unread = read ? 0 : g_unread + 1;
    if (!read) {
        g_usage_ms = 0;
        return prev;
    }
    g_usage.effects = u.effects, g_usage.effects_max = u.effects_max;
    g_usage.effects_peak = std::max(g_usage.effects_peak, u.effects);
    g_usage.instances = u.instances, g_usage.instances_max = u.instances_max;
    g_usage.instances_peak = std::max(g_usage.instances_peak, u.instances);
    g_usage.simulating = u.simulating, g_usage.simulating_max = u.simulating_max;
    g_usage.simulating_peak = std::max(g_usage.simulating_peak, u.simulating);
    g_usage_ms = std::max<uint64_t>(now_ms(), 1);
    return prev;
}

std::mutex g_refusal_mu;
std::set<std::string> g_refusals;

bool final_state(uint32_t s) { return s == KILN_VFX_STOPPED || s == KILN_VFX_FAILED; }

const char* reason_text(uint32_t r) {
    switch (r) {
        case KILN_VFX_END_FINISHED: return "finished";
        case KILN_VFX_END_STOPPED: return "stopped";
        case KILN_VFX_END_ENTITY_GONE: return "the entity is gone";
        case KILN_VFX_END_UNKNOWN_VFX: return "unknown VFX";
        case KILN_VFX_END_START_FAILED: return "the FxController returned no handle (pool full)";
        case KILN_VFX_END_TIMEOUT: return "timed out (no FxController update: no client world, or the VFX system not ready)";
        case KILN_VFX_END_WORLD_ENDED: return "the client world ended";
        case KILN_VFX_END_FAULT: return "a game call faulted";
        case KILN_VFX_END_REFUSED: return "a test flag on a GUID the game knows";
        case KILN_VFX_END_NO_INSTANCE: return "no instance after 5 s (this body has no such slot, or the instance pool is full)";
        default: return "-";
    }
}
const char* state_text(uint32_t s) {
    switch (s) {
        case KILN_VFX_PENDING: return "pending";
        case KILN_VFX_PLAYING: return "playing";
        case KILN_VFX_STOPPED: return "stopped";
        case KILN_VFX_FAILED: return "failed";
        default: return "none";
    }
}

void finish(Entry& e, uint32_t state, uint32_t reason) {
    if (final_state(e.state)) return;
    e.state = state;
    e.reason = reason;
    e.ended_ms = now_ms();
    e.params.clear();
    e.later.clear();
    if (g_live) --g_live;
    if (state == KILN_VFX_FAILED) ++g_failed;
    const bool fail = state == KILN_VFX_FAILED;
    // a play that only starts on its entity (KILN_VFX_VERIFY without a position) is Kiln's own, tried again until the entity is here
    const bool again = fail && reason == KILN_VFX_END_ENTITY_GONE && (e.flags & (KILN_VFX_VERIFY | KILN_VFX_AT)) == KILN_VFX_VERIFY;
    const bool info = !again && (fail ? g_logged_fails++ < kLogFirst : g_logged_ends++ < kLogFirst);
    char g[40];
    guid_text(e.guid, g);
    if (reason == KILN_VFX_END_UNKNOWN_VFX) {
        vlog(info ? KILN_LOG_WARN : KILN_LOG_DEBUG, "vfx: #%u unknown VFX %s ignored", e.id, g);
        return;
    }
    vlog(info ? (fail ? KILN_LOG_WARN : KILN_LOG_INFO) : KILN_LOG_DEBUG, "vfx: #%u %s %s: %s", e.id, g, fail ? "FAILED" : "ended",
         reason_text(reason));
}

void normalize(float q[4]) {
    const float n = std::sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
    if (!(n > 1e-6f) || !std::isfinite(n)) {
        q[0] = q[1] = q[2] = 0.f;
        q[3] = 1.f;
        return;
    }
    for (int i = 0; i < 4; ++i) q[i] /= n;
}

// An entry played at a position, as the game's WorldTransform: its position, rotation and uniform scale.
WorldTransform transform_of(const Entry& e) {
    WorldTransform t{};
    t.pos[0] = m_to_fixed(e.position.x);
    t.pos[1] = m_to_fixed(e.position.y);
    t.pos[2] = m_to_fixed(e.position.z);
    std::memcpy(t.rot, e.rotation, sizeof t.rot);
    t.scale[0] = t.scale[1] = t.scale[2] = e.scale;
    return t;
}

double dist(const KilnVec3& a, const KilnVec3& b) {
    const double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
    return std::sqrt(dx * dx + dy * dy + dz * dz);
}

// `speed`: the play's speed at the start (kiln_speed). A later Vfx.Set does not move the end.
FxTiming timing_of(Game& game, void* fxc, Entry& e, float speed) {
    FxTiming d{};
    if (e.lifetime_ns < 0) return d;  // until stop
    if (e.lifetime_ns == 0) {
        const auto built = g_build_one_shot.load(std::memory_order_acquire);
        e.lifetime_ns = built ? built(e.guid, speed) : 0;
        if (e.lifetime_ns <= 0) {
            VfxLengths v;
            e.lifetime_ns = game.vfx_lengths(fxc, e.guid, &v) ? one_shot_ns(v) : kOneShotFallbackNs;
        }
    }
    d.ns = e.lifetime_ns;
    d.has = 1;
    return d;
}

// The values the VFX describes go into the block it starts with, over its defaults, and leave the entry; the rest wait for an instance
// and VfxSetParameter, which ignores what the VFX doesn't have. Returns how many went into the block.
//
// Since 1.0 the VFX's layout is read at every start, also without parameters: Kiln's copy of the block starts here, as exactly the
// block passed, or the VFX's defaults when none is passed (VfxCreateInstance's rule). The block passed to the game is as before.
size_t start_params(Game& game, void* fxc, Entry& e, FxParams* block) {
    VfxParamLayout& l = e.layout;
    e.block_known = game.vfx_params(fxc, e.guid, &l);
    if (!e.block_known) {
        l = VfxParamLayout{};
        return 0;
    }
    std::memcpy(e.block, l.defaults, sizeof e.block);
    // A value queued before the start in a size other than the parameter's (core_set_param refuses those once the layout is known)
    // is dropped here: the game's setter would write it past the parameter. One line per start that drops any; a warning for the
    // first kLogFirst of them, then debug, so a mod that does it at every play does not flood the log.
    const size_t queued = e.params.size();
    std::erase_if(e.params, [&](const ParamOp& p) { return mis_sized(l, p.hash, p.type, p.size); });
    if (e.params.size() != queued)
        vlog(g_logged_drops++ < kLogFirst ? KILN_LOG_WARN : KILN_LOG_DEBUG,
             "vfx: %zu parameter value(s) of a size other than the VFX's parameter dropped at the start of handle %u", queued - e.params.size(), e.id);
    if (e.params.empty() || !l.count) return 0;
    std::memcpy(block->data, l.defaults, sizeof block->data);
    const size_t before = e.params.size();
    std::erase_if(e.params, [&](const ParamOp& p) { return put_start_param(l, p.hash, p.type, p.data, p.size, block); });
    const size_t taken = before - e.params.size();
    if (taken) {
        block->has = 1;
        std::memcpy(e.block, block->data, sizeof e.block);
    } else {
        *block = FxParams{};
    }
    return taken;
}

bool same_op(const ParamOp& a, uint32_t hash, uint32_t type, size_t size) { return a.hash == hash && a.type == type && a.size == size; }

// A value set after the start (core_set_param, g_mu held): into Kiln's copy when the VFX takes it, and kept for a new instance.
void note_later(Entry& e, const ParamOp& op) {
    if (!put_param(e.layout, op.hash, op.type, op.data, op.size, e.block)) return;  // the game ignores it as well
    std::erase_if(e.later, [&](const ParamOp& p) { return same_op(p, op.hash, op.type, op.size); });
    e.later.push_back(op);
}

uint32_t fnv1a(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}

const uint32_t kAgeHash = fnv1a("age"), kSpeedHash = fnv1a("speed");

// The name, type and size of Kiln's `age`, on a VFX that has it: an `age` of a game VFX is its own, and none of this.
bool is_age(const Entry& e, uint32_t hash, uint32_t type, size_t size) {
    return e.has_age && hash == kAgeHash && type == kFloatType && size == sizeof(float);
}

// Whether the block the effect started with is Kiln's and has `age`, and the value it started with, read as the modules read it
// (kPlayAge, shaders/kiln_vfx.hlsl).
bool kiln_age(const Entry& e, float* start) {
    float a = 0.f;
    if (!e.block_known || e.layout.defaults[KX_MAGIC / 4] != KX_MAGIC_VALUE || !get_param(e.layout, kAgeHash, kFloatType, &a, sizeof a, e.block))
        return false;
    if (std::isfinite(a) && a > 0.f) {
        if (a > static_cast<float>(KX_MAX_AGE) && g_age_warned.insert(e.owner).second) {
            KV_W("vfx: play age %.3g s exceeds the tested %.0f s (long ages lose float32 precision and starter GPU modules clamp at %.0f s); keeping requested value",
                 a, KX_MAX_AGE, KX_MAX_AGE);
        }
        *start = a;
    } else {
        *start = 0.f;
    }
    return true;
}

// The speed the effect starts with when the block is Kiln's, read as the modules read it (kPlayFactor, shaders/kiln_vfx.hlsl); else 1.
float kiln_speed(const Entry& e) {
    float s = 1.f;
    if (!e.block_known || e.layout.defaults[KX_MAGIC / 4] != KX_MAGIC_VALUE || !get_param(e.layout, kSpeedHash, kFloatType, &s, sizeof s, e.block))
        return 1.f;
    return std::isfinite(s) ? std::clamp(s, 0.f, static_cast<float>(KX_MAX_FACTOR)) : 1.f;
}

// The age a playing effect has at game time `now`.
float age_at(const Entry& e, int64_t now) {
    const double since = static_cast<double>(std::max<int64_t>(now - e.started_game_ns, 0)) * 1e-9;
    const double total = static_cast<double>(e.start_age) + since;
    return total > static_cast<double>(std::numeric_limits<float>::max()) ? std::numeric_limits<float>::max() : static_cast<float>(total);
}

// PENDING -> the game (update thread, g_mu held).
void start(Game& game, const Frame& f, Entry& e) {
    const bool test = (e.flags & (KILN_VFX_TEST_FX | KILN_VFX_TEST_CREATE)) != 0;
    const int known = core_build_refuses(e.guid) ? 0 : game.is_registered(f.fxc, e.guid);
    const uint64_t now = now_ms();
    if (test) {
        if (known == 1) {
            finish(e, KILN_VFX_FAILED, KILN_VFX_END_REFUSED);
            return;
        }
    } else if (known == 0) {
        finish(e, KILN_VFX_FAILED, KILN_VFX_END_UNKNOWN_VFX);
        return;
    } else if (known < 0) {  // the system is not there yet: wait
        if (now - e.queued_ms > kPendingTimeoutMs) finish(e, KILN_VFX_FAILED, KILN_VFX_END_TIMEOUT);
        return;
    }
    e.thread = thread_id();
    e.fxc = f.fxc;
    char g[40];
    guid_text(e.guid, g);

    if (e.flags & KILN_VFX_TEST_CREATE) {
        const uint32_t inst = game.create_direct(f, e.guid);
        vlog(KILN_LOG_INFO, "vfx: #%u test: RenderCreateVfx %s returned %u (0 = the guard on VfxCreateInstance caught it)", e.id, g, inst);
        finish(e, inst ? KILN_VFX_STOPPED : KILN_VFX_FAILED, inst ? KILN_VFX_END_FINISHED : KILN_VFX_END_UNKNOWN_VFX);
        return;
    }

    bool attach = (e.flags & KILN_VFX_ON) != 0;
    KilnVec3 entity_at{};
    const bool present = attach && game.entity_position(f, e.entity, &entity_at);
    // A short effect that can play at its position does so at once. The server's world is asked once for each play.
    const bool can_wait = !(e.flags & KILN_VFX_AT) || e.lifetime_ns < 0;
    if (attach && !present && can_wait && !e.host_copy_ms && game.server_has(e.entity)) {
        e.host_copy_ms = now;
        return;
    }
    if (attach && (e.flags & KILN_VFX_VERIFY)) {
        if (!present || !(dist(entity_at, e.position) <= e.verify_radius)) {
            e.info_flags |= KILN_VFX_INFO_UNMATCHED;
            if (!(e.flags & KILN_VFX_AT)) {  // a status aura has no position fallback
                finish(e, KILN_VFX_FAILED, KILN_VFX_END_ENTITY_GONE);
                return;
            }
            attach = false;
            if (!present)
                vlog(KILN_LOG_INFO, "vfx: #%u entity %u is not in the client world: playing at the given position", e.id, e.entity);
            else
                vlog(KILN_LOG_INFO, "vfx: #%u entity %u is %.1f m from the expected position (limit %.1f m): playing at the expected "
                     "position without attaching (ids differ on this client)", e.id, e.entity, dist(entity_at, e.position), e.verify_radius);
        }
    } else if (attach && !present) {
        finish(e, KILN_VFX_FAILED, KILN_VFX_END_ENTITY_GONE);
        return;
    }
    FxParams params{};
    const size_t at_start = start_params(game, f.fxc, e, &params);
    e.has_age = kiln_age(e, &e.start_age);
    const bool own_length = e.lifetime_ns == 0;  // the VFX says how long, not the caller
    FxTiming timing = timing_of(game, f.fxc, e, kiln_speed(e));
    const auto has_decals = g_build_has_decals.load(std::memory_order_acquire);
    e.decal = has_decals && has_decals(e.guid);
    if (e.decal && timing.has) {
        // what the effect has already lived comes off the VFX's own length; a length the caller gave counts from now
        const int64_t lived = own_length ? static_cast<int64_t>(static_cast<double>(e.start_age) * 1e9) : 0;
        if (lived >= timing.ns) {
            finish(e, KILN_VFX_STOPPED, KILN_VFX_END_FINISHED);
            return;
        }
        e.end_game_ns = f.now + (timing.ns - lived);
        timing = FxTiming{};  // no end time for the game
    }
    uint32_t fx = 0;
    if (attach) {
        FxAttach a{};
        a.entity = e.entity;
        a.slot = e.slot;
        std::memcpy(a.local, e.local, sizeof a.local);
        std::memcpy(a.world, e.world, sizeof a.world);
        std::memcpy(a.rot, e.orot, sizeof a.rot);
        a.follow = 1;
        fx = game.play_on(f, e.guid, a, params, timing);
        e.position = entity_at;
    } else {
        fx = game.play_at(f, e.guid, transform_of(e), params, timing);
    }
    if (!game.can_play()) {
        finish(e, KILN_VFX_FAILED, KILN_VFX_END_FAULT);
        return;
    }
    if (!fx) {
        finish(e, KILN_VFX_FAILED, KILN_VFX_END_START_FAILED);
        return;
    }
    e.fx = fx;
    e.state = KILN_VFX_PLAYING;
    e.started_ms = now_ms();
    e.started_game_ns = f.now;
    e.next_age_ns = f.now + kAgeEveryNs * (1 + e.id % 8) / 8;  // spread over the handles, so they are not all sent in one update
    ++g_played;
    if (attach) e.info_flags |= KILN_VFX_INFO_ATTACHED;
    game.lookup(f, fx, &e.instance);
    e.had_instance = e.instance != 0;
    const bool info = g_logged_plays++ < kLogFirst;
    char with[64] = "";
    if (at_start) std::snprintf(with, sizeof with, ", %zu parameter(s) in its start block", at_start);
    if (attach)
        vlog(info ? KILN_LOG_INFO : KILN_LOG_DEBUG, "vfx: #%u play %s on entity %u slot %u -> handle 0x%x, instance 0x%x, thread %u, %llu ms after the request%s",
             e.id, g, e.entity, e.slot, fx, e.instance, e.thread, static_cast<unsigned long long>(e.started_ms - e.queued_ms), with);
    else
        vlog(info ? KILN_LOG_INFO : KILN_LOG_DEBUG, "vfx: #%u play %s at %.2f,%.2f,%.2f -> handle 0x%x, instance 0x%x, thread %u, %llu ms after the request%s",
             e.id, g, e.position.x, e.position.y, e.position.z, fx, e.instance, e.thread, static_cast<unsigned long long>(e.started_ms - e.queued_ms), with);
}

// The values that wait for the game go to the entry's instance (update thread, g_mu held).
//
// A new instance after an earlier one (the FxController made the entry another) starts from the entry's start block, so the values
// the VFX took after the start are sent to it again (before, they were lost there). The queue then sends only what is not among
// them. A first instance (the start had none yet: an attachment resolved late) is no re-send: the queue still holds every value
// set since the start, as no instance took it.
void send_values(Game& game, const Frame& f, Entry& e, uint32_t instance, bool fresh) {
    if (fresh && e.had_instance && !e.later.empty()) {
        for (const auto& p : e.later) game.set_param(f, instance, p.hash, p.type, p.data, p.size);
        std::erase_if(e.params, [&](const ParamOp& q) {
            return std::any_of(e.later.begin(), e.later.end(),
                               [&](const ParamOp& p) { return same_op(p, q.hash, q.type, q.size) && std::memcmp(p.data, q.data, q.size) == 0; });
        });
        ++g_resent;
    }
    if (!e.params.empty()) {
        for (const auto& p : e.params) game.set_param(f, instance, p.hash, p.type, p.data, p.size);
        e.params.clear();
    }
}

// PLAYING (update thread, g_mu held).
//
// An entry without an instance needs the immediate stop: the FxController keeps retrying a start that hasn't produced an instance (a
// slot this body doesn't have, an empty instance pool) and ignores an end time while it does.
void update(Game& game, const Frame& f, Entry& e) {
    uint32_t instance = 0;
    const bool held = game.lookup(f, e.fx, &instance);
    if (e.stop_req) {
        // A soft stop lets the sprites live out their time: what the mod set in the same step (a size of 0, a colour) still reaches them.
        if (held && instance && !e.stop_immediate) send_values(game, f, e, instance, instance != e.instance);
        if (held) game.stop(f, e.fx, e.stop_immediate || instance == 0);
        finish(e, KILN_VFX_STOPPED, KILN_VFX_END_STOPPED);
        return;
    }
    if (!held) {
        finish(e, KILN_VFX_STOPPED, KILN_VFX_END_FINISHED);
        return;
    }
    if (e.end_game_ns && f.now >= e.end_game_ns) {  // the end the game was not given
        game.stop(f, e.fx, instance == 0);
        finish(e, KILN_VFX_STOPPED, KILN_VFX_END_FINISHED);
        return;
    }
    const bool fresh = instance != e.instance;  // the FxController made a (new) instance for the entry since the last update
    e.instance = instance;
    if (!instance && now_ms() - e.started_ms > kNoInstanceMs) {
        game.stop(f, e.fx, true);
        finish(e, KILN_VFX_STOPPED, KILN_VFX_END_NO_INSTANCE);
        return;
    }
    if (instance) send_values(game, f, e, instance, fresh);
    // A parked instance restarts its modules when the player comes near again: `age` tells them how far the effect has got, so it is
    // kept current, and a new instance gets it at once.
    if (instance && e.decal && e.has_age && (fresh || f.now >= e.next_age_ns)) {
        const float age = age_at(e, f.now);
        ParamOp op{};
        op.hash = kAgeHash;
        op.type = kFloatType;
        op.size = sizeof age;
        std::memcpy(op.data, &age, sizeof age);
        game.set_param(f, instance, op.hash, op.type, op.data, op.size);
        note_later(e, op);
        e.next_age_ns = f.now + kAgeEveryNs;
    }
    if (instance) e.had_instance = true;
    // Vfx.Move: the game's VfxSetTransform once there is an instance. The FxController starts a new instance (a retried start)
    // from the entry's own transform, which Kiln does not write, so a new instance of a moved entry is moved again.
    if (instance && (e.move_req || (e.moved && fresh)) && !(e.info_flags & KILN_VFX_INFO_ATTACHED)) {
        game.set_transform(f, instance, transform_of(e));
        e.move_req = false;
        ++g_moves;
    }
    if ((e.info_flags & KILN_VFX_INFO_ATTACHED) != 0) {
        KilnVec3 at{};
        if (!game.entity_position(f, e.entity, &at)) {
            game.stop(f, e.fx, instance == 0);
            finish(e, KILN_VFX_STOPPED, KILN_VFX_END_ENTITY_GONE);
            return;
        }
        e.position = at;
    }
}

// A play that waits for a host's copy of its entity, which is not here yet (update thread, g_mu held).
bool waits_for_copy(Game& game, const Frame& f, const Entry& e) {
    KilnVec3 at{};
    return e.host_copy_ms && now_ms() - e.host_copy_ms <= kHostCopyMs && !game.entity_position(f, e.entity, &at);
}

// Timeouts and forgetting, also when no update runs (the main menu has no FxController). g_mu held.
void sweep(uint64_t now) {
    if (now - g_last_sweep < 1000) return;
    g_last_sweep = now;
    for (auto it = g_entries.begin(); it != g_entries.end();) {
        Entry& e = it->second;
        if (e.state == KILN_VFX_PENDING && now - e.queued_ms > kPendingTimeoutMs) finish(e, KILN_VFX_FAILED, KILN_VFX_END_TIMEOUT);
        if (final_state(e.state) && now - e.ended_ms > kKeepFinishedMs)
            it = g_entries.erase(it);
        else
            ++it;
    }
}

// Signed 32.32 metres, not a game-world bound: llround(m * 2^32) must fit in int64_t.
bool move_position(const KilnVec3& v) {
    constexpr double minimum = std::numeric_limits<int32_t>::min();
    return v.x >= minimum && v.x < -minimum && v.y >= minimum && v.y < -minimum && v.z >= minimum && v.z < -minimum;
}

}  // namespace

// ---- map and guard ----

bool zero16(const uint8_t g[16]) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return false;
    return true;
}

void guid_text(const uint8_t g[16], char out[40]) {
    std::snprintf(out, 40, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5], g[4], g[7],
                  g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
}

int64_t map_slot(const MapView& m, const uint8_t guid[16]) {
    if (!m.capacity || (m.capacity & (m.capacity - 1)) || m.capacity > (1u << 24) || m.count > m.capacity || !m.count || !m.bits || !m.keys || zero16(guid)) return -1;
    uint64_t k0, k1;
    std::memcpy(&k0, guid, 8);
    std::memcpy(&k1, guid + 8, 8);
    const uint64_t mask = m.capacity - 1;
    uint64_t i = k0 & 0xffffffffu & mask;
    for (uint64_t probes = 0; probes < m.capacity; ++probes) {
        if (((m.bits[i >> 6] >> (i & 63)) & 1) == 0) return -1;
        if (m.keys[i * 2] == k0 && m.keys[i * 2 + 1] == k1) return static_cast<int64_t>(i);
        i = i + 1 < m.capacity ? i + 1 : 0;
    }
    return -1;
}

int map_find(const MapView& m, const uint8_t guid[16]) {
    if (!m.capacity || (m.capacity & (m.capacity - 1)) || m.capacity > (1u << 24) || m.count > m.capacity || !m.count || !m.bits || !m.keys) return -1;
    return map_slot(m, guid) >= 0 ? 1 : 0;
}

void read_lengths(const uint8_t* res, const ResLayout& l, VfxLengths* out) {
    static const uint32_t kDuration = fnv1a("duration"), kLifetime = fnv1a("lifetime");
    std::memcpy(&out->kill_seconds, res + l.kill, 4);
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, res + l.params, 4);
    std::memcpy(&count, res + l.params + 4, 4);
    if (!rel) return;
    const uint8_t* p = res + l.params + rel;  // BlobArray<VfxUserEffectParameterDescription 12 B>
    for (uint32_t i = 0; i < count && i < 64; ++i, p += 12) {
        uint32_t hash, type;
        std::memcpy(&hash, p, 4);
        std::memcpy(&type, p + 4, 4);
        const uint8_t start = p[8];
        if (type != kFloatType || start > 60 || (hash != kDuration && hash != kLifetime)) continue;
        float v;
        std::memcpy(&v, res + l.defaults + start, 4);
        if (std::isfinite(v)) (hash == kDuration ? out->duration : out->lifetime) = v;
    }
}

void read_params(const uint8_t* res, const ResLayout& l, VfxParamLayout* out) {
    *out = VfxParamLayout{};
    std::memcpy(out->defaults, res + l.defaults, sizeof out->defaults);
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, res + l.params, 4);
    std::memcpy(&count, res + l.params + 4, 4);
    if (!rel) return;
    const uint8_t* p = res + l.params + rel;  // BlobArray<VfxUserEffectParameterDescription 12 B>: hash, type, Range8, joint collection
    for (uint32_t i = 0; i < count && i < 64 && out->count < std::size(out->slots); ++i, p += 12) {
        VfxParamSlot s;
        std::memcpy(&s.hash, p, 4);
        std::memcpy(&s.type, p + 4, 4);
        s.start = p[8];
        s.count = p[9];
        if (s.count && s.start + s.count <= sizeof out->defaults) out->slots[out->count++] = s;
    }
}

namespace {
// The slot of that name, type and size in the layout, or null. read_params keeps only slots inside the 64-byte block.
const VfxParamSlot* slot_of(const VfxParamLayout& l, uint32_t hash, uint32_t type, size_t size) {
    for (uint32_t i = 0; i < l.count && i < std::size(l.slots); ++i) {
        const VfxParamSlot& s = l.slots[i];
        if (s.hash == hash && s.type == type && s.count == size && s.start + s.count <= sizeof l.defaults) return &s;
    }
    return nullptr;
}
}  // namespace

bool mis_sized(const VfxParamLayout& l, uint32_t hash, uint32_t type, size_t size) {
    bool named = false;
    for (uint32_t i = 0; i < l.count && i < std::size(l.slots); ++i) {
        const VfxParamSlot& s = l.slots[i];
        if (s.hash != hash || s.type != type) continue;
        if (s.count == size) return false;
        named = true;
    }
    return named;
}

bool put_param(const VfxParamLayout& l, uint32_t hash, uint32_t type, const void* data, size_t size, uint32_t block[16]) {
    const VfxParamSlot* s = slot_of(l, hash, type, size);
    if (!s) return false;
    std::memcpy(reinterpret_cast<uint8_t*>(block) + s->start, data, size);
    return true;
}

bool get_param(const VfxParamLayout& l, uint32_t hash, uint32_t type, void* out, size_t size, const uint32_t block[16]) {
    const VfxParamSlot* s = slot_of(l, hash, type, size);
    if (!s) return false;
    std::memcpy(out, reinterpret_cast<const uint8_t*>(block) + s->start, size);
    return true;
}

bool put_start_param(const VfxParamLayout& l, uint32_t hash, uint32_t type, const void* data, size_t size, FxParams* block) {
    return put_param(l, hash, type, data, size, block->data);
}

int64_t one_shot_ns(const VfxLengths& v) {
    double s = v.kill_seconds;
    double exposed = 0;
    if (v.duration > 0) exposed += v.duration;
    if (v.lifetime > 0) exposed += v.lifetime;
    if (exposed > s) s = exposed;
    if (s <= 0) return kOneShotFallbackNs;
    return std::clamp(static_cast<int64_t>(s * 1e9), kOneShotMinNs, kOneShotMaxNs);
}

bool map_valid(const MapView& m) {
    if (!m.capacity || (m.capacity & (m.capacity - 1)) != 0 || m.capacity > (1u << 24) || m.count > m.capacity || !m.bits || !m.keys)
        return false;
    uint64_t n = 0;
    for (uint64_t w = 0; w < (m.capacity + 63) / 64; ++w) {
        uint64_t b = m.bits[w];
        while (b) {
            b &= b - 1;
            ++n;
        }
    }
    return n == m.count;
}

void guard_refused(const uint8_t guid[16], const char* where) {
    g_refused.fetch_add(1, std::memory_order_relaxed);
    char g[40];
    guid_text(guid, g);
    std::string key = std::string(g) + where;
    {
        std::lock_guard lk(g_refusal_mu);
        if (g_refusals.size() >= kMaxRefusalLines || !g_refusals.insert(std::move(key)).second) return;
    }
    KV_W("vfx: unknown VFX %s ignored (guard at %s; the game would have aborted)", g, where);
}

int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }
double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }

void core_set_game(Game* game) { g_game.store(game, std::memory_order_release); }
// One stack per loaded effect. Kiln owns the single write, so removing a mod can reveal another
// mod's pair without asking the raw writer to restore a possibly unloaded resource by address.
namespace {
struct DistanceHold {
    KilnOwner owner;
    KilnVfxDistance pair;
};
struct DistanceEntry {
    std::vector<DistanceHold> holds;
    uintptr_t resource = 0;
    KilnVfxDistance original{}, last{};
    bool written = false;
};
std::mutex g_distance_lock;
std::map<std::string, DistanceEntry> g_distances;
std::set<KilnOwner> g_retired_distances;
std::atomic<bool> g_distance_work{false};

bool same_pair(const KilnVfxDistance& a, const KilnVfxDistance& b) {
    return std::memcmp(&a, &b, sizeof a) == 0;
}
bool valid_guid(const uint8_t* id) {
    return id && std::any_of(id, id + 16, [](auto v) { return v != 0; });
}
std::string distance_key(const uint8_t* id) { return std::string(reinterpret_cast<const char*>(id), 16); }

void update_distances(Game& game, void* renderer, bool closing) {
    for (auto it = g_distances.begin(); it != g_distances.end();) {
        auto& entry = it->second;
        const auto* id = reinterpret_cast<const uint8_t*>(it->first.data());
        const bool release = closing || entry.holds.empty();
        if (entry.written || !release) {
            KilnVfxDistance now{};
            // Always resolve again. A new mapping, even at the same address, gets its own baseline.
            const auto where = game.culling_slot(renderer, id, &now);
            if (where) {
                if (where != entry.resource || !same_pair(now, entry.last)) entry.written = false;
                if (!entry.written) entry.original = now;
                const auto want = release ? entry.original : entry.holds.back().pair;
                if (same_pair(now, want) || game.write_culling(where, want)) {
                    entry.resource = where;
                    entry.last = want;
                    entry.written = !release && !same_pair(want, entry.original);
                }
            } else if (release) {
                // Unloaded. Never restore through a pointer the game's table no longer owns.
                entry.written = false;
            }
        }
        if (closing || (release && !entry.written)) it = g_distances.erase(it);
        else ++it;
    }
    g_distance_work.store(!g_distances.empty(), std::memory_order_release);
}
}  // namespace

void core_culling_frame(void* renderer) {
    if (!g_distance_work.load(std::memory_order_acquire)) return;
    std::unique_lock lock(g_distance_lock, std::try_to_lock);
    if (lock.owns_lock()) if (auto* game = core_game()) update_distances(*game, renderer, false);
}

KilnResult core_get_culling(KilnOwner owner, const uint8_t* id, KilnVfxCullingInfo* out) {
    if (!valid_guid(id) || !out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    auto* game = core_game();
    if (!game) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_distance_lock);
    KilnVfxCullingInfo info{};
    info.size = sizeof info;
    const auto where = game->culling_slot(nullptr, id, &info.shown);
    if (!where) return KILN_ERR_NOT_FOUND;
    info.game = info.shown;
    const auto it = g_distances.find(distance_key(id));
    if (it != g_distances.end()) {
        const auto& e = it->second;
        if (e.written && where == e.resource && same_pair(info.shown, e.last)) info.game = e.original;
        if (!e.holds.empty()) info.held = 1, info.wanted = e.holds.back().pair;
        for (const auto& h : e.holds) if (h.owner == owner) info.own = 1, info.mine = h.pair;
    }
    *out = info;
    return KILN_OK;
}

KilnResult core_set_culling(KilnOwner owner, const uint8_t* id, float near_m, float far_m) {
    if (!owner || !valid_guid(id) || !std::isfinite(near_m) || !std::isfinite(far_m) || near_m < 0 || near_m > far_m)
        return KILN_ERR_INVALID_ARGUMENT;
    auto* game = core_game();
    if (!game || !game->enable_culling()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_distance_lock);
    if (g_retired_distances.contains(owner)) return KILN_ERR_REVOKED;
    auto& holds = g_distances[distance_key(id)].holds;
    std::erase_if(holds, [owner](const auto& h) { return h.owner == owner; });
    holds.push_back({owner, {near_m, far_m}});
    g_distance_work.store(true, std::memory_order_release);
    return KILN_OK;
}

KilnResult core_clear_culling(KilnOwner owner, const uint8_t* id) {
    if (!owner || !valid_guid(id)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_distance_lock);
    const auto it = g_distances.find(distance_key(id));
    if (it == g_distances.end()) return KILN_ERR_NOT_FOUND;
    return std::erase_if(it->second.holds, [owner](const auto& h) { return h.owner == owner; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

void core_culling_retire(KilnOwner owner) {
    std::lock_guard lock(g_distance_lock);
    g_retired_distances.insert(owner);
    for (auto& [_, e] : g_distances)
        std::erase_if(e.holds, [owner](const auto& h) { return h.owner == owner; });
}

void core_set_build_hooks(void (*update)(void*), bool (*refuses)(const uint8_t guid[16]), int64_t (*one_shot)(const uint8_t guid[16], float speed),
                          bool (*has_decals)(const uint8_t guid[16]), std::string (*name)(const uint8_t guid[16])) {
    g_build_has_decals.store(has_decals, std::memory_order_release);
    g_build_name.store(name, std::memory_order_release);
    g_build_update.store(update, std::memory_order_release);
    g_build_refuses.store(refuses, std::memory_order_release);
    g_build_one_shot.store(one_shot, std::memory_order_release);
}
bool core_build_refuses(const uint8_t guid[16]) {
    const auto refuses = g_build_refuses.load(std::memory_order_acquire);
    return refuses && refuses(guid);
}
Game* core_game() { return g_game.load(std::memory_order_acquire); }

// ---- the effects' data store (data_store.h) ----

namespace {
// Keeps the VFX's reference for the session, while the store has room for what is held (g_mu held).
void hold(Game& game, const Frame& f, const uint8_t guid[16]) {
    const int64_t known = game.data_bytes(f.fxc, guid);
    const uint32_t bytes = known < 0 ? datastore::kUnknownBytes : static_cast<uint32_t>(known);
    g_held_unsaid = true;
    if (g_held_bytes + bytes > game.hold_limit()) {
        ++g_later;
        return;
    }
    game.preload(f, guid);
    g_held_bytes += bytes;
    ++g_held;
    g_watch.hold(now_ms());
    if (const int64_t index = game.data_index(f.fxc, guid); index >= 0) g_held_indices.push_back(static_cast<uint32_t>(index));
    char g[40];
    guid_text(guid, g);
    KV_D("vfx: preload %s: reference held for the session (%u B)", g, bytes);
}

// How the store is doing: when the held effects are ready, how full it gets and what stays out (g_mu held).
void watch_store(Game& game, void* fxc) {
    const uint64_t now = now_ms();
    if (g_watch_ms && now - g_watch_ms < datastore::kWatchMs) return;
    g_watch_ms = now;
    datastore::Use use;
    if (!game.data_use(fxc, &use)) return;
    const datastore::Watch::Said said =
        g_watch.tick(now, use, use.pending, g_held_indices, [&](uint32_t index) { return game.data_missing(fxc, index); });
    if (said.ready) KV_I("%s", datastore::ready_line(said.ready_effects, said.ready_ms).c_str());
    if (said.use) KV_I("%s", datastore::use_line(use).c_str());
    for (const datastore::Watch::Late& late : said.late) {
        std::string name = "effect " + std::to_string(late.index);
        uint8_t guid[16];
        if (game.data_guid(fxc, late.index, guid)) {
            const auto built = g_build_name.load(std::memory_order_acquire);
            name = built ? built(guid) : std::string();
            if (name.empty()) {
                char g[40];
                guid_text(guid, g);
                name = std::string("a game effect ") + g;
            }
        }
        if (late.room)
            KV_W("%s", datastore::no_room_line(name, late.bytes, use).c_str());
        else  // a slow disk or shaders the driver builds for the first time: nothing is wrong
            KV_I("%s", datastore::waiting_line(name, use).c_str());
    }
}
}  // namespace

// ---- the update ----

void core_update(void* fxc, int64_t now) {
    Game* game = core_game();
    if (!game) return;
    if (const auto update = g_build_update.load(std::memory_order_acquire)) update(fxc);
    g_updates.fetch_add(1, std::memory_order_relaxed);
    const uint32_t tid = thread_id();
    const uint32_t prev_tid = g_thread.exchange(tid, std::memory_order_relaxed);
    void* prev = sample_usage(*game, fxc);
    if (prev != fxc)
        KV_I("vfx: FxController 0x%llx updates on thread %u, game time %lld ns", static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(fxc)), tid,
             static_cast<long long>(now));
    else if (prev_tid != tid && prev_tid != 0)
        KV_D("vfx: the FxController update moved from thread %u to %u", prev_tid, tid);
    if (!g_system_said.load(std::memory_order_relaxed)) {
        const MapView v = game->map(fxc);
        if (v.count && !g_system_said.exchange(true))
            KV_I("vfx: system ready: %llu VFX registered (map capacity %llu), guard %s", static_cast<unsigned long long>(v.count),
                 static_cast<unsigned long long>(v.capacity), game->has_guard() ? "on" : "OFF");
    }
    const Frame f{fxc, now};
    std::lock_guard lk(g_mu);
    g_game_now = now;
    if (!g_preload_queue.empty() && game->can_play()) {
        std::vector<std::string> later;
        for (const auto& s : g_preload_queue) {
            const uint8_t* guid = reinterpret_cast<const uint8_t*>(s.data());
            char g[40];
            guid_text(guid, g);
            const int known = core_build_refuses(guid) ? 0 : game->is_registered(fxc, guid);
            if (known < 0) {
                later.push_back(s);
                continue;
            }
            g_preload_waiting.erase(s);
            if (known == 0) {
                KV_W("vfx: preload: unknown VFX %s ignored", g);
            } else if (g_preload_done.insert(s).second) {
                if (game->may_hold()) {
                    hold(*game, f, guid);
                } else if (!g_no_hold_said.exchange(true)) {
                    KV_I("vfx: preload: no references are held, so that the effects' textures that do not all fit the game's pool can "
                         "take turns in it: an effect loads when it first plays");
                }
            }
        }
        g_preload_queue.swap(later);
        if (g_held_unsaid && g_preload_queue.empty()) {
            g_held_unsaid = false;
            KV_I("%s", datastore::held_line(g_held, g_held_bytes, g_later).c_str());
        }
    }
    if (prev != fxc) g_watch.forget_pending();
    watch_store(*game, fxc);
    if (!g_entries.empty()) {
        uint32_t starts = 0;
        for (auto& [id, e] : g_entries) {
            if (final_state(e.state)) continue;
            if (!game->can_play()) {
                finish(e, e.state == KILN_VFX_PENDING ? KILN_VFX_FAILED : KILN_VFX_STOPPED, KILN_VFX_END_FAULT);
                continue;
            }
            if (e.state == KILN_VFX_PENDING) {
                if (e.stop_req)
                    finish(e, KILN_VFX_STOPPED, KILN_VFX_END_STOPPED);
                else if (e.flags & KILN_VFX_WAIT_GUID)
                    continue;  // bind_guid has not come yet; the sweep times it out
                else if (waits_for_copy(*game, f, e))
                    continue;  // takes no start from the others
                else if (starts < kMaxStartsPerUpdate) {
                    ++starts;
                    start(*game, f, e);
                }
            } else if (e.fxc == fxc) {  // an entry of a controller whose world ended is closed by core_world_ended
                update(*game, f, e);
            }
        }
    }
    sweep(now_ms());
}

// A client world can be replaced without a STOPPING (tick.cpp begin_world: "the previous one stopped without a destroy
// event"): the next STARTED then ends the old world's handles as its STOPPING would have, else they stay PLAYING on a
// controller that never updates again (g_live never comes down, their stop never finishes).
namespace {
std::atomic<bool> g_client_world{false};
}  // namespace
bool core_client_world_ends(uint32_t event) {
    if (event == KILN_WORLD_STOPPING) {
        g_client_world.store(false, std::memory_order_relaxed);
        return true;
    }
    return event == KILN_WORLD_STARTED && g_client_world.exchange(true, std::memory_order_relaxed);
}

void core_world_ended() {
    {
        std::lock_guard lock(g_distance_lock);
        if (auto* game = core_game()) update_distances(*game, nullptr, true);
        g_distances.clear();
        g_distance_work.store(false, std::memory_order_release);
    }
    {
        std::lock_guard usage(g_usage_mu);
        g_fxc.store(nullptr, std::memory_order_release);
        g_usage = KilnVfxUsage{};
        g_unread = 0;
        g_usage_ms = 0;
    }
    std::lock_guard lk(g_mu);
    uint32_t n = 0;
    for (auto& [id, e] : g_entries) {
        if (final_state(e.state)) continue;
        finish(e, e.state == KILN_VFX_PENDING ? KILN_VFX_FAILED : KILN_VFX_STOPPED, KILN_VFX_END_WORLD_ENDED);
        ++n;
    }
    KV_I("vfx: client world stopping: %u of Kiln's VFX handles ended", n);
}

// ---- the C table ----

KilnResult core_usage(KilnVfxUsage* out) {
    if (!out || out->size < sizeof(KilnVfxUsage)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_usage_mu);
    if (!g_usage_ms || now_ms() - g_usage_ms > kUsageStaleMs) return KILN_ERR_UNAVAILABLE;
    const uint32_t size = out->size;
    *out = g_usage;
    out->size = size;
    return KILN_OK;
}

KilnResult core_status(KilnVfxStatus* out) {
    if (!out || out->size < sizeof(KilnVfxStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    Game* game = core_game();
    void* fxc = g_fxc.load(std::memory_order_acquire);
    if (game) {
        if (game->has_guard()) out->flags |= KILN_VFX_HAS_GUARD;
        if (game->can_play()) out->flags |= KILN_VFX_HAS_PLAY | KILN_VFX_HAS_STRICT_ATTACH;
        if (game->can_play() && game->can_move()) out->flags |= KILN_VFX_HAS_MOVE;
        if (game->is_sim()) out->flags |= KILN_VFX_SIM;
        const MapView v = game->map(fxc);
        if (v.count) out->flags |= KILN_VFX_SYSTEM;
        out->registered = static_cast<uint32_t>(v.count);
        out->map_capacity = static_cast<uint32_t>(v.capacity);
    }
    if (fxc) out->flags |= KILN_VFX_CONTROLLER;
    out->thread = g_thread.load(std::memory_order_relaxed);
    out->updates = g_updates.load(std::memory_order_relaxed);
    out->refused = g_refused.load(std::memory_order_relaxed);
    out->controller = reinterpret_cast<uintptr_t>(fxc);
    std::lock_guard lk(g_mu);
    sweep(now_ms());
    out->live = g_live;
    out->played = g_played;
    out->failed = g_failed;
    return KILN_OK;
}

KilnVfx core_play(KilnOwner owner, const KilnVfxPlay* p) {
    if (!p || p->size < sizeof(KilnVfxPlay) || (zero16(p->vfx) && !(p->flags & KILN_VFX_WAIT_GUID))) return 0;
    Game* game = core_game();
    if (!game || !game->can_play()) {
        std::lock_guard lk(g_mu);
        if (!g_said_no_game) {
            g_said_no_game = true;
            KV_W("vfx: play: kiln.vfx cannot reach the game on this build or after a fault; nothing plays");
        }
        return 0;
    }
    if ((p->flags & (KILN_VFX_AT | KILN_VFX_ON)) == 0 && (p->flags & KILN_VFX_TEST_CREATE) == 0) return 0;
    if ((p->flags & (KILN_VFX_AT | KILN_VFX_VERIFY)) && !move_position(p->position)) return 0;
    if ((p->flags & KILN_VFX_ON) && (!p->entity || p->slot >= KILN_VFX_SLOTS)) return 0;
    Entry e;
    e.owner = owner;
    e.flags = p->flags;
    e.given = *p;
    e.given.size = sizeof(KilnVfxPlay);
    std::memcpy(e.guid, p->vfx, 16);
    e.position = p->position;
    std::memcpy(e.rotation, p->rotation, sizeof e.rotation);
    normalize(e.rotation);
    e.scale = std::isfinite(p->scale) && p->scale > 0.f ? p->scale : 1.f;
    e.entity = p->entity;
    e.slot = static_cast<uint8_t>(p->slot);
    for (int i = 0; i < 3; ++i) {
        e.local[i] = std::isfinite(p->local_offset[i]) ? p->local_offset[i] : 0.f;
        e.world[i] = std::isfinite(p->world_offset[i]) ? p->world_offset[i] : 0.f;
    }
    std::memcpy(e.orot, p->offset_rotation, sizeof e.orot);
    normalize(e.orot);
    e.verify_radius = std::isfinite(p->verify_radius) && p->verify_radius > 0.f ? p->verify_radius : kDefaultVerifyRadius;
    e.lifetime_ns = p->lifetime_ns;
    const uint64_t now = now_ms();
    e.queued_ms = now;
    std::lock_guard lk(g_mu);
    sweep(now);
    if (g_live >= kMaxLive && g_live_warned.insert(owner).second) {
        KV_W("vfx: %u live VFX handles exceed the tested %u; continuing, though the game's own VFX and sound pools may fill if handles are not stopped",
             g_live + 1, kMaxLive);
    }
    const KilnVfx id = g_next;
    g_next = g_next + 1 >= 0x7fffffffu ? 1 : g_next + 1;
    e.id = id;
    g_entries.emplace(id, std::move(e));
    ++g_live;
    return id;
}

KilnResult core_stop(KilnVfx vfx, int immediate) {
    std::lock_guard lk(g_mu);
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_ERR_NOT_FOUND;
    if (!final_state(it->second.state)) {
        it->second.stop_req = true;
        it->second.stop_immediate = immediate != 0;
    }
    return KILN_OK;
}

KilnResult core_bind_guid(KilnVfx vfx, const uint8_t guid[16]) {
    if (!guid) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_ERR_NOT_FOUND;
    Entry& e = it->second;
    if (!(e.flags & KILN_VFX_WAIT_GUID) || final_state(e.state)) return KILN_OK;
    e.flags &= ~static_cast<uint32_t>(KILN_VFX_WAIT_GUID);
    std::memcpy(e.guid, guid, 16);
    if (zero16(guid)) finish(e, KILN_VFX_FAILED, KILN_VFX_END_UNKNOWN_VFX);
    return KILN_OK;
}

KilnResult core_set_param(KilnVfx vfx, uint32_t hash, uint32_t type, const void* data, size_t size) {
    if (!data || !size || size > kMaxParamBytes) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_ERR_NOT_FOUND;
    Entry& e = it->second;
    if (final_state(e.state)) return KILN_OK;
    // The game's setter copies the size it is given into the parameter's place in the block: a size other than the parameter's would
    // write past it (into the next parameter, or past the block, into the instance's dirty-list index). Refused once the layout is known.
    if (e.block_known && mis_sized(e.layout, hash, type, size)) return KILN_ERR_INVALID_ARGUMENT;
    // The modules read `age` on their first tick only, and a decal effect's is Kiln's to keep: it is given at the start.
    if (e.state == KILN_VFX_PLAYING && is_age(e, hash, type, size)) return KILN_ERR_INVALID_ARGUMENT;
    ParamOp op{};
    op.hash = hash;
    op.type = type;
    op.size = static_cast<uint8_t>(size);
    std::memcpy(op.data, data, size);
    auto queued = std::find_if(e.params.begin(), e.params.end(), [&](const ParamOp& p) { return same_op(p, hash, type, size); });
    if (queued != e.params.end()) {
        *queued = op;  // the last value of a name wins
    } else {
        if (e.params.size() >= kMaxParams) return KILN_ERR_BUFFER_TOO_SMALL;
        e.params.push_back(op);
    }
    // Playing: Kiln's copy of the block takes it now, as the game will at the next update (before the start, start() puts what the VFX
    // describes into the start block, and the copy with it).
    if (e.state == KILN_VFX_PLAYING && e.block_known) note_later(e, op);
    return KILN_OK;
}

// Vfx.TryGet (since 0.2.0-dev.33.28): the value a parameter of the effect has now, from Kiln's copy of its block. While the effect is pending, the
// last value set under that name, type and size (its block is not known before the start). Not found: an unknown handle, one that has
// ended or whose stop was asked for (it reads stopped at once, as core_state), a name, type or size the VFX does not have, nothing set
// yet while pending, or a layout kiln.vfx could not read on this build.
KilnResult core_get_param(KilnVfx vfx, uint32_t hash, uint32_t type, void* out, size_t size) {
    if (!out || !size || size > kMaxParamBytes) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    sweep(now_ms());
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_ERR_NOT_FOUND;
    const Entry& e = it->second;
    if (final_state(e.state) || e.stop_req) return KILN_ERR_NOT_FOUND;
    if (e.state == KILN_VFX_PENDING) {
        for (const auto& p : e.params)
            if (same_op(p, hash, type, size)) {
                std::memcpy(out, p.data, size);
                return KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;
    }
    if (is_age(e, hash, type, size)) {  // the age it has now, not the one last sent
        const float age = age_at(e, g_game_now);
        std::memcpy(out, &age, sizeof age);
        return KILN_OK;
    }
    return e.block_known && get_param(e.layout, hash, type, out, size, e.block) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

// Vfx.ParametersOf (since 0.2.0-dev.33.28): the whole block the effect plays with, once it started.
KilnResult core_get_block(KilnVfx vfx, uint32_t out[16]) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    sweep(now_ms());
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_ERR_NOT_FOUND;
    const Entry& e = it->second;
    if (e.state != KILN_VFX_PLAYING || e.stop_req || !e.block_known) return KILN_ERR_NOT_FOUND;
    std::memcpy(out, e.block, sizeof e.block);
    if (e.has_age) {
        const float age = age_at(e, g_game_now);
        put_param(e.layout, kAgeHash, kFloatType, &age, sizeof age, out);
    }
    return KILN_OK;
}

// Vfx.Move (since 0.2.0-dev.32.12). A pending play starts at the new place; a playing one is moved at the next FxController update
// that has its instance. An effect on an entity follows the entity: refused while it is attached (or not started, when it may
// attach); one that played at the position (KILN_VFX_VERIFY found its entity elsewhere) can move.
KilnResult core_move(KilnVfx vfx, const KilnVec3* position, const float* rotation) {
    if (!position || !move_position(*position)) return KILN_ERR_INVALID_ARGUMENT;
    Game* game = core_game();
    if (!game || !game->can_move()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lk(g_mu);
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_ERR_NOT_FOUND;
    Entry& e = it->second;
    if (final_state(e.state) || e.stop_req) return KILN_ERR_NOT_FOUND;  // nothing left to move
    if ((e.flags & KILN_VFX_ON) && (e.state != KILN_VFX_PLAYING || (e.info_flags & KILN_VFX_INFO_ATTACHED))) return KILN_ERR_INVALID_ARGUMENT;
    e.position = *position;
    if (rotation) {
        std::memcpy(e.rotation, rotation, sizeof e.rotation);
        std::memcpy(e.given.rotation, rotation, sizeof e.given.rotation);
        normalize(e.rotation);
    }
    if (e.state == KILN_VFX_PLAYING) {
        e.move_req = true;
        e.moved = true;
    }
    return KILN_OK;
}

uint32_t core_state(KilnVfx vfx) {
    std::lock_guard lk(g_mu);
    sweep(now_ms());
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_VFX_NONE;
    const Entry& e = it->second;
    if (!final_state(e.state) && e.stop_req) return KILN_VFX_STOPPED;  // stop requested: reads stopped at once
    return e.state;
}

// The record is size-versioned (kiln_vfx.h): the first KILN_VFX_INFO_V1_SIZE bytes for any caller of at least that size, the play's
// own values (since 1.0) only for a caller of the whole struct. A caller built before 1.0 owns exactly 88 bytes, so nothing past them
// is ever written for it.
KilnResult core_info(KilnVfx vfx, KilnVfxInfo* out) {
    if (!out || out->size < KILN_VFX_INFO_V1_SIZE) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    sweep(now_ms());
    auto it = g_entries.find(vfx);
    if (it == g_entries.end()) return KILN_ERR_NOT_FOUND;
    const Entry& e = it->second;
    const bool whole = out->size >= sizeof(KilnVfxInfo);
    const uint32_t size = whole ? static_cast<uint32_t>(sizeof(KilnVfxInfo)) : KILN_VFX_INFO_V1_SIZE;
    std::memset(out, 0, size);
    out->size = size;
    out->state = (!final_state(e.state) && e.stop_req) ? static_cast<uint32_t>(KILN_VFX_STOPPED) : e.state;
    out->reason = e.reason;
    out->flags = e.info_flags;
    out->fx_handle = e.fx;
    out->instance = e.instance;
    out->thread = e.thread;
    out->entity = e.entity;
    out->queued_ms = e.queued_ms;
    out->started_ms = e.started_ms;
    out->ended_ms = e.ended_ms;
    out->position = e.position;
    out->lifetime_ns = e.lifetime_ns;
    if (whole) {
        const KilnVfxPlay& g = e.given;
        out->play_flags = g.flags;
        out->slot = g.slot;
        std::memcpy(out->rotation, g.rotation, sizeof out->rotation);
        out->scale = g.scale;
        std::memcpy(out->local_offset, g.local_offset, sizeof out->local_offset);
        std::memcpy(out->world_offset, g.world_offset, sizeof out->world_offset);
        std::memcpy(out->offset_rotation, g.offset_rotation, sizeof out->offset_rotation);
    }
    return KILN_OK;
}

uint32_t core_stop_owner(KilnOwner owner, int immediate) {
    std::lock_guard lk(g_mu);
    uint32_t n = 0;
    for (auto& [id, e] : g_entries) {
        if (e.owner != owner || final_state(e.state) || e.stop_req) continue;
        e.stop_req = true;
        e.stop_immediate = immediate != 0;
        ++n;
    }
    return n;
}

int32_t core_is_registered(const uint8_t guid[16]) {
    if (!guid) return 0;
    Game* game = core_game();
    if (!game) return -1;
    if (core_build_refuses(guid)) return 0;
    return game->is_registered(g_fxc.load(std::memory_order_acquire), guid);
}

// A preload is taken once per VFX and held for the process (no owner: a mod's unload does not release it). It waits in a queue of at
// most kMaxPreloads VFX until the VFX system is ready; one already taken or waiting is no new request. Past that bound the request is
// not taken and says so (since 1.0; before, it answered KILN_OK and was dropped, so Vfx.IsPreloaded would say true for it).
KilnResult core_preload(const uint8_t guid[16]) {
    if (!guid || zero16(guid)) return KILN_ERR_INVALID_ARGUMENT;
    Game* game = core_game();
    if (!game || !game->can_play()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lk(g_mu);
    std::string s(reinterpret_cast<const char*>(guid), 16);
    if (g_preload_done.count(s) || g_preload_waiting.count(s)) return KILN_OK;
    if (g_preload_queue.size() >= kMaxPreloads) {
        if (!g_queue_full_said) {
            g_queue_full_said = true;
            KV_W("vfx: preload: %zu VFX are waiting already: this one and any more are not preloaded, and load when they first play",
                 g_preload_queue.size());
        }
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    g_preload_waiting.insert(s);
    g_preload_queue.push_back(std::move(s));
    return KILN_OK;
}

KilnResult core_status_json(char* buf, size_t cap, size_t* out_len) {
    KilnVfxStatus s{};
    s.size = sizeof s;
    core_status(&s);
    uint64_t moves = 0, resent = 0;
    {
        std::lock_guard lk(g_mu);
        moves = g_moves;
        resent = g_resent;
    }
    char b[512];
    std::snprintf(b, sizeof b,
                  "{\"guard\":%s,\"play\":%s,\"move\":%s,\"controller\":%s,\"system\":%s,\"sim\":%s,\"registered\":%u,\"mapCapacity\":%u,"
                  "\"thread\":%u,\"live\":%u,\"played\":%llu,\"failed\":%llu,\"refused\":%llu,\"updates\":%llu,\"moves\":%llu,\"resent\":%llu,\"handles\":[",
                  (s.flags & KILN_VFX_HAS_GUARD) ? "true" : "false", (s.flags & KILN_VFX_HAS_PLAY) ? "true" : "false",
                  (s.flags & KILN_VFX_HAS_MOVE) ? "true" : "false",
                  (s.flags & KILN_VFX_CONTROLLER) ? "true" : "false", (s.flags & KILN_VFX_SYSTEM) ? "true" : "false",
                  (s.flags & KILN_VFX_SIM) ? "true" : "false", s.registered, s.map_capacity, s.thread, s.live,
                  static_cast<unsigned long long>(s.played), static_cast<unsigned long long>(s.failed),
                  static_cast<unsigned long long>(s.refused), static_cast<unsigned long long>(s.updates), static_cast<unsigned long long>(moves),
                  static_cast<unsigned long long>(resent));
    std::string j = b;
    {
        std::lock_guard lk(g_mu);
        int shown = 0;
        bool first = true;
        for (auto it = g_entries.rbegin(); it != g_entries.rend() && shown < 64; ++it, ++shown) {
            const Entry& e = it->second;
            char g[40];
            guid_text(e.guid, g);
            std::snprintf(b, sizeof b, "%s{\"id\":%u,\"vfx\":\"%s\",\"state\":\"%s\",\"reason\":\"%s\",\"handle\":%u,\"instance\":%u,\"entity\":%u,\"thread\":%u}",
                          first ? "" : ",", e.id, g, state_text(e.state), reason_text(e.reason), e.fx, e.instance, e.entity, e.thread);
            j += b;
            first = false;
        }
    }
    j += "]}";
    if (out_len) *out_len = j.size();
    if (!buf || cap < j.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, j.data(), j.size());
    buf[j.size()] = 0;
    return KILN_OK;
}

}  // namespace kvx
