// SPDX-License-Identifier: MIT
// Host test of the Gate's saved records (src/services/gate_save.cpp, G1b; DESIGN 2.5): bundle format 1 round trip,
// newer and malformed bundles kept as they are, migration by ids.lock id, and the load rules over a fake core and a fake
// Kiln.Saves (key matching, parking, drop after 3 loads, owner states with Q2, removal at load: revert, keep, drifted),
// and staging (live records, carried ones, since). Run by test-gate-save.sh (ASan/UBSan).
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "../src/services/gate_save.cpp"

using namespace kiln::gate_save;
using json = nlohmann::json;

namespace {
int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    ok ? ++g_pass : ++g_fail;
}

Value I(int64_t v) {
    Value x;
    x.type = kCvInt;
    x.i = v;
    x.f = static_cast<double>(v);
    return x;
}
Value F(double v) {
    Value x;
    x.type = kCvFloat;
    x.f = v;
    return x;
}
Value B(bool v) {
    Value x;
    x.type = kCvBool;
    x.i = v ? 1 : 0;
    x.f = v ? 1 : 0;
    return x;
}

Record hold_rec(const std::string& key, uint32_t field, const std::string& name, const std::string& owner) {
    Record r;
    r.key = key;
    r.field = field;
    r.name = name;
    r.owner = owner;
    r.generation = 1;
    r.kind = Kind::Hold;
    r.hold = kHoldMin;
    r.lo = F(50);
    r.cadence = kCadenceStep;
    r.removal = kRemovalRevert;
    r.base = F(120);
    r.last = F(120);
    r.since = 3011;
    r.game.count = 14;
    r.game.last = F(31);
    r.game.step = 90122;
    return r;
}

Record once_rec(const std::string& key, uint32_t field, const std::string& name, const std::string& owner, Value base,
                Value last, uint32_t removal = kRemovalRevert) {
    Record r;
    r.key = key;
    r.field = field;
    r.name = name;
    r.owner = owner;
    r.kind = Kind::Once;
    r.removal = removal;
    r.base = base;
    r.last = last;
    r.since = 10;
    return r;
}

FieldTable creature_table() {
    FieldTable t;
    t.registry = "creatureState";
    t.schema = "0.1.0";
    t.fields = {{1, "health", 1}, {7, "attributes.stamina", 2}, {9, "invulnerable", 3}, {12, "attributes.mana", 2}};
    t.retired = {{4, "oldStamina", 2}};
    return t;
}

// ---- slice 1: the codec and migration ----
void test_codec() {
    Bundle b;
    b.registry = "creatureState";
    b.schema = "0.1.0";
    b.kiln = "0.2.0-dev.32";
    b.records.push_back(hold_rec("t:6a1f0000-0000-0000-0000-000000000001@1024.5,88.0,-310.2", 7, "attributes.stamina", "my-mod"));
    Record range = hold_rec("c:0110000100abcdef.2", 1, "health", "other-mod");
    range.hold = kHoldRange;
    range.lo = I(10);
    range.hi = I(500);
    range.base = I(250);
    range.last = I(250);
    range.cadence = kCadenceDefault;
    range.game = {};
    b.records.push_back(range);
    Record pin = hold_rec("world", 9, "invulnerable", "emf:big_stacks");
    pin.hold = kHoldPin;
    pin.lo = B(true);
    pin.removal = kRemovalKeep;
    pin.base = B(false);
    pin.last = B(true);
    pin.generation = 0;
    b.records.push_back(pin);
    Record once = once_rec("pet:42", 12, "attributes.mana", "my-mod", F(80.25), F(10.5));
    once.missed = 2;
    once.parked = "unmatched";
    b.records.push_back(once);
    Record list = once_rec("world", 13, "buffs", "my-mod", Value{}, Value{});
    list.base.list = "[1,2]";
    list.last.list = "[1,2,3]";
    b.records.push_back(list);

    const std::string text = encode(b);
    const json j = json::parse(text);
    check(j["format"] == 1 && j["registry"] == "creatureState" && j["schema"] == "0.1.0" && j["kiln"] == "0.2.0-dev.32",
          "codec: the bundle header (format 1, registry, schema, kiln)");
    const json& r0 = j["records"][0];
    check(r0["key"] == b.records[0].key && r0["field"] == 7 && r0["name"] == "attributes.stamina" && r0["owner"] == "my-mod" &&
              r0["generation"] == 1 && r0["kind"] == "hold" && r0["hold"] == "min" && r0["lo"] == 50.0 &&
              r0["cadence"] == "step" && r0["removal"] == "revert" && r0["base"] == 120.0 && r0["last"] == 120.0 &&
              r0["since"] == 3011 && r0["game"]["count"] == 14 && r0["game"]["last"] == 31.0 && r0["game"]["step"] == 90122,
          "codec: a min hold is written in the design's form (DESIGN 2.5)");
    check(!r0.contains("hi") && !r0.contains("missed") && !r0.contains("parked"),
          "codec: a min hold has no hi; a live record has no missed/parked members");
    check(j["records"][1]["lo"].is_number_integer() && j["records"][1]["hi"] == 500 && !j["records"][1].contains("cadence") &&
              !j["records"][1].contains("game"),
          "codec: a range hold of an int field keeps integers; default cadence and no game changes are left out");
    check(j["records"][2]["lo"] == true && j["records"][2]["removal"] == "keep" && j["records"][2]["generation"] == 0,
          "codec: a bool pin, keep removal, generation 0");
    check(j["records"][3]["kind"] == "once" && !j["records"][3].contains("hold") && j["records"][3]["missed"] == 2 &&
              j["records"][3]["parked"] == "unmatched",
          "codec: a once record with its parked state");
    check(j["records"][4]["base"] == json::array({1, 2}) && j["records"][4]["last"] == json::array({1, 2, 3}),
          "codec: a list field's values are JSON arrays");

    const DecodeResult d = decode(text);
    bool same = d.status == DecodeResult::Status::Ok && d.bundle.records.size() == b.records.size() && d.skipped == 0;
    for (size_t i = 0; same && i < b.records.size(); ++i) {
        const Record &x = b.records[i], &y = d.bundle.records[i];
        same = x.key == y.key && x.field == y.field && x.name == y.name && x.owner == y.owner && x.generation == y.generation &&
               x.kind == y.kind && x.hold == y.hold && x.lo == y.lo && x.hi == y.hi && x.cadence == y.cadence &&
               x.removal == y.removal && x.base == y.base && x.last == y.last && x.since == y.since &&
               x.game.count == y.game.count && x.game.last == y.game.last && x.game.step == y.game.step &&
               x.missed == y.missed && x.parked == y.parked;
    }
    check(same, "codec: decode(encode(b)) gives every record back, member for member");
    check(d.bundle.records.size() > 1 && d.bundle.records[0].lo.type == kCvFloat && d.bundle.records[1].lo.type == kCvInt &&
              d.bundle.records[2].lo.type == kCvBool,
          "codec: value types survive (float 50.0 stays float, int stays int, bool stays bool)");
    check(encode(d.bundle) == text, "codec: the round trip is byte for byte");

    // members a newer Kiln of format 1 added survive a round trip through this one
    json k = json::parse(text);
    k["records"][0]["futureMember"] = {{"x", 1}};
    const DecodeResult e = decode(k.dump());
    check(e.status == DecodeResult::Status::Ok && json::parse(encode(e.bundle))["records"][0]["futureMember"]["x"] == 1,
          "codec: an unknown member of a record is written back unchanged");

    json newer = json::parse(text);
    newer["format"] = 2;
    const DecodeResult n = decode(newer.dump());
    check(n.status == DecodeResult::Status::Newer && !n.error.empty(), "codec: a newer format is refused (the file is kept)");
    check(decode("{not json").status == DecodeResult::Status::Malformed, "codec: text that is not JSON is malformed");
    check(decode("[1,2]").status == DecodeResult::Status::Malformed, "codec: a bundle that is not an object is malformed");
    json bad = json::parse(text);
    bad["records"][1].erase("owner");
    bad["records"][2]["kind"] = "sometimes";
    const DecodeResult s = decode(bad.dump());
    check(s.status == DecodeResult::Status::Ok && s.skipped == 2 && s.bundle.records.size() == 3,
          "codec: a record without an owner or with an unknown kind is skipped and counted, the others read");
}

