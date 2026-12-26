// SPDX-License-Identifier: MIT
// kiln.vfx's model-particle table (api-appearance D), game-free (tests/test_model_particle.cpp): what each model a ParticleBlock
// names ("item:0x0000abcd", "prop:<template name>", Kiln.GameModelRef's portable key) resolved to through kiln.internal.model_ref
// the last time a world ran, carried to the next start in <data>/vfx/cache/model-particles.json.
//
// Why a carried table: the game registers VFX once, at its start, before any world, and a model key is answered only once
// kiln.gamedata is ready in a world (server or client). So the boot cook takes what an earlier session learned while the
// installed mods' files (model_claims.h) still name what they named then, else what they name now (start_answer); a key
// neither answers uses a sprite until the next start after learning. Each session resolves every key again (packs or a game
// update may change the answer), and the file changes only when an answer or what the files named did.
//
// The file is a hint, never trusted: one of another format, game build (exe SHA-256) or side is not used; a key that is not a
// canonical portable key, a GUID that is not 32 hex digits or zero, or a file over kMaxFileBytes or kMaxKeys costs the table and
// nothing else (every model is then "not known yet").
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <optional>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "cook/vfxcook.h"
#include "services/kiln_model_ref.h"

namespace kvx::mp {

constexpr uint32_t kFormat = 1;
constexpr size_t kMaxFileBytes = 1u << 20, kMaxKeys = 4096, kMaxWhy = 200;

// What a key resolved to: a drawable model, or refused with why (the source names nothing a model particle can draw).
struct Answer {
    bool known = false;
    kvb::Guid model;
    std::string why;
    bool late = false;  // the model was not there when the game's resources started, and was in the world (gone)
    bool operator==(const Answer&) const = default;
};
using Table = std::map<std::string, Answer>;
// What the installed mods' files named for a key when its answer was learned (the file's "named"); no entry: nothing.
using Said = std::map<std::string, kvb::Guid>;

inline std::optional<kvb::Guid> said_of(const Said& s, const std::string& key) {
    const auto it = s.find(key);
    return it == s.end() ? std::nullopt : std::optional<kvb::Guid>(it->second);
}

constexpr char kNoModel[] = "its model is no resident model of this game";

// `missing`: the models that neither the game nor Kiln had when the game's resources started. Which of them to take out of the
// served effects: all but one that an earlier session saw come later (put by a mod's code). In `used`, what this start's cook
// drew, the keys that named one taken out are refused.
inline std::set<kvb::Guid> gone(Table* used, const std::set<kvb::Guid>& missing) {
    std::set<kvb::Guid> out = missing;
    for (const auto& [key, a] : *used)
        if (a.known && a.late) out.erase(a.model);
    for (auto& [key, a] : *used)
        if (a.known && out.count(a.model)) a = Answer{false, {}, kNoModel};
    return out;
}

struct Header {
    std::string game;  // the game exe's SHA-256 (empty: not known, no table)
    std::string side;  // client | server
};

// A KilnModelRef for a canonical key (what define.cpp keeps: "item:0x%08x" with a nonzero id, or "prop:<1..127 bytes>").
inline bool ref_of(const std::string& key, KilnModelRef* out) {
    *out = KilnModelRef{};
    out->size = sizeof(KilnModelRef);
    if (key.size() == 15 && key.compare(0, 7, "item:0x") == 0) {
        uint32_t id = 0;
        for (size_t i = 7; i < 15; ++i) {
            const char c = key[i];
            const int h = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
            if (h < 0) return false;
            id = id << 4 | static_cast<uint32_t>(h);
        }
        if (!id) return false;
        out->kind = KILN_MODEL_REF_ITEM;
        out->item_id = id;
        return true;
    }
    if (key.size() > 5 && key.size() - 5 < sizeof out->key && key.compare(0, 5, "prop:") == 0) {
        if (key.find('\0') != std::string::npos) return false;
        out->kind = KILN_MODEL_REF_PROP;
        std::memcpy(out->key, key.data() + 5, key.size() - 5);
        return true;
    }
    return false;
}

enum class Decision { Known, Refused, NotYet, Elsewhere };

// What a resolve says for a model particle. Known: a resident rigid model with renderable geometry (the game's model-particle path
// draws RenderInstanceData without a skeleton). Refused: a definite no (no such item or template, no model, a skinned or empty
// model, or a model that is no resident RenderModel here). NotYet: the resolver can't tell now (not ready, layout): try again at
// the next resolver generation. Elsewhere: kiln.gamedata answers on the thread of the world kiln.content serves, and this tick is
// another world's (a host steps a server and a client world): the key goes back in the queue for the tick that can answer it.
inline Decision decide(KilnResult rc, const KilnModelDescriptor& d, Answer* out) {
    *out = Answer{};
    if (rc == KILN_ERR_WRONG_THREAD) return Decision::Elsewhere;
    if (rc == KILN_ERR_NOT_FOUND) {
        out->why = "no such item or template in this game";
        return Decision::Refused;
    }
    if (rc == KILN_ERR_INVALID_ARGUMENT) {
        out->why = "not a model key Kiln can resolve";
        return Decision::Refused;
    }
    if (rc != KILN_OK) return Decision::NotYet;
    if (d.flags & KILN_MODEL_NO_MODEL) out->why = "names no model (its model reference is empty)";
    else if (d.flags & KILN_MODEL_NO_RESOURCE) out->why = "the template has no model of its own (its look comes from its parts, VFX or a dynamic model)";
    else if (!(d.flags & KILN_MODEL_HAS_MODEL)) return Decision::NotYet;
    else if (d.reason == KILN_MODEL_REASON_MODEL_MISSING) out->why = kNoModel;
    else if (!(d.flags & (KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_EMPTY))) return Decision::NotYet;  // model data not read (layout, not ready)
    else if (d.flags & KILN_MODEL_SKINNED) out->why = "a skinned model (it has a skeleton): model particles draw rigid models only";
    else if (d.flags & KILN_MODEL_EMPTY) out->why = "its model has no renderable mesh";
    else {
        out->known = true;
        std::memcpy(out->model.b, d.model_guid, 16);
        if (out->model == kvb::Guid{}) {
            *out = Answer{};
            return Decision::NotYet;
        }
        return Decision::Known;
    }
    return Decision::Refused;
}

// What model `model`'s cooked bytes say at this start (kiln.internal.model_ref describe: facts, no GUID): Known or a definite
// refusal, by decide's rules; an empty answer when they can't tell (the layout of this build is not read, the bytes don't fit
// it).
inline Answer seen(KilnResult rc, KilnModelDescriptor d, const kvb::Guid& model) {
    Answer a;
    if (rc != KILN_OK || d.reason != KILN_MODEL_REASON_NONE) return {};
    std::memcpy(d.model_guid, model.b, 16);
    const Decision x = decide(rc, d, &a);
    return x == Decision::Known || x == Decision::Refused ? a : Answer{};
}

// The cook's answer for a key at this start. `carried` is what the last world said (null: never asked there), `said` what the
// mods' files named when it was learned, `says` what they name now, and see(guid) what an installed model's cooked bytes say
// (an empty answer: none installed, or it can't tell).
//  - The world's answer stands while the files name what they named then (or name the very model it has): a model a world
//    learned wins over the files. Its model's own bytes can still say it can't be drawn now.
//  - Else the files are newer than the answer: what they name now, as its bytes say it. Nothing named: nothing is known.
template <class See>
Answer start_answer(const Answer* carried, const std::optional<kvb::Guid>& said, const std::optional<kvb::Guid>& says, See&& see) {
    if (carried && (said == says || (says && carried->known && carried->model == *says))) {
        if (carried->known) {
            Answer now = see(carried->model);
            if (!now.known && !now.why.empty()) return now;
        }
        return *carried;
    }
    if (says) return see(*says);
    return {};
}

inline std::string hex16(const kvb::Guid& g) {
    char s[33];
    for (int i = 0; i < 16; ++i) std::snprintf(s + 2 * i, 3, "%02x", g.b[i]);
    return std::string(s, 32);
}

inline bool unhex16(const std::string& s, kvb::Guid* g) {
    if (s.size() != 32) return false;
    for (int i = 0; i < 16; ++i) {
        int v = 0;
        for (int k = 0; k < 2; ++k) {
            const char c = s[2 * i + k];
            const int h = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
            if (h < 0) return false;
            v = v << 4 | h;
        }
        g->b[i] = static_cast<uint8_t>(v);
    }
    return true;
}

// At most n bytes of s, cut back to a whole UTF-8 sequence (a refusal Kiln writes is short ASCII; this keeps any other one valid).
inline std::string clip_utf8(const std::string& s, size_t n) {
    if (s.size() <= n) return s;
    while (n > 0 && (static_cast<unsigned char>(s[n]) & 0xc0) == 0x80) --n;
    return s.substr(0, n);
}

// {"format": 1, "game": sha, "side": "client", "models": {key: {"model": hex} | {"refused": why}}, "named": {key: hex}}
// ("named" only for keys the mods' files said something about, "late": [key] only for Answer::late; a Kiln before them reads the
// rest). Never throws on text it is
// given: a byte that is no UTF-8 is written as U+FFFD (the learner's tick calls this, and a throw there removes the tick).
inline std::string to_json(const Header& h, const Table& t, const Said& said = {}) {
    nlohmann::ordered_json j;
    j["format"] = kFormat;
    j["game"] = h.game;
    j["side"] = h.side;
    nlohmann::ordered_json models = nlohmann::ordered_json::object();
    size_t n = 0;
    for (const auto& [key, a] : t) {
        if (n++ >= kMaxKeys) break;
        nlohmann::ordered_json e;
        if (a.known) e["model"] = hex16(a.model);
        else e["refused"] = clip_utf8(a.why, kMaxWhy);
        models[key] = std::move(e);
    }
    j["models"] = std::move(models);
    nlohmann::ordered_json named = nlohmann::ordered_json::object();
    for (const auto& [key, g] : said)
        if (j["models"].contains(key)) named[key] = hex16(g);
    if (!named.empty()) j["named"] = std::move(named);
    for (const auto& [key, a] : t)
        if (a.known && a.late && j["models"].contains(key)) j["late"].push_back(key);
    return j.dump(1, ' ', false, nlohmann::ordered_json::error_handler_t::replace);
}

// false (and *why) for anything that is not a well-formed table of this header; then *out is empty.
inline bool from_json(const std::string& text, const Header& h, Table* out, std::string* why, Said* said = nullptr) {
    out->clear();
    if (said) said->clear();
    auto fail = [&](const char* w) {
        out->clear();
        if (said) said->clear();
        *why = w;
        return false;
    };
    if (h.game.empty()) return fail("the game build is not known");
    if (text.size() > kMaxFileBytes) return fail("larger than its limit");
    const nlohmann::json j = nlohmann::json::parse(text, nullptr, false);
    if (j.is_discarded() || !j.is_object()) return fail("not JSON");
    if (!j.contains("format") || !j["format"].is_number_unsigned() || j["format"].get<uint64_t>() != kFormat) return fail("another format");
    if (!j.contains("game") || !j["game"].is_string() || j["game"].get<std::string>() != h.game) return fail("written for another game build");
    if (!j.contains("side") || !j["side"].is_string() || j["side"].get<std::string>() != h.side) return fail("written for another side");
    if (!j.contains("models") || !j["models"].is_object() || j["models"].size() > kMaxKeys) return fail("no models table");
    for (auto it = j["models"].begin(); it != j["models"].end(); ++it) {
        KilnModelRef ref;
        if (!ref_of(it.key(), &ref)) return fail("a key that is no model key");
        const auto& e = it.value();
        Answer a;
        if (e.is_object() && e.size() == 1 && e.contains("model") && e["model"].is_string()) {
            if (!unhex16(e["model"].get<std::string>(), &a.model) || a.model == kvb::Guid{}) return fail("a model that is no GUID");
            a.known = true;
        } else if (e.is_object() && e.size() == 1 && e.contains("refused") && e["refused"].is_string()) {
            // never cut: a cut can end inside a UTF-8 sequence, and Kiln never writes a longer one
            a.why = e["refused"].get<std::string>();
            if (a.why.empty()) return fail("a refusal without a reason");
            if (a.why.size() > kMaxWhy) return fail("a refusal longer than its limit");
        } else {
            return fail("an entry that is neither a model nor a refusal");
        }
        (*out)[it.key()] = std::move(a);
    }
    if (j.contains("late")) {
        if (!j["late"].is_array()) return fail("a \"late\" that is no list");
        for (const auto& key : j["late"]) {
            const auto it = key.is_string() ? out->find(key.get<std::string>()) : out->end();
            if (it == out->end() || !it->second.known) return fail("a \"late\" entry that is no key of a model");
            it->second.late = true;
        }
    }
    if (!j.contains("named")) return true;
    if (!j["named"].is_object()) return fail("a \"named\" that is no table");
    for (auto it = j["named"].begin(); it != j["named"].end(); ++it) {
        kvb::Guid g;
        if (!out->count(it.key()) || !it.value().is_string() || !unhex16(it.value().get<std::string>(), &g) || g == kvb::Guid{})
            return fail("a \"named\" entry that is no model of a key");
        if (said) (*said)[it.key()] = g;
    }
    return true;
}

// The learner's queue (model_particle.cpp, under its lock): every key a cook asked for, and those still to resolve in this
// resolver generation. The learner ticks on the server world (a dedicated server has no model source, so only a host) and on
// the client world (a host and a joined client): kiln.gamedata answers on whichever of them kiln.content serves.
struct Queue {
    std::set<std::string> wanted;   // every canonical key a cook asked for (at most kMaxKeys)
    std::set<std::string> pending;  // to resolve in this generation
    uint64_t generation = ~0ull;
    size_t in_flight = 0;           // keys taken by a tick and not yet returned via finish()
    uint64_t epoch = 0;             // bumped by reset() so stale ticks cannot alter a fresh queue

