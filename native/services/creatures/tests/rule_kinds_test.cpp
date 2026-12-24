// SPDX-License-Identifier: MIT
// Kiln's own rule entries from the JSON a mod's arsenal is sent as (arsenal.cpp) to what the game's job threads do with them
// (rules.cpp), with no game or Wine: any condition slot and any handler id, each argument whole.
#include <cassert>
#include <cstdarg>
#include <iostream>
#include <memory>
#include "services/game_functions_core.h"
#include "../rules.cpp"
#include "../arsenal.cpp"

namespace {
int failures = 0;
void check(bool ok, const std::string& what) {
    if (!ok) ++failures, std::cerr << "FAIL: " << what << "\n";
}
struct Call {
    uint32_t entity, id, arg;
    void* user;
    bool operator==(const Call&) const = default;
};
std::vector<Call> g_calls;
}

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 1;
Layout L;
Fns fn;
Features F;
void logf(int, const char*, ...) {}
bool on_tick() { return true; }
uintptr_t world() { return 0x1000; }
bool entity_exists(KilnEntity e) { return e == 1; }
void* component(KilnEntity, uint32_t, uint32_t*) { return nullptr; }
bool seh_read(const void*, void*, size_t) { return false; }
bool seh_write(void*, const void*, size_t) { return false; }
bool seh_current_entity(void*, uint32_t* out) { return *out = 1, true; }
bool brains_switch_for(KilnEntity) { return true; }
void brains_stop_walker(KilnEntity) {}
// the game's own entries need its reflection, which isn't here
bool type_info(std::string_view name, TypeInfo*, std::string* err) { return *err = "no type " + std::string(name), false; }
bool resolve_path(const TypeInfo&, std::string_view, FieldRef*, std::string*) { return false; }
bool parse_value(const FieldRef&, std::string_view, uint8_t*, std::string*) { return false; }
bool field_layout(const TypeInfo&, std::string_view, uint32_t*, uint32_t*) { return false; }
bool parse_guid(std::string_view, uint8_t*) { return false; }
std::string guid_text(const uint8_t*) { return {}; }
void ai_behavior_guard_arm() {}
}

