// SPDX-License-Identifier: MIT
// gate: binder petState (the Gate's instance kind of one pet's and one tame attempt's live state; DESIGN 2.3, lane G7)
//
// The petState binder, portable (no game memory: every value is Kiln's own). Kiln.Pets and Kiln.Taming are managed and own
// the records; managed code registers no binder, so the kind lives here, in kiln.pets (kiln-creature-control.dll), and:
//  - answers reads from what Kiln.Pets and Kiln.Taming publish (kiln.pets state_publish: a JSON document of the pets and
//    attempts that changed); kiln.pets never calls managed code;
//  - keeps taming.heldRefunds itself (a LIST field, KILN_GATE_F_RESTORE): Kiln.Taming writes it through the Gate (list ops
//    {"set": [...]} / {"clear": true}), the Gate saves it with the world (G1b's gate/ bundles) and hands it back at the
//    next load (BIND_ONCE | BIND_F_SAVED, the whole list); Kiln.Taming reads it back with read_json. A removed mod's revert
//    (BIND_REVERT) takes back that mod's own list ops: by mod name, not by owner, as the Gate's own list row is (a hot
//    reload gives the mod a new owner, whose removal takes back what the old one changed too), and only its ops, so what
//    other mods changed later stays (gate_players' ledger per element, ../players/gate_ledger.h). Those books keep 65,536
//    elements of one list at most (memory): a write past them still goes to the list (a player's held refunds never go
//    unsaved for another mod's churn), what it changes past them is not taken back at its mod's removal, and kiln.log
//    names the mod and the list once;
//  - keeps every row for one server world: a host that leaves its world and hosts another (or the same one again) in this
//    process starts them anew at the new world's session, as the Gate's own cells do (the held refunds come back only from
//    that world's save, the pets only from what is published in it);
//  - since 1.0 (R2-4 F3) also keeps, per row, the held refunds the session's load handed back (BIND_ONCE | F_SAVED), and
//    serves that copy to Kiln.Taming alone (kiln.internal.pets.state, kiln_pets_state_internal.h: no Gate key, no public
//    table): a Kiln.Taming write the Gate applies in the same turn, after the restore, replaces the whole list, so the
//    field alone can lose the saved list before anything read it;
//  - counts Kiln.Pets' requests (summon, dismiss, command, revive, release) as noted actions of the asking mod
//    (kiln.pets state_noted: G10's action records, never journaled);
//  - since 1.0, serves the same five as Gate requests: each handler checks the call at the turn (its key names one pet,
//    by the full id Kiln.Pets published or the one the request names; the request's members) and answers PENDING; Kiln.Pets
//    takes the call at its own tick (take: kiln.pets state_take) and runs it as the Kiln.Pets request a mod makes, then
//    answers it once (answer: state_answer -> Table::complete). The direct requests stay noted, never also a Gate call.
// Keys: KILN_GATE_KEY_PET, a = the 64-bit folding of the record's 128-bit id (pet or tame attempt), b = 0 (the text form
// "pet:<a>" is G1b's persistent key as it is). Threads: publish and read on any thread (a leaf mutex); the Gate's write
// and action callbacks on the server tick thread at the turn; take, answer and pre on the server tick thread, outside the
// turn. No Gate call is made under the binder's mutex.
#pragma once
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <tuple>
#include <unordered_map>
#include <utility>
#include <vector>