void test_migration() {
    const FieldTable t = creature_table();
    Record same = hold_rec("world", 7, "attributes.stamina", "m");
    check(migrate(t, same) == Migration::Same && same.name == "attributes.stamina", "migration: a field of the same id and name");
    Record renamed = hold_rec("world", 7, "stamina", "m");
    check(migrate(t, renamed) == Migration::Renamed && renamed.name == "attributes.stamina",
          "migration: a renamed field maps by its ids.lock id to its current name");
    Record retired = hold_rec("world", 4, "oldStamina", "m");
    check(migrate(t, retired) == Migration::Retired && std::string(migration_token(Migration::Retired)) == "retired_field",
          "migration: a retired field's record is parked (retired_field), never applied");
    Record unknown = hold_rec("world", 99, "fromANewerKiln", "m");
    check(migrate(t, unknown) == Migration::Unknown && unknown.name == "fromANewerKiln",
          "migration: an id this build does not know is parked (unknown_field) and keeps its name");
    Record byname = hold_rec("world", 99, "health", "m");
    check(migrate(t, byname) == Migration::Unknown, "migration: ids decide, never names (an unknown id with a known name)");
    Record typed = once_rec("world", 1, "health", "m", F(1.5), F(2.5));  // health is an int field
    check(migrate(t, typed) == Migration::TypeChanged, "migration: a float value for an int field is parked (type_changed)");
    Record intf = once_rec("world", 7, "attributes.stamina", "m", I(3), I(4));  // an int value is fine for a float field
    check(migrate(t, intf) == Migration::Same, "migration: an integer value for a float field applies");
}
// ---- slice 2: the load rules and staging, over a fake core and a fake Kiln.Saves ----
struct FakeCore : Core {
    std::vector<std::string> regs{"creatureState", "worldState"};
    std::map<std::string, FieldTable> tables;
    std::map<std::string, std::vector<LiveRecord>> live;
    std::map<std::string, OwnerState> owners;  // native owners
    std::map<std::string, std::string> refuse;  // owner -> adopt refusal reason
    std::map<std::string, Value> memory;        // registry|field|key text -> current value (for removal)
    std::set<std::string> dead;                 // live keys "kind:a" the binder says name nothing now (a character not in game)
    bool alive(const std::string&, uint32_t, const Key& k) override { return !dead.count(std::to_string(k.kind) + ":" + std::to_string(k.a)); }
    struct Call { std::string what, registry, owner, name; Key key; Record rec; };
    std::vector<Call> calls;
    static std::string mem_key(const std::string& reg, uint32_t field, const Key& k) {
        return reg + "|" + std::to_string(field) + "|" + std::to_string(k.kind) + ":" + std::to_string(k.a);
    }
    FakeCore() {
        tables["creatureState"] = creature_table();
        FieldTable w;
        w.registry = "worldState";
        w.schema = "0.1.0";
        w.fields = {{1, "timeOfDay", 2}, {2, "timeScale", 2}};
        tables["worldState"] = w;
    }
    std::vector<std::string> registries() override { return regs; }
    bool fields(const std::string& r, FieldTable& out) override {
        auto it = tables.find(r);
        if (it == tables.end()) return false;
        out = it->second;
        return true;
    }
    void records(const std::string& r, std::vector<LiveRecord>& out) override { out = live[r]; }
    OwnerState owner_state(const std::string& m) override {
        auto it = owners.find(m);
        return it == owners.end() ? OwnerState::Unknown : it->second;
    }
    Applied adopt(const std::string& reg, const Record& r, const Key& k, std::string& reason) override {
        calls.push_back({"adopt", reg, r.owner, r.name, k, r});
        if (auto it = refuse.find(r.owner); it != refuse.end()) {
            reason = it->second;
            return Applied::Refused;
        }
        return Applied::Adopted;
    }
    Applied remove(const std::string& reg, const Record& r, const Key& k, std::string& who, std::string&) override {
        calls.push_back({"remove", reg, r.owner, r.name, k, r});
        if (r.removal == kRemovalKeep) return Applied::Kept;
        Value& now = memory[mem_key(reg, r.field, k)];
        if (!(now == r.last)) {
            who = "game";
            return Applied::Drifted;
        }
        now = r.base;
        return Applied::Reverted;
    }
    size_t count(const char* what) const {
        return static_cast<size_t>(std::count_if(calls.begin(), calls.end(), [&](const Call& c) { return c.what == what; }));
    }
};

