// SPDX-License-Identifier: MIT
// gate: binder petState (the Gate's instance kind of one pet's and one tame attempt's live state; DESIGN 2.3, lane G7)
//
// The petState binder, portable (no game memory: every value is Kiln's own). Kiln.Pets and Kiln.Taming are managed and own
// the records; managed code registers no binder, so the kind lives here, in kiln.pets (kiln-creature-control.dll), and:
//  - answers reads from what Kiln.Pets and Kiln.Taming publish (kiln.pets state_publish: a JSON document of the pets and
//    attempts that changed); kiln.pets never calls managed code;
//  - keeps taming.heldRefunds itself (a LIST field, KILN_GATE_F_RESTORE): Kiln.Taming writes it through the Gate (list ops
//    {"set": [...]} / {"clear": true}), the Gate saves it with the world (G1b's gate/ bundles) and hands it back at the
//    next load (BIND_ONCE | BIND_F_SAVED, the whole list); Kiln.Taming reads it back with read_json;
//  - keeps every row for one server world: a host that leaves its world and hosts another (or the same one again) in this
//    process starts them anew at the new world's session, as the Gate's own cells do (the held refunds come back only from
//    that world's save, the pets only from what is published in it);
//  - counts Kiln.Pets' requests (summon, dismiss, command, revive, release) as noted actions of the asking mod
//    (kiln.pets state_noted: G10's action records, never journaled).
// Keys: KILN_GATE_KEY_PET, a = the 64-bit folding of the record's 128-bit id (pet or tame attempt), b = 0 (the text form
// "pet:<a>" is G1b's persistent key as it is). Threads: publish and read on any thread (a leaf mutex); the Gate's write
// callback on the server tick thread at the turn.
#pragma once
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "../../core/src/gate_actions.h"
#include "../../core/src/gate_internal.h"
#include "../../core/src/gate_schema.g.h"
#include "nlohmann/json.hpp"

