// SPDX-License-Identifier: MIT
// kiln.content registry views: the service behind kiln.registry.view (registry/view_service.h), on the host over a fake game:
// two resource types with entries held as JSON, the registries' resolved view faked. Not before the stage; the catalog with
// every registry (a fixture registry too) and every resource type; reads of advanced fields in Kiln form, per entry, an id
// field naming another view's entry; refusals per entry in Kiln words (no such field, a kind the view cannot read, a member
// this entry lacks), each logged once; a resource added later; stable views reading through the registry; selectors.
#include <algorithm>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <future>
#include <string>
#include <thread>
#include <unistd.h>

#include "../registry/compose.h"
#include "../registry/declared.h"
#include "../registry/schema_ir.h"
#include "../registry/view_service.h"

using namespace kc::registry;
using views::json;
using views::StreamResult;
using views::TypeDesc;
using views::TypeKind;

static int g_fail = 0, g_pass = 0;
#define CHECK(c)                                                                  \
    do {                                                                          \
        if (c) ++g_pass;                                                          \
        else { ++g_fail; std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); } \
    } while (0)

namespace {
using P = std::shared_ptr<const TypeDesc>;
P leaf(TypeKind k) {
    auto t = std::make_shared<TypeDesc>();
    t->kind = k;
    return t;
}
P st(std::vector<std::pair<std::string, P>> fields) {
    auto t = std::make_shared<TypeDesc>();
    t->kind = TypeKind::Struct, t->fields = std::move(fields);
    return t;
}
P list(P el) {
    auto t = std::make_shared<TypeDesc>();
    t->kind = TypeKind::List, t->element = std::move(el);
    return t;
}
P ref(const std::string& target) {
    auto t = std::make_shared<TypeDesc>();
    t->kind = TypeKind::Ref, t->target = target;
    return t;
}
P en(std::vector<std::string> v) {
    auto t = std::make_shared<TypeDesc>();
    t->kind = TypeKind::Enum, t->values = std::move(v);
    return t;
}
TypeDesc root(const std::string& name, uint32_t hash, std::vector<std::pair<std::string, P>> fields) {
    TypeDesc t = *st(std::move(fields));
    t.name = name, t.hash = hash;
    return t;
}

constexpr uint32_t kQuest = 0x1111, kItem = 0x2222;
KilnAssetKey key(uint8_t n, uint32_t type) {
    KilnAssetKey k{};
    k.guid[15] = n;
    k.type = type;
    return k;
}
std::string guid(uint8_t n) {
    char b[40];
    std::snprintf(b, sizeof b, "00000000-0000-0000-0000-0000000000%02x", n);
    return b;
}

struct Game {
    bool ready = true;
    std::map<uint32_t, std::vector<std::pair<KilnAssetKey, json>>> res;
    int member_calls = 0;
    int bounded_reads = 0;  // Codex R3-03: member reads given a budget (a batch's)
    std::vector<std::string> log;
    std::map<std::string, std::string> registry;  // "<registry>|<id>|<field>" -> value JSON
    std::vector<std::string> selectors;           // what the registry's select was given
    std::map<uint32_t, int> list_calls;           // listings per type
    bool describe_next = false;                   // quests have "next", a reference to another quest
    bool story = false;                           // the build also has keen::story::QuestResource (dev.32 J1b: "quest" is contested)
    std::function<void(uint32_t type)> on_list;   // runs before a listing (another thread's mod changing the resources)
    std::function<void(uint32_t type, const std::string& path)> on_member;  // runs before a member read
    size_t handed = 0;                            // Codex R4-02: elements the streaming reads handed over (streams below)
    int kind_reads = 0;                           // ... and kinds' reads (the tags of a member)
    size_t registry_limit = SIZE_MAX;             // ... and the limit the last registry read was given
};

views::ServiceEnv env(Game& g, std::optional<Schema> schema = std::nullopt) {
    views::ServiceEnv e;
    e.ready = [&g](std::string* why) { return g.ready || (*why = "the game's resources are not loaded yet", false); };
    e.resource_types = [&g](std::string*) {
        std::vector<std::pair<std::string, uint32_t>> t{{"keen::QuestResource", kQuest}, {"keen::ItemInfo", kItem}};
        if (g.story) t.emplace_back("keen::story::QuestResource", 0x3333);
        return t;
    };
    e.describe = [&g](const std::string& type) -> std::optional<TypeDesc> {
        if (type == "keen::story::QuestResource") return root(type, 0x3333, {{"debugName", leaf(TypeKind::Text)}});
        if (type == "keen::QuestResource") {
            TypeDesc q = root(type, kQuest,
                              {{"debugName", leaf(TypeKind::Text)}, {"xpReward", leaf(TypeKind::Int)}, {"kind", en({"Main", "Side_Quest"})},
                               {"rewardItems", list(st({{"item", ref("keen::ItemInfo")}, {"count", leaf(TypeKind::Int)}}))},
                               {"events", list(leaf(TypeKind::Variant))}, {"bonus", leaf(TypeKind::Float)}});
            if (g.describe_next) q.fields.insert(q.fields.begin() + 1, {"next", ref("keen::QuestResource")});
            return q;
        }
        if (type == "keen::ItemInfo") return root(type, kItem, {{"debugName", leaf(TypeKind::Text)}, {"maxStackSize", leaf(TypeKind::Int)}});
        return std::nullopt;
    };
    e.list = [&g](uint32_t type, std::vector<KilnAssetKey>* out) {
        if (g.on_list) g.on_list(type);
        ++g.list_calls[type];
        out->clear();
        for (const auto& [k, _] : g.res[type]) out->push_back(k);
        return true;
    };
    e.member = [&g](const KilnAssetKey& k, const std::string&, const std::string& path, json* out, std::string* why, views::Budget* b) {
        if (g.on_member) g.on_member(k.type, path);
        ++g.member_calls;
        if (b) ++g.bounded_reads;
        for (const auto& [kk, doc] : g.res[k.type]) {
            if (std::memcmp(kk.guid, k.guid, 16) != 0) continue;
            const json* cur = &doc;
            std::string rest = path;
            while (!rest.empty()) {
                const size_t dot = rest.find('.');
                std::string seg = rest.substr(0, dot);
                rest = dot == std::string::npos ? "" : rest.substr(dot + 1);
                size_t idx = SIZE_MAX;
                if (const size_t b = seg.find('['); b != std::string::npos) idx = std::stoul(seg.substr(b + 1)), seg = seg.substr(0, b);
                if (!cur->is_object() || !cur->contains(seg)) return *why = seg + ": nothing there", false;
                cur = &(*cur)[seg];
                if (idx != SIZE_MAX) {
                    if (!cur->is_array() || idx >= cur->size()) return *why = "the list has " + std::to_string(cur->size()) + " entries", false;
                    cur = &(*cur)[idx];
                }
            }
            if (b && !b->take(cur->dump().size())) return *why = path + ": more than the answer may still take", false;  // Codex R3-03
            *out = *cur;
            return true;
        }
        return *why = "no such resource", false;
    };
    e.regmap = [](map::RegMap* rm) {
        std::vector<std::string> errs;
        map::load_common(json::parse(R"({"regmap": 1, "registry": "items",
            "entries": {"kind": "resource", "resourceType": "keen::ItemInfo", "name": "debugName", "guid": "objectId", "id": "itemId"},
            "rows": {"maxStack": {"paths": ["maxStackSize"], "conv": "int", "read": "worldLoad", "backend": "live"}}})"),
                         &rm->registries["items"], &errs);
        return true;
    };
    e.aliases = [](views::Aliases* a, std::vector<std::string>*) { *a = {}; return true; };
    e.schema = std::move(schema);
    e.registry_read = [&g](const std::string& r, const std::string& id, const std::string& f, std::string* out, size_t limit) -> KilnResult {
        g.registry_limit = limit;
        const auto it = g.registry.find(r + "|" + id + "|" + f);
        if (it == g.registry.end()) return KILN_ERR_NOT_FOUND;
        if (it->second.size() > limit) return KILN_ERR_BUFFER_TOO_SMALL;  // as the stage's: measured, nothing made
        *out = it->second;
        return KILN_OK;
    };
    e.registry_select = [&g](const std::string& r, const std::string& sel, std::string* out) -> KilnResult {
        g.selectors.push_back(sel);
        if (r != "items") return KILN_ERR_UNAVAILABLE;
        *out = sel == "\"*\"" ? R"(["game:wood","game:stone"])" : R"(["game:wood"])";
        return KILN_OK;
    };
    e.registry_mapping = [](const std::string& q, std::string* state, std::string* reason) {
        if (q == "items.fuel.burnTime") return *state = "unproven", *reason = "no game code reads it", true;
        return *state = "mapped", reason->clear(), true;
    };
    e.log = [&g](int, const std::string& line) { g.log.push_back(line); };
    return e;
}

void quests(Game& g) {
    g.res[kQuest] = {
        {key(1, kQuest), json::parse(R"({"debugName": "Quest_Main", "xpReward": 100, "kind": "Main", "bonus": 1.5,
             "rewardItems": [{"item": "00000000-0000-0000-0000-000000000020", "count": 2}], "events": []})")},
        {key(2, kQuest), json::parse(R"({"debugName": "Quest_Side", "xpReward": 40, "kind": "Side_Quest",
             "rewardItems": [], "events": []})")},  // no "bonus": this entry lacks the member
        {key(3, kQuest), json::parse(R"({"debugName": "Quest_Odd", "xpReward": 7, "kind": "Daily", "bonus": 0, "rewardItems": [], "events": []})")}};
    g.res[kItem] = {{key(10, kItem), json::parse(R"({"debugName": "Wood", "maxStackSize": 20})")},
                    {key(11, kItem), json::parse(R"({"debugName": "Stone", "maxStackSize": 50})")}};
}

// dev.32 J1d: a JSON walk of a member path as the walker reads one, kinds of variants included: "[n]" an index, "[<type>#<k>]" the
// k-th element whose "$type" is the type (rbytes::member_typed's form).
bool walk(const json& doc, const std::string& path, json* out, std::string* why) {
    const json* cur = &doc;
    size_t i = 0;
    while (i < path.size()) {
        if (path[i] == '.') {
            ++i;
            continue;
        }
        if (path[i] == '[') {
            const size_t close = path.find(']', i);
            const std::string in = path.substr(i + 1, close - i - 1);
            i = close + 1;
            if (!cur->is_array()) return *why = "not a list", false;
            if (!in.empty() && std::isdigit(static_cast<unsigned char>(in[0]))) {
                const size_t n = std::stoul(in);
                if (n >= cur->size()) return *why = "the list has " + std::to_string(cur->size()) + " entries", false;
                cur = &(*cur)[n];
                continue;
            }
            const size_t h = in.find('#');
            const std::string type = in.substr(0, h);
            size_t nth = h == std::string::npos ? 0 : std::stoul(in.substr(h + 1)), seen = 0;
            const json* hit = nullptr;
            for (const json& x : *cur)
                if (x.is_object() && x.value("$type", std::string()) == type && seen++ == nth) {
                    hit = &x;
                    break;
                }
            if (!hit) return *why = "no " + type + " #" + std::to_string(nth), false;
            cur = hit;
            continue;
        }
        size_t end = path.find_first_of(".[", i);
        const std::string seg = path.substr(i, end == std::string::npos ? std::string::npos : end - i);
        i = end == std::string::npos ? path.size() : end;
        if (!cur->is_object() || !cur->contains(seg)) return *why = seg + ": nothing there", false;
        cur = &(*cur)[seg];
    }
    *out = *cur;
    return true;
}

P variant(std::vector<std::pair<std::string, uint32_t>> kinds) {
    auto t = std::make_shared<TypeDesc>();
    t->kind = TypeKind::Variant, t->kinds = std::move(kinds);
    return t;
}
constexpr uint32_t kTemplate = 0x39768775;
// Templates: the fireball's projectile (a lifetime, a level, a sphere collider), a stone without a lifetime; one with a shape
// member that holds one kind of value.
void templates(Game& g) {
    g.res[kTemplate] = {
        {key(30, kTemplate), json::parse(R"({"name": "Projectile_Fireball", "shape": {"$type": "keen::ecs::SphereColliderData", "shape": 0.25},
             "components": [{"$type": "keen::ecs::LifeTime", "lifeTime": 5.0}, {"$type": "keen::ecs::Level", "dataStorage": [7, 9]},
                            {"$type": "keen::ecs::LifeTime", "lifeTime": 1.5},
                            {"$type": "keen::ecs::ColliderResourceComponent", "colliders": [
                                {"dataArray": [{"$type": "keen::ecs::SphereColliderData", "shape": 0.4}]}, {"dataArray": []}]}]})")},
        {key(31, kTemplate), json::parse(R"({"name": "Stone", "shape": null, "components": [{"$type": "keen::ecs::Level", "dataStorage": [1, 1]}]})")}};
}
views::ServiceEnv template_env(Game& g, int* describes = nullptr) {
    auto e = env(g);
    auto plain = e.resource_types;
    e.resource_types = [plain](std::string* why) {
        auto t = plain(why);
        t.emplace_back("keen::ecs::TemplateResource", kTemplate);
        return t;
    };
    auto described = e.describe;
    e.describe = [described, describes](const std::string& type) -> std::optional<TypeDesc> {
        if (describes) ++*describes;
        if (type == "keen::ecs::TemplateResource")
            return root(type, kTemplate, {{"name", leaf(TypeKind::Text)}, {"shape", variant({{"keen::ecs::SphereColliderData", 0x201}})},
                                          {"components", list(variant({{"keen::ecs::ColliderResourceComponent", 0x103}, {"keen::ecs::Health", 0x104},
                                                                       {"keen::ecs::Level", 0x102}, {"keen::ecs::LifeTime", 0x101}, {"keen::other::Health", 0x105}}))}});
        if (type == "keen::ecs::LifeTime") return root(type, 0x101, {{"lifeTime", leaf(TypeKind::Time)}});
        if (type == "keen::ecs::Level") return root(type, 0x102, {{"dataStorage", list(leaf(TypeKind::Int))}});
        if (type == "keen::ecs::ColliderResourceComponent")
            return root(type, 0x103, {{"colliders", list(st({{"dataArray", list(variant({{"keen::ecs::SphereColliderData", 0x201}}))}}))}});
        if (type == "keen::ecs::SphereColliderData") {  // SphereColliderShape {radius}: a struct of one scalar, the walker's leaf
            auto shape = std::make_shared<TypeDesc>(*leaf(TypeKind::Float));
            shape->leaf_member = "radius";
            return root(type, 0x201, {{"shape", shape}});
        }
        if (type == "keen::ecs::Health" || type == "keen::other::Health") return root(type, 0x104, {{"maxHealth", leaf(TypeKind::Int)}});
        return described(type);
    };
    e.member = [&g](const KilnAssetKey& k, const std::string&, const std::string& path, json* out, std::string* why, views::Budget*) {
        ++g.member_calls;
        for (const auto& [kk, doc] : g.res[k.type])
            if (std::memcmp(kk.guid, k.guid, 16) == 0) return path.empty() ? (*out = doc, true) : walk(doc, path, out, why);
        return *why = "no such resource", false;
    };
    e.regmap = [](map::RegMap* rm) {
        std::vector<std::string> errs;
        map::load_common(json::parse(R"({"regmap": 1, "registry": "impacts",
            "entries": {"kind": "resource", "resourceType": "keen::ecs::TemplateResource", "name": "name", "unnamed": "template_%.8s", "key": "templates"},
            "rows": {"lifetime": {"paths": ["LifeTime.lifeTime"], "conv": "time", "read": "now", "backend": "live"},
                     "radius": {"paths": ["ColliderResourceComponent.colliders[0].dataArray[keen::ecs::SphereColliderData#0].shape.radius"], "conv": "float",
                                "read": "now", "backend": "live"}}})"),
                         &rm->registries["impacts"], &errs);
        map::load_common(json::parse(R"({"regmap": 1, "registry": "creatures",
            "entries": {"kind": "resource", "resourceType": "keen::ecs::TemplateResource", "name": "name", "unnamed": "template_%.8s", "key": "templates"},
            "rows": {"level": {"paths": ["Level.dataStorage[0]"], "conv": "int", "read": "now", "backend": "live"}}})"),
                         &rm->registries["creatures"], &errs);
        return true;
    };
    return e;
}