#include "../../core/src/gate_actions.h"
#include "../../core/src/gate_internal.h"
#include "../../core/src/gate_schema.g.h"
#include "../players/gate_ledger.h"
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
// The two words -> the GUID's text (D format, lower case), as .NET's Guid.ToString("D") writes it (guid_words' inverse)
inline std::string guid_text(uint64_t lo, uint64_t hi) {
    uint8_t b[16];
    std::memcpy(b, &lo, 8);
    std::memcpy(b + 8, &hi, 8);
    char t[40];
    std::snprintf(t, sizeof t, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", b[3], b[2], b[1], b[0], b[5],
                  b[4], b[7], b[6], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
    return t;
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
        for (uint32_t i = 0; i < kiln::gate::schema::kPetStateActionCount; ++i) table_.on(i, &s_request, this);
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
                Row& row = rows_[a];
                identify(row, r["id"].get<std::string>());
                each(row, r);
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
                    // a held refund outlives its attempt, and so do the mods' list ops a removal takes back and the saved list
                    if (it != rows_.end() && it->second.refunds.empty() && it->second.layers.empty() && !it->second.has_saved)
                        rows_.erase(it);
                    else if (it != rows_.end()) it->second.pet = it->second.attempt = it->second.has_id = it->second.clash = false;
                }
            }
        return true;
    }
    size_t rows() {
        std::lock_guard l(mu_);
        return rows_.size();
    }

    // kiln.internal.pets.state saved_list (kiln_pets_state_internal.h): the held refunds the load of the server world session
    // now handed back for this key (a JSON array, "[]" when empty). NOT_FOUND: none yet in this session, no session (0), or
    // the call read an older session than the rows'. Any thread: the session is read before the lock, as every entry point
    // does, and the rows of a newer one start anew first
    KilnResult saved_list(uint64_t key, char* buf, size_t cap, size_t* len) {
        if (!len) return KILN_ERR_INVALID_ARGUMENT;
        *len = 0;
        std::string text;
        const uint64_t world = world_now();
        {
            std::lock_guard l(mu_);
            if (!world || !same_world(world)) return KILN_ERR_NOT_FOUND;  // no world, or one that ended: no copy of it here
            auto it = rows_.find(key);
            if (it == rows_.end() || !it->second.has_saved) return KILN_ERR_NOT_FOUND;
            text = it->second.saved.empty() ? "[]" : it->second.saved;
        }
        *len = text.size();
        if (!buf || cap < text.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, text.c_str(), text.size() + 1);
        return KILN_OK;
    }

    // ---- Gate requests (since 1.0): petState's five actions, run by Kiln.Pets ----

    // gate: the core's kiln.internal.gate (its complete() answers a pending call; owner_info tells a revoked owner); epoch:
    // the server world's session now (0: none). Without both, a request is refused at its turn.
    void serve(const KilnGateInternalApi* gate, uint64_t (*epoch)()) {
        std::lock_guard l(mu_);
        gate_ = gate;
        epoch_ = epoch;
    }

    // Each Pre of the server tick: a call of a world that ended, or one nobody took within kTakePres Pres, is answered
    // DROPPED; a handed-out call never answered after the Gate's 10 minutes is forgotten (the Gate made it UNCERTAIN).
    void pre(uint64_t epoch, uint64_t step) {
        const uint64_t now = ++pres_;
        step_ = step;
        if (epoch > world_.load(std::memory_order_relaxed)) {  // a new server world's first Pre at the latest
            std::lock_guard l(mu_);
            (void)same_world(epoch);  // a newer world: always true; it starts the new world's rows
        }
        if (waiting_.load(std::memory_order_acquire) == 0 && taken_count_.load(std::memory_order_acquire) == 0) return;
        std::vector<std::pair<Wait, const char*>> drops;
        {
            std::lock_guard l(mu_);
            for (auto it = ready_.begin(); it != ready_.end();) {
                const char* why = it->epoch != epoch ? "gate:stale_key: the server world's session ended before Kiln.Pets took the request"
                                  : now - it->born > kTakePres ? "gate:unavailable: Kiln.Pets took no request for 600 steps (is its managed service running?)"
                                                               : nullptr;
                if (!why) {
                    ++it;
                    continue;
                }
                drops.emplace_back(std::move(*it), why);
                it = ready_.erase(it);
            }
            waiting_.store(ready_.size(), std::memory_order_release);
            const auto old = std::chrono::steady_clock::now() - kTakenKeep;
            for (auto it = taken_.begin(); it != taken_.end();) it = it->second.taken < old ? taken_.erase(it) : std::next(it);
            taken_count_.store(taken_.size(), std::memory_order_release);
        }
        for (auto& [w, why] : drops) settle(w, KILN_GATE_DROPPED, {}, why);
    }

    // Kiln.Pets takes the waiting calls (oldest first; as many as fit in buf) as one JSON array; see kiln_pets.h state_take.
    KilnResult take(uint64_t epoch, char* buf, size_t cap, size_t* len) {
        if (!len) return KILN_ERR_INVALID_ARGUMENT;
        *len = 0;
        if (!buf) cap = 0;
        last_take_.store(pres_.load(std::memory_order_relaxed), std::memory_order_relaxed);
        taker_.store(true, std::memory_order_relaxed);
        if (buf && cap) buf[0] = '\0';
        if (waiting_.load(std::memory_order_acquire) == 0) return KILN_OK;
        std::vector<Wait> batch;
        {
            std::lock_guard l(mu_);
            batch.assign(std::make_move_iterator(ready_.begin()), std::make_move_iterator(ready_.end()));
            ready_.clear();
            waiting_.store(0, std::memory_order_release);
        }
        // checked outside the binder's lock (owner_info takes the Gate's owner lock)
        std::vector<std::pair<Wait, const char*>> drops;
        std::vector<Wait> keep;
        for (Wait& w : batch) {
            if (w.epoch != epoch) drops.emplace_back(std::move(w), "gate:stale_key: the server world's session ended before Kiln.Pets took the request");
            else if (revoked(w.owner)) drops.emplace_back(std::move(w), "gate:revoked: its owner was revoked before Kiln.Pets took the request");
            else keep.push_back(std::move(w));
        }
        std::string out = "[";
        size_t n = 0;
        KilnResult rc = KILN_OK;
        for (; n < keep.size(); ++n) {
            const std::string one = keep[n].json();
            if (out.size() + (n ? 1 : 0) + one.size() + 2 > cap) {  // the closing ] and the NUL
                if (n == 0) *len = one.size() + 2, rc = KILN_ERR_BUFFER_TOO_SMALL;
                break;
            }
            if (n) out += ',';
            out += one;
        }
        if (n) {
            out += ']';
            std::memcpy(buf, out.c_str(), out.size() + 1);
            *len = out.size();
        }
        {
            std::lock_guard l(mu_);
            for (size_t i = keep.size(); i > n; --i) ready_.push_front(std::move(keep[i - 1]));  // not handed out: first next time
            for (size_t i = 0; i < n; ++i) {
                keep[i].taken = std::chrono::steady_clock::now();
                const uint64_t ticket = keep[i].ticket;
                taken_[ticket] = std::move(keep[i]);
            }
            waiting_.store(ready_.size(), std::memory_order_release);
            taken_count_.store(taken_.size(), std::memory_order_release);
        }
        for (auto& [w, why] : drops) settle(w, KILN_GATE_DROPPED, {}, why);
        return rc;
    }

    // Kiln.Pets' answer to a call it took (once); see kiln_pets.h state_answer.
    KilnResult answer(uint64_t ticket, uint32_t outcome, std::string_view receipt, std::string_view reason) {
        if (!ticket || (outcome != KILN_GATE_APPLIED && outcome != KILN_GATE_REFUSED && outcome != KILN_GATE_DROPPED))
            return KILN_ERR_INVALID_ARGUMENT;
        if (!receipt.empty()) {
            const nlohmann::json r = nlohmann::json::parse(receipt.begin(), receipt.end(), nullptr, false);
            if (!r.is_object()) return KILN_ERR_INVALID_ARGUMENT;
        }
        Wait w;
        {
            std::lock_guard l(mu_);
            auto it = taken_.find(ticket);
            if (it == taken_.end()) return KILN_ERR_NOT_FOUND;
            w = std::move(it->second);
            taken_.erase(it);
            taken_count_.store(taken_.size(), std::memory_order_release);
        }
        std::string why(reason);
        if (outcome == KILN_GATE_REFUSED && why.empty()) why = "gate:refused: Kiln.Pets refused it";
        if (outcome == KILN_GATE_DROPPED && why.empty()) why = "gate:stale_key: Kiln.Pets dropped it (the world or the pet moved on)";
        if (outcome == KILN_GATE_APPLIED) why.clear();  // applied as asked: no reason
        return settle(w, outcome, receipt, why);
    }

    // kiln.log (kiln.pets' logf, a warning): a line the binder writes, never under its lock. Set once at the registration
    void log_to(void (*fn)(const char*)) {
        std::lock_guard l(mu_);
        log_ = fn;
    }

    // waiting for Kiln.Pets / handed out and not answered (tests and the report)
    size_t waiting() const { return waiting_.load(std::memory_order_acquire); }
    size_t taken() const { return taken_count_.load(std::memory_order_acquire); }