namespace kcc::petstate {

// A 128-bit record id (a GUID's 16 bytes as two little-endian words, as Kiln.Pets' KilnPetId128) folded to the key's word
inline uint64_t fold(uint64_t lo, uint64_t hi) {
    const uint64_t k = lo ^ (hi * 0x9E3779B97F4A7C15ull);
    return k ? k : 1;  // never 0 (the Gate's "no key")
}
// "1a2b...-....": a GUID's text (D format, 36 characters) -> its two words as .NET lays the bytes out
inline bool guid_words(std::string_view t, uint64_t* lo, uint64_t* hi) {
    if (t.size() != 36 || t[8] != '-' || t[13] != '-' || t[18] != '-' || t[23] != '-') return false;
    auto hx = [&](size_t at, size_t n, uint64_t* out) {
        uint64_t v = 0;
        for (size_t i = at; i < at + n; ++i) {
            const char c = t[i];
            const int d = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
            if (d < 0) return false;
            v = v << 4 | static_cast<uint64_t>(d);
        }
        *out = v;
        return true;
    };
    uint64_t a = 0, b = 0, c = 0, d = 0, e = 0;
    if (!hx(0, 8, &a) || !hx(9, 4, &b) || !hx(14, 4, &c) || !hx(19, 4, &d) || !hx(24, 12, &e)) return false;
    // .NET's byte order: a, b, c little-endian; d and e as written
    uint8_t bytes[16];
    for (int i = 0; i < 4; ++i) bytes[i] = static_cast<uint8_t>(a >> (8 * i));
    for (int i = 0; i < 2; ++i) bytes[4 + i] = static_cast<uint8_t>(b >> (8 * i));
    for (int i = 0; i < 2; ++i) bytes[6 + i] = static_cast<uint8_t>(c >> (8 * i));
    bytes[8] = static_cast<uint8_t>(d >> 8), bytes[9] = static_cast<uint8_t>(d);
    for (int i = 0; i < 6; ++i) bytes[10 + i] = static_cast<uint8_t>(e >> (8 * (5 - i)));
    std::memcpy(lo, bytes, 8);
    std::memcpy(hi, bytes + 8, 8);
    return true;
}
inline bool key_of_text(std::string_view t, uint64_t* a) {
    uint64_t lo = 0, hi = 0;
    if (guid_words(t, &lo, &hi)) {
        *a = fold(lo, hi);
        return true;
    }
    if (t.empty() || t.size() > 20) return false;
    uint64_t v = 0;
    for (char c : t) {
        if (c < '0' || c > '9') return false;
        v = v * 10 + static_cast<uint64_t>(c - '0');
    }
    *a = v;
    return v != 0;
}

class Binder {
public:
    Binder() {
        using namespace kiln::gate::schema;
        fields_.assign(kPetStateFields, kPetStateFields + kPetStateFieldCount);
        for (KilnGateFieldDesc& d : fields_) {
            const std::string_view n(d.name.ptr, d.name.len);
            names_.emplace_back(n);
            // the held refunds are this binder's own value: the Gate writes a saved one back at the load (G1b, F_RESTORE)
            if (n == "taming.heldRefunds") d.flags |= KILN_GATE_F_RESTORE, refunds_ = static_cast<uint32_t>(names_.size() - 1);
        }
        desc_.size = sizeof desc_;
        desc_.space = KILN_GATE_SPACE_INST;
        desc_.registry = KilnStr{kPetStateRegistry, sizeof kPetStateRegistry - 1};
        desc_.fields = fields_.data();
        desc_.field_count = static_cast<uint32_t>(fields_.size());
        desc_.key_kind = kPetStateKey;
        desc_.world_kind = KILN_WORLD_SERVER;
        desc_.side = kPetStateSide;
        desc_.hold_point = KILN_GATE_POINT_PRE;
        desc_.flags = KILN_GATE_KIND_READ_ANY_THREAD;
        desc_.user = this;
        desc_.resolve_key = &s_resolve_key;
        desc_.format_key = &s_format_key;
        desc_.read = &s_read;
        desc_.read_json = &s_read_json;
        desc_.write = &s_write;
        desc_.action = &s_action;
    }
    const KilnGateKindDesc& desc() const { return desc_; }
    kiln::gate::actions::Table& actions() { return table_; }
    uint32_t index_of(std::string_view name) const {
        for (uint32_t i = 0; i < names_.size(); ++i)
            if (names_[i] == name) return i;
        return UINT32_MAX;
    }

