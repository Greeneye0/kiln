// SPDX-License-Identifier: MIT
// gate: binder quests (mods' quest and NPC definitions as boot-time resources handed to kiln.assets before the game reads them; the hook on ResourceInit only says when)
// Boot-time resources for mods' quests and NPCs in the game's UI (docs/kiln/services/npcs.md): reads every enabled mod's
// quests/*.json, compiles what goes to the game (questpack.cpp) and registers the rebuilt GameKnowledgeResource,
// JournalRegistryResource, NpcCollection and templates with kiln.assets, before the game reads them.
//
// When: right after the game's resource service is up (a post-hook on ResourceInit: nothing can have read a resource
// yet; on a client whose service was up before Kiln loaded, in on_ready). Every reader in the game goes through the
// resource service's slots (key -> handle -> data), which kiln.assets answers: the registries keep the handle and ask
// for the data when their world loads (docs/re/quests.md, "R4").
//
// When the WHOLE build fails, so that nothing of the mods' native content is served (reading the mods' files fails in
// a way that is no one mod's, the build throws, the shared resources do not build, kiln.assets refuses the pack or is
// not there, the hook on ResourceInit is not there), the start stops before any world loads (refuse_start,
// StartStop::Content), as long as an enabled mod ships such content: a world loaded without it drops the mods'
// progress at its next save. One mod's own errors (its manifest entry ok: false, a file of its own that throws when
// read) leave that mod out, and the start goes on (docs/kiln/services/npcs.md).
#include "kiln_mod_files.hpp"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cctype>
#include <filesystem>
#include <set>
#include <tuple>
#include <fstream>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <sstream>
#include <unordered_map>

#include "bootpack.h"
#include "bodyadmit.h"
#include "../assets/bootpack_internal.h"
#include "../content/bootpack_internal.h"
#include "../content/recipe_knowledge.h"
#include "services/kiln_caps.h"
#include "knowledge_internal.h"
#include "questpack.h"
#include "start_stop.h"
#include "game_functions/assets.g.h"
#include "kiln_boot_collector.hpp"
#include "kiln_game_enum.hpp"
#include "services/kiln_assets.h"
#include "services/kiln_content.h"
#include "services/kiln_profile.h"
#include "services/kiln_types.h"
#include "services/kiln_vfx.h"

namespace fs = std::filesystem;

namespace kiln::knowledge {

// The game's quest layouts (questbuild.h Layout), read once all services are loaded (on_ready, a build, the catalog):
// kiln.types by name and sigdb's quests/blob.count. A part that does not read is off with its reason; the builders and
// readers that need it refuse with that reason. A layout already set (a test's fixture) stays.
void ensure_layout() {
    static std::mutex mu;
    std::lock_guard lock(mu);
    if (qb::layout_set()) return;
    qb::LayoutSource src;
    if (const KilnTypesApi* t = kiln::game_enum::types(g_api)) {
        src.field = [t](std::string_view type, std::string_view field, uint64_t* at, uint32_t* size) {
            return kiln::game_enum::field(t, type, field, at, size);
        };
        src.size = [t](std::string_view type) { return kiln::game_enum::type_size(t, type); };
        src.base = [t](std::string_view type) -> std::string {
            KilnTypeInfo ti{}, bi{};
            ti.size = sizeof ti, bi.size = sizeof bi;
            const KilnType* ty = t->type_by_name(KilnStr{type.data(), type.size()});
            if (!ty || t->type_info(ty, &ti) != KILN_OK || !ti.inner || t->type_info(ti.inner, &bi) != KILN_OK) return {};
            return std::string(bi.qualified_name.ptr, bi.qualified_name.len);
        };
        src.value = [t](std::string_view type, std::string_view name) { return kiln::game_enum::value(t, type, name); };
    }
    src.constant = [](std::string_view name, int64_t* value) {
        return g_api->constant(KilnStr{name.data(), name.size()}, value) == KILN_OK;
    };
    qb::Layout l;
    if (!qb::resolve_layout(src, &l))
        for (const uint32_t part : {qb::kPartKnowledge, qb::kPartJournal, qb::kPartNpcs, qb::kPartTemplates, qb::kPartLines,
                                    qb::kPartQueries, qb::kPartEvents, qb::kPartItems})
            if (!l.has(part)) KW("%s: what needs it is off", l.refusal(part).c_str());
    qb::set_layout(l);
    if (!qb::ui_bundle_layout_set()) {
        qb::UiBundleLayout ul;
        KilnBuildInfo bi{sizeof bi};
        g_api->build_info(&bi);
        if (!qb::resolve_ui_bundle_layout(src, &ul) && bi.side == KILN_SIDE_CLIENT)
            KW("custom lore categories: %s (FbUiBundle loreCategories layout did not read)", ul.why.c_str());
        qb::set_ui_bundle_layout(ul);
    }
}

namespace {

namespace gf = kiln::gate::functions;

std::mutex g_mu;
bool g_built = false;
std::string g_manifest = "{\"mods\":[],\"errors\":[]}";
std::unordered_map<std::string, uint32_t> g_names;  // "<mod>:<name>" (lower case) -> knowledge id
const KilnAssetsApi* A = nullptr;
// The shared tables and templates are the bytes beneath with values changed in place and the new data appended past them
// (questbuild.cpp: rebuild_knowledge, rebuild_map, compact_knowledge's retained prefix, grow_array, edit_template): they keep
// the game's layout, so kiln.assets keeps what no layer changed in step with the game's copy, where another mod's writes land
// (kiln_assets.h KILN_ASSET_PUT_GAME_LAYOUT, 0.2.0-dev.32.14; the nyss-points skill points per root and well).
constexpr uint32_t kLayoutOverride = KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT;

// kiln/control/knowledge.fail-build (labs and tests only, never needed in play; read once at the start, loud while
// present): one kind of whole-build failure without a broken game. Its first word: read (the read throws after every
// mod was read, so no one mod's), compile (the build throws), shared (the build cannot read the game's
// GameKnowledgeResource, so the shared resources do not build), assets (the built pack is not given to kiln.assets, as
// when it refuses), hook (the hook on ResourceInit is not installed), late (the build serves as usual; 30 steps after
// the server world's first one the stop is asked for, which must not end the process). Each stops the start only when
// a mod ships such content, as the real failure does.
enum class Fail : uint8_t { None, Read, Compile, Shared, Assets, Hook, Late };
Fail g_fail = Fail::None;
const std::string kFailSwitch = "lab switch kiln/control/knowledge.fail-build";
std::string g_no_hook;              // why the hook on ResourceInit is not there: nothing builds the pack at the resource start
std::vector<std::string> g_served;  // the mods whose content the build served (under g_mu)
std::atomic<uint32_t> g_late_posts{0};

std::wstring widen(const std::string& s) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(n, 0);
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}
std::string read_file(const fs::path& p) {
    std::ifstream f(p, std::ios::binary);
    std::stringstream ss;
    ss << f.rdbuf();
    return ss.str();
}
std::string path_of(int32_t which) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(which, buf, sizeof buf, &n) != KILN_OK) return {};
    return std::string(buf, n);
}

bool res_read(const qb::Guid& g, uint32_t type, const uint8_t** p, size_t* n) {
    KilnAssetKey k{};
    std::memcpy(k.guid, g.b, 16);
    k.type = type;
    const void* data = nullptr;
    size_t len = 0;
    if (A->resource_data(&k, &data, &len) != KILN_OK || !data) return false;
    *p = static_cast<const uint8_t*>(data);
    *n = len;
    return true;
}

// Template names -> GUIDs, built once when a name is first asked for (every TemplateResource's name field).
std::unordered_map<std::string, qb::Guid> g_template_names;
bool template_by_name(const std::string& name, qb::Guid* out) {
    ensure_layout();
    if (g_template_names.empty()) {
        size_t count = 0;
        A->resource_list(qb::kTypeTemplate, nullptr, 0, &count);
        std::vector<KilnAssetKey> keys(count);
        if (count && A->resource_list(qb::kTypeTemplate, keys.data(), keys.size(), &count) == KILN_OK) {
            for (const KilnAssetKey& k : keys) {
                const void* d = nullptr;
                size_t l = 0;
                if (A->resource_data(&k, &d, &l) != KILN_OK || !d) continue;
                qb::Guid g;
                std::memcpy(g.b, k.guid, 16);
                g_template_names.emplace(qb::template_name(static_cast<const uint8_t*>(d), l), g);
            }
        }
    }
    auto it = g_template_names.find(name);
    if (it == g_template_names.end()) return false;
    *out = it->second;
    return true;
}

// Bound the read itself too: a block file can grow after file_size, and must not exhaust the game's memory at startup.
std::string read_block_file(const fs::path& path) {
    std::ifstream file(path, std::ios::binary);
    std::string text;
    char buffer[8192];
    while (file) {
        file.read(buffer, sizeof buffer);
        const size_t n = static_cast<size_t>(file.gcount());
        if (text.size() + n > qb::kMaxBlockFile) return {};
        text.append(buffer, n);
    }
    return file.bad() ? std::string{} : text;
}

// The item each block of a blocks/*.json makes, by the block's name, as a guide page's "itemIcon" says it to the build: the identity
// another loader gave it ("identity"), else its key ("was", or its name), which gives the id Kiln.Blocks gives the item.
void item_blocks_of(const qb::ojson& doc, std::map<std::string, std::string>* out) {
    for (const char* section : {"items", "weapons", "wands", "armor", "cosmetics", "hair", "beards", "bodyParts", "spells", "props", "stations", "containers",
                                "doors", "beds", "seats", "blueprints", "scaledShapes", "buildingMaterials", "terrainMaterials", "buildingTools", "terrainBrushes"}) {
        const auto blocks = doc.find(section);
        if (blocks == doc.end() || !blocks->is_object()) continue;
        for (const auto& [name, b] : blocks->items()) {
            std::string item = "item:" + name;
            if (b.is_object()) {
                if (const auto was = b.find("was"); was != b.end() && was->is_string() && !was->get_ref<const std::string&>().empty()) item = "item:" + was->get<std::string>();
                if (const auto id = b.find("identity"); id != b.end() && id->is_object()) {
                    const auto guid = id->find("legacy"), num = id->find("legacyId");
                    if (guid != id->end() && guid->is_string()) {
                        item = guid->get<std::string>();
                    } else if (num != id->end() && num->is_string()) {
                        item = num->get<std::string>();
                    } else if (num != id->end() && num->is_number_unsigned()) {
                        char hex[16];
                        std::snprintf(hex, sizeof hex, "0x%08x", static_cast<unsigned>(num->get<uint64_t>()));
                        item = hex;
                    }
                }
            }
            (*out)[name] = item;
        }
    }
}

// The pages' "itemIcon" of the guide blocks: an item block of this mod by its name, plain or as "<mod>:<name>", becomes what
// questpack.cpp's parse_item_icon reads. Anything else stays as it is written.
void guide_item_icons(const std::string& mod, const std::map<std::string, std::string>& items, qb::ojson* doc) {
    const auto guides = doc->find("guides");
    if (guides == doc->end() || !guides->is_object()) return;
    for (auto& guide : *guides) {
        const auto pages = guide.is_object() ? guide.find("pages") : guide.end();
        if (!guide.is_object() || pages == guide.end() || !pages->is_array()) continue;
        for (qb::ojson& page : *pages) {
            const auto icon = page.is_object() ? page.find("itemIcon") : page.end();
            if (!page.is_object() || icon == page.end() || !icon->is_string()) continue;
            std::string name = icon->get<std::string>();
            if (name.rfind(mod + ":", 0) == 0) name.erase(0, mod.size() + 1);
            if (const auto it = items.find(name); it != items.end()) *icon = it->second;
        }
    }
}

