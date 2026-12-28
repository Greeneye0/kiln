// SPDX-License-Identifier: MIT
// kiln.content registry stage: the regmap (registry/regmap.h), on the host. How each Kiln field maps onto the game per game
// build: the common rows (paths, conversion, read time, back-end), the per-build record (verified, row states, alias
// deltas), the routing rule against the schema's "applies", the mapping state an edit gets, and the entries' Kiln ids
// (stable names, clashes, unnamed entries, drop tables named by their templates, pinned renames and removals).
#include <algorithm>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>

#include "../../../core/src/services/boot_gamedata.h"
#include "../registry/regmap.h"
#include "../registry/schema.g.h"

using namespace kc::registry;
using map::Mapping;

static int g_fail = 0, g_pass = 0;
#define CHECK(c)                                                                  \
    do {                                                                          \
        if (c) ++g_pass;                                                          \
        else { ++g_fail; std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); } \
    } while (0)

// The animated body store was measured on server 27410843 and client 27410447 (revision 1326332).
static constexpr const char* kBodyStoreLimits[] = {"animatedBodyMemory", "animatedBodies"};

// dev.32 (lane attr-gear, items 0.1.10 and abilities' releases[] members): proven in the lab on server 27235125 (41bef056, 12-11,
// against 27094742) and mirrored to client 27234833 (598f0973); unproven with the stamp's reason on every older build's record
static const std::pair<const char*, const char*> kAttrGearRows[] = {
    {"items", "configs"}, {"items", "overcharge"}, {"items", "drawTime"}, {"items", "chargeTime"}, {"items", "fireTime"},
    {"items", "parryPower"}, {"items", "attackSpeedShown"}, {"items", "attackSpeed"}, {"items", "arrowSpeed"},
    {"abilities", "releases[].chance"}, {"abilities", "releases[].count.min"}, {"abilities", "releases[].count.max"},
    {"abilities", "releases[].consume"}, {"abilities", "releases[].skill"}, {"abilities", "releases[].forbiddenSkill"}};

// spells-registry-builder (32.37): a spell item's links, writable (placedTemplate was a proven read-only row) or new; unproven
// with the stamp's reason until a lab proves them on a build, then mapped there
static const std::pair<const char*, const char*> kSpellsRows[] = {
    {"items", "placedTemplate"}, {"items", "ability"}, {"items", "debuff"}, {"items", "debuffDuration"}, {"items", "bonus.shroudTime"},
    {"creatures", "visibilityRange"}, {"items", "itemClass"}};

// kiln#331: all fishing fields, including the rod and bait rows in the items registry.
static bool fishing_row(const std::string& reg, const std::string& field) {
    if (reg == "fishing") return true;
    if (reg != "items") return false;
    for (const char* f : {"fishingRod.shoeWeightFactor", "fishingRod.trashWeightFactor", "fishingBait.boosts", "fishingBait.boosts[].item",
                          "fishingBait.boosts[].weightFactor"})
        if (field == f) return true;
    return false;
}

static bool attr_gear_row(const std::string& q) {
    for (const auto& [reg, field] : kAttrGearRows)
        if (q == std::string(reg) + "." + field) return true;
    for (const auto& [reg, field] : kSpellsRows)
        if (q == std::string(reg) + "." + field) return true;
    return false;
}
// the spell rows on one build: each mapped (a lab proof) or unproven with the stamp's reason; the unproven ones counted
static int spells_rows_unproven(const map::RegMap& m, const char* what, bool* ok) {
    int n = 0;
    std::string why;
    for (const auto& [reg, field] : kSpellsRows) {
        const Mapping state = m.mapping(reg, field, &why);
        const bool unproven = state == Mapping::Unproven && why.find("no lab round trip") != std::string::npos;
        if (state != Mapping::Mapped && !unproven) std::printf("  %s: %s.%s: %s\n", what, reg, field, why.c_str()), *ok = false;
        n += unproven;
    }
    return n;
}

// every row of `a` as on `b` but the attr-gear rows, which `a` (the current build's lab-proven record) has mapped
static bool same_but_attr_gear(const map::RegMap& a, const map::RegMap& b, const char* what) {
    int differ = 0;
    for (const auto& [q, state] : b.build.rows) {
        if (attr_gear_row(q)) continue;
        const auto it = a.build.rows.find(q);
        if (it != a.build.rows.end() && it->second == state) continue;
        if (++differ <= 5) std::printf("  %s: %s differs\n", what, q.c_str());
    }
    std::string why;
    int mapped = 0;
    for (const auto& [reg, field] : kAttrGearRows) {
        const bool ok = a.mapping(reg, field, &why) == Mapping::Mapped;
        if (!ok) std::printf("  %s: %s.%s: %s\n", what, reg, field, why.c_str());
        mapped += ok;
    }
    bool spells_ok = true;
    spells_rows_unproven(a, what, &spells_ok);
    return differ == 0 && spells_ok && a.build.rows.size() == b.build.rows.size() && mapped == static_cast<int>(std::size(kAttrGearRows));
}

static bool has(const std::vector<std::string>& v, const std::string& part) {
    for (const std::string& s : v)
        if (s.find(part) != std::string::npos) return true;
    return false;
}

static map::RegistryMap common(const char* text, std::vector<std::string>* errs) {
    map::RegistryMap m;
    map::load_common(map::json::parse(text), &m, errs);
    return m;
}

// 0.2.0-dev.32.2 (client-looks): the shipped mapping of a registry a player's own game owns (regmap/common/<registry>.json): a
// client-only source, every row a client-needed boot row of a client-local field (the routing rule accepts it), and the state an edit
// gets: never available on a server, mapped on a client whose verified record has the row ok, its unproven rows refused with their
// reason whatever the record says.
static void client_look_map(const std::string& dir, const std::string& registry, size_t rows, const std::vector<std::string>& never_read) {
    std::ifstream in(dir + "/common/" + registry + ".json");
    CHECK(in.good());
    if (!in.good()) return;
    std::stringstream text;
    text << in.rdbuf();
    std::vector<std::string> errs;
    map::RegistryMap m;
    CHECK(map::load_common(map::json::parse(text.str()), &m, &errs) && errs.empty());
    for (const std::string& e : errs) std::printf("  %s: %s\n", registry.c_str(), e.c_str());
    CHECK(m.registry == registry && m.entries.side == "client" && m.rows.size() == rows);
    for (const auto& [f, row] : m.rows) {
        const bool nr = std::find(never_read.begin(), never_read.end(), f) != never_read.end();
        const bool rendered = registry == "fog" && (f.starts_with("cameraFade.") || f.starts_with("noise.") || f.ends_with(".noiseBlend"));
        CHECK(row.backend == (rendered ? map::Backend::Live : map::Backend::Boot) && row.client_needs);
        CHECK(row.state == map::RowState::Mapped && row.reason.empty());
        CHECK(row.read == (nr ? map::Read::Never : map::Read::Now));
    }
    const auto routing = map::check_routing(m);
    for (const std::string& e : routing) std::printf("  routing %s: %s\n", registry.c_str(), e.c_str());
    CHECK(routing.empty());
    for (const char* side : {"server", "client"}) {
        map::RegMap rm;
        rm.side = side, rm.exe_sha256 = std::string(64, 'c');
        rm.registries[registry] = m;
        rm.has_build = true, rm.build.verified = true, rm.build.side = side, rm.build.game_build = "1";
        rm.build.regmap_digest = rm.common_digest = std::string(64, 'd');
        for (const auto& [f, row] : m.rows) rm.build.rows[registry + "." + f] = map::BuildRow::Ok;
        for (const auto& [f, row] : m.rows) {
            std::string why;
            const Mapping got = rm.mapping(registry, f, &why);
            const bool nr = std::find(never_read.begin(), never_read.end(), f) != never_read.end();
            if (std::string(side) == "server") CHECK(got == Mapping::Unmapped && why.find("Unavailable") != std::string::npos && why.find("client only") != std::string::npos);
            else CHECK(got == Mapping::Mapped && why.empty() && rm.field_never_read(registry, f) == nr);
        }
    }
}

