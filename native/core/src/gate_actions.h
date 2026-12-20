/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.gate.actions v1 (0.2.0-dev.32 round 3, lane G10): the binder side of the Gate's actions framework (the
 * public side: abi/services/kiln_gate_actions.h; docs/kiln/services/gate.md "Actions").
 *
 * How a binder offers actions (every instance lane: creatureState damage/heal/kill, inventoryState give/take/move/equip,
 * playerState unlock/grant, worldState spawn/build, frame teleport, ...):
 *  1. the registry's schema names them ("actions": {"damage": {"doc", "arguments": {"amount": {"type": "number",
 *     "min": 0}}, "receipt": {...}, "pending": false}}); registrygen appends one KILN_GATE_F_ACTION field per action to
 *     the kind's field descriptors (gate_schema.g.h k<Type>Fields, after the value fields) and writes their
 *     KilnGateActionDesc array (k<Type>Actions, with the arguments) and index constants (k<Type>Act<Name>);
 *  2. the binder registers its kind (kiln.internal.gate register_kind) with action = its forwarder to
 *     kiln::gate::actions::Table::dispatch, then attaches the table (register_actions: the catalog);
 *  3. one handler per action gets the call with its arguments already checked against the schema (types, required,
 *     ranges, enum names; an unknown argument is refused) and answers applied (with a receipt), refused (a gate: token),
 *     dropped, or pending (the game finishes it later: Table::complete when it did);
 *  4. every call is recorded (record()): the receipt by ticket, the per (action, mod) counts and the recent ring that
 *     kiln.gate.actions' records_json and the Conflicts page show.
 * An old API that performs an action itself for a generation-0 caller (Combat.Damage from a mod built before the Gate:
 * immediate, as today) calls Table::noted: the call is recorded with its mod, nothing is queued, its numbers stay.
 *
 * Threads: register_actions and record on any thread; handlers run where the kind's action callback runs (the world's
 * thread, at the Gate turn). The helper holds no lock across a handler.
 */
#pragma once
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <limits>
#include <string>
#include <string_view>
#include <vector>

#include "gate_internal.h"
#include "nlohmann/json.hpp"
#include "services/kiln_gate_actions.h"
#include "services/kiln_registry.h"

#define KILN_GATE_ACTIONS_INTERNAL_SERVICE "kiln.internal.gate.actions"
#define KILN_GATE_ACTIONS_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnGateActionDesc { /* one action of a binder kind (generated: gate_schema.g.h k<Type>Actions) */
    uint32_t size;          /* sizeof(KilnGateActionDesc) (72) */
    uint32_t field;         /* the kind-local index of its KILN_GATE_F_ACTION field */
    KilnStr name;           /* "damage" */
    KilnStr doc;
    KilnStr receipt;        /* the receipt's fields as a JSON object text, "" for none */
    const KilnGateActionArg* args;
    uint32_t arg_count;
    uint32_t flags;         /* KILN_GATE_ACTION_F_* */
} KilnGateActionDesc;

// A delayed answer to an existing call, never a new call even after its ticket expired.
enum { KILN_GATE_ACTION_COMPLETION = 1u << 1 };
// record() of a completion whose call has its answer already (another thread's): the first one stands. Not KILN_ERR_NOT_FOUND,
// which says only that the store knows no such open call.
enum { KILN_GATE_ACTION_ERR_ANSWERED = 0x4741 };

typedef struct KilnGateActionRecord { /* one call (record()) */
    uint32_t size;          /* sizeof(KilnGateActionRecord) (136; 128 before elapsed_ns) */
    uint32_t field;         /* the action's field handle */
    uint64_t ticket;        /* the call's ticket; 0 for a noted call (the binder performed it itself) */
    KilnOwner owner;        /* who asked */
    KilnGateKey key;
    uint64_t step;          /* the world step it ran in */
    uint32_t outcome;       /* KILN_GATE_APPLIED, REFUSED, DROPPED, PENDING (a later record with the same ticket answers) */
    uint32_t flags;         /* KILN_GATE_ACTION_NOTED or KILN_GATE_ACTION_COMPLETION */
    KilnStr arguments;      /* the arguments object as asked (JSON) */
    KilnStr receipt;        /* what the game did (JSON object), "" for none */
    KilnStr reason;         /* a gate: token first when refused or dropped */
    KilnStr source;         /* the report label */
    /* since the review of G10 (records versioned by size: a record of 128 bytes has none): how long the handler ran
     * inside the Gate's turn, in nanoseconds (0: not timed, a noted call or an answer) */
    uint64_t elapsed_ns;
} KilnGateActionRecord;

