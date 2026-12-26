// SPDX-License-Identifier: MIT
// Run the production guard over the recorded types, then change one fact at a time.
#include "types_guard.h"
#include "nlohmann/json.hpp"
#include <algorithm>
#include <fstream>
#include <iostream>
#include <map>
#include <string_view>

using Json = nlohmann::json;
struct KilnType { Json row; };

namespace {
std::map<std::string, KilnType, std::less<>> types;

const KilnType* lookup(std::string_view name) {
    auto it = types.find(name);
    return it == types.end() ? nullptr : &it->second;
}

KilnStr text(const Json& j) {
    const auto& s = j.get_ref<const std::string&>();
    return {s.data(), s.size()};
}

KilnTypesApi recorded_types() {
    KilnTypesApi api{};
    api.header.size = sizeof api;
    api.type_by_name = [](KilnStr n) { return lookup({n.ptr, n.len}); };
    api.type_info = [](const KilnType* t, KilnTypeInfo* out) -> KilnResult {
        const auto& r = t->row;
        out->qualified_name = text(r.at("qualifiedName"));
        out->kind = r.at("kind");
        out->type_size = r.at("size");
        if (r.contains("inner")) out->inner = lookup(r.at("inner").get<std::string>());
        for (auto key : {"fields", "values"})
            if (r.contains(key)) out->field_count = r.at(key).size();
        return KILN_OK;
    };
    api.type_field = [](const KilnType* t, uint32_t i, KilnTypeField* out) -> KilnResult {
        const auto& f = t->row.at("fields").at(i);
        *out = {text(f.at("name")), lookup(f.at("type").get<std::string>()), f.at("offset")};
        return out->type ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    api.type_enum = [](const KilnType* t, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        const auto& v = t->row.at("values").at(i);
        *name = text(v.at("name"));
        *value = v.at("value");
        return KILN_OK;
    };
    return api;
}
}

bool complete_log(const kcc::GuardResult& guard) {
    static std::string line;
    static int32_t level;
    KilnApi sink{};
    sink.log = [](KilnOwner, int32_t severity, KilnStr msg) {
        level = severity;
        line.assign(msg.ptr, msg.len);
    };
    line.clear();
    kcc::log_guard(&sink, 1, guard);
    const auto prefix = "guard: " + std::to_string(guard.matched) + " of " + std::to_string(guard.total) +
                        " field paths matched (broker " + (guard.broker_ok ? "ok" : "MISMATCH") +
                        ", footprint " + (guard.footprint_ok ? "ok" : "MISMATCH") + "): ";
    if (line == prefix + guard.line && level == (guard.broker_ok ? KILN_LOG_INFO : KILN_LOG_WARN)) return true;
    std::cerr << "expected the complete guard log (" << prefix.size() + guard.line.size() << " bytes), got " << line.size() << '\n';
    return false;
}

int main(int argc, char** argv) {
    if (!complete_log(kcc::run_guard(nullptr, nullptr))) return 1;
    const auto api = recorded_types();
    auto check = [&] { return kcc::run_guard(&api, nullptr); };
    int checked = 0;
    for (int i = 1; i < argc; ++i) {
        types.clear();
        const auto doc = Json::parse(std::ifstream(argv[i]));
        for (const auto& r : doc.at("types")) types[r.at("qualifiedName").get<std::string>()].row = r;
        if (!lookup("keen::ecs::Actor")) continue;
        // The dumps have no dynamic components: this one is as docs/re/player-state.md found it.
        if (!lookup("keen::ecs::DynamicLocomotion"))
            types["keen::ecs::DynamicLocomotion"].row = Json::parse(R"({"qualifiedName": "keen::ecs::DynamicLocomotion", "kind": 18,
                "size": 456, "fields": [{"name": "state", "offset": 89, "type": "keen::ecs::LocomotionState"}]})");
        auto good = check();
        if (good.matched != good.total) {
            std::cerr << argv[i] << " " << good.line << '\n';
            return 1;
        }
        if (!complete_log(good)) return 1;
        ++checked;
        auto& values = types.at("keen::actor::JumpType").row.at("values");
        values.push_back({{"name", "Other"}, {"value", 1}});
        const auto alias = check();
        values.erase(values.end() - 1);
        auto& fields = types.at("keen::ecs::ActorInput").row.at("fields");
        auto jump = std::find_if(fields.begin(), fields.end(), [](const Json& f) { return f.at("name") == "externalTriggerJumpType"; });
        if (jump == fields.end()) return 1;
        const auto jump_type = jump->at("type");
        (*jump)["type"] = "keen::ecs::LocomotionSpeedSelector";
        const auto wrong = check();
        (*jump)["type"] = jump_type;
        // A movement state that moved costs only the water.
        auto& state = types.at("keen::ecs::DynamicLocomotion").row.at("fields").at(0).at("offset");
        state = 90;
        const auto moved = check();
        state = 89;
        if (!good.water_ok || moved.water_ok || !moved.broker_ok || !moved.flight_ok || !moved.flight_run_ok || !moved.ground_ok) {
            std::cerr << "the movement state moved: " << moved.line << '\n';
            return 1;
        }
        // A moved ability mask costs only the giving back of moving and turning.
        auto& base = types.at("keen::ecs::BaseActor").row.at("fields");
        auto abilities = std::find_if(base.begin(), base.end(), [](const Json& f) { return f.at("name") == "currentAbilityMask"; });
        if (abilities == base.end()) return 1;
        const auto at = abilities->at("offset");
        (*abilities)["offset"] = 3076;
        const auto shifted = check();
        (*abilities)["offset"] = at;
        if (!good.abilities_ok || shifted.abilities_ok || !shifted.broker_ok || !shifted.ground_ok) {
            std::cerr << "the ability mask moved: " << shifted.line << '\n';
            return 1;
        }
        auto& action = types.at("keen::actor::ActionSequence").row.at("size");
        const auto old_size = action;
        action = 1;
        const auto short_action = check();
        action = old_size;
        types.at("keen::Bitmask64<keen::actor::StateFlag>").row["inner"] = "keen::actor::ActionSequenceFlags";
        const auto mask = check();
        if (alias.jump_ok || wrong.jump_ok || !alias.ground_ok || !wrong.ground_ok || mask.broker_ok || short_action.broker_ok) {
            std::cerr << "aliased jump allowed=" << alias.jump_ok << ", unrelated jump field allowed=" << wrong.jump_ok
                      << ", wrong actor mask allowed=" << mask.broker_ok << ", short action allowed=" << short_action.broker_ok << '\n';
            return 1;
        }
    }
    std::cout << "production layout guard passed on " << checked << " recorded builds and their altered layouts\n";
    return checked ? 0 : 1;
}