// The NPC blocks of a mod's blocks/*.json ("npcs"), in the quests' file format, so the game builds them at the first start: what Kiln.Blocks'
// NpcCompiler.NpcFile writes for an NPC block, the same ids (UUIDv5 of <mod>:npc:<name>, <mod>:item:<name>.tool) and the same body premades.
// An NPC block written in code is not visible here: Kiln.Blocks writes it to the data folder, and the game builds it from the next start.
qb::ojson npcs_from_blocks(const std::string& mod, const std::vector<qb::ojson>& docs, bool* authored_body = nullptr,
                           std::string* body_refusal = nullptr, std::vector<std::string>* refused_bodies = nullptr,
                           std::vector<qb::ModInput::SkippedBody>* skipped_bodies = nullptr) {
    struct Premade {
        const char *key, *tmpl, *workshop, *tool;
    };
    static const Premade kBodies[] = {
        {"fisher", "NPC_Workshop_Fisher_Trader", "0xc4acc104", "NPC_Townsfolk_Male_Villager_08_fisher_Trader"},
        {"villager", "NPC_Workshop_Fisher_Trader", "0xc4acc104", "NPC_Townsfolk_Male_Villager_08_fisher_Trader"},
        {"vukah", "Enemy_Vukah_Melee", "", ""},
        {"scavenger", "Enemy_Scavenger_Melee01", "", ""},
    };
    std::map<std::string, qb::ojson> bodies;
    // 16f: the parts of an authored body as the cooker resolves them (later files win), for its admission
    qb::ojson body_blocks = qb::ojson::object(), animation_blocks = qb::ojson::object(), motion_blocks = qb::ojson::object();
    for (const qb::ojson& d : docs) {
        if (d.contains("bodies") && d["bodies"].is_object())
            for (const auto& [k, v] : d["bodies"].items()) bodies[k] = v, body_blocks[k] = v;
        if (d.contains("animations") && d["animations"].is_object())
            for (const auto& [k, v] : d["animations"].items()) animation_blocks[k] = v;
        if (d.contains("npcMotions") && d["npcMotions"].is_object())
            for (const auto& [k, v] : d["npcMotions"].items()) motion_blocks[k] = v;
    }
    // a body: a premade's key, a "bodies" block by name, or one inline; "like" starts from a premade
    struct Body {
        std::string tmpl, workshop, tool;
        bool own = false;
    };
    const auto premade = [&](const std::string& key, Body* b) {
        for (const Premade& p : kBodies)
            if (key == p.key) {
                b->tmpl = p.tmpl, b->workshop = p.workshop, b->tool = p.tool;
                return true;
            }
        return false;
    };
    const auto body_of = [&](const qb::ojson& v, Body* b) {
        const qb::ojson* o = &v;
        if (v.is_string()) {
            if (premade(v.get<std::string>(), b)) return true;
            auto it = bodies.find(v.get<std::string>());
            if (it == bodies.end()) return false;
            o = &it->second;
        }
        if (!o->is_object()) return false;
        b->own = o->contains("model");  // even a malformed premade reference makes the whole pack body-dependent
        if (b->own) {
            // 16f: an authored roster body is built on the one verified chassis; its workshop and tool default to the Fisher's
            premade("fisher", b);
            const auto is = [&](const char* key, std::initializer_list<const char*> allowed) {
                if (!o->contains(key)) return true;
                const qb::ojson& v = (*o)[key];
                return v.is_string() && std::any_of(allowed.begin(), allowed.end(), [&](const char* a) { return v.get_ref<const std::string&>() == a; });
            };
            if (!is("template", {qb::kBodyChassis}) || !is("like", {"fisher", "villager"})) return false;
            for (auto [key, field] : {std::pair{"workshop", &b->workshop}, std::pair{"tool", &b->tool}})
                if (o->contains(key) && (*o)[key].is_string()) *field = (*o)[key].get<std::string>();
            return true;
        }
        if (o->contains("like") && (*o)["like"].is_string() && !premade((*o)["like"].get<std::string>(), b)) return false;
        for (auto [key, field] : {std::pair{"template", &b->tmpl}, std::pair{"workshop", &b->workshop}, std::pair{"tool", &b->tool}})
            if (o->contains(key) && (*o)[key].is_string()) *field = (*o)[key].get<std::string>();
        return !b->tmpl.empty();
    };
    qb::ojson out = qb::ojson::object();
    for (const qb::ojson& d : docs) {
        if (!d.contains("npcs") || !d["npcs"].is_object()) continue;
        for (const auto& [name, n] : d["npcs"].items()) {
            if (!n.is_object()) continue;
            Body b;
            const bool resolved = n.contains("body") && body_of(n["body"], &b);
            // 16f: a model body without its animation or its motions is no authored roster body: the cook keeps such a legacy model on
            // its eager path and Kiln.Blocks refuses the block (it says what is wrong). Only that NPC is left out, as before 16f.
            if (b.own && resolved) {
                const qb::ojson spec = qb::bodyadmit::resolve_spec(mod, n, body_blocks, animation_blocks, motion_blocks);
                if (!spec.is_null() && (!spec["animation"].is_object() || !spec["motions"].is_object())) {
                    const std::string reason = "npcs." + name + ": its body names a model but no " +
                        (spec["animation"].is_object() ? "motions" : "animation") + ": not an authored roster body, so this NPC is not built";
                    KW("native: %s: %s (Kiln.Blocks says what is wrong)", mod.c_str(), reason.c_str());
                    if (skipped_bodies) skipped_bodies->push_back({name, n.contains("was") && n["was"].is_string() ? n["was"].get<std::string>() : name, reason});
                    continue;
                }
            }
            if (authored_body && (b.own || n.contains("motions"))) *authored_body = true;
            if (b.own && !resolved && body_refusal) {
                if (body_refusal->empty()) *body_refusal = "npcs." + name + ".body: an authored roster body uses the Fisher/Villager chassis only";
                if (refused_bodies) refused_bodies->push_back(name);  // left out below: its status row still says why
            }
            if (!n.contains("name") || !n["name"].is_string() || !resolved) continue;  // Kiln.Blocks says what is wrong
            const std::string key = n.contains("was") && n["was"].is_string() ? n["was"].get<std::string>() : name;
            const std::string clone = qb::guid_text(qb::derive_guid(mod, "npc", key));
            qb::ojson o = {{"template", b.tmpl}, {"clone", {{"guid", clone}, {"name", "Kiln_" + mod + "_" + key}}}};
            if (n.contains("combat") && !n["combat"].is_null()) o["combat"] = n["combat"];
            if (b.own) {
                // 16f: admitted at the build against this machine's cook (bodyadmit.cpp), never published as it stands
                const qb::ojson spec = qb::bodyadmit::resolve_spec(mod, n, body_blocks, animation_blocks, motion_blocks);
                if (spec.is_null()) continue;
                o["body"] = {{"block", name}, {"spec", spec}};
            }
            qb::ojson names = {{"en", n["name"]}};
            if (n.contains("names") && n["names"].is_object())
                for (const auto& [lang, text] : n["names"].items()) names[lang] = text;
            o["names"] = names;
            if (n.contains("talk") && n["talk"].is_string()) o["dialogue"] = n["talk"];
            const qb::ojson roster = n.value("roster", qb::ojson());
            if (roster.is_object() && roster.contains("description")) o["description"] = {{"en", roster["description"]}};
            if (n.contains("place") && n["place"].is_object()) {
                const qb::ojson& p = n["place"];
                const auto flag = [&p](const char* k, bool otherwise) { return p.contains(k) && p[k].is_boolean() ? p[k].get<bool>() : otherwise; };
                qb::ojson po = {{"once", flag("once", true)}, {"unlock", false}};
                if (p.contains("at")) po["at"] = p["at"];
                else po["near"] = "player";
                if (p.contains("distance")) po["distance"] = p["distance"];
                po["inBase"] = flag("inBase", true);  // an NPC block is friendly: a base is fine unless it says no
                if (flag("exact", false)) po["exact"] = true;
                o["place"] = po;
            }
            if (roster.is_object() && !b.tool.empty()) {
                const bool own_ws = roster.contains("ownWorkshop") && roster["ownWorkshop"].is_boolean() && roster["ownWorkshop"].get<bool>();
                if (own_ws && roster.contains("workshop") && !roster["workshop"].is_null()) continue;  // Kiln.Blocks says what is wrong
                qb::ojson refs = {{"equipment.placedEntity", clone}};
                if (roster.contains("previewModel") && roster["previewModel"].is_string()) {
                    const std::string pm = roster["previewModel"].get<std::string>();
                    std::string low = pm;
                    for (char& ch : low) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
                    const bool gltf = (low.size() > 4 && low.compare(low.size() - 4, 4, ".glb") == 0) ||
                                      (low.size() > 5 && low.compare(low.size() - 5, 5, ".gltf") == 0);
                    qb::Guid parsed;
                    if (pm.rfind("item:", 0) == 0 && pm.size() > 5) {
                        std::string rest = pm.substr(5);
                        const size_t first = rest.find_first_not_of(" \t\r\n");
                        if (first != std::string::npos) {
                            rest = rest.substr(first, rest.find_last_not_of(" \t\r\n") - first + 1);
                            const std::string spec = "item:" + rest;
                            refs["equipment.cursorModel"] = spec;
                            refs["equipment.cursorSkinnedModel"] = rest.find('.') == std::string::npos ? spec : std::string("none");
                        }
                    } else if (qb::parse_guid(pm, &parsed) && !parsed.zero()) {
                        refs["equipment.cursorModel"] = qb::guid_text(parsed);
                        refs["equipment.cursorSkinnedModel"] = "none";
                    } else if (gltf) {
                        // Matches CosmeticCompiler.WornModelGuid(mod, file): <mod>:model:<path without extension, '/'-normalized>
                        std::string norm = pm;
                        for (char& ch : norm)
                            if (ch == '\\') ch = '/';
                        const bool rooted = norm.empty() || norm[0] == '/' || (norm.size() >= 2 && norm[1] == ':');
                        if (!rooted && norm.find("..") == std::string::npos) {
                            const size_t dot = norm.rfind('.');
                            const size_t slash = norm.rfind('/');
                            const std::string stem = (dot != std::string::npos && (slash == std::string::npos || dot > slash)) ? norm.substr(0, dot) : norm;
                            refs["equipment.cursorModel"] = qb::guid_text(qb::derive_guid(mod, "model", stem));
                            refs["equipment.cursorSkinnedModel"] = "none";
                        }
                    }
                }
                qb::ojson ro = {{"summonItem",
                                 {{"guid", qb::guid_text(qb::derive_guid(mod, "item", key + ".tool"))},
                                  {"name", mod + "." + key + ".tool"},
                                  {"base", b.tool},
                                  {"texts", {{"en", {{"caption", roster.value("summonTool", n["name"])}}}}},
                                  {"refs", std::move(refs)}}}};
                if (roster.contains("unlockedBy")) ro["unlock"] = roster["unlockedBy"];
                if (roster.contains("roamingRange")) ro["roamingRange"] = roster["roamingRange"];
                if (own_ws) {
                    ro["workshop"] = "workshop:" + qb::guid_text(qb::derive_guid(mod, "npc-workshop", key));
                } else if (roster.contains("workshop") && roster["workshop"].is_string()) {
                    ro["workshop"] = roster["workshop"].get<std::string>();
                } else if (!b.workshop.empty()) {
                    ro["workshop"] = b.workshop;
                }
                if (roster.contains("profession") && (roster["profession"].is_string() || roster["profession"].is_object()))
                    ro["workshopLabel"] = roster["profession"];
                o["roster"] = ro;
            }
            out[key] = o;
        }
    }
    return out;
}