typedef struct KilnGateActionsInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION } */
    uint32_t desc_size;       /* sizeof(KilnGateActionDesc) of this build */
    uint32_t record_size;     /* sizeof(KilnGateActionRecord) of this build */
    /* a kind's actions for the catalog, after register_kind: kind is the descriptor it was registered with (registry,
     * key, side, world, fields), first_field register_kind's *out_first_field. Each action's field must be a
     * KILN_GATE_F_ACTION field of the kind. A later call for the same registry replaces its actions; the kind's revoke
     * (its service's owner) removes them. KILN_ERR_INVALID_ARGUMENT: a bad descriptor (log says which) */
    KilnResult(KILN_CALL* register_actions)(KilnOwner service, const KilnGateKindDesc* kind, uint32_t first_field,
                                            const KilnGateActionDesc* actions, uint32_t count);
    /* one call's record (Table::dispatch and Table::noted call it). A record with the ticket of an earlier PENDING one
     * answers it (its outcome and receipt replace the pending ones) */
    KilnResult(KILN_CALL* record)(const KilnGateActionRecord* r);
} KilnGateActionsInternalApi;

}  // extern "C"

static_assert(sizeof(KilnGateActionDesc) == 72 && offsetof(KilnGateActionDesc, field) == 4 &&
                  offsetof(KilnGateActionDesc, name) == 8 && offsetof(KilnGateActionDesc, doc) == 24 &&
                  offsetof(KilnGateActionDesc, receipt) == 40 && offsetof(KilnGateActionDesc, args) == 56 &&
                  offsetof(KilnGateActionDesc, arg_count) == 64 && offsetof(KilnGateActionDesc, flags) == 68,
              "KilnGateActionDesc v1 (Kiln-internal)");
static_assert(sizeof(KilnGateActionRecord) == 136 && offsetof(KilnGateActionRecord, elapsed_ns) == 128 &&
                  offsetof(KilnGateActionRecord, field) == 4 &&
                  offsetof(KilnGateActionRecord, ticket) == 8 && offsetof(KilnGateActionRecord, owner) == 16 &&
                  offsetof(KilnGateActionRecord, key) == 24 && offsetof(KilnGateActionRecord, step) == 48 &&
                  offsetof(KilnGateActionRecord, outcome) == 56 && offsetof(KilnGateActionRecord, flags) == 60 &&
                  offsetof(KilnGateActionRecord, arguments) == 64 && offsetof(KilnGateActionRecord, receipt) == 80 &&
                  offsetof(KilnGateActionRecord, reason) == 96 && offsetof(KilnGateActionRecord, source) == 112,
              "KilnGateActionRecord v1 (Kiln-internal)");
static_assert(sizeof(KilnGateActionsInternalApi) == 32 && offsetof(KilnGateActionsInternalApi, desc_size) == 8 &&
                  offsetof(KilnGateActionsInternalApi, record_size) == 12 &&
                  offsetof(KilnGateActionsInternalApi, register_actions) == 16 &&
                  offsetof(KilnGateActionsInternalApi, record) == 24,
              "kiln.internal.gate.actions v1 (Kiln-internal; checked with the build stamp, not an ABI promise)");

