// SPDX-License-Identifier: MIT
// kiln::clientgate: how a Kiln service puts its client-owned values on the Gate (DESIGN 2.6, owner decision 12; lane G15).
// No game memory here: each service's binder reads it.
//
// A client-owned kind (camera, screen effects, local audio, local markers, the game's UI, what Kiln draws, the local player's
// input and crosshair, the client's views of station and skill caches) is one instance registry of the Gate
// (schema/registry/<name>.json, "side": "client", "worldKind": "client", key "world"), registered with kiln.internal.gate by
// the service that knows that area, on every side:
//  - on a game client it lives in the client's own Gate: a Kiln.Gate action of it applies at the client world's turn,
//    through this service, under the mod's owner, and is never sent (no request, no view);
//  - on a dedicated server it exists only to be refused: the core answers gate:client_owned (gate_core.cpp side_reason),
//    so a server mod can never change a client's camera, UI or sound through it.
// Server-side sends that reach one player (a stock camera mode, a marker sent to a player) are actions of a server-owned kind
// keyed by the recipient ("side": "server", key entity): a joined client's write of one becomes a request (G1b).
//
// The kind's actions are lane G10's framework (gate_actions.h): the generated descriptors (gate_schema.g.h k<T>Actions),
// arguments checked against the schema before a handler runs, every call recorded per (action, mod) for Conflicts.
// Old front-ends (kiln.camera apply, kiln.screen play, kiln.audio play, kiln.markers set_local, kiln.ui.values providers, ...)
// keep their immediate behaviour (both generations, byte for byte) and record each call with noted() under the caller's owner
// (G10's rule: an action performed at once is recorded, never journaled, never reverted, nothing queued). A per-frame path
// (a provider the UI calls every frame) uses noted_coalesced(): one record a second per (owner, action, key).
//
// Threads: attach() once from the service's start (any thread); noted() any thread; the callbacks and action handlers run
// where kiln.internal.gate says (the kind's world thread at its turn; read on any thread with KILN_GATE_KIND_READ_ANY_THREAD).
#pragma once
#include <atomic>
#include <charconv>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>

#include "../gate_actions.h"
#include "../gate_internal.h"

namespace kiln::clientgate {

namespace act = kiln::gate::actions;

inline KilnStr str(std::string_view s) { return KilnStr{s.data(), s.size()}; }

inline KilnContentValue vint(int64_t i) {
    KilnContentValue v{};
    v.type = KILN_CV_INT, v.i = i, v.f = static_cast<double>(i);
    return v;
}
inline KilnContentValue vflt(double f) {
    KilnContentValue v{};
    v.type = KILN_CV_FLOAT, v.f = f;
    return v;
}
inline KilnContentValue vbool(bool b) {
    KilnContentValue v{};
    v.type = KILN_CV_BOOL, v.i = b ? 1 : 0, v.f = b ? 1.0 : 0.0;
    return v;
}

// "e:4711" or "e:4711.3" -> an entity key (a: id, b: generation, 0 = the one alive now).
// Only binders that check a Kiln identity stamp at the turn accept a wider suffix.
inline KilnResult entity_key(std::string_view text, KilnGateKey* out, bool (*valid_stamp)(uint64_t) = nullptr) {
    if (text.size() < 3 || text.substr(0, 2) != "e:") return KILN_ERR_NOT_FOUND;
    uint64_t a = 0, b = 0;
    size_t i = 2;
    bool any = false;
    for (; i < text.size() && text[i] >= '0' && text[i] <= '9'; ++i, any = true) {
        a = a * 10 + static_cast<uint64_t>(text[i] - '0');
        if (a > 0xffffffffull) return KILN_ERR_NOT_FOUND;
    }
    if (!any || a == 0) return KILN_ERR_NOT_FOUND;
    if (i < text.size()) {
        if (text[i] != '.' || i + 1 == text.size()) return KILN_ERR_NOT_FOUND;
        const auto* end = text.data() + text.size();
        const auto parsed = std::from_chars(text.data() + i + 1, end, b);
        if (parsed.ec != std::errc{} || parsed.ptr != end || (b > UINT32_MAX && (!valid_stamp || !valid_stamp(b))))
            return KILN_ERR_NOT_FOUND;
    }
    *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, a, b};
    return KILN_OK;
}
inline KilnGateKey world_key() { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0}; }
inline KilnGateKey entity(uint32_t id) { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, id, 0}; }