int main() {
    using namespace kcr;
    KilnApi api{};  // the rule dispatcher is there; the game's arsenal constant is not asked for here
    api.size = sizeof api;
    api.feature = [](KilnStr) { return true; };
    api.constant = [](KilnStr, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    g_api = &api;
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) -> bool { return *out = 0x2000, true; };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        return *out = 1, KILN_OK;
    };
    auto core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    kiln::gate::functions::bind(core->table());
    L.ctx_dyn = 0;
    rules_resolve();
    assert(rules_ensure_hooks() && g_rule_hooks);

    RuleUses uses;
    std::string err;
    // a variant as the arsenal holds it: the hash, then where its bytes are from there
    struct Variant {
        uint32_t hash = 0, rel = 4;
        alignas(4) uint8_t bytes[64] = {};
    };
    const auto encode = [&](const char* text, bool action, Variant* v) {
        RawVar raw;
        err.clear();
        const json j = json::parse(text);
        if (!(action ? encode_action(j, &raw, &uses, &err) : encode_constraint(j, &raw, &uses, &err))) return false;
        assert(raw.bytes.size() <= sizeof v->bytes);
        v->hash = raw.hash;
        std::memcpy(v->bytes, raw.bytes.data(), raw.bytes.size());
        return true;
    };
    uint8_t ctx[64]{};
    const auto holds = [&](Variant& v) {
        uint8_t out[16]{};
        assert(gf::creatures::constraintEval::invoke_for_test(out, ctx, &v, nullptr).ok());
        return out[8] != 0;
    };
    const auto run = [&](Variant& v) { assert(gf::creatures::actionExec::invoke_for_test(ctx, nullptr, &v, 0).ok()); };

    for (const uint32_t slot : {0u, 255u, 256u, 70'000u, 4'294'967'295u}) {
        Variant v;
        const std::string n = std::to_string(slot);
        check(encode(("{\"kiln\":\"condition\",\"slot\":" + n + "}").c_str(), false, &v), "a condition with slot " + n + ": " + err);
        check(!holds(v), "slot " + n + " has no value yet");
        rules_pre_work();
        check(g_work.size() == 1 && g_work.front().work.kind == KILN_RULE_WORK_CONDITION && g_work.front().work.id == slot, "slot " + n + " is asked for");
        g_work.clear();
        check(rules_condition_set_api(1, slot, 1) == KILN_OK, "slot " + n + " gets one");
        rules_publish();
        check(holds(v), "slot " + n + " holds");
        uint64_t evaluated = 0, truthy = 0;
        check(rules_condition_stats_api(slot, &evaluated, &truthy) == KILN_OK && evaluated == 2 && truthy == 1, "slot " + n + " counts");
    }
    for (const char* bad : {R"({"kiln":"condition"})", R"({"kiln":"condition","slot":-1})", R"({"kiln":"condition","slot":1.5})",
                            R"({"kiln":"condition","slot":"7"})", R"({"kiln":"condition","slot":4294967296})"}) {
        Variant v;
        check(!encode(bad, false, &v) && err.find("\"slot\", a whole number from 0 up") != std::string::npos, std::string(bad) + ": " + err);
    }

    const KilnRuleJobFn note = [](KilnEntity e, uint32_t id, uint32_t arg, void* user) -> uint32_t {
        g_calls.push_back({e, id, arg, user});
        return arg != 0;
    };
    int tag = 0;
    for (const uint32_t id : {1u, 63u, 64u, 70'000u, 4'294'967'295u}) {
        Variant when, act, none;
        const std::string n = std::to_string(id);
        check(encode(("{\"kiln\":\"job\",\"id\":" + n + ",\"arg\":100000}").c_str(), false, &when), "a job condition with id " + n + ": " + err);
        check(encode(("{\"kiln\":\"job\",\"id\":" + n + ",\"arg\":4000000000}").c_str(), true, &act), "a job action with id " + n + ": " + err);
        check(encode(("{\"kiln\":\"job\",\"id\":" + n + "}").c_str(), false, &none), "a job condition without an argument: " + err);
        g_calls.clear();
        check(!holds(when), "no handler " + n + " yet");
        run(act);
        check(g_calls.empty(), "nothing runs for it");
        check(rules_job_handler_api(7, id, note, &tag) == KILN_OK, "handler " + n + " after the rules that name it");
        const bool yes = holds(when), no = holds(none);
        run(act);
        check(yes && !no && g_calls == std::vector<Call>{{1, id, 100'000, &tag}, {1, id, 0, &tag}, {1, id, 4'000'000'000u, &tag}},
              "handler " + n + " runs for each, with the whole argument");
    }
    for (const char* bad : {R"({"kiln":"job"})", R"({"kiln":"job","id":0})", R"({"kiln":"job","id":-1})", R"({"kiln":"job","id":"5"})",
                            R"({"kiln":"job","id":4294967296})"})
        for (const bool action : {false, true}) {
            Variant v;
            check(!encode(bad, action, &v) && err.find("\"id\", a whole number from 1 up") != std::string::npos, std::string(bad) + ": " + err);
        }
    // an argument in 32 bits: an integer wraps, a fraction is cut off, and a number no integer holds is 0 (no undefined cast)
    for (const auto& [text, want] : std::vector<std::pair<std::string, uint32_t>>{
             {"7.9", 7u}, {"-1", 4'294'967'295u}, {"-2.5", 4'294'967'294u}, {"1e30", 0u}, {"-1e30", 0u}}) {
        Variant act;
        check(encode(("{\"kiln\":\"job\",\"id\":64,\"arg\":" + text + "}").c_str(), true, &act), "a job action with the argument " + text + ": " + err);
        g_calls.clear();
        run(act);
        check(g_calls == std::vector<Call>{{1, 64, want, &tag}}, "the argument " + text + " is " + std::to_string(want));
    }

    rules_close_owner(7);
    rules_lifetime_unload(nullptr);
    g_rule_hooks.store(false);
    subs().constraint.reset();
    subs().action.reset();
    kiln::gate::functions::bind(nullptr);
    core.reset();
    if (failures) return std::cerr << "creatures rule kinds: " << failures << " failure(s)\n", 1;
    std::cout << "creatures rule kinds: conditions and job handlers passed\n";
}