namespace kiln::gate::actions {

inline std::string_view sv(KilnStr s) { return s.ptr && s.len ? std::string_view(s.ptr, s.len) : std::string_view(); }
inline KilnStr ks(std::string_view s) { return KilnStr{s.data(), s.size()}; }

// the bounds of one call: its arguments' JSON text, a string argument, a receipt (bigger ones are refused / cut)
inline constexpr size_t kMaxArguments = 64 * 1024;
inline constexpr size_t kMaxString = 4096;
inline constexpr size_t kMaxReceipt = 4096;

struct Vec3 {
    double x = 0, y = 0, z = 0;
};

// One call's arguments, checked against its action's KilnGateActionArg list by parse(). Getters take the argument's
// schema name; an argument the call left out gives the fallback.
class Args {
public:
    bool has(std::string_view name) const { return j_.is_object() && j_.contains(std::string(name)); }
    double number(std::string_view name, double fallback = 0) const {
        const auto* v = at(name);
        return v && v->is_number() ? v->get<double>() : fallback;
    }
    int64_t integer(std::string_view name, int64_t fallback = 0) const {
        const auto* v = at(name);
        if (!v || !v->is_number()) return fallback;
        return v->is_number_integer() ? v->get<int64_t>() : static_cast<int64_t>(std::llround(v->get<double>()));
    }
    bool flag(std::string_view name, bool fallback = false) const {
        const auto* v = at(name);
        return v && v->is_boolean() ? v->get<bool>() : fallback;
    }
    // STRING, ID, KEY and ENUM arguments
    std::string text(std::string_view name, std::string fallback = {}) const {
        const auto* v = at(name);
        return v && v->is_string() ? v->get<std::string>() : fallback;
    }
    Vec3 vec3(std::string_view name, Vec3 fallback = {}) const {
        const auto* v = at(name);
        if (!v || !v->is_array() || v->size() != 3) return fallback;
        return Vec3{(*v)[0].get<double>(), (*v)[1].get<double>(), (*v)[2].get<double>()};
    }
    // a JSON argument (null when left out)
    const nlohmann::json& json(std::string_view name) const {
        static const nlohmann::json kNull;
        const auto* v = at(name);
        return v ? *v : kNull;
    }
    const nlohmann::json& all() const { return j_; }

private:
    friend bool parse(const KilnGateActionDesc&, std::string_view, Args*, std::string*);
    const nlohmann::json* at(std::string_view name) const {
        if (!j_.is_object()) return nullptr;
        auto it = j_.find(std::string(name));
        return it == j_.end() || it->is_null() ? nullptr : &*it;
    }
    nlohmann::json j_ = nlohmann::json::object();
};

inline const char* arg_type_name(uint32_t t) {
    switch (t) {
        case KILN_GATE_ARG_NUMBER: return "number";
        case KILN_GATE_ARG_INT: return "int";
        case KILN_GATE_ARG_BOOL: return "bool";
        case KILN_GATE_ARG_STRING: return "string";
        case KILN_GATE_ARG_ID: return "id";
        case KILN_GATE_ARG_KEY: return "key";
        case KILN_GATE_ARG_VEC3: return "vec3";
        case KILN_GATE_ARG_ENUM: return "enum";
        case KILN_GATE_ARG_JSON: return "json";
        default: return "?";
    }
}

inline bool enum_has(std::string_view values, std::string_view v) {
    size_t at = 0;
    while (at <= values.size()) {
        const size_t comma = values.find(',', at);
        const std::string_view one = values.substr(at, comma == std::string_view::npos ? std::string_view::npos : comma - at);
        if (one == v) return true;
        if (comma == std::string_view::npos) break;
        at = comma + 1;
    }
    return false;
}

// Checks a call's arguments (JSON text; empty = {}) against its action: an object, no unknown names, every required one,
// each of its type and in its range, enum names known. why: "gate:range: <action>: ..." when it returns false.
inline bool parse(const KilnGateActionDesc& d, std::string_view text, Args* out, std::string* why) {
    const std::string act(sv(d.name));
    auto bad = [&](const std::string& what) {
        if (why) *why = "gate:range: " + act + ": " + what;
        return false;
    };
    if (text.size() > kMaxArguments) return bad("the arguments are more than 64 KiB");
    nlohmann::json j = text.empty() ? nlohmann::json::object() : nlohmann::json::parse(text.begin(), text.end(), nullptr, false);
    if (j.is_discarded()) return bad("the arguments are not JSON");
    if (j.is_null()) j = nlohmann::json::object();
    if (!j.is_object()) return bad("the arguments are one JSON object ({\"name\": value, ...})");
    for (auto it = j.begin(); it != j.end(); ++it) {
        bool known = false;
        for (uint32_t i = 0; i < d.arg_count && !known; ++i) known = sv(d.args[i].name) == it.key();
        if (!known) return bad("no argument \"" + it.key() + "\" (the action's arguments are its registry's docs)");
    }
    for (uint32_t i = 0; i < d.arg_count; ++i) {
        const KilnGateActionArg& a = d.args[i];
        const std::string name(sv(a.name));
        auto it = j.find(name);
        if (it == j.end() || it->is_null()) {
            if (a.flags & KILN_GATE_ARG_REQUIRED) return bad("\"" + name + "\" is required (" + arg_type_name(a.type) + ")");
            continue;
        }
        const nlohmann::json& v = *it;
        const std::string want = std::string("\"") + name + "\" is " + arg_type_name(a.type);
        switch (a.type) {
            case KILN_GATE_ARG_NUMBER:
            case KILN_GATE_ARG_INT: {
                if (!v.is_number()) return bad(want);
                const double x = v.get<double>();
                if (!std::isfinite(x)) return bad(want + " (finite)");
                if (a.type == KILN_GATE_ARG_INT && (std::floor(x) != x || std::fabs(x) > 9007199254740992.0))
                    return bad(want + " (a whole number)");
                if (a.min <= a.max && (x < a.min || x > a.max)) {
                    char range[96];
                    std::snprintf(range, sizeof range, " in [%.17g, %.17g]", a.min, a.max);
                    return bad(want + range);
                }
                break;
            }
            case KILN_GATE_ARG_BOOL:
                if (!v.is_boolean()) return bad(want);
                break;
            case KILN_GATE_ARG_STRING:
            case KILN_GATE_ARG_ID:
            case KILN_GATE_ARG_KEY:
            case KILN_GATE_ARG_ENUM: {
                if (!v.is_string()) return bad(want + " (a string)");
                const std::string s = v.get<std::string>();
                if (s.size() > kMaxString) return bad(want + " of at most 4 KiB");
                if (a.type != KILN_GATE_ARG_STRING && s.empty()) return bad(want + " (not empty)");
                if (a.type == KILN_GATE_ARG_ENUM && !enum_has(sv(a.values), s))
                    return bad(want + ": one of " + std::string(sv(a.values)));
                if (a.type == KILN_GATE_ARG_ID && s.find(':') == std::string::npos)
                    return bad(want + " (a Kiln id: \"game:<name>\" or \"<mod>:<name>\")");
                break;
            }
            case KILN_GATE_ARG_VEC3:
                if (!v.is_array() || v.size() != 3 || !v[0].is_number() || !v[1].is_number() || !v[2].is_number() ||
                    !std::isfinite(v[0].get<double>()) || !std::isfinite(v[1].get<double>()) || !std::isfinite(v[2].get<double>()))
                    return bad(want + " ([x, y, z], three finite numbers)");
                break;
            case KILN_GATE_ARG_JSON:
                break;
            default:
                return bad("\"" + name + "\" has an unknown type in the schema");
        }
    }
    if (out) out->j_ = std::move(j);
    return true;
}

// One call as its handler sees it. Answer with exactly one of applied / refuse / drop / pending; a handler that answers
// nothing applied it without a receipt.
struct Call {
    Call(const KilnGateActionDesc& a, uint32_t i, const KilnGateKey& k, const KilnGateBindWrite& bw) : action(a), index(i), key(k), w(bw) {}
    const KilnGateActionDesc& action;
    uint32_t index;              // the action's index in the binder's table (k<Type>Act<Name>)
    const KilnGateKey& key;
    const KilnGateBindWrite& w;  // owner, generation, ticket, step, json, source
    Args args;
    uint32_t outcome = KILN_GATE_APPLIED;
    std::string receipt;         // a JSON object text
    std::string reason;          // a gate: token first
    KilnContentValue before{}, after{};  // optional: a value the action changed (shown as the result's before/after)