int main(int argc, char** argv) {
    // ---- a common file: entries and rows
    {
        std::vector<std::string> errs;
        auto m = common(R"({"regmap": 1, "registry": "items",
            "entries": {"kind": "resource", "resourceType": "keen::ItemInfo", "name": "debugName", "guid": "objectId", "id": "itemId", "unnamed": "item_%08x"},
            "rows": {
              "maxStack": {"paths": ["maxStackSize"], "conv": "int", "read": "worldLoad", "backend": "live", "clientNeeds": true},
              "rarity": {"paths": ["rarity"], "conv": "enum", "values": {"common": "Common", "uncommon": "Uncommon", "rare": "Rare", "epic": "Epic", "legendary": "Legendary"}, "read": "now", "backend": "live"},
              "fuel.burnTime": {"paths": ["fuelSetup.burnTime"], "conv": "time", "read": "unknown", "backend": "live", "state": "unproven", "reason": "the read time is not traced"}
            }})", &errs);
        CHECK(errs.empty());
        CHECK(m.registry == "items" && m.entries.kind == map::EntryKind::Resource && m.entries.resource_type == "keen::ItemInfo" && m.entries.side == "both");
        CHECK(m.rows.size() == 3 && m.rows.at("maxStack").paths == std::vector<std::string>({"maxStackSize"}));
        CHECK(m.rows.at("maxStack").read == map::Read::WorldLoad && m.rows.at("maxStack").backend == map::Backend::Live && m.rows.at("maxStack").client_needs);
        CHECK(m.rows.at("rarity").values.at("epic") == "Epic");
        CHECK(m.rows.at("fuel.burnTime").state == map::RowState::Unproven);
        // the routing rule against the generated schema: none of these breaks it (an untraced read needs the cautious applies:
        // fuel.burnTime's worldLoad; items.comfort applies now since its reader was traced, 31.x)
        CHECK(map::check_routing(m).empty());
    }
    // ---- mapped fields the game never reads ("read": "never"): accepted by load_common and check_routing
    {
        std::vector<std::string> errs;
        auto m = common(R"({"regmap": 1, "registry": "items",
            "entries": {"kind": "resource", "resourceType": "keen::ItemInfo", "name": "debugName", "guid": "objectId", "id": "itemId", "unnamed": "item_%08x"},
            "rows": {
              "fuel.burnTime": {"paths": ["fuelSetup.burnTime"], "conv": "time", "read": "never", "backend": "live"}
            }})", &errs);
        CHECK(errs.empty());
        CHECK(m.rows.count("fuel.burnTime") == 1 && m.rows.at("fuel.burnTime").state == map::RowState::Mapped &&
              m.rows.at("fuel.burnTime").read == map::Read::Never);
        CHECK(map::check_routing(m).empty());
        map::RegMap rm;
        rm.side = "server", rm.exe_sha256 = std::string(64, 'a');
        rm.registries["items"] = m;
        rm.has_build = true, rm.build.verified = true, rm.build.side = "server", rm.build.game_build = "1";
        rm.build.regmap_digest = rm.common_digest = std::string(64, 'b');
        rm.build.rows["items.fuel.burnTime"] = map::BuildRow::Ok;
        std::string why;
        CHECK(rm.mapping("items", "fuel.burnTime", &why) == Mapping::Mapped && why.empty());
        CHECK(rm.field_never_read("items", "fuel.burnTime") && !rm.field_never_read("items", "maxStack"));
    }
    // ---- 0.2.0-dev.33.3 J1: regmap/notread.json, exact rows of exes with evidence, never a pattern
    {
        const std::string exe(64, 'a');
        std::vector<std::string> errs;
        std::map<std::string, map::NotRead> nr;
        map::json doc = map::json::parse(R"({"notRead": 1, "rows": {
            "items.fuel.burnTime": {"exes": [")" + exe + R"("], "evidence": "docs/re/content.md section 11"},
            "perks.damage.*": {"exes": [")" + exe + R"("], "evidence": "a family"},
            "items.comfort": {"exes": ["ABC"], "evidence": "x"},
            "items.block": {"exes": [")" + exe + R"("]},
            "nodot": {"exes": [")" + exe + R"("], "evidence": "x"}}})");
        CHECK(map::load_not_read(doc, &nr, &errs));
        CHECK(nr.size() == 1 && nr.at("items.fuel.burnTime").exes == std::vector<std::string>({exe}) &&
              nr.at("items.fuel.burnTime").evidence == "docs/re/content.md section 11");
        CHECK(has(errs, "perks.damage.*: a row is one exact") && has(errs, "items.comfort: every exe") && has(errs, "items.block: a row has") &&
              has(errs, "nodot: a row is one exact"));
        std::vector<std::string> bad;
        CHECK(!map::load_not_read(map::json{{"notRead", 2}, {"rows", map::json::object()}}, &nr, &bad) && nr.empty() && has(bad, "\"notRead\": 1"));
        for (const auto& version : map::json::array({"1", nullptr, true, 1.5, 4294967297ULL})) {
            doc["notRead"] = version;
            CHECK(!map::load_not_read(doc, &nr, &bad) && nr.empty());
        }
        // the committed list reads, names only rows of regmap/common and exact names
        map::RegMap rm;
        std::vector<std::string> derrs;
        CHECK(map::load_dir(argv[1], "server", "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2", &rm, &derrs));
        for (const std::string& e : derrs) CHECK(e.rfind("notread.json", 0) != 0);
        CHECK(rm.not_read.count("items.fuel.burnTime") && rm.not_read.count("movement.slide.maxUphillSpeed"));
        // a perk's damage shares: healing is listed for a server exe only (a client's tooltip shows it), the four a client only
        // copies, and never uses the copy of, for both
        const std::string kServer27410843 = "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427";
        const std::string kClient27410447 = "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478";
        for (const auto& [q, row] : rm.not_read) {
            CHECK(q.find('*') == std::string::npos && !row.evidence.empty());
            if (q == "perks.damage.healing") CHECK(row.exes == std::vector<std::string>({kServer27410843}));
            else if (q.rfind("perks.damage", 0) == 0) CHECK(row.exes == std::vector<std::string>({kServer27410843, kClient27410447}));
        }
        // 0.2.0-dev.33.36: items.fuel.burnTime and movement.slide.* are now mapped with read "never" (edits taken, logged once),
        // so not_read_here returns false on the committed record; a synthetic unproven row still triggers not_read_here.
        std::string ev;
        if (rm.verified()) {
            CHECK(!rm.not_read_here("items", "fuel.burnTime", &ev) && rm.field_never_read("items", "fuel.burnTime"));
            map::RegMap rm_unproven = rm;
            rm_unproven.registries.at("items").rows.at("fuel.burnTime").state = map::RowState::Unproven;
            rm_unproven.build.rows["items.fuel.burnTime"] = map::BuildRow::Unproven;
            CHECK(rm_unproven.not_read_here("items", "fuel.burnTime", &ev) && ev.find("content.md") != std::string::npos);
        }
        CHECK(!rm.not_read_here("items", "maxStack", &ev));
        map::RegMap other;
        derrs.clear();
        CHECK(map::load_dir(argv[1], "server", "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956", &other, &derrs));
        if (other.verified()) {
            other.registries.at("items").rows.at("fuel.burnTime").state = map::RowState::Unproven;
            other.build.rows["items.fuel.burnTime"] = map::BuildRow::Unproven;
        }
        CHECK(!other.not_read_here("items", "fuel.burnTime", &ev));
        // Revision 1321983. Both records must qualify against the installed common map.
        for (const std::string side : {"client", "server"}) {
            const bool server = side == "server";
            const char* sha = server ? "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3"
                                     : "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6";
            derrs.clear();
            CHECK(map::load_dir(argv[1], side, sha, &rm, &derrs) && rm.verified());
            CHECK(!rm.not_read_here("items", "fuel.burnTime", &ev) && rm.field_never_read("items", "fuel.burnTime"));
            CHECK(rm.mapping("items", "fuel.burnTime", &ev) == map::Mapping::Mapped);
            rm.registries.at("items").rows.at("fuel.burnTime").state = map::RowState::Unproven;
            rm.build.rows["items.fuel.burnTime"] = map::BuildRow::Unproven;
            CHECK(rm.not_read_here("items", "fuel.burnTime", &ev) == server);
            CHECK(!rm.not_read_here("movement", "slide.downhillFactor", &ev));
            CHECK(!rm.not_read_here("perks", "damage.fire", &ev));
            CHECK(rm.mapping("items", "fuel.burnTime", &ev) == map::Mapping::Unproven);
            rm.build.side = server ? "client" : "server";
            CHECK(!rm.not_read_here("items", "fuel.burnTime", nullptr));
        }
        // The game no longer has a slot for fishing difficulty. The other fields still have a
        // place in the record, even where the game ignores their values.
        for (const std::string side : {"client", "server"}) {
            const bool server = side == "server";
            derrs.clear();
            CHECK(map::load_dir(argv[1], side, server ? kServer27410843 : kClient27410447, &rm, &derrs) &&
                  rm.verified() && rm.build.game_build == "1326332");
            auto refused = [&](const char* registry, const char* field, map::Mapping want, bool not_read, const char* says) {
                const std::string q = std::string(registry) + "." + field;
                const map::Mapping got = rm.mapping(registry, field, &ev);
                const std::string end = "; this edit was not applied";
                const bool ok = got == want && rm.not_read_here(registry, field, nullptr) == not_read && ev.find(q) != std::string::npos &&
                                ev.find(says) != std::string::npos && ev.size() > end.size() && ev.compare(ev.size() - end.size(), end.size(), end) == 0 &&
                                !rm.row_reason(registry, field).empty() && ev.find(rm.row_reason(registry, field)) != std::string::npos;
                if (!ok) std::printf("  %s: %s: %s\n", side.c_str(), q.c_str(), ev.c_str());
                CHECK(ok);
            };
            refused("difficultyPresets", "fishingDifficulty", map::Mapping::Unmapped, false, "each player has their own");
            CHECK(ev.find("Kiln update") == std::string::npos);
            for (const auto& [q, row] : rm.not_read) {
                if (std::find(row.exes.begin(), row.exes.end(), rm.exe_sha256) == row.exes.end()) continue;
                const auto dot = q.find('.');
                const auto reg = q.substr(0, dot), field = q.substr(dot + 1);
                CHECK(rm.mapping(reg, field, &ev) == map::Mapping::Mapped);
                CHECK(rm.row_reason(reg, field).empty() && !rm.not_read_here(reg, field, nullptr));
                // Healing is shown in the perk tooltip even though the server ignores it in hit damage.
                CHECK(rm.field_never_read(reg, field) == (q != "perks.damage.healing"));
            }
            // ability-costs trial (ability-costs-f4cf27c3dd-c95328) proved all four cost kinds on server 27410843 (build 1326332),
            // mirrored onto client 27410447 (identical ActorSequenceResource / PayUsageCost / Sint32ImpactConfig layouts)
            for (const char* field : {"costs[].stamina", "costs[].fuel", "costs[].fuelCharges", "costs[].specialAbility"}) {
                CHECK(rm.mapping("abilities", field, &ev) == map::Mapping::Mapped);
                CHECK(rm.row_reason("abilities", field).empty() && !rm.not_read_here("abilities", field, nullptr));
            }
            // the siblings the same traces found a reader for apply: nothing recorded against them
            for (const auto& [registry, field] : {std::pair{"movement", "slope.sliding"}, {"perks", "damage.fire"}, {"perks", "damage.poison"}}) {
                CHECK(rm.mapping(registry, field, &ev) == map::Mapping::Mapped);
                CHECK(rm.row_reason(registry, field).empty() && !rm.not_read_here(registry, field, nullptr));
            }
            // an unmapped row nobody explained still says a Kiln update is needed; an unverified record explains nothing
            rm.build.rows["difficultyPresets.fishingDifficulty"] = map::BuildRow::Unmapped;
            rm.build.reasons.erase("difficultyPresets.fishingDifficulty");
            CHECK(rm.mapping("difficultyPresets", "fishingDifficulty", &ev) == map::Mapping::Unmapped &&
                  ev.find("yet (a Kiln update is needed); this edit was not applied") != std::string::npos);
            rm.build.verified = false;
            CHECK(rm.row_reason("movement", "slope.steepFloor").empty());
        }
    }
    // ---- every committed record: a row an edit is refused for names the field and why, and the three texts older builds had wrong are
    // the game's (the same code reads steepFloor in all eleven exes; fishing difficulty left the world settings with 1313305; a
    // client's tooltip has always shown a perk's healing share)
    if (argc > 1) {
        size_t records = 0;
        for (const std::string side : {"server", "client"})
            for (const auto& e : std::filesystem::directory_iterator(std::filesystem::path(argv[1]) / side)) {
                map::RegMap rm;
                std::vector<std::string> errs;
                const std::string exe = e.path().stem().string();
                CHECK(map::load_dir(argv[1], side, exe, &rm, &errs) && rm.verified());
                ++records;
                std::string why;
                for (const auto& [q, state] : rm.build.rows) {
                    const std::string registry = q.substr(0, q.find('.')), field = q.substr(q.find('.') + 1);
                    const Mapping got = rm.mapping(registry, field, &why);
                    const std::string said = rm.row_reason(registry, field);
                    // a row the record holds off is refused whatever else it says, and one that applies has nothing against it
                    const bool ok = (state == map::BuildRow::Ok || got != Mapping::Mapped) && (got == Mapping::Mapped) == why.empty() &&
                                    (got != Mapping::Mapped || said.empty()) && (said.empty() || why.find(said) != std::string::npos) &&
                                    (got == Mapping::Mapped || why.find(q) != std::string::npos);
                    if (!ok) std::printf("  %s %s %s: %s\n", side.c_str(), exe.substr(0, 8).c_str(), q.c_str(), why.c_str());
                    CHECK(ok);
                    if (state != map::BuildRow::Ok) CHECK(!said.empty());  // no committed record keeps a row off without saying why
                }
                CHECK(rm.mapping("movement", "slope.steepFloor", &why) == Mapping::Mapped && why.empty());
                for (const char* field : kBodyStoreLimits) {
                    const Mapping body = rm.mapping("limits", field, &why);
                    if (rm.build.game_build == "1326332")
                        CHECK(body == Mapping::Mapped && why.empty());
                    else
                        CHECK(body == Mapping::Unmapped && why.find("store of animated bodies") != std::string::npos);
                }
                const bool world_setting = rm.build.game_build == "1287369";
                const Mapping fishing = rm.mapping("difficultyPresets", "fishingDifficulty", &why);
                CHECK(world_setting ? fishing == Mapping::Mapped : fishing != Mapping::Mapped && why.find("each player has their own") != std::string::npos &&
                                                                       why.find("Kiln update") == std::string::npos);
                CHECK(rm.mapping("perks", "damage.healing", &why) == Mapping::Mapped && rm.row_reason("perks", "damage.healing").empty());
            }
        CHECK(records >= 11);
    }
    // ---- a record that cannot be used (newer than this Kiln, damaged, another exe's) refuses every field in plain words, and reading
    // it never throws
    if (argc > 3) {
        namespace fs = std::filesystem;
        const fs::path dir = fs::path(argv[3]) / "regmap-bad-record";
        fs::remove_all(dir);
        fs::create_directories(dir);
        fs::copy(fs::path(argv[1]) / "common", dir / "common", fs::copy_options::recursive);
        const std::string exe = "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427";
        std::ifstream in(fs::path(argv[1]) / "server" / (exe + ".json"));
        const map::json good = map::json::parse(in);
        auto with = [&](const char* key, map::json v) { map::json d = good; d[key] = std::move(v); return d.dump(); };
        map::json newer_row = good;
        newer_row["rows"]["items.maxStack"] = "mirrored";  // a row state a later Kiln may add
        const std::pair<const char*, std::string> texts[] = {
            {"newer format", with("regmap", 2)}, {"format as text", with("regmap", "1")}, {"no format", with("regmap", nullptr)},
            {"newer row state", newer_row.dump()}, {"cut short", good.dump().substr(0, good.dump().size() / 2)}, {"empty", ""}, {"a list", "[]"},
            {"aliases as a list", with("aliases", map::json::array({1}))}, {"aliases as text", with("aliases", "none")},
            {"rows as a number", with("rows", 7)}, {"rows as a list", with("rows", map::json::array({"ok"}))}, {"reasons as a list", with("reasons", map::json::array())},
            {"verified as text", with("verified", "true")}, {"unverified", with("verified", false)}, {"another exe's", with("exeSha256", std::string(64, 'b'))},
            {"the other side's", with("side", "client")}, {"another mapping's", with("regmapDigest", std::string(64, 'b'))}};
        for (const auto& [what, text] : texts) {
            for (const bool pack : {false, true}) {
                fs::remove_all(dir / "server");
                fs::remove_all(dir / "pack");
                const fs::path at = pack ? dir / "pack" / "server" : dir / "server";
                fs::create_directories(at);
                std::ofstream(at / (exe + ".json"), std::ios::binary) << text;
                map::RegMap rm;
                std::vector<std::string> errs;
                std::string why, threw;
                bool refused = true;
                try {
                    CHECK(map::load_dir(dir.string(), "server", exe, pack ? (dir / "pack").string() : std::string(), &rm, &errs));
                    for (const auto& [q, state] : good["rows"].items()) {
                        const std::string registry = q.substr(0, q.find('.')), field = q.substr(q.find('.') + 1);
                        refused = refused && rm.mapping(registry, field, &why) == Mapping::Unproven && rm.row_reason(registry, field).empty() &&
                                  !rm.not_read_here(registry, field, nullptr) && why.rfind("Unproven: " + q + " is not proven for ", 0) == 0 &&
                                  why.find("this edit was not applied") != std::string::npos &&
                                  (why.find("no verified regmap record for it yet; a Kiln update is needed") != std::string::npos ||
                                   why.find("regmap/common differs from the one this build's record was proven on") != std::string::npos);
                        if (!refused) break;
                    }
                } catch (const std::exception& e) { threw = e.what(); }
                if (!threw.empty() || rm.verified() || !refused)
                    std::printf("  %s%s: %s\n", what, pack ? " (a build pack's)" : "", threw.empty() ? why.c_str() : threw.c_str());
                CHECK(threw.empty() && !rm.verified() && refused);
            }
        }
        // rows left out, or given no reason, or an empty one: still refused, still named, and never an empty "()"
        map::json bare = good;
        bare.erase("reasons");
        bare["rows"].erase("items.maxStack");
        bare["rows"]["items.fuel.burnTime"] = "unproven";  // exercise both missing and blank reasons even when the real row is mapped
        fs::remove_all(dir / "pack");
        fs::create_directories(dir / "server");
        for (const bool blank : {false, true}) {
            if (blank) bare["reasons"] = {{"difficultyPresets.fishingDifficulty", ""}, {"items.fuel.burnTime", ""}};
            std::ofstream(dir / "server" / (exe + ".json"), std::ios::binary) << bare.dump();
            map::RegMap rm;
            std::vector<std::string> errs;
            std::string why;
            CHECK(map::load_dir(dir.string(), "server", exe, &rm, &errs) && rm.verified());
            for (const char* field : {"difficultyPresets.fishingDifficulty", "items.maxStack", "items.noSuchField", "noSuchRegistry.power"}) {
                const std::string q = field, registry = q.substr(0, q.find('.'));
                CHECK(rm.mapping(registry, q.substr(q.find('.') + 1), &why) == Mapping::Unmapped &&
                      why == "Unmapped: " + q + " is not mapped for game build 1326332 yet (a Kiln update is needed); this edit was not applied");
                CHECK(rm.row_reason(registry, q.substr(q.find('.') + 1)).empty());
            }
            CHECK(rm.mapping("items", "fuel.burnTime", &why) == Mapping::Unproven &&
                  why == "Unproven: items.fuel.burnTime is not proven for game build 1326332 (no lab evidence on this build); this edit was not applied");
        }
        // an exe no record names, on either side
        for (const char* side : {"server", "client"}) {
            map::RegMap rm;
            std::vector<std::string> errs;
            std::string why;
            CHECK(map::load_dir(argv[1], side, std::string(64, '0'), &rm, &errs) && !rm.verified());
            CHECK(rm.mapping("movement", "slope.steepFloor", &why) == Mapping::Unproven &&
                  why == "Unproven: movement.slope.steepFloor is not proven for this game build (" + std::string(side) +
                             " exe 00000000) (no verified regmap record for it yet; a Kiln update is needed); this edit was not applied");
            CHECK(rm.row_reason("movement", "slope.steepFloor").empty());
        }
        fs::remove_all(dir);
    }
    // ---- source availability is explicit, defaults to both, and rejects unknown sides
    {
        std::vector<std::string> errs;
        auto m = common(R"({"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "keen::ItemInfo", "side": "client"}, "rows": {}})", &errs);
        CHECK(errs.empty());
        CHECK(m.entries.side == "client");
        for (const char* side : {"moon", "", "42"}) {
            std::vector<std::string> bad;
            map::RegistryMap ignored;
            map::json doc = {{"regmap", 1}, {"registry", "items"},
                             {"entries", {{"kind", "resource"}, {"resourceType", "keen::ItemInfo"}, {"side", side}}}, {"rows", map::json::object()}};
            CHECK(!map::load_common(doc, &ignored, &bad) && has(bad, "entries.side"));
        }
        map::json arrays = {{"regmap", 1}, {"registry", "items"}, {"rows", map::json::object()},
                            {"entries", {{"kind", "arrays"}, {"sources", {{{"resourceType", "keen::ItemInfo"}, {"array", "items"},
                                                                          {"id", "id"}, {"unnamed", "item_%08x"}, {"side", "client"}}}}}}};
        map::RegistryMap multi;
        CHECK(map::load_common(arrays, &multi, &errs) && errs.empty());
        CHECK(multi.entries.side == "both" && multi.entries.sources.size() == 1 && multi.entries.sources[0].side == "client");
        arrays["entries"]["sources"][0]["side"] = "moon";
        CHECK(!map::load_common(arrays, &multi, &errs) && has(errs, "sources[].side"));
        errs.clear();
        map::RegMap rm;
        rm.side = "server";
        m.rows["maxStack"] = map::Row{};
        rm.registries["items"] = m;
        std::string why;
        CHECK(rm.mapping("items", "maxStack", &why) == Mapping::Unmapped && why.find("client") != std::string::npos);
        auto wrong = common(R"({"regmap": 1, "registry": "recipes", "entries": {"kind": "resource", "resourceType": "keen::Recipe", "side": "server"},
                              "rows": {"unlock": {"paths": ["category"], "conv": "enum", "values": {"game": "Game", "always": "Always"}, "read": "now", "backend": "live"}}})", &errs);
        CHECK(has(map::check_routing(wrong), "source"));
    }
    // ---- malformed rows are refused with the field named
    {
        std::vector<std::string> errs;
        common(R"({"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "keen::ItemInfo"},
            "rows": {"maxStack": {"paths": [], "conv": "int", "read": "now", "backend": "live"},
                     "rarity": {"paths": ["rarity"], "conv": "teleport", "read": "now", "backend": "live"},
                     "rolled": {"paths": ["generateRarity"], "conv": "bool", "read": "sometimes", "backend": "live"},
                     "nonsense": {"paths": ["x"], "conv": "int", "read": "now", "backend": "live"},
                     "socket": {"paths": ["gemSlotOverride.isSet"], "conv": "bool", "read": "now", "backend": "live", "offset": 1944}}})", &errs);
        CHECK(has(errs, "items.maxStack") && has(errs, "items.rarity") && has(errs, "items.rolled"));
        CHECK(has(errs, "items.nonsense") && has(errs, "items.socket"));
    }
    // ---- dev.32 round 2: an impactConfig row whose config id comes from the entry's Impact program (buffs.tick.interval)
    {
        std::vector<std::string> errs;
        auto m = common(R"({"regmap": 1, "registry": "buffs", "entries": {"kind": "array", "resourceType": "keen::BuffTypeCollectionResource", "array": "buffs", "id": "buffTypeId"},
            "rows": {"tick.interval": {"paths": ["impactValues", "impact"], "conv": "impactConfig", "config": "program", "read": "now", "backend": "live",
                                       "programs": {"51a10f44-8a11-46e4-90a1-ff5abd0b8b9b": "0x765574f2", "11dc1506-843b-4034-8d54-6a17dfc9682a": "0xe21b4b72"}}}})", &errs);
        CHECK(errs.empty() && m.rows.count("tick.interval"));
        CHECK(m.rows.count("tick.interval") && m.rows.at("tick.interval").programs.size() == 2 &&
              m.rows.at("tick.interval").programs.at("51a10f44-8a11-46e4-90a1-ff5abd0b8b9b") == "0x765574f2");
        for (const char* bad : {
                 R"("paths": ["impactValues", "impact"], "conv": "impactConfig", "config": "program", "read": "now", "backend": "live")",                       // no programs
                 R"("paths": ["impactValues"], "conv": "impactConfig", "config": "program", "read": "now", "backend": "live", "programs": {"51a10f44-8a11-46e4-90a1-ff5abd0b8b9b": "0x765574f2"})",  // no program path
                 R"("paths": ["impactValues", "impact"], "conv": "impactConfig", "config": "program", "read": "now", "backend": "live", "programs": {"51A10F44-8A11-46E4-90A1-FF5ABD0B8B9B": "0x765574f2"})",
                 R"("paths": ["impactValues", "impact"], "conv": "impactConfig", "config": "program", "read": "now", "backend": "live", "programs": {"51a10f44-8a11-46e4-90a1-ff5abd0b8b9b": "WaitTime"})",
                 R"("paths": ["impactValues"], "conv": "impactConfig", "config": "0x765574f2", "read": "now", "backend": "live", "programs": {"51a10f44-8a11-46e4-90a1-ff5abd0b8b9b": "0x765574f2"})"}) {
            std::vector<std::string> e2;
            auto m2 = common((std::string(R"({"regmap": 1, "registry": "buffs", "entries": {"kind": "array", "resourceType": "keen::BuffTypeCollectionResource", "array": "buffs", "id": "buffTypeId"},
                "rows": {"tick.interval": {)") + bad + "}}}").c_str(), &e2);
            CHECK(has(e2, "buffs.tick.interval") && !m2.rows.count("tick.interval"));
        }
    }
    // ---- dev.32 R2d: a raw map row (buffs.configs, conv configMap): the configurations, its meaning unproven with the reason; no
    // other row says meaning, and a raw map row without it, or with another path, does not load
    {
        std::vector<std::string> errs;
        const char* head = R"({"regmap": 1, "registry": "buffs", "entries": {"kind": "array", "resourceType": "keen::BuffTypeCollectionResource", "array": "buffs", "id": "buffTypeId"},
            "rows": {)";
        auto m = common((std::string(head) + R"("configs": {"paths": ["impactValues"], "conv": "configMap", "read": "now", "backend": "live", "meaning": "unproven",
                                                           "meaningReason": "what a config does is its program's"}}})").c_str(), &errs);
        CHECK(errs.empty() && m.rows.count("configs") && m.rows.at("configs").conv == "configMap" && m.rows.at("configs").meaning == "unproven" &&
              m.rows.at("configs").meaning_reason == "what a config does is its program's");
        for (const char* bad : {
                 R"("configs": {"paths": ["impactValues"], "conv": "configMap", "read": "now", "backend": "live"})",                                 // no meaning
                 R"("configs": {"paths": ["impactValues"], "conv": "configMap", "read": "now", "backend": "live", "meaning": "proven", "meaningReason": "x"})",
                 R"("configs": {"paths": ["impactValues"], "conv": "configMap", "read": "now", "backend": "live", "meaning": "unproven"})",          // no reason
                 R"("configs": {"paths": ["impactValues", "impact"], "conv": "configMap", "read": "now", "backend": "live", "meaning": "unproven", "meaningReason": "x"})",
                 R"("duration": {"paths": ["defaultLifeTime"], "conv": "time", "read": "now", "backend": "live", "meaning": "unproven", "meaningReason": "x"})"}) {
            std::vector<std::string> e2;
            auto m2 = common((std::string(head) + bad + "}}").c_str(), &e2);
            CHECK(!e2.empty() && m2.rows.empty());
        }
        map::BuildRecord rec;
        std::vector<std::string> e3;
        map::load_record(map::json::parse(R"({"regmap": 1, "side": "server", "exeSha256": "ab", "verified": true, "rows": {"buffs.configs": "ok"},
                                               "meaning": {"buffs.configs": "unproven: what a config does is its program's"}})"), &rec, &e3);
        CHECK(rec.rows.count("buffs.configs") && rec.rows.at("buffs.configs") == map::BuildRow::Ok &&
              rec.meaning.count("buffs.configs") && rec.meaning.at("buffs.configs").rfind("unproven: ", 0) == 0);
    }
    // ---- routing: what the schema promises (applies) and what the game does (read, back-end) must agree
    {
        std::vector<std::string> errs;
        auto m = common(R"({"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "keen::ItemInfo"},
            "rows": {"maxStack": {"paths": ["maxStackSize"], "conv": "int", "read": "restart", "backend": "live"},
                     "rarity": {"paths": ["rarity"], "conv": "enum", "values": {"common": "Common"}, "read": "now", "backend": "boot"},
                     "fuel.burnTime": {"paths": ["fuelSetup.burnTime"], "conv": "time", "read": "unknown", "backend": "live"},
                     "rolled": {"paths": ["generateRarity"], "conv": "bool", "read": "now", "backend": "live"}}})", &errs);
        CHECK(errs.empty());
        const auto r = map::check_routing(m);
        CHECK(has(r, "items.maxStack") && has(r, "restart"));   // promised worldLoad, the game reads it at start only
        CHECK(has(r, "items.rarity") && has(r, "boot"));         // a boot write cannot act "now"
        CHECK(has(r, "items.fuel.burnTime") && has(r, "unproven"));
        CHECK(!has(r, "items.rolled"));
        auto m3 = common(R"({"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "keen::ItemInfo"},
            "rows": {"rolled": {"paths": ["generateRarity"], "conv": "bool", "read": "unknown", "backend": "live", "state": "unproven", "reason": "x"}}})", &errs);
        CHECK(has(map::check_routing(m3), "cautious applies"));   // items.rolled applies now: an untraced read time cannot promise that
        auto m2 = common(R"({"regmap": 1, "registry": "balance", "entries": {"kind": "single", "resourceType": "keen::BalancingTable", "resourceGuid": "82706b40-61b1-4b8f-8b23-dcec6971bda1"},
            "rows": {"levelCap": {"paths": ["playerLevelCap"], "conv": "int", "read": "restart", "backend": "live"}}})", &errs);
        CHECK(has(map::check_routing(m2), "balance.levelCap"));  // restart fields go through the boot back-end
    }
    // ---- a per-build record
    {
        std::vector<std::string> errs;
        map::BuildRecord b;
        map::load_record(map::json::parse(R"({"regmap": 1, "side": "server", "exeSha256": "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",
            "gameBuild": "1287369", "steamBuild": "26430253", "verified": true, "proof": "test",
            "layouts": {"keen::ItemInfo": "0x07009d37"},
            "rows": {"items.maxStack": "ok", "items.rarity": "changed"},
            "aliases": {"renames": [{"registry": "items", "guid": "00000000-0000-0000-0000-0000000000a1", "id": "game:old_name", "since": "1287369"}],
                        "removals": [{"registry": "items", "id": "game:gone", "removedIn": "1287369"}],
                        "suffixes": [{"registry": "items", "guid": "00000000-0000-0000-0000-0000000000b2", "id": "game:twin~00000000"}]}})"), &b, &errs);
        CHECK(errs.empty());
        CHECK(b.verified && b.side == "server" && b.game_build == "1287369" && b.layouts.at("keen::ItemInfo") == 0x07009d37u);
        CHECK(b.aliases.pinned.size() == 2 && b.aliases.removed.at("items|game:gone") == "1287369");
        map::BuildRecord bad;
        map::load_record(map::json::parse(R"({"regmap": 1, "side": "moon", "exeSha256": "xyz", "verified": "yes", "rows": {"items.maxStack": "fine"}})"), &bad, &errs);
        CHECK(has(errs, "side") && has(errs, "exeSha256") && has(errs, "verified") && has(errs, "items.maxStack"));
        // kilnctl regproof: a row that only lacks lab evidence is "unproven", with its reason (kept off; not "changed")
        std::vector<std::string> e2;
        map::BuildRecord u;
        CHECK(map::load_record(map::json::parse(R"({"regmap": 1, "side": "server", "exeSha256": "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",
            "verified": true, "rows": {"items.maxStack": "ok", "items.comfort": "unproven"},
            "reasons": {"items.comfort": "no lab round trip of it on this build yet"}})"), &u, &e2));
        CHECK(e2.empty() && u.rows.at("items.comfort") == map::BuildRow::Unproven &&
              u.reasons.at("items.comfort") == "no lab round trip of it on this build yet");
        std::vector<std::string> e3;
        map::BuildRecord r3;
        map::load_record(map::json::parse(R"({"regmap": 1, "side": "server", "exeSha256": "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",
            "verified": true, "rows": {}, "reasons": {"items.comfort": 3}})"), &r3, &e3);
        CHECK(has(e3, "reasons.items.comfort"));
        // The 400-byte display limit must not split a UTF-8 code point (registry state JSON uses strict UTF-8).
        const std::string long_reason = std::string(399, 'a') + "é" + "more";
        auto doc = map::json{{"regmap", 1}, {"side", "server"}, {"exeSha256", std::string(64, 'a')},
                             {"verified", true}, {"rows", {{"items.comfort", "unproven"}}}, {"reasons", {{"items.comfort", long_reason}}}};
        map::BuildRecord utf8;
        std::vector<std::string> eu;
        CHECK(map::load_record(doc, &utf8, &eu));
        CHECK(utf8.reasons.at("items.comfort") == std::string(399, 'a'));
        try { (void)map::json(utf8.reasons.at("items.comfort")).dump(); CHECK(true); }
        catch (const map::json::exception&) { CHECK(false); }

    }
    // ---- the mapping state an edit gets on this build
    {
        std::vector<std::string> errs;
        map::RegMap rm;
        rm.registries["items"] = common(R"({"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "keen::ItemInfo"},
            "rows": {"maxStack": {"paths": ["maxStackSize"], "conv": "int", "read": "worldLoad", "backend": "live"},
                     "rarity": {"paths": ["rarity"], "conv": "enum", "values": {"common": "Common"}, "read": "now", "backend": "live"},
                     "comfort": {"paths": ["comfortSetup.comfortAmount"], "conv": "int", "read": "unknown", "backend": "live", "state": "unproven", "reason": "the read time is not traced"},
                     "manaCost": {"state": "unmapped", "reason": "not mapped yet"}}})", &errs);
        CHECK(errs.empty());
        std::string why;
        // no record for this exe: nothing is proven
        rm.side = "server", rm.exe_sha256 = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2";
        CHECK(rm.mapping("items", "maxStack", &why) == Mapping::Unproven &&
              why == "Unproven: items.maxStack is not proven for this game build (server exe f0d824be) (no verified regmap record for it yet; "
                     "a Kiln update is needed); this edit was not applied");
        rm.build.verified = true, rm.build.game_build = "1287369", rm.has_build = true;
        rm.build.rows = {{"items.maxStack", map::BuildRow::Ok}, {"items.rarity", map::BuildRow::Changed}, {"items.comfort", map::BuildRow::Ok}};
        CHECK(rm.mapping("items", "maxStack", &why) == Mapping::Mapped);
        CHECK(rm.mapping("items", "rarity", &why) == Mapping::Unmapped &&
              why == "Unmapped: items.rarity is not mapped for game build 1287369 yet (a Kiln update is needed); this edit was not applied");
        CHECK(rm.mapping("items", "comfort", &why) == Mapping::Unproven &&
              why == "Unproven: items.comfort is not proven for game build 1287369 (the read time is not traced); this edit was not applied");
        CHECK(rm.mapping("items", "manaCost", &why) == Mapping::Unmapped &&
              why == "Unmapped: items.manaCost is not mapped for game build 1287369 yet (a Kiln update is needed: not mapped yet); this edit was not applied");
        CHECK(rm.mapping("items", "power", &why) == Mapping::Unmapped);        // no row at all
        CHECK(rm.mapping("items", "levels.min", &why) == Mapping::Unmapped);
        CHECK(rm.mapping("nowhere", "x", &why) == Mapping::Unmapped);
        // unproven on this build (kilnctl regproof): kept off with the record's reason, never "a Kiln update is needed"
        rm.build.rows["items.maxStack"] = map::BuildRow::Unproven;
        rm.build.reasons["items.maxStack"] = "no lab round trip of it on this build yet";
        CHECK(rm.mapping("items", "maxStack", &why) == Mapping::Unproven &&
              why == "Unproven: items.maxStack is not proven for game build 1287369 (no lab round trip of it on this build yet); this edit was not applied");
        rm.build.reasons.clear();
        CHECK(rm.mapping("items", "maxStack", &why) == Mapping::Unproven && why.find("(no lab evidence on this build)") != std::string::npos);
        rm.build.rows["items.maxStack"] = map::BuildRow::Ok;
        rm.build.verified = false;
        CHECK(rm.mapping("items", "maxStack", &why) == Mapping::Unproven);
    }
    // ---- ids: the cases native and tools/registrygen/regmap_ids.py must both give (registry_ids_cases.json)
    if (argc > 2) {
        std::ifstream f(argv[2]);
        std::stringstream ss;
        ss << f.rdbuf();
        const auto doc = map::json::parse(ss.str(), nullptr, false);
        CHECK(!doc.is_discarded() && doc["cases"].size() >= 10);
        for (const auto& c : doc["cases"]) {
            map::EntrySource src;
            const auto& s = c["src"];
            src.unnamed = s.value("unnamed", ""), src.name_from = s.value("nameFrom", ""), src.key = s.value("key", "");
            src.key_member = s.value("keyMember", "");
            map::Aliases al;
            const std::string reg = c["registry"];
            const map::json pinned = c["aliases"].value("pinned", map::json::object()), removed = c["aliases"].value("removed", map::json::object());
            for (const auto& [g, id] : pinned.items()) al.pinned[reg + "|" + g] = id;
            for (const auto& [id, b] : removed.items()) al.removed[reg + "|" + id] = b;
            std::vector<map::GameEntry> es;
            for (const auto& e : c["entries"]) {
                map::GameEntry x{e["guid"], e["name"], e["id"].get<uint32_t>(), {}, e.value("keyId", 0u)};
                const map::json named = e.value("namedBy", map::json::array());
                for (const auto& t : named) x.named_by.push_back(t);
                es.push_back(x);
            }
            std::map<uint32_t, std::string> by;
            const map::json by_item = c.value("byItemId", map::json::object());
            for (const auto& [k, v] : by_item.items()) by[static_cast<uint32_t>(std::stoul(k))] = v;
            std::map<std::string, std::string> by_guid;  // a registry keyed by another by GUID (creatures: their template)
            const map::json by_key = c.value("byKeyGuid", map::json::object());
            for (const auto& [k, v] : by_key.items()) by_guid[k] = v;
            std::vector<std::string> notes;
            const auto ids = map::assign_ids(reg, src, al, es, c.contains("byItemId") ? &by : nullptr, &notes, c.contains("byKeyGuid") ? &by_guid : nullptr);
            const auto want = c["expect"].get<std::vector<std::string>>();
            if (ids != want) {
                std::printf("  case \"%s\":", c["name"].get<std::string>().c_str());
                for (const auto& i : ids) std::printf(" %s", i.c_str());
                std::printf("\n");
            }
            CHECK(ids == want);
            CHECK(notes.size() == c.value("notes", 0u));
            for (const auto& i : ids) CHECK(map::is_kiln_id(i));
        }
        std::printf("ids: %zu cases\n", doc["cases"].size());
    }
    // ---- the id grammar
    for (const char* ok : {"game:x", "game:_hidden", "mymod:crate.v2", "game:twin~1a2b3c4d", "game:x~0123456789abcdef0123456789abcdef"})
        CHECK(map::is_kiln_id(ok));
    for (const char* bad : {"", "game:", ":x", "Game:x", "game:X", "game:a b", "game:x~1a2b", "game:x~zzzzzzzz", "_mod:x", "a:b:c", "game:x~1a2b3c4d~1a2b3c4d"})
        CHECK(!map::is_kiln_id(bad));
    // ---- a row that breaks the routing rule loads as unproven (load_dir)
    if (argc > 3) {
        namespace fs = std::filesystem;
        const fs::path d = fs::path(argv[3]) / "regmap-broken";
        fs::remove_all(d);
        fs::create_directories(d / "common");
        fs::create_directories(d / "server");
        const std::string items = R"({"regmap": 1, "registry": "items", "entries": {"kind": "resource", "resourceType": "keen::ItemInfo"},
            "rows": {"maxStack": {"paths": ["maxStackSize"], "conv": "int", "read": "restart", "backend": "live"},
                     "rolled": {"paths": ["generateRarity"], "conv": "bool", "read": "now", "backend": "live"}}})";
        std::ofstream(d / "common" / "items.json") << items;
        // kilnctl regproof's regmapDigest of this common folder: sha256 over "<file name>\n<sha256 of its bytes>\n"
        namespace gd = kiln::boot_gd;
        const std::string digest = gd::hex_of(gd::sha256("items.json\n" + gd::hex_of(gd::sha256(items)) + "\n"));
        const std::string sha(64, 'a');
        auto record = [&](const std::string& digest_member) {
            std::ofstream(d / "server" / (sha + ".json")) << R"({"regmap": 1, "side": "server", "exeSha256": ")" + sha +
                R"(", "gameBuild": "1", "verified": true, )" + digest_member + R"("rows": {"items.maxStack": "ok", "items.rolled": "ok"}})";
        };
        record(R"("regmapDigest": ")" + digest + R"(", )");
        map::RegMap rm;
        std::vector<std::string> errs;
        CHECK(map::load_dir(d.string(), "server", sha, &rm, &errs));
        CHECK(has(errs, "items.maxStack"));
        std::string why;
        CHECK(rm.mapping("items", "maxStack", &why) == Mapping::Unproven && why.find("routing rule") != std::string::npos);
        CHECK(rm.mapping("items", "rolled", &why) == Mapping::Mapped);
        // review2 S1: a record proves the mapping it was proven on. Another digest, none, or a common file edited after the
        // proof: no row is enabled, refused as Unproven naming the reason
        CHECK(rm.common_digest == digest && rm.build.regmap_digest == digest);
        for (const std::string& member : {R"("regmapDigest": ")" + std::string(64, 'b') + R"(", )", std::string()}) {
            record(member);
            map::RegMap other;
            errs.clear();
            CHECK(map::load_dir(d.string(), "server", sha, &other, &errs) && other.has_build && other.build.verified);
            CHECK(other.mapping("items", "rolled", &why) == Mapping::Unproven && why.find("differs from the one this build's record was proven on") != std::string::npos);
            // review3 S4: a record of another mapping is not a verified one (status surfaces and capabilities)
            CHECK(!other.verified() && why.find("a Kiln update is needed") != std::string::npos);
        }
        CHECK(rm.verified());
        record(R"("regmapDigest": ")" + digest + R"(", )");
        std::ofstream(d / "common" / "items.json") << items << "\n";
        map::RegMap edited;
        errs.clear();
        CHECK(map::load_dir(d.string(), "server", sha, &edited, &errs) && edited.common_digest != digest);
        CHECK(edited.mapping("items", "rolled", &why) == Mapping::Unproven && why.find("differs from the one this build's record was proven on") != std::string::npos);
        CHECK(!edited.verified() && why.find("a Kiln update is needed") != std::string::npos && why.find("((") == std::string::npos);
        // review3 S4: the advice fits the case. This server's own record (kilnctl regproof --mark) after common changed: prove
        // it again; a file in common that is not a registry's own (a copy left beside it): remove it, or repair Kiln
        std::ofstream(d / "server" / (sha + ".json")) << R"({"regmap": 1, "side": "server", "exeSha256": ")" + sha +
            R"(", "gameBuild": "1", "verified": true, "markedLocally": true, "regmapDigest": ")" + digest + R"(", "rows": {"items.rolled": "ok"}})";
        map::RegMap local;
        errs.clear();
        CHECK(map::load_dir(d.string(), "server", sha, &local, &errs) && local.build.marked_locally && !has(errs, "markedLocally"));
        CHECK(local.mapping("items", "rolled", &why) == Mapping::Unproven && why.find("kilnctl regproof") != std::string::npos &&
              why.find("Kiln update") == std::string::npos);
        std::ofstream(d / "common" / "items.json") << items;
        std::ofstream(d / "common" / "items - Copy.json") << items;
        map::RegMap stray;
        errs.clear();
        CHECK(map::load_dir(d.string(), "server", sha, &stray, &errs) && stray.stray_common.size() == 1);
        CHECK(stray.mapping("items", "rolled", &why) == Mapping::Unproven && why.find("items - Copy.json") != std::string::npos &&
              why.find("repair or reinstall Kiln") != std::string::npos && why.find("kilnctl") == std::string::npos);
        fs::remove(d / "common" / "items - Copy.json");
        // ---- build packs (since 0.2.0-dev.32.15, pr-b5's rule): lab-proven over carry over nothing; a record proven by a
        // lab on this server (markedLocally) is never replaced; same or better replaces; worse is kept aside, not applied
        {
            const fs::path pack = d / "pack-regmap";
            fs::create_directories(pack / "server");
            const auto rec = [&](const fs::path& dir, const std::string& game_build, const std::string& members) {
                fs::create_directories(dir / "server");
                std::ofstream(dir / "server" / (sha + ".json")) << R"({"regmap": 1, "side": "server", "exeSha256": ")" + sha +
                    R"(", "gameBuild": ")" + game_build + R"(", "regmapDigest": ")" + digest + R"(", )" + members +
                    R"("rows": {"items.rolled": "ok"}})";
            };
            struct Case {
                const char* local;  // members of kiln/regmap's record (nullptr: none)
                const char* pack;   // members of the pack's
                bool used;
                const char* what;
            };
            const Case cases[] = {
                {R"("verified": true, "provenBy": "lab", "markedLocally": true, )", R"("verified": true, "provenBy": "lab", )", false,
                 "a record proven by a lab on this server is never replaced"},
                {R"("verified": true, "markedLocally": true, )", R"("verified": true, "provenBy": "lab", )", false,
                 "nor one marked here before provenBy"},
                {R"("verified": true, "provenBy": "lab", )", R"("verified": true, "provenBy": "carry", )", false,
                 "carry does not replace lab"},
                {R"("verified": true, "provenBy": "mirror", )", R"("verified": true, "provenBy": "carry", )", false,
                 "carry does not replace a client mirror"},
                {R"("verified": true, "provenBy": "lab", )", R"("verified": true, "provenBy": "lab", )", true, "lab replaces lab"},
                {R"("verified": true, )", R"("verified": true, "provenBy": "mirror", )", true, "mirror replaces a record before provenBy"},
                {R"("verified": true, "provenBy": "carry", )", R"("verified": true, "provenBy": "lab", )", true, "lab replaces carry"},
                {R"("verified": true, "provenBy": "carry", )", R"("verified": true, "provenBy": "carry", )", true, "carry replaces carry"},
                {nullptr, R"("verified": true, "provenBy": "carry", )", true, "carry stands in for nothing"},
                {R"("verified": false, )", R"("verified": true, "provenBy": "carry", )", true, "carry replaces an unverified record"},
                {R"("verified": true, "provenBy": "carry", )", R"("verified": false, "provenBy": "lab", )", false,
                 "an unverified pack record is kept aside"},
                {nullptr, R"("verified": false, )", false, "an unverified pack record never stands in, not even for nothing"},
                {nullptr, R"("verified": true, "provenBy": "oracle", )", false, "a provenBy this Kiln does not know is nothing"},
                {R"("verified": true, "provenBy": "carry", "markedLocally": true, )", R"("verified": true, "provenBy": "lab", )", true,
                 "lab replaces a carry record marked here"},
            };
            for (const Case& c : cases) {
                fs::remove(d / "server" / (sha + ".json"));
                if (c.local) rec(d, "1", c.local);
                rec(pack, "2", c.pack);
                map::RegMap rm2;
                errs.clear();
                CHECK(map::load_dir(d.string(), "server", sha, pack.string(), &rm2, &errs));
                const bool used = rm2.has_build && rm2.build.game_build == "2";
                if (used != c.used || !has(errs, c.used ? "is used" : "kept aside")) std::fprintf(stderr, "FAIL pack rank: %s\n", c.what);
                CHECK(used == c.used);
                CHECK(has(errs, c.used ? "is used" : "kept aside"));
                if (!c.used && c.local) CHECK(rm2.has_build && rm2.build.game_build == "1");
            }
            // a pack record proven on another regmap/common enables nothing: never stands in for a carry
            rec(d, "1", R"("verified": true, "provenBy": "carry", )");
            std::ofstream(pack / "server" / (sha + ".json")) << R"({"regmap": 1, "side": "server", "exeSha256": ")" + sha +
                R"(", "gameBuild": "2", "verified": true, "provenBy": "lab", "regmapDigest": ")" + std::string(64, 'b') + R"(", "rows": {}})";
            map::RegMap other_common;
            errs.clear();
            CHECK(map::load_dir(d.string(), "server", sha, pack.string(), &other_common, &errs) && other_common.build.game_build == "1");
            // one that says it was marked on this server is still a pack's: used as lab, never as this server's own
            rec(d, "1", R"("verified": true, "provenBy": "lab", )");
            rec(pack, "2", R"("verified": true, "provenBy": "lab", "markedLocally": true, )");
            map::RegMap claims;
            errs.clear();
            CHECK(map::load_dir(d.string(), "server", sha, pack.string(), &claims, &errs) && claims.build.game_build == "2" &&
                  !claims.build.marked_locally);
            // one of another exe, or one that does not read: kept aside
            std::ofstream(pack / "server" / (sha + ".json")) << R"({"regmap": 1, "side": "server", "exeSha256": ")" + std::string(64, 'c') +
                R"(", "gameBuild": "2", "verified": true, "provenBy": "lab", "regmapDigest": ")" + digest + R"(", "rows": {}})";
            map::RegMap wrong;
            errs.clear();
            CHECK(map::load_dir(d.string(), "server", sha, pack.string(), &wrong, &errs) && wrong.build.game_build == "1" &&
                  has(errs, "does not read"));
            std::ofstream(pack / "server" / (sha + ".json")) << "{";
            map::RegMap broken;
            errs.clear();
            CHECK(map::load_dir(d.string(), "server", sha, pack.string(), &broken, &errs) && broken.build.game_build == "1");
            // no pack folder, or none for this exe: load_dir as before
            map::RegMap none;
            errs.clear();
            CHECK(map::load_dir(d.string(), "server", sha, std::string(), &none, &errs) && none.build.game_build == "1" && !has(errs, "build pack"));
            fs::remove(pack / "server" / (sha + ".json"));
            CHECK(map::load_dir(d.string(), "server", sha, pack.string(), &none, &errs) && none.build.game_build == "1" && !has(errs, "build pack"));
            fs::remove_all(pack);
        }
        record(R"("regmapDigest": "not hex", )");
        map::RegMap bad;
        errs.clear();
        map::load_dir(d.string(), "server", sha, &bad, &errs);
        CHECK(has(errs, "regmapDigest"));
        fs::remove_all(d);
    }
    // ---- the client-looks registries' shipped mappings (0.2.0-dev.32.2)
    if (argc > 1) {
        client_look_map(argv[1], "difficultyUi", 29, {"durability", "worldRefreshTime"});
        client_look_map(argv[1], "fog", 33, {"height.density", "height.extinction"});
        client_look_map(argv[1], "mapZoom", 2, {});
        client_look_map(argv[1], "intro", 4, {});
        client_look_map(argv[1], "mapMarkerLooks", 1, {});
    }
    // ---- 0.2.0-dev.32.3 (cstock-live step 2): storage.craftingStock, a boot hasComponent row of a now field, has its live overlay
    // (kiln-items' crafting stock overlay) and routes with check_routing's one exception: its own read is the template's at the
    // start, a later value goes through the overlay, no joinedClient restart. The committed row gets it from regmap.h's table
    // (regmap/common is bound to its proof); a row naming "live" itself takes it too; without the overlay the same row breaks the
    // rule; "live" names that overlay only, on a boot hasComponent row only.
    if (argc > 1) {
        std::ifstream in(std::string(argv[1]) + "/common/storage.json");
        std::stringstream text;
        text << in.rdbuf();
        std::vector<std::string> errs;
        map::RegistryMap m;
        CHECK(map::load_common(map::json::parse(text.str()), &m, &errs) && errs.empty());
        CHECK(m.rows.count("craftingStock") && map::is_live_overlay(m.rows.at("craftingStock")) && !map::is_live_overlay(m.rows.at("water")));
        auto craft_errors = [](const map::RegistryMap& rm) {
            size_t n = 0;
            for (const std::string& e : map::check_routing(rm))
                if (e.find("storage.craftingStock") != std::string::npos) ++n, std::printf("  routing: %s\n", e.c_str());
            return n;
        };
        CHECK(craft_errors(m) == 0);
        map::json doc = map::json::parse(text.str());
        doc["rows"]["craftingStock"]["live"] = "baseStock";
        map::RegistryMap named;
        errs.clear();
        CHECK(map::load_common(doc, &named, &errs) && errs.empty() && map::is_live_overlay(named.rows.at("craftingStock")) && craft_errors(named) == 0);
        map::RegistryMap plain = m;
        plain.rows.at("craftingStock").live.clear();
        std::vector<std::string> plain_errs = map::check_routing(plain);
        CHECK(has(plain_errs, "storage.craftingStock: a boot back-end write acts only after a restart") &&
              has(plain_errs, "storage.craftingStock: a shared client-needed boot value needs joinedClient restart"));
        doc["rows"]["craftingStock"]["live"] = "toolWear";
        map::RegistryMap wrong;
        errs.clear();
        map::load_common(doc, &wrong, &errs);
        CHECK(has(errs, "storage.craftingStock: live names a Kiln overlay") && !wrong.rows.count("craftingStock"));
        doc["rows"]["craftingStock"].erase("live");
        doc["rows"]["water"]["live"] = "baseStock";
        doc["rows"]["water"]["backend"] = "boot";  // the exception is storage.craftingStock's, not every hasComponent row's
        map::RegistryMap water;
        errs.clear();
        map::load_common(doc, &water, &errs);
        CHECK(has(errs, "storage.water: live names a Kiln overlay"));
        // check_routing itself must not trust a forged tag on another now field, even without load_common's validation.
        auto forged = m;
        auto& deposit = forged.rows.at("areaDeposit");
        deposit.live = "baseStock";
        deposit.conv = "hasComponent";
        deposit.backend = map::Backend::Boot;
        deposit.read = map::Read::Restart;
        CHECK(has(map::check_routing(forged), "storage.areaDeposit: a boot back-end write acts only after a restart"));
    }
    // ---- the repository's regmap: every file loads, every row routes as the schema says, the records are whole
    if (argc > 1) {
        map::RegMap rm;
        std::vector<std::string> errs;
        std::map<std::string, map::BuildRow> server_rows;  // f0d824be's, for the 27054986 record below
        std::map<std::string, map::BuildRow> client_rows;  // 5d9ef2f1's, for the 27054636 mirror below
        for (const char* side : {"server", "client"}) {
            const std::string sha = std::string(side) == "server" ? "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2"
                                                                  : "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77";
            map::RegMap one;
            const bool ok = map::load_dir(argv[1], side, sha, &one, &errs);
            CHECK(ok);
            for (const std::string& e : errs) std::printf("  regmap: %s\n", e.c_str());
            CHECK(errs.empty());
            CHECK(one.has_build && one.build.verified && one.build.side == side);
            // review2 S1: every committed verified record is bound to this tree's regmap/common (a common edit needs a new proof)
            if (one.build.regmap_digest != one.common_digest)
                std::printf("  regmap %s: the record's regmapDigest %s is not regmap/common's %s\n", side, one.build.regmap_digest.c_str(), one.common_digest.c_str());
            CHECK(one.build.regmap_digest == one.common_digest);
            CHECK(one.registries.size() == std::size(gen::kRegistries));  // every schema registry has its regmap/common file (lore: regmap.cpp)
            CHECK(one.registries.count("lore") && one.registries.at("lore").entries.kind == map::EntryKind::LoreNotes &&
                  one.registries.at("lore").rows.empty());
            for (const auto& [name, reg] : one.registries) {
                const auto r = map::check_routing(reg);
                for (const std::string& e : r) std::printf("  routing: %s\n", e.c_str());
                CHECK(r.empty());
            }
            // On 1287369 only the two body limits checked above lack a mapping. Every other applicable field
            // must be mapped or explicitly unproven. Opposite-side fields remain unavailable.
            constexpr int body_unmapped = static_cast<int>(std::size(kBodyStoreLimits));
            int mapped = 0, unproven = 0, unmapped = 0, unavailable = 0;
            for (const gen::Field& f : gen::kFields) {
                std::string why;
                const Mapping m = one.mapping(f.registry, f.path, &why);
                if ((f.side == gen::Side::Client && std::string(side) == "server") ||
                    (f.side == gen::Side::Server && std::string(side) == "client")) {
                    CHECK(m == Mapping::Unmapped && why.find("Unavailable") != std::string::npos);
                    ++unavailable;
                    continue;
                }
                (m == Mapping::Mapped ? mapped : m == Mapping::Unproven ? unproven : unmapped)++;
                if (m == Mapping::Unmapped) std::printf("  unmapped on %s: %s\n", side, why.c_str());
            }
            std::printf("regmap %s: %d mapped, %d unproven, %d unmapped\n", side, mapped, unproven, unmapped);
            CHECK(unmapped == body_unmapped && mapped + unproven + unmapped + unavailable == static_cast<int>(std::size(gen::kFields)));
            // review2 N9: the shipped behaviour of the records, not only their counts. A proven row applies; a row the game's
            // read time is not traced for stays off with that reason; the client record mirrors the server proof row for row
            // (owner ruling 2026-11-23: no client proof of its own), and keeps the server's reasons.
            std::string why;
            CHECK(one.mapping("items", "maxStack", &why) == Mapping::Mapped);
            // dev.32 (registry-r2b): every buffs and abilities row proven in the lab on f0d824be (live round trips and base reads)
            // and mirrored onto the client
            for (const auto& [reg, field] : {std::pair{"buffs", "duration"}, {"buffs", "stacking"}, {"buffs", "kind"}, {"buffs", "saved"},
                                             {"abilities", "timing.release"}, {"abilities", "timing.hit"}, {"abilities", "timing.cost"},
                                             {"abilities", "timing.buff"}})
                CHECK(one.mapping(reg, field, &why) == Mapping::Mapped);
            // registry-proof (31.x): the drop rows (lab drop tables), the loot rows (the roll's disassembly), block and comfort (their readers
            // found) are proven; two rows stay off with a proven reason, refused cleanly
            for (const auto& [reg, field] : {std::pair{"items", "block"}, {"items", "comfort"}, {"loot", "rarities"}, {"loot", "fixedRarity"},
                                             {"loot", "stack.scalable"}, {"loot", "stack.maxScaled"}, {"drops", "entries"}, {"drops", "entries[].item"},
                                             {"drops", "entries[].count.min"}, {"drops", "entries[].count.max"}, {"drops", "entries[].chance"},
                                             {"drops", "entries[].weight"},
                                             // dev.32 (review of registry-loot): the loot registries' rows, lab-proven (write, raw read, revert)
                                             {"lootRules", "rarityWeights.common"}, {"lootRules", "rarityWeights.legendary"},
                                             {"randomLoot", "level.mode"}, {"randomLoot", "level.value"}, {"randomLoot", "levelOffsetRange.max"},
                                             {"randomLoot", "rarity.legendary.mode"}, {"randomLoot", "rarity.legendary.weight"}}) {
                const bool ok = one.mapping(reg, field, &why) == Mapping::Mapped;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, reg, field, why.c_str());
                CHECK(ok);
            }
            // dev.32 (registry-r3b): the world rules and limits rows are proven on this build, the durations' bounds (boot time rows,
            // P70) and the two Kiln hook values (the producer's samples of the game's own functions) included
            for (const auto& [reg, field] : {std::pair{"world", "noBuildZones"}, {"world", "noBuildZones[].min.x"}, {"world", "playableAreas"},
                                             {"world", "playableAreas[].max.z"}, {"difficulty", "enemyDamageFactor.max"}, {"difficulty", "dayTimeDuration.min"},
                                             {"difficulty", "fromHungerToStarving.max"}, {"difficulty", "flameLevelFogRemoval.max"},
                                             {"limits", "maxAltars"}, {"limits", "giftingRange"}}) {
                const bool ok = one.mapping(reg, field, &why) == Mapping::Mapped;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, reg, field, why.c_str());
                CHECK(ok);
            }
            CHECK(one.mapping("items", "fuel.burnTime", &why) == Mapping::Mapped && one.field_never_read("items", "fuel.burnTime"));
            // dev.32 (lane registry-r2a, lab-proven on f0d824be, mirrored on the client): every creatures and arsenals row, a perk's
            // value (both kinds) and armour; the perk damage bonus stays off with its reason (its read time is not traced)
            for (const auto& [reg, field] : {std::pair{"creatures", "kind"}, {"creatures", "level"}, {"creatures", "faction"}, {"creatures", "scale"},
                                             {"creatures", "arsenal"}, {"creatures", "resist.fire"}, {"creatures", "speed.walk"}, {"creatures", "sight.range"},
                                             {"creatures", "health.levelFactor"}, {"creatures", "loot.slots.max"}, {"arsenals", "attacks"},
                                             {"arsenals", "attacks[].chance"}, {"arsenals", "attacks[].maxRange"}, {"perks", "value"}, {"perks", "armor.enabled"},
                                             {"perks", "armor.shroud"}}) {
                const bool ok = one.mapping(reg, field, &why) == Mapping::Mapped;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, reg, field, why.c_str());
                CHECK(ok);
            }
            // 0.2.0-dev.33.36: perks.damage.healing is read by the client perk tooltip (plainly mapped); the four whole-number
            // damage kinds are mapped with read "never" (edits taken, logged once in kiln.log)
            CHECK(one.mapping("perks", "damage.ice", &why) == Mapping::Mapped);
            CHECK(one.mapping("perks", "damage.healing", &why) == Mapping::Mapped && !one.field_never_read("perks", "damage.healing"));
            for (const char* df : {"damage.wood", "damage.stone", "damage.metal", "damage.explosion"}) {
                CHECK(one.mapping("perks", df, &why) == Mapping::Mapped && one.field_never_read("perks", df));
            }
            // G11's registries and fields, lab-proven on f0d824be and mirrored: the materials registries' boot rows (on the entry's
            // element) and their loot item (read-only, from the base), spawns (live), the new items, balance and creatures rows
            for (const auto& [reg, field] : {std::pair{"materials", "hardness"}, {"materials", "health"}, {"materials", "loot"},
                                             {"terrainMaterials", "blocksPerLoot"}, {"terrainMaterials", "breaks"}, {"spawns", "maxAlive"},
                                             {"spawns", "timeout.min"}, {"items", "category"}, {"items", "equipSlot"}, {"items", "visualTemplate"},
                                             {"balance", "salvage.start"}, {"balance", "unlockCost.item"}, {"creatures", "sight.coneAngle"},
                                             {"perks", "damage.cut"}, {"perks", "damage.enabled"},
                                             // G7: the taming fields made writable (live), proven by TM3's regproof's round trip
                                             {"creatures", "tameable"}, {"creatures", "favoriteBait"}, {"creatures", "tamingSteps"},
                                             // INT3b: G11b's items.toolWear (sampled through kiln.toolwear's status) and G6b's live skills.links
                                             // (a link taken away), proven by INT3b's regproof and mirrored
                                             {"items", "toolWear"}, {"skills", "links"}}) {
                const bool ok = one.mapping(reg, field, &why) == Mapping::Mapped;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, reg, field, why.c_str());
                CHECK(ok);
            }
            // dev.32 (lane registry-r3a): recipes.station names a stations id now, and the skills and stations rows are proven
            // (skills.cost by its live round trip, the read-only rows from the base)
            for (const auto& [reg, field] : {std::pair{"recipes", "station"}, {"skills", "cost"}, {"skills", "maxLevel"}, {"skills", "kind"},
                                             {"skills", "class"}, {"skills", "unlocks"}, {"stations", "item"}, {"stations", "npc"}}) {
                const bool ok = one.mapping(reg, field, &why) == Mapping::Mapped;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, reg, field, why.c_str());
                CHECK(ok);
            }
            // 0.2.0-dev.32.1 (NEXT's regproof on f0d824be, mirrored): the movement registry's read rows, and jace-b1's items and balance
            // rows (the glider, the altar slot, what an item places, its ammunition; gem salvage and the fishing settings per difficulty)
            for (const auto& [reg, field] : {std::pair{"movement", "stepHeight.voxels"}, {"movement", "stepHeight.props"},
                                             {"movement", "fallDamage.start"}, {"movement", "fallDamage.lethal"}, {"movement", "discoveryRange"},
                                             {"movement", "slope.sliding"}, {"movement", "slope.fallDamage"}, {"movement", "slope.slidingMaterial"},
                                             {"items", "glider.acceleration"}, {"items", "glider.dragVertical"}, {"items", "glider.yawSpeed"},
                                             {"items", "altarSlot"}, {"items", "placedMaterial"}, {"items", "placedTerrain"}, {"items", "ammunition"},
                                             {"balance", "gemSalvage"}, {"balance", "fishing.normal.rodStrength"},
                                             {"balance", "fishing.veryHard.advancedMinigame"}}) {
                const bool ok = one.mapping(reg, field, &why) == Mapping::Mapped;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, reg, field, why.c_str());
                CHECK(ok);
            }
            // 0.2.0-dev.33.36: slope.steepFloor is read by grounded movement (plainly mapped); the five slide.* rows are mapped with
            // read "never" (edits taken, logged once in kiln.log)
            CHECK(one.mapping("movement", "slope.steepFloor", &why) == Mapping::Mapped && !one.field_never_read("movement", "slope.steepFloor"));
            for (const char* sf : {"slide.downhillFactor", "slide.downhillAcceleration", "slide.lateralAcceleration",
                                   "slide.uphillAcceleration", "slide.maxUphillSpeed"}) {
                CHECK(one.mapping("movement", sf, &why) == Mapping::Mapped && one.field_never_read("movement", sf));
            }
            // review-loot: storage has no loot.disabled row (dropped: the fill an opened container runs never reads the flag)
            CHECK(one.mapping("storage", "loot.disabled", &why) == Mapping::Unmapped);
            // 0.2.0-dev.32.2 (client-looks): on the client, also the unproven rows of the registries a player's own game owns (no
            // game code reads them: difficultyUi's durability and worldRefreshTime, ...)
            // 0.2.0-dev.33.36: all five PayUsageCost config kinds share the same impactValues layout and payer lookup table,
            // so all four additional cost kinds are enabled on both sides (abilities.costs[].mana was already ok).
            for (const char* field : {"costs[].fuel", "costs[].fuelCharges", "costs[].specialAbility", "costs[].stamina"}) {
                const bool ok = one.mapping("abilities", field, &why) == Mapping::Mapped;
                if (!ok) std::printf("  %s: abilities.%s: %s\n", side, field, why.c_str());
                CHECK(ok);
            }
            constexpr int kCostsUnprovenByData = 0;
            int local_unproven = 0;
            for (const gen::Field& f : gen::kFields) {
                const auto r = one.registries.find(f.registry);
                if (f.side != gen::Side::Client || std::string(side) != "client" || r == one.registries.end()) continue;
                const auto row = r->second.rows.find(f.path);
                if (row != r->second.rows.end() && row->second.state == map::RowState::Unproven) ++local_unproven;
            }
            // dev.32 (lane attr-gear): its 15 rows stay off on this older build with the stamp's reason (named here so a NEW
            // unproven row still fails)
            int attr_gear_unproven = 0;
            for (const auto& [reg, field] : kAttrGearRows) {
                const bool ok = one.mapping(reg, field, &why) == Mapping::Unproven && why.find("no lab round trip") != std::string::npos;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, reg, field, why.c_str());
                CHECK(ok);
                attr_gear_unproven += ok;
            }
            int fishing_unproven = 0;
            for (const gen::Field& f : gen::kFields) {
                if (!fishing_row(f.registry, f.path) || (f.side == gen::Side::Client && std::string(side) == "server") ||
                    (f.side == gen::Side::Server && std::string(side) == "client"))
                    continue;
                const bool ok = one.mapping(f.registry, f.path, &why) == Mapping::Unproven && why.find("no lab round trip") != std::string::npos;
                if (!ok) std::printf("  %s: %s.%s: %s\n", side, f.registry, f.path, why.c_str());
                CHECK(ok);
                fishing_unproven += ok;
            }
            bool spells_ok = true;
            const int spells_unproven = spells_rows_unproven(one, side, &spells_ok);
            CHECK(spells_ok);
            // 1.0: room for a second view of the world (limits.sceneViews) needs places in the game's start that are not all known on
            // this older client; a server has no such row
            const int views_unproven = std::string(side) == "client";
            if (views_unproven)
                CHECK(one.mapping("limits", "sceneViews", &why) == Mapping::Unproven && why.find("on this older game version") != std::string::npos);
            CHECK(mapped == static_cast<int>(std::size(gen::kFields)) - kCostsUnprovenByData - local_unproven - attr_gear_unproven - spells_unproven - fishing_unproven - views_unproven - body_unmapped - unavailable &&
                  unproven == kCostsUnprovenByData + local_unproven + attr_gear_unproven + spells_unproven + fishing_unproven + views_unproven);
            if (std::string(side) == "client") {
                // review3 N4: row for row only where the client's layout of the registry's root type is the server's (a
                // later client layout may differ legitimately: those rows are unproven); never ok where the server is not
                int same_layout = 0, client_only = 0;
                for (const auto& [q, state] : one.build.rows) {
                    const auto reg = one.registries.find(q.substr(0, q.find('.')));
                    CHECK(reg != one.registries.end());
                    if (reg == one.registries.end()) continue;
                    // client-only step 3 / 0.2.0-dev.32.2: a row of a client-only source or field has no server row to follow (the
                    // offline client proof proves a client-local one); it is never compared with the server's
                    const std::string field = q.substr(q.find('.') + 1);
                    const bool client_field = std::any_of(std::begin(gen::kFields), std::end(gen::kFields), [&](const gen::Field& f) {
                        return reg->first == f.registry && field == f.path && f.side == gen::Side::Client;
                    });
                    if (reg->second.entries.side == "client" || client_field) {
                        ++client_only;
                        continue;
                    }
                    const std::string& root = reg->second.entries.resource_type;
                    const auto cl = one.build.layouts.find(root), sl = rm.build.layouts.find(root);
                    const auto server_row = rm.build.rows.find(q);
                    CHECK(state != map::BuildRow::Ok || (server_row != rm.build.rows.end() && server_row->second == map::BuildRow::Ok));
                    if (cl == one.build.layouts.end() || sl == rm.build.layouts.end() || cl->second != sl->second) continue;
                    ++same_layout;
                    CHECK(server_row != rm.build.rows.end() && server_row->second == state);
                    if (q == "perks.damage.healing") continue;  // the client's own words: only its tooltip shows this one
                    const auto cr = one.build.reasons.find(q), sr = rm.build.reasons.find(q);
                    CHECK((cr == one.build.reasons.end()) == (sr == rm.build.reasons.end()) && (cr == one.build.reasons.end() || cr->second == sr->second));
                }
                std::printf("regmap client: %d of %zu rows compared row for row (same layout as the server's), %d client-only rows of its own\n",
                            same_layout, one.build.rows.size(), client_only);
                CHECK(one.build.game_build == rm.build.game_build && one.build.regmap_digest == rm.build.regmap_digest);
            }
            if (std::string(side) == "server") server_rows = one.build.rows;
            else client_rows = one.build.rows;
            rm = std::move(one);
        }
        // server 27054986 (d6037fd6, game build 1313305): its record from the lab proof of gu-regproof, bound to this
        // regmap/common. Every row as on f0d824be (the same unproven rows with the same reasons) but one: the game removed
        // GameSettings.fishingDifficulty, so difficultyPresets.fishingDifficulty is unmapped on it and refused per entry.
        {
            map::RegMap nb;
            std::vector<std::string> e2;
            CHECK(map::load_dir(argv[1], "server", "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605", &nb, &e2));
            for (const std::string& e : e2) std::printf("  regmap 27054986: %s\n", e.c_str());
            CHECK(e2.empty());
            CHECK(nb.has_build && nb.build.verified && nb.build.side == "server" && nb.build.game_build == "1313305");
            CHECK(nb.build.regmap_digest == nb.common_digest);
            std::string why;
            CHECK(nb.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0 &&
                  why.find("1313305") != std::string::npos);
            CHECK(nb.mapping("items", "toolWear", &why) == Mapping::Mapped);  // tool wear approved on this build (wear.h)
            int same = 0, differ = 0;
            for (const auto& [q, state] : server_rows) {
                const auto it = nb.build.rows.find(q);
                if (it != nb.build.rows.end() && it->second == state) { ++same; continue; }
                ++differ;
                if (q != "difficultyPresets.fishingDifficulty") std::printf("  27054986: %s differs from f0d824be's\n", q.c_str());
            }
            std::printf("regmap server 27054986: %d rows as on f0d824be, %d differ\n", same, differ);
            CHECK(differ == 1 && nb.build.rows.size() == server_rows.size());
            const auto fishing = nb.build.rows.find("difficultyPresets.fishingDifficulty");
            CHECK(fishing != nb.build.rows.end() && fishing->second == map::BuildRow::Unmapped);
            // server hotfix 27094742 (3eda8e4e): its own lab proof (gu-27094742), bound to this regmap/common; the game data
            // is byte-identical to 27054986's, so every row as on d6037fd6 (fishingDifficulty unmapped there too)
            map::RegMap nn;
            std::vector<std::string> e5;
            CHECK(map::load_dir(argv[1], "server", "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956", &nn, &e5));
            for (const std::string& e : e5) std::printf("  regmap 27094742: %s\n", e.c_str());
            CHECK(e5.empty());
            CHECK(nn.has_build && nn.build.verified && nn.build.side == "server" && nn.build.game_build == "1317040");
            CHECK(nn.build.regmap_digest == nn.common_digest);
            CHECK(nn.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0);
            CHECK(nn.mapping("items", "toolWear", &why) == Mapping::Mapped);  // tool wear approved on this build too (wear.h)
            CHECK(nn.build.rows == nb.build.rows);
            std::printf("regmap server 27094742: %zu rows, the same as 27054986's: %s\n", nn.build.rows.size(),
                        nn.build.rows == nb.build.rows ? "yes" : "no");
            // server 27235125 (41bef056, game build 1321983): its own lab proof plus drops.entries carry on identical
            // DefaultInventoryResource layout 0xb68d740d and 422 archive blobs; every row as on 27094742
            map::RegMap ns4;
            std::vector<std::string> e7;
            CHECK(map::load_dir(argv[1], "server", "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3", &ns4, &e7));
            for (const std::string& e : e7) std::printf("  regmap 27235125: %s\n", e.c_str());
            CHECK(e7.empty());
            CHECK(ns4.has_build && ns4.build.verified && ns4.build.side == "server" && ns4.build.game_build == "1321983");
            CHECK(ns4.build.regmap_digest == ns4.common_digest);
            CHECK(ns4.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0);
            CHECK(ns4.mapping("items", "toolWear", &why) == Mapping::Mapped);
            CHECK(ns4.mapping("drops", "entries", &why) == Mapping::Mapped);
            // attr-gear (12-11): its own lab proof again (gu27235125, against 27094742), drops.entries carried as on 12-09: every row
            // as on 27094742 but the lane's 15, proven here
            const bool same4 = same_but_attr_gear(ns4, nn, "regmap 27235125");
            CHECK(same4);
            std::printf("regmap server 27235125: %zu rows, the same as 27094742's but attr-gear's (proven here): %s\n", ns4.build.rows.size(),
                        same4 ? "yes" : "no");
        }
        // client 27054636 (9dc2f50d, the same game build): mirrored from that server record (kilnctl regproof --mirror, owner
        // ruling: no client is run for a proof) with the client offline proof of the client-local rows. Every row as on
        // client 26430625 but fishingDifficulty: unmapped here (removed from keen::ecs::GameSettings in 1313305, matching the server).
        {
            map::RegMap nc;
            std::vector<std::string> e3;
            CHECK(map::load_dir(argv[1], "client", "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c", &nc, &e3));
            for (const std::string& e : e3) std::printf("  regmap client 27054636: %s\n", e.c_str());
            CHECK(e3.empty());
            CHECK(nc.has_build && nc.build.verified && nc.build.side == "client" && nc.build.game_build == "1313305");
            CHECK(nc.build.regmap_digest == nc.common_digest);
            std::string why;
            CHECK(nc.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0);
            CHECK(nc.mapping("items", "toolWear", &why) == Mapping::Mapped);
            int same = 0, differ = 0;
            for (const auto& [q, state] : client_rows) {
                const auto it = nc.build.rows.find(q);
                if (it != nc.build.rows.end() && it->second == state) { ++same; continue; }
                ++differ;
                if (q != "difficultyPresets.fishingDifficulty") std::printf("  client 27054636: %s differs from 5d9ef2f1's\n", q.c_str());
            }
            std::printf("regmap client 27054636: %d rows as on 5d9ef2f1, %d differ\n", same, differ);
            CHECK(differ == 1 && nc.build.rows.size() == client_rows.size());
            // client hotfix 27063612 (20f1d447, the same game build): mirrored from the same server record; every row and reason
            // as on 27054636 (the two client exes give the same reflection)
            map::RegMap nh;
            std::vector<std::string> e4;
            CHECK(map::load_dir(argv[1], "client", "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d", &nh, &e4));
            for (const std::string& e : e4) std::printf("  regmap client 27063612: %s\n", e.c_str());
            CHECK(e4.empty());
            CHECK(nh.has_build && nh.build.verified && nh.build.side == "client" && nh.build.game_build == "1313305");
            CHECK(nh.build.regmap_digest == nh.common_digest);
            CHECK(nh.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0);
            CHECK(nh.mapping("items", "toolWear", &why) == Mapping::Mapped);
            CHECK(nh.build.rows == nc.build.rows);
            std::printf("regmap client 27063612: %zu rows, the same as 27054636's: %s\n", nh.build.rows.size(),
                        nh.build.rows == nc.build.rows ? "yes" : "no");
            // client hotfix 27093864 (12360f80, game build 1317040 = server 27094742's): mirrored from server 27094742's lab
            // record; the three knowledge-query rows (knowledge.kind, balance.skillPoints.{shroudRoot,elixirWell}), which the
            // mirror's reflection closure does not reach, carried as on 20f1d447 and as server 27094742's proof accepted them
            // (GameKnowledgeQueryResourceDb layout 0xb2fce251 and both knowledge resources the same on the client exe/archive):
            // every row as on 27063612
            map::RegMap nj;
            std::vector<std::string> e6;
            CHECK(map::load_dir(argv[1], "client", "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33", &nj, &e6));
            for (const std::string& e : e6) std::printf("  regmap client 27093864: %s\n", e.c_str());
            CHECK(e6.empty());
            CHECK(nj.has_build && nj.build.verified && nj.build.side == "client" && nj.build.game_build == "1317040");
            CHECK(nj.build.regmap_digest == nj.common_digest);
            CHECK(nj.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0);
            CHECK(nj.mapping("items", "toolWear", &why) == Mapping::Mapped);
            int differ_j = 0;
            for (const auto& [q, state] : nh.build.rows) {
                const auto it = nj.build.rows.find(q);
                if (it != nj.build.rows.end() && it->second == state) continue;
                if (++differ_j <= 5) std::printf("  client 27093864: %s differs from 20f1d447's\n", q.c_str());
            }
            CHECK(differ_j == 0 && nj.build.rows.size() == nh.build.rows.size());
            CHECK(nj.mapping("knowledge", "kind", &why) == Mapping::Mapped);
            CHECK(nj.mapping("balance", "skillPoints.shroudRoot", &why) == Mapping::Mapped);
            CHECK(nj.mapping("balance", "skillPoints.elixirWell", &why) == Mapping::Mapped);
            CHECK(nj.mapping("knowledge", "skillPoints", &why) == Mapping::Mapped);
            std::printf("regmap client 27093864: %zu rows, the same as 27063612's: %s\n", nj.build.rows.size(),
                        differ_j == 0 ? "yes" : "no");
            // client 27234833 (598f0973, game build 1321983 = server 27235125's): mirrored from server 27235125's
            // record with client offline proof; every row as on 27093864
            map::RegMap nc5;
            std::vector<std::string> e8;
            CHECK(map::load_dir(argv[1], "client", "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6", &nc5, &e8));
            for (const std::string& e : e8) std::printf("  regmap client 27234833: %s\n", e.c_str());
            CHECK(e8.empty());
            CHECK(nc5.has_build && nc5.build.verified && nc5.build.side == "client" && nc5.build.game_build == "1321983");
            CHECK(nc5.build.regmap_digest == nc5.common_digest);
            CHECK(nc5.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0);
            CHECK(nc5.mapping("items", "toolWear", &why) == Mapping::Mapped);
            CHECK(nc5.mapping("drops", "entries", &why) == Mapping::Mapped);
            // attr-gear (12-11): mirrored from the new server proof, with the client offline proof: every row as on 27093864 but the
            // lane's 15, mapped here
            const bool same5 = same_but_attr_gear(nc5, nj, "regmap client 27234833");
            CHECK(same5);
            std::printf("regmap client 27234833: %zu rows, the same as 27093864's but attr-gear's (mapped here): %s\n", nc5.build.rows.size(),
                        same5 ? "yes" : "no");
        }
        // newest server 27410843 (8fbc801b) and client 27410447 (189a2b13): verify all four abilities.costs[] rows are mapped
        {
            for (const auto& [side, sha] : {std::pair{"server", "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427"},
                                            std::pair{"client", "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478"}}) {
                map::RegMap cur;
                std::vector<std::string> ecur;
                CHECK(map::load_dir(argv[1], side, sha, &cur, &ecur) && ecur.empty() && cur.verified());
                std::string why;
                for (const char* field : {"costs[].fuel", "costs[].fuelCharges", "costs[].specialAbility", "costs[].stamina"}) {
                    const bool ok = cur.mapping("abilities", field, &why) == Mapping::Mapped;
                    if (!ok) std::printf("  newest %s: abilities.%s: %s\n", side, field, why.c_str());
                    CHECK(ok);
                }
                CHECK(cur.mapping("movement", "slope.steepFloor", &why) == Mapping::Mapped && !cur.field_never_read("movement", "slope.steepFloor"));
                for (const char* sf : {"slide.downhillFactor", "slide.downhillAcceleration", "slide.lateralAcceleration",
                                       "slide.uphillAcceleration", "slide.maxUphillSpeed"}) {
                    CHECK(cur.mapping("movement", sf, &why) == Mapping::Mapped && cur.field_never_read("movement", sf));
                }
                CHECK(cur.mapping("perks", "damage.healing", &why) == Mapping::Mapped && !cur.field_never_read("perks", "damage.healing"));
                for (const char* df : {"damage.wood", "damage.stone", "damage.metal", "damage.explosion"}) {
                    CHECK(cur.mapping("perks", df, &why) == Mapping::Mapped && cur.field_never_read("perks", df));
                }
                CHECK(cur.mapping("items", "fuel.burnTime", &why) == Mapping::Mapped && cur.field_never_read("items", "fuel.burnTime"));
                CHECK(cur.mapping("difficultyPresets", "fishingDifficulty", &why) == Mapping::Unmapped && why.find("Unmapped: ") == 0);
                if (std::string(side) == "client") {
                    for (const auto& [reg, field] : {std::pair{"difficultyUi", "durability"}, {"difficultyUi", "worldRefreshTime"},
                                                     {"fog", "height.density"}, {"fog", "height.extinction"}}) {
                        CHECK(cur.mapping(reg, field, &why) == Mapping::Mapped && cur.field_never_read(reg, field));
                    }
                }
                CHECK(cur.mapping("creatures", "visibilityRange", &why) == Mapping::Mapped);
                CHECK(cur.mapping("items", "itemClass", &why) == Mapping::Mapped);
                int cur_unproven = 0, fishing = 0;
                for (const gen::Field& f : gen::kFields) {
                    if (fishing_row(f.registry, f.path)) {
                        CHECK(cur.mapping(f.registry, f.path, &why) == Mapping::Mapped);
                        ++fishing;
                    }
                    if (cur.mapping(f.registry, f.path, &why) == Mapping::Unproven) {
                        std::printf("  newest %s unexpected unproven: %s.%s: %s\n", side, f.registry, f.path, why.c_str());
                        ++cur_unproven;
                    }
                }
                CHECK(fishing == 32);
                CHECK(cur_unproven == 0);
            }
        }
        std::printf("regmap: %zu registries loaded from %s\n", rm.registries.size(), argv[1]);
    }
    std::printf("registry-regmap-test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