// Every enabled mod of the load order with a quests/ folder, as kiln.assets finds its assets.json. `boot`: a boot generation's prepare
// (chapter 08): a mod it excludes is left out, and each mod's OnBoot documents (the quests file's format) follow its own files and blocks,
// before what its code defined at an earlier start.
// A conservative check for what compile_pack treats as native, without building or reading the game's resources.
// Chat quests, unbound/chat dialogues and plain game-NPC placement need no rebuilt resources. Auto topics can only
// come from native quests (already caught below). Keep clone/roster entries and qualified dialogue references native,
// as compile_pack does, even when their own compilation might fail. Only object sections are read by the compiler.
bool ships(const qb::ModInput& m) {
    const auto section = [](const qb::ojson& d, const char* key) -> const qb::ojson& {
        static const qb::ojson empty = qb::ojson::object();
        const auto it = d.find(key);
        return it != d.end() && it->is_object() ? *it : empty;
    };
    std::map<std::string, const qb::ojson*> dialogues;
    for (const qb::ojson& d : m.documents) {
        if (!section(d, "knowledge").empty()) return true;
        if (!section(d, "guides").empty()) return true;
        for (const auto& [name, q] : section(d, "quests").items()) {
            (void)name;
            if (!q.is_object()) continue;
            const auto journal = q.find("journal");
            if (journal == q.end() || !journal->is_string() || journal->get_ref<const std::string&>() != "chat") return true;
        }
        // The last definition of a dialogue wins, including code/boot documents after the mod's files.
        for (const auto& [name, dialogue] : section(d, "dialogues").items()) dialogues[name] = &dialogue;
    }
    std::set<std::string> npc_names;  // compile_pack keeps the first object definition of an NPC
    for (const qb::ojson& d : m.documents)
        for (const auto& [name, n] : section(d, "npcs").items()) {
            if (!n.is_object() || !npc_names.insert(name).second) continue;
            if (n.contains("clone") || n.contains("roster")) return true;
            const auto ref = n.find("dialogue");
            if (ref == n.end() || !ref->is_string()) continue;
            const std::string& id = ref->get_ref<const std::string&>();
            if (id.find(':') != std::string::npos) return true;
            const auto dialogue = dialogues.find(id);
            if (dialogue == dialogues.end()) continue;
            const auto native = dialogue->second->find("native");
            if (native == dialogue->second->end() || !native->is_boolean() || native->get<bool>()) return true;
        }
    return false;
}

// One mod's files that throw when read (a kiln.mod.json field of the wrong type, say) are that mod's error: it is left out
// and named, the others are read; a required boot participant is refused through kiln.boot by name. What can still throw
// out of here is no one mod's: listing the profile's mods or the mods folder (an allocation failure, a path that does
// not convert), and the lab switch "read": the whole read failed then.
void collect_mods(std::vector<qb::ModInput>* mods, bool client, const kiln::boot::Input* boot = nullptr) {
    std::string current;  // the id of the mod being read, once its kiln.mod.json said it
    auto one = [&](const std::string& dir) {
        std::error_code ec;
        const fs::path base(widen(dir));
        const bool package = kiln::mod_files::package_content(g_api, base);
        const auto allowed = [&](const fs::path& path) { return !package || kiln::mod_files::plain_package_path(base, path); };
        const fs::path qdir = base / L"quests";
        if (!allowed(base / L"kiln.mod.json")) return;
        const qb::ojson mf = qb::ojson::parse(read_file(base / L"kiln.mod.json"), nullptr, false, true);
        if (mf.is_discarded() || !mf.is_object() || !mf.contains("id") || !mf["id"].is_string()) {
            if (fs::is_directory(qdir, ec)) KW("native: %s has quests/ but no readable kiln.mod.json: skipped", dir.c_str());
            return;
        }
        // a required participant prepares strictly (kiln_boot_collector.hpp, entry_error): a file of its own that cannot be read or is not
        // JSON refuses it; another mod's is logged and skipped as it always was
        const std::string mod_id = mf["id"].get<std::string>();
        current = mod_id;
        const auto strict = [&](const std::string& key, const std::string& why) {
            kiln::boot::entry_error(boot, mod_id, "knowledge", key, "kiln.knowledge: " + key + ": " + why);
        };
        if (boot && boot->out(mf["id"].get<std::string>())) {
            KI("native: %s is out of the boot generation: its quests and NPCs are not built", mf["id"].get_ref<const std::string&>().c_str());
            return;
        }
        std::vector<std::pair<std::string, qb::ojson>> boot_docs;
        if (boot)
            for (const auto& b : boot->docs("knowledge", mf["id"].get<std::string>())) {
                if (!b.document.is_object())  // a document this collector cannot read refuses its mod (kiln.boot drops it, or stops the start)
                    throw kiln::boot::Refusal(mf["id"].get<std::string>(), "knowledge", b.key, "kiln.knowledge: a boot document is not a quests file (a JSON object)");
                boot_docs.emplace_back("boot:" + b.key, qb::ojson::parse(b.document.dump(), nullptr, false));
            }
        // what the mod defined in code at an earlier start (Kiln.Quests/Native/NativeExport.cs)
        const fs::path code = fs::path(widen(path_of(KILN_PATH_DATA))) / L"kiln-quests" / L"native" / widen(mf["id"].get<std::string>() + ".json");
        // the NPC blocks it defined (Kiln.Blocks, Npc/NpcCompiler.cs), kept beside it so that a redeploy of the mod keeps them; the mod's own files win
        const fs::path npc_blocks = fs::path(code).replace_filename(widen(mf["id"].get<std::string>() + ".blocks.json"));
        // the NPC blocks of its data files: built at the first start, from the mod's folder (read only)
        std::vector<qb::ojson> block_docs;
        // the quest and dialogue blocks ("quests", "dialogues"): the quests' file format, key for key as far as the build reads it (a block's rewards are a bundle that
        // no key here reads, and its actions and conditions are the file's), so they are built at the first start from the mod's folder like the NPC blocks. Kiln.Blocks
        // leaves what it read from a data file out of the file it writes for code (Kiln.Quests Native/NativeExport.cs), so nothing is built twice. One document per
        // file, named for messages ("blocks/<file>.json"), in name order.
        std::vector<std::pair<std::string, qb::ojson>> block_quests;
        {
            std::vector<fs::path> paths;
            if (allowed(base / L"blocks")) for (auto it = fs::directory_iterator(base / L"blocks", ec); !ec && it != fs::directory_iterator(); it.increment(ec))
                if (it->path().extension() == L".json") paths.push_back(it->path());
            std::sort(paths.begin(), paths.end());
            std::vector<qb::ojson> bodies;
            std::map<std::string, std::string> item_blocks;  // the mod's item blocks, for a guide page's "itemIcon"
            for (const fs::path& path : paths) {
                const std::u8string u = path.filename().u8string();
                const std::string label = "blocks/" + std::string(u.begin(), u.end());
                const uintmax_t size = fs::file_size(path, ec);
                qb::ojson d = !allowed(path) || ec || size > qb::kMaxBlockFile ? qb::ojson(qb::ojson::value_t::discarded) : qb::parse_blocks_json(read_block_file(path));
                ec.clear();
                if (d.is_discarded() || !d.is_object()) {
                    KW("native: %s: %s: not read (not a JSON object, over 16 MiB, or nested deeper than %d): its quests, dialogues and NPCs are not built at start",
                       mf["id"].get_ref<const std::string&>().c_str(), label.c_str(), qb::kMaxBlockDepth);
                    strict(label, "not read (it cannot be read, is not a JSON object, is over 16 MiB, or is nested deeper than " +
                                      std::to_string(qb::kMaxBlockDepth) + ")");
                    continue;
                }
                item_blocks_of(d, &item_blocks);
                qb::ojson q = qb::ojson::object();
                for (const char* key : {"quests", "dialogues", "guides"})
                    if (d.contains(key) && d[key].is_object() && !d[key].empty()) q[key] = d[key];
                if (!q.empty()) {
                    q["format"] = 1;
                    block_quests.emplace_back(label, std::move(q));
                }
                if (d.contains("npcs")) block_docs.push_back(std::move(d));
                else if (d.contains("bodies") || d.contains("animations") || d.contains("npcMotions")) bodies.push_back(std::move(d));
            }
            for (auto& entry : block_quests) guide_item_icons(mf["id"].get<std::string>(), item_blocks, &entry.second);
            // bodies a block names may be in any of the files
            if (!block_docs.empty())
                for (qb::ojson& b : bodies) block_docs.push_back(std::move(b));
            // an NPC block with "was" is that NPC in the build (npcs_from_blocks) and in the engine (QuestCompiler.Npc): a quest or dialogue block names it by its block name
            std::map<std::string, std::string> renamed;
            for (const qb::ojson& d : block_docs)
                if (d.contains("npcs") && d["npcs"].is_object())
                    for (const auto& [name, n] : d["npcs"].items())
                        if (n.is_object() && n.contains("was") && n["was"].is_string() && n["was"].get_ref<const std::string&>() != name) renamed[name] = n["was"].get<std::string>();
            if (!renamed.empty()) {
                // depth is bounded by parse_blocks_json
                const std::function<void(qb::ojson&)> rename = [&](qb::ojson& j) {
                    if (j.is_array())
                        for (qb::ojson& x : j) rename(x);
                    if (!j.is_object()) return;
                    for (auto& [k, v] : j.items()) {
                        if (v.is_string() && (k == "giver" || k == "near" || k == "to" || k == "npc" || k == "bindNpc")) {
                            auto r = renamed.find(v.get<std::string>());
                            if (r != renamed.end()) v = r->second;
                        } else {
                            rename(v);
                        }
                    }
                };
                for (auto& [label, d] : block_quests) rename(d);
            }
        }
        ec.clear();
        bool authored_body = false;
        std::string body_refusal;
        std::vector<std::string> refused_bodies;
        std::vector<qb::ModInput::SkippedBody> skipped_bodies;
        const qb::ojson block_npcs = block_docs.empty() ? qb::ojson::object()
                                                        : npcs_from_blocks(mf["id"].get<std::string>(), block_docs, &authored_body, &body_refusal,
                                                                           &refused_bodies, &skipped_bodies);
        const fs::path body_manifest = base / L"assets" / L"cooked" / L"npc-bodies.v1.json";
        if (fs::exists(body_manifest, ec)) {
            const auto bundle = qb::parse_blocks_json(read_block_file(body_manifest));
            authored_body = authored_body || !bundle.is_object() || !bundle.contains("bodies") || !bundle["bodies"].is_object() || !bundle["bodies"].empty();
        }
        // the recipes and items kiln.content registered for it at an earlier start (content/recipe_knowledge.h): Kiln's own record,
        // never this mod's error. Whatever the side: a recipe or item registered in this game's worlds is on this side. Bounded
        // (recipe_knowledge.h read, parse); nothing about it throws out of here (one(): a throw would leave the mod's own native
        // content out, and refuse a required boot participant).
        std::vector<uint32_t> recipes, items;
        try {
            const fs::path rec = fs::path(code).replace_filename(widen(kiln::recipe_knowledge::file_name(mf["id"].get<std::string>())));
            if (fs::exists(rec, ec)) {
                std::set<uint32_t> ids, item_ids;
                std::string text;
                if (!kiln::recipe_knowledge::read(rec, &text) || !kiln::recipe_knowledge::parse(text, &ids, &item_ids))
                    KW("native: %s: %s is not Kiln's recipe record (unreadable, damaged or over %zu bytes): skipped (the mod's recipes and items keep the "
                       "\"new\" marks until Kiln writes it again)",
                       mf["id"].get_ref<const std::string&>().c_str(), kiln::recipe_knowledge::file_name(mf["id"].get<std::string>()).c_str(),
                       kiln::recipe_knowledge::kMaxFileBytes);
                recipes.assign(ids.begin(), ids.end());
                items.assign(item_ids.begin(), item_ids.end());
            }
        } catch (const std::exception& e) {
            recipes.clear();
            items.clear();
            KW("native: %s: Kiln's recipe record could not be read (%s): skipped (the mod's recipes and items keep the \"new\" marks)",
               mf["id"].get_ref<const std::string&>().c_str(), e.what());
        }
        ec.clear();
        const std::string side = mf.value("side", "both");
        const bool other_side = (side == "server" && client) || (side == "client" && !client);
        if (other_side || (!authored_body && skipped_bodies.empty() && !fs::is_directory(qdir, ec) && !fs::exists(code, ec) &&
                           !fs::exists(npc_blocks, ec) && block_npcs.empty() && block_quests.empty() && boot_docs.empty())) {
            if ((!recipes.empty() || !items.empty()) && std::none_of(mods->begin(), mods->end(), [&](const qb::ModInput& x) { return x.id == mf["id"].get<std::string>(); })) {
                qb::ModInput only;  // nothing native of its own here: only its recipes' and items' knowledge
                only.id = mf["id"].get<std::string>();
                only.dir = dir;
                only.recipes = std::move(recipes);
                only.items = std::move(items);
                mods->push_back(std::move(only));
            }
            return;
        }
        qb::ModInput m;
        m.id = mf["id"].get<std::string>();
        // Match Manifest.cs: omitted/null side defaults to server (clients: none); only explicit side: both defaults clients to mod.
        const bool explicit_both = mf.contains("side") && mf["side"].is_string() && mf["side"].get_ref<const std::string&>() == "both";
        const bool clients_mod = !mf.contains("clients") || mf["clients"].is_null() ||
                                 (mf["clients"].is_string() && mf["clients"].get_ref<const std::string&>() == "mod");
        m.shared_npcs = explicit_both && clients_mod;
        m.recipes = std::move(recipes);
        m.items = std::move(items);
        m.authored_body = authored_body;
        m.dir = dir;
        m.body_refusal = body_refusal;
        m.refused_bodies = refused_bodies;
        m.skipped_bodies = std::move(skipped_bodies);
        if (mf.contains("dependencies")) {
            const auto& dependencies = mf["dependencies"];
            if (dependencies.is_object()) {
                for (const auto& [id, value] : dependencies.items())
                    if (id != "kiln" && !(value.is_object() && value.value("optional", false))) m.required_mods.push_back(id);
            } else if (dependencies.is_array()) {
                for (const auto& value : dependencies)
                    if (value.is_object() && value.contains("id") && value["id"].is_string() && !value.value("optional", false) && value["id"] != "kiln")
                        m.required_mods.push_back(value["id"].get<std::string>());
            }
        }
        for (const auto& existing : *mods)
            if (existing.id == m.id) return;
        std::vector<fs::path> files, generated;
        if (allowed(qdir)) for (auto it = fs::directory_iterator(qdir, ec); !ec && it != fs::directory_iterator(); it.increment(ec))
            if (it->path().extension() == L".json") files.push_back(it->path());
        if (allowed(qdir / L"generated")) for (auto it = fs::directory_iterator(qdir / L"generated", ec); !ec && it != fs::directory_iterator(); it.increment(ec))
            if (it->path().extension() == L".json") generated.push_back(it->path());
        std::sort(files.begin(), files.end());
        std::sort(generated.begin(), generated.end());
        files.insert(files.end(), generated.begin(), generated.end());
        ec.clear();
        const size_t own_files = files.size();
        if (fs::exists(npc_blocks, ec)) files.push_back(npc_blocks);
        if (fs::exists(code, ec)) files.push_back(code);
        const bool has_blocks = !block_npcs.empty() || !block_quests.empty();
        const auto push_blocks = [&]() {
            if (!block_npcs.empty()) {
                m.block_files.insert(m.documents.size());
                m.documents.push_back(qb::ojson{{"format", 1}, {"npcs", block_npcs}});
                m.files.push_back("blocks/*.json");
            }
            for (auto& [label, d] : block_quests) {
                m.documents.push_back(std::move(d));
                m.files.push_back(label);
            }
            for (auto& [label, d] : boot_docs) {
                if (d.is_discarded() || !d.is_object()) {
                    KW("native: %s: %s is not a JSON object: skipped", m.id.c_str(), label.c_str());
                    continue;
                }
                m.documents.push_back(std::move(d));
                m.files.push_back(label);
            }
        };
        const bool has_blocks_or_boot = has_blocks || !boot_docs.empty();
        for (size_t i = 0; i < files.size(); ++i) {
            // the mod's own quests files first (they win), then its NPC, quest and dialogue blocks, then (a boot generation) what its OnBoot
            // staged, then what its code defined at an earlier start
            if (i == own_files && has_blocks_or_boot) push_blocks();
            const fs::path& f = files[i];
            const std::string name = reinterpret_cast<const char*>(f.filename().u8string().c_str());
            std::ifstream probe;
            if (i >= own_files || allowed(f)) probe.open(f, std::ios::binary);
            const bool readable = static_cast<bool>(probe) && probe.is_open();
            qb::ojson doc = readable ? qb::ojson::parse(read_file(f), nullptr, false, true) : qb::ojson(qb::ojson::value_t::discarded);
            if (i < own_files && doc.is_object() && doc.contains("npcs") && doc["npcs"].is_object())
                for (auto& [npc_name, npc] : doc["npcs"].items()) {
                    if (!npc.is_object() || !npc.contains("body") || !npc["body"].is_object()) continue;
                    // 16f: an authored body is an NPC block; a quests file never names cooked body ids itself
                    if (npc["body"].contains("model") && m.body_refusal.empty())
                        m.body_refusal = "quests/" + name + ": npcs." + npc_name + ".body: an authored roster body is an NPC block in blocks/*.json";
                    if (!npc["body"].contains("model")) npc.erase("body");  // never read before 16f: still not read
                }
            if (doc.is_discarded() || !doc.is_object()) {
                KW("native: %s/%s %s: skipped", m.id.c_str(), name.c_str(), readable ? "is not valid JSON" : "cannot be read");
                // the mod's own quests files (quests/ and quests/generated/); what Kiln kept from its code is Kiln's data
                if (i < own_files) strict((i < own_files - generated.size() ? "quests/" : "quests/generated/") + name, readable ? "not valid JSON" : "cannot be read");
                continue;
            }
            if (i >= own_files && f == npc_blocks) m.block_files.insert(m.documents.size());
            m.documents.push_back(std::move(doc));
            m.files.push_back(reinterpret_cast<const char*>(f.filename().u8string().c_str()));
        }
        if (files.size() == own_files && has_blocks_or_boot) push_blocks();
        for (const auto& document : m.documents)
            if (document.contains("npcs") && document["npcs"].is_object())
                for (const auto& [name, npc] : document["npcs"].items())
                    if (npc.is_object() && npc.contains("body") && npc["body"].is_object() && npc["body"].contains("model")) m.authored_body = true;
        const qb::ojson audio = qb::ojson::parse(allowed(base / L"assets" / L"cooked" / L"audio.json") ? read_file(base / L"assets" / L"cooked" / L"audio.json") : "", nullptr, false, true);
        if (!audio.is_discarded()) m.audio = audio;
        const qb::ojson cook = qb::ojson::parse(allowed(base / L"assets" / L"cook.json") ? read_file(base / L"assets" / L"cook.json") : "", nullptr, false, true);
        if (!cook.is_discarded() && cook.is_object()) m.guid_namespace = cook.value("guidNamespace", "");
        else if (fs::exists(base / L"assets" / L"cook.json", ec)) strict("assets/cook.json", "not valid JSON (its \"guidNamespace\" names the mod's GUIDs)");
        mods->push_back(std::move(m));
    };
    const auto read_one = [&](const std::string& dir) {
        current.clear();
        try {
            one(dir);
        } catch (const kiln::boot::Refusal&) {
            throw;  // a required participant's own file: kiln.boot refuses that mod (prepare_boot)
        } catch (const std::exception& e) {
            if (current.empty()) {
                const std::u8string u = fs::path(widen(dir)).filename().u8string();
                current = std::string(u.begin(), u.end());
            }
            KW("native: %s: reading its files failed (%s): its quests, dialogues and NPCs are not built; the other mods' are",
               current.c_str(), e.what());
            kiln::boot::entry_error(boot, current, "knowledge", "", std::string("kiln.knowledge: reading its files failed (") + e.what() + ")");
        }
    };
    std::vector<std::string> content_dirs;
    if (kiln::mod_files::read_strings(g_api, content_dirs)) {
        for (const auto& dir : content_dirs) read_one(dir);
    } else {
        const auto* prof = static_cast<const KilnProfileApi*>(g_api->service(KilnStr{"kiln.profile", 12}, 1));
        bool scan_dropins = true;
        if (prof && prof->header.size >= KILN_PROFILE_API_V1_SIZE) {
            const uint32_t n = prof->count(KILN_PROFILE_KIND_KILN);
            for (uint32_t i = 0; i < n; ++i) {
                KilnProfileMod m{sizeof m};
                if (prof->get(KILN_PROFILE_KIND_KILN, i, &m) == KILN_OK && m.enabled) read_one(std::string(m.path.ptr, m.path.len));
            }
            if (prof->mode() == KILN_PROFILE_ACTIVE || prof->mode() == KILN_PROFILE_ONCE)
                scan_dropins = (prof->dropins() & (1u << KILN_PROFILE_KIND_KILN)) != 0;
        }
        if (scan_dropins) {
            const std::string root = path_of(KILN_PATH_MODS);
            std::error_code ec;
            std::vector<fs::path> dirs;
            for (auto it = fs::directory_iterator(widen(root), ec); !ec && it != fs::directory_iterator(); it.increment(ec))
                if (it->is_directory(ec) && !fs::exists(it->path() / L".disabled", ec)) dirs.push_back(it->path());
            std::sort(dirs.begin(), dirs.end());
            for (const fs::path& d : dirs) {
                const std::u8string u = d.u8string();
                read_one(std::string(u.begin(), u.end()));
            }
        }
    }
    // the lab switch: a read that fails after every mod was read, so no one mod's (only when a mod ships such content)
    if (g_fail == Fail::Read && std::any_of(mods->begin(), mods->end(), ships)) throw std::runtime_error(kFailSwitch + ": read");
}