    void applied(std::string receipt_json = {}) { outcome = KILN_GATE_APPLIED, receipt = std::move(receipt_json); }
    void refuse(std::string why) { outcome = KILN_GATE_REFUSED, reason = std::move(why); }
    void drop(std::string why) { outcome = KILN_GATE_DROPPED, reason = std::move(why); }
    void pending() { outcome = KILN_GATE_PENDING; }

    // A binder that can be retired concurrently keeps its completion private until
    // the pending record exists. The callback runs once, with the handler's user.
    void (*pending_recorded)(void*, uint64_t) = nullptr;
    uint64_t pending_id = 0;
};

using Handler = void (*)(void* user, Call& call);

// One binder kind's actions: the generated descriptors and one handler per action. Lives as long as the kind (a static
// or a member of the binder's state).
class Table {
public:
    Table(const KilnGateActionDesc* descs, uint32_t count) : descs_(descs), count_(count), handlers_(count) {}

    void on(uint32_t index, Handler fn, void* user) {
        if (index < count_) handlers_[index] = {fn, user};
    }

    // after register_kind: the catalog. internal: kiln.internal.gate.actions (NULL: the calls still run, without catalog
    // or records: a core without the framework)
    KilnResult attach(const KilnGateActionsInternalApi* internal, KilnOwner service, const KilnGateKindDesc& kind,
                      uint32_t first_field) {
        internal_ = internal && internal->header.version == KILN_GATE_ACTIONS_INTERNAL_VERSION &&
                            internal->desc_size == sizeof(KilnGateActionDesc) &&
                            internal->record_size == sizeof(KilnGateActionRecord)
                        ? internal
                        : nullptr;
        first_field_ = first_field;
        key_kind_ = kind.key_kind;
        if (!internal_) return KILN_ERR_UNAVAILABLE;
        return internal_->register_actions(service, &kind, first_field, descs_, count_);
    }

