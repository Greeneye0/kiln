// SPDX-License-Identifier: MIT
// kiln.combat's inline hit layout (inline_hit_layout.h: resolve, then agrees) over the game's own reflection of every build
// Kiln has a type dump of (sigdb/types/<side>/<exe sha256>.json, what kiln.types reads at run time), against that build's
// sigdb captures of the hit hooks (sigdb/builds/<side>/<exe sha256>.json, constants combat/hit.*). combat.before_hit was
// off on every build from 0.2.0-dev.32.23 to 33.19 because resolve() read the record's own fields only, and most of them
// are its bases' (HitEvent, BaseHitEvent): this test fails on that code. Then one fact changes at a time, as a game update
// could change it, and each change must refuse with its reason: an entity id that grows to 8 bytes, a base the reflection
// no longer names, a record that grows, a capture that moves, a shadowed field or an unsafe field range.
//   inline-hit-dump-test <repo root> <dump.json>...
#include "../inline_hit_layout.h"
#include "../reflected_hit.h"

#include <cstdio>
#include <fstream>
#include <map>
#include <set>
#include <string>
#include <string_view>

#include "nlohmann/json.hpp"

using Json = nlohmann::json;
struct KilnType {
    Json row;
};

namespace {
std::map<std::string, KilnType, std::less<>> types;

const KilnType *lookup(std::string_view name) {
    const auto it = types.find(name);
    return it == types.end() ? nullptr : &it->second;
}
KilnStr text(const Json &j) {
    const auto &s = j.get_ref<const std::string &>();
    return {s.data(), s.size()};
}
// kiln.types over one dump: a struct's base is its "inner", as kiln-types.dll reports it from the game's type table.
KilnTypesApi recorded() {
    KilnTypesApi api{};
    api.header = {sizeof api, KILN_TYPES_VERSION};
    api.type_by_name = [](KilnStr n) { return lookup({n.ptr, n.len}); };
    api.type_info = [](const KilnType *t, KilnTypeInfo *out) -> KilnResult {
        if (!t || !out || out->size < sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
        const uint32_t size = out->size;
        *out = KilnTypeInfo{};
        out->size = size;
        const auto &r = t->row;
        out->name = text(r.at("name"));
        out->qualified_name = text(r.at("qualifiedName"));
        out->kind = r.at("kind");
        out->type_size = r.at("size");
        if (r.contains("inner")) out->inner = lookup(r.at("inner").get<std::string>());
        for (const char *key : {"fields", "values"})
            if (r.contains(key)) out->field_count = static_cast<uint32_t>(r.at(key).size());
        return KILN_OK;
    };
    api.type_field = [](const KilnType *t, uint32_t i, KilnTypeField *out) -> KilnResult {
        if (!t || !out || !t->row.contains("fields") || i >= t->row.at("fields").size()) return KILN_ERR_NOT_FOUND;
        const auto &f = t->row.at("fields").at(i);
        *out = KilnTypeField{};
        out->name = text(f.at("name"));
        out->type = lookup(f.at("type").get<std::string>());
        out->offset = f.at("offset");
        return out->type ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    api.type_enum = [](const KilnType *t, uint32_t i, KilnStr *name, int64_t *value) -> KilnResult {
        if (!t || !t->row.contains("values") || i >= t->row.at("values").size() || !name || !value) return KILN_ERR_NOT_FOUND;
        const auto &v = t->row.at("values").at(i);
        *name = text(v.at("name"));
        *value = v.at("value");
        return KILN_OK;
    };
    return api;
}
bool load(const std::string &path, Json *out) {
    std::ifstream f(path);
    if (!f) return false;
    *out = Json::parse(f, nullptr, false);
    return !out->is_discarded();
}
int64_t constant(const Json &build, const char *name) {
    if (!build.contains("constants")) return -1;
    const auto &c = build.at("constants");
    if (!c.contains(name) || !c.at(name).is_string()) return -1;
    return static_cast<int64_t>(std::stoll(c.at(name).get<std::string>(), nullptr, 0));
}
}  // namespace

int main(int argc, char **argv) {
    using namespace kc::inlinehit;
    if (argc < 3) {
        std::fprintf(stderr, "usage: %s <repo root> <sigdb/types dump>...\n", argv[0]);
        return 2;
    }
    const std::string repo = argv[1];
    int checks = 0, failed = 0, builds = 0;
    auto check = [&](bool ok, const std::string &what) {
        ++checks;
        if (!ok) {
            ++failed;
            std::printf("FAIL %s\n", what.c_str());
        }
    };
    // the builds a player runs today (33.20): client 27410447 / server 27410843, and the qualified 27234833 / 27235125
    std::set<std::string> want = {"189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478",
                                  "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427",
                                  "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6",
                                  "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3"};
    const KilnTypesApi api = recorded();
    for (int a = 2; a < argc; ++a) {
        Json dump, build;
        if (!load(argv[a], &dump) || !dump.is_object()) {
            check(false, std::string("read ") + argv[a]);
            continue;
        }
        if (dump.value("schema", 0) != 2) {
            std::printf("skip %s (not a typedump schema-2 dump)\n", argv[a]);
            continue;
        }
        types.clear();
        for (const auto &row : dump.at("types")) types[row.at("qualifiedName").get<std::string>()] = KilnType{row};
        const std::string side = dump.at("side"), sha = dump.at("exe_sha256");
        const std::string tag = side + " " + sha.substr(0, 8);
        check(std::string_view(argv[a]).ends_with("/" + side + "/" + sha + ".json"), tag + ": matching dump identity");
        if (!lookup("keen::ecs::HitCandidate")) {
            check(false, tag + ": no keen::ecs::HitCandidate in a full dump");
            continue;
        }
        if (!load(repo + "/sigdb/builds/" + side + "/" + sha + ".json", &build) || !build.is_object()) {
            check(false, tag + ": missing or invalid sigdb build record");
            continue;
        }
        check(build.value("sha256", "") == sha && build.value("side", "") == side, tag + ": matching build identity");
        const std::string label = tag + " (" + std::to_string(build.value("steam_build", 0)) + ")";
        ++builds;
        want.erase(sha);
        kc::HitOffsets c;
        c.size = constant(build, "combat/hit.size");
        c.root_source = constant(build, "combat/hit.root_source"), c.source = constant(build, "combat/hit.source");
        c.root_target = constant(build, "combat/hit.root_target"), c.target = constant(build, "combat/hit.target");
        c.health_change = constant(build, "combat/hit.health_change"), c.flags = constant(build, "combat/hit.flags");
        c.impact = constant(build, "combat/hit.impact"), c.kind = constant(build, "combat/hit.kind");

        // the cause: the hook's first field is a base's, invisible to an own-fields-only lookup
        uint64_t own = 0;
        uint32_t own_width = 0;
        check(!kiln::game_enum::field(&api, "keen::ecs::HitCandidate", "rootSourceId", &own, &own_width),
              label + ": rootSourceId is not one of HitCandidate's own fields (it is BaseHitEvent's)");

        auto l = resolve(&api, static_cast<uint32_t>(c.size));
        check(c.size == 0x150 && l.ok, label + ": the reflected layout resolves (" + l.why + ")");
        const bool matched = agrees(l, c);
        check(matched && l.ok, label + ": it agrees with the hook's captures (" + l.why + ")");
        // the reflected offsets of every field facts() reads and changed() writes, as EMF's layout has them
        const std::pair<Field, uint64_t> expect[] = {
            {Attacker, 0x90}, {Part, 0x94},    {Flags, 0x98},    {Target, 0xA0},     {Source, 0xA4},  {WeaponEntity, 0xAC},
            {Amount, 0xBC},   {Stamina, 0xC0}, {Impact, 0xD4},   {Weapon, 0xD8},     {Types, 0xDC},   {Attacks, 0xDF},
            {Reaction, 0xE0}, {Faction, 0xF0}, {Position, 0x6C}, {Program, 0x58},    {Kind, 0x144},   {From, 0x148}};
        for (const auto &[f, at] : expect)
            check(l.at[f] == at, label + ": HitCandidate." + kNames[f] + " at " + hex(l.at[f]) + ", expected " + hex(at));
        check(l.handles == 2 && l.item == 8 && l.destructible_health == 0 && l.destructible_bytes == 2,
              label + ": CombatFlags.handleHits, ItemState.itemId, Destructible.maxHealth");
        // the materials a hit's sound and sparks go by (since 0.2.0-dev.33.28)
        std::string why;
        const auto m = kc::check_material_layout(&api, c.size, &why);
        check(m.ok && m.a == 0x64 && m.b == 0x68, label + ": materialA / materialB resolve (" + why + ")");

        // one change at a time; each must refuse, naming what changed
        Json saved = types.at("keen::ecs::EntityId").row;
        types.at("keen::ecs::EntityId").row["size"] = 8;  // a game that widens its entity ids
        auto wide = resolve(&api, 0x150);
        check(!wide.ok && wide.why == "keen::ecs::HitCandidate.rootSourceId is 8 bytes on this build, but Kiln reads 4",
              label + ": 8-byte entity ids refuse (" + wide.why + ")");
        types.at("keen::ecs::EntityId").row = saved;

        saved = types.at("keen::ecs::HitEvent").row;
        types.at("keen::ecs::HitEvent").row.erase("inner");  // the reflection no longer names BaseHitEvent as its base
        auto lost = resolve(&api, 0x150);
        check(!lost.ok && lost.why == "keen::ecs::HitCandidate.rootSourceId is missing from the record and its base classes",
              label + ": a missing base refuses (" + lost.why + ")");
        types.at("keen::ecs::HitEvent").row = saved;

        saved = types.at("keen::ecs::HitCandidate").row;
        types.at("keen::ecs::HitCandidate").row["size"] = 0x158;  // a grown record: the hook's captured size no longer fits
        check(!resolve(&api, 0x150).ok, label + ": a record of another size refuses");
        types.at("keen::ecs::HitCandidate").row = saved;

        // None of these mutations changes any of the eight code captures. The first matching name is unsafe:
        // changed() could write stamina into the derived record's padding or into a different live field.
        auto &candidate = types.at("keen::ecs::HitCandidate").row;
        auto &event = types.at("keen::ecs::HitEvent").row;
        const Json shadow = {{"name", "staminaChange"}, {"offset", 0x104}, {"type", "keen::sint32"}};
        candidate["fields"].push_back(shadow);
        auto ambiguous = resolve(&api, 0x150);
        check(!ambiguous.ok && ambiguous.why.find("staminaChange") != std::string::npos,
              label + ": a derived field shadowing HitEvent.staminaChange refuses");
        candidate = saved;

        const Json event_saved = event;
        event["fields"].push_back(shadow);
        event["fields"].back()["offset"] = 0xf4;  // padding inside HitEvent
        auto duplicate = resolve(&api, 0x150);
        check(!duplicate.ok && duplicate.why.find("staminaChange") != std::string::npos,
              label + ": two fields of one class with the same name refuse");
        event = event_saved;
        for (const int at : {0xf6, 0xc8, 0xbe}) {  // crosses HitEvent's end, aliases aggro, straddles healthChange
            for (auto &f : event["fields"])
                if (f.at("name") == "staminaChange") f["offset"] = at;
            auto bad = resolve(&api, 0x150);
            check(!bad.ok && bad.why.find("staminaChange") != std::string::npos,
                  label + ": unsafe HitEvent.staminaChange at " + hex(at) + " refuses");
            event = event_saved;
        }
        event["inner"] = "keen::ecs::HitCandidate";
        check(!resolve(&api, 0x150).ok, label + ": a cycle refuses");
        event = event_saved;
        auto &base = types.at("keen::ecs::BaseHitEvent").row;
        const auto base_parent = base.at("inner");
        base["inner"] = "keen::ecs::HitEvent";  // all requested names were found before the cycle
        check(!resolve(&api, 0x150).ok, label + ": a cycle after the last match refuses");
        base["inner"] = base_parent;

        auto moved = resolve(&api, 0x150);
        check(moved.ok, label + ": the original record was restored before checking the capture");
        auto shifted = c;
        shifted.health_change += 4;  // the game's code reads the amount elsewhere than the reflection says
        const bool accepted = agrees(moved, shifted);
        check(!accepted && !moved.ok &&
                  moved.why == "reflected hit fields disagree with the qualified hook captures (HitCandidate.healthChange "
                               "+0xbc, captured +0xc0)",
              label + ": a capture that moved refuses (" + moved.why + ")");
    }
    for (const auto &sha : want) check(false, "no type dump of supported build " + sha.substr(0, 8));
    std::printf("inline hit dump test: %d checks over %d builds, %d failed\n", checks, builds, failed);
    return failed ? 1 : 0;
}