bool put_resource(const char* what, const qb::Guid& g, uint32_t type, const qb::Bytes& data, uint32_t flags) {
    if (data.empty()) return true;
    if (g_fail == Fail::Assets) {
        KW("native: %s (%s, %zu bytes): not given to kiln.assets (%s: assets), as when it refuses it", what, qb::guid_text(g).c_str(),
           data.size(), kFailSwitch.c_str());
        return false;
    }
    KilnAssetKey k{};
    std::memcpy(k.guid, g.b, 16);
    k.type = type;
    const KilnResult r = A->resource_put(g_owner, &k, data.data(), data.size(), flags);
    if (r != KILN_OK) KW("native: %s (%s, %zu bytes): kiln.assets refused it (%d)", what, qb::guid_text(g).c_str(), data.size(), r);
    return r == KILN_OK;
}

// A boot generation's part of kiln.knowledge (chapter 08): the mods' inputs, read in prepare; the build (it needs the game's own
// resources) runs when the resource service is up, from the published plan.
struct BootPlan {
    std::vector<qb::ModInput> mods;
    std::set<std::string> required;  // participants whose boot content is required: a build that leaves theirs out stops the start
    bool built_early = false;  // the resource service was up at prepare (a client that loaded Kiln late): built then
};
bool g_boot = false;  // this process has a boot generation: the build takes the published plan's mods

// A required boot mod whose native quests, knowledge or NPCs the build left out, and why (the first error).
struct LeftOut {
    std::string mod, why;
};

// The start must not go on: the caller stops it once g_mu is released (refuse_start).
struct Stop {
    bool set = false;
    StartStop kind = StartStop::Roster;
    std::string why;
    std::vector<std::string> mods;
};

// The mods that ship native quests, knowledge or NPCs (ships). An empty input never stops anything.
std::vector<std::string> shipping(const std::vector<qb::ModInput>& mods) {
    std::vector<std::string> ids;
    for (const qb::ModInput& m : mods)
        if (ships(m)) ids.push_back(m.id);
    return ids;
}
// The mods whose content the build was to serve: the manifest's entries that came out whole (ok).
std::vector<std::string> built(const qb::ojson& manifest_mods) {
    std::vector<std::string> ids;
    for (const auto& e : manifest_mods)
        if (e.is_object() && e.value("ok", false) && e.contains("id") && e["id"].is_string()) ids.push_back(e["id"].get<std::string>());
    return ids;
}
// The whole build failed and nothing of the mods' native content is served: the start stops when `mods` (those whose
// content is involved) is not empty. A stop set first (the roster's) stays.
void whole_stop(Stop* stop, const std::string& why, const std::vector<std::string>& mods) {
    if (!stop || stop->set || mods.empty()) return;
    *stop = Stop{true, StartStop::Content, why, mods};
}
bool client_side() {
    KilnBuildInfo bi{sizeof bi};
    g_api->build_info(&bi);
    return bi.side == KILN_SIDE_CLIENT;
}
// Without a boot generation, for a stop that comes instead of the build: the mods that ship such content (a read that
// throws keeps the mods read before it).
std::vector<std::string> shipping_now() {
    std::vector<qb::ModInput> mods;
    try {
        collect_mods(&mods, client_side());
    } catch (const std::exception& e) {
        KW("native: reading the mods' quest files failed: %s", e.what());
    }
    return shipping(mods);
}