struct FakeHost : Host {
    std::map<std::string, std::pair<Match, Key>> keys;  // persistent text -> answer
    std::map<std::string, std::string> persisted;       // live key "kind:a" -> persistent text
    std::map<std::string, OwnerState> mods;              // managed mods
    std::vector<std::string> asked;
    bool persist(const std::string&, const Key& live, std::string& text) override {
        auto it = persisted.find(std::to_string(live.kind) + ":" + std::to_string(live.a));
        if (it == persisted.end()) return false;
        text = it->second;
        return true;
    }
    Match match(const std::string&, const std::string& text, Key& live, std::string&) override {
        asked.push_back(text);
        auto it = keys.find(text);
        if (it == keys.end()) return Match::Unmatched;
        live = it->second.second;
        return it->second.first;
    }
    OwnerState owner_state(const std::string& m) override {
        auto it = mods.find(m);
        return it == mods.end() ? OwnerState::Unknown : it->second;
    }
};

constexpr uint64_t kMin = 60 * 1000;
const Key kWolf{1, 4711, 3}, kPlayer{2, 0x0110000100abcdefull, 2}, kWorld{5, 0, 0};
const std::string kWolfText = "t:6a1f0000-0000-0000-0000-000000000001@1024.5,88.0,-310.2";

std::vector<std::pair<std::string, std::string>> one(const std::string& reg, std::vector<Record> recs) {
    Bundle b;
    b.registry = reg;
    b.schema = "0.1.0";
    b.kiln = "test";
    b.records = std::move(recs);
    return {{reg, encode(b)}};
}
const Record* find_rec(const std::vector<std::pair<std::string, std::string>>& staged, const std::string& scope, size_t i = 0) {
    static Bundle keep;
    for (const auto& [s, t] : staged)
        if (s == scope) {
            keep = decode(t).bundle;
            return i < keep.records.size() ? &keep.records[i] : nullptr;
        }
    return nullptr;
}
json report(const Engine& e) { return json::parse(e.report_json()); }

void test_adopt() {
    FakeCore core;
    FakeHost host;
    host.keys[kWolfText] = {Match::Matched, kWolf};
    host.mods["my-mod"] = OwnerState::Loaded;
    Engine e(core, host);
    Record stamina = hold_rec(kWolfText, 7, "stamina", "my-mod");  // saved under an older name, same id
    Record mana = once_rec(kWolfText, 12, "attributes.mana", "my-mod", F(80), F(10));
    e.load(one("creatureState", {stamina, mana}), 3011, 0);
    check(core.count("adopt") == 2 && core.calls[0].key == kWolf && core.calls[0].rec.kind == Kind::Hold &&
              core.calls[0].rec.hold == kHoldMin && core.calls[0].rec.lo == F(50),
          "load: a matched key of a loaded mod: the hold is re-armed on the live key with its saved bounds");
    check(core.calls[0].name == "attributes.stamina", "load: migration by id: the hold is re-armed under the field's current name");
    check(core.calls[1].rec.kind == Kind::Once && core.calls[1].rec.base == F(80) && core.calls[1].rec.last == F(10),
          "load: a once record comes back as a journal record (base and last kept for a later revert)");
    check(e.carried() == 0 && report(e)["adopted"].size() == 2, "load: adopted records leave the engine and are reported");
}

void test_unmatched_dropped_after_three() {
    FakeCore core;
    FakeHost host;
    host.mods["my-mod"] = OwnerState::Loaded;
    Engine e(core, host);
    Record r = hold_rec(kWolfText, 7, "attributes.stamina", "my-mod");
    auto bundles = one("creatureState", {r});
    for (int load = 1; load <= 3; ++load) {
        e.load(bundles, 3011 + load, 0);
        check(e.carried() == 1 && core.count("adopt") == 0, ("unmatched, load " + std::to_string(load) + ": parked, never applied").c_str());
        auto early = e.stage(4000 + load, 1 * kMin);  // a save inside the match window: the load is not decided yet
        const Record* x = find_rec(early, "creatureState");
        check(x && x->missed == static_cast<uint32_t>(load - 1) && x->parked == "unmatched",
              ("unmatched, load " + std::to_string(load) + ": a save inside the window keeps the count it had").c_str());
        e.pump(10 * kMin);
        auto later = e.stage(4100 + load, 11 * kMin);
        if (load < 3) {
            const Record* y = find_rec(later, "creatureState");
            check(y && y->missed == static_cast<uint32_t>(load), ("unmatched, load " + std::to_string(load) + ": counted once the window ends").c_str());
            bundles = later;
        } else {
            check(later.empty() && e.carried() == 0, "unmatched, load 3: dropped after 3 loads without a match");
            bool dropped = false;
            const json rep = report(e);
            for (const auto& row : rep["removed"]) dropped |= row["what"] == "dropped" && row["missed"] == 3;
            check(dropped, "unmatched: the drop is reported (removed[], what dropped, missed 3)");
        }
    }
    check(host.asked.size() >= 6, "unmatched: the key is asked again at every pump");
}

void test_waiting_then_matched() {
    FakeCore core;
    FakeHost host;
    host.mods["my-mod"] = OwnerState::Loaded;
    host.keys[kWolfText] = {Match::Waiting, {}};
    Engine e(core, host);
    e.load(one("creatureState", {hold_rec(kWolfText, 7, "attributes.stamina", "my-mod")}), 10, 0);
    check(e.waiting() == 1 && core.count("adopt") == 0, "waiting: an entity not streamed in yet waits");
    e.pump(2 * kMin);
    host.keys[kWolfText] = {Match::Matched, kWolf};
    e.pump(3 * kMin);
    check(core.count("adopt") == 1 && core.calls[0].key == kWolf && e.carried() == 0,
          "waiting: the record is re-armed at the pump after its entity is found");

    // found only after the window: that load's miss is undone
    FakeCore core2;
    FakeHost host2;
    host2.mods["my-mod"] = OwnerState::Loaded;
    Engine f(core2, host2);
    Record r = hold_rec(kWolfText, 7, "attributes.stamina", "my-mod");
    r.missed = 1;
    f.load(one("creatureState", {r}), 10, 0);
    f.pump(10 * kMin);
    check(f.carried() == 1 && find_rec(f.stage(11, 10 * kMin), "creatureState")->missed == 2, "late match: the window counted a miss");
    host2.keys[kWolfText] = {Match::Matched, kWolf};
    f.pump(12 * kMin);
    check(core2.count("adopt") == 1 && core2.calls[0].rec.missed == 1, "late match: found after the window, the miss is undone and the hold re-armed");
}