private:
    // one element of the held refunds: how many the list holds, before the first mod's op and after each (gate_players' ledger)
    using Ledger = kiln::gate_players::ledger::Entry;
    struct Row {
        bool pet = false, attempt = false;
        int64_t summoned = 0, order = 0, downed = 0, level = 1, health = 0, health_max = 0, progress = 0, steps = 0;
        std::string refunds;  // taming.heldRefunds: the list (JSON array text); "" = []
        // the list the session's load handed back (BIND_ONCE | F_SAVED), as taken ("" = []; under kMaxList, as every list):
        // kept whatever is written to the list later, for Kiln.Taming's saved_list; has_saved: one came in this session
        std::string saved;
        bool has_saved = false;
        // the mods' list ops of it, for their removals: each mod's layer (by mod name), and for each element (its JSON text)
        // a mod's op changed, how many the list held before the first such op and each mod's change of that count since.
        // An element no mod's removal would change is not kept
        std::map<std::string, uint64_t> layers;
        std::map<std::string, Ledger> held;
        std::set<std::string> past_books;  // mods whose write went past kMaxHeld here (each named once in kiln.log)
        // the full 128-bit id published under this key (a pet's or an attempt's); clash: another id folded to it too
        uint64_t lo = 0, hi = 0;
        bool has_id = false, clash = false;
    };
    // One Gate request of petState's actions, from its turn until Kiln.Pets answers it
    struct Wait {
        uint64_t ticket = 0, epoch = 0, born = 0;
        uint32_t index = 0;
        KilnOwner owner = 0;
        KilnGateKey key{};
        bool client = false;       // Kiln.Network holds the pet and owner the server mod answered for
        std::string pet;           // the full pet id, GUID text
        nlohmann::json request;    // the request's checked members
        std::chrono::steady_clock::time_point taken{};
        std::string json() const {
            nlohmann::json j = nlohmann::json::object();
            j["ticket"] = std::to_string(ticket);
            j["action"] = std::string(kiln::gate::actions::sv(kiln::gate::schema::kPetStateActions[index].name));
            j["owner"] = std::to_string(owner);
            j["pet"] = pet;
            if (client) j["client"] = true;
            j["request"] = request;
            return j.dump();
        }
    };
    static constexpr size_t kMaxRows = 65536;
    static constexpr size_t kMaxList = 64 * 1024;   // a list is shorter: the Gate reads (and saves) 65,535 bytes at most
    static constexpr size_t kMaxHeld = 65536;       // elements of one list whose mods' ops are kept for their removals (past
                                                    // them a write still goes to the list; what it changes there is not kept)
    static constexpr size_t kMaxWaiting = 65536;    // requests waiting for or held by Kiln.Pets, as the Gate's world queue
    static constexpr uint64_t kTakePres = 600;      // Pres a request waits for Kiln.Pets to take it (it takes at every tick)
    static constexpr std::chrono::minutes kTakenKeep{11};  // after the Gate's 10 minutes a pending call is UNCERTAIN there

    void identify(Row& row, const std::string& text) {
        uint64_t lo = 0, hi = 0;
        if (!guid_words(text, &lo, &hi)) return;  // a key's own text names no full id
        if (row.has_id && (row.lo != lo || row.hi != hi)) row.clash = true;
        if (!row.has_id) row.lo = lo, row.hi = hi, row.has_id = true;
    }
    // The mod an owner is, as gate_players' mod_of (a revoked owner's mod is still known). Without the Gate's owner_info (a core
    // that serves no requests: serve() was not called) each owner is its own, as before 1.0. A Gate call: never under mu_
    std::string mod_of(KilnOwner owner) {
        const KilnGateInternalApi* g = nullptr;
        {
            std::lock_guard l(mu_);
            g = gate_;
        }
        KilnGateOwnerInfo i{};
        i.size = sizeof i;
        const KilnResult rc = g && g->owner_info ? g->owner_info(owner, &i) : KILN_ERR_UNAVAILABLE;
        i.mod[sizeof i.mod - 1] = '\0';
        return (rc == KILN_OK || rc == KILN_ERR_REVOKED) && i.mod[0] ? std::string(i.mod) : "owner " + std::to_string(owner);
    }
    // The server world's session now (kiln.pets' server_epoch: 0 while none runs or one is being destroyed; 0 too without
    // serve(), where the rows stay as before 1.0). A core call, not the Gate's: still never under mu_
    uint64_t world_now() {
        uint64_t (*e)() = nullptr;
        {
            std::lock_guard l(mu_);
            e = epoch_;
        }
        return e ? e() : 0;
    }
    // Every row is one server world's: what Kiln.Pets and Kiln.Taming published, the held refunds, the mods' list ops of
    // them and the list the world's load handed back (saved_list). The binder lives as long as the process, so a host that
    // leaves its world and hosts another, or the same one again, starts them anew at the first call of the new session, as
    // the Gate's own cells (world_stopping) and the taming watch do: the new world reads only what its own save hands back
    // (BIND_F_SAVED, a turn of that session) and what is published in it.
    // Session 0 (no world for a moment) changes nothing. An older session than the rows' (sessions only go forward: a call on
    // another thread that read the session before the newer one began) is a call of a world that ended: false, and the
    // caller neither changes nor reads the newer world's rows (a late write or publish would carry the ended world's list
    // or pets into it). Under mu_
    [[nodiscard]] bool same_world(uint64_t world) {
        const uint64_t was = world_.load(std::memory_order_relaxed);
        if (world < was) return !world;
        if (world == was) return true;
        if (was) rows_.clear();
        world_.store(world, std::memory_order_relaxed);
        return true;
    }

    // ---- taming.heldRefunds: each mod's list ops, per element (its JSON text), for that mod's removal ----
    // a list (JSON array text, "" = []) -> how many of each element (its text as nlohmann writes it: an object's members by name)
    static std::map<std::string, uint32_t> counts(const std::string& list) {
        std::map<std::string, uint32_t> n;
        if (list.empty()) return n;
        const nlohmann::json j = nlohmann::json::parse(list, nullptr, false);
        if (j.is_array())
            for (const auto& e : j) ++n[e.dump()];
        return n;
    }
    // no mod's removal would change the element (whichever of its mods' ops are left out, the count stays): not kept. Up to 8
    // mods on one element, as the ledger's own merging asks
    static bool settled(const Ledger& e) {
        std::vector<uint64_t> mods;
        for (const Ledger::Op& o : e.ops)
            if (o.layer && std::find(mods.begin(), mods.end(), o.layer) == mods.end()) mods.push_back(o.layer);
        if (mods.size() > 8) return false;
        for (uint32_t out = 1; out < 1u << mods.size(); ++out) {
            Ledger less = e;
            for (size_t i = 0; i < mods.size(); ++i)
                if (out >> i & 1) less.drop(mods[i]);
            if (less.due() != e.due()) return false;
        }
        return true;
    }
    // A mod's op that makes the list `next`: what it changed of each element's count, as the mod's. An element not kept yet
    // while kMaxHeld are is not kept (the op still goes to the list; its mod's removal leaves that element as it is): true
    bool by(Row& r, const std::string& mod, const std::string& next) {
        const auto was = counts(r.refunds), now = counts(next);
        std::vector<std::tuple<std::string, uint32_t, uint32_t>> moved;  // the element, how many before and after
        for (const auto& [e, n] : was)
            if (auto it = now.find(e); it == now.end() || it->second != n) moved.emplace_back(e, n, it == now.end() ? 0 : it->second);
        for (const auto& [e, n] : now)
            if (!was.count(e)) moved.emplace_back(e, 0, n);
        auto [at, made] = r.layers.try_emplace(mod, 0);
        if (made) at->second = ++layer_ids_;  // the mod's first op here (a removal with none answers "changed nothing")
        bool past = false;
        for (const auto& [e, before, after] : moved) {
            auto h = r.held.find(e);
            if (h == r.held.end()) {
                if (r.held.size() >= kMaxHeld) {
                    past = true;
                    continue;
                }
                h = r.held.try_emplace(e).first;
                h->second.base = h->second.value = before;
            }
            namespace lg = kiln::gate_players::ledger;
            if (!before) {
                // an element the list did not hold: the mod's list holds it (give: one that holds none holds it, any other
                // stays, as gate_players' list adds), and each further copy. A removal of another mod that took it then
                // puts it back once, not once more beside this mod's (each element is one paid receipt)
                h->second.by(at->second, ++ledger_seq_, lg::give(1));
                if (after > 1) h->second.by(at->second, ++ledger_seq_, lg::raise(after - 1, lg::kMost));
            } else {
                h->second.by(at->second, ++ledger_seq_, after > before ? lg::raise(after - before, lg::kMost) : lg::lower(before - after, lg::kMost));
            }
            h->second.value = after;
            if (settled(h->second)) r.held.erase(h);
        }
        return past;
    }
    // A change no mod's removal takes back (a saved list the Gate hands back at a load or puts back after a restart, a write of
    // no owner): each kept element holds what it says, under the mods' ops that were there
    static void own(Row& r, const std::string& next) {
        const auto now = counts(next);
        for (auto it = r.held.begin(); it != r.held.end();) {
            const auto n = now.find(it->first);
            it->second.seen(n == now.end() ? 0 : n->second);
            it = settled(it->second) ? r.held.erase(it) : std::next(it);
        }
    }
    // A removed mod's revert: its ops left out of every element it changed, and the list made what is left (an element it took
    // goes back at the end, one it gave goes: its last copy). One pass over the list. false: the list would not fit the Gate's
    // read (kMaxList, nothing changed)
    static bool drop(Row& r, uint64_t layer, std::string* why) {
        nlohmann::json list = r.refunds.empty() ? nlohmann::json::array() : nlohmann::json::parse(r.refunds, nullptr, false);
        if (!list.is_array()) list = nlohmann::json::array();
        std::map<std::string, Ledger> held = r.held;
        std::map<std::string, uint32_t> out, in;  // per element: copies that go (the last ones), copies put back (at the end)
        for (auto it = held.begin(); it != held.end();) {
            Ledger& e = it->second;
            if (e.has(layer)) {
                const uint32_t was = e.value;
                e.drop(layer);
                e.value = e.due();
                if (e.value < was) out[it->first] = was - e.value;
                if (e.value > was) in[it->first] = e.value - was;
            }
            it = settled(e) ? held.erase(it) : std::next(it);
        }
        nlohmann::json next = nlohmann::json::array();
        if (out.empty()) {
            next = std::move(list);
        } else {
            std::vector<nlohmann::json> kept;  // from the end, so the last copies go
            kept.reserve(list.size());
            for (size_t k = list.size(); k-- > 0;) {
                if (auto o = out.find(list[k].dump()); o != out.end() && o->second) {
                    --o->second;
                    continue;
                }
                kept.push_back(std::move(list[k]));
            }
            for (auto k = kept.rbegin(); k != kept.rend(); ++k) next.push_back(std::move(*k));
        }
        for (const auto& [e, n] : in)
            for (uint32_t i = 0; i < n; ++i) next.push_back(nlohmann::json::parse(e));
        std::string text = next.empty() ? std::string() : next.dump();
        if (text.size() >= kMaxList)
            return fail(why, "gate:range: with what the mod took put back, the held refunds would be 64 KiB of JSON or more");
        r.refunds = std::move(text);
        r.held = std::move(held);
        return true;
    }

    bool revoked(KilnOwner owner) const {
        if (!gate_ || !gate_->owner_info) return false;
        KilnGateOwnerInfo info{};
        info.size = sizeof info;
        return gate_->owner_info(owner, &info) == KILN_ERR_REVOKED;
    }
    KilnResult settle(const Wait& w, uint32_t outcome, std::string_view receipt, std::string_view reason) {
        return table_.complete(gate_, w.ticket, w.index, w.owner, w.key, step_.load(std::memory_order_relaxed), outcome, receipt, reason);
    }

    // The checks of one request at its turn: the request's members (per action), the pet the key names. false: refused (why)
    bool check(const kiln::gate::actions::Call& c, std::string* pet, nlohmann::json* request, std::string* why) {
        const std::string act(kiln::gate::actions::sv(c.action.name));
        auto bad = [&](const std::string& w) { return fail(why, "gate:range: " + act + ": " + w); };
        const nlohmann::json& in = c.args.json("request");
        if (!in.is_null() && !in.is_object()) return bad("request is one JSON object ({\"requestId\": \"<guid>\", ...})");
        const bool command = c.index == kiln::gate::schema::kPetStateActCommand;
        *request = nlohmann::json::object();
        std::string named;
        if (in.is_object())
            for (auto it = in.begin(); it != in.end(); ++it) {
                const std::string& k = it.key();
                const nlohmann::json& v = it.value();
                uint64_t lo = 0, hi = 0;
                if (k == "requestId" || k == "pet") {
                    if (!v.is_string() || !guid_words(v.get<std::string>(), &lo, &hi) || (lo == 0 && hi == 0))
                        return bad("request." + k + " is a GUID (\"xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx\", not all zero)");
                    if (k == "pet") {
                        if (fold(lo, hi) != c.key.a)
                            return bad("request.pet " + guid_text(lo, hi) + " is not the pet the key names (pet:" + std::to_string(c.key.a) + ")");
                        named = guid_text(lo, hi);
                    } else (*request)["requestId"] = guid_text(lo, hi);
                } else if (k == "expectedStateRevision") {
                    uint64_t n = 0;
                    if (v.is_number_unsigned()) n = v.get<uint64_t>();
                    else if (v.is_number_integer() && v.get<int64_t>() >= 0) n = static_cast<uint64_t>(v.get<int64_t>());
                    else if (!v.is_string() || !decimal(v.get<std::string>(), &n))
                        return bad("request.expectedStateRevision is a whole number of 0 or more (0: any revision)");
                    (*request)["expectedStateRevision"] = std::to_string(n);
                } else if (command && k == "order") {
                    if (!v.is_string() || (v != "follow" && v != "stay" && v != "attack"))
                        return bad("request.order is \"follow\", \"stay\" or \"attack\"");
                    (*request)["order"] = v;
                } else if (command && k == "target") {
                    uint64_t id = 0, serial = 0;
                    if (!v.is_string() || !entity_text(v.get<std::string>(), &id, &serial))
                        return bad("request.target is an entity, \"e:<id>\" or \"e:<id>.<serial>\"");
                    (*request)["target"] = "e:" + std::to_string(id) + (serial ? "." + std::to_string(serial) : std::string());
                } else
                    return bad("request has no member \"" + k + "\" (" + (command ? "requestId, expectedStateRevision, pet, order, target"
                                                                                   : "requestId, expectedStateRevision, pet") + ")");
            }
        if (command) {
            if (!request->contains("order")) return bad("request.order is required (\"follow\", \"stay\" or \"attack\")");
            const bool attack = (*request)["order"] == "attack";
            if (attack && !request->contains("target")) return bad("an attack order needs request.target (\"e:<id>\")");
            if (!attack && request->contains("target")) return bad("request.target goes with an attack order only");
        }
        if (!named.empty()) {
            *pet = named;
            return true;
        }
        // the key alone: the one full id Kiln.Pets published under it (pet ids and tame attempts share the key space)
        std::lock_guard l(mu_);
        auto it = rows_.find(c.key.a);
        const std::string k = "pet:" + std::to_string(c.key.a);
        if (it == rows_.end() || (!it->second.pet && !it->second.attempt))
            return fail(why, "gate:no_key: no pet is known under " + k + " (Kiln.Pets publishes a pet once its owner's records are read)");
        if (it->second.clash || (it->second.pet && it->second.attempt))
            return fail(why, "gate:no_key: " + k + " names more than one record (two ids fold to it): name the pet, request.pet \"<guid>\"");
        if (!it->second.pet) return fail(why, "gate:no_key: " + k + " is a tame attempt of Kiln.Taming, not a pet");
        if (!it->second.has_id) return fail(why, "gate:no_key: " + k + " was published without its full id: name the pet, request.pet \"<guid>\"");
        *pet = guid_text(it->second.lo, it->second.hi);
        return true;
    }
    static bool decimal(std::string_view t, uint64_t* out) {
        if (t.empty() || t.size() > 20) return false;
        uint64_t v = 0;
        for (char ch : t) {
            if (ch < '0' || ch > '9') return false;
            const uint64_t d = static_cast<uint64_t>(ch - '0');
            if (v > (UINT64_MAX - d) / 10) return false;
            v = v * 10 + d;
        }
        *out = v;
        return true;
    }
    // "e:4711" or "e:4711.<serial>" (an EntityRef's id and serial, as GateKey.Of(EntityRef) writes it)
    static bool entity_text(std::string_view t, uint64_t* id, uint64_t* serial) {
        if (t.size() < 3 || t.substr(0, 2) != "e:") return false;
        const std::string_view rest = t.substr(2);
        const size_t dot = rest.find('.');
        if (!decimal(rest.substr(0, dot), id) || *id == 0 || *id > 0xffffffffull) return false;
        *serial = 0;
        return dot == std::string_view::npos || (decimal(rest.substr(dot + 1), serial) && *serial != 0);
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
    // a kiln.log line, written when this goes: declared before the binder's lock, it goes after the lock is let go
    struct Logged {
        void (*fn)(const char*) = nullptr;
        std::string text;
        ~Logged() {
            if (fn && !text.empty()) fn(text.c_str());
        }
    };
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
        // whose op: the owner's mod (owner_info is a Gate call: before the lock). A saved list and a write of no owner are no mod's
        const std::string mod = w->owner && !saved ? b.mod_of(w->owner) : std::string();
        const uint64_t world = b.world_now();  // a saved list too: it is the new world's, after that world's rows start anew
        Logged note;
        std::lock_guard l(b.mu_);
        if (!b.same_world(world)) {  // a late write of a world that ended: never into the newer world's rows
            refuse(out, "gate:no_key: the server world this write was for has ended");
            return KILN_OK;
        }
        if (!b.rows_.count(key->a) && b.rows_.size() >= kMaxRows) {
            refuse(out, "gate:queue_full: more than 65,536 pets and attempts");
            return KILN_OK;
        }
        const auto row = b.rows_.try_emplace(key->a);
        Row& r = row.first->second;
        // refused: nothing changed, and a row this write made (nothing published or held under the key) goes again
        auto no = [&](const char* why) -> KilnResult {
            refuse(out, why);
            if (row.second) b.rows_.erase(row.first);
            return KILN_OK;
        };
        std::string next = r.refunds, why;
        switch (w->bind) {
            case KILN_GATE_BIND_ONCE:
                if (!apply_ops(json, saved, &next, &why)) return no(why.c_str());
                if (next.size() >= kMaxList) return no("gate:range: the held refunds are 64 KiB of JSON or more");
                if (mod.empty()) {
                    own(r, next);
                } else if (b.by(r, mod, next) && r.past_books.insert(mod).second) {
                    note.fn = b.log_;
                    note.text = mod + "'s write of petState[pet:" + std::to_string(key->a) +
                                "].taming.heldRefunds goes to the list, but 65,536 elements of that list are kept for mods' "
                                "removals already (memory): what it changes past them stays at " + mod + "'s removal";
                }
                // the load's list, kept for Kiln.Taming: a write of the same turn after it replaces the field (R2-4 F3)
                if (saved) r.saved = next, r.has_saved = true;
                r.refunds = std::move(next);
                break;
            case KILN_GATE_BIND_REVERT:
                if (saved) {
                    if (!apply_ops(json, true, &next, &why)) return no(why.c_str());
                    if (next.size() >= kMaxList)  // as at the load: a list the Gate can read back
                        return no("gate:range: the saved held refunds are 64 KiB of JSON or more");
                    own(r, next);
                    r.refunds = std::move(next);
                } else if (auto it = mod.empty() ? r.layers.end() : r.layers.find(mod); it != r.layers.end()) {
                    // the mod's removal (the Gate's row is the mod's whichever of its owners wrote: a reload re-owns it)
                    if (!drop(r, it->second, &why)) return no(why.c_str());
                    r.layers.erase(it);  // the same mod back later starts ops of its own
                } else {
                    return no("gate:read_only: this mod changed nothing here");
                }
                break;
            default:
                return no("gate:read_only: taming.heldRefunds takes list ops");
        }
        out->outcome = KILN_GATE_APPLIED;
        return KILN_OK;
    }
    static KilnResult KILN_CALL s_action(void* u, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
        return self(u)->table_.dispatch(key, w, out);  // the five requests: s_request (the core refuses an unproven one first)
    }

    // One of the five at its turn: checked here, then PENDING until Kiln.Pets takes and answers it. The call waits in staged_
    // until the Gate has recorded it as pending (s_recorded), so no answer can reach the Gate before its pending record.
    static void s_request(void* u, kiln::gate::actions::Call& c) {
        Binder& b = *self(u);
        if (!b.gate_ || !b.epoch_) return c.refuse("gate:unavailable: kiln.pets serves no Gate requests on this build");
        const uint64_t epoch = b.epoch_();
        if (!epoch) return c.refuse("gate:no_world: no server world runs here");
        const uint64_t now = b.pres_.load(std::memory_order_relaxed);
        if (!b.taker_.load(std::memory_order_relaxed) || now - b.last_take_.load(std::memory_order_relaxed) > kTakePres)
            return c.refuse("gate:unavailable: Kiln.Pets takes no Gate requests here (its managed service is not running)");
        if (!c.w.ticket) return c.refuse("gate:refused: a Kiln.Pets request through the Gate needs the Gate's ticket");
        {
            std::lock_guard l(b.mu_);
            if (!b.same_world(epoch))  // a pet of the world before is no pet of this one
                return c.refuse("gate:no_world: the server world this request was for has ended");
        }
        std::string pet, why;
        nlohmann::json request;
        if (!b.check(c, &pet, &request, &why)) return c.refuse(why);
        Wait w;
        w.ticket = c.w.ticket, w.epoch = epoch, w.born = now, w.index = c.index, w.owner = c.w.owner, w.key = c.key;
        w.client = (c.w.flags & KILN_GATE_BIND_F_ACCEPTED) != 0;
        w.pet = std::move(pet), w.request = std::move(request);
        uint64_t id = 0;
        {
            std::lock_guard l(b.mu_);
            if (b.staged_.size() + b.ready_.size() + b.taken_.size() >= kMaxWaiting)
                return c.refuse("gate:queue_full: 65,536 pet requests are waiting for Kiln.Pets");
            id = ++b.next_id_;
            b.staged_.emplace(id, std::move(w));
        }
        c.pending_recorded = &s_recorded;
        c.pending_id = id;
        c.pending();
    }
    static void s_recorded(void* u, uint64_t id) {
        Binder& b = *self(u);
        std::lock_guard l(b.mu_);
        auto it = b.staged_.find(id);
        if (it == b.staged_.end()) return;
        b.ready_.push_back(std::move(it->second));
        b.staged_.erase(it);
        b.waiting_.store(b.ready_.size(), std::memory_order_release);
    }

    std::vector<KilnGateFieldDesc> fields_;
    std::vector<std::string> names_;
    uint32_t refunds_ = UINT32_MAX;
    KilnGateKindDesc desc_{};
    kiln::gate::actions::Table table_{kiln::gate::schema::kPetStateActions, kiln::gate::schema::kPetStateActionCount};
    std::mutex mu_;
    std::map<uint64_t, Row> rows_;
    // Gate requests (since 1.0): serve() sets gate_ and epoch_ once, at the registration, before any turn
    const KilnGateInternalApi* gate_ = nullptr;
    uint64_t (*epoch_)() = nullptr;
    void (*log_)(const char*) = nullptr;
    std::unordered_map<uint64_t, Wait> staged_;  // by pending id: answered PENDING, the Gate's record not yet written
    std::deque<Wait> ready_;                     // waiting for Kiln.Pets to take them, oldest first
    std::unordered_map<uint64_t, Wait> taken_;   // by ticket: handed out, waiting for Kiln.Pets' answer
    uint64_t next_id_ = 0;
    uint64_t layer_ids_ = 0, ledger_seq_ = 0;  // taming.heldRefunds: the mods' layers, and their ops' order (under mu_)
    std::atomic<uint64_t> world_{0};             // the server world's session the rows are of (written under mu_; 0: none yet)
    std::atomic<size_t> waiting_{0}, taken_count_{0};
    std::atomic<uint64_t> pres_{0}, last_take_{0}, step_{0};
    std::atomic<bool> taker_{false};
};

}  // namespace kcc::petstate