// No new service/epoch table: the startup thread uses the existing ResourceInit/OnBoot before-world boundary.
// This is not an epoch protecting independently started native-plugin workers.
std::map<std::string, KilnOwner> g_pack_owners;
std::vector<qb::bootpack::Applied> g_pack_applied;
bool g_pack_used = false;
Stop g_pack_failure;  // a failed abort requires a restart; never rebuild over partially withdrawn owners

kc::bootpack::Call content_boot_bridge() {
    const HMODULE module = GetModuleHandleW(L"kiln-content.dll");
    return module ? reinterpret_cast<kc::bootpack::Call>(GetProcAddress(module, kc::bootpack::kExport)) : nullptr;
}

kc::bootpack::Combat combat_bridge() {
    const HMODULE module = GetModuleHandleW(L"kiln-content.dll");
    return module ? reinterpret_cast<kc::bootpack::Combat>(GetProcAddress(module, kc::bootpack::kCombatExport)) : nullptr;
}

// Index the winning definition just as compile_pack does. File provenance is tracked by position, never by
// a filename or by a flag a quests document could forge. A cached C# block must still use its derived id.
qb::ojson npc_block_index(std::vector<qb::ModInput>& mods) {
    qb::ojson rows = qb::ojson::object();
    for (auto& mod : mods) {
        if (mod.block_files.empty()) continue;
        std::set<std::string> seen;
        for (size_t i = 0; i < mod.documents.size(); ++i) {
            const auto& doc = mod.documents[i];
            if (!doc.contains("npcs") || !doc["npcs"].is_object()) continue;
            for (const auto& [key, npc] : doc["npcs"].items()) {
                if (!npc.is_object() || !seen.insert(key).second || !mod.block_files.count(i)) continue;
                const auto id = mod.id + ":" + key;
                const bool eligible = mod.shared_npcs && !(npc.contains("body") && !npc["body"].is_null()) && npc.contains("template") && npc["template"].is_string() &&
                    npc.contains("clone") && npc["clone"].is_object() && npc["clone"].contains("guid") &&
                    npc["clone"]["guid"] == qb::guid_text(qb::derive_guid(mod.id, "npc", key));
                if (eligible) {
                    mod.block_clones.insert(key);
                    rows[id]["template"] = npc["template"];
                }
                if (npc.contains("combat") && !npc["combat"].is_null()) rows[id]["combat"] = npc["combat"];
            }
        }
    }
    return rows;
}

bool content_boot_call(kc::bootpack::Call bridge, uint32_t operation, KilnOwner owner, uint32_t kind,
                       const std::string& document, std::string* why) {
    char report[8192] = {};
    size_t length = 0;
    const KilnResult result = bridge(operation, owner, kind, document.data(), document.size(), report, sizeof report, &length);
    if (result == KILN_OK) return true;
    *why = std::string(report, std::min(length, sizeof report - 1));
    if (why->empty()) *why = "native content operation refused (" + std::to_string(result) + ")";
    return false;  // a mutating private call is never repeated merely to enlarge its report buffer
}

// ---- 16f authored roster bodies: what admission reads on this machine ----------------------------------------------
// Admission, lowering and the NPC motion closure (16f S3/S4) are built, and so is the network clearance (16f S5: Ready
// and the body's closure hash in the join handshake, Kiln.Network's NpcBodyGate): without it a client whose own
// admission refused a body would meet a clone template it lacks. Installed since the S6 lab (owner 2026-11-23); a
// build without the managed gate sets this false, and every authored body mod is then refused with this reason (an
// implementation dependency, not a release gate).
bool g_body_network_clearance = true;
const char* const kNoClearance =
    "authored roster bodies need the network clearance (Ready and the body's closure hash in the join handshake), which this build does not install yet";
ka::bootpack::Call assets_body_bridge() {
    const HMODULE module = GetModuleHandleW(L"kiln-assets.dll");
    return module ? reinterpret_cast<ka::bootpack::Call>(GetProcAddress(module, ka::bootpack::kExport)) : nullptr;
}
ka::bootpack::Verdict assets_cooked_verdict() {
    const HMODULE module = GetModuleHandleW(L"kiln-assets.dll");
    return module ? reinterpret_cast<ka::bootpack::Verdict>(GetProcAddress(module, ka::bootpack::kVerdictExport)) : nullptr;
}

// One lexical mod-relative file, at most `max` bytes. Folder mods follow links; package content refuses them.
bool read_mod_file(const std::string& dir, const std::string& file, size_t max, qb::Bytes* out, std::string* why) {
    if (dir.empty() || !qb::bodyadmit::contained(file)) { *why = "not a contained path of the mod"; return false; }
    std::error_code ec;
    fs::path at(widen(dir));
    const auto root = at;
    at /= widen(file);
    if (kiln::mod_files::package_content(g_api, root) && !kiln::mod_files::plain_package_path(root, at)) {
        *why = "a package file is missing or reached through a link"; return false;
    }
    if (!fs::is_regular_file(at, ec)) { *why = "missing"; return false; }
    const uintmax_t size = fs::file_size(at, ec);
    if (ec || size > max) { *why = ec ? "cannot be read" : "larger than " + std::to_string(max >> 20) + " MiB"; return false; }
    std::ifstream in(at, std::ios::binary);
    out->assign(static_cast<size_t>(size), 0);
    if (size && !in.read(reinterpret_cast<char*>(out->data()), static_cast<std::streamsize>(size))) { *why = "cannot be read"; return false; }
    char extra;
    if (in.read(&extra, 1)) { *why = "changed while read"; return false; }  // it grew past the size asked
    return true;
}

// The running game's type registry against the verified Fisher body layout (bodypack.h): checked once per process.
bool g_layout_checked = false, g_layout_ok = false;
std::string g_layout_why;
bool body_layout_ok(std::string* why) {
    if (!g_layout_checked) {
        g_layout_checked = true;
        const auto* T = static_cast<const KilnTypesApi*>(g_api->service(kstr(KILN_TYPES_SERVICE), 1));
        KilnTypesStatus status{sizeof status};
        if (!T || T->header.size < offsetof(KilnTypesApi, type_enum) + sizeof(void*) || !T->status || T->status(&status) != KILN_OK || !status.types) {
            g_layout_why = "body.chassis: kiln.types has no type registry on this build, so the Fisher layout cannot be verified";
        } else {
            const auto qualified = [T](const KilnType* type) {
                KilnTypeInfo info{sizeof info};
                return type && T->type_info(type, &info) == KILN_OK ? std::string(info.qualified_name.ptr, info.qualified_name.len) : std::string();
            };
            const qb::BodyTypeLookup lookup = [&](const std::string& name, qb::BodyTypeFacts* out) {
                const KilnType* type = T->type_by_name(KilnStr{name.data(), name.size()});
                KilnTypeInfo info{sizeof info};
                // type_by_name also answers short names: only the exact qualified type stands for itself
                if (!type || T->type_info(type, &info) != KILN_OK || std::string(info.qualified_name.ptr, info.qualified_name.len) != name) return false;
                out->size = info.type_size;
                out->inner = qualified(info.inner);
                const bool values = info.kind == KILN_TYPE_ENUM || (info.kind >= KILN_TYPE_BITMASK8 && info.kind <= KILN_TYPE_BITMASK64);
                for (uint32_t i = 0; i < info.field_count && i < 4096; ++i) {
                    if (values) {
                        KilnStr value_name{};
                        int64_t value = 0;
                        if (T->type_enum(type, i, &value_name, &value) == KILN_OK) out->values.emplace_back(std::string(value_name.ptr, value_name.len), value);
                    } else {
                        KilnTypeField field{};
                        if (T->type_field(type, i, &field) == KILN_OK)
                            out->fields.push_back({std::string(field.name.ptr, field.name.len), qualified(field.type), field.offset});
                    }
                }
                return true;
            };
            g_layout_ok = qb::check_body_layout(lookup, &g_layout_why);
        }
        if (!g_layout_ok) KW("native: %s", g_layout_why.c_str());
    }
    if (!g_layout_ok && why) *why = g_layout_why;
    return g_layout_ok;
}

// G2 (out/16f-motion/G2.md, option a): a client admits a body's materials only as kiln.vfx built and kiln.assets serves them.
qb::BodyMaterialContext material_context(const std::string& dir) {
    qb::BodyMaterialContext context;
    context.read_source = [dir](const std::string& file, qb::Bytes* bytes, std::string* why) { return read_mod_file(dir, file, 16u << 20, bytes, why); };
    context.build_status = [](qb::ojson* report, std::string* why) {
        const auto* V = static_cast<const KilnVfxApi*>(g_api->service(kstr(KILN_VFX_SERVICE), 1));
        if (!V || V->header.size < offsetof(KilnVfxApi, build_status) + sizeof(void*) || !V->build_status) { *why = "kiln.vfx is not loaded"; return false; }
        size_t need = 0;
        V->build_status(nullptr, 0, &need);
        if (need > (32u << 20)) { *why = "its report is over 32 MiB"; return false; }
        std::string text(need + 1, '\0');
        size_t got = 0;
        if (V->build_status(text.data(), text.size(), &got) != KILN_OK || got > need) { *why = "its report could not be read"; return false; }
        text.resize(got);
        *report = qb::ojson::parse(text, nullptr, false);
        if (report->is_discarded()) { *why = "its report is not JSON"; return false; }
        return true;
    };
    context.served = [](const qb::Guid& guid, uint32_t type) {
        const uint8_t* data = nullptr;
        size_t size = 0;
        return res_read(guid, type, &data, &size);
    };
    return context;
}