void test_away_never_missed() {
    FakeCore core;
    FakeHost host;
    host.mods["my-mod"] = OwnerState::Loaded;
    host.keys["c:0110000100abcdef.2"] = {Match::Away, {}};
    Engine e(core, host);
    auto bundles = one("creatureState", {hold_rec("c:0110000100abcdef.2", 7, "attributes.stamina", "my-mod")});
    for (int load = 0; load < 5; ++load) {
        e.load(bundles, 10 + load, 0);
        e.pump(11 * kMin);
        bundles = e.stage(20 + load, 12 * kMin);
    }
    const Record* x = find_rec(bundles, "creatureState");
    check(x && x->missed == 0 && x->parked == "away", "away: a character not in game for 5 loads is never a miss, never dropped");
    host.keys["c:0110000100abcdef.2"] = {Match::Matched, kPlayer};
    e.pump(13 * kMin);
    check(core.count("adopt") == 1 && core.calls[0].key == kPlayer, "away: re-armed when the character joins");
}

void test_failed_owner_parked() {
    FakeCore core;
    FakeHost host;
    host.keys["world"] = {Match::Matched, kWorld};
    host.mods["broken-mod"] = OwnerState::Installed;  // in the order, failed to load
    core.memory[FakeCore::mem_key("worldState", 2, kWorld)] = F(4);
    Engine e(core, host);
    Record r = hold_rec("world", 2, "timeScale", "broken-mod");
    r.lo = F(4);
    r.hold = kHoldPin;
    r.base = F(1);
    r.last = F(4);
    e.load(one("worldState", {r}), 10, 0);
    e.pump(11 * kMin);
    check(core.count("adopt") == 0 && core.count("remove") == 0 && e.carried() == 1,
          "Q2: an installed mod that failed to load: its hold is parked, never reverted, never re-armed");
    const Record* x = find_rec(e.stage(11, 11 * kMin), "worldState");
    check(x && x->parked == "owner_failed" && x->missed == 0 && x->lo == F(4) && x->last == F(4),
          "Q2: the parked record rides into the next save unchanged (no miss counted)");
    host.mods["broken-mod"] = OwnerState::Loaded;  // an operator fixed it and loaded it
    const size_t asked = host.asked.size();
    e.pump(12 * kMin);
    check(core.count("adopt") == 1 && e.carried() == 0, "Q2: the mod loads later in the session: its hold is re-armed then");
    check(host.asked.size() == asked + 1, "Q2: ... after its key is matched again (the thing may be gone and its id reused)");
}

void test_missing_mod_revert_keep() {
    FakeCore core;
    FakeHost host;
    host.keys["world"] = {Match::Matched, kWorld};
    host.keys[kWolfText] = {Match::Matched, kWolf};
    // gone-mod (not installed at all): a revert where the field still holds its value, a revert where the game changed it,
    // and a keep
    core.memory[FakeCore::mem_key("worldState", 2, kWorld)] = F(4);   // still the mod's
    core.memory[FakeCore::mem_key("creatureState", 7, kWolf)] = F(77);  // the game changed it since
    Record pin = hold_rec("world", 2, "timeScale", "gone-mod");
    pin.hold = kHoldPin;
    pin.lo = F(4);
    pin.base = F(1);
    pin.last = F(4);
    Record drift = hold_rec(kWolfText, 7, "attributes.stamina", "gone-mod");
    Record keep = once_rec("world", 1, "timeOfDay", "gone-mod", F(100), F(600), kRemovalKeep);
    Engine e(core, host);
    auto b = one("worldState", {pin, keep});
    auto c = one("creatureState", {drift});
    b.insert(b.end(), c.begin(), c.end());
    e.load(b, 10, 0);
    check(core.memory[FakeCore::mem_key("worldState", 2, kWorld)] == F(1), "removal: a missing mod's pin is reverted (the field held its value)");
    check(core.memory[FakeCore::mem_key("creatureState", 7, kWolf)] == F(77), "removal: drifted: the game changed the field, it is left alone");
    std::set<std::string> what;
    const json rep = report(e);
    for (const auto& row : rep["removed"]) what.insert(row["what"].get<std::string>());
    check(what == std::set<std::string>{"reverted", "drifted", "kept"}, "removal: reverted, drifted and kept are each reported (removed[])");
    check(e.carried() == 0 && e.stage(11, kMin).empty(), "removal: the records are dropped: the next save has none");
    check(core.count("adopt") == 0, "removal: nothing of a missing mod is re-armed");

    // a missing mod's record whose key waits: removed only once its key matches
    FakeCore core2;
    FakeHost host2;
    host2.keys[kWolfText] = {Match::Waiting, {}};
    core2.memory[FakeCore::mem_key("creatureState", 7, kWolf)] = F(120);
    Engine f(core2, host2);
    f.load(one("creatureState", {hold_rec(kWolfText, 7, "attributes.stamina", "gone-mod")}), 10, 0);
    check(core2.count("remove") == 0 && f.carried() == 1, "removal: waits for the key");
    host2.keys[kWolfText] = {Match::Matched, kWolf};
    f.pump(kMin);
    check(core2.count("remove") == 1 && f.carried() == 0, "removal: done once the key matches");
}

void test_owner_states() {
    FakeCore core;
    FakeHost host;
    host.keys["world"] = {Match::Matched, kWorld};
    core.owners["native-mod"] = OwnerState::Loaded;      // a native.json mod the core runs
    core.owners["native-off"] = OwnerState::Installed;   // its native.json is there, it failed
    host.mods["managed-off"] = OwnerState::Absent;        // .disabled
    Engine e(core, host);
    e.load(one("worldState", {once_rec("world", 1, "timeOfDay", "native-mod", F(1), F(2)),
                              once_rec("world", 1, "timeOfDay", "native-off", F(1), F(2)),
                              once_rec("world", 1, "timeOfDay", "emf:big_stacks", F(1), F(2)),
                              once_rec("world", 1, "timeOfDay", "kiln.time", F(1), F(2)),
                              once_rec("world", 1, "timeOfDay", "managed-off", F(1), F(2)),
                              once_rec("world", 1, "timeOfDay", "uninstalled", F(1), F(2))}),
           10, 0);
    std::map<std::string, std::string> by;
    for (const auto& c : core.calls) by[c.owner] = c.what;
    check(by["native-mod"] == "adopt", "owners: a native owner the core runs is loaded");
    check(!by.count("native-off") && !by.count("emf:big_stacks") && !by.count("kiln.time"),
          "owners: a failed native mod, a hosted package and a Kiln service nobody accounts for are parked, never reverted");
    check(by["managed-off"] == "remove" && by["uninstalled"] == "remove",
          "owners: a mod switched off with .disabled and a mod in nobody's list are removed");
    check(e.carried() == 3, "owners: three parked");
}