// a receipt of one value ({"name": n})
inline std::string receipt(const char* name, int64_t v) { return std::string("{\"") + name + "\":" + std::to_string(v) + "}"; }
inline std::string receipt(const char* name, bool v) { return std::string("{\"") + name + "\":" + (v ? "true" : "false") + "}"; }

// One kind's value callbacks (plain function pointers; user is the service's own). Actions are the Table's handlers.
struct Callbacks {
    void* user = nullptr;
    // a view field (kind-local index of the schema's value fields)
    KilnResult (*read)(void* user, uint32_t field, const KilnGateKey& key, KilnContentValue* out) = nullptr;
    // entity-keyed kinds: 1 while the key names a live thing (NULL: always)
    int32_t (*alive)(void* user, const KilnGateKey& key) = nullptr;
    bool (*valid_stamp)(uint64_t stamp) = nullptr;  // which EntityRef serials alive can check
};

class Kind {
public:
    // fields: the generated descriptors (gate_schema.g.h k<T>Fields: the value fields, then one KILN_GATE_F_ACTION field per
    // action), copied by register_kind; actions: k<T>Actions (may be NULL, 0)
    Kind(const char* registry, const KilnGateFieldDesc* fields, uint32_t field_count, const KilnGateActionDesc* actions,
         uint32_t action_count, uint32_t key_kind, uint32_t world_kind, uint32_t side, const Callbacks& cb,
         uint32_t kind_flags = KILN_GATE_KIND_NO_SAVE)
        : registry_(registry), fields_(fields), field_count_(field_count), table_(actions, action_count), key_kind_(key_kind),
          world_kind_(world_kind), side_(side), cb_(cb), flags_(kind_flags) {
        for (uint32_t i = 0; i < field_count; ++i)
            if (!(fields[i].flags & KILN_GATE_F_ACTION)) values_ = i + 1;
    }
    Kind(const Kind&) = delete;
    Kind& operator=(const Kind&) = delete;

    // the kind's actions: register one handler per action before attach (table().on(k<T>Act<Name>, fn, user))
    act::Table& table() { return table_; }

    // Registers the kind with kiln.internal.gate and its actions with kiln.internal.gate.actions, once. false (and *why):
    // no Gate core on this build (a core before the Gate, or another build's table): the service works as before and
    // records nothing. actions NULL: the kind's actions still run, without catalog or records.
    bool attach(const KilnGateInternalApi* t, const KilnGateActionsInternalApi* actions, KilnOwner service,
                std::string* why = nullptr) {
        std::lock_guard l(mu_);
        if (first_.load(std::memory_order_relaxed)) return true;
        auto fail = [&](const std::string& w) {
            if (why) *why = w;
            return false;
        };
        if (!t) return fail("no kiln.internal.gate (a core without the Gate)");
        if (t->header.version != KILN_GATE_INTERNAL_VERSION || t->kind_desc_size != sizeof(KilnGateKindDesc) ||
            t->bind_write_size != sizeof(KilnGateBindWrite) ||
            t->header.size < offsetof(KilnGateInternalApi, register_kind) + sizeof(t->register_kind))
            return fail("kiln.internal.gate is not this build's");
        KilnGateKindDesc& d = desc_;
        d = KilnGateKindDesc{};
        d.size = sizeof d;
        d.space = KILN_GATE_SPACE_INST;
        d.registry = str(registry_);
        d.fields = fields_;
        d.field_count = field_count_;
        d.key_kind = key_kind_;
        d.world_kind = world_kind_;
        d.side = side_;
        d.hold_point = KILN_GATE_POINT_PRE;
        d.flags = flags_;
        d.user = this;
        d.resolve_key = &s_resolve_key;
        d.format_key = &s_format_key;
        d.key_alive = &s_alive;
        d.read = &s_read;
        d.write = &s_write;
        d.action = &s_action;
        uint32_t kind = 0, first = 0;
        const KilnResult rc = t->register_kind(service, &d, &kind, &first);
        if (rc != KILN_OK) return fail("the Gate refused the kind " + std::string(registry_) + " (" + std::to_string(rc) + ")");
        service_ = service;
        const KilnResult ra = table_.attach(actions, service, d, first);
        if (ra != KILN_OK && actions && why) *why = "the actions' catalog took no " + std::string(registry_) + " (" + std::to_string(ra) + ")";
        first_.store(first, std::memory_order_release);
        return true;
    }
    bool attached() const { return first_.load(std::memory_order_acquire) != 0; }
    const char* registry() const { return registry_; }
    uint32_t world_kind() const { return world_kind_; }
    // the Gate's handle of a schema field (value or action field index; 0 while not attached)
    uint32_t field(uint32_t local) const {
        const uint32_t f = first_.load(std::memory_order_acquire);
        return f && local < field_count_ ? f + local : 0;
    }