qb::bootpack::Backend pack_backend(const qb::GameData& game, kc::bootpack::Call bridge, bool client) {
    qb::bootpack::Backend backend;
    backend.game = game;
    backend.owner = [](const std::string& mod) -> uint64_t {
        if (const auto found = g_pack_owners.find(mod); found != g_pack_owners.end()) return found->second;
        if (!g_api->owner_create) return 0;
        const std::string label = "bootpack:" + mod;
        const KilnOwner owner = g_api->owner_create(KilnStr{label.data(), label.size()});
        if (owner) g_pack_owners.emplace(mod, owner);
        return owner;
    };
    backend.begin = [bridge](uint64_t owner, const std::string& mod, std::string* why) {
        return content_boot_call(bridge, kc::bootpack::Begin, owner, 0, qb::ojson{{"mod", mod}}.dump(), why);
    };
    backend.put = [](uint64_t owner, const qb::bootpack::Resource& resource, std::string* why) {
        KilnAssetKey key{};
        std::memcpy(key.guid, resource.guid.b, 16);
        key.type = resource.type;
        const KilnResult result = A->resource_put(owner, &key, resource.bytes->data(), resource.bytes->size(),
            resource.is_new ? KILN_ASSET_PUT_NEW : kLayoutOverride);
        if (result == KILN_OK) return true;
        *why = resource.name + ": kiln.assets refused it (" + std::to_string(result) + ")";
        return false;
    };
    backend.define = [bridge](uint64_t owner, bool item, const std::string& definition, std::string* why) {
        return content_boot_call(bridge, kc::bootpack::Define, owner, item ? KILN_CONTENT_ITEMS : KILN_CONTENT_RECIPES, definition, why);
    };
    backend.text = [bridge, client](uint64_t owner, const qb::TextOut& text, std::string* why) {
        if (!client) return true;
        return content_boot_call(bridge, kc::bootpack::Text, owner, 0,
            qb::ojson{{"tag", text.tag}, {"texts", qb::ojson::parse(text.json)}}.dump(), why);
    };
    backend.finish = [bridge](uint64_t owner, std::string* why) {
        if (!content_boot_call(bridge, kc::bootpack::Finish, owner, 0, "", why)) return false;
        g_template_names.clear();  // the next mod resolves against the surviving effective templates
        return true;
    };
    backend.rollback = [bridge](uint64_t owner, std::string* why) {
        if (!A || !A->revert_owner) { *why = "kiln.assets owner rollback is missing"; return false; }
        A->revert_owner(owner);  // only this process-lifetime owner, never kiln.knowledge or an earlier mod
        g_template_names.clear();
        return content_boot_call(bridge, kc::bootpack::Abort, owner, 0, "", why);
    };
    // 16f: only where kiln.assets can register a body for this owner; otherwise a body-dependent mod is refused whole
    if (assets_body_bridge()) {
        backend.admit_body = [client](qb::ModInput* mod, qb::ojson* assets, std::string* why) {
            if (!g_body_network_clearance) { *why = kNoClearance; return false; }
            qb::bodyadmit::Env env;
            env.client = client;
            env.read = [dir = mod->dir](const std::string& file, size_t max, qb::Bytes* out, std::string* reason) {
                return read_mod_file(dir, file, max, out, reason);
            };
            env.layout = &body_layout_ok;
            if (const auto verdict = assets_cooked_verdict())
                env.cooked = [verdict](const qb::Bytes& bytes) { return verdict(bytes.data(), bytes.size()); };
            env.warn = [id = mod->id](const std::string& line) { KW("native: %s: %s", id.c_str(), line.c_str()); };
            if (client) env.materials = material_context(mod->dir);
            return qb::bodyadmit::admit(mod, env, assets, why);
        };
        backend.put_body = [](uint64_t owner, const qb::ModInput& mod, const qb::ojson& assets, std::string* why) {
            if (!assets.contains("entries") || !assets["entries"].is_array() || assets["entries"].empty()) return true;
            const auto call = assets_body_bridge();
            if (!call) { *why = "kiln.assets' private body registration disappeared"; return false; }
            const std::string document = assets.dump();
            char report[4096] = {};
            size_t length = 0;
            const KilnResult result = call(owner, mod.dir.data(), mod.dir.size(), document.data(), document.size(), report, sizeof report, &length);
            if (result == KILN_OK) return true;
            *why = "kiln.assets refused the body's cooked resources: " + std::string(report, std::min(length, sizeof report - 1));
            return false;
        };
    }
    return backend;
}

void report_bootpack_rows() {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    const bool ready = content_boot_bridge() != nullptr && g_no_hook.empty();
    const std::string why = ready ? "" : !g_no_hook.empty() ? g_no_hook : "kiln.content's private native boot rollback helper is missing";
    caps->report(g_owner, kstr("quests.boot_pack"), ready ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
        ready ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SERVICE_OLDER, KilnStr{why.data(), why.size()});
    // 16f S3: authored roster bodies need the rollback seam and kiln.assets' body registration; the Fisher layout itself is
    // checked against kiln.types at the build (a changed layout refuses each body mod, and this row says why from then on).
    const bool bodies = ready && assets_body_bridge() != nullptr && g_body_network_clearance;
    const std::string body_why = !ready ? why : !assets_body_bridge() ? "kiln.assets' private body registration is missing"
                               : !g_body_network_clearance ? kNoClearance : "";
    caps->report(g_owner, kstr("quests.npc_body"), bodies ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
        bodies ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SERVICE_OLDER, KilnStr{body_why.data(), body_why.size()});
}

// A string member of a ledger or manifest row, "" when it is missing or of another type (a hand-edited file must not throw).
std::string row_text(const qb::ojson& row, const char* key) {
    const auto it = row.is_object() ? row.find(key) : row.end();
    return it != row.end() && it->is_string() ? it->get<std::string>() : std::string();
}

// 16f S5: the last build's body statuses, kept next to Kiln.Blocks' NPC files (kiln-quests/native/), so that a body which
// was ready at the previous start and is no longer built at all is reported "removed" once. Not a replay of game state.
// A damaged file (not JSON, a field of another type: a hand edit) is named in the log, read as far as it can be, and written
// anew from this start's rows; nothing of it may throw out of the game's resource init (review3 S1).
qb::ojson body_ledger(const qb::ojson& rows, uint64_t generation) {
    qb::ojson all = rows;
    try {
        const std::string data = path_of(KILN_PATH_DATA);
        if (data.empty()) return all;
        const fs::path dir = fs::path(widen(data)) / L"kiln-quests" / L"native";
        const fs::path file = dir / L"npc-bodies.ledger.json";
        std::error_code ec;
        const bool had = fs::exists(file, ec);
        const qb::ojson before = had ? qb::ojson::parse(read_file(file), nullptr, false) : qb::ojson();
        const bool shaped = before.is_object() && before.contains("bodies") && before["bodies"].is_array();
        size_t damaged = had && !shaped ? 1 : 0;
        if (shaped)
            for (const auto& old : before["bodies"]) {
                const std::string mod = row_text(old, "mod"), npc = row_text(old, "npc"), state = row_text(old, "state");
                if (mod.empty() || npc.empty() || state.empty()) { ++damaged; continue; }
                if (state != "ready") continue;
                const auto same = [&](const qb::ojson& row) { return row_text(row, "mod") == mod && row_text(row, "npc") == npc; };
                if (std::any_of(rows.begin(), rows.end(), same)) continue;
                all.push_back({{"mod", mod}, {"npc", npc}, {"key", row_text(old, "key")}, {"state", "removed"},
                               {"reason", "no longer built at this start"}, {"template", row_text(old, "template")}, {"model", ""}, {"graph", ""},
                               {"closure", row_text(old, "closure")}, {"generation", generation}});
            }
        if (damaged)
            KW("native: the NPC body ledger kiln-quests/native/npc-bodies.ledger.json is damaged (%s): it is written anew from this start's "
               "bodies; a body taken out since the last start may not be reported removed",
               shaped ? (std::to_string(damaged) + " row(s) without a mod, an NPC and a state as text").c_str() : "not a JSON object with a \"bodies\" list");
        qb::ojson keep = qb::ojson::array();
        for (const auto& row : rows)
            keep.push_back({{"mod", row_text(row, "mod")}, {"npc", row_text(row, "npc")}, {"key", row_text(row, "key")}, {"state", row_text(row, "state")},
                            {"template", row_text(row, "template")}, {"closure", row_text(row, "closure")}});
        if (keep.empty() && !had) return all;  // no body ever: no file
        fs::create_directories(dir, ec);
        fs::path tmp = file;
        tmp += L".tmp";
        {
            std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
            f << qb::ojson{{"format", 1}, {"bodies", keep}}.dump(1);
        }
        ec.clear();
        fs::rename(tmp, file, ec);
        if (ec) KW("native: the NPC body ledger could not be written (%s): a body taken out is not reported as removed at the next start", ec.message().c_str());
    } catch (const std::exception& e) {
        KW("native: the NPC body ledger could not be read or written (%s): no body is reported removed at this start", e.what());
    }
    return all;
}

// One line per authored body for the server's operator (NpcBodies.Status reads the same rows).
void report_bodies(const qb::ojson& bodies) {
    for (const auto& row : bodies) {
        const std::string state = row_text(row, "state"), reason = row_text(row, "reason");
        const std::string built = state == "ready" ? " (template " + row_text(row, "template") + ", closure " + row_text(row, "closure") + ")" : "";
        KI("native: NPC body %s:%s: %s%s%s", row_text(row, "mod").c_str(), row_text(row, "npc").c_str(), state.c_str(), built.c_str(),
           reason.empty() ? "" : (": " + reason).c_str());
    }
}

// review3 S2: a start with no mod of native content builds nothing, but a body Ready at the previous start is still gone now: the
// ledger says so (once) and the manifest carries its removed row for NpcBodies.Status.
void bodies_without_mods() {
    const qb::ojson bodies = body_ledger(qb::ojson::array(), 0);
    if (bodies.empty()) return;
    report_bodies(bodies);
    qb::ojson manifest = qb::ojson::parse(g_manifest, nullptr, false);
    if (!manifest.is_object()) manifest = qb::ojson{{"mods", qb::ojson::array()}, {"errors", qb::ojson::array()}};
    manifest["bodies"] = bodies;
    g_manifest = manifest.dump();
}