    uint32_t first_field() const { return first_field_; }
    // the field handle of action index (0: not attached)
    uint32_t field_of(uint32_t index) const { return first_field_ && index < count_ ? first_field_ + descs_[index].field : 0; }
    const KilnGateActionDesc* desc(uint32_t index) const { return index < count_ ? &descs_[index] : nullptr; }

    // the kind's KilnGateKindDesc.action forwards here: checks the key and the arguments, runs the handler, records the call
    KilnResult dispatch(const KilnGateKey* key_in, const KilnGateBindWrite* w, KilnGateResult* out) {
        if (!key_in || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
        // the key (review of G10, found by G15): the core checks key kinds for value writes, not for actions, so a write by
        // field handle can carry any key. An action runs only with its kind's own key kind; on a world-keyed kind a missing
        // key is the world key; an entity, character, item or pet key of 0 names nothing
        KilnGateKey key = *key_in;
        if (key.kind == KILN_GATE_KEY_NONE && key_kind_ == KILN_GATE_KEY_WORLD) key = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0};
        const bool zero = key.a == 0 && (key.kind == KILN_GATE_KEY_ENTITY || key.kind == KILN_GATE_KEY_CHARACTER ||
                                         key.kind == KILN_GATE_KEY_ITEM || key.kind == KILN_GATE_KEY_PET);
        if ((key_kind_ && key.kind != key_kind_) || key.kind == KILN_GATE_KEY_NONE || zero) {
            answer(out, KILN_GATE_REFUSED, "gate:no_key: this action takes its registry's key kind " + std::to_string(key_kind_) +
                                               " (got kind " + std::to_string(key.kind) + (zero ? ", id 0)" : ")"));
            return KILN_OK;
        }
        uint32_t index = count_;
        for (uint32_t i = 0; i < count_; ++i)
            if (descs_[i].field == w->field) { index = i; break; }
        if (index == count_) {
            answer(out, KILN_GATE_REFUSED, "gate:unmapped: no such action of this registry");
            return KILN_OK;
        }
        Call c(descs_[index], index, key, *w);
        std::string why;
        uint64_t elapsed = 0;
        if (!parse(descs_[index], sv(w->json), &c.args, &why)) {
            c.refuse(why);
        } else if (!handlers_[index].fn) {
            c.refuse("gate:unmapped: " + std::string(sv(descs_[index].name)) + " has no handler on this build");
        } else {
            // timed: a handler runs inside the Gate's turn (the store names one that takes more than the turn's budget)
            const auto t0 = std::chrono::steady_clock::now();
            handlers_[index].fn(handlers_[index].user, c);
            elapsed = static_cast<uint64_t>(
                std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now() - t0).count());
        }
        if (c.receipt.size() > kMaxReceipt) c.receipt = "{\"cut\":true}";
        out->before = c.before;
        out->after = c.after;
        answer(out, c.outcome, c.reason);
        record(index, w->ticket, w->owner, key, w->step, c.outcome, 0, sv(w->json), c.receipt, c.reason, sv(w->source), elapsed);
        if (c.outcome == KILN_GATE_PENDING && c.pending_recorded)
            c.pending_recorded(handlers_[index].user, c.pending_id);
        return KILN_OK;
    }