    // Kiln.Pets' and Kiln.Taming's published state: {"pets": [{"id": "<guid>", "summoned": b, "order": 0..2, "downed": b,
    // "level": n, "health": n, "healthMax": n}], "attempts": [{"id": "<guid>", "progress": n, "steps": n}],
    // "gone": ["<guid>", ...]}. Members left out keep their values. false: not that document (why says what).
    bool publish(std::string_view text, std::string* why) {
        const nlohmann::json j = nlohmann::json::parse(text.begin(), text.end(), nullptr, false);
        if (!j.is_object()) return fail(why, "not a JSON object");
        const uint64_t world = world_now();
        std::lock_guard l(mu_);
        if (!same_world(world)) return true;  // a document of a world that ended goes nowhere
        auto rows = [&](const char* list, auto&& each) -> bool {
            auto it = j.find(list);
            if (it == j.end()) return true;
            if (!it->is_array()) return fail(why, std::string(list) + " is not a list");
            for (const auto& r : *it) {
                uint64_t a = 0;
                if (!r.is_object() || !r.contains("id") || !r["id"].is_string() || !key_of_text(r["id"].get<std::string>(), &a))
                    return fail(why, std::string(list) + ": a row without its id (a GUID)");
                if (rows_.size() >= kMaxRows && !rows_.count(a)) return fail(why, "more than 65,536 pets and attempts");
                each(rows_[a], r);
            }
            return true;
        };
        auto num = [](const nlohmann::json& r, const char* k, int64_t* v) {
            if (r.contains(k) && r[k].is_number()) *v = r[k].get<int64_t>();
            else if (r.contains(k) && r[k].is_boolean()) *v = r[k].get<bool>() ? 1 : 0;
        };
        const bool ok = rows("pets", [&](Row& row, const nlohmann::json& r) {
                            row.pet = true;
                            num(r, "summoned", &row.summoned), num(r, "order", &row.order), num(r, "downed", &row.downed);
                            num(r, "level", &row.level), num(r, "health", &row.health), num(r, "healthMax", &row.health_max);
                        }) &&
                        rows("attempts", [&](Row& row, const nlohmann::json& r) {
                            row.attempt = true;
                            num(r, "progress", &row.progress), num(r, "steps", &row.steps);
                        });
        if (!ok) return false;
        if (auto g = j.find("gone"); g != j.end() && g->is_array())
            for (const auto& id : *g) {
                uint64_t a = 0;
                if (id.is_string() && key_of_text(id.get<std::string>(), &a)) {
                    auto it = rows_.find(a);
                    if (it != rows_.end() && it->second.refunds.empty()) rows_.erase(it);  // a held refund outlives its attempt
                    else if (it != rows_.end()) it->second.pet = it->second.attempt = false;
                }
            }
        return true;
    }
    size_t rows() {
        std::lock_guard l(mu_);
        return rows_.size();
    }
    // the server world's session now (kiln.pets' server_epoch: 0 while none runs or one is being destroyed). Set once at the
    // registration, before any turn; without it the rows stay for the process
    void epoch_from(uint64_t (*epoch)()) {
        std::lock_guard l(mu_);
        epoch_ = epoch;
    }

private:
    struct Row {
        bool pet = false, attempt = false;
        int64_t summoned = 0, order = 0, downed = 0, level = 1, health = 0, health_max = 0, progress = 0, steps = 0;
        std::string refunds;                       // taming.heldRefunds: the list (JSON array text); "" = []
        std::map<KilnOwner, std::string> before;  // each owner's list before its first op (its revert)
    };
    static constexpr size_t kMaxRows = 65536;
    static constexpr size_t kMaxList = 64 * 1024;  // a list is shorter: the Gate reads (and saves) 65,535 bytes at most

    // The server world's session now (0 while none runs or one is being destroyed, and without epoch_from). Not under mu_
    uint64_t world_now() {
        uint64_t (*e)() = nullptr;
        {
            std::lock_guard l(mu_);
            e = epoch_;
        }
        return e ? e() : 0;
    }
    // Every row is one server world's. The binder lives as long as the process, so a host that leaves its world and hosts
    // another, or the same one again, starts them anew at the first call of the new session (a read, a write, a publish):
    // the new world reads only what its own save hands back (BIND_F_SAVED, a turn of that session) and what is published in
    // it. Session 0 (no world for a moment) changes nothing. An older session than the rows' (sessions only go forward: a call
    // on another thread that read the session before the newer one began) is a call of a world that ended: false, and the
    // caller neither changes nor reads the newer world's rows (a late write or publish would carry the ended world's list or
    // pets into it). Under mu_
    bool same_world(uint64_t world) {
        if (world < world_) return !world;
        if (world == world_) return true;
        if (world_) rows_.clear();
        world_ = world;
        return true;
    }

    static bool fail(std::string* why, std::string w) {
        if (why) *why = std::move(w);
        return false;
    }
    static Binder* self(void* u) { return static_cast<Binder*>(u); }