void build_per_mod(const std::vector<qb::ModInput>& mods, const qb::GameData& game, kc::bootpack::Call bridge,
                   const std::set<std::string>* required, std::vector<LeftOut>* left_out, Stop* stop, bool client) {
    g_pack_used = true;
    if (g_fail == Fail::Compile || g_fail == Fail::Assets) {
        whole_stop(stop, kFailSwitch + (g_fail == Fail::Compile ? ": compile" : ": assets"), shipping(mods));
        return;
    }
    auto result = qb::bootpack::build(mods, pack_backend(game, bridge, client));
    if (g_layout_checked && !g_layout_ok) {  // a game update changed the Fisher layout: no body can be built in this process
        const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
        if (caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(void*) && caps->report)
            caps->report(g_owner, kstr("quests.npc_body"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                         KilnStr{g_layout_why.data(), g_layout_why.size()});
    }
    for (const auto& error : result.errors) KW("native: %s", error.c_str());
    for (const auto& warning : result.warnings) KW("native: %s", warning.c_str());
    result.manifest["bodies"] = body_ledger(result.bodies, result.generation);
    report_bodies(result.manifest["bodies"]);
    g_manifest = result.manifest.dump();
    g_pack_applied = std::move(result.applied);
    g_served = built(result.manifest["mods"]);
    g_names.clear();
    for (const auto& mod : result.manifest["mods"]) {
        if (!mod.value("ok", false)) {
            if (required && left_out && required->count(mod.value("id", ""))) {
                const auto errors = mod.value("errors", qb::ojson::array());
                left_out->push_back({mod.value("id", ""), errors.empty() ? "native boot pack refused" : errors.front().get<std::string>()});
            }
            continue;
        }
        if (!mod.contains("knowledge")) continue;
        for (const auto& [name, id] : mod["knowledge"].items()) {
            std::string key = mod.value("id", "") + ":" + name;
            std::transform(key.begin(), key.end(), key.begin(), [](unsigned char ch) { return static_cast<char>(std::tolower(ch)); });
            g_names[key] = static_cast<uint32_t>(std::stoul(id.get<std::string>(), nullptr, 16));
        }
    }
    if (!result.roster_boot_ids.empty() || !result.roster_kiln_ids.empty()) roster_built(result.roster_boot_ids, result.roster_kiln_ids);
    if (result.stopped) {
        KE("native: %s; mods: %s", result.reason.c_str(), kiln::knowledge::stop::list(result.stopped_mods).c_str());
        if (stop) *stop = Stop{true, result.roster_refused ? StartStop::Roster : StartStop::Content, result.reason, result.stopped_mods};
        return;
    }
    KI("native: %zu mod(s): %zu new knowledge object(s), %zu quest(s), %zu guide(s), %zu NPC(s) in the roster, %zu template(s), %zu text(s), "
       "%zu item row(s); per-mod boot rollback",
        g_served.size(), result.knowledge, result.quests, result.guides, result.npcs, result.templates, client ? result.texts : 0, result.item_rows);
}

// `left_out` (a boot generation): the required mods of `required` the build could not build whole. `stop`: set when
// the roster was refused, or when the whole build failed while a mod ships such content (whole_stop): then nothing is
// served and the start must not go on. One mod's own errors set neither.
void build_locked(const std::vector<qb::ModInput>* prepared = nullptr, const std::set<std::string>* required = nullptr,
                  std::vector<LeftOut>* left_out = nullptr, Stop* stop = nullptr) {
    if (g_pack_failure.set) { if (stop) *stop = g_pack_failure; return; }
    if (g_built) return;
    g_built = true;
    ensure_layout();
    const auto bridge = content_boot_bridge();
    g_pack_used = bridge != nullptr;  // even an empty early plan must not withdraw the shared knowledge owner
    g_pack_applied.clear();
    KilnBuildInfo bi{sizeof bi};
    g_api->build_info(&bi);
    const bool client = bi.side == KILN_SIDE_CLIENT;
    std::vector<qb::ModInput> mods;
    if (prepared) {
        mods = *prepared;
    } else if (g_boot) {
        const auto* plan = static_cast<const BootPlan*>(kiln::boot::published(g_api, "knowledge"));
        if (!plan) {
            KW("native: the boot generation is not published: mods' native quests and NPCs are off");
            return;
        }
        mods = plan->mods;
        required = &plan->required;
    } else {
        try {
            collect_mods(&mods, client);  // the mods' files: nothing they hold may throw out of the game's resource init
        } catch (const std::exception& e) {
            KW("native: reading the mods' quest files failed: %s", e.what());
            // a throw no one mod's (one mod's is caught for that mod): nothing is built, the whole build failed
            whole_stop(stop, std::string("reading the mods' quest files failed: ") + e.what(), shipping(mods));
            return;
        }
    }
    if (mods.empty()) {
        if (bridge) bodies_without_mods();
        return;
    }
    // every required mod in the build that did not come out whole (its entry's errors, or the whole build's)
    std::string whole;  // why the whole build is not served
    auto required_left_out = [&](const qb::ojson& manifest_mods) {
        if (!required || !left_out) return;
        for (const qb::ModInput& m : mods) {
            if (!required->count(m.id)) continue;
            std::string why = whole;
            for (const auto& e : manifest_mods)
                if (e.value("id", std::string()) == m.id && !e.value("ok", true)) {
                    const auto& errs = e.contains("errors") && e["errors"].is_array() ? e["errors"] : qb::ojson::array();
                    why = errs.empty() ? "its native quests, knowledge or NPCs did not build" : errs[0].get<std::string>();
                    if (errs.size() > 1) why += " (and " + std::to_string(errs.size() - 1) + " more, kiln.log)";
                }
            if (!why.empty()) left_out->push_back({m.id, why});
        }
    };
    qb::GameData game;
    if (g_fail == Fail::Shared)  // the lab switch: the game's knowledge resource cannot be read, so the shared resources do not build
        game.read = [](const qb::Guid& g, uint32_t type, const uint8_t** d, size_t* n) { return type != qb::kTypeKnowledge && res_read(g, type, d, n); };
    else
        game.read = &res_read;
    game.template_by_name = &template_by_name;
    game.roster_max = &roster_max;  // 64, or 128 with the second unlock page (installed only when a roster needs it)
    game.body_layout = &body_layout_ok;  // 16f: asked only when an admitted authored body is built
    if (const auto copy = combat_bridge()) {
        game.combat = [copy](const std::string& block, const qb::Guid& base, const uint8_t* data, size_t len,
                             qb::Bytes* out, std::string* why) {
            const uint8_t* p = nullptr;
            size_t n = 0;
            KilnStr error{};
            const auto rc = copy({block.data(), block.size()}, base.b, data, len, &p, &n, &error);
            if (rc == KILN_ERR_NOT_FOUND) return true;
            if (rc != KILN_OK || !p || !n) {
                *why = error.ptr ? std::string(error.ptr, error.len) : "kiln.content could not prepare its combat body";
                return false;
            }
            out->assign(p, p + n);
            return true;
        };
    }
    if (bridge) {
        build_per_mod(mods, game, bridge, required, left_out, stop, client);
        return;  // the legacy publisher must never run before or after this path
    }
    qb::ojson excluded = qb::ojson::array();
    std::erase_if(mods, [&](const qb::ModInput& mod) {
        if (!mod.authored_body) return false;
        const std::string why = "bootpack:" + mod.id + ": native boot rollback support is missing; the whole body-dependent native pack is excluded";
        excluded.push_back({{"id", mod.id}, {"ok", false}, {"errors", {why}}});
        KW("native: %s", why.c_str());
        if (required && left_out && required->count(mod.id)) left_out->push_back({mod.id, why});
        return true;
    });
    qb::PackOut p;
    try {
        if (g_fail == Fail::Compile) throw std::runtime_error(kFailSwitch + ": compile");
        p = qb::compile_pack(mods, game);
    } catch (const std::exception& e) {
        KW("native: the build failed: %s", e.what());
        whole = std::string("the build of the mods' native quests failed: ") + e.what();
        required_left_out(qb::ojson::array());
        whole_stop(stop, whole, shipping(mods));
        return;
    }
    for (const auto& mod : excluded) p.manifest["mods"].push_back(mod);
    for (const std::string& e : p.errors) KW("native: %s", e.c_str());
    if (p.roster_refused && stop) {
        stop->set = true;
        stop->why = p.roster_refusal;
        stop->mods = p.roster_mods;
    }
    const qb::ojson manifest_mods = p.manifest.contains("mods") ? p.manifest["mods"] : qb::ojson::array();
    // compile_pack's fail(): the shared resources did not build, nothing is served (a mod's own errors say ok: false):
    // the start stops, naming the mods it was to serve (a roster that cannot be held stops as the roster, set above)
    if (p.manifest.contains("failed") && p.manifest["failed"].is_string()) {
        whole = "the mods' native quests are not served: " + p.manifest["failed"].get<std::string>();
        whole_stop(stop, whole, built(manifest_mods));
    }
    struct Said {
        decltype(required_left_out)& f;
        const qb::ojson& m;
        ~Said() { f(m); }  // on every way out below, after what is served is known
    } said{required_left_out, manifest_mods};
    for (const std::string& w : p.warnings) KW("native: %s", w.c_str());
    g_manifest = p.manifest.dump();
    g_template_names.clear();
    if (!p.any) return;
    if (!p.roster_boot_ids.empty() || !p.roster_kiln_ids.empty()) roster_built(p.roster_boot_ids, p.roster_kiln_ids);
    qb::Guid gk, gj, gn, gu;
    qb::parse_guid(qb::kGuidKnowledge, &gk);
    qb::parse_guid(qb::kGuidJournal, &gj);
    qb::parse_guid(qb::kGuidNpcs, &gn);
    qb::parse_guid(qb::kGuidUiBundle, &gu);
    for (const auto& [name, g, type, data] : {std::tuple{"GameKnowledgeResource", gk, qb::kTypeKnowledge, &p.res_knowledge},
                                              std::tuple{"JournalRegistryResource", gj, qb::kTypeJournal, &p.res_journal},
                                              std::tuple{"NpcCollection", gn, qb::kTypeNpcs, &p.res_npcs},
                                              std::tuple{"FbUiBundle", gu, qb::kTypeUiBundle, &p.res_ui_bundle}})
        if (!put_resource(name, g, type, *data, kLayoutOverride) && whole.empty())
            whole = std::string("kiln.assets refused the built ") + name;
    for (const qb::TemplateOut& t : p.templates)
        if (!put_resource(t.name.c_str(), t.guid, qb::kTypeTemplate, t.data, t.is_new ? KILN_ASSET_PUT_NEW : kLayoutOverride) && whole.empty())
            whole = "kiln.assets refused the built template " + t.name;
    // the items' rows (auto_item_rows): never a stop; refused, the items keep the backpack's "new" mark
    qb::Guid gi;
    qb::parse_guid(qb::kGuidItemKnowledge, &gi);
    if (whole.empty() && !put_resource("ItemKnowledgeResource", gi, qb::kTypeItemKnowledge, p.res_items, kLayoutOverride))
        KW("native: the mods' items keep the backpack's \"new\" mark");
    // a refused part: the shared pack is not served as it was built (every mod's knowledge, journal and NPCs are in it)
    if (!whole.empty()) whole_stop(stop, whole, built(manifest_mods));
    else g_served = built(manifest_mods);
    // names for Knowledge.Resolve: "<mod>:<name>"
    for (const auto& m : p.manifest["mods"]) {
        if (!m.value("ok", false)) continue;
        const std::string mod = m.value("id", "");
        for (const auto& [name, idv] : m["knowledge"].items()) {
            std::string key = mod + ":" + name;
            std::transform(key.begin(), key.end(), key.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            g_names[key] = static_cast<uint32_t>(std::stoul(idv.get<std::string>(), nullptr, 16));
        }
    }
    // texts: answered by kiln.content's loca hooks (client only: the server never shows text)
    int texts = 0;
    if (client) {
        using SetTexts = void (*)(uint32_t, const char*, size_t);
        HMODULE h = GetModuleHandleW(L"kiln-content.dll");
        auto set = h ? reinterpret_cast<SetTexts>(GetProcAddress(h, "kc_nc_set_texts")) : nullptr;
        if (set) {
            for (const qb::TextOut& t : p.texts) {
                set(t.tag, t.json.data(), t.json.size());
                ++texts;
            }
        } else {
            KW("native: kiln.content has no kc_nc_set_texts: native quests and dialogue show no texts");
        }
    }
    // items and recipes a mod defines inline (summon tools, vendor stock)
    if (!p.content_items.empty() || !p.content_recipes.empty()) {
        const auto* C = static_cast<const KilnContentApi*>(g_api->service(KilnStr{"kiln.content", 12}, 4));
        if (!C) {
            KW("native: kiln.content v4 is not available: summon items and vendor recipes are not defined");
        } else {
            auto define = [&](uint32_t kind, const std::string& json) {
                char report[512] = {};
                size_t n = 0;
                const KilnResult r = C->define(g_owner, kind, KilnStr{json.data(), json.size()}, report, sizeof report, &n);
                if (r != KILN_OK) KW("native: kiln.content refused a definition: %s", report);
            };
            for (const std::string& j : p.content_items) define(KILN_CONTENT_ITEMS, j);
            for (const std::string& j : p.content_recipes) define(KILN_CONTENT_RECIPES, j);
        }
    }
    KI("native: %zu mod(s): %zu new knowledge object(s), %zu quest(s), %zu guide(s), %zu NPC(s) in the roster, %zu template(s), %d text(s), "
       "%zu item row(s); GameKnowledgeResource %zu bytes served by kiln.assets",
       mods.size(), p.knowledge.size(), p.quests.size(), p.collections.size(), p.npcs.size(), p.templates.size(), texts,
       p.res_items.empty() ? size_t{0} : p.manifest.value("autoItemKnowledge", qb::ojson::object()).value("rows", size_t{0}), p.res_knowledge.size());
}

void build_once() {
    std::vector<LeftOut> left_out;
    Stop stop;
    {
        std::lock_guard lock(g_mu);
        if (!A) A = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), 1));
        if (g_pack_failure.set) stop = g_pack_failure;
        else if (!A || A->header.size < sizeof(KilnAssetsApi) || !A->resource_data || !A->resource_put) {
            if (!g_built) {
                KW("native: kiln.assets is not available: mods' native quests and NPCs are off");
                const auto* plan = g_boot ? static_cast<const BootPlan*>(kiln::boot::published(g_api, "knowledge")) : nullptr;
                if (plan)
                    for (const qb::ModInput& m : plan->mods)
                        if (plan->required.count(m.id)) left_out.push_back({m.id, "kiln.assets is not available: native quests and NPCs are off"});
                // nothing can be served: the whole build failed
                whole_stop(&stop, "kiln.assets is not available (the mods' native quests and NPCs are served through it)",
                           plan ? shipping(plan->mods) : g_boot ? std::vector<std::string>() : shipping_now());
            }
            g_built = true;
        } else {
            build_locked(nullptr, nullptr, &left_out, &stop);
        }
    }
    if (stop.set) refuse_start(stop.kind, stop.why, stop.mods);  // before any world loads; returns only after a world ran
    // a required boot mod whose native data the build left out: kiln.boot stops the start (the call does not return then)
    for (const LeftOut& l : left_out) kiln::boot::activation_fault(g_api, g_owner, l.mod, "knowledge", "", "kiln.knowledge: " + l.why);
}

void on_resource_init_after(gf::assets::resourceInit::AfterEvent& ev) {
    if (ev.result()) build_once();
}

