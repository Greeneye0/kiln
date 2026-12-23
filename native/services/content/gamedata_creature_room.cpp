// SPDX-License-Identifier: MIT
// kiln.content: the room left for creatures in the running world (0.2.0-dev.33.28; docs/kiln/services/gamedata.md "Room").
// creature_room.h counts and words it; this file reads the world's template table, says who added what, and tells kiln.log,
// the kiln.templates command and kiln.gamedata's creature_budget. One world is looked at, the one kiln.content serves (the
// server's in a hosted game), so a template is never counted twice over the server's and the client's tables. Nothing is
// said when the table cannot be read or what was read does not hold together.
#include <windows.h>

#include <algorithm>
#include <cstring>
#include <fstream>
#include <iterator>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <string>

#include "creature_room.h"
#include "gamedata.h"
#include "kiln_manifest_json.hpp"
#include "refs.h"
#include "services/kiln_assets.h"
#include "services/kiln_capacity.h"
#include "services/kiln_capacity_util.hpp"
#include "services/kiln_chat_commands.h"

namespace kc::gd {
namespace {

using json = nlohmann::json;

room::Layout g_layout;
bool g_on = false;

std::mutex g_room_mu;  // what is below; never held while calling out (a refusal comes in with the clone lock held)
room::Voice g_voice;
room::Settle g_settle;
uintptr_t g_world = 0;  // the world g_settle looks at
std::optional<room::Room> g_templates;
KilnCapacityInfo g_budget{};
kiln::capacity::Revision g_revision;
std::string g_users;  // a refusal's words, for the count they were made at
uint64_t g_users_at = UINT64_MAX;

bool read_memory(uintptr_t at, void* out, size_t n) { return rd(at, out, n); }

// The loaders' records are of this start's archive: read once.
struct Loaders {
    room::Record record = room::Record::Unknown;
    std::map<std::string, std::string> templates;
};
const Loaders& loaders() {
    static const Loaders found = [] {
        Loaders l;
        l.record = loader_additions(&l.templates);
        return l;
    }();
    return found;
}

// A mod's name as its kiln.mod.json gives it, by id: one line, not overlong.
std::map<std::string, std::string> mod_names() {
    std::map<std::string, std::string> out;
    for (const auto& dir : mod_folder_list()) {
        std::ifstream f(dir / L"kiln.mod.json", std::ios::binary);
        if (!f) continue;
        const std::string text((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        const json j = ::kiln::manifest_json::parse(text);
        if (!j.is_object() || !j.contains("id") || !j["id"].is_string() || !j.contains("name") || !j["name"].is_string()) continue;
        std::string name = j["name"].get<std::string>();
        for (char& c : name)
            if (static_cast<unsigned char>(c) < 0x20 || c == 0x7f) c = ' ';
        if (name.size() > 48) {
            size_t end = 48;
            while (end && (static_cast<unsigned char>(name[end]) & 0xc0) == 0x80) --end;  // not inside a UTF-8 sequence
            name.resize(end);
        }
        if (!name.empty()) out.emplace(j["id"].get<std::string>(), std::move(name));
    }
    return out;
}

// GUID text -> the mod of each resource of `type` that a mod added (kiln.assets' asset registry; an older one: none).
std::map<std::string, std::string> asset_mods(uint32_t type) {
    std::map<std::string, std::string> out;
    const KilnAssetsApi* A = assets_api();
    if (!A || A->header.size < offsetof(KilnAssetsApi, ref_remove) + sizeof(void*) || !A->registry_json) return out;
    size_t n = 0;
    A->registry_json(nullptr, 0, &n);
    if (!n || n > (size_t{64} << 20)) return out;
    std::string text(n + 4096, '\0');
    size_t got = 0;
    if (A->registry_json(text.data(), text.size(), &got) != KILN_OK) return out;
    text.resize(std::min(got, text.size()));
    const json j = json::parse(text, nullptr, false);
    if (!j.is_object() || !j.contains("entries") || !j["entries"].is_array()) return out;
    char mark[32];
    std::snprintf(mark, sizeof mark, ":resource.%08x/", type);
    for (const json& e : j["entries"]) {
        if (!e.is_object() || !e.contains("id") || !e["id"].is_string()) continue;
        const std::string id = e["id"].get<std::string>();
        const size_t at = id.find(mark);
        if (at == std::string::npos) continue;
        std::string mod = id.substr(0, at);
        if (mod == "game" && e.contains("layers") && e["layers"].is_array())
            for (const json& l : e["layers"])
                if (l.is_object() && l.contains("mod") && l["mod"].is_string() && !l["mod"].get<std::string>().empty()) {
                    mod = l["mod"].get<std::string>();
                    break;
                }
        if (mod != "game") out.emplace(lower(id.substr(at + std::strlen(mark), 36)), std::move(mod));
    }
    return out;
}

// A resource the game itself does not have, served by a mod through kiln.assets.
bool is_new_resource(const room::Guid& guid, uint32_t type) {
    const KilnAssetsApi* A = assets_api();
    if (!A || A->header.size < offsetof(KilnAssetsApi, resource_is_new) + sizeof(void*) || !A->resource_is_new) return false;
    KilnAssetKey key{};
    std::memcpy(key.guid, guid.data(), 16);
    key.type = type;
    return A->resource_is_new(&key) != 0;
}

// One world's template table, with who added what. nullopt: not measured.
std::optional<room::Room> measure_templates(uintptr_t world) {
    const TType* type = type_named("keen::ecs::TemplateResource");
    room::Table table;
    if (!g_on || !type || !room::read_table(&read_memory, world, g_layout, &table)) return std::nullopt;

    std::map<room::Guid, CreatureDef> defs;
    creature_defs(&defs);
    std::vector<std::array<uint8_t, 16>> resources;
    if (!res_list(type->hash, &resources)) return std::nullopt;
    const std::set<room::Guid> listed(resources.begin(), resources.end());
    if (!room::plausible(table, [&](const room::Guid& g) { return listed.count(g) || defs.count(g) || is_new_resource(g, type->hash); })) {
        static bool told = false;
        if (!told) LOGW("gamedata: the world's template table does not read as templates on this game build: no count of the room left");
        told = true;
        return std::nullopt;
    }

    const std::map<std::string, std::string> names = mod_names();
    const auto named = [&](const std::string& mod) {
        const auto it = names.find(mod);
        return it == names.end() ? mod : it->second;
    };
    std::optional<std::map<std::string, std::string>> added;  // the asset registry, read only when a mod's new resource is in the table
    const Loaders& l = loaders();
    const room::Classify classify = [&](const room::Guid& g) -> std::optional<room::Added> {
        if (const auto d = defs.find(g); d != defs.end()) {
            if (!d->second.mod.empty()) return room::Added{named(d->second.mod)};
            return room::Added{d->second.from_server ? "the server's mods" : "other mods"};
        }
        if (is_new_resource(g, type->hash)) {
            if (!added) added = asset_mods(type->hash);
            const auto it = added->find(guid_text(g.data()));
            return room::Added{it == added->end() ? std::string("other mods") : named(it->second)};
        }
        if (const auto t = l.templates.find(guid_text(g.data())); t != l.templates.end())
            return room::Added{t->second.empty() ? std::string(room::kOtherLoaders) : t->second, true};
        return std::nullopt;
    };
    return room::tally(table, classify, l.record, std::nullopt);
}

// ---- the game's own, as measured at a clean start of this build ------------------------------------------------------
std::filesystem::path remembered_file() {
    return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(data_dir().c_str()))) / "gamedata" / "creature-room.json";
}

// ---- budget ----------------------------------------------------------------------------------------------------------
// g_room_mu held.
void publish_budget_locked() {
    KilnCapacityInfo n{};
    n.size = sizeof n;
    const auto scope = kiln::capacity::Scope::process();
    if (!g_templates) {
        kiln::capacity::not_ready(&n, KILN_CAPACITY_NOT_READY, scope, 0);
    } else if (const room::Counts c = room::counts(*g_templates); c.known) {
        kiln::capacity::publish(&n, c.capacity, c.game, c.mods, c.loaders, scope, 0, false);
    } else {
        kiln::capacity::not_ready(&n, KILN_CAPACITY_UNKNOWN_EXTERNAL, scope, 0);
    }
    KilnCapacityInfo old = g_budget;
    old.revision = 0;
    n.revision = old.size && std::memcmp(&old, &n, sizeof n) == 0 ? g_budget.revision : g_revision.next();
    g_budget = n;
}

std::string users_of(uintptr_t world, uint32_t section) {
    if (section != KILN_GD_TEMPLATES || !g_on) return {};
    uintptr_t array = 0;
    uint64_t count = 0, cap = 0;
    if (!room::template_count(&read_memory, world, g_layout, &array, &count, &cap)) return {};
    {
        std::lock_guard lock(g_room_mu);
        if (g_users_at == count) return g_users;  // a full table refuses many definitions in a row
    }
    const std::optional<room::Room> r = measure_templates(world);
    const std::string words = r ? room::users(*r) : std::string();
    std::lock_guard lock(g_room_mu);
    g_users_at = count, g_users = words;
    return words;
}

// kiln.templates (the console, kilnctl cmd, an admin's chat): the whole list by mod. Server world's tick thread.
void KILN_CALL on_command(const KilnChatCommandRequest*, KilnChatCommandReplyFn reply, void* reply_user, void*) {
    const auto say = [&](uint32_t kind, const std::string& text) {
        KilnChatCommandReply r{};
        r.size = sizeof r, r.kind = kind, r.text = KilnStr{text.data(), text.size()};
        reply(&r, reply_user);
    };
    try {
        const uintptr_t w = active_world();
        const std::optional<room::Room> t = w ? measure_templates(w) : std::nullopt;
        if (!t) return say(KILN_CHAT_COMMAND_REPLY_FAILED, "the world's template table cannot be read");
        for (const std::string& text : room::report(*t)) say(KILN_CHAT_COMMAND_REPLY_LINE, text);
        say(KILN_CHAT_COMMAND_REPLY_DONE, {});
    } catch (...) {
        say(KILN_CHAT_COMMAND_REPLY_FAILED, "the count failed");
    }
}

}  // namespace

void creature_room_boot() {
    g_on = g_api->constant(KilnStr{"world.storage", 13}, &g_layout.storage) == KILN_OK &&
           g_api->constant(KilnStr{"gamedata/tmpl.array", 19}, &g_layout.tmpl_array) == KILN_OK &&
           g_api->constant(KilnStr{"gamedata/tarr.count", 19}, &g_layout.count) == KILN_OK &&
           g_api->constant(KilnStr{"gamedata/tarr.cap", 17}, &g_layout.cap) == KILN_OK && g_layout.valid();
    if (!g_on) {
        LOGI("gamedata: the room left for templates is not counted on this build (the template table is not resolved)");
        return;
    }
    g_creature_users = &users_of;
    constexpr char kName[] = "kiln.templates", kHelp[] = "The room left for creature templates, and what each mod uses";
    const auto* commands = static_cast<const KilnChatCommandsApi*>(
        g_api->service(KilnStr{KILN_CHAT_COMMANDS_SERVICE, sizeof(KILN_CHAT_COMMANDS_SERVICE) - 1}, KILN_CHAT_COMMANDS_VERSION));
    if (commands && commands->header.size >= offsetof(KilnChatCommandsApi, set) + sizeof(void*) && commands->set) {
        KilnChatCommandSpec spec{};
        spec.size = sizeof spec;
        spec.name = KilnStr{kName, sizeof kName - 1};
        spec.description = KilnStr{kHelp, sizeof kHelp - 1};
        if (commands->set(g_owner, &spec, &on_command, nullptr) != KILN_OK) LOGW("gamedata: the kiln.templates command was refused");
    }
}

// Every 25th step: the counts alone; the tables themselves only when a count changed and then held.
void creature_room_tick(uint64_t step) {
    if (!g_on || step % 25 != 17) return;
    const uintptr_t w = active_world();
    if (!w || !g_api->on_world_thread(active_kind())) return;
    uintptr_t array = 0;
    uint64_t count = 0, cap = 0;
    if (!room::template_count(&read_memory, w, g_layout, &array, &count, &cap)) return;
    {
        std::lock_guard lock(g_room_mu);
        if (g_world != w) g_world = w, g_settle.reset();
        if (!g_settle.look(count)) return;
    }
    const std::optional<room::Room> t = measure_templates(w);
    if (!t) return;
    room::Said said;
    {
        std::lock_guard lock(g_room_mu);
        g_templates = t;
        publish_budget_locked();
        said = g_voice.say(*t);
    }
    if (said.line) LOGI("%s", said.line->c_str());
    for (const std::string& warning : said.warnings) LOGW("%s", warning.c_str());
}

void creature_room_reset() {
    std::lock_guard lock(g_room_mu);
    g_settle.reset();
    g_world = 0;
    g_templates.reset();
    g_users_at = UINT64_MAX;
    publish_budget_locked();
}

void creature_budget(uint32_t section, KilnCapacityInfo* out) {
    std::lock_guard lock(g_room_mu);
    if (section != KILN_GD_TEMPLATES || !g_budget.size) {
        kiln::capacity::not_ready(out, KILN_CAPACITY_NOT_READY, kiln::capacity::Scope::process(), g_revision.current());
        return;
    }
    const uint32_t size = out->size;
    std::memcpy(out, &g_budget, sizeof g_budget);
    out->size = size;
}

}  // namespace kc::gd