// An uninstalled mod's record on a character who is not in game (the binder: its key names nothing now) is not dropped
// at the load: it waits, never a miss, and is reverted when the character joins (review of G1b: the core's removal at
// the next turn found the key dead and dropped the record, so the mod's value stayed for good)
void test_removal_waits_for_its_key() {
    FakeCore core;
    FakeHost host;
    host.keys["c:0110000100abcdef.2"] = {Match::Matched, kPlayer};
    host.mods["gone-mod"] = OwnerState::Absent;
    core.dead.insert(std::to_string(kPlayer.kind) + ":" + std::to_string(kPlayer.a));
    Engine e(core, host);
    e.load(one("creatureState", {once_rec("c:0110000100abcdef.2", 1, "health", "gone-mod", I(100), I(222))}), 10, 0);
    check(core.count("remove") == 0 && e.carried() == 1, "removal: a key that names nothing now waits (no removal handed to the core)");
    e.pump(11 * kMin);  // the match window ends: not a miss (the character is away)
    const auto staged = e.stage(11, 11 * kMin);
    const Record* r = find_rec(staged, "creatureState");
    check(r && r->missed == 0 && r->owner == "gone-mod", "removal: ... never counted as a miss, kept in the saves");
    core.dead.clear();  // the character joins
    core.memory[FakeCore::mem_key("creatureState", 1, kPlayer)] = I(222);
    e.pump(12 * kMin);
    check(core.count("remove") == 1 && e.carried() == 0 && core.memory[FakeCore::mem_key("creatureState", 1, kPlayer)] == I(100),
          "removal: ... and is reverted when the key names its thing again");
}

// READ-NATIVE A2: what a hold left when it ended while its key was away (a character not in game) is saved marked
// "released": the mark survives a round trip, and a load removes the record (once its key names its thing) even though its
// mod is loaded, never adopts it. The same loaded mod's own once record is adopted as before
void test_released_removed_not_adopted() {
    const std::string player = "c:0110000100abcdef.2";
    Record rel = once_rec(player, 1, "health", "rel-mod", I(100), I(900));
    rel.released = true;
    const Record own = once_rec(kWolfText, 12, "attributes.mana", "rel-mod", F(80), F(10));
    const auto bundles = one("creatureState", {rel, own});
    const json j = json::parse(bundles[0].second);
    check(j["records"][0].value("released", false) && !j["records"][1].contains("released"),
          "released: the mark is written on the released record only");
    const DecodeResult d = decode(bundles[0].second);
    check(d.status == DecodeResult::Status::Ok && d.bundle.records.size() == 2 && d.bundle.records[0].released &&
              !d.bundle.records[1].released && encode(d.bundle) == bundles[0].second,
          "released: ... read back, and the round trip is byte for byte");
    json bad = j;
    bad["records"][0]["released"] = 1;
    check(decode(bad.dump()).skipped == 1, "released: a mark that is not a bool is a malformed record");

    FakeCore core;
    FakeHost host;
    host.keys[player] = {Match::Matched, kPlayer};
    host.keys[kWolfText] = {Match::Matched, kWolf};
    host.mods["rel-mod"] = OwnerState::Loaded;
    core.dead.insert(std::to_string(kPlayer.kind) + ":" + std::to_string(kPlayer.a));  // the character is not in game
    Engine e(core, host);
    e.load(bundles, 10, 0);
    check(core.count("adopt") == 1 && core.calls[0].rec.name == "attributes.mana" && !core.calls[0].rec.released,
          "released: the loaded mod's own once record is adopted as before");
    check(core.count("remove") == 0 && e.carried() == 1, "released: ... the released one is not adopted: it waits for its key");
    e.pump(11 * kMin);
    const Record* r = find_rec(e.stage(11, 11 * kMin), "creatureState");
    check(r && r->released && r->missed == 0 && r->owner == "rel-mod", "released: ... kept marked in the saves, never a miss");
    core.dead.clear();  // the character joins
    core.memory[FakeCore::mem_key("creatureState", 1, kPlayer)] = I(900);
    e.pump(12 * kMin);
    check(core.count("remove") == 1 && core.count("adopt") == 1 && e.carried() == 0 &&
              core.memory[FakeCore::mem_key("creatureState", 1, kPlayer)] == I(100),
          "released: ... removed (reverted) when the key is back, though its mod is loaded");
    bool said = false;
    // named copies (the loop must not run over a temporary's member); value(): a report with nothing removed has no "removed"
    const json removed = report(e).value("removed", json::array());
    for (const auto& row : removed)
        said |= row["what"] == "reverted" && row["detail"].get<std::string>().rfind("its hold ended while its key was away", 0) == 0;
    check(said, "released: ... and the report says why");
}