// The lab switch's word (kiln/control/knowledge.fail-build), logged at every start while the file is there.
Fail read_fail_switch() {
    const std::string dir = path_of(KILN_PATH_CONTROL);
    if (dir.empty()) return Fail::None;
    std::ifstream f(fs::path(widen(dir)) / L"knowledge.fail-build", std::ios::binary);
    if (!f) return Fail::None;
    std::string word;
    f >> word;
    std::transform(word.begin(), word.end(), word.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    static const struct {
        const char* word;
        Fail fail;
        const char* does;
    } kWords[] = {
        {"read", Fail::Read, "reading the mods' quest files throws after every mod was read (no one mod's error), so the start "
                             "stops when a mod ships native quests or NPCs"},
        {"compile", Fail::Compile, "the build of the mods' native quests throws, so the start stops when a mod ships them"},
        {"shared", Fail::Shared, "the build cannot read the game's GameKnowledgeResource, so the shared resources do not build "
                                 "and the start stops when a mod ships native quests or NPCs"},
        {"assets", Fail::Assets, "the built pack is not given to kiln.assets, as when it refuses it, so the start stops when a mod "
                                 "ships native quests or NPCs"},
        {"hook", Fail::Hook, "the hook on the game's resource start (assets/ResourceInit) is not installed, so the start stops "
                             "when a mod ships native quests or NPCs"},
        {"late", Fail::Late, "the build serves as usual; 30 steps after the server world's first one the stop is asked for, "
                             "which must not end the process"},
    };
    for (const auto& w : kWords)
        if (word == w.word) {
            KW("native: LAB SWITCH kiln/control/knowledge.fail-build is present (%s): %s. Delete the file to play", w.word, w.does);
            return w.fail;
        }
    KW("native: kiln/control/knowledge.fail-build is present but says \"%s\", not read, compile, shared, assets, hook or late: "
       "IGNORED; delete the file",
       word.c_str());
    return Fail::None;
}

// The lab switch "late": 30 steps after the server world's first one (a world runs), the stop a whole failure asks for.
// refuse_start must log that the start could not be stopped and return: ending the process now could lose play.
void KILN_CALL on_late(const KilnTickInfo*, void*) {
    if (g_late_posts.fetch_add(1) != 30) return;
    std::vector<std::string> who;
    {
        std::lock_guard lock(g_mu);
        who = g_served;
    }
    if (who.empty()) return;  // nothing was served: nothing to stop for
    KW("native: %s: late: the stop of a whole-build failure is asked for after a world ran", kFailSwitch.c_str());
    refuse_start(StartStop::Content, kFailSwitch + ": late: a whole-build failure after a world ran", who);
}

}  // namespace

void native_pack_install() {
    if (!gf::bound()) gf::bind_from(g_api);
    g_fail = read_fail_switch();
    g_no_hook.clear();
    g_served.clear();
    g_late_posts = 0;
    if (g_fail == Fail::Late && g_api->size >= offsetof(KilnApi, subscribe_world_tick) + sizeof(void*)) {
        KilnHandle h = 0;
        g_api->subscribe_world_tick(g_owner, KILN_WORLD_SERVER, KILN_TICK_POST, &on_late, nullptr, &h);
    }
    if (!gf::assets::resourceInit::is_resolved()) {
        KW("native: assets/ResourceInit is not resolved: mods' native quests and NPCs are off");
        g_no_hook = "assets/ResourceInit is not resolved on this game build, so nothing builds them at the game's resource start";
        return;
    }
    if (g_fail == Fail::Hook) {
        KW("native: hook on ResourceInit failed: mods' native quests and NPCs are off (%s: hook)", kFailSwitch.c_str());
        g_no_hook = "the hook on the game's resource start (assets/ResourceInit) was not installed (" + kFailSwitch + ": hook)";
        return;
    }
    // AFTER runs priority ASC: kiln.assets subscribes at 0, so priority 10 runs after kiln.assets' post-init
    // (the resource service it serves our data through is ready, then build_once runs).
    auto sub = gf::assets::resourceInit::after(g_owner, &on_resource_init_after, 10, 0, "assets/ResourceInit");
    if (!sub.ok()) {
        KW("native: hook on ResourceInit failed: mods' native quests and NPCs are off");
        g_no_hook = "the hook on the game's resource start (assets/ResourceInit) could not be installed (refused)";
        return;
    }
    (void)sub.detach();
}

namespace {
void KILN_CALL destroy_boot(const void* p) {
    const std::unique_ptr<const BootPlan> plan(static_cast<const BootPlan*>(p));
    if (!plan->built_early) return;
    std::unique_lock lock(g_mu);
    const auto clear_built = [&] {
        g_built = false;
        g_names.clear();
        g_served.clear();
        g_template_names.clear();
        g_manifest = g_pack_failure.set
            ? qb::ojson{{"mods", qb::ojson::array()}, {"errors", {g_pack_failure.why}}, {"failed", g_pack_failure.why}}.dump()
            : "{\"mods\":[],\"errors\":[]}";
    };
    const auto failed = [&](const std::string& why, std::vector<std::string> mods) {
        g_pack_failure = Stop{true, StartStop::Content, why, std::move(mods)};
        clear_built();
        const Stop fault = g_pack_failure;
        KE("native: %s; mods: %s", fault.why.c_str(), kiln::knowledge::stop::list(fault.mods).c_str());
        lock.unlock();
        refuse_start(fault.kind, fault.why, fault.mods);
    };
    if (g_pack_used) {
        qb::GameData game;
        game.read = &res_read;
        const auto bridge = content_boot_bridge();
        if (!bridge) {
            failed("boot pack rollback invariant: content helper disappeared", shipping(plan->mods));
            return;
        }
        const auto backend = pack_backend(game, bridge, client_side());
        while (!g_pack_applied.empty()) {
            const auto& entry = g_pack_applied.back();
            std::string why;
            if (!qb::bootpack::withdraw(entry, backend, &why)) {
                failed("bootpack:" + entry.mod + ": rollback invariant failed: " + why, {entry.mod});
                return;
            }
            g_pack_applied.pop_back(); // a later failure must not retry owners already withdrawn
        }
        g_pack_used = false;
    } else {
        if (A) A->revert_owner(g_owner);
        if (const auto* C = static_cast<const KilnContentApi*>(g_api->service(KilnStr{"kiln.content", 12}, 4))) C->undefine_owner(g_owner);
    }
    clear_built();
}

KilnResult KILN_CALL prepare_boot(void*, const KilnBootPrepareInputV1* in, KilnBootPreparedV1* out, KilnBootIssueV1* issue) {
    const kiln::boot::Input input = kiln::boot::parse(in);
    if (!input.ok) return kiln::boot::refuse(out, issue, "", "", "", "kiln.knowledge: the boot envelope is not JSON");
    KilnBuildInfo bi{sizeof bi};
    g_api->build_info(&bi);
    auto* plan = new BootPlan;
    plan->required = input.required;
    try {
        collect_mods(&plan->mods, bi.side == KILN_SIDE_CLIENT, &input);
        if (const auto bridge = content_boot_bridge(); bridge && combat_bridge()) {
            const auto rows = npc_block_index(plan->mods);
            std::string why;
            if (!content_boot_call(bridge, kc::bootpack::NpcBlocks, g_owner, 0, rows.dump(), &why))
                throw std::runtime_error("cannot index NPC blocks for combat: " + why);
        }
    } catch (const kiln::boot::Refusal& r) {
        delete plan;
        return kiln::boot::refuse(out, issue, r.mod, r.kind, r.key, r.what());
    } catch (const std::exception& e) {
        delete plan;
        return kiln::boot::refuse(out, issue, "", "", "", std::string("kiln.knowledge: reading the mods' quest files failed: ") + e.what());
    }
    // A client whose resource service was up before Kiln loaded: the ResourceInit hook will not fire, so the pack is built now.
    std::lock_guard lock(g_mu);
    if (!A) A = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), 1));
    qb::Guid gk;
    qb::parse_guid(qb::kGuidKnowledge, &gk);
    const uint8_t* p = nullptr;
    size_t n = 0;
    const bool up = !g_built && A && A->header.size >= sizeof(KilnAssetsApi) && A->resource_data && res_read(gk, qb::kTypeKnowledge, &p, &n);
    if (!up && !g_built && !g_no_hook.empty()) {  // nothing will build these mods' pack at the game's resource start
        const std::vector<std::string> who = shipping(plan->mods);
        if (!who.empty()) {  // before any world loads; does not return (the lock goes first)
            g_mu.unlock();
            refuse_start(StartStop::Content, g_no_hook, who);
            g_mu.lock();  // only when a world ran already: the mods' native content stays off
        }
    }
    if (up) {
        std::vector<LeftOut> left_out;
        Stop stop;
        build_locked(&plan->mods, &plan->required, &left_out, &stop);
        plan->built_early = true;
        if (stop.set) {  // before any world loads; does not return (the lock goes first)
            g_mu.unlock();
            refuse_start(stop.kind, stop.why, stop.mods);
            g_mu.lock();  // only when a world ran already (not at a boot generation's prepare): the build stays refused
        }
        if (!left_out.empty()) {  // built in prepare: a required mod the build left out is refused here (destroy takes the build back)
            const LeftOut first = left_out.front();
            g_mu.unlock();
            destroy_boot(plan);
            g_mu.lock();
            return kiln::boot::refuse(out, issue, first.mod, "knowledge", "", "kiln.knowledge: " + first.why);
        }
    }
    // the mods with quests or NPCs of their own, from files, blocks or OnBoot (one with only Kiln's recipe record is in the plan too)
    const auto with_quests = std::count_if(plan->mods.begin(), plan->mods.end(), [](const qb::ModInput& m) { return !m.documents.empty(); });
    if (with_quests)
        KI("native: boot generation %llu prepared: %zu mod(s) bring quests or NPCs of their own%s",
           static_cast<unsigned long long>(input.generation), static_cast<size_t>(with_quests),
           plan->built_early ? " (built at once: the resource service was up)" : "");
    return kiln::boot::prepared(out, plan, &destroy_boot);
}
}  // namespace

bool native_pack_boot() {
    report_bootpack_rows();
    g_boot = kiln::boot::collect(g_api, g_owner, "knowledge", &prepare_boot, nullptr);
    if (g_boot) KI("native: boot profile: the mods' quest files are read with the boot generation");
    return g_boot;
}

void native_pack_ready() {
    // A client whose resource service was up before Kiln loaded: the hook will not fire.
    Stop stop;
    {
        std::lock_guard lock(g_mu);
        if (g_built || g_boot) return;  // a boot generation builds in its prepare or at the hook
        if (!A) A = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), 1));
        bool up = false;
        if (A && A->header.size >= sizeof(KilnAssetsApi) && A->resource_data) {
            qb::Guid gk;
            qb::parse_guid(qb::kGuidKnowledge, &gk);
            const uint8_t* p = nullptr;
            size_t n = 0;
            up = res_read(gk, qb::kTypeKnowledge, &p, &n);
            if (up) build_locked(nullptr, nullptr, nullptr, &stop);
        }
        if (!up && !g_no_hook.empty()) {  // nothing will build the mods' pack at the game's resource start: the whole build failed
            g_built = true;
            whole_stop(&stop, g_no_hook, shipping_now());
        }
    }
    if (stop.set) refuse_start(stop.kind, stop.why, stop.mods);  // before any world loads; returns only after a world ran
}

std::string native_pack_manifest() {
    std::lock_guard lock(g_mu);
    // A missing bodies key means "not built yet" to managed readers. Complete even the empty and legacy paths so they
    // can cache the final manifest, without freezing an early read (the build and this read both hold g_mu).
    if (g_built) {
        auto manifest = qb::ojson::parse(g_manifest, nullptr, false);
        if (manifest.is_object() && !manifest.contains("bodies")) {
            manifest["bodies"] = qb::ojson::array();
            g_manifest = manifest.dump();
        }
    }
    return g_manifest;
}

bool native_pack_resolve(const std::string& lower_name, uint32_t* id) {
    std::lock_guard lock(g_mu);
    auto it = g_names.find(lower_name);
    if (it == g_names.end()) return false;
    *id = it->second;
    return true;
}

}  // namespace kiln::knowledge