    // Clears queued keys and resets generation tracking (on prepare rollback or reload).
    void reset() {
        wanted.clear();
        pending.clear();
        generation = ~0ull;
        in_flight = 0;
        ++epoch;
    }
    // A cook asked for `key`: queued when it is a canonical model key the queue has room for. true: it is wanted (now or before).
    bool want(const std::string& key) {
        KilnModelRef ref;
        if (!ref_of(key, &ref)) return false;
        if (wanted.count(key)) return true;
        if (wanted.size() >= kMaxKeys) return false;
        wanted.insert(key);
        pending.insert(key);
        return true;
    }
    // Up to n keys to resolve now: every wanted key again when the resolver generation moved (a world session started or
    // ended, or content applied again: a world becoming ready is one).
    std::vector<std::string> take(uint64_t gen, size_t n, uint64_t* out_epoch = nullptr) {
        if (gen != generation) {
            generation = gen;
            pending = wanted;
        }
        std::vector<std::string> out;
        for (auto it = pending.begin(); it != pending.end() && out.size() < n;) {
            out.push_back(*it);
            it = pending.erase(it);
        }
        in_flight += out.size();
        if (out_epoch) *out_epoch = epoch;
        return out;
    }
    // Keys this tick's thread could not resolve (Decision::Elsewhere): back for the next tick.
    void again(const std::vector<std::string>& keys) {
        for (const std::string& k : keys)
            if (wanted.count(k)) pending.insert(k);
    }
    // Completes a batch from take(): drops its in-flight count and puts back any Decision::Elsewhere keys.
    void finish(size_t taken, const std::vector<std::string>& back, uint64_t take_epoch) {
        if (take_epoch != epoch) return;
        in_flight = taken < in_flight ? in_flight - taken : 0;
        again(back);
    }
};

// Bounded retry with linear backoff when writing the learned table fails (e.g. a transient sharing or antivirus lock).
struct WriteRetry {
    static constexpr uint32_t kMaxAttempts = 3;
    static constexpr uint64_t kBackoffMs = 2000;
    uint32_t failures = 0;
    uint64_t next_at_ms = 0;
    bool warned = false;