// Codex R4-02: the streaming reads (rbytes::column, elements, kinds) over a fake game's member read as it is now: each element handed
// over one at a time as the game's read makes it (counted in g.handed; the guard charged each element's text, no brackets), the read
// stopping when the service says so; the kinds of a member from its elements' "$type" (g.kind_reads)
void streams(views::ServiceEnv& e, Game& g) {
    const auto member = e.member;
    const auto pick = [](const json& x, const std::string& rest) {
        if (rest == "$type") return x.is_object() && x.contains("$type") ? x["$type"] : json(nullptr);
        const json* cur = &x;
        for (size_t start = 0; cur && !rest.empty();) {
            const size_t dot = rest.find('.', start);
            const std::string seg = rest.substr(start, dot == std::string::npos ? std::string::npos : dot - start);
            cur = cur->is_object() && cur->contains(seg) ? &(*cur)[seg] : nullptr;
            if (dot == std::string::npos) break;
            start = dot + 1;
        }
        return cur ? *cur : json(nullptr);
    };
    const auto hand = [&g](json&& v, const views::Each& each, std::string* why, views::Budget* b) {
        if (b && !b->take(v.dump().size())) return *why = "more than the read may make", false;
        ++g.handed;
        return each(std::move(v)) || (why->clear(), false);
    };
    e.elements = [member, hand](const KilnAssetKey& k, const std::string& type, const std::string& path, const views::Each& each, json* out,
                                bool* listed, std::string* why, views::Budget* b) {
        json whole;
        *listed = false;
        if (!member(k, type, path, &whole, why, nullptr)) return StreamResult::Failed;
        if (!whole.is_array()) return *out = std::move(whole), StreamResult::Ok;
        for (json& x : whole)
            if (!hand(std::move(x), each, why, b)) return StreamResult::Failed;
        return *listed = true, StreamResult::Ok;
    };
    e.column = [member, pick, hand](const KilnAssetKey& k, const std::string& type, const std::string& list, const std::string& rest,
                                    const views::Each& each, std::string* why, views::Budget* b) {
        json whole;
        if (!member(k, type, list, &whole, why, nullptr)) return StreamResult::Failed;
        if (!whole.is_array()) return *why = list + " is not a list", StreamResult::Failed;
        for (const json& x : whole)
            if (!hand(pick(x, rest), each, why, b)) return StreamResult::Failed;
        return StreamResult::Ok;
    };
    e.kinds = [member, &g](const KilnAssetKey& k, const std::string& type, const std::string& path, std::unordered_map<std::string, uint32_t>* held,
                           std::string* why) {
        ++g.kind_reads;
        held->clear();
        json whole;
        if (!member(k, type, path, &whole, why, nullptr)) return false;
        if (whole.is_object()) whole = json::array({whole});  // one variant member: its own kind
        if (!whole.is_array()) return whole.is_null() || (*why = path + " holds no kinds of value", false);
        for (const json& x : whole)
            if (x.is_object() && x.contains("$type") && x["$type"].is_string()) ++(*held)[x["$type"].get<std::string>()];
        return true;
    };
}

bool has(const std::vector<std::string>& v, const std::string& part) {
    for (const auto& s : v)
        if (s.find(part) != std::string::npos) return true;
    return false;
}