    // An old front-end performed action `index` (k<T>Act<Name>) itself for `owner` (0: an unowned old call, recorded under the
    // service's own owner): recorded per (action, mod), nothing queued, nothing journaled (G10's noted).
    void noted(KilnOwner owner, uint32_t index, const KilnGateKey& key, std::string_view source, std::string_view arguments = {},
               std::string_view receipt = {}, uint32_t outcome = KILN_GATE_APPLIED, std::string_view reason = {}) {
        if (!attached()) return;
        table_.noted(owner ? owner : service_, index, key, 0, arguments.empty() ? std::string_view("{}") : arguments, receipt,
                     source, outcome, reason);
    }
    // ... for a path the game runs every frame (a UI provider): one record a second per (owner, action, key). true: recorded
    bool noted_coalesced(KilnOwner owner, uint32_t index, const KilnGateKey& key, std::string_view source) {
        if (!attached()) return false;
        const KilnOwner who = owner ? owner : service_;
        {
            std::lock_guard l(cmu_);
            const uint64_t now = now_ms();
            if (last_.size() >= 4096) last_.clear();  // bounded: a full table starts over (one extra record per key)
            auto [it, fresh] = last_.try_emplace(NoteKey{who, index, key.a, key.b}, now);
            if (!fresh) {
                if (now - it->second < window_ms_) {
                    coalesced_.fetch_add(1, std::memory_order_relaxed);
                    return false;
                }
                it->second = now;
            }
        }
        noted(who, index, key, source);
        return true;
    }
    void set_window_ms(uint64_t ms) { window_ms_ = ms; }  // tests
    uint64_t coalesced() const { return coalesced_.load(std::memory_order_relaxed); }

private:
    struct NoteKey {
        KilnOwner owner;
        uint32_t index;
        uint64_t a, b;
        bool operator==(const NoteKey& o) const { return owner == o.owner && index == o.index && a == o.a && b == o.b; }
    };
    struct NoteHash {
        size_t operator()(const NoteKey& k) const noexcept {
            uint64_t h = 1469598103934665603ull ^ k.owner;
            h = (h ^ k.index) * 1099511628211ull;
            h = (h ^ k.a) * 1099511628211ull;
            h = (h ^ k.b) * 1099511628211ull;
            return static_cast<size_t>(h ^ (h >> 31));
        }
    };
    static uint64_t now_ms() {
        return static_cast<uint64_t>(
            std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
    }

    static KilnResult KILN_CALL s_resolve_key(void* user, KilnStr text, KilnGateKey* out) {
        auto* k = static_cast<Kind*>(user);
        const std::string_view s(text.ptr ? text.ptr : "", text.len);
        if (k->key_kind_ == KILN_GATE_KEY_WORLD) {
            if (s == "world" || s == "local" || s.empty()) return *out = world_key(), KILN_OK;
            return KILN_ERR_NOT_FOUND;
        }
        if (k->key_kind_ == KILN_GATE_KEY_ENTITY) return entity_key(s, out, k->cb_.alive ? k->cb_.valid_stamp : nullptr);
        return KILN_ERR_NOT_FOUND;
    }
    static KilnResult KILN_CALL s_format_key(void* user, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
        auto* k = static_cast<Kind*>(user);
        char text[48];
        int n = 0;
        if (k->key_kind_ == KILN_GATE_KEY_ENTITY && key)
            n = key->b ? std::snprintf(text, sizeof text, "e:%llu.%llu", static_cast<unsigned long long>(key->a), static_cast<unsigned long long>(key->b))
                       : std::snprintf(text, sizeof text, "e:%llu", static_cast<unsigned long long>(key->a));
        else
            n = std::snprintf(text, sizeof text, "world");
        if (n < 0) return KILN_ERR_INTERNAL;
        if (len) *len = static_cast<size_t>(n);
        if (!buf || cap <= static_cast<size_t>(n)) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, text, static_cast<size_t>(n) + 1);
        return KILN_OK;
    }
    static int32_t KILN_CALL s_alive(void* user, const KilnGateKey* key) {
        auto* k = static_cast<Kind*>(user);
        if (!key) return 0;
        return k->cb_.alive ? k->cb_.alive(k->cb_.user, *key) : 1;
    }
    static KilnResult KILN_CALL s_read(void* user, const KilnGateKey* key, uint32_t field, KilnContentValue* out) {
        auto* k = static_cast<Kind*>(user);
        if (!key || !out || field >= k->values_) return KILN_ERR_INVALID_ARGUMENT;  // an action has no value
        if (!k->cb_.read) return KILN_ERR_UNAVAILABLE;
        return k->cb_.read(k->cb_.user, field, *key, out);
    }
    // every value field of a client kind is a view: its changes are its actions
    static KilnResult KILN_CALL s_write(void* user, const KilnGateKey*, const KilnGateBindWrite*, KilnGateResult* out) {
        auto* k = static_cast<Kind*>(user);
        if (!out) return KILN_ERR_INVALID_ARGUMENT;
        out->outcome = KILN_GATE_REFUSED;
        std::snprintf(out->reason, sizeof out->reason, "gate:read_only: %s's values are views (its changes are its actions)", k->registry_);
        return KILN_OK;
    }
    // An action runs with the kind's own key kind (a world kind's call without a key gets the world key). The core checks a
    // value write's key kind, not an action's, so a call by field handle may carry any key; kiln.camera and kiln.markers
    // serve a client-owned and a server-owned kind with one handler each and tell the two apart by the key's kind (an
    // entity key on localCamera.apply would run playerCamera's remote endpoint for that entity).
    static KilnResult KILN_CALL s_action(void* user, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
        auto* k = static_cast<Kind*>(user);
        if (!key || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
        KilnGateKey own = *key;
        if (k->key_kind_ == KILN_GATE_KEY_WORLD && own.kind == KILN_GATE_KEY_NONE) own = world_key();
        own.size = sizeof own;
        const bool ok = own.kind == k->key_kind_ && (own.kind != KILN_GATE_KEY_ENTITY || (own.a != 0 && own.a <= 0xffffffffull));
        if (!ok) {
            out->outcome = KILN_GATE_REFUSED;
            std::snprintf(out->reason, sizeof out->reason, "gate:no_key: %s's actions take its own key (%s)", k->registry_,
                          k->key_kind_ == KILN_GATE_KEY_ENTITY ? "e:<entity>, never e:0" : "world");
            return KILN_OK;
        }
        // Keep direct calls with a pre-resolved key subject to the same identity check as Gate::process_action.
        if (own.b && k->cb_.alive && s_alive(user, &own) != KILN_GATE_KEY_ALIVE) {
            out->outcome = KILN_GATE_DROPPED;
            std::snprintf(out->reason, sizeof out->reason, "gate:stale_key: %s's recipient changed", k->registry_);
            return KILN_OK;
        }
        return k->table_.dispatch(&own, w, out);
    }

    const char* registry_;
    const KilnGateFieldDesc* fields_;
    uint32_t field_count_;
    uint32_t values_ = 0;  // value fields (before the action fields)
    act::Table table_;
    uint32_t key_kind_, world_kind_, side_;
    Callbacks cb_;
    uint32_t flags_;
    KilnGateKindDesc desc_{};
    std::mutex mu_;  // attach
    KilnOwner service_ = 0;
    std::atomic<uint32_t> first_{0};
    std::mutex cmu_;  // the coalescing table (a leaf: nothing is called under it)
    std::unordered_map<NoteKey, uint64_t, NoteHash> last_;
    uint64_t window_ms_ = 1000;
    std::atomic<uint64_t> coalesced_{0};
};

}  // namespace kiln::clientgate