    static KilnResult KILN_CALL s_resolve_key(void*, KilnStr text, KilnGateKey* out) {
        if (!out || !text.ptr || text.len < 5 || std::string_view(text.ptr, 4) != "pet:") return KILN_ERR_NOT_FOUND;
        uint64_t a = 0;
        if (!key_of_text(std::string_view(text.ptr + 4, text.len - 4), &a)) return KILN_ERR_NOT_FOUND;
        *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_PET, a, 0};
        return KILN_OK;
    }
    static KilnResult KILN_CALL s_format_key(void*, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
        char t[32];
        const int n = std::snprintf(t, sizeof t, "pet:%llu", static_cast<unsigned long long>(key ? key->a : 0));
        if (len) *len = static_cast<size_t>(n);
        if (!buf || cap <= static_cast<size_t>(n)) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, t, static_cast<size_t>(n) + 1);
        return KILN_OK;
    }
    static KilnContentValue cv(uint32_t type, int64_t v) {
        KilnContentValue c{};
        c.type = type == KILN_REGISTRY_TYPE_BOOL ? KILN_CV_BOOL : KILN_CV_INT;
        c.i = type == KILN_REGISTRY_TYPE_BOOL ? (v != 0) : v;
        c.f = static_cast<double>(c.i);
        return c;
    }
    static KilnResult KILN_CALL s_read(void* u, const KilnGateKey* key, uint32_t field, KilnContentValue* out) {
        Binder& b = *self(u);
        if (!key || !out || field >= b.names_.size()) return KILN_ERR_INVALID_ARGUMENT;
        const uint64_t world = b.world_now();
        std::lock_guard l(b.mu_);
        if (!b.same_world(world)) return KILN_ERR_NOT_FOUND;  // a world that ended: nothing of it is here
        auto it = b.rows_.find(key->a);
        if (it == b.rows_.end()) return KILN_ERR_NOT_FOUND;
        const Row& r = it->second;
        const std::string& n = b.names_[field];
        const uint32_t t = b.fields_[field].type;
        if ((n == "summoned" || n == "order" || n == "downed" || n == "level" || n == "health" || n == "healthMax") && !r.pet)
            return KILN_ERR_NOT_FOUND;
        if ((n == "taming.progress" || n == "taming.steps") && !r.attempt) return KILN_ERR_NOT_FOUND;
        if (n == "summoned") *out = cv(t, r.summoned);
        else if (n == "order") *out = cv(t, r.order);
        else if (n == "downed") *out = cv(t, r.downed);
        else if (n == "level") *out = cv(t, r.level);
        else if (n == "health") *out = cv(t, r.health);
        else if (n == "healthMax") *out = cv(t, r.health_max);
        else if (n == "taming.progress") *out = cv(t, r.progress);
        else if (n == "taming.steps") *out = cv(t, r.steps);
        else return KILN_ERR_UNAVAILABLE;  // a list or an action: read_json
        return KILN_OK;
    }
    static KilnResult KILN_CALL s_read_json(void* u, const KilnGateKey* key, uint32_t field, char* buf, size_t cap, size_t* len) {
        Binder& b = *self(u);
        if (!key || !len || field != b.refunds_) return KILN_ERR_INVALID_ARGUMENT;
        std::string text;
        const uint64_t world = b.world_now();
        {
            std::lock_guard l(b.mu_);
            auto it = b.same_world(world) ? b.rows_.find(key->a) : b.rows_.end();  // a world that ended: none of it here
            text = it == b.rows_.end() || it->second.refunds.empty() ? "[]" : it->second.refunds;
        }
        *len = text.size();
        if (!buf || cap < text.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, text.c_str(), text.size() + 1);
        return KILN_OK;
    }
    static void refuse(KilnGateResult* out, const char* why) {
        out->outcome = KILN_GATE_REFUSED;
        std::snprintf(out->reason, sizeof out->reason, "%s", why);
    }
    // the list ops of taming.heldRefunds: {"set": [...]} or {"clear": true}; with BIND_F_SAVED the whole list (an array)
    static bool apply_ops(std::string_view json, bool whole, std::string* list, std::string* why) {
        const nlohmann::json j = nlohmann::json::parse(json.begin(), json.end(), nullptr, false);
        if (whole) {
            if (!j.is_array()) return fail(why, "gate:not_exact: a saved list is a JSON array");
            *list = j.empty() ? std::string() : j.dump();
            return true;
        }
        if (!j.is_object()) return fail(why, "gate:not_exact: list ops are {\"set\": [...]} or {\"clear\": true}");
        if (j.contains("clear") && j["clear"] == true && j.size() == 1) {
            list->clear();
            return true;
        }
        if (j.contains("set") && j["set"].is_array() && j.size() == 1) {
            for (const auto& e : j["set"])
                if (!e.is_object()) return fail(why, "gate:not_exact: each held refund is a JSON object");
            *list = j["set"].empty() ? std::string() : j["set"].dump();
            return true;
        }
        return fail(why, "gate:not_exact: list ops are {\"set\": [...]} or {\"clear\": true}");
    }
    static KilnResult KILN_CALL s_write(void* u, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
        Binder& b = *self(u);
        if (!key || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
        if (w->field != b.refunds_) {
            refuse(out, "gate:read_only: Kiln.Pets and Kiln.Taming publish petState (its actions are Kiln.Pets' requests)");
            return KILN_OK;
        }
        const std::string_view json(w->json.ptr ? w->json.ptr : "", w->json.len);
        const bool saved = (w->flags & KILN_GATE_BIND_F_SAVED) != 0;
        const uint64_t world = b.world_now();  // a saved list too: it is the new world's, after that world's rows start anew
        std::lock_guard l(b.mu_);
        if (!b.same_world(world)) {  // a late write of a world that ended: never into the newer world's rows
            refuse(out, "gate:no_key: the server world this write was for has ended");
            return KILN_OK;
        }
        if (!b.rows_.count(key->a) && b.rows_.size() >= kMaxRows) {
            refuse(out, "gate:queue_full: more than 65,536 pets and attempts");
            return KILN_OK;
        }
        Row& r = b.rows_[key->a];
        std::string next = r.refunds, why;
        switch (w->bind) {
            case KILN_GATE_BIND_ONCE:
                if (!apply_ops(json, saved, &next, &why)) {
                    refuse(out, why.c_str());
                    return KILN_OK;
                }
                if (next.size() >= kMaxList) {
                    refuse(out, "gate:range: the held refunds are 64 KiB of JSON or more");
                    return KILN_OK;
                }
                if (w->owner && !saved && !r.before.count(w->owner)) r.before[w->owner] = r.refunds;
                r.refunds = std::move(next);
                break;
            case KILN_GATE_BIND_REVERT:
                if (saved) {
                    if (!apply_ops(json, true, &next, &why)) {
                        refuse(out, why.c_str());
                        return KILN_OK;
                    }
                    r.refunds = std::move(next);
                } else if (auto it = r.before.find(w->owner); it != r.before.end()) {
                    r.refunds = it->second;
                    r.before.erase(it);
                } else {
                    refuse(out, "gate:read_only: this owner changed nothing here");
                    return KILN_OK;
                }
                break;
            default:
                refuse(out, "gate:read_only: taming.heldRefunds takes list ops");
                return KILN_OK;
        }
        out->outcome = KILN_GATE_APPLIED;
        return KILN_OK;
    }
    static KilnResult KILN_CALL s_action(void* u, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
        return self(u)->table_.dispatch(key, w, out);  // no handler: Gate calls of Kiln.Pets' requests are unproven
    }

    std::vector<KilnGateFieldDesc> fields_;
    std::vector<std::string> names_;
    uint32_t refunds_ = UINT32_MAX;
    KilnGateKindDesc desc_{};
    kiln::gate::actions::Table table_{kiln::gate::schema::kPetStateActions, kiln::gate::schema::kPetStateActionCount};
    std::mutex mu_;
    std::map<uint64_t, Row> rows_;
    uint64_t (*epoch_)() = nullptr;  // kiln.pets' server_epoch (epoch_from), set once at the registration
    uint64_t world_ = 0;             // the server world's session the rows are of (0: none yet; under mu_)
};

}  // namespace kcc::petstate