// Kiln.Host hands its load order to the core before any mod loads, every row "loaded" (G2's relay): a managed mod that
// then fails to load is "loaded" in the core's order rows and "installed, not loaded" to Kiln.Saves, which knows. Kiln.Saves'
// answer wins: the failed mod's saved values are set aside (Q2), never re-armed (review of G1b; G2's open point 1)
void test_owner_states_host_wins() {
    FakeCore core;
    FakeHost host;
    host.keys["world"] = {Match::Matched, kWorld};
    core.owners["broken"] = OwnerState::Loaded;    // ordered: the core's row says loaded
    host.mods["broken"] = OwnerState::Installed;   // Kiln.Saves: it failed to load
    core.owners["native-mod"] = OwnerState::Loaded; // Kiln.Saves knows no such managed mod: the core's answer stands
    core.owners["dropped"] = OwnerState::Loaded;   // ordered, then switched off (.disabled) before it loaded
    host.mods["dropped"] = OwnerState::Absent;
    Engine e(core, host);
    e.load(one("worldState", {once_rec("world", 1, "timeOfDay", "broken", F(1), F(2)),
                              once_rec("world", 1, "timeOfDay", "native-mod", F(1), F(2)),
                              once_rec("world", 1, "timeOfDay", "dropped", F(1), F(2))}),
           10, 0);
    std::map<std::string, std::string> by;
    for (const auto& c : core.calls) by[c.owner] = c.what;
    check(!by.count("broken") && e.carried() == 1,
          "owners: a mod the core's order rows call loaded but Kiln.Saves knows failed is set aside, never re-armed (Q2)");
    check(by["native-mod"] == "adopt", "owners: ... a mod Kiln.Saves cannot tell about: the core's rows decide");
    check(by["dropped"] == "remove", "owners: ... a mod Kiln.Saves knows is not installed is removed, whatever the rows say");
    host.mods["broken"] = OwnerState::Loaded;  // loaded later in the session
    e.pump(1000);
    by.clear();
    for (const auto& c : core.calls) by[c.owner] = c.what;
    check(by["broken"] == "adopt", "owners: ... re-armed once Kiln.Saves says it loaded");
}

void test_fields_and_bundles() {
    FakeCore core;
    FakeHost host;
    host.keys["world"] = {Match::Matched, kWorld};
    host.mods["my-mod"] = OwnerState::Loaded;
    Engine e(core, host);
    auto b = one("creatureState", {hold_rec("world", 4, "oldStamina", "my-mod"), hold_rec("world", 99, "future", "my-mod")});
    auto u = one("petState", {once_rec("pet:1", 1, "order", "my-mod", I(0), I(1))});  // no such registry on this build
    json newer = json::parse(one("worldState", {})[0].second);
    newer["format"] = 2;
    newer["somethingNew"] = 1;
    b.insert(b.end(), u.begin(), u.end());
    b.emplace_back("worldState", newer.dump());
    e.load(b, 10, 0);
    check(core.count("adopt") == 0 && e.carried() == 3, "fields: retired, unknown and unknown-registry records are parked, not applied");
    core.live["worldState"] = {LiveRecord{1, "timeOfDay", kWorld, "my-mod", 1, Kind::Once, kHoldNone, {}, {}, 0, kRemovalRevert, F(100), F(300), {}}};
    host.persisted["5:0"] = "world";
    const auto staged = e.stage(11, kMin);
    std::map<std::string, std::string> by(staged.begin(), staged.end());
    check(by.count("worldState") && by["worldState"] == newer.dump(), "bundles: a newer bundle is written back byte for byte");
    check(by.count("worldState~1") && decode(by["worldState~1"]).bundle.records.size() == 1,
          "bundles: this build's records of that registry go beside it (worldState~1)");
    check(by.count("petState") && decode(by["petState"]).bundle.records[0].parked == "unknown_registry",
          "bundles: a record of a registry this build lacks rides along");
    const Bundle cs = decode(by["creatureState"]).bundle;
    check(cs.records.size() == 2 && cs.records[0].parked == "retired_field" && cs.records[1].parked == "unknown_field" &&
              cs.records[1].name == "future",
          "bundles: parked field records keep their reasons and names");
    // a retired field's record of a mod that is gone is dropped
    host.mods["my-mod"] = OwnerState::Absent;
    e.pump(2 * kMin);
    const auto again = e.stage(12, 2 * kMin);
    check(decode(std::map<std::string, std::string>(again.begin(), again.end())["creatureState"]).bundle.records.size() == 1,
          "fields: a retired field's record is dropped once its mod is not installed");
}

void test_stage_live() {
    FakeCore core;
    FakeHost host;
    host.keys[kWolfText] = {Match::Matched, kWolf};
    host.mods["my-mod"] = OwnerState::Loaded;
    Engine e(core, host);
    e.set_kiln("0.2.0-dev.32");
    e.load(one("creatureState", {hold_rec(kWolfText, 7, "attributes.stamina", "my-mod")}), 3011, 0);
    // the core now holds it (adopted) and a new once write of another mod; a creature without a saved identity
    LiveRecord held{7, "attributes.stamina", kWolf, "my-mod", 1, Kind::Hold, kHoldMin, F(50), {}, kCadenceStep, kRemovalRevert, F(120), F(120), {}};
    LiveRecord fresh{12, "attributes.mana", kWolf, "other", 1, Kind::Once, kHoldNone, {}, {}, 0, kRemovalKeep, F(5), F(9), {}};
    LiveRecord ghost{1, "health", Key{1, 999, 1}, "other", 1, Kind::Once, kHoldNone, {}, {}, 0, kRemovalRevert, I(10), I(5), {}};
    core.live["creatureState"] = {held, fresh, ghost};
    host.persisted["1:4711"] = "t:6a1f0000-0000-0000-0000-000000000001@1030.0,88.0,-300.0";  // the wolf walked
    const auto staged = e.stage(3020, kMin);
    const Bundle b = decode(staged.at(0).second).bundle;
    check(staged.size() == 1 && b.registry == "creatureState" && b.schema == "0.1.0" && b.kiln == "0.2.0-dev.32",
          "stage: one bundle per registry with records, with the schema and Kiln versions");
    check(b.records.size() == 2 && b.records[0].key == "t:6a1f0000-0000-0000-0000-000000000001@1030.0,88.0,-300.0",
          "stage: live records get the key Kiln.Saves persists now (the creature's place at this save)");
    check(b.records[0].since == 3011 && b.records[1].since == 3020, "stage: an adopted record keeps its since; a new one gets this revision");
    check(b.records[1].removal == kRemovalKeep && b.records[1].base == F(5) && b.records[1].last == F(9), "stage: a once record's removal, base and last");
    check(e.session_only() == 1, "stage: a record whose key has no saved identity is not saved (counted)");

    // a carried record whose mod wrote the same field of the same key again: the live one wins
    FakeCore core2;
    FakeHost host2;
    host2.mods["my-mod"] = OwnerState::Loaded;
    Engine f(core2, host2);
    f.load(one("worldState", {once_rec("world", 1, "timeOfDay", "my-mod", F(1), F(2))}), 10, 0);  // "world" unmatched here
    core2.live["worldState"] = {LiveRecord{1, "timeOfDay", kWorld, "my-mod", 1, Kind::Once, kHoldNone, {}, {}, 0, kRemovalRevert, F(5), F(6), {}}};
    host2.persisted["5:0"] = "world";
    const Bundle w = decode(f.stage(11, kMin).at(0).second).bundle;
    check(w.records.size() == 1 && w.records[0].last == F(6), "stage: a carried record superseded by the mod's live one is dropped");

    f.close();
    check(f.carried() == 0 && f.stage(12, kMin).size() == 1, "close: what was loaded goes with the world");
}