// Codex R2-02: one entry's fields share one converter, and with the plan cache full each field's plan is made for the call. Run in
// a child process without ASan's quarantine (main below), where a freed block is handed out again at once as the game's heap does:
// the next field's plan takes the memory of the one before it.
int entry_plans_child() {
    Game h;
    quests(h);
    templates(h);
    views::Service s(template_env(h));
    std::string out, one;
    for (int i = 0; i < 4096; ++i) s.read("template", "game:stone", "nope" + std::to_string(i), &out);  // the plan cache full
    const std::string fb = "game:projectile_fireball";
    CHECK(s.entry("template", fb, &out) == KILN_OK);
    const json j = json::parse(out, nullptr, false);
    for (const char* f : {"shape", "components"})  // two variant fields, one after the other: each as its own read gives it
        CHECK(s.read("template", fb, f, &one) == KILN_OK && j["fields"].contains(f) && j["fields"][f] == json::parse(one, nullptr, false));
    std::printf("registry-view-service-test (entry plans, child): %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
}  // namespace

int main(int argc, char** argv) {
    if (argc > 1 && std::strcmp(argv[1], "--entry-plans") == 0) return entry_plans_child();
    // ---- Codex R2-02: an entry read with the plan cache full gives each variant field as its own read does (the converter kept
    // pointers into each field's plan after it was gone: a later field's plan in its memory read through the earlier one's kinds)
    {
        char self[4096];
        const ssize_t n = readlink("/proc/self/exe", self, sizeof self - 1);
        CHECK(n > 0);
        if (n > 0) {
            self[n] = 0;
            const char* was = std::getenv("ASAN_OPTIONS");
            const std::string cmd = std::string("ASAN_OPTIONS='") + (was ? std::string(was) + ":" : "") +
                                    "quarantine_size_mb=0:thread_local_quarantine_size_kb=0' '" + self + "' --entry-plans";
            CHECK(std::system(cmd.c_str()) == 0);
        }
    }
    // ---- not before the stage
    {
        Game g;
        g.ready = false;
        quests(g);
        views::Service s(env(g));
        std::string out;
        CHECK(s.views(&out) == KILN_ERR_UNAVAILABLE && out.find("not loaded yet") != std::string::npos);
        CHECK(s.read("quest", "game:quest_main", "xpReward", &out) == KILN_ERR_UNAVAILABLE);
        g.ready = true;
        CHECK(s.views(&out) == KILN_OK);  // and it builds once they are
    }
    // ---- dev.32 J1b: a name two kinds of game data derive is refused by every member, naming the views they got, and logged once
    {
        Game g;
        g.story = true;
        quests(g);
        auto e = env(g);
        int exports = 0;
        json exported;
        e.exported = [&](const json& c) { ++exports, exported = c; };
        views::Service s(std::move(e));
        std::string out;
        CHECK(s.views(&out) == KILN_OK && out.find("\"collisions\"") != std::string::npos && out.find("QuestResource") == std::string::npos);
        CHECK(s.fields("itemInfo", &out) == KILN_OK && exports == 1);  // the catalog is handed out once, for the build's file
        CHECK(exported.contains("collisions") && exported.dump().find("QuestResource") == std::string::npos);
        CHECK(s.fields("quest", &out) == KILN_ERR_NOT_FOUND && out.find("more than one kind of game data") != std::string::npos);
        CHECK(s.read("quest", "game:quest_main", "xpReward", &out) == KILN_ERR_NOT_FOUND && out.find("quest_00001111") != std::string::npos);
        CHECK(s.select("quest", "*", &out) == KILN_ERR_NOT_FOUND && s.entry("quest", "game:quest_main", &out) == KILN_ERR_NOT_FOUND);
        CHECK(s.read("quest_00001111", "game:quest_main", "xpReward", &out) == KILN_OK && out == "100");
        CHECK(has(g.log, "more than one kind of game data") && has(g.log, "alias table"));
    }
    // ---- dev.32 J1b: the first call after the stage asks the registry to prepare a deferred base on its worker (once)
    {
        Game g;
        g.ready = false;
        quests(g);
        auto e = env(g);
        int warms = 0;
        e.warm = [&warms] { ++warms; };
        views::Service s(std::move(e));
        std::string out;
        CHECK(s.views(&out) == KILN_ERR_UNAVAILABLE && warms == 0);  // not before the stage
        g.ready = true;
        CHECK(s.fields("quest", &out) == KILN_OK && warms == 1);
        CHECK(s.views(&out) == KILN_OK && s.read("quest", "game:quest_main", "xpReward", &out) == KILN_OK && warms == 1);
    }

    // ---- dev.32 J1d: template components through the template view: kinds by Kiln name, each kind's catalog (derived when first
    // asked, then kept), reads through kinds (a component's field, the k-th of a kind, a kind whole, an element by index, the list,
    // a nested variant, one member holding a kind), refusals per entry, the registry rows that cover them, and Kiln names only
    {
        Game g;
        quests(g);
        templates(g);
        int describes = 0;
        views::Service s(template_env(g, &describes));
        std::string out;
        CHECK(s.views(&out) == KILN_OK);
        {
            const json j = json::parse(out);
            std::string impacts_view, creatures_view;
            for (const auto& v : j["views"]) {
                if (v["name"] == "impacts") impacts_view = v.value("entryView", "");
                if (v["name"] == "creatures") creatures_view = v.value("entryView", "");
            }
            CHECK(impacts_view == "template" && creatures_view == "template");
            CHECK(out.find("\"kinds\"") == std::string::npos);  // the kinds are in the build's catalog file, not in every views_json
        }
        CHECK(s.fields("template", &out) == KILN_OK);
        {
            const json j = json::parse(out);
            json comps;
            for (const auto& f : j["fields"])
                if (f["path"] == "components") comps = f;
            CHECK(comps["type"] == "list" && comps["element"] == "variant" && comps["state"] == "readable");
            CHECK((comps["kinds"] == json::parse(R"(["colliderResourceComponent", "ecsHealth", "level", "lifeTime", "otherHealth"])")));
            CHECK(comps["kindsRefused"].contains("health") && out.find("keen::") == std::string::npos);
        }
        const int before = describes;
        CHECK(s.kind_fields("template", "components[lifeTime]", &out) == KILN_OK);
        {
            const json j = json::parse(out);
            CHECK(j["view"] == "template" && j["field"] == "components" && j["kind"] == "lifeTime" && j["fields"].size() == 1);
            const json& f = j["fields"][0];
            CHECK(f["path"] == "components[lifeTime].lifeTime" && f["type"] == "time" && f["coveredBy"] == "impacts.lifetime" && f["exact"] == true &&
                  f["entry"] == true && f["readOnly"] == false);  // an edit through the view is the impacts registry's
            CHECK(out.find("keen::") == std::string::npos && out.find("LifeTime") == std::string::npos);
        }
        CHECK(s.kind_fields("template", "components[lifeTime]", &out) == KILN_OK && describes == before + 1);  // derived once, then kept
        CHECK(s.kind_fields("template", "components[level]", &out) == KILN_OK);
        {
            const json f = json::parse(out)["fields"][0];
            CHECK(f["path"] == "components[level].dataStorage" && f["readOnly"] == true && f["covers"].size() == 1 &&
                  f["covers"][0]["at"] == "components[level].dataStorage[0]" && f["covers"][0]["by"] == "creatures.level" && f["covers"][0]["writable"] == true);
        }
        CHECK(s.kind_fields("template", "components[colliderResourceComponent].colliders[].dataArray[sphereColliderData]", &out) == KILN_OK);
        CHECK(json::parse(out)["fields"][0]["covers"][0]["at"] == "components[colliderResourceComponent].colliders[0].dataArray[sphereColliderData].shape");
        CHECK(s.kind_fields("template", "components", &out) == KILN_ERR_INVALID_ARGUMENT && out.find("[<kind>]") != std::string::npos);
        CHECK(s.kind_fields("template", "components[lifeTime].lifeTime", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(s.kind_fields("template", "components[nope]", &out) == KILN_ERR_NOT_FOUND && out.find("has no kind nope") != std::string::npos);
        CHECK(s.kind_fields("template", "components[health]", &out) == KILN_ERR_NOT_FOUND && out.find("ecsHealth, otherHealth") != std::string::npos);
        CHECK(s.kind_fields("template", "name[lifeTime]", &out) == KILN_ERR_NOT_FOUND && out.find("holds no kinds") != std::string::npos);
        CHECK(s.kind_fields("items", "components[lifeTime]", &out) == KILN_ERR_NOT_FOUND);

        // reads
        const std::string fb = "game:projectile_fireball";
        CHECK(s.read("template", fb, "components[lifeTime].lifeTime", &out) == KILN_OK && out == "5.0");
        CHECK(s.read("template", fb, "components[lifeTime#1].lifeTime", &out) == KILN_OK && out == "1.5");
        CHECK(s.read("template", fb, "components[level].dataStorage[0]", &out) == KILN_OK && out == "7");
        CHECK(s.read("template", fb, "components[level].dataStorage", &out) == KILN_OK && out == "[7,9]");
        CHECK(s.read("template", fb, "components[lifeTime]", &out) == KILN_OK && json::parse(out) == json::parse(R"({"$kind": "lifeTime", "lifeTime": 5.0})"));
        CHECK(s.read("template", fb, "components[1]", &out) == KILN_OK && json::parse(out) == json::parse(R"({"$kind": "level", "dataStorage": [7, 9]})"));
        CHECK(s.read("template", fb, "components[colliderResourceComponent].colliders[0].dataArray[sphereColliderData].shape", &out) == KILN_OK &&
              out == "0.4");
        CHECK(s.read("template", fb, "shape[sphereColliderData].shape", &out) == KILN_OK && out == "0.25");
        CHECK(s.read("template", fb, "components", &out) == KILN_OK);
        {
            const json a = json::parse(out);
            CHECK(a.size() == 4 && a[0]["$kind"] == "lifeTime" && a[3]["$kind"] == "colliderResourceComponent" &&
                  a[3]["colliders"][0]["dataArray"][0] == json::parse(R"({"$kind": "sphereColliderData", "shape": 0.4})"));
            CHECK(out.find("keen::") == std::string::npos && out.find("$type") == std::string::npos);
        }
        // refusals, per entry, in Kiln words
        CHECK(s.read("template", "game:stone", "components[lifeTime].lifeTime", &out) == KILN_ERR_UNAVAILABLE &&
              out.find("template[game:stone].components[lifeTime].lifeTime: this entry has no value of it") != std::string::npos);
        CHECK(s.read("template", "game:stone", "components[level].dataStorage[0]", &out) == KILN_OK && out == "1");  // the other entry unaffected
        CHECK(s.read("template", "game:stone", "shape[sphereColliderData].shape", &out) == KILN_ERR_UNAVAILABLE);  // holds no shape
        CHECK(s.read("template", fb, "components[lifeTime#2].lifeTime", &out) == KILN_ERR_UNAVAILABLE);  // two, not three
        CHECK(s.read("template", fb, "components[lifeTime#x].lifeTime", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(s.read("template", fb, "components[lifeTime].nope", &out) == KILN_ERR_NOT_FOUND && out.find("has no field components[lifeTime].nope") != std::string::npos);
        CHECK(s.read("template", fb, "components[health].maxHealth", &out) == KILN_ERR_NOT_FOUND && out.find("more than one kind of value") != std::string::npos);
        CHECK(s.read("template", fb, "shape[sphereColliderData#1].shape", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(has(g.log, "template.components[lifeTime].lifeTime refused"));
        // the entry whole: the component list with its kinds
        CHECK(s.entry("template", fb, &out) == KILN_OK);
        {
            const json j = json::parse(out);
            CHECK(j["fields"]["components"].size() == 4 && j["fields"]["shape"]["$kind"] == "sphereColliderData" && j["fields"]["name"] == "Projectile_Fireball");
            CHECK(out.find("keen::") == std::string::npos);
        }
        CHECK(s.entry("template", "game:stone", &out) == KILN_OK && json::parse(out)["fields"]["shape"].is_null());
    }

    Game g;
    quests(g);
    Schema schema = generated_schema();
    RegistrySpec creatures;  // a later lane's registry, from its schema alone
    creatures.name = "creatures";
    FieldSpec hp;
    hp.name = "health.perPlayer", hp.type = FieldType::Float;
    creatures.fields[hp.name] = hp;
    schema.registries["creatures"] = creatures;
    views::Service s(env(g, schema));
    std::string out;

    // ---- the catalog
    CHECK(s.views(&out) == KILN_OK);
    {
        const json j = json::parse(out);
        std::set<std::string> names;
        for (const json& v : j["views"]) names.insert(v["name"].get<std::string>());
        for (const char* n : {"items", "recipes", "loot", "drops", "balance", "creatures", "quest", "itemInfo"}) CHECK(names.count(n));
        CHECK(out.find("keen::") == std::string::npos && out.find("QuestResource") == std::string::npos);
    }
    CHECK(s.fields("quest", &out) == KILN_OK && out.find("\"xpReward\"") != std::string::npos && out.find("\"sideQuest\"") != std::string::npos);
    CHECK(s.fields("itemInfo", &out) == KILN_OK && out.find("\"coveredBy\":\"items.maxStack\"") != std::string::npos);
    CHECK(s.fields("items", &out) == KILN_OK && out.find("\"maxStack\"") != std::string::npos);
    CHECK(s.fields("items", &out) == KILN_OK && out.find("no game code reads it") != std::string::npos);  // a field's mapping on this build
    CHECK(s.fields("creatures", &out) == KILN_OK && out.find("health.perPlayer") != std::string::npos);
    CHECK(s.fields("nope", &out) == KILN_ERR_NOT_FOUND && out.find("no view nope") != std::string::npos);

    // ---- advanced reads
    CHECK(s.read("quest", "game:quest_main", "xpReward", &out) == KILN_OK && out == "100");
    CHECK(s.read("quest", "game:quest_side", "kind", &out) == KILN_OK && out == "\"sideQuest\"");
    // no view entry has the item's GUID (yet): the GUID text stays
    CHECK(s.read("quest", "game:quest_main", "rewardItems", &out) == KILN_OK &&
          json::parse(out, nullptr, false) == json::parse(R"([{"item": "00000000-0000-0000-0000-000000000020", "count": 2}])"));
    // the item exists as an itemInfo entry when its GUID matches one: the id names it
    g.res[kItem].push_back({key(0x20, kItem), json::parse(R"({"debugName": "Rope", "maxStackSize": 10})")});
    CHECK(s.read("quest", "game:quest_main", "rewardItems[0].item", &out) == KILN_OK && out == "\"game:rope\"");
    CHECK(s.read("quest", "game:quest_main", "rewardItems[0].count", &out) == KILN_OK && out == "2");
    CHECK(s.read("itemInfo", "game:wood", "maxStackSize", &out) == KILN_OK && out == "20");
    // refusals per entry, in Kiln words, logged once
    CHECK(s.read("quest", "game:quest_side", "bonus", &out) == KILN_ERR_UNAVAILABLE && out.find("quest[game:quest_side].bonus") != std::string::npos);
    CHECK(s.read("quest", "game:quest_main", "bonus", &out) == KILN_OK && out == "1.5");  // the other entries still read
    CHECK(s.read("quest", "game:quest_odd", "kind", &out) == KILN_ERR_UNAVAILABLE && out.find("no name for") != std::string::npos &&
          out.find("Daily") == std::string::npos);
    CHECK(s.read("quest", "game:quest_main", "events", &out) == KILN_ERR_UNAVAILABLE && out.find("several kinds") != std::string::npos);
    CHECK(s.read("quest", "game:quest_main", "nope", &out) == KILN_ERR_NOT_FOUND && out.find("quest has no field nope") != std::string::npos);
    CHECK(s.read("quest", "game:quest_nope", "xpReward", &out) == KILN_ERR_NOT_FOUND && out.find("no entry game:quest_nope") != std::string::npos);
    CHECK(s.read("quest", "game:quest_main", "rewardItems[5].count", &out) == KILN_ERR_UNAVAILABLE);
    const size_t logged = g.log.size();
    CHECK(has(g.log, "quest.bonus") && has(g.log, "quest.events"));
    s.read("quest", "game:quest_main", "events", &out);
    CHECK(g.log.size() == logged);  // the same refusal is logged once
    for (const auto& l : g.log) CHECK(l.find("keen::") == std::string::npos && l.find("Daily") == std::string::npos);
    // one entry, every field: refusals listed per field, the rest read
    CHECK(s.entry("quest", "game:quest_side", &out) == KILN_OK);
    {
        const json j = json::parse(out);
        CHECK(j["id"] == "game:quest_side" && j["fields"]["xpReward"] == 40 && j["fields"]["kind"] == "sideQuest");
        CHECK(j["refused"].contains("bonus") && j["refused"].contains("events") && !j["fields"].contains("bonus"));
        CHECK(out.find("keen::") == std::string::npos);
    }

    // ---- selectors, a resource added later
    CHECK(s.select("quest", "*", &out) == KILN_OK && json::parse(out) == json::parse(R"(["game:quest_main","game:quest_side","game:quest_odd"])"));
    CHECK(s.select("quest", "game:quest_s*", &out) == KILN_OK && json::parse(out) == json::parse(R"(["game:quest_side"])"));
    CHECK(s.select("quest", "Quest_Odd", &out) == KILN_OK && json::parse(out) == json::parse(R"(["game:quest_odd"])"));
    g.res[kQuest].push_back({key(4, kQuest), json::parse(R"({"debugName": "Quest_New", "xpReward": 1, "kind": "Main", "rewardItems": [], "events": []})")});
    CHECK(s.select("quest", "*", &out) == KILN_OK && json::parse(out).size() == 4);
    CHECK(s.read("quest", "game:quest_new", "xpReward", &out) == KILN_OK && out == "1");
    const int calls = g.member_calls;
    s.read("quest", "game:quest_new", "xpReward", &out);
    CHECK(g.member_calls == calls + 1);  // names are not read again while the count holds

    // ---- stable views read through the registry
    g.registry["items|game:wood|maxStack"] = "500";
    CHECK(s.read("items", "game:wood", "maxStack", &out) == KILN_OK && out == "500");
    CHECK(s.read("items", "game:wood", "fuel.burnTime", &out) == KILN_ERR_UNAVAILABLE && out.find("no game code reads it") != std::string::npos);
    CHECK(s.read("items", "game:wood", "nope", &out) == KILN_ERR_NOT_FOUND && out.find("items has no field nope") != std::string::npos);
    CHECK(s.select("items", "*", &out) == KILN_OK && json::parse(out).size() == 2);
    CHECK(s.entry("items", "game:wood", &out) == KILN_OK && json::parse(out)["fields"]["maxStack"] == 500);
    // the old debug-name form selects a registry's entry too (D3: "Material_T1_Wood_Logs" names game:material_t1_wood_logs), as
    // it does an advanced view's
    g.selectors.clear();
    CHECK(s.select("items", "Wood", &out) == KILN_OK && !g.selectors.empty() && g.selectors.back() == "\"game:wood\"");
    CHECK(s.select("items", "Material_*", &out) == KILN_OK && g.selectors.back() == "\"game:material_*\"");
    CHECK(s.select("items", "game:wood", &out) == KILN_OK && g.selectors.back() == "\"game:wood\"");
    CHECK(s.select("items", "*", &out) == KILN_OK && g.selectors.back() == "\"*\"");

    // ---- one call resolves each other view's ids from one listing, not one listing per id
    {
        Game h;
        quests(h);
        h.res[kQuest][0].second["rewardItems"] = json::parse(R"([{"item": "00000000-0000-0000-0000-00000000000a", "count": 1},
            {"item": "00000000-0000-0000-0000-00000000000b", "count": 2}, {"item": "00000000-0000-0000-0000-00000000000a", "count": 3}])");
        views::Service t(env(h));
        CHECK(t.entry("quest", "game:quest_main", &out) == KILN_OK);  // lists both views once
        h.list_calls.clear();
        CHECK(t.entry("quest", "game:quest_main", &out) == KILN_OK &&
              json::parse(out)["fields"]["rewardItems"][1]["item"] == "game:stone");
        CHECK(h.list_calls[kItem] <= 1 && h.list_calls[kQuest] <= 1);
    }

    // ---- INT3: a view's keys are listed once per generation while its type's count stays (each read listed and compared every
    // key: the world index read ~110k times over 12,269 templates); a new generation or another count lists them again
    {
        Game h;
        quests(h);
        uint64_t gen = 1;
        auto e = env(h);
        e.generation = [&gen] { return gen; };
        e.count = [&h](uint32_t type) { return h.res[type].size(); };
        views::Service t(std::move(e));
        CHECK(t.read("quest", "game:quest_main", "xpReward", &out) == KILN_OK);
        h.list_calls.clear();
        for (int i = 0; i < 50; ++i) t.read("quest", "game:quest_main", "xpReward", &out);
        CHECK(h.list_calls[kQuest] == 0);
        gen = 2;
        CHECK(t.read("quest", "game:quest_main", "xpReward", &out) == KILN_OK && h.list_calls[kQuest] == 1);
        h.res[kQuest].pop_back();  // a resource of the type goes within the generation: its count moves
        CHECK(t.select("quest", "*", &out) == KILN_OK && json::parse(out).size() == 2 && h.list_calls[kQuest] == 2);
    }

    // ---- an entry's listing stays whole while a call uses it, whatever another listing finds meanwhile (a resource of its type
    // gone between two listings: no read past the end, the call ends with what it started on)
    {
        Game h;
        quests(h);
        h.describe_next = true;  // quests name another quest ("next")
        h.res[kQuest][2].second["next"] = "00000000-0000-0000-0000-000000000001";
        views::Service t(env(h));
        CHECK(t.select("quest", "*", &out) == KILN_OK);
        // the second listing of quests from here (the first is entry()'s own; the second, while it resolves game:quest_odd's
        // "next", would find quest 3 gone) and every later one
        int n = 0;
        h.on_list = [&h, &n](uint32_t type) {
            if (type == kQuest && ++n == 2) h.res[kQuest].pop_back();
        };
        CHECK(t.entry("quest", "game:quest_odd", &out) == KILN_OK && json::parse(out)["fields"]["next"] == "game:quest_main");
        CHECK(t.select("quest", "*", &out) == KILN_OK && json::parse(out).size() == 2);  // the next call sees the new listing
    }

    // ---- a long listing of one view (thousands of entries) never holds back another thread's calls: other views, the
    // registries, the catalog
    {
        Game h;
        quests(h);
        std::promise<void> release;
        std::shared_future<void> gate = release.get_future().share();
        std::atomic<bool> listing{false};
        h.on_member = [&](uint32_t type, const std::string& path) {
            if (type == kQuest && path == "debugName") listing = true, gate.wait();
        };
        h.registry["items|game:wood|maxStack"] = "500";
        views::Service t(env(h));
        CHECK(t.views(&out) == KILN_OK);  // the catalog first
        std::thread lister([&] {
            std::string o;
            t.select("quest", "*", &o);
        });
        for (int i = 0; i < 2000 && !listing; ++i) std::this_thread::sleep_for(std::chrono::milliseconds(1));
        CHECK(listing.load());
        auto other = std::async(std::launch::async, [&] {
            std::string o;
            return t.read("items", "game:wood", "maxStack", &o) == KILN_OK && t.read("itemInfo", "game:wood", "maxStackSize", &o) == KILN_OK &&
                   t.fields("quest", &o) == KILN_OK && t.views(&o) == KILN_OK;
        });
        const bool done = other.wait_for(std::chrono::seconds(3)) == std::future_status::ready;
        CHECK(done);
        h.on_member = nullptr;
        release.set_value();
        lister.join();
        CHECK(other.get());
    }

    // ---- review of J1b: the build's catalog file (views_check.py's input) follows the catalog: a Kiln update on the same game build
    // (a new registry, the alias table) writes it again, and a file a start left cut is replaced, never kept for good; the same
    // text is not written again; a temporary file is renamed over it (nothing else left in the folder)
    {
        namespace fs = std::filesystem;
        const fs::path dir = fs::temp_directory_path() / ("kiln-views-file-" + std::to_string(::getpid()));
        std::error_code ec;
        fs::remove_all(dir, ec);
        const fs::path file = dir / "content" / "registry" / "views-server-abc.json";
        const auto text_of = [&] {
            std::ifstream f(file, std::ios::binary);
            return std::string((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        };
        const std::string older = R"({"format":1,"views":[{"name":"quest","tier":"advanced","type":"00001111"}]})";
        const std::string newer = R"({"format":1,"views":[{"name":"quest","tier":"advanced","type":"00001111"},{"name":"stations","tier":"stable"}]})";
        CHECK(views::write_catalog_file(file, older) && text_of() == older);  // a first start of the build
        CHECK(views::write_catalog_file(file, newer) && text_of() == newer);  // a Kiln update: the catalog differs
        { std::ofstream cut(file, std::ios::binary | std::ios::trunc); cut << newer.substr(0, 20); }
        CHECK(views::write_catalog_file(file, newer) && text_of() == newer);  // a cut file is replaced
        const auto past = fs::last_write_time(file) - std::chrono::hours(24);
        fs::last_write_time(file, past);
        CHECK(views::write_catalog_file(file, newer) && fs::last_write_time(file) == past);  // the same text: not written again
        size_t files = 0;
        for (const auto& e : fs::directory_iterator(file.parent_path())) files += e.is_regular_file();
        CHECK(files == 1);
        fs::remove_all(dir, ec);
    }

    // ---- review of J1d (G3b): a resource in several parts (the world scene: one GUID, its chunks as parts, the last part the global
    // chunk) lists one entry per part, each reading its own part: part 0 keeps the resource's id, part k is "<id>.p<k>"; a name
    // selects part 0, a reference by GUID names part 0; the catalog file says how many parts the view's resources have
    {
        Game h;
        quests(h);
        static constexpr uint32_t kChunk = 0x4444;
        const auto part = [](uint8_t n, uint32_t p) {
            KilnAssetKey k = key(n, kChunk);
            k.part = p;
            return k;
        };
        h.res[kChunk] = {{part(0x40, 0), json::parse(R"({"debugName": "Scene_World", "markers": 1})")},
                         {part(0x40, 1), json::parse(R"({"debugName": "Scene_World", "markers": 2})")},
                         {part(0x40, 2), json::parse(R"({"debugName": "Scene_World", "markers": 70})")},
                         {part(0x41, 0), json::parse(R"({"debugName": "Scene_Dungeon", "markers": 5})")}};
        // the quests' rewards name the scene by its GUID
        h.res[kQuest][0].second["rewardItems"][0]["item"] = guid(0x40);
        auto e = env(h);
        auto plain = e.resource_types;
        e.resource_types = [plain](std::string* why) {
            auto t = plain(why);
            t.emplace_back("keen::SceneEntityChunkResource", kChunk);
            return t;
        };
        auto described = e.describe;
        e.describe = [described](const std::string& type) -> std::optional<TypeDesc> {
            if (type == "keen::SceneEntityChunkResource") return root(type, kChunk, {{"debugName", leaf(TypeKind::Text)}, {"markers", leaf(TypeKind::Int)}});
            if (type == "keen::QuestResource")  // its reward names a scene here
                return root(type, kQuest, {{"debugName", leaf(TypeKind::Text)}, {"rewardItems", list(st({{"item", ref("keen::SceneEntityChunkResource")}}))}});
            return described(type);
        };
        e.member = [&h](const KilnAssetKey& k, const std::string&, const std::string& path, json* out, std::string* why, views::Budget*) {
            for (const auto& [kk, doc] : h.res[k.type])
                if (std::memcmp(kk.guid, k.guid, 16) == 0 && kk.part == k.part) return path.empty() ? (*out = doc, true) : walk(doc, path, out, why);
            return *why = "no such resource", false;
        };
        e.parts = [&h](uint32_t type) {
            uint32_t n = 0;
            for (const auto& [k, _] : h.res[type]) n = std::max(n, k.part + 1);
            return n;
        };
        json file;
        e.exported = [&file](const json& catalog) { file = catalog; };
        views::Service p(std::move(e));
        std::string text;
        CHECK(p.select("sceneEntityChunk", "*", &text) == KILN_OK &&
              json::parse(text, nullptr, false) == json::parse(R"(["game:scene_world","game:scene_world.p1","game:scene_world.p2","game:scene_dungeon"])"));
        CHECK(p.read("sceneEntityChunk", "game:scene_world", "markers", &text) == KILN_OK && text == "1");
        CHECK(p.read("sceneEntityChunk", "game:scene_world.p2", "markers", &text) == KILN_OK && text == "70");  // the part's own data
        CHECK(p.read("sceneEntityChunk", "game:scene_world.p1", "markers", &text) == KILN_OK && text == "2");
        CHECK(p.read("sceneEntityChunk", "game:scene_world.p3", "markers", &text) == KILN_ERR_NOT_FOUND);
        CHECK(p.select("sceneEntityChunk", "Scene_World", &text) == KILN_OK && json::parse(text, nullptr, false) == json::parse(R"(["game:scene_world"])"));
        CHECK(p.select("sceneEntityChunk", "game:scene_world.p*", &text) == KILN_OK && json::parse(text, nullptr, false).size() == 2);
        CHECK(p.entry("sceneEntityChunk", "game:scene_world.p2", &text) == KILN_OK && json::parse(text, nullptr, false)["fields"]["markers"] == 70);
        CHECK(p.read("quest", "game:quest_main", "rewardItems[0].item", &text) == KILN_OK && text == "\"game:scene_world\"");
        // review of J1d (G3b): a GUID selects every part of its resource, part 0 (the resource's id) first
        CHECK(p.select("sceneEntityChunk", "guid:" + guid(0x40), &text) == KILN_OK &&
              json::parse(text, nullptr, false) == json::parse(R"(["game:scene_world","game:scene_world.p1","game:scene_world.p2"])"));
        CHECK(p.views(&text) == KILN_OK);
        {
            const json j = json::parse(text, nullptr, false);
            bool counted = false;
            for (const json& v : j["views"])
                if (v["name"] == "sceneEntityChunk") counted = v.value("entries", 0) == 4 && !v.contains("parts");  // served as before
            CHECK(counted);
            bool parts = false, single = true;
            for (const json& v : file["views"]) {
                if (v["name"] == "sceneEntityChunk") parts = v.value("parts", 0) == 3;
                if (v["name"] == "quest") single = !v.contains("parts");
            }
            CHECK(parts && single);
        }
    }

    // ---- review of J1d: a GUID's text in the views is the game's (kc::guid_text: the first three groups are numbers stored
    // little-endian, as the game's members, the registries, the build record and .NET's Guid.ToString() write it), not the key's
    // bytes in order: an unnamed entry's id and a clash suffix take that text's hex (the registries' rule), an id field that names an
    // entry by its GUID resolves to it, and an id field naming nothing gives that text. (The fixtures above have GUIDs whose two
    // texts are the same.)
    {
        Game h;
        quests(h);
        const auto at = [](const uint8_t (&b)[16], uint32_t type) {
            KilnAssetKey k{};
            std::memcpy(k.guid, b, 16);
            k.type = type;
            return k;
        };
        // 023b8911-d151-4d56-887b-40c0f09da660 and a1b2c3d4-0000-4000-8000-000000000001, in the game's byte order
        const uint8_t unnamed[16] = {0x11, 0x89, 0x3b, 0x02, 0x51, 0xd1, 0x56, 0x4d, 0x88, 0x7b, 0x40, 0xc0, 0xf0, 0x9d, 0xa6, 0x60};
        const uint8_t wood2[16] = {0xd4, 0xc3, 0xb2, 0xa1, 0x00, 0x00, 0x00, 0x40, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01};
        h.res[kItem].push_back({at(unnamed, kItem), json::parse(R"({"debugName": "", "maxStackSize": 3})")});
        h.res[kItem].push_back({at(wood2, kItem), json::parse(R"({"debugName": "Wood", "maxStackSize": 4})")});  // a second Wood
        h.res[kQuest][0].second["rewardItems"] = json::parse(R"([{"item": "023b8911-d151-4d56-887b-40c0f09da660", "count": 1},
                                                                {"item": "11111111-2222-4333-8444-555555555555", "count": 1}])");
        views::Service p(env(h));
        std::string text;
        CHECK(p.select("itemInfo", "*", &text) == KILN_OK &&
              json::parse(text, nullptr, false) == json::parse(R"(["game:wood","game:stone","game:iteminfo_023b8911","game:wood~a1b2c3d4"])"));
        CHECK(p.read("quest", "game:quest_main", "rewardItems[0].item", &text) == KILN_OK && text == "\"game:iteminfo_023b8911\"");
        CHECK(p.read("quest", "game:quest_main", "rewardItems[1].item", &text) == KILN_OK && text == "\"11111111-2222-4333-8444-555555555555\"");
        CHECK(p.read("itemInfo", "game:wood~a1b2c3d4", "maxStackSize", &text) == KILN_OK && text == "4");
        // review of J1d (G3b): "guid:<GUID>" selects the entry of the resource with that GUID, the Kiln id of a GUID a live API
        // gave (Spawn's Template, Guid.ToString(); any case, braces too); a GUID no entry has selects none; anything else after
        // "guid:" is refused, and so is a registry's view (its ids are the registry's: its entry view or the registry has them)
        CHECK(p.select("itemInfo", "guid:023b8911-d151-4d56-887b-40c0f09da660", &text) == KILN_OK &&
              json::parse(text, nullptr, false) == json::parse(R"(["game:iteminfo_023b8911"])"));
        CHECK(p.select("itemInfo", "guid:{A1B2C3D4-0000-4000-8000-000000000001}", &text) == KILN_OK &&
              json::parse(text, nullptr, false) == json::parse(R"(["game:wood~a1b2c3d4"])"));
        CHECK(p.select("itemInfo", "guid:11111111-2222-4333-8444-555555555555", &text) == KILN_OK && json::parse(text, nullptr, false) == json::array());
        CHECK(p.select("itemInfo", "guid:023b8911", &text) == KILN_ERR_INVALID_ARGUMENT && text.find("guid:<GUID>") != std::string::npos);
        CHECK(p.select("items", "guid:023b8911-d151-4d56-887b-40c0f09da660", &text) == KILN_ERR_INVALID_ARGUMENT);
    }

    // ---- review of J1d: one id table: the template view's listing takes the build record's pins of Kiln's template table (the ids
    // impacts, creatures and storage give), not the alias table's
    {
        Game h;
        quests(h);
        templates(h);
        auto e = template_env(h);
        auto plain = e.regmap;
        e.regmap = [plain](map::RegMap* rm) {
            if (!plain(rm)) return false;
            rm->build.aliases.pinned["templates|" + guid(31)] = "game:stone_kept";  // a template renamed by a game update
            return true;
        };
        e.aliases = [](views::Aliases* a, std::vector<std::string>*) {
            a->ids.pinned["template|" + guid(30)] = "game:fireball_elsewhere";  // never used: the record's table names templates
            return true;
        };
        views::Service p(std::move(e));
        std::string text;
        CHECK(p.select("template", "*", &text) == KILN_OK &&
              json::parse(text, nullptr, false) == json::parse(R"(["game:projectile_fireball","game:stone_kept"])"));
        CHECK(has(h.log, "is not used"));
    }

    // ---- review of J1d: the catalog is built on Kiln's worker at the end of a start with a view reader (Service::warm; the stage
    // asks through Env::warm_views): a first call from another thread afterwards (the tick: an edit through a view runs in
    // Registries.Change) builds nothing, and a call that races the warm waits for it instead of building the catalog twice
    {
        Game h;
        quests(h);
        templates(h);
        auto e = template_env(h);
        std::mutex mu;
        std::vector<std::thread::id> describers;
        std::promise<void> entered, release;
        std::shared_future<void> go = release.get_future().share();
        bool first = true;
        auto described = e.describe;
        e.describe = [&, described](const std::string& type) {
            bool wait = false;
            {
                std::lock_guard l(mu);
                describers.push_back(std::this_thread::get_id());
                if (first) first = false, wait = true;
            }
            if (wait) entered.set_value(), go.wait();
            return described(type);
        };
        views::Service p(std::move(e));
        std::thread::id warmer;
        std::thread worker([&] { warmer = std::this_thread::get_id(); p.warm(); });
        auto building = entered.get_future();
        building.wait_for(std::chrono::seconds(5));  // the warm is building the catalog (a build that never starts: the tick builds it)
        KilnResult raced = KILN_ERR_UNAVAILABLE;
        std::string raced_out;
        std::thread tick([&] { raced = p.fields("template", &raced_out); });
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
        release.set_value();
        worker.join();
        tick.join();
        size_t built = 0;
        bool on_worker = true;
        {
            std::lock_guard l(mu);
            built = describers.size();
            for (const auto& id : describers) on_worker = on_worker && id == warmer;
        }
        CHECK(raced == KILN_OK && raced_out.find("\"components\"") != std::string::npos);  // the racing call waited and answered
        CHECK(built > 0 && on_worker);                                                       // built once, on the worker
        std::string out;
        CHECK(p.views(&out) == KILN_OK && p.fields("template", &out) == KILN_OK);
        {
            std::lock_guard l(mu);
            CHECK(describers.size() == built);  // later calls build nothing on their thread
        }
    }

    // ---- review of J1d: an id field inside a kind of value (a component naming an item, a creature's favorite bait naming a
    // template) names the other view's entry, as the view's own id fields do: a kind's catalog resolves its rows' references like the
    // catalog's (none was: such a field read as the GUID text and its row named no "ref")
    {
        Game h;
        quests(h);
        static constexpr uint32_t kDen = 0x5555;
        h.res[kDen] = {{key(50, kDen), json::parse(R"({"name": "Wolf", "components": [{"$type": "keen::ecs::Bait", "food": "00000000-0000-0000-0000-00000000000a"}]})")}};
        auto e = env(h);
        auto plain = e.resource_types;
        e.resource_types = [plain](std::string* why) {
            auto t = plain(why);
            t.emplace_back("keen::DenResource", kDen);
            return t;
        };
        auto described = e.describe;
        e.describe = [described](const std::string& type) -> std::optional<TypeDesc> {
            if (type == "keen::DenResource") return root(type, kDen, {{"name", leaf(TypeKind::Text)}, {"components", list(variant({{"keen::ecs::Bait", 0x501}}))}});
            if (type == "keen::ecs::Bait") return root(type, 0x501, {{"food", ref("keen::ItemInfo")}});
            return described(type);
        };
        e.member = [&h](const KilnAssetKey& k, const std::string&, const std::string& path, json* out, std::string* why, views::Budget*) {
            for (const auto& [kk, doc] : h.res[k.type])
                if (std::memcmp(kk.guid, k.guid, 16) == 0) return path.empty() ? (*out = doc, true) : walk(doc, path, out, why);
            return *why = "no such resource", false;
        };
        views::Service p(std::move(e));
        std::string text;
        CHECK(p.kind_fields("den", "components[bait]", &text) == KILN_OK && json::parse(text, nullptr, false)["fields"][0].value("ref", "") == "itemInfo");
        CHECK(p.read("den", "game:wolf", "components[bait].food", &text) == KILN_OK && text == "\"game:wood\"");
        CHECK(p.read("den", "game:wolf", "components[bait]", &text) == KILN_OK && json::parse(text, nullptr, false).value("food", "") == "game:wood");
    }

    // ---- fix-views-perf: a column, "[]" with no index: one member of every element of one list, in the list's order, each value as
    // the list read whole gives it (INT3b: the world index read every chunk's entities whole for their template indices); a list of
    // kinds of value gives each element's kind ("components[].$kind": one look at a template's components where the index probed
    // seven kinds one read each); a path of one shape with other indices reads its own element (its plan kept by the shape)
    {
        Game h;
        quests(h);
        h.res[kQuest][0].second["rewardItems"] = json::parse(R"([{"item": "00000000-0000-0000-0000-00000000000a", "count": 1},
            {"item": "00000000-0000-0000-0000-00000000000b", "count": 2}, {"item": "00000000-0000-0000-0000-000000000099", "count": 3}])");
        templates(h);
        views::Service t(template_env(h));
        std::string out;
        CHECK(t.read("quest", "game:quest_main", "rewardItems[].count", &out) == KILN_OK && out == "[1,2,3]");
        CHECK(t.read("quest", "game:quest_main", "rewardItems[].item", &out) == KILN_OK &&
              json::parse(out) == json::parse(R"(["game:wood", "game:stone", "00000000-0000-0000-0000-000000000099"])"));  // ids as the list's
        CHECK(t.read("quest", "game:quest_side", "rewardItems[].count", &out) == KILN_OK && out == "[]");                 // an empty list
        CHECK(t.read("quest", "game:quest_main", "rewardItems[]", &out) == KILN_OK && json::parse(out).size() == 3);     // every element whole
        CHECK(t.read("quest", "game:quest_main", "rewardItems", &out) == KILN_OK);
        const json whole = json::parse(out);
        for (int k = 0; k < 3; ++k) {
            CHECK(t.read("quest", "game:quest_main", "rewardItems[" + std::to_string(k) + "].count", &out) == KILN_OK && json::parse(out) == whole[k]["count"]);
            CHECK(t.read("quest", "game:quest_main", "rewardItems[" + std::to_string(k) + "].item", &out) == KILN_OK && json::parse(out) == whole[k]["item"]);
        }
        CHECK(t.read("quest", "game:quest_main", "rewardItems[3].count", &out) == KILN_ERR_UNAVAILABLE && out.find("quest[game:quest_main]") != std::string::npos);
        const std::string fb = "game:projectile_fireball";
        CHECK(t.read("template", fb, "components[].$kind", &out) == KILN_OK &&
              json::parse(out) == json::parse(R"(["lifeTime", "level", "lifeTime", "colliderResourceComponent"])"));
        CHECK(t.read("template", "game:stone", "components[].$kind", &out) == KILN_OK && out == "[\"level\"]");
        CHECK(t.read("template", fb, "components[colliderResourceComponent].colliders[].dataArray", &out) == KILN_OK &&
              json::parse(out) == json::parse(R"([[{"$kind": "sphereColliderData", "shape": 0.4}], []])"));
        // refusals, in Kiln words: [] twice, a member of a list of kinds, below the [] an index, a field the elements lack, not a list
        CHECK(t.read("quest", "game:quest_main", "rewardItems[][]", &out) == KILN_ERR_INVALID_ARGUMENT && out.find("[] once") != std::string::npos);
        CHECK(t.read("template", fb, "components[].lifeTime", &out) == KILN_ERR_INVALID_ARGUMENT && out.find("components[].$kind") != std::string::npos);
        CHECK(t.read("template", fb, "components[colliderResourceComponent].colliders[].dataArray[0]", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(t.read("quest", "game:quest_main", "rewardItems[].nope", &out) == KILN_ERR_NOT_FOUND);
        CHECK(t.read("quest", "game:quest_main", "xpReward[].x", &out) == KILN_ERR_INVALID_ARGUMENT && out.find("is not a list") != std::string::npos);
        CHECK(out.find("keen::") == std::string::npos);
        // a kind the build has no Kiln name for, in one entry: that entry's kinds refused, the other's read
        h.res[kTemplate][1].second["components"].push_back(json::parse(R"({"$type": "keen::ecs::Unknown"})"));
        CHECK(t.read("template", "game:stone", "components[].$kind", &out) == KILN_ERR_UNAVAILABLE && out.find("template[game:stone]") != std::string::npos);
        CHECK(t.read("template", fb, "components[].$kind", &out) == KILN_OK);
    }

    // ---- fix-views-perf: a long answer is made once: the retry the header asks for (cap >= *out_len + 1) on the same thread copies the
    // answer the first call made (each answer bigger than a caller's first buffer was made twice: a chunk's lists, a batch of reads)
    {
        Game h;
        quests(h);
        views::Service t(env(h));
        const KilnRegistryViewApi* api = views::view_table(&t);
        const auto S = [](const char* s) { return KilnStr{s, std::strlen(s)}; };
        char small[4], big[256];
        size_t len = 0;
        h.member_calls = 0;
        CHECK(api->read(S("quest"), S("game:quest_main"), S("kind"), small, sizeof small, &len) == KILN_ERR_BUFFER_TOO_SMALL && len == 6);
        const int made = h.member_calls;
        CHECK(made > 0);
        CHECK(api->read(S("quest"), S("game:quest_main"), S("kind"), big, sizeof big, &len) == KILN_OK && std::string(big) == "\"main\"");
        CHECK(h.member_calls == made);  // copied, not read again
        CHECK(api->read(S("quest"), S("game:quest_main"), S("kind"), big, sizeof big, &len) == KILN_OK && h.member_calls > made);  // a new call reads
        // another call between the two forgets the kept answer; a refusal is never kept
        CHECK(api->read(S("quest"), S("game:quest_main"), S("kind"), small, sizeof small, &len) == KILN_ERR_BUFFER_TOO_SMALL);
        CHECK(api->select(S("quest"), S("*"), big, sizeof big, &len) == KILN_OK);
        const int again = h.member_calls;
        CHECK(api->read(S("quest"), S("game:quest_main"), S("kind"), big, sizeof big, &len) == KILN_OK && h.member_calls > again);
        CHECK(api->read(S("quest"), S("game:quest_nope"), S("kind"), small, sizeof small, &len) == KILN_ERR_NOT_FOUND);
        // only a retry within 2 s is served the kept answer: a caller back later reads the game's values again
        CHECK(api->read(S("quest"), S("game:quest_main"), S("kind"), small, sizeof small, &len) == KILN_ERR_BUFFER_TOO_SMALL);
        std::this_thread::sleep_for(std::chrono::milliseconds(2100));
        const int late = h.member_calls;
        CHECK(api->read(S("quest"), S("game:quest_main"), S("kind"), big, sizeof big, &len) == KILN_OK && h.member_calls > late);
#ifndef NO_READ_MANY
        CHECK(api->header.size == 64 && api->read_many_json != nullptr);
        const char* req = R"({"ids": "*", "fields": ["xpReward", "kind"]})";
        CHECK(api->read_many_json(S("quest"), S(req), small, sizeof small, &len) == KILN_ERR_BUFFER_TOO_SMALL);
        std::vector<char> all(len + 1);
        const int asked = h.member_calls;
        CHECK(api->read_many_json(S("quest"), S(req), all.data(), all.size(), &len) == KILN_OK && h.member_calls == asked);
        CHECK(json::parse(std::string(all.data(), len))["entries"].size() == 3);
#endif
    }

    // ---- Codex R2-04: a kept answer serves only a retry it fits (one still too short makes the answer again: every short retry
    // kept the first answer again with a new time, so its 2 s never ended), of the same game data (an edit, a world started or
    // stopped since it was made: made again), while the views are ready
    {
        Game h;
        quests(h);
        uint64_t content = 1, world = 1;
        auto e = env(h);
        e.revision = [&](uint64_t* c, uint64_t* w, uint64_t* l) { *c = content, *w = world, *l = 1; };
        views::Service t(std::move(e));
        const KilnRegistryViewApi* api = views::view_table(&t);
        const auto S = [](const char* s) { return KilnStr{s, std::strlen(s)}; };
        char small[4], shorter[6], big[64];
        size_t len = 0;
        const auto kind = [&](char* b, size_t cap) { return api->read(S("quest"), S("game:quest_main"), S("kind"), b, cap, &len); };
        const auto set = [&](const char* k) { h.res[kQuest][0].second["kind"] = k; };
        CHECK(kind(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL && len == 6);  // "main", kept
        set("Side_Quest");  // a change nothing stamps
        CHECK(kind(shorter, sizeof shorter) == KILN_ERR_BUFFER_TOO_SMALL && len == 11);  // still too short: made again
        CHECK(kind(big, sizeof big) == KILN_OK && std::string(big) == "\"sideQuest\"");
        CHECK(kind(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL);
        set("Main"), ++content;  // an edit between the short read and the retry
        CHECK(kind(big, sizeof big) == KILN_OK && std::string(big) == "\"main\"");
        CHECK(kind(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL);
        set("Side_Quest"), ++world;  // a world started or stopped
        CHECK(kind(big, sizeof big) == KILN_OK && std::string(big) == "\"sideQuest\"");
        CHECK(kind(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL);
        h.ready = false;  // the views closed meanwhile: refused, not the kept answer
        CHECK(kind(big, sizeof big) == KILN_ERR_UNAVAILABLE);
        h.ready = true;
        CHECK(kind(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL);
        const int calls = h.member_calls;
        CHECK(kind(big, sizeof big) == KILN_OK && std::string(big) == "\"sideQuest\"" && h.member_calls == calls);  // nothing moved: copied
    }

    // ---- Codex R3-04: a kept answer serves no retry once a change has landed in the game's data, before the report that names it
    // is published: a prepared Registry.Reauthor turn writes its bytes and moves the live epoch, and owes registry.json (the report
    // number) to a later job, so the retry copied the answer made before it. The report number still moves a stable view's.
    {
        Game h;
        quests(h);
        h.registry["items|game:wood|maxStack"] = "500";
        uint64_t content = 7, world = 1, live = 40;
        auto e = env(h);
        e.revision = [&](uint64_t* c, uint64_t* w, uint64_t* l) { *c = content, *w = world, *l = live; };
        views::Service t(std::move(e));
        const KilnRegistryViewApi* api = views::view_table(&t);
        const auto S = [](const char* s) { return KilnStr{s, std::strlen(s)}; };
        char small[4], big[256];
        size_t len = 0;
        std::string fresh;
        const auto kind = [&](char* b, size_t cap) { return api->read(S("quest"), S("game:quest_main"), S("kind"), b, cap, &len); };
        CHECK(kind(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL && len == 6);  // "main", kept
        h.res[kQuest][0].second["kind"] = "Side_Quest", ++live;  // the turn installed: its bytes written, the epoch moved, no report yet
        CHECK(kind(big, sizeof big) == KILN_OK && t.read("quest", "game:quest_main", "kind", &fresh) == KILN_OK && std::string(big) == fresh &&
              fresh == "\"sideQuest\"");  // the sufficient retry is a fresh read
        // a batch the same way
        const char* req = R"({"ids": ["game:quest_main"], "fields": ["kind", "xpReward"]})";
        CHECK(api->read_many_json(S("quest"), S(req), small, sizeof small, &len) == KILN_ERR_BUFFER_TOO_SMALL);
        h.res[kQuest][0].second["xpReward"] = 250, ++live;
        CHECK(api->read_many_json(S("quest"), S(req), big, sizeof big, &len) == KILN_OK && t.read_many("quest", req, &fresh) == KILN_OK &&
              std::string(big, len) == fresh && json::parse(fresh)["entries"][0]["values"] == json::parse(R"(["sideQuest", 250])"));
        // nothing moved: the kept answer is copied, not made again
        CHECK(kind(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL);
        const int calls = h.member_calls;
        CHECK(kind(big, sizeof big) == KILN_OK && h.member_calls == calls);
        // a stable view keeps the report number: its value follows the published report, the live epoch unchanged
        const auto stack = [&](char* b, size_t cap) { return api->read(S("items"), S("game:wood"), S("maxStack"), b, cap, &len); };
        char two[2];
        CHECK(stack(two, sizeof two) == KILN_ERR_BUFFER_TOO_SMALL && len == 3);
        h.registry["items|game:wood|maxStack"] = "750", ++content;  // the report published
        CHECK(stack(big, sizeof big) == KILN_OK && std::string(big) == "750");
    }

#ifndef NO_READ_MANY
    // ---- fix-views-perf: many fields of many entries in one call (read_many_json): each value and each refusal as read gives it,
    // the entries asked by id, by guid: or by a selector, a missing one named, a field no entry reads named once, the stable views too
    {
        Game h;
        quests(h);
        h.registry["items|game:wood|maxStack"] = "500";
        views::Service t(env(h));
        std::string out, one;
        const std::vector<std::string> fields{"xpReward", "kind", "bonus", "rewardItems[].count", "nope"};
        CHECK(t.read_many("quest", json{{"ids", "*"}, {"fields", fields}}.dump(), &out) == KILN_OK);
        json a = json::parse(out);
        CHECK(a["view"] == "quest" && a["fields"] == json(fields) && a["entries"].size() == 3);
        CHECK(a["refused"].size() == 1 && a["refused"]["4"].get<std::string>().find("no field nope") != std::string::npos);  // named once
        for (const json& e : a["entries"]) {
            CHECK(e["guid"].get<std::string>().size() == 36 && e["values"].size() == fields.size());
            const std::string id = e["id"];
            for (size_t k = 0; k + 1 < fields.size(); ++k) {
                const KilnResult rc = t.read("quest", id, fields[k], &one);
                const auto refused = e.value("refused", std::vector<size_t>{});
                const bool said = std::find(refused.begin(), refused.end(), k) != refused.end();
                CHECK((rc == KILN_OK) != said);
                if (rc == KILN_OK) CHECK(json::parse(one) == e["values"][k]);
                if (rc != KILN_OK) CHECK(e["values"][k].is_null() && e["reasons"][std::to_string(k)] == one);
            }
        }
        CHECK(a["entries"][1]["refused"] == json::parse("[2]"));  // Quest_Side has no bonus
        CHECK(a["entries"][2]["refused"] == json::parse("[1]"));  // Quest_Odd's kind has no Kiln name
        // by id and by guid:, in the order asked; a missing one; no reasons asked: none given
        CHECK(t.read_many("quest", json{{"ids", {"game:quest_odd", "guid:00000000-0000-0000-0000-000000000001", "game:nope"}}, {"fields", {"xpReward", "kind"}},
                                        {"reasons", false}}.dump(), &out) == KILN_OK);
        a = json::parse(out);
        CHECK(a["entries"][0]["id"] == "game:quest_odd" && a["entries"][0]["values"][0] == 7 && !a["entries"][0].contains("reasons"));
        CHECK(a["entries"][1]["id"] == "game:quest_main" && a["entries"][1]["values"] == json::parse(R"([100, "main"])"));
        CHECK(a["entries"][2]["id"] == "game:nope" && a["entries"][2]["missing"].get<std::string>().find("no entry game:nope") != std::string::npos);
        CHECK(t.read_many("quest", R"({"ids": "game:quest_s*", "fields": ["xpReward"]})", &out) == KILN_OK &&
              json::parse(out)["entries"].size() == 1 && json::parse(out)["entries"][0]["values"][0] == 40);
        CHECK(t.read_many("quest", R"({"ids": [], "fields": []})", &out) == KILN_OK && json::parse(out)["entries"].empty());
        // a stable view reads through the registry
        CHECK(t.read_many("items", R"({"ids": ["game:wood", "game:none"], "fields": ["maxStack"]})", &out) == KILN_OK);
        a = json::parse(out);
        CHECK(a["entries"][0]["values"][0] == 500 && !a["entries"][0].contains("guid") && a["entries"][1].contains("missing"));
        // requests not of the form
        CHECK(t.read_many("quest", "not json", &out) == KILN_ERR_INVALID_ARGUMENT && out.find("\"fields\"") != std::string::npos);
        CHECK(t.read_many("quest", R"({"fields": ["kind"]})", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(t.read_many("quest", R"({"ids": [1], "fields": ["kind"]})", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(t.read_many("quest", R"({"ids": "*", "fields": [""]})", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(t.read_many("nope", R"({"ids": "*", "fields": []})", &out) == KILN_ERR_NOT_FOUND);
        // each field's kiln.log line once (Quest_Side's bonus, the unknown field)
        size_t lines = 0;
        for (const auto& l : h.log) lines += l.find("quest.bonus refused") != std::string::npos;
        CHECK(lines == 1);
    }

    // ---- Codex R2-09: a stable batch looks each id up in the registry on its own, as an advanced view's (an unknown id was an entry
    // unless every field asked said the registry has no such entry: with no fields, or only fields it has not or cannot read)
    {
        Game h;
        quests(h);
        h.registry["items|game:wood|maxStack"] = "500";
        views::Service t(env(h));
        std::string out;
        for (const char* fields : {"[]", R"(["nope"])", R"(["fuel.burnTime"])", R"(["maxStack"])"}) {
            CHECK(t.read_many("items", std::string(R"({"ids": ["game:wood", "game:none"], "fields": )") + fields + "}", &out) == KILN_OK);
            const json a = json::parse(out, nullptr, false);
            CHECK(a["entries"].size() == 2 && a["entries"][0]["id"] == "game:wood" && !a["entries"][0].contains("missing") &&
                  a["entries"][1].value("missing", "") == "items has no entry game:none");  // as read words it
        }
    }

    // ---- Codex R2-08: an index of more digits than a path takes is refused whether or not a plan of the path's shape is kept (a
    // warm shape read "[0000000000]" as element 0; the shape took any run of digits)
    {
        Game h;
        quests(h);
        views::Service t(env(h));
        std::string out, cold;
        const std::string bad = "rewardItems[0000000000].count";
        const KilnResult refused = t.read("quest", "game:quest_main", bad, &cold);  // cold
        CHECK(refused != KILN_OK && cold.find("rewardItems[0000000000].count") != std::string::npos);
        CHECK(t.read("quest", "game:quest_main", "rewardItems[0].count", &out) == KILN_OK && out == "2");  // the shape's plan kept
        CHECK(t.read("quest", "game:quest_main", bad, &out) == refused && out == cold);
        CHECK(t.read_many("quest", json{{"ids", "*"}, {"fields", {bad}}}.dump(), &out) == KILN_OK);
        const json a = json::parse(out, nullptr, false);
        CHECK(a.contains("refused") && a["refused"].contains("0") && a["entries"][0]["values"][0].is_null());
        CHECK(t.read("quest", "game:quest_main", "rewardItems[000000000].count", &out) == KILN_OK && out == "2");  // nine digits: an index
    }

    // ---- Codex R2-05: a batch's selector (a glob, a name, guid:) selects in the listing the batch reads (it selected in a listing of its
    // own: a resource replaced between the two left a selected entry missing and dropped one the batch's listing had)
    {
        Game h;
        quests(h);
        views::Service t(env(h));
        std::string out;
        CHECK(t.select("quest", "*", &out) == KILN_OK);
        int n = 0;
        h.on_list = [&](uint32_t type) {  // a mod's resource replaces another at the second listing from here
            if (type == kQuest && ++n == 2)
                h.res[kQuest][1] = {key(5, kQuest), json::parse(R"({"debugName": "Quest_Second", "xpReward": 9, "kind": "Main", "rewardItems": [], "events": []})")};
        };
        CHECK(t.read_many("quest", R"({"ids": "game:quest_s*", "fields": ["xpReward"]})", &out) == KILN_OK);
        json a = json::parse(out, nullptr, false);
        CHECK(a["entries"].size() == 1 && a["entries"][0]["id"] == "game:quest_side" && a["entries"][0]["values"] == json::parse("[40]"));
        CHECK(n == 1);  // one listing for the batch
        n = 0;
        h.on_list = [&](uint32_t type) {
            if (type == kQuest && ++n == 2)
                h.res[kQuest][2] = {key(6, kQuest), json::parse(R"({"debugName": "Quest_Other", "xpReward": 8, "kind": "Main", "rewardItems": [], "events": []})")};
        };
        CHECK(t.read_many("quest", json{{"ids", "guid:" + guid(3)}, {"fields", {"xpReward"}}}.dump(), &out) == KILN_OK);
        a = json::parse(out, nullptr, false);
        CHECK(a["entries"].size() == 1 && a["entries"][0]["id"] == "game:quest_odd" && a["entries"][0]["values"] == json::parse("[7]"));
        CHECK(t.read_many("quest", R"({"ids": "guid:023b8911", "fields": []})", &out) == KILN_ERR_INVALID_ARGUMENT && out.find("guid:<GUID>") != std::string::npos);
    }

    // ---- Codex R2-03: a batch is bounded while it is made (its entries, a selector's too, its values, its answer's bytes: a valid
    // batch of many long lists was made whole before any limit, in the game's process), and a call that cannot make its answer (an
    // allocation that fails, a value that is no JSON text) returns a Kiln result at the table, never an exception through it
    {
        Game h;
        quests(h);
        json many = json::array();
        for (int k = 0; k < 30; ++k) many.push_back({{"item", "00000000-0000-0000-0000-0000000000aa"}, {"count", k}});
        h.res[kQuest][0].second["rewardItems"] = many;  // about 1,600 bytes of answer
        auto e = env(h);
        e.many_entries = 2, e.many_values = 4, e.many_bytes = 400;
        views::Service t(std::move(e));
        std::string out;
        CHECK(t.read_many("quest", R"({"ids": ["game:quest_side", "game:quest_odd"], "fields": ["xpReward", "kind"]})", &out) == KILN_OK);
        CHECK(t.read_many("quest", R"({"ids": "*", "fields": []})", &out) == KILN_ERR_INVALID_ARGUMENT && out.find("at most 2 entries") != std::string::npos);
        CHECK(t.read_many("quest", R"({"ids": ["game:quest_side", "game:quest_odd", "game:nope"], "fields": []})", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(t.read_many("quest", R"({"ids": ["game:quest_side"], "fields": ["xpReward", "kind", "bonus", "nope", "debugName"]})", &out) ==
                  KILN_ERR_INVALID_ARGUMENT && out.find("at most 4 values") != std::string::npos);
        CHECK(t.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["rewardItems"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
              out.find("at most 400 bytes") != std::string::npos);
        CHECK(t.read("quest", "game:quest_main", "rewardItems", &out) == KILN_OK && out.size() > 400);  // one read is not a batch
        // the table: an allocation that fails while an answer is made is KILN_ERR_INTERNAL with the reason in the buffer, at every member
        const KilnRegistryViewApi* api = views::view_table(&t);
        const auto S = [](const char* s) { return KilnStr{s, std::strlen(s)}; };
        char buf[256];
        size_t len = 0;
        h.on_member = [](uint32_t, const std::string&) { throw std::bad_alloc(); };
        CHECK(api->read(S("quest"), S("game:quest_side"), S("xpReward"), buf, sizeof buf, &len) == KILN_ERR_INTERNAL &&
              std::string(buf).find("out of memory") != std::string::npos && len == std::strlen(buf));
        CHECK(api->read_many_json(S("quest"), S(R"({"ids": ["game:quest_side"], "fields": ["kind"]})"), buf, sizeof buf, &len) == KILN_ERR_INTERNAL);
        CHECK(api->entry_json(S("quest"), S("game:quest_side"), buf, sizeof buf, &len) == KILN_ERR_INTERNAL);
        h.on_member = nullptr;
        CHECK(api->read(S("quest"), S("game:quest_side"), S("xpReward"), buf, sizeof buf, &len) == KILN_OK && std::string(buf) == "40");  // it answers on
        // a value that is no JSON text (the game's text in bytes that are not UTF-8; its id is game:wood_, ids are ASCII)
        h.res[kItem][0].second["debugName"] = "Wood\xff";
        views::Service u(env(h));
        api = views::view_table(&u);
        CHECK(api->read(S("itemInfo"), S("game:stone"), S("debugName"), buf, sizeof buf, &len) == KILN_OK && std::string(buf) == "\"Stone\"");
        CHECK(api->read(S("itemInfo"), S("game:wood_"), S("debugName"), buf, sizeof buf, &len) == KILN_ERR_INTERNAL &&
              std::string(buf).find("could not be made") != std::string::npos);
    }

    // ---- Codex R3-03: the answer's bytes hold while one value is made (a single cell could be decoded, converted and written whole,
    // a million elements of it, before its length was looked at): the read of a column gets what the answer has left and stops
    // there, as the list read whole does, and the batch is refused (KILN_ERR_INVALID_ARGUMENT) with the column never made whole; a
    // stable value's text longer than that is never parsed; one read is no batch and is not bounded
    {
        Game h;
        quests(h);
        json many = json::array();
        for (int k = 0; k < 150; ++k) many.push_back({{"item", "00000000-0000-0000-0000-0000000000aa"}, {"count", 100 + k}});
        h.res[kQuest][0].second["rewardItems"] = many;  // its counts' column is 601 bytes of answer
        h.registry["items|game:wood|maxStack"] = "\"" + std::string(500, 'w') + "\"";
        auto e = env(h);
        e.many_bytes = 400;
        size_t made = 0, given = SIZE_MAX;
        e.column = [&h, &made, &given](const KilnAssetKey& k, const std::string&, const std::string& list, const std::string& rest,
                                       const views::Each& each, std::string* why, views::Budget* b) {
            given = b ? b->left : SIZE_MAX;  // as rbytes::column: each value charged and handed over as it is made
            for (const auto& [kk, doc] : h.res[k.type]) {
                if (std::memcmp(kk.guid, k.guid, 16) != 0) continue;
                if (!doc.contains(list) || !doc[list].is_array()) return *why = list + ": nothing there", StreamResult::Failed;
                for (const json& x : doc[list]) {
                    json v = x.is_object() && x.contains(rest) ? x[rest] : json(nullptr);
                    if (b && !b->take(v.dump().size())) return *why = list + ": more than the answer may still take", StreamResult::Failed;
                    ++made;
                    if (!each(std::move(v))) return why->clear(), StreamResult::Failed;  // Codex R4-02: the batch stops it at the value that goes over
                }
                return StreamResult::Ok;
            }
            return *why = "no such resource", StreamResult::Failed;
        };
        views::Service t(std::move(e));
        std::string out;
        CHECK(t.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["rewardItems[].count"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
              out.find("at most 400 bytes") != std::string::npos);
        CHECK(given == 64u << 20);        // Codex R4-04: the column's read got the decode guard, never what the answer had left
        CHECK(made > 0 && made < 150);    // and stopped at the element that went over: never the whole column
        made = 0;
        CHECK(t.read_many("quest", R"({"ids": ["game:quest_side"], "fields": ["rewardItems[].count", "xpReward"]})", &out) == KILN_OK &&
              json::parse(out)["entries"][0]["values"] == json::parse("[[], 40]"));  // a column that fits reads as before
        CHECK(t.read("quest", "game:quest_main", "rewardItems[].count", &out) == KILN_OK && made == 150 && given == SIZE_MAX &&
              json::parse(out).size() == 150);  // one read is no batch
        // the stable path: the registry's text over what is left, refused before it is parsed; under it, as before
        CHECK(t.read_many("items", R"({"ids": ["game:wood"], "fields": ["maxStack"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
              out.find("at most 400 bytes") != std::string::npos);
        h.registry["items|game:wood|maxStack"] = "500";
        CHECK(t.read_many("items", R"({"ids": ["game:wood"], "fields": ["maxStack"]})", &out) == KILN_OK && json::parse(out)["entries"][0]["values"] == json::parse("[500]"));
        // the list read whole (a game without the column read): its read gets the budget too, and stops
        auto whole = env(h);
        whole.many_bytes = 400;
        views::Service u(std::move(whole));
        h.bounded_reads = 0;
        CHECK(u.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["rewardItems[].count"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
              out.find("at most 400 bytes") != std::string::npos);
        CHECK(h.bounded_reads == 1);
        CHECK(u.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["xpReward", "rewardItems"]})", &out) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(h.bounded_reads == 3);  // the list whole too
        // a value whose text goes over while it is written (nothing read it with a budget: the answer's own bound) is cut there
        auto loose = env(h);
        loose.many_bytes = 400;
        loose.member = [inner = env(h).member](const KilnAssetKey& k, const std::string& type, const std::string& path, json* o, std::string* w, views::Budget*) {
            return inner(k, type, path, o, w, nullptr);  // a read that ignores its budget
        };
        views::Service l(std::move(loose));
        CHECK(l.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["rewardItems"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
              out.find("at most 400 bytes") != std::string::npos);
        CHECK(l.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["rewardItems[].count"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
              out.find("at most 400 bytes") != std::string::npos);  // its conversion stops where the converted text goes over
    }

    // ---- Codex R4-02: a batch's allowance is charged on the Kiln text as the conversion makes it: inside the conversion, a list read
    // one element at a time (each converted and charged before the next is read), so a list whose references grow into longer Kiln ids
    // stops at the element that goes over instead of being read and converted whole; the kind checks read the tags (no list of every
    // element's type name); a registry measures its value against what the answer has left before it writes its text
    {
        Game h;
        quests(h);
        // an item whose Kiln id is longer than the GUID text the references to it hold
        h.res[kItem].push_back({key(0x20, kItem), json{{"debugName", "Item_With_A_Rather_Long_Debug_Name_For_Expansion"}, {"maxStackSize", 1}}});
        json many = json::array();
        for (int k = 0; k < 2000; ++k) many.push_back({{"item", guid(0x20)}, {"count", k % 10}});
        h.res[kQuest][0].second["rewardItems"] = many;
        const std::string whole_req = R"({"ids": ["game:quest_main"], "fields": ["rewardItems"]})";
        const std::string column_req = R"({"ids": ["game:quest_main"], "fields": ["rewardItems[].item"]})";
        // a cell's place in its unbounded answer, its Kiln elements, and its game form's text
        const auto cell = [&](const std::string& req, size_t* at, json* values) {
            views::Service u(env(h));
            std::string text;
            CHECK(u.read_many("quest", req, &text) == KILN_OK);
            *at = text.find("\"values\":[") + 10;
            *values = json::parse(text)["entries"][0]["values"][0];
        };
        // the element a read stops at: the first whose text (after the list's bracket and the commas before it) goes over left
        const auto stop = [](const json& values, size_t left) {
            size_t n = 2;
            for (size_t k = 0; k < values.size(); ++k)
                if ((n += values[k].dump().size() + (k ? 1 : 0)) > left) return k + 1;
            return values.size() + 1;
        };
        for (const std::string& req : {whole_req, column_req}) {
            size_t at = 0;
            json values;
            cell(req, &at, &values);
            const bool column = req == column_req;
            size_t game = 0;  // the game's form of the cell's values: GUID text, every member
            for (const json& x : many) game += (column ? x["item"] : x).dump().size() + 1;
            const size_t kiln = values.dump().size();
            CHECK(values.size() == 2000 && kiln > game + 2000);  // each reference grows as it is converted
            auto e = env(h);
            e.many_bytes = at + (game + kiln) / 2;  // the game's form fits in what is left, the Kiln text does not
            streams(e, h);
            views::Service t(std::move(e));
            std::string out;
            h.handed = 0;
            CHECK(t.read_many("quest", req, &out) == KILN_ERR_INVALID_ARGUMENT && out.find("at most " + std::to_string(at + (game + kiln) / 2) + " bytes") != std::string::npos);
            const size_t expected = stop(values, (game + kiln) / 2);
            CHECK(h.handed == expected && expected < 2000);  // read up to the element that went over, never the rest
            if (h.handed != expected) std::printf("  %s: %zu elements read, %zu expected\n", column ? "column" : "whole list", h.handed, expected);
            // a game without the streaming reads (the list read whole) refuses it too, from its conversion
            auto plain = env(h);
            plain.many_bytes = at + (game + kiln) / 2;
            views::Service p(std::move(plain));
            CHECK(p.read_many("quest", req, &out) == KILN_ERR_INVALID_ARGUMENT && out.find("at most") != std::string::npos);
        }
        // the stable path: the registry is told what the answer has left and measures its value first; a value that fits it is given
        h.registry["items|game:wood|maxStack"] = "\"" + std::string(500, 'w') + "\"";
        auto e = env(h);
        e.many_bytes = 400;
        views::Service t(std::move(e));
        std::string out;
        CHECK(t.read_many("items", R"({"ids": ["game:wood"], "fields": ["maxStack"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
              out.find("at most 400 bytes") != std::string::npos);
        const size_t left = h.registry_limit;
        CHECK(left > 6 && left < 400);
        if (left > 6 && left < 400) {
            h.registry["items|game:wood|maxStack"] = "\"" + std::string(left - 2, 'w') + "\"";  // exactly what is left
            CHECK(t.read_many("items", R"({"ids": ["game:wood"], "fields": ["maxStack"]})", &out) == KILN_ERR_INVALID_ARGUMENT);  // its closing goes over
            h.registry["items|game:wood|maxStack"] = "\"" + std::string(left - 2 - 4, 'w') + "\"";  // with "]}]}" after it: the whole answer
            CHECK(t.read_many("items", R"({"ids": ["game:wood"], "fields": ["maxStack"]})", &out) == KILN_OK && out.size() == 400);
        }
        CHECK(t.read("items", "game:wood", "maxStack", &out) == KILN_OK && h.registry_limit == SIZE_MAX);  // one read is no batch
    }
    // ---- Codex R4-02: a kind of the root's list of kinds and a variant member's kind are looked at by their tags (kinds), never a list of
    // every element's type name nor the member made whole; the values are as before
    {
        Game h;
        quests(h);
        templates(h);
        auto e = template_env(h);
        streams(e, h);
        views::Service t(std::move(e));
        std::string out;
        const json fields = {"components[lifeTime].lifeTime", "components[level].dataStorage[0]", "shape[sphereColliderData].shape"};
        h.handed = 0, h.kind_reads = 0;
        CHECK(t.read_many("template", json{{"ids", "*"}, {"fields", fields}}.dump(), &out) == KILN_OK);
        const json a = json::parse(out);
        CHECK(a["entries"][0]["values"] == json::parse("[5.0, 7, 0.25]") && a["entries"][1]["values"] == json::parse("[null, 1, null]") &&
              a["entries"][1]["refused"] == json::parse("[0, 2]"));
        CHECK(h.kind_reads == 4 && h.handed == 0);  // each entry's components once and its shape once; no element handed over
    }
    // ---- Codex R4-02: the streaming reads give what the list read whole gives (views=raw parity): every field of both fixtures, one
    // read at a time and in one batch, through a game with them and one without
    {
        Game h;
        quests(h);
        templates(h);
        h.res[kItem].push_back({key(0x20, kItem), json{{"debugName", "Item_Twenty"}, {"maxStackSize", 3}}});
        auto with = template_env(h);
        streams(with, h);
        views::Service a(std::move(with)), b(template_env(h));
        const std::vector<std::pair<std::string, std::vector<std::string>>> asked = {
            {"template", {"name", "shape", "components", "components[lifeTime].lifeTime", "components[lifeTime#1].lifeTime", "components[level].dataStorage",
                          "components[level].dataStorage[0]", "components[lifeTime]", "components[1]", "components[].$kind",
                          "components[colliderResourceComponent].colliders", "components[colliderResourceComponent].colliders[0].dataArray[sphereColliderData].shape",
                          "shape[sphereColliderData].shape", "components[lifeTime#2].lifeTime"}},
            {"quest", {"debugName", "xpReward", "kind", "bonus", "rewardItems", "rewardItems[].item", "rewardItems[].count", "rewardItems[0]", "events"}}};
        for (const auto& [view, fields] : asked) {
            std::string x, y;
            CHECK(a.read_many(view, json{{"ids", "*"}, {"fields", fields}}.dump(), &x) == KILN_OK && b.read_many(view, json{{"ids", "*"}, {"fields", fields}}.dump(), &y) == KILN_OK);
            CHECK(x == y);
            const json batch = json::parse(x);
            for (const json& entry : batch.at("entries"))
                for (const std::string& f : fields) {
                    const KilnResult ra = a.read(view, entry["id"], f, &x), rb = b.read(view, entry["id"], f, &y);
                    CHECK(ra == rb && x == y);
                }
        }
        CHECK(h.handed > 0);  // the lists were read through the streaming reads
    }
#endif

    // ---- Codex R4-04: a batch charges the text its answer holds, never the game's form its values are read from: twenty item references
    // whose game form (GUID text, member names) is longer than the whole answer, alone or after another cell, are answered byte for
    // byte at the answer's own length, and refused one byte less; through a game with the streaming reads and one without. The reads
    // decode within their own guard: a value whose game form alone is more refuses the batch, saying so.
    {
        Game h;
        quests(h);
        json refs = json::array();
        for (int k = 0; k < 20; ++k) refs.push_back({{"item", guid(10)}, {"count", k}});
        h.res[kQuest][0].second["rewardItems"] = refs;
        for (const char* req : {R"({"ids": ["game:quest_main"], "fields": ["rewardItems"]})", R"({"ids": ["game:quest_main"], "fields": ["debugName", "rewardItems"]})",
                                R"({"ids": ["game:quest_main"], "fields": ["rewardItems[].item"]})"}) {
            std::string whole;
            {
                views::Service u(env(h));
                CHECK(u.read_many("quest", req, &whole) == KILN_OK);
            }
            if (std::string(req).find("[]") == std::string::npos) CHECK(refs.dump().size() > whole.size());  // the game's form alone is more
            for (const bool streamed : {false, true})
                for (const size_t limit : {whole.size(), whole.size() - 1}) {
                    auto e = env(h);
                    e.many_bytes = limit;
                    if (streamed) streams(e, h);
                    views::Service t(std::move(e));
                    std::string out;
                    const KilnResult rc = t.read_many("quest", req, &out);
                    if (limit == whole.size()) CHECK(rc == KILN_OK && out == whole);  // byte for byte
                    else CHECK(rc == KILN_ERR_INVALID_ARGUMENT && out.find("at most " + std::to_string(limit) + " bytes") != std::string::npos);
                    if (limit == whole.size() && (rc != KILN_OK || out != whole)) std::printf("  %s at %zu (%s): %s\n", req, limit, streamed ? "streamed" : "whole", out.c_str());
                }
        }
        for (const bool streamed : {false, true}) {
            auto e = env(h);
            e.many_decode = 300;  // the game's form of the list is 1,161 bytes
            if (streamed) streams(e, h);
            views::Service t(std::move(e));
            std::string out;
            CHECK(t.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["rewardItems"]})", &out) == KILN_ERR_INVALID_ARGUMENT &&
                  out.find("quest[game:quest_main].rewardItems: the game's data of it is more than a batch reads of one value") != std::string::npos &&
                  out.find("at most 300 bytes of its text; read it alone") != std::string::npos);
            CHECK(t.read_many("quest", R"({"ids": ["game:quest_main"], "fields": ["xpReward"]})", &out) == KILN_OK);  // its other values read
            CHECK(t.read("quest", "game:quest_main", "rewardItems", &out) == KILN_OK && json::parse(out).size() == 20);  // and it alone
        }
    }

    // Codex R5-08: a tentative stream can spend the answer budget while its resource is changing.
    // Retry at the original budget and discard tentative converted values and refusals.
    {
        Game h;
        quests(h);
        const char* request = R"({"ids":["game:quest_main"],"fields":["rewardItems[].count"],"reasons":true})";
        for (const bool stays_contended : {false, true}) {
            auto e = env(h);
            e.many_bytes = 400;
            size_t attempts = 0;
            e.column = [&](const KilnAssetKey&, const std::string&, const std::string&, const std::string&, const views::Each& each,
                           std::string*, views::Budget*) {
                ++attempts;
                if (attempts == 1 || stays_contended) {
                    size_t tried = 0;
                    while (tried++ < 240 && each(json(9000))) {}
                    // The single-read API has no answer budget.
                    return StreamResult::Changed;
                }
                CHECK(each(json(7)));
                return StreamResult::Ok;
            };
            views::Service service(std::move(e));
            std::string out;
            if (stays_contended) {
                CHECK(service.read("quest", "game:quest_main", "rewardItems[].count", &out) == KILN_ERR_UNAVAILABLE &&
                      out.find("the resource changed while being read") != std::string::npos);
                CHECK(attempts == 2);
                attempts = 0;
            }
            const KilnResult rc = service.read_many("quest", request, &out);
            CHECK(rc == KILN_OK && attempts == 2);
            if (rc != KILN_OK) {
                std::printf("R5-08 contended batch: %s\n", out.c_str());
                continue;
            }
            const auto entry = json::parse(out).at("entries").at(0);
            if (stays_contended) {
                CHECK(entry.at("values") == json::array({nullptr}) && entry.at("refused") == json::array({0}) &&
                      entry.at("reasons").at("0").get<std::string>().find("the resource changed while being read") != std::string::npos);
            } else {
                CHECK(entry.at("values") == json::parse("[[7]]") && !entry.contains("refused"));
            }
        }
    }

    // A pack callback that already owns the store must refuse before it waits for a view lock.
    {
        Game h;
        quests(h);
        auto e = env(h);
        std::promise<void> building;
        std::promise<void> release;
        const auto unblock = release.get_future().share();
        std::atomic<bool> holds_store = false;
        e.resource_types = [&, list = e.resource_types](std::string* why) {
            building.set_value();
            unblock.wait();
            return list(why);
        };
        e.ready = [&, ready = e.ready](std::string* why) {
            if (holds_store) return *why = "content store is locked on this thread", false;
            return ready(why);
        };
        views::Service service(std::move(e));
        auto build = std::async(std::launch::async, [&] {
            std::string out;
            return service.views(&out);
        });
        building.get_future().wait();
        holds_store = true;
        auto callback = std::async(std::launch::async, [&] {
            std::string out;
            return service.read("quest", "game:quest_main", "rewardItems[].count", &out) == KILN_ERR_UNAVAILABLE &&
                   out == "content store is locked on this thread";
        });
        const bool refused_while_locked = callback.wait_for(std::chrono::seconds(2)) == std::future_status::ready;
        release.set_value();
        CHECK(refused_while_locked && callback.get());
        CHECK(build.get() == KILN_OK);
        holds_store = false;
        std::string out;
        CHECK(service.read("quest", "game:quest_main", "rewardItems[].count", &out) == KILN_OK);
    }

    // ---- Codex R4-03: a kept answer of a mod's declared registry serves no retry once the registry's change is committed. The change
    // installs its values under the Host's lock and calls the registry's subscribers before the stage republishes: the report number,
    // the world and the live epoch have not moved, so a subscriber's retry copied the value made before the change while it was told
    // the new one. The declared registries' generation moves with the values.
    {
        declared::Host& host = declared::host();
        std::vector<std::string> errs;
        const char* doc = R"({"registrySchema": 1, "registry": "r4lab:knobs", "declaredBy": "r4lab", "version": "0.1.0", "doc": "A lab's knobs.", "applies": "now",
            "fields": {"speed": {"type": "float", "min": 0, "max": 100, "ops": "number", "default": 1}},
            "entries": {"r4lab:saw": {"speed": 2}}})";
        CHECK(host.declare_text(doc, "r4lab", "registries/knobs.json", 0, false, generated_schema(), &errs));
        for (const std::string& x : errs) std::printf("  r4lab:knobs: %s\n", x.c_str());
        Schema schema = generated_schema();
        host.merge_into(&schema);
        BaseModel base;
        host.base_into(&base);
        host.take(compose(schema, base, {}, {}), {});
        Game h;
        quests(h);
        const uint64_t content = 3, world = 1, live = 9;  // none of them moves: the stage has not published the change yet
        auto e = env(h);
        e.revision = [&](uint64_t* c, uint64_t* w, uint64_t* l) { *c = content, *w = world, *l = live; };
        e.registry_read = [](const std::string& r, const std::string& id, const std::string& f, std::string* out, size_t limit) {
            return static_cast<KilnResult>(declared::host().read(2, r, id, f, out, limit));  // as the stage's read routes a declared one
        };
        views::Service t(std::move(e));
        const KilnRegistryViewApi* api = views::view_table(&t);
        const auto S = [](const char* x) { return KilnStr{x, std::strlen(x)}; };
        char small[2], big[64];
        size_t len = 0;
        const auto speed = [&](char* b, size_t cap) { return api->read(S("r4lab:knobs"), S("r4lab:saw"), S("speed"), b, cap, &len); };
        CHECK(speed(big, sizeof big) == KILN_OK && std::string(big) == "2.0");
        bool armed = false;
        std::string told, retried;
        KilnResult retry = KILN_ERR_INTERNAL;
        const uint64_t sub = host.subscribe(0, "r4lab:knobs", [&](const std::string&, const std::string& text, uint64_t) {
            if (!armed) return;  // the call at once with the values it resolved to
            told = json::parse(text)["entries"]["r4lab:saw"]["speed"].dump();
            retry = speed(big, sizeof big);  // the subscriber reads the registry again, with room enough
            retried = big;
        });
        CHECK(speed(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL && len == 3);  // "2.0", kept for the retry
        armed = true;
        uint64_t handle = 0;
        std::string rep;
        CHECK(host.change(7, "r4lab", R"({"ir": 1, "mod": "r4lab", "stage": "alter", "source": "code:r4lab", "edits": [
            {"registry": "r4lab:knobs", "select": {"id": "r4lab:saw"}, "field": "speed", "op": 7}]})", &handle, &rep) == KILN_OK && handle);
        CHECK(told == "7.0" && retry == KILN_OK && retried == told);  // the retry agrees with what the subscriber was told
        if (retried != told) std::printf("  the retry read %s, the subscriber was told %s\n", retried.c_str(), told.c_str());
        CHECK(speed(big, sizeof big) == KILN_OK && std::string(big) == "7.0");
        // nothing moved since: a short read's retry is the kept answer, copied
        CHECK(speed(small, sizeof small) == KILN_ERR_BUFFER_TOO_SMALL);
        const KilnResult copied = speed(big, sizeof big);
        CHECK(copied == KILN_OK && std::string(big) == "7.0");
        host.unsubscribe(sub);
        CHECK(host.revert(7, handle) == KILN_OK);
        host.reset();
    }

    // ---- the running world's answer to a stable view's read, and when the composed values answer instead
    {
        const auto of = [](KilnResult rc, const char* text) {
            const bool live = views::live_answers(&rc, text);
            return std::pair{live, rc};
        };
        CHECK(of(KILN_OK, "7") == std::pair(true, KilnResult{KILN_OK}));
        CHECK(of(KILN_ERR_BUFFER_TOO_SMALL, "") == std::pair(true, KilnResult{KILN_ERR_BUFFER_TOO_SMALL}));
        CHECK(of(KILN_ERR_NOT_FOUND, "costs has 1 element, no element 5") == std::pair(true, KilnResult{KILN_ERR_UNAVAILABLE}));
        CHECK(of(KILN_ERR_INVALID_ARGUMENT, "costs has 0 elements, no element 0") == std::pair(true, KilnResult{KILN_ERR_UNAVAILABLE}));
        CHECK(of(KILN_ERR_UNAVAILABLE, "a reason") == std::pair(true, KilnResult{KILN_ERR_UNAVAILABLE}));
        // an entry the world has not loaded (yet) is no unknown entry: the composed values say
        CHECK(!of(KILN_ERR_NOT_FOUND, "").first && !of(KILN_ERR_INVALID_ARGUMENT, "").first && !of(KILN_ERR_UNAVAILABLE, "").first);
    }
    // ---- Finding 16: stable views reading indexed list elements, leaves, raw map keys, out-of-range, nested lists, and malformed indices
    {
        Game h;
        quests(h);
        auto e = env(h, generated_schema());
        e.registry_mapping = [](const std::string& q, std::string* state, std::string* reason) {
            if (q == "abilities.costs[].fuel") return *state = "unproven", *reason = "not proven yet", true;
            return *state = "mapped", reason->clear(), true;
        };
        e.registry_read = [](const std::string& r, const std::string& id, const std::string& f, std::string* out, size_t limit) -> KilnResult {
            if (r == "abilities" && id == "game:updraft") {
                if (f == "costs[0].mana") { *out = "100"; return out->size() > limit ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK; }
                if (f == "costs[0].stamina") { *out = "null"; return KILN_OK; }
                if (f == "costs[0]") { *out = R"({"mana":100,"stamina":null})"; return KILN_OK; }
                if (f == "costs[5].mana") { *out = "costs has 1 element, no element 5"; return KILN_ERR_UNAVAILABLE; }
                return KILN_ERR_UNAVAILABLE;
            }
            if (r == "drops" && id == "game:wolf") {
                if (f == "entries[2].item") { *out = R"("game:wood")"; return KILN_OK; }
                if (f == "entries[2].count.min") { *out = "7"; return KILN_OK; }
                if (f == "entries[2].chance") { *out = "0.25"; return KILN_OK; }
                if (f == "entries[2]") { *out = R"({"item":"game:wood","count.min":7,"chance":0.25})"; return KILN_OK; }
                if (f == "entries[9].item") { *out = "entries has 3 elements, no element 9"; return KILN_ERR_UNAVAILABLE; }
                return KILN_ERR_UNAVAILABLE;
            }
            if (r == "items" && id == "game:wood") {
                if (f == "perks[0]") { *out = R"("game:perk_a")"; return KILN_OK; }
                if (f == "perks[4]") { *out = "perks has 1 element, no element 4"; return KILN_ERR_UNAVAILABLE; }
                if (f == "configs.0x727d7f78") { *out = "7"; return KILN_OK; }
                return KILN_ERR_UNAVAILABLE;
            }
            if (r == "balance" && id == "game:balance" && f == "xpPerLevel[2]") { *out = "500"; return KILN_OK; }
            return KILN_ERR_NOT_FOUND;
        };
        e.registry_select = [](const std::string& r, const std::string&, std::string* out) -> KilnResult {
            if (r == "drops") { *out = R"(["game:wolf"])"; return KILN_OK; }
            return KILN_ERR_UNAVAILABLE;
        };
        views::Service t(std::move(e));
        std::string r_out;
        // Indexed struct list leaves and whole struct elements
        CHECK(t.read("abilities", "game:updraft", "costs[0].mana", &r_out) == KILN_OK && r_out == "100");
        CHECK(t.read("abilities", "game:updraft", "costs[0].stamina", &r_out) == KILN_OK && r_out == "null");
        CHECK(t.read("abilities", "game:updraft", "costs[0]", &r_out) == KILN_OK && json::parse(r_out)["mana"] == 100);
        CHECK(t.read("drops", "game:wolf", "entries[2].item", &r_out) == KILN_OK && r_out == R"("game:wood")");
        CHECK(t.read("drops", "game:wolf", "entries[2].count.min", &r_out) == KILN_OK && r_out == "7");
        CHECK(t.read("drops", "game:wolf", "entries[2].chance", &r_out) == KILN_OK && r_out == "0.25");
        CHECK(t.read("drops", "game:wolf", "entries[2]", &r_out) == KILN_OK && json::parse(r_out)["item"] == "game:wood");
        // Plain lists indexed by element
        CHECK(t.read("items", "game:wood", "perks[0]", &r_out) == KILN_OK && r_out == R"("game:perk_a")");
        CHECK(t.read("balance", "game:balance", "xpPerLevel[2]", &r_out) == KILN_OK && r_out == "500");
        // Raw map key on stable map field; rejected on non-map fields
        CHECK(t.read("items", "game:wood", "configs.0x727d7f78", &r_out) == KILN_OK && r_out == "7");
        CHECK(t.read("items", "game:wood", "maxStack.0x727d7f78", &r_out) == KILN_ERR_NOT_FOUND &&
              r_out.find("items has no field maxStack.0x727d7f78") != std::string::npos);
        // Unproven element leaf still refused with its regmap reason
        CHECK(t.read("abilities", "game:updraft", "costs[0].fuel", &r_out) == KILN_ERR_UNAVAILABLE &&
              r_out.find("not proven yet") != std::string::npos);
        // Out-of-range index returns UNAVAILABLE with element count, never "has no entry"
        CHECK(t.read("abilities", "game:updraft", "costs[5].mana", &r_out) == KILN_ERR_UNAVAILABLE &&
              r_out.find("costs has 1 element, no element 5") != std::string::npos && r_out.find("has no entry") == std::string::npos);
        CHECK(t.read("drops", "game:wolf", "entries[9].item", &r_out) == KILN_ERR_UNAVAILABLE &&
              r_out.find("entries has 3 elements, no element 9") != std::string::npos);
        CHECK(t.read("items", "game:wood", "perks[4]", &r_out) == KILN_ERR_UNAVAILABLE &&
              r_out.find("perks has 1 element, no element 4") != std::string::npos);
        // Unknown entry vs unknown field
        CHECK(t.read("drops", "game:nobody", "entries[0].item", &r_out) == KILN_ERR_NOT_FOUND &&
              r_out.find("drops has no entry game:nobody") != std::string::npos);
        CHECK(t.read("drops", "game:wolf", "entries[0].nope", &r_out) == KILN_ERR_NOT_FOUND &&
              r_out.find("drops has no field") != std::string::npos);
        // Nested lists, non-list indexed, malformed, wildcard, empty brackets -> INVALID_ARGUMENT with clear reasons
        CHECK(t.read("abilities", "game:updraft", "costs[0].ignore[0]", &r_out) == KILN_ERR_INVALID_ARGUMENT &&
              r_out.find("one level of list") != std::string::npos);
        CHECK(t.read("items", "game:wood", "maxStack[0]", &r_out) == KILN_ERR_INVALID_ARGUMENT &&
              r_out.find("not a list") != std::string::npos);
        CHECK(t.read("abilities", "game:updraft", "costs[-1].mana", &r_out) == KILN_ERR_INVALID_ARGUMENT &&
              t.read("abilities", "game:updraft", "costs[abc].mana", &r_out) == KILN_ERR_INVALID_ARGUMENT &&
              t.read("abilities", "game:updraft", "costs[*].mana", &r_out) == KILN_ERR_INVALID_ARGUMENT &&
              t.read("abilities", "game:updraft", "costs[].mana", &r_out) == KILN_ERR_INVALID_ARGUMENT &&
              t.read("abilities", "game:updraft", "costs[0", &r_out) == KILN_ERR_INVALID_ARGUMENT);
        // Batch read_many with indexed stable paths
        CHECK(t.read_many("drops", R"({"ids":["game:wolf"],"fields":["entries[2].item","entries[2].count.min","entries[9].item"]})", &r_out) == KILN_OK);
        {
            const json batch = json::parse(r_out);
            CHECK(batch["entries"][0]["values"][0] == "game:wood" && batch["entries"][0]["values"][1] == 7 &&
                  batch["entries"][0]["values"][2].is_null() &&
                  batch["entries"][0]["reasons"]["2"].get<std::string>().find("entries has 3 elements, no element 9") != std::string::npos);
        }
    }

    std::printf("registry-view-service-test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