    // a PENDING call's answer, when the game finished it: kiln.internal.gate complete() and its record
    KilnResult complete(const KilnGateInternalApi* gate, uint64_t ticket, uint32_t index, KilnOwner owner,
                        const KilnGateKey& key, uint64_t step, uint32_t outcome, std::string_view receipt,
                        std::string_view reason) {
        if (!gate || !ticket || index >= count_) return KILN_ERR_INVALID_ARGUMENT;
        KilnGateResult r{};
        r.size = sizeof r;
        r.ticket = ticket;
        r.step = step;
        r.field = field_of(index);
        answer(&r, outcome, reason);
        // the second of two answers goes nowhere, as the Gate says of an ended ticket; whatever else the store says, the Gate
        // decides
        if (record(index, ticket, owner, key, step, outcome, KILN_GATE_ACTION_COMPLETION, {}, receipt.size() > kMaxReceipt ? "{\"cut\":true}" : receipt, reason, {}) ==
            KILN_GATE_ACTION_ERR_ANSWERED)
            return KILN_ERR_NOT_FOUND;
        return gate->complete(ticket, &r);
    }

    // an action the binder performed itself (an old API's immediate call for a generation-0 mod): recorded, not queued
    void noted(KilnOwner owner, uint32_t index, const KilnGateKey& key, uint64_t step, std::string_view arguments,
               std::string_view receipt, std::string_view source, uint32_t outcome = KILN_GATE_APPLIED,
               std::string_view reason = {}) {
        if (index >= count_) return;
        record(index, 0, owner, key, step, outcome, KILN_GATE_ACTION_NOTED, arguments, receipt, reason, source);
    }

private:
    static void answer(KilnGateResult* out, uint32_t outcome, std::string_view reason) {
        out->outcome = outcome;
        const size_t n = std::min(reason.size(), sizeof out->reason - 1);
        if (n) std::memcpy(out->reason, reason.data(), n);  // an empty string_view's data() may be null (UBSan)
        out->reason[n] = '\0';
    }
    KilnResult record(uint32_t index, uint64_t ticket, KilnOwner owner, const KilnGateKey& key, uint64_t step, uint32_t outcome,
                      uint32_t flags, std::string_view args, std::string_view receipt, std::string_view reason,
                      std::string_view source, uint64_t elapsed_ns = 0) {
        if (!internal_ || !first_field_) return KILN_ERR_UNAVAILABLE;
        KilnGateActionRecord r{};
        r.size = sizeof r;
        r.field = field_of(index);
        r.ticket = ticket;
        r.owner = owner;
        r.key = key;
        r.step = step;
        r.outcome = outcome;
        r.flags = flags;
        r.arguments = ks(args);
        r.receipt = ks(receipt);
        r.reason = ks(reason);
        r.source = ks(source);
        r.elapsed_ns = elapsed_ns;
        return internal_->record(&r);
    }

    struct H {
        Handler fn = nullptr;
        void* user = nullptr;
    };
    const KilnGateActionDesc* descs_;
    uint32_t count_;
    std::vector<H> handlers_;
    const KilnGateActionsInternalApi* internal_ = nullptr;
    uint32_t first_field_ = 0;
    uint32_t key_kind_ = 0;  // the kind's KILN_GATE_KEY_* (attach); 0 before it: no key check
};

}  // namespace kiln::gate::actions