void test_restore_missing_owner() {
    auto add_pet = [](FakeCore& c) {
        FieldTable p;
        p.registry = "petState";
        p.schema = "0.1.0";
        p.fields = {{11, "taming.heldRefunds", 6, true}};
        c.tables["petState"] = p;
        c.regs.push_back("petState");
    };
    auto refund_rec = [](const std::string& key, const std::string& owner, const std::string& list,
                         uint32_t removal = kRemovalKeep, bool released = false) {
        Record r;
        r.key = key;
        r.field = 11;
        r.name = "taming.heldRefunds";
        r.owner = owner;
        r.generation = 1;
        r.kind = Kind::Once;
        r.removal = removal;
        r.base.list = "[]";
        r.last.list = list;
        r.since = 100;
        r.released = released;
        return r;
    };
    const Key kPetA{6, 101, 0}, kPetB{6, 202, 0};

    // 1. Missing mod on KILN_GATE_F_RESTORE + KEEP stays parked as owner_missing across 5 loads (past kDropAfterLoads=3
    //    and past kMatchWindowMs), with missed=0, written back unchanged every save, no duplicate rows on pump, and
    //    adopted when the mod returns.
    {
        FakeCore core;
        add_pet(core);
        FakeHost host;
        host.keys["pet:101"] = {Match::Matched, kPetA};
        host.keys["pet:202"] = {Match::Matched, kPetB};
        host.persisted["6:101"] = "pet:101";
        host.persisted["6:202"] = "pet:202";
        host.mods["mod-a"] = OwnerState::Loaded;
        host.mods["mod-b"] = OwnerState::Absent;  // missing (uninstalled or .disabled)
        Engine e(core, host);
        const std::string list_a = R"([{"item":"0x1","attempt":"a"}])";
        const std::string list_b = R"([{"item":"0x2","attempt":"b"}])";
        auto bundles = one("petState", {refund_rec("pet:101", "mod-a", list_a), refund_rec("pet:202", "mod-b", list_b)});

        // Five consecutive starts without mod-b: mod-a works live; only mod-b stays parked, never a miss, never dropped
        for (int load = 1; load <= 5; ++load) {
            core.calls.clear();
            LiveRecord live_a{11, "taming.heldRefunds", kPetA, "mod-a", 1, Kind::Once, kHoldNone, {}, {}, 0, kRemovalKeep,
                              Value{}, Value{}, {}};
            live_a.base.list = "[]";
            live_a.last.list = list_a;
            core.live["petState"] = {live_a};
            e.load(bundles, 200 + load, 0);
            check(core.count("adopt") == 1 && core.calls[0].owner == "mod-a" && core.count("remove") == 0 && e.carried() == 1,
                  ("restore-missing load " + std::to_string(load) + ": loaded mod adopted, missing mod parked (not removed)").c_str());
            check(e.missing_owners() == std::vector<std::string>{"mod-b"},
                  ("restore-missing load " + std::to_string(load) + ": missing_owners names mod-b").c_str());
            const size_t rows_before = e.rows().size();
            e.pump(2 * kMin);
            e.pump(11 * kMin);
            e.pump(20 * kMin);
            check(e.rows().size() == rows_before && e.carried() == 1,
                  ("restore-missing load " + std::to_string(load) + ": pumps neither drop nor duplicate parked rows").c_str());
            bundles = e.stage(300 + load, 21 * kMin);
            const Bundle b = decode(bundles.at(0).second).bundle;
            bool ok_a = false, ok_b = false;
            for (const Record& r : b.records) {
                ok_a |= r.owner == "mod-a" && r.key == "pet:101" && r.last.list == list_a && r.parked.empty();
                ok_b |= r.owner == "mod-b" && r.key == "pet:202" && r.last.list == list_b && r.parked == "owner_missing" &&
                        r.missed == 0 && r.since == 100;
            }
            check(b.records.size() == 2 && ok_a && ok_b,
                  ("restore-missing load " + std::to_string(load) + ": both records saved; mod-b unchanged with missed 0").c_str());
        }

        // Format-1 round trip: owner_missing carries no extra format/members (33.28 decode reads it cleanly)
        const DecodeResult rt = decode(bundles.at(0).second);
        check(rt.status == DecodeResult::Status::Ok && rt.skipped == 0 && rt.bundle.format == 1 &&
                  encode(rt.bundle) == bundles.at(0).second,
              "restore-missing: format-1 bundle with owner_missing round-trips byte for byte");

        // mod-b comes back on the next start: adopted once, parked cleared
        core.calls.clear();
        host.mods["mod-b"] = OwnerState::Loaded;
        e.load(bundles, 400, 0);
        check(core.count("adopt") == 2 && core.count("remove") == 0 && e.carried() == 0 && e.missing_owners().empty(),
              "restore-missing: when mod-b returns on a later start, both mods adopt cleanly");
    }

    // 2. Two mods on the EXACT SAME key of a KILN_GATE_F_RESTORE field: mod-a's live write never clobbers mod-b's
    //    parked record; and if mod-b loads mid-session (or writes before pump), it adopts / supersedes cleanly.
    {
        FakeCore core;
        add_pet(core);
        FakeHost host;
        host.keys["pet:101"] = {Match::Matched, kPetA};
        host.persisted["6:101"] = "pet:101";
        host.mods["mod-a"] = OwnerState::Loaded;
        host.mods["mod-b"] = OwnerState::Absent;
        Engine e(core, host);
        const std::string list_a = R"([{"item":"0xa"}])", list_b = R"([{"item":"0xb"}])", list_b2 = R"([{"item":"0xb2"}])";
        e.load(one("petState", {refund_rec("pet:101", "mod-a", list_a), refund_rec("pet:101", "mod-b", list_b)}), 500, 0);
        LiveRecord live_a{11, "taming.heldRefunds", kPetA, "mod-a", 1, Kind::Once, kHoldNone, {}, {}, 0, kRemovalKeep,
                          Value{}, Value{}, {}};
        live_a.base.list = "[]";
        live_a.last.list = list_a;
        core.live["petState"] = {live_a};
        const auto staged = e.stage(501, kMin);
        const Bundle b = decode(staged.at(0).second).bundle;
        check(b.records.size() == 2 && b.records[0].owner == "mod-a" && b.records[1].owner == "mod-b" &&
                  b.records[1].parked == "owner_missing" && b.records[1].last.list == list_b,
              "restore-missing same key: mod-a's live record preserves mod-b's parked record beside it");

        // mod-b loads mid-session: pump adopts it after re-matching its key
        host.mods["mod-b"] = OwnerState::Loaded;
        const size_t asked = host.asked.size();
        e.pump(2 * kMin);
        check(core.count("adopt") == 2 && e.carried() == 0 && host.asked.size() == asked + 1,
              "restore-missing mid-session: mod-b loading later re-matches and adopts");

        // A live write by mod-b while its old record is still carried supersedes the parked record cleanly
        e.load(staged, 502, 0);
        host.mods["mod-b"] = OwnerState::Absent;
        e.load(staged, 503, 0);
        LiveRecord live_b{11, "taming.heldRefunds", kPetA, "mod-b", 1, Kind::Once, kHoldNone, {}, {}, 0, kRemovalKeep,
                          Value{}, Value{}, {}};
        live_b.base.list = "[]";
        live_b.last.list = list_b2;
        core.live["petState"] = {live_a, live_b};
        const auto after_new = e.stage(504, kMin);
        const Bundle b2 = decode(after_new.at(0).second).bundle;
        bool has_b2 = false, has_old_b = false;
        for (const Record& r : b2.records) {
            has_b2 |= r.owner == "mod-b" && r.last.list == list_b2 && r.parked.empty();
            has_old_b |= r.owner == "mod-b" && r.last.list == list_b;
        }
        check(has_b2 && !has_old_b && e.carried() == 0,
              "restore-missing: a new live write by mod-b is never refused and supersedes the parked record");
    }

    // 3. Controls: released=true is still removed, removal=revert is still removed, failed mod stays owner_failed,
    //    and non-RESTORE KEEP is still kept/dropped.
    {
        FakeCore core;
        add_pet(core);
        FakeHost host;
        host.keys["pet:101"] = {Match::Matched, kPetA};
        host.keys["world"] = {Match::Matched, kWorld};
        host.mods["rel-mod"] = OwnerState::Loaded;      // released=true still removed even if loaded
        host.mods["rev-mod"] = OwnerState::Absent;      // removal=revert on RESTORE still removed
        host.mods["fail-mod"] = OwnerState::Installed;  // installed but failed still owner_failed
        host.mods["keep-mod"] = OwnerState::Absent;     // non-RESTORE KEEP still kept & dropped
        Engine e(core, host);
        auto p = one("petState", {refund_rec("pet:101", "rel-mod", R"([{"r":1}])", kRemovalKeep, true),
                                  refund_rec("pet:101", "rev-mod", R"([{"r":2}])", kRemovalRevert, false),
                                  refund_rec("pet:101", "fail-mod", R"([{"r":3}])", kRemovalKeep, false)});
        auto w = one("worldState", {once_rec("world", 1, "timeOfDay", "keep-mod", F(100), F(600), kRemovalKeep)});
        p.insert(p.end(), w.begin(), w.end());
        e.load(p, 600, 0);
        std::set<std::string> removed_owners;
        for (const auto& c : core.calls)
            if (c.what == "remove") removed_owners.insert(c.owner);
        check(removed_owners == std::set<std::string>{"rel-mod", "rev-mod", "keep-mod"},
              "restore-missing controls: released, revert-on-restore, and non-restore keep are all still removed");
        const auto staged = e.stage(601, kMin);
        const Record* f = find_rec(staged, "petState");
        check(e.carried() == 1 && f && f->owner == "fail-mod" && f->parked == "owner_failed" && e.missing_owners().empty(),
              "restore-missing controls: failed mod still parks as owner_failed (not owner_missing)");
    }
}