    void reset() {
        failures = 0;
        next_at_ms = 0;
        warned = false;
    }
    // A new learned answer resets the retry budget while keeping the warning latch until a write succeeds.
    void arm_new_change() {
        failures = 0;
        next_at_ms = 0;
    }
    bool ready(uint64_t now_ms) const { return failures == 0 || now_ms >= next_at_ms; }
    // Records a failed write. Returns true when dirty should be re-armed for another attempt; sets *should_warn once per failure episode.
    bool on_failure(uint64_t now_ms, bool* should_warn) {
        *should_warn = !warned;
        warned = true;
        if (failures >= kMaxAttempts) return false;
        ++failures;
        next_at_ms = now_ms + kBackoffMs * failures;
        return true;
    }
};

// One tick's resolves, outside the lock: the answers to keep (Known, Refused) in *learned; NotYet keys wait for the next
// generation; at the first Elsewhere that key and the rest of the batch go to *back unresolved (the same thread can't answer
// them either). resolve(ref, descriptor) -> KilnResult.
template <class Resolve>
void resolve_batch(const std::vector<std::string>& todo, Resolve&& resolve, std::vector<std::pair<std::string, Answer>>* learned,
                   std::vector<std::string>* back) {
    for (size_t i = 0; i < todo.size(); ++i) {
        KilnModelRef ref;
        if (!ref_of(todo[i], &ref)) continue;
        KilnModelDescriptor d{};
        d.size = sizeof d;
        const KilnResult rc = resolve(&ref, &d);
        Answer a;
        const Decision decision = decide(rc, d, &a);
        if (decision == Decision::Elsewhere) {
            back->insert(back->end(), todo.begin() + static_cast<std::ptrdiff_t>(i), todo.end());
            return;
        }
        if (decision != Decision::NotYet) learned->emplace_back(todo[i], std::move(a));
    }
}

// After a tick's answers are in (under the learner's lock): true when the table is to be written now, which is when no key is
// pending or in flight and an answer changed. *dirty is cleared then, and also when there is no file to write (no game build known:
// load() never ran, or the build has no hash). The learner then idles (it polls twice a second) instead of asking the resolver on
// every step of both worlds for the rest of the session.
inline bool due(const Queue& q, const Header& h, bool* dirty) {
    if (!q.pending.empty() || q.in_flight != 0 || !*dirty) return false;
    *dirty = false;
    return !h.game.empty();
}

// The most bytes to_json writes for one entry: its key and value as JSON text, plus under 32 of indentation and punctuation. The
// header ({"format", "game", "side"} and the braces) is under kHeaderBytes.
constexpr size_t kHeaderBytes = 512;
inline size_t entry_bytes(const std::string& key, const Answer& a) {
    const auto text = [](const std::string& s) {
        return nlohmann::ordered_json(s).dump(-1, ' ', false, nlohmann::ordered_json::error_handler_t::replace).size();
    };
    return text(key) + (a.known ? 34 : text(clip_utf8(a.why, kMaxWhy))) + 32;
}

// The table to write: what this session asked for first, then what earlier starts carried, at most kMaxKeys and kMaxFileBytes once
// written (from_json's bounds: a larger file would cost the whole table at every start). Carried keys of mods that are gone stay
// while there is room, but never push out a key a cook asks for now.
inline Table bounded(const Table& learned, const std::set<std::string>& wanted, const Said& said = {}) {
    Table out;
    size_t bytes = kHeaderBytes;
    const auto add = [&](const std::pair<const std::string, Answer>& kv) {
        if (out.size() >= kMaxKeys || out.count(kv.first)) return;
        // a "named" entry: the key once more, 34 bytes of hex and under 32 of indentation and punctuation; a "late" one is shorter
        const size_t again = (said.count(kv.first) ? 1 : 0) + (kv.second.late ? 1 : 0);
        const size_t n = entry_bytes(kv.first, kv.second) + again * entry_bytes(kv.first, Answer{true, {}, ""});
        if (bytes + n > kMaxFileBytes) return;
        bytes += n;
        out.insert(kv);
    };
    for (const std::string& k : wanted)
        if (const auto it = learned.find(k); it != learned.end()) add(*it);
    for (const auto& kv : learned) add(kv);
    return out;
}

// The cook's answer for a key from the carried table.
inline kvb::CookOptions::ModelAnswer answer_of(const Table& t, const std::string& key, kvb::Guid* model, std::string* why) {
    const auto it = t.find(key);
    if (it == t.end()) return kvb::CookOptions::ModelAnswer::Unknown;
    if (it->second.known) {
        *model = it->second.model;
        return kvb::CookOptions::ModelAnswer::Known;
    }
    *why = it->second.why;
    return kvb::CookOptions::ModelAnswer::Refused;
}

// model_of (under the learner's lock): the cook's answer for a key, which this session learns again. A key past the queue's
// bound is never learned, so one the carried table doesn't answer keeps the fallback sprite.
inline kvb::CookOptions::ModelAnswer ask(Queue& q, const Table& carried, const std::string& key, kvb::Guid* model, std::string* why) {
    const bool learns = q.want(key);
    const auto answer = answer_of(carried, key, model, why);
    if (answer != kvb::CookOptions::ModelAnswer::Unknown || learns || q.wanted.size() < kMaxKeys) return answer;
    *why = "Kiln learns at most " + std::to_string(kMaxKeys) + " model keys in a session and this one is past them";
    return kvb::CookOptions::ModelAnswer::Refused;
}

// The cook's question for a key whose answer at this start is `a` (start_answer; an empty one: not known on this start).
inline kvb::CookOptions::ModelAnswer ask_start(Queue& q, const std::string& key, const Answer& a, kvb::Guid* model, std::string* why) {
    Table one;
    if (a.known || !a.why.empty()) one.emplace(key, a);
    return ask(q, one, key, model, why);
}

}  // namespace kvx::mp