void test_refusals() {
    FakeCore core;
    FakeHost host;
    host.keys["world"] = {Match::Matched, kWorld};
    host.keys[kWolfText] = {Match::Matched, kWolf};
    host.keys["i:5f1c09aa31d2e0b4"] = {Match::NoMatcher, {}};
    host.mods["my-mod"] = OwnerState::Loaded;
    host.mods["stale-mod"] = OwnerState::Loaded;
    core.refuse["my-mod"] = "gate:unmapped: not mapped on this build";
    core.refuse["stale-mod"] = "gate:stale_key: the id names another creature";
    Engine e(core, host);
    auto b = one("worldState", {once_rec("world", 1, "timeOfDay", "my-mod", F(1), F(2))});
    auto c = one("creatureState", {hold_rec(kWolfText, 7, "attributes.stamina", "stale-mod"),
                                   once_rec("i:5f1c09aa31d2e0b4", 1, "health", "my-mod", I(1), I(2))});
    b.insert(b.end(), c.begin(), c.end());
    e.load(b, 10, 0);
    e.pump(11 * kMin);
    const auto staged = e.stage(11, 11 * kMin);
    std::map<std::string, std::string> by(staged.begin(), staged.end());
    const Bundle w = decode(by["worldState"]).bundle, cs = decode(by["creatureState"]).bundle;
    check(w.records.size() == 1 && w.records[0].parked == "gate:unmapped" && w.records[0].missed == 0,
          "refusal: an adopt the core refuses (unmapped field) is parked with its token, not a miss");
    check(cs.records.size() == 2 && cs.records[0].parked == "gate:stale_key" && cs.records[0].missed == 1,
          "refusal: a stale key counts as a load without a match");
    check(cs.records[1].parked == "no_matcher" && cs.records[1].missed == 0, "refusal: a key kind this build cannot match is kept, never a miss");
}

}  // namespace

int main() {
    test_codec();
    test_migration();
    test_adopt();
    test_unmatched_dropped_after_three();
    test_waiting_then_matched();
    test_away_never_missed();
    test_failed_owner_parked();
    test_missing_mod_revert_keep();
    test_owner_states();
    test_owner_states_host_wins();
    test_removal_waits_for_its_key();
    test_released_removed_not_adopted();
    test_fields_and_bundles();
    test_stage_live();
    test_restore_missing_owner();
    test_refusals();
    std::printf("gate_save_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
